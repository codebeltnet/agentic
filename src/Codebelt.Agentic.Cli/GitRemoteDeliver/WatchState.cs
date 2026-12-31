using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.GitRemoteProtect.ProtectRules;

namespace Codebelt.Agentic.Cli.GitRemoteDeliver;

/// <summary>
/// What a caller has already seen of a pull request, as the short text that <c>inspect</c> returns and <c>watch --since</c> takes.
/// It travels with the caller, so nothing is stored, and what happens between an inspection and a watch is still news to the watch.
/// </summary>
/// <param name="Review">Changes with every finding, review and remark of a person, but not with the agent's own replies or a resolution.</param>
/// <param name="Notes">Changes with the comments of bots, such as the summaries and coverage reports that they keep editing.</param>
/// <param name="Open">The review threads that were unresolved. One that is not among them and is open now was added or reopened.</param>
/// <param name="Problems">The failures and the merge conflict that were seen.</param>
internal sealed partial record WatchState(string Review, string Notes, string[] Open, string[] Problems)
{
    public static WatchState Create(JsonObject inspection, JsonObject[] threads, JsonObject[] reviews, JsonObject[] comments, string? viewer)
    {
        // An agent and the person it works for can share one account, but the commands of a delivery write no such comment.
        static bool IsNote(JsonObject comment) => Text(comment["user"]?["type"]) == "Bot";
        static string Describe(JsonObject remark) => $"{Long(remark["id"])} {Text(remark["state"])} {Text(remark["body"])}";
        return new(
            DeliverRules.Hash(
            [
                .. threads.Select(thread => $"{Text(thread["id"])} {DeliverRules.GetVersion(DeliverRules.Comments(thread).Where(comment => !DeliverRules.IsAgentReply(comment, viewer)))} {CountUnread(thread)}"),
                // GitHub wraps every reply to a thread in an empty review. The reply itself is part of the thread.
                .. reviews.Where(review => Text(review["state"]) != "COMMENTED" || !string.IsNullOrWhiteSpace(Text(review["body"]))).Select(Describe),
                .. comments.Where(comment => !IsNote(comment)).Select(Describe),
            ]),
            DeliverRules.Hash(comments.Where(IsNote).Select(Describe)),
            [.. threads.Where(thread => !Flag(thread["isResolved"])).Select(thread => $"t{DeliverRules.Hash([Text(thread["id"])!])[..8]}")],
            [.. GetProblems(inspection).Select(problem => problem.Id)]);

        // The text of comments beyond the first page is unknown, but their number still tells of a new one.
        static int? CountUnread(JsonObject thread) => Int(thread["comments"]?["totalCount"]) is { } total && total > DeliverRules.Comments(thread).Length ? total : null;
    }

    public static WatchState Parse(string text)
    {
        if (!Pattern().IsMatch(text)) throw new FormatException("--since must be the watch_state that inspect or an earlier watch returned.");
        var parts = text.Split('.');
        return new(parts[0], parts[1], [.. parts[2..].Where(IsThread)], [.. parts[2..].Where(part => !IsThread(part))]);

        static bool IsThread(string part) => part.StartsWith('t');
    }

    /// <summary>What needs somebody to act, whether it is new or not. An id stays the same until the check runs again.</summary>
    public static WatchProblem[] GetProblems(JsonObject inspection)
    {
        var problems = new List<WatchProblem>();
        if (OptionalFlag(inspection["pull_request"]?["mergeable"]) == false) problems.Add(new("merge-conflict", WatchOutcome.MergeConflict, "The pull request has a merge conflict."));
        foreach (var check in Items(inspection["checks"]?["not_passed"]).Where(check => Text(check["state"]) == DeliverRules.Failed))
        {
            problems.Add(new(Identify(check, "name", "revision", "job_id", "url", "completed_at"), WatchOutcome.CheckFailed, $"Check '{Text(check["name"])}' ended as {Text(check["conclusion"])}."));
        }

        // A run can end before it has a check, by a startup failure or a cancellation. The checks alone would look as if it had never started.
        var reported = Items(inspection["checks"]?["not_passed"]).Where(check => Text(check["state"]) == DeliverRules.Failed).Select(check => Long(check["run_id"])).OfType<long>().ToHashSet();
        foreach (var run in OwnRuns(inspection).Where(run => Text(run["status"]) == "completed" && !Flag(run["superseded"]) && !reported.Contains(Long(run["id"]) ?? 0)))
        {
            problems.Add(new(Identify(run, "id", "attempt"), WatchOutcome.CheckFailed, $"Workflow run '{Text(run["name"])}' ended as {Text(run["conclusion"])}."));
        }

        return [.. problems.DistinctBy(problem => problem.Id)];

        static string Identify(JsonObject source, params string[] names) => DeliverRules.Hash(names.Select(name => source[name]?.ToJsonString() ?? string.Empty))[..8];
    }

    /// <summary>What has to end or start before validation of this commit is complete. Few checks right after a push are not the whole validation.</summary>
    public static string[] GetPending(JsonObject inspection)
    {
        var pending = Items(inspection["checks"]?["not_passed"]).Where(check => Text(check["state"]) == DeliverRules.Pending).Select(check => $"check '{Text(check["name"])}'")
            .Concat(OwnRuns(inspection).Where(run => Text(run["status"]) != "completed").Select(run => $"workflow run '{Text(run["name"])}' ({Text(run["status"])})"))
            .Concat(Items(inspection["required_checks"]).Where(check => Text(check["state"]) == DeliverRules.Missing).Select(check => $"required check '{Text(check["context"])}', which has not started"));
        if (Int(inspection["checks"]?["total"]) is null or 0) pending = pending.Append("a first check of this commit");
        if (OptionalFlag(inspection["pull_request"]?["mergeable"]) is null) pending = pending.Append("GitHub to compute whether the pull request can be merged");
        return [.. pending.Distinct(StringComparer.Ordinal)];
    }

    public override string ToString() => string.Join('.', [Review, Notes, .. Open, .. Problems]);

    private static IEnumerable<JsonObject> OwnRuns(JsonObject inspection) => Items(inspection["workflow_runs"]?["not_succeeded"]).Where(run => run["not_this_pull_request"] is null);

    private static IEnumerable<JsonObject> Items(JsonNode? list) => (list as JsonArray ?? []).OfType<JsonObject>();

    [GeneratedRegex(@"\A[0-9a-f]{16}\.[0-9a-f]{16}(\.t[0-9a-f]{8})*(\.([0-9a-f]{8}|merge-conflict))*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

internal sealed record WatchProblem(string Id, string Outcome, string Text);

/// <summary>Why a watch ended.</summary>
internal static class WatchOutcome
{
    /// <summary>Every check ended and none failed. That is no statement about findings or readiness.</summary>
    public const string Completed = "completed";
    public const string CheckFailed = "check_failed";
    public const string MergeConflict = "merge_conflict";
    public const string ReviewChanged = "review_changed";
    public const string HeadChanged = "head_changed";
    public const string Closed = "closed";
    public const string DeadlineReached = "deadline_reached";
    public const string ObservationFailed = "observation_failed";
    public const string Cancelled = "cancelled";
}
