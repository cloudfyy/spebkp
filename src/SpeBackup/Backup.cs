using System.Security.Cryptography;

namespace SpeBackup;

internal sealed class CursorExpiredException : Exception;

internal sealed class BackupEngine(Archive archive, ISourceDrive source, ScratchDisk scratch, TextWriter diagnostics)
{
    public async Task<Checkpoint> RunAsync(bool full, bool daily, bool captureAccess, CancellationToken ct)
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
        foreach (var item in delta.Entries.Values)
        {
            if (item.Kind != ItemKind.File || !after.ContainsKey(item.Id))
                continue;
            if (before.TryGetValue(item.Id, out var old) && item.CanReuse(old))
            {
                after[item.Id] = item with { Sha256 = old.Sha256 };
                continue;
            }
            await using var download = await scratch.DownloadAsync(
                item.Size, (destination, token) => source.CopyFileAsync(item, destination, token),
                token => source.OpenFileRangesAsync(item, token), diagnostics, ct);
            var file = download.Content;
            if (file.Length != item.Size)
                throw new ToolException("Source file length changed during backup. No checkpoint was published; retry the run.");
            var hash = Format.Hash(await SHA256.HashDataAsync(file, ct));
            file.Position = 0;
            await archive.StoreContentAsync(hash, file, ct);
            download.RemoveOnClose();
            after[item.Id] = item with { Sha256 = hash };
        }
        EntryTree.Build(delta.RootId, after);
        var materialized = previous is null || daily;
        var changes = materialized ? after.Values : Changes(before, after);
        var access = captureAccess ? await source.ReadAccessAsync(ct) : null;
        return await archive.CommitAsync(head, delta.RootId, delta.Cursor, capturedAt, materialized, after.Count, changes, access, ct);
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
