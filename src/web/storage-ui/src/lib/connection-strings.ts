import type { Service, Session } from "@/api/session";
import { endpointAt, serviceAddress } from "./service-address";

/** `label` is a part of connection strings, `title` is what people read. */
export const services: { id: Service; label: string; title: string }[] = [
    { id: "blob", label: "Blob", title: "Blobs" },
    { id: "queue", label: "Queue", title: "Queues" },
    { id: "table", label: "Table", title: "Tables" },
    { id: "file", label: "File", title: "File shares" },
];

export interface ConnectionStrings {
    /** For everything, except for file shares when they need their own. */
    main: string;
    /** When the gateway goes by the path, the name of the account says which service is meant. */
    byService: { id: Service; label: string; title: string; text: string }[];
}

/**
 * @param session The open store decides which endpoints these are.
 * @param accountName Name of the store together with the account key, or the name of another key.
 */
export function connectionStringsOf(session: Session, accountName: string, key: string, addressOf = (service: Service) => serviceAddress(session, service)): ConnectionStrings {
    const endpoint = (id: Service) => endpointAt(addressOf(id), session);
    const write = (account: string, endpoints: string[]) =>
        [`DefaultEndpointsProtocol=${location.protocol.replace(":", "")}`, `AccountName=${account}`, `AccountKey=${key}`, ...endpoints, ""].join(";");
    const { goesByPath } = session;
    return {
        main: write(
            accountName,
            // By the path, file shares are only found with the name below.
            services.filter(({ id }) => !goesByPath || id !== "file").map(({ id, label }) => `${label}Endpoint=${endpoint(id)}`),
        ),
        byService: goesByPath
            ? services
                  .filter(({ id }) => id !== "blob")
                  .map((service) => ({ ...service, text: write(`${accountName}-${service.id}`, [`${service.label}Endpoint=${endpoint("blob")}`]) }))
            : [],
    };
}
