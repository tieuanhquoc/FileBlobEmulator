import { useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Download01, Trash01 } from "@untitledui/icons";
import { toProblem } from "@/api/problem";
import { readFile } from "@/api/shares";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { Tabs } from "@/components/application/tabs/tabs";
import { Button } from "@/components/base/buttons/button";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import type { FileStore } from "@/lib/file-store";
import { formatSizeWithBytes, formatTime } from "@/lib/format";
import { lastPart } from "@/lib/names";
import { useRights, useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { DeleteDialog } from "@/ui/delete-dialog";
import { Properties } from "@/ui/properties";
import { SidePanel } from "@/ui/side-panel";
import { FileIcon } from "./file-icon";
import { FilePreview } from "./file-preview";

const tabs = [
    { id: "overview", label: "Overview" },
    { id: "preview", label: "Preview" },
];

export function FilePanel({ store, name, onClose }: { store: FileStore; name: string; onClose: () => void }) {
    const { account } = useSession();
    const { canWrite } = useRights("shares", store.name);
    const client = useQueryClient();
    const [isDeleting, setIsDeleting] = useState(false);
    const { data: file, error } = useQuery({ queryKey: store.key("file", name), queryFn: ({ signal }) => readFile(account, store.name, name, signal) });

    const remove = async () => {
        await store.deleteFile(name);
        onClose();
        await client.invalidateQueries({ queryKey: store.key() });
        showDone("File deleted");
    };

    return (
        <SidePanel
            label="File details"
            title={lastPart(name)}
            icon={<FileIcon name={name} />}
            onClose={onClose}
            footer={
                <>
                    <Button size="sm" color="secondary" iconLeading={Download01} href={store.url(name)} download={lastPart(name)}>
                        Download
                    </Button>
                    {canWrite && <ButtonUtility icon={Trash01} tooltip="Delete file" className="ml-auto" onPress={() => setIsDeleting(true)} />}
                </>
            }
        >
            {error ? (
                <p className="text-sm text-error-primary">
                    {toProblem(error).title}. {toProblem(error).text}
                </p>
            ) : !file ? (
                <LoadingIndicator size="sm" />
            ) : (
                <Tabs className="gap-5">
                    <Tabs.List aria-label="Details" type="underline" size="sm" items={tabs}>
                        {(tab) => <Tabs.Item {...tab} />}
                    </Tabs.List>
                    <Tabs.Panel id="overview">
                        <Properties
                            items={[
                                ["Size", formatSizeWithBytes(file.size)],
                                ["Content type", file.contentType || "None"],
                                ["Modified", formatTime(file.lastModified)],
                                ["Share", store.name],
                                ["Path", name],
                            ]}
                        />
                    </Tabs.Panel>
                    <Tabs.Panel id="preview" className="flex flex-col gap-3">
                        <FilePreview store={store} file={{ name, ...file }} />
                    </Tabs.Panel>
                </Tabs>
            )}
            {isDeleting && (
                <DeleteDialog
                    title="Delete this file?"
                    text={`${name} is deleted. This cannot be undone.`}
                    submitLabel="Delete file"
                    onDelete={remove}
                    onClose={() => setIsDeleting(false)}
                />
            )}
        </SidePanel>
    );
}
