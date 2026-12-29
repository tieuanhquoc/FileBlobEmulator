import { useState } from "react";
import { Input } from "@/components/base/input/input";
import { defaultAddress, endpointAt, isAddress, type Service, serviceAddress, setServiceAddress } from "@/lib/service-address";
import { useSession } from "@/lib/session-context";
import { CopyField } from "@/ui/copy-field";
import { Body, Card, TopBar } from "@/ui/top-bar";

/** `label` is a part of connection strings, `title` is what people read. */
const services: { id: Service; label: string; title: string }[] = [
    { id: "blob", label: "Blob", title: "Blobs" },
    { id: "queue", label: "Queue", title: "Queues" },
    { id: "table", label: "Table", title: "Tables" },
    { id: "file", label: "File", title: "File shares" },
];

export function Connection() {
    const session = useSession();
    const [addresses, setAddresses] = useState(() => Object.fromEntries(services.map(({ id }) => [id, serviceAddress(session, id)])) as Record<Service, string>);
    const endpoint = (id: Service) => endpointAt(addresses[id], session);
    const connectionString = (account: string, endpoints: string[]) =>
        [`DefaultEndpointsProtocol=${location.protocol.replace(":", "")}`, `AccountName=${account}`, "AccountKey=<your key>", ...endpoints, ""].join(";");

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
                                    Blobs and file shares have the same address here. An app that uses file shares also needs {session.account}-file as the name of the account.
                                </p>
                            )}
                        </section>
                        <section className="flex flex-col gap-3">
                            <header>
                                <h2 className="text-md font-semibold">Connection string</h2>
                                <p className="mt-1 text-sm text-tertiary">Put your account key in place of &lt;your key&gt;. This page does not know it.</p>
                            </header>
                            <CopyField
                                text={connectionString(
                                    session.account,
                                    // By the path, file shares are only found with the name below.
                                    services.filter(({ id }) => !session.goesByPath || id !== "file").map(({ id, label }) => `${label}Endpoint=${endpoint(id)}`),
                                )}
                                label="connection string"
                            />
                        </section>
                        {session.goesByPath && (
                            <section className="flex flex-col gap-3">
                                <header>
                                    <h2 className="text-md font-semibold">File shares, and queues and tables in .NET</h2>
                                    <p className="mt-1 text-sm text-tertiary">
                                        Here the name of the account says which service is meant, and the key is the same. File shares need this in every language. The SDK for .NET
                                        needs it for queues and tables too, because it loses the path of an address.
                                    </p>
                                </header>
                                {services
                                    .filter(({ id }) => id !== "blob")
                                    .map(({ id, label, title }) => (
                                        <CopyField
                                            key={id}
                                            title={title}
                                            text={connectionString(`${session.account}-${id}`, [`${label}Endpoint=${endpoint("blob")}`])}
                                            label={`${label} connection string`}
                                        />
                                    ))}
                            </section>
                        )}
                    </div>
                </Card>
            </Body>
        </>
    );
}
