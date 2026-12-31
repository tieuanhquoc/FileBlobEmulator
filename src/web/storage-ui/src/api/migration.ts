import { serverUrl } from "@/lib/base-path";
import { call } from "./session";

export type ItemKind = "container" | "queue" | "table" | "share";

/** Which way a source is described. */
export type SourceKind = "account" | "link" | "s3";

export interface MigrationOptions {
    overwrite: boolean;
    queueMessages: boolean;
    dataLake: boolean;
}

export interface MigrationTarget {
    kind: ItemKind;
    /** Name in the source. */
    name: string;
    /** Name here, for a container also with a folder, like "container/some/folder". */
    to: string;
    bucket?: string;
}

export interface MigrationInput extends MigrationOptions {
    /** Where everything goes. */
    store: string;
    source: string;
    s3?: { endpoint: string; region: string; accessKey: string; secretKey: string };
    /** Left out to find out what there is. Nothing is written then. */
    items?: MigrationTarget[];
}

export interface MigrationItem {
    kind: ItemKind;
    name: string;
    /** Null after a check, which does not know where things go. */
    to: string | null;
    bucket: string | null;
    state: "waiting" | "running" | "done" | "failed";
    /** Blobs, messages, entities or files. */
    units: number;
    bytes: number;
    /** How many the check has found. */
    expected: number | null;
    problems: number;
}

/** The copy that runs, or the last one. The server keeps it, so it is the same in every browser. */
export interface MigrationRun extends MigrationOptions {
    state: "running" | "stopping" | "finished" | "stopped" | "failed";
    isCheck: boolean;
    message: string | null;
    /** Where everything goes. */
    store: string;
    source: { kind: SourceKind; label: string; endpoint: string | null; region: string | null; bucket: string | null };
    started: string;
    units: number;
    bytes: number;
    items: MigrationItem[];
    problemCount: number;
    /** Only the first ones. */
    problems: { item: string; reason: string }[];
    notes: string[];
}

const path = "/api/migration";

const toRun = (answer: MigrationRun | { state: "none" }): MigrationRun | null => (answer.state === "none" ? null : answer);

export const readMigration = async (): Promise<MigrationRun | null> => toRun(await call("GET", path));
export const startMigration = async (input: MigrationInput): Promise<MigrationRun | null> => toRun(await call("POST", path, input));

/** Stops a copy that runs, and forgets one that has ended. */
export const endMigration = async (): Promise<MigrationRun | null> => toRun(await call("DELETE", path));

/** The complete list of what was not copied, as a text file. */
export const problemListUrl = (): string => serverUrl(`${path}/problems`);
