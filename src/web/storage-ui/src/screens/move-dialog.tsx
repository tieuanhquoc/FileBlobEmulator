import { useState } from "react";
import type { Entry, Place } from "@/api/entries";
import type { StoreKind } from "@/lib/file-store";
import { countOf } from "@/lib/format";
import { FormDialog } from "@/ui/form-dialog";
import { FolderBrowser } from "./folder-browser";

interface MoveDialogProps {
    kind: StoreKind;
    from: Place;
    chosen: Entry[];
    text: string;
    onMove: (to: Place) => Promise<void>;
    onClose: () => void;
}

export function MoveDialog({ kind, from, chosen, text, onMove, onClose }: MoveDialogProps) {
    const [to, setTo] = useState<Place | undefined>(from);
    const isHere = to?.container === from.container && to.path === from.path;
    return (
        <FormDialog
            title={`Move ${countOf(chosen.length, "item")}`}
            text={text}
            submitLabel="Move here"
            canSubmit={to !== undefined && !isHere}
            onSubmit={async () => to && (await onMove(to))}
            onClose={onClose}
        >
            <FolderBrowser
                label="Move to"
                kind={kind}
                place={to}
                onOpen={setTo}
                // A folder cannot go into itself.
                hidden={to?.container === from.container ? chosen.map((entry) => entry.name) : []}
            />
        </FormDialog>
    );
}
