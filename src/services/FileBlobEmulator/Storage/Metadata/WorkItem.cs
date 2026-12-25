namespace FileBlobEmulator.Storage.Metadata;

/// <summary>A change that waits for the writer, and the task of the request that waits for the change.</summary>
internal abstract class WorkItem
{
    /// <summary>
    /// Runs the change in a savepoint and remembers its result or its exception. Throws only when the whole
    /// transaction has to be given up.
    /// </summary>
    public abstract void Run(WriteDb db);

    /// <summary>The transaction is committed.</summary>
    public abstract void Complete();

    /// <summary>The transaction is not committed, or it is unknown whether it is.</summary>
    public abstract void Fail(Exception exception);
}

internal sealed class WorkItem<T>(Func<WriteDb, T> change) : WorkItem
{
    private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private T? _result;
    private Exception? _failure;

    public Task<T> Task => _completion.Task;

    public override void Run(WriteDb db)
    {
        _failure = null;
        try
        {
            db.RunInSavepoint(() => _result = change(db));
        }
        catch (Exception ex) when (ex is not TransactionLostException)
        {
            _failure = ex;
        }
    }

    public override void Complete()
    {
        if (_failure is null)
            _completion.SetResult(_result!);
        else
            _completion.SetException(_failure);
    }

    // A change that was refused by a check stays refused, whatever happened to the others.
    public override void Fail(Exception exception) => _completion.SetException(_failure ?? exception);
}
