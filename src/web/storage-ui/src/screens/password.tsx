import { type FormEvent, useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { changeOwnPassword } from "@/api/accounts";
import { signOut } from "@/api/session";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { refreshSession, showSession } from "@/lib/query-client";
import { showDone, showProblem } from "@/lib/toast";
import { FormDialog } from "@/ui/form-dialog";
import { EntryCard, textOf } from "./sign-in";

export const minPasswordLength = 10;

/** The fields for one's own password, and what is typed there. */
function useNewPassword(user: string) {
    const [current, setCurrent] = useState("");
    const [password, setPassword] = useState("");
    const [again, setAgain] = useState("");
    const isDifferent = again !== "" && again !== password;
    return {
        canSave: current !== "" && password.length >= minPasswordLength && again === password,
        save: async () => {
            await changeOwnPassword(current, password);
            // That has ended every other session of the user. This one goes on, but may not have to change the password any more.
            await refreshSession();
            showDone("Password changed");
        },
        fields: (
            <>
                {/* Password managers look for the name next to the password. */}
                <input type="text" name="username" autoComplete="username" value={user} readOnly hidden />
                <Input size="sm" autoFocus type="password" label="Current password" autoComplete="current-password" value={current} onChange={setCurrent} />
                <Input
                    size="sm"
                    type="password"
                    label="New password"
                    autoComplete="new-password"
                    value={password}
                    onChange={setPassword}
                    hint={`At least ${minPasswordLength} characters.`}
                />
                <Input
                    size="sm"
                    type="password"
                    label="New password again"
                    autoComplete="new-password"
                    value={again}
                    onChange={setAgain}
                    isInvalid={isDifferent}
                    hint={isDifferent ? "This is not the same password." : undefined}
                />
            </>
        ),
    };
}

/** Somebody else chose the password that was used, so nothing is shown before the person has one of their own. */
export function FirstPassword({ user }: { user: string }) {
    const { canSave, save, fields } = useNewPassword(user);
    const attempt = useMutation({ mutationFn: save });
    const leave = useMutation({ mutationFn: signOut, onSuccess: () => showSession(null), onError: showProblem });
    const submit = (event: FormEvent) => {
        event.preventDefault();
        if (canSave && !attempt.isPending) attempt.mutate();
    };
    return (
        <EntryCard title="Choose your own password" text={`Welcome, ${user}. Whoever gave you the first password knows it, so replace it now.`}>
            <form onSubmit={submit} noValidate className="flex flex-col gap-5">
                {fields}
                {attempt.error && (
                    <p role="alert" className="text-sm wrap-anywhere text-error-primary">
                        {textOf(attempt.error)}
                    </p>
                )}
                <Button type="submit" size="md" isDisabled={!canSave} isLoading={attempt.isPending} showTextWhileLoading>
                    Save password
                </Button>
                <Button size="sm" color="link-gray" onPress={() => leave.mutate()}>
                    Sign out
                </Button>
            </form>
        </EntryCard>
    );
}

export function PasswordDialog({ user, onClose }: { user: string; onClose: () => void }) {
    const { canSave, save, fields } = useNewPassword(user);
    return (
        <FormDialog
            title="Change password"
            text="Everyone who is signed in with your name has to sign in again. Your keys stay as they are."
            submitLabel="Save password"
            canSubmit={canSave}
            onSubmit={save}
            onClose={onClose}
        >
            {fields}
        </FormDialog>
    );
}
