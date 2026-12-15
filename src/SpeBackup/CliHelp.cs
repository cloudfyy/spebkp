using System.CommandLine;
using System.CommandLine.Help;
using CliCommand = System.CommandLine.Command;

namespace SpeBackup;

internal static class CliHelp
{
    private sealed record Parameter(string Description, string? ValueName = null);

    private static readonly string[] PointOptions = ["--checkpoint", "--month", "--at"];
    private const string Point = "Select exactly one of --checkpoint, --month, or --at.";
    private const string Preview = "Previews unless --apply is supplied.";
    private static readonly Dictionary<string, Parameter> Parameters = new(StringComparer.Ordinal)
    {
        ["--container"] = new("Source SPE container ID beginning with b!.", "ID"),
        ["--target-container"] = new("Existing destination SPE container ID beginning with b!.", "ID"),
        ["--checkpoint"] = new("Committed checkpoint ID, or latest for the newest checkpoint.", "ID|latest"),
        ["--month"] = new("A sealed UTC month in YYYY-MM format.", "YYYY-MM"),
        ["--at"] = new("Last committed point at or before an ISO 8601 UTC timestamp ending in Z.", "UTC"),
        ["--full"] = new("Start a new full baseline instead of reading the committed delta cursor."),
        ["--daily"] = new("Write a full manifest while reusing unchanged file bytes."),
        ["--capture-access"] = new("Save container-scoped grants as a private audit report."),
        ["--capture-container-properties"] = new("Save container properties, settings and custom properties."),
        ["--capture-file-metadata"] = new("Save file author and timestamp evidence and supported column values."),
        ["--capture-file-versions"] = new("Archive previous file versions exposed by Graph."),
        ["--name"] = new("Display name of the new recovery container.", "NAME"),
        ["--container-type-id"] = new("GUID of an existing SPE container type.", "GUID"),
        ["--apply"] = new("Perform the requested writes. Without this option, only preview."),
        ["--path"] = new("Source path relative to the drive root, with '/' separators. Version commands require a file.", "PATH"),
        ["--into"] = new("Destination folder prefix, using '/' separators.", "PATH"),
        ["--conflict"] = new("Existing-file policy: skip, rename, overwrite, or version. Default: skip. Version requires target versioning.", "MODE"),
        ["--resume"] = new("Resume the specified run on the same worker disk with the original options. Requires --apply.", "RUN_ID"),
        ["--restore-run"] = new("Run ID of a completed content restore for the exact checkpoint and target.", "RUN_ID"),
        ["--version-id"] = new("Historical version ID returned by list-file-versions.", "ID"),
        ["--identity-map"] = new("Absolute path to a private JSON user mapping file outside Git.", "FILE"),
        ["--confirm-plan"] = new("Approval digest returned by the exact container grant preview. Requires --apply.", "SHA256"),
        ["--verify-target-identities"] = new("Check mapped users missing target grants using your Azure CLI login. Does not grant access.")
    };

    private static readonly RootCommand Root = CreateRoot();
    private static readonly HelpOption Help = Root.Options.OfType<HelpOption>().Single();
    private static readonly VersionOption Version = Root.Options.OfType<VersionOption>().Single();

    public static CliCommand? FindCommand(string? name) => Root.Subcommands.FirstOrDefault(command => command.Name == name);

    public static int? WriteInformation(string[] args, TextWriter output, TextWriter error)
    {
        string[] information;
        if (args.Length == 0 || args is ["help"] || (args.Length == 1 && Matches(Help, args[0])))
            information = ["--help"];
        else if (args.Length == 1 && Matches(Version, args[0]))
            information = ["--version"];
        else if (args.Length == 2 && (args[0] == "help" || Matches(Help, args[1])))
        {
            var name = args[0] == "help" ? args[1] : args[0];
            if (FindCommand(name) is null)
            {
                error.WriteLine("Unknown command. Run with --help for usage.");
                return 1;
            }
            information = [name, "--help"];
        }
        else
            return null;

        return Root.Parse(information, new ParserConfiguration { ResponseFileTokenReplacer = null })
            .Invoke(new InvocationConfiguration { Output = output, Error = error });
    }

    private static bool Matches(Option option, string name) =>
        option.Name == name || option.Aliases.Contains(name);

    private static RootCommand CreateRoot()
    {
        var root = new RootCommand("""
            Back up and recover SharePoint Embedded in Azure China (default) or Azure Global.
            Run SpeBackup help COMMAND or SpeBackup COMMAND --help for parameter details.

            SPE_CLOUD selects china or global. Service endpoints must match the selected cloud.
            SPE_LOG_DIR sets the local log directory; SPE_LOG_CONTAINER optionally enables Blob logs.
            SPE_TRANSFER_CONCURRENCY (1-8) and SPE_TRANSFER_MAX_BYTES limit active file transfers.
            """);
        root.Options.OfType<VersionOption>().Single().Aliases.Add("-V");

        Add("backup", "Back up current files and optionally capture metadata, access or previous versions. Choose at most one of --full or --daily.",
            ["--container"], ["--full", "--daily", "--capture-access", "--capture-container-properties", "--capture-file-metadata", "--capture-file-versions"]);
        Add("list", "List committed checkpoints and monthly seals.", ["--container"], []);
        Add("verify", $"Verify the selected checkpoint, its archived bytes and optional reports. {Point}", ["--container"], PointOptions);
        Add("inspect-container-access", $"Summarize archived container permissions without printing identities. {Point}", ["--container"], PointOptions);
        Add("compare-container-access", $"Compare archived and target roles using explicit identity mappings. Read-only. {Point}",
            ["--container", "--target-container", "--identity-map"], [..PointOptions, "--verify-target-identities"]);
        Add("restore-container-access", $"Add explicitly approved, missing container grants. Does not replace or remove roles. {Point} {Preview}",
            ["--container", "--target-container", "--identity-map"], [..PointOptions, "--apply", "--confirm-plan"]);
        Add("list-file-versions", $"List historical versions backed up for a file. {Point}", ["--container", "--path"], PointOptions);
        Add("seal", "Create an independent full monthly archive. Select exactly one of --checkpoint or --at.",
            ["--container"], ["--checkpoint", "--at"]);
        Add("create-target", $"Create and activate an empty recovery container. {Preview}", ["--name", "--container-type-id"], ["--apply"]);
        Add("restore-container-properties", $"Restore supported container properties to an active target of the same type. {Point} {Preview}",
            ["--container", "--target-container"], [..PointOptions, "--apply"]);
        Add("restore-file-metadata", $"Reapply compatible fields to files verified by a completed restore. {Point} {Preview}",
            ["--container", "--target-container", "--restore-run"], [..PointOptions, "--apply"]);
        Add("restore-file-version", $"Recover one archived version as a new verified file without overwriting existing files. {Point} {Preview}",
            ["--container", "--target-container", "--path", "--version-id", "--into"], [..PointOptions, "--apply", "--resume"]);
        Add("restore", $"Restore current files and folders from a checkpoint. {Point} {Preview}",
            ["--container", "--target-container"], [..PointOptions, "--path", "--into", "--conflict", "--apply", "--resume"]);
        return root;

        void Add(string name, string description, string[] mandatory, string[] optional)
        {
            var command = new CliCommand(name, description);
            foreach (var parameter in mandatory.Concat(optional))
            {
                var details = Parameters[parameter];
                Option option = details.ValueName is null ? new Option<bool>(parameter) { Arity = ArgumentArity.Zero } :
                    new Option<string>(parameter) { HelpName = details.ValueName, Arity = ArgumentArity.ExactlyOne };
                option.Required = mandatory.Contains(parameter);
                option.Description = details.Description;
                command.Options.Add(option);
            }
            root.Subcommands.Add(command);
        }
    }
}
