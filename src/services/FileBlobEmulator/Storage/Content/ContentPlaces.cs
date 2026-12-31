using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage.Content;

/// <summary>A bucket with a prefix that has content of this store, had some, or may get some.</summary>
internal sealed record ContentPlace(long Id, string Bucket, string Prefix)
{
    public bool Is(string bucket, string prefix) =>
        Bucket.Equals(bucket, StringComparison.Ordinal) && Prefix.Equals(prefix, StringComparison.Ordinal);
}

/// <param name="Place">The place.</param>
/// <param name="HasContent">Chunks are there.</param>
/// <param name="IsWaiting">Chunks that were released have not been deleted there yet.</param>
/// <param name="IsChosen">A container puts its new content there, or a deleted one that can still be restored.</param>
internal sealed record KnownPlace(ContentPlace Place, bool HasContent, bool IsWaiting, bool IsChosen)
{
    public static List<KnownPlace> Read(Db db) => db.Query(
        """
        SELECT id, bucket, prefix,
          CASE WHEN EXISTS (SELECT 1 FROM chunks WHERE place_id = content_places.id) THEN 1 ELSE 0 END,
          CASE WHEN EXISTS (SELECT 1 FROM pending_deletes WHERE place_id = content_places.id) THEN 1 ELSE 0 END,
          CASE WHEN EXISTS (SELECT 1 FROM containers WHERE place_id = content_places.id) THEN 1 ELSE 0 END
        FROM content_places ORDER BY id
        """, row => new KnownPlace(new ContentPlace(row.GetInt64(0), row.GetString(1), row.GetString(2)), IsTrue(row, 3), IsTrue(row, 4), IsTrue(row, 5)));

    // Databases return different integer types for the same expression.
    private static bool IsTrue(DbDataReader row, int column) => Convert.ToInt64(row.GetValue(column), CultureInfo.InvariantCulture) != 0;
}

/// <summary>Which container uses which bucket.</summary>
/// <param name="Default">Bucket of the settings.</param>
/// <param name="Known">Every bucket that is or was in use.</param>
/// <param name="Chosen">Containers that do not use the default, with their buckets.</param>
internal sealed record BucketChoices(string Default, IReadOnlyList<string> Known, IReadOnlyDictionary<string, string> Chosen);

/// <summary>
/// The buckets of a store with its content in S3. The one of the settings is the default, and a container can choose
/// another one. That decides only where new content goes, everything else stays where its address says. Every place has
/// the store.id of this store before it is written down here, and is written down before content goes there.
/// </summary>
internal sealed class ContentPlaces(S3ContentStore content) : IDisposable
{
    private readonly SemaphoreSlim _changing = new(1);

    // Chosen but without content, so nothing is lost when it is gone. It is only looked at when content arrives, because
    // a server that does not start would not let anybody choose another one.
    private readonly ConcurrentDictionary<long, ContentPlace> _unchecked = new();

    private MetadataDatabase _database = null!;
    private string _storeId = "";
    private volatile bool _isAnyChosen;

    /// <summary>The place that the settings point to.</summary>
    public long Default { get; private set; }

    private S3Options Options => content.Options;

    /// <summary>Looks for a reason not to start. Changes nothing.</summary>
    /// <param name="storeId">Identity in the metadata, null when they are new.</param>
    /// <param name="known">What the metadata say. Empty for a store that has no places yet.</param>
    public async Task CheckAsync(string? storeId, List<KnownPlace> known)
    {
        foreach (var place in known.Where(place => place.HasContent))
            await RequireOwnAsync(content, place.Place, storeId);
        if (!known.Exists(place => place.HasContent && place.Place.Is(Options.Bucket, Options.Prefix)))
            await content.At(Options.Bucket, Options.Prefix).BelongsToAsync(storeId ?? "");
    }

    /// <summary>Makes the default ready and forgets places that nothing needs, so that their buckets can be deleted.</summary>
    public async Task OpenAsync(MetadataDatabase database, string storeId)
    {
        (_database, _storeId) = (database, storeId);
        await content.PrepareAsync(storeId);
        (Default, var known) = await database.WriteAsync(db =>
        {
            var before = KnownPlace.Read(db);
            var id = Register(db, before, Options.Bucket, Options.Prefix);
            foreach (var place in before.Where(place => place.Place.Id != id && place is { HasContent: false, IsWaiting: false, IsChosen: false }))
                db.Execute("DELETE FROM content_places WHERE id = ?1", place.Place.Id);
            return (id, KnownPlace.Read(db));
        });
        foreach (var place in known)
        {
            content.Use(place.Place);
            if (!place.HasContent && place.Place.Id != Default)
                _unchecked[place.Place.Id] = place.Place;
        }

        _isAnyChosen = known.Exists(place => place.IsChosen);
    }

    /// <summary>For commands that only look at a store. Returns the places that cannot be read, which have no content.</summary>
    public static async Task<List<ContentPlace>> OpenForReadingAsync(S3ContentStore content, string? storeId, List<KnownPlace> known)
    {
        var unreadable = new List<ContentPlace>();
        foreach (var place in known)
        {
            if (place.HasContent)
            {
                await RequireOwnAsync(content, place.Place, storeId);
            }
            else if (!await IsOwnAsync(content, place.Place, storeId))
            {
                unreadable.Add(place.Place);
                continue;
            }

            content.Use(place.Place);
        }

        return unreadable;
    }

    /// <summary>Where new content goes.</summary>
    public async Task<long> FindAsync(ContentOwner owner)
    {
        if (owner.IsShare || !_isAnyChosen)
            return Default;
        // A container that does not exist is noticed later, by the change that would add the blob.
        var place = await _database.ReadAsync(db => db.Scalar<long>("SELECT place_id FROM containers WHERE name = ?1", db.Key(owner.Root.Stored)));
        if (place == 0)
            return Default;
        if (_unchecked.TryGetValue(place, out var added))
        {
            try
            {
                await content.At(added.Bucket, added.Prefix).ClaimAsync(_storeId);
            }
            catch (StoreException ex)
            {
                throw new StorageUnavailableException(ex.Message, ex);
            }

            _unchecked.TryRemove(place, out _);
        }

        return place;
    }

    /// <summary>The choices of the containers of one store. The buckets are the same for all stores.</summary>
    public async Task<BucketChoices> DescribeAsync(StoreScope store)
    {
        var (places, containers) = await _database.ReadAsync(db => (
            KnownPlace.Read(db),
            db.Query("SELECT name, place_id FROM containers WHERE place_id IS NOT NULL AND expires IS NULL",
                row => (Key: ResourceKey.Load(KeyCodec.Read(row, 0)), Place: row.GetInt64(1)))));
        var buckets = places.ToDictionary(place => place.Place.Id, place => place.Place.Bucket);
        return new BucketChoices(Options.Bucket, [.. buckets.Values.Append(Options.Bucket).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            containers.Where(container => container.Key.Store == store)
                .ToDictionary(container => container.Key.Name, container => buckets[container.Place], StringComparer.Ordinal));
    }

    /// <summary>
    /// Changes where the new content of a container goes. The bucket has to exist, and is tried out before anything
    /// changes. Returns false when there is no such container.
    /// </summary>
    /// <param name="container">Null to find out whether the bucket can be used, for a container that is not there yet.</param>
    /// <param name="bucket">Null for the one of the settings, whichever that is in the future.</param>
    public async Task<bool> ChooseAsync(ResourceKey? container, string? bucket)
    {
        await _changing.WaitAsync();
        try
        {
            long? place = bucket is null || bucket.Equals(Options.Bucket, StringComparison.Ordinal) ? null : await AddAsync(bucket);
            if (container is not { } key)
                return true;
            if (place is not null)
                _isAnyChosen = true;
            return await _database.WriteAsync(db =>
            {
                var id = db.Scalar<long>("SELECT id FROM containers WHERE name = ?1", db.Key(key.Stored));
                if (id != 0)
                    db.Execute("UPDATE containers SET place_id = ?2 WHERE id = ?1", id, place);
                return id != 0;
            });
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>The rules of AWS, and those of older buckets, which some compatible services still allow.</summary>
    public static bool IsBucketName(string name) => name.Length is >= 3 and <= 63 && char.IsAsciiLetterOrDigit(name[0]) &&
        char.IsAsciiLetterOrDigit(name[^1]) && name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '.' or '-' or '_');

    public void Dispose() => _changing.Dispose();

    private async Task<long> AddAsync(string bucket)
    {
        var target = content.At(bucket, Options.Prefix);
        // Whose it is comes first, so that nothing is ever written into the bucket of someone else.
        await target.BelongsToAsync(_storeId);
        await target.TryOutAsync();
        await target.ClaimAsync(_storeId);
        var id = await _database.WriteAsync(db => Register(db, KnownPlace.Read(db), bucket, Options.Prefix));
        content.Use(new ContentPlace(id, bucket, Options.Prefix));
        _unchecked.TryRemove(id, out _);
        return id;
    }

    // The names are compared here, because some databases would not see a difference between upper and lower case.
    private static long Register(WriteDb db, List<KnownPlace> known, string bucket, string prefix) =>
        known.Find(place => place.Place.Is(bucket, prefix))?.Place.Id ??
        db.Insert("INSERT INTO content_places(bucket, prefix) VALUES(?1, ?2)", bucket, prefix);

    private static async Task RequireOwnAsync(S3ContentStore content, ContentPlace place, string? storeId)
    {
        var bucket = content.At(place.Bucket, place.Prefix);
        var found = await bucket.ReadStoreIdAsync();
        if (found is null)
            throw new StoreException($"{bucket.Description} has no store.id, but the metadata belong to a store with content there. Restore store.id, or the bucket. Nothing was changed.");
        if (!string.Equals(found, storeId, StringComparison.Ordinal))
            throw new StoreException($"The metadata and the content in {bucket.Description} belong to different stores. Restore a matching pair. Nothing was changed.");
    }

    private static async Task<bool> IsOwnAsync(S3ContentStore content, ContentPlace place, string? storeId)
    {
        try
        {
            return await content.At(place.Bucket, place.Prefix).ReadStoreIdAsync() is { } found && string.Equals(found, storeId, StringComparison.Ordinal);
        }
        catch (StorageUnavailableException)
        {
            return false;
        }
    }
}
