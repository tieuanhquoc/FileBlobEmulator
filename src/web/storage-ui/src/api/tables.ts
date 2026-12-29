import { serverUrl } from "@/lib/base-path";
import { pageSize as defaultPageSize, type Page } from "./blobs";
import { type Entity, parseKeepingNumbers, toEntity, toJson } from "./entity";
import { request, RequestError } from "./problem";

const entityPageSize = 100;

const serviceUrl = (account: string) => `${serverUrl("/api/table")}/${account}`;
const quote = (text: string) => encodeURIComponent(`'${text.replaceAll("'", "''")}'`);
const entityUrl = (account: string, table: string, { partitionKey, rowKey }: Pick<Entity, "partitionKey" | "rowKey">) =>
    `${serviceUrl(account)}/${table}(PartitionKey=${quote(partitionKey)},RowKey=${quote(rowKey)})`;

interface Call {
    method?: string;
    query?: Record<string, string | undefined>;
    body?: string;
    etag?: string;
    signal?: AbortSignal;
}

async function call(url: string, { method = "GET", query = {}, body, etag, signal }: Call = {}): Promise<{ json: Record<string, unknown>; headers: Headers }> {
    const parameters = Object.entries(query).flatMap(([name, value]) => (value ? [`${name}=${encodeURIComponent(value)}`] : []));
    const response = await request(parameters.length ? `${url}?${parameters.join("&")}` : url, {
        method,
        body,
        signal,
        cache: "no-store",
        headers: {
            Accept: "application/json;odata=minimalmetadata",
            DataServiceVersion: "3.0",
            "x-ms-version": "2019-02-02",
            ...(body === undefined ? {} : { "Content-Type": "application/json", Prefer: "return-no-content" }),
            ...(etag === undefined ? {} : { "If-Match": etag }),
        },
    });
    const text = await response.text();
    const json = (text ? parseKeepingNumbers(text) : {}) as Record<string, unknown>;
    if (!response.ok) {
        const error = json["odata.error"] as { code?: string; message?: { value?: string } } | undefined;
        throw new RequestError(error?.message?.value ?? "", response.status, error?.code);
    }
    return { json, headers: response.headers };
}

export async function listTables(account: string, prefix: string, next?: string, signal?: AbortSignal): Promise<Page<{ name: string }>> {
    // "~" comes after every letter and digit, so this is everything that starts with the prefix.
    const filter = /^[A-Za-z0-9]+$/.test(prefix) ? `TableName ge '${prefix}' and TableName lt '${prefix}~'` : undefined;
    if (prefix && !filter) return { items: [] };
    const query = { $filter: filter, $top: String(defaultPageSize), NextTableName: next };
    const { json, headers } = await call(`${serviceUrl(account)}/Tables`, { query, signal });
    const items = (json["value"] as { TableName: string }[]).map(({ TableName }) => ({ name: TableName }));
    return { items, next: headers.get("x-ms-continuation-NextTableName") ?? undefined };
}

export async function createTable(account: string, name: string): Promise<void> {
    await call(`${serviceUrl(account)}/Tables`, { method: "POST", body: JSON.stringify({ TableName: name }) });
}

export async function deleteTable(account: string, name: string): Promise<void> {
    await call(`${serviceUrl(account)}/Tables(${quote(name)})`, { method: "DELETE" });
}

export async function queryEntities(account: string, table: string, filter: string, next?: string, signal?: AbortSignal): Promise<Page<Entity>> {
    const [NextPartitionKey, NextRowKey] = next ? (JSON.parse(next) as string[]) : [];
    const query = { $filter: filter, $top: String(entityPageSize), NextPartitionKey, NextRowKey };
    const { json, headers } = await call(`${serviceUrl(account)}/${table}()`, { query, signal });
    const keys = ["x-ms-continuation-NextPartitionKey", "x-ms-continuation-NextRowKey"].map((name) => headers.get(name) ?? "");
    return { items: (json["value"] as Record<string, unknown>[]).map(toEntity), next: keys[0] ? JSON.stringify(keys) : undefined };
}

export async function insertEntity(account: string, table: string, entity: Omit<Entity, "etag" | "timestamp">): Promise<void> {
    await call(`${serviceUrl(account)}/${table}`, { method: "POST", body: toJson(entity) });
}

/** Replaces the whole entity, so that removed properties are gone. Fails when someone else changed it meanwhile. */
export async function replaceEntity(account: string, table: string, entity: Entity): Promise<void> {
    await call(entityUrl(account, table, entity), { method: "PUT", body: toJson(entity), etag: entity.etag });
}

export async function deleteEntity(account: string, table: string, entity: Entity): Promise<void> {
    await call(entityUrl(account, table, entity), { method: "DELETE", etag: entity.etag });
}
