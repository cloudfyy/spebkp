using System.Security.Cryptography;

namespace SpeBackup;

internal sealed class CursorExpiredException : Exception;

internal sealed class BackupEngine(
    Archive archive, ISourceDrive source, ScratchDisk scratch, TextWriter diagnostics, TransferLimits? limits = null)
{
    public async Task<Checkpoint> RunAsync(
        bool full, bool daily, bool captureAccess, CancellationToken ct, bool captureContainerProperties = false,
        bool captureFileMetadata = false, bool captureFileVersions = false)
    {
        var head = await archive.ReadHeadAsync(ct);
        var previous = head is not null && !full ? await archive.ReadLatestAsync(head, ct) : null;
        Delta delta;
        try
        {
            delta = await source.ReadDeltaAsync(previous is null ? null : head?.Catalog.Cursor, ct);
        }
        catch (CursorExpiredException) when (previous is not null)
        {
            diagnostics.WriteLine("The Graph delta cursor expired; starting a new full baseline.");
            previous = null;
            delta = await source.ReadDeltaAsync(null, ct);
        }
        var capturedAt = DateTimeOffset.UtcNow;
        if (head is not null && capturedAt < head.Catalog.Points[^1].CapturedAt)
            throw new ToolException("The worker clock is behind the latest checkpoint. Correct it before running backup.");
        if (previous is not null && previous.Point.RootId != delta.RootId)
            throw new ToolException("The source drive root changed. Rerun backup with --full.");

        var before = previous?.Entries ?? new Dictionary<string, Entry>(StringComparer.Ordinal);
        var after = ApplyDelta(before, delta);
        EntryTree.Build(delta.RootId, after, requireHashes: false);
        var transfers = limits ?? TransferLimits.Serial;
        var files = new List<Entry>();
        foreach (var item in delta.Entries.Values)
        {
            if (item.Kind != ItemKind.File || !after.ContainsKey(item.Id))
                continue;
            if (before.TryGetValue(item.Id, out var old) && item.CanReuse(old))
            {
                after[item.Id] = item with { Sha256 = old.Sha256 };
                continue;
            }
            transfers.CheckFileSize(item.Size);
            files.Add(item);
        }
        var completed = new Entry[files.Count];
        await transfers.RunAsync(Enumerable.Range(0, files.Count), index => files[index].Size, scratchKey: null,
            async (index, token) =>
            {
                var item = files[index];
                var hash = await StoreFileAsync(
                    item.Size, (destination, cancellation) => source.CopyFileAsync(item, destination, cancellation),
                    cancellation => source.OpenFileRangesAsync(item, cancellation), token);
                completed[index] = item with { Sha256 = hash };
            }, ct);
        foreach (var item in completed)
            after[item.Id] = item;
        EntryTree.Build(delta.RootId, after);
        var materialized = previous is null || daily;
        var changes = materialized ? after.Values : Changes(before, after);
        (AccessAudit? access, ContainerProperties? properties) = captureAccess || captureContainerProperties
            ? await source.CaptureContainerAsync(captureAccess, captureContainerProperties, ct) : (null, null);
        var liveFiles = captureFileMetadata || captureFileVersions
            ? after.Values.Where(item => item.Kind == ItemKind.File).ToArray() : [];
        var metadata = captureFileMetadata ? await source.CaptureFileMetadataAsync(liveFiles, transfers.Concurrency, ct) : null;
        metadata?.ValidateCoverage(after);
        var history = captureFileVersions ? await CaptureFileVersionsAsync(liveFiles, transfers, ct) : null;
        history?.ValidateCoverage(after);
        return await archive.CommitAsync(head, delta.RootId, delta.Cursor, capturedAt, materialized, after.Count, changes, access, ct,
            properties, metadata, history);
    }

    private async Task<string> StoreFileAsync(long length, Func<Stream, CancellationToken, Task> copy,
        Func<CancellationToken, Task<RangeSource>> openRanges, CancellationToken ct)
    {
        await using var download = await scratch.DownloadAsync(length, copy, openRanges, diagnostics, ct);
        var file = download.Content;
        if (file.Length != length)
            throw new ToolException("Source file length changed during backup. No checkpoint was published; retry the run.");
        var hash = Format.Hash(await SHA256.HashDataAsync(file, ct));
        file.Position = 0;
        await archive.StoreContentAsync(hash, file, ct);
        download.RemoveOnClose();
        return hash;
    }

    private async Task<FileVersionReport> CaptureFileVersionsAsync(Entry[] files, TransferLimits transfers, CancellationToken ct)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = transfers.Concurrency, CancellationToken = ct };
        var indices = Enumerable.Range(0, files.Length);
        var histories = new SourceFileVersions[files.Length];
        await Parallel.ForEachAsync(indices, options, async (i, token) =>
        {
            histories[i] = await source.ReadFileVersionsAsync(files[i], token);
        });

        var work = indices.SelectMany(i => Enumerable.Range(0, histories[i].PreviousVersions.Length).Select(j => (File: i, Version: j)));
        await transfers.RunAsync(work, pair => histories[pair.File].PreviousVersions[pair.Version].Size, scratchKey: null,
            async (pair, token) =>
            {
                var item = files[pair.File];
                var version = histories[pair.File].PreviousVersions[pair.Version];
                var hash = await StoreFileAsync(version.Size,
                    (destination, cancellation) => source.CopyFileVersionAsync(item.Id, version, destination, cancellation),
                    cancellation => source.OpenFileVersionRangesAsync(item.Id, version, cancellation), token);
                histories[pair.File].PreviousVersions[pair.Version] = version with { Sha256 = hash };
            }, ct);

        await Parallel.ForEachAsync(indices, options, async (i, token) =>
        {
            await source.RecheckFileVersionsAsync(files[i], histories[i].CurrentVersionId, token);
        });
        var captured = indices.ToDictionary(i => files[i].Id, i => new ArchivedFileVersions(histories[i].CurrentVersionId,
            files[i].Sha256 ?? throw new ToolException("The file version history has no verified current content reference."),
            histories[i].PreviousVersions), StringComparer.Ordinal);
        return new FileVersionReport(source.ContainerId, captured);
    }

    private static Dictionary<string, Entry> ApplyDelta(Dictionary<string, Entry> before, Delta delta)
    {
        var result = new Dictionary<string, Entry>(before, StringComparer.Ordinal);
        var deleted = new Queue<string>();
        foreach (var item in delta.Entries.Values)
        {
            if (item.Id == delta.RootId)
                throw new ToolException("Graph sent a change for the drive root that could not be applied.");
            if (item.Kind == ItemKind.Deleted)
                deleted.Enqueue(item.Id);
            else
                result[item.Id] = item;
        }

        // Prune after all moves have been applied, so a child moved out of a deleted folder survives.
        var children = result.Values.ToLookup(item => item.ParentId, StringComparer.Ordinal);
        var pruned = new HashSet<string>(StringComparer.Ordinal);
        while (deleted.TryDequeue(out var id))
        {
            if (!pruned.Add(id))
                continue;
            result.Remove(id);
            foreach (var item in children[id])
                deleted.Enqueue(item.Id);
        }
        return result;
    }

    private static IEnumerable<Entry> Changes(Dictionary<string, Entry> before, Dictionary<string, Entry> after)
    {
        foreach (var item in after.Values)
            if (!before.TryGetValue(item.Id, out var old) || old != item)
                yield return item;
        foreach (var id in before.Keys)
            if (!after.ContainsKey(id))
                yield return new Entry(id, ItemKind.Deleted);
    }
}
