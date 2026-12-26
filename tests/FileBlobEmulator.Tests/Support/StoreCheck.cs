namespace FileBlobEmulator.Tests.Support;

public static class StoreCheck
{
    /// <summary>
    /// Metadata and content of a stopped server agree exactly: every reference has its content, nothing is left over,
    /// and no deletion is waiting.
    /// </summary>
    /// <param name="server">A server that was stopped.</param>
    /// <param name="interruptedUploads">
    /// Uploads that may have reached S3 when the server was killed or cut off before the commit. Each can leave an
    /// object that nothing refers to. On disk, the next start moves such files away, so there this has to be zero.
    /// </param>
    public static async Task IsConsistentAsync(EmulatorProcess server, int interruptedUploads = 0)
    {
        var database = server.Database;
        var referenced = database.Column("SELECT chunk_id FROM extents UNION SELECT chunk_id FROM blocks UNION SELECT chunk_id FROM share_extents");
        var registered = database.Column("SELECT id FROM chunks");
        var waiting = database.Column("SELECT chunk_id FROM pending_deletes");
        var stored = await server.Content.IdsAsync();
        Assert.True(referenced.SetEquals(registered), "The chunks table does not match the references.");
        Assert.True(waiting.Count == 0, $"{waiting.Count} deletions were not finished.");
        Assert.True(referenced.IsSubsetOf(stored), $"{referenced.Except(stored).Count()} of {referenced.Count} referenced chunks are lost.");
        Assert.True(stored.Count - referenced.Count <= interruptedUploads, $"{referenced.Count} referenced chunks but {stored.Count} stored ones.");
        if (TestDatabase.IsLocal)
            Assert.Equal("ok", database.Column("PRAGMA integrity_check").Single());
    }
}
