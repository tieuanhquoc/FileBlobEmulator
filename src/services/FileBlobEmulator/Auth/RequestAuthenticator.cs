using FileBlobEmulator.Http;

namespace FileBlobEmulator.Auth;

/// <summary>The storage account this server answers for.</summary>
public sealed record StorageAccount(string Name, IReadOnlyList<byte[]> Keys);

/// <summary>Access rules stored on a container, queue or table.</summary>
public sealed record ResourceAccess(string? PublicAccess, IReadOnlyList<AccessPolicy> Policies);

/// <summary>The outcome of a successful check.</summary>
/// <param name="CreateOnly">The token may create a blob but not overwrite one.</param>
/// <param name="Bearer">Set when an Entra ID token was used.</param>
/// <param name="HasAccountKey">The caller proved knowledge of the account key.</param>
/// <param name="Anonymous">Allowed by public access alone.</param>
/// <param name="Range">Limits a table SAS to some entities.</param>
public sealed record Grant(
    bool CreateOnly = false, BearerIdentity? Bearer = null, bool HasAccountKey = false, bool Anonymous = false, KeyRange? Range = null)
{
    /// <summary>The account key and Entra ID tokens open everything in the account. A SAS or public access never does.</summary>
    public bool CoversAccount => HasAccountKey || Bearer is not null;
}

/// <summary>Decides whether a request may run. Anything that is not explicitly allowed is refused.</summary>
public sealed class RequestAuthenticator(StorageAccount account)
{
    /// <param name="request">The request to check.</param>
    /// <param name="operation">What it wants to do.</param>
    /// <param name="loadAccess">Reads the access rules of a container, queue or table. Asked only when they matter.</param>
    /// <param name="outer">
    /// What the surrounding request was allowed to do, for a request inside another one: a copy source or a part of a batch.
    /// Also the access of a session of the UI. It counts only when the request has no credentials of its own.
    /// </param>
    public async Task<Grant> AuthorizeAsync(
        StorageRequest request, Operation operation, Func<string, Task<ResourceAccess?>> loadAccess, Grant? outer = null)
    {
        if (!string.Equals(request.Account, account.Name, StringComparison.Ordinal))
            throw new StorageException(404, "ResourceNotFound", $"The storage account '{request.Account}' does not exist on this server.");
        if (operation.IsWrite && request.IsSecondary)
            throw new StorageException(403, "InsufficientAccountPermissions", "Write operations are not allowed on the secondary endpoint.");

        var authorization = request.Header("Authorization");
        if (!string.IsNullOrEmpty(authorization))
            return FromHeader(request, operation, authorization);
        if (SasToken.IsPresent(request))
            return SasToken.IsAccountSas(request) ? FromAccountSas(request, operation) : await FromServiceSasAsync(request, operation, loadAccess);
        // Access from outside obeys the same limits as when it is proven by the request itself.
        if (outer is { CoversAccount: true } && (outer.Bearer is not null || !operation.BearerOnly))
            return outer;
        if (await AllowsAnonymousAsync(request, operation, loadAccess))
            return new Grant(Anonymous: true);
        throw new StorageException(403, "AuthorizationFailure",
            "Server failed to authenticate the request. Make sure the value of the Authorization header is formed correctly including the signature.");
    }

    /// <summary>Key material for Get User Delegation Key.</summary>
    public byte[] DelegationKey(params string?[] identity) => SasToken.DelegationKey(account.Keys[0], identity);

    private Grant FromHeader(StorageRequest request, Operation operation, string authorization)
    {
        var space = authorization.IndexOf(' ', StringComparison.Ordinal);
        var scheme = space < 0 ? authorization : authorization[..space];
        var value = space < 0 ? "" : authorization[(space + 1)..].Trim();
        if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            return new Grant(Bearer: BearerToken.Validate(request, value));

        if (!scheme.Equals("SharedKey", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("SharedKeyLite", StringComparison.OrdinalIgnoreCase))
            throw new StorageException(400, "InvalidAuthenticationInfo", "Authentication information is not given in the correct format.");
        if (operation.BearerOnly)
            throw new StorageException(403, "AuthenticationFailed", "Only authentication scheme Bearer is supported for this operation.");
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || !SharedKey.Matches(account.Name, value[..colon]) ||
            !SharedKey.IsValid(request, scheme, value[(colon + 1)..], account.Keys))
            throw SignatureMismatch();
        return new Grant(HasAccountKey: true);
    }

    private Grant FromAccountSas(StorageRequest request, Operation operation)
    {
        CheckSignature(request, SasToken.AccountText(request), account.Keys);
        CheckWindow(request, request.Query("st"), request.Query("se") ?? throw SignatureMismatch());
        var serviceLetter = request.Service switch { ServiceKind.Blob => 'b', ServiceKind.Queue => 'q', _ => 't' };
        if (request.Query("ss")?.Contains(serviceLetter, StringComparison.Ordinal) != true)
            throw new StorageException(403, "AuthorizationServiceMismatch", "This request is not authorized to perform this operation using this service.");
        if (operation.BearerOnly)
            throw PermissionMismatch();
        var types = request.Query("srt") ?? "";
        if (!operation.AnyPermission && !Intersects(types, operation.ResourceTypes))
            throw new StorageException(403, "AuthorizationResourceTypeMismatch", "This request is not authorized to perform this operation using this resource type.");
        return CheckPermission(operation, operation.AccountSas, request.Query("sp"));
    }

    private async Task<Grant> FromServiceSasAsync(StorageRequest request, Operation operation, Func<string, Task<ResourceAccess?>> loadAccess)
    {
        var resource = request.Service == ServiceKind.Table ? request.Query("tn") : request.Resource;
        if (resource is null || request.Query("sv") is null)
            throw SignatureMismatch();
        if (request.Service == ServiceKind.Blob)
            CheckBlobScope(request, operation);
        // The path of a batch names no table. Its parts are checked one by one.
        if (request.Service == ServiceKind.Table && !operation.AnyPermission &&
            !resource.Equals(request.Resource?.Split('(')[0], StringComparison.OrdinalIgnoreCase))
            throw PermissionMismatch();

        if (SasToken.IsUserDelegation(request))
        {
            if (request.Service != ServiceKind.Blob || !string.Equals(request.Query("sks"), "b", StringComparison.Ordinal) || request.Query("si") is not null)
                throw SignatureMismatch();
            CheckWindow(request, request.Query("skt"), request.Query("ske") ?? throw SignatureMismatch());
            var keys = account.Keys.Select(key => SasToken.DelegationKey(key, request.Query("skoid"), request.Query("sktid"),
                request.Query("skt"), request.Query("ske"), request.Query("sks"), request.Query("skv"))).ToList();
            CheckSignature(request, SasToken.UserDelegationText(request), keys);
        }
        else
        {
            CheckSignature(request, SasToken.ServiceText(request), account.Keys);
        }

        var (start, expiry, permission) = (request.Query("st"), request.Query("se"), request.Query("sp"));
        if (request.Query("si") is { } identifier)
        {
            var policy = (await loadAccess(resource))?.Policies.FirstOrDefault(policy => policy.Id.Equals(identifier, StringComparison.Ordinal))
                         ?? throw new StorageException(403, "AuthorizationFailure", "The stored access policy does not exist.");
            start ??= policy.Start;
            expiry ??= policy.Expiry;
            permission ??= policy.Permission;
        }

        CheckWindow(request, start, expiry ?? throw SignatureMismatch());
        var grant = CheckPermission(operation, operation.ServiceSas, permission);
        return request.Service != ServiceKind.Table
            ? grant
            : grant with { Range = new KeyRange(request.Query("spk"), request.Query("srk"), request.Query("epk"), request.Query("erk")) };
    }

    private static void CheckBlobScope(StorageRequest request, Operation operation)
    {
        var scope = request.Query("sr");
        if (scope is not ("c" or "b" or "bs"))
            throw SignatureMismatch();
        if (scope is "c")
            return;
        if (operation.ContainerSasOnly || request.Item is null)
            throw PermissionMismatch();
        // The URL decides which version is read, so it has to agree with what was signed.
        if (scope is "b" == request.HasQuery("snapshot"))
            throw PermissionMismatch();
    }

    private static async Task<bool> AllowsAnonymousAsync(
        StorageRequest request, Operation operation, Func<string, Task<ResourceAccess?>> loadAccess)
    {
        if (operation.Public == PublicAccess.None || request.Resource is null)
            return false;
        return (await loadAccess(request.Resource))?.PublicAccess switch
        {
            "container" => true,
            "blob" => operation.Public == PublicAccess.Blob,
            _ => false
        };
    }

    private static void CheckSignature(StorageRequest request, string text, IEnumerable<byte[]> keys)
    {
        var signature = request.Query("sig") ?? "";
        if (!keys.Any(key => SharedKey.Matches(SharedKey.Sign(key, text), signature)))
            throw SignatureMismatch();
        if (string.Equals(request.Query("spr"), "https", StringComparison.OrdinalIgnoreCase) && !request.Http.Request.IsHttps)
            throw new StorageException(403, "AuthorizationProtocolMismatch", "This request is not authorized to perform this operation using this protocol.");
    }

    private static void CheckWindow(StorageRequest request, string? start, string expiry)
    {
        if (SasToken.Date(start, "st") > request.Now || SasToken.Date(expiry, "se") < request.Now)
            throw new StorageException(403, "AuthenticationFailed", "Signature not valid in the specified time frame.");
    }

    private static Grant CheckPermission(Operation operation, string accepted, string? granted)
    {
        granted ??= "";
        if (operation.AnyPermission && granted.Length > 0)
            return new Grant();
        var allowed = operation.NeedsAllPermissions
            ? accepted.All(letter => granted.Contains(letter, StringComparison.Ordinal))
            : Intersects(granted, accepted);
        if (!allowed)
            throw PermissionMismatch();
        return new Grant(CreateOnly: operation.CreatesBlob && !granted.Contains('w', StringComparison.Ordinal));
    }

    private static bool Intersects(string left, string right) => left.Any(letter => right.Contains(letter, StringComparison.Ordinal));

    private static StorageException SignatureMismatch() => new(403, "AuthenticationFailed",
        "Server failed to authenticate the request. Make sure the value of Authorization header is formed correctly including the signature.");

    internal static StorageException PermissionMismatch() => new(403, "AuthorizationPermissionMismatch",
        "This request is not authorized to perform this operation using this permission.");
}
