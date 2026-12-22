using System.Text.Json;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// A real delivery repository with linked worktrees, inspected by the built <c>worktree-state.cs</c> verifier as a black box.
/// Git configuration is isolated from the machine, so the user's global settings never influence a case.
/// </summary>
internal sealed class WorktreeStateFixture : IDisposable
{
    private const string Verifier = "worktree-state";
    private readonly string[] app;
    private readonly CancellationToken token;

    private WorktreeStateFixture(string[] app, CancellationToken token)
    {
        this.app = app;
        this.token = token;
    }

    public string Root { get; } = Directory.CreateTempSubdirectory("agentic-worktree-").FullName;

    public string Target => Path.Combine(Root, "delivery");

    private Dictionary<string, string> Environment => new()
    {
        ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "gitconfig"), ["GIT_CONFIG_COUNT"] = "0",
        ["GIT_AUTHOR_NAME"] = "Test Author", ["GIT_COMMITTER_NAME"] = "Test Author",
        ["GIT_AUTHOR_EMAIL"] = "test@example.invalid", ["GIT_COMMITTER_EMAIL"] = "test@example.invalid",
    };

    public static async Task<WorktreeStateFixture> CreateAsync()
    {
        var fixture = new WorktreeStateFixture(AgenticCli.Command(Verifier), TestContext.Current.CancellationToken);
        try
        {
            Directory.CreateDirectory(fixture.Target);
            File.WriteAllText(Path.Combine(fixture.Root, "gitconfig"), "[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n");
            await fixture.Git(fixture.Target, "init", "--initial-branch=trunk", "--template=");
            File.WriteAllText(Path.Combine(fixture.Target, "ports.txt"), "443,8443");
            File.WriteAllText(Path.Combine(fixture.Target, "client.txt"), "auto");
            File.WriteAllText(Path.Combine(fixture.Target, ".gitignore"), "*.local\n");
            await fixture.Change(fixture.Target, "contract.txt", "base\n");
            await fixture.Git(fixture.Target, "switch", "-c", "delivery");
            await fixture.Git(fixture.Target, "update-ref", "refs/remotes/local/trunk", await fixture.Ref("trunk"));
            await fixture.Git(fixture.Target, "symbolic-ref", "refs/remotes/local/HEAD", "refs/remotes/local/trunk");
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    public static JsonElement Source(JsonElement inspection, int index = 0) => inspection.GetProperty("sources")[index];

    public static bool InTarget(JsonElement source) => source.GetProperty("comparison").GetProperty("sourceInTarget").GetBoolean();

    public static bool Has(JsonElement array, string value) => array.EnumerateArray().Any(element => element.GetString() == value);

    public async Task<string> Add(string branch, string name, string start = "delivery")
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await Git(Target, "worktree", "add", "-b", branch, "--", path, start);
        return path;
    }

    public async Task Change(string path, string name, string value)
    {
        File.WriteAllText(Path.Combine(path, name), value);
        await Git(path, "add", "--all");
        await Git(path, "commit", "-m", $"change {name}");
    }

    public async Task Merge(string branch, string mode) =>
        await Git(Target, "merge", mode, "--no-edit", "--no-autostash", "--no-overwrite-ignore", await Ref(branch));

    public async Task<string> Ref(string branch) => (await Git(Target, "rev-parse", "--verify", $"refs/heads/{branch}")).Line;

    public Task<Git.Result> TryGit(string path, params string[] arguments) => global::Git.RunAsync(path, token, arguments, probe: true, environment: Environment);

    public async Task<Git.Result> Git(string path, params string[] arguments)
    {
        var result = await TryGit(path, arguments);
        return result.Code == 0 ? result : throw new InvalidOperationException($"git {arguments[0]} exited {result.Code}: {result.Error}");
    }

    public Task<Git.Result> Tool(params string[] arguments) => ToolWith(null, arguments);

    /// <summary>Runs the tool with extra environment variables, such as a private temporary directory.</summary>
    public async Task<Git.Result> ToolWith(IReadOnlyDictionary<string, string>? extra, params string[] arguments)
    {
        var info = global::Git.CreateStartInfo(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", Target, [.. app, .. arguments]);
        foreach (var (key, value) in Environment.Concat(extra ?? new Dictionary<string, string>()))
        {
            info.Environment[key] = value;
        }

        return await global::Git.RunProcessAsync(info, token);
    }

    public async Task<JsonElement> Inspect(params string[] selectors) => await VerifyTool(0, ["inspect", Target, .. selectors]);

    public async Task Gate(string branch, string path, string tip, string? blocker = null, string? validated = null)
    {
        var result = await VerifyTool(blocker is null ? 0 : 1, "cleanup-check", Target, "refs/heads/delivery", validated ?? await Ref("delivery"),
            $"refs/heads/{branch}", tip, path, "refs/heads/trunk");
        Assert.True(
            result.GetProperty("gitEligible").GetBoolean() == (blocker is null)
            && (blocker is null || result.GetProperty("blockers").EnumerateArray().Any(entry => entry.GetString() == blocker)),
            $"Expected {blocker ?? "eligible"} for {branch}: {result}");
    }

    public void Dispose()
    {
        try
        {
            // Git protects loose objects with the Windows ReadOnly attribute.
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", options))
            {
                file.IsReadOnly = false;
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<JsonElement> VerifyTool(int code, params string[] arguments)
    {
        var result = await Tool([.. arguments, "--quiet"]);
        Assert.True(result.Code == code, $"{arguments[0]}: expected exit {code}, got {result.Code}. {result.Output} {result.Error}");
        using var document = JsonDocument.Parse(result.Output);
        return document.RootElement.Clone();
    }
}
