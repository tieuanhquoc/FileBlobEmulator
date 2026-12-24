using System.Globalization;
using System.Text;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Queue;

/// <summary>Queue service. Messages live in the database, because they are small and change with every dequeue.</summary>
public sealed class QueueProtocol(StorageEngine storage, ServiceProperties properties) : IStorageProtocol
{
    private const int MaxMessageBytes = 64 * 1024;
    private const int MaxMessagesPerCall = 32;
    private const long DefaultTimeToLive = 7 * 24 * 3600;
    private const long MaxVisibilityTimeout = 7 * 24 * 3600;
    private const long DefaultVisibilityTimeout = 30;

    private static readonly DateTimeOffset NeverExpires = new(9999, 12, 31, 23, 59, 59, TimeSpan.Zero);

    // Permissions follow the SAS tables of the public protocol.
    private static readonly Operation ListQueuesOperation = new("ListQueues", "", "s", "l");
    private static readonly Operation CreateOperation = new("CreateQueue", "", "c", "cw", IsWrite: true);
    private static readonly Operation DeleteOperation = new("DeleteQueue", "", "c", "d", IsWrite: true);
    private static readonly Operation GetOperation = new("GetQueueMetadata", "r", "c", "r");
    private static readonly Operation SetMetadataOperation = new("SetQueueMetadata", "", "c", "w", IsWrite: true);
    private static readonly Operation GetAclOperation = new("GetQueueAcl", "", "c", "");
    private static readonly Operation SetAclOperation = new("SetQueueAcl", "", "c", "", IsWrite: true);
    private static readonly Operation PutMessageOperation = new("PutMessage", "a", "o", "a", IsWrite: true);
    private static readonly Operation GetMessagesOperation = new("GetMessages", "p", "o", "p", IsWrite: true);
    private static readonly Operation PeekOperation = new("PeekMessages", "r", "o", "r");
    private static readonly Operation ClearOperation = new("ClearMessages", "", "o", "d", IsWrite: true);
    private static readonly Operation UpdateMessageOperation = new("UpdateMessage", "u", "o", "u", IsWrite: true);
    private static readonly Operation DeleteMessageOperation = new("DeleteMessage", "p", "o", "p", IsWrite: true);

    public ServiceKind Kind => ServiceKind.Queue;

    public ResourceAccess? LoadAccess(string resource) =>
        storage.Database.Read(db => db.FindQueue(resource)) is { } queue ? new ResourceAccess(null, queue.Policies) : null;

    public Task WriteErrorAsync(HttpContext http, StorageException failure, string requestId) =>
        XmlBody.WriteAsync(http, failure.Status, StorageDispatcher.ErrorXml(failure, requestId));

    public OperationRoute Resolve(StorageRequest request)
    {
        var (method, comp) = (request.Method, request.Query("comp"));
        if (request.Resource is null)
        {
            return properties.Resolve(request) ??
                   (method is "GET" && comp is "list" ? new OperationRoute(ListQueuesOperation, ListQueues) : throw Unsupported());
        }

        var item = request.Item?.TrimEnd('/');
        if (string.IsNullOrEmpty(item))
            return ResolveQueue(method, comp);
        if (item is "messages")
        {
            return method switch
            {
                "POST" => new OperationRoute(PutMessageOperation, PutMessage),
                "GET" when string.Equals(request.Query("peekonly"), "true", StringComparison.OrdinalIgnoreCase) => new OperationRoute(PeekOperation, PeekMessages),
                "GET" => new OperationRoute(GetMessagesOperation, GetMessages),
                "DELETE" => new OperationRoute(ClearOperation, ClearMessages),
                _ => throw Unsupported()
            };
        }

        if (!item.StartsWith("messages/", StringComparison.Ordinal))
            throw new StorageException(400, "InvalidUri", "The requested URI does not represent any resource on the server.");
        return method switch
        {
            "PUT" => new OperationRoute(UpdateMessageOperation, UpdateMessage),
            "DELETE" => new OperationRoute(DeleteMessageOperation, DeleteMessage),
            _ => throw Unsupported()
        };
    }

    private OperationRoute ResolveQueue(string method, string? comp) => (method, comp) switch
    {
        ("PUT", null) => new OperationRoute(CreateOperation, CreateQueue),
        ("DELETE", null) => new OperationRoute(DeleteOperation, DeleteQueue),
        ("GET" or "HEAD", "metadata") => new OperationRoute(GetOperation, GetQueueMetadata),
        ("PUT", "metadata") => new OperationRoute(SetMetadataOperation, SetQueueMetadata),
        ("GET" or "HEAD", "acl") => new OperationRoute(GetAclOperation, GetQueueAcl),
        ("PUT", "acl") => new OperationRoute(SetAclOperation, SetQueueAcl),
        _ => throw Unsupported()
    };

    private async Task ListQueues(StorageRequest request, Grant grant)
    {
        var prefix = request.Query("prefix") ?? "";
        var marker = request.Query("marker") ?? "";
        var limit = MaxResults(request);
        var withMetadata = Includes(request).Contains("metadata", StringComparer.OrdinalIgnoreCase);
        var rows = storage.Database.Read(db =>
        {
            var found = new List<QueueRow>();
            db.Scan($"SELECT {QueueRow.Columns} FROM queues WHERE name >= ?1 AND name > ?2 ORDER BY name", row =>
            {
                if (!row.GetString(1).StartsWith(prefix, StringComparison.Ordinal))
                    return false;
                found.Add(QueueRow.Map(row));
                return found.Count <= limit;
            }, prefix, marker);
            return found;
        });
        await XmlBody.WriteAsync(request.Http, 200, new XElement("EnumerationResults",
            new XAttribute("ServiceEndpoint", request.Endpoint + "/"),
            Optional("Prefix", prefix), Optional("Marker", marker), new XElement("MaxResults", limit),
            new XElement("Queues", rows.Take(limit).Select(row =>
                new XElement("Queue", new XElement("Name", row.Name), withMetadata ? MetadataXml(row.Metadata) : null))),
            new XElement("NextMarker", rows.Count > limit ? rows[limit - 1].Name : "")));
    }

    private async Task CreateQueue(StorageRequest request, Grant grant)
    {
        ResourceName.Check(request.Resource!);
        var metadata = request.Metadata();
        request.Http.Response.StatusCode = await storage.Database.WriteAsync(db =>
        {
            if (db.FindQueue(request.Resource!) is not { } existing)
            {
                db.InsertQueue(request.Resource!, metadata);
                return 201;
            }

            // Creating the same queue again is fine, which lets several clients start at the same time.
            var same = existing.Metadata.Count == metadata.Count &&
                       existing.Metadata.All(pair => metadata.TryGetValue(pair.Key, out var value) && value.Equals(pair.Value, StringComparison.Ordinal));
            return same ? 204 : throw new StorageException(409, "QueueAlreadyExists", "The specified queue already exists.");
        });
    }

    private async Task DeleteQueue(StorageRequest request, Grant grant)
    {
        await storage.Database.WriteAsync(db => db.DeleteQueue(db.GetQueue(request.Resource).Id));
        request.Http.Response.StatusCode = 204;
    }

    private Task GetQueueMetadata(StorageRequest request, Grant grant)
    {
        var (queue, count) = storage.Database.Read(db =>
        {
            var row = db.GetQueue(request.Resource);
            return (row, db.CountMessages(row.Id, request.Now));
        });
        WriteMetadataHeaders(request.Http.Response.Headers, queue.Metadata);
        request.Http.Response.Headers["x-ms-approximate-messages-count"] = count.ToString(CultureInfo.InvariantCulture);
        request.Http.Response.ContentLength = 0;
        return Task.CompletedTask;
    }

    private async Task SetQueueMetadata(StorageRequest request, Grant grant)
    {
        var metadata = request.Metadata();
        await storage.Database.WriteAsync(db => db.SaveQueue(db.GetQueue(request.Resource) with { Metadata = metadata }));
        request.Http.Response.StatusCode = 204;
    }

    private async Task GetQueueAcl(StorageRequest request, Grant grant) => await XmlBody.WriteAsync(request.Http, 200,
        AccessPolicies.ToXml(storage.Database.Read(db => db.GetQueue(request.Resource)).Policies));

    private async Task SetQueueAcl(StorageRequest request, Grant grant)
    {
        var policies = AccessPolicies.FromXml(await XmlBody.ReadAsync(request));
        await storage.Database.WriteAsync(db => db.SaveQueue(db.GetQueue(request.Resource) with { Policies = policies }));
        request.Http.Response.StatusCode = 204;
    }

    private async Task PutMessage(StorageRequest request, Grant grant)
    {
        var text = await ReadTextAsync(request) ?? throw StorageException.InvalidXml("The body must be a QueueMessage document with a MessageText.");
        var delay = InRange(request, "visibilitytimeout", 0, MaxVisibilityTimeout) ?? 0;
        var timeToLive = request.LongQuery("messagettl") ?? DefaultTimeToLive;
        if (timeToLive is < 1 and not -1)
            throw StorageException.InvalidQuery("messagettl", request.Query("messagettl"));
        if (timeToLive != -1 && delay > 0 && delay >= timeToLive)
            throw StorageException.InvalidQuery("visibilitytimeout", request.Query("visibilitytimeout"));

        var endless = timeToLive == -1 || timeToLive >= (NeverExpires - request.Now).TotalSeconds;
        var message = new MessageRow(0, Guid.NewGuid().ToString(), request.Now, endless ? NeverExpires : request.Now.AddSeconds(timeToLive),
            request.Now.AddSeconds(delay), NewPopReceipt(), 0, text);
        await storage.Database.WriteAsync(db => db.InsertMessage(db.GetQueue(request.Resource).Id, message));
        await XmlBody.WriteAsync(request.Http, 201, new XElement("QueueMessagesList", new XElement("QueueMessage",
            Identity(message), Receipt(message))));
    }

    private async Task GetMessages(StorageRequest request, Grant grant)
    {
        var count = MessageCount(request);
        var hidden = InRange(request, "visibilitytimeout", 1, MaxVisibilityTimeout) ?? DefaultVisibilityTimeout;
        // Clients poll empty queues all the time. Looking first avoids a disk write for each of those polls.
        var anything = storage.Database.Read(db => db.VisibleMessages(db.GetQueue(request.Resource).Id, request.Now, 1).Count > 0);
        var messages = !anything
            ? []
            : await storage.Database.WriteAsync(db =>
            {
                var queue = db.GetQueue(request.Resource);
                db.DeleteExpiredMessages(queue.Id, request.Now);
                var taken = db.VisibleMessages(queue.Id, request.Now, count).ConvertAll(row => row with
                {
                    Visible = request.Now.AddSeconds(hidden), PopReceipt = NewPopReceipt(), DequeueCount = row.DequeueCount + 1
                });
                taken.ForEach(db.SaveMessage);
                return taken;
            });
        await XmlBody.WriteAsync(request.Http, 200, new XElement("QueueMessagesList", messages.Select(message =>
            new XElement("QueueMessage", Identity(message), Receipt(message), Content(message)))));
    }

    private async Task PeekMessages(StorageRequest request, Grant grant)
    {
        var count = MessageCount(request);
        var messages = storage.Database.Read(db => db.VisibleMessages(db.GetQueue(request.Resource).Id, request.Now, count));
        await XmlBody.WriteAsync(request.Http, 200, new XElement("QueueMessagesList", messages.Select(message =>
            new XElement("QueueMessage", Identity(message), Content(message)))));
    }

    private async Task ClearMessages(StorageRequest request, Grant grant)
    {
        await storage.Database.WriteAsync(db => db.ClearMessages(db.GetQueue(request.Resource).Id));
        request.Http.Response.StatusCode = 204;
    }

    private async Task UpdateMessage(StorageRequest request, Grant grant)
    {
        var text = await ReadTextAsync(request);
        var hidden = InRange(request, "visibilitytimeout", 0, MaxVisibilityTimeout) ?? throw MissingQuery("visibilitytimeout");
        var saved = await storage.Database.WriteAsync(db =>
        {
            var message = FindMessage(db, request);
            message = message with { Visible = request.Now.AddSeconds(hidden), PopReceipt = NewPopReceipt(), Text = text ?? message.Text };
            db.SaveMessage(message);
            return message;
        });
        request.Http.Response.StatusCode = 204;
        request.Http.Response.Headers["x-ms-popreceipt"] = saved.PopReceipt;
        request.Http.Response.Headers["x-ms-time-next-visible"] = XmlBody.Rfc1123(saved.Visible);
    }

    private async Task DeleteMessage(StorageRequest request, Grant grant)
    {
        await storage.Database.WriteAsync(db => db.DeleteMessage(FindMessage(db, request)));
        request.Http.Response.StatusCode = 204;
    }

    private static MessageRow FindMessage(Db db, StorageRequest request)
    {
        var receipt = request.Query("popreceipt") ?? throw MissingQuery("popreceipt");
        return db.GetMessage(db.GetQueue(request.Resource).Id, request.Item!["messages/".Length..].TrimEnd('/'), receipt, request.Now);
    }

    private static async Task<string?> ReadTextAsync(StorageRequest request)
    {
        var text = (await XmlBody.ReadAsync(request))?.Element("MessageText")?.Value;
        return text is null || Encoding.UTF8.GetByteCount(text) <= MaxMessageBytes ? text : throw new BodyTooLargeException(MaxMessageBytes);
    }

    private static int MessageCount(StorageRequest request) => (int)(InRange(request, "numofmessages", 1, MaxMessagesPerCall) ?? 1);

    private static long? InRange(StorageRequest request, string name, long min, long max)
    {
        var value = request.LongQuery(name);
        return value is null || (value >= min && value <= max)
            ? value
            : throw new StorageException(400, "OutOfRangeQueryParameterValue", $"The query parameter '{name}' must be between {min} and {max}.");
    }

    private static StorageException MissingQuery(string name) =>
        new(400, "MissingRequiredQueryParameter", $"The required query parameter '{name}' is missing.");

    private static string NewPopReceipt() => Convert.ToBase64String(Guid.NewGuid().ToByteArray());

    private static object[] Identity(MessageRow message) =>
    [
        new XElement("MessageId", message.Id), new XElement("InsertionTime", XmlBody.Rfc1123(message.Inserted)),
        new XElement("ExpirationTime", XmlBody.Rfc1123(message.Expires))
    ];

    private static object[] Receipt(MessageRow message) =>
        [new XElement("PopReceipt", message.PopReceipt), new XElement("TimeNextVisible", XmlBody.Rfc1123(message.Visible))];

    private static object[] Content(MessageRow message) =>
        [new XElement("DequeueCount", message.DequeueCount), new XElement("MessageText", message.Text)];
}
