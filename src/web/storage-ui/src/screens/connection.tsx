import { useState } from "react";
import { Input } from "@/components/base/input/input";
import { defaultAddress, isAddress, type Service, serviceAddress, setServiceAddress } from "@/lib/service-address";
import { useSession } from "@/lib/session-context";
import { CopyField } from "@/ui/copy-field";
import { Body, Card, TopBar } from "@/ui/top-bar";

const services: { id: Service; label: string }[] = [
    { id: "blob", label: "Blob" },
    { id: "queue", label: "Queue" },
    { id: "table", label: "Table" },
];

export function Connection() {
    const session = useSession();
    const [addresses, setAddresses] = useState(() => Object.fromEntries(services.map(({ id }) => [id, serviceAddress(session, id)])) as Record<Service, string>);
    const endpoint = (id: Service) => `${addresses[id].trim().replace(/\/+$/, "")}/${session.account}`;
    const connectionString = [
        `DefaultEndpointsProtocol=${location.protocol.replace(":", "")}`,
        `AccountName=${session.account}`,
        "AccountKey=<your key>",
        ...services.map(({ id, label }) => `${label}Endpoint=${endpoint(id)}`),
        "",
    ].join(";");

    const change = (id: Service, address: string) => {
        setAddresses((previous) => ({ ...previous, [id]: address }));
        if (!address.trim() || isAddress(address)) setServiceAddress(session, id, address);
    };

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
                                    isInvalid={addresses[id].trim() !== "" && !isAddress(addresses[id])}
                                    hint={addresses[id].trim() !== "" && !isAddress(addresses[id]) ? "Write it like http://storage.example.com:10000" : undefined}
                                />
                            ))}
                        </section>
                        <section className="flex flex-col gap-3">
                            <header>
                                <h2 className="text-md font-semibold">Endpoints</h2>
                                <p className="mt-1 text-sm text-tertiary">Use these in an Azure SDK, the Azure CLI or Storage Explorer.</p>
                            </header>
                            {services.map(({ id, label }) => (
                                <CopyField key={id} text={endpoint(id)} label={`${label} endpoint`} />
                            ))}
                        </section>
                        <section className="flex flex-col gap-3">
                            <header>
                                <h2 className="text-md font-semibold">Connection string</h2>
                                <p className="mt-1 text-sm text-tertiary">Put your account key in place of &lt;your key&gt;. This page does not know it.</p>
                            </header>
                            <CopyField text={connectionString} label="connection string" />
                        </section>
                    </div>
                </Card>
            </Body>
        </>
    );
}
