export type ResourceKind = "containers" | "shares" | "queues" | "tables";

const lowerCaseName = /^(?=.{3,63}$)[a-z0-9]+(-[a-z0-9]+)*$/;
const tableName = /^[A-Za-z][A-Za-z0-9]{2,62}$/;

export interface NameRule {
    hint: string;
    allows: (name: string) => boolean;
}

export const nameRules: Record<ResourceKind, NameRule> = {
    containers: {
        hint: "3 to 63 lowercase letters, digits and single hyphens.",
        // Containers of the service itself start with a dollar sign.
        allows: (name) => lowerCaseName.test(name) || ["$root", "$web", "$logs"].includes(name),
    },
    shares: { hint: "3 to 63 lowercase letters, digits and single hyphens.", allows: (name) => lowerCaseName.test(name) },
    queues: { hint: "3 to 63 lowercase letters, digits and single hyphens.", allows: (name) => lowerCaseName.test(name) },
    tables: { hint: "3 to 63 letters and digits, starting with a letter.", allows: (name) => tableName.test(name) },
};

/** For stores, users, apps and keys. Clients use the names of stores and keys as the name of an account. */
export const accountNameRule: NameRule = {
    hint: "3 to 24 small letters and digits, starting with a letter.",
    allows: (name) => /^[a-z][a-z0-9]{2,23}$/.test(name),
};

/** The part of a blob name after its last folder. A folder keeps its own name. */
export function lastPart(name: string): string {
    const end = name.endsWith("/") ? name.length - 1 : name.length;
    return name.slice(name.lastIndexOf("/", end - 1) + 1, end);
}

/** What a folder or blob can be called. Browsers and SDKs shorten addresses with "." and "..", so those could not be opened. */
export const isPathPart = (name: string): boolean => /^[^/\p{Cc}]+$/u.test(name) && name !== "." && name !== "..";

/** What folders and files can be called. File shares follow the rules of Windows. */
export const pathRules: Record<"containers" | "shares", NameRule> = {
    containers: { hint: "Any name without a slash.", allows: isPathPart },
    shares: { hint: 'Up to 255 characters, without \\ / : * ? " < > |', allows: (name) => isPathPart(name) && name.length <= 255 && !/[\\:*?"<>|]/.test(name) },
};

export interface Crumb {
    name: string;
    /** Prefix that opens this folder. */
    path: string;
}

export function crumbsOf(path: string): Crumb[] {
    const parts = path.split("/").slice(0, -1);
    return parts.map((name, index) => ({ name, path: `${parts.slice(0, index + 1).join("/")}/` }));
}

/** Reads lines of the form name=value. Returns the first line that cannot be used, if there is one. */
export function parsePairs(text: string, isAllowed: (name: string, value: string) => boolean): { pairs: Record<string, string>; wrong?: string } {
    const pairs: Record<string, string> = {};
    for (const line of text.split("\n")) {
        if (!line.trim()) continue;
        const at = line.indexOf("=");
        const name = line.slice(0, Math.max(at, 0)).trim();
        const value = line.slice(at + 1).trim();
        if (at <= 0 || name in pairs || !isAllowed(name, value)) return { pairs, wrong: line };
        pairs[name] = value;
    }
    return { pairs };
}

export const formatPairs = (pairs: Record<string, string>): string =>
    Object.entries(pairs)
        .map(([name, value]) => `${name}=${value}`)
        .join("\n");

/** Whether the text form loses nothing. A tag can have "=" in its name or a space at its end. */
export function canBeText(pairs: Record<string, string>): boolean {
    const again = parsePairs(formatPairs(pairs), () => true).pairs;
    const names = Object.keys(pairs);
    return names.length === Object.keys(again).length && names.every((name) => again[name] === pairs[name]);
}

/** Metadata travels in headers, where only these characters arrive unchanged. */
export const isMetadata = (name: string, value: string): boolean => /^[A-Za-z_][A-Za-z0-9_]*$/.test(name) && /^[\x20-\x7e]*$/.test(value);

export const isTag = (name: string, value: string): boolean => /^[\w +\-./:=]{1,128}$/.test(name) && /^[\w +\-./:=]{0,256}$/.test(value);
