#:property PublishAot=false
#:package Azure.Data.Tables@12.13.0
#:package Azure.Storage.Blobs@12.30.2
#:package Azure.Storage.Files.DataLake@12.28.1
#:package Azure.Storage.Files.Shares@12.28.1
#:package Azure.Storage.Queues@12.28.2
using System.Net;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.Shares;
using Azure.Storage.Queues;
using Azure.Storage.Sas;

var connection = Environment.GetEnvironmentVariable("STORAGE_CONNECTION")!;
// Behind a gateway that goes by the path, this SDK needs a connection string of its own for each of these services.
string ConnectionOf(string service) => Environment.GetEnvironmentVariable($"STORAGE_{service}_CONNECTION") ?? connection;
var id = Guid.NewGuid().ToString("N")[..8];

void Check(string what, bool isRight)
{
    if (!isRight) throw new InvalidOperationException("WRONG: " + what);
    Console.WriteLine("  ok " + what);
}

var service = new BlobServiceClient(connection);
var container = service.GetBlobContainerClient("dotnet-" + id);
await container.CreateAsync();
var blob = container.GetBlobClient("thư mục/Hóa đơn #1 100%.txt");
await blob.UploadAsync(BinaryData.FromString("xin chào"), new BlobUploadOptions { Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["CreatedBy"] = "dotnet" } });
Check("blob content", (await blob.DownloadContentAsync()).Value.Content.ToString() == "xin chào");
Check("metadata", (await blob.GetPropertiesAsync()).Value.Metadata["CreatedBy"] == "dotnet");
var names = new List<string>();
await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, "thư mục/", CancellationToken.None)) names.Add(item.Name);
Check("list by prefix", names is [var only] && string.Equals(only, blob.Name, StringComparison.Ordinal));

var large = new byte[20 * 1024 * 1024 + 7];
Random.Shared.NextBytes(large);
var options = new BlobUploadOptions { TransferOptions = new() { InitialTransferSize = 4 << 20, MaximumTransferSize = 4 << 20 } };
await container.GetBlobClient("large.bin").UploadAsync(new BinaryData(large), options);
Check("20 MB in blocks", (await container.GetBlobClient("large.bin").DownloadContentAsync()).Value.Content.ToMemory().Span.SequenceEqual(large));

using var http = new HttpClient();
var link = blob.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1));
Check("SAS link reads", await http.GetStringAsync(link) == "xin chào");
Check("SAS link cannot delete", (await http.DeleteAsync(link)).StatusCode == HttpStatusCode.Forbidden);
await container.DeleteAsync();

var queue = new QueueClient(ConnectionOf("QUEUE"), "dotnet-" + id);
await queue.CreateAsync();
await queue.SendMessageAsync("tin nhắn <1>");
var message = (await queue.ReceiveMessageAsync()).Value;
Check("queue message", message.MessageText == "tin nhắn <1>");
await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt);
Check("queue is empty", (await queue.GetPropertiesAsync()).Value.ApproximateMessagesCount == 0);
await queue.DeleteAsync();

var table = new TableClient(ConnectionOf("TABLE"), "dotnet" + id);
await table.CreateAsync();
await table.UpsertEntityAsync(new TableEntity("VN", "it's 1") { ["Total"] = 3.0, ["Big"] = 9007199254740993L, ["Paid"] = true });
var found = await table.QueryAsync<TableEntity>("PartitionKey eq 'VN' and Big gt 9007199254740992L").ToListAsync();
Check("table query and types", found is [{ } entity] && entity["Total"] is 3.0 && entity["Big"] is 9007199254740993L && entity["Paid"] is true);
await table.DeleteAsync();

var share = new ShareClient(ConnectionOf("FILE"), "dotnet-" + id);
await share.CreateAsync();
var directory = share.GetDirectoryClient("thư mục");
await directory.CreateAsync();
var file = directory.GetFileClient("Hóa đơn #1 100%.txt");
await file.CreateAsync(large.Length);
await file.UploadAsync(new MemoryStream(large));
using (var copy = new MemoryStream())
{
    await (await file.DownloadAsync()).Value.Content.CopyToAsync(copy);
    Check("20 MB in a file share", copy.ToArray().AsSpan().SequenceEqual(large));
}
await file.RenameAsync("moved.txt");
var entries = new List<string>();
await foreach (var item in share.GetRootDirectoryClient().GetFilesAndDirectoriesAsync()) entries.Add(item.Name);
Check("file share is listed after a rename", entries is ["thư mục", "moved.txt"]);
await share.DeleteAsync();

var lake = new DataLakeServiceClient(connection).GetFileSystemClient("dotnet-lake-" + id);
await lake.CreateAsync();
var report = lake.GetFileClient("thư mục/Hóa đơn #1 100%.txt");
await report.UploadAsync(new MemoryStream(large), overwrite: true);
await lake.GetDirectoryClient("thư mục").RenameAsync("moved");
var paths = new List<string>();
await foreach (var item in lake.GetPathsAsync(new Azure.Storage.Files.DataLake.Models.DataLakeGetPathsOptions { Recursive = true })) paths.Add(item.Name);
Check("Data Lake directory is renamed", paths is ["moved", "moved/Hóa đơn #1 100%.txt"]);
Check("Data Lake file is a blob", (await service.GetBlobContainerClient(lake.Name).GetBlobClient(paths[1]).DownloadContentAsync()).Value.Content.ToMemory().Span.SequenceEqual(large));
await lake.DeleteAsync();

var shared = service.GetBlobContainerClient("clients-shared");
await shared.CreateIfNotExistsAsync();
await shared.GetBlobClient("from-dotnet.txt").UploadAsync(BinaryData.FromString("dotnet: xin chào"), overwrite: true);
var writers = new List<string>();
await foreach (var item in shared.GetBlobsAsync())
{
    var writer = item.Name["from-".Length..^".txt".Length];
    if ((await shared.GetBlobClient(item.Name).DownloadContentAsync()).Value.Content.ToString() != writer + ": xin chào") throw new InvalidOperationException("WRONG: " + item.Name);
    writers.Add(writer);
}
Console.WriteLine("  ok reads what was written by " + string.Join(", ", writers));
