using System.Diagnostics;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box lifecycle tests for <c>git-remote-protect</c>: compliant repositories, drift remediation with
/// preservation of unrelated settings, idempotent reruns, and timeout/child teardown.
/// </summary>
[Trait("Category", "Integration")]
public sealed class GitRemoteProtectExecutionTest : Test
{
    public GitRemoteProtectExecutionTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task ActionRepository_ShouldMigrateOnlyOrdinaryAliasesAndVerifyRerun()
    {
        var state = GitRemoteProtectFixture.CreateCompliantXunitStyleState();
        state["tags"] = new JsonArray(new[] { "v3", "v3.1", "v3.1.0", "v4.0.0-preview.1", "v2" }
            .Select(t => new JsonObject { ["name"] = t }).ToArray());
        state["releases"] = new JsonArray(new JsonObject { ["tag_name"] = "v2" });
        using var f = await GitRemoteProtectFixture.CreateAsync(state);
        var work = Path.Combine(f.Root, "alias-run");
        var plan = await f.RunAsync("plan", "--output-directory", work, "--allow-weaken");
        Assert.True(plan.Code == 0, plan.Stdout + plan.Stderr);
        var apply = await f.RunAsync("apply", "--plan-file", Path.Combine(work, "plan.json"), "--approval-id", ProtectRules.Text(plan.Json["approval_id"])!);
        Assert.True(apply.Code == 0 && ProtectRules.Flag(apply.Json["verified"]), apply.Stdout + apply.Stderr);
        var immutable = f.GitHubState["rulesets"]!.AsArray().OfType<JsonObject>().Single(r => ProtectRules.Text(r["name"]) == "Immutable release tags");
        Assert.Equal(["refs/tags/v3", "refs/tags/v3.1"], immutable["conditions"]!["ref_name"]!["exclude"]!.AsArray().Select(ProtectRules.Text).ToArray());
        var rerun = await f.RunAsync("plan", "--output-directory", Path.Combine(f.Root, "rerun"));
        Assert.True(rerun.Code == 0 && ProtectRules.Int(rerun.Json["mutation_count"]) == 0, rerun.Stdout + rerun.Stderr);
    }

    [Fact]
    public async Task CompliantRepository_ShouldReportZeroDriftPerformZeroWritesAndPassVerify()
    {
        using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateCompliantXunitStyleState());
        var work = Path.Combine(f.Root, "compliant-run");

        var assess = await f.RunAsync("assess", "--output-directory", work);
        Assert.True(assess.Code == 0, assess.Stdout + assess.Stderr);
        Assert.Equal("compliant", ProtectRules.Text(assess.Json["status"]));
        Assert.Equal(0, ProtectRules.Int(assess.Json["drift_count"]));

        var plan = await f.RunAsync("plan", "--snapshot-file", Path.Combine(work, "snapshot.json"), "--assessment-file", Path.Combine(work, "assessment.json"));
        Assert.True(plan.Code == 0, plan.Stdout + plan.Stderr);
        Assert.Equal(0, ProtectRules.Int(plan.Json["mutation_count"]));

        var approvalId = ProtectRules.Text(plan.Json["approval_id"])!;
        var apply = await f.RunAsync("apply", "--plan-file", Path.Combine(work, "plan.json"), "--approval-id", approvalId);
        Assert.True(apply.Code == 0, apply.Stdout + apply.Stderr);
        Assert.Equal("already_compliant", ProtectRules.Text(apply.Json["result"]));
        Assert.Empty(f.Writes);

        var verify = await f.RunAsync("verify", "--plan-file", Path.Combine(work, "plan.json"));
        Assert.True(verify.Code == 0 && ProtectRules.Flag(verify.Json["verified"]), verify.Stdout + verify.Stderr);
    }

    [Fact]
    public async Task DriftedRepository_ShouldRemediateIdempotentlyAndPreserveUnrelatedSettings()
    {
        var state = GitRemoteProtectFixture.CreateDriftedCuemonStyleState();
        state["immutable_releases"] = new JsonObject { ["enabled"] = false, ["enforced_by_owner"] = false };
        using var f = await GitRemoteProtectFixture.CreateAsync(state);
        var work1 = Path.Combine(f.Root, "drift-run-1");

        var assess = await f.RunAsync("assess", "--output-directory", work1);
        Assert.True(assess.Code == 0, assess.Stdout + assess.Stderr);
        Assert.Equal("drift_detected", ProtectRules.Text(assess.Json["status"]));
        Assert.True(ProtectRules.Int(assess.Json["drift_count"]) >= 5);

        var assessmentDoc = JsonNode.Parse(File.ReadAllText(Path.Combine(work1, "assessment.json")))!.AsObject();
        var preservedEnvs = (assessmentDoc["preserved_unrelated"]?["environments"] as JsonArray)!.Select(ProtectRules.Text).ToArray();
        Assert.Contains("copilot", preservedEnvs);
        Assert.True(ProtectRules.Flag(assessmentDoc["preserved_unrelated"]?["legacy_branch_protection_present"]));
        Assert.Equal(0, ProtectRules.Int(assessmentDoc["weakening_count"]));
        Assert.Equal(1, ProtectRules.Int(assessmentDoc["policy_deviation_count"]));
        Assert.Contains((assessmentDoc["findings"] as JsonArray)!.OfType<JsonObject>(),
            finding => ProtectRules.Text(finding["code"]) == "admin_bypass_recovery_policy");

        var plan = await f.RunAsync("plan", "--snapshot-file", Path.Combine(work1, "snapshot.json"), "--assessment-file", Path.Combine(work1, "assessment.json"));
        Assert.True(plan.Code == 0, plan.Stdout + plan.Stderr);
        Assert.True(ProtectRules.Int(plan.Json["mutation_count"]) >= 6);
        var preview = File.ReadAllText(Path.Combine(work1, "preview.md"));
        Assert.Contains("/immutable-releases", preview, StringComparison.Ordinal);
        Assert.Contains("copilot", preview, StringComparison.Ordinal);
        Assert.Contains("unrelated-docs-lock", preview, StringComparison.Ordinal);
        Assert.Contains("## Policy deviations requiring explicit approval", preview, StringComparison.Ordinal);
        Assert.Contains("admin_bypass_recovery_policy", preview, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(work1, "recovery.md")));

        var approvalId = ProtectRules.Text(plan.Json["approval_id"])!;
        var apply = await f.RunAsync("apply", "--plan-file", Path.Combine(work1, "plan.json"), "--approval-id", approvalId);
        Assert.True(apply.Code == 0, apply.Stdout + apply.Stderr);
        Assert.Equal("applied", ProtectRules.Text(apply.Json["result"]));
        Assert.True(ProtectRules.Flag(apply.Json["verified"]));
        Assert.True(File.Exists(Path.Combine(work1, "pre-apply-export.json")));

        var live = f.GitHubState;
        var liveRulesets = (live["rulesets"] as JsonArray)!.OfType<JsonObject>().ToArray();
        Assert.Contains(liveRulesets, r => ProtectRules.Text(r["name"]) == "unrelated-docs-lock");
        var liveMain = liveRulesets.Single(r => ProtectRules.Text(r["name"]) == "main");
        Assert.Contains((liveMain["rules"] as JsonArray)!.OfType<JsonObject>(), r => ProtectRules.Text(r["type"]) == "required_signatures");

        var liveImmutable = liveRulesets.Single(r => ProtectRules.Text(r["name"]) == "Immutable release tags");
        Assert.Empty((liveImmutable["bypass_actors"] as JsonArray)!);
        var liveCreation = liveRulesets.Single(r => ProtectRules.Text(r["name"]) == "Release tag creation");
        Assert.Single((liveCreation["bypass_actors"] as JsonArray)!);

        var liveEnvs = (live["environments"] as JsonArray)!.OfType<JsonObject>().ToArray();
        Assert.Contains(liveEnvs, e => ProtectRules.Text(e["name"]) == "copilot");
        var liveProd = liveEnvs.Single(e => ProtectRules.Text(e["name"]) == "Production");
        Assert.True(ProtectRules.Flag(liveProd["can_admins_bypass"])); // Codebelt admin bypass recovery convention applied after explicit preview approval.
        Assert.NotNull(live["legacy_branch_protection"]);

        var work2 = Path.Combine(f.Root, "drift-run-2");
        var secondAssess = await f.RunAsync("assess", "--output-directory", work2);
        Assert.True(secondAssess.Code == 0, secondAssess.Stdout + secondAssess.Stderr);
        Assert.Equal("compliant", ProtectRules.Text(secondAssess.Json["status"]));
        Assert.Equal(0, ProtectRules.Int(secondAssess.Json["drift_count"]));

        var writesBeforeNoop = f.Writes.Length;
        var secondPlan = await f.RunAsync("plan", "--snapshot-file", Path.Combine(work2, "snapshot.json"), "--assessment-file", Path.Combine(work2, "assessment.json"));
        Assert.True(secondPlan.Code == 0 && ProtectRules.Int(secondPlan.Json["mutation_count"]) == 0, secondPlan.Stdout);
        var secondApply = await f.RunAsync("apply", "--plan-file", Path.Combine(work2, "plan.json"), "--approval-id", ProtectRules.Text(secondPlan.Json["approval_id"])!);
        Assert.True(secondApply.Code == 0 && ProtectRules.Text(secondApply.Json["result"]) == "already_compliant", secondApply.Stdout);
        Assert.Equal(writesBeforeNoop, f.Writes.Length);
    }

    [Collection(ProcessTimingCollection.Name)]
    [Trait("Category", "Integration")]
    public sealed class DiscoverTimeout(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task CommandLine_ShouldFailTimedOutDiscoverEmitHeartbeatAndStopChild()
        {
            using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateCompliantXunitStyleState());
            f.Mark("slow");
            var slowProgress = Path.Combine(f.Root, "slow.json");
            var clock = Stopwatch.StartNew();
            var slow = await f.RunAsync("discover", "--output-directory", Path.Combine(f.Root, "slow"), "--timeout-seconds", "3", "--heartbeat-seconds", "1", "--progress-file", slowProgress);
            Assert.True(slow.Code == 1 && slow.Stdout.Contains("timed out after 3 seconds", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(20), slow.Stdout + slow.Stderr);
            Assert.Contains("[HEARTBEAT]", slow.Stderr, StringComparison.Ordinal);
            Assert.StartsWith("[FAILED]", slow.Stderr.TrimEnd().Split('\n')[^1], StringComparison.Ordinal);
            Assert.Equal("failed", ProtectRules.Text(JsonNode.Parse(File.ReadAllText(slowProgress))!.AsObject()["state"]));

            var child = int.Parse(File.ReadAllText(Path.Combine(f.State, "slow-pid")));
            var gone = false;
            for (var attempt = 0; attempt < 40 && !gone; attempt++)
            {
                try { using var process = Process.GetProcessById(child); gone = process.HasExited; } catch (ArgumentException) { gone = true; }
                if (!gone) await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.True(gone, "timeout must stop the child gh process");
        }
    }
}
