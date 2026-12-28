using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;

namespace StorageMigrator;

/// <summary>
/// Copies queues, and messages when asked to. Reading more than 32 messages is only possible by receiving them, so they
/// are hidden in the source for a while and shown again at the end. Their dequeue count goes up by one.
/// </summary>
internal sealed class QueueMigrator(QueueServiceClient source, QueueServiceClient target, MigrationReport report, MigrationOptions options)
{
    private const int MessagesPerCall = 32;

    // Long enough to copy one queue, short enough that messages come back by themselves when the migration is stopped.
    private static readonly TimeSpan HiddenFor = TimeSpan.FromMinutes(10);

    public async Task RunAsync()
    {
        await foreach (var queue in source.GetQueuesAsync(QueueTraits.Metadata))
        {
            if (options.Includes(queue.Name))
                await report.GuardAsync("queue " + queue.Name, () => CopyQueueAsync(queue));
        }
    }

    private async Task CopyQueueAsync(QueueItem item)
    {
        var from = source.GetQueueClient(item.Name);
        var to = target.GetQueueClient(item.Name);
        if (!options.DryRun && await to.CreateIfNotExistsAsync(item.Metadata) is not null)
        {
            // Policies come after the queue, so that it is there even when they cannot be read.
            await report.GuardAsync($"stored policies of queue {item.Name}", async () => await to.SetAccessPolicyAsync((await from.GetAccessPolicyAsync()).Value));
        }

        report.Count("queues");
        var expected = (await from.GetPropertiesAsync()).Value.ApproximateMessagesCount;
        if (expected == 0)
            return;
        if (!options.QueueMessages)
        {
            MigrationReport.Note($"queue {item.Name}: its messages, about {expected}, stay in the source. --queue-messages copies them");
            return;
        }

        if (options.DryRun)
        {
            report.Count("messages", expected);
            return;
        }

        if ((await to.GetPropertiesAsync()).Value.ApproximateMessagesCount > 0)
            throw new InvalidDataException($"{expected} messages were left out, because the target queue already has messages and copying again would duplicate them");
        await CopyMessagesAsync(from, to, expected);
    }

    private async Task CopyMessagesAsync(QueueClient from, QueueClient to, int expected)
    {
        var received = new List<QueueMessage>();
        try
        {
            while ((await from.ReceiveMessagesAsync(MessagesPerCall, HiddenFor)).Value is { Length: > 0 } messages)
            {
                received.AddRange(messages);
                foreach (var message in messages)
                {
                    // Messages that never expire carry a date in the year 9999.
                    var remaining = message.ExpiresOn is not { Year: < 9999 } expires ? TimeSpan.FromSeconds(-1) : expires - DateTimeOffset.UtcNow;
                    if (remaining > TimeSpan.Zero && remaining < TimeSpan.FromSeconds(1))
                        remaining = TimeSpan.FromSeconds(1);
                    await to.SendMessageAsync(message.Body, timeToLive: remaining);
                    report.Count("messages");
                }
            }
        }
        finally
        {
            foreach (var message in received)
                await from.UpdateMessageAsync(message.MessageId, message.PopReceipt, message.Body, TimeSpan.Zero);
        }

        if (received.Count < expected)
            throw new InvalidDataException($"{expected - received.Count} messages are hidden in the source, because a consumer is working on them");
    }
}
