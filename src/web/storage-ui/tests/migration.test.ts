import { describe, expect, test } from "vitest";
import type { ItemKind, MigrationItem, MigrationRun } from "@/api/migration";
import { type Choice, draftFor, draftOf, emptyDraft, hasKeys, progressOf, review, targetsAgain, toInput, toTargets, withDraft, withParents, withSource } from "@/lib/migration";

const item = (kind: ItemKind, name: string, more: Partial<MigrationItem> = {}): MigrationItem => ({
    kind,
    name,
    to: null,
    bucket: null,
    state: "done",
    units: 1,
    bytes: 1,
    expected: null,
    problems: 0,
    ...more,
});
const to = (name: string, folder = "", isChosen = true): Choice => ({ to: name, folder, isChosen });

describe("what goes where", () => {
    const stored = { container: new Set(["here"]), queue: new Set(["here"]), table: new Set(["orders"]), share: new Set(["files"]) };
    const notes = (items: MigrationItem[], choices: Record<string, Choice> = {}) => review(items, choices, stored).map(({ note, isWrong }) => `${isWrong ? "! " : ""}${note.split(".")[0]}`);

    test("everything keeps its name without a decision", () => {
        const rows = review([item("container", "here"), item("container", "new"), item("table", "Orders"), item("share", "files")], {}, stored);
        // Tables ignore the case.
        expect(rows.map(({ note }) => note)).toEqual(["Exists, new data is added", "New", "Exists, new data is added", "Exists, new data is added"]);
        expect(toTargets(rows, {}).map((target) => target.to)).toEqual(["here", "new", "Orders", "files"]);
    });

    test("two things cannot have one place", () => {
        const both = [item("container", "aaa"), item("container", "bbb")];
        expect(notes(both, { "container/bbb": to("aaa") })).toEqual(["! Used twice", "! Used twice"]);
        expect(notes(both, { "container/bbb": to("aaa", "bbb/") })).toEqual(["New", "New"]);
        // What is left out takes no place.
        expect(notes(both, { "container/bbb": to("aaa", "", false) })).toEqual(["New", "Not copied"]);
        expect(notes([item("table", "Abc"), item("table", "Def")], { "table/Def": to("aBC") })).toEqual(["! Used twice", "! Used twice"]);
        // A queue and a container are different things.
        expect(notes([item("container", "aaa"), item("queue", "aaa")])).toEqual(["New", "New"]);
    });

    test("names follow the rules of their kind", () => {
        const wrong = [item("container", "my.bucket"), item("queue", "No"), item("table", "a-b"), item("share", "a--b")];
        expect(notes(wrong)).toEqual(Array(4).fill("! This name cannot be used"));
    });

    test("only new containers get a bucket", () => {
        const rows = review([item("container", "aaa"), item("container", "bbb"), item("queue", "aaa")], { "container/bbb": to("here", "x/y/") }, stored);
        expect(toTargets(rows, { aaa: "one", here: "two" })).toEqual([
            { kind: "container", name: "aaa", to: "aaa", bucket: "one" },
            { kind: "container", name: "bbb", to: "here/x/y", bucket: undefined },
            { kind: "queue", name: "aaa", to: "aaa", bucket: undefined },
        ]);
    });
});

describe("a run", () => {
    const run = (items: MigrationItem[], units: number) => ({ items, units }) as MigrationRun;

    test("has a percentage only when everything was counted", () => {
        expect(progressOf(run([item("container", "a", { expected: 3 }), item("table", "b", { expected: 1 })], 2))).toBe(0.5);
        expect(progressOf(run([item("container", "a", { expected: 3 }), item("table", "b")], 2))).toBeUndefined();
        expect(progressOf(run([item("queue", "a", { expected: 0 })], 0))).toBeUndefined();
        // Something was added at the source after the check.
        expect(progressOf(run([item("container", "a", { expected: 3 })], 5))).toBe(1);
    });

    test("can be repeated with the same places", () => {
        expect(targetsAgain(run([item("container", "a", { to: "b/c", bucket: "d" }), item("container", "found")], 0))).toEqual([{ kind: "container", name: "a", to: "b/c", bucket: "d" }]);
    });

    test("tells the form everything but the keys", () => {
        const source = { kind: "s3" as const, label: "x", endpoint: "http://s3", region: null, bucket: "b" };
        const draft = draftOf({ source, overwrite: true, queueMessages: false, dataLake: false } as MigrationRun);
        expect(draft.source).toMatchObject({ kind: "s3", endpoint: "http://s3", region: "", bucket: "b" });
        expect(hasKeys(draft.source)).toBe(false);
        expect(toInput("main1", { ...draft, source: { ...draft.source, accessKey: "k", secretKey: "s" } })).toEqual({
            store: "main1",
            source: "s3://b",
            s3: { endpoint: "http://s3", region: "", accessKey: "k", secretKey: "s" },
            overwrite: true,
            queueMessages: false,
            dataLake: false,
            items: undefined,
        });
    });
});

test("only the fields of the chosen kind are sent", () => {
    const source = { ...emptyDraft.source, kind: "link" as const, connection: "secret", link: " https://x/y?sig=1 ", secretKey: "other" };
    expect(JSON.stringify(toInput("main1", { ...emptyDraft, source }))).not.toMatch(/secret|other/);
    expect(toInput("main1", { ...emptyDraft, source }).source).toBe("https://x/y?sig=1");
});

test("a place comes with every folder above it", () => {
    expect(withParents({ container: "a", path: "b/c/" })).toEqual([
        { container: "a", path: "" },
        { container: "a", path: "b/" },
        { container: "a", path: "b/c/" },
    ]);
});

test("decisions are kept for every store, and dropped with the source", () => {
    const choice = { isChosen: true, to: "x", folder: "" };
    const first = withDraft("main1", undefined, { ...emptyDraft, choices: { "container/a": choice } });
    const both = withDraft("other", first, { ...draftFor("other", first), options: { ...emptyDraft.options, overwrite: true } });
    expect(draftFor("other", both).choices).toEqual({});
    expect(draftFor("main1", both)).toMatchObject({ choices: { "container/a": choice }, options: { overwrite: true } });
    const changed = withSource(draftFor("other", both), { ...emptyDraft.source, kind: "s3" });
    expect(draftFor("main1", changed)).toEqual({ ...emptyDraft, source: { ...emptyDraft.source, kind: "s3" }, options: { ...emptyDraft.options, overwrite: true } });
});
