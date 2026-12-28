using System.Collections.Concurrent;

namespace StorageMigrator;

/// <param name="Source">Connection string, URL with a SAS, or s3://.</param>
/// <param name="Target">Connection string of the server that receives everything.</param>
/// <param name="Include">Names of the containers, buckets, queues, tables and shares to copy. Empty for all.</param>
/// <param name="Container">Name in the target, for a single container or bucket.</param>
/// <param name="Journal">File that remembers what was copied.</param>
/// <param name="Overwrite">Replaces data in the target that this tool did not write and that differs.</param>
/// <param name="QueueMessages">Copies messages, which hides them in the source for a while.</param>
/// <param name="DataLake">Copies directories and access control lists, also when the account does not say that it has them.</param>
/// <param name="DryRun">Only reads, and tells what there is.</param>
internal sealed record MigrationOptions(
    string Source, string Target, IReadOnlySet<string> Include, string? Container, string Journal, bool Overwrite, bool QueueMessages, bool DataLake, bool DryRun)
{
    public const string Usage = """
        Copies a storage account of Azure, Azurite or FileBlobEmulator, or buckets of S3, to a running FileBlobEmulator.
        The source is only read. Run it again to copy what has changed since.

          --source <source>       or the environment variable MIGRATION_SOURCE, which is one of
                                    a connection string, also one with a SAS
                                    the URL of a container or blob service with a SAS
                                    s3://<bucket>, or s3:// for all buckets
          --target <connection>   or the environment variable MIGRATION_TARGET
          --dry-run               count what there is and name what cannot be copied, without writing anything
          --include <name>        copy only this container, bucket, queue, table or share, can be repeated
          --container <name>      name in the target, when --include or the source names a single container or bucket
          --overwrite             replace data in the target that differs and was not written by this tool
          --queue-messages        copy messages too, they are hidden in the source for up to 10 minutes
          --data-lake             copy directories and access control lists, found out automatically where possible
          --journal <file>        what was copied so far, storage-migration.jsonl by default

        Keep keys in the environment variables. Arguments are visible in the process list and the shell history.
        For S3, the usual variables and profiles of AWS apply: AWS_PROFILE, AWS_REGION, AWS_ENDPOINT_URL_S3 and so on.
        Exit code: 0 everything was copied, 1 the migration could not run, 2 something was not copied.
        """;

    private readonly ConcurrentDictionary<string, bool> _found = new(StringComparer.Ordinal);

    /// <summary>Names given with --include that no service has. A typo must not look like a finished copy.</summary>
    public IEnumerable<string> NotFound => Include.Where(name => !_found.ContainsKey(name));

    /// <summary>Asked for every container, bucket, queue, table and share that the source has.</summary>
    public bool Includes(string name)
    {
        _found[name] = true;
        return Include.Count == 0 || Include.Contains(name);
    }

    /// <summary>What a container or bucket is called in the target.</summary>
    public string TargetName(string container) => Container ?? container;

    /// <summary>Null when the arguments are incomplete.</summary>
    public static MigrationOptions? Parse(string[] args)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["--source"] = Environment.GetEnvironmentVariable("MIGRATION_SOURCE"),
            ["--target"] = Environment.GetEnvironmentVariable("MIGRATION_TARGET"),
            ["--container"] = null,
            ["--journal"] = "storage-migration.jsonl"
        };
        var switches = new HashSet<string>(StringComparer.Ordinal);
        var include = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var name = args[index];
            if (name is "--overwrite" or "--queue-messages" or "--data-lake" or "--dry-run")
                switches.Add(name);
            else if (index + 1 == args.Length)
                return null;
            else if (name is "--include")
                include.Add(args[++index]);
            else if (values.ContainsKey(name))
                values[name] = args[++index];
            else
                return null;
        }

        var (source, target, container) = (values["--source"], values["--target"], values["--container"]);
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target))
            return null;
        // Several containers would be mixed in one.
        if (container is not null && include.Count != 1 && SourceAddress.SingleContainer(source) is null)
            return null;
        return new MigrationOptions(source, target, include, container, values["--journal"]!, switches.Contains("--overwrite"),
            switches.Contains("--queue-messages"), switches.Contains("--data-lake"), switches.Contains("--dry-run"));
    }
}
