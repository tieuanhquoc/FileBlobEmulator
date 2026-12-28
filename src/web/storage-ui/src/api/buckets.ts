import { call } from "./session";

/** Only a server that keeps content in S3 has these. */
export interface Buckets {
    /** The bucket of the settings. Containers that chose nothing use it. */
    default: string;
    /** Every bucket this store has used, the default included. */
    known: string[];
    /** Containers with a bucket of their own. */
    chosen: Record<string, string>;
}

export const readBuckets = (): Promise<Buckets> => call("GET", "/api/buckets");

/** Checks that the server can keep content there, and changes nothing for a container. */
export const checkBucket = (bucket: string): Promise<Buckets> => call("POST", "/api/buckets", { bucket });

/** New content of the container goes to this bucket, or to the default one when it is empty. */
export const chooseBucket = (container: string, bucket: string): Promise<Buckets> => call("POST", "/api/buckets", { container, bucket });
