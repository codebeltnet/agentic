using System.Text;
using System.Text.Json.Nodes;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// Orchestrates the CLI commands for <c>git-remote-protect</c>: distinct discovery, assessment, planning,
/// approval-gated application, post-apply and standalone verification, and portable export with recovery guidance.
/// </summary>
internal sealed class ProtectCommands(ProtectGitHubClient client, Action<string> step)
{
    public async Task<string> DiscoverAsync(string? repository, string? outputDirectory)
    {
        var (snapshot, directory) = await new ProtectDiscovery(client, step).DiscoverAsync(repository, outputDirectory, writeArtifacts: true);
        var snapshotPath = Path.Combine(directory!, "snapshot.json");
        var repo = snapshot["repository"] as JsonObject;
        return new JsonObject
        {
            ["snapshot"] = snapshotPath,
            ["output_directory"] = directory,
            ["repository"] = repo?["full_name"]?.DeepClone(),
            ["default_branch"] = repo?["default_branch"]?.DeepClone(),
            ["is_admin"] = ProtectRules.Flag(repo?["permissions"]?["admin"]),
            ["snapshot_key"] = snapshot["snapshot_key"]?.DeepClone(),
            ["ruleset_count"] = (snapshot["rulesets"] as JsonArray)?.Count ?? 0,
            ["inherited_ruleset_count"] = (snapshot["inherited_rulesets"] as JsonArray)?.Count ?? 0,
            ["environment_count"] = (snapshot["environments"] as JsonArray)?.Count ?? 0,
            ["access_issue_count"] = (snapshot["access_issues"] as JsonArray)?.Count ?? 0,
        }.ToJsonString(ProtectRules.Compact);
    }

    public async Task<string> AssessAsync(string? repository, string? snapshotFile, string? policyFile, string? outputDirectory, bool allowWeaken)
    {
        var repoRoot = await client.TryGetRepositoryRootAsync();
        JsonObject snapshot;
        string snapshotPath;
        string workspaceDir;

        if (!string.IsNullOrWhiteSpace(snapshotFile))
        {
            snapshotPath = await client.EnsureScratchPathAsync(snapshotFile, repoRoot);
            if (!File.Exists(snapshotPath)) throw new InvalidOperationException($"Snapshot file '{snapshotPath}' does not exist.");
            snapshot = ReadObject(snapshotPath);
            workspaceDir = string.IsNullOrWhiteSpace(outputDirectory)
                ? Path.GetDirectoryName(snapshotPath)!
                : await client.EnsureScratchPathAsync(outputDirectory, repoRoot);
            Directory.CreateDirectory(workspaceDir);
        }
        else
        {
            var (discovered, dir) = await new ProtectDiscovery(client, step).DiscoverAsync(repository, outputDirectory, writeArtifacts: true);
            snapshot = discovered;
            workspaceDir = dir!;
            snapshotPath = Path.Combine(workspaceDir, "snapshot.json");
        }

        step("evaluating protection policy and drift");
        JsonObject policy;
        string policyPath;
        if (!string.IsNullOrWhiteSpace(policyFile))
        {
            policyPath = Path.GetFullPath(policyFile, client.WorkingDirectory);
            if (!File.Exists(policyPath)) throw new InvalidOperationException($"Policy file '{policyPath}' does not exist.");
            policy = ReadObject(policyPath);
        }
        else
        {
            policy = ProtectAssessment.DerivePolicy(snapshot);
            policyPath = Path.Combine(workspaceDir, "policy.json");
            await File.WriteAllTextAsync(policyPath, policy.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
        }

        var assessment = ProtectAssessment.Assess(snapshot, policy, allowWeaken);
        var assessmentPath = Path.Combine(workspaceDir, "assessment.json");
        await File.WriteAllTextAsync(assessmentPath, assessment.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);

        return new JsonObject
        {
            ["assessment"] = assessmentPath,
            ["snapshot"] = snapshotPath,
            ["policy"] = policyPath,
            ["repository"] = assessment["repository"]?.DeepClone(),
            ["status"] = assessment["status"]?.DeepClone(),
            ["can_apply"] = assessment["can_apply"]?.DeepClone(),
            ["drift_count"] = assessment["drift_count"]?.DeepClone(),
            ["blocking_count"] = assessment["blocking_count"]?.DeepClone(),
            ["weakening_count"] = assessment["weakening_count"]?.DeepClone(),
            ["policy_deviation_count"] = assessment["policy_deviation_count"]?.DeepClone(),
            ["inherited_ruleset_count"] = assessment["inherited_policies"]?["count"]?.DeepClone(),
        }.ToJsonString(ProtectRules.Compact);
    }

    public async Task<string> PlanAsync(string? repository, string? snapshotFile, string? policyFile, string? assessmentFile, string? outputDirectory, bool allowWeaken)
    {
        var repoRoot = await client.TryGetRepositoryRootAsync();
        string workspaceDir;
        string snapshotPath;
        string policyPath;
        string assessmentPath;
        JsonObject snapshot;
        JsonObject policy;
        JsonObject assessment;

        if (!string.IsNullOrWhiteSpace(snapshotFile))
        {
            snapshotPath = await client.EnsureScratchPathAsync(snapshotFile, repoRoot);
            if (!File.Exists(snapshotPath)) throw new InvalidOperationException($"Snapshot file '{snapshotPath}' does not exist.");
            snapshot = ReadObject(snapshotPath);
            workspaceDir = string.IsNullOrWhiteSpace(outputDirectory)
                ? Path.GetDirectoryName(snapshotPath)!
                : await client.EnsureScratchPathAsync(outputDirectory, repoRoot);
            Directory.CreateDirectory(workspaceDir);
        }
        else
        {
            var (discovered, dir) = await new ProtectDiscovery(client, step).DiscoverAsync(repository, outputDirectory, writeArtifacts: true);
            snapshot = discovered;
            workspaceDir = dir!;
            snapshotPath = Path.Combine(workspaceDir, "snapshot.json");
        }

        var planPath = Path.Combine(workspaceDir, "plan.json");
        var previewPath = Path.Combine(workspaceDir, "preview.md");
        var recoveryPath = Path.Combine(workspaceDir, "recovery.md");

        if (File.Exists(InvalidationPath(planPath)))
        {
            throw new InvalidOperationException("This approval transaction is invalidated. Preserve its artifacts and start a fresh discover/assess/plan in a new scratch workspace.");
        }

        // A failed re-plan must not leave an earlier plan or preview appearing current.
        File.Delete(planPath);
        File.Delete(previewPath);

        if (!string.IsNullOrWhiteSpace(policyFile))
        {
            policyPath = Path.GetFullPath(policyFile, client.WorkingDirectory);
            if (!File.Exists(policyPath)) throw new InvalidOperationException($"Policy file '{policyPath}' does not exist.");
            policy = ReadObject(policyPath);
        }
        else
        {
            var existingPolicyPath = Path.Combine(workspaceDir, "policy.json");
            if (File.Exists(existingPolicyPath))
            {
                policyPath = existingPolicyPath;
                policy = ReadObject(policyPath);
            }
            else
            {
                policy = ProtectAssessment.DerivePolicy(snapshot);
                policyPath = existingPolicyPath;
                await File.WriteAllTextAsync(policyPath, policy.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
            }
        }

        step("checking safety gates and building mutation plan");
        if (!string.IsNullOrWhiteSpace(assessmentFile))
        {
            assessmentPath = await client.EnsureScratchPathAsync(assessmentFile, repoRoot);
            if (!File.Exists(assessmentPath)) throw new InvalidOperationException($"Assessment file '{assessmentPath}' does not exist.");
            // Planning always uses the assessment recomputed from this snapshot, policy, and allowWeaken: a supplied
            // assessment can share the overall status yet carry different drift items. Rewrite the file when it differs.
            var supplied = ReadObject(assessmentPath);
            assessment = ProtectAssessment.Assess(snapshot, policy, allowWeaken);
            if (!ProtectRules.SameJson(supplied, assessment))
            {
                await File.WriteAllTextAsync(assessmentPath, assessment.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
            }
        }
        else
        {
            assessment = ProtectAssessment.Assess(snapshot, policy, allowWeaken);
            assessmentPath = Path.Combine(workspaceDir, "assessment.json");
            await File.WriteAllTextAsync(assessmentPath, assessment.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
        }

        var (plan, preview, recovery) = ProtectPlanner.BuildPlan(
            snapshot,
            snapshotPath,
            ProtectRules.HashFile(snapshotPath),
            policy,
            policyPath,
            ProtectRules.HashFile(policyPath),
            assessment,
            assessmentPath,
            ProtectRules.HashFile(assessmentPath),
            previewPath,
            recoveryPath,
            allowWeaken);

        await File.WriteAllTextAsync(previewPath, preview, ProtectRules.Utf8);
        await File.WriteAllTextAsync(recoveryPath, recovery, ProtectRules.Utf8);
        plan["preview_hash"] = ProtectRules.HashFile(previewPath);
        await File.WriteAllTextAsync(planPath, plan.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);

        return new JsonObject
        {
            ["plan"] = planPath,
            ["preview"] = previewPath,
            ["recovery"] = recoveryPath,
            ["repository"] = plan["repository"]?.DeepClone(),
            ["approval_id"] = plan["approval_id"]?.DeepClone(),
            ["mutation_count"] = plan["mutation_count"]?.DeepClone(),
            ["allow_weaken"] = plan["allow_weaken"]?.DeepClone(),
        }.ToJsonString(ProtectRules.Compact);
    }

    public async Task<string> ApplyAsync(string planFile, string? approvalId, Func<Exception, string> describe)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            throw new InvalidOperationException("An exact approval ID is required: --approval-id APR-... from the presented preview. Generic approval does not authorize remote protection mutations.");
        }

        var repoRoot = await client.TryGetRepositoryRootAsync();
        var planPath = await client.EnsureScratchPathAsync(planFile, repoRoot);
        if (!File.Exists(planPath)) throw new InvalidOperationException("Prepared plan file is missing.");

        var plan = ReadObject(planPath);
        if (approvalId != ProtectRules.Text(plan["approval_id"]))
        {
            throw new InvalidOperationException("Approval ID does not match this prepared plan. Use only the exact approval phrase from the existing preview; do not regenerate it.");
        }

        var workspaceDir = Path.GetDirectoryName(planPath)!;

        // Hold the workspace exclusively from the invalidation check through result recording, so two processes
        // applying the same approval can never both pass preflight and write.
        using var workspaceLock = AcquireApplyLock(workspaceDir);

        if (File.Exists(InvalidationPath(planPath)))
        {
            throw new InvalidOperationException($"Approval {approvalId} is already invalidated. Preserve its artifacts and run a fresh discover/assess/plan in a new scratch workspace.");
        }

        var state = new ApplyState();

        try
        {
            var (expectedSnapshot, policy) = await VerifyPlanArtifactsAsync(plan, approvalId, repoRoot);
            var fullName = ProtectRules.Text(plan["repository"])!;
            var allowWeaken = ProtectRules.Flag(plan["allow_weaken"]);

            step("rechecking live repository state before applying changes");
            var (freshSnapshot, _) = await new ProtectDiscovery(client, step).DiscoverAsync(fullName, null, writeArtifacts: false);
            if (!ProtectRules.Flag(freshSnapshot["repository"]?["permissions"]?["admin"]))
            {
                throw new InvalidOperationException($"Authenticated viewer no longer has administrative permissions on {fullName}. No remote writes were performed.");
            }

            if (ProtectRules.GetSnapshotKey(expectedSnapshot) != ProtectRules.GetSnapshotKey(freshSnapshot))
            {
                throw new InvalidOperationException("Remote repository protection state changed after planning:\n" + ProtectRules.GetSnapshotDriftSummary(expectedSnapshot, freshSnapshot));
            }

            // Rerun the safety checks against live state: lockout and availability checks also read workflows,
            // collaborators, and observed checks, which the snapshot key does not fingerprint.
            var liveAssessment = ProtectAssessment.Assess(freshSnapshot, policy, allowWeaken);
            if (!ProtectRules.Flag(liveAssessment["can_apply"]))
            {
                var liveBlockers = (liveAssessment["findings"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(f => ProtectRules.Text(f["severity"]) == "blocking")
                    .Select(f => $"- [{ProtectRules.Text(f["code"])}] ({ProtectRules.Text(f["scope"])}): {ProtectRules.Text(f["message"])}");
                throw new InvalidOperationException("Live safety checks failed before applying changes:\n" + string.Join('\n', liveBlockers));
            }

            var operations = (plan["operations"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
            if (operations.Length == 0)
            {
                step("verifying already-compliant repository");
                var verifyAssessment = ProtectAssessment.Assess(freshSnapshot, policy, allowWeaken);
                if (ProtectRules.Text(verifyAssessment["status"]) != "compliant")
                {
                    throw new InvalidOperationException($"Post-check verification failed: expected compliant, got {ProtectRules.Text(verifyAssessment["status"])}.");
                }

                var noopResult = new JsonObject
                {
                    ["schema"] = ProtectRules.ApplyResultSchema,
                    ["status"] = "already_compliant",
                    ["repository"] = fullName,
                    ["approval_id"] = approvalId,
                    ["applied_count"] = 0,
                    ["completed_operations"] = new JsonArray(),
                    ["remaining_operations"] = new JsonArray(),
                    ["verified"] = true,
                };
                var resultPath = Path.Combine(workspaceDir, "apply-result.json");
                await File.WriteAllTextAsync(resultPath, noopResult.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
                return new JsonObject
                {
                    ["result"] = "already_compliant",
                    ["apply_result"] = resultPath,
                    ["repository"] = fullName,
                    ["applied_count"] = 0,
                    ["verified"] = true,
                }.ToJsonString(ProtectRules.Compact);
            }

            // Capture an automatic pre-apply backup before performing any remote mutation.
            var backupPath = Path.Combine(workspaceDir, "pre-apply-export.json");
            var backupExport = BuildExportDocument(freshSnapshot);
            await File.WriteAllTextAsync(backupPath, backupExport.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
            state.BackupPath = backupPath;

            for (var index = 0; index < operations.Length; index++)
            {
                var op = operations[index];
                var stepNo = ProtectRules.Int(op["step"]) ?? (index + 1);
                var method = ProtectRules.Text(op["method"]) ?? throw new InvalidOperationException($"Operation {stepNo} is missing method.");
                var endpoint = ProtectRules.Text(op["endpoint"]) ?? throw new InvalidOperationException($"Operation {stepNo} is missing endpoint.");
                var summary = ProtectRules.Text(op["summary"]) ?? endpoint;
                var payload = op["payload"] as JsonObject;

                step($"applying step {stepNo}/{operations.Length}: {summary}");
                state.WritesStarted = true;
                try
                {
                    await client.SendJsonAsync(method, endpoint, payload);
                    state.Completed.Add(new JsonObject
                    {
                        ["step"] = stepNo,
                        ["kind"] = op["kind"]?.DeepClone(),
                        ["method"] = method,
                        ["endpoint"] = endpoint,
                        ["summary"] = summary,
                    });
                }
                catch (Exception opException)
                {
                    state.FailedOperation = new JsonObject
                    {
                        ["step"] = stepNo,
                        ["kind"] = op["kind"]?.DeepClone(),
                        ["method"] = method,
                        ["endpoint"] = endpoint,
                        ["summary"] = summary,
                        ["error"] = describe(opException),
                    };
                    for (var rem = index + 1; rem < operations.Length; rem++)
                    {
                        var r = operations[rem];
                        state.Remaining.Add(new JsonObject
                        {
                            ["step"] = r["step"]?.DeepClone(),
                            ["kind"] = r["kind"]?.DeepClone(),
                            ["method"] = r["method"]?.DeepClone(),
                            ["endpoint"] = r["endpoint"]?.DeepClone(),
                            ["summary"] = r["summary"]?.DeepClone(),
                        });
                    }

                    var partialDoc = new JsonObject
                    {
                        ["schema"] = ProtectRules.ApplyResultSchema,
                        ["status"] = "partial_failure",
                        ["repository"] = fullName,
                        ["approval_id"] = approvalId,
                        ["applied_count"] = state.Completed.Count,
                        ["pre_apply_backup"] = backupPath,
                        ["recovery_file"] = plan["recovery_file"]?.DeepClone(),
                        ["completed_operations"] = state.Completed,
                        ["failed_operation"] = state.FailedOperation,
                        ["remaining_operations"] = state.Remaining,
                        ["verified"] = false,
                    };
                    var partialPath = Path.Combine(workspaceDir, "apply-result.json");
                    await File.WriteAllTextAsync(partialPath, partialDoc.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
                    state.ApplyResultPath = partialPath;
                    throw new InvalidOperationException(
                        $"Apply failed at step {stepNo}/{operations.Length} ({method} {endpoint}): {describe(opException)}. " +
                        $"{state.Completed.Count} step(s) completed, {state.Remaining.Count} step(s) remaining. " +
                        $"Partial state saved to {partialPath} and pre-apply backup to {backupPath}. " +
                        $"Run a fresh discover -> assess -> plan -> apply in a new workspace to idempotently complete remaining steps.",
                        opException);
                }
            }

            // Record the completed writes before verification, so a failed or timed-out post-apply discovery still
            // leaves the recovery details that the failure message points to.
            var finalResultPath = Path.Combine(workspaceDir, "apply-result.json");
            var unverifiedResult = new JsonObject
            {
                ["schema"] = ProtectRules.ApplyResultSchema,
                ["status"] = "applied_unverified",
                ["repository"] = fullName,
                ["approval_id"] = approvalId,
                ["applied_count"] = state.Completed.Count,
                ["pre_apply_backup"] = backupPath,
                ["recovery_file"] = plan["recovery_file"]?.DeepClone(),
                ["completed_operations"] = state.Completed.DeepClone(),
                ["remaining_operations"] = new JsonArray(),
                ["verified"] = false,
            };
            await File.WriteAllTextAsync(finalResultPath, unverifiedResult.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
            state.ApplyResultPath = finalResultPath;

            // Post-apply verification: re-discover live remote state and assert compliance + preservation.
            step("verifying applied repository protections on GitHub");
            var (afterSnapshot, _) = await new ProtectDiscovery(client, step).DiscoverAsync(fullName, null, writeArtifacts: false);
            var afterAssessment = ProtectAssessment.Assess(afterSnapshot, policy, allowWeaken);
            var preservationErrors = CheckPreservedUnrelated(afterSnapshot, plan);
            var verified = ProtectRules.Text(afterAssessment["status"]) == "compliant" && preservationErrors.Count == 0;

            var finalResult = new JsonObject
            {
                ["schema"] = ProtectRules.ApplyResultSchema,
                ["status"] = verified ? "applied" : "verification_failed",
                ["repository"] = fullName,
                ["approval_id"] = approvalId,
                ["applied_count"] = state.Completed.Count,
                ["pre_apply_backup"] = backupPath,
                ["recovery_file"] = plan["recovery_file"]?.DeepClone(),
                ["completed_operations"] = state.Completed,
                ["remaining_operations"] = new JsonArray(),
                ["verified"] = verified,
                ["post_assessment_status"] = afterAssessment["status"]?.DeepClone(),
                ["post_drift_count"] = afterAssessment["drift_count"]?.DeepClone(),
                ["preservation_errors"] = ProtectRules.StringArray(preservationErrors),
            };
            await File.WriteAllTextAsync(finalResultPath, finalResult.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);

            if (!verified)
            {
                var detail = preservationErrors.Count > 0
                    ? "Preservation check failed: " + string.Join("; ", preservationErrors)
                    : $"Post-apply assessment returned '{ProtectRules.Text(afterAssessment["status"])}' with {afterAssessment["drift_count"]} remaining drift item(s).";
                throw new InvalidOperationException($"Post-apply verification failed: {detail} Details written to {finalResultPath}.");
            }

            return new JsonObject
            {
                ["result"] = "applied",
                ["apply_result"] = finalResultPath,
                ["pre_apply_backup"] = backupPath,
                ["repository"] = fullName,
                ["applied_count"] = state.Completed.Count,
                ["verified"] = true,
            }.ToJsonString(ProtectRules.Compact);
        }
        catch (Exception exception)
        {
            var reason = describe(exception);
            var marker = new JsonObject
            {
                ["approval_id"] = approvalId,
                ["writes_started"] = state.WritesStarted,
                ["completed_count"] = state.Completed.Count,
                ["pre_apply_backup"] = state.BackupPath,
                ["apply_result"] = state.ApplyResultPath,
                ["reason"] = reason,
            };
            await File.WriteAllTextAsync(InvalidationPath(planPath), marker.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);

            var outcomeLine = state.WritesStarted
                ? $"Remote writes started ({state.Completed.Count} completed). Inspect pre-apply backup and apply-result.json before starting a fresh plan."
                : "No remote writes were performed.";
            throw new InvalidOperationException(
                $"Approval {approvalId} was invalidated.\n{reason}\n{outcomeLine}\nPrepared snapshot, policy, assessment, plan, and preview were left unchanged.\nIf this change is intentional, run a fresh discover -> assess -> plan in a new scratch workspace.",
                exception);
        }
    }

    public async Task<string> VerifyAsync(string? repository, string? policyFile, string? planFile, string? outputDirectory, bool allowWeaken)
    {
        var repoRoot = await client.TryGetRepositoryRootAsync();
        JsonObject? plan = null;
        JsonObject? priorSnapshot = null;

        if (!string.IsNullOrWhiteSpace(planFile))
        {
            var resolvedPlan = await client.EnsureScratchPathAsync(planFile, repoRoot);
            if (!File.Exists(resolvedPlan)) throw new InvalidOperationException($"Plan file '{resolvedPlan}' does not exist.");
            plan = ReadObject(resolvedPlan);
            repository ??= ProtectRules.Text(plan["repository"]);
            policyFile ??= ProtectRules.Text(plan["policy_file"]);
            if (!allowWeaken) allowWeaken = ProtectRules.Flag(plan["allow_weaken"]);
            if (ProtectRules.Text(plan["snapshot_file"]) is { } snap && File.Exists(snap))
            {
                priorSnapshot = ReadObject(snap);
            }
        }

        var writeDir = !string.IsNullOrWhiteSpace(outputDirectory);
        var (freshSnapshot, directory) = await new ProtectDiscovery(client, step).DiscoverAsync(repository, outputDirectory, writeArtifacts: writeDir);

        step("verifying repository compliance against target policy");
        JsonObject policy;
        if (!string.IsNullOrWhiteSpace(policyFile))
        {
            var resolvedPolicy = Path.GetFullPath(policyFile, client.WorkingDirectory);
            if (!File.Exists(resolvedPolicy)) throw new InvalidOperationException($"Policy file '{resolvedPolicy}' does not exist.");
            policy = ReadObject(resolvedPolicy);
        }
        else
        {
            policy = ProtectAssessment.DerivePolicy(freshSnapshot);
        }

        var assessment = ProtectAssessment.Assess(freshSnapshot, policy, allowWeaken);
        var preservationErrors = priorSnapshot is not null && plan is not null
            ? CheckPreservedUnrelated(freshSnapshot, plan)
            : [];

        var status = ProtectRules.Text(assessment["status"]) ?? "unknown";
        var passed = status == "compliant" && preservationErrors.Count == 0;

        var verifyDoc = new JsonObject
        {
            ["schema"] = ProtectRules.VerifyResultSchema,
            ["repository"] = assessment["repository"]?.DeepClone(),
            ["verified"] = passed,
            ["status"] = status,
            ["drift_count"] = assessment["drift_count"]?.DeepClone(),
            ["blocking_count"] = assessment["blocking_count"]?.DeepClone(),
            ["preservation_errors"] = ProtectRules.StringArray(preservationErrors),
            ["assessment"] = assessment,
        };

        string? verifyPath = null;
        if (directory is not null)
        {
            verifyPath = Path.Combine(directory, "verify-result.json");
            await File.WriteAllTextAsync(verifyPath, verifyDoc.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
        }

        if (!passed)
        {
            var details = new List<string> { $"Verification failed for {ProtectRules.Text(assessment["repository"])}: status={status}, drift={assessment["drift_count"]}, blockers={assessment["blocking_count"]}." };
            foreach (var drift in (assessment["drift_items"] as JsonArray ?? []).OfType<JsonObject>().Where(d => ProtectRules.Text(d["status"]) is not ("compliant" or "inherited_covered")))
            {
                details.Add($"- [{ProtectRules.Text(drift["domain"])}:{ProtectRules.Text(drift["name"])}] {ProtectRules.Text(drift["status"])}: {ProtectRules.Text(drift["details"])}");
            }

            foreach (var err in preservationErrors)
            {
                details.Add($"- [preservation] {err}");
            }

            if (verifyPath is not null)
            {
                details.Add($"Details written to {verifyPath}.");
            }

            throw new InvalidOperationException(string.Join('\n', details));
        }

        return new JsonObject
        {
            ["verified"] = true,
            ["status"] = status,
            ["repository"] = assessment["repository"]?.DeepClone(),
            ["drift_count"] = 0,
            ["verify_result"] = verifyPath,
        }.ToJsonString(ProtectRules.Compact);
    }

    public async Task<string> ExportAsync(string? repository, string? snapshotFile, string? outputDirectory, string? outputFile)
    {
        var repoRoot = await client.TryGetRepositoryRootAsync();
        JsonObject snapshot;
        string workspaceDir;

        if (!string.IsNullOrWhiteSpace(snapshotFile))
        {
            var resolvedSnapshot = await client.EnsureScratchPathAsync(snapshotFile, repoRoot);
            if (!File.Exists(resolvedSnapshot)) throw new InvalidOperationException($"Snapshot file '{resolvedSnapshot}' does not exist.");
            snapshot = ReadObject(resolvedSnapshot);
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                workspaceDir = await client.EnsureScratchPathAsync(outputDirectory, repoRoot);
            }
            else if (!string.IsNullOrWhiteSpace(outputFile))
            {
                workspaceDir = Path.GetDirectoryName(await client.EnsureScratchPathAsync(outputFile, repoRoot))!;
            }
            else
            {
                workspaceDir = Path.GetDirectoryName(resolvedSnapshot)!;
            }
            Directory.CreateDirectory(workspaceDir);
        }
        else
        {
            string? targetDir;
            if (!string.IsNullOrWhiteSpace(outputDirectory))
            {
                targetDir = outputDirectory;
            }
            else if (!string.IsNullOrWhiteSpace(outputFile))
            {
                targetDir = Path.GetDirectoryName(Path.GetFullPath(outputFile, client.WorkingDirectory));
            }
            else
            {
                targetDir = null;
            }
            var (discovered, dir) = await new ProtectDiscovery(client, step).DiscoverAsync(repository, targetDir, writeArtifacts: true);
            snapshot = discovered;
            workspaceDir = dir!;
        }

        step("writing portable protection export and recovery guidance");
        var exportPath = !string.IsNullOrWhiteSpace(outputFile)
            ? await client.EnsureScratchPathAsync(outputFile, repoRoot)
            : Path.Combine(workspaceDir, "export.json");
        Directory.CreateDirectory(Path.GetDirectoryName(exportPath)!);

        var recoveryPath = Path.Combine(Path.GetDirectoryName(exportPath)!, "recovery.md");
        var exportDoc = BuildExportDocument(snapshot);
        await File.WriteAllTextAsync(exportPath, exportDoc.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
        await File.WriteAllTextAsync(recoveryPath, ProtectPlanner.RenderRecoveryGuide(snapshot, plan: null, exportFile: exportPath), ProtectRules.Utf8);

        return new JsonObject
        {
            ["export"] = exportPath,
            ["recovery"] = recoveryPath,
            ["repository"] = snapshot["repository"]?["full_name"]?.DeepClone(),
            ["snapshot_key"] = snapshot["snapshot_key"]?.DeepClone(),
            ["ruleset_count"] = (snapshot["rulesets"] as JsonArray)?.Count ?? 0,
            ["inherited_ruleset_count"] = (snapshot["inherited_rulesets"] as JsonArray)?.Count ?? 0,
            ["environment_count"] = (snapshot["environments"] as JsonArray)?.Count ?? 0,
        }.ToJsonString(ProtectRules.Compact);
    }

    private async Task<(JsonObject Snapshot, JsonObject Policy)> VerifyPlanArtifactsAsync(JsonObject plan, string approvalId, string? repoRoot)
    {
        step("verifying approved plan and preview integrity");
        var previewFile = ProtectRules.Text(plan["preview_file"]);
        var previewHash = ProtectRules.Text(plan["preview_hash"]);
        if (string.IsNullOrWhiteSpace(previewFile) || string.IsNullOrWhiteSpace(previewHash))
        {
            throw new InvalidOperationException("Prepared preview binding is missing from plan.json.");
        }

        await client.EnsureScratchPathAsync(previewFile, repoRoot);
        if (!File.Exists(previewFile)) throw new InvalidOperationException("Prepared preview file is missing.");
        var previewBytes = await File.ReadAllBytesAsync(previewFile);
        if (ProtectRules.Hash(previewBytes) != previewHash)
        {
            throw new InvalidOperationException("Prepared preview changed after planning.");
        }

        var normalizedPreview = ProtectRules.SetApprovalSlots(
            new UTF8Encoding(false, true).GetString(previewBytes),
            approvalId,
            ProtectRules.ApprovalPlaceholder);
        if (ProtectRules.Hash(ProtectRules.Utf8.GetBytes(normalizedPreview)) != ProtectRules.Text(plan["review_hash"]))
        {
            throw new InvalidOperationException("Prepared normalized review hash changed after planning; approval ID no longer matches.");
        }

        if (ProtectRules.GetApprovalId(plan) != approvalId)
        {
            throw new InvalidOperationException("Prepared write intent changed after planning; approval ID no longer matches.");
        }

        var snapshotFile = ProtectRules.Text(plan["snapshot_file"]);
        var assessmentFile = ProtectRules.Text(plan["assessment_file"]);
        var policyFile = ProtectRules.Text(plan["policy_file"]);
        if (string.IsNullOrWhiteSpace(snapshotFile) || !File.Exists(snapshotFile)) throw new InvalidOperationException("Prepared snapshot file is missing.");
        if (string.IsNullOrWhiteSpace(assessmentFile) || !File.Exists(assessmentFile)) throw new InvalidOperationException("Prepared assessment file is missing.");
        if (string.IsNullOrWhiteSpace(policyFile) || !File.Exists(policyFile)) throw new InvalidOperationException("Prepared policy file is missing.");

        await client.EnsureScratchPathAsync(snapshotFile, repoRoot);
        await client.EnsureScratchPathAsync(assessmentFile, repoRoot);

        if (ProtectRules.HashFile(snapshotFile) != ProtectRules.Text(plan["snapshot_hash"])
            || ProtectRules.HashFile(assessmentFile) != ProtectRules.Text(plan["assessment_hash"])
            || ProtectRules.HashFile(policyFile) != ProtectRules.Text(plan["policy_hash"]))
        {
            throw new InvalidOperationException("Prepared snapshot, assessment, or policy file changed after planning.");
        }

        var snapshot = ReadObject(snapshotFile);
        if (ProtectRules.GetSnapshotKey(snapshot) != ProtectRules.Text(plan["snapshot_key"]))
        {
            throw new InvalidOperationException("Prepared snapshot key does not match snapshot.json.");
        }

        return (snapshot, ReadObject(policyFile));
    }

    private static List<string> CheckPreservedUnrelated(JsonObject afterSnapshot, JsonObject plan)
    {
        var errors = new List<string>();
        var assessmentFile = ProtectRules.Text(plan["assessment_file"]);
        if (string.IsNullOrWhiteSpace(assessmentFile) || !File.Exists(assessmentFile))
        {
            return errors;
        }

        var assessment = ReadObject(assessmentFile);
        var preserved = assessment["preserved_unrelated"] as JsonObject;
        if (preserved is null) return errors;

        var afterRulesets = (afterSnapshot["rulesets"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        foreach (var rs in (preserved["rulesets"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = ProtectRules.Long(rs["id"]);
            var name = ProtectRules.Text(rs["name"]);
            var stillPresent = afterRulesets.Any(a => (id is not null && ProtectRules.Long(a["id"]) == id) || string.Equals(ProtectRules.Text(a["name"]), name, StringComparison.OrdinalIgnoreCase));
            if (!stillPresent)
            {
                errors.Add($"Unrelated repository ruleset '{name}' (ID {id}) was expected to be preserved but is missing.");
            }
        }

        var afterEnvs = (afterSnapshot["environments"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        foreach (var envName in (preserved["environments"] as JsonArray ?? []).Select(ProtectRules.Text).Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            if (!afterEnvs.Any(e => envName!.Equals(ProtectRules.Text(e["name"]), StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"Unrelated deployment environment '{envName}' was expected to be preserved but is missing.");
            }
        }

        if (ProtectRules.Flag(preserved["legacy_branch_protection_present"]) && afterSnapshot["legacy_branch_protection"] is not JsonObject)
        {
            errors.Add("Pre-existing legacy branch protection was expected to be preserved but is no longer present.");
        }

        return errors;
    }

    private static JsonObject BuildExportDocument(JsonObject snapshot) => new()
    {
        ["schema"] = ProtectRules.ExportSchema,
        ["exported_at_utc"] = DateTimeOffset.UtcNow.ToString("O"),
        ["snapshot_key"] = ProtectRules.Text(snapshot["snapshot_key"]) ?? ProtectRules.GetSnapshotKey(snapshot),
        ["repository"] = snapshot["repository"]?.DeepClone(),
        ["rulesets"] = snapshot["rulesets"]?.DeepClone(),
        ["inherited_rulesets"] = snapshot["inherited_rulesets"]?.DeepClone(),
        ["legacy_branch_protection"] = snapshot["legacy_branch_protection"]?.DeepClone(),
        ["environments"] = snapshot["environments"]?.DeepClone(),
        ["actions_permissions"] = snapshot["actions_permissions"]?.DeepClone(),
        ["immutable_releases"] = snapshot["immutable_releases"]?.DeepClone(),
        ["release_tags"] = snapshot["release_tags"]?.DeepClone(),
        ["actions_workflow_permissions"] = snapshot["actions_workflow_permissions"]?.DeepClone(),
        ["access_issues"] = snapshot["access_issues"]?.DeepClone(),
    };

    private static FileStream AcquireApplyLock(string workspaceDir)
    {
        try
        {
            return new FileStream(
                Path.Combine(workspaceDir, "apply.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException("Another apply is already running in this workspace. Wait for it to finish and inspect apply-result.json; no remote writes were performed by this process.", exception);
        }
    }

    private static string InvalidationPath(string planFile) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(planFile))!, "approval-invalidated.json");

    private static JsonObject ReadObject(string path) =>
        JsonNode.Parse(File.ReadAllText(path, ProtectRules.Utf8)) as JsonObject
        ?? throw new InvalidOperationException($"'{path}' is not a valid JSON object.");

    private sealed class ApplyState
    {
        public bool WritesStarted { get; set; }

        public string? BackupPath { get; set; }

        public string? ApplyResultPath { get; set; }

        public JsonArray Completed { get; } = [];

        public JsonObject? FailedOperation { get; set; }

        public JsonArray Remaining { get; } = [];
    }
}
