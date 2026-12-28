using System.Text;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Table;

/// <summary>Entity group transactions: all changes of a batch happen, or none.</summary>
public sealed partial class TableProtocol
{
    private const int MaxBatchChanges = 100;

    private async Task SubmitBatch(StorageRequest request, Grant grant)
    {
        var boundary = BatchBody.Boundary(request.Header("Content-Type"));
        using var buffer = new MemoryStream();
        await XmlBody.CopyLimitedAsync(request.Http.Request.Body, buffer, request.Aborted);
        var parts = BatchBody.Split(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), boundary);
        if (parts.Count != 1)
            throw BatchBody.Invalid("A batch needs exactly one change set or one query.");

        var response = new StringBuilder();
        var responseBoundary = "batchresponse_" + Guid.NewGuid();
        var contentType = BatchBody.ContentType(parts[0]);
        if (contentType?.StartsWith("multipart/mixed", StringComparison.OrdinalIgnoreCase) == true)
        {
            var changes = BatchBody.Split(BatchBody.Content(parts[0]), BatchBody.Boundary(contentType)).ConvertAll(BatchBody.ParseRequest);
            var innerBoundary = "changesetresponse_" + Guid.NewGuid();
            response.Append("--").Append(responseBoundary).Append("\r\nContent-Type: multipart/mixed; boundary=").Append(innerBoundary).Append("\r\n\r\n");
            await RunChangesAsync(request, grant, changes, response, innerBoundary);
            response.Append("--").Append(innerBoundary).Append("--\r\n");
        }
        else
        {
            var part = BatchBody.ParseRequest(parts[0]);
            var query = OpenPart(request, part);
            if (query.Method is not "GET")
                throw BatchBody.Invalid("Changes in a batch must be inside a change set.");
            try
            {
                var route = Resolve(query);
                await route.Handler(query, await AuthorizePartAsync(request, grant, query, route.Operation));
            }
            catch (StorageException ex)
            {
                await WriteErrorAsync(query.Http, ex, request.RequestId);
            }

            BatchBody.AppendResponse(response, responseBoundary, part.ContentId, query.Http);
        }

        response.Append("--").Append(responseBoundary).Append("--\r\n");
        var bytes = Encoding.UTF8.GetBytes(response.ToString());
        request.Http.Response.StatusCode = 202;
        request.Http.Response.ContentType = "multipart/mixed; boundary=" + responseBoundary;
        request.Http.Response.ContentLength = bytes.Length;
        await request.Http.Response.Body.WriteAsync(bytes, request.Aborted);
    }

    private async Task RunChangesAsync(StorageRequest request, Grant grant, List<BatchPart> parts, StringBuilder response, string boundary)
    {
        // The position of the failed change is part of the error message. Clients read it from there.
        var index = 0;
        HttpContext? current = null;
        try
        {
            if (parts.Count is 0 or > MaxBatchChanges)
                throw BatchBody.Invalid($"A change set needs 1 to {MaxBatchChanges} changes.");
            var changes = new List<(EntityChange Change, Grant Grant)>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (; index < parts.Count; index++)
            {
                var part = OpenPart(request, parts[index]);
                current = part.Http;
                if (part.Resource is null || part.Resource is "$batch")
                    throw BatchBody.Invalid("Batches cannot be nested.");
                var operation = ChangeOperation(part, MethodOf(part), TableTarget.Parse(part.Resource));
                var partGrant = await AuthorizePartAsync(request, grant, part, operation);
                var change = await ReadChangeAsync(part);
                if (changes.Count > 0 && (!changes[0].Change.PartitionKey.Equals(change.PartitionKey, StringComparison.Ordinal) ||
                                          !changes[0].Change.Table.Equals(change.Table, StringComparison.OrdinalIgnoreCase)))
                    throw new StorageException(400, "CommandsInBatchActOnDifferentPartitions", "All commands in a batch must operate on same entity group.");
                if (!keys.Add(change.RowKey))
                    throw new StorageException(400, "InvalidDuplicateRow", "The batch request contains multiple changes with same row key. An entity can appear only once in a batch request.");
                changes.Add((change, partGrant));
            }

            index = 0;
            var saved = await storage.Database.WriteAsync(db =>
            {
                index = 0;
                var rows = new List<EntityRow?>(changes.Count);
                foreach (var (change, partGrant) in changes)
                {
                    rows.Add(Apply(db, change, partGrant));
                    index++;
                }

                return rows;
            });
            for (var position = 0; position < changes.Count; position++)
            {
                await WriteChangeAsync(changes[position].Change, saved[position]);
                BatchBody.AppendResponse(response, boundary, parts[position].ContentId, changes[position].Change.Request.Http);
            }
        }
        catch (StorageException ex)
        {
            var failed = StorageDispatcher.CreateContext(request, "POST", "/");
            await WriteErrorAsync(failed, new StorageException(ex.Status, ex.Code, $"{index}:{ex.Message}"), request.RequestId);
            BatchBody.AppendResponse(response, boundary, current is null || index >= parts.Count ? null : parts[index].ContentId, failed);
        }
    }

    private StorageRequest OpenPart(StorageRequest outer, BatchPart part)
    {
        var http = StorageDispatcher.CreateContext(outer, part.Method, part.Target);
        foreach (var (name, value) in part.Headers)
            http.Request.Headers.Append(name, value);
        // The batch as a whole is authorized, see AuthorizePartAsync.
        http.Request.Headers.Remove("Authorization");
        http.Request.Host = outer.Http.Request.Host;
        http.Request.Body = new MemoryStream(part.Body);
        var request = StorageRequest.Parse(http, Kind, account.Name, outer.Mount);
        return request.Account.Equals(outer.Account, StringComparison.Ordinal)
            ? request
            : throw BatchBody.Invalid("All parts of a batch must use the same account.");
    }

    /// <summary>
    /// Parts have no credentials of their own. A SAS on the batch is checked again for each part, because it may cover
    /// only some tables, keys or kinds of change.
    /// </summary>
    private Task<Grant> AuthorizePartAsync(StorageRequest outer, Grant grant, StorageRequest part, Operation operation) =>
        authenticator.AuthorizeAsync(part.WithQueryOf(outer), operation, LoadAccessAsync, grant);
}
