using System.Text;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Blob;

/// <summary>Blob batch. Every part is authorized and runs on its own, the parts do not form a transaction.</summary>
public sealed partial class BlobProtocol
{
    private const int MaxBatchParts = 256;

    private async Task SubmitBatch(StorageRequest request, Grant grant)
    {
        var boundary = BatchBody.Boundary(request.Header("Content-Type"));
        using var body = new MemoryStream();
        await XmlBody.CopyLimitedAsync(request.Http.Request.Body, body, request.Aborted);
        var parts = BatchBody.Split(Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length), boundary).ConvertAll(BatchBody.ParseRequest);
        if (parts.Count is 0 or > MaxBatchParts)
            throw BatchBody.Invalid($"A batch needs 1 to {MaxBatchParts} requests.");

        // Only these two are defined for a batch. Checked before any part runs, and it rules out nested batches.
        if (!parts.TrueForAll(part => HttpMethods.IsDelete(part.Method) ||
                (HttpMethods.IsPut(part.Method) && part.Target.Contains("comp=tier", StringComparison.OrdinalIgnoreCase))))
            throw BatchBody.Invalid("A batch may only contain Delete Blob and Set Blob Tier requests.");

        var dispatcher = request.Http.RequestServices.GetRequiredService<StorageDispatcher>();
        var responseBoundary = "batchresponse_" + Guid.NewGuid();
        var response = new StringBuilder();
        foreach (var part in parts)
        {
            var http = StorageDispatcher.CreateContext(request, part.Method, part.Target);
            foreach (var (name, value) in part.Headers)
                http.Request.Headers.Append(name, value);
            http.Request.Host = request.Http.Request.Host;
            await dispatcher.HandleAsync(http, Kind, mount: request.Mount);
            BatchBody.AppendResponse(response, responseBoundary, part.ContentId, http);
        }

        response.Append("--").Append(responseBoundary).Append("--\r\n");
        var bytes = Encoding.UTF8.GetBytes(response.ToString());
        request.Http.Response.StatusCode = 202;
        request.Http.Response.ContentType = "multipart/mixed; boundary=" + responseBoundary;
        request.Http.Response.ContentLength = bytes.Length;
        await request.Http.Response.Body.WriteAsync(bytes, request.Aborted);
    }
}
