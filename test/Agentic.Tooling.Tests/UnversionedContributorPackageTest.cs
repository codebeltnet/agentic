using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.ContributorPackageTest;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The contributor package lifecycle of checkouts that name no version, and of several worktrees at the same version, with
/// the fixture of <see cref="ContributorPackageTest"/>. A class of its own, so that both run at the same time.
/// </summary>
[Trait("Category", "Integration")]
public sealed class UnversionedContributorPackageTest(ITestOutputHelper output) : Test(output)
{
    private const string Version = "0.0.2";

    /// <summary>The incident: an ordinary branch names no version, and an official package is already there to be run by mistake.</summary>
    [Fact]
    public async Task UnversionedCheckouts_ShouldRunTheirOwnBuildAndLeaveNoTemporaryPackageBehindOnceANewerReleaseReplacesItAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var branch = await CreatePackageFixtureAsync(temp.File("repo"), "main", cancellation);
        await GitAsync(branch, ["checkout", "--quiet", "-b", "hardlink"], cancellation);
        var worktree = temp.File("worktree");
        await GitAsync(branch, ["worktree", "add", "--quiet", "-b", "other", worktree], cancellation);
        File.AppendAllText(Path.Combine(worktree, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// uncommitted change\n");
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var options = new ContributorPackageOptions(branch, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        string Interim(string version) => Path.Combine(options.Feed, $"Codebelt.Agentic.Cli.{version}.nupkg");
        string Cached(string version) => Path.Combine(packages, "codebelt.agentic.cli", version);
        using var log = new StringWriter();
        using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
        async Task<PackageReadiness> EnsureAsync(string checkout, string? source = null) =>
            await ContributorPackage.EnsureAsync(options with { RepositoryRoot = checkout, OfficialSource = source ?? official }, verifyOnly: false, progress, cancellation);
        async Task AssertRunsAsync(string checkout, string version)
        {
            var readiness = await EnsureAsync(checkout);
            Assert.True(readiness.Ready, readiness.Summary);
            Assert.Equal($"{version}+local.{ContributorPackage.Fingerprint(checkout)}", await RunVersionlessAsync(packages, [official, options.Feed]));
        }

        try
        {
            // Nothing published and nothing intended: there is no version to build, and none is invented.
            var unknown = await EnsureAsync(branch);
            Assert.False(unknown.Ready);
            Assert.DoesNotContain("--version", unknown.Summary, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(options.Feed, "*.nupkg"));

            // The official 0.0.9 is acquired already. Each checkout still runs its own build, and the last sync wins.
            await PackOfficialAsync(branch, official, "0.0.9", cancellation);
            Assert.Equal("0.0.9", await RunVersionlessAsync(packages, [official]));
            // Offline, a branch that names the published version may not pass the cached official package off as its own build.
            var published = await ContributorPackage.EnsureAsync(options with { OfficialSource = UnreachableSource, GetEnvironmentVariable = name => name == "GITHUB_HEAD_REF" ? "v0.0.9/topic" : null }, verifyOnly: false, progress, cancellation);
            Assert.False(published.Ready, published.Summary);
            await AssertRunsAsync(branch, "0.0.10");
            var stamp = File.GetLastWriteTimeUtc(Interim("0.0.10"));
            await AssertRunsAsync(branch, "0.0.10");
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(Interim("0.0.10")));
            await AssertRunsAsync(worktree, "0.0.10");

            // Without the official source, only the build of the same sources is known to be right.
            Assert.True((await EnsureAsync(worktree, UnreachableSource)).Ready);
            var branchProgram = Path.Combine(branch, "src", "Codebelt.Agentic.Cli", "Program.cs");
            var unchanged = File.ReadAllText(branchProgram);
            File.AppendAllText(branchProgram, "\n// another change\n");
            var offline = await EnsureAsync(branch, UnreachableSource);
            Assert.False(offline.Ready);
            Assert.Contains(UnreachableSource, offline.Summary, StringComparison.Ordinal);
            File.WriteAllText(branchProgram, unchanged);
            Assert.True((await EnsureAsync(branch, UnreachableSource)).Ready);
            Assert.Equal($"0.0.10+local.{ContributorPackage.Fingerprint(worktree)}", await RunVersionlessAsync(packages, [official, options.Feed]));

            // 0.1.0 is released and 0.0.10 never will be. A sync that fails keeps the working build.
            var foreign = Interim("0.0.5");
            await PackOfficialAsync(branch, options.Feed, "0.0.5", cancellation);
            await PackOfficialAsync(branch, official, "0.1.0", cancellation);
            var program = Path.Combine(worktree, "src", "Codebelt.Agentic.Cli", "Program.cs");
            var source = File.ReadAllText(program);
            File.AppendAllText(program, "\nthis does not compile\n");
            Assert.False((await EnsureAsync(worktree)).Ready);
            Assert.True(File.Exists(Interim("0.0.10")));
            Assert.True(Directory.Exists(Cached("0.0.10")));

            // Once the replacement runs, the superseded build goes; a package that this sync did not build stays.
            File.WriteAllText(program, source);
            await AssertRunsAsync(worktree, "0.1.1");
            Assert.False(File.Exists(Interim("0.0.10")));
            Assert.False(Directory.Exists(Cached("0.0.10")));
            Assert.True(Directory.Exists(Cached("0.0.9")));
            Assert.True(File.Exists(foreign));

            // The branch equals the release and changes nothing itself, so the worktree's newer build stays.
            await GitAsync(branch, ["tag", "v0.1.0"], cancellation);
            Assert.True(await ContributorPackage.MatchesReleaseAsync(branch, "0.1.0", cancellation));
            Assert.False(await ContributorPackage.MatchesReleaseAsync(worktree, "0.1.0", cancellation));
            Assert.False(await ContributorPackage.MatchesReleaseAsync(branch, "0.0.9", cancellation));
            Assert.True((await EnsureAsync(branch)).Ready);
            Assert.Equal($"0.1.1+local.{ContributorPackage.Fingerprint(worktree)}", await RunVersionlessAsync(packages, [official, options.Feed]));

            // After 0.1.1 itself is released from these sources, the official package takes over.
            await GitAsync(branch, ["commit", "--allow-empty", "-m", "release"], cancellation);
            await GitAsync(branch, ["tag", "v0.1.1"], cancellation);
            await PackOfficialAsync(branch, official, "0.1.1", cancellation);
            var released = await EnsureAsync(branch);
            Assert.True(released.Ready, released.Summary);
            Assert.False(File.Exists(Interim("0.1.1")));
            Assert.Equal("0.1.1", await RunVersionlessAsync(packages, [official, options.Feed]));

            // An untracked source file is a change as well, also when Git ignores it: the build compiles it.
            File.WriteAllText(Path.Combine(branch, "src", "Codebelt.Agentic.Cli", "Added.cs"), "// new\n");
            Assert.False(await ContributorPackage.MatchesReleaseAsync(branch, "0.1.1", cancellation));
            File.AppendAllText(Path.Combine(branch, ".git", "info", "exclude"), "Added.cs\n");
            Assert.False(await ContributorPackage.MatchesReleaseAsync(branch, "0.1.1", cancellation));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    [Fact]
    public async Task CompetingSyncs_ShouldLeaveThePackageAndTheSkillsOfOneCheckoutAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var first = await CreatePackageFixtureAsync(temp.File("repo"), "first", cancellation);
        var second = temp.File("worktree");
        await GitAsync(first, ["worktree", "add", "--quiet", "-b", "second", second], cancellation);
        File.AppendAllText(Path.Combine(second, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// second\n");
        File.AppendAllText(Path.Combine(first, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// first\n");
        File.AppendAllText(Path.Combine(second, "skills", "example", "SKILL.md"), "Second.\n");
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        await PackOfficialAsync(first, official, "0.0.1", cancellation);
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(temp.File("profile"), ".claude")).Parent!.FullName;
        // One profile and one package cache, so also syncs with a feed of their own compete.
        string Feed(string checkout) => temp.File(Path.GetFileName(checkout) + "-feed");

        var exitCodes = await Task.WhenAll(new[] { first, second }.Select(async checkout =>
        {
            using var log = new StringWriter();
            return await SkillInstallSync.RunAsync(checkout, profile, ["example"], verifyOnly: false, prune: false, log, cancellation,
                package: new ContributorPackageOptions(checkout, Feed(checkout), official, packages, GetEnvironmentVariable: _ => null));
        }));

        Assert.Equal([0, 0], exitCodes);
        var installed = File.ReadAllText(Path.Combine(profile, ".claude", "skills", "example", "SKILL.md"));
        var winner = installed.Contains("Second.", StringComparison.Ordinal) ? second : first;
        Assert.Equal($"0.0.2+local.{ContributorPackage.Fingerprint(winner)}", await RunVersionlessAsync(packages, [official, Feed(winner)]));
    }

    [Fact]
    public async Task EvaluationPackages_ShouldEachRunTheirOwnWorktreeAtTheSamePublishedVersionAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var first = await CreatePackageFixtureAsync(temp.File("repo"), "first", cancellation);
        var second = temp.File("worktree");
        await GitAsync(first, ["worktree", "add", "--quiet", "-b", "second", second], cancellation);
        File.AppendAllText(Path.Combine(second, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// second\n");

        // The number is published already, and the contributor's own CLI is not consulted.
        await PackOfficialAsync(first, Directory.CreateDirectory(temp.File("nuget.org")).FullName, Version, cancellation);
        await GitAsync(first, ["tag", $"v{Version}"], cancellation);

        var reported = await Task.WhenAll(new[] { first, second }.Select(async checkout =>
        {
            var home = temp.File(Path.GetFileName(checkout) + "-home");
            using var package = await Agentic.Tooling.Evals.RepositoryEvalPackage.PackAgenticCliAsync(checkout, Path.Combine(checkout, "skills", "example"), Version, cancellation);
            package!.Stage(home);
            return await RunVersionlessAsync(Path.Combine(home, "packages"), [Path.Combine(home, "agentic-cli")]);
        }));

        Assert.Equal([$"{Version}+local.{ContributorPackage.Fingerprint(first)}", $"{Version}+local.{ContributorPackage.Fingerprint(second)}"], reported);
        Assert.NotEqual(reported[0], reported[1]);
    }
}
