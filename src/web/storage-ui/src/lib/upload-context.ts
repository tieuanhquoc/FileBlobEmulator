import { createContext, useContext, useSyncExternalStore } from "react";
import type { Upload, UploadQueue } from "./upload-queue";

export const UploadContext = createContext<UploadQueue | null>(null);

export function useUploadQueue(): UploadQueue {
    const queue = useContext(UploadContext);
    if (!queue) throw new Error("There is no upload queue.");
    return queue;
}

export function useUploads(): readonly Upload[] {
    const queue = useUploadQueue();
    return useSyncExternalStore(queue.subscribe, queue.getSnapshot);
}
