#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable
#:include windows-owned-process.cs
#:include eval-readiness.cs
#:include src/EvalSchemas.cs
#:include src/EvalPaths.cs
#:include src/RunnerContracts.cs
#:include src/FakeRunner.cs

using System.Text.Json.Nodes;
using Agentic.Evals;

return EvalRunnerCli.Run(args);

internal static class EvalRunnerCli
{
    private const string Usage = "Usage: eval-runner runner fake <describe|preflight|execute> [--run <path>] [--profile <path>] [--scenario <name>]";

    public static int Run(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h")
            {
                Console.Out.WriteLine(Usage);
                return 0;
            }

            return args[0] == "runner"
                ? RunRunner(args[1..])
                : FailProtocol($"Unsupported eval-runner subcommand '{args[0]}'.");
        }
        catch (Exception ex)
        {
            return FailProtocol(ex.Message);
        }
    }

    private static int RunRunner(string[] args)
    {
        if (args.Length < 2)
        {
            return FailProtocol(Usage);
        }

        var runner = args[0].Trim().ToLowerInvariant();
        var command = args[1].Trim().ToLowerInvariant();
        string? runPath = null;
        string? profilePath = null;
        string? scenario = null;
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--run" or "-Run" when i + 1 < args.Length:
                    runPath = args[++i];
                    break;
                case "--profile" or "-Profile" when i + 1 < args.Length:
                    profilePath = args[++i];
                    break;
                case "--scenario" or "-Scenario" when i + 1 < args.Length:
                    scenario = args[++i];
                    break;
                default:
                    return FailProtocol($"Unrecognized runner argument '{args[i]}'.");
            }
        }

        if (runner != "fake")
        {
            return FailProtocol($"Runner '{runner}' is not yet routed through eval-runner.cs.");
        }

        switch (command)
        {
            case "describe":
                WriteJson(FakeRunner.Describe());
                return 0;
            case "preflight":
                if (string.IsNullOrWhiteSpace(runPath) || string.IsNullOrWhiteSpace(profilePath))
                {
                    return FailProtocol("preflight and execute require --run and --profile.");
                }

                WriteJson(FakeRunner.Preflight(RunnerContracts.ResolveRunContract(runPath), RunnerContracts.ResolveExecutionProfile(profilePath), scenario));
                return 0;
            case "execute":
                if (string.IsNullOrWhiteSpace(runPath) || string.IsNullOrWhiteSpace(profilePath))
                {
                    return FailProtocol("preflight and execute require --run and --profile.");
                }

                WriteJson(FakeRunner.Execute(RunnerContracts.ResolveRunContract(runPath), RunnerContracts.ResolveExecutionProfile(profilePath), scenario));
                return 0;
            default:
                return FailProtocol($"Unsupported runner command '{command}'.");
        }
    }

    private static void WriteJson(JsonObject value) =>
        Console.Out.WriteLine(value.ToJsonString(EvalPaths.PrettyJson));

    private static int FailProtocol(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
