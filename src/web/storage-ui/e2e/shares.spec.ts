import { randomBytes } from "node:crypto";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";
import type { Page } from "@playwright/test";
import { takePorts } from "./ports";
import { inSelection, row } from "./rows";
import { expect, signIn, StorageServer, test } from "./server";

const choose = (page: Page, name: string) => row(page, name).locator("label").click();
const chooseFiles = (page: Page, ...files: { name: string; buffer: Buffer; mimeType?: string }[]) =>
    page.locator("input[type=file]").first().setInputFiles(files.map((file) => ({ mimeType: "application/octet-stream", ...file })));

/** What is directly in a folder, as the server tells it. */
async function namesIn(server: StorageServer, share: string, folder = ""): Promise<string[]> {
    const xml = await (await server.send("GET", `file/${server.account}/${share}${folder && `/${encodeURIComponent(folder)}`}?restype=directory&comp=list`)).text();
    return [...xml.matchAll(/<Name>([^<]*)<\/Name>/g)].map((match) => match[1]!.replaceAll("&lt;", "<").replaceAll("&gt;", ">").replaceAll("&amp;", "&"));
}

test("creates, opens and deletes a share", async ({ storage: page, server }) => {
    const name = `made-${Date.now()}`;
    await page.getByRole("link", { name: /^All .*file shares?$/ }).click();
    await expect(page.getByRole("heading", { name: "File shares", level: 1 })).toBeVisible();
    await page.getByRole("main").getByRole("button", { name: "New file share" }).first().click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("textbox", { name: "Name" }).fill(name);
    await dialog.getByRole("button", { name: "Create file share" }).click();
    await expect(page.getByText("This file share is empty")).toBeVisible();
    await server.putFile(name, "docs/a.txt", "12345");

    await page.goto(`${server.url}/shares`);
    await expect(row(page, name)).toContainText("5.0 TB");
    await row(page, name).click();
    await expect(row(page, "docs")).toBeVisible();
    await page.getByRole("button", { name: "Details" }).click();
    const panel = page.getByRole("complementary", { name: "File share details" });
    await expect(panel).toContainText("5 B");
    await panel.getByRole("button", { name: "Delete" }).click();
    await expect(dialog.getByRole("button", { name: "Delete file share" })).toBeDisabled();
    await dialog.getByRole("textbox").fill(name);
    await dialog.getByRole("button", { name: "Delete file share" }).click();
    await expect(page.getByRole("heading", { name: "File shares", level: 1 })).toBeVisible();
    await expect(row(page, name)).toHaveCount(0);
    await expect(server.send("GET", `file/${server.account}/${name}?restype=share`)).rejects.toThrow("ShareNotFound");
});

test("shows, downloads and deletes a file", async ({ storage: page, server }) => {
    const share = await server.newShare();
    const odd = "Hóa đơn #1%+&.txt";
    await server.putFile(share, `docs/${odd}`, "first line");
    const pixel = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==", "base64");
    await server.putFile(share, "docs/pixel.png", pixel, "image/png");
    await page.goto(`${server.url}/shares/${share}`);
    await row(page, "docs").click();
    await row(page, odd).click();
    const panel = page.getByRole("complementary", { name: "File details" });
    await expect(panel).toContainText("text/plain");
    await expect(panel).toContainText("10 B");
    await panel.getByRole("tab", { name: "Preview" }).click();
    await expect(panel.locator("pre")).toHaveText("first line");
    const [download] = await Promise.all([page.waitForEvent("download"), panel.getByRole("link", { name: "Download" }).click()]);
    expect(await readFile(await download.path(), "utf8")).toBe("first line");

    await row(page, "pixel.png").click();
    await panel.getByRole("tab", { name: "Preview" }).click();
    await expect.poll(() => panel.getByRole("img", { name: "Preview of docs/pixel.png" }).evaluate((image: HTMLImageElement) => image.naturalWidth)).toBe(1);
    await panel.getByRole("button", { name: "Delete file" }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Delete file" }).click();
    await expect(row(page, "pixel.png")).toHaveCount(0);
    expect(await namesIn(server, share, "docs")).toEqual([odd]);
});

test("uploads small and large files, and asks before replacing one", async ({ storage: page, server }) => {
    const share = await server.newShare();
    await server.putFile(share, "small.txt", "old");
    await server.putFile(share, "large.bin", "old");
    const large = randomBytes(9 * 1024 * 1024 + 17);
    await page.goto(`${server.url}/shares/${share}`);
    await expect(row(page, "small.txt")).toBeVisible();
    await chooseFiles(page, { name: "small.txt", buffer: Buffer.from("new") }, { name: "large.bin", buffer: large }, { name: "other.bin", buffer: large }, { name: "nothing.txt", buffer: Buffer.alloc(0) });
    const uploads = page.getByRole("region", { name: "Uploads" });
    await expect(uploads.getByRole("button", { name: "Replace" })).toHaveCount(2);
    await expect(row(page, "other.bin")).toContainText("9.0 MB");
    await expect(row(page, "nothing.txt")).toContainText("0 B");
    expect((await server.readFile(share, "large.bin")).toString()).toBe("old");
    expect((await server.readFile(share, "other.bin")).equals(large)).toBe(true);

    await uploads.getByRole("button", { name: "Replace" }).first().click();
    await uploads.getByRole("button", { name: "Replace" }).first().click();
    await expect(uploads).toHaveCount(0);
    expect((await server.readFile(share, "small.txt")).toString()).toBe("new");
    expect((await server.readFile(share, "large.bin")).equals(large)).toBe(true);
    // Nothing is left of the names that large files have on their way.
    expect((await namesIn(server, share)).sort()).toEqual(["large.bin", "nothing.txt", "other.bin", "small.txt"]);
});

test("keeps the old file when replacing it is cancelled", async ({ storage: page, server }) => {
    const share = await server.newShare();
    await server.putFile(share, "slow.bin", "old");
    await page.goto(`${server.url}/shares/${share}`);
    await chooseFiles(page, { name: "slow.bin", buffer: Buffer.alloc(17 * 1024 * 1024) });
    const uploads = page.getByRole("region", { name: "Uploads" });
    await expect(uploads.getByRole("button", { name: "Replace" })).toBeVisible();
    let parts = 0;
    await page.route("**/*comp=range*", async (route) => {
        // The first two arrive, so that there is something to clean up.
        if (++parts > 2) await new Promise((resolve) => setTimeout(resolve, 1500));
        await route.continue().catch(() => undefined);
    });
    await uploads.getByRole("button", { name: "Replace" }).click();
    await expect.poll(() => parts).toBeGreaterThan(2);
    await page.getByRole("button", { name: "Cancel slow.bin" }).click();
    await expect(uploads).toHaveCount(0);
    await expect.poll(() => namesIn(server, share)).toEqual(["slow.bin"]);
    expect((await server.readFile(share, "slow.bin")).toString()).toBe("old");
});

test("uploads dropped folders", async ({ storage: page, server }, testInfo) => {
    const share = await server.newShare();
    const folder = testInfo.outputPath("Năm 2026");
    await mkdir(join(folder, "deep", "er"), { recursive: true });
    await writeFile(join(folder, "deep", "one.txt"), "1");
    await writeFile(join(folder, "deep", "er", "two.txt"), "2");
    await writeFile(join(folder, "deep", "er", "large.bin"), Buffer.alloc(5 * 1024 * 1024, "x"));
    await page.goto(`${server.url}/shares/${share}`);
    await expect(page.getByText("This file share is empty")).toBeVisible();
    const browser = await page.context().newCDPSession(page);
    const data = { items: [], files: [folder], dragOperationsMask: 1 };
    for (const type of ["dragEnter", "dragOver", "drop"] as const) await browser.send("Input.dispatchDragEvent", { type, x: 700, y: 400, data });
    await expect(row(page, "Năm 2026")).toBeVisible();
    await expect(page.getByRole("region", { name: "Uploads" })).toHaveCount(0);
    expect((await server.readFile(share, "Năm 2026/deep/one.txt")).toString()).toBe("1");
    expect((await server.readFile(share, "Năm 2026/deep/er/two.txt")).toString()).toBe("2");
    expect((await server.readFile(share, "Năm 2026/deep/er/large.bin")).length).toBe(5 * 1024 * 1024);
});

test("finds by start of name, also in another folder", async ({ storage: page, server }) => {
    const share = await server.newShare();
    for (const path of ["alpha.txt", "beta.txt", "docs/alpine.txt", "docs/other.txt"]) await server.putFile(share, path, path);
    await page.goto(`${server.url}/shares/${share}`);
    const search = page.getByRole("textbox", { name: "Find by start of name" });
    await search.fill("al");
    await expect(row(page, "beta.txt")).toHaveCount(0);
    await expect(row(page, "alpha.txt")).toHaveCount(1);
    await search.fill("docs/al");
    await expect(row(page, "alpine.txt")).toHaveCount(1);
    await expect(row(page, "other.txt")).toHaveCount(0);
    await search.fill("nowhere/x");
    await expect(page.getByText("Nothing found")).toBeVisible();
});

/** Everything that changes names. A rename tells the server the address of the source, so it is tried on every kind of address. */
async function changeNames(page: Page, server: StorageServer, url: string): Promise<void> {
    const share = await server.newShare();
    const odd = "Hóa đơn #1%+&";
    await server.putFile(share, "docs/deep/in.txt", "in");
    await server.putFile(share, "a.txt", "a");
    await server.putFile(share, "taken.txt", "taken");
    await page.goto(`${url}/shares/${share}`);
    const dialog = page.getByRole("dialog");
    const name = dialog.getByRole("textbox", { name: "Name" });

    await page.getByRole("button", { name: "New folder" }).click();
    await name.fill("a:b");
    await expect(dialog.getByRole("button", { name: "Create folder" })).toBeDisabled();
    await name.fill("target");
    await dialog.getByRole("button", { name: "Create folder" }).click();
    await expect(row(page, "target")).toHaveCount(1);

    const rename = async (from: string, to: string) => {
        await choose(page, from);
        await inSelection(page, "Rename");
        await name.fill(to);
        await dialog.getByRole("button", { name: "Rename" }).click();
    };
    await rename("a.txt", `${odd}.txt`);
    await expect(row(page, `${odd}.txt`)).toHaveCount(1);
    await rename("docs", odd);
    await expect(row(page, odd)).toHaveCount(1);
    expect((await server.readFile(share, `${odd}/deep/in.txt`)).toString()).toBe("in");
    await rename(`${odd}.txt`, "taken.txt");
    await expect(dialog.getByText(/exists already/)).toBeVisible();
    expect((await server.readFile(share, "taken.txt")).toString()).toBe("taken");
    await dialog.getByRole("button", { name: "Cancel" }).click();

    // The row is still chosen after the refused name.
    await choose(page, odd);
    await inSelection(page, "Move");
    await expect(dialog.getByRole("button", { name: "Containers" })).toHaveCount(0);
    await expect(dialog.getByRole("button", { name: odd, exact: true })).toHaveCount(0);
    await dialog.getByRole("button", { name: "target" }).click();
    await dialog.getByRole("button", { name: "Move here" }).click();
    await expect(page.getByText("Moved 2 items")).toBeVisible();
    expect((await server.readFile(share, `target/${odd}.txt`)).toString()).toBe("a");
    expect((await server.readFile(share, `target/${odd}/deep/in.txt`)).toString()).toBe("in");

    await chooseFiles(page, { name: "five.bin", buffer: Buffer.alloc(5 * 1024 * 1024, "5") });
    await expect(row(page, "five.bin")).toHaveCount(1);
    await expect(page.getByRole("region", { name: "Uploads" })).toHaveCount(0);
    expect((await server.readFile(share, "five.bin")).length).toBe(5 * 1024 * 1024);

    await choose(page, "target");
    await inSelection(page, "Delete");
    await dialog.getByRole("button", { name: "Delete 1 item" }).click();
    await expect(row(page, "target")).toHaveCount(0);
    expect((await namesIn(server, share)).sort()).toEqual(["five.bin", "taken.txt"]);
}

/** Like `signIn`, at another address of the server. */
async function signInAt(page: Page, server: StorageServer, url: string): Promise<void> {
    await page.goto(url);
    await page.getByLabel("Account key or connection string").fill(server.key);
    await page.getByRole("button", { name: "Sign in" }).click();
    await expect(page.getByRole("heading", { name: "Containers", level: 1 })).toBeVisible();
}

test.describe("folders and files are created, renamed, moved and deleted", () => {
    test("on localhost", async ({ storage: page, server }) => changeNames(page, server, server.url));

    test("on an address that is not localhost", async ({ page, server }) => {
        test.skip(server.byPath, "The page has only the name of the gateway.");
        const url = server.url.replace("localhost", "storage.test");
        await signInAt(page, server, url);
        await changeNames(page, server, url);
    });

    test("through a gateway with a host name for each service", async ({ page }) => {
        const own = new StorageServer();
        const [port] = await takePorts(1);
        const url = `http://storage.localhost:${port}`;
        await own.start({ GATEWAY_ROUTING: "host", GATEWAY_URL: url, GATEWAY_PORT: String(port) });
        try {
            await signInAt(page, own, url);
            await changeNames(page, own, url);
        } finally {
            await own.stop();
        }
    });

    test("below the prefix of a gateway with a single host name", async ({ page }) => {
        const own = new StorageServer();
        await own.start({ GATEWAY_ROUTING: "path" });
        try {
            await signIn(page, own);
            await changeNames(page, own, own.url);
            await row(page, "taken.txt").click();
            const downloading = page.waitForEvent("download");
            await page.getByRole("complementary", { name: "File details" }).getByRole("link", { name: "Download" }).click();
            expect(await readFile(await (await downloading).path(), "utf8")).toBe("taken");
            await page.goto(`${own.url}/connection`);
            await expect(page.getByText(`${own.account}-file as the name of the account`)).toBeVisible();
        } finally {
            await own.stop();
        }
    });
});

test("asks to sign in again when an upload meets a restarted server", async ({ page }) => {
    const own = new StorageServer();
    await own.start();
    try {
        await signIn(page, own);
        const share = await own.newShare();
        await page.goto(`${own.url}/shares/${share}`);
        await expect(page.getByText("This file share is empty")).toBeVisible();
        await own.restart();
        await chooseFiles(page, { name: "new.txt", buffer: Buffer.from("new") });
        await expect(page.getByRole("heading", { name: "Sign in to storage" })).toBeVisible();
    } finally {
        await own.stop();
    }
});
