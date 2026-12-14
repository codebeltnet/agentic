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

            foreach (var tag in ProtectRules.PruneRedundantPatterns(usage.Tags))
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
            ["release_tag_patterns"] = ProtectRules.StringArray(ProtectRules.PruneRedundantPatterns(tagPatterns)),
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

        var workflowEnv = Get(root, "env") as YamlMappingNode;
        var parsedJobs = new List<JobInfo>();
        var jobsById = new Dictionary<string, JobInfo>(StringComparer.OrdinalIgnoreCase);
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
                var hasMatrix = Get(Get(jobMap, "strategy"), "matrix") is not null;
                var envName = ExtractEnvironmentName(jobMap);
                var (hasTagGuard, guardedPatterns) = AnalyzeTagOnlyDispatchGuard(jobMap, workflowEnv, condition);

                var info = new JobInfo(
                    jobId,
                    rawName,
                    uses,
                    runsOn is not null || string.IsNullOrWhiteSpace(uses),
                    condition,
                    needs,
                    hasMatrix,
                    envName,
                    hasTagGuard,
                    guardedPatterns);
                parsedJobs.Add(info);
                jobsById[jobId] = info;
            }
        }

        var jobList = new JsonArray();
        foreach (var job in parsedJobs)
        {
            // GitHub names the check run after the expanded job name, and appends matrix values for matrix jobs.
            // When either applies, the emitted name cannot be predicted statically, so no candidate is offered.
            var nameIsDynamic = job.RawName.Contains("${{", StringComparison.Ordinal);
            var checkContext = nameIsDynamic || job.HasMatrix
                ? string.Empty
                : string.IsNullOrWhiteSpace(job.RawName) ? job.Id : job.RawName.Trim();

            var isAggregateGate = job.IsDirectJob && (
                (job.Needs.Length > 0 && job.Condition.Contains("always()", StringComparison.OrdinalIgnoreCase))
                || checkContext.Contains("quality gate", StringComparison.OrdinalIgnoreCase)
                || job.Id.Contains("quality_gate", StringComparison.OrdinalIgnoreCase));

            if (triggers.PullRequestTargetsDefault && job.IsDirectJob && !string.IsNullOrWhiteSpace(checkContext))
            {
                prChecks.Add(new JsonObject
                {
                    ["context"] = checkContext,
                    ["workflow"] = fileName,
                    ["job_id"] = job.Id,
                    ["is_aggregate_gate"] = isAggregateGate,
                });
            }

            if (!string.IsNullOrWhiteSpace(job.EnvironmentName) && !job.EnvironmentName.Contains("${{", StringComparison.Ordinal))
            {
                if (!envRefs.TryGetValue(job.EnvironmentName, out var usage))
                {
                    usage = new EnvUsage(job.EnvironmentName);
                    envRefs[job.EnvironmentName] = usage;
                }

                usage.Workflows.Add(fileName);
                RecordEnvironmentTriggers(usage, triggers, job, jobsById, defaultBranch);
            }

            jobList.Add(new JsonObject
            {
                ["id"] = job.Id,
                ["name"] = string.IsNullOrWhiteSpace(job.RawName) ? null : job.RawName,
                ["uses"] = string.IsNullOrWhiteSpace(job.Uses) ? null : job.Uses,
                ["environment"] = string.IsNullOrWhiteSpace(job.EnvironmentName) ? null : job.EnvironmentName,
            });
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

    private static void RecordEnvironmentTriggers(
        EnvUsage usage,
        WorkflowTriggers triggers,
        JobInfo job,
        Dictionary<string, JobInfo> jobsById,
        string defaultBranch)
    {
        var condition = job.Condition;
        var pushOnly = IsExclusiveEventCondition(condition, PushOnlyCondition());
        var dispatchOnly = IsExclusiveEventCondition(condition, DispatchOnlyCondition());
        var releaseOnly = IsExclusiveEventCondition(condition, ReleaseOnlyCondition());
        var guardedTagPatterns = new List<string>();
        var tagOnlyDispatch = IsTagOnlyOnDispatch(job, jobsById, triggers, new HashSet<string>(StringComparer.OrdinalIgnoreCase), guardedTagPatterns);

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
            if (tagOnlyDispatch)
            {
                foreach (var tag in guardedTagPatterns)
                {
                    usage.Tags.Add(tag);
                }

                foreach (var tag in triggers.PositiveTagPatterns)
                {
                    usage.Tags.Add(tag);
                }

                if (usage.Tags.Count == 0)
                {
                    usage.Tags.Add("v*");
                }
            }
            else
            {
                usage.Branches.Add(defaultBranch);
            }
        }

        if (triggers.PushBranches.Count > 0 && !dispatchOnly && !releaseOnly && !tagOnlyDispatch)
        {
            foreach (var branch in triggers.PushBranches)
            {
                usage.Branches.Add(branch);
            }
        }

        if ((triggers.PushUnboundedBranches || triggers.PushUnboundedTags) && !dispatchOnly && !releaseOnly && !tagOnlyDispatch)
        {
            usage.DynamicRefWarning = true;
        }
    }

    private static bool IsTagOnlyOnDispatch(
        JobInfo job,
        Dictionary<string, JobInfo> jobsById,
        WorkflowTriggers triggers,
        HashSet<string> visited,
        List<string> guardedTagPatterns)
    {
        if (!visited.Add(job.Id))
        {
            return false;
        }

        if (job.HasTagOnlyDispatchGuard)
        {
            guardedTagPatterns.AddRange(job.GuardedTagPatterns);
            return true;
        }

        var pushIsTagOnly = triggers.PositiveTagPatterns.Count > 0
            && triggers.PushBranches.Count == 0
            && !triggers.PushUnboundedBranches;
        if (pushIsTagOnly && IsExclusiveEventCondition(job.Condition, PushOnlyCondition()))
        {
            return true;
        }

        if (job.Needs.Length == 0 || BypassesUpstreamFailure(job.Condition))
        {
            return false;
        }

        var found = false;
        foreach (var upstreamId in job.Needs)
        {
            if (jobsById.TryGetValue(upstreamId, out var upstream)
                && IsTagOnlyOnDispatch(upstream, jobsById, triggers, visited, guardedTagPatterns))
            {
                found = true;
            }
        }

        return found;
    }

    private static bool IsExclusiveEventCondition(string condition, Regex eventPattern)
    {
        if (string.IsNullOrWhiteSpace(condition) || condition.Contains("||", StringComparison.Ordinal))
        {
            return false;
        }

        var match = eventPattern.Match(condition);
        return match.Success && !HasPrecedingGroupNegation(condition, match.Index);
    }

    private static bool HasPrecedingGroupNegation(string condition, int matchIndex) =>
        NegatedGroupPattern().IsMatch(condition[..matchIndex]);

    private static bool BypassesUpstreamFailure(string condition)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return false;
        }

        return condition.Contains("always(", StringComparison.OrdinalIgnoreCase)
            || condition.Contains("failure(", StringComparison.OrdinalIgnoreCase)
            || condition.Contains("cancelled(", StringComparison.OrdinalIgnoreCase)
            || condition.Contains("||", StringComparison.Ordinal)
            || NonSuccessNeedsResultPattern().IsMatch(condition);
    }

    private static (bool IsTagOnlyGuard, string[] GuardedPatterns) AnalyzeTagOnlyDispatchGuard(
        YamlMappingNode jobMap,
        YamlMappingNode? workflowEnv,
        string jobCondition)
    {
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(jobCondition) && !jobCondition.Contains("||", StringComparison.Ordinal))
        {
            var startsWithMatch = StartsWithTagsRefCondition().Match(jobCondition);
            if (startsWithMatch.Success && !HasPrecedingGroupNegation(jobCondition, startsWithMatch.Index))
            {
                var prefix = startsWithMatch.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(prefix))
                {
                    patterns.Add(prefix.EndsWith('*') ? prefix : prefix + "*");
                }

                return (true, [.. patterns]);
            }

            var refTypeMatch = TagRefTypeCondition().Match(jobCondition);
            if (refTypeMatch.Success && !HasPrecedingGroupNegation(jobCondition, refTypeMatch.Index))
            {
                return (true, []);
            }
        }

        var jobContinueOnError = Scalar(Get(jobMap, "continue-on-error")).Trim();
        if (!string.IsNullOrEmpty(jobContinueOnError)
            && !jobContinueOnError.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return (false, []);
        }

        if (Get(jobMap, "steps") is not YamlSequenceNode steps)
        {
            return (false, []);
        }

        var jobEnv = Get(jobMap, "env") as YamlMappingNode;
        var baseRefVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GITHUB_REF" };
        var baseRefTypeVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GITHUB_REF_TYPE" };
        CollectRefEnvVars(workflowEnv, baseRefVars, baseRefTypeVars);
        CollectRefEnvVars(jobEnv, baseRefVars, baseRefTypeVars);

        foreach (var stepNode in steps.Children.OfType<YamlMappingNode>())
        {
            // Any continue-on-error other than explicit `false` (including expressions such as `${{ inputs.allow-branch }}`)
            // can swallow a failed guard step, so never treat it as a guaranteed ref restriction.
            var continueOnError = Scalar(Get(stepNode, "continue-on-error")).Trim();
            if (!string.IsNullOrEmpty(continueOnError)
                && !continueOnError.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A conditionally skipped step cannot guarantee tag-only execution across all dispatch paths.
            var stepIf = Scalar(Get(stepNode, "if")).Trim();
            if (!string.IsNullOrEmpty(stepIf) && !UnconditionalSuccessIfPattern().IsMatch(stepIf))
            {
                continue;
            }

            var run = Scalar(Get(stepNode, "run"));
            if (string.IsNullOrWhiteSpace(run) || !ExitFailurePattern().IsMatch(run))
            {
                continue;
            }

            var refVars = new HashSet<string>(baseRefVars, StringComparer.OrdinalIgnoreCase);
            var refTypeVars = new HashSet<string>(baseRefTypeVars, StringComparer.OrdinalIgnoreCase);
            CollectRefEnvVars(Get(stepNode, "env") as YamlMappingNode, refVars, refTypeVars);

            // Drop any ref variable reassigned inside the script (for example from a workflow_dispatch input),
            // because it may no longer represent the actual workflow execution ref (`github.ref`).
            refVars.RemoveWhere(v => ScriptReassignsVar(run, v));
            refTypeVars.RemoveWhere(v => ScriptReassignsVar(run, v));
            if (refVars.Count == 0 && refTypeVars.Count == 0)
            {
                continue;
            }

            if (ScriptAllowsBranchRef(run, refVars, refTypeVars))
            {
                continue;
            }

            if (TryMatchTagRefGuardInScript(run, refVars, refTypeVars, patterns))
            {
                return (true, [.. patterns]);
            }
        }

        return (false, []);
    }

    private static void CollectRefEnvVars(YamlMappingNode? envMap, HashSet<string> refVars, HashSet<string> refTypeVars)
    {
        if (envMap is null)
        {
            return;
        }

        foreach (var (keyNode, valueNode) in envMap.Children)
        {
            var key = Scalar(keyNode).Trim();
            var value = Scalar(valueNode).Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (GitHubRefExpression().IsMatch(value))
            {
                refVars.Add(key);
                refTypeVars.Remove(key);
            }
            else if (GitHubRefTypeExpression().IsMatch(value))
            {
                refTypeVars.Add(key);
                refVars.Remove(key);
            }
            else
            {
                // A nested env block overriding a previously tracked ref variable (for example with a workflow_dispatch input)
                // invalidates it as a guaranteed alias of github.ref / github.ref_type.
                refVars.Remove(key);
                refTypeVars.Remove(key);
            }
        }
    }

    private static bool ScriptAllowsBranchRef(string run, HashSet<string> refVars, HashSet<string> refTypeVars)
    {
        foreach (var line in run.Split('\n'))
        {
            if (line.Contains("refs/heads/", StringComparison.Ordinal)
                && refVars.Any(v => ReferencesEnvVar(line, v))
                && ComparisonOperatorPattern().IsMatch(line))
            {
                return true;
            }

            if (BranchTypeLiteralPattern().IsMatch(line)
                && refTypeVars.Any(v => ReferencesEnvVar(line, v))
                && ComparisonOperatorPattern().IsMatch(line))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryMatchTagRefGuardInScript(
        string run,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns)
    {
        var lines = run.ReplaceLineEndings("\n").Split('\n');
        var matched = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            // Skip push-only checks that do not cover workflow_dispatch (for example release.yml's push branch).
            if (PushEventGuardOnly(line))
            {
                continue;
            }

            // If the tag negation is conjoined with `&&` / `-and` (for example `&& "$FORCE" != "true"`),
            // a branch ref can bypass the guard when the other operand is false.
            if (HasConjoinedTagGuard(line, refVars, refTypeVars))
            {
                continue;
            }

            if (line.Contains("refs/tags/", StringComparison.Ordinal)
                && refVars.Any(v => ReferencesEnvVar(line, v))
                && NegatedComparisonPattern().IsMatch(line)
                && GuardBlockFails(lines, i))
            {
                matched = true;
                foreach (Match match in StaticTagsRefPattern().Matches(line))
                {
                    var pattern = match.Groups[1].Value;
                    if (!string.IsNullOrWhiteSpace(pattern) && !pattern.Contains('$', StringComparison.Ordinal))
                    {
                        patterns.Add(pattern);
                    }
                }
            }
            else if (TagTypeLiteralPattern().IsMatch(line)
                && refTypeVars.Any(v => ReferencesEnvVar(line, v))
                && NegatedComparisonPattern().IsMatch(line)
                && GuardBlockFails(lines, i))
            {
                matched = true;
            }
        }

        return matched;
    }

    private static bool ScriptReassignsVar(string run, string varName) =>
        Regex.IsMatch(
            run,
            $@"(?m)^\s*(?:(?:export|local|declare(?:\s+-\w+)*)\s+)?{Regex.Escape(varName)}=|\$env:{Regex.Escape(varName)}\s*=",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

    /// <summary>
    /// Returns true when <paramref name="line"/> contains a <c>&amp;&amp;</c> or PowerShell <c>-and</c>
    /// that can weaken the tag guard (anything outside a self-contained non-ref parenthesized group such as
    /// <c>( "$GITHUB_EVENT_NAME" != "push" &amp;&amp; "$GITHUB_EVENT_NAME" != "workflow_dispatch" ) || "$SOURCE_REF" != refs/tags/...</c>).
    /// </summary>
    private static bool HasConjoinedTagGuard(string line, HashSet<string> refVars, HashSet<string> refTypeVars)
    {
        var reduced = StripNonRefParenGroups(line, refVars, refTypeVars);
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < reduced.Length; i++)
        {
            var ch = reduced[i];
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (inSingle || inDouble) continue;

            if (ch == '&' && i + 1 < reduced.Length && reduced[i + 1] == '&')
            {
                return true;
            }

            if (ch == '-' && i + 4 <= reduced.Length
                && reduced.AsSpan(i, 4).Equals("-and", StringComparison.OrdinalIgnoreCase)
                && (i == 0 || char.IsWhiteSpace(reduced[i - 1]))
                && (i + 4 == reduced.Length || char.IsWhiteSpace(reduced[i + 4])))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripNonRefParenGroups(string line, HashSet<string> refVars, HashSet<string> refTypeVars)
    {
        var sb = new StringBuilder(line.Length);
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; sb.Append(ch); continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; sb.Append(ch); continue; }
            if (!inSingle && !inDouble && ch == '(')
            {
                var depth = 1;
                var subSingle = false;
                var subDouble = false;
                var end = i + 1;
                while (end < line.Length && depth > 0)
                {
                    var c = line[end];
                    if (c == '\'' && !subDouble) subSingle = !subSingle;
                    else if (c == '"' && !subSingle) subDouble = !subDouble;
                    else if (!subSingle && !subDouble)
                    {
                        if (c == '(') depth++;
                        else if (c == ')') depth--;
                    }

                    end++;
                }

                var group = line[i..end];
                var mentionsRef = group.Contains("refs/tags/", StringComparison.Ordinal)
                    || refVars.Any(v => ReferencesEnvVar(group, v))
                    || refTypeVars.Any(v => ReferencesEnvVar(group, v));
                if (!mentionsRef)
                {
                    sb.Append(' ');
                    i = end - 1;
                    continue;
                }
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static bool GuardBlockFails(string[] lines, int startIndex)
    {
        if (ExitFailurePattern().IsMatch(lines[startIndex]))
        {
            return true;
        }

        for (var j = startIndex + 1; j < lines.Length && j <= startIndex + 10; j++)
        {
            var body = lines[j].Trim();
            if (ExitFailurePattern().IsMatch(body))
            {
                return true;
            }

            if (body is "fi" or "else" or "}" || body.StartsWith("elif ", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return false;
    }

    private static bool PushEventGuardOnly(string line) =>
        line.Contains("GITHUB_EVENT_NAME", StringComparison.OrdinalIgnoreCase)
        && line.Contains("push", StringComparison.OrdinalIgnoreCase)
        && !line.Contains("workflow_dispatch", StringComparison.OrdinalIgnoreCase);

    private static bool ReferencesEnvVar(string line, string varName) =>
        Regex.IsMatch(
            line,
            $@"(?:\$\{{?{Regex.Escape(varName)}\}}?|\$env:{Regex.Escape(varName)})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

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

    [GeneratedRegex(@"github\.ref_type\s*==\s*['""]tag['""]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TagRefTypeCondition();

    [GeneratedRegex(@"(?<![!\w])startsWith\s*\(\s*github\.ref\s*,\s*['""]refs/tags/([^'""]*)['""]\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StartsWithTagsRefCondition();

    [GeneratedRegex(@"^\$\{\{\s*github\.ref\s*\}\}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubRefExpression();

    [GeneratedRegex(@"^\$\{\{\s*github\.ref_type\s*\}\}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubRefTypeExpression();

    [GeneratedRegex(@"\b(?:exit\s+[1-9][0-9]*|return\s+[1-9][0-9]*|throw\s+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExitFailurePattern();

    [GeneratedRegex(@"(?:==|!=|=~|!~|-eq\b|-ne\b|-like\b|-notlike\b|-match\b|-notmatch\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComparisonOperatorPattern();

    [GeneratedRegex(@"(?:!=|!~|-ne\b|-notlike\b|-notmatch\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegatedComparisonPattern();

    [GeneratedRegex(@"refs/tags/([^\s'""\]\)};]+)", RegexOptions.CultureInvariant)]
    private static partial Regex StaticTagsRefPattern();

    [GeneratedRegex(@"['""]branch['""]|\bbranch\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BranchTypeLiteralPattern();

    [GeneratedRegex(@"['""]tag['""]|\btag\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TagTypeLiteralPattern();

    [GeneratedRegex(@"!\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex NegatedGroupPattern();

    [GeneratedRegex(@"needs\.[A-Za-z0-9_-]+\.result\s*(?:!=\s*['""](?:failure|cancelled)['""]|==\s*['""](?:skipped|failure|cancelled)['""])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonSuccessNeedsResultPattern();

    [GeneratedRegex(@"^(?:\$\{\{\s*)?success\(\s*\)(?:\s*\}\})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnconditionalSuccessIfPattern();

    private sealed record JobInfo(
        string Id,
        string RawName,
        string Uses,
        bool IsDirectJob,
        string Condition,
        string[] Needs,
        bool HasMatrix,
        string? EnvironmentName,
        bool HasTagOnlyDispatchGuard,
        string[] GuardedTagPatterns);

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
