using System.Data.Common;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage;

/// <summary>
/// Looks at a store without changing it, also while a server uses it. For the commands that check a store or copy it.
/// </summary>
internal sealed class StoreReader(SqlDialect dialect, IContentStore content, ILogger logger)
{
    public const int MaxReported = 100;

    public IContentStore Content => content;

    /// <summary>Throws when this program cannot read the store. Returns its identity.</summary>
    public async Task<string> CheckAsync()
    {
        var state = dialect.Inspect();
        if (state.Version != Schema.Version)
            throw new StoreException($"The metadata in {dialect.Description} has schema version {state.Version} instead of {Schema.Version}. Start the server on it once.");
        if (content is not S3ContentStore s3)
        {
            return await content.ReadStoreIdAsync() is { } id && string.Equals(id, state.StoreId, StringComparison.Ordinal)
                ? id
                : throw new StoreException($"The metadata in {dialect.Description} and the content in {content.Description} belong to different stores.");
        }

        // The settings do not matter here, the store itself knows where its content is.
        var places = Read(KnownPlace.Read);
        if (state.StoreId is not { } storeId || places.Count == 0)
            throw new StoreException($"The metadata in {dialect.Description} do not say where the content is. Start the server on the store once.");
        foreach (var place in await ContentPlaces.OpenForReadingAsync(s3, storeId, places))
            logger.LogWarning("{Place} cannot be read or does not belong to this store any more. No content of this store is there", s3.At(place.Bucket, place.Prefix).Description);
        return storeId;
    }

    /// <summary>Like <see cref="Read{T}"/>, for a query that returns addresses of content. A running server can add places.</summary>
    public T ReadAddresses<T>(Func<Db, T> query)
    {
        var (result, places) = Read(db => (query(db), content is S3ContentStore ? KnownPlace.Read(db) : []));
        foreach (var place in places.Where(place => place.HasContent))
            ((S3ContentStore)content).Use(place.Place);
        return result;
    }

    /// <summary>Runs a query on a connection of its own, in which everything it reads is from the same moment.</summary>
    public T Read<T>(Func<Db, T> query)
    {
        using var db = new Db(dialect.Connect(forWriting: false), dialect);
        db.BeginRead();
        var result = query(db);
        db.EndRead();
        return result;
    }

    /// <summary>Names the blobs and files that cannot be read any more, because content they need is gone.</summary>
    public void ReportLost(string problem, IReadOnlyCollection<string> chunks)
    {
        if (chunks.Count == 0)
            return;
        logger.LogError("{Count} pieces of content are {Problem}. Reading the blobs that use them fails", chunks.Count, problem);
        foreach (var chunk in chunks.Take(MaxReported))
        {
            var users = Read(db => Users(db, chunk));
            logger.LogError("{Id} is used by {Users}", chunk, users.Count > 0 ? string.Join(", ", users) : "a block that was not committed");
        }
    }

    private static List<string> Users(Db db, string chunk)
    {
        static string Blob(DbDataReader row) => $"{KeyCodec.Read(row, 0)}/{KeyCodec.Read(row, 1, 2)}";
        var blobs = db.Query(
            """
            SELECT containers.name, blobs.name, blobs.full_name FROM extents
              JOIN blobs ON blobs.id = extents.blob_id JOIN containers ON containers.id = blobs.container_id
              WHERE extents.chunk_id = ?1
            """, Blob, chunk);
        var files = db.Query(
            """
            SELECT shares.name, share_items.label FROM share_extents
              JOIN share_items ON share_items.share_id = share_extents.share_id AND share_items.item_id = share_extents.item_id
              JOIN shares ON shares.id = share_extents.share_id
              WHERE share_extents.chunk_id = ?1
            """, row => $"file {row.GetString(1)} in share {KeyCodec.Read(row, 0)}", chunk);
        return [.. blobs.Concat(files).Distinct(StringComparer.Ordinal).Take(5)];
    }
}
