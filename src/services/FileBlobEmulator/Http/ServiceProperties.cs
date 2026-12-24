using System.Collections.Concurrent;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Storage;

namespace FileBlobEmulator.Http;

/// <summary>Service properties of Blob, Queue and Table. Only CORS and the default version change behaviour.</summary>
public sealed class ServiceProperties(StorageEngine storage)
{
    private static readonly HashSet<string> KnownElements = new(StringComparer.Ordinal)
        { "Logging", "HourMetrics", "MinuteMetrics", "Cors", "DefaultServiceVersion", "DeleteRetentionPolicy", "StaticWebsite" };

    private static readonly Operation GetProperties = new("GetServiceProperties", "", "s", "r");
    private static readonly Operation SetProperties = new("SetServiceProperties", "", "s", "w", IsWrite: true);
    private static readonly Operation GetStatistics = new("GetServiceStats", "", "s", "r");

    private readonly ConcurrentDictionary<ServiceKind, XElement> _cache = new();

    /// <summary>The routes that are the same in every service, or null when the request is none of them.</summary>
    public OperationRoute? Resolve(StorageRequest request)
    {
        if (request.Resource is not null || request.Query("restype") is not "service")
            return null;
        return (request.Method, request.Query("comp")) switch
        {
            ("GET", "properties") => new OperationRoute(GetProperties, async (_, _) =>
                await XmlBody.WriteAsync(request.Http, 200, await GetAsync(request.Service))),
            ("PUT", "properties") => new OperationRoute(SetProperties, async (_, _) =>
            {
                await SetAsync(request.Service, await XmlBody.ReadAsync(request));
                request.Http.Response.StatusCode = 202;
            }),
            ("GET", "stats") => new OperationRoute(GetStatistics, (_, _) => XmlBody.WriteAsync(request.Http, 200, Statistics(request.Now))),
            _ => null
        };
    }

    public async ValueTask<XElement> GetAsync(ServiceKind service)
    {
        if (_cache.TryGetValue(service, out var cached))
            return cached;
        var xml = await storage.Database.ReadAsync(db =>
            db.Scalar<string>("SELECT xml FROM service_properties WHERE service = ?1", service.ToString()));
        // A change that was saved in the meantime wins over what was read before it.
        return _cache.GetOrAdd(service, xml is null ? Defaults(service) : XElement.Parse(xml));
    }

    /// <summary>Replaces the elements that are present in the request and keeps the others.</summary>
    private async Task SetAsync(ServiceKind service, XElement? update)
    {
        if (update is null || !string.Equals(update.Name.LocalName, "StorageServiceProperties", StringComparison.Ordinal))
            throw StorageException.InvalidXml("The body must be a StorageServiceProperties document.");
        if (update.Elements().FirstOrDefault(element => !KnownElements.Contains(element.Name.LocalName)) is { } unknown)
            throw StorageException.InvalidXml($"Unknown element '{unknown.Name.LocalName}'.");
        Cors.Validate(update);
        if (string.Equals(update.Element("DeleteRetentionPolicy")?.Element("Enabled")?.Value, "true", StringComparison.OrdinalIgnoreCase))
            throw StorageException.NotImplemented("Soft delete");

        var merged = new XElement(await GetAsync(service));
        foreach (var element in update.Elements())
        {
            merged.Element(element.Name)?.Remove();
            merged.Add(new XElement(element));
        }

        await storage.Database.WriteAsync(db =>
        {
            db.Execute("DELETE FROM service_properties WHERE service = ?1", service.ToString());
            db.Execute("INSERT INTO service_properties(service, xml) VALUES(?1, ?2)", service.ToString(), merged.ToString(SaveOptions.DisableFormatting));
        });
        _cache[service] = merged;
    }

    /// <summary>There is one copy of the data, so the secondary is always as current as the primary.</summary>
    private static XElement Statistics(DateTimeOffset now) =>
        new("StorageServiceStats", new XElement("GeoReplication",
            new XElement("Status", "live"), new XElement("LastSyncTime", XmlBody.Rfc1123(now))));

    private static XElement Defaults(ServiceKind service)
    {
        static XElement Retention() => new("RetentionPolicy", new XElement("Enabled", "false"));
        static XElement Metrics(string name) =>
            new(name, new XElement("Version", "1.0"), new XElement("Enabled", "false"), Retention());

        var root = new XElement("StorageServiceProperties",
            new XElement("Logging", new XElement("Version", "1.0"), new XElement("Delete", "false"),
                new XElement("Read", "false"), new XElement("Write", "false"), Retention()),
            Metrics("HourMetrics"), Metrics("MinuteMetrics"), new XElement("Cors"));
        if (service == ServiceKind.Blob)
        {
            root.Add(new XElement("DeleteRetentionPolicy", new XElement("Enabled", "false")),
                new XElement("StaticWebsite", new XElement("Enabled", "false")));
        }

        return root;
    }
}
