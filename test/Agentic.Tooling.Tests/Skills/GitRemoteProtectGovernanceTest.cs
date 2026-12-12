using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box governance safeguard tests for <c>git-remote-protect</c>: inherited policies, permission failures,
/// approval verification, and stale remote snapshot invalidation.
/// </summary>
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

        var mutated = f.GitHubState;
        mutated["actions_workflow_permissions"]!["can_approve_pull_request_reviews"] = false;
        f.GitHubState = mutated;

        var drifted = await f.RunAsync("apply", "--plan-file", planPath, "--approval-id", approvalId);
        Assert.NotEqual(0, drifted.Code);
        Assert.Contains("Remote repository protection state changed after planning", drifted.Stdout, StringComparison.Ordinal);
        Assert.Empty(f.Writes);
        Assert.True(File.Exists(Path.Combine(work, "approval-invalidated.json")));
    }
}
