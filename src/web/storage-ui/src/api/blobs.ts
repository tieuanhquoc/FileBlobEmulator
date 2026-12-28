import {
    AnonymousCredential,
    type BlobItem,
    BlobServiceClient,
    BlockBlobClient,
    ContainerClient,
    type ContainerItem,
    type PublicAccessType,
    type Tags,
} from "@azure/storage-blob";
import { withBase } from "@/lib/base-path";
import { request, RequestError } from "./problem";

// The page is next to the server, so waiting long before a second try only hides that something is wrong.
export const pipeline = { retryOptions: { maxTries: 2, retryDelayInMs: 300 } };
const credential = new AnonymousCredential();

export const pageSize = 200;
const blockSize = 8 * 1024 * 1024;

export interface Page<T> {
    items: T[];
    next?: string;
}

export type Access = "none" | PublicAccessType;

const serviceUrl = (account: string) => `${location.origin}${withBase("/api/blob")}/${account}`;
const container = (account: string, name: string) => new ContainerClient(`${serviceUrl(account)}/${name}`, credential, pipeline);

/**
 * Address of a blob on this port. The slashes in the name are encoded, because a browser would shorten "a/../b" to "b",
 * which is another blob.
 */
export function blobUrl(account: string, containerName: string, blob: string, snapshot?: string): string {
    if (blob === "." || blob === "..") throw new Error(`A browser cannot open a blob with the name "${blob}".`);
    const query = snapshot ? `?snapshot=${encodeURIComponent(snapshot)}` : "";
    return `${serviceUrl(account)}/${containerName}/${encodeURIComponent(blob)}${query}`;
}

// The clients that a container client creates would leave the slashes as they are.
const blobClient = (account: string, containerName: string, blob: string) =>
    new BlockBlobClient(blobUrl(account, containerName, blob), credential, pipeline);

async function firstPage<P>(pages: AsyncIterableIterator<P>): Promise<P> {
    const { value, done } = await pages.next();
    if (done) throw new Error("The server sent no page.");
    return value as P;
}

/* Containers */

export async function listContainers(account: string, prefix: string, next?: string, abortSignal?: AbortSignal): Promise<Page<ContainerItem>> {
    const service = new BlobServiceClient(serviceUrl(account), credential, pipeline);
    const page = await firstPage(service.listContainers({ prefix, abortSignal }).byPage({ maxPageSize: pageSize, continuationToken: next }));
    return { items: page.containerItems, next: page.continuationToken || undefined };
}

export async function createContainer(account: string, name: string, access: Access): Promise<void> {
    await container(account, name).create({ access: access === "none" ? undefined : access });
}

export async function deleteContainer(account: string, name: string): Promise<void> {
    await container(account, name).delete();
}

export interface ContainerDetails {
    access: Access;
    lastModified?: Date;
    isLeased: boolean;
}

export async function readContainer(account: string, name: string, abortSignal?: AbortSignal): Promise<ContainerDetails> {
    const properties = await container(account, name).getProperties({ abortSignal });
    return { access: properties.blobPublicAccess ?? "none", lastModified: properties.lastModified, isLeased: properties.leaseState === "leased" };
}

/** The service replaces access and stored policies together, so the policies have to be sent again or they would be gone. */
export async function setAccess(account: string, name: string, access: Access): Promise<void> {
    const client = container(account, name);
    const { signedIdentifiers } = await client.getAccessPolicy();
    await client.setAccessPolicy(access === "none" ? undefined : access, signedIdentifiers);
}

/* Blobs */

export interface FolderEntry {
    kind: "folder";
    /** Complete name with the slash at the end. */
    name: string;
}

export interface BlobEntry {
    kind: "blob";
    name: string;
    type: string;
    size: number;
    contentType: string;
    lastModified: Date;
    etag: string;
    isLeased: boolean;
}

export type Entry = FolderEntry | BlobEntry;

const toEntry = ({ name, properties }: BlobItem): BlobEntry => ({
    kind: "blob",
    name,
    type: (properties.blobType ?? "BlockBlob").replace("Blob", ""),
    size: properties.contentLength ?? 0,
    contentType: properties.contentType ?? "",
    lastModified: properties.lastModified,
    etag: properties.etag,
    isLeased: properties.leaseState === "leased",
});

/** One level of folders, the way people expect files. The service itself knows only names with slashes in them. */
export async function listEntries(
    account: string,
    containerName: string,
    prefix: string,
    next?: string,
    abortSignal?: AbortSignal,
): Promise<Page<Entry>> {
    const pages = container(account, containerName)
        .listBlobsByHierarchy("/", { prefix, abortSignal })
        .byPage({ maxPageSize: pageSize, continuationToken: next });
    const { segment, continuationToken } = await firstPage(pages);
    const folders = (segment.blobPrefixes ?? []).map(({ name }): FolderEntry => ({ kind: "folder", name }));
    return { items: [...folders, ...segment.blobItems.map(toEntry)], next: continuationToken || undefined };
}

export interface BlobDetails extends BlobEntry {
    metadata: Record<string, string>;
    tags: Tags;
    snapshots: { id: string; size: number }[];
}

/** Read from the list and not from the headers of the blob, because browsers write the names of headers in lower case. */
export async function readBlob(account: string, containerName: string, name: string, abortSignal?: AbortSignal): Promise<BlobDetails> {
    const snapshots: BlobDetails["snapshots"] = [];
    const options = { prefix: name, includeMetadata: true, includeTags: true, includeSnapshots: true, abortSignal };
    for await (const item of container(account, containerName).listBlobsFlat(options)) {
        // Longer names with the same start come after it.
        if (item.name !== name) break;
        if (item.snapshot) snapshots.unshift({ id: item.snapshot, size: item.properties.contentLength ?? 0 });
        else return { ...toEntry(item), metadata: item.metadata ?? {}, tags: item.tags ?? {}, snapshots };
    }
    throw new RequestError("The blob does not exist.", 404, "BlobNotFound");
}

export class BlobExistsError extends Error {
    constructor(name: string) {
        super(`A blob with the name ${name} exists already.`);
        this.name = "BlobExistsError";
    }
}

export interface UploadOptions {
    replace: boolean;
    abortSignal: AbortSignal;
    onProgress: (bytes: number) => void;
}

export async function uploadBlob(account: string, containerName: string, name: string, file: File, options: UploadOptions): Promise<void> {
    const { replace, abortSignal, onProgress } = options;
    const client = blobClient(account, containerName, name);
    // Asked first, because the condition below is only checked after everything was sent.
    if (!replace && (await client.exists({ abortSignal }))) throw new BlobExistsError(name);
    try {
        await client.uploadData(file, {
            abortSignal,
            blockSize,
            maxSingleShotSize: blockSize,
            // Two files at a time with two requests each. Browsers open about six connections to a server, the page needs the rest.
            concurrency: 2,
            blobHTTPHeaders: { blobContentType: file.type || "application/octet-stream" },
            conditions: replace ? undefined : { ifNoneMatch: "*" },
            onProgress: ({ loadedBytes }) => onProgress(loadedBytes),
        });
    } catch (error) {
        if ((error as { code?: string }).code === "BlobAlreadyExists") throw new BlobExistsError(name);
        throw error;
    }
}

export async function deleteBlob(account: string, containerName: string, name: string): Promise<void> {
    await blobClient(account, containerName, name).delete({ deleteSnapshots: "include" });
}

/** Every blob in a folder and below it. */
export async function listNames(account: string, containerName: string, prefix: string): Promise<string[]> {
    const names: string[] = [];
    for await (const { name } of container(account, containerName).listBlobsFlat({ prefix })) names.push(name);
    return names;
}

export async function takeSnapshot(account: string, containerName: string, name: string): Promise<void> {
    await blobClient(account, containerName, name).createSnapshot();
}

/** Sent without the SDK, which writes the names in lower case. Returns the new ETag. */
export async function setMetadata(account: string, containerName: string, blob: BlobDetails, metadata: Record<string, string>): Promise<string> {
    const headers: Record<string, string> = { "x-ms-version": "2021-12-02", "If-Match": blob.etag };
    for (const [name, value] of Object.entries(metadata)) headers[`x-ms-meta-${name}`] = value;
    const response = await request(`${blobUrl(account, containerName, blob.name)}?comp=metadata`, { method: "PUT", headers });
    if (!response.ok) throw new RequestError("The metadata was not saved.", response.status, response.headers.get("x-ms-error-code") ?? undefined);
    // Lists write the ETag without quotes.
    return (response.headers.get("ETag") ?? "").replaceAll('"', "");
}

/** Tags do not change the ETag of a blob, so they are compared with those the person has seen. */
export async function setTags(account: string, containerName: string, blob: BlobDetails, tags: Tags): Promise<void> {
    const client = blobClient(account, containerName, blob.name);
    const { tags: current } = await client.getTags();
    const names = new Set([...Object.keys(current), ...Object.keys(blob.tags)]);
    if ([...names].some((name) => current[name] !== blob.tags[name])) throw new RequestError("The tags were changed.", 412, "ConditionNotMet");
    await client.setTags(tags);
}

export interface TextStart {
    text: string;
    isComplete: boolean;
}

/** The first part of a text, so that a large log does not have to be loaded to look at it. */
export async function readText(account: string, containerName: string, blob: BlobEntry, limit: number, signal?: AbortSignal): Promise<TextStart> {
    if (blob.size === 0) return { text: "", isComplete: true };
    const response = await request(blobUrl(account, containerName, blob.name), {
        signal,
        cache: "no-store",
        headers: { "x-ms-version": "2021-12-02", "x-ms-range": `bytes=0-${limit - 1}` },
    });
    if (!response.ok) throw new RequestError("The blob could not be read.", response.status, response.headers.get("x-ms-error-code") ?? undefined);
    return { text: await response.text(), isComplete: blob.size <= limit };
}
