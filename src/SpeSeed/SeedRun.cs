using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using SpeBackup;

namespace SpeSeed;

internal sealed record SeedResult(string RunId, string RootFolder, int Files, int Folders, long Bytes, string Manifest);

internal sealed class SeedRun(ITargetDrive target, IItemMetadataTarget metadata, ScratchDisk scratch)
{
    public async Task<SeedResult> ApplyAsync(
        SeedPlan plan, string container, string[] columns, string manifestPath, CancellationToken ct)
    {
        var definitions = await metadata.ReadColumnDefinitionsAsync(ct);
        var longestTag = plan.Tag(ItemKind.Folder, 999);
        foreach (var column in columns)
        {
            if (!definitions.TryGetValue(column, out var definition) || !MetadataColumn.IsWritable(column, definition) ||
                !MetadataColumn.IsPlainText(MetadataColumn.Field(definition, "text")) ||
                !MetadataColumn.AcceptsText(MetadataColumn.Field(definition, "text"), longestTag))
                throw new ToolException($"Column '{column}' must be an existing writable plain text column that accepts the test tag.");
        }

        var rootId = await target.RootIdAsync(ct);
        var workspace = scratch.PrepareWorkspace(Path.Combine("seed-jobs", plan.RunId));
        try
        {
            var volume = OperatingSystem.IsWindows()
                ? Path.GetPathRoot(workspace) ?? throw new ToolException("The scratch directory has no volume root.")
                : workspace;
            if (new DriveInfo(volume).AvailableFreeSpace < plan.Files.Max(file => file.Bytes))
                throw new ToolException("The scratch volume must have enough space for the largest test file.");

            await using var manifest = ScratchDisk.Open(manifestPath, FileMode.CreateNew);
            await AppendAsync(manifest, new
            {
                phase = "plan", schema = 1, plan.RunId, targetContainer = container, rootFolder = plan.Folders[0].Path,
                files = plan.Files.Count, folders = plan.Folders.Count, bytes = plan.TotalBytes, columns
            });

            var folderIds = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < plan.Folders.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var folder = plan.Folders[i];
                var parentId = folder.ParentPath is { } parent ? folderIds[parent] : rootId;
                await AppendAsync(manifest, new { phase = "intent", kind = "folder", folder.Path, parentId });
                var item = await target.CreateFolderAsync(parentId, folder.Name, ct);
                await RecordCreatedAsync(manifest, item, folder.Path, parentId, "folder");
                if (item.Kind != ItemKind.Folder)
                    throw new ToolException("Graph did not return the new test folder.");
                folderIds.Add(folder.Path, item.Id);
                await TagAsync(manifest, item, columns, plan.Tag(ItemKind.Folder, i), ct);
            }

            var payloadPath = Path.Combine(workspace, "payload.bin");
            for (var i = 0; i < plan.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = plan.Files[i];
                var parentId = folderIds[file.ParentPath];
                var payload = ScratchDisk.Open(payloadPath, FileMode.CreateNew);
                try
                {
                    await using (payload)
                    {
                        var hash = await WritePayloadAsync(payload, file.Bytes, ct);
                        payload.Position = 0;
                        await AppendAsync(manifest, new { phase = "intent", kind = "file", file.Path, parentId, file.Bytes, sha256 = hash });
                        var item = await target.WriteFileAsync(parentId, file.Name, existing: null, payload, ct);
                        await RecordCreatedAsync(manifest, item, file.Path, parentId, "file");
                        if (item.Kind != ItemKind.File || item.Size != file.Bytes)
                            throw new ToolException("Graph returned an unexpected item or size for the uploaded test file.");
                        await TagAsync(manifest, item, columns, plan.Tag(ItemKind.File, i), ct);
                    }
                }
                finally
                {
                    File.Delete(payloadPath);
                }
            }

            await AppendAsync(manifest, new { phase = "complete", files = plan.Files.Count, folders = plan.Folders.Count, bytes = plan.TotalBytes });
            return new SeedResult(plan.RunId, plan.Folders[0].Path, plan.Files.Count, plan.Folders.Count, plan.TotalBytes, manifestPath);
        }
        finally
        {
            Directory.Delete(workspace);
        }
    }

    private async Task TagAsync(FileStream manifest, TargetItem item, string[] columns, string text, CancellationToken ct)
    {
        var value = JsonSerializer.SerializeToElement(text);
        var fields = columns.ToDictionary(column => column, _ => value, StringComparer.Ordinal);
        var current = await metadata.ReadItemFieldsAsync(item.Id, item.Kind, ct);
        await metadata.PatchItemFieldsAsync(item.Id, current.RequireConditionalETag(), fields, ct);
        var observed = await metadata.ReadItemFieldsAsync(item.Id, item.Kind, ct);
        if (fields.Any(field => !observed.Matches(field.Key, field.Value)))
            throw new ToolException("Graph did not return the expected test metadata. Keep the manifest for cleanup.");
        await AppendAsync(manifest, new { phase = "tagged", itemId = item.Id, fields });
    }

    private static Task RecordCreatedAsync(FileStream manifest, TargetItem item, string path, string parentId, string kind) =>
        AppendAsync(manifest, new { phase = "created", kind, path, parentId, itemId = item.Id, bytes = item.Size });

    private static async Task AppendAsync<T>(FileStream manifest, T record)
    {
        // A confirmed object must be recorded even if cancellation arrives after the request succeeds.
        await JsonSerializer.SerializeAsync(manifest, record, Format.Json);
        manifest.WriteByte((byte)'\n');
        manifest.Flush(flushToDisk: true);
    }

    internal static async Task<string> WritePayloadAsync(Stream destination, long bytes, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            for (var remaining = bytes; remaining > 0;)
            {
                var count = (int)Math.Min(64 * 1024, remaining);
                RandomNumberGenerator.Fill(buffer.AsSpan(0, count));
                hash.AppendData(buffer.AsSpan(0, count));
                await destination.WriteAsync(buffer.AsMemory(0, count), ct);
                remaining -= count;
            }
            return Format.Hash(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
