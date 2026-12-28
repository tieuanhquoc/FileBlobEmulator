import { useEffect, useMemo, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { CornerUpRight, Download01, Edit01, FolderPlus, InfoCircle, SearchLg, Trash01, UploadCloud02 } from "@untitledui/icons";
import { DropZone, FileTrigger, type SortDescriptor } from "react-aria-components";
import { blobUrl, createFolder, deleteBlob, type Entry, listBelow, listEntries, moveEntry, type Place } from "@/api/blobs";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { containerKey } from "@/lib/blob-keys";
import { type NamedFile, readDropped } from "@/lib/dropped-files";
import { countOf, formatAge, formatSize, formatTime } from "@/lib/format";
import { deletionSteps, mergeFolders } from "@/lib/folders";
import { crumbsOf, lastPart } from "@/lib/names";
import { runAll } from "@/lib/run-all";
import { useSession } from "@/lib/session-context";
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
import { BlobPanel } from "./blob-panel";
import { useHasBuckets } from "./bucket-choice";
import { ContainerPanel } from "./container-panel";
import { FileIcon } from "./file-icon";
import { MoveDialog } from "./move-dialog";
import { PathNameDialog } from "./path-name-dialog";
import { LeaseBadge, NameCell } from "./resource-list";

const columns: Column<Entry>[] = [
    {
        id: "name",
        label: "Name",
        width: "3fr",
        minWidth: 190,
        sortValue: (entry) => entry.name,
        render: (entry) => <NameCell icon={<FileIcon name={entry.name} />}>{lastPart(entry.name) || "/"}</NameCell>,
    },
    {
        id: "type",
        label: "Type",
        minWidth: 80,
        render: (entry) =>
            entry.kind === "blob" && (
                <Badge type="modern" size="sm">
                    {entry.type}
                </Badge>
            ),
    },
    {
        id: "size",
        label: "Size",
        minWidth: 90,
        isNumber: true,
        sortValue: (entry) => (entry.kind === "blob" ? entry.size : 0),
        render: (entry) => entry.kind === "blob" && formatSize(entry.size),
    },
    {
        id: "contentType",
        label: "Content type",
        width: "2fr",
        minWidth: 130,
        sortValue: (entry) => (entry.kind === "blob" ? entry.contentType : ""),
        render: (entry) => entry.kind === "blob" && <span className="truncate">{entry.contentType}</span>,
    },
    {
        id: "modified",
        label: "Last modified",
        width: "2fr",
        minWidth: 130,
        sortValue: (entry) => (entry.kind === "blob" ? entry.lastModified.getTime() : 0),
        render: (entry) =>
            entry.kind === "blob" && (
                <span className="flex items-center gap-2" title={formatTime(entry.lastModified)}>
                    {formatAge(entry.lastModified)}
                    {entry.isLeased && <LeaseBadge />}
                </span>
            ),
    },
];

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

export function ContainerScreen({ name }: { name: string }) {
    const { account } = useSession();
    const client = useQueryClient();
    const queue = useUploadQueue();
    const [parameters, show] = useAddress();
    const path = parameters.get("path") ?? "";
    const openBlob = parameters.get("blob");
    const isDetails = parameters.has("details");
    const [search, setSearch] = useState("");
    const [sort, setSort] = useState<SortDescriptor>({ column: "name", direction: "ascending" });
    const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
    const [dialog, setDialog] = useState<"folder" | "rename" | "move" | "delete">();
    const closeDialog = () => setDialog(undefined);
    const isInS3 = useHasBuckets();
    const searched = useDebounced(search);
    const prefix = path + searched;
    // A search with a slash shows what is in another folder than the open one.
    const shown: Place = { container: name, path: prefix.slice(0, prefix.lastIndexOf("/") + 1) };
    const { rows: entries, isLoading, isRefreshing, error, onMore, isLoadingMore } = useList(containerKey(name, "list", prefix), (next, signal) =>
        listEntries(account, name, prefix, next, signal),
    );
    const rows = useMemo(() => mergeFolders(entries), [entries]);

    useEffect(() => {
        setSearch("");
        setSelected(new Set());
    }, [path]);

    const refresh = () => client.invalidateQueries({ queryKey: containerKey(name) });
    const here: Record<string, string> = path ? { path } : {};
    const close = () => show(here);

    const upload = (files: NamedFile[]) => queue.add(name, files.map(({ name: file, ...rest }) => ({ name: path + file, ...rest })));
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
    const moveText = `Snapshots go along, and nothing is replaced.${isInS3 ? " In S3 the content stays in its old folder and bucket." : ""}`;

    const createNamed = async (folder: string) => {
        await createFolder(account, name, path + folder);
        // A search could hide the new folder.
        setSearch("");
        await refresh();
        showDone(`Created ${folder}`);
    };

    const renameSelected = async (newName: string) => {
        if (!only) return;
        await moveEntry(account, name, only, shown, newName);
        setSelected(new Set());
        // The search could hide the new name, and the folder can be another than the open one.
        setSearch("");
        const folder: Record<string, string> = shown.path ? { path: shown.path } : {};
        if (openBlob === only.name) show({ ...folder, blob: shown.path + newName });
        else if (shown.path !== path) show(folder);
        await refresh();
        showDone(`Renamed to ${newName}`);
    };

    const moveSelected = async (to: Place) => {
        const result = await runAll(chosen, nameOf, (entry) => moveEntry(account, name, entry, to, lastPart(entry.name)));
        setSelected(new Set());
        if (openBlob && chosen.some((entry) => entry.name === openBlob)) close();
        await Promise.all([refresh(), client.invalidateQueries({ queryKey: containerKey(to.container) })]);
        showResult(result, "Moved", "item");
    };

    const deleteSelected = async () => {
        const below = await Promise.all(chosen.filter(isFolder).map((folder) => listBelow(account, name, folder.name)));
        const steps = deletionSteps(chosen, below.flat());
        const remove = (blob: string) => deleteBlob(account, name, blob);
        const blobs = await runAll(steps.blobs, String, remove);
        // One at a time, because a folder has to be gone before the one around it.
        const folders = await runAll(steps.folders, String, remove, 1);
        setSelected(new Set());
        if (openBlob && steps.blobs.includes(openBlob)) close();
        await refresh();
        const result = { done: blobs.done + folders.done, failed: [...blobs.failed, ...folders.failed] };
        showResult(result, "Deleted", steps.folders.length ? "item" : "blob");
    };

    const base = `/containers/${name}`;
    const folders = crumbsOf(path).map(({ name: folder, path: folderPath }) => ({ name: folder || "/", href: `${base}?${new URLSearchParams({ path: folderPath })}` }));

    return (
        <>
            <TopBar crumbs={[{ name: "Containers", href: "/containers" }, { name, href: base }, ...folders]} onRefresh={() => void refresh()} isRefreshing={isRefreshing}>
                <Button size="sm" color="secondary" iconLeading={InfoCircle} onPress={() => (isDetails ? close() : show({ ...here, details: "1" }))}>
                    Details
                </Button>
                <Button size="sm" color="secondary" iconLeading={FolderPlus} onPress={() => setDialog("folder")}>
                    New folder
                </Button>
                {uploadButton("Upload")}
            </TopBar>
            <Body>
                <DropZone
                    aria-label="Upload files"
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
                                            title={path ? "This folder is empty" : "This container is empty"}
                                            text="Drop files here, or choose them from your computer."
                                        >
                                            {uploadButton("Upload files")}
                                        </Message>
                                    )
                                ) : (
                                    <DataTable
                                        label={`Blobs in ${name}/${path}`}
                                        columns={columns}
                                        rows={rows}
                                        keyOf={nameOf}
                                        nameOf={nameOf}
                                        isPinned={isFolder}
                                        onOpen={(entry) => show(entry.kind === "folder" ? { path: entry.name } : { ...here, blob: entry.name })}
                                        openKey={openBlob ?? undefined}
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
                                            onPress={() =>
                                                void downloadAll(chosen.map((entry) => ({ url: blobUrl(account, name, entry.name), name: lastPart(entry.name) })))
                                            }
                                        >
                                            Download
                                        </Button>
                                    )}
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
                {openBlob ? (
                    <BlobPanel key={openBlob} container={name} name={openBlob} onClose={close} />
                ) : (
                    isDetails && <ContainerPanel name={name} onClose={close} />
                )}
            </Body>
            {dialog === "folder" && (
                <PathNameDialog title="New folder" text={`In ${name}/${path}`} submitLabel="Create folder" onSubmit={createNamed} onClose={closeDialog} />
            )}
            {dialog === "rename" && only && (
                <PathNameDialog
                    title={`Rename ${only.kind}`}
                    text={`${moveText}${only.kind === "folder" ? " Everything in the folder goes along." : ""}`}
                    submitLabel="Rename"
                    current={lastPart(only.name)}
                    onSubmit={renameSelected}
                    onClose={closeDialog}
                />
            )}
            {dialog === "move" && (
                <MoveDialog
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
                    text={hasFolder ? "Folders are deleted with everything inside. This cannot be undone." : "Snapshots are deleted too. This cannot be undone."}
                    submitLabel={`Delete ${countOf(chosen.length, "item")}`}
                    onDelete={deleteSelected}
                    onClose={closeDialog}
                />
            )}
        </>
    );
}
