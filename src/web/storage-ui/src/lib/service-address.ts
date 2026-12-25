import type { Session } from "@/api/session";

export type Service = keyof Session["ports"];

const storageKey = (service: Service) => `storage-ui-address-${service}`;

/** The server knows only its own port. When it is published under another one, the person can say so. */
export const defaultAddress = (session: Session, service: Service): string =>
    `${location.protocol}//${location.hostname}:${session.ports[service] ?? ""}`;

export const serviceAddress = (session: Session, service: Service): string =>
    localStorage.getItem(storageKey(service)) ?? defaultAddress(session, service);

export function setServiceAddress(session: Session, service: Service, address: string): void {
    const trimmed = address.trim().replace(/\/+$/, "");
    if (!trimmed || trimmed === defaultAddress(session, service)) localStorage.removeItem(storageKey(service));
    else localStorage.setItem(storageKey(service), trimmed);
}

export const isAddress = (text: string): boolean => /^https?:\/\/[^\s/?#]+\/?$/.test(text.trim());

export const publicBlobUrl = (session: Session, container: string, blob: string): string =>
    `${serviceAddress(session, "blob")}/${session.account}/${container}/${blob.split("/").map(encodeURIComponent).join("/")}`;
