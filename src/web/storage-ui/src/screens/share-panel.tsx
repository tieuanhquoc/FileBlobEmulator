import { useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { HardDrive, Trash01 } from "@untitledui/icons";
import { useLocation } from "wouter";
import { toProblem } from "@/api/problem";
import { deleteShare, readShare } from "@/api/shares";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { Button } from "@/components/base/buttons/button";
import type { FileStore } from "@/lib/file-store";
import { formatQuota, formatSize, formatTime } from "@/lib/format";
import { resourceKey } from "@/lib/resources";
import { useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { DeleteDialog } from "@/ui/delete-dialog";
import { Properties } from "@/ui/properties";
import { SidePanel } from "@/ui/side-panel";
import { LeaseBadge } from "./resource-list";

export function SharePanel({ store, onClose }: { store: FileStore; onClose: () => void }) {
    const { account } = useSession();
    const { name } = store;
    const client = useQueryClient();
    const [, navigate] = useLocation();
    const [isDeleting, setIsDeleting] = useState(false);
    const { data: details, error } = useQuery({ queryKey: store.key("details"), queryFn: ({ signal }) => readShare(account, name, signal) });

    const remove = async () => {
        await deleteShare(account, name);
        navigate("/shares");
        await client.invalidateQueries({ queryKey: resourceKey("shares"), refetchType: "active" });
        showDone(`Deleted ${name}`);
    };

    return (
        <SidePanel
            label="File share details"
            title={name}
            icon={<HardDrive aria-hidden="true" className="size-4 text-fg-quaternary" />}
            onClose={onClose}
            footer={
                <Button size="sm" color="secondary-destructive" iconLeading={Trash01} className="ml-auto" onPress={() => setIsDeleting(true)}>
                    Delete
                </Button>
            }
        >
            {error ? (
                <p className="text-sm text-error-primary">{toProblem(error).text}</p>
            ) : !details ? (
                <LoadingIndicator size="sm" />
            ) : (
                <Properties
                    items={[
                        ["Used", formatSize(details.usedBytes)],
                        ["Size limit", formatQuota(details.quota)],
                        ["Modified", formatTime(details.lastModified)],
                        ["Lease", details.isLeased ? <LeaseBadge key="lease" /> : "None"],
                    ]}
                />
            )}
            {isDeleting && (
                <DeleteDialog
                    title="Delete this file share?"
                    text="All files and snapshots inside are deleted too. This cannot be undone."
                    submitLabel="Delete file share"
                    confirmText={name}
                    onDelete={remove}
                    onClose={() => setIsDeleting(false)}
                />
            )}
        </SidePanel>
    );
}
