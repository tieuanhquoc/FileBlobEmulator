using System.Text.Json;

namespace FileBlobEmulator.Tests.Support;

/// <summary>Reads the files of a backup the way they are documented, without the code of the server.</summary>
internal static class BackupFiles
{
    private static readonly string[] References = ["container_id", "blob_id", "queue_id", "table_id", "share_id"];

    public static string Newest(string backup) => Directory.GetDirectories(Path.Combine(backup, "snapshots"))
        .Where(path => File.Exists(Path.Combine(path, "manifest.json"))).Max(StringComparer.Ordinal)!;

    /// <summary>Every column in the manifest as table.column.</summary>
    public static HashSet<string> Columns(string backup) => [.. Tables(Newest(backup)).SelectMany(table => table.Columns.Select(column => $"{table.Name}.{column}"))];

    /// <summary>
    /// All rows as text. Ids that a store gives out itself are replaced by what they stand for, so that a store and its
    /// restored copy have the same rows.
    /// </summary>
    public static List<string> Rows(string backup)
    {
        var path = Newest(backup);
        var tables = Tables(path);
        var hashes = Read(path, "chunks").ToDictionary(row => row[0].GetString()!, row => $"{row[1]} {row[2]}", StringComparer.Ordinal);
        var ranks = new Dictionary<string, Dictionary<long, int>>(StringComparer.Ordinal);
        foreach (var table in tables.Where(table => table.Columns[0] is "id" && table.Name is not "chunks"))
            ranks[table.Name] = Read(path, table.Name).Select((row, rank) => (Id: row[0].GetInt64(), rank)).ToDictionary(item => item.Id, item => item.rank);

        var rows = new List<string>();
        foreach (var (name, columns) in tables)
        {
            foreach (var row in Read(path, name))
            {
                var values = columns.Select((column, index) => column switch
                {
                    "id" when name is "chunks" => "",
                    "id" when ranks.ContainsKey(name) => $"{ranks[name][row[index].GetInt64()]}",
                    "chunk_id" => hashes[row[index].GetString()!],
                    _ when References.Contains(column, StringComparer.Ordinal) => $"{ranks[column[..^3] + "s"][row[index].GetInt64()]}",
                    _ => row[index].GetRawText()
                });
                rows.Add($"{name}: {string.Join(" | ", values)}");
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static List<(string Name, List<string> Columns)> Tables(string path)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "manifest.json")));
        return [.. manifest.RootElement.GetProperty("Tables").EnumerateArray().Select(table => (
            table.GetProperty("Name").GetString()!, table.GetProperty("Columns").EnumerateArray().Select(column => column.GetString()!).ToList()))];
    }

    private static List<JsonElement> Read(string path, string table) =>
        [.. File.ReadAllLines(Path.Combine(path, table + ".jsonl")).Select(line => JsonDocument.Parse(line).RootElement.Clone())];
}
