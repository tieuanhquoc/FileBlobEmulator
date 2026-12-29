import { serverUrl } from "@/lib/base-path";
import { request, RequestError } from "./problem";

export interface Session {
    account: string;
    /** Where the server keeps content, for example Disk. */
    content: string;
    /** The database of the server, for example SQLite. */
    metadata: string;
    /** Ports inside the machine or container of the server. They can be published under other numbers. */
    ports: { blob: number | null; queue: number | null; table: number | null; file: number | null };
    /** Where clients find the services, when this page came through the gateway. */
    addresses: { blob: string; queue: string; table: string; file: string } | null;
    /** The gateway has a single host name. Its addresses are complete, the account does not come after them. */
    goesByPath: boolean;
    /** Whether this page can copy another storage service to this one. */
    migration: boolean;
}

type Answer = ({ signedIn: true } & Session) | { signedIn: false };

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

const toSession = (answer: Answer): Session | null => (answer.signedIn ? answer : null);

export const readSession = async (): Promise<Session | null> => toSession(await call<Answer>("GET", "/api/session"));

/** Takes the account key alone or a whole connection string. */
export async function signIn(text: string): Promise<Session | null> {
    return toSession(await call<Answer>("POST", "/api/session", parseCredentials(text)));
}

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
