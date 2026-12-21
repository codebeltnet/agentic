using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box governance safeguard tests for <c>git-remote-protect</c>: inherited policies, permission failures,
/// approval verification, and stale remote snapshot invalidation.
/// </summary>
[Trait("Category", "Integration")]
public sealed class GitRemoteProtectGovernanceTest : Test
{
    public GitRemoteProtectGovernanceTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task InheritedPolicies_ShouldBeDiscoveredAccountedForAndNeverMutated()
    {
        var state = GitRemoteProtectFixture.CreateDriftedCuemonStyleState();
        state["inherited_rulesets"] = new JsonArray(
            new JsonObject
            {
                ["id"] = 9001,
                ["name"] = "Org Tag Immutability",
                ["target"] = "tag",
                ["source_type"] = "Organization",
                ["source"] = "acme",
                ["enforcement"] = "active",
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("refs/tags/v*"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "update" },
                    new JsonObject { ["type"] = "deletion" }),
            });

        using var f = await GitRemoteProtectFixture.CreateAsync(state);
        var work = Path.Combine(f.Root, "inherited-run");

        var plan = await f.RunAsync("plan", "--output-directory", work);
        Assert.True(plan.Code == 0, plan.Stdout + plan.Stderr);
        var preview = File.ReadAllText(Path.Combine(work, "preview.md"));
        Assert.Contains("Org Tag Immutability", preview, StringComparison.Ordinal);

        var apply = await f.RunAsync("apply", "--plan-file", Path.Combine(work, "plan.json"), "--approval-id", ProtectRules.Text(plan.Json["approval_id"])!);
        Assert.True(apply.Code == 0 && ProtectRules.Flag(apply.Json["verified"]), apply.Stdout + apply.Stderr);
        Assert.DoesNotContain(f.Writes, w => w.Contains("/rulesets/9001", StringComparison.Ordinal));

        f.Mark("deny-inherited-detail");
        var workPartial = Path.Combine(f.Root, "inherited-partial");
        var partialAssess = await f.RunAsync("assess", "--output-directory", workPartial);
        Assert.True(partialAssess.Code == 0, partialAssess.Stdout + partialAssess.Stderr);
        var assessmentDoc = JsonNode.Parse(File.ReadAllText(Path.Combine(workPartial, "assessment.json")))!.AsObject();
        Assert.Contains((assessmentDoc["findings"] as JsonArray)!.OfType<JsonObject>(),
            finding => ProtectRules.Text(finding["code"]) == "inherited_policy_partial_visibility");
    }

    [Fact]
    public async Task PermissionFailures_ShouldAllowReadOnlyAssessmentAndBlockMutations()
    {
        var state = GitRemoteProtectFixture.CreateDriftedCuemonStyleState();
        state["repository"]!["permissions"]!["admin"] = false;
        using var f = await GitRemoteProtectFixture.CreateAsync(state);
        var work = Path.Combine(f.Root, "non-admin");

        var assess = await f.RunAsync("assess", "--output-directory", work);
        Assert.True(assess.Code == 0, assess.Stdout + assess.Stderr);
        Assert.False(ProtectRules.Flag(assess.Json["can_apply"]));

        var plan = await f.RunAsync("plan", "--snapshot-file", Path.Combine(work, "snapshot.json"), "--assessment-file", Path.Combine(work, "assessment.json"));
        Assert.NotEqual(0, plan.Code);
        Assert.Contains("insufficient_permissions", plan.Stdout, StringComparison.Ordinal);
        Assert.Empty(f.Writes);

        f.Mark("deny-rulesets");
        var work403 = Path.Combine(f.Root, "deny-read");
        var incomplete = await f.RunAsync("assess", "--output-directory", work403);
        Assert.True(incomplete.Code == 0, incomplete.Stdout + incomplete.Stderr);
        Assert.Equal("incomplete", ProtectRules.Text(incomplete.Json["status"]));
        Assert.False(ProtectRules.Flag(incomplete.Json["can_apply"]));
    }

    [Fact]
    public async Task ApprovalAndDriftSafeguards_ShouldRejectTamperingMissingApprovalAndRemoteDrift()
    {
        using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateDriftedCuemonStyleState());
        var work = Path.Combine(f.Root, "approval-check");
        var plan = await f.RunAsync("plan", "--output-directory", work);
        Assert.True(plan.Code == 0, plan.Stdout + plan.Stderr);
        var planPath = Path.Combine(work, "plan.json");
        var approvalId = ProtectRules.Text(plan.Json["approval_id"])!;

        var bare = await f.RunAsync("apply", "--plan-file", planPath, "--approved");
        Assert.NotEqual(0, bare.Code);
        Assert.Contains("exact approval ID is required", bare.Stdout, StringComparison.Ordinal);

        var wrong = await f.RunAsync("apply", "--plan-file", planPath, "--approval-id", "APR-000000000000");
        Assert.NotEqual(0, wrong.Code);
        Assert.Empty(f.Writes);

        // Tampering with preview.md invalidates approval with zero remote writes (tested in a separate workspace).
        var workTamper = Path.Combine(f.Root, "tamper-check");
        var planTamper = await f.RunAsync("plan", "--output-directory", workTamper);
        Assert.True(planTamper.Code == 0, planTamper.Stdout);
        var tamperApprovalId = ProtectRules.Text(planTamper.Json["approval_id"])!;
        Assert.NotEqual(approvalId, tamperApprovalId); // Workspace-scoped plan binding produces distinct IDs.
        File.AppendAllText(Path.Combine(workTamper, "preview.md"), "\nTampered line");
        var tampered = await f.RunAsync("apply", "--plan-file", Path.Combine(workTamper, "plan.json"), "--approval-id", tamperApprovalId);
        Assert.NotEqual(0, tampered.Code);
        Assert.Contains("Prepared preview changed after planning", tampered.Stdout, StringComparison.Ordinal);
        Assert.Empty(f.Writes);

        var mutated = f.GitHubState;
        mutated["actions_workflow_permissions"]!["can_approve_pull_request_reviews"] = false;
        f.GitHubState = mutated;

        var drifted = await f.RunAsync("apply", "--plan-file", planPath, "--approval-id", approvalId);
        Assert.NotEqual(0, drifted.Code);
        Assert.Contains("Remote repository protection state changed after planning", drifted.Stdout, StringComparison.Ordinal);
        Assert.Empty(f.Writes);
        Assert.True(File.Exists(Path.Combine(work, "approval-invalidated.json")));
    }

    [Fact]
    public async Task Plan_ShouldRejectUnavailableRequiredCheckAndUntrustedProviderWithZeroWrites()
    {
        using var f = await GitRemoteProtectFixture.CreateAsync(GitRemoteProtectFixture.CreateCompliantXunitStyleState());
        var work = Path.Combine(f.Root, "bad-policy");
        Directory.CreateDirectory(work);
        var policyPath = Path.Combine(work, "policy.json");
        var badPolicy = new JsonObject
        {
            ["schema"] = ProtectRules.PolicySchema,
            ["branch_rulesets"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "PR quality gate",
                    ["enforcement"] = "active",
                    ["include_refs"] = new JsonArray("~DEFAULT_BRANCH"),
                    ["exclude_refs"] = new JsonArray(),
                    ["bypass_actors"] = new JsonArray(),
                    ["rules"] = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = "required_status_checks",
                            ["parameters"] = new JsonObject
                            {
                                ["strict_required_status_checks_policy"] = false,
                                ["do_not_enforce_on_create"] = false,
                                ["required_status_checks"] = new JsonArray(
                                    new JsonObject { ["context"] = "Missing ghost check", ["integration_id"] = null }),
                            },
                        }),
                }),
            ["tag_rulesets"] = new JsonArray(),
            ["environments"] = new JsonArray(),
            ["immutable_releases"] = new JsonObject { ["enabled"] = true, ["enforced_by_owner"] = false },
            ["actions_workflow_permissions"] = new JsonObject { ["default_workflow_permissions"] = "read", ["can_approve_pull_request_reviews"] = false },
        };
        File.WriteAllText(policyPath, badPolicy.ToJsonString());

        var plan = await f.RunAsync("plan", "--policy-file", policyPath, "--output-directory", work);
        Assert.NotEqual(0, plan.Code);
        Assert.Contains("untrusted_status_check_provider", plan.Stdout, StringComparison.Ordinal);
        Assert.Contains("unavailable_required_check", plan.Stdout, StringComparison.Ordinal);
        Assert.Empty(f.Writes);
    }
}
