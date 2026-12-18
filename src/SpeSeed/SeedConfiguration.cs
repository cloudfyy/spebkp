using System.Text.Json;
using System.Text.Json.Serialization;
using SpeBackup;

namespace SpeSeed;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SeedConfiguration(
    string? TargetContainer, string[]? Columns, string? Manifest, Dictionary<string, string> Environment,
    GraphRetryOptions? Retry = null)
{
    private static readonly HashSet<string> EnvironmentKeys = new(StringComparer.Ordinal)
    {
        "SPE_CLOUD", "SPE_TENANT_ID", "SPE_MI_CLIENT_ID", "SPE_VAULT_URL", "SPE_SCRATCH_DIR",
        "SPE_RESTORE_CLIENT_ID", "SPE_RESTORE_SECRET_NAME", "SPE_RESTORE_CERTIFICATE_PATH",
        "SPE_RESTORE_CERTIFICATE_THUMBPRINT"
    };

    public string? GetSetting(string name) => Environment.GetValueOrDefault(name);

    public static SeedConfiguration? Read(string? path)
    {
        if (path is null)
            return null;
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
            throw new ToolException("--config must be an absolute .json file path outside Git.");

        var file = new FileInfo(path);
        _ = AzureServices.ProtectedDirectory(file.DirectoryName
            ?? throw new ToolException("--config must name a file."), "--config");
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ToolException("--config must name an existing file and cannot be a symbolic link.");

        try
        {
            using var input = file.OpenRead();
            var settings = JsonSerializer.Deserialize<WorkerConfiguration>(input, Format.Json)?.Seed
                ?? throw new ToolException("--config must contain a seed configuration object.");
            if (settings.Environment is null)
                throw new ToolException("--config must contain a seed.environment object.");
            if (settings.Environment.Any(pair => !EnvironmentKeys.Contains(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
                throw new ToolException("seed.environment must contain only supported Seed setting names and nonempty string values.");
            settings.Retry?.Validate();
            return settings;
        }
        catch (JsonException error)
        {
            var location = error.LineNumber is { } line ? $" at line {line + 1}" : "";
            throw new ToolException($"Invalid seed configuration JSON{location}. Check field names and types; --apply is a command-line switch only.");
        }
    }

    private sealed record WorkerConfiguration(SeedConfiguration? Seed);
}
