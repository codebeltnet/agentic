using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>Every tracked copy of a vendored helper is found by its name and compared with its canonical source.</summary>
public sealed class VendoredSourceValidationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task VerifyAsync_ShouldFindTheRepositorysCopiesInSync()
    {
        var copies = await VendoredSourceValidation.VerifyAsync(new RepoSourceReader(SkillScript.RepositoryRoot), TestContext.Current.CancellationToken);
        Assert.True(copies > 0, "No vendored copy was found.");
    }

    [Fact]
    public async Task VerifyAsync_ShouldDiscoverEveryCopyAndNameOnlyTheOnesThatDrifted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var canonical = VendoredSourceValidation.Canonical["GitProcess.cs"];
        Write(canonical, "line one\nline two\n");
        Write("skills/a/scripts/GitProcess.cs", "line one\r\nline two\r\n");
        Write("skills/b/evals/files/runtime/GitProcess.cs", "line one\nline two\n");
        await GitAsync("init", "--quiet");
        await GitAsync("add", "--all");

        var reader = new RepoSourceReader(temp.Path);
        Assert.Equal(2, await VendoredSourceValidation.VerifyAsync(reader, ct));

        Write("skills/c/scripts/GitProcess.cs", "line one\nchanged\n");
        await GitAsync("add", "--all");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => VendoredSourceValidation.VerifyAsync(new RepoSourceReader(temp.Path), ct));
        Assert.Contains("skills/c/scripts/GitProcess.cs (canonical: skills/git-worktree-merge/scripts/GitProcess.cs)", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("skills/a/", failure.Message, StringComparison.Ordinal);

        void Write(string relative, string content)
        {
            var path = Path.Combine(temp.Path, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        async Task GitAsync(params string[] arguments)
        {
            var result = await SkillScript.RunAsync("git", ["-C", temp.Path, "-c", "core.autocrlf=false", "-c", "core.safecrlf=false", .. arguments], temp.Path, null, ct);
            Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)}: {result.Stderr}");
        }
    }
}
