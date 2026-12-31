import { useEffect } from "react";
import { X } from "@untitledui/icons";
import { Button } from "@/components/base/buttons/button";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { ProgressBarBase } from "@/components/base/progress-indicators/progress-indicators";
import { countOf } from "@/lib/format";
import { useSession } from "@/lib/session-context";
import { useUploadQueue, useUploads } from "@/lib/upload-context";
import type { Upload } from "@/lib/upload-queue";

const percent = ({ sent, file }: Upload) => (file.size ? Math.floor((sent / file.size) * 100) : 0);

function UploadRow({ upload }: { upload: Upload }) {
    const queue = useUploadQueue();
    const { stores } = useSession();
    const { id, name, state, problem, store } = upload;
    // The files of every store are here, and this one does not have to be the one that is open.
    const place = stores.length > 1 ? `${store.name} in ${store.account}` : store.name;
    return (
        <li className="flex flex-col gap-1.5 px-4 py-2.5">
            <div className="flex items-center gap-2">
                <span className="min-w-0 flex-1 text-sm">
                    <span className="block truncate font-medium text-secondary" title={name}>
                        {name}
                    </span>
                    <span className="block truncate text-xs text-tertiary" title={place}>
                        to {place}
                    </span>
                </span>
                <span className="text-xs text-tertiary tabular-nums">{state === "sending" ? `${percent(upload)}%` : state === "waiting" ? "Waiting" : ""}</span>
                <ButtonUtility size="xs" color="tertiary" icon={X} aria-label={`Cancel ${name}`} onPress={() => queue.cancel(id)} />
            </div>
            {(state === "sending" || state === "waiting") && <ProgressBarBase value={percent(upload)} className="h-1.5" />}
            {state === "exists" && (
                <div className="flex items-center gap-2">
                    <p className="flex-1 text-xs text-warning-primary">This name exists already.</p>
                    <Button size="xs" color="secondary" onPress={() => queue.cancel(id)}>
                        Skip
                    </Button>
                    <Button size="xs" color="secondary-destructive" onPress={() => queue.retry(id, true)}>
                        Replace
                    </Button>
                </div>
            )}
            {state === "failed" && (
                <div className="flex items-center gap-2">
                    <p className="flex-1 text-xs text-error-primary">{problem}</p>
                    <Button size="xs" color="secondary" onPress={() => queue.retry(id)}>
                        Try again
                    </Button>
                </div>
            )}
        </li>
    );
}

export function UploadTray() {
    const uploads = useUploads();
    const isActive = uploads.some(({ state }) => state === "sending" || state === "waiting");

    useEffect(() => {
        if (!isActive) return;
        const warn = (event: BeforeUnloadEvent) => event.preventDefault();
        window.addEventListener("beforeunload", warn);
        return () => window.removeEventListener("beforeunload", warn);
    }, [isActive]);

    if (!uploads.length) return null;
    // Those that wait for an answer first, otherwise they could be out of sight.
    const ordered = uploads.toSorted((a, b) => Number(b.state === "exists" || b.state === "failed") - Number(a.state === "exists" || a.state === "failed"));
    return (
        <section aria-label="Uploads" className="fixed right-4 bottom-4 z-30 w-90 max-w-[calc(100vw-2rem)] rounded-xl bg-primary shadow-xl ring-1 ring-secondary_alt">
            <h2 className="border-b border-secondary px-4 py-3 text-sm font-semibold text-primary">
                {isActive ? "Uploading" : "Stopped"} {countOf(uploads.length, "file")}
            </h2>
            <ul className="max-h-72 divide-y divide-border-secondary overflow-y-auto">
                {ordered.slice(0, 50).map((upload) => (
                    <UploadRow key={upload.id} upload={upload} />
                ))}
            </ul>
        </section>
    );
}
