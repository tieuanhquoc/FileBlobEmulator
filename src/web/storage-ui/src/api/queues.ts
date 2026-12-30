import { AnonymousCredential, newPipeline, type PeekedMessageItem, QueueClient, type QueueItem, QueueServiceClient } from "@azure/storage-queue";
import { serverUrl } from "@/lib/base-path";
import { asPageUser, type Page, pageSize, pipelineOptions } from "./blobs";

/** The most that the service shows at once. */
export const maxPeek = 32;

// The one for blobs cannot be shared, because it reads the answers of that service.
const pipeline = newPipeline(new AnonymousCredential(), pipelineOptions);
pipeline.factories.push(asPageUser);

const serviceUrl = (account: string) => `${serverUrl("/api/queue")}/${account}`;
const queue = (account: string, name: string) => new QueueClient(`${serviceUrl(account)}/${name}`, pipeline);

export async function listQueues(account: string, prefix: string, next?: string, abortSignal?: AbortSignal): Promise<Page<QueueItem>> {
    const service = new QueueServiceClient(serviceUrl(account), pipeline);
    const { value } = await service.listQueues({ prefix, abortSignal }).byPage({ maxPageSize: pageSize, continuationToken: next }).next();
    return { items: value?.queueItems ?? [], next: value?.continuationToken || undefined };
}

export async function createQueue(account: string, name: string): Promise<void> {
    await queue(account, name).create();
}

export async function deleteQueue(account: string, name: string): Promise<void> {
    await queue(account, name).delete();
}

export async function countMessages(account: string, name: string, abortSignal?: AbortSignal): Promise<number> {
    return (await queue(account, name).getProperties({ abortSignal })).approximateMessagesCount ?? 0;
}

/** Looks at the next messages without taking them off the queue. */
export async function peekMessages(account: string, name: string, abortSignal?: AbortSignal): Promise<PeekedMessageItem[]> {
    return (await queue(account, name).peekMessages({ numberOfMessages: maxPeek, abortSignal })).peekedMessageItems;
}

export async function addMessage(account: string, name: string, text: string, days: number): Promise<void> {
    await queue(account, name).sendMessage(text, { messageTimeToLive: days * 24 * 60 * 60 });
}

export async function clearQueue(account: string, name: string): Promise<void> {
    await queue(account, name).clearMessages();
}
