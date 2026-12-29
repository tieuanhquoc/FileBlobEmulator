import { Check, Copy01 } from "@untitledui/icons";
import { ButtonUtility } from "@/components/base/buttons/button-utility";
import { useClipboard } from "@/hooks/use-clipboard";
import { showProblem } from "@/lib/toast";

/** Told when a browser refuses to copy. */
export const copyFailed = "The browser did not allow copying. Select the text and copy it yourself.";

export function CopyButton({ text, label }: { text: string; label: string }) {
    const { copied, copy } = useClipboard();
    const press = async () => {
        const { success } = await copy(text);
        if (!success) showProblem(new Error(copyFailed));
    };
    return <ButtonUtility size="xs" color="tertiary" tooltip={copied ? "Copied" : label} icon={copied ? Check : Copy01} onPress={() => void press()} />;
}

/** A long value on one line that can be selected and copied. The title tells it apart from others next to it, the label is for screen readers. */
export function CopyField({ text, label, title }: { text: string; label: string; title?: string }) {
    return (
        <div className="flex items-center gap-1 rounded-lg bg-primary py-1 pr-1 pl-3 shadow-xs ring-1 ring-primary ring-inset">
            {title && (
                <span aria-hidden="true" className="w-20 shrink-0 text-xs font-medium text-tertiary">
                    {title}
                </span>
            )}
            <input
                readOnly
                aria-label={label}
                value={text}
                onFocus={(event) => event.target.select()}
                className="min-w-0 flex-1 bg-transparent font-mono text-xs text-secondary outline-hidden"
            />
            <CopyButton text={text} label={`Copy ${label}`} />
        </div>
    );
}
