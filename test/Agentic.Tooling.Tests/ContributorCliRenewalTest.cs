using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.ContributorPackageTest;

namespace Agentic.Tooling.Tests;

/// <summary>
/// When a contributor sync renews the CLI and when it keeps the working one, with the fixture of
/// <see cref="ContributorPackageTest"/>. A class of its own, so that it runs beside the other lifecycle tests.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ContributorCliRenewalTest(ITestOutputHelper output) : Test(output)
{
    /// <summary>
    /// The expression-smith incident: a contribution that changes only skill files, while the installed CLI is another
    /// worktree's and holds a capability (git-remote-deliver) that this checkout has never had.
    /// </summary>
    [Fact]
    public async Task SkillOnlyContribution_ShouldKeepTheCliOfAnotherWorktreeAndOnlyCliChangesMayRenewItAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var owner = await CreatePackageFixtureAsync(temp.File("repo"), "main", cancellation);
        var expression = temp.File("expression-smith");
        await GitAsync(owner, ["worktree", "add", "--quiet", "-b", "expression-smith", expression], cancellation);
        await GitAsync(owner, ["checkout", "--quiet", "-b", "v0.0.3/deliver"], cancellation);
        var capability = Path.Combine("src", "Codebelt.Agentic.Cli", "GitRemoteDeliver.cs");
        File.WriteAllText(Path.Combine(owner, capability), "internal static class GitRemoteDeliver;\n");
        await GitAsync(owner, ["add", "."], cancellation);
        await GitAsync(owner, ["commit", "-m", "add git-remote-deliver"], cancellation);

        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        await PackOfficialAsync(expression, official, "0.0.1", cancellation);
        await GitAsync(expression, ["tag", "v0.0.1"], cancellation);
        await GitAsync(expression, ["commit", "--allow-empty", "-m", "next"], cancellation);
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(temp.File("profile"), ".claude")).Parent!.FullName;
        var options = new ContributorPackageOptions(expression, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        var interim = Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.3.nupkg");
        var installed = Path.Combine(profile, ".claude", "skills", "example", "SKILL.md");
        using var log = new StringWriter();
        async Task<(int ExitCode, string Log)> SyncAsync(string checkout, bool verifyOnly = false, string? version = null)
        {
            using var output = new StringWriter();
            using var progress = new ProgressWriter(output, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
            var exitCode = await SkillInstallSync.RunAsync(checkout, profile, ["example"], verifyOnly, prune: false, output, cancellation, progress, options with { RepositoryRoot = checkout, Version = version });
            log.Write(output);
            return (exitCode, output.ToString());
        }

        Task<string> RunsAsync() => RunVersionlessAsync(packages, [official, options.Feed]);
        string Build(string checkout) => $"0.0.3+local.{ContributorPackage.Fingerprint(checkout)}";

        try
        {
            Assert.Equal(0, (await SyncAsync(owner)).ExitCode);
            var active = Build(owner);
            var package = (ContributorPackage.Sha512(interim), File.GetLastWriteTimeUtc(interim));
            Assert.Equal(active, await RunsAsync());
            void AssertPackageUntouched() => Assert.Equal(package, (ContributorPackage.Sha512(interim), File.GetLastWriteTimeUtc(interim)));

            // Skill changes alone: the skill is synchronized and the package stays, also when only its cached copy is missing.
            File.AppendAllText(Path.Combine(expression, "skills", "example", "SKILL.md"), "Expression.\n");
            Directory.Delete(Path.Combine(packages, "codebelt.agentic.cli", "0.0.3"), recursive: true);
            var skillOnly = await SyncAsync(expression);
            Assert.Equal(0, skillOnly.ExitCode);
            // A build that is known to fit needs no override; one that is not known to names it.
            Assert.DoesNotContain("--version 0.0.3", skillOnly.Log, StringComparison.Ordinal);
            Assert.Contains("Expression.", File.ReadAllText(installed), StringComparison.Ordinal);
            Assert.Equal(active, await RunsAsync());
            AssertPackageUntouched();
            Assert.Equal(0, (await SyncAsync(expression, verifyOnly: true)).ExitCode);

            // A version in the branch name is no CLI change either.
            await GitAsync(expression, ["checkout", "--quiet", "-b", "v0.0.4/docs"], cancellation);
            Assert.Equal(0, (await SyncAsync(expression)).ExitCode);
            await GitAsync(expression, ["checkout", "--quiet", "expression-smith"], cancellation);
            Assert.Equal(active, await RunsAsync());

            await GitAsync(owner, ["checkout", "--quiet", "-b", "v0.0.6/notes"], cancellation);
            Assert.Equal(0, (await SyncAsync(owner)).ExitCode);
            await GitAsync(owner, ["checkout", "--quiet", "v0.0.3/deliver"], cancellation);
            Assert.Equal(active, await RunsAsync());
            AssertPackageUntouched();

            // Every kind of CLI change needs a build of its own, which may not take the other worktree's version.
            var program = Path.Combine(expression, "src", "Codebelt.Agentic.Cli", "Program.cs");
            var source = File.ReadAllText(program);
            File.AppendAllText(Path.Combine(expression, "skills", "example", "SKILL.md"), "Refused.\n");
            async Task AssertRefusedAsync()
            {
                var refused = await SyncAsync(expression);
                Assert.Equal(1, refused.ExitCode);
                Assert.Contains("'v0.0.3/deliver'", refused.Log, StringComparison.Ordinal);
                Assert.Contains("--version 0.0.3", refused.Log, StringComparison.Ordinal);
                Assert.DoesNotContain("Refused.", File.ReadAllText(installed), StringComparison.Ordinal);
                AssertPackageUntouched();
            }

            var added = Path.Combine(expression, "src", "Codebelt.Agentic.Cli", "Added.cs");
            File.WriteAllText(added, "// untracked\n");
            await AssertRefusedAsync();
            await GitAsync(expression, ["add", "src"], cancellation);
            await AssertRefusedAsync();
            await GitAsync(expression, ["rm", "--quiet", "-f", "src/Codebelt.Agentic.Cli/Added.cs"], cancellation);
            File.Delete(Path.Combine(expression, ".nuget", "Codebelt.Agentic.Cli", "PackageReleaseNotes.txt"));
            await AssertRefusedAsync();
            await GitAsync(expression, ["checkout", "--", ".nuget"], cancellation);
            File.AppendAllText(program, "\n// committed\n");
            await GitAsync(expression, ["commit", "-am", "change the CLI"], cancellation);
            await AssertRefusedAsync();

            // A branch that names the same version has no better claim to the package that the other worktree built and uses.
            await GitAsync(expression, ["checkout", "--quiet", "-b", "v0.0.3/expression"], cancellation);
            await AssertRefusedAsync();
            Assert.Equal(active, await RunsAsync());
            // Neither does it when the sources of that build have moved on, because nothing tells then whose build it is.
            File.AppendAllText(Path.Combine(owner, capability), "// moved on\n");
            await AssertRefusedAsync();
            await GitAsync(owner, ["checkout", "--", "src"], cancellation);
            await GitAsync(expression, ["checkout", "--quiet", "expression-smith"], cancellation);

            // Neither may it take a version that another branch names when its own feed holds nothing to warn about.
            await GitAsync(owner, ["checkout", "--quiet", "-b", "v0.0.2/deliver"], cancellation);
            var fresh = await ContributorPackage.EnsureAsync(options with { Feed = temp.File("fresh-feed") }, verifyOnly: false, new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1)), cancellation);
            Assert.False(fresh.Ready);
            Assert.Contains("'v0.0.2/deliver'", fresh.Summary, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(packages, "codebelt.agentic.cli", "0.0.2")));
            await GitAsync(owner, ["checkout", "--quiet", "v0.0.3/deliver"], cancellation);

            // The deliberate takeover, and the way back.
            Assert.Equal(0, (await SyncAsync(expression, version: "0.0.3")).ExitCode);
            Assert.Equal(Build(expression), await RunsAsync());
            Assert.Equal(0, (await SyncAsync(owner)).ExitCode);
            Assert.Equal(active, await RunsAsync());

            // The other worktree has moved on since its sync: its build still serves a skill-only contribution, with a warning.
            await GitAsync(expression, ["reset", "--quiet", "--hard", "HEAD~1"], cancellation);
            Assert.Equal(source.ReplaceLineEndings(), File.ReadAllText(program).ReplaceLineEndings());
            File.AppendAllText(Path.Combine(owner, capability), "// later\n");
            var drifted = await SyncAsync(expression);
            Assert.Equal(0, drifted.ExitCode);
            Assert.Contains("--version 0.0.3", drifted.Log, StringComparison.Ordinal);
            Assert.Equal(active, await RunsAsync());

            // Once no branch names 0.0.3, a skill-only contribution still keeps it, and a changed CLI continues that version.
            await GitAsync(owner, ["checkout", "--quiet", "-b", "elsewhere"], cancellation);
            Assert.Equal(0, (await SyncAsync(expression)).ExitCode);
            Assert.Equal(active, await RunsAsync());
            File.AppendAllText(program, "\n// continued\n");
            Assert.Equal(0, (await SyncAsync(expression)).ExitCode);
            Assert.Equal(Build(expression), await RunsAsync());

            // A published version may be selected explicitly, but not without saying whose CLI that is.
            File.Delete(interim);
            Directory.Delete(Path.Combine(packages, "codebelt.agentic.cli", "0.0.3"), recursive: true);
            var published = await SyncAsync(expression, version: "0.0.1");
            Assert.Equal(0, published.ExitCode);
            Assert.Contains(published.Log.Split('\n'), line => line.StartsWith("[WARN]", StringComparison.Ordinal) && line.Contains("Codebelt.Agentic.Cli 0.0.1", StringComparison.Ordinal));
            Assert.Equal("0.0.1", await RunsAsync());

            // That holds as well when the official source cannot tell that it is the latest version.
            using var offlineLog = new StringWriter();
            var offline = await ContributorPackage.EnsureAsync(options with { RepositoryRoot = expression, Version = "0.0.1", OfficialSource = ContributorPackageTest.UnreachableSource }, verifyOnly: false,
                new ProgressWriter(offlineLog, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1)), cancellation);
            Assert.True(offline.Ready, offline.Summary);
            Assert.Contains(offlineLog.ToString().Split('\n'), line => line.StartsWith("[WARN]", StringComparison.Ordinal) && line.Contains("Codebelt.Agentic.Cli 0.0.1", StringComparison.Ordinal));

            // A higher package that this sync did not build is neither kept as a working CLI nor continued.
            await PackOfficialAsync(owner, options.Feed, "0.0.5", cancellation);
            Assert.Equal(1, (await SyncAsync(expression)).ExitCode);
            Assert.True(File.Exists(Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.5.nupkg")));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    /// <summary>
    /// The sources of a reverted experiment exist nowhere any more. Only the version tells whose build it is: one that this
    /// checkout alone names is its own. Without a version, the sync does not guess, because the build may be other work.
    /// </summary>
    [Theory]
    [InlineData("v0.0.3/experiment", true)]
    [InlineData("experiment", false)]
    public async Task RevertedExperiment_ShouldBeUndoneWhereTheBuildIsKnownToBeOfThisCheckoutAndReportedOtherwiseAsync(string branch, bool isAttributable)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = await CreatePackageFixtureAsync(temp.File("repo"), "main", cancellation);
        await GitAsync(repository, ["checkout", "--quiet", "-b", branch], cancellation);
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        await PackOfficialAsync(repository, official, "0.0.1", cancellation);
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var options = new ContributorPackageOptions(repository, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        var program = Path.Combine(repository, "src", "Codebelt.Agentic.Cli", "Program.cs");
        var source = File.ReadAllText(program);
        using var log = new StringWriter();
        using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
        async Task<string> SyncAsync(string? version = null)
        {
            var readiness = await ContributorPackage.EnsureAsync(options with { Version = version }, verifyOnly: false, progress, cancellation);
            Assert.True(readiness.Ready, readiness.Summary);
            return (await RunVersionlessAsync(packages, [official, options.Feed])).Split("+local.")[1];
        }

        try
        {
            File.AppendAllText(program, "\n// experiment\n");
            var experiment = ContributorPackage.Fingerprint(repository);
            Assert.Equal(experiment, await SyncAsync());

            File.WriteAllText(program, source);
            var reverted = ContributorPackage.Fingerprint(repository);
            Assert.Equal(isAttributable ? reverted : experiment, await SyncAsync());
            Assert.Equal(!isAttributable, log.ToString().Contains("--version 0.0.2", StringComparison.Ordinal));

            // The override that the warning names undoes the experiment in either case.
            Assert.Equal(reverted, await SyncAsync(isAttributable ? null : "0.0.2"));
            if (isAttributable)
            {
                return;
            }

            // CLI changes committed on the default branch itself are changes, with and without a remote to compare with.
            await GitAsync(repository, ["checkout", "--quiet", "main"], cancellation);
            await GitAsync(repository, ["update-ref", "refs/remotes/origin/HEAD", "HEAD"], cancellation);
            File.AppendAllText(program, "\n// ahead of the remote\n");
            await GitAsync(repository, ["commit", "-am", "ahead"], cancellation);
            var ahead = ContributorPackage.Fingerprint(repository);
            Assert.Equal(ahead, await SyncAsync());
            File.AppendAllText(program, "\n// further ahead\n");
            await GitAsync(repository, ["commit", "-am", "further"], cancellation);

            // A branch that shares those commits with the local default branch did not make them.
            await GitAsync(repository, ["checkout", "--quiet", "-b", "docs"], cancellation);
            Assert.Equal(ahead, await SyncAsync());
            await GitAsync(repository, ["checkout", "--quiet", "main"], cancellation);
            await GitAsync(repository, ["update-ref", "-d", "refs/remotes/origin/HEAD"], cancellation);
            Assert.Equal(ContributorPackage.Fingerprint(repository), await SyncAsync());
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    /// <summary>A search never returns an unlisted release, but its version is taken: nothing may be built or kept in its place.</summary>
    [Fact]
    public async Task UnlistedRelease_ShouldEndTheInterimBuildOfItsVersionAndNeverBeRebuiltAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = await CreatePackageFixtureAsync(temp.File("repo"), "main", cancellation);
        var published = Directory.CreateDirectory(temp.File("published")).FullName;
        await PackOfficialAsync(repository, published, "0.0.1", cancellation);
        await PackOfficialAsync(repository, published, "0.0.3", cancellation);
        await using var before = new FeedServer();
        await using var after = new FeedServer();
        var unpublished = AgenticCliDevelopmentVersionTest.ServeOfficial(before, published, listed: ["0.0.1"], unlisted: []);
        var unlisted = AgenticCliDevelopmentVersionTest.ServeOfficial(after, published, listed: ["0.0.1"], unlisted: ["0.0.3"]);
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var options = new ContributorPackageOptions(repository, temp.File("feed"), unpublished, packages, GetEnvironmentVariable: _ => null);
        var interim = Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.3.nupkg");
        using var log = new StringWriter();
        using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
        Task<PackageReadiness> EnsureAsync(ContributorPackageOptions with) => ContributorPackage.EnsureAsync(with, verifyOnly: false, progress, cancellation);

        try
        {
            // The control: while 0.0.3 is unpublished, its interim build is current and stays.
            var built = await EnsureAsync(options with { Version = "0.0.3" });
            Assert.True(built.Ready, built.Summary);
            Assert.True((await EnsureAsync(options)).Ready);
            var hash = ContributorPackage.Sha512(interim);

            // Unlisted publication: a changed checkout neither continues the version nor silently keeps the interim build.
            File.AppendAllText(Path.Combine(repository, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// changed\n");
            // While the source answers the search but not whether 0.0.3 exists, the version may be taken and is not continued.
            await using var inconclusive = new FeedServer();
            var broken = AgenticCliDevelopmentVersionTest.ServeOfficial(inconclusive, published, listed: ["0.0.1"], unlisted: ["0.0.3"]);
            inconclusive.Files[inconclusive.Files.Keys.Single(path => path.EndsWith(".0.0.3.nupkg", StringComparison.Ordinal))] = Path.Combine(repository, ".gitignore");
            Assert.False((await EnsureAsync(options with { OfficialSource = broken })).Ready);
            Assert.Equal(hash, ContributorPackage.Sha512(interim));

            var changed = await EnsureAsync(options with { OfficialSource = unlisted });
            Assert.False(changed.Ready);
            Assert.Contains("Codebelt.Agentic.Cli.0.0.3.nupkg", changed.Summary, StringComparison.Ordinal);
            Assert.Equal(hash, ContributorPackage.Sha512(interim));

            // Neither a branch nor an explicit request may rebuild it.
            foreach (var request in new[] { options with { Version = "0.0.3" }, options with { GetEnvironmentVariable = name => name == "GITHUB_HEAD_REF" ? "v0.0.3/topic" : null } })
            {
                var rebuilt = await EnsureAsync(request with { OfficialSource = unlisted });
                Assert.False(rebuilt.Ready);
                Assert.Equal(hash, ContributorPackage.Sha512(interim));
            }

            // A newer release supersedes the interim build of the unlisted version like any other. The next temporary version
            // is not the unlisted 0.0.5 either.
            await using var later = new FeedServer();
            await PackOfficialAsync(repository, published, "0.0.4", cancellation);
            await PackOfficialAsync(repository, published, "0.0.5", cancellation);
            var newer = await EnsureAsync(options with { OfficialSource = AgenticCliDevelopmentVersionTest.ServeOfficial(later, published, listed: ["0.0.1", "0.0.4"], unlisted: ["0.0.3", "0.0.5"]) });
            Assert.True(newer.Ready, newer.Summary);
            Assert.False(File.Exists(interim));
            Assert.Equal($"0.0.6+local.{ContributorPackage.Fingerprint(repository)}", await RunVersionlessAsync(packages, [options.Feed]));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }
}
