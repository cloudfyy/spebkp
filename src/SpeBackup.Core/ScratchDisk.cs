using System.Buffers;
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

    public static async Task CopyWholeBodyAsync(Stream body, Stream destination, long length, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                var read = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
                if (read == 0)
                    throw new ToolException("The download ended before the expected file size.");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                remaining -= read;
            }
            if (await body.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
                throw new ToolException("The download was larger than the expected file size.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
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

    public long Capacity => new DriveInfo(OperatingSystem.IsWindows()
        ? Path.GetPathRoot(directory) ?? throw new ToolException("The scratch disk has no volume root.")
        : directory).TotalSize;

    public string PrepareWorkspace(string relativePath, bool mustExist = false)
    {
        var path = AzureServices.ProtectedDirectory(Path.Combine(directory, relativePath), "SPE_SCRATCH_DIR");
        if (mustExist)
        {
            if (!Directory.Exists(path))
                throw new ToolException("The restore journal was not found on this scratch disk.");
        }
        else if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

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
        var downloads = PrepareWorkspace("downloads");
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
            var progress = await ReadJsonAsync<Progress>(progressPath, ct);
            if (progress is null || progress.Version != version || progress.Length != source.Length)
            {
                if (progress is not null)
                    await diagnostics.WriteLineAsync("The download source version changed. Restarting that file.");
                progress = new Progress(version, source.Length, 0);
                await WriteJsonAsync(progressPath, progress, ct);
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
                    await WriteJsonAsync(progressPath, progress with { CompletedBytes = offset }, ct);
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

    internal static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            await using var file = Open(path, FileMode.Open);
            return await JsonSerializer.DeserializeAsync<T>(file, Format.Json, ct)
                ?? throw new ToolException("A local transfer record is empty.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        var pending = $"{path}.pending";
        await using (var file = Open(pending, FileMode.Create))
        {
            await JsonSerializer.SerializeAsync(file, value, Format.Json, ct);
            file.Flush(flushToDisk: true);
        }
        File.Move(pending, path, overwrite: true);
    }

    internal static FileStream Open(string path, FileMode mode, FileOptions options = FileOptions.None)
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
