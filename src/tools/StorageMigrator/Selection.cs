using System.Collections.Concurrent;

namespace StorageMigrator;

/// <summary>What a source consists of. A bucket counts as a container, because it becomes one.</summary>
internal enum ItemKind
{
    Container,
    Queue,
    Table,
    Share
}

/// <summary>Where one item of the source goes.</summary>
/// <param name="Name">Name of the container, queue, table or share in the target.</param>
/// <param name="Folder">For containers, put in front of the name of every blob. Empty, or ends with a slash.</param>
internal sealed record Destination(string Name, string Folder = "")
{
    /// <summary>Reads "container" and "container/some/folder".</summary>
    public static Destination Parse(string text)
    {
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
            return new Destination(text);
        var folder = text[(slash + 1)..].TrimEnd('/');
        // URLs with such parts are shortened before they are sent, so the blobs would end up elsewhere.
        if (folder.Length > 0 && folder.Split('/').Any(part => part is "" or "." or ".."))
            throw new FormatException($"'{folder}' cannot be a folder, because a part of it is empty, '.' or '..'.");
        return new Destination(text[..slash], folder.Length == 0 ? "" : folder + "/");
    }

    /// <summary>Tells copies of different sources apart in the journal, also when they went to the same place.</summary>
    /// <param name="source">Name of the item in the source.</param>
    /// <returns>Only the name when both sides have the same, which is what journals of older versions have.</returns>
    public string KeyFrom(string source) => Name.Equals(source, StringComparison.Ordinal) ? Name : $"{Name} < {source}";
}

/// <summary>Which items of the source are copied, and where to.</summary>
internal sealed class Selection
{
    private readonly IReadOnlyDictionary<(ItemKind Kind, string Name), Destination>? _chosen;
    private readonly IReadOnlySet<string> _names;
    private readonly Destination? _container;
    private readonly ConcurrentDictionary<(ItemKind Kind, string Name), bool> _found = new();
    private readonly Dictionary<string, ConcurrentDictionary<string, string>> _shared = new(StringComparer.Ordinal);

    /// <param name="names">Names of any kind. Empty for everything.</param>
    /// <param name="container">For a single container or bucket, when it does not keep its name.</param>
    public Selection(IReadOnlySet<string> names, Destination? container)
    {
        _names = names;
        _container = container;
    }

    /// <param name="chosen">Every item with its destination. Nothing else is copied.</param>
    public Selection(IReadOnlyDictionary<(ItemKind Kind, string Name), Destination> chosen)
    {
        _names = new HashSet<string>(StringComparer.Ordinal);
        _chosen = chosen;
        foreach (var items in chosen.GroupBy(item => (item.Key.Kind, item.Value.Name)).Where(items => items.Skip(1).Any()))
        {
            if (items.Key.Kind != ItemKind.Container || items.GroupBy(item => item.Value.Folder, StringComparer.Ordinal).Any(same => same.Skip(1).Any()))
                throw new FormatException($"Two sources cannot go to the same place in '{items.Key.Name}'.");
            _shared[items.Key.Name] = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>What was asked for and the source does not have. A typo must not look like a finished copy.</summary>
    public IEnumerable<string> NotFound => _chosen is null
        ? _names.Where(name => !_found.Keys.Any(item => item.Name.Equals(name, StringComparison.Ordinal)))
        : _chosen.Keys.Where(item => !_found.ContainsKey(item)).Select(item => $"{item.Kind.ToString().ToLowerInvariant()} {item.Name}");

    /// <summary>Asked for every item that the source has. Null when it is not copied.</summary>
    public Destination? Find(ItemKind kind, string name)
    {
        _found[(kind, name)] = true;
        if (_chosen is not null)
            return _chosen.GetValueOrDefault((kind, name));
        if (_names.Count > 0 && !_names.Contains(name))
            return null;
        return kind == ItemKind.Container && _container is not null ? _container : new Destination(name);
    }

    /// <summary>
    /// The blobs that this run has put into a container, with the source of each. Null when only one source goes there.
    /// Folders can lie in each other, so two sources can have the same place for a blob, and would replace each other in
    /// every run.
    /// </summary>
    public ConcurrentDictionary<string, string>? PlacesTakenIn(string container) => _shared.GetValueOrDefault(container);
}
