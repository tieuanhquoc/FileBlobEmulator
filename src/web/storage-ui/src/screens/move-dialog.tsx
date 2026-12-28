import { type ReactNode, useState } from "react";
import { ChevronRight, Container, Folder } from "@untitledui/icons";
import { type Entry, listContainers, listEntries, type Place } from "@/api/blobs";
import { Button } from "@/components/base/buttons/button";
import { containerKey } from "@/lib/blob-keys";
import { mergeFolders } from "@/lib/folders";
import { countOf } from "@/lib/format";
import { crumbsOf, lastPart } from "@/lib/names";
import { resourceKey } from "@/lib/resources";
import { useSession } from "@/lib/session-context";
import { useList } from "@/lib/use-list";
import { FormDialog } from "@/ui/form-dialog";
import { ErrorMessage } from "@/ui/message";

interface MoveDialogProps {
    from: Place;
    chosen: Entry[];
    text: string;
    onMove: (to: Place) => Promise<void>;
    onClose: () => void;
}

export function MoveDialog({ from, chosen, text, onMove, onClose }: MoveDialogProps) {
    // Nothing while a container is being chosen.
    const [to, setTo] = useState<Place | undefined>(from);
    const isHere = to?.container === from.container && to.path === from.path;
    return (
        <FormDialog
            title={`Move ${countOf(chosen.length, "item")}`}
            text={text}
            submitLabel="Move here"
            canSubmit={to !== undefined && !isHere}
            onSubmit={async () => to && (await onMove(to))}
            onClose={onClose}
        >
            <div className="overflow-hidden rounded-lg ring-1 ring-secondary">
                <nav aria-label="Move to" className="flex flex-wrap items-center gap-1 border-b border-secondary px-3 py-2 text-sm">
                    <Step isLast={!to} onOpen={() => setTo(undefined)}>
                        Containers
                    </Step>
                    {to && (
                        <Step isLast={!to.path} onOpen={() => setTo({ ...to, path: "" })}>
                            {to.container}
                        </Step>
                    )}
                    {to &&
                        crumbsOf(to.path).map(({ name, path }) => (
                            <Step key={path} isLast={path === to.path} onOpen={() => setTo({ ...to, path })}>
                                {name || "/"}
                            </Step>
                        ))}
                </nav>
                {to ? (
                    <Folders
                        key={`${to.container}/${to.path}`}
                        place={to}
                        // A folder cannot go into itself.
                        hidden={to.container === from.container ? chosen.map((entry) => entry.name) : []}
                        onOpen={(path) => setTo({ ...to, path })}
                    />
                ) : (
                    <Containers onOpen={(container) => setTo({ container, path: "" })} />
                )}
            </div>
        </FormDialog>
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

function Folders({ place, hidden, onOpen }: { place: Place; hidden: string[]; onOpen: (path: string) => void }) {
    const { account } = useSession();
    // The same list as on the screen of the container, which has often loaded it already.
    const list = useList(containerKey(place.container, "list", place.path), (next, signal) => listEntries(account, place.container, place.path, next, signal));
    const names = mergeFolders(list.rows)
        .filter((entry) => entry.kind === "folder" && !hidden.includes(entry.name))
        .map((entry) => entry.name)
        .sort((one, other) => one.localeCompare(other));
    return <Choices list={list} names={names} labelOf={(name) => lastPart(name) || "/"} icon={Folder} emptyText="No folders in here." onOpen={onOpen} />;
}

function Containers({ onOpen }: { onOpen: (name: string) => void }) {
    const { account } = useSession();
    const list = useList(resourceKey("containers", "all", "names"), (next, signal) => listContainers(account, "", next, signal));
    return <Choices list={list} names={list.rows.map(({ name }) => name)} labelOf={String} icon={Container} emptyText="No containers." onOpen={onOpen} />;
}

interface ChoicesProps {
    list: Omit<ReturnType<typeof useList>, "rows">;
    names: string[];
    labelOf: (name: string) => string;
    icon: typeof Folder;
    emptyText: string;
    onOpen: (name: string) => void;
}

function Choices({ list, names, labelOf, icon: Icon, emptyText, onOpen }: ChoicesProps) {
    const { isLoading, error, onRetry, onMore, isLoadingMore } = list;
    const note = isLoading ? "Loading…" : names.length === 0 && !onMore ? emptyText : undefined;
    return (
        <div className="h-60 overflow-y-auto p-1">
            {error ? (
                <ErrorMessage error={error} onRetry={onRetry} />
            ) : (
                <>
                    <ul>
                        {names.map((name) => (
                            <li key={name}>
                                <button
                                    type="button"
                                    onClick={() => onOpen(name)}
                                    className="flex w-full cursor-pointer items-center gap-2.5 rounded-md px-2 py-1.5 text-left text-sm font-medium text-primary outline-focus-ring hover:bg-primary_hover focus-visible:outline-2 focus-visible:-outline-offset-2"
                                >
                                    <Icon aria-hidden="true" className="size-4 shrink-0 text-fg-brand-secondary" />
                                    <span className="truncate">{labelOf(name)}</span>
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
