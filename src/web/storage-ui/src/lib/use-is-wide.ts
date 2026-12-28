import { useSyncExternalStore } from "react";

const query = window.matchMedia("(min-width: 1180px)");

const subscribe = (listener: () => void) => {
    query.addEventListener("change", listener);
    return () => query.removeEventListener("change", listener);
};

/** Whether the details fit next to the list. */
export const useIsWide = (): boolean => useSyncExternalStore(subscribe, () => query.matches);
