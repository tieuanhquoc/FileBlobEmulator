import { useEffect, useMemo, useState } from "react";
import { type QueryClient, useQuery, useQueryClient } from "@tanstack/react-query";
import { I18nProvider, RouterProvider } from "react-aria-components";
import { Toaster } from "sonner";
import { Redirect, Route, Switch, useLocation } from "wouter";
import { readSession, type Session } from "@/api/session";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { withBase } from "@/lib/base-path";
import { countOf } from "@/lib/format";
import type { MigrationDraft } from "@/lib/migration";
import { checkSession, sessionKey } from "@/lib/query-client";
import { resourceKinds } from "@/lib/resources";
import { SessionContext } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { UploadContext } from "@/lib/upload-context";
import { type Upload, UploadQueue } from "@/lib/upload-queue";
import { MigrationDraftContext } from "@/lib/use-migration";
import { ErrorMessage } from "@/ui/message";
import { Connection } from "./screens/connection";
import { ContainerScreen } from "./screens/container-screen";
import { Migrate } from "./screens/migrate";
import { QueueScreen } from "./screens/queue-screen";
import { ResourceList } from "./screens/resource-list";
import { ShareScreen } from "./screens/share-screen";
import { Shell } from "./screens/shell";
import { SignIn } from "./screens/sign-in";
import { TableScreen } from "./screens/table-screen";
import { UploadTray } from "./screens/upload-tray";

function createUploadQueue(client: QueryClient): UploadQueue {
    const reload = (store: Upload["store"]) => void client.invalidateQueries({ queryKey: store.key() });
    let lastReload = 0;
    return new UploadQueue(
        async ({ store, name, file }, options) => {
            try {
                await store.upload(name, file, options);
            } catch (error) {
                checkSession(client, error);
                throw error;
            }
        },
        ({ store }) => {
            // Thousands of small files would otherwise load the list again thousands of times.
            if (Date.now() - lastReload < 2000) return;
            lastReload = Date.now();
            reload(store);
        },
        (uploads) => {
            showDone(uploads.length === 1 ? `Uploaded ${uploads[0]!.name}` : `Uploaded ${countOf(uploads.length, "file")}`);
            new Set(uploads.map(({ store }) => store)).forEach(reload);
        },
    );
}

function SignedIn({ session }: { session: Session }) {
    const client = useQueryClient();
    const { account } = session;
    // The files that wait belong to the account that chose them.
    const uploads = useMemo(() => createUploadQueue(client), [client, account]);
    useEffect(() => () => uploads.cancelAll(), [uploads]);
    const migrationDraft = useState<MigrationDraft>();

    return (
        <SessionContext value={session}>
            <UploadContext value={uploads}>
                <MigrationDraftContext value={migrationDraft}>
                    <Shell>
                        <Switch>
                            {resourceKinds.map((kind) => (
                                <Route key={kind} path={`/${kind}`}>
                                    <ResourceList key={kind} kind={kind} />
                                </Route>
                            ))}
                            <Route path="/containers/:name">{({ name }) => <ContainerScreen key={name} name={name} />}</Route>
                            <Route path="/shares/:name">{({ name }) => <ShareScreen key={name} name={name} />}</Route>
                            <Route path="/queues/:name">{({ name }) => <QueueScreen key={name} name={name} />}</Route>
                            <Route path="/tables/:name">{({ name }) => <TableScreen key={name} name={name} />}</Route>
                            {session.migration && (
                                <Route path="/migrate">
                                    <Migrate />
                                </Route>
                            )}
                            <Route path="/connection">
                                <Connection />
                            </Route>
                            <Route>
                                <Redirect to="/containers" replace />
                            </Route>
                        </Switch>
                    </Shell>
                </MigrationDraftContext>
                <UploadTray />
            </UploadContext>
        </SessionContext>
    );
}

export function App() {
    const [path, navigate] = useLocation();
    const { data: session, error, refetch } = useQuery({ queryKey: sessionKey, queryFn: readSession, staleTime: Infinity });

    useEffect(() => {
        const place = path.split("/").filter(Boolean).at(-1);
        document.title = session && place ? `${place[0]!.toUpperCase()}${place.slice(1)} · Storage` : "Storage";
    }, [path, session]);

    return (
        <I18nProvider locale="en-GB">
            <RouterProvider navigate={navigate} useHref={withBase}>
                {session ? (
                    <SignedIn session={session} />
                ) : error ? (
                    <div className="flex h-full">
                        <ErrorMessage error={error} onRetry={() => void refetch()} />
                    </div>
                ) : session === null ? (
                    <SignIn />
                ) : (
                    <div className="flex h-full items-center justify-center">
                        <LoadingIndicator size="md" />
                    </div>
                )}
                <Toaster
                    position="bottom-center"
                    toastOptions={{
                        unstyled: true,
                        classNames: {
                            toast: "flex w-90 items-start gap-3 rounded-xl bg-primary p-4 text-sm shadow-lg ring-1 ring-secondary_alt",
                            title: "font-semibold text-secondary wrap-anywhere",
                            description: "mt-0.5 text-tertiary wrap-anywhere",
                            success: "[&_svg]:text-fg-success-primary",
                            error: "[&_svg]:text-fg-error-primary",
                        },
                    }}
                />
            </RouterProvider>
        </I18nProvider>
    );
}
