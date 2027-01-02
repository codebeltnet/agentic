using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.InspectBranchFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The diff evidence of a branch: what a path, a range of lines and the whole comparison contain.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InspectBranchDiffTest(ITestOutputHelper output) : Test(output)
{
    /// <summary>Renames, copies, type changes and binary files, with names that need quoting and a configuration that changes what <c>git diff</c> prints.</summary>
    [Fact]
    public async Task RenamesAndCopies_ShouldKeepTheirSourceWhenOnePathIsRead()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null,
        [
            new("docs/old name.md", Lines("moved", 40)), new("source.txt", Lines("copied", 40)), new("link", "a regular file\n"), new("z.txt", "last\n"),
        ]);
        git.Commit(Feature, root,
        [
            new("docs/old name.md", null), new("docs/new name æ.md", Lines("moved", 40) + "one more\n"),
            new("source.txt", Lines("copied", 40) + "changed\n"), new("copy of source.txt", Lines("copied", 40)),
            new("link", "z.txt", "120000"), new("logo.png", "\0\u0001binary"), new("z.txt", "diff --git a/x b/x\n"),
        ]);
        await git.ImportAsync();
        foreach (var (key, value) in new[] { ("diff.noprefix", "true"), ("diff.renames", "false"), ("diff.external", "false"), ("diff.relative", "true"), ("color.ui", "always") })
        {
            await git.GitAsync("config", key, value);
        }

        var (scope, rows) = await git.InspectAsync();
        Assert.Equal(6, rows.Length);
        Assert.Contains("C100 | source.txt | copy of source.txt", rows);
        Assert.Contains(rows, row => row.StartsWith('R') && row.EndsWith("| docs/old name.md | docs/new name æ.md", StringComparison.Ordinal));
        Assert.Contains("T | link", rows);

        var moved = await git.PatchAsync(scope, "docs/new name æ.md");
        Assert.Contains("rename from docs/old name.md\nrename to docs/new name æ.md\n", moved, StringComparison.Ordinal);
        Assert.Contains("+one more", moved, StringComparison.Ordinal);
        Assert.DoesNotContain("+moved line 1\n", moved, StringComparison.Ordinal);
        Assert.Equal(moved, await git.PatchAsync(scope, "docs/old name.md"));
        Assert.Contains("copy from source.txt", await git.PatchAsync(scope, "copy of source.txt"), StringComparison.Ordinal);
        Assert.DoesNotContain("copy from", await git.PatchAsync(scope, "source.txt"), StringComparison.Ordinal);
        Assert.Equal(2, (await git.PatchAsync(scope, "link")).Split("diff --git a/link b/link\n").Length - 1);
        Assert.Contains("Binary files", await git.PatchAsync(scope, "logo.png"), StringComparison.Ordinal);
        Assert.Contains("+diff --git a/x b/x", await git.PatchAsync(scope, "z.txt"), StringComparison.Ordinal);

        // A directory also covers what was moved out of it.
        await Assert.ThrowsAsync<Codebelt.Agentic.Cli.BranchInspection.ComparisonException>(() => git.PatchAsync(scope, "doc"));
        Assert.Equal(moved, await git.PatchAsync(scope, "docs"));
        Assert.Equal(moved, await git.PatchAsync(scope, "docs/"));

        // Reading every path alone yields exactly the whole diff.
        var inventory = await git.Reader().ReadInventoryAsync(scope);
        var pieces = new List<string>();
        foreach (var file in inventory) pieces.Add(await git.PatchAsync(scope, file.Path));
        Assert.Equal(await git.PatchAsync(scope), string.Concat(pieces));
    }

    [Fact]
    public async Task LargeDeletion_ShouldBeReportedWhileRevertedWorkIsNot()
    {
        using var git = new InspectBranchFixture();
        string[] legacy = [.. Enumerable.Range(1, 60).Select(index => $"legacy/Old{index:00}.cs")];
        var root = git.Commit(OriginMain, null, [new("keep.txt", "keep\n"), .. legacy.Select(path => new Change(path, Lines(path, 50)))]);
        var removed = git.Commit(Feature, root, [.. legacy.Select(path => new Change(path, null))]);
        var trial = git.Commit(Feature, removed, [new("trial.txt", "trial\n"), new("keep.txt", "changed\n")]);
        git.Commit(Feature, trial, [new("trial.txt", null), new("keep.txt", "keep\n")]);
        await git.ImportAsync();

        var (scope, rows) = await git.InspectAsync();

        Assert.Equal(legacy.Select(path => $"D | {path}"), rows);
        Assert.Equal(3000, (await git.Reader().ReadInventoryAsync(scope)).Sum(file => file.Deletions));
        Assert.Equal("60 files changed, 3000 deletions(-)", (await git.GitAsync("diff", "--shortstat", scope.From, scope.To)).Trim());
    }

    [Fact]
    public async Task Diff_ShouldReturnWholeLinesInRangesAndAcceptOnlyCommitIds()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        git.Commit(Feature, root, [new("b.txt", Lines("b", 30)), new("c.txt", "no newline")]);
        await git.ImportAsync();
        var scope = await git.ResolveAsync();
        string[] comparison = ["diff", "--range", $"{scope.From}..{scope.To}"];

        var whole = await git.RunAsync(git.Directory, comparison);
        var first = await git.RunAsync(git.Directory, [.. comparison, "--line-count", "20"]);
        var rest = await git.RunAsync(git.Directory, [.. comparison, "--start-line", "21"]);
        Assert.Equal(whole.Stdout, first.Stdout + rest.Stdout);
        Assert.Contains("continue with --start-line 21", first.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("continue with", rest.Stderr, StringComparison.Ordinal);

        var moving = await git.RunAsync(git.Directory, "diff", "--range", "origin/main..HEAD");
        Assert.Equal((2, string.Empty), (moving.ExitCode, moving.Stdout));
        Assert.Contains("can move", moving.Stderr, StringComparison.Ordinal);
        var unknown = await git.RunAsync(git.Directory, [.. comparison, "--path", "a.txt"]);
        Assert.Equal((1, string.Empty), (unknown.ExitCode, unknown.Stdout));
        Assert.Contains("Nothing changed at 'a.txt'", unknown.Stderr, StringComparison.Ordinal);
        var beyond = await git.RunAsync(git.Directory, [.. comparison, "--start-line", "9999"]);
        Assert.Equal((2, string.Empty), (beyond.ExitCode, beyond.Stdout));
    }
}
