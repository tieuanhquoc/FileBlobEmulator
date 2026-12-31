import { type ComponentType, useEffect, useMemo, useRef, useState } from "react";
import { type QueryClient, QueryClientProvider, useQuery } from "@tanstack/react-query";
import { I18nProvider, RouterProvider } from "react-aria-components";
import { Toaster } from "sonner";
import { Redirect, Route, Router, Switch, useLocation, useRouter } from "wouter";
import { inStore, readSession, type Visitor } from "@/api/session";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { withBase } from "@/lib/base-path";
import { countOf } from "@/lib/format";
import type { TypedMigration } from "@/lib/migration";
import type { ResourceKind } from "@/lib/names";
import { storeAddress, storeNameIn } from "@/lib/open-store";
import { checkSession, createClient } from "@/lib/query-client";
import { resourceKinds, resourceTypes } from "@/lib/resources";
import { reaches } from "@/lib/rights";
import { sessionKey } from "@/lib/session-client";
import { SessionContext, useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { UploadContext } from "@/lib/upload-context";
import { type Upload, UploadQueue } from "@/lib/upload-queue";
import { ServerClientContext } from "@/lib/use-accounts";
import { TypedMigrationContext } from "@/lib/use-migration";
import { ErrorMessage } from "@/ui/message";
import { Connection } from "./screens/connection";
import { ContainerScreen } from "./screens/container-screen";
import { Me } from "./screens/me";
import { Migrate } from "./screens/migrate";
import { FirstPassword } from "./screens/password";
import { QueueScreen } from "./screens/queue-screen";
import { ResourceList } from "./screens/resource-list";
import { ShareScreen } from "./screens/share-screen";
import { Shell } from "./screens/shell";
import { SignIn } from "./screens/sign-in";
import { StoreList } from "./screens/store-list";
import { TableScreen } from "./screens/table-screen";
import { UploadTray } from "./screens/upload-tray";
import { UserList } from "./screens/user-list";
import { UserScreen } from "./screens/user-screen";

/** Everything that was loaded for one person. */
class Clients {
    readonly server = createClient();
    private readonly stores = new Map<string, QueryClient>();

    /** One for every store that was open. What is loaded about one is never looked up for another. */
    of(account: string): QueryClient {
        const client = this.stores.get(account) ?? createClient();
        this.stores.set(account, client);
        return client;
    }

    reload(): void {
        for (const client of [this.server, ...this.stores.values()]) void client.invalidateQueries();
    }
}

function createUploadQueue(clients: Clients): UploadQueue {
    const reload = (store: Upload["store"]) => void clients.of(store.account).invalidateQueries({ queryKey: store.key() });
    let lastReload = 0;
    return new UploadQueue(
        async ({ store, name, file }, options) => {
            try {
                await store.upload(name, file, options);
            } catch (error) {
                checkSession(error);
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

const resourceScreens: Record<ResourceKind, ComponentType<{ name: string }>> = { containers: ContainerScreen, shares: ShareScreen, queues: QueueScreen, tables: TableScreen };

/** The screens for one store. Those about people and stores are the same in all of them. */
function Pages() {
    const session = useSession();
    const [, navigate] = useLocation();
    const { base } = useRouter();
    const canReach = (kind: ResourceKind) => session.account !== "" && reaches(session, resourceTypes[kind].service);
    const first = resourceKinds.find(canReach);
    return (
        <RouterProvider navigate={navigate} useHref={(address) => withBase(address, base)}>
            <Shell>
                <Switch>
                    {resourceKinds.filter(canReach).flatMap((kind) => {
                        const Screen = resourceScreens[kind];
                        return [
                            <Route key={kind} path={`/${kind}`}>
                                <ResourceList key={kind} kind={kind} />
                            </Route>,
                            <Route key={`one of ${kind}`} path={`/${kind}/:name`}>
                                {({ name }) => <Screen key={name} name={name!} />}
                            </Route>,
                        ];
                    })}
                    {session.account && (
                        <Route path="/connection">
                            <Connection />
                        </Route>
                    )}
                    {session.migration && (
                        <Route path="/migrate">
                            <Migrate />
                        </Route>
                    )}
                    {session.isAdmin && [
                        <Route key="users" path="/users">
                            <UserList />
                        </Route>,
                        <Route key="user" path="/users/:name">
                            {({ name }) => <UserScreen key={name} name={name} />}
                        </Route>,
                        <Route key="stores" path="/stores">
                            <StoreList />
                        </Route>,
                    ]}
                    <Route path="/me">
                        <Me />
                    </Route>
                    <Route>
                        <Redirect to={first ? `/${first}` : "/me"} replace />
                    </Route>
                </Switch>
            </Shell>
        </RouterProvider>
    );
}

function SignedIn({ visitor }: { visitor: Visitor }) {
    const [path] = useLocation();
    const clients = useMemo(() => new Clients(), []);
    // Above the stores, so that uploads to one go on while somebody looks at another.
    const uploads = useMemo(() => createUploadQueue(clients), [clients]);
    useEffect(() => () => uploads.cancelAll(), [uploads]);
    const typedMigration = useState<TypedMigration>();

    const { permissions } = visitor;
    const lastPermissions = useRef(permissions);
    useEffect(() => {
        // What was loaded before has names that this person may not see any more, or lacks others.
        if (lastPermissions.current !== permissions) clients.reload();
        lastPermissions.current = permissions;
    }, [clients, permissions]);

    const wanted = storeNameIn(path);
    const store = visitor.stores.find(({ name, isMain }) => (wanted === undefined ? isMain : name === wanted));
    const session = useMemo(() => inStore(visitor, store), [visitor, store]);
    const first = visitor.stores[0];
    // Not to the same place in another store, because something else of the same name could be there.
    if (!store && first) return <Redirect to={storeAddress(first) || "/"} replace />;

    return (
        <SessionContext value={session}>
            <UploadContext value={uploads}>
                <ServerClientContext value={clients.server}>
                    <TypedMigrationContext value={typedMigration}>
                        <QueryClientProvider key={session.account} client={clients.of(session.account)}>
                            <Router base={wanted === undefined ? "" : `/store/${wanted}`}>
                                <Pages />
                            </Router>
                        </QueryClientProvider>
                    </TypedMigrationContext>
                </ServerClientContext>
                <UploadTray />
            </UploadContext>
        </SessionContext>
    );
}

export function App() {
    const [path] = useLocation();
    // Loaded again when somebody comes back to the page, because an admin can change what they may do.
    const { data: signedIn, error, refetch } = useQuery({ queryKey: sessionKey, queryFn: readSession, staleTime: 30_000 });

    useEffect(() => {
        const place = path.split("/").filter(Boolean).at(-1);
        document.title = signedIn && place ? `${place[0]!.toUpperCase()}${place.slice(1)} · Storage` : "Storage";
    }, [path, signedIn]);

    return (
        <I18nProvider locale="en-GB">
            {signedIn ? (
                signedIn.mustChangePassword ? (
                    <FirstPassword user={signedIn.user} />
                ) : (
                    // Another tab can sign in somebody else, who must not see what was loaded for this person.
                    <SignedIn key={signedIn.user ?? ""} visitor={signedIn} />
                )
            ) : error ? (
                <div className="flex h-full">
                    <ErrorMessage error={error} onRetry={() => void refetch()} />
                </div>
            ) : signedIn === null ? (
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
        </I18nProvider>
    );
}
