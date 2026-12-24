namespace FileBlobEmulator.Storage;

/// <summary>Raised when starting could damage or hide existing data. The server must not continue.</summary>
public sealed class StoreException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The database or the content store cannot be reached. Nothing was changed, so the client can simply try again.
/// </summary>
public sealed class StorageUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The connection was lost while a transaction was being committed, and it could not be found out whether it took
/// effect. Content that belongs to the change must be kept.
/// </summary>
public sealed class CommitUnknownException(Exception inner)
    : Exception("It is unknown whether the metadata transaction was committed.", inner);

/// <summary>
/// A change failed and could not be undone alone, usually because the connection is gone. The whole transaction has to
/// be given up.
/// </summary>
internal sealed class TransactionLostException(Exception inner) : Exception("The transaction cannot be continued.", inner);

public sealed class BodyTooLargeException(long maxLength) : Exception($"The body exceeds {maxLength} bytes.")
{
    public long MaxLength { get; } = maxLength;
}
