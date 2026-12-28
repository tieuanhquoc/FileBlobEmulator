using System.Security.Cryptography;
using Amazon.S3.Model;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Sends one body to one new object. A body that fits into one part is one request, a longer one is a multipart upload.
/// Nothing is written to the local disk.
/// </summary>
/// <param name="bucket">The bucket of the place.</param>
/// <param name="chunk">Address of the new object. No other upload may use it.</param>
/// <param name="buffers">Shared by all uploads.</param>
/// <param name="logger">For objects that a failed upload may leave behind.</param>
internal sealed class S3Upload(S3Bucket bucket, ChunkAddress chunk, UploadBuffers buffers, ILogger logger)
{
    // One upload must not take all large buffers. A few parts at once already hide the time S3 takes to answer.
    private const int ParallelParts = 4;

    private static readonly TimeSpan CleanupTime = TimeSpan.FromSeconds(10);

    private readonly string _key = bucket.KeyOf(chunk);

    public async Task<NewChunk> RunAsync(Stream body, long maxLength, bool withCrc64, CancellationToken cancellationToken)
    {
        using var digest = new BodyDigest(withCrc64);
        UploadBuffer first;
        using (var small = await buffers.RentSmallAsync(cancellationToken))
        {
            await small.FillAsync(body, digest, maxLength, cancellationToken);
            if (!small.IsFull)
            {
                if (small.Length > 0)
                    await PutAsync(small, cancellationToken);
                return Result(digest);
            }

            first = await buffers.RentPartAsync(cancellationToken);
            first.Append(small.Content);
        }

        using (first)
        {
            await first.FillAsync(body, digest, maxLength, cancellationToken);
            if (first.IsFull)
                await PutPartsAsync(first, body, digest, maxLength, cancellationToken);
            else
                await PutAsync(first, cancellationToken);
        }

        return Result(digest);
    }

    private NewChunk Result(BodyDigest digest) => new(digest.Length > 0 ? chunk : null, digest.Length, digest.Md5(), digest.Crc64());

    private async Task PutAsync(UploadBuffer content, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = content.OpenRead();
            var request = new PutObjectRequest
            {
                BucketName = bucket.Name, Key = _key, InputStream = stream, MD5Digest = Checksum(content), UseChunkEncoding = false
            };
            await bucket.CallAsync((client, token) => client.PutObjectAsync(request, token), cancellationToken, content.Length);
        }
        catch
        {
            await CleanUpAsync(null);
            throw;
        }
    }

    private async Task PutPartsAsync(UploadBuffer first, Stream body, BodyDigest digest, long maxLength, CancellationToken cancellationToken)
    {
        var start = new InitiateMultipartUploadRequest { BucketName = bucket.Name, Key = _key };
        var upload = await bucket.CallAsync((client, token) => client.InitiateMultipartUploadAsync(start, token), cancellationToken);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var parts = new List<Task<PartETag>>();
        var part = first;
        try
        {
            while (part.Length > 0)
            {
                parts.Add(PutPartAsync(upload.UploadId, parts.Count + 1, part, stopping.Token));
                if (!part.IsFull)
                    break;
                if (parts.Count >= ParallelParts)
                    await parts[^ParallelParts];
                part = await buffers.RentPartAsync(cancellationToken);
                await part.FillAsync(body, digest, maxLength, cancellationToken);
            }

            var end = new CompleteMultipartUploadRequest
            {
                BucketName = bucket.Name, Key = _key, UploadId = upload.UploadId, PartETags = [.. await Task.WhenAll(parts)]
            };
            await bucket.CallAsync((client, token) => client.CompleteMultipartUploadAsync(end, token), cancellationToken);
        }
        catch
        {
            await stopping.CancelAsync();
            // Parts that are still on their way use buffers, and could arrive after the upload was aborted.
            await ((Task)Task.WhenAll(parts)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await CleanUpAsync(upload.UploadId);
            throw;
        }
        finally
        {
            part.Dispose();
        }
    }

    /// <summary>Sends one part and frees its buffer.</summary>
    private async Task<PartETag> PutPartAsync(string uploadId, int number, UploadBuffer part, CancellationToken cancellationToken)
    {
        using (part)
        {
            using var stream = part.OpenRead();
            var request = new UploadPartRequest
            {
                BucketName = bucket.Name, Key = _key, UploadId = uploadId, PartNumber = number, PartSize = part.Length,
                InputStream = stream, MD5Digest = Checksum(part), UseChunkEncoding = false
            };
            var response = await bucket.CallAsync((client, token) => client.UploadPartAsync(request, token), cancellationToken, part.Length);
            return new PartETag(number, response.ETag);
        }
    }

    /// <summary>
    /// Takes back a failed upload. S3 may have stored the object although its answer never arrived. The address was never
    /// given out, so nothing can refer to it.
    /// </summary>
    private async Task CleanUpAsync(string? uploadId)
    {
        using var timeout = new CancellationTokenSource(CleanupTime);
        try
        {
            if (uploadId is not null)
            {
                var abort = new AbortMultipartUploadRequest { BucketName = bucket.Name, Key = _key, UploadId = uploadId };
                await bucket.CallAsync((client, token) => client.AbortMultipartUploadAsync(abort, token), timeout.Token);
            }
        }
        catch (Exception ex)
        {
            // Often the upload is simply gone already.
            logger.LogWarning("Could not abort the multipart upload of {Key}: {Message}", _key, ex.Message);
        }

        try
        {
            await bucket.CallAsync((client, token) => client.DeleteObjectAsync(bucket.Name, _key, token), timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning("The failed upload {Key} may have left an object behind, the command verify would find it: {Message}", _key, ex.Message);
        }
    }

    // S3 refuses content that does not match, whatever happened to it on the way.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "Content-MD5 is what the protocol defines. It detects damage in transit and is no security control.")]
    private static string Checksum(UploadBuffer content) => Convert.ToBase64String(MD5.HashData(content.Content));
}
