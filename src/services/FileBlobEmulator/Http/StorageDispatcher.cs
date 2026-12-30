using System.Xml.Linq;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Hosting;
using FileBlobEmulator.Storage.Metadata;
using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Http;

/// <summary>What to run for a request, and the permission it needs.</summary>
public sealed record OperationRoute(Operation Operation, Func<StorageRequest, Grant, Task> Handler)
{
    /// <summary>Headers that only some operations apply. Any other operation refuses them.</summary>
    public IReadOnlyList<string> Accepts { get; init; } = [];

    /// <summary>Also refuses what other operations of the service take. For a protocol that shares the port with another.</summary>
    public bool AcceptsNothingElse { get; init; }
}

/// <summary>One protocol: Blob, Queue or Table.</summary>
public interface IStorageProtocol
{
    ServiceKind Kind { get; }

    /// <summary>Selects the operation. Throws when the request matches none, so nothing runs by accident.</summary>
    OperationRoute Resolve(StorageRequest request);

    Task<ResourceAccess?> LoadAccessAsync(ResourceKey resource);

    Task WriteErrorAsync(HttpContext http, StorageException failure, string requestId);
}

/// <summary>Runs every request through the same steps: parse, resolve, authorize, handle, report errors.</summary>
public sealed class StorageDispatcher(
    IEnumerable<IStorageProtocol> protocols,
    RequestAuthenticator authenticator,
    Accounts accounts,
    ServiceProperties properties,
    Hosting.ServerOptions options,
    ILogger<StorageDispatcher> logger)
{
    private const string DefaultVersion = "2025-11-05";

    private readonly Dictionary<ServiceKind, IStorageProtocol> _protocols = protocols.ToDictionary(protocol => protocol.Kind);

    /// <param name="http">The request to answer.</param>
    /// <param name="kind">The service it is for.</param>
    /// <param name="outer">
    /// Tells the access that was proven in another way than by this request, such as a session of the UI. Asked again after
    /// a body has arrived, and throws when the access has ended.
    /// </param>
    /// <param name="mount">Where the service starts, in a gateway that goes by the path.</param>
    public async Task HandleAsync(HttpContext http, ServiceKind kind, Func<Grant>? outer = null, Mount? mount = null)
    {
        var protocol = _protocols[kind];
        var requestId = Guid.NewGuid().ToString();
        try
        {
            var directory = accounts.Current;
            var request = StorageRequest.Parse(http, kind, directory, mount);
            requestId = request.RequestId;
            AddCommonHeaders(request);
            authenticator.FindStoreOfToken(request);
            var rules = await properties.GetAsync(request.Store, kind);
            if (HttpMethods.IsOptions(request.Method))
            {
                Cors.AnswerPreflight(request, rules);
                return;
            }

            Cors.AddHeaders(request, rules);
            Hosting.PathRouting.CheckClient(request, directory);
            var route = protocol.Resolve(request);
            var grant = await AuthorizeAsync(request, route.Operation, protocol, outer);
            KnownHeaders.Check(request, route);
            await route.Handler(request, grant);
        }
        catch (StorageException ex)
        {
            await ReportAsync(protocol, http, ex, requestId);
        }
        catch (Storage.BodyTooLargeException ex)
        {
            await ReportAsync(protocol, http, new StorageException(413, "RequestBodyTooLarge",
                $"The request body is too large and exceeds the maximum permissible limit of {ex.MaxLength} bytes."), requestId);
        }
        catch (Exception) when (http.RequestAborted.IsCancellationRequested)
        {
            // The client left. Whatever it was writing has not been committed.
        }
        catch (BadHttpRequestException ex)
        {
            await ReportAsync(protocol, http, new StorageException(ex.StatusCode, "InvalidInput", ex.Message), requestId);
        }
        catch (Storage.StorageUnavailableException ex)
        {
            // Nothing was changed. Clients answer this status by trying again.
            logger.LogError(ex, "Request {RequestId} failed because the storage is not available", requestId);
            await ReportAsync(protocol, http, new StorageException(503, "ServerBusy",
                "The server is currently unable to receive requests. Please retry your request."), requestId);
        }
        catch (Storage.CommitUnknownException ex)
        {
            logger.LogError(ex, "Request {RequestId} may or may not have taken effect", requestId);
            await ReportAsync(protocol, http, new StorageException(500, "OperationTimedOut",
                "The operation could not be completed within the permitted time. It may or may not have succeeded."), requestId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Request {RequestId} failed", requestId);
            await ReportAsync(protocol, http, new StorageException(500, "InternalError",
                "The server encountered an internal error. Please retry the request."), requestId);
        }
    }

    private async Task<Grant> AuthorizeAsync(StorageRequest request, Operation operation, IStorageProtocol protocol, Func<Grant>? outer)
    {
        var creation = accounts.Current.CreationOf(request.Store);
        var grant = await authenticator.AuthorizeAsync(request, operation, protocol.LoadAccessAsync, outer?.Invoke());
        RecheckedBody.Attach(request.Http, async () =>
        {
            // Another store of the same name is not the one that this request was sent to.
            if (accounts.Current.CreationOf(request.Store) != creation)
                throw new StorageException(404, "ResourceNotFound", "The storage account was deleted.");
            grant.Renew(await authenticator.AuthorizeAsync(request, operation, protocol.LoadAccessAsync, outer?.Invoke()));
        });
        return grant;
    }

    /// <summary>Checks a copy source on this server as if the client had read it itself.</summary>
    /// <param name="request">The request that copies.</param>
    /// <param name="grant">What it is allowed to do.</param>
    /// <param name="url">Address of the source.</param>
    /// <param name="sources">What can be read in each service that is a valid source.</param>
    /// <param name="isPath">The address is one of Data Lake, where a single segment is a file system and not a root blob.</param>
    public async Task<StorageRequest> AuthorizeSourceAsync(
        StorageRequest request, Grant grant, string url, IReadOnlyDictionary<ServiceKind, Operation> sources, bool isPath = false)
    {
        var (source, read) = OpenSource(request, url, sources, isPath);
        try
        {
            await authenticator.AuthorizeAsync(source, read, _protocols[source.Service].LoadAccessAsync, grant);
            return source;
        }
        catch (StorageException ex)
        {
            throw new StorageException(ex.Status, "CannotVerifyCopySource", ex.Message);
        }
    }

    /// <summary>
    /// The source as a request of its own, and the operation it stands for. Everything that depends on how the address is
    /// written happens here, so that nothing decides whether the access is checked afterwards.
    /// </summary>
    private (StorageRequest Source, Operation Read) OpenSource(
        StorageRequest request, string url, IReadOnlyDictionary<ServiceKind, Operation> sources, bool isPath)
    {
        // A name with # or \ that is not encoded would mean another source than the client named.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Fragment.Length > 0 || url.Contains('\\', StringComparison.Ordinal))
            throw StorageException.InvalidHeader("x-ms-copy-source", url);
        // Only this server is a valid source. Fetching any URL a client names would let it reach internal services.
        if (FindService(uri, request) is not var (kind, host, mount) || !sources.TryGetValue(kind, out var read))
            throw new StorageException(400, "CannotVerifyCopySource", "The copy source has to be on this server, under the same host name as the request, and in a service this operation can copy from.");

        var http = CreateContext(request, "GET", uri.PathAndQuery);
        http.Request.Host = host;
        if (request.Header("x-ms-copy-source-authorization") is { } authorization)
            http.Request.Headers.Authorization = authorization;
        // Without credentials of its own it is read with those of the request, which are good for the same store.
        var source = StorageRequest.Parse(http, kind, accounts.Current, mount, request.Store);
        authenticator.FindStoreOfToken(source);
        // It names something to read or move, not an operation on it. Those have permissions and checks of their own.
        if (source.HasQuery("comp") || source.HasQuery("restype"))
            throw StorageException.InvalidHeader("x-ms-copy-source", url);
        if (kind == ServiceKind.Blob && !isPath && source is { Resource: not null, Item: null })
            source.AddressRootBlob(Blob.BlobProtocol.RootContainer);
        return (source, read);
    }

    /// <summary>
    /// The service of this server that a URL points to and the name to ask it by, or null when it is another server. The
    /// name stays the one the client uses for this server.
    /// </summary>
    private (ServiceKind Kind, HostString Host, Mount? Mount)? FindService(Uri uri, StorageRequest request)
    {
        var host = request.Http.Request.Host;
        // The port the client uses can differ from the one the server listens on, for example with docker run -p.
        var defaultPort = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
        var samePort = uri.Port == (host.Port ?? defaultPort);
        // In the gateway every service has a name of its own, and all of them the same port.
        if (samePort && options.Gateway is { } gateway && gateway.Find(host.Host, accounts.Current) is { Kind: SiteKind.Storage } &&
            gateway.Find(uri.Host, accounts.Current) is { Kind: SiteKind.Storage } site)
            return (site.Service, new HostString(uri.Authority), null);
        // localhost, 127.0.0.1 and [::1] name the same server, and clients mix them.
        var sameHost = uri.Host.Equals(host.Host, StringComparison.OrdinalIgnoreCase) ||
                       (uri.IsLoopback && Uri.TryCreate($"http://{host.Host}/", UriKind.Absolute, out var own) && own.IsLoopback);
        if (!sameHost)
            return null;
        if (request.Mount is { } mount)
        {
            if (!samePort)
                return null;
            // A client that has only its own service at the root means that one. For all others the root has blobs.
            var target = Hosting.PathRouting.FindService(uri.PathAndQuery, "", accounts.Current,mount.Prefix.Length == 0 ? request.Service : ServiceKind.Blob);
            return (target.Service, host, target.Mount);
        }

        if (samePort)
            return (request.Service, host, null);
        return options.Ports.TryGetValue(uri.Port, out var kind)
            ? (kind, kind == request.Service ? host : new HostString(host.Host, uri.Port), null)
            : null;
    }

    /// <summary>A context for a request that arrives inside another one, such as a batch part.</summary>
    public static DefaultHttpContext CreateContext(StorageRequest outer, string method, string target)
    {
        var http = new DefaultHttpContext { RequestServices = outer.Http.RequestServices, RequestAborted = outer.Aborted };
        http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = target;
        http.Request.Method = method;
        http.Request.Scheme = outer.Http.Request.Scheme;
        http.Request.Host = outer.Http.Request.Host;
        http.Response.Body = new MemoryStream();
        return http;
    }

    public static XElement ErrorXml(StorageException error, string requestId) =>
        new("Error", new XElement("Code", error.Code), new XElement("Message", ErrorText(error, requestId)));

    public static string ErrorText(StorageException error, string requestId) =>
        $"{error.Message}\nRequestId:{requestId}\nTime:{XmlBody.Iso8601(DateTimeOffset.UtcNow)}";

    private static void AddCommonHeaders(StorageRequest request)
    {
        var headers = request.Http.Response.Headers;
        headers["x-ms-request-id"] = request.RequestId;
        headers["x-ms-version"] = request.Header("x-ms-version") ?? request.Query("sv") ?? DefaultVersion;
        if (request.Header("x-ms-client-request-id") is { Length: <= 1024 } clientId)
            headers["x-ms-client-request-id"] = clientId;
    }

    private async Task ReportAsync(IStorageProtocol protocol, HttpContext http, StorageException error, string requestId)
    {
        if (http.Response.HasStarted)
        {
            // Part of a success response is already out. Cutting the connection is the only way to signal failure.
            logger.LogError("Request {RequestId} failed after the response started: {Code}", requestId, error.Code);
            http.Abort();
            return;
        }

        http.Response.StatusCode = error.Status;
        http.Response.ContentLength = null;
        http.Response.Headers["x-ms-error-code"] = error.Code;
        foreach (var (name, value) in error.Headers)
            http.Response.Headers[name] = value;
        if (error.Status != 304 && !HttpMethods.IsHead(http.Request.Method))
            await protocol.WriteErrorAsync(http, error, requestId);
    }
}
