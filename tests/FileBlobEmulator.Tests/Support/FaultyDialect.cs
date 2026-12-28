using System.Data.Common;
using FileBlobEmulator.Storage.Content;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Tests.Support;

/// <summary>What a driver throws although its documentation does not say so.</summary>
public sealed class UndocumentedException() : Exception("A driver did something unexpected.");

/// <summary>A real database whose driver fails on demand in a way that nobody can list in advance.</summary>
public sealed class FaultyDialect(SqlDialect inner) : SqlDialect
{
    private int _connects;
    private int _commits;
    private int _readTransactions;
    private int _undos;

    /// <summary>How many of the next calls fail.</summary>
    public void FailNext(int connects = 0, int commits = 0, int readTransactions = 0, int undos = 0) =>
        (_connects, _commits, _readTransactions, _undos) = (connects, commits, readTransactions, undos);

    public override bool IsRemote => inner.IsRemote;
    public override string Description => inner.Description;
    public override KeyCodec Names => inner.Names;
    public override KeyCodec EntityKeys => inner.EntityKeys;
    public override string? BeginWrite => inner.BeginWrite;
    public override string Commit => FailOr(ref _commits, inner.Commit);
    public override string Rollback => inner.Rollback;
    public override string Savepoint => inner.Savepoint;
    public override string RollbackToSavepoint => FailOr(ref _undos, inner.RollbackToSavepoint);
    public override string? ReleaseSavepoint => inner.ReleaseSavepoint;

    public override DbConnection Connect(bool forWriting) => inner.Connect(FailOr(ref _connects, forWriting));
    public override void BeginRead(DbConnection connection) => inner.BeginRead(FailOr(ref _readTransactions, connection));
    public override DatabaseState Inspect() => inner.Inspect();
    // PrepareSchema of the inner dialect uses its own.
    protected override IReadOnlyDictionary<string, string> TypeNames => throw new NotSupportedException();
    public override void PrepareSchema(long version, S3Options? content) => inner.PrepareSchema(version, content);
    public override string ReturningId(string insert) => inner.ReturningId(insert);
    public override DbParameter Parameter(int number, object? value) => inner.Parameter(number, value);
    protected override string Rewrite(string sql) => inner.Translate(sql);

    private static T FailOr<T>(ref int remaining, T value) => Interlocked.Decrement(ref remaining) >= 0 ? throw new UndocumentedException() : value;
}
