import type { Session } from "@/api/session";

export type Service = keyof Session["ports"];

type AddressStyle = Pick<Session, "account" | "goesByPath">;

const storageKey = (service: Service) => `storage-ui-address-${service}`;

/** Apart from the gateway, the server knows only its own port. When it is published under another one, the person can say so. */
export const defaultAddress = (session: Session, service: Service): string =>
    session.addresses?.[service] ?? `${location.protocol}//${location.hostname}:${session.ports[service] ?? ""}`;

/** The endpoint for clients. The account comes after the address, unless the host name starts with it or the address is complete. */
export function endpointAt(address: string, { account, goesByPath }: AddressStyle): string {
    const base = address.trim().replace(/\/+$/, "");
    const isInName = URL.canParse(base) && new URL(base).hostname.startsWith(`${account.toLowerCase()}.`);
    return goesByPath || isInName ? base : `${base}/${account}`;
}

/** The server signs the path with the account in it. The signature is the same for every form of the address. */
export const linkAt = (address: string, style: AddressStyle, path: string): string => endpointAt(address, style) + path.slice(style.account.length + 1);

export const serviceAddress = (session: Session, service: Service): string =>
    localStorage.getItem(storageKey(service)) ?? defaultAddress(session, service);

export function setServiceAddress(session: Session, service: Service, address: string): void {
    const trimmed = address.trim().replace(/\/+$/, "");
    if (!trimmed || trimmed === defaultAddress(session, service)) localStorage.removeItem(storageKey(service));
    else localStorage.setItem(storageKey(service), trimmed);
}

/** Only a complete address may have a path. After any other one comes the account. */
export const isAddress = (text: string, { goesByPath }: AddressStyle): boolean =>
    (goesByPath ? /^https?:\/\/[^\s/?#]+(\/[^\s?#]*)?$/ : /^https?:\/\/[^\s/?#]+\/?$/).test(text.trim());

export const publicBlobUrl = (session: Session, container: string, blob: string): string =>
    `${endpointAt(serviceAddress(session, "blob"), session)}/${container}/${blob.split("/").map(encodeURIComponent).join("/")}`;
