import { request, RequestError } from "./problem";

/* What containers and file shares have in common: folders and files in them. */

export interface FolderEntry {
    kind: "folder";
    /** Complete name with the slash at the end. */
    name: string;
    /** Somebody created it, so it stays when it is empty. Other folders are only a part of the names of blobs. */
    isStored: boolean;
}

interface StoredFile {
    /** Complete name, with its folders. */
    name: string;
    size: number;
    lastModified: Date;
    etag: string;
}

export interface BlobEntry extends StoredFile {
    kind: "blob";
    type: string;
    contentType: string;
    isLeased: boolean;
}

/** A file in a share. Lists do not tell its content type. */
export interface FileEntry extends StoredFile {
    kind: "file";
}

export type Entry = FolderEntry | BlobEntry | FileEntry;

export interface StoredName {
    name: string;
    isFolder: boolean;
}

/** A folder in a container or file share. The path ends with a slash, or is empty for the container itself. */
export interface Place {
    container: string;
    path: string;
}

/** Something with the name of an upload is there, and nobody has said yet that it can be replaced. */
export class FileExistsError extends Error {
    constructor(name: string) {
        super(`${name} exists already.`);
        this.name = "FileExistsError";
    }
}

export interface UploadOptions {
    replace: boolean;
    abortSignal: AbortSignal;
    onProgress: (bytes: number) => void;
}

export interface TextStart {
    text: string;
    isComplete: boolean;
}

/** The first part of a text, so that a large log does not have to be loaded to look at it. */
export async function readText(url: string, size: number, limit: number, signal?: AbortSignal): Promise<TextStart> {
    if (size === 0) return { text: "", isComplete: true };
    const response = await request(url, {
        signal,
        cache: "no-store",
        headers: { "x-ms-version": "2021-12-02", "x-ms-range": `bytes=0-${limit - 1}` },
    });
    if (!response.ok) throw new RequestError("The content could not be read.", response.status, response.headers.get("x-ms-error-code") ?? undefined);
    return { text: await response.text(), isComplete: size <= limit };
}
