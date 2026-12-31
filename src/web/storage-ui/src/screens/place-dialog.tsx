import { type KeyboardEvent, useState } from "react";
import type { Place } from "@/api/entries";
import { checkBucket } from "@/api/buckets";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { withParents } from "@/lib/migration";
import { isPathPart, nameRules } from "@/lib/names";
import { useSession } from "@/lib/session-context";
import { FormDialog } from "@/ui/form-dialog";
import { BucketField, useHasBuckets } from "./bucket-choice";
import { FolderBrowser } from "./folder-browser";

export interface ChosenPlace {
    place: Place;
    /** For the container, when it does not exist yet. */
    bucket: string;
    added: Place[];
}

interface PlaceDialogProps {
    /** What will be copied there. */
    name: string;
    start: Place;
    added: Place[];
    buckets: Record<string, string>;
    /** False also while it is unknown. */
    isNew: (container: string) => boolean;
    onChoose: (chosen: ChosenPlace) => void;
    onClose: () => void;
}

/** Asks for a container and a folder in it. New ones are only written down here, the copy creates them. */
export function PlaceDialog({ name, start, added: addedBefore, buckets: bucketsBefore, isNew, onChoose, onClose }: PlaceDialogProps) {
    const { account } = useSession();
    const hasBuckets = useHasBuckets();
    // A name that cannot be used here is no container to open.
    const [place, setPlace] = useState<Place | undefined>(nameRules.containers.allows(start.container) ? start : undefined);
    const [added, setAdded] = useState(() => [...addedBefore, ...(place && isNew(place.container) ? withParents(place) : [])]);
    const [buckets, setBuckets] = useState(bucketsBefore);
    const [newName, setNewName] = useState("");
    const [mistake, setMistake] = useState<string>();
    const isNewContainer = place !== undefined && isNew(place.container);

    const open = (next: Place | undefined) => {
        setPlace(next);
        setNewName("");
        setMistake(undefined);
    };

    const add = () => {
        // Spaces belong to the name of a folder, but not to that of a container.
        const wanted = place ? newName : newName.trim();
        if (place ? !isPathPart(wanted) : !nameRules.containers.allows(wanted)) {
            setMistake(place ? "Use any name without a slash." : nameRules.containers.hint);
            return;
        }
        const next = place ? { container: place.container, path: `${place.path}${wanted}/` } : { container: wanted, path: "" };
        setAdded((before) => [...before, next]);
        open(next);
    };

    const addOnEnter = (event: KeyboardEvent) => {
        if (event.key !== "Enter") return;
        // It would choose what is open instead.
        event.preventDefault();
        add();
    };

    const choose = async () => {
        if (newName) {
            // Somebody typed a name and did not add it, so what is open is not what they mean.
            add();
            return "keep open" as const;
        }
        const bucket = (isNewContainer && buckets[place.container]?.trim()) || "";
        if (bucket) await checkBucket(account, bucket);
        onChoose({ place: place!, bucket, added });
    };

    return (
        <FormDialog
            title={`Where should ${name} go?`}
            text="Open a container and, if you want, a folder in it."
            submitLabel={place?.path ? "Choose this folder" : "Choose this container"}
            canSubmit={place !== undefined}
            onSubmit={choose}
            onClose={onClose}
        >
            <FolderBrowser label="Copy to" place={place} onOpen={open} added={added} isNew={isNewContainer}>
                <div className="flex items-start gap-2">
                    <Input
                        size="sm"
                        className="min-w-0 flex-1"
                        aria-label={place ? "New folder" : "New container"}
                        placeholder={place ? "New folder" : "New container"}
                        value={newName}
                        onChange={(text) => {
                            setNewName(text);
                            setMistake(undefined);
                        }}
                        onKeyDown={addOnEnter}
                        isInvalid={mistake !== undefined}
                        hint={mistake}
                        autoComplete="off"
                        spellCheck="false"
                    />
                    <Button size="sm" color="secondary" onPress={add} isDisabled={!newName.trim()}>
                        {place ? "Add folder" : "Add container"}
                    </Button>
                </div>
            </FolderBrowser>
            {hasBuckets && isNewContainer && (
                <BucketField
                    value={buckets[place.container] ?? ""}
                    onChange={(bucket) => setBuckets((before) => ({ ...before, [place.container]: bucket }))}
                    hint={`An existing bucket for the files of ${place.container}. Leave it empty for the default one.`}
                />
            )}
        </FormDialog>
    );
}
