import { mkdir, readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";
import type { Page } from "@playwright/test";
import { expect, signIn, StorageServer, test } from "./server";

/** The row with exactly this text in one of its cells. */
const row = (page: Page, text: string) => page.getByRole("row").filter({ has: page.getByText(text, { exact: true }) });

/** The page asks for one blob by listing its name. "networkidle" would do as well, but sometimes it never comes. */
const blobIsLoaded = (page: Page, name: string) =>
    page.waitForResponse((response) => response.url().includes(`prefix=${name}`) && response.request().method() === "GET");

const inSelection = (page: Page, button: string) => page.getByRole("toolbar", { name: "Selected rows" }).getByRole("button", { name: button }).click();
const deleteSelected = (page: Page) => inSelection(page, "Delete");

test.describe("signing in", () => {
    test("refuses a wrong key and accepts a connection string", async ({ page, server }) => {
        await page.goto(server.url);
        const field = page.getByLabel("Account key or connection string");
        await field.fill("d3Jvbmc=");
        await field.press("Enter");
        await expect(field).toHaveAttribute("aria-invalid", "true");

        await field.fill(`AccountName=${server.account};AccountKey=${server.key};`);
        await field.press("Enter");
        await expect(page.getByRole("heading", { name: "Containers", level: 1 })).toBeVisible();
        await page.reload();
        await expect(page.getByRole("heading", { name: "Containers", level: 1 })).toBeVisible();

        await page.getByRole("button", { name: server.account }).click();
        await page.getByRole("menuitem", { name: "Sign out" }).click();
        await expect(page.getByRole("heading", { name: "Sign in to storage" })).toBeVisible();
    });

    test("asks again after the server restarted", async ({ page }) => {
        const own = new StorageServer();
        await own.start();
        try {
            await signIn(page, own);
            await own.restart();
            await page.getByRole("button", { name: "Refresh" }).click();
            await expect(page.getByRole("heading", { name: "Sign in to storage" })).toBeVisible();
        } finally {
            await own.stop();
        }
    });

    // Three ways to send a request that do not go through a list.
    for (const [way, act] of [
        [
            "saving in a dialog",
            async (page: Page) => {
                await page.getByRole("button", { name: "SAS link" }).click();
                return () => page.getByRole("dialog").getByRole("button", { name: "Create link" }).click();
            },
        ],
        [
            "deleting rows",
            async (page: Page) => {
                await row(page, "a.txt").locator("label").click();
                await deleteSelected(page);
                return () => page.getByRole("dialog").getByRole("button", { name: "Delete 1 item" }).click();
            },
        ],
        [
            "an upload",
            async (page: Page) => () =>
                page.locator("input[type=file]").first().setInputFiles({ name: "new.txt", mimeType: "text/plain", buffer: Buffer.from("new") }),
        ],
    ] as const) {
        test(`asks again when ${way} meets a restarted server`, async ({ page }) => {
            const own = new StorageServer();
            await own.start();
            try {
                await signIn(page, own);
                const name = await own.newContainer();
                await own.putBlob(name, "a.txt", "x");
                await page.goto(`${own.url}/containers/${name}?blob=a.txt`);
                await expect(page.getByRole("complementary", { name: "Blob details" })).toBeVisible();
                const send = await act(page);
                await own.restart();
                await send();
                await expect(page.getByRole("heading", { name: "Sign in to storage" })).toBeVisible();
            } finally {
                await own.stop();
            }
        });
    }

    test("everything works on an address that is not localhost", async ({ page, server }) => {
        test.skip(server.byPath, "The page has only the name of the gateway.");
        const url = server.url.replace("localhost", "storage.test");
        const name = await server.newContainer();
        await server.putBlob(name, "a.txt", "plain");
        await page.goto(url);
        await page.getByLabel("Account key or connection string").fill(server.key);
        await page.getByRole("button", { name: "Sign in" }).click();
        await expect(page.getByRole("heading", { name: "Containers", level: 1 })).toBeVisible();
        expect(await page.evaluate(() => isSecureContext)).toBe(false);

        await page.goto(`${url}/containers/${name}?blob=a.txt`);
        const downloading = page.waitForEvent("download");
        await page.getByRole("complementary", { name: "Blob details" }).getByRole("link", { name: "Download" }).click();
        expect(await readFile(await (await downloading).path(), "utf8")).toBe("plain");

        // Keeps what would be copied, and leaves the clipboard of this computer alone.
        await page.evaluate(() =>
            document.addEventListener("copy", (event) => {
                event.preventDefault();
                document.body.dataset["copied"] = (document.activeElement as HTMLTextAreaElement).value;
            }),
        );
        await page.getByRole("button", { name: "SAS link" }).click();
        const dialog = page.getByRole("dialog");
        await dialog.getByRole("button", { name: "Create link" }).click();
        const link = await dialog.getByRole("textbox", { name: "Link", exact: true }).inputValue();
        await dialog.getByRole("button", { name: "Copy link and close" }).click();
        await expect(page.getByText("Link copied")).toBeVisible();
        expect(await page.locator("body").getAttribute("data-copied")).toBe(link);
    });
});

test("works below the prefix of a gateway with a single host name", async ({ page, request }) => {
    const own = new StorageServer();
    await own.start({ GATEWAY_ROUTING: "path" });
    try {
        const { origin } = new URL(own.url);
        const name = await own.newContainer();
        await own.putBlob(name, "a b.txt", "hello");
        await own.putBlob(name, "page.html", "<title>before</title><script>document.title = 'it ran ' + origin</script>", { "Content-Type": "text/html" });
        await signIn(page, own);
        await expect(page).toHaveURL(`${own.url}/containers`);
        await page.getByRole("link", { name: "Connection" }).click();
        await expect(page).toHaveURL(`${own.url}/connection`);
        const start = `DefaultEndpointsProtocol=http;AccountName=${own.account}`;
        await expect(page.getByLabel("connection string", { exact: true })).toHaveValue(
            `${start};AccountKey=<your key>;BlobEndpoint=${origin};QueueEndpoint=${origin}/_queue;TableEndpoint=${origin}/_table;`,
        );
        await expect(page.getByLabel("File connection string", { exact: true })).toHaveValue(`${start}-file;AccountKey=<your key>;FileEndpoint=${origin};`);

        await page.goto(`${own.url}/containers/${name}?blob=a%20b.txt`);
        await page.getByRole("button", { name: "SAS link" }).click();
        await page.getByRole("dialog").getByRole("button", { name: "Create link" }).click();
        const link = page.getByRole("dialog").getByRole("textbox", { name: "Link", exact: true });
        await expect(link).toHaveValue(new RegExp(`^${origin}/${name}/a%20b\\.txt\\?`));
        expect(await (await request.get(await link.inputValue())).text()).toBe("hello");

        // Stored pages have the same address as this page. They are shown, but nothing in them runs.
        const { path, query } = (await (await own.send("POST", "sas", { "Content-Type": "application/json" }, JSON.stringify({ container: name, blob: "page.html", permissions: "r", hours: 1 }))).json()) as {
            path: string;
            query: string;
        };
        await page.goto(`${origin}${path.slice(own.account.length + 1)}?${query}`);
        await expect(page).toHaveTitle("before");
    } finally {
        await own.stop();
    }
});

test.describe("containers", () => {
    test("creates, opens and deletes one", async ({ storage: page }) => {
        const name = `made-here-${Date.now()}`;
        await page.getByRole("main").getByRole("button", { name: "New container" }).first().click();
        const dialog = page.getByRole("dialog");
        await dialog.getByLabel("Name").fill("Not Allowed");
        await expect(dialog.getByRole("button", { name: "Create container" })).toBeDisabled();
        await dialog.getByLabel("Name").fill(name);
        await dialog.getByText("Public blobs").click();
        await dialog.getByRole("button", { name: "Create container" }).click();
        await expect(page.getByRole("heading", { name, level: 1 })).toBeVisible();
        await expect(page.getByText("This container is empty")).toBeVisible();

        await page.getByRole("button", { name: "Details" }).click();
        const panel = page.getByRole("complementary", { name: "Container details" });
        await expect(panel.getByRole("radio", { name: "Public blobs" })).toBeChecked();
        await panel.getByText("Private", { exact: true }).click();
        await expect(page.getByText("Public access changed")).toBeVisible();

        await panel.getByRole("button", { name: "Delete" }).click();
        const confirm = dialog.getByRole("button", { name: "Delete container" });
        await expect(confirm).toBeDisabled();
        await dialog.getByRole("textbox").fill(name);
        await confirm.click();
        await expect(page.getByRole("heading", { name: "Containers", level: 1 })).toBeVisible();
        await expect(row(page, name)).toHaveCount(0);
    });

    test("says that a name is taken", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await page.getByRole("main").getByRole("button", { name: "New container" }).first().click();
        await page.getByRole("dialog").getByLabel("Name").fill(name);
        await page.keyboard.press("Enter");
        await expect(page.getByRole("alert")).toContainText("exists already");
    });

    test("keeps stored access policies when the public access changes", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        const policy =
            "<SignedIdentifiers><SignedIdentifier><Id>keep-me</Id><AccessPolicy><Expiry>2030-01-01T00:00:00Z</Expiry><Permission>r</Permission></AccessPolicy></SignedIdentifier></SignedIdentifiers>";
        const path = `blob/${server.account}/${name}?restype=container&comp=acl`;
        await server.send("PUT", path, { "Content-Type": "application/xml" }, policy);
        await page.goto(`${server.url}/containers/${name}?details=1`);
        await page.getByText("Public container").click();
        await expect(page.getByText("Public access changed")).toBeVisible();
        const answer = await server.send("GET", path);
        expect(answer.headers.get("x-ms-blob-public-access")).toBe("container");
        expect(await answer.text()).toContain("keep-me");
    });
});

// Set TEST_S3_ENDPOINT and the keys of AWS as for the tests of the server, which also make the two buckets.
test.describe("buckets", () => {
    const endpoint = process.env["TEST_S3_ENDPOINT"];

    test("are not mentioned when content is on disk", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await page.goto(`${server.url}/containers`);
        await expect(row(page, name)).toBeVisible();
        await expect(page.getByRole("columnheader", { name: "Bucket" })).toHaveCount(0);
        await page.getByRole("main").getByRole("button", { name: "New container" }).first().click();
        await expect(page.getByRole("dialog").getByLabel("Name")).toBeVisible();
        await expect(page.getByLabel("Bucket")).toHaveCount(0);
    });

    test("can be chosen for a container", async ({ page }) => {
        test.skip(!endpoint, "There is no S3 to test with.");
        const [usual, other] = ["fbe-test", "fbe-test-2"];
        const own = new StorageServer();
        await own.start({ CONTENT_STORE: "s3", S3_ENDPOINT: endpoint!, S3_BUCKET: usual, S3_PREFIX: `ui-${Date.now()}` });
        try {
            await signIn(page, own);
            await page.getByRole("main").getByRole("button", { name: "New container" }).first().click();
            const dialog = page.getByRole("dialog");
            await dialog.getByLabel("Name").fill("project-a");
            await dialog.getByLabel("Bucket").fill("no-such-bucket-here");
            await dialog.getByRole("button", { name: "Create container" }).click();
            await expect(dialog.getByRole("alert")).toContainText("no-such-bucket-here");
            // Nothing was made, so the same name can be used again.
            await dialog.getByLabel("Bucket").fill(other);
            await dialog.getByRole("button", { name: "Create container" }).click();
            await expect(page.getByRole("heading", { name: "project-a", level: 1 })).toBeVisible();

            await page.getByRole("button", { name: "Details" }).click();
            const panel = page.getByRole("complementary", { name: "Container details" });
            const field = panel.getByLabel("Bucket");
            await expect(field).toHaveValue(other);
            await expect(panel.locator("datalist option")).toHaveCount(2);
            const save = panel.getByRole("button", { name: "Save bucket" });
            await expect(save).toBeDisabled();
            await field.fill("Not/Allowed");
            await save.click();
            await expect(panel.getByText("not a valid name")).toBeVisible();
            await expect(field).toHaveAttribute("aria-invalid", "true");
            await own.putBlob("project-a", "a.txt", "in the other bucket");
            await field.fill("");
            await field.press("Enter");
            await expect(page.getByText(`New files go to ${usual}`)).toBeVisible();
            await expect(save).toBeDisabled();
            await own.putBlob("project-a", "b.txt", "in the usual bucket");
            expect(await own.readBlob("project-a", "a.txt")).toBe("in the other bucket");

            await field.fill(other);
            await save.click();
            await expect(page.getByText(`New files go to ${other}`)).toBeVisible();
            // Its name means the same as an empty field.
            await field.fill(usual);
            await save.click();
            await expect(field).toHaveValue("");
            await expect(save).toBeDisabled();
            await field.fill(other);
            await save.click();
            await expect(save).toBeDisabled();
            await own.newContainer();
            await page.goto(`${own.url}/containers`);
            await expect(row(page, "project-a").getByText(other, { exact: true })).toBeVisible();
            await expect(page.getByRole("row").filter({ hasText: "c-" }).getByText(usual, { exact: true })).toBeVisible();
        } finally {
            await own.stop();
        }
    });
});

test.describe("blobs", () => {
    test("walks through folders and finds by start of name", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "2026/12/one.txt", "1");
        await server.putBlob(name, "2026/12/two.txt", "2");
        await server.putBlob(name, "top.txt", "3");
        await page.goto(`${server.url}/containers/${name}`);
        await row(page, "2026").click();
        await row(page, "12").click();
        await expect(row(page, "one.txt")).toBeVisible();
        await page.getByLabel("Find by start of name").fill("tw");
        await expect(row(page, "one.txt")).toHaveCount(0);
        await expect(row(page, "two.txt")).toBeVisible();
        await page.goBack();
        await expect(row(page, "12")).toBeVisible();
        await page.getByRole("navigation", { name: "Breadcrumb" }).getByRole("link", { name }).click();
        await expect(row(page, "top.txt")).toBeVisible();
    });

    test("loads long lists in pages", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        for (let start = 0; start < 230; start += 23) {
            await Promise.all(Array.from({ length: 23 }, (_, index) => server.putBlob(name, `log-${start + index}.txt`, "x")));
        }
        await page.goto(`${server.url}/containers/${name}`);
        await expect(page.getByText("200 shown, there are more")).toBeVisible();
        await page.getByRole("button", { name: "Load more" }).click();
        await expect(page.getByText("230 shown")).toBeVisible();
        await expect(page.getByRole("button", { name: "Load more" })).toHaveCount(0);
        // Only the rows in view are in the page.
        expect(await page.getByRole("row").count()).toBeLessThan(60);
    });

    test("uploads files and asks before replacing one", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "taken.txt", "old");
        await page.goto(`${server.url}/containers/${name}`);
        await expect(row(page, "taken.txt")).toBeVisible();
        await page.locator("input[type=file]").first().setInputFiles([
            { name: "taken.txt", mimeType: "text/plain", buffer: Buffer.from("new") },
            { name: "Hóa đơn #1?%+.txt", mimeType: "text/plain", buffer: Buffer.from("special") },
            { name: "large.bin", mimeType: "application/octet-stream", buffer: Buffer.alloc(20 * 1024 * 1024, "a") },
        ]);
        await expect(row(page, "Hóa đơn #1?%+.txt")).toBeVisible();
        await expect(row(page, "large.bin")).toContainText("20.0 MB");
        expect(await server.readBlob(name, "Hóa đơn #1?%+.txt")).toBe("special");
        expect(await server.readBlob(name, "taken.txt")).toBe("old");

        const uploads = page.getByRole("region", { name: "Uploads" });
        await expect(uploads).toContainText("exists already");
        await uploads.getByRole("button", { name: "Replace" }).click();
        await expect(uploads).toHaveCount(0);
        expect(await server.readBlob(name, "taken.txt")).toBe("new");
    });

    test("uploads into the open folder", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "in/side.txt", "x");
        await page.goto(`${server.url}/containers/${name}?path=in/`);
        await expect(row(page, "side.txt")).toBeVisible();
        await page.locator("input[type=file]").first().setInputFiles([{ name: "added.txt", mimeType: "text/plain", buffer: Buffer.from("here") }]);
        await expect(row(page, "added.txt")).toBeVisible();
        expect(await server.readBlob(name, "in/added.txt")).toBe("here");
    });

    test("uploads dropped files and folders", async ({ storage: page, server }, testInfo) => {
        const name = await server.newContainer();
        const folder = testInfo.outputPath("Năm 2026");
        await mkdir(join(folder, "deep"), { recursive: true });
        await writeFile(join(folder, "deep", "inside.txt"), "in a folder");
        await writeFile(testInfo.outputPath("dropped.txt"), "dropped");
        await page.goto(`${server.url}/containers/${name}`);
        await expect(page.getByText("This container is empty")).toBeVisible();

        // Events made by a script are not treated like a real drag, so the browser is told to do one.
        const browser = await page.context().newCDPSession(page);
        const data = { items: [], files: [testInfo.outputPath("dropped.txt"), folder], dragOperationsMask: 1 };
        const drag = (type: "dragEnter" | "dragOver" | "drop") => browser.send("Input.dispatchDragEvent", { type, x: 700, y: 400, data });
        await drag("dragEnter");
        await drag("dragOver");
        await expect(page.getByText(`Drop to upload to ${name}/`)).toBeVisible();
        await drag("drop");
        await expect(row(page, "dropped.txt")).toBeVisible();
        await expect(row(page, "Năm 2026")).toBeVisible();
        expect(await server.readBlob(name, "dropped.txt")).toBe("dropped");
        expect(await server.readBlob(name, "Năm 2026/deep/inside.txt")).toBe("in a folder");
    });

    test("keeps only what was there when an upload is cancelled", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await page.goto(`${server.url}/containers/${name}`);
        await expect(page.getByText("This container is empty")).toBeVisible();
        // Held back, so that the upload is certainly not finished when it is cancelled.
        await page.route("**/slow.bin*", async (route) => {
            if (route.request().method() === "PUT") await new Promise((resolve) => setTimeout(resolve, 1500));
            await route.continue().catch(() => undefined);
        });
        await page.locator("input[type=file]").first().setInputFiles([{ name: "slow.bin", mimeType: "application/octet-stream", buffer: Buffer.alloc(17 * 1024 * 1024) }]);
        await page.getByRole("button", { name: "Cancel slow.bin" }).click();
        await expect(page.getByRole("region", { name: "Uploads" })).toHaveCount(0);
        await page.waitForTimeout(2000);
        await page.getByRole("button", { name: "Refresh" }).click();
        await expect(page.getByText("This container is empty")).toBeVisible();
    });

    test("shows, downloads and deletes a blob", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "data.json", '{"total":12.50,"big":9007199254740993}', { "Content-Type": "application/json" });
        await page.goto(`${server.url}/containers/${name}`);
        await row(page, "data.json").click();
        const panel = page.getByRole("complementary", { name: "Blob details" });
        await panel.getByRole("tab", { name: "Preview" }).click();
        // Long numbers must be shown as they are.
        await expect(panel.locator("pre")).toContainText("9007199254740993");
        await expect(panel.locator("pre")).toContainText("12.50");

        const [download] = await Promise.all([page.waitForEvent("download"), panel.getByRole("link", { name: "Download" }).click()]);
        expect(download.suggestedFilename()).toBe("data.json");
        expect(await readFile(await download.path(), "utf8")).toContain("9007199254740993");

        await panel.getByRole("tab", { name: "Snapshots" }).click();
        await panel.getByRole("button", { name: "Take snapshot" }).click();
        await expect(panel.getByRole("link", { name: "Download snapshot" })).toHaveCount(1);

        await panel.getByRole("button", { name: "Delete blob" }).click();
        await page.getByRole("dialog").getByRole("button", { name: "Delete blob" }).click();
        await expect(page.getByText("This container is empty")).toBeVisible();
        await expect(panel).toHaveCount(0);
    });

    test("never runs a stored page", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "page.html", "<script>document.title='owned'</script><h1>hi</h1>", { "Content-Type": "text/html" });
        await page.goto(`${server.url}/containers/${name}?blob=page.html`);
        await page.getByRole("tab", { name: "Preview" }).click();
        await expect(page.locator("pre")).toContainText("<script>");
        expect(await page.title()).not.toContain("owned");
    });

    test("edits metadata and tags and keeps the case of names", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "a.txt", "x", { "x-ms-meta-CreatedBy": "importer", "x-ms-tags": "team=billing" });
        await page.goto(`${server.url}/containers/${name}?blob=a.txt`);
        const panel = page.getByRole("complementary", { name: "Blob details" });
        await panel.getByRole("tab", { name: "Metadata" }).click();
        await panel.getByRole("button", { name: "Edit" }).click();
        const dialog = page.getByRole("dialog");
        const metadata = dialog.getByRole("textbox", { name: "Metadata" });
        // Node writes the names of headers in lower case, so only the name typed into the page shows whether its case is kept.
        const kept = (await metadata.inputValue()).split("=")[0]!;
        await metadata.fill(`${kept}=importer\nReviewedBy=Minh Đức`);
        await dialog.getByRole("button", { name: "Save" }).click();
        await expect(page.getByRole("alert")).toContainText("cannot be saved as metadata");
        await metadata.fill(`${kept}=importer\nReviewedBy=somebody`);
        await dialog.getByRole("textbox", { name: "Index tags" }).fill("team=billing\nyear=2026");
        await dialog.getByRole("button", { name: "Save" }).click();
        await expect(dialog).toHaveCount(0);
        await expect(panel.getByText("ReviewedBy", { exact: true })).toBeVisible();
        await expect(panel.getByText("2026", { exact: true })).toBeVisible();
    });

    test("does not save metadata over the change of someone else", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "a.txt", "x");
        await page.goto(`${server.url}/containers/${name}?blob=a.txt`);
        await page.getByRole("tab", { name: "Metadata" }).click();
        await page.getByRole("button", { name: "Edit" }).click();
        await server.putBlob(name, "a.txt", "changed", { "x-ms-meta-theirs": "1" });
        const dialog = page.getByRole("dialog");
        await dialog.getByRole("textbox", { name: "Metadata" }).fill("mine=1");
        // The page loads the blob again after the first try. That must not make the second one succeed.
        for (let attempt = 0; attempt < 2; attempt++) {
            const refused = page.waitForResponse((response) => response.url().includes("comp=metadata") && response.request().method() === "PUT");
            const reloaded = blobIsLoaded(page, "a.txt");
            await dialog.getByRole("button", { name: "Save" }).click();
            expect((await refused).status()).toBe(412);
            await expect(page.getByRole("alert")).toContainText("changed meanwhile");
            await reloaded;
            // The panel behind the dialog shows what was loaded.
            await expect(page.getByText("theirs", { exact: true })).toBeVisible();
        }
        const answer = await server.send("HEAD", `blob/${server.account}/${name}/a.txt`);
        expect(answer.headers.get("x-ms-meta-theirs")).toBe("1");
        expect(answer.headers.get("x-ms-meta-mine")).toBeNull();
    });

    test("does not save tags over the change of someone else", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "a.txt", "x", { "x-ms-tags": "team=billing" });
        const path = `blob/${server.account}/${name}/a.txt?comp=tags`;
        await page.goto(`${server.url}/containers/${name}?blob=a.txt`);
        await page.getByRole("tab", { name: "Metadata" }).click();
        await page.getByRole("button", { name: "Edit" }).click();
        const theirs = "<Tags><TagSet><Tag><Key>team</Key><Value>theirs</Value></Tag></TagSet></Tags>";
        await server.send("PUT", path, { "Content-Type": "application/xml" }, theirs);
        const dialog = page.getByRole("dialog");
        await dialog.getByRole("textbox", { name: "Metadata" }).fill("mine=1");
        await dialog.getByRole("textbox", { name: "Index tags" }).fill("team=mine");
        // Metadata is saved by the first try. The second one must go on from there and still refuse the tags.
        for (let attempt = 0; attempt < 2; attempt++) {
            const compared = page.waitForResponse((response) => response.url().includes("comp=tags") && response.request().method() === "GET");
            const reloaded = blobIsLoaded(page, "a.txt");
            await dialog.getByRole("button", { name: "Save" }).click();
            await compared;
            // Everything after the comparison: saving, if that is what happens, and loading the blob again.
            await reloaded;
            await page.waitForTimeout(500);
            await expect(page.getByRole("alert")).toContainText("changed meanwhile");
        }
        expect(await (await server.send("GET", path)).text()).toContain("theirs");
        expect((await server.send("HEAD", `blob/${server.account}/${name}/a.txt`)).headers.get("x-ms-meta-mine")).toBe("1");
    });

    test("tells apart names that look like encoded ones", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        const names = ["a%2Fb.txt", "a/b.txt", "report%20final.txt", "report final.txt", "in%20/x.txt", "in /x.txt"];
        for (const blob of names) await server.putBlob(name, blob, `content of ${blob}`);
        const panel = page.getByRole("complementary", { name: "Blob details" });
        for (const [folder, shown, blob] of [
            ["", "a%2Fb.txt", "a%2Fb.txt"],
            ["", "report%20final.txt", "report%20final.txt"],
            ["", "report final.txt", "report final.txt"],
            ["in%20", "x.txt", "in%20/x.txt"],
            ["in ", "x.txt", "in /x.txt"],
        ] as const) {
            await page.goto(`${server.url}/containers/${name}`);
            if (folder) await page.getByRole("row").getByText(folder, { exact: true }).click();
            await row(page, shown).click();
            await expect(panel.getByText(blob, { exact: true }).first()).toBeVisible();
            await page.getByRole("tab", { name: "Preview" }).click();
            await expect(page.locator("pre")).toHaveText(`content of ${blob}`);
        }
    });

    test("shows a picture", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "dot.gif", Buffer.from("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7", "base64"), { "Content-Type": "image/gif" });
        await page.goto(`${server.url}/containers/${name}?blob=dot.gif`);
        await page.getByRole("tab", { name: "Preview" }).click();
        const width = () => page.getByRole("img", { name: "Preview of dot.gif" }).evaluate((image) => (image as HTMLImageElement).naturalWidth);
        await expect.poll(width).toBe(1);
    });

    test("downloads every chosen blob", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        const names = Array.from({ length: 12 }, (_, index) => `file-${index + 10}.txt`);
        for (const blob of names) await server.putBlob(name, blob, blob);
        await page.goto(`${server.url}/containers/${name}`);
        const files: string[] = [];
        page.on("download", (download) => files.push(download.suggestedFilename()));
        await expect(page.getByText("12 shown")).toBeVisible();
        await page.getByRole("columnheader").first().locator("label").click();
        await page.getByRole("toolbar", { name: "Selected rows" }).getByRole("button", { name: "Download" }).click();
        await expect.poll(() => files.toSorted()).toEqual(names);
    });

    test("makes a SAS link with permissions ticked in any order", async ({ storage: page, server, request }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "a.txt", "x");
        await page.goto(`${server.url}/containers/${name}?details=1`);
        await page.getByRole("button", { name: "SAS link" }).click();
        const dialog = page.getByRole("dialog");
        for (const permission of ["List", "Read", "Delete", "Write", "Read"]) await dialog.getByText(permission, { exact: true }).click();
        await dialog.getByRole("button", { name: "Create link" }).click();
        const link = new URL(await dialog.getByRole("textbox", { name: "Link", exact: true }).inputValue());
        expect(link.searchParams.get("sp")).toBe("rwdl");
        expect((await request.get(`${link}&restype=container&comp=list`)).status()).toBe(200);
        link.pathname += "/a.txt";
        expect((await request.delete(link.href)).status()).toBe(202);
    });

    test("makes a SAS link that works without signing in", async ({ storage: page, server, request }) => {
        const name = await server.newContainer();
        const blob = "in/Hóa đơn #1.txt";
        await server.putBlob(name, blob, "through the link");
        await page.goto(`${server.url}/containers/${name}?path=in/&blob=${encodeURIComponent(blob)}`);
        await page.getByRole("button", { name: "SAS link" }).click();
        const dialog = page.getByRole("dialog");
        await dialog.getByRole("button", { name: "Create link" }).click();
        const link = await dialog.getByRole("textbox", { name: "Link", exact: true }).inputValue();
        expect(link).toContain(`${server.blobAddress}/`);
        const answer = await request.get(link);
        expect(answer.status()).toBe(200);
        expect(await answer.text()).toBe("through the link");
        expect((await request.delete(link)).status()).toBe(403);
    });

    test("deletes chosen blobs and folders, also names with dots", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        for (const blob of ["folder/a.txt", "folder/deep/b.txt", "folder/../keep.txt", "keep.txt", "go.txt"]) await server.putBlob(name, blob, blob);
        await page.goto(`${server.url}/containers/${name}`);
        for (const chosen of ["folder", "go.txt"]) await row(page, chosen).locator("label").click();
        await deleteSelected(page);
        await page.getByRole("dialog").getByRole("button", { name: "Delete 2 items" }).click();
        await expect(page.getByText("Deleted 4 blobs")).toBeVisible();
        await expect(page.getByText("1 shown")).toBeVisible();
        expect(await server.readBlob(name, "keep.txt")).toBe("keep.txt");
    });

    test("creates folders that stay when they are empty", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        // Both sort between the folder itself and what is in it.
        for (const blob of ["docs-old.txt", "docs.txt"]) await server.putBlob(name, blob, blob);
        const create = async (folder: string) => {
            await page.getByRole("button", { name: "New folder" }).click();
            await page.getByRole("dialog").getByRole("textbox", { name: "Name" }).fill(folder);
            await page.getByRole("dialog").getByRole("button", { name: "Create folder" }).click();
        };
        await page.goto(`${server.url}/containers/${name}`);
        await page.getByRole("button", { name: "New folder" }).click();
        await page.getByRole("dialog").getByRole("textbox", { name: "Name" }).fill("a/b");
        await expect(page.getByRole("dialog").getByRole("button", { name: "Create folder" })).toBeDisabled();
        await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();

        await create("docs");
        await expect(row(page, "docs")).toHaveCount(1);
        await create("docs");
        await expect(page.getByRole("dialog")).toContainText("A folder or blob with this name exists already");
        await page.getByRole("dialog").getByRole("button", { name: "Cancel" }).click();

        await row(page, "docs").click();
        await expect(page.getByText("This folder is empty")).toBeVisible();
        const inner = "Hóa đơn #1?%+";
        await create(inner);
        await row(page, inner).click();
        await expect(page.getByText("This folder is empty")).toBeVisible();
        await page.locator("input[type=file]").first().setInputFiles([{ name: "in.txt", mimeType: "text/plain", buffer: Buffer.from("inside") }]);
        await expect(row(page, "in.txt")).toBeVisible();
        expect(await server.readBlob(name, `docs/${inner}/in.txt`)).toBe("inside");

        await page.getByRole("navigation", { name: "Breadcrumb" }).getByRole("link", { name }).click();
        await expect(page.getByText("3 shown")).toBeVisible();
        await expect(row(page, "docs")).toHaveCount(1);
        await row(page, "docs").locator("label").click();
        await deleteSelected(page);
        await page.getByRole("dialog").getByRole("button", { name: "Delete 1 item" }).click();
        await expect(page.getByText("Deleted 3 items")).toBeVisible();
        await expect(page.getByText("2 shown")).toBeVisible();
    });

    test("keeps a blob that has the name of a deleted folder", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "same", "content");
        await server.putBlob(name, "same/in.txt", "x");
        await page.goto(`${server.url}/containers/${name}`);
        // Folders are above the blobs.
        await row(page, "same").first().locator("label").click();
        await deleteSelected(page);
        await page.getByRole("dialog").getByRole("button", { name: "Delete 1 item" }).click();
        await expect(page.getByText("Deleted 1 blob")).toBeVisible();
        await expect(page.getByText("1 shown")).toBeVisible();
        expect(await server.readBlob(name, "same")).toBe("content");
    });

    test("renames blobs and folders", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        const odd = "Hóa đơn #1?%+";
        await server.putBlob(name, "a.txt", "a");
        await server.putBlob(name, "taken.txt", "taken");
        await server.putBlob(name, "plain/in.txt", "plain");
        await server.send("PUT", `blob/${server.account}/${name}/made?resource=directory`);
        await server.putBlob(name, "made/deep/in.txt", "made");
        // Other tools create a folder like this.
        await server.send("PUT", `blob/${server.account}/${name}/marked`, { "x-ms-blob-type": "BlockBlob", "x-ms-meta-hdi_isfolder": "true" });
        await server.putBlob(name, "marked/in.txt", "marked");
        const dialog = page.getByRole("dialog", { name: /^Rename/ });
        const rename = async (from: string, to: string) => {
            await row(page, from).locator("label").click();
            await inSelection(page, "Rename");
            await expect(dialog.getByRole("textbox", { name: "Name" })).toHaveValue(from);
            await expect(dialog.getByRole("button", { name: "Rename" })).toBeDisabled();
            await dialog.getByRole("textbox", { name: "Name" }).fill(to);
            await dialog.getByRole("button", { name: "Rename" }).click();
        };

        await page.goto(`${server.url}/containers/${name}?blob=a.txt`);
        await rename("a.txt", odd);
        await expect(row(page, odd)).toHaveCount(1);
        await expect(row(page, "a.txt")).toHaveCount(0);
        // The open blob stays open under its new name.
        await expect(page.getByRole("heading", { name: odd })).toBeVisible();
        expect(await server.readBlob(name, odd)).toBe("a");

        for (const folder of ["plain", "made", "marked"]) {
            await rename(folder, `${folder} ${odd}`);
            await expect(row(page, `${folder} ${odd}`)).toHaveCount(1);
            await expect(row(page, folder)).toHaveCount(0);
        }
        expect(await server.readBlob(name, `plain ${odd}/in.txt`)).toBe("plain");
        expect(await server.readBlob(name, `made ${odd}/deep/in.txt`)).toBe("made");
        expect(await server.readBlob(name, `marked ${odd}/in.txt`)).toBe("marked");

        await rename(odd, "taken.txt");
        await expect(dialog).toContainText("A folder or blob with this name exists already");
        expect(await server.readBlob(name, "taken.txt")).toBe("taken");
        expect(await server.readBlob(name, odd)).toBe("a");
    });

    test("moves blobs and folders, also to another container", async ({ storage: page, server }) => {
        const [name, other] = [await server.newContainer(), await server.newContainer()];
        for (const blob of ["a.txt", "docs/in.txt", "target/b.txt", "both.txt", "target/both.txt"]) await server.putBlob(name, blob, blob);
        await server.putBlob(other, "far away/x.txt", "x");
        const dialog = page.getByRole("dialog", { name: /^Move/ });
        const choose = async (...names: string[]) => {
            for (const one of names) await row(page, one).locator("label").click();
            await inSelection(page, "Move");
            await expect(dialog.getByRole("button", { name: "Move here" })).toBeDisabled();
        };
        await page.goto(`${server.url}/containers/${name}`);

        await choose("a.txt", "docs", "both.txt");
        // Not into itself.
        await expect(dialog.getByRole("button", { name: "target" })).toBeVisible();
        await expect(dialog.getByRole("button", { name: "docs" })).toHaveCount(0);
        await dialog.getByRole("button", { name: "target" }).click();
        await dialog.getByRole("button", { name: "Move here" }).click();
        await expect(page.getByText("Moved 2 items")).toBeVisible();
        await expect(page.getByText("1 item left")).toBeVisible();
        expect(await server.readBlob(name, "both.txt")).toBe("both.txt");
        expect(await server.readBlob(name, "target/both.txt")).toBe("target/both.txt");
        expect(await server.readBlob(name, "target/a.txt")).toBe("a.txt");
        expect(await server.readBlob(name, "target/docs/in.txt")).toBe("docs/in.txt");

        await choose("target");
        await dialog.getByRole("navigation", { name: "Move to" }).getByRole("button", { name: "Containers" }).click();
        await dialog.getByRole("button", { name: other }).click();
        await dialog.getByRole("button", { name: "far away" }).click();
        await expect(dialog.getByText("No folders in here.")).toBeVisible();
        await dialog.getByRole("button", { name: "Move here" }).click();
        await expect(row(page, "target")).toHaveCount(0);
        expect(await server.readBlob(other, "far away/target/docs/in.txt")).toBe("docs/in.txt");
        await page.goto(`${server.url}/containers/${other}?path=far+away%2F`);
        await expect(row(page, "target")).toHaveCount(1);
    });

    test("renames and moves what a search found in another folder", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        for (const blob of ["docs/in.txt", "docs/other.txt", "top.txt"]) await server.putBlob(name, blob, blob);
        const search = page.getByRole("textbox", { name: "Find by start of name" });
        const dialog = page.getByRole("dialog");
        await page.goto(`${server.url}/containers/${name}`);
        await search.fill("docs/in");
        await row(page, "in.txt").locator("label").click();
        await inSelection(page, "Rename");
        await dialog.getByRole("textbox", { name: "Name" }).fill("new.txt");
        await dialog.getByRole("button", { name: "Rename" }).click();
        // The page goes to the folder where the blob is.
        await expect(row(page, "new.txt")).toHaveCount(1);
        await expect(row(page, "other.txt")).toHaveCount(1);
        expect(await server.readBlob(name, "docs/new.txt")).toBe("docs/in.txt");

        await page.goto(`${server.url}/containers/${name}`);
        await search.fill("docs/new");
        await row(page, "new.txt").locator("label").click();
        await inSelection(page, "Move");
        const place = dialog.getByRole("navigation", { name: "Move to" });
        await expect(place.getByText("docs", { exact: true })).toHaveAttribute("aria-current", "location");
        await place.getByRole("button", { name }).click();
        await dialog.getByRole("button", { name: "Move here" }).click();
        await expect(page.getByText("Moved 1 item")).toBeVisible();
        expect(await server.readBlob(name, "new.txt")).toBe("docs/in.txt");
    });

    test("does not take a blob for the folder with the same name", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "same", "content");
        await server.putBlob(name, "same/in.txt", "x");
        await page.goto(`${server.url}/containers/${name}`);
        // Folders are above the blobs.
        await row(page, "same").first().locator("label").click();
        await inSelection(page, "Rename");
        const dialog = page.getByRole("dialog", { name: "Rename folder" });
        await dialog.getByRole("textbox", { name: "Name" }).fill("new");
        await dialog.getByRole("button", { name: "Rename" }).click();
        await expect(dialog).toContainText("A folder and a blob cannot have the same name");
        expect(await server.readBlob(name, "same")).toBe("content");
        expect(await server.readBlob(name, "same/in.txt")).toBe("x");
    });

    test("goes on with the others when one cannot be deleted", async ({ storage: page, server }) => {
        const name = await server.newContainer();
        await server.putBlob(name, "free.txt", "1");
        await server.putBlob(name, "held.txt", "2");
        await server.send("PUT", `blob/${server.account}/${name}/held.txt?comp=lease`, { "x-ms-lease-action": "acquire", "x-ms-lease-duration": "-1" });
        await page.goto(`${server.url}/containers/${name}`);
        await expect(row(page, "held.txt")).toContainText("Leased");
        await page.getByRole("columnheader").first().locator("label").click();
        await deleteSelected(page);
        await page.getByRole("dialog").getByRole("button", { name: "Delete 2 items" }).click();
        await expect(page.getByText("Deleted 1 blob")).toBeVisible();
        await expect(page.getByText(/held\.txt: An app holds a lease/)).toBeVisible();
        await expect(row(page, "held.txt")).toBeVisible();
    });
});

test("queue messages can be added, read and cleared without taking them", async ({ storage: page, server }) => {
    const name = await server.newQueue();
    await server.addMessage(name, Buffer.from("xin chào các bạn").toString("base64"));
    await page.goto(`${server.url}/queues/${name}`);
    await page.getByRole("button", { name: "Add message" }).click();
    const dialog = page.getByRole("dialog");
    const text = '<order id="1">&amp;</order>';
    await dialog.getByRole("textbox", { name: "Message" }).fill(text);
    await dialog.getByRole("button", { name: "Add message" }).click();
    await expect(row(page, text)).toBeVisible();

    await page.getByRole("row").nth(1).click();
    await expect(page.getByRole("complementary", { name: "Message details" })).toContainText("xin chào các bạn");
    const count = async () => (await server.send("GET", `queue/${server.account}/${name}?comp=metadata`)).headers.get("x-ms-approximate-messages-count");
    expect(await count()).toBe("2");

    await page.getByRole("button", { name: "Clear queue" }).click();
    await dialog.getByRole("button", { name: "Clear queue" }).click();
    await expect(page.getByText("No messages waiting")).toBeVisible();
    expect(await count()).toBe("0");
});

test.describe("tables", () => {
    const entity = {
        PartitionKey: "VN",
        RowKey: "it's 1",
        Whole: 3,
        Paid: true,
        "Total@odata.type": "Edm.Double",
        Total: "3",
        "Big@odata.type": "Edm.Int64",
        Big: "9007199254740993",
        "When@odata.type": "Edm.DateTime",
        When: "2026-12-25T01:02:03.1234567Z",
        "Data@odata.type": "Edm.Binary",
        Data: "AAEC",
        Note: "old",
    };

    test("saves one change and leaves every other type alone", async ({ storage: page, server }) => {
        const name = await server.newTable();
        await server.addEntity(name, entity);
        await page.goto(`${server.url}/tables/${name}`);
        await row(page, "it's 1").click();
        const dialog = page.getByRole("dialog");
        const value = (property: string) => dialog.getByRole("group", { name: property, exact: true }).getByRole("textbox", { name: "Value" });
        await value("Whole").fill("3.5");
        await dialog.getByRole("button", { name: "Save" }).click();
        await expect(page.getByRole("alert")).toContainText('"3.5" is not a valid Int32');
        await value("Whole").fill("4");
        await value("Note").fill("Hóa đơn");
        await dialog.getByRole("button", { name: "Save" }).click();
        await expect(dialog).toHaveCount(0);

        const saved = await server.readEntity(name, "VN", "it's 1");
        expect(JSON.parse(saved)).toMatchObject({ Whole: 4, Paid: true, Big: "9007199254740993", When: "2026-12-25T01:02:03.1234567Z", Data: "AAEC", Note: "Hóa đơn" });
        expect(saved).toMatch(/"Total":3\.0/);
        expect(saved).toContain('"Big@odata.type":"Edm.Int64"');
        expect(saved).toContain('"Data@odata.type":"Edm.Binary"');
    });

    test("keeps the lines of a text", async ({ storage: page, server }) => {
        const name = await server.newTable();
        await server.addEntity(name, { PartitionKey: "p", RowKey: "r", Unix: "one\ntwo", Windows: "one\r\ntwo", Untouched: "one\r\ntwo" });
        await page.goto(`${server.url}/tables/${name}`);
        await page.getByRole("row").nth(1).click();
        const dialog = page.getByRole("dialog");
        const value = (property: string) => dialog.getByRole("group", { name: property, exact: true }).getByRole("textbox", { name: "Value" });
        await expect(value("Unix")).toHaveValue("one\ntwo");
        for (const property of ["Unix", "Windows"]) await value(property).fill("one\ntwo!");
        await dialog.getByRole("button", { name: "Save" }).click();
        await expect(dialog).toHaveCount(0);
        const saved: unknown = JSON.parse(await server.readEntity(name, "p", "r"));
        expect(saved).toMatchObject({ Unix: "one\ntwo!", Windows: "one\r\ntwo!", Untouched: "one\r\ntwo" });
    });

    test("adds, filters and deletes entities", async ({ storage: page, server }) => {
        const name = await server.newTable();
        await page.goto(`${server.url}/tables/${name}`);
        await page.getByRole("main").getByRole("button", { name: "Add entity" }).first().click();
        const dialog = page.getByRole("dialog");
        await dialog.getByLabel("PartitionKey").fill("VN");
        await dialog.getByLabel("RowKey").fill("new");
        await dialog.getByRole("button", { name: "Add property" }).click();
        await dialog.getByLabel("Property name").fill("Total");
        await dialog.getByRole("button", { name: /Type/ }).click();
        await page.getByRole("option", { name: "Double" }).click();
        await dialog.getByRole("textbox", { name: "Value" }).fill("150");
        await dialog.getByRole("button", { name: "Add entity" }).click();
        await expect(row(page, "new")).toBeVisible();
        expect(await server.readEntity(name, "VN", "new")).toMatch(/"Total":150\.0/);

        const filter = page.getByRole("textbox", { name: "Filter" });
        const apply = async (text: string) => {
            await filter.fill(text);
            await filter.press("Enter");
        };
        await apply("Total gt 200");
        await expect(page.getByText("No entity matches this filter")).toBeVisible();
        await apply("Total ??");
        await expect(page.getByText("The server refused this")).toBeVisible();
        await apply("Total gt 100");
        await row(page, "new").locator("label").click();
        await deleteSelected(page);
        await page.getByRole("dialog").getByRole("button", { name: "Delete 1 entity" }).click();
        await expect(page.getByText("Deleted 1 entity")).toBeVisible();
    });

    test("does not overwrite the change of someone else", async ({ storage: page, server }) => {
        const name = await server.newTable();
        await server.addEntity(name, { PartitionKey: "p", RowKey: "r", Note: "first" });
        await page.goto(`${server.url}/tables/${name}`);
        await row(page, "first").click();
        const path = `table/${server.account}/${name}(PartitionKey='p',RowKey='r')`;
        await server.send("PUT", path, { "Content-Type": "application/json", "If-Match": "*" }, JSON.stringify({ PartitionKey: "p", RowKey: "r", Note: "theirs" }));
        const dialog = page.getByRole("dialog");
        await dialog.getByRole("textbox", { name: "Value" }).fill("mine");
        await dialog.getByRole("button", { name: "Save" }).click();
        await expect(page.getByRole("alert")).toContainText("changed meanwhile");
        expect(await server.readEntity(name, "p", "r")).toContain("theirs");
    });

    test("loads entities in pages", async ({ storage: page, server }) => {
        const name = await server.newTable();
        for (let index = 0; index < 120; index++) await server.addEntity(name, { PartitionKey: "p", RowKey: String(index).padStart(4, "0") });
        await page.goto(`${server.url}/tables/${name}`);
        await expect(page.getByText("100 shown, there are more")).toBeVisible();
        await page.getByRole("button", { name: "Load more" }).click();
        await expect(page.getByText("120 shown")).toBeVisible();
    });
});

test("finds everything with the keyboard", async ({ storage: page, server }) => {
    const name = await server.newQueue();
    await page.reload();
    await expect(page.getByRole("link", { name: /All \d+ queue/ })).toBeVisible();
    await page.keyboard.press("ControlOrMeta+k");
    await expect(page.getByRole("dialog", { name: "Search" })).toBeVisible();
    await page.keyboard.type(name);
    await expect(page.getByRole("menuitem", { name })).toBeVisible();
    await page.keyboard.press("ArrowDown");
    await page.keyboard.press("Enter");
    await expect(page.getByRole("heading", { name, level: 1 })).toBeVisible();
});

test("works on a narrow screen", async ({ storage: page, server }) => {
    const name = await server.newContainer();
    await server.putBlob(name, "a.txt", "x");
    await page.setViewportSize({ width: 390, height: 800 });
    await page.goto(`${server.url}/containers/${name}?blob=a.txt`);
    const dialog = page.getByRole("dialog");
    await expect(dialog.getByText("text/plain")).toBeVisible();
    await dialog.getByRole("button", { name: "Close" }).click();
    await expect(dialog).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Upload", exact: true })).toBeInViewport({ ratio: 1 });
    await page.getByRole("button", { name: "Open navigation" }).click();
    await dialog.getByRole("link", { name: "Connection" }).click();
    await expect(page.getByRole("heading", { name: "Connection", level: 1 })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test("the theme can be changed in two places", async ({ storage: page, server }) => {
    const dark = () => page.evaluate(() => document.documentElement.classList.contains("dark-mode"));
    const before = await dark();
    const other = before ? "light" : "dark";
    await page.keyboard.press("ControlOrMeta+K");
    await page.getByRole("menuitem", { name: `Switch to ${other} theme` }).click();
    await expect.poll(dark).toBe(!before);
    await page.getByRole("button", { name: server.account }).click();
    await page.getByRole("menuitem", { name: /theme/i }).click();
    await expect.poll(dark).toBe(before);
});
