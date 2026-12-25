using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.GitRemotePr;

internal static class PullRequestApp
{
    /// <summary>The complete description that a targeted edit results in, which the plan binds and <c>execute</c> writes.</summary>
    public const string EditedDescription = "edited-description.md";

    private const string Usage = """
        git-remote-pr prepare --operation <create|update> [--output-directory <path>] [--repository <owner/repo>] [--base <branch>] [--published]
        git-remote-pr themes  --evidence-file <path>
        git-remote-pr plan    --evidence-file <path> --body-file <path> --title <title> [--draft] [--template <path>]
        git-remote-pr plan    --evidence-file <path> [--push] [--edit <fields>] [--title <title>] [--changes-file <path>] [--body-file <path>] [--template <path>]
        git-remote-pr execute --plan-file <path> --approval-id <APR-...>
        Common: [--timeout-seconds <n>] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
        PowerShell-style names such as -OutputDirectory are accepted too.
        prepare and plan only read from GitHub. execute pushes and writes the pull request, and needs the approval ID that plan printed.
        --operation says what the user asked for: a new pull request, or a change of the open one. prepare fails when the branch calls for
        the other one, so an edit never creates a pull request and a creation never changes one.
        The first plan form creates a pull request, and pushes the branch for it. The second applies to an open one: local commits
        stay local without --push, and its title, description and assignees stay as they are unless --edit names them, comma-separated: title (with --title), description (a targeted change, with
        --changes-file, a JSON array such as [{"old": "Tuesday", "new": "Thursday"}] whose old texts each occur once in it), full-description (replaces all of it, with --body-file) or assignee (adds the authenticated account).
        prepare --published compares the head that GitHub has instead of local HEAD, which may then be behind it or differ from it. Such evidence never plans a push.
        --template chooses the template of a complete description when the repository has several without a default.
        Exit codes: 0 finished, 1 failed or usage error.
        """;

    private static readonly Dictionary<string, string[]> Known = new(StringComparer.Ordinal)
    {
        ["prepare"] = ["operation", "outputdirectory", "repository", "base"],
        ["themes"] = ["evidencefile"],
        ["plan"] = ["evidencefile", "bodyfile", "changesfile", "title", "edit", "template"],
        ["execute"] = ["planfile", "approvalid"],
    };


    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = PullRequestRules.Utf8;
        var command = args.Length == 0 ? "help" : args[0];
        if (command is "help" or "--help" or "-h")
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        CommandArguments options;
        TimeSpan timeout;
        string? progressPath;
        try
        {
            if (!Known.TryGetValue(command, out var known)) throw new UsageException($"Unknown command '{command}'.\n{Usage}");
            string[] switches = command switch { "prepare" => ["published"], "plan" => ["draft", "push"], "execute" => ["approved"], _ => [] };
            options = CommandArguments.Parse(args[1..], [.. known, "timeoutseconds", .. CommandArguments.ObservabilityValues], [.. switches, .. CommandArguments.ObservabilitySwitches]);
            timeout = TimeSpan.FromSeconds(options.Number("timeoutseconds", 900, 1, 86400));
            foreach (var required in command switch { "prepare" => ["operation"], "themes" => ["evidencefile"], "plan" => ["evidencefile"], "execute" => ["planfile"], _ => Array.Empty<string>() })
            {
                if (options.Single(required) is null) throw new UsageException($"{command} requires {required}.\n{Usage}");
            }

            if (command == "prepare" && options.Single("operation") is not ("create" or "update")) throw new UsageException("--operation is create for a new pull request or update for an open one.");

            // The snapshot must replace neither an input nor a file the command writes.
            progressPath = options.ProgressTarget(ReservedPaths(command, options).Select(reserved => new ProgressGuardPath(reserved.Label, reserved.Path)));
        }
        catch (ArgumentException exception)
        {
            WriteFailure(exception.Message);
            await Console.Error.WriteLineAsync("For the options, run: git-remote-pr --help");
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
        using var progress = ProgressWriter.Begin("git-remote-pr", $"{command} in {Directory.GetCurrentDirectory()}", progressPath, $"git-remote-pr:{command}",
            options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
        var commands = new PullRequestCommands(new Tools(Directory.GetCurrentDirectory(), stop.Token), progress.Progress);
        try
        {
            var result = command switch
            {
                "prepare" => await commands.PrepareAsync(options.Required("operation").ToUpperInvariant(), options.Single("outputdirectory"), options.Single("repository"), options.Single("base"), options.Has("published")),
                "themes" => PullRequestCommands.Themes(options.Required("evidencefile")),
                "plan" => await commands.PlanAsync(options.Required("evidencefile"), options.Single("bodyfile"), options.Single("changesfile"), options.Single("title"), options.Single("edit"), options.Single("template"), options.Has("push"), options.Has("draft")),
                _ => await commands.ExecuteAsync(options.Required("planfile"), options.Single("approvalid"), Describe),
            };
            await Console.Out.WriteLineAsync(result);
            progress.Complete($"{command} finished", new { exitCode = 0, summary = $"{command} finished" });
            return 0;
        }
        catch (Exception exception)
        {
            var message = Describe(exception);
            WriteFailure(message);
            var summary = message.Split('\n')[0];
            if (exception is OperationCanceledException && Volatile.Read(ref interrupted)) progress.Cancelled(summary, new { exitCode = 1, summary });
            else progress.Failed(summary, new { exitCode = 1, summary });
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }

        string Describe(Exception exception)
        {
            if (exception is not OperationCanceledException) return exception.Message;
            if (Volatile.Read(ref interrupted)) return "The operation was cancelled.";
            return string.Create(CultureInfo.InvariantCulture, $"The operation timed out after {timeout.TotalSeconds:0} seconds.");
        }
    }

    private static IEnumerable<(string Label, string Path)> ReservedPaths(string command, CommandArguments values)
    {
        if (command == "prepare" && values.Single("outputdirectory") is { } outputDirectory && !string.IsNullOrWhiteSpace(outputDirectory))
        {
            var fullOutput = NormalizePath(outputDirectory);
            yield return ("--output-directory", fullOutput);
            yield return ("prepare output evidence.json", Path.Combine(fullOutput, "evidence.json"));
            yield return ("prepare output final.patch", Path.Combine(fullOutput, "final.patch"));
            yield return ("prepare output template.md", Path.Combine(fullOutput, "template.md"));
            yield return ("prepare output current-description.md", Path.Combine(fullOutput, "current-description.md"));
        }
        else if (command == "themes")
        {
            yield return ("--evidence-file", values.Required("evidencefile"));
        }
        else if (command == "plan")
        {
            var evidencePath = NormalizePath(values.Required("evidencefile"));
            var directory = Path.GetDirectoryName(evidencePath)!;
            yield return ("--evidence-file", evidencePath);
            if (values.Single("bodyfile") is { Length: > 0 } bodyFile) yield return ("--body-file", bodyFile);
            if (values.Single("changesfile") is { Length: > 0 } changesFile) yield return ("--changes-file", changesFile);
            yield return ("plan output edited-description.md", Path.Combine(directory, EditedDescription));
            yield return ("plan output plan.json", Path.Combine(directory, "plan.json"));
            yield return ("plan output preview.md", Path.Combine(directory, "preview.md"));
            yield return ("invalidation marker approval-invalidated.json", Path.Combine(directory, "approval-invalidated.json"));
        }
        else if (command == "execute")
        {
            var planPath = NormalizePath(values.Required("planfile"));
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

    /// <summary>Some noninteractive hosts show stdout only, so a failure is visible on both streams.</summary>
    private static void WriteFailure(string message)
    {
        Console.Out.WriteLine($"ERROR: {message}");
        Console.Error.WriteLine(message);
    }
}

internal sealed class PullRequestCommands(Tools tools, Action<string> step)
{
    public async Task<string> PrepareAsync(string operation, string? output, string? repository, string? baseName, bool published)
    {
        var (evidence, directory) = await new Collector(tools, step).CollectAsync(repository, baseName, output, writeArtifacts: true, published, operation);
        var evidencePath = Path.Combine(directory, "evidence.json");
        await File.WriteAllTextAsync(evidencePath, evidence.ToJsonString(PullRequestRules.Indented), PullRequestRules.Utf8);
        var existing = evidence["existing_pr"] as JsonObject;
        string? descriptionPath = null;
        if (existing is not null)
        {
            // An exact copy to quote from in a targeted edit.
            descriptionPath = Path.Combine(directory, "current-description.md");
            await File.WriteAllTextAsync(descriptionPath, Text(existing["body"]) ?? string.Empty, PullRequestRules.Utf8);
        }

        return new JsonObject
        {
            ["evidence"] = evidencePath,
            ["patch"] = Path.Combine(directory, "final.patch"),
            ["template"] = evidence["template_path"] is null ? null : Path.Combine(directory, "template.md"),
            ["template_candidates"] = evidence["template_candidates"]!.DeepClone(),
            ["action"] = evidence["action"]!.DeepClone(),
            ["existing_pr_url"] = existing?["url"]?.DeepClone(),
            ["current_description"] = descriptionPath,
            ["title"] = evidence["title"]!.DeepClone(),
            ["commit_count"] = evidence["commit_count"]!.DeepClone(),
            ["changed_file_count"] = evidence["changed_file_count"]!.DeepClone(),
            ["published_commit_count"] = evidence["published_commit_count"]?.DeepClone(),
            ["published_changed_file_count"] = evidence["published_changed_file_count"]?.DeepClone(),
            ["unpushed_commit_count"] = evidence["unpushed_commit_count"]?.DeepClone(),
        }.ToJsonString(PullRequestRules.Compact);
    }

    public static string Themes(string evidenceFile)
    {
        var evidence = ReadObject(evidenceFile);
        return new JsonObject
        {
            ["themes"] = new JsonArray([.. PullRequestRules.GetThemes(evidence).Select(group => (JsonNode)new JsonObject { ["theme"] = group.Theme, ["count"] = group.Paths.Length })]),
            ["unassigned"] = new JsonArray([.. PullRequestRules.GetUnassignedPaths(evidence).Select(path => (JsonNode)path)]),
        }.ToJsonString(PullRequestRules.Indented);
    }

    public async Task<string> PlanAsync(string evidenceFile, string? bodyFile, string? changesFile, string? newTitle, string? edit, string? template, bool push, bool draft)
    {
        step("checking the draft");
        var root = await RootAsync();
        var evidencePath = await tools.GetScratchPathAsync(evidenceFile, root);
        var bodyPath = string.IsNullOrEmpty(bodyFile) ? null : await tools.GetScratchPathAsync(bodyFile, root);
        var changesPath = string.IsNullOrEmpty(changesFile) ? null : await tools.GetScratchPathAsync(changesFile, root);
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
        var existing = evidence["existing_pr"] as JsonObject;
        var edits = PullRequestRules.GetEdits(existing, edit, newTitle is not null, bodyPath is not null, changesPath is not null);
        AssertPublication(evidence, existing, edits, push);
        var replacesBody = edits.Contains(PullRequestRules.EditFullDescription);
        if (changesPath is not null)
        {
            // From here on, a targeted edit is its result, so the preview, the approval and the write all use the same text.
            (var edited, replacesBody) = PullRequestRules.ApplyChanges(Text(existing!["body"]) ?? string.Empty, JsonNode.Parse(await File.ReadAllTextAsync(changesPath, PullRequestRules.Utf8)));
            bodyPath = Path.Combine(Path.GetDirectoryName(evidencePath)!, PullRequestApp.EditedDescription);
            await File.WriteAllTextAsync(bodyPath, edited, PullRequestRules.Utf8);
        }

        var pushes = PullRequestRules.Flag(evidence["push_required"]) && (existing is null || push);
        var (title, body, templatePath) = await ReadContentAsync(evidence, edits, newTitle, bodyPath, template);
        PullRequestRules.AssertDraft(existing, draft);

        var assignee = Text(evidence["assignee"]);
        var titleChange = existing is null || Text(existing["title"]) != title;
        var bodyChange = existing is null || (Text(existing["body"]) ?? string.Empty) != body;
        var assignmentWrite = existing is null || (edits.Contains(PullRequestRules.EditAssignee) && !PullRequestRules.Names(existing["assignees"]).Contains(assignee, StringComparer.OrdinalIgnoreCase));
        PullRequestRules.AssertAccess(evidence, push: existing is null || pushes, assignmentWrite);

        // What GitHub shows afterwards: local commits count only when this plan publishes them.
        var totals = existing is null || pushes ? string.Empty : "published_";
        var plan = new JsonObject
        {
            ["schema"] = "codebeltnet/git-remote-pr/plan/4",
            ["evidence_file"] = evidencePath,
            ["evidence_hash"] = PullRequestRules.HashFile(evidencePath),
            ["snapshot_key"] = PullRequestRules.GetSnapshotKey(evidence, edits),
            ["body_file"] = bodyPath,
            ["body_hash"] = bodyPath is null ? null : PullRequestRules.HashFile(bodyPath),
            ["template"] = templatePath,
            ["edit"] = new JsonArray([.. edits.Select(field => (JsonNode)field)]),
            ["title"] = title,
            ["draft"] = existing is null ? draft : PullRequestRules.Flag(existing["draft"]),
            ["action"] = evidence["action"]?.DeepClone(),
            ["repository"] = evidence["repository"]?.DeepClone(),
            ["base"] = evidence["base"]?.DeepClone(),
            ["head"] = evidence["remote_branch"]?.DeepClone(),
            ["head_repository"] = evidence["head_repository"]?.DeepClone(),
            ["assignee"] = assignee,
            ["push_required"] = pushes,
            ["set_upstream_required"] = pushes && PullRequestRules.Flag(evidence["set_upstream_required"]),
            ["metadata_write"] = MetadataWrite(existing, titleChange || bodyChange),
            ["assignment_write"] = assignmentWrite,
            ["existing_pr_number"] = existing?["number"]?.DeepClone(),
            ["existing_pr_url"] = existing?["url"]?.DeepClone(),
            ["commit_count"] = evidence[totals + "commit_count"]?.DeepClone(),
            ["changed_file_count"] = evidence[totals + "changed_file_count"]?.DeepClone(),
            ["preview_file"] = previewPath,
        };
        var preview = Render(evidence, plan, title, body, titleChange, bodyChange, replacesBody);
        plan["review_hash"] = PullRequestRules.Hash(PullRequestRules.Utf8.GetBytes(preview));
        var approvalId = PullRequestRules.GetApprovalId(plan);
        plan["approval_id"] = approvalId;
        await File.WriteAllTextAsync(previewPath, PullRequestRules.SetApprovalSlots(preview, PullRequestRules.ApprovalPlaceholder, approvalId), PullRequestRules.Utf8);
        plan["preview_hash"] = PullRequestRules.HashFile(previewPath);
        var text = plan.ToJsonString(PullRequestRules.Indented);
        await File.WriteAllTextAsync(planPath, text, PullRequestRules.Utf8);
        return text;
    }

    /// <summary>
    /// The title and description after this plan: the supplied text for a field it writes, the current one otherwise. The
    /// template is the one behind a complete description, and <see langword="null"/> when none applies.
    /// </summary>
    private static async Task<(string Title, string Body, string? Template)> ReadContentAsync(JsonObject evidence, string[] edits, string? newTitle, string? bodyPath, string? template)
    {
        var existing = evidence["existing_pr"] as JsonObject;
        var title = existing is null || edits.Contains(PullRequestRules.EditTitle) ? newTitle : Text(existing["title"]);
        if (string.IsNullOrWhiteSpace(title)) throw new InvalidOperationException("PR title and body must both be nonempty.");
        var isGenerated = PullRequestRules.IsGeneratedBody(existing, edits);
        var templatePath = PullRequestRules.GetTemplate(evidence, template, isGenerated);
        if (bodyPath is null) return (title, Text(existing?["body"]) ?? string.Empty, null);

        var body = await File.ReadAllTextAsync(bodyPath, PullRequestRules.Utf8);
        PullRequestRules.AssertBody(evidence, edits, body);
        if (isGenerated && string.IsNullOrWhiteSpace(templatePath)) PullRequestRules.AssertBodyStructure(body);
        return (title, body, isGenerated ? templatePath : null);
    }

    private static void AssertPublication(JsonObject evidence, JsonObject? existing, string[] edits, bool push)
    {
        if (push && existing is null) throw new InvalidOperationException("--push applies to an open pull request. Creating one already includes publishing its branch.");
        if (push && PullRequestRules.Flag(evidence["published_only"])) throw new InvalidOperationException("This evidence leaves local commits out, so it cannot plan a push. Prepare again without --published.");
        if (existing is not null && !push && edits.Contains(PullRequestRules.EditFullDescription) && PullRequestRules.CoversUnpublishedCommits(evidence))
        {
            throw new InvalidOperationException("A full description of this evidence covers local commits that are not on GitHub yet. Add --push when the user authorized pushing them, or prepare again with --published to describe only what GitHub has.");
        }
    }

    private static string MetadataWrite(JsonObject? existing, bool changes)
    {
        if (existing is null) return "CREATE";
        return changes ? "UPDATE" : "NONE";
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
            string partial;
            if (state.Url is not null)
            {
                partial = $"PR URL: {state.Url}. ";
            }
            else if (state.Pushed)
            {
                partial = "Branch push succeeded. ";
            }
            else
            {
                partial = string.Empty;
            }
            throw new InvalidOperationException(partial + message, exception);
        }
    }

    private async Task<(JsonObject Expected, string Body)> VerifyArtifactsAsync(JsonObject plan, string approvalId, string root)
    {
        step("verifying the approved plan");
        if (string.IsNullOrWhiteSpace(Text(plan["title"]))) throw new InvalidOperationException("Prepared title is empty.");
        if (plan["draft"] is not JsonValue draft || !draft.TryGetValue<bool>(out _)) throw new InvalidOperationException("Prepared draft state is invalid.");
        await VerifyPreviewAsync(plan, approvalId, root);
        if (PullRequestRules.GetApprovalId(plan) != approvalId) throw new InvalidOperationException("Prepared write intent changed after the preview; the approval ID no longer matches.");
        var evidenceFile = Text(plan["evidence_file"]);
        var bodyFile = Text(plan["body_file"]);
        if (!File.Exists(evidenceFile)) throw new InvalidOperationException("Prepared evidence file is missing.");
        if (bodyFile is not null && !File.Exists(bodyFile)) throw new InvalidOperationException("Prepared body file is missing.");
        await tools.GetScratchPathAsync(evidenceFile, root);
        if (bodyFile is not null) await tools.GetScratchPathAsync(bodyFile, root);
        var expected = ReadObject(evidenceFile);
        string[] edits = [.. PullRequestRules.Names(plan["edit"])];
        if (PullRequestRules.HashFile(evidenceFile) != Text(plan["evidence_hash"]) || (bodyFile is null ? null : PullRequestRules.HashFile(bodyFile)) != Text(plan["body_hash"]) || PullRequestRules.GetSnapshotKey(expected, edits) != Text(plan["snapshot_key"]))
        {
            throw new InvalidOperationException("Prepared body or evidence changed after the preview.");
        }

        if (bodyFile is null) return (expected, Text(expected["existing_pr"]?["body"]) ?? string.Empty);
        var body = await File.ReadAllTextAsync(bodyFile, PullRequestRules.Utf8);
        PullRequestRules.AssertBody(expected, edits, body);
        return (expected, body);
    }

    private async Task VerifyPreviewAsync(JsonObject plan, string approvalId, string root)
    {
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
    }

    private async Task<string> WriteAsync(JsonObject plan, JsonObject expected, string body, ExecutionState state)
    {
        var edits = PullRequestRules.Names(plan["edit"]).ToArray();
        var draft = PullRequestRules.Flag(plan["draft"]);
        var bodyFile = Text(plan["body_file"]);
        var collector = new Collector(tools, step);
        var published = PullRequestRules.Flag(expected["published_only"]);
        var (fresh, _) = await collector.CollectAsync(Text(expected["repository"]), Text(expected["base"]), null, writeArtifacts: false, published);
        if (PullRequestRules.GetSnapshotKey(expected, edits) != PullRequestRules.GetSnapshotKey(fresh, edits)) throw new InvalidOperationException(PullRequestRules.GetDrift(expected, fresh));
        PullRequestRules.AssertDraft(expected["existing_pr"] as JsonObject, draft);

        var assign = PullRequestRules.Flag(plan["assignment_write"]);
        PullRequestRules.AssertAccess(fresh, push: fresh["existing_pr"] is null || PullRequestRules.Flag(plan["push_required"]), assign);

        var repository = Text(fresh["repository"])!;
        var headRemote = Text(fresh["head_remote"])!;
        var remoteBranch = Text(fresh["remote_branch"])!;
        var headSha = Text(fresh["head_sha"])!;
        var assignee = Text(fresh["assignee"])!;
        if (PullRequestRules.Flag(plan["push_required"]))
        {
            step($"pushing to {headRemote}/{remoteBranch}");
            state.WritesStarted = true;
            string[] upstream = PullRequestRules.Flag(fresh["set_upstream_required"]) ? ["--set-upstream"] : [];
            await tools.GitAsync(["push", .. upstream, headRemote, $"HEAD:refs/heads/{remoteBranch}"]);
            state.Pushed = true;
            var remoteSha = await tools.GetRemoteShaAsync(headRemote, remoteBranch);
            if (remoteSha != headSha) throw new InvalidOperationException($"Remote head verification failed: expected {headSha}, got {remoteSha}.");
            var (after, _) = await collector.CollectAsync(Text(expected["repository"]), Text(expected["base"]), null, writeArtifacts: false, published);
            VerifyComparison(fresh, after, edits);
        }

        var existing = fresh["existing_pr"] as JsonObject;
        var title = existing is null || edits.Contains(PullRequestRules.EditTitle) ? Text(plan["title"])! : Text(existing["title"])!;

        // Only the fields that the plan names reach GitHub, so an edit of one field can never rewrite another.
        var changes = new List<string>();
        if (existing is not null && edits.Contains(PullRequestRules.EditTitle) && Text(existing["title"]) != title) changes.AddRange(["--title", title]);
        if (existing is not null && bodyFile is not null && (Text(existing["body"]) ?? string.Empty) != body) changes.AddRange(["--body-file", bodyFile]);
        step("writing the pull request");
        string number;
        string result;
        if (existing is not null)
        {
            number = existing["number"]!.ToJsonString();
            state.Url = Text(existing["url"]);
            if (changes.Count > 0)
            {
                state.WritesStarted = true;
                await tools.GhAsync(["pr", "edit", number, "--repo", repository, .. changes]);
            }

            if (changes.Count > 0 || state.Pushed || assign) result = "updated";
            else result = PullRequestRules.HasUnpushedCommits(fresh) ? "unchanged; local commits are not pushed" : "already up to date";
        }
        else
        {
            state.WritesStarted = true;
            string[] draftOption = draft ? ["--draft"] : [];
            state.Url = (await tools.GhAsync(["pr", "create", "--repo", repository, "--base", Text(fresh["base"])!, "--head", $"{Text(fresh["head_repository"])!.Split('/')[0]}:{remoteBranch}", "--title", title, "--body-file", bodyFile!, .. draftOption])).Trim();
            var match = Regex.Match(state.Url, @"/pull/(\d+)$", RegexOptions.None, TimeSpan.FromSeconds(2));
            if (!match.Success) throw new InvalidOperationException($"PR creation returned an unexpected URL: {state.Url}");
            number = match.Groups[1].Value;
            result = "created";
        }

        if (assign)
        {
            state.WritesStarted = true;
            await tools.GhAsync("pr", "edit", number, "--repo", repository, "--add-assignee", assignee);
        }

        step("verifying the pull request on GitHub");
        var written = new WrittenFields(
            Title: existing is null || edits.Contains(PullRequestRules.EditTitle) ? title : null,
            Body: bodyFile is null ? null : body,
            Draft: existing is null ? draft : PullRequestRules.Flag(existing["draft"]),
            Assignee: existing is null || edits.Contains(PullRequestRules.EditAssignee) ? assignee : null);
        var pr = await VerifyWrittenAsync(fresh, Text(fresh[state.Pushed ? "head_sha" : "remote_sha"]), number, written);
        return Describe(result, state.Url!, pr);
    }

    /// <summary>
    /// The result describes the pull request as GitHub returned it after the writes, never the plan or the local comparison:
    /// others may edit and assign it at any time, and local commits may be unpublished. <c>assignee</c> is the first of
    /// <c>assignees</c>, as in the GitHub API.
    /// </summary>
    private static string Describe(string result, string url, JsonObject pr)
    {
        var assignees = Assignees(pr);
        return new JsonObject
        {
            ["result"] = result,
            ["url"] = url,
            ["title"] = pr["title"]?.DeepClone(),
            ["base"] = pr["base"]?["ref"]?.DeepClone(),
            ["head"] = pr["head"]?["ref"]?.DeepClone(),
            ["assignee"] = assignees.FirstOrDefault(),
            ["assignees"] = new JsonArray([.. assignees.Select(login => (JsonNode)login)]),
            ["commit_count"] = pr["commits"]?.DeepClone(),
            ["changed_file_count"] = pr["changed_files"]?.DeepClone(),
        }.ToJsonString(PullRequestRules.Compact);
    }

    private static string[] Assignees(JsonObject pr) => [.. (pr["assignees"] as JsonArray ?? []).Select(user => Text(user?["login"])).OfType<string>()];

    private static void VerifyComparison(JsonObject fresh, JsonObject after, string[] edits)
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
            || (before is not null && (((string[])["number", "draft", .. PullRequestRules.GetEditedPrFields(edits)]).Any(name => !PullRequestRules.SameJson(before[name], current![name])) || Text(current!["head_sha"]) != Text(fresh["head_sha"]))))
        {
            throw new InvalidOperationException("PR state changed after push. Stop before metadata writes.");
        }

        bool Same(string name) => PullRequestRules.SameJson(fresh[name], after[name]);
        static string Entry(JsonObject file) => $"{Text(file["status"])}:{Text(file["path"])}";
    }

    /// <summary>
    /// Verifies what this plan wrote and returns the pull request that GitHub now has. A field it did not write
    /// (<see langword="null"/>) is not compared, because someone else may rightly change it at any time.
    /// </summary>
    private async Task<JsonObject> VerifyWrittenAsync(JsonObject fresh, string? publishedSha, string number, WrittenFields written)
    {
        var repository = Text(fresh["repository"])!;
        var pr = await tools.GetAsync($"repos/{repository}/pulls/{number}");
        if (Text(pr["base"]?["ref"]) != Text(fresh["base"]) || Text(pr["head"]?["ref"]) != Text(fresh["remote_branch"])
            || !string.Equals(Text((pr["head"]?["repo"] as JsonObject)?["full_name"]), Text(fresh["head_repository"]), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Post-write verification: PR base or head differs from the intended branch pair.");
        }

        // GitHub returns null for an empty description.
        if ((written.Title is not null && Text(pr["title"]) != written.Title) || (written.Body is not null && (Text(pr["body"]) ?? string.Empty) != written.Body)) throw new InvalidOperationException("Post-write verification: persisted title or complete body differs from the prepared content.");
        if (PullRequestRules.Flag(pr["draft"]) != written.Draft) throw new InvalidOperationException("Post-write verification: PR draft/ready state differs from the plan.");
        if (Text(pr["head"]?["sha"]) != publishedSha) throw new InvalidOperationException("Post-write verification: GitHub PR head SHA differs from the published branch.");
        if (written.Assignee is not null && !Assignees(pr).Contains(written.Assignee, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException($"Post-write verification: {written.Assignee} is not assigned.");

        // Without the local commits, GitHub has the published inventory instead of the compared one.
        var inventory = fresh[publishedSha == Text(fresh["head_sha"]) ? "files" : "published_files"] as JsonArray ?? [];
        VerifyFiles([.. inventory.OfType<JsonObject>()], await tools.GetPagesAsync($"repos/{repository}/pulls/{number}/files?per_page=100"));
        return pr;
    }

    private static void VerifyFiles(JsonObject[] files, JsonObject[] written)
    {
        if (written.Length != files.Length) throw new InvalidOperationException($"Post-write verification: GitHub lists {written.Length} files, but the published base...head lists {files.Length}.");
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

    private static string Render(JsonObject evidence, JsonObject plan, string title, string body, bool titleChange, bool bodyChange, bool replacesBody)
    {
        var pushRequired = PullRequestRules.Flag(plan["push_required"]);
        var writes = PlannedWrites(evidence, plan, titleChange, bodyChange).ToArray();
        var existing = evidence["existing_pr"] as JsonObject;
        var edits = PullRequestRules.Names(plan["edit"]).ToArray();
        var replaceBody = "No";
        var scope = new List<string>();
        var changed = new List<string>();
        if (existing is not null)
        {
            scope.Add($"- Authorized edits: {(edits.Length > 0 ? string.Join(", ", edits) : "None")}");
            scope.Add($"- Preserved: {string.Join(", ", PullRequestRules.GetPreserved(edits))}");
            if (titleChange) changed.Add($"- Current title: {Text(existing["title"])}");
            if (bodyChange)
            {
                changed.AddRange(DescriptionChanges.Between(Text(existing["body"]) ?? string.Empty, body).Describe());
                replaceBody = replacesBody ? "Yes, the entire current body" : "No, a targeted change; see the changed description lines";
            }
        }

        string[] lines =
        [
            $"# {Text(plan["action"])} PR preview",
            string.Empty,
            $"Approval ID: {PullRequestRules.ApprovalPlaceholder}",
            string.Empty,
            $"- Repository: {Text(plan["repository"])}",
            $"- Comparison: {Text(plan["base"])} <- {Text(plan["head_repository"])}:{Text(plan["head"])}",
            $"- State: {(PullRequestRules.Flag(plan["draft"]) ? "draft" : "ready")}",
            .. DescribeTotals(evidence, existing is null, pushRequired),
            $"- Assignees: {DescribeAssignees(plan, existing)}",
            $"- Push required: {pushRequired}{(!pushRequired && PullRequestRules.HasUnpushedCommits(evidence) ? "; local commits stay unpushed, because pushing needs its own authorization" : string.Empty)}",
            $"- Existing PR: {Text(plan["existing_pr_url"]) ?? "None"}",
            .. scope,
            $"- Replace body: {replaceBody}",
            .. Text(plan["template"]) is { } template ? [$"- Template: {template}"] : Array.Empty<string>(),
            $"- Changes: title={titleChange}; body={bodyChange}; assignment={PullRequestRules.Flag(plan["assignment_write"])}",
            $"- Planned writes: {(writes.Length > 0 ? string.Join("; ", writes) : "None; verify only")}",
            .. changed,
            string.Empty,
            titleChange ? "## Proposed title" : "## Current title (unchanged)",
            string.Empty,
            title,
            string.Empty,
            bodyChange ? "## Proposed body" : "## Current body (unchanged)",
            string.Empty,
            body + $"\n\nTo approve this exact preview, reply: approve {PullRequestRules.ApprovalPlaceholder}",
        ];
        return string.Join('\n', lines);
    }

    private static IEnumerable<string> PlannedWrites(JsonObject evidence, JsonObject plan, bool titleChange, bool bodyChange)
    {
        if (PullRequestRules.Flag(plan["push_required"]))
        {
            yield return $"Normal push to {Text(evidence["head_remote"])}/{Text(plan["head"])}" + (PullRequestRules.Flag(plan["set_upstream_required"]) ? "; set upstream tracking to the same branch" : string.Empty);
        }

        var metadata = Text(plan["metadata_write"]);
        if (metadata == "CREATE") yield return "Create PR with the title and complete body below";
        if (metadata == "UPDATE") yield return $"Edit PR: {string.Join(" and ", new[] { titleChange ? "title" : null, bodyChange ? "description" : null }.OfType<string>())} only";
        if (PullRequestRules.Flag(plan["assignment_write"])) yield return $"Assign {Text(plan["assignee"])}";
    }

    /// <summary>What GitHub has now and what it will have are different totals while local commits are unpublished.</summary>
    private static IEnumerable<string> DescribeTotals(JsonObject evidence, bool isNew, bool push)
    {
        var local = Totals(string.Empty);
        if (isNew)
        {
            yield return $"- Proposed: {local}";
            yield break;
        }

        yield return $"- Published now: {Totals("published_")}";
        if (!PullRequestRules.CoversUnpublishedCommits(evidence)) yield break;
        yield return push ? $"- After the push: {local}" : $"- Local only, not part of this plan: {local} in the comparison with the unpushed commits";

        string Totals(string prefix) => $"commits: {evidence[prefix + "commit_count"]?.ToJsonString()}; changed files: {evidence[prefix + "changed_file_count"]?.ToJsonString()}";
    }

    private static string DescribeAssignees(JsonObject plan, JsonObject? existing)
    {
        string[] current = [.. PullRequestRules.Names(existing?["assignees"])];
        var assignee = Text(plan["assignee"])!;
        if (!PullRequestRules.Flag(plan["assignment_write"])) return current.Length > 0 ? $"{string.Join(", ", current)} (unchanged)" : "None (unchanged)";
        return $"{string.Join(", ", current.Append(assignee))} (adds {assignee})";
    }

    private async Task<string> RootAsync() => (await tools.GitAsync("rev-parse", "--show-toplevel")).Trim();

    private static string InvalidationPath(string planFile) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(planFile))!, "approval-invalidated.json");

    private static JsonObject ReadObject(string path) => JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidOperationException($"'{path}' is not a JSON object.");

    private static string? Text(JsonNode? node) => PullRequestRules.Text(node);

    /// <summary>The fields to compare after the writes; <see langword="null"/> for one that this plan did not write.</summary>
    private sealed record WrittenFields(string? Title, string? Body, bool Draft, string? Assignee);

    private sealed class ExecutionState
    {
        public bool WritesStarted { get; set; }

        public bool Pushed { get; set; }

        public string? Url { get; set; }
    }
}
