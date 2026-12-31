import { createContext, type Dispatch, type SetStateAction, useContext, useEffect, useRef } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { type MigrationRun, readMigration } from "@/api/migration";
import type { TypedMigration } from "./migration";
import { useSession } from "./session-context";
import { useServerClient } from "./use-accounts";

export const migrationKey = ["migration"];

export const isActive = (run: MigrationRun | null | undefined): boolean => run?.state === "running" || run?.state === "stopping";

export function useMigration(isWatched = false) {
    const enabled = useSession().migration;
    return useQuery(
        {
            queryKey: migrationKey,
            queryFn: readMigration,
            enabled,
            refetchInterval: ({ state }) => isWatched && isActive(state.data) && 1000,
        },
        useServerClient(),
    );
}

/** For the one part of the page that is always there. It keeps the state up to date for all others. */
export function useWatchedMigration(): MigrationRun | null | undefined {
    const client = useQueryClient();
    const { data } = useMigration(true);
    const isCopying = isActive(data) && !data!.isCheck;
    const wasCopying = useRef(false);
    useEffect(() => {
        // Whatever is on the screen can have changed.
        if (wasCopying.current && !isCopying) void client.invalidateQueries();
        wasCopying.current = isCopying;
    }, [client, isCopying]);
    return data;
}

type TypedState = [typed: TypedMigration | undefined, setTyped: Dispatch<SetStateAction<TypedMigration | undefined>>];

/** Stays when somebody opens another screen or store, and is gone after signing out or loading the page again. */
export const TypedMigrationContext = createContext<TypedState>([undefined, () => {}]);

export const useTypedMigration = (): TypedState => useContext(TypedMigrationContext);
