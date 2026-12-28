import { Fragment, type ReactNode } from "react";
import { ChevronRight, RefreshCw01 } from "@untitledui/icons";
import { Link } from "wouter";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { cx } from "@/utils/cx";

interface TopBarProps {
    /** From the outside in. The last one is where the person is. */
    crumbs: { name: string; href?: string }[];
    onRefresh?: () => void;
    isRefreshing?: boolean;
    children?: ReactNode;
}

export function TopBar({ crumbs, onRefresh, isRefreshing, children }: TopBarProps) {
    return (
        <header className="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-2 px-4 pt-4 pb-3 lg:px-5">
            <nav aria-label="Breadcrumb" className="flex min-w-0 basis-full items-center gap-1.5 sm:flex-1 sm:basis-0">
                {crumbs.map(({ name, href }, index) => (
                    <Fragment key={href ?? name}>
                        {index > 0 && <ChevronRight aria-hidden="true" className="size-4 shrink-0 text-fg-quaternary" />}
                        {index === crumbs.length - 1 || !href ? (
                            <h1 className="min-w-0 truncate text-lg font-semibold text-primary">{name}</h1>
                        ) : (
                            <Link
                                href={href}
                                className="min-w-8 truncate rounded text-sm font-medium text-tertiary outline-focus-ring hover:text-tertiary_hover focus-visible:outline-2"
                            >
                                {name}
                            </Link>
                        )}
                    </Fragment>
                ))}
            </nav>
            <div className="flex flex-wrap items-center gap-2">
                {onRefresh && (
                    <ButtonUtility
                        icon={<RefreshCw01 data-icon className={cx(isRefreshing && "animate-spin")} />}
                        color="tertiary"
                        tooltip="Refresh"
                        onPress={onRefresh}
                    />
                )}
                {children}
            </div>
        </header>
    );
}

/** The area under the top bar: the list, and next to it the details. */
export const Body = ({ children }: { children: ReactNode }) => <div className="flex min-h-0 flex-1 gap-4 px-4 pb-4 lg:px-5 lg:pb-5">{children}</div>;

export const Card = ({ children, className }: { children: ReactNode; className?: string }) => (
    <section className={cx("relative flex min-w-0 flex-1 flex-col overflow-hidden rounded-xl bg-primary shadow-xs ring-1 ring-secondary", className)}>
        {children}
    </section>
);

export const CardBar = ({ children }: { children: ReactNode }) => (
    <div className="flex shrink-0 flex-wrap items-center gap-2 border-b border-secondary p-3">{children}</div>
);
