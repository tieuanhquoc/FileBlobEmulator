using System.Data.Common;
using System.Diagnostics;

namespace FileBlobEmulator.Storage.Metadata;

/// <summary>Another server has taken over the database. This one must not write any more.</summary>
internal sealed class LeaseLostException() : Exception("Another server has taken over the metadata database. This server stops writing.");

/// <summary>
/// The right to write, kept in the single row of the table writer. Every transaction ends with a change of that row
/// that succeeds only while the epoch is still ours. The row also names the last transaction, which is how the server
/// finds out whether a commit took effect when the connection broke before the answer arrived.
/// </summary>
internal sealed class WriterLease(SqlDialect dialect, StoreClock clock, ILogger logger)
{
    // A running server changes the row at least every MetadataWriter.IdleInterval, so this covers three changes.
    private static readonly TimeSpan WatchTime = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan ResolveTime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private long _epoch;

    /// <summary>
    /// Takes over the right to write. A row that a server left behind without stopping is watched first, so that a
    /// second server is refused while the first one is running.
    /// </summary>
    public void Acquire(WriteDb db)
    {
        var seen = Read(db);
        // The lock on the data directory already keeps a second server away from a local file.
        if (dialect.IsRemote && seen.Batch.Length > 0)
        {
            logger.LogInformation("The last server did not stop cleanly, checking for {Seconds} s that it is gone", WatchTime.TotalSeconds);
            for (var watch = Stopwatch.StartNew(); watch.Elapsed < WatchTime;)
            {
                Thread.Sleep(RetryDelay);
                if (Read(db) != seen)
                    throw InUse();
            }
        }

        var marker = NewMarker();
        db.Begin();
        db.Execute("UPDATE writer SET epoch = ?1, batch = ?2 WHERE id = 1 AND epoch = ?3 AND batch = ?4",
            seen.Epoch + 1, marker, seen.Epoch, seen.Batch);
        if (!Has(db, seen.Epoch + 1, marker))
        {
            db.Rollback();
            throw InUse();
        }

        db.Commit();
        _epoch = seen.Epoch + 1;
        clock.ContinueAfter(seen.LastTick);
    }

    /// <summary>
    /// Runs work that can take longer than <see cref="WatchTime"/> while there is no <see cref="MetadataWriter"/> yet.
    /// Without these signs of life, another server would take this one for dead and write at the same time.
    /// </summary>
    public void HoldDuring(Action work)
    {
        using var done = new ManualResetEventSlim();
        var signs = new Thread(() => SignUntil(done)) { IsBackground = true, Name = "Writer lease" };
        signs.Start();
        try
        {
            work();
        }
        finally
        {
            done.Set();
            signs.Join();
        }
    }

    private void SignUntil(ManualResetEventSlim done)
    {
        WriteDb? db = null;
        while (!done.Wait(MetadataWriter.IdleInterval))
        {
            try
            {
                db ??= new WriteDb(dialect.Connect(forWriting: true), dialect);
                db.Begin();
                Stamp(db, NewMarker());
                db.Commit();
            }
            catch (LeaseLostException)
            {
                // Release fails for the same reason, on the thread that can report it.
                break;
            }
            catch (Exception ex)
            {
                // The connection may be broken. An exception that leaves this thread would end the server.
                logger.LogWarning("Could not renew the right to write yet: {Message}", ex.Message);
                db?.Dispose();
                db = null;
            }
        }

        db?.Dispose();
    }

    public static string NewMarker() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// First statement of a transaction. It holds the row until the end, so nobody can take over while a long change
    /// is running, and a check after a broken connection waits until the old transaction is over.
    /// </summary>
    public static void Hold(WriteDb db) => db.Execute("UPDATE writer SET batch = batch WHERE id = 1");

    /// <summary>Last statement of a transaction.</summary>
    public void Stamp(WriteDb db, string marker)
    {
        db.Execute("UPDATE writer SET batch = ?1, last_tick = ?2 WHERE id = 1 AND epoch = ?3", marker, clock.Last, _epoch);
        if (!Has(db, _epoch, marker))
            throw new LeaseLostException();
    }

    /// <summary>
    /// Finds out whether the transaction with this marker was committed, after the attempt to commit it failed.
    /// Returns null when that cannot be known.
    /// </summary>
    public bool? WasCommitted(string marker)
    {
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < ResolveTime; Thread.Sleep(RetryDelay))
        {
            try
            {
                using var db = new WriteDb(dialect.Connect(forWriting: true), dialect);
                db.Begin();
                // Reading without the lock could miss a commit that the database is still working on.
                Hold(db);
                var row = Read(db);
                db.Rollback();
                // Another server overwrote the marker, so it says nothing about our transaction any more.
                return row.Epoch == _epoch ? row.Batch.Equals(marker, StringComparison.Ordinal) : null;
            }
            catch (Exception ex)
            {
                // Whatever it was, the outcome is still unknown. This runs on the writer thread, where an exception
                // that nobody catches would end the server.
                logger.LogWarning("Cannot check the last commit yet: {Message}", ex.Message);
            }
        }

        return null;
    }

    /// <summary>Tells the next server that it can start at once.</summary>
    public void Release(WriteDb db)
    {
        db.Begin();
        Stamp(db, "");
        db.Commit();
    }

    /// <summary>
    /// True when the update just before this took effect. Drivers count the rows of a statement in a batch differently,
    /// but nobody else can have written a marker that was just made up. It costs no round trip of its own.
    /// </summary>
    private static bool Has(WriteDb db, long epoch, string marker) =>
        db.Scalar<long>("SELECT COUNT(*) FROM writer WHERE id = 1 AND epoch = ?1 AND batch = ?2", epoch, marker) == 1;

    private static WriterRow Read(WriteDb db) =>
        db.First("SELECT epoch, batch, last_tick FROM writer WHERE id = 1",
            row => new WriterRow(row.GetInt64(0), row.GetString(1), row.GetInt64(2))) ??
        throw new StoreException("The table writer is empty. The metadata database is damaged. Nothing was changed.");

    private StoreException InUse() => new(
        $"{dialect.Description} is in use by another server. Two servers on one store would lose data. Nothing was changed.");

    private sealed record WriterRow(long Epoch, string Batch, long LastTick);
}
