using System.CommandLine;
using System.Text.Json;
using Azure;
using Azure.Identity;
using SpeBackup;
using SpeSeed;

var containerOption = new Option<string>("--target-container") { Required = true, HelpName = "ID",
    Description = "An authorized SPE test container ID beginning with b!." };
var columnOption = new Option<string[]>("--column") { Required = true, HelpName = "NAME", Arity = ArgumentArity.OneOrMore,
    Description = "An existing writable plain text column internal name. Repeat for additional columns." };
var manifestOption = new Option<string>("--manifest") { Required = true, HelpName = "FILE",
    Description = "A new absolute .jsonl cleanup manifest path outside Git." };
var applyOption = new Option<bool>("--apply") { Arity = ArgumentArity.Zero,
    Description = "Upload synthetic files to the explicitly selected test container." };
var root = new RootCommand("""
    Generate 200 synthetic files with a tiered size distribution up to 1 GiB in a fresh directory tree.
    Preview is offline. Apply uses the authorized test application's SPE_RESTORE_* credentials.
    Set SPE_CLOUD and SPE_SCRATCH_DIR. Nothing is deleted or overwritten in SPE.
    """);
root.Options.Add(containerOption);
root.Options.Add(columnOption);
root.Options.Add(manifestOption);
root.Options.Add(applyOption);
root.SetAction(async (parse, ct) =>
{
    try
    {
        var container = parse.GetValue(containerOption);
        if (container is null || !Format.IsContainer(container))
            throw new ToolException("Select an authorized test container with --target-container.");
        var columns = parse.GetValue(columnOption);
        if (columns is null || columns.Length == 0 || columns.Any(name => !FileMetadataReport.IsColumnName(name)) ||
            columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
            throw new ToolException("Specify distinct existing column internal names with --column.");

        var manifest = ManifestPath(parse.GetValue(manifestOption));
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

        var cloud = Cloud.ForSetting(Environment.GetEnvironmentVariable("SPE_CLOUD"));
        var scratch = AzureServices.GetScratchDisk();
        using var http = GraphDrive.CreateHttpClient();
        var drive = await new AzureServices(cloud).DriveAsync(http, container, "RESTORE", ct);
        var result = await new SeedRun(drive, drive, scratch).ApplyAsync(plan, container, columns, manifest, ct);
        Console.WriteLine(JsonSerializer.Serialize(result, Format.Json));
        return 0;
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
        return Fail("Could not confirm the Graph operation. Inspect the cleanup manifest and test container before retrying.");
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        Console.Error.WriteLine("Cancelled. Keep the cleanup manifest for any objects already created.");
        return 130;
    }
    catch (OperationCanceledException)
    {
        return Fail("A service request timed out. Inspect the cleanup manifest and test container before retrying.");
    }
    catch (IOException)
    {
        return Fail("Local I/O failed. Check scratch space and the private cleanup manifest before retrying.");
    }
    catch (UnauthorizedAccessException)
    {
        return Fail("Access denied. Check the scratch directory, credential file and private manifest path.");
    }
});
return await root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).InvokeAsync();

static string ManifestPath(string? path)
{
    if (path is null || !Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
        throw new ToolException("--manifest must be an absolute .jsonl file path outside Git.");
    var file = new FileInfo(path);
    var directory = AzureServices.ProtectedDirectory(file.DirectoryName
        ?? throw new ToolException("--manifest must name a file."), "--manifest");
    if (!Directory.Exists(directory) || Path.Exists(file.FullName) || file.LinkTarget is not null)
        throw new ToolException("--manifest must name a new file in an existing private directory.");
    return file.FullName;
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
