import { useState } from "react";
import { Link } from "wouter";
import { Input } from "@/components/base/input/input";
import type { Service } from "@/api/session";
import { connectionStringsOf, services } from "@/lib/connection-strings";
import { defaultAddress, endpointAt, isAddress, serviceAddress, setServiceAddress } from "@/lib/service-address";
import { useSession } from "@/lib/session-context";
import { CopyField } from "@/ui/copy-field";
import { Body, Card, TopBar } from "@/ui/top-bar";

export function Connection() {
    const session = useSession();
    const [addresses, setAddresses] = useState(() => Object.fromEntries(services.map(({ id }) => [id, serviceAddress(session, id)])) as Record<Service, string>);
    const endpoint = (id: Service) => endpointAt(addresses[id], session);
    // Only the account key goes with the name of the store. Any other key is found by its own name.
    const accountName = session.isAdmin ? session.account : "<name of your key>";
    const { main, byService } = connectionStringsOf(session, accountName, "<your key>", (id) => addresses[id]);

    const change = (id: Service, address: string) => {
        setAddresses((previous) => ({ ...previous, [id]: address }));
        if (!address.trim() || isAddress(address, session)) setServiceAddress(session, id, address);
    };
    const isWrong = (id: Service) => addresses[id].trim() !== "" && !isAddress(addresses[id], session);

    return (
        <>
            <TopBar crumbs={[{ name: "Connection" }]} />
            <Body>
                <Card className="overflow-y-auto">
                    <div className="flex w-full max-w-170 flex-col gap-10 p-6">
                        <section className="flex flex-col gap-4">
                            <header>
                                <h2 className="text-md font-semibold">Addresses</h2>
                                <p className="mt-1 text-sm text-tertiary">
                                    Change them when apps reach this server in another way, for example through other ports of Docker. This browser remembers it, the server
                                    is not changed.
                                </p>
                            </header>
                            {services.map(({ id, label }) => (
                                <Input
                                    key={id}
                                    size="sm"
                                    label={`${label} service`}
                                    placeholder={defaultAddress(session, id)}
                                    value={addresses[id]}
                                    onChange={(address) => change(id, address)}
                                    isInvalid={isWrong(id)}
                                    hint={isWrong(id) ? "Write it like http://storage.example.com:10000" : undefined}
                                />
                            ))}
                        </section>
                        <section className="flex flex-col gap-3">
                            <header>
                                <h2 className="text-md font-semibold">Endpoints</h2>
                                <p className="mt-1 text-sm text-tertiary">Use these in an Azure SDK, the Azure CLI or Storage Explorer.</p>
                            </header>
                            {services.map(({ id, label, title }) => (
                                <CopyField key={id} text={endpoint(id)} label={`${label} endpoint`} title={title} />
                            ))}
                            {session.goesByPath && (
                                <p className="text-sm text-tertiary">
                                    Blobs and file shares have the same address here. An app that uses file shares also needs {accountName}-file as the name of the account.
                                </p>
                            )}
                        </section>
                        <section className="flex flex-col gap-3">
                            <header>
                                <h2 className="text-md font-semibold">Connection string</h2>
                                <p className="mt-1 text-sm text-tertiary">
                                    {session.isAdmin
                                        ? "Put the account key of the server in place of <your key>. This page does not know it. "
                                        : "Put the name and the text of one of your keys in here. "}
                                    A key for one app, with a complete connection string, is made at{" "}
                                    <Link href="/me" className="rounded font-medium text-brand-secondary outline-focus-ring hover:underline focus-visible:outline-2">
                                        {session.isAdmin ? "My account" : "My access and keys"}
                                    </Link>
                                    .
                                </p>
                            </header>
                            <CopyField text={main} label="connection string" />
                        </section>
                        {byService.length > 0 && (
                            <section className="flex flex-col gap-3">
                                <header>
                                    <h2 className="text-md font-semibold">File shares, and queues and tables in .NET</h2>
                                    <p className="mt-1 text-sm text-tertiary">
                                        Here the name of the account says which service is meant, and the key is the same. File shares need this in every language. The SDK for .NET
                                        needs it for queues and tables too, because it loses the path of an address.
                                    </p>
                                </header>
                                {byService.map(({ id, label, title, text }) => (
                                    <CopyField key={id} title={title} text={text} label={`${label} connection string`} />
                                ))}
                            </section>
                        )}
                    </div>
                </Card>
            </Body>
        </>
    );
}
