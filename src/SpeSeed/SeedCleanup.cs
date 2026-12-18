using System.Text.Json;
using SpeBackup;

namespace SpeSeed;

internal sealed record SeedCleanupFile(string Path, string ItemId, long Bytes, string Sha256);
internal sealed record SeedCleanupOutcome(string Path, FileRecycleStatus Status);

internal sealed record SeedCleanup(
    string TargetContainer, string RootFolder, SeedCleanupFile[] Files, string[] Unconfirmed)
{
    public static SeedCleanup Read(string manifestPath, string targetContainer, CancellationToken ct)
    {
        using var lines = File.ReadLines(manifestPath).GetEnumerator();
        ct.ThrowIfCancellationRequested();
        var lineNumber = 1;
        if (!lines.MoveNext() || Parse(lines.Current, lineNumber) is not
            { Phase: "plan", Schema: 1, RunId: { } runId, TargetContainer: { } container, RootFolder: { } rootFolder } ||
            !Format.IsCheckpoint(runId) || !Format.IsContainer(container) || rootFolder != $"spe-seed-{runId}")
            throw InvalidManifest(lineNumber);
        if (container != targetContainer)
            throw new ToolException("--target-container must match the test container in the cleanup manifest.");

        var pending = new Dictionary<string, (string ParentId, long Bytes, string Sha256)>(StringComparer.Ordinal);
        var confirmed = new Dictionary<string, SeedCleanupFile>(StringComparer.Ordinal);
        var itemIds = new HashSet<string>(StringComparer.Ordinal);
        var rootPrefix = rootFolder + "/";
        while (lines.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var record = Parse(lines.Current, ++lineNumber);
            if (record.Phase is "tagged" or "complete")
                continue;
            if (record is not { Phase: "intent" or "created", Kind: "folder" or "file" })
                throw InvalidManifest(lineNumber);
            if (record.Kind == "folder")
                continue;

            if (record is not { Path: { } path, ParentId: { } parentId, Bytes: long bytes } ||
                !path.StartsWith(rootPrefix, StringComparison.Ordinal) || !Format.IsId(parentId) ||
                bytes is < 1 or > SeedPlan.GiB)
                throw InvalidManifest(lineNumber);
            _ = Format.SplitPath(path);

            if (record.Phase == "intent")
            {
                if (record.Sha256 is not { } sha256 || !Format.IsHash(sha256) ||
                    confirmed.ContainsKey(path) || !pending.TryAdd(path, (parentId, bytes, sha256)))
                    throw InvalidManifest(lineNumber);
            }
            else if (record.ItemId is not { } itemId || !Format.IsId(itemId) || !itemIds.Add(itemId) ||
                !pending.Remove(path, out var intent) || intent.ParentId != parentId || intent.Bytes != bytes ||
                !confirmed.TryAdd(path, new SeedCleanupFile(path, itemId, bytes, intent.Sha256)))
            {
                throw InvalidManifest(lineNumber);
            }
        }

        return new SeedCleanup(container, rootFolder, [.. confirmed.Values], [.. pending.Keys]);
    }

    public async Task<SeedCleanupOutcome[]> ApplyAsync(GraphDrive drive, CancellationToken ct, TextWriter? diagnostics = null)
    {
        if (drive.ContainerId != TargetContainer)
            throw new ToolException("The selected drive does not match the test container in the cleanup manifest.");

        _ = await drive.RootIdAsync(ct);
        var outcomes = new SeedCleanupOutcome[Files.Length];
        var recycled = 0;
        for (var index = 0; index < Files.Length; index++)
        {
            var file = Files[index];
            diagnostics?.WriteLine($"Seed cleanup file {index + 1}/{Files.Length}: checking identity and content ({file.Bytes} expected bytes).");
            var status = await drive.RecycleMatchingFileAsync(file.Path, file.ItemId, file.Bytes, file.Sha256, ct);
            outcomes[index] = new SeedCleanupOutcome(file.Path, status);
            if (status == FileRecycleStatus.Recycled)
                recycled++;
            diagnostics?.WriteLine($"Seed cleanup files checked: {index + 1}/{Files.Length}; recycled: {recycled}; result: {status}.");
        }
        return outcomes;
    }

    private static ManifestRecord Parse(string line, int lineNumber)
    {
        try
        {
            return JsonSerializer.Deserialize<ManifestRecord>(line, Format.Json) ?? throw InvalidManifest(lineNumber);
        }
        catch (JsonException)
        {
            throw InvalidManifest(lineNumber);
        }
    }

    private static ToolException InvalidManifest(int lineNumber) =>
        new($"Invalid or inconsistent seed cleanup manifest at line {lineNumber}.");

    private sealed record ManifestRecord(
        string? Phase, int? Schema, string? RunId, string? TargetContainer, string? RootFolder,
        string? Kind, string? Path, string? ParentId, string? ItemId, long? Bytes, string? Sha256);
}
