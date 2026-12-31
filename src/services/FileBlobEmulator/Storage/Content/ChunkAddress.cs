using System.Data.Common;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Storage.Content;

/// <summary>
/// Where a chunk is. It is stored with the chunk and never worked out again from the settings, which can change. S3
/// also reports success for deleting something that is not there, so a wrong address would go unnoticed.
/// </summary>
/// <param name="Id">Used only once.</param>
/// <param name="Place">The row in content_places. Null when the content is in files.</param>
/// <param name="Key">
/// Key of the object below the prefix of its place. Null for files, and for objects from before schema version 4, whose
/// key is made from the id.
/// </param>
public sealed record ChunkAddress(string Id, long? Place, string? Key)
{
    /// <summary>Reads the columns id, place_id and object_key, which follow each other.</summary>
    public static ChunkAddress Read(DbDataReader row, int first) => new(row.GetString(first),
        row.IsDBNull(first + 1) ? null : row.GetInt64(first + 1), row.IsDBNull(first + 2) ? null : row.GetString(first + 2));
}

/// <summary>
/// What new content belongs to. It gives the object in S3 a name that people recognize, and decides about the bucket.
/// Later the content can belong to other blobs as well, or to one with another name.
/// </summary>
/// <param name="IsShare">In a file share and not in a container.</param>
/// <param name="Root">The container or share.</param>
/// <param name="Path">Name of the blob, or path of the file.</param>
/// <param name="IsWhole">All of the blob, and not a block, a page or another piece of it.</param>
/// <param name="IsFolder">The path is a directory, and the content only makes it visible, see <see cref="ChunkStore.ShowsNames"/>.</param>
public sealed record ContentOwner(bool IsShare, ResourceKey Root, string Path, bool IsWhole, bool IsFolder = false);
