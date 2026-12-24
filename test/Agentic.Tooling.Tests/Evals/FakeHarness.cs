using System.Text;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// The package-local eval runner, staged once per test class exactly as a prepared package ships it
/// (<c>eval-runners/cli/eval-runner.dll</c> beside <c>eval-runners/claude/reference.json</c>), and fake harness CLIs that
/// tests put first on <c>PATH</c>. Each fake is a sibling test project started through a command shim that names the .NET
/// host by absolute path: the runner starts harnesses with an isolated environment, which must not decide whether a
/// framework-dependent fake can find its runtime.
/// </summary>
public sealed class RunnerToolsFixture : IAsyncLifetime
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "agentic-runner-tools-" + Guid.NewGuid().ToString("N")[..12]);

    public string Tools => Path.Combine(Root, "eval-runners");

    public string Cli => Path.Combine(Tools, NativeEvalRunners.CliRelativePath);

    public async ValueTask InitializeAsync()
    {
        var assembly = await BuiltSkillApp.GetAsync("tooling/eval-runners/eval-runner.cs").ConfigureAwait(false);
        var cli = Directory.CreateDirectory(Path.GetDirectoryName(Cli)!).FullName;
        File.Copy(assembly, Path.Combine(cli, "eval-runner.dll"));
        File.Copy(Path.ChangeExtension(assembly, ".runtimeconfig.json"), Path.Combine(cli, "eval-runner.runtimeconfig.json"));
        var claude = Directory.CreateDirectory(Path.Combine(Tools, "claude")).FullName;
        File.Copy(SkillScript.Path("src/Codebelt.Agentic.Cli/Evals/Resources/eval-runners/claude/reference.json"), Path.Combine(claude, "reference.json"));
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Runs <c>dotnet cli/eval-runner.dll runner &lt;runner&gt; &lt;command&gt;</c> and parses its single JSON document.</summary>
    public async Task<JsonObject> RunAsync(string runner, string command, string? runPath, string? profilePath, IReadOnlyDictionary<string, string> environment, string workingDirectory)
    {
        var result = await RunProcessAsync(runner, command, runPath, profilePath, environment, workingDirectory).ConfigureAwait(false);
        Assert.True(result.ExitCode == 0, $"runner {runner} {command} exited {result.ExitCode}: {result.Stderr}");
        return JsonNode.Parse(result.Stdout)!.AsObject();
    }

    /// <summary>Runs the same command and returns its exit code, stdout and stderr as they are, for the stream contracts.</summary>
    internal Task<SkillScriptResult> RunProcessAsync(string runner, string command, string? runPath, string? profilePath, IReadOnlyDictionary<string, string> environment, string workingDirectory)
    {
        List<string> arguments = [Cli, "runner", runner, command];
        if (runPath is not null) arguments.AddRange(["--run", runPath, "--profile", profilePath!]);
        return SkillScript.RunAsync(DotnetHost.Resolve(), arguments, workingDirectory, environment, TestContext.Current.CancellationToken);
    }
}

internal static class FakeHarness
{
    /// <summary>The built assembly of a fake harness project, such as <c>Agentic.Tooling.FakeClaude</c> built as <c>claude.dll</c>.</summary>
    public static string Assembly(string project, string assemblyName)
    {
        // .../test/Agentic.Tooling.Tests/bin/<Configuration>/<tfm>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var testRoot = output.Parent!.Parent!.Parent!.Parent!.FullName;
        var path = Path.Combine(testRoot, project, "bin", output.Parent.Name, output.Name, assemblyName + ".dll");
        return File.Exists(path) ? path : throw new FileNotFoundException($"Build the {project} project first.", path);
    }

    private static readonly Lazy<string> MaskedHostPath = new(() => MaskSandboxLaunchers(Environment.GetEnvironmentVariable("PATH") ?? string.Empty));

    /// <summary>
    /// The host <c>PATH</c> without the OS sandbox launcher (<c>bwrap</c> on Linux, <c>sandbox-exec</c> on macOS). Recorded
    /// fakes must not run inside an OS sandbox: it confines the harness to the staged run, where the test build of the fake
    /// does not exist, so the result would depend on whether the host happens to have the launcher installed. Every other
    /// host command stays resolvable through a shadow directory of links, built once per test process.
    /// </summary>
    public static string HostPathWithoutSandbox() => MaskedHostPath.Value;

    private static string MaskSandboxLaunchers(string path)
    {
        var sandbox = OperatingSystem.IsLinux() ? "bwrap" : OperatingSystem.IsMacOS() ? "sandbox-exec" : null;
        var entries = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        if (sandbox is null || !entries.Any(entry => File.Exists(Path.Combine(entry, sandbox))))
        {
            return path;
        }

        var shadowRoot = Path.Combine(Path.GetTempPath(), $"agentic-tooling-tests-no-sandbox-{Environment.ProcessId}");
        if (Directory.Exists(shadowRoot)) Directory.Delete(shadowRoot, recursive: true);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(shadowRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
        for (var index = 0; index < entries.Length; index++)
        {
            if (!File.Exists(Path.Combine(entries[index], sandbox))) continue;
            var shadow = Directory.CreateDirectory(Path.Combine(shadowRoot, index.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
            foreach (var entry in Directory.EnumerateFileSystemEntries(entries[index]))
            {
                var name = Path.GetFileName(entry);
                if (name != sandbox) File.CreateSymbolicLink(Path.Combine(shadow, name), entry);
            }

            entries[index] = shadow;
        }

        return string.Join(Path.PathSeparator, entries);
    }

    /// <summary>Writes a command named <paramref name="command"/> into <paramref name="bin"/> that starts <paramref name="assembly"/>.</summary>
    public static void WriteShim(string bin, string command, string assembly)
    {
        Directory.CreateDirectory(bin);
        var host = DotnetHost.Resolve();
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(bin, command + ".cmd"), $"@\"{host}\" \"{assembly}\" %*\r\n", Encoding.ASCII);
            return;
        }

        var path = Path.Combine(bin, command);
        File.WriteAllText(path, $"#!/bin/sh\nexec \"{host}\" \"{assembly}\" \"$@\"\n", Encoding.ASCII);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
    }

    /// <summary>Writes a fake executable that prints a fixed line for each first argument it knows and exits 79 otherwise.</summary>
    public static void WriteFixedOutputCommand(string bin, string command, IReadOnlyList<(string Argument, string Output)> answers)
    {
        Directory.CreateDirectory(bin);
        if (OperatingSystem.IsWindows())
        {
            var lines = new List<string> { "@echo off" };
            lines.AddRange(answers.Select(a => $"if \"%~1\"==\"{a.Argument}\" (echo {a.Output} & exit /b 0)"));
            lines.Add("exit /b 79");
            File.WriteAllText(Path.Combine(bin, command + ".cmd"), string.Join("\r\n", lines) + "\r\n", Encoding.ASCII);
            return;
        }

        var script = new List<string> { "#!/bin/sh", "case \"$1\" in" };
        script.AddRange(answers.Select(a => $"'{a.Argument}') printf '%s\\n' '{a.Output}'; exit 0 ;;"));
        script.AddRange(["esac", "exit 79"]);
        var path = Path.Combine(bin, command);
        File.WriteAllText(path, string.Join("\n", script) + "\n", Encoding.ASCII);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
    }
}

/// <summary>One prepared arm: <c>run.json</c> with its <c>repo/</c>, <c>home/</c> and prompt, as preparation writes them.</summary>
internal sealed record TestRun(string Root, string Path, string Repo)
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public static TestRun Create(string iteration, string evalName, string configuration, string scenario = "normal", JsonObject? interaction = null, string scenarioFile = "claude-fake-scenario.txt")
    {
        var root = System.IO.Path.Combine(iteration, evalName, configuration);
        var repo = System.IO.Path.Combine(root, "repo");
        var home = System.IO.Path.Combine(root, "home");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(home);
        File.WriteAllText(System.IO.Path.Combine(repo, "README.md"), "# fixture", Utf8);
        File.WriteAllText(System.IO.Path.Combine(home, scenarioFile), scenario, Utf8);
        File.WriteAllBytes(System.IO.Path.Combine(root, "prompt.md"), Utf8.GetBytes("# task\r\nByte fidelity: Δ \U0001F680 ÆØÅ\r\n"));
        string? skillDirectory = null;
        string? skillHash = null;
        if (configuration == "with_skill")
        {
            var skill = System.IO.Path.Combine(root, "skill", "candidate");
            Directory.CreateDirectory(skill);
            File.WriteAllText(System.IO.Path.Combine(skill, "SKILL.md"), "---\nname: candidate\ndescription: Use when testing.\n---\n# candidate", Utf8);
            skillDirectory = "skill/candidate";
            skillHash = EvalPaths.TreeSha256Hex(skill);
        }

        var run = new JsonObject
        {
            ["schema"] = EvalSchemas.Run,
            ["evalId"] = 1,
            ["evalName"] = evalName,
            ["candidateSkillName"] = "candidate",
            ["skillName"] = configuration == "with_skill" ? "candidate" : null,
            ["iteration"] = 1,
            ["mode"] = configuration,
            ["promptFile"] = "prompt.md",
            ["workingDirectory"] = "repo",
            ["homeDirectory"] = "home",
            ["skillDirectory"] = skillDirectory,
            ["freshContextRequired"] = true,
            ["filesystemIsolationRequired"] = true,
            ["isolatedHomeRequired"] = true,
            ["gitWorkspace"] = false,
            ["inputFiles"] = new JsonArray(),
            ["fixtureHash"] = EvalPaths.TreeSha256Hex(repo),
            ["skillHash"] = skillHash,
            ["contract"] = new JsonObject
            {
                ["sandboxRoot"] = ".",
                ["workingDirectory"] = "repo",
                ["homeDirectory"] = "home",
                ["mustNotReadOutsideSandbox"] = true,
                ["mustNotExposeGlobalSkillsOrConfig"] = true,
            },
        };
        if (interaction is not null)
        {
            var interactionPath = System.IO.Path.Combine(root, "interaction.json");
            EvalPaths.WriteJsonFile(interactionPath, interaction.DeepClone());
            run["interactionFile"] = "interaction.json";
            run["interactionHash"] = EvalPaths.FileSha256Hex(interactionPath);
        }

        var path = System.IO.Path.Combine(root, "run.json");
        EvalPaths.WriteJsonFile(path, run);
        return new TestRun(root, path, repo);
    }

    public static string WriteProfile(string path, string runner, string model, string? reasoningEffort, int timeoutSeconds = 60)
    {
        EvalPaths.WriteJsonFile(path, new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionProfile,
            ["runner"] = runner,
            ["model"] = model,
            ["reasoning_effort"] = reasoningEffort,
            ["configuration_profile"] = "isolated-default",
            ["tool_profile"] = "default",
            ["timeout_seconds"] = timeoutSeconds,
            ["concurrency"] = 2,
        });
        if (runner is "codex" or "opencode") AuthorizeProfile(path);
        return path;
    }

    /// <summary>Writes the manifest beside a profile that is not the reference, recording a human request that names it.</summary>
    public static void AuthorizeProfile(string profilePath)
    {
        var profile = EvalPaths.ReadJsonNode(profilePath);
        EvalPaths.WriteJsonFile(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(profilePath)!, "manifest.json"), new JsonObject
        {
            ["execution_selection"] = new JsonObject
            {
                ["runner"] = profile["runner"]!.DeepClone(),
                ["model"] = profile["model"]!.DeepClone(),
                ["reasoning_effort"] = profile["reasoning_effort"]?.DeepClone(),
                ["authorized_profile"] = $"{profile["runner"]}/{profile["model"]}/{profile["reasoning_effort"]?.ToString() ?? EvalProfile.NoEffort}",
                ["human_request"] = $"use {profile["runner"]} with {profile["model"]} at {profile["reasoning_effort"]} effort",
            },
        });
    }
}
