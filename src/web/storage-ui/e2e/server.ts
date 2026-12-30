import { type ChildProcess, spawn } from "node:child_process";
import { randomBytes, randomUUID } from "node:crypto";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { test as base, expect, type Page } from "@playwright/test";
import { takePorts } from "./ports";

const program = fileURLToPath(new URL("../../../services/FileBlobEmulator/bin/Debug/net10.0/FileBlobEmulator.dll", import.meta.url));

const account = "testaccount";

/** A real server with its own empty storage. */
export class StorageServer {
    readonly account = account;
    readonly key = randomBytes(64).toString("base64");
    /** Where the page is. */
    url = "";
    /** Where others reach the blobs, without the account. */
    blobAddress = "";
    /** For programs. An SDK loses the account when the address has a name instead of an IP address. */
    connectionString = "";
    /** The page is used through a gateway that has only one host name. */
    byPath = false;
    private process?: ChildProcess;
    private directory = "";
    private cookie = "";
    private environment: NodeJS.ProcessEnv = {};

    /**
     * @param settings Variables besides the ports, the account and the directory. With GATEWAY_ROUTING=path, here or for
     * the whole run, the page is used through a gateway with a single host name.
     */
    async start(settings: Record<string, string> = {}): Promise<void> {
        this.directory = await mkdtemp(join(tmpdir(), "storage-ui-"));
        const [blob, queue, table, ui, file, web, gateway] = await takePorts(7);
        this.byPath = { ...process.env, ...settings }["GATEWAY_ROUTING"] === "path";
        this.url = this.byPath ? `http://localhost:${gateway}/_ui` : `http://localhost:${ui}`;
        this.blobAddress = `http://localhost:${this.byPath ? gateway : blob}`;
        const endpoints = Object.entries({ Blob: blob, Queue: queue, Table: table, File: file }).map(([service, port]) => `${service}Endpoint=http://127.0.0.1:${port}/${account}`);
        this.connectionString = [`DefaultEndpointsProtocol=http`, `AccountName=${account}`, `AccountKey=${this.key}`, ...endpoints].join(";");
        this.environment = {
            ...process.env,
            BLOB_ACCOUNT_NAME: account,
            BLOB_ACCOUNT_KEY: this.key,
            BLOB_ROOT: join(this.directory, "data"),
            BLOB_PORTS: String(blob),
            QUEUE_PORTS: String(queue),
            TABLE_PORTS: String(table),
            FILE_PORTS: String(file),
            UI_PORT: String(ui),
            WEB_PORT: String(web),
            ...(this.byPath && { GATEWAY_URL: `http://localhost:${gateway}`, GATEWAY_PORT: String(gateway) }),
            ...settings,
        };
        await this.run();
    }

    async stop(): Promise<void> {
        await this.end();
        await rm(this.directory, { recursive: true, force: true });
    }

    async restart(): Promise<void> {
        await this.end();
        await this.run();
    }

    /** Prepares data past the page, with the rights of the account key. */
    async send(method: string, path: string, headers: Record<string, string> = {}, body?: string | Buffer<ArrayBuffer>): Promise<Response> {
        const response = await fetch(`${this.url}/api/${path}`, {
            method,
            body,
            headers: { Origin: new URL(this.url).origin, Cookie: this.cookie, "x-ms-version": "2021-12-02", ...headers },
        });
        if (!response.ok) throw new Error(`${method} ${path}: ${response.status} ${await response.text()}`);
        return response;
    }

    async newContainer(): Promise<string> {
        const name = `c-${randomUUID().slice(0, 8)}`;
        await this.send("PUT", `blob/${account}/${name}?restype=container`);
        return name;
    }

    async putBlob(container: string, name: string, content: string | Buffer<ArrayBuffer>, headers: Record<string, string> = {}): Promise<void> {
        const all = { "x-ms-blob-type": "BlockBlob", "Content-Type": "text/plain", ...headers };
        await this.send("PUT", `blob/${account}/${container}/${encodeURIComponent(name)}`, all, content);
    }

    async readBlob(container: string, name: string): Promise<string> {
        return (await this.send("GET", `blob/${account}/${container}/${encodeURIComponent(name)}`)).text();
    }

    async newShare(): Promise<string> {
        const name = `s-${randomUUID().slice(0, 8)}`;
        await this.send("PUT", `file/${account}/${name}?restype=share`);
        return name;
    }

    /** Creates the folders around it too. */
    async putFile(share: string, path: string, content: string | Buffer<ArrayBuffer>, type = "text/plain"): Promise<void> {
        const parts = path.split("/");
        for (let count = 1; count < parts.length; count++) await this.makeDirectory(share, parts.slice(0, count).join("/"));
        const headers = { "x-ms-version": "2022-11-02", "x-ms-type": "file", "x-ms-content-length": String(Buffer.byteLength(content)), "x-ms-content-type": type };
        await this.send("PUT", this.filePath(share, path), headers, content);
    }

    async makeDirectory(share: string, path: string): Promise<void> {
        await this.send("PUT", `${this.filePath(share, path)}?restype=directory`).catch((error: Error) => {
            if (!error.message.includes("ResourceAlreadyExists")) throw error;
        });
    }

    async readFile(share: string, path: string): Promise<Buffer> {
        return Buffer.from(await (await this.send("GET", this.filePath(share, path))).arrayBuffer());
    }

    private filePath(share: string, path: string): string {
        return `file/${account}/${share}/${path.split("/").map(encodeURIComponent).join("/")}`;
    }

    async newQueue(): Promise<string> {
        const name = `q-${randomUUID().slice(0, 8)}`;
        await this.send("PUT", `queue/${account}/${name}`);
        return name;
    }

    async addMessage(queue: string, text: string): Promise<void> {
        const body = `<QueueMessage><MessageText>${text}</MessageText></QueueMessage>`;
        await this.send("POST", `queue/${account}/${queue}/messages`, { "Content-Type": "application/xml" }, body);
    }

    async newTable(): Promise<string> {
        const name = `T${randomUUID().slice(0, 8)}`;
        await this.sendJson(`table/${account}/Tables`, { TableName: name });
        return name;
    }

    async addEntity(table: string, entity: Record<string, unknown>): Promise<void> {
        await this.sendJson(`table/${account}/${table}`, entity);
    }

    /** The entity as the server writes it, because parsing would hide the type of a number. */
    async readEntity(table: string, partitionKey: string, rowKey: string): Promise<string> {
        const quote = (text: string) => encodeURIComponent(`'${text.replaceAll("'", "''")}'`);
        const path = `table/${account}/${table}(PartitionKey=${quote(partitionKey)},RowKey=${quote(rowKey)})`;
        return (await this.send("GET", path, { Accept: "application/json;odata=minimalmetadata" })).text();
    }

    private async sendJson(path: string, value: unknown): Promise<void> {
        await this.send("POST", path, { "Content-Type": "application/json", Accept: "application/json;odata=nometadata" }, JSON.stringify(value));
    }

    private async run(): Promise<void> {
        const child = spawn("dotnet", [program], { cwd: this.directory, env: this.environment, stdio: ["ignore", "pipe", "pipe"] });
        this.process = child;
        let output = "";
        for (const stream of [child.stdout, child.stderr]) stream.on("data", (text) => (output += text));
        const end = Date.now() + 20_000;
        while (!(await fetch(`${this.url}/api/session`).then((response) => response.ok, () => false))) {
            if (child.exitCode !== null || Date.now() > end) throw new Error(`The server did not start.\n${output}`);
            await new Promise((resolve) => setTimeout(resolve, 100));
        }
        const response = await fetch(`${this.url}/api/session`, {
            method: "POST",
            headers: { Origin: new URL(this.url).origin, "Content-Type": "application/json" },
            body: JSON.stringify({ key: this.key }),
        });
        this.cookie = response.headers.get("set-cookie")!.split(";")[0]!;
    }

    private async end(): Promise<void> {
        const child = this.process;
        if (!child || child.exitCode !== null) return;
        const closed = new Promise((resolve) => child.once("exit", resolve));
        child.kill("SIGTERM");
        await closed;
    }
}

export async function signIn(page: Page, server: StorageServer, url = server.url): Promise<void> {
    await page.goto(url);
    await page.getByRole("tab", { name: "Account key" }).click();
    await page.getByLabel("Account key or connection string").fill(server.key);
    await page.getByRole("button", { name: "Sign in" }).click();
    await expect(page.getByRole("heading", { name: "Containers", level: 1 })).toBeVisible();
}

/** `server` runs for all tests of a worker. `storage` is a page that is signed in and may not log errors. */
export const test = base.extend<{ storage: Page }, { server: StorageServer }>({
    server: [
        async ({}, use) => {
            const server = new StorageServer();
            await server.start();
            await use(server);
            await server.stop();
        },
        { scope: "worker" },
    ],
    storage: async ({ page, server }, use) => {
        const crashes: string[] = [];
        page.on("pageerror", (error) => crashes.push(error.message));
        page.on("console", (message) => {
            // Refused requests are written there by the browser and are part of some tests.
            if (message.type() === "error" && !message.text().startsWith("Failed to load resource")) crashes.push(message.text());
        });
        await signIn(page, server);
        await use(page);
        expect(crashes).toEqual([]);
    },
});

export { expect };
