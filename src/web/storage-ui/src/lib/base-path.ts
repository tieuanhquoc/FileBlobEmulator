const prefix = "/_ui";

/** What stands in front of every address of this page. A gateway with a single host name has blobs at the root and the page below a prefix. */
export const basePath = (): string => (location.pathname.startsWith(`${prefix}/`) ? prefix : "");

/** An address inside of this page, or one of its routes on the server, as the browser needs it. Whole URLs stay as they are. */
export const withBase = (address: string): string => (address.startsWith("/") ? basePath() + address : address);
