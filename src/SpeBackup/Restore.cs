using System.Text.Json.Serialization;

namespace SpeBackup;

internal enum ConflictMode { Skip, Rename, Overwrite, Version }

internal enum RestoreAction { KeepFolder, CreateFolder, CreateFile, SkipFile, RenameFile, ReplaceFile }

internal sealed record RestoreStep(
    string Path, string ParentPath, string Name, Entry? File, TargetItem? Current, RestoreAction Action);

internal sealed record RestoreSummary(
    string Checkpoint, bool Applied, string? RunId, int FoldersCreated, int FoldersReused,
    int FilesCreated, int FilesRenamed, int FilesReplaced, int FilesSkipped, int FilesVerified,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HistoricalVersionId = null);

internal sealed class RestoreEngine(
    Archive archive, ITargetDrive target, ScratchDisk? scratch, TextWriter diagnostics, TransferLimits? limits = null)
{
    private sealed record HistoricalCopy(Entry File, RestoreVersionBinding Binding);

    public Task<RestoreSummary> RunAsync(
        Snapshot snapshot, string targetContainer, string? path, string? into, ConflictMode mode, bool apply, CancellationToken ct,
        string? resumeId = null) =>
        RunCoreAsync(snapshot, targetContainer, path, into, mode, apply, resumeId, historical: null, ct);

    public async Task<RestoreSummary> RunVersionAsync(Snapshot snapshot, string targetContainer, string path, string into,
        string versionId, bool apply, CancellationToken ct, string? resumeId = null)
    {
        if (!FileVersion.IsVersionId(versionId) || Format.SplitPath(path).Length == 0 || Format.SplitPath(into).Length == 0)
            throw new ToolException("A historical restore requires a file path, a version ID and a destination prefix.");
        var (file, history) = await archive.ReadFileHistoryAsync(snapshot, path, ct);
        if (history.CurrentVersionId == versionId)
            throw new ToolException("Use restore for the checkpoint's current file version.");
        var version = Array.Find(history.PreviousVersions, item => item.Id == versionId)
            ?? throw new ToolException("The requested historical version is absent from the chosen checkpoint.");
        var reportHash = snapshot.Point.FileVersionsHash ?? throw new ToolException("The version report has no checksum.");
        var historical = new HistoricalCopy(file with { Size = version.Size, Sha256 = version.Sha256, ETag = null, CTag = null, Modified = null },
            new RestoreVersionBinding(versionId, reportHash));
        return await RunCoreAsync(snapshot, targetContainer, path, into, ConflictMode.Skip, apply, resumeId, historical, ct);
    }

    private async Task<RestoreSummary> RunCoreAsync(Snapshot snapshot, string targetContainer, string? path, string? into,
        ConflictMode mode, bool apply, string? resumeId, HistoricalCopy? historical, CancellationToken ct)
    {
        var rootId = await target.RootIdAsync(ct);
        if (!apply)
        {
            if (resumeId is not null)
                throw new ToolException("Resuming a restore requires --apply.");
            var preview = await PlanAsync(snapshot, rootId, path, into, mode, historical, ct);
            return Summarize(snapshot.Point.Id, preview, applied: false, runId: null, verified: 0, historical?.Binding.VersionId);
        }
        if (scratch is null)
            throw new ToolException("Applied restores require a protected scratch directory.");

        var runId = resumeId ?? Format.NewId();
        var request = new RestoreRequest(snapshot.Point.Id, snapshot.Point.ManifestHash, targetContainer, rootId, path, into, mode,
            historical?.Binding);
        var steps = resumeId is null ? await PlanAsync(snapshot, rootId, path, into, mode, historical, ct) : null;
        var resumed = steps is null;
        await using var job = new RestoreJournal(scratch, runId, resumed);
        if (steps is null)
        {
            steps = await job.ReadPlanAsync(request, ct);
            if (mode == ConflictMode.Version && steps.Any(step => step.Action == RestoreAction.ReplaceFile) &&
                !await target.IsVersioningEnabledAsync(ct))
                throw new ToolException("The target container no longer reports enabled versioning.");
        }
        else
        {
            await job.SavePlanAsync(request, steps, ct);
        }
        var transfers = limits ?? TransferLimits.Serial;
        var files = new List<(int Index, RestoreStep Step, Entry File)>();
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            if (step.Action is RestoreAction.CreateFile or RestoreAction.RenameFile or RestoreAction.ReplaceFile)
            {
                var file = step.File ?? throw new ToolException("Missing file in restore plan.");
                transfers.CheckFileSize(file.Size);
                files.Add((index, step, file));
            }
        }

        if (historical is not null && (files.Count != 1 || files[0].Step.Action != RestoreAction.CreateFile ||
            files[0].File != historical.File))
            throw new ToolException("The historical restore plan does not match the selected file and version.");

        // Historical runs are not completion audits for restoring current-file metadata.
        var auditId = historical is null ? runId : $"version-{runId}";
        var started = await archive.WriteRestoreAuditAsync($"{auditId}-started", new
            {
                targetContainer,
                startedAt = DateTimeOffset.UtcNow,
                mode,
                plan = Summarize(snapshot.Point.Id, steps, applied: false, runId: null, verified: 0, historical?.Binding.VersionId)
            }, ct);
        if (!started && !resumed)
            throw new ToolException("Could not start the restore audit; nothing was written to SPE.");
        await diagnostics.WriteLineAsync($"Restore run {runId} uses checkpoint {snapshot.Point.Id}. Resume interrupted writes with --apply --resume {runId}.");
        var folderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [""] = rootId };
        for (var index = 0; index < steps.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[index];
            if (step.Action is RestoreAction.KeepFolder or RestoreAction.CreateFolder)
                folderIds.Add(step.Path, await RestoreFolderAsync(job, index, step, folderIds[step.ParentPath], resumed, ct));
        }
        var verified = new (string Source, string Target)[files.Count];
        await transfers.RunAsync(Enumerable.Range(0, files.Count), index => files[index].File.Size, index => files[index].File.Sha256
                ?? throw new ToolException("Snapshot file has no checksum."),
            async (index, token) =>
            {
                var file = files[index];
                var targetId = await RestoreFileAsync(job, file.Index, file.Step, file.File,
                    folderIds[file.Step.ParentPath], scratch, token);
                verified[index] = (file.File.Id, targetId);
            }, ct);
        var summary = Summarize(snapshot.Point.Id, steps, applied: true, runId, verified.Length, historical?.Binding.VersionId);
        var completed = await archive.WriteRestoreAuditAsync($"{auditId}-completed", new
            {
                targetContainer,
                completedAt = DateTimeOffset.UtcNow,
                summary,
                verified = verified.Select(pair => new { sourceItemId = pair.Source, targetItemId = pair.Target })
            }, ct);
        if (!completed && !resumed)
            throw new ToolException("Files were restored, but the completion audit could not be written.");
        return summary;
    }

    private async Task<string> RestoreFolderAsync(
        RestoreJournal job, int index, RestoreStep step, string parentId, bool resumed, CancellationToken ct)
    {
        if (step.Action == RestoreAction.KeepFolder)
        {
            var id = step.Current?.Id ?? throw new ToolException("Missing target folder in restore plan.");
            if (resumed && (await target.FindAsync(parentId, step.Name, ct) is not { Kind: ItemKind.Folder } current || current.Id != id))
                throw new ToolException("A previously existing restore folder changed. Inspect the target before resuming.");
            return id;
        }

        var state = await job.ReadAsync(index, ct);
        TargetItem? folder = null;
        if (state is not null)
        {
            CheckProgressParent(state, parentId);
            folder = await target.FindAsync(parentId, step.Name, ct);
            if ((folder is not null && folder.Kind != ItemKind.Folder) ||
                (state.Written is { } known && folder?.Id != known.Id))
                throw new ToolException("A restore folder changed after an earlier attempt. Inspect the target before resuming.");
        }
        else
        {
            await job.SaveAsync(index, new RestoreProgress(parentId), ct);
        }
        folder ??= await target.CreateFolderAsync(parentId, step.Name, ct);
        if (folder.Kind != ItemKind.Folder)
            throw new ToolException("The restore did not create a folder.");
        await job.SaveAsync(index, new RestoreProgress(parentId, folder, Verified: true), ct);
        return folder.Id;
    }

    private async Task<string> RestoreFileAsync(
        RestoreJournal job, int index, RestoreStep step, Entry entry, string parentId, ScratchDisk disk, CancellationToken ct)
    {
        var original = step.Action == RestoreAction.ReplaceFile
            ? step.Current ?? throw new ToolException("Missing target file in conditional restore plan.")
            : null;
        var progress = await job.ReadAsync(index, ct);
        if (progress is not null)
        {
            CheckProgressParent(progress, parentId);
            if (await ReconcileFileAsync(step, entry, original, progress, ct) is { } recovered)
            {
                await job.SaveAsync(index, new RestoreProgress(parentId, recovered, Verified: true), ct);
                return recovered.Id;
            }
        }

        await using var download = await archive.DownloadVerifiedAsync(entry, disk, diagnostics, ct);
        var state = progress ?? new RestoreProgress(parentId);
        if (progress is null)
            await job.SaveAsync(index, state, ct);

        for (var attempt = 0; ; attempt++)
        {
            TargetItem written;
            try
            {
                written = await target.WriteFileAsync(parentId, step.Name, original, download.Content, ct,
                    new UploadResume(state.Upload, SaveSessionAsync));
            }
            catch (UploadSessionExpiredException)
            {
                var recovered = await ReconcileFileAsync(step, entry, original, state, ct);
                if (recovered is not null)
                {
                    await job.SaveAsync(index, new RestoreProgress(parentId, recovered, Verified: true), ct);
                    download.RemoveOnClose();
                    return recovered.Id;
                }
                if (attempt != 0 || state.Upload is not { CommitAttempted: false })
                    throw new ToolException("The upload session expired and a final write cannot be ruled out. Inspect the target before retrying.");
                state = state with { Upload = null };
                await job.SaveAsync(index, state, ct);
                download.Content.Position = 0;
                continue;
            }
            if (original is not null && written.Id != original.Id)
                throw new ToolException("The update returned an unexpected target file ID. Inspect the incomplete restore run.");
            await job.SaveAsync(index, new RestoreProgress(parentId, written), ct);
            await VerifyFileAsync(written, entry, ct);
            await job.SaveAsync(index, new RestoreProgress(parentId, written, Verified: true), ct);
            download.RemoveOnClose();
            return written.Id;
        }

        async Task SaveSessionAsync(UploadSessionState session, CancellationToken token)
        {
            state = state with { Upload = session };
            await job.SaveAsync(index, state, token);
        }
    }

    private async Task<TargetItem?> ReconcileFileAsync(
        RestoreStep step, Entry entry, TargetItem? original, RestoreProgress state, CancellationToken ct)
    {
        var found = await target.FindAsync(state.ParentId, step.Name, ct);
        var expectedId = state.Written?.Id ?? original?.Id;
        if (found is null && expectedId is null)
            return null;
        if (found is not { Kind: ItemKind.File } || (expectedId is not null && found.Id != expectedId))
            throw new ToolException("A restore target changed after an earlier attempt. Inspect it before resuming.");
        if (state.Written is null && original is not null && found.ETag == original.ETag)
            return null;

        if (state is not { Verified: true, Written.ETag: { } tag } || found.ETag != tag || found.Size != entry.Size)
            await VerifyFileAsync(found, entry, ct);
        return found;
    }

    private async Task VerifyFileAsync(TargetItem item, Entry entry, CancellationToken ct)
    {
        if (item.Kind != ItemKind.File || item.Size != entry.Size ||
            await target.HashFileAsync(item.Id, ct) != entry.Sha256)
            throw new ToolException("A restore target failed verification. Inspect the incomplete restore run before retrying.");
    }

    private static void CheckProgressParent(RestoreProgress state, string parentId)
    {
        if (state.ParentId != parentId || (state.Verified && state.Written is null))
            throw new ToolException("A restore target parent or journal record changed. Inspect the restore run before retrying.");
    }

    private async Task<List<RestoreStep>> PlanAsync(
        Snapshot snapshot, string rootId, string? path, string? into, ConflictMode mode, HistoricalCopy? historical, CancellationToken ct)
    {
        var tree = EntryTree.Build(snapshot.Point.RootId, snapshot.Entries);
        var prefix = Format.SplitPath(into);
        var selected = path is null ? null : EntryTree.FindPath(tree, path).Path;
        var folders = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [""] = rootId };
        var steps = new List<RestoreStep>();
        var parent = "";
        foreach (var part in prefix)
        {
            var next = Join(parent, part);
            await AddFolderAsync(next, parent, part);
            parent = next;
        }

        var versionCheck = false;
        var usedPaths = new HashSet<string>(tree.Select(item => Join(parent, item.Path).Normalize()), StringComparer.OrdinalIgnoreCase);
        foreach (var item in tree)
        {
            if (selected is not null && !IsUnder(item.Path, selected) && !IsUnder(selected, item.Path))
                continue;
            var destinationPath = Join(parent, item.Path);
            var destinationParent = Join(parent, item.ParentPath);
            var name = item.Entry.Name ?? throw new ToolException("Invalid restore entry name.");
            if (item.Entry.Kind == ItemKind.Folder)
            {
                await AddFolderAsync(destinationPath, destinationParent, name);
                continue;
            }

            var current = folders[destinationParent] is { } id ? await target.FindAsync(id, name, ct) : null;
            var action = RestoreAction.CreateFile;
            if (current is not null)
            {
                if (historical is not null)
                    throw new ToolException("The historical restore destination already exists. Choose a different --into; nothing was overwritten.");
                if (current.Kind != ItemKind.File)
                    throw new ToolException("A target folder is blocking a restored file path. Choose a different target path.");
                switch (mode)
                {
                    case ConflictMode.Skip:
                        action = RestoreAction.SkipFile;
                        break;
                    case ConflictMode.Rename:
                        var folderId = folders[destinationParent] ?? throw new ToolException("Missing target folder in restore plan.");
                        name = await FindUnusedNameAsync(folderId, destinationParent, name, usedPaths, ct);
                        action = RestoreAction.RenameFile;
                        break;
                    case ConflictMode.Version:
                    case ConflictMode.Overwrite:
                        if (string.IsNullOrWhiteSpace(current.ETag))
                            throw new ToolException("The target file has no ETag for a conditional update.");
                        versionCheck |= mode == ConflictMode.Version;
                        action = RestoreAction.ReplaceFile;
                        break;
                }
            }
            steps.Add(new RestoreStep(destinationPath, destinationParent, name, historical?.File ?? item.Entry, current, action));
        }
        if (versionCheck && !await target.IsVersioningEnabledAsync(ct))
            throw new ToolException("The target container did not report enabled versioning.");
        return steps;

        async Task AddFolderAsync(string folderPath, string parentPath, string name)
        {
            var found = folders[parentPath] is { } id ? await target.FindAsync(id, name, ct) : null;
            if (found is { Kind: not ItemKind.Folder })
                throw new ToolException("A target file is blocking a restored folder path. Choose a different target path.");
            folders.Add(folderPath, found?.Id);
            steps.Add(new RestoreStep(folderPath, parentPath, name, null, found,
                found is null ? RestoreAction.CreateFolder : RestoreAction.KeepFolder));
        }
    }

    private async Task<string> FindUnusedNameAsync(
        string parentId, string parentPath, string original, HashSet<string> usedPaths, CancellationToken ct)
    {
        var dot = original.LastIndexOf('.');
        var extension = dot > 0 && original.Length - dot <= 32 ? original[dot..] : "";
        var stem = original[..(original.Length - extension.Length)];
        for (var i = 0; i < 5; i++)
        {
            var suffix = $" (restored {Format.NewId()[..10]}){extension}";
            var keep = Math.Min(stem.Length, 255 - suffix.Length);
            if (char.IsHighSurrogate(stem[keep - 1]))
                keep--;
            var candidate = stem[..keep] + suffix;
            if (usedPaths.Add(Join(parentPath, candidate).Normalize()) &&
                await target.FindAsync(parentId, candidate, ct) is null)
                return candidate;
        }
        throw new ToolException("Could not allocate an unused name for a restored file.");
    }

    private static bool IsUnder(string path, string ancestor) =>
        EntryTree.EqualPath(path, ancestor) || path.Normalize().StartsWith($"{ancestor.Normalize()}/", StringComparison.OrdinalIgnoreCase);

    private static string Join(string parent, string name) =>
        parent.Length == 0 ? name : name.Length == 0 ? parent : $"{parent}/{name}";

    private static RestoreSummary Summarize(string checkpoint, List<RestoreStep> steps, bool applied, string? runId, int verified,
        string? historicalVersionId) =>
        new(checkpoint, applied, runId, steps.Count(s => s.Action == RestoreAction.CreateFolder),
            steps.Count(s => s.Action == RestoreAction.KeepFolder), steps.Count(s => s.Action == RestoreAction.CreateFile),
            steps.Count(s => s.Action == RestoreAction.RenameFile), steps.Count(s => s.Action == RestoreAction.ReplaceFile),
            steps.Count(s => s.Action == RestoreAction.SkipFile), verified, historicalVersionId);
}
