using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Azure.Core;

namespace FileBlobEmulator.Tests.Support;

/// <summary>An Entra ID token that nobody signed. The server checks its claims and not its signature.</summary>
internal sealed class FakeCredential(string audience) : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["aud"] = audience, ["iss"] = "https://sts.windows.net/tenant/", ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
            ["exp"] = now.AddHours(1).ToUnixTimeSeconds(), ["oid"] = Guid.Empty.ToString(), ["tid"] = Guid.Empty.ToString()
        };
        static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);
        var token = $"{Encode("{\"alg\":\"RS256\"}"u8.ToArray())}.{Encode(JsonSerializer.SerializeToUtf8Bytes(claims))}.{Encode(Encoding.ASCII.GetBytes("unsigned"))}";
        return new AccessToken(token, now.AddHours(1));
    }

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        ValueTask.FromResult(GetToken(requestContext, cancellationToken));
}
