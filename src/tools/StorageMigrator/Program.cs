using Azure.Storage.Blobs;
using StorageMigrator;

if (MigrationOptions.Parse(args) is not { } options)
{
    Console.WriteLine(MigrationOptions.Usage);
    return 1;
}

var report = new MigrationReport();
try
{
    var target = SourceAddress.Parse(options.Target);
    if (target.Blobs is not { } blobs)
        throw new FormatException("The target has to be a connection string with a blob endpoint.");
    var hasRun = SourceAddress.IsS3(options.Source) ? await CopyS3Async(blobs, target.Identity) : await CopyAccountAsync(target, blobs);
    foreach (var name in options.NotFound)
        report.Problem(name, "the source has nothing with this name, or it cannot be listed");
    report.WriteSummary();
    if (options.DryRun)
        Console.WriteLine("Nothing was written, this was a dry run.");
    return !hasRun ? 1 : report.IsComplete ? 0 : 2;
}
catch (Exception ex) when (MigrationReport.IsFailure(ex) || ex is InvalidOperationException or UnauthorizedAccessException)
{
    Console.WriteLine("The migration stopped: " + MigrationReport.Describe(ex));
    report.WriteSummary();
    return 1;
}

async Task<bool> CopyS3Async(BlobServiceClient blobs, string targetIdentity)
{
    using var s3 = S3Migrator.CreateClient();
    var bucket = SourceAddress.SingleContainer(options.Source);
    using var journal = new Journal(options.Journal, $"s3 {s3.Config.ServiceURL ?? s3.Config.RegionEndpoint?.SystemName} > {targetIdentity}", options.DryRun);
    await new S3Migrator(s3, bucket, blobs, report, journal, options).RunAsync();
    return true;
}

async Task<bool> CopyAccountAsync(SourceAddress target, BlobServiceClient blobs)
{
    var source = SourceAddress.Parse(options.Source);
    using var journal = new Journal(options.Journal, $"{source.Identity} > {target.Identity}", options.DryRun);
    var results = new List<bool>();
    if (source.Container is not null || source.Blobs is not null)
    {
        results.Add(await report.GuardAsync("the blob service", async () =>
        {
            var hasDirectories = await LakeMigrator.IsNeededAsync(source, options);
            await new BlobMigrator(source, blobs, report, journal, options, hasDirectories).RunAsync();
            if (hasDirectories)
                await new LakeMigrator(source, target.Lake!, report, options).RunAsync();
        }));
    }

    await CopyServiceAsync("queue", source.Queues, target.Queues, (from, to) => new QueueMigrator(from, to, report, options).RunAsync());
    await CopyServiceAsync("table", source.Tables, target.Tables, (from, to) => new TableMigrator(from, to, report, journal, options).RunAsync());
    await CopyServiceAsync("file", source.Shares, target.Shares, (from, to) => new ShareMigrator(from, to, report, journal, options).RunAsync());
    return results.Contains(true);

    // An account or a SAS may not have every service, which must not keep the others from being copied.
    async Task CopyServiceAsync<T>(string service, T? from, T? to, Func<T, T, Task> copy) where T : class
    {
        if (from is null)
            return;
        results.Add(await report.GuardAsync($"the {service} service",
            () => to is null ? throw new InvalidDataException("the connection string of the target does not have it") : copy(from, to)));
    }
}
