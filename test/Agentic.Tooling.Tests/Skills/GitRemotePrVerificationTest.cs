using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr write safety, authoritative published verification, API-cap handling, and partial-state reporting.</summary>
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
            ("file_verification", "capped"),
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
    [InlineData("incomplete-files", "GitHub lists 1 files")]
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
        if (marker is not null) f.MarkAfterWrite(marker);

        var result = await f.PlanAndExecuteAsync(prepared, allowFailure: true, edit: "title", title: "Retitled on request");

        Assert.Equal(["create", "assign", "edit-title"], f.Writes);
        if (error is null)
        {
            Assert.True(result.Code == 0, result.Stdout);
            Assert.Equal("complete", result.Json.Text("file_verification"));
            Assert.Equal(2, result.Json["verified_file_count"]!.GetValue<int>());
        }
        else
        {
            Assert.True(result.Code == 1 && result.Stdout.Contains(error) && result.Stdout.Contains("/pull/7") && result.Stdout.Contains("Remote writes may have occurred"), result.Stdout);
        }
    }

    [Fact]
    public async Task MetadataEdit_ShouldSucceedWhenLocalMergeBaseDiffersFromHostedPrComparison()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var publishedSha = await f.RemoteShaAsync();
        // Local branch has unpushed commits, and GitHub's hosted PR comparison differs from the local git merge-base diff.
        await f.AddGuideAsync();
        f.Mark("hosted-files.json", """[{"filename":"hosted-only.txt","status":"modified","previous_filename":null}]""");
        f.Mark("hosted-commits", "1");

        var prepared = await f.PrepareAsync("diverged-merge-base");
        Assert.Equal(1, prepared.Json["published_changed_file_count"]!.GetValue<int>());
        Assert.Equal(2, prepared.Json["changed_file_count"]!.GetValue<int>());

        var result = await f.PlanAndExecuteAsync(prepared, edit: "title", title: "Retitled despite differing merge base");

        Assert.Equal("updated", result.Json.Text("result"));
        Assert.Equal("Retitled despite differing merge base", f.PullRequest.Text("title"));
        Assert.Equal("complete", result.Json.Text("file_verification"));
        Assert.Equal(1, result.Json["changed_file_count"]!.GetValue<int>());
        Assert.Equal(1, result.Json["verified_file_count"]!.GetValue<int>());
        Assert.Equal(publishedSha, await f.RemoteShaAsync());
        Assert.Equal(["edit-title"], f.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullDescription_ShouldBeDraftedFromTheComparisonThatGitHubShows(bool published)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        // The base branch takes the first two commits, which add a file and make the first of two edits to another.
        f.Write("cache.cs", "first line\n");
        await f.CommitAsync("Add the cache");
        await f.GitAsync("push", "-q", "origin", "HEAD");
        var absorbed = await f.RemoteShaAsync();
        f.Write("cache.cs", "first line\nsecond line\n");
        await f.CommitAsync("Extend the cache");
        await f.GitAsync("push", "-q", "origin", "HEAD");
        await f.PrepareAsync("before");
        await f.GitAsync("push", "-q", "origin", $"{absorbed}:refs/heads/main");

        var prepared = await f.PrepareAsync("after", published: published);

        Assert.Equal(["M:a.txt", "A:cache.cs"], PullRequestRules.Files(prepared.Evidence).Select(file => $"{file.Text("status")}:{file.Text("path")}"));
        Assert.Contains("+first line", File.ReadAllText(prepared.File("final.patch")), StringComparison.Ordinal);
        Assert.Null(prepared.Json["comparison_warning"]);
        var result = await f.PlanAndExecuteAsync(prepared, edit: "full-description");
        Assert.Equal("updated", result.Json.Text("result"));
        Assert.Equal(GitRemotePrFixture.Body, f.PullRequest.Text("body"));
        Assert.Equal(["edit-body"], f.Writes);
    }

    [Fact]
    public async Task FullDescription_ShouldFollowTheBaseThatGitHubRecordsForAPush()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.GitAsync("push", "-q", "origin", $"{await f.RemoteShaAsync()}:refs/heads/main");
        await f.AddGuideAsync();

        var prepared = await f.PrepareAsync("pushed");
        Assert.Equal(["guide.md"], PullRequestRules.Files(prepared.Evidence).Select(file => file.Text("path")));
        var result = await f.PlanAndExecuteAsync(prepared, edit: "full-description", push: true);

        Assert.Equal("updated", result.Json.Text("result"));
        Assert.Equal(1, result.Json["changed_file_count"]!.GetValue<int>());
        Assert.Equal(["edit-body"], f.Writes);
    }

    [Fact]
    public async Task FullDescription_ShouldBeHeldToThePublishedFilesWhenAPushOnlySetsTracking()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.GitAsync("push", "-q", "origin", $"{await f.RemoteShaAsync()}:refs/heads/main");
        await f.GitAsync("branch", "--unset-upstream");

        var prepared = await f.PrepareAsync("tracking");
        var result = await f.PlanAndExecuteAsync(prepared, edit: "full-description", push: true);
        Assert.Equal("updated", result.Json.Text("result"));
        Assert.Equal(["a.txt"], PullRequestRules.Files(prepared.Evidence).Select(file => file.Text("path")));

        await f.GitAsync("branch", "--unset-upstream");
        f.Mark("hosted-files.json", """[{"filename":"hosted-only.txt","status":"modified","previous_filename":null}]""");
        var refused = await f.PlanAsync(await f.PrepareAsync("tracking-mismatch"), allowFailure: true, edit: "full-description", push: true);
        Assert.True(refused.Code == 1 && refused.Stdout.Contains("hosted-only.txt"), refused.Stdout);
    }

    [Fact]
    public async Task FullDescription_ShouldBeRefusedWhenThePublishedHeadMovedDuringPreparation()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        // GitHub already shows a later push that changes the same file in the same way.
        f.Mark("bad-sha");

        var prepared = await f.PrepareAsync("moved");
        Assert.Contains(new string('0', 40), prepared.Json.Text("comparison_warning"), StringComparison.Ordinal);
        var refused = await f.PlanAsync(prepared, allowFailure: true, edit: "full-description");

        Assert.True(refused.Code == 1 && refused.Stdout.Contains("prepare again"), refused.Stdout);
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task ShallowClone_ShouldStillPlanAnEditThatNeedsNoHostedComparison()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var parent = await f.RemoteShaAsync();
        await f.AddGuideAsync();
        await f.GitAsync("push", "-q", "origin", "HEAD");
        await f.PrepareAsync("before");
        await f.GitAsync("push", "-q", "origin", $"{parent}:refs/heads/main");
        f.Mark("hosted-commits", "2");
        f.Mark("hosted-files.json", """[{"filename":"a.txt","status":"modified","previous_filename":null},{"filename":"guide.md","status":"added","previous_filename":null}]""");
        // The history ends at the parent, so the recorded base is present but shares no visible ancestor with the head.
        await File.WriteAllTextAsync(Path.Combine(f.Repository, ".git", "shallow"), parent + "\n", TestContext.Current.CancellationToken);

        var prepared = await f.PrepareAsync("shallow", published: true);
        Assert.Contains("git fetch --unshallow", prepared.Json.Text("comparison_warning"), StringComparison.Ordinal);
        var refused = await f.PlanAsync(prepared, allowFailure: true, edit: "full-description");
        Assert.True(refused.Code == 1 && refused.Stdout.Contains("git fetch --unshallow"), refused.Stdout);
        await f.PlanAndExecuteAsync(prepared, edit: "title", title: "Retitled from a shallow clone");

        Assert.Equal("Retitled from a shallow clone", f.PullRequest.Text("title"));
        Assert.Equal(["edit-title"], f.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullDescription_ShouldBeRefusedWhenTheHostedComparisonCannotBeReproduced(bool recordedBaseIsMissing)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        if (recordedBaseIsMissing)
        {
            f.Mark("bad-base-sha");
            f.Mark("hosted-commits", "1");
            f.Mark("hosted-files.json", """[{"filename":"a.txt","status":"modified","previous_filename":null}]""");
        }
        else
        {
            f.Mark("hosted-files.json", """[{"filename":"hosted-only.txt","status":"modified","previous_filename":null}]""");
        }

        var prepared = await f.PrepareAsync("unexplained");
        var refused = await f.PlanAsync(prepared, allowFailure: true, edit: "full-description");

        Assert.True(refused.Code == 1 && refused.Stdout.Contains(recordedBaseIsMissing ? new string('1', 40) : "hosted-only.txt") && refused.Stdout.Contains("targeted --edit description"), refused.Stdout);
        await f.PlanAsync(prepared, edit: "title", title: "A title needs no such evidence");
        Assert.Empty(f.Writes);
    }

    [Theory]
    [InlineData(3000, "complete", 3000, false)]
    [InlineData(3001, "capped", 3000, true)]
    public async Task MetadataEdit_ShouldHandleExactAndAbove3000HostedFilesWithoutInvalidatingApproval(int totalFiles, string expectedStatus, int expectedVerified, bool expectCapNote)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var publishedSha = await f.RemoteShaAsync();
        await f.AddGuideAsync();
        f.Mark("hosted-file-count", totalFiles.ToString(System.Globalization.CultureInfo.InvariantCulture));
        f.Mark("hosted-commits", "1");

        var prepared = await f.PrepareAsync($"large-{totalFiles}");
        var plan = (await f.PlanAsync(prepared, edit: "title", title: $"Retitled {totalFiles}-file PR")).Json;
        Assert.Equal(expectedStatus, plan.Text("file_verification"));
        var preview = File.ReadAllText(prepared.File("preview.md"));
        Assert.Equal(expectCapNote, preview.Contains("File verification: capped at 3000", StringComparison.Ordinal));

        var result = await f.ExecuteAsync(prepared, prepared.ApprovalId);

        Assert.True(result.Code == 0, result.Stdout);
        Assert.Equal("updated", result.Json.Text("result"));
        Assert.Equal(expectedStatus, result.Json.Text("file_verification"));
        Assert.Equal(totalFiles, result.Json["changed_file_count"]!.GetValue<int>());
        Assert.Equal(expectedVerified, result.Json["verified_file_count"]!.GetValue<int>());
        Assert.Equal(expectCapNote, result.Json.Text("verification_note") is { Length: > 0 });
        Assert.Equal(publishedSha, await f.RemoteShaAsync());
        Assert.Equal(["edit-title"], f.Writes);
    }

    [Fact]
    public async Task Create_ShouldDiscloseAndVerifyCappedApiInventoryAbove3000Files()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await CommitManyFilesAsync(f, 3001);

        var prepared = await f.PrepareAsync("create-large");
        Assert.Equal(3002, prepared.Json["changed_file_count"]!.GetValue<int>());
        var plan = (await f.PlanAsync(prepared)).Json;
        Assert.Equal("capped", plan.Text("file_verification"));
        Assert.Contains("File verification: capped at 3000", File.ReadAllText(prepared.File("preview.md")));

        var result = await f.ExecuteAsync(prepared, prepared.ApprovalId);

        Assert.True(result.Code == 0, result.Stdout);
        Assert.Equal("created", result.Json.Text("result"));
        Assert.Equal("capped", result.Json.Text("file_verification"));
        Assert.Equal(3002, result.Json["changed_file_count"]!.GetValue<int>());
        Assert.Equal(3000, result.Json["verified_file_count"]!.GetValue<int>());
        Assert.Contains("3000", result.Json.Text("verification_note"));
    }

    [Fact]
    public async Task IncompletePaginationAndPreWriteDrift_ShouldFailBeforeAnyRemoteMutation()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var originalTitle = f.PullRequest.Text("title");

        // Pre-write incomplete pagination below the 3,000-file cap fails during prepare before any plan or write.
        f.Mark("hosted-file-count", "3001:2999");
        var cappedIncomplete = await f.RunAsync("prepare", "--operation", "update", "-OutputDirectory", Path.Combine(f.Root, "inc-cap"));
        Assert.True(cappedIncomplete.Code == 1 && cappedIncomplete.Stdout.Contains("incomplete pagination"), cappedIncomplete.Stdout);
        f.Unmark("hosted-file-count");

        // Pre-write genuine unexpected inventory drift between prepare and execute stops before any remote write.
        var prepared = await f.PrepareAsync("pre-write-drift");
        await f.PlanAsync(prepared, edit: "title", title: "Should not be written");
        f.Mark("bad-path");
        var drifted = await f.ExecuteAsync(prepared, prepared.ApprovalId);
        Assert.True(drifted.Code == 1 && drifted.Stdout.Contains("published_files") && drifted.Stdout.Contains("No remote writes were performed."), drifted.Stdout);
        Assert.Empty(f.Writes);
        Assert.Equal(originalTitle, f.PullRequest.Text("title"));
        f.Unmark("bad-path");

        // Pre-write incomplete pagination between prepare and execute stops before any remote write.
        var prepared2 = await f.PrepareAsync("pre-write-incomplete");
        await f.PlanAsync(prepared2, edit: "title", title: "Should not be written");
        f.Mark("bad-files");
        var incomplete = await f.ExecuteAsync(prepared2, prepared2.ApprovalId);
        Assert.True(incomplete.Code == 1 && incomplete.Stdout.Contains("GitHub lists 0 files") && incomplete.Stdout.Contains("No remote writes were performed."), incomplete.Stdout);
        Assert.Empty(f.Writes);
        Assert.Equal(originalTitle, f.PullRequest.Text("title"));
    }

    [Fact]
    public async Task Verification_ShouldReportPartialStateAfterAFailedWrite()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.AddGuideAsync();
        await f.PlanAndExecuteAsync(await f.PrepareAsync("create"));
        foreach (var (marker, text, edit) in new[]
        {
            ("bad-files", "GitHub lists", "title"),
            ("bad-title", "persisted title or complete body", "title"),
            ("bad-body", "persisted title or complete body", "full-description"),
            ("bad-base", "Post-write verification", "title"),
            ("bad-base-sha", "base SHA changed", "title"),
            ("bad-head", "Post-write verification", "title"),
            ("bad-sha", "Post-write verification", "title"),
        })
        {
            var prepared = await f.PrepareAsync(marker);
            if (edit == "full-description")
            {
                File.WriteAllText(prepared.File("body.md"), GitRemotePrFixture.Body + "\n- Verifies persisted body content.");
            }

            f.MarkAfterWrite(marker);
            var result = await f.PlanAndExecuteAsync(prepared, allowFailure: true, edit: edit, title: $"Retitled {marker}");
            Assert.True(result.Code != 0 && result.Stdout.Contains(text) && result.Stdout.Contains("/pull/7") && result.Stdout.Contains("Remote writes may have occurred"), $"{marker} fails with partial state and PR URL: {result.Stdout}");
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

    private static async Task CommitManyFilesAsync(GitRemotePrFixture f, int count)
    {
        var parent = await f.GitAsync("rev-parse", "HEAD");
        var stream = new StringBuilder();
        stream.Append($"commit refs/heads/{GitRemotePrFixture.Branch}\n");
        stream.Append("committer Test <test@example.invalid> 1700000000 +0000\n");
        stream.Append("data 16\n");
        stream.Append("Add bulk fixture\n");
        stream.Append($"from {parent}\n");
        for (var i = 1; i <= count; i++)
        {
            stream.Append($"M 100644 inline bulk/file-{i:D4}.txt\n");
            stream.Append("data 1\n");
            stream.Append("x\n");
        }

        stream.Append("done\n");
        var startInfo = new ProcessStartInfo("git", "fast-import --quiet")
        {
            WorkingDirectory = f.Repository,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = PullRequestRules.Utf8,
        };
        using var process = Process.Start(startInfo)!;
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(stream.ToString());
        process.StandardInput.Close();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var error = await errorTask;
        Assert.True(process.ExitCode == 0, error);
        await f.GitAsync("reset", "-q", "--hard", "HEAD");
    }
}
