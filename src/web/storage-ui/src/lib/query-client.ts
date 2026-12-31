import { MutationCache, QueryCache, QueryClient } from "@tanstack/react-query";
import { toProblem } from "@/api/problem";
import type { SignedIn } from "@/api/session";
import { sessionClient, sessionKey } from "./session-client";

/** Tells the other windows that somebody has signed in or out, because they all share one session. */
const windows = new BroadcastChannel("session");

/** Shows what belongs to this person, or the sign-in page for null. Everything that was loaded for somebody else is dropped with the pages behind it. */
export async function showSession(signedIn: SignedIn | null): Promise<void> {
    // An answer from before would put the last person back.
    await sessionClient.cancelQueries({ queryKey: sessionKey });
    sessionClient.setQueryData(sessionKey, signedIn);
    windows.postMessage(null);
}

/** For a change of the stores or permissions, which are a part of the session. */
export const refreshSession = (): Promise<void> => sessionClient.invalidateQueries({ queryKey: sessionKey });

export const followOtherWindows = (): void => void (windows.onmessage = () => void refreshSession());

/**
 * The server forgets everyone when it restarts, and whoever was away for long. It also refuses this page when somebody
 * else has signed in meanwhile, or when it thinks that a person has more access than is left. Asking again who is signed
 * in is right for all of them.
 */
export function checkSession(error: unknown): void {
    const { status } = toProblem(error);
    if (status === 401 || status === 403) void refreshSession();
}

/** Queries and mutations check the session themselves. Requests made in another way have to call checkSession. */
export const createClient = (): QueryClient =>
    new QueryClient({
        queryCache: new QueryCache({ onError: checkSession }),
        mutationCache: new MutationCache({ onError: checkSession }),
        defaultOptions: { queries: { retry: false, staleTime: 10_000 } },
    });
