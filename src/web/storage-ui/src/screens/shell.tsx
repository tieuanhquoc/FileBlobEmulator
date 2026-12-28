import { type ReactNode, useEffect, useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { ChevronDown, HardDrive, Key01, LogOut01, Menu02, Moon01, Plus, SearchLg, Sun, SwitchHorizontal01 } from "@untitledui/icons";
import { Button as AriaButton, Dialog, Modal, ModalOverlay } from "react-aria-components";
import { useLocation } from "wouter";
import { signOut } from "@/api/session";
import { NavItemBase } from "@/components/application/app-navigation/base-components/nav-item";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { Dropdown } from "@/components/base/dropdown/dropdown";
import { endSession } from "@/lib/query-client";
import type { ResourceKind } from "@/lib/names";
import { resourceKey, resourceKinds, resourceTypes } from "@/lib/resources";
import { useSession } from "@/lib/session-context";
import { setTheme, useTheme } from "@/lib/theme";
import { showProblem } from "@/lib/toast";
import { useList } from "@/lib/use-list";
import { isActive, useWatchedMigration } from "@/lib/use-migration";
import { CrashGuard } from "@/ui/crash-guard";
import { CommandMenu } from "./command-menu";
import { CreateResourceDialog } from "./create-resource-dialog";

const maxItems = 5;

function NavGroup({ kind, onNew }: { kind: ResourceKind; onNew: () => void }) {
    const { account } = useSession();
    const [path] = useLocation();
    const { one, many, title, icon, list } = resourceTypes[kind];
    const { rows, onMore } = useList(resourceKey(kind, ""), (next, signal) => list(account, "", next, signal));
    const isActive = (href: string) => path === href;

    return (
        <section aria-label={title} className="flex flex-col">
            <header className="flex items-center justify-between pr-1 pl-2">
                <h2 className="text-xs font-semibold text-quaternary">{title}</h2>
                <ButtonUtility size="xs" color="tertiary" icon={Plus} tooltip={`New ${one}`} onPress={onNew} />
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

function AccountMenu() {
    const { account } = useSession();
    const client = useQueryClient();
    const [, navigate] = useLocation();
    const theme = useTheme();
    const leave = useMutation({
        mutationFn: signOut,
        onSuccess: () => endSession(client),
        onError: showProblem,
    });
    const other = theme === "dark" ? "light" : "dark";

    return (
        <Dropdown.Root>
            <AriaButton className="flex w-full cursor-pointer items-center gap-2.5 rounded-lg p-1.5 text-left outline-focus-ring transition duration-100 ease-linear hover:bg-primary_hover focus-visible:outline-2">
                <span className="flex size-8 shrink-0 items-center justify-center rounded-lg bg-brand-solid text-white shadow-xs-skeuomorphic">
                    <HardDrive aria-hidden="true" className="size-4.5" />
                </span>
                <span className="min-w-0 flex-1 truncate text-sm font-semibold text-primary">{account}</span>
                <ChevronDown aria-hidden="true" className="size-4 shrink-0 text-fg-quaternary" />
            </AriaButton>
            <Dropdown.Popover placement="bottom left">
                <Dropdown.Menu aria-label="Account">
                    <Dropdown.Item
                        icon={other === "dark" ? Moon01 : Sun}
                        onAction={() => setTheme(other)}
                    >
                        {other === "dark" ? "Dark theme" : "Light theme"}
                    </Dropdown.Item>
                    <Dropdown.Item icon={Key01} onAction={() => navigate("/connection")}>
                        Connection
                    </Dropdown.Item>
                    <Dropdown.Separator />
                    <Dropdown.Item icon={LogOut01} onAction={() => leave.mutate()}>
                        Sign out
                    </Dropdown.Item>
                </Dropdown.Menu>
            </Dropdown.Popover>
        </Dropdown.Root>
    );
}

export function Shell({ children }: { children: ReactNode }) {
    const { content, metadata, migration: canMigrate } = useSession();
    const isMigrating = isActive(useWatchedMigration());
    const [path] = useLocation();
    const [creating, setCreating] = useState<ResourceKind>();
    const [isSearching, setIsSearching] = useState(false);
    const [isMenuOpen, setIsMenuOpen] = useState(false);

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
        <nav aria-label="Storage" className="flex h-full w-full flex-col gap-4 overflow-hidden bg-primary px-3 pt-3 lg:w-65 lg:border-r lg:border-secondary">
            <AccountMenu />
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
            <div className="-mx-3 flex min-h-0 flex-1 flex-col gap-5 overflow-y-auto px-3 pb-3">
                {resourceKinds.map((kind) => (
                    <NavGroup key={kind} kind={kind} onNew={() => setCreating(kind)} />
                ))}
            </div>
            <footer className="-mx-3 flex flex-col gap-2 border-t border-secondary px-3 py-3">
                {canMigrate && (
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
                <NavItemBase type="link" href="/connection" icon={Key01} current={path === "/connection"}>
                    Connection
                </NavItemBase>
                <p className="flex items-center gap-2 px-2 text-xs text-tertiary" title="Where this server keeps its data">
                    <span className="size-1.5 rounded-full bg-success-solid" />
                    {content} · {metadata}
                </p>
            </footer>
        </nav>
    );

    return (
        <div className="flex h-full flex-col bg-secondary lg:flex-row">
            <div className="hidden shrink-0 lg:block">{sidebar}</div>
            <header className="flex shrink-0 items-center gap-2 border-b border-secondary bg-primary px-3 py-2 lg:hidden">
                <ButtonUtility color="tertiary" icon={Menu02} aria-label="Open navigation" onPress={() => setIsMenuOpen(true)} />
                <span className="text-sm font-semibold">Storage</span>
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
            {isSearching && <CommandMenu onClose={() => setIsSearching(false)} onNew={setCreating} />}
            {creating && <CreateResourceDialog kind={creating} onClose={() => setCreating(undefined)} />}
        </div>
    );
}
