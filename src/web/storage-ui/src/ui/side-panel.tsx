import { type ReactNode, useEffect } from "react";
import { SlideoutMenu } from "@/components/application/slideout-menus/slideout-menu";
import { CloseButton } from "@/components/base/buttons/close-button";
import { useIsWide } from "@/lib/use-is-wide";

interface SidePanelProps {
    label: string;
    title: string;
    icon: ReactNode;
    children: ReactNode;
    footer: ReactNode;
    onClose: () => void;
}

/** Next to the list when there is room, over it when there is not. */
export function SidePanel({ label, title, icon, children, footer, onClose }: SidePanelProps) {
    const isWide = useIsWide();

    useEffect(() => {
        if (!isWide) return;
        const close = (event: KeyboardEvent) => {
            // A dialog or menu above the panel takes the key first.
            if (event.key === "Escape" && !event.defaultPrevented && !document.querySelector("[role=dialog],[role=menu],[role=listbox]")) onClose();
        };
        document.addEventListener("keydown", close);
        return () => document.removeEventListener("keydown", close);
    }, [isWide, onClose]);

    const content = (
        <>
            <header className="flex w-full shrink-0 items-center gap-2 border-b border-secondary py-3 pr-3 pl-5">
                {icon}
                <h2 className="min-w-0 flex-1 truncate text-sm font-semibold text-primary" title={title}>
                    {title}
                </h2>
                <CloseButton size="sm" slot={null} onPress={onClose} />
            </header>
            <div className="flex min-h-0 w-full flex-1 flex-col gap-5 overflow-y-auto p-5">{children}</div>
            <footer className="flex w-full shrink-0 items-center gap-2 border-t border-secondary px-5 py-3">{footer}</footer>
        </>
    );

    if (isWide) {
        return (
            <aside aria-label={label} className="flex w-100 shrink-0 flex-col overflow-hidden rounded-xl bg-primary shadow-xs ring-1 ring-secondary">
                {content}
            </aside>
        );
    }
    return (
        <SlideoutMenu isOpen isDismissable onOpenChange={(isOpen) => !isOpen && onClose()} className="z-40" dialogClassName="gap-0">
            {content}
        </SlideoutMenu>
    );
}
