using System.Text.Json.Serialization;

namespace SpeBackup;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GraphRetryOptions(int MaxRetries = 4, int InitialDelayMs = 500, int MaxDelaySeconds = 300)
{
    public static GraphRetryOptions Default { get; } = new();

    internal TimeSpan MaxDelay => TimeSpan.FromSeconds(MaxDelaySeconds);

    public void Validate()
    {
        if (MaxRetries is < 0 or > 10)
            throw new ToolException("Retry maxRetries must be between 0 and 10.");
        if (MaxDelaySeconds is < 1 or > 300)
            throw new ToolException("Retry maxDelaySeconds must be between 1 and 300.");
        if (InitialDelayMs is < 100 or > 60000 || InitialDelayMs > MaxDelay.TotalMilliseconds)
            throw new ToolException("Retry initialDelayMs must be between 100 and 60000 ms and must not exceed the configured maximum delay.");
    }

    internal TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(InitialDelayMs * (1L << attempt) + Random.Shared.Next(250), MaxDelay.TotalMilliseconds));
}
