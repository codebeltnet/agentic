using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Black-box test of a package-local native runner: the package resolves it to the shipped <c>cli/eval-runner.dll</c>,
/// which answers without <c>eval-runner.cs</c> or PowerShell.
/// </summary>
[Trait("Category", "Integration")]
public sealed class FakeRunnerPackageTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Describe_ShouldStartTheShippedAssemblyWithoutTheSource()
    {
        var ct = TestContext.Current.CancellationToken;
        var assembly = await BuiltSkillApp.GetAsync("tooling/eval-runners/eval-runner.cs");
        using var temp = new TempDirectory();
        var tools = temp.File("eval-runners");
        Directory.CreateDirectory(Path.Combine(tools, "cli"));
        File.Copy(assembly, Path.Combine(tools, "cli", "eval-runner.dll"));
        File.Copy(Path.ChangeExtension(assembly, ".runtimeconfig.json"), Path.Combine(tools, "cli", "eval-runner.runtimeconfig.json"));
        var resolution = RunnerResolver.Resolve("fake", tools);

        var described = await SkillScript.RunAsync(
            DotnetHost.Resolve(),
            [Path.Combine(tools, resolution["path"]!.GetValue<string>()), "runner", "fake", "describe"],
            tools,
            null,
            ct);

        Assert.True(described.ExitCode == 0, described.Stderr);
        Assert.Equal("fake", JsonNode.Parse(described.Stdout)!["name"]!.GetValue<string>());
    }
}
