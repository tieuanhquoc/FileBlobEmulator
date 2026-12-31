import { beforeEach, describe as group, expect, test, vi } from "vitest";
import type { Permission, Session } from "@/api/session";
import { connectionStringsOf } from "@/lib/connection-strings";
import { accountNameRule } from "@/lib/names";
import { storeAddress, storeNameIn } from "@/lib/open-store";
import { canCreateIn, covers, describe, includes, reaches, roleFor } from "@/lib/rights";
import { defaultAddress, endpointAt, serviceAddress, setServiceAddress } from "@/lib/service-address";

const can = (store: string, service: Permission["service"], name: string, role: Permission["role"]): Permission => ({ store, service, name, role });

group("roles", () => {
    const rights = {
        account: "main1",
        permissions: [
            can("main1", "blob", "project-a-*", "Manager"),
            can("main1", "blob", "project-a-files", "Reader"),
            can("main1", "queue", "jobs", "Manager"),
            can("other", null, "*", "Writer"),
        ],
    };

    test("the greatest role counts", () => {
        expect(roleFor(rights, "blob", "project-a-files")).toBe("Manager");
        expect(roleFor(rights, "queue", "jobs")).toBe("Manager");
    });

    test("nothing is open that is not listed", () => {
        expect(roleFor(rights, "blob", "project-b-files")).toBeUndefined();
        expect(roleFor(rights, "file", "project-a-files")).toBeUndefined();
        expect(reaches(rights, "table")).toBe(false);
        // What counts in one store says nothing about another.
        expect(roleFor({ ...rights, account: "other" }, "blob", "project-a-files")).toBe("Writer");
        expect(roleFor({ ...rights, account: "third" }, "blob", "project-a-files")).toBeUndefined();
    });

    test("only managers of more than one name can create", () => {
        expect(canCreateIn(rights, "blob")).toBe(true);
        expect(canCreateIn(rights, "queue")).toBe(false);
        expect(canCreateIn({ ...rights, account: "other" }, "blob")).toBe(false);
    });

    test("admins may do everything", () => {
        const admin = { account: "main1", permissions: null };
        expect(roleFor(admin, "table", "x")).toBe("Manager");
        expect(canCreateIn(admin, "file") && reaches(admin, "file")).toBe(true);
    });

    test("a role includes those below it", () => {
        expect(includes("Manager", "Writer")).toBe(true);
        expect(includes("Writer", "Writer")).toBe(true);
        expect(includes("Reader", "Writer")).toBe(false);
        expect(includes(undefined, "Reader")).toBe(false);
    });

    test("names ignore the case, as tables do", () => {
        expect(covers("Orders", "orders") && covers("ord*", "Orders") && covers("*", "x")).toBe(true);
        expect(covers("order", "orders") || covers("*orders", "orders")).toBe(false);
    });

    test("are described in words", () => {
        const texts = [can("s", null, "*", "Reader"), can("s", "blob", "*", "Reader"), can("s", "blob", "a-*", "Reader"), can("s", "file", "x", "Reader"), can("s", null, "x", "Reader")].map(describe);
        expect(texts).toEqual(["The whole store", "All containers", "Containers that start with a-", "File shares / x", "Everything / x"]);
    });
});

test("names of accounts start with a letter", () => {
    expect(["abc", "a1b2", "a".repeat(24)].every(accountNameRule.allows)).toBe(true);
    expect(["ab", "1abc", "Abc", "a-bc", "a".repeat(25), ""].some(accountNameRule.allows)).toBe(false);
});

test("the open store stands in the address", () => {
    expect(storeNameIn("/containers/a")).toBeUndefined();
    expect(storeNameIn(`${storeAddress({ name: "other", isMain: false })}/containers`)).toBe("other");
    expect(storeAddress({ name: "main1", isMain: true })).toBe("");
});

group("addresses", () => {
    const stores = [
        { name: "main1", isMain: true, addresses: null },
        { name: "other", isMain: false, addresses: null },
    ];
    const ports = { blob: 10000, queue: 10001, table: 10002, file: 10004 };
    const session = (account: string, more: Partial<Session> = {}) => ({ account, stores, ports, addresses: null, goesByPath: false, ...more }) as Session;

    beforeEach(() => {
        const saved = new Map<string, string>();
        vi.stubGlobal("localStorage", {
            getItem: (key: string) => saved.get(key) ?? null,
            setItem: (key: string, value: string) => void saved.set(key, value),
            removeItem: (key: string) => void saved.delete(key),
        });
        vi.stubGlobal("location", { protocol: "http:", hostname: "localhost" });
    });

    test("one that is typed counts for every store, with its own name behind it", () => {
        setServiceAddress(session("main1"), "blob", "http://nas:9000");
        expect(endpointAt(serviceAddress(session("other"), "blob"), session("other"))).toBe("http://nas:9000/other");
    });

    test("one with the name of a store in it counts only there", () => {
        setServiceAddress(session("main1"), "blob", "http://main1.blob.example.com");
        expect(serviceAddress(session("main1"), "blob")).toBe("http://main1.blob.example.com");
        expect(serviceAddress(session("other"), "blob")).toBe(defaultAddress(session("other"), "blob"));
    });

    test("what was typed last counts", () => {
        setServiceAddress(session("main1"), "blob", "http://main1.blob.example.com");
        setServiceAddress(session("main1"), "blob", "http://nas:9000");
        expect(serviceAddress(session("main1"), "blob")).toBe("http://nas:9000");
        setServiceAddress(session("main1"), "blob", "");
        expect(serviceAddress(session("main1"), "blob")).toBe("http://localhost:10000");
    });

    test("a connection string has the name of the key and the address of the store", () => {
        const { main, byService } = connectionStringsOf(session("other"), "appkey", "secret");
        expect(main).toBe(
            "DefaultEndpointsProtocol=http;AccountName=appkey;AccountKey=secret;BlobEndpoint=http://localhost:10000/other;" +
                "QueueEndpoint=http://localhost:10001/other;TableEndpoint=http://localhost:10002/other;FileEndpoint=http://localhost:10004/other;",
        );
        expect(byService).toEqual([]);
    });

    test("by the path, the name says which service is meant", () => {
        const host = "https://storage.example.com";
        const addresses = { blob: host, queue: `${host}/_queue`, table: `${host}/_table`, file: host };
        const { main, byService } = connectionStringsOf(session("other", { goesByPath: true, addresses }), "appkey", "secret");
        expect(main).not.toContain("FileEndpoint");
        expect(byService.find(({ id }) => id === "file")?.text).toContain(`AccountName=appkey-file;AccountKey=secret;FileEndpoint=${host};`);
    });
});
