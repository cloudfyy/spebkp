using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using SpeBackup;

namespace SpeSeed;

internal sealed record SeedResult(string RunId, string RootFolder, int Files, int Folders, long Bytes, string Manifest);

internal sealed class SeedRun(ITargetDrive target, IItemMetadataTarget metadata, ScratchDisk scratch, TextWriter? diagnostics = null)
{
    public async Task<SeedResult> ApplyAsync(
        SeedPlan plan, string container, string[] columns, string manifestPath, CancellationToken ct)
    {
        diagnostics?.WriteLine("Seed: checking the test container and column definitions.");
        var definitions = await metadata.ReadColumnDefinitionsAsync(ct);
        var longestTag = SeedPlan.ColumnProbeTag(plan.RunId);
        foreach (var column in columns)
        {
            if (!definitions.TryGetValue(column, out var definition) || !SeedColumns.SupportsTag(column, definition, longestTag))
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

            var totalBytes = plan.TotalBytes;
            await using var manifest = ScratchDisk.Open(manifestPath, FileMode.CreateNew);
            await AppendAsync(manifest, new
            {
                phase = "plan", schema = 1, plan.RunId, targetContainer = container, rootFolder = plan.Folders[0].Path,
                files = plan.Files.Count, folders = plan.Folders.Count, bytes = totalBytes, columns
            });

            diagnostics?.WriteLine($"Seed: creating and tagging {plan.Folders.Count} folders for {plan.Files.Count} files.");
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
                diagnostics?.WriteLine($"Seed folders completed: {i + 1}/{plan.Folders.Count}.");
            }

            var payloadPath = Path.Combine(workspace, "payload.bin");
            long completedBytes = 0;
            for (var i = 0; i < plan.Files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = plan.Files[i];
                var parentId = folderIds[file.ParentPath];
                diagnostics?.WriteLine($"Seed file {i + 1}/{plan.Files.Count}: generating {file.Bytes} bytes.");
                var payload = ScratchDisk.Open(payloadPath, FileMode.CreateNew);
                try
                {
                    await using (payload)
                    {
                        var hash = await WritePayloadAsync(payload, file.Bytes, ct);
                        payload.Position = 0;
                        await AppendAsync(manifest, new { phase = "intent", kind = "file", file.Path, parentId, file.Bytes, sha256 = hash });
                        diagnostics?.WriteLine($"Seed file {i + 1}/{plan.Files.Count}: uploading {file.Bytes} bytes.");
                        var item = await target.WriteFileAsync(parentId, file.Name, existing: null, payload, ct);
                        await RecordCreatedAsync(manifest, item, file.Path, parentId, "file");
                        if (item.Kind != ItemKind.File || item.Size != file.Bytes)
                            throw new ToolException("Graph returned an unexpected item or size for the uploaded test file.");
                        await TagAsync(manifest, item, columns, plan.Tag(ItemKind.File, i), ct);
                        completedBytes += file.Bytes;
                        diagnostics?.WriteLine($"Seed files completed: {i + 1}/{plan.Files.Count} ({completedBytes}/{totalBytes} bytes).");
                    }
                }
                finally
                {
                    File.Delete(payloadPath);
                }
            }

            await AppendAsync(manifest, new { phase = "complete", files = plan.Files.Count, folders = plan.Folders.Count, bytes = totalBytes });
            return new SeedResult(plan.RunId, plan.Folders[0].Path, plan.Files.Count, plan.Folders.Count, totalBytes, manifestPath);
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

    internal static void SaveUploadSessionFailure(string manifestPath, UploadSessionFailure failure, TextWriter diagnostics)
    {
        if (failure.ErrorCode is { } code)
            diagnostics.WriteLine($"Seed upload session error code: {code}");
        if (failure.InnerErrorCode is { } innerCode)
            diagnostics.WriteLine($"Seed upload session inner error code: {innerCode}");
        if ((failure.Message ?? failure.DetailsUnavailable) is { } detail)
            diagnostics.WriteLine($"Seed upload session detail: {detail}");
        if (failure.RequestId is { } requestId)
            diagnostics.WriteLine($"Seed upload session request ID: {requestId:D}");

        var path = Path.ChangeExtension(manifestPath, ".upload-error.json");
        try
        {
            using var log = ScratchDisk.Open(path, FileMode.CreateNew);
            JsonSerializer.Serialize(log, new { operation = "createUploadSession", timeUtc = DateTimeOffset.UtcNow, failure }, Format.Json);
            log.Flush(flushToDisk: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            diagnostics.WriteLine("Seed: could not save the private upload-session diagnostic. Check permissions and choose a new manifest path before retrying.");
            return;
        }
        diagnostics.WriteLine("Seed: upload-session error details saved in the .upload-error.json file beside the cleanup manifest.");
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
