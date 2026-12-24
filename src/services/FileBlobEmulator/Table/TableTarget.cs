using System.Text;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Table;

/// <summary>
/// What a path such as <c>people(PartitionKey='a',RowKey='b')</c>, <c>people()</c> or <c>Tables('people')</c> refers to.
/// </summary>
internal sealed record TableTarget(string Table, string? Name, string? PartitionKey, string? RowKey)
{
    public static TableTarget Parse(string path)
    {
        var open = path.IndexOf('(', StringComparison.Ordinal);
        if (open < 0)
            return new TableTarget(path, null, null, null);
        if (!path.EndsWith(')'))
            throw Invalid();
        var table = path[..open];
        var arguments = path[(open + 1)..^1];
        if (arguments.Length == 0)
            return new TableTarget(table, null, null, null);

        string? name = null, partitionKey = null, rowKey = null;
        var index = 0;
        while (index < arguments.Length)
        {
            var quote = arguments.IndexOf('\'', index);
            if (quote < 0)
                throw Invalid();
            var label = arguments[index..quote].Trim(',', ' ', '=');
            index = quote;
            var value = ReadQuoted(arguments, ref index);
            switch (label)
            {
                case "": name = value; break;
                case "PartitionKey": partitionKey = value; break;
                case "RowKey": rowKey = value; break;
                default: throw Invalid();
            }
        }

        return (partitionKey is null) == (rowKey is null) ? new TableTarget(table, name, partitionKey, rowKey) : throw Invalid();
    }

    // A doubled quote stands for the quote itself.
    private static string ReadQuoted(string text, ref int index)
    {
        var value = new StringBuilder();
        while (true)
        {
            var end = text.IndexOf('\'', index + 1);
            if (end < 0)
                throw Invalid();
            value.Append(text, index + 1, end - index - 1);
            index = end + 1;
            if (index >= text.Length || text[index] != '\'')
                return value.ToString();
            value.Append('\'');
        }
    }

    private static StorageException Invalid() => new(400, "InvalidUri", "The requested URI does not represent any resource on the server.");
}
