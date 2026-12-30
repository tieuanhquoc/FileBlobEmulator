import { QueryClient } from "@tanstack/react-query";
import type { SignedIn } from "@/api/session";

export const sessionKey = ["session"];

/** Only knows who is signed in. What is in a store has a client of its own, so that nothing of one is shown in another. */
export const sessionClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });

/**
 * Says for whom a request is. All windows of a browser share the cookie of the session, so another one can sign in
 * somebody else while this one still shows the person before. The server then refuses what this one sends.
 */
export function pageUserHeader(): Record<string, string> {
    const signedIn = sessionClient.getQueryData<SignedIn | null>(sessionKey);
    // Not a valid name of a user.
    return signedIn ? { "X-Page-User": signedIn.user ?? "account-key" } : {};
}
