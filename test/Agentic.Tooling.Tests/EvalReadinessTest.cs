using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Text.Json;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

[Trait("Category", "Integration")]
public sealed class EvalReadinessTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void Run_ShouldRunEveryProbeInOrder()
    {
        using var run = new TempDirectory();
        var observations = Run(run, 85000, Probe("version", ["pwsh", "-NoProfile", "--version"], "^PowerShell 7\\."));

        Assert.All(observations, o => Assert.True("ready" == (string)o["status"]!, (string)o["diagnostic"]!));
        Assert.All(observations, o => Assert.Equal(0, o["exit_code"]));
        Assert.Equal(["isolated-shell-environment", "executable:pwsh", "version"], observations.Select(o => (string)o["id"]!));
    }

    [Fact]
    public void Run_ShouldStopTheProbeAtItsDeadline()
    {
        using var run = new TempDirectory();
        var clock = Stopwatch.StartNew();
        var observations = Run(run, 85000,
            Probe("slow", ["pwsh", "-NoProfile", "-Command", "Start-Sleep -Seconds 120"], timeoutMs: 2000),
            Probe("later", ["pwsh", "--version"]));

        var last = observations[^1];
        Assert.Equal("slow", last["id"]);
        Assert.Null(last["exit_code"]);
        Assert.Equal("infrastructure_blocked", last["status"]);
        Assert.StartsWith("Probe exceeded its deadline of 2000 ms.", (string)last["diagnostic"]!, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"the process tree was stopped ({clock.Elapsed})");
    }

    [Fact]
    public void Run_ShouldNotStartAProbeAfterTheSharedDeadline()
    {
        using var run = new TempDirectory();
        var observation = Assert.Single(Run(run, 0));

        Assert.Equal("The readiness deadline expired before this probe could start.", observation["diagnostic"]);
    }

    [Fact]
    public void Run_ShouldReportAProbeThatCannotStart()
    {
        using var run = new TempDirectory();
        var observation = Assert.Single(EvalReadiness.Run(Contract(), run.Path, run.Path, run.Path, new Hashtable(), new Hashtable(), run.File("missing.exe"), [], 5000));

        Assert.Null(observation["exit_code"]);
        Assert.Equal("infrastructure_blocked", observation["status"]);
    }

    [Fact]
    public void FindStagedFailure_ShouldRejectModifiedAndUndeclaredFiles()
    {
        using var run = new TempDirectory();
        var helper = Directory.CreateDirectory(run.File("dependencies/helper")).FullName;
        File.WriteAllText(Path.Combine(helper, "SKILL.md"), "original");
        var contract = JsonSerializer.Serialize(new
        {
            candidateSkillName = "candidate",
            prerequisites = new { skills = new[] { new { path = "dependencies/helper", sha256 = EvalReadiness.HashTree(helper, []) } } },
        });
        Assert.Null(EvalReadiness.FindStagedFailure(run.Path, run.Path, false, null, contract));

        Directory.CreateDirectory(run.File("dependencies/extra"));
        Assert.Equal("Undeclared staged dependency 'extra'.", EvalReadiness.FindStagedFailure(run.Path, run.Path, false, null, contract)["diagnostic"]);

        Directory.Delete(run.File("dependencies/extra"));
        File.WriteAllText(Path.Combine(helper, "SKILL.md"), "modified");
        Assert.Equal("Staged skill prerequisite hash mismatch: dependencies/helper", EvalReadiness.FindStagedFailure(run.Path, run.Path, false, null, contract)["diagnostic"]);
    }

    [Fact]
    public void FindStagedFailure_ShouldRejectAFileInPlaceOfTheDependencyDirectory()
    {
        using var run = new TempDirectory();
        File.WriteAllText(run.File("dependencies"), "not a directory");

        Assert.Equal("Undeclared staged dependency 'dependencies'.", EvalReadiness.FindStagedFailure(run.Path, run.Path, false, null, Contract())["diagnostic"]);
    }

    [Fact]
    public void FindStagedFailure_ShouldVerifyTheFixtureWithoutGitState()
    {
        using var run = new TempDirectory();
        File.WriteAllText(run.File("a.txt"), "a");
        var hash = EvalReadiness.HashTree(run.Path, []);
        Directory.CreateDirectory(run.File(".git"));
        File.WriteAllText(run.File(".git/HEAD"), "ref");

        Assert.Null(EvalReadiness.FindStagedFailure(run.Path, run.Path, true, hash, Contract()));
        File.WriteAllText(run.File("a.txt"), "b");
        Assert.Equal("Staged repository fixture hash mismatch: repo/", EvalReadiness.FindStagedFailure(run.Path, run.Path, true, hash, Contract())["diagnostic"]);
    }

    [Theory]
    [InlineData("""{"executables":["claude.cmd"]}""")]
    [InlineData("""{"executables":["../tool"]}""")]
    [InlineData("""{"executables":["dotnet"],"probes":[{"id":"a","command":["git"]}]}""")]
    [InlineData("""{"executables":["git"],"probes":[{"id":"a","command":["git"]},{"id":"A","command":["git"]}]}""")]
    [InlineData("""{"executables":["git"],"probes":[{"id":"a","command":["git"],"timeoutMs":90001}]}""")]
    public void AssertDeclarations_ShouldRejectInvalidDeclarations(string requirements) =>
        Assert.Throws<InvalidOperationException>(() => EvalReadiness.AssertDeclarations(requirements));

    private static object Probe(string id, string[] command, string outputPattern = "", int timeoutMs = 30000) => new { id, command, outputPattern, timeoutMs };

    private static string Contract(params object[] probes) =>
        JsonSerializer.Serialize(new { candidateSkillName = "candidate", prerequisites = new { executables = new[] { "pwsh" }, probes } });

    private static List<OrderedDictionary> Run(TempDirectory run, int budgetMs, params object[] probes)
    {
        var shell = ExecutableResolver.Resolve("pwsh");
        var environment = new Hashtable
        {
            ["PATH"] = Path.GetDirectoryName(shell),
            ["HOME"] = run.Path,
            ["USERPROFILE"] = run.Path,
            ["TEMP"] = run.Path,
            ["TMP"] = run.Path,
            ["TMPDIR"] = run.Path,
            ["NUGET_PACKAGES"] = run.Path + Path.DirectorySeparatorChar,
        };
        if (OperatingSystem.IsWindows())
        {
            environment["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
            environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }

        return EvalReadiness.Run(Contract(probes), run.Path, run.Path, run.Path, environment, environment, shell, [], budgetMs);
    }
}
