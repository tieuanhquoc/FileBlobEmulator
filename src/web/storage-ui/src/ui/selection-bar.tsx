import type { ReactNode } from "react";
import { X } from "@untitledui/icons";
import { ButtonUtility } from "@/components/base/buttons/button-utility";

/** Floats over the list while rows are selected. */
export function SelectionBar({ count, onClear, children }: { count: number; onClear: () => void; children: ReactNode }) {
    if (!count) return null;
    return (
        <div
            role="toolbar"
            aria-label="Selected rows"
            className="absolute bottom-14 left-1/2 z-10 flex w-max max-w-[calc(100%-1rem)] -translate-x-1/2 flex-wrap items-center gap-2 rounded-xl bg-primary py-2 pr-2 pl-4 whitespace-nowrap shadow-lg ring-1 ring-secondary_alt"
        >
            <span className="mr-2 text-sm font-semibold text-secondary">{count.toLocaleString("en")} selected</span>
            {children}
            <ButtonUtility size="xs" color="tertiary" icon={X} tooltip="Clear selection" onPress={onClear} />
        </div>
    );
}
