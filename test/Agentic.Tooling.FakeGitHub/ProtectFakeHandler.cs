using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
/// Stateful fake GitHub REST handler for <c>git-remote-protect</c> black-box CLI tests.
/// Active only when <c>PROTECT_TEST_STATE</c> is set in the environment.
/// </summary>
internal static class ProtectFakeHandler
{
    public static async Task<int> RunAsync(string stateDir, string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            var output = await HandleAsync(stateDir, args);
            if (output.Length > 0)
            {
                Console.Out.WriteLine(output);
            }

            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static async Task<string> HandleAsync(string stateDir, string[] args)
    {
        bool Has(string marker) => File.Exists(Path.Combine(stateDir, marker));
        void Log(string entry) => File.AppendAllText(Path.Combine(stateDir, "writes.log"), entry + "\n");

        if (args.Length == 0) throw new InvalidOperationException("Missing gh command.");

        if (args[0] == "auth")
        {
            if (Has("slow"))
            {
                await File.WriteAllTextAsync(Path.Combine(stateDir, "slow-pid"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                await Task.Delay(TimeSpan.FromMinutes(5));
            }

            return Has("no-auth") ? throw new InvalidOperationException("Not logged in; run gh auth login") : "Logged in";
        }

        if (args[0] != "api")
        {
            throw new InvalidOperationException($"Unexpected gh command: {string.Join(' ', args)}");
        }

        var method = "GET";
        var paginateSlurp = false;
        var readStdin = false;
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--method" && i + 1 < args.Length) method = args[++i].ToUpperInvariant();
            else if (args[i] == "--slurp") paginateSlurp = true;
            else if (args[i] == "--input" && i + 1 < args.Length && args[i + 1] == "-")
            {
                readStdin = true;
                i++;
            }
        }

        var endpoint = args[^1];
        JsonObject? body = null;
        if (readStdin)
        {
            var stdinText = await Console.In.ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(stdinText))
            {
                body = JsonNode.Parse(stdinText) as JsonObject;
            }
        }

        var statePath = Path.Combine(stateDir, "github.json");
        var state = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        void Save() => File.WriteAllText(statePath, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        if (method != "GET")
        {
            var writeIndex = File.Exists(Path.Combine(stateDir, "writes.log"))
                ? File.ReadAllLines(Path.Combine(stateDir, "writes.log")).Length + 1
                : 1;
            var failOnPath = Path.Combine(stateDir, "fail-on-write");
            if (File.Exists(failOnPath) && int.TryParse(File.ReadAllText(failOnPath).Trim(), out var targetFail) && writeIndex == targetFail)
            {
                Log($"FAIL:{method} {endpoint}");
                throw new InvalidOperationException($"gh: Simulated transient failure on write #{writeIndex} ({method} {endpoint}) (HTTP 500)");
            }

            Log($"{method} {endpoint}");
        }

        var fullName = (string)state["repository"]!["full_name"]!;
        var repoPrefix = $"repos/{fullName}";

        // GET user
        if (method == "GET" && endpoint == "user")
        {
            if (Has("slow"))
            {
                await File.WriteAllTextAsync(Path.Combine(stateDir, "slow-pid"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                await Task.Delay(TimeSpan.FromMinutes(5));
            }

            if (Has("no-auth") || (Has("no-auth-after-write") && File.Exists(Path.Combine(stateDir, "writes.log"))))
            {
                throw new InvalidOperationException("Not logged in; run gh auth login");
            }

            return state["viewer"]!.ToJsonString();
        }

        // GET repo metadata
        if (method == "GET" && endpoint.Equals(repoPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return state["repository"]!.ToJsonString();
        }

        // GET collaborators
        if (method == "GET" && endpoint.StartsWith($"{repoPrefix}/collaborators", StringComparison.OrdinalIgnoreCase))
        {
            if (Has("deny-collaborators")) throw new InvalidOperationException("gh: Forbidden (HTTP 403)");
            var list = state["collaborators"]?.DeepClone() ?? new JsonArray();
            return paginateSlurp ? new JsonArray(list).ToJsonString() : list.ToJsonString();
        }

        // GET rulesets list
        if (method == "GET" && endpoint.StartsWith($"{repoPrefix}/rulesets?", StringComparison.OrdinalIgnoreCase))
        {
            if (Has("deny-rulesets")) throw new InvalidOperationException("gh: Resource not accessible by integration (HTTP 403)");
            var all = new JsonArray();
            foreach (var r in (state["rulesets"] as JsonArray ?? []).Concat(state["inherited_rulesets"] as JsonArray ?? []).OfType<JsonObject>())
            {
                all.Add(new JsonObject
                {
                    ["id"] = r["id"]?.DeepClone(),
                    ["name"] = r["name"]?.DeepClone(),
                    ["target"] = r["target"]?.DeepClone(),
                    ["source_type"] = r["source_type"]?.DeepClone() ?? "Repository",
                    ["source"] = r["source"]?.DeepClone() ?? fullName,
                    ["enforcement"] = r["enforcement"]?.DeepClone() ?? "active",
                });
            }

            return paginateSlurp ? new JsonArray(all).ToJsonString() : all.ToJsonString();
        }

        // GET/PUT ruleset by id
        var rulesetIdMatch = Regex.Match(endpoint, $@"^{Regex.Escape(repoPrefix)}/rulesets/(\d+)$", RegexOptions.IgnoreCase);
        if (rulesetIdMatch.Success)
        {
            var id = long.Parse(rulesetIdMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var repoRulesets = state["rulesets"] as JsonArray ?? [];
            var inherited = state["inherited_rulesets"] as JsonArray ?? [];

            if (method == "GET")
            {
                var found = repoRulesets.OfType<JsonObject>().FirstOrDefault(r => r["id"]!.GetValue<long>() == id);
                if (found is not null) return found.ToJsonString();

                var foundInherited = inherited.OfType<JsonObject>().FirstOrDefault(r => r["id"]!.GetValue<long>() == id);
                if (foundInherited is not null)
                {
                    if (Has("deny-inherited-detail")) throw new InvalidOperationException("gh: Forbidden (HTTP 403)");
                    return foundInherited.ToJsonString();
                }

                throw new InvalidOperationException("gh: Not Found (HTTP 404)");
            }

            if (method == "PUT")
            {
                var existing = repoRulesets.OfType<JsonObject>().FirstOrDefault(r => r["id"]!.GetValue<long>() == id)
                    ?? throw new InvalidOperationException("gh: Not Found or cannot modify inherited ruleset (HTTP 404)");
                existing["name"] = body!["name"]?.DeepClone();
                existing["target"] = body["target"]?.DeepClone();
                existing["enforcement"] = body["enforcement"]?.DeepClone();
                existing["conditions"] = body["conditions"]?.DeepClone();
                existing["rules"] = body["rules"]?.DeepClone();
                existing["bypass_actors"] = body["bypass_actors"]?.DeepClone();
                Save();
                return existing.ToJsonString();
            }
        }

        // POST create ruleset
        if (method == "POST" && endpoint.Equals($"{repoPrefix}/rulesets", StringComparison.OrdinalIgnoreCase))
        {
            var repoRulesets = state["rulesets"] as JsonArray ?? [];
            state["rulesets"] = repoRulesets;
            var nextId = repoRulesets.OfType<JsonObject>().Select(r => r["id"]!.GetValue<long>()).DefaultIfEmpty(1000).Max() + 1;
            var created = (JsonObject)body!.DeepClone();
            created["id"] = nextId;
            created["source_type"] = "Repository";
            created["source"] = fullName;
            repoRulesets.Add(created);
            Save();
            return created.ToJsonString();
        }

        // GET effective branch rules
        if (method == "GET" && endpoint.StartsWith($"{repoPrefix}/rules/branches/", StringComparison.OrdinalIgnoreCase))
        {
            return (state["effective_default_branch_rules"] ?? new JsonArray()).ToJsonString();
        }

        // GET legacy branch protection
        if (method == "GET" && Regex.IsMatch(endpoint, $@"^{Regex.Escape(repoPrefix)}/branches/[^/]+/protection$", RegexOptions.IgnoreCase))
        {
            var legacy = state["legacy_branch_protection"] as JsonObject;
            return legacy is null
                ? throw new InvalidOperationException("gh: Branch not protected (HTTP 404)")
                : legacy.ToJsonString();
        }

        // GET environments list
        if (method == "GET" && endpoint.StartsWith($"{repoPrefix}/environments?", StringComparison.OrdinalIgnoreCase))
        {
            if (Has("deny-environments")) throw new InvalidOperationException("gh: Forbidden (HTTP 403)");

            // Serve one environment per page so callers that read only the first page miss the rest.
            var envs = state["environments"] as JsonArray ?? [];
            var pages = envs.Count == 0
                ? [new JsonObject { ["total_count"] = 0, ["environments"] = new JsonArray() }]
                : envs.Select(env => new JsonObject { ["total_count"] = envs.Count, ["environments"] = new JsonArray(env!.DeepClone()) }).ToArray();
            return paginateSlurp ? new JsonArray([.. pages]).ToJsonString() : pages[0].ToJsonString();
        }

        // Environment custom deployment-branch-policies CRUD
        var policyDeleteMatch = Regex.Match(endpoint, $@"^{Regex.Escape(repoPrefix)}/environments/([^/]+)/deployment-branch-policies/(\d+)$", RegexOptions.IgnoreCase);
        if (policyDeleteMatch.Success && method == "DELETE")
        {
            var envName = Uri.UnescapeDataString(policyDeleteMatch.Groups[1].Value);
            var policyId = long.Parse(policyDeleteMatch.Groups[2].Value, CultureInfo.InvariantCulture);
            var policiesMap = state["environment_branch_policies"] as JsonObject ?? [];
            if (policiesMap[envName] is JsonArray list)
            {
                var item = list.OfType<JsonObject>().FirstOrDefault(p => p["id"]!.GetValue<long>() == policyId);
                if (item is not null) list.Remove(item);
                Save();
            }

            return string.Empty;
        }

        var policyListMatch = Regex.Match(endpoint, $@"^{Regex.Escape(repoPrefix)}/environments/([^/]+)/deployment-branch-policies(?:\?.*)?$", RegexOptions.IgnoreCase);
        if (policyListMatch.Success)
        {
            var envName = Uri.UnescapeDataString(policyListMatch.Groups[1].Value);
            var policiesMap = state["environment_branch_policies"] as JsonObject ?? new JsonObject();
            state["environment_branch_policies"] = policiesMap;
            var list = policiesMap[envName] as JsonArray ?? new JsonArray();
            policiesMap[envName] = list;

            if (method == "GET")
            {
                var page = new JsonObject
                {
                    ["total_count"] = list.Count,
                    ["branch_policies"] = list.DeepClone(),
                };
                return paginateSlurp ? new JsonArray(page).ToJsonString() : page.ToJsonString();
            }

            if (method == "POST")
            {
                var nextId = list.OfType<JsonObject>().Select(p => p["id"]!.GetValue<long>()).DefaultIfEmpty(5000).Max() + 1;
                var created = new JsonObject
                {
                    ["id"] = nextId,
                    ["name"] = body!["name"]?.DeepClone(),
                    ["type"] = body["type"]?.DeepClone() ?? "branch",
                };
                list.Add(created);
                Save();
                return created.ToJsonString();
            }
        }

        // PUT environment
        var envPutMatch = Regex.Match(endpoint, $@"^{Regex.Escape(repoPrefix)}/environments/([^/?]+)$", RegexOptions.IgnoreCase);
        if (envPutMatch.Success && method == "PUT")
        {
            var envName = Uri.UnescapeDataString(envPutMatch.Groups[1].Value);
            var envs = state["environments"] as JsonArray ?? new JsonArray();
            state["environments"] = envs;
            var existing = envs.OfType<JsonObject>().FirstOrDefault(e => envName.Equals((string?)e["name"], StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new JsonObject { ["name"] = envName };
                envs.Add(existing);
            }

            existing["can_admins_bypass"] = body!["can_admins_bypass"]?.DeepClone() ?? true;
            existing["deployment_branch_policy"] = body["deployment_branch_policy"]?.DeepClone();

            var protectionRules = new JsonArray();
            if (body["wait_timer"] is JsonValue wt && wt.TryGetValue<int>(out var waitMinutes) && waitMinutes > 0)
            {
                protectionRules.Add(new JsonObject { ["type"] = "wait_timer", ["wait_timer"] = waitMinutes });
            }

            var reqReviewers = body["reviewers"] as JsonArray ?? [];
            if (reqReviewers.Count > 0 || (body["prevent_self_review"] is JsonValue psr && psr.TryGetValue<bool>(out var psrFlag) && psrFlag))
            {
                var mapped = new JsonArray();
                foreach (var r in reqReviewers.OfType<JsonObject>())
                {
                    var id = r["id"]!.GetValue<long>();
                    var login = FindLogin(state, id);
                    mapped.Add(new JsonObject
                    {
                        ["type"] = r["type"]?.DeepClone(),
                        ["reviewer"] = new JsonObject { ["id"] = id, ["login"] = login },
                    });
                }

                protectionRules.Add(new JsonObject
                {
                    ["type"] = "required_reviewers",
                    ["prevent_self_review"] = body["prevent_self_review"]?.DeepClone() ?? false,
                    ["reviewers"] = mapped,
                });
            }

            if (body["deployment_branch_policy"] is JsonObject)
            {
                protectionRules.Add(new JsonObject { ["type"] = "branch_policy" });
            }

            existing["protection_rules"] = protectionRules;
            Save();
            return existing.ToJsonString();
        }

        if (endpoint.StartsWith($"{repoPrefix}/releases?", StringComparison.OrdinalIgnoreCase))
        {
            return (state["releases"] ?? new JsonArray()).ToJsonString();
        }

        if (endpoint.StartsWith($"{repoPrefix}/tags?", StringComparison.OrdinalIgnoreCase))
        {
            return (state["tags"] ?? new JsonArray()).ToJsonString();
        }

        if (endpoint == $"{repoPrefix}/immutable-releases")
        {
            if (Has("deny-immutable")) throw new InvalidOperationException("gh: Forbidden (HTTP 403)");
            if (method == "GET")
            {
                return (state["immutable_releases"] ?? new JsonObject { ["enabled"] = true, ["enforced_by_owner"] = false }).ToJsonString();
            }

            state["immutable_releases"] = new JsonObject { ["enabled"] = method == "PUT", ["enforced_by_owner"] = false };
            Save();
            return string.Empty;
        }

        // Actions permissions
        if (method == "GET" && endpoint.Equals($"{repoPrefix}/actions/permissions", StringComparison.OrdinalIgnoreCase))
        {
            if (Has("deny-actions-permissions")) throw new InvalidOperationException("gh: Forbidden (HTTP 403)");
            return (state["actions_permissions"] ?? new JsonObject { ["enabled"] = true, ["allowed_actions"] = "all", ["sha_pinning_required"] = false }).ToJsonString();
        }

        if (endpoint.Equals($"{repoPrefix}/actions/permissions/workflow", StringComparison.OrdinalIgnoreCase))
        {
            if (Has("deny-actions-permissions")) throw new InvalidOperationException("gh: Forbidden (HTTP 403)");
            if (method == "GET")
            {
                return (state["actions_workflow_permissions"] ?? new JsonObject { ["default_workflow_permissions"] = "read", ["can_approve_pull_request_reviews"] = false }).ToJsonString();
            }

            if (method == "PUT")
            {
                state["actions_workflow_permissions"] = new JsonObject
                {
                    ["default_workflow_permissions"] = body!["default_workflow_permissions"]?.DeepClone(),
                    ["can_approve_pull_request_reviews"] = body["can_approve_pull_request_reviews"]?.DeepClone(),
                };
                Save();
                return string.Empty;
            }
        }

        // Check-runs and pulls
        if (method == "GET" && endpoint.Contains("/check-runs", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject { ["check_runs"] = (state["check_runs"] ?? new JsonArray()).DeepClone() }.ToJsonString();
        }

        if (method == "GET" && endpoint.StartsWith($"{repoPrefix}/pulls?", StringComparison.OrdinalIgnoreCase))
        {
            return "[]";
        }

        // Remote workflow contents fallback
        if (method == "GET" && endpoint.StartsWith($"{repoPrefix}/contents/.github/workflows", StringComparison.OrdinalIgnoreCase))
        {
            return "[]";
        }

        throw new InvalidOperationException($"Unexpected protect API endpoint: {method} {endpoint}");
    }

    private static string FindLogin(JsonObject state, long id)
    {
        if (state["viewer"] is JsonObject viewer && viewer["id"]?.GetValue<long>() == id)
        {
            return (string?)viewer["login"] ?? $"user-{id}";
        }

        foreach (var c in (state["collaborators"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (c["id"]?.GetValue<long>() == id)
            {
                return (string?)c["login"] ?? $"user-{id}";
            }
        }

        return $"user-{id}";
    }
}
