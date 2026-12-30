import { useState } from "react";
import { useMutation } from "@tanstack/react-query";
import { Trash01, UserX01 } from "@untitledui/icons";
import { useLocation } from "wouter";
import { deleteUser, resetPassword, setDisabled, type User } from "@/api/accounts";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { Button } from "@/components/base/buttons/button";
import { Input } from "@/components/base/input/input";
import { countOf } from "@/lib/format";
import { useSession } from "@/lib/session-context";
import { showDone, showProblem } from "@/lib/toast";
import { useRefreshAccounts, useUsers } from "@/lib/use-accounts";
import { DeleteDialog } from "@/ui/delete-dialog";
import { FormDialog } from "@/ui/form-dialog";
import { ErrorMessage, Message } from "@/ui/message";
import { Body, Card, TopBar } from "@/ui/top-bar";
import { AccessPart, KeysPart } from "./account-details";
import { minPasswordLength } from "./password";

function ResetPasswordDialog({ user, onClose }: { user: string; onClose: () => void }) {
    const [password, setPassword] = useState("");
    const submit = async () => {
        await resetPassword(user, password);
        showDone("Password saved. Open sessions ended");
    };
    return (
        <FormDialog
            title={`New password for ${user}`}
            text="Whoever is signed in with this name has to sign in again. Keys stay as they are."
            submitLabel="Save password"
            canSubmit={password.length >= minPasswordLength}
            onSubmit={submit}
            onClose={onClose}
        >
            <Input
                size="sm"
                autoFocus
                type="password"
                label="New password"
                value={password}
                onChange={setPassword}
                hint={`At least ${minPasswordLength} characters. It has to be changed at the next sign-in.`}
                autoComplete="new-password"
            />
        </FormDialog>
    );
}

/** What an admin can do to somebody else. The server refuses all of it for oneself. */
function Actions({ user: { name, isApp, isDisabled, keys } }: { user: User }) {
    const refreshAccounts = useRefreshAccounts();
    const [, navigate] = useLocation();
    const [dialog, setDialog] = useState<"password" | "delete">();
    const close = () => setDialog(undefined);
    const turn = useMutation({
        mutationFn: () => setDisabled(name, !isDisabled),
        onSuccess: async () => {
            await refreshAccounts();
            showDone(isDisabled ? "Turned on" : "Turned off. Open sessions ended at once");
        },
        onError: showProblem,
    });
    const remove = async () => {
        await deleteUser(name);
        navigate("/users");
        await refreshAccounts();
        showDone(`Deleted ${name}`);
    };
    return (
        <>
            <Button size="sm" color="secondary" onPress={() => turn.mutate()} isLoading={turn.isPending} showTextWhileLoading>
                {isDisabled ? "Turn on" : "Turn off"}
            </Button>
            {!isApp && (
                <Button size="sm" color="secondary" onPress={() => setDialog("password")}>
                    New password
                </Button>
            )}
            <Button size="sm" color="secondary-destructive" iconLeading={Trash01} onPress={() => setDialog("delete")}>
                Delete
            </Button>
            {dialog === "password" && <ResetPasswordDialog user={name} onClose={close} />}
            {dialog === "delete" && (
                <DeleteDialog
                    title={`Delete ${name}?`}
                    text={`${keys.length > 0 ? `${countOf(keys.length, "key")} of ${name} will not work any more. ` : ""}Data in the stores stays. This cannot be undone.`}
                    submitLabel={isApp ? "Delete app" : "Delete user"}
                    confirmText={name}
                    onDelete={remove}
                    onClose={close}
                />
            )}
        </>
    );
}

export function UserScreen({ name }: { name: string }) {
    const me = useSession().user;
    const { data: users, error, refetch, isRefetching } = useUsers();
    const user = users?.find((other) => other.name === name);
    return (
        <>
            <TopBar crumbs={[{ name: "Users and apps", href: "/users" }, { name }]} onRefresh={() => void refetch()} isRefreshing={isRefetching}>
                {user && user.name !== me && <Actions user={user} />}
            </TopBar>
            <Body>
                <Card className={user && "overflow-y-auto"}>
                    {user ? (
                        <div className="flex w-full max-w-220 flex-col gap-8 p-6">
                            {user.isDisabled && (
                                <p role="status" className="rounded-lg bg-warning-primary p-4 text-sm text-warning-primary">
                                    <span className="font-semibold">Turned off.</span> Its keys and sessions do not work until it is turned on again.
                                </p>
                            )}
                            <AccessPart user={name} isAdmin={user.isAdmin} permissions={user.permissions} />
                            <KeysPart user={name} text={`Every key has the access of ${name}.`} isAdmin={user.isAdmin} permissions={user.permissions} keys={user.keys} />
                        </div>
                    ) : users ? (
                        <Message icon={UserX01} title="Not found" text={`There is no user or app with the name ${name}.`} />
                    ) : error ? (
                        <ErrorMessage error={error} onRetry={() => void refetch()} />
                    ) : (
                        <div className="flex flex-1 items-center justify-center">
                            <LoadingIndicator size="md" />
                        </div>
                    )}
                </Card>
            </Body>
        </>
    );
}
