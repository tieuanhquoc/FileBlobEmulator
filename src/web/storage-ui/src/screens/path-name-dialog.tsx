import { useState } from "react";
import { Input } from "@/components/base/input/input";
import { isPathPart } from "@/lib/names";
import { FormDialog } from "@/ui/form-dialog";

interface PathNameDialogProps {
    title: string;
    text: string;
    submitLabel: string;
    /** The name it has now. */
    current?: string;
    onSubmit: (name: string) => Promise<void>;
    onClose: () => void;
}

/** Asks for the name of a folder or blob in the open folder. */
export function PathNameDialog({ title, text, submitLabel, current = "", onSubmit, onClose }: PathNameDialogProps) {
    const [name, setName] = useState(current);
    const wanted = name === current ? current : name.trim();
    const isAllowed = isPathPart(wanted);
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
                hint="Any name without a slash."
                isInvalid={wanted !== "" && !isAllowed}
                autoComplete="off"
                spellCheck="false"
            />
        </FormDialog>
    );
}
