import { useCallback } from "react";
import { useLocation } from "wouter";
import type { Store } from "@/api/session";
import { basePath } from "./base-path";

/*
 * Which store is open stands in the address: "/containers" is about the main store, "/store/other/containers" about
 * another one. So a link, a second tab and the back button always lead to the store they were made in, even when both
 * have a container of the same name.
 */

const pattern = /^\/store\/([^/]+)/;

/** Undefined when the address names none, which means the main one. */
export const storeNameIn = (path: string): string | undefined => pattern.exec(path)?.[1];

export const storeAddress = ({ name, isMain }: Pick<Store, "name" | "isMain">): string => (isMain ? "" : `/store/${name}`);

/** Opens another store at the same kind of screen. What is open in this one does not have to exist there. */
export function useGoToStore(): (store: Pick<Store, "name" | "isMain">, screen?: string) => void {
    const [path, navigate] = useLocation();
    const current = `/${path.split("/")[1] ?? ""}`;
    // The sign tells the router that the address is complete, and not one inside of the open store.
    return useCallback((store, screen = current) => navigate(`~${basePath()}${storeAddress(store)}${screen}`), [navigate, current]);
}
