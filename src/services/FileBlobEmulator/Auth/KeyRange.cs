using FileBlobEmulator.Storage.Metadata;

namespace FileBlobEmulator.Auth;

/// <summary>Entities a table SAS is limited to, by partition and row key. Both ends are included.</summary>
public sealed record KeyRange(string? StartPartition, string? StartRow, string? EndPartition, string? EndRow)
{
    public bool Contains(string partitionKey, string rowKey) =>
        (StartPartition is null || Compare(partitionKey, rowKey, StartPartition, StartRow ?? "") >= 0) && !IsPast(partitionKey, rowKey);

    /// <summary>True when the entity and everything after it lies behind the end.</summary>
    public bool IsPast(string partitionKey, string rowKey)
    {
        if (EndPartition is null)
            return false;
        // Without a row key the whole last partition is included.
        return EndRow is null
            ? Utf8Order.Instance.Compare(partitionKey, EndPartition) > 0
            : Compare(partitionKey, rowKey, EndPartition, EndRow) > 0;
    }

    private static int Compare(string partitionKey, string rowKey, string otherPartition, string otherRow)
    {
        var order = Utf8Order.Instance.Compare(partitionKey, otherPartition);
        return order != 0 ? order : Utf8Order.Instance.Compare(rowKey, otherRow);
    }
}
