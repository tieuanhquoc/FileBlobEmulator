import { type FormEvent, useMemo, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { FilterLines, Plus, Table as TableIcon, Trash01 } from "@untitledui/icons";
import type { EdmType, EdmValue, Entity } from "@/api/entity";
import { deleteEntity, queryEntities } from "@/api/tables";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { countOf, formatTime } from "@/lib/format";
import { resourceKey } from "@/lib/resources";
import { runAll } from "@/lib/run-all";
import { useRights, useSession } from "@/lib/session-context";
import { showDone, showResult } from "@/lib/toast";
import { useAddress } from "@/lib/use-address";
import { useList } from "@/lib/use-list";
import { type Column, DataTable, TableSkeleton } from "@/ui/data-table";
import { DeleteDialog } from "@/ui/delete-dialog";
import { ErrorMessage, Message } from "@/ui/message";
import { SelectionBar } from "@/ui/selection-bar";
import { Body, Card, CardBar, TopBar } from "@/ui/top-bar";
import { EntityDialog, EntityView } from "./entity-dialog";

const keyOf = ({ partitionKey, rowKey }: Entity) => JSON.stringify([partitionKey, rowKey]);
const nameOf = ({ partitionKey, rowKey }: Entity) => `${partitionKey}, ${rowKey}`;

function Value({ value }: { value: EdmValue | undefined }) {
    if (!value) return <span className="text-quaternary">–</span>;
    const { type, text } = value;
    if (type === "Boolean") {
        return (
            <Badge type="modern" size="sm">
                {text}
            </Badge>
        );
    }
    return (
        <span className="truncate" title={`${type}: ${text}`}>
            {type === "DateTime" ? formatTime(new Date(text)) : text}
        </span>
    );
}

/** Pixels that a whole value of these types needs. */
const minWidths: Partial<Record<EdmType, number>> = { DateTime: 185, Int64: 185, Guid: 300, String: 160 };

/** Entities of one table can have different properties, so the columns are all that occur in the loaded ones. */
function columnsOf(entities: Entity[]): Column<Entity>[] {
    const widths = new Map<string, number>();
    for (const { properties } of entities) {
        for (const [name, { type }] of Object.entries(properties)) widths.set(name, Math.max(widths.get(name) ?? 0, minWidths[type] ?? 130));
    }
    const key = (id: "partitionKey" | "rowKey", label: string): Column<Entity> => ({
        id,
        label,
        minWidth: 140,
        render: (entity) => <span className="truncate font-medium text-primary">{entity[id]}</span>,
    });
    return [
        key("partitionKey", "PartitionKey"),
        key("rowKey", "RowKey"),
        ...[...widths].map(([name, minWidth]): Column<Entity> => ({ id: `property:${name}`, label: name, minWidth, render: ({ properties }) => <Value value={properties[name]} /> })),
        { id: "timestamp", label: "Timestamp", minWidth: minWidths.DateTime, render: ({ timestamp }) => timestamp && formatTime(new Date(timestamp)) },
    ];
}

type OpenDialog = { kind: "add" } | { kind: "edit" | "delete"; entity: Entity } | { kind: "delete selected" };

export function TableScreen({ name }: { name: string }) {
    const { account } = useSession();
    const { canWrite } = useRights("tables", name);
    const client = useQueryClient();
    const [parameters, show] = useAddress();
    const filter = parameters.get("filter") ?? "";
    const [typed, setTyped] = useState(filter);
    const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
    const [dialog, setDialog] = useState<OpenDialog>();
    const { rows, isLoading, isRefreshing, error, onMore, isLoadingMore } = useList(resourceKey("tables", name, "entities", filter), (next, signal) =>
        queryEntities(account, name, filter, next, signal),
    );
    const columns = useMemo(() => columnsOf(rows), [rows]);
    const refresh = () => client.invalidateQueries({ queryKey: resourceKey("tables", name) });
    const closeDialog = () => setDialog(undefined);

    const apply = (text: string) => {
        setTyped(text);
        setSelected(new Set());
        show(text.trim() ? { filter: text.trim() } : {});
    };
    const submit = (event: FormEvent) => {
        event.preventDefault();
        apply(typed);
    };

    const chosen = rows.filter((entity) => selected.has(keyOf(entity)));
    const what = countOf(chosen.length, "entity", "entities");

    const deleteSelected = async () => {
        const result = await runAll(chosen, nameOf, (entity) => deleteEntity(account, name, entity));
        setSelected(new Set());
        await refresh();
        showResult(result, "Deleted", "entity", "entities");
    };
    const deleteOne = async (entity: Entity) => {
        await deleteEntity(account, name, entity);
        await refresh();
        showDone("Entity deleted");
    };

    const addButton = canWrite && (
        <Button size="sm" iconLeading={Plus} onPress={() => setDialog({ kind: "add" })}>
            Add entity
        </Button>
    );
    const clearButton = (
        <Button size="sm" color="secondary" onPress={() => apply("")}>
            Clear filter
        </Button>
    );

    return (
        <>
            <TopBar crumbs={[{ name: "Tables", href: "/tables" }, { name }]} onRefresh={() => void refresh()} isRefreshing={isRefreshing}>
                {addButton}
            </TopBar>
            <Body>
                <Card>
                    <CardBar>
                        <form onSubmit={submit} className="flex min-w-0 flex-1 items-center gap-2">
                            <Input
                                size="sm"
                                icon={FilterLines}
                                aria-label="Filter"
                                placeholder="Filter, for example PartitionKey eq 'VN' and Paid eq true"
                                value={typed}
                                onChange={setTyped}
                                inputClassName="font-mono text-xs"
                                spellCheck="false"
                                autoComplete="off"
                                className="min-w-0 flex-1"
                            />
                            {filter && clearButton}
                            <Button size="sm" color="secondary" type="submit">
                                Apply
                            </Button>
                        </form>
                    </CardBar>
                    {isLoading ? (
                        <TableSkeleton columns={5} />
                    ) : error ? (
                        <ErrorMessage error={error} onRetry={() => void refresh()} />
                    ) : rows.length === 0 && !onMore ? (
                        filter ? (
                            <Message icon={FilterLines} title="Nothing found" text="No entity matches this filter.">
                                {clearButton}
                            </Message>
                        ) : (
                            <Message icon={TableIcon} title="No entities yet" text="Every entity needs a partition key and a row key.">
                                {addButton}
                            </Message>
                        )
                    ) : (
                        <DataTable
                            label={`Entities in ${name}`}
                            columns={columns}
                            rows={rows}
                            keyOf={keyOf}
                            nameOf={nameOf}
                            onOpen={(entity) => setDialog({ kind: "edit", entity })}
                            selected={selected}
                            onSelect={canWrite ? setSelected : undefined}
                            onMore={onMore}
                            isLoadingMore={isLoadingMore}
                        />
                    )}
                    <SelectionBar count={chosen.length} onClear={() => setSelected(new Set())}>
                        <Button size="xs" color="secondary-destructive" iconLeading={Trash01} onPress={() => setDialog({ kind: "delete selected" })}>
                            Delete
                        </Button>
                    </SelectionBar>
                </Card>
            </Body>
            {dialog?.kind === "add" && <EntityDialog table={name} sample={rows[0]} onSaved={refresh} onClose={closeDialog} />}
            {dialog?.kind === "edit" && !canWrite && <EntityView entity={dialog.entity} onClose={closeDialog} />}
            {dialog?.kind === "edit" && canWrite && (
                <EntityDialog
                    key={dialog.entity.etag}
                    table={name}
                    entity={dialog.entity}
                    onSaved={refresh}
                    onDelete={() => setDialog({ kind: "delete", entity: dialog.entity })}
                    onClose={closeDialog}
                />
            )}
            {dialog?.kind === "delete" && (
                <DeleteDialog
                    title="Delete this entity?"
                    text={`${nameOf(dialog.entity)}. This cannot be undone.`}
                    submitLabel="Delete entity"
                    onDelete={() => deleteOne(dialog.entity)}
                    onClose={closeDialog}
                />
            )}
            {dialog?.kind === "delete selected" && (
                <DeleteDialog
                    title={`Delete ${what}?`}
                    text="This cannot be undone."
                    submitLabel={`Delete ${what}`}
                    onDelete={deleteSelected}
                    onClose={closeDialog}
                />
            )}
        </>
    );
}
