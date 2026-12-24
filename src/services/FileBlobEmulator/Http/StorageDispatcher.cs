using System.Xml.Linq;
using FileBlobEmulator.Auth;
using Microsoft.AspNetCore.Http.Features;

namespace FileBlobEmulator.Http;

/// <summary>What to run for a request, and the permission it needs.</summary>
public sealed record OperationRoute(Operation Operation, Func<StorageRequest, Grant, Task> Handler);

/// <summary>One protocol: Blob, Queue or Table.</summary>
public interface IStorageProtocol
{
    ServiceKind Kind { get; }

    /// <summary>Selects the operation. Throws when the request matches none, so nothing runs by accident.</summary>
    OperationRoute Resolve(StorageRequest request);

    Task<ResourceAccess?> LoadAccessAsync(string resource);

    Task WriteErrorAsync(HttpContext http, StorageException failure, string requestId);
}

/// <summary>Runs every request through the same steps: parse, resolve, authorize, handle, report errors.</summary>
public sealed class StorageDispatcher(
    IEnumerable<IStorageProtocol> protocols,
    RequestAuthenticator authenticator,
    StorageAccount account,
    ServiceProperties properties,
    ILogger<StorageDispatcher> logger)
{
    private const string DefaultVersion = "2025-11-05";

    // These change the meaning of the body or require encryption. Ignoring them would store something else than the
    // client asked for while reporting success.
    private static readonly string[] UnsupportedHeaders =
        ["x-ms-structured-body", "x-ms-encryption-key", "x-ms-encryption-scope", "x-ms-source-encryption-key"];

    private readonly Dictionary<ServiceKind, IStorageProtocol> _protocols = protocols.ToDictionary(protocol => protocol.Kind);

    public async Task HandleAsync(HttpContext http, ServiceKind kind)
    {
        var protocol = _protocols[kind];
        var requestId = Guid.NewGuid().ToString();
        try
        {
            var request = StorageRequest.Parse(http, kind, account.Name);
            requestId = request.RequestId;
            AddCommonHeaders(request);
            if (HttpMethods.IsOptions(request.Method))
            {
                Cors.AnswerPreflight(request, await properties.GetAsync(kind));
                return;
            }

            Cors.AddHeaders(request, await properties.GetAsync(kind));
            var route = protocol.Resolve(request);
            var grant = await authenticator.AuthorizeAsync(request, route.Operation, protocol.LoadAccessAsync);
            RejectUnsupportedHeaders(request);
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

    /// <summary>Checks a copy source on this server as if the client had read it itself.</summary>
    public async Task<StorageRequest> AuthorizeSourceAsync(StorageRequest request, Grant grant, string url, Operation read)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw StorageException.InvalidHeader("x-ms-copy-source", url);
        // Only this server is a valid source. Fetching any URL a client names would let it reach internal services.
        if (!IsThisServer(uri, request.Http.Request.Host))
            throw new StorageException(400, "CannotVerifyCopySource", "Copying from another server is not supported. Use the same host name as the request.");

        var http = CreateContext(request, "GET", uri.PathAndQuery);
        http.Request.Host = request.Http.Request.Host;
        if (request.Header("x-ms-copy-source-authorization") is { } authorization)
            http.Request.Headers.Authorization = authorization;
        var source = StorageRequest.Parse(http, ServiceKind.Blob, account.Name);
        // Whoever holds the account key, or a token for the account, could read the source directly.
        var trusted = (grant.HasAccountKey || grant.Bearer is not null) && !SasToken.IsPresent(source) &&
                      http.Request.Headers.Authorization.Count == 0 && source.Account.Equals(account.Name, StringComparison.Ordinal);
        if (trusted)
            return source;
        try
        {
            await authenticator.AuthorizeAsync(source, read, _protocols[ServiceKind.Blob].LoadAccessAsync);
            return source;
        }
        catch (StorageException ex)
        {
            throw new StorageException(ex.Status, "CannotVerifyCopySource", ex.Message);
        }
    }

    // localhost, 127.0.0.1 and [::1] name the same server, and clients mix them.
    private static bool IsThisServer(Uri uri, HostString host)
    {
        var defaultPort = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
        if (uri.Port != (host.Port ?? defaultPort))
            return false;
        return uri.Host.Equals(host.Host, StringComparison.OrdinalIgnoreCase) ||
               (uri.IsLoopback && Uri.TryCreate($"http://{host.Host}/", UriKind.Absolute, out var own) && own.IsLoopback);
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
        new("Error", new XElement("Code", error.Code), new XElement("Message",
            $"{error.Message}\nRequestId:{requestId}\nTime:{XmlBody.Iso8601(DateTimeOffset.UtcNow)}"));

    private static void AddCommonHeaders(StorageRequest request)
    {
        var headers = request.Http.Response.Headers;
        headers["x-ms-request-id"] = request.RequestId;
        headers["x-ms-version"] = request.Header("x-ms-version") ?? request.Query("sv") ?? DefaultVersion;
        if (request.Header("x-ms-client-request-id") is { Length: <= 1024 } clientId)
            headers["x-ms-client-request-id"] = clientId;
    }

    private static void RejectUnsupportedHeaders(StorageRequest request)
    {
        if (request.Service == ServiceKind.Blob && Array.Find(UnsupportedHeaders, name => request.Header(name) is not null) is { } header)
            throw new StorageException(400, "UnsupportedHeader", $"The header '{header}' is not supported by this server.");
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
