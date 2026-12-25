using System.Collections.Concurrent;
using Azure;

namespace AzuriteImporter;

/// <summary>Counts what was copied and names everything that was not.</summary>
internal sealed class ImportReport
{
    private const int MaxReasonLength = 160;

    private readonly ConcurrentDictionary<string, int> _copied = new(StringComparer.Ordinal);
    private int _problems;

    public bool IsComplete => _problems == 0;

    public void Copied(string kind) => _copied.AddOrUpdate(kind, 1, (_, count) => count + 1);

    public void Problem(string item, string reason)
    {
        Interlocked.Increment(ref _problems);
        Console.WriteLine($"NOT COPIED  {item}: {reason}");
    }

    /// <summary>Runs the copy of one item. A failure is reported and does not stop the others.</summary>
    public async Task GuardAsync(string item, Func<Task> copy)
    {
        try
        {
            await copy();
        }
        catch (Exception ex) when (ex is RequestFailedException or AggregateException or IOException or InvalidDataException or ArgumentException or FormatException)
        {
            var failure = ex as RequestFailedException;
            Problem(item, failure is null ? FirstLine(ex.Message) : $"{failure.Status} {failure.ErrorCode} {FirstLine(failure.Message)}");
        }
    }

    public void WriteSummary()
    {
        foreach (var (kind, count) in _copied.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            Console.WriteLine($"{kind}: {count}");
        Console.WriteLine($"not copied: {_problems}");
    }

    // The client repeats the reason once per attempt, which adds nothing.
    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length <= MaxReasonLength ? line : line[..MaxReasonLength] + "...";
    }
}
