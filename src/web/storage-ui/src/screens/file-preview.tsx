import { useQuery } from "@tanstack/react-query";
import { Eye } from "@untitledui/icons";
import { readText } from "@/api/entries";
import { toProblem } from "@/api/problem";
import { LoadingIndicator } from "@/components/application/loading-indicator/loading-indicator";
import type { FileStore } from "@/lib/file-store";
import { formatSize } from "@/lib/format";
import { Message } from "@/ui/message";

const maxImage = 20 * 1024 * 1024;
const maxText = 256 * 1024;

const images = /^image\/(png|jpeg|gif|webp|avif|bmp|svg\+xml|x-icon|vnd\.microsoft\.icon)$/;
const texts = /^text\/|[/+](json|xml|yaml|x-yaml|javascript|x-ndjson|sql|x-sh)$/;
const textEndings = /\.(txt|log|md|csv|tsv|json|jsonl|xml|ya?ml|toml|ini|conf|env|sql|sh|ps1|js|ts|tsx|css|html?|cs|py|go|rs)$/i;

/** Uploads without a content type arrive as this. The name then says more. */
const unknownType = "application/octet-stream";

interface Previewed {
    name: string;
    size: number;
    contentType: string;
    etag: string;
}

interface PreviewProps {
    store: FileStore;
    file: Previewed;
}

function previewKind({ contentType, name }: Previewed): "image" | "text" | undefined {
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

function TextPreview({ store, file }: PreviewProps) {
    const { data, error, isPending } = useQuery({
        queryKey: store.key("text", file.name, file.etag),
        queryFn: ({ signal }) => readText(store.url(file.name), file.size, maxText, signal),
    });
    if (isPending) return <LoadingIndicator size="sm" />;
    if (error) return <p className="text-sm text-error-primary">{toProblem(error).text}</p>;
    const isJson = data.isComplete && /json/i.test(file.contentType + file.name);
    return (
        <>
            {/html/i.test(file.contentType) && <p className="text-sm text-tertiary">Shown as text. Pages from storage never run here.</p>}
            {!data.isComplete && <p className="text-sm text-tertiary">{`The first ${formatSize(maxText)}. Download the ${store.one} to see all of it.`}</p>}
            {data.text ? (
                <pre className="overflow-x-auto rounded-lg bg-secondary p-3 font-mono text-xs whitespace-pre-wrap wrap-anywhere text-secondary ring-1 ring-secondary ring-inset">
                    {format(data.text, isJson)}
                </pre>
            ) : (
                <p className="text-sm text-tertiary">{`This ${store.one} is empty.`}</p>
            )}
        </>
    );
}

export function FilePreview({ store, file }: PreviewProps) {
    const kind = previewKind(file);
    if (!kind) return <Message icon={Eye} title="No preview for this type" text={`Images, text and JSON open here. Download the ${store.one} to see it.`} />;
    if (kind === "text") return <TextPreview store={store} file={file} />;
    if (file.size > maxImage) return <Message icon={Eye} title="Too large to preview" text={`Download the ${store.one} to open it.`} />;
    return (
        <img
            // The tag of the version keeps the browser from showing an older picture.
            src={`${store.url(file.name)}?v=${encodeURIComponent(file.etag)}`}
            alt={`Preview of ${file.name}`}
            className="max-h-120 w-full rounded-lg bg-secondary object-contain ring-1 ring-secondary"
        />
    );
}
