using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr discloses the co-author trailers of the commits that a plan publishes, and only of those.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrTrailerTest : Test
{
    private const string Host = "Co-Authored-By: Host Agent <noreply@example.invalid>";
    private const string Person = "Co-authored-by: Jane Doe <jane@example.com>";
    private const string PreviewLine = "- Co-author trailer to publish";

    public GitRemotePrTrailerTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Creation_ShouldDiscloseEveryTrailerWithoutBlocking()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        f.Write("one.md", "one");
        await f.CommitAsync("Add one", $"Why it is needed.\n\n{Host}\n{Person}");
        var sha = await f.GitAsync("rev-parse", "HEAD");
        await f.AddGuideAsync();

        var prepared = await f.PrepareAsync("create");
        var plan = (await f.PlanAsync(prepared)).Json;

        Assert.Equal([(sha, Host), (sha, Person)], Trailers(plan));
        var preview = File.ReadAllText(prepared.File("preview.md"));
        Assert.Contains($"{PreviewLine}, not verified: `{Host}` in commit {sha[..12]}", preview);
        Assert.Contains($"{PreviewLine}, not verified: `{Person}` in commit {sha[..12]}", preview);
        Assert.Equal("created", (await f.ExecuteAsync(prepared, prepared.ApprovalId)).Json.Text("result"));
    }

    [Fact]
    public async Task Preview_ShouldBindTheDisclosureToTheApproval()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        f.Write("one.md", "one");
        await f.CommitAsync("Add one", Host);
        var prepared = await f.PrepareAsync("create");
        await f.PlanAsync(prepared);
        var preview = await File.ReadAllTextAsync(prepared.File("preview.md"), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(prepared.File("preview.md"), string.Join('\n', preview.Split('\n').Where(line => !line.StartsWith(PreviewLine, StringComparison.Ordinal))), TestContext.Current.CancellationToken);

        var result = await f.ExecuteAsync(prepared, prepared.ApprovalId);

        Assert.True(result.Code == 1 && result.Stdout.Contains("No remote writes were performed"), result.Stdout);
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task Push_ShouldLeaveOutPublishedAndBaseBranchCommits()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        f.Write("published.md", "published");
        await f.CommitAsync("Published work", Host);
        await f.PlanAndExecuteAsync(await f.PrepareAsync("open"));

        // The base branch gains a commit with a trailer, which the branch then merges.
        await f.GitAsync("switch", "-q", "main");
        f.Write("base.md", "base");
        await f.CommitAsync("Base work", Host);
        await f.GitAsync("push", "-q", "origin", "main");
        await f.GitAsync("switch", "-q", GitRemotePrFixture.Branch);
        await f.GitAsync("merge", "-q", "--no-edit", "main");
        f.Write("new.md", "new");
        await f.CommitAsync("New work", Person);
        var sha = await f.GitAsync("rev-parse", "HEAD");
        var prepared = await f.PrepareAsync("push");

        // Without --push nothing is published, so a plan that only edits the title has nothing to disclose.
        Assert.Empty(Trailers((await f.PlanAsync(prepared, edit: "title", title: "Another title")).Json));
        Assert.DoesNotContain(PreviewLine, File.ReadAllText(prepared.File("preview.md")));

        Assert.Equal([(sha, Person)], Trailers((await f.PlanAsync(prepared, push: true)).Json));
    }

    [Fact]
    public async Task Preview_ShouldStayAsItWasWithoutTrailers()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        var prepared = await f.PrepareAsync("create");

        Assert.Empty(Trailers((await f.PlanAsync(prepared)).Json));
        Assert.DoesNotContain("trailer", File.ReadAllText(prepared.File("preview.md")));
    }

    private static (string?, string?)[] Trailers(JsonObject plan) =>
        [.. plan["co_author_trailers"]!.AsArray().Select(entry => (entry!.AsObject().Text("commit"), entry.AsObject().Text("trailer")))];
}
