using System.Text;
using System.Text.Json;
using Agentic.Evals;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.Installation;

namespace Agentic.Tooling.Evals;

internal static class SkillEvaluationsCommand
{
    private const string Usage = """
        agentic skill-evaluations discover [--changed [--base-ref <commit>]]
        agentic skill-evaluations models [--runner claude|codex|opencode]
        agentic skill-evaluations verify --previous <iteration> --skill <name|directory> [same selection options]
        agentic skill-evaluations resume --iteration <directory>
        agentic skill-evaluations prepare|run --skill <name|directory> [--definitions <json>] [--eval <id>]...
            [--runner claude|codex|opencode] [--model <id>] [--reasoning-effort <effort>]
            [--authorized-profile <runner>/<model>/<effort|default> --human-request <text>]
            [--output-root <external-directory>] [--concurrency <count>] [--timeout-seconds <seconds>] [--cli-version <version>]
        Without profile options, the repository reference profile runs. Any other runner, model or effort needs
        --authorized-profile with exactly the profile the human asked for, such as codex/gpt-6-luna/high, and
        --human-request with the human's own sentence. The first must equal the selected profile. The second is
        recorded for audit and cannot prove consent. Never write it on the human's behalf or add other content.
        A skill that runs Codebelt.Agentic.Cli is evaluated with the CLI that runs this command, and the package records which
        one that is. Inside an Agentic checkout it must be that checkout's build; --cli-version <version> names the running
        package to evaluate with it on purpose.
        run and resume start model sessions that cost usage. discover, models, prepare and verify run no evaluation.
        resume completes an evaluation whose workers finished but whose grading did not. It keeps the workers and every
        validated grade, and starts a session only for each grading operation that is still open.
        Exit codes: 0 finished, 1 failed or incomplete, 2 usage error.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is [] or ["--help" or "-h" or "help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var token = cancellation.Token;
            var root = Environment.CurrentDirectory;
            if (args[0] == "models")
            {
                var runner = CommandArguments.Parse(args[1..], ["runner"], []).Single("runner") ?? "claude";
                return await HarnessModelsCommand.RunAsync(new(runner, null, null, false, root), Console.Out, Console.Error, token);
            }

            if (args[0] == "discover")
            {
                var discovery = CommandArguments.Parse(args[1..], ["baseref"], ["changed"]);
                var paths = discovery.Has("changed") || discovery.Single("baseref") != null
                    ? await ChangedAsync(root, discovery.Single("baseref"), token)
                    : Local(root).Concat(Installed()).Distinct().ToArray();
                Console.WriteLine(JsonSerializer.Serialize(paths.Select(path => new { name = TryName(path), path, definitions = Definitions(path) })));
                return 0;
            }

            if (args[0] == "resume")
            {
                var iteration = CommandArguments.Parse(args[1..], ["iteration"], []).Required("iteration");
                if (!Directory.Exists(iteration)) throw new UsageException("--iteration must name the iteration directory of an evaluation.");
                return await AutomatedEvaluation.ResumeAsync(iteration, token);
            }

            if (args[0] is not ("prepare" or "run" or "verify")) throw new UsageException($"Unknown command '{args[0]}'.");
            var options = CommandArguments.Parse(args[1..],
                ["previous", "skill", "definitions", "eval", "runner", "model", "reasoningeffort", "authorizedprofile", "humanrequest", "cliversion", "outputroot", "concurrency", "timeoutseconds"], [], repeatable: ["eval"]);
            var previous = args[0] == "verify" ? options.Required("previous") : null;
            if (previous == null && options.Single("previous") != null) throw new UsageException("--previous requires verify.");
            var directory = Resolve(root, options.Required("skill"));
            var definitions = options.Single("definitions") ?? Definitions(directory);
            if (definitions == null) throw new UsageException("Supply --definitions <file> with evals containing id, prompt, expected_output and expectations.");
            definitions = EvalPaths.ResolveRealPath(definitions);
            if (EvalPaths.IsPathInside(directory, definitions) && !EvalPaths.IsPathInside(Path.Combine(directory, "evals"), definitions)
                && definitions != Path.Combine(directory, "evals.json"))
                throw new UsageException("Keep custom grading definitions outside the candidate tree or under evals/.");
            var output = options.Single("outputroot") is { } path ? EvalPaths.ResolveRealPath(path) : Directory.CreateTempSubdirectory("skill-evaluations-").FullName;
            foreach (var source in new[] { root, directory })
            {
                var boundary = new DirectoryInfo(source);
                while (boundary != null && !Path.Exists(Path.Combine(boundary.FullName, ".git"))) boundary = boundary.Parent;
                if (EvalPaths.IsPathInside(EvalPaths.ResolveRealPath(boundary?.FullName ?? source), output))
                    throw new UsageException("Choose an output directory outside the source workspace.");
            }

            var request = new EvalPreparationOptions
            {
                ResolveSkill = name => Resolve(root, name), PackageFactory = (_, skill, version, cancel) => AgenticCliPackage.ResolveAsync(ToolInstallation.Current, AppContext.BaseDirectory, skill, version, cancel),
                Version = options.Single("cliversion"),
                RepositoryRoot = root, SkillDirectory = directory, Skill = Name(directory), Definitions = definitions,
                OutputRoot = output, Iteration = 1, Runner = options.Single("runner") ?? "claude",
                Model = options.Single("model"), ReasoningEffort = options.Single("reasoningeffort"),
                AuthorizedProfile = options.Single("authorizedprofile"), HumanRequest = options.Single("humanrequest"),
                Evals = options.All("eval").Select(int.Parse).ToArray(),
                Concurrency = options.Number("concurrency", 16, 1, 256), ConcurrencyExplicit = options.Single("concurrency") != null,
                TimeoutSeconds = options.Number("timeoutseconds", 900, 1, 86400),
            };
            var execute = args[0] == "run";
            var status = await EvalPreparationCommand.RunAsync(request, execute || previous != null ? Console.Error : Console.Out, Console.Error, token);
            if (status != 0) return status;
            if (previous != null) return AutomatedEvaluation.Verify(Path.Combine(output, "iteration-1"), previous);
            if (!execute) return 0;
            status = await AutomatedEvaluation.RunAsync(Path.Combine(output, "iteration-1"), token);
            if (status != 0) await Console.Error.WriteLineAsync($"The evaluation is incomplete. {EvalProfilePolicy.StopGuidance}");
            return status;
        }
        catch (IncompleteGradingException error)
        {
            await Console.Error.WriteLineAsync($"{error.Message}\nTo grade only these operations, run: skill-evaluations resume --iteration <directory>, with the iteration directory of this evaluation.");
            return 1;
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync(error.Message);
            if (error is UsageException) await Console.Error.WriteLineAsync("For the options, run: skill-evaluations --help");
            return error is ArgumentException ? 2 : 1;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static string? Definitions(string path) =>
        new[] { Path.Combine(path, "evals", "evals.json"), Path.Combine(path, "evals.json") }.FirstOrDefault(File.Exists);

    private static string Name(string path) => EvalPreparationCommand.GetCandidateSkillName(path, Path.GetFileName(path), File.ReadAllText(Path.Combine(path, "SKILL.md")));

    private static string? TryName(string path)
    {
        try { return Name(path); }
        catch (InvalidOperationException) { return null; }
    }

    private static string Resolve(string root, string value)
    {
        if (File.Exists(Path.Combine(value, "SKILL.md"))) return Path.TrimEndingDirectorySeparator(EvalPaths.ResolveRealPath(value));
        foreach (var candidates in new[] { Local(root), Installed() })
        {
            var matches = candidates.Where(path => Path.GetFileName(path) == value || TryName(path) == value).Distinct().Take(2).ToArray();
            if (matches.Length > 1) throw new UsageException($"Ambiguous skill '{value}'. Specify its directory.");
            if (matches.Length == 1) return matches[0];
        }

        throw new UsageException($"Cannot find '{value}'. Specify a directory containing SKILL.md.");
    }

    private static IEnumerable<string> Local(string root)
    {
        if (File.Exists(Path.Combine(root, "SKILL.md")))
        {
            yield return root;
            yield break;
        }

        foreach (var child in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (Path.GetFileName(child) is ".git" or ".trash" or ".bot" or "node_modules" or "bin" or "obj" or ".venv") continue;
            foreach (var skill in Local(child)) yield return skill;
        }
    }

    private static IEnumerable<string> Installed()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var location in new[] { ".agents/skills", ".claude/skills", ".codex/skills", ".config/opencode/skills", ".gemini/antigravity-cli/skills" })
        {
            var path = Path.GetFullPath(Path.Combine(home, location));
            if (Directory.Exists(path)) foreach (var skill in Local(path)) yield return skill;
        }
    }

    private static async Task<string[]> ChangedAsync(string root, string? baseline, CancellationToken token)
    {
        async Task<string[]> Git(params string[] args)
        {
            var output = new StringBuilder();
            var result = await ChildProcess.RunAsync(new("git", args, root, Timeout: TimeSpan.FromSeconds(30)),
                (line, error) => { if (!error) output.Append(line); }, null, token);
            if (result.ExitCode != 0) throw new UsageException("Git discovery failed. Check the workspace and base revision.");
            return output.ToString().Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }

        var paths = await Git("ls-files", "-z", "--modified", "--others", "--exclude-standard");
        var staged = await Git("diff", "--relative", "--cached", "--name-only", "-z");
        var committed = baseline == null ? [] : await Git("diff", "--relative", "--name-only", "-z", "--end-of-options", $"{baseline}...HEAD", "--");
        var files = paths.Concat(staged).Concat(committed).Select(Path.GetFullPath).ToArray();
        return Local(root).Where(skill => files.Any(file => EvalPaths.IsPathInside(skill, file))).ToArray();
    }
}
