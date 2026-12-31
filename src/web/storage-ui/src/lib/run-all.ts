import { checkSession } from "./query-client";

export interface RunResult {
    done: number;
    failed: { name: string; error: unknown }[];
}

/** Runs one action for many names, a few at a time. One failure does not stop the others. */
export async function runAll<T>(items: T[], nameOf: (item: T) => string, action: (item: T) => Promise<void>, parallel = 4): Promise<RunResult> {
    const result: RunResult = { done: 0, failed: [] };
    const waiting = [...items];
    const work = async () => {
        for (let item = waiting.shift(); item !== undefined; item = waiting.shift()) {
            try {
                await action(item);
                result.done++;
            } catch (error) {
                checkSession(error);
                result.failed.push({ name: nameOf(item), error });
            }
        }
    };
    await Promise.all(Array.from({ length: Math.min(parallel, items.length) }, work));
    return result;
}
