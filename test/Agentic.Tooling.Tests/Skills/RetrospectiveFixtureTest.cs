using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The Git history eval fixture of <c>dotnet-test-retrospective</c>. The workers create it with the commands of <c>fixture.md</c>, and
/// the specifications name its commits, so both must keep working when the history is regenerated.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class RetrospectiveFixtureTest(ITestOutputHelper output) : Test(output)
{
    private const string Evals = "skills/dotnet-test-retrospective/evals/";

    [Fact]
    public async Task Setup_ShouldCreateEveryCommitThatTheSpecificationsName()
    {
        using var fixture = new TempDirectory();
        var repository = await SetUpAsync(fixture);
        var specifications = new[] { "evals.json", "files/fixture.md", "files/pull-request-7.json", "files/batcher-retrospective.md" }
            .Select(name => File.ReadAllText(SkillScript.Path(Evals + name)));
        var named = specifications.SelectMany(text => CommitId().Matches(text)).Select(match => match.Value).Distinct().ToArray();

        Assert.NotEmpty(named);
        foreach (var id in named)
        {
            Assert.Equal("commit", await GitAsync(repository, "cat-file", "-t", id));
        }

        Assert.Equal("main", await GitAsync(repository, "branch", "--show-current"));
        Assert.Empty(await GitAsync(repository, "status", "--porcelain"));
    }

    [Fact]
    public async Task Setup_ShouldStageTheCorrectionAndLeaveTheNoteUntracked_WhenWorkIsUncommitted()
    {
        using var fixture = new TempDirectory();
        var repository = await SetUpAsync(fixture, "local-change.patch");

        Assert.Equal("M  src/Acme.Tools/Interval.cs\n?? notes.txt", await GitAsync(repository, "status", "--porcelain"));
    }

    [Fact]
    public async Task Setup_ShouldCompareTheCorrectionWithItsParent_WhenTheDispatcherBranchIsCheckedOut()
    {
        using var fixture = new TempDirectory();
        var repository = await SetUpAsync(fixture, "feature/dispatcher");

        Assert.Equal("feature/dispatcher", await GitAsync(repository, "branch", "--show-current"));
        Assert.Equal("Fix bugs in Dispatcher", await GitAsync(repository, "log", "--format=%s", "main..HEAD"));
        Assert.Equal(await GitAsync(repository, "rev-parse", "HEAD^"), await GitAsync(repository, "rev-parse", "main"));
    }

    /// <summary>Runs the first block of commands in <c>fixture.md</c>, and the one that mentions <paramref name="variant"/>.</summary>
    private static async Task<string> SetUpAsync(TempDirectory fixture, string? variant = null)
    {
        foreach (var file in Directory.EnumerateFiles(SkillScript.Path(Evals + "files")))
        {
            File.Copy(file, fixture.File(Path.GetFileName(file)));
        }

        var blocks = ShellBlock().Matches(await File.ReadAllTextAsync(fixture.File("fixture.md"), TestContext.Current.CancellationToken))
            .Select(match => match.Groups["commands"].Value.ReplaceLineEndings("\n")).ToArray();
        var selected = variant is null ? blocks[..1] : [blocks[0], Assert.Single(blocks, block => block.Contains(variant, StringComparison.Ordinal))];
        await File.WriteAllTextAsync(fixture.File("setup.sh"), string.Concat(selected), TestContext.Current.CancellationToken);

        // Git runs an alias that starts with "!" in its own POSIX shell, which it brings along on Windows.
        await GitAsync(fixture.Path, "-c", "alias.setup=!sh -e setup.sh", "setup");
        return fixture.File("acme");
    }

    private static async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var result = await SkillScript.RunAsync("git", arguments, directory, null, TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return result.Stdout.ReplaceLineEndings("\n").TrimEnd('\n');
    }

    [GeneratedRegex(@"\b(?=[a-f]*[0-9])[0-9a-f]{7,40}\b", RegexOptions.CultureInvariant)]
    private static partial Regex CommitId();

    [GeneratedRegex(@"```shell\r?\n(?<commands>.*?)```", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ShellBlock();
}
