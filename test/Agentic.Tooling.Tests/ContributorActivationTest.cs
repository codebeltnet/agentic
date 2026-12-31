using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.ContributorPackageTest;

namespace Agentic.Tooling.Tests;

/// <summary>
/// What an explicit contributor sync activates while other worktrees exist, with the fixture of
/// <see cref="ContributorPackageTest"/>. A class of its own, so that it runs beside the other lifecycle tests.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ContributorActivationTest(ITestOutputHelper output) : Test(output)
{
    /// <summary>
    /// The 0.19.0 incident: two worktrees name one version, one of them holds everything of the other, and the selected one
    /// must run after its sync. A version identifies the release, a fingerprint the build.
    /// </summary>
    [Fact]
    public async Task WorktreesOfOneVersion_ShouldEachRunTheirOwnBuildAfterTheirSyncAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var main = await CreatePackageFixtureAsync(temp.File("main"), "main", cancellation);
        var (first, second, docs) = (temp.File("first"), temp.File("second"), temp.File("docs"));
        await GitAsync(main, ["worktree", "add", "--quiet", "-b", "docs", docs], cancellation);
        await GitAsync(main, ["worktree", "add", "--quiet", "-b", "v0.0.3/first", first], cancellation);
        await CommitCliAsync(first, "First");
        await GitAsync(first, ["worktree", "add", "--quiet", "-b", "v0.0.3/second", second], cancellation);
        await CommitCliAsync(second, "Second");
        foreach (var checkout in new[] { first, second, docs })
        {
            File.AppendAllText(Path.Combine(checkout, "skills", "example", "SKILL.md"), $"From {Path.GetFileName(checkout)}.\n");
        }

        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        await PackOfficialAsync(main, official, "0.0.1", cancellation);
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var profile = temp.File("profile");
        string[] hosts = [Path.Combine(profile, ".claude"), Path.Combine(profile, ".agents"), Path.Combine(profile, ".gemini", "antigravity-cli")];
        foreach (var host in hosts)
        {
            Directory.CreateDirectory(host);
        }

        var options = new ContributorPackageOptions(first, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        var interim = Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.3.nupkg");
        using var log = new StringWriter();

        async Task CommitCliAsync(string checkout, string name)
        {
            File.WriteAllText(Path.Combine(checkout, "src", "Codebelt.Agentic.Cli", $"{name}.cs"), $"internal static class {name};\n");
            await GitAsync(checkout, ["add", "."], cancellation);
            await GitAsync(checkout, ["commit", "--quiet", "-m", $"add {name}"], cancellation);
        }

        async Task<(int ExitCode, string Log)> SyncAsync(string checkout, bool verifyOnly = false)
        {
            using var output = new StringWriter();
            using var progress = new ProgressWriter(output, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
            var exitCode = await SkillInstallSync.RunAsync(checkout, profile, ["example"], verifyOnly, prune: true, output, cancellation, progress, options with { RepositoryRoot = checkout });
            log.Write(output);
            return (exitCode, output.ToString());
        }

        static string Build(string checkout, string version = "0.0.3") => $"{version}+local.{ContributorPackage.Fingerprint(checkout)}";
        async Task AssertActiveAsync(string build, string skillsOf)
        {
            Assert.Equal(build, await RunVersionlessAsync(packages, [official, options.Feed]));
            Assert.All(hosts, host => Assert.Equal(File.ReadAllText(Path.Combine(skillsOf, "skills", "example", "SKILL.md")), File.ReadAllText(Path.Combine(host, "skills", "example", "SKILL.md"))));
        }

        try
        {
            Assert.Equal(0, (await SyncAsync(first)).ExitCode);
            await AssertActiveAsync(Build(first), first);
            foreach (var (selected, replaced) in new[] { (second, first), (first, second) })
            {
                var state = (File.GetLastWriteTimeUtc(interim), ContributorPackage.Sha512(interim));
                Assert.Equal(1, (await SyncAsync(selected, verifyOnly: true)).ExitCode);
                Assert.Equal(state, (File.GetLastWriteTimeUtc(interim), ContributorPackage.Sha512(interim)));
                await AssertActiveAsync(Build(replaced), replaced);

                var switched = await SyncAsync(selected);
                Assert.Equal(0, switched.ExitCode);
                Assert.Contains(switched.Log.Split('\n'), line => line.Contains(Build(replaced), StringComparison.Ordinal) && line.Contains(replaced, StringComparison.Ordinal));
                await AssertActiveAsync(Build(selected), selected);
            }

            // Again without a change: nothing is built. A checkout without CLI changes of its own keeps the build as well, also
            // the one of the default branch, which has no remote counterpart here.
            var built = File.GetLastWriteTimeUtc(interim);
            Assert.Equal(0, (await SyncAsync(first)).ExitCode);
            Assert.Equal(0, (await SyncAsync(first, verifyOnly: true)).ExitCode);
            Assert.Equal(0, (await SyncAsync(main)).ExitCode);
            Assert.Equal(0, (await SyncAsync(docs)).ExitCode);
            Assert.Equal(built, File.GetLastWriteTimeUtc(interim));
            await AssertActiveAsync(Build(first), docs);

            // A sync that cannot build says so and leaves both the package and the skills.
            var broken = Path.Combine(second, "src", "Codebelt.Agentic.Cli", "Second.cs");
            File.AppendAllText(broken, "this does not compile\n");
            var failed = await SyncAsync(second);
            Assert.Equal(1, failed.ExitCode);
            Assert.DoesNotContain("[COMPLETE]", failed.Log, StringComparison.Ordinal);
            await AssertActiveAsync(Build(first), docs);

            // Without CLI changes of its own, a checkout still needs its CLI when it started from a later one than the build.
            await CommitCliAsync(main, "Later");
            await GitAsync(docs, ["merge", "--quiet", "--no-edit", "main"], cancellation);
            Assert.Equal(0, (await SyncAsync(docs)).ExitCode);
            await AssertActiveAsync(Build(docs), docs);

            // A published version is taken: the other worktree moves on to the next one, and the official package stays as it is.
            await PackOfficialAsync(first, official, "0.0.3", cancellation);
            Assert.Equal(0, (await SyncAsync(first)).ExitCode);
            await AssertActiveAsync(Build(first, "0.0.4"), first);
            Assert.False(File.Exists(interim));
            var published = ContributorPackage.Sha512(Path.Combine(official, "Codebelt.Agentic.Cli.0.0.3.nupkg"));
            Assert.Equal(published, ContributorPackage.ContentHash(Path.Combine(packages, "codebelt.agentic.cli", "0.0.3")));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    [Fact]
    public async Task SyncOfASubset_ShouldNameTheOtherInstalledSkillsThatTheActiveCliMayNotFitAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = await CreatePackageFixtureAsync(temp.File("repo"), "v0.0.2/topic", cancellation);
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        await PackOfficialAsync(repository, official, "0.0.1", cancellation);
        var profile = Directory.CreateDirectory(Path.Combine(temp.File("profile"), ".claude")).Parent!.FullName;
        var options = new ContributorPackageOptions(repository, temp.File("feed"), official, Directory.CreateDirectory(temp.File("packages")).FullName, GetEnvironmentVariable: _ => null);
        var other = Directory.CreateDirectory(Path.Combine(repository, "skills", "other")).FullName;
        File.Copy(Path.Combine(repository, "skills", "example", "SKILL.md"), Path.Combine(other, "SKILL.md"));
        async Task<bool> NamesOtherAsync(params string[] skills)
        {
            using var log = new StringWriter();
            Assert.Equal(0, await SkillInstallSync.RunAsync(repository, profile, skills, verifyOnly: false, prune: true, log, cancellation, package: options));
            TestOutput.WriteLine(log.ToString());
            return log.ToString().Split('\n').Any(line => line.StartsWith("[WARN]", StringComparison.Ordinal) && line.Contains(": other", StringComparison.Ordinal));
        }

        Assert.False(await NamesOtherAsync());
        File.AppendAllText(Path.Combine(other, "SKILL.md"), "Changed.\n");
        Assert.True(await NamesOtherAsync("example"));

        // The installed copy still calls the tool, although its source no longer does.
        File.WriteAllText(Path.Combine(other, "SKILL.md"), "---\nname: other\n---\n");
        Assert.True(await NamesOtherAsync("example"));
        Assert.False(await NamesOtherAsync("example", "other"));

        // What cannot be read there is worth a warning, but never fails the sync of the requested skill.
        var installed = Path.Combine(profile, ".claude", "skills", "other", "SKILL.md");
        using (File.Open(installed, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(await NamesOtherAsync("example"));
        }
    }

    /// <summary>A shallow checkout can have exactly the sources of a release without its tag, which proves no difference.</summary>
    [Fact]
    public async Task ExplicitOfficialVersion_ShouldBeReportedAsUnverifiedAndNotAsDifferentWhenItsTagIsMissingAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = await CreatePackageFixtureAsync(temp.File("repo"), "main", cancellation);
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        await PackOfficialAsync(repository, official, "0.0.1", cancellation);
        await GitAsync(repository, ["tag", "v0.0.1"], cancellation);
        var options = new ContributorPackageOptions(repository, temp.File("feed"), official, Directory.CreateDirectory(temp.File("packages")).FullName, "0.0.1", _ => null);
        async Task<string[]> WarningsAsync()
        {
            using var log = new StringWriter();
            using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
            var readiness = await ContributorPackage.EnsureAsync(options, verifyOnly: false, progress, cancellation);
            Assert.True(readiness.Ready, readiness.Summary);
            return [.. log.ToString().Split('\n').Where(line => line.StartsWith("[WARN]", StringComparison.Ordinal))];
        }

        Assert.Empty(await WarningsAsync());

        await GitAsync(repository, ["tag", "-d", "v0.0.1"], cancellation);
        var warning = Assert.Single(await WarningsAsync());
        Assert.Contains("Codebelt.Agentic.Cli 0.0.1", warning, StringComparison.Ordinal);
        Assert.Contains("could not be verified as identical", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("does not contain", warning, StringComparison.Ordinal);
    }
}
