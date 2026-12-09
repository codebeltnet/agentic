using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The one implementation of the rule that validate-local and prepare-evals apply to their output: inside the
/// repository only under <c>.bot/</c>, and there only while git ignores it.
/// </summary>
public sealed class ScratchLocationTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("../elsewhere", nameof(ScratchVerdict.Allowed))]
    [InlineData("validation-output", nameof(ScratchVerdict.OutsideBot))]
    [InlineData(".bot-other/out", nameof(ScratchVerdict.OutsideBot))]
    [InlineData(".bot/out", nameof(ScratchVerdict.Allowed))]
    public async Task CheckAsync_ShouldPlaceOutputOutsideTheRepositoryOrUnderBotWithoutAGitCheckout(string relative, string expected)
    {
        using var temp = new TempDirectory();
        var repository = Directory.CreateDirectory(temp.File("repo")).FullName;

        var verdict = await ScratchLocation.CheckAsync(repository, Path.GetFullPath(Path.Combine(repository, relative)), TestContext.Current.CancellationToken);

        Assert.Equal(expected, verdict.ToString());
    }

    [Theory]
    [InlineData(".bot/*\n", nameof(ScratchVerdict.Allowed))]
    [InlineData("", nameof(ScratchVerdict.NotIgnored))]
    public async Task CheckAsync_ShouldAllowBotOnlyWhileGitIgnoresIt(string gitignore, string expected)
    {
        using var temp = new TempDirectory();
        var repository = Directory.CreateDirectory(temp.File("repo")).FullName;
        Assert.Equal(0, (await SkillScript.RunAsync("git", ["init", "--quiet"], repository, null, TestContext.Current.CancellationToken)).ExitCode);
        File.WriteAllText(Path.Combine(repository, ".gitignore"), gitignore);

        var verdict = await ScratchLocation.CheckAsync(repository, Path.Combine(repository, ".bot", "out"), TestContext.Current.CancellationToken);

        Assert.Equal(expected, verdict.ToString());
    }

    [Fact]
    public async Task CheckAsync_ShouldRefuseBotWhenGitCannotConfirmTheIgnoreRule()
    {
        using var temp = new TempDirectory();
        var repository = Directory.CreateDirectory(temp.File("repo")).FullName;
        File.WriteAllText(Path.Combine(repository, ".git"), "gitdir: does-not-exist\n");

        var verdict = await ScratchLocation.CheckAsync(repository, Path.Combine(repository, ".bot", "out"), TestContext.Current.CancellationToken);

        Assert.Equal(ScratchVerdict.NotIgnored, verdict);
    }
}
