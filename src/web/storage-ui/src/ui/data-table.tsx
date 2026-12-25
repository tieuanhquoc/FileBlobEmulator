import { type ReactNode, useMemo } from "react";
import { type Selection, type SortDescriptor, TableLayout, Virtualizer } from "react-aria-components";
import { Table } from "@/components/application/table/table";
import { Button } from "@/components/base/buttons/button";
import { cx } from "@/utils/cx";

export interface Column<T> {
    id: string;
    label: string;
    /** Share of the free width, for example "2fr", or pixels. */
    width?: number | `${number}fr`;
    minWidth?: number;
    /** Makes the column sortable. */
    sortValue?: (row: T) => string | number;
    isNumber?: boolean;
    render: (row: T) => ReactNode;
}

interface DataTableProps<T> {
    /** Name of the table for screen readers. */
    label: string;
    columns: Column<T>[];
    rows: T[];
    keyOf: (row: T) => string;
    /** What a screen reader says for the row. */
    nameOf: (row: T) => string;
    /** These rows stay above the others in every order. */
    isPinned?: (row: T) => boolean;
    onOpen?: (row: T) => void;
    /** The row whose details are shown. */
    openKey?: string;
    selected?: ReadonlySet<string>;
    onSelect?: (keys: ReadonlySet<string>) => void;
    sort?: SortDescriptor;
    onSort?: (sort: SortDescriptor) => void;
    /** Loads the next page. Left out when everything is here. */
    onMore?: () => void;
    isLoadingMore?: boolean;
}

const rowHeight = 40;
const headingHeight = 36;

function sorted<T>(rows: T[], columns: Column<T>[], sort: SortDescriptor | undefined, isPinned?: (row: T) => boolean): T[] {
    const value = columns.find((column) => column.id === sort?.column)?.sortValue;
    const direction = sort?.direction === "descending" ? -1 : 1;
    const order = (a: T, b: T) => {
        const pinned = Number(isPinned?.(b) ?? false) - Number(isPinned?.(a) ?? false);
        if (pinned || !value) return pinned;
        const [left, right] = [value(a), value(b)];
        return left === right ? 0 : (left < right ? -1 : 1) * direction;
    };
    return rows.toSorted(order);
}

/** Only the rows in view exist in the page, so thousands of them stay fast. */
export function DataTable<T extends object>(props: DataTableProps<T>) {
    const { label, columns, rows, keyOf, nameOf, isPinned, onOpen, openKey, selected, onSelect, sort, onSort, onMore, isLoadingMore } = props;
    // Sorting a part of the list would put rows first that are not first, so it waits until everything is loaded.
    const isComplete = !onMore;
    const shown = useMemo(() => sorted(rows, columns, isComplete ? sort : undefined, isPinned), [rows, columns, sort, isComplete, isPinned]);

    const select = (selection: Selection) => onSelect?.(selection === "all" ? new Set(rows.map(keyOf)) : new Set([...selection].map(String)));

    return (
        <>
            <Virtualizer layout={TableLayout} layoutOptions={{ rowHeight, headingHeight }}>
                <Table
                    aria-label={label}
                    size="xs"
                    className="min-h-0 flex-1 overflow-auto overscroll-contain outline-hidden"
                    selectionMode={onSelect ? "multiple" : "none"}
                    selectionBehavior={onSelect ? "toggle" : undefined}
                    selectedKeys={selected}
                    onSelectionChange={select}
                    sortDescriptor={isComplete ? sort : undefined}
                    onSortChange={onSort}
                    onRowAction={
                        onOpen &&
                        ((key) => {
                            const row = rows.find((candidate) => keyOf(candidate) === key);
                            if (row) onOpen(row);
                        })
                    }
                >
                    <Table.Header columns={columns} className="border-b border-secondary bg-secondary">
                        {(column) => (
                            <Table.Head
                                id={column.id}
                                label={column.label}
                                isRowHeader={column === columns[0]}
                                allowsSorting={Boolean(isComplete && onSort && column.sortValue)}
                                width={column.width ?? "1fr"}
                                minWidth={column.minWidth ?? 110}
                                className="flex h-full items-center"
                            />
                        )}
                    </Table.Header>
                    <Table.Body items={shown} dependencies={[columns, openKey, onOpen]}>
                        {(row) => (
                            <Table.Row
                                id={keyOf(row)}
                                textValue={nameOf(row)}
                                columns={columns}
                                dependencies={[columns, openKey]}
                                className={cx(onOpen && "cursor-pointer", openKey === keyOf(row) && "bg-secondary")}
                            >
                                {(column) => (
                                    <Table.Cell className={cx(column.isNumber && "tabular-nums")}>
                                        {column.render(row)}
                                    </Table.Cell>
                                )}
                            </Table.Row>
                        )}
                    </Table.Body>
                </Table>
            </Virtualizer>
            <footer className="flex h-11 shrink-0 items-center justify-between gap-3 border-t border-secondary px-4 text-xs text-tertiary">
                <span role="status">
                    {rows.length.toLocaleString("en")} shown
                    {onMore && (onSort ? ", there are more. Sorting works when everything is loaded." : ", there are more.")}
                </span>
                {onMore && (
                    <Button size="xs" color="secondary" onPress={onMore} isLoading={isLoadingMore} showTextWhileLoading>
                        Load more
                    </Button>
                )}
            </footer>
        </>
    );
}

export function TableSkeleton({ columns }: { columns: number }) {
    return (
        <div className="min-h-0 flex-1 overflow-hidden" role="status" aria-label="Loading">
            <div className="h-9 border-b border-secondary bg-secondary" />
            {Array.from({ length: 9 }, (_, row) => (
                <div key={row} className="flex h-10 items-center gap-8 border-b border-secondary px-4">
                    {Array.from({ length: columns }, (_, column) => (
                        <div
                            key={column}
                            className="h-2.5 animate-pulse rounded-full bg-tertiary"
                            style={{ width: column ? 60 + ((row * column * 17) % 50) : 130 + ((row * 37) % 110), marginRight: column ? 0 : "auto" }}
                        />
                    ))}
                </div>
            ))}
        </div>
    );
}
