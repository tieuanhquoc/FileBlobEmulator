import { call, type Permission, type Role, type Service } from "./session";

/* Users, apps, their keys and permissions, and the stores. Everything about others is only for server admins. */

export interface AccessKey {
    /** Apps use it as the name of the account. */
    name: string;
    store: string;
    created: string;
    lastUsed: string | null;
    /** False when the account key of the server was replaced after this one was made. */
    isUsable: boolean;
}

export interface UserPermission extends Permission {
    id: number;
}

export interface User {
    name: string;
    /** Has only keys and cannot sign in to this page. */
    isApp: boolean;
    isAdmin: boolean;
    isDisabled: boolean;
    created: string;
    /** When they last used this page. Their keys have a time of their own. */
    lastUsed: string | null;
    permissions: UserPermission[];
    keys: AccessKey[];
}

/** Whoever is signed in. Without a name it is the account key, and the keys are those that belong to nobody. */
export type Myself = Pick<User, "isAdmin" | "permissions" | "keys"> & { name: string | null };

export interface StoreUsage {
    name: string;
    isMain: boolean;
    containers: number;
    shares: number;
    queues: number;
    tables: number;
    bytes: number;
}

const userPath = (name: string) => `/api/users/${encodeURIComponent(name)}`;

export const readMyself = (): Promise<Myself> => call("GET", "/api/me");
/** Ends every session of the user, this one too. */
export const changeOwnPassword = (current: string, password: string): Promise<unknown> => call("POST", "/api/me/password", { current, password });

export const readUsers = (): Promise<User[]> => call("GET", "/api/users");
export const createUser = (user: { name: string; isApp: boolean; password?: string; isAdmin: boolean }): Promise<unknown> => call("POST", "/api/users", user);
export const deleteUser = (name: string): Promise<unknown> => call("DELETE", userPath(name));
export const setDisabled = (name: string, isDisabled: boolean): Promise<unknown> => call("POST", `${userPath(name)}/state`, { isDisabled });
/** The user has to choose another one at the next sign-in. */
export const resetPassword = (name: string, password: string): Promise<unknown> => call("POST", `${userPath(name)}/password`, { password });

export const addPermission = (user: string, permission: { store: string; service: Service | null; name: string; role: Role }): Promise<unknown> =>
    call("POST", `${userPath(user)}/permissions`, permission);
export const changeRole = (user: string, id: number, role: Role): Promise<unknown> => call("PUT", `${userPath(user)}/permissions/${id}`, { role });
export const removePermission = (user: string, id: number): Promise<unknown> => call("DELETE", `${userPath(user)}/permissions/${id}`);

/** @param user Left out for one's own keys. */
const keysPath = (user: string | undefined) => `${user === undefined ? "/api/me" : userPath(user)}/keys`;

export interface NewKey {
    name: string;
    store: string;
    /** Never told again. */
    key: string;
}

export const createKey = (user: string | undefined, name: string, store: string): Promise<NewKey> => call("POST", keysPath(user), { name, store });
export const revokeKey = (user: string | undefined, name: string): Promise<unknown> => call("DELETE", `${keysPath(user)}/${encodeURIComponent(name)}`);

export const readStores = (): Promise<StoreUsage[]> => call("GET", "/api/stores");
export const createStore = (name: string): Promise<unknown> => call("POST", "/api/stores", { name });
/** Only works when there is nothing in it. */
export const deleteStore = (name: string): Promise<unknown> => call("DELETE", `/api/stores/${encodeURIComponent(name)}`);
