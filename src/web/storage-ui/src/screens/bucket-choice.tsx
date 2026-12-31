import { type FormEvent, useId, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { type Buckets, chooseBucket, readBuckets } from "@/api/buckets";
import { toProblem } from "@/api/problem";
import { Button } from "@/components/base/buttons/button";
import { HintText } from "@/components/base/input/hint-text";
import { InputBase, TextField } from "@/components/base/input/input";
import { Label } from "@/components/base/input/label";
import { resourceKey } from "@/lib/resources";
import { useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";

// Belongs to the containers, so it is loaded again together with them.
const bucketsKey = resourceKey("containers", "all", "buckets");

/** Whether containers can have a bucket of their own, and this person can choose it. */
export function useHasBuckets(): boolean {
    const { content, isAdmin } = useSession();
    return content === "S3" && isAdmin;
}

function useBuckets() {
    const { account } = useSession();
    const enabled = useHasBuckets();
    return useQuery({ queryKey: bucketsKey, queryFn: () => readBuckets(account), enabled });
}

export function BucketCell({ container }: { container: string }) {
    const { data, isPending } = useBuckets();
    const own = data?.chosen[container];
    return own ? <span className="truncate">{own}</span> : <span className="truncate text-quaternary">{isPending ? "…" : (data?.default ?? "–")}</span>;
}

interface BucketFieldProps {
    value: string;
    onChange: (bucket: string) => void;
    hint: string;
    /** What the server said about the bucket. */
    problem?: string;
}

/** Takes any name, and offers the buckets that are in use. */
export function BucketField({ value, onChange, hint, problem }: BucketFieldProps) {
    const { data } = useBuckets();
    const listId = useId();
    return (
        <TextField size="sm" value={value} onChange={onChange} isInvalid={problem !== undefined}>
            <Label>Bucket</Label>
            <InputBase list={listId} placeholder={data?.default} autoComplete="off" spellCheck="false" />
            <HintText isInvalid={problem !== undefined}>{problem ?? hint}</HintText>
            <datalist id={listId}>
                {data?.known.map((bucket) => (
                    <option key={bucket} value={bucket} />
                ))}
            </datalist>
        </TextField>
    );
}

function BucketForm({ container, saved }: { container: string; saved: string }) {
    const { account } = useSession();
    const client = useQueryClient();
    const [bucket, setBucket] = useState(saved);
    const wanted = bucket.trim();
    const change = useMutation({
        mutationFn: () => chooseBucket(account, container, wanted),
        onSuccess: (buckets: Buckets) => {
            client.setQueryData(bucketsKey, buckets);
            // Naming the default one is the same as leaving the field empty.
            setBucket(buckets.chosen[container] ?? "");
            showDone(`New files go to ${wanted || buckets.default}`);
        },
    });
    const submit = (event: FormEvent) => {
        event.preventDefault();
        if (wanted !== saved && !change.isPending) change.mutate();
    };

    return (
        <form onSubmit={submit} noValidate className="flex flex-col items-start gap-3">
            <BucketField
                value={bucket}
                onChange={(text) => {
                    setBucket(text);
                    change.reset();
                }}
                hint="Only for new files. Files that are here already stay in their bucket. Leave it empty for the default one."
                problem={change.error ? toProblem(change.error).text : undefined}
            />
            <Button size="sm" color="secondary" type="submit" isDisabled={wanted === saved} isLoading={change.isPending} showTextWhileLoading>
                Save bucket
            </Button>
        </form>
    );
}

/** Shows nothing when there is no bucket to choose. */
export function BucketSection({ container }: { container: string }) {
    const { data, error } = useBuckets();
    if (error) return <p className="text-sm text-error-primary">{toProblem(error).text}</p>;
    if (!data) return null;
    const saved = data.chosen[container] ?? "";
    return <BucketForm key={saved} container={container} saved={saved} />;
}
