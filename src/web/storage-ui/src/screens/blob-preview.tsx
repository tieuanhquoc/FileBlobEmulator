import { useQuery } from "@tanstack/react-query";
import { Eye } from "@untitledui/icons";
import { type BlobEntry, blobUrl, readText } from "@/api/blobs";
import { toProblem } from "@/api/problem";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import { containerKey } from "@/lib/blob-keys";
import { formatSize } from "@/lib/format";
import { useSession } from "@/lib/session-context";
import { Message } from "@/ui/message";

const maxImage = 20 * 1024 * 1024;
const maxText = 256 * 1024;

const images = /^image\/(png|jpeg|gif|webp|avif|bmp|svg\+xml|x-icon|vnd\.microsoft\.icon)$/;
const texts = /^text\/|[/+](json|xml|yaml|x-yaml|javascript|x-ndjson|sql|x-sh)$/;
const textEndings = /\.(txt|log|md|csv|tsv|json|jsonl|xml|ya?ml|toml|ini|conf|env|sql|sh|ps1|js|ts|tsx|css|html?|cs|py|go|rs)$/i;

/** Uploads without a content type arrive as this. The name then says more. */
const unknownType = "application/octet-stream";

function previewKind({ contentType, name }: BlobEntry): "image" | "text" | undefined {
    const type = contentType.split(";")[0]!.trim().toLowerCase();
    if (images.test(type)) return "image";
    if (texts.test(type) || ((type === unknownType || type === "") && textEndings.test(name))) return "text";
    return undefined;
}

function format(text: string, isJson: boolean): string {
    // Numbers in JSON can be longer than JavaScript keeps, so the text is only laid out anew when that changes nothing.
    if (!isJson) return text;
    try {
        const value: unknown = JSON.parse(text);
        return JSON.stringify(value) === text.replace(/\s+/g, "") ? JSON.stringify(value, null, 2) : text;
    } catch {
        return text;
    }
}

function TextPreview({ container, blob }: { container: string; blob: BlobEntry }) {
    const { account } = useSession();
    const { data, error, isPending } = useQuery({
        queryKey: containerKey(container, "text", blob.name, blob.etag),
        queryFn: ({ signal }) => readText(account, container, blob, maxText, signal),
    });
    if (isPending) return <LoadingIndicator size="sm" />;
    if (error) return <p className="text-sm text-error-primary">{toProblem(error).text}</p>;
    const isJson = data.isComplete && /json/i.test(blob.contentType + blob.name);
    return (
        <>
            {/html/i.test(blob.contentType) && <p className="text-sm text-tertiary">Shown as text. Pages from storage never run here.</p>}
            {!data.isComplete && <p className="text-sm text-tertiary">The first {formatSize(maxText)}. Download the blob to see all of it.</p>}
            {data.text ? (
                <pre className="overflow-x-auto rounded-lg bg-secondary p-3 font-mono text-xs whitespace-pre-wrap wrap-anywhere text-secondary ring-1 ring-secondary ring-inset">
                    {format(data.text, isJson)}
                </pre>
            ) : (
                <p className="text-sm text-tertiary">This blob is empty.</p>
            )}
        </>
    );
}

export function BlobPreview({ container, blob }: { container: string; blob: BlobEntry }) {
    const { account } = useSession();
    const kind = previewKind(blob);
    if (!kind) return <Message icon={Eye} title="No preview for this type" text="Images, text and JSON open here. Download the blob to see it." />;
    if (kind === "text") return <TextPreview container={container} blob={blob} />;
    if (blob.size > maxImage) return <Message icon={Eye} title="Too large to preview" text="Download the blob to open it." />;
    return (
        <img
            // The tag of the version keeps the browser from showing an older picture.
            src={`${blobUrl(account, container, blob.name)}?v=${encodeURIComponent(blob.etag)}`}
            alt={`Preview of ${blob.name}`}
            className="max-h-120 w-full rounded-lg bg-secondary object-contain ring-1 ring-secondary"
        />
    );
}
