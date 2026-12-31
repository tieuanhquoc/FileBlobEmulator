using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Hosting;

/// <summary>
/// Tells the services apart by the path, for a gateway with a single host name. Blobs are at the root, because the SDK for
/// .NET takes the first segment for the container. Every prefix starts with "_", which no container name may contain.
/// File shares have no prefix. The SDKs for .NET, Go and JavaScript take it for the share when they rename a file, which
/// can end in the wrong directory. Their clients use the root, with <see cref="Mount.SigningName"/> for the account.
/// </summary>
internal static class PathRouting
{
    /// <summary>Where the web page is. At the root, its addresses would be those of containers.</summary>
    public const string PagePrefix = "/_ui";

    /// <summary>Not "/health", which is a blob in the root container here.</summary>
    public const string HealthPath = "/_health";

    // Stored content has the same origin as the web page here. Without this, a stored page could use the session of whoever
    // opens it. A sandbox gives it an origin of its own.
    private const string ContentPolicy = "sandbox";

    private static readonly (string Prefix, ServiceKind Kind)[] Prefixes =
        [("/_queue", ServiceKind.Queue), ("/_table", ServiceKind.Table)];

    // How the SDKs name themselves, in lower case. Those for blobs and Data Lake are missing, because they belong at the root.
    private static readonly (string Name, ServiceKind Kind)[] Clients =
    [
        ("storage.queues", ServiceKind.Queue), ("storage-queue", ServiceKind.Queue), ("azqueue", ServiceKind.Queue),
        ("data.tables", ServiceKind.Table), ("data-tables", ServiceKind.Table), ("aztables", ServiceKind.Table),
        ("storage.files.shares", ServiceKind.File), ("storage-file-share", ServiceKind.File), ("azfile", ServiceKind.File)
    ];

    // Microsoft.Azure.Storage 11 and what came before it name themselves alike for every service.
    private const string OldClients = "azure-storage";

    public static Site Find(HttpRequest request, string target, AccountDirectory accounts)
    {
        var (path, query) = StorageRequest.SplitTarget(target);
        var isRead = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        // Every request of a storage client for the account itself has a query.
        if (Mount.Contains(PagePrefix, path) || (isRead && path is "" or "/" && query.Length == 0))
            return new Site(SiteKind.Page);
        return FindService(target, request.Headers.Authorization.ToString(), accounts, ServiceKind.Blob);
    }

    /// <summary>The service that an address belongs to.</summary>
    /// <param name="target">Path and query.</param>
    /// <param name="authorization">The header of the request, empty when there is none.</param>
    /// <param name="accounts">The stores and keys of this server.</param>
    /// <param name="atRoot">What an address without a prefix means when its credentials do not say more.</param>
    public static Site FindService(string target, string authorization, AccountDirectory accounts, ServiceKind atRoot)
    {
        var (path, query) = StorageRequest.SplitTarget(target);
        foreach (var (prefix, kind) in Prefixes)
        {
            if (Mount.Contains(prefix, path))
                return new Site(SiteKind.Storage, kind, new Mount(prefix));
        }

        return new Site(SiteKind.Storage, SignedService(query, authorization, accounts) ?? atRoot, new Mount(""));
    }

    public static string PrefixOf(ServiceKind kind) => Prefixes.FirstOrDefault(prefix => prefix.Kind == kind).Prefix ?? "";

    /// <summary>
    /// The service that the credentials are made for, or null when they do not say. It is only read here. A signature that
    /// does not fit is refused afterwards like any other.
    /// </summary>
    private static ServiceKind? SignedService(string query, string authorization, AccountDirectory accounts)
    {
        if (accounts.ReadSigningName(StorageRequest.SignedName(authorization))?.Service is { } signed)
            return signed;
        var token = StorageRequest.ParseQuery(query).DistinctBy(pair => pair.Name, StringComparer.Ordinal).ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        if (!token.ContainsKey("sig"))
            return null;
        // An account SAS lists the letters of its services.
        if (token.TryGetValue("ss", out var services))
        {
            return services switch
            {
                "q" => ServiceKind.Queue,
                "t" => ServiceKind.Table,
                "f" => ServiceKind.File,
                "b" => ServiceKind.Blob,
                _ => null
            };
        }

        if (token.ContainsKey("tn"))
            return ServiceKind.Table;
        if (!token.TryGetValue("sr", out var resource))
            return ServiceKind.Queue;
        return resource is "s" or "f" ? ServiceKind.File : ServiceKind.Blob;
    }

    /// <summary>
    /// Refuses a client of another service. An SDK that has lost the path of its address sends what is a valid address of a
    /// blob, which could be changed or deleted by mistake. The name of the client only ever leads to a refusal, never to
    /// another service.
    /// </summary>
    public static void CheckClient(StorageRequest request, AccountDirectory accounts)
    {
        if (request.Mount is not { } mount)
            return;
        // The name the client uses, which can be that of a key.
        var account = accounts.ReadSigningName(StorageRequest.SignedName(request.Header("Authorization") ?? ""))?.Name ?? request.Account;
        foreach (var product in request.Http.Request.Headers.UserAgent.ToString().ToLowerInvariant().Split(' '))
        {
            var client = product.Split('/')[0];
            if (client == OldClients && mount.Prefix.Length == 0 && !SaysService(request, accounts))
            {
                throw new StorageException(400, "InvalidUri",
                    $"This client does not tell which service it is for. Give it the address of the gateway without a path and the account name '{account}-blob', '{account}-queue', '{account}-table' or '{account}-file', with the same key.");
            }

            if (!client.StartsWith("az", StringComparison.Ordinal) ||
                Clients.FirstOrDefault(known => client.EndsWith(known.Name, StringComparison.Ordinal)) is not { Name: not null } known || known.Kind == request.Service)
                continue;
            throw new StorageException(400, "InvalidUri",
                $"This is a client for the {known.Kind.ToString().ToLowerInvariant()} service, but its request would reach the {request.Service.ToString().ToLowerInvariant()} service. " +
                $"Give it the address of the gateway without a path and the account name '{Mount.SigningName(account, known.Kind)}', with the same key.");
        }
    }

    /// <summary>Whether the credentials name a service. Without any, a request can only read what is public.</summary>
    private static bool SaysService(StorageRequest request, AccountDirectory accounts)
    {
        var (_, query) = StorageRequest.SplitTarget(request.Http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget);
        var authorization = request.Http.Request.Headers.Authorization.ToString();
        return (authorization.Length == 0 && !request.HasQuery("sig")) || SignedService(query, authorization, accounts) is not null;
    }

    /// <summary>Keeps stored content away from the web page, which has the same origin.</summary>
    public static void Isolate(HttpResponse response)
    {
        response.OnStarting(() =>
        {
            response.Headers.XContentTypeOptions = "nosniff";
            // Browsers refuse to show a PDF in a sandbox. Their viewers do not run it with the origin of the address.
            if (!string.Equals(response.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
                response.Headers.ContentSecurityPolicy = ContentPolicy;
            return Task.CompletedTask;
        });
    }
}
