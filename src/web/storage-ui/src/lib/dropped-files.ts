import type { DropItem } from "react-aria-components";

export interface NamedFile {
    /** With the folders it was in. */
    name: string;
    file: File;
}

/** Files that were dropped, also those inside of dropped folders. */
export async function readDropped(items: Iterable<DropItem> | AsyncIterable<DropItem>, folder = ""): Promise<NamedFile[]> {
    const files: NamedFile[] = [];
    for await (const item of items) {
        if (item.kind === "file") files.push({ name: folder + item.name, file: await item.getFile() });
        else if (item.kind === "directory") files.push(...(await readDropped(item.getEntries(), `${folder}${item.name}/`)));
    }
    return files;
}
