namespace SpeBackup;

internal enum RestoreAction { KeepFolder, CreateFolder, CreateFile, SkipFile, RenameFile, ReplaceFile }

internal sealed record RestoreStep(
    string Path, string ParentPath, string Name, Entry? File, TargetItem? Current, RestoreAction Action);

internal sealed record RestoreSummary(
    string Checkpoint, bool Applied, string? RunId, int FoldersCreated, int FoldersReused,
    int FilesCreated, int FilesRenamed, int FilesReplaced, int FilesSkipped, int FilesVerified);

internal sealed class RestoreEngine(Archive archive, ITargetDrive target, ScratchDisk? scratch, TextWriter diagnostics)
{
    public async Task<RestoreSummary> RunAsync(
        Snapshot snapshot, string targetContainer, string? path, string? into, ConflictMode mode, bool apply, CancellationToken ct)
    {
        var rootId = await target.RootIdAsync(ct);
        var steps = await PlanAsync(snapshot, rootId, path, into, mode, ct);
        var planned = Summarize(snapshot.Point.Id, steps, applied: false, runId: null, verified: 0);
        if (!apply)
            return planned;
        if (scratch is null)
            throw new ToolException("Applied restores require a protected scratch directory.");

        var runId = Format.NewId();
        if (!await archive.WriteRestoreAuditAsync($"{runId}-started", new
            {
                targetContainer,
                startedAt = DateTimeOffset.UtcNow,
                mode,
                plan = planned
            }, ct))
            throw new ToolException("Could not start the restore audit; nothing was written to SPE.");
        await diagnostics.WriteLineAsync($"Restore run {runId} started. An incomplete run may have written some items.");
        var folderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [""] = rootId };
        var verified = new List<(string Source, string Target)>();
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            var parentId = folderIds[step.ParentPath];
            switch (step.Action)
            {
                case RestoreAction.KeepFolder:
                    folderIds.Add(step.Path, step.Current?.Id ?? throw new ToolException("Missing target folder in restore plan."));
                    break;
                case RestoreAction.CreateFolder:
                    var folder = await target.CreateFolderAsync(parentId, step.Name, ct);
                    folderIds.Add(step.Path, folder.Id);
                    break;
                case RestoreAction.SkipFile:
                    break;
                case RestoreAction.CreateFile:
                case RestoreAction.RenameFile:
                case RestoreAction.ReplaceFile:
                    var entry = step.File ?? throw new ToolException("Missing file in restore plan.");
                    await using (var download = await archive.DownloadVerifiedAsync(entry, scratch, diagnostics, ct))
                    {
                        var current = step.Action == RestoreAction.ReplaceFile
                            ? step.Current ?? throw new ToolException("Missing target file in conditional restore plan.")
                            : null;
                        var written = await target.WriteFileAsync(parentId, step.Name, current, download.Content, ct);
                        if (written.Kind != ItemKind.File || written.Size != entry.Size ||
                            await target.HashFileAsync(written.Id, ct) != entry.Sha256)
                            throw new ToolException("A written target file failed verification. Inspect the incomplete restore run.");
                        verified.Add((entry.Id, written.Id));
                        download.RemoveOnClose();
                    }
                    break;
            }
        }
        var summary = Summarize(snapshot.Point.Id, steps, applied: true, runId, verified.Count);
        if (!await archive.WriteRestoreAuditAsync($"{runId}-completed", new
            {
                targetContainer,
                completedAt = DateTimeOffset.UtcNow,
                summary,
                verified = verified.Select(pair => new { sourceItemId = pair.Source, targetItemId = pair.Target })
            }, ct))
            throw new ToolException("Files were restored, but the completion audit could not be written.");
        return summary;
    }

    private async Task<List<RestoreStep>> PlanAsync(
        Snapshot snapshot, string rootId, string? path, string? into, ConflictMode mode, CancellationToken ct)
    {
        var tree = EntryTree.Build(snapshot.Point.RootId, snapshot.Entries);
        var prefix = Format.SplitPath(into);
        string? selected = null;
        if (path is not null)
        {
            selected = tree.Find(item => EqualPath(item.Path, path))?.Path
                ?? throw new ToolException("The requested file or folder is absent from the chosen checkpoint.");
        }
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
            steps.Add(new RestoreStep(destinationPath, destinationParent, name, item.Entry, current, action));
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

    private static bool EqualPath(string left, string right) =>
        string.Equals(left.Normalize(), right.Normalize(), StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string path, string ancestor) =>
        EqualPath(path, ancestor) || path.Normalize().StartsWith($"{ancestor.Normalize()}/", StringComparison.OrdinalIgnoreCase);

    private static string Join(string parent, string name) =>
        parent.Length == 0 ? name : name.Length == 0 ? parent : $"{parent}/{name}";

    private static RestoreSummary Summarize(string checkpoint, List<RestoreStep> steps, bool applied, string? runId, int verified) =>
        new(checkpoint, applied, runId, steps.Count(s => s.Action == RestoreAction.CreateFolder),
            steps.Count(s => s.Action == RestoreAction.KeepFolder), steps.Count(s => s.Action == RestoreAction.CreateFile),
            steps.Count(s => s.Action == RestoreAction.RenameFile), steps.Count(s => s.Action == RestoreAction.ReplaceFile),
            steps.Count(s => s.Action == RestoreAction.SkipFile), verified);
}
