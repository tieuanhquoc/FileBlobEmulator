using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;

namespace StorageMigrator;

/// <summary>
/// Copies queues, and messages when asked to. Reading more than 32 messages is only possible by receiving them, so they
/// are hidden in the source for a while and shown again at the end. Their dequeue count goes up by one.
/// </summary>
internal sealed class QueueMigrator(QueueServiceClient source, QueueServiceClient target, MigrationReport report, Journal journal, MigrationOptions options)
{
    private const int MessagesPerCall = 32;

    // Long enough to copy one queue, short enough that messages come back by themselves when the migration is stopped.
    private static readonly TimeSpan HiddenFor = TimeSpan.FromMinutes(10);

    public async Task RunAsync()
    {
        await foreach (var queue in source.GetQueuesAsync(QueueTraits.Metadata))
        {
            if (options.Selection.Find(ItemKind.Queue, queue.Name) is { } destination)
                await report.CopyItemAsync(ItemKind.Queue, "queue", queue.Name, () => CopyQueueAsync(queue, destination));
        }
    }

    private async Task CopyQueueAsync(QueueItem item, Destination destination)
    {
        var from = source.GetQueueClient(item.Name);
        var to = target.GetQueueClient(destination.Name);
        if (!options.DryRun)
            await CopySettingsAsync(from, to, item.Metadata, destination.KeyFrom(item.Name));

        report.Count("queues");
        var expected = (await from.GetPropertiesAsync()).Value.ApproximateMessagesCount;
        if (expected == 0)
            return;
        if (!options.QueueMessages)
        {
            report.Note($"queue {item.Name}: its messages, about {expected}, stay in the source. {options.Advice.CopyMessages}");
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

    /// <summary>Creates the queue, or compares the one that is there.</summary>
    private async Task CopySettingsAsync(QueueClient from, QueueClient to, IDictionary<string, string> metadata, string place)
    {
        var settings = new Settings(journal, options);
        async Task<string> MetadataAsync() => Settings.Describe((await to.GetPropertiesAsync()).Value.Metadata);
        async Task<string> PoliciesAsync() => Describe((await to.GetAccessPolicyAsync()).Value);
        if (await to.CreateIfNotExistsAsync(metadata) is not null)
        {
            await settings.OwnAsync("metadata of queue " + place, MetadataAsync);
            await settings.OwnAsync("policies of queue " + place, PoliciesAsync);
        }

        await report.GuardAsync($"metadata of queue {from.Name}", () =>
            settings.CopyAsync("metadata of queue " + place, Settings.Describe(metadata), MetadataAsync, () => to.SetMetadataAsync(metadata)));
        await report.GuardAsync($"stored policies of queue {from.Name}", async () =>
        {
            var policies = (await from.GetAccessPolicyAsync()).Value.ToList();
            await settings.CopyAsync("policies of queue " + place, Describe(policies), PoliciesAsync, () => to.SetAccessPolicyAsync(policies));
        });

        static string Describe(IEnumerable<QueueSignedIdentifier> policies) => Settings.Describe(policies.Select(policy =>
            (policy.Id, policy.AccessPolicy?.StartsOn, policy.AccessPolicy?.ExpiresOn, policy.AccessPolicy?.Permissions)));
    }

    private async Task CopyMessagesAsync(QueueClient from, QueueClient to, int expected)
    {
        // Those of a long queue come back before its end is reached, and are received again.
        var received = new Dictionary<string, QueueMessage>(StringComparer.Ordinal);
        try
        {
            while ((await from.ReceiveMessagesAsync(MessagesPerCall, HiddenFor)).Value is { Length: > 0 } messages)
            {
                // First all of them, so that they are shown again whatever happens to one.
                var added = messages.Where(message => !received.ContainsKey(message.MessageId)).ToList();
                foreach (var message in messages)
                    received[message.MessageId] = message;
                foreach (var message in added)
                {
                    report.Stopped.ThrowIfCancellationRequested();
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
            foreach (var message in received.Values)
                await from.UpdateMessageAsync(message.MessageId, message.PopReceipt, message.Body, TimeSpan.Zero);
        }

        if (received.Count < expected)
            throw new InvalidDataException($"{expected - received.Count} messages are hidden in the source, because a consumer is working on them");
    }
}
