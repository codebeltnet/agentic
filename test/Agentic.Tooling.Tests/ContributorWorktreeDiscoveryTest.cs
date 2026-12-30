using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Packaging;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.ContributorPackageTest;

namespace Agentic.Tooling.Tests;

/// <summary>
/// What a contributor sync may do when Git cannot tell which other worktrees exist, with the fixture of
/// <see cref="ContributorPackageTest"/>. A class of its own, so that it runs beside the other lifecycle tests.
/// </summary>
public sealed class ContributorWorktreeDiscoveryTest(ITestOutputHelper output) : Test(output)
{
    private const string Self = "worktree /repo\nHEAD 1111\nbranch refs/heads/main";

    [Theory]
    [InlineData(0, "/repo", 0, Self, null)]
    [InlineData(0, "/repo", 0, "worktree /repo.git\nbare\nworktree /repo\nHEAD 1111\ndetached", null)]
    [InlineData(128, "", 0, Self, "'git rev-parse --show-toplevel' failed with exit code 128")]
    [InlineData(null, "/repo", 0, Self, "'git rev-parse --show-toplevel' timed out")]
    [InlineData(0, "", 0, Self, "'git rev-parse --show-toplevel' gave no complete answer")]
    [InlineData(0, "/repo", 128, "", "'git worktree list --porcelain' failed with exit code 128")]
    [InlineData(0, "/repo", null, Self, "'git worktree list --porcelain' timed out")]
    [InlineData(0, "/repo", 0, "", "'git worktree list --porcelain' gave no complete answer")]
    [InlineData(0, "/repo", 0, Self + "\nworktree /other\nHEAD 2222", "'git worktree list --porcelain' gave no complete answer")]
    public void ReadOtherWorktrees_ShouldTellNoOtherWorktreeFromAnUnknownOne(int? selfExit, string self, int? listExit, string list, string? failure)
    {
        static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var (others, actual) = ContributorPackage.ReadOtherWorktrees((selfExit, Lines(self)), (listExit, Lines(list)));

        Assert.Empty(others);
        if (failure is null)
        {
            Assert.Null(actual);
        }
        else
        {
            Assert.Contains(failure, actual, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FailedDiscovery_ShouldKeepThePackageOfAnotherWorktreeUnlessItsVersionIsSelectedExplicitlyAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var owner = await CreatePackageFixtureAsync(temp.File("repo"), "main", cancellation);
        Assert.Equal((0, null), await DiscoverAsync(owner));
        var topic = temp.File("topic");
        await GitAsync(owner, ["worktree", "add", "--quiet", "-b", "topic", topic], cancellation);
        await GitAsync(owner, ["checkout", "--quiet", "-b", "owner"], cancellation);
        Assert.Equal((1, null), await DiscoverAsync(owner));
        File.AppendAllText(Path.Combine(owner, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// owner\n");
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        await PackOfficialAsync(topic, official, "0.0.1", cancellation);
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var options = new ContributorPackageOptions(topic, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        var fresh = options with { Feed = temp.File("fresh-feed"), GlobalPackagesFolder = Directory.CreateDirectory(temp.File("fresh-packages")).FullName };
        var interim = Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.2.nupkg");
        using var log = new StringWriter();
        using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
        Task<PackageReadiness> EnsureAsync(ContributorPackageOptions with) => ContributorPackage.EnsureAsync(with, verifyOnly: false, progress, cancellation);
        async Task<(int Others, string? Failure)> DiscoverAsync(string checkout)
        {
            var (others, failure) = await ContributorPackage.ListOtherWorktreesAsync(checkout, cancellation);
            return (others.Count, failure);
        }

        static ContributorPackageOptions Named(ContributorPackageOptions with, string branch) => with with { GetEnvironmentVariable = name => name == "GITHUB_HEAD_REF" ? branch : null };

        try
        {
            Assert.True((await EnsureAsync(options with { RepositoryRoot = owner })).Ready);
            var working = ContributorPackage.Sha512(interim);
            var active = $"0.0.2+local.{ContributorPackage.Fingerprint(owner)}";

            // Only 'git worktree' reads this setting, so every other Git command of the sync still works.
            await GitAsync(owner, ["config", "worktree.guessRemote", "invalid"], cancellation);
            Assert.NotNull((await DiscoverAsync(topic)).Failure);

            // What needs no other worktree goes on: the owner's current build, and a contribution without CLI changes.
            Assert.True((await EnsureAsync(options with { RepositoryRoot = owner })).Ready);
            var skillOnly = await EnsureAsync(options);
            Assert.True(skillOnly.Ready, skillOnly.Summary);
            Assert.Contains("'git worktree list --porcelain' failed", log.ToString(), StringComparison.Ordinal);
            Assert.Equal(working, ContributorPackage.Sha512(interim));

            // A changed CLI may replace the build neither under its temporary version nor because the branch names that version.
            File.AppendAllText(Path.Combine(topic, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// topic\n");
            foreach (var request in new[] { options, Named(options, "v0.0.2/topic") })
            {
                var refused = await EnsureAsync(request);
                Assert.False(refused.Ready);
                Assert.Contains("'git worktree list --porcelain' failed", refused.Summary, StringComparison.Ordinal);
                Assert.Contains("--version 0.0.2", refused.Summary, StringComparison.Ordinal);
                Assert.Equal(working, ContributorPackage.Sha512(interim));
            }

            Assert.Equal(active, await RunVersionlessAsync(packages, [official, options.Feed]));

            // Without an interim package, the temporary version may still be another worktree's; one that the branch names is not in question.
            Assert.False((await EnsureAsync(fresh)).Ready);
            Assert.Empty(Directory.EnumerateFiles(fresh.Feed, "*.nupkg"));
            var named = await EnsureAsync(Named(fresh, "v0.0.4/topic"));
            Assert.True(named.Ready, named.Summary);

            // A package without a complete cached copy is no usable interim, but its version is still occupied.
            var metadata = Directory.EnumerateFiles(Path.Combine(packages, "codebelt.agentic.cli", "0.0.2"), "*.nupkg.metadata").Single();
            File.Move(metadata, temp.File("metadata"));
            var occupied = await EnsureAsync(Named(options, "v0.0.2/topic"));
            Assert.False(occupied.Ready);
            Assert.Contains("--version 0.0.2", occupied.Summary, StringComparison.Ordinal);
            Assert.Equal(working, ContributorPackage.Sha512(interim));
            File.Move(temp.File("metadata"), metadata);

            // The deliberate takeover.
            var explicitly = await EnsureAsync(options with { Version = "0.0.2" });
            Assert.True(explicitly.Ready, explicitly.Summary);
            Assert.Equal($"0.0.2+local.{ContributorPackage.Fingerprint(topic)}", await RunVersionlessAsync(packages, [official, options.Feed]));

            // Once published, the version belongs to no worktree: the official package replaces the interim one that is left in the feed.
            await GitAsync(topic, ["commit", "--quiet", "--all", "-m", "release"], cancellation);
            await GitAsync(topic, ["tag", "v0.0.2"], cancellation);
            await PackOfficialAsync(topic, official, "0.0.2", cancellation);
            var published = await EnsureAsync(options);
            Assert.True(published.Ready, published.Summary);
            Assert.False(File.Exists(interim));
            Assert.Equal("0.0.2", await RunVersionlessAsync(packages, [official, options.Feed]));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    /// <summary>A shallow checkout can have exactly the sources of a release without its tag, which proves no difference.</summary>
    [Fact]
    [Trait("Category", "Integration")]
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
