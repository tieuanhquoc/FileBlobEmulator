using System.Data.Common;
using FileBlobEmulator.Auth;
using FileBlobEmulator.Blob;
using FileBlobEmulator.Http;
using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Queue;

internal sealed record QueueRow(long Id, ResourceKey Key, Dictionary<string, string> Metadata, List<AccessPolicy> Policies)
{
    public const string Columns = "id, name, metadata, acl";

    public string Name => Key.Name;

    public static QueueRow Map(DbDataReader row) =>
        new(row.GetInt64(0), ResourceKey.Load(KeyCodec.Read(row, 1)), Json.Map(row.GetString(2)), AccessPolicies.Load(row.GetString(3)));
}

internal sealed record MessageRow(
    long Sequence, string Id, DateTimeOffset Inserted, DateTimeOffset Expires, DateTimeOffset Visible, string PopReceipt, long DequeueCount, string Text)
{
    public const string Columns = "sequence, id, inserted, expires, visible, pop_receipt, dequeue_count, text";

    public static MessageRow Map(DbDataReader row) => new(row.GetInt64(0), KeyCodec.Read(row, 1), Json.Time(row, 2), Json.Time(row, 3),
        Json.Time(row, 4), row.GetString(5), row.GetInt64(6), row.GetString(7));
}

/// <summary>SQL for queues and messages.</summary>
internal static class QueueRepository
{
    public static QueueRow? FindQueue(this Db db, ResourceKey key) =>
        db.First($"SELECT {QueueRow.Columns} FROM queues WHERE name = ?1", QueueRow.Map, db.Key(key.Stored));

    public static QueueRow GetQueue(this Db db, ResourceKey key) => db.FindQueue(key) ??
        throw new StorageException(404, "QueueNotFound", "The specified queue does not exist.");

    /// <summary>Queues of a store after a name in listing order, at most <paramref name="count"/>.</summary>
    /// <param name="db">Any connection.</param>
    /// <param name="store">The store.</param>
    /// <param name="prefix">What the names start with.</param>
    /// <param name="marker">The last name of the page before.</param>
    /// <param name="count">Most rows to return.</param>
    /// <param name="isVisible">Whether the caller may see a queue of this name. The others do not count.</param>
    public static List<QueueRow> QueuesAfter(this Db db, StoreScope store, string prefix, string marker, int count, Func<string, bool> isVisible) =>
        KeyOrder.Pages<QueueRow>((last, size) => db.Query(
                $"SELECT {QueueRow.Columns} FROM queues WHERE name >= ?1 AND name > ?2 ORDER BY name LIMIT ?3",
                QueueRow.Map, db.Key(store.Prefix + prefix), db.Key(last?.Key.Stored ?? store.Prefix + marker), (long)size), Math.Min(count, KeyOrder.PageSize))
            .TakeWhile(row => row.Key.Stored.StartsWith(store.Prefix + prefix, StringComparison.Ordinal))
            .Where(row => row.Key.Store == store && isVisible(row.Name)).Take(count).ToList();

    public static void InsertQueue(this WriteDb db, ResourceKey key, Dictionary<string, string> metadata)
    {
        db.RequireStore(key.Store);
        db.Execute("INSERT INTO queues(name, metadata, acl) VALUES(?1, ?2, ?3)", db.Key(key.Stored), Json.Save(metadata), AccessPolicies.Empty);
    }

    public static void SaveQueue(this WriteDb db, QueueRow row) => db.Execute(
        "UPDATE queues SET metadata = ?2, acl = ?3 WHERE id = ?1", row.Id, Json.Save(row.Metadata), AccessPolicies.Save(row.Policies));

    public static void DeleteQueue(this WriteDb db, long id)
    {
        db.ClearMessages(id);
        db.Execute("DELETE FROM queues WHERE id = ?1", id);
    }

    public static void ClearMessages(this WriteDb db, long queueId) => db.Execute("DELETE FROM messages WHERE queue_id = ?1", queueId);

    public static long CountMessages(this Db db, long queueId, DateTimeOffset now) =>
        db.Scalar<long>("SELECT COUNT(*) FROM messages WHERE queue_id = ?1 AND expires > ?2", queueId, now.Ticks);

    /// <summary>Messages in the order they become visible. New messages are visible from their insertion on, so this is first in, first out.</summary>
    public static List<MessageRow> VisibleMessages(this Db db, long queueId, DateTimeOffset now, int count) => db.Query(
        $"SELECT {MessageRow.Columns} FROM messages WHERE queue_id = ?1 AND visible <= ?2 AND expires > ?2 ORDER BY visible, sequence LIMIT ?3",
        MessageRow.Map, queueId, now.Ticks, (long)count);

    public static void DeleteExpiredMessages(this WriteDb db, long queueId, DateTimeOffset now) =>
        db.Execute("DELETE FROM messages WHERE queue_id = ?1 AND expires <= ?2", queueId, now.Ticks);

    public static void InsertMessage(this WriteDb db, long queueId, MessageRow row) => db.Execute(
        "INSERT INTO messages(queue_id, id, inserted, expires, visible, pop_receipt, dequeue_count, text) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)",
        queueId, db.Key(row.Id), row.Inserted.Ticks, row.Expires.Ticks, row.Visible.Ticks, row.PopReceipt, row.DequeueCount, row.Text);

    public static void SaveMessage(this WriteDb db, MessageRow row) => db.Execute(
        "UPDATE messages SET visible = ?2, pop_receipt = ?3, dequeue_count = ?4, text = ?5 WHERE sequence = ?1",
        row.Sequence, row.Visible.Ticks, row.PopReceipt, row.DequeueCount, row.Text);

    public static void DeleteMessage(this WriteDb db, MessageRow row) => db.Execute("DELETE FROM messages WHERE sequence = ?1", row.Sequence);

    /// <summary>A message, provided the caller holds its current receipt.</summary>
    public static MessageRow GetMessage(this Db db, long queueId, string id, string popReceipt, DateTimeOffset now)
    {
        var message = db.First($"SELECT {MessageRow.Columns} FROM messages WHERE queue_id = ?1 AND id = ?2 AND expires > ?3",
            MessageRow.Map, queueId, db.Key(id), now.Ticks) ?? throw new StorageException(404, "MessageNotFound", "The specified message does not exist.");
        return message.PopReceipt.Equals(popReceipt, StringComparison.Ordinal)
            ? message
            : throw new StorageException(400, "PopReceiptMismatch", "The specified pop receipt did not match the pop receipt for a dequeued message.");
    }
}
