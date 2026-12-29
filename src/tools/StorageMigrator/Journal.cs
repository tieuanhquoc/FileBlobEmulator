using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StorageMigrator;

/// <summary>What to do with an item.</summary>
internal enum Decision
{
    /// <summary>Neither side has changed since it was copied.</summary>
    Unchanged,

    /// <summary>It is missing in the target, or what is there was written by this tool and not changed since.</summary>
    Copy,

    /// <summary>The target has something that this tool did not write.</summary>
    Compare
}

/// <summary>
/// Remembers for each copied item what identified it on both sides, one JSON line each. A later run skips what did not
/// change, and can replace its own copies without touching what others wrote to the target.
/// </summary>
internal sealed class Journal : IDisposable
{
    /// <summary>
    /// Metadata of a blob or file in the target that is only half written, with a value that <see cref="Begin"/> gave
    /// out. It tells where a half copy came from. It does not tell that nobody has added something to it since, because
    /// many ways of writing keep the metadata.
    /// </summary>
    public const string Mark = "storage_migrator";

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly StreamWriter? _file;
    private readonly Lock _lock = new();

    /// <param name="path">A file, or a folder with a slash at its end, where each pair has a file of its own. Created when it does not exist.</param>
    /// <param name="pair">Source and target. A journal is only valid for one pair.</param>
    /// <param name="isReadOnly">For a dry run, which writes nothing.</param>
    public static Journal Open(string path, string pair, bool isReadOnly)
    {
        if (!Path.EndsInDirectorySeparator(path))
            return new Journal(path, pair, isReadOnly);
        if (!isReadOnly)
            Directory.CreateDirectory(path);
        return new Journal(Path.Combine(path, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pair)))[..32] + ".jsonl"), pair, isReadOnly);
    }

    private Journal(string path, string pair, bool isReadOnly)
    {
        var isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
        if (!isNew)
            Load(path, pair);
        if (isReadOnly)
            return;
        _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        // The last line can be incomplete when the computer stopped. An empty line keeps the next one apart from it.
        _file.WriteLine(isNew ? JsonSerializer.Serialize(pair) : "");
    }

    /// <param name="key">Identifies the item.</param>
    /// <param name="source">Changes when the item changes in the source.</param>
    /// <param name="target">Changes when anybody changes the item in the target. Null when it is missing there.</param>
    public Decision Decide(string key, string source, string? target)
    {
        lock (_lock)
        {
            _seen.Add(key);
            if (target is null)
                return Decision.Copy;
            if (!_entries.TryGetValue(key, out var entry))
                return Decision.Compare;
            if (!entry.Target.Equals(target, StringComparison.Ordinal))
                return Decision.Compare;
            return entry.Source.Equals(source, StringComparison.Ordinal) ? Decision.Unchanged : Decision.Copy;
        }
    }

    /// <summary>
    /// Whether a run has begun to write the item and did not come to the end. Before the rest of it is replaced, its
    /// content has to be compared too.
    /// </summary>
    /// <param name="key">Identifies the item.</param>
    /// <param name="mark">What the target has as <see cref="Mark"/>. Between two steps it can have none.</param>
    public bool IsHalfWritten(string key, string? mark)
    {
        lock (_lock)
            return _entries.TryGetValue(key, out var entry) && entry.Mark is not null && (mark is null || mark.Equals(entry.Mark, StringComparison.Ordinal));
    }

    /// <summary>
    /// Has to be called before an item is written in several steps. What was known about it stays, because the target
    /// may still have the last copy when nothing comes of this one.
    /// </summary>
    /// <returns>The value of <see cref="Mark"/> for the item until it is complete.</returns>
    public string Begin(string key)
    {
        lock (_lock)
        {
            var entry = _entries.GetValueOrDefault(key) ?? new Entry(key, "", "");
            // The target can still have the mark of a run that was interrupted, and this one may not get any further.
            if (entry.Mark is null)
                Write(entry = entry with { Mark = Guid.NewGuid().ToString("N") });
            return entry.Mark!;
        }
    }

    public void Finish(string key, string source, string target)
    {
        lock (_lock)
            Write(new Entry(key, source, target));
    }

    /// <summary>Says that the source still has an item which needs no copy of its own now.</summary>
    public void See(string key)
    {
        lock (_lock)
            _seen.Add(key);
    }

    /// <summary>Items under a prefix that were copied before and are not in the source any more.</summary>
    public List<string> Missing(string prefix)
    {
        lock (_lock)
            return [.. _entries.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && !_seen.Contains(key))];
    }

    public void Dispose() => _file?.Dispose();

    private void Load(string path, string pair)
    {
        var lines = File.ReadLines(path).GetEnumerator();
        using (lines)
        {
            if (!lines.MoveNext() || Read<string>(lines.Current) != pair)
                throw new FormatException($"The journal '{path}' belongs to another source or target. Name another file with --journal.");
            while (lines.MoveNext())
            {
                if (Read<Entry>(lines.Current) is { } entry)
                    _entries[entry.Key] = entry;
            }
        }
    }

    private static T? Read<T>(string line)
    {
        try
        {
            return line.Length == 0 ? default : JsonSerializer.Deserialize<T>(line);
        }
        catch (JsonException)
        {
            // Without its entry, an item is compared again.
            return default;
        }
    }

    private void Write(Entry entry)
    {
        _entries[entry.Key] = entry;
        _file!.WriteLine(JsonSerializer.Serialize(entry));
    }

    private sealed record Entry(string Key, string Source, string Target, string? Mark = null);
}
