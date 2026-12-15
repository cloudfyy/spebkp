using System.Text.Json;

namespace SpeBackup;

internal sealed record ContainerCustomProperty(string Value, bool IsSearchable = false, bool IsPatternToken = false);

internal sealed record ContainerProperties(
    string Id, Guid ContainerTypeId, string DisplayName, string? Description, string Status,
    JsonElement? Settings, Dictionary<string, ContainerCustomProperty> CustomProperties)
{
    public void Validate()
    {
        if (!Format.IsContainer(Id) || ContainerTypeId == Guid.Empty || string.IsNullOrWhiteSpace(DisplayName) ||
            string.IsNullOrWhiteSpace(Status) || Settings is { ValueKind: not JsonValueKind.Object } ||
            CustomProperties is null || CustomProperties.Any(pair =>
                string.IsNullOrWhiteSpace(pair.Key) || pair.Key.StartsWith('@') || pair.Value?.Value is null))
            throw new ToolException("The container property record is incomplete or invalid.");
    }
}

internal sealed record ContainerPropertyRestoreResult(
    string Checkpoint, bool Applied, string[] Properties, string[] Settings,
    int CustomProperties, int SkippedSettings, int SkippedCustomProperties);

internal sealed class ContainerPropertyRestore(GraphDrive target)
{
    public async Task<ContainerPropertyRestoreResult> RunAsync(
        string checkpoint, ContainerProperties saved, bool apply, CancellationToken ct)
    {
        saved.Validate();
        var current = await target.ReadContainerPropertiesAsync(ct);
        if (current.ContainerTypeId != saved.ContainerTypeId || current.Status != "active")
            throw new ToolException("Container property restore requires an active target of the same container type.");

        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        if (saved.DisplayName != current.DisplayName)
            properties.Add("displayName", saved.DisplayName);
        if (saved.Description is { } description && description != current.Description)
            properties.Add("description", description);
        var propertyNames = properties.Keys.ToArray();

        var settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var skippedSettings = 0;
        if (saved.Settings is { } snapshot)
        {
            foreach (var field in snapshot.EnumerateObject())
            {
                if (field.Name.StartsWith("@odata.", StringComparison.Ordinal))
                    continue;
                var existing = Setting(current, field.Name);
                if (existing is { } value && JsonElement.DeepEquals(field.Value, value))
                    continue;
                if (CanUpdateSetting(field.Name, field.Value, existing))
                    settings.Add(field.Name, field.Value);
                else
                    skippedSettings++;
            }
        }
        if (settings.Count != 0)
            properties.Add("settings", settings);

        var custom = new Dictionary<string, ContainerCustomProperty>(StringComparer.Ordinal);
        var skippedCustom = 0;
        foreach (var (name, value) in saved.CustomProperties)
        {
            var existing = current.CustomProperties.GetValueOrDefault(name);
            if (value == existing)
                continue;
            if (value.IsPatternToken || existing is { IsPatternToken: true })
                skippedCustom++;
            else
                custom.Add(name, value);
        }

        if (apply && (properties.Count != 0 || custom.Count != 0))
        {
            if (properties.Count != 0)
                await target.PatchContainerPropertiesAsync(properties, ct);
            if (custom.Count != 0)
                await target.PatchCustomPropertiesAsync(custom, ct);

            var observed = await target.ReadContainerPropertiesAsync(ct);
            if (observed.ContainerTypeId != current.ContainerTypeId || observed.Status != current.Status ||
                (properties.ContainsKey("displayName") && observed.DisplayName != saved.DisplayName) ||
                (properties.ContainsKey("description") && observed.Description != saved.Description) ||
                settings.Any(pair => Setting(observed, pair.Key) is not { } value || !JsonElement.DeepEquals(value, pair.Value)) ||
                custom.Any(pair => observed.CustomProperties.GetValueOrDefault(pair.Key) != pair.Value))
                throw new ToolException("The container property updates could not be verified. Some updates may have applied; preview again before retrying.");
        }

        return new ContainerPropertyRestoreResult(
            checkpoint, apply, propertyNames, settings.Keys.ToArray(), custom.Count, skippedSettings, skippedCustom);
    }

    private static JsonElement? Setting(ContainerProperties properties, string name) =>
        properties.Settings is { } settings && settings.TryGetProperty(name, out var value) ? value : null;

    private static bool CanUpdateSetting(string name, JsonElement desired, JsonElement? existing) => name switch
    {
        "isOcrEnabled" => desired.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "isItemVersioningEnabled" => desired.ValueKind == JsonValueKind.True,
        "itemMajorVersionLimit" => desired.ValueKind == JsonValueKind.Number && desired.TryGetInt32(out var limit) &&
            existing is { ValueKind: JsonValueKind.Number } current && current.TryGetInt32(out var currentLimit) &&
            currentLimit > 0 && limit > currentLimit,
        _ => false
    };
}
