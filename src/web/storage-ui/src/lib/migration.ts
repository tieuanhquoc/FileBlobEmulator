import type { Place } from "@/api/entries";
import type { ItemKind, MigrationInput, MigrationItem, MigrationOptions, MigrationRun, MigrationTarget, SourceKind } from "@/api/migration";
import { countOf, formatSize } from "./format";
import { crumbsOf, nameRules, type ResourceKind } from "./names";

export interface SourceFields {
    kind: SourceKind;
    connection: string;
    link: string;
    endpoint: string;
    region: string;
    accessKey: string;
    secretKey: string;
    bucket: string;
}

/** What the person decided for one thing of the source. */
export interface Choice {
    isChosen: boolean;
    to: string;
    /** Only for containers. Ends with a slash, or is empty for the container itself. */
    folder: string;
}

interface SourceChoice {
    source: SourceFields;
    options: MigrationOptions;
}

/** Where things go. That is about the containers of one store, and wrong for another one. */
interface Decisions {
    choices: Record<string, Choice>;
    /** Buckets for containers that do not exist yet. */
    buckets: Record<string, string>;
    /** Containers and folders that somebody added while choosing. They are created when something is copied there. */
    added: Place[];
}

/** A migration to one store, as it is on the screen. */
export interface MigrationDraft extends SourceChoice, Decisions {}

/** Everything typed and chosen. It has keys, so it lives only in the memory of the page. */
export interface TypedMigration extends SourceChoice {
    decisions: Record<string, Decisions>;
}

const undecided: Decisions = { choices: {}, buckets: {}, added: [] };

export const emptyDraft: MigrationDraft = {
    source: { kind: "account", connection: "", link: "", endpoint: "", region: "", accessKey: "", secretKey: "", bucket: "" },
    options: { overwrite: false, queueMessages: false, dataLake: false },
    ...undecided,
};

export const draftFor = (store: string, { source, options, decisions }: TypedMigration): MigrationDraft => ({ source, options, ...(decisions[store] ?? undecided) });

export function withDraft(store: string, typed: TypedMigration | undefined, { source, options, ...decided }: MigrationDraft): TypedMigration {
    return { source, options, decisions: { ...typed?.decisions, [store]: decided } };
}

/** Decisions about another source say nothing about this one, in no store. */
export const withSource = (typed: MigrationDraft, source: SourceFields): TypedMigration => ({ source, options: typed.options, decisions: {} });

/** After the page was loaded again. The server does not tell the keys. */
export function draftOf({ source, overwrite, queueMessages, dataLake }: MigrationRun): MigrationDraft {
    const { kind, endpoint, region, bucket } = source;
    return {
        ...emptyDraft,
        source: { ...emptyDraft.source, kind, endpoint: endpoint ?? "", region: region ?? "", bucket: bucket ?? "" },
        options: { overwrite, queueMessages, dataLake },
    };
}

export const hasKeys = ({ kind, connection, link, accessKey, secretKey }: SourceFields): boolean =>
    [kind === "account" ? connection : kind === "link" ? link : accessKey && secretKey].every((text) => text.trim() !== "");

/** In a container this is the container itself, which nobody expects. */
export const isLocalAddress = (text: string): boolean => /\blocalhost\b|\b127\.0\.0\.1\b|\[::1\]|UseDevelopmentStorage/i.test(text);

export function toInput(store: string, { source, options }: MigrationDraft, items?: MigrationTarget[]): MigrationInput {
    const { kind, connection, link, bucket, endpoint, region, accessKey, secretKey } = source;
    if (kind !== "s3") return { ...options, store, source: (kind === "account" ? connection : link).trim(), items };
    return {
        store,
        overwrite: options.overwrite,
        queueMessages: false,
        dataLake: false,
        source: `s3://${bucket.trim()}`,
        s3: { endpoint: endpoint.trim(), region: region.trim(), accessKey: accessKey.trim(), secretKey: secretKey.trim() },
        items,
    };
}

export const itemKey = ({ kind, name }: { kind: ItemKind; name: string }): string => `${kind}/${name}`;

export const kindLabels: Record<ItemKind, string> = { container: "Container", queue: "Queue", table: "Table", share: "File share" };

export const resourceKindOf: Record<ItemKind, ResourceKind> = { container: "containers", queue: "queues", table: "tables", share: "shares" };

// Tables are the only ones that ignore upper and lower case.
export const sameName = (kind: ItemKind, name: string): string => (kind === "table" ? name.toLowerCase() : name);

export interface Reviewed {
    item: MigrationItem;
    choice: Choice;
    note: string;
    isWrong: boolean;
}

/**
 * Says for each thing of the source what will happen to it.
 * @param stored What exists on this server, prepared with `sameName`. Left out while it is unknown.
 */
export function review(items: MigrationItem[], choices: Record<string, Choice>, stored: Partial<Record<ItemKind, ReadonlySet<string>>>): Reviewed[] {
    const rows = items.map((item) => ({ item, choice: choices[itemKey(item)] ?? { isChosen: true, to: item.name, folder: "" } }));
    const placeOf = ({ item, choice }: (typeof rows)[number]) => JSON.stringify([item.kind, sameName(item.kind, choice.to), choice.folder]);
    const uses = new Map<string, number>();
    for (const row of rows) if (row.choice.isChosen) uses.set(placeOf(row), (uses.get(placeOf(row)) ?? 0) + 1);

    return rows.map((row) => {
        const { item, choice } = row;
        const { hint, allows } = nameRules[resourceKindOf[item.kind]];
        const say = (note: string, isWrong = false): Reviewed => ({ ...row, note, isWrong });
        if (!choice.isChosen) return say("Not copied");
        if (!allows(choice.to)) return say(`This name cannot be used. ${hint}`, true);
        if (uses.get(placeOf(row))! > 1) return say(item.kind === "container" ? "Used twice. Choose another folder." : "Used twice. Choose another name.", true);
        const names = stored[item.kind];
        if (!names) return say("");
        return say(names.has(sameName(item.kind, choice.to)) ? "Exists, new data is added" : "New");
    });
}

export const pathOf = ({ to, folder }: Choice): string => (folder ? `${to}/${folder.slice(0, -1)}` : to);

export const toTargets = (rows: Reviewed[], buckets: Record<string, string>): MigrationTarget[] =>
    rows
        .filter(({ choice }) => choice.isChosen)
        .map(({ item: { kind, name }, choice, note }) => ({
            kind,
            name,
            to: pathOf(choice),
            // A container that exists keeps the bucket it has.
            bucket: (kind === "container" && note === "New" && buckets[choice.to]) || undefined,
        }));

/** The same copy once more. */
export const targetsAgain = ({ items }: MigrationRun): MigrationTarget[] =>
    items.flatMap(({ kind, name, to, bucket }) => (to === null ? [] : [{ kind, name, to, bucket: bucket ?? undefined }]));

/** A place with every folder above it. */
export const withParents = ({ container, path }: Place): Place[] => [{ container, path: "" }, ...crumbsOf(path).map((crumb) => ({ container, path: crumb.path }))];

const units: Record<ItemKind, [one: string, many: string]> = {
    container: ["blob", "blobs"],
    queue: ["message", "messages"],
    table: ["entity", "entities"],
    share: ["file", "files"],
};

export function amountOf({ kind, units: count, bytes }: MigrationItem): string {
    if (kind === "queue" && count === 0) return "settings";
    const amount = countOf(count, ...units[kind]);
    return bytes > 0 ? `${amount}, ${formatSize(bytes)}` : amount;
}

/** How much is done, from 0 to 1. Undefined when nobody knows how much there is. Sizes do not help, because data that is here already has none. */
export function progressOf({ items, units: done }: MigrationRun): number | undefined {
    const total = items.reduce((sum, { expected }) => sum + (expected ?? Number.NaN), 0);
    return total > 0 ? Math.min(done / total, 1) : undefined;
}
