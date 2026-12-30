using FileBlobEmulator.Auth;

namespace FileBlobEmulator.Share;

/// <summary>
/// Permissions per operation of the File service. A SAS for a share covers everything in it, a SAS for a file only that
/// file, so directories always need the first kind.
/// </summary>
internal static class ShareOperations
{
    public static readonly Operation ListShares = new("ListShares", "", "s", "l") { HandlerChecksRights = true };

    public static readonly Operation CreateShare = new("CreateShare", "", "c", "cw", IsWrite: true) { AlreadyExistsCode = "ShareAlreadyExists" };
    public static readonly Operation GetShare = new("GetShareProperties", "", "c", "r");
    public static readonly Operation SetShare = new("SetShareProperties", "", "c", "w", IsWrite: true);
    public static readonly Operation DeleteShare = new("DeleteShare", "", "c", "d", IsWrite: true);
    public static readonly Operation SnapshotShare = new("SnapshotShare", "", "c", "cw", IsWrite: true);
    public static readonly Operation GetShareAcl = new("GetShareAcl", "", "c", "");
    public static readonly Operation SetShareAcl = new("SetShareAcl", "", "c", "", IsWrite: true);
    public static readonly Operation BreakShareLease = new("BreakShareLease", "", "c", "wd", IsWrite: true);
    public static readonly Operation GetPermission = new("GetFilePermission", "r", "c", "r", ContainerSasOnly: true);
    public static readonly Operation CreatePermission = new("CreateFilePermission", "w", "c", "w", IsWrite: true, ContainerSasOnly: true);

    public static readonly Operation ListItems = new("ListDirectoriesAndFiles", "l", "c", "l", ContainerSasOnly: true);
    public static readonly Operation GetDirectory = new("GetDirectoryProperties", "r", "o", "r", ContainerSasOnly: true);
    public static readonly Operation CreateDirectory = new("CreateDirectory", "cw", "o", "cw", IsWrite: true, ContainerSasOnly: true);
    public static readonly Operation WriteDirectory = new("WriteDirectory", "w", "o", "w", IsWrite: true, ContainerSasOnly: true);
    public static readonly Operation DeleteDirectory = new("DeleteDirectory", "d", "o", "d", IsWrite: true, ContainerSasOnly: true);

    public static readonly Operation GetFile = new("GetFile", "r", "o", "r");
    public static readonly Operation CreateFile = new("CreateFile", "cw", "o", "cw", IsWrite: true) { CreatesBlob = true };
    public static readonly Operation WriteFile = new("WriteFile", "w", "o", "w", IsWrite: true);
    public static readonly Operation BreakFileLease = new("BreakFileLease", "wd", "o", "wd", IsWrite: true);
    public static readonly Operation DeleteFile = new("DeleteFile", "d", "o", "d", IsWrite: true);

    public static readonly Operation ListHandles = new("ListHandles", "l", "co", "l");
    public static readonly Operation CloseHandles = new("ForceCloseHandles", "w", "co", "w", IsWrite: true);

    /// <summary>What a rename needs on the place that something is moved away from.</summary>
    public static readonly Operation MoveAway = new("RenameSource", "w", "o", "w", IsWrite: true);
    public static readonly Operation MoveDirectoryAway = MoveAway with { Name = "RenameSourceDirectory", ContainerSasOnly = true };
}
