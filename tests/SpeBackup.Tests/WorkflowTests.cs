using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SpeBackup;
using Xunit;

namespace SpeBackup.Tests;

public sealed class WorkflowTests
{
    [Fact]
    public async Task Incremental_replays_moves_and_deletions_without_copying_unchanged_bytes()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        source.Set("cursor-1", Folder("old", "root", "Old"), Folder("stay", "root", "Stay"),
            File("drop", "old", "Drop.txt", "a"), File("move", "old", "Move.txt", "a"), File("same", "stay", "Same.txt", "a"));
        var backup = new BackupEngine(archive, source, Buffer, TextWriter.Null);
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
        var backup = new BackupEngine(archive, source, Buffer, TextWriter.Null);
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
    public async Task An_uncommitted_manifest_is_not_selected_after_catalog_conflict()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        var backup = new BackupEngine(archive, source, Buffer, TextWriter.Null);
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
        await new BackupEngine(archive, source, Buffer, TextWriter.Null).RunAsync(false, false, false, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection("latest", null, null), default);
        var target = new FakeTarget();
        var targetDir = await target.CreateFolderAsync("target", "Demo", default);
        using (var original = new MemoryStream("original"u8.ToArray()))
            await target.WriteFileAsync(targetDir.Id, "Note.txt", null, original, default);
        var restore = new RestoreEngine(archive, target, Buffer, TextWriter.Null);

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
        Assert.Contains(target.Files, file => file.Key.Name.StartsWith("Note (restored ", StringComparison.Ordinal) && file.Value == "b");
        Assert.DoesNotContain(target.Files.Keys, key => key.Name == "Other.txt");
        Assert.Equal(2, storage.Keys(Area.State, "restore-audit/").Count());
    }

    [Fact]
    public async Task Restore_rejects_bad_bytes_before_writing_a_file()
    {
        var storage = new MemoryObjects();
        var archive = new Archive(storage, "scope");
        var source = new FakeSource();
        source.Set("cursor-1", File("file", "root", "Note", "a"));
        await new BackupEngine(archive, source, Buffer, TextWriter.Null).RunAsync(false, false, false, default);
        var snapshot = await archive.ReadSnapshotAsync(new Selection("latest", null, null), default);
        storage.Replace(Area.Archive, Assert.Single(storage.Keys(Area.Archive, "content/")), "x"u8.ToArray());
        var target = new FakeTarget();
        var restore = new RestoreEngine(archive, target, Buffer, TextWriter.Null);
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
        var backup = new BackupEngine(archive, source, Buffer, TextWriter.Null);
        var baseline = await backup.RunAsync(false, false, false, default);
        source.Set("cursor-2");
        var daily = await backup.RunAsync(false, true, false, default);
        storage.Remove(Area.Archive, storage.Keys(Area.Archive, "manifests/").Single(key => key.EndsWith($"{baseline.Id}.jsonl")));
        var recovered = await archive.ReadSnapshotAsync(new Selection(daily.Id, null, null), default);
        Assert.Equal(daily, recovered.Point);
        Assert.Equal(1, (await archive.VerifyAsync(recovered, default)).Files);
        Assert.Equal(1, source.Copies);
    }

    private static Entry Folder(string id, string parent, string name) =>
        new(id, ItemKind.Folder, parent, name);

    private static Entry File(string id, string parent, string name, string bytes) =>
        new(id, ItemKind.File, parent, name, bytes.Length, $"\"{id}-{bytes}\"", bytes);

    private static Stream Buffer() => new MemoryStream();

    private sealed class FakeSource : ISourceDrive
    {
        private Delta delta = new("root", "cursor", new Dictionary<string, Entry>());
        public string? LastCursor { get; private set; }
        public int Copies { get; private set; }
        public bool ExpireCursor { get; set; }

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
            Copies++;
            await destination.WriteAsync(Encoding.UTF8.GetBytes(item.CTag ?? throw new InvalidOperationException()), ct);
        }

        public Task<AccessAudit> ReadAccessAsync(CancellationToken ct) =>
            Task.FromResult(new AccessAudit(JsonSerializer.SerializeToElement(new { displayName = "Synthetic" }), []));
    }

    private sealed class FakeTarget : ITargetDrive
    {
        private readonly Dictionary<(string Parent, string Name), TargetItem> items = [];
        public Dictionary<(string Parent, string Name), string> Files { get; } = [];
        public int Writes { get; private set; }

        public Task<string> RootIdAsync(CancellationToken ct) => Task.FromResult("target");
        public Task<bool> IsVersioningEnabledAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<TargetItem?> FindAsync(string parentId, string name, CancellationToken ct) =>
            Task.FromResult(items.GetValueOrDefault((parentId, name)));

        public Task<TargetItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
        {
            var folder = new TargetItem(Format.NewId(), ItemKind.Folder, 0, "\"folder\"");
            items.Add((parentId, name), folder);
            return Task.FromResult(folder);
        }

        public async Task<TargetItem> WriteFileAsync(string parentId, string name, TargetItem? existing, Stream content, CancellationToken ct)
        {
            Writes++;
            using var reader = new StreamReader(content, leaveOpen: true);
            var file = new TargetItem(existing?.Id ?? Format.NewId(), ItemKind.File, content.Length, "\"file\"");
            items[(parentId, name)] = file;
            Files[(parentId, name)] = await reader.ReadToEndAsync(ct);
            return file;
        }

        public Task<string> HashFileAsync(string itemId, CancellationToken ct) =>
            Task.FromResult(Format.Hash(SHA256.HashData(Encoding.UTF8.GetBytes(Files[items.Single(item => item.Value.Id == itemId).Key]))));
    }

    private sealed class MemoryObjects : IObjectStore
    {
        private readonly Dictionary<(Area Area, string Key), (byte[] Bytes, string ETag)> items = [];
        public bool RejectNextHeadWrite { get; set; }

        public Task<BlobRead?> OpenAsync(Area area, string key, CancellationToken ct) =>
            Task.FromResult(items.TryGetValue((area, key), out var blob)
                ? new BlobRead(new MemoryStream(blob.Bytes), blob.ETag, blob.Bytes.Length) : null);

        public async Task<bool> PutAsync(Area area, string key, Stream body, string? ifMatch, CancellationToken ct)
        {
            if (area == Area.State && key.StartsWith("heads/", StringComparison.Ordinal) && RejectNextHeadWrite)
            {
                RejectNextHeadWrite = false;
                return false;
            }
            if (items.TryGetValue((area, key), out var current) ? current.ETag != ifMatch : ifMatch is not null)
                return false;
            using var copy = new MemoryStream();
            await body.CopyToAsync(copy, ct);
            Replace(area, key, copy.ToArray());
            return true;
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
        public void Remove(Area area, string key) => items.Remove((area, key));
        public void DropState() => items.Remove((Area.State, Assert.Single(Keys(Area.State, "heads/"))));
    }
}
