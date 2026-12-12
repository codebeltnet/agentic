using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Fast in-process unit tests for <c>git-remote-protect</c> workflow inspection, assessment, safety gates,
/// weakening detection, inherited policies, and approval/snapshot determinism.
/// </summary>
public sealed class GitRemoteProtectRulesTest : Test
{
    public GitRemoteProtectRulesTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void WorkflowInspector_ShouldExtractAggregateGateTagPatternsAndEnvironmentRefs()
    {
        var evidence = ProtectWorkflowInspector.InspectFiles(
        [
            ("pr.yml", GitRemoteProtectFixture.PrWorkflowYaml),
            ("release.yml", GitRemoteProtectFixture.ReleaseWorkflowYaml),
            ("deploy.yml", GitRemoteProtectFixture.DeployWorkflowYaml),
        ], "main");

        var prChecks = (evidence["pr_check_candidates"] as JsonArray)!.OfType<JsonObject>().ToArray();
        Assert.Contains(prChecks, c => ProtectRules.Text(c["context"]) == "PR quality gate" && ProtectRules.Flag(c["is_aggregate_gate"]));

        var tagPatterns = (evidence["release_tag_patterns"] as JsonArray)!.Select(ProtectRules.Text).ToArray();
        Assert.Equal(["v*"], tagPatterns);

        var prod = (evidence["environments"] as JsonArray)!.OfType<JsonObject>()
            .Single(e => ProtectRules.Text(e["name"]) == "Production");
        var refs = (prod["required_refs"] as JsonArray)!.OfType<JsonObject>()
            .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Text(r["name"])}")
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["branch:main", "tag:v*"], refs);
    }

    [Fact]
    public void Assess_ShouldBlockCombinedTagCreationAndImmutabilityWithBypass()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        policy["tag_rulesets"] = new JsonArray(
            new JsonObject
            {
                ["name"] = "Combined release tags",
                ["enforcement"] = "active",
                ["include_refs"] = new JsonArray("refs/tags/v*"),
                ["exclude_refs"] = new JsonArray(),
                ["bypass_actors"] = new JsonArray(
                    new JsonObject { ["actor_id"] = 5, ["actor_type"] = "RepositoryRole", ["bypass_mode"] = "always" }),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "creation" },
                    new JsonObject { ["type"] = "update" },
                    new JsonObject { ["type"] = "deletion" }),
            });

        var assessment = ProtectAssessment.Assess(snapshot, policy);
        Assert.Equal("blocked", ProtectRules.Text(assessment["status"]));
        Assert.False(ProtectRules.Flag(assessment["can_apply"]));
        Assert.Contains(FindCodes(assessment), code => code == "tag_immutability_bypass");
    }

    [Fact]
    public void Assess_ShouldBlockTagCreationLockoutWhenNoBypassActorCanCreateReleaseTags()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var creation = (policy["tag_rulesets"] as JsonArray)!.OfType<JsonObject>()
            .Single(r => ProtectRules.Text(r["name"]) == "Release tag creation");
        creation["bypass_actors"] = new JsonArray();

        var assessment = ProtectAssessment.Assess(snapshot, policy);
        Assert.Equal("blocked", ProtectRules.Text(assessment["status"]));
        Assert.Contains(FindCodes(assessment), code => code == "potential_lockout");
    }

    [Fact]
    public void Assess_ShouldBlockUntrustedProviderAndUnavailableRequiredCheck()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var gate = (policy["branch_rulesets"] as JsonArray)!.OfType<JsonObject>()
            .Single(r => ProtectRules.Text(r["name"]) == "PR quality gate");
        gate["rules"] = new JsonArray(
            new JsonObject
            {
                ["type"] = "required_status_checks",
                ["parameters"] = new JsonObject
                {
                    ["strict_required_status_checks_policy"] = false,
                    ["do_not_enforce_on_create"] = false,
                    ["required_status_checks"] = new JsonArray(
                        new JsonObject { ["context"] = "Nonexistent check", ["integration_id"] = null }),
                },
            });

        var assessment = ProtectAssessment.Assess(snapshot, policy);
        var codes = FindCodes(assessment);
        Assert.Equal("blocked", ProtectRules.Text(assessment["status"]));
        Assert.Contains("untrusted_status_check_provider", codes);
        Assert.Contains("unavailable_required_check", codes);
    }

    [Fact]
    public void Assess_ShouldBlockIncompatibleDeploymentRefsIncludingProtectedBranchesForTags()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);

        // Case 1: protected_branches = true rejects tag deployments required by release/deploy workflows.
        var policyProtected = ProtectAssessment.DerivePolicy(snapshot);
        var prod1 = (policyProtected["environments"] as JsonArray)!.OfType<JsonObject>().Single();
        prod1["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = true, ["custom_branch_policies"] = false };
        prod1["custom_branch_policies"] = new JsonArray();
        var assessment1 = ProtectAssessment.Assess(snapshot, policyProtected);
        Assert.Equal("blocked", ProtectRules.Text(assessment1["status"]));
        Assert.Contains("incompatible_deployment_ref", FindCodes(assessment1));

        // Case 2: custom_branch_policies missing `main` when deploy.yml supports workflow_dispatch on main.
        var policyTagOnly = ProtectAssessment.DerivePolicy(snapshot);
        var prod2 = (policyTagOnly["environments"] as JsonArray)!.OfType<JsonObject>().Single();
        prod2["custom_branch_policies"] = new JsonArray(new JsonObject { ["name"] = "v*", ["type"] = "tag" });
        var assessment2 = ProtectAssessment.Assess(snapshot, policyTagOnly);
        Assert.Equal("blocked", ProtectRules.Text(assessment2["status"]));
        Assert.Contains("incompatible_deployment_ref", FindCodes(assessment2));
    }

    [Fact]
    public void Assess_ShouldBlockSoleReviewerRestrictionsOnEnvironmentsAndPullRequests()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 1);
        var policy = ProtectAssessment.DerivePolicy(snapshot);

        // Sole maintainer enabling prevent_self_review on environment -> lockout.
        var prod = (policy["environments"] as JsonArray)!.OfType<JsonObject>().Single();
        prod["prevent_self_review"] = true;

        // Sole maintainer requiring 1 approving PR review without bypass -> lockout.
        var main = (policy["branch_rulesets"] as JsonArray)!.OfType<JsonObject>().Single(r => ProtectRules.Text(r["name"]) == "main");
        var prRule = (main["rules"] as JsonArray)!.OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request");
        prRule["parameters"]!["required_approving_review_count"] = 1;

        var assessment = ProtectAssessment.Assess(snapshot, policy);
        var soleLocks = (assessment["findings"] as JsonArray)!.OfType<JsonObject>()
            .Where(f => ProtectRules.Text(f["code"]) == "sole_reviewer_lockout")
            .ToArray();
        Assert.Equal("blocked", ProtectRules.Text(assessment["status"]));
        Assert.Equal(2, soleLocks.Length);
    }

    [Fact]
    public void Assess_ShouldRejectSilentWeakeningUnlessExplicitlyAllowed()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2, stricterExisting: true);
        var policy = ProtectAssessment.DerivePolicy(snapshot);

        // Deliberately weaken existing stricter settings.
        var prod = (policy["environments"] as JsonArray)!.OfType<JsonObject>().Single();
        prod["can_admins_bypass"] = true; // existing was false!
        policy["actions_workflow_permissions"]!["default_workflow_permissions"] = "write"; // existing was read!

        var blocked = ProtectAssessment.Assess(snapshot, policy, allowWeaken: false);
        Assert.Equal("blocked", ProtectRules.Text(blocked["status"]));
        Assert.False(ProtectRules.Flag(blocked["can_apply"]));
        Assert.True(ProtectRules.Int(blocked["weakening_count"]) >= 2);

        var allowed = ProtectAssessment.Assess(snapshot, policy, allowWeaken: true);
        Assert.Equal("drift_detected", ProtectRules.Text(allowed["status"]));
        Assert.True(ProtectRules.Flag(allowed["can_apply"]));
    }

    [Fact]
    public void Assess_ShouldRecognizeInheritedPolicyCoverageAndNeverMutateInheritedRulesets()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        snapshot["inherited_rulesets"] = new JsonArray(
            new JsonObject
            {
                ["id"] = 999,
                ["name"] = "Org Immutable Release Tags",
                ["target"] = "tag",
                ["source_type"] = "Organization",
                ["source"] = "acme",
                ["enforcement"] = "active",
                ["details_accessible"] = true,
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("refs/tags/v*"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "update" },
                    new JsonObject { ["type"] = "deletion" }),
            });

        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var assessment = ProtectAssessment.Assess(snapshot, policy);
        var immutableDrift = (assessment["drift_items"] as JsonArray)!.OfType<JsonObject>()
            .Single(d => ProtectRules.Text(d["name"]) == "Immutable release tags");
        Assert.Equal("inherited_covered", ProtectRules.Text(immutableDrift["status"]));
        Assert.Equal(1, ProtectRules.Int(assessment["inherited_policies"]?["count"]));
    }

    [Fact]
    public void Rules_ShouldBindApprovalSlotsAndSnapshotKeyDeterministically()
    {
        var snapshotA = BuildSnapshot(isAdmin: true, collaboratorsCount: 1);
        var snapshotB = BuildSnapshot(isAdmin: true, collaboratorsCount: 1);
        snapshotB["discovered_at_utc"] = "2099-01-01T00:00:00Z";

        Assert.Equal(ProtectRules.GetSnapshotKey(snapshotA), ProtectRules.GetSnapshotKey(snapshotB));

        const string template = "# Preview\n\nApproval ID: {{APPROVAL_ID}}\n\nBody\n\nTo approve this exact preview, reply: approve {{APPROVAL_ID}}";
        var filled = ProtectRules.SetApprovalSlots(template, ProtectRules.ApprovalPlaceholder, "APR-1234567890AB");
        Assert.Equal(template, ProtectRules.SetApprovalSlots(filled, "APR-1234567890AB", ProtectRules.ApprovalPlaceholder));
    }

    private static string[] FindCodes(JsonObject assessment) =>
        (assessment["findings"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(f => ProtectRules.Text(f["code"]) ?? string.Empty)
            .ToArray();

    private static JsonObject BuildSnapshot(bool isAdmin, int collaboratorsCount, bool stricterExisting = false)
    {
        var collaborators = new JsonArray();
        for (var i = 1; i <= collaboratorsCount; i++)
        {
            collaborators.Add(new JsonObject { ["id"] = 1000 + i, ["login"] = $"user{i}", ["role_name"] = i == 1 ? "admin" : "write", ["admin"] = i == 1, ["push"] = true });
        }

        var workflows = ProtectWorkflowInspector.InspectFiles(
        [
            ("pr.yml", GitRemoteProtectFixture.PrWorkflowYaml),
            ("release.yml", GitRemoteProtectFixture.ReleaseWorkflowYaml),
            ("deploy.yml", GitRemoteProtectFixture.DeployWorkflowYaml),
        ], "main");

        var environments = new JsonArray(
            new JsonObject
            {
                ["name"] = "Production",
                ["can_admins_bypass"] = !stricterExisting,
                ["wait_timer"] = 0,
                ["prevent_self_review"] = false,
                ["reviewers"] = new JsonArray(new JsonObject { ["type"] = "User", ["id"] = 1001, ["login"] = "user1" }),
                ["deployment_branch_policy"] = stricterExisting
                    ? new JsonObject { ["protected_branches"] = false, ["custom_branch_policies"] = true }
                    : null,
                ["custom_branch_policies"] = stricterExisting
                    ? new JsonArray(
                        new JsonObject { ["id"] = 1, ["name"] = "main", ["type"] = "branch" },
                        new JsonObject { ["id"] = 2, ["name"] = "v*", ["type"] = "tag" })
                    : new JsonArray(),
            });

        var snapshot = new JsonObject
        {
            ["schema"] = ProtectRules.SnapshotSchema,
            ["discovered_at_utc"] = "2026-12-12T00:00:00Z",
            ["repository"] = new JsonObject
            {
                ["full_name"] = GitRemoteProtectFixture.RepoSlug,
                ["default_branch"] = "main",
                ["visibility"] = "public",
                ["allow_merge_commit"] = false,
                ["allow_squash_merge"] = true,
                ["allow_rebase_merge"] = true,
                ["permissions"] = new JsonObject { ["admin"] = isAdmin, ["maintain"] = true, ["push"] = true, ["pull"] = true },
            },
            ["viewer"] = new JsonObject { ["login"] = "user1", ["id"] = 1001 },
            ["collaborators"] = collaborators,
            ["rulesets"] = new JsonArray(),
            ["inherited_rulesets"] = new JsonArray(),
            ["effective_default_branch_rules"] = new JsonArray(),
            ["legacy_branch_protection"] = null,
            ["environments"] = environments,
            ["actions_permissions"] = new JsonObject { ["enabled"] = true, ["allowed_actions"] = "all", ["sha_pinning_required"] = false },
            ["actions_workflow_permissions"] = new JsonObject
            {
                ["default_workflow_permissions"] = stricterExisting ? "read" : "write",
                ["can_approve_pull_request_reviews"] = !stricterExisting,
            },
            ["observed_checks"] = new JsonArray(),
            ["workflows"] = workflows,
            ["access_issues"] = new JsonArray(),
        };
        snapshot["snapshot_key"] = ProtectRules.GetSnapshotKey(snapshot);
        return snapshot;
    }
}
