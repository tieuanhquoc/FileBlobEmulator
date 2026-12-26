import { createServer, type Server } from "node:net";

// The same rules as in tests/FileBlobEmulator.Tests/Support/TestPorts.cs, which explains them.
const first = 20000;
const blockSize = 500;
const blocks = 24;

let claim: Promise<number> | undefined;
let taken = 0;

function tryListen(port: number): Promise<Server | undefined> {
    const server = createServer();
    return new Promise((resolve) => {
        server.once("error", () => resolve(undefined));
        server.listen(port, "127.0.0.1", () => resolve(server));
    });
}

async function claimBlock(): Promise<number> {
    for (let start = first; start < first + blocks * blockSize; start += blockSize) {
        const server = await tryListen(start);
        if (!server) continue;
        // Held until the process ends, without keeping it alive.
        server.unref();
        return start;
    }
    throw new Error("Too many test processes run at the same time.");
}

export async function takePorts(count: number): Promise<number[]> {
    const start = await (claim ??= claimBlock());
    const ports: number[] = [];
    for (let tries = 0; ports.length < count; tries++) {
        if (tries === blockSize) throw new Error("All ports of this test process are in use.");
        const port = start + 1 + (taken++ % (blockSize - 1));
        const server = await tryListen(port);
        if (!server) continue;
        await new Promise((resolve) => server.close(resolve));
        ports.push(port);
    }
    return ports;
}
