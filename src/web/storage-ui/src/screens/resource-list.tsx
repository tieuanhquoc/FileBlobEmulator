import { type ReactNode, useMemo, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Plus, SearchLg, Trash01, Users01 } from "@untitledui/icons";
import type { SortDescriptor } from "react-aria-components";
import { useLocation } from "wouter";
import { countMessages } from "@/api/queues";
import type { Session } from "@/api/session";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { countOf, formatAge, formatQuota, formatTime } from "@/lib/format";
import type { ResourceKind } from "@/lib/names";
import { type Resource, resourceKey, resourceTypes } from "@/lib/resources";
import { canCreateIn, includes, roleFor } from "@/lib/rights";
import { runAll } from "@/lib/run-all";
import { useSession } from "@/lib/session-context";
import { showResult } from "@/lib/toast";
import { useDebounced } from "@/lib/use-debounced";
import { useList } from "@/lib/use-list";
import { type Column, DataTable, TableSkeleton } from "@/ui/data-table";
import { DeleteDialog } from "@/ui/delete-dialog";
import { ErrorMessage, Message } from "@/ui/message";
import { SelectionBar } from "@/ui/selection-bar";
import { Body, Card, CardBar, TopBar } from "@/ui/top-bar";
import { AccessBadge } from "./access-choice";
import { BucketCell, useHasBuckets } from "./bucket-choice";
import { CreateResourceDialog } from "./create-resource-dialog";
import { RoleBadge } from "./role-choice";
import { WhoHasAccess } from "./who-has-access";

export const LeaseBadge = () => (
    <Badge type="modern" size="sm">
        Leased
    </Badge>
);

export const NameCell = ({ icon, children }: { icon: ReactNode; children: ReactNode }) => (
    <span className="flex min-w-0 items-center gap-2.5 font-medium text-primary">
        {icon}
        <span className="truncate">{children}</span>
    </span>
);

/** One request per queue, so it is made only for the rows in view. */
function MessageCount({ queue }: { queue: string }) {
    const { account } = useSession();
    const { data, isPending } = useQuery({
        queryKey: resourceKey("queues", queue, "count"),
        queryFn: ({ signal }) => countMessages(account, queue, signal),
    });
    return isPending ? <span className="text-quaternary">…</span> : (data?.toLocaleString("en") ?? "–");
}

function columnsOf(kind: ResourceKind, session: Session, hasBuckets: boolean): Column<Resource>[] {
    const [name, ...others] = ownColumnsOf(kind, hasBuckets);
    if (session.isAdmin) return [name!, ...others];
    const roleOf = (row: Resource) => roleFor(session, resourceTypes[kind].service, row.name);
    const role: Column<Resource> = { id: "role", label: "Your role", minWidth: 110, sortValue: (row) => roleOf(row) ?? "", render: (row) => <RoleBadge role={roleOf(row)} /> };
    return [name!, role, ...others];
}

function ownColumnsOf(kind: ResourceKind, hasBuckets: boolean): Column<Resource>[] {
    const Icon = resourceTypes[kind].icon;
    const name: Column<Resource> = {
        id: "name",
        label: "Name",
        width: "2fr",
        minWidth: 200,
        sortValue: (row) => row.name,
        render: (row) => <NameCell icon={<Icon className="size-4 shrink-0 text-fg-quaternary" />}>{row.name}</NameCell>,
    };
    const lease: Column<Resource> = { id: "lease", label: "Lease", render: (row) => (row.isLeased ? <LeaseBadge /> : <span className="text-quaternary">None</span>) };
    if (kind === "tables") return [name];
    if (kind === "queues") return [name, { id: "messages", label: "Messages, approximate", minWidth: 180, isNumber: true, render: (row) => <MessageCount queue={row.name} /> }];
    const modified: Column<Resource> = {
        id: "modified",
        label: "Last modified",
        minWidth: 130,
        sortValue: (row) => row.lastModified?.getTime() ?? 0,
        render: (row) => row.lastModified && <span title={formatTime(row.lastModified)}>{formatAge(row.lastModified)}</span>,
    };
    if (kind === "shares") {
        return [
            name,
            { id: "quota", label: "Size limit", minWidth: 120, isNumber: true, sortValue: (row) => row.quota ?? 0, render: (row) => row.quota && formatQuota(row.quota) },
            lease,
            modified,
        ];
    }
    return [
        name,
        { id: "access", label: "Public access", minWidth: 150, sortValue: (row) => row.access ?? "", render: (row) => <AccessBadge access={row.access ?? "none"} /> },
        ...(hasBuckets ? [{ id: "bucket", label: "Bucket", minWidth: 150, render: (row: Resource) => <BucketCell container={row.name} /> }] : []),
        lease,
        modified,
    ];
}

const startSort: SortDescriptor = { column: "name", direction: "ascending" };

export function ResourceList({ kind }: { kind: ResourceKind }) {
    const session = useSession();
    const { account, isAdmin } = session;
    const client = useQueryClient();
    const [, navigate] = useLocation();
    const { service, one, many, title, icon, emptyText, list, delete: remove } = resourceTypes[kind];
    const canCreate = canCreateIn(session, service);
    const [search, setSearch] = useState("");
    const [sort, setSort] = useState(startSort);
    const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
    const [dialog, setDialog] = useState<"new" | "delete" | "access">();
    const prefix = useDebounced(search.trim());
    const { rows, isLoading, isRefreshing, error, onMore, isLoadingMore } = useList(resourceKey(kind, prefix), (next, signal) => list(account, prefix, next, signal));
    const hasBuckets = useHasBuckets();
    const columns = useMemo(() => columnsOf(kind, session, hasBuckets), [kind, session, hasBuckets]);
    const canManage = (name: string) => includes(roleFor(session, service, name), "Manager");

    const refresh = () => client.invalidateQueries({ queryKey: resourceKey(kind) });
    const names = [...selected];
    const what = countOf(names.length, one, many);

    const deleteSelected = async () => {
        const result = await runAll(names, String, (name) => remove(account, name));
        setSelected(new Set());
        await refresh();
        showResult(result, "Deleted", one, many);
    };

    const newButton = canCreate && (
        <Button size="sm" iconLeading={Plus} onPress={() => setDialog("new")}>
            {`New ${one}`}
        </Button>
    );

    return (
        <>
            <TopBar crumbs={[{ name: title }]} onRefresh={() => void refresh()} isRefreshing={isRefreshing}>
                {newButton}
            </TopBar>
            <Body>
                <Card>
                    <CardBar>
                        <Input
                            size="sm"
                            icon={SearchLg}
                            aria-label="Find by start of name"
                            placeholder={`Find ${many} by start of name`}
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
                        prefix ? (
                            <Message icon={SearchLg} title="Nothing found" text={`No ${one} here starts with "${prefix}".`}>
                                <Button size="sm" color="secondary" onPress={() => setSearch("")}>
                                    Clear search
                                </Button>
                            </Message>
                        ) : (
                            <Message icon={icon} title={`No ${many} yet`} text={isAdmin || canCreate ? emptyText : `None of the ${many} that you have access to exists.`}>
                                {newButton}
                            </Message>
                        )
                    ) : (
                        <DataTable
                            label={title}
                            columns={columns}
                            rows={rows}
                            keyOf={(row) => row.name}
                            nameOf={(row) => row.name}
                            onOpen={(row) => navigate(`/${kind}/${row.name}`)}
                            selected={selected}
                            onSelect={rows.some((row) => canManage(row.name)) ? setSelected : undefined}
                            sort={sort}
                            onSort={setSort}
                            onMore={onMore}
                            isLoadingMore={isLoadingMore}
                        />
                    )}
                    <SelectionBar count={selected.size} onClear={() => setSelected(new Set())}>
                        {isAdmin && names.length === 1 && (
                            <Button size="xs" color="secondary" iconLeading={Users01} onPress={() => setDialog("access")}>
                                Who has access
                            </Button>
                        )}
                        {names.every(canManage) ? (
                            <Button size="xs" color="secondary-destructive" iconLeading={Trash01} onPress={() => setDialog("delete")}>
                                Delete
                            </Button>
                        ) : (
                            <span className="text-sm text-tertiary">Your role cannot delete all of these</span>
                        )}
                    </SelectionBar>
                </Card>
            </Body>
            {dialog === "new" && <CreateResourceDialog kind={kind} onClose={() => setDialog(undefined)} />}
            {dialog === "access" && names[0] !== undefined && <WhoHasAccess kind={kind} name={names[0]} onClose={() => setDialog(undefined)} />}
            {dialog === "delete" && (
                <DeleteDialog
                    title={`Delete ${what}?`}
                    text="Everything inside is deleted too. This cannot be undone."
                    submitLabel={`Delete ${what}`}
                    confirmText={names.length === 1 ? names[0] : `delete ${names.length}`}
                    onDelete={deleteSelected}
                    onClose={() => setDialog(undefined)}
                />
            )}
        </>
    );
}
