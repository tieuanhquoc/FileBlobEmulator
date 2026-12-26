using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

public sealed class SchemaTests
{
    [Fact]
    public async Task Every_table_that_uses_content_protects_it_with_a_foreign_key()
    {
        Assert.SkipUnless(TestDatabase.IsLocal, "Reads the catalog of SQLite. All databases get their tables from one list.");
        await using var server = await EmulatorProcess.StartAsync();
        await server.StopAsync();
        var users = server.Database.Column(
            "SELECT m.name FROM sqlite_master m JOIN pragma_table_info(m.name) c WHERE m.type = 'table' AND c.name = 'chunk_id'");
        var guarded = server.Database.Column(
            """SELECT m.name FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type = 'table' AND f."from" = 'chunk_id' AND f."table" = 'chunks'""");
        // The only one that names content to delete instead of content in use.
        Assert.True(users.Remove("pending_deletes"));
        Assert.Equal(users.Order(StringComparer.Ordinal), guarded.Order(StringComparer.Ordinal));
        // A new one also has to be added to ChunkReferences and to StoreCheck.
        Assert.Equal(["blocks", "extents", "share_extents"], users.Order(StringComparer.Ordinal));
    }
}
