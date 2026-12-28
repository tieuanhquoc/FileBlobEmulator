namespace FileBlobEmulator.Http;

/// <summary>The names are stored with the service properties and occur in the audience of Entra ID tokens.</summary>
public enum ServiceKind
{
    /// <summary>Also serves Data Lake, whose SDKs send requests of both protocols to one address.</summary>
    Blob,
    Queue,
    Table,
    File
}
