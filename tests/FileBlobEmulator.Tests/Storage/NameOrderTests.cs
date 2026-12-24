using System.Text;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Storage;

/// <summary>
/// Databases sort, compare and index text by rules of their own. Whatever the server stores its metadata in, a listing
/// has to return every name exactly once, in the order of its UTF-8 bytes, and no two names may be mixed up.
/// </summary>
[Collection(StorageCollection.Name)]
public sealed class NameOrderTests(StorageFixture storage)
{
    // Database servers index only the first 1500 bytes of a blob name and 400 of an entity key. Names that differ
    // after that point are the hard case, and so is a name that ends exactly there.
    private static readonly string BlobStem = new('é', 750);
    private static readonly string KeyStem = new('é', 200);

    private static readonly string[] Tricky =
    [
        "a", "A", "a ", "a  ", "á", "a\u0301", "ä", "aa", "a-b", "a_b", "a%b", "a'b", "a/b", "a/c", "a0", "Z", "z", "ß", "ss", "İ", "i", "ı",
        // Order by UTF-16 differs from order by UTF-8 for these two.
        "\uFF5E", "😀"
    ];

    [Fact]
    public async Task Blob_names_are_listed_once_and_in_order()
    {
        var container = await storage.NewContainerAsync();
        var names = Tricky.Concat(LongNames(BlobStem)).Concat(LongNames("b" + BlobStem[..749] + "c")).ToList();
        await Parallel.ForEachAsync(names, async (name, cancellation) => await container.GetBlobClient(name).UploadAsync(BinaryData.FromString(name), cancellation));
        foreach (var name in names)
            Assert.Equal(name, (await container.GetBlobClient(name).DownloadContentAsync()).Value.Content.ToString());

        foreach (var pageSize in new[] { 1, 2, 3, 7, 5000 })
            Assert.Equal(Sorted(names), await ListAsync(container, "", pageSize));
        foreach (var prefix in new[] { "a", "a/", BlobStem[..10], BlobStem, BlobStem + "x", BlobStem + "x/1" })
            Assert.Equal(Sorted(names.Where(name => name.StartsWith(prefix, StringComparison.Ordinal))), await ListAsync(container, prefix, 2));

        await container.GetBlobClient(BlobStem + "x/1").DeleteAsync();
        names.Remove(BlobStem + "x/1");
        Assert.Equal(Sorted(names), await ListAsync(container, "", 4));
    }

    [Fact]
    public async Task Folders_snapshots_and_staged_blocks_keep_the_order_of_long_names()
    {
        var container = await storage.NewContainerAsync();
        var names = LongNames(BlobStem).ToList();
        var staged = BlobStem + "x/0-staged";
        foreach (var name in names)
            await container.GetBlobClient(name).UploadAsync(BinaryData.FromString(name));
        await container.GetBlockBlobClient(staged).StageBlockAsync("AAAA", new MemoryStream([1]));
        var snapshot = (await container.GetBlobClient(BlobStem + "x/2").CreateSnapshotAsync()).Value.Snapshot;

        foreach (var pageSize in new[] { 1, 2, 5000 })
        {
            var options = new GetBlobsOptions { States = BlobStates.Snapshots | BlobStates.Uncommitted };
            var listed = new List<string>();
            await foreach (var page in container.GetBlobsAsync(options).AsPages(pageSizeHint: pageSize))
                listed.AddRange(page.Values.Select(blob => blob.Name + "|" + blob.Snapshot));
            var expected = Sorted(names.Append(staged)).SelectMany(name =>
                name.Equals(BlobStem + "x/2", StringComparison.Ordinal) ? new[] { $"{name}|{snapshot}", name + "|" } : [name + "|"]);
            Assert.Equal(expected, listed);

            var folders = new List<string>();
            await foreach (var page in container.GetBlobsByHierarchyAsync(new GetBlobsByHierarchyOptions { Delimiter = "/" }).AsPages(pageSizeHint: pageSize))
                folders.AddRange(page.Values.Select(item => item.IsPrefix ? item.Prefix : item.Blob.Name));
            Assert.Equal(Sorted(names.Select(name => name.Contains('/') ? name[..(name.IndexOf('/') + 1)] : name).Distinct()), Sorted(folders));
            Assert.Equal(folders.Count, folders.Distinct().Count());
        }
    }

    [Fact]
    public async Task Entity_keys_are_listed_once_and_in_order()
    {
        var table = new TableClient(storage.TableEndpoint, "K" + Guid.NewGuid().ToString("N"), new TableSharedKeyCredential(TestAccount.Name, TestAccount.Key),
            ClientDefaults.Apply(new TableClientOptions()));
        await table.CreateAsync();
        // These characters are not allowed in keys.
        var plain = Tricky.Where(name => !name.Contains('/')).ToList();
        var lengthy = LongNames(KeyStem).Select(name => name.Replace('/', '-')).ToList();
        var keys = plain.Select(name => (Partition: name, Row: name))
            .Concat(plain.Select(name => (Partition: "same", Row: name)))
            .Concat(lengthy.Select(name => (Partition: "same", Row: name)))
            .Concat(lengthy.SelectMany(name => new[] { (Partition: name, Row: "1"), (Partition: name, Row: "2"), (Partition: name, Row: name) }))
            .ToList();
        await Parallel.ForEachAsync(keys, async (key, cancellation) => await table.AddEntityAsync(new TableEntity(key.Partition, key.Row), cancellation));
        foreach (var (partition, row) in keys)
            Assert.Equal(row, (await table.GetEntityAsync<TableEntity>(partition, row)).Value.RowKey);

        foreach (var pageSize in new[] { 1, 2, 7, 1000 })
            Assert.Equal(Sorted(keys), await QueryAsync(table, null, pageSize));
        foreach (var bound in new[] { "a", "same", KeyStem, KeyStem + "x", lengthy[^1] })
        {
            var filter = TableClient.CreateQueryFilter($"PartitionKey ge {bound}");
            Assert.Equal(Sorted(keys.Where(key => Compare(key.Partition, bound) >= 0)), await QueryAsync(table, filter, 3));
            filter = TableClient.CreateQueryFilter($"PartitionKey eq 'same' and RowKey gt {bound}");
            Assert.Equal(Sorted(keys.Where(key => key.Partition is "same" && Compare(key.Row, bound) > 0)), await QueryAsync(table, filter, 3));
        }
    }

    /// <summary>Names with the same beginning, longer than what an index can hold.</summary>
    private static IEnumerable<string> LongNames(string stem) =>
        new[] { "", "x", "X", "x/1", "x/2", "x/10", "y", "é", "\uFF5E", "😀", new string('z', 200), new string('z', 199) + "a" }.Select(end => stem + end);

    private static int Compare(string left, string right) => Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));

    private static List<string> Sorted(IEnumerable<string> names) => [.. names.Order(Comparer<string>.Create(Compare))];

    private static List<(string, string)> Sorted(IEnumerable<(string Partition, string Row)> keys) =>
        [.. keys.OrderBy(key => key.Partition, Comparer<string>.Create(Compare)).ThenBy(key => key.Row, Comparer<string>.Create(Compare))];

    private static async Task<List<string>> ListAsync(BlobContainerClient container, string prefix, int pageSize)
    {
        var names = new List<string>();
        await foreach (var page in container.GetBlobsAsync(new GetBlobsOptions { Prefix = prefix }).AsPages(pageSizeHint: pageSize))
            names.AddRange(page.Values.Select(blob => blob.Name));
        return names;
    }

    private static async Task<List<(string, string)>> QueryAsync(TableClient table, string? filter, int pageSize)
    {
        var keys = new List<(string, string)>();
        await foreach (var page in table.QueryAsync<TableEntity>(filter, pageSize).AsPages())
            keys.AddRange(page.Values.Select(row => (row.PartitionKey, row.RowKey)));
        return keys;
    }
}
