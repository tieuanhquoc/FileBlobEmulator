import type { Access } from "@/api/blobs";
import { BadgeWithDot } from "@/components/base/badges/badges";
import { RadioButton, RadioGroup } from "@/components/base/radio-buttons/radio-buttons";

const choices: { id: Access; label: string; text: string }[] = [
    { id: "none", label: "Private", text: "Only for users with access, and with a key, a SAS link or a token." },
    { id: "blob", label: "Public blobs", text: "Anyone with the address of a blob can read it." },
    { id: "container", label: "Public container", text: "Anyone can read and list all blobs." },
];

export const AccessBadge = ({ access }: { access: Access }) => (
    <BadgeWithDot type="modern" size="sm" color={access === "none" ? "gray" : access === "blob" ? "warning" : "error"}>
        {choices.find(({ id }) => id === access)?.label}
    </BadgeWithDot>
);

interface AccessChoiceProps {
    value: Access;
    onChange: (access: Access) => void;
    isDisabled?: boolean;
}

export const AccessChoice = ({ value, onChange, isDisabled }: AccessChoiceProps) => (
    <RadioGroup aria-label="Public access" value={value} onChange={(access) => onChange(access as Access)} isDisabled={isDisabled} className="gap-3">
        {choices.map(({ id, label, text }) => (
            <RadioButton key={id} value={id} label={label} hint={text} />
        ))}
    </RadioGroup>
);
