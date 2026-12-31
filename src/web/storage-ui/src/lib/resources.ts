import type { FC } from "react";
import { Container, HardDrive, MessageSquare02, Table as TableIcon } from "@untitledui/icons";
import type { QueryKey } from "@tanstack/react-query";
import { createContainer, deleteContainer, listContainers, type Access, type Page } from "@/api/blobs";
import { createQueue, deleteQueue, listQueues } from "@/api/queues";
import { createShare, deleteShare, listShares } from "@/api/shares";
import type { Service } from "@/api/session";
import { createTable, deleteTable, listTables } from "@/api/tables";
import type { ResourceKind } from "./names";

export interface Resource {
    name: string;
    access?: Access;
    /** Size limit of a file share in GiB. */
    quota?: number;
    isLeased?: boolean;
    lastModified?: Date;
}

interface ResourceType {
    /** Which service of the store has them. */
    service: Service;
    one: string;
    many: string;
    title: string;
    icon: FC<{ className?: string }>;
    emptyText: string;
    list: (account: string, prefix: string, next?: string, signal?: AbortSignal) => Promise<Page<Resource>>;
    create: (account: string, name: string, access: Access) => Promise<void>;
    delete: (account: string, name: string) => Promise<void>;
}

/** What the services have in common: things with a name that can be listed, created and deleted. */
export const resourceTypes: Record<ResourceKind, ResourceType> = {
    containers: {
        service: "blob",
        one: "container",
        many: "containers",
        title: "Containers",
        icon: Container,
        emptyText: "Containers hold your blobs. Apps can also create them through the API.",
        list: async (...parameters) => {
            const { items, next } = await listContainers(...parameters);
            const toResource = ({ name, properties }: (typeof items)[number]): Resource => ({
                name,
                access: properties.publicAccess ?? "none",
                isLeased: properties.leaseState === "leased",
                lastModified: properties.lastModified,
            });
            return { items: items.map(toResource), next };
        },
        create: createContainer,
        delete: deleteContainer,
    },
    shares: {
        service: "file",
        one: "file share",
        many: "file shares",
        title: "File shares",
        icon: HardDrive,
        emptyText: "File shares hold files in folders. An app needs the share before it can save a file.",
        list: listShares,
        create: createShare,
        delete: deleteShare,
    },
    queues: {
        service: "queue",
        one: "queue",
        many: "queues",
        title: "Queues",
        icon: MessageSquare02,
        emptyText: "Queues pass messages between the parts of an app.",
        list: listQueues,
        create: createQueue,
        delete: deleteQueue,
    },
    tables: {
        service: "table",
        one: "table",
        many: "tables",
        title: "Tables",
        icon: TableIcon,
        emptyText: "Tables store entities by partition key and row key.",
        list: listTables,
        create: createTable,
        delete: deleteTable,
    },
};

export const resourceKinds = Object.keys(resourceTypes) as ResourceKind[];

export const resourceKey = (kind: ResourceKind, ...rest: unknown[]): QueryKey => [kind, ...rest];
