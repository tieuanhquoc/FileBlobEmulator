import { useState } from "react";
import { AlertTriangle } from "@untitledui/icons";
import { createKey, type NewKey } from "@/api/accounts";
import { inStore } from "@/api/session";
import { Input } from "@/components/base/input/input";
import { Select } from "@/components/base/select/select";
import { connectionStringsOf } from "@/lib/connection-strings";
import { accountNameRule } from "@/lib/names";
import { useSession } from "@/lib/session-context";
import { useRefreshAccounts } from "@/lib/use-accounts";
import { CopyField } from "@/ui/copy-field";
import { FormDialog } from "@/ui/form-dialog";
import { Section } from "@/ui/properties";

function KeyResult({ made: { name, store, key }, onClose }: { made: NewKey; onClose: () => void }) {
    const session = useSession();
    const { main, byService } = connectionStringsOf(
        inStore(
            session,
            session.stores.find((item) => item.name === store),
        ),
        name,
        key,
    );
    return (
        <FormDialog title={`Key ${name}`} isWide isShownOnce onClose={onClose}>
            <p role="status" className="flex gap-2 rounded-lg bg-warning-primary p-3 text-sm text-warning-primary">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                Copy it now. The key is shown only once.
            </p>
            <Section title={byService.length > 0 ? "Connection string for blobs, queues and tables" : "Connection string"}>
                <CopyField text={main} label="connection string" />
            </Section>
            {byService.length > 0 && (
                <Section title="For file shares, and for queues and tables in .NET">
                    {byService.map(({ id, label, title, text }) => (
                        <CopyField key={id} title={title} text={text} label={`${label} connection string`} />
                    ))}
                </Section>
            )}
            <Section title="Key alone">
                <CopyField text={key} label="key" />
            </Section>
        </FormDialog>
    );
}

interface KeyDialogProps {
    /** Left out for a key of one's own. */
    user?: string;
    /** What the key opens. */
    text: string;
    /** Names of the stores that it can be for. */
    stores: string[];
    onClose: () => void;
}

export function KeyDialog({ user, text, stores, onClose }: KeyDialogProps) {
    const { account } = useSession();
    const refreshAccounts = useRefreshAccounts();
    const [name, setName] = useState("");
    const [store, setStore] = useState(stores.includes(account) ? account : stores[0]!);
    const [made, setMade] = useState<NewKey>();
    const trimmed = name.trim();
    const isAllowed = accountNameRule.allows(trimmed);
    if (made) return <KeyResult made={made} onClose={onClose} />;

    const submit = async () => {
        const key = await createKey(user, trimmed, store);
        // First, because nothing may get in the way of showing it.
        setMade(key);
        void refreshAccounts();
        return "keep open" as const;
    };

    return (
        <FormDialog title="New key" text={text} submitLabel="Create key" canSubmit={isAllowed} onSubmit={submit} onClose={onClose}>
            <Input
                size="sm"
                autoFocus
                label="Name"
                value={name}
                onChange={setName}
                hint={`Apps use it as AccountName. ${accountNameRule.hint}`}
                isInvalid={trimmed !== "" && !isAllowed}
                autoComplete="off"
                spellCheck="false"
            />
            <Select size="sm" label="Store" items={stores.map((item) => ({ id: item, label: item }))} value={store} onChange={(key) => setStore(String(key))}>
                {(item) => <Select.Item id={item.id}>{item.label}</Select.Item>}
            </Select>
        </FormDialog>
    );
}
