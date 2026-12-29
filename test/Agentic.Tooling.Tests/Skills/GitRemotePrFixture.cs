using System.Text.Json.Nodes;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>One run of the built git-remote-pr tool.</summary>
internal sealed record PrToolResult(int Code, string Stdout, string Stderr)
{
    public JsonObject Json => JsonNode.Parse(Stdout)!.AsObject();
}

internal static class PrJson
{
    public static string? Text(this JsonObject value, string name) => PullRequestRules.Text(value[name]);

    public static bool Flag(this JsonObject value, string name) => PullRequestRules.Flag(value[name]);
}

/// <summary>The scratch workspace of one <c>prepare</c> run.</summary>
internal sealed class PreparedPr(string directory, JsonObject json)
{
    public JsonObject Json { get; } = json;

    public JsonObject Evidence => JsonNode.Parse(System.IO.File.ReadAllText(File("evidence.json")))!.AsObject();

    public string ApprovalId => JsonNode.Parse(System.IO.File.ReadAllText(File("plan.json")))!.AsObject().Text("approval_id")!;

    public string File(string name) => Path.Combine(directory, name);

    /// <summary>Writes the changes of a targeted description edit.</summary>
    public void Quote(params (string Old, string New)[] changes) =>
        System.IO.File.WriteAllText(File("changes.json"), new JsonArray([.. changes.Select(change => (JsonNode)new JsonObject { ["old"] = change.Old, ["new"] = change.New })]).ToJsonString());

    public void SetThemes(Func<string, string> theme)
    {
        var evidence = Evidence;
        foreach (var file in PullRequestRules.Files(evidence))
        {
            file["theme"] = theme(file.Text("path")!);
        }

        System.IO.File.WriteAllText(File("evidence.json"), evidence.ToJsonString(PullRequestRules.Indented));
    }
}

/// <summary>
/// One isolated working repository, bare remote and fake GitHub state for the built git-remote-pr tool, run as a black box.
/// The fake GitHub CLI (<c>Agentic.Tooling.FakeGitHub</c>, built as <c>gh</c>) is first on <c>PATH</c>, so no case
/// reaches GitHub; it answers from <see cref="State"/>, where marker files switch on its failure modes.
/// </summary>
internal sealed class GitRemotePrFixture : IDisposable
{
    public const string Branch = "v0.10.2/service-update";
    public const string Title = "V0.10.2/service update";
    public const string Url = "https://github.com/acme/widget.git";
    public const string ForkUrl = "https://github.com/acme/widget-fork.git";
    public const string Body = "This pull request updates the behavior.\n\n**Behavior:**\n\n- Updates the committed changes.";

    public const string HumanTitle = "Service update, reworded by a maintainer";
    public const string HumanBody = "Written by a maintainer.\r\n\r\n## Rollout\r\n\r\nDeploy on Tuesday.\r\n\r\nKnown issue: teh cache is cold.";

    private static readonly string FakeGitHubDirectory = LocateFakeGitHub();
    private readonly Dictionary<string, string> environment = [];
    private readonly TempDirectory workspace = new();
    private readonly string[] app;
    private readonly CancellationToken token;

    private GitRemotePrFixture(string[] app, CancellationToken token)
    {
        this.app = app;
        this.token = token;
    }

    public string Root => workspace.Path;

    public string Repository => Path.Combine(Root, "working repo");

    public string Bare => Path.Combine(Root, "remote.git");

    public string BareUrl => new Uri(Bare).AbsoluteUri;

    public string State => Path.Combine(Root, "state");

    public string[] Writes => File.Exists(Path.Combine(State, "writes.log")) ? File.ReadAllLines(Path.Combine(State, "writes.log")) : [];

    public JsonObject PullRequest
    {
        get => JsonNode.Parse(File.ReadAllText(Path.Combine(State, "pr.json")))!.AsObject();
        set => File.WriteAllText(Path.Combine(State, "pr.json"), value.ToJsonString());
    }

    public static async Task<GitRemotePrFixture> CreateAsync()
    {
        var fixture = new GitRemotePrFixture(AgenticCli.Command("git-remote-pr"), TestContext.Current.CancellationToken);
        try
        {
            await fixture.InitializeAsync();
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    /// <summary>A published branch whose pull request a maintainer has since reworded, labeled and assigned to someone else.</summary>
    public static async Task<GitRemotePrFixture> CreateOpenAsync()
    {
        var f = await CreateAsync();
        await f.PlanAndExecuteAsync(await f.PrepareAsync("open"));
        var pr = f.PullRequest;
        pr["title"] = HumanTitle;
        pr["body"] = HumanBody;
        pr["assignees"] = new JsonArray(new JsonObject { ["login"] = "maintainer" });
        pr["labels"] = new JsonArray(new JsonObject { ["name"] = "needs-rollout" });
        pr["milestone"] = new JsonObject { ["title"] = "Next" };
        pr["requested_reviewers"] = new JsonArray(new JsonObject { ["login"] = "colleague" });
        f.PullRequest = pr;
        File.Delete(Path.Combine(f.State, "writes.log"));
        return f;
    }

    public static string Editorial(GitRemotePrFixture f) => Editorial(f.PullRequest);

    public static string Editorial(JsonObject pr) => string.Join('\n', new[] { "title", "body", "assignees", "labels", "milestone", "requested_reviewers" }.Select(name => pr[name]!.ToJsonString()));

    public void Mark(string name, string content = "") => File.WriteAllText(Path.Combine(State, name), content);

    /// <summary>Activates a FakeGitHub fault only after a subsequent write is recorded, simulating a post-write verification failure.</summary>
    public void MarkAfterWrite(string name, string? payload = null)
    {
        var baseline = Writes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Mark($"post-{name}", payload is null ? baseline : $"{baseline}|{payload}");
    }

    public void Unmark(string name)
    {
        File.Delete(Path.Combine(State, name));
        File.Delete(Path.Combine(State, $"post-{name}"));
    }

    public void Write(string path, string content)
    {
        var full = Path.Combine(Repository, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    /// <summary>A colleague pushes a commit from another clone, so this repository does not have it.</summary>
    public async Task<string> PushFromAnotherCloneAsync(string file)
    {
        var other = Path.Combine(Root, "other clone");
        await GitAsync("clone", "-q", "-b", Branch, Bare, other);
        await File.WriteAllTextAsync(Path.Combine(other, file), "from a colleague", token);
        await GitAsync("-C", other, "add", "-A");
        await GitAsync("-C", other, "commit", "-q", "-m", "Work by a colleague");
        await GitAsync("-C", other, "push", "-q", "origin", "HEAD");
        return await GitAsync("-C", other, "rev-parse", "HEAD");
    }

    public async Task CommitAsync(string subject, string? body = null)
    {
        await GitAsync("add", "-A");
        string[] details = body is null ? [] : ["-m", body];
        await GitAsync(["commit", "-q", "-m", subject, .. details]);
    }

    public async Task AddGuideAsync()
    {
        Write("guide.md", "review guide");
        await CommitAsync("Document review flow");
    }

    public Task<Git.Result> TryGitAsync(params string[] arguments) => StartAsync("git", arguments);

    public async Task<string> GitAsync(params string[] arguments)
    {
        var result = await TryGitAsync(arguments);
        return result.Code == 0 ? result.Output.Trim() : throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {result.Error}");
    }

    public async Task<string> RemoteShaAsync(string branch = Branch) => (await GitAsync("ls-remote", "--heads", "origin", $"refs/heads/{branch}")).Split('\t')[0];

    public async Task<PrToolResult> RunAsync(params string[] arguments)
    {
        var result = await StartAsync(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", [.. app, .. arguments]);
        return new(result.Code, result.Output, result.Error);
    }

    /// <summary>Runs <c>git-remote-deliver inspect</c> in the same repository, against the same fake GitHub.</summary>
    public Task<PrToolResult> InspectAsync(params string[] options) => InspectWithEnvironmentAsync(new Dictionary<string, string>(), options);

    public async Task<PrToolResult> InspectWithEnvironmentAsync(IReadOnlyDictionary<string, string> extra, params string[] options)
    {
        var result = await StartAsync(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", [.. AgenticCli.Command("git-remote-deliver"), "inspect", .. options], extra);
        return new(result.Code, result.Output, result.Error);
    }

    /// <summary>Runs the tool with extra variables, such as the repository variables a Git hook exports.</summary>
    public async Task<PrToolResult> RunWithEnvironmentAsync(IReadOnlyDictionary<string, string> extra, params string[] arguments)
    {
        var result = await StartAsync(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", [.. app, .. arguments], extra);
        return new(result.Code, result.Output, result.Error);
    }

    /// <summary>What a user would ask for here: to change the open pull request, or to create one when there is none.</summary>
    private string Operation => File.Exists(Path.Combine(State, "pr.json")) ? "update" : "create";

    public async Task<PreparedPr> PrepareAsync(string name, Func<string, string>? theme = null, bool published = false)
    {
        var directory = Path.Combine(Root, name);
        string[] scope = published ? ["--published"] : [];
        var result = await RunAsync(["prepare", "--operation", Operation, "-OutputDirectory", directory, .. scope]);
        Assert.True(result.Code == 0, $"prepare '{name}': {result.Stdout}");
        var prepared = new PreparedPr(directory, result.Json);
        prepared.SetThemes(theme ?? (_ => "Behavior"));
        File.WriteAllText(prepared.File("body.md"), Body);
        return prepared;
    }

    public async Task RejectPrepareAsync(string name, params string[] texts)
    {
        var result = await RunAsync("prepare", "--operation", Operation, "-OutputDirectory", Path.Combine(Root, name));
        Assert.True(result.Code != 0 && texts.All(result.Stdout.Contains), $"prepare '{name}' must fail with '{string.Join("', '", texts)}': {result.Stdout}");
    }

    /// <summary>Plans a creation with the default title and body. An open pull request gets only the fields of <paramref name="edit"/>, and local commits only with <paramref name="push"/>.</summary>
    /// <remarks>A <c>description</c> edit applies the changes that <see cref="PreparedPr.Quote"/> wrote.</remarks>
    public async Task<PrToolResult> PlanAsync(PreparedPr prepared, bool allowFailure = false, string? edit = null, string title = Title, bool push = false)
    {
        var fields = edit?.Split(',') ?? [];
        var create = prepared.Evidence.Text("action") == "CREATE";
        string[] scope = edit is null ? [] : ["--edit", edit];
        string[] pushOption = push ? ["--push"] : [];
        string[] titleOption = create || fields.Contains("title") ? ["-Title", title] : [];
        string[] bodyOption = create || fields.Contains("full-description") ? ["-BodyFile", prepared.File("body.md")] : [];
        string[] changesOption = fields.Contains("description") ? ["-ChangesFile", prepared.File("changes.json")] : [];
        var result = await RunAsync(["plan", "-EvidenceFile", prepared.File("evidence.json"), .. pushOption, .. scope, .. titleOption, .. bodyOption, .. changesOption]);
        Assert.True(allowFailure || result.Code == 0, $"plan: {result.Stdout}");
        return result;
    }

    public async Task<string> PlanFileAsync(PreparedPr prepared)
    {
        await PlanAsync(prepared);
        return await File.ReadAllTextAsync(prepared.File("plan.json"), token);
    }

    public Task<PrToolResult> ExecuteAsync(PreparedPr prepared, string id) => RunAsync("execute", "-PlanFile", prepared.File("plan.json"), "-ApprovalId", id);

    public async Task<PrToolResult> PlanAndExecuteAsync(PreparedPr prepared, bool allowFailure = false, string? edit = null, string title = Title, bool push = false)
    {
        await PlanAsync(prepared, edit: edit, title: title, push: push);
        var result = await ExecuteAsync(prepared, prepared.ApprovalId);
        Assert.True(allowFailure || result.Code == 0, $"execute: {result.Stdout}");
        return result;
    }

    public void Dispose()
    {
        try
        {
            // Git protects loose objects with the ReadOnly attribute on Windows.
            if (Directory.Exists(Root))
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        workspace.Dispose();
    }

    internal static string LocateFakeGitHub()
    {
        // .../test/Agentic.Tooling.Tests/bin/<Configuration>/<tfm>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var testRoot = output.Parent!.Parent!.Parent!.Parent!.FullName;
        var directory = Path.Combine(testRoot, "Agentic.Tooling.FakeGitHub", "bin", output.Parent.Name, output.Name);
        return File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "gh.exe" : "gh"))
            ? directory
            : throw new FileNotFoundException("Build the fake GitHub CLI project first.", directory);
    }

    private async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(State);
        var config = Path.Combine(Root, "gitconfig");
        // No user configuration, and no automatic maintenance in any of the throwaway repositories.
        File.WriteAllText(config, "[user]\n\tname = Not The GitHub User\n\temail = test@example.invalid\n[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n[receive]\n\tautogc = false\n[init]\n\tdefaultBranch = main\n[core]\n\tautocrlf = false\n");
        environment["GIT_CONFIG_GLOBAL"] = config;
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["PR_TEST_STATE"] = State;
        environment["PR_TEST_REPO"] = Repository;
        environment["PATH"] = FakeGitHubDirectory + Path.PathSeparator + System.Environment.GetEnvironmentVariable("PATH");
        environment["DOTNET_ROOT"] = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;
        await GitAsync("init", "-q", "--bare", Bare);
        await GitAsync("init", "-q");
        Write("a.txt", "base");
        await CommitAsync("base");
        await GitAsync("remote", "add", "origin", Url);
        await GitAsync("config", $"url.{BareUrl}.insteadOf", Url);
        await GitAsync("push", "-q", "-u", "origin", "main");
        await GitAsync("switch", "-q", "-c", Branch);
        Write("a.txt", "feature");
        await CommitAsync("Improve feature", "Changes actual behavior");
    }

    private async Task<Git.Result> StartAsync(string executable, string[] arguments, IReadOnlyDictionary<string, string>? extra = null)
    {
        var startInfo = Git.CreateStartInfo(executable, Repository, arguments);
        foreach (var (key, value) in environment.Concat(extra ?? new Dictionary<string, string>()))
        {
            startInfo.Environment[key] = value;
        }

        return await Git.RunProcessAsync(startInfo, token);
    }
}
