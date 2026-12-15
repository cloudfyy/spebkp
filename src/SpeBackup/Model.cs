using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpeBackup;

internal sealed class ToolException(string message) : Exception(message);

internal enum ItemKind { File, Folder, Deleted }
internal enum ConflictMode { Skip, Rename, Overwrite, Version }

internal sealed record Entry(
    string Id, ItemKind Kind, string? ParentId = null, string? Name = null, long Size = 0,
    string? ETag = null, string? CTag = null, DateTimeOffset? Modified = null, string? Sha256 = null)
{
    public bool CanReuse(Entry old) =>
        Kind == ItemKind.File && old.Kind == ItemKind.File && old.Size == Size && old.Sha256 is not null &&
        (CTag is not null ? CTag == old.CTag : ETag is not null && ETag == old.ETag);
}

internal sealed record TreeItem(Entry Entry, string Path, string ParentPath);

internal sealed record Delta(string RootId, string Cursor, IReadOnlyDictionary<string, Entry> Entries);

internal interface ISourceDrive
{
    string ContainerId { get; }
    Task<Delta> ReadDeltaAsync(string? cursor, CancellationToken ct);
    Task CopyFileAsync(Entry item, Stream destination, CancellationToken ct);
    Task<RangeSource> OpenFileRangesAsync(Entry item, CancellationToken ct);
    Task<(AccessAudit? Access, ContainerProperties? Properties)> CaptureContainerAsync(
        bool captureAccess, bool captureProperties, CancellationToken ct);
    Task<FileMetadataReport> CaptureFileMetadataAsync(IReadOnlyCollection<Entry> files, int concurrency, CancellationToken ct);
    Task<SourceFileVersions> ReadFileVersionsAsync(Entry item, CancellationToken ct);
    Task RecheckFileVersionsAsync(Entry item, string? currentVersionId, CancellationToken ct);
    Task CopyFileVersionAsync(string itemId, FileVersion version, Stream destination, CancellationToken ct);
    Task<RangeSource> OpenFileVersionRangesAsync(string itemId, FileVersion version, CancellationToken ct);
}

internal sealed record AccessAudit(JsonElement Container, IReadOnlyList<JsonElement> Permissions);

internal sealed record TargetItem(string Id, ItemKind Kind, long Size, string? ETag);

internal sealed class UploadSessionState(string url, bool commitAttempted = false)
{
    public string Url { get; } = url;
    public bool CommitAttempted { get; } = commitAttempted;
}

internal sealed record UploadResume(UploadSessionState? Session, Func<UploadSessionState, CancellationToken, Task> SaveAsync);
internal sealed class UploadSessionExpiredException : Exception;

internal interface ITargetDrive
{
    Task<string> RootIdAsync(CancellationToken ct);
    Task<bool> IsVersioningEnabledAsync(CancellationToken ct);
    Task<TargetItem?> FindAsync(string parentId, string name, CancellationToken ct);
    Task<TargetItem> CreateFolderAsync(string parentId, string name, CancellationToken ct);
    Task<TargetItem> WriteFileAsync(string parentId, string name, TargetItem? existing, Stream content, CancellationToken ct,
        UploadResume? resume = null);
    Task<string> HashFileAsync(string itemId, CancellationToken ct);
}

internal static class Format
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static bool IsId(string? value) =>
        value is { Length: > 0 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '!');

    public static bool IsContainer(string? value) =>
        IsId(value) && value is not null && value.StartsWith("b!", StringComparison.Ordinal) && value.Length > 2;

    public static bool IsCheckpoint(string? value) =>
        value is { Length: 32 } && value.All(IsHex);

    public static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(IsHex);

    public static bool IsMonth(string value) =>
        value.Length == 7 && value[4] == '-' && value.Where((_, i) => i != 4).All(char.IsAsciiDigit) &&
        DateOnly.TryParseExact($"{value}-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _);

    public static bool IsName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 255 && value is not ("." or "..") &&
        !value.Any(c => char.IsControl(c) || "\"*/:<>?\\|".Contains(c));

    public static string[] SplitPath(string? value)
    {
        if (value is null)
            return [];
        var parts = value.Split('/');
        if (parts.Any(part => !IsName(part)))
            throw new ToolException("Use a relative SPE path with valid names separated by '/'.");
        return parts;
    }

    public static string ScopeKey(string container) => Hash(SHA256.HashData(Encoding.UTF8.GetBytes(container)));
    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(bytes);
    public static string NewId() => Guid.NewGuid().ToString("N");

    private static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';
}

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
