import { createContext, useCallback, useContext } from "react";
import { type QueryClient, useQuery } from "@tanstack/react-query";
import { readMyself, readStores, readUsers } from "@/api/accounts";
import { refreshSession } from "./query-client";

/** For what is the same in every store: users, keys, stores and the migration. */
export const ServerClientContext = createContext<QueryClient | null>(null);

export function useServerClient(): QueryClient {
    const client = useContext(ServerClientContext);
    if (!client) throw new Error("Nobody is signed in.");
    return client;
}

/** Everything about users, keys and stores. A change of one is often shown at another. */
const accountsKey = ["accounts"];

export const useMyself = () => useQuery({ queryKey: [...accountsKey, "me"], queryFn: readMyself }, useServerClient());

/** Only for admins. */
export const useUsers = () => useQuery({ queryKey: [...accountsKey, "users"], queryFn: readUsers }, useServerClient());

/** Only for admins. */
export const useStores = () => useQuery({ queryKey: [...accountsKey, "stores"], queryFn: readStores }, useServerClient());

/** For after a change, and for somebody who wants to see the changes of others. The session tells which stores there are. */
export function useRefreshAccounts(): () => Promise<void> {
    const client = useServerClient();
    return useCallback(async () => {
        await Promise.all([refreshSession(), client.invalidateQueries({ queryKey: accountsKey })]);
    }, [client]);
}
