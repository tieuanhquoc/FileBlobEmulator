import { readFile } from "node:fs/promises";
import { createServer, request } from "node:http";
import type { AddressInfo } from "node:net";
import type { Page } from "@playwright/test";
import { expect, signIn, StorageServer, test as base } from "./server";

/** Another storage service, and a server of its own to copy to, because it can only run one copy at a time. */
const test = base.extend<{ source: StorageServer; target: StorageServer }>({
    source: async ({}, use) => {
        const server = new StorageServer();
        await server.start();
        await use(server);
        await server.stop();
    },
    target: async ({ page }, use) => {
        const server = new StorageServer();
        await server.start();
        await signIn(page, server);
        await page.getByRole("link", { name: "Migrate" }).click();
        await use(server);
        await server.stop();
    },
});

const button = (page: Page, name: string | RegExp) => page.getByRole("button", { name, exact: true });
const status = (page: Page) => page.getByRole("status");
const line = (page: Page, name: string) => page.getByRole("list", { name: "What goes where" }).getByRole("listitem", { name, exact: true });

async function check(page: Page, connection: string): Promise<void> {
    await page.getByLabel("Connection string").fill(connection);
    await button(page, "Check first").click();
    await expect(status(page)).toContainText("Ready to copy");
}

/** Answers like the source, but takes its time. */
async function slowly(connection: string, delay: number): Promise<{ connection: string; close: () => void }> {
    const port = /BlobEndpoint=http:\/\/127\.0\.0\.1:(\d+)/.exec(connection)![1]!;
    const proxy = createServer((incoming, outgoing) => {
        setTimeout(() => {
            const { method, url, headers } = incoming;
            const forward = request({ host: "127.0.0.1", port, method, path: url, headers }, (answer) => {
                outgoing.writeHead(answer.statusCode!, answer.headers);
                answer.pipe(outgoing);
            });
            forward.on("error", () => outgoing.destroy());
            incoming.pipe(forward);
        }, delay);
    });
    await new Promise<void>((resolve) => proxy.listen(0, "127.0.0.1", resolve));
    const { port: own } = proxy.address() as AddressInfo;
    const close = () => {
        proxy.close();
        proxy.closeAllConnections();
    };
    return { connection: connection.replace(`BlobEndpoint=http://127.0.0.1:${port}`, `BlobEndpoint=http://127.0.0.1:${own}`), close };
}

test("copies each container to where it was told", async ({ page, source, target }) => {
    const [one, two, queue, table] = [await source.newContainer(), await source.newContainer(), await source.newQueue(), await source.newTable()];
    await source.putBlob(one, "a.txt", "from one", { "x-ms-meta-Owner": "me" });
    await source.putBlob(two, "deep/b.txt", "from two");
    const existing = await target.newContainer();
    await target.putBlob(existing, "2026/old.txt", "old");
    const dialog = page.getByRole("dialog");
    const place = dialog.getByRole("navigation", { name: "Copy to" });

    await check(page, source.connectionString);
    await expect(button(page, "Copy 4 of 4")).toBeEnabled();
    await expect(line(page, one)).toContainText("Container, 1 blob, 8 B");
    await expect(line(page, one)).toContainText("New");

    // Into a new folder of a container that exists.
    await line(page, one).getByRole("button").click();
    await expect(place.getByText(one)).toHaveAttribute("aria-current", "location");
    await expect(dialog.getByText("No folders in here.")).toBeVisible();
    await place.getByRole("button", { name: "Containers" }).click();
    await expect(button(page, "Choose this container")).toBeDisabled();
    await dialog.getByRole("button", { name: existing }).click();
    await dialog.getByRole("button", { name: "2026" }).click();
    await dialog.getByRole("textbox", { name: "New folder" }).fill("a/b");
    await button(page, "Add folder").click();
    await expect(dialog.getByText("Use any name without a slash.")).toBeVisible();
    await dialog.getByRole("textbox", { name: "New folder" }).fill("scans & more");
    await dialog.getByRole("textbox", { name: "New folder" }).press("Enter");
    await expect(place.getByText("scans & more")).toHaveAttribute("aria-current", "location");
    await button(page, "Choose this folder").click();
    await expect(line(page, one)).toContainText(`${existing}/2026/scans & more`);
    await expect(line(page, one)).toContainText("Exists, new data is added");

    // The same place for two, first by mistake and then in folders next to each other.
    await line(page, two).getByRole("button").click();
    await place.getByRole("button", { name: "Containers" }).click();
    await dialog.getByRole("button", { name: existing }).click();
    await dialog.getByRole("button", { name: "2026" }).click();
    await dialog.getByRole("button", { name: "scans & more" }).click();
    await button(page, "Choose this folder").click();
    await expect(line(page, two)).toContainText("Used twice");
    await expect(button(page, "Copy 4 of 4")).toBeDisabled();
    await line(page, two).getByRole("button").click();
    await place.getByRole("button", { name: "Containers" }).click();
    await dialog.getByRole("textbox", { name: "New container" }).fill("brand-new");
    // Choosing without adding would lose what was typed.
    await expect(button(page, "Choose this container")).toBeDisabled();
    await button(page, "Add container").click();
    await button(page, "Choose this container").click();
    await expect(line(page, two)).toContainText("brand-new");

    await line(page, queue).getByRole("textbox").fill("NO");
    await expect(line(page, queue)).toContainText("This name cannot be used");
    await line(page, queue).getByRole("textbox").fill("jobs");
    await line(page, table).locator("label").first().click();
    await expect(line(page, table)).toContainText("Not copied");

    // What was chosen is still there after a look at something else.
    await page.getByRole("link", { name: "Connection" }).click();
    await page.getByRole("link", { name: "Migrate" }).click();
    await button(page, "Copy 3 of 4").click();
    await expect(status(page)).toContainText("Finished");
    await expect(status(page)).toContainText("Everything you chose is here");
    expect(await target.readBlob(existing, "2026/scans & more/a.txt")).toBe("from one");
    expect(await target.readBlob("brand-new", "deep/b.txt")).toBe("from two");
    await expect(page.getByRole("navigation", { name: "Storage" }).getByRole("link", { name: "brand-new" })).toBeVisible();
    await expect(page.getByRole("navigation", { name: "Storage" }).getByRole("link", { name: "jobs" })).toBeVisible();

    await source.putBlob(two, "later.txt", "later");
    await button(page, "Run again").click();
    await expect(page.getByText("2 blobs", { exact: false }).first()).toBeVisible();
    await expect(status(page)).toContainText("Finished");
    expect(await target.readBlob("brand-new", "later.txt")).toBe("later");
});

test("goes on without the page, stops, and copies the rest later", async ({ page, source, target }) => {
    test.setTimeout(90_000);
    const container = await source.newContainer();
    const names = Array.from({ length: 60 }, (_, index) => `${index}.txt`);
    for (const name of names) await source.putBlob(container, name, name);
    const slow = await slowly(source.connectionString, 400);
    try {
        await check(page, slow.connection);
        // Without the page nobody knows the keys, but the rest is still there.
        await page.reload();
        await expect(status(page)).toContainText("Ready to copy");
        await expect(button(page, "Copy 1 of 1")).toBeDisabled();
        await page.getByLabel("Connection string").fill(slow.connection);
        await button(page, "Copy 1 of 1").click();
        await expect(status(page)).toContainText("Copying");
        await page.goto(`${target.url}/connection`);
        await expect(page.getByRole("img", { name: "Running" })).toBeVisible();
        await page.goto(`${target.url}/migrate`);
        await expect(page.getByRole("progressbar")).toHaveAttribute("aria-valuemax", "100");
        await button(page, "Stop").click();
        await expect(status(page)).toContainText("Stopped", { timeout: 15_000 });
        await expect(page.getByRole("img", { name: "Running" })).toHaveCount(0);

        await expect(button(page, "Go on")).toBeDisabled();
        await page.getByLabel("Connection string").fill(slow.connection);
        await button(page, "Go on").click();
        await expect(status(page)).toContainText("Finished", { timeout: 40_000 });
        for (const name of names) expect(await target.readBlob(container, name)).toBe(name);
    } finally {
        slow.close();
    }
});

test("says what is wrong with a source and lets it be corrected", async ({ page, source, target }) => {
    const container = await source.newContainer();
    await expect(button(page, "Check first")).toBeDisabled();
    const field = page.getByLabel("Connection string");
    await field.fill("UseDevelopmentStorage=true");
    await expect(page.getByText("In Docker, this is the container itself")).toBeVisible();
    await field.fill(source.connectionString.replace(source.key, target.key));
    await expect(page.getByText("In Docker, this is the container itself")).toBeVisible();
    await button(page, "Check first").click();
    await expect(status(page)).toContainText("The check could not run");
    await expect(page.getByText("403 AuthenticationFailed").first()).toBeVisible();
    const download = page.waitForEvent("download");
    await page.getByRole("link", { name: "Download the list" }).click();
    expect((await download).suggestedFilename()).toBe("not-copied.txt");
    expect(await readFile(await (await download).path(), "utf8")).toContain("403 AuthenticationFailed");

    await button(page, "Change settings").click();
    await expect(field).toHaveValue(/AccountName=/);
    await check(page, source.connectionString);
    await expect(line(page, container)).toBeVisible();
});

test("fits on a narrow screen", async ({ page, source, target }) => {
    const container = await source.newContainer();
    await page.setViewportSize({ width: 375, height: 740 });
    await page.goto(`${target.url}/migrate`);
    const overflow = () => page.evaluate(() => [...document.querySelectorAll("main *")].filter((element) => element.getBoundingClientRect().right > innerWidth + 1).length);
    await page.getByText("S3", { exact: true }).click();
    await expect(page.getByLabel("Secret key")).toBeVisible();
    expect(await overflow()).toBe(0);
    await page.getByText("Storage account", { exact: true }).click();
    await check(page, source.connectionString);
    expect(await overflow()).toBe(0);
    await line(page, container).getByRole("button").click();
    await expect(page.getByRole("dialog").getByRole("textbox", { name: "New folder" })).toBeInViewport();
});

test("is not offered when it is turned off", async ({ page }) => {
    const server = new StorageServer();
    await server.start({ UI_MIGRATION: "off" });
    try {
        await signIn(page, server);
        await expect(page.getByRole("link", { name: "Connection" })).toBeVisible();
        await expect(page.getByRole("link", { name: "Migrate" })).toHaveCount(0);
        await page.goto(`${server.url}/migrate`);
        await expect(page.getByRole("heading", { name: "Containers", level: 1 })).toBeVisible();
    } finally {
        await server.stop();
    }
});

// Needs what the test of choosing a bucket in storage.spec.ts needs.
test("gives a new container a bucket of its own", async ({ page, source }) => {
    const endpoint = process.env["TEST_S3_ENDPOINT"];
    test.skip(!endpoint, "There is no S3 to test with.");
    const target = new StorageServer();
    await target.start({ CONTENT_STORE: "s3", S3_ENDPOINT: endpoint!, S3_BUCKET: "fbe-test", S3_PREFIX: `ui-migrate-${Date.now()}` });
    try {
        const [own, usual] = [await source.newContainer(), await source.newContainer()];
        await source.putBlob(own, "a.txt", "in the other bucket");
        await source.putBlob(usual, "b.txt", "in the usual bucket");
        await signIn(page, target);
        await page.getByRole("link", { name: "Migrate" }).click();
        await check(page, source.connectionString);

        await line(page, own).getByRole("button").click();
        const dialog = page.getByRole("dialog");
        await dialog.getByLabel("Bucket").fill("no-such-bucket-here");
        await dialog.getByRole("button", { name: "Choose this container" }).click();
        await expect(dialog.getByRole("alert")).toContainText("no-such-bucket-here");
        await dialog.getByLabel("Bucket").fill("fbe-test-2");
        await dialog.getByRole("button", { name: "Choose this container" }).click();
        await expect(line(page, own)).toContainText("fbe-test-2");
        await button(page, "Copy 2 of 2").click();
        await expect(status(page)).toContainText("Finished");

        await page.getByRole("link", { name: /^All \d+ containers$/ }).click();
        await expect(page.getByRole("row", { name: own })).toContainText("fbe-test-2");
        await expect(page.getByRole("row", { name: usual })).not.toContainText("fbe-test-2");
        expect(await target.readBlob(own, "a.txt")).toBe("in the other bucket");
    } finally {
        await target.stop();
    }
});
