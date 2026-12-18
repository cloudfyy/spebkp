using System.Net.Http.Headers;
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

internal sealed record ItemFieldState(TargetItem Item, string? ListItemETag, JsonElement Fields)
{
    public bool Matches(string name, JsonElement desired) =>
        Fields.TryGetProperty(name, out var actual) && JsonElement.DeepEquals(desired, actual);

    public string RequireConditionalETag() =>
        ListItemETag is { } etag && EntityTagHeaderValue.TryParse(etag, out var tag) &&
        tag != EntityTagHeaderValue.Any && !tag.IsWeak
            ? etag : throw new ToolException("The target item has no usable list item ETag for a conditional metadata update.");
}

internal interface IItemMetadataTarget
{
    Task<Dictionary<string, JsonElement>> ReadColumnDefinitionsAsync(CancellationToken ct);
    Task<ItemFieldState> ReadItemFieldsAsync(string itemId, ItemKind kind, CancellationToken ct);
    Task PatchItemFieldsAsync(string itemId, string listItemETag, Dictionary<string, JsonElement> changes, CancellationToken ct);
}

internal static class MetadataColumn
{
    private static readonly HashSet<string> SystemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "ID", "UniqueId", "Author", "Editor", "Created", "Modified", "Created_x0020_By", "Modified_x0020_By",
        "Name", "FileRef", "FileLeafRef", "FileDirRef", "FSObjType", "ContentType", "ContentTypeId", "ComplianceAssetId", "Description"
    };

    public static bool IsCustomName(string name) =>
        !name.StartsWith('_') && !SystemFields.Contains(name);

    public static bool IsWritable(string name, JsonElement definition) =>
        IsCustomName(name) &&
        Field(definition, "readOnly").ValueKind == JsonValueKind.False &&
        Field(definition, "hidden").ValueKind != JsonValueKind.True;

    public static bool IsPlainText(JsonElement definition) =>
        definition.ValueKind == JsonValueKind.Object &&
        Field(definition, "appendChangesToExistingText").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False &&
        (Field(definition, "textType").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || Text(definition, "textType") == "plain");

    public static bool AcceptsText(JsonElement definition, string text) =>
        (Field(definition, "maxLength") is not { ValueKind: JsonValueKind.Number } max ||
            (max.TryGetInt32(out var length) && (length <= 0 || text.Length <= length))) &&
        (!text.Any(c => c is '\r' or '\n') || Field(definition, "allowMultipleLines").ValueKind == JsonValueKind.True);

    public static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    public static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
