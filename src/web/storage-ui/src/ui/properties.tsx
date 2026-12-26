import { Fragment, type ReactNode } from "react";

/** Names and values, one pair per line. */
export function Properties({ items }: { items: [string, ReactNode][] }) {
    return (
        <dl className="grid grid-cols-[7rem_1fr] gap-x-3 gap-y-2.5 text-sm">
            {items.map(([name, value]) => (
                <Fragment key={name}>
                    <dt className="text-tertiary">{name}</dt>
                    <dd className="min-w-0 wrap-anywhere text-primary">{value}</dd>
                </Fragment>
            ))}
        </dl>
    );
}

export function Section({ title, children }: { title: string; children: ReactNode }) {
    return (
        <section className="flex flex-col gap-2">
            <h3 className="text-sm font-medium text-secondary">{title}</h3>
            {children}
        </section>
    );
}
