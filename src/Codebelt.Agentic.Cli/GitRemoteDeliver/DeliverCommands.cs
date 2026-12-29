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
        JsonObject? workspace = null;
        if (number is null)
        {
            workspace = await new Collector(new Tools(directory, token), step).DiscoverAsync(repository, baseName);
            repository = Text(workspace["repository"]);
            number = Int(workspace["pull_request_number"]);
        }

        repository ??= await ResolveRepositoryAsync();
        var result = new JsonObject
        {
            ["schema"] = "codebeltnet/git-remote-deliver/inspection/1",
            ["observed_at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["repository"] = repository,
            ["workspace"] = workspace,
        };
        if (number is null)
        {
            result["pull_request"] = null;
            result["evidence_gaps"] = new JsonArray();
        }
        else
        {
            await AddHostedStateAsync(result, new HostedState(client, repository), repository, number.Value, withReviews);
        }

        return result.ToJsonString(Compact);
    }

    /// <summary>
    /// Reruns the failed jobs, unless the workflow is active, the failure is already recovered or a job reached the limit for this
    /// commit. The limit counts failed executions of the job. Whether they share a cause is for the caller to judge.
    /// </summary>
    public async Task<string> RetryAsync(DeliverTarget target, long? jobId, long? runId, int maximum)
    {
        var (repository, hosted) = await OpenAsync(target);
        step("reading the workflow run");
        if (jobId is not null)
        {
            var job = await GetAsync($"repos/{repository}/actions/jobs/{jobId}", $"job {jobId}");
            runId = Long(job["run_id"]) ?? throw new InvalidOperationException($"GitHub names no workflow run for job {jobId}.");
        }

        var endpoint = $"repos/{repository}/actions/runs/{runId}";
        var run = await GetAsync(endpoint, $"workflow run {runId}");
        if (Text(run["head_sha"]) != target.ExpectedHead) throw new InvalidOperationException($"Workflow run {runId} validated {Text(run["head_sha"])}, not the head {target.ExpectedHead}. Nothing was retried.");
        if (Text(run["status"]) != "completed") return Unchanged("run-active", "The workflow run is still active, so a recovery may already be running. GitHub reruns jobs only after the run ends.", run);

        var latest = await RequireAsync(hosted, hosted.ReadItemsAsync($"{endpoint}/jobs?filter=latest&per_page=100", "jobs", "jobs of the workflow run"));
        JsonObject[] failed = [.. latest.Where(DeliverRules.HasFailed)];
        if (jobId is not null)
        {
            // The caller may hold the id from an earlier attempt. The job keeps its name in later ones.
            var name = Text((latest.FirstOrDefault(job => Long(job["id"]) == jobId) ?? await GetAsync($"repos/{repository}/actions/jobs/{jobId}", $"job {jobId}"))["name"]);
            failed = [.. failed.Where(job => Text(job["name"]) == name)];
            if (failed.Length > 1) failed = [.. failed.Where(job => Long(job["id"]) == jobId)];
        }

        if (failed.Length == 0) return Unchanged("not-failed", "No such failed job is left in the latest attempt of the workflow run.", run);

        step("counting earlier failures of this commit");
        var runs = await ReadRunsOfWorkflowAsync(hosted, target.ExpectedHead, run);
        if (runs.FirstOrDefault(other => Text(other["status"]) != "completed") is { } active) return Unchanged("run-active", "Another run of this workflow is still active for the same commit, so it may already recover the failure.", active);
        var history = await ReadHistoryAsync(hosted, repository, runs);
        foreach (var name in failed.Select(job => Text(job["name"])!).Distinct(StringComparer.Ordinal))
        {
            var executions = DeliverRules.FailedExecutions(history, name);
            if (executions.Length > maximum)
            {
                throw new InvalidOperationException($"Job '{name}' already failed {executions.Length} times for {target.ExpectedHead}, and the limit allows {maximum} retries after the first failure. Nothing was retried. The count includes every cause and every rerun, whoever started it. Failed executions:\n"
                    + string.Join('\n', executions.Select(job => $"- job {Long(job["id"])}, attempt {Int(job["run_attempt"])}, {Text(job["conclusion"])} in step '{DeliverRules.EndedIn(job) ?? "unknown"}', {Text(job["started_at"])} to {Text(job["completed_at"])}")));
            }
        }

        var attempt = Int(run["run_attempt"]) ?? 1;
        step(jobId is null ? $"rerunning the failed jobs of run {runId}" : $"rerunning job {Long(failed[0]["id"])}");
        try
        {
            await client.SendJsonAsync("POST", jobId is null ? $"{endpoint}/rerun-failed-jobs" : $"repos/{repository}/actions/jobs/{Long(failed[0]["id"])}/rerun", null);
        }
        catch (InvalidOperationException) when (!token.IsCancellationRequested)
        {
            // Another agent may have been faster. Only a refusal that left the run as it was is a failure.
            var current = await GetAsync(endpoint, $"workflow run {runId}");
            if (!HasRestarted(current, attempt)) throw;
            return Unchanged("run-active", "Somebody else restarted the workflow run first.", current);
        }

        var restarted = await WaitForRestartAsync(endpoint, attempt);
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

    public async Task<string> ReplyAsync(DeliverTarget target, string threadId, long lastComment, string bodyFile)
    {
        var text = (await File.ReadAllTextAsync(Path.GetFullPath(bodyFile, directory), Utf8, token)).Trim();
        if (text.Length == 0) throw new InvalidOperationException("The reply is empty.");
        var (repository, hosted) = await OpenAsync(target);
        var (thread, viewer) = await ReadThreadAsync(hosted, target.Number, threadId);
        var comments = DeliverRules.Comments(thread);
        if (Flag(thread["isResolved"])) return Thread("already-resolved", thread);
        AssertAutomated(thread, viewer);
        if (DeliverRules.IsAgentReply(comments[^1], viewer)) return Thread("already-replied", thread);
        AssertCurrent(thread, lastComment);
        if (OptionalFlag(thread["viewerCanReply"]) == false) throw new InvalidOperationException($"{viewer} may not reply to this thread. Nothing was written.");

        step("replying to the review thread");
        var created = await client.SendJsonAsync("POST", $"repos/{repository}/pulls/{target.Number}/comments/{Long(comments[0]["databaseId"])}/replies",
            new JsonObject { ["body"] = $"{text}\n\n{DeliverRules.ReplyMarker}" });
        var id = Long(created?["id"]);
        var (after, _) = await ReadThreadAsync(hosted, target.Number, threadId);
        return id is not null && DeliverRules.Comments(after).Any(comment => Long(comment["databaseId"]) == id)
            ? Thread("replied", after, id)
            : throw new InvalidOperationException($"GitHub accepted reply {id} but does not show it in the thread. Inspect the thread before you write again.");
    }

    public async Task<string> ResolveAsync(DeliverTarget target, string threadId, long lastComment)
    {
        var (_, hosted) = await OpenAsync(target);
        var (thread, viewer) = await ReadThreadAsync(hosted, target.Number, threadId);
        if (Flag(thread["isResolved"])) return Thread("already-resolved", thread);
        AssertAutomated(thread, viewer);
        AssertCurrent(thread, lastComment);
        if (OptionalFlag(thread["viewerCanResolve"]) == false) throw new InvalidOperationException($"{viewer} may not resolve this thread. Nothing was written.");

        step("resolving the review thread");
        await client.GhAsync(null, "api", "graphql", "-f", "query=mutation($thread: ID!) { resolveReviewThread(input: {threadId: $thread}) { thread { isResolved } } }", "-f", $"thread={threadId}");
        var (after, _) = await ReadThreadAsync(hosted, target.Number, threadId);
        return Flag(after["isResolved"]) ? Thread("resolved", after) : throw new InvalidOperationException("GitHub accepted the request but still shows the thread as unresolved.");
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
        var reviews = withReviews ? hosted.ReadListAsync($"pulls/{number}/reviews", "reviews") : null;
        var comments = withReviews ? hosted.ReadListAsync($"issues/{number}/comments", "comments") : null;

        JsonObject[] checks = [.. await headChecks, .. await mergeChecks];
        var (branchRules, branch) = await rules;
        var (reviewThreads, viewer, decision) = await threads;
        var headAccess = access is null ? null : (await access).Value as JsonObject;
        result["pull_request"] = new JsonObject
        {
            ["number"] = number,
            ["url"] = Text(pullRequest["html_url"]),
            ["state"] = Text(pullRequest["state"]),
            ["merged"] = Flag(pullRequest["merged"]),
            ["draft"] = Flag(pullRequest["draft"]),
            ["author"] = Text(pullRequest["user"]?["login"]),
            ["title"] = Text(pullRequest["title"]),
            ["head_ref"] = Text(pullRequest["head"]?["ref"]),
            ["head_sha"] = headSha,
            ["head_repository"] = headRepository,
            ["is_fork"] = !repository.Equals(headRepository, StringComparison.OrdinalIgnoreCase),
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
        result["workflow_runs"] = await runs is { } workflowRuns ? SummarizeRuns(workflowRuns) : null;
        result["review_threads"] = reviewThreads is null ? null : SummarizeThreads(reviewThreads, viewer, withReviews);
        if (withReviews)
        {
            result["reviews"] = await reviews! is { } reviewList ? new JsonArray([.. reviewList.Select(review => (JsonNode)ToRemark(review))]) : null;
            result["comments"] = await comments! is { } commentList ? new JsonArray([.. commentList.Select(comment => (JsonNode)ToRemark(comment))]) : null;
        }

        result["evidence_gaps"] = new JsonArray([.. hosted.GetGaps().Select(gap => (JsonNode)gap)]);
    }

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

    private static JsonObject SummarizeRuns(JsonObject[] runs) => new()
    {
        ["total"] = runs.Length,
        ["not_succeeded"] = new JsonArray([.. runs.Where(run => Text(run["conclusion"]) is not ("success" or "skipped" or "neutral")).Select(run => (JsonNode)new JsonObject
        {
            ["id"] = Long(run["id"]),
            ["name"] = Text(run["name"]),
            ["event"] = Text(run["event"]),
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
            ["last_comment"] = comments.Length == 0 ? null : Long(comments[^1]["databaseId"]),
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

    /// <summary>Every write starts here: the pull request must be open, and its head the commit that the caller assessed.</summary>
    private async Task<(string Repository, HostedState Hosted)> OpenAsync(DeliverTarget target)
    {
        var repository = target.Repository ?? await ResolveRepositoryAsync();
        var hosted = new HostedState(client, repository);
        step($"reading pull request #{target.Number}");
        var pullRequest = await hosted.ReadPullRequestAsync(target.Number);
        if (Text(pullRequest["state"]) != "open") throw new InvalidOperationException($"Pull request #{target.Number} is not open. Nothing was written.");
        var head = Text(pullRequest["head"]?["sha"]);
        return head == target.ExpectedHead
            ? (repository, hosted)
            : throw new InvalidOperationException($"Pull request #{target.Number} moved from {target.ExpectedHead} to {head}. Nothing was written. Inspect it again and reassess.");
    }

    /// <summary>The runs of this workflow for the commit, because a new run of it does not make an old failure new.</summary>
    private static async Task<JsonObject[]> ReadRunsOfWorkflowAsync(HostedState hosted, string headSha, JsonObject run) =>
    [
        .. (await RequireAsync(hosted, hosted.ReadRunsAsync(headSha)))
            .Where(other => Long(other["workflow_id"]) == Long(run["workflow_id"]) && Text(other["event"]) == Text(run["event"]))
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

    private async Task<JsonObject> WaitForRestartAsync(string endpoint, int attempt)
    {
        foreach (var delay in new[] { 0, 1, 2, 4, 8 })
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), token);
            var run = await GetAsync(endpoint, "the workflow run");
            if (HasRestarted(run, attempt)) return run;
        }

        throw new InvalidOperationException("GitHub accepted the retry but does not show a new attempt yet. Inspect again before you retry anything.");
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

    private static void AssertCurrent(JsonObject thread, long lastComment)
    {
        var last = Long(DeliverRules.Comments(thread)[^1]["databaseId"]);
        if (last != lastComment) throw new InvalidOperationException($"The review thread ends with comment {last}, not {lastComment}. Nothing was written. Read it again and reassess.");
    }

    /// <remarks>
    /// After a reply, <c>last_comment</c> is that reply and not whatever ends the thread by now. A comment that arrived in between
    /// then stops the next write, because nobody has read it.
    /// </remarks>
    private static string Thread(string result, JsonObject thread, long? reply = null) => new JsonObject
    {
        ["result"] = result,
        ["thread"] = Text(thread["id"]),
        ["reply"] = reply,
        ["last_comment"] = reply ?? Long(DeliverRules.Comments(thread)[^1]["databaseId"]),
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
