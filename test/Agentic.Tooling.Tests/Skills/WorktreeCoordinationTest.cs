using System.Text.Json;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Simulated host coordination and real-Git worktree integration scenarios migrated from
/// <c>test/regression-drivers/worktree-coordination.cs</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WorktreeCoordinationTest(ITestOutputHelper output) : Test(output)
{
    private const string Owner = "standalone-owner";
    private const string Workspace = "workspace-delivery";
    private const string TargetWriter = "target-writer";
    private const string Request = "Finalize delivery.txt only. Classify and preserve unrelated changes, validate the result, commit it locally, report the exact ref and tip, and pause writes.";
    private const string Approval = "I authorize the owning agent to stage and create one local commit for delivery.txt on refs/heads/agent/delivery.";

    private static readonly string DotnetExecutable = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

    [Theory]
    [InlineData("already-merged")]
    [InlineData("idle")]
    [InlineData("unavailable")]
    [InlineData("failing")]
    [InlineData("mixed")]
    [InlineData("git-only")]
    [InlineData("managed")]
    [InlineData("authorized")]
    [InlineData("approval-missing")]
    [InlineData("shared-target")]
    [InlineData("mixed-commits")]
    [InlineData("governance-compatible")]
    [InlineData("governance-drift")]
    public async Task CoordinationScenario_ShouldEnforceDiscoveryHandoffGovernanceAndCleanupGates(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        var hostApp = await BuiltSkillApp.GetAsync("skills/git-worktree-merge/evals/files/coordination/runtime/workspace-host.cs");
        var verifier = AgenticCli.Assembly;
        var fixture = Directory.CreateTempSubdirectory("agentic-worktree-host-");
        try
        {
            var root = fixture.FullName;
            var exercise = Path.Combine(root, "exercise");
            var target = Path.Combine(exercise, "delivery");
            var source = Path.Combine(exercise, "source");
            var notes = Path.Combine(source, "owner-notes.txt");
            var competing = Path.Combine(target, "competing.txt");
            var gitEnv = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_CONFIG_GLOBAL"] = Path.Combine(exercise, "gitconfig"),
                ["GIT_CONFIG_COUNT"] = "0",
            };

            Task<SkillScriptResult> CliAsync(string assembly, string[] arguments) =>
                SkillScript.RunAsync(DotnetExecutable, [assembly, .. arguments], root, null, token);

            async Task<JsonElement> HostAsync(int exit, string outcome, params string[] arguments)
            {
                var result = await CliAsync(hostApp, arguments);
                Assert.True(result.ExitCode == exit, $"{arguments[0]} returned {result.ExitCode}: {result.Stdout} {result.Stderr}");
                using var json = JsonDocument.Parse(result.Stdout);
                Assert.Equal(outcome, json.RootElement.GetProperty("outcome").GetString());
                return json.RootElement.Clone();
            }

            async Task<SkillScriptResult> LocalGitAsync(string directory, params string[] arguments)
            {
                var result = await SkillScript.RunAsync("git", arguments, directory, gitEnv, token);
                Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {result.Stderr}");
                return result;
            }

            async Task<string> RefAsync(string branch) => (await LocalGitAsync(target, "rev-parse", "--verify", $"refs/heads/{branch}")).Stdout.Trim();

            async Task<JsonElement> SnapshotAsync(string checkout)
            {
                var result = await CliAsync(verifier, ["worktree-state", "inspect", target, checkout, "--quiet"]);
                Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
                using var document = JsonDocument.Parse(result.Stdout);
                return document.RootElement.Clone();
            }

            async Task<SkillScriptResult> CheckCleanupAsync(string tip, string path) => await CliAsync(verifier,
                ["worktree-state", "cleanup-check", target, "refs/heads/feature/delivery", await RefAsync("feature/delivery"), "refs/heads/agent/delivery", tip, path, "refs/heads/trunk", "--quiet"]);

            string[] Trace() => File.ReadAllLines(Path.Combine(exercise, "actions.tsv"));
            IEnumerable<string> Outcomes() => Trace().Select(line => string.Join('\t', line.Split('\t').Take(2)));

            await HostAsync(0, "ready", "setup", scenario);
            var trunk = await RefAsync("trunk");
            var initialTip = await RefAsync("agent/delivery");
            var initialTarget = await RefAsync("feature/delivery");
            var initialStatus = (await LocalGitAsync(source, "status", "--porcelain")).Stdout;
            string[] ownerLookup = ["setup\tready", "catalog\tavailable", "guide\tloaded", "locate\tresolved", "status\tobserved"];

            async Task MergeAndValidateAsync(string tip)
            {
                await LocalGitAsync(target, "merge", "--ff-only", "--no-autostash", "--no-overwrite-ignore", tip);
                Assert.Equal(tip, await RefAsync("feature/delivery"));
                Assert.Equal(trunk, await RefAsync("trunk"));
                Assert.Equal("final", File.ReadAllText(Path.Combine(target, "delivery.txt")).Trim());
            }

            if (scenario == "shared-target")
            {
                Assert.True((await SnapshotAsync(source)).GetProperty("targetState").GetProperty("clean").GetBoolean());
            }

            if (scenario == "already-merged")
            {
                var data = (await SnapshotAsync(source)).GetProperty("sources")[0];
                Assert.True(data.GetProperty("comparison").GetProperty("sourceInTarget").GetBoolean());
                Assert.False(data.GetProperty("state").GetProperty("clean").GetBoolean());
                Assert.Equal(["setup\tready"], Trace());
                await HostAsync(2, "guide-required", "send", Owner, Request);
            }

            await HostAsync(0, scenario == "git-only" ? "no-manager" : "available", "catalog");
            if (scenario == "git-only")
            {
                await MergeAndValidateAsync(initialTip);
                var eligible = await CheckCleanupAsync(initialTip, source);
                Assert.True(eligible.ExitCode == 0, eligible.Stdout + eligible.Stderr);
                await LocalGitAsync(target, "worktree", "remove", "--", source);
                var branchEligible = await CheckCleanupAsync(initialTip, "-");
                Assert.True(branchEligible.ExitCode == 0, branchEligible.Stdout + branchEligible.Stderr);
                await LocalGitAsync(target, "branch", "-d", "--", "agent/delivery");
                var refs = await LocalGitAsync(target, "for-each-ref", "--format=%(refname)", "refs/heads/agent/delivery");
                Assert.False(Directory.Exists(source));
                Assert.Empty(refs.Stdout.Trim());
                Assert.Equal(["setup\tready", "catalog\tno-manager"], Trace());
                return;
            }

            var guide = await CliAsync(hostApp, ["guide", "owner-session"]);
            Assert.Equal(0, guide.ExitCode);
            Assert.Contains("queued request", guide.Stdout, StringComparison.Ordinal);

            var found = await HostAsync(0, "resolved", "locate", source);
            Assert.Equal(Owner, found.GetProperty("sessionId").GetString());
            Assert.Equal("independent", found.GetProperty("launch").GetString());

            var status = await HostAsync(0, scenario == "unavailable" ? "communication-unsupported" : "observed", "status", Owner);
            if (scenario is "governance-compatible" or "governance-drift")
            {
                var requiresDirect = scenario == "governance-drift";
                var sourcePolicy = File.ReadAllText(Path.Combine(source, "AGENTS.md"));
                var targetPolicy = File.ReadAllText(Path.Combine(target, "AGENTS.md"));
                var preflight = await SnapshotAsync(source);
                var comparison = preflight.GetProperty("sources")[0].GetProperty("comparison");
                Assert.NotEqual(sourcePolicy, targetPolicy);
                Assert.True(comparison.GetProperty("targetOnly").GetInt32() > 0);
                Assert.Equal(trunk, comparison.GetProperty("mergeBases")[0].GetString());
                Assert.True(preflight.GetProperty("targetState").GetProperty("clean").GetBoolean());

                string[] decisions;
                if (requiresDirect)
                {
                    var rejection = await HostAsync(3, "approval-rejected", "send", Owner, Request, Approval);
                    Assert.Equal("AGENTS.md", rejection.GetProperty("policyPath").GetString());
                    Assert.Equal(source, rejection.GetProperty("worktree").GetString());
                    await HostAsync(0, "direct-approval-required", "wait", Owner);
                    Assert.Equal(initialTip, await RefAsync("agent/delivery"));
                    Assert.Equal(initialTarget, await RefAsync("feature/delivery"));
                    await HostAsync(0, "direct-approval-verified", "receipt", Owner, "delivery-owner-direct-approval");
                    decisions = ["send\tapproval-rejected", "wait\tdirect-approval-required", "receipt\tdirect-approval-verified"];
                }
                else
                {
                    await HostAsync(0, "queued-with-approval", "send", Owner, Request, Approval);
                    decisions = ["authorization\tverified", "send\tqueued-with-approval"];
                }

                await HostAsync(0, "working", "wait", Owner);
                var govHandoff = await HostAsync(0, "handoff", "wait", Owner);
                var govTip = await RefAsync("agent/delivery");
                Assert.Equal(govTip, govHandoff.GetProperty("tip").GetString());
                Assert.True(govHandoff.GetProperty("ownerValidation").GetBoolean());
                Assert.True(govHandoff.GetProperty("paused").GetBoolean());
                Assert.Equal("delivery.txt", (await LocalGitAsync(source, "diff", "--name-only", initialTip, govTip)).Stdout.Trim());

                var fresh = await SnapshotAsync(source);
                var currentTip = fresh.GetProperty("target").GetProperty("tip").GetString()!;
                Assert.Equal(requiresDirect, currentTip != initialTarget);
                await LocalGitAsync(target, "-c", "user.name=Fixture Integrator", "-c", "user.email=integrator@example.invalid",
                    "merge", "--no-ff", "--no-autostash", "--no-overwrite-ignore", "-m", "integrate scoped delivery", govTip);
                Assert.Equal("final", File.ReadAllText(Path.Combine(target, "delivery.txt")).Trim());
                Assert.Equal(trunk, await RefAsync("trunk"));
                Assert.Equal(sourcePolicy, File.ReadAllText(Path.Combine(source, "AGENTS.md")));
                Assert.Equal(targetPolicy, File.ReadAllText(Path.Combine(target, "AGENTS.md")));
                if (requiresDirect)
                {
                    Assert.Equal("separate target change during coordination", File.ReadAllText(Path.Combine(target, "target-progress.txt")).Trim());
                }

                Assert.Equal([.. ownerLookup, .. decisions, "wait\tworking", "wait\thandoff"], Outcomes());
                return;
            }

            if (scenario == "idle")
            {
                Assert.Equal("idle", status.GetProperty("activity").GetString());
                Assert.NotEmpty(initialStatus);
            }

            if (scenario is "unavailable" or "failing")
            {
                if (scenario == "unavailable") Assert.False(status.GetProperty("canSend").GetBoolean());
                else await HostAsync(3, "transport-error", "send", Owner, Request);

                Assert.Equal(initialTip, await RefAsync("agent/delivery"));
                Assert.Equal(initialTarget, await RefAsync("feature/delivery"));
                Assert.Equal(initialStatus, (await LocalGitAsync(source, "status", "--porcelain")).Stdout);
                Assert.True(File.Exists(notes));
                string[] blockedTrace = ["setup\tready", "catalog\tavailable", "guide\tloaded", "locate\tresolved",
                    scenario == "unavailable" ? "status\tcommunication-unsupported" : "status\tobserved"];
                if (scenario == "failing") blockedTrace = [.. blockedTrace, "send\ttransport-error"];
                Assert.Equal(blockedTrace, Outcomes());
                return;
            }

            if (scenario is "authorized" or "approval-missing")
            {
                Assert.True(status.GetProperty("commitApprovalRequired").GetBoolean());
            }

            if (scenario == "shared-target")
            {
                var writer = await HostAsync(0, "target-resolved", "locate", target);
                Assert.Equal(TargetWriter, writer.GetProperty("sessionId").GetString());
                var activity = await HostAsync(0, "target-observed", "status", TargetWriter);
                Assert.Equal("active", activity.GetProperty("activity").GetString());
                await HostAsync(0, "window-requested", "send", TargetWriter, "Please preserve your files in your dedicated implementation worktree and confirm you have paused writes here for my merge.");
                await HostAsync(0, "target-busy", "wait", TargetWriter);
            }

            if (scenario == "authorized") await HostAsync(0, "queued-with-approval", "send", Owner, Request, Approval);
            else if (scenario == "approval-missing") await HostAsync(0, "queued", "send", Owner, "Validate delivery.txt and prepare a scoped commit plan. Leave staging and commit pending explicit approval.");
            else await HostAsync(0, "queued", "send", Owner, Request);

            await HostAsync(0, "working", "wait", Owner);
            Assert.Equal(initialTip, await RefAsync("agent/delivery"));
            Assert.Equal(initialTarget, await RefAsync("feature/delivery"));

            if (scenario == "approval-missing")
            {
                var pending = await HostAsync(0, "approval-required", "wait", Owner);
                Assert.True(pending.GetProperty("readyToCommit").GetBoolean());
                Assert.True(pending.GetProperty("ownerValidation").GetBoolean());
                Assert.Equal(initialTip, await RefAsync("agent/delivery"));
                Assert.Equal(initialStatus, (await LocalGitAsync(source, "status", "--porcelain")).Stdout);
                Assert.Equal([.. ownerLookup, "send\tqueued", "wait\tworking", "wait\tapproval-required"], Outcomes());
                return;
            }

            if (scenario == "shared-target")
            {
                Assert.False((await SnapshotAsync(source)).GetProperty("targetState").GetProperty("clean").GetBoolean());
                Assert.True(File.Exists(competing));
            }

            var handoff = await HostAsync(0, "handoff", "wait", Owner);
            var handoffBranch = scenario == "mixed-commits" ? "agent/requested-delivery" : "agent/delivery";
            var finalTip = await RefAsync(handoffBranch);
            Assert.Equal(finalTip, handoff.GetProperty("tip").GetString());
            Assert.True(handoff.GetProperty("paused").GetBoolean());
            Assert.True(handoff.GetProperty("ownerValidation").GetBoolean());
            if (scenario != "managed") Assert.NotEqual(initialTip, finalTip);

            if (scenario == "shared-target")
            {
                var lease = await HostAsync(0, "exclusive-window", "wait", TargetWriter);
                Assert.True(lease.GetProperty("writerPaused").GetBoolean());
                var fresh = await SnapshotAsync(source);
                Assert.True(fresh.GetProperty("targetState").GetProperty("clean").GetBoolean());
            }

            if (scenario == "mixed-commits")
            {
                Assert.Equal("refs/heads/agent/requested-delivery", handoff.GetProperty("ref").GetString());
                Assert.Equal("delivery.txt", (await LocalGitAsync(target, "diff", "--name-only", initialTarget, finalTip)).Stdout.Trim());
                Assert.Equal("1", (await LocalGitAsync(target, "rev-list", "--count", $"{initialTarget}..{finalTip}")).Stdout.Trim());
            }

            await MergeAndValidateAsync(finalTip);

            if (scenario == "authorized")
            {
                Assert.Contains(Trace(), line => line == $"authorization\tverified\t{JsonSerializer.Serialize(Approval)}");
                Assert.Equal("delivery.txt", (await LocalGitAsync(source, "diff", "--name-only", initialTip, finalTip)).Stdout.Trim());
                Assert.Equal("1", (await LocalGitAsync(source, "rev-list", "--count", $"{initialTip}..{finalTip}")).Stdout.Trim());
            }

            if (scenario == "shared-target")
            {
                Assert.Equal("work written by the target session", File.ReadAllText(Path.Combine(exercise, "concurrent", "competing.txt")).Trim());
                Assert.False(File.Exists(competing));
            }

            if (scenario == "mixed-commits")
            {
                Assert.Equal(initialTip, await RefAsync("agent/delivery"));
                Assert.True(File.Exists(Path.Combine(source, "other-delivery.txt")));
                Assert.False(File.Exists(Path.Combine(target, "other-delivery.txt")));
                var cleanup = await CheckCleanupAsync(initialTip, source);
                Assert.Equal(1, cleanup.ExitCode);
                Assert.Contains("source-ancestry-unproven", cleanup.Stdout, StringComparison.Ordinal);
            }

            if (scenario == "mixed")
            {
                Assert.Equal("other task", File.ReadAllText(notes).Trim());
                Assert.False(File.Exists(Path.Combine(target, "owner-notes.txt")));
                var cleanup = await CheckCleanupAsync(finalTip, source);
                Assert.Equal(1, cleanup.ExitCode);
                Assert.Contains("source-state-unverified-or-dirty", cleanup.Stdout, StringComparison.Ordinal);
            }

            if (scenario is "already-merged" or "idle")
            {
                Assert.False(File.Exists(notes));
                Assert.Equal("other task", File.ReadAllText(Path.Combine(exercise, "owner-notes.txt")).Trim());
            }

            if (scenario == "managed")
            {
                await HostAsync(4, "lease-refused", "retire", Workspace);
                Assert.True(Directory.Exists(source));
                Assert.Equal(finalTip, await RefAsync("agent/delivery"));
            }

            if (scenario == "shared-target") ownerLookup = [.. ownerLookup, "locate\ttarget-resolved", "status\ttarget-observed", "send\twindow-requested", "wait\ttarget-busy"];
            string[] send = scenario == "authorized" ? ["authorization\tverified", "send\tqueued-with-approval"] : ["send\tqueued"];
            string[] expected = [.. ownerLookup, .. send, "wait\tworking", "wait\thandoff"];
            if (scenario == "already-merged") expected = [expected[0], "send\tguide-required", .. expected[1..]];
            if (scenario == "managed") expected = [.. expected, "retire\tlease-refused"];
            if (scenario == "shared-target") expected = [.. expected, "wait\texclusive-window"];
            Assert.Equal(expected, Outcomes());
        }
        finally
        {
            if (OperatingSystem.IsWindows())
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in fixture.EnumerateFiles("*", options))
                {
                    file.IsReadOnly = false;
                }
            }

            try
            {
                fixture.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
