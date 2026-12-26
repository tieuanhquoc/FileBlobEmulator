using System.Buffers.Text;
using System.Text.Json;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Auth;

public sealed record BearerIdentity(string ObjectId, string TenantId);

/// <summary>
/// Checks the claims of an Entra ID token: lifetime, issuer and audience. The signature is NOT verified, the same as
/// Azurite's basic mode. Anyone can forge such a token, so the server must not be reachable from untrusted networks.
/// </summary>
internal static class BearerToken
{
    private static readonly string[] IssuerPrefixes =
    [
        "https://sts.windows.net/", "https://sts.microsoftonline.de/", "https://sts.chinacloudapi.cn/",
        "https://sts.windows-ppe.net/", "https://login.microsoftonline.com/", "https://login.microsoftonline.us/"
    ];

    private static readonly string[] CloudSuffixes =
        ["core.windows.net", "core.chinacloudapi.cn", "core.usgovcloudapi.net", "core.cloudapi.de"];

    public static BearerIdentity Validate(StorageRequest request, string token)
    {
        if (!request.Http.Request.IsHttps)
            throw Failed("Authentication scheme Bearer is not allowed with HTTP.");

        var parts = token.Split('.');
        if (parts.Length != 3)
            throw Failed("The token is not a JSON Web Token.");
        JsonElement claims;
        try
        {
            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            claims = document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw Failed("The token payload is not valid.");
        }

        if (claims.ValueKind != JsonValueKind.Object || Seconds(claims, "nbf") is not { } notBefore ||
            Seconds(claims, "exp") is not { } expires)
            throw Failed("The token has no lifetime.");
        var now = request.Now.ToUnixTimeSeconds();
        if (now < notBefore || now > expires)
            throw Failed("Lifetime validation failed. The token is expired or not valid yet.");
        if (Text(claims, "iss") is not { } issuer || !IssuerPrefixes.Any(prefix => issuer.StartsWith(prefix, StringComparison.Ordinal)))
            throw Failed("Invalid token issuer.");
        if (!IsAudience(Text(claims, "aud"), request))
            throw Failed("Invalid token audience.");
        return new BearerIdentity(Text(claims, "oid") ?? Text(claims, "sub") ?? "", Text(claims, "tid") ?? "");
    }

    private static bool IsAudience(string? audience, StorageRequest request)
    {
        audience = audience?.TrimEnd('/');
        if (audience is "https://storage.azure.com" or "e406a681-f3d4-42a8-90b6-c2b029497af1")
            return true;
#pragma warning disable CA1308 // Host names are lower case by convention.
        var service = request.Service.ToString().ToLowerInvariant();
#pragma warning restore CA1308
        // Data Lake has a host name of its own for the same data.
        string[] services = request.Service == ServiceKind.Blob ? [service, "dfs"] : [service];
        return services.Any(name => CloudSuffixes.Any(suffix =>
            string.Equals(audience, $"https://{request.Account}.{name}.{suffix}", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? Text(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Seconds(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var value) && value.TryGetInt64(out var seconds) ? seconds : null;

    private static StorageException Failed(string reason) =>
        new(401, "AuthenticationFailed", "Server failed to authenticate the request. " + reason)
        {
            Headers = { ["WWW-Authenticate"] = "Bearer authorization_uri=https://login.microsoftonline.com/common/oauth2/authorize resource_id=https://storage.azure.com" }
        };
}
