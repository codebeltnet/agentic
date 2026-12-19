using System.Reflection;
using Codebelt.Agentic.Cli.AgentSmith;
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
using Codebelt.Agentic.Cli.GitRemotePr;
using Codebelt.Agentic.Cli.GitRemoteProtect;
using Codebelt.Agentic.Cli.GitRemoteRelease;
using Codebelt.Agentic.Cli.GitRepoDigest;
using Codebelt.Agentic.Cli.GitVisualCommits;
using Codebelt.Agentic.Cli.GitWorktreeMerge;
using Codebelt.Agentic.Cli.WorkflowConventions;

namespace Codebelt.Agentic.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (Path.GetFileName(typeof(global::Agentic.Evals.EvalRunnerCli).Assembly.Location) == "eval-runner.dll") return await global::Agentic.Evals.EvalRunnerCli.RunAsync(args);

        // agentic <capability> [arguments]: each capability keeps the command line, stdout result, stderr progress and exit codes
        // of the skill script it replaces. Skills run it as: dnx Codebelt.Agentic.Cli --yes -- <capability> ...
        var capabilities = new SortedDictionary<string, Func<string[], Task<int>>>(StringComparer.Ordinal)
        {
            ["check-benchmark-requirements"] = CheckBenchmarkRequirementsCommand.RunAsync,
            ["collect-release-evidence"] = CollectReleaseEvidenceCommand.RunAsync,
            ["digest"] = DigestScript.RunAsync,
            ["docfx"] = arguments => Task.FromResult(DocfxCommand.Run(arguments)),
            ["docfx-agents"] = arguments => Task.FromResult(DocfxAgentsCommand.Run(arguments)),
            ["dotnet-test"] = DotnetTestCommand.RunAsync,
            ["git-remote-pr"] = PullRequestApp.RunAsync,
            ["git-remote-protect"] = ProtectApp.RunAsync,
            ["nuget-tp"] = arguments => Task.FromResult(PublishingAudit.Run(arguments)),
            ["nuget-update"] = NuGetUpdateCommand.RunAsync,
            ["remote-test"] = RemoteTestProgram.RunAsync,
            ["repair-roslyn-multiproject-artifacts"] = arguments => Task.FromResult(RepairRoslynArtifactsCommand.Run(arguments)),
            ["resolve-package-versions"] = ResolvePackageVersionsCommand.RunAsync,
            ["resolve-release-entity"] = ResolveReleaseEntityCommand.RunAsync,
            ["resolve-release-scope"] = ReleaseScopeApp.RunAsync,
            ["restore-missing-shared-assets"] = RestoreMissingSharedAssetsCommand.RunAsync,
            ["skill-evaluations"] = global::Agentic.Tooling.Evals.SkillEvaluationsCommand.RunAsync,
            ["sample-tools"] = SampleToolsCommand.RunAsync,
            ["segregate-assets"] = SegregateAssetsProgram.RunAsync,
            ["validate-commit"] = ValidateCommitCommand.RunAsync,
            ["validate-workflows"] = ValidateWorkflowsCommand.RunAsync,
            ["worktree-state"] = WorktreeState.RunAsync,
        };

        if (args is [var name, ..] && capabilities.TryGetValue(name, out var run))
        {
            return await run(args[1..]);
        }

        if (args is ["--version"])
        {
            await Console.Out.WriteLineAsync(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
            return 0;
        }

        await Console.Error.WriteLineAsync($"""
            usage: agentic <capability> [arguments]
                   agentic --version
            capabilities: {string.Join(", ", capabilities.Keys)}
            """);
        return args is [] or ["help" or "--help" or "-h"] ? 0 : 2;
    }
}
