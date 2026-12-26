using System.Collections.Frozen;

namespace FileBlobEmulator.Http;

/// <summary>
/// The storage headers this server understands. Any other one is refused: it may ask for encryption, a lock or a
/// condition, and ignoring it would report success for something that was not done. Add a header here only together with
/// its handling in every operation that the protocol allows it for.
/// </summary>
internal static class KnownHeaders
{
    private const string Prefix = "x-ms-";
    private const string MetadataPrefix = "x-ms-meta-";

    // Authentication, and headers by which clients only describe themselves.
    private static readonly string[] Common =
    [
        "x-ms-date", "x-ms-version", "x-ms-client-request-id", "x-ms-return-client-request-id", "x-ms-useragent",
        "x-ms-client-session-id", "x-ms-correlation-request-id", "x-ms-command-name", "x-ms-parameter-set-name",
        // How a token wants to be judged against file permissions. This server gives every token full access.
        "x-ms-file-request-intent"
    ];

    private static readonly FrozenDictionary<ServiceKind, FrozenSet<string>> ByService = new Dictionary<ServiceKind, FrozenSet<string>>
    {
        [ServiceKind.Blob] = Set([
            "x-ms-lease-id", "x-ms-blob-type", "x-ms-blob-content-type", "x-ms-blob-content-encoding", "x-ms-blob-content-language",
            "x-ms-blob-content-disposition", "x-ms-blob-cache-control", "x-ms-blob-content-md5", "x-ms-blob-content-length",
            "x-ms-blob-public-access", "x-ms-blob-sequence-number", "x-ms-sequence-number-action", "x-ms-access-tier",
            // Archived blobs come back at once, so there is no order to give priority to.
            "x-ms-rehydrate-priority",
            "x-ms-tags", "x-ms-if-tags", "x-ms-blob-if-match", "x-ms-blob-if-none-match", "x-ms-blob-if-modified-since",
            "x-ms-blob-if-unmodified-since", "x-ms-blob-condition-appendpos", "x-ms-blob-condition-maxsize",
            "x-ms-if-sequence-number-le", "x-ms-if-sequence-number-lt", "x-ms-if-sequence-number-eq",
            "x-ms-range", "x-ms-range-get-content-md5", "x-ms-range-get-content-crc64", "x-ms-page-write", "x-ms-content-crc64",
            "x-ms-copy-source", "x-ms-copy-source-authorization", "x-ms-copy-source-blob-properties", "x-ms-copy-source-tag-option",
            // Copies are finished when the reply is sent, so aborting one always reports that none is pending.
            "x-ms-copy-action", "x-ms-requires-sync", "x-ms-seal-blob", "x-ms-source-range", "x-ms-source-lease-id",
            "x-ms-source-content-md5", "x-ms-source-content-crc64", "x-ms-source-if-match", "x-ms-source-if-none-match",
            "x-ms-source-if-modified-since", "x-ms-source-if-unmodified-since", "x-ms-source-if-tags",
            "x-ms-delete-snapshots", "x-ms-previous-snapshot-url"
        ]),
        [ServiceKind.Queue] = Set([]),
        [ServiceKind.Table] = Set([]),
        [ServiceKind.File] = Set([
            "x-ms-lease-id", "x-ms-share-quota", "x-ms-access-tier", "x-ms-enabled-protocols", "x-ms-delete-snapshots",
            "x-ms-file-permission", "x-ms-file-permission-key", "x-ms-file-permission-format", "x-ms-file-attributes",
            "x-ms-file-creation-time", "x-ms-file-last-write-time", "x-ms-file-change-time",
            // Clients send it together with the include parameter, which already says what a listing should contain.
            "x-ms-file-extended-info",
            "x-ms-type", "x-ms-content-length", "x-ms-content-type", "x-ms-content-encoding", "x-ms-content-language",
            "x-ms-cache-control", "x-ms-content-md5", "x-ms-content-disposition",
            "x-ms-range", "x-ms-range-get-content-md5", "x-ms-write",
            "x-ms-copy-source", "x-ms-copy-source-authorization", "x-ms-copy-action", "x-ms-source-range", "x-ms-source-content-crc64",
            "x-ms-file-permission-copy-mode", "x-ms-file-copy-ignore-readonly", "x-ms-file-copy-set-archive",
            "x-ms-file-rename-source", "x-ms-file-rename-replace-if-exists", "x-ms-file-rename-ignore-readonly",
            "x-ms-source-lease-id", "x-ms-destination-lease-id", "x-ms-allow-trailing-dot", "x-ms-source-allow-trailing-dot",
            // Handles exist only on network drives, which this server does not offer, so there are never any to list or close.
            "x-ms-handle-id", "x-ms-recursive", "x-ms-file-support-rename"
        ])
    }.ToFrozenDictionary();

    private static readonly FrozenSet<string> CommonOnly = Set([]);

    public static void Check(StorageRequest request, OperationRoute route)
    {
        var known = route.AcceptsNothingElse ? CommonOnly : ByService[request.Service];
        foreach (var (name, value) in request.Http.Request.Headers)
        {
            if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && !name.StartsWith(MetadataPrefix, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(value) && !known.Contains(name) && !route.Accepts.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new StorageException(400, "UnsupportedHeader", $"The header '{name}' is not supported in this operation of this server.");
        }
    }

    private static FrozenSet<string> Set(string[] names) => Common.Concat(names).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
