import { useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Inbox01, Plus, Trash01 } from "@untitledui/icons";
import { addMessage, clearQueue, countMessages, maxPeek, peekMessages } from "@/api/queues";
import { Badge } from "@/components/base/badges/badges";
import { Button } from "@/components/base/buttons/button";
import { Select } from "@/components/base/select/select";
import { TextArea } from "@/components/base/textarea/textarea";
import { decodeMessage } from "@/lib/decode-message";
import { countOf, formatAge, formatTime } from "@/lib/format";
import { resourceKey } from "@/lib/resources";
import { useRights, useSession } from "@/lib/session-context";
import { showDone } from "@/lib/toast";
import { type Column, DataTable, TableSkeleton } from "@/ui/data-table";
import { DeleteDialog } from "@/ui/delete-dialog";
import { FormDialog } from "@/ui/form-dialog";
import { ErrorMessage, Message } from "@/ui/message";
import { Properties, Section } from "@/ui/properties";
import { SidePanel } from "@/ui/side-panel";
import { CopyButton } from "@/ui/copy-field";
import { Body, Card, CardBar, TopBar } from "@/ui/top-bar";

type QueueMessage = Awaited<ReturnType<typeof peekMessages>>[number];

/** The SDKs give up on a message after about five tries, so more reads than that mean trouble. */
const manyReads = 5;

const Reads = ({ count }: { count: number }) =>
    count >= manyReads ? (
        <Badge type="modern" size="sm">
            <span className="text-error-primary">{count}</span>
        </Badge>
    ) : (
        count
    );

const columns: Column<QueueMessage>[] = [
    {
        id: "text",
        label: "Message",
        width: "4fr",
        minWidth: 260,
        render: ({ messageText }) => <span className="truncate font-mono text-xs text-primary">{messageText}</span>,
    },
    { id: "added", label: "Added", minWidth: 120, render: ({ insertedOn }) => <span title={formatTime(insertedOn)}>{formatAge(insertedOn)}</span> },
    { id: "expires", label: "Expires", minWidth: 180, width: "1.5fr", render: ({ expiresOn }) => formatTime(expiresOn) },
    { id: "reads", label: "Times read", minWidth: 110, isNumber: true, render: ({ dequeueCount }) => <Reads count={dequeueCount} /> },
];

const times = [
    { id: 1, label: "1 day" },
    { id: 7, label: "7 days" },
];

function AddMessageDialog({ queue, onAdded, onClose }: { queue: string; onAdded: () => Promise<void>; onClose: () => void }) {
    const { account } = useSession();
    const [text, setText] = useState("");
    const [days, setDays] = useState(7);
    const submit = async () => {
        await addMessage(account, queue, text, days);
        await onAdded();
        showDone("Message added");
    };
    return (
        <FormDialog title="Add message" submitLabel="Add message" canSubmit={text !== ""} onSubmit={submit} onClose={onClose}>
            <TextArea
                size="sm"
                autoFocus
                label="Message"
                hint="Sent exactly as written. Apps that expect Base64 need it written that way."
                rows={5}
                value={text}
                onChange={setText}
                textAreaClassName="font-mono text-xs"
            />
            <Select size="sm" label="Keep for" items={times} value={days} onChange={(key) => setDays(Number(key))}>
                {(item) => <Select.Item id={item.id}>{item.label}</Select.Item>}
            </Select>
        </FormDialog>
    );
}

const TextBox = ({ title, text }: { title: string; text: string }) => (
    <Section title={title}>
        <div className="relative rounded-lg bg-secondary ring-1 ring-secondary ring-inset">
            <pre className="p-3 pr-10 font-mono text-xs whitespace-pre-wrap wrap-anywhere text-secondary">{text}</pre>
            <div className="absolute top-1.5 right-1.5">
                <CopyButton text={text} label="Copy" />
            </div>
        </div>
    </Section>
);

function MessagePanel({ message, onClose }: { message: QueueMessage; onClose: () => void }) {
    const decoded = decodeMessage(message.messageText);
    return (
        <SidePanel
            label="Message details"
            title="Message"
            icon={<Inbox01 aria-hidden="true" className="size-4 text-fg-quaternary" />}
            onClose={onClose}
            footer={<p className="text-xs text-tertiary">Looking at a message does not take it off the queue.</p>}
        >
            <Properties
                items={[
                    ["Added", formatTime(message.insertedOn)],
                    ["Expires", formatTime(message.expiresOn)],
                    ["Times read", <Reads key="reads" count={message.dequeueCount} />],
                    [
                        "ID",
                        <span key="id" className="font-mono text-xs">
                            {message.messageId}
                        </span>,
                    ],
                ]}
            />
            {decoded !== undefined && <TextBox title="Text, decoded from Base64" text={decoded} />}
            <TextBox title="Message as stored" text={message.messageText} />
        </SidePanel>
    );
}

export function QueueScreen({ name }: { name: string }) {
    const { account } = useSession();
    const { canWrite } = useRights("queues", name);
    const client = useQueryClient();
    const [dialog, setDialog] = useState<"add" | "clear">();
    const [openId, setOpenId] = useState<string>();
    const { data: messages, error, isRefetching } = useQuery({
        queryKey: resourceKey("queues", name, "messages"),
        queryFn: ({ signal }) => peekMessages(account, name, signal),
    });
    const { data: count } = useQuery({ queryKey: resourceKey("queues", name, "count"), queryFn: ({ signal }) => countMessages(account, name, signal) });
    const refresh = () => client.invalidateQueries({ queryKey: resourceKey("queues", name) });
    const open = messages?.find(({ messageId }) => messageId === openId);

    const clear = async () => {
        await clearQueue(account, name);
        await refresh();
        showDone("Queue cleared");
    };

    const addButton = canWrite && (
        <Button size="sm" iconLeading={Plus} onPress={() => setDialog("add")}>
            Add message
        </Button>
    );

    return (
        <>
            <TopBar crumbs={[{ name: "Queues", href: "/queues" }, { name }]} onRefresh={() => void refresh()} isRefreshing={isRefetching}>
                {canWrite && (
                    <Button size="sm" color="secondary" iconLeading={Trash01} onPress={() => setDialog("clear")} isDisabled={!count}>
                        Clear queue
                    </Button>
                )}
                {addButton}
            </TopBar>
            <Body>
                <Card>
                    {error ? (
                        <ErrorMessage error={error} onRetry={() => void refresh()} />
                    ) : !messages ? (
                        <TableSkeleton columns={columns.length} />
                    ) : messages.length === 0 ? (
                        <Message
                            icon={Inbox01}
                            title="No messages waiting"
                            text={
                                count
                                    ? `Apps are working on ${countOf(count, "message")} right now. They come back here if an app does not finish them.`
                                    : "New messages show up here after a refresh. Looking at them does not take them off the queue."
                            }
                        >
                            {addButton}
                        </Message>
                    ) : (
                        <>
                            <CardBar>
                                <p className="px-1 text-sm text-tertiary">
                                    {count !== undefined && count > messages.length
                                        ? `The next ${messages.length} of about ${count.toLocaleString("en")} messages. The service shows at most ${maxPeek} at once.`
                                        : "All messages that are waiting. They stay in the queue."}
                                </p>
                            </CardBar>
                            <DataTable
                                label={`Messages in ${name}`}
                                columns={columns}
                                rows={messages}
                                keyOf={(message) => message.messageId}
                                nameOf={(message) => message.messageText.slice(0, 80)}
                                onOpen={(message) => setOpenId(message.messageId)}
                                openKey={openId}
                            />
                        </>
                    )}
                </Card>
                {open && <MessagePanel message={open} onClose={() => setOpenId(undefined)} />}
            </Body>
            {dialog === "add" && <AddMessageDialog queue={name} onAdded={refresh} onClose={() => setDialog(undefined)} />}
            {dialog === "clear" && (
                <DeleteDialog
                    title="Clear this queue?"
                    text={`All messages in ${name} are deleted, also those an app is working on. This cannot be undone.`}
                    submitLabel="Clear queue"
                    onDelete={clear}
                    onClose={() => setDialog(undefined)}
                />
            )}
        </>
    );
}
