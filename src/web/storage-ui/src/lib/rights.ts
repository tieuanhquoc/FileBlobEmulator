import type { Permission, Role, Service, Session } from "@/api/session";

/* The server decides about every request. This only keeps the page from offering what would be refused. */

export const roles: Role[] = ["Reader", "Writer", "Manager"];

type Rights = Pick<Session, "permissions" | "account">;

/** The name of a permission is one name, the beginning of names with a star at the end, or only the star. */
export function covers(pattern: string, name: string): boolean {
    // Names of tables do not depend on case, and in all others there are no upper-case letters.
    const [wanted, actual] = [pattern.toLowerCase(), name.toLowerCase()];
    return wanted.endsWith("*") ? actual.startsWith(wanted.slice(0, -1)) : actual === wanted;
}

/** Services by the name of what is in them. Null means all. */
export const servicePlurals: Record<Service, string> = { blob: "Containers", file: "File shares", queue: "Queues", table: "Tables" };

/** What a permission is about, in words. */
export function describe({ service, name }: Pick<Permission, "service" | "name">): string {
    const plural = service && servicePlurals[service];
    if (name === "*") return plural ? `All ${plural.toLowerCase()}` : "The whole store";
    if (name.endsWith("*")) return plural ? `${plural} that start with ${name.slice(0, -1)}` : `Everything that starts with ${name.slice(0, -1)}`;
    return `${plural ?? "Everything"} / ${name}`;
}

const permissionsFor = ({ permissions, account }: Rights, service: Service): Permission[] =>
    permissions?.filter((permission) => permission.store === account && (permission.service === null || permission.service === service)) ?? [];

/** What somebody may do with a container, file share, queue or table of the open store. */
export function roleFor(session: Rights, service: Service, name: string): Role | undefined {
    // Admins have no list, because they may do everything.
    if (session.permissions === null) return "Manager";
    const found = permissionsFor(session, service).filter((permission) => covers(permission.name, name));
    return roles.findLast((role) => found.some((permission) => permission.role === role));
}

export const includes = (role: Role | undefined, needed: Role): boolean => role !== undefined && roles.indexOf(role) >= roles.indexOf(needed);

/** Whether there is anything to see in a service. */
export const reaches = (session: Rights, service: Service): boolean => session.permissions === null || permissionsFor(session, service).length > 0;

/** Whether there are names that somebody may create. A permission for one name is there for what exists already. */
export const canCreateIn = (session: Rights, service: Service): boolean =>
    session.permissions === null || permissionsFor(session, service).some(({ name, role }) => role === "Manager" && name.endsWith("*"));
