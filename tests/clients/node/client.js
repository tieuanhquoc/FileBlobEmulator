import { randomBytes, randomUUID } from "node:crypto";
import { odata, TableClient } from "@azure/data-tables";
import { BlobSASPermissions, BlobServiceClient } from "@azure/storage-blob";
import { QueueClient } from "@azure/storage-queue";

const connection = process.env.STORAGE_CONNECTION;
const run = randomUUID().slice(0, 8);

function check(what, isRight) {
    if (!isRight) throw new Error(`WRONG: ${what}`);
    console.log(`  ok ${what}`);
}

const service = BlobServiceClient.fromConnectionString(connection);
const container = service.getContainerClient(`node-${run}`);
await container.create();
const blob = container.getBlockBlobClient("thư mục/Hóa đơn #1 100%.txt");
await blob.uploadData(Buffer.from("xin chào"), { metadata: { createdby: "node" } });
check("blob content", (await blob.downloadToBuffer()).toString() === "xin chào");
check("metadata", (await blob.getProperties()).metadata.createdby === "node");
const names = [];
for await (const item of container.listBlobsFlat({ prefix: "thư mục/" })) names.push(item.name);
check("list by prefix", names.length === 1 && names[0] === blob.name);

const large = randomBytes(20 * 1024 * 1024 + 7);
const largeBlob = container.getBlockBlobClient("large.bin");
await largeBlob.uploadData(large, { blockSize: 4 << 20, maxSingleShotSize: 4 << 20, concurrency: 4 });
check("20 MB in blocks", large.equals(await largeBlob.downloadToBuffer()));

const link = await blob.generateSasUrl({ permissions: BlobSASPermissions.parse("r"), expiresOn: new Date(Date.now() + 3_600_000) });
check("SAS link reads", (await (await fetch(link)).text()) === "xin chào");
check("SAS link cannot delete", (await fetch(link, { method: "DELETE" })).status === 403);
await container.delete();

const queue = new QueueClient(connection, `node-${run}`);
await queue.create();
await queue.sendMessage("tin nhắn <1>");
const [message] = (await queue.receiveMessages()).receivedMessageItems;
check("queue message", message.messageText === "tin nhắn <1>");
await queue.deleteMessage(message.messageId, message.popReceipt);
check("queue is empty", (await queue.getProperties()).approximateMessagesCount === 0);
await queue.delete();

// The client refuses plain HTTP unless it is told that this is wanted.
const table = TableClient.fromConnectionString(connection, `node${run}`, { allowInsecureConnection: true });
await table.createTable();
await table.upsertEntity({ partitionKey: "VN", rowKey: "it's 1", Total: { type: "Double", value: "3.0" }, Big: 9007199254740993n, Paid: true });
const found = [];
for await (const entity of table.listEntities({ queryOptions: { filter: odata`PartitionKey eq ${"VN"} and Big gt ${9007199254740992n}` } })) found.push(entity);
check("table query and types", found.length === 1 && found[0].Total === 3 && found[0].Big === 9007199254740993n && found[0].Paid === true);
await table.deleteTable();

const shared = service.getContainerClient("clients-shared");
await shared.createIfNotExists();
await shared.getBlockBlobClient("from-node.txt").uploadData(Buffer.from("node: xin chào"));
const writers = [];
for await (const { name } of shared.listBlobsFlat()) {
    const writer = name.slice("from-".length, -".txt".length);
    if ((await shared.getBlobClient(name).downloadToBuffer()).toString() !== `${writer}: xin chào`) throw new Error(`WRONG: ${name}`);
    writers.push(writer);
}
console.log(`  ok reads what was written by ${writers.join(", ")}`);
