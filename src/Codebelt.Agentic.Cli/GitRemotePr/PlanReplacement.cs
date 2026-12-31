using System.Text.Json.Nodes;
using static Codebelt.Agentic.Cli.GitRemotePr.PullRequestRules;

namespace Codebelt.Agentic.Cli.GitRemotePr;

/// <summary>
/// Lets a new plan take the place of one whose execution failed. A failed plan is never executed again, but the publication that it
/// was for may still be authorized. The replacement therefore has to be that same publication, planned from fresh evidence.
/// </summary>
internal static class PlanReplacement
{
    public const string ReplacesField = "replaces";
    public const string AttemptField = "attempt";

    /// <summary>The first plan and two replacements. What still fails then has a cause that another plan does not remove.</summary>
    public const int AttemptLimit = 3;

    /// <summary>What the caller was authorized to publish, and where.</summary>
    private static readonly string[] IntentFields =
    [
        PullRequestFields.Repository, PullRequestFields.Base, PullRequestFields.HeadRepository, PullRequestFields.Head, PullRequestFields.Edit, PullRequestFields.Template,
        PullRequestFields.Draft, PullRequestFields.Assignee, "existing_pr_number", "body_hash",
    ];

    /// <summary>Adds the replaced plan to <paramref name="plan"/>, or refuses when the two are not the same publication.</summary>
    /// <param name="failed">The plan whose execution failed, with the evidence it was made from.</param>
    /// <param name="hasFailed">Whether that execution left its invalidation marker.</param>
    /// <param name="changesBody">Whether <paramref name="plan"/> writes another description than the pull request has.</param>
    public static void Apply(JsonObject plan, JsonObject evidence, JsonObject failed, JsonObject failedEvidence, bool hasFailed, bool changesBody = false)
    {
        var id = Text(failed["approval_id"]);
        if (GetApprovalId(failed) != id) throw new InvalidOperationException("The plan to replace was changed after its preview. Nothing was planned.");
        if (!hasFailed) throw new InvalidOperationException($"Plan {id} has not failed, so it needs no replacement. Execute it, or plan again without --replaces for another publication.");
        var attempt = (failed[AttemptField]?.GetValue<int>() ?? 1) + 1;
        if (attempt > AttemptLimit) throw new InvalidOperationException($"This publication already failed {AttemptLimit} times, so another plan would only repeat it. Report the reasons in each approval-invalidated.json, and what removes them.");

        var changes = IntentFields.Where(name => !SameJson(failed[name], plan[name])).Select(name => $"- {name}: {Canonical(failed[name])} -> {Canonical(plan[name])}").ToList();
        // Another title is a difference only where this publication writes it.
        var writesTitle = plan["existing_pr_number"] is null || Names(plan[PullRequestFields.Edit]).Contains(EditTitle);
        if (writesTitle && !SameJson(failed[PullRequestFields.Title], plan[PullRequestFields.Title])) changes.Add($"- {PullRequestFields.Title}: {Canonical(failed[PullRequestFields.Title])} -> {Canonical(plan[PullRequestFields.Title])}");
        // The failed plan may have written the field already. Any other new value is an edit that this publication would overwrite.
        AddOverwrite(PullRequestFields.Title, writesTitle && Text(evidence[PullRequestFields.ExistingPr]?[PullRequestFields.Title]) != Text(plan[PullRequestFields.Title]));
        AddOverwrite(PullRequestFields.Body, changesBody);
        var head = Text(evidence[PullRequestFields.HeadSha]);
        if (Text(failedEvidence[PullRequestFields.HeadSha]) != head) changes.Add($"- {PullRequestFields.HeadSha}: {Text(failedEvidence[PullRequestFields.HeadSha])} -> {head}");
        // The push of the failed plan may have arrived. Any other movement of the branch is somebody else's work.
        var remote = Text(evidence[PullRequestFields.RemoteSha]);
        var hasArrived = remote == head;
        if (!hasArrived && Text(failedEvidence[PullRequestFields.RemoteSha]) != remote) changes.Add($"- {PullRequestFields.RemoteSha}: {Text(failedEvidence[PullRequestFields.RemoteSha])} -> {remote}");
        if (!hasArrived && Flag(failed[PullRequestFields.PushRequired]) != Flag(plan[PullRequestFields.PushRequired])) changes.Add($"- {PullRequestFields.PushRequired}: {Canonical(failed[PullRequestFields.PushRequired])} -> {Canonical(plan[PullRequestFields.PushRequired])}");
        if (changes.Count > 0)
        {
            throw new InvalidOperationException($"This is not the publication that plan {id} was for, so it cannot replace that plan. Nothing was planned.\n{string.Join('\n', changes)}\n"
                + "Somebody else may have moved the branch or edited the pull request. If your own authorized work changed instead, plan it as a new publication without --replaces.");
        }

        plan[ReplacesField] = id;
        plan[AttemptField] = attempt;

        void AddOverwrite(string field, bool writes)
        {
            var (before, now) = (failedEvidence[PullRequestFields.ExistingPr]?[field], evidence[PullRequestFields.ExistingPr]?[field]);
            if (writes && failedEvidence[PullRequestFields.ExistingPr] is not null && !SameJson(before, now)) changes.Add($"- existing_pr.{field}: {Canonical(before)} -> {Canonical(now)}");
        }
    }
}
