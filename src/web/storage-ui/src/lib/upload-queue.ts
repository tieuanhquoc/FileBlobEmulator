import { FileExistsError, type UploadOptions } from "@/api/entries";
import { isAbort, toProblem } from "@/api/problem";
import type { FileStore } from "./file-store";

export interface Upload {
    id: number;
    store: Pick<FileStore, "account" | "name" | "key" | "upload">;
    /** With its folders. */
    name: string;
    file: File;
    /** "exists" waits for the person to decide, so that nothing is overwritten by accident. */
    state: "waiting" | "sending" | "exists" | "failed";
    sent: number;
    problem?: string;
}

export type Send = (upload: Upload, options: UploadOptions) => Promise<void>;

const parallelFiles = 2;

/** Files on their way to the server. Lives outside of the screens, so that uploads go on while people look around. */
export class UploadQueue {
    private uploads: readonly Upload[] = [];
    private readonly listeners = new Set<() => void>();
    private readonly running = new Map<number, AbortController>();
    private readonly allowedToReplace = new Set<number>();
    private readonly sent: Upload[] = [];
    private lastId = 0;

    constructor(
        private readonly send: Send,
        private readonly onSent: (upload: Upload) => void,
        /** Gets all files that arrived since the last time, when no more are being sent. */
        private readonly onFinished: (uploads: Upload[]) => void,
    ) {}

    readonly subscribe = (listener: () => void): (() => void) => {
        this.listeners.add(listener);
        return () => this.listeners.delete(listener);
    };

    readonly getSnapshot = (): readonly Upload[] => this.uploads;

    add(store: Upload["store"], files: { name: string; file: File }[]): void {
        const added = files.map(({ name, file }): Upload => ({ id: ++this.lastId, store, name, file, state: "waiting", sent: 0 }));
        this.set([...this.uploads, ...added]);
        this.startNext();
    }

    /** Sends a file again that stopped because its name exists or because of an error. */
    retry(id: number, replace = this.allowedToReplace.has(id)): void {
        if (replace) this.allowedToReplace.add(id);
        this.change(id, { state: "waiting", sent: 0, problem: undefined });
        this.startNext();
    }

    /** Stops the file, or takes it off the list when it is not being sent. */
    cancel(id: number): void {
        this.running.get(id)?.abort();
        this.remove(id);
    }

    cancelAll(): void {
        this.set([]);
        for (const controller of this.running.values()) controller.abort();
    }

    private startNext(): void {
        for (const upload of this.uploads) {
            if (this.running.size >= parallelFiles) return;
            if (upload.state === "waiting" && !this.running.has(upload.id)) void this.start(upload);
        }
    }

    private async start(upload: Upload): Promise<void> {
        const { id } = upload;
        const controller = new AbortController();
        this.running.set(id, controller);
        this.change(id, { state: "sending" });
        try {
            await this.send(upload, {
                replace: this.allowedToReplace.has(id),
                abortSignal: controller.signal,
                onProgress: (sent) => this.change(id, { sent }),
            });
            this.remove(id);
            this.sent.push(upload);
            this.onSent(upload);
        } catch (error) {
            if (error instanceof FileExistsError) this.change(id, { state: "exists" });
            else if (!isAbort(error)) this.change(id, { state: "failed", problem: toProblem(error).text });
        } finally {
            this.running.delete(id);
            this.startNext();
            if (this.running.size === 0 && this.sent.length > 0) this.onFinished(this.sent.splice(0));
        }
    }

    private change(id: number, values: Partial<Upload>): void {
        this.set(this.uploads.map((upload) => (upload.id === id ? { ...upload, ...values } : upload)));
    }

    private remove(id: number): void {
        this.allowedToReplace.delete(id);
        this.set(this.uploads.filter((upload) => upload.id !== id));
    }

    private set(uploads: readonly Upload[]): void {
        this.uploads = uploads;
        for (const listener of this.listeners) listener();
    }
}
