import { useState } from "react";
import { Edit01 } from "@untitledui/icons";
import { Button } from "@/components/base/buttons/button";
import { Checkbox } from "@/components/base/checkbox/checkbox";
import { InputBase, TextField } from "@/components/base/input/input";
import { amountOf, type Choice, itemKey, kindLabels, type MigrationDraft, pathOf, type Reviewed, withParents } from "@/lib/migration";
import { cx } from "@/utils/cx";
import { useHasBuckets } from "./bucket-choice";
import { PlaceDialog } from "./place-dialog";

interface MigrationTargetsProps {
    rows: Reviewed[];
    /** The source calls its containers buckets. */
    isS3: boolean;
    draft: MigrationDraft;
    isNewContainer: (name: string) => boolean;
    onChange: (change: Partial<MigrationDraft>) => void;
}

const columns = "grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-2 px-4 sm:grid-cols-[auto_minmax(0,2fr)_minmax(0,3fr)]";

/** Says what of the source is copied, and where it goes. */
export function MigrationTargets({ rows, isS3, draft, isNewContainer, onChange }: MigrationTargetsProps) {
    const [placing, setPlacing] = useState<Reviewed>();
    const hasBuckets = useHasBuckets();
    const chosen = rows.filter(({ choice }) => choice.isChosen).length;
    const change = (changed: Reviewed[], update: Partial<Choice>) =>
        onChange({ choices: { ...draft.choices, ...Object.fromEntries(changed.map(({ item, choice }) => [itemKey(item), { ...choice, ...update }])) } });

    const noteOf = ({ item, choice, note, isWrong }: Reviewed) => {
        const isNew = item.kind === "container" && choice.isChosen && !isWrong && isNewContainer(choice.to);
        return isNew && hasBuckets ? `${note}, in ${draft.buckets[choice.to] ? `bucket ${draft.buckets[choice.to]}` : "the default bucket"}` : note;
    };

    return (
        <div className="overflow-hidden rounded-lg ring-1 ring-secondary">
            <div className={cx(columns, "border-b border-secondary bg-secondary py-2 text-xs font-semibold text-quaternary")}>
                <Checkbox
                    aria-label="Copy everything"
                    isSelected={chosen === rows.length}
                    isIndeterminate={chosen > 0 && chosen < rows.length}
                    onChange={(isChosen) => change(rows, { isChosen })}
                />
                <span>From</span>
                <span className="hidden sm:block">To</span>
            </div>
            <ul aria-label="What goes where" className="max-h-120 divide-y divide-secondary overflow-y-auto">
                {rows.map((row) => {
                    const { item, choice, isWrong } = row;
                    const note = noteOf(row);
                    return (
                        <li key={itemKey(item)} aria-label={item.name} className={cx(columns, "py-3")}>
                            <Checkbox aria-label={`Copy ${item.name}`} isSelected={choice.isChosen} onChange={(isChosen) => change([row], { isChosen })} className="pt-0.5" />
                            <div className="min-w-0 text-sm">
                                <p className="font-medium wrap-anywhere text-primary">{item.name}</p>
                                <p className="text-tertiary">
                                    {isS3 ? "Bucket" : kindLabels[item.kind]}, {amountOf(item)}
                                </p>
                                {item.problems > 0 && <p className="text-warning-primary">{item.problems.toLocaleString("en")} cannot be copied</p>}
                            </div>
                            <div className="col-start-2 flex min-w-0 flex-col gap-1 sm:col-start-3">
                                {item.kind === "container" ? (
                                    <div className="flex min-w-0 items-start gap-3">
                                        <span className={cx("min-w-0 flex-1 text-sm font-medium wrap-anywhere", choice.isChosen ? "text-primary" : "text-quaternary")}>{pathOf(choice)}</span>
                                        <Button
                                            size="xs"
                                            color="link-color"
                                            iconLeading={Edit01}
                                            isDisabled={!choice.isChosen}
                                            aria-label={`Change where ${item.name} goes`}
                                            onPress={() => setPlacing(row)}
                                        >
                                            Change
                                        </Button>
                                    </div>
                                ) : (
                                    <TextField
                                        size="sm"
                                        aria-label={`Name of ${item.name} here`}
                                        value={choice.to}
                                        onChange={(to) => change([row], { to: to.trim() })}
                                        isDisabled={!choice.isChosen}
                                        isInvalid={isWrong}
                                    >
                                        <InputBase autoComplete="off" spellCheck="false" />
                                    </TextField>
                                )}
                                {note && <p className={cx("text-sm", isWrong ? "text-error-primary" : "text-tertiary")}>{note}</p>}
                            </div>
                        </li>
                    );
                })}
            </ul>
            {placing && (
                <PlaceDialog
                    name={placing.item.name}
                    start={{ container: placing.choice.to, path: placing.choice.folder }}
                    // Where others go, whether that exists already or not.
                    added={[...draft.added, ...rows.filter(({ item, isWrong }) => item.kind === "container" && !isWrong).flatMap(({ choice }) => withParents({ container: choice.to, path: choice.folder }))]}
                    buckets={draft.buckets}
                    isNew={isNewContainer}
                    onChoose={({ place, bucket, added }) =>
                        onChange({
                            added,
                            buckets: { ...draft.buckets, [place.container]: bucket },
                            choices: { ...draft.choices, [itemKey(placing.item)]: { isChosen: true, to: place.container, folder: place.path } },
                        })
                    }
                    onClose={() => setPlacing(undefined)}
                />
            )}
        </div>
    );
}
