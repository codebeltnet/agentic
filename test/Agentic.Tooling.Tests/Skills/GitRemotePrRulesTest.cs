using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>The deterministic git-remote-pr rules, in-process: titles, repositories, body shape, approval slots and canonical intent.</summary>
public class GitRemotePrRulesTest : Test
{
    public GitRemotePrRulesTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData(null, true, false, false, "already open and keeps its title")]
    [InlineData(null, false, true, false, "already open and keeps its description")]
    [InlineData(null, false, false, true, "already open and keeps its description")]
    [InlineData("title", true, true, false, "already open and keeps its description")]
    [InlineData("description", true, false, true, "already open and keeps its title")]
    [InlineData("description", false, true, false, "needs --changes-file")]
    [InlineData("description", false, true, true, "--body-file needs --edit full-description")]
    [InlineData("full-description", false, true, true, "--changes-file needs --edit description")]
    [InlineData("title", false, false, false, "needs --title")]
    [InlineData("full-description", false, false, false, "needs --body-file")]
    [InlineData("description,full-description", false, true, false, "not both")]
    [InlineData("labels", false, false, false, "Unknown --edit field")]
    [InlineData("", false, false, false, "names no field")]
    public void Edits_ShouldRejectContentForAFieldThatIsNotAuthorized(string? edit, bool title, bool body, bool changes, string reason)
    {
        var existing = new JsonObject { ["url"] = "https://github.com/acme/widget/pull/7" };
        Assert.Contains(reason, Assert.Throws<InvalidOperationException>(() => PullRequestRules.GetEdits(existing, edit, title, body, changes)).Message);
    }

    [Theory]
    [InlineData("title", "title")]
    [InlineData("description", "body")]
    [InlineData("full-description", "body")]
    [InlineData("assignee", "assignees")]
    [InlineData(null, null)]
    public void SnapshotKey_ShouldCoverOnlyTheEditedFields(string? edit, string? edited)
    {
        string[] edits = edit is null ? [] : [edit];
        JsonObject Evidence(string? changed)
        {
            var pr = new JsonObject { ["number"] = 7, ["title"] = "Title", ["body"] = "Body", ["assignees"] = new JsonArray("someone") };
            if (changed is not null) pr[changed] = changed == "assignees" ? new JsonArray("colleague") : "Reworded";
            return new JsonObject { ["existing_pr"] = pr };
        }

        var approved = PullRequestRules.GetSnapshotKey(Evidence(null), edits);
        foreach (var field in new[] { "title", "body", "assignees" })
        {
            Assert.Equal(field == edited, approved != PullRequestRules.GetSnapshotKey(Evidence(field), edits));
        }
    }

    [Fact]
    public void Rules_ShouldDeriveTitlesShapeBodiesAndBindApprovalIntent()
    {
        foreach (var (branch, title) in new[] { ("v0.10.2/service-update", "V0.10.2/service update"), ("v12.0.2/chore-work", "V12.0.2/chore work"), ("v0.10.0/dotnet-nuget-update", "V0.10.0/dotnet nuget update"), ("v1.0.0/add_CLIContext", "V1.0.0/add CLIContext") })
        {
            Assert.True(PullRequestRules.GetTitle(branch) == title, $"title for {branch}");
        }

        foreach (var (url, repository) in new[] { ("https://github.com/acme/widget.git", "acme/widget"), ("ssh://git@github.com/acme/widget", "acme/widget"), ("git@github.com:acme/widget.git", "acme/widget"), ("https://example.com/acme/widget.git", null) })
        {
            Assert.True(PullRequestRules.GetGitHubRepository(url) == repository, $"repository for {url}");
        }

        const string valid = "This pull request improves review preparation. It preserves approval boundaries.\n\n**Workflow safety:**\n\n- Adds a reviewable plan.\n\n**Documentation:**\n\n- Clarifies approval.";
        const string bullet = "- Adds a reviewable plan.";
        const string heading = "**Workflow safety:**";
        string[] accepted =
        [
            valid,
            valid.Replace("\n", "\r\n"),
            "\nThis pull request updates guidance.\n\n**Authoring conventions:**\n\n- Clarifies formatting.\n",
            "This pull request updates guidance.\nIt also covers examples.\n\n**Guidance:**\n\n- Adds examples.",
            valid + "\n- Adds another outcome.\n- Covers another concern.\n- Includes another guarantee.",
            valid + string.Concat(Enumerable.Range(1, 7).Select(index => $"\n\n**Concern {index}:**\n\n- Updates behavior.")),
            "Release v1 introduces helpers.\n\n**Implementation:**\n\n- Adds a.ps1, b.ps1, and c.ps1.",
        ];
        foreach (var body in accepted)
        {
            PullRequestRules.AssertBodyStructure(body);
        }

        (string Name, string Body, string Error)[] rejected =
        [
            ("empty", "", "opening prose paragraph"),
            ("no opening", "**Workflow:**\n\n- Adds behavior.", "opening prose paragraph"),
            ("bullet opening", "- Opening inventory.\n\n**Workflow:**\n\n- Adds behavior.", "opening prose paragraph"),
            ("no themes", "This pull request improves review.", "thematic heading"),
            ("multiple opening paragraphs", "First paragraph.\n\nSecond paragraph.\n\n**Workflow:**\n\n- Adds behavior.", "exactly one opening"),
            ("ATX heading", "Opening.\n\n## Workflow\n\n- Adds behavior.", "headings must use"),
            ("missing colon", valid.Replace(heading, "**Workflow safety**"), "headings must use"),
            ("colon outside bold", valid.Replace(heading, "**Workflow safety**:"), "headings must use"),
            ("alternate bold", valid.Replace(heading, "__Workflow safety:__"), "headings must use"),
            ("empty heading", valid.Replace(heading, "**:**"), "headings must use"),
            ("paragraph-only section", valid.Replace(bullet, "Adds a reviewable plan."), "only dash bullets"),
            ("paragraph after bullet", valid.Replace(bullet, bullet + "\n\nMore explanation."), "only dash bullets"),
            ("indented prose", valid.Replace(bullet, bullet + "\n\n  More explanation."), "only dash bullets"),
            ("empty middle section", valid.Replace(bullet, ""), "needs at least one dash bullet"),
            ("empty final section", valid + "\n\n**Assets:**", "needs at least one dash bullet"),
            ("empty bullet", valid.Replace(bullet, "- "), "only dash bullets"),
            ("asterisk bullet", valid.Replace(bullet, "* Adds a reviewable plan."), "only dash bullets"),
            ("numbered list", valid.Replace(bullet, "1. Adds a reviewable plan."), "only dash bullets"),
            ("final prose", valid + "\n\nIn summary, this improves review.", "only dash bullets"),
            ("changes summary", valid + "\n\n**Changes Summary:**\n\n- Repeats outcomes.", "redundant final summary"),
            ("summary of changes", valid + "\n\n**Summary of changes:**\n\n- Repeats outcomes.", "redundant final summary"),
            ("conclusion", valid + "\n\n**Conclusion:**\n\n- Repeats outcomes.", "redundant final summary"),
        ];
        foreach (var item in rejected)
        {
            string? message = null;
            try { PullRequestRules.AssertBodyStructure(item.Body); } catch (InvalidOperationException exception) { message = exception.Message; }
            Assert.True(message?.Contains(item.Error) == true, $"body '{item.Name}' expected '{item.Error}', got '{message}'");
        }

        // Identical-looking fields and literal placeholders in user prose are not slots.
        const string id = "APR-0123456789AB";
        const string placeholder = PullRequestRules.ApprovalPlaceholder;
        var prose = $"Title {id} {placeholder}\nApproval ID: {id}\r\nTo approve this exact preview, reply: approve {id}";
        string Preview(string slot) => $"# CREATE PR preview\n\nApproval ID: {slot}\n\n{prose}\n\nTo approve this exact preview, reply: approve {slot}";
        Assert.True(PullRequestRules.SetApprovalSlots(Preview(id), id, placeholder) == Preview(placeholder), "normalization leaves prose and line endings alone");
        Assert.True(PullRequestRules.SetApprovalSlots(Preview(placeholder), placeholder, id) == Preview(id), "rendering leaves literal placeholders in prose alone");

        var plan = new JsonObject { ["schema"] = "x", ["title"] = "Q+A \"ø\"", ["draft"] = false, ["commit_count"] = 2, ["existing_pr_number"] = null, ["review_hash"] = "r" };
        var parsed = JsonNode.Parse(plan.ToJsonString())!.AsObject();
        var reordered = new JsonObject(parsed.Reverse().Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
        Assert.True(PullRequestRules.GetApprovalId(plan) == PullRequestRules.GetApprovalId(reordered), "approval ID is independent of property order and of parsing");
        parsed["draft"] = "false";
        Assert.True(PullRequestRules.GetApprovalId(plan) != PullRequestRules.GetApprovalId(parsed), "approval ID depends on JSON types");
    }

    [Fact]
    public void Verification_ShouldDistinguishCompleteCappedAndIncompleteInventories()
    {
        Assert.Equal(PullRequestVerification.CompleteStatus, PullRequestVerification.PlannedStatus(2999));
        Assert.Equal(PullRequestVerification.CompleteStatus, PullRequestVerification.PlannedStatus(3000));
        Assert.Equal(PullRequestVerification.CappedStatus, PullRequestVerification.PlannedStatus(3001));

        static JsonObject[] HostedFiles(int count) =>
            [.. Enumerable.Range(1, count).Select(i => new JsonObject { ["filename"] = $"f-{i:D4}.txt", ["status"] = "added", ["previous_filename"] = null })];

        static JsonObject Pr(int changedFiles, int commits = 2) =>
            new() { ["changed_files"] = changedFiles, ["commits"] = commits };

        // Exactly 3,000 files: complete verification.
        var exact3000 = HostedFiles(3000);
        var (hosted3000, commits3000) = PullRequestVerification.ReadHostedInventory(Pr(3000), exact3000);
        Assert.Equal((3000, false, 2), (hosted3000.TotalCount, hosted3000.IsCapped, commits3000));
        var outcome3000 = PullRequestVerification.VerifyInventory(hosted3000, Pr(3000), exact3000, expectedCommits: 2);
        Assert.Equal((PullRequestVerification.CompleteStatus, 3000, 3000, (string?)null), (outcome3000.Status, outcome3000.VerifiedFileCount, outcome3000.TotalFileCount, outcome3000.Note));

        // More than 3,000 files (3,001 total, 3,000 listed): capped verification, never claiming complete.
        var (hosted3001, _) = PullRequestVerification.ReadHostedInventory(Pr(3001), exact3000);
        Assert.True(hosted3001.IsCapped);
        var outcome3001Hosted = PullRequestVerification.VerifyInventory(hosted3001, Pr(3001), exact3000, expectedCommits: 2);
        Assert.Equal((PullRequestVerification.CappedStatus, 3000, 3001), (outcome3001Hosted.Status, outcome3001Hosted.VerifiedFileCount, outcome3001Hosted.TotalFileCount));
        Assert.Contains("3000", outcome3001Hosted.Note);

        // Publication/creation with 3,001 local files against GitHub's 3,000-entry capped listing.
        var localEntries = Enumerable.Range(1, 3001).Select(i => new PullRequestVerification.FileEntry($"f-{i:D4}.txt", "added", null)).ToArray();
        var local3001 = new PullRequestVerification.PublishedInventory(3001, localEntries, IsCapped: true, "local");
        var outcome3001Local = PullRequestVerification.VerifyInventory(local3001, Pr(3001), exact3000);
        Assert.Equal((PullRequestVerification.CappedStatus, 3000, 3001), (outcome3001Local.Status, outcome3001Local.VerifiedFileCount, outcome3001Local.TotalFileCount));

        // Incomplete pagination below the documented 3,000-file cap fails both pre-write and post-write.
        Assert.Contains("incomplete pagination", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.ReadHostedInventory(Pr(3001), HostedFiles(2999))).Message);
        Assert.Contains("incomplete pagination", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.VerifyInventory(local3001, Pr(3001), HostedFiles(2999))).Message);
        Assert.Contains("expected 5", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.ReadHostedInventory(Pr(5), HostedFiles(3))).Message);
        Assert.Contains("expected 3000", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.VerifyInventory(hosted3000, Pr(3000), HostedFiles(2999))).Message);

        // Genuine drift: total count change, commit count change, unexpected path, duplicate path, status or rename mismatch.
        Assert.Contains("changed files", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.VerifyInventory(hosted3001, Pr(3002), exact3000)).Message);
        Assert.Contains("commits", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.VerifyInventory(hosted3000, Pr(3000, commits: 3), exact3000, expectedCommits: 2)).Message);
        var unexpected = HostedFiles(3000);
        unexpected[^1]["filename"] = "intruder.txt";
        Assert.Contains("unexpected", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.VerifyInventory(local3001, Pr(3001), unexpected)).Message);
        var duplicated = HostedFiles(2);
        duplicated[1]["filename"] = duplicated[0]["filename"]!.DeepClone();
        Assert.Contains("duplicated", Assert.Throws<InvalidOperationException>(() => PullRequestVerification.ReadHostedInventory(Pr(2), duplicated)).Message);
    }

    [Fact]
    public void Mismatch_ShouldNameTheFilesThatADescriptionWouldMisstate()
    {
        static JsonObject File(string path, string status, string? oldPath = null) => new() { ["path"] = path, ["status"] = status, ["old_path"] = oldPath };
        static string? Mismatch(int total, JsonObject[] compared, JsonObject[] shown) => PullRequestVerification.DescribeMismatch(new JsonObject
        {
            ["comparison_base_sha"] = "base",
            ["head_sha"] = "head",
            ["existing_pr"] = new JsonObject { ["base_sha"] = "base", ["head_sha"] = "head" },
            ["files"] = new JsonArray([.. compared.Select(file => file.DeepClone())]),
            ["published_changed_file_count"] = total,
            ["published_files"] = new JsonArray([.. shown.Select(file => file.DeepClone())]),
        });

        Assert.Null(Mismatch(1, [File("a.txt", "M")], [File("a.txt", "modified")]));
        Assert.Equal("Only on GitHub: b.txt. Only in the evidence: a.txt.", Mismatch(1, [File("a.txt", "M")], [File("b.txt", "modified")]));

        // GitHub and Git may see a rename or a removal with an addition in the same comparison.
        Assert.Null(Mismatch(2, [File("new.txt", "R080", "old.txt")], [File("new.txt", "added"), File("old.txt", "removed")]));
        Assert.Null(Mismatch(1, [File("new.txt", "A"), File("old.txt", "D")], [File("new.txt", "renamed", "old.txt")]));
        Assert.Equal("Only on GitHub: old.txt.", Mismatch(1, [File("new.txt", "A")], [File("new.txt", "renamed", "old.txt")]));

        // The same path can still stand for another change.
        Assert.Equal("Changed differently on GitHub: a.txt.", Mismatch(1, [File("a.txt", "M")], [File("a.txt", "added")]));

        // Above the API cap GitHub leaves files out of its list, so a listed file or the total proves a difference.
        JsonObject[] many = [.. Enumerable.Range(1, 3001).Select(i => File($"many/{i}.txt", "A"))];
        JsonObject[] listed = [.. Enumerable.Range(1, 3000).Select(i => File($"many/{i}.txt", "added"))];
        Assert.Null(Mismatch(3001, many, listed));
        Assert.Equal("GitHub counts 3001 changed files, and the evidence has 3000 paths.", Mismatch(3001, many[..3000], listed));
        Assert.StartsWith("Only on GitHub: listed.txt.", Mismatch(3001, [File("unlisted.txt", "A")], [File("listed.txt", "added")]), StringComparison.Ordinal);

        // A long list stays readable.
        Assert.EndsWith("f10.txt and 2 more.", Mismatch(1, [.. Enumerable.Range(1, 12).Select(i => File($"f{i:D2}.txt", "A")), File("a.txt", "M")], [File("a.txt", "modified")]));
    }
}
