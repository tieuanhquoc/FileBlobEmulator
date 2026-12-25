import { type FormEvent, useState } from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, HardDrive } from "@untitledui/icons";
import { toProblem } from "@/api/problem";
import { signIn } from "@/api/session";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { FeaturedIcon } from "@/components/foundations/featured-icon/featured-icon";
import { sessionKey } from "@/lib/query-client";

// Browsers call this a secure context: HTTPS, or a server on the same machine.
const isExposed = !window.isSecureContext;

export function SignIn() {
    const client = useQueryClient();
    const [text, setText] = useState("");
    const attempt = useMutation({ mutationFn: signIn, onSuccess: (session) => client.setQueryData(sessionKey, session) });
    const problem = attempt.error && toProblem(attempt.error);

    const submit = (event: FormEvent) => {
        event.preventDefault();
        if (text.trim() && !attempt.isPending) attempt.mutate(text);
    };

    return (
        <main className="flex min-h-full items-center justify-center bg-secondary p-4">
            <form onSubmit={submit} noValidate className="flex w-full max-w-100 flex-col gap-6 rounded-2xl bg-primary p-8 shadow-lg ring-1 ring-secondary">
                <header className="flex flex-col gap-4">
                    <FeaturedIcon icon={HardDrive} size="lg" color="brand" theme="gradient" />
                    <div>
                        <h1 className="text-xl font-semibold text-primary">Sign in to storage</h1>
                        <p className="mt-1 text-sm text-tertiary">Use the key this server was started with.</p>
                    </div>
                </header>
                {isExposed && (
                    <p className="flex gap-2 rounded-lg bg-warning-primary p-3 text-sm text-warning-primary">
                        <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                        This connection is not encrypted. Others in the network can read your key. Turn on HTTPS on the server first.
                    </p>
                )}
                <Input
                    autoFocus
                    size="md"
                    type="password"
                    label="Account key or connection string"
                    autoComplete="off"
                    value={text}
                    onChange={setText}
                    isInvalid={Boolean(problem)}
                    hint={problem ? (problem.status === undefined ? `${problem.title}. ${problem.text}` : problem.text) : undefined}
                    inputClassName="font-mono"
                />
                <Button type="submit" size="md" isDisabled={!text.trim()} isLoading={attempt.isPending} showTextWhileLoading>
                    Sign in
                </Button>
                <p className="text-xs text-tertiary">The key is checked once and is not kept in your browser. Signing in ends when the server restarts, or after 12 hours without use.</p>
            </form>
        </main>
    );
}
