using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.CommandLine;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>The command line of <c>agentic</c> itself: discovery, help and usage errors, run through the built tool.</summary>
public sealed class RootCommandTest(ITestOutputHelper output) : Test(output)
{
    public static TheoryData<string> Commands => [.. CommandCatalog.All.Select(command => command.Name)];

    /// <summary>
    /// Command lines no version knows, for every capability and for the subcommands that write. A skill repeats
    /// a rejected command after it refreshed the CLI, so a rejection must come before any work.
    /// </summary>
    public static TheoryData<string> Unknown =>
    [
        .. CommandCatalog.All.Select(command => $"{command.Name} --bogus"),
        "validate-commit summary --line x --bogus",
        "inspect-branch scope --bogus",
        "inspect-branch diff --range a..b --bogus",
        "git-remote-pr execute --plan-file plan.json --approval-id APR-1 --bogus",
        "git-remote-protect apply --plan-file plan.json --approval-id APR-1 --bogus",
        "git-remote-deliver retry --pull-request 7 --expected-head x --job 1 --bogus",
        "git-remote-deliver reply --pull-request 7 --expected-head x --thread t --last-comment 1 --body-file b --bogus",
        "git-remote-deliver resolve --pull-request 7 --expected-head x --thread t --last-comment 1 --bogus",
        "nuget-update apply . --updates [] --bogus",
        "nuget-update update . --yolo --bogus",
        "repair-roslyn-multiproject-artifacts --path . --apply --bogus",
        "restore-missing-shared-assets --skill-root . --bogus",
        "digest --repo-url https://example.invalid/a/b --output-root out --bogus",
        "docfx --generate-run-actions --bogus",
        "docfx-agents --write --bogus",
        "segregate-assets verify --run-publish --bogus",
        "sample-tools replace-region --path a.cs --start 0 --bogus",
        "remote-test run --bogus",
        "skill-evaluations run --skill x --bogus",
        "collect-release-evidence collect a/b v1 v2 --output out.json --bogus",
        "git-remote-pr bogus",
        "inspect-branch bogus",
        "git-remote-protect bogus",
        "git-remote-deliver bogus",
        "nuget-update bogus",
        "skill-evaluations bogus",
        "worktree-state bogus",
    ];

    [Fact]
    public void Help_ShouldListEveryCommandWithItsSummary()
    {
        var help = RootCommand.Help("1.2.3", "dnx tool --");

        Assert.All(CommandCatalog.All, command =>
        {
            Assert.Matches($@"(?m)^  {command.Name}\s+{System.Text.RegularExpressions.Regex.Escape(command.Summary)}\r?$", help);
            Assert.NotEmpty(command.Examples);
            Assert.All(command.Examples, example => Assert.StartsWith(command.Name, example, StringComparison.Ordinal));
        });
        Assert.Equal(CommandCatalog.All.Count, CommandCatalog.All.Select(command => command.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("1.2.3", help, StringComparison.Ordinal);
        Assert.Contains("dnx tool -- update --check", help, StringComparison.Ordinal);
        Assert.Contains("dnx tool -- doctor", help, StringComparison.Ordinal);
        Assert.All(help.Split('\n'), line => Assert.True(line.TrimEnd('\r').Length <= 120, line));
    }

    [Theory]
    [InlineData("valdate-commit", "validate-commit")]
    [InlineData("docfx-agent", "docfx-agents")]
    [InlineData("doctr", "doctor")]
    [InlineData("summary", null)]
    public void Closest_ShouldSuggestOnlyAnUnambiguousNearMiss(string typed, string? expected) =>
        Assert.Equal(expected, CommandCatalog.Closest(typed)?.Name);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RootHelp_ShouldBeTheSameOnStdoutForEverySpelling()
    {
        using var temp = new TempDirectory();
        var runs = await Task.WhenAll(new[] { "", "--help", "-h", "help" }.Select(line => RunAsync(temp.Path, line)));

        Assert.All(runs, run => Assert.Equal((0, runs[0].Stdout, string.Empty), (run.ExitCode, run.Stdout, run.Stderr)));
        Assert.Contains("validate-commit", runs[0].Stdout, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Version_ShouldPrintTheBareValueForScriptsAndDetailsForPeople()
    {
        using var temp = new TempDirectory();
        var bare = await RunAsync(temp.Path, "--version");
        var readable = await RunAsync(temp.Path, "version");

        Assert.Equal(System.Diagnostics.FileVersionInfo.GetVersionInfo(AgenticCli.Assembly).ProductVersion, bare.Stdout.TrimEnd('\r', '\n'));
        Assert.Equal((0, string.Empty), (bare.ExitCode, bare.Stderr));
        Assert.Equal(0, readable.ExitCode);
        Assert.Contains(bare.Stdout.Trim(), readable.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("valdate-commit --subject x", "'valdate-commit'", "'validate-commit'")]
    [InlineData("frobnicate", "'frobnicate'", "update --check")]
    [InlineData("help frobnicate", "'frobnicate'", "update --check")]
    [InlineData("--yes validate-commit", "'--yes'", "before the '--' separator")]
    public async Task UnknownCommand_ShouldNameItAndSuggestTheNextStep(string line, string offender, string next)
    {
        using var temp = new TempDirectory();
        var run = await RunAsync(temp.Path, line);

        Assert.Equal((2, string.Empty), (run.ExitCode, run.Stdout));
        Assert.Contains(offender, run.Stderr, StringComparison.Ordinal);
        Assert.Contains(next, run.Stderr, StringComparison.Ordinal);
        Assert.Contains("capabilities: check-benchmark-requirements, ", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Commands))]
    public async Task CommandHelp_ShouldExplainTheCommandWithoutRunningIt(string name)
    {
        using var temp = new TempDirectory();
        var run = await RunAsync(temp.Path, $"{name} --help");

        Assert.Equal(0, run.ExitCode);
        var command = CommandCatalog.Find(name)!;
        var help = run.Stdout + run.Stderr;
        Assert.Contains(command.Summary, help, StringComparison.Ordinal);
        Assert.Contains(command.Examples[0], help, StringComparison.Ordinal);
        Assert.Contains("exit", help, StringComparison.OrdinalIgnoreCase);
        Assert.All(command.Examples.SelectMany(example => example.Split(' ')).Where(word => word.StartsWith("--", StringComparison.Ordinal)),
            option => Assert.True(System.Text.RegularExpressions.Regex.Count(help, System.Text.RegularExpressions.Regex.Escape(option) + @"\b") > command.Examples.Count(example => example.Split(' ').Contains(option)), $"{name} documents no {option}."));
        Assert.DoesNotContain("[START]", help, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Directory_ShouldRunTheCommandAsIfStartedThere()
    {
        using var temp = new TempDirectory();
        var repository = Directory.CreateDirectory(temp.File("my repository")).FullName;
        Directory.CreateDirectory(Path.Combine(repository, ".github", "workflows"));

        var there = await RunAsync(repository, "doctor --json --offline");
        File.WriteAllText(Path.Combine(repository, "dotnet-tools.json"), """{ "version": 1, "isRoot": true, "tools": { "codebelt.agentic.cli": { "version": "0.1.0", "commands": ["agentic"] } } }""");
        var absolute = await RunAsync(temp.Path, ["--directory", repository, "doctor", "--json", "--offline"]);
        var relative = await RunAsync(temp.Path, ["--directory", "my repository", "doctor", "--json", "--offline"]);

        Assert.Null(System.Text.Json.Nodes.JsonNode.Parse(there.Stdout)!["pin"]);
        Assert.All([absolute, relative], run => Assert.Equal("0.1.0", System.Text.Json.Nodes.JsonNode.Parse(run.Stdout)!["pin"]!["version"]!.GetValue<string>()));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("--directory")]
    [InlineData("--directory missing doctor")]
    public async Task Directory_ShouldRejectWhatIsNoDirectoryBeforeAnyWork(string line)
    {
        using var temp = new TempDirectory();
        var run = await RunAsync(temp.Path, line);

        Assert.Equal((2, string.Empty), (run.ExitCode, run.Stdout));
        Assert.Contains("--directory", run.Stderr, StringComparison.Ordinal);
        // "Unknown option" would tell a skill that the CLI is too old.
        Assert.DoesNotContain("Unknown", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Directory_ShouldRejectADirectoryThatThisAccountMayNotEnter()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.UserName == "root", "No directory is closed to root.");
        using var temp = new TempDirectory();
        var closed = Directory.CreateDirectory(temp.File("closed")).FullName;
        await SetAccessAsync(isOpen: false);
        try
        {
            var run = await RunAsync(temp.Path, ["--directory", closed, "--version"]);

            Assert.Equal((2, string.Empty), (run.ExitCode, run.Stdout));
            Assert.Contains("--directory needs", run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("   at ", run.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            await SetAccessAsync(isOpen: true);
        }

        async Task SetAccessAsync(bool isOpen)
        {
            // S-1-1-0 is Everyone; its name depends on the language of Windows.
            var command = OperatingSystem.IsWindows()
                ? new ChildProcessRequest("icacls", isOpen ? [closed, "/remove:d", "*S-1-1-0"] : [closed, "/deny", "*S-1-1-0:(RX)"], temp.Path)
                : new ChildProcessRequest("chmod", [isOpen ? "700" : "000", closed], temp.Path);
            Assert.Equal(0, (await ChildProcess.RunAsync(command, (_, _) => { }, onStarted: null, TestContext.Current.CancellationToken)).ExitCode);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CommandHelp_ShouldBeTheSameForEverySpelling()
    {
        using var temp = new TempDirectory();
        var runs = await Task.WhenAll(new[] { "nuget-tp --help", "nuget-tp -h", "help nuget-tp", "nuget-tp anything --help" }.Select(line => RunAsync(temp.Path, line)));

        Assert.All(runs, run => Assert.Equal((0, runs[0].Stdout, runs[0].Stderr), (run.ExitCode, run.Stdout, run.Stderr)));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Unknown))]
    public async Task UnknownArgument_ShouldBeRejectedByNameBeforeAnyWork(string line)
    {
        using var temp = new TempDirectory();
        var run = await RunAsync(temp.Path, line);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("bogus", run.Stderr, StringComparison.Ordinal);
        Assert.Matches("(?i)usage|--help|exit codes|" + line.Split(' ')[0] + " ", run.Stderr);
        Assert.DoesNotContain("[START]", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    private static Task<(int? ExitCode, string Stdout, string Stderr)> RunAsync(string directory, string line) =>
        RunAsync(directory, line.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static async Task<(int? ExitCode, string Stdout, string Stderr)> RunAsync(string directory, string[] arguments)
    {
        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", [AgenticCli.Assembly, .. arguments], directory, Timeout: TimeSpan.FromMinutes(1)),
            (text, isStderr) =>
            {
                var target = isStderr ? stderr : stdout;
                lock (target) target.AppendLine(text);
            },
            onStarted: null,
            TestContext.Current.CancellationToken);
        return (outcome.ExitCode, stdout.ToString(), stderr.ToString());
    }
}
