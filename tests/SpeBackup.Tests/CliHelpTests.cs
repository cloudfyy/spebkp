using System.Text.RegularExpressions;
using SpeBackup;
using Xunit;

namespace SpeBackup.Tests;

public sealed class CliHelpTests
{
    [Fact]
    public void Root_help_shows_how_to_discover_command_parameters()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliHelp.WriteInformation([], output, error));
        Assert.Contains("SpeBackup help COMMAND", Flatten(output.ToString()));
        Assert.Contains("restore-file-version", output.ToString());
        Assert.Contains("--version", output.ToString());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("backup", "--capture-file-versions", "Archive previous file versions", false)]
    [InlineData("restore-file-version", "--version-id", "Historical version ID", true)]
    [InlineData("compare-container-access", "--identity-map", "private JSON user mapping file", false)]
    public void Command_help_describes_its_parameters_and_only_offers_apply_for_write_commands(
        string command, string option, string description, bool canApply)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliHelp.WriteInformation([command, "--help"], output, error));
        var text = Flatten(output.ToString());
        Assert.Contains(option, text);
        Assert.Contains(description, text);
        Assert.Equal(canApply, text.Contains("--apply", StringComparison.Ordinal));
        Assert.Empty(error.ToString());
    }

    [Fact]
    public void Help_command_supports_a_command_name_and_reports_unknown_commands()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliHelp.WriteInformation(["help", "restore"], output, error));
        Assert.Contains("Requires --apply", Flatten(output.ToString()));
        Assert.Equal(1, CliHelp.WriteInformation(["help", "unknown"], output, error));
        Assert.Contains("Unknown command", error.ToString());
    }

    [Fact]
    public void Informational_options_do_not_change_operation_syntax()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] restore = ["restore", "--container", "b!source", "--checkpoint", "latest", "--target-container", "b!target"];
        Assert.Null(CliHelp.WriteInformation(restore, output, error));
        Assert.False(Command.Parse(restore).Apply);
        Assert.Throws<ToolException>(() => Command.Parse([..restore, "--apply", "--apply"]));
        Assert.Throws<ToolException>(() => Command.Parse([..restore, "--apply=true"]));
        Assert.Throws<ToolException>(() => Command.Parse([..restore, "@request.txt"]));
        Assert.Empty(output.ToString());
        Assert.Empty(error.ToString());
    }

    private static string Flatten(string text) => Regex.Replace(text, @"\s+", " ");
}
