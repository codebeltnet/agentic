using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Codebelt.Agentic.Cli.GitVisualCommits;

namespace Codebelt.Agentic.Cli.GitRemotePr;

internal static class PullRequestApp
{
    /// <summary>The complete description that a targeted edit results in, which the plan binds and <c>execute</c> writes.</summary>
    public const string EditedDescription = "edited-description.md";

    private const string Usage = """
        git-remote-pr prepare --operation <create|update> [--output-directory <path>] [--repository <owner/repo>] [--base <branch>] [--published]
        git-remote-pr themes  --evidence-file <path>
        git-remote-pr plan    --evidence-file <path> --body-file <path> --title <title> [--draft] [--template <path>] [--replaces <plan.json>]
        git-remote-pr plan    --evidence-file <path> [--push] [--edit <fields>] [--title <title>] [--changes-file <path>] [--body-file <path>] [--template <path>] [--replaces <plan.json>]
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
        While the head of an open pull request stays, prepare compares it with the base commit that GitHub recorded, as GitHub does. full-description without new commits needs exactly that comparison.
        A failed execute ends its plan for good and leaves approval-invalidated.json with the reason, its "cause" (drift, artifacts or error) and
        what was written ("writes": none, partial, or unknown when GitHub may have applied the last one). --replaces plans the same publication again
        from evidence that prepare collected afterwards in a new directory. It refuses any other branch, commit, target or content, a branch
        that somebody else moved, and a third replacement. It checks the plan, not whether you may publish.
        --template chooses the template of a complete description when the repository has several without a default.
        Exit codes: 0 finished, 1 failed or usage error.
        """;

    private static readonly Dictionary<string, string[]> Known = new(StringComparer.Ordinal)
    {
        [PullRequestFields.Prepare] = [PullRequestFields.Operation, "outputdirectory", PullRequestFields.Repository, PullRequestFields.Base],
        ["themes"] = ["evidencefile"],
        ["plan"] = ["evidencefile", "replaces", "bodyfile", "changesfile", PullRequestFields.Title, PullRequestFields.Edit, PullRequestFields.Template],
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
            string[] switches = command switch { PullRequestFields.Prepare => ["published"], "plan" => [PullRequestFields.Draft, "push"], "execute" => ["approved"], _ => [] };
            options = CommandArguments.Parse(args[1..], [.. known, "timeoutseconds", .. CommandArguments.ObservabilityValues], [.. switches, .. CommandArguments.ObservabilitySwitches]);
            timeout = TimeSpan.FromSeconds(options.Number("timeoutseconds", 900, 1, 86400));
            foreach (var required in command switch { PullRequestFields.Prepare => [PullRequestFields.Operation], "themes" => ["evidencefile"], "plan" => ["evidencefile"], "execute" => ["planfile"], _ => Array.Empty<string>() })
            {
                if (options.Single(required) is null) throw new UsageException($"{command} requires {required}.\n{Usage}");
            }

            if (command == PullRequestFields.Prepare && options.Single(PullRequestFields.Operation) is not ("create" or "update")) throw new UsageException("--operation is create for a new pull request or update for an open one.");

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
                PullRequestFields.Prepare => await commands.PrepareAsync(options.Required(PullRequestFields.Operation).ToUpperInvariant(), options.Single("outputdirectory"), options.Single(PullRequestFields.Repository), options.Single(PullRequestFields.Base), options.Has("published")),
                "themes" => PullRequestCommands.Themes(options.Required("evidencefile")),
                "plan" => await commands.PlanAsync(new PullRequestCommands.PlanRequest(options.Required("evidencefile"), options.Single("bodyfile"), options.Single("changesfile"), options.Single(PullRequestFields.Title), options.Single(PullRequestFields.Edit), options.Single(PullRequestFields.Template), options.Has("push"), options.Has(PullRequestFields.Draft), options.Single("replaces"))),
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
        if (command == PullRequestFields.Prepare && values.Single("outputdirectory") is { } outputDirectory && !string.IsNullOrWhiteSpace(outputDirectory))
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
            if (values.Single("replaces") is { Length: > 0 } replaced) yield return ("--replaces", replaced);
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

        // The patch is read as the comparison that GitHub shows, so say when it is another one, whatever the caller does with it.
        var warning = existing is null || PullRequestRules.CoversUnpublishedCommits(evidence) ? null : PullRequestVerification.DescribeMismatch(evidence);
        if (warning is not null) warning = $"final.patch is not the comparison that GitHub shows for the pull request. {warning}";
        return new JsonObject
        {
            ["comparison_warning"] = warning,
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

    internal sealed record PlanRequest(string EvidenceFile, string? BodyFile, string? ChangesFile, string? NewTitle, string? Edit, string? Template, bool Push, bool Draft, string? Replaces = null);

    public async Task<string> PlanAsync(PlanRequest request)
    {
        step("checking the draft");
        var root = await RootAsync();
        var evidencePath = await tools.GetScratchPathAsync(request.EvidenceFile, root);
        var bodyPath = string.IsNullOrEmpty(request.BodyFile) ? null : await tools.GetScratchPathAsync(request.BodyFile, root);
        var changesPath = string.IsNullOrEmpty(request.ChangesFile) ? null : await tools.GetScratchPathAsync(request.ChangesFile, root);
        var scratchDirectory = Path.GetDirectoryName(evidencePath)!;
        var planPath = Path.Combine(scratchDirectory, "plan.json");
        var previewPath = Path.Combine(scratchDirectory, "preview.md");
        if (File.Exists(InvalidationPath(planPath)))
        {
            throw new InvalidOperationException("This approval transaction is invalidated. Preserve its artifacts. Preparation starts in a new scratch workspace, on an explicit refresh request or within a delivery that already authorizes this publication.");
        }

        // A failed re-plan must not leave an earlier plan or preview looking current.
        File.Delete(planPath);
        File.Delete(previewPath);
        var evidence = ReadObject(evidencePath);
        var existing = evidence[PullRequestFields.ExistingPr] as JsonObject;
        var edits = PullRequestRules.GetEdits(existing, request.Edit, request.NewTitle is not null, bodyPath is not null, changesPath is not null);
        AssertPublication(evidence, existing, edits, request.Push);
        var (resolvedBodyPath, replacesBody) = await ResolveBodyPathAsync(existing, edits, bodyPath, changesPath, scratchDirectory);

        var pushes = PullRequestRules.Flag(evidence[PullRequestFields.PushRequired]) && (existing is null || request.Push);
        if (pushes) await tools.AssertPushTargetAsync(Text(evidence[PullRequestFields.HeadRemote])!, Text(evidence[PullRequestFields.HeadRepository])!);
        var (title, body, templatePath) = await ReadContentAsync(evidence, edits, request.NewTitle, resolvedBodyPath, request.Template);
        PullRequestRules.AssertDraft(existing, request.Draft);

        var assignee = Text(evidence[PullRequestFields.Assignee]);
        var titleChange = existing is null || Text(existing[PullRequestFields.Title]) != title;
        var bodyChange = existing is null || (Text(existing[PullRequestFields.Body]) ?? string.Empty) != body;
        var assignmentWrite = RequiresAssignmentWrite(existing, edits, assignee);
        PullRequestRules.AssertAccess(evidence, push: existing is null || pushes, assignmentWrite);

        var plan = BuildPlan(evidence, existing, edits, evidencePath, resolvedBodyPath, previewPath, templatePath, title, assignee, request.Draft, pushes, titleChange, bodyChange, assignmentWrite);
        if (request.Replaces is { Length: > 0 }) await ReplaceAsync(plan, evidence, request.Replaces, planPath, root, existing is not null && bodyChange);
        plan[PullRequestFields.CoAuthorTrailers] = await ReadPublishedTrailersAsync(evidence, pushes);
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

    private async Task ReplaceAsync(JsonObject plan, JsonObject evidence, string replaces, string planPath, string root, bool changesBody)
    {
        var failedPath = await tools.GetScratchPathAsync(replaces, root);
        if (!File.Exists(failedPath)) throw new InvalidOperationException("The plan to replace is missing.");
        if (Path.GetDirectoryName(failedPath) == Path.GetDirectoryName(planPath)) throw new InvalidOperationException("Prepare in a new scratch workspace. The failed plan keeps its own.");
        var failed = ReadObject(failedPath);
        var failedEvidence = Text(failed["evidence_file"]);
        if (failedEvidence is null || !File.Exists(failedEvidence) || PullRequestRules.HashFile(failedEvidence) != Text(failed["evidence_hash"])) throw new InvalidOperationException("The evidence of the plan to replace is missing or was changed.");
        // The attempts are counted along the chain, so a plan is not replaced again after its replacement failed too.
        var successorPath = Path.Combine(Path.GetDirectoryName(failedPath)!, "replacement.json");
        if (File.Exists(successorPath) && Text(ReadObject(successorPath)["plan_file"]) is { } successor && successor != planPath && File.Exists(successor) && File.Exists(InvalidationPath(successor))
            && Text(ReadObject(successor)["replaces"]) == Text(failed["approval_id"])) // the workspace may hold a plan for other work by now
        {
            throw new InvalidOperationException($"Plan {Text(failed["approval_id"])} was already replaced, and that replacement failed as well. Nothing was planned. Pass the latest failed plan to --replaces: {successor}");
        }

        PlanReplacement.Apply(plan, evidence, failed, ReadObject(failedEvidence), File.Exists(InvalidationPath(failedPath)), changesBody);
        await File.WriteAllTextAsync(successorPath, new JsonObject { ["plan_file"] = planPath }.ToJsonString(PullRequestRules.Indented), PullRequestRules.Utf8);
    }

    /// <summary>
    /// The co-author trailers of the commits that this plan publishes. They are disclosed and never rejected here, because whether
    /// a repository wants them is its own decision. Commits that the remote branch already has, or that come from the base branch, stay out.
    /// </summary>
    private async Task<JsonArray> ReadPublishedTrailersAsync(JsonObject evidence, bool pushes)
    {
        var trailers = new JsonArray();
        if (!pushes) return trailers;
        var remoteSha = Text(evidence[PullRequestFields.RemoteSha]);
        var unpublished = string.IsNullOrEmpty(remoteSha)
            ? null
            : (await tools.GitAsync("rev-list", $"{remoteSha}..{Text(evidence[PullRequestFields.HeadSha])}")).Split('\n', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var commit in (evidence[PullRequestFields.Commits] as JsonArray ?? []).OfType<JsonObject>())
        {
            var sha = Text(commit["sha"]) ?? string.Empty;
            if (unpublished?.Contains(sha) == false) continue;
            foreach (var trailer in CommitRules.GetTrailerLines(Text(commit["message"]) ?? string.Empty)) trailers.Add(new JsonObject { ["commit"] = sha, ["trailer"] = trailer });
        }

        return trailers;
    }

    private static async Task<(string? BodyPath, bool ReplacesBody)> ResolveBodyPathAsync(JsonObject? existing, string[] edits, string? bodyPath, string? changesPath, string scratchDirectory)
    {
        if (changesPath is null) return (bodyPath, edits.Contains(PullRequestRules.EditFullDescription));
        // From here on, a targeted edit is its result, so the preview, the approval and the write all use the same text.
        var (edited, replacesBody) = PullRequestRules.ApplyChanges(Text(existing![PullRequestFields.Body]) ?? string.Empty, JsonNode.Parse(await File.ReadAllTextAsync(changesPath, PullRequestRules.Utf8)));
        var editedPath = Path.Combine(scratchDirectory, PullRequestApp.EditedDescription);
        await File.WriteAllTextAsync(editedPath, edited, PullRequestRules.Utf8);
        return (editedPath, replacesBody);
    }

    private static bool RequiresAssignmentWrite(JsonObject? existing, string[] edits, string? assignee) =>
        existing is null || (edits.Contains(PullRequestRules.EditAssignee) && !PullRequestRules.Names(existing[PullRequestFields.Assignees]).Contains(assignee, StringComparer.OrdinalIgnoreCase));

    private static JsonObject BuildPlan(
        JsonObject evidence,
        JsonObject? existing,
        string[] edits,
        string evidencePath,
        string? bodyPath,
        string previewPath,
        string? templatePath,
        string title,
        string? assignee,
        bool draft,
        bool pushes,
        bool titleChange,
        bool bodyChange,
        bool assignmentWrite)
    {
        // What GitHub shows afterwards: local commits count only when this plan publishes them.
        var totals = existing is null || (pushes && PullRequestRules.CoversUnpublishedCommits(evidence)) ? string.Empty : "published_";
        var targetFiles = evidence[totals + PullRequestFields.ChangedFileCount] is JsonValue fileCount ? fileCount.GetValue<int>() : 0;
        return new JsonObject
        {
            ["schema"] = "codebeltnet/git-remote-pr/plan/4",
            ["evidence_file"] = evidencePath,
            ["evidence_hash"] = PullRequestRules.HashFile(evidencePath),
            ["snapshot_key"] = PullRequestRules.GetSnapshotKey(evidence, edits),
            ["body_file"] = bodyPath,
            ["body_hash"] = bodyPath is null ? null : PullRequestRules.HashFile(bodyPath),
            [PullRequestFields.Template] = templatePath,
            [PullRequestFields.Edit] = new JsonArray([.. edits.Select(field => (JsonNode)field)]),
            [PullRequestFields.Title] = title,
            [PullRequestFields.Draft] = existing is null ? draft : PullRequestRules.Flag(existing[PullRequestFields.Draft]),
            [PullRequestFields.Action] = evidence[PullRequestFields.Action]?.DeepClone(),
            [PullRequestFields.Repository] = evidence[PullRequestFields.Repository]?.DeepClone(),
            [PullRequestFields.Base] = evidence[PullRequestFields.Base]?.DeepClone(),
            [PullRequestFields.Head] = evidence[PullRequestFields.RemoteBranch]?.DeepClone(),
            [PullRequestFields.HeadRepository] = evidence[PullRequestFields.HeadRepository]?.DeepClone(),
            [PullRequestFields.Assignee] = assignee,
            [PullRequestFields.PushRequired] = pushes,
            [PullRequestFields.SetUpstreamRequired] = pushes && PullRequestRules.Flag(evidence[PullRequestFields.SetUpstreamRequired]),
            [PullRequestFields.MetadataWrite] = MetadataWrite(existing, titleChange || bodyChange),
            [PullRequestFields.AssignmentWrite] = assignmentWrite,
            ["existing_pr_number"] = existing?[PullRequestFields.Number]?.DeepClone(),
            ["existing_pr_url"] = existing?[PullRequestFields.Url]?.DeepClone(),
            [PullRequestFields.CommitCount] = evidence[totals + PullRequestFields.CommitCount]?.DeepClone(),
            [PullRequestFields.ChangedFileCount] = evidence[totals + PullRequestFields.ChangedFileCount]?.DeepClone(),
            [PullRequestFields.FileVerification] = PullRequestVerification.PlannedStatus(targetFiles),
            ["preview_file"] = previewPath,
        };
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

        // Only publishing local commits changes what GitHub shows; a push that sets up tracking does not. Any other complete description is written about what it shows now.
        if (existing is not null && !PullRequestRules.CoversUnpublishedCommits(evidence) && edits.Contains(PullRequestRules.EditFullDescription) && PullRequestVerification.DescribeMismatch(evidence) is { } mismatch)
        {
            throw new InvalidOperationException($"This evidence is not the comparison that GitHub shows for the pull request, so a full description could misstate it. {mismatch} Report this instead of describing the pull request from other changes; a targeted --edit description stays possible.");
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
            throw new InvalidOperationException($"Approval {approvalId} is already invalidated. No remote writes were performed. A new plan needs a new scratch workspace, and an explicit refresh request or a delivery that already authorizes this publication.");
        }

        // From here on, every failure ends this approval.
        var state = new ExecutionState();
        try
        {
            state.Cause = "artifacts";
            var (expected, body) = await VerifyArtifactsAsync(plan, approvalId, root);
            state.Cause = null;
            return await WriteAsync(plan, expected, body, state);
        }
        catch (Exception exception)
        {
            var reason = describe(exception);
            var cause = state.Cause ?? "error";
            var because = cause == "error" ? "its execution failed" : "material state changed after the preview";
            var message = $"Approval {approvalId} was invalidated because {because}.\n{reason}"
                + (state.WritesStarted ? "\nRemote writes may have occurred; see the partial-state diagnostic." : "\nNo remote writes were performed.")
                + "\nExecution left evidence.json, body.md, plan.json, and preview.md unchanged.\nInspect Git and GitHub before anything is written again. A delivery that already authorizes this publication may prepare again and plan with --replaces. Otherwise: if this change is intentional, ask me to refresh the PR preview.";
            var marker = new JsonObject { ["approval_id"] = approvalId, ["reason"] = reason, ["cause"] = cause, ["writes"] = state.Writes };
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
        var edits = PullRequestRules.Names(plan[PullRequestFields.Edit]).ToArray();
        var draft = PullRequestRules.Flag(plan[PullRequestFields.Draft]);
        var bodyFile = Text(plan["body_file"]);
        var collector = new Collector(tools, step);
        var published = PullRequestRules.Flag(expected[PullRequestFields.PublishedOnly]);
        var (fresh, _) = await collector.CollectAsync(Text(expected[PullRequestFields.Repository]), Text(expected[PullRequestFields.Base]), null, writeArtifacts: false, published);
        if (PullRequestRules.GetSnapshotKey(expected, edits) != PullRequestRules.GetSnapshotKey(fresh, edits))
        {
            state.Cause = "drift";
            throw new InvalidOperationException(PullRequestRules.GetDrift(expected, fresh));
        }

        PullRequestRules.AssertDraft(expected[PullRequestFields.ExistingPr] as JsonObject, draft);

        var assign = PullRequestRules.Flag(plan[PullRequestFields.AssignmentWrite]);
        var pushRequired = PullRequestRules.Flag(plan[PullRequestFields.PushRequired]);
        PullRequestRules.AssertAccess(fresh, push: fresh[PullRequestFields.ExistingPr] is null || pushRequired, assign);

        var repository = Text(fresh[PullRequestFields.Repository])!;
        var headRemote = Text(fresh[PullRequestFields.HeadRemote])!;
        var remoteBranch = Text(fresh[PullRequestFields.RemoteBranch])!;
        var headSha = Text(fresh[PullRequestFields.HeadSha])!;
        var assignee = Text(fresh[PullRequestFields.Assignee])!;
        if (pushRequired)
        {
            // The configuration may have changed since the plan, and the check of the result reads the fetch URL.
            await tools.AssertPushTargetAsync(headRemote, Text(fresh[PullRequestFields.HeadRepository])!);
            step($"pushing to {headRemote}/{remoteBranch}");
            state.WritesStarted = true;
            string[] upstream = PullRequestRules.Flag(fresh[PullRequestFields.SetUpstreamRequired]) ? ["--set-upstream"] : [];
            await tools.GitAsync(["push", .. upstream, headRemote, $"HEAD:refs/heads/{remoteBranch}"]);
            state.Pushed = true;
            state.PublishedCommits = PullRequestRules.CoversUnpublishedCommits(fresh);
            var remoteSha = await tools.GetRemoteShaAsync(headRemote, remoteBranch);
            if (remoteSha != headSha) throw new InvalidOperationException($"Remote head verification failed: expected {headSha}, got {remoteSha}.");
            var (after, _) = await collector.CollectAsync(Text(expected[PullRequestFields.Repository]), Text(expected[PullRequestFields.Base]), null, writeArtifacts: false, published, afterPublishing: state.PublishedCommits);
            VerifyComparison(fresh, after, edits);
        }

        var existing = fresh[PullRequestFields.ExistingPr] as JsonObject;
        var title = existing is null || edits.Contains(PullRequestRules.EditTitle) ? Text(plan[PullRequestFields.Title])! : Text(existing[PullRequestFields.Title])!;

        // Only the fields that the plan names reach GitHub, so an edit of one field can never rewrite another.
        var changes = new List<string>();
        if (existing is not null && edits.Contains(PullRequestRules.EditTitle) && Text(existing[PullRequestFields.Title]) != title) changes.AddRange(["--title", title]);
        if (existing is not null && bodyFile is not null && (Text(existing[PullRequestFields.Body]) ?? string.Empty) != body) changes.AddRange(["--body-file", bodyFile]);
        step("writing the pull request");
        string number;
        string result;
        if (existing is not null)
        {
            number = existing[PullRequestFields.Number]!.ToJsonString();
            state.Url = Text(existing[PullRequestFields.Url]);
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
            state.Url = (await tools.GhAsync(["pr", "create", "--repo", repository, "--base", Text(fresh[PullRequestFields.Base])!, "--head", $"{Text(fresh[PullRequestFields.HeadRepository])!.Split('/')[0]}:{remoteBranch}", "--title", title, "--body-file", bodyFile!, .. draftOption])).Trim();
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
            Draft: existing is null ? draft : PullRequestRules.Flag(existing[PullRequestFields.Draft]),
            Assignee: existing is null || edits.Contains(PullRequestRules.EditAssignee) ? assignee : null);
        var publishesChanges = existing is null || state.PublishedCommits;
        var expectedHeadSha = publishesChanges ? headSha : Text(existing![PullRequestFields.HeadSha]) ?? Text(fresh[PullRequestFields.RemoteSha]);
        var (pr, verification) = await VerifyWrittenAsync(fresh, existing, publishesChanges, expectedHeadSha, number, written);
        return Describe(result, state.Url!, pr, verification);
    }

    /// <summary>
    /// The result describes the pull request as GitHub returned it after the writes, never the plan or the local comparison:
    /// others may edit and assign it at any time, and local commits may be unpublished. <c>assignee</c> is the first of
    /// <c>assignees</c>, as in the GitHub API.
    /// </summary>
    private static string Describe(string result, string url, JsonObject pr, PullRequestVerification.VerificationOutcome verification)
    {
        var assignees = Assignees(pr);
        var output = new JsonObject
        {
            ["result"] = result,
            [PullRequestFields.Url] = url,
            [PullRequestFields.Title] = pr[PullRequestFields.Title]?.DeepClone(),
            [PullRequestFields.Base] = pr[PullRequestFields.Base]?["ref"]?.DeepClone(),
            [PullRequestFields.Head] = pr[PullRequestFields.Head]?["ref"]?.DeepClone(),
            [PullRequestFields.Assignee] = assignees.FirstOrDefault(),
            [PullRequestFields.Assignees] = new JsonArray([.. assignees.Select(login => (JsonNode)login)]),
            [PullRequestFields.CommitCount] = pr[PullRequestFields.Commits]?.DeepClone(),
            [PullRequestFields.ChangedFileCount] = pr[PullRequestFields.ChangedFiles]?.DeepClone(),
            [PullRequestFields.FileVerification] = verification.Status,
            ["verified_file_count"] = verification.VerifiedFileCount,
        };
        if (verification.Note is not null) output["verification_note"] = verification.Note;
        return output.ToJsonString(PullRequestRules.Compact);
    }

    private static string[] Assignees(JsonObject pr) => [.. (pr[PullRequestFields.Assignees] as JsonArray ?? []).Select(user => Text(user?["login"])).OfType<string>()];

    private static void VerifyComparison(JsonObject fresh, JsonObject after, string[] edits)
    {
        if (PullRequestRules.Flag(after[PullRequestFields.SetUpstreamRequired]) || !Same(PullRequestFields.HeadRemote) || !Same(PullRequestFields.RemoteBranch))
        {
            throw new InvalidOperationException("Upstream tracking verification failed after push. Stop before writing PR metadata.");
        }

        if (!Same(PullRequestFields.HeadSha) || !Same(PullRequestFields.BaseSha) || !Same(PullRequestFields.MergeBase) || !Same(PullRequestFields.ChangedFileCount))
        {
            throw new InvalidOperationException("The effective comparison changed after push. Stop before writing PR metadata.");
        }

        if (!PullRequestRules.Files(fresh).Select(Entry).SequenceEqual(PullRequestRules.Files(after).Select(Entry))) throw new InvalidOperationException("The effective comparison changed after push.");
        var before = fresh[PullRequestFields.ExistingPr] as JsonObject;
        var current = after[PullRequestFields.ExistingPr] as JsonObject;
        if (before is null != current is null
            || (before is not null && (((string[])[PullRequestFields.Number, PullRequestFields.Draft, .. PullRequestRules.GetEditedPrFields(edits)]).Any(name => !PullRequestRules.SameJson(before[name], current![name])) || Text(current![PullRequestFields.HeadSha]) != Text(fresh[PullRequestFields.HeadSha]))))
        {
            throw new InvalidOperationException("PR state changed after push. Stop before metadata writes.");
        }

        bool Same(string name) => PullRequestRules.SameJson(fresh[name], after[name]);
        static string Entry(JsonObject file) => $"{Text(file["status"])}:{Text(file["path"])}";
    }

    /// <summary>
    /// Verifies what this plan wrote and returns the pull request that GitHub now has together with the file-verification
    /// outcome. A field it did not write (<see langword="null"/>) is not compared, because someone else may rightly change it
    /// at any time. Publication verifies against the intended local comparison; metadata-only edits verify against the
    /// authoritative pre-write hosted PR inventory so an independently calculated local merge base never invalidates a saved edit.
    /// </summary>
    private async Task<(JsonObject PullRequest, PullRequestVerification.VerificationOutcome Verification)> VerifyWrittenAsync(
        JsonObject fresh,
        JsonObject? existing,
        bool publishesChanges,
        string? publishedSha,
        string number,
        WrittenFields written)
    {
        var repository = Text(fresh[PullRequestFields.Repository])!;
        var pr = await tools.GetAsync($"repos/{repository}/pulls/{number}");
        if (Text(pr[PullRequestFields.Base]?["ref"]) != Text(fresh[PullRequestFields.Base]) || Text(pr[PullRequestFields.Head]?["ref"]) != Text(fresh[PullRequestFields.RemoteBranch])
            || !string.Equals(Text((pr[PullRequestFields.Head]?["repo"] as JsonObject)?["full_name"]), Text(fresh[PullRequestFields.HeadRepository]), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Post-write verification: PR base or head differs from the intended branch pair.");
        }

        // GitHub returns null for an empty description.
        if ((written.Title is not null && Text(pr[PullRequestFields.Title]) != written.Title) || (written.Body is not null && (Text(pr[PullRequestFields.Body]) ?? string.Empty) != written.Body)) throw new InvalidOperationException("Post-write verification: persisted title or complete body differs from the prepared content.");
        if (PullRequestRules.Flag(pr[PullRequestFields.Draft]) != written.Draft) throw new InvalidOperationException("Post-write verification: PR draft/ready state differs from the plan.");
        if (Text(pr[PullRequestFields.Head]?["sha"]) != publishedSha) throw new InvalidOperationException("Post-write verification: GitHub PR head SHA differs from the published branch.");
        if (!publishesChanges && existing is not null && Text(existing[PullRequestFields.BaseSha]) is { Length: > 0 } expectedBaseSha && Text(pr[PullRequestFields.Base]?["sha"]) != expectedBaseSha)
        {
            throw new InvalidOperationException("Post-write verification: GitHub PR base SHA changed during a metadata-only edit.");
        }

        if (written.Assignee is not null && !Assignees(pr).Contains(written.Assignee, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException($"Post-write verification: {written.Assignee} is not assigned.");

        var actualFiles = await tools.GetPagesAsync($"repos/{repository}/pulls/{number}/files?per_page=100");
        var expectedInventory = publishesChanges
            ? PullRequestVerification.FromLocalComparison(fresh)
            : PullRequestVerification.FromHostedEvidence(fresh);
        int? expectedCommits = !publishesChanges && fresh[PullRequestFields.PublishedCommitCount] is JsonValue commitsValue
            ? commitsValue.GetValue<int>()
            : null;
        var outcome = PullRequestVerification.VerifyInventory(expectedInventory, pr, actualFiles, expectedCommits);
        return (pr, outcome);
    }

    private static string Render(JsonObject evidence, JsonObject plan, string title, string body, bool titleChange, bool bodyChange, bool replacesBody)
    {
        var pushRequired = PullRequestRules.Flag(plan[PullRequestFields.PushRequired]);
        var writes = PlannedWrites(evidence, plan, titleChange, bodyChange).ToArray();
        var existing = evidence[PullRequestFields.ExistingPr] as JsonObject;
        var (scope, changed, replaceBody) = DescribeExistingChanges(existing, plan, body, titleChange, bodyChange, replacesBody);
        var verificationLines = DescribeVerificationLimitation(plan);

        string[] lines =
        [
            $"# {Text(plan[PullRequestFields.Action])} PR preview",
            string.Empty,
            $"Approval ID: {PullRequestRules.ApprovalPlaceholder}",
            string.Empty,
            $"- Repository: {Text(plan[PullRequestFields.Repository])}",
            $"- Comparison: {Text(plan[PullRequestFields.Base])} <- {Text(plan[PullRequestFields.HeadRepository])}:{Text(plan[PullRequestFields.Head])}",
            $"- State: {(PullRequestRules.Flag(plan[PullRequestFields.Draft]) ? "draft" : "ready")}",
            .. DescribeTotals(evidence, existing is null, pushRequired),
            .. verificationLines,
            $"- Assignees: {DescribeAssignees(plan, existing)}",
            $"- Push required: {pushRequired}{(!pushRequired && PullRequestRules.HasUnpushedCommits(evidence) ? "; local commits stay unpushed, because pushing needs its own authorization" : string.Empty)}",
            .. DescribeTrailers(plan),
            $"- Existing PR: {Text(plan["existing_pr_url"]) ?? "None"}",
            .. Text(plan[PlanReplacement.ReplacesField]) is { } replaced ? [$"- Replaces: failed plan {replaced}, the same publication from fresh evidence (attempt {plan[PlanReplacement.AttemptField]} of {PlanReplacement.AttemptLimit})"] : Array.Empty<string>(),
            .. scope,
            $"- Replace body: {replaceBody}",
            .. Text(plan[PullRequestFields.Template]) is { } template ? [$"- Template: {template}"] : Array.Empty<string>(),
            $"- Changes: title={titleChange}; body={bodyChange}; assignment={PullRequestRules.Flag(plan[PullRequestFields.AssignmentWrite])}",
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

    private static (List<string> Scope, List<string> Changed, string ReplaceBody) DescribeExistingChanges(JsonObject? existing, JsonObject plan, string body, bool titleChange, bool bodyChange, bool replacesBody)
    {
        var scope = new List<string>();
        var changed = new List<string>();
        if (existing is null) return (scope, changed, "No");

        var edits = PullRequestRules.Names(plan[PullRequestFields.Edit]).ToArray();
        scope.Add($"- Authorized edits: {(edits.Length > 0 ? string.Join(", ", edits) : "None")}");
        scope.Add($"- Preserved: {string.Join(", ", PullRequestRules.GetPreserved(edits))}");
        if (titleChange) changed.Add($"- Current title: {Text(existing[PullRequestFields.Title])}");
        if (!bodyChange) return (scope, changed, "No");

        changed.AddRange(DescriptionChanges.Between(Text(existing[PullRequestFields.Body]) ?? string.Empty, body).Describe());
        var replaceBody = replacesBody ? "Yes, the entire current body" : "No, a targeted change; see the changed description lines";
        return (scope, changed, replaceBody);
    }

    private static IEnumerable<string> DescribeTrailers(JsonObject plan) =>
        ((JsonArray)plan[PullRequestFields.CoAuthorTrailers]!).Select(entry => $"- Co-author trailer to publish, not verified: `{Text(entry!["trailer"])!.Replace('`', '\'')}` in commit {Text(entry["commit"])![..12]}");

    private static IEnumerable<string> DescribeVerificationLimitation(JsonObject plan)
    {
        if (Text(plan[PullRequestFields.FileVerification]) != PullRequestVerification.CappedStatus) yield break;
        var total = plan[PullRequestFields.ChangedFileCount] is JsonValue count ? count.GetValue<int>() : 0;
        yield return $"- File verification: capped at {PullRequestVerification.FilesApiCap} listed files (of {total} changed files); GitHub's pull-request files API returns at most {PullRequestVerification.FilesApiCap} files, so post-write verification checks the total changed-file count and path, status, and rename source for the {PullRequestVerification.FilesApiCap} listed files";
    }

    private static IEnumerable<string> PlannedWrites(JsonObject evidence, JsonObject plan, bool titleChange, bool bodyChange)
    {
        if (PullRequestRules.Flag(plan[PullRequestFields.PushRequired]))
        {
            yield return $"Normal push to {Text(evidence[PullRequestFields.HeadRemote])}/{Text(plan[PullRequestFields.Head])}" + (PullRequestRules.Flag(plan[PullRequestFields.SetUpstreamRequired]) ? "; set upstream tracking to the same branch" : string.Empty);
        }

        var metadata = Text(plan[PullRequestFields.MetadataWrite]);
        if (metadata == PullRequestRules.Create) yield return "Create PR with the title and complete body below";
        if (metadata == PullRequestRules.Update) yield return $"Edit PR: {string.Join(" and ", new[] { titleChange ? PullRequestFields.Title : null, bodyChange ? PullRequestFields.Description : null }.OfType<string>())} only";
        if (PullRequestRules.Flag(plan[PullRequestFields.AssignmentWrite])) yield return $"Assign {Text(plan[PullRequestFields.Assignee])}";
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

        /// <summary>Whether the push changed the head, and so what GitHub shows, instead of only setting up tracking.</summary>
        public bool PublishedCommits { get; set; }

        public string? Url { get; set; }

        /// <summary>What ended the plan when it was not a failing command: <c>drift</c> of the repository or changed <c>artifacts</c>.</summary>
        public string? Cause { get; set; }

        /// <summary>What GitHub has of this plan. A command that failed may still have been applied.</summary>
        public string Writes
        {
            get
            {
                if (!WritesStarted) return "none";
                return Pushed ? "partial" : "unknown";
            }
        }
    }
}
