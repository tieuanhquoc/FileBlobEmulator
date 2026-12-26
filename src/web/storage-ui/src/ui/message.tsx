import type { FC, ReactNode } from "react";
import { AlertTriangle, RefreshCw01 } from "@untitledui/icons";
import { toProblem } from "@/api/problem";
import { Button } from "@/components/base/buttons/button";
import { FeaturedIcon } from "@/components/foundations/featured-icon/featured-icon";

interface MessageProps {
    icon: FC<{ className?: string }>;
    title: string;
    text: ReactNode;
    color?: "gray" | "error";
    children?: ReactNode;
}

/** Fills the place of a list that has nothing to show. */
export function Message({ icon, title, text, color = "gray", children }: MessageProps) {
    return (
        <div className="flex min-h-0 flex-1 flex-col items-center justify-center overflow-auto p-6 text-center">
            <FeaturedIcon icon={icon} color={color} theme={color === "gray" ? "modern" : "light"} size="lg" />
            <h2 className="mt-4 text-md font-semibold text-primary">{title}</h2>
            <p className="mt-1 max-w-88 text-sm text-pretty text-tertiary">{text}</p>
            {children && <div className="mt-6 flex gap-3">{children}</div>}
        </div>
    );
}

export function ErrorMessage({ error, onRetry }: { error: unknown; onRetry: () => void }) {
    const { title, text } = toProblem(error);
    return (
        <Message icon={AlertTriangle} title={title} text={text} color="error">
            <Button size="sm" color="secondary" iconLeading={RefreshCw01} onPress={onRetry}>
                Try again
            </Button>
        </Message>
    );
}
