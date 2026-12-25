using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.CommandLine;

namespace Codebelt.Agentic.Cli;

internal static class Program
{
    // agentic <command> [arguments]: each capability keeps the command line, stdout result, stderr progress and exit codes
    // of the skill script it replaces. Skills run it as: dnx Codebelt.Agentic.Cli --yes -- <capability> ...
    private static Task<int> Main(string[] args)
    {
        // A prepared evaluation package ships this assembly as eval-runner.dll.
        var isEvalRunner = Path.GetFileName(typeof(Program).Assembly.Location) == "eval-runner.dll";
        BackgroundThrottling.Initialize(isEvalRunner ? "eval-runner" : "agentic");
        return isEvalRunner ? global::Agentic.Evals.EvalRunnerCli.RunAsync(args) : RootCommand.RunAsync(args);
    }
}
