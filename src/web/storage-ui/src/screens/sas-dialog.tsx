import { useState } from "react";
import { createSas } from "@/api/session";
import { Checkbox } from "@/components/base/checkbox/checkbox";
import { Input } from "@/components/base/input/input";
import { Select } from "@/components/base/select/select";
import { TextArea } from "@/components/base/textarea/textarea";
import { useClipboard } from "@/hooks/use-clipboard";
import { isAddress, linkAt, serviceAddress } from "@/lib/service-address";
import { useRights, useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { copyFailed } from "@/ui/copy-field";
import { FormDialog } from "@/ui/form-dialog";
import { Section } from "@/ui/properties";

const permissions = [
    { letter: "r", label: "Read" },
    { letter: "w", label: "Write", isChange: true },
    { letter: "d", label: "Delete", isChange: true },
    { letter: "l", label: "List", isForContainers: true },
];

const times = [
    { id: 1, label: "1 hour" },
    { id: 24, label: "1 day" },
    { id: 24 * 7, label: "7 days" },
    { id: 24 * 30, label: "30 days" },
];

export function SasDialog({ container, blob, onClose }: { container: string; blob?: string; onClose: () => void }) {
    const session = useSession();
    const { canWrite } = useRights("containers", container);
    const { copy } = useClipboard();
    const [chosen, setChosen] = useState("r");
    const [hours, setHours] = useState(24);
    const [address, setAddress] = useState(() => serviceAddress(session, "blob"));
    const [link, setLink] = useState<string>();

    // A link belongs to the choices it was made with.
    const change = (apply: () => void) => {
        apply();
        setLink(undefined);
    };

    const submit = async () => {
        if (link) {
            const { success } = await copy(link);
            if (!success) throw new Error(copyFailed);
            showDone("Link copied");
            return;
        }
        // Azure wants the letters in this order, whatever was ticked first.
        const letters = permissions.map(({ letter }) => letter).filter((letter) => chosen.includes(letter));
        const path = await createSas({ store: session.account, container, blob, permissions: letters.join(""), hours });
        setLink(linkAt(address, session, path));
        return "keep open" as const;
    };

    return (
        <FormDialog
            title="Create SAS link"
            text={`Anyone with the link can use ${blob ?? container} until it expires. ${
                session.user === null ? "It cannot be taken back, except with a new account key." : "It stops working earlier if you lose your access."
            }`}
            submitLabel={link ? "Copy link and close" : "Create link"}
            canSubmit={chosen !== "" && isAddress(address, session)}
            onSubmit={submit}
            onClose={onClose}
        >
            <Section title="Permissions">
                <div className="flex flex-wrap gap-x-5 gap-y-2">
                    {permissions
                        .filter(({ isForContainers, isChange }) => !(isForContainers && blob) && (canWrite || !isChange))
                        .map(({ letter, label }) => (
                            <Checkbox
                                key={letter}
                                label={label}
                                isSelected={chosen.includes(letter)}
                                onChange={(isOn) => change(() => setChosen(isOn ? chosen + letter : chosen.replace(letter, "")))}
                            />
                        ))}
                </div>
            </Section>
            <Select size="sm" label="Expires in" items={times} value={hours} onChange={(key) => change(() => setHours(Number(key)))}>
                {(item) => <Select.Item id={item.id}>{item.label}</Select.Item>}
            </Select>
            <Input
                size="sm"
                label="Address of the Blob service, as others reach it"
                value={address}
                onChange={(text) => change(() => setAddress(text))}
                isInvalid={!isAddress(address, session)}
            />
            {link && <TextArea size="sm" label="Link" isReadOnly value={link} rows={4} textAreaClassName="font-mono text-xs break-all" />}
        </FormDialog>
    );
}
