using System.Net.Http.Headers;
using System.Text.Json;

namespace SpeBackup;

internal sealed class RangeDownloadUnavailableException : Exception;

internal sealed record RangeSource(
    string Key, string Version, long Length, Func<long, Memory<byte>, CancellationToken, Task> ReadAsync,
    Func<CancellationToken, Task>? CheckVersionAsync = null)
{
    public static async Task ReadBodyAsync(
        Stream body, ContentRangeHeaderValue? range, long offset, Memory<byte> buffer, long length, CancellationToken ct)
    {
        if (range is null || range.Unit != "bytes" || range.From != offset ||
            range.To != offset + buffer.Length - 1 || range.Length != length)
            throw new ToolException("The download returned a different byte range than requested.");
        await body.ReadExactlyAsync(buffer, ct);
        if (await body.ReadAsync(new byte[1], ct) != 0)
            throw new ToolException("The download returned more bytes than requested.");
    }
}

internal sealed class LocalDownload(Stream content, Stream? guard = null, string? contentPath = null, string? progressPath = null)
    : IAsyncDisposable
{
    private bool remove;
    public Stream Content { get; } = content;

    public void RemoveOnClose() => remove = true;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Content.DisposeAsync();
            if (remove && progressPath is not null && contentPath is not null)
            {
                File.Delete(progressPath);
                File.Delete(contentPath);
            }
        }
        finally
        {
            if (guard is not null)
                await guard.DisposeAsync();
        }
    }
}

internal sealed class ScratchDisk(string directory)
{
    internal const int RangeSize = 8 * 1024 * 1024;
    private sealed record Progress(string Version, long Length, long CompletedBytes);

    public async Task<LocalDownload> DownloadAsync(
        long length, Func<Stream, CancellationToken, Task> copyWhole,
        Func<CancellationToken, Task<RangeSource>> openRanges, TextWriter diagnostics, CancellationToken ct)
    {
        if (length > RangeSize)
        {
            try
            {
                var source = await openRanges(ct);
                if (source.Length != length)
                    throw new ToolException("The download source length does not match the backup record.");
                return await ResumeAsync(source, diagnostics, ct);
            }
            catch (RangeDownloadUnavailableException)
            {
                await diagnostics.WriteLineAsync("Graph did not offer partial content. Downloading the complete file instead.");
            }
        }

        var temporary = Open(Path.Combine(directory, $"spe-{Format.NewId()}.tmp"), FileMode.CreateNew, FileOptions.DeleteOnClose);
        var ready = false;
        try
        {
            await copyWhole(temporary, ct);
            temporary.Position = 0;
            ready = true;
            return new LocalDownload(temporary);
        }
        finally
        {
            if (!ready)
                await temporary.DisposeAsync();
        }
    }

    private async Task<LocalDownload> ResumeAsync(RangeSource source, TextWriter diagnostics, CancellationToken ct)
    {
        var downloads = AzureServices.ProtectedDirectory(Path.Combine(directory, "downloads"), "SPE_SCRATCH_DIR");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(downloads);
        else
            Directory.CreateDirectory(downloads, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var key = Path.Combine(downloads, Format.ScopeKey(source.Key));
        var contentPath = $"{key}.part";
        var progressPath = $"{key}.json";
        var guard = Open($"{key}.lock", FileMode.OpenOrCreate);
        FileStream? content = null;
        var ready = false;
        var remove = false;
        try
        {
            content = Open(contentPath, FileMode.OpenOrCreate);
            var version = Format.ScopeKey(source.Version);
            var progress = await LoadAsync(progressPath, ct);
            if (progress is null || progress.Version != version || progress.Length != source.Length)
            {
                if (progress is not null)
                    await diagnostics.WriteLineAsync("The download source version changed. Restarting that file.");
                progress = new Progress(version, source.Length, 0);
                await SaveAsync(progressPath, progress, ct);
            }
            var offset = progress.CompletedBytes;
            if (offset < 0 || offset > source.Length || (offset < source.Length && offset % RangeSize != 0) || content.Length < offset)
                throw new ToolException("A local download checkpoint does not match its partial file. Inspect the scratch directory before retrying.");

            if (content.Length != offset)
                content.SetLength(offset);
            content.Position = offset;
            if (offset < source.Length)
            {
                var buffer = new byte[RangeSize];
                while (offset < source.Length)
                {
                    var range = buffer.AsMemory(0, (int)Math.Min(buffer.Length, source.Length - offset));
                    await source.ReadAsync(offset, range, ct);
                    await content.WriteAsync(range, ct);
                    // The marker must never be ahead of bytes flushed to disk.
                    content.Flush(flushToDisk: true);
                    offset += range.Length;
                    await SaveAsync(progressPath, progress with { CompletedBytes = offset }, ct);
                }
            }
            if (source.CheckVersionAsync is { } check)
                await check(ct);
            content.Position = 0;
            ready = true;
            return new LocalDownload(content, guard, contentPath, progressPath);
        }
        catch (RangeDownloadUnavailableException)
        {
            remove = true;
            throw;
        }
        finally
        {
            if (!ready)
            {
                try
                {
                    if (content is not null)
                        await content.DisposeAsync();
                    if (remove)
                    {
                        File.Delete(progressPath);
                        File.Delete(contentPath);
                    }
                }
                finally
                {
                    await guard.DisposeAsync();
                }
            }
        }
    }

    private static async Task<Progress?> LoadAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var file = Open(path, FileMode.Open);
            return await JsonSerializer.DeserializeAsync<Progress>(file, Format.Json, ct)
                ?? throw new ToolException("A local download checkpoint is empty.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static async Task SaveAsync(string path, Progress progress, CancellationToken ct)
    {
        var pending = $"{path}.pending";
        await using (var file = Open(pending, FileMode.Create))
        {
            await JsonSerializer.SerializeAsync(file, progress, Format.Json, ct);
            file.Flush(flushToDisk: true);
        }
        File.Move(pending, path, overwrite: true);
    }

    private static FileStream Open(string path, FileMode mode, FileOptions options = FileOptions.None)
    {
        var settings = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = options | FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows() && mode != FileMode.Open)
            settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, settings);
    }
}
