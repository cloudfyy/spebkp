namespace SpeBackup;

internal sealed record TreeItem(Entry Entry, string Path, string ParentPath);

internal static class EntryTree
{
    public static bool EqualPath(string left, string right) =>
        string.Equals(left.Normalize(), right.Normalize(), StringComparison.OrdinalIgnoreCase);

    public static TreeItem FindPath(List<TreeItem> tree, string path) =>
        tree.Find(item => EqualPath(item.Path, path))
        ?? throw new ToolException("The requested file or folder is absent from the chosen checkpoint.");

    public static List<TreeItem> Build(string rootId, IReadOnlyDictionary<string, Entry> entries, bool requireHashes = true)
    {
        if (!Format.IsId(rootId) || entries.ContainsKey(rootId))
            throw new ToolException("Invalid snapshot root.");
        var children = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
        foreach (var (id, item) in entries)
        {
            if (id != item.Id || !Format.IsId(id) || !Format.IsId(item.ParentId) || item.ParentId is null ||
                !Format.IsName(item.Name) || item.Size < 0 ||
                item.Kind is not (ItemKind.File or ItemKind.Folder) ||
                (item.Kind == ItemKind.File && requireHashes && !Format.IsHash(item.Sha256)))
                throw new ToolException("Invalid or unsupported item in the snapshot.");
            if (!children.TryGetValue(item.ParentId, out var siblings))
                children.Add(item.ParentId, siblings = []);
            siblings.Add(item);
        }

        var result = new List<TreeItem>(entries.Count);
        var folders = new Queue<(string Id, string Path)>();
        folders.Enqueue((rootId, ""));
        while (folders.TryDequeue(out var parent))
        {
            if (!children.TryGetValue(parent.Id, out var siblings))
                continue;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in siblings.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                var name = item.Name ?? throw new ToolException("Snapshot item has no name.");
                if (!names.Add(name.Normalize()))
                    throw new ToolException("The snapshot has ambiguous names in a folder.");
                var path = parent.Path.Length == 0 ? name : $"{parent.Path}/{name}";
                result.Add(new TreeItem(item, path, parent.Path));
                if (item.Kind == ItemKind.Folder)
                    folders.Enqueue((item.Id, path));
            }
        }
        if (result.Count != entries.Count)
            throw new ToolException("Snapshot has a missing parent, invalid folder, or cycle; no checkpoint was published.");
        return result;
    }
}
