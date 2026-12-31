import { randomUUID } from "node:crypto";
import { BlobServiceClient } from "@azure/storage-blob";
import type { Browser, Page } from "@playwright/test";
import { inSelection, row } from "./rows";
import { expect, type StorageServer, test } from "./server";

const newName = (start: string) => start + randomUUID().replaceAll("-", "").slice(0, 8);
const password = "a password of my own";
const button = (page: Page, name: string | RegExp) => page.getByRole("button", { name, exact: true });
const heading = (page: Page, name: string) => page.getByRole("heading", { name, level: 1, exact: true });
const json = { "Content-Type": "application/json" };

interface Access {
    store?: string;
    service: "blob" | "queue" | "table" | "file" | null;
    name: string;
    role: "Reader" | "Writer" | "Manager";
}

const allow = (server: StorageServer, user: string, access: Access) =>
    server.send("POST", `users/${user}/permissions`, json, JSON.stringify({ store: server.account, ...access }));

/** Somebody who has chosen a password already. */
async function newPerson(server: StorageServer, ...permissions: Access[]): Promise<string> {
    const name = newName("p");
    const first = "chosen by an admin";
    await server.send("POST", "users", json, JSON.stringify({ name, isApp: false, isAdmin: false, password: first }));
    for (const access of permissions) await allow(server, name, access);
    const post = (path: string, body: unknown, cookie = "") =>
        fetch(`${server.url}/api/${path}`, { method: "POST", headers: { ...json, Origin: new URL(server.url).origin, Cookie: cookie }, body: JSON.stringify(body) });
    const session = await post("session", { user: name, password: first });
    expect((await post("me/password", { current: first, password }, session.headers.get("set-cookie")!.split(";")[0])).ok).toBe(true);
    return name;
}

async function fillSignIn(page: Page, name: string, text: string): Promise<void> {
    await page.getByRole("tab", { name: "Name and password" }).click();
    await page.getByRole("textbox", { name: "Name", exact: true }).fill(name);
    await page.getByRole("textbox", { name: "Password", exact: true }).fill(text);
    await button(page, "Sign in").click();
}

/** The page of somebody, next to the one of the admin. */
async function openAs(browser: Browser, server: StorageServer, name: string): Promise<Page> {
    const page = await (await browser.newContext()).newPage();
    await page.goto(server.url);
    await fillSignIn(page, name, password);
    await expect(button(page, "Sign out")).toBeVisible();
    return page;
}

test("an admin creates a user, who chooses a password and sees only what was given", async ({ storage: page, server, browser }) => {
    const [open, hidden] = [await server.newContainer(), await server.newContainer()];
    await server.putBlob(open, "a.txt", "for everyone");
    const name = newName("p");
    await page.getByRole("link", { name: "Users and apps" }).click();
    await button(page, "New user").click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("textbox", { name: "Name", exact: true }).fill(name);
    await dialog.getByLabel("First password").fill("too short");
    await expect(button(page, "Create user")).toBeDisabled();
    await dialog.getByLabel("First password").fill("long enough now");
    await button(page, "Create user").click();
    await expect(page.getByText("No access yet.")).toBeVisible();

    await button(page, "Add access").click();
    // It suggests what exists, so it is not a plain text box.
    await dialog.getByRole("combobox", { name: "Name", exact: true }).fill(open);
    await expect(dialog.getByText(`Covers now: ${open}.`)).toBeVisible();
    await dialog.getByRole("button", { name: "Add access" }).click();
    await expect(page.getByRole("table", { name: "Access" }).getByText(`Containers / ${open}`)).toBeVisible();

    const theirs = await (await browser.newContext()).newPage();
    await theirs.goto(server.url);
    await fillSignIn(theirs, name, "not the password");
    await expect(theirs.getByText(/wrong/i)).toBeVisible();
    await fillSignIn(theirs, name, "long enough now");
    await expect(heading(theirs, "Choose your own password")).toBeVisible();
    await theirs.getByLabel("Current password").fill("long enough now");
    await theirs.getByRole("textbox", { name: "New password", exact: true }).fill(password);
    await theirs.getByLabel("New password again").fill(password);
    await button(theirs, "Save password").click();

    await expect(heading(theirs, "Containers")).toBeVisible();
    await expect(row(theirs, open).getByText("Reader")).toBeVisible();
    await expect(theirs.getByText(hidden)).toHaveCount(0);
    await expect(button(theirs, "New container")).toHaveCount(0);
    await expect(theirs.getByRole("region", { name: "Administration" })).toHaveCount(0);
    await theirs.goto(`${server.url}/users`);
    await expect(heading(theirs, "Containers")).toBeVisible();
});

test("a reader can look and download, a writer can change", async ({ server, browser }) => {
    const [read, write] = [await server.newContainer(), await server.newContainer()];
    for (const container of [read, write]) await server.putBlob(container, "a.txt", "text");
    const [queue, table, share] = [await server.newQueue(), await server.newTable(), await server.newShare()];
    await server.addMessage(queue, "hello");
    await server.addEntity(table, { PartitionKey: "p", RowKey: "r", Text: "value" });
    await server.putFile(share, "f.txt", "text");
    const name = await newPerson(
        server,
        { service: "blob", name: read, role: "Reader" },
        { service: "blob", name: write, role: "Writer" },
        { service: "queue", name: queue, role: "Reader" },
        { service: "table", name: table, role: "Reader" },
        { service: "file", name: share, role: "Reader" },
    );
    const page = await openAs(browser, server, name);

    for (const [address, file] of [
        [`containers/${read}`, "a.txt"],
        [`shares/${share}`, "f.txt"],
    ] as const) {
        await page.goto(`${server.url}/${address}`);
        await expect(row(page, file)).toBeVisible();
        await expect(button(page, "Upload")).toHaveCount(0);
        await expect(button(page, "New folder")).toHaveCount(0);
        await row(page, file).locator("label").click();
        const bar = page.getByRole("toolbar", { name: "Selected rows" });
        await expect(bar).toBeVisible();
        await expect(bar.getByRole("button", { name: /Delete|Move|Rename/ })).toHaveCount(0);
    }
    await page.goto(`${server.url}/containers/${read}?blob=a.txt`);
    const details = page.getByRole("complementary", { name: "Blob details" });
    await expect(details.getByRole("link", { name: "Download" })).toBeVisible();
    await expect(details.getByRole("button", { name: /Delete|Edit|snapshot/ })).toHaveCount(0);

    await page.goto(`${server.url}/queues/${queue}`);
    await expect(page.getByText("hello").first()).toBeVisible();
    await expect(page.getByRole("button", { name: /Clear queue|Add message/ })).toHaveCount(0);
    await page.goto(`${server.url}/tables/${table}`);
    await row(page, "value").click();
    await expect(page.getByRole("dialog").getByText("value")).toBeVisible();
    await expect(page.getByRole("dialog").getByRole("textbox")).toHaveCount(0);

    await page.goto(`${server.url}/containers/${write}`);
    await page.locator("input[type=file]").first().setInputFiles({ name: "mine.txt", mimeType: "text/plain", buffer: Buffer.from("mine") });
    await expect(row(page, "mine.txt")).toBeVisible();
    await row(page, "a.txt").locator("label").click();
    await inSelection(page, "Delete");
    await button(page, "Delete 1 item").click();
    await expect(row(page, "a.txt")).toHaveCount(0);
    expect(await server.readBlob(write, "mine.txt")).toBe("mine");
});

test("a manager creates only names that the role covers", async ({ server, browser }) => {
    const start = newName("m");
    const name = await newPerson(server, { service: "blob", name: `${start}-*`, role: "Manager" });
    const page = await openAs(browser, server, name);
    await page.getByRole("main").getByRole("button", { name: "New container" }).first().click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("textbox", { name: "Name", exact: true }).fill("another-name");
    await expect(dialog.getByText("Your role does not cover this name.")).toBeVisible();
    await expect(button(page, "Create container")).toBeDisabled();
    await dialog.getByRole("textbox", { name: "Name", exact: true }).fill(`${start}-one`);
    await button(page, "Create container").click();
    await expect(page.getByText("This container is empty")).toBeVisible();
    await page.goto(`${server.url}/containers`);
    await row(page, `${start}-one`).locator("label").click();
    await inSelection(page, "Delete");
    await page.getByRole("dialog").getByRole("textbox").fill(`${start}-one`);
    await page.getByRole("dialog").getByRole("button", { name: /Delete/ }).click();
    await expect(page.getByText("No containers yet")).toBeVisible();
});

test("an app gets a key that is shown once and can be revoked", async ({ storage: page, server }) => {
    const start = newName("c");
    await server.send("PUT", `blob/${server.account}/${start}-files?restype=container`);
    await server.putBlob(`${start}-files`, "a.txt", "text");
    const [app, key] = [newName("a"), newName("k")];
    await page.goto(`${server.url}/users`);
    await button(page, "New app").click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("textbox", { name: "Name", exact: true }).fill(app);
    await button(page, "Create app").click();
    await expect(button(page, "New key")).toBeDisabled();

    await button(page, "Add access").click();
    await dialog.getByRole("button", { name: /Which/ }).click();
    await page.getByRole("option", { name: "Names that start with" }).click();
    await dialog.getByLabel("Start of the names").fill(`${start}-`);
    await expect(dialog.getByText(`Covers now: ${start}-files.`)).toBeVisible();
    await dialog.getByText("Writer", { exact: true }).click();
    await dialog.getByRole("button", { name: "Add access" }).click();
    await expect(page.getByText(`Containers that start with ${start}-`)).toBeVisible();

    await button(page, "New key").click();
    await dialog.getByRole("textbox", { name: "Name", exact: true }).fill(key);
    await button(page, "Create key").click();
    await expect(dialog.getByText("The key is shown only once.")).toBeVisible();
    const text = await dialog.getByRole("textbox", { name: "connection string", exact: true }).inputValue();
    expect(text).toContain(`AccountName=${key};`);
    await page.keyboard.press("Escape");
    await expect(dialog.getByText("The key is shown only once.")).toBeVisible();
    // An SDK loses the path of an address with a name instead of an IP address.
    const client = BlobServiceClient.fromConnectionString(text.replaceAll("localhost", "127.0.0.1"));
    if (!server.byPath) {
        const names: string[] = [];
        for await (const container of client.listContainers()) names.push(container.name);
        expect(names).toEqual([`${start}-files`]);
        await client.getContainerClient(`${start}-files`).getBlockBlobClient("b.txt").upload("text", 4);
    }
    await button(page, "Close").last().click();
    await page.reload();
    await expect(page.getByRole("table", { name: "Keys" }).getByText(key)).toBeVisible();
    await expect(page.getByText(/AccountKey=/)).toHaveCount(0);

    await button(page, `Revoke ${key}`).click();
    await dialog.getByRole("textbox").fill(key);
    await button(page, "Revoke key").click();
    await expect(page.getByText("No keys yet.")).toBeVisible();
    if (!server.byPath) await expect(client.getContainerClient(`${start}-files`).exists()).rejects.toMatchObject({ statusCode: 403 });
});

test("changes of an admin count at once in a page that is open", async ({ storage: page, server, browser }) => {
    const [first, second] = [await server.newContainer(), await server.newContainer()];
    const name = await newPerson(server, { service: "blob", name: first, role: "Writer" }, { service: "blob", name: second, role: "Reader" });
    const theirs = await openAs(browser, server, name);
    await theirs.goto(`${server.url}/containers/${first}`);
    await expect(button(theirs, "Upload").first()).toBeVisible();

    await page.goto(`${server.url}/users/${name}`);
    await button(page, `Change Containers / ${first}`).click();
    await page.getByRole("dialog").getByText("Reader", { exact: true }).click();
    await button(page, "Save role").click();
    await expect(page.getByRole("table", { name: "Access" }).getByText("Writer", { exact: true })).toHaveCount(0);
    await button(theirs, "New folder").click();
    await theirs.getByRole("dialog").getByRole("textbox").fill("docs");
    await theirs.getByRole("dialog").getByRole("button", { name: "Create folder" }).click();
    await expect(theirs.getByRole("dialog").getByRole("alert")).toBeVisible();
    await button(theirs, "Cancel").click();
    await expect(button(theirs, "Upload")).toHaveCount(0);

    await button(page, `Remove Containers / ${first}`).click();
    await button(page, "Remove access").click();
    await expect(page.getByText(`Containers / ${first}`, { exact: true })).toHaveCount(0);
    await theirs.goto(`${server.url}/containers`);
    await expect(row(theirs, second)).toBeVisible();
    await expect(row(theirs, first)).toHaveCount(0);

    await button(page, "Turn off").click();
    await expect(page.getByText("Turned off.", { exact: true })).toBeVisible();
    await button(theirs, "Refresh").click();
    await expect(heading(theirs, "Sign in to storage")).toBeVisible();
    await fillSignIn(theirs, name, password);
    await expect(theirs.getByRole("tabpanel").getByRole("textbox", { name: "Password", exact: true })).toHaveAttribute("aria-invalid", "true");

    await button(page, "Delete").click();
    await page.getByRole("dialog").getByRole("textbox").fill(name);
    await button(page, "Delete user").click();
    await expect(heading(page, "Users and apps")).toBeVisible();
    await expect(row(page, name)).toHaveCount(0);
});

test("somebody without access is told so, and can change the password", async ({ server, browser }) => {
    const name = await newPerson(server);
    const page = await openAs(browser, server, name);
    await expect(heading(page, "My access and keys")).toBeVisible();
    await expect(page.getByText("You have no access yet.")).toBeVisible();
    await button(page, "Change password").click();
    const dialog = page.getByRole("dialog");
    const change = async (current: string) => {
        await dialog.getByLabel("Current password").fill(current);
        await dialog.getByRole("textbox", { name: "New password", exact: true }).fill("another password");
        await dialog.getByLabel("New password again").fill("another password");
        await button(page, "Save password").click();
    };
    await change("not the current one");
    await expect(dialog.getByRole("alert")).toContainText("The current password is wrong.");
    await change(password);
    await expect(dialog).toHaveCount(0);
    await page.reload();
    await expect(heading(page, "My access and keys")).toBeVisible();
    await button(page, "Sign out").click();
    await fillSignIn(page, name, "another password");
    await expect(heading(page, "My access and keys")).toBeVisible();
});

test("a window never acts for somebody who has signed in elsewhere", async ({ server, browser }) => {
    const start = newName("w");
    const name = await newPerson(
        server,
        { service: "blob", name: `${start}*`, role: "Manager" },
        { service: "queue", name: `${start}*`, role: "Manager" },
        { service: "file", name: `${start}*`, role: "Manager" },
        { service: "table", name: `${start}*`, role: "Manager" },
    );
    const page = await openAs(browser, server, name);
    const create = async (kind: string, one: string, called: string) => {
        await page.goto(`${server.url}/${kind}`);
        await page.getByRole("main").getByRole("button", { name: `New ${one}` }).first().click();
        await page.getByRole("dialog").getByRole("textbox", { name: "Name", exact: true }).fill(called);
        return () => button(page, `Create ${one}`).click();
    };
    const signInElsewhere = async (data: unknown) => {
        // Without the page, so that no window can tell the others.
        const response = await page.request.post(`${server.url}/api/session`, { data, headers: { Origin: new URL(server.url).origin } });
        expect(response.ok()).toBe(true);
    };

    for (const [kind, one, service] of [
        ["containers", "container", "blob"],
        ["queues", "queue", "queue"],
        ["tables", "table", "table"],
        ["shares", "file share", "file"],
    ] as const) {
        await signInElsewhere({ user: name, password });
        const send = await create(kind, one, `${start}${service}`);
        await signInElsewhere({ key: server.key });
        await send();
        // The account key could do it, but the person at this window is somebody else. It shows who that is now.
        await expect(page.getByRole("region", { name: "Administration" })).toBeVisible();
        await expect(page.getByRole("dialog")).toHaveCount(0);
        await page.goto(`${server.url}/${kind}`);
        await expect(button(page, "Refresh")).toBeEnabled();
        await expect(page.getByText(`${start}${service}`)).toHaveCount(0);
    }

    // With the page the other windows know it at once.
    const second = await page.context().newPage();
    await second.goto(server.url);
    await button(second, "Sign out").click();
    await expect(heading(page, "Sign in to storage")).toBeVisible();
    await fillSignIn(second, name, password);
    await expect(page.getByText(name, { exact: true })).toBeVisible();
});

test("uploads go on while somebody changes the password, and other sessions end", async ({ server, browser }) => {
    const container = await server.newContainer();
    const name = await newPerson(server, { service: "blob", name: container, role: "Writer" });
    const [page, elsewhere] = [await openAs(browser, server, name), await openAs(browser, server, name)];
    await page.goto(`${server.url}/containers/${container}`);
    let release = () => {};
    const isReleased = new Promise<void>((resolve) => (release = resolve));
    await page.route("**/slow.bin*", async (route) => {
        await isReleased;
        await route.continue();
    });
    await page.locator("input[type=file]").first().setInputFiles([{ name: "slow.bin", mimeType: "application/octet-stream", buffer: Buffer.alloc(9 * 1024 * 1024) }]);
    const tray = page.getByRole("region", { name: "Uploads" });
    await expect(tray.getByText(`to ${container}`)).toBeVisible();
    await page.getByRole("link", { name: "My access and keys" }).click();
    await button(page, "Change password").click();
    const dialog = page.getByRole("dialog");
    await dialog.getByLabel("Current password").fill(password);
    await dialog.getByRole("textbox", { name: "New password", exact: true }).fill("another password");
    await dialog.getByLabel("New password again").fill("another password");
    await button(page, "Save password").click();
    await expect(dialog).toHaveCount(0);
    await expect(tray.getByText("slow.bin")).toBeVisible();
    release();
    await expect(page.getByText("Uploaded slow.bin")).toBeVisible();
    await button(elsewhere, "Refresh").click();
    await expect(heading(elsewhere, "Sign in to storage")).toBeVisible();
});

test("a store keeps its data apart, and an address leads back to it", async ({ storage: page, server }) => {
    const store = newName("s");
    const name = await server.newContainer();
    await server.putBlob(name, "main.txt", "main");
    await page.getByRole("link", { name: "Stores" }).click();
    await button(page, "New store").click();
    await page.getByRole("dialog").getByRole("textbox", { name: "Name", exact: true }).fill(store);
    await button(page, "Create store").click();
    await row(page, store).click();
    await expect(page).toHaveURL(new RegExp(`/store/${store}/containers$`));
    await expect(page.getByText("No containers yet")).toBeVisible();

    await server.send("PUT", `blob/${store}/${name}?restype=container`);
    await server.send("PUT", `blob/${store}/${name}/other.txt`, { "x-ms-blob-type": "BlockBlob" }, "other");
    await button(page, "Refresh").click();
    await row(page, name).click();
    await expect(row(page, "other.txt")).toBeVisible();
    await expect(row(page, "main.txt")).toHaveCount(0);
    await page.reload();
    await expect(row(page, "other.txt")).toBeVisible();

    await button(page, `Store ${store}`).click();
    await page.getByRole("menuitemradio", { name: server.account }).click();
    await expect(page).toHaveURL(`${server.url}/containers`);
    await page.goto(`${server.url}/containers/${name}`);
    await expect(row(page, "main.txt")).toBeVisible();
    await page.goBack();
    await page.goBack();
    await expect(row(page, "other.txt")).toBeVisible();

    await page.goto(`${server.url}/stores`);
    await expect(button(page, `Delete ${store}`)).toHaveCount(0);
    await server.send("DELETE", `blob/${store}/${name}?restype=container`);
    await button(page, "Refresh").click();
    await button(page, `Delete ${store}`).click();
    await page.getByRole("dialog").getByRole("textbox").fill(store);
    await button(page, "Delete store").click();
    await expect(row(page, store)).toHaveCount(0);
});

test("an admin sees who has access to a container", async ({ storage: page, server }) => {
    const container = await server.newContainer();
    const [reader, other] = [await newPerson(server, { service: "blob", name: container, role: "Reader" }), await newPerson(server, { service: "queue", name: "*", role: "Manager" })];
    await page.goto(`${server.url}/containers`);
    await row(page, container).locator("label").click();
    await inSelection(page, "Who has access");
    const list = page.getByRole("dialog").getByRole("list", { name: "Users and apps" });
    await expect(list.getByRole("listitem").filter({ hasText: reader }).getByText("Reader")).toBeVisible();
    await expect(list.getByText(other)).toHaveCount(0);
    await list.getByRole("link", { name: reader }).click();
    await expect(page).toHaveURL(`${server.url}/users/${reader}`);
});
