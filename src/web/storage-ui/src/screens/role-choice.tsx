import type { Role } from "@/api/session";
import { Badge } from "@/components/base/badges/badges";
import { RadioButton, RadioGroup } from "@/components/base/radio-buttons/radio-buttons";
import { roles } from "@/lib/rights";

export const roleTexts: Record<Role, string> = {
    Reader: "List and download",
    Writer: "Also upload, change and delete files, messages and entities",
    Manager: "Also create and delete containers, public access and policies",
};

const colors = { Reader: "gray", Writer: "brand", Manager: "warning" } as const;

export const RoleBadge = ({ role }: { role: Role | undefined }) =>
    role && (
        <Badge type="pill-color" size="sm" color={colors[role]}>
            {role}
        </Badge>
    );

export const AdminBadge = () => (
    <Badge type="pill-color" size="sm" color="success">
        Server admin
    </Badge>
);

export const RoleChoice = ({ value, onChange }: { value: Role; onChange: (role: Role) => void }) => (
    <RadioGroup aria-label="Role" value={value} onChange={(role) => onChange(role as Role)} className="gap-3">
        {roles.map((role) => (
            <RadioButton key={role} value={role} label={role} hint={roleTexts[role]} />
        ))}
    </RadioGroup>
);
