import type { SourceKind } from "@/api/migration";
import { Input } from "@/components/base/input/input";
import { RadioButton, RadioGroup } from "@/components/base/radio-buttons/radio-buttons";
import { isLocalAddress, type SourceFields } from "@/lib/migration";
import { cx } from "@/utils/cx";

const kinds: { id: SourceKind; label: string; text: string }[] = [
    { id: "account", label: "Storage account", text: "Azure, Azurite or another FileBlobEmulator" },
    { id: "link", label: "SAS link", text: "One container, or an account in Azure" },
    { id: "s3", label: "S3", text: "AWS, RustFS, MinIO and others" },
];

export const SourceKindChoice = ({ value, onChange }: { value: SourceKind; onChange: (kind: SourceKind) => void }) => (
    <RadioGroup aria-label="Copy from" value={value} onChange={(kind) => onChange(kind as SourceKind)} className="grid gap-3 sm:grid-cols-3">
        {kinds.map(({ id, label, text }) => (
            <RadioButton
                key={id}
                value={id}
                label={label}
                hint={text}
                className={({ isSelected }) => cx("cursor-pointer rounded-lg p-3 ring-1 ring-inset", isSelected ? "ring-2 ring-brand" : "ring-secondary")}
            />
        ))}
    </RadioGroup>
);

interface SourceInputsProps {
    source: SourceFields;
    onChange: (source: SourceFields) => void;
}

/** The fields of the chosen kind. */
export function SourceInputs({ source, onChange }: SourceInputsProps) {
    const field = (name: keyof SourceFields, label: string, hint?: string) => {
        const value = source[name];
        return {
            size: "sm" as const,
            label,
            value,
            onChange: (text: string) => onChange({ ...source, [name]: text }),
            hint: isLocalAddress(value) ? "In Docker, this is the container itself. Use the IP address of the computer instead." : hint,
            autoComplete: "off",
            spellCheck: "false" as const,
        };
    };

    if (source.kind === "account") return <Input {...field("connection", "Connection string", "It is not stored. After loading this page again, you type it once more.")} type="password" />;
    if (source.kind === "link") return <Input {...field("link", "URL with a SAS", "It needs the permissions to read, list and read tags.")} type="password" />;
    return (
        <div className="grid gap-4 sm:grid-cols-2">
            <Input {...field("endpoint", "Address", "Leave it empty for AWS.")} placeholder="http://192.168.1.10:9000" />
            <Input {...field("region", "Region")} placeholder="us-east-1" />
            <Input {...field("accessKey", "Access key")} />
            <Input {...field("secretKey", "Secret key")} type="password" />
            <Input {...field("bucket", "Bucket", "Leave it empty for all buckets. Each one becomes a container.")} className="sm:col-span-2" />
        </div>
    );
}
