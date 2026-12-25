import { useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useLocation } from "wouter";
import type { Access } from "@/api/blobs";
import { Input } from "@/components/base/input/input";
import { nameRules, type ResourceKind } from "@/lib/names";
import { resourceKey, resourceTypes } from "@/lib/resources";
import { useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { FormDialog } from "@/ui/form-dialog";
import { Section } from "@/ui/properties";
import { AccessChoice } from "./access-choice";

export function CreateResourceDialog({ kind, onClose }: { kind: ResourceKind; onClose: () => void }) {
    const { account } = useSession();
    const client = useQueryClient();
    const [, navigate] = useLocation();
    const [name, setName] = useState("");
    const [access, setAccess] = useState<Access>("none");
    const { one, create } = resourceTypes[kind];
    const { hint, allows } = nameRules[kind];
    const trimmed = name.trim();
    const isWrong = trimmed !== "" && !allows(trimmed);

    const submit = async () => {
        await create(account, trimmed, access);
        await client.invalidateQueries({ queryKey: resourceKey(kind) });
        showDone(`Created ${trimmed}`);
        navigate(`/${kind}/${trimmed}`);
    };

    return (
        <FormDialog title={`New ${one}`} submitLabel={`Create ${one}`} canSubmit={allows(trimmed)} onSubmit={submit} onClose={onClose}>
            <Input size="sm" autoFocus label="Name" value={name} onChange={setName} hint={hint} isInvalid={isWrong} autoComplete="off" spellCheck="false" />
            {kind === "containers" && (
                <Section title="Public access">
                    <AccessChoice value={access} onChange={setAccess} />
                </Section>
            )}
        </FormDialog>
    );
}
