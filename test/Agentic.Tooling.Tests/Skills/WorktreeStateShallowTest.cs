using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Real temporary shallow Git repository tests for evidence-based integration verification during worktree cleanup.
/// </summary>
[Trait("Category", "Integration")]
public class WorktreeStateShallowTest : Test
{
    public WorktreeStateShallowTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task ShallowRepositoryWithIdenticalTips_ShouldPassGateAndPreserveReflogAndDirtSafeguards()
    {
        using var f = await ShallowFixture.CreateAsync();
        var source = await f.Add("agent/housekeeping", "housekeeping");
        await f.Change(source, "cleanup.txt", "done");
        await f.Merge("agent/housekeeping", "--ff-only");
        var tip = await f.Ref("agent/housekeeping");
        Assert.Equal(tip, await f.Ref("delivery"));

        // Identical tips must NOT bypass dirty/ignored or reflog safeguards.
        var secret = Path.Combine(source, "ignored.local");
        File.WriteAllText(secret, "keep this");
        await f.Gate("agent/housekeeping", source, tip, "source-state-unverified-or-dirty");
        Assert.True(File.Exists(secret));
        File.Delete(secret);

        // Worktree-local reflog-only commit must still block even when source and target tips are identical.
        await f.Git(source, "switch", "--detach");
        await f.Change(source, "orphan-worktree.txt", "only in HEAD reflog");
        var orphan = (await f.Git(source, "rev-parse", "HEAD")).Line;
        await f.Git(source, "switch", "agent/housekeeping");
        await f.Gate("agent/housekeeping", source, tip, "unreferenced-worktree-history");

        // Branch-only reflog-only commit must still block even when source and target tips are identical.
        await f.Git(f.Target, "update-ref", "--create-reflog", "refs/heads/agent/reflog-only", orphan);
        await f.Git(f.Target, "update-ref", "refs/heads/agent/reflog-only", tip, orphan);
        await f.Gate("agent/reflog-only", "-", tip, "unreferenced-source-branch-history");

        // A clean worktree at the identical tip with no unreferenced history should pass and be removable.
        var clean = await f.Add("agent/clean-identical", "clean-identical");
        await f.Gate("agent/clean-identical", clean, tip);
        await f.Git(f.Target, "worktree", "remove", "--", clean);
        Assert.False(Directory.Exists(clean));
        await f.Gate("agent/clean-identical", "-", tip);
        await f.Git(f.Target, "branch", "-d", "--", "agent/clean-identical");
        Assert.Equal("unresolved", (await f.InspectSource("agent/clean-identical")).GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task ShallowRepositoryWithProvableAncestry_ShouldPassGateAndRemoveWorktreeAndBranch()
    {
        using var f = await ShallowFixture.CreateAsync();
        var source = await f.Add("agent/feature", "feature");
        await f.Change(source, "feature.txt", "implemented");
        await f.Merge("agent/feature", "--no-ff");
        var sourceTip = await f.Ref("agent/feature");
        await f.Change(f.Target, "followup.txt", "later target commit");
        Assert.NotEqual(sourceTip, await f.Ref("delivery"));

        await f.Gate("agent/feature", source, sourceTip);
        await f.Git(f.Target, "worktree", "remove", "--", source);
        Assert.False(Directory.Exists(source));
        await f.Gate("agent/feature", "-", sourceTip);
        await f.Git(f.Target, "branch", "-d", "--", "agent/feature");
        Assert.Equal("unresolved", (await f.InspectSource("agent/feature")).GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task ShallowRepositoryWithInconclusiveOrUnmergedAncestry_ShouldBlockAndPreserveWorktree()
    {
        using var f = await ShallowFixture.CreateAsync();

        // 1. Inconclusive ancestry: shallow clone has target at depth 1 and an older ancestor fetched at depth 1
        //    so no local parent chain connects them.
        var inconclusive = await f.Add("agent/older-ancestor", "older-ancestor", "origin/older-ancestor");
        var olderTip = await f.Ref("agent/older-ancestor");
        var blockers = await f.GateBlockers("agent/older-ancestor", inconclusive, olderTip);
        Assert.Contains("source-ancestry-unproven", blockers);
        Assert.Contains("shallow-history", blockers);
        Assert.True(Directory.Exists(inconclusive), "inconclusive shallow ancestry must preserve worktree");

        // 2. Unmerged commit created on top of the shallow baseline.
        var unmerged = await f.Add("agent/unmerged", "unmerged");
        await f.Change(unmerged, "unmerged.txt", "not integrated");
        var unmergedTip = await f.Ref("agent/unmerged");
        var unmergedBlockers = await f.GateBlockers("agent/unmerged", unmerged, unmergedTip);
        Assert.Contains("source-ancestry-unproven", unmergedBlockers);
        Assert.True(Directory.Exists(unmerged), "unmerged shallow source must preserve worktree");
    }

    private sealed class ShallowFixture : IDisposable
    {
        private readonly string[] app;
        private readonly CancellationToken token;

        private ShallowFixture(string[] app, CancellationToken token)
        {
            this.app = app;
            this.token = token;
        }

        public string Root { get; } = Directory.CreateTempSubdirectory("agentic-shallow-").FullName;

        public string Origin => Path.Combine(Root, "origin");

        public string Target => Path.Combine(Root, "shallow-delivery");

        private Dictionary<string, string> Environment => new()
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "gitconfig"), ["GIT_CONFIG_COUNT"] = "0",
            ["GIT_AUTHOR_NAME"] = "Test Author", ["GIT_COMMITTER_NAME"] = "Test Author",
            ["GIT_AUTHOR_EMAIL"] = "test@example.invalid", ["GIT_COMMITTER_EMAIL"] = "test@example.invalid",
        };

        public static async Task<ShallowFixture> CreateAsync()
        {
            var fixture = new ShallowFixture(AgenticCli.Command("worktree-state"), TestContext.Current.CancellationToken);
            try
            {
                Directory.CreateDirectory(fixture.Origin);
                File.WriteAllText(Path.Combine(fixture.Root, "gitconfig"), "[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n");
                await fixture.Git(fixture.Origin, "init", "--initial-branch=trunk", "--template=");
                File.WriteAllText(Path.Combine(fixture.Origin, ".gitignore"), "*.local\n");
                await fixture.Change(fixture.Origin, "base.txt", "commit 1");
                await fixture.Git(fixture.Origin, "branch", "older-ancestor");
                await fixture.Change(fixture.Origin, "middle.txt", "commit 2");
                await fixture.Git(fixture.Origin, "switch", "-c", "delivery");
                await fixture.Change(fixture.Origin, "tip.txt", "commit 3");

                var originUri = new Uri(fixture.Origin).AbsoluteUri;
                await fixture.Git(fixture.Root, "clone", "--depth=1", "--branch", "delivery", "--single-branch", originUri, fixture.Target);
                // Fetch older-ancestor at depth=1 so its commit exists locally without any connecting parent chain to delivery.
                await fixture.Git(fixture.Target, "fetch", "--depth=1", "origin", "refs/heads/older-ancestor:refs/remotes/origin/older-ancestor");
                // Create a local trunk ref at the shallow delivery tip's independent ref for protected-ref testing.
                await fixture.Git(fixture.Target, "branch", "trunk", "origin/older-ancestor");
                await fixture.Git(fixture.Target, "update-ref", "refs/remotes/local/trunk", await fixture.Ref("trunk"));
                await fixture.Git(fixture.Target, "symbolic-ref", "refs/remotes/local/HEAD", "refs/remotes/local/trunk");

                Assert.Equal("true", (await fixture.Git(fixture.Target, "rev-parse", "--is-shallow-repository")).Line);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public async Task<string> Add(string branch, string name, string start = "delivery")
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await Git(Target, "worktree", "add", "-b", branch, "--", path, start);
            return path;
        }

        public async Task Change(string path, string name, string value)
        {
            File.WriteAllText(Path.Combine(path, name), value);
            await Git(path, "add", "--all");
            await Git(path, "commit", "-m", $"change {name}");
        }

        public async Task Merge(string branch, string mode) =>
            await Git(Target, "merge", mode, "--no-edit", "--no-autostash", "--no-overwrite-ignore", await Ref(branch));

        public async Task<string> Ref(string branch) => (await Git(Target, "rev-parse", "--verify", $"refs/heads/{branch}")).Line;

        public async Task<Git.Result> Git(string path, params string[] arguments)
        {
            var result = await global::Git.RunAsync(path, token, arguments, probe: true, environment: Environment);
            return result.Code == 0 ? result : throw new InvalidOperationException($"git {arguments[0]} exited {result.Code}: {result.Error}");
        }

        public async Task<JsonElement> InspectSource(string selector)
        {
            var result = await RunTool(0, "inspect", Target, selector);
            return result.GetProperty("sources")[0];
        }

        public async Task Gate(string branch, string path, string tip, string? blocker = null)
        {
            var result = await RunTool(blocker is null ? 0 : 1, "cleanup-check", Target, "refs/heads/delivery", await Ref("delivery"),
                $"refs/heads/{branch}", tip, path, "refs/heads/trunk");
            Assert.True(
                result.GetProperty("gitEligible").GetBoolean() == (blocker is null)
                && (blocker is null || result.GetProperty("blockers").EnumerateArray().Any(entry => entry.GetString() == blocker)),
                $"Expected {blocker ?? "eligible"} for {branch}: {result}");
        }

        public async Task<string[]> GateBlockers(string branch, string path, string tip)
        {
            var result = await RunTool(1, "cleanup-check", Target, "refs/heads/delivery", await Ref("delivery"),
                $"refs/heads/{branch}", tip, path, "refs/heads/trunk");
            Assert.False(result.GetProperty("gitEligible").GetBoolean());
            return result.GetProperty("blockers").EnumerateArray().Select(entry => entry.GetString()!).ToArray();
        }

        private async Task<JsonElement> RunTool(int expectedCode, params string[] arguments)
        {
            var info = global::Git.CreateStartInfo(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", Target, [.. app, .. arguments, "--quiet"]);
            foreach (var (key, value) in Environment)
            {
                info.Environment[key] = value;
            }

            var result = await global::Git.RunProcessAsync(info, token);
            Assert.True(result.Code == expectedCode, $"{arguments[0]}: expected exit {expectedCode}, got {result.Code}. {result.Output} {result.Error}");
            using var document = JsonDocument.Parse(result.Output);
            return document.RootElement.Clone();
        }

        public void Dispose()
        {
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", options))
                {
                    file.IsReadOnly = false;
                }

                Directory.Delete(Root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
