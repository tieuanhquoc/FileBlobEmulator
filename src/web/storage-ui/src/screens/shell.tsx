import { type ReactNode, useEffect, useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { HardDrive, Key01, LogOut01, Menu02, Moon01, Plus, SearchLg, Sun, SwitchHorizontal01, UserCircle, Users01 } from "@untitledui/icons";
import { Button as AriaButton, Dialog, Modal, ModalOverlay } from "react-aria-components";
import { useLocation } from "wouter";
import { signOut } from "@/api/session";
import { NavItemBase } from "@/components/application/app-navigation/base-components/nav-item";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { showSession } from "@/lib/query-client";
import type { ResourceKind } from "@/lib/names";
import { resourceKey, resourceKinds, resourceTypes } from "@/lib/resources";
import { canCreateIn, reaches } from "@/lib/rights";
import { useSession } from "@/lib/session-context";
import { setTheme, useTheme } from "@/lib/theme";
import { showProblem } from "@/lib/toast";
import { useList } from "@/lib/use-list";
import { isActive, useWatchedMigration } from "@/lib/use-migration";
import { CrashGuard } from "@/ui/crash-guard";
import { CommandMenu } from "./command-menu";
import { CreateResourceDialog } from "./create-resource-dialog";
import { StoreMenu } from "./store-menu";

const maxItems = 5;

function NavGroup({ kind, onNew }: { kind: ResourceKind; onNew: () => void }) {
    const session = useSession();
    const { account } = session;
    const [path] = useLocation();
    const { one, many, title, icon, list, service } = resourceTypes[kind];
    const { rows, onMore } = useList(resourceKey(kind, ""), (next, signal) => list(account, "", next, signal));
    const isActive = (href: string) => path === href;

    return (
        <section aria-label={title} className="flex flex-col">
            <header className="flex min-h-7 items-center justify-between pr-1 pl-2">
                <h2 className="text-xs font-semibold text-quaternary">{title}</h2>
                {canCreateIn(session, service) && <ButtonUtility size="xs" color="tertiary" icon={Plus} tooltip={`New ${one}`} onPress={onNew} />}
            </header>
            <ul className="flex flex-col">
                {rows.slice(0, maxItems).map(({ name }) => (
                    <li key={name} className="py-px">
                        <NavItemBase type="link" href={`/${kind}/${name}`} icon={icon} current={isActive(`/${kind}/${name}`)}>
                            {name}
                        </NavItemBase>
                    </li>
                ))}
                <li className="py-px">
                    <NavItemBase type="collapsible-child" href={`/${kind}`} current={isActive(`/${kind}`)}>
                        {onMore || rows.length === 0 ? `All ${many}` : `All ${rows.length} ${rows.length === 1 ? one : many}`}
                    </NavItemBase>
                </li>
            </ul>
        </section>
    );
}

function Administration() {
    const { migration } = useSession();
    const [path] = useLocation();
    const isMigrating = isActive(useWatchedMigration());
    return (
        <section aria-label="Administration" className="-mx-3 -mb-1 flex flex-col gap-0.5 border-t border-secondary px-3 pt-3">
            <h2 className="flex min-h-7 items-center pl-2 text-xs font-semibold text-quaternary">Administration</h2>
            <NavItemBase type="link" href="/users" icon={Users01} current={path.startsWith("/users")}>
                Users and apps
            </NavItemBase>
            <NavItemBase type="link" href="/stores" icon={HardDrive} current={path === "/stores"}>
                Stores
            </NavItemBase>
            {migration && (
                <NavItemBase
                    type="link"
                    href="/migrate"
                    icon={SwitchHorizontal01}
                    current={path === "/migrate"}
                    badge={isMigrating && <span role="img" aria-label="Running" className="size-2 animate-pulse rounded-full bg-fg-brand-primary" />}
                >
                    Migrate
                </NavItemBase>
            )}
        </section>
    );
}

function Footer() {
    const { account, user, isAdmin, content, metadata } = useSession();
    const [path] = useLocation();
    const other = useTheme() === "dark" ? "light" : "dark";
    const leave = useMutation({ mutationFn: signOut, onSuccess: () => showSession(null), onError: showProblem });
    return (
        <footer className="-mx-3 flex flex-col gap-0.5 border-t border-secondary px-3 py-3">
            {account && (
                <NavItemBase type="link" href="/connection" icon={Key01} current={path === "/connection"}>
                    Connection
                </NavItemBase>
            )}
            <NavItemBase type="link" href="/me" icon={UserCircle} current={path === "/me"}>
                {isAdmin ? "My account" : "My access and keys"}
            </NavItemBase>
            <div className="mt-1 flex items-center gap-1 pl-2">
                <p className="min-w-0 flex-1 text-xs text-tertiary">
                    <span className="block truncate font-medium text-secondary">{user ?? "Account key"}</span>
                    <span className="block truncate" title="Where this server keeps its data">
                        {content} · {metadata}
                    </span>
                </p>
                <ButtonUtility
                    size="xs"
                    color="tertiary"
                    icon={other === "dark" ? Moon01 : Sun}
                    tooltip={other === "dark" ? "Dark theme" : "Light theme"}
                    onPress={() => setTheme(other)}
                />
                <ButtonUtility size="xs" color="tertiary" icon={LogOut01} tooltip="Sign out" onPress={() => leave.mutate()} />
            </div>
        </footer>
    );
}

export function Shell({ children }: { children: ReactNode }) {
    const session = useSession();
    const [path] = useLocation();
    const [creating, setCreating] = useState<ResourceKind>();
    const [isSearching, setIsSearching] = useState(false);
    const [isMenuOpen, setIsMenuOpen] = useState(false);
    const shown = resourceKinds.filter((kind) => session.account && reaches(session, resourceTypes[kind].service));

    useEffect(() => setIsMenuOpen(false), [path]);

    useEffect(() => {
        const open = (event: KeyboardEvent) => {
            if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
                event.preventDefault();
                setIsSearching(true);
            }
        };
        document.addEventListener("keydown", open);
        return () => document.removeEventListener("keydown", open);
    }, []);

    const sidebar = (
        <nav aria-label="Storage" className="flex h-full w-full flex-col gap-4 overflow-x-hidden overflow-y-auto bg-primary px-3 pt-3 lg:w-65 lg:border-r lg:border-secondary">
            <StoreMenu />
            <AriaButton
                onPress={() => setIsSearching(true)}
                className="flex cursor-pointer items-center gap-2 rounded-lg px-3 py-2 text-sm text-placeholder shadow-xs ring-1 ring-primary outline-focus-ring ring-inset focus-visible:outline-2 focus-visible:outline-offset-2"
            >
                <SearchLg aria-hidden="true" className="size-4 stroke-[2.25px] text-fg-quaternary" />
                <span className="flex-1 text-left">Search</span>
                <kbd className="rounded px-1 py-px font-body text-xs font-medium text-quaternary ring-1 ring-secondary ring-inset">
                    {navigator.platform.startsWith("Mac") ? "⌘K" : "Ctrl K"}
                </kbd>
            </AriaButton>
            <div className="-mx-3 flex min-h-30 flex-1 flex-col gap-5 overflow-y-auto px-3">
                {shown.map((kind) => (
                    <NavGroup key={kind} kind={kind} onNew={() => setCreating(kind)} />
                ))}
            </div>
            {/* Not in the part that scrolls, where the containers would push it out of sight. */}
            {session.isAdmin && <Administration />}
            <Footer />
        </nav>
    );

    return (
        <div className="flex h-full flex-col bg-secondary lg:flex-row">
            <div className="hidden shrink-0 lg:block">{sidebar}</div>
            <header className="flex shrink-0 items-center gap-2 border-b border-secondary bg-primary px-3 py-2 lg:hidden">
                <ButtonUtility color="tertiary" icon={Menu02} aria-label="Open navigation" onPress={() => setIsMenuOpen(true)} />
                <span className="truncate text-sm font-semibold">{session.account || "Storage"}</span>
            </header>
            <ModalOverlay
                isOpen={isMenuOpen}
                onOpenChange={setIsMenuOpen}
                isDismissable
                className={({ isEntering, isExiting }) =>
                    `fixed inset-0 z-50 bg-overlay/70 lg:hidden ${isEntering ? "duration-200 animate-in fade-in" : ""} ${isExiting ? "duration-150 animate-out fade-out" : ""}`
                }
            >
                <Modal className="h-full w-72 max-w-[85vw]">
                    <Dialog aria-label="Navigation" className="h-full outline-hidden">
                        {sidebar}
                    </Dialog>
                </Modal>
            </ModalOverlay>
            <main className="flex min-h-0 min-w-0 flex-1 flex-col">
                <CrashGuard place={path}>{children}</CrashGuard>
            </main>
            {isSearching && <CommandMenu kinds={shown} onClose={() => setIsSearching(false)} onNew={setCreating} />}
            {creating && <CreateResourceDialog kind={creating} onClose={() => setCreating(undefined)} />}
        </div>
    );
}
