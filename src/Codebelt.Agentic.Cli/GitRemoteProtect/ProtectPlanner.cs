using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// Distinct Planning responsibility: turns a verified snapshot, policy, and assessment into an ordered, idempotent
/// set of GitHub REST API mutations that preserve unrelated settings, renders the human review preview with
/// approval-ID slots, and produces concrete recovery guidance.
/// </summary>
internal static class ProtectPlanner
{
    public static (JsonObject Plan, string PreviewWithApprovalId, string RecoveryGuide) BuildPlan(
        JsonObject snapshot,
        string snapshotPath,
        string snapshotHash,
        JsonObject policy,
        string policyPath,
        string policyHash,
        JsonObject assessment,
        string assessmentPath,
        string assessmentHash,
        string previewPath,
        string recoveryPath,
        bool allowWeaken)
    {
        var status = ProtectRules.Text(assessment["status"]) ?? "unknown";
        var canApply = ProtectRules.Flag(assessment["can_apply"]);
        var blockers = (assessment["findings"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(f => ProtectRules.Text(f["severity"]) == "blocking")
            .ToArray();

        if (!canApply || blockers.Length > 0)
        {
            var reasons = string.Join('\n', blockers.Select(b => $"- [{ProtectRules.Text(b["code"])}] ({ProtectRules.Text(b["scope"])}): {ProtectRules.Text(b["message"])}"));
            throw new InvalidOperationException($"Cannot build an executable protection plan while blocking safety checks remain (status={status}):\n{reasons}");
        }

        var repo = snapshot["repository"] as JsonObject ?? new JsonObject();
        var fullName = ProtectRules.Text(repo["full_name"]) ?? throw new InvalidOperationException("Snapshot is missing repository.full_name.");
        var existingRulesets = (snapshot["rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var existingEnvironments = (snapshot["environments"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var driftItems = (assessment["drift_items"] as JsonArray ?? []).OfType<JsonObject>().ToArray();

        var operations = new JsonArray();
        var stepNumber = 1;

        if (driftItems.FirstOrDefault(d => ProtectRules.Text(d["domain"]) == "immutable_releases"
            && ProtectRules.Text(d["status"]) == "drifted") is { } releaseDrift)
        {
            var enable = ProtectRules.Flag(policy["immutable_releases"]);
            operations.Add(new JsonObject
            {
                ["step"] = stepNumber++,
                ["kind"] = "update_immutable_releases",
                ["resource"] = "Immutable releases",
                ["method"] = enable ? "PUT" : "DELETE",
                ["endpoint"] = $"repos/{fullName}/immutable-releases",
                ["summary"] = enable ? "Enable immutable releases for future publications" : "Security weakening: disable immutable releases for future publications",
                ["changes"] = releaseDrift["changes"]?.DeepClone(),
            });
        }

        // 1. Branch rulesets.
        foreach (var desired in (policy["branch_rulesets"] as JsonArray ?? []).OfType<JsonObject>())
        {
            AddRulesetOperationIfNeeded(fullName, "branch", desired, existingRulesets, driftItems, operations, ref stepNumber);
        }

        // 2. Tag rulesets:
        //    - When newly exempting aliases from immutability, install/update AliasGuard BEFORE adding exclusions.
        //    - When removing existing exclusions (aliases shrank), restore immutable coverage BEFORE narrowing AliasGuard.
        //    - When both adding and removing exclusions on an existing guard, widen AliasGuard first, update immutability, then narrow AliasGuard.
        var tagRulesets = (policy["tag_rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var guardDesired = tagRulesets.FirstOrDefault(r => ProtectRules.Text(r["name"]) == ProtectAssessment.AliasGuard);
        var guardExisting = FindExistingTagRuleset(guardDesired, existingRulesets, driftItems);

        var hasNewlyExempted = false;
        var hasRemovedExclusions = false;
        foreach (var desired in tagRulesets.Where(r => ProtectRules.Text(r["name"]) != ProtectAssessment.AliasGuard
            && (r["rules"] as JsonArray ?? []).OfType<JsonObject>().Any(x => ProtectRules.Text(x["type"]) is "update" or "deletion")))
        {
            var existing = FindExistingTagRuleset(desired, existingRulesets, driftItems);
            if (existing is null)
            {
                if ((desired["exclude_refs"] as JsonArray ?? []).Count > 0)
                {
                    hasNewlyExempted = true;
                }
                continue;
            }

            var existingExclude = (existing["conditions"]?["ref_name"]?["exclude"] as JsonArray ?? [])
                .Select(ProtectRules.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToHashSet(StringComparer.Ordinal);
            var desiredExclude = (desired["exclude_refs"] as JsonArray ?? [])
                .Select(ProtectRules.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToHashSet(StringComparer.Ordinal);
            if (desiredExclude.Except(existingExclude, StringComparer.Ordinal).Any()) hasNewlyExempted = true;
            if (existingExclude.Except(desiredExclude, StringComparer.Ordinal).Any()) hasRemovedExclusions = true;
        }

        var didWidenGuard = false;
        if (hasRemovedExclusions && hasNewlyExempted && guardExisting is not null && guardDesired is not null)
        {
            var existingGuardInclude = (guardExisting["conditions"]?["ref_name"]?["include"] as JsonArray ?? [])
                .Select(ProtectRules.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray();
            var desiredGuardInclude = (guardDesired["include_refs"] as JsonArray ?? [])
                .Select(ProtectRules.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToArray();
            var widenedInclude = existingGuardInclude.Concat(desiredGuardInclude).Distinct(StringComparer.Ordinal).ToArray();
            if (widenedInclude.Length > desiredGuardInclude.Length)
            {
                var widenedGuard = (JsonObject)guardDesired.DeepClone();
                widenedGuard["include_refs"] = ProtectRules.StringArray(widenedInclude);
                AddRulesetOperationIfNeeded(fullName, "tag", widenedGuard, existingRulesets, driftItems, operations, ref stepNumber);
                didWidenGuard = true;
            }
        }

        var immutableBeforeGuard = hasRemovedExclusions && (!hasNewlyExempted || didWidenGuard);
        var orderedTagRulesets = tagRulesets
            .OrderByDescending(r =>
            {
                var isGuard = ProtectRules.Text(r["name"]) == ProtectAssessment.AliasGuard;
                var isImmutable = !isGuard && (r["rules"] as JsonArray ?? []).OfType<JsonObject>().Any(x => ProtectRules.Text(x["type"]) is "update" or "deletion");
                if (immutableBeforeGuard)
                {
                    if (isImmutable) return 2;
                    return isGuard ? 1 : 0;
                }
                if (isGuard) return 2;
                return isImmutable ? 1 : 0;
            })
            .ToArray();
        foreach (var desired in orderedTagRulesets)
        {
            AddRulesetOperationIfNeeded(fullName, "tag", desired, existingRulesets, driftItems, operations, ref stepNumber);
        }

        // 3. Deployment environments + custom deployment branch/tag policies.
        foreach (var desiredEnv in (policy["environments"] as JsonArray ?? []).OfType<JsonObject>())
        {
            AddEnvironmentOperationsIfNeeded(fullName, desiredEnv, existingEnvironments, driftItems, operations, ref stepNumber);
        }

        // 4. GitHub Actions workflow permissions.
        if (policy["actions_workflow_permissions"] is JsonObject desiredWorkflowPerms)
        {
            var wfDrift = driftItems.FirstOrDefault(d => ProtectRules.Text(d["domain"]) == "actions_workflow_permissions");
            if (ProtectRules.Text(wfDrift?["status"]) is "drifted" or "missing")
            {
                operations.Add(new JsonObject
                {
                    ["step"] = stepNumber,
                    ["kind"] = "update_actions_workflow_permissions",
                    ["resource"] = "GitHub Actions workflow permissions",
                    ["method"] = "PUT",
                    ["endpoint"] = $"repos/{fullName}/actions/permissions/workflow",
                    ["summary"] = $"Set default_workflow_permissions={ProtectRules.Text(desiredWorkflowPerms["default_workflow_permissions"])}, can_approve_pull_request_reviews={ProtectRules.Flag(desiredWorkflowPerms["can_approve_pull_request_reviews"]).ToString().ToLowerInvariant()}",
                    ["changes"] = wfDrift?["changes"]?.DeepClone() ?? new JsonArray(),
                    ["payload"] = new JsonObject
                    {
                        ["default_workflow_permissions"] = ProtectRules.Text(desiredWorkflowPerms["default_workflow_permissions"]),
                        ["can_approve_pull_request_reviews"] = ProtectRules.Flag(desiredWorkflowPerms["can_approve_pull_request_reviews"]),
                    },
                });
            }
        }

        var plan = new JsonObject
        {
            ["schema"] = ProtectRules.PlanSchema,
            ["repository"] = fullName,
            ["snapshot_key"] = ProtectRules.Text(snapshot["snapshot_key"]) ?? ProtectRules.GetSnapshotKey(snapshot),
            ["snapshot_file"] = snapshotPath,
            ["snapshot_hash"] = snapshotHash,
            ["assessment_file"] = assessmentPath,
            ["assessment_hash"] = assessmentHash,
            ["policy_file"] = policyPath,
            ["policy_hash"] = policyHash,
            ["preview_file"] = previewPath,
            ["recovery_file"] = recoveryPath,
            ["allow_weaken"] = allowWeaken,
            ["mutation_count"] = operations.Count,
            ["operations"] = operations,
        };

        var previewTemplate = RenderPreview(assessment, plan);
        plan["review_hash"] = ProtectRules.Hash(ProtectRules.Utf8.GetBytes(previewTemplate));
        var approvalId = ProtectRules.GetApprovalId(plan);
        plan["approval_id"] = approvalId;

        var finalPreview = ProtectRules.SetApprovalSlots(previewTemplate, ProtectRules.ApprovalPlaceholder, approvalId);
        plan["preview_hash"] = ProtectRules.Hash(ProtectRules.Utf8.GetBytes(finalPreview));

        var recoveryGuide = RenderRecoveryGuide(snapshot, plan);
        return (plan, finalPreview, recoveryGuide);
    }

    public static string RenderRecoveryGuide(JsonObject snapshot, JsonObject? plan = null, string? exportFile = null)
    {
        var repo = snapshot["repository"] as JsonObject ?? new JsonObject();
        var fullName = ProtectRules.Text(repo["full_name"]) ?? "<owner/repo>";
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Protection recovery guidance for {fullName}");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Snapshot key: `{ProtectRules.Text(snapshot["snapshot_key"]) ?? ProtectRules.GetSnapshotKey(snapshot)}`");
        if (!string.IsNullOrWhiteSpace(exportFile))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Exported backup: `{exportFile}`");
        }

        sb.AppendLine();
        sb.AppendLine("## Safe rollback principles");
        sb.AppendLine();
        sb.AppendLine("- Re-run `git-remote-protect discover` and `assess` first so you inspect actual remote state before reverting anything.");
        sb.AppendLine("- Inherited Organization and Enterprise rulesets cannot be modified through repository APIs; escalate to an organization administrator for inherited changes.");
        sb.AppendLine("- Updating a GitHub environment via `PUT` never deletes existing environment secrets or variables, but it replaces protection rules and reviewer lists with the submitted payload—always supply the full backed-up payload.");
        sb.AppendLine("- Recreating a deleted repository ruleset allocates a new numeric ruleset ID; update references by name rather than old ID.");
        sb.AppendLine("- On partial failure during `apply`, check `apply-result.json` to see completed vs remaining steps. Start a fresh `discover -> assess -> plan -> apply` cycle to finish remaining steps idempotently without repeating completed ones.");
        sb.AppendLine();
        sb.AppendLine("## Captured baseline restore commands");
        sb.AppendLine();

        sb.AppendLine(CultureInfo.InvariantCulture, $"Immutable releases before apply: `{snapshot["immutable_releases"]?.ToJsonString() ?? "unknown"}`.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Alias evidence: `{snapshot["release_tags"]?.ToJsonString() ?? "unknown"}`.");
        sb.AppendLine("Rediscover and approve any reversal separately. Preserve owner enforcement and published releases. Restore broad protection before removing alias restrictions.");
        var wfPerms = snapshot["actions_workflow_permissions"] as JsonObject;
        if (wfPerms is not null)
        {
            var defaultPerm = ProtectRules.Text(wfPerms["default_workflow_permissions"]) ?? "read";
            var canApprove = ProtectRules.Flag(wfPerms["can_approve_pull_request_reviews"]).ToString().ToLowerInvariant();
            sb.AppendLine("### GitHub Actions workflow permissions");
            sb.AppendLine();
            sb.AppendLine("```bash");
            sb.AppendLine(CultureInfo.InvariantCulture, $"gh api --method PUT repos/{fullName}/actions/permissions/workflow -f default_workflow_permissions={defaultPerm} -F can_approve_pull_request_reviews={canApprove}");
            sb.AppendLine("```");
            sb.AppendLine();
        }

        var rulesets = (snapshot["rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        sb.AppendLine("### Repository rulesets");
        sb.AppendLine();
        if (rulesets.Length == 0)
        {
            sb.AppendLine("- No repository-level rulesets existed in the captured baseline. To roll back newly created rulesets, delete them by ID via `gh api --method DELETE repos/" + fullName + "/rulesets/<id>`.");
        }
        else
        {
            foreach (var rs in rulesets)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- Ruleset `{ProtectRules.Text(rs["name"])}` (ID `{ProtectRules.Long(rs["id"])}`, target `{ProtectRules.Text(rs["target"])}`): restore via `PUT repos/{fullName}/rulesets/{ProtectRules.Long(rs["id"])}` using the exported ruleset payload.");
            }
        }

        sb.AppendLine();
        var envs = (snapshot["environments"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        sb.AppendLine("### Deployment environments");
        sb.AppendLine();
        if (envs.Length == 0)
        {
            sb.AppendLine("- No deployment environments existed in the captured baseline.");
        }
        else
        {
            foreach (var env in envs)
            {
                var envName = ProtectRules.Text(env["name"]) ?? string.Empty;
                var encoded = Uri.EscapeDataString(envName);
                sb.AppendLine(CultureInfo.InvariantCulture, $"- Environment `{envName}`: restore full protection payload via `PUT repos/{fullName}/environments/{encoded}` and reconcile custom policies under `repos/{fullName}/environments/{encoded}/deployment-branch-policies`.");
            }
        }

        if (plan is not null)
        {
            var ops = (plan["operations"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"## Planned mutations covered by this transaction ({ops.Length})");
            sb.AppendLine();
            if (ops.Length == 0)
            {
                sb.AppendLine("- None; no remote mutations planned.");
            }
            else
            {
                foreach (var op in ops)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- Step {ProtectRules.Int(op["step"])}: `{ProtectRules.Text(op["method"])} {ProtectRules.Text(op["endpoint"])}` — {ProtectRules.Text(op["summary"])}");
                }
            }
        }

        return sb.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n') + "\n";
    }

    private static JsonObject? FindExistingTagRuleset(JsonObject? desired, JsonObject[] existingRulesets, JsonObject[] driftItems)
    {
        if (desired is null) return null;
        var name = ProtectRules.Text(desired["name"]) ?? string.Empty;
        var drift = driftItems.FirstOrDefault(d => ProtectRules.Text(d["domain"]) == "tag_ruleset"
            && name.Equals(ProtectRules.Text(d["name"]), StringComparison.OrdinalIgnoreCase));
        var existingId = ProtectRules.Long(drift?["existing_id"]);
        return existingId is { } id
            ? existingRulesets.FirstOrDefault(r => ProtectRules.Long(r["id"]) == id)
            : null;
    }

    private static void AddRulesetOperationIfNeeded(
        string fullName,
        string target,
        JsonObject desired,
        JsonObject[] existingRulesets,
        JsonObject[] driftItems,
        JsonArray operations,
        ref int stepNumber)
    {
        var domain = target == "branch" ? "branch_ruleset" : "tag_ruleset";
        var name = ProtectRules.Text(desired["name"]) ?? string.Empty;
        var drift = driftItems.FirstOrDefault(d => ProtectRules.Text(d["domain"]) == domain && name.Equals(ProtectRules.Text(d["name"]), StringComparison.OrdinalIgnoreCase));
        var driftStatus = ProtectRules.Text(drift?["status"]);
        if (driftStatus is not ("missing" or "drifted"))
        {
            return;
        }

        var existingId = ProtectRules.Long(drift?["existing_id"]);
        var existing = existingId is { } id
            ? existingRulesets.FirstOrDefault(r => ProtectRules.Long(r["id"]) == id)
            : null;

        var payload = BuildRulesetPayload(target, desired, existing);
        if (existing is null || existingId is null)
        {
            operations.Add(new JsonObject
            {
                ["step"] = stepNumber++,
                ["kind"] = "create_ruleset",
                ["resource"] = $"{target} ruleset '{name}'",
                ["method"] = "POST",
                ["endpoint"] = $"repos/{fullName}/rulesets",
                ["summary"] = $"Create {target} ruleset '{name}'",
                ["payload"] = payload,
            });
        }
        else
        {
            operations.Add(new JsonObject
            {
                ["step"] = stepNumber++,
                ["kind"] = "update_ruleset",
                ["resource"] = $"{target} ruleset '{ProtectRules.Text(existing["name"])}' (ID {existingId})",
                ["method"] = "PUT",
                ["endpoint"] = $"repos/{fullName}/rulesets/{existingId}",
                ["summary"] = $"Update {target} ruleset '{ProtectRules.Text(existing["name"])}' (preserving unrelated rules)",
                ["changes"] = drift?["changes"]?.DeepClone() ?? new JsonArray(),
                ["payload"] = payload,
            });
        }
    }

    private static JsonObject BuildRulesetPayload(string target, JsonObject desired, JsonObject? existing)
    {
        // Preserve unrelated existing rule types that the policy does not touch.
        var desiredRulesByType = (desired["rules"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(r => ProtectRules.Text(r["type"]) ?? string.Empty, StringComparer.Ordinal);
        var mergedRules = new JsonArray();

        if (existing is not null)
        {
            foreach (var existingRule in (existing["rules"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var ruleType = ProtectRules.Text(existingRule["type"]) ?? string.Empty;
                if (!desiredRulesByType.ContainsKey(ruleType))
                {
                    mergedRules.Add(existingRule.DeepClone());
                }
            }
        }

        foreach (var (ruleType, desiredRule) in desiredRulesByType)
        {
            var existingRule = (existing?["rules"] as JsonArray ?? []).OfType<JsonObject>()
                .FirstOrDefault(r => ProtectRules.Text(r["type"]) == ruleType);
            mergedRules.Add(ProtectRules.MergeRule(ruleType, desiredRule, existingRule));
        }

        return new JsonObject
        {
            ["name"] = ProtectRules.Text(existing?["name"]) ?? ProtectRules.Text(desired["name"]),
            ["target"] = target,
            ["enforcement"] = ProtectRules.Text(desired["enforcement"]) ?? "active",
            ["conditions"] = new JsonObject
            {
                ["ref_name"] = new JsonObject
                {
                    ["include"] = desired["include_refs"]?.DeepClone() ?? new JsonArray(),
                    ["exclude"] = desired["exclude_refs"]?.DeepClone() ?? new JsonArray(),
                },
            },
            ["bypass_actors"] = desired["bypass_actors"]?.DeepClone() ?? new JsonArray(),
            ["rules"] = mergedRules,
        };
    }

    private static void AddEnvironmentOperationsIfNeeded(
        string fullName,
        JsonObject desired,
        JsonObject[] existingEnvironments,
        JsonObject[] driftItems,
        JsonArray operations,
        ref int stepNumber)
    {
        var name = ProtectRules.Text(desired["name"]) ?? string.Empty;
        var drift = driftItems.FirstOrDefault(d => ProtectRules.Text(d["domain"]) == "environment" && name.Equals(ProtectRules.Text(d["name"]), StringComparison.OrdinalIgnoreCase));
        var driftStatus = ProtectRules.Text(drift?["status"]);
        if (driftStatus is not ("missing" or "drifted"))
        {
            return;
        }

        var existing = existingEnvironments.FirstOrDefault(e => name.Equals(ProtectRules.Text(e["name"]), StringComparison.OrdinalIgnoreCase));
        var encodedName = Uri.EscapeDataString(name);

        // Always build a complete non-empty PUT payload preserving reviewers, wait_timer, self-review, and bypass settings.
        var reviewers = new JsonArray();
        var sourceReviewers = (desired["reviewers"] as JsonArray ?? existing?["reviewers"] as JsonArray ?? []).OfType<JsonObject>();
        foreach (var r in sourceReviewers)
        {
            if (ProtectRules.Long(r["id"]) is { } id && ProtectRules.Text(r["type"]) is { } rType)
            {
                reviewers.Add(new JsonObject { ["type"] = rType, ["id"] = id });
            }
        }

        var waitTimer = ProtectRules.Int(desired["wait_timer"]) ?? ProtectRules.Int(existing?["wait_timer"]) ?? 0;
        var preventSelfReview = ProtectRules.OptionalFlag(desired["prevent_self_review"]) ?? ProtectRules.OptionalFlag(existing?["prevent_self_review"]) ?? false;
        var canAdminsBypass = ProtectRules.OptionalFlag(desired["can_admins_bypass"]) ?? ProtectRules.OptionalFlag(existing?["can_admins_bypass"]) ?? true;
        var depPolicy = desired["deployment_branch_policy"]?.DeepClone();

        var envPayload = new JsonObject
        {
            ["wait_timer"] = waitTimer,
            ["prevent_self_review"] = preventSelfReview,
            ["can_admins_bypass"] = canAdminsBypass,
            ["reviewers"] = reviewers,
            ["deployment_branch_policy"] = depPolicy,
        };

        var needsEnvPut = existing is null || EnvironmentTopLevelChanged(existing, waitTimer, preventSelfReview, canAdminsBypass, reviewers, depPolicy as JsonObject);
        if (needsEnvPut)
        {
            operations.Add(new JsonObject
            {
                ["step"] = stepNumber++,
                ["kind"] = existing is null ? "create_environment" : "update_environment",
                ["resource"] = $"environment '{name}'",
                ["method"] = "PUT",
                ["endpoint"] = $"repos/{fullName}/environments/{encodedName}",
                ["summary"] = existing is null
                    ? $"Create protected environment '{name}' with full reviewer and deployment policy settings"
                    : $"Update environment '{name}' protection settings (preserving configured reviewers and secrets)",
                ["changes"] = drift?["changes"]?.DeepClone() ?? new JsonArray(),
                ["payload"] = envPayload,
            });
        }

        // Reconcile custom deployment branch/tag policies.
        if (depPolicy is JsonObject dp && ProtectRules.Flag(dp["custom_branch_policies"]))
        {
            var existingPolicies = (existing?["custom_branch_policies"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
            var desiredPolicies = (desired["custom_branch_policies"] as JsonArray ?? []).OfType<JsonObject>().ToArray();

            foreach (var policyItem in desiredPolicies)
            {
                var pName = ProtectRules.Text(policyItem["name"]) ?? string.Empty;
                var pType = ProtectRules.Text(policyItem["type"]) ?? "branch";
                var exists = existingPolicies.Any(ep =>
                    string.Equals(ProtectRules.Text(ep["name"]), pName, StringComparison.Ordinal)
                    && string.Equals(ProtectRules.Text(ep["type"]) ?? "branch", pType, StringComparison.OrdinalIgnoreCase));
                if (!exists)
                {
                    operations.Add(new JsonObject
                    {
                        ["step"] = stepNumber++,
                        ["kind"] = "add_environment_branch_policy",
                        ["resource"] = $"environment '{name}' {pType} ref '{pName}'",
                        ["method"] = "POST",
                        ["endpoint"] = $"repos/{fullName}/environments/{encodedName}/deployment-branch-policies",
                        ["summary"] = $"Allow {pType} ref '{pName}' in environment '{name}'",
                        ["payload"] = new JsonObject
                        {
                            ["name"] = pName,
                            ["type"] = pType,
                        },
                    });
                }
            }

            foreach (var existingPolicy in existingPolicies)
            {
                var pName = ProtectRules.Text(existingPolicy["name"]) ?? string.Empty;
                var pType = ProtectRules.Text(existingPolicy["type"]) ?? "branch";
                var stillDesired = desiredPolicies.Any(dpItem =>
                    string.Equals(ProtectRules.Text(dpItem["name"]), pName, StringComparison.Ordinal)
                    && string.Equals(ProtectRules.Text(dpItem["type"]) ?? "branch", pType, StringComparison.OrdinalIgnoreCase));
                if (!stillDesired && ProtectRules.Long(existingPolicy["id"]) is { } policyId)
                {
                    operations.Add(new JsonObject
                    {
                        ["step"] = stepNumber++,
                        ["kind"] = "delete_environment_branch_policy",
                        ["resource"] = $"environment '{name}' {pType} ref '{pName}' (ID {policyId})",
                        ["method"] = "DELETE",
                        ["endpoint"] = $"repos/{fullName}/environments/{encodedName}/deployment-branch-policies/{policyId}",
                        ["summary"] = $"Remove deployment {pType} ref '{pName}' from environment '{name}'",
                        ["payload"] = null,
                    });
                }
            }
        }
    }

    private static bool EnvironmentTopLevelChanged(
        JsonObject existing,
        int waitTimer,
        bool preventSelfReview,
        bool canAdminsBypass,
        JsonArray desiredReviewers,
        JsonObject? desiredDepPolicy)
    {
        if ((ProtectRules.Int(existing["wait_timer"]) ?? 0) != waitTimer) return true;
        if ((ProtectRules.OptionalFlag(existing["prevent_self_review"]) ?? false) != preventSelfReview) return true;
        if ((ProtectRules.OptionalFlag(existing["can_admins_bypass"]) ?? true) != canAdminsBypass) return true;

        var existingReviewers = (existing["reviewers"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Long(r["id"])}")
            .Order(StringComparer.OrdinalIgnoreCase);
        var targetReviewers = desiredReviewers.OfType<JsonObject>()
            .Select(r => $"{ProtectRules.Text(r["type"])}:{ProtectRules.Long(r["id"])}")
            .Order(StringComparer.OrdinalIgnoreCase);
        if (!existingReviewers.SequenceEqual(targetReviewers, StringComparer.OrdinalIgnoreCase)) return true;

        var exDep = existing["deployment_branch_policy"] as JsonObject;
        if (exDep is null != desiredDepPolicy is null) return true;
        if (exDep is not null && desiredDepPolicy is not null)
        {
            if (ProtectRules.Flag(exDep["protected_branches"]) != ProtectRules.Flag(desiredDepPolicy["protected_branches"])) return true;
            if (ProtectRules.Flag(exDep["custom_branch_policies"]) != ProtectRules.Flag(desiredDepPolicy["custom_branch_policies"])) return true;
        }

        return false;
    }

    private static string RenderPreview(JsonObject assessment, JsonObject plan)
    {
        var fullName = ProtectRules.Text(plan["repository"]) ?? string.Empty;
        var ops = (plan["operations"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var inherited = (assessment["inherited_policies"]?["rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var preserved = assessment["preserved_unrelated"] as JsonObject;
        var allWarnings = (assessment["findings"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(f => ProtectRules.Text(f["severity"]) == "warning")
            .ToArray();
        var policyDeviations = allWarnings
            .Where(f => ProtectRules.Text(f["code"]) is "admin_bypass_recovery_policy" or "sole_reviewer_deadlock_remediation")
            .ToArray();
        var warnings = allWarnings
            .Where(f => ProtectRules.Text(f["code"]) is not ("admin_bypass_recovery_policy" or "sole_reviewer_deadlock_remediation"))
            .ToArray();

        var lines = new List<string>
        {
            $"# Repository protection mutation preview: {fullName}",
            string.Empty,
            $"Approval ID: {ProtectRules.ApprovalPlaceholder}",
            string.Empty,
            $"- Repository: {fullName} (default branch: {ProtectRules.Text(assessment["default_branch"])})",
            $"- Snapshot key: `{ProtectRules.Text(plan["snapshot_key"])}`",
            $"- Assessment status: {ProtectRules.Text(assessment["status"])}",
            $"- Allow weakening: {ProtectRules.Flag(plan["allow_weaken"])}",
            $"- Planned mutations: {(ops.Length > 0 ? ops.Length.ToString(CultureInfo.InvariantCulture) : "None; repository already complies")}",
            $"- Recovery guide: `{ProtectRules.Text(plan["recovery_file"])}`",
            string.Empty,
            "## Planned remote writes",
            string.Empty,
        };

        if (ops.Length == 0)
        {
            lines.Add("- None; verify compliance without remote writes.");
        }
        else
        {
            foreach (var op in ops)
            {
                lines.Add($"- Step {ProtectRules.Int(op["step"])}: `{ProtectRules.Text(op["method"])} {ProtectRules.Text(op["endpoint"])}` — {ProtectRules.Text(op["summary"])}");

                // Reviewers approve the settings themselves: list every before -> after change, then the exact payload.
                foreach (var change in (op["changes"] as JsonArray ?? []).Select(ProtectRules.Text).Where(c => !string.IsNullOrWhiteSpace(c)))
                {
                    lines.Add($"  - {change}");
                }

                if (op["payload"] is JsonObject payload)
                {
                    lines.Add("  - Proposed payload:");
                    lines.Add(string.Empty);
                    lines.Add("    ```json");
                    lines.AddRange(payload.ToJsonString(ProtectRules.Indented)
                        .Split('\n')
                        .Select(line => "    " + line.TrimEnd('\r')));
                    lines.Add("    ```");
                    lines.Add(string.Empty);
                }
            }
        }

        lines.Add(string.Empty);
        lines.Add("## Preserved unrelated and inherited configuration");
        lines.Add(string.Empty);

        var unrelatedRulesets = (preserved?["rulesets"] as JsonArray ?? []).OfType<JsonObject>().Select(r => ProtectRules.Text(r["name"])).ToArray();
        var unrelatedEnvs = (preserved?["environments"] as JsonArray ?? []).Select(ProtectRules.Text).ToArray();
        lines.Add($"- Unrelated repository rulesets preserved: {(unrelatedRulesets.Length > 0 ? string.Join(", ", unrelatedRulesets) : "None")}");
        lines.Add($"- Unrelated deployment environments preserved: {(unrelatedEnvs.Length > 0 ? string.Join(", ", unrelatedEnvs) : "None")}");
        lines.Add($"- Inherited org/enterprise rulesets respected (never mutated): {(inherited.Length > 0 ? string.Join(", ", inherited.Select(r => $"{ProtectRules.Text(r["name"])} ({ProtectRules.Text(r["source_type"])}:{ProtectRules.Text(r["source"])})")) : "None")}");
        lines.Add($"- Legacy branch protection preserved: {ProtectRules.Flag(preserved?["legacy_branch_protection_present"])}");

        if (policyDeviations.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add("## Policy deviations requiring explicit approval");
            lines.Add(string.Empty);
            foreach (var d in policyDeviations)
            {
                lines.Add($"- [{ProtectRules.Text(d["code"])}] ({ProtectRules.Text(d["scope"])}): {ProtectRules.Text(d["message"])}");
            }
        }

        if (warnings.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add("## Warnings");
            lines.Add(string.Empty);
            foreach (var w in warnings)
            {
                lines.Add($"- [{ProtectRules.Text(w["code"])}] ({ProtectRules.Text(w["scope"])}): {ProtectRules.Text(w["message"])}");
            }
        }

        lines.Add(string.Empty);
        lines.Add($"To approve this exact preview, reply: approve {ProtectRules.ApprovalPlaceholder}");
        return string.Join('\n', lines);
    }
}
