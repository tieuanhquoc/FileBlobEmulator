namespace AzuriteImporter;

/// <param name="Overwrite">Replaces data that differs in the target. Without it, such data is only reported.</param>
internal sealed record ImportOptions(string Source, string Target, bool Overwrite)
{
    public const string Usage = """
        Copies blobs, queues and tables from a running Azurite to a running FileBlobEmulator.

          --source <connection string>   or the environment variable IMPORT_SOURCE
          --target <connection string>   or the environment variable IMPORT_TARGET
          --overwrite                    replace data that already exists in the target and differs

        The environment variables keep account keys out of the shell history and the process list.
        Exit code: 0 everything was copied, 1 the import could not run, 2 something was not copied.
        """;

    /// <summary>Null when the arguments are incomplete.</summary>
    public static ImportOptions? Parse(string[] args)
    {
        var source = Environment.GetEnvironmentVariable("IMPORT_SOURCE");
        var target = Environment.GetEnvironmentVariable("IMPORT_TARGET");
        var overwrite = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--source" when index + 1 < args.Length: source = args[++index]; break;
                case "--target" when index + 1 < args.Length: target = args[++index]; break;
                case "--overwrite": overwrite = true; break;
                default: return null;
            }
        }

        return string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target) ? null : new ImportOptions(source, target, overwrite);
    }
}
