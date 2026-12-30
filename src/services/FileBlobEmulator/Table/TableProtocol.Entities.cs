using System.Text.Json;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Table;

/// <summary>Reading and changing entities.</summary>
public sealed partial class TableProtocol
{
    // Limits of the public data model.
    private const int MaxKeyLength = 1024;
    private const int MaxProperties = 252;
    private const int MaxPropertyNameLength = 255;
    private const int MaxEntityBytes = 1024 * 1024;

    private enum ChangeKind
    {
        Insert,
        Replace,
        Merge,
        Delete
    }

    /// <summary>A change that has been read and checked, ready to run alone or as part of a batch.</summary>
    private sealed record EntityChange(
        StorageRequest Request, string Table, string PartitionKey, string RowKey, ChangeKind Kind, string? IfMatch, Dictionary<string, EdmValue> Properties);

    private async Task QueryEntities(StorageRequest request, Grant grant, string tableName)
    {
        var filter = TableFilter.Parse(request.Query("$filter"));
        var limit = PageSize(request);
        var level = TableJson.LevelOf(request);
        var select = request.Query("$select")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (select is ["*"])
            select = null;
        var next = (Partition: DecodeKey(request, "NextPartitionKey"), Row: DecodeKey(request, "NextRowKey"));
        var (start, startRow) = next.Partition is not null
            ? (next.Partition, next.Row ?? "")
            : (filter.StartPartition ?? "", filter.StartRow ?? "");
        // The filter bounds are only a shortcut, so they use the same rules as the range of a SAS.
        var bounds = new KeyRange(null, null, filter.EndPartition, filter.EndRow);
        var (table, found) = await storage.Database.ReadAsync(db =>
        {
            var row = db.GetTable(request.Store.Resource(tableName));
            var rows = db.EntitiesFrom(row.Id, start, startRow, Math.Min(limit + 1, KeyOrder.PageSize))
                .TakeWhile(entity => !bounds.IsPast(entity.PartitionKey, entity.RowKey) &&
                                     grant.Range?.IsPast(entity.PartitionKey, entity.RowKey) != true)
                .Where(entity => grant.Range?.Contains(entity.PartitionKey, entity.RowKey) != false && filter.Matches(entity.Find));
            return (row, rows.Take(limit + 1).ToList());
        });

        if (found.Count > limit)
        {
            request.Http.Response.Headers["x-ms-continuation-NextPartitionKey"] = EncodeKey(found[limit].PartitionKey);
            request.Http.Response.Headers["x-ms-continuation-NextRowKey"] = EncodeKey(found[limit].RowKey);
        }

        await TableJson.WriteAsync(request.Http, 200, level, json =>
        {
            if (level != MetadataLevel.None)
                json.WriteString("odata.metadata", $"{request.Endpoint}/$metadata#{table.Name}");
            json.WriteStartArray("value");
            foreach (var entity in found.Take(limit))
            {
                json.WriteStartObject();
                TableJson.WriteEntity(json, entity, request, table.Name, level, select);
                json.WriteEndObject();
            }

            json.WriteEndArray();
        });
    }

    private async Task GetEntity(StorageRequest request, Grant grant, TableTarget target)
    {
        CheckRange(grant, target.PartitionKey!, target.RowKey!);
        var select = request.Query("$select")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var (table, entity) = await storage.Database.ReadAsync(db =>
        {
            var row = db.GetTable(request.Store.Resource(target.Table));
            return (row, db.GetEntity(row.Id, target.PartitionKey!, target.RowKey!));
        });
        await WriteEntityAsync(request, 200, table.Name, entity, select);
    }

    private static async Task WriteEntityAsync(StorageRequest request, int status, string table, EntityRow entity, string[]? select)
    {
        var level = TableJson.LevelOf(request);
        request.Http.Response.Headers.ETag = entity.ETag;
        await TableJson.WriteAsync(request.Http, status, level, json =>
        {
            if (level != MetadataLevel.None)
                json.WriteString("odata.metadata", $"{request.Endpoint}/$metadata#{table}/@Element");
            TableJson.WriteEntity(json, entity, request, table, level, select);
        });
    }

    /// <summary>The permission a change needs. Without If-Match, replace and merge also create the entity.</summary>
    private static Operation ChangeOperation(StorageRequest request, string method, TableTarget target) => (method, target.PartitionKey) switch
    {
        ("POST", null) => InsertOperation,
        ("PUT" or "MERGE" or "PATCH", not null) => string.IsNullOrEmpty(request.Header("If-Match")) ? UpsertOperation : UpdateOperation,
        ("DELETE", not null) => DeleteOperation,
        _ => throw ProtocolParts.Unsupported()
    };

    private static async Task<EntityChange> ReadChangeAsync(StorageRequest request)
    {
        var target = TableTarget.Parse(request.Resource!);
        var ifMatch = request.Header("If-Match") is { Length: > 0 } value ? value : null;
        var kind = MethodOf(request) switch
        {
            "POST" => ChangeKind.Insert, "PUT" => ChangeKind.Replace, "DELETE" => ChangeKind.Delete, _ => ChangeKind.Merge
        };
        if (kind == ChangeKind.Delete)
        {
            return new EntityChange(request, target.Table, target.PartitionKey!, target.RowKey!, kind,
                ifMatch ?? throw StorageException.MissingHeader("If-Match"), []);
        }

        using var body = await ReadJsonAsync(request);
        if (body.RootElement.GetRawText().Length > MaxEntityBytes)
            throw new StorageException(400, "EntityTooLarge", "The entity is larger than the maximum size permitted.");
        var properties = ReadProperties(body.RootElement);
        var partitionKey = target.PartitionKey ?? Key(properties, "PartitionKey");
        var rowKey = target.RowKey ?? Key(properties, "RowKey");
        CheckKey("PartitionKey", partitionKey);
        CheckKey("RowKey", rowKey);
        // The keys and the timestamp have columns of their own. The values in the URL are the ones that count.
        foreach (var name in new[] { "PartitionKey", "RowKey", "Timestamp" })
            properties.Remove(name);
        return properties.Count <= MaxProperties
            ? new EntityChange(request, target.Table, partitionKey, rowKey, kind, ifMatch, properties)
            : throw new StorageException(400, "TooManyProperties", "The entity contains more properties than allowed.");
    }

    private static Dictionary<string, EdmValue> ReadProperties(JsonElement body)
    {
        var properties = new Dictionary<string, EdmValue>(StringComparer.Ordinal);
        foreach (var member in body.EnumerateObject())
        {
            var name = member.Name;
            if (name.Contains("odata.", StringComparison.Ordinal))
                continue;
            if (name.Length > MaxPropertyNameLength)
                throw new StorageException(400, "PropertyNameTooLong", "The property name exceeds the maximum allowed length.");
            if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_') || !name.All(c => char.IsLetterOrDigit(c) || c == '_'))
                throw new StorageException(400, "PropertyNameInvalid", $"The property name '{name}' is invalid.");
            var type = body.TryGetProperty(name + "@odata.type", out var annotation) ? annotation.GetString() : null;
            if (EdmValue.FromJson(name, member.Value, type) is { } value)
                properties[name] = value;
        }

        return properties;
    }

    private static string Key(Dictionary<string, EdmValue> properties, string name) =>
        properties.GetValueOrDefault(name) is { Type: EdmType.String } key
            ? key.Text
            : throw new StorageException(400, "PropertiesNeedValue", "The values are not specified for all properties in the entity.");

    private static void CheckKey(string name, string key)
    {
        if (key.Length > MaxKeyLength)
            throw new StorageException(400, "KeyValueTooLarge", $"The value of '{name}' is larger than 1024 characters.");
        if (key.Any(c => c is '/' or '\\' or '#' or '?' || char.IsControl(c)))
            throw StorageException.OutOfRange($"The '{name}' parameter of value '{key}' is out of range.");
    }

    private static void CheckRange(Grant grant, string partitionKey, string rowKey)
    {
        if (grant.Range?.Contains(partitionKey, rowKey) == false)
            throw RequestAuthenticator.PermissionMismatch();
    }

    /// <summary>Runs one change inside a transaction. Returns the new state, or null after a delete.</summary>
    private EntityRow? Apply(WriteDb db, EntityChange change, Grant grant)
    {
        CheckRange(grant, change.PartitionKey, change.RowKey);
        var table = db.GetTable(change.Request.Store.Resource(change.Table));
        var existing = db.FindEntity(table.Id, change.PartitionKey, change.RowKey);
        if (change.Kind == ChangeKind.Insert && existing is not null)
            throw new StorageException(409, "EntityAlreadyExists", "The specified entity already exists.");
        if (change.Kind != ChangeKind.Insert && change.IfMatch is not null)
        {
            if (existing is null)
                throw new StorageException(404, "ResourceNotFound", "The specified resource does not exist.");
            if (change.IfMatch is not "*" && !change.IfMatch.Equals(existing.ETag, StringComparison.OrdinalIgnoreCase))
                throw new StorageException(412, "UpdateConditionNotSatisfied", "The update condition specified in the request was not satisfied.");
        }

        if (change.Kind == ChangeKind.Delete)
        {
            db.DeleteEntity(table.Id, existing!);
            return null;
        }

        var merged = change.Properties;
        if (change.Kind == ChangeKind.Merge && existing is not null)
        {
            merged = new Dictionary<string, EdmValue>(existing.Properties, StringComparer.Ordinal);
            foreach (var (name, value) in change.Properties)
                merged[name] = value;
            if (merged.Count > MaxProperties)
                throw new StorageException(400, "TooManyProperties", "The entity contains more properties than allowed.");
        }

        var saved = new EntityRow(change.PartitionKey, change.RowKey, storage.NextTick(), merged);
        db.SaveEntity(table.Id, saved, existing is not null);
        return saved;
    }

    private static async Task WriteChangeAsync(EntityChange change, EntityRow? saved)
    {
        var response = change.Request.Http.Response;
        response.StatusCode = 204;
        if (saved is null)
            return;
        response.Headers.ETag = saved.ETag;
        if (change.Kind != ChangeKind.Insert)
            return;
        response.Headers.Location = $"{change.Request.Endpoint}/{TableJson.Path(change.Table, saved)}";
        if (!WantsNoContent(change.Request))
            await WriteEntityAsync(change.Request, 201, change.Table, saved, null);
    }
}
