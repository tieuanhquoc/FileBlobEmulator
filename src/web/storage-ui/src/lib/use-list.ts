import { useMemo } from "react";
import { type QueryKey, useInfiniteQuery } from "@tanstack/react-query";
import type { Page } from "@/api/blobs";

/** A list that arrives in pages. The rows of all loaded pages are one array. */
export function useList<T>(key: QueryKey, load: (next: string | undefined, signal: AbortSignal) => Promise<Page<T>>) {
    const query = useInfiniteQuery({
        queryKey: key,
        queryFn: ({ pageParam, signal }) => load(pageParam, signal),
        initialPageParam: undefined as string | undefined,
        getNextPageParam: (page) => page.next,
    });
    const rows = useMemo(() => query.data?.pages.flatMap((page) => page.items) ?? [], [query.data]);
    return {
        rows,
        isLoading: query.isPending,
        isRefreshing: query.isRefetching,
        error: query.error,
        onRetry: () => void query.refetch(),
        onMore: query.hasNextPage ? () => void query.fetchNextPage() : undefined,
        isLoadingMore: query.isFetchingNextPage,
    };
}
