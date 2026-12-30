import { type ReactNode, useState } from "react";
import { Plus, Trash01, X } from "@untitledui/icons";
import { type EdmType, edmTypes, type Entity, examples, isSystemName, isValid } from "@/api/entity";
import { insertEntity, replaceEntity } from "@/api/tables";
import { Button } from "@/components/base/buttons/button";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { Input, InputBase } from "@/components/base/input/input";
import { Select } from "@/components/base/select/select";
import { TextAreaBase } from "@/components/base/textarea/textarea";
import { useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { FormDialog } from "@/ui/form-dialog";
import { Properties, Section } from "@/ui/properties";

interface Property {
    id: number;
    name: string;
    type: EdmType;
    text: string;
}

const typeItems = edmTypes.map((type) => ({ id: type, label: type }));

/** The rules of the service for names of properties, which are the rules of C#. */
const propertyName = /^[\p{L}_][\p{L}\p{N}_]{0,254}$/u;

/** Browsers give back the text of a field with \n, also when it had the breaks of Windows. */
const keepBreaks = (typed: string, before: string) => (before.includes("\r\n") ? typed.replaceAll("\n", "\r\n") : typed);

function check(properties: Property[]): string | undefined {
    const names = new Set<string>();
    for (const { name, type, text } of properties) {
        if (!propertyName.test(name)) return name ? `"${name}" cannot be the name of a property.` : "Every property needs a name.";
        if (isSystemName(name)) return `${name} is set by the service.`;
        if (names.has(name)) return `The property ${name} is there twice.`;
        if (!isValid({ type, text })) return text ? `"${text}" is not a valid ${type} for ${name}.` : `${name} needs a value of the type ${type}, or remove it.`;
        names.add(name);
    }
    return undefined;
}

interface EntityDialogProps {
    table: string;
    /** Left out for a new one. */
    entity?: Entity;
    /** Another entity of the table. A new one starts with the same properties. */
    sample?: Entity;
    onSaved: () => Promise<void>;
    onDelete?: () => void;
    onClose: () => void;
}

/** For somebody who may only read. */
export function EntityView({ entity: { partitionKey, rowKey, properties }, onClose }: { entity: Entity; onClose: () => void }) {
    return (
        <FormDialog title="Entity" text="Your role can read this table, but not change it." isWide onClose={onClose}>
            <Properties
                items={[
                    ["PartitionKey", partitionKey],
                    ["RowKey", rowKey],
                    ...Object.entries(properties).map(([name, { type, text }]): [string, ReactNode] => [
                        name,
                        <span key={name} title={type} className="whitespace-pre-wrap">
                            {text}
                        </span>,
                    ]),
                ]}
            />
        </FormDialog>
    );
}

let lastId = 0;

export function EntityDialog({ table, entity, sample, onSaved, onDelete, onClose }: EntityDialogProps) {
    const { account } = useSession();
    const [partitionKey, setPartitionKey] = useState(entity?.partitionKey ?? "");
    const [rowKey, setRowKey] = useState(entity?.rowKey ?? "");
    const [properties, setProperties] = useState<Property[]>(() =>
        Object.entries((entity ?? sample)?.properties ?? {}).map(([name, { type, text }]) => ({ id: ++lastId, name, type, text: entity ? text : "" })),
    );

    // The service cannot change the keys of an entity. They can still be selected and copied.
    const keyProps = entity ? { isReadOnly: true, wrapperClassName: "bg-secondary shadow-none" } : {};

    const change = (id: number, values: Partial<Property>) =>
        setProperties((previous) => previous.map((property) => (property.id === id ? { ...property, ...values } : property)));

    const submit = async () => {
        // Properties suggested by the sample that nobody filled in are left out.
        const used = entity ? properties : properties.filter(({ name, text }) => name || text).filter(({ text, type }) => text || type === "String");
        const problem = check(used);
        if (problem) throw new Error(problem);
        const values = { partitionKey, rowKey, properties: Object.fromEntries(used.map(({ name, type, text }) => [name, { type, text }])) };
        if (entity) await replaceEntity(account, table, { ...entity, ...values });
        else await insertEntity(account, table, values);
        await onSaved();
        showDone(entity ? "Entity saved" : "Entity added");
    };

    return (
        <FormDialog
            title={entity ? "Edit entity" : "Add entity"}
            submitLabel={entity ? "Save" : "Add entity"}
            isWide
            onSubmit={submit}
            onClose={onClose}
            extra={
                onDelete && (
                    <Button size="sm" color="secondary-destructive" iconLeading={Trash01} onPress={onDelete}>
                        Delete
                    </Button>
                )
            }
        >
            <div className="grid grid-cols-2 gap-3">
                <Input size="sm" label="PartitionKey" value={partitionKey} onChange={setPartitionKey} {...keyProps} autoFocus={!entity} />
                <Input size="sm" label="RowKey" value={rowKey} onChange={setRowKey} {...keyProps} />
            </div>
            <Section title="Properties">
                {properties.map(({ id, name, type, text }) => (
                    <div key={id} role="group" aria-label={name || "New property"} className="grid grid-cols-[1fr_8.5rem_auto] items-center gap-2 max-sm:mb-3 sm:grid-cols-[1fr_8.5rem_1.4fr_auto]">
                        <InputBase size="sm" aria-label="Property name" placeholder="Name" value={name} onChange={(event) => change(id, { name: event.target.value })} />
                        <Select size="sm" aria-label="Type" items={typeItems} value={type} onChange={(key) => change(id, { type: key as EdmType })}>
                            {(item) => <Select.Item id={item.id}>{item.label}</Select.Item>}
                        </Select>
                        {type === "String" ? (
                            // Text can have several lines. A field for one line would remove the breaks.
                            <TextAreaBase
                                size="sm"
                                rows={1}
                                aria-label="Value"
                                placeholder={examples[type]}
                                value={text}
                                className="field-sizing-content max-h-40 min-h-9 resize-none py-2 max-sm:order-last max-sm:col-span-full"
                                onChange={(event) => change(id, { text: keepBreaks(event.target.value, text) })}
                            />
                        ) : (
                            <InputBase
                                size="sm"
                                aria-label="Value"
                                placeholder={examples[type]}
                                value={text}
                                isInvalid={text !== "" && !isValid({ type, text })}
                                wrapperClassName="max-sm:order-last max-sm:col-span-full"
                                onChange={(event) => change(id, { text: event.target.value })}
                            />
                        )}
                        <ButtonUtility
                            size="xs"
                            color="tertiary"
                            icon={X}
                            tooltip="Remove property"
                            onPress={() => setProperties((previous) => previous.filter((property) => property.id !== id))}
                        />
                    </div>
                ))}
                <Button
                    size="xs"
                    color="link-color"
                    iconLeading={Plus}
                    className="self-start"
                    onPress={() => setProperties((previous) => [...previous, { id: ++lastId, name: "", type: "String", text: "" }])}
                >
                    Add property
                </Button>
            </Section>
        </FormDialog>
    );
}
