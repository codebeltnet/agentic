using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// <see cref="CommandArguments"/> is the one command-line grammar of the distributed skill tools, vendored into each
/// skill from <c>skills/dotnet-nuget-update/scripts</c>. These cases pin the grammar the tools share, in process, so
/// the tools' own command-line tests only need to cover their options and exit codes.
/// </summary>
public sealed class CommandArgumentsTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string[] Values = ["projectpath", "include", "timeoutseconds", .. CommandArguments.ObservabilityValues];
    private static readonly string[] Switches = ["dryrun", .. CommandArguments.ObservabilitySwitches];

    [Theory]
    [InlineData("--project-path", "--dry-run")]
    [InlineData("-ProjectPath", "-DryRun")]
    [InlineData("--projectpath", "--DRY-RUN")]
    public void Parse_ShouldNormalizeTheSpellingOfOptionNames(string value, string flag)
    {
        var arguments = CommandArguments.Parse([value, "app.csproj", flag], Values, Switches);

        Assert.Equal("app.csproj", arguments.Single("projectpath"));
        Assert.True(arguments.Has("dryrun"));
    }

    [Fact]
    public void Parse_ShouldAcceptAnInlineValueAndAnAlias()
    {
        var arguments = CommandArguments.Parse(["--project-path=a=b.csproj", "-timeout", "30"], Values, Switches,
            aliases: new Dictionary<string, string> { ["timeout"] = "timeoutseconds" });

        Assert.Equal("a=b.csproj", arguments.Single("projectpath"));
        Assert.Equal(30, arguments.Number("timeoutseconds", 10, 1, 3600));
    }

    [Fact]
    public void Parse_ShouldKeepRepeatableValuesAndPositionalArgumentsInOrder()
    {
        var arguments = CommandArguments.Parse(["first", "--include", "a", "second", "--include", "b"], Values, Switches, positional: true, repeatable: ["include"]);

        Assert.Equal(["a", "b"], arguments.All("include"));
        Assert.Equal(["first", "second"], arguments.Positional);
        Assert.Empty(arguments.All("projectpath"));
    }

    [Theory]
    [InlineData("Unexpected positional argument 'loose'.", "loose")]
    [InlineData("Unknown option '--unknown'.", "--unknown")]
    [InlineData("Unknown option '--dry-run=true'.", "--dry-run=true")]
    [InlineData("--project-path needs a value.", "--project-path")]
    [InlineData("--projectpath was given more than once.", "--project-path", "a", "--project-path", "b")]
    public void Parse_ShouldRejectWhatTheToolDoesNotAccept(string message, params string[] input)
    {
        var exception = Assert.Throws<UsageException>(() => CommandArguments.Parse(input, Values, Switches));

        Assert.Equal(message, exception.Message);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("1", 1)]
    [InlineData("3600", 3600)]
    public void HeartbeatInterval_ShouldDefaultToTenSecondsWithinItsRange(string? seconds, int expected)
    {
        var arguments = CommandArguments.Parse(seconds is null ? [] : ["--heartbeat-seconds", seconds], Values, Switches);

        Assert.Equal(TimeSpan.FromSeconds(expected), arguments.HeartbeatInterval);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3601")]
    [InlineData("1.5")]
    [InlineData("ten")]
    public void HeartbeatInterval_ShouldRejectAValueOutsideItsRange(string seconds)
    {
        var arguments = CommandArguments.Parse(["--heartbeat-seconds", seconds], Values, Switches);

        var exception = Assert.Throws<UsageException>(() => arguments.HeartbeatInterval);
        Assert.Equal("--heartbeatseconds must be a whole number from 1 to 3600.", exception.Message);
    }

    [Theory]
    [InlineData]
    [InlineData("--project-path", "")]
    public void Required_ShouldRejectAMissingOrEmptyValue(params string[] input)
    {
        var arguments = CommandArguments.Parse(input, Values, Switches);

        Assert.Equal("Missing --projectpath.", Assert.Throws<UsageException>(() => arguments.Required("projectpath")).Message);
    }

    [Fact]
    public void ProgressTarget_ShouldReturnTheCheckedPathOrAUsageErrorForAnOverlap()
    {
        using var temp = new TempDirectory();
        var project = temp.File("app.csproj");
        File.WriteAllText(project, "<Project />");
        var progress = temp.File("progress.json");

        Assert.Null(CommandArguments.Parse([], Values, Switches).ProgressTarget(new ProgressGuardPath("--project-path", project)));
        Assert.Equal(progress, CommandArguments.Parse(["--progress-file", progress], Values, Switches).ProgressTarget(new ProgressGuardPath("--project-path", project)));

        var overlap = CommandArguments.Parse(["--progress-file", project], Values, Switches);
        var exception = Assert.Throws<UsageException>(() => overlap.ProgressTarget(new ProgressGuardPath("--project-path", project)));
        Assert.EndsWith("Choose a separate --progress-file path; nothing was written.", exception.Message, StringComparison.Ordinal);
        Assert.Equal("<Project />", File.ReadAllText(project));
    }
}
