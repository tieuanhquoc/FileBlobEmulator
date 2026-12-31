using FileBlobEmulator.Http;

namespace FileBlobEmulator.Auth;

public enum PublicAccess
{
    None,

    /// <summary>Anonymous when the container allows public access to blobs or to the whole container.</summary>
    Blob,

    /// <summary>Anonymous only when the container allows public access to the whole container.</summary>
    Container
}

/// <summary>
/// What a request needs in order to be allowed. A permission set grants access when the token holds any of its
/// letters. An empty set means that kind of token can never do it.
/// </summary>
/// <param name="Name">Used in logs.</param>
/// <param name="ServiceSas">Letters accepted from a container, blob, queue or table SAS.</param>
/// <param name="ResourceTypes">Account SAS resource types: s service, c container, o object.</param>
/// <param name="AccountSas">Letters accepted from an account SAS.</param>
/// <param name="Public">Anonymous access level.</param>
/// <param name="IsWrite">Rejected on the read-only secondary endpoint.</param>
/// <param name="ContainerSasOnly">A SAS for a single blob does not cover it.</param>
public sealed record Operation(
    string Name,
    string ServiceSas,
    string ResourceTypes,
    string AccountSas,
    PublicAccess Public = PublicAccess.None,
    bool IsWrite = false,
    bool ContainerSasOnly = false)
{
    /// <summary>Overwriting an existing blob needs write permission. Create alone is only enough for a new one.</summary>
    public bool CreatesBlob { get; init; }

    /// <summary>The token needs every listed letter instead of any one of them.</summary>
    public bool NeedsAllPermissions { get; init; }

    /// <summary>Letters a SAS needs on top of the others, for something extra that the request asks for.</summary>
    public string AlsoNeeds { get; init; } = "";

    /// <summary>The query names a directory to list, so a SAS for a directory can cover it.</summary>
    public bool ListsDirectory { get; init; }

    /// <summary>A SAS for a blob also opens its snapshots. The protocol wants that for the source of an incremental copy.</summary>
    public bool BlobSasCoversSnapshots { get; init; }

    /// <summary>Only a bearer token may ask for a user delegation key.</summary>
    public bool BearerOnly { get; init; }

    /// <summary>Batch parts carry their own authorization, so any valid token may open the envelope.</summary>
    public bool AnyPermission { get; init; }

    /// <summary>
    /// Allowed for everyone who can reach something in the service, because the handler looks at the rights itself. A list
    /// has only what the caller can reach, and the parts of a batch are checked one by one.
    /// </summary>
    public bool HandlerChecksRights { get; init; }

    /// <summary>The container, queue, table or share that is meant, when the path does not start with its name.</summary>
    public string? Target { get; init; }

    /// <summary>
    /// Error code for a client that may not create something which is there already. Many clients create what they need at
    /// every start and go on after this answer.
    /// </summary>
    public string? AlreadyExistsCode { get; init; }

    // Legal hold, owner and permissions.
    private const string ManagerLetters = "iop";

    private readonly Role? _role;

    /// <summary>
    /// The role that a user needs. It follows from the rest, so that a new operation cannot be without one: what an account
    /// SAS never allows and changes of a container or of the service itself are for managers.
    /// </summary>
    public Role Role
    {
        get => _role ?? this switch
        {
            { AnyPermission: true } => Role.Reader,
            { AccountSas: "" } => Role.Manager,
            _ when AlsoNeeds.Any(letter => ManagerLetters.Contains(letter, StringComparison.Ordinal)) => Role.Manager,
            { IsWrite: true, ResourceTypes: "s" or "c", ContainerSasOnly: false } => Role.Manager,
            { IsWrite: true } => Role.Writer,
            _ => Role.Reader
        };
        init => _role = value;
    }
}
