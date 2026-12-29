import { serverUrl } from "@/lib/base-path";
import { type Page, pageSize } from "./blobs";
import { type Entry, FileExistsError, type StoredName, type UploadOptions } from "./entries";
import { request, RequestError } from "./problem";

/** The most that the service takes in one request. */
const partSize = 4 * 1024 * 1024;

const serviceUrl = (account: string) => `${serverUrl("/api/file")}/${account}`;
const encodePath = (path: string) => path.split("/").map(encodeURIComponent).join("/");
const shareUrl = (account: string, share: string) => `${serviceUrl(account)}/${share}`;

/** Address of a file on this port, or of a folder. The server knows that names from here can end with dots. */
export const fileUrl = (account: string, share: string, path: string): string => (path ? `${shareUrl(account, share)}/${encodePath(path)}` : shareUrl(account, share));

interface Call {
    method?: string;
    query?: Record<string, string | undefined>;
    headers?: Record<string, string>;
    body?: Blob;
    signal?: AbortSignal;
}

async function call(url: string, { method = "GET", query = {}, headers, body, signal }: Call = {}): Promise<Response> {
    const parameters = Object.entries(query).flatMap(([name, value]) => (value ? [`${name}=${encodeURIComponent(value)}`] : []));
    const response = await request(parameters.length ? `${url}?${parameters.join("&")}` : url, {
        method,
        body,
        signal,
        cache: "no-store",
        headers: { "x-ms-version": "2022-11-02", ...headers },
    });
    if (response.ok) return response;
    // The answer to HEAD has no text, but the code is always in a header.
    const text = method === "HEAD" ? "" : textOf(parseXml(await response.text()), "Message");
    throw new RequestError(text, response.status, response.headers.get("x-ms-error-code") ?? undefined);
}

const parseXml = (text: string): Element => new DOMParser().parseFromString(text, "application/xml").documentElement;
const childrenOf = (element: Element | undefined, name: string): Element[] => [...(element?.children ?? [])].filter((child) => child.tagName === name);
const textOf = (element: Element | undefined, name: string): string => childrenOf(element, name)[0]?.textContent ?? "";

/** Names that XML cannot hold are encoded. */
function nameOf(element: Element): string {
    const name = childrenOf(element, "Name")[0];
    const text = name?.textContent ?? "";
    return name?.getAttribute("Encoded") === "true" ? decodeURIComponent(text) : text;
}

const hasCode = (error: unknown, ...codes: string[]): boolean => error instanceof RequestError && error.code !== undefined && codes.includes(error.code);

/* Shares */

export interface Share {
    name: string;
    /** Size limit in GiB. */
    quota: number;
    isLeased: boolean;
    lastModified: Date;
}

export async function listShares(account: string, prefix: string, next?: string, signal?: AbortSignal): Promise<Page<Share>> {
    const response = await call(serviceUrl(account), { query: { comp: "list", prefix, marker: next, maxresults: String(pageSize) }, signal });
    const xml = parseXml(await response.text());
    const items = childrenOf(childrenOf(xml, "Shares")[0], "Share").map((share): Share => {
        const properties = childrenOf(share, "Properties")[0];
        return {
            name: nameOf(share),
            quota: Number(textOf(properties, "Quota")),
            isLeased: textOf(properties, "LeaseState") === "leased",
            lastModified: new Date(textOf(properties, "Last-Modified")),
        };
    });
    return { items, next: textOf(xml, "NextMarker") || undefined };
}

export async function createShare(account: string, name: string): Promise<void> {
    await call(shareUrl(account, name), { method: "PUT", query: { restype: "share" } });
}

/** Deletes the snapshots of the share too, because without that a share that has some would stay. */
export async function deleteShare(account: string, name: string): Promise<void> {
    await call(shareUrl(account, name), { method: "DELETE", query: { restype: "share" }, headers: { "x-ms-delete-snapshots": "include" } });
}

export interface ShareDetails extends Share {
    usedBytes: number;
}

export async function readShare(account: string, name: string, signal?: AbortSignal): Promise<ShareDetails> {
    const url = shareUrl(account, name);
    const [{ headers }, usage] = await Promise.all([
        call(url, { query: { restype: "share" }, signal }),
        call(url, { query: { restype: "share", comp: "stats" }, signal }),
    ]);
    return {
        name,
        quota: Number(headers.get("x-ms-share-quota")),
        isLeased: headers.get("x-ms-lease-state") === "leased",
        lastModified: new Date(headers.get("Last-Modified") ?? ""),
        usedBytes: Number(textOf(parseXml(await usage.text()), "ShareUsageBytes")),
    };
}

/* Folders and files */

/** What is in one folder. The part of the prefix after its last slash is the start of the names. */
export async function listFiles(account: string, share: string, prefix: string, next?: string, signal?: AbortSignal): Promise<Page<Entry>> {
    const start = prefix.lastIndexOf("/") + 1;
    const folder = prefix.slice(0, start);
    const query = { restype: "directory", comp: "list", prefix: prefix.slice(start), marker: next, maxresults: String(pageSize), include: "timestamps,etag" };
    let xml: Element;
    try {
        xml = parseXml(await (await call(fileUrl(account, share, folder.slice(0, -1)), { query, signal })).text());
    } catch (error) {
        // A search can name a folder that does not exist. Like in a container, nothing is there.
        if (hasCode(error, "ResourceNotFound", "ParentNotFound")) return { items: [] };
        throw error;
    }
    const items = [...(childrenOf(xml, "Entries")[0]?.children ?? [])].map((item): Entry => {
        const name = folder + nameOf(item);
        if (item.tagName === "Directory") return { kind: "folder", name: `${name}/`, isStored: true };
        const properties = childrenOf(item, "Properties")[0];
        return {
            kind: "file",
            name,
            size: Number(textOf(properties, "Content-Length")),
            lastModified: new Date(textOf(properties, "LastWriteTime")),
            etag: textOf(properties, "Etag"),
        };
    });
    return { items, next: textOf(xml, "NextMarker") || undefined };
}

/** Everything in a folder and below it. The service lists only one folder at a time. */
export async function listAllFiles(account: string, share: string, folder: string): Promise<StoredName[]> {
    const found: StoredName[] = [];
    const waiting = [folder];
    for (let open = waiting.shift(); open !== undefined; open = waiting.shift()) {
        let next: string | undefined;
        do {
            const page = await listFiles(account, share, open, next);
            for (const { kind, name } of page.items) {
                if (kind !== "folder") found.push({ name, isFolder: false });
                else {
                    found.push({ name: name.slice(0, -1), isFolder: true });
                    waiting.push(name);
                }
            }
            next = page.next;
        } while (next);
    }
    return found;
}

export interface FileDetails {
    size: number;
    contentType: string;
    lastModified: Date;
    etag: string;
}

export async function readFile(account: string, share: string, path: string, signal?: AbortSignal): Promise<FileDetails> {
    const { headers } = await call(fileUrl(account, share, path), { method: "HEAD", signal });
    return {
        size: Number(headers.get("Content-Length")),
        contentType: headers.get("Content-Type") ?? "",
        lastModified: new Date(headers.get("x-ms-file-last-write-time") ?? ""),
        etag: headers.get("ETag") ?? "",
    };
}

/** Creates one folder. The one around it has to exist. */
export async function createDirectory(account: string, share: string, path: string): Promise<void> {
    await call(fileUrl(account, share, path), { method: "PUT", query: { restype: "directory" } });
}

async function createParents(account: string, share: string, path: string): Promise<void> {
    const parts = path.split("/");
    for (let count = 1; count < parts.length; count++) {
        try {
            await createDirectory(account, share, parts.slice(0, count).join("/"));
        } catch (error) {
            // Often it is there, or the upload of another file has just created it.
            if (!hasCode(error, "ResourceAlreadyExists")) throw error;
        }
    }
}

export async function deleteFile(account: string, share: string, path: string): Promise<void> {
    await call(fileUrl(account, share, path), { method: "DELETE" });
}

/** The service refuses to delete a folder that is not empty. */
export async function deleteDirectory(account: string, share: string, path: string): Promise<void> {
    await call(fileUrl(account, share, path), { method: "DELETE", query: { restype: "directory" } });
}

/** Renames a file, or a folder with everything in it, within its share. */
export async function moveFile(account: string, share: string, from: string, to: string, options: { isFolder?: boolean; replace?: boolean } = {}): Promise<void> {
    // The server compares this with the name that it gives to every request of this page, which is always localhost.
    const source = `${location.protocol}//localhost${location.port && `:${location.port}`}/${account}/${share}/${encodePath(from)}`;
    await call(fileUrl(account, share, to), {
        method: "PUT",
        query: { restype: options.isFolder ? "directory" : undefined, comp: "rename" },
        headers: { "x-ms-file-rename-source": source, ...(options.replace && { "x-ms-file-rename-replace-if-exists": "true" }) },
    });
}

/* Uploads */

async function fileExists(account: string, share: string, path: string, signal: AbortSignal): Promise<boolean> {
    try {
        await readFile(account, share, path, signal);
        return true;
    } catch (error) {
        if (hasCode(error, "ResourceNotFound", "ParentNotFound")) return false;
        throw error;
    }
}

/** Creates a file with its content, or without it when that comes in parts. */
async function createFile(account: string, share: string, path: string, file: File, options: { content?: File; replace: boolean; signal: AbortSignal }): Promise<void> {
    const { content, replace, signal } = options;
    const send = () =>
        call(fileUrl(account, share, path), {
            method: "PUT",
            body: content,
            signal,
            headers: {
                "x-ms-type": "file",
                "x-ms-content-length": String(file.size),
                "x-ms-content-type": file.type || "application/octet-stream",
                ...(replace ? {} : { "If-None-Match": "*" }),
            },
        });
    try {
        await send();
    } catch (error) {
        if (!hasCode(error, "ParentNotFound")) throw error;
        // Folders that were dropped have to be created first.
        await createParents(account, share, path);
        await send();
    }
}

async function sendParts(url: string, file: File, { abortSignal, onProgress }: UploadOptions): Promise<void> {
    let position = 0;
    let sent = 0;
    const sendAll = async () => {
        while (position < file.size) {
            const start = position;
            const end = Math.min(start + partSize, file.size);
            position = end;
            try {
                await call(url, {
                    method: "PUT",
                    query: { comp: "range" },
                    body: file.slice(start, end),
                    signal: abortSignal,
                    headers: { "x-ms-write": "update", "x-ms-range": `bytes=${start}-${end - 1}` },
                });
            } catch (error) {
                // The other one stops after its part.
                position = file.size;
                throw error;
            }
            sent += end - start;
            onProgress(sent);
        }
    };
    await Promise.all([sendAll(), sendAll()]);
}

/** Next to the file, so that putting it into its place is only a change of the name. */
function temporaryName(path: string): string {
    const start = path.lastIndexOf("/") + 1;
    const mark = [...crypto.getRandomValues(new Uint8Array(4))].map((byte) => byte.toString(16).padStart(2, "0")).join("");
    // A name can have 255 characters.
    return `${path.slice(0, start)}${path.slice(start, start + 200)}.${mark}.uploading`;
}

/**
 * Uploads a file. What was there before stays complete until all of the new content has arrived. The service creates a
 * file with its full size first and lets it be filled in parts, so a file that is larger than one part is written under
 * another name. Without that, an upload that stops halfway would leave zeros in place of the old content.
 */
export async function uploadFile(account: string, share: string, path: string, file: File, options: UploadOptions): Promise<void> {
    const { replace, abortSignal } = options;
    // Asked first, because the conditions below are only checked after everything was sent.
    if (!replace && (await fileExists(account, share, path, abortSignal))) throw new FileExistsError(path);
    if (file.size <= partSize) {
        try {
            await createFile(account, share, path, file, { content: file, replace, signal: abortSignal });
        } catch (error) {
            if (!replace && hasCode(error, "ConditionNotMet")) throw new FileExistsError(path);
            throw error;
        }
        return;
    }

    const temporary = temporaryName(path);
    try {
        await createFile(account, share, temporary, file, { replace: false, signal: abortSignal });
        await sendParts(fileUrl(account, share, temporary), file, options);
        abortSignal.throwIfAborted();
        await moveFile(account, share, temporary, path, { replace });
    } catch (error) {
        // Also after a cancelled upload, so without its signal. When this fails, the name says what the file is.
        await deleteFile(account, share, temporary).catch(() => {});
        // Asking again cannot help when it was allowed to replace a file. Then a folder has the name.
        if (!replace && hasCode(error, "ResourceAlreadyExists")) throw new FileExistsError(path);
        throw error;
    }
}
