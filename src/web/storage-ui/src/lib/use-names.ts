import { useQueries } from "@tanstack/react-query";
import type { ResourceKind } from "./names";
import { resourceKey, resourceTypes } from "./resources";

interface Names {
    /** In the order of the kinds. Undefined until all names of one kind are known. */
    lists: (readonly string[] | undefined)[];
    error: Error | null;
}

/** All names of some kinds in a store, which does not have to be the open one. */
export function useNames(account: string, kinds: readonly ResourceKind[]): Names {
    return useQueries({
        queries: kinds.map((kind) => ({
            queryKey: resourceKey(kind, "all", "of store", account),
            queryFn: async ({ signal }: { signal: AbortSignal }) => {
                const names: string[] = [];
                let next: string | undefined;
                do {
                    const page = await resourceTypes[kind].list(account, "", next, signal);
                    names.push(...page.items.map(({ name }) => name));
                    next = page.next;
                } while (next);
                return names;
            },
        })),
        combine: (results) => ({ lists: results.map(({ data }) => data), error: results.find(({ error }) => error)?.error ?? null }),
    });
}
