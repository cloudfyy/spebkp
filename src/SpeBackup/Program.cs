using System.Globalization;
using System.Text.Json;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using SpeBackup;

const string usage = """
    SharePoint Embedded Backup (Azure China or Azure Global)

    backup  --container ID [--full | --daily] [--capture-access] [--capture-container-properties]
            [--capture-file-metadata] [--capture-file-versions]
    list    --container ID
    verify  --container ID POINT
    inspect-container-access --container ID POINT
    compare-container-access --container ID POINT --target-container ID --identity-map FILE [--verify-target-identities]
    list-file-versions --container ID POINT --path PATH
    seal    --container ID (--checkpoint ID|latest | --at UTC)
    create-target --name NAME --container-type-id GUID [--apply]
    restore-container-properties --container ID POINT --target-container ID [--apply]
    restore-file-metadata --container ID POINT --target-container ID --restore-run RUN_ID [--apply]
    restore-file-version --container ID POINT --path PATH --version-id ID
                         --target-container ID --into PATH [--apply [--resume RUN_ID]]
    restore --container ID POINT --target-container ID [--path PATH] [--into PATH]
            [--conflict skip|rename|overwrite|version] [--apply [--resume RUN_ID]]

    POINT is exactly one of --checkpoint ID|latest, --month YYYY-MM, or --at UTC.
    UTC is an ISO 8601 timestamp ending in Z. PATH is relative to the SPE drive root.
    All restore and create-target commands are dry runs unless --apply is specified.
    Set SPE_CLOUD to china (default) or global. All service endpoints must match that cloud.
    Set SPE_LOG_DIR to override the local run log directory.
    Set SPE_LOG_CONTAINER to also upload run logs to a separate private Blob container.
    Set SPE_TRANSFER_CONCURRENCY (1-8) and SPE_TRANSFER_MAX_BYTES to limit active file transfers.
    """;

if (args.Length == 0 || args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

using var stop = new CancellationTokenSource();
ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};
var startedAt = DateTimeOffset.UtcNow;
Command? command = null;
BlobContainerClient? logContainer = null;
var outcome = new RunOutcome(1, FailureCategory.Unexpected);
Console.CancelKeyPress += onCancel;
try
{
    command = Command.Parse(args);
    var ct = stop.Token;
    var cloud = Cloud.ForSetting(Environment.GetEnvironmentVariable("SPE_CLOUD"));
    using var http = new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30)
    })
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    if (command.Provisioning is { } provisioning)
    {
        var targetResult = await provisioning.RunAsync(cloud,
            token => new AzureServices(cloud).ProvisioningClientAsync(http, token), Console.Error, ct);
        Console.WriteLine(JsonSerializer.Serialize(targetResult, Format.Json));
        outcome = new RunOutcome(0);
        return 0;
    }

    var services = new AzureServices(cloud);
    var storage = services.Storage();
    logContainer = storage.Logs;
    var archive = new Archive(storage.Objects, Format.ScopeKey(command.Container));

    object result;
    switch (command.Name)
    {
        case "backup":
            var scratch = AzureServices.GetScratchDisk();
            var backupLimits = TransferLimits.FromEnvironment(scratch);
            var source = await services.DriveAsync(http, command.Container, "BACKUP", ct);
            var point = await new BackupEngine(archive, source, scratch, Console.Error, backupLimits)
                .RunAsync(command.Full, command.Daily, command.CaptureAccess, ct,
                    command.CaptureContainerProperties, command.CaptureFileMetadata, command.CaptureFileVersions);
            result = new
            {
                checkpoint = point.Id, point.CapturedAt, point.Full, point.Items,
                hasAccessReport = point.AccessHash is not null, hasContainerProperties = point.ContainerPropertiesHash is not null,
                hasFileMetadata = point.FileMetadataHash is not null, hasFileVersions = point.FileVersionsHash is not null
            };
            break;
        case "list":
            result = await archive.ListAsync(ct);
            break;
        case "verify":
            var verified = await archive.ReadSnapshotAsync(command.Point, ct);
            result = new { checkpoint = verified.Point.Id, verification = await archive.VerifyAsync(verified, ct) };
            break;
        case "inspect-container-access":
            result = await archive.InspectContainerAccessAsync(command.Point, ct);
            break;
        case "compare-container-access":
            var mapPath = command.IdentityMapPath ?? throw new ToolException("Container access comparison requires --identity-map.");
            var accessTargetId = command.Target ?? throw new ToolException("Container access comparison requires --target-container.");
            var identityMap = await ContainerIdentityMap.ReadAsync(mapPath, ct);
            var archivedAccess = await archive.ReadContainerAccessAsync(command.Point, ct);
            var accessTarget = await services.DriveAsync(http, accessTargetId, "RESTORE", ct);
            var operatorDirectory = command.VerifyTargetIdentities ? services.OperatorDirectory(http) : null;
            result = await ContainerAccessComparison.CompareAsync(archivedAccess, accessTarget, identityMap, ct, operatorDirectory);
            break;
        case "list-file-versions":
            var historyPath = command.Path ?? throw new ToolException("Listing file versions requires --path.");
            var historyPoint = await archive.ReadSnapshotAsync(command.Point, ct);
            var (_, history) = await archive.ReadFileHistoryAsync(historyPoint, historyPath, ct);
            result = new
            {
                checkpoint = historyPoint.Point.Id, history.CurrentVersionId,
                previousVersions = history.PreviousVersions.Select(version => new { version.Id, version.Size, version.ModifiedAt })
            };
            break;
        case "seal":
            var snapshot = await archive.ReadSnapshotAsync(command.Point, ct);
            var monthly = await archive.SealAsync(snapshot, ct);
            result = new
            {
                month = monthly.Point.CapturedAt.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                checkpoint = monthly.Point.Id,
                monthly.SourceCheckpoint,
                monthly.Point.Items
            };
            break;
        case "restore-container-properties":
            var propertyTargetId = command.Target ?? throw new ToolException("Container property restore needs --target-container.");
            var (propertyPoint, properties) = await archive.ReadContainerPropertiesAsync(command.Point, ct);
            var propertyTarget = await services.DriveAsync(http, propertyTargetId, "RESTORE", ct);
            result = await new ContainerPropertyRestore(propertyTarget).RunAsync(propertyPoint.Id, properties, command.Apply, ct);
            break;
        case "restore-file-metadata":
            var metadataTargetId = command.Target ?? throw new ToolException("File metadata restore needs --target-container.");
            var restoreRunId = command.RestoreRunId ?? throw new ToolException("File metadata restore needs --restore-run.");
            var metadataPoint = await archive.ReadSnapshotAsync(command.Point, ct);
            var fileMetadata = await archive.ReadFileMetadataAsync(metadataPoint, ct);
            var completedRestore = await archive.ReadRestoreCompletionAsync(restoreRunId, ct);
            var metadataTarget = await services.DriveAsync(http, metadataTargetId, "RESTORE", ct);
            result = await new FileMetadataRestore(metadataTarget).RunAsync(metadataPoint, fileMetadata, completedRestore,
                restoreRunId, command.Apply, ct);
            break;
        case "restore":
        case "restore-file-version":
            var targetId = command.Target ?? throw new ToolException("Restore needs --target-container.");
            var disk = command.Apply ? AzureServices.GetScratchDisk() : null;
            var restoreLimits = disk is null ? null : TransferLimits.FromEnvironment(disk);
            var restorePoint = await archive.ReadSnapshotAsync(command.Point, ct);
            var target = await services.DriveAsync(http, targetId, "RESTORE", ct);
            var restore = new RestoreEngine(archive, target, disk, Console.Error, restoreLimits);
            result = command.VersionId is { } versionId
                ? await restore.RunVersionAsync(restorePoint, targetId,
                    command.Path ?? throw new ToolException("A historical restore requires --path."),
                    command.Into ?? throw new ToolException("A historical restore requires --into."),
                    versionId, command.Apply, ct, command.ResumeId)
                : await restore.RunAsync(restorePoint, targetId, command.Path, command.Into, command.Conflict, command.Apply, ct, command.ResumeId);
            break;
        default:
            throw new ToolException("Unknown command. Run with --help for usage.");
    }

    Console.WriteLine(JsonSerializer.Serialize(result, Format.Json));
    outcome = new RunOutcome(0);
    return 0;
}
catch (ToolException error)
{
    return ReportFailure(FailureCategory.Operation, error.Message);
}
catch (RequestFailedException error)
{
    return ReportFailure(FailureCategory.AzureData,
        $"Azure data operation failed (HTTP {error.Status}). Check the service, RBAC, and network configuration.",
        azureHttpStatus: error.Status > 0 ? error.Status : null);
}
catch (AuthenticationFailedException)
{
    return ReportFailure(FailureCategory.Authentication,
        "Authentication failed. Check the managed identity, selected cloud's app registration, and Key Vault secret.");
}
catch (HttpRequestException)
{
    if (command?.Provisioning is not null)
        return ReportFailure(FailureCategory.GraphTransfer, "Target creation could not be confirmed. Check the tenant or the reported target ID before retrying.");
    return ReportFailure(FailureCategory.GraphTransfer,
        "The Graph transfer failed. Check connectivity and retry from the last committed checkpoint or inspect the restore run.");
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    if (command?.Provisioning is { Apply: true })
        return ReportFailure(FailureCategory.Cancelled, "Target creation was interrupted. Check the tenant or the reported target ID before retrying.", exitCode: 130);
    return ReportFailure(FailureCategory.Cancelled, "Operation cancelled.", exitCode: 130);
}
catch (OperationCanceledException)
{
    if (command?.Provisioning is not null)
        return ReportFailure(FailureCategory.Timeout, "Target creation timed out. Check the tenant or the reported target ID before retrying.");
    return ReportFailure(FailureCategory.Timeout, "A service request timed out. Check connectivity and job duration.");
}
catch (JsonException)
{
    if (command?.Provisioning is not null)
        return ReportFailure(FailureCategory.InvalidJson, "The target creation response could not be read. Check the tenant before retrying.");
    return ReportFailure(FailureCategory.InvalidJson, "A service response or backup record is not in the expected JSON format.");
}
catch (IOException)
{
    return ReportFailure(FailureCategory.InputOutput, "An input/output operation failed. Check protected scratch capacity and connections.");
}
catch (UnauthorizedAccessException)
{
    return ReportFailure(FailureCategory.AccessDenied, "Access to the configured scratch storage was denied.");
}
finally
{
    Console.CancelKeyPress -= onCancel;
    if (command is not null)
        await new OperationLog(Environment.GetEnvironmentVariable("SPE_LOG_DIR"), logContainer)
            .WriteAsync(command, startedAt, outcome, Console.Error);
}

int ReportFailure(FailureCategory category, string message, int exitCode = 1, int? azureHttpStatus = null)
{
    outcome = new RunOutcome(exitCode, category, azureHttpStatus);
    Console.Error.WriteLine(message);
    return exitCode;
}

internal sealed record Command(
    string Name, string Container, string? Target, Selection Point, bool Full, bool Daily,
    bool CaptureAccess, string? Path, string? Into, ConflictMode Conflict, bool Apply, string? ResumeId,
    TargetProvisioning? Provisioning = null, bool CaptureContainerProperties = false, bool CaptureFileMetadata = false,
    string? RestoreRunId = null, bool CaptureFileVersions = false, string? VersionId = null, string? IdentityMapPath = null,
    bool VerifyTargetIdentities = false)
{
    public static Command Parse(string[] args)
    {
        var (values, flags) = args[0] switch
        {
            "backup" => (new[] { "--container" },
                new[] { "--full", "--daily", "--capture-access", "--capture-container-properties", "--capture-file-metadata", "--capture-file-versions" }),
            "list" => (new[] { "--container" }, Array.Empty<string>()),
            "verify" or "inspect-container-access" => (new[] { "--container", "--checkpoint", "--month", "--at" }, Array.Empty<string>()),
            "compare-container-access" => (new[] { "--container", "--checkpoint", "--month", "--at", "--target-container", "--identity-map" },
                new[] { "--verify-target-identities" }),
            "list-file-versions" => (new[] { "--container", "--checkpoint", "--month", "--at", "--path" }, Array.Empty<string>()),
            "seal" => (new[] { "--container", "--checkpoint", "--at" }, Array.Empty<string>()),
            "create-target" => (new[] { "--name", "--container-type-id" }, new[] { "--apply" }),
            "restore-container-properties" => (new[] { "--container", "--checkpoint", "--month", "--at", "--target-container" },
                new[] { "--apply" }),
            "restore-file-metadata" => (new[] { "--container", "--checkpoint", "--month", "--at", "--target-container", "--restore-run" },
                new[] { "--apply" }),
            "restore-file-version" => (new[] { "--container", "--checkpoint", "--month", "--at", "--target-container", "--path", "--into", "--version-id", "--resume" },
                new[] { "--apply" }),
            "restore" => (new[] { "--container", "--checkpoint", "--month", "--at", "--target-container", "--path", "--into", "--conflict", "--resume" },
                new[] { "--apply" }),
            _ => throw new ToolException("Unknown command. Run with --help for usage.")
        };
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (options.ContainsKey(key))
                throw new ToolException("An option was specified more than once.");
            if (flags.Contains(key))
                options.Add(key, "");
            else if (values.Contains(key) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                options.Add(key, args[++i]);
            else
                throw new ToolException("Unknown option or missing option value. Run with --help for usage.");
        }

        var apply = options.ContainsKey("--apply");
        if (args[0] == "create-target")
        {
            var provisioning = TargetProvisioning.Parse(options.GetValueOrDefault("--name"), options.GetValueOrDefault("--container-type-id"), apply);
            return new Command(args[0], "", null, new Selection(null, null, null), false, false, false,
                null, null, ConflictMode.Skip, apply, null, provisioning);
        }

        var container = options.GetValueOrDefault("--container");
        if (container is null || !Format.IsContainer(container))
            throw new ToolException("--container requires a SharePoint Embedded container ID beginning with b!.");
        var target = options.GetValueOrDefault("--target-container");
        if (args[0] is "restore" or "restore-container-properties" or "restore-file-metadata" or "restore-file-version" or "compare-container-access" &&
            !Format.IsContainer(target))
            throw new ToolException("--target-container requires an existing SPE container ID beginning with b!.");

        var checkpoint = options.GetValueOrDefault("--checkpoint");
        var month = options.GetValueOrDefault("--month");
        var at = options.GetValueOrDefault("--at");
        if (args[0] is "verify" or "inspect-container-access" or "compare-container-access" or "list-file-versions" or "seal" or "restore" or
            "restore-container-properties" or "restore-file-metadata" or "restore-file-version" &&
            new[] { checkpoint, month, at }.Count(s => s is not null) != 1)
            throw new ToolException("Choose exactly one supported point selector: --checkpoint, --month, or --at.");
        if (checkpoint is not null && checkpoint != "latest" && !Format.IsCheckpoint(checkpoint))
            throw new ToolException("--checkpoint requires a checkpoint ID from list or the literal latest.");
        if (month is not null && !Format.IsMonth(month))
            throw new ToolException("--month requires a valid UTC month in YYYY-MM format.");
        DateTimeOffset? instant = null;
        if (at is not null)
        {
            string[] formats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"];
            if (!DateTimeOffset.TryParseExact(at, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                throw new ToolException("--at requires a UTC timestamp such as 2000-01-01T00:00:00Z.");
            instant = time;
        }
        var mode = options.GetValueOrDefault("--conflict") switch
        {
            null or "skip" => ConflictMode.Skip,
            "rename" => ConflictMode.Rename,
            "overwrite" => ConflictMode.Overwrite,
            "version" => ConflictMode.Version,
            _ => throw new ToolException("--conflict must be skip, rename, overwrite, or version.")
        };
        var path = options.GetValueOrDefault("--path");
        var into = options.GetValueOrDefault("--into");
        Format.SplitPath(path);
        Format.SplitPath(into);
        if (args[0] is "list-file-versions" or "restore-file-version" && path is null)
            throw new ToolException("Specify the archived file with --path.");
        var versionId = options.GetValueOrDefault("--version-id");
        if (args[0] == "restore-file-version" && (into is null || !FileVersion.IsVersionId(versionId)))
            throw new ToolException("Historical restore requires --into and an archived --version-id.");
        if (options.ContainsKey("--full") && options.ContainsKey("--daily"))
            throw new ToolException("Choose --full or --daily, not both.");
        var resume = options.GetValueOrDefault("--resume");
        if (resume is not null && (!apply || !Format.IsCheckpoint(resume)))
            throw new ToolException("--resume requires --apply and the restore run ID.");
        var restoreRun = options.GetValueOrDefault("--restore-run");
        if (args[0] == "restore-file-metadata" && !Format.IsCheckpoint(restoreRun))
            throw new ToolException("--restore-run requires the run ID of a completed file restore.");
        var identityMapPath = options.GetValueOrDefault("--identity-map");
        if (args[0] == "compare-container-access" && (identityMapPath is null || !System.IO.Path.IsPathFullyQualified(identityMapPath)))
            throw new ToolException("--identity-map must be an absolute path on protected storage.");
        return new Command(args[0], container, target, new Selection(checkpoint, month, instant),
            options.ContainsKey("--full"), options.ContainsKey("--daily"), options.ContainsKey("--capture-access"),
            path, into, mode, apply, resume, CaptureContainerProperties: options.ContainsKey("--capture-container-properties"),
            CaptureFileMetadata: options.ContainsKey("--capture-file-metadata"), RestoreRunId: restoreRun,
            CaptureFileVersions: options.ContainsKey("--capture-file-versions"), VersionId: versionId, IdentityMapPath: identityMapPath,
            VerifyTargetIdentities: options.ContainsKey("--verify-target-identities"));
    }
}
