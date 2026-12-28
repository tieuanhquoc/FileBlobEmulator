import { createContext, type Dispatch, type SetStateAction, useContext, useEffect, useRef } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { type MigrationRun, readMigration } from "@/api/migration";
import type { MigrationDraft } from "./migration";
import { sessionKey } from "./query-client";
import { useSession } from "./session-context";

export const migrationKey = ["migration"];

export const isActive = (run: MigrationRun | null | undefined): boolean => run?.state === "running" || run?.state === "stopping";

export function useMigration(isWatched = false) {
    const enabled = useSession().migration;
    return useQuery({
        queryKey: migrationKey,
        queryFn: readMigration,
        enabled,
        refetchInterval: ({ state }) => isWatched && isActive(state.data) && 1000,
    });
}

/** For the one part of the page that is always there. It keeps the state up to date for all others. */
export function useWatchedMigration(): MigrationRun | null | undefined {
    const client = useQueryClient();
    const { data } = useMigration(true);
    const isCopying = isActive(data) && !data!.isCheck;
    const wasCopying = useRef(false);
    useEffect(() => {
        // Whatever is on the screen can have changed.
        if (wasCopying.current && !isCopying) void client.invalidateQueries({ predicate: ({ queryKey }) => ![sessionKey[0], migrationKey[0]].includes(queryKey[0] as string) });
        wasCopying.current = isCopying;
    }, [client, isCopying]);
    return data;
}

type DraftState = [draft: MigrationDraft | undefined, setDraft: Dispatch<SetStateAction<MigrationDraft | undefined>>];

/** Stays when somebody opens another screen, and is gone after signing out or loading the page again. */
export const MigrationDraftContext = createContext<DraftState>([undefined, () => {}]);

export const useMigrationDraft = (): DraftState => useContext(MigrationDraftContext);
