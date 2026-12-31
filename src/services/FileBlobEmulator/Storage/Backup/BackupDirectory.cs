using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using FileBlobEmulator.Storage.Content;

namespace FileBlobEmulator.Storage.Backup;

/// <summary>A backup that is missing, damaged or does not fit. The message is for the person who runs the command.</summary>
public sealed class BackupException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="Name">Table, and with .jsonl its file.</param>
/// <param name="Columns">Names of the values in each row.</param>
/// <param name="Rows">Number of rows.</param>
/// <param name="Sha256">Of the file.</param>
public sealed record BackupTable(string Name, List<string> Columns, long Rows, string Sha256);

/// <summary>Written last. A snapshot without it was interrupted and does not count.</summary>
/// <param name="Format">Raised when the layout of the files changes.</param>
/// <param name="Schema">Schema version of the store.</param>
/// <param name="StoreId">Identity of the store. All snapshots in a directory are of the same one.</param>
/// <param name="Created">When the metadata was read.</param>
/// <param name="LastTick">The last time the store gave out, so that a restored one continues after it.</param>
/// <param name="Tables">Every table, and the list of content.</param>
public sealed record BackupManifest(int Format, long Schema, string StoreId, DateTimeOffset Created, long LastTick, List<BackupTable> Tables)
{
    public const int CurrentFormat = 1;

    public BackupTable? Find(string table) => Tables.Find(item => item.Name.Equals(table, StringComparison.Ordinal));
}

/// <param name="Id">Id of the content in the store.</param>
/// <param name="Length">Number of bytes the metadata expects.</param>
/// <param name="Sha256">Null when the store had lost the content already.</param>
internal sealed record BackupChunk(string Id, long Length, string? Sha256);

/// <summary>
/// Layout of a directory with backups. Content is kept once for all snapshots, because it never changes. Nothing in
/// here deletes a finished snapshot or content that one could need.
/// </summary>
internal sealed class BackupDirectory(string root)
{
    private const string ManifestName = "manifest.json";
    private const string PartialSuffix = ".partial";
    private const int BufferSize = 128 * 1024;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public string Root { get; } = Path.GetFullPath(root);
    private string Content => Path.Combine(Root, "chunks");
    private string Snapshots => Path.Combine(Root, "snapshots");
    private string Incoming => Path.Combine(Root, "incoming");

    /// <summary>Creates the directory, or continues an existing one. The result keeps other backups away until it is disposed.</summary>
    public IDisposable OpenForWriting()
    {
        if (Directory.Exists(Root) && !Directory.Exists(Snapshots) && Directory.EnumerateFileSystemEntries(Root)
                .Any(entry => Path.GetFileName(entry) is not (".lock" or ".DS_Store" or "lost+found")))
            throw new BackupException($"'{Root}' contains something else than backups. Use an empty directory. Nothing was changed.");
        Directory.CreateDirectory(Root);
        FileStream held;
        try
        {
            held = new FileStream(Path.Combine(Root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new BackupException($"Another backup to '{Root}' is running.", ex);
        }

        try
        {
            Directory.CreateDirectory(Snapshots);
            Directory.CreateDirectory(Content);
            Directory.CreateDirectory(Incoming);
            // Only this program writes there, and what is left is from a backup that did not finish.
            foreach (var file in Directory.EnumerateFiles(Incoming).ToList())
                Remove(file);
            foreach (var partial in Directory.EnumerateDirectories(Snapshots, "*" + PartialSuffix).ToList())
            {
                foreach (var file in Directory.EnumerateFiles(partial).ToList())
                    Remove(file);
                Directory.Delete(partial);
            }

            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Names of all finished snapshots, the newest last.</summary>
    public List<string> Names() => Directory.Exists(Snapshots)
        ? [.. Directory.EnumerateDirectories(Snapshots).Where(path => File.Exists(Path.Combine(path, ManifestName))).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)]
        : [];

    /// <summary>Opens a finished snapshot.</summary>
    /// <param name="name">Null for the newest one.</param>
    public BackupSnapshot Open(string? name)
    {
        var names = Names();
        if (names.Count == 0)
            throw new BackupException($"There is no finished backup in '{Root}'.");
        if (name is not null && !names.Contains(name, StringComparer.Ordinal))
            throw new BackupException($"There is no backup '{name}' in '{Root}'. There are: {string.Join(", ", names)}.");
        var path = Path.Combine(Snapshots, name ?? names[^1]);
        try
        {
            using var stream = File.OpenRead(Path.Combine(path, ManifestName));
            var manifest = JsonSerializer.Deserialize<BackupManifest>(stream);
            if (manifest is null || manifest.Format != BackupManifest.CurrentFormat)
                throw new BackupException($"The backup '{path}' has format {manifest?.Format}, this version reads {BackupManifest.CurrentFormat}.");
            return new BackupSnapshot(path, manifest);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new BackupException($"The file {ManifestName} of the backup '{path}' is damaged.", ex);
        }
    }

    /// <summary>Starts a snapshot that counts only after <see cref="Finish"/>.</summary>
    public string Begin(string name)
    {
        var path = Path.Combine(Snapshots, name + PartialSuffix);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Finish(string partial, BackupManifest manifest)
    {
        DurableFileSystem.CreateText(Path.Combine(partial, ManifestName), JsonSerializer.Serialize(manifest, Indented));
        // Names of new content have to be on the disk before a manifest that needs them.
        DurableFileSystem.FlushDirectory(Content);
        Directory.Move(partial, partial[..^PartialSuffix.Length]);
        DurableFileSystem.FlushDirectory(Snapshots);
    }

    /// <summary>
    /// Opens the file instead of asking for its properties. A backup is often on a shared folder or a network drive, and
    /// those can go on telling the properties of a file that is gone.
    /// </summary>
    public bool HasContent(string id, long length)
    {
        try
        {
            using var file = File.OpenHandle(PathOf(id));
            return RandomAccess.GetLength(file) == length;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    public Stream OpenContent(string id) => new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);

    /// <summary>
    /// Copies content and returns its hash, or null when the source ended too early. It gets its name only when it is
    /// complete and on the disk.
    /// </summary>
    public async Task<string?> AddContentAsync(string id, long length, Stream source, CancellationToken cancellationToken)
    {
        var incoming = Path.Combine(Incoming, id);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var copied = 0L;
        try
        {
            var file = new FileStream(incoming, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    copied += read;
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }

                await Task.Run(() => file.Flush(flushToDisk: true), cancellationToken);
            }
        }
        catch
        {
            Remove(incoming);
            throw;
        }

        if (copied != length)
        {
            Remove(incoming);
            return null;
        }

        var target = PathOf(id);
        // A file with this name and another length was damaged after it was written.
        if (File.Exists(target))
            Remove(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await Task.Run(() => DurableFileSystem.Move(incoming, target), CancellationToken.None);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public async Task<string> HashAsync(string id, CancellationToken cancellationToken)
    {
        var stream = OpenContent(id);
        await using (stream.ConfigureAwait(false))
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    /// <summary>Starts a file of a table again after an attempt that has to be repeated.</summary>
    public static void RemoveTable(string partial, string table) => Remove(BackupSnapshot.FileOf(partial, table));

    private string PathOf(string id) => Path.Combine(Content, id[..2], id);

    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs",
        Justification = "Only for files of a backup that is not finished, and for content in a backup whose length is wrong. The store is never touched.")]
    private static void Remove(string path) => File.Delete(path);
}

/// <summary>One finished backup.</summary>
internal sealed class BackupSnapshot(string path, BackupManifest manifest)
{
    public string Name => Path.GetFileName(path);
    public BackupManifest Manifest => manifest;

    public static string FileOf(string directory, string table) => Path.Combine(directory, table + ".jsonl");

    /// <summary>Compares every file of a table with the manifest.</summary>
    public async Task CheckTablesAsync()
    {
        foreach (var table in manifest.Tables)
        {
            var file = FileOf(path, table.Name);
            if (!File.Exists(file))
                throw new BackupException($"The file '{file}' of the backup is missing.");
            using var stream = File.OpenRead(file);
            if (!Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(table.Sha256, StringComparison.Ordinal))
                throw new BackupException($"The file '{file}' of the backup is damaged.");
        }
    }

    /// <summary>The rows of a table, each an array in the order of its columns. A table the backup does not know is empty.</summary>
    public IEnumerable<JsonElement> Rows(string table)
    {
        if (manifest.Find(table) is null)
            yield break;
        foreach (var line in File.ReadLines(FileOf(path, table)))
        {
            using var row = JsonDocument.Parse(line);
            yield return row.RootElement;
        }
    }

    /// <summary>One column with text of all rows. Empty when the backup is older than the table.</summary>
    public List<string> Texts(string table, string column)
    {
        var position = manifest.Find(table)?.Columns.IndexOf(column) ?? -1;
        return position < 0 ? [] : [.. Rows(table).Select(row => row[position].GetString()!)];
    }

    public List<BackupChunk> Chunks() =>
        [.. Rows(StoreTables.Chunks).Select(row => new BackupChunk(row[0].GetString()!, row[1].GetInt64(), row[2].GetString()))];
}

/// <summary>Writes the rows of one table, a JSON array per line.</summary>
internal sealed class TableFile : IDisposable
{
    private static readonly JsonWriterOptions Options = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _name;
    private readonly FileStream _file;
    private readonly SHA256 _hash = SHA256.Create();
    private readonly CryptoStream _output;
    private readonly Utf8JsonWriter _json;
    private long _rows;

    public TableFile(string directory, string table)
    {
        _name = table;
        _file = new FileStream(BackupSnapshot.FileOf(directory, table), FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024);
        _output = new CryptoStream(_file, _hash, CryptoStreamMode.Write, leaveOpen: true);
        _json = new Utf8JsonWriter(_output, Options);
    }

    public void Add(ReadOnlySpan<object?> values)
    {
        _json.WriteStartArray();
        foreach (var value in values)
        {
            switch (value)
            {
                case null: _json.WriteNullValue(); break;
                case long number: _json.WriteNumberValue(number); break;
                case string text: _json.WriteStringValue(text); break;
                default: throw new InvalidOperationException($"Values of type {value.GetType()} are not part of a backup.");
            }
        }

        _json.WriteEndArray();
        _json.Flush();
        _json.Reset();
        _output.WriteByte((byte)'\n');
        _rows++;
    }

    /// <summary>Puts the file on the disk.</summary>
    public BackupTable Finish(IEnumerable<string> columns)
    {
        _output.FlushFinalBlock();
        _file.Flush(flushToDisk: true);
        return new BackupTable(_name, [.. columns], _rows, Convert.ToHexString(_hash.Hash!));
    }

    public void Dispose()
    {
        _json.Dispose();
        _output.Dispose();
        _hash.Dispose();
        _file.Dispose();
    }
}
