using System.Net;
using System.Reflection;
using System.Text;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Auth;

/// <summary>
/// Which role every operation needs. The list is written by hand, so an operation that is added or changed fails here until
/// somebody has decided who may use it.
/// </summary>
public sealed class RoleTests
{
    private const string Main = TestAccount.Name;
    private const string OtherStore = "secondstore";

    // One name for all services, because names of tables have no dash.
    private const string Covered = "teamone";
    private const string NotCovered = "otherone";

    private static readonly Dictionary<string, Role> Expected = new(StringComparer.Ordinal)
    {
        // The service as a whole
        ["GetServiceProperties"] = Role.Reader, ["GetServiceStats"] = Role.Reader, ["SetServiceProperties"] = Role.Manager,
        // Containers
        ["CreateContainer"] = Role.Manager, ["GetContainerProperties"] = Role.Reader, ["DeleteContainer"] = Role.Manager,
        ["RestoreContainer"] = Role.Manager, ["SetContainerMetadata"] = Role.Manager, ["GetContainerAcl"] = Role.Manager,
        ["SetContainerAcl"] = Role.Manager, ["LeaseContainer"] = Role.Manager, ["BreakContainerLease"] = Role.Manager,
        ["ListBlobs"] = Role.Reader, ["ListBlobsWithTags"] = Role.Reader, ["FindBlobsInContainer"] = Role.Reader,
        // Blobs
        ["GetBlob"] = Role.Reader, ["CopySnapshot"] = Role.Reader, ["GetBlockList"] = Role.Reader, ["GetPageRanges"] = Role.Reader,
        ["GetBlobTags"] = Role.Reader, ["SetBlobTags"] = Role.Writer, ["PutBlob"] = Role.Writer, ["CopyBlob"] = Role.Writer,
        ["SnapshotBlob"] = Role.Writer, ["AppendBlock"] = Role.Writer, ["WriteBlob"] = Role.Writer, ["BreakBlobLease"] = Role.Writer,
        ["DeleteBlob"] = Role.Writer, ["DeleteBlobVersion"] = Role.Writer, ["ProtectBlob"] = Role.Manager,
        // Data Lake
        ["ListPaths"] = Role.Reader, ["CreatePath"] = Role.Writer, ["MovePath"] = Role.Writer, ["GetPathAccess"] = Role.Reader,
        ["SetPathAccess"] = Role.Manager,
        // Queues
        ["CreateQueue"] = Role.Manager, ["DeleteQueue"] = Role.Manager, ["GetQueueMetadata"] = Role.Reader, ["SetQueueMetadata"] = Role.Manager,
        ["GetQueueAcl"] = Role.Manager, ["SetQueueAcl"] = Role.Manager, ["PutMessage"] = Role.Writer, ["GetMessages"] = Role.Writer,
        ["PeekMessages"] = Role.Reader, ["ClearMessages"] = Role.Writer, ["UpdateMessage"] = Role.Writer, ["DeleteMessage"] = Role.Writer,
        // Tables
        ["GetTable"] = Role.Reader, ["DeleteTable"] = Role.Manager, ["GetTableAcl"] = Role.Manager, ["SetTableAcl"] = Role.Manager,
        ["QueryEntities"] = Role.Reader, ["InsertEntity"] = Role.Writer, ["UpdateEntity"] = Role.Writer, ["InsertOrUpdateEntity"] = Role.Writer,
        ["DeleteEntity"] = Role.Writer,
        // File shares
        ["CreateShare"] = Role.Manager, ["GetShareProperties"] = Role.Reader, ["SetShareProperties"] = Role.Manager, ["DeleteShare"] = Role.Manager,
        ["SnapshotShare"] = Role.Manager, ["GetShareAcl"] = Role.Manager, ["SetShareAcl"] = Role.Manager, ["BreakShareLease"] = Role.Manager,
        ["GetFilePermission"] = Role.Reader, ["CreateFilePermission"] = Role.Writer, ["ListDirectoriesAndFiles"] = Role.Reader,
        ["GetDirectoryProperties"] = Role.Reader, ["CreateDirectory"] = Role.Writer, ["WriteDirectory"] = Role.Writer, ["DeleteDirectory"] = Role.Writer,
        ["GetFile"] = Role.Reader, ["CreateFile"] = Role.Writer, ["WriteFile"] = Role.Writer, ["BreakFileLease"] = Role.Writer,
        ["DeleteFile"] = Role.Writer, ["ListHandles"] = Role.Reader, ["ForceCloseHandles"] = Role.Writer, ["RenameSource"] = Role.Writer,
        ["RenameSourceDirectory"] = Role.Writer
    };

    /// <summary>These look at the rights in their handler, see LimitedAccessTests. The information about an account is the same for everybody.</summary>
    private static readonly string[] CheckedByHandler =
        ["Batch", "CreateTable", "FindBlobsByTags", "GetAccountInfo", "ListContainers", "ListQueues", "ListShares", "QueryTables"];

    /// <summary>Only for a second address inside a request, see LimitedAccessTests.</summary>
    private static readonly string[] SourcesOnly = ["CopySnapshot", "MovePath", "RenameSource", "RenameSourceDirectory"];

    /// <summary>What to send for each operation. {0} is the container, queue, table or share.</summary>
    private static readonly (string Operation, string Method, string Path, string[] Headers)[] Requests =
    [
        ("GetServiceProperties", "GET", "blob//?restype=service&comp=properties", []),
        ("GetServiceProperties", "GET", "queue//?restype=service&comp=properties", []),
        ("GetServiceStats", "GET", "table//?restype=service&comp=stats", []),
        ("SetServiceProperties", "PUT", "blob//?restype=service&comp=properties", []),
        ("SetServiceProperties", "PUT", "file//?restype=service&comp=properties", []),
        ("GetContainerProperties", "GET", "blob/{0}?restype=container", []),
        ("SetContainerMetadata", "PUT", "blob/{0}?restype=container&comp=metadata", []),
        ("GetContainerAcl", "GET", "blob/{0}?restype=container&comp=acl", []),
        ("SetContainerAcl", "PUT", "blob/{0}?restype=container&comp=acl", ["x-ms-blob-public-access: blob"]),
        ("LeaseContainer", "PUT", "blob/{0}?restype=container&comp=lease", ["x-ms-lease-action: acquire", "x-ms-lease-duration: 15"]),
        ("BreakContainerLease", "PUT", "blob/{0}?restype=container&comp=lease", ["x-ms-lease-action: break"]),
        ("RestoreContainer", "PUT", "blob/{0}?restype=container&comp=undelete", ["x-ms-deleted-container-name: {0}", "x-ms-deleted-container-version: 1"]),
        ("ListBlobs", "GET", "blob/{0}?restype=container&comp=list", []),
        ("ListBlobsWithTags", "GET", "blob/{0}?restype=container&comp=list&include=tags", []),
        ("FindBlobsInContainer", "GET", "blob/{0}?restype=container&comp=blobs&where=a%3D'b'", []),
        ("GetBlob", "GET", "blob/{0}/item", []),
        ("GetBlob", "HEAD", "blob/{0}/item", []),
        ("GetBlockList", "GET", "blob/{0}/item?comp=blocklist", []),
        ("GetPageRanges", "GET", "blob/{0}/item?comp=pagelist", []),
        ("GetBlobTags", "GET", "blob/{0}/item?comp=tags", []),
        ("SetBlobTags", "PUT", "blob/{0}/item?comp=tags", []),
        ("PutBlob", "PUT", "blob/{0}/item", ["x-ms-blob-type: BlockBlob"]),
        ("CopyBlob", "PUT", "blob/{0}/item", ["x-ms-copy-source: http://localhost/" + Main + "/{0}/missing"]),
        ("SnapshotBlob", "PUT", "blob/{0}/item?comp=snapshot", []),
        ("AppendBlock", "PUT", "blob/{0}/item?comp=appendblock", []),
        ("WriteBlob", "PUT", "blob/{0}/item?comp=metadata", []),
        ("WriteBlob", "PUT", "blob/{0}/item?comp=block&blockid=YQ%3D%3D", []),
        ("WriteBlob", "PUT", "blob/{0}/item?comp=undelete", []),
        ("BreakBlobLease", "PUT", "blob/{0}/item?comp=lease", ["x-ms-lease-action: break"]),
        ("DeleteBlobVersion", "DELETE", "blob/{0}/item?versionid=2026-01-01T00:00:00.0000000Z", []),
        ("ProtectBlob", "PUT", "blob/{0}/item?comp=legalhold", ["x-ms-legal-hold: false"]),
        // A right for the blob does not include what the headers ask for on top.
        ("ProtectBlob", "PUT", "blob/{0}/held", ["x-ms-blob-type: BlockBlob", "x-ms-legal-hold: false"]),
        ("DeleteBlob", "DELETE", "blob/{0}/item", []),
        ("ListPaths", "GET", "blob/{0}?resource=filesystem&recursive=true", []),
        ("CreatePath", "PUT", "blob/{0}/folder?resource=directory", []),
        ("SetPathAccess", "PUT", "blob/{0}/folder2?resource=directory", ["x-ms-permissions: rwxrwxrwx"]),
        ("GetPathAccess", "HEAD", "blob/{0}/folder?action=getAccessControl", []),
        ("SetPathAccess", "PATCH", "blob/{0}/folder?action=setAccessControl", ["x-ms-permissions: rwxrwxrwx"]),
        ("DeleteContainer", "DELETE", "blob/{0}?restype=container", []),
        ("CreateContainer", "PUT", "blob/{0}new?restype=container", []),

        ("GetQueueMetadata", "GET", "queue/{0}?comp=metadata", []),
        ("SetQueueMetadata", "PUT", "queue/{0}?comp=metadata", []),
        ("GetQueueAcl", "GET", "queue/{0}?comp=acl", []),
        ("SetQueueAcl", "PUT", "queue/{0}?comp=acl", []),
        ("PutMessage", "POST", "queue/{0}/messages", []),
        ("GetMessages", "GET", "queue/{0}/messages", []),
        ("PeekMessages", "GET", "queue/{0}/messages?peekonly=true", []),
        ("UpdateMessage", "PUT", "queue/{0}/messages/x?popreceipt=y&visibilitytimeout=0", []),
        ("DeleteMessage", "DELETE", "queue/{0}/messages/x?popreceipt=y", []),
        ("ClearMessages", "DELETE", "queue/{0}/messages", []),
        ("DeleteQueue", "DELETE", "queue/{0}", []),
        ("CreateQueue", "PUT", "queue/{0}new", []),

        ("GetTable", "GET", "table/Tables('{0}')", []),
        ("GetTableAcl", "GET", "table/{0}?comp=acl", []),
        ("SetTableAcl", "PUT", "table/{0}?comp=acl", []),
        ("QueryEntities", "GET", "table/{0}()", []),
        ("QueryEntities", "GET", "table/{0}(PartitionKey='a',RowKey='b')", []),
        ("InsertEntity", "POST", "table/{0}", []),
        ("UpdateEntity", "PUT", "table/{0}(PartitionKey='a',RowKey='b')", ["If-Match: *"]),
        ("InsertOrUpdateEntity", "PUT", "table/{0}(PartitionKey='a',RowKey='b')", []),
        ("DeleteEntity", "DELETE", "table/{0}(PartitionKey='a',RowKey='b')", ["If-Match: *"]),
        ("DeleteTable", "DELETE", "table/Tables('{0}')", []),

        ("GetShareProperties", "GET", "file/{0}?restype=share", []),
        ("GetShareProperties", "GET", "file/{0}?restype=share&comp=stats", []),
        ("SetShareProperties", "PUT", "file/{0}?restype=share&comp=metadata", []),
        ("GetShareAcl", "GET", "file/{0}?restype=share&comp=acl", []),
        ("SetShareAcl", "PUT", "file/{0}?restype=share&comp=acl", []),
        ("SnapshotShare", "PUT", "file/{0}?restype=share&comp=snapshot", []),
        ("BreakShareLease", "PUT", "file/{0}?restype=share&comp=lease", ["x-ms-lease-action: break"]),
        ("GetFilePermission", "GET", "file/{0}?restype=share&comp=filepermission", ["x-ms-file-permission-key: 1*1"]),
        ("CreateFilePermission", "PUT", "file/{0}?restype=share&comp=filepermission", []),
        ("ListDirectoriesAndFiles", "GET", "file/{0}?restype=directory&comp=list", []),
        ("CreateDirectory", "PUT", "file/{0}/folder?restype=directory", []),
        ("GetDirectoryProperties", "GET", "file/{0}/folder?restype=directory", []),
        ("WriteDirectory", "PUT", "file/{0}/folder?restype=directory&comp=metadata", []),
        ("DeleteDirectory", "DELETE", "file/{0}/folder?restype=directory", []),
        ("CreateFile", "PUT", "file/{0}/item", ["x-ms-type: file", "x-ms-content-length: 0"]),
        ("GetFile", "GET", "file/{0}/item", []),
        ("WriteFile", "PUT", "file/{0}/item?comp=metadata", []),
        ("BreakFileLease", "PUT", "file/{0}/item?comp=lease", ["x-ms-lease-action: break"]),
        ("ListHandles", "GET", "file/{0}/item?comp=listhandles", []),
        ("ForceCloseHandles", "PUT", "file/{0}/item?comp=forceclosehandles", ["x-ms-handle-id: *"]),
        ("DeleteFile", "DELETE", "file/{0}/item", []),
        ("DeleteShare", "DELETE", "file/{0}?restype=share", []),
        ("CreateShare", "PUT", "file/{0}new?restype=share", [])
    ];

    /// <summary>Every operation of the server, also those that are private to a class.</summary>
    private static IEnumerable<Operation> Operations => typeof(Operation).Assembly.GetTypes()
        .SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        .Where(member => member.FieldType == typeof(Operation)).Select(member => (Operation)member.GetValue(null)!);

    [Fact]
    public void Every_operation_has_the_role_that_was_decided_for_it()
    {
        // A key for others is given out only for an Entra ID token.
        var operations = Operations.Where(operation => !operation.BearerOnly).ToList();
        Assert.Equal(CheckedByHandler, operations.Where(operation => operation.HandlerChecksRights).Select(operation => operation.Name).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(Expected.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {pair.Value}"),
            operations.Where(operation => !operation.HandlerChecksRights).Select(operation => $"{operation.Name} {operation.Role}").Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(Expected.Keys.Except(SourcesOnly).Order(StringComparer.Ordinal), Requests.Select(request => request.Operation).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Sends every request as somebody with each role, for a name that the role covers, one that it does not cover, and the
    /// same name in another store.
    /// </summary>
    [Fact]
    public async Task Every_request_needs_the_role_and_only_where_it_counts()
    {
        await using var server = await EmulatorProcess.StartAsync();
        using var admin = await Browser.SignedInAsync(server);
        await admin.DoAsync(HttpMethod.Post, "stores", new { name = OtherStore });
        foreach (var store in new[] { Main, OtherStore })
        {
            foreach (var name in new[] { Covered, NotCovered })
                await CreateAllAsync(admin, store, name);
        }

        var people = new List<(Role Role, string Pattern, Browser Browser)>();
        foreach (var role in new[] { Role.None, Role.Reader, Role.Writer, Role.Manager })
        {
            // The service as a whole has no name, so only a role for everything covers it.
            foreach (var pattern in new[] { "team*", "*" })
            {
                var user = $"{role.ToString().ToLowerInvariant()}{(pattern is "*" ? "all" : "team")}";
                await admin.AddUserAsync(server, user);
                if (role > Role.None)
                    await admin.AllowAsync(user, role.ToString(), pattern);
                people.Add((role, pattern, await Browser.SignedInAsync(server, user, People.Password)));
            }
        }

        var mistakes = new List<string>();
        foreach (var request in Requests)
        {
            // What is allowed comes last, because it may delete what the others ask for.
            foreach (var (role, pattern, browser) in people)
            {
                foreach (var (store, name) in new[] { (OtherStore, Covered), (Main, NotCovered), (Main, Covered) })
                {
                    var isCovered = store is Main && (pattern is "*" || (name is Covered && request.Path.Contains("{0}", StringComparison.Ordinal)));
                    var isAllowed = isCovered && role >= Expected[request.Operation];
                    var (status, code) = await SendAsync(browser, request, store, name);
                    // Everything after the check is about other things, such as a blob that does not exist.
                    var wasRefused = status == HttpStatusCode.Forbidden && code is "AuthorizationPermissionMismatch";
                    if (wasRefused == isAllowed)
                        mistakes.Add($"{request.Operation} {request.Method} {request.Path} as {role} of {pattern} on {store}/{name}: {(int)status} {code}");
                }
            }
        }

        foreach (var (_, _, browser) in people)
            browser.Dispose();
        Assert.Empty(mistakes);
    }

    private static async Task CreateAllAsync(Browser admin, string store, string name)
    {
        foreach (var path in new[] { $"blob/{store}/{name}?restype=container", $"queue/{store}/{name}", $"file/{store}/{name}?restype=share" })
            Assert.Equal(HttpStatusCode.Created, await admin.StatusAsync(HttpMethod.Put, "/api/" + path));
        using var body = new StringContent($"{{\"TableName\":\"{name}\"}}", Encoding.UTF8, "application/json");
        using var table = await admin.SendAsync(HttpMethod.Post, $"/api/table/{store}/Tables", body);
        Assert.Equal(HttpStatusCode.Created, table.StatusCode);
    }

    private static async Task<(HttpStatusCode Status, string? Code)> SendAsync(
        Browser browser, (string Operation, string Method, string Path, string[] Headers) request, string store, string name)
    {
        var (service, rest) = (request.Path.Split('/')[0], request.Path[(request.Path.IndexOf('/', StringComparison.Ordinal) + 1)..]);
        using var body = request.Method is "PUT" or "POST" or "PATCH" ? new ByteArrayContent([]) : null;
        using var response = await browser.SendAsync(new HttpMethod(request.Method), $"/api/{service}/{store}/{rest.TrimStart('/').Replace("{0}", name, StringComparison.Ordinal)}", body,
            [("Sec-Fetch-Site", "same-origin"), ("x-ms-version", "2025-11-05"), .. request.Headers.Select(header => header.Split(": ")).Select(header => (header[0], header[1].Replace("{0}", name, StringComparison.Ordinal)))]);
        return (response.StatusCode, response.Headers.TryGetValues("x-ms-error-code", out var codes) ? codes.First() : null);
    }
}
