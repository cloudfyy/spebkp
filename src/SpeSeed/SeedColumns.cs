using System.Text.Json;
using SpeBackup;

namespace SpeSeed;

internal static class SeedColumns
{
    public const int NewColumnMaxLength = 255;

    public static bool SupportsTag(string name, JsonElement definition, string tag)
    {
        var text = MetadataColumn.Field(definition, "text");
        return MetadataColumn.IsWritable(name, definition) &&
            MetadataColumn.IsPlainText(text) && MetadataColumn.AcceptsText(text, tag);
    }

    public static void ValidateCustomNames(IEnumerable<string> names)
    {
        foreach (var name in names)
            if (!MetadataColumn.IsCustomName(name))
                throw new ToolException($"'{name}' is not a custom column name. Specify a test column that is not a system field.");
    }

    public static async Task<(string[] Created, string[] Existing)> CreateMissingAsync(
        GraphDrive drive, IReadOnlyList<string> names, CancellationToken ct)
    {
        var definitions = await drive.ReadColumnDefinitionsAsync(ct);
        var probeTag = SeedPlan.ColumnProbeTag(Format.NewId());
        var missing = new List<string>();
        var existing = new List<string>();
        foreach (var name in names)
        {
            if (definitions.TryGetValue(name, out var definition))
            {
                if (!SupportsTag(name, definition, probeTag))
                    throw new ToolException($"Existing column '{name}' is not writable plain text or cannot accept a test tag. No columns were created.");
                existing.Add(name);
            }
            else
            {
                if (definitions.Keys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } actual)
                    throw new ToolException($"Column '{name}' matches existing internal name '{actual}' with different casing. No columns were created.");
                missing.Add(name);
            }
        }

        if (missing.Count > 0)
        {
            foreach (var name in missing)
                await drive.CreateOptionalTextColumnAsync(name, NewColumnMaxLength, ct);

            var observed = await drive.ReadColumnDefinitionsAsync(ct);
            foreach (var name in missing)
            {
                if (!observed.TryGetValue(name, out var definition) || !SupportsTag(name, definition, probeTag) ||
                    MetadataColumn.Field(definition, "required").ValueKind == JsonValueKind.True ||
                    MetadataColumn.Field(MetadataColumn.Field(definition, "text"), "allowMultipleLines").ValueKind == JsonValueKind.True)
                    throw new ToolException($"Graph did not confirm '{name}' as an optional writable single-line text column. Inspect the test container before retrying.");
            }
        }

        return ([.. missing], [.. existing]);
    }
}
