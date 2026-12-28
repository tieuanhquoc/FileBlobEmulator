import type { QueryKey } from "@tanstack/react-query";
import { resourceKey } from "./resources";

/** Everything known about one container. */
export const containerKey = (container: string, ...rest: unknown[]): QueryKey => resourceKey("containers", "one", container, ...rest);
