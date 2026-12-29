import type { QueryKey } from "@tanstack/react-query";
import { storeKey } from "./file-store";

/** Everything known about one container. */
export const containerKey = (container: string, ...rest: unknown[]): QueryKey => storeKey("containers", container, ...rest);
