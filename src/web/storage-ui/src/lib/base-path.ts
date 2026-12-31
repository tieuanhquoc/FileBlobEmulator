const prefix = "/_ui";

/** What stands in front of every address of this page. A gateway with a single host name has blobs at the root and the page below a prefix. */
export const basePath = (): string => (location.pathname.startsWith(`${prefix}/`) ? prefix : "");

/** An address inside of this page as the browser needs it. Links do this themselves. Whole URLs stay as they are. */
export const withBase = (address: string, base = basePath()): string => (address.startsWith("/") ? base + address : address);

/** One of the routes on the server. It is a whole URL, because a link would put the prefix in front of anything else a second time. */
export const serverUrl = (path: string): string => location.origin + basePath() + path;
