using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr evidence collection: renames, deletions, binaries and line counts, repository templates and a diverged remote.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrEvidenceTest : Test
{
    public GitRemotePrEvidenceTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Evidence_ShouldInventoryRenamesDeletionsBinariesAndLineCounts()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.GitAsync("switch", "-q", "main");
        f.Write("old name.txt", string.Concat(Enumerable.Range(1, 20).Select(line => $"line {line}\n")));
        f.Write("gone.txt", "gone\n");
        await f.CommitAsync("Add files to change");
        await f.GitAsync("push", "-q", "origin", "main");
        await f.GitAsync("switch", "-q", "-c", "v1/evidence");
        await f.GitAsync("mv", "old name.txt", "ny ø.txt");
        await f.GitAsync("rm", "-q", "gone.txt");
        f.Write("guide.md", "review guide\nsecond\n");
        File.WriteAllBytes(Path.Combine(f.Repository, "image.bin"), [0, 1, 2, 3, 4, 5]);
        await f.CommitAsync("Change everything", "Explains actual behavior");
        var prepared = await f.PrepareAsync("evidence");
        var files = prepared.Evidence["files"]!.AsArray().Select(file => file!.AsObject()).ToDictionary(file => file.Text("path")!);
        Assert.True(prepared.Evidence["commit_count"]!.GetValue<int>() == 1 && files.Count == 4, "complete inventory");
        Assert.True(prepared.Evidence["commits"]![0]!["message"]!.GetValue<string>().Contains("Explains actual behavior"), "commit body is kept");
        Assert.True(files["ny ø.txt"].Text("status") == "R100" && files["ny ø.txt"].Text("old_path") == "old name.txt" && files["ny ø.txt"]["additions"]!.GetValue<int>() == 0, "rename with source");
        Assert.True(files["gone.txt"].Text("status") == "D" && files["gone.txt"]["deletions"]!.GetValue<int>() == 1, "deletion");
        Assert.True(files["guide.md"].Text("status") == "A" && files["guide.md"]["additions"]!.GetValue<int>() == 2 && !files["guide.md"].Flag("binary"), "line counts");
        Assert.True(files["image.bin"].Flag("binary") && files["image.bin"]["additions"] is null, "binary marker");
        var patch = File.ReadAllText(prepared.File("final.patch"));
        Assert.True(patch.Contains("review guide") && Regex.IsMatch(patch, "Binary files .*image.bin.* differ") && !Regex.IsMatch(patch, @"GIT binary patch|(?m)^literal \d+"), "patch has text and binary markers, not payloads");
        Assert.True(await f.RemoteShaAsync("v1/evidence") == "" && f.Writes.Length == 0, "preparation writes nothing");
    }

    [Fact]
    public async Task Prepare_ShouldInspectTheWorkingRepositoryWhenAGitHookExportsAnotherOne()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        var decoy = Path.Combine(f.Root, "decoy");
        await f.GitAsync("init", "-q", "-b", "decoy-branch", decoy);
        var hook = new Dictionary<string, string> { ["GIT_DIR"] = Path.Combine(decoy, ".git"), ["GIT_WORK_TREE"] = decoy, ["GIT_INDEX_FILE"] = Path.Combine(decoy, ".git", "index") };

        var result = await f.RunWithEnvironmentAsync(hook, "prepare", "-OutputDirectory", Path.Combine(f.Root, "hooked"));

        Assert.True(result.Code == 0, $"prepare under hook variables: {result.Stdout} {result.Stderr}");
        Assert.Equal(GitRemotePrFixture.Branch, new PreparedPr(Path.Combine(f.Root, "hooked"), result.Json).Evidence.Text("head"));
    }

    [Fact]
    public async Task Template_ShouldCollectTheRepositoryTemplateWithoutBypassingThemes()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.GitAsync("switch", "-q", "main");
        f.Write(".github/pull_request_template.md", "## Summary\n\n## Validation\n- [ ] Tests passed\n");
        await f.CommitAsync("Add PR template");
        await f.GitAsync("push", "-q", "origin", "main");
        await f.GitAsync("switch", "-q", GitRemotePrFixture.Branch);
        var prepared = await f.PrepareAsync("template", _ => "Summary");
        Assert.True(File.ReadAllText(prepared.Json.Text("template")!).Contains("Tests passed"), "the template is collected");
        File.WriteAllText(prepared.File("body.md"), "## Summary\n\nUpdates behavior and guidance.\n\n## Validation\n\n- [ ] Tests passed\n");
        await f.PlanAsync(prepared);
        prepared.SetThemes(_ => "Missing template theme");
        var rejected = await f.PlanAsync(prepared, allowFailure: true);
        Assert.True(rejected.Code != 0 && rejected.Stdout.Contains("Missing template theme"), "a template does not bypass theme coverage");

        await f.GitAsync("switch", "-q", "main");
        await f.GitAsync("rm", "-q", ".github/pull_request_template.md");
        f.Write(".github/PULL_REQUEST_TEMPLATE/bug.md", "bug\n");
        f.Write(".github/PULL_REQUEST_TEMPLATE/feature.md", "feature\n");
        await f.CommitAsync("Use named templates");
        await f.GitAsync("push", "-q", "origin", "main");
        await f.GitAsync("switch", "-q", GitRemotePrFixture.Branch);
        var named = await f.PrepareAsync("named");
        const string choice = ".github/PULL_REQUEST_TEMPLATE/feature.md";
        Assert.Contains(choice, PullRequestRules.Names(named.Json["template_candidates"]));
        File.WriteAllText(named.File("body.md"), "## Behavior\n\nfeature\n");
        var ambiguous = await f.PlanAsync(named, allowFailure: true);
        Assert.True(ambiguous.Code == 1 && ambiguous.Stdout.Contains("Multiple PR templates exist without a default") && ambiguous.Stdout.Contains("Ask which PR type to use"), ambiguous.Stdout);
        string[] create = ["plan", "--evidence-file", named.File("evidence.json"), "--body-file", named.File("body.md"), "--title", GitRemotePrFixture.Title];
        var chosen = await f.RunAsync([.. create, "--template", choice]);
        Assert.True(chosen.Code == 0, chosen.Stdout);
        Assert.Equal(choice, chosen.Json.Text("template"));
        Assert.Contains(choice, File.ReadAllText(named.File("preview.md")));
        var created = await f.ExecuteAsync(named, named.ApprovalId);
        Assert.True(created.Code == 0, created.Stdout);

        // Neither a push nor an edit of another field reads a template.
        await f.AddGuideAsync();
        await f.PlanAndExecuteAsync(await f.PrepareAsync("open"), edit: "title", title: "Retitled on request", push: true);
        Assert.Equal(["create", "assign", "edit-title"], f.Writes);
        var full = await f.PlanAsync(await f.PrepareAsync("full"), allowFailure: true, edit: "full-description");
        Assert.True(full.Code == 1 && full.Stdout.Contains("Ask which PR type to use"), full.Stdout);
    }

    [Fact]
    public async Task Diverged_ShouldRefuseADivergedRemote()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.GitAsync("push", "-q", "-u", "origin", "HEAD");
        var other = Path.Combine(f.Root, "other clone");
        await f.GitAsync("clone", "-q", f.Bare, other);
        await f.GitAsync("-C", other, "switch", "-q", GitRemotePrFixture.Branch);
        File.WriteAllText(Path.Combine(other, "remote.txt"), "diverged");
        await f.GitAsync("-C", other, "add", "remote.txt");
        await f.GitAsync("-C", other, "commit", "-q", "-m", "Remote-only commit");
        await f.GitAsync("-C", other, "push", "-q", "origin", "HEAD");
        await f.RejectPrepareAsync("diverged", "diverged");
    }
}
