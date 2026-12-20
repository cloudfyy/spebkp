using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;

namespace SpeBackup;

internal sealed class GraphDrive(HttpClient http, Cloud cloud, TokenCredential credential, string? container)
    : ISourceDrive, ITargetDrive, IItemMetadataTarget
{
    private const int ChunkSize = 32 * 320 * 1024;
    private const string ItemFields = "id,name,parentReference,folder,file,deleted,size,eTag,cTag,lastModifiedDateTime";
    private const string ContainersPath = "storage/fileStorage/containers";
    public string ContainerId => container ?? throw new ToolException("This operation requires an existing SPE container.");
    public event Action<long, long>? UploadRangeAcknowledged;
    public event Action<UploadSessionFailure>? UploadSessionFailed;
    public event Action<int, TimeSpan, HttpStatusCode?>? RetryScheduled;
    private string drive => $"drives/{Segment(ContainerId)}";
    private string storage => $"{ContainersPath}/{Segment(ContainerId)}";
    private readonly GraphRetryOptions retryOptions = GraphRetryOptions.Default;
    private long throttleUntil;
    private enum RetryPolicy { None, ThrottledOnly, Transient }

    public GraphDrive(HttpClient http, Cloud cloud, TokenCredential credential, string? container, GraphRetryOptions retryOptions)
        : this(http, cloud, credential, container)
    {
        retryOptions.Validate();
        this.retryOptions = retryOptions;
    }

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30)
    })
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    public async Task<(string Id, string Status)> CreateTargetAsync(string displayName, Guid typeId, CancellationToken ct)
    {
        using var response = await SendGraphAsync(HttpMethod.Post, Endpoint(ContainersPath), ct,
            () => JsonContent.Create(new { displayName, containerTypeId = typeId }), retryThrottled: false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var wait = RetryDelay(response) is { } delay
                ? $"Wait at least {Math.Ceiling(delay.TotalSeconds).ToString(CultureInfo.InvariantCulture)} seconds before retrying."
                : "Wait before retrying.";
            throw new ToolException($"Graph throttled target creation (HTTP 429). The request was not retried. {wait}");
        }
        if (response.StatusCode != HttpStatusCode.Created)
            throw new ToolException($"Could not confirm creation of the SPE recovery target (HTTP {(int)response.StatusCode}). Check the tenant for an existing result and verify the registered container type and Create permission before retrying.");
        var created = await ReadObjectAsync(response, ct);
        var id = Text(created, "id");
        var status = Text(created, "status");
        if (id is null || !Format.IsContainer(id) || status is not ("inactive" or "active") ||
            !Guid.TryParse(Text(created, "containerTypeId"), out var returnedType) || returnedType != typeId)
            throw new ToolException("Graph returned an unexpected recovery target result. Check the tenant before repeating creation.");
        return (id, status);
    }

    public async Task ActivateTargetAsync(string id, CancellationToken ct)
    {
        if (!Format.IsContainer(id))
            throw new ToolException("The recovery target ID is invalid.");
        using var response = await SendGraphAsync(HttpMethod.Post, Endpoint($"{ContainersPath}/{Segment(id)}/activate"), ct);
        if (response.StatusCode != HttpStatusCode.NoContent)
            throw new ToolException($"The SPE recovery target was created but activation failed (HTTP {(int)response.StatusCode}). Activate the reported container ID before restoring; do not repeat creation.");
    }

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

    public Task<RangeSource> OpenFileRangesAsync(Entry item, CancellationToken ct) =>
        OpenGraphRangesAsync($"spe/{cloud.Graph.IdnHost}/{container}/{item.Id}", SourceVersion(item), item.Size,
            (includeDownloadUrl, token) => ReadMatchingSourceAsync(item, includeDownloadUrl, token), ct);

    private async Task<RangeSource> OpenGraphRangesAsync(string key, string version, long size,
        Func<bool, CancellationToken, Task<JsonElement>> readMatching, CancellationToken ct)
    {
        var download = await ReadDownloadUrlAsync(ct);
        return new RangeSource(key, version, size, ReadAsync, async token => { await readMatching(false, token); });

        async Task<Uri> ReadDownloadUrlAsync(CancellationToken token)
        {
            var metadata = await readMatching(true, token);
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
            await RangeSource.ReadBodyAsync(body, response.Content.Headers.ContentRange, offset, buffer, size, token);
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

    public async Task<SourceFileVersions> ReadFileVersionsAsync(Entry item, CancellationToken ct)
    {
        SourceVersion(item);
        await ReadMatchingSourceAsync(item, includeDownloadUrl: false, ct);
        var values = await ReadCollectionAsync(VersionsPath(item.Id), "list the source file versions", ct);
        if (values.Count == 0)
            return new SourceFileVersions(null, []);

        var current = await ReadCurrentVersionAsync(item, ct);
        var versions = values.Select(ReadFileVersion).ToArray();
        if (versions[0].Id != current.Id || versions[0].Size != current.Size ||
            versions.Select(version => version.Id).Distinct(StringComparer.Ordinal).Count() != versions.Length)
            throw new ToolException("Could not align the Graph version list with the current source version. No checkpoint was published.");
        return new SourceFileVersions(current.Id, versions[1..]);
    }

    public async Task RecheckFileVersionsAsync(Entry item, string? currentVersionId, CancellationToken ct)
    {
        if (currentVersionId is not null && (await ReadCurrentVersionAsync(item, ct)).Id != currentVersionId)
            throw new ToolException("The current file version changed while capturing history. Retry without advancing the checkpoint.");
        await ReadMatchingSourceAsync(item, includeDownloadUrl: false, ct);
    }

    public async Task CopyFileVersionAsync(string itemId, FileVersion version, Stream destination, CancellationToken ct)
    {
        using (var response = await OpenContentAsync($"{VersionPath(itemId, version.Id)}/content", ct))
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            await RangeSource.CopyWholeBodyAsync(body, destination, version.Size, ct);
        }
        await ReadMatchingFileVersionAsync(itemId, version, ct);
    }

    public Task<RangeSource> OpenFileVersionRangesAsync(string itemId, FileVersion version, CancellationToken ct) =>
        OpenGraphRangesAsync($"spe-version/{cloud.Graph.IdnHost}/{ContainerId}/{itemId}/{version.Id}",
            $"{version.Id}/{version.ModifiedAt:O}", version.Size, (_, token) => ReadMatchingFileVersionAsync(itemId, version, token), ct);

    private string VersionsPath(string itemId) => $"{drive}/items/{Segment(itemId)}/versions";
    private string VersionPath(string itemId, string versionId) =>
        FileVersion.IsVersionId(versionId) ? $"{VersionsPath(itemId)}/{Segment(versionId)}" :
        throw new ToolException("Graph returned an invalid historical version ID.");

    private async Task<FileVersion> ReadCurrentVersionAsync(Entry item, CancellationToken ct)
    {
        var current = ReadFileVersion(await GetObjectAsync($"{VersionsPath(item.Id)}/current", "read the current file version", ct));
        if (current.Size != item.Size)
            throw new ToolException("The current file version no longer matches the checkpoint candidate.");
        return current;
    }

    private static FileVersion ReadFileVersion(JsonElement record)
    {
        if (Text(record, "id") is not { } id || !FileVersion.IsVersionId(id))
            throw new ToolException("Graph returned an invalid file version ID.");
        return new FileVersion(id, Number(record, "size"), MetadataTime(record, "lastModifiedDateTime"),
            MetadataIdentity(record, "lastModifiedBy"));
    }

    private async Task<JsonElement> ReadMatchingFileVersionAsync(string itemId, FileVersion version, CancellationToken ct)
    {
        var metadata = await GetObjectAsync(VersionPath(itemId, version.Id), "recheck the historical source version", ct);
        if (Text(metadata, "id") != version.Id || Number(metadata, "size") != version.Size ||
            MetadataTime(metadata, "lastModifiedDateTime") != version.ModifiedAt)
            throw new ToolException("A historical version changed during backup. No checkpoint was published.");
        return metadata;
    }

    public async Task<(AccessAudit? Access, ContainerProperties? Properties)> CaptureContainerAsync(
        bool captureAccess, bool captureProperties, CancellationToken ct)
    {
        var properties = await GetObjectAsync(storage, "read container properties", ct);
        var metadata = captureProperties ? await ReadContainerPropertiesAsync(properties, ct) : null;
        var audit = captureAccess ? new AccessAudit(properties, await ReadContainerPermissionsAsync(ct)) : null;
        return (audit, metadata);
    }

    public async Task<ContainerProperties> ReadContainerPropertiesAsync(CancellationToken ct) =>
        await ReadContainerPropertiesAsync(await GetObjectAsync(storage, "read container properties", ct), ct);

    public async Task PatchContainerPropertiesAsync(Dictionary<string, object> changes, CancellationToken ct)
    {
        using var response = await SendGraphAsync(HttpMethod.Patch, Endpoint(storage), ct, () => JsonContent.Create(changes));
        Require(response, "update container properties", HttpStatusCode.OK);
    }

    public async Task PatchCustomPropertiesAsync(Dictionary<string, ContainerCustomProperty> changes, CancellationToken ct)
    {
        var body = changes.ToDictionary(pair => pair.Key, pair => new { pair.Value.Value, pair.Value.IsSearchable });
        using var response = await SendGraphAsync(HttpMethod.Patch, Endpoint($"{storage}/customProperties"), ct,
            () => JsonContent.Create(body));
        Require(response, "update custom properties; earlier container updates may already have applied", HttpStatusCode.OK);
    }

    private async Task<ContainerProperties> ReadContainerPropertiesAsync(JsonElement properties, CancellationToken ct)
    {
        var id = RequiredId(properties);
        if (id != container || !Guid.TryParse(Text(properties, "containerTypeId"), out var typeId) || typeId == Guid.Empty ||
            Text(properties, "displayName") is not { } displayName || Text(properties, "status") is not { } status)
            throw new ToolException("Graph returned invalid or mismatched container properties.");
        var settings = Property(properties, "settings");
        var description = Property(properties, "description");
        if (description.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
            throw new ToolException("Graph returned an invalid container description.");

        var custom = await GetObjectAsync($"{storage}/customProperties", "read container custom properties", ct);
        var values = new Dictionary<string, ContainerCustomProperty>(StringComparer.Ordinal);
        foreach (var field in custom.EnumerateObject())
        {
            if (field.Name.StartsWith("@odata.", StringComparison.Ordinal) && field.Name != "@odata.nextLink")
                continue;
            var value = Property(field.Value, "value");
            if (field.Name.StartsWith('@') || value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
                !values.TryAdd(field.Name, new ContainerCustomProperty(text, CustomFlag(field.Value, "isSearchable"),
                    CustomFlag(field.Value, "isPatternToken"))))
                throw new ToolException("Graph did not return a complete, valid custom property dictionary.");
        }

        var result = new ContainerProperties(id, typeId, displayName,
            description.ValueKind == JsonValueKind.String ? description.GetString() : null, status,
            settings.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : settings, values);
        result.Validate();
        return result;
    }

    private static bool CustomFlag(JsonElement property, string name) => Property(property, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False or JsonValueKind.Undefined => false,
        _ => throw new ToolException("Graph returned an invalid custom property flag.")
    };

    public async Task<Dictionary<string, JsonElement>> ReadColumnDefinitionsAsync(CancellationToken ct)
    {
        var columns = await ReadCollectionAsync($"{storage}/columns", "read container columns", ct);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
        {
            if (Text(column, "name") is not { } name || !FileMetadataReport.IsColumnName(name) || !seen.Add(name))
                throw new ToolException("Graph returned an invalid or ambiguous column name.");
            result.Add(name, WithoutAnnotations(column));
        }
        return result;
    }

    public async Task CreateOptionalTextColumnAsync(string name, int maximumLength, CancellationToken ct)
    {
        using var response = await SendGraphAsync(HttpMethod.Post, Endpoint($"{storage}/columns"), ct, () => JsonContent.Create(new
        {
            name,
            hidden = false,
            required = false,
            text = new { allowMultipleLines = false, appendChangesToExistingText = false, maxLength = maximumLength }
        }));
        if (response.StatusCode != HttpStatusCode.Created)
            throw new ToolException($"Could not create test column '{name}' (HTTP {(int)response.StatusCode}). Earlier columns may have been created.");
        if (Text(await ReadObjectAsync(response, ct), "name") != name)
            throw new ToolException($"Graph returned an unexpected internal name for '{name}'. Inspect the test container before retrying.");
    }

    public async Task<FileMetadataReport> CaptureFileMetadataAsync(
        IReadOnlyCollection<Entry> files, int concurrency, CancellationToken ct)
    {
        var columns = await ReadColumnDefinitionsAsync(ct);
        var captured = new ConcurrentDictionary<string, FileMetadata>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
            async (entry, token) =>
            {
                var (item, state) = await ReadItemAndFieldsAsync(entry.Id, ItemKind.File, token);
                var unchanged = entry.CTag is not null ? Text(item, "cTag") == entry.CTag :
                    entry.ETag is not null && state.Item.ETag == entry.ETag;
                if (!unchanged || state.Item.Size != entry.Size)
                    throw new ToolException("A file changed before its metadata could be captured. Retry backup without advancing the checkpoint.");

                var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                var lookupIds = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var name in columns.Keys)
                {
                    if (state.Fields.TryGetProperty(name, out var value))
                        fields.Add(name, WithoutAnnotations(value));
                    var lookupKey = name + "LookupId";
                    if (!columns.ContainsKey(lookupKey) && state.Fields.TryGetProperty(lookupKey, out var lookup))
                        lookupIds.Add(name, WithoutAnnotations(lookup));
                }
                if (!captured.TryAdd(entry.Id, new FileMetadata(MetadataTime(item, "createdDateTime"),
                    MetadataTime(item, "lastModifiedDateTime"), MetadataIdentity(item, "createdBy"),
                    MetadataIdentity(item, "lastModifiedBy"), fields, lookupIds)))
                    throw new ToolException("File metadata capture returned a duplicate item.");
            });
        return new FileMetadataReport(ContainerId, columns, new Dictionary<string, FileMetadata>(captured, StringComparer.Ordinal));
    }

    public async Task<ItemFieldState> ReadItemFieldsAsync(string itemId, ItemKind kind, CancellationToken ct) =>
        (await ReadItemAndFieldsAsync(itemId, kind, ct)).State;

    public async Task PatchItemFieldsAsync(string itemId, string listItemETag, Dictionary<string, JsonElement> changes, CancellationToken ct)
    {
        using var response = await SendGraphAsync(HttpMethod.Patch, Endpoint($"{drive}/items/{Segment(itemId)}/listItem/fields"), ct,
            () => JsonContent.Create(changes), ifMatch: listItemETag);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            throw new ToolException("The target item changed before its metadata could be updated (HTTP 412). Earlier updates may have applied.");
        if (response.StatusCode != HttpStatusCode.OK)
            throw new ToolException($"Could not update item column values (HTTP {(int)response.StatusCode}). Earlier updates may have applied.");
    }

    private async Task<(JsonElement Item, ItemFieldState State)> ReadItemAndFieldsAsync(string id, ItemKind kind, CancellationToken ct)
    {
        var properties = await GetObjectAsync($"{drive}/items/{Segment(id)}?$expand=listItem($expand=fields)", "read item metadata", ct);
        var item = ReadTarget(properties);
        var listItem = Property(properties, "listItem");
        var fields = Property(listItem, "fields");
        if (item.Id != id || item.Kind != kind || HasObject(properties, "deleted") || fields.ValueKind != JsonValueKind.Object)
            throw new ToolException("Graph did not return the expected drive item and list item fields.");
        return (properties, new ItemFieldState(item, Text(listItem, "eTag") ?? Text(listItem, "@odata.etag"), fields));
    }

    private static DateTimeOffset? MetadataTime(JsonElement item, string name) => Property(item, name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.String } value when value.TryGetDateTimeOffset(out var time) => time,
        _ => throw new ToolException("Graph returned an invalid file metadata timestamp.")
    };

    private static JsonElement? MetadataIdentity(JsonElement item, string name) => Property(item, name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.Object } identity => WithoutAnnotations(identity),
        _ => throw new ToolException("Graph returned an invalid file metadata identity.")
    };

    private static JsonElement WithoutAnnotations(JsonElement value) =>
        value.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? JsonSerializer.SerializeToElement(ProjectValue(value)) : value;

    private static object ProjectValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Select(ProjectValue).ToArray();
        if (value.ValueKind != JsonValueKind.Object)
            return value;

        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!property.Name.Contains('@') && !properties.TryAdd(property.Name, ProjectValue(property.Value)))
                throw new ToolException("Graph returned ambiguous properties in file metadata.");
        return properties;
    }

    public Task<IReadOnlyList<JsonElement>> ReadContainerPermissionsAsync(CancellationToken ct) =>
        ReadCollectionAsync($"{storage}/permissions", "read container-scoped permissions", ct);

    public async Task<Guid> ReadAccessTargetTypeAsync(CancellationToken ct)
    {
        var resource = await GetObjectAsync($"{storage}?$select=id,containerTypeId,status", "verify the target container", ct);
        if (RequiredId(resource) != ContainerId || Text(resource, "status") != "active" ||
            !Guid.TryParseExact(Text(resource, "containerTypeId"), "D", out var type) || type == Guid.Empty)
            throw new ToolException("Grant recovery requires an existing active target of the backed-up container type.");
        return type;
    }

    public async Task<TargetUserState> ReadTargetUserStateAsync(Guid id, CancellationToken ct) =>
        (await ReadDirectoryUserAsync(id, includePrincipalName: false, ct)).State;

    public async Task<string> ReadActiveTargetPrincipalNameAsync(Guid id, CancellationToken ct)
    {
        var (state, user) = await ReadDirectoryUserAsync(id, includePrincipalName: true, ct);
        if (state != TargetUserState.ActiveMember)
            throw new ToolException($"An approved target identity is not an active Entra member ({state}).");
        if (Text(user, "userPrincipalName") is not { } principal || !principal.Contains('@') || principal.Any(char.IsWhiteSpace))
            throw new ToolException("Graph did not return a usable UPN for the approved target member.");
        return principal;
    }

    private async Task<(TargetUserState State, JsonElement User)> ReadDirectoryUserAsync(
        Guid id, bool includePrincipalName, CancellationToken ct)
    {
        if (id == Guid.Empty)
            throw new ToolException("A target directory lookup requires a nonempty Entra user ID.");
        var fields = includePrincipalName ? "id,accountEnabled,userType,userPrincipalName" : "id,accountEnabled,userType";
        try
        {
            using var response = await SendGraphAsync(HttpMethod.Get, Endpoint($"users/{id:D}?$select={fields}"), ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (TargetUserState.NotFound, default);
            Require(response, "verify a mapped target directory user", HttpStatusCode.OK);
            var user = await ReadObjectAsync(response, ct);
            var enabled = Property(user, "accountEnabled");
            if (!Guid.TryParseExact(Text(user, "id"), "D", out var returned) || returned != id ||
                enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || Text(user, "userType") is not { } userType)
                throw new ToolException("Graph did not return verifiable identity, account status and user type for the mapped target user.");
            var state = !enabled.GetBoolean() ? TargetUserState.Disabled : userType switch
            {
                "Member" => TargetUserState.ActiveMember,
                "Guest" => TargetUserState.Guest,
                _ => TargetUserState.UnsupportedUserType
            };
            return (state, user);
        }
        catch (AuthenticationFailedException)
        {
            throw new ToolException("Operator directory authentication failed. Check the Azure CLI sign-in for the selected cloud and target tenant.");
        }
    }

    public async Task AddContainerGrantAsync(Guid userId, string principal, ContainerRole role, CancellationToken ct)
    {
        if (userId == Guid.Empty || !ContainerPermission.IsRestorableRole(role))
            throw new ToolException("A container grant requires a validated user and an ordinary container role.");
        using var response = await SendGraphAsync(HttpMethod.Post, Endpoint($"{storage}/permissions"), ct,
            () => JsonContent.Create(new Dictionary<string, object>
            {
                ["roles"] = new[] { role.ToString().ToLowerInvariant() },
                ["grantedToV2"] = new { user = new { userPrincipalName = principal } },
                ["@microsoft.graph.conflictBehavior"] = "fail"
            }));
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new ToolException("Graph reported a target role conflict (HTTP 409). No existing role was replaced. Review the target before retrying.");
        Require(response, "add the approved container grant; review the target before retrying", HttpStatusCode.Created);
        var granted = ContainerPermission.Read(await ReadObjectAsync(response, ct));
        if (!granted.DirectUser || granted.UserId != userId || granted.Role != role)
            throw new ToolException("Graph did not confirm the expected user and role. Inspect the target grants before continuing.");
    }

    private async Task<IReadOnlyList<JsonElement>> ReadCollectionAsync(string path, string operation, CancellationToken ct)
    {
        var url = Endpoint(path);
        var seen = new HashSet<Uri>();
        var values = new List<JsonElement>();
        while (seen.Add(url))
        {
            using var response = await SendGraphAsync(HttpMethod.Get, url, ct);
            Require(response, operation, HttpStatusCode.OK);
            var page = await ReadObjectAsync(response, ct);
            values.AddRange(ReadArray(page, "value").EnumerateArray());
            if (Property(page, "@odata.nextLink").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return values;
            var link = Text(page, "@odata.nextLink")
                ?? throw new ToolException($"Graph returned an invalid page link while attempting to {operation}.");
            url = GraphLink(link);
        }
        throw new ToolException($"Graph returned a repeated page link while attempting to {operation}.");
    }

    public async Task<bool> IsVersioningEnabledAsync(CancellationToken ct)
    {
        var result = await GetObjectAsync(storage, "check target container versioning", ct);
        return Property(Property(result, "settings"), "isItemVersioningEnabled").ValueKind == JsonValueKind.True;
    }

    public Task<TargetItem?> FindAsync(string parentId, string name, CancellationToken ct) =>
        FindTargetAsync($"{drive}/items/{Segment(parentId)}:/{Segment(name)}", ct);

    private async Task<TargetItem?> FindTargetAsync(string itemPath, CancellationToken ct)
    {
        var url = Endpoint($"{itemPath}?$select=id,file,folder,size,eTag");
        using var response = await SendGraphAsync(HttpMethod.Get, url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        Require(response, "inspect a target path", HttpStatusCode.OK);
        return ReadTarget(await ReadObjectAsync(response, ct));
    }

    public async Task<FileRecycleStatus> RecycleMatchingFileAsync(
        string path, string itemId, long bytes, string sha256, CancellationToken ct)
    {
        var relativePath = string.Join("/", Format.SplitPath(path).Select(Segment));
        var item = await FindTargetAsync($"{drive}/root:/{relativePath}", ct);
        if (item is null)
            return FileRecycleStatus.NotFound;
        if (item.Kind != ItemKind.File || item.Id != itemId || item.Size != bytes ||
            !EntityTagHeaderValue.TryParse(item.ETag, out var etag) || etag == EntityTagHeaderValue.Any || etag.IsWeak ||
            await HashFileAsync(item.Id, ct) != sha256)
            return FileRecycleStatus.VerificationFailed;

        using var response = await SendGraphAsync(HttpMethod.Delete, Endpoint($"{drive}/items/{Segment(item.Id)}"),
            ct, ifMatch: etag.ToString());
        if (response.StatusCode == HttpStatusCode.NotFound)
            return FileRecycleStatus.NotFound;
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            return FileRecycleStatus.VerificationFailed;
        Require(response, "recycle the confirmed target file", HttpStatusCode.NoContent);
        return FileRecycleStatus.Recycled;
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
            var start = content.Position;
            using var response = await SendGraphAsync(HttpMethod.Put, Endpoint(path + suffix), ct,
                () => new ReplayableUploadContent(content, start) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } },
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
                item = new JsonObject
                {
                    // The upload-session parser expects the annotation before the item name.
                    ["@microsoft.graph.conflictBehavior"] = existing is null ? "fail" : "replace",
                    ["name"] = name
                }
            }), ifMatch: etag);
        if (created.StatusCode != HttpStatusCode.OK && UploadSessionFailed is { } report)
            report(await UploadSessionError.ReadAsync(created, content.Length, ct));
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
            }, RetryPolicy.Transient, ct);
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
            UploadRangeAcknowledged?.Invoke(offset, total);
        }
        throw new ToolException("The upload session did not confirm a committed file. Inspect the target before retrying.");
    }

    private Uri UploadLink(string? link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) ? TransferLink(uri) :
        throw new ToolException("Graph did not provide a valid upload address.");

    private async Task<long> ReadUploadOffsetAsync(Uri url, long total, bool resumable, CancellationToken ct)
    {
        using var status = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), RetryPolicy.Transient, ct);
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

    private Task<HttpResponseMessage> OpenFileAsync(string id, CancellationToken ct) =>
        OpenContentAsync($"{drive}/items/{Segment(id)}/content", ct);

    private async Task<HttpResponseMessage> OpenContentAsync(string path, CancellationToken ct)
    {
        var response = await SendGraphAsync(HttpMethod.Get, Endpoint(path), ct);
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
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = range } }, RetryPolicy.Transient, ct);

    private async Task<JsonElement> GetObjectAsync(string path, string operation, CancellationToken ct)
    {
        using var response = await SendGraphAsync(HttpMethod.Get, Endpoint(path), ct);
        Require(response, operation, HttpStatusCode.OK);
        return await ReadObjectAsync(response, ct);
    }

    private Task<HttpResponseMessage> SendGraphAsync(
        HttpMethod method, Uri url, CancellationToken ct, Func<HttpContent>? content = null, string? ifMatch = null,
        bool createOnly = false, bool retryThrottled = true)
    {
        GraphLink(url.AbsoluteUri);
        EntityTagHeaderValue? targetTag = null;
        if (ifMatch is not null && (!EntityTagHeaderValue.TryParse(ifMatch, out targetTag) || targetTag == EntityTagHeaderValue.Any))
            throw new ToolException("Graph returned an invalid ETag for a conditional update.");
        var context = new TokenRequestContext([$"{cloud.Graph.GetLeftPart(UriPartial.Authority)}/.default"]);
        var policy = method == HttpMethod.Get ? RetryPolicy.Transient :
            retryThrottled ? RetryPolicy.ThrottledOnly : RetryPolicy.None;
        return SendAsync(() =>
        {
            var request = new HttpRequestMessage(method, url) { Content = content?.Invoke() };
            if (targetTag is not null)
                request.Headers.IfMatch.Add(targetTag);
            if (createOnly)
                request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            return request;
        }, policy, ct, context);
    }

    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> factory, RetryPolicy policy, CancellationToken ct, TokenRequestContext? context = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            AccessToken? token;
            do
            {
                long remaining;
                while ((remaining = Volatile.Read(ref throttleUntil) - Environment.TickCount64) > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(remaining), ct);
                ct.ThrowIfCancellationRequested();
                token = context is { } graphContext ? await credential.GetTokenAsync(graphContext, ct) : null;
            } while (Volatile.Read(ref throttleUntil) > Environment.TickCount64);

            using var request = factory();
            if (token is { } graphToken)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", graphToken.Token);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException) when (policy == RetryPolicy.Transient && attempt < retryOptions.MaxRetries)
            {
                var delay = retryOptions.Backoff(attempt);
                RetryScheduled?.Invoke(attempt + 1, delay, null);
                await Task.Delay(delay, ct);
                continue;
            }
            var status = response.StatusCode;
            var throttled = status == HttpStatusCode.TooManyRequests;
            if (!throttled && (policy != RetryPolicy.Transient || attempt >= retryOptions.MaxRetries ||
                status is not (HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)))
                return response;

            var maxDelay = retryOptions.MaxDelay;
            var wait = RetryDelay(response) ?? retryOptions.Backoff(attempt);
            if (throttled)
            {
                DelayOtherRequests(wait > maxDelay ? maxDelay : wait);
                if (policy == RetryPolicy.None)
                    return response;
            }
            using (response)
            {
                if (wait > maxDelay)
                {
                    var limit = retryOptions.MaxDelaySeconds == 300 ? "five minutes" : $"the configured limit of {retryOptions.MaxDelaySeconds} s";
                    throw new ToolException($"Graph or SharePoint requested a retry delay longer than {limit} (HTTP {(int)status}). Retry the job later.");
                }
                if (attempt >= retryOptions.MaxRetries)
                    throw new ToolException("Graph or SharePoint is still throttling this operation (HTTP 429) after the retry limit. Wait before retrying the job.");
            }
            RetryScheduled?.Invoke(attempt + 1, wait, status);
            if (!throttled)
                await Task.Delay(wait, ct);
        }
    }

    private static TimeSpan? RetryDelay(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - (response.Headers.Date ?? DateTimeOffset.UtcNow);
        return delay is { } value && value >= TimeSpan.Zero ? value : null;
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

    // The scratch download owns the stream, not the individual HTTP attempts.
    private sealed class ReplayableUploadContent(Stream source, long start) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = source.Length - start;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            source.Position = start;
            return source.CopyToAsync(stream, cancellationToken);
        }
    }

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
