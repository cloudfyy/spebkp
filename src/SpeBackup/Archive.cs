using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace SpeBackup;

internal enum Area { State, Archive }

internal sealed record BlobRead(Stream Content, string ETag, long Length) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

internal interface IObjectStore
{
    Task<BlobRead?> OpenAsync(Area area, string key, CancellationToken ct);
    Task<RangeSource> OpenRangesAsync(Area area, string key, CancellationToken ct);
    Task<bool> PutAsync(Area area, string key, Stream body, string? ifMatch, CancellationToken ct);
    IAsyncEnumerable<string> ListAsync(Area area, string prefix, CancellationToken ct);
}

internal sealed record Checkpoint(
    string Id, DateTimeOffset CapturedAt, string RootId, bool Full, int Items, string ManifestHash,
    string? AccessHash = null, string? AccessId = null,
    string? ContainerPropertiesHash = null, string? ContainerPropertiesId = null,
    string? FileMetadataHash = null, string? FileMetadataId = null,
    string? FileVersionsHash = null, string? FileVersionsId = null);

internal sealed record Catalog(int Schema, string Cursor, Checkpoint[] Points);
internal sealed record Head(Catalog Catalog, string ETag);
internal sealed record Monthly(int Schema, Checkpoint Point, string SourceCheckpoint);
internal sealed record Selection(string? Checkpoint, string? Month, DateTimeOffset? At);
internal sealed record Snapshot(Checkpoint Point, Dictionary<string, Entry> Entries);
internal sealed record VerifyResult(
    int Files, int UniqueObjects, long UniqueBytes, bool AccessReportVerified,
    bool ContainerPropertiesVerified = false, bool FileMetadataVerified = false,
    bool FileVersionsVerified = false, int HistoricalVersions = 0);

internal sealed class Archive(IObjectStore blobs, string scope)
{
    private const int Schema = 1;
    private string HeadKey => $"heads/{scope}.json";
    private string MonthPrefix => $"monthly/{scope}/";
    private string ManifestKey(string id) => $"manifests/{scope}/{id}.jsonl";
    private string AccessKey(string id) => $"access/{scope}/{id}.json";
    private string ContainerPropertiesKey(string id) => $"container-properties/{scope}/{id}.json";
    private string FileMetadataKey(string id) => $"file-metadata/{scope}/{id}.json";
    private string FileVersionsKey(string id) => $"file-versions/{scope}/{id}.json";
    private string RestoreAuditKey(string id) => $"restore-audit/{scope}/{id}.json";
    private static string ContentKey(string hash) => $"content/{hash[..2]}/{hash}";

    public async Task<Head?> ReadHeadAsync(CancellationToken ct)
    {
        await using var blob = await blobs.OpenAsync(Area.State, HeadKey, ct);
        if (blob is null)
            return null;
        var catalog = await ReadJsonAsync<Catalog>(blob.Content, ct);
        if (catalog.Schema != Schema || string.IsNullOrWhiteSpace(catalog.Cursor) ||
            catalog.Points is not { Length: > 0 } || catalog.Points[0] is not { Full: true })
            throw new ToolException("The backup catalog is invalid or uses an unsupported schema.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var point in catalog.Points)
        {
            ValidatePoint(point);
            if (!ids.Add(point.Id))
                throw new ToolException("The catalog contains a duplicate checkpoint.");
        }
        return new Head(catalog, blob.ETag);
    }

    public async Task<Checkpoint> CommitAsync(
        Head? previous, string root, string cursor, DateTimeOffset capturedAt, bool full,
        int items, IEnumerable<Entry> changes, AccessAudit? access, CancellationToken ct, ContainerProperties? properties = null,
        FileMetadataReport? metadata = null, FileVersionReport? history = null)
    {
        if (properties is not null)
            ValidateContainerSource(properties);
        metadata?.Validate(scope);
        history?.ValidateSource(scope);
        var id = Format.NewId();
        var hash = await WriteManifestAsync(id, changes, ct);
        var accessHash = access is null ? null : await WriteReportAsync(AccessKey(id), access, ct);
        var propertiesHash = properties is null ? null : await WriteReportAsync(ContainerPropertiesKey(id), properties, ct);
        var metadataHash = metadata is null ? null : await WriteReportAsync(FileMetadataKey(id), metadata, ct);
        var versionsHash = history is null ? null : await WriteReportAsync(FileVersionsKey(id), history, ct);
        var point = new Checkpoint(id, capturedAt, root, full, items, hash, accessHash, access is null ? null : id,
            propertiesHash, properties is null ? null : id, metadataHash, metadata is null ? null : id,
            versionsHash, history is null ? null : id);
        Checkpoint[] points = previous is null ? [point] : [..previous.Catalog.Points, point];
        var catalog = new Catalog(Schema, cursor, points);
        if (!await PutJsonAsync(Area.State, HeadKey, catalog, previous?.ETag, ct))
            throw new ToolException("Another backup advanced the catalog. Retry from the latest committed checkpoint.");
        return point;
    }

    public async Task<Snapshot> ReadSnapshotAsync(Selection selection, CancellationToken ct)
    {
        var (points, index) = await ResolveCheckpointAsync(selection, ct);
        return await ReplayAsync(points, index, ct);
    }

    public async Task<ContainerAccessSummary> InspectContainerAccessAsync(Selection selection, CancellationToken ct) =>
        ContainerAccessSummary.FromAccess(await ReadContainerAccessAsync(selection, ct));

    public async Task<ArchivedContainerAccess> ReadContainerAccessAsync(Selection selection, CancellationToken ct)
    {
        var (points, index) = await ResolveCheckpointAsync(selection, ct);
        var point = points[index];
        if (point.AccessId is not { } id || point.AccessHash is not { } hash)
            throw new ToolException("The selected checkpoint has no container access report. Back up with --capture-access.");
        var audit = await ReadVerifiedReportAsync<AccessAudit>(AccessKey(id), hash, "container access report", ct);
        return ArchivedContainerAccess.FromAudit(point.Id, scope, audit);
    }

    public async Task<(Checkpoint Point, ContainerProperties Properties)> ReadContainerPropertiesAsync(Selection selection, CancellationToken ct)
    {
        var (points, index) = await ResolveCheckpointAsync(selection, ct);
        var point = points[index];
        return (point, await ReadContainerPropertiesAsync(point, ct));
    }

    private async Task<(Checkpoint[] Points, int Index)> ResolveCheckpointAsync(Selection selection, CancellationToken ct)
    {
        if (selection.Month is { } month)
        {
            var monthly = await ReadMonthAsync(month, ct);
            return ([monthly.Point], 0);
        }
        var head = await ReadHeadAsync(ct) ?? throw new ToolException("No committed checkpoints exist for this container.");
        var points = head.Catalog.Points;
        var index = selection.At is { } at
            ? Array.FindLastIndex(points, point => point.CapturedAt <= at)
            : selection.Checkpoint == "latest"
                ? points.Length - 1
                : Array.FindIndex(points, point => point.Id == selection.Checkpoint);
        if (index < 0)
            throw new ToolException("No committed checkpoint matches the requested point in time.");
        return (points, index);
    }

    public Task<Snapshot> ReadLatestAsync(Head head, CancellationToken ct) =>
        ReplayAsync(head.Catalog.Points, head.Catalog.Points.Length - 1, ct);

    public async Task<Monthly> SealAsync(Snapshot snapshot, CancellationToken ct)
    {
        var month = snapshot.Point.CapturedAt.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var key = $"{MonthPrefix}{month}.json";
        await using (var existing = await blobs.OpenAsync(Area.Archive, key, ct))
        {
            if (existing is not null)
                return await SameSealAsync(existing.Content, snapshot.Point.Id, ct);
        }
        await VerifyAsync(snapshot, ct);
        var id = Format.NewId();
        var hash = await WriteManifestAsync(id, snapshot.Entries.Values, ct);
        var monthly = new Monthly(Schema, snapshot.Point with { Id = id, Full = true, ManifestHash = hash }, snapshot.Point.Id);
        if (await PutJsonAsync(Area.Archive, key, monthly, ifMatch: null, ct))
            return monthly;
        await using var winner = await MustOpenAsync(Area.Archive, key, ct);
        return await SameSealAsync(winner.Content, snapshot.Point.Id, ct);
    }

    public async Task<object> ListAsync(CancellationToken ct)
    {
        var head = await ReadHeadAsync(ct);
        var months = new List<string>();
        await foreach (var key in blobs.ListAsync(Area.Archive, MonthPrefix, ct))
        {
            if (key.EndsWith(".json", StringComparison.Ordinal) && key.Length == MonthPrefix.Length + 12)
            {
                var month = key.Substring(MonthPrefix.Length, 7);
                if (Format.IsMonth(month))
                    months.Add(month);
            }
        }
        return new
        {
            checkpoints = (head?.Catalog.Points ?? []).Select(p => new
            {
                p.Id, p.CapturedAt, p.Full, p.Items,
                hasAccessReport = p.AccessHash is not null,
                hasContainerProperties = p.ContainerPropertiesHash is not null,
                hasFileMetadata = p.FileMetadataHash is not null,
                hasFileVersions = p.FileVersionsHash is not null
            }),
            months = months.Order(StringComparer.Ordinal)
        };
    }

    public async Task StoreContentAsync(string hash, Stream content, CancellationToken ct)
    {
        var key = ContentKey(hash);
        await using var existing = await blobs.OpenAsync(Area.Archive, key, ct);
        if (existing is not null)
        {
            await CheckContentAsync(existing, hash, content.Length, ct);
        }
        else if (!await blobs.PutAsync(Area.Archive, key, content, ifMatch: null, ct))
        {
            await using var winner = await MustOpenAsync(Area.Archive, key, ct);
            await CheckContentAsync(winner, hash, content.Length, ct);
        }
    }

    public async Task<LocalDownload> DownloadVerifiedAsync(Entry item, ScratchDisk scratch, TextWriter diagnostics, CancellationToken ct)
    {
        var hash = item.Sha256 ?? throw new ToolException("Snapshot file has no checksum.");
        var key = ContentKey(hash);
        var download = await scratch.DownloadAsync(item.Size, async (destination, token) =>
        {
            await using var blob = await MustOpenAsync(Area.Archive, key, token);
            if (blob.Length != item.Size)
                throw new ToolException("Backup content has the wrong length.");
            await RangeSource.CopyWholeBodyAsync(blob.Content, destination, item.Size, token);
        }, token => blobs.OpenRangesAsync(Area.Archive, key, token), diagnostics, ct);
        var ready = false;
        try
        {
            var content = download.Content;
            if (content.Length != item.Size || Format.Hash(await SHA256.HashDataAsync(content, ct)) != hash)
            {
                download.RemoveOnClose();
                throw new ToolException("Backup content failed SHA-256 verification; it was not uploaded.");
            }
            content.Position = 0;
            ready = true;
            return download;
        }
        finally
        {
            if (!ready)
                await download.DisposeAsync();
        }
    }

    public async Task<VerifyResult> VerifyAsync(Snapshot snapshot, CancellationToken ct)
    {
        var files = snapshot.Entries.Values.Where(item => item.Kind == ItemKind.File).ToArray();
        var objects = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in files)
            await VerifyContentAsync(item.Sha256, item.Size);
        var point = snapshot.Point;
        if (point.AccessHash is not null && point.AccessId is not null)
        {
            await using var access = await MustOpenAsync(Area.Archive, AccessKey(point.AccessId), ct);
            if (Format.Hash(await SHA256.HashDataAsync(access.Content, ct)) != point.AccessHash)
                throw new ToolException("The access report failed SHA-256 verification.");
        }
        if (point.ContainerPropertiesHash is not null)
            await ReadContainerPropertiesAsync(point, ct);
        if (point.FileMetadataHash is not null)
            await ReadFileMetadataAsync(snapshot, ct);
        var historicalVersions = 0;
        if (point.FileVersionsHash is not null)
        {
            var history = await ReadFileVersionsAsync(snapshot, ct);
            foreach (var version in history.Files.Values.SelectMany(file => file.PreviousVersions))
            {
                await VerifyContentAsync(version.Sha256, version.Size);
                historicalVersions++;
            }
        }
        return new VerifyResult(files.Length, objects.Count, objects.Values.Sum(), point.AccessHash is not null,
            point.ContainerPropertiesHash is not null, point.FileMetadataHash is not null,
            point.FileVersionsHash is not null, historicalVersions);

        async Task VerifyContentAsync(string? hash, long size)
        {
            if (hash is null)
                throw new ToolException("A backup file or version has no checksum.");
            if (objects.TryGetValue(hash, out var length))
            {
                if (length != size)
                    throw new ToolException("The same checksum has conflicting sizes in the backup records.");
                return;
            }
            await using var blob = await MustOpenAsync(Area.Archive, ContentKey(hash), ct);
            await CheckContentAsync(blob, hash, size, ct);
            objects.Add(hash, size);
        }
    }

    public async Task<FileVersionReport> ReadFileVersionsAsync(Snapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Point.FileVersionsId is not { } id || snapshot.Point.FileVersionsHash is not { } hash)
            throw new ToolException("The selected checkpoint has no file version report. Back up with --capture-file-versions.");
        var report = await ReadVerifiedReportAsync<FileVersionReport>(FileVersionsKey(id), hash, "file version report", ct);
        report.ValidateSource(scope);
        report.ValidateCoverage(snapshot.Entries);
        return report;
    }

    public async Task<(Entry File, ArchivedFileVersions History)> ReadFileHistoryAsync(Snapshot snapshot, string path, CancellationToken ct)
    {
        var item = EntryTree.FindPath(EntryTree.Build(snapshot.Point.RootId, snapshot.Entries), path);
        if (item.Entry.Kind != ItemKind.File)
            throw new ToolException("Historical version selection requires a file path, not a folder.");
        var report = await ReadFileVersionsAsync(snapshot, ct);
        return (item.Entry, report.Files[item.Entry.Id]);
    }

    public async Task<FileMetadataReport> ReadFileMetadataAsync(Snapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Point.FileMetadataId is not { } id || snapshot.Point.FileMetadataHash is not { } hash)
            throw new ToolException("The selected checkpoint has no file metadata. Back up with --capture-file-metadata.");
        var report = await ReadVerifiedReportAsync<FileMetadataReport>(FileMetadataKey(id), hash, "file metadata report", ct);
        report.Validate(scope);
        report.ValidateCoverage(snapshot.Entries);
        return report;
    }

    private async Task<ContainerProperties> ReadContainerPropertiesAsync(Checkpoint point, CancellationToken ct)
    {
        if (point.ContainerPropertiesId is not { } id || point.ContainerPropertiesHash is not { } expectedHash)
            throw new ToolException("The selected checkpoint has no container properties. Back up with --capture-container-properties.");
        var properties = await ReadVerifiedReportAsync<ContainerProperties>(ContainerPropertiesKey(id), expectedHash,
            "container property record", ct);
        ValidateContainerSource(properties);
        return properties;
    }

    private async Task<T> ReadVerifiedReportAsync<T>(string key, string expectedHash, string description, CancellationToken ct) where T : class
    {
        await using var blob = await MustOpenAsync(Area.Archive, key, ct);
        using var body = new MemoryStream();
        await blob.Content.CopyToAsync(body, ct);
        body.Position = 0;
        if (Format.Hash(await SHA256.HashDataAsync(body, ct)) != expectedHash)
            throw new ToolException($"The {description} failed SHA-256 verification.");
        body.Position = 0;
        return await ReadJsonAsync<T>(body, ct);
    }

    private void ValidateContainerSource(ContainerProperties properties)
    {
        properties.Validate();
        if (Format.ScopeKey(properties.Id) != scope)
            throw new ToolException("The container property record does not match the backup source.");
    }

    private async Task<string> WriteReportAsync<T>(string key, T report, CancellationToken ct)
    {
        using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(report, Format.Json));
        var hash = Format.Hash(SHA256.HashData(body));
        body.Position = 0;
        if (!await blobs.PutAsync(Area.Archive, key, body, ifMatch: null, ct))
            throw new ToolException("A backup report key already exists.");
        return hash;
    }

    public Task<bool> WriteRestoreAuditAsync(string id, object audit, CancellationToken ct) =>
        PutJsonAsync(Area.State, RestoreAuditKey(id), audit, ifMatch: null, ct);

    public async Task<RestoreCompletion> ReadRestoreCompletionAsync(string runId, CancellationToken ct)
    {
        if (!Format.IsCheckpoint(runId))
            throw new ToolException("Invalid restore run ID.");
        await using var blob = await blobs.OpenAsync(Area.State, RestoreAuditKey($"{runId}-completed"), ct)
            ?? throw new ToolException("No completed file restore audit was found for this run and source container.");
        return await ReadJsonAsync<RestoreCompletion>(blob.Content, ct);
    }

    private async Task<Snapshot> ReplayAsync(Checkpoint[] points, int index, CancellationToken ct)
    {
        var start = index;
        while (start > 0 && !points[start].Full)
            start--;
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        for (var i = start; i <= index; i++)
        {
            var point = points[i];
            if (point.RootId != points[start].RootId)
                throw new ToolException("A delta checkpoint does not match its baseline root.");
            await using var blob = await MustOpenAsync(Area.Archive, ManifestKey(point.Id), ct);
            using var body = new MemoryStream();
            await blob.Content.CopyToAsync(body, ct);
            body.Position = 0;
            if (Format.Hash(await SHA256.HashDataAsync(body, ct)) != point.ManifestHash)
                throw new ToolException("Backup manifest failed SHA-256 verification.");
            body.Position = 0;
            using var lines = new StreamReader(body);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (await lines.ReadLineAsync(ct) is { } line)
            {
                var item = JsonSerializer.Deserialize<Entry>(line, Format.Json);
                if (item is null || !Format.IsId(item.Id) || !seen.Add(item.Id))
                    throw new ToolException("Invalid or duplicate manifest entry.");
                if (item.Kind == ItemKind.Deleted)
                {
                    if (point.Full || !entries.Remove(item.Id))
                        throw new ToolException("Unexpected deletion in the manifest.");
                }
                else
                {
                    entries[item.Id] = item;
                }
            }
            if (entries.Count != point.Items)
                throw new ToolException("The number of entries does not match the checkpoint.");
        }
        EntryTree.Build(points[index].RootId, entries);
        return new Snapshot(points[index], entries);
    }

    private async Task<string> WriteManifestAsync(string id, IEnumerable<Entry> entries, CancellationToken ct)
    {
        using var body = new MemoryStream();
        foreach (var entry in entries.OrderBy(item => item.Id, StringComparer.Ordinal))
        {
            await JsonSerializer.SerializeAsync(body, entry, Format.Json, ct);
            body.WriteByte((byte)'\n');
        }
        body.Position = 0;
        var hash = Format.Hash(await SHA256.HashDataAsync(body, ct));
        body.Position = 0;
        if (!await blobs.PutAsync(Area.Archive, ManifestKey(id), body, ifMatch: null, ct))
            throw new ToolException("The manifest key already exists.");
        return hash;
    }

    private async Task<Monthly> ReadMonthAsync(string month, CancellationToken ct)
    {
        await using var blob = await MustOpenAsync(Area.Archive, $"{MonthPrefix}{month}.json", ct);
        return await ReadMonthlyRecordAsync(blob.Content, ct);
    }

    private static async Task<Monthly> SameSealAsync(Stream content, string checkpoint, CancellationToken ct)
    {
        var monthly = await ReadMonthlyRecordAsync(content, ct);
        if (monthly.SourceCheckpoint != checkpoint)
            throw new ToolException("This UTC month is already sealed from another checkpoint.");
        return monthly;
    }

    private static async Task<Monthly> ReadMonthlyRecordAsync(Stream content, CancellationToken ct)
    {
        var monthly = await ReadJsonAsync<Monthly>(content, ct);
        ValidatePoint(monthly.Point);
        if (monthly.Schema != Schema || !monthly.Point.Full || !Format.IsCheckpoint(monthly.SourceCheckpoint))
            throw new ToolException("Invalid monthly archive record.");
        return monthly;
    }

    private static void ValidatePoint(Checkpoint? point)
    {
        if (point is null || !Format.IsCheckpoint(point.Id) || !Format.IsId(point.RootId) ||
            point.CapturedAt == default || !Format.IsHash(point.ManifestHash) || point.Items < 0 ||
            !ValidReportReference(point.AccessHash, point.AccessId) ||
            !ValidReportReference(point.ContainerPropertiesHash, point.ContainerPropertiesId) ||
            !ValidReportReference(point.FileMetadataHash, point.FileMetadataId) ||
            !ValidReportReference(point.FileVersionsHash, point.FileVersionsId))
            throw new ToolException("Invalid checkpoint record.");
    }

    private static bool ValidReportReference(string? hash, string? id) =>
        hash is null && id is null || Format.IsHash(hash) && Format.IsCheckpoint(id);

    private async Task<bool> PutJsonAsync<T>(Area area, string key, T value, string? ifMatch, CancellationToken ct)
    {
        using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(value, Format.Json));
        return await blobs.PutAsync(area, key, body, ifMatch, ct);
    }

    private async Task<BlobRead> MustOpenAsync(Area area, string key, CancellationToken ct) =>
        await blobs.OpenAsync(area, key, ct) ?? throw new ToolException("A required backup object is missing or has expired.");

    private static async Task<T> ReadJsonAsync<T>(Stream stream, CancellationToken ct) where T : class =>
        await JsonSerializer.DeserializeAsync<T>(stream, Format.Json, ct) ?? throw new ToolException("Empty backup record.");

    private static async Task CheckContentAsync(BlobRead blob, string hash, long size, CancellationToken ct)
    {
        if (blob.Length != size || Format.Hash(await SHA256.HashDataAsync(blob.Content, ct)) != hash)
            throw new ToolException("Backup content failed length or SHA-256 verification.");
    }
}
