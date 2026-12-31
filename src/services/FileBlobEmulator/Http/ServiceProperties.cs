using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Http;

/// <summary>
/// Service properties of every service. Only CORS, the default version, the time to restore deleted blobs and the static
/// website change behaviour.
/// </summary>
public sealed class ServiceProperties(StorageEngine storage, Accounts accounts)
{
    private const string DeletedPolicy = "DeleteRetentionPolicy";

    private static readonly HashSet<string> KnownElements = new(StringComparer.Ordinal)
        { "Logging", "HourMetrics", "MinuteMetrics", "Cors", "DefaultServiceVersion", DeletedPolicy, Website.Element };

    private static readonly Operation GetProperties = new("GetServiceProperties", "", "s", "r");
    private static readonly Operation SetProperties = new("SetServiceProperties", "", "s", "w", IsWrite: true);
    private static readonly Operation GetStatistics = new("GetServiceStats", "", "s", "r");

    // Changes carry a tick that was taken in their transaction, so the last one that was committed wins here too.
    // The key is that of the row, see KeyOf, and when the store was made. So a new store with the name of a deleted one
    // never gets its settings, whatever was still running when that was deleted.
    private readonly ConcurrentDictionary<(string Row, long Creation), (XElement Xml, long Tick)> _cache = new();

    /// <summary>The routes that are the same in every service, or null when the request is none of them.</summary>
    public OperationRoute? Resolve(StorageRequest request)
    {
        if (request.Resource is not null || request.Query("restype") is not "service")
            return null;
        return (request.Method, request.Query("comp")) switch
        {
            ("GET", "properties") => new OperationRoute(GetProperties, async (_, _) =>
                await XmlBody.WriteAsync(request.Http, 200, await GetAsync(request.Store, request.Service))),
            ("PUT", "properties") => new OperationRoute(SetProperties, async (_, _) =>
            {
                await SetAsync(request.Store, request.Service, await XmlBody.ReadAsync(request));
                request.Http.Response.StatusCode = 202;
            }),
            ("GET", "stats") => new OperationRoute(GetStatistics, (_, _) => XmlBody.WriteAsync(request.Http, 200, Statistics(request.Now))),
            _ => null
        };
    }

    public async ValueTask<XElement> GetAsync(StoreScope store, ServiceKind service)
    {
        if (accounts.Current.CreationOf(store) is { } known && _cache.TryGetValue((KeyOf(store, service), known), out var cached))
            return cached.Xml;
        var (xml, creation) = await storage.Database.ReadAsync(db => (Load(db, store, service), db.CreationOf(store)));
        // A change that was saved in the meantime wins over what was read before it.
        return creation is { } created ? _cache.GetOrAdd((KeyOf(store, service), created), (xml, 0)).Xml : xml;
    }

    /// <summary>For the transaction that deletes a store.</summary>
    internal static void Delete(WriteDb db, StoreScope store)
    {
        foreach (var service in Enum.GetValues<ServiceKind>())
            db.Execute("DELETE FROM service_properties WHERE service = ?1", KeyOf(store, service));
    }

    private static string KeyOf(StoreScope store, ServiceKind service) => store.Prefix + service;

    private static XElement Load(Db db, StoreScope store, ServiceKind service) =>
        db.Scalar<string>("SELECT xml FROM service_properties WHERE service = ?1", KeyOf(store, service)) is { } xml
            ? XElement.Parse(xml)
            : Defaults(service);

    /// <summary>Days during which a deleted blob can be restored, 0 when it is gone at once.</summary>
    public async ValueTask<int> DeletedBlobDaysAsync(StoreScope store) =>
        (await GetAsync(store, ServiceKind.Blob)).Element(DeletedPolicy) is { } policy && IsTrue(policy, "Enabled") ? RetentionDays(policy) : 0;

    /// <summary>The static website, or null when it is turned off.</summary>
    public async ValueTask<Website?> WebsiteAsync(StoreScope store) =>
        Website.Load((await GetAsync(store, ServiceKind.Blob)).Element(Website.Element));

    private static int RetentionDays(XElement policy) =>
        int.TryParse(policy.Element("Days")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? days : 0;

    private static bool IsTrue(XElement parent, string name) =>
        string.Equals(parent.Element(name)?.Value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Replaces the elements that are present in the request and keeps the others.</summary>
    private async Task SetAsync(StoreScope store, ServiceKind service, XElement? update)
    {
        if (update is null || !string.Equals(update.Name.LocalName, "StorageServiceProperties", StringComparison.Ordinal))
            throw StorageException.InvalidXml("The body must be a StorageServiceProperties document.");
        if (update.Elements().FirstOrDefault(element => !KnownElements.Contains(element.Name.LocalName)) is { } unknown)
            throw StorageException.InvalidXml($"Unknown element '{unknown.Name.LocalName}'.");
        Cors.Validate(update);
        if (update.Element(DeletedPolicy) is { } policy)
        {
            if (IsTrue(policy, "Enabled") && RetentionDays(policy) is < 1 or > 365)
                throw StorageException.InvalidXml("Days of DeleteRetentionPolicy has to be a number from 1 to 365.");
            if (IsTrue(policy, "AllowPermanentDelete"))
                throw StorageException.NotImplemented("AllowPermanentDelete");
        }

        if (update.Element(Website.Element) is { } website)
            Website.Validate(website);
        var turnsOnWebsite = service == ServiceKind.Blob && Website.Load(update.Element(Website.Element)) is not null;
        // The port of the website shows one store. Without an error here, nobody would find out why there is no page.
        if (turnsOnWebsite && !store.IsMain)
            throw StorageException.NotImplemented("A static website in another store than the main one");

        var (saved, creation) = await storage.Database.WriteAsync(db =>
        {
            db.RequireStore(store);
            // Read here and not before, so that two changes at once do not undo each other.
            var merged = Load(db, store, service);
            foreach (var element in update.Elements())
            {
                merged.Element(element.Name)?.Remove();
                merged.Add(new XElement(element));
            }

            db.Execute("DELETE FROM service_properties WHERE service = ?1", KeyOf(store, service));
            db.Execute("INSERT INTO service_properties(service, xml) VALUES(?1, ?2)", KeyOf(store, service), merged.ToString(SaveOptions.DisableFormatting));
            if (turnsOnWebsite && db.FindContainer(store.Resource(Website.Container)) is null)
                db.InsertContainer(new ContainerRow(0, store.Resource(Website.Container), storage.NextETag(), DateTimeOffset.UtcNow, [], null, [], null));
            return ((Xml: merged, Tick: storage.NextTick()), db.CreationOf(store)!.Value);
        });
        _cache.AddOrUpdate((KeyOf(store, service), creation), saved,(_, current) => current.Tick > saved.Tick ? current : saved);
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

        // File shares have no logging.
        if (service == ServiceKind.File)
            return new XElement("StorageServiceProperties", Metrics("HourMetrics"), Metrics("MinuteMetrics"), new XElement("Cors"));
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
