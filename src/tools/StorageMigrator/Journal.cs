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
    // Stands in place of the ETag while an item is being written, so that the rest of an interrupted run is known as its own.
    private const string Writing = "*";

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly StreamWriter? _file;
    private readonly Lock _lock = new();

    /// <param name="path">Created when it does not exist.</param>
    /// <param name="pair">Source and target. A journal is only valid for one pair.</param>
    /// <param name="isReadOnly">For a dry run, which writes nothing.</param>
    public Journal(string path, string pair, bool isReadOnly)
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
    /// <param name="target">ETag of the item in the target, or null when it is missing there.</param>
    public Decision Decide(string key, string source, string? target)
    {
        lock (_lock)
        {
            _seen.Add(key);
            if (target is null)
                return Decision.Copy;
            if (!_entries.TryGetValue(key, out var entry))
                return Decision.Compare;
            if (entry.Target is Writing)
                return Decision.Copy;
            if (!entry.Target.Equals(target, StringComparison.Ordinal))
                return Decision.Compare;
            return entry.Source.Equals(source, StringComparison.Ordinal) ? Decision.Unchanged : Decision.Copy;
        }
    }

    /// <summary>Has to be called before the target is changed.</summary>
    public void Begin(string key) => Write(new Entry(key, "", Writing));

    public void Finish(string key, string source, string target) => Write(new Entry(key, source, target));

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
        lock (_lock)
        {
            _entries[entry.Key] = entry;
            _file!.WriteLine(JsonSerializer.Serialize(entry));
        }
    }

    private sealed record Entry(string Key, string Source, string Target);
}
