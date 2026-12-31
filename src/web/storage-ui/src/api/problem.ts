import { pageUserHeader } from "@/lib/session-client";

/** An answer of the server that is not a success, for requests that no SDK makes. */
export class RequestError extends Error {
    constructor(
        message: string,
        readonly statusCode: number,
        readonly code?: string,
    ) {
        super(message);
        this.name = "RequestError";
    }
}

/** Title of a problem that has only a text of its own. */
export const unknownProblem = "Something went wrong";

const noAnswer = "REQUEST_SEND_ERROR";

/** Like fetch. When there is no answer, the error has the code that the SDKs use for it, so bugs are not mistaken for that. */
export async function request(url: string, init: RequestInit & { headers?: Record<string, string> }): Promise<Response> {
    try {
        return await fetch(url, { ...init, headers: { ...init.headers, ...pageUserHeader() } });
    } catch (error) {
        throw error instanceof TypeError ? Object.assign(new Error(error.message), { code: noAnswer }) : error;
    }
}

export interface Problem {
    title: string;
    text: string;
    status?: number;
}

const changedMeanwhile = {
    title: "It was changed meanwhile",
    text: "Someone else changed it after you opened it. Close this and open it again to see what is there now.",
};

const byCode: Record<string, Omit<Problem, "status">> = {
    ContainerAlreadyExists: { title: "This name is taken", text: "A container with this name exists already." },
    QueueAlreadyExists: { title: "This name is taken", text: "A queue with this name exists already." },
    TableAlreadyExists: { title: "This name is taken", text: "A table with this name exists already." },
    ShareAlreadyExists: { title: "This name is taken", text: "A file share with this name exists already." },
    ResourceAlreadyExists: { title: "This name is taken", text: "A folder or file with this name exists already." },
    ResourceTypeMismatch: { title: "This name is taken", text: "A folder has this name already." },
    ParentNotFound: { title: "The folder is gone", text: "The folder that this should go to does not exist, or a file has its name." },
    DestinationInsideSource: { title: "This cannot be moved there", text: "A folder cannot go into itself." },
    ReadOnlyAttribute: { title: "The file is read-only", text: "An app marked it as read-only, so it cannot be changed or deleted here." },
    ShareSizeLimitReached: { title: "The file share is full", text: "It has reached its size limit. Delete something in it, or let an app raise the limit." },
    EntityAlreadyExists: { title: "These keys are taken", text: "An entity with these keys exists already." },
    PathAlreadyExists: { title: "This name is taken", text: "A folder or blob with this name exists already." },
    PathConflict: { title: "This name is taken", text: "A folder and a blob cannot have the same name, and a blob cannot have anything in it." },
    InvalidResourceName: { title: "This name cannot be used", text: "It has characters that are not allowed, an empty part between slashes, or is too long." },
    RenameDestinationParentPathNotFound: { title: "The folder is gone", text: "Someone deleted the folder that this should go to. Nothing was moved." },
    DirectoryNotEmpty: { title: "The folder is not empty", text: "The folder stays, because there is still something in it." },
    LeaseIdMissing: { title: "A lease protects this", text: "An app holds a lease on it. It can be changed when the lease is released or has ended." },
    AuthorizationPermissionMismatch: { title: "Your role does not allow this", text: "Ask a server admin if you need more access." },
    ConditionNotMet: changedMeanwhile,
    UpdateConditionNotSatisfied: changedMeanwhile,
};

/** Says in plain words what went wrong. Accepts errors of the SDKs, of this page and of the browser. */
export function toProblem(error: unknown): Problem {
    const { statusCode: status, code, message = "" } = (error ?? {}) as { statusCode?: number; code?: string; message?: string };
    if (code && byCode[code]) return { ...byCode[code], status };
    if (status === 503) {
        return {
            title: "Storage is not available",
            // Without a code it comes from the server's own routes, which say what is wrong.
            text:
                error instanceof RequestError && !code && message
                    ? message
                    : "The server cannot reach its database or its content store. Nothing was changed. Try again in a moment.",
            status,
        };
    }
    if (status === 404) return { title: "Not found", text: "It was deleted, or it never existed.", status };
    if (status === undefined) {
        return code === noAnswer
            ? { title: "The server did not answer", text: "Check that it is running, then try again." }
            : { title: unknownProblem, text: message };
    }
    // Messages of the storage services end with lines for the request id and the time.
    return { title: "The server refused this", text: message.split("\n")[0] || `Status ${status}.`, status };
}

export const isAbort = (error: unknown): boolean => error instanceof Error && error.name === "AbortError";
