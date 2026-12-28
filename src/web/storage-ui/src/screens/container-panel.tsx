import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Container, Link01, Trash01 } from "@untitledui/icons";
import { useLocation } from "wouter";
import { type Access, deleteContainer, readContainer, setAccess } from "@/api/blobs";
import { toProblem } from "@/api/problem";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { Button } from "@/components/base/buttons/button";
import { containerKey } from "@/lib/blob-keys";
import { formatTime } from "@/lib/format";
import { resourceKey } from "@/lib/resources";
import { useSession } from "@/lib/session-context";
import { showDone, showProblem } from "@/lib/toast";
import { DeleteDialog } from "@/ui/delete-dialog";
import { Properties, Section } from "@/ui/properties";
import { SidePanel } from "@/ui/side-panel";
import { AccessChoice } from "./access-choice";
import { BucketSection } from "./bucket-choice";
import { LeaseBadge } from "./resource-list";
import { SasDialog } from "./sas-dialog";

export function ContainerPanel({ name, onClose }: { name: string; onClose: () => void }) {
    const { account } = useSession();
    const client = useQueryClient();
    const [, navigate] = useLocation();
    const [dialog, setDialog] = useState<"sas" | "delete">();
    const { data: details, error } = useQuery({ queryKey: containerKey(name, "details"), queryFn: ({ signal }) => readContainer(account, name, signal) });
    const change = useMutation({
        mutationFn: (access: Access) => setAccess(account, name, access),
        onSuccess: () => showDone("Public access changed"),
        onError: showProblem,
        // The list of containers shows the access too.
        onSettled: () => client.invalidateQueries({ queryKey: resourceKey("containers") }),
    });

    const remove = async () => {
        await deleteContainer(account, name);
        navigate("/containers");
        await client.invalidateQueries({ queryKey: resourceKey("containers"), refetchType: "active" });
        showDone(`Deleted ${name}`);
    };

    return (
        <SidePanel
            label="Container details"
            title={name}
            icon={<Container aria-hidden="true" className="size-4 text-fg-quaternary" />}
            onClose={onClose}
            footer={
                <>
                    <Button size="sm" color="secondary" iconLeading={Link01} onPress={() => setDialog("sas")}>
                        SAS link
                    </Button>
                    <Button size="sm" color="secondary-destructive" iconLeading={Trash01} className="ml-auto" onPress={() => setDialog("delete")}>
                        Delete
                    </Button>
                </>
            }
        >
            {error ? (
                <p className="text-sm text-error-primary">{toProblem(error).text}</p>
            ) : !details ? (
                <LoadingIndicator size="sm" />
            ) : (
                <>
                    <Properties
                        items={[
                            ["Modified", details.lastModified ? formatTime(details.lastModified) : "Unknown"],
                            ["Lease", details.isLeased ? <LeaseBadge key="lease" /> : "None"],
                        ]}
                    />
                    <Section title="Public access">
                        <AccessChoice value={change.isPending ? change.variables : details.access} onChange={(access) => change.mutate(access)} isDisabled={change.isPending} />
                    </Section>
                    <BucketSection container={name} />
                </>
            )}
            {dialog === "sas" && <SasDialog container={name} onClose={() => setDialog(undefined)} />}
            {dialog === "delete" && (
                <DeleteDialog
                    title="Delete this container?"
                    text="All blobs inside are deleted too. This cannot be undone."
                    submitLabel="Delete container"
                    confirmText={name}
                    onDelete={remove}
                    onClose={() => setDialog(undefined)}
                />
            )}
        </SidePanel>
    );
}
