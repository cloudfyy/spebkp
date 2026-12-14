using System.Globalization;
using System.Text.Json;
using Azure;
using Azure.Identity;
using SpeBackup;

const string usage = """
    SharePoint Embedded Backup for Microsoft 365 operated by 21Vianet

    backup  --container ID [--full | --daily] [--capture-access]
    list    --container ID
    verify  --container ID POINT
    seal    --container ID (--checkpoint ID|latest | --at UTC)
    restore --container ID POINT --target-container ID [--path PATH] [--into PATH]
            [--conflict skip|rename|overwrite|version] [--apply]

    POINT is exactly one of --checkpoint ID|latest, --month YYYY-MM, or --at UTC.
    UTC is an ISO 8601 timestamp ending in Z. PATH is relative to the SPE drive root.
    Restore is a dry run unless --apply is specified. Writes are never made to a global-cloud endpoint.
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
Console.CancelKeyPress += onCancel;
try
{
    var command = Command.Parse(args);
    var ct = stop.Token;
    var services = new AzureServices(Cloud.China);
    var archive = new Archive(services.Storage(), Format.ScopeKey(command.Container));
    using var http = new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(30)
    })
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    object result;
    switch (command.Name)
    {
        case "backup":
            var scratch = AzureServices.ScratchFiles();
            var source = await services.DriveAsync(http, command.Container, "BACKUP", ct);
            var point = await new BackupEngine(archive, source, scratch, Console.Error)
                .RunAsync(command.Full, command.Daily, command.CaptureAccess, ct);
            result = new { checkpoint = point.Id, point.CapturedAt, point.Full, point.Items, hasAccessReport = point.AccessHash is not null };
            break;
        case "list":
            result = await archive.ListAsync(ct);
            break;
        case "verify":
            var verified = await archive.ReadSnapshotAsync(command.Point, ct);
            result = new { checkpoint = verified.Point.Id, verification = await archive.VerifyAsync(verified, ct) };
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
        case "restore":
            var targetId = command.Target ?? throw new ToolException("Restore needs --target-container.");
            var restorePoint = await archive.ReadSnapshotAsync(command.Point, ct);
            var buffer = command.Apply ? AzureServices.ScratchFiles() :
                () => throw new ToolException("A restore preview cannot open scratch files.");
            var target = await services.DriveAsync(http, targetId, "RESTORE", ct);
            result = await new RestoreEngine(archive, target, buffer, Console.Error).RunAsync(
                restorePoint, targetId, command.Path, command.Into, command.Conflict, command.Apply, ct);
            break;
        default:
            throw new ToolException("Unknown command. Run with --help for usage.");
    }

    Console.WriteLine(JsonSerializer.Serialize(result, Format.Json));
    return 0;
}
catch (ToolException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
catch (RequestFailedException error)
{
    Console.Error.WriteLine($"Azure data operation failed (HTTP {error.Status}). Check the service, RBAC, and network configuration.");
    return 1;
}
catch (AuthenticationFailedException)
{
    Console.Error.WriteLine("Authentication failed. Check the managed identity, China-cloud app registration, and Key Vault secret.");
    return 1;
}
catch (HttpRequestException)
{
    Console.Error.WriteLine("The Graph transfer failed. Check connectivity and retry from the last committed checkpoint or inspect the restore run.");
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.Error.WriteLine("Operation cancelled.");
    return 130;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("A service request timed out. Check connectivity and job duration.");
    return 1;
}
catch (JsonException)
{
    Console.Error.WriteLine("A service response or backup record is not in the expected JSON format.");
    return 1;
}
catch (IOException)
{
    Console.Error.WriteLine("An input/output operation failed. Check protected scratch capacity and connections.");
    return 1;
}
catch (UnauthorizedAccessException)
{
    Console.Error.WriteLine("Access to the configured scratch storage was denied.");
    return 1;
}
finally
{
    Console.CancelKeyPress -= onCancel;
}

internal sealed record Command(
    string Name, string Container, string? Target, Selection Point, bool Full, bool Daily,
    bool CaptureAccess, string? Path, string? Into, ConflictMode Conflict, bool Apply)
{
    public static Command Parse(string[] args)
    {
        var (values, flags) = args[0] switch
        {
            "backup" => (new[] { "--container" }, new[] { "--full", "--daily", "--capture-access" }),
            "list" => (new[] { "--container" }, Array.Empty<string>()),
            "verify" => (new[] { "--container", "--checkpoint", "--month", "--at" }, Array.Empty<string>()),
            "seal" => (new[] { "--container", "--checkpoint", "--at" }, Array.Empty<string>()),
            "restore" => (new[] { "--container", "--checkpoint", "--month", "--at", "--target-container", "--path", "--into", "--conflict" },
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

        var container = options.GetValueOrDefault("--container");
        if (container is null || !Format.IsContainer(container))
            throw new ToolException("--container requires a SharePoint Embedded container ID beginning with b!.");
        var target = options.GetValueOrDefault("--target-container");
        if (args[0] == "restore" && !Format.IsContainer(target))
            throw new ToolException("--target-container requires an existing SPE container ID beginning with b!.");

        var checkpoint = options.GetValueOrDefault("--checkpoint");
        var month = options.GetValueOrDefault("--month");
        var at = options.GetValueOrDefault("--at");
        if (args[0] is "verify" or "seal" or "restore" && new[] { checkpoint, month, at }.Count(s => s is not null) != 1)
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
        if (options.ContainsKey("--full") && options.ContainsKey("--daily"))
            throw new ToolException("Choose --full or --daily, not both.");
        return new Command(args[0], container, target, new Selection(checkpoint, month, instant),
            options.ContainsKey("--full"), options.ContainsKey("--daily"), options.ContainsKey("--capture-access"),
            path, into, mode, options.ContainsKey("--apply"));
    }
}
