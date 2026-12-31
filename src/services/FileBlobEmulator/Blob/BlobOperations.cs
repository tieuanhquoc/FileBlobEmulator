using FileBlobEmulator.Auth;

namespace FileBlobEmulator.Blob;

/// <summary>Permissions per Blob operation, after the SAS permission tables of the public protocol and Azurite.</summary>
internal static class BlobOperations
{
    private const string AnyAccount = "rwdlacuptfxiy";

    public static readonly Operation GetAccountInfo = new("GetAccountInfo", "r", "sco", AnyAccount) { HandlerChecksRights = true };
    public static readonly Operation ListContainers = new("ListContainers", "", "s", "l") { HandlerChecksRights = true };
    public static readonly Operation Batch = new("Batch", "", "sco", "", ContainerSasOnly: true) { AnyPermission = true, HandlerChecksRights = true };
    public static readonly Operation FindByTags = new("FindBlobsByTags", "", "so", "f") { HandlerChecksRights = true };

    public static readonly Operation CreateContainer = new("CreateContainer", "", "c", "cw", IsWrite: true) { AlreadyExistsCode = "ContainerAlreadyExists" };
    public static readonly Operation GetContainer = new("GetContainerProperties", "", "c", "r", PublicAccess.Container);
    public static readonly Operation DeleteContainer = new("DeleteContainer", "", "c", "d", IsWrite: true);
    public static readonly Operation RestoreContainer = new("RestoreContainer", "", "c", "w", IsWrite: true);
    public static readonly Operation SetContainerMetadata = new("SetContainerMetadata", "", "c", "w", IsWrite: true);
    public static readonly Operation GetContainerAcl = new("GetContainerAcl", "", "c", "");
    public static readonly Operation SetContainerAcl = new("SetContainerAcl", "", "c", "", IsWrite: true);
    public static readonly Operation LeaseContainer = new("LeaseContainer", "", "c", "w", IsWrite: true);
    public static readonly Operation BreakContainerLease = new("BreakContainerLease", "", "c", "wd", IsWrite: true);
    public static readonly Operation ListBlobs = new("ListBlobs", "l", "c", "l", PublicAccess.Container, ContainerSasOnly: true);
    public static readonly Operation ListBlobsWithTags = ListBlobs with { Name = "ListBlobsWithTags", AlsoNeeds = "t" };
    public static readonly Operation FindInContainer = new("FindBlobsInContainer", "f", "c", "f", ContainerSasOnly: true);

    public static readonly Operation GetBlob = new("GetBlob", "r", "o", "r", PublicAccess.Blob);
    public static readonly Operation CopySnapshot = GetBlob with { Name = "CopySnapshot", BlobSasCoversSnapshots = true };
    public static readonly Operation GetBlockList = new("GetBlockList", "r", "o", "r", PublicAccess.Blob);
    public static readonly Operation GetPageRanges = new("GetPageRanges", "r", "o", "r", PublicAccess.Blob);
    public static readonly Operation GetTags = new("GetBlobTags", "t", "o", "t");
    public static readonly Operation SetTags = new("SetBlobTags", "t", "o", "t", IsWrite: true);
    public static readonly Operation CreateBlob = new("PutBlob", "wc", "o", "wc", IsWrite: true) { CreatesBlob = true };
    public static readonly Operation CopyBlob = new("CopyBlob", "wc", "o", "wc", IsWrite: true) { CreatesBlob = true };
    public static readonly Operation CreateSnapshot = new("SnapshotBlob", "wc", "o", "wc", IsWrite: true);
    public static readonly Operation AppendBlock = new("AppendBlock", "aw", "o", "aw", IsWrite: true);
    public static readonly Operation WriteBlob = new("WriteBlob", "w", "o", "w", IsWrite: true);
    public static readonly Operation BreakBlobLease = new("BreakBlobLease", "wd", "o", "wd", IsWrite: true);
    public static readonly Operation DeleteBlob = new("DeleteBlob", "d", "o", "d", IsWrite: true);
    public static readonly Operation DeleteVersion = new("DeleteBlobVersion", "x", "o", "x", IsWrite: true);
    public static readonly Operation ProtectBlob = new("ProtectBlob", "i", "o", "i", IsWrite: true) { Role = Role.Manager };

    // Data Lake. An account SAS has no letters for moving, owners and permissions.
    public static readonly Operation ListPaths = new("ListPaths", "l", "c", "l", ContainerSasOnly: true) { ListsDirectory = true };
    public static readonly Operation CreatePath = new("CreatePath", "wc", "o", "wc", IsWrite: true) { CreatesBlob = true };
    public static readonly Operation MovePath = new("MovePath", "m", "o", "d", IsWrite: true);
    public static readonly Operation GetPathAccess = new("GetPathAccess", "er", "o", "r");
    public static readonly Operation SetPathAccess = new("SetPathAccess", "op", "o", "", IsWrite: true);
}
