import { type ReactNode, useState } from "react";
import { Input } from "@/components/base/input/input";
import { FormDialog } from "./form-dialog";

interface DeleteDialogProps {
    title: string;
    text: ReactNode;
    submitLabel: string;
    /** Has to be typed before the button works. For everything that takes other data with it. */
    confirmText?: string;
    onDelete: () => Promise<void>;
    onClose: () => void;
}

export function DeleteDialog({ title, text, submitLabel, confirmText, onDelete, onClose }: DeleteDialogProps) {
    const [typed, setTyped] = useState("");
    return (
        <FormDialog
            title={title}
            text={text}
            submitLabel={submitLabel}
            isDestructive
            canSubmit={!confirmText || typed === confirmText}
            onSubmit={onDelete}
            onClose={onClose}
        >
            {confirmText && <Input size="sm" autoFocus label={`Type "${confirmText}" to confirm`} value={typed} onChange={setTyped} autoComplete="off" />}
        </FormDialog>
    );
}
