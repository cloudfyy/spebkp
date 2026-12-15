using System.Globalization;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Serilog;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace SpeBackup;

internal enum FailureCategory
{
    Unexpected, Operation, AzureData, Authentication, GraphTransfer, Cancelled, Timeout, InvalidJson, InputOutput, AccessDenied
}

internal readonly record struct RunOutcome(int ExitCode, FailureCategory? ErrorCategory = null, int? AzureHttpStatus = null);

internal sealed class OperationLog(string? localDirectory, BlobContainerClient? container = null)
{
    public async Task WriteAsync(Command command, DateTimeOffset startedAt, RunOutcome outcome, TextWriter diagnostics)
    {
        var id = Format.NewId();
        var utcStart = startedAt.ToUniversalTime();
        var date = utcStart.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
        var mode = command.Name switch
        {
            "backup" when command.Full => "full",
            "backup" when command.Daily => "daily",
            "backup" => "auto",
            "restore" or "restore-container-properties" or "restore-file-metadata" or "restore-file-version" or "restore-container-access" or "create-target" =>
                command.Apply ? "apply" : "preview",
            _ => null
        };
        var (status, level) = outcome.ExitCode switch
        {
            0 => ("succeeded", LogEventLevel.Information),
            130 => ("cancelled", LogEventLevel.Warning),
            _ => ("failed", LogEventLevel.Error)
        };
        var blob = container?.GetBlockBlobClient($"runs/{date}/{id}.json");
        var localName = $"{date.Replace('/', '-')}-{id}.json";
        await using var logger = new LoggerConfiguration()
            .WriteTo.Sink(new RunLogSink(localDirectory, localName, blob, id, diagnostics), new BatchingOptions { BatchSizeLimit = 1 })
            .CreateLogger();
        logger
            .ForContext("Schema", 1)
            .ForContext("RunId", id)
            .ForContext("Mode", mode)
            .ForContext("StartedAt", utcStart)
            .ForContext("FinishedAt", DateTimeOffset.UtcNow)
            .ForContext("ExitCode", outcome.ExitCode)
            .ForContext("ErrorCategory", outcome.ErrorCategory?.ToString())
            .ForContext("AzureHttpStatus", outcome.AzureHttpStatus)
            .Write(level, "SPE {Operation} {Status}", command.Name, status);
    }

    private sealed class RunLogSink(
        string? localDirectory, string localName, BlockBlobClient? blob, string runId, TextWriter diagnostics) : IBatchedLogEventSink
    {
        public async Task EmitBatchAsync(IReadOnlyCollection<LogEvent> batch)
        {
            using var json = new StringWriter(CultureInfo.InvariantCulture);
            var formatter = new JsonFormatter();
            foreach (var logEvent in batch)
                formatter.Format(logEvent, json);

            var record = BinaryData.FromString(json.ToString());
            try
            {
                var directory = ResolveLocalDirectory(localDirectory);
                await SaveLocalAsync(Path.Combine(directory, localName), record.ToMemory());
            }
            catch (ToolException error)
            {
                await diagnostics.WriteLineAsync($"Warning: Local log for run {runId} was not saved. {error.Message}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                await diagnostics.WriteLineAsync($"Warning: Local log for run {runId} was not saved ({error.GetType().Name}). Check the log directory and disk.");
            }

            if (blob is null)
                return;
            using var body = record.ToStream();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await blob.UploadAsync(body, new BlobUploadOptions
                {
                    Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                    HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" }
                }, deadline.Token);
            }
            catch (Exception error) when (IsUploadFailure(error))
            {
                var detail = error is RequestFailedException { Status: > 0 } storageError
                    ? $"HTTP {storageError.Status}" : error.GetType().Name;
                await diagnostics.WriteLineAsync($"Warning: Azure Blob log upload for run {runId} was not confirmed ({detail}). The command result is unchanged.");
            }
        }

        private static bool IsUploadFailure(Exception error) =>
            error is RequestFailedException or AuthenticationFailedException or HttpRequestException or IOException or OperationCanceledException ||
            error is AggregateException aggregate && aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsUploadFailure);
    }

    private static string ResolveLocalDirectory(string? setting)
    {
        if (setting is not null)
        {
            var path = AzureServices.ProtectedDirectory(setting, "SPE_LOG_DIR");
            if (!Directory.Exists(path))
                throw new ToolException("SPE_LOG_DIR must be an existing directory on protected storage.");
            return path;
        }

        var userData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(userData))
            throw new ToolException("Set SPE_LOG_DIR when the user has no local application data directory.");
        var directory = AzureServices.ProtectedDirectory(Path.Combine(userData, "SpeBackup", "logs"), "SPE_LOG_DIR");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return directory;
    }

    private static async Task SaveLocalAsync(string path, ReadOnlyMemory<byte> record)
    {
        var temporaryPath = $"{path}.tmp";
        var options = new FileStreamOptions
        {
            Access = FileAccess.Write,
            Mode = FileMode.CreateNew,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var pending = false;
        try
        {
            await using (var stream = new FileStream(temporaryPath, options))
            {
                pending = true;
                await stream.WriteAsync(record);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path);
            pending = false;
        }
        finally
        {
            if (pending)
                File.Delete(temporaryPath);
        }
    }
}
