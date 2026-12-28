using System.Collections.Concurrent;
using Amazon.Runtime;
using Azure;

namespace StorageMigrator;

/// <summary>Counts what was copied and names everything that was not. Everything that the tool says goes through here.</summary>
/// <param name="stopped">Ends the migration. What is being copied at that moment is finished where possible.</param>
internal class MigrationReport(CancellationToken stopped = default)
{
    private const int MaxReasonLength = 200;

    // The first words of the counts that stand for single things, in contrast to containers or bytes.
    private static readonly string[] Units = ["blobs", "messages", "entities", "files"];

    private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
    private long _units;
    private long _bytes;
    private int _problems;

    public CancellationToken Stopped => stopped;
    public bool IsComplete => _problems == 0;

    /// <summary>Blobs, messages, entities and files that are done, also when there was nothing to do.</summary>
    protected long DoneUnits => Interlocked.Read(ref _units);

    protected long DoneBytes => Interlocked.Read(ref _bytes);

    public void Count(string kind, long number = 1)
    {
        _counts.AddOrUpdate(kind, number, (_, count) => count + number);
        if (kind is "bytes")
            Interlocked.Add(ref _bytes, number);
        else if (Units.Contains(kind.Split(' ')[0], StringComparer.Ordinal))
            Interlocked.Add(ref _units, number);
    }

    public void Problem(string item, string reason)
    {
        Interlocked.Increment(ref _problems);
        ShowProblem(item, reason);
    }

    /// <summary>Something to know that is not a failure.</summary>
    public virtual void Note(string text) => Console.WriteLine("NOTE  " + text);

    /// <summary>Copies a container, bucket, queue, table or share. They are copied one after the other.</summary>
    /// <param name="kind">What it is.</param>
    /// <param name="label">How the source calls it, such as "bucket".</param>
    /// <param name="name">Its name in the source.</param>
    /// <param name="copy">Copies it.</param>
    public virtual Task CopyItemAsync(ItemKind kind, string label, string name, Func<Task> copy)
    {
        Console.WriteLine($"{label} {name}");
        return GuardAsync($"{label} {name}", copy);
    }

    /// <summary>Runs the copy of one thing. A failure is reported and does not stop the others.</summary>
    public async Task<bool> GuardAsync(string item, Func<Task> copy)
    {
        stopped.ThrowIfCancellationRequested();
        try
        {
            await copy();
            return true;
        }
        // Of every type, because the clients throw more than they document, for example for a reply that is no XML.
        // Whatever fails after the stop may have failed because of it, and says nothing about the source.
        catch (Exception ex) when (!stopped.IsCancellationRequested)
        {
            Problem(item, Describe(ex));
            return false;
        }
    }

    /// <summary>For every loop that copies several things at once.</summary>
    public ParallelOptions AtOnce(int count) => new() { MaxDegreeOfParallelism = count, CancellationToken = stopped };

    public static string Describe(Exception ex) => ex switch
    {
        RequestFailedException { Status: > 0 } failure => $"{failure.Status} {failure.ErrorCode} {FirstLine(failure.Message)}",
        AmazonServiceException failure => $"{(int)failure.StatusCode} {failure.ErrorCode} {FirstLine(failure.Message)}",
        // One for every attempt.
        AggregateException { InnerExceptions: [.., var last] } => Describe(last),
        _ => FirstLine(ex.Message)
    };

    public virtual void WriteSummary()
    {
        foreach (var (kind, count) in _counts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            Console.WriteLine($"{kind}: {count}");
        Console.WriteLine($"not copied: {_problems}");
    }

    protected virtual void ShowProblem(string item, string reason) => Console.WriteLine($"NOT COPIED  {item}: {Shorten(reason)}");

    /// <summary>Not used for a server, which first has to take keys out of the text. It would not find half a key.</summary>
    public static string Shorten(string text) => text.Length <= MaxReasonLength ? text : text[..MaxReasonLength] + "...";

    // The client repeats the reason once per attempt, which adds nothing.
    private static string FirstLine(string text) => text.Split('\n')[0].Trim();
}
