import { useMemo } from "react";
import { navigate, useLocationProperty } from "wouter/use-browser-location";

const readSearch = () => location.search;

/**
 * What stands behind the "?" of the address, and a function to replace it. The hook of the router decodes it twice, which
 * makes "a%20b" to "a b". Those are names of two different blobs.
 */
export function useAddress(): [URLSearchParams, (values: Record<string, string>) => void] {
    const search = useLocationProperty(readSearch, () => "");
    const parameters = useMemo(() => new URLSearchParams(search), [search]);
    return [parameters, replaceSearch];
}

function replaceSearch(values: Record<string, string>): void {
    const query = new URLSearchParams(values).toString();
    navigate(query ? `${location.pathname}?${query}` : location.pathname);
}
