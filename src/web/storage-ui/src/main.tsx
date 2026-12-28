import { StrictMode } from "react";
import { QueryClientProvider } from "@tanstack/react-query";
import { createRoot } from "react-dom/client";
import { Router } from "wouter";
import { App } from "./app";
import "./index.css";
import { basePath } from "./lib/base-path";
import { createQueryClient } from "./lib/query-client";
import { startTheme } from "./lib/theme";

startTheme();

createRoot(document.getElementById("root")!).render(
    <StrictMode>
        <QueryClientProvider client={createQueryClient()}>
            <Router base={basePath()}>
                <App />
            </Router>
        </QueryClientProvider>
    </StrictMode>,
);
