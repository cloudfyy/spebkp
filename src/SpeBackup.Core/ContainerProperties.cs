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
