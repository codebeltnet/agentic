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
    public void Resolve_ShouldRefuseAScriptAdapterThatNoNativeRunnerHosts()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.File("cli"));
        File.WriteAllText(temp.File(NativeEvalRunners.CliRelativePath), "fixture");
        Directory.CreateDirectory(temp.File("fake-cli"));
        File.WriteAllText(Path.Combine(temp.File("fake-cli"), "runner.ps1"), "# fixture");

        var failure = Assert.Throws<InvalidOperationException>(() => RunnerResolver.Resolve("fake-cli", temp.Path));

        Assert.Contains("is unavailable in this package", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_ShouldReturnTheShippedCliForANativeRunner()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.File("cli"));
        File.WriteAllText(temp.File(NativeEvalRunners.CliRelativePath), "fixture");

        var resolution = RunnerResolver.Resolve("fake", temp.Path);

        Assert.Equal(NativeEvalRunners.CliRelativePath, resolution["path"]!.GetValue<string>());
        Assert.Equal(RunnerResolver.NativeEntrypoint, resolution["entrypoint"]!.GetValue<string>());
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
