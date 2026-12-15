using System.Text.Json;

namespace SpeBackup;

internal sealed record FileVersion(string Id, long Size, DateTimeOffset? ModifiedAt, JsonElement? ModifiedBy, string? Sha256 = null)
{
    public static bool IsVersionId(string? value) =>
        value is { Length: > 0 and <= 256 } && value is not ("." or "..") &&
        !value.Equals("current", StringComparison.OrdinalIgnoreCase) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '!');
}

internal sealed record SourceFileVersions(string? CurrentVersionId, FileVersion[] PreviousVersions);
internal sealed record ArchivedFileVersions(string? CurrentVersionId, string CurrentSha256, FileVersion[] PreviousVersions);

internal sealed record FileVersionReport(string ContainerId, Dictionary<string, ArchivedFileVersions> Files)
{
    public void ValidateSource(string scope)
    {
        if (!Format.IsContainer(ContainerId) || Format.ScopeKey(ContainerId) != scope)
            throw new ToolException("The file version report does not match the backup source.");
    }

    public void ValidateCoverage(IReadOnlyDictionary<string, Entry> entries)
    {
        if (Files is null || Files.Count != entries.Values.Count(entry => entry.Kind == ItemKind.File))
            throw new ToolException("The file version report does not match the checkpoint files.");
        foreach (var (id, history) in Files)
        {
            if (!entries.TryGetValue(id, out var file) || file.Kind != ItemKind.File ||
                history is not { PreviousVersions: { } previous } || !Format.IsHash(history.CurrentSha256) ||
                history.CurrentSha256 != file.Sha256 ||
                (history.CurrentVersionId is { } current ? !FileVersion.IsVersionId(current) : previous.Length != 0))
                throw new ToolException("The file version report does not match the checkpoint files.");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (history.CurrentVersionId is { } currentId)
                ids.Add(currentId);
            foreach (var version in previous)
                if (version is null || !FileVersion.IsVersionId(version.Id) || !ids.Add(version.Id) ||
                    version.Size < 0 || !Format.IsHash(version.Sha256))
                    throw new ToolException("The file version report contains an invalid or duplicate historical version.");
        }
    }
}
