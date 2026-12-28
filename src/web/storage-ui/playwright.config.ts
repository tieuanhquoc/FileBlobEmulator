import { defineConfig } from "@playwright/test";

/** The tests start the built server themselves, see e2e/server.ts. Build the page and then the solution before. */
export default defineConfig({
    testDir: "e2e",
    outputDir: "test-results",
    timeout: 30_000,
    expect: { timeout: 7_000 },
    // All tests of one worker share a server, every test makes its own containers, queues and tables.
    workers: 2,
    fullyParallel: true,
    forbidOnly: Boolean(process.env["CI"]),
    reporter: "list",
    use: {
        // The installed Chrome, which GitHub runners have too, so nothing has to be downloaded.
        channel: "chrome",
        // Browsers treat localhost better than other plain HTTP addresses, so some tests reach the server by this name.
        launchOptions: { args: ["--host-resolver-rules=MAP storage.test 127.0.0.1"] },
        viewport: { width: 1440, height: 900 },
        trace: "retain-on-failure",
    },
});
