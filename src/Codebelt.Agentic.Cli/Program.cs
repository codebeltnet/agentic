using Codebelt.Agentic.Cli.CommandLine;

namespace Codebelt.Agentic.Cli;

internal static class Program
{
    // agentic <command> [arguments]: each capability keeps the command line, stdout result, stderr progress and exit codes
    // of the skill script it replaces. Skills run it as: dnx Codebelt.Agentic.Cli --yes -- <capability> ...
    private static Task<int> Main(string[] args) =>
        Path.GetFileName(typeof(global::Agentic.Evals.EvalRunnerCli).Assembly.Location) == "eval-runner.dll"
            ? global::Agentic.Evals.EvalRunnerCli.RunAsync(args)
            : RootCommand.RunAsync(args);
}
