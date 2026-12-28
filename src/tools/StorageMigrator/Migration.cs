using Azure.Storage.Blobs;

namespace StorageMigrator;

/// <summary>Copies everything that was chosen from one source to the target.</summary>
/// <param name="options">What to do.</param>
/// <param name="report">Hears about everything.</param>
/// <param name="connections">Null to connect like every other program.</param>
internal sealed class Migration(MigrationOptions options, MigrationReport report, HostedConnections? connections = null)
{
    /// <summary>Returns false when no service of the source could be read.</summary>
    public async Task<bool> RunAsync()
    {
        var target = SourceAddress.Parse(options.Target, connections?.Target);
        if (target.Blobs is not { } blobs)
            throw new FormatException("The target has to be a connection string with a blob endpoint.");
        var hasRun = SourceAddress.IsS3(options.Source) ? await CopyS3Async(blobs, target.Identity) : await CopyAccountAsync(target, blobs);
        foreach (var name in options.Selection.NotFound)
            report.Problem(name, "the source has nothing with this name, or it cannot be listed");
        return hasRun;
    }

    private async Task<bool> CopyS3Async(BlobServiceClient blobs, string targetIdentity)
    {
        using var s3 = S3Migrator.CreateClient(options.S3, connections);
        var bucket = SourceAddress.SingleContainer(options.Source);
        using var journal = Journal.Open(options.Journal, $"s3 {s3.Config.ServiceURL ?? s3.Config.RegionEndpoint?.SystemName} > {targetIdentity}", options.DryRun);
        await new S3Migrator(s3, bucket, blobs, report, journal, options).RunAsync();
        return true;
    }

    private async Task<bool> CopyAccountAsync(SourceAddress target, BlobServiceClient blobs)
    {
        var source = SourceAddress.Parse(options.Source, connections?.Source);
        using var journal = Journal.Open(options.Journal, $"{source.Identity} > {target.Identity}", options.DryRun);
        var results = new List<bool>();
        if (source.Container is not null || source.Blobs is not null)
        {
            results.Add(await report.GuardAsync("the blob service", async () =>
            {
                var lake = await LakeMigrator.IsNeededAsync(source, report, options) ? new LakeMigrator(source.Lake!, target.Lake!, report, journal, options) : null;
                await new BlobMigrator(source, blobs, lake, report, journal, options).RunAsync();
            }));
        }

        await CopyServiceAsync("queue", source.Queues, target.Queues, (from, to) => new QueueMigrator(from, to, report, journal, options).RunAsync());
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
}
