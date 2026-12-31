import type { Service, Session } from "@/api/session";

type AddressStyle = Pick<Session, "account" | "goesByPath">;

/** An address with the name of a store in its host name is only right for that store. Any other one is the same for all. */
const isNamedAfter = (address: string, account: string): boolean => URL.canParse(address) && new URL(address).hostname.startsWith(`${account.toLowerCase()}.`);

const sharedKey = (service: Service) => `storage-ui-address-${service}`;
const ownKey = (service: Service, account: string) => `${sharedKey(service)}-${account}`;

/** Apart from the gateway, the server knows only its own port. When it is published under another one, the person can say so. */
export const defaultAddress = (session: Session, service: Service): string =>
    session.addresses?.[service] ?? `${location.protocol}//${location.hostname}:${session.ports[service] ?? ""}`;

/** The endpoint for clients. The account comes after the address, unless the host name starts with it or the address is complete. */
export function endpointAt(address: string, { account, goesByPath }: AddressStyle): string {
    const base = address.trim().replace(/\/+$/, "");
    return goesByPath || isNamedAfter(base, account) ? base : `${base}/${account}`;
}

/** The server signs the path with the account in it. The signature is the same for every form of the address. */
export const linkAt = (address: string, style: AddressStyle, path: string): string => endpointAt(address, style) + path.slice(style.account.length + 1);

export function serviceAddress(session: Session, service: Service): string {
    const own = localStorage.getItem(ownKey(service, session.account));
    if (own) return own;
    const shared = localStorage.getItem(sharedKey(service));
    const isOfAnother = shared !== null && session.stores.some(({ name }) => name !== session.account && isNamedAfter(shared, name));
    return shared === null || isOfAnother ? defaultAddress(session, service) : shared;
}

export function setServiceAddress(session: Session, service: Service, address: string): void {
    const trimmed = address.trim().replace(/\/+$/, "");
    const own = ownKey(service, session.account);
    // What was typed last counts, whichever of the two it is.
    localStorage.removeItem(own);
    if (!trimmed || trimmed === defaultAddress(session, service)) localStorage.removeItem(sharedKey(service));
    else localStorage.setItem(isNamedAfter(trimmed, session.account) ? own : sharedKey(service), trimmed);
}

/** Only a complete address may have a path. After any other one comes the account. */
export const isAddress = (text: string, { goesByPath }: AddressStyle): boolean =>
    (goesByPath ? /^https?:\/\/[^\s/?#]+(\/[^\s?#]*)?$/ : /^https?:\/\/[^\s/?#]+\/?$/).test(text.trim());

export const publicBlobUrl = (session: Session, container: string, blob: string): string =>
    `${endpointAt(serviceAddress(session, "blob"), session)}/${container}/${blob.split("/").map(encodeURIComponent).join("/")}`;
