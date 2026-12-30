import type { FC } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { Moon01, Plus, SearchLg, Sun } from "@untitledui/icons";
import { Autocomplete, Dialog, Input, Menu, MenuItem, SearchField, useFilter } from "react-aria-components";
import { useLocation } from "wouter";
import type { Page } from "@/api/blobs";
import { Modal, ModalOverlay } from "@/components/application/modals/modal";
import type { ResourceKind } from "@/lib/names";
import { type Resource, resourceKey, resourceTypes } from "@/lib/resources";
import { canCreateIn } from "@/lib/rights";
import { useSession } from "@/lib/session-context";
import { setTheme, useTheme } from "@/lib/theme";

interface Command {
    id: string;
    text: string;
    hint: string;
    icon: FC<{ className?: string }>;
    run: () => void;
}

interface CommandMenuProps {
    /** What the person can see at all. */
    kinds: ResourceKind[];
    onClose: () => void;
    onNew: (kind: ResourceKind) => void;
}

export function CommandMenu({ kinds, onClose, onNew }: CommandMenuProps) {
    const session = useSession();
    const client = useQueryClient();
    const [, navigate] = useLocation();
    const { contains } = useFilter({ sensitivity: "base" });
    const theme = useTheme();

    // The sidebar has loaded these lists already.
    const commands = kinds.flatMap((kind): Command[] => {
        const { one, icon } = resourceTypes[kind];
        const pages = client.getQueryData<{ pages: Page<Resource>[] }>(resourceKey(kind, ""))?.pages ?? [];
        const names = pages.flatMap((page) => page.items.map((item) => item.name));
        return names.map((name) => ({ id: `${kind}/${name}`, text: name, hint: one, icon, run: () => navigate(`/${kind}/${name}`) }));
    });
    for (const kind of kinds) {
        const { one, service } = resourceTypes[kind];
        if (canCreateIn(session, service)) commands.push({ id: `new ${kind}`, text: `New ${one}`, hint: "action", icon: Plus, run: () => onNew(kind) });
    }
    const other = theme === "dark" ? "light" : "dark";
    commands.push({ id: "theme", text: `Switch to ${other} theme`, hint: "action", icon: other === "dark" ? Moon01 : Sun, run: () => setTheme(other) });

    return (
        <ModalOverlay isOpen isDismissable onOpenChange={(isOpen) => !isOpen && onClose()} className="sm:items-start sm:pt-[14vh]">
            <Modal className="max-w-140 overflow-hidden">
                <Dialog aria-label="Search" className="flex max-h-[60vh] flex-col outline-hidden">
                    <Autocomplete filter={contains}>
                        <SearchField aria-label="Search" autoFocus className="flex shrink-0 items-center gap-3 border-b border-secondary px-4">
                            <SearchLg aria-hidden="true" className="size-5 text-fg-quaternary" />
                            <Input
                                placeholder="Search containers, shares, queues, tables and actions"
                                className="min-w-0 flex-1 bg-transparent py-4 text-md text-primary outline-hidden placeholder:text-placeholder"
                            />
                        </SearchField>
                        <Menu
                            aria-label="Results"
                            items={commands}
                            className="min-h-0 flex-1 overflow-y-auto p-2 outline-hidden"
                            renderEmptyState={() => <p className="p-6 text-center text-sm text-tertiary">Nothing found</p>}
                        >
                            {({ text, hint, icon: Icon, run }) => (
                                <MenuItem
                                    textValue={text}
                                    onAction={() => {
                                        onClose();
                                        run();
                                    }}
                                    className="flex cursor-pointer items-center gap-3 rounded-md px-3 py-2 text-sm font-medium text-secondary outline-hidden focus:bg-primary_hover"
                                >
                                    <Icon aria-hidden="true" className="size-4 shrink-0 text-fg-quaternary" />
                                    <span className="min-w-0 flex-1 truncate">{text}</span>
                                    <span className="text-xs text-quaternary">{hint}</span>
                                </MenuItem>
                            )}
                        </Menu>
                    </Autocomplete>
                </Dialog>
            </Modal>
        </ModalOverlay>
    );
}
