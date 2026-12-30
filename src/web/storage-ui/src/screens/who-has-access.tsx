import { Link } from "wouter";
import { toProblem } from "@/api/problem";
import type { ResourceKind } from "@/lib/names";
import { resourceTypes } from "@/lib/resources";
import { roleFor } from "@/lib/rights";
import { useSession } from "@/lib/session-context";
import { useUsers } from "@/lib/use-accounts";
import { FormDialog } from "@/ui/form-dialog";
import { AdminBadge, RoleBadge } from "./role-choice";

/** Everyone who can open one container, file share, queue or table. Only for admins. */
export function WhoHasAccess({ kind, name, onClose }: { kind: ResourceKind; name: string; onClose: () => void }) {
    const { account } = useSession();
    const { data: users, error } = useUsers();
    const found = users
        ?.map((user) => ({ ...user, role: user.isAdmin ? undefined : roleFor({ account, permissions: user.permissions }, resourceTypes[kind].service, name) }))
        .filter(({ isAdmin, role }) => isAdmin || role);
    return (
        <FormDialog title={`Who has access to ${name}`} text="The account key in the settings of the server opens everything, and so do keys that belong to nobody." onClose={onClose}>
            {error ? (
                <p className="text-sm text-error-primary">{toProblem(error).text}</p>
            ) : !found ? (
                <p className="text-sm text-tertiary">Loading…</p>
            ) : found.length === 0 ? (
                <p className="text-sm text-tertiary">No user or app has access.</p>
            ) : (
                <ul aria-label="Users and apps" className="max-h-80 divide-y divide-secondary overflow-y-auto rounded-lg ring-1 ring-secondary">
                    {found.map((user) => (
                        <li key={user.name} className="flex items-center justify-between gap-3 px-4 py-2.5 text-sm">
                            <Link
                                href={`/users/${user.name}`}
                                className="min-w-0 truncate rounded font-medium text-primary outline-focus-ring hover:underline focus-visible:outline-2"
                            >
                                {user.name}
                                {user.isDisabled && " (turned off)"}
                            </Link>
                            {user.isAdmin ? <AdminBadge /> : <RoleBadge role={user.role} />}
                        </li>
                    ))}
                </ul>
            )}
        </FormDialog>
    );
}
