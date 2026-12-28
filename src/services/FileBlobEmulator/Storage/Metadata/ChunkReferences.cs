namespace FileBlobEmulator.Storage.Metadata;

/// <summary>
/// The one definition of content that is not in use. Every table with a chunk_id that refers to chunks has to be here,
/// and needs a foreign key, so that the database refuses to drop a chunk when it was forgotten.
/// </summary>
internal static class ChunkReferences
{
    /// <summary>Condition on the chunk with the id ?1.</summary>
    public const string None =
        "NOT EXISTS (SELECT 1 FROM extents WHERE chunk_id = ?1) AND " +
        "NOT EXISTS (SELECT 1 FROM blocks WHERE chunk_id = ?1) AND " +
        "NOT EXISTS (SELECT 1 FROM share_extents WHERE chunk_id = ?1)";
}
