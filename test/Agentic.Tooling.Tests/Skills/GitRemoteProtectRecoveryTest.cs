using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box tests for <c>git-remote-protect</c> partial failures, idempotent retries, configuration export,
/// recovery guidance, scratch isolation, and CLI stream contracts.
/// </summary>
[Trait("Category", "Integration")]
public sealed class GitRemoteProtectRecoveryTest : Test
{
    public GitRemoteProtectRecoveryTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task PartialFailureAndRetry_ShouldRecordPartialStateInvalidateApprovalAndCompleteIdempotently()
    {
        using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateDriftedCuemonStyleState());
        var work1 = Path.Combine(f.Root, "partial-1");

        var plan1 = await f.RunAsync("plan", "--output-directory", work1);
        Assert.True(plan1.Code == 0, plan1.Stdout + plan1.Stderr);
        var totalPlanned = ProtectRules.Int(plan1.Json["mutation_count"])!.Value;
        Assert.True(totalPlanned >= 5);

        f.Mark("fail-on-write", "3");
        var failedApply = await f.RunAsync("apply", "--plan-file", Path.Combine(work1, "plan.json"), "--approval-id", ProtectRules.Text(plan1.Json["approval_id"])!);
        Assert.NotEqual(0, failedApply.Code);
        Assert.Contains("Apply failed at step 3/", failedApply.Stdout, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(work1, "approval-invalidated.json")));
        Assert.True(File.Exists(Path.Combine(work1, "pre-apply-export.json")));

        var partialResult = JsonNode.Parse(File.ReadAllText(Path.Combine(work1, "apply-result.json")))!.AsObject();
        Assert.Equal("partial_failure", ProtectRules.Text(partialResult["status"]));
        Assert.Equal(2, ProtectRules.Int(partialResult["applied_count"]));
        Assert.Equal(totalPlanned - 3, (partialResult["remaining_operations"] as JsonArray)!.Count);

        var writesBeforeReplay = f.Writes.Length;
        var replay = await f.RunAsync("apply", "--plan-file", Path.Combine(work1, "plan.json"), "--approval-id", ProtectRules.Text(plan1.Json["approval_id"])!);
        Assert.NotEqual(0, replay.Code);
        Assert.Contains("already invalidated", replay.Stdout, StringComparison.Ordinal);
        Assert.Equal(writesBeforeReplay, f.Writes.Length);

        // Simulate another operator making subsequent remote changes before our retry:
        // adding a new unrelated environment, a new unrelated ruleset, and tightening workflow permissions!
        var subsequent = f.GitHubState;
        (subsequent["environments"] as JsonArray)!.Add(new JsonObject
        {
            ["name"] = "staging-audit",
            ["can_admins_bypass"] = true,
            ["protection_rules"] = new JsonArray(),
            ["deployment_branch_policy"] = null,
        });
        (subsequent["rulesets"] as JsonArray)!.Add(new JsonObject
        {
            ["id"] = 777,
            ["name"] = "release-freeze",
            ["target"] = "branch",
            ["source_type"] = "Repository",
            ["source"] = GitRemoteProtectFixture.RepoSlug,
            ["enforcement"] = "active",
            ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("refs/heads/release/*"), ["exclude"] = new JsonArray() } },
            ["bypass_actors"] = new JsonArray(),
            ["rules"] = new JsonArray(new JsonObject { ["type"] = "deletion" }),
        });
        subsequent["actions_workflow_permissions"] = new JsonObject
        {
            ["default_workflow_permissions"] = "read",
            ["can_approve_pull_request_reviews"] = false,
        };
        f.GitHubState = subsequent;

        f.Unmark("fail-on-write");
        var work2 = Path.Combine(f.Root, "partial-2-retry");
        var plan2 = await f.RunAsync("plan", "--output-directory", work2);
        Assert.True(plan2.Code == 0, plan2.Stdout + plan2.Stderr);
        var remainingPlanned = ProtectRules.Int(plan2.Json["mutation_count"])!.Value;
        // 2 steps already completed + 1 workflow_permissions step already tightened remotely = 3 skipped!
        Assert.Equal(totalPlanned - 3, remainingPlanned);

        var apply2 = await f.RunAsync("apply", "--plan-file", Path.Combine(work2, "plan.json"), "--approval-id", ProtectRules.Text(plan2.Json["approval_id"])!);
        Assert.True(apply2.Code == 0 && ProtectRules.Flag(apply2.Json["verified"]), apply2.Stdout + apply2.Stderr);

        // Subsequent remote changes must be preserved intact (never silently overwritten or removed).
        var afterRecovery = f.GitHubState;
        Assert.Contains((afterRecovery["environments"] as JsonArray)!.OfType<JsonObject>(), e => ProtectRules.Text(e["name"]) == "staging-audit");
        Assert.Contains((afterRecovery["rulesets"] as JsonArray)!.OfType<JsonObject>(), r => ProtectRules.Text(r["name"]) == "release-freeze");

        var verify = await f.RunAsync("verify", "--plan-file", Path.Combine(work2, "plan.json"));
        Assert.True(verify.Code == 0 && ProtectRules.Flag(verify.Json["verified"]), verify.Stdout + verify.Stderr);
    }

    [Fact]
    public async Task ExportAndCommandLine_ShouldProduceRecoveryGuidanceEnforceScratchIsolationAndKeepStreamsClean()
    {
        using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateCompliantXunitStyleState());
        var exportDir = Path.Combine(f.Root, "backup");
        var progressFile = Path.Combine(f.Root, "progress.json");

        var export = await f.RunAsync("export", "--output-directory", exportDir, "--progress-file", progressFile);
        Assert.True(export.Code == 0, export.Stdout + export.Stderr);
        Assert.Single(export.Stdout.Trim().Split('\n'));
        var stderrLines = export.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith("[START]", stderrLines[0], StringComparison.Ordinal);
        Assert.StartsWith("[COMPLETE]", stderrLines[^1], StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', export.Stderr);
        Assert.Equal("succeeded", ProtectRules.Text(JsonNode.Parse(File.ReadAllText(progressFile))!.AsObject()["state"]));

        var exportDoc = JsonNode.Parse(File.ReadAllText(Path.Combine(exportDir, "export.json")))!.AsObject();
        Assert.Equal(ProtectRules.ExportSchema, ProtectRules.Text(exportDoc["schema"]));
        Assert.Equal(4, (exportDoc["rulesets"] as JsonArray)!.Count);
        var recovery = File.ReadAllText(Path.Combine(exportDir, "recovery.md"));
        Assert.Contains("gh api --method PUT repos/acme/widget/actions/permissions/workflow", recovery, StringComparison.Ordinal);

        var badDir = Path.Combine(f.Repository, "leak-dir");
        var leaked = await f.RunAsync("discover", "--output-directory", badDir);
        Assert.NotEqual(0, leaked.Code);
        Assert.Contains("outside the repository or beneath ignored .bot/", leaked.Stdout, StringComparison.Ordinal);
        Assert.False(Directory.Exists(badDir));

        var freshOut = Path.Combine(f.Root, "overlap-out");
        var overlap = await f.RunAsync("discover", "--output-directory", freshOut, "--progress-file", Path.Combine(freshOut, "snapshot.json"));
        Assert.NotEqual(0, overlap.Code);
        Assert.Contains("overlaps", overlap.Stdout, StringComparison.Ordinal);
        Assert.False(Directory.Exists(freshOut));

        var quiet = await f.RunAsync("discover", "--output-directory", Path.Combine(f.Root, "quiet-out"), "--quiet");
        Assert.True(quiet.Code == 0, quiet.Stdout + quiet.Stderr);
        Assert.Single(quiet.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task ApplyConcurrencyAndFailedVerification_ShouldHoldTheWorkspaceAndRecordCompletedWrites()
    {
        using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateDriftedCuemonStyleState());
        var work = Path.Combine(f.Root, "locked");
        var plan = await f.RunAsync("plan", "--output-directory", work);
        Assert.True(plan.Code == 0, plan.Stdout + plan.Stderr);
        var approvalId = ProtectRules.Text(plan.Json["approval_id"])!;
        var planned = ProtectRules.Int(plan.Json["mutation_count"])!.Value;

        // A concurrent apply holding the workspace must turn this one away before any check or write.
        using (new FileStream(Path.Combine(work, "apply.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var concurrent = await f.RunAsync("apply", "--plan-file", Path.Combine(work, "plan.json"), "--approval-id", approvalId);
            Assert.NotEqual(0, concurrent.Code);
            Assert.Contains("Another apply is already running", concurrent.Stdout, StringComparison.Ordinal);
        }

        Assert.Empty(f.Writes);
        Assert.False(File.Exists(Path.Combine(work, "approval-invalidated.json")));

        // Every write succeeds but post-apply discovery fails: the completed writes are still recorded.
        f.Mark("no-auth-after-write");
        var apply = await f.RunAsync("apply", "--plan-file", Path.Combine(work, "plan.json"), "--approval-id", approvalId);
        Assert.NotEqual(0, apply.Code);
        Assert.Equal(planned, f.Writes.Length);

        var result = JsonNode.Parse(File.ReadAllText(Path.Combine(work, "apply-result.json")))!.AsObject();
        Assert.Equal("applied_unverified", ProtectRules.Text(result["status"]));
        Assert.Equal(planned, (result["completed_operations"] as JsonArray)!.Count);
        Assert.False(ProtectRules.Flag(result["verified"]));
        var marker = JsonNode.Parse(File.ReadAllText(Path.Combine(work, "approval-invalidated.json")))!.AsObject();
        Assert.Equal(Path.Combine(work, "apply-result.json"), ProtectRules.Text(marker["apply_result"]));
    }

    [Fact]
    public async Task Plan_ShouldRecomputeASuppliedAssessmentForTheRequestedPolicy()
    {
        using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateDriftedCuemonStyleState());
        var work = Path.Combine(f.Root, "assessed");
        var assess = await f.RunAsync("assess", "--output-directory", work);
        Assert.True(assess.Code == 0, assess.Stdout + assess.Stderr);
        Assert.Equal("drift_detected", ProtectRules.Text(assess.Json["status"]));

        // Policy B adds a missing environment; its overall status is unchanged, but its drift items are not.
        var policyB = JsonNode.Parse(File.ReadAllText(Path.Combine(work, "policy.json")))!.AsObject();
        var staging = (policyB["environments"] as JsonArray)!.OfType<JsonObject>()
            .Single(e => ProtectRules.Text(e["name"]) == "Production").DeepClone().AsObject();
        staging["name"] = "Staging";
        (policyB["environments"] as JsonArray)!.Add(staging);
        var policyBPath = Path.Combine(f.Root, "policy-b.json");
        File.WriteAllText(policyBPath, policyB.ToJsonString());

        var plan = await f.RunAsync(
            "plan",
            "--snapshot-file", Path.Combine(work, "snapshot.json"),
            "--policy-file", policyBPath,
            "--assessment-file", Path.Combine(work, "assessment.json"));
        Assert.True(plan.Code == 0, plan.Stdout + plan.Stderr);
        var operations = JsonNode.Parse(File.ReadAllText(Path.Combine(work, "plan.json")))!["operations"]!.AsArray().OfType<JsonObject>();
        Assert.Contains(operations, op => ProtectRules.Text(op["kind"]) == "create_environment" && ProtectRules.Text(op["endpoint"])!.EndsWith("/environments/Staging", StringComparison.Ordinal));
    }
}
