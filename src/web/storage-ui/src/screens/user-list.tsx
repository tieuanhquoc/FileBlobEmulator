import { useState } from "react";
import { Key01, Plus, User01 } from "@untitledui/icons";
import type { SortDescriptor } from "react-aria-components";
import { useLocation } from "wouter";
import { createUser, type User } from "@/api/accounts";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { Checkbox } from "@/components/base/checkbox/checkbox";
import { Input } from "@/components/base/input/input";
import { accountNameRule } from "@/lib/names";
import { describe } from "@/lib/rights";
import { showDone } from "@/lib/toast";
import { useRefreshAccounts, useUsers } from "@/lib/use-accounts";
import { type Column, DataTable, TableSkeleton } from "@/ui/data-table";
import { FormDialog } from "@/ui/form-dialog";
import { ErrorMessage, Message } from "@/ui/message";
import { Body, Card, TopBar } from "@/ui/top-bar";
import { TimeAgo } from "./account-details";
import { minPasswordLength } from "./password";
import { NameCell } from "./resource-list";
import { AdminBadge, RoleBadge } from "./role-choice";

export const DisabledBadge = () => (
    <Badge type="pill-color" size="sm" color="gray">
        Turned off
    </Badge>
);

/** Of the person and of all their keys. Times of the server all look the same, so the later one is also the greater text. */
const lastUseOf = ({ lastUsed, keys }: User): string | null => [lastUsed, ...keys.map((key) => key.lastUsed)].reduce((one, other) => ((other ?? "") > (one ?? "") ? other : one));

function AccessCell({ user: { isAdmin, permissions } }: { user: User }) {
    if (isAdmin) return <AdminBadge />;
    const [first, ...others] = permissions;
    if (!first) return <span className="text-quaternary">No access</span>;
    return (
        <span className="flex min-w-0 items-center gap-2" title={permissions.map((permission) => `${permission.role}, ${permission.store}: ${describe(permission)}`).join("\n")}>
            <RoleBadge role={first.role} />
            <span className="truncate">
                {first.store}: {describe(first)}
            </span>
            {others.length > 0 && <span className="shrink-0 text-quaternary">+{others.length}</span>}
        </span>
    );
}

const columns: Column<User>[] = [
    {
        id: "name",
        label: "Name",
        width: "1.5fr",
        minWidth: 190,
        sortValue: (user) => user.name,
        render: ({ name, isApp, isDisabled }) => {
            const Icon = isApp ? Key01 : User01;
            return (
                <span className="flex min-w-0 items-center gap-2">
                    <NameCell icon={<Icon className="size-4 shrink-0 text-fg-quaternary" />}>{name}</NameCell>
                    {isDisabled && <DisabledBadge />}
                </span>
            );
        },
    },
    { id: "type", label: "Type", minWidth: 90, sortValue: ({ isApp }) => Number(isApp), render: ({ isApp }) => (isApp ? "App" : "Person") },
    { id: "access", label: "Access", width: "3fr", minWidth: 260, render: (user) => <AccessCell user={user} /> },
    { id: "keys", label: "Keys", minWidth: 80, isNumber: true, sortValue: ({ keys }) => keys.length, render: ({ keys }) => keys.length },
    { id: "lastUsed", label: "Last used", minWidth: 120, sortValue: (user) => lastUseOf(user) ?? "", render: (user) => <TimeAgo time={lastUseOf(user)} /> },
];

function CreateUserDialog({ isApp, onClose }: { isApp: boolean; onClose: () => void }) {
    const refreshAccounts = useRefreshAccounts();
    const [, navigate] = useLocation();
    const [name, setName] = useState("");
    const [password, setPassword] = useState("");
    const [isAdmin, setIsAdmin] = useState(false);
    const trimmed = name.trim();
    const isAllowed = accountNameRule.allows(trimmed);

    const submit = async () => {
        await createUser(isApp ? { name: trimmed, isApp, isAdmin: false } : { name: trimmed, isApp, password, isAdmin });
        await refreshAccounts();
        showDone(`Created ${trimmed}`);
        // The next step is to give access.
        navigate(`/users/${trimmed}`);
    };

    return (
        <FormDialog
            title={isApp ? "New app" : "New user"}
            text={isApp ? "Has only keys and cannot sign in to this page." : "Signs in to this page with a name and a password."}
            submitLabel={isApp ? "Create app" : "Create user"}
            canSubmit={isAllowed && (isApp || password.length >= minPasswordLength)}
            onSubmit={submit}
            onClose={onClose}
        >
            <Input
                size="sm"
                autoFocus
                label="Name"
                value={name}
                onChange={setName}
                hint={accountNameRule.hint}
                isInvalid={trimmed !== "" && !isAllowed}
                autoComplete="off"
                spellCheck="false"
            />
            {!isApp && (
                <>
                    <Input
                        size="sm"
                        type="password"
                        label="First password"
                        value={password}
                        onChange={setPassword}
                        hint={`At least ${minPasswordLength} characters. It has to be changed at the first sign-in.`}
                        autoComplete="new-password"
                    />
                    <Checkbox label="Server admin" hint="Every store, users, permissions and Migrate." isSelected={isAdmin} onChange={setIsAdmin} />
                </>
            )}
        </FormDialog>
    );
}

export function UserList() {
    const { data: users, error, refetch, isRefetching } = useUsers();
    const [, navigate] = useLocation();
    const [sort, setSort] = useState<SortDescriptor>({ column: "name", direction: "ascending" });
    const [creating, setCreating] = useState<"app" | "user">();
    const buttons = (
        <>
            <Button size="sm" color="secondary" iconLeading={Plus} onPress={() => setCreating("app")}>
                New app
            </Button>
            <Button size="sm" iconLeading={Plus} onPress={() => setCreating("user")}>
                New user
            </Button>
        </>
    );
    return (
        <>
            <TopBar crumbs={[{ name: "Users and apps" }]} onRefresh={() => void refetch()} isRefreshing={isRefetching}>
                {buttons}
            </TopBar>
            <Body>
                <Card>
                    {users?.length === 0 ? (
                        <Message
                            icon={User01}
                            title="No users yet"
                            text="Until now everyone needs the account key, which opens everything. Give people a name and a password, and apps a key with only the access that they need."
                        />
                    ) : users ? (
                        <DataTable
                            label="Users and apps"
                            columns={columns}
                            rows={users}
                            keyOf={(user) => user.name}
                            nameOf={(user) => user.name}
                            onOpen={(user) => navigate(`/users/${user.name}`)}
                            sort={sort}
                            onSort={setSort}
                        />
                    ) : error ? (
                        <ErrorMessage error={error} onRetry={() => void refetch()} />
                    ) : (
                        <TableSkeleton columns={columns.length} />
                    )}
                </Card>
            </Body>
            {creating && <CreateUserDialog isApp={creating === "app"} onClose={() => setCreating(undefined)} />}
        </>
    );
}
