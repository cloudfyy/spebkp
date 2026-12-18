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
