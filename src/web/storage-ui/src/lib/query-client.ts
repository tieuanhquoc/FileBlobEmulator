import { MutationCache, QueryCache, QueryClient } from "@tanstack/react-query";
import { toProblem } from "@/api/problem";

export const sessionKey = ["session"];

/** Shows the sign-in page and drops what was loaded. The session itself has to stay, because the page is watching it. */
export function endSession(client: QueryClient): void {
    client.setQueryData(sessionKey, null);
    client.removeQueries({ predicate: ({ queryKey }) => queryKey[0] !== sessionKey[0] });
}

/** The server forgets everyone when it restarts, and whoever was away for long.Whatever request notices it first leads back to signing in. */
export function checkSession(client: QueryClient, error: unknown): void {
    if (toProblem(error).status === 401) endSession(client);
}

/** Queries and mutations check the session themselves. Requests made in another way have to call checkSession. */
export function createQueryClient(): QueryClient {
    const onError = (error: unknown) => checkSession(client, error);
    const client: QueryClient = new QueryClient({
        queryCache: new QueryCache({ onError }),
        mutationCache: new MutationCache({ onError }),
        defaultOptions: { queries: { retry: false, staleTime: 10_000 } },
    });
    return client;
}
