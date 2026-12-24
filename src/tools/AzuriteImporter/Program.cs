using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using AzuriteImporter;

if (ImportOptions.Parse(args) is not { } options)
{
    Console.WriteLine(ImportOptions.Usage);
    return 1;
}

// Azurite refuses API versions that are newer than itself. This one is known to every version that has data worth moving.
var sourceBlobs = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2021_12_02);
var sourceQueues = new QueueClientOptions(QueueClientOptions.ServiceVersion.V2021_12_02) { MessageEncoding = QueueMessageEncoding.None };
// Blobs that Azurite lost answer with a server error every time. Short pauses keep an import with many of them quick.
foreach (var retry in new[] { sourceBlobs.Retry, sourceQueues.Retry })
    (retry.Mode, retry.Delay) = (RetryMode.Fixed, TimeSpan.FromMilliseconds(200));
var report = new ImportReport();
try
{
    await new BlobImporter(new BlobServiceClient(options.Source, sourceBlobs), new BlobServiceClient(options.Target), report, options.Overwrite).RunAsync();
    await new QueueImporter(new QueueServiceClient(options.Source, sourceQueues), new QueueServiceClient(options.Target), report).RunAsync();
    await new TableImporter(new TableServiceClient(options.Source), new TableServiceClient(options.Target), report, options.Overwrite).RunAsync();
}
catch (Exception ex) when (ex is RequestFailedException or AggregateException or FormatException or InvalidOperationException or ArgumentException)
{
    Console.WriteLine("The import stopped: " + ex.Message.Split('\n')[0].Trim());
    report.WriteSummary();
    return 1;
}

report.WriteSummary();
return report.IsComplete ? 0 : 2;
