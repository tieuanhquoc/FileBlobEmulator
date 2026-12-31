import { type ReactNode, useEffect, useMemo, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { CornerUpRight, Download01, Edit01, FolderPlus, InfoCircle, SearchLg, Trash01, UploadCloud02 } from "@untitledui/icons";
import { DropZone, FileTrigger, type SortDescriptor } from "react-aria-components";
import type { Entry, Place } from "@/api/entries";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { type NamedFile, readDropped } from "@/lib/dropped-files";
import { type FileStore, storeKey } from "@/lib/file-store";
import { deletionSteps, mergeFolders } from "@/lib/folders";
import { countOf, formatAge, formatSize, formatTime } from "@/lib/format";
import { crumbsOf, lastPart } from "@/lib/names";
import { resourceTypes } from "@/lib/resources";
import { runAll } from "@/lib/run-all";
import { useRights } from "@/lib/session-context";
import { showDone, showResult } from "@/lib/toast";
import { useUploadQueue } from "@/lib/upload-context";
import { useAddress } from "@/lib/use-address";
import { useDebounced } from "@/lib/use-debounced";
import { useList } from "@/lib/use-list";
import { type Column, DataTable, TableSkeleton } from "@/ui/data-table";
import { DeleteDialog } from "@/ui/delete-dialog";
import { ErrorMessage, Message } from "@/ui/message";
import { SelectionBar } from "@/ui/selection-bar";
import { Body, Card, CardBar, TopBar } from "@/ui/top-bar";
import { FileIcon } from "./file-icon";
import { MoveDialog } from "./move-dialog";
import { PathNameDialog } from "./path-name-dialog";
import { LeaseBadge, NameCell } from "./resource-list";

/* Columns that files have everywhere. */

export const nameColumn: Column<Entry> = {
    id: "name",
    label: "Name",
    width: "3fr",
    minWidth: 190,
    sortValue: (entry) => entry.name,
    render: (entry) => <NameCell icon={<FileIcon name={entry.name} />}>{lastPart(entry.name) || "/"}</NameCell>,
};

export const sizeColumn: Column<Entry> = {
    id: "size",
    label: "Size",
    minWidth: 90,
    isNumber: true,
    sortValue: (entry) => (entry.kind === "folder" ? 0 : entry.size),
    render: (entry) => entry.kind !== "folder" && formatSize(entry.size),
};

export const modifiedColumn: Column<Entry> = {
    id: "modified",
    label: "Last modified",
    width: "2fr",
    minWidth: 130,
    sortValue: (entry) => (entry.kind === "folder" ? 0 : entry.lastModified.getTime()),
    render: (entry) =>
        entry.kind !== "folder" && (
            <span className="flex items-center gap-2" title={formatTime(entry.lastModified)}>
                {formatAge(entry.lastModified)}
                {entry.kind === "blob" && entry.isLeased && <LeaseBadge />}
            </span>
        ),
};

const isFolder = (entry: Entry) => entry.kind === "folder";
const nameOf = (entry: Entry) => entry.name;

/** One after the other with a pause, because browsers drop downloads that start at the same moment. */
async function downloadAll(files: { url: string; name: string }[]): Promise<void> {
    for (const { url, name } of files) {
        const link = document.createElement("a");
        link.href = url;
        link.download = name;
        link.click();
        await new Promise((resolve) => setTimeout(resolve, 200));
    }
}

interface FileBrowserProps {
    store: FileStore;
    columns: Column<Entry>[];
    /** What renaming and moving do here. */
    moveText: string;
    /** What goes along when files are deleted. */
    deleteText: string;
    renderFile: (name: string, onClose: () => void) => ReactNode;
    renderDetails: (onClose: () => void) => ReactNode;
}

/** Walks through the folders of a container or file share, and does everything that people expect to do with files. */
export function FileBrowser({ store, columns, moveText, deleteText, renderFile, renderDetails }: FileBrowserProps) {
    const { kind, name, one } = store;
    const type = resourceTypes[kind];
    const { canWrite } = useRights(kind, name);
    const client = useQueryClient();
    const queue = useUploadQueue();
    const [parameters, show] = useAddress();
    const path = parameters.get("path") ?? "";
    const openFile = parameters.get(one);
    const isDetails = parameters.has("details");
    const [search, setSearch] = useState("");
    const [sort, setSort] = useState<SortDescriptor>({ column: "name", direction: "ascending" });
    const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
    const [dialog, setDialog] = useState<"folder" | "rename" | "move" | "delete">();
    const closeDialog = () => setDialog(undefined);
    const searched = useDebounced(search);
    const prefix = path + searched;
    // A search with a slash shows what is in another folder than the open one.
    const shown: Place = { container: name, path: prefix.slice(0, prefix.lastIndexOf("/") + 1) };
    const { rows: entries, isLoading, isRefreshing, error, onMore, isLoadingMore } = useList(store.key("list", prefix), (next, signal) => store.list(prefix, next, signal));
    const rows = useMemo(() => mergeFolders(entries), [entries]);

    useEffect(() => {
        setSearch("");
        setSelected(new Set());
    }, [path]);

    const refresh = () => client.invalidateQueries({ queryKey: store.key() });
    const here: Record<string, string> = path ? { path } : {};
    const close = () => show(here);

    const upload = (files: NamedFile[]) => queue.add(store, files.map(({ name: file, ...rest }) => ({ name: path + file, ...rest })));
    const uploadButton = (label: string) => (
        <FileTrigger allowsMultiple onSelect={(files) => files && upload([...files].map((file) => ({ name: file.name, file })))}>
            <Button size="sm" iconLeading={UploadCloud02}>
                {label}
            </Button>
        </FileTrigger>
    );

    const chosen = useMemo(() => rows.filter((row) => selected.has(row.name)), [rows, selected]);
    const hasFolder = chosen.some(isFolder);
    const only = chosen.length === 1 ? chosen[0] : undefined;

    const createNamed = async (folder: string) => {
        await store.createFolder(path + folder);
        // A search could hide the new folder.
        setSearch("");
        await refresh();
        showDone(`Created ${folder}`);
    };

    const renameSelected = async (newName: string) => {
        if (!only) return;
        await store.move(only, shown, newName);
        setSelected(new Set());
        // The search could hide the new name, and the folder can be another than the open one.
        setSearch("");
        const folder: Record<string, string> = shown.path ? { path: shown.path } : {};
        if (openFile === only.name) show({ ...folder, [one]: shown.path + newName });
        else if (shown.path !== path) show(folder);
        await refresh();
        showDone(`Renamed to ${newName}`);
    };

    const moveSelected = async (to: Place) => {
        const result = await runAll(chosen, nameOf, (entry) => store.move(entry, to, lastPart(entry.name)));
        setSelected(new Set());
        if (openFile && chosen.some((entry) => entry.name === openFile)) close();
        await Promise.all([refresh(), client.invalidateQueries({ queryKey: storeKey(kind, to.container) })]);
        showResult(result, "Moved", "item");
    };

    const deleteSelected = async () => {
        const below = await Promise.all(chosen.filter(isFolder).map((folder) => store.listBelow(folder.name)));
        const steps = deletionSteps(chosen, below.flat());
        const files = await runAll(steps.files, String, store.deleteFile);
        // One at a time, because a folder has to be gone before the one around it.
        const folders = await runAll(steps.folders, String, store.deleteFolder, 1);
        setSelected(new Set());
        if (openFile && steps.files.includes(openFile)) close();
        await refresh();
        const result = { done: files.done + folders.done, failed: [...files.failed, ...folders.failed] };
        showResult(result, "Deleted", steps.folders.length ? "item" : one);
    };

    const base = `/${kind}/${name}`;
    const folders = crumbsOf(path).map(({ name: folder, path: folderPath }) => ({ name: folder || "/", href: `${base}?${new URLSearchParams({ path: folderPath })}` }));

    return (
        <>
            <TopBar crumbs={[{ name: type.title, href: `/${kind}` }, { name, href: base }, ...folders]} onRefresh={() => void refresh()} isRefreshing={isRefreshing}>
                <Button size="sm" color="secondary" iconLeading={InfoCircle} onPress={() => (isDetails ? close() : show({ ...here, details: "1" }))}>
                    Details
                </Button>
                {canWrite && (
                    <>
                        <Button size="sm" color="secondary" iconLeading={FolderPlus} onPress={() => setDialog("folder")}>
                            New folder
                        </Button>
                        {uploadButton("Upload")}
                    </>
                )}
            </TopBar>
            <Body>
                <DropZone
                    aria-label="Upload files"
                    isDisabled={!canWrite}
                    getDropOperation={() => "copy"}
                    onDrop={({ items }) => void readDropped(items).then(upload)}
                    className="relative flex min-w-0 flex-1 outline-hidden"
                >
                    {({ isDropTarget }) => (
                        <>
                            <Card>
                                <CardBar>
                                    <Input
                                        size="sm"
                                        icon={SearchLg}
                                        aria-label="Find by start of name"
                                        placeholder="Find by start of name"
                                        value={search}
                                        onChange={(text) => {
                                            setSearch(text);
                                            setSelected(new Set());
                                        }}
                                        className="max-w-80"
                                    />
                                </CardBar>
                                {isLoading ? (
                                    <TableSkeleton columns={columns.length} />
                                ) : error ? (
                                    <ErrorMessage error={error} onRetry={() => void refresh()} />
                                ) : rows.length === 0 && !onMore ? (
                                    searched ? (
                                        <Message icon={SearchLg} title="Nothing found" text={`No name here starts with "${searched}".`}>
                                            <Button size="sm" color="secondary" onPress={() => setSearch("")}>
                                                Clear search
                                            </Button>
                                        </Message>
                                    ) : (
                                        <Message
                                            icon={UploadCloud02}
                                            title={path ? "This folder is empty" : `This ${type.one} is empty`}
                                            text={canWrite ? "Drop files here, or choose them from your computer." : "Your role can read what others put here."}
                                        >
                                            {canWrite && uploadButton("Upload files")}
                                        </Message>
                                    )
                                ) : (
                                    <DataTable
                                        label={`${one === "blob" ? "Blobs" : "Files"} in ${name}/${path}`}
                                        columns={columns}
                                        rows={rows}
                                        keyOf={nameOf}
                                        nameOf={nameOf}
                                        isPinned={isFolder}
                                        onOpen={(entry) => show(entry.kind === "folder" ? { path: entry.name } : { ...here, [one]: entry.name })}
                                        openKey={openFile ?? undefined}
                                        selected={selected}
                                        onSelect={setSelected}
                                        sort={sort}
                                        onSort={setSort}
                                        onMore={onMore}
                                        isLoadingMore={isLoadingMore}
                                    />
                                )}
                                <SelectionBar count={chosen.length} onClear={() => setSelected(new Set())}>
                                    {!hasFolder && (
                                        <Button
                                            size="xs"
                                            color="secondary"
                                            iconLeading={Download01}
                                            onPress={() => void downloadAll(chosen.map((entry) => ({ url: store.url(entry.name), name: lastPart(entry.name) })))}
                                        >
                                            Download
                                        </Button>
                                    )}
                                    {canWrite && (
                                        <>
                                            {only && (
                                                <Button size="xs" color="secondary" iconLeading={Edit01} onPress={() => setDialog("rename")}>
                                                    Rename
                                                </Button>
                                            )}
                                            <Button size="xs" color="secondary" iconLeading={CornerUpRight} onPress={() => setDialog("move")}>
                                                Move
                                            </Button>
                                            <Button size="xs" color="secondary-destructive" iconLeading={Trash01} onPress={() => setDialog("delete")}>
                                                Delete
                                            </Button>
                                        </>
                                    )}
                                </SelectionBar>
                            </Card>
                            {isDropTarget && (
                                <div className="pointer-events-none absolute inset-0 z-20 flex items-center justify-center rounded-xl border-2 border-dashed border-brand bg-primary/90 text-sm font-semibold text-brand-secondary">
                                    Drop to upload to {name}/{path}
                                </div>
                            )}
                        </>
                    )}
                </DropZone>
                {openFile ? renderFile(openFile, close) : isDetails && renderDetails(close)}
            </Body>
            {dialog === "folder" && (
                <PathNameDialog title="New folder" text={`In ${name}/${path}`} rule={store.rule} submitLabel="Create folder" onSubmit={createNamed} onClose={closeDialog} />
            )}
            {dialog === "rename" && only && (
                <PathNameDialog
                    title={`Rename ${only.kind}`}
                    text={`${moveText}${only.kind === "folder" ? " Everything in the folder goes along." : ""}`}
                    rule={store.rule}
                    submitLabel="Rename"
                    current={lastPart(only.name)}
                    onSubmit={renameSelected}
                    onClose={closeDialog}
                />
            )}
            {dialog === "move" && (
                <MoveDialog
                    kind={kind}
                    from={shown}
                    chosen={chosen}
                    text={`Open the folder where it should go. ${moveText}`}
                    onMove={moveSelected}
                    onClose={closeDialog}
                />
            )}
            {dialog === "delete" && (
                <DeleteDialog
                    title={`Delete ${countOf(chosen.length, "item")}?`}
                    text={hasFolder ? "Folders are deleted with everything inside. This cannot be undone." : deleteText}
                    submitLabel={`Delete ${countOf(chosen.length, "item")}`}
                    onDelete={deleteSelected}
                    onClose={closeDialog}
                />
            )}
        </>
    );
}
