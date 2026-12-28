import { createContext, useContext } from "react";
import type { Session } from "@/api/session";

export const SessionContext = createContext<Session | null>(null);

/** Only for parts of the page that are shown after signing in. */
export function useSession(): Session {
    const session = useContext(SessionContext);
    if (!session) throw new Error("Nobody is signed in.");
    return session;
}
