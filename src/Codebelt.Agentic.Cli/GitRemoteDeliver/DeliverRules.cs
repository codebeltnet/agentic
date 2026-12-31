using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.GitRemoteProtect.ProtectRules;

namespace Codebelt.Agentic.Cli.GitRemoteDeliver;

/// <summary>What the GitHub answers mean, without judging them. Nothing here starts a process or touches the network.</summary>
internal static partial class DeliverRules
{
    /// <summary>
    /// Ends every reply that <c>reply</c> posts. An agent replies with the account of the person it works for, so only this
    /// tells its own replies from that person's. <see cref="CreateReplyMarker"/> adds the head commit that the reply was written for.
    /// </summary>
    public const string ReplyMarker = "<!-- git-remote-deliver -->";

    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Pending = "pending";
    public const string Missing = "missing";

    /// <summary>Only a commit status passed for a check that a certain app must report, and GitHub does not say which app set the status.</summary>
    public const string Unverified = "unverified";

    /// <summary>How many comments of a thread one query returns.</summary>
    public const int CommentLimit = 100;

    private const string StatusKind = "status";

    private static readonly string[] PermanentFailures = ["HTTP 401", "gh auth login", "shows no pull request", "Required command"];

    private static readonly string[] PassingConclusions = ["success", "neutral", "skipped"];

    /// <summary>A job that ran into <c>timeout-minutes</c> ends as <c>cancelled</c>, so that is a failure here too.</summary>
    private static readonly string[] FailedJobConclusions = ["failure", "timed_out", "cancelled"];

    /// <summary>
    /// Whether repeating a request cannot help, because the pull request, the account or the GitHub CLI is missing. Everything
    /// else, a rate limit included, may pass.
    /// </summary>
    public static bool IsPermanentFailure(string error) => PermanentFailures.Any(text => error.Contains(text, StringComparison.OrdinalIgnoreCase));

    public static bool IsRepository(string value) => RepositoryPattern().IsMatch(value);

    public static bool HasFailed(JsonObject job) => FailedJobConclusions.Contains(Text(job["conclusion"]), StringComparer.Ordinal);

    /// <summary>One shape for check runs and commit statuses. <paramref name="revision"/> says which of the two commits it was reported on.</summary>
    public static JsonObject ToCheck(JsonObject source, string revision, bool isStatus)
    {
        var url = Text(source[isStatus ? "target_url" : "details_url"]);
        var job = JobUrl().Match(url ?? string.Empty);
        var conclusion = Text(source[isStatus ? "state" : "conclusion"]);
        string state;
        if (isStatus ? conclusion == Pending : Text(source["status"]) != "completed") state = Pending;
        else state = PassingConclusions.Contains(conclusion, StringComparer.Ordinal) ? Passed : Failed;
        return new JsonObject
        {
            ["name"] = Text(source[isStatus ? "context" : "name"]),
            ["kind"] = isStatus ? StatusKind : "check_run",
            ["state"] = state,
            ["conclusion"] = conclusion,
            ["revision"] = revision,
            ["app_id"] = Long((source["app"] as JsonObject)?["id"]),
            ["run_id"] = job.Success ? long.Parse(job.Groups["run"].Value, System.Globalization.CultureInfo.InvariantCulture) : null,
            ["job_id"] = job.Success ? long.Parse(job.Groups["job"].Value, System.Globalization.CultureInfo.InvariantCulture) : null,
            ["started_at"] = Text(source["started_at"] ?? source["created_at"]),
            ["completed_at"] = Text(source["completed_at"] ?? source["updated_at"]),
            ["url"] = url,
        };
    }

    /// <summary>
    /// The state of a required check. GitHub looks at the test merge commit when the check was reported there, and at the head
    /// otherwise. When several checks share the name, the least favorable one counts. A commit status does not name its app, so it can
    /// make a requirement of an app fail or wait, but passing alone leaves that requirement <see cref="Unverified"/>.
    /// </summary>
    public static JsonObject ToRequirement(string context, long? appId, IEnumerable<JsonObject> checks)
    {
        var isAnyApp = appId is null or < 0;
        JsonObject[] matches =
        [
            .. checks.Where(check => Text(check["name"]) == context && (isAnyApp || IsStatus(check) || Long(check["app_id"]) == appId))
                .GroupBy(IsStatus)
                .SelectMany(kind => kind.Any(IsOnTestMerge) ? kind.Where(IsOnTestMerge) : kind),
        ];
        var state = new[] { Failed, Pending, Passed }.FirstOrDefault(candidate => matches.Any(check => Text(check["state"]) == candidate)) ?? Missing;
        if (state == Passed && !isAnyApp && matches.All(IsStatus)) state = Unverified;
        return new JsonObject
        {
            ["context"] = context,
            ["app_id"] = appId,
            ["state"] = state,
            ["revision"] = Text(matches.FirstOrDefault(check => Text(check["state"]) == (state == Unverified ? Passed : state))?["revision"]),
        };
    }

    /// <summary>
    /// Why a workflow run is not validation of this pull request, or <see langword="null"/> when it is. A commit alone does not
    /// connect them: a tag, another branch or a second pull request can start runs for the same one, a release among them.
    /// </summary>
    public static string? GetForeignOrigin(JsonObject run, string repository, int number, string? headRef, string? headRepository)
    {
        var branch = Text(run["head_branch"]);
        if (PullRequestRef().Match(branch ?? string.Empty) is { Success: true } reference)
        {
            return reference.Groups["number"].Value == number.ToString(CultureInfo.InvariantCulture) ? null : $"It belongs to pull request #{reference.Groups["number"].Value}.";
        }

        var isSameHead = branch is not null && branch == headRef && headRepository is not null && headRepository.Equals(Text((run["head_repository"] as JsonObject)?["full_name"]), StringComparison.OrdinalIgnoreCase);
        switch (Text(run["event"]))
        {
            case "pull_request":
                var listed = PullRequestsOf(run);
                if (listed.Length > 0)
                {
                    return listed.Any(entry => (Text(entry["url"]) ?? string.Empty).EndsWith($"/repos/{repository}/pulls/{number}", StringComparison.OrdinalIgnoreCase))
                        ? null
                        : $"It belongs to {string.Join(", ", listed.Select(entry => $"pull request #{entry["number"]}"))}.";
                }

                return isSameHead ? null : $"It belongs to a pull request from '{branch}'.";
            case "push":
                return isSameHead ? null : $"It was started by a push to '{branch}'.";
            default:
                return $"It was started by '{Text(run["event"])}', which does not validate a pull request.";
        }
    }

    /// <summary>
    /// Why a run without a named pull request may belong to a sibling with the same head branch. GitHub names none for a pull
    /// request from a fork, and only the base branch would tell them apart.
    /// </summary>
    public static string? GetSharedOrigin(JsonObject run, int[]? sameHead)
    {
        if (Text(run["event"]) != "pull_request" || PullRequestsOf(run).Length > 0 || PullRequestRef().IsMatch(Text(run["head_branch"]) ?? string.Empty)) return null;
        if (sameHead is null) return "GitHub did not say whether another pull request has the same head branch.";
        return sameHead.Length == 0 ? null : $"It may belong to {string.Join(", ", sameHead.Select(number => $"#{number}"))}, with the same head branch.";
    }

    /// <summary>The pull requests that GitHub names for a run. It names none for a pull request from a fork.</summary>
    public static JsonObject[] PullRequestsOf(JsonObject run) => [.. (run["pull_requests"] as JsonArray ?? []).OfType<JsonObject>()];

    /// <summary>
    /// Whether a rerun of <paramref name="name"/> may start <paramref name="other"/> again. GitHub does not return <c>needs</c>, but a
    /// job that ever started before the other one ended does not depend on it. Without such proof it may.
    /// </summary>
    public static bool MayDependOn(JsonObject[] history, string other, string name) => !history
        .Where(job => Text(job["conclusion"]) != "skipped")
        .GroupBy(job => (Long(job["run_id"]), Int(job["run_attempt"])))
        .Any(attempt => attempt.Where(job => Text(job["name"]) == other).Any(candidate => attempt.Where(job => Text(job["name"]) == name).Any(job =>
            Text(candidate["started_at"]) is { } started && Text(job["completed_at"]) is { } ended && string.CompareOrdinal(started, ended) < 0)));

    /// <summary>
    /// The attempts in which a job really ran and failed for one commit, whatever the cause and whoever started them. GitHub lists
    /// a job again, with a new id, in each later attempt that did not rerun it, so an execution is told by when it started. Jobs
    /// that share a name within one attempt count once.
    /// </summary>
    public static JsonObject[] FailedExecutions(IEnumerable<JsonObject> jobs, string name) =>
    [
        .. jobs.Where(job => Text(job["name"]) == name && HasFailed(job))
            .OrderBy(job => Int(job["run_attempt"]))
            .DistinctBy(job => (Long(job["run_id"]), Text(job["started_at"]) ?? Long(job["id"])?.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .DistinctBy(job => (Long(job["run_id"]), Int(job["run_attempt"])))
            .OrderBy(job => Text(job["started_at"]), StringComparer.Ordinal),
    ];

    /// <summary>Where a failed job ended. After a timeout that is the step that was cut off, which need not be the one that used the time.</summary>
    public static string? EndedIn(JsonObject job) => Text((job["steps"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(HasFailed)?["name"]);

    public static JsonObject[] Comments(JsonObject thread) => [.. (thread["comments"]?["nodes"] as JsonArray ?? []).OfType<JsonObject>()];

    /// <summary>
    /// Whether only automation took part. Every account that GitHub does not mark as a bot counts as a person, also a deleted
    /// one, and so does a thread whose comments were not all read.
    /// </summary>
    public static bool IsAutomated(JsonObject thread, string? viewer)
    {
        var comments = Comments(thread);
        return comments.Length > 0
            && comments.Length == Int(thread["comments"]?["totalCount"])
            && IsBot(comments[0])
            && comments.All(comment => IsBot(comment) || IsAgentReply(comment, viewer));
    }

    public static bool IsAgentReply(JsonObject comment, string? viewer) =>
        !string.IsNullOrEmpty(viewer)
        && Text(comment["author"]?["login"]) == viewer
        && ReplyEnd().IsMatch(Text(comment["body"]) ?? string.Empty);

    public static string CreateReplyMarker(string head) => $"<!-- git-remote-deliver {head} -->";

    /// <summary>Whether an agent wrote the reply for this head commit. An answer about an earlier commit does not answer for this one.</summary>
    public static bool IsReplyFor(JsonObject comment, string head) => (Text(comment["body"]) ?? string.Empty).TrimEnd().EndsWith(CreateReplyMarker(head), StringComparison.OrdinalIgnoreCase);

    /// <summary>GitHub returns this id as text, because it does not fit the integer of GraphQL.</summary>
    public static long? CommentId(JsonObject comment) => long.TryParse(Text(comment["fullDatabaseId"]), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : Long(comment["fullDatabaseId"]);

    /// <summary>Changes with every new, removed or edited comment. The id of the last comment alone does not show an edit.</summary>
    public static string GetVersion(IEnumerable<JsonObject> comments) => Hash(comments.Select(comment => $"{CommentId(comment)}\n{Text(comment["body"])}"));

    public static string Hash(IEnumerable<string> parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', parts))))[..16];

    private static bool IsStatus(JsonObject check) => Text(check["kind"]) == StatusKind;

    private static bool IsOnTestMerge(JsonObject check) => Text(check["revision"]) == "test_merge";

    private static bool IsBot(JsonObject comment) => Text(comment["author"]?["__typename"]) == "Bot";

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]*/(?!\.{1,2}\z)[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"/actions/runs/(?<run>\d{1,18})/job/(?<job>\d{1,18})", RegexOptions.CultureInvariant)]
    private static partial Regex JobUrl();

    [GeneratedRegex(@"\Arefs/pull/(?<number>\d+)/(head|merge)\z", RegexOptions.CultureInvariant)]
    private static partial Regex PullRequestRef();

    [GeneratedRegex(@"<!-- git-remote-deliver( [0-9a-fA-F]{40,64})? -->\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReplyEnd();
}
