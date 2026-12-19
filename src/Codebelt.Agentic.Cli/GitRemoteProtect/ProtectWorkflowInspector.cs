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
            string checkContext;
            if (nameIsDynamic || job.HasMatrix)
            {
                checkContext = string.Empty;
            }
            else if (string.IsNullOrWhiteSpace(job.RawName))
            {
                checkContext = job.Id;
            }
            else
            {
                checkContext = job.RawName.Trim();
            }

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
        var source = run.ReplaceLineEndings("\n");
        var tokens = TokenizeScript(source);
        if (tokens is null)
        {
            return false;
        }

        var idx = 0;
        var matchedPatterns = new HashSet<string>(StringComparer.Ordinal);
        if (!TryScanBlock(
                source,
                tokens,
                ref idx,
                BlockStopMode.TopLevel,
                allowGuardMatch: true,
                trackFailingExit: false,
                refVars,
                refTypeVars,
                matchedPatterns,
                out var outcome)
            || idx != tokens.Count
            || outcome.SawUnsafeConstruct
            || !outcome.Matched)
        {
            return false;
        }

        foreach (var pattern in matchedPatterns)
        {
            patterns.Add(pattern);
        }

        return true;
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
        var i = 0;
        while (i < line.Length)
        {
            var ch = line[i];
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; sb.Append(ch); i++; continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; sb.Append(ch); i++; continue; }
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
                    i = end;
                    continue;
                }
            }

            sb.Append(ch);
            i++;
        }

        return sb.ToString();
    }

    private static bool IsTagGuardCondition(
        string condition,
        List<ScriptToken> conditionTokens,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(condition) || conditionTokens.Count == 0)
        {
            return false;
        }

        var first = conditionTokens[0];
        if (first.Kind == ScriptTokenKind.Word && (first.Text == "!" || first.Text.Equals("-not", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Skip push-only checks that do not cover workflow_dispatch (for example release.yml's push branch).
        if (PushEventGuardOnly(condition))
        {
            return false;
        }

        // If the tag negation is conjoined with `&&` / `-and` (for example `&& "$FORCE" != "true"`),
        // a branch ref can bypass the guard when the other operand is false.
        if (HasConjoinedTagGuard(condition, refVars, refTypeVars))
        {
            return false;
        }

        if (condition.Contains("refs/tags/", StringComparison.Ordinal)
            && refVars.Any(v => ReferencesEnvVar(condition, v))
            && NegatedComparisonPattern().IsMatch(condition))
        {
            foreach (Match match in StaticTagsRefPattern().Matches(condition))
            {
                var pattern = match.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(pattern) && !pattern.Contains('$', StringComparison.Ordinal))
                {
                    patterns.Add(pattern);
                }
            }

            return true;
        }

        return TagTypeLiteralPattern().IsMatch(condition)
            && refTypeVars.Any(v => ReferencesEnvVar(condition, v))
            && NegatedComparisonPattern().IsMatch(condition);
    }

    private static bool TryScanBlock(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        BlockStopMode stopMode,
        bool allowGuardMatch,
        bool trackFailingExit,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns,
        out ScanOutcome outcome)
    {
        outcome = new ScanOutcome();
        var inConditionalChain = false;
        var lastWasChainOp = false;

        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (tok.Kind == ScriptTokenKind.Newline)
            {
                idx++;
                if (!lastWasChainOp)
                {
                    inConditionalChain = false;
                }

                continue;
            }

            if (tok.Kind == ScriptTokenKind.Semicolon)
            {
                if (lastWasChainOp)
                {
                    return false;
                }

                idx++;
                inConditionalChain = false;
                continue;
            }

            if (IsBlockStopToken(tok, stopMode))
            {
                return !lastWasChainOp;
            }

            if (IsChainOperator(tok.Kind))
            {
                inConditionalChain = true;
                lastWasChainOp = true;
                idx++;
                continue;
            }

            lastWasChainOp = false;

            if (IsUnexpectedControlToken(tok))
            {
                return false;
            }

            if (tok.Kind == ScriptTokenKind.Word && IsUnsafeControlWord(tok.Text))
            {
                outcome.SawUnsafeConstruct = true;
            }

            if (tok.Kind == ScriptTokenKind.BraceOpen)
            {
                if (!TryScanDelimitedBlock(
                        source,
                        tokens,
                        ref idx,
                        ScriptTokenKind.BraceClose,
                        BlockStopMode.BraceBlock,
                        refVars,
                        refTypeVars,
                        patterns,
                        ref outcome))
                {
                    return false;
                }

                continue;
            }

            if (tok.Kind == ScriptTokenKind.ParenOpen)
            {
                if (!TryScanDelimitedBlock(
                        source,
                        tokens,
                        ref idx,
                        ScriptTokenKind.ParenClose,
                        BlockStopMode.ParenBlock,
                        refVars,
                        refTypeVars,
                        patterns,
                        ref outcome))
                {
                    return false;
                }

                continue;
            }

            if (tok.Kind == ScriptTokenKind.Word && IsFunctionDefinitionStart(tokens, idx))
            {
                if (!TrySkipFunctionDefinition(source, tokens, ref idx, refVars, refTypeVars, patterns, ref outcome))
                {
                    return false;
                }

                continue;
            }

            if (tok.Kind == ScriptTokenKind.Word && tok.Text is "!" or "time" or "coproc")
            {
                idx++;
                inConditionalChain = true;
                continue;
            }

            if (tok.Kind == ScriptTokenKind.Word && tok.Text.Equals("if", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryScanIfStatement(
                        source,
                        tokens,
                        ref idx,
                        allowGuardMatch && !inConditionalChain && !outcome.SawNonFailingExit && !outcome.SawUnsafeConstruct,
                        refVars,
                        refTypeVars,
                        patterns,
                        ref outcome))
                {
                    return false;
                }

                continue;
            }

            if (tok.Kind == ScriptTokenKind.Word && tok.Text == "case")
            {
                if (!TryScanCaseStatement(source, tokens, ref idx, refVars, refTypeVars, patterns, ref outcome))
                {
                    return false;
                }

                continue;
            }

            if (tok.Kind == ScriptTokenKind.Word && IsLoopOrBlockKeyword(tok.Text))
            {
                if (!TryScanLoopOrBraceKeyword(source, tokens, ref idx, refVars, refTypeVars, patterns, ref outcome))
                {
                    return false;
                }

                continue;
            }

            if (!TryScanSimpleCommand(
                    tokens,
                    ref idx,
                    stopMode,
                    inConditionalChain,
                    trackFailingExit,
                    ref outcome))
            {
                return false;
            }
        }

        return stopMode == BlockStopMode.TopLevel && !lastWasChainOp;
    }

    private static bool TryScanDelimitedBlock(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        ScriptTokenKind closeKind,
        BlockStopMode innerMode,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns,
        ref ScanOutcome outcome)
    {
        idx++;
        if (!TryScanBlock(source, tokens, ref idx, innerMode, allowGuardMatch: false, trackFailingExit: false, refVars, refTypeVars, patterns, out var inner))
        {
            return false;
        }

        if (idx >= tokens.Count || tokens[idx].Kind != closeKind)
        {
            return false;
        }

        idx++;
        MergeNestedOutcome(ref outcome, inner);
        return true;
    }

    private static bool TryScanIfStatement(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        bool canMatchGuard,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns,
        ref ScanOutcome outcome)
    {
        var ifToken = tokens[idx];
        if (idx + 1 < tokens.Count && tokens[idx + 1].Kind == ScriptTokenKind.ParenOpen)
        {
            var condStartIdx = idx + 2;
            var closeParenIdx = FindMatchingParen(tokens, idx + 1);
            if (closeParenIdx < 0)
            {
                return false;
            }

            var afterParen = SkipNewlines(tokens, closeParenIdx + 1);
            if (afterParen < tokens.Count && tokens[afterParen].Kind == ScriptTokenKind.BraceOpen)
            {
                var condTokens = tokens.GetRange(condStartIdx, closeParenIdx - condStartIdx);
                var conditionText = SliceTokens(source, condTokens);
                idx = afterParen;
                if (!TryScanBraceBodyWithFailingExit(source, tokens, ref idx, refVars, refTypeVars, patterns, out var bodyOutcome))
                {
                    return false;
                }

                MergeNestedOutcome(ref outcome, bodyOutcome);

                while (true)
                {
                    var nextIdx = SkipNewlines(tokens, idx);
                    if (nextIdx < tokens.Count && tokens[nextIdx].Kind == ScriptTokenKind.Word
                        && tokens[nextIdx].Text.Equals("elseif", StringComparison.OrdinalIgnoreCase))
                    {
                        if (nextIdx + 1 >= tokens.Count || tokens[nextIdx + 1].Kind != ScriptTokenKind.ParenOpen)
                        {
                            return false;
                        }

                        var elseifClose = FindMatchingParen(tokens, nextIdx + 1);
                        if (elseifClose < 0)
                        {
                            return false;
                        }

                        var braceIdx = SkipNewlines(tokens, elseifClose + 1);
                        if (braceIdx >= tokens.Count || tokens[braceIdx].Kind != ScriptTokenKind.BraceOpen)
                        {
                            return false;
                        }

                        idx = braceIdx;
                        if (!TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome))
                        {
                            return false;
                        }

                        continue;
                    }

                    if (nextIdx < tokens.Count && tokens[nextIdx].Kind == ScriptTokenKind.Word
                        && tokens[nextIdx].Text.Equals("else", StringComparison.OrdinalIgnoreCase))
                    {
                        var braceIdx = SkipNewlines(tokens, nextIdx + 1);
                        if (braceIdx >= tokens.Count || tokens[braceIdx].Kind != ScriptTokenKind.BraceOpen)
                        {
                            return false;
                        }

                        idx = braceIdx;
                        if (!TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome))
                        {
                            return false;
                        }
                    }

                    break;
                }

                var followedByChainOp = idx < tokens.Count && IsChainOperator(tokens[idx].Kind);
                if (canMatchGuard
                    && !followedByChainOp
                    && bodyOutcome.SawFailingExit
                    && !bodyOutcome.SawUnsafeConstruct
                    && IsTagGuardCondition(conditionText, condTokens, refVars, refTypeVars, patterns))
                {
                    outcome.Matched = true;
                }

                return true;
            }
        }

        if (ifToken.Text != "if")
        {
            return false;
        }

        idx++;
        if (!TryReadBashIfCondition(source, tokens, ref idx, out var bashCondTokens, out var bashConditionText, out var singleCommandCondition))
        {
            return false;
        }

        if (!TryScanBlock(source, tokens, ref idx, BlockStopMode.BashIfThen, allowGuardMatch: false, trackFailingExit: true, refVars, refTypeVars, patterns, out var thenOutcome))
        {
            return false;
        }

        MergeNestedOutcome(ref outcome, thenOutcome);

        var seenElse = false;
        while (idx < tokens.Count)
        {
            var branchToken = tokens[idx];
            if (branchToken.Kind != ScriptTokenKind.Word)
            {
                return false;
            }

            if (branchToken.Text == "fi")
            {
                idx++;
                break;
            }

            if (branchToken.Text == "elif")
            {
                if (seenElse)
                {
                    return false;
                }

                idx++;
                if (!TryReadBashIfCondition(source, tokens, ref idx, out _, out _, out _))
                {
                    return false;
                }

                if (!TryScanBlock(source, tokens, ref idx, BlockStopMode.BashIfTail, allowGuardMatch: false, trackFailingExit: false, refVars, refTypeVars, patterns, out var elifOutcome))
                {
                    return false;
                }

                MergeNestedOutcome(ref outcome, elifOutcome);
                continue;
            }

            if (branchToken.Text == "else")
            {
                if (seenElse)
                {
                    return false;
                }

                seenElse = true;
                idx++;
                if (!TryScanBlock(source, tokens, ref idx, BlockStopMode.BashIfTail, allowGuardMatch: false, trackFailingExit: false, refVars, refTypeVars, patterns, out var elseOutcome))
                {
                    return false;
                }

                MergeNestedOutcome(ref outcome, elseOutcome);
                continue;
            }

            return false;
        }

        if (idx == 0 || tokens[idx - 1].Kind != ScriptTokenKind.Word || tokens[idx - 1].Text != "fi")
        {
            return false;
        }

        var bashFollowedByChainOp = idx < tokens.Count && IsChainOperator(tokens[idx].Kind);
        if (canMatchGuard
            && singleCommandCondition
            && !bashFollowedByChainOp
            && thenOutcome.SawFailingExit
            && !thenOutcome.SawUnsafeConstruct
            && IsTagGuardCondition(bashConditionText, bashCondTokens, refVars, refTypeVars, patterns))
        {
            outcome.Matched = true;
        }

        return true;
    }

    private static bool TryScanBraceBodyWithFailingExit(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns,
        out ScanOutcome bodyOutcome)
    {
        idx++;
        if (!TryScanBlock(source, tokens, ref idx, BlockStopMode.BraceBlock, allowGuardMatch: false, trackFailingExit: true, refVars, refTypeVars, patterns, out bodyOutcome))
        {
            return false;
        }

        if (idx >= tokens.Count || tokens[idx].Kind != ScriptTokenKind.BraceClose)
        {
            return false;
        }

        idx++;
        return true;
    }

    private static bool TryReadBashIfCondition(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        out List<ScriptToken> conditionTokens,
        out string conditionText,
        out bool singleCommandCondition)
    {
        conditionTokens = [];
        conditionText = string.Empty;
        singleCommandCondition = true;

        var bracketDepth = 0;
        var parenDepth = 0;
        var braceDepth = 0;
        var sawSeparatorAfterTokens = false;

        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (bracketDepth == 0 && parenDepth == 0 && braceDepth == 0)
            {
                if (tok.Kind == ScriptTokenKind.Word && tok.Text == "then")
                {
                    idx++;
                    conditionText = SliceTokens(source, conditionTokens);
                    return conditionTokens.Count > 0;
                }

                if (tok.Kind is ScriptTokenKind.Semicolon or ScriptTokenKind.Newline)
                {
                    if (conditionTokens.Count > 0)
                    {
                        sawSeparatorAfterTokens = true;
                    }

                    idx++;
                    continue;
                }

                if (tok.Kind == ScriptTokenKind.Word && tok.Text is "fi" or "done" or "esac" or "elif" or "else")
                {
                    return false;
                }
            }

            if (sawSeparatorAfterTokens)
            {
                singleCommandCondition = false;
            }

            if (tok.Kind == ScriptTokenKind.DoubleBracketOpen)
            {
                bracketDepth++;
            }
            else if (tok.Kind == ScriptTokenKind.DoubleBracketClose)
            {
                if (bracketDepth == 0) return false;
                bracketDepth--;
            }
            else if (tok.Kind == ScriptTokenKind.ParenOpen)
            {
                parenDepth++;
            }
            else if (tok.Kind == ScriptTokenKind.ParenClose)
            {
                if (parenDepth == 0) return false;
                parenDepth--;
            }
            else if (tok.Kind == ScriptTokenKind.BraceOpen)
            {
                braceDepth++;
            }
            else if (tok.Kind == ScriptTokenKind.BraceClose)
            {
                if (braceDepth == 0) return false;
                braceDepth--;
            }

            conditionTokens.Add(tok);
            idx++;
        }

        return false;
    }

    private static bool TryScanCaseStatement(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns,
        ref ScanOutcome outcome)
    {
        idx++;
        while (idx < tokens.Count && !(tokens[idx].Kind == ScriptTokenKind.Word && tokens[idx].Text == "in"))
        {
            if (tokens[idx].Kind is ScriptTokenKind.Semicolon or ScriptTokenKind.BraceOpen or ScriptTokenKind.BraceClose)
            {
                return false;
            }

            idx++;
        }

        if (idx >= tokens.Count)
        {
            return false;
        }

        idx++;
        while (idx < tokens.Count)
        {
            while (idx < tokens.Count && tokens[idx].Kind is ScriptTokenKind.Newline or ScriptTokenKind.Semicolon)
            {
                idx++;
            }

            if (idx >= tokens.Count)
            {
                return false;
            }

            if (tokens[idx].Kind == ScriptTokenKind.Word && tokens[idx].Text == "esac")
            {
                idx++;
                return true;
            }

            if (tokens[idx].Kind == ScriptTokenKind.ParenOpen)
            {
                idx++;
            }

            while (idx < tokens.Count && tokens[idx].Kind != ScriptTokenKind.ParenClose)
            {
                if (tokens[idx].Kind is ScriptTokenKind.Newline or ScriptTokenKind.Semicolon)
                {
                    return false;
                }

                idx++;
            }

            if (idx >= tokens.Count)
            {
                return false;
            }

            idx++;
            if (!TryScanBlock(source, tokens, ref idx, BlockStopMode.BashCaseArm, allowGuardMatch: false, trackFailingExit: false, refVars, refTypeVars, patterns, out var armOutcome))
            {
                return false;
            }

            MergeNestedOutcome(ref outcome, armOutcome);
            if (idx < tokens.Count && tokens[idx].Kind == ScriptTokenKind.DoubleSemicolon)
            {
                idx++;
            }
        }

        return false;
    }

    private static bool TryScanLoopOrBraceKeyword(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns,
        ref ScanOutcome outcome)
    {
        var keyword = tokens[idx].Text;
        idx++;

        if (keyword.Equals("try", StringComparison.OrdinalIgnoreCase)
            || keyword.Equals("finally", StringComparison.OrdinalIgnoreCase))
        {
            idx = SkipNewlines(tokens, idx);
            return idx < tokens.Count
                && tokens[idx].Kind == ScriptTokenKind.BraceOpen
                && TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome);
        }

        if (keyword.Equals("catch", StringComparison.OrdinalIgnoreCase))
        {
            while (idx < tokens.Count && tokens[idx].Kind != ScriptTokenKind.BraceOpen)
            {
                if (tokens[idx].Kind == ScriptTokenKind.Semicolon)
                {
                    return false;
                }

                idx++;
            }

            return idx < tokens.Count
                && TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome);
        }

        if (keyword.Equals("do", StringComparison.OrdinalIgnoreCase))
        {
            idx = SkipNewlines(tokens, idx);
            if (idx >= tokens.Count || tokens[idx].Kind != ScriptTokenKind.BraceOpen)
            {
                return false;
            }

            if (!TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome))
            {
                return false;
            }

            var whileIdx = SkipNewlines(tokens, idx);
            if (whileIdx < tokens.Count && tokens[whileIdx].Kind == ScriptTokenKind.Word
                && (tokens[whileIdx].Text.Equals("while", StringComparison.OrdinalIgnoreCase)
                    || tokens[whileIdx].Text.Equals("until", StringComparison.OrdinalIgnoreCase))
                && whileIdx + 1 < tokens.Count && tokens[whileIdx + 1].Kind == ScriptTokenKind.ParenOpen)
            {
                var closeParen = FindMatchingParen(tokens, whileIdx + 1);
                if (closeParen < 0)
                {
                    return false;
                }

                idx = closeParen + 1;
            }

            return true;
        }

        if (keyword.Equals("switch", StringComparison.OrdinalIgnoreCase)
            || keyword.Equals("foreach", StringComparison.OrdinalIgnoreCase))
        {
            while (idx < tokens.Count && tokens[idx].Kind != ScriptTokenKind.BraceOpen)
            {
                if (tokens[idx].Kind == ScriptTokenKind.ParenOpen)
                {
                    var closeParen = FindMatchingParen(tokens, idx);
                    if (closeParen < 0)
                    {
                        return false;
                    }

                    idx = closeParen + 1;
                    continue;
                }

                if (tokens[idx].Kind == ScriptTokenKind.Semicolon)
                {
                    return false;
                }

                idx++;
            }

            return idx < tokens.Count
                && TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome);
        }

        var parenDepth = 0;
        var bracketDepth = 0;
        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (parenDepth == 0 && bracketDepth == 0)
            {
                if (tok.Kind == ScriptTokenKind.BraceOpen)
                {
                    return TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome);
                }

                if (tok.Kind == ScriptTokenKind.Word && tok.Text == "do")
                {
                    idx++;
                    if (!TryScanBlock(source, tokens, ref idx, BlockStopMode.BashLoop, allowGuardMatch: false, trackFailingExit: false, refVars, refTypeVars, patterns, out var loopOutcome))
                    {
                        return false;
                    }

                    if (idx >= tokens.Count || tokens[idx].Kind != ScriptTokenKind.Word || tokens[idx].Text != "done")
                    {
                        return false;
                    }

                    idx++;
                    MergeNestedOutcome(ref outcome, loopOutcome);
                    return true;
                }
            }

            if (tok.Kind == ScriptTokenKind.ParenOpen)
            {
                parenDepth++;
            }
            else if (tok.Kind == ScriptTokenKind.ParenClose)
            {
                if (parenDepth == 0) return false;
                parenDepth--;
            }
            else if (tok.Kind == ScriptTokenKind.DoubleBracketOpen)
            {
                bracketDepth++;
            }
            else if (tok.Kind == ScriptTokenKind.DoubleBracketClose)
            {
                if (bracketDepth == 0) return false;
                bracketDepth--;
            }
            idx++;
        }

        return false;
    }

    private static bool TrySkipFunctionDefinition(
        string source,
        List<ScriptToken> tokens,
        ref int idx,
        HashSet<string> refVars,
        HashSet<string> refTypeVars,
        HashSet<string> patterns,
        ref ScanOutcome outcome)
    {
        if (tokens[idx].Text.Equals("function", StringComparison.OrdinalIgnoreCase))
        {
            idx++;
            if (idx >= tokens.Count || tokens[idx].Kind != ScriptTokenKind.Word)
            {
                return false;
            }

            idx++;
            if (idx + 1 < tokens.Count && tokens[idx].Kind == ScriptTokenKind.ParenOpen && tokens[idx + 1].Kind == ScriptTokenKind.ParenClose)
            {
                idx += 2;
            }
        }
        else
        {
            idx += 3;
        }

        idx = SkipNewlines(tokens, idx);
        if (idx >= tokens.Count)
        {
            return false;
        }

        var next = tokens[idx];
        if (next.Kind == ScriptTokenKind.BraceOpen)
        {
            return TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.BraceClose, BlockStopMode.BraceBlock, refVars, refTypeVars, patterns, ref outcome);
        }

        if (next.Kind == ScriptTokenKind.ParenOpen)
        {
            return TryScanDelimitedBlock(source, tokens, ref idx, ScriptTokenKind.ParenClose, BlockStopMode.ParenBlock, refVars, refTypeVars, patterns, ref outcome);
        }

        if (next.Kind == ScriptTokenKind.Word && next.Text == "if")
        {
            return TryScanIfStatement(source, tokens, ref idx, canMatchGuard: false, refVars, refTypeVars, patterns, ref outcome);
        }

        if (next.Kind == ScriptTokenKind.Word && next.Text == "case")
        {
            return TryScanCaseStatement(source, tokens, ref idx, refVars, refTypeVars, patterns, ref outcome);
        }

        if (next.Kind == ScriptTokenKind.Word && IsLoopOrBlockKeyword(next.Text))
        {
            return TryScanLoopOrBraceKeyword(source, tokens, ref idx, refVars, refTypeVars, patterns, ref outcome);
        }

        return false;
    }

    private static bool TryScanSimpleCommand(
        List<ScriptToken> tokens,
        ref int idx,
        BlockStopMode stopMode,
        bool inConditionalChain,
        bool trackFailingExit,
        ref ScanOutcome outcome)
    {
        var cmdStart = idx;
        var bracketDepth = 0;
        var parenDepth = 0;

        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (bracketDepth == 0 && parenDepth == 0)
            {
                if (tok.Kind is ScriptTokenKind.Newline or ScriptTokenKind.Semicolon or ScriptTokenKind.DoubleSemicolon
                    || IsChainOperator(tok.Kind)
                    || IsBlockStopToken(tok, stopMode))
                {
                    break;
                }

                if (tok.Kind is ScriptTokenKind.BraceOpen or ScriptTokenKind.BraceClose or ScriptTokenKind.ParenClose)
                {
                    return false;
                }
            }

            if (tok.Kind == ScriptTokenKind.DoubleBracketOpen)
            {
                bracketDepth++;
            }
            else if (tok.Kind == ScriptTokenKind.DoubleBracketClose)
            {
                if (bracketDepth == 0) return false;
                bracketDepth--;
            }
            else if (tok.Kind == ScriptTokenKind.ParenOpen)
            {
                parenDepth++;
            }
            else if (tok.Kind == ScriptTokenKind.ParenClose)
            {
                if (parenDepth == 0) return false;
                parenDepth--;
            }

            idx++;
        }

        if (bracketDepth != 0 || parenDepth != 0 || idx == cmdStart)
        {
            return false;
        }

        var first = tokens[cmdStart];
        if (first.Kind == ScriptTokenKind.Word)
        {
            var followedByChain = idx < tokens.Count && IsChainOperator(tokens[idx].Kind);
            if (first.Text.Equals("exit", StringComparison.OrdinalIgnoreCase)
                || first.Text.Equals("return", StringComparison.OrdinalIgnoreCase))
            {
                var isPositiveCode = idx - cmdStart >= 2
                    && tokens[cmdStart + 1].Kind == ScriptTokenKind.Word
                    && PositiveExitCodePattern().IsMatch(tokens[cmdStart + 1].Text);
                if (isPositiveCode)
                {
                    if (trackFailingExit && !inConditionalChain && !followedByChain && !outcome.SawNonFailingExit)
                    {
                        outcome.SawFailingExit = true;
                    }
                }
                else
                {
                    outcome.SawNonFailingExit = true;
                }
            }
            else if (first.Text.Equals("throw", StringComparison.OrdinalIgnoreCase)
                && trackFailingExit && !inConditionalChain && !followedByChain && !outcome.SawNonFailingExit)
            {
                outcome.SawFailingExit = true;
            }
        }

        return true;
    }

    private static void MergeNestedOutcome(ref ScanOutcome target, ScanOutcome nested)
    {
        if (nested.SawNonFailingExit)
        {
            target.SawNonFailingExit = true;
        }

        if (nested.SawUnsafeConstruct)
        {
            target.SawUnsafeConstruct = true;
        }
    }

    private static bool IsBlockStopToken(ScriptToken tok, BlockStopMode stopMode) => stopMode switch
    {
        BlockStopMode.BashIfThen => tok.Kind == ScriptTokenKind.Word && tok.Text is "elif" or "else" or "fi",
        BlockStopMode.BashIfTail => tok.Kind == ScriptTokenKind.Word && tok.Text is "elif" or "else" or "fi",
        BlockStopMode.BashLoop => tok.Kind == ScriptTokenKind.Word && tok.Text == "done",
        BlockStopMode.BashCaseArm => tok.Kind == ScriptTokenKind.DoubleSemicolon || (tok.Kind == ScriptTokenKind.Word && tok.Text == "esac"),
        BlockStopMode.BraceBlock => tok.Kind == ScriptTokenKind.BraceClose,
        BlockStopMode.ParenBlock => tok.Kind == ScriptTokenKind.ParenClose,
        _ => false,
    };

    private static bool IsUnexpectedControlToken(ScriptToken tok) =>
        tok.Kind is ScriptTokenKind.BraceClose or ScriptTokenKind.ParenClose or ScriptTokenKind.DoubleSemicolon
        || (tok.Kind == ScriptTokenKind.Word && tok.Text is "fi" or "done" or "esac" or "then" or "do" or "elif" or "else");

    private static bool IsUnsafeControlWord(string word) =>
        word.Equals("trap", StringComparison.OrdinalIgnoreCase)
        || word.Equals("alias", StringComparison.OrdinalIgnoreCase)
        || word.Equals("eval", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoopOrBlockKeyword(string word) =>
        word.Equals("for", StringComparison.OrdinalIgnoreCase)
        || word.Equals("foreach", StringComparison.OrdinalIgnoreCase)
        || word.Equals("while", StringComparison.OrdinalIgnoreCase)
        || word.Equals("until", StringComparison.OrdinalIgnoreCase)
        || word.Equals("select", StringComparison.OrdinalIgnoreCase)
        || word.Equals("do", StringComparison.OrdinalIgnoreCase)
        || word.Equals("switch", StringComparison.OrdinalIgnoreCase)
        || word.Equals("try", StringComparison.OrdinalIgnoreCase)
        || word.Equals("catch", StringComparison.OrdinalIgnoreCase)
        || word.Equals("finally", StringComparison.OrdinalIgnoreCase);

    private static bool IsFunctionDefinitionStart(List<ScriptToken> tokens, int idx) =>
        tokens[idx].Text.Equals("function", StringComparison.OrdinalIgnoreCase)
        || (idx + 2 < tokens.Count
            && tokens[idx + 1].Kind == ScriptTokenKind.ParenOpen
            && tokens[idx + 2].Kind == ScriptTokenKind.ParenClose);

    private static bool IsChainOperator(ScriptTokenKind kind) =>
        kind is ScriptTokenKind.And or ScriptTokenKind.Or or ScriptTokenKind.Pipe or ScriptTokenKind.Background;

    private static int SkipNewlines(List<ScriptToken> tokens, int idx)
    {
        while (idx < tokens.Count && tokens[idx].Kind == ScriptTokenKind.Newline)
        {
            idx++;
        }

        return idx;
    }

    private static int FindMatchingParen(List<ScriptToken> tokens, int openIdx)
    {
        var depth = 1;
        for (var i = openIdx + 1; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == ScriptTokenKind.ParenOpen) depth++;
            else if (tokens[i].Kind == ScriptTokenKind.ParenClose)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    private static string SliceTokens(string source, List<ScriptToken> tokens)
    {
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        var start = tokens[0].Start;
        var end = tokens[^1].End;
        return start <= end && end <= source.Length ? source[start..end] : string.Empty;
    }

    private static List<ScriptToken>? TokenizeScript(string source)
    {
        var tokens = new List<ScriptToken>();
        var pendingHeredocs = new List<(string Delimiter, bool StripTabs)>();
        var canStartComment = true;
        var i = 0;

        while (i < source.Length)
        {
            var c = source[i];
            if (c is ' ' or '\t')
            {
                i++;
                canStartComment = true;
                continue;
            }

            if ((c == '\\' || c == '`') && i + 1 < source.Length && source[i + 1] == '\n')
            {
                i += 2;
                canStartComment = true;
                continue;
            }

            if (c == '\n')
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.Newline, i, i + 1, "\n"));
                i++;
                canStartComment = true;
                if (pendingHeredocs.Count > 0)
                {
                    if (!TryConsumeHeredocBodies(source, ref i, pendingHeredocs))
                    {
                        return null;
                    }

                    pendingHeredocs.Clear();
                }

                continue;
            }

            if (canStartComment && c == '<' && i + 1 < source.Length && source[i + 1] == '#')
            {
                var closeIdx = source.IndexOf("#>", i + 2, StringComparison.Ordinal);
                if (closeIdx < 0)
                {
                    return null;
                }

                i = closeIdx + 2;
                canStartComment = true;
                continue;
            }

            if (canStartComment && c == '#')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '@' && i + 2 < source.Length && source[i + 1] is '"' or '\'' && source[i + 2] == '\n')
            {
                var start = i;
                var endMarker = $"\n{source[i + 1]}@";
                var endIdx = source.IndexOf(endMarker, i + 2, StringComparison.Ordinal);
                if (endIdx < 0)
                {
                    return null;
                }

                i = endIdx + endMarker.Length;
                tokens.Add(new ScriptToken(ScriptTokenKind.QuotedString, start, i, source[start..i]));
                canStartComment = false;
                continue;
            }

            if (c == '<' && i + 2 < source.Length && source[i + 1] == '<' && source[i + 2] == '<')
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.HereString, i, i + 3, "<<<"));
                i += 3;
                canStartComment = false;
                continue;
            }

            if (c == '<' && i + 1 < source.Length && source[i + 1] == '<')
            {
                var start = i;
                if (!TryParseHeredocHeader(source, ref i, out var delimiter, out var stripTabs))
                {
                    return null;
                }

                pendingHeredocs.Add((delimiter, stripTabs));
                tokens.Add(new ScriptToken(ScriptTokenKind.Heredoc, start, i, source[start..i]));
                canStartComment = false;
                continue;
            }

            if (c == '\'')
            {
                var start = i;
                if (!TrySkipSingleQuoted(source, ref i))
                {
                    return null;
                }

                tokens.Add(new ScriptToken(ScriptTokenKind.QuotedString, start, i, source[start..i]));
                canStartComment = false;
                continue;
            }

            if (c == '"')
            {
                var start = i;
                if (!TrySkipDoubleQuoted(source, ref i))
                {
                    return null;
                }

                tokens.Add(new ScriptToken(ScriptTokenKind.QuotedString, start, i, source[start..i]));
                canStartComment = false;
                continue;
            }

            if (c == ';')
            {
                if (i + 1 < source.Length && source[i + 1] is ';' or '&')
                {
                    var len = source[i + 1] == ';' && i + 2 < source.Length && source[i + 2] == '&' ? 3 : 2;
                    tokens.Add(new ScriptToken(ScriptTokenKind.DoubleSemicolon, i, i + len, source[i..(i + len)]));
                    i += len;
                }
                else
                {
                    tokens.Add(new ScriptToken(ScriptTokenKind.Semicolon, i, i + 1, ";"));
                    i++;
                }

                canStartComment = true;
                continue;
            }

            if (c == '&')
            {
                if (i + 1 < source.Length && source[i + 1] == '&')
                {
                    tokens.Add(new ScriptToken(ScriptTokenKind.And, i, i + 2, "&&"));
                    i += 2;
                }
                else
                {
                    tokens.Add(new ScriptToken(ScriptTokenKind.Background, i, i + 1, "&"));
                    i++;
                }

                canStartComment = true;
                continue;
            }

            if (c == '|')
            {
                if (i + 1 < source.Length && source[i + 1] == '|')
                {
                    tokens.Add(new ScriptToken(ScriptTokenKind.Or, i, i + 2, "||"));
                    i += 2;
                }
                else if (i + 1 < source.Length && source[i + 1] == '&')
                {
                    tokens.Add(new ScriptToken(ScriptTokenKind.Pipe, i, i + 2, "|&"));
                    i += 2;
                }
                else
                {
                    tokens.Add(new ScriptToken(ScriptTokenKind.Pipe, i, i + 1, "|"));
                    i++;
                }

                canStartComment = true;
                continue;
            }

            if (c == '(' && i + 1 < source.Length && source[i + 1] == '(')
            {
                var start = i;
                i++;
                if (!TrySkipBalancedDelimiter(source, ref i, '(', ')'))
                {
                    return null;
                }

                tokens.Add(new ScriptToken(ScriptTokenKind.Word, start, i, source[start..i]));
                canStartComment = false;
                continue;
            }

            if (c == '(')
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.ParenOpen, i, i + 1, "("));
                i++;
                canStartComment = true;
                continue;
            }

            if (c == ')')
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.ParenClose, i, i + 1, ")"));
                i++;
                canStartComment = false;
                continue;
            }

            if (c == '{')
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.BraceOpen, i, i + 1, "{"));
                i++;
                canStartComment = true;
                continue;
            }

            if (c == '}')
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.BraceClose, i, i + 1, "}"));
                i++;
                canStartComment = false;
                continue;
            }

            var atTokenBoundary = i == 0 || IsShellSeparator(source[i - 1]);
            if (atTokenBoundary && c == '[' && i + 1 < source.Length && source[i + 1] == '['
                && (i + 2 == source.Length || IsShellSeparator(source[i + 2])))
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.DoubleBracketOpen, i, i + 2, "[["));
                i += 2;
                canStartComment = true;
                continue;
            }

            if (atTokenBoundary && c == ']' && i + 1 < source.Length && source[i + 1] == ']'
                && (i + 2 == source.Length || IsShellSeparator(source[i + 2])))
            {
                tokens.Add(new ScriptToken(ScriptTokenKind.DoubleBracketClose, i, i + 2, "]]"));
                i += 2;
                canStartComment = false;
                continue;
            }

            var wordStart = i;
            while (i < source.Length)
            {
                var wc = source[i];
                if (IsShellSeparator(wc))
                {
                    break;
                }

                if (wc == '<' && i + 1 < source.Length && source[i + 1] == '<')
                {
                    break;
                }

                if ((wc == '\\' || wc == '`') && i + 1 < source.Length)
                {
                    i += 2;
                    continue;
                }

                if (wc == '\'')
                {
                    if (!TrySkipSingleQuoted(source, ref i)) return null;
                    continue;
                }

                if (wc == '"')
                {
                    if (!TrySkipDoubleQuoted(source, ref i)) return null;
                    continue;
                }

                if ((wc == '$' || wc == '@') && i + 1 < source.Length && source[i + 1] == '(')
                {
                    i += 2;
                    if (!TrySkipBalancedDelimiter(source, ref i, '(', ')')) return null;
                    continue;
                }

                if ((wc == '$' || wc == '@') && i + 1 < source.Length && source[i + 1] == '{')
                {
                    i += 2;
                    if (!TrySkipBalancedDelimiter(source, ref i, '{', '}')) return null;
                    continue;
                }

                i++;
            }

            if (i == wordStart)
            {
                return null;
            }

            tokens.Add(new ScriptToken(ScriptTokenKind.Word, wordStart, i, source[wordStart..i]));
            canStartComment = false;
        }

        return pendingHeredocs.Count == 0 ? tokens : null;
    }

    private static bool IsShellSeparator(char c) =>
        c is ' ' or '\t' or '\n' or ';' or '&' or '|' or '(' or ')' or '{' or '}';

    private static bool TrySkipSingleQuoted(string source, ref int i)
    {
        i++;
        while (i < source.Length)
        {
            if (source[i] == '\'')
            {
                if (i + 1 < source.Length && source[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }

                i++;
                return true;
            }

            i++;
        }

        return false;
    }

    private static bool TrySkipDoubleQuoted(string source, ref int i)
    {
        i++;
        while (i < source.Length)
        {
            var c = source[i];
            if (c is '\\' or '`')
            {
                if (i + 1 >= source.Length)
                {
                    return false;
                }

                i += 2;
                continue;
            }

            if (c == '$' && i + 1 < source.Length && source[i + 1] == '(')
            {
                i += 2;
                if (!TrySkipBalancedDelimiter(source, ref i, '(', ')'))
                {
                    return false;
                }

                continue;
            }

            if (c == '$' && i + 1 < source.Length && source[i + 1] == '{')
            {
                i += 2;
                if (!TrySkipBalancedDelimiter(source, ref i, '{', '}'))
                {
                    return false;
                }

                continue;
            }

            if (c == '"')
            {
                i++;
                return true;
            }

            i++;
        }

        return false;
    }

    private static bool TrySkipBalancedDelimiter(string source, ref int i, char openChar, char closeChar)
    {
        var depth = 1;
        while (i < source.Length)
        {
            var c = source[i];
            if (c is '\\' or '`' && i + 1 < source.Length)
            {
                i += 2;
                continue;
            }

            if (c == '\'')
            {
                if (!TrySkipSingleQuoted(source, ref i)) return false;
                continue;
            }

            if (c == '"')
            {
                if (!TrySkipDoubleQuoted(source, ref i)) return false;
                continue;
            }

            if (c == openChar)
            {
                depth++;
            }
            else if (c == closeChar)
            {
                depth--;
                if (depth == 0)
                {
                    i++;
                    return true;
                }
            }

            i++;
        }

        return false;
    }

    private static bool TryParseHeredocHeader(string source, ref int i, out string delimiter, out bool stripTabs)
    {
        i += 2;
        stripTabs = false;
        if (i < source.Length && source[i] == '-')
        {
            stripTabs = true;
            i++;
        }

        while (i < source.Length && source[i] is ' ' or '\t')
        {
            i++;
        }

        var sb = new StringBuilder();
        while (i < source.Length && !IsShellSeparator(source[i]) && source[i] is not '<' and not '>')
        {
            var c = source[i];
            if (c == '\\' && i + 1 < source.Length)
            {
                sb.Append(source[i + 1]);
                i += 2;
                continue;
            }

            if (c is '\'' or '"')
            {
                var q = c;
                i++;
                while (i < source.Length && source[i] != q)
                {
                    sb.Append(source[i]);
                    i++;
                }

                if (i >= source.Length)
                {
                    delimiter = string.Empty;
                    return false;
                }

                i++;
                continue;
            }

            sb.Append(c);
            i++;
        }

        delimiter = sb.ToString();
        return delimiter.Length > 0;
    }

    private static bool TryConsumeHeredocBodies(string source, ref int i, List<(string Delimiter, bool StripTabs)> pendingHeredocs)
    {
        foreach (var (delimiter, stripTabs) in pendingHeredocs)
        {
            var found = false;
            while (i <= source.Length)
            {
                var lineEnd = source.IndexOf('\n', i);
                var nextIdx = lineEnd < 0 ? source.Length + 1 : lineEnd + 1;
                var line = lineEnd < 0 ? source[i..] : source[i..lineEnd];
                var candidate = stripTabs ? line.TrimStart('\t') : line;
                i = nextIdx;
                if (candidate == delimiter)
                {
                    found = true;
                    break;
                }

                if (lineEnd < 0)
                {
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private enum ScriptTokenKind
    {
        Word,
        QuotedString,
        DoubleBracketOpen,
        DoubleBracketClose,
        ParenOpen,
        ParenClose,
        BraceOpen,
        BraceClose,
        Semicolon,
        DoubleSemicolon,
        Newline,
        And,
        Or,
        Pipe,
        Background,
        Heredoc,
        HereString,
    }

    private enum BlockStopMode
    {
        TopLevel,
        BashIfThen,
        BashIfTail,
        BashLoop,
        BashCaseArm,
        BraceBlock,
        ParenBlock,
    }

    private readonly record struct ScriptToken(ScriptTokenKind Kind, int Start, int End, string Text);

    private struct ScanOutcome
    {
        public bool Matched;
        public bool SawFailingExit;
        public bool SawNonFailingExit;
        public bool SawUnsafeConstruct;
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

    [GeneratedRegex(@"^[1-9][0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PositiveExitCodePattern();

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
