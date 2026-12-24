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

    [Theory]
    [InlineData("v1", true)]
    [InlineData("v12.10", true)]
    [InlineData("v1.0.0", false)]
    [InlineData("v1.0.1", false)]
    [InlineData("v2.0.0-preview.1", false)]
    [InlineData("v1.*", false)]
    public void FloatingNames_ShouldNeverMatchExactReleaseTags(string tag, bool alias)
    {
        Assert.Equal(alias, ProtectRules.IsAlias(tag));
    }

    [Fact]
    public void BroadProtection_ShouldRequireApprovalAndInstallAliasGuardBeforeExcludingLiteralRefs()
    {
        var snapshot = BuildSnapshot(true, 2);
        snapshot["rulesets"] = new JsonArray(BuildRuleset(401, "Immutable release tags", "tag", ["refs/tags/v*"],
            new JsonArray(new JsonObject { ["type"] = "update" }, new JsonObject { ["type"] = "deletion" })));
        snapshot["release_tags"] = new JsonObject { ["aliases"] = new JsonArray("v3", "v3.1"), ["has_exact"] = true };
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        Assert.Contains("weakening_detected", FindCodes(ProtectAssessment.Assess(snapshot, policy)));
        var assessment = ProtectAssessment.Assess(snapshot, policy, true);
        var (plan, preview, _) = ProtectPlanner.BuildPlan(snapshot, "snapshot.json", "S", policy, "policy.json", "P", assessment, "assessment.json", "A", "preview.md", "recovery.md", true);
        var tags = plan["operations"]!.AsArray().OfType<JsonObject>().Select(o => o["payload"])
            .Where(p => ProtectRules.Text(p?["target"]) == "tag").ToArray();
        Assert.Equal(ProtectAssessment.AliasGuard, ProtectRules.Text(tags[0]!["name"]));
        Assert.Single(tags[0]!["bypass_actors"]!.AsArray());
        Assert.Equal(3, tags[0]!["rules"]!.AsArray().Count);
        Assert.Empty(tags[1]!["bypass_actors"]!.AsArray());
        Assert.Equal(["refs/tags/v3", "refs/tags/v3.1"], tags[1]!["conditions"]!["ref_name"]!["exclude"]!.AsArray().Select(ProtectRules.Text).ToArray());
        Assert.Contains("refs/tags/v*", preview, StringComparison.Ordinal);
        snapshot["inherited_rulesets"] = snapshot["rulesets"]!.DeepClone();
        Assert.Contains("alias_updates_blocked", FindCodes(ProtectAssessment.Assess(snapshot, policy, true)));
        policy["tag_rulesets"]!.AsArray().RemoveAt(0);
        Assert.Contains("unguarded_alias", FindCodes(ProtectAssessment.Assess(snapshot, policy, true)));
    }

    [Fact]
    public void ShrinkingAliases_ShouldRestoreImmutabilityBeforeNarrowingGuard()
    {
        var snapshot = BuildSnapshot(true, 2);
        var immutable = BuildRuleset(401, "Immutable release tags", "tag", ["refs/tags/v*"],
            new JsonArray(new JsonObject { ["type"] = "update" }, new JsonObject { ["type"] = "deletion" }));
        immutable["conditions"]!["ref_name"]!["exclude"] = new JsonArray("refs/tags/v1", "refs/tags/v2");
        var guard = BuildRuleset(402, ProtectAssessment.AliasGuard, "tag", ["refs/tags/v1", "refs/tags/v2"],
            new JsonArray(new JsonObject { ["type"] = "creation" }, new JsonObject { ["type"] = "update" }, new JsonObject { ["type"] = "deletion" }));
        guard["bypass_actors"] = new JsonArray(new JsonObject { ["actor_id"] = ProtectRules.RepositoryAdminRoleId, ["actor_type"] = "RepositoryRole", ["bypass_mode"] = "always" });
        snapshot["rulesets"] = new JsonArray(immutable, guard);
        snapshot["release_tags"] = new JsonObject { ["aliases"] = new JsonArray("v2"), ["has_exact"] = true };

        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var assessment = ProtectAssessment.Assess(snapshot, policy, true);
        var (plan, _, _) = ProtectPlanner.BuildPlan(snapshot, "snapshot.json", "S", policy, "policy.json", "P", assessment, "assessment.json", "A", "preview.md", "recovery.md", true);
        var tags = plan["operations"]!.AsArray().OfType<JsonObject>().Select(o => o["payload"])
            .Where(p => ProtectRules.Text(p?["target"]) == "tag").ToArray();

        Assert.Equal(3, tags.Length);
        Assert.Equal("Immutable release tags", ProtectRules.Text(tags[0]!["name"]));
        Assert.Equal(["refs/tags/v2"], tags[0]!["conditions"]!["ref_name"]!["exclude"]!.AsArray().Select(ProtectRules.Text).ToArray());
        Assert.Equal(ProtectAssessment.AliasGuard, ProtectRules.Text(tags[1]!["name"]));
        Assert.Equal(["refs/tags/v2"], tags[1]!["conditions"]!["ref_name"]!["include"]!.AsArray().Select(ProtectRules.Text).ToArray());
        Assert.Equal("Release tag creation", ProtectRules.Text(tags[2]!["name"]));

        // Simultaneous add (v3) and remove (v1): widen guard -> update immutability -> narrow guard.
        snapshot["release_tags"] = new JsonObject { ["aliases"] = new JsonArray("v2", "v3"), ["has_exact"] = true };
        var bothPolicy = ProtectAssessment.DerivePolicy(snapshot);
        var bothAssessment = ProtectAssessment.Assess(snapshot, bothPolicy, true);
        var (bothPlan, _, _) = ProtectPlanner.BuildPlan(snapshot, "snapshot.json", "S", bothPolicy, "policy.json", "P", bothAssessment, "assessment.json", "A", "preview.md", "recovery.md", true);
        var bothTags = bothPlan["operations"]!.AsArray().OfType<JsonObject>().Select(o => o["payload"])
            .Where(p => ProtectRules.Text(p?["target"]) == "tag").ToArray();

        Assert.Equal(4, bothTags.Length);
        Assert.Equal(ProtectAssessment.AliasGuard, ProtectRules.Text(bothTags[0]!["name"]));
        Assert.Equal(["refs/tags/v1", "refs/tags/v2", "refs/tags/v3"], bothTags[0]!["conditions"]!["ref_name"]!["include"]!.AsArray().Select(ProtectRules.Text).ToArray());
        Assert.Equal("Immutable release tags", ProtectRules.Text(bothTags[1]!["name"]));
        Assert.Equal(ProtectAssessment.AliasGuard, ProtectRules.Text(bothTags[2]!["name"]));
        Assert.Equal(["refs/tags/v2", "refs/tags/v3"], bothTags[2]!["conditions"]!["ref_name"]!["include"]!.AsArray().Select(ProtectRules.Text).ToArray());
        Assert.Equal("Release tag creation", ProtectRules.Text(bothTags[3]!["name"]));
    }

    [Fact]
    public void AliasGuard_ShouldRequireAdminBypassAndCheckInheritedBypassActors()
    {
        var snapshot = BuildSnapshot(true, 2);
        snapshot["release_tags"] = new JsonObject { ["aliases"] = new JsonArray("v1"), ["has_exact"] = true };

        // Inherited ruleset allowing only an Integration still blocks repository administrators.
        var inheritedIntegrationOnly = BuildRuleset(901, "Org tag lock", "tag", ["refs/tags/v*"],
            new JsonArray(new JsonObject { ["type"] = "update" }));
        inheritedIntegrationOnly["bypass_actors"] = new JsonArray(new JsonObject { ["actor_id"] = 999, ["actor_type"] = "Integration", ["bypass_mode"] = "always" });
        snapshot["inherited_rulesets"] = new JsonArray(inheritedIntegrationOnly);

        var policy = ProtectAssessment.DerivePolicy(snapshot);
        Assert.Contains("alias_updates_blocked", FindCodes(ProtectAssessment.Assess(snapshot, policy, true)));

        // When the inherited ruleset also grants repository administrators always bypass, alias updates are not blocked.
        inheritedIntegrationOnly["bypass_actors"]!.AsArray().Add(new JsonObject { ["actor_id"] = ProtectRules.RepositoryAdminRoleId, ["actor_type"] = "RepositoryRole", ["bypass_mode"] = "always" });
        Assert.DoesNotContain("alias_updates_blocked", FindCodes(ProtectAssessment.Assess(snapshot, policy, true)));

        // Non-admin bypass actor on AliasGuard must be rejected as unsafe_alias_guard.
        snapshot["inherited_rulesets"] = new JsonArray();
        var guard = policy["tag_rulesets"]!.AsArray().OfType<JsonObject>().First(r => ProtectRules.Text(r["name"]) == ProtectAssessment.AliasGuard);
        guard["bypass_actors"] = new JsonArray(new JsonObject { ["actor_id"] = 123, ["actor_type"] = "Team", ["bypass_mode"] = "always" });
        Assert.Contains("unsafe_alias_guard", FindCodes(ProtectAssessment.Assess(snapshot, policy, true)));
    }

    [Fact]
    public void ImmutableReleases_ShouldBindOwnerEnforcementAndBlockAmbiguousEvidence()
    {
        var snapshot = BuildSnapshot(true, 2);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var before = ProtectRules.GetSnapshotKey(snapshot);
        policy["immutable_releases"] = false;
        Assert.Contains("weakening_detected", FindCodes(ProtectAssessment.Assess(snapshot, policy)));
        var allowed = ProtectAssessment.Assess(snapshot, policy, true);
        var (plan, _, _) = ProtectPlanner.BuildPlan(snapshot, "snapshot.json", "S", policy, "policy.json", "P", allowed, "assessment.json", "A", "preview.md", "recovery.md", true);
        Assert.Equal("DELETE", ProtectRules.Text(plan["operations"]![0]!["method"]));
        snapshot["immutable_releases"]!["enforced_by_owner"] = true;
        Assert.NotEqual(before, ProtectRules.GetSnapshotKey(snapshot));
        Assert.False(ProtectRules.Flag(ProtectAssessment.Assess(snapshot, policy, true)["can_apply"]));
        policy["immutable_releases"] = true;
        Assert.True(ProtectRules.Flag(ProtectAssessment.Assess(snapshot, policy)["can_apply"]));
        snapshot["immutable_releases"] = new JsonObject { ["enabled"] = "false" };
        Assert.Contains("immutable_releases_unknown", FindCodes(ProtectAssessment.Assess(snapshot, policy)));
        snapshot["access_issues"] = new JsonArray("immutable-releases: HTTP 403");
        Assert.Equal("incomplete", ProtectRules.Text(ProtectAssessment.Assess(snapshot, policy)["status"]));
    }

    [Fact]
    public void OfflineFixtures_ShouldExerciseTheIntendedGovernanceDecisions()
    {
        static JsonObject Read(string scenario, string name = "snapshot.json") =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(SkillScript.RepositoryRoot, "skills", "git-remote-protect", "evals", "files", scenario, name)))!.AsObject();

        static JsonObject Assess(string scenario)
        {
            var snapshot = Read(scenario);
            return ProtectAssessment.Assess(snapshot, ProtectAssessment.DerivePolicy(snapshot));
        }

        Assert.Equal(0, ProtectRules.Int(Assess("audit")["drift_count"]));
        var drift = Assess("drift");
        Assert.Equal(6, ProtectRules.Int(drift["drift_count"]));
        Assert.Contains("admin_bypass_recovery_policy", FindCodes(drift));
        var blocked = ProtectAssessment.Assess(Read("preflight"), Read("preflight", "requested.json"));
        Assert.Equal(4, ProtectRules.Int(blocked["blocking_count"]));
        var inherited = Assess("inherited");
        Assert.Contains("inherited_policy_partial_visibility", FindCodes(inherited));
        Assert.Contains(inherited["drift_items"]!.AsArray(), item => ProtectRules.Text(item?["status"]) == "inherited_covered");
        Assert.Equal(1, ProtectRules.Int(Assess("recovery")["drift_count"]));
        var failed = Read("recovery", "failed/apply-result.json");
        Assert.Equal(2, failed["completed_operations"]!.AsArray().Count);
        Assert.Equal(ProtectRules.Text(failed["approval_id"]), ProtectRules.Text(Read("recovery", "failed/approval-invalidated.json")["approval_id"]));
        Assert.Empty(Read("recovery", "failed/pre-apply-export.json")["rulesets"]!.AsArray());
        // The export fixture is underprotected on purpose: a release deploys to Production without any ruleset.
        var export = Assess("export");
        Assert.False(export["can_apply"]!.GetValue<bool>());
        Assert.Equal(3, export["drift_items"]!.AsArray().Count(item => ProtectRules.Text(item?["status"]) == "missing"));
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

    [Theory]
    [InlineData("External CI", "External CI", 12345)]
    [InlineData(null, "PR quality gate", ProtectRules.GitHubActionsIntegrationId)]
    public void DerivePolicy_ShouldUseAggregateGateOnlyWhenExistingChecksAreEmpty(string? context, string expectedContext, long expectedIntegrationId)
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var checks = new JsonArray();
        if (context is not null) checks.Add(new JsonObject { ["context"] = context, ["integration_id"] = 12345L });
        var rules = new JsonArray(new JsonObject
        {
            ["type"] = "required_status_checks",
            ["parameters"] = new JsonObject { ["required_status_checks"] = checks },
        });
        snapshot["rulesets"] = new JsonArray(BuildRuleset(301, "CI", "branch", ["~DEFAULT_BRANCH"], rules));

        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var ci = policy["branch_rulesets"]!.AsArray().OfType<JsonObject>().Single(r => ProtectRules.Text(r["name"]) == "CI");
        var check = Assert.Single(ci["rules"]![0]!["parameters"]!["required_status_checks"]!.AsArray());
        Assert.Equal(expectedContext, ProtectRules.Text(check!["context"]));
        Assert.Equal(expectedIntegrationId, ProtectRules.Long(check["integration_id"]));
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
    public void Assess_ShouldDistinguishAdminBypassRecoveryDeviationAndSoleReviewerRemediationFromSecurityWeakening()
    {
        // Existing repo has can_admins_bypass=false and prevent_self_review=true on a sole-reviewer environment.
        var soleSnapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 1, stricterExisting: true);
        soleSnapshot["environments"]![0]!["prevent_self_review"] = true;

        var derived = ProtectAssessment.DerivePolicy(soleSnapshot);
        var derivedProd = (derived["environments"] as JsonArray)!.OfType<JsonObject>().Single();
        Assert.True(ProtectRules.Flag(derivedProd["can_admins_bypass"]));
        Assert.False(ProtectRules.Flag(derivedProd["prevent_self_review"]));

        var assessment = ProtectAssessment.Assess(soleSnapshot, derived, allowWeaken: false);
        Assert.Equal("drift_detected", ProtectRules.Text(assessment["status"]));
        Assert.True(ProtectRules.Flag(assessment["can_apply"]));
        Assert.Equal(0, ProtectRules.Int(assessment["weakening_count"]));
        Assert.Equal(2, ProtectRules.Int(assessment["policy_deviation_count"]));
        var codes = FindCodes(assessment);
        Assert.Contains("admin_bypass_recovery_policy", codes);
        Assert.Contains("sole_reviewer_deadlock_remediation", codes);

        // On a multi-reviewer repository, relaxing prevent_self_review true -> false and broadening workflow perms read -> write ARE security weakenings!
        var multiSnapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2, stricterExisting: true);
        var multiProd = multiSnapshot["environments"]![0]!.AsObject();
        multiProd["prevent_self_review"] = true;
        multiProd["reviewers"] = new JsonArray(
            new JsonObject { ["type"] = "User", ["id"] = 1001, ["login"] = "user1" },
            new JsonObject { ["type"] = "User", ["id"] = 1002, ["login"] = "user2" });

        var weakerPolicy = ProtectAssessment.DerivePolicy(multiSnapshot);
        weakerPolicy["environments"]![0]!["prevent_self_review"] = false;
        weakerPolicy["actions_workflow_permissions"]!["default_workflow_permissions"] = "write";

        var blocked = ProtectAssessment.Assess(multiSnapshot, weakerPolicy, allowWeaken: false);
        Assert.Equal("blocked", ProtectRules.Text(blocked["status"]));
        Assert.False(ProtectRules.Flag(blocked["can_apply"]));
        Assert.Equal(2, ProtectRules.Int(blocked["weakening_count"]));

        var allowed = ProtectAssessment.Assess(multiSnapshot, weakerPolicy, allowWeaken: true);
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
    public void Rules_ShouldBindApprovalSlotsAndApprovalIdToRepositoryPlanAndSnapshot()
    {
        var snapshotA = BuildSnapshot(isAdmin: true, collaboratorsCount: 1);
        var snapshotB = BuildSnapshot(isAdmin: true, collaboratorsCount: 1);
        snapshotB["discovered_at_utc"] = "2099-01-01T00:00:00Z";

        Assert.Equal(ProtectRules.GetSnapshotKey(snapshotA), ProtectRules.GetSnapshotKey(snapshotB));

        const string template = "# Preview\n\nApproval ID: {{APPROVAL_ID}}\n\nBody\n\nTo approve this exact preview, reply: approve {{APPROVAL_ID}}";
        var filled = ProtectRules.SetApprovalSlots(template, ProtectRules.ApprovalPlaceholder, "APR-1234567890AB");
        Assert.Equal(template, ProtectRules.SetApprovalSlots(filled, "APR-1234567890AB", ProtectRules.ApprovalPlaceholder));

        JsonObject MakePlan(string repo, string snapKey, string opSummary) => new()
        {
            ["schema"] = ProtectRules.PlanSchema,
            ["repository"] = repo,
            ["snapshot_key"] = snapKey,
            ["snapshot_file"] = "/tmp/a/snapshot.json",
            ["snapshot_hash"] = "AAA",
            ["assessment_file"] = "/tmp/a/assessment.json",
            ["assessment_hash"] = "BBB",
            ["policy_file"] = "/tmp/a/policy.json",
            ["policy_hash"] = "CCC",
            ["preview_file"] = "/tmp/a/preview.md",
            ["recovery_file"] = "/tmp/a/recovery.md",
            ["allow_weaken"] = false,
            ["operations"] = new JsonArray(new JsonObject { ["step"] = 1, ["summary"] = opSummary }),
            ["review_hash"] = "DDD",
        };

        var baseId = ProtectRules.GetApprovalId(MakePlan("acme/widget", "SNAP1", "op1"));
        Assert.Equal(baseId, ProtectRules.GetApprovalId(MakePlan("acme/widget", "SNAP1", "op1")));
        Assert.NotEqual(baseId, ProtectRules.GetApprovalId(MakePlan("acme/other", "SNAP1", "op1")));
        Assert.NotEqual(baseId, ProtectRules.GetApprovalId(MakePlan("acme/widget", "SNAP2", "op1")));
        Assert.NotEqual(baseId, ProtectRules.GetApprovalId(MakePlan("acme/widget", "SNAP1", "op2")));
    }

    [Fact]
    public void Assess_ShouldTreatLostRulesetRefCoverageAsWeakening()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var main = (policy["branch_rulesets"] as JsonArray)!.OfType<JsonObject>().Single(r => ProtectRules.Text(r["name"]) == "main");
        snapshot["rulesets"] = new JsonArray(BuildRuleset(301, "main", "branch", ["~ALL"], main["rules"]!.DeepClone().AsArray()));

        var narrowed = ProtectAssessment.Assess(snapshot, policy);
        Assert.Equal("blocked", ProtectRules.Text(narrowed["status"]));
        Assert.Contains("weakening_detected", FindCodes(narrowed));

        main["include_refs"] = new JsonArray("~ALL");
        Assert.DoesNotContain("weakening_detected", FindCodes(ProtectAssessment.Assess(snapshot, policy)));
    }

    [Fact]
    public void BuildPlan_ShouldNumberDeploymentPolicyAdditionsAndRemovalsConsecutively()
    {
        var snapshot = BuildSnapshot(true, 2, stricterExisting: true);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        snapshot["environments"]![0]!["custom_branch_policies"] = new JsonArray(
            new JsonObject { ["id"] = 1, ["name"] = "release", ["type"] = "branch" },
            new JsonObject { ["id"] = 2, ["name"] = "stable*", ["type"] = "tag" });
        var assessment = ProtectAssessment.Assess(snapshot, policy, true);
        var (plan, _, _) = ProtectPlanner.BuildPlan(snapshot, "snapshot.json", "S", policy, "policy.json", "P", assessment, "assessment.json", "A", "preview.md", "recovery.md", true);
        var operations = plan["operations"]!.AsArray();
        Assert.Contains(operations, op => ProtectRules.Text(op!["kind"]) == "add_environment_branch_policy");
        Assert.Equal(2, operations.Count(op => ProtectRules.Text(op!["kind"]) == "delete_environment_branch_policy"));
        Assert.Equal(Enumerable.Range(1, operations.Count), operations.Select(op => op!["step"]!.GetValue<int>()));
    }

    [Fact]
    public void Assess_ShouldTreatAnyNewlyAllowedDeploymentRefAsWeakening()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2, stricterExisting: true);
        var prod = snapshot["environments"]![0]!.AsObject();
        prod["can_admins_bypass"] = true;
        prod["custom_branch_policies"] = new JsonArray(
            new JsonObject { ["id"] = 1, ["name"] = "main", ["type"] = "branch" },
            new JsonObject { ["id"] = 2, ["name"] = "v1*", ["type"] = "tag" });

        string[] WeakeningsFor(params (string Type, string Name)[] refs)
        {
            var policy = ProtectAssessment.DerivePolicy(snapshot);
            policy["environments"]![0]!["custom_branch_policies"] = ProtectRules.Array(refs.Select(r => (JsonNode)new JsonObject { ["name"] = r.Name, ["type"] = r.Type }));
            var drift = (ProtectAssessment.Assess(snapshot, policy)["drift_items"] as JsonArray)!.OfType<JsonObject>()
                .Single(d => ProtectRules.Text(d["domain"]) == "environment");
            return [.. (drift["weakenings"] as JsonArray)!.Select(ProtectRules.Text).Select(w => w!)];
        }

        Assert.Empty(WeakeningsFor(("branch", "main"), ("tag", "v1*")));
        Assert.Empty(WeakeningsFor(("branch", "main"), ("tag", "v1.2*")));
        Assert.Contains(WeakeningsFor(("branch", "main"), ("branch", "release"), ("tag", "v1*")), w => w.Contains("branch:release", StringComparison.Ordinal));
        Assert.Contains(WeakeningsFor(("branch", "main"), ("tag", "v*")), w => w.Contains("tag:v*", StringComparison.Ordinal));

        // protected_branches never allowed tags, so switching to custom policies that allow tags widens deployment.
        prod["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = true, ["custom_branch_policies"] = false };
        prod["custom_branch_policies"] = new JsonArray();
        Assert.Contains(WeakeningsFor(("branch", "main"), ("tag", "v*")), w => w.Contains("tag:v*", StringComparison.Ordinal));
    }

    [Fact]
    public void Assess_ShouldNotTreatAnInheritedRulesetWithBroaderBypassAsCoverage()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var inherited = new JsonObject
        {
            ["id"] = 999,
            ["name"] = "Org release tags",
            ["target"] = "tag",
            ["source_type"] = "Organization",
            ["source"] = "acme",
            ["enforcement"] = "active",
            ["details_accessible"] = true,
            ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("~ALL"), ["exclude"] = new JsonArray() } },
            ["bypass_actors"] = new JsonArray(new JsonObject { ["actor_id"] = 5, ["actor_type"] = "RepositoryRole", ["bypass_mode"] = "always" }),
            ["rules"] = new JsonArray(new JsonObject { ["type"] = "update" }, new JsonObject { ["type"] = "deletion" }),
        };
        snapshot["inherited_rulesets"] = new JsonArray(inherited);

        string ImmutableStatus()
        {
            var assessment = ProtectAssessment.Assess(snapshot, ProtectAssessment.DerivePolicy(snapshot));
            return ProtectRules.Text((assessment["drift_items"] as JsonArray)!.OfType<JsonObject>()
                .Single(d => ProtectRules.Text(d["name"]) == "Immutable release tags")["status"])!;
        }

        Assert.Equal("missing", ImmutableStatus());

        inherited["bypass_actors"] = new JsonArray();
        inherited["conditions"]!["ref_name"]!["exclude"] = new JsonArray("refs/tags/v1*");
        Assert.Equal("missing", ImmutableStatus());

        inherited["conditions"]!["ref_name"]!["exclude"] = new JsonArray();
        Assert.Equal("inherited_covered", ImmutableStatus());
    }

    [Fact]
    public void Assess_ShouldBlockMutationsWhenRepositoryRulesetDetailsAreUnreadable()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var unreadable = BuildRuleset(301, "main", "branch", ["~DEFAULT_BRANCH"], []);
        unreadable["details_accessible"] = false;
        snapshot["rulesets"] = new JsonArray(unreadable);

        var assessment = ProtectAssessment.Assess(snapshot, ProtectAssessment.DerivePolicy(snapshot));
        Assert.Equal("incomplete", ProtectRules.Text(assessment["status"]));
        Assert.False(ProtectRules.Flag(assessment["can_apply"]));
        Assert.Contains("insufficient_permissions", FindCodes(assessment));
    }

    [Fact]
    public void WorkflowInspector_ShouldFlagUnfilteredPushDeploymentsAndKeepTheEnvironmentUnrestricted()
    {
        const string unfiltered = """
            on: push
            jobs:
              deploy:
                runs-on: ubuntu-26.04
                environment: Production
                steps:
                  - run: echo deploy
            """;
        const string ignoreOnly = """
            on:
              push:
                branches-ignore: [docs/*]
            jobs:
              deploy:
                runs-on: ubuntu-26.04
                environment: Production
                steps:
                  - run: echo deploy
            """;
        const string filtered = """
            on:
              push:
                branches: [main]
            jobs:
              deploy:
                runs-on: ubuntu-26.04
                environment: Production
                steps:
                  - run: echo deploy
            """;

        static bool Flagged(string yaml) => ProtectRules.Flag(ProtectWorkflowInspector.InspectFiles([("deploy.yml", yaml)], "main")["environments"]![0]!["dynamic_ref_warning"]);
        Assert.True(Flagged(unfiltered));
        Assert.True(Flagged(ignoreOnly));
        Assert.False(Flagged(filtered));

        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        snapshot["workflows"] = ProtectWorkflowInspector.InspectFiles([("deploy.yml", unfiltered)], "main");
        var derived = ProtectAssessment.DerivePolicy(snapshot);
        Assert.Null(derived["environments"]![0]!["deployment_branch_policy"]);
        Assert.DoesNotContain("incompatible_deployment_ref", FindCodes(ProtectAssessment.Assess(snapshot, derived)));

        derived["environments"]![0]!["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = false, ["custom_branch_policies"] = true };
        derived["environments"]![0]!["custom_branch_policies"] = new JsonArray(new JsonObject { ["name"] = "main", ["type"] = "branch" });
        var restricted = ProtectAssessment.Assess(snapshot, derived);
        Assert.Equal("blocked", ProtectRules.Text(restricted["status"]));
        Assert.Contains("incompatible_deployment_ref", FindCodes(restricted));
    }

    [Fact]
    public void WorkflowInspector_ShouldNotOfferCheckNamesThatGitHubExpands()
    {
        const string yaml = """
            on:
              pull_request:
                branches: [main]
            jobs:
              quality_gate:
                name: Gate (${{ matrix.os }})
                runs-on: ${{ matrix.os }}
                strategy:
                  matrix:
                    os: [ubuntu-26.04, windows-2025]
                steps:
                  - run: echo gate
              matrix_build:
                runs-on: ubuntu-26.04
                strategy:
                  matrix:
                    configuration: [Debug, Release]
                steps:
                  - run: echo build
              lint:
                name: Lint
                runs-on: ubuntu-26.04
                steps:
                  - run: echo lint
            """;

        var candidates = ProtectWorkflowInspector.InspectFiles([("pr.yml", yaml)], "main")["pr_check_candidates"]!.AsArray()
            .Select(c => ProtectRules.Text(c!["context"]))
            .ToArray();
        Assert.Equal(["Lint"], candidates);
    }

    [Fact]
    public void Rules_SnapshotKeyShouldChangeWhenRepositoryMergeSettingsChange()
    {
        var before = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var after = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        after["repository"]!["allow_squash_merge"] = false;
        after["repository"]!["allow_rebase_merge"] = false;

        Assert.NotEqual(ProtectRules.GetSnapshotKey(before), ProtectRules.GetSnapshotKey(after));
        Assert.Contains("repository changed since planning", ProtectRules.GetSnapshotDriftSummary(before, after), StringComparison.Ordinal);
    }

    [Fact]
    public void DerivePolicy_ShouldAddWorkflowTagPatternsToExistingTagRulesetCoverage()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        snapshot["rulesets"] = new JsonArray(
            BuildRuleset(401, "Immutable release tags", "tag", ["refs/tags/v*"], new JsonArray(new JsonObject { ["type"] = "update" }, new JsonObject { ["type"] = "deletion" })),
            BuildRuleset(402, "Release tag creation", "tag", ["refs/tags/v*"], new JsonArray(new JsonObject { ["type"] = "creation" })));
        snapshot["workflows"]!["release_tag_patterns"] = new JsonArray("v*", "v1*", "release-*");

        var policy = ProtectAssessment.DerivePolicy(snapshot);
        foreach (var tagRuleset in (policy["tag_rulesets"] as JsonArray)!.OfType<JsonObject>())
        {
            Assert.Equal(["refs/tags/v*", "refs/tags/release-*"], tagRuleset["include_refs"]!.AsArray().Select(ProtectRules.Text).ToArray());
        }

        var drift = (ProtectAssessment.Assess(snapshot, policy)["drift_items"] as JsonArray)!.OfType<JsonObject>()
            .Single(d => ProtectRules.Text(d["name"]) == "Immutable release tags");
        Assert.Equal("drifted", ProtectRules.Text(drift["status"]));
    }

    [Fact]
    public void Plan_PreviewShouldShowBeforeAndAfterValuesAndTheExactPayload()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var main = (policy["branch_rulesets"] as JsonArray)!.OfType<JsonObject>().Single(r => ProtectRules.Text(r["name"]) == "main");
        var existingRules = main["rules"]!.DeepClone().AsArray();
        existingRules.OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request")["parameters"]!["required_approving_review_count"] = 1;
        snapshot["rulesets"] = new JsonArray(BuildRuleset(301, "main", "branch", ["~DEFAULT_BRANCH"], existingRules));
        main["rules"]!.AsArray().OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request")["parameters"]!["required_approving_review_count"] = 3;

        var assessment = ProtectAssessment.Assess(snapshot, policy);
        var (plan, preview, _) = ProtectPlanner.BuildPlan(snapshot, "snapshot.json", "S", policy, "policy.json", "P", assessment, "assessment.json", "A", "preview.md", "recovery.md", allowWeaken: false);

        Assert.Contains(plan["operations"]!.AsArray(), op => ProtectRules.Text(op!["kind"]) == "update_ruleset");
        Assert.Contains("  - required_approving_review_count: 1 -> 3", preview, StringComparison.Ordinal);
        Assert.Contains("  - Proposed payload:", preview, StringComparison.Ordinal);
        Assert.Contains("\"required_approving_review_count\": 3", preview, StringComparison.Ordinal);
        Assert.Equal(preview, ProtectRules.SetApprovalSlots(ProtectRules.SetApprovalSlots(preview, ProtectRules.Text(plan["approval_id"])!, ProtectRules.ApprovalPlaceholder), ProtectRules.ApprovalPlaceholder, ProtectRules.Text(plan["approval_id"])!));
    }

    [Fact]
    public void Assess_ShouldCountRulesetProtectedBranchesAsAllowedUnderProtectedBranchesPolicy()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2, stricterExisting: true);
        var prod = snapshot["environments"]![0]!.AsObject();
        prod["can_admins_bypass"] = true;
        prod["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = true, ["custom_branch_policies"] = false };
        prod["custom_branch_policies"] = new JsonArray();
        snapshot["rulesets"] = new JsonArray(BuildRuleset(501, "release-lock", "branch", ["refs/heads/release"], new JsonArray(new JsonObject { ["type"] = "deletion" })));

        string[] WeakeningsFor(string branch)
        {
            var policy = ProtectAssessment.DerivePolicy(snapshot);
            policy["environments"]![0]!["custom_branch_policies"] = new JsonArray(new JsonObject { ["name"] = branch, ["type"] = "branch" });
            var drift = (ProtectAssessment.Assess(snapshot, policy)["drift_items"] as JsonArray)!.OfType<JsonObject>()
                .Single(d => ProtectRules.Text(d["domain"]) == "environment");
            return [.. (drift["weakenings"] as JsonArray)!.Select(ProtectRules.Text).Select(w => w!)];
        }

        Assert.Empty(WeakeningsFor("release"));
        Assert.Contains(WeakeningsFor("feature"), w => w.Contains("branch:feature", StringComparison.Ordinal));
    }

    [Fact]
    public void Plan_ShouldKeepExistingParametersForARuleListedWithoutParameters()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var main = (policy["branch_rulesets"] as JsonArray)!.OfType<JsonObject>().Single(r => ProtectRules.Text(r["name"]) == "main");
        var existingRules = main["rules"]!.DeepClone().AsArray();
        existingRules.OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request")["parameters"]!["required_approving_review_count"] = 2;
        existingRules.Remove(existingRules.OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "required_linear_history"));
        snapshot["rulesets"] = new JsonArray(BuildRuleset(301, "main", "branch", ["~DEFAULT_BRANCH"], existingRules));
        main["rules"]!.AsArray().OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request").Remove("parameters");

        var assessment = ProtectAssessment.Assess(snapshot, policy);
        var (plan, _, _) = ProtectPlanner.BuildPlan(snapshot, "snapshot.json", "S", policy, "policy.json", "P", assessment, "assessment.json", "A", "preview.md", "recovery.md", allowWeaken: false);

        var update = plan["operations"]!.AsArray().OfType<JsonObject>().Single(op => ProtectRules.Text(op["kind"]) == "update_ruleset");
        var pullRequest = update["payload"]!["rules"]!.AsArray().OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request");
        Assert.Equal(2, ProtectRules.Int(pullRequest["parameters"]?["required_approving_review_count"]));
    }

    [Fact]
    public void Assess_ShouldCheckLockoutsAgainstTheMergedRuleThatAnUpdateWrites()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 1);
        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var main = (policy["branch_rulesets"] as JsonArray)!.OfType<JsonObject>().Single(r => ProtectRules.Text(r["name"]) == "main");
        var existingRules = main["rules"]!.DeepClone().AsArray();
        existingRules.OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request")["parameters"]!["required_approving_review_count"] = 1;
        var existing = BuildRuleset(301, "main", "branch", ["~DEFAULT_BRANCH"], existingRules);
        existing["bypass_actors"] = new JsonArray(new JsonObject { ["actor_id"] = 5, ["actor_type"] = "RepositoryRole", ["bypass_mode"] = "always" });
        snapshot["rulesets"] = new JsonArray(existing);

        // The policy drops the bypass and omits the approval count, which an update keeps at 1: the sole maintainer is locked out.
        main["bypass_actors"] = new JsonArray();
        var pullRequest = main["rules"]!.AsArray().OfType<JsonObject>().Single(r => ProtectRules.Text(r["type"]) == "pull_request");
        pullRequest.Remove("parameters");
        Assert.Contains("sole_reviewer_lockout", FindCodes(ProtectAssessment.Assess(snapshot, policy)));

        pullRequest["parameters"] = new JsonObject { ["dismiss_stale_reviews_on_push"] = true };
        Assert.Contains("sole_reviewer_lockout", FindCodes(ProtectAssessment.Assess(snapshot, policy)));

        pullRequest["parameters"]!["required_approving_review_count"] = 0;
        Assert.DoesNotContain("sole_reviewer_lockout", FindCodes(ProtectAssessment.Assess(snapshot, policy)));
    }

    [Fact]
    public void Assess_ShouldNotTreatSingleStarInheritedRefsAsCoveringDeepRefs()
    {
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 2);
        var inherited = BuildRuleset(900, "Org branch lock", "branch", ["refs/heads/*"], new JsonArray(new JsonObject { ["type"] = "deletion" }, new JsonObject { ["type"] = "non_fast_forward" }));
        inherited["source_type"] = "Organization";
        inherited["source"] = "acme";
        snapshot["inherited_rulesets"] = new JsonArray(inherited);

        var policy = ProtectAssessment.DerivePolicy(snapshot);
        policy["branch_rulesets"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "Deep branch lock",
            ["enforcement"] = "active",
            ["include_refs"] = new JsonArray("refs/heads/**"),
            ["exclude_refs"] = new JsonArray(),
            ["bypass_actors"] = new JsonArray(),
            ["rules"] = new JsonArray(new JsonObject { ["type"] = "deletion" }, new JsonObject { ["type"] = "non_fast_forward" }),
        });

        string DeepStatus() => ProtectRules.Text((ProtectAssessment.Assess(snapshot, policy)["drift_items"] as JsonArray)!.OfType<JsonObject>()
            .Single(d => ProtectRules.Text(d["name"]) == "Deep branch lock")["status"])!;

        Assert.Equal("missing", DeepStatus());

        inherited["conditions"]!["ref_name"]!["include"] = new JsonArray("refs/heads/**");
        Assert.Equal("inherited_covered", DeepStatus());
    }

    [Fact]
    public void WorkflowInspectorAndAssessment_ShouldHandleReferenceReleasePrereleaseAndDeployWorkflowsWithoutFalseBranchOrLegacyEnvDrift()
    {
        const string releaseYaml = """
            name: Release Flow
            on:
              push:
                tags:
                  - 'v*'
                  - '!v*-*'
              workflow_dispatch:
                inputs:
                  tag:
                    type: string
                    required: true
                  source-run-id:
                    type: string
                    required: true
            permissions:
              contents: read
            jobs:
              release_preflight:
                runs-on: ubuntu-26.04
                steps:
                  - id: validate
                    shell: bash
                    env:
                      RELEASE_REF: ${{ github.ref }}
                      RELEASE_TAG: ${{ inputs.tag || github.ref_name }}
                      SOURCE_RUN_ID: ${{ inputs.source-run-id }}
                    run: |
                      if [[ "$GITHUB_EVENT_NAME" == "workflow_dispatch" ]]; then
                        if [[ "$RELEASE_REF" != "refs/heads/main" || ! "$SOURCE_RUN_ID" =~ ^[1-9][0-9]*$ ]]; then
                          exit 1
                        fi
                      elif [[ "$GITHUB_EVENT_NAME" != "push" || "$RELEASE_REF" != "refs/tags/$RELEASE_TAG" ]]; then
                        exit 1
                      fi
              publish_nuget:
                if: ${{ github.event_name == 'push' }}
                needs: [release_preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;

        const string prereleaseYaml = """
            name: Prerelease Flow
            on:
              push:
                tags:
                  - 'v*-*'
              workflow_dispatch:
                inputs:
                  run-mac-tests:
                    type: boolean
                    default: false
                  analysis-branch:
                    type: string
                    default: ''
            permissions:
              contents: read
            jobs:
              prerelease_preflight:
                runs-on: ubuntu-26.04
                steps:
                  - id: validate
                    shell: bash
                    env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      set -euo pipefail
                      if [[ ( "$GITHUB_EVENT_NAME" != "push" && "$GITHUB_EVENT_NAME" != "workflow_dispatch" ) || "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        echo '::error::Prereleases must run from a prerelease tag.'
                        exit 1
                      fi
                      git fetch --no-tags --quiet origin '+refs/heads/*:refs/remotes/origin/*'
              verification:
                needs: [prerelease_preflight]
                uses: ./.github/workflows/verify.yml
              publish_nuget:
                needs: [prerelease_preflight, verification]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo prerelease
            """;

        const string deployYaml = """
            name: Deploy Flow
            on:
              release:
                types: [published]
              workflow_dispatch:
                inputs:
                  tag:
                    type: string
                    required: true
            permissions:
              contents: read
            jobs:
              resolve_release:
                if: ${{ github.event_name != 'release' || !github.event.release.prerelease }}
                runs-on: ubuntu-26.04
                steps:
                  - id: resolve
                    shell: bash
                    env:
                      WORKFLOW_REF: ${{ github.ref }}
                    run: |
                      if [[ "$GITHUB_EVENT_NAME" == "workflow_dispatch" ]]; then
                        if [[ "$WORKFLOW_REF" != "refs/heads/main" ]]; then
                          exit 1
                        fi
                      fi
              assurance:
                needs: [resolve_release]
                uses: ./.github/workflows/assurance.yml
              promote_docfx_image:
                needs: [resolve_release, assurance]
                runs-on: ubuntu-26.04
                environment: codebelt-net
                steps:
                  - run: echo promote
            """;

        var evidence = ProtectWorkflowInspector.InspectFiles(
        [
            ("pr.yml", GitRemoteProtectFixture.PrWorkflowYaml),
            ("release.yml", releaseYaml),
            ("prerelease.yml", prereleaseYaml),
            ("deploy.yml", deployYaml),
        ], "main");

        // Redundant v*-* is pruned when v* covers it.
        var releasePatterns = (evidence["release_tag_patterns"] as JsonArray)!.Select(ProtectRules.Text).ToArray();
        Assert.Equal(["v*"], releasePatterns);

        var envByName = (evidence["environments"] as JsonArray)!.OfType<JsonObject>()
            .ToDictionary(e => ProtectRules.Text(e["name"])!, StringComparer.OrdinalIgnoreCase);

        static string[] RefsOf(JsonObject env) =>
            [.. (env["required_refs"] as JsonArray)!.OfType<JsonObject>()
                .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Text(r["name"])}")
                .Order(StringComparer.Ordinal)];

        Assert.Equal(["tag:v*"], RefsOf(envByName["nuget-org"]));
        Assert.Equal(["branch:main", "tag:v*"], RefsOf(envByName["codebelt-net"]));

        // Existing repo has compliant nuget-org (tag:v*), compliant codebelt-net (branch:main + tag:v*),
        // plus unreferenced legacy Production (can_admins_bypass=false, unrestricted) and copilot.
        var snapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 1, stricterExisting: true);
        snapshot["workflows"] = evidence;
        snapshot["environments"] = new JsonArray(
            new JsonObject
            {
                ["name"] = "nuget-org",
                ["can_admins_bypass"] = true,
                ["wait_timer"] = 0,
                ["prevent_self_review"] = false,
                ["reviewers"] = new JsonArray(new JsonObject { ["type"] = "User", ["id"] = 1001, ["login"] = "user1" }),
                ["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = false, ["custom_branch_policies"] = true },
                ["custom_branch_policies"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "v*", ["type"] = "tag" }),
            },
            new JsonObject
            {
                ["name"] = "codebelt-net",
                ["can_admins_bypass"] = true,
                ["wait_timer"] = 0,
                ["prevent_self_review"] = false,
                ["reviewers"] = new JsonArray(new JsonObject { ["type"] = "User", ["id"] = 1001, ["login"] = "user1" }),
                ["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = false, ["custom_branch_policies"] = true },
                ["custom_branch_policies"] = new JsonArray(
                    new JsonObject { ["id"] = 2, ["name"] = "main", ["type"] = "branch" },
                    new JsonObject { ["id"] = 3, ["name"] = "v*", ["type"] = "tag" }),
            },
            new JsonObject
            {
                ["name"] = "Production",
                ["can_admins_bypass"] = false,
                ["wait_timer"] = null,
                ["prevent_self_review"] = false,
                ["reviewers"] = new JsonArray(new JsonObject { ["type"] = "User", ["id"] = 1001, ["login"] = "user1" }),
                ["deployment_branch_policy"] = null,
                ["custom_branch_policies"] = new JsonArray(),
            },
            new JsonObject
            {
                ["name"] = "copilot",
                ["can_admins_bypass"] = true,
                ["wait_timer"] = null,
                ["prevent_self_review"] = null,
                ["reviewers"] = new JsonArray(),
                ["deployment_branch_policy"] = null,
                ["custom_branch_policies"] = new JsonArray(),
            });

        var policy = ProtectAssessment.DerivePolicy(snapshot);
        var policyEnvNames = (policy["environments"] as JsonArray)!.OfType<JsonObject>().Select(e => ProtectRules.Text(e["name"])).ToArray();
        Assert.Equal(["codebelt-net", "nuget-org"], policyEnvNames);

        // Tag rulesets avoid redundant refs/tags/v*-*.
        foreach (var tagRuleset in (policy["tag_rulesets"] as JsonArray)!.OfType<JsonObject>())
        {
            Assert.Equal(["refs/tags/v*"], tagRuleset["include_refs"]!.AsArray().Select(ProtectRules.Text).ToArray());
        }

        var assessment = ProtectAssessment.Assess(snapshot, policy);
        Assert.Equal("drift_detected", ProtectRules.Text(assessment["status"]));
        Assert.True(ProtectRules.Flag(assessment["can_apply"]));
        Assert.Empty(FindCodes(assessment));

        var envDrifts = (assessment["drift_items"] as JsonArray)!.OfType<JsonObject>()
            .Where(d => ProtectRules.Text(d["domain"]) == "environment")
            .ToDictionary(d => ProtectRules.Text(d["name"])!, d => ProtectRules.Text(d["status"])!);
        Assert.Equal("compliant", envDrifts["nuget-org"]);
        Assert.Equal("compliant", envDrifts["codebelt-net"]);
        Assert.DoesNotContain("Production", envDrifts.Keys);

        var preservedEnvs = (assessment["preserved_unrelated"]?["environments"] as JsonArray)!.Select(ProtectRules.Text).ToArray();
        Assert.Contains("Production", preservedEnvs);
        Assert.Contains("copilot", preservedEnvs);

        // Explicit weakening (adding branch:main to existing tag-only nuget-org) still fails closed.
        var weakenedPolicy = (JsonObject)policy.DeepClone();
        var nugetPolicy = (weakenedPolicy["environments"] as JsonArray)!.OfType<JsonObject>().Single(e => ProtectRules.Text(e["name"]) == "nuget-org");
        nugetPolicy["custom_branch_policies"]!.AsArray().Add(new JsonObject { ["name"] = "main", ["type"] = "branch" });
        var weakenedAssessment = ProtectAssessment.Assess(snapshot, weakenedPolicy);
        Assert.Equal("blocked", ProtectRules.Text(weakenedAssessment["status"]));
        Assert.Contains("weakening_detected", FindCodes(weakenedAssessment));
    }

    [Fact]
    public void WorkflowInspector_ShouldKeepBranchMainForUnguardedDispatchAndRecognizeJobConditionTagGuards()
    {
        const string unguardedPrerelease = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              publish_nuget:
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo unguarded
            """;

        const string jobIfGuarded = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ github.ref_type == 'tag' }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo guarded
            """;

        const string jobIfDisjunction = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ github.ref_type == 'tag' || github.ref == 'refs/heads/main' }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo branch-allowed
            """;

        static string[] RefsFor(string yaml) =>
            [.. (ProtectWorkflowInspector.InspectFiles([("prerelease.yml", yaml)], "main")["environments"]![0]!["required_refs"] as JsonArray)!
                .OfType<JsonObject>()
                .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Text(r["name"])}")
                .Order(StringComparer.Ordinal)];

        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(unguardedPrerelease));
        Assert.Equal(["tag:v*-*"], RefsFor(jobIfGuarded));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(jobIfDisjunction));
    }

    [Fact]
    public void WorkflowInspector_ShouldFailClosedOnUnsafeConditionsBypassesContinueOnErrorSkippedGuardsAndDispatchSourceRefOverrides()
    {
        static string[] RefsFor(string yaml) =>
            [.. (ProtectWorkflowInspector.InspectFiles([("prerelease.yml", yaml)], "main")["environments"]![0]!["required_refs"] as JsonArray)!
                .OfType<JsonObject>()
                .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Text(r["name"])}")
                .Order(StringComparer.Ordinal)];

        // 1. Compound / negated / disjunctive job conditions must fail closed and retain branch:main.
        const string negatedPushCondition = """
            on:
              push:
                tags: ['v*']
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ !(github.event_name == 'push') }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string negatedTagRefTypeCondition = """
            on:
              push:
                tags: ['v*']
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ !(github.ref_type == 'tag') }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string negatedStartsWithCondition = """
            on:
              push:
                tags: ['v*']
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ !startsWith(github.ref, 'refs/tags/v') }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string compoundDisjunctiveCondition = """
            on:
              push:
                tags: ['v*']
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ inputs.strict && (startsWith(github.ref, 'refs/tags/v') || github.event_name == 'workflow_dispatch') }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;

        Assert.Equal(["branch:main", "tag:v*"], RefsFor(negatedPushCondition));
        Assert.Equal(["branch:main", "tag:v*"], RefsFor(negatedTagRefTypeCondition));
        Assert.Equal(["branch:main", "tag:v*"], RefsFor(negatedStartsWithCondition));
        Assert.Equal(["branch:main", "tag:v*"], RefsFor(compoundDisjunctiveCondition));

        // 2. Downstream jobs using always(), !failure(), non-success needs.*.result, or || bypass failed prerequisites.
        static string DownstreamConditionWorkflow(string downstreamIf) => $$$"""
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                if: {{{downstreamIf}}}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;

        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(DownstreamConditionWorkflow("${{ always() }}")));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(DownstreamConditionWorkflow("${{ !failure() }}")));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(DownstreamConditionWorkflow("${{ needs.preflight.result != 'failure' }}")));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(DownstreamConditionWorkflow("${{ needs.preflight.result == 'skipped' }}")));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(DownstreamConditionWorkflow("${{ success() || inputs.force }}")));
        Assert.Equal(["tag:v*-*"], RefsFor(DownstreamConditionWorkflow("${{ success() }}")));

        // 3. Guard steps or jobs using continue-on-error (true or expression) cannot guarantee tag-only dispatch.
        const string stepContinueOnErrorTrue = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - continue-on-error: true
                    env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string stepContinueOnErrorExpr = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - continue-on-error: ${{ inputs.allow-branch }}
                    env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string jobContinueOnErrorTrue = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                continue-on-error: true
                steps:
                  - env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string stepContinueOnErrorExplicitFalse = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - continue-on-error: false
                    if: ${{ success() }}
                    env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;

        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(stepContinueOnErrorTrue));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(stepContinueOnErrorExpr));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(jobContinueOnErrorTrue));
        Assert.Equal(["tag:v*-*"], RefsFor(stepContinueOnErrorExplicitFalse));

        // 4. Conditionally skipped guard steps cannot guarantee tag-only dispatch.
        const string conditionallySkippedGuard = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - if: ${{ inputs.enforce-tag == true }}
                    env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(conditionallySkippedGuard));

        // 5. Workflow-dispatch source-ref inputs that differ from github.ref (via env, nested override, or script reassignment) fail closed.
        const string dispatchInputSourceRef = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
                inputs:
                  source-ref:
                    type: string
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ inputs.source-ref || github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string nestedEnvOverridesWorkflowRef = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
                inputs:
                  source-ref:
                    type: string
            env:
              SOURCE_REF: ${{ github.ref }}
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ inputs.source-ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string scriptReassignsSourceRef = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
                inputs:
                  source-ref:
                    type: string
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ github.ref }}
                      INPUT_REF: ${{ inputs.source-ref }}
                    run: |
                      SOURCE_REF="${INPUT_REF:-$SOURCE_REF}"
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;

        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(dispatchInputSourceRef));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(nestedEnvOverridesWorkflowRef));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(scriptReassignsSourceRef));

        // 6. Compound shell conjunctions (`&&` / `-and`) or non-failing guard blocks fail closed.
        const string shellConjunctionBypass = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* && "$ALLOW_BRANCH" != "true" ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string powershellConjunctionBypass = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF_TYPE: ${{ github.ref_type }}
                    run: |
                      if ($env:SOURCE_REF_TYPE -ne 'tag' -and $env:ALLOW_BRANCH -ne 'true') {
                        throw "blocked"
                      }
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string guardBlockDoesNotFail = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        echo "warning only"
                      fi
                      if [[ "$OTHER" == "bad" ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string refTypeGuardedCleanly = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF_TYPE: ${{ github.ref_type }}
                    run: |
                      if [[ "$SOURCE_REF_TYPE" != "tag" ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;

        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(shellConjunctionBypass));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(powershellConjunctionBypass));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(guardBlockDoesNotFail));
        Assert.Equal(["tag:v*-*"], RefsFor(refTypeGuardedCleanly));

        // 7. Additional positive/boundary paths for 100% coverage of refactored guard and pattern helpers.
        const string dispatchOnlyTagIf = """
            on:
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ github.ref_type == 'tag' }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string startsWithJobIf = """
            on:
              workflow_dispatch:
            jobs:
              publish_nuget:
                if: ${{ startsWith(github.ref, 'refs/tags/v') }}
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string refTypeAllowsBranchInScript = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF_TYPE: ${{ github.ref_type }}
                    run: |
                      if [[ "$SOURCE_REF_TYPE" == "branch" ]]; then
                        echo "allowing branch"
                      fi
                      if [[ "$SOURCE_REF_TYPE" != "tag" ]]; then
                        exit 1
                      fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string inlineExitOnGuardLine = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then exit 1; fi
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;
        const string longNonFailingGuardBlock = """
            on:
              push:
                tags: ['v*-*']
              workflow_dispatch:
            jobs:
              preflight:
                runs-on: ubuntu-26.04
                steps:
                  - env:
                      SOURCE_REF: ${{ github.ref }}
                    run: |
                      if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                        echo "1"
                        echo "2"
                        echo "3"
                        echo "4"
                        echo "5"
                        echo "6"
                        echo "7"
                        echo "8"
                        echo "9"
                        echo "10"
                        echo "11"
                      fi
                      exit 1
              publish_nuget:
                needs: [preflight]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
            """;

        Assert.Equal(["tag:v*"], RefsFor(dispatchOnlyTagIf));
        Assert.Equal(["tag:v*"], RefsFor(startsWithJobIf));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(refTypeAllowsBranchInScript));
        Assert.Equal(["tag:v*-*"], RefsFor(inlineExitOnGuardLine));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsFor(longNonFailingGuardBlock));

        // Wildcard coverage and nuget-org fallback when a workflow references nuget-org with no resolved refs.
        Assert.True(ProtectRules.PatternCovers("*", "v1.0.0"));
        Assert.True(ProtectRules.PatternCovers("**", "refs/tags/v1.0.0"));
        Assert.True(ProtectRules.PatternCovers("refs/tags/**", "refs/tags/v**"));
        Assert.False(ProtectRules.PatternCovers("refs/tags/v*", "refs/tags/v**"));
        Assert.Equal(["*"], ProtectRules.PruneRedundantPatterns(["*", "v*", "v*-*"]));

        var fallbackSnapshot = BuildSnapshot(isAdmin: true, collaboratorsCount: 1, stricterExisting: false);
        fallbackSnapshot["workflows"] = ProtectWorkflowInspector.InspectFiles(
        [
            ("manual.yml", """
                on:
                  repository_dispatch:
                jobs:
                  publish_nuget:
                    runs-on: ubuntu-26.04
                    environment: nuget-org
                    steps:
                      - run: echo publish
                """),
        ], "main");
        var fallbackPolicy = ProtectAssessment.DerivePolicy(fallbackSnapshot);
        var fallbackNuget = (fallbackPolicy["environments"] as JsonArray)!.OfType<JsonObject>().Single(e => ProtectRules.Text(e["name"]) == "nuget-org");
        Assert.Equal(["tag:v*"], (fallbackNuget["custom_branch_policies"] as JsonArray)!.OfType<JsonObject>().Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Text(r["name"])}").ToArray());
    }

    [Fact]
    public void WorkflowInspector_ShouldFailClosedOnNestedOrConditionalShellControlFlowInTagGuards()
    {
        static string[] RefsForScript(string script, string envVar = "SOURCE_REF", string envExpr = "${{ github.ref }}") =>
            [.. (ProtectWorkflowInspector.InspectFiles(
                [(
                    "prerelease.yml",
                    $$$"""
                    on:
                      push:
                        tags: ['v*-*']
                      workflow_dispatch:
                    jobs:
                      preflight:
                        runs-on: ubuntu-26.04
                        steps:
                          - env:
                              {{{envVar}}}: {{{envExpr}}}
                            run: |
                    {{{string.Join('\n', script.ReplaceLineEndings("\n").Split('\n').Select(line => "          " + line))}}}
                      publish_nuget:
                        needs: [preflight]
                        runs-on: ubuntu-26.04
                        environment: nuget-org
                        steps:
                          - run: echo publish
                    """)],
                "main")["environments"]![0]!["required_refs"] as JsonArray)!
                .OfType<JsonObject>()
                .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Text(r["name"])}")
                .Order(StringComparer.Ordinal)];

        // Nested outer `if` allows branch dispatch when ENFORCE != true.
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            if [[ "$ENFORCE" == true ]]; then
              if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                exit 1
              fi
            fi
            """));

        // `elif` branch only executes when the preceding `if` condition is false.
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            if [[ "$ALLOW_BRANCH" == true ]]; then
              echo "allowing branch"
            elif [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
              exit 1
            fi
            """));

        // Nested `if` inside the guard body makes `exit 1` conditional.
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
              if [[ "$ENFORCE" == true ]]; then
                exit 1
              fi
            fi
            """));

        // Guard inside `case`, loop, function, subshell, or `&&` list is not unconditional.
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            case "$MODE" in
              strict)
                if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                  exit 1
                fi
                ;;
            esac
            """));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            for item in $ITEMS; do
              if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                exit 1
              fi
            done
            """));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            check_ref() {
              if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
                exit 1
              fi
            }
            """));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            [[ "$ENFORCE" == true ]] &&
            if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
              exit 1
            fi
            """));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            if [[ "$ALLOW_BRANCH" == true ]]; then
              exit 0
            fi
            if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
              exit 1
            fi
            """));

        // PowerShell nested `if` and `try/catch` fail closed, while top-level unconditional PowerShell `if` succeeds.
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            if ($env:ENFORCE -eq 'true') {
              if ($env:SOURCE_REF_TYPE -ne 'tag') {
                throw "blocked"
              }
            }
            """, "SOURCE_REF_TYPE", "${{ github.ref_type }}"));
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            try {
              if ($env:SOURCE_REF_TYPE -ne 'tag') {
                throw "blocked"
              }
            } catch {
              Write-Warning $_
            }
            """, "SOURCE_REF_TYPE", "${{ github.ref_type }}"));
        Assert.Equal(["tag:v*-*"], RefsForScript("""
            if ($env:SOURCE_REF_TYPE -ne 'tag') {
              throw "blocked"
            }
            """, "SOURCE_REF_TYPE", "${{ github.ref_type }}"));
    }

    [Fact]
    public void WorkflowInspector_ShouldTokenizeBashHereStringsWithoutHanging()
    {
        static string[] RefsForScript(string script) =>
            [.. (ProtectWorkflowInspector.InspectFiles(
                [(
                    "prerelease.yml",
                    $$$"""
                    on:
                      push:
                        tags: ['v*-*']
                      workflow_dispatch:
                    jobs:
                      preflight:
                        runs-on: ubuntu-26.04
                        steps:
                          - env:
                              SOURCE_REF: ${{ github.ref }}
                            run: |
                    {{{string.Join('\n', script.ReplaceLineEndings("\n").Split('\n').Select(line => "          " + line))}}}
                      publish_nuget:
                        needs: [preflight]
                        runs-on: ubuntu-26.04
                        environment: nuget-org
                        steps:
                          - run: echo publish
                    """)],
                "main")["environments"]![0]!["required_refs"] as JsonArray)!
                .OfType<JsonObject>()
                .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Text(r["name"])}")
                .Order(StringComparer.Ordinal)];

        // Spaced here-string in a script that also calls `exit 1` (like release.yml's draft job).
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            if grep -Fxq "$file" <<< "$assets"; then
              echo "present"
            else
              echo "missing" >&2
              exit 1
            fi
            """));

        // Here-strings before and inside an unconditional tag guard still resolve the guard.
        Assert.Equal(["tag:v*-*"], RefsForScript("""
            grep -Fxq "$file" <<< "$assets"
            cat<<<"preflight"
            if [[ "$SOURCE_REF" != refs/tags/v*-* ]]; then
              cat <<<"branch not allowed" >&2
              exit 1
            fi
            """));

        // Trailing here-string operator at EOF does not loop or prevent non-guard inspection.
        Assert.Equal(["branch:main", "tag:v*-*"], RefsForScript("""
            if false; then
              exit 1
            fi
            cat <<<
            """));

        // Inspecting this repository's own workflows (including release.yml with `<<<` and `exit 1`) must succeed.
        var repoEvidence = ProtectWorkflowInspector.InspectDirectory(SkillScript.RepositoryRoot, "main");
        Assert.Empty((repoEvidence["parse_errors"] as JsonArray)!);
        Assert.Contains(
            (repoEvidence["workflows"] as JsonArray)!.OfType<JsonObject>(),
            w => ProtectRules.Text(w["file"]) == "release.yml");
    }

    private static JsonObject BuildRuleset(long id, string name, string target, string[] include, JsonArray rules) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["target"] = target,
        ["source_type"] = "Repository",
        ["source"] = GitRemoteProtectFixture.RepoSlug,
        ["enforcement"] = "active",
        ["details_accessible"] = true,
        ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = ProtectRules.StringArray(include), ["exclude"] = new JsonArray() } },
        ["bypass_actors"] = new JsonArray(),
        ["rules"] = rules,
    };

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
            ["immutable_releases"] = new JsonObject { ["enabled"] = true, ["enforced_by_owner"] = false },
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
