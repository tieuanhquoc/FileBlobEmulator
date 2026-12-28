using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace FileBlobEmulator.Storage.Content;

/// <summary>Content files named by GUID in the data directory. A file is written once and never changed.</summary>
public sealed class DiskContentStore(DataDirectory directory, ILogger<DiskContentStore> logger) : IContentStore
{
    private const int BufferSize = 128 * 1024;

    public string Description => $"'{directory.Root}'";

    public IReadOnlyCollection<long?> Places { get; } = [null];

    public async Task<NewChunk> WriteAsync(ContentOwner owner, long? place, Stream body, long maxLength, bool withCrc64, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var incoming = Path.Combine(directory.Incoming, id);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var digest = new BodyDigest(withCrc64);
        try
        {
            var file = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                int read;
                while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    digest.Append(buffer.AsSpan(0, read));
                    if (digest.Length > maxLength)
                        throw new BodyTooLargeException(maxLength);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                if (digest.Length > 0)
                    await Task.Run(() => file.Flush(flushToDisk: true), cancellationToken);
            }

            if (digest.Length == 0)
            {
                DeletePartial(incoming);
                return new NewChunk(null, 0, digest.Md5(), digest.Crc64());
            }

            await Task.Run(() => DurableFileSystem.Move(incoming, directory.PathOf(id)), CancellationToken.None);
            return new NewChunk(new ChunkAddress(id, null, null), digest.Length, digest.Md5(), digest.Crc64());
        }
        catch
        {
            DeletePartial(incoming);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public Task<Stream> OpenReadAsync(ChunkAddress chunk, long offset, long length, CancellationToken cancellationToken) =>
        Task.FromResult<Stream>(new FileStream(directory.PathOf(chunk.Id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            BufferSize, useAsync: true) { Position = offset });

    public Task DeleteAsync(ChunkAddress chunk, CancellationToken cancellationToken)
    {
        DeleteFile(directory.PathOf(chunk.Id));
        return Task.CompletedTask;
    }

    public async Task<string?> ReadStoreIdAsync() =>
        File.Exists(directory.StoreIdPath) ? (await File.ReadAllTextAsync(directory.StoreIdPath)).Trim() : null;

    public Task<bool> HasContentAsync() => Task.FromResult(
        Directory.Exists(directory.Chunks) && Directory.EnumerateFiles(directory.Chunks, "*", SearchOption.AllDirectories).Any());

    public Task PrepareAsync(string storeId)
    {
        directory.CreateContentFolders();
        if (!File.Exists(directory.StoreIdPath))
            DurableFileSystem.CreateText(directory.StoreIdPath, storeId);
        return Task.CompletedTask;
    }

    public async Task<RecoveryReport> RecoverAsync(Func<Task<KnownChunks>> knownIds) =>
        StorageRecovery.Run(directory, await knownIds(), logger);

    public IAsyncEnumerable<StoredContent> ListAsync()
    {
        var files = new DirectoryInfo(directory.Chunks);
        return (files.Exists ? files.EnumerateFiles("*", SearchOption.AllDirectories) : [])
            .Select(Describe).OfType<StoredContent>().ToAsyncEnumerable();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Null when a server that uses the store has deleted the file since its name was read.</summary>
    private static StoredContent? Describe(FileInfo file)
    {
        try
        {
            return new StoredContent(new ChunkAddress(file.Name, null, null), file.Length, file.LastWriteTimeUtc);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private void DeletePartial(string path)
    {
        try
        {
            DeleteFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next start moves it to quarantine.
            logger.LogWarning(ex, "Could not delete the unfinished file {Path}", path);
        }
    }

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs",
        Justification = "The file was never registered, or the transaction that dropped its last reference has committed.")]
    private static void DeleteFile(string path) => File.Delete(path);
}
