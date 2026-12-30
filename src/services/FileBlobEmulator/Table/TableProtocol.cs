using System.Text;
using System.Text.Json;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Table;

/// <summary>Table service: routing and operations on tables. Entities and batches are in the other parts.</summary>
public sealed partial class TableProtocol(StorageEngine storage, ServiceProperties properties, RequestAuthenticator authenticator, Accounts accounts)
    : IStorageProtocol
{
    private const int MaxResultsPerPage = 1000;

    // Permissions follow the SAS tables of the public protocol.
    private static readonly Operation QueryTablesOperation = new("QueryTables", "", "c", "l") { HandlerChecksRights = true };
    private static readonly Operation GetTableOperation = new("GetTable", "", "c", "l");
    private static readonly Operation CreateTableOperation = new("CreateTable", "", "c", "cw", IsWrite: true) { HandlerChecksRights = true };
    private static readonly Operation DeleteTableOperation = new("DeleteTable", "", "c", "d", IsWrite: true);
    private static readonly Operation GetAclOperation = new("GetTableAcl", "", "c", "");
    private static readonly Operation SetAclOperation = new("SetTableAcl", "", "c", "", IsWrite: true);
    private static readonly Operation QueryOperation = new("QueryEntities", "r", "o", "r");
    private static readonly Operation InsertOperation = new("InsertEntity", "a", "o", "a", IsWrite: true);
    private static readonly Operation UpdateOperation = new("UpdateEntity", "u", "o", "u", IsWrite: true);
    private static readonly Operation UpsertOperation = new("InsertOrUpdateEntity", "au", "o", "au", IsWrite: true) { NeedsAllPermissions = true };
    private static readonly Operation DeleteOperation = new("DeleteEntity", "d", "o", "d", IsWrite: true);
    private static readonly Operation BatchOperation = new("Batch", "", "o", "", IsWrite: true) { AnyPermission = true, HandlerChecksRights = true };

    public ServiceKind Kind => ServiceKind.Table;

    public async Task<ResourceAccess?> LoadAccessAsync(ResourceKey resource) =>
        await storage.Database.ReadAsync(db => db.FindTable(resource)) is { } table ? new ResourceAccess(null, table.Policies) : null;

    public Task WriteErrorAsync(HttpContext http, StorageException failure, string requestId) =>
        TableJson.WriteAsync(http, failure.Status, MetadataLevel.Minimal, json => TableJson.WriteError(json, failure, requestId));

    public OperationRoute Resolve(StorageRequest request)
    {
        if (request.Resource is null)
            return properties.Resolve(request) ?? throw Unsupported();
        if (request.Resource is "$batch" && HttpMethods.IsPost(request.Method))
            return new OperationRoute(BatchOperation, SubmitBatch);

        var target = TableTarget.Parse(request.Resource);
        var method = MethodOf(request);
        if (target.Table.Equals("Tables", StringComparison.OrdinalIgnoreCase))
        {
            return (method, target.Name) switch
            {
                ("GET", null) => new OperationRoute(QueryTablesOperation, QueryTables),
                ("POST", null) => new OperationRoute(CreateTableOperation, CreateTable),
                ("GET", { } name) => new OperationRoute(GetTableOperation with { Target = name }, (_, _) => GetTable(request, name)),
                ("DELETE", { } name) => new OperationRoute(DeleteTableOperation with { Target = name }, (_, _) => DeleteTable(request, name)),
                _ => throw Unsupported()
            };
        }

        if (request.Query("comp") is "acl")
        {
            return method switch
            {
                "GET" or "HEAD" => new OperationRoute(GetAclOperation, GetTableAcl),
                "PUT" => new OperationRoute(SetAclOperation, SetTableAcl),
                _ => throw Unsupported()
            };
        }

        if (method is "GET")
        {
            return new OperationRoute(QueryOperation, target.PartitionKey is null
                ? (_, grant) => QueryEntities(request, grant, target.Table)
                : (_, grant) => GetEntity(request, grant, target));
        }

        return new OperationRoute(ChangeOperation(request, method, target), async (_, grant) =>
        {
            var change = await ReadChangeAsync(request);
            await WriteChangeAsync(change, await storage.Database.WriteAsync(db => Apply(db, change, grant)));
        });
    }

    /// <summary>Old clients send MERGE as a POST with a method header, because proxies used to block it.</summary>
    private static string MethodOf(StorageRequest request) =>
        HttpMethods.IsPost(request.Method) && request.Header("X-HTTP-Method") is { Length: > 0 } method ? method.ToUpperInvariant() : request.Method;

    private async Task QueryTables(StorageRequest request, Grant grant)
    {
        var filter = TableFilter.Parse(request.Query("$filter"));
        var limit = PageSize(request);
        var level = TableJson.LevelOf(request);
        var start = DecodeKey(request, "NextTableName") ?? "";
        var names = await storage.Database.ReadAsync(db => db.TablesFrom(request.Store, start).Select(table => table.Name).Where(grant.Sees(request))
            .Where(name => filter.Matches(property => property is "TableName" ? new EdmValue(EdmType.String, name) : null))
            .Take(limit + 1).ToList());
        if (names.Count > limit)
            request.Http.Response.Headers["x-ms-continuation-NextTableName"] = EncodeKey(names[limit]);
        await TableJson.WriteAsync(request.Http, 200, level, json =>
        {
            if (level != MetadataLevel.None)
                json.WriteString("odata.metadata", request.Endpoint + "/$metadata#Tables");
            json.WriteStartArray("value");
            foreach (var name in names.Take(limit))
            {
                json.WriteStartObject();
                TableJson.WriteTable(json, name, request.Endpoint, request.Account, level);
                json.WriteEndObject();
            }

            json.WriteEndArray();
        });
    }

    private async Task GetTable(StorageRequest request, string name)
    {
        var table = await storage.Database.ReadAsync(db => db.GetTable(request.Store.Resource(name)));
        await WriteTableAsync(request, 200, table.Name);
    }

    private async Task CreateTable(StorageRequest request, Grant grant)
    {
        using var body = await ReadJsonAsync(request);
        var name = body.RootElement.TryGetProperty("TableName", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        CheckTableName(name);
        var key = request.Store.Resource(name);
        // The name is only in the body. Whoever can reach a table that exists is told so, like for Operation.AlreadyExistsCode.
        RequestAuthenticator.RequireRole(grant, request, name, Role.Reader);
        await storage.Database.WriteAsync(db =>
        {
            if (db.FindTable(key) is not null)
                throw new StorageException(409, "TableAlreadyExists", "The table specified already exists.");
            RequestAuthenticator.RequireRole(grant, request, name, Role.Manager);
            db.InsertTable(key);
        });
        request.Http.Response.Headers.Location = $"{request.Endpoint}/Tables('{name}')";
        if (WantsNoContent(request))
            request.Http.Response.StatusCode = 204;
        else
            await WriteTableAsync(request, 201, name);
    }

    private static async Task WriteTableAsync(StorageRequest request, int status, string name)
    {
        var level = TableJson.LevelOf(request);
        await TableJson.WriteAsync(request.Http, status, level, json =>
        {
            if (level != MetadataLevel.None)
                json.WriteString("odata.metadata", request.Endpoint + "/$metadata#Tables/@Element");
            TableJson.WriteTable(json, name, request.Endpoint, request.Account, level);
        });
    }

    private async Task DeleteTable(StorageRequest request, string name)
    {
        await storage.Database.WriteAsync(db => db.DeleteTable(
            (db.FindTable(request.Store.Resource(name)) ?? throw new StorageException(404, "ResourceNotFound", "The specified resource does not exist.")).Id));
        request.Http.Response.StatusCode = 204;
    }

    private async Task GetTableAcl(StorageRequest request, Grant grant) => await XmlBody.WriteAsync(request.Http, 200,
        AccessPolicies.ToXml((await storage.Database.ReadAsync(db => db.GetTable(request.Key))).Policies));

    private async Task SetTableAcl(StorageRequest request, Grant grant)
    {
        var policies = AccessPolicies.FromXml(await XmlBody.ReadAsync(request));
        await storage.Database.WriteAsync(db => db.SaveTable(db.GetTable(request.Key) with { Policies = policies }));
        request.Http.Response.StatusCode = 204;
    }

    /// <summary>Reports whether the client asked for an empty reply, and confirms the preference.</summary>
    private static bool WantsNoContent(StorageRequest request)
    {
        if (request.Header("Prefer") is not ("return-no-content" or "return-content"))
            return false;
        request.Http.Response.Headers["Preference-Applied"] = request.Header("Prefer");
        return request.Header("Prefer") is "return-no-content";
    }

    private static int PageSize(StorageRequest request) => request.LongQuery("$top") switch
    {
        null => MaxResultsPerPage,
        >= 1 and <= MaxResultsPerPage and var top => (int)top,
        _ => throw new StorageException(400, "InvalidInput", "One of the request inputs is not valid. $top must be between 1 and 1000.")
    };

    // Continuation values travel in headers and URLs, where keys with special characters would not survive.
    private static string EncodeKey(string key) => "1!" + Convert.ToBase64String(Encoding.UTF8.GetBytes(key));

    private static string? DecodeKey(StorageRequest request, string name)
    {
        if (request.Query(name) is not { } text)
            return null;
        var bytes = new byte[text.Length];
        return text.StartsWith("1!", StringComparison.Ordinal) && Convert.TryFromBase64String(text[2..], bytes, out var length)
            ? Encoding.UTF8.GetString(bytes, 0, length)
            : throw StorageException.InvalidQuery(name, text);
    }

    private static void CheckTableName(string name)
    {
        if (name.Length is < 3 or > 63)
            throw StorageException.OutOfRange("The specified resource name length is not within the permissible limits.");
        if (!char.IsAsciiLetter(name[0]) || !name.All(char.IsAsciiLetterOrDigit) || name.Equals("tables", StringComparison.OrdinalIgnoreCase))
            throw new StorageException(400, "InvalidResourceName", "The specified resource name contains invalid characters.");
    }

    private static async Task<JsonDocument> ReadJsonAsync(StorageRequest request)
    {
        using var buffer = new MemoryStream();
        await XmlBody.CopyLimitedAsync(request.Http.Request.Body, buffer, request.Aborted);
        BodyChecksums.Verify(request, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        try
        {
            var document = JsonDocument.Parse(buffer.Length == 0 ? "{}"u8.ToArray() : buffer.ToArray());
            return document.RootElement.ValueKind == JsonValueKind.Object ? document : throw new JsonException("The body must be an object.");
        }
        catch (JsonException ex)
        {
            throw new StorageException(400, "InvalidInput", "One of the request inputs is not valid. " + ex.Message);
        }
    }
}
