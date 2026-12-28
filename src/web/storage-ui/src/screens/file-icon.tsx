import type { FC } from "react";
import { Database01, File02, FileCode01, Folder, Image01, VideoRecorder } from "@untitledui/icons";
import { cx } from "@/utils/cx";

const icons: [RegExp, FC<{ className?: string }>][] = [
    [/\/$/, Folder],
    [/\.(png|jpe?g|gif|webp|avif|svg|ico|bmp|tiff?|heic)$/i, Image01],
    [/\.(mp4|mov|mkv|webm|avi)$/i, VideoRecorder],
    [/\.(json|xml|ya?ml|html?|css|jsx?|tsx?|cs|py|go|rs|sh|sql)$/i, FileCode01],
    [/\.(bak|db|sqlite|parquet|vhdx?)$/i, Database01],
];

export function FileIcon({ name }: { name: string }) {
    const Icon = icons.find(([ending]) => ending.test(name))?.[1] ?? File02;
    return <Icon aria-hidden="true" className={cx("size-4 shrink-0 text-fg-quaternary", Icon === Folder && "text-fg-brand-secondary")} />;
}
