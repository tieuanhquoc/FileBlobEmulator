using StorageMigrator;

if (args is ["--hosted"])
    return await HostedMigration.RunAsync();

MigrationOptions? options;
try
{
    options = MigrationOptions.Parse(args);
}
catch (FormatException ex)
{
    Console.WriteLine(ex.Message);
    return 1;
}

if (options is null)
{
    Console.WriteLine(MigrationOptions.Usage);
    return 1;
}

var report = new MigrationReport();
try
{
    var hasRun = await new Migration(options, report).RunAsync();
    report.WriteSummary();
    if (options.DryRun)
        Console.WriteLine("Nothing was written, this was a dry run.");
    return !hasRun ? 1 : report.IsComplete ? 0 : 2;
}
catch (Exception ex)
{
    Console.WriteLine("The migration stopped: " + MigrationReport.Shorten(MigrationReport.Describe(ex)));
    report.WriteSummary();
    return 1;
}
