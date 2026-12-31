import type { FormEvent, ReactNode } from "react";
import { useMutation } from "@tanstack/react-query";
import { AlertCircle } from "@untitledui/icons";
import { Heading } from "react-aria-components";
import { toProblem, unknownProblem } from "@/api/problem";
import { Dialog, Modal, ModalOverlay } from "@/components/application/modals/modal";
import { Button } from "@/components/base/buttons/button";
import { CloseButton } from "@/components/base/buttons/close-button";
import { cx } from "@/utils/cx";

interface FormDialogProps {
    title: string;
    text?: ReactNode;
    children?: ReactNode;
    /** Left out when there is only something to read. */
    submitLabel?: string;
    /** What it shows cannot be seen again, so only its buttons close it. */
    isShownOnce?: boolean;
    isDestructive?: boolean;
    canSubmit?: boolean;
    isWide?: boolean;
    /** Buttons on the left of the footer. */
    extra?: ReactNode;
    /** The dialog closes when this ends well, unless it returns "keep open". An error is shown in the dialog. */
    onSubmit?: () => Promise<void | "keep open">;
    onClose: () => void;
}

export function FormDialog(props: FormDialogProps) {
    const { title, text, children, submitLabel, isShownOnce = false, isDestructive, canSubmit = true, isWide, extra, onSubmit, onClose } = props;
    // Errors of mutations are looked at in one place, which notices that the session has ended.
    const submission = useMutation({ mutationFn: async () => onSubmit?.(), onSuccess: (result) => result !== "keep open" && onClose() });
    const isBusy = submission.isPending;
    const problem = submission.error && toProblem(submission.error);

    const submit = (event: FormEvent) => {
        event.preventDefault();
        // Pressing Enter twice must not send twice.
        if (!isBusy && canSubmit && onSubmit) submission.mutate();
    };

    return (
        <ModalOverlay isOpen isDismissable={!isBusy && !isShownOnce} isKeyboardDismissDisabled={isBusy || isShownOnce} onOpenChange={(isOpen) => !isOpen && onClose()}>
            <Modal className={cx(isWide ? "max-w-160" : "max-w-110")}>
                <Dialog>
                    <form onSubmit={submit} noValidate>
                        <CloseButton size="sm" className="absolute top-3 right-3" isDisabled={isBusy} />
                        <div className="flex flex-col gap-5 px-6 pt-6 pb-6">
                            <header className="pr-8">
                                <Heading slot="title" className="text-md font-semibold text-primary">
                                    {title}
                                </Heading>
                                {text && <p className="mt-1 text-sm wrap-anywhere text-tertiary">{text}</p>}
                            </header>
                            {children}
                            {problem && (
                                <p role="alert" className="flex gap-2 text-sm wrap-anywhere text-error-primary">
                                    <AlertCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                                    {problem.title === unknownProblem ? problem.text : `${problem.title}. ${problem.text}`}
                                </p>
                            )}
                        </div>
                        <footer className="flex flex-wrap items-center gap-3 border-t border-secondary px-6 py-4">
                            {extra}
                            <div className="ml-auto flex gap-3">
                                <Button size="sm" color="secondary" onPress={onClose} isDisabled={isBusy}>
                                    {submitLabel === undefined ? "Close" : "Cancel"}
                                </Button>
                                {submitLabel !== undefined && (
                                    <Button
                                        size="sm"
                                        type="submit"
                                        color={isDestructive ? "primary-destructive" : "primary"}
                                        isDisabled={!canSubmit}
                                        isLoading={isBusy}
                                        showTextWhileLoading
                                    >
                                        {submitLabel}
                                    </Button>
                                )}
                            </div>
                        </footer>
                    </form>
                </Dialog>
            </Modal>
        </ModalOverlay>
    );
}
