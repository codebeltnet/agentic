using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.GitRemoteProtect.ProtectRules;

namespace Codebelt.Agentic.Cli.GitRemoteDeliver;

/// <summary>What the GitHub answers mean, without judging them. Nothing here starts a process or touches the network.</summary>
internal static partial class DeliverRules
{
    /// <summary>
    /// Ends every reply that <c>reply</c> posts. An agent replies with the account of the person it works for, so only this
    /// tells its own replies from that person's.
    /// </summary>
    public const string ReplyMarker = "<!-- git-remote-deliver -->";

    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Pending = "pending";
    public const string Missing = "missing";

    private static readonly string[] PassingConclusions = ["success", "neutral", "skipped"];

    /// <summary>A job that ran into <c>timeout-minutes</c> ends as <c>cancelled</c>, so that is a failure here too.</summary>
    private static readonly string[] FailedJobConclusions = ["failure", "timed_out", "cancelled"];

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
    /// otherwise. When several checks share the name, the least favorable one counts.
    /// </summary>
    public static JsonObject ToRequirement(string context, long? appId, IEnumerable<JsonObject> checks)
    {
        var matches = checks.Where(check => Text(check["name"]) == context && (appId is null or < 0 || Long(check["app_id"]) == appId)).ToArray();
        var merged = matches.Where(check => Text(check["revision"]) == "test_merge").ToArray();
        if (merged.Length > 0) matches = merged;
        var state = new[] { Failed, Pending, Passed }.FirstOrDefault(candidate => matches.Any(check => Text(check["state"]) == candidate)) ?? Missing;
        return new JsonObject
        {
            ["context"] = context,
            ["app_id"] = appId,
            ["state"] = state,
            ["revision"] = matches.Length == 0 ? null : Text(matches[0]["revision"]),
        };
    }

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
        && (Text(comment["body"]) ?? string.Empty).TrimEnd().EndsWith(ReplyMarker, StringComparison.Ordinal);

    private static bool IsBot(JsonObject comment) => Text(comment["author"]?["__typename"]) == "Bot";

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]*/(?!\.{1,2}\z)[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"/actions/runs/(?<run>\d{1,18})/job/(?<job>\d{1,18})", RegexOptions.CultureInvariant)]
    private static partial Regex JobUrl();
}
