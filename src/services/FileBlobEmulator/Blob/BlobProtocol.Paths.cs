using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;
using static FileBlobEmulator.Http.LeaseProtocol;
using static FileBlobEmulator.Http.ProtocolParts;

namespace FileBlobEmulator.Blob;

/// <summary>
/// Data Lake Storage: the same data as files in directories. It shares the port with the Blob service, because clients
/// use both for one account, and its requests can be told apart by their parameters.
/// </summary>
public sealed partial class BlobProtocol
{
    private const string DataLakeItem = "data-lake";
    private const string LeaseIdHeader = "x-ms-lease-id";
    private const string SourceLeaseIdHeader = "x-ms-source-lease-id";

    private static readonly string[] AccessHeaders = [PathHeaders.Owner, PathHeaders.Group, PathHeaders.Permissions, PathHeaders.Acl];

    private static readonly string[] SourceHeaders =
    [
        PathHeaders.RenameSource, SourceLeaseIdHeader, "x-ms-source-if-match", "x-ms-source-if-none-match",
        "x-ms-source-if-modified-since", "x-ms-source-if-unmodified-since"
    ];

    private static readonly JsonSerializerOptions WithoutNulls = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    // Clients of Data Lake expect their own names for the same errors.
    private static readonly Dictionary<string, string> PathErrorCodes = new(StringComparer.Ordinal)
    {
        ["ContainerNotFound"] = "FilesystemNotFound",
        ["ContainerAlreadyExists"] = "FilesystemAlreadyExists",
        ["BlobNotFound"] = "PathNotFound",
        ["BlobAlreadyExists"] = "PathAlreadyExists"
    };

    // ---- Routing ----

    private static bool IsDataLake(StorageRequest request)
    {
        // Every other operation of the Blob service has one of these, or is a plain GET, HEAD, PUT or DELETE.
        if (request.HasQuery("comp") || request.HasQuery("restype"))
            return false;
        return request.HasQuery("resource") || request.HasQuery("action") || request.HasQuery("recursive") ||
               request.Header(PathHeaders.RenameSource) is not null || HttpMethods.IsPatch(request.Method) ||
               (HttpMethods.IsPost(request.Method) && request.Header("x-ms-lease-action") is not null) ||
               // Deleting a file looks the same in both. Only clients of Data Lake ask for JSON.
               (HttpMethods.IsDelete(request.Method) && request.Header("Accept")?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true);
    }

    private OperationRoute ResolvePath(StorageRequest request)
    {
        foreach (var name in (string[])["snapshot", "versionid", "beginfrom"])
        {
            if (request.HasQuery(name))
                throw StorageException.InvalidQuery(name, request.Query(name));
        }

        var (method, resource) = (request.Method, request.Query("resource"));
        if (request.Resource is null)
            return (method, resource) is ("GET", "account") ? Route(BlobOperations.ListContainers, ListFilesystems) : throw Unsupported();
        if (resource is "filesystem")
            return request.Item is null ? ResolveFilesystem(method) : throw Unsupported();
        return (method, resource, request.Query("action")) switch
        {
            ("PUT", null, null) when request.Header(PathHeaders.RenameSource) is not null =>
                Route(BlobOperations.CreatePath, RenamePath, [PathHeaders.Properties, .. SourceHeaders]),
            ("PUT", "directory", null) => Route(WithAccessLetters(request, BlobOperations.CreatePath), CreatePath,
                [PathHeaders.Properties, PathHeaders.Umask, .. AccessHeaders, .. PathHeaders.Content]),
            ("PUT", "file", null) => Route(WithAccessLetters(request, BlobOperations.CreatePath), CreatePath,
                [PathHeaders.Properties, PathHeaders.Umask, .. AccessHeaders, .. PathHeaders.Content, .. ExpiryHeaders]),
            ("PATCH", null, "append") => Route(BlobOperations.AppendBlock, AppendToPath, [BodyChecksums.Crc64Header]),
            ("PATCH", null, "flush") => Route(BlobOperations.AppendBlock, FlushPath, PathHeaders.Content),
            ("PATCH", null, "setProperties") => Route(BlobOperations.WriteBlob, SetPathProperties, [PathHeaders.Properties, .. PathHeaders.Content]),
            ("PATCH", null, "setAccessControl") => Route(WithAccessLetters(request, BlobOperations.SetPathAccess), SetPathAccess, AccessHeaders),
            ("PATCH", null, "setAccessControlRecursive") =>
                Route(WithAccessLetters(request, BlobOperations.SetPathAccess), SetAccessRecursive, [PathHeaders.Acl]),
            ("HEAD", null, "getAccessControl") => Route(BlobOperations.GetPathAccess, GetPathAccess),
            ("HEAD", null, "getStatus") => Route(BlobOperations.GetPathAccess, GetPathStatus),
            ("POST", null, null) when request.Item is not null =>
                Route(IsBreak(request) ? BlobOperations.BreakBlobLease : BlobOperations.WriteBlob, LeaseBlob, LeaseProtocol.Headers),
            ("DELETE", null, null) => Route(BlobOperations.DeleteBlob, DeletePath),
            _ => throw Unsupported()
        };
    }

    private OperationRoute ResolveFilesystem(string method) => method switch
    {
        "PUT" => Route(BlobOperations.CreateContainer, CreateFilesystem, PathHeaders.Properties),
        "PATCH" => Route(BlobOperations.SetContainerMetadata, SetContainerMetadata, PathHeaders.Properties),
        "HEAD" => Route(BlobOperations.GetContainer, GetFilesystem),
        "DELETE" => Route(BlobOperations.DeleteContainer, DeleteContainer),
        "GET" => Route(BlobOperations.ListPaths, ListPaths),
        _ => throw Unsupported()
    };

    private static OperationRoute Route(Operation operation, Func<StorageRequest, Grant, Task> handler, params string[] headers) =>
        new(operation, handler) { Accepts = [LeaseIdHeader, .. headers], AcceptsNothingElse = true };

    /// <summary>Owners and permissions have letters of their own in a SAS.</summary>
    private static Operation WithAccessLetters(StorageRequest request, Operation operation)
    {
        var owner = request.Header(PathHeaders.Owner) is not null || request.Header(PathHeaders.Group) is not null;
        var permissions = request.Header(PathHeaders.Permissions) is not null || request.Header(PathHeaders.Acl) is not null;
        return operation with { AlsoNeeds = (owner ? "o" : "") + (permissions ? "p" : "") };
    }

    private static OperationRoute WithPathErrors(OperationRoute route) => route with
    {
        Handler = async (request, grant) =>
        {
            try
            {
                await route.Handler(request, grant);
            }
            catch (StorageException ex) when (PathErrorCodes.ContainsKey(ex.Code))
            {
                var renamed = new StorageException(ex.Status, PathErrorCodes[ex.Code], ex.Message);
                foreach (var (name, value) in ex.Headers)
                    renamed.Headers[name] = value;
                throw renamed;
            }
        }
    };

    private static async Task WriteJsonAsync(HttpContext http, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, WithoutNulls);
        http.Response.ContentType = "application/json;charset=utf-8";
        http.Response.ContentLength = bytes.Length;
        await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
    }

    // ---- Shared by the handlers ----

    /// <summary>The path without the slash that some clients put behind a directory. Empty for the root.</summary>
    private static string CleanPath(string? path)
    {
        var clean = path?.TrimEnd('/') ?? "";
        return clean.Length <= 1024 && !clean.StartsWith('/') && !clean.Contains("//", StringComparison.Ordinal)
            ? clean
            : throw new StorageException(400, "InvalidResourceName", "The specified path has an empty name in it, or more than 1024 characters.");
    }

    private static string RequiredPath(StorageRequest request) => CleanPath(request.Item) is { Length: > 0 } path
        ? path
        : throw new StorageException(409, "OperationNotAllowedOnRootDirectory", "This operation is not possible on the root directory.");

    /// <summary>A directory that is not stored. Its id is 0.</summary>
    private static BlobRow ImpliedDirectory(ContainerRow container, string path) => new(0, container.Id, path, Schema.BaseBlob, BlobTypes.Block, 0,
        container.ETag, container.LastModified, container.LastModified, new BlobHeaders(null, null, null, null, null, null), WithDirectoryMark([]), [],
        new BlobState { Directory = true, Access = path.Length == 0 ? container.RootAccess : null }, null);

    private static BlobRow? FindPath(Db db, ContainerRow container, string path)
    {
        if (path.Length > 0 && db.FindBlob(container.Id, path) is { } row)
            return row;
        return path.Length == 0 || db.IsPrefix(container.Id, path) ? ImpliedDirectory(container, path) : null;
    }

    private static BlobRow GetPath(Db db, ContainerRow container, string path) => FindPath(db, container, path) ?? throw BlobRepository.BlobNotFound();

    private static Dictionary<string, string> WithDirectoryMark(Dictionary<string, string> metadata) =>
        new(metadata, StringComparer.OrdinalIgnoreCase) { [BlobRow.DirectoryMark] = "true" };

    /// <summary>Metadata in the form of either protocol. Data Lake sends all of it in one header, as name=base64 pairs.</summary>
    private static Dictionary<string, string> MetadataOf(StorageRequest request)
    {
        if (request.SentHeader(PathHeaders.Properties) is not { } text)
            return request.Metadata();
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var bytes = new byte[pair.Length];
            // The value comes back in a header, which can only carry visible characters.
            if (equals < 0 || !Convert.TryFromBase64String(pair[(equals + 1)..], bytes, out var length) ||
                bytes.AsSpan(0, length).ContainsAnyExceptInRange((byte)' ', (byte)'~'))
                throw StorageException.InvalidHeader(PathHeaders.Properties, text);
            metadata[StorageRequest.CheckMetadataName(pair[..equals])] = Encoding.ASCII.GetString(bytes, 0, length);
        }

        return metadata;
    }

    private static void WriteProperties(IHeaderDictionary headers, Dictionary<string, string> metadata)
    {
        if (metadata.Count > 0)
            headers[PathHeaders.Properties] = string.Join(',', metadata.Select(pair => $"{pair.Key}={Convert.ToBase64String(Encoding.UTF8.GetBytes(pair.Value))}"));
    }

    /// <summary>Content headers of the request over those that are stored. What was not sent stays.</summary>
    private static BlobHeaders ContentHeaders(StorageRequest request, BlobHeaders stored) => new(
        request.SentHeader("x-ms-content-type") ?? stored.ContentType, request.SentHeader("x-ms-content-encoding") ?? stored.ContentEncoding,
        request.SentHeader("x-ms-content-language") ?? stored.ContentLanguage, request.SentHeader("x-ms-content-disposition") ?? stored.ContentDisposition,
        request.SentHeader("x-ms-cache-control") ?? stored.CacheControl, BodyChecksums.Md5(request, "x-ms-content-md5") ?? stored.ContentMd5);

    private static StorageException PathConflict() => new(409, "PathConflict",
        "The specified path, or an element of the path, exists and its resource type is invalid for this operation.");

    private static StorageException DirectoryNotEmpty() => new(409, "DirectoryNotEmpty",
        "The directory is not empty. The recursive parameter has to be true to delete it.");

    private static StorageException PathAlreadyExists() => new(409, "PathAlreadyExists", "The specified path already exists.");

    // ---- Filesystems ----

    private async Task ListFilesystems(StorageRequest request, Grant grant)
    {
        var limit = MaxResults(request);
        var rows = await storage.Database.ReadAsync(db =>
            db.ContainersAfter(request.Store, request.Query("prefix") ?? "", request.Query("continuation") ?? "", false, request.Now, limit + 1, grant.Sees(request)));
        if (rows.Count > limit)
            request.Http.Response.Headers[PathHeaders.Continuation] = rows[limit - 1].Name;
        await WriteJsonAsync(request.Http, new
        {
            filesystems = rows.Take(limit).Select(row => new { name = row.Name, etag = row.ETag, lastModified = XmlBody.Rfc1123(row.LastModified) })
        });
    }

    private async Task CreateFilesystem(StorageRequest request, Grant grant)
    {
        await CreateContainer(request, grant);
        request.Http.Response.Headers["x-ms-namespace-enabled"] = "true";
    }

    private async Task GetFilesystem(StorageRequest request, Grant grant)
    {
        var row = await ReadContainerAsync(request);
        WriteProperties(request.Http.Response.Headers, row.Metadata);
        request.Http.Response.Headers["x-ms-namespace-enabled"] = "true";
    }

    // ---- Creating ----

    private static readonly NewChunk NoContent = new(null, 0, [], null);

    // Not empty, because a chunk without content is not stored.
    private static readonly byte[] FolderMarkText = [.. "This object shows a folder of FileBlobEmulator. Delete the folder there, not here.\n"u8];

    private async Task CreatePath(StorageRequest request, Grant grant)
    {
        RequireEmptyBody(request);
        var path = RequiredPath(request);
        var directory = request.Query("resource") is "directory";
        var headers = ContentHeaders(request, new BlobHeaders(null, null, null, null, null, null));
        var metadata = directory ? WithDirectoryMark(MetadataOf(request)) : MetadataOf(request);
        var expires = Array.Exists(ExpiryHeaders, name => request.Header(name) is not null) ? ExpiryOf(request, request.Now) : null;
        var retention = await RetentionAsync(request);
        var mark = directory ? await StoreFolderMarkAsync(request, path) : NoContent;
        WriteCreated(request, await CommitAsync(mark, db =>
        {
            var container = db.GetContainer(request.Key);
            var parent = CreateParents(db, request, grant, retention, container, path);
            var state = new BlobState { Directory = directory, Access = PathAccess.ForNew(request, grant, parent, directory) };
            db.FindLiving(container.Id, path, request.Now);
            var existing = FindPath(db, container, path);
            if (existing is not null && Conditions.FromRequest(request).RequiresAbsence)
                throw PathAlreadyExists();
            if (existing is not null && existing.IsDirectory != directory)
                throw PathConflict();
            if (existing is { IsDirectory: true, Id: not 0 })
                return ReplaceDirectory(db, request, grant, retention, container, existing, state, headers, metadata);
            var row = SaveNew(db, OpenForCreate(db, request, grant, retention, container, path), request,
                // Of length 0, so that nothing takes the text of the mark for content.
                new NewBlob(BlobTypes.Block, 0, headers, metadata, [], state), mark.Address is null ? [] : [new Extent(0, 0, mark.Address, 0, null)]);
            return expires is null ? row : db.SaveBlob(row with { Expires = expires });
        }));
    }

    /// <summary>
    /// Makes a new directory visible to people who look into the bucket. The directory refers to it like a blob to its
    /// content, so it is kept, backed up and deleted together with it. Nothing ever reads it.
    /// </summary>
    private async Task<NewChunk> StoreFolderMarkAsync(StorageRequest request, string path)
    {
        // Clients often create a directory only to be sure that it is there. One that is created meanwhile leaves the mark
        // without a reference, and the commit releases it.
        if (!storage.Chunks.ShowsNames || await storage.Database.ReadAsync(db => FindPath(db, db.GetContainer(request.Key), path) is { Id: not 0 }))
            return NoContent;
        using var text = new MemoryStream(FolderMarkText, writable: false);
        return await storage.Chunks.WriteAsync(
            new ContentOwner(false, request.Key, path, IsWhole: false, IsFolder: true), text, FolderMarkText.Length, withCrc64: false, request.Http.RequestAborted);
    }

    /// <summary>Creating a directory that exists replaces its properties. What is in it stays.</summary>
    private BlobRow ReplaceDirectory(WriteDb db, StorageRequest request, Grant grant, BlobRetention retention, ContainerRow container,
        BlobRow existing, BlobState state, BlobHeaders headers, Dictionary<string, string> metadata)
    {
        if (grant.CreateOnly)
            throw RequestAuthenticator.PermissionMismatch();
        var open = OpenForWrite(db, request, container, existing.Name).Blob;
        var changed = Touch(open, request) with { Headers = headers, State = open.State with { Directory = true, Access = state.Access } };
        return SaveMetadata(db, retention, open, changed, metadata);
    }

    /// <summary>Stores the directories on the way to a path that are missing. Returns the access of the last one.</summary>
    private PathAccess CreateParents(WriteDb db, StorageRequest request, Grant grant, BlobRetention retention, ContainerRow container, string path)
    {
        var parent = container.RootAccess ?? PathAccess.OfDirectory;
        for (var slash = path.IndexOf('/', StringComparison.Ordinal); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            var directory = db.FindLiving(container.Id, path[..slash], request.Now) ??
                            AddDirectory(db, request, retention, container, path[..slash], PathAccess.Inherited(grant, parent, true));
            parent = directory.IsDirectory ? directory.Access : throw PathConflict();
        }

        return parent;
    }

    private BlobRow AddDirectory(WriteDb db, StorageRequest request, BlobRetention retention, ContainerRow container, string path, PathAccess access)
    {
        retention.ReplaceDeleted(db, container.Id, path);
        var row = Touch(ImpliedDirectory(container, path), request);
        return db.SaveBlob(row with { Created = request.Now, State = row.State with { Access = access, VersionId = retention.NewVersionId() } });
    }

    // ---- Reading ----

    /// <summary>Only what the system knows about a path. A token that may just pass through a directory is enough for it.</summary>
    private async Task GetPathStatus(StorageRequest request, Grant grant)
    {
        var row = await ReadPathAsync(request);
        // Metadata alone can make a path a directory, so that has to be kept apart from it.
        row = row with { Metadata = [], State = row.State with { Directory = row.IsDirectory } };
        WriteBlobHeaders(request, row);
        WriteAccessHeaders(request.Http.Response.Headers, row.Access);
        request.Http.Response.ContentLength = row.Length;
    }

    private Task<BlobRow> ReadPathAsync(StorageRequest request) => storage.Database.ReadAsync(db =>
    {
        var row = GetPath(db, db.GetContainer(request.Key), CleanPath(request.Item));
        Lease.CheckRead(row.Lease, request.Header(LeaseIdHeader), "Blob", request.Now);
        Conditions.FromRequest(request).CheckRead(row.ETag, row.LastModified, _ => false);
        return row;
    });
}
