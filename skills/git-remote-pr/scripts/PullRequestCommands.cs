using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;

internal static class PullRequestApp
{
    private const string Usage = """
        git-remote-pr prepare [--output-directory <path>] [--repository <owner/repo>] [--base <branch>]
        git-remote-pr themes  --evidence-file <path>
        git-remote-pr plan    --evidence-file <path> --body-file <path> --title <title> [--draft]
        git-remote-pr execute --plan-file <path> --approval-id <APR-...>
        Common: [--timeout-seconds <n>] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
        PowerShell-style names such as -OutputDirectory are accepted too.
        """;

    private static readonly Dictionary<string, string[]> Known = new(StringComparer.Ordinal)
    {
        ["prepare"] = ["outputdirectory", "repository", "base"],
        ["themes"] = ["evidencefile"],
        ["plan"] = ["evidencefile", "bodyfile", "title"],
        ["execute"] = ["planfile", "approvalid"],
    };

    private static readonly string[] Common = ["timeoutseconds", "progressfile", "heartbeatseconds"];

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = PullRequestRules.Utf8;
        var command = args.Length == 0 ? "help" : args[0];
        if (command is "help" or "--help" or "-h")
        {
            Console.Error.WriteLine(Usage);
            return 0;
        }

        Dictionary<string, string> values;
        HashSet<string> switches;
        TimeSpan timeout;
        TimeSpan heartbeat;
        try
        {
            (values, switches) = Parse(command, args[1..]);
            timeout = TimeSpan.FromSeconds(Number(values, "timeoutseconds", 900, 86400));
            heartbeat = TimeSpan.FromSeconds(Number(values, "heartbeatseconds", 10, 300));
            foreach (var required in command switch { "themes" => ["evidencefile"], "plan" => ["evidencefile", "bodyfile", "title"], "execute" => ["planfile"], _ => Array.Empty<string>() })
            {
                if (!values.ContainsKey(required)) throw new InvalidOperationException($"{command} requires {required}.\n{Usage}");
            }

            if (values.TryGetValue("progressfile", out var requested))
            {
                ValidateProgressPath(command, values, requested);
            }
        }
        catch (InvalidOperationException exception)
        {
            WriteFailure(exception.Message);
            return 1;
        }

        using var stop = new CancellationTokenSource(timeout);
        var interrupted = false;
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Volatile.Write(ref interrupted, true);
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        using var progress = new OperationProgress(command, values.GetValueOrDefault("progressfile"), heartbeat, switches.Contains("quiet"), switches.Contains("noheartbeat"));
        var commands = new PullRequestCommands(new Tools(Directory.GetCurrentDirectory(), stop.Token), progress.Step);
        try
        {
            var result = command switch
            {
                "prepare" => await commands.PrepareAsync(values.GetValueOrDefault("outputdirectory"), values.GetValueOrDefault("repository"), values.GetValueOrDefault("base")),
                "themes" => commands.Themes(values["evidencefile"]),
                "plan" => await commands.PlanAsync(values["evidencefile"], values["bodyfile"], values["title"], switches.Contains("draft")),
                _ => await commands.ExecuteAsync(values["planfile"], values.GetValueOrDefault("approvalid"), Describe),
            };
            Console.Out.WriteLine(result);
            progress.Finish("succeeded", 0, $"{command} finished");
            return 0;
        }
        catch (Exception exception)
        {
            var message = Describe(exception);
            WriteFailure(message);
            progress.Finish(exception is OperationCanceledException && Volatile.Read(ref interrupted) ? "cancelled" : "failed", 1, message.Split('\n')[0]);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }

        string Describe(Exception exception) => exception is not OperationCanceledException ? exception.Message
            : Volatile.Read(ref interrupted) ? "The operation was cancelled." : FormattableString.Invariant($"The operation timed out after {timeout.TotalSeconds:0} seconds.");
    }

    private static (Dictionary<string, string> Values, HashSet<string> Switches) Parse(string command, string[] args)
    {
        if (!Known.TryGetValue(command, out var known)) throw new InvalidOperationException($"Unknown command '{command}'.\n{Usage}");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var switches = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var name = args[index].Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            var option = args[index].StartsWith('-');
            if (option && (name is "quiet" or "noheartbeat" || (command == "plan" && name == "draft") || (command == "execute" && name == "approved")))
            {
                switches.Add(name);
            }
            else if (option && (known.Contains(name) || Common.Contains(name)))
            {
                if (index + 1 >= args.Length) throw new InvalidOperationException($"Missing value for {args[index]}.");
                values[name] = args[++index];
            }
            else
            {
                throw new InvalidOperationException($"Unknown argument '{args[index]}' for {command}.\n{Usage}");
            }
        }

        return (values, switches);
    }

    private static void ValidateProgressPath(string command, Dictionary<string, string> values, string requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) throw new InvalidOperationException("--progress-file cannot be empty.");
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = NormalizePath(requested);
        if (Directory.Exists(full))
        {
            throw new InvalidOperationException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
        }

        foreach (var (label, path) in ReservedPaths(command, values))
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var reserved = NormalizePath(path);
            if (string.Equals(full, reserved, comparison))
            {
                throw new InvalidOperationException($"--progress-file '{full}' overlaps {label} '{reserved}'. Choose a separate --progress-file path; nothing was written.");
            }
        }

        if (!OperationProgress.IsReplaceable(full))
        {
            throw new InvalidOperationException($"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
        }
    }

    private static IEnumerable<(string Label, string Path)> ReservedPaths(string command, Dictionary<string, string> values)
    {
        if (command == "prepare" && values.TryGetValue("outputdirectory", out var outputDirectory) && !string.IsNullOrWhiteSpace(outputDirectory))
        {
            var fullOutput = NormalizePath(outputDirectory);
            yield return ("--output-directory", fullOutput);
            yield return ("prepare output evidence.json", Path.Combine(fullOutput, "evidence.json"));
            yield return ("prepare output final.patch", Path.Combine(fullOutput, "final.patch"));
            yield return ("prepare output template.md", Path.Combine(fullOutput, "template.md"));
        }
        else if (command == "themes")
        {
            yield return ("--evidence-file", values["evidencefile"]);
        }
        else if (command == "plan")
        {
            var evidencePath = NormalizePath(values["evidencefile"]);
            var directory = Path.GetDirectoryName(evidencePath)!;
            yield return ("--evidence-file", evidencePath);
            yield return ("--body-file", values["bodyfile"]);
            yield return ("plan output plan.json", Path.Combine(directory, "plan.json"));
            yield return ("plan output preview.md", Path.Combine(directory, "preview.md"));
            yield return ("invalidation marker approval-invalidated.json", Path.Combine(directory, "approval-invalidated.json"));
        }
        else if (command == "execute")
        {
            var planPath = NormalizePath(values["planfile"]);
            var directory = Path.GetDirectoryName(planPath)!;
            yield return ("--plan-file", planPath);
            yield return ("invalidation marker approval-invalidated.json", Path.Combine(directory, "approval-invalidated.json"));
            foreach (var referenced in ReferencedPlanInputs(planPath))
            {
                yield return referenced;
            }
        }
    }

    private static IEnumerable<(string Label, string Path)> ReferencedPlanInputs(string planPath)
    {
        if (!File.Exists(planPath)) return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(planPath)) is not JsonObject plan) return [];
            var paths = new List<(string Label, string Path)>();
            foreach (var (key, label) in new[] { ("evidence_file", "plan evidence_file"), ("body_file", "plan body_file"), ("preview_file", "plan preview_file") })
            {
                if (PullRequestRules.Text(plan[key]) is { Length: > 0 } path) paths.Add((label, path));
            }
            return paths;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static string NormalizePath(string path)
    {
        var expanded = Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
    }

    private static int Number(Dictionary<string, string> values, string name, int fallback, int maximum) =>
        !values.TryGetValue(name, out var text) ? fallback
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= maximum ? number
        : throw new InvalidOperationException($"{name} must be an integer between 1 and {maximum}.");

    /// <summary>Some noninteractive hosts show stdout only, so a failure is visible on both streams.</summary>
    private static void WriteFailure(string message)
    {
        Console.Out.WriteLine($"ERROR: {message}");
        Console.Error.WriteLine(message);
    }
}

internal sealed class PullRequestCommands(Tools tools, Action<string> step)
{
    public async Task<string> PrepareAsync(string? output, string? repository, string? baseName)
    {
        var (evidence, directory) = await new Collector(tools, step).CollectAsync(repository, baseName, output, writeArtifacts: true);
        var evidencePath = Path.Combine(directory, "evidence.json");
        await File.WriteAllTextAsync(evidencePath, evidence.ToJsonString(PullRequestRules.Indented), PullRequestRules.Utf8);
        return new JsonObject
        {
            ["evidence"] = evidencePath,
            ["patch"] = Path.Combine(directory, "final.patch"),
            ["template"] = evidence["template_path"] is null ? null : Path.Combine(directory, "template.md"),
            ["action"] = evidence["action"]!.DeepClone(),
            ["title"] = evidence["title"]!.DeepClone(),
            ["commit_count"] = evidence["commit_count"]!.DeepClone(),
            ["changed_file_count"] = evidence["changed_file_count"]!.DeepClone(),
        }.ToJsonString(PullRequestRules.Compact);
    }

    public string Themes(string evidenceFile)
    {
        var evidence = ReadObject(evidenceFile);
        return new JsonObject
        {
            ["themes"] = new JsonArray([.. PullRequestRules.GetThemes(evidence).Select(group => (JsonNode)new JsonObject { ["theme"] = group.Theme, ["count"] = group.Paths.Length })]),
            ["unassigned"] = new JsonArray([.. PullRequestRules.GetUnassignedPaths(evidence).Select(path => (JsonNode)path)]),
        }.ToJsonString(PullRequestRules.Indented);
    }

    public async Task<string> PlanAsync(string evidenceFile, string bodyFile, string title, bool draft)
    {
        step("checking the draft");
        var root = await RootAsync();
        var evidencePath = await tools.GetScratchPathAsync(evidenceFile, root);
        var bodyPath = await tools.GetScratchPathAsync(bodyFile, root);
        var planPath = Path.Combine(Path.GetDirectoryName(evidencePath)!, "plan.json");
        var previewPath = Path.Combine(Path.GetDirectoryName(evidencePath)!, "preview.md");
        if (File.Exists(InvalidationPath(planPath)))
        {
            throw new InvalidOperationException("This approval transaction is invalidated. Preserve its artifacts. Only an explicit refresh request may start preparation in a new scratch workspace.");
        }

        // A failed re-plan must not leave an earlier plan or preview looking current.
        File.Delete(planPath);
        File.Delete(previewPath);
        var evidence = ReadObject(evidencePath);
        var body = await File.ReadAllTextAsync(bodyPath, PullRequestRules.Utf8);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(body)) throw new InvalidOperationException("PR title and body must both be nonempty.");
        if (body.Contains("diffhunk://", StringComparison.Ordinal)) throw new InvalidOperationException("PR body contains a non-portable diffhunk reference.");
        if (string.IsNullOrEmpty(Text(evidence["template_path"]))) PullRequestRules.AssertBodyStructure(body);
        PullRequestRules.AssertThemeCoverage(evidence, body);
        var existing = evidence["existing_pr"] as JsonObject;
        if (draft && existing is not null && !PullRequestRules.Flag(existing["draft"])) throw new InvalidOperationException("An existing ready PR cannot be converted to draft by this workflow.");

        var assignee = Text(evidence["assignee"]);
        var titleChange = existing is null || Text(existing["title"]) != title;
        var bodyChange = existing is null || Text(existing["body"]) != body;
        var metadata = existing is null ? "CREATE" : titleChange || bodyChange ? "UPDATE" : "NONE";
        var assignmentWrite = existing is null || !PullRequestRules.Names(existing["assignees"]).Contains(assignee, StringComparer.OrdinalIgnoreCase);
        var plan = new JsonObject
        {
            ["schema"] = "codebeltnet/git-remote-pr/plan/3",
            ["evidence_file"] = evidencePath,
            ["evidence_hash"] = PullRequestRules.HashFile(evidencePath),
            ["snapshot_key"] = PullRequestRules.GetSnapshotKey(evidence),
            ["body_file"] = bodyPath,
            ["body_hash"] = PullRequestRules.HashFile(bodyPath),
            ["title"] = title,
            ["draft"] = existing is null ? draft : PullRequestRules.Flag(existing["draft"]),
            ["action"] = evidence["action"]?.DeepClone(),
            ["repository"] = evidence["repository"]?.DeepClone(),
            ["base"] = evidence["base"]?.DeepClone(),
            ["head"] = evidence["remote_branch"]?.DeepClone(),
            ["head_repository"] = evidence["head_repository"]?.DeepClone(),
            ["assignee"] = assignee,
            ["push_required"] = PullRequestRules.Flag(evidence["push_required"]),
            ["set_upstream_required"] = PullRequestRules.Flag(evidence["set_upstream_required"]),
            ["metadata_write"] = metadata,
            ["assignment_write"] = assignmentWrite,
            ["existing_pr_number"] = existing?["number"]?.DeepClone(),
            ["existing_pr_url"] = existing?["url"]?.DeepClone(),
            ["commit_count"] = evidence["commit_count"]?.DeepClone(),
            ["changed_file_count"] = evidence["changed_file_count"]?.DeepClone(),
            ["preview_file"] = previewPath,
        };
        var preview = Render(evidence, plan, title, body, titleChange, bodyChange);
        plan["review_hash"] = PullRequestRules.Hash(PullRequestRules.Utf8.GetBytes(preview));
        var approvalId = PullRequestRules.GetApprovalId(plan);
        plan["approval_id"] = approvalId;
        await File.WriteAllTextAsync(previewPath, PullRequestRules.SetApprovalSlots(preview, PullRequestRules.ApprovalPlaceholder, approvalId), PullRequestRules.Utf8);
        plan["preview_hash"] = PullRequestRules.HashFile(previewPath);
        var text = plan.ToJsonString(PullRequestRules.Indented);
        await File.WriteAllTextAsync(planPath, text, PullRequestRules.Utf8);
        return text;
    }

    public async Task<string> ExecuteAsync(string planFile, string? approvalId, Func<Exception, string> describe)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            throw new InvalidOperationException("An exact approval ID is required: -ApprovalId APR-... from the presented preview. -Approved alone and generic conversational approval do not authorize execution.");
        }

        if (!File.Exists(planFile)) throw new InvalidOperationException("Prepared plan file is missing.");
        var plan = ReadObject(planFile);
        if (approvalId != Text(plan["approval_id"]))
        {
            throw new InvalidOperationException("Approval ID does not match this prepared plan. Use only the exact approval phrase from the existing preview; do not regenerate it.");
        }

        var root = await RootAsync();
        await tools.GetScratchPathAsync(planFile, root);
        if (File.Exists(InvalidationPath(planFile)))
        {
            throw new InvalidOperationException($"Approval {approvalId} is already invalidated. No remote writes were performed. Only an explicit refresh request may start a new approval transaction in a new scratch workspace.");
        }

        // From here on, every failure ends this approval.
        var state = new ExecutionState();
        try
        {
            var (expected, body) = await VerifyArtifactsAsync(plan, approvalId, root);
            return await WriteAsync(plan, expected, body, state);
        }
        catch (Exception exception)
        {
            var reason = describe(exception);
            var message = $"Approval {approvalId} was invalidated because material state changed after the preview.\n{reason}"
                + (state.WritesStarted ? "\nRemote writes may have occurred; see the partial-state diagnostic." : "\nNo remote writes were performed.")
                + "\nExecution left evidence.json, body.md, plan.json, and preview.md unchanged.\nIf this change is intentional, ask me to refresh the PR preview.";
            var marker = new JsonObject { ["approval_id"] = approvalId, ["reason"] = reason };
            await File.WriteAllTextAsync(InvalidationPath(planFile), marker.ToJsonString(PullRequestRules.Indented), PullRequestRules.Utf8);
            var partial = state.Url is not null ? $"PR URL: {state.Url}. " : state.Pushed ? "Branch push succeeded. " : string.Empty;
            throw new InvalidOperationException(partial + message, exception);
        }
    }

    private async Task<(JsonObject Expected, string Body)> VerifyArtifactsAsync(JsonObject plan, string approvalId, string root)
    {
        step("verifying the approved plan");
        if (string.IsNullOrWhiteSpace(Text(plan["title"]))) throw new InvalidOperationException("Prepared title is empty.");
        if (plan["draft"] is not JsonValue draft || !draft.TryGetValue<bool>(out _)) throw new InvalidOperationException("Prepared draft state is invalid.");
        var previewFile = Text(plan["preview_file"]);
        if (string.IsNullOrWhiteSpace(previewFile)) throw new InvalidOperationException("Prepared preview file is missing.");
        var previewHash = Text(plan["preview_hash"]);
        if (string.IsNullOrWhiteSpace(previewHash)) throw new InvalidOperationException("Prepared preview binding is missing.");
        await tools.GetScratchPathAsync(previewFile, root);
        if (!File.Exists(previewFile)) throw new InvalidOperationException("Prepared preview file is missing.");
        var previewBytes = await File.ReadAllBytesAsync(previewFile);
        if (PullRequestRules.Hash(previewBytes) != previewHash) throw new InvalidOperationException("Prepared preview changed after planning.");

        // Strict UTF-8 keeps every byte through normalization, including any BOM.
        var normalized = PullRequestRules.SetApprovalSlots(new UTF8Encoding(false, true).GetString(previewBytes), approvalId, PullRequestRules.ApprovalPlaceholder);
        if (PullRequestRules.Hash(PullRequestRules.Utf8.GetBytes(normalized)) != Text(plan["review_hash"]))
        {
            throw new InvalidOperationException("Prepared normalized review hash changed after the preview; the approval ID no longer matches.");
        }

        if (PullRequestRules.GetApprovalId(plan) != approvalId) throw new InvalidOperationException("Prepared write intent changed after the preview; the approval ID no longer matches.");
        var evidenceFile = Text(plan["evidence_file"]);
        var bodyFile = Text(plan["body_file"]);
        if (!File.Exists(evidenceFile)) throw new InvalidOperationException("Prepared evidence file is missing.");
        if (!File.Exists(bodyFile)) throw new InvalidOperationException("Prepared body file is missing.");
        var expected = ReadObject(evidenceFile);
        var body = await File.ReadAllTextAsync(bodyFile, PullRequestRules.Utf8);
        if (string.IsNullOrWhiteSpace(body)) throw new InvalidOperationException("PR description is empty.");
        if (body.Contains("diffhunk://", StringComparison.Ordinal)) throw new InvalidOperationException("PR description contains non-portable diffhunk references.");
        PullRequestRules.AssertThemeCoverage(expected, body);
        await tools.GetScratchPathAsync(evidenceFile, root);
        await tools.GetScratchPathAsync(bodyFile, root);
        if (PullRequestRules.HashFile(evidenceFile) != Text(plan["evidence_hash"]) || PullRequestRules.HashFile(bodyFile) != Text(plan["body_hash"]) || PullRequestRules.GetSnapshotKey(expected) != Text(plan["snapshot_key"]))
        {
            throw new InvalidOperationException("Prepared body or evidence changed after the preview.");
        }

        return (expected, body);
    }

    private async Task<string> WriteAsync(JsonObject plan, JsonObject expected, string body, ExecutionState state)
    {
        var title = Text(plan["title"])!;
        var draft = PullRequestRules.Flag(plan["draft"]);
        var bodyFile = Text(plan["body_file"])!;
        var collector = new Collector(tools, step);
        var (fresh, _) = await collector.CollectAsync(Text(expected["repository"]), Text(expected["base"]), null, writeArtifacts: false);
        if (PullRequestRules.GetSnapshotKey(expected) != PullRequestRules.GetSnapshotKey(fresh)) throw new InvalidOperationException(PullRequestRules.GetDrift(expected, fresh));
        if (draft && expected["existing_pr"] is JsonObject ready && !PullRequestRules.Flag(ready["draft"])) throw new InvalidOperationException("An existing ready PR cannot be converted to draft by this workflow.");

        var repository = Text(fresh["repository"])!;
        var headRemote = Text(fresh["head_remote"])!;
        var remoteBranch = Text(fresh["remote_branch"])!;
        var headSha = Text(fresh["head_sha"])!;
        var assignee = Text(fresh["assignee"])!;
        var after = fresh;
        if (PullRequestRules.Flag(fresh["push_required"]))
        {
            step($"pushing to {headRemote}/{remoteBranch}");
            state.WritesStarted = true;
            string[] upstream = PullRequestRules.Flag(fresh["set_upstream_required"]) ? ["--set-upstream"] : [];
            await tools.GitAsync(["push", .. upstream, headRemote, $"HEAD:refs/heads/{remoteBranch}"]);
            state.Pushed = true;
            var remoteSha = await tools.GetRemoteShaAsync(headRemote, remoteBranch);
            if (remoteSha != headSha) throw new InvalidOperationException($"Remote head verification failed: expected {headSha}, got {remoteSha}.");
            (after, _) = await collector.CollectAsync(Text(expected["repository"]), Text(expected["base"]), null, writeArtifacts: false);
        }

        VerifyComparison(fresh, after);
        var existing = fresh["existing_pr"] as JsonObject;
        var hasAssignee = existing is not null && PullRequestRules.Names(existing["assignees"]).Contains(assignee, StringComparer.OrdinalIgnoreCase);
        var metadataChanged = existing is null || Text(existing["title"]) != title || Text(existing["body"]) != body;
        step("writing the pull request");
        string number;
        string result;
        if (existing is not null)
        {
            number = existing["number"]!.ToJsonString();
            state.Url = Text(existing["url"]);
            if (metadataChanged)
            {
                state.WritesStarted = true;
                await tools.GhAsync("pr", "edit", number, "--repo", repository, "--title", title, "--body-file", bodyFile);
            }

            result = metadataChanged || state.Pushed || !hasAssignee ? "updated" : "already up to date";
        }
        else
        {
            state.WritesStarted = true;
            string[] draftOption = draft ? ["--draft"] : [];
            state.Url = (await tools.GhAsync(["pr", "create", "--repo", repository, "--base", Text(fresh["base"])!, "--head", $"{Text(fresh["head_repository"])!.Split('/')[0]}:{remoteBranch}", "--title", title, "--body-file", bodyFile, .. draftOption])).Trim();
            var match = Regex.Match(state.Url, @"/pull/(\d+)$");
            if (!match.Success) throw new InvalidOperationException($"PR creation returned an unexpected URL: {state.Url}");
            number = match.Groups[1].Value;
            result = "created";
        }

        if (!hasAssignee)
        {
            state.WritesStarted = true;
            await tools.GhAsync("pr", "edit", number, "--repo", repository, "--add-assignee", assignee);
        }

        step("verifying the pull request on GitHub");
        await VerifyWrittenAsync(fresh, number, title, body, existing is null ? draft : PullRequestRules.Flag(existing["draft"]));
        return new JsonObject
        {
            ["result"] = result,
            ["url"] = state.Url,
            ["title"] = title,
            ["base"] = fresh["base"]!.DeepClone(),
            ["head"] = remoteBranch,
            ["assignee"] = assignee,
            ["commit_count"] = fresh["commit_count"]!.DeepClone(),
            ["changed_file_count"] = fresh["changed_file_count"]!.DeepClone(),
        }.ToJsonString(PullRequestRules.Compact);
    }

    private static void VerifyComparison(JsonObject fresh, JsonObject after)
    {
        if (PullRequestRules.Flag(after["set_upstream_required"]) || !Same("head_remote") || !Same("remote_branch"))
        {
            throw new InvalidOperationException("Upstream tracking verification failed after push. Stop before writing PR metadata.");
        }

        if (!Same("head_sha") || !Same("base_sha") || !Same("merge_base") || !Same("changed_file_count"))
        {
            throw new InvalidOperationException("The effective comparison changed after push. Stop before writing PR metadata.");
        }

        if (!PullRequestRules.Files(fresh).Select(Entry).SequenceEqual(PullRequestRules.Files(after).Select(Entry))) throw new InvalidOperationException("The effective comparison changed after push.");
        var before = fresh["existing_pr"] as JsonObject;
        var current = after["existing_pr"] as JsonObject;
        if (before is null != current is null
            || (before is not null && (new[] { "number", "title", "body", "draft", "assignees" }.Any(name => !PullRequestRules.SameJson(before[name], current![name])) || Text(current!["head_sha"]) != Text(fresh["head_sha"]))))
        {
            throw new InvalidOperationException("PR state changed after push. Stop before metadata writes.");
        }

        bool Same(string name) => PullRequestRules.SameJson(fresh[name], after[name]);
        static string Entry(JsonObject file) => $"{Text(file["status"])}:{Text(file["path"])}";
    }

    private async Task VerifyWrittenAsync(JsonObject fresh, string number, string title, string body, bool draft)
    {
        var repository = Text(fresh["repository"])!;
        var pr = await tools.GetAsync($"repos/{repository}/pulls/{number}");
        if (Text(pr["base"]?["ref"]) != Text(fresh["base"]) || Text(pr["head"]?["ref"]) != Text(fresh["remote_branch"])
            || !string.Equals(Text((pr["head"]?["repo"] as JsonObject)?["full_name"]), Text(fresh["head_repository"]), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Post-write verification: PR base or head differs from the intended branch pair.");
        }

        if (Text(pr["title"]) != title || Text(pr["body"]) != body) throw new InvalidOperationException("Post-write verification: persisted title or complete body differs from the prepared content.");
        if (PullRequestRules.Flag(pr["draft"]) != draft) throw new InvalidOperationException("Post-write verification: PR draft/ready state differs from the plan.");
        if (Text(pr["head"]?["sha"]) != Text(fresh["head_sha"])) throw new InvalidOperationException("Post-write verification: GitHub PR head SHA differs from local HEAD.");
        var issue = await tools.GetAsync($"repos/{repository}/issues/{number}");
        var assignee = Text(fresh["assignee"]);
        if (!(issue["assignees"] as JsonArray ?? []).Any(user => string.Equals(Text(user?["login"]), assignee, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Post-write verification: {assignee} is not assigned.");
        }

        var written = await tools.GetPagesAsync($"repos/{repository}/pulls/{number}/files?per_page=100");
        var files = PullRequestRules.Files(fresh).ToArray();
        if (written.Length != files.Length) throw new InvalidOperationException($"Post-write verification: GitHub lists {written.Length} files, but local base...head lists {files.Length}.");
        var byPath = written.ToLookup(file => Text(file["filename"]), StringComparer.Ordinal);
        foreach (var file in files)
        {
            var path = Text(file["path"]);
            var matches = byPath[path].ToArray();
            if (matches.Length != 1) throw new InvalidOperationException($"Post-write verification: changed path '{path}' is missing or duplicated on GitHub.");
            var kind = Text(file["status"])![0];
            var status = kind switch { 'A' => "added", 'M' => "modified", 'D' => "removed", 'R' => "renamed", 'C' => "copied", 'T' => "changed", _ => null };
            if (status is not null && Text(matches[0]["status"]) != status) throw new InvalidOperationException($"Post-write verification: status differs for '{path}'.");
            if (kind == 'R' && Text(matches[0]["previous_filename"]) != Text(file["old_path"])) throw new InvalidOperationException($"Post-write verification: rename source differs for '{path}'.");
        }
    }

    private static string Render(JsonObject evidence, JsonObject plan, string title, string body, bool titleChange, bool bodyChange)
    {
        var existingUrl = Text(plan["existing_pr_url"]);
        var head = Text(plan["head"]);
        var assignee = Text(plan["assignee"]);
        var pushRequired = PullRequestRules.Flag(plan["push_required"]);
        var assignmentWrite = PullRequestRules.Flag(plan["assignment_write"]);
        var metadata = Text(plan["metadata_write"]);
        var writes = new List<string>();
        if (pushRequired)
        {
            writes.Add($"Normal push to {Text(evidence["head_remote"])}/{head}" + (PullRequestRules.Flag(plan["set_upstream_required"]) ? "; set upstream tracking to the same branch" : string.Empty));
        }

        if (metadata == "CREATE") writes.Add("Create PR with the title and complete body below");
        if (metadata == "UPDATE") writes.Add("Edit PR with the title and complete body below");
        if (assignmentWrite) writes.Add($"Assign {assignee}");
        return string.Join('\n',
            $"# {Text(plan["action"])} PR preview",
            string.Empty,
            $"Approval ID: {PullRequestRules.ApprovalPlaceholder}",
            string.Empty,
            $"- Repository: {Text(plan["repository"])}",
            $"- Comparison: {Text(plan["base"])} <- {Text(plan["head_repository"])}:{head}",
            $"- State: {(PullRequestRules.Flag(plan["draft"]) ? "draft" : "ready")}",
            $"- Commits: {plan["commit_count"]?.ToJsonString()}; changed files: {plan["changed_file_count"]?.ToJsonString()}; assignee: {assignee}",
            $"- Push required: {pushRequired}",
            $"- Existing PR: {existingUrl ?? "None"}",
            $"- Replace body: {(metadata == "UPDATE" ? "Yes, the entire current body" : "No")}",
            $"- Changes: title={titleChange}; body={bodyChange}; assignment={assignmentWrite}",
            $"- Planned writes: {(writes.Count > 0 ? string.Join("; ", writes) : "None; verify already up to date")}",
            string.Empty,
            "## Proposed title",
            string.Empty,
            title,
            string.Empty,
            "## Proposed body",
            string.Empty,
            body + $"\n\nTo approve this exact preview, reply: approve {PullRequestRules.ApprovalPlaceholder}");
    }

    private async Task<string> RootAsync() => (await tools.GitAsync("rev-parse", "--show-toplevel")).Trim();

    private static string InvalidationPath(string planFile) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(planFile))!, "approval-invalidated.json");

    private static JsonObject ReadObject(string path) => JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidOperationException($"'{path}' is not a JSON object.");

    private static string? Text(JsonNode? node) => PullRequestRules.Text(node);

    private sealed class ExecutionState
    {
        public bool WritesStarted { get; set; }

        public bool Pushed { get; set; }

        public string? Url { get; set; }
    }
}

/// <summary>Reports one command from start to terminal state, on stderr and in the progress file.</summary>
internal sealed class OperationProgress : IDisposable
{
    private readonly string command;
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile file;
    private readonly Timer timer;
    private string current = "starting";
    private double stepStarted;
    private double lastLine;
    private bool finished;

    public OperationProgress(string command, string? path, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.command = command;
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat || quiet;
        file = new ProgressFile(
            string.IsNullOrWhiteSpace(path) ? Path.Combine(Path.GetTempPath(), "git-remote-pr", "progress", $"{command}-{Guid.NewGuid():N}.json") : path,
            $"git-remote-pr:{command}", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{command} in {Directory.GetCurrentDirectory()} | progressFile={file.Path}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Step(string name)
    {
        lock (gate)
        {
            current = name;
            stepStarted = watch.Elapsed.TotalSeconds;
            Publish(name);
            if (!quiet) Write("PROGRESS", name);
        }
    }

    public void Finish(string state, int exitCode, string summary)
    {
        lock (gate)
        {
            finished = true;
            file.Terminal(state, new ProgressCounts(1, 1, state == "succeeded" ? 0 : 1, 0, 0), summary, new { exitCode, summary });
            Write(state == "succeeded" ? "COMPLETE" : "FAILED", summary);
        }
    }

    public void Dispose() => timer.Dispose();

    public static bool IsReplaceable(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return true;
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.String
                && schema.GetString() == ProgressFile.Schema;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private void Beat(TimeSpan interval)
    {
        lock (gate)
        {
            if (finished) return;
            Publish("heartbeat");
            if (!noHeartbeat && watch.Elapsed.TotalSeconds - lastLine >= interval.TotalSeconds * 0.9)
            {
                Write("HEARTBEAT", FormattableString.Invariant($"{current} ({watch.Elapsed.TotalSeconds - stepStarted:0.0}s)"));
            }
        }
    }

    private void Publish(string lastEvent) => file.Running(
        new ProgressCounts(1, 0, 0, 1, 0), [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds - stepStarted, 1), null)], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s git-remote-pr | {message}"));
    }
}
