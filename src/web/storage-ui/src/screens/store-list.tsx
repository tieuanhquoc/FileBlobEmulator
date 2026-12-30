import { useMemo, useState } from "react";
import { HardDrive, Plus, Trash01 } from "@untitledui/icons";
import { createStore, deleteStore, type StoreUsage } from "@/api/accounts";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { Input } from "@/components/base/input/input";
import { formatSize } from "@/lib/format";
import { accountNameRule } from "@/lib/names";
import { useGoToStore } from "@/lib/open-store";
import { useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { useRefreshAccounts, useStores } from "@/lib/use-accounts";
import { type Column, DataTable, TableSkeleton } from "@/ui/data-table";
import { DeleteDialog } from "@/ui/delete-dialog";
import { FormDialog } from "@/ui/form-dialog";
import { ErrorMessage } from "@/ui/message";
import { Body, Card, CardBar, TopBar } from "@/ui/top-bar";
import { NameCell } from "./resource-list";

const isEmpty = ({ containers, shares, queues, tables }: StoreUsage) => containers + shares + queues + tables === 0;

const count = (id: "containers" | "shares" | "queues" | "tables", label: string): Column<StoreUsage> => ({
    id,
    label,
    minWidth: 100,
    isNumber: true,
    render: (store) => store[id].toLocaleString("en"),
});

function columnsOf(onDelete: (store: StoreUsage) => void): Column<StoreUsage>[] {
    return [
        {
            id: "name",
            label: "Name",
            width: "2fr",
            minWidth: 190,
            render: ({ name, isMain }) => (
                <span className="flex min-w-0 items-center gap-2">
                    <NameCell icon={<HardDrive className="size-4 shrink-0 text-fg-quaternary" />}>{name}</NameCell>
                    {isMain && (
                        <Badge type="modern" size="sm">
                            Main
                        </Badge>
                    )}
                </span>
            ),
        },
        count("containers", "Containers"),
        count("shares", "File shares"),
        count("queues", "Queues"),
        count("tables", "Tables"),
        { id: "bytes", label: "Size", minWidth: 100, isNumber: true, render: ({ bytes }) => formatSize(bytes) },
        {
            id: "delete",
            label: "",
            width: 60,
            minWidth: 60,
            render: (store) =>
                !store.isMain && (
                    <ButtonUtility
                        size="xs"
                        color="tertiary"
                        icon={Trash01}
                        tooltip={isEmpty(store) ? `Delete ${store.name}` : "Only an empty store can be deleted"}
                        isDisabled={!isEmpty(store)}
                        onPress={() => onDelete(store)}
                    />
                ),
        },
    ];
}

function CreateStoreDialog({ onClose }: { onClose: () => void }) {
    const refreshAccounts = useRefreshAccounts();
    const [name, setName] = useState("");
    const trimmed = name.trim();
    const isAllowed = accountNameRule.allows(trimmed);
    const submit = async () => {
        await createStore(trimmed);
        await refreshAccounts();
        showDone(`Created ${trimmed}`);
    };
    return (
        <FormDialog title="New store" text="It starts empty, and nobody but server admins can open it." submitLabel="Create store" canSubmit={isAllowed} onSubmit={submit} onClose={onClose}>
            <Input
                size="sm"
                autoFocus
                label="Name"
                value={name}
                onChange={setName}
                hint={`${accountNameRule.hint} It cannot be changed later.`}
                isInvalid={trimmed !== "" && !isAllowed}
                autoComplete="off"
                spellCheck="false"
            />
        </FormDialog>
    );
}

export function StoreList() {
    const session = useSession();
    const refreshAccounts = useRefreshAccounts();
    const goToStore = useGoToStore();
    const { data: stores, error, refetch, isRefetching } = useStores();
    const [isCreating, setIsCreating] = useState(false);
    const [deleting, setDeleting] = useState<StoreUsage>();
    const columns = useMemo(() => columnsOf(setDeleting), []);

    const remove = async (name: string) => {
        await deleteStore(name);
        const main = session.stores.find(({ isMain }) => isMain);
        // The page of a store that is gone would lead away from here.
        if (name === session.account && main) goToStore(main, "/stores");
        await refreshAccounts();
        showDone(`Deleted ${name}`);
    };

    return (
        <>
            <TopBar crumbs={[{ name: "Stores" }]} onRefresh={() => void refreshAccounts()} isRefreshing={isRefetching}>
                <Button size="sm" iconLeading={Plus} onPress={() => setIsCreating(true)}>
                    New store
                </Button>
            </TopBar>
            <Body>
                <Card>
                    <CardBar>
                        <p className="px-1 text-sm text-tertiary">Data of one store is never visible in another. Both can have a container with the same name.</p>
                    </CardBar>
                    {stores ? (
                        <DataTable
                            label="Stores"
                            columns={columns}
                            rows={stores}
                            keyOf={({ name }) => name}
                            nameOf={({ name }) => name}
                            onOpen={(store) => goToStore(store, "/containers")}
                        />
                    ) : error ? (
                        <ErrorMessage error={error} onRetry={() => void refetch()} />
                    ) : (
                        <TableSkeleton columns={columns.length} />
                    )}
                </Card>
            </Body>
            {isCreating && <CreateStoreDialog onClose={() => setIsCreating(false)} />}
            {deleting && (
                <DeleteDialog
                    title={`Delete ${deleting.name}?`}
                    text="The store is empty. Access and keys for it are removed. This cannot be undone."
                    submitLabel="Delete store"
                    confirmText={deleting.name}
                    onDelete={() => remove(deleting.name)}
                    onClose={() => setDeleting(undefined)}
                />
            )}
        </>
    );
}
