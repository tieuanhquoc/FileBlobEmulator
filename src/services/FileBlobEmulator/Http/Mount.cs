namespace FileBlobEmulator.Http;

/// <summary>
/// Where a service starts when neither the host name nor the path has the account in it. The prefix stays in the path of
/// the request, because clients sign it.
/// </summary>
/// <param name="Prefix">With the slash in front, empty when the service is at the root.</param>
public sealed record Mount(string Prefix)
{
    /// <summary>
    /// A name for the account by which a client says which service it means. Clients sign it, so it cannot be lost on the
    /// way like a part of the address.
    /// </summary>
    public static string SigningName(string account, ServiceKind service) => $"{account}-{service.ToString().ToLowerInvariant()}";

    public static bool Contains(string prefix, string path) =>
        path.StartsWith(prefix, StringComparison.Ordinal) && (path.Length == prefix.Length || path[prefix.Length] == '/');
}
