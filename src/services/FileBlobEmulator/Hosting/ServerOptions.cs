using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage;
using FileBlobEmulator.Storage.Content;

namespace FileBlobEmulator.Hosting;

/// <summary>A setting is missing or not usable. The message is written for the person who starts the server.</summary>
public sealed class ConfigurationException(string message) : Exception(message);

/// <summary>Settings from environment variables. README.md lists them.</summary>
/// <param name="Account">Name and keys.</param>
/// <param name="Storage">Where data is kept.</param>
/// <param name="ListenAddress">For all ports.</param>
/// <param name="Ports">Ports of the storage services.</param>
/// <param name="UiPort">Port of the web page, null when it is turned off.</param>
/// <param name="WebPort">Port of the static website, null when it is turned off.</param>
/// <param name="Certificate">Turns on HTTPS for all ports.</param>
/// <param name="BlobVersioning">Replaced and deleted blobs are kept as older versions.</param>
/// <param name="ContainerRetentionDays">Days during which a deleted container can be restored, 0 to delete at once.</param>
/// <param name="Gateway">One port for all of the above under a domain name, null when there is none.</param>
/// <param name="AcceptsEntraTokens">Entra ID tokens open the account, although their signature is not checked.</param>
/// <param name="UiMigration">The web page can copy data from other storage services, for which the server connects to them.</param>
public sealed record ServerOptions(
    StorageAccount Account, StorageOptions Storage, IPAddress ListenAddress, IReadOnlyDictionary<int, ServiceKind> Ports, int? UiPort,
    int? WebPort, Gateway? Gateway, X509Certificate2? Certificate, bool BlobVersioning, int ContainerRetentionDays, bool AcceptsEntraTokens,
    bool UiMigration)
{
    // Ports of the emulator connection string that Azure tools use by default.
    private const string DefaultBlobPort = "10000";
    private const string DefaultQueuePort = "10001";
    private const string DefaultTablePort = "10002";
    private const string DefaultUiPort = "10003";
    private const string DefaultFilePort = "10004";
    private const string DefaultWebPort = "10005";
    private const string DefaultGatewayPort = "10006";

    public static ServerOptions FromEnvironment()
    {
        var keys = new List<byte[]> { Key("BLOB_ACCOUNT_KEY") ?? throw Missing("BLOB_ACCOUNT_KEY") };
        // A second key lets clients move to a new key without an interruption.
        if (Key("BLOB_ACCOUNT_KEY2") is { } second)
            keys.Add(second);

        var ports = new Dictionary<int, ServiceKind>();
        AddPorts(ports, "BLOB_PORTS", DefaultBlobPort, ServiceKind.Blob);
        AddPorts(ports, "QUEUE_PORTS", DefaultQueuePort, ServiceKind.Queue);
        AddPorts(ports, "TABLE_PORTS", DefaultTablePort, ServiceKind.Table);
        AddPorts(ports, "FILE_PORTS", DefaultFilePort, ServiceKind.File);
        var uiPort = ReadOptionalPort("UI_PORT", DefaultUiPort, ports.Keys);
        var webPort = ReadOptionalPort("WEB_PORT", DefaultWebPort, uiPort is { } used ? [.. ports.Keys, used] : ports.Keys);
        var account = Value("BLOB_ACCOUNT_NAME") ?? throw Missing("BLOB_ACCOUNT_NAME");
        var gateway = ReadGateway(account, [.. ports.Keys, .. new[] { uiPort, webPort }.OfType<int>()]);

        var address = Value("LISTEN_ADDRESS") ?? "127.0.0.1";
        return new ServerOptions(
            new StorageAccount(account, keys),
            ReadStorage(),
            IPAddress.TryParse(address, out var parsed) ? parsed : throw new ConfigurationException($"LISTEN_ADDRESS '{address}' is not an IP address."),
            ports, uiPort, webPort, gateway, LoadCertificate(), ReadSwitch("BLOB_VERSIONING", false), ReadContainerRetention(),
            // Behind a domain name, a token that anyone can make up would open the whole account.
            ReadSwitch("ENTRA_TOKENS", gateway is null),
            uiPort is not null && ReadSwitch("UI_MIGRATION", true));
    }

    /// <summary>What a request is addressed to, or null when it came to the gateway under a name that it does not know.</summary>
    public Site? FindSite(HttpContext http)
    {
        var port = http.Connection.LocalPort;
        if (port == UiPort)
            return new Site(SiteKind.Page);
        if (port == WebPort)
            return new Site(SiteKind.Website);
        if (port != Gateway?.Port)
            return new Site(SiteKind.Storage, Ports[port]);
        return Gateway.Find(http.Request) switch
        {
            // What is turned off is not available here either.
            { Kind: SiteKind.Page } when UiPort is null => null,
            { Kind: SiteKind.Website } when WebPort is null => null,
            var site => site
        };
    }

    // Ports are turned off with "off", so that has to work here as well.
    private static bool ReadSwitch(string name, bool fallback) => Value(name) is not { } text ? fallback : text.ToLowerInvariant() switch
    {
        "true" or "on" => true,
        "false" or "off" => false,
        _ => throw new ConfigurationException($"{name} '{text}' is neither true nor false.")
    };

    private static Gateway? ReadGateway(string account, IReadOnlyCollection<int> taken)
    {
        if (Value("GATEWAY_URL") is not { } text)
        {
            var lonely = Value("GATEWAY_PORT") is not null ? "GATEWAY_PORT" : "GATEWAY_ROUTING";
            return Value(lonely) is null
                ? null
                : throw new ConfigurationException($"{lonely} is set, but GATEWAY_URL is not. The gateway needs to know the name clients use.");
        }

        var routing = Value("GATEWAY_ROUTING") ?? "host";
        var goesByPath = routing.ToLowerInvariant() switch
        {
            "host" => false,
            "path" => true,
            _ => throw new ConfigurationException($"GATEWAY_ROUTING '{routing}' is not known. Use host or path.")
        };

        // The names of the services are put in front of it, which an IP address does not allow. By the path it would not do
        // either, because SDKs expect the account in the path after an IP address.
        if (!Uri.TryCreate(text, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") ||
            address.HostNameType != UriHostNameType.Dns || address.PathAndQuery != "/" || address.Fragment.Length > 0 || address.UserInfo.Length > 0)
            throw new ConfigurationException($"GATEWAY_URL '{text}' is not a URL with a host name and nothing after it, like https://storage.example.com.");
        const string name = "GATEWAY_PORT";
        var port = ParsePort(name, Value(name) ?? DefaultGatewayPort);
        return taken.Contains(port)
            ? throw new ConfigurationException($"Port {port} of {name} is already used for something else. Set {name} to another port.")
            : new Gateway(port, address, account, goesByPath);
    }

    private static int ReadContainerRetention()
    {
        const string name = "CONTAINER_RETENTION_DAYS";
        var days = 0;
        return Value(name) is not { } text || (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out days) && days <= 365)
            ? days
            : throw new ConfigurationException($"{name} '{text}' is not a number of days from 0 to 365.");
    }

    /// <summary>A port that can be turned off, because the storage services work without it.</summary>
    private static int? ReadOptionalPort(string name, string fallback, IReadOnlyCollection<int> taken)
    {
        var text = Value(name) ?? fallback;
        if (text.Equals("off", StringComparison.OrdinalIgnoreCase))
            return null;
        var port = ParsePort(name, text);
        return taken.Contains(port)
            ? throw new ConfigurationException($"Port {port} of {name} is already used for something else. Set {name} to another port or to off.")
            : port;
    }

    private static StorageOptions ReadStorage()
    {
        var name = Value("METADATA_STORE") ?? "sqlite";
        MetadataKind kind = name.ToLowerInvariant() switch
        {
            "sqlite" => MetadataKind.Sqlite,
            "postgres" => MetadataKind.Postgres,
            "sqlserver" => MetadataKind.SqlServer,
            "mysql" => MetadataKind.MySql,
            _ => throw new ConfigurationException($"METADATA_STORE '{name}' is not known. Use sqlite, postgres, sqlserver or mysql.")
        };
        var connection = Value("METADATA_CONNECTION");
        if (kind != MetadataKind.Sqlite && connection is null)
            throw Missing("METADATA_CONNECTION");
        // Otherwise someone who forgot METADATA_STORE would find their data in a local file.
        if (kind == MetadataKind.Sqlite && connection is not null)
            throw new ConfigurationException("METADATA_CONNECTION is set, but METADATA_STORE is sqlite, which does not use it.");
        return new StorageOptions(Path.GetFullPath(Value("BLOB_ROOT") ?? "blob-data"), kind, connection, ReadS3());
    }

    private static S3Options? ReadS3()
    {
        var name = Value("CONTENT_STORE") ?? "disk";
        var bucket = Value("S3_BUCKET");
        switch (name.ToLowerInvariant())
        {
            case "disk":
                // Otherwise someone who forgot CONTENT_STORE would find their data in local files.
                return bucket is null ? null : throw new ConfigurationException("S3_BUCKET is set, but CONTENT_STORE is disk, which does not use it.");
            case "s3":
                break;
            default:
                throw new ConfigurationException($"CONTENT_STORE '{name}' is not known. Use disk or s3.");
        }

        var region = Value("S3_REGION") ?? Value("AWS_REGION");
        Uri? endpoint = null;
        if (Value("S3_ENDPOINT") is { } address && (!Uri.TryCreate(address, UriKind.Absolute, out endpoint) || endpoint.Scheme is not ("http" or "https")))
            throw new ConfigurationException($"S3_ENDPOINT '{address}' is not a URL like https://s3.example.com.");
        if (endpoint is null && region is null)
            throw new ConfigurationException("S3_REGION is required for AWS. Set S3_ENDPOINT for another service.");
        // Most compatible services run under one host name, AWS wants the bucket in it.
        var pathStyle = ReadSwitch("S3_PATH_STYLE", endpoint is not null);
        var prefix = (Value("S3_PREFIX") ?? "").Trim('/');
        // A key has 1024 bytes, and names of containers and blobs need the rest.
        if (Encoding.UTF8.GetByteCount(prefix) > 500)
            throw new ConfigurationException("S3_PREFIX is longer than 500 bytes.");
        return new S3Options(bucket ?? throw Missing("S3_BUCKET"), prefix.Length > 0 ? prefix + "/" : "", region, endpoint, pathStyle);
    }

    private static void AddPorts(Dictionary<int, ServiceKind> ports, string name, string fallback, ServiceKind kind)
    {
        foreach (var text in (Value(name) ?? fallback).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var port = ParsePort(name, text);
            if (!ports.TryAdd(port, kind))
                throw new ConfigurationException($"Port {port} is configured twice.");
        }
    }

    private static int ParsePort(string name, string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= IPEndPoint.MaxPort
            ? port
            : throw new ConfigurationException($"{name} contains '{text}', which is not a port number.");

    private static X509Certificate2? LoadCertificate()
    {
        if (Value("HTTPS_CERT_PATH") is not { } path)
            return null;
        try
        {
            if (Value("HTTPS_KEY_PATH") is not { } keyPath)
                return X509CertificateLoader.LoadPkcs12FromFile(path, Value("HTTPS_CERT_PASSWORD"));
            using var pem = X509Certificate2.CreateFromPemFile(path, keyPath);
            // SslStream on Windows and macOS cannot use the in-memory key of a PEM certificate directly.
            return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        }
        catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException)
        {
            throw new ConfigurationException($"The certificate in HTTPS_CERT_PATH could not be loaded: {ex.Message}");
        }
    }

    private static byte[]? Key(string name)
    {
        if (Value(name) is not { } text)
            return null;
        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            // The value itself is a secret, so it is not repeated here.
            throw new ConfigurationException($"{name} is not valid base64.");
        }
    }

    private static string? Value(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
    private static ConfigurationException Missing(string name) => new($"The environment variable {name} is not set.");
}
