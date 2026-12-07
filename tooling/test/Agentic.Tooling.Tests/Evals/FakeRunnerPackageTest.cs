using System.Text.Json.Nodes;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Black-box test of the package-local <c>fake/runner.ps1</c> entry point: in a prepared package it starts the shipped
/// <c>cli/eval-runner.dll</c> instead of building <c>eval-runner.cs</c>.
/// </summary>
public sealed class FakeRunnerPackageTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Describe_ShouldStartTheShippedAssemblyWithoutTheSource()
    {
        var ct = TestContext.Current.CancellationToken;
        var assembly = await BuiltSkillApp.GetAsync("scripts/eval-runners/eval-runner.cs");
        using var temp = new TempDirectory();
        var tools = temp.File("eval-runners");
        Directory.CreateDirectory(Path.Combine(tools, "fake"));
        Directory.CreateDirectory(Path.Combine(tools, "cli"));
        File.Copy(SkillScript.Path("scripts/eval-runners/fake/runner.ps1"), Path.Combine(tools, "fake", "runner.ps1"));
        File.Copy(assembly, Path.Combine(tools, "cli", "eval-runner.dll"));
        File.Copy(Path.ChangeExtension(assembly, ".runtimeconfig.json"), Path.Combine(tools, "cli", "eval-runner.runtimeconfig.json"));

        // No eval-runner.cs sits beside the runner, so the file-based fallback cannot be what answers.
        var described = await SkillScript.RunAsync(
            "pwsh",
            ["-NoProfile", "-NonInteractive", "-File", Path.Combine(tools, "fake", "runner.ps1"), "describe"],
            tools,
            null,
            ct);

        Assert.True(described.ExitCode == 0, described.Stderr);
        Assert.Equal("fake", JsonNode.Parse(described.Stdout)!["name"]!.GetValue<string>());
    }
}
