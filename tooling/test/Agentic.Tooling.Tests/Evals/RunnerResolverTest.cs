using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// In-process tests of <see cref="RunnerResolver"/>, the package-local runner resolution that preparation runs and
/// <c>eval-runner resolve</c> exposes.
/// </summary>
public sealed class RunnerResolverTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void Resolve_ShouldReturnTheSelectedRunnerScriptRelativeToTheToolsDirectory()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.File("fake-cli"));
        File.WriteAllText(Path.Combine(temp.File("fake-cli"), "runner.ps1"), "# fixture");

        var resolution = RunnerResolver.Resolve("fake-cli", temp.Path);

        Assert.Equal(EvalSchemas.RunnerResolution, resolution["schema"]!.GetValue<string>());
        Assert.Equal(EvalSchemas.Protocol, resolution["protocol_version"]!.GetValue<string>());
        Assert.Equal("fake-cli", resolution["runner"]!.GetValue<string>());
        Assert.Equal("fake-cli/runner.ps1", resolution["path"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("-fake")]
    [InlineData("../fake")]
    [InlineData("fake/../codex")]
    [InlineData("fake\\x")]
    [InlineData("fake runner")]
    [InlineData("fake\n")]
    public void Resolve_ShouldRefuseAnUnsafeRunnerName(string runner)
    {
        using var temp = new TempDirectory();

        var failure = Assert.Throws<InvalidOperationException>(() => RunnerResolver.Resolve(runner, temp.Path));

        Assert.Contains("is not a safe package-local runner name", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_ShouldRefuseARunnerThatThePackageDoesNotCarry()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.File("codex"));

        var failure = Assert.Throws<InvalidOperationException>(() => RunnerResolver.Resolve("codex", temp.Path));

        Assert.Equal("Selected Eval Runner 'codex' is unavailable in this package.", failure.Message);
    }
}
