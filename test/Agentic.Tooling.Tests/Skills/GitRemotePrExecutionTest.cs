using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr execution: create, no-op, stale head and refresh, and the command-line contract.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrExecutionTest : Test
{
    public GitRemotePrExecutionTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Lifecycle_ShouldCreateReuseRejectAStaleHeadAndRefresh()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.AddGuideAsync();
        await f.PlanAndExecuteAsync(await f.PrepareAsync("create"));
        var second = await f.PrepareAsync("second");
        Assert.True(second.Evidence.Text("action") == "UPDATE" && !second.Evidence.Flag("push_required"), "the existing pull request is reused");
        Assert.True((await f.PlanAndExecuteAsync(second)).Json.Text("result") == "already up to date" && f.Writes.Length == 2, "a no-op writes nothing");
        var preview = File.ReadAllText(second.File("preview.md"));
        Assert.True(preview.Contains("Planned writes: None; verify only") && preview.Contains("Replace body: No"), "a no-op preview promises no write");

        f.Write("extra.txt", "more");
        await f.CommitAsync("Add extra result");
        var stale = await f.ExecuteAsync(second, second.ApprovalId);
        Assert.True(stale.Code != 0 && stale.Stdout.Contains("material state changed") && f.Writes.Length == 2, "a changed HEAD ends the approval");
        var third = await f.PrepareAsync("third");
        Assert.True(third.Evidence.Flag("push_required") && third.Evidence["commit_count"]!.GetValue<int>() == 3 && third.Evidence["changed_file_count"]!.GetValue<int>() == 3, "the new commit is inventoried");
        File.WriteAllText(third.File("body.md"), GitRemotePrFixture.Body.Replace("committed changes", "feature and extra result"));
        Assert.True((await f.PlanAndExecuteAsync(third, edit: "full-description", push: true)).Json.Text("result") == "updated", "an authorized regeneration updates");
        Assert.True(f.PullRequest.Text("body") == File.ReadAllText(third.File("body.md")), "the whole body is replaced");
        preview = File.ReadAllText(third.File("preview.md"));
        Assert.True(preview.Contains("Replace body: Yes, the entire current body") && preview.Contains("https://github.com/acme/widget/pull/7") && preview.Contains("Edit PR: description only"), "update preview shows the replacement");
    }

    [Fact]
    public async Task CommandLine_ShouldKeepStreamsProgressOverlapAndRefusal()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        var progressFile = Path.Combine(f.Root, "progress.json");
        var output = Path.Combine(f.Root, "kebab");
        var result = await f.RunAsync("prepare", "--operation", "create", "--output-directory", output, "--progress-file", progressFile);
        Assert.True(result.Code == 0 && result.Stdout.Trim().Split('\n').Length == 1 && result.Json.Text("action") == "CREATE", "stdout is one JSON line");
        var lines = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(lines[0].StartsWith("[START]") && lines.Any(line => line.StartsWith("[PROGRESS]")) && lines[^1].StartsWith("[COMPLETE]"), "stderr has start, progress and terminal lines");
        Assert.True(!result.Stderr.Contains('\u001b'), "stderr has no ANSI sequences");
        Assert.True(JsonNode.Parse(File.ReadAllText(progressFile))!.AsObject().Text("state") == "succeeded", "terminal progress snapshot");

        var themes = await f.RunAsync("themes", "--evidence-file", Path.Combine(output, "evidence.json"), "--quiet");
        Assert.True(themes.Json["themes"]!.AsArray().Count == 0 && themes.Json["unassigned"]!.AsArray().Count == 1, "themes lists what is missing");
        Assert.True(themes.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 1, "quiet keeps the terminal line only");

        File.WriteAllText(progressFile, "{\"mine\":true}");
        var overwrite = await f.RunAsync("prepare", "--operation", "create", "--progress-file", progressFile);
        Assert.True(overwrite.Code == 1 && File.ReadAllText(progressFile) == "{\"mine\":true}", "a foreign file is never replaced by progress");

        // Fresh output paths and command inputs must never be replaced by progress snapshots.
        var freshOutput = Path.Combine(f.Root, "fresh-overlap");
        foreach (var candidate in new[]
        {
            Path.Combine(freshOutput, "evidence.json"),
            Path.Combine(freshOutput, "sub", "..", "evidence.json"),
            Path.Combine(freshOutput, "final.patch"),
            Path.Combine(freshOutput, "template.md"),
            freshOutput,
        })
        {
            var overlap = await f.RunAsync("prepare", "--operation", "create", "--output-directory", freshOutput, "--progress-file", candidate);
            Assert.True(overlap.Code == 1 && overlap.Stdout.Contains("overlaps") && !Directory.Exists(freshOutput) && !File.Exists(candidate), $"prepare rejects overlapping progress path '{candidate}': {overlap.Stdout}");
        }

        var evidenceFile = Path.Combine(output, "evidence.json");
        var originalEvidence = File.ReadAllText(evidenceFile);
        var themesOverlap = await f.RunAsync("themes", "--evidence-file", evidenceFile, "--progress-file", evidenceFile);
        Assert.True(themesOverlap.Code == 1 && themesOverlap.Stdout.Contains("overlaps") && File.ReadAllText(evidenceFile) == originalEvidence, "themes rejects progress overlapping evidence.json");

        var bodyFile = Path.Combine(output, "body.md");
        const string originalBody = "## Summary\n\nBody content.\n";
        File.WriteAllText(bodyFile, originalBody);
        foreach (var candidate in new[]
        {
            evidenceFile,
            bodyFile,
            Path.Combine(output, "plan.json"),
            Path.Combine(output, "preview.md"),
            Path.Combine(output, "approval-invalidated.json"),
        })
        {
            var planOverlap = await f.RunAsync("plan", "--evidence-file", evidenceFile, "--body-file", bodyFile, "--title", "Overlap check", "--progress-file", candidate);
            Assert.True(planOverlap.Code == 1 && planOverlap.Stdout.Contains("overlaps"), $"plan rejects overlapping progress path '{candidate}': {planOverlap.Stdout}");
        }
        Assert.True(File.ReadAllText(evidenceFile) == originalEvidence && File.ReadAllText(bodyFile) == originalBody
            && !File.Exists(Path.Combine(output, "plan.json")) && !File.Exists(Path.Combine(output, "preview.md")), "plan overlap leaves inputs intact and writes no artifacts");

        foreach (var arguments in new string[][] { ["unknown"], ["prepare", "--nope"], ["plan", "--title", "x"], ["prepare", "--operation", "create", "--timeout-seconds", "0"], ["prepare"], ["prepare", "--operation", "refresh"] })
        {
            var bad = await f.RunAsync(arguments);
            Assert.True(bad.Code == 1 && bad.Stdout.StartsWith("ERROR: ") && bad.Stderr.Length > 0, $"'{string.Join(' ', arguments)}' fails on both streams");
        }
    }

    /// <summary>The prepare timeout of the command line.</summary>
    /// <remarks>Its 3-second timeout covers the Git commands before the slow GitHub child starts, so it runs alone.</remarks>
    [Collection(ProcessTimingCollection.Name)]
    [Trait("Category", "Integration")]
    public sealed class PrepareTimeout(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task CommandLine_ShouldFailATimedOutPrepareAndStopItsChild()
        {
            using var f = await GitRemotePrFixture.CreateAsync();
            f.Mark("slow");
            var slowProgress = Path.Combine(f.Root, "slow.json");
            var clock = Stopwatch.StartNew();
            var slow = await f.RunAsync("prepare", "--operation", "create", "--output-directory", Path.Combine(f.Root, "slow"), "--timeout-seconds", "3", "--heartbeat-seconds", "1", "--progress-file", slowProgress);
            Assert.True(slow.Code == 1 && slow.Stdout.Contains("timed out after 3 seconds") && clock.Elapsed < TimeSpan.FromSeconds(20), $"a timeout is a failure: {slow.Stdout}");
            Assert.True(slow.Stderr.Contains("[HEARTBEAT]") && slow.Stderr.TrimEnd().Split('\n')[^1].StartsWith("[FAILED]"), "a silent child still produces heartbeats");
            Assert.True(JsonNode.Parse(File.ReadAllText(slowProgress))!.AsObject().Text("state") == "failed", "a timeout ends the progress file");
            var child = int.Parse(File.ReadAllText(Path.Combine(f.State, "slow-pid")));
            var gone = false;
            for (var attempt = 0; attempt < 40 && !gone; attempt++)
            {
                try { using var process = Process.GetProcessById(child); gone = process.HasExited; } catch (ArgumentException) { gone = true; }
                if (!gone) await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            Assert.True(gone, "a timeout stops the child process");
        }
    }
}
