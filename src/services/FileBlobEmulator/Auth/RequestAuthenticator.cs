using FileBlobEmulator.Hosting;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Auth;

/// <summary>Access rules stored on a container, queue or table.</summary>
public sealed record ResourceAccess(string? PublicAccess, IReadOnlyList<AccessPolicy> Policies);

/// <summary>The outcome of a successful check.</summary>
/// <param name="Rights">What the caller may do at all, or whoever made the token of the request.</param>
/// <param name="CreateOnly">The token may create a blob but not overwrite one.</param>
/// <param name="Bearer">Set when an Entra ID token was used.</param>
/// <param name="HasAccountKey">The caller proved knowledge of a key, or is signed in to the web page.</param>
/// <param name="Anonymous">Allowed by public access alone.</param>
/// <param name="Range">Limits a table SAS to some entities.</param>
public sealed record Grant(
    Rights Rights, bool CreateOnly = false, BearerIdentity? Bearer = null, bool HasAccountKey = false, bool Anonymous = false, KeyRange? Range = null)
{
    public Rights Rights { get; private set; } = Rights;

    /// <summary>
    /// Takes over the rights of a second check of the same request, see <see cref="RecheckedBody"/>. Handlers that check
    /// names from the body then use the rights of that moment. Everything else comes from the request and stays the same.
    /// </summary>
    internal void Renew(Grant now) => Rights = now.Rights;

    /// <summary>
    /// A key and Entra ID tokens are good for other requests too, as far as <see cref="Rights"/> go. A SAS or public access
    /// never is.
    /// </summary>
    public bool CoversAccount => HasAccountKey || Bearer is not null;

    /// <summary>Tells for the names in a list whether the caller may see them.</summary>
    internal Func<string, bool> Sees(StorageRequest request) => name => Rights.RoleFor(request.Store, request.Service, name) > Role.None;
}

/// <summary>Decides whether a request may run. Anything that is not explicitly allowed is refused.</summary>
public sealed class RequestAuthenticator(Accounts accounts, ServerOptions options)
{
    /// <param name="request">The request to check.</param>
    /// <param name="operation">What it wants to do.</param>
    /// <param name="loadAccess">Reads the access rules of a container, queue or table. Asked only when they matter.</param>
    /// <param name="outer">
    /// What the surrounding request was allowed to do, for a request inside another one: a copy source or a part of a batch.
    /// Also the access of a session of the UI. It counts only when the request has no credentials of its own.
    /// </param>
    public async Task<Grant> AuthorizeAsync(
        StorageRequest request, Operation operation, Func<ResourceKey, Task<ResourceAccess?>> loadAccess, Grant? outer = null)
    {
        // Refuses a store that this server does not have.
        _ = request.Store;
        if (operation.IsWrite && request.IsSecondary)
            throw new StorageException(403, "InsufficientAccountPermissions", "Write operations are not allowed on the secondary endpoint.");

        if (SasToken.IsPresent(request) && SasToken.UnsupportedLimit(request) is { } limit)
            throw StorageException.NotImplemented($"A shared access signature {limit}");

        var authorization = request.Header("Authorization");
        Grant grant;
        if (!string.IsNullOrEmpty(authorization))
            grant = FromHeader(request, operation, authorization);
        else if (SasToken.IsPresent(request))
            grant = SasToken.IsAccountSas(request) ? FromAccountSas(request, operation) : await FromServiceSasAsync(request, operation, loadAccess);
        // Access from outside obeys the same limits as when it is proven by the request itself.
        else if (outer is { CoversAccount: true } && (outer.Bearer is not null || !operation.BearerOnly))
            grant = outer;
        else if (await AllowsAnonymousAsync(request, operation, loadAccess))
            return new Grant(Rights.Nobody, Anonymous: true);
        else
            throw new StorageException(403, "AuthorizationFailure",
                "Server failed to authenticate the request. Make sure the value of the Authorization header is formed correctly including the signature.");

        await RequireRoleAsync(request, operation, grant.Rights, loadAccess);
        return grant;
    }

    /// <summary>
    /// Finds the store of a request that has neither its name in the address nor a signed name, only a token. The token is
    /// tried against the keys of every store. Without a match the main store stays, where it is refused.
    /// </summary>
    public void FindStoreOfToken(StorageRequest request)
    {
        if (request.Mount is null || request.FoundStore is null || request.Header("Authorization") is not null || !SasToken.IsPresent(request))
            return;
        var directory = accounts.Current;
        foreach (var store in directory.Stores)
        {
            if (FindSignerOfToken(request, directory.SignersOf(store)) is null)
                continue;
            request.EnterStore(directory, store);
            return;
        }
    }

    /// <summary>Checks a right that only the handler can name, because it stands in the body of the request.</summary>
    internal static void RequireRole(Grant grant, StorageRequest request, string name, Role role)
    {
        if (grant.Rights.RoleFor(request.Store, request.Service, name) < role)
            throw PermissionMismatch();
    }

    /// <summary>Key material for Get User Delegation Key.</summary>
    public byte[] DelegationKey(params string?[] identity) => SasToken.DelegationKey(options.Account.Keys[0], identity);

    // Anyone can make up a token. That is harmless only as long as everybody who reaches the server may do everything.
    private bool AcceptsEntraTokens => options.EntraTokens ?? (options.Gateway is null && !accounts.Current.HasLimitedAccess);

    private static async Task RequireRoleAsync(
        StorageRequest request, Operation operation, Rights rights, Func<ResourceKey, Task<ResourceAccess?>> loadAccess)
    {
        if (operation.HandlerChecksRights)
        {
            if (!rights.ReachesAny(request.Store, request.Service))
                throw PermissionMismatch();
            return;
        }

        var name = operation.Target ?? (request.Service == ServiceKind.Table ? request.Resource?.Split('(')[0] : request.Resource);
        var role = rights.RoleFor(request.Store, request.Service, name);
        if (role >= operation.Role)
            return;
        if (role > Role.None && operation.AlreadyExistsCode is { } code && await loadAccess(request.Key) is not null)
            throw new StorageException(409, code, "The specified resource already exists.");
        throw PermissionMismatch();
    }

    private Grant FromHeader(StorageRequest request, Operation operation, string authorization)
    {
        var space = authorization.IndexOf(' ', StringComparison.Ordinal);
        var scheme = space < 0 ? authorization : authorization[..space];
        var value = space < 0 ? "" : authorization[(space + 1)..].Trim();
        if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return AcceptsEntraTokens
                ? new Grant(Rights.All, Bearer: BearerToken.Validate(request, value))
                : throw new StorageException(403, "AuthenticationFailed",
                    "This server does not accept Entra ID tokens, because it cannot check who signed them. ENTRA_TOKENS=true turns them on.");
        }

        if (!scheme.Equals("SharedKey", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("SharedKeyLite", StringComparison.OrdinalIgnoreCase))
            throw new StorageException(400, "InvalidAuthenticationInfo", "Authentication information is not given in the correct format.");
        if (operation.BearerOnly)
            throw new StorageException(403, "AuthenticationFailed", "Only authentication scheme Bearer is supported for this operation.");
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        var signer = colon < 0 ? null : SignersNamed(request, value[..colon])
            .FirstOrDefault(signer => SharedKey.IsValid(request, scheme, value[..colon], value[(colon + 1)..], signer.Keys));
        if (signer is null)
            throw SignatureMismatch();
        accounts.MarkUsed(signer.AccessKey);
        return new Grant(signer.Rights, HasAccountKey: true);
    }

    private IEnumerable<Signer> SignersNamed(StorageRequest request, string signedName)
    {
        var directory = accounts.Current;
        var signers = directory.SignersNamed(request.Store, signedName);
        var suffix = Mount.SigningName("", request.Service);
        return request.Mount is not null && signedName.EndsWith(suffix, StringComparison.Ordinal)
            ? signers.Concat(directory.SignersNamed(request.Store, signedName[..^suffix.Length]))
            : signers;
    }

    private Grant FromAccountSas(StorageRequest request, Operation operation)
    {
        var signer = CheckSignature(request);
        CheckWindow(request, request.Query("st"), request.Query("se") ?? throw SignatureMismatch());
        if (request.Query("ss")?.Contains(SasToken.ServiceLetter(request.Service), StringComparison.Ordinal) != true)
            throw new StorageException(403, "AuthorizationServiceMismatch", "This request is not authorized to perform this operation using this service.");
        if (operation.BearerOnly)
            throw PermissionMismatch();
        var types = request.Query("srt") ?? "";
        if (!operation.AnyPermission && !Intersects(types, operation.ResourceTypes))
            throw new StorageException(403, "AuthorizationResourceTypeMismatch", "This request is not authorized to perform this operation using this resource type.");
        return CheckPermission(signer.Rights, operation, operation.AccountSas, request.Query("sp"));
    }

    private async Task<Grant> FromServiceSasAsync(StorageRequest request, Operation operation, Func<ResourceKey, Task<ResourceAccess?>> loadAccess)
    {
        var resource = request.Service == ServiceKind.Table ? request.Query("tn") : request.Resource;
        if (resource is null || request.Query("sv") is null)
            throw SignatureMismatch();
        if (request.Service == ServiceKind.Blob)
            CheckBlobScope(request, operation);
        if (request.Service == ServiceKind.File)
            CheckFileScope(request, operation);
        // The path of a batch names no table. Its parts are checked one by one.
        if (request.Service == ServiceKind.Table && !operation.AnyPermission &&
            !resource.Equals(request.Resource?.Split('(')[0], StringComparison.OrdinalIgnoreCase))
            throw PermissionMismatch();

        if (SasToken.IsUserDelegation(request))
        {
            // Its key was given to someone with an Entra ID token, so it is worth as much as such a token.
            if (!AcceptsEntraTokens || SasToken.UserDelegationText(request, request.Account) is null || request.Query("si") is not null ||
                !string.Equals(request.Query("sks"), SasToken.ServiceLetter(request.Service), StringComparison.Ordinal))
                throw SignatureMismatch();
            CheckWindow(request, request.Query("skt"), request.Query("ske") ?? throw SignatureMismatch());
        }

        var signer = CheckSignature(request);
        var (start, expiry, permission) = (request.Query("st"), request.Query("se"), request.Query("sp"));
        if (request.Query("si") is { } identifier)
        {
            var policy = (await loadAccess(request.Store.Resource(resource)))?.Policies.FirstOrDefault(policy => policy.Id.Equals(identifier, StringComparison.Ordinal))
                         ?? throw new StorageException(403, "AuthorizationFailure", "The stored access policy does not exist.");
            start ??= policy.Start;
            expiry ??= policy.Expiry;
            permission ??= policy.Permission;
        }

        CheckWindow(request, start, expiry ?? throw SignatureMismatch());
        var grant = CheckPermission(signer.Rights, operation, operation.ServiceSas, permission);
        return request.Service != ServiceKind.Table
            ? grant
            : grant with { Range = new KeyRange(request.Query("spk"), request.Query("srk"), request.Query("epk"), request.Query("erk")) };
    }

    private static void CheckBlobScope(StorageRequest request, Operation operation)
    {
        var scope = request.Query("sr");
        if (scope is not ("c" or "b" or "bs" or "bv" or "d"))
            throw SignatureMismatch();
        // Older signatures do not cover the scope, so whoever has the token could choose another one.
        if (scope is not ("c" or "b") && !SasToken.SignsScope(request))
            throw SignatureMismatch();
        if (scope is "c")
            return;
        if (scope is "d")
        {
            // The signature covers the directory, which SasToken takes from the path that is meant here.
            if (request.Item is null && !operation.ListsDirectory)
                throw PermissionMismatch();
            return;
        }

        if (operation.ContainerSasOnly || request.Item is null)
            throw PermissionMismatch();
        // The URL decides which snapshot or version is read, so it has to agree with what was signed.
        var readsSnapshot = request.HasQuery("snapshot") && !(scope is "b" && operation.BlobSasCoversSnapshots);
        if (scope is "bs" != readsSnapshot || scope is "bv" != request.HasQuery("versionid"))
            throw PermissionMismatch();
    }

    private static void CheckFileScope(StorageRequest request, Operation operation)
    {
        var scope = request.Query("sr");
        if (scope is not ("s" or "f"))
            throw SignatureMismatch();
        if (scope is "f" && (operation.ContainerSasOnly || request.Item is null))
            throw PermissionMismatch();
    }

    private static async Task<bool> AllowsAnonymousAsync(
        StorageRequest request, Operation operation, Func<ResourceKey, Task<ResourceAccess?>> loadAccess)
    {
        // Public access is only reading, never something that takes a permission of its own.
        if (operation.Public == PublicAccess.None || operation.AlsoNeeds.Length > 0 || request.Resource is null)
            return false;
        return (await loadAccess(request.Key))?.PublicAccess switch
        {
            "container" => true,
            "blob" => operation.Public == PublicAccess.Blob,
            _ => false
        };
    }

    /// <summary>Returns the key that the token of a request was made with.</summary>
    private Signer CheckSignature(StorageRequest request)
    {
        var signer = FindSignerOfToken(request, accounts.Current.SignersOf(request.Store)) ?? throw SignatureMismatch();
        if (string.Equals(request.Query("spr"), "https", StringComparison.OrdinalIgnoreCase) && !request.Http.Request.IsHttps)
            throw new StorageException(403, "AuthorizationProtocolMismatch", "This request is not authorized to perform this operation using this protocol.");
        accounts.MarkUsed(signer.AccessKey);
        return signer;
    }

    /// <summary>Tries every key and every name of it, because a token does not say which one it was made with.</summary>
    private static Signer? FindSignerOfToken(StorageRequest request, IEnumerable<Signer> signers)
    {
        var signature = request.Query("sig") ?? "";
        var isDelegated = !SasToken.IsAccountSas(request) && SasToken.IsUserDelegation(request);
        foreach (var signer in signers)
        {
            // Only the account key of the settings gives out keys for others.
            if (isDelegated && !signer.Rights.IsAll)
                continue;
            var keys = isDelegated ? signer.Keys.Select(key => DelegationKeyOf(request, key)).ToList() : signer.Keys;
            foreach (var name in signer.Names.SelectMany(request.SigningNames))
            {
                var text = SasToken.IsAccountSas(request) ? SasToken.AccountText(request, name)
                    : isDelegated ? SasToken.UserDelegationText(request, name)
                    : SasToken.ServiceText(request, name);
                if (text is not null && keys.Any(key => SharedKey.Matches(SharedKey.Sign(key, text), signature)))
                    return signer;
            }
        }

        return null;
    }

    private static byte[] DelegationKeyOf(StorageRequest request, byte[] key) => SasToken.DelegationKey(key, request.Query("skoid"),
        request.Query("sktid"), request.Query("skt"), request.Query("ske"), request.Query("sks"), request.Query("skv"));

    private static void CheckWindow(StorageRequest request, string? start, string expiry)
    {
        if (SasToken.Date(start, "st") > request.Now || SasToken.Date(expiry, "se") < request.Now)
            throw new StorageException(403, "AuthenticationFailed", "Signature not valid in the specified time frame.");
    }

    private static Grant CheckPermission(Rights rights, Operation operation, string accepted, string? granted)
    {
        granted ??= "";
        if (operation.AnyPermission && granted.Length > 0)
            return new Grant(rights);
        var allowed = operation.NeedsAllPermissions
            ? accepted.All(letter => granted.Contains(letter, StringComparison.Ordinal))
            : Intersects(granted, accepted);
        if (!allowed || !operation.AlsoNeeds.All(letter => granted.Contains(letter, StringComparison.Ordinal)))
            throw PermissionMismatch();
        return new Grant(rights, CreateOnly: operation.CreatesBlob && !granted.Contains('w', StringComparison.Ordinal));
    }

    private static bool Intersects(string left, string right) => left.Any(letter => right.Contains(letter, StringComparison.Ordinal));

    private static StorageException SignatureMismatch() => new(403, "AuthenticationFailed",
        "Server failed to authenticate the request. Make sure the value of Authorization header is formed correctly including the signature.");

    internal static StorageException PermissionMismatch() => new(403, "AuthorizationPermissionMismatch",
        "This request is not authorized to perform this operation using this permission.");
}
