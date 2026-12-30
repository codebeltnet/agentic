using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// An open pull request in the stateful fake GitHub (<c>DELIVER_TEST_STATE</c>) for the built <c>git-remote-deliver</c> tool, run as
/// a black box. Tests change <see cref="GitHub"/> before a run; every write lands in <see cref="Writes"/>.
/// </summary>
internal sealed class GitRemoteDeliverFixture : IDisposable
{
    public static readonly string Head = new('a', 40);
    public static readonly string TestMerge = new('b', 40);
    private static readonly string FakeGitHubDirectory = GitRemotePrFixture.LocateFakeGitHub();
    private readonly TempDirectory workspace = new();

    public JsonObject GitHub { get; private set; } = new()
    {
        ["pull_request"] = new JsonObject
        {
            ["number"] = 7,
            ["html_url"] = "https://github.com/acme/widget/pull/7",
            ["state"] = "open",
            ["title"] = "Human title",
            ["user"] = new JsonObject { ["login"] = "maintainer" },
            ["head"] = new JsonObject { ["ref"] = "feature", ["sha"] = Head, ["repo"] = new JsonObject { ["full_name"] = "acme/widget", ["owner"] = new JsonObject { ["login"] = "acme" } } },
            ["base"] = new JsonObject { ["ref"] = "main", ["sha"] = new string('c', 40) },
            ["mergeable"] = true,
            ["mergeable_state"] = "clean",
            ["merge_commit_sha"] = TestMerge,
        },
        ["branch"] = new JsonObject { ["commit"] = new JsonObject { ["sha"] = new string('d', 40) }, ["protection"] = new JsonObject() },
        ["rules"] = new JsonArray(),
        ["check_runs"] = new JsonObject(),
        ["statuses"] = new JsonObject(),
        ["runs"] = new JsonArray(),
        ["jobs"] = new JsonArray(),
        ["threads"] = new JsonArray(),
        ["errors"] = new JsonObject(),
    };

    public string[] Writes => File.Exists(workspace.File("writes.log")) ? File.ReadAllLines(workspace.File("writes.log")) : [];

    public static JsonObject Check(string name, string? conclusion, long appId = 15368) => new()
    {
        ["name"] = name,
        ["status"] = conclusion is null ? "in_progress" : "completed",
        ["conclusion"] = conclusion,
        ["app"] = new JsonObject { ["id"] = appId },
        ["details_url"] = "https://github.com/acme/widget/actions/runs/50/job/51",
    };

    public static JsonObject Comment(long id, string login, string type, string body = "Finding") => new()
    {
        ["fullDatabaseId"] = $"{id}",
        ["body"] = body,
        ["author"] = new JsonObject { ["login"] = login, ["__typename"] = type },
    };

    /// <summary>Open pull requests with the head branch of the selected one, each from the named repository.</summary>
    public static JsonArray CreatePullRequests(params (int Number, string Repository)[] pullRequests) => new([.. pullRequests.Select(pullRequest => (JsonNode)new JsonObject
    {
        ["number"] = pullRequest.Number,
        ["head"] = new JsonObject { ["ref"] = "feature", ["repo"] = new JsonObject { ["full_name"] = pullRequest.Repository } },
    })]);

    public void Require(params string[] contexts) => GitHub["rules"]!.AsArray().Add(new JsonObject
    {
        ["type"] = "required_status_checks",
        ["parameters"] = new JsonObject { ["required_status_checks"] = new JsonArray([.. contexts.Select(context => (JsonNode)new JsonObject { ["context"] = context, ["integration_id"] = 15368 })]) },
    });

    public void Report(string sha, params JsonObject[] checks) => GitHub["check_runs"]![sha] = new JsonArray([.. checks]);

    public void AddRun(long id, int attempt, string status = "completed", string? sha = null) => GitHub["runs"]!.AsArray().Add(new JsonObject
    {
        ["id"] = id,
        ["workflow_id"] = 1,
        ["name"] = "CI",
        ["event"] = "pull_request",
        ["head_branch"] = "feature",
        ["head_repository"] = new JsonObject { ["full_name"] = "acme/widget" },
        ["pull_requests"] = PullRequests(7),
        ["head_sha"] = sha ?? Head,
        ["run_attempt"] = attempt,
        ["status"] = status,
        ["conclusion"] = status == "completed" ? "failure" : null,
    });

    public static JsonArray PullRequests(params int[] numbers) => new([.. numbers.Select(number => (JsonNode)new JsonObject { ["number"] = number, ["url"] = $"https://api.github.com/repos/acme/widget/pulls/{number}" })]);

    /// <summary>A job that took one minute.</summary>
    public void AddJob(long id, long run, int attempt, string name, string conclusion, string startedAt, string? endedIn = null) => GitHub["jobs"]!.AsArray().Add(new JsonObject
    {
        ["id"] = id,
        ["run_id"] = run,
        ["run_attempt"] = attempt,
        ["name"] = name,
        ["conclusion"] = conclusion,
        ["started_at"] = startedAt,
        ["completed_at"] = DateTimeOffset.Parse(startedAt, CultureInfo.InvariantCulture).AddMinutes(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["steps"] = endedIn is null ? new JsonArray() : new JsonArray(new JsonObject { ["name"] = "Set up job", ["conclusion"] = "success" }, new JsonObject { ["name"] = endedIn, ["conclusion"] = conclusion }),
    });

    public void AddThread(string id, params JsonObject[] comments) => GitHub["threads"]!.AsArray().Add(new JsonObject
    {
        ["id"] = id,
        ["isResolved"] = false,
        ["viewerCanReply"] = true,
        ["viewerCanResolve"] = true,
        ["comments"] = new JsonObject { ["totalCount"] = comments.Length, ["nodes"] = new JsonArray([.. comments]) },
    });

    public async Task<JsonObject> InspectAsync(params string[] options)
    {
        var result = await RunAsync(["inspect", "--pull-request", "7", .. options]);
        Assert.True(result.Code == 0, result.Stdout);
        Assert.Empty(Writes);
        return result.Json;
    }

    public Task<PrToolResult> RetryAsync(params string[] options) => RunAsync(["retry", .. Target, .. options]);

    /// <param name="version">The assessed version, or <see langword="null"/> for the thread as it is up to <paramref name="lastComment"/>.</param>
    public Task<PrToolResult> ResolveAsync(string thread, long lastComment, string? version = null) =>
        RunAsync(["resolve", .. Target, "--thread", thread, "--last-comment", $"{lastComment}", "--thread-version", version ?? Version(thread, lastComment)]);

    public Task<PrToolResult> ReplyAsync(string thread, long lastComment, string body = "Intentional: the contract returns null here.", string? version = null)
    {
        File.WriteAllText(workspace.File("reply.md"), body);
        return RunAsync(["reply", .. Target, "--thread", thread, "--last-comment", $"{lastComment}", "--thread-version", version ?? Version(thread, lastComment), "--body-file", workspace.File("reply.md")]);
    }

    public string Version(string thread, long lastComment)
    {
        var nodes = GitHub["threads"]!.AsArray().FirstOrDefault(item => (string)item!["id"]! == thread)?["comments"]!["nodes"]!.AsArray().OfType<JsonObject>().ToArray() ?? [];
        return DeliverRules.GetVersion(nodes.Take(Array.FindIndex(nodes, node => (string)node["fullDatabaseId"]! == $"{lastComment}") + 1));
    }

    /// <summary>Lets the state change after <paramref name="endpoint"/> was read <paramref name="reads"/> times, as another person or agent would.</summary>
    public void Race(string endpoint, int reads, JsonObject then) => GitHub["races"] = new JsonObject { [endpoint] = new JsonObject { ["reads"] = reads, ["then"] = then } };

    private static string[] Target => ["--repository", "acme/widget", "--pull-request", "7", "--expected-head", Head];

    /// <summary>Asserts a refusal that names <paramref name="reason"/> and left GitHub alone.</summary>
    public void AssertRefused(PrToolResult result, string reason)
    {
        Assert.Equal(1, result.Code);
        Assert.StartsWith("ERROR:", result.Stdout, StringComparison.Ordinal);
        Assert.Contains(reason, result.Stdout, StringComparison.Ordinal);
        Assert.Empty(Writes);
    }

    public string PathOf(string name) => workspace.File(name);

    public async Task<PrToolResult> RunAsync(params string[] arguments)
    {
        var result = await Git.RunProcessAsync(CreateStartInfo(arguments), TestContext.Current.CancellationToken);
        GitHub = JsonNode.Parse(File.ReadAllText(workspace.File("github.json")))!.AsObject();
        return new(result.Code, result.Output, result.Error);
    }

    public ProcessStartInfo CreateStartInfo(params string[] arguments)
    {
        File.WriteAllText(workspace.File("github.json"), GitHub.ToJsonString());
        var startInfo = Git.CreateStartInfo(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", workspace.Path, [.. AgenticCli.Command("git-remote-deliver"), .. arguments]);
        startInfo.Environment["DELIVER_TEST_STATE"] = workspace.Path;
        startInfo.Environment["PATH"] = FakeGitHubDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        startInfo.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;
        return startInfo;
    }

    public void Dispose() => workspace.Dispose();
}
