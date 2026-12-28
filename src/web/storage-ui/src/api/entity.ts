/** Types of the Table service. */
export const edmTypes = ["String", "Int32", "Int64", "Double", "Boolean", "DateTime", "Guid", "Binary"] as const;
export type EdmType = (typeof edmTypes)[number];

/** The value is kept as the text the server sent, so nothing is rounded on the way through the page. */
export interface EdmValue {
    type: EdmType;
    text: string;
}

export interface Entity {
    partitionKey: string;
    rowKey: string;
    etag: string;
    timestamp: string;
    properties: Record<string, EdmValue>;
}

const systemNames = new Set(["PartitionKey", "RowKey", "Timestamp"]);
export const isSystemName = (name: string): boolean => systemNames.has(name);

interface JsonNumber {
    number: string;
}

/**
 * Reads JSON without turning numbers into numbers. For JavaScript 3.0 and 3 are the same, for the Table service one is a
 * Double and the other an Int32. The Azure SDK loses this difference and would change the type when an entity is saved.
 */
export function parseKeepingNumbers(json: string): unknown {
    const marked = json.replace(/"(?:[^"\\]|\\.)*"|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/g, (token) =>
        token.startsWith('"') ? token : `{"number":"${token}"}`,
    );
    return JSON.parse(marked);
}

const isJsonNumber = (value: unknown): value is JsonNumber => typeof value === "object" && value !== null && "number" in value;

function toValue(value: unknown, annotation: unknown): EdmValue | null {
    if (value === null || value === undefined) return null;
    const type = typeof annotation === "string" ? (annotation.replace("Edm.", "") as EdmType) : undefined;
    if (isJsonNumber(value)) return { type: type ?? (/^-?\d+$/.test(value.number) ? "Int32" : "Double"), text: value.number };
    if (typeof value === "boolean") return { type: "Boolean", text: String(value) };
    return { type: type ?? "String", text: String(value) };
}

export function toEntity(json: Record<string, unknown>): Entity {
    const properties: Entity["properties"] = {};
    for (const [name, raw] of Object.entries(json)) {
        if (name.startsWith("odata.") || name.endsWith("@odata.type") || isSystemName(name)) continue;
        const value = toValue(raw, json[`${name}@odata.type`]);
        if (value) properties[name] = value;
    }
    return {
        partitionKey: String(json["PartitionKey"]),
        rowKey: String(json["RowKey"]),
        etag: String(json["odata.etag"] ?? ""),
        timestamp: String(json["Timestamp"] ?? ""),
        properties,
    };
}

export function toJson({ partitionKey, rowKey, properties }: Pick<Entity, "partitionKey" | "rowKey" | "properties">): string {
    const json: Record<string, unknown> = { PartitionKey: partitionKey, RowKey: rowKey };
    for (const [name, { type, text }] of Object.entries(properties)) {
        if (type === "String") json[name] = text;
        else if (type === "Boolean") json[name] = text === "true";
        else {
            // With its type next to it, a number may be sent as text.
            json[`${name}@odata.type`] = `Edm.${type}`;
            json[name] = text;
        }
    }
    return JSON.stringify(json);
}

const inRange = (text: string, low: bigint, high: bigint) => /^-?\d+$/.test(text) && BigInt(text) >= low && BigInt(text) <= high;

const checks: Record<EdmType, (text: string) => boolean> = {
    String: () => true,
    Int32: (text) => inRange(text, -(2n ** 31n), 2n ** 31n - 1n),
    Int64: (text) => inRange(text, -(2n ** 63n), 2n ** 63n - 1n),
    Double: (text) => /^-?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/.test(text) || ["NaN", "Infinity", "-Infinity"].includes(text),
    Boolean: (text) => text === "true" || text === "false",
    DateTime: (text) => /^\d{4}-\d\d-\d\d(T\d\d:\d\d(:\d\d(\.\d{1,7})?)?(Z|[+-]\d\d:\d\d)?)?$/.test(text) && !Number.isNaN(Date.parse(text)),
    Guid: (text) => /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(text),
    Binary: (text) => /^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/.test(text),
};

export const examples: Record<EdmType, string> = {
    String: "Text",
    Int32: "42",
    Int64: "9007199254740993",
    Double: "12.5",
    Boolean: "true or false",
    DateTime: "2026-12-25T08:00:00Z",
    Guid: "c9da6455-213d-42c9-9a79-3e9149a57833",
    Binary: "Base64, for example AAEC",
};

export const isValid = ({ type, text }: EdmValue): boolean => checks[type](text);
