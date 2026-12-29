import { useMemo } from "react";
import type { Entry } from "@/api/entries";
import { Badge } from "@/components/base/badges/badges";
import { openStore } from "@/lib/file-store";
import { useSession } from "@/lib/session-context";
import type { Column } from "@/ui/data-table";
import { BlobPanel } from "./blob-panel";
import { useHasBuckets } from "./bucket-choice";
import { ContainerPanel } from "./container-panel";
import { FileBrowser, modifiedColumn, nameColumn, sizeColumn } from "./file-browser";

const columns: Column<Entry>[] = [
    nameColumn,
    {
        id: "type",
        label: "Type",
        minWidth: 80,
        render: (entry) =>
            entry.kind === "blob" && (
                <Badge type="modern" size="sm">
                    {entry.type}
                </Badge>
            ),
    },
    sizeColumn,
    {
        id: "contentType",
        label: "Content type",
        width: "2fr",
        minWidth: 130,
        sortValue: (entry) => (entry.kind === "blob" ? entry.contentType : ""),
        render: (entry) => entry.kind === "blob" && <span className="truncate">{entry.contentType}</span>,
    },
    modifiedColumn,
];

export function ContainerScreen({ name }: { name: string }) {
    const { account } = useSession();
    const store = useMemo(() => openStore(account, "containers", name), [account, name]);
    const isInS3 = useHasBuckets();
    return (
        <FileBrowser
            store={store}
            columns={columns}
            moveText={`Snapshots go along, and nothing is replaced.${isInS3 ? " In S3 the content stays in its old folder and bucket." : ""}`}
            deleteText="Snapshots are deleted too. This cannot be undone."
            renderFile={(blob, onClose) => <BlobPanel key={blob} store={store} name={blob} onClose={onClose} />}
            renderDetails={(onClose) => <ContainerPanel name={name} onClose={onClose} />}
        />
    );
}
