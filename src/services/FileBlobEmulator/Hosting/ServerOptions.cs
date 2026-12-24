using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Hosting;

/// <summary>A setting is missing or not usable. The message is written for the person who starts the server.</summary>
public sealed class ConfigurationException(string message) : Exception(message);

/// <summary>Settings from environment variables. README.md lists them.</summary>
public sealed record ServerOptions(
    StorageAccount Account, string DataRoot, IPAddress ListenAddress, IReadOnlyDictionary<int, ServiceKind> Ports, X509Certificate2? Certificate)
{
    // Ports of the emulator connection string that Azure tools use by default.
    private const string DefaultBlobPort = "10000";
    private const string DefaultQueuePort = "10001";
    private const string DefaultTablePort = "10002";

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

        var address = Value("LISTEN_ADDRESS") ?? "127.0.0.1";
        return new ServerOptions(
            new StorageAccount(Value("BLOB_ACCOUNT_NAME") ?? throw Missing("BLOB_ACCOUNT_NAME"), keys),
            Path.GetFullPath(Value("BLOB_ROOT") ?? "blob-data"),
            IPAddress.TryParse(address, out var parsed) ? parsed : throw new ConfigurationException($"LISTEN_ADDRESS '{address}' is not an IP address."),
            ports, LoadCertificate());
    }

    private static void AddPorts(Dictionary<int, ServiceKind> ports, string name, string fallback, ServiceKind kind)
    {
        foreach (var text in (Value(name) ?? fallback).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is 0 or > IPEndPoint.MaxPort)
                throw new ConfigurationException($"{name} contains '{text}', which is not a port number.");
            if (!ports.TryAdd(port, kind))
                throw new ConfigurationException($"Port {port} is configured twice.");
        }
    }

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
