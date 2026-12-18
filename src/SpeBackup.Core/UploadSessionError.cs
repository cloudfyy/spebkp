using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpeBackup;

internal static class UploadSessionError
{
    private const int MaxBodyBytes = 16 * 1024;
    private const int MaxMessageCharacters = 1024;
    private static readonly Regex PrivateText = new("""
        https?://\S+ | \bBearer\s+\S+ | \beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+
        | \b(?:client_secret|access_token|refresh_token|AccountKey|SharedAccessKey|sig)\s*[:=]\s*["']?[^"'\s&,;]+
        | \bb![A-Za-z0-9_-]+ | \b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b
        | \b[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}\b
        | \b[a-z]:[\\/]\S+ | /(?:home|etc|var|tmp|mnt)/\S+
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking);

    public static async Task<UploadSessionFailure> ReadAsync(HttpResponseMessage response, long fileBytes, CancellationToken ct)
    {
        var requestId = response.Headers.TryGetValues("request-id", out var ids) ? Id(ids.FirstOrDefault()) : null;
        var failure = new UploadSessionFailure((int)response.StatusCode, fileBytes, requestId, response.Headers.Date);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (response.Content.Headers.ContentLength > MaxBodyBytes)
                return failure with { DetailsUnavailable = "Graph error body exceeded the diagnostic size limit." };
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[MaxBodyBytes + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token);
            if (length > MaxBodyBytes)
                return failure with { DetailsUnavailable = "Graph error body exceeded the diagnostic size limit." };
            if (length == 0)
                return failure with { DetailsUnavailable = "Graph did not provide an error body." };

            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            var error = Field(json.RootElement, "error");
            if (error.ValueKind != JsonValueKind.Object)
                return failure with { DetailsUnavailable = "Graph did not provide an error object." };
            var inner = Field(error, "innerError");
            if (inner.ValueKind != JsonValueKind.Object)
                inner = Field(error, "innererror");
            var code = ErrorCode(error);
            var innerCode = ErrorCode(inner);
            var message = Redact(Text(error, "message"));
            return failure with
            {
                RequestId = requestId ?? Id(Text(inner, "request-id")),
                ErrorCode = code,
                InnerErrorCode = innerCode,
                Message = message,
                DetailsUnavailable = code is null && innerCode is null && message is null
                    ? "Graph did not provide a usable error code or message." : null
            };
        }
        catch (JsonException)
        {
            return failure with { DetailsUnavailable = "Graph error body was not valid JSON." };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return failure with { DetailsUnavailable = "Reading Graph error details timed out." };
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            return failure with { DetailsUnavailable = "Graph error body could not be read." };
        }
    }

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Field(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static string? ErrorCode(JsonElement error) =>
        Text(error, "code") is { Length: > 0 and <= 64 } code && Id(code) is null &&
        code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? code : null;

    private static Guid? Id(string? value) => Guid.TryParseExact(value, "D", out var id) ? id : null;

    private static string? Redact(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;
        if (message.Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
            return "[redacted]";
        var safe = PrivateText.Replace(new string(message.Select(c => char.IsControl(c) ? ' ' : c).ToArray()), "[redacted]");
        return safe.Length <= MaxMessageCharacters ? safe : safe[..MaxMessageCharacters] + "...";
    }
}
