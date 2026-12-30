using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FileBlobEmulator.Ui;

/// <summary>What the web page sends to look at a source, or to copy it.</summary>
/// <param name="Source">Connection string, URL with a SAS, or s3://.</param>
/// <param name="S3">Address and keys when the source is S3.</param>
/// <param name="Overwrite">Replaces what differs here and was not copied before.</param>
/// <param name="QueueMessages">Copies messages, which hides them in the source for a while.</param>
/// <param name="DataLake">Copies directories and access control lists.</param>
/// <param name="Items">What is copied and where to. Null to find out what there is, without writing anything.</param>
/// <param name="Store">The store it goes to. Null for the main store.</param>
internal sealed record MigrationInput(
    string? Source, S3Input? S3, bool Overwrite, bool QueueMessages, bool DataLake, IReadOnlyList<MigrationItem>? Items, string? Store);

internal sealed record S3Input(string? Endpoint, string? Region, string? AccessKey, string? SecretKey);

/// <param name="Kind">One of <see cref="Kinds"/>.</param>
/// <param name="Name">Name in the source.</param>
/// <param name="To">Name here. For a container also with a folder, like "container/some/folder".</param>
/// <param name="Bucket">Where the content of a new container goes. Null for the bucket of the settings.</param>
internal sealed record MigrationItem(string? Kind, string? Name, string? To, string? Bucket)
{
    public static readonly string[] Kinds = ["container", "queue", "table", "share"];
}

/// <summary>What the page may show and fill in again about a source. Has no key.</summary>
internal sealed record MigrationSource(string Kind, string Label, string? Endpoint, string? Region, string? Bucket)
{
    public static bool IsS3(string address) => address.StartsWith("s3://", StringComparison.OrdinalIgnoreCase);

    public static MigrationSource Of(MigrationInput input)
    {
        var address = input.Source!.Trim();
        if (IsS3(address))
        {
            var bucket = address["s3://".Length..].Trim('/');
            var service = string.IsNullOrWhiteSpace(input.S3?.Endpoint) ? "AWS" : input.S3.Endpoint.Trim();
            return new MigrationSource("s3", bucket.Length > 0 ? $"{service}, bucket {bucket}" : service, input.S3?.Endpoint, input.S3?.Region, bucket);
        }

        if (Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
            return new MigrationSource("link", url!.GetLeftPart(UriPartial.Path), null, null, null);
        var name = address.Split(';').Select(part => part.Split('=', 2)).FirstOrDefault(part => part[0].Trim().Equals("AccountName", StringComparison.OrdinalIgnoreCase));
        return new MigrationSource("account", name is [_, var account] ? account.Trim() : "storage account", null, null, null);
    }
}

/// <summary>A copy that runs or has ended, as far as the messages of the migration tool tell.</summary>
internal sealed class MigrationRun
{
    private const string Running = "running";

    // Enough to find out what is wrong. A source with more has the same problem everywhere.
    private const int MaxProblems = 20_000;
    private const int MaxShown = 100;
    private const int MaxTextLength = 300;

    private readonly Lock _lock = new();
    private readonly MigrationInput _input;
    private readonly IReadOnlyList<string> _secrets;
    private readonly List<ItemState> _items;
    private readonly List<(string Item, string Reason)> _problems = [];
    private readonly List<string> _notes = [];
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private DateTimeOffset? _ended;
    private ItemState? _current;
    private bool _isStopping;
    private (string State, string? Message)? _result;
    private string? _message;

    /// <param name="input">What was asked for. Only what is no secret is kept.</param>
    /// <param name="secrets">Taken out of every message.</param>
    /// <param name="before">The run before this one, which has ended. From the same source, it tells how much there is to do.</param>
    public MigrationRun(MigrationInput input, IReadOnlyList<string> secrets, MigrationRun? before)
    {
        Source = MigrationSource.Of(input);
        _input = input with { Source = null, S3 = null };
        _secrets = secrets;
        var known = before is not null && before.Source == Source ? before._items : [];
        _items = (input.Items ?? []).Select(item => new ItemState(item, known.Find(other => other.Is(item.Kind!, item.Name!))?.Total)).ToList();
    }

    public MigrationSource Source { get; }
    public string State { get; private set; } = Running;
    public long Units { get; private set; }
    public long Bytes { get; private set; }
    public int ProblemCount { get; private set; }

    public string? BucketOf(string container) =>
        _input.Items?.FirstOrDefault(item => item is { Kind: "container", Bucket.Length: > 0 } && item.To!.Split('/')[0].Equals(container, StringComparison.Ordinal))?.Bucket;

    public string WithoutSecrets(string text) => _secrets.Aggregate(text, (result, secret) => result.Replace(secret, "***", StringComparison.Ordinal));

    /// <summary>Takes in one line of the tool. Returns the name of a container that it has created and waits for.</summary>
    public string? Read(string line)
    {
        JsonElement message;
        try
        {
            message = JsonSerializer.Deserialize<JsonElement>(line);
        }
        catch (JsonException)
        {
            // Not from the tool itself, but from something that it uses.
            return null;
        }

        string Text(string name)
        {
            var text = message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? WithoutSecrets(value.GetString()!) : "";
            // Not before, because half a secret would not be found.
            return text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "...";
        }


        long Number(string name) => message.TryGetProperty(name, out var value) ? value.GetInt64() : 0;
        lock (_lock)
        {
            switch (Text("type"))
            {
                case "created":
                    return message.GetProperty("container").GetString();
                case "progress":
                    (Units, Bytes) = (Number("units"), Number("bytes"));
                    _current?.Advance(Units, Bytes);
                    break;
                case "start":
                    var (kind, name) = (Text("kind"), Text("name"));
                    _current = _items.Find(item => item.Is(kind, name));
                    if (_current is null)
                        _items.Add(_current = new ItemState(new MigrationItem(kind, name, null, null), null));
                    _current.Start(Units, Bytes);
                    break;
                case "item":
                    _current?.Finish(Number("units"), Number("bytes"), message.GetProperty("isCopied").GetBoolean());
                    _current = null;
                    break;
                case "problem":
                    ProblemCount++;
                    _current?.CountProblem();
                    if (_problems.Count < MaxProblems)
                        _problems.Add((Text("item"), Text("reason")));
                    break;
                case "note":
                    if (_notes.Count < MaxShown)
                        _notes.Add(Text("text"));
                    break;
                case "end":
                    _result = (Text("state"), Text("message"));
                    break;
            }

            return null;
        }
    }

    public void Stopping()
    {
        lock (_lock)
            _isStopping = true;
    }

    public void Fail(string message)
    {
        lock (_lock)
            _result = ("failed", message);
    }

    /// <summary>The process is gone, and the next copy can start. Usually it has said before how it went.</summary>
    public void Ended()
    {
        lock (_lock)
        {
            (State, _message) = _result ?? (_isStopping ? ("stopped", "") : ("failed", "The migration tool ended unexpectedly. The log of the server says more."));
            _ended = DateTimeOffset.UtcNow;
        }
    }

    public object Describe()
    {
        lock (_lock)
        {
            return new
            {
                state = State == Running && _isStopping ? "stopping" : State,
                isCheck = _input.Items is null,
                message = _message,
                source = Source,
                store = _input.Store,
                overwrite = _input.Overwrite,
                queueMessages = _input.QueueMessages,
                dataLake = _input.DataLake,
                started = _started,
                ended = _ended,
                units = Units,
                bytes = Bytes,
                items = _items.Select(item => item.Describe()).ToArray(),
                problemCount = ProblemCount,
                problems = _problems.Take(MaxShown).Select(problem => new { item = problem.Item, reason = problem.Reason }).ToArray(),
                notes = _notes.ToArray()
            };
        }
    }

    /// <summary>All problems as a text file.</summary>
    public string ProblemList()
    {
        lock (_lock)
        {
            var text = new StringBuilder();
            foreach (var (item, reason) in _problems)
                text.Append(item).Append('\t').AppendLine(reason);
            if (ProblemCount > _problems.Count)
                text.AppendLine(CultureInfo.InvariantCulture, $"{ProblemCount - _problems.Count} more are not listed.");
            return text.ToString();
        }
    }

    /// <param name="item">What it is, and where it goes. A check does not know where.</param>
    /// <param name="expected">How many things an earlier check has found in it. Null when there was none.</param>
    private sealed class ItemState(MigrationItem item, long? expected)
    {
        private string _state = "waiting";
        private long _unitsBefore;
        private long _bytesBefore;
        private long _units;
        private long _bytes;
        private int _problems;

        /// <summary>A copy that was stopped has not seen everything, so it passes on what it was told.</summary>
        public long? Total => item.To is null ? _units : expected;

        public bool Is(string kind, string name) => kind.Equals(item.Kind, StringComparison.Ordinal) && name.Equals(item.Name, StringComparison.Ordinal);

        public void Start(long units, long bytes) => (_state, _unitsBefore, _bytesBefore) = ("running", units, bytes);
        public void Advance(long units, long bytes) => (_units, _bytes) = (units - _unitsBefore, bytes - _bytesBefore);
        public void Finish(long units, long bytes, bool isCopied) => (_state, _units, _bytes) = (isCopied ? "done" : "failed", units, bytes);
        public void CountProblem() => _problems++;

        public object Describe() => new
        {
            kind = item.Kind, name = item.Name, to = item.To, bucket = item.Bucket, state = _state, units = _units, bytes = _bytes, expected, problems = _problems
        };
    }
}
