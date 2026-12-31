import { beforeEach, expect, test } from "vitest";
import { FileExistsError, type UploadOptions } from "@/api/entries";
import { type Upload, UploadQueue } from "@/lib/upload-queue";

interface Sending {
    upload: Upload;
    options: UploadOptions;
    finish: () => void;
    fail: (error: Error) => void;
}

let sending: Sending[];
let sent: string[];
let finished: string[][];
let queue: UploadQueue;

const store = { account: "main1", name: "c", key: () => ["c"], upload: () => Promise.reject(new Error("The queue only passes this on.")) };
const settle = () => new Promise((resolve) => setTimeout(resolve));
const states = () => queue.getSnapshot().map(({ name, state }) => `${name} ${state}`);
const files = (...names: string[]) => names.map((name) => ({ name, file: new File(["x"], name) }));

beforeEach(() => {
    sending = [];
    sent = [];
    finished = [];
    queue = new UploadQueue(
        (upload, options) =>
            new Promise((finish, fail) => {
                sending.push({ upload, options, finish, fail });
                options.abortSignal.addEventListener("abort", () => fail(new DOMException("stopped", "AbortError")));
            }),
        ({ name }) => sent.push(name),
        (uploads) => finished.push(uploads.map(({ name }) => name)),
    );
});

test("sends two files at a time and then the next", async () => {
    queue.add(store, files("a", "b", "c"));
    expect(states()).toEqual(["a sending", "b sending", "c waiting"]);
    sending[0]!.finish();
    await settle();
    expect(states()).toEqual(["b sending", "c sending"]);
    expect(sent).toEqual(["a"]);
});

test("waits for an answer before it replaces a file", async () => {
    queue.add(store, files("a"));
    expect(sending[0]!.options.replace).toBe(false);
    sending[0]!.fail(new FileExistsError("a"));
    await settle();
    expect(states()).toEqual(["a exists"]);
    queue.retry(queue.getSnapshot()[0]!.id, true);
    expect(sending[1]!.options.replace).toBe(true);
});

test("a second try after an error still replaces only when that was allowed", async () => {
    queue.add(store, files("a"));
    sending[0]!.fail(new Error("broken"));
    await settle();
    expect(states()).toEqual(["a failed"]);
    queue.retry(queue.getSnapshot()[0]!.id);
    expect(sending[1]!.options.replace).toBe(false);
});

test("cancelling stops the request and lets the next file start", async () => {
    queue.add(store, files("a", "b", "c"));
    queue.cancel(queue.getSnapshot()[0]!.id);
    await settle();
    expect(sending[0]!.options.abortSignal.aborted).toBe(true);
    expect(states()).toEqual(["b sending", "c sending"]);
    expect(sent).toEqual([]);
});

test("tells once that all files have arrived, without those that failed", async () => {
    queue.add(store, files("a", "b", "c"));
    sending[0]!.finish();
    await settle();
    sending[1]!.fail(new Error("broken"));
    await settle();
    expect(finished).toEqual([]);
    sending[2]!.finish();
    await settle();
    expect(finished).toEqual([["a", "c"]]);
});

test("stops everything and starts nothing new", async () => {
    queue.add(store, files("a", "b", "c"));
    queue.cancelAll();
    await settle();
    expect(sending).toHaveLength(2);
    expect(sending.every(({ options }) => options.abortSignal.aborted)).toBe(true);
    expect([states(), sent, finished]).toEqual([[], [], []]);
});
