using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr planning and approval: the preview binds the body and themes, only the exact ID executes, and drift ends an approval.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrApprovalTest : Test
{
    public GitRemotePrApprovalTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Planning_ShouldBindTheBodyThemesAndPreview()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.AddGuideAsync();
        var prepared = await f.PrepareAsync("plan", file => file == "guide.md" ? "Documentation" : "Behavior");
        const string body = "This pull request changes behavior and review guidance.\n\n**BEHAVIOR:**\n\n- Updates the feature.\n\n**documentation:**\n\n- Adds review guidance.";
        File.WriteAllText(prepared.File("body.md"), body);
        var plan = (await f.PlanAsync(prepared)).Json;
        Assert.True(plan.Flag("push_required") && plan.Text("metadata_write") == "CREATE" && plan.Flag("assignment_write"), "plan declares every write");
        var id = plan.Text("approval_id")!;
        var preview = File.ReadAllText(prepared.File("preview.md"));
        Assert.True(Regex.IsMatch(id, "^APR-[0-9A-F]{12}$"), "readable approval ID");
        Assert.True(plan.Text("preview_hash") == PullRequestRules.HashFile(prepared.File("preview.md")), "plan binds the preview file");
        Assert.True(preview.Contains($"Approval ID: {id}") && preview.EndsWith($"To approve this exact preview, reply: approve {id}"), "preview shows the ID and the phrase");
        Assert.True(preview.Contains("\n" + body + "\n\nTo approve this exact preview"), "preview holds the complete body");
        Assert.True(new[] { GitRemotePrFixture.Title, $"main <- acme/widget:{GitRemotePrFixture.Branch}", "State: ready", "Normal push", "Assign reviewer" }.All(preview.Contains), "preview shows title, comparison, state and writes");
        var draft = await f.RunAsync("plan", "-EvidenceFile", prepared.File("evidence.json"), "-BodyFile", prepared.File("body.md"), "-Title", GitRemotePrFixture.Title, "-Draft");
        Assert.True(draft.Json.Flag("draft") && File.ReadAllText(prepared.File("preview.md")).Contains("State: draft"), "an explicit draft is planned");

        async Task Rejected(string reason, params string[] texts)
        {
            var result = await f.PlanAsync(prepared, allowFailure: true);
            Assert.True(result.Code != 0 && texts.All(result.Stdout.Contains) && texts.All(result.Stderr.Contains), $"{reason}: {result.Stdout}");
            Assert.True(!File.Exists(prepared.File("plan.json")) && !File.Exists(prepared.File("preview.md")), $"{reason} leaves no stale plan or preview");
        }

        File.WriteAllText(prepared.File("body.md"), body.Replace("- Updates the feature.", "Updates the feature."));
        await Rejected("malformed body", "PR body structure:");
        File.WriteAllText(prepared.File("body.md"), "See diffhunk://#x");
        await Rejected("diffhunk", "diffhunk");
        File.WriteAllText(prepared.File("body.md"), body);
        await f.PlanAsync(prepared);
        var valid = File.ReadAllText(prepared.File("evidence.json"));
        prepared.SetThemes(file => file == "guide.md" ? "Missing documentation" : "Missing behavior");
        await Rejected("missing themes", "Missing theme 'Missing behavior'", "Missing theme 'Missing documentation'", "case-insensitive");
        prepared.SetThemes(file => file == "guide.md" ? "Missing documentation" : " ");
        await Rejected("unassigned theme", "Unassigned paths:", "Missing documentation");
        File.WriteAllText(prepared.File("evidence.json"), valid);
        await f.PlanAsync(prepared);
        Assert.True(f.Writes.Length == 0, "planning writes nothing to GitHub");
    }

    [Fact]
    public async Task ApprovalIdentity_ShouldRequireTheExactApprovalId()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.AddGuideAsync();
        var prepared = await f.PrepareAsync("identity");
        var planText = await f.PlanFileAsync(prepared);
        var plan = prepared.File("plan.json");
        foreach (var (text, arguments) in new (string, string[])[] { ("approval ID is required", []), ("-ApprovalId", ["-Approved"]), ("does not match", ["-ApprovalId", "APR-000000000000"]), ("approval ID is required", ["-ApprovalId", ""]) })
        {
            var result = await f.RunAsync(["execute", "-PlanFile", plan, .. arguments]);
            Assert.True(result.Code != 0 && result.Stdout.Contains(text), $"'{string.Join(' ', arguments)}' is not an approval: {result.Stdout}");
        }
        Assert.True(f.Writes.Length == 0 && await f.RemoteShaAsync() == "" && !File.Exists(prepared.File("approval-invalidated.json")), "a wrong ID writes nothing and does not end the approval");
        var id = JsonNode.Parse(planText)!.AsObject().Text("approval_id")!;
        var executed = await f.ExecuteAsync(prepared, id);
        Assert.True(executed.Code == 0 && executed.Json.Text("assignee") == "reviewer", $"the exact ID executes: {executed.Stdout}");
        Assert.True(f.Writes.SequenceEqual(["create", "assign"]), "only create and assign are written");
        Assert.True(await f.RemoteShaAsync() == await f.GitAsync("rev-parse", "HEAD"), "the remote has the approved HEAD");
    }

    [Fact]
    public async Task Drift_ShouldEndTheApprovalWhileAnExplicitRefreshStartsANewOne()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        for (var index = 2; index <= 5; index++)
        {
            f.Write($"approval-{index}.txt", "A");
            if (index == 5) foreach (var extra in Enumerable.Range(6, 4)) f.Write($"approval-{extra}.txt", "A");
            await f.CommitAsync($"Prepare approval A {index}");
        }
        var a = await f.PrepareAsync("approval-a");
        var idA = JsonNode.Parse(await f.PlanFileAsync(a))!.AsObject().Text("approval_id")!;
        Assert.True(a.Evidence["commit_count"]!.GetValue<int>() == 5 && a.Evidence["changed_file_count"]!.GetValue<int>() == 9, "scenario A is 5 commits and 9 files");
        var same = await f.PrepareAsync("approval-same");
        var samePlan = JsonNode.Parse(await f.PlanFileAsync(same))!.AsObject();
        Assert.True(PullRequestRules.HashFile(same.File("evidence.json")) == PullRequestRules.HashFile(a.File("evidence.json")) && samePlan.Text("approval_id") != idA, "identical content in a new workspace gets a new ID");
        string[] names = ["evidence.json", "body.md", "plan.json", "preview.md"];
        var hashes = names.ToDictionary(name => name, name => PullRequestRules.HashFile(a.File(name)));
        void Unchanged(string reason) => Assert.True(names.All(name => PullRequestRules.HashFile(a.File(name)) == hashes[name]), $"{reason} leaves workspace A unchanged");

        foreach (var index in Enumerable.Range(10, 57)) f.Write($"approval-{index}.txt", "B");
        await f.CommitAsync("Change to approval B");
        foreach (var index in Enumerable.Range(1, 31)) await f.GitAsync("commit", "-q", "--allow-empty", "-m", $"Additional B commit {index}");
        var plans = Directory.GetFiles(f.Root, "plan.json", SearchOption.AllDirectories).Length;
        var failed = await f.ExecuteAsync(a, idA);
        Assert.True(failed.Code != 0 && new[] { "Approved snapshot:", "- Commits: 5", "- Changed files: 9", "Current snapshot:", "- Commits: 37", "- Changed files: 66", "No remote writes were performed." }.All(failed.Stdout.Contains), $"drift shows both snapshots: {failed.Stdout}");
        Assert.True(f.Writes.Length == 0 && await f.RemoteShaAsync() == "", "drift writes nothing");
        Assert.True(Directory.GetFiles(f.Root, "plan.json", SearchOption.AllDirectories).Length == plans, "drift creates no second plan");
        Unchanged("drift");
        var retry = await f.ExecuteAsync(a, idA);
        Assert.True(retry.Code != 0 && retry.Stdout.Contains("already invalidated"), "an ended approval cannot be retried");
        var replan = await f.PlanAsync(a, allowFailure: true);
        Assert.True(replan.Code != 0 && replan.Stdout.Contains("new scratch workspace"), "an ended workspace cannot be planned again");
        Unchanged("rejected replanning");

        var b = await f.PrepareAsync("approval-b");
        var idB = JsonNode.Parse(await f.PlanFileAsync(b))!.AsObject().Text("approval_id")!;
        Assert.True(idB != idA && b.Evidence["commit_count"]!.GetValue<int>() == 37 && b.Evidence["changed_file_count"]!.GetValue<int>() == 66, "an explicit refresh gets its own ID");
        var crossed = await f.ExecuteAsync(b, idA);
        Assert.True(crossed.Code != 0 && crossed.Stdout.Contains("does not match") && f.Writes.Length == 0, "approval A cannot execute plan B");
        var executed = await f.ExecuteAsync(b, idB);
        Assert.True(executed.Code == 0, $"approval B executes plan B: {executed.Stdout}");
        Unchanged("refresh");
    }
}
