using System.Security.Cryptography;
using System.Text.Json;
using SpeBackup;
using SpeSeed;
using Xunit;

namespace SpeBackup.Tests;

public sealed class SeedDataTests : IDisposable
{
    private readonly DirectoryInfo work = Directory.CreateTempSubdirectory("spe-seed-test-");

    public void Dispose() => work.Delete(recursive: true);

    [Fact]
    public void Tiered_plan_covers_200_unique_paths_and_a_1_GiB_file_without_exceeding_2_GiB()
    {
        var plan = SeedPlan.Create(new Random(25));
        var mib = 1024L * 1024;
        var sizes = plan.Files.Select(file => file.Bytes).ToArray();

        Assert.Equal(200, sizes.Length);
        Assert.Equal(180, sizes.Count(bytes => bytes is >= 32 * 1024 and <= 256 * 1024));
        Assert.Equal(15, sizes.Count(bytes => bytes >= mib && bytes <= 8 * mib));
        Assert.Equal(4, sizes.Count(bytes => bytes >= 32 * mib && bytes <= 128 * mib));
        Assert.Single(sizes, bytes => bytes == 1024 * mib);
        Assert.Equal(32 * 1024, sizes.Min());
        Assert.Equal(1024 * mib, sizes.Max());
        Assert.True(plan.TotalBytes <= SeedPlan.MaximumTotalBytes && SeedPlan.MaximumTotalBytes < 2048 * mib);
        Assert.Equal(200, plan.Files.Select(file => file.Path).Distinct().Count());
        Assert.Contains(plan.Folders, folder => folder.Path.Count(c => c == '/') == 2);
        Assert.All(plan.Folders.Skip(1), folder => Assert.Contains(plan.Files, file => file.ParentPath == folder.Path));
    }

    [Fact]
    public async Task Apply_tags_folders_and_files_and_records_confirmed_ids_and_hashes()
    {
        var service = new TestTarget();
        var plan = SmallPlan();
        var manifest = Path.Combine(work.FullName, "cleanup.jsonl");
        var result = await new SeedRun(service, service, new ScratchDisk(work.FullName))
            .ApplyAsync(plan, "b!fixture", ["FixtureTag", "FixtureLabel"], manifest, default);
        var entries = ReadManifest(manifest);

        Assert.Equal(1, result.Files);
        Assert.Equal(2, result.Folders);
        var created = entries.Where(entry => Text(entry, "phase") == "created").ToArray();
        Assert.Equal(service.Items.Keys, created.Select(entry => Text(entry, "itemId")));
        Assert.Equal(["folder", "folder", "file"], created.Select(entry => Text(entry, "kind")));
        Assert.Equal(service.Items.Count, service.Fields.Count);
        Assert.All(service.Fields.Values, fields => Assert.Equal(2, fields.Count));
        var intent = Assert.Single(entries, entry => Text(entry, "kind") == "file" && Text(entry, "phase") == "intent");
        Assert.Equal(Format.Hash(SHA256.HashData(service.Uploaded)), Text(intent, "sha256"));
        Assert.Equal(32768, service.Uploaded.Length);
        Assert.Equal("complete", Text(entries[^1], "phase"));
        Assert.Empty(Directory.GetFiles(work.FullName, "payload.bin", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("MissingColumn")]
    [InlineData("Description")]
    public async Task Apply_refuses_missing_or_system_columns_before_creating_any_items(string column)
    {
        var service = new TestTarget();
        var manifest = Path.Combine(work.FullName, "cleanup.jsonl");
        var error = await Assert.ThrowsAsync<ToolException>(() => new SeedRun(service, service, new ScratchDisk(work.FullName))
            .ApplyAsync(SmallPlan(), "b!fixture", [column], manifest, default));
        Assert.Contains("existing writable plain text", error.Message);
        Assert.Empty(service.Items);
        Assert.False(File.Exists(manifest));
    }

    [Fact]
    public async Task Partial_run_retains_uploaded_file_id_when_metadata_fails()
    {
        var service = new TestTarget { FailFileMetadata = true };
        var manifest = Path.Combine(work.FullName, "cleanup.jsonl");
        await Assert.ThrowsAsync<ToolException>(() => new SeedRun(service, service, new ScratchDisk(work.FullName))
            .ApplyAsync(SmallPlan(), "b!fixture", ["FixtureTag"], manifest, default));

        var entries = ReadManifest(manifest);
        Assert.DoesNotContain(entries, entry => Text(entry, "phase") == "complete");
        var created = Assert.Single(entries, entry => Text(entry, "phase") == "created" && Text(entry, "kind") == "file");
        Assert.Contains(Text(created, "itemId"), service.Items.Keys);
        Assert.Empty(Directory.GetFiles(work.FullName, "payload.bin", SearchOption.AllDirectories));
    }

    private static SeedPlan SmallPlan() =>
        new(Format.NewId(), [new("spe-seed-fixture", null), new("nested", "spe-seed-fixture")],
            [new("sample.bin", "spe-seed-fixture/nested", 32768)]);

    private static JsonElement[] ReadManifest(string manifest) =>
        File.ReadLines(manifest).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    private static string Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    private sealed class TestTarget : ITargetDrive, IItemMetadataTarget
    {
        public readonly Dictionary<string, TargetItem> Items = new();
        public readonly Dictionary<string, Dictionary<string, JsonElement>> Fields = new();
        public byte[] Uploaded = [];
        public bool FailFileMetadata { get; init; }

        public Task<string> RootIdAsync(CancellationToken ct) => Task.FromResult("drive-root");

        public Task<TargetItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
        {
            Assert.True(parentId == "drive-root" || Items.ContainsKey(parentId));
            return Task.FromResult(Add(ItemKind.Folder, 0));
        }

        public async Task<TargetItem> WriteFileAsync(string parentId, string name, TargetItem? existing, Stream content,
            CancellationToken ct, UploadResume? resume = null)
        {
            Assert.Equal(ItemKind.Folder, Items[parentId].Kind);
            Assert.Null(existing);
            using var uploaded = new MemoryStream();
            await content.CopyToAsync(uploaded, ct);
            Uploaded = uploaded.ToArray();
            return Add(ItemKind.File, Uploaded.Length);
        }

        public Task<Dictionary<string, JsonElement>> ReadColumnDefinitionsAsync(CancellationToken ct) =>
            Task.FromResult(new Dictionary<string, JsonElement>
            {
                ["FixtureTag"] = JsonSerializer.Deserialize<JsonElement>("""{"text":{"maxLength":80},"readOnly":false}"""),
                ["FixtureLabel"] = JsonSerializer.Deserialize<JsonElement>("""{"text":{"maxLength":80},"readOnly":false}"""),
                ["Description"] = JsonSerializer.Deserialize<JsonElement>("""{"text":{"maxLength":80},"readOnly":false}""")
            });

        public Task<ItemFieldState> ReadItemFieldsAsync(string id, ItemKind kind, CancellationToken ct)
        {
            Assert.Equal(kind, Items[id].Kind);
            return Task.FromResult(new ItemFieldState(Items[id], "\"fields\"", JsonSerializer.SerializeToElement(
                Fields.TryGetValue(id, out var fields) ? fields : new Dictionary<string, JsonElement>())));
        }

        public Task PatchItemFieldsAsync(string id, string etag, Dictionary<string, JsonElement> changes, CancellationToken ct)
        {
            Assert.Equal("\"fields\"", etag);
            if (FailFileMetadata && Items[id].Kind == ItemKind.File)
                throw new ToolException("Synthetic metadata patch failed.");
            Fields.Add(id, changes);
            return Task.CompletedTask;
        }

        public Task<bool> IsVersioningEnabledAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<TargetItem?> FindAsync(string parentId, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> HashFileAsync(string itemId, CancellationToken ct) => throw new NotSupportedException();

        private TargetItem Add(ItemKind kind, long bytes)
        {
            var item = new TargetItem($"new-{Items.Count}", kind, bytes, null);
            Items.Add(item.Id, item);
            return item;
        }
    }
}
