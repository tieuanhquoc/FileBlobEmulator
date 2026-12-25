using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Azure.Data.Tables.Sas;
using FileBlobEmulator.Tests.Support;

namespace FileBlobEmulator.Tests.Tables;

[Collection(StorageCollection.Name)]
public sealed class TableTests(StorageFixture storage)
{
    private readonly TableServiceClient _service = new(storage.TableEndpoint, Credential, Options());

    private static TableSharedKeyCredential Credential => new(TestAccount.Name, TestAccount.Key);

    [Fact]
    public async Task Table_lifecycle_and_listing()
    {
        var prefix = "L" + Guid.NewGuid().ToString("N")[..10];
        for (var index = 0; index < 3; index++)
            await _service.CreateTableAsync($"{prefix}{index}");
        await Expect.ErrorAsync(409, "TableAlreadyExists", () => _service.CreateTableAsync(prefix + "0"));
        Assert.Equal(409, (await _service.CreateTableIfNotExistsAsync(prefix + "0"))?.GetRawResponse().Status ?? 409);
        var pages = await _service.QueryAsync($"TableName ge '{prefix}' and TableName lt '{prefix}z'", maxPerPage: 2).AsPages().ToListAsync();
        Assert.Equal([2, 1], pages.Select(page => page.Values.Count));
        await _service.DeleteTableAsync(prefix + "0");
        await Expect.ErrorAsync(404, "TableNotFound", () => _service.GetTableClient(prefix + "0").AddEntityAsync(new TableEntity("a", "b")));
        await Expect.ErrorAsync(400, "InvalidResourceName", () => _service.CreateTableAsync("1abc"));
        Assert.NotNull((await _service.GetPropertiesAsync()).Value);
    }

    [Fact]
    public async Task Every_type_survives_a_round_trip()
    {
        var table = await NewTableAsync();
        var values = new Dictionary<string, object>
        {
            ["Text"] = "tiếng Việt 😀 \"quoted\" \n line", ["Empty"] = "", ["Int"] = int.MinValue, ["Long"] = long.MaxValue, ["Double"] = 3.0, ["Small"] = 1.5e-300,
            ["Flag"] = true, ["Time"] = new DateTimeOffset(2024, 2, 29, 1, 2, 3, TimeSpan.Zero).AddTicks(1234567),
            ["Id"] = Guid.NewGuid(), ["Bytes"] = new byte[] { 0, 1, 255 }, ["Date_Like"] = "2024-01-01T00:00:00Z"
        };
        await table.AddEntityAsync(new TableEntity(values) { PartitionKey = "p", RowKey = "r" });
        var entity = (await table.GetEntityAsync<TableEntity>("p", "r")).Value;
        foreach (var (name, value) in values)
        {
            Assert.Equal(value.GetType(), entity[name].GetType());
            Assert.Equal(value, entity[name]);
        }

        Assert.True(entity.Timestamp > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(entity.ETag, (await table.QueryAsync<TableEntity>().ToListAsync()).Single().ETag);
    }

    /// <summary>The .NET client cannot send these values, other clients can. Hence the plain request.</summary>
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task Special_doubles_survive_a_round_trip(string value)
    {
        var table = await NewTableAsync();
        var address = table.GenerateSasUri(TableSasPermissions.All, DateTimeOffset.UtcNow.AddHours(1));
        using var insert = new HttpRequestMessage(HttpMethod.Post, address);
        insert.Headers.Add("Accept", "application/json;odata=minimalmetadata");
        insert.Content = new StringContent(
            $$"""{"PartitionKey":"p","RowKey":"r","d":"{{value}}","d@odata.type":"Edm.Double"}""", System.Text.Encoding.UTF8, "application/json");
        using var inserted = await storage.Http.SendAsync(insert);
        Assert.Equal(201, (int)inserted.StatusCode);
        using var query = new HttpRequestMessage(HttpMethod.Get, address);
        query.Headers.Add("Accept", "application/json;odata=minimalmetadata");
        using var found = await storage.Http.SendAsync(query);
        using var json = System.Text.Json.JsonDocument.Parse(await found.Content.ReadAsStringAsync());
        var entity = json.RootElement.GetProperty("value")[0];
        Assert.Equal((value, "Edm.Double"), (entity.GetProperty("d").GetString(), entity.GetProperty("d@odata.type").GetString()));
    }

    [Fact]
    public async Task Insert_update_merge_and_delete()
    {
        var table = await NewTableAsync();
        await table.AddEntityAsync(new TableEntity("p", "r") { ["a"] = 1, ["b"] = 2 });
        await Expect.ErrorAsync(409, "EntityAlreadyExists", () => table.AddEntityAsync(new TableEntity("p", "r")));
        var first = (await table.GetEntityAsync<TableEntity>("p", "r")).Value;
        await table.UpdateEntityAsync(new TableEntity("p", "r") { ["b"] = 3 }, first.ETag);
        var merged = (await table.GetEntityAsync<TableEntity>("p", "r")).Value;
        Assert.Equal((1, 3), (merged["a"], merged["b"]));
        await Expect.ErrorAsync(412, "UpdateConditionNotSatisfied", () => table.UpdateEntityAsync(new TableEntity("p", "r"), first.ETag));
        await table.UpdateEntityAsync(new TableEntity("p", "r") { ["c"] = 4 }, ETag.All, TableUpdateMode.Replace);
        var replaced = (await table.GetEntityAsync<TableEntity>("p", "r")).Value;
        Assert.False(replaced.ContainsKey("a"));
        await Expect.ErrorAsync(404, "ResourceNotFound", () => table.UpdateEntityAsync(new TableEntity("p", "none"), ETag.All));
        await table.UpsertEntityAsync(new TableEntity("p", "new") { ["x"] = 1 });
        await table.UpsertEntityAsync(new TableEntity("p", "new") { ["y"] = 2 });
        Assert.Equal(1, (await table.GetEntityAsync<TableEntity>("p", "new")).Value["x"]);
        await Expect.ErrorAsync(412, "UpdateConditionNotSatisfied", () => table.DeleteEntityAsync("p", "r", first.ETag));
        await table.DeleteEntityAsync("p", "r", replaced.ETag);
        await Expect.ErrorAsync(404, "ResourceNotFound", () => table.GetEntityAsync<TableEntity>("p", "r"));
    }

    [Theory]
    [InlineData("with space & plus+", "100%")]
    [InlineData("it's 'quoted'", "''")]
    [InlineData("", "")]
    [InlineData("tiếng Việt", "😀")]
    [InlineData("a,b=c(d)", "x;y:z@")]
    public async Task Keys_with_special_characters(string partitionKey, string rowKey)
    {
        var table = await NewTableAsync();
        await table.AddEntityAsync(new TableEntity(partitionKey, rowKey) { ["v"] = 1 });
        await table.UpdateEntityAsync(new TableEntity(partitionKey, rowKey) { ["v"] = 2 }, ETag.All);
        Assert.Equal(2, (await table.GetEntityAsync<TableEntity>(partitionKey, rowKey)).Value["v"]);
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {partitionKey} and RowKey eq {rowKey}");
        Assert.Single(await table.QueryAsync<TableEntity>(filter).ToListAsync());
        await table.SubmitTransactionAsync([new TableTransactionAction(TableTransactionActionType.UpsertMerge, new TableEntity(partitionKey, rowKey) { ["v"] = 3 })]);
        Assert.Equal(3, (await table.GetEntityAsync<TableEntity>(partitionKey, rowKey)).Value["v"]);
        await table.DeleteEntityAsync(partitionKey, rowKey);
        Assert.Empty(await table.QueryAsync<TableEntity>().ToListAsync());
    }

    [Theory]
    [InlineData("PartitionKey eq 'p1'", "10 11 12 13 14")]
    [InlineData("PartitionKey gt 'p0' and PartitionKey lt 'p2'", "10 11 12 13 14")]
    [InlineData("'p1' eq PartitionKey and 'r2' le RowKey", "12 13 14")]
    [InlineData("PartitionKey eq 'p1' and RowKey gt 'r0' and RowKey le 'r2'", "11 12")]
    [InlineData("PartitionKey eq 'p1' or PartitionKey eq 'p2' and RowKey eq 'r0'", "10 11 12 13 14 20")]
    [InlineData("(PartitionKey eq 'p1' or PartitionKey eq 'p2') and RowKey eq 'r0'", "10 20")]
    [InlineData("Number ge 22", "22 23 24")]
    [InlineData("Number eq 22L", "22")]
    [InlineData("Number gt 22.5", "23 24")]
    [InlineData("Even and PartitionKey eq 'p0'", "0 2 4")]
    [InlineData("not Even and PartitionKey eq 'p0'", "1 3")]
    [InlineData("not (Number lt 23)", "23 24")]
    [InlineData("Even eq false and Number lt 10", "1 3")]
    [InlineData("When ge datetime'2024-01-01T00:20:00Z'", "20 21 22 23 24")]
    [InlineData("Id eq guid'00000000-0000-0000-0000-00000000000c'", "12")]
    [InlineData("Bytes eq X'0D'", "13")]
    [InlineData("Missing ne 'x'", "")]
    [InlineData("Number eq 'text'", "")]
    [InlineData("Name eq 'it''s 14'", "14")]
    public async Task Filters(string filter, string expected)
    {
        var table = await FilterTableAsync();
        var found = await table.QueryAsync<TableEntity>(filter).ToListAsync();
        Assert.Equal(expected, string.Join(' ', found.Select(entity => entity["Number"])));
    }

    private TableClient? _filterTable;

    private async Task<TableClient> FilterTableAsync()
    {
        if (_filterTable is not null)
            return _filterTable;
        _filterTable = await NewTableAsync();
        for (var partition = 0; partition < 3; partition++)
        {
            await _filterTable.SubmitTransactionAsync(Enumerable.Range(0, 5).Select(row =>
            {
                var number = partition * 10 + row;
                return new TableTransactionAction(TableTransactionActionType.Add, new TableEntity($"p{partition}", $"r{row}")
                {
                    ["Number"] = number, ["Even"] = number % 2 == 0, ["When"] = new DateTimeOffset(2024, 1, 1, 0, number, 0, TimeSpan.Zero),
                    ["Id"] = Guid.Parse($"00000000-0000-0000-0000-{number:x12}"),
                    ["Bytes"] = new[] { (byte)number }, ["Name"] = $"it's {number}"
                });
            }));
        }

        return _filterTable;
    }

    [Fact]
    public async Task Paging_and_select()
    {
        var table = await NewTableAsync();
        for (var batch = 0; batch < 12; batch++)
        {
            await table.SubmitTransactionAsync(Enumerable.Range(0, 100).Select(row =>
                new TableTransactionAction(TableTransactionActionType.Add, new TableEntity($"p {batch:00}", $"r'{row:000}") { ["a"] = row, ["b"] = "x" })));
        }

        Assert.Equal(1200, (await table.QueryAsync<TableEntity>().ToListAsync()).Count);
        var pages = await table.QueryAsync<TableEntity>("a lt 50", maxPerPage: 7, select: ["a"]).AsPages().ToListAsync();
        Assert.All(pages, page => Assert.InRange(page.Values.Count, 0, 7));
        var rows = pages.SelectMany(page => page.Values).ToList();
        Assert.Equal(600, rows.Count);
        Assert.DoesNotContain(rows, row => row.ContainsKey("b"));
    }

    [Fact]
    public async Task Transactions_apply_completely_or_not_at_all()
    {
        var table = await NewTableAsync();
        await table.AddEntityAsync(new TableEntity("p", "exists") { ["v"] = 1 });
        var failure = await Assert.ThrowsAsync<TableTransactionFailedException>(() => table.SubmitTransactionAsync(
        [
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", "new")),
            new TableTransactionAction(TableTransactionActionType.UpdateReplace, new TableEntity("p", "exists") { ["v"] = 2 }, ETag.All),
            new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity("p", "missing"), ETag.All)
        ]));
        Assert.Equal((404, "ResourceNotFound", 2), (failure.Status, failure.ErrorCode, failure.FailedTransactionActionIndex));
        Assert.Equal(1, (await table.QueryAsync<TableEntity>().ToListAsync()).Single()["v"]);

        var responses = (await table.SubmitTransactionAsync(
        [
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", "new")),
            new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity("p", "exists"), ETag.All)
        ])).Value;
        Assert.All(responses, response => Assert.Equal(204, response.Status));
        Assert.Equal(["new"], (await table.QueryAsync<TableEntity>().ToListAsync()).Select(entity => entity.RowKey));
        await Assert.ThrowsAsync<TableTransactionFailedException>(() => table.SubmitTransactionAsync(
        [
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("p", "1")),
            new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("q", "2"))
        ]));
    }

    [Fact]
    public async Task Invalid_input_is_refused()
    {
        var table = await NewTableAsync();
        await Expect.ErrorAsync(400, "PropertyValueTooLarge", () => table.AddEntityAsync(new TableEntity("p", "r") { ["big"] = new string('x', 40_000) }));
        await Expect.ErrorAsync(400, "OutOfRangeInput", () => table.AddEntityAsync(new TableEntity("a/b", "r")));
        await Expect.ErrorAsync(400, "InvalidInput", async () => await table.QueryAsync<TableEntity>("a eq").ToListAsync());
        await Expect.ErrorAsync(400, "PropertyNameInvalid", () => table.AddEntityAsync(new TableEntity("p", "r") { ["a-b"] = 1 }));
    }

    [Fact]
    public async Task Sas_is_limited_to_table_permissions_and_keys()
    {
        var table = await NewTableAsync();
        var other = await NewTableAsync();
        foreach (var key in new[] { "a", "b", "c", "d" })
            await table.AddEntityAsync(new TableEntity(key, "1"));
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        var reader = new TableClient(table.GenerateSasUri(TableSasPermissions.Read, expiry), Options());
        Assert.Equal(4, (await reader.QueryAsync<TableEntity>().ToListAsync()).Count);
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => reader.AddEntityAsync(new TableEntity("x", "1")));

        var ranged = table.GetSasBuilder(TableSasPermissions.Read | TableSasPermissions.Add, expiry);
        (ranged.PartitionKeyStart, ranged.PartitionKeyEnd) = ("b", "c");
        var limited = new TableClient(new Uri($"{storage.TableEndpoint}/{table.Name}?{ranged.Sign(Credential)}"), Options());
        Assert.Equal(["b", "c"], (await limited.QueryAsync<TableEntity>().ToListAsync()).Select(entity => entity.PartitionKey));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => limited.GetEntityAsync<TableEntity>("a", "1"));
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", () => limited.AddEntityAsync(new TableEntity("d", "2")));
        var batch = await Assert.ThrowsAsync<TableTransactionFailedException>(() =>
            limited.SubmitTransactionAsync([new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("d", "2"))]));
        Assert.Equal(403, batch.Status);
        await limited.SubmitTransactionAsync([new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("c", "2"))]);

        // A token for one table must not open another one, neither directly nor through a batch.
        var foreign = new TableClient(new Uri($"{storage.TableEndpoint}/{other.Name}?{ranged.Sign(Credential)}"), Options());
        await Expect.ErrorAsync(403, "AuthorizationPermissionMismatch", async () => await foreign.QueryAsync<TableEntity>().ToListAsync());
        await Assert.ThrowsAsync<TableTransactionFailedException>(() =>
            foreign.SubmitTransactionAsync([new TableTransactionAction(TableTransactionActionType.Add, new TableEntity("c", "2"))]));
        Assert.Empty(await other.QueryAsync<TableEntity>().ToListAsync());

        await table.SetAccessPolicyAsync([new TableSignedIdentifier("p", new TableAccessPolicy(null, expiry, "r"))]);
        Assert.Equal("r", (await table.GetAccessPoliciesAsync()).Value.Single().AccessPolicy.Permission);
    }

    /// <summary>The .NET client never sends credentials inside a batch. Hence the plain request.</summary>
    [Theory]
    [InlineData(TableSasPermissions.Add, true)]
    [InlineData(TableSasPermissions.Read, false)]
    public async Task Credentials_inside_a_batch_change_nothing(TableSasPermissions permissions, bool isAllowed)
    {
        var table = await NewTableAsync();
        var sas = table.GenerateSasUri(permissions, DateTimeOffset.UtcNow.AddHours(1)).Query;
        const string entity = """{"PartitionKey":"p","RowKey":"r"}""";
        var body = string.Join("\r\n",
            "--b", "Content-Type: multipart/mixed; boundary=c", "",
            "--c", "Content-Type: application/http", "Content-Transfer-Encoding: binary", "",
            $"POST {storage.TableEndpoint}/{table.Name} HTTP/1.1", "Authorization: SharedKey nobody:AAAA", "Content-Type: application/json",
            "Accept: application/json;odata=minimalmetadata", "Prefer: return-no-content", $"Content-Length: {entity.Length}", "", entity,
            "--c--", "--b--", "");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{storage.TableEndpoint}/$batch{sas}"));
        request.Content = new StringContent(body);
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/mixed; boundary=b");
        using var response = await storage.Http.SendAsync(request);
        Assert.Equal(202, (int)response.StatusCode);
        Assert.Contains(isAllowed ? "HTTP/1.1 204" : "HTTP/1.1 403", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(isAllowed ? 1 : 0, (await table.QueryAsync<TableEntity>().ToListAsync()).Count);
    }

    private async Task<TableClient> NewTableAsync()
    {
        var table = _service.GetTableClient("T" + Guid.NewGuid().ToString("N"));
        await table.CreateAsync();
        return table;
    }

    private static TableClientOptions Options() => ClientDefaults.Apply(new TableClientOptions());
}
