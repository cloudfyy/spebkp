using System.Text.Json;

namespace SpeBackup;

internal sealed record FileMetadata(
    DateTimeOffset? CreatedAt, DateTimeOffset? ModifiedAt, JsonElement? CreatedBy, JsonElement? ModifiedBy,
    Dictionary<string, JsonElement> Fields, Dictionary<string, JsonElement> LookupIds);

internal sealed record FileMetadataReport(
    string ContainerId, Dictionary<string, JsonElement> Columns, Dictionary<string, FileMetadata> Files)
{
    public void Validate(string scope)
    {
        if (!Format.IsContainer(ContainerId) || Format.ScopeKey(ContainerId) != scope || Columns is null || Files is null ||
            Columns.Any(pair => !IsColumnName(pair.Key) || pair.Value.ValueKind != JsonValueKind.Object ||
                !pair.Value.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString() != pair.Key) ||
            Files.Any(pair => !Format.IsId(pair.Key) || pair.Value is not { Fields: { } fields, LookupIds: { } lookupIds } ||
                fields.Keys.Any(name => !Columns.ContainsKey(name)) || lookupIds.Keys.Any(name => !Columns.ContainsKey(name))))
            throw new ToolException("The file metadata report is invalid or does not match the backup source.");
    }

    public static bool IsColumnName(string? name) => Format.IsName(name) && name is not null && !name.Contains('@');

    public void ValidateCoverage(IReadOnlyDictionary<string, Entry> entries)
    {
        if (Files is null || Files.Count != entries.Values.Count(entry => entry.Kind == ItemKind.File) ||
            Files.Keys.Any(key => !entries.TryGetValue(key, out var entry) || entry.Kind != ItemKind.File))
            throw new ToolException("The file metadata report does not match the checkpoint files.");
    }
}

internal sealed record FileFieldState(TargetItem Item, string? ListItemETag, JsonElement Fields);
internal sealed record RestoredFile(string SourceItemId, string TargetItemId);
internal sealed record RestoreCompletion(string TargetContainer, RestoreSummary Summary, RestoredFile[] Verified);
