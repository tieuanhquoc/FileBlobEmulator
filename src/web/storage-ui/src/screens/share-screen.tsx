import { useMemo } from "react";
import { openStore } from "@/lib/file-store";
import { useSession } from "@/lib/session-context";
import { FileBrowser, modifiedColumn, nameColumn, sizeColumn } from "./file-browser";
import { FilePanel } from "./file-panel";
import { SharePanel } from "./share-panel";

const columns = [nameColumn, sizeColumn, modifiedColumn];

export function ShareScreen({ name }: { name: string }) {
    const { account } = useSession();
    const store = useMemo(() => openStore(account, "shares", name), [account, name]);
    return (
        <FileBrowser
            store={store}
            columns={columns}
            moveText="Nothing is replaced."
            deleteText="This cannot be undone."
            renderFile={(file, onClose) => <FilePanel key={file} store={store} name={file} onClose={onClose} />}
            renderDetails={(onClose) => <SharePanel store={store} onClose={onClose} />}
        />
    );
}
