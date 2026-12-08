#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property PublishAot=false
#:property Nullable=enable
#:property ImplicitUsings=enable
#:property DebugType=none
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include ProgressFile.cs
#:include ProgressWriter.cs
#:include eval-readiness.cs
#:include src/EvalSchemas.cs
#:include src/EvalPaths.cs
#:include src/RunnerContracts.cs
#:include src/RunnerResolver.cs
#:include src/EvalManifestPaths.cs
#:include src/RunnerEnvironment.cs
#:include src/RunnerProgress.cs
#:include src/ProbeEnvironment.cs
#:include src/PackageIntegrity.cs
#:include src/EvalOrchestration.cs
#:include src/ExecutionFreeze.cs
#:include src/NativeResultRecorder.cs
#:include src/RunnerOwnedFanout.cs
#:include src/FanoutProcess.cs
#:include src/PreflightSummary.cs
#:include src/FakeRunner.cs

using System.Text.Json.Nodes;
using Agentic.Evals;

return await EvalRunnerCli.RunAsync(args);

internal static class EvalRunnerCli
{
    private const string Usage = """
        Usage:
          eval-runner resolve <runner> --root <eval-runner-tools-directory>
          eval-runner freeze --iteration <directory> [--state <relative-path>]
          eval-runner write-freeze --iteration <directory> [--path <relative-path>]
          eval-runner verify-freeze --iteration <directory> [--path <relative-path>] [--require-orchestration-state]
          eval-runner record-native-result --runner <name> --run <path> --profile <path> --native-result <path> --output <path> --tools-root <directory>
          eval-runner fanout --iteration <directory>
          eval-runner runner fake <describe|preflight|execute> [--run <path>] [--profile <path>] [--scenario <name>]
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h")
            {
                Console.Out.WriteLine(Usage);
                return 0;
            }

            return args[0] switch
            {
                "resolve" => Resolve(args[1..]),
                "freeze" => await FreezeAsync(ReadOptions(args[1..], ["--iteration", "--state"], [])).ConfigureAwait(false),
                "write-freeze" => WriteFreeze(ReadOptions(args[1..], ["--iteration", "--path"], [])),
                "verify-freeze" => VerifyFreeze(ReadOptions(args[1..], ["--iteration", "--path"], ["--require-orchestration-state"])),
                "record-native-result" => await RecordNativeResultAsync(ReadOptions(args[1..],
                    ["--runner", "--run", "--profile", "--native-result", "--output", "--tools-root"], [])).ConfigureAwait(false),
                "fanout" => await FanoutAsync(ReadOptions(args[1..], ["--iteration"], [])).ConfigureAwait(false),
                "runner" => RunRunner(args[1..]),
                _ => FailProtocol($"Unsupported eval-runner subcommand '{args[0]}'."),
            };
        }
        catch (Exception ex)
        {
            return FailProtocol(ex.Message);
        }
    }

    private static int Resolve(string[] args)
    {
        if (args.Length != 3 || args[1] is not ("--root" or "-Root"))
        {
            return FailProtocol(Usage);
        }

        WriteJson(RunnerResolver.Resolve(args[0], Path.GetFullPath(args[2])), indented: false);
        return 0;
    }

    /// <summary>
    /// Closes Phase 1 for an orchestrator-owned package by writing its execution freeze once: every worker must be
    /// terminal, the runner tools unchanged and the runner identity proven (ports <c>freeze-execution-evidence.ps1</c>).
    /// </summary>
    private static async Task<int> FreezeAsync(Dictionary<string, string?> options)
    {
        var iteration = EvalPaths.ResolveRealPath(Required(options, "--iteration"));
        var stateRelative = options.GetValueOrDefault("--state") ?? ExecutionFreeze.OrchestrationStateFileName;
        EvalPaths.AssertSafeRelativePath(stateRelative, "orchestration state path");
        var statePath = EvalManifestPaths.ResolveDeclaredPath(iteration, stateRelative, "orchestration state", "File", requireExists: true);
        var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
        var freezeRelative = PackageIntegrity.JsonText(manifest["execution_freeze"]);
        if (string.IsNullOrWhiteSpace(freezeRelative))
        {
            throw new InvalidOperationException("manifest.json must declare execution_freeze.");
        }

        var freezePath = ExecutionFreeze.GetPath(iteration, freezeRelative);
        if (File.Exists(freezePath) || Directory.Exists(freezePath))
        {
            throw new InvalidOperationException(
                $"Execution integrity failure: execution-freeze.json already exists at '{freezePath}'; refusing to re-freeze raw evidence. Requires fresh Phase 1 execution.");
        }

        PackageIntegrity.AssertRunnerToolsIntegrity(iteration, manifest);
        var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, manifest).ConfigureAwait(false);
        var plan = EvalOrchestration.CreatePlan(iteration, manifest, identity.Profile.Profile, identity.Descriptor);
        EvalOrchestration.AssertPlanContract(plan);
        var state = EvalPaths.ReadJsonNode(statePath).AsObject();
        if (!string.Equals(PackageIntegrity.JsonText(state["schema"]), EvalOrchestration.StateSchema, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Execution freeze requires a valid orchestration-state.json.");
        }

        if ((state["pending_worker_ids"] as JsonArray)?.Count is > 0 || (state["active"] as JsonObject)?.Count is > 0)
        {
            throw new InvalidOperationException("Execution freeze requires every orchestration worker to be terminal.");
        }

        var records = EvalManifestPaths.GetRunRecords(iteration, manifest);
        var completed = state["completed"] as JsonObject ?? [];
        if (completed.Count != records.Count)
        {
            throw new InvalidOperationException("Execution freeze requires one terminal orchestration record per manifest arm.");
        }

        foreach (var record in records)
        {
            var workerId = EvalOrchestration.WorkerId(record);
            if (!completed.ContainsKey(workerId))
            {
                throw new InvalidOperationException($"Execution freeze is missing terminal worker '{workerId}'.");
            }

            var status = PackageIntegrity.JsonText((completed[workerId] as JsonObject)?["status"]);
            if (!EvalOrchestration.TerminalStatuses.Contains(status, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Execution freeze cannot close non-terminal worker '{workerId}'.");
            }
        }

        var concurrency = EvalOrchestration.AssertConcurrency(plan, state);
        var freeze = ExecutionFreeze.Create(iteration, manifest, identity.Profile);
        freezePath = ExecutionFreeze.Write(iteration, freeze, freezeRelative);
        var freezeHash = EvalPaths.FileSha256Hex(freezePath);
        state["execution_freeze"] = new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionFreeze,
            ["path"] = Path.GetRelativePath(iteration, freezePath).Replace('\\', '/'),
            ["sha256"] = freezeHash,
        };
        EvalPaths.WriteJsonFile(statePath, state);
        WriteJson(new JsonObject
        {
            ["schema"] = "codebeltnet/agentic/eval-execution-freeze-summary/1",
            ["status"] = "frozen",
            ["execution_freeze"] = freezePath,
            ["execution_freeze_sha256"] = freezeHash,
            ["executions"] = records.Count,
            ["concurrency"] = concurrency,
        });
        return 0;
    }

    /// <summary>
    /// Writes the freeze document only, for a caller that already proved every worker terminal and owns the
    /// orchestration state, such as the runner-owned fan-out. The caller records the returned reference in its state.
    /// </summary>
    private static int WriteFreeze(Dictionary<string, string?> options)
    {
        var iteration = EvalPaths.ResolveRealPath(Required(options, "--iteration"));
        var relativePath = options.GetValueOrDefault("--path") ?? ExecutionFreeze.DefaultRelativePath;
        var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
        var profile = RunnerContracts.ResolveExecutionProfile(Path.Combine(iteration, "execution-profile.json"));
        var path = ExecutionFreeze.Write(iteration, ExecutionFreeze.Create(iteration, manifest, profile), relativePath);
        WriteJson(new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionFreeze,
            ["path"] = Path.GetRelativePath(iteration, path).Replace('\\', '/'),
            ["full_path"] = path,
            ["sha256"] = EvalPaths.FileSha256Hex(path),
        }, indented: false);
        return 0;
    }

    /// <summary>Verifies the freeze and every frozen raw result and artifact; prints the Phase 1 aggregate.</summary>
    private static int VerifyFreeze(Dictionary<string, string?> options)
    {
        var verification = ExecutionFreeze.Verify(
            Required(options, "--iteration"),
            options.GetValueOrDefault("--path") ?? ExecutionFreeze.DefaultRelativePath,
            options.ContainsKey("--require-orchestration-state"));
        WriteJson(new JsonObject
        {
            ["schema"] = "codebeltnet/agentic/eval-execution-freeze-verification/1",
            ["status"] = "verified",
            ["execution_freeze"] = verification.Path,
            ["aggregate"] = verification.Aggregate?.DeepClone(),
            ["phase_one_success"] = verification.PhaseOneSuccess,
        }, indented: false);
        return 0;
    }

    private static async Task<int> RecordNativeResultAsync(Dictionary<string, string?> options)
    {
        var summary = await NativeResultRecorder.RecordAsync(
            Required(options, "--runner"), Required(options, "--run"), Required(options, "--profile"),
            Required(options, "--native-result"), Required(options, "--output"), Required(options, "--tools-root")).ConfigureAwait(false);
        WriteJson(summary, indented: false);
        return 0;
    }

    private static async Task<int> FanoutAsync(Dictionary<string, string?> options)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += handler;
        try
        {
            var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(Required(options, "--iteration"), cancellation.Token).ConfigureAwait(false);
            WriteJson(summary, indented: false);
            return exitCode;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static Dictionary<string, string?> ReadOptions(string[] args, string[] valued, string[] flags)
    {
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (valued.Contains(args[i], StringComparer.Ordinal) && i + 1 < args.Length)
            {
                options[args[i]] = args[++i];
            }
            else if (flags.Contains(args[i], StringComparer.Ordinal))
            {
                options[args[i]] = null;
            }
            else
            {
                throw new ArgumentException($"Unrecognized argument '{args[i]}'.{Environment.NewLine}{Usage}");
            }
        }

        return options;
    }

    private static string Required(Dictionary<string, string?> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"{name} is required.{Environment.NewLine}{Usage}");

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

    private static void WriteJson(JsonObject value, bool indented = true) =>
        Console.Out.WriteLine(indented ? value.ToJsonString(EvalPaths.PrettyJson) : value.ToJsonString());

    private static int FailProtocol(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
