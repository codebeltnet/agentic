using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

internal sealed record ProtectToolResult(int Code, string Stdout, string Stderr)
{
    public JsonObject Json => JsonNode.Parse(Stdout)!.AsObject();
}

/// <summary>
/// Isolated working repository + stateful fake GitHub CLI (<c>Agentic.Tooling.FakeGitHub</c> in
/// <c>PROTECT_TEST_STATE</c> mode) for black-box <c>git-remote-protect</c> functional and regression tests.
/// </summary>
internal sealed class GitRemoteProtectFixture : IDisposable
{
    public const string RepoSlug = "acme/widget";
    public const string RepoUrl = "https://github.com/acme/widget.git";

    public const string PrWorkflowYaml = """
        name: PR Flow
        on:
          pull_request:
            branches: [main]
        permissions:
          contents: read
        jobs:
          build:
            name: Build and test
            runs-on: ubuntu-26.04
            steps:
              - run: echo ok
          pr_quality_gate:
            if: ${{ always() }}
            name: PR quality gate
            needs: [build]
            runs-on: ubuntu-26.04
            steps:
              - run: echo gate
        """;

    public const string ReleaseWorkflowYaml = """
        name: Release Flow
        on:
          push:
            tags:
              - 'v*'
              - '!v*-*'
          workflow_dispatch:
            inputs:
              tag:
                type: string
                required: true
        permissions:
          contents: read
        jobs:
          publish_nuget:
            if: ${{ github.event_name == 'push' }}
            name: Publish NuGet
            uses: codebeltnet/jobs-nuget-push/.github/workflows/default.yml@v3
            with:
              environment: Production
        """;

    public const string DeployWorkflowYaml = """
        name: Deploy Flow
        on:
          release:
            types: [published]
          workflow_dispatch:
            inputs:
              tag:
                type: string
                required: true
        permissions:
          contents: read
        jobs:
          promote:
            name: Promote image
            runs-on: ubuntu-26.04
            environment: Production
            steps:
              - run: echo deploy
        """;

    private static readonly string FakeGitHubDirectory = LocateFakeGitHub();
    private readonly Dictionary<string, string> environment = [];
    private readonly TempDirectory workspace = new();
    private readonly string[] app;
    private readonly CancellationToken token;

    private GitRemoteProtectFixture(string[] app, CancellationToken token)
    {
        this.app = app;
        this.token = token;
    }

    public string Root => workspace.Path;

    public string Repository => Path.Combine(Root, "working-repo");

    public string State => Path.Combine(Root, "state");

    public string StateFile => Path.Combine(State, "github.json");

    public string[] Writes => File.Exists(Path.Combine(State, "writes.log")) ? File.ReadAllLines(Path.Combine(State, "writes.log")) : [];

    public JsonObject GitHubState
    {
        get => JsonNode.Parse(File.ReadAllText(StateFile))!.AsObject();
        set => File.WriteAllText(StateFile, value.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static async Task<GitRemoteProtectFixture> CreateAsync(JsonObject initialState, bool includeStandardWorkflows = true)
    {
        var fixture = new GitRemoteProtectFixture(AgenticCli.Command("git-remote-protect"), TestContext.Current.CancellationToken);
        try
        {
            await fixture.InitializeAsync(initialState, includeStandardWorkflows);
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    public static JsonObject CreateCompliantXunitStyleState() => new()
    {
        ["viewer"] = new JsonObject { ["login"] = "maintainer", ["id"] = 8550919 },
        ["repository"] = new JsonObject
        {
            ["full_name"] = RepoSlug,
            ["default_branch"] = "main",
            ["visibility"] = "public",
            ["fork"] = false,
            ["allow_merge_commit"] = false,
            ["allow_squash_merge"] = true,
            ["allow_rebase_merge"] = true,
            ["delete_branch_on_merge"] = false,
            ["permissions"] = new JsonObject { ["admin"] = true, ["maintain"] = true, ["push"] = true, ["pull"] = true },
        },
        ["collaborators"] = new JsonArray(
            new JsonObject { ["id"] = 8550919, ["login"] = "maintainer", ["role_name"] = "admin", ["permissions"] = new JsonObject { ["admin"] = true, ["push"] = true } }),
        ["rulesets"] = new JsonArray(
            new JsonObject
            {
                ["id"] = 101,
                ["name"] = "main",
                ["target"] = "branch",
                ["source_type"] = "Repository",
                ["source"] = RepoSlug,
                ["enforcement"] = "active",
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("~DEFAULT_BRANCH"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "deletion" },
                    new JsonObject { ["type"] = "non_fast_forward" },
                    new JsonObject { ["type"] = "required_linear_history" },
                    new JsonObject
                    {
                        ["type"] = "pull_request",
                        ["parameters"] = new JsonObject
                        {
                            ["required_approving_review_count"] = 0,
                            ["dismiss_stale_reviews_on_push"] = true,
                            ["require_code_owner_review"] = false,
                            ["require_last_push_approval"] = false,
                            ["required_review_thread_resolution"] = false,
                            ["allowed_merge_methods"] = new JsonArray("squash", "rebase"),
                        },
                    }),
            },
            new JsonObject
            {
                ["id"] = 102,
                ["name"] = "PR quality gate",
                ["target"] = "branch",
                ["source_type"] = "Repository",
                ["source"] = RepoSlug,
                ["enforcement"] = "active",
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("~DEFAULT_BRANCH"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "required_status_checks",
                        ["parameters"] = new JsonObject
                        {
                            ["strict_required_status_checks_policy"] = false,
                            ["do_not_enforce_on_create"] = false,
                            ["required_status_checks"] = new JsonArray(
                                new JsonObject { ["context"] = "PR quality gate", ["integration_id"] = 15368 }),
                        },
                    }),
            },
            new JsonObject
            {
                ["id"] = 103,
                ["name"] = "Immutable release tags",
                ["target"] = "tag",
                ["source_type"] = "Repository",
                ["source"] = RepoSlug,
                ["enforcement"] = "active",
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("refs/tags/v*"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "update" },
                    new JsonObject { ["type"] = "deletion" }),
            },
            new JsonObject
            {
                ["id"] = 104,
                ["name"] = "Release tag creation",
                ["target"] = "tag",
                ["source_type"] = "Repository",
                ["source"] = RepoSlug,
                ["enforcement"] = "active",
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("refs/tags/v*"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(
                    new JsonObject { ["actor_id"] = 5, ["actor_type"] = "RepositoryRole", ["bypass_mode"] = "always" }),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "creation" }),
            }),
        ["inherited_rulesets"] = new JsonArray(),
        ["effective_default_branch_rules"] = new JsonArray(),
        ["legacy_branch_protection"] = null,
        ["environments"] = new JsonArray(
            new JsonObject
            {
                ["name"] = "Production",
                ["can_admins_bypass"] = true,
                ["protection_rules"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "required_reviewers",
                        ["prevent_self_review"] = false,
                        ["reviewers"] = new JsonArray(
                            new JsonObject { ["type"] = "User", ["reviewer"] = new JsonObject { ["id"] = 8550919, ["login"] = "maintainer" } }),
                    },
                    new JsonObject { ["type"] = "branch_policy" }),
                ["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = false, ["custom_branch_policies"] = true },
            },
            new JsonObject
            {
                ["name"] = "NuGet.org",
                ["can_admins_bypass"] = true,
                ["protection_rules"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "required_reviewers",
                        ["prevent_self_review"] = false,
                        ["reviewers"] = new JsonArray(
                            new JsonObject { ["type"] = "User", ["reviewer"] = new JsonObject { ["id"] = 8550919, ["login"] = "maintainer" } }),
                    },
                    new JsonObject { ["type"] = "branch_policy" }),
                ["deployment_branch_policy"] = new JsonObject { ["protected_branches"] = false, ["custom_branch_policies"] = true },
            }),
        ["environment_branch_policies"] = new JsonObject
        {
            ["Production"] = new JsonArray(
                new JsonObject { ["id"] = 5001, ["name"] = "main", ["type"] = "branch" },
                new JsonObject { ["id"] = 5002, ["name"] = "v*", ["type"] = "tag" }),
            ["NuGet.org"] = new JsonArray(
                new JsonObject { ["id"] = 5003, ["name"] = "v*", ["type"] = "tag" }),
        },
        ["actions_permissions"] = new JsonObject { ["enabled"] = true, ["allowed_actions"] = "all", ["sha_pinning_required"] = false },
        ["actions_workflow_permissions"] = new JsonObject { ["default_workflow_permissions"] = "read", ["can_approve_pull_request_reviews"] = false },
        ["check_runs"] = new JsonArray(),
    };

    public static JsonObject CreateDriftedCuemonStyleState() => new()
    {
        ["viewer"] = new JsonObject { ["login"] = "maintainer", ["id"] = 8550919 },
        ["repository"] = new JsonObject
        {
            ["full_name"] = RepoSlug,
            ["default_branch"] = "main",
            ["visibility"] = "public",
            ["fork"] = false,
            ["allow_merge_commit"] = false,
            ["allow_squash_merge"] = true,
            ["allow_rebase_merge"] = true,
            ["delete_branch_on_merge"] = false,
            ["permissions"] = new JsonObject { ["admin"] = true, ["maintain"] = true, ["push"] = true, ["pull"] = true },
        },
        ["collaborators"] = new JsonArray(
            new JsonObject { ["id"] = 8550919, ["login"] = "maintainer", ["role_name"] = "admin", ["permissions"] = new JsonObject { ["admin"] = true, ["push"] = true } }),
        ["rulesets"] = new JsonArray(
            new JsonObject
            {
                ["id"] = 201,
                ["name"] = "main",
                ["target"] = "branch",
                ["source_type"] = "Repository",
                ["source"] = RepoSlug,
                ["enforcement"] = "active",
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("~DEFAULT_BRANCH"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(
                    new JsonObject { ["type"] = "deletion" },
                    new JsonObject { ["type"] = "non_fast_forward" },
                    new JsonObject { ["type"] = "required_linear_history" },
                    new JsonObject { ["type"] = "required_signatures" }, // Unrelated extra rule that MUST be preserved!
                    new JsonObject
                    {
                        ["type"] = "pull_request",
                        ["parameters"] = new JsonObject
                        {
                            ["required_approving_review_count"] = 0,
                            ["dismiss_stale_reviews_on_push"] = false,
                            ["require_code_owner_review"] = false,
                            ["require_last_push_approval"] = false,
                            ["required_review_thread_resolution"] = false,
                            ["allowed_merge_methods"] = new JsonArray("merge", "squash", "rebase"),
                        },
                    }),
            },
            new JsonObject
            {
                ["id"] = 202,
                ["name"] = "unrelated-docs-lock",
                ["target"] = "branch",
                ["source_type"] = "Repository",
                ["source"] = RepoSlug,
                ["enforcement"] = "active",
                ["conditions"] = new JsonObject { ["ref_name"] = new JsonObject { ["include"] = new JsonArray("refs/heads/docs/*"), ["exclude"] = new JsonArray() } },
                ["bypass_actors"] = new JsonArray(),
                ["rules"] = new JsonArray(new JsonObject { ["type"] = "deletion" }),
            }),
        ["inherited_rulesets"] = new JsonArray(),
        ["effective_default_branch_rules"] = new JsonArray(),
        ["legacy_branch_protection"] = new JsonObject
        {
            ["enforce_admins"] = new JsonObject { ["enabled"] = false },
            ["required_linear_history"] = new JsonObject { ["enabled"] = true },
            ["allow_force_pushes"] = new JsonObject { ["enabled"] = false },
            ["allow_deletions"] = new JsonObject { ["enabled"] = false },
        },
        ["environments"] = new JsonArray(
            new JsonObject
            {
                ["name"] = "copilot",
                ["can_admins_bypass"] = true,
                ["protection_rules"] = new JsonArray(),
                ["deployment_branch_policy"] = null,
            },
            new JsonObject
            {
                ["name"] = "Production",
                ["can_admins_bypass"] = false, // Stricter setting that must NOT be silently weakened to true!
                ["protection_rules"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "required_reviewers",
                        ["prevent_self_review"] = false,
                        ["reviewers"] = new JsonArray(
                            new JsonObject { ["type"] = "User", ["reviewer"] = new JsonObject { ["id"] = 8550919, ["login"] = "maintainer" } }),
                    }),
                ["deployment_branch_policy"] = null,
            }),
        ["environment_branch_policies"] = new JsonObject(),
        ["actions_permissions"] = new JsonObject { ["enabled"] = true, ["allowed_actions"] = "all", ["sha_pinning_required"] = false },
        ["actions_workflow_permissions"] = new JsonObject { ["default_workflow_permissions"] = "write", ["can_approve_pull_request_reviews"] = true },
        ["check_runs"] = new JsonArray(),
    };

    public void Mark(string name, string content = "") => File.WriteAllText(Path.Combine(State, name), content);

    public void Unmark(string name)
    {
        var path = Path.Combine(State, name);
        if (File.Exists(path)) File.Delete(path);
    }

    public void WriteRepoFile(string relativePath, string content)
    {
        var full = Path.Combine(Repository, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public async Task<ProtectToolResult> RunAsync(params string[] arguments)
    {
        var result = await StartAsync(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", [.. app, .. arguments]);
        return new(result.Code, result.Output, result.Error);
    }

    public void Dispose()
    {
        try
        {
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

    private async Task InitializeAsync(JsonObject initialState, bool includeStandardWorkflows)
    {
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(State);
        GitHubState = initialState;

        var config = Path.Combine(Root, "gitconfig");
        File.WriteAllText(config, "[user]\n\tname = Test\n\temail = test@example.invalid\n[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n[init]\n\tdefaultBranch = main\n");
        environment["GIT_CONFIG_GLOBAL"] = config;
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["PROTECT_TEST_STATE"] = State;
        environment["PATH"] = FakeGitHubDirectory + Path.PathSeparator + System.Environment.GetEnvironmentVariable("PATH");
        environment["DOTNET_ROOT"] = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;

        await GitAsync("init", "-q");
        await GitAsync("remote", "add", "origin", RepoUrl);
        if (includeStandardWorkflows)
        {
            WriteRepoFile(".github/workflows/pr.yml", PrWorkflowYaml);
            WriteRepoFile(".github/workflows/release.yml", ReleaseWorkflowYaml);
            WriteRepoFile(".github/workflows/deploy.yml", DeployWorkflowYaml);
        }

        WriteRepoFile(".gitignore", ".bot/*\n");
        await GitAsync("add", "-A");
        await GitAsync("commit", "-q", "-m", "init");
    }

    private async Task GitAsync(params string[] arguments)
    {
        var result = await StartAsync("git", arguments);
        if (result.Code != 0) throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {result.Error}");
    }

    private async Task<Git.Result> StartAsync(string executable, string[] arguments)
    {
        var startInfo = Git.CreateStartInfo(executable, Repository, arguments);
        foreach (var (key, value) in environment)
        {
            startInfo.Environment[key] = value;
        }

        return await Git.RunProcessAsync(startInfo, token);
    }

    private static string LocateFakeGitHub()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var testRoot = output.Parent!.Parent!.Parent!.Parent!.FullName;
        var directory = Path.Combine(testRoot, "Agentic.Tooling.FakeGitHub", "bin", output.Parent.Name, output.Name);
        return File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "gh.exe" : "gh"))
            ? directory
            : throw new FileNotFoundException("Build the fake GitHub CLI project first.", directory);
    }
}
