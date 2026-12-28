import { fileURLToPath } from "node:url";
import tailwindcss from "@tailwindcss/vite";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vitest/config";

// "pnpm dev" needs a running server. Its page port is not always the default one.
const server = process.env["STORAGE_UI_SERVER"] ?? "http://localhost:10003";

export default defineConfig({
    // Relative, because the server delivers the page below a prefix in some setups. It completes the addresses in index.html.
    base: "./",
    plugins: [react(), tailwindcss()],
    resolve: { alias: { "@": fileURLToPath(new URL("./src", import.meta.url)) } },
    test: { include: ["tests/**/*.test.ts"] },
    // The licences of the bundled packages ask for being delivered with them. Fonts and copied components are in public/notices.txt.
    build: { license: { fileName: "licenses.md" } },
    // The server compares Host with Origin, so the proxy has to leave Host as the browser sent it.
    server: { proxy: { "/api": { target: server, changeOrigin: false } } },
});
