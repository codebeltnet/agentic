using Codebelt.Agentic.Cli.AgentSmith;
using Codebelt.Agentic.Cli.BranchInspection;
using Codebelt.Agentic.Cli.DotnetBenchmark;
using Codebelt.Agentic.Cli.DotnetCsrun;
using Codebelt.Agentic.Cli.DotnetDocfxDigest;
using Codebelt.Agentic.Cli.DotnetNewSlnx;
using Codebelt.Agentic.Cli.DotnetNugetUpdate;
using Codebelt.Agentic.Cli.DotnetRemoteTesting;
using Codebelt.Agentic.Cli.DotnetSegregatedAssets;
using Codebelt.Agentic.Cli.DotnetTest;
using Codebelt.Agentic.Cli.GitKeepAChangelog;
using Codebelt.Agentic.Cli.GitNugetTp;
using Codebelt.Agentic.Cli.GitRemoteDeliver;
using Codebelt.Agentic.Cli.GitRemotePr;
using Codebelt.Agentic.Cli.GitRemoteProtect;
using Codebelt.Agentic.Cli.GitRemoteRelease;
using Codebelt.Agentic.Cli.GitRepoDigest;
using Codebelt.Agentic.Cli.GitVisualCommits;
using Codebelt.Agentic.Cli.GitWorktreeMerge;
using Codebelt.Agentic.Cli.Installation;
using Codebelt.Agentic.Cli.WorkflowConventions;

namespace Codebelt.Agentic.Cli.CommandLine;

/// <summary>One command: how it is dispatched and how help describes it, in one place so the two cannot drift.</summary>
/// <param name="Summary">What the command does, in one line, for a reader who knows none of the skills.</param>
/// <param name="Run">The command line, stdout result, stderr progress and exit codes belong to the command itself.</param>
/// <param name="Examples">Argument lists that follow <c>agentic</c>.</param>
internal sealed record CliCommand(string Group, string Name, string Summary, Func<string[], Task<int>> Run, params string[] Examples)
{
    /// <summary>A capability implements a skill step. The general commands explain and diagnose the tool itself.</summary>
    public bool IsCapability => Group != CommandCatalog.General;
}

/// <summary>Every command the tool dispatches, in the order help lists them.</summary>
internal static class CommandCatalog
{
    public const string General = "General";
    private const string Git = "Git and GitHub";
    private const string Releases = "Changelogs and releases";
    private const string DotNet = ".NET projects and packages";
    private const string Testing = "Testing and performance";
    private const string Documentation = "Documentation";
    private const string Agents = "Agent workflows";

    public static IReadOnlyList<CliCommand> All { get; } =
    [
        new(General, "version", "Show the running version and where it runs from", VersionCommand.RunAsync, "version"),
        new(General, "update", "Check for a newer version and show how to get it", UpdateCommand.RunAsync, "update --check"),
        new(General, "doctor", "Diagnose the version, SDK, version pins and package sources", DoctorCommand.RunAsync, "doctor", "doctor --json", "doctor --offline"),

        new(Git, "validate-commit", "Check commit subjects, squash summaries and co-author trailers", ValidateCommitCommand.RunAsync,
            "validate-commit subject --subject '✨ add a feature'", "validate-commit summary --line '✨ add a feature' --line '🐛 fix a bug'", "validate-commit trailers --commit HEAD"),
        new(Git, "inspect-branch", "Resolve what a branch contributes to its base and read that diff", InspectBranchCommand.RunAsync,
            "inspect-branch scope", "inspect-branch scope --base origin/main", "inspect-branch scope --range v1.0.0..HEAD"),
        new(Git, "git-remote-pr", "Preview and create a pull request, or update an open one", PullRequestApp.RunAsync,
            "git-remote-pr prepare --operation create --base main"),
        new(Git, "git-remote-deliver", "Inspect hosted validation and reviews, and recover or answer them", DeliverApp.RunAsync,
            "git-remote-deliver inspect --pull-request 215"),
        new(Git, "git-remote-protect", "Audit, plan and apply GitHub repository protection", ProtectApp.RunAsync,
            "git-remote-protect discover --repository owner/repo"),
        new(Git, "worktree-state", "Inspect Git worktrees and check whether one is safe to remove", WorktreeState.RunAsync,
            "worktree-state inspect .", "worktree-state inspect . feature/login"),
        new(Git, "validate-workflows", "Check GitHub Actions workflows against the Codebelt naming conventions", ValidateWorkflowsCommand.RunAsync,
            "validate-workflows", "validate-workflows --path .github/workflows/pr.yml --json"),
        new(Git, "digest", "Collect source evidence that describes a Git repository", DigestScript.RunAsync,
            "digest --repo-url https://github.com/owner/repo --output-root .bot/digests"),

        new(Releases, "resolve-release-scope", "Find which commits belong to the next changelog entry", ReleaseScopeApp.RunAsync,
            "resolve-release-scope", "resolve-release-scope --target-version 1.2.0"),
        new(Releases, "resolve-release-entity", "Classify files as added, changed or removed since a release", ResolveReleaseEntityCommand.RunAsync,
            "resolve-release-entity --base-commit v1.1.0 --entity-path src/App/App.csproj --section Added"),
        new(Releases, "collect-release-evidence", "Collect and verify the GitHub evidence behind release notes", CollectReleaseEvidenceCommand.RunAsync,
            "collect-release-evidence collect owner/repo v1.1.0 v1.2.0 --output evidence.json", "collect-release-evidence verify evidence.json draft.md"),
        new(Releases, "nuget-tp", "Inventory how workflows publish to NuGet.org", arguments => Task.FromResult(PublishingAudit.Run(arguments)),
            "nuget-tp ."),

        new(DotNet, "nuget-update", "Audit and update NuGet package versions", NuGetUpdateCommand.RunAsync,
            "nuget-update audit . --outdated-only", "nuget-update update . --yolo --dry-run"),
        new(DotNet, "resolve-package-versions", "Resolve current package versions for a scaffold template", ResolvePackageVersionsCommand.RunAsync,
            "resolve-package-versions --target-framework net10.0 --template-path assets/shared/Directory.Packages.props"),
        new(DotNet, "restore-missing-shared-assets", "Restore scaffold files that a skill installer left out", RestoreMissingSharedAssetsCommand.RunAsync,
            "restore-missing-shared-assets --skill-root ~/.claude/skills/dotnet-new-lib-slnx --dry-run"),
        new(DotNet, "segregate-assets", "Plan and verify serving ASP.NET Core static assets separately", SegregateAssetsProgram.RunAsync,
            "segregate-assets inspect", "segregate-assets verify --run-publish"),
        new(DotNet, "repair-roslyn-multiproject-artifacts", "Find and repair merge artifacts left by Roslyn code fixes", arguments => Task.FromResult(RepairRoslynArtifactsCommand.Run(arguments)),
            "repair-roslyn-multiproject-artifacts --path src", "repair-roslyn-multiproject-artifacts --path src --apply"),

        new(Testing, "dotnet-test", "Inspect xUnit projects and verify test host migrations", DotnetTestCommand.RunAsync,
            "dotnet-test inspect --project-path test/App.Tests/App.Tests.csproj"),
        new(Testing, "remote-test", "Run .NET tests in a Docker environment", RemoteTestProgram.RunAsync,
            "remote-test list", "remote-test run --project test/App.Tests/App.Tests.csproj"),
        new(Testing, "check-benchmark-requirements", "Check whether a repository is ready for BenchmarkDotNet", CheckBenchmarkRequirementsCommand.RunAsync,
            "check-benchmark-requirements --repo-root ."),
        new(Testing, "sample-tools", "Prepare C# samples for verified execution", SampleToolsCommand.RunAsync,
            "sample-tools identity --manifest-file sample.json", "sample-tools resolve-engine"),

        new(Documentation, "docfx", "Validate DocFX documentation for .NET public APIs", arguments => Task.FromResult(DocfxCommand.Run(arguments)),
            "docfx --repo-root .", "docfx --build-api-model --validate-samples --verify-docfx-build"),
        new(Documentation, "docfx-agents", "Maintain the documentation block in AGENTS.md", arguments => Task.FromResult(DocfxAgentsCommand.Run(arguments)),
            "docfx-agents --check"),

        new(Agents, "skill-evaluations", "Compare agent results with and without a skill", global::Agentic.Tooling.Evals.SkillEvaluationsCommand.RunAsync,
            "skill-evaluations discover", "skill-evaluations run --skill my-skill"),
    ];

    public static CliCommand? Find(string name) => All.FirstOrDefault(command => command.Name == name);

    /// <summary>The one command whose name is within two edits of <paramref name="name"/>, or <see langword="null"/> when none or several are.</summary>
    public static CliCommand? Closest(string name)
    {
        var ranked = All.Select(command => (Command: command, Distance: Distance(name, command.Name))).Where(entry => entry.Distance <= 2).OrderBy(entry => entry.Distance).ToArray();
        return ranked.Length == 1 || (ranked.Length > 1 && ranked[0].Distance < ranked[1].Distance) ? ranked[0].Command : null;
    }

    private static int Distance(string left, string right)
    {
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var i = 1; i <= left.Length; i++)
        {
            var current = new int[right.Length + 1];
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
            }

            previous = current;
        }

        return previous[right.Length];
    }
}
