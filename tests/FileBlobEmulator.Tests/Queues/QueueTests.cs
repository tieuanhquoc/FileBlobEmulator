using System.Collections.Concurrent;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Azure.Storage.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Queues;

[Collection(StorageCollection.Name)]
public sealed class QueueTests(StorageFixture storage)
{
    private readonly QueueServiceClient _service = new(storage.QueueEndpoint, storage.Credential, Options());

    [Fact]
    public async Task Queue_lifecycle()
    {
        var queue = _service.GetQueueClient("life-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(201, (await queue.CreateAsync(new Dictionary<string, string> { ["a"] = "1" })).Status);
        Assert.Equal(204, (await queue.CreateAsync(new Dictionary<string, string> { ["a"] = "1" })).Status);
        await Expect.ErrorAsync(409, "QueueAlreadyExists", () => queue.CreateAsync(new Dictionary<string, string> { ["a"] = "2" }));
        await queue.SetMetadataAsync(new Dictionary<string, string> { ["b"] = "3" });
        await queue.SendMessageAsync("x");
        var properties = (await queue.GetPropertiesAsync()).Value;
        Assert.Equal(("3", 1), (properties.Metadata["b"], properties.ApproximateMessagesCount));
        Assert.Contains(await _service.GetQueuesAsync(prefix: "life-").ToListAsync(), item => item.Name == queue.Name);
        await queue.DeleteAsync();
        await Expect.ErrorAsync(404, "QueueNotFound", () => queue.SendMessageAsync("x"));
        await Expect.ErrorAsync(400, "InvalidResourceName", () => _service.GetQueueClient("Bad_Name").CreateAsync());
    }

    [Fact]
    public async Task Queues_are_listed_in_pages()
    {
        var prefix = "page" + Guid.NewGuid().ToString("N")[..8];
        for (var index = 0; index < 5; index++)
            await _service.CreateQueueAsync($"{prefix}-{index}");
        var pages = await _service.GetQueuesAsync(prefix: prefix).AsPages(pageSizeHint: 2).ToListAsync();
        Assert.Equal([2, 2, 1], pages.Select(page => page.Values.Count));
        Assert.Equal(Enumerable.Range(0, 5).Select(index => $"{prefix}-{index}"), pages.SelectMany(page => page.Values).Select(item => item.Name));
    }

    [Fact]
    public async Task Messages_are_received_once_and_reappear()
    {
        var queue = await NewQueueAsync();
        string[] texts = ["first <&> \r\n line", "  spaces  ", "tiếng Việt 😀"];
        foreach (var text in texts)
            await queue.SendMessageAsync(text);
        Assert.Equal(texts.Select(Normal), (await queue.PeekMessagesAsync(10)).Value.Select(message => Normal(message.Body.ToString())));

        var received = (await queue.ReceiveMessagesAsync(2, TimeSpan.FromSeconds(1))).Value;
        Assert.Equal(texts[..2].Select(Normal), received.Select(message => Normal(message.Body.ToString())));
        Assert.All(received, message => Assert.Equal(1, message.DequeueCount));
        Assert.Single((await queue.ReceiveMessagesAsync(10)).Value);
        Assert.Empty((await queue.ReceiveMessagesAsync(10)).Value);

        await queue.DeleteMessageAsync(received[0].MessageId, received[0].PopReceipt);
        await Expect.ErrorAsync(404, "MessageNotFound", () => queue.DeleteMessageAsync(received[0].MessageId, received[0].PopReceipt));
        await Task.Delay(1200);
        var again = (await queue.ReceiveMessagesAsync(10)).Value.Single();
        Assert.Equal((received[1].MessageId, 2), (again.MessageId, (int)again.DequeueCount));
        await Expect.ErrorAsync(400, "PopReceiptMismatch", () => queue.DeleteMessageAsync(received[1].MessageId, received[1].PopReceipt));

        // XML turns a carriage return and line feed into a line feed, on the real service as well.
        static string Normal(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_delay_expiry_and_limits()
    {
        var queue = await NewQueueAsync();
        var sent = (await queue.SendMessageAsync("old", visibilityTimeout: TimeSpan.FromSeconds(60))).Value;
        Assert.Empty((await queue.ReceiveMessagesAsync()).Value);
        var updated = (await queue.UpdateMessageAsync(sent.MessageId, sent.PopReceipt, "new", TimeSpan.Zero)).Value;
        Assert.NotEqual(sent.PopReceipt, updated.PopReceipt);
        Assert.Equal("new", (await queue.ReceiveMessagesAsync()).Value.Single().Body.ToString());

        await queue.SendMessageAsync("short", timeToLive: TimeSpan.FromSeconds(1));
        await queue.SendMessageAsync("endless", timeToLive: TimeSpan.FromSeconds(-1));
        await Task.Delay(1200);
        Assert.Equal("endless", (await queue.ReceiveMessagesAsync(10)).Value.Single().Body.ToString());
        await queue.SendMessageAsync(new string('x', 65_536));
        await Expect.ErrorAsync(413, "RequestBodyTooLarge", () => queue.SendMessageAsync(new string('x', 65_537)));
        await Expect.ErrorAsync(400, "OutOfRangeQueryParameterValue", () => queue.ReceiveMessagesAsync(33));
        await queue.ClearMessagesAsync();
        Assert.Equal(0, (await queue.GetPropertiesAsync()).Value.ApproximateMessagesCount);
    }

    [Fact]
    public async Task Parallel_consumers_never_get_the_same_message()
    {
        var queue = await NewQueueAsync();
        await Task.WhenAll(Enumerable.Range(0, 200).Select(index => queue.SendMessageAsync($"{index}")));
        var seen = new ConcurrentBag<string>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            while ((await queue.ReceiveMessagesAsync(5)).Value is { Length: > 0 } messages)
            {
                foreach (var message in messages)
                {
                    seen.Add(message.Body.ToString());
                    await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt);
                }
            }
        })));
        Assert.Equal(Enumerable.Range(0, 200).Select(index => $"{index}").Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Sas_and_stored_policies()
    {
        var queue = await NewQueueAsync();
        var sender = new QueueClient(queue.GenerateSasUri(QueueSasPermissions.Add, DateTimeOffset.UtcNow.AddHours(1)), Options());
        await sender.SendMessageAsync("x");
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => sender.ReceiveMessagesAsync());
        await queue.SetAccessPolicyAsync([new QueueSignedIdentifier { Id = "p", AccessPolicy = new QueueAccessPolicy { ExpiresOn = DateTimeOffset.UtcNow.AddHours(1), Permissions = "rp" } }]);
        Assert.Equal("rp", (await queue.GetAccessPolicyAsync()).Value.Single().AccessPolicy.Permissions);
        var reader = new QueueClient(queue.GenerateSasUri(new QueueSasBuilder { QueueName = queue.Name, Identifier = "p" }), Options());
        Assert.Single((await reader.PeekMessagesAsync()).Value);
        Assert.Single((await reader.ReceiveMessagesAsync()).Value);
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => reader.SendMessageAsync("y"));
        Assert.NotNull((await _service.GetPropertiesAsync()).Value);
    }

    private async Task<QueueClient> NewQueueAsync() => (await _service.CreateQueueAsync("test-" + Guid.NewGuid().ToString("N"))).Value;

    private static QueueClientOptions Options() => ClientDefaults.Apply(new QueueClientOptions());
}
