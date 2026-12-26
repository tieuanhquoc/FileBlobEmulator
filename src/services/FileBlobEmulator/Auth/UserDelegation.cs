using System.Globalization;
using System.Xml.Linq;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Auth;

/// <summary>
/// Get User Delegation Key, the same in every service that has it: someone with an Entra ID token gets a key to sign
/// shared access signatures with.
/// </summary>
internal static class UserDelegation
{
    private const string DefaultVersion = "2025-11-05";
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan ClockDifference = TimeSpan.FromMinutes(5);

    private static readonly Operation GetKeyOperation = new("GetUserDelegationKey", "", "", "") { BearerOnly = true };

    /// <summary>The route for the key, or null when the request asks for something else.</summary>
    public static OperationRoute? Resolve(StorageRequest request, RequestAuthenticator authenticator) =>
        request is { Method: "POST", Resource: null } && request.Query("restype") is "service" && request.Query("comp") is "userdelegationkey"
            ? new OperationRoute(GetKeyOperation, (_, grant) => GetKeyAsync(request, grant, authenticator))
            : null;

    private static async Task GetKeyAsync(StorageRequest request, Grant grant, RequestAuthenticator authenticator)
    {
        var body = await XmlBody.ReadAsync(request);
        if (!string.IsNullOrEmpty(body?.Element("DelegatedUserTid")?.Value))
            throw StorageException.NotImplemented("A key for the users of another tenant");
        var start = SasToken.Date(body?.Element("Start")?.Value, "Start") ?? request.Now;
        var expiry = SasToken.Date(body?.Element("Expiry")?.Value, "Expiry") ?? throw StorageException.InvalidXml("Expiry is required.");
        if (expiry <= start || expiry > request.Now + MaxLifetime + ClockDifference)
            throw StorageException.InvalidXml("Expiry must be after Start and at most seven days from now.");

        var identity = grant.Bearer!;
        var (from, to) = (Seconds(start), Seconds(expiry));
        var service = SasToken.ServiceLetter(request.Service);
        var version = request.Header("x-ms-version") ?? DefaultVersion;
        var key = authenticator.DelegationKey(identity.ObjectId, identity.TenantId, from, to, service, version);
        await XmlBody.WriteAsync(request.Http, 200, new XElement("UserDelegationKey",
            new XElement("SignedOid", identity.ObjectId), new XElement("SignedTid", identity.TenantId),
            new XElement("SignedStart", from), new XElement("SignedExpiry", to),
            new XElement("SignedService", service), new XElement("SignedVersion", version),
            new XElement("Value", Convert.ToBase64String(key))));
    }

    private static string Seconds(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
