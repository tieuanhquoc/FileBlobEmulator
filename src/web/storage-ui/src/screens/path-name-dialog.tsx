import { useState } from "react";
import { Input } from "@/components/base/input/input";
import type { NameRule } from "@/lib/names";
import { FormDialog } from "@/ui/form-dialog";

interface PathNameDialogProps {
    title: string;
    text: string;
    submitLabel: string;
    /** What the store of the folder or file allows. */
    rule: NameRule;
    /** The name it has now. */
    current?: string;
    onSubmit: (name: string) => Promise<void>;
    onClose: () => void;
}

/** Asks for the name of a folder or file in the open folder. */
export function PathNameDialog({ title, text, submitLabel, rule, current = "", onSubmit, onClose }: PathNameDialogProps) {
    const [name, setName] = useState(current);
    const wanted = name === current ? current : name.trim();
    const isAllowed = rule.allows(wanted);
    return (
        <FormDialog
            title={title}
            text={text}
            submitLabel={submitLabel}
            canSubmit={isAllowed && wanted !== current}
            onSubmit={() => onSubmit(wanted)}
            onClose={onClose}
        >
            <Input
                size="sm"
                autoFocus
                label="Name"
                value={name}
                onChange={setName}
                hint={rule.hint}
                isInvalid={wanted !== "" && !isAllowed}
                autoComplete="off"
                spellCheck="false"
            />
        </FormDialog>
    );
}
