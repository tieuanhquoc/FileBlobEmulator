using FileBlobEmulator.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileBlobEmulator.Tests.Storage;

public sealed class CommitOrderTests
{
    /// <summary>
    /// Killing the process cannot show a reply that was sent before the commit, because the operating system still
    /// writes what it already has. Another connection sees only committed changes, so it shows the wrong order at once.
    /// </summary>
    [Fact]
    public async Task A_write_completes_only_after_its_commit()
    {
        var root = Path.Combine(Path.GetTempPath(), "fbe-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new StorageOptions(root, MetadataKind.Sqlite, null, null);
            await using var storage = await StorageEngine.OpenAsync(options, NullLoggerFactory.Instance, () => { });
            for (var index = 0; index < 200; index++)
            {
                var key = $"test-{index}";
                await storage.Database.WriteAsync(db => db.Execute("INSERT INTO meta VALUES(?1, 'x')", key));
                Assert.Equal("x", await storage.Database.ReadAsync(db =>
                    db.Scalar<string>("""SELECT value FROM meta WHERE "key" = ?1""", key)));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
