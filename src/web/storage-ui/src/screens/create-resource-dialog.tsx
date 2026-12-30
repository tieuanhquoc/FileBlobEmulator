import { useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { useLocation } from "wouter";
import type { Access } from "@/api/blobs";
import { checkBucket, chooseBucket } from "@/api/buckets";
import { Input } from "@/components/base/input/input";
import { nameRules, type ResourceKind } from "@/lib/names";
import { checkSession } from "@/lib/query-client";
import { resourceKey, resourceTypes } from "@/lib/resources";
import { includes, roleFor } from "@/lib/rights";
import { useSession } from "@/lib/session-context";
import { showDone, showProblem } from "@/lib/toast";
import { FormDialog } from "@/ui/form-dialog";
import { Section } from "@/ui/properties";
import { AccessChoice } from "./access-choice";
import { BucketField, useHasBuckets } from "./bucket-choice";

export function CreateResourceDialog({ kind, onClose }: { kind: ResourceKind; onClose: () => void }) {
    const session = useSession();
    const { account } = session;
    const client = useQueryClient();
    const [, navigate] = useLocation();
    const [name, setName] = useState("");
    const [access, setAccess] = useState<Access>("none");
    const [bucket, setBucket] = useState("");
    const hasBuckets = useHasBuckets() && kind === "containers";
    const { one, create, service } = resourceTypes[kind];
    const { hint, allows } = nameRules[kind];
    const trimmed = name.trim();
    const isAllowed = allows(trimmed);
    // Somebody can have a role only for names that start in a certain way.
    const isCovered = includes(roleFor(session, service, trimmed), "Manager");

    const submit = async () => {
        const wanted = bucket.trim();
        // Checked first, so that a wrong name does not leave a container behind.
        if (wanted) await checkBucket(account, wanted);
        await create(account, trimmed, access);
        let address = `/${kind}/${trimmed}`;
        try {
            if (wanted) await chooseBucket(account, trimmed, wanted);
            showDone(`Created ${trimmed}`);
        } catch (error) {
            // The container exists, so trying again here cannot help. The details show its bucket and can change it.
            checkSession(error);
            showProblem(error);
            address += "?details=1";
        }
        await client.invalidateQueries({ queryKey: resourceKey(kind) });
        navigate(address);
    };

    return (
        <FormDialog title={`New ${one}`} submitLabel={`Create ${one}`} canSubmit={isAllowed && isCovered} onSubmit={submit} onClose={onClose}>
            <Input
                size="sm"
                autoFocus
                label="Name"
                value={name}
                onChange={setName}
                hint={isAllowed && !isCovered ? "Your role does not cover this name." : hint}
                isInvalid={trimmed !== "" && !(isAllowed && isCovered)}
                autoComplete="off"
                spellCheck="false"
            />
            {kind === "containers" && (
                <Section title="Public access">
                    <AccessChoice value={access} onChange={setAccess} />
                </Section>
            )}
            {hasBuckets && <BucketField value={bucket} onChange={setBucket} hint="An existing bucket for the files of this container. Leave it empty for the default one." />}
        </FormDialog>
    );
}
