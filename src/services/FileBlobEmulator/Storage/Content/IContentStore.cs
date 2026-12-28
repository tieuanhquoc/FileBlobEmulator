namespace FileBlobEmulator.Storage.Content;

/// <summary>Content that is stored but not yet referenced by metadata. An empty body has no address.</summary>
public sealed record NewChunk(ChunkAddress? Address, long Length, byte[] Md5, byte[]? Crc64);

/// <summary>What the last start found in the content store.</summary>
public sealed record RecoveryReport(int Quarantined, int Restored, IReadOnlyList<string> MissingChunks)
{
    public static readonly RecoveryReport Nothing = new(0, 0, []);
}

/// <summary>
/// Holds immutable pieces of content under ids that are used only once. It does not know which of them are in use.
/// Only <see cref="ChunkStore"/> decides about deleting, because only the metadata can tell.
/// </summary>
public interface IContentStore : IAsyncDisposable
{
    /// <summary>Where the content is, for messages. Never contains credentials.</summary>
    string Description { get; }

    /// <summary>Every <see cref="ChunkAddress.Place"/> in use. Each can fail while the others work.</summary>
    IReadOnlyCollection<long?> Places { get; }

    /// <summary>Streams a body to a new chunk. When this returns, the content is on stable storage.</summary>
    /// <param name="owner">What the content belongs to. A store that does not show names ignores it.</param>
    /// <param name="place">Where to put it, see <see cref="ChunkAddress.Place"/>.</param>
    /// <param name="body">Content to store.</param>
    /// <param name="maxLength">The body is rejected once it exceeds this many bytes.</param>
    /// <param name="withCrc64">Also compute the CRC-64 checksum.</param>
    /// <param name="cancellationToken">Aborts the copy. Nothing is left under the id.</param>
    Task<NewChunk> WriteAsync(ContentOwner owner, long? place, Stream body, long maxLength, bool withCrc64, CancellationToken cancellationToken);

    /// <summary>Opens a part of a chunk. Fails at once when the chunk is missing.</summary>
    Task<Stream> OpenReadAsync(ChunkAddress chunk, long offset, long length, CancellationToken cancellationToken);

    /// <summary>Deletes a chunk. A chunk that is already gone counts as deleted.</summary>
    Task DeleteAsync(ChunkAddress chunk, CancellationToken cancellationToken);

    /// <summary>The identity shared with the metadata, or null when none was written yet.</summary>
    Task<string?> ReadStoreIdAsync();

    /// <summary>True when the store holds content, or anything else that this server did not put there.</summary>
    Task<bool> HasContentAsync();

    /// <summary>Called once the metadata is known to belong to this store. Nothing is changed before.</summary>
    Task PrepareAsync(string storeId);

    /// <summary>Settles writes that were interrupted by the end of the last server. Never deletes anything.</summary>
    /// <param name="knownIds">Loads the ids the metadata knows, including those that are waiting to be deleted.</param>
    Task<RecoveryReport> RecoverAsync(Func<Task<KnownChunks>> knownIds);

    /// <summary>
    /// Lists all chunks in any order. Only <see cref="StoreVerification"/> needs it, and it deletes nothing. A server can
    /// add and delete chunks meanwhile, and those may be listed or not.
    /// </summary>
    IAsyncEnumerable<StoredContent> ListAsync();
}

/// <param name="Chunk">Where it was found.</param>
/// <param name="Length">Number of bytes that are really there.</param>
/// <param name="WrittenAt">UTC time at which it was stored.</param>
/// <param name="IsInOtherStore">
/// Below another store.id. It can still belong to this store, but when it does not, it is none of its business.
/// </param>
public sealed record StoredContent(ChunkAddress Chunk, long Length, DateTime WrittenAt, bool IsInOtherStore = false);

/// <param name="InUse">Chunks that blobs or staged blocks refer to.</param>
/// <param name="Released">Chunks whose deletion was committed but maybe not carried out.</param>
public sealed record KnownChunks(HashSet<string> InUse, HashSet<string> Released);
