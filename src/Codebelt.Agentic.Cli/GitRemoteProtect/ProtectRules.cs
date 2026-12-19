using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// Deterministic serialization, canonical hashing, approval binding, and snapshot comparison rules for
/// <c>git-remote-protect</c>. Nothing here starts a process or touches the network.
/// </summary>
internal static class ProtectRules
{
    public const string SnapshotSchema = "codebeltnet/git-remote-protect/snapshot/1";
    public const string PolicySchema = "codebeltnet/git-remote-protect/policy/1";
    public const string AssessmentSchema = "codebeltnet/git-remote-protect/assessment/1";
    public const string PlanSchema = "codebeltnet/git-remote-protect/plan/1";
    public const string ExportSchema = "codebeltnet/git-remote-protect/export/1";
    public const string ApplyResultSchema = "codebeltnet/git-remote-protect/apply-result/1";
    public const string VerifyResultSchema = "codebeltnet/git-remote-protect/verify-result/1";

    public const string ApprovalPlaceholder = "{{APPROVAL_ID}}";
    public const long GitHubActionsIntegrationId = 15368;
    public const long RepositoryAdminRoleId = 5;

    private static readonly string[] PlanIntentFields =
    [
        "schema",
        "repository",
        "snapshot_key",
        "snapshot_file",
        "snapshot_hash",
        "assessment_file",
        "assessment_hash",
        "policy_file",
        "policy_hash",
        "preview_file",
        "recovery_file",
        "allow_weaken",
        "operations",
        "review_hash",
    ];

    public static readonly UTF8Encoding Utf8 = new(false);

    public static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true };

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string HashText(string text) => Hash(Utf8.GetBytes(text));

    public static string HashFile(string path) => Hash(File.ReadAllBytes(path));

    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public static bool IsAlias(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"\Av(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*))?\z", System.Text.RegularExpressions.RegexOptions.None, RegexTimeout);

    public static bool IsExactVersion(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, @"\Av[0-9]+\.[0-9]+\.[0-9]+([-+].+)?\z", System.Text.RegularExpressions.RegexOptions.None, RegexTimeout);

    /// <summary>
    /// Whether every ref that <paramref name="candidate"/> matches is also matched by <paramref name="pattern"/>, under the
    /// fnmatch model used for refs: <c>*</c> never crosses <c>/</c>, <c>**</c> does. When containment cannot be
    /// established the answer is <see langword="false"/>, so uncertain coverage is never assumed.
    /// </summary>
    public static bool PatternCovers(string pattern, string candidate)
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
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(candidate, regex, System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Removes distinct patterns that are already fully covered by a broader pattern in the same set
    /// (for example, drops <c>v*-*</c> when <c>v*</c> is also present).
    /// </summary>
    public static string[] PruneRedundantPatterns(IEnumerable<string> patterns)
    {
        var distinct = patterns
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return [.. distinct.Where(candidate => !distinct.Any(other =>
            !string.Equals(other, candidate, StringComparison.Ordinal) && PatternCovers(other, candidate)))];
    }

    public static bool? OptionalFlag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public static long? Long(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<int>(out var i)) return i;
        return null;
    }

    public static int? Int(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        return null;
    }

    public static bool SameJson(JsonNode? left, JsonNode? right) => Canonical(left) == Canonical(right);

    public static string Canonical(JsonNode? node) => Canonicalize(node)?.ToJsonString(Compact) ?? "null";

    public static JsonNode? Canonicalize(JsonNode? node) => node switch
    {
        null => null,
        JsonObject value => new JsonObject(value
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Canonicalize(pair.Value)))),
        JsonArray value => new JsonArray([.. value.Select(Canonicalize)]),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(text),
        JsonValue value when value.TryGetValue<bool>(out var flag) => JsonValue.Create(flag),
        JsonValue value when value.TryGetValue<long>(out var number) => JsonValue.Create(number),
        JsonValue value when value.TryGetValue<int>(out var number) => JsonValue.Create((long)number),
        _ => node.DeepClone(),
    };

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    public static JsonArray Array(IEnumerable<JsonNode?> items) => new([.. items]);

    public static JsonArray StringArray(IEnumerable<string> items) => new([.. items.Select(s => (JsonNode)JsonValue.Create(s))]);

    /// <summary>Only the generated third line and the final line are approval slots. Body content is never modified.</summary>
    public static string SetApprovalSlots(string preview, string expectedId, string replacementId)
    {
        var lines = preview.Split('\n');
        if (lines.Length < 4 || lines[2] != $"Approval ID: {expectedId}" || lines[^1] != $"To approve this exact preview, reply: approve {expectedId}")
        {
            throw new InvalidOperationException("Prepared preview approval-ID slots are invalid.");
        }

        lines[2] = $"Approval ID: {replacementId}";
        lines[^1] = $"To approve this exact preview, reply: approve {replacementId}";
        return string.Join('\n', lines);
    }

    public static string GetApprovalId(JsonObject plan)
    {
        var intent = new JsonObject();
        foreach (var field in PlanIntentFields)
        {
            intent[field] = Canonicalize(plan[field]);
        }

        return "APR-" + Hash(Utf8.GetBytes(Canonical(intent)))[..12];
    }

    /// <summary>
    /// Computes a deterministic fingerprint of the material remote governance state in a snapshot.
    /// Volatile timestamps and URLs are excluded so an unchanged remote state produces the same key.
    /// </summary>
    public static string GetSnapshotKey(JsonObject snapshot)
    {
        var key = new JsonObject
        {
            ["repository"] = NormalizeRepository(snapshot["repository"] as JsonObject),
            ["viewer"] = NormalizeViewer(snapshot["viewer"] as JsonObject),
            ["rulesets"] = NormalizeRulesets(snapshot["rulesets"] as JsonArray),
            ["inherited_rulesets"] = NormalizeRulesets(snapshot["inherited_rulesets"] as JsonArray),
            ["legacy_branch_protection"] = Canonicalize(snapshot["legacy_branch_protection"]),
            ["environments"] = NormalizeEnvironments(snapshot["environments"] as JsonArray),
            ["actions_permissions"] = Canonicalize(snapshot["actions_permissions"]),
            ["immutable_releases"] = Canonicalize(snapshot["immutable_releases"]),
            ["release_tags"] = Canonicalize(snapshot["release_tags"]),
            ["actions_workflow_permissions"] = Canonicalize(snapshot["actions_workflow_permissions"]),
            ["access_issues"] = NormalizeStrings(snapshot["access_issues"] as JsonArray),
        };
        return Hash(Utf8.GetBytes(Canonical(key)));
    }

    public static string GetSnapshotDriftSummary(JsonObject approved, JsonObject current)
    {
        var lines = new List<string>
        {
            $"Approved snapshot key: {GetSnapshotKey(approved)}",
            $"Current snapshot key:  {GetSnapshotKey(current)}",
        };

        CompareSection("repository", NormalizeRepository(approved["repository"] as JsonObject), NormalizeRepository(current["repository"] as JsonObject));
        CompareSection("viewer", NormalizeViewer(approved["viewer"] as JsonObject), NormalizeViewer(current["viewer"] as JsonObject));
        CompareSection("rulesets", NormalizeRulesets(approved["rulesets"] as JsonArray), NormalizeRulesets(current["rulesets"] as JsonArray));
        CompareSection("inherited_rulesets", NormalizeRulesets(approved["inherited_rulesets"] as JsonArray), NormalizeRulesets(current["inherited_rulesets"] as JsonArray));
        CompareSection("legacy_branch_protection", Canonicalize(approved["legacy_branch_protection"]), Canonicalize(current["legacy_branch_protection"]));
        CompareSection("environments", NormalizeEnvironments(approved["environments"] as JsonArray), NormalizeEnvironments(current["environments"] as JsonArray));
        CompareSection("actions_permissions", Canonicalize(approved["actions_permissions"]), Canonicalize(current["actions_permissions"]));
        CompareSection("immutable_releases", Canonicalize(approved["immutable_releases"]), Canonicalize(current["immutable_releases"]));
        CompareSection("release_tags", Canonicalize(approved["release_tags"]), Canonicalize(current["release_tags"]));
        CompareSection("actions_workflow_permissions", Canonicalize(approved["actions_workflow_permissions"]), Canonicalize(current["actions_workflow_permissions"]));
        CompareSection("access_issues", NormalizeStrings(approved["access_issues"] as JsonArray), NormalizeStrings(current["access_issues"] as JsonArray));

        return string.Join('\n', lines);

        void CompareSection(string name, JsonNode? left, JsonNode? right)
        {
            if (!SameJson(left, right))
            {
                lines.Add($"- {name} changed since planning.");
            }
        }
    }

    public static JsonObject NormalizeRulesetForComparison(JsonObject ruleset)
    {
        var rules = Array(
            (ruleset["rules"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select(NormalizeRule)
                .OrderBy(r => Text(r["type"]) ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(r => Canonical(r["parameters"]), StringComparer.Ordinal));

        var bypassActors = Array(
            (ruleset["bypass_actors"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select(actor => new JsonObject
                {
                    ["actor_id"] = Long(actor["actor_id"]),
                    ["actor_type"] = Text(actor["actor_type"]),
                    ["bypass_mode"] = Text(actor["bypass_mode"]),
                })
                .OrderBy(a => Text(a["actor_type"]) ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(a => Long(a["actor_id"]) ?? -1)
                .ThenBy(a => Text(a["bypass_mode"]) ?? string.Empty, StringComparer.Ordinal));

        return new JsonObject
        {
            ["id"] = Long(ruleset["id"]),
            ["name"] = Text(ruleset["name"]),
            ["target"] = Text(ruleset["target"]),
            ["source_type"] = Text(ruleset["source_type"]),
            ["source"] = Text(ruleset["source"]),
            ["enforcement"] = Text(ruleset["enforcement"]),
            ["conditions"] = NormalizeConditions(ruleset["conditions"] as JsonObject),
            ["rules"] = rules,
            ["bypass_actors"] = bypassActors,
        };
    }

    public static JsonObject NormalizeConditions(JsonObject? conditions)
    {
        var refName = conditions?["ref_name"] as JsonObject;
        var include = NormalizeStrings(refName?["include"] as JsonArray);
        var exclude = NormalizeStrings(refName?["exclude"] as JsonArray);
        return new JsonObject
        {
            ["ref_name"] = new JsonObject
            {
                ["include"] = include,
                ["exclude"] = exclude,
            },
        };
    }

    public static JsonObject NormalizeRule(JsonObject rule)
    {
        var result = new JsonObject { ["type"] = Text(rule["type"]) };
        if (rule["parameters"] is JsonObject parameters)
        {
            var normalizedParams = (JsonObject)Canonicalize(parameters)!;
            if (normalizedParams["required_status_checks"] is JsonArray checks)
            {
                normalizedParams["required_status_checks"] = Array(
                    checks.OfType<JsonObject>()
                        .Select(c => new JsonObject
                        {
                            ["context"] = Text(c["context"]),
                            ["integration_id"] = Long(c["integration_id"]),
                        })
                        .OrderBy(c => Text(c["context"]) ?? string.Empty, StringComparer.Ordinal)
                        .ThenBy(c => Long(c["integration_id"]) ?? -1));
            }

            if (normalizedParams["allowed_merge_methods"] is JsonArray methods)
            {
                normalizedParams["allowed_merge_methods"] = NormalizeStrings(methods);
            }

            result["parameters"] = normalizedParams;
        }

        return result;
    }

    /// <summary>
    /// The rule that an update actually writes: existing parameters, overlaid with every parameter the policy states.
    /// Planning writes it and assessment validates it, so safety checks always see the settings that take effect.
    /// </summary>
    public static JsonObject MergeRule(string ruleType, JsonObject desiredRule, JsonObject? existingRule)
    {
        if (desiredRule["parameters"] is not JsonObject desiredParams)
        {
            // A rule listed without parameters asks only for the rule's presence. Keep the existing parameters, which the
            // assessment also treats as unchanged, so a PUT never resets them to GitHub defaults unseen.
            return existingRule?["parameters"] is JsonObject keptParams
                ? new JsonObject { ["type"] = ruleType, ["parameters"] = keptParams.DeepClone() }
                : new JsonObject { ["type"] = ruleType };
        }

        // Preserve any unrelated existing parameters (e.g. GitHub-managed fields like dismissal_restriction or required_reviewers).
        var mergedParams = existingRule?["parameters"] is JsonObject existingParams
            ? (JsonObject)existingParams.DeepClone()
            : new JsonObject();
        foreach (var (key, value) in desiredParams)
        {
            mergedParams[key] = value?.DeepClone();
        }

        return new JsonObject
        {
            ["type"] = ruleType,
            ["parameters"] = mergedParams,
        };
    }

    public static JsonArray NormalizeStrings(JsonArray? values) =>
        StringArray((values ?? [])
            .Select(Text)
            .Where(s => s is not null)
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));

    private static JsonObject NormalizeRepository(JsonObject? repo) =>
        repo is null
            ? []
            : new JsonObject
            {
                ["full_name"] = Text(repo["full_name"]),
                ["default_branch"] = Text(repo["default_branch"]),
                ["visibility"] = Text(repo["visibility"]),
                ["permissions"] = Canonicalize(repo["permissions"]),
                // Merge settings feed the merge-method lockout check, so a change after planning must invalidate approval.
                ["allow_merge_commit"] = OptionalFlag(repo["allow_merge_commit"]),
                ["allow_squash_merge"] = OptionalFlag(repo["allow_squash_merge"]),
                ["allow_rebase_merge"] = OptionalFlag(repo["allow_rebase_merge"]),
            };

    private static JsonObject NormalizeViewer(JsonObject? viewer) =>
        viewer is null
            ? []
            : new JsonObject
            {
                ["login"] = Text(viewer["login"]),
                ["id"] = Long(viewer["id"]),
            };

    private static JsonArray NormalizeRulesets(JsonArray? rulesets) =>
        Array((rulesets ?? [])
            .OfType<JsonObject>()
            .Select(NormalizeRulesetForComparison)
            .OrderBy(r => Text(r["source_type"]) ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(r => Text(r["target"]) ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(r => Text(r["name"]) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => Long(r["id"]) ?? -1));

    private static JsonArray NormalizeEnvironments(JsonArray? environments) =>
        Array((environments ?? [])
            .OfType<JsonObject>()
            .Select(env => new JsonObject
            {
                ["name"] = Text(env["name"]),
                ["can_admins_bypass"] = OptionalFlag(env["can_admins_bypass"]),
                ["wait_timer"] = Int(env["wait_timer"]),
                ["prevent_self_review"] = OptionalFlag(env["prevent_self_review"]),
                ["reviewers"] = Array(
                    (env["reviewers"] as JsonArray ?? [])
                        .OfType<JsonObject>()
                        .Select(r => new JsonObject
                        {
                            ["type"] = Text(r["type"]),
                            ["id"] = Long(r["id"]),
                            ["login"] = Text(r["login"]),
                        })
                        .OrderBy(r => Text(r["type"]) ?? string.Empty, StringComparer.Ordinal)
                        .ThenBy(r => Long(r["id"]) ?? -1)),
                ["deployment_branch_policy"] = Canonicalize(env["deployment_branch_policy"]),
                ["custom_branch_policies"] = Array(
                    (env["custom_branch_policies"] as JsonArray ?? [])
                        .OfType<JsonObject>()
                        .Select(p => new JsonObject
                        {
                            ["name"] = Text(p["name"]),
                            ["type"] = Text(p["type"]),
                        })
                        .OrderBy(p => Text(p["type"]) ?? string.Empty, StringComparer.Ordinal)
                        .ThenBy(p => Text(p["name"]) ?? string.Empty, StringComparer.Ordinal)),
            })
            .OrderBy(e => Text(e["name"]) ?? string.Empty, StringComparer.OrdinalIgnoreCase));
}
