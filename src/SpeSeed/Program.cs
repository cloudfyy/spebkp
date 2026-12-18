using System.CommandLine;
using System.Text.Json;
using Azure;
using Azure.Identity;
using SpeBackup;
using SpeSeed;

var containerOption = TargetContainerOption();
var configOption = ConfigOption();
var columnOption = new Option<string[]>("--column") { HelpName = "NAME", Arity = ArgumentArity.OneOrMore,
    Description = "An existing writable plain text column internal name. Repeat for additional columns." };
var manifestOption = new Option<string>("--manifest") { HelpName = "FILE",
    Description = "A new absolute .jsonl cleanup manifest path outside Git." };
var applyOption = new Option<bool>("--apply") { Arity = ArgumentArity.Zero,
    Description = "Upload synthetic files to the explicitly selected test container." };
var root = new RootCommand("""
    Generate 200 synthetic files with a tiered size distribution up to 1 GiB in a fresh directory tree.
    Preview is offline. Apply uses the authorized test application's SPE_RESTORE_* credentials.
    Generation needs SPE_CLOUD and SPE_SCRATCH_DIR and does not delete or overwrite items.
    """);
root.Options.Add(containerOption);
root.Options.Add(configOption);
root.Options.Add(columnOption);
root.Options.Add(manifestOption);
root.Options.Add(applyOption);
root.SetAction((parse, ct) => RunAsync(async () =>
{
    var configuration = SeedConfiguration.Read(parse.GetValue(configOption));
    var container = RequireContainer(parse.GetValue(containerOption) ?? configuration?.TargetContainer);
    var columns = RequireColumnNames(parse.GetValue(columnOption) is { Length: > 0 } selected ? selected : configuration?.Columns);

    var manifest = ManifestPath(parse.GetValue(manifestOption) ?? configuration?.Manifest);
    var plan = SeedPlan.Create(Random.Shared);
    if (!parse.GetValue(applyOption))
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            applied = false, targetContainer = container, files = plan.Files.Count,
            directories = plan.Folders.Count, largestFileBytes = SeedPlan.GiB,
            maximumTotalBytes = SeedPlan.MaximumTotalBytes, columns, manifest
        }, Format.Json));
        return 0;
    }

    Func<string, string?> readSetting = configuration is null ? Environment.GetEnvironmentVariable : configuration.GetSetting;
    var cloud = Cloud.ForSetting(readSetting("SPE_CLOUD"));
    var scratch = AzureServices.GetScratchDisk(readSetting);
    using var http = GraphDrive.CreateHttpClient();
    Console.Error.WriteLine("Seed: loading test application credentials.");
    var drive = await OpenSeedDriveAsync(http, cloud, readSetting, container, configuration?.Retry, ct);
    drive.UploadRangeAcknowledged += static (bytes, total) =>
        Console.Error.WriteLine($"Seed current file: {bytes}/{total} bytes acknowledged by the upload session.");
    drive.UploadSessionFailed += failure => SeedRun.SaveUploadSessionFailure(manifest, failure, Console.Error);
    var result = await new SeedRun(drive, drive, scratch, Console.Error).ApplyAsync(plan, container, columns, manifest, ct);
    Console.WriteLine(JsonSerializer.Serialize(result, Format.Json));
    return 0;
}, ct));

var createColumns = new Command("create-columns", "Preview or create the missing test columns named in the Seed configuration.");
var createColumnsConfigOption = ConfigOption(required: true);
var createColumnsApplyOption = new Option<bool>("--apply") { Arity = ArgumentArity.Zero,
    Description = "Create missing optional text columns without modifying existing columns or uploading files." };
createColumns.Options.Add(createColumnsConfigOption);
createColumns.Options.Add(createColumnsApplyOption);
root.Subcommands.Add(createColumns);
createColumns.SetAction((parse, ct) => RunAsync(async () =>
{
    var configuration = SeedConfiguration.Read(parse.GetValue(createColumnsConfigOption))
        ?? throw new ToolException("create-columns requires --config.");
    var container = RequireContainer(configuration.TargetContainer);
    var columns = RequireColumnNames(configuration.Columns);
    SeedColumns.ValidateCustomNames(columns);
    if (!parse.GetValue(createColumnsApplyOption))
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            applied = false, targetContainer = container, columns, columnType = "text",
            required = false, maxLength = SeedColumns.NewColumnMaxLength
        }, Format.Json));
        return 0;
    }

    var cloud = Cloud.ForSetting(configuration.GetSetting("SPE_CLOUD"));
    using var http = GraphDrive.CreateHttpClient();
    var drive = await OpenSeedDriveAsync(http, cloud, configuration.GetSetting, container, configuration.Retry, ct);
    var (created, existing) = await SeedColumns.CreateMissingAsync(drive, columns, ct);
    Console.WriteLine(JsonSerializer.Serialize(new { applied = true, targetContainer = container, created, existing }, Format.Json));
    return 0;
}, ct));

var cleanup = new Command("cleanup", "Preview or recycle the confirmed files from an existing seed manifest. Folders are kept.");
var cleanupContainerOption = TargetContainerOption();
var cleanupConfigOption = ConfigOption();
var cleanupManifestOption = new Option<string>("--manifest") { HelpName = "FILE",
    Description = "An existing absolute .jsonl seed manifest path outside Git." };
var cleanupApplyOption = new Option<bool>("--apply") { Arity = ArgumentArity.Zero,
    Description = "Verify and move matching seed files to the SPE recycle bin." };
cleanup.Options.Add(cleanupContainerOption);
cleanup.Options.Add(cleanupConfigOption);
cleanup.Options.Add(cleanupManifestOption);
cleanup.Options.Add(cleanupApplyOption);
root.Subcommands.Add(cleanup);
cleanup.SetAction((parse, ct) => RunAsync(async () =>
{
    var configuration = SeedConfiguration.Read(parse.GetValue(cleanupConfigOption));
    var container = RequireContainer(parse.GetValue(cleanupContainerOption) ?? configuration?.TargetContainer);
    var manifest = ManifestPath(parse.GetValue(cleanupManifestOption) ?? configuration?.Manifest, existing: true);
    var plan = SeedCleanup.Read(manifest, container, ct);
    if (!parse.GetValue(cleanupApplyOption))
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            applied = false, targetContainer = container, plan.RootFolder,
            files = plan.Files.Select(file => file.Path), plan.Unconfirmed
        }, Format.Json));
        return 0;
    }

    Console.Error.WriteLine($"Seed cleanup: {plan.Files.Length} confirmed files to check; skipping {plan.Unconfirmed.Length} unconfirmed files.");
    SeedCleanupOutcome[] outcomes = [];
    if (plan.Files.Length > 0)
    {
        Func<string, string?> readSetting = configuration is null ? Environment.GetEnvironmentVariable : configuration.GetSetting;
        var cloud = Cloud.ForSetting(readSetting("SPE_CLOUD"));
        using var http = GraphDrive.CreateHttpClient();
        var drive = await OpenSeedDriveAsync(http, cloud, readSetting, container, configuration?.Retry, ct);
        outcomes = await plan.ApplyAsync(drive, ct, Console.Error);
    }
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        applied = true, targetContainer = container, plan.RootFolder, outcomes, plan.Unconfirmed
    }, Format.Json));
    return plan.Unconfirmed.Length > 0 || outcomes.Any(file => file.Status == FileRecycleStatus.VerificationFailed)
        ? Fail("Some files could not be verified and were not recycled. Review the cleanup report.")
        : 0;
}, ct));
return await root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).InvokeAsync();

static async Task<GraphDrive> OpenSeedDriveAsync(HttpClient http, Cloud cloud, Func<string, string?> readSetting,
    string container, GraphRetryOptions? retry, CancellationToken ct)
{
    var options = retry ?? GraphRetryOptions.Default;
    var drive = await new AzureServices(cloud, readSetting).DriveAsync(http, container, "RESTORE", options, ct);
    drive.RetryScheduled += (attempt, delay, status) =>
    {
        var reason = status is { } code ? $"HTTP {(int)code}" : "network error";
        Console.Error.WriteLine(FormattableString.Invariant(
            $"Seed retry {attempt}/{options.MaxRetries} after {delay.TotalSeconds:0.###} s ({reason})."));
    };
    return drive;
}

static Option<string> ConfigOption(bool required = false) => new("--config") { HelpName = "FILE", Required = required,
    Description = "An absolute path to a private Worker-style JSON file containing seed settings." };

static Option<string> TargetContainerOption() => new("--target-container") { HelpName = "ID",
    Description = "An authorized SPE test container ID beginning with b!." };

static string RequireContainer(string? value) =>
    value is not null && Format.IsContainer(value)
        ? value : throw new ToolException("Select an authorized test container with --target-container or seed.targetContainer.");

static string[] RequireColumnNames(string[]? columns)
{
    if (columns is null || columns.Length == 0 || columns.Any(name => !FileMetadataReport.IsColumnName(name)) ||
        columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
        throw new ToolException("Specify distinct column internal names with --column or seed.columns.");
    return columns;
}

static async Task<int> RunAsync(Func<Task<int>> action, CancellationToken ct)
{
    try
    {
        return await action();
    }
    catch (ToolException error)
    {
        return Fail(error.Message);
    }
    catch (AuthenticationFailedException)
    {
        return Fail("Authentication failed. Check the authorized test application and its credentials in the selected cloud.");
    }
    catch (RequestFailedException error)
    {
        return Fail($"Azure returned HTTP {error.Status}. Check the test application's credential and permissions.");
    }
    catch (HttpRequestException)
    {
        return Fail("Could not confirm the Graph operation. Inspect the test container and any cleanup manifest before retrying.");
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        Console.Error.WriteLine("Cancelled. Earlier operations may have applied. Check the test container and keep any cleanup manifest.");
        return 130;
    }
    catch (OperationCanceledException)
    {
        return Fail("A service request timed out. Inspect the test container and any cleanup manifest before retrying.");
    }
    catch (IOException)
    {
        return Fail("Local I/O failed. Check scratch space, the private configuration and cleanup manifest before retrying.");
    }
    catch (UnauthorizedAccessException)
    {
        return Fail("Access denied. Check the scratch directory, credentials, private configuration and cleanup manifest.");
    }
}

static string ManifestPath(string? path, bool existing = false)
{
    if (path is null)
        throw new ToolException("Specify the cleanup manifest with --manifest or seed.manifest.");
    if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
        throw new ToolException("--manifest must be an absolute .jsonl file path outside Git.");
    var file = new FileInfo(path);
    var directory = AzureServices.ProtectedDirectory(file.DirectoryName
        ?? throw new ToolException("--manifest must name a file."), "--manifest");
    if (existing)
    {
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ToolException("--manifest must name an existing file and cannot be a symbolic link.");
    }
    else if (!Directory.Exists(directory) || Path.Exists(file.FullName) || file.LinkTarget is not null)
        throw new ToolException("--manifest must name a new file in an existing private directory.");
    return file.FullName;
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
