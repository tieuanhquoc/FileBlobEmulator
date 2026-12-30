import type { ReactNode } from "react";
import { ChevronRight, Container, Folder } from "@untitledui/icons";
import { listContainers } from "@/api/blobs";
import type { Place } from "@/api/entries";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { openStore, type StoreKind } from "@/lib/file-store";
import { mergeFolders } from "@/lib/folders";
import { crumbsOf, lastPart } from "@/lib/names";
import { resourceKey } from "@/lib/resources";
import { includes, roleFor } from "@/lib/rights";
import { useSession } from "@/lib/session-context";
import { useList } from "@/lib/use-list";
import { ErrorMessage } from "@/ui/message";

interface FolderBrowserProps {
    label: string;
    /** Only another container can be chosen. Nothing can go from one file share into another. */
    kind?: StoreKind;
    /** What is open. Nothing while a container is being chosen. */
    place: Place | undefined;
    onOpen: (place: Place | undefined) => void;
    /** Folders that cannot be chosen, as complete names. */
    hidden?: string[];
    /** Containers and folders that do not exist yet and are offered too. */
    added?: Place[];
    /** Whether the open container does not exist yet. */
    isNew?: boolean;
    children?: ReactNode;
}

const none: never[] = [];

/** Goes through the containers and folders of this server, or the folders of one file share, to choose one. */
export function FolderBrowser({ label, kind = "containers", place, onOpen, hidden = none, added = none, isNew, children }: FolderBrowserProps) {
    const openFolder = (path: string) => onOpen({ container: place!.container, path });
    // One level below the open folder.
    const addedFolders = added
        .filter(({ container, path }) => place && container === place.container && path !== place.path && path === place.path + lastPart(path) + "/")
        .map(({ path }) => path);
    return (
        <div className="overflow-hidden rounded-lg ring-1 ring-secondary">
            <nav aria-label={label} className="flex flex-wrap items-center gap-1 border-b border-secondary px-3 py-2 text-sm">
                {kind === "containers" && (
                    <Step isLast={!place} onOpen={() => onOpen(undefined)}>
                        Containers
                    </Step>
                )}
                {place && (
                    <Step isLast={!place.path} onOpen={() => openFolder("")}>
                        {place.container}
                    </Step>
                )}
                {place &&
                    crumbsOf(place.path).map(({ name, path }) => (
                        <Step key={path} isLast={path === place.path} onOpen={() => openFolder(path)}>
                            {name || "/"}
                        </Step>
                    ))}
            </nav>
            {!place ? (
                <Containers added={added.map(({ container }) => container)} onOpen={(container) => onOpen({ container, path: "" })} />
            ) : isNew ? (
                <Choices list={nothingToLoad} names={none} added={addedFolders} {...folderTexts} onOpen={openFolder} />
            ) : (
                <Folders key={`${place.container}/${place.path}`} kind={kind} place={place} hidden={hidden} added={addedFolders} onOpen={openFolder} />
            )}
            {children && <div className="border-t border-secondary p-2">{children}</div>}
        </div>
    );
}

function Step({ isLast, onOpen, children }: { isLast: boolean; onOpen: () => void; children: ReactNode }) {
    if (isLast) {
        return (
            <span aria-current="location" className="font-semibold wrap-anywhere text-primary">
                {children}
            </span>
        );
    }
    return (
        <>
            <button
                type="button"
                onClick={onOpen}
                className="cursor-pointer rounded font-medium wrap-anywhere text-tertiary outline-focus-ring hover:text-tertiary_hover focus-visible:outline-2"
            >
                {children}
            </button>
            <ChevronRight aria-hidden="true" className="size-4 shrink-0 text-fg-quaternary" />
        </>
    );
}

const folderTexts = { labelOf: (name: string) => lastPart(name) || "/", icon: Folder, emptyText: "No folders in here." };

interface FoldersProps {
    kind: StoreKind;
    place: Place;
    hidden: string[];
    added: string[];
    onOpen: (path: string) => void;
}

function Folders({ kind, place, hidden, added, onOpen }: FoldersProps) {
    const { account } = useSession();
    const store = openStore(account, kind, place.container);
    // The same list as on the screen of the container, which has often loaded it already.
    const list = useList(store.key("list", place.path), (next, signal) => store.list(place.path, next, signal));
    const names = mergeFolders(list.rows)
        .filter((entry) => entry.kind === "folder" && !hidden.includes(entry.name))
        .map((entry) => entry.name);
    return <Choices list={list} names={names} added={added} {...folderTexts} onOpen={onOpen} />;
}

function Containers({ added, onOpen }: { added: string[]; onOpen: (name: string) => void }) {
    const session = useSession();
    const list = useList(resourceKey("containers", "all", "names"), (next, signal) => listContainers(session.account, "", next, signal));
    // Something is put into the one that is chosen here.
    const names = list.rows.map(({ name }) => name).filter((name) => includes(roleFor(session, "blob", name), "Writer"));
    return <Choices list={list} names={names} added={added} labelOf={String} icon={Container} emptyText="No containers." onOpen={onOpen} />;
}

type ListState = Pick<ReturnType<typeof useList>, "isLoading" | "error" | "onRetry" | "onMore" | "isLoadingMore">;

const nothingToLoad: ListState = { isLoading: false, error: null, onRetry: () => {}, onMore: undefined, isLoadingMore: false };

interface ChoicesProps {
    list: ListState;
    names: string[];
    added: string[];
    labelOf: (name: string) => string;
    icon: typeof Folder;
    emptyText: string;
    onOpen: (name: string) => void;
}

function Choices({ list, names, added, labelOf, icon: Icon, emptyText, onOpen }: ChoicesProps) {
    const { isLoading, error, onRetry, onMore, isLoadingMore } = list;
    const stored = new Set(names);
    const rows = [...new Set([...names, ...added])].sort((one, other) => one.localeCompare(other));
    const note = isLoading ? "Loading…" : rows.length === 0 && !onMore ? emptyText : undefined;
    return (
        <div className="h-60 overflow-y-auto p-1">
            {error ? (
                <ErrorMessage error={error} onRetry={onRetry} />
            ) : (
                <>
                    <ul>
                        {rows.map((name) => (
                            <li key={name}>
                                <button
                                    type="button"
                                    onClick={() => onOpen(name)}
                                    className="flex w-full cursor-pointer items-center gap-2.5 rounded-md px-2 py-1.5 text-left text-sm font-medium text-primary outline-focus-ring hover:bg-primary_hover focus-visible:outline-2 focus-visible:-outline-offset-2"
                                >
                                    <Icon aria-hidden="true" className="size-4 shrink-0 text-fg-brand-secondary" />
                                    <span className="truncate">{labelOf(name)}</span>
                                    {/* While more can be loaded, it may still turn out to exist. */}
                                    {!stored.has(name) && !isLoading && !onMore && (
                                        <Badge type="modern" size="sm">
                                            New
                                        </Badge>
                                    )}
                                </button>
                            </li>
                        ))}
                    </ul>
                    {note && <p className="px-2 py-1.5 text-sm text-tertiary">{note}</p>}
                    {onMore && (
                        <Button size="xs" color="link-color" className="m-2" onPress={onMore} isLoading={isLoadingMore}>
                            Load more
                        </Button>
                    )}
                </>
            )}
        </div>
    );
}
