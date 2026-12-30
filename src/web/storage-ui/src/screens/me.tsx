import { useState } from "react";
import { Lock01 } from "@untitledui/icons";
import type { Myself } from "@/api/accounts";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { Button } from "@/components/base/buttons/button";
import { useSession } from "@/lib/session-context";
import { useMyself, useRefreshAccounts } from "@/lib/use-accounts";
import { ErrorMessage } from "@/ui/message";
import { Body, Card, TopBar } from "@/ui/top-bar";
import { AccessPart, KeysPart } from "./account-details";
import { PasswordDialog } from "./password";

const Details = ({ me: { name, isAdmin, permissions, keys } }: { me: Myself }) => (
    <>
        {name === null && <p className="text-sm text-tertiary">You are signed in with the account key in the settings of the server. It always opens everything.</p>}
        {!isAdmin && permissions.length === 0 && (
            <p role="status" className="rounded-lg bg-secondary p-4 text-sm text-secondary ring-1 ring-secondary">
                You have no access yet. Ask a server admin for it.
            </p>
        )}
        <AccessPart isAdmin={isAdmin} permissions={permissions} />
        <KeysPart
            text={name === null ? "These keys belong to nobody, and each one opens its whole store." : "Every key has the same access as you."}
            isAdmin={isAdmin}
            permissions={permissions}
            keys={keys}
        />
    </>
);

export function Me() {
    const { user, isAdmin } = useSession();
    const { data: me, error, refetch, isRefetching } = useMyself();
    const refreshAccounts = useRefreshAccounts();
    const [isChanging, setIsChanging] = useState(false);
    return (
        <>
            <TopBar crumbs={[{ name: isAdmin ? "My account" : "My access and keys" }]} onRefresh={() => void refreshAccounts()} isRefreshing={isRefetching}>
                {user !== null && (
                    <Button size="sm" color="secondary" iconLeading={Lock01} onPress={() => setIsChanging(true)}>
                        Change password
                    </Button>
                )}
            </TopBar>
            <Body>
                <Card className={me && "overflow-y-auto"}>
                    {me ? (
                        <div className="flex w-full max-w-220 flex-col gap-8 p-6">
                            <Details me={me} />
                        </div>
                    ) : error ? (
                        <ErrorMessage error={error} onRetry={() => void refetch()} />
                    ) : (
                        <div className="flex flex-1 items-center justify-center">
                            <LoadingIndicator size="md" />
                        </div>
                    )}
                </Card>
            </Body>
            {isChanging && user !== null && <PasswordDialog user={user} onClose={() => setIsChanging(false)} />}
        </>
    );
}
