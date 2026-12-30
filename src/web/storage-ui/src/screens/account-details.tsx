import { type ReactNode, useState } from "react";
import { Plus } from "@untitledui/icons";
import { type AccessKey, removePermission, revokeKey, type UserPermission } from "@/api/accounts";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { formatAge, formatTime } from "@/lib/format";
import { describe } from "@/lib/rights";
import { useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { useRefreshAccounts } from "@/lib/use-accounts";
import { DeleteDialog } from "@/ui/delete-dialog";
import { KeyDialog } from "./key-dialog";
import { AddPermissionDialog, ChangeRoleDialog } from "./permission-dialog";
import { AdminBadge, RoleBadge, roleTexts } from "./role-choice";

/* The access and keys of one user or app, for admins and for the person. */

export const TimeAgo = ({ time }: { time: string | null }) =>
    time ? <span title={formatTime(new Date(time))}>{formatAge(new Date(time))}</span> : <span className="text-quaternary">Never</span>;

interface PartProps {
    title: string;
    text?: string;
    action?: ReactNode;
    children: ReactNode;
}

const Part = ({ title, text, action, children }: PartProps) => (
    <section aria-label={title} className="flex flex-col gap-3">
        <header className="flex flex-wrap items-start justify-between gap-3">
            <div className="min-w-0 flex-1">
                <h2 className="text-md font-semibold">{title}</h2>
                {text && <p className="mt-1 text-sm text-tertiary">{text}</p>}
            </div>
            {action}
        </header>
        {children}
    </section>
);

/** A short table. Its columns can be scrolled when the window is narrow. */
function Rows({ label, columns, empty, children }: { label: string; columns: string[]; empty: string; children: ReactNode[] }) {
    if (children.length === 0) return <p className="rounded-lg p-4 text-sm text-tertiary ring-1 ring-secondary">{empty}</p>;
    return (
        <div className="overflow-x-auto rounded-lg ring-1 ring-secondary">
            <table aria-label={label} className="w-full min-w-150 text-left text-sm text-tertiary">
                <thead className="border-b border-secondary bg-secondary text-xs font-semibold text-quaternary">
                    <tr>
                        {columns.map((column) => (
                            <th key={column} scope="col" className="px-4 py-2 font-semibold">
                                {column}
                            </th>
                        ))}
                        <th scope="col" className="px-4 py-2">
                            <span className="sr-only">Actions</span>
                        </th>
                    </tr>
                </thead>
                <tbody className="divide-y divide-secondary">{children}</tbody>
            </table>
        </div>
    );
}

const cell = "px-4 py-2.5 align-top";

interface AccessPartProps {
    /** Whose access can be changed here. Left out when it is only shown. */
    user?: string;
    isAdmin: boolean;
    permissions: UserPermission[];
}

export function AccessPart({ user, isAdmin, permissions }: AccessPartProps) {
    const refreshAccounts = useRefreshAccounts();
    const [dialog, setDialog] = useState<{ kind: "add" } | { kind: "change" | "remove"; permission: UserPermission }>();
    const close = () => setDialog(undefined);
    if (isAdmin) {
        return (
            <Part title="Access">
                <p className="flex flex-wrap items-center gap-3 rounded-lg p-4 text-sm text-tertiary ring-1 ring-secondary">
                    <AdminBadge />
                    Has every right in every store.
                </p>
            </Part>
        );
    }

    const remove = async (id: number) => {
        await removePermission(user!, id);
        await refreshAccounts();
        showDone("Removed. It counts at once");
    };

    return (
        <Part
            title="Access"
            text="Whatever is not listed here is refused."
            action={
                user && (
                    <Button size="sm" color="secondary" iconLeading={Plus} onPress={() => setDialog({ kind: "add" })}>
                        Add access
                    </Button>
                )
            }
        >
            <Rows label="Access" columns={["Store", "What", "Role"]} empty="No access yet.">
                {permissions.map((permission) => (
                    <tr key={permission.id}>
                        <td className={cell}>{permission.store}</td>
                        <td className={`${cell} font-medium wrap-anywhere text-primary`}>{describe(permission)}</td>
                        <td className={cell}>
                            <RoleBadge role={permission.role} />
                            <p className="mt-1 text-xs">{roleTexts[permission.role]}</p>
                        </td>
                        <td className={cell}>
                            {user && (
                                <span className="flex justify-end gap-3">
                                    <Button size="xs" color="link-color" aria-label={`Change ${describe(permission)}`} onPress={() => setDialog({ kind: "change", permission })}>
                                        Change
                                    </Button>
                                    <Button size="xs" color="link-destructive" aria-label={`Remove ${describe(permission)}`} onPress={() => setDialog({ kind: "remove", permission })}>
                                        Remove
                                    </Button>
                                </span>
                            )}
                        </td>
                    </tr>
                ))}
            </Rows>
            {user && dialog?.kind === "add" && <AddPermissionDialog user={user} onClose={close} />}
            {user && dialog?.kind === "change" && <ChangeRoleDialog user={user} permission={dialog.permission} onClose={close} />}
            {dialog?.kind === "remove" && (
                <DeleteDialog
                    title="Remove this access?"
                    text={`${user} in ${dialog.permission.store}: ${describe(dialog.permission)}. Its keys and links lose it too.`}
                    submitLabel="Remove access"
                    onDelete={() => remove(dialog.permission.id)}
                    onClose={close}
                />
            )}
        </Part>
    );
}

interface KeysPartProps {
    /** Whose keys they are. Left out for one's own. */
    user?: string;
    text: string;
    isAdmin: boolean;
    permissions: UserPermission[];
    keys: AccessKey[];
}

export function KeysPart({ user, text, isAdmin, permissions, keys }: KeysPartProps) {
    const { stores } = useSession();
    const refreshAccounts = useRefreshAccounts();
    const [dialog, setDialog] = useState<"new" | { revoke: string }>();
    const close = () => setDialog(undefined);
    const possible = isAdmin ? stores.map(({ name }) => name) : [...new Set(permissions.map(({ store }) => store))];

    const revoke = async (name: string) => {
        await revokeKey(user, name);
        await refreshAccounts();
        showDone(`Revoked ${name}`);
    };

    return (
        <Part
            title="Keys for apps"
            text={`${text} The name of a key is the AccountName for the app.${possible.length === 0 ? " A key needs access to a store first." : ""}`}
            action={
                <Button size="sm" color="secondary" iconLeading={Plus} onPress={() => setDialog("new")} isDisabled={possible.length === 0}>
                    New key
                </Button>
            }
        >
            <Rows label="Keys" columns={["Name", "Store", "Created", "Last used"]} empty="No keys yet.">
                {keys.map(({ name, store, created, lastUsed, isUsable }) => (
                    <tr key={name}>
                        <td className={`${cell} font-medium text-primary`}>
                            <span className="flex flex-wrap items-center gap-2">
                                {name}
                                {!isUsable && (
                                    <Badge type="pill-color" size="sm" color="error">
                                        Does not work
                                    </Badge>
                                )}
                            </span>
                            {!isUsable && <p className="mt-1 text-xs font-normal text-tertiary">The account key of the server was replaced. Revoke this one and create another.</p>}
                        </td>
                        <td className={cell}>{store}</td>
                        <td className={cell}>
                            <TimeAgo time={created} />
                        </td>
                        <td className={cell}>
                            <TimeAgo time={lastUsed} />
                        </td>
                        <td className={cell}>
                            <span className="flex justify-end">
                                <Button size="xs" color="link-destructive" aria-label={`Revoke ${name}`} onPress={() => setDialog({ revoke: name })}>
                                    Revoke
                                </Button>
                            </span>
                        </td>
                    </tr>
                ))}
            </Rows>
            {dialog === "new" && <KeyDialog user={user} text={text} stores={possible} onClose={close} />}
            {typeof dialog === "object" && (
                <DeleteDialog
                    title={`Revoke ${dialog.revoke}?`}
                    text="Apps that use it are refused at once. This cannot be undone."
                    submitLabel="Revoke key"
                    confirmText={dialog.revoke}
                    onDelete={() => revoke(dialog.revoke)}
                    onClose={close}
                />
            )}
        </Part>
    );
}
