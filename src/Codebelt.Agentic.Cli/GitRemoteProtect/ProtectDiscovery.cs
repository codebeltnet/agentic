using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.GitRemotePr;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// Distinct Discovery responsibility: resolves the target GitHub repository, inspects remote rulesets (including
/// inherited policies), legacy branch protection, environments and custom ref policies, Actions permissions,
/// collaborators, observed check-runs, and local/remote workflow definitions. Never writes to GitHub.
/// </summary>
internal sealed class ProtectDiscovery(ProtectGitHubClient client, Action<string> step)
{
    public async Task<(JsonObject Snapshot, string? OutputDirectory)> DiscoverAsync(
        string? explicitRepository,
        string? outputDirectory,
        bool writeArtifacts)
    {
        step("resolving target repository");
        var repoRoot = await client.TryGetRepositoryRootAsync();
        var (repositorySlug, matchedLocalCheckout) = await ResolveRepositoryAsync(explicitRepository, repoRoot);

        string? resolvedOutput = null;
        if (writeArtifacts)
        {
            var rawOutput = string.IsNullOrWhiteSpace(outputDirectory)
                ? Path.Combine(Path.GetTempPath(), $"git-remote-protect-{Guid.NewGuid():N}")
                : outputDirectory;
            resolvedOutput = await client.EnsureScratchPathAsync(rawOutput, repoRoot);
            Directory.CreateDirectory(resolvedOutput);
        }

        step("verifying GitHub authentication");
        var viewerResult = await client.TryGetJsonAsync("user");
        if (!viewerResult.Succeeded || viewerResult.Value is not JsonObject viewerJson || string.IsNullOrWhiteSpace(ProtectRules.Text(viewerJson["login"])))
        {
            var reason = string.IsNullOrWhiteSpace(viewerResult.Error) ? "Run gh auth login." : viewerResult.Error;
            throw new InvalidOperationException($"GitHub authentication failed. {reason}");
        }

        var viewer = new JsonObject
        {
            ["login"] = ProtectRules.Text(viewerJson["login"]),
            ["id"] = ProtectRules.Long(viewerJson["id"]),
        };

        var accessIssues = new JsonArray();

        step($"reading repository metadata for {repositorySlug}");
        var repoResult = await client.TryGetJsonAsync($"repos/{repositorySlug}");
        if (!repoResult.Succeeded || repoResult.Value is not JsonObject repoJson || string.IsNullOrWhiteSpace(ProtectRules.Text(repoJson["full_name"])))
        {
            throw new InvalidOperationException($"Cannot resolve GitHub repository '{repositorySlug}': {repoResult.Error}");
        }

        var fullName = ProtectRules.Text(repoJson["full_name"])!;
        var defaultBranch = ProtectRules.Text(repoJson["default_branch"]) ?? "main";
        var permissions = repoJson["permissions"] as JsonObject ?? new JsonObject();
        var repoSummary = new JsonObject
        {
            ["full_name"] = fullName,
            ["default_branch"] = defaultBranch,
            ["visibility"] = ProtectRules.Text(repoJson["visibility"]),
            ["fork"] = ProtectRules.Flag(repoJson["fork"]),
            ["parent"] = ProtectRules.Text((repoJson["parent"] as JsonObject)?["full_name"]),
            ["allow_merge_commit"] = ProtectRules.OptionalFlag(repoJson["allow_merge_commit"]),
            ["allow_squash_merge"] = ProtectRules.OptionalFlag(repoJson["allow_squash_merge"]),
            ["allow_rebase_merge"] = ProtectRules.OptionalFlag(repoJson["allow_rebase_merge"]),
            ["delete_branch_on_merge"] = ProtectRules.OptionalFlag(repoJson["delete_branch_on_merge"]),
            ["permissions"] = new JsonObject
            {
                ["admin"] = ProtectRules.Flag(permissions["admin"]),
                ["maintain"] = ProtectRules.Flag(permissions["maintain"]),
                ["push"] = ProtectRules.Flag(permissions["push"]),
                ["pull"] = ProtectRules.Flag(permissions["pull"]),
            },
        };

        step("reading repository governance settings");
        using var gate = new SemaphoreSlim(4, 4);
        var issues = new List<string>();
        var issuesLock = new Lock();

        void RecordIssue(string message)
        {
            lock (issuesLock)
            {
                issues.Add(message);
            }
        }

        async Task<T> BoundedAsync<T>(Func<Task<T>> work)
        {
            await gate.WaitAsync();
            try
            {
                return await work();
            }
            finally
            {
                gate.Release();
            }
        }

        var immutableTask = BoundedAsync(() => client.TryGetJsonAsync($"repos/{fullName}/immutable-releases"));
        var tagsTask = BoundedAsync(() => client.TryGetPagesAsync($"repos/{fullName}/tags?per_page=100"));
        var rulesetsTask = DiscoverRulesetsAsync(fullName, RecordIssue, BoundedAsync);
        var branchRulesTask = BoundedAsync(() => DiscoverEffectiveBranchRulesAsync(fullName, defaultBranch, RecordIssue));
        var legacyTask = BoundedAsync(() => DiscoverLegacyBranchProtectionAsync(fullName, defaultBranch, RecordIssue));
        var environmentsTask = DiscoverEnvironmentsAsync(fullName, RecordIssue, BoundedAsync);
        var actionsTask = DiscoverActionsPermissionsAsync(fullName, RecordIssue, BoundedAsync);
        var collaboratorsTask = BoundedAsync(() => DiscoverCollaboratorsAsync(fullName, RecordIssue));
        var observedChecksTask = DiscoverObservedChecksAsync(fullName, defaultBranch, BoundedAsync);
        var workflowsTask = matchedLocalCheckout && !string.IsNullOrWhiteSpace(repoRoot)
            ? Task.FromResult(ProtectWorkflowInspector.InspectDirectory(repoRoot, defaultBranch))
            : DiscoverRemoteWorkflowsAsync(fullName, defaultBranch, BoundedAsync);

        await Task.WhenAll(immutableTask, tagsTask, rulesetsTask, branchRulesTask, legacyTask, environmentsTask, actionsTask, collaboratorsTask, observedChecksTask, workflowsTask);

        var (repoRulesets, inheritedRulesets) = await rulesetsTask;
        var effectiveDefaultBranchRules = await branchRulesTask;
        var legacyBranchProtection = await legacyTask;
        var environments = await environmentsTask;
        var (actionsPermissions, workflowPermissions) = await actionsTask;
        var collaborators = await collaboratorsTask;
        var observedChecks = await observedChecksTask;
        var workflowEvidence = await workflowsTask;
        var immutable = await immutableTask;
        var tags = await tagsTask;
        if (!immutable.Succeeded)
        {
            RecordIssue($"immutable-releases: HTTP {immutable.HttpStatus} (state unknown)");
        }

        if (!tags.Succeeded)
        {
            RecordIssue($"tags: HTTP {tags.HttpStatus} (alias inventory unavailable)");
        }

        var versions = (tags.Value ?? []).Select(t => ProtectRules.Text(t["name"]) ?? string.Empty).ToArray();
        var aliases = versions.Where(ProtectRules.IsAlias).Order(StringComparer.Ordinal).ToArray();
        if (aliases.Length > 0)
        {
            // A short tag attached to a release (including a draft) is never safe to float.
            var releases = await client.TryGetPagesAsync($"repos/{fullName}/releases?per_page=100");
            if (!releases.Succeeded || releases.Value!.Any(r => string.IsNullOrEmpty(ProtectRules.Text(r["tag_name"]))))
            {
                RecordIssue("tags: cannot verify whether floating tags are attached to GitHub Releases");
                aliases = [];
            }
            else
            {
                aliases = aliases.Except(releases.Value!.Select(r => ProtectRules.Text(r["tag_name"])!), StringComparer.Ordinal).ToArray();
            }
        }

        foreach (var issue in issues.Order(StringComparer.Ordinal))
        {
            accessIssues.Add(issue);
        }

        var snapshot = new JsonObject
        {
            ["schema"] = ProtectRules.SnapshotSchema,
            ["discovered_at_utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["repository"] = repoSummary,
            ["immutable_releases"] = immutable.Value as JsonObject,
            ["release_tags"] = new JsonObject
            {
                ["aliases"] = ProtectRules.StringArray(aliases),
                ["has_exact"] = versions.Any(ProtectRules.IsExactVersion),
            },
            ["viewer"] = viewer,
            ["collaborators"] = collaborators,
            ["rulesets"] = repoRulesets,
            ["inherited_rulesets"] = inheritedRulesets,
            ["effective_default_branch_rules"] = effectiveDefaultBranchRules,
            ["legacy_branch_protection"] = legacyBranchProtection,
            ["environments"] = environments,
            ["actions_permissions"] = actionsPermissions,
            ["actions_workflow_permissions"] = workflowPermissions,
            ["observed_checks"] = observedChecks,
            ["workflows"] = workflowEvidence,
            ["access_issues"] = accessIssues,
        };
        snapshot["snapshot_key"] = ProtectRules.GetSnapshotKey(snapshot);

        if (writeArtifacts && resolvedOutput is not null)
        {
            var snapshotPath = Path.Combine(resolvedOutput, "snapshot.json");
            await File.WriteAllTextAsync(snapshotPath, snapshot.ToJsonString(ProtectRules.Indented), ProtectRules.Utf8);
        }

        return (snapshot, resolvedOutput);
    }

    private async Task<(string Repository, bool MatchedLocalCheckout)> ResolveRepositoryAsync(string? explicitRepository, string? repoRoot)
    {
        var remotes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var config = await client.TryGitAsync("config", "-z", "--get-regexp", @"^remote\..*\.url$");
            if (config.Code == 0)
            {
                foreach (var entry in config.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    var split = entry.IndexOf('\n');
                    if (split <= 0) continue;
                    var key = entry[..split];
                    var url = entry[(split + 1)..].Trim();
                    if (key.StartsWith("remote.", StringComparison.Ordinal) && key.EndsWith(".url", StringComparison.Ordinal)
                        && PullRequestRules.GetGitHubRepository(url) is { } slug)
                    {
                        remotes[key["remote.".Length..^".url".Length]] = slug;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitRepository))
        {
            var trimmed = explicitRepository.Trim();
            if (PullRequestRules.GetGitHubRepository(trimmed) is { } parsedUrl)
            {
                trimmed = parsedUrl;
            }

            if (!trimmed.Contains('/', StringComparison.Ordinal) || trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries).Length != 2)
            {
                throw new InvalidOperationException($"Repository '{explicitRepository}' must be in 'owner/repo' format.");
            }

            var matched = remotes.Values.Any(v => v.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            return (trimmed, matched);
        }

        if (remotes.TryGetValue("origin", out var origin))
        {
            return (origin, true);
        }

        if (remotes.Count == 1)
        {
            return (remotes.Values.Single(), true);
        }

        if (remotes.Count > 1)
        {
            throw new InvalidOperationException($"Multiple GitHub remotes exist ({string.Join(", ", remotes.Keys.Order(StringComparer.Ordinal))}) without 'origin'. Supply --repository owner/repo.");
        }

        throw new InvalidOperationException("Cannot discover a GitHub repository from the current directory. Run inside a GitHub checkout or supply --repository owner/repo.");
    }

    private async Task<(JsonArray RepoRulesets, JsonArray InheritedRulesets)> DiscoverRulesetsAsync(
        string fullName,
        Action<string> recordIssue,
        Func<Func<Task<ApiResult<JsonNode>>>, Task<ApiResult<JsonNode>>> boundedJson)
    {
        var repoRulesets = new JsonArray();
        var inheritedRulesets = new JsonArray();

        var listResult = await client.TryGetPagesAsync($"repos/{fullName}/rulesets?includes_parents=true&per_page=100");
        if (!listResult.Succeeded)
        {
            recordIssue($"rulesets: HTTP {listResult.HttpStatus} ({listResult.Error})");
            return (repoRulesets, inheritedRulesets);
        }

        var hydratedTasks = listResult.Value!.Select(async summary =>
        {
            var id = ProtectRules.Long(summary["id"]);
            var sourceType = ProtectRules.Text(summary["source_type"]) ?? "Repository";
            var isInherited = !sourceType.Equals("Repository", StringComparison.OrdinalIgnoreCase);

            JsonObject hydrated = summary;
            if (id is { } rulesetId)
            {
                var detail = await boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/rulesets/{rulesetId}"));
                if (detail.Succeeded && detail.Value is JsonObject detailObj)
                {
                    hydrated = detailObj;
                }
                else
                {
                    hydrated = (JsonObject)summary.DeepClone();
                    hydrated["details_accessible"] = false;
                    recordIssue($"ruleset/{rulesetId} ({ProtectRules.Text(summary["name"])}): HTTP {detail.HttpStatus}");
                }
            }

            return (IsInherited: isInherited, Normalized: ExtractRuleset(hydrated));
        }).ToArray();

        foreach (var item in await Task.WhenAll(hydratedTasks))
        {
            if (item.IsInherited)
            {
                inheritedRulesets.Add(item.Normalized);
            }
            else
            {
                repoRulesets.Add(item.Normalized);
            }
        }

        return (repoRulesets, inheritedRulesets);
    }

    private static JsonObject ExtractRuleset(JsonObject raw) => new()
    {
        ["id"] = ProtectRules.Long(raw["id"]),
        ["name"] = ProtectRules.Text(raw["name"]),
        ["target"] = ProtectRules.Text(raw["target"]),
        ["source_type"] = ProtectRules.Text(raw["source_type"]) ?? "Repository",
        ["source"] = ProtectRules.Text(raw["source"]),
        ["enforcement"] = ProtectRules.Text(raw["enforcement"]),
        ["current_user_can_bypass"] = ProtectRules.Text(raw["current_user_can_bypass"]),
        ["details_accessible"] = raw["details_accessible"] is null || ProtectRules.Flag(raw["details_accessible"]),
        ["conditions"] = raw["conditions"]?.DeepClone() ?? new JsonObject(),
        ["rules"] = raw["rules"]?.DeepClone() ?? new JsonArray(),
        ["bypass_actors"] = raw["bypass_actors"]?.DeepClone() ?? new JsonArray(),
    };

    private async Task<JsonArray> DiscoverEffectiveBranchRulesAsync(string fullName, string defaultBranch, Action<string> recordIssue)
    {
        var encodedBranch = Uri.EscapeDataString(defaultBranch);
        var result = await client.TryGetJsonAsync($"repos/{fullName}/rules/branches/{encodedBranch}");
        if (!result.Succeeded)
        {
            if (result.HttpStatus != 404)
            {
                recordIssue($"rules/branches/{defaultBranch}: HTTP {result.HttpStatus} ({result.Error})");
            }

            return [];
        }

        return result.Value is JsonArray array ? (JsonArray)array.DeepClone() : [];
    }

    private async Task<JsonObject?> DiscoverLegacyBranchProtectionAsync(string fullName, string defaultBranch, Action<string> recordIssue)
    {
        var encodedBranch = Uri.EscapeDataString(defaultBranch);
        var result = await client.TryGetJsonAsync($"repos/{fullName}/branches/{encodedBranch}/protection");
        if (!result.Succeeded)
        {
            if (result.HttpStatus != 404)
            {
                recordIssue($"branches/{defaultBranch}/protection: HTTP {result.HttpStatus} ({result.Error})");
            }

            return null;
        }

        if (result.Value is not JsonObject raw)
        {
            return null;
        }

        return new JsonObject
        {
            ["present"] = true,
            ["enforce_admins"] = ProtectRules.Flag(raw["enforce_admins"]?["enabled"]),
            ["required_linear_history"] = ProtectRules.Flag(raw["required_linear_history"]?["enabled"]),
            ["allow_force_pushes"] = ProtectRules.Flag(raw["allow_force_pushes"]?["enabled"]),
            ["allow_deletions"] = ProtectRules.Flag(raw["allow_deletions"]?["enabled"]),
            ["required_pull_request_reviews"] = raw["required_pull_request_reviews"]?.DeepClone(),
            ["required_status_checks"] = raw["required_status_checks"]?.DeepClone(),
        };
    }

    private async Task<JsonArray> DiscoverEnvironmentsAsync(
        string fullName,
        Action<string> recordIssue,
        Func<Func<Task<ApiResult<JsonNode>>>, Task<ApiResult<JsonNode>>> boundedJson)
    {
        var environments = new JsonArray();
        // Every page is read: an environment on a later page treated as missing would be recreated with default protection.
        var listResult = await boundedJson(() => client.TryGetPagedItemsAsync($"repos/{fullName}/environments?per_page=100", "environments"));
        if (!listResult.Succeeded)
        {
            if (listResult.HttpStatus != 404)
            {
                recordIssue($"environments: HTTP {listResult.HttpStatus} ({listResult.Error})");
            }

            return environments;
        }

        var items = (listResult.Value as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var tasks = items.Select(async item =>
        {
            var name = ProtectRules.Text(item["name"]);
            if (string.IsNullOrWhiteSpace(name)) return (JsonObject?)null;

            var protectionRules = item["protection_rules"] as JsonArray ?? [];
            int? waitTimer = null;
            bool? preventSelfReview = null;
            var reviewers = new JsonArray();
            var otherRuleTypes = new JsonArray();

            foreach (var rule in protectionRules.OfType<JsonObject>())
            {
                var ruleType = ProtectRules.Text(rule["type"]);
                if (ruleType == "wait_timer")
                {
                    waitTimer = ProtectRules.Int(rule["wait_timer"]);
                }
                else if (ruleType == "required_reviewers")
                {
                    preventSelfReview = ProtectRules.OptionalFlag(rule["prevent_self_review"]);
                    foreach (var reviewer in (rule["reviewers"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var rType = ProtectRules.Text(reviewer["type"]);
                        var entity = reviewer["reviewer"] as JsonObject;
                        reviewers.Add(new JsonObject
                        {
                            ["type"] = rType,
                            ["id"] = ProtectRules.Long(entity?["id"]),
                            ["login"] = ProtectRules.Text(entity?["login"]) ?? ProtectRules.Text(entity?["slug"]),
                        });
                    }
                }
                else if (ruleType is not null and not "branch_policy")
                {
                    otherRuleTypes.Add(ruleType);
                }
            }

            var deploymentPolicy = item["deployment_branch_policy"] as JsonObject;
            var customPolicies = new JsonArray();
            if (deploymentPolicy is not null && ProtectRules.Flag(deploymentPolicy["custom_branch_policies"]))
            {
                var encodedName = Uri.EscapeDataString(name);
                var policyResult = await boundedJson(() => client.TryGetPagedItemsAsync($"repos/{fullName}/environments/{encodedName}/deployment-branch-policies?per_page=100", "branch_policies"));
                if (policyResult.Succeeded && policyResult.Value is JsonArray policyItems)
                {
                    foreach (var bp in policyItems.OfType<JsonObject>())
                    {
                        customPolicies.Add(new JsonObject
                        {
                            ["id"] = ProtectRules.Long(bp["id"]),
                            ["name"] = ProtectRules.Text(bp["name"]),
                            ["type"] = ProtectRules.Text(bp["type"]) ?? "branch",
                        });
                    }
                }
                else
                {
                    recordIssue($"environments/{name}/deployment-branch-policies: HTTP {policyResult.HttpStatus}");
                }
            }

            return new JsonObject
            {
                ["name"] = name,
                ["can_admins_bypass"] = ProtectRules.OptionalFlag(item["can_admins_bypass"]),
                ["wait_timer"] = waitTimer,
                ["prevent_self_review"] = preventSelfReview,
                ["reviewers"] = reviewers,
                ["other_protection_rule_types"] = otherRuleTypes,
                ["deployment_branch_policy"] = deploymentPolicy is null
                    ? null
                    : new JsonObject
                    {
                        ["protected_branches"] = ProtectRules.Flag(deploymentPolicy["protected_branches"]),
                        ["custom_branch_policies"] = ProtectRules.Flag(deploymentPolicy["custom_branch_policies"]),
                    },
                ["custom_branch_policies"] = customPolicies,
            };
        }).ToArray();

        foreach (var env in await Task.WhenAll(tasks))
        {
            if (env is not null) environments.Add(env);
        }

        return environments;
    }

    private async Task<(JsonObject? ActionsPermissions, JsonObject? WorkflowPermissions)> DiscoverActionsPermissionsAsync(
        string fullName,
        Action<string> recordIssue,
        Func<Func<Task<ApiResult<JsonNode>>>, Task<ApiResult<JsonNode>>> boundedJson)
    {
        var permTask = boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/actions/permissions"));
        var wfTask = boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/actions/permissions/workflow"));
        await Task.WhenAll(permTask, wfTask);

        JsonObject? actionsPermissions = null;
        var permResult = await permTask;
        if (permResult.Succeeded && permResult.Value is JsonObject permObj)
        {
            actionsPermissions = new JsonObject
            {
                ["enabled"] = ProtectRules.OptionalFlag(permObj["enabled"]),
                ["allowed_actions"] = ProtectRules.Text(permObj["allowed_actions"]),
                ["sha_pinning_required"] = ProtectRules.OptionalFlag(permObj["sha_pinning_required"]),
            };
        }
        else
        {
            recordIssue($"actions/permissions: HTTP {permResult.HttpStatus} ({permResult.Error})");
        }

        JsonObject? workflowPermissions = null;
        var wfResult = await wfTask;
        if (wfResult.Succeeded && wfResult.Value is JsonObject wfObj)
        {
            workflowPermissions = new JsonObject
            {
                ["default_workflow_permissions"] = ProtectRules.Text(wfObj["default_workflow_permissions"]),
                ["can_approve_pull_request_reviews"] = ProtectRules.OptionalFlag(wfObj["can_approve_pull_request_reviews"]),
            };
        }
        else
        {
            recordIssue($"actions/permissions/workflow: HTTP {wfResult.HttpStatus} ({wfResult.Error})");
        }

        return (actionsPermissions, workflowPermissions);
    }

    private async Task<JsonArray> DiscoverCollaboratorsAsync(string fullName, Action<string> recordIssue)
    {
        var collaborators = new JsonArray();
        var result = await client.TryGetPagesAsync($"repos/{fullName}/collaborators?per_page=100");
        if (!result.Succeeded)
        {
            recordIssue($"collaborators: HTTP {result.HttpStatus} ({result.Error})");
            return collaborators;
        }

        foreach (var item in result.Value!)
        {
            var perms = item["permissions"] as JsonObject;
            collaborators.Add(new JsonObject
            {
                ["id"] = ProtectRules.Long(item["id"]),
                ["login"] = ProtectRules.Text(item["login"]),
                ["role_name"] = ProtectRules.Text(item["role_name"]),
                ["admin"] = ProtectRules.Flag(perms?["admin"]),
                ["push"] = ProtectRules.Flag(perms?["push"]),
            });
        }

        return collaborators;
    }

    private async Task<JsonArray> DiscoverObservedChecksAsync(
        string fullName,
        string defaultBranch,
        Func<Func<Task<ApiResult<JsonNode>>>, Task<ApiResult<JsonNode>>> boundedJson)
    {
        var seen = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var defaultTask = boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/commits/{Uri.EscapeDataString(defaultBranch)}/check-runs?per_page=100"));
        var pullsTask = boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/pulls?state=all&sort=updated&direction=desc&per_page=3"));
        await Task.WhenAll(defaultTask, pullsTask);

        CollectChecksFromResult(await defaultTask, seen);
        var pulls = await pullsTask;
        if (pulls.Succeeded && pulls.Value is JsonArray pullList)
        {
            var prCheckTasks = pullList.OfType<JsonObject>()
                .Select(pr => ProtectRules.Text(pr["head"]?["sha"]))
                .Where(sha => !string.IsNullOrWhiteSpace(sha))
                .Distinct(StringComparer.Ordinal)
                .Select(sha => boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/commits/{sha}/check-runs?per_page=100")))
                .ToArray();
            foreach (var prResult in await Task.WhenAll(prCheckTasks))
            {
                CollectChecksFromResult(prResult, seen);
            }
        }

        return ProtectRules.Array(seen.Values
            .OrderBy(c => ProtectRules.Text(c["context"]) ?? string.Empty, StringComparer.Ordinal));
    }

    private static void CollectChecksFromResult(ApiResult<JsonNode> result, Dictionary<string, JsonObject> seen)
    {
        if (!result.Succeeded || result.Value is not JsonObject obj)
        {
            return;
        }

        foreach (var run in (obj["check_runs"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = ProtectRules.Text(run["name"]);
            if (string.IsNullOrWhiteSpace(name)) continue;
            var appId = ProtectRules.Long(run["app"]?["id"]);
            var appSlug = ProtectRules.Text(run["app"]?["slug"]);
            var key = $"{name}|{appId}";
            if (!seen.ContainsKey(key))
            {
                seen[key] = new JsonObject
                {
                    ["context"] = name,
                    ["integration_id"] = appId,
                    ["app_slug"] = appSlug,
                };
            }
        }
    }

    private async Task<JsonObject> DiscoverRemoteWorkflowsAsync(
        string fullName,
        string defaultBranch,
        Func<Func<Task<ApiResult<JsonNode>>>, Task<ApiResult<JsonNode>>> boundedJson)
    {
        var dirResult = await boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/contents/.github/workflows?ref={Uri.EscapeDataString(defaultBranch)}"));
        if (!dirResult.Succeeded || dirResult.Value is not JsonArray entries)
        {
            return ProtectWorkflowInspector.EmptyEvidence();
        }

        var fileTasks = entries.OfType<JsonObject>()
            .Select(entry => (Name: ProtectRules.Text(entry["name"]), Path: ProtectRules.Text(entry["path"])))
            .Where(item => !string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.Path) && Path.GetExtension(item.Name) is ".yml" or ".yaml")
            .Select(async item =>
            {
                var fileResult = await boundedJson(() => client.TryGetJsonAsync($"repos/{fullName}/contents/{item.Path}?ref={Uri.EscapeDataString(defaultBranch)}"));
                if (!fileResult.Succeeded || fileResult.Value is not JsonObject fileObj) return ((string, string)?)null;
                var encoded = ProtectRules.Text(fileObj["content"]);
                if (string.IsNullOrWhiteSpace(encoded)) return null;
                try
                {
                    var bytes = Convert.FromBase64String(encoded.Replace("\n", string.Empty, StringComparison.Ordinal).Replace("\r", string.Empty, StringComparison.Ordinal));
                    return (item.Name!, ProtectRules.Utf8.GetString(bytes));
                }
                catch (FormatException)
                {
                    return null;
                }
            })
            .ToArray();

        var files = (await Task.WhenAll(fileTasks)).Where(f => f.HasValue).Select(f => f!.Value).ToArray();
        return ProtectWorkflowInspector.InspectFiles(files, defaultBranch);
    }
}
