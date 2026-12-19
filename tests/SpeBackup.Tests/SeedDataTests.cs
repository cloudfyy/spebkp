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
    public void Worker_style_configuration_uses_only_seed_runtime_settings()
    {
        var tenant = Guid.NewGuid();
        var path = Path.Combine(work.FullName, "worker.local.json");
        var manifest = Path.Combine(work.FullName, "cleanup.jsonl");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            backup = new { environment = new Dictionary<string, string> { ["SPE_MI_CLIENT_ID"] = "unused-backup-value" } },
            seed = new
            {
                targetContainer = "b!fixture",
                columns = new[] { "FixtureTag" },
                manifest,
                environment = new Dictionary<string, string>
                {
                    ["SPE_CLOUD"] = "global",
                    ["SPE_TENANT_ID"] = tenant.ToString("D"),
                    ["SPE_SCRATCH_DIR"] = work.FullName
                }
            }
        }, Format.Json));

        var settings = Assert.IsType<SeedConfiguration>(SeedConfiguration.Read(path));
        Assert.Equal("b!fixture", settings.TargetContainer);
        Assert.Equal("FixtureTag", Assert.Single(Assert.IsType<string[]>(settings.Columns)));
        Assert.Equal(manifest, settings.Manifest);
        var services = new AzureServices(Cloud.ForSetting(settings.GetSetting("SPE_CLOUD")), settings.GetSetting);
        Assert.Equal(tenant, services.TenantId);
        var scratch = AzureServices.GetScratchDisk(settings.GetSetting);
        Assert.Equal(Path.Combine(work.FullName, "seed-config-fixture"), scratch.PrepareWorkspace("seed-config-fixture"));
    }

    [Fact]
    public void Seed_configuration_reads_retry_overrides_and_retains_omitted_defaults()
    {
        var path = Path.Combine(work.FullName, "seed.local.json");
        File.WriteAllText(path, """{"seed":{"environment":{},"retry":{"maxRetries":0,"initialDelayMs":750}}}""");

        var settings = Assert.IsType<SeedConfiguration>(SeedConfiguration.Read(path));
        Assert.Equal(new GraphRetryOptions(0, 750, 300), settings.Retry);
    }

    [Theory]
    [InlineData("{}", "must contain a seed configuration object")]
    [InlineData("{\"seed\":{\"targetContainer\":\"b!fixture\"}}", "must contain a seed.environment object")]
    [InlineData("{\"seed\":{\"environment\":{},\"apply\":true}}", "--apply is a command-line switch only")]
    [InlineData("{\"seed\":{\"environment\":{\"PATH\":\"fixture\"}}}", "only supported Seed setting names")]
    [InlineData("{\"seed\":{\"environment\":{},\"retry\":{\"maxRetries\":11}}}", "maxRetries must be between 0 and 10")]
    [InlineData("{\"seed\":{\"environment\":{},\"retry\":{\"initialDelayMs\":2000,\"maxDelaySeconds\":1}}}", "must not exceed the configured maximum delay")]
    [InlineData("{\"seed\":{\"environment\":{},\"retry\":{\"maxRetry\":2}}}", "Invalid seed configuration JSON")]
    public void Seed_configuration_rejects_missing_sections_and_unsupported_settings(string json, string message)
    {
        var path = Path.Combine(work.FullName, "seed.local.json");
        File.WriteAllText(path, json);

        var error = Assert.Throws<ToolException>(() => SeedConfiguration.Read(path));
        Assert.Contains(message, error.Message);
    }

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
        using var progress = new StringWriter();
        var result = await new SeedRun(service, service, new ScratchDisk(work.FullName), progress)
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
        var output = progress.ToString();
        Assert.Contains("Seed folders completed: 2/2.", output);
        Assert.Contains("Seed file 1/1: generating 32768 bytes.", output);
        Assert.Contains("Seed file 1/1: uploading 32768 bytes.", output);
        Assert.Contains("Seed files completed: 1/1 (32768/32768 bytes).", output);
        Assert.DoesNotContain("b!fixture", output);
        Assert.DoesNotContain(manifest, output);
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
        var plan = SmallPlan();
        var manifest = Path.Combine(work.FullName, "cleanup.jsonl");
        using var progress = new StringWriter();
        await Assert.ThrowsAsync<ToolException>(() => new SeedRun(service, service, new ScratchDisk(work.FullName), progress)
            .ApplyAsync(plan, "b!fixture", ["FixtureTag"], manifest, default));

        var entries = ReadManifest(manifest);
        Assert.DoesNotContain("Seed files completed:", progress.ToString());
        Assert.DoesNotContain(entries, entry => Text(entry, "phase") == "complete");
        var created = Assert.Single(entries, entry => Text(entry, "phase") == "created" && Text(entry, "kind") == "file");
        Assert.Contains(Text(created, "itemId"), service.Items.Keys);
        Assert.Empty(Directory.GetFiles(work.FullName, "payload.bin", SearchOption.AllDirectories));

        var cleanup = SeedCleanup.Read(manifest, "b!fixture", default);
        var file = Assert.Single(cleanup.Files);
        Assert.Equal(Text(created, "itemId"), file.ItemId);
        Assert.Equal(plan.Files[0].Path, file.Path);
        Assert.Equal(Format.Hash(SHA256.HashData(service.Uploaded)), file.Sha256);
        Assert.Empty(cleanup.Unconfirmed);
    }

    [Fact]
    public async Task Cleanup_leaves_unconfirmed_uploads_for_manual_review_and_requires_the_same_container()
    {
        var service = new TestTarget { LoseUploadResponse = true };
        var plan = SmallPlan();
        var manifest = Path.Combine(work.FullName, "cleanup.jsonl");
        await Assert.ThrowsAsync<HttpRequestException>(() => new SeedRun(service, service, new ScratchDisk(work.FullName))
            .ApplyAsync(plan, "b!fixture", ["FixtureTag"], manifest, default));

        Assert.Contains(service.Items.Values, item => item.Kind == ItemKind.File);
        var cleanup = SeedCleanup.Read(manifest, "b!fixture", default);
        Assert.Empty(cleanup.Files);
        Assert.Equal(plan.Files[0].Path, Assert.Single(cleanup.Unconfirmed));
        var error = Assert.Throws<ToolException>(() => SeedCleanup.Read(manifest, "b!different", default));
        Assert.Contains("--target-container must match", error.Message);
    }

    [Theory]
    [InlineData("intent", false)]
    [InlineData("created", true)]
    public void Cleanup_rejects_out_of_scope_paths_and_created_files_without_intent(string phase, bool inSeedFolder)
    {
        var plan = SmallPlan();
        var manifest = Path.Combine(work.FullName, "cleanup.jsonl");
        File.WriteAllLines(manifest,
        [
            JsonSerializer.Serialize(new
            {
                phase = "plan", schema = 1, plan.RunId, targetContainer = "b!fixture", rootFolder = plan.Folders[0].Path
            }, Format.Json),
            JsonSerializer.Serialize(new
            {
                phase, kind = "file", path = inSeedFolder ? plan.Files[0].Path : "unrelated/sample.bin",
                parentId = "test-folder", itemId = "test-file", bytes = 32768, sha256 = new string('a', 64)
            }, Format.Json)
        ]);
        var error = Assert.Throws<ToolException>(() => SeedCleanup.Read(manifest, "b!fixture", default));
        Assert.Contains("manifest at line 2", error.Message);
    }

    [Fact]
    public void Upload_session_failure_prints_details_and_saves_a_private_diagnostic_without_overwriting()
    {
        var manifest = Path.Combine(work.FullName, "seed.local.jsonl");
        var log = Path.Combine(work.FullName, "seed.local.upload-error.json");
        var requestId = Guid.NewGuid();
        using var messages = new StringWriter();
        SeedRun.SaveUploadSessionFailure(manifest, new UploadSessionFailure(400, 44000000, requestId, null,
            ErrorCode: "invalidRequest", InnerErrorCode: "invalidUploadSession", Message: "Unsupported upload option."), messages);

        var output = messages.ToString();
        Assert.Contains("Seed upload session error code: invalidRequest", output);
        Assert.Contains("Seed upload session inner error code: invalidUploadSession", output);
        Assert.Contains("Seed upload session detail: Unsupported upload option.", output);
        Assert.Contains($"Seed upload session request ID: {requestId:D}", output);

        var saved = File.ReadAllText(log);
        using var json = JsonDocument.Parse(saved);
        Assert.Equal("createUploadSession", json.RootElement.GetProperty("operation").GetString());
        var failure = json.RootElement.GetProperty("failure");
        Assert.Equal(400, failure.GetProperty("httpStatus").GetInt32());
        Assert.Equal("Unsupported upload option.", failure.GetProperty("message").GetString());
        Assert.False(File.Exists(manifest));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(log));

        messages.GetStringBuilder().Clear();
        SeedRun.SaveUploadSessionFailure(manifest, new UploadSessionFailure(403, 44000000, null, null,
            DetailsUnavailable: "Graph did not provide an error body."), messages);
        Assert.Equal(saved, File.ReadAllText(log));
        Assert.Contains("Seed upload session detail: Graph did not provide an error body.", messages.ToString());
        Assert.Contains("could not save the private upload-session diagnostic", messages.ToString());
    }

    private static SeedPlan SmallPlan()
    {
        var runId = Format.NewId();
        var root = $"spe-seed-{runId}";
        return new SeedPlan(runId, [new(root, null), new("nested", root)], [new("sample.bin", $"{root}/nested", 32768)]);
    }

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
        public bool LoseUploadResponse { get; init; }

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
            var item = Add(ItemKind.File, Uploaded.Length);
            if (LoseUploadResponse)
                throw new HttpRequestException("Synthetic upload response was lost.");
            return item;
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
