namespace FileBlobEmulator.Storage.Metadata;

/// <summary>Reads long lists in small pages and in the order of the real names.</summary>
internal static class KeyOrder
{
    /// <summary>
    /// Rows per query. A query without a limit would make a database server send the whole rest of the table, even
    /// when the caller stops after a few rows.
    /// </summary>
    public const int PageSize = 500;

    /// <summary>
    /// Runs a query page by page until a page is not full. <paramref name="read"/> gets the last row of the previous
    /// page, or null for the first one, and the number of rows to read.
    /// </summary>
    public static IEnumerable<T> Pages<T>(Func<T?, int, List<T>> read, int pageSize = PageSize) where T : class
    {
        T? last = null;
        while (true)
        {
            var rows = read(last, pageSize);
            foreach (var row in rows)
                yield return row;
            if (rows.Count < pageSize)
                yield break;
            last = rows[^1];
        }
    }

    /// <summary>Joins two sorted sequences into one.</summary>
    public static IEnumerable<T> Merge<T>(IEnumerable<T> first, IEnumerable<T> second, IComparer<T> order)
    {
        using var left = first.GetEnumerator();
        using var right = second.GetEnumerator();
        var (hasLeft, hasRight) = (left.MoveNext(), right.MoveNext());
        while (hasLeft || hasRight)
        {
            if (!hasRight || (hasLeft && order.Compare(left.Current, right.Current) <= 0))
            {
                yield return left.Current;
                hasLeft = left.MoveNext();
            }
            else
            {
                yield return right.Current;
                hasRight = right.MoveNext();
            }
        }
    }

    /// <summary>
    /// Sorts each run of rows whose names were cut at the same beginning. Everything else is already in order and
    /// passes through without being held back.
    /// </summary>
    public static IEnumerable<T> Sorted<T>(this IEnumerable<T> rows, KeyCodec keys, Func<T, string> name, IComparer<T> order)
    {
        var run = new List<T>();
        foreach (var row in rows)
        {
            if (run.Count > 0 && !keys.SameBeginning(name(run[0]), name(row)))
            {
                run.Sort(order);
                foreach (var item in run)
                    yield return item;
                run.Clear();
            }

            if (keys.IsCut(name(row)))
                run.Add(row);
            else
                yield return row;
        }

        run.Sort(order);
        foreach (var item in run)
            yield return item;
    }
}
