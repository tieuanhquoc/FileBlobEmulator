import { serverUrl } from "@/lib/base-path";
import { request, RequestError } from "./problem";

export type Service = "blob" | "queue" | "table" | "file";

/** Each one includes those before it. */
export type Role = "Reader" | "Writer" | "Manager";

/** What somebody may do. Whatever no permission covers is refused. */
export interface Permission {
    store: string;
    /** Null for all services. */
    service: Service | null;
    /** One name, the beginning of names with a star at the end, or only the star. */
    name: string;
    role: Role;
}

/** Holds data of its own. Another store can have a container of the same name. */
export interface Store {
    name: string;
    /** The one of the settings of the server. */
    isMain: boolean;
    /** Where clients find the services, when this page came through the gateway. */
    addresses: Record<Service, string> | null;
}

/** Somebody who can use this page, and what the server told about itself. */
export interface Visitor {
    mustChangePassword: false;
    /** Null for whoever has the account key. */
    user: string | null;
    isAdmin: boolean;
    /** Only those that this person can reach. */
    stores: Store[];
    /** Null for admins, who may do everything. */
    permissions: Permission[] | null;
    /** Where the server keeps content, for example Disk. */
    content: string;
    /** The database of the server, for example SQLite. */
    metadata: string;
    /** Ports inside the machine or container of the server. They can be published under other numbers. */
    ports: Record<Service, number | null>;
    /** The gateway has a single host name. Its addresses are complete, the account does not come after them. */
    goesByPath: boolean;
    /** Whether this page can copy another storage service to this one. */
    migration: boolean;
}

/** Somebody who has to choose a password of their own before anything else. */
export interface Newcomer {
    mustChangePassword: true;
    user: string;
}

/** Who is signed in, and the store that is open. */
export interface Session extends Visitor, Pick<Store, "addresses"> {
    /** Name of the open store. Empty for somebody who cannot reach any. */
    account: string;
}

export const inStore = (visitor: Visitor, store: Store | undefined): Session => ({ ...visitor, account: store?.name ?? "", addresses: store?.addresses ?? null });

type Answer = ({ signedIn: true } & (Visitor | Newcomer)) | { signedIn: false };

/** A request to the server's own routes. Their errors have a text for people and no code. */
export async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
    const response = await request(serverUrl(path), {
        method,
        headers: body === undefined ? {} : { "Content-Type": "application/json" },
        body: body === undefined ? undefined : JSON.stringify(body),
    });
    const answer = (await response.json().catch(() => ({}))) as T & { error?: string };
    if (!response.ok) throw new RequestError(answer.error ?? "", response.status);
    return answer;
}

export type SignedIn = Visitor | Newcomer;

const toSignedIn = (answer: Answer): SignedIn | null => (answer.signedIn ? answer : null);

export const readSession = async (): Promise<SignedIn | null> => toSignedIn(await call<Answer>("GET", "/api/session"));

/** Takes the account key alone or a whole connection string. */
export const signInWithKey = async (text: string): Promise<SignedIn | null> => toSignedIn(await call<Answer>("POST", "/api/session", parseCredentials(text)));

export const signInAsUser = async (user: string, password: string): Promise<SignedIn | null> =>
    toSignedIn(await call<Answer>("POST", "/api/session", { user, password }));

export const signOut = (): Promise<unknown> => call("DELETE", "/api/session");

export function parseCredentials(text: string): { key: string; account?: string } {
    // A key is base64 and can only have "=" at its end, a connection string has names in front of it.
    const parts = new Map(
        text.split(";").flatMap((part) => {
            const at = part.indexOf("=");
            return at > 0 ? [[part.slice(0, at).trim().toLowerCase(), part.slice(at + 1).trim()] as const] : [];
        }),
    );
    const key = parts.get("accountkey");
    return key === undefined ? { key: text.trim() } : { key, account: parts.get("accountname") };
}

export interface SasRequest {
    store: string;
    container: string;
    blob?: string;
    /** Letters such as "rl". */
    permissions: string;
    hours: number;
}

/** Returns path and query of the link. Which address others use for this server is up to the person. */
export async function createSas(wanted: SasRequest): Promise<string> {
    const { path, query } = await call<{ path: string; query: string }>("POST", "/api/sas", wanted);
    return `${path}?${query}`;
}
