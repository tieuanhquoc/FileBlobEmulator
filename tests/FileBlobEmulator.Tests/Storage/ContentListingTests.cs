using FileBlobEmulator.Storage.Content;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>verify lists the content while a server adds and deletes some of it.</summary>
public sealed class ContentListingTests
{
    [Fact]
    public async Task Content_that_is_deleted_while_it_is_listed_does_not_stop_the_listing()
    {
        var root = Path.Combine(Path.GetTempPath(), "fbe-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var directory = DataDirectory.Open(root);
            directory.CreateContentFolders();
            await using var content = new DiskContentStore(directory, NullLogger<DiskContentStore>.Instance);
            var kept = Enumerable.Range(0, 64).Select(_ => NewFile(directory)).ToHashSet(StringComparer.Ordinal);

            using var stopping = new CancellationTokenSource();
            var changing = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (!stopping.IsCancellationRequested)
                {
                    var files = Enumerable.Range(0, 32).Select(_ => NewFile(directory)).ToList();
                    files.ForEach(id => File.Delete(directory.PathOf(id)));
                }
            })));
            try
            {
                for (var run = 0; run < 100; run++)
                {
                    var listed = await content.ListAsync().ToListAsync();
                    Assert.Subset(listed.Select(item => item.Chunk.Id).ToHashSet(StringComparer.Ordinal), kept);
                    Assert.All(listed, item => Assert.Equal(4, item.Length));
                }
            }
            finally
            {
                await stopping.CancelAsync();
                await changing;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Appears under its name when it is complete, like the content that the server writes.</summary>
    private static string NewFile(DataDirectory directory)
    {
        var id = Guid.NewGuid().ToString("N");
        var incoming = Path.Combine(directory.Incoming, id);
        File.WriteAllText(incoming, "text");
        File.Move(incoming, directory.PathOf(id));
        return id;
    }
}
