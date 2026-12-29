import type { Entry, StoredName } from "@/api/entries";

/**
 * A folder that somebody created is a blob of its own, "docs", and everything in it makes the service list "docs/" too.
 * Names such as "docs-old" sort between the two, so they can even arrive in different pages. People see one folder.
 */
export function mergeFolders(entries: Entry[]): Entry[] {
    const stored = new Set(entries.filter((entry) => entry.kind === "folder" && entry.isStored).map((entry) => entry.name));
    const seen = new Set<string>();
    return entries.flatMap((entry): Entry[] => {
        if (entry.kind !== "folder") return [entry];
        if (seen.has(entry.name)) return [];
        seen.add(entry.name);
        return [{ ...entry, isStored: stored.has(entry.name) }];
    });
}

/** What has to be deleted, in two steps. The service refuses to delete a folder that still has something in it. */
export function deletionSteps(chosen: Entry[], below: StoredName[]): { files: string[]; folders: string[] } {
    const files = chosen.filter((entry) => entry.kind !== "folder").map((entry) => entry.name);
    // A blob with content can have the name of the folder, so only what is known to be the folder itself is deleted.
    const folders = chosen.filter((entry) => entry.kind === "folder" && entry.isStored).map((entry) => entry.name.slice(0, -1));
    for (const { name, isFolder } of below) (isFolder ? folders : files).push(name);
    // The name of a folder is always shorter than the names of those in it.
    return { files, folders: folders.sort((one, other) => other.length - one.length) };
}
