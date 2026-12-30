import { useId, useState } from "react";
import { addPermission, changeRole, type UserPermission } from "@/api/accounts";
import { toProblem } from "@/api/problem";
import type { Role, Service } from "@/api/session";
import { HintText } from "@/components/base/input/hint-text";
import { InputBase, TextField } from "@/components/base/input/input";
import { Label } from "@/components/base/input/label";
import { Select } from "@/components/base/select/select";
import { resourceKinds, resourceTypes } from "@/lib/resources";
import { covers, describe, servicePlurals } from "@/lib/rights";
import { useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { useRefreshAccounts } from "@/lib/use-accounts";
import { useNames } from "@/lib/use-names";
import { FormDialog } from "@/ui/form-dialog";
import { RoleChoice } from "./role-choice";

const all = "all";
const services = [{ id: all, label: "Everything" }, ...resourceKinds.map((kind) => resourceTypes[kind].service).map((id) => ({ id, label: servicePlurals[id] }))];

type Extent = "one" | "start" | "all";
const extents: { id: Extent; label: string }[] = [
    { id: "one", label: "One name" },
    { id: "start", label: "Names that start with" },
    { id: "all", label: "All" },
];

const maxNamed = 5;

/** What a permission would open right now, so that a mistake is seen before it counts. */
function Coverage({ pattern, names, error }: { pattern: string; names: string[] | undefined; error: Error | null }) {
    if (!pattern) return <>Enter a name to see what it covers.</>;
    // The access can be given without knowing it.
    if (!names && error) return <>What it covers now is not known. {toProblem(error).text}</>;
    if (!names) return <>Looking up what it covers…</>;
    const covered = names.filter((name) => covers(pattern, name));
    if (covered.length === 0) return <>Nothing with this name exists yet. The access counts once it does.</>;
    const more = covered.length - maxNamed;
    return (
        <>
            Covers now: <span className="font-medium text-secondary">{covered.slice(0, maxNamed).join(", ")}</span>
            {more > 0 && ` and ${more.toLocaleString("en")} more`}.{pattern.endsWith("*") && " Later ones with a fitting name too."}
        </>
    );
}

export function AddPermissionDialog({ user, onClose }: { user: string; onClose: () => void }) {
    const session = useSession();
    const refreshAccounts = useRefreshAccounts();
    const [store, setStore] = useState(session.account);
    const [service, setService] = useState<Service | typeof all>("blob");
    const [extent, setExtent] = useState<Extent>("one");
    const [name, setName] = useState("");
    const [role, setRole] = useState<Role>("Reader");
    const listId = useId();

    const kinds = resourceKinds.filter((kind) => service === all || resourceTypes[kind].service === service);
    const { lists, error } = useNames(store, kinds);
    const names = lists.every((list) => list !== undefined) ? [...new Set(lists.flat())].sort() : undefined;
    const trimmed = name.trim();
    const pattern = extent === "all" ? "*" : trimmed && (extent === "start" ? `${trimmed}*` : trimmed);

    const submit = async () => {
        await addPermission(user, { store, service: service === all ? null : service, name: pattern, role });
        await refreshAccounts();
        showDone("Added. It counts at once");
    };

    return (
        <FormDialog title={`Add access for ${user}`} submitLabel="Add access" canSubmit={pattern !== ""} onSubmit={submit} onClose={onClose}>
            <div className="grid gap-4 sm:grid-cols-2">
                <Select size="sm" label="Store" items={session.stores.map((item) => ({ id: item.name, label: item.name }))} value={store} onChange={(key) => setStore(String(key))}>
                    {(item) => <Select.Item id={item.id}>{item.label}</Select.Item>}
                </Select>
                <Select size="sm" label="Service" items={services} value={service} onChange={(key) => setService(key as Service | typeof all)}>
                    {(item) => <Select.Item id={item.id}>{item.label}</Select.Item>}
                </Select>
                <Select size="sm" label="Which" items={extents} value={extent} onChange={(key) => setExtent(key as Extent)}>
                    {(item) => <Select.Item id={item.id}>{item.label}</Select.Item>}
                </Select>
                {extent !== "all" && (
                    <TextField size="sm" value={name} onChange={setName}>
                        <Label>{extent === "one" ? "Name" : "Start of the names"}</Label>
                        <InputBase list={extent === "one" ? listId : undefined} placeholder={extent === "one" ? undefined : "project-a-"} autoComplete="off" spellCheck="false" />
                    </TextField>
                )}
            </div>
            <datalist id={listId}>
                {names?.map((item) => (
                    <option key={item} value={item} />
                ))}
            </datalist>
            <HintText className="-mt-2 wrap-anywhere">
                <Coverage pattern={pattern} names={names} error={error} />
            </HintText>
            <RoleChoice value={role} onChange={setRole} />
        </FormDialog>
    );
}

export function ChangeRoleDialog({ user, permission, onClose }: { user: string; permission: UserPermission; onClose: () => void }) {
    const refreshAccounts = useRefreshAccounts();
    const [role, setRole] = useState(permission.role);
    const submit = async () => {
        await changeRole(user, permission.id, role);
        await refreshAccounts();
        showDone("Changed. It counts at once");
    };
    return (
        <FormDialog
            title="Change role"
            text={`${user} in ${permission.store}: ${describe(permission)}`}
            submitLabel="Save role"
            canSubmit={role !== permission.role}
            onSubmit={submit}
            onClose={onClose}
        >
            <RoleChoice value={role} onChange={setRole} />
        </FormDialog>
    );
}
