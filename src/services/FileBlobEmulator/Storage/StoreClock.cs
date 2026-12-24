namespace FileBlobEmulator.Storage;

/// <summary>
/// Gives out times that never repeat, even when two changes happen in the same tick. ETags are made from them. The
/// last one is stored with every transaction, so the next start continues after it even if the system clock went back.
/// </summary>
public sealed class StoreClock
{
    private long _last;

    /// <summary>The highest tick given out so far.</summary>
    internal long Last => Interlocked.Read(ref _last);

    public long NextTick()
    {
        long previous, next;
        do
        {
            previous = Interlocked.Read(ref _last);
            next = Math.Max(previous + 1, DateTime.UtcNow.Ticks);
        } while (Interlocked.CompareExchange(ref _last, next, previous) != previous);

        return next;
    }

    /// <summary>Continues after a tick that an earlier server gave out.</summary>
    internal void ContinueAfter(long tick)
    {
        long previous;
        do
        {
            previous = Interlocked.Read(ref _last);
        } while (previous < tick && Interlocked.CompareExchange(ref _last, tick, previous) != previous);
    }
}
