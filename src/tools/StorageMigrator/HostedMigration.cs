using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace StorageMigrator;

/// <summary>
/// The tool as a child process of a server. Both sides talk in lines of JSON. The first line of the input says what to
/// do and has the keys, which would be visible as arguments. Later lines answer questions. The end of the input means
/// to stop, so nothing goes on when the server is gone.
/// </summary>
internal static class HostedMigration
{
    // The server ends this process itself when it takes longer than that.
    private static readonly TimeSpan TimeToFinish = TimeSpan.FromSeconds(8);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    public static async Task<int> RunAsync()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        await using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        output.AutoFlush = true;
        var task = JsonSerializer.Deserialize<HostedTask>(await input.ReadLineAsync() ?? "null", Json) ?? throw new InvalidDataException("There is no task.");

        using var stop = new CancellationTokenSource();
        var answers = Channel.CreateUnbounded<string>();
        _ = ReadAnswersAsync(input, answers.Writer, stop);
        var report = new HostedReport(line => Write(output, line), stop.Token);
        using var connections = new HostedConnections(task.TargetCertificate);
        string state;
        string? message = null;
        try
        {
            var options = new MigrationOptions(task.Source, task.Target, SelectionOf(task.Items), task.Journals + Path.DirectorySeparatorChar,
                task.Overwrite, task.QueueMessages, task.DataLake, DryRun: task.Items is null)
            {
                Advice = Advice.WebPage, S3 = task.S3, ChoosesNamesLater = task.Items is null,
                OnContainerCreated = async name =>
                {
                    Write(output, new { type = "created", container = name });
                    if (JsonSerializer.Deserialize<Answer>(await answers.Reader.ReadAsync(stop.Token), Json) is { Error: { } error })
                        throw new InvalidDataException(error);
                }
            };
            using var progress = new Timer(_ => report.ShowProgress(), null, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(0.5));
            var hasRun = await new Migration(options, report, connections).RunAsync();
            (state, message) = hasRun ? ("finished", null) : ("failed", "Nothing could be read from the source.");
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            state = "stopped";
        }
        catch (Exception ex)
        {
            (state, message) = ("failed", MigrationReport.Describe(ex));
            // For the log of the server. Most often it is a wrong address or key, so not all of the calls.
            await Console.Error.WriteLineAsync($"{ex.GetType()}: {message} {ex.StackTrace?.Split('\n')[0].Trim()}");
        }

        report.ShowProgress();
        Write(output, new { type = "end", state, message });
        return 0;
    }

    private static Selection SelectionOf(IReadOnlyList<HostedItem>? items) => items is null
        ? new Selection(new HashSet<string>(StringComparer.Ordinal), null)
        : new Selection(items.ToDictionary(item => (item.Kind, item.Name), item => item.Kind == ItemKind.Container ? Destination.Parse(item.To) : new Destination(item.To)));

    private static async Task ReadAnswersAsync(StreamReader input, ChannelWriter<string> answers, CancellationTokenSource stop)
    {
        try
        {
            while (await input.ReadLineAsync() is { } line)
                await answers.WriteAsync(line);
            await stop.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The migration has ended first.
            return;
        }

        await Task.Delay(TimeToFinish);
        Environment.Exit(3);
    }

    private static void Write(StreamWriter output, object line)
    {
        try
        {
            lock (output)
                output.WriteLine(JsonSerializer.Serialize(line, Json));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The server is gone, which the end of the input says as well.
        }
    }

    /// <param name="Items">Null to find out what the source has, without writing anything.</param>
    private sealed record HostedTask(
        string Source, string Target, string? TargetCertificate, S3Login? S3, string Journals, bool Overwrite, bool QueueMessages, bool DataLake,
        IReadOnlyList<HostedItem>? Items);

    /// <param name="Kind">What it is.</param>
    /// <param name="Name">Name in the source.</param>
    /// <param name="To">Name in the target, for a container with the folder.</param>
    private sealed record HostedItem(ItemKind Kind, string Name, string To);

    private sealed record Answer(string? Error);

    private sealed class HostedReport(Action<object> write, CancellationToken stopped) : MigrationReport(stopped)
    {
        private (long Units, long Bytes) _shown;

        // Called by the timer, and in between so that the numbers fit to what comes before and after.
        public void ShowProgress()
        {
            lock (write)
            {
                var now = (DoneUnits, DoneBytes);
                if (now == _shown)
                    return;
                _shown = now;
                write(new { type = "progress", units = now.DoneUnits, bytes = now.DoneBytes });
            }
        }

        public override async Task CopyItemAsync(ItemKind kind, string label, string name, Func<Task> copy)
        {
            ShowProgress();
            var (units, bytes) = (DoneUnits, DoneBytes);
            write(new { type = "start", kind, name });
            var isCopied = await GuardAsync($"{label} {name}", copy);
            ShowProgress();
            write(new { type = "item", kind, name, units = DoneUnits - units, bytes = DoneBytes - bytes, isCopied });
        }

        public override void Note(string text) => write(new { type = "note", text });

        public override void WriteSummary()
        {
            // The server adds up what it needs.
        }

        protected override void ShowProblem(string item, string reason) => write(new { type = "problem", item, reason });
    }
}
