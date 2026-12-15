using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SpeBackup;
using Xunit;

namespace SpeBackup.Tests;

public sealed class WorkflowTests : IDisposable
{
    private readonly DirectoryInfo scratchDirectory = Directory.CreateTempSubdirectory("spe-workflow-");
    private ScratchDisk Disk => new(scratchDirectory.FullName);

    public void Dispose() => scratchDirectory.Delete(recursive: true);

    [Fact]
    public async Task Incremental_replays_moves_and_deletions_without_copying_unchanged_bytes()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        source.Set("cursor-1", Folder("old", "root", "Old"), Folder("stay", "root", "Stay"),
            File("drop", "old", "Drop.txt", "a"), File("move", "old", "Move.txt", "a"), File("same", "stay", "Same.txt", "a"));
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        var baseline = await backup.RunAsync(false, false, false, default);
        Assert.True(baseline.Full);
        Assert.Single(storage.Keys(Area.Archive, "content/"));

        source.Set("cursor-2", new Entry("old", ItemKind.Deleted), Folder("stay", "root", "Renamed"),
            File("move", "stay", "Move.txt", "a"), File("new", "stay", "New.txt", "b"));
        var change = await backup.RunAsync(false, false, false, default);
        var after = await archive.ReadSnapshotAsync(new Selection(change.Id, null, null), default);
        Assert.False(change.Full);
        Assert.Equal("cursor-1", source.LastCursor);
        Assert.Equal(4, source.Copies);
        Assert.Equal(new[] { "Renamed", "Renamed/Move.txt", "Renamed/New.txt", "Renamed/Same.txt" },
            EntryTree.Build(after.Point.RootId, after.Entries).Select(item => item.Path));
        Assert.Contains("drop", (await archive.ReadSnapshotAsync(new Selection(baseline.Id, null, null), default)).Entries.Keys);
        Assert.Equal(new VerifyResult(3, 2, 2, false), await archive.VerifyAsync(after, default));
    }

    [Fact]
    public async Task Expired_cursor_rebuilds_and_monthly_restore_does_not_depend_on_the_catalog()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        source.Set("cursor-1", File("initial", "root", "Initial.txt", "a"));
        await backup.RunAsync(false, false, false, default);
        source.ExpireCursor = true;
        source.Set("cursor-2", File("final", "root", "Final.txt", "b"));
        var rebuilt = await backup.RunAsync(false, false, true, default);
        Assert.True(rebuilt.Full);
        Assert.Null(source.LastCursor);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(rebuilt.Id, null, null), default);
        var monthly = await archive.SealAsync(snapshot, default);
        Assert.Equal(monthly, await archive.SealAsync(snapshot, default));
        storage.DropState();
        var recovered = await archive.ReadSnapshotAsync(new Selection(null, monthly.Point.CapturedAt.ToString("yyyy-MM"), null), default);
        Assert.Equal("final", Assert.Single(recovered.Entries).Key);
        Assert.True((await archive.VerifyAsync(recovered, default)).AccessReportVerified);
    }

    [Fact]
    public async Task Container_access_inspection_counts_sealed_records_without_disclosing_identities()
    {
        const string container = "b!source";
        var storage = new MemoryObjects();
        var archive = new Archive(storage, Format.ScopeKey(container));
        var user = new { user = new { id = Guid.NewGuid(), userPrincipalName = "member@example.invalid" } };
        var audit = new AccessAudit(JsonSerializer.SerializeToElement(new { id = container }),
        [
            Grant(["owner"], user),
            Grant(["principalOwner"], user),
            Grant(["manager"], new { group = new { id = Guid.NewGuid() } }),
            Grant(["writer"], new { siteUser = new { id = "13" } }),
            Grant(["reader"], user),
            Grant(["unknown"], null),
            Grant(["reader", "writer"], null)
        ]);
        var point = await archive.CommitAsync(null, "root", "cursor", DateTimeOffset.UtcNow, true, 0, [], audit, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        var monthly = await archive.SealAsync(snapshot, default);
        storage.DropState();
        var selection = new Selection(null, monthly.Point.CapturedAt.ToString("yyyy-MM"), null);

        var summary = await archive.InspectContainerAccessAsync(selection, default);
        Assert.Equal(new ContainerAccessSummary(monthly.Point.Id, 7, 1, 1, 1, 1, 1, 2, 3), summary);
        var json = JsonSerializer.Serialize(summary, Format.Json);
        Assert.DoesNotContain("member@example.invalid", json);
        Assert.DoesNotContain(user.user.id.ToString(), json);
        Assert.DoesNotContain(container, json);

        storage.Replace(Area.Archive, Assert.Single(storage.Keys(Area.Archive, "access/")), "{}"u8.ToArray());
        var corrupt = await Assert.ThrowsAsync<ToolException>(() => archive.InspectContainerAccessAsync(selection, default));
        Assert.Contains("SHA-256", corrupt.Message);

        static JsonElement Grant(string[] roles, object? identity) =>
            JsonSerializer.SerializeToElement(new { roles, grantedToV2 = identity });
    }

    [Theory]
    [InlineData(false, "no container access report")]
    [InlineData(true, "does not match the backup source")]
    public async Task Container_access_inspection_rejects_missing_or_wrong_source_reports(bool wrongSource, string reason)
    {
        var archive = new Archive(new MemoryObjects(), Format.ScopeKey("b!source"));
        var audit = wrongSource ? new AccessAudit(JsonSerializer.SerializeToElement(new { id = "b!other" }), []) : null;
        await archive.CommitAsync(null, "root", "cursor", DateTimeOffset.UtcNow, true, 0, [], audit, default);

        var error = await Assert.ThrowsAsync<ToolException>(() =>
            archive.InspectContainerAccessAsync(new Selection("latest", null, null), default));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public async Task Container_identity_map_is_strict_json_and_must_be_outside_git()
    {
        var map = new ContainerIdentityMap(Format.NewId(), "b!source", "b!target",
            [new ContainerUserMap(Guid.NewGuid(), Guid.NewGuid(), ContainerRole.Reader)], Guid.NewGuid());
        var path = Path.Combine(scratchDirectory.FullName, "access.local.json");
        await System.IO.File.WriteAllTextAsync(path, JsonSerializer.Serialize(map, Format.Json));
        var loaded = await ContainerIdentityMap.ReadAsync(path, default);
        Assert.Equal(map.Checkpoint, loaded.Checkpoint);
        Assert.Equal(map.TargetTenantId, loaded.TargetTenantId);
        Assert.Equal(Assert.Single(map.Users), Assert.Single(loaded.Users));

        await System.IO.File.WriteAllTextAsync(path, """{"checkpoint":"first","checkpoint":"not-disclosed"}""");
        var invalid = await Assert.ThrowsAsync<ToolException>(() => ContainerIdentityMap.ReadAsync(path, default));
        Assert.Contains("required JSON format", invalid.Message);
        Assert.DoesNotContain("not-disclosed", invalid.Message);

        scratchDirectory.CreateSubdirectory(".git");
        var protectedPath = await Assert.ThrowsAsync<ToolException>(() => ContainerIdentityMap.ReadAsync(path, default));
        Assert.Contains("outside Git worktrees", protectedPath.Message);
    }

    [Fact]
    public async Task Opt_in_container_properties_remain_verified_and_available_after_monthly_sealing()
    {
        const string container = "b!source";
        var storage = new MemoryObjects();
        var properties = new ContainerProperties(container, Guid.NewGuid(), "Demo", "Description", "active",
            JsonSerializer.SerializeToElement(new { isOcrEnabled = false }),
            new Dictionary<string, ContainerCustomProperty> { ["TeamCode"] = new("Blue") });
        var archive = new Archive(storage, Format.ScopeKey(container));
        var source = new FakeSource { ContainerMetadata = properties };
        source.Set("cursor", File("one", "root", "One", "a"));
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        var earlier = await backup.RunAsync(false, false, false, default);
        var unavailable = await Assert.ThrowsAsync<ToolException>(() =>
            archive.ReadContainerPropertiesAsync(new Selection(earlier.Id, null, null), default));
        Assert.Contains("no container properties", unavailable.Message);
        var point = await backup
            .RunAsync(false, false, false, default, captureContainerProperties: true);
        Assert.Null(point.AccessHash);
        var selection = new Selection(point.Id, null, null);
        var snapshot = await archive.ReadSnapshotAsync(selection, default);
        Assert.True((await archive.VerifyAsync(snapshot, default)).ContainerPropertiesVerified);
        var monthly = await archive.SealAsync(snapshot, default);
        storage.DropState();
        var month = new Selection(null, monthly.Point.CapturedAt.UtcDateTime.ToString("yyyy-MM"), null);
        var retained = await archive.ReadContainerPropertiesAsync(month, default);
        Assert.Equal(monthly.Point.Id, retained.Point.Id);
        Assert.Equal(properties.CustomProperties["TeamCode"], retained.Properties.CustomProperties["TeamCode"]);
        Assert.Equal("active", retained.Properties.Status);

        var key = Assert.Single(storage.Keys(Area.Archive, "container-properties/"));
        storage.Replace(Area.Archive, key, "{}"u8.ToArray());
        var error = await Assert.ThrowsAsync<ToolException>(() => archive.ReadContainerPropertiesAsync(month, default));
        Assert.Contains("SHA-256", error.Message);
    }

    [Fact]
    public async Task File_metadata_refreshes_unchanged_files_and_is_retained_in_the_sealed_checkpoint()
    {
        const string container = "b!source";
        var storage = new MemoryObjects();
        var archive = new Archive(storage, Format.ScopeKey(container));
        var columns = new Dictionary<string, JsonElement>
        {
            ["Title"] = JsonSerializer.SerializeToElement(new { name = "Title", text = new { maxLength = 255 } })
        };
        var title = "Before";
        var source = new FakeSource
        {
            FileMetadataCapture = files => new(container, columns, files.ToDictionary(file => file.Id, _ =>
                new FileMetadata(null, null, null, null, new() { ["Title"] = JsonSerializer.SerializeToElement(title) }, [])))
        };
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        source.Set("cursor-1", Folder("folder", "root", "Group"), File("live", "folder", "Live", "a"),
            File("drop", "folder", "Drop", "b"));
        await backup.RunAsync(false, false, false, default, captureFileMetadata: true);

        title = "After";
        source.Set("cursor-2", new Entry("drop", ItemKind.Deleted));
        var point = await backup.RunAsync(false, false, false, default, captureFileMetadata: true);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        Assert.False(point.Full);
        Assert.Equal(2, source.Copies);
        Assert.True((await archive.VerifyAsync(snapshot, default)).FileMetadataVerified);
        var report = await archive.ReadFileMetadataAsync(snapshot, default);
        Assert.Equal("live", Assert.Single(report.Files).Key);
        Assert.Equal("After", report.Files["live"].Fields["Title"].GetString());

        source.Set("cursor-3");
        var uncaptured = await backup.RunAsync(false, false, false, default);
        var latest = await archive.ReadSnapshotAsync(new Selection("latest", null, null), default);
        Assert.Equal(uncaptured.Id, latest.Point.Id);
        Assert.False((await archive.VerifyAsync(latest, default)).FileMetadataVerified);
        var missing = await Assert.ThrowsAsync<ToolException>(() => archive.ReadFileMetadataAsync(latest, default));
        Assert.Contains("no file metadata", missing.Message);
        var listing = JsonSerializer.SerializeToElement(await archive.ListAsync(default), Format.Json);
        Assert.True(listing.GetProperty("checkpoints")[1].GetProperty("hasFileMetadata").GetBoolean());
        Assert.False(listing.GetProperty("checkpoints")[2].GetProperty("hasFileMetadata").GetBoolean());

        var monthly = await archive.SealAsync(snapshot, default);
        storage.DropState();
        var recovered = await archive.ReadSnapshotAsync(new Selection(null, monthly.Point.CapturedAt.ToString("yyyy-MM"), null), default);
        var retained = await archive.ReadFileMetadataAsync(recovered, default);
        Assert.Equal("After", retained.Files["live"].Fields["Title"].GetString());

        var key = Assert.Single(storage.Keys(Area.Archive, "file-metadata/"), key => key.EndsWith($"/{point.Id}.json", StringComparison.Ordinal));
        storage.Replace(Area.Archive, key, "{}"u8.ToArray());
        var corrupt = await Assert.ThrowsAsync<ToolException>(() => archive.VerifyAsync(recovered, default));
        Assert.Contains("SHA-256", corrupt.Message);
    }

    [Fact]
    public async Task Incomplete_file_metadata_does_not_advance_the_committed_cursor()
    {
        const string container = "b!source";
        var archive = new Archive(new MemoryObjects(), Format.ScopeKey(container));
        var source = new FakeSource { FileMetadataCapture = _ => new(container, [], []) };
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        source.Set("previous", File("one", "root", "One", "a"));
        var point = await backup.RunAsync(false, false, false, default);

        source.Set("next");
        var error = await Assert.ThrowsAsync<ToolException>(() => backup.RunAsync(false, false, false, default, captureFileMetadata: true));
        Assert.Contains("does not match the checkpoint files", error.Message);
        var head = Assert.IsType<Head>(await archive.ReadHeadAsync(default));
        Assert.Equal("previous", head.Catalog.Cursor);
        Assert.Equal(point.Id, Assert.Single(head.Catalog.Points).Id);
    }

    [Fact]
    public async Task An_uncommitted_manifest_is_not_selected_after_catalog_conflict()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        source.Set("cursor-1", File("one", "root", "One", "a"));
        var original = await backup.RunAsync(false, false, false, default);
        storage.RejectNextHeadWrite = true;
        source.Set("cursor-2", File("two", "root", "Two", "b"));
        await Assert.ThrowsAsync<ToolException>(() => backup.RunAsync(false, true, false, default));
        var head = Assert.IsType<Head>(await archive.ReadHeadAsync(default));
        Assert.Equal(original, Assert.Single(head.Catalog.Points));
        Assert.Equal("cursor-1", head.Catalog.Cursor);
        Assert.Equal(2, storage.Keys(Area.Archive, "manifests/").Count());
    }

    [Fact]
    public async Task Preview_is_read_only_and_rename_restore_keeps_existing_data()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        source.Set("cursor-1", Folder("dir", "root", "Demo"), File("file", "dir", "Note.txt", "b"),
            File("other", "dir", "Other.txt", "a"));
        await new BackupEngine(archive, source, Disk, TextWriter.Null).RunAsync(false, false, false, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection("latest", null, null), default);
        var target = new FakeTarget();
        var targetDir = await target.CreateFolderAsync("target", "Demo", default);
        using (var original = new MemoryStream("original"u8.ToArray()))
            await target.WriteFileAsync(targetDir.Id, "Note.txt", null, original, default);
        var restore = new RestoreEngine(archive, target, Disk, TextWriter.Null);

        var preview = await restore.RunAsync(snapshot, "b!test", "Demo/Note.txt", null, ConflictMode.Skip, false, default);
        Assert.False(preview.Applied);
        Assert.Equal(1, preview.FilesSkipped);
        Assert.Equal(1, target.Writes);
        Assert.Empty(storage.Keys(Area.State, "restore-audit/"));

        var applied = await restore.RunAsync(snapshot, "b!test", "Demo/Note.txt", null, ConflictMode.Rename, true, default);
        Assert.True(applied.Applied);
        Assert.Equal(1, applied.FilesRenamed);
        Assert.Equal(1, applied.FilesVerified);
        Assert.Equal("original", target.Files[(targetDir.Id, "Note.txt")]);
        var renamed = Assert.Single(target.Files, file => file.Key.Name.StartsWith("Note (restored ", StringComparison.Ordinal));
        Assert.Equal("b", renamed.Value);
        Assert.DoesNotContain(target.Files.Keys, key => key.Name == "Other.txt");
        Assert.Equal(2, storage.Keys(Area.State, "restore-audit/").Count());

        var audit = await archive.ReadRestoreCompletionAsync(Assert.IsType<string>(applied.RunId), default);
        Assert.Equal(applied, audit.Summary);
        Assert.Equal("b!test", audit.TargetContainer);
        var mapping = Assert.Single(audit.Verified);
        Assert.Equal("file", mapping.SourceItemId);
        Assert.Equal((await target.FindAsync(renamed.Key.Parent, renamed.Key.Name, default))?.Id, mapping.TargetItemId);
    }

    [Fact]
    public async Task Restore_rejects_bad_bytes_before_writing_a_file()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        source.Set("cursor-1", File("file", "root", "Note", "a"));
        await new BackupEngine(archive, source, Disk, TextWriter.Null).RunAsync(false, false, false, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection("latest", null, null), default);
        storage.Replace(Area.Archive, Assert.Single(storage.Keys(Area.Archive, "content/")), "x"u8.ToArray());
        var target = new FakeTarget();
        var restore = new RestoreEngine(archive, target, Disk, TextWriter.Null);
        await Assert.ThrowsAsync<ToolException>(
            () => restore.RunAsync(snapshot, "b!test", null, null, ConflictMode.Skip, true, default));
        Assert.Equal(0, target.Writes);
        Assert.EndsWith("-started.json", Assert.Single(storage.Keys(Area.State, "restore-audit/")));
    }

    [Fact]
    public async Task Daily_manifest_is_self_contained_even_if_baseline_is_unavailable()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        source.Set("cursor-1", File("file", "root", "Note", "a"));
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        var baseline = await backup.RunAsync(false, false, false, default);
        source.Set("cursor-2");
        var daily = await backup.RunAsync(false, true, false, default);
        storage.Remove(Area.Archive, storage.Keys(Area.Archive, "manifests/").Single(key => key.EndsWith($"{baseline.Id}.jsonl")));
        var recovered = await archive.ReadSnapshotAsync(new Selection(daily.Id, null, null), default);
        Assert.Equal(daily, recovered.Point);
        Assert.Equal(1, (await archive.VerifyAsync(recovered, default)).Files);
        Assert.Equal(1, source.Copies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backup_resumes_a_range_only_when_the_source_version_still_matches(bool changed)
    {
        var bytes = LargeFile();
        var entry = new Entry("file", ItemKind.File, "root", "Demo", bytes.Length, "\"v1\"");
        var archive = new Archive(new MemoryObjects(), "scope");
        var source = new FakeSource { LargeBytes = bytes, InterruptAt = ScratchDisk.RangeSize };
        source.Set("cursor", entry);

        await Assert.ThrowsAsync<IOException>(() =>
            new BackupEngine(archive, source, Disk, TextWriter.Null).RunAsync(false, false, false, default));
        Assert.Equal(new long[] { 0, ScratchDisk.RangeSize }, source.Ranges);
        Assert.Null(await archive.ReadHeadAsync(default));
        var partial = Assert.Single(scratchDirectory.GetFiles("*.part", SearchOption.AllDirectories));
        await using (var uncommitted = partial.Open(FileMode.Append))
            await uncommitted.WriteAsync("uncommitted data"u8.ToArray());

        if (changed)
        {
            bytes[0] = (byte)'b';
            source.Set("cursor", entry with { ETag = "\"v2\"" });
        }
        source.InterruptAt = null;
        source.Ranges.Clear();
        var point = await new BackupEngine(archive, source, Disk, TextWriter.Null).RunAsync(false, false, false, default);
        Assert.Equal(changed ? [0L, ScratchDisk.RangeSize] : new long[] { ScratchDisk.RangeSize }, source.Ranges);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        Assert.Equal(Format.Hash(SHA256.HashData(bytes)), snapshot.Entries[entry.Id].Sha256);
        Assert.Empty(scratchDirectory.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Restore_only_uploads_verified_bytes_after_resuming_an_archive_range()
    {
        var bytes = LargeFile();
        var hash = Format.Hash(SHA256.HashData(bytes));
        var entry = new Entry("file", ItemKind.File, "root", "Demo", bytes.Length, Sha256: hash);
        var objects = new MemoryObjects { InterruptAt = ScratchDisk.RangeSize };
        var archive = new Archive(objects, "scope");
        using (var file = new MemoryStream(bytes))
            await archive.StoreContentAsync(hash, file, default);
        var point = await archive.CommitAsync(null, "root", "cursor", DateTimeOffset.UtcNow, true, 1, [entry], null, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        var target = new FakeTarget();

        await Assert.ThrowsAsync<IOException>(() => new RestoreEngine(archive, target, Disk, TextWriter.Null)
            .RunAsync(snapshot, "b!target", null, null, ConflictMode.Skip, true, default));
        Assert.Equal(0, target.Writes);
        Assert.Equal(new long[] { 0, ScratchDisk.RangeSize }, objects.Ranges);

        objects.InterruptAt = null;
        objects.Ranges.Clear();
        var result = await new RestoreEngine(archive, target, Disk, TextWriter.Null)
            .RunAsync(snapshot, "b!target", null, null, ConflictMode.Skip, true, default);
        Assert.Equal(ScratchDisk.RangeSize, Assert.Single(objects.Ranges));
        Assert.Equal(1, result.FilesVerified);
        Assert.Equal(hash, Format.Hash(SHA256.HashData(Encoding.UTF8.GetBytes(Assert.Single(target.Files).Value))));
        Assert.Empty(scratchDirectory.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Parallel_backup_respects_the_byte_budget_and_commits_after_all_files_finish()
    {
        var gate = new TransferGate();
        var source = new FakeSource { BeforeCopy = gate.WaitAsync };
        source.Set("cursor", File("one", "root", "One", "aa"), File("two", "root", "Two", "bb"), File("three", "root", "Three", "cc"));
        var archive = new Archive(new MemoryObjects(), "scope");
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null, new TransferLimits(3, 4));
        var pending = backup.RunAsync(false, false, false, default);
        try
        {
            await gate.WaitForTwoAsync();
            Assert.Equal(2, gate.Started);
            Assert.Null(await archive.ReadHeadAsync(default));
        }
        finally
        {
            gate.Release();
            await pending;
        }
        Assert.Equal(3, gate.Started);
        var point = await pending;
        Assert.Equal(3, point.Items);
        Assert.Equal(point.Id, (await archive.ReadSnapshotAsync(new Selection("latest", null, null), default)).Point.Id);
    }

    [Fact]
    public async Task Parallel_restore_waits_for_parent_folders_and_does_not_share_an_active_scratch_key()
    {
        var objects = new MemoryObjects();
        var archive = new Archive(objects, "scope");
        var source = new FakeSource();
        source.Set("cursor", Folder("folder", "root", "Folder"),
            File("one", "folder", "Alpha", "same"), File("two", "folder", "Beta", "different"), File("three", "folder", "Gamma", "same"));
        var point = await new BackupEngine(archive, source, Disk, TextWriter.Null).RunAsync(false, false, false, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        var gate = new TransferGate();
        var target = new FakeTarget { BeforeWrite = (_, _, ct) => gate.WaitAsync(ct) };
        var restore = new RestoreEngine(archive, target, Disk, TextWriter.Null, new TransferLimits(3, 128));
        var pending = restore.RunAsync(snapshot, "b!target", null, null, ConflictMode.Skip, true, default);
        try
        {
            await gate.WaitForTwoAsync();
            Assert.Equal(2, gate.Started);
            Assert.NotNull(await target.FindAsync("target", "Folder", default));
            Assert.DoesNotContain(objects.Keys(Area.State, "restore-audit/"), key => key.EndsWith("-completed.json", StringComparison.Ordinal));
        }
        finally
        {
            gate.Release();
            await pending;
        }
        Assert.Equal(3, (await pending).FilesVerified);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Restore_reconciles_a_lost_write_response_without_a_second_rename_or_version(bool rename, bool diverged)
    {
        var bytes = "replacement";
        var archive = new Archive(new MemoryObjects(), "scope");
        var source = new FakeSource();
        source.Set("cursor", Folder("folder", "root", "Folder"),
            File("one", "folder", "Alpha", "first"), File("two", "folder", "Beta", bytes));
        var point = await new BackupEngine(archive, source, Disk, TextWriter.Null).RunAsync(false, false, false, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        var target = new FakeTarget();
        var folder = await target.CreateFolderAsync("target", "Folder", default);
        using (var original = new MemoryStream("original"u8.ToArray()))
            await target.WriteFileAsync(folder.Id, "Beta", null, original, default);
        target.AfterWrite = name =>
        {
            if (name.StartsWith("Beta", StringComparison.Ordinal))
                throw new IOException("Synthetic lost upload response.");
        };
        var mode = rename ? ConflictMode.Rename : ConflictMode.Version;
        Task<RestoreSummary> Run(string? id = null, string? into = null) =>
            new RestoreEngine(archive, target, Disk, TextWriter.Null)
                .RunAsync(snapshot, "b!target", null, into, mode, true, default, id);

        await Assert.ThrowsAsync<IOException>(() => Run());
        var runId = RestoreRunId();
        target.AfterWrite = null;
        Assert.Equal(3, target.Writes);
        await Assert.ThrowsAsync<ToolException>(() => Run(runId, "different"));
        if (diverged)
        {
            var destination = Assert.Single(target.Files, file => file.Value == bytes).Key;
            var current = await target.FindAsync(destination.Parent, destination.Name, default);
            using (var modified = new MemoryStream("edited"u8.ToArray()))
                await target.WriteFileAsync(destination.Parent, destination.Name, current, modified, default);
            var failure = await Assert.ThrowsAsync<ToolException>(() => Run(runId));
            Assert.Contains("failed verification", failure.Message);
            Assert.Equal(4, target.Writes);
            Assert.Equal("edited", target.Files[destination]);
            return;
        }
        var summary = await Run(runId);
        Assert.Equal(runId, summary.RunId);
        Assert.Equal(2, summary.FilesVerified);
        Assert.Equal(3, target.Writes);
        Assert.Single(target.Files, file => file.Value == bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expired_upload_is_recreated_only_when_no_commit_was_attempted(bool commitAttempted)
    {
        var archive = new Archive(new MemoryObjects(), "scope");
        var source = new FakeSource();
        source.Set("cursor", File("file", "root", "Demo", "a"));
        var point = await new BackupEngine(archive, source, Disk, TextWriter.Null).RunAsync(false, false, false, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        var target = new FakeTarget();
        const string url = "https://transfer.example.invalid/session";
        var tries = 0;
        target.BeforeWrite = async (_, resume, ct) =>
        {
            switch (++tries)
            {
                case 1:
                    Assert.NotNull(resume);
                    await resume.SaveAsync(new UploadSessionState(url, commitAttempted), ct);
                    throw new IOException("Synthetic interruption.");
                case 2:
                    Assert.Equal(url, resume?.Session?.Url);
                    throw new UploadSessionExpiredException();
                default:
                    Assert.Null(resume?.Session);
                    break;
            }
        };
        Task<RestoreSummary> Run(string? id = null) => new RestoreEngine(archive, target, Disk, TextWriter.Null)
            .RunAsync(snapshot, "b!target", null, null, ConflictMode.Skip, true, default, id);

        await Assert.ThrowsAsync<IOException>(() => Run());
        var runId = RestoreRunId();
        if (commitAttempted)
        {
            var error = await Assert.ThrowsAsync<ToolException>(() => Run(runId));
            Assert.Contains("final write cannot be ruled out", error.Message);
            Assert.DoesNotContain(url, error.Message);
            Assert.Equal(2, tries);
            Assert.Equal(0, target.Writes);
        }
        else
        {
            Assert.Equal(1, (await Run(runId)).FilesVerified);
            Assert.Equal(3, tries);
            Assert.Equal(1, target.Writes);
        }
    }

    [Fact]
    public async Task File_version_capture_archives_unchanged_files_and_retains_history_in_a_seal()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, Format.ScopeKey("b!source"));
        var source = new FakeSource
        {
            FileVersions = entry => entry.Id == "one"
                ? new("3.0", [new("2.0", 1, null, null), new("1.0", 1, null, null)]) : new(null, []),
            VersionBytes = version => version.Id == "2.0" ? "b"u8.ToArray() : "a"u8.ToArray()
        };
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null);
        source.Set("first", File("one", "root", "One", "c"), File("two", "root", "Two", "a"));
        var baseline = await backup.RunAsync(false, false, false, default);
        Assert.Null(baseline.FileVersionsId);

        source.Set("next");
        var point = await backup.RunAsync(false, false, false, default, captureFileVersions: true);
        Assert.False(point.Full);
        Assert.Equal(2, source.Copies);
        var snapshot = await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default);
        var report = await archive.ReadFileVersionsAsync(snapshot, default);
        Assert.Equal("3.0", report.Files["one"].CurrentVersionId);
        Assert.Equal(snapshot.Entries["one"].Sha256, report.Files["one"].CurrentSha256);
        Assert.Equal(new[] { "2.0", "1.0" }, report.Files["one"].PreviousVersions.Select(version => version.Id));
        Assert.Empty(report.Files["two"].PreviousVersions);
        var verified = await archive.VerifyAsync(snapshot, default);
        Assert.Equal(new VerifyResult(2, 3, 3, false, FileVersionsVerified: true, HistoricalVersions: 2), verified);

        source.Set("last");
        var uncaptured = await backup.RunAsync(false, false, false, default);
        Assert.Null(uncaptured.FileVersionsId);
        var latest = await archive.ReadSnapshotAsync(new Selection("latest", null, null), default);
        await Assert.ThrowsAsync<ToolException>(() => archive.ReadFileVersionsAsync(latest, default));

        var monthly = await archive.SealAsync(snapshot, default);
        storage.DropState();
        var sealedPoint = await archive.ReadSnapshotAsync(new Selection(null, monthly.Point.CapturedAt.ToString("yyyy-MM"), null), default);
        Assert.Equal(verified, await archive.VerifyAsync(sealedPoint, default));
        var historicalHash = Format.Hash(SHA256.HashData("b"u8));
        storage.Replace(Area.Archive, $"content/{historicalHash[..2]}/{historicalHash}", "x"u8.ToArray());
        var error = await Assert.ThrowsAsync<ToolException>(() => archive.VerifyAsync(sealedPoint, default));
        Assert.Contains("SHA-256", error.Message);
    }

    [Theory]
    [InlineData(3, false, "active scratch budget")]
    [InlineData(2, false, "length changed")]
    [InlineData(1, true, "current version changed")]
    public async Task Version_capture_failure_does_not_advance_the_checkpoint(int versionSize, bool moved, string reason)
    {
        var archive = new Archive(new MemoryObjects(), Format.ScopeKey("b!source"));
        var source = new FakeSource
        {
            FileVersions = _ => new("2.0", [new("1.0", versionSize, null, null)]),
            VersionBytes = _ => "x"u8.ToArray(),
            VersionRecheck = () =>
            {
                if (moved)
                    throw new ToolException("The synthetic current version changed.");
            }
        };
        var backup = new BackupEngine(archive, source, Disk, TextWriter.Null, new TransferLimits(1, 2));
        source.Set("previous", File("one", "root", "One", "a"));
        var point = await backup.RunAsync(false, false, false, default);
        source.Set("next");
        var failure = await Assert.ThrowsAsync<ToolException>(() =>
            backup.RunAsync(false, false, false, default, captureFileVersions: true));
        Assert.Contains(reason, failure.Message);
        var head = Assert.IsType<Head>(await archive.ReadHeadAsync(default));
        Assert.Equal("previous", head.Catalog.Cursor);
        Assert.Equal(point.Id, Assert.Single(head.Catalog.Points).Id);
    }

    [Fact]
    public async Task Historical_restore_previews_and_creates_only_the_chosen_copy_from_a_monthly_seal()
    {
        var (archive, storage, snapshot) = await CreateHistoryBackupAsync();
        var monthly = await archive.SealAsync(snapshot, default);
        storage.DropState();
        var sealedPoint = await archive.ReadSnapshotAsync(new Selection(null, monthly.Point.CapturedAt.ToString("yyyy-MM"), null), default);
        var (file, history) = await archive.ReadFileHistoryAsync(sealedPoint, "docs/note.txt", default);
        Assert.Equal("note", file.Id);
        Assert.Equal("3.0", history.CurrentVersionId);
        Assert.Equal(new[] { "2.0", "1.0" }, history.PreviousVersions.Select(version => version.Id));

        var target = new FakeTarget();
        var originalFolder = await target.CreateFolderAsync("target", "Docs", default);
        using (var original = new MemoryStream("on target"u8.ToArray()))
            await target.WriteFileAsync(originalFolder.Id, "Note.txt", null, original, default);
        var restore = new RestoreEngine(archive, target, Disk, TextWriter.Null);
        Task<RestoreSummary> Run(bool apply, string version = "2.0") =>
            restore.RunVersionAsync(sealedPoint, "b!target", "docs/note.txt", "Historical", version, apply, default);

        var current = await Assert.ThrowsAsync<ToolException>(() => Run(true, "3.0"));
        Assert.Contains("Use restore", current.Message);
        var missing = await Assert.ThrowsAsync<ToolException>(() => Run(true, "4.0"));
        Assert.Contains("absent", missing.Message);
        var preview = await Run(false);
        Assert.False(preview.Applied);
        Assert.Equal("2.0", preview.HistoricalVersionId);
        Assert.Equal(1, preview.FilesCreated);
        Assert.Equal(1, target.Writes);
        Assert.Null(await target.FindAsync("target", "Historical", default));
        Assert.Empty(storage.Keys(Area.State, "restore-audit/"));

        var applied = await Run(true);
        Assert.Equal(1, applied.FilesVerified);
        Assert.Equal("2.0", applied.HistoricalVersionId);
        var prefix = Assert.IsType<TargetItem>(await target.FindAsync("target", "Historical", default));
        var parent = Assert.IsType<TargetItem>(await target.FindAsync(prefix.Id, "Docs", default));
        Assert.Equal("old", target.Files[(parent.Id, "Note.txt")]);
        Assert.Equal("on target", target.Files[(originalFolder.Id, "Note.txt")]);
        Assert.Equal(2, target.Writes);

        var existing = await Assert.ThrowsAsync<ToolException>(() => Run(true));
        Assert.Contains("Choose a different --into", existing.Message);
        Assert.Equal(2, target.Writes);
        var runId = Assert.IsType<string>(applied.RunId);
        Assert.Single(storage.Keys(Area.State, "restore-audit/"),
            key => key.EndsWith($"/version-{runId}-completed.json", StringComparison.Ordinal));
        await Assert.ThrowsAsync<ToolException>(() => archive.ReadRestoreCompletionAsync(runId, default));
    }

    [Fact]
    public async Task Historical_restore_rejects_corrupted_version_bytes_before_upload()
    {
        var (archive, storage, snapshot) = await CreateHistoryBackupAsync();
        var hash = Format.Hash(SHA256.HashData("old"u8));
        storage.Replace(Area.Archive, $"content/{hash[..2]}/{hash}", "bad"u8.ToArray());
        var target = new FakeTarget();
        var restore = new RestoreEngine(archive, target, Disk, TextWriter.Null);
        var error = await Assert.ThrowsAsync<ToolException>(() =>
            restore.RunVersionAsync(snapshot, "b!target", "Docs/Note.txt", "Historical", "2.0", true, default));
        Assert.Contains("SHA-256", error.Message);
        Assert.Equal(0, target.Writes);
        Assert.DoesNotContain(storage.Keys(Area.State, "restore-audit/"), key => key.EndsWith("-completed.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Historical_restore_resume_binds_the_version_and_reconciles_the_original_write()
    {
        var (archive, _, snapshot) = await CreateHistoryBackupAsync();
        var target = new FakeTarget { AfterWrite = _ => throw new IOException("Synthetic lost historical upload response.") };
        var restore = new RestoreEngine(archive, target, Disk, TextWriter.Null);
        Task<RestoreSummary> Run(string versionId, string? runId = null) =>
            restore.RunVersionAsync(snapshot, "b!target", "Docs/Note.txt", "Historical", versionId, true, default, runId);

        await Assert.ThrowsAsync<IOException>(() => Run("2.0"));
        var id = RestoreRunId();
        target.AfterWrite = null;
        var another = await Assert.ThrowsAsync<ToolException>(() => Run("1.0", id));
        Assert.Contains("journal does not match", another.Message);
        var ordinary = await Assert.ThrowsAsync<ToolException>(() =>
            restore.RunAsync(snapshot, "b!target", "Docs/Note.txt", "Historical", ConflictMode.Skip, true, default, id));
        Assert.Contains("journal does not match", ordinary.Message);
        Assert.Equal(1, target.Writes);

        var resumed = await Run("2.0", id);
        Assert.Equal(id, resumed.RunId);
        Assert.Equal(1, resumed.FilesVerified);
        Assert.Equal(1, target.Writes);
        Assert.Equal("old", Assert.Single(target.Files).Value);
    }

    private async Task<(Archive Archive, MemoryObjects Storage, Snapshot Snapshot)> CreateHistoryBackupAsync()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, Format.ScopeKey("b!source"));
        var source = new FakeSource
        {
            FileVersions = file => file.Id == "note"
                ? new("3.0", [new("2.0", 3, null, null), new("1.0", 1, null, null)]) : new(null, []),
            VersionBytes = version => version.Id == "2.0" ? "old"u8.ToArray() : "a"u8.ToArray()
        };
        source.Set("cursor", Folder("docs", "root", "Docs"), File("note", "docs", "Note.txt", "latest"),
            File("other", "docs", "Other.txt", "another file"));
        var point = await new BackupEngine(archive, source, Disk, TextWriter.Null)
            .RunAsync(false, false, false, default, captureFileVersions: true);
        return (archive, storage, await archive.ReadSnapshotAsync(new Selection(point.Id, null, null), default));
    }

    private string RestoreRunId() =>
        Assert.Single(scratchDirectory.GetDirectories("restore-jobs").SelectMany(directory => directory.GetDirectories())).Name;

    private sealed class TransferGate
    {
        private readonly TaskCompletionSource two = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int started;

        public int Started => Volatile.Read(ref started);
        public Task WaitForTwoAsync() => two.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public void Release() => release.TrySetResult();

        public Task WaitAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref started) == 2)
                two.TrySetResult();
            return release.Task.WaitAsync(ct);
        }
    }

    private static byte[] LargeFile()
    {
        var bytes = new byte[ScratchDisk.RangeSize + 7];
        Array.Fill(bytes, (byte)'a');
        bytes[^1] = (byte)'z';
        return bytes;
    }

    private static Entry Folder(string id, string parent, string name) =>
        new(id, ItemKind.Folder, parent, name);

    private static Entry File(string id, string parent, string name, string bytes) =>
        new(id, ItemKind.File, parent, name, bytes.Length, $"\"{id}-{bytes}\"", bytes);

    private sealed class FakeSource : ISourceDrive
    {
        private Delta delta = new("root", "cursor", new Dictionary<string, Entry>());
        public string? LastCursor { get; private set; }
        public string ContainerId => "b!source";
        private int copies;
        public int Copies => copies;
        public bool ExpireCursor { get; set; }
        public ContainerProperties? ContainerMetadata { get; init; }
        public Func<IReadOnlyCollection<Entry>, FileMetadataReport>? FileMetadataCapture { get; init; }
        public Func<Entry, SourceFileVersions>? FileVersions { get; init; }
        public Func<FileVersion, byte[]>? VersionBytes { get; init; }
        public Action? VersionRecheck { get; init; }
        public byte[]? LargeBytes { get; init; }
        public long? InterruptAt { get; set; }
        public List<long> Ranges { get; } = [];
        public Func<CancellationToken, Task>? BeforeCopy { get; init; }

        public void Set(string cursor, params Entry[] entries) => delta = new("root", cursor, entries.ToDictionary(item => item.Id));

        public Task<Delta> ReadDeltaAsync(string? cursor, CancellationToken ct)
        {
            LastCursor = cursor;
            if (ExpireCursor && cursor is not null)
                throw new CursorExpiredException();
            return Task.FromResult(delta);
        }

        public async Task CopyFileAsync(Entry item, Stream destination, CancellationToken ct)
        {
            Interlocked.Increment(ref copies);
            if (BeforeCopy is not null)
                await BeforeCopy(ct);
            await destination.WriteAsync(Encoding.UTF8.GetBytes(item.CTag ?? throw new InvalidOperationException()), ct);
        }

        public Task<RangeSource> OpenFileRangesAsync(Entry item, CancellationToken ct)
        {
            var bytes = LargeBytes ?? throw new InvalidOperationException("Unexpected ranged source download.");
            var version = item.ETag ?? throw new InvalidOperationException("The synthetic ranged file must have a version.");
            return Task.FromResult(new RangeSource(item.Id, version, bytes.Length, (offset, buffer, _) =>
            {
                Ranges.Add(offset);
                if (offset == InterruptAt)
                    throw new IOException("Synthetic transfer interruption.");
                bytes.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
                return Task.CompletedTask;
            }));
        }

        public Task<(AccessAudit? Access, ContainerProperties? Properties)> CaptureContainerAsync(
            bool captureAccess, bool captureProperties, CancellationToken ct) =>
            Task.FromResult<(AccessAudit?, ContainerProperties?)>((
                captureAccess ? new AccessAudit(JsonSerializer.SerializeToElement(new { displayName = "Synthetic" }), []) : null,
                captureProperties ? ContainerMetadata ?? throw new InvalidOperationException("No synthetic container properties.") : null));

        public Task<FileMetadataReport> CaptureFileMetadataAsync(IReadOnlyCollection<Entry> files, int concurrency, CancellationToken ct) =>
            Task.FromResult((FileMetadataCapture ?? throw new InvalidOperationException("Unexpected file metadata capture."))(files));

        public Task<SourceFileVersions> ReadFileVersionsAsync(Entry item, CancellationToken ct) =>
            Task.FromResult((FileVersions ?? throw new InvalidOperationException("Unexpected file version capture."))(item));

        public Task RecheckFileVersionsAsync(Entry item, string? currentVersionId, CancellationToken ct)
        {
            VersionRecheck?.Invoke();
            return Task.CompletedTask;
        }

        public Task CopyFileVersionAsync(string itemId, FileVersion version, Stream destination, CancellationToken ct) =>
            destination.WriteAsync((VersionBytes ?? throw new InvalidOperationException("Unexpected version download."))(version), ct).AsTask();

        public Task<RangeSource> OpenFileVersionRangesAsync(string itemId, FileVersion version, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected ranged version download.");
    }

    private sealed class FakeTarget : ITargetDrive
    {
        private readonly ConcurrentDictionary<(string Parent, string Name), TargetItem> items = [];
        private int writes;
        public ConcurrentDictionary<(string Parent, string Name), string> Files { get; } = [];
        public int Writes => writes;
        public Func<string, UploadResume?, CancellationToken, Task>? BeforeWrite { get; set; }
        public Action<string>? AfterWrite { get; set; }

        public Task<string> RootIdAsync(CancellationToken ct) => Task.FromResult("target");
        public Task<bool> IsVersioningEnabledAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<TargetItem?> FindAsync(string parentId, string name, CancellationToken ct) =>
            Task.FromResult(items.GetValueOrDefault((parentId, name)));

        public Task<TargetItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
        {
            var folder = new TargetItem(Format.NewId(), ItemKind.Folder, 0, "\"folder\"");
            if (!items.TryAdd((parentId, name), folder))
                throw new ToolException("The synthetic folder already exists.");
            return Task.FromResult(folder);
        }

        public async Task<TargetItem> WriteFileAsync(string parentId, string name, TargetItem? existing, Stream content, CancellationToken ct,
            UploadResume? resume = null)
        {
            if (parentId != "target" && !items.Values.Any(item => item.Id == parentId && item.Kind == ItemKind.Folder))
                throw new ToolException("The synthetic parent folder must exist before a file is written.");
            if (BeforeWrite is not null)
                await BeforeWrite(name, resume, ct);
            using var reader = new StreamReader(content, leaveOpen: true);
            var file = new TargetItem(existing?.Id ?? Format.NewId(), ItemKind.File, content.Length, $"\"{Format.NewId()}\"");
            items[(parentId, name)] = file;
            Files[(parentId, name)] = await reader.ReadToEndAsync(ct);
            Interlocked.Increment(ref writes);
            AfterWrite?.Invoke(name);
            return file;
        }

        public Task<string> HashFileAsync(string itemId, CancellationToken ct) =>
            Task.FromResult(Format.Hash(SHA256.HashData(Encoding.UTF8.GetBytes(Files[items.Single(item => item.Value.Id == itemId).Key]))));
    }

    internal sealed class MemoryObjects : IObjectStore
    {
        private readonly ConcurrentDictionary<(Area Area, string Key), (byte[] Bytes, string ETag)> items = [];
        public bool RejectNextHeadWrite { get; set; }
        public long? InterruptAt { get; set; }
        public List<long> Ranges { get; } = [];

        public Task<BlobRead?> OpenAsync(Area area, string key, CancellationToken ct) =>
            Task.FromResult(items.TryGetValue((area, key), out var blob)
                ? new BlobRead(new MemoryStream(blob.Bytes), blob.ETag, blob.Bytes.Length) : null);

        public Task<RangeSource> OpenRangesAsync(Area area, string key, CancellationToken ct)
        {
            var (bytes, etag) = items[(area, key)];
            return Task.FromResult(new RangeSource(key, etag, bytes.Length, (offset, buffer, _) =>
            {
                Ranges.Add(offset);
                if (offset == InterruptAt)
                    throw new IOException("Synthetic transfer interruption.");
                bytes.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
                return Task.CompletedTask;
            }));
        }

        public async Task<bool> PutAsync(Area area, string key, Stream body, string? ifMatch, CancellationToken ct)
        {
            if (area == Area.State && key.StartsWith("heads/", StringComparison.Ordinal) && RejectNextHeadWrite)
            {
                RejectNextHeadWrite = false;
                return false;
            }
            using var copy = new MemoryStream();
            await body.CopyToAsync(copy, ct);
            var next = (copy.ToArray(), Format.NewId());
            if (ifMatch is null)
                return items.TryAdd((area, key), next);
            return items.TryGetValue((area, key), out var current) && current.ETag == ifMatch &&
                items.TryUpdate((area, key), next, current);
        }

        public async IAsyncEnumerable<string> ListAsync(Area area, string prefix, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var key in Keys(area, prefix))
            {
                ct.ThrowIfCancellationRequested();
                yield return key;
            }
            await Task.CompletedTask;
        }

        public IEnumerable<string> Keys(Area area, string prefix) =>
            items.Keys.Where(item => item.Area == area && item.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(item => item.Key);
        public void Replace(Area area, string key, byte[] value) => items[(area, key)] = (value, Format.NewId());
        public void Remove(Area area, string key) => items.TryRemove((area, key), out _);
        public void DropState() => Remove(Area.State, Assert.Single(Keys(Area.State, "heads/")));
    }
}
