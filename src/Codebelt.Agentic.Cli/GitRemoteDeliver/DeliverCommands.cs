using System.Globalization;
using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.GitRemotePr;
using Codebelt.Agentic.Cli.GitRemoteProtect;
using static Codebelt.Agentic.Cli.GitRemoteProtect.ProtectRules;

namespace Codebelt.Agentic.Cli.GitRemoteDeliver;

internal sealed class DeliverCommands(string directory, Action<string> step, CancellationToken token)
{
    private const string Head = "head";
    private const string TestMerge = "test_merge";
    private readonly ProtectGitHubClient client = new(directory, token);

    public async Task<string> InspectAsync(string? repository, int? number, string? baseName, bool withReviews)
    {
        var collector = new Collector(new Tools(directory, token), step);
        JsonObject? workspace = null;
        if (number is null)
        {
            workspace = await collector.DiscoverAsync(repository, baseName);
            repository = Text(workspace["repository"]);
            number = Int(workspace["pull_request_number"]);
        }

        repository ??= await ResolveRepositoryAsync();
        var result = CreateInspection(repository);
        var hosted = new HostedState(client, repository);
        if (number is null)
        {
            result["pull_request"] = null;
            result["closed_pull_requests"] = await ReadClosedAsync(hosted, workspace!);
        }
        else await AddHostedStateAsync(result, hosted, repository, number.Value, withReviews);
        // The selected pull request comes first: a checkout that has nothing to do with it must not delay or prevent its inspection.
        workspace ??= await ReadNumberedWorkspaceAsync(collector, result["pull_request"]!);
        result["workspace"] = workspace;
        await AddPublicationTargetAsync(result, workspace, hosted);
        result["evidence_gaps"] = new JsonArray([.. hosted.GetGaps().Select(gap => (JsonNode)gap)]);
        return result.ToJsonString(Compact);
    }

    /// <summary>
    /// Watches the pull request with the evidence of <c>inspect</c>. Each observation has its own token, so that one that hangs
    /// ends without the watch.
    /// </summary>
    public Task<DeliverResult> WatchAsync(string repository, int number, WatchRequest request) =>
        new DeliverWatch(limit => new DeliverCommands(directory, _ => { }, limit).ObserveAsync(repository, number, request.ExpectedHead), step, () => DateTimeOffset.UtcNow, Task.Delay).RunAsync(request, token);

    private async Task<JsonObject> ObserveAsync(string repository, int number, string expectedHead)
    {
        var result = CreateInspection(repository);
        var hosted = new HostedState(client, repository);
        await AddHostedStateAsync(result, hosted, repository, number, withReviews: false);
        result["evidence_gaps"] = new JsonArray([.. hosted.GetGaps().Select(gap => (JsonNode)gap)]);
        return hosted.HidesChanges && !DeliverWatch.HasEnded(result, expectedHead) ? throw new InvalidOperationException($"The evidence is incomplete. {string.Join(' ', hosted.GetGaps())}") : result;
    }

    private static JsonObject CreateInspection(string repository) => new()
    {
        ["schema"] = "codebeltnet/git-remote-deliver/inspection/1",
        ["observed_at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["repository"] = repository,
    };

    /// <summary>A branch without an open pull request can have had one, and whether to replace that is not for a delivery to decide.</summary>
    private static async Task<JsonArray?> ReadClosedAsync(HostedState hosted, JsonObject workspace)
    {
        if (Text(workspace["head_repository"]) is not { } headRepository || Text(workspace["remote_branch"]) is not { } remoteBranch) return null;
        var closed = await hosted.ReadOfHeadAsync("closed", headRepository, remoteBranch);
        return closed is null ? null : new JsonArray([.. closed.Select(other => (JsonNode)new JsonObject { ["number"] = Int(other["number"]), ["merged"] = Text(other["merged_at"]) is not null })]);
    }

    /// <summary>A numbered pull request can be inspected from anywhere, so a directory that cannot publish is an answer and not a failure.</summary>
    private static async Task<JsonObject> ReadNumberedWorkspaceAsync(Collector collector, JsonNode pullRequest)
    {
        try
        {
            return await collector.ReadWorkspaceAsync((repository, branch) => IsHeadOf(pullRequest, repository, branch));
        }
        catch (InvalidOperationException exception)
        {
            return new JsonObject { ["publication_issue"] = exception.Message };
        }
    }

    private static bool IsHeadOf(JsonNode pullRequest, string repository, string branch) =>
        branch == Text(pullRequest["head_ref"]) && repository.Equals(Text(pullRequest["head_repository"]), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a push from this checkout would reach the inspected pull request, and whether its branch takes direct pushes.</summary>
    private async Task AddPublicationTargetAsync(JsonObject result, JsonObject workspace, HostedState hosted)
    {
        var headRepository = Text(workspace["head_repository"]);
        var remoteBranch = Text(workspace["remote_branch"]);
        var pullRequest = result["pull_request"] as JsonObject;
        // Without a publication target it is unknown which branch this checkout belongs to, and publication_issue says why.
        if (headRepository is null || remoteBranch is null)
        {
            workspace["is_pull_request_head"] = null;
            return;
        }

        var isHead = pullRequest is not null && IsHeadOf(pullRequest, headRepository, remoteBranch);
        workspace["is_pull_request_head"] = isHead;
        // Another checkout than the one of the pull request publishes nothing for it.
        if (pullRequest is not null && !isHead) return;
        if (isHead && Text(pullRequest!["state"]) == "open" && workspace["unpushed_commits"] is null)
        {
            hosted.AddGap($"unpushed commits: it is unknown whether this checkout holds commits that the pull request lacks. {Text(workspace["publication_issue"])}".TrimEnd());
        }

        if (isHead && Text(workspace["published_sha"]) is { } published && published != Text(pullRequest!["head_sha"]))
        {
            hosted.AddGap($"pull request head: GitHub shows {Text(pullRequest["head_sha"])}, but the branch is at {published}. The checks and reviews belong to the former. Inspect again.");
        }

        var target = headRepository.Equals(Text(result["repository"]), StringComparison.OrdinalIgnoreCase) ? hosted : new HostedState(client, headRepository);
        workspace["is_protected_branch"] = await target.IsProtectedAsync(remoteBranch);
        if (target != hosted) foreach (var gap in target.GetGaps()) hosted.AddGap(gap);
    }

    /// <summary>
    /// Reruns the failed jobs, unless the workflow is active, the failure is already recovered or a job reached the limit for this
    /// commit. The limit counts failed executions of the job. Whether they share a cause is for the caller to judge.
    /// </summary>
    public async Task<string> RetryAsync(DeliverTarget target, long? jobId, long? runId, int maximum)
    {
        var (repository, hosted) = (target.Repository, new HostedState(client, target.Repository));
        var pullRequest = await ReadAssessedAsync(hosted, target);
        step("reading the workflow run");
        JsonObject? selected = null;
        if (jobId is not null)
        {
            selected = await GetAsync($"repos/{repository}/actions/jobs/{jobId}", $"job {jobId}");
            runId = Long(selected["run_id"]) ?? throw new InvalidOperationException($"GitHub names no workflow run for job {jobId}.");
        }

        var endpoint = $"repos/{repository}/actions/runs/{runId}";
        var run = await GetAsync(endpoint, $"workflow run {runId}");
        if (Text(run["head_sha"]) != target.ExpectedHead) throw new InvalidOperationException($"Workflow run {runId} validated {Text(run["head_sha"])}, not the head {target.ExpectedHead}. Nothing was retried.");
        await AssertValidatesAsync(hosted, target, pullRequest, run);
        if (Text(run["status"]) != "completed") return Unchanged("run-active", "The workflow run is still active, so a recovery may already be running. GitHub reruns jobs only after the run ends.", run);

        var latest = await RequireAsync(hosted, hosted.ReadItemsAsync($"{endpoint}/jobs?filter=latest&per_page=100", "jobs", "jobs of the workflow run"));
        JsonObject[] failed = [.. latest.Where(DeliverRules.HasFailed)];
        if (jobId is not null)
        {
            failed = SelectFailedJob(latest, selected!, runId!.Value);
        }

        if (failed.Length == 0) return Unchanged("not-failed", "No such failed job is left in the latest attempt of the workflow run.", run);

        step("counting earlier failures of this commit");
        var runs = await ReadRunsOfWorkflowAsync(hosted, target, pullRequest, run);
        if (runs.FirstOrDefault(other => Text(other["status"]) != "completed") is { } active) return Unchanged("run-active", "Another run of this workflow is still active for the same commit, so it may already recover the failure.", active);
        var history = await ReadHistoryAsync(hosted, repository, runs);
        // GitHub also reruns the jobs that depend on these, whether they failed last or not, so their limit counts too.
        string[] names = [.. failed.Select(job => Text(job["name"])!).Distinct(StringComparer.Ordinal)];
        string[] dependents = [.. latest.Select(job => Text(job["name"])!).Distinct(StringComparer.Ordinal).Where(other => !names.Contains(other) && names.Any(name => DeliverRules.MayDependOn(history, other, name)))];
        foreach (var name in names.Concat(dependents))
        {
            var executions = DeliverRules.FailedExecutions(history, name);
            if (executions.Length > maximum)
            {
                var reach = dependents.Contains(name) ? $" It may depend on '{names.First(retried => DeliverRules.MayDependOn(history, name, retried))}', and then GitHub would rerun it too." : string.Empty;
                throw new InvalidOperationException($"Job '{name}' already failed {executions.Length} times for {target.ExpectedHead}, and the limit allows {maximum} retries after the first failure.{reach} Nothing was retried. The count includes every cause and every rerun, whoever started it. Failed executions:\n"
                    + string.Join('\n', executions.Select(job => $"- job {Long(job["id"])}, attempt {Int(job["run_attempt"])}, {Text(job["conclusion"])} in step '{DeliverRules.EndedIn(job) ?? "unknown"}', {Text(job["started_at"])} to {Text(job["completed_at"])}")));
            }
        }

        var attempt = Int(run["run_attempt"]) ?? 1;
        // Reading the history can take a while. GitHub has no conditional rerun, so this is as close to the write as a check can be.
        var latestRun = await GetAsync(endpoint, $"workflow run {runId}");
        if (HasRestarted(latestRun, attempt)) return Unchanged("run-active", "Somebody else restarted the workflow run in the meantime. Inspect again.", latestRun);
        await ReadAssessedAsync(hosted, target);
        step(jobId is null ? $"rerunning the failed jobs of run {runId}" : $"rerunning job {Long(failed[0]["id"])}");
        try
        {
            await SendAsync("the retry", () => client.SendJsonAsync("POST", jobId is null ? $"{endpoint}/rerun-failed-jobs" : $"repos/{repository}/actions/jobs/{Long(failed[0]["id"])}/rerun", null));
        }
        catch (InvalidOperationException) when (!token.IsCancellationRequested)
        {
            // Another agent may have been faster, or GitHub accepted the retry and its answer got lost. When the run does not show
            // that, the original error stays, because it says whether the retry may still have been applied.
            var current = await client.TryGetJsonAsync(endpoint);
            if (current.Value is not JsonObject found || !HasRestarted(found, attempt)) throw;
            return Unchanged("run-active", "The workflow run was restarted, by somebody else or by this request.", found);
        }

        var restarted = await ConfirmAsync("the retry", () => WaitForRestartAsync(endpoint, attempt));
        return new JsonObject
        {
            ["result"] = "retried",
            ["run_id"] = runId,
            ["attempt"] = Int(restarted["run_attempt"]),
            ["status"] = Text(restarted["status"]),
            ["jobs"] = new JsonArray([.. failed.Select(job => (JsonNode)new JsonObject
            {
                ["name"] = Text(job["name"]),
                ["failed_executions"] = DeliverRules.FailedExecutions(history, Text(job["name"])!).Length,
                ["max_retries"] = maximum,
            })]),
        }.ToJsonString(Compact);
    }

    public async Task<string> ReplyAsync(DeliverTarget target, string threadId, long lastComment, string version, string bodyFile)
    {
        var text = (await File.ReadAllTextAsync(Path.GetFullPath(bodyFile, directory), Utf8, token)).Trim();
        if (text.Length == 0) throw new InvalidOperationException("The reply is empty.");
        var hosted = new HostedState(client, target.Repository);
        await ReadAssessedAsync(hosted, target);
        var (thread, viewer) = await ReadThreadAsync(hosted, target.Number, threadId);
        var comments = DeliverRules.Comments(thread);
        if (Flag(thread["isResolved"])) return Thread("already-resolved", thread, comments);
        AssertAutomated(thread, viewer);
        if (IsAnswered(comments, viewer, target.ExpectedHead, lastComment, version, text)) return Thread("already-replied", thread, comments);
        AssertCurrent(comments, lastComment, version);
        if (OptionalFlag(thread["viewerCanReply"]) == false) throw new InvalidOperationException($"{viewer} may not reply to this thread. Nothing was written.");

        if (comments.Length >= DeliverRules.CommentLimit) throw new InvalidOperationException($"The thread has {comments.Length} comments, so a further one could not be verified. Nothing was written. Leave it to a person.");

        await ReadAssessedAsync(hosted, target);
        step("replying to the review thread");
        var created = await SendAsync("the reply", () => client.SendJsonAsync("POST", $"repos/{target.Repository}/pulls/{target.Number}/comments/{DeliverRules.CommentId(comments[0])}/replies",
            new JsonObject { ["body"] = $"{text}\n\n{DeliverRules.CreateReplyMarker(target.ExpectedHead)}" }));
        var id = Long(created?["id"]);
        return await ConfirmAsync($"reply {id}", async () =>
        {
            var (after, _) = await ReadThreadAsync(hosted, target.Number, threadId);
            var reply = DeliverRules.Comments(after).FirstOrDefault(comment => id is not null && DeliverRules.CommentId(comment) == id) ?? throw new InvalidOperationException("The thread does not show it.");
            // The assessed comments and this reply, not whatever the thread holds by now.
            return Thread("replied", after, [.. comments, reply], id);
        });
    }

    public async Task<string> ResolveAsync(DeliverTarget target, string threadId, long lastComment, string version)
    {
        var hosted = new HostedState(client, target.Repository);
        await ReadAssessedAsync(hosted, target);
        var (thread, viewer) = await ReadThreadAsync(hosted, target.Number, threadId);
        var comments = DeliverRules.Comments(thread);
        if (Flag(thread["isResolved"])) return Thread("already-resolved", thread, comments);
        AssertAutomated(thread, viewer);
        AssertCurrent(comments, lastComment, version);
        if (OptionalFlag(thread["viewerCanResolve"]) == false) throw new InvalidOperationException($"{viewer} may not resolve this thread. Nothing was written.");

        await ReadAssessedAsync(hosted, target);
        step("resolving the review thread");
        await SendAsync("the resolution", () => client.GhAsync(null, "api", "graphql", "-f", "query=mutation($thread: ID!) { resolveReviewThread(input: {threadId: $thread}) { thread { isResolved } } }", "-f", $"thread={threadId}"));
        return await ConfirmAsync("the resolution", async () =>
        {
            var (after, _) = await ReadThreadAsync(hosted, target.Number, threadId);
            return Flag(after["isResolved"]) ? Thread("resolved", after, DeliverRules.Comments(after)) : throw new InvalidOperationException("The thread still shows as unresolved.");
        });
    }

    private async Task AddHostedStateAsync(JsonObject result, HostedState hosted, string repository, int number, bool withReviews)
    {
        step($"reading pull request #{number}");
        var pullRequest = await hosted.ReadPullRequestAsync(number);
        var headSha = Text(pullRequest["head"]?["sha"])!;
        var headRepository = Text((pullRequest["head"]?["repo"] as JsonObject)?["full_name"]);
        var isOpen = Text(pullRequest["state"]) == "open";
        var mergeable = OptionalFlag(pullRequest["mergeable"]);
        // For a closed pull request this field is the actual merge, and with conflicts it is an outdated test merge.
        var testMerge = isOpen && mergeable == true ? Text(pullRequest["merge_commit_sha"]) : null;
        if (isOpen && mergeable is null) hosted.AddGap("mergeability: GitHub is still computing it, and the test merge commit with it. Inspect again.");

        step("reading checks, workflow runs, branch rules and reviews");
        var headChecks = hosted.ReadChecksAsync(headSha, Head);
        var mergeChecks = testMerge is null ? Task.FromResult<JsonObject[]>([]) : hosted.ReadChecksAsync(testMerge, TestMerge);
        var runs = hosted.ReadRunsAsync(headSha);
        var rules = hosted.ReadBaseAsync(Text(pullRequest["base"]?["ref"])!);
        var threads = hosted.ReadThreadsAsync(number);
        var access = headRepository is null ? null : client.TryGetJsonAsync($"repos/{headRepository}");
        var reviews = hosted.ReadListAsync($"pulls/{number}/reviews", "reviews");
        var comments = hosted.ReadListAsync($"issues/{number}/comments", "comments");
        var siblings = isOpen ? hosted.ReadSameHeadAsync(pullRequest) : Task.FromResult<int[]?>([]);

        JsonObject[] checks = [.. await headChecks, .. await mergeChecks];
        var (branchRules, branch) = await rules;
        var (reviewThreads, viewer, decision) = await threads;
        var headAccess = access is null ? null : (await access).Value as JsonObject;
        var sameHead = await siblings;
        result["pull_request"] = new JsonObject
        {
            ["number"] = number,
            ["url"] = Text(pullRequest["html_url"]),
            ["state"] = Text(pullRequest["state"]),
            ["merged"] = Flag(pullRequest["merged"]),
            ["draft"] = Flag(pullRequest["draft"]),
            ["author"] = Text(pullRequest["user"]?["login"]),
            ["assignees"] = new JsonArray([.. (pullRequest["assignees"] as JsonArray ?? []).Select(user => (JsonNode?)Text(user?["login"]))]),
            ["title"] = Text(pullRequest["title"]),
            ["head_ref"] = Text(pullRequest["head"]?["ref"]),
            ["head_sha"] = headSha,
            ["head_repository"] = headRepository,
            ["is_fork"] = !repository.Equals(headRepository, StringComparison.OrdinalIgnoreCase),
            ["same_head_pull_requests"] = sameHead is null ? null : new JsonArray([.. sameHead.Select(other => (JsonNode)other)]),
            ["maintainer_can_modify"] = Flag(pullRequest["maintainer_can_modify"]),
            ["base_ref"] = Text(pullRequest["base"]?["ref"]),
            ["base_sha"] = Text(pullRequest["base"]?["sha"]),
            ["base_tip_sha"] = Text(branch?["commit"]?["sha"]),
            ["test_merge_sha"] = testMerge,
            ["mergeable"] = mergeable,
            ["mergeable_state"] = Text(pullRequest["mergeable_state"]),
            ["review_decision"] = decision,
        };
        result["viewer"] = new JsonObject { ["login"] = viewer, ["can_push_head"] = OptionalFlag(headAccess?["permissions"]?["push"]) };
        result["checks"] = Summarize(checks);
        AddRequirements(result, branchRules, branch, checks);
        var workflowRuns = await runs;
        var headRef = Text(pullRequest["head"]?["ref"]);
        result["workflow_runs"] = workflowRuns is null ? null : SummarizeRuns(workflowRuns, run => DeliverRules.GetForeignOrigin(run, repository, number, headRef, headRepository) ?? DeliverRules.GetSharedOrigin(run, sameHead));
        if (isOpen && checks.Length == 0 && workflowRuns is { Length: 0 }) hosted.AddGap("validation: GitHub shows no check and no workflow run for this commit. Right after a push they may not have started yet. Inspect again.");
        result["review_threads"] = reviewThreads is null ? null : SummarizeThreads(reviewThreads, viewer, withReviews);
        var (reviewList, commentList) = (await reviews, await comments);
        result["review_version"] = reviewThreads is null || reviewList is null || commentList is null ? null : GetReviewVersion(reviewThreads, reviewList, commentList);
        // Whoever starts a watch from incomplete evidence would take what is missing here for something that was seen.
        result["watch_state"] = reviewThreads is null || reviewList is null || commentList is null || hosted.HidesChanges ? null : WatchState.Create(result, reviewThreads, reviewList, commentList, viewer).ToString();
        if (withReviews)
        {
            result["reviews"] = reviewList is null ? null : new JsonArray([.. reviewList.Select(review => (JsonNode)ToRemark(review))]);
            result["comments"] = commentList is null ? null : new JsonArray([.. commentList.Select(comment => (JsonNode)ToRemark(comment))]);
        }
    }

    /// <summary>Changes with every review, comment, edit and resolution, so a caller can watch the review without reading all of it.</summary>
    private static string GetReviewVersion(JsonObject[] threads, JsonObject[] reviews, JsonObject[] comments) => DeliverRules.Hash(
    [
        .. threads.Select(thread => $"{Text(thread["id"])} {Flag(thread["isResolved"])} {DeliverRules.GetVersion(DeliverRules.Comments(thread))}"),
        .. reviews.Concat(comments).Select(remark => $"{Long(remark["id"])} {Text(remark["state"])} {Text(remark["updated_at"])} {Text(remark["body"])}"),
    ]);

    private static JsonObject Summarize(JsonObject[] checks)
    {
        int Count(string state) => checks.Count(check => Text(check["state"]) == state);
        return new JsonObject
        {
            ["total"] = checks.Length,
            [DeliverRules.Passed] = Count(DeliverRules.Passed),
            [DeliverRules.Failed] = Count(DeliverRules.Failed),
            [DeliverRules.Pending] = Count(DeliverRules.Pending),
            // The rest passed. Hundreds of passing checks would only hide these.
            ["not_passed"] = new JsonArray([.. checks.Where(check => Text(check["state"]) != DeliverRules.Passed).OrderBy(check => Text(check["started_at"]), StringComparer.Ordinal)]),
        };
    }

    /// <summary>Requirements come from rulesets and from older branch protection. Only when both were read is their absence known.</summary>
    private static void AddRequirements(JsonObject result, JsonObject[]? rules, JsonObject? branch, JsonObject[] checks)
    {
        var protection = branch?["protection"]?["required_status_checks"];
        var required = new List<(string Context, long? App)>();
        foreach (var check in (rules ?? []).Where(rule => Text(rule["type"]) == "required_status_checks").SelectMany(rule => (rule["parameters"]?["required_status_checks"] as JsonArray ?? []).OfType<JsonObject>()))
        {
            required.Add((Text(check["context"])!, Long(check["integration_id"])));
        }

        if (protection is JsonObject)
        {
            var bound = (protection["checks"] as JsonArray ?? []).OfType<JsonObject>().Select(check => (Text(check["context"])!, Long(check["app_id"]))).ToArray();
            required.AddRange(bound);
            required.AddRange((protection["contexts"] as JsonArray ?? []).Select(Text).OfType<string>().Where(context => !bound.Any(check => check.Item1 == context)).Select(context => (context, (long?)null)));
        }

        result["required_checks"] = rules is null && branch is null
            ? null
            : new JsonArray([.. required.Distinct().OrderBy(check => check.Context, StringComparer.Ordinal).Select(check => (JsonNode)DeliverRules.ToRequirement(check.Context, check.App, checks))]);
        result["branch_rules"] = rules is null
            ? null
            : new JsonArray([.. rules.Where(rule => Text(rule["type"]) != "required_status_checks").Select(rule => (JsonNode)new JsonObject { ["type"] = Text(rule["type"]), ["parameters"] = rule["parameters"]?.DeepClone() })]);
    }

    private static JsonObject SummarizeRuns(JsonObject[] runs, Func<JsonObject, string?> getForeignOrigin) => new()
    {
        ["total"] = runs.Length,
        // What did start shows what is still missing. A push run of a workflow does not stand for its pull request run.
        ["started"] = new JsonArray([.. runs.Where(run => getForeignOrigin(run) is null).Select(run => (Name: Text(run["name"]), Event: Text(run["event"]))).Distinct().OrderBy(run => run.Name, StringComparer.Ordinal).ThenBy(run => run.Event, StringComparer.Ordinal).Select(run => (JsonNode)new JsonObject { ["name"] = run.Name, ["event"] = run.Event })]),
        ["not_succeeded"] = new JsonArray([.. runs.Where(run => Text(run["conclusion"]) is not ("success" or "skipped" or "neutral")).Select(run => (JsonNode)new JsonObject
        {
            ["id"] = Long(run["id"]),
            ["name"] = Text(run["name"]),
            ["event"] = Text(run["event"]),
            ["not_this_pull_request"] = getForeignOrigin(run),
            // A later run of the same workflow and event took its place, which often is what cancelled it.
            ["superseded"] = Long(run["workflow_id"]) is { } workflow && runs.Any(other => Long(other["id"]) > Long(run["id"]) && Long(other["workflow_id"]) == workflow && Text(other["event"]) == Text(run["event"]) && getForeignOrigin(other) is null),
            ["attempt"] = Int(run["run_attempt"]),
            ["status"] = Text(run["status"]),
            ["conclusion"] = Text(run["conclusion"]),
            ["url"] = Text(run["html_url"]),
        })]),
    };

    private static JsonObject SummarizeThreads(JsonObject[] threads, string? viewer, bool withText)
    {
        var open = threads.Where(thread => !Flag(thread["isResolved"])).ToArray();
        var summary = new JsonObject
        {
            ["total"] = threads.Length,
            ["unresolved_automated"] = open.Count(thread => DeliverRules.IsAutomated(thread, viewer)),
            ["unresolved_with_person"] = open.Count(thread => !DeliverRules.IsAutomated(thread, viewer)),
        };
        if (withText)
        {
            // A resolved discussion with a person may hold a decision that a later finding contradicts.
            summary["threads"] = new JsonArray([.. threads.Where(thread => !Flag(thread["isResolved"]) || !DeliverRules.IsAutomated(thread, viewer)).Select(thread => (JsonNode)ToThread(thread, viewer))]);
        }

        return summary;
    }

    private static JsonObject ToThread(JsonObject thread, string? viewer)
    {
        var comments = DeliverRules.Comments(thread);
        return new JsonObject
        {
            ["id"] = Text(thread["id"]),
            ["participation"] = DeliverRules.IsAutomated(thread, viewer) ? "automated" : "person",
            ["resolved"] = Flag(thread["isResolved"]),
            ["outdated"] = Flag(thread["isOutdated"]),
            ["path"] = Text(thread["path"]),
            ["line"] = Int(thread["line"]),
            ["last_comment"] = comments.Length == 0 ? null : DeliverRules.CommentId(comments[^1]),
            ["version"] = DeliverRules.GetVersion(comments),
            ["comments"] = new JsonArray([.. comments.Select(comment => (JsonNode)new JsonObject
            {
                ["author"] = Text(comment["author"]?["login"]),
                ["author_type"] = Text(comment["author"]?["__typename"]),
                ["is_agent_reply"] = DeliverRules.IsAgentReply(comment, viewer),
                ["created_at"] = Text(comment["createdAt"]),
                ["commit"] = Text(comment["originalCommit"]?["oid"]),
                ["body"] = Text(comment["body"]),
                ["url"] = Text(comment["url"]),
            })]),
        };
    }

    private static JsonObject ToRemark(JsonObject source) => new()
    {
        ["author"] = Text(source["user"]?["login"]),
        ["author_type"] = Text(source["user"]?["type"]),
        ["state"] = Text(source["state"]),
        ["commit"] = Text(source["commit_id"]),
        ["created_at"] = Text(source["submitted_at"] ?? source["created_at"]),
        ["updated_at"] = Text(source["updated_at"]),
        ["body"] = Text(source["body"]),
        ["url"] = Text(source["html_url"]),
    };

    private async Task<string> ResolveRepositoryAsync()
    {
        var name = Text(JsonNode.Parse(await client.GhAsync(null, "repo", "view", "--json", "nameWithOwner"))?["nameWithOwner"]);
        return name ?? throw new InvalidOperationException("The GitHub repository could not be resolved here. Pass --repository owner/repo.");
    }

    /// <summary>
    /// Every write starts with this and repeats it as its last read: the pull request must be open, and its head the commit that
    /// the caller assessed. GitHub accepts no expected state with these writes, so a change within that last moment goes unseen.
    /// </summary>
    private async Task<JsonObject> ReadAssessedAsync(HostedState hosted, DeliverTarget target)
    {
        step($"reading pull request #{target.Number}");
        var pullRequest = await hosted.ReadPullRequestAsync(target.Number);
        if (Text(pullRequest["state"]) != "open") throw new InvalidOperationException($"Pull request #{target.Number} is not open. Nothing was written.");
        var head = Text(pullRequest["head"]?["sha"]);
        return head == target.ExpectedHead
            ? pullRequest
            : throw new InvalidOperationException($"Pull request #{target.Number} moved from {target.ExpectedHead} to {head}. Nothing was written. Inspect it again and reassess.");
    }

    /// <summary>A retry may only repeat validation of the selected pull request, and unclear evidence refuses it.</summary>
    private async Task AssertValidatesAsync(HostedState hosted, DeliverTarget target, JsonObject pullRequest, JsonObject run)
    {
        var headRef = Text(pullRequest["head"]?["ref"])!;
        var origin = DeliverRules.GetForeignOrigin(run, target.Repository, target.Number, headRef, Text((pullRequest["head"]?["repo"] as JsonObject)?["full_name"]));
        if (origin is null && Text(run["event"]) == "push" && await HasTagAsync(target.Repository, headRef))
        {
            origin = $"It was started by a push to '{headRef}', which is also a tag, and GitHub does not say which one.";
        }
        else if (origin is null && Text(run["event"]) == "pull_request" && DeliverRules.PullRequestsOf(run).Length == 0)
        {
            origin = DeliverRules.GetSharedOrigin(run, await hosted.ReadSameHeadAsync(pullRequest));
        }

        if (origin is not null) throw new InvalidOperationException($"Workflow run {Long(run["id"])} does not provably validate pull request #{target.Number}. {origin} Nothing was retried.");
    }

    private async Task<bool> HasTagAsync(string repository, string name)
    {
        var tag = await client.TryGetJsonAsync($"repos/{repository}/git/ref/tags/{string.Join('/', name.Split('/').Select(Uri.EscapeDataString))}");
        return tag.Succeeded || (tag.HttpStatus == 404 ? false : throw new InvalidOperationException($"GitHub did not say whether '{name}' is also a tag. Nothing was retried. {tag.Error}"));
    }

    /// <summary>
    /// The failed job that the caller means. An id of the latest attempt is that job alone. An older id stands for the job of the
    /// same name, and several of that name need a choice, because rerunning the wrong one looks like a recovery.
    /// </summary>
    private static JsonObject[] SelectFailedJob(JsonObject[] latest, JsonObject selected, long runId)
    {
        var id = Long(selected["id"]);
        if (latest.FirstOrDefault(job => Long(job["id"]) == id) is { } current) return DeliverRules.HasFailed(current) ? [current] : [];
        var name = Text(selected["name"]);
        JsonObject[] matches = [.. latest.Where(job => Text(job["name"]) == name && DeliverRules.HasFailed(job))];
        return matches.Length < 2
            ? matches
            : throw new InvalidOperationException($"Job {id} is from an earlier attempt, and {matches.Length} jobs named '{name}' failed in the latest one: {string.Join(", ", matches.Select(job => Long(job["id"])))}. Nothing was retried. Pass one of these ids, or --run {runId} for all failed jobs.");
    }

    /// <summary>
    /// The runs of this workflow for the commit, because a new run of it does not make an old failure new. A pull request to
    /// another base validates another merge, so its runs neither count nor block.
    /// </summary>
    private static async Task<JsonObject[]> ReadRunsOfWorkflowAsync(HostedState hosted, DeliverTarget target, JsonObject pullRequest, JsonObject run) =>
    [
        .. (await RequireAsync(hosted, hosted.ReadRunsAsync(target.ExpectedHead)))
            .Where(other => Long(other["workflow_id"]) == Long(run["workflow_id"]) && Text(other["event"]) == Text(run["event"])
                && DeliverRules.GetForeignOrigin(other, target.Repository, target.Number, Text(pullRequest["head"]?["ref"]), Text((pullRequest["head"]?["repo"] as JsonObject)?["full_name"])) is null)
            .Append(run)
            .DistinctBy(other => Long(other["id"])),
    ];

    /// <summary>The jobs of every attempt of the runs.</summary>
    private static async Task<JsonObject[]> ReadHistoryAsync(HostedState hosted, string repository, JsonObject[] runs)
    {
        var jobs = new List<JsonObject>();
        foreach (var id in runs.Select(run => Long(run["id"])))
        {
            jobs.AddRange(await RequireAsync(hosted, hosted.ReadItemsAsync($"repos/{repository}/actions/runs/{id}/jobs?filter=all&per_page=100", "jobs", $"job history of run {id}")));
        }

        return [.. jobs];
    }

    /// <summary>A write needs complete evidence, so here a gap is a failure.</summary>
    private static async Task<JsonObject[]> RequireAsync(HostedState hosted, Task<JsonObject[]?> reading)
    {
        var items = await reading;
        return items is not null && hosted.GetGaps().Length == 0 ? items : throw new InvalidOperationException($"The evidence is incomplete, so nothing was written. {string.Join(' ', hosted.GetGaps())}");
    }

    /// <summary>Only a refusal proves that GitHub did not apply a write. After any other failure it may have.</summary>
    private static async Task<T> SendAsync<T>(string what, Func<Task<T>> send)
    {
        try
        {
            return await send();
        }
        catch (InvalidOperationException exception) when (!exception.Message.Contains("HTTP 4", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"It is unknown whether GitHub applied {what}. Inspect before you repeat it. {exception.Message}", exception);
        }
    }

    /// <summary>GitHub accepted the write, so a failed check of it must not read as if nothing had happened.</summary>
    private static async Task<T> ConfirmAsync<T>(string what, Func<Task<T>> confirm)
    {
        try
        {
            return await confirm();
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException($"GitHub accepted {what}, but its effect could not be confirmed. Inspect before you write again. {exception.Message}", exception);
        }
    }

    private async Task<JsonObject> WaitForRestartAsync(string endpoint, int attempt)
    {
        foreach (var delay in new[] { 0, 1, 2, 4, 8 })
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), token);
            var run = await GetAsync(endpoint, "the workflow run");
            if (HasRestarted(run, attempt)) return run;
        }

        throw new InvalidOperationException("The workflow run does not show a new attempt yet.");
    }

    private static bool HasRestarted(JsonObject run, int attempt) => Int(run["run_attempt"]) > attempt || Text(run["status"]) != "completed";

    private async Task<JsonObject> GetAsync(string endpoint, string what)
    {
        var result = await client.TryGetJsonAsync(endpoint);
        return result.Succeeded && result.Value is JsonObject value ? value : throw new InvalidOperationException($"GitHub did not return {what}. {result.Error}");
    }

    private static async Task<(JsonObject Thread, string? Viewer)> ReadThreadAsync(HostedState hosted, int number, string id)
    {
        var (threads, viewer, _) = await hosted.ReadThreadsAsync(number);
        if (threads is null) throw new InvalidOperationException($"The review threads could not be read. {string.Join(' ', hosted.GetGaps())}");
        return (threads.FirstOrDefault(thread => Text(thread["id"]) == id) ?? throw new InvalidOperationException($"Pull request #{number} has no review thread {id}."), viewer);
    }

    private static void AssertAutomated(JsonObject thread, string? viewer)
    {
        if (!DeliverRules.IsAutomated(thread, viewer)) throw new InvalidOperationException("A person took part in this review thread, so it is theirs to answer and resolve. Nothing was written.");
    }

    private static void AssertCurrent(JsonObject[] comments, long lastComment, string version)
    {
        var last = DeliverRules.CommentId(comments[^1]);
        if (last != lastComment) throw new InvalidOperationException($"The review thread ends with comment {last}, not {lastComment}. Nothing was written. Read it again and reassess.");
        if (DeliverRules.GetVersion(comments) != version) throw new InvalidOperationException("A comment of the review thread was edited or removed since that version. Nothing was written. Read it again and reassess.");
    }

    /// <summary>
    /// Whether an earlier call already wrote this answer: the thread is what the caller assessed, plus one reply for the same head
    /// commit, or it ends with this very text. An answer about an earlier commit, or to other comments, does not count.
    /// </summary>
    private static bool IsAnswered(JsonObject[] comments, string? viewer, string head, long lastComment, string version, string text)
    {
        var last = comments[^1];
        if (comments.Length < 2 || !DeliverRules.IsAgentReply(last, viewer) || !DeliverRules.IsReplyFor(last, head)) return false;
        return DeliverRules.CommentId(comments[^2]) == lastComment
            ? DeliverRules.GetVersion(comments[..^1]) == version
            : DeliverRules.CommentId(last) == lastComment && DeliverRules.GetVersion(comments) == version && (Text(last["body"]) ?? string.Empty).ReplaceLineEndings("\n").StartsWith($"{text.ReplaceLineEndings("\n")}\n\n<!--", StringComparison.Ordinal);
    }

    /// <remarks>
    /// <paramref name="known"/> holds the comments that the caller knows. After a reply that is not whatever the thread holds by now:
    /// a comment that arrived in between then stops the next write, because nobody has read it.
    /// </remarks>
    private static string Thread(string result, JsonObject thread, JsonObject[] known, long? reply = null) => new JsonObject
    {
        ["result"] = result,
        ["thread"] = Text(thread["id"]),
        ["reply"] = reply,
        ["last_comment"] = DeliverRules.CommentId(known[^1]),
        ["version"] = DeliverRules.GetVersion(known),
        ["resolved"] = Flag(thread["isResolved"]),
    }.ToJsonString(Compact);

    private static string Unchanged(string result, string reason, JsonObject run) => new JsonObject
    {
        ["result"] = result,
        ["reason"] = reason,
        ["run_id"] = Long(run["id"]),
        ["attempt"] = Int(run["run_attempt"]),
        ["status"] = Text(run["status"]),
        ["conclusion"] = Text(run["conclusion"]),
    }.ToJsonString(Compact);
}
