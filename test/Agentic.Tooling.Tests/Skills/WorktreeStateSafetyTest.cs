using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.WorktreeStateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The worktree-state verifier refuses unsafe cleanup (dirty sources, private history, ambiguity, protected refs, locks) and
/// keeps its machine contract: lossless paths, distinct exit codes, JSON on stdout and progress on stderr and in a file.
/// </summary>
[Trait("Category", "Integration")]
public class WorktreeStateSafetyTest : Test
{
    public WorktreeStateSafetyTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task DirtyAndPrivateHistory_ShouldBlockCleanupForEveryUnverifiedSourceState()
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/dirty", "dirty");
        await f.Change(source, "proposal.txt", "published part");
        await f.Merge("agent/dirty", "--ff-only");
        var tip = await f.Ref("agent/dirty");
        File.WriteAllText(Path.Combine(source, "proposal.txt"), "index change");
        await f.Git(source, "add", "--", "proposal.txt");
        File.WriteAllText(Path.Combine(source, "proposal.txt"), "worktree change");
        File.WriteAllText(Path.Combine(source, "draft.txt"), "untracked");
        File.WriteAllText(Path.Combine(source, "ignored.local"), "ignored valuable data");
        var delivery = Source(await f.Inspect("agent/dirty"));
        var status = delivery.GetProperty("state").GetProperty("status");
        Assert.True(InTarget(delivery), "the source is reachable");
        Assert.False(delivery.GetProperty("state").GetProperty("clean").GetBoolean(), "reachability does not imply clean or complete");
        Assert.StartsWith("1 MM ", status[0].GetString(), StringComparison.Ordinal);
        Assert.True(Has(status, "? draft.txt"), "untracked state is reported");
        await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
        await f.Git(source, "restore", "--source=HEAD", "--staged", "--worktree", "proposal.txt");
        File.Delete(Path.Combine(source, "draft.txt"));
        await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
        File.Delete(Path.Combine(source, "ignored.local"));
        await f.Git(source, "update-index", "--assume-unchanged", "proposal.txt");
        Assert.True(Source(await f.Inspect("agent/dirty")).GetProperty("state").GetProperty("hasHiddenIndexEntries").GetBoolean(), "hidden index flags are detected");
        await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
        await f.Git(source, "update-index", "--no-assume-unchanged", "proposal.txt");
        await f.Git(source, "switch", "--detach");
        await f.Change(source, "orphan.txt", "only in the worktree HEAD reflog");
        var orphan = (await f.Git(source, "rev-parse", "HEAD")).Line;
        await f.Git(source, "switch", "agent/dirty");
        await f.Gate("agent/dirty", source, tip, "unreferenced-worktree-history");
        await f.Git(f.Target, "update-ref", "--create-reflog", "refs/heads/branch-only", orphan);
        await f.Git(f.Target, "update-ref", "refs/heads/branch-only", tip, orphan);
        await f.Gate("branch-only", "-", tip, "unreferenced-source-branch-history");
        var privateHead = await f.Add("agent/private-head", "private-head");
        await f.Git(privateHead, "update-ref", "ORIG_HEAD", orphan);
        await f.Gate("agent/private-head", privateHead, tip, "unreferenced-worktree-history");
        await f.Git(source, "bisect", "start");
        Assert.True(Has(Source(await f.Inspect("agent/dirty")).GetProperty("state").GetProperty("operations"), "BISECT_START"), "non-merge Git operation is distinguished");
        await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
    }

    [Fact]
    public async Task AmbiguityAndCleanupFailure_ShouldRefuseProtectedLockedAndAmbiguousSources()
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/work", "one/same");
        var other = await f.Add("agent/other", "two/same");
        var candidates = await f.Inspect("same", "agent/work", other);
        Assert.Equal("ambiguous", Source(candidates).GetProperty("resolution").GetString());
        var secondId = Source(candidates, 2).GetProperty("worktree").GetProperty("id").GetString();
        Assert.True(secondId is not null && secondId != "same", "Git assigns a distinct worktree ID");
        Assert.Equal("resolved", Source(await f.Inspect(secondId!)).GetProperty("resolution").GetString());
        await f.Change(source, "delivered.txt", "delivered");
        await f.Merge("agent/work", "--ff-only");
        var tip = await f.Ref("agent/work");
        await f.Gate("trunk", "-", await f.Ref("trunk"), "protected-source");
        await f.Gate("delivery", f.Target, tip, "protected-worktree");
        await f.Gate("agent/work", source, tip);
        await f.Git(f.Target, "worktree", "lock", "--reason", "simulated external lock", "--", source);
        var removal = await f.TryGit(f.Target, "worktree", "remove", "--", source);
        Assert.NotEqual(0, removal.Code);
        Assert.True(InTarget(Source(await f.Inspect("agent/work"))), "Git integration survives a removal failure");
        await f.Gate("agent/work", source, tip, "locked-or-prunable-worktree");
        Assert.True(Directory.Exists(source) && Directory.Exists(other), "no forced or cascading removal");
    }

    [Fact]
    public async Task MachineOutput_ShouldKeepPathsLosslessAndSeparateJsonProgressAndExitCodes()
    {
        using var f = await CreateAsync();
        var name = OperatingSystem.IsWindows() ? "contribution space æ" : "contribution\nspace æ";
        var path = await f.Add("agent/path", name);
        Assert.Equal(path, Source(await f.Inspect(path)).GetProperty("worktree").GetProperty("path").GetString());
        await f.Change(path, "unicode æ.txt", "finished");
        await f.Git(f.Target, "worktree", "remove", "--", path);
        var branchOnly = Source(await f.Inspect("refs/heads/agent/path"));
        Assert.Equal(JsonValueKind.Null, branchOnly.GetProperty("state").ValueKind);
        Assert.False(InTarget(branchOnly), "branch-only delivery is distinct from an inaccessible registered worktree");
        var detached = Path.Combine(f.Root, "detached");
        await f.Git(f.Target, "worktree", "add", "--detach", "--", detached, await f.Ref("agent/path"));
        var detachedSource = Source(await f.Inspect(detached + Path.DirectorySeparatorChar));
        Assert.Equal(JsonValueKind.Null, detachedSource.GetProperty("branch").ValueKind);
        Assert.True(detachedSource.GetProperty("state").GetProperty("clean").GetBoolean(), "explicit detached paths resolve without inventing a source branch");

        var progressPath = Path.Combine(f.Root, "inspect-progress.json");
        var command = await f.Tool("inspect", f.Target, "--no-heartbeat", "--progress-file", progressPath);
        using (JsonDocument.Parse(command.Output))
        {
        }

        Assert.Contains("[START]", command.Error, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", command.Error, StringComparison.Ordinal);
        Assert.Contains($"progressFile={progressPath}", command.Error, StringComparison.Ordinal);
        using (var progress = JsonDocument.Parse(File.ReadAllText(progressPath)))
        {
            var root = progress.RootElement;
            Assert.Equal("codebeltnet/agentic/progress/1", root.GetProperty("schema").GetString());
            Assert.Equal("worktree-state:inspect", root.GetProperty("operation").GetString());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("operationId").GetString()), "progress file records operation id");
            Assert.True(root.GetProperty("pid").GetInt32() > 0, "progress file records process id");
            Assert.Equal("succeeded", root.GetProperty("state").GetString());
            Assert.False(root.TryGetProperty("staleAfterUtc", out _), "terminal snapshot clears staleAfterUtc");
            Assert.Equal(0, root.GetProperty("outcome").GetProperty("exitCode").GetInt32());
        }

        var failProgressPath = Path.Combine(f.Root, "fail-progress.json");
        var invalid = await f.Tool("cleanup-check", f.Target, "--quiet", "--progress-file", failProgressPath);
        using (var error = JsonDocument.Parse(invalid.Output))
        {
            Assert.Equal(2, invalid.Code);
            Assert.True(error.RootElement.TryGetProperty("error", out _), "verification errors have a JSON outcome");
            Assert.Contains("[FAILED]", invalid.Error, StringComparison.Ordinal);
        }

        using (var failProgress = JsonDocument.Parse(File.ReadAllText(failProgressPath)))
        {
            Assert.Equal("failed", failProgress.RootElement.GetProperty("state").GetString());
            Assert.Equal(2, failProgress.RootElement.GetProperty("outcome").GetProperty("exitCode").GetInt32());
        }

        var foreignFile = Path.Combine(f.Root, "do-not-overwrite.txt");
        File.WriteAllText(foreignFile, "keep-me");
        var conflict = await f.Tool("inspect", f.Target, "--quiet", "--progress-file", foreignFile);
        Assert.Equal(2, conflict.Code);
        Assert.Equal("keep-me", File.ReadAllText(foreignFile));

        // Without --progress-file the run reports on stderr only and leaves nothing behind in the temporary directory.
        var privateTemp = Path.Combine(f.Root, "private-temp");
        Directory.CreateDirectory(privateTemp);
        var temp = new Dictionary<string, string> { ["TEMP"] = privateTemp, ["TMP"] = privateTemp, ["TMPDIR"] = privateTemp };
        var defaultRun = await f.ToolWith(temp, "inspect", f.Target, "--no-heartbeat");
        Assert.Equal(0, defaultRun.Code);
        Assert.Contains("[START]", defaultRun.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("progressFile=", defaultRun.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(privateTemp, "git-worktree-merge")), "an unrequested progress snapshot was written");

        // Options without a command print usage, as an empty command line does.
        var bare = await f.Tool("--quiet");
        Assert.Equal(0, bare.Code);
        Assert.Equal(string.Empty, bare.Output);
        Assert.Contains("inspect <target-directory>", bare.Error, StringComparison.Ordinal);
    }
}
