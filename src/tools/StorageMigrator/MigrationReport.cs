using System.Collections.Concurrent;
using Amazon.Runtime;
using Azure;

namespace StorageMigrator;

/// <summary>Counts what was copied and names everything that was not.</summary>
internal sealed class MigrationReport
{
    private const int MaxReasonLength = 200;

    private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
    private int _problems;

    public bool IsComplete => _problems == 0;

    public void Count(string kind, long number = 1) => _counts.AddOrUpdate(kind, number, (_, count) => count + number);

    public void Problem(string item, string reason)
    {
        Interlocked.Increment(ref _problems);
        Console.WriteLine($"NOT COPIED  {item}: {reason}");
    }

    /// <summary>Something to know that is not a failure.</summary>
    public static void Note(string text) => Console.WriteLine("NOTE  " + text);

    /// <summary>Runs the copy of one item. A failure is reported and does not stop the others.</summary>
    public async Task<bool> GuardAsync(string item, Func<Task> copy)
    {
        try
        {
            await copy();
            return true;
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            Problem(item, Describe(ex));
            return false;
        }
    }

    /// <summary>Failures of one item or service, in contrast to mistakes in this program.</summary>
    public static bool IsFailure(Exception ex) => ex is RequestFailedException or AmazonServiceException or AmazonClientException or AggregateException
        or IOException or HttpRequestException or InvalidDataException or ArgumentException or FormatException or TaskCanceledException;

    public static string Describe(Exception ex) => ex switch
    {
        RequestFailedException { Status: > 0 } failure => $"{failure.Status} {failure.ErrorCode} {FirstLine(failure.Message)}",
        AmazonServiceException failure => $"{(int)failure.StatusCode} {failure.ErrorCode} {FirstLine(failure.Message)}",
        _ => FirstLine(ex.Message)
    };

    public void WriteSummary()
    {
        foreach (var (kind, count) in _counts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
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
