import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Camera01, Download01, Edit01, Link01, Trash01 } from "@untitledui/icons";
import { type BlobDetails, blobUrl, deleteBlob, readBlob, setMetadata, setTags, takeSnapshot } from "@/api/blobs";
import { toProblem } from "@/api/problem";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { Tabs } from "@/components/application/tabs/tabs";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { TextArea } from "@/components/base/textarea/textarea";
import { containerKey } from "@/lib/blob-keys";
import type { FileStore } from "@/lib/file-store";
import { formatSize, formatSizeWithBytes, formatTime } from "@/lib/format";
import { canBeText, formatPairs, isMetadata, isTag, lastPart, parsePairs } from "@/lib/names";
import { publicBlobUrl } from "@/lib/service-address";
import { useRights, useSession } from "@/lib/session-context";
import { showDone, showProblem } from "@/lib/toast";
import { CopyField } from "@/ui/copy-field";
import { DeleteDialog } from "@/ui/delete-dialog";
import { FormDialog } from "@/ui/form-dialog";
import { Properties, Section } from "@/ui/properties";
import { SidePanel } from "@/ui/side-panel";
import { FilePreview } from "./file-preview";
import { FileIcon } from "./file-icon";
import { LeaseBadge } from "./resource-list";
import { SasDialog } from "./sas-dialog";

function Pairs({ pairs, none }: { pairs: Record<string, string>; none: string }) {
    const items = Object.entries(pairs);
    return items.length ? <Properties items={items} /> : <p className="text-sm text-tertiary">{none}</p>;
}

function EditDialog({ container, blob, onClose }: { container: string; blob: BlobDetails; onClose: () => void }) {
    const { account } = useSession();
    const client = useQueryClient();
    // What the person sees and changes. The blob behind it can be loaded again at any time, and saving over that would
    // replace something nobody here has looked at.
    const [original, setOriginal] = useState(blob);
    const [metadata, setMetadataText] = useState(() => formatPairs(original.metadata));
    const [tags, setTagsText] = useState(() => formatPairs(original.tags));
    const canEditTags = canBeText(original.tags);

    const submit = async () => {
        const parsedMetadata = parsePairs(metadata, isMetadata);
        if (parsedMetadata.wrong !== undefined)
            throw new Error(`"${parsedMetadata.wrong}" cannot be saved as metadata. Names have letters, digits and _, values only characters of a plain keyboard.`);
        const parsedTags = parsePairs(tags, isTag);
        if (parsedTags.wrong !== undefined) throw new Error(`"${parsedTags.wrong}" cannot be saved as a tag. Allowed are letters, digits, spaces and + - . / : = _`);
        try {
            // Only what was changed, so that nothing of someone else is replaced for no reason.
            if (metadata !== formatPairs(original.metadata)) {
                const etag = await setMetadata(account, container, original, parsedMetadata.pairs);
                // When the tags are refused, a second try goes on from here.
                setOriginal({ ...original, etag, metadata: parsedMetadata.pairs });
            }
            if (tags !== formatPairs(original.tags)) await setTags(account, container, original, parsedTags.pairs);
        } finally {
            await client.invalidateQueries({ queryKey: containerKey(container) });
        }
        showDone("Saved");
    };

    return (
        <FormDialog title="Edit metadata and tags" submitLabel="Save" onSubmit={submit} onClose={onClose}>
            <TextArea size="sm" label="Metadata" hint="One name=value per line." rows={5} value={metadata} onChange={setMetadataText} textAreaClassName="font-mono text-xs" />
            <TextArea
                size="sm"
                label="Index tags"
                hint={canEditTags ? "One name=value per line, up to 10." : "These tags have = in a name or spaces around it, which would be lost here."}
                rows={4}
                value={tags}
                onChange={setTagsText}
                isReadOnly={!canEditTags}
                textAreaClassName="font-mono text-xs"
            />
        </FormDialog>
    );
}

function Snapshots({ container, blob, canTake }: { container: string; blob: BlobDetails; canTake: boolean }) {
    const { account } = useSession();
    const client = useQueryClient();
    const take = useMutation({
        mutationFn: () => takeSnapshot(account, container, blob.name),
        onSuccess: async () => {
            await client.invalidateQueries({ queryKey: containerKey(container, "blob", blob.name) });
            showDone("Snapshot taken");
        },
        onError: showProblem,
    });
    return (
        <>
            <p className="text-sm text-tertiary">A snapshot keeps the content as it is now, even if the blob is overwritten.</p>
            {blob.snapshots.length > 0 && (
                <ul className="divide-y divide-border-secondary rounded-lg ring-1 ring-secondary">
                    {blob.snapshots.map(({ id, size }) => (
                        <li key={id} className="flex items-center gap-3 px-3 py-2 text-sm text-secondary">
                            <Camera01 aria-hidden="true" className="size-4 text-fg-quaternary" />
                            <span className="flex-1">{formatTime(new Date(id))}</span>
                            <span className="text-tertiary">{formatSize(size)}</span>
                            <ButtonUtility
                                size="xs"
                                color="tertiary"
                                icon={Download01}
                                tooltip="Download snapshot"
                                href={blobUrl(account, container, blob.name, id)}
                                download={lastPart(blob.name)}
                            />
                        </li>
                    ))}
                </ul>
            )}
            {canTake && (
                <Button size="sm" color="secondary" iconLeading={Camera01} className="self-start" onPress={() => take.mutate()} isLoading={take.isPending} showTextWhileLoading>
                    Take snapshot
                </Button>
            )}
        </>
    );
}

const tabs = [
    { id: "overview", label: "Overview" },
    { id: "preview", label: "Preview" },
    { id: "metadata", label: "Metadata" },
    { id: "snapshots", label: "Snapshots" },
];

export function BlobPanel({ store, name, onClose }: { store: FileStore; name: string; onClose: () => void }) {
    const container = store.name;
    const session = useSession();
    const { account } = session;
    const { canWrite } = useRights("containers", container);
    const client = useQueryClient();
    const [dialog, setDialog] = useState<"edit" | "sas" | "delete">();
    const { data: blob, error } = useQuery({
        queryKey: containerKey(container, "blob", name),
        queryFn: ({ signal }) => readBlob(account, container, name, signal),
    });

    const remove = async () => {
        await deleteBlob(account, container, name);
        onClose();
        await client.invalidateQueries({ queryKey: containerKey(container) });
        showDone("Blob deleted");
    };

    return (
        <SidePanel
            label="Blob details"
            title={lastPart(name) || name}
            icon={<FileIcon name={name} />}
            onClose={onClose}
            footer={
                <>
                    <Button size="sm" color="secondary" iconLeading={Download01} href={blobUrl(account, container, name)} download={lastPart(name)}>
                        Download
                    </Button>
                    <Button size="sm" color="secondary" iconLeading={Link01} onPress={() => setDialog("sas")}>
                        SAS link
                    </Button>
                    {canWrite && <ButtonUtility icon={Trash01} tooltip="Delete blob" className="ml-auto" onPress={() => setDialog("delete")} />}
                </>
            }
        >
            {error ? (
                <p className="text-sm text-error-primary">
                    {toProblem(error).title}. {toProblem(error).text}
                </p>
            ) : !blob ? (
                <LoadingIndicator size="sm" />
            ) : (
                <Tabs className="gap-5">
                    <Tabs.List aria-label="Details" type="underline" size="sm" items={tabs}>
                        {(tab) => <Tabs.Item {...tab} />}
                    </Tabs.List>
                    <Tabs.Panel id="overview" className="flex flex-col gap-5">
                        <Properties
                            items={[
                                [
                                    "Type",
                                    <Badge key="type" type="modern" size="sm">
                                        {blob.type}
                                    </Badge>,
                                ],
                                ["Size", formatSizeWithBytes(blob.size)],
                                ["Content type", blob.contentType || "None"],
                                ["Modified", formatTime(blob.lastModified)],
                                ["Lease", blob.isLeased ? <LeaseBadge key="lease" /> : "None"],
                                [
                                    "ETag",
                                    <span key="etag" className="font-mono text-xs">
                                        {blob.etag}
                                    </span>,
                                ],
                                ["Full name", name],
                            ]}
                        />
                        <Section title="URL">
                            <CopyField text={publicBlobUrl(session, container, name)} label="URL" />
                        </Section>
                    </Tabs.Panel>
                    <Tabs.Panel id="preview" className="flex flex-col gap-3">
                        <FilePreview store={store} file={blob} />
                    </Tabs.Panel>
                    <Tabs.Panel id="metadata" className="flex flex-col gap-5">
                        <Section title="Metadata">
                            <Pairs pairs={blob.metadata} none="No metadata." />
                        </Section>
                        <Section title="Index tags">
                            <Pairs pairs={blob.tags} none="No tags." />
                        </Section>
                        {canWrite && (
                            <Button size="sm" color="secondary" iconLeading={Edit01} className="self-start" onPress={() => setDialog("edit")}>
                                Edit
                            </Button>
                        )}
                    </Tabs.Panel>
                    <Tabs.Panel id="snapshots" className="flex flex-col gap-4">
                        <Snapshots container={container} blob={blob} canTake={canWrite} />
                    </Tabs.Panel>
                </Tabs>
            )}
            {dialog === "edit" && blob && <EditDialog container={container} blob={blob} onClose={() => setDialog(undefined)} />}
            {dialog === "sas" && <SasDialog container={container} blob={name} onClose={() => setDialog(undefined)} />}
            {dialog === "delete" && (
                <DeleteDialog
                    title="Delete this blob?"
                    text={`${name} and its snapshots are deleted. This cannot be undone.`}
                    submitLabel="Delete blob"
                    onDelete={remove}
                    onClose={() => setDialog(undefined)}
                />
            )}
        </SidePanel>
    );
}
