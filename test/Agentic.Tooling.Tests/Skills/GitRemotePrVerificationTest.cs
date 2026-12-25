using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr write safety: a tampered plan never writes, and a failed post-write verification reports the partial state.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrVerificationTest : Test
{
    public GitRemotePrVerificationTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Tampering_ShouldNeverWrite()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.AddGuideAsync();
        var prepared = await f.PrepareAsync("tamper");
        var planText = await f.PlanFileAsync(prepared);
        var id = JsonNode.Parse(planText)!.AsObject().Text("approval_id")!;
        string[] names = ["evidence.json", "body.md", "plan.json", "preview.md"];
        var original = names.ToDictionary(name => name, name => File.ReadAllBytes(prepared.File(name)));
        var remote = await f.RemoteShaAsync();

        async Task Attack(string reason, string diagnostic, Action<JsonObject> change)
        {
            var plan = JsonNode.Parse(planText)!.AsObject();
            change(plan);
            var altered = plan.ToJsonString();
            if (altered != JsonNode.Parse(planText)!.ToJsonString()) File.WriteAllText(prepared.File("plan.json"), altered);
            var before = File.ReadAllBytes(prepared.File("plan.json"));
            var result = await f.ExecuteAsync(prepared, id);
            Assert.True(result.Code != 0 && result.Stdout.Contains(diagnostic) && result.Stdout.Contains("No remote writes were performed."), $"{reason}: {result.Stdout}");
            Assert.True(f.Writes.Length == 0 && await f.RemoteShaAsync() == remote, $"{reason} writes nothing");
            Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(prepared.File("plan.json"))), $"{reason} leaves the plan alone");
            Assert.True(File.Exists(prepared.File("approval-invalidated.json")), $"{reason} ends the approval");
            foreach (var name in names) File.WriteAllBytes(prepared.File(name), original[name]);
            File.Delete(prepared.File("approval-invalidated.json"));
        }

        void TamperPreview(JsonObject plan, bool both)
        {
            var text = File.ReadAllText(prepared.File("preview.md")).Replace("- Updates the committed changes.", "- Submits a different feature.");
            File.WriteAllText(prepared.File("preview.md"), text);
            plan["preview_hash"] = PullRequestRules.HashFile(prepared.File("preview.md"));
            if (both) plan["review_hash"] = PullRequestRules.Hash(PullRequestRules.Utf8.GetBytes(PullRequestRules.SetApprovalSlots(text, id, PullRequestRules.ApprovalPlaceholder)));
        }

        await Attack("preview and its hash", "normalized review hash changed", plan => TamperPreview(plan, both: false));
        await Attack("review hash", "normalized review hash changed", plan => plan["review_hash"] = new string('0', 64));
        await Attack("preview and both hashes", "write intent changed", plan => TamperPreview(plan, both: true));
        (string Name, JsonNode? Value)[] fields =
        [
            ("title", "Unexpected retitle after approval"), ("edit", new JsonArray("title")), ("template", "other.md"), ("draft", true), ("snapshot_key", "changed"), ("push_required", false), ("set_upstream_required", false),
            ("metadata_write", "NONE"), ("assignment_write", false), ("repository", "other/repo"), ("base", "other"), ("head", "other"), ("head_repository", "other/fork"),
            ("assignee", "other"), ("existing_pr_number", 99), ("existing_pr_url", "https://github.com/acme/widget/pull/99"), ("action", "UPDATE"), ("evidence_hash", "changed"), ("body_hash", "changed"),
        ];
        foreach (var (name, value) in fields) await Attack(name, "write intent changed after the preview", plan => plan[name] = value);
        await Attack("body bytes", "changed after the preview", _ => File.AppendAllText(prepared.File("body.md"), "\nAltered after preview."));
        await Attack("evidence bytes", "body or evidence changed", _ => File.AppendAllText(prepared.File("evidence.json"), " "));
        await Attack("preview bytes", "preview changed after planning", _ => File.AppendAllText(prepared.File("preview.md"), "\nTampered preview."));
        var accepted = await f.ExecuteAsync(prepared, id);
        Assert.True(accepted.Code == 0 && accepted.Json.Text("result") == "created", $"the untouched plan still executes: {accepted.Stdout}");
    }

    [Theory]
    [InlineData("bad-files", "GitHub lists 0 files")]
    [InlineData("bad-path", "changed path")]
    [InlineData("bad-status", "status differs")]
    [InlineData("bad-rename", "rename source differs")]
    [InlineData(null, null)]
    public async Task Verification_ShouldCompareThePublishedFilesAfterAnEditThatLeavesLocalCommitsOut(string? marker, string? error)
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.GitAsync("mv", "a.txt", "renamed.txt");
        f.Write("renamed.txt", "base");
        f.Write("added.txt", "an addition that resembles nothing else");
        await f.CommitAsync("Rename and add");
        await f.PlanAndExecuteAsync(await f.PrepareAsync("create"));
        await f.AddGuideAsync();
        var prepared = await f.PrepareAsync("title");
        if (marker is not null) f.Mark(marker);

        var result = await f.PlanAndExecuteAsync(prepared, allowFailure: true, edit: "title", title: "Retitled on request");

        Assert.Equal(["create", "assign", "edit-title"], f.Writes);
        if (error is null) Assert.True(result.Code == 0, result.Stdout);
        else Assert.True(result.Code == 1 && result.Stdout.Contains(error) && result.Stdout.Contains("/pull/7") && result.Stdout.Contains("Remote writes may have occurred"), result.Stdout);
    }

    [Fact]
    public async Task Verification_ShouldReportPartialStateAfterAFailedWrite()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.AddGuideAsync();
        await f.PlanAndExecuteAsync(await f.PrepareAsync("create"));
        foreach (var (marker, text) in new[] { ("bad-files", "GitHub lists"), ("bad-body", "persisted title or complete body"), ("bad-base", "Post-write verification"), ("bad-head", "Post-write verification"), ("bad-sha", "Post-write verification") })
        {
            var prepared = await f.PrepareAsync(marker);
            f.Mark(marker);
            var result = await f.PlanAndExecuteAsync(prepared, allowFailure: true, edit: marker == "bad-body" ? "full-description" : null);
            Assert.True(result.Code != 0 && result.Stdout.Contains(text) && result.Stdout.Contains("/pull/7"), $"{marker} fails with the PR URL: {result.Stdout}");
            f.Unmark(marker);
        }

        var pr = f.PullRequest;
        pr["assignees"] = new JsonArray();
        f.PullRequest = pr;
        var assign = await f.PrepareAsync("assign");
        f.Mark("reject-assignee");
        var rejected = await f.PlanAndExecuteAsync(assign, allowFailure: true, edit: "assignee");
        Assert.True(rejected.Code != 0 && rejected.Stdout.Contains("assignment rejected") && rejected.Stdout.Contains("/pull/7"), "a failed assignment shows the partial PR URL");
        Assert.True(rejected.Stdout.Contains("Remote writes may have occurred; see the partial-state diagnostic."), "a failure after a write says so");
        Assert.True(File.Exists(assign.File("approval-invalidated.json")), "a failure after a write ends the approval");
        f.Unmark("reject-assignee");
        var retry = await f.PlanAndExecuteAsync(await f.PrepareAsync("retry"), edit: "assignee");
        Assert.True(retry.Json.Text("result") == "updated" && f.PullRequest["assignees"]!.AsArray().Count == 1, "a new transaction completes the assignment");
    }
}
