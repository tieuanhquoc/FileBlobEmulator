import { type FormEvent, type ReactNode, useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { AlertTriangle, HardDrive } from "@untitledui/icons";
import { toProblem } from "@/api/problem";
import { type SignedIn, signInAsUser, signInWithKey } from "@/api/session";
import { Tabs } from "@/components/application/tabs/tabs";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { FeaturedIcon } from "@/components/foundations/featured-icon/featured-icon";
import { showSession } from "@/lib/query-client";

// Browsers call this a secure context: HTTPS, or a server on the same machine.
const isExposed = !window.isSecureContext;

/** The card in the middle of the page, for everything that comes before the storage. */
export const EntryCard = ({ title, text, children }: { title: string; text: string; children: ReactNode }) => (
    <main className="flex min-h-full items-center justify-center bg-secondary p-4">
        <div className="flex w-full max-w-100 flex-col gap-6 rounded-2xl bg-primary p-8 shadow-lg ring-1 ring-secondary">
            <header className="flex flex-col gap-4">
                <FeaturedIcon icon={HardDrive} size="lg" color="brand" theme="gradient" />
                <div>
                    <h1 className="text-xl font-semibold text-primary">{title}</h1>
                    <p className="mt-1 text-sm text-tertiary">{text}</p>
                </div>
            </header>
            {isExposed && (
                <p className="flex gap-2 rounded-lg bg-warning-primary p-3 text-sm text-warning-primary">
                    <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                    This connection is not encrypted. Others in the network can read what you enter here. Turn on HTTPS on the server first.
                </p>
            )}
            {children}
        </div>
    </main>
);

export function textOf(error: unknown): string | undefined {
    if (!error) return undefined;
    const { title, text, status } = toProblem(error);
    return status === undefined ? `${title}. ${text}` : text;
}

type Way = "user" | "key";
const wayKey = "storage-ui-sign-in";

const ways: { id: Way; label: string }[] = [
    { id: "user", label: "Name and password" },
    { id: "key", label: "Account key" },
];

function useSignIn(way: Way, send: () => Promise<SignedIn | null>) {
    return useMutation({
        mutationFn: send,
        onSuccess: (signedIn) => {
            // Most people always use the same one.
            localStorage.setItem(wayKey, way);
            return showSession(signedIn);
        },
    });
}

const formStyle = "flex flex-col gap-5";

function UserForm() {
    const [name, setName] = useState("");
    const [password, setPassword] = useState("");
    const attempt = useSignIn("user", () => signInAsUser(name.trim(), password));
    const isFilled = Boolean(name.trim() && password);
    const submit = (event: FormEvent) => {
        event.preventDefault();
        if (isFilled && !attempt.isPending) attempt.mutate();
    };
    return (
        <form onSubmit={submit} noValidate className={formStyle}>
            <Input autoFocus size="md" label="Name" autoComplete="username" spellCheck="false" value={name} onChange={setName} />
            <Input
                size="md"
                type="password"
                label="Password"
                autoComplete="current-password"
                value={password}
                onChange={setPassword}
                isInvalid={attempt.isError}
                hint={textOf(attempt.error)}
            />
            <Button type="submit" size="md" isDisabled={!isFilled} isLoading={attempt.isPending} showTextWhileLoading>
                Sign in
            </Button>
        </form>
    );
}

function KeyForm() {
    const [text, setText] = useState("");
    const attempt = useSignIn("key", () => signInWithKey(text));
    const submit = (event: FormEvent) => {
        event.preventDefault();
        if (text.trim() && !attempt.isPending) attempt.mutate();
    };
    return (
        <form onSubmit={submit} noValidate className={formStyle}>
            <Input
                autoFocus
                size="md"
                type="password"
                label="Account key or connection string"
                autoComplete="off"
                value={text}
                onChange={setText}
                isInvalid={attempt.isError}
                hint={textOf(attempt.error) ?? "The key in the settings of the server. It is checked once and is not kept in your browser."}
                inputClassName="font-mono"
            />
            <Button type="submit" size="md" isDisabled={!text.trim()} isLoading={attempt.isPending} showTextWhileLoading>
                Sign in
            </Button>
        </form>
    );
}

export function SignIn() {
    const [way, setWay] = useState<Way>(() => (localStorage.getItem(wayKey) === "key" ? "key" : "user"));
    return (
        <EntryCard title="Sign in to storage" text="A server admin gives you a name and a password.">
            <Tabs selectedKey={way} onSelectionChange={(key) => setWay(key as Way)} className="gap-5">
                <Tabs.List aria-label="Way to sign in" type="button-border" size="sm" fullWidth items={ways}>
                    {(tab) => <Tabs.Item {...tab} />}
                </Tabs.List>
                <Tabs.Panel id="user">
                    <UserForm />
                </Tabs.Panel>
                <Tabs.Panel id="key">
                    <KeyForm />
                </Tabs.Panel>
            </Tabs>
            <p className="text-xs text-tertiary">Signing in ends when the server restarts, or after 12 hours without use.</p>
        </EntryCard>
    );
}
