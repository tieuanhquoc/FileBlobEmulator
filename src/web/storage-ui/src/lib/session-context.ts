import { createContext, useContext } from "react";
import type { Session } from "@/api/session";
import type { ResourceKind } from "./names";
import { resourceTypes } from "./resources";
import { includes, roleFor } from "./rights";

export const SessionContext = createContext<Session | null>(null);

/** Only for parts of the page that are shown after signing in. */
export function useSession(): Session {
    const session = useContext(SessionContext);
    if (!session) throw new Error("Nobody is signed in.");
    return session;
}

/** What the person may do with one container, file share, queue or table. */
export function useRights(kind: ResourceKind, name: string): { canWrite: boolean; canManage: boolean } {
    const role = roleFor(useSession(), resourceTypes[kind].service, name);
    return { canWrite: includes(role, "Writer"), canManage: includes(role, "Manager") };
}
