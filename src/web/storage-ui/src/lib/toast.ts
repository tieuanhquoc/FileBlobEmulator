import { toast } from "sonner";
import { toProblem } from "@/api/problem";
import { countOf } from "./format";
import type { RunResult } from "./run-all";

export const showDone = (text: string): void => void toast.success(text);

export function showProblem(error: unknown): void {
    const { title, text } = toProblem(error);
    toast.error(title, { description: text });
}

export function showResult({ done, failed }: RunResult, verb: string, one: string, many?: string): void {
    const first = failed[0];
    if (done) showDone(`${verb} ${countOf(done, one, many)}`);
    if (first) toast.error(`${countOf(failed.length, one, many)} left`, { description: `${first.name}: ${toProblem(first.error).text}`, duration: 10_000 });
}
