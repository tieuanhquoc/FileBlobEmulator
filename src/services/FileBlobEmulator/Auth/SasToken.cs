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

    public static string AccountText(StorageRequest request)
    {
        var fields = new List<string?>
        {
            request.Account, request.Query("sp"), request.Query("ss"), request.Query("srt"), request.Query("st"),
            request.Query("se"), request.Query("sip"), request.Query("spr"), request.Query("sv")
        };
        if (AtLeast(request, "2020-12-06"))
            fields.Add(request.Query("ses"));
        fields.Add("");
        return Join(fields);
    }

    public static string ServiceText(StorageRequest request) => request.Service switch
    {
        ServiceKind.Blob => BlobText(request),
        ServiceKind.Queue => Join([.. CommonFields(request, $"/queue/{request.Account}/{request.Resource}")]),
        _ => Join([
            .. CommonFields(request, $"/table/{request.Account}/{request.Query("tn")?.ToLowerInvariant()}"),
            request.Query("spk"), request.Query("srk"), request.Query("epk"), request.Query("erk")
        ])
    };

    public static string UserDelegationText(StorageRequest request)
    {
        var fields = new List<string?>
        {
            request.Query("sp"), request.Query("st"), request.Query("se"), BlobResource(request),
            request.Query("skoid"), request.Query("sktid"), request.Query("skt"), request.Query("ske"),
            request.Query("sks"), request.Query("skv")
        };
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

    private static string BlobText(StorageRequest request)
    {
        var fields = new List<string?>(CommonFields(request, BlobResource(request)));
        if (AtLeast(request, "2018-11-09"))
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

    private static string BlobResource(StorageRequest request) =>
        $"/blob/{request.Account}/{request.Resource}{(string.Equals(request.Query("sr"), "c", StringComparison.Ordinal) ? "" : "/" + request.Item)}";

    // A blob SAS stays valid for the base blob only. The snapshot is part of the signature when sr=bs.
    private static string? SignedSnapshot(StorageRequest request) =>
        string.Equals(request.Query("sr"), "bs", StringComparison.Ordinal) ? request.Query("snapshot") : null;

    private static string?[] ResponseHeaders(StorageRequest request) =>
        [request.Query("rscc"), request.Query("rscd"), request.Query("rsce"), request.Query("rscl"), request.Query("rsct")];

    private static bool AtLeast(StorageRequest request, string version) => string.CompareOrdinal(request.Query("sv"), version) >= 0;
    private static string Join(IEnumerable<string?> fields) => string.Join('\n', fields);
}
