import { type FormEvent, type ReactNode, useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { AlertCircle, AlertTriangle, CheckCircle, Download01, InfoCircle, SwitchHorizontal01 } from "@untitledui/icons";
import { endMigration, type ItemKind, type MigrationItem, type MigrationRun, type MigrationTarget, problemListUrl, startMigration } from "@/api/migration";
import { toProblem } from "@/api/problem";
import type { Store } from "@/api/session";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { Checkbox } from "@/components/base/checkbox/checkbox";
import { ProgressBarBase } from "@/components/base/progress-indicators/progress-indicators";
import { countOf, formatSize } from "@/lib/format";
import {
    amountOf,
    draftFor,
    draftOf,
    emptyDraft,
    hasKeys,
    itemKey,
    type MigrationDraft,
    progressOf,
    resourceKindOf,
    review,
    sameName,
    targetsAgain,
    toInput,
    toTargets,
    withDraft,
    withSource,
} from "@/lib/migration";
import { useGoToStore } from "@/lib/open-store";
import { useSession } from "@/lib/session-context";
import { useServerClient } from "@/lib/use-accounts";
import { isActive, migrationKey, useMigration, useTypedMigration } from "@/lib/use-migration";
import { useNames } from "@/lib/use-names";
import { ErrorMessage, Message } from "@/ui/message";
import { Body, Card, TopBar } from "@/ui/top-bar";
import { cx } from "@/utils/cx";
import { SourceInputs, SourceKindChoice } from "./migration-source";
import { MigrationTargets } from "./migration-targets";

export function Migrate() {
    const { account, stores } = useSession();
    const { data: run, error, refetch } = useMigration();
    const target = stores.find(({ name }) => name === run?.store);
    // Nothing is shown of a check that somebody stopped, because nothing came out of it, or when its store is gone.
    const isForm = run === null || (run?.isCheck && run.state === "stopped") || (run && !target);
    // What it says about names that exist, and where a new start would write, is only right in its own store.
    if (run && !isForm && target && target.name !== account) return <OtherStore run={run} store={target} />;
    return (
        <>
            <TopBar crumbs={[{ name: "Migrate" }]} />
            <Body>
                <Card className={run === undefined ? undefined : "overflow-y-auto"}>
                    {run === undefined ? (
                        error ? (
                            <ErrorMessage error={error} onRetry={() => void refetch()} />
                        ) : (
                            <div className="flex flex-1 items-center justify-center">
                                <LoadingIndicator size="md" />
                            </div>
                        )
                    ) : (
                        <div className="flex w-full max-w-220 flex-col gap-8 p-6">{isForm || !run ? <SourceForm run={run} /> : <Job key={run.started} run={run} />}</div>
                    )}
                </Card>
            </Body>
        </>
    );
}

/** The server does one migration at a time. */
function OtherStore({ run, store }: { run: MigrationRun; store: Store }) {
    const goToStore = useGoToStore();
    return (
        <>
            <TopBar crumbs={[{ name: "Migrate" }]} />
            <Body>
                <Card>
                    <Message
                        icon={SwitchHorizontal01}
                        title={isActive(run) ? `Copying to ${store.name}` : `The last migration went to ${store.name}`}
                        text={isActive(run) ? "Only one migration can run at a time." : "Open that store to see the result, or to start a new one."}
                    >
                        <Button size="sm" onPress={() => goToStore(store)}>
                            Open {store.name}
                        </Button>
                    </Message>
                </Card>
            </Body>
        </>
    );
}

/** What was typed and chosen, and the two things that can be done with it. */
function useMigrationSteps(run: MigrationRun | null) {
    const { account } = useSession();
    const client = useServerClient();
    const [typed, setTyped] = useTypedMigration();
    const draft = typed ? draftFor(account, typed) : run ? draftOf(run) : emptyDraft;
    const show = (next: MigrationRun | null) => client.setQueryData(migrationKey, next);
    const start = useMutation({ mutationFn: (items: MigrationTarget[] | undefined) => startMigration(toInput(account, draft, items)), onSuccess: show });
    const end = useMutation({ mutationFn: endMigration, onSuccess: show });
    const error = start.error ?? end.error;
    return {
        draft,
        change: (update: Partial<MigrationDraft>) => setTyped(withDraft(account, typed, { ...draft, ...update })),
        changeSource: (source: MigrationDraft["source"]) => setTyped(withSource(draft, source)),
        start,
        end,
        backToForm: () => {
            // The form then shows what is known about the source, also when that came from the server.
            setTyped(withDraft(account, typed, draft));
            end.mutate();
        },
        problem: error && toProblem(error).text,
    };
}

const Problem = ({ text }: { text: string }) => (
    <p role="alert" className="flex gap-2 text-sm wrap-anywhere text-error-primary">
        <AlertCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
        {text}
    </p>
);

function SourceForm({ run }: { run: MigrationRun | null }) {
    const { draft, change, changeSource, start, problem } = useMigrationSteps(run);
    const { source, options } = draft;
    const option = (name: keyof typeof options, label: string, hint: string) => (
        <Checkbox label={label} hint={hint} isSelected={options[name]} onChange={(isOn) => change({ options: { ...options, [name]: isOn } })} />
    );
    const submit = (event: FormEvent) => {
        event.preventDefault();
        if (hasKeys(source) && !start.isPending) start.mutate(undefined);
    };

    return (
        <form onSubmit={submit} noValidate className="flex flex-col gap-8">
            <section className="flex flex-col gap-4">
                <header>
                    <h2 className="text-md font-semibold">Copy from</h2>
                    <p className="mt-1 text-sm text-tertiary">The source is only read. After the check you choose what to copy, and into which container.</p>
                </header>
                <SourceKindChoice value={source.kind} onChange={(kind) => changeSource({ ...source, kind })} />
                <SourceInputs source={source} onChange={changeSource} />
            </section>
            <section className="flex flex-col gap-4">
                <h2 className="text-md font-semibold">Options</h2>
                {option("overwrite", "Replace what is different here", "Without this, data that is already on this server stays and is listed.")}
                {source.kind !== "s3" && option("queueMessages", "Copy messages in queues", "Hides them from apps at the source for up to 10 minutes. Stop those apps first.")}
                {source.kind !== "s3" && option("dataLake", "Copy Data Lake permissions", "Only needed when they are not found automatically.")}
            </section>
            {problem && <Problem text={problem} />}
            <div className="flex flex-wrap items-center gap-3">
                <Button size="sm" type="submit" isDisabled={!hasKeys(source)} isLoading={start.isPending} showTextWhileLoading>
                    Check first
                </Button>
                <span className="text-sm text-tertiary">Counts everything and writes nothing.</span>
            </div>
        </form>
    );
}

interface Heading {
    title: string;
    icon: typeof InfoCircle;
    color: string;
    text: string;
}

function headingOf(run: MigrationRun): Heading {
    const { state, isCheck, message, problemCount, items } = run;
    const info = { icon: InfoCircle, color: "text-fg-brand-primary" };
    if (state === "stopping") return { ...info, title: "Stopping", text: "What is being copied right now is finished first." };
    if (state === "running") {
        return isCheck
            ? { ...info, title: "Checking the source", text: "Nothing is written." }
            : { ...info, title: "Copying", text: "You can close this page. The copy goes on." };
    }
    if (state === "failed") {
        const text = message ?? "The migration tool did not say why.";
        return { title: isCheck ? "The check could not run" : "The copy has failed", icon: AlertCircle, color: "text-fg-error-primary", text };
    }
    if (isCheck) {
        if (items.length === 0) return { ...info, title: "There is nothing to copy", text: "The source is empty, or this key cannot list what it has." };
        const left = problemCount > 0 ? ` ${countOf(problemCount, "thing")} cannot be copied. The others can.` : "";
        return { ...info, title: "Ready to copy", text: `Nothing was written yet.${left}` };
    }
    if (state === "stopped") return { ...info, title: "Stopped", text: "What was copied stays here. Go on to copy the rest." };
    const again = "Run it again before you switch your apps, to copy what has changed since.";
    return problemCount > 0
        ? { title: "Finished, but something is missing", icon: AlertTriangle, color: "text-fg-warning-primary", text: `${countOf(problemCount, "thing")} could not be copied. ${again}` }
        : { title: "Finished", icon: CheckCircle, color: "text-fg-success-primary", text: `Everything you chose is here. ${again}` };
}

function Job({ run }: { run: MigrationRun }) {
    const steps = useMigrationSteps(run);
    const { title, icon: Icon, color, text } = headingOf(run);
    const isRunning = isActive(run);
    return (
        <>
            <header className="flex gap-3" role="status">
                <Icon aria-hidden="true" className={cx("mt-0.5 size-5 shrink-0", color)} />
                <div className="min-w-0">
                    <h2 className="text-md font-semibold">{title}</h2>
                    <p className="mt-1 text-sm wrap-anywhere text-tertiary">{text}</p>
                    <p className="mt-1 text-sm wrap-anywhere text-tertiary">
                        From <span className="font-medium text-secondary">{run.source.label}</span>
                    </p>
                </div>
            </header>
            {isRunning && <Progress run={run} />}
            <Numbers run={run} />
            {run.isCheck && run.state === "finished" && run.items.length > 0 ? <Plan run={run} steps={steps} /> : <Actions run={run} steps={steps} />}
            <Problems run={run} />
            {run.notes.length > 0 && (
                <Section title="Good to know">
                    <ul className="flex list-disc flex-col gap-1 pl-5 text-sm wrap-anywhere text-tertiary">
                        {run.notes.map((note, index) => (
                            <li key={index}>{note}</li>
                        ))}
                    </ul>
                </Section>
            )}
            {!run.isCheck && (
                <Section title="Chosen for this copy">
                    <ul className="divide-y divide-secondary rounded-lg ring-1 ring-secondary">
                        {run.items.map((item) => (
                            <ItemRow key={itemKey(item)} item={item} isRunning={isRunning} />
                        ))}
                    </ul>
                </Section>
            )}
        </>
    );
}

const Section = ({ title, children }: { title: string; children: ReactNode }) => (
    <section className="flex flex-col gap-3">
        <h3 className="text-sm font-semibold">{title}</h3>
        {children}
    </section>
);

function Progress({ run }: { run: MigrationRun }) {
    const current = run.items.find(({ state }) => state === "running");
    const share = run.isCheck ? undefined : progressOf(run);
    // Not 100 before it is over.
    const percent = share === undefined ? undefined : Math.min(Math.floor(share * 100), 99);
    return (
        <div className="flex flex-col gap-2">
            <p className="flex justify-between gap-3 text-sm text-secondary">
                <span className="min-w-0 truncate">{current ? `${run.isCheck ? "Counting" : "Copying"} ${current.name}` : "Connecting"}</span>
                {percent !== undefined && <span>{percent}%</span>}
            </p>
            {percent === undefined ? (
                <div role="progressbar" aria-label="Progress" className="h-2 animate-pulse rounded-md bg-fg-brand-primary opacity-50" />
            ) : (
                <ProgressBarBase value={percent} />
            )}
        </div>
    );
}

function Numbers({ run }: { run: MigrationRun }) {
    const { isCheck, units, bytes, problemCount } = run;
    const numbers = [
        [units.toLocaleString("en"), isCheck ? "blobs, entities and files" : "blobs, entities and files done"],
        [formatSize(bytes), isCheck ? "in total" : "copied in this run"],
        [problemCount.toLocaleString("en"), isCheck ? "cannot be copied" : "not copied"],
    ];
    return (
        <dl className="grid gap-3 sm:grid-cols-3">
            {numbers.map(([value, label]) => (
                <div key={label} className="flex flex-col-reverse rounded-lg p-4 ring-1 ring-secondary">
                    <dt className="text-sm text-tertiary">{label}</dt>
                    <dd className="text-lg font-semibold text-primary">{value}</dd>
                </div>
            ))}
        </dl>
    );
}

type Steps = ReturnType<typeof useMigrationSteps>;

/** Shown when the page was loaded again, because then it does not know the keys any more. */
const KeysAgain = ({ steps: { draft, change } }: { steps: Steps }) => (
    <Section title="Enter the source again">
        <p className="-mt-2 text-sm text-tertiary">This page does not keep keys. It needs them to go on.</p>
        <SourceInputs source={draft.source} onChange={(source) => change({ source })} />
    </Section>
);

/** Whether the keys were there when this part of the page came up. Otherwise the fields would vanish while somebody types. */
const useNeedsKeys = (steps: Steps): boolean => useState(!hasKeys(steps.draft.source))[0];

/** After the check: what goes where. */
function Plan({ run, steps }: { run: MigrationRun; steps: Steps }) {
    const { draft, change, start, end, backToForm, problem } = steps;
    const needsKeys = useNeedsKeys(steps);
    const stored = useStored();
    const rows = review(run.items, draft.choices, stored);
    const targets = toTargets(rows, draft.buckets);
    const isWrong = rows.some((row) => row.isWrong);
    return (
        <>
            <Section title="What goes where">
                <p className="-mt-2 text-sm text-tertiary">Choose a container and a folder for each one. Without a change, everything keeps its name.</p>
                <MigrationTargets
                    rows={rows}
                    isS3={run.source.kind === "s3"}
                    draft={draft}
                    isNewContainer={(name) => stored.container !== undefined && !stored.container.has(name)}
                    onChange={change}
                />
            </Section>
            {needsKeys && <KeysAgain steps={steps} />}
            {problem && <Problem text={problem} />}
            <div className="flex flex-wrap gap-3">
                <Button
                    size="sm"
                    isDisabled={isWrong || targets.length === 0 || !hasKeys(draft.source)}
                    isLoading={start.isPending}
                    showTextWhileLoading
                    onPress={() => start.mutate(targets)}
                >
                    {`Copy ${targets.length} of ${rows.length}`}
                </Button>
                <Button size="sm" color="secondary" isLoading={end.isPending} showTextWhileLoading onPress={backToForm}>
                    Change settings
                </Button>
            </div>
        </>
    );
}

const itemKinds: ItemKind[] = ["container", "queue", "table", "share"];
const storedKinds = itemKinds.map((kind) => resourceKindOf[kind]);

/** The names that exist here, for every kind. Undefined until all of one kind are known. */
function useStored(): Record<ItemKind, ReadonlySet<string> | undefined> {
    const names = useNames(useSession().account, storedKinds).lists;
    return Object.fromEntries(itemKinds.map((kind, index) => [kind, names[index] && new Set(names[index].map((name) => sameName(kind, name)))])) as ReturnType<typeof useStored>;
}

function Actions({ run, steps }: { run: MigrationRun; steps: Steps }) {
    const { draft, start, end, backToForm, problem } = steps;
    const needsKeys = useNeedsKeys(steps);
    if (isActive(run)) {
        return (
            <div className="flex flex-col items-start gap-3">
                {problem && <Problem text={problem} />}
                <Button size="sm" color="secondary-destructive" isDisabled={run.state === "stopping"} isLoading={end.isPending} showTextWhileLoading onPress={() => end.mutate()}>
                    Stop
                </Button>
            </div>
        );
    }

    const again = run.state === "stopped" ? "Go on" : run.state === "failed" ? "Try again" : "Run again";
    const isMainStep = run.state !== "finished";
    return (
        <>
            {!run.isCheck && needsKeys && <KeysAgain steps={steps} />}
            {problem && <Problem text={problem} />}
            <div className="flex flex-wrap gap-3">
                {!run.isCheck && (
                    <Button
                        size="sm"
                        color={isMainStep ? "primary" : "secondary"}
                        isDisabled={!hasKeys(draft.source)}
                        isLoading={start.isPending}
                        showTextWhileLoading
                        onPress={() => start.mutate(targetsAgain(run))}
                    >
                        {again}
                    </Button>
                )}
                <Button
                    size="sm"
                    color={run.isCheck ? "primary" : "secondary"}
                    isLoading={end.isPending}
                    showTextWhileLoading
                    onPress={backToForm}
                >
                    {run.isCheck || run.state === "failed" ? "Change settings" : "New migration"}
                </Button>
            </div>
        </>
    );
}

function Problems({ run: { isCheck, problemCount, problems } }: { run: MigrationRun }) {
    if (problemCount === 0) return null;
    return (
        <Section title={isCheck ? "Cannot be copied" : "Not copied"}>
            <ul className="max-h-80 divide-y divide-secondary overflow-y-auto rounded-lg ring-1 ring-secondary">
                {problems.map(({ item, reason }, index) => (
                    <li key={index} className="px-4 py-2.5 text-sm wrap-anywhere">
                        <p className="font-medium text-primary">{item}</p>
                        <p className="text-tertiary">{reason}</p>
                    </li>
                ))}
            </ul>
            <div className="flex flex-wrap items-center gap-3">
                <Button size="sm" color="secondary" iconLeading={Download01} href={problemListUrl()} download="not-copied.txt">
                    Download the list
                </Button>
                {problemCount > problems.length && <span className="text-sm text-tertiary">Only the first {problems.length} are shown here.</span>}
            </div>
        </Section>
    );
}

function ItemRow({ item, isRunning }: { item: MigrationItem; isRunning: boolean }) {
    const { name, to, state, problems } = item;
    const [label, color] =
        state === "failed"
            ? (["Not copied", "error"] as const)
            : state === "done"
              ? problems > 0
                  ? (["Something is missing", "warning"] as const)
                  : (["Done", "success"] as const)
              : state === "running" && isRunning
                ? (["Copying", "brand"] as const)
                : ([isRunning ? "Waiting" : "Not finished", "gray"] as const);
    return (
        <li className="flex items-start justify-between gap-3 px-4 py-2.5 text-sm">
            <div className="min-w-0">
                <p className="font-medium wrap-anywhere text-primary">{name === to ? name : `${name} → ${to}`}</p>
                <p className="text-tertiary">{state === "waiting" ? "–" : amountOf(item)}</p>
            </div>
            <Badge size="sm" type="pill-color" color={color}>
                {label}
            </Badge>
        </li>
    );
}
