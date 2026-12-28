using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Auth;

/// <summary>
/// Shared access signatures. The layouts per version follow the public protocol description and
/// Azurite (MIT, https://github.com/Azure/Azurite).
/// </summary>
internal static class SasToken
{
    public static bool IsPresent(StorageRequest request) => request.HasQuery("sig");
    public static bool IsAccountSas(StorageRequest request) => request.HasQuery("ss") || request.HasQuery("srt");
    public static bool IsUserDelegation(StorageRequest request) => request.HasQuery("skoid");

    public static string AccountText(StorageRequest request, string account)
    {
        var fields = new List<string?>
        {
            account, request.Query("sp"), request.Query("ss"), request.Query("srt"), request.Query("st"),
            request.Query("se"), request.Query("sip"), request.Query("spr"), request.Query("sv")
        };
        if (AtLeast(request, "2020-12-06"))
            fields.Add(request.Query("ses"));
        fields.Add("");
        return Join(fields);
    }

    public static string ServiceText(StorageRequest request, string account) => request.Service switch
    {
        ServiceKind.Blob => BlobText(request, account),
        ServiceKind.Queue => Join([.. CommonFields(request, $"/queue/{account}/{request.Resource}")]),
        ServiceKind.Table => Join([
            .. CommonFields(request, $"/table/{account}/{request.Query("tn")?.ToLowerInvariant()}"),
            request.Query("spk"), request.Query("srk"), request.Query("epk"), request.Query("erk")
        ]),
        ServiceKind.File => Join([.. CommonFields(request, FileResource(request, account)), .. ResponseHeaders(request)]),
        _ => throw new InvalidOperationException($"No SAS layout for {request.Service}.")
    };

    // sr=s covers the whole share, sr=f a single file.
    private static string FileResource(StorageRequest request, string account) =>
        $"/file/{account}/{request.Resource}{(string.Equals(request.Query("sr"), "s", StringComparison.Ordinal) ? "" : "/" + request.Item)}";

    public static string ServiceLetter(ServiceKind service) => service switch
    {
        ServiceKind.Blob => "b",
        ServiceKind.Queue => "q",
        ServiceKind.Table => "t",
        ServiceKind.File => "f",
        _ => throw new InvalidOperationException($"No SAS letter for {service}.")
    };

    /// <summary>
    /// Limits of a token that this server can't enforce. Whoever made such a token relies on them, so it is refused.
    /// </summary>
    private static readonly Dictionary<string, string> UnsupportedLimits = new(StringComparer.Ordinal)
    {
        // The user has to show an Entra ID token as well, and this server can't tell who such a token really belongs to.
        ["sduoid"] = "for one user", ["skdutid"] = "for one user",
        ["ses"] = "with an encryption scope", ["srh"] = "that requires headers", ["srq"] = "that requires query parameters"
    };

    /// <summary>What the token is limited to, when this server does not support that, or null.</summary>
    public static string? UnsupportedLimit(StorageRequest request) =>
        UnsupportedLimits.FirstOrDefault(limit => request.Query(limit.Key) is not null).Value;

    /// <summary>
    /// The headers of a download that the URL asks for are part of the signature. The layout of an account SAS has none,
    /// so there anybody could add them to a link.
    /// </summary>
    public static bool SignsResponseHeaders(StorageRequest request) => IsPresent(request) && !IsAccountSas(request);

    /// <summary>What a user delegation key signs, or null when the service has no such tokens.</summary>
    public static string? UserDelegationText(StorageRequest request, string account) => request.Service switch
    {
        ServiceKind.Blob => BlobUserDelegationText(request, account),
        ServiceKind.Queue => Join(DelegationFields(request, $"/queue/{account}/{request.Resource}")),
        ServiceKind.File => Join([.. DelegationFields(request, FileResource(request, account)), .. ResponseHeaders(request)]),
        _ => null
    };

    private static string?[] DelegationKeyFields(StorageRequest request, string resource) =>
    [
        request.Query("sp"), request.Query("st"), request.Query("se"), resource,
        request.Query("skoid"), request.Query("sktid"), request.Query("skt"), request.Query("ske"),
        request.Query("sks"), request.Query("skv")
    ];

    private static string?[] DelegationFields(StorageRequest request, string resource) =>
    [
        .. DelegationKeyFields(request, resource), request.Query("skdutid"), request.Query("sduoid"),
        request.Query("sip"), request.Query("spr"), request.Query("sv")
    ];

    private static string BlobUserDelegationText(StorageRequest request, string account)
    {
        var fields = new List<string?>(DelegationKeyFields(request, BlobResource(request, account)));
        if (AtLeast(request, "2020-02-10"))
            fields.AddRange([request.Query("saoid"), request.Query("suoid"), request.Query("scid")]);
        if (AtLeast(request, "2025-07-05"))
            fields.AddRange([request.Query("skdutid"), request.Query("sduoid")]);
        fields.AddRange([request.Query("sip"), request.Query("spr"), request.Query("sv"), request.Query("sr"), SignedSnapshot(request)]);
        if (AtLeast(request, "2020-12-06"))
            fields.Add(request.Query("ses"));
        if (AtLeast(request, "2026-04-06"))
            fields.AddRange([request.Query("srh"), request.Query("srq")]);
        fields.AddRange(ResponseHeaders(request));
        return Join(fields);
    }

    /// <summary>Key handed out by Get User Delegation Key. Derived, so it needs no storage and survives restarts.</summary>
    public static byte[] DelegationKey(byte[] accountKey, params string?[] identity) =>
        HMACSHA256.HashData(accountKey, Encoding.UTF8.GetBytes("user-delegation-key\n" + string.Join('\n', identity)));

    public static DateTimeOffset? Date(string? text, string name)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : throw new StorageException(403, "AuthenticationFailed", $"The value '{text}' for '{name}' is not a valid date.");
    }

    private static string BlobText(StorageRequest request, string account)
    {
        var fields = new List<string?>(CommonFields(request, BlobResource(request, account)));
        if (SignsScope(request))
            fields.AddRange([request.Query("sr"), SignedSnapshot(request)]);
        if (AtLeast(request, "2020-12-06"))
            fields.Add(request.Query("ses"));
        fields.AddRange(ResponseHeaders(request));
        return Join(fields);
    }

    private static string?[] CommonFields(StorageRequest request, string resource) =>
    [
        request.Query("sp"), request.Query("st"), request.Query("se"), resource, request.Query("si"),
        request.Query("sip"), request.Query("spr"), request.Query("sv")
    ];

    private static string BlobResource(StorageRequest request, string account) => $"/blob/{account}/{request.Resource}" + request.Query("sr") switch
    {
        "c" => "",
        "d" => "/" + SignedDirectory(request),
        _ => "/" + request.Item
    };

    /// <summary>
    /// The directory a SAS was made for: as many segments of the requested path as the token says. A path outside of it
    /// begins differently, so its signature does not match.
    /// </summary>
    private static string SignedDirectory(StorageRequest request)
    {
        var segments = (request.Item ?? request.Query("directory") ?? "").Split('/');
        var depth = request.LongQuery("sdd");
        return depth > 0 && depth <= segments.Length
            ? string.Join('/', segments[..(int)depth])
            : throw new StorageException(403, "AuthorizationPermissionMismatch", "The path is not inside the directory of the shared access signature.");
    }

    /// <summary>What the token is for, sr, became a part of the signature with this version.</summary>
    public static bool SignsScope(StorageRequest request) => AtLeast(request, "2018-11-09");

    /// <summary>The token opens this one blob and nothing below its name.</summary>
    public static bool CoversOnlyBlob(StorageRequest request) => IsPresent(request) && request.Query("sr") is "b" or "bs" or "bv";

    // A blob SAS stays valid for the base blob only. The snapshot is part of the signature when sr=bs, the version when sr=bv.
    private static string? SignedSnapshot(StorageRequest request) => request.Query("sr") switch
    {
        "bs" => request.Query("snapshot"),
        "bv" => request.Query("versionid"),
        _ => null
    };

    private static string?[] ResponseHeaders(StorageRequest request) =>
        [request.Query("rscc"), request.Query("rscd"), request.Query("rsce"), request.Query("rscl"), request.Query("rsct")];

    private static bool AtLeast(StorageRequest request, string version) => string.CompareOrdinal(request.Query("sv"), version) >= 0;
    private static string Join(IEnumerable<string?> fields) => string.Join('\n', fields);
}
