using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Core;

namespace SpeBackup;

internal sealed class GraphDrive(HttpClient http, Cloud cloud, TokenCredential credential, string container)
    : ISourceDrive, ITargetDrive
{
    private const int ChunkSize = 32 * 320 * 1024;
    private const string ItemFields = "id,name,parentReference,folder,file,deleted,size,eTag,cTag,lastModifiedDateTime";
    private readonly string drive = $"drives/{Segment(container)}";
    private readonly string storage = $"storage/fileStorage/containers/{Segment(container)}";
    private long throttleUntil;

    public async Task<Delta> ReadDeltaAsync(string? cursor, CancellationToken ct)
    {
        var rootId = await RootIdAsync(ct);
        var url = cursor is null ? Endpoint($"{drive}/root/delta?$select={ItemFields}") : GraphLink(cursor);
        var seen = new HashSet<Uri>();
        var result = new Dictionary<string, Entry>(StringComparer.Ordinal);
        while (seen.Add(url))
        {
            using var response = await SendGraphAsync(HttpMethod.Get, url, ct);
            if (response.StatusCode == HttpStatusCode.Gone && cursor is not null)
                throw new CursorExpiredException();
            Require(response, "read the drive delta", HttpStatusCode.OK);
            var page = await ReadObjectAsync(response, ct);
            foreach (var item in ReadArray(page, "value").EnumerateArray())
            {
                var id = RequiredId(item);
                if (id == rootId && !HasObject(item, "deleted"))
                    continue;
                result[id] = ReadChange(item, id);
            }
            if (Text(page, "@odata.nextLink") is { } next)
            {
                url = GraphLink(next);
                continue;
            }
            var terminal = Text(page, "@odata.deltaLink")
                ?? throw new ToolException("Graph delta ended without a new checkpoint cursor.");
            GraphLink(terminal);
            return new Delta(rootId, terminal, result);
        }
        throw new ToolException("Graph returned a repeated delta page link.");
    }

    public async Task<string> RootIdAsync(CancellationToken ct) =>
        RequiredId(await GetObjectAsync($"{drive}/root?$select=id", "read the drive root", ct));

    public async Task CopyFileAsync(Entry item, Stream destination, CancellationToken ct)
    {
        SourceVersion(item);
        using (var response = await OpenFileAsync(item.Id, ct))
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            await RangeSource.CopyWholeBodyAsync(body, destination, item.Size, ct);
        }
        await ReadMatchingSourceAsync(item, includeDownloadUrl: false, ct);
    }

    public async Task<RangeSource> OpenFileRangesAsync(Entry item, CancellationToken ct)
    {
        var version = SourceVersion(item);
        var download = await ReadDownloadUrlAsync(ct);
        return new RangeSource($"spe/{cloud.Graph.IdnHost}/{container}/{item.Id}", version, item.Size, ReadAsync,
            async token => { await ReadMatchingSourceAsync(item, includeDownloadUrl: false, token); });

        async Task<Uri> ReadDownloadUrlAsync(CancellationToken token)
        {
            var metadata = await ReadMatchingSourceAsync(item, includeDownloadUrl: true, token);
            if (Text(metadata, "@microsoft.graph.downloadUrl") is not { } link)
                throw new RangeDownloadUnavailableException();
            return Uri.TryCreate(link, UriKind.Absolute, out var url)
                ? TransferLink(url)
                : throw new ToolException("Graph returned an invalid file download URL.");
        }

        async Task ReadAsync(long offset, Memory<byte> buffer, CancellationToken token)
        {
            var range = new RangeHeaderValue(offset, offset + buffer.Length - 1);
            using var response = await OpenTransferAsync(download, range, token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                download = await ReadDownloadUrlAsync(token);
                using var renewed = await OpenTransferAsync(download, range, token);
                await CopyRangeAsync(renewed, offset, buffer, token);
            }
            else
            {
                await CopyRangeAsync(response, offset, buffer, token);
            }
        }

        async Task CopyRangeAsync(HttpResponseMessage response, long offset, Memory<byte> buffer, CancellationToken token)
        {
            if (response.StatusCode == HttpStatusCode.OK)
                throw new RangeDownloadUnavailableException();
            Require(response, "download a source file byte range", HttpStatusCode.PartialContent);
            await using var body = await response.Content.ReadAsStreamAsync(token);
            await RangeSource.ReadBodyAsync(body, response.Content.Headers.ContentRange, offset, buffer, item.Size, token);
        }
    }

    private static string SourceVersion(Entry item) =>
        item.ETag is { } etag ? $"etag:{etag}" :
        item.CTag is { } ctag ? $"ctag:{ctag}" :
        throw new ToolException("Graph did not supply a content or item ETag for a source file.");

    private async Task<JsonElement> ReadMatchingSourceAsync(Entry item, bool includeDownloadUrl, CancellationToken ct)
    {
        var fields = includeDownloadUrl ? "id,eTag,cTag,size,@microsoft.graph.downloadUrl" : "id,eTag,cTag,size";
        var metadata = await GetObjectAsync($"{drive}/items/{Segment(item.Id)}?$select={fields}", "recheck the source file", ct);
        var unchanged = item.ETag is not null ? Text(metadata, "eTag") == item.ETag : Text(metadata, "cTag") == item.CTag;
        if (RequiredId(metadata) != item.Id || !unchanged || Number(metadata, "size") != item.Size)
            throw new ToolException("A source file changed while it was being copied. Retry without advancing the checkpoint.");
        return metadata;
    }

    public async Task<AccessAudit> ReadAccessAsync(CancellationToken ct)
    {
        var properties = await GetObjectAsync(storage, "read container properties", ct);
        var url = Endpoint($"{storage}/permissions");
        var seen = new HashSet<Uri>();
        var permissions = new List<JsonElement>();
        while (seen.Add(url))
        {
            using var response = await SendGraphAsync(HttpMethod.Get, url, ct);
            Require(response, "read container-scoped permissions", HttpStatusCode.OK);
            var page = await ReadObjectAsync(response, ct);
            permissions.AddRange(ReadArray(page, "value").EnumerateArray());
            if (Text(page, "@odata.nextLink") is not { } link)
                return new AccessAudit(properties, permissions);
            url = GraphLink(link);
        }
        throw new ToolException("Graph returned a repeated permissions page link.");
    }

    public async Task<bool> IsVersioningEnabledAsync(CancellationToken ct)
    {
        var result = await GetObjectAsync(storage, "check target container versioning", ct);
        return Property(Property(result, "settings"), "isItemVersioningEnabled").ValueKind == JsonValueKind.True;
    }

    public async Task<TargetItem?> FindAsync(string parentId, string name, CancellationToken ct)
    {
        var url = Endpoint($"{drive}/items/{Segment(parentId)}:/{Segment(name)}?$select=id,file,folder,size,eTag");
        using var response = await SendGraphAsync(HttpMethod.Get, url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        Require(response, "inspect a target path", HttpStatusCode.OK);
        return ReadTarget(await ReadObjectAsync(response, ct));
    }

    public async Task<TargetItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
    {
        var url = Endpoint($"{drive}/items/{Segment(parentId)}/children");
        using var response = await SendGraphAsync(HttpMethod.Post, url, ct, () => JsonContent.Create(
            new Dictionary<string, object> { ["name"] = name, ["folder"] = new { }, ["@microsoft.graph.conflictBehavior"] = "fail" }));
        Require(response, "create a target folder", HttpStatusCode.Created);
        var item = ReadTarget(await ReadObjectAsync(response, ct));
        if (item.Kind != ItemKind.Folder)
            throw new ToolException("Graph did not return a folder after creation.");
        return item;
    }

    public async Task<TargetItem> WriteFileAsync(
        string parentId, string name, TargetItem? existing, Stream content, CancellationToken ct, UploadResume? resume = null)
    {
        var path = existing is null
            ? $"{drive}/items/{Segment(parentId)}:/{Segment(name)}:"
            : $"{drive}/items/{Segment(existing.Id)}";
        var etag = existing is null ? null : existing.ETag
            ?? throw new ToolException("A conditional update needs the target ETag.");
        if (content.Length <= ChunkSize)
        {
            if (resume?.Session is not null)
                throw new ToolException("The saved upload session is not valid for this file size.");
            var suffix = existing is null ? "/content?@microsoft.graph.conflictBehavior=fail" : "/content";
            using var response = await SendGraphAsync(HttpMethod.Put, Endpoint(path + suffix), ct,
                () => new StreamContent(content) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } },
                ifMatch: etag, createOnly: existing is null);
            Require(response, "upload the target file", HttpStatusCode.OK, HttpStatusCode.Created);
            return ReadTarget(await ReadObjectAsync(response, ct));
        }

        if (resume?.Session is { } saved)
        {
            var url = UploadLink(saved.Url);
            var offset = await ReadUploadOffsetAsync(url, content.Length, resumable: true, ct);
            return await UploadRangesAsync(url, content, offset, resume, ct);
        }

        using var created = await SendGraphAsync(HttpMethod.Post, Endpoint($"{path}/createUploadSession"), ct,
            () => JsonContent.Create(new
            {
                item = new Dictionary<string, string>
                {
                    ["name"] = name,
                    ["@microsoft.graph.conflictBehavior"] = existing is null ? "fail" : "replace"
                }
            }), ifMatch: etag);
        Require(created, "create an upload session", HttpStatusCode.OK);
        var upload = UploadLink(Text(await ReadObjectAsync(created, ct), "uploadUrl"));
        if (resume is not null)
            await resume.SaveAsync(new UploadSessionState(upload.AbsoluteUri), ct);
        return await UploadRangesAsync(upload, content, offset: 0, resume, ct);
    }

    public async Task<string> HashFileAsync(string itemId, CancellationToken ct)
    {
        using var response = await OpenFileAsync(itemId, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        return Format.Hash(await SHA256.HashDataAsync(body, ct));
    }

    private async Task<TargetItem> UploadRangesAsync(Uri url, Stream content, long offset, UploadResume? resume, CancellationToken ct)
    {
        var buffer = new byte[ChunkSize];
        var total = content.Length;
        content.Position = offset;
        while (offset < total)
        {
            var count = (int)Math.Min(buffer.Length, total - offset);
            await content.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
            if (offset + count == total && resume is not null && resume.Session is not { CommitAttempted: true })
                await resume.SaveAsync(new UploadSessionState(url.AbsoluteUri, commitAttempted: true), ct);
            using var response = await SendAsync(() =>
            {
                var body = new ByteArrayContent(buffer, 0, count);
                body.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, total);
                return new HttpRequestMessage(HttpMethod.Put, url) { Content = body };
            }, retryable: true, ct);
            CheckSessionExists(response, resume is not null);
            if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            {
                if (offset + count != total)
                    throw new ToolException("An upload session reported completion before the last range.");
                return ReadTarget(await ReadObjectAsync(response, ct));
            }
            long serverOffset;
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                serverOffset = await ReadUploadOffsetAsync(url, total, resume is not null, ct);
            else
            {
                Require(response, "upload a target byte range", HttpStatusCode.Accepted);
                serverOffset = ParseUploadOffset(await ReadObjectAsync(response, ct), total);
            }
            if (serverOffset != offset + count)
                throw new ToolException("The upload session did not confirm the requested byte range. Resume the restore to recheck it.");
            offset = serverOffset;
        }
        throw new ToolException("The upload session did not confirm a committed file. Inspect the target before retrying.");
    }

    private Uri UploadLink(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) ? TransferLink(uri) :
        throw new ToolException("Graph did not provide a valid upload address.");

    private async Task<long> ReadUploadOffsetAsync(Uri url, long total, bool resumable, CancellationToken ct)
    {
        using var status = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), retryable: true, ct);
        CheckSessionExists(status, resumable);
        Require(status, "check the upload session status", HttpStatusCode.OK);
        return ParseUploadOffset(await ReadObjectAsync(status, ct), total);
    }

    private static void CheckSessionExists(HttpResponseMessage response, bool resumable)
    {
        if (resumable && response.StatusCode is (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            throw new UploadSessionExpiredException();
    }

    private static long ParseUploadOffset(JsonElement response, long total)
    {
        var ranges = ReadArray(response, "nextExpectedRanges");
        var error = "The upload session did not return a valid sequential byte range. Inspect the target before retrying.";
        if (ranges.GetArrayLength() != 1 || ranges[0].ValueKind != JsonValueKind.String ||
            ranges[0].GetString() is not { Length: > 1 } suffix)
            throw new ToolException(error);
        var separator = suffix.IndexOf('-');
        if (separator <= 0 ||
            !long.TryParse(suffix.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
            offset < 0 || offset >= total || offset % ChunkSize != 0 ||
            (separator != suffix.Length - 1 && (!long.TryParse(suffix.AsSpan(separator + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var last) || last != total - 1)))
            throw new ToolException(error);
        return offset;
    }

    private async Task<HttpResponseMessage> OpenFileAsync(string id, CancellationToken ct)
    {
        var response = await SendGraphAsync(HttpMethod.Get, Endpoint($"{drive}/items/{Segment(id)}/content"), ct);
        response = await FollowDownloadRedirectsAsync(response, range: null, ct);
        if (response.StatusCode == HttpStatusCode.OK)
            return response;
        using (response)
            throw new ToolException($"Graph could not return file bytes (HTTP {(int)response.StatusCode}).");
    }

    private async Task<HttpResponseMessage> OpenTransferAsync(Uri url, RangeHeaderValue range, CancellationToken ct)
    {
        var response = await SendTransferAsync(url, range, ct);
        return await FollowDownloadRedirectsAsync(response, range, ct);
    }

    private async Task<HttpResponseMessage> FollowDownloadRedirectsAsync(
        HttpResponseMessage response, RangeHeaderValue? range, CancellationToken ct)
    {
        for (var redirects = 0; (int)response.StatusCode is 301 or 302 or 303 or 307 or 308; redirects++)
        {
            Uri next;
            using (response)
            {
                if (response.Headers.Location is not { } location)
                    throw new ToolException($"Graph could not return file bytes (HTTP {(int)response.StatusCode}).");
                if (redirects == 4)
                    throw new ToolException("File download exceeded the allowed number of redirects.");
                next = TransferLink(location);
            }
            response = await SendTransferAsync(next, range, ct);
        }
        return response;
    }

    private Task<HttpResponseMessage> SendTransferAsync(Uri url, RangeHeaderValue? range, CancellationToken ct) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = range } }, retryable: true, ct);

    private async Task<JsonElement> GetObjectAsync(string path, string operation, CancellationToken ct)
    {
        using var response = await SendGraphAsync(HttpMethod.Get, Endpoint(path), ct);
        Require(response, operation, HttpStatusCode.OK);
        return await ReadObjectAsync(response, ct);
    }

    private async Task<HttpResponseMessage> SendGraphAsync(
        HttpMethod method, Uri url, CancellationToken ct, Func<HttpContent>? content = null, string? ifMatch = null, bool createOnly = false)
    {
        GraphLink(url.AbsoluteUri);
        EntityTagHeaderValue? targetTag = null;
        if (ifMatch is not null && (!EntityTagHeaderValue.TryParse(ifMatch, out targetTag) || targetTag == EntityTagHeaderValue.Any))
            throw new ToolException("Graph returned an invalid ETag for a conditional update.");
        var token = await credential.GetTokenAsync(new TokenRequestContext([$"{cloud.Graph.GetLeftPart(UriPartial.Authority)}/.default"]), ct);
        return await SendAsync(() =>
        {
            var request = new HttpRequestMessage(method, url) { Content = content?.Invoke() };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            if (targetTag is not null)
                request.Headers.IfMatch.Add(targetTag);
            if (createOnly)
                request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            return request;
        }, retryable: method == HttpMethod.Get, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> factory, bool retryable, CancellationToken ct)
    {
        const int maxRetries = 4;
        for (var attempt = 0; ; attempt++)
        {
            long remaining;
            while ((remaining = Volatile.Read(ref throttleUntil) - Environment.TickCount64) > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(remaining), ct);
            using var request = factory();
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException) when (retryable && attempt < maxRetries)
            {
                await Task.Delay(Backoff(attempt), ct);
                continue;
            }
            if (!retryable || attempt >= maxRetries || (int)response.StatusCode is not (429 or 502 or 503 or 504))
                return response;
            using (response)
            {
                var retry = response.Headers.RetryAfter;
                var hint = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                if (hint > TimeSpan.FromMinutes(5))
                    throw new ToolException($"Graph requested a long retry delay (HTTP {(int)response.StatusCode}). Retry the job later.");
                var wait = hint is { } delay && delay >= TimeSpan.Zero ? delay : Backoff(attempt);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    DelayOtherRequests(wait);
                else
                    await Task.Delay(wait, ct);
            }
        }
    }

    private void DelayOtherRequests(TimeSpan delay)
    {
        var until = Environment.TickCount64 + (long)Math.Ceiling(delay.TotalMilliseconds);
        var current = Volatile.Read(ref throttleUntil);
        while (until > current)
        {
            var observed = Interlocked.CompareExchange(ref throttleUntil, until, current);
            if (observed == current)
                return;
            current = observed;
        }
    }

    private static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(500 * (1 << attempt) + Random.Shared.Next(250));

    private Uri Endpoint(string path) => new(cloud.Graph, "v1.0/" + path);

    private Uri GraphLink(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var url) || !Cloud.IsSecure(url) ||
            url.IdnHost != cloud.Graph.IdnHost || !url.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal))
            throw new ToolException("Graph returned a link outside the configured Graph v1.0 endpoint.");
        return url;
    }

    private Uri TransferLink(Uri url)
    {
        if (!Cloud.IsSecure(url) || !cloud.TransferSuffixes.Any(suffix => url.IdnHost.EndsWith(suffix, StringComparison.Ordinal)))
            throw new ToolException("A transfer URL was outside the configured cloud's SharePoint file endpoints.");
        return url;
    }

    private static string Segment(string value) => Uri.EscapeDataString(value);

    private static void Require(HttpResponseMessage response, string operation, params HttpStatusCode[] expected)
    {
        if (!expected.Contains(response.StatusCode))
            throw new ToolException($"Could not {operation} (HTTP {(int)response.StatusCode}).");
    }

    private static async Task<JsonElement> ReadObjectAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new ToolException("Graph returned an unexpected response format.");
        return json.RootElement.Clone();
    }

    private static Entry ReadChange(JsonElement item, string id)
    {
        if (HasObject(item, "deleted"))
            return new Entry(id, ItemKind.Deleted);
        var kind = ReadKind(item);
        return new Entry(id, kind, Text(Property(item, "parentReference"), "id"), Text(item, "name"),
            kind == ItemKind.File ? Number(item, "size") : 0, Text(item, "eTag"), Text(item, "cTag"),
            Property(item, "lastModifiedDateTime") is { ValueKind: JsonValueKind.String } modified &&
            modified.TryGetDateTimeOffset(out var time) ? time : null);
    }

    private static TargetItem ReadTarget(JsonElement item)
    {
        var kind = ReadKind(item);
        return new TargetItem(RequiredId(item), kind, kind == ItemKind.File ? Number(item, "size") : 0, Text(item, "eTag"));
    }

    private static ItemKind ReadKind(JsonElement item) =>
        HasObject(item, "folder") ? ItemKind.Folder :
        HasObject(item, "file") ? ItemKind.File :
        throw new ToolException("Graph returned an item without a supported file or folder facet.");

    private static string RequiredId(JsonElement obj) =>
        Text(obj, "id") is { } id && Format.IsId(id) ? id : throw new ToolException("Graph returned an invalid item ID.");

    private static bool HasObject(JsonElement obj, string name) => Property(obj, name).ValueKind == JsonValueKind.Object;

    private static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static JsonElement ReadArray(JsonElement obj, string name) =>
        Property(obj, name) is { ValueKind: JsonValueKind.Array } array ? array : throw new ToolException("Graph response is missing an array.");

    private static string? Text(JsonElement obj, string name) =>
        Property(obj, name) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } text ? text : null;

    private static long Number(JsonElement obj, string name) =>
        Property(obj, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) && number >= 0
            ? number : throw new ToolException("Graph response is missing a non-negative file size.");
}
