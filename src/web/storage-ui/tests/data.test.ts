import { afterEach, describe, expect, test, vi } from "vitest";
import { type EdmType, isValid, parseKeepingNumbers, toEntity, toJson } from "@/api/entity";
import { request, RequestError, toProblem } from "@/api/problem";
import { parseCredentials } from "@/api/session";
import { decodeMessage } from "@/lib/decode-message";
import type { Entry } from "@/api/entries";
import { deletionSteps, mergeFolders } from "@/lib/folders";
import { formatAge, formatSize } from "@/lib/format";
import { canBeText, crumbsOf, isPathPart, isMetadata, lastPart, nameRules, parsePairs, pathRules } from "@/lib/names";
import { runAll } from "@/lib/run-all";
import { serverUrl, withBase } from "@/lib/base-path";
import { sessionClient, sessionKey } from "@/lib/session-client";
import { endpointAt, isAddress, linkAt } from "@/lib/service-address";

describe("below the prefix of a gateway", () => {
    afterEach(() => vi.unstubAllGlobals());

    test.each(["", "/_ui"])("links find the pages and the server with the prefix '%s'", (prefix) => {
        vi.stubGlobal("location", { origin: "https://storage.example.com", pathname: `${prefix}/shares` });
        expect(withBase("/queues")).toBe(`${prefix}/queues`);
        const url = serverUrl("/api/file");
        expect(url).toBe(`https://storage.example.com${prefix}/api/file`);
        // Every link of the page goes through this.
        expect(withBase(url)).toBe(url);
    });
});

describe("entities", () => {
    const json = String.raw`{"odata.etag":"W/\"1\"","PartitionKey":"p","RowKey":"1","Timestamp":"2026-12-25T00:00:00Z","Whole":3,"Low":-5,"Point":3.0,"Small":1.5e-7,"Text":"3.0 and \"4\" \\","Yes":true,"Gone":null,"Big@odata.type":"Edm.Int64","Big":"9007199254740993","Odd@odata.type":"Edm.Double","Odd":"NaN"}`;
    const entity = toEntity(parseKeepingNumbers(json) as Record<string, unknown>);

    test("keep the type and every digit of a value", () => {
        expect(entity.properties).toEqual({
            Whole: { type: "Int32", text: "3" },
            Low: { type: "Int32", text: "-5" },
            Point: { type: "Double", text: "3.0" },
            Small: { type: "Double", text: "1.5e-7" },
            Text: { type: "String", text: String.raw`3.0 and "4" \ `.trim() },
            Yes: { type: "Boolean", text: "true" },
            Big: { type: "Int64", text: "9007199254740993" },
            Odd: { type: "Double", text: "NaN" },
        });
        expect(entity.etag).toBe('W/"1"');
    });

    test("are written back with the same types", () => {
        const again = toEntity(parseKeepingNumbers(toJson(entity)) as Record<string, unknown>);
        expect(again.properties).toEqual(entity.properties);
    });

    test.each<[EdmType, string[], string[]]>([
        ["Int32", ["0", "-2147483648", "2147483647"], ["", "2147483648", "1.0", "1e3", " 1"]],
        ["Int64", ["9223372036854775807", "-9223372036854775808"], ["9223372036854775808", "", "x"]],
        ["Double", ["1", "1.5", "-.5", "1e-7", "NaN", "-Infinity"], ["", "1,5", "0x10", "infinity"]],
        ["Boolean", ["true", "false"], ["", "True", "1"]],
        ["DateTime", ["2026-12-25T01:02:03.1234567Z", "2026-12-25"], ["", "2026-13-01", "25/12/2026", "now"]],
        ["Guid", ["c9da6455-213d-42c9-9a79-3e9149a57833"], ["", "c9da6455213d42c99a793e9149a57833"]],
        ["Binary", ["", "AAEC", "AA=="], ["A", "AAE", "****"]],
        ["String", ["", "anything"], []],
    ])("%s accepts only its own values", (type, good, bad) => {
        for (const text of good) expect(isValid({ type, text }), text).toBe(true);
        for (const text of bad) expect(isValid({ type, text }), text).toBe(false);
    });
});

describe("names", () => {
    test("of folders and files", () => {
        expect(lastPart("a/b/c.txt")).toBe("c.txt");
        expect(lastPart("a/b/")).toBe("b");
        expect(lastPart("top")).toBe("top");
        expect(crumbsOf("a//b/")).toEqual([
            { name: "a", path: "a/" },
            { name: "", path: "a//" },
            { name: "b", path: "a//b/" },
        ]);
        expect(crumbsOf("")).toEqual([]);
    });

    test("follow the rules of each service", () => {
        for (const name of ["abc", "a-b-1", "$web"]) expect(nameRules.containers.allows(name), name).toBe(true);
        for (const name of ["ab", "A-b", "a--b", "-ab", "ab-", "a".repeat(64)]) expect(nameRules.containers.allows(name), name).toBe(false);
        expect(nameRules.queues.allows("$web")).toBe(false);
        expect(nameRules.shares.allows("my-files")).toBe(true);
        for (const name of ["$root", "ab", "My-files", "a--b"]) expect(nameRules.shares.allows(name), name).toBe(false);
        expect(nameRules.tables.allows("Orders2026")).toBe(true);
        for (const name of ["2026Orders", "a-b", "ab"]) expect(nameRules.tables.allows(name), name).toBe(false);
    });

    test("with values, one per line", () => {
        expect(parsePairs("a=1\n\n b = x=y \n", isMetadata)).toEqual({ pairs: { a: "1", b: "x=y" } });
        expect(parsePairs("a=1\nwrong", isMetadata).wrong).toBe("wrong");
        expect(parsePairs("a=1\na=2", isMetadata).wrong).toBe("a=2");
        expect(parsePairs("a=Hóa đơn", isMetadata).wrong).toBe("a=Hóa đơn");
    });
});

describe("folders", () => {
    const folder = (name: string, isStored: boolean): Entry => ({ kind: "folder", name, isStored });
    const blob = (name: string) => ({ kind: "blob", name }) as Entry;

    test("are shown once, also when their two halves are apart", () => {
        const entries = [folder("docs/", true), blob("docs-old"), blob("docs"), folder("docs/", false), folder("implied/", false)];
        expect(mergeFolders(entries)).toEqual([folder("docs/", true), blob("docs-old"), blob("docs"), folder("implied/", false)]);
    });

    test("are deleted after what is in them, and a blob with the same name stays", () => {
        const below = [
            { name: "docs/a", isFolder: true },
            { name: "docs/a/b", isFolder: true },
            { name: "docs/a/b/c.txt", isFolder: false },
        ];
        expect(deletionSteps([folder("docs/", true), folder("implied/", false), blob("x.txt")], below)).toEqual({
            files: ["x.txt", "docs/a/b/c.txt"],
            folders: ["docs/a/b", "docs/a", "docs"],
        });
    });

    test("cannot have names that change their address", () => {
        expect(["a", "Hóa đơn #1?%", "a.b", "...", "\\"].filter((name) => !isPathPart(name))).toEqual([]);
        expect(["", ".", "..", "a/b", "/", "a\nb"].filter(isPathPart)).toEqual([]);
    });

    test("follow the rules of a file share there", () => {
        const { allows } = pathRules.shares;
        expect(["a", "Hóa đơn #1%", "a.b", "...", "a".repeat(255)].filter((name) => !allows(name))).toEqual([]);
        expect(["", ".", "..", "a/b", "a\\b", "a:b", "a*", "a?", '"a"', "<a>", "a|b", "a".repeat(256)].filter(allows)).toEqual([]);
    });
});

test("a key and a connection string are both understood", () => {
    expect(parseCredentials(" ab+/cd== ")).toEqual({ key: "ab+/cd==" });
    expect(parseCredentials("DefaultEndpointsProtocol=http;AccountName=me;AccountKey=ab+/cd==;BlobEndpoint=http://x/me;")).toEqual({ key: "ab+/cd==", account: "me" });
});

test("the account is in the address once, in the path or in the host name", () => {
    const me = { account: "me", goesByPath: false };
    expect(endpointAt("http://localhost:10000/", me)).toBe("http://localhost:10000/me");
    expect(endpointAt("https://me.blob.example.com", me)).toBe("https://me.blob.example.com");
    expect(endpointAt("https://me.blob.example.com:8443/", { ...me, account: "Me" })).toBe("https://me.blob.example.com:8443");
    expect(endpointAt("https://media.example.com", me)).toBe("https://media.example.com/me");
    // While it is being typed.
    expect(endpointAt("http", me)).toBe("http/me");
    expect(linkAt("http://localhost:10000", me, "/me/c/a%20b?sig=1")).toBe("http://localhost:10000/me/c/a%20b?sig=1");
    expect(linkAt("https://me.blob.example.com", me, "/me/c/a%20b?sig=1")).toBe("https://me.blob.example.com/c/a%20b?sig=1");
    expect(isAddress("http://localhost:10000/me", me)).toBe(false);
});

test("the account is not in the address of a gateway with a single host name", () => {
    const me = { account: "me", goesByPath: true };
    expect(endpointAt("https://storage.example.com/", me)).toBe("https://storage.example.com");
    expect(endpointAt("https://storage.example.com/_queue", me)).toBe("https://storage.example.com/_queue");
    expect(linkAt("https://storage.example.com", me, "/me/c/a%20b?sig=1")).toBe("https://storage.example.com/c/a%20b?sig=1");
    expect(isAddress("https://storage.example.com/_queue", me)).toBe(true);
    expect(isAddress("https://storage.example.com/_queue?a=1", me)).toBe(false);
});

test("only Base64 of readable text is decoded", () => {
    expect(decodeMessage("eGluIGNow6Bv")).toBe("xin chào");
    for (const text of ["", "hello", "plain text", '{"a":1}', "AAEC", "/////w=="]) expect(decodeMessage(text), text).toBeUndefined();
});

test("sizes and ages are short", () => {
    expect([0, 1023, 1024, 20 * 1024 * 1024].map(formatSize)).toEqual(["0 B", "1023 B", "1.0 KB", "20.0 MB"]);
    const now = Date.UTC(2026, 11, 25);
    expect(formatAge(new Date(now - 5000), now)).toBe("just now");
    expect(formatAge(new Date(now - 3 * 3_600_000), now)).toBe("3 h ago");
});

test("problems are told in plain words", () => {
    expect(toProblem({ statusCode: 412, code: "ConditionNotMet", message: "x" }).title).toBe("It was changed meanwhile");
    expect(toProblem({ statusCode: 503 }).title).toBe("Storage is not available");
    // The routes of the server itself explain what is wrong, the storage services only have a code.
    expect(toProblem(new RequestError("The bucket x did not accept a request.", 503)).text).toBe("The bucket x did not accept a request.");
    expect(toProblem(new RequestError("Server busy.", 503, "ServerBusy")).text).toContain("Nothing was changed");
    expect(toProblem({ statusCode: 400, message: "Bad filter.\nRequestId:1\nTime:2" }).text).toBe("Bad filter.");
    expect(toProblem(new Error("own words")).text).toBe("own words");
});

test("only a request without an answer is told as one", async () => {
    // Nothing listens on port 1.
    const error: unknown = await request("http://127.0.0.1:1/", {}).catch((reason: unknown) => reason);
    expect(toProblem(error).title).toBe("The server did not answer");
    // The same type of error as the one of fetch, but made by a bug in the page.
    expect(toProblem(new TypeError("x is not a function")).title).not.toBe("The server did not answer");
});

test("requests say for whom they are", async () => {
    const send = vi.spyOn(globalThis, "fetch").mockImplementation(async () => new Response(""));
    for (const [signedIn, header] of [
        [null, {}],
        [{ user: "ann" }, { "X-Page-User": "ann" }],
        [{ user: null }, { "X-Page-User": "account-key" }],
    ] as const) {
        sessionClient.setQueryData(sessionKey, signedIn);
        await request("http://x/", { headers: { Accept: "text/plain" } });
        expect(send.mock.lastCall![1]!.headers).toEqual({ Accept: "text/plain", ...header });
    }
    send.mockRestore();
    sessionClient.clear();
});

test("tags that would change as text are noticed", () => {
    expect(canBeText({ team: "billing", empty: "", formula: "a=b" })).toBe(true);
    expect(canBeText({ "a=b": "c" })).toBe(false);
    expect(canBeText({ team: "billing " })).toBe(false);
    expect(canBeText({ " team": "billing" })).toBe(false);
});

test("one failure does not stop the others", async () => {
    let running = 0;
    let most = 0;
    const result = await runAll(["a", "b", "c", "d", "e"], String, async (name) => {
        most = Math.max(most, ++running);
        await new Promise((resolve) => setTimeout(resolve, 1));
        running--;
        if (name === "b") throw new Error("no");
    }, 2);
    expect(result.done).toBe(4);
    expect(result.failed.map(({ name }) => name)).toEqual(["b"]);
    expect(most).toBe(2);
});
