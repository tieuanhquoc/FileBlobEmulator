import type { QueryKey } from "@tanstack/react-query";
import { blobUrl, createFolder, deleteBlob, listBelow, listEntries, moveEntry, type Page, uploadBlob } from "@/api/blobs";
import type { Entry, Place, StoredName, UploadOptions } from "@/api/entries";
import { createDirectory, deleteDirectory, deleteFile, fileUrl, listAllFiles, listFiles, moveFile, uploadFile } from "@/api/shares";
import { type NameRule, pathRules } from "./names";
import { resourceKey } from "./resources";

export type StoreKind = keyof typeof pathRules;

/**
 * One container or file share, for everything that works with folders and files. Names are complete, with their folders,
 * and those of folders have no slash at the end.
 */
export interface FileStore {
    /** The store that it is in. */
    account: string;
    kind: StoreKind;
    name: string;
    /** What a file is called here. */
    one: "blob" | "file";
    rule: NameRule;
    /** Everything that is known about it. */
    key: (...rest: unknown[]) => QueryKey;
    /** One level of folders. The part of the prefix after its last slash is the start of the names. */
    list: (prefix: string, next?: string, signal?: AbortSignal) => Promise<Page<Entry>>;
    /** Everything in a folder and below it. This name ends with a slash. */
    listBelow: (folder: string) => Promise<StoredName[]>;
    url: (name: string) => string;
    upload: (name: string, file: File, options: UploadOptions) => Promise<void>;
    createFolder: (name: string) => Promise<void>;
    /** Nothing is replaced. */
    move: (entry: Entry, to: Place, newName: string) => Promise<void>;
    deleteFile: (name: string) => Promise<void>;
    /** Only works when the folder is empty. */
    deleteFolder: (name: string) => Promise<void>;
}

export const storeKey = (kind: StoreKind, name: string, ...rest: unknown[]): QueryKey => resourceKey(kind, "one", name, ...rest);

export function openStore(account: string, kind: StoreKind, name: string): FileStore {
    const common = { account, kind, name, rule: pathRules[kind], key: (...rest: unknown[]) => storeKey(kind, name, ...rest) };
    if (kind === "containers") {
        return {
            ...common,
            one: "blob",
            list: (...parameters) => listEntries(account, name, ...parameters),
            listBelow: (folder) => listBelow(account, name, folder),
            url: (blob) => blobUrl(account, name, blob),
            upload: (blob, file, options) => uploadBlob(account, name, blob, file, options),
            createFolder: (folder) => createFolder(account, name, folder),
            move: (entry, to, newName) => moveEntry(account, name, entry, to, newName),
            deleteFile: (blob) => deleteBlob(account, name, blob),
            deleteFolder: (folder) => deleteBlob(account, name, folder),
        };
    }
    return {
        ...common,
        one: "file",
        list: (...parameters) => listFiles(account, name, ...parameters),
        listBelow: (folder) => listAllFiles(account, name, folder),
        url: (path) => fileUrl(account, name, path),
        upload: (path, file, options) => uploadFile(account, name, path, file, options),
        createFolder: (folder) => createDirectory(account, name, folder),
        // The service cannot move anything into another share, and the page does not offer it.
        move: (entry, to, newName) => {
            const isFolder = entry.kind === "folder";
            return moveFile(account, name, isFolder ? entry.name.slice(0, -1) : entry.name, to.path + newName, { isFolder });
        },
        deleteFile: (path) => deleteFile(account, name, path),
        deleteFolder: (folder) => deleteDirectory(account, name, folder),
    };
}
