using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// Distinct Assessment responsibility: derives a baseline protection policy when none is supplied, compares current
/// remote state against the target policy, accounts for inherited rulesets and preserved unrelated configuration,
/// and detects lockouts, tag-immutability bypass hazards, unavailable checks, incompatible deployment refs,
/// sole-reviewer restrictions, silent weakenings, and insufficient administrative permissions.
/// </summary>
internal static class ProtectAssessment
{
    private static readonly HashSet<string> StandardGovernedEnvironments = new(StringComparer.OrdinalIgnoreCase)
    {
        "Production",
        "NuGet.org",
        "Docker Hub",
        "GitHub Packages",
    };

    public static JsonObject DerivePolicy(JsonObject snapshot)
    {
        var repo = snapshot["repository"] as JsonObject ?? new JsonObject();
        var defaultBranch = ProtectRules.Text(repo["default_branch"]) ?? "main";
        var existingRulesets = (snapshot["rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var existingEnvironments = (snapshot["environments"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var workflows = snapshot["workflows"] as JsonObject ?? ProtectWorkflowInspector.EmptyEvidence();
        var viewer = snapshot["viewer"] as JsonObject;
        var collaborators = (snapshot["collaborators"] as JsonArray ?? []).OfType<JsonObject>().ToArray();

        var branchRulesets = new JsonArray();
        var tagRulesets = new JsonArray();

        // 1. Default branch core protection ruleset.
        var existingMain = FindMainBranchRuleset(existingRulesets, defaultBranch);
        branchRulesets.Add(BuildDerivedMainBranchRuleset(existingMain, repo, defaultBranch));

        // 2. PR quality gate / required status checks ruleset.
        var existingChecksRuleset = FindStatusChecksRuleset(existingRulesets, defaultBranch);
        var prCandidates = (workflows["pr_check_candidates"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var aggregateGate = prCandidates.FirstOrDefault(c => ProtectRules.Flag(c["is_aggregate_gate"]));
        if (existingChecksRuleset is not null && !ReferenceEquals(existingChecksRuleset, existingMain))
        {
            branchRulesets.Add(BuildDerivedStatusChecksRuleset(existingChecksRuleset, aggregateGate));
        }
        else if (existingChecksRuleset is null && aggregateGate is not null)
        {
            var context = ProtectRules.Text(aggregateGate["context"])!;
            branchRulesets.Add(new JsonObject
            {
                ["name"] = context,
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
                                new JsonObject
                                {
                                    ["context"] = context,
                                    ["integration_id"] = ProtectRules.GitHubActionsIntegrationId,
                                }),
                        },
                    }),
            });
        }

        // 3. Separated tag rulesets: immutability (update+deletion, zero bypass) vs creation (admin bypass).
        var workflowTagPatterns = (workflows["release_tag_patterns"] as JsonArray ?? [])
            .Select(ProtectRules.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => NormalizeTagRef(t!))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var aliases = ReadStringArray(snapshot["release_tags"]?["aliases"])
            .Where(ProtectRules.IsAlias).Select(NormalizeTagRef).Distinct(StringComparer.Ordinal).ToArray();
        if (aliases.Length > 0 || ProtectRules.Flag(snapshot["release_tags"]?["has_exact"]))
        {
            workflowTagPatterns = MergeRefs(workflowTagPatterns, ["refs/tags/v*"]);
        }

        var existingTagRulesets = existingRulesets.Where(r => ProtectRules.Text(r["target"]) == "tag").ToArray();
        var tagPatterns = workflowTagPatterns.Length == 0 && existingTagRulesets.Length > 0
            ? ["refs/tags/v*"]
            : workflowTagPatterns;

        if (tagPatterns.Length > 0)
        {
            // Existing coverage is preserved and every workflow-derived release pattern is added to it, so newly
            // released tag shapes never stay unprotected behind an older, narrower ruleset.
            var existingImmutable = FindTagRulesetByRole(existingTagRulesets, isCreation: false);
            var existingCreation = FindTagRulesetByRole(existingTagRulesets, isCreation: true);
            var immutableRefs = existingImmutable is not null
                ? MergeRefs(ExtractIncludeRefs(existingImmutable, tagPatterns), workflowTagPatterns)
                : tagPatterns;
            var creationRefs = existingCreation is not null
                ? MergeRefs(ExtractIncludeRefs(existingCreation, tagPatterns), workflowTagPatterns)
                : tagPatterns;

            tagRulesets.Add(new JsonObject
            {
                ["name"] = ProtectRules.Text(existingImmutable?["name"]) ?? "Immutable release tags",
                ["enforcement"] = "active",
                ["include_refs"] = ProtectRules.StringArray(immutableRefs),
                ["exclude_refs"] = ProtectRules.StringArray(aliases),
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "update" },
                    new JsonObject { ["type"] = "deletion" }),
            });

            var creationBypass = existingCreation?["bypass_actors"] is JsonArray existingBypass && existingBypass.Count > 0
                ? (JsonArray)existingBypass.DeepClone()
                : new JsonArray(new JsonObject
                {
                    ["actor_id"] = ProtectRules.RepositoryAdminRoleId,
                    ["actor_type"] = "RepositoryRole",
                    ["bypass_mode"] = "always",
                });

            tagRulesets.Add(new JsonObject
            {
                ["name"] = ProtectRules.Text(existingCreation?["name"]) ?? "Release tag creation",
                ["enforcement"] = "active",
                ["include_refs"] = ProtectRules.StringArray(creationRefs),
                ["exclude_refs"] = new JsonArray(),
                ["bypass_actors"] = creationBypass,
                ["rules"] = new JsonArray(new JsonObject { ["type"] = "creation" }),
            });
        }

        if (aliases.Length > 0)
        {
            // Literal names only. A GitHub fnmatch star after a digit would also match patch and prerelease tags.
            tagRulesets.Insert(0, new JsonObject
            {
                ["name"] = AliasGuard,
                ["enforcement"] = "active",
                ["include_refs"] = ProtectRules.StringArray(aliases),
                ["exclude_refs"] = new JsonArray(),
                ["bypass_actors"] = new JsonArray(new JsonObject
                {
                    ["actor_id"] = ProtectRules.RepositoryAdminRoleId,
                    ["actor_type"] = "RepositoryRole",
                    ["bypass_mode"] = "always",
                }),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "creation" },
                    new JsonObject { ["type"] = "update" },
                    new JsonObject { ["type"] = "deletion" }),
            });
        }

        // 4. Deployment environments (only workflow-referenced or standard governed environments; preserve unrelated ones like `copilot`).
        var wfEnvironments = (workflows["environments"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(e => ProtectRules.Text(e["name"]) ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        var governedNames = new HashSet<string>(wfEnvironments.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in existingEnvironments)
        {
            var name = ProtectRules.Text(existing["name"]) ?? string.Empty;
            if (StandardGovernedEnvironments.Contains(name))
            {
                governedNames.Add(name);
            }
        }

        var policyEnvironments = new JsonArray();
        foreach (var name in governedNames.Order(StringComparer.OrdinalIgnoreCase))
        {
            var existing = existingEnvironments.FirstOrDefault(e => name.Equals(ProtectRules.Text(e["name"]), StringComparison.OrdinalIgnoreCase));
            wfEnvironments.TryGetValue(name, out var wfEnv);
            policyEnvironments.Add(BuildDerivedEnvironment(name, existing, wfEnv, defaultBranch, viewer, collaborators));
        }

        return new JsonObject
        {
            ["schema"] = ProtectRules.PolicySchema,
            ["derived"] = true,
            ["immutable_releases"] = true,
            ["branch_rulesets"] = branchRulesets,
            ["tag_rulesets"] = tagRulesets,
            ["environments"] = policyEnvironments,
            ["actions_workflow_permissions"] = new JsonObject
            {
                ["default_workflow_permissions"] = "read",
                ["can_approve_pull_request_reviews"] = false,
            },
        };
    }

    public static JsonObject Assess(JsonObject snapshot, JsonObject policy, bool allowWeaken = false)
    {
        var repo = snapshot["repository"] as JsonObject ?? new JsonObject();
        var fullName = ProtectRules.Text(repo["full_name"]) ?? string.Empty;
        var defaultBranch = ProtectRules.Text(repo["default_branch"]) ?? "main";
        var isAdmin = ProtectRules.Flag(repo["permissions"]?["admin"]);
        var accessIssues = (snapshot["access_issues"] as JsonArray ?? []).Select(ProtectRules.Text).Where(s => s is not null).ToArray();
        var existingRulesets = (snapshot["rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var inheritedRulesets = (snapshot["inherited_rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var effectiveBranchRules = (snapshot["effective_default_branch_rules"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var existingEnvironments = (snapshot["environments"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var existingWorkflowPerms = snapshot["actions_workflow_permissions"] as JsonObject;
        var collaborators = (snapshot["collaborators"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var workflows = snapshot["workflows"] as JsonObject ?? ProtectWorkflowInspector.EmptyEvidence();
        var observedChecks = (snapshot["observed_checks"] as JsonArray ?? []).OfType<JsonObject>().ToArray();

        var driftItems = new JsonArray();
        var findings = new JsonArray();
        var matchedRulesetIds = new HashSet<long>();
        var matchedEnvironmentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Permission and read-completeness assessment.
        // A repository ruleset whose details could not be read carries no rules or conditions, so planning against it
        // could replace protections nobody has seen. Treat it like any other unreadable governance endpoint.
        var unreadableRepositoryRulesets = existingRulesets
            .Where(r => ProtectRules.OptionalFlag(r["details_accessible"]) == false)
            .Select(r => $"ruleset/{ProtectRules.Long(r["id"])} ({ProtectRules.Text(r["name"])}): repository ruleset details unavailable");
        var criticalReadIssues = accessIssues
            .Where(i => i!.StartsWith("rulesets:", StringComparison.Ordinal)
                || i.StartsWith("tags:", StringComparison.Ordinal)
                || i.StartsWith("immutable-releases:", StringComparison.Ordinal)
                || i.StartsWith("environments:", StringComparison.Ordinal)
                || i.StartsWith("actions/permissions/workflow:", StringComparison.Ordinal))
            .Concat(unreadableRepositoryRulesets)
            .ToArray();
        if (criticalReadIssues.Length > 0)
        {
            AddFinding(findings, "insufficient_permissions", "blocking", "repository",
                $"Critical governance endpoints could not be read: {string.Join("; ", criticalReadIssues)}. Never assume unreadable settings are absent.");
        }

        if (!isAdmin)
        {
            AddFinding(findings, "insufficient_permissions", "blocking", "repository",
                $"Authenticated viewer lacks administrative permissions on {fullName}. Read-only assessment succeeded, but remote mutations require admin access.");
        }

        // Inherited policies assessment.
        var inheritedSummary = BuildInheritedSummary(inheritedRulesets, effectiveBranchRules, findings);

        // Build lookup of available PR status checks (workflow PR jobs + observed check-runs).
        var workflowPrCheckNames = (workflows["pr_check_candidates"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(c => ProtectRules.Text(c["context"]))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToHashSet(StringComparer.Ordinal);
        var observedCheckNames = observedChecks
            .Select(c => ProtectRules.Text(c["context"]))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToHashSet(StringComparer.Ordinal);
        var hasWorkflowFiles = (workflows["workflows"] as JsonArray ?? []).Count > 0;
        var pushCapableCount = collaborators.Count(c => ProtectRules.Flag(c["push"]) || ProtectRules.Flag(c["admin"]));

        // 1. Assess desired branch rulesets.
        foreach (var desired in (policy["branch_rulesets"] as JsonArray ?? []).OfType<JsonObject>())
        {
            AssessRuleset(desired, "branch", repo, defaultBranch, existingRulesets, inheritedRulesets,
                workflowPrCheckNames, observedCheckNames, hasWorkflowFiles, pushCapableCount,
                allowWeaken, matchedRulesetIds, driftItems, findings);
        }

        // 2. Assess desired tag rulesets (including strict separation of creation vs update/deletion).
        var desiredTagRulesets = (policy["tag_rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var hasReleaseTagWorkflows = (workflows["release_tag_patterns"] as JsonArray ?? []).Count > 0;
        foreach (var desired in desiredTagRulesets)
        {
            AssessRuleset(desired, "tag", repo, defaultBranch, existingRulesets, inheritedRulesets,
                workflowPrCheckNames, observedCheckNames, hasWorkflowFiles, pushCapableCount,
                allowWeaken, matchedRulesetIds, driftItems, findings);
            if (ProtectRules.Text(desired["name"]) == AliasGuard)
            {
                var known = ReadStringArray(snapshot["release_tags"]?["aliases"]).Where(ProtectRules.IsAlias).Select(NormalizeTagRef);
                var refs = ReadStringArray(desired["include_refs"]);
                if (refs.Length == 0 || refs.Except(known, StringComparer.Ordinal).Any()
                    || ProtectRules.Text(desired["enforcement"]) != "active"
                    || ReadStringArray(desired["exclude_refs"]).Length != 0
                    || !GetRuleTypes(desired["rules"] as JsonArray).SetEquals(["creation", "update", "deletion"])
                    || !IsRepositoryAdminBypassOnly(desired["bypass_actors"] as JsonArray))
                {
                    AddFinding(findings, "unsafe_alias_guard", "blocking", AliasGuard, "Restrict all mutations to authorized actors on observed literal floating aliases only.");
                }
            }
            else
            {
                ValidateTagSeparationRules(desired, hasReleaseTagWorkflows, findings);
            }
        }

        var guard = desiredTagRulesets.FirstOrDefault(r => ProtectRules.Text(r["name"]) == AliasGuard);
        var guarded = ReadStringArray(guard?["include_refs"]);
        var observed = ReadStringArray(snapshot["release_tags"]?["aliases"]).Where(ProtectRules.IsAlias).Select(NormalizeTagRef);
        foreach (var desired in desiredTagRulesets.Where(r => GetRuleTypes(r["rules"] as JsonArray).Overlaps(["update", "deletion"])))
        {
            var exclusions = ReadStringArray(desired["exclude_refs"]);
            if (observed.Any(alias => RefCovered(alias, exclusions) && !guarded.Contains(alias, StringComparer.Ordinal)))
            {
                AddFinding(findings, "unguarded_alias", "blocking", AliasGuard, "Install the alias restrictions before exempting floating tags from immutability.");
            }
        }

        var guardBypass = NormalizeBypassKeys(guard?["bypass_actors"] as JsonArray);
        // Repository exclusions cannot override another active ruleset that blocks the intended alias writers.
        foreach (var other in inheritedRulesets.Concat(existingRulesets.Where(r => !matchedRulesetIds.Contains(ProtectRules.Long(r["id"]) ?? -1))))
        {
            if (guarded.Length == 0 || ProtectRules.Text(other["target"]) != "tag"
                || ProtectRules.Text(other["enforcement"]) != "active"
                || (guardBypass.Count > 0 && guardBypass.IsSubsetOf(NormalizeBypassKeys(other["bypass_actors"] as JsonArray)))
                || !GetRuleTypes(other["rules"] as JsonArray).Overlaps(["creation", "update", "deletion"])) continue;

            var included = ReadStringArray(other["conditions"]?["ref_name"]?["include"]);
            var excluded = ReadStringArray(other["conditions"]?["ref_name"]?["exclude"]);
            if (guarded.Any(alias => (included.Contains("~ALL") || RefCovered(alias, included)) && !RefCovered(alias, excluded)))
            {
                AddFinding(findings, "alias_updates_blocked", "blocking", AliasGuard,
                    $"Ruleset '{ProtectRules.Text(other["name"])}' still restricts floating aliases. Resolve with its owner before migration.");
            }
        }

        // Also warn if any unmatched existing tag ruleset combines creation + update/deletion with bypass actors!
        foreach (var existingTag in existingRulesets.Where(r => ProtectRules.Text(r["target"]) == "tag"))
        {
            var id = ProtectRules.Long(existingTag["id"]);
            if (id is { } rid && matchedRulesetIds.Contains(rid)) continue;
            var ruleTypes = GetRuleTypes(existingTag["rules"] as JsonArray);
            var hasBypass = (existingTag["bypass_actors"] as JsonArray ?? []).Count > 0;
            if (hasBypass && (ruleTypes.Contains("update") || ruleTypes.Contains("deletion")))
            {
                AddFinding(findings, "tag_immutability_bypass", "warning", $"tag_ruleset:{ProtectRules.Text(existingTag["name"])}",
                    $"Existing tag ruleset '{ProtectRules.Text(existingTag["name"])}' grants bypass actors alongside update/deletion restrictions, allowing authorized actors to mutate or delete tags.");
            }
        }

        // 3. Assess deployment environments.
        var wfEnvMap = (workflows["environments"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(e => ProtectRules.Text(e["name"]) ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        var protectedBranches = ProtectedBranchPatterns(snapshot, existingRulesets, inheritedRulesets, defaultBranch);
        foreach (var desiredEnv in (policy["environments"] as JsonArray ?? []).OfType<JsonObject>())
        {
            AssessEnvironment(desiredEnv, existingEnvironments, wfEnvMap, protectedBranches, pushCapableCount, allowWeaken, matchedEnvironmentNames, driftItems, findings);
        }

        // 4. Assess GitHub Actions workflow permissions.
        if (policy["actions_workflow_permissions"] is JsonObject desiredWorkflowPerms)
        {
            AssessWorkflowPermissions(desiredWorkflowPerms, existingWorkflowPerms, allowWeaken, driftItems, findings);
        }

        if (policy.ContainsKey("immutable_releases"))
        {
            AssessImmutableReleases(snapshot["immutable_releases"] as JsonObject,
                ProtectRules.OptionalFlag(policy["immutable_releases"]), allowWeaken, driftItems, findings);
        }

        // 5. Inventory preserved unrelated configuration.
        var preservedUnrelated = BuildPreservedInventory(snapshot, existingRulesets, inheritedRulesets, existingEnvironments, matchedRulesetIds, matchedEnvironmentNames);

        var blockingFindings = findings.OfType<JsonObject>().Where(f => ProtectRules.Text(f["severity"]) == "blocking").ToArray();
        var nonPermissionBlockers = blockingFindings.Where(f => ProtectRules.Text(f["code"]) != "insufficient_permissions").ToArray();
        var driftCount = driftItems.OfType<JsonObject>().Count(d => ProtectRules.Text(d["status"]) is not ("compliant" or "inherited_covered"));
        var weakeningCount = findings.OfType<JsonObject>().Count(f => ProtectRules.Text(f["code"]) == "weakening_detected");
        var policyDeviationCount = findings.OfType<JsonObject>().Count(f => ProtectRules.Text(f["code"]) is "admin_bypass_recovery_policy" or "sole_reviewer_deadlock_remediation");

        string overallStatus;
        if (criticalReadIssues.Length > 0)
        {
            overallStatus = "incomplete";
        }
        else if (nonPermissionBlockers.Length > 0)
        {
            overallStatus = "blocked";
        }
        else if (driftCount > 0)
        {
            overallStatus = "drift_detected";
        }
        else
        {
            overallStatus = "compliant";
        }

        var canApply = isAdmin && criticalReadIssues.Length == 0 && nonPermissionBlockers.Length == 0;

        return new JsonObject
        {
            ["schema"] = ProtectRules.AssessmentSchema,
            ["repository"] = fullName,
            ["default_branch"] = defaultBranch,
            ["snapshot_key"] = ProtectRules.Text(snapshot["snapshot_key"]) ?? ProtectRules.GetSnapshotKey(snapshot),
            ["status"] = overallStatus,
            ["can_apply"] = canApply,
            ["allow_weaken"] = allowWeaken,
            ["drift_count"] = driftCount,
            ["blocking_count"] = blockingFindings.Length,
            ["weakening_count"] = weakeningCount,
            ["policy_deviation_count"] = policyDeviationCount,
            ["drift_items"] = driftItems,
            ["findings"] = findings,
            ["inherited_policies"] = inheritedSummary,
            ["preserved_unrelated"] = preservedUnrelated,
        };
    }

    private static void AssessRuleset(
        JsonObject desired,
        string target,
        JsonObject repo,
        string defaultBranch,
        JsonObject[] existingRulesets,
        JsonObject[] inheritedRulesets,
        HashSet<string> workflowPrChecks,
        HashSet<string> observedChecks,
        bool hasWorkflowFiles,
        int pushCapableCount,
        bool allowWeaken,
        HashSet<long> matchedRulesetIds,
        JsonArray driftItems,
        JsonArray findings)
    {
        var name = ProtectRules.Text(desired["name"]) ?? string.Empty;
        var scope = $"{target}_ruleset:{name}";
        var desiredRules = (desired["rules"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var desiredRuleTypes = GetRuleTypes(desired["rules"] as JsonArray);
        var desiredBypass = (desired["bypass_actors"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var desiredEnforcement = ProtectRules.Text(desired["enforcement"]) ?? "active";
        var desiredExclude = ReadStringArray(desired["exclude_refs"]);

        // Match existing repository ruleset by target + name, or fallback for tag/status-check functional match.
        var existing = MatchExistingRuleset(existingRulesets, target, name, desiredRuleTypes, matchedRulesetIds);
        if (existing is not null && ProtectRules.Long(existing["id"]) is { } existingId)
        {
            matchedRulesetIds.Add(existingId);
        }

        // Validate the rules an update would actually write: parameters the policy omits keep their existing values, so
        // an omitted approval count still counts toward lockout checks against the policy's bypass actors.
        var existingRules = (existing?["rules"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var effectiveRules = desiredRules
            .Select(r =>
            {
                var ruleType = ProtectRules.Text(r["type"]) ?? string.Empty;
                return ProtectRules.MergeRule(ruleType, r, existingRules.FirstOrDefault(e => ProtectRules.Text(e["type"]) == ruleType));
            })
            .ToArray();

        // Validate status checks & trusted providers.
        foreach (var rule in effectiveRules.Where(r => ProtectRules.Text(r["type"]) == "required_status_checks"))
        {
            var checks = (rule["parameters"]?["required_status_checks"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
            foreach (var check in checks)
            {
                var context = ProtectRules.Text(check["context"]) ?? string.Empty;
                var integrationId = ProtectRules.Long(check["integration_id"]);
                if (integrationId is null or <= 0)
                {
                    AddFinding(findings, "untrusted_status_check_provider", "blocking", scope,
                        $"Required status check '{context}' omits a trusted integration_id (use {ProtectRules.GitHubActionsIntegrationId} for GitHub Actions). Leaving integration_id unset allows any source to satisfy the check.");
                }

                if (!string.IsNullOrWhiteSpace(context)
                    && (hasWorkflowFiles || observedChecks.Count > 0)
                    && !workflowPrChecks.Contains(context)
                    && !observedChecks.Contains(context))
                {
                    AddFinding(findings, "unavailable_required_check", "blocking", scope,
                        $"Required status check '{context}' was not found in PR-triggered workflows for '{defaultBranch}' or in recent GitHub check runs. Requiring an unavailable check will block merges.");
                }
            }
        }

        // Validate pull_request rules for lockouts and sole-reviewer restrictions.
        foreach (var rule in effectiveRules.Where(r => ProtectRules.Text(r["type"]) == "pull_request"))
        {
            var parameters = rule["parameters"] as JsonObject;
            var requiredApprovals = ProtectRules.Int(parameters?["required_approving_review_count"]) ?? 0;
            if (requiredApprovals >= 1 && desiredBypass.Length == 0 && pushCapableCount is > 0 and <= 1)
            {
                AddFinding(findings, "sole_reviewer_lockout", "blocking", scope,
                    $"Branch ruleset '{name}' requires {requiredApprovals} approving review(s) with no bypass actors, but only {pushCapableCount} collaborator has push/admin access. A sole maintainer cannot self-approve pull requests.");
            }

            if (parameters?["allowed_merge_methods"] is JsonArray methods)
            {
                var allowed = methods.Select(ProtectRules.Text).Where(s => s is not null).ToArray();
                if (allowed.Length == 0)
                {
                    AddFinding(findings, "potential_lockout", "blocking", scope,
                        $"Branch ruleset '{name}' allows zero merge methods, which would prevent merging pull requests.");
                }
                else
                {
                    var compatibleCount = allowed.Count(m => m switch
                    {
                        "merge" => ProtectRules.OptionalFlag(repo["allow_merge_commit"]) != false,
                        "squash" => ProtectRules.OptionalFlag(repo["allow_squash_merge"]) != false,
                        "rebase" => ProtectRules.OptionalFlag(repo["allow_rebase_merge"]) != false,
                        _ => true,
                    });
                    if (compatibleCount == 0)
                    {
                        AddFinding(findings, "potential_lockout", "blocking", scope,
                            $"Branch ruleset '{name}' allows only [{string.Join(", ", allowed)}], none of which are enabled in repository merge settings.");
                    }
                }
            }
        }

        if (existing is null)
        {
            // Check if an active inherited ruleset already fully satisfies this ruleset's rules.
            var inheritedMatch = FindInheritedCoverage(inheritedRulesets, target, desired);
            driftItems.Add(new JsonObject
            {
                ["domain"] = target == "branch" ? "branch_ruleset" : "tag_ruleset",
                ["name"] = name,
                ["status"] = inheritedMatch is not null ? "inherited_covered" : "missing",
                ["existing_id"] = null,
                ["details"] = inheritedMatch is not null
                    ? $"Covered by inherited {ProtectRules.Text(inheritedMatch["source_type"])} ruleset '{ProtectRules.Text(inheritedMatch["name"])}' ({ProtectRules.Text(inheritedMatch["source"])})."
                    : $"Repository {target} ruleset '{name}' does not exist yet.",
            });
            return;
        }

        var changes = new List<string>();
        var weakenings = new List<string>();
        CompareExistingRuleset(existing, desired, changes, weakenings);

        if (weakenings.Count > 0)
        {
            AddFinding(findings, "weakening_detected", allowWeaken ? "warning" : "blocking", scope,
                $"Proposed changes to {target} ruleset '{name}' would weaken existing protections: {string.Join("; ", weakenings)}." +
                (allowWeaken ? " Allowed because --allow-weaken was explicitly specified." : " Preserve stricter settings or pass --allow-weaken only with explicit authorization."));
        }

        var status = weakenings.Count > 0 && !allowWeaken
            ? "weaker_proposed"
            : changes.Count > 0 ? "drifted" : "compliant";

        driftItems.Add(new JsonObject
        {
            ["domain"] = target == "branch" ? "branch_ruleset" : "tag_ruleset",
            ["name"] = name,
            ["existing_name"] = ProtectRules.Text(existing["name"]),
            ["existing_id"] = ProtectRules.Long(existing["id"]),
            ["status"] = status,
            ["changes"] = ProtectRules.StringArray(changes),
            ["weakenings"] = ProtectRules.StringArray(weakenings),
            ["details"] = changes.Count == 0
                ? $"Repository {target} ruleset '{name}' matches policy."
                : string.Join("; ", changes),
        });
    }

    private static void AssessImmutableReleases(JsonObject? evidence, bool? desired, bool allowWeaken, JsonArray drift, JsonArray findings)
    {
        const string domain = "immutable_releases";
        if (ProtectRules.OptionalFlag(evidence?["enabled"]) is not bool enabled
            || ProtectRules.OptionalFlag(evidence?["enforced_by_owner"]) is not bool enforced
            || (enforced && !enabled) || desired is null)
        {
            AddFinding(findings, "immutable_releases_unknown", "blocking", domain,
                "Require explicit enabled and enforced_by_owner evidence and a boolean policy. A masked 404 cannot establish disabled state.");
            return;
        }

        var changed = enabled != desired;
        var weakening = changed && enabled;
        if (weakening)
        {
            AddFinding(findings, "weakening_detected", allowWeaken && !enforced ? "warning" : "blocking", domain,
                enforced ? "Owner enforcement cannot be overridden." : "Disabling immutable releases weakens protection for future releases.");
        }

        var detail = $"Immutable releases enabled={enabled}, enforced_by_owner={enforced}, requested={desired}";
        drift.Add(new JsonObject
        {
            ["domain"] = domain,
            ["name"] = "Immutable releases",
            ["status"] = !changed ? "compliant" : weakening && (!allowWeaken || enforced) ? "weaker_proposed" : "drifted",
            ["changes"] = changed ? new JsonArray(detail) : new JsonArray(),
            ["weakenings"] = weakening ? new JsonArray(detail) : new JsonArray(),
            ["details"] = detail,
        });
    }

    internal const string AliasGuard = "Authorized floating version aliases";

    private static void ValidateTagSeparationRules(JsonObject desiredTagRuleset, bool hasReleaseTagWorkflows, JsonArray findings)
    {
        var name = ProtectRules.Text(desiredTagRuleset["name"]) ?? string.Empty;
        var scope = $"tag_ruleset:{name}";
        var ruleTypes = GetRuleTypes(desiredTagRuleset["rules"] as JsonArray);
        var bypassActors = (desiredTagRuleset["bypass_actors"] as JsonArray ?? []).OfType<JsonObject>().ToArray();

        var hasCreation = ruleTypes.Contains("creation");
        var hasImmutability = ruleTypes.Contains("update") || ruleTypes.Contains("deletion");

        if (hasImmutability && bypassActors.Length > 0)
        {
            AddFinding(findings, "tag_immutability_bypass", "blocking", scope,
                $"Tag ruleset '{name}' grants bypass actors on update/deletion restrictions. Separate authorized tag creation from tag immutability so authorized creators cannot update or delete release tags.");
        }
        else if (hasCreation && hasImmutability)
        {
            AddFinding(findings, "tag_immutability_bypass", "blocking", scope,
                $"Tag ruleset '{name}' combines creation with update/deletion rules in one ruleset. Separate creation into its own ruleset with authorized bypass actors and keep update/deletion in an immutable ruleset with zero bypass actors.");
        }

        if (hasCreation && !hasImmutability && bypassActors.Length == 0 && hasReleaseTagWorkflows)
        {
            AddFinding(findings, "potential_lockout", "blocking", scope,
                $"Tag ruleset '{name}' restricts tag creation with zero bypass actors while release workflows require tag pushes. Grant an authorized creator role/actor bypass on the creation ruleset only.");
        }
    }

    private static void AssessEnvironment(
        JsonObject desired,
        JsonObject[] existingEnvironments,
        Dictionary<string, JsonObject> wfEnvMap,
        string[] protectedBranches,
        int pushCapableCount,
        bool allowWeaken,
        HashSet<string> matchedEnvironmentNames,
        JsonArray driftItems,
        JsonArray findings)
    {
        var name = ProtectRules.Text(desired["name"]) ?? string.Empty;
        var existing = existingEnvironments.FirstOrDefault(e => name.Equals(ProtectRules.Text(e["name"]), StringComparison.OrdinalIgnoreCase));
        var scope = $"environment:{name}";
        matchedEnvironmentNames.Add(name);

        var desiredReviewers = (desired["reviewers"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var desiredPreventSelfReview = ProtectRules.OptionalFlag(desired["prevent_self_review"]);
        var desiredCanAdminsBypass = ProtectRules.OptionalFlag(desired["can_admins_bypass"]);
        var desiredWaitTimer = ProtectRules.Int(desired["wait_timer"]);
        var desiredDepPolicy = desired["deployment_branch_policy"] as JsonObject;
        var desiredCustomRefs = (desired["custom_branch_policies"] as JsonArray ?? []).OfType<JsonObject>().ToArray();

        // Check sole-reviewer lockout risk.
        var allUsers = desiredReviewers.Length > 0 && desiredReviewers.All(r => string.Equals(ProtectRules.Text(r["type"]), "User", StringComparison.OrdinalIgnoreCase));
        var distinctUserIds = desiredReviewers
            .Select(r => ProtectRules.Long(r["id"])?.ToString() ?? ProtectRules.Text(r["login"]) ?? string.Empty)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var isSoleReviewer = (allUsers && distinctUserIds <= 1) || (pushCapableCount is > 0 and <= 1 && distinctUserIds <= 1);
        if (desiredPreventSelfReview == true && desiredReviewers.Length > 0 && isSoleReviewer)
        {
            AddFinding(findings, "sole_reviewer_lockout", "blocking", scope,
                $"Environment '{name}' enables prevent_self_review with only {distinctUserIds} reviewer(s). A sole maintainer would be locked out from approving their own deployments.");
        }

        // Check deployment branch/tag policy lockout & workflow ref compatibility.
        var useProtected = ProtectRules.Flag(desiredDepPolicy?["protected_branches"]);
        var useCustom = ProtectRules.Flag(desiredDepPolicy?["custom_branch_policies"]);
        if (useProtected && useCustom)
        {
            AddFinding(findings, "incompatible_deployment_ref", "blocking", scope,
                $"Environment '{name}' cannot set both protected_branches and custom_branch_policies to true.");
        }

        if (useCustom && desiredCustomRefs.Length == 0)
        {
            AddFinding(findings, "potential_lockout", "blocking", scope,
                $"Environment '{name}' enables custom_branch_policies with zero allowed branch or tag patterns, blocking all deployments.");
        }

        if (wfEnvMap.TryGetValue(name, out var wfEnv))
        {
            var requiredRefs = (wfEnv["required_refs"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
            if ((useProtected || useCustom) && ProtectRules.Flag(wfEnv["dynamic_ref_warning"]))
            {
                // Push triggers without a branch or tag filter deploy from refs no finite pattern list represents.
                // Introducing a restriction would silently stop those deployments; keeping an existing one is the status quo.
                var existingRestricted = existing?["deployment_branch_policy"] is JsonObject exPolicy
                    && (ProtectRules.Flag(exPolicy["protected_branches"]) || ProtectRules.Flag(exPolicy["custom_branch_policies"]));
                var workflowsText = string.Join(", ", ReadStringArray(wfEnv["workflows"]));
                AddFinding(findings, "incompatible_deployment_ref", existingRestricted ? "warning" : "blocking", scope,
                    $"Environment '{name}' is deployed by push triggers without a branch or tag filter ({workflowsText}), so deployments can run from any ref. " +
                    (existingRestricted
                        ? "The existing deployment ref restriction already limits them; review it against those workflows."
                        : "Restricting deployment refs would block them. Add explicit branch/tag filters to the workflows or keep the environment unrestricted."));
            }

            if (useProtected)
            {
                var requiredTags = requiredRefs.Where(r => ProtectRules.Text(r["type"]) == "tag").Select(r => ProtectRules.Text(r["name"])).ToArray();
                if (requiredTags.Length > 0)
                {
                    AddFinding(findings, "incompatible_deployment_ref", "blocking", scope,
                        $"Environment '{name}' uses protected_branches=true, which rejects tag deployments required by workflows ({string.Join(", ", requiredTags)}). Use custom_branch_policies with explicit branch and tag patterns.");
                }
            }
            else if (useCustom)
            {
                foreach (var req in requiredRefs)
                {
                    var reqName = ProtectRules.Text(req["name"]) ?? string.Empty;
                    var reqType = ProtectRules.Text(req["type"]) ?? "branch";
                    var covered = desiredCustomRefs.Any(p =>
                        string.Equals(ProtectRules.Text(p["type"]) ?? "branch", reqType, StringComparison.OrdinalIgnoreCase)
                        && RefPatternCovers(ProtectRules.Text(p["name"]) ?? string.Empty, reqName));
                    if (!covered)
                    {
                        AddFinding(findings, "incompatible_deployment_ref", "blocking", scope,
                            $"Environment '{name}' custom deployment policies do not permit required workflow {reqType} ref '{reqName}'.");
                    }
                }
            }
        }

        if (existing is null)
        {
            driftItems.Add(new JsonObject
            {
                ["domain"] = "environment",
                ["name"] = name,
                ["status"] = "missing",
                ["details"] = $"Deployment environment '{name}' does not exist yet.",
            });
            return;
        }

        var changes = new List<string>();
        var weakenings = new List<string>();
        CompareExistingEnvironment(existing, desired, scope, isSoleReviewer, protectedBranches, changes, weakenings, findings);

        if (weakenings.Count > 0)
        {
            AddFinding(findings, "weakening_detected", allowWeaken ? "warning" : "blocking", scope,
                $"Proposed changes to environment '{name}' would weaken existing protections: {string.Join("; ", weakenings)}." +
                (allowWeaken ? " Allowed because --allow-weaken was explicitly specified." : " Preserve stricter settings or pass --allow-weaken only with explicit authorization."));
        }

        var status = weakenings.Count > 0 && !allowWeaken
            ? "weaker_proposed"
            : changes.Count > 0 ? "drifted" : "compliant";

        driftItems.Add(new JsonObject
        {
            ["domain"] = "environment",
            ["name"] = name,
            ["status"] = status,
            ["changes"] = ProtectRules.StringArray(changes),
            ["weakenings"] = ProtectRules.StringArray(weakenings),
            ["details"] = changes.Count == 0
                ? $"Deployment environment '{name}' matches policy."
                : string.Join("; ", changes),
        });
    }

    private static void AssessWorkflowPermissions(
        JsonObject desired,
        JsonObject? existing,
        bool allowWeaken,
        JsonArray driftItems,
        JsonArray findings)
    {
        if (existing is null)
        {
            driftItems.Add(new JsonObject
            {
                ["domain"] = "actions_workflow_permissions",
                ["name"] = "GitHub Actions workflow permissions",
                ["status"] = "unverifiable",
                ["details"] = "GitHub Actions workflow permissions could not be read.",
            });
            return;
        }

        var desiredPerm = ProtectRules.Text(desired["default_workflow_permissions"]) ?? "read";
        var existingPerm = ProtectRules.Text(existing["default_workflow_permissions"]) ?? string.Empty;
        var desiredApprove = ProtectRules.Flag(desired["can_approve_pull_request_reviews"]);
        var existingApprove = ProtectRules.Flag(existing["can_approve_pull_request_reviews"]);

        var changes = new List<string>();
        var weakenings = new List<string>();

        if (!desiredPerm.Equals(existingPerm, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add($"default_workflow_permissions: {existingPerm} -> {desiredPerm}");
            if (existingPerm.Equals("read", StringComparison.OrdinalIgnoreCase) && desiredPerm.Equals("write", StringComparison.OrdinalIgnoreCase))
            {
                weakenings.Add("default_workflow_permissions would broaden from 'read' to 'write'");
            }
        }

        if (desiredApprove != existingApprove)
        {
            changes.Add($"can_approve_pull_request_reviews: {existingApprove} -> {desiredApprove}");
            if (!existingApprove && desiredApprove)
            {
                weakenings.Add("can_approve_pull_request_reviews would broaden from false to true");
            }
        }

        if (weakenings.Count > 0)
        {
            AddFinding(findings, "weakening_detected", allowWeaken ? "warning" : "blocking", "actions_workflow_permissions",
                $"Proposed GitHub Actions workflow permissions would weaken existing settings: {string.Join("; ", weakenings)}." +
                (allowWeaken ? " Allowed because --allow-weaken was explicitly specified." : " Preserve least-privilege settings or pass --allow-weaken explicitly."));
        }

        var status = weakenings.Count > 0 && !allowWeaken
            ? "weaker_proposed"
            : changes.Count > 0 ? "drifted" : "compliant";

        driftItems.Add(new JsonObject
        {
            ["domain"] = "actions_workflow_permissions",
            ["name"] = "GitHub Actions workflow permissions",
            ["status"] = status,
            ["changes"] = ProtectRules.StringArray(changes),
            ["weakenings"] = ProtectRules.StringArray(weakenings),
            ["details"] = changes.Count == 0
                ? "GitHub Actions workflow permissions match policy."
                : string.Join("; ", changes),
        });
    }

    private static void CompareExistingRuleset(JsonObject existing, JsonObject desired, List<string> changes, List<string> weakenings)
    {
        var existingEnforcement = ProtectRules.Text(existing["enforcement"]) ?? "active";
        var desiredEnforcement = ProtectRules.Text(desired["enforcement"]) ?? "active";
        if (!existingEnforcement.Equals(desiredEnforcement, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add($"enforcement: {existingEnforcement} -> {desiredEnforcement}");
            if (EnforcementRank(desiredEnforcement) < EnforcementRank(existingEnforcement))
            {
                weakenings.Add($"enforcement would relax from '{existingEnforcement}' to '{desiredEnforcement}'");
            }
        }

        var existingInclude = ReadStringArray(existing["conditions"]?["ref_name"]?["include"]);
        var desiredInclude = ReadStringArray(desired["include_refs"]);
        if (!existingInclude.Order(StringComparer.Ordinal).SequenceEqual(desiredInclude.Order(StringComparer.Ordinal)))
        {
            changes.Add($"include_refs: [{string.Join(", ", existingInclude)}] -> [{string.Join(", ", desiredInclude)}]");
            var lostRefs = existingInclude.Where(e => !RefCovered(e, desiredInclude)).ToArray();
            if (lostRefs.Length > 0)
            {
                weakenings.Add($"include_refs would drop protection for refs ({string.Join(", ", lostRefs)})");
            }
        }

        var existingExclude = ReadStringArray(existing["conditions"]?["ref_name"]?["exclude"]);
        var desiredExclude = ReadStringArray(desired["exclude_refs"]);
        if (!existingExclude.Order(StringComparer.Ordinal).SequenceEqual(desiredExclude.Order(StringComparer.Ordinal)))
        {
            changes.Add($"exclude_refs: [{string.Join(", ", existingExclude)}] -> [{string.Join(", ", desiredExclude)}]");
            if (desiredExclude.Except(existingExclude, StringComparer.Ordinal).Any())
            {
                weakenings.Add($"additional ref exclusions would narrow protection ({string.Join(", ", desiredExclude.Except(existingExclude, StringComparer.Ordinal))})");
            }
        }

        var existingBypass = NormalizeBypassKeys(existing["bypass_actors"] as JsonArray);
        var desiredBypass = NormalizeBypassKeys(desired["bypass_actors"] as JsonArray);
        if (!existingBypass.SetEquals(desiredBypass))
        {
            changes.Add($"bypass_actors: {existingBypass.Count} -> {desiredBypass.Count}");
            if (desiredBypass.Except(existingBypass).Any())
            {
                weakenings.Add("additional bypass_actors would be added to an existing ruleset");
            }
        }

        var existingRules = (existing["rules"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(r => ProtectRules.Text(r["type"]) ?? string.Empty, StringComparer.Ordinal);
        var desiredRules = (desired["rules"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(r => ProtectRules.Text(r["type"]) ?? string.Empty, StringComparer.Ordinal);

        foreach (var (ruleType, desiredRule) in desiredRules)
        {
            if (!existingRules.TryGetValue(ruleType, out var existingRule))
            {
                changes.Add($"add rule '{ruleType}'");
                continue;
            }

            if (ruleType == "pull_request")
            {
                ComparePullRequestRule(existingRule["parameters"] as JsonObject, desiredRule["parameters"] as JsonObject, changes, weakenings);
            }
            else if (ruleType == "required_status_checks")
            {
                CompareStatusChecksRule(existingRule["parameters"] as JsonObject, desiredRule["parameters"] as JsonObject, changes, weakenings);
            }
        }
        // Note: existing rule types NOT mentioned in `desiredRules` are preserved automatically during PUT so we never silently drop unrelated rules!
    }

    private static void ComparePullRequestRule(JsonObject? existing, JsonObject? desired, List<string> changes, List<string> weakenings)
    {
        if (desired is null) return;
        var exCount = ProtectRules.Int(existing?["required_approving_review_count"]) ?? 0;
        var deCount = ProtectRules.Int(desired["required_approving_review_count"]) ?? exCount;
        if (deCount != exCount)
        {
            changes.Add($"required_approving_review_count: {exCount} -> {deCount}");
            if (deCount < exCount) weakenings.Add($"required_approving_review_count would decrease from {exCount} to {deCount}");
        }

        CompareBoolTightening("dismiss_stale_reviews_on_push");
        CompareBoolTightening("require_code_owner_review");
        CompareBoolTightening("require_last_push_approval");
        CompareBoolTightening("required_review_thread_resolution");

        if (desired["allowed_merge_methods"] is JsonArray desiredMethodsNode)
        {
            var existingMethods = ReadStringArray(existing?["allowed_merge_methods"]);
            var desiredMethods = ReadStringArray(desiredMethodsNode);
            if (!existingMethods.Order(StringComparer.Ordinal).SequenceEqual(desiredMethods.Order(StringComparer.Ordinal)))
            {
                changes.Add($"allowed_merge_methods: [{string.Join(", ", existingMethods)}] -> [{string.Join(", ", desiredMethods)}]");
                if (existingMethods.Length > 0 && desiredMethods.Except(existingMethods, StringComparer.Ordinal).Any())
                {
                    weakenings.Add($"allowed_merge_methods would add previously disallowed method(s): {string.Join(", ", desiredMethods.Except(existingMethods, StringComparer.Ordinal))}");
                }
            }
        }

        void CompareBoolTightening(string field)
        {
            if (desired[field] is null) return;
            var exVal = ProtectRules.Flag(existing?[field]);
            var deVal = ProtectRules.Flag(desired[field]);
            if (exVal != deVal)
            {
                changes.Add($"{field}: {exVal} -> {deVal}");
                if (exVal && !deVal) weakenings.Add($"{field} would relax from true to false");
            }
        }
    }

    private static void CompareStatusChecksRule(JsonObject? existing, JsonObject? desired, List<string> changes, List<string> weakenings)
    {
        if (desired is null) return;
        if (desired["strict_required_status_checks_policy"] is not null)
        {
            var exStrict = ProtectRules.Flag(existing?["strict_required_status_checks_policy"]);
            var deStrict = ProtectRules.Flag(desired["strict_required_status_checks_policy"]);
            if (exStrict != deStrict)
            {
                changes.Add($"strict_required_status_checks_policy: {exStrict} -> {deStrict}");
                if (exStrict && !deStrict) weakenings.Add("strict_required_status_checks_policy would relax from true to false");
            }
        }

        var existingChecks = (existing?["required_status_checks"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(c => (Context: ProtectRules.Text(c["context"]) ?? string.Empty, IntegrationId: ProtectRules.Long(c["integration_id"])))
            .ToArray();
        var desiredChecks = (desired["required_status_checks"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(c => (Context: ProtectRules.Text(c["context"]) ?? string.Empty, IntegrationId: ProtectRules.Long(c["integration_id"])))
            .ToArray();

        foreach (var ex in existingChecks)
        {
            if (!desiredChecks.Any(d => d.Context.Equals(ex.Context, StringComparison.Ordinal)))
            {
                changes.Add($"remove required check '{ex.Context}'");
                weakenings.Add($"existing required status check '{ex.Context}' would be removed");
            }
        }

        foreach (var de in desiredChecks)
        {
            var match = existingChecks.FirstOrDefault(e => e.Context.Equals(de.Context, StringComparison.Ordinal));
            if (string.IsNullOrEmpty(match.Context))
            {
                changes.Add($"add required check '{de.Context}' (integration_id={de.IntegrationId})");
            }
            else if (match.IntegrationId != de.IntegrationId)
            {
                changes.Add($"required check '{de.Context}' integration_id: {match.IntegrationId?.ToString() ?? "any"} -> {de.IntegrationId?.ToString() ?? "any"}");
                if (match.IntegrationId is > 0 && de.IntegrationId is null or <= 0)
                {
                    weakenings.Add($"required check '{de.Context}' would lose its trusted provider binding");
                }
            }
        }
    }

    private static void CompareExistingEnvironment(
        JsonObject existing,
        JsonObject desired,
        string scope,
        bool isSoleReviewer,
        string[] protectedBranches,
        List<string> changes,
        List<string> weakenings,
        JsonArray findings)
    {
        if (desired["can_admins_bypass"] is not null)
        {
            var exBypass = ProtectRules.OptionalFlag(existing["can_admins_bypass"]) ?? true;
            var deBypass = ProtectRules.Flag(desired["can_admins_bypass"]);
            if (exBypass != deBypass)
            {
                changes.Add($"can_admins_bypass: {exBypass} -> {deBypass}");
                if (!exBypass && deBypass)
                {
                    // Codebelt convention preserves administrator deployment bypass as an explicit, auditable recovery mechanism.
                    // Distinguish this intentional policy deviation from ordinary security weakening while still requiring explicit approval.
                    AddFinding(findings, "admin_bypass_recovery_policy", "warning", scope,
                        $"Environment '{ProtectRules.Text(existing["name"])}' currently sets can_admins_bypass=false, which deviates from the desired policy (can_admins_bypass=true to preserve explicit, auditable administrator recovery bypass). Distinguished from security weakening; requires explicit preview approval before changing.");
                }
            }
        }

        if (desired["prevent_self_review"] is not null)
        {
            var exSelf = ProtectRules.OptionalFlag(existing["prevent_self_review"]) ?? false;
            var deSelf = ProtectRules.Flag(desired["prevent_self_review"]);
            if (exSelf != deSelf)
            {
                changes.Add($"prevent_self_review: {exSelf} -> {deSelf}");
                if (exSelf && !deSelf)
                {
                    if (isSoleReviewer)
                    {
                        AddFinding(findings, "sole_reviewer_deadlock_remediation", "warning", scope,
                            $"Environment '{ProtectRules.Text(existing["name"])}' currently sets prevent_self_review=true on a sole-reviewer environment; relaxing to false resolves an operational self-approval deadlock and requires explicit preview approval.");
                    }
                    else
                    {
                        weakenings.Add("prevent_self_review would relax from true to false");
                    }
                }
            }
        }

        if (desired["wait_timer"] is not null)
        {
            var exWait = ProtectRules.Int(existing["wait_timer"]) ?? 0;
            var deWait = ProtectRules.Int(desired["wait_timer"]) ?? 0;
            if (exWait != deWait)
            {
                changes.Add($"wait_timer: {exWait} -> {deWait}");
                if (deWait < exWait) weakenings.Add($"wait_timer would decrease from {exWait} to {deWait}");
            }
        }

        if (desired["reviewers"] is JsonArray desiredRevArr)
        {
            var exKeys = NormalizeReviewerKeys(existing["reviewers"] as JsonArray);
            var deKeys = NormalizeReviewerKeys(desiredRevArr);
            if (!exKeys.SetEquals(deKeys))
            {
                changes.Add($"reviewers: {exKeys.Count} -> {deKeys.Count}");
                if (exKeys.Except(deKeys).Any())
                {
                    weakenings.Add("existing required reviewers would be removed");
                }
            }
        }

        var exDep = existing["deployment_branch_policy"] as JsonObject;
        var deDep = desired["deployment_branch_policy"] as JsonObject;
        var exRestricted = exDep is not null && (ProtectRules.Flag(exDep["protected_branches"]) || ProtectRules.Flag(exDep["custom_branch_policies"]));
        var deProtected = deDep is not null && ProtectRules.Flag(deDep["protected_branches"]);
        var deCustom = deDep is not null && ProtectRules.Flag(deDep["custom_branch_policies"]);
        var deRestricted = deProtected || deCustom;

        if (exDep is null != deDep is null
            || (exDep is not null && deDep is not null && (ProtectRules.Flag(exDep["protected_branches"]) != deProtected || ProtectRules.Flag(exDep["custom_branch_policies"]) != deCustom)))
        {
            changes.Add($"deployment_branch_policy: {FormatDepPolicy(exDep)} -> {FormatDepPolicy(deDep)}");
            if (exRestricted && !deRestricted)
            {
                weakenings.Add("deployment_branch_policy would relax from restricted to unrestricted");
            }
        }

        if (deCustom)
        {
            var exPolicies = NormalizeCustomPolicyKeys(existing["custom_branch_policies"] as JsonArray);
            var dePolicies = NormalizeCustomPolicyKeys(desired["custom_branch_policies"] as JsonArray);
            foreach (var missing in dePolicies.Except(exPolicies).Order(StringComparer.Ordinal))
            {
                changes.Add($"add deployment ref policy {missing}");
            }

            foreach (var extra in exPolicies.Except(dePolicies).Order(StringComparer.Ordinal))
            {
                changes.Add($"remove deployment ref policy {extra}");
            }

            if (exRestricted)
            {
                // Compare the refs allowed before and after: a desired pattern is only safe when the existing restriction
                // already allowed every ref it matches. protected_branches never allows tags, and only branches known to be
                // protected count as already allowed.
                var exCustom = exDep is not null && ProtectRules.Flag(exDep["custom_branch_policies"]);
                var existingPatterns = exCustom ? ReadRefPolicies(existing["custom_branch_policies"] as JsonArray) : [];
                var widened = ReadRefPolicies(desired["custom_branch_policies"] as JsonArray)
                    .Where(d => !existingPatterns.Any(e => e.Type == d.Type && RefPatternCovers(e.Name, d.Name))
                        && !(!exCustom && d.Type == "branch" && protectedBranches.Any(p => PatternCovers(p, d.Name))))
                    .Select(d => $"{d.Type}:{d.Name}")
                    .ToArray();
                if (widened.Length > 0)
                {
                    weakenings.Add($"deployment ref policy would allow previously blocked refs ({string.Join(", ", widened)})");
                }
            }
        }
    }

    private static (string Type, string Name)[] ReadRefPolicies(JsonArray? policies) =>
        [.. (policies ?? []).OfType<JsonObject>()
            .Select(p => ((ProtectRules.Text(p["type"]) ?? "branch").ToLowerInvariant(), ProtectRules.Text(p["name"]) ?? string.Empty))
            .Where(p => p.Item2.Length > 0)];

    /// <summary>
    /// Branch-name patterns known to be protected: the default branch under legacy protection, plus every ref included by
    /// an active, readable branch ruleset that has rules and no exclusions. A ruleset with exclusions is skipped, because
    /// which refs it leaves unprotected cannot be established here.
    /// </summary>
    private static string[] ProtectedBranchPatterns(JsonObject snapshot, JsonObject[] rulesets, JsonObject[] inheritedRulesets, string defaultBranch)
    {
        var patterns = new List<string>();
        if (snapshot["legacy_branch_protection"] is JsonObject)
        {
            patterns.Add(defaultBranch);
        }

        foreach (var ruleset in rulesets.Concat(inheritedRulesets))
        {
            if (ProtectRules.Text(ruleset["target"]) != "branch"
                || !string.Equals(ProtectRules.Text(ruleset["enforcement"]), "active", StringComparison.OrdinalIgnoreCase)
                || ProtectRules.OptionalFlag(ruleset["details_accessible"]) == false
                || (ruleset["rules"] as JsonArray ?? []).Count == 0
                || ReadStringArray(ruleset["conditions"]?["ref_name"]?["exclude"]).Length > 0)
            {
                continue;
            }

            foreach (var include in ReadStringArray(ruleset["conditions"]?["ref_name"]?["include"]))
            {
                if (include == "~ALL") patterns.Add("**");
                else if (include == "~DEFAULT_BRANCH") patterns.Add(defaultBranch);
                else if (include.StartsWith("refs/heads/", StringComparison.Ordinal)) patterns.Add(include["refs/heads/".Length..]);
            }
        }

        return [.. patterns.Distinct(StringComparer.Ordinal)];
    }

    private static JsonObject BuildInheritedSummary(JsonObject[] inheritedRulesets, JsonObject[] effectiveBranchRules, JsonArray findings)
    {
        var items = new JsonArray();
        foreach (var ruleset in inheritedRulesets)
        {
            var accessible = ProtectRules.Flag(ruleset["details_accessible"]);
            if (!accessible)
            {
                AddFinding(findings, "inherited_policy_partial_visibility", "warning",
                    $"inherited_ruleset:{ProtectRules.Text(ruleset["name"])}",
                    $"Inherited {ProtectRules.Text(ruleset["source_type"])} ruleset '{ProtectRules.Text(ruleset["name"])}' from '{ProtectRules.Text(ruleset["source"])}' could not be hydrated in full; inspect organization rulesets before making overlapping changes.");
            }

            items.Add(new JsonObject
            {
                ["id"] = ProtectRules.Long(ruleset["id"]),
                ["name"] = ProtectRules.Text(ruleset["name"]),
                ["target"] = ProtectRules.Text(ruleset["target"]),
                ["source_type"] = ProtectRules.Text(ruleset["source_type"]),
                ["source"] = ProtectRules.Text(ruleset["source"]),
                ["enforcement"] = ProtectRules.Text(ruleset["enforcement"]),
                ["details_accessible"] = accessible,
                ["rule_types"] = ProtectRules.StringArray(GetRuleTypes(ruleset["rules"] as JsonArray).Order(StringComparer.Ordinal)),
            });
        }

        var inheritedBranchRules = ProtectRules.Array(effectiveBranchRules
            .Where(r => !string.Equals(ProtectRules.Text(r["ruleset_source_type"]), "Repository", StringComparison.OrdinalIgnoreCase))
            .Select(r => (JsonNode)new JsonObject
            {
                ["type"] = ProtectRules.Text(r["type"]),
                ["ruleset_source_type"] = ProtectRules.Text(r["ruleset_source_type"]),
                ["ruleset_source"] = ProtectRules.Text(r["ruleset_source"]),
                ["ruleset_id"] = ProtectRules.Long(r["ruleset_id"]),
            }));

        return new JsonObject
        {
            ["count"] = items.Count,
            ["rulesets"] = items,
            ["effective_default_branch_rules"] = inheritedBranchRules,
        };
    }

    private static JsonObject BuildPreservedInventory(
        JsonObject snapshot,
        JsonObject[] existingRulesets,
        JsonObject[] inheritedRulesets,
        JsonObject[] existingEnvironments,
        HashSet<long> matchedRulesetIds,
        HashSet<string> matchedEnvironmentNames)
    {
        var unrelatedRulesets = ProtectRules.Array(existingRulesets
            .Where(r => ProtectRules.Long(r["id"]) is not { } id || !matchedRulesetIds.Contains(id))
            .Select(r => (JsonNode)new JsonObject
            {
                ["id"] = ProtectRules.Long(r["id"]),
                ["name"] = ProtectRules.Text(r["name"]),
                ["target"] = ProtectRules.Text(r["target"]),
            }));

        var unrelatedEnvironments = ProtectRules.StringArray(existingEnvironments
            .Where(e => !matchedEnvironmentNames.Contains(ProtectRules.Text(e["name"]) ?? string.Empty))
            .Select(e => ProtectRules.Text(e["name"]) ?? string.Empty));

        var preservedInherited = ProtectRules.Array(inheritedRulesets
            .Select(r => (JsonNode)new JsonObject
            {
                ["id"] = ProtectRules.Long(r["id"]),
                ["name"] = ProtectRules.Text(r["name"]),
                ["source_type"] = ProtectRules.Text(r["source_type"]),
                ["source"] = ProtectRules.Text(r["source"]),
            }));

        return new JsonObject
        {
            ["rulesets"] = unrelatedRulesets,
            ["inherited_rulesets"] = preservedInherited,
            ["environments"] = unrelatedEnvironments,
            ["legacy_branch_protection_present"] = snapshot["legacy_branch_protection"] is JsonObject,
        };
    }

    private static JsonObject BuildDerivedMainBranchRuleset(JsonObject? existing, JsonObject repo, string defaultBranch)
    {
        var existingPr = (existing?["rules"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(r => ProtectRules.Text(r["type"]) == "pull_request")?["parameters"] as JsonObject;

        var existingMethods = ReadStringArray(existingPr?["allowed_merge_methods"]);
        string[] desiredMethods;
        if (existingMethods.Length > 0 && !existingMethods.Contains("merge", StringComparer.Ordinal))
        {
            desiredMethods = existingMethods;
        }
        else
        {
            var methods = new List<string>();
            if (ProtectRules.OptionalFlag(repo["allow_squash_merge"]) != false) methods.Add("squash");
            if (ProtectRules.OptionalFlag(repo["allow_rebase_merge"]) != false) methods.Add("rebase");
            if (methods.Count == 0 && ProtectRules.OptionalFlag(repo["allow_merge_commit"]) != false) methods.Add("merge");
            desiredMethods = methods.Count > 0 ? [.. methods] : ["squash", "rebase"];
        }

        var prParams = new JsonObject
        {
            ["required_approving_review_count"] = ProtectRules.Int(existingPr?["required_approving_review_count"]) ?? 0,
            ["dismiss_stale_reviews_on_push"] = true,
            ["require_code_owner_review"] = ProtectRules.Flag(existingPr?["require_code_owner_review"]),
            ["require_last_push_approval"] = ProtectRules.Flag(existingPr?["require_last_push_approval"]),
            ["required_review_thread_resolution"] = ProtectRules.Flag(existingPr?["required_review_thread_resolution"]),
            ["allowed_merge_methods"] = ProtectRules.StringArray(desiredMethods),
        };

        var rules = new JsonArray(
            new JsonObject { ["type"] = "deletion" },
            new JsonObject { ["type"] = "non_fast_forward" },
            new JsonObject { ["type"] = "required_linear_history" },
            new JsonObject { ["type"] = "pull_request", ["parameters"] = prParams });

        return new JsonObject
        {
            ["name"] = ProtectRules.Text(existing?["name"]) ?? defaultBranch,
            ["enforcement"] = "active",
            ["include_refs"] = ProtectRules.StringArray(ExtractIncludeRefs(existing, ["~DEFAULT_BRANCH"])),
            ["exclude_refs"] = ProtectRules.StringArray(ReadStringArray(existing?["conditions"]?["ref_name"]?["exclude"])),
            ["bypass_actors"] = existing?["bypass_actors"]?.DeepClone() ?? new JsonArray(),
            ["rules"] = rules,
        };
    }

    private static JsonObject BuildDerivedStatusChecksRuleset(JsonObject existing, JsonObject? aggregateGate)
    {
        var existingRule = (existing["rules"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(r => ProtectRules.Text(r["type"]) == "required_status_checks");
        var existingParams = existingRule?["parameters"] as JsonObject;
        var checks = new JsonArray();
        foreach (var check in (existingParams?["required_status_checks"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var context = ProtectRules.Text(check["context"]);
            if (string.IsNullOrWhiteSpace(context)) continue;
            var integrationId = ProtectRules.Long(check["integration_id"]) ?? ProtectRules.GitHubActionsIntegrationId;
            checks.Add(new JsonObject
            {
                ["context"] = context,
                ["integration_id"] = integrationId,
            });
        }

        if (checks.Count == 0 && aggregateGate is not null)
        {
            checks.Add(new JsonObject
            {
                ["context"] = ProtectRules.Text(aggregateGate["context"])!,
                ["integration_id"] = ProtectRules.GitHubActionsIntegrationId,
            });
        }

        return new JsonObject
        {
            ["name"] = ProtectRules.Text(existing["name"]) ?? "PR quality gate",
            ["enforcement"] = "active",
            ["include_refs"] = ProtectRules.StringArray(ExtractIncludeRefs(existing, ["~DEFAULT_BRANCH"])),
            ["exclude_refs"] = ProtectRules.StringArray(ReadStringArray(existing["conditions"]?["ref_name"]?["exclude"])),
            ["bypass_actors"] = existing["bypass_actors"]?.DeepClone() ?? new JsonArray(),
            ["rules"] = new JsonArray(new JsonObject
            {
                ["type"] = "required_status_checks",
                ["parameters"] = new JsonObject
                {
                    ["strict_required_status_checks_policy"] = ProtectRules.Flag(existingParams?["strict_required_status_checks_policy"]),
                    ["do_not_enforce_on_create"] = ProtectRules.Flag(existingParams?["do_not_enforce_on_create"]),
                    ["required_status_checks"] = checks,
                },
            }),
        };
    }

    private static JsonObject BuildDerivedEnvironment(
        string name,
        JsonObject? existing,
        JsonObject? wfEnv,
        string defaultBranch,
        JsonObject? viewer,
        JsonObject[] collaborators)
    {
        var reviewers = new JsonArray();
        if (existing?["reviewers"] is JsonArray existingReviewers && existingReviewers.Count > 0)
        {
            foreach (var r in existingReviewers.OfType<JsonObject>())
            {
                reviewers.Add(new JsonObject
                {
                    ["type"] = ProtectRules.Text(r["type"]),
                    ["id"] = ProtectRules.Long(r["id"]),
                    ["login"] = ProtectRules.Text(r["login"]),
                });
            }
        }
        else if (viewer is not null && ProtectRules.Long(viewer["id"]) is { } viewerId)
        {
            reviewers.Add(new JsonObject
            {
                ["type"] = "User",
                ["id"] = viewerId,
                ["login"] = ProtectRules.Text(viewer["login"]),
            });
        }

        var refs = new Dictionary<string, (string Type, string Name)>(StringComparer.Ordinal);
        if (existing?["custom_branch_policies"] is JsonArray existingPolicies)
        {
            foreach (var p in existingPolicies.OfType<JsonObject>())
            {
                var pType = ProtectRules.Text(p["type"]) ?? "branch";
                var pName = ProtectRules.Text(p["name"]);
                if (!string.IsNullOrWhiteSpace(pName))
                {
                    refs[$"{pType}:{pName}"] = (pType, pName);
                }
            }
        }

        if (wfEnv?["required_refs"] is JsonArray reqRefs)
        {
            foreach (var r in reqRefs.OfType<JsonObject>())
            {
                var rType = ProtectRules.Text(r["type"]) ?? "branch";
                var rName = ProtectRules.Text(r["name"]);
                if (!string.IsNullOrWhiteSpace(rName))
                {
                    refs[$"{rType}:{rName}"] = (rType, rName);
                }
            }
        }

        if (refs.Count == 0)
        {
            if (name.Equals("NuGet.org", StringComparison.OrdinalIgnoreCase))
            {
                refs["tag:v*"] = ("tag", "v*");
            }
            else
            {
                refs[$"branch:{defaultBranch}"] = ("branch", defaultBranch);
                refs["tag:v*"] = ("tag", "v*");
            }
        }

        var existingSelfReview = ProtectRules.OptionalFlag(existing?["prevent_self_review"]);
        var soleReviewer = reviewers.Count <= 1 || collaborators.Count(c => ProtectRules.Flag(c["push"]) || ProtectRules.Flag(c["admin"])) <= 1;

        JsonNode? deploymentPolicy = new JsonObject
        {
            ["protected_branches"] = false,
            ["custom_branch_policies"] = true,
        };
        var customPolicies = ProtectRules.Array(refs.Values
            .OrderBy(r => r.Type, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => (JsonNode)new JsonObject { ["name"] = r.Name, ["type"] = r.Type }));
        if (ProtectRules.Flag(wfEnv?["dynamic_ref_warning"]))
        {
            // Workflows deploy from refs no finite pattern list represents: never derive a new ref restriction for them.
            deploymentPolicy = existing?["deployment_branch_policy"]?.DeepClone();
            customPolicies = ProtectRules.Array((existing?["custom_branch_policies"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(p => (JsonNode)new JsonObject { ["name"] = ProtectRules.Text(p["name"]), ["type"] = ProtectRules.Text(p["type"]) ?? "branch" }));
        }

        return new JsonObject
        {
            ["name"] = name,
            ["wait_timer"] = ProtectRules.Int(existing?["wait_timer"]) ?? 0,
            // Preserve sole-reviewer self-approval so preventing it cannot cause operational deadlocks.
            ["prevent_self_review"] = soleReviewer ? false : (existingSelfReview ?? false),
            // Codebelt convention preserves explicit, auditable administrator deployment bypass as a recovery mechanism.
            ["can_admins_bypass"] = true,
            ["reviewers"] = reviewers,
            ["deployment_branch_policy"] = deploymentPolicy,
            ["custom_branch_policies"] = customPolicies,
        };
    }

    private static JsonObject? MatchExistingRuleset(
        JsonObject[] existingRulesets,
        string target,
        string desiredName,
        HashSet<string> desiredRuleTypes,
        HashSet<long> alreadyMatched)
    {
        var candidates = existingRulesets
            .Where(r => string.Equals(ProtectRules.Text(r["target"]), target, StringComparison.OrdinalIgnoreCase)
                && (ProtectRules.Long(r["id"]) is not { } id || !alreadyMatched.Contains(id)))
            .ToArray();

        var exact = candidates.FirstOrDefault(r => desiredName.Equals(ProtectRules.Text(r["name"]), StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        if (target == "tag")
        {
            var isCreationOnly = desiredRuleTypes.Contains("creation") && !desiredRuleTypes.Contains("update") && !desiredRuleTypes.Contains("deletion");
            var isImmutabilityOnly = !desiredRuleTypes.Contains("creation") && (desiredRuleTypes.Contains("update") || desiredRuleTypes.Contains("deletion"));
            if (isCreationOnly) return FindTagRulesetByRole(candidates, isCreation: true);
            if (isImmutabilityOnly) return FindTagRulesetByRole(candidates, isCreation: false);
        }

        return null;
    }

    private static JsonObject? FindMainBranchRuleset(JsonObject[] rulesets, string defaultBranch) =>
        rulesets.FirstOrDefault(r =>
            ProtectRules.Text(r["target"]) == "branch"
            && TargetsDefaultBranch(r, defaultBranch)
            && (GetRuleTypes(r["rules"] as JsonArray).Contains("pull_request")
                || GetRuleTypes(r["rules"] as JsonArray).Contains("deletion")
                || defaultBranch.Equals(ProtectRules.Text(r["name"]), StringComparison.OrdinalIgnoreCase)));

    private static JsonObject? FindStatusChecksRuleset(JsonObject[] rulesets, string defaultBranch) =>
        rulesets.FirstOrDefault(r =>
            ProtectRules.Text(r["target"]) == "branch"
            && TargetsDefaultBranch(r, defaultBranch)
            && GetRuleTypes(r["rules"] as JsonArray).Contains("required_status_checks"));

    private static JsonObject? FindTagRulesetByRole(JsonObject[] tagRulesets, bool isCreation) =>
        tagRulesets.FirstOrDefault(r =>
        {
            var types = GetRuleTypes(r["rules"] as JsonArray);
            return isCreation
                ? types.Contains("creation") && !types.Contains("update") && !types.Contains("deletion")
                : !types.Contains("creation") && (types.Contains("update") || types.Contains("deletion"));
        });

    /// <summary>
    /// Returns an inherited ruleset only when its effective protection is at least the desired one: it is active and
    /// readable, covers every desired ref, excludes nothing the desired ruleset protects, grants no bypass actor the
    /// desired ruleset withholds, and carries every desired rule with the same desired parameter values.
    /// </summary>
    private static JsonObject? FindInheritedCoverage(JsonObject[] inheritedRulesets, string target, JsonObject desired)
    {
        var desiredInclude = ReadStringArray(desired["include_refs"]);
        var desiredExclude = ReadStringArray(desired["exclude_refs"]);
        var desiredBypass = NormalizeBypassKeys(desired["bypass_actors"] as JsonArray);
        var desiredRules = (desired["rules"] as JsonArray ?? []).OfType<JsonObject>().Select(ProtectRules.NormalizeRule).ToArray();

        return inheritedRulesets.FirstOrDefault(r =>
        {
            if (!string.Equals(ProtectRules.Text(r["target"]), target, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(ProtectRules.Text(r["enforcement"]), "active", StringComparison.OrdinalIgnoreCase)) return false;
            if (ProtectRules.OptionalFlag(r["details_accessible"]) == false) return false;

            var include = ReadStringArray(r["conditions"]?["ref_name"]?["include"]);
            if (!desiredInclude.All(d => RefCovered(d, include))) return false;

            var exclude = ReadStringArray(r["conditions"]?["ref_name"]?["exclude"]);
            if (!exclude.All(e => desiredExclude.Contains(e, StringComparer.Ordinal))) return false;

            if (!NormalizeBypassKeys(r["bypass_actors"] as JsonArray).IsSubsetOf(desiredBypass)) return false;

            var inheritedRules = (r["rules"] as JsonArray ?? []).OfType<JsonObject>().Select(ProtectRules.NormalizeRule).ToArray();
            return desiredRules.All(d => inheritedRules.Any(i => RuleSatisfies(i, d)));
        });
    }

    private static bool RuleSatisfies(JsonObject inherited, JsonObject desired)
    {
        if (ProtectRules.Text(inherited["type"]) != ProtectRules.Text(desired["type"])) return false;
        if (desired["parameters"] is not JsonObject desiredParams) return true;
        var inheritedParams = inherited["parameters"] as JsonObject;
        return desiredParams.All(pair => ProtectRules.SameJson(inheritedParams?[pair.Key], pair.Value));
    }

    /// <summary>Whether <paramref name="refs"/> already protects every ref matched by <paramref name="candidate"/>.</summary>
    private static bool RefCovered(string candidate, string[] refs) =>
        refs.Contains("~ALL", StringComparer.Ordinal)
        || refs.Contains(candidate, StringComparer.Ordinal)
        || (!candidate.StartsWith('~') && refs.Any(r => !r.StartsWith('~') && PatternCovers(r, candidate)));

    /// <summary>
    /// Whether every ref that <paramref name="candidate"/> matches is also matched by <paramref name="pattern"/>, under the
    /// fnmatch model used for refs: <c>*</c> never crosses <c>/</c>, <c>**</c> does. When containment cannot be
    /// established the answer is <see langword="false"/>, so uncertain coverage is never assumed.
    /// </summary>
    private static bool PatternCovers(string pattern, string candidate)
    {
        if (string.Equals(pattern, candidate, StringComparison.Ordinal)) return true;

        // `?` and character classes in the candidate are not modeled: only an exact match is known to cover them.
        if (candidate.IndexOfAny(['?', '[']) >= 0) return false;

        if (candidate.Contains("**", StringComparison.Ordinal))
        {
            // A deep candidate is covered only by a literal prefix followed by `**` that the candidate starts with.
            if (!pattern.EndsWith("**", StringComparison.Ordinal)) return false;
            var prefix = pattern[..^2];
            return prefix.IndexOfAny(['*', '?', '[']) < 0 && candidate.StartsWith(prefix, StringComparison.Ordinal);
        }

        // The candidate's single `*` wildcards stand for text without `/`. Matching them as literal characters is sound:
        // the pattern's literals never match `*`, so each one is consumed by a pattern wildcard that can consume any such
        // text instead. `?` and `[` in the pattern stay literal, which can only under-report coverage.
        var regex = "^" + Regex.Escape(pattern)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(candidate, regex, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static string[] MergeRefs(string[] existing, string[] additions) =>
        [.. existing, .. additions.Where(a => !RefCovered(a, existing)).Distinct(StringComparer.Ordinal)];

    private static bool TargetsDefaultBranch(JsonObject ruleset, string defaultBranch)
    {
        var include = ReadStringArray(ruleset["conditions"]?["ref_name"]?["include"]);
        return include.Contains("~DEFAULT_BRANCH", StringComparer.Ordinal)
            || include.Contains("~ALL", StringComparer.Ordinal)
            || include.Contains($"refs/heads/{defaultBranch}", StringComparer.Ordinal);
    }

    private static string[] ExtractIncludeRefs(JsonObject? ruleset, string[] fallback)
    {
        var include = ReadStringArray(ruleset?["conditions"]?["ref_name"]?["include"]);
        return include.Length > 0 ? include : fallback;
    }

    private static string NormalizeTagRef(string pattern) =>
        pattern.StartsWith("refs/tags/", StringComparison.Ordinal) ? pattern : "refs/tags/" + pattern;

    private static HashSet<string> GetRuleTypes(JsonArray? rules) =>
        (rules ?? []).OfType<JsonObject>()
            .Select(r => ProtectRules.Text(r["type"]))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToHashSet(StringComparer.Ordinal)!;

    private static string[] ReadStringArray(JsonNode? node) =>
        (node as JsonArray ?? []).Select(ProtectRules.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray();

    private static bool IsRepositoryAdminBypassOnly(JsonArray? actors)
    {
        var items = (actors ?? []).OfType<JsonObject>().ToArray();
        return items.Length > 0 && items.All(a =>
            string.Equals(ProtectRules.Text(a["actor_type"]), "RepositoryRole", StringComparison.Ordinal)
            && ProtectRules.Long(a["actor_id"]) == ProtectRules.RepositoryAdminRoleId
            && string.Equals(ProtectRules.Text(a["bypass_mode"]), "always", StringComparison.Ordinal));
    }

    private static HashSet<string> NormalizeBypassKeys(JsonArray? actors) =>
        (actors ?? []).OfType<JsonObject>()
            .Select(a => $"{ProtectRules.Text(a["actor_type"])}:{ProtectRules.Long(a["actor_id"])}:{ProtectRules.Text(a["bypass_mode"])}")
            .ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> NormalizeReviewerKeys(JsonArray? reviewers) =>
        (reviewers ?? []).OfType<JsonObject>()
            .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Long(r["id"])}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> NormalizeCustomPolicyKeys(JsonArray? policies) =>
        (policies ?? []).OfType<JsonObject>()
            .Select(p => $"{(ProtectRules.Text(p["type"]) ?? "branch").ToLowerInvariant()}:{ProtectRules.Text(p["name"])}")
            .ToHashSet(StringComparer.Ordinal);

    private static bool RefPatternCovers(string policyPattern, string requiredRef) => PatternCovers(policyPattern, requiredRef);

    private static int EnforcementRank(string enforcement) => enforcement.ToLowerInvariant() switch
    {
        "active" => 2,
        "evaluate" => 1,
        _ => 0,
    };

    private static string FormatDepPolicy(JsonObject? policy)
    {
        if (policy is null) return "unrestricted";
        if (ProtectRules.Flag(policy["protected_branches"])) return "protected_branches";
        if (ProtectRules.Flag(policy["custom_branch_policies"])) return "custom_branch_policies";
        return "unrestricted";
    }

    private static void AddFinding(JsonArray findings, string code, string severity, string scope, string message) =>
        findings.Add(new JsonObject
        {
            ["code"] = code,
            ["severity"] = severity,
            ["scope"] = scope,
            ["message"] = message,
        });
}
