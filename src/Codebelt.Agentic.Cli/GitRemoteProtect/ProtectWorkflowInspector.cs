using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.YamlDotNet.Formatters;
using YamlDotNet.RepresentationModel;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// Inspects GitHub Actions workflow files to discover PR status checks, release tag patterns, and environment
/// trigger bindings. Pure in-process YAML analysis; no network or child-process dependencies.
/// </summary>
internal static partial class ProtectWorkflowInspector
{
    public static JsonObject InspectDirectory(string repositoryRoot, string defaultBranch)
    {
        var directory = Path.Combine(repositoryRoot, ".github", "workflows");
        if (!Directory.Exists(directory))
        {
            return EmptyEvidence();
        }

        var files = new List<(string Name, string Content)>();
        foreach (var path in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            if (Path.GetExtension(path) is ".yml" or ".yaml")
            {
                files.Add((Path.GetFileName(path), File.ReadAllText(path, ProtectRules.Utf8)));
            }
        }

        return InspectFiles(files, defaultBranch);
    }

    public static JsonObject InspectFiles(IEnumerable<(string FileName, string Content)> files, string defaultBranch)
    {
        var workflows = new JsonArray();
        var prChecks = new List<JsonObject>();
        var tagPatterns = new HashSet<string>(StringComparer.Ordinal);
        var envRefs = new Dictionary<string, EnvUsage>(StringComparer.OrdinalIgnoreCase);
        var parseErrors = new JsonArray();

        foreach (var (fileName, content) in files.OrderBy(f => f.FileName, StringComparer.Ordinal))
        {
            try
            {
                InspectWorkflow(fileName, content, defaultBranch, workflows, prChecks, tagPatterns, envRefs);
            }
            catch (Exception exception) when (exception is YamlDotNet.Core.YamlException or InvalidOperationException)
            {
                parseErrors.Add($"{fileName}: {exception.Message}");
            }
        }

        var environments = new JsonArray();
        foreach (var usage in envRefs.Values.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase))
        {
            var refs = new JsonArray();
            foreach (var branch in usage.Branches.Order(StringComparer.Ordinal))
            {
                refs.Add(new JsonObject { ["name"] = branch, ["type"] = "branch" });
            }

            foreach (var tag in usage.Tags.Order(StringComparer.Ordinal))
            {
                refs.Add(new JsonObject { ["name"] = tag, ["type"] = "tag" });
            }

            environments.Add(new JsonObject
            {
                ["name"] = usage.Name,
                ["workflows"] = ProtectRules.StringArray(usage.Workflows.Order(StringComparer.Ordinal)),
                ["required_refs"] = refs,
                ["dynamic_ref_warning"] = usage.DynamicRefWarning,
            });
        }

        return new JsonObject
        {
            ["workflows"] = workflows,
            ["pr_check_candidates"] = ProtectRules.Array(prChecks
                .GroupBy(c => ProtectRules.Text(c["context"]) ?? string.Empty, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(c => ProtectRules.Flag(c["is_aggregate_gate"])).First())
                .OrderByDescending(c => ProtectRules.Flag(c["is_aggregate_gate"]))
                .ThenBy(c => ProtectRules.Text(c["context"]) ?? string.Empty, StringComparer.Ordinal)),
            ["release_tag_patterns"] = ProtectRules.StringArray(tagPatterns.Order(StringComparer.Ordinal)),
            ["environments"] = environments,
            ["parse_errors"] = parseErrors,
        };
    }

    public static JsonObject EmptyEvidence() => new()
    {
        ["workflows"] = new JsonArray(),
        ["pr_check_candidates"] = new JsonArray(),
        ["release_tag_patterns"] = new JsonArray(),
        ["environments"] = new JsonArray(),
        ["parse_errors"] = new JsonArray(),
    };

    private static void InspectWorkflow(
        string fileName,
        string content,
        string defaultBranch,
        JsonArray workflows,
        List<JsonObject> prChecks,
        HashSet<string> tagPatterns,
        Dictionary<string, EnvUsage> envRefs)
    {
        var stream = new YamlStream();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
        YamlFormatter.DeserializeObject(input, (_, parser) => stream.Load(parser));
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            return;
        }

        var onNode = Get(root, "on") ?? Get(root, "true"); // YAML 1.1 parsers occasionally map bare `on` to boolean true.
        var triggers = ParseTriggers(onNode, defaultBranch);
        foreach (var pattern in triggers.PositiveTagPatterns)
        {
            tagPatterns.Add(pattern);
        }

        if (triggers.ReleasePublished && tagPatterns.Count == 0)
        {
            tagPatterns.Add("v*");
        }

        var jobList = new JsonArray();
        if (Get(root, "jobs") is YamlMappingNode jobs)
        {
            foreach (var (keyNode, jobNode) in jobs.Children)
            {
                if (jobNode is not YamlMappingNode jobMap)
                {
                    continue;
                }

                var jobId = Scalar(keyNode);
                var rawName = Scalar(Get(jobMap, "name"));
                var uses = Scalar(Get(jobMap, "uses"));
                var runsOn = Get(jobMap, "runs-on");
                var condition = Scalar(Get(jobMap, "if"));
                var needs = ReadStringList(Get(jobMap, "needs"));

                // GitHub names the check run after the expanded job name, and appends matrix values for matrix jobs.
                // When either applies, the emitted name cannot be predicted statically, so no candidate is offered.
                var nameIsDynamic = rawName.Contains("${{", StringComparison.Ordinal);
                var hasMatrix = Get(Get(jobMap, "strategy"), "matrix") is not null;
                var checkContext = nameIsDynamic || hasMatrix
                    ? string.Empty
                    : string.IsNullOrWhiteSpace(rawName) ? jobId : rawName.Trim();

                var isDirectJob = runsOn is not null || string.IsNullOrWhiteSpace(uses);
                var isAggregateGate = isDirectJob && (
                    (needs.Length > 0 && condition.Contains("always()", StringComparison.OrdinalIgnoreCase))
                    || checkContext.Contains("quality gate", StringComparison.OrdinalIgnoreCase)
                    || jobId.Contains("quality_gate", StringComparison.OrdinalIgnoreCase));

                if (triggers.PullRequestTargetsDefault && isDirectJob && !string.IsNullOrWhiteSpace(checkContext))
                {
                    prChecks.Add(new JsonObject
                    {
                        ["context"] = checkContext,
                        ["workflow"] = fileName,
                        ["job_id"] = jobId,
                        ["is_aggregate_gate"] = isAggregateGate,
                    });
                }

                var envName = ExtractEnvironmentName(jobMap);
                if (!string.IsNullOrWhiteSpace(envName) && !envName.Contains("${{", StringComparison.Ordinal))
                {
                    if (!envRefs.TryGetValue(envName, out var usage))
                    {
                        usage = new EnvUsage(envName);
                        envRefs[envName] = usage;
                    }

                    usage.Workflows.Add(fileName);
                    RecordEnvironmentTriggers(usage, triggers, condition, defaultBranch);
                }

                jobList.Add(new JsonObject
                {
                    ["id"] = jobId,
                    ["name"] = string.IsNullOrWhiteSpace(rawName) ? null : rawName,
                    ["uses"] = string.IsNullOrWhiteSpace(uses) ? null : uses,
                    ["environment"] = string.IsNullOrWhiteSpace(envName) ? null : envName,
                });
            }
        }

        workflows.Add(new JsonObject
        {
            ["file"] = fileName,
            ["name"] = Scalar(Get(root, "name")),
            ["triggers_pr_default"] = triggers.PullRequestTargetsDefault,
            ["triggers_tag_push"] = triggers.PositiveTagPatterns.Count > 0,
            ["triggers_release_published"] = triggers.ReleasePublished,
            ["triggers_workflow_dispatch"] = triggers.WorkflowDispatch,
            ["jobs"] = jobList,
        });
    }

    private static void RecordEnvironmentTriggers(EnvUsage usage, WorkflowTriggers triggers, string condition, string defaultBranch)
    {
        var pushOnly = PushOnlyCondition().IsMatch(condition);
        var dispatchOnly = DispatchOnlyCondition().IsMatch(condition);
        var releaseOnly = ReleaseOnlyCondition().IsMatch(condition);

        if (triggers.PositiveTagPatterns.Count > 0 && !dispatchOnly && !releaseOnly)
        {
            foreach (var tag in triggers.PositiveTagPatterns)
            {
                usage.Tags.Add(tag);
            }
        }

        if (triggers.ReleasePublished && !pushOnly && !dispatchOnly)
        {
            usage.Tags.Add(triggers.PositiveTagPatterns.FirstOrDefault() ?? "v*");
        }

        if (triggers.WorkflowDispatch && !pushOnly && !releaseOnly)
        {
            usage.Branches.Add(defaultBranch);
        }

        if (triggers.PushBranches.Count > 0 && !dispatchOnly && !releaseOnly)
        {
            foreach (var branch in triggers.PushBranches)
            {
                usage.Branches.Add(branch);
            }
        }

        if ((triggers.PushUnboundedBranches || triggers.PushUnboundedTags) && !dispatchOnly && !releaseOnly)
        {
            usage.DynamicRefWarning = true;
        }
    }

    private static string? ExtractEnvironmentName(YamlMappingNode job)
    {
        var envNode = Get(job, "environment");
        if (envNode is YamlScalarNode scalar && !string.IsNullOrWhiteSpace(scalar.Value))
        {
            return scalar.Value.Trim();
        }

        if (envNode is YamlMappingNode map)
        {
            var name = Scalar(Get(map, "name"));
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }
        }

        var withNode = Get(job, "with");
        var withEnv = Scalar(Get(withNode, "environment"));
        return string.IsNullOrWhiteSpace(withEnv) ? null : withEnv.Trim();
    }

    private static WorkflowTriggers ParseTriggers(YamlNode? onNode, string defaultBranch)
    {
        var result = new WorkflowTriggers();
        if (onNode is YamlScalarNode scalar)
        {
            ApplyTriggerName(result, scalar.Value ?? string.Empty, null, defaultBranch);
            return result;
        }

        if (onNode is YamlSequenceNode sequence)
        {
            foreach (var item in sequence.Children)
            {
                ApplyTriggerName(result, Scalar(item), null, defaultBranch);
            }

            return result;
        }

        if (onNode is YamlMappingNode map)
        {
            foreach (var (key, value) in map.Children)
            {
                ApplyTriggerName(result, Scalar(key), value, defaultBranch);
            }
        }

        return result;
    }

    private static void ApplyTriggerName(WorkflowTriggers result, string name, YamlNode? config, string defaultBranch)
    {
        switch (name.Trim())
        {
            case "pull_request":
                var branches = ReadStringList(Get(config, "branches"));
                var ignored = ReadStringList(Get(config, "branches-ignore"));
                var matchesDefault = branches.Length == 0 || branches.Any(b => MatchesBranchPattern(b, defaultBranch));
                var excluded = ignored.Any(b => MatchesBranchPattern(b, defaultBranch));
                if (matchesDefault && !excluded)
                {
                    result.PullRequestTargetsDefault = true;
                }

                break;

            case "push":
                // Without any branch or tag filter, push runs for every branch and tag. An ignore-only filter allows every
                // ref of that kind except the ignored ones. Neither can be represented as a finite list of allowed refs.
                var hasBranchFilter = Get(config, "branches") is not null || Get(config, "branches-ignore") is not null;
                var hasTagFilter = Get(config, "tags") is not null || Get(config, "tags-ignore") is not null;
                if ((!hasBranchFilter && !hasTagFilter) || Get(config, "branches-ignore") is not null)
                {
                    result.PushUnboundedBranches = true;
                }

                if ((!hasBranchFilter && !hasTagFilter) || Get(config, "tags-ignore") is not null)
                {
                    result.PushUnboundedTags = true;
                }

                foreach (var tag in ReadStringList(Get(config, "tags")))
                {
                    if (!tag.StartsWith('!'))
                    {
                        result.PositiveTagPatterns.Add(tag);
                    }
                }

                foreach (var branch in ReadStringList(Get(config, "branches")))
                {
                    if (!branch.StartsWith('!'))
                    {
                        result.PushBranches.Add(branch);
                    }
                }

                break;

            case "release":
                var types = ReadStringList(Get(config, "types"));
                if (types.Length == 0 || types.Contains("published", StringComparer.OrdinalIgnoreCase))
                {
                    result.ReleasePublished = true;
                }

                break;

            case "workflow_dispatch":
                result.WorkflowDispatch = true;
                break;
        }
    }

    public static bool MatchesBranchPattern(string pattern, string branch)
    {
        if (pattern == branch || pattern is "*" or "**")
        {
            return true;
        }

        var regex = "^" + Regex.Escape(pattern).Replace(@"\*\*", ".*", StringComparison.Ordinal).Replace(@"\*", "[^/]*", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(branch, regex, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static YamlNode? Get(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string Scalar(YamlNode? node) => (node as YamlScalarNode)?.Value ?? string.Empty;

    private static string[] ReadStringList(YamlNode? node) => node switch
    {
        YamlScalarNode scalar when !string.IsNullOrWhiteSpace(scalar.Value) => [scalar.Value.Trim()],
        YamlSequenceNode seq => [.. seq.Children.Select(Scalar).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())],
        _ => [],
    };

    [GeneratedRegex(@"github\.event_name\s*==\s*['""]push['""]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PushOnlyCondition();

    [GeneratedRegex(@"github\.event_name\s*==\s*['""]workflow_dispatch['""]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DispatchOnlyCondition();

    [GeneratedRegex(@"github\.event_name\s*==\s*['""]release['""]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseOnlyCondition();

    private sealed class WorkflowTriggers
    {
        public bool PullRequestTargetsDefault { get; set; }

        public bool ReleasePublished { get; set; }

        public bool WorkflowDispatch { get; set; }

        public bool PushUnboundedBranches { get; set; }

        public bool PushUnboundedTags { get; set; }

        public List<string> PositiveTagPatterns { get; } = [];

        public List<string> PushBranches { get; } = [];
    }

    private sealed class EnvUsage(string name)
    {
        public string Name { get; } = name;

        public HashSet<string> Workflows { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Branches { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);

        public bool DynamicRefWarning { get; set; }
    }
}
