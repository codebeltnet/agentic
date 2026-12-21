using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Fast in-process tests of <see cref="EvalPreparationCommand"/>, <see cref="EvalPrerequisites"/>,
/// <see cref="EvalPaths"/>, and <see cref="EvalManifestPaths"/>.
/// Never invokes a real AI CLI or model API.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EvalPreparationTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string RepoRoot = SkillScript.RepositoryRoot;

    [Fact]
    public void BuildRunnerPrompt_ShouldComputeExactPhaseOneAllowancesAndFailClosedContracts()
    {
        using var temp = new TempDirectory();
        var manifestEvals = new List<JsonObject>();
        for (var evalId = 1; evalId <= 3; evalId++)
        {
            var evalName = $"eval-{evalId:d2}";
            var metadataPath = Path.Combine(temp.Path, evalName, "eval-metadata.json");
            EvalPaths.WriteJsonFile(metadataPath, new JsonObject
            {
                ["interaction"] = new JsonObject
                {
                    ["turns"] = new JsonArray(
                        new JsonObject { ["role"] = "user", ["content"] = "first" },
                        new JsonObject { ["role"] = "user", ["content"] = "second" }),
                },
            });
            manifestEvals.Add(new JsonObject { ["metadata"] = $"{evalName}/eval-metadata.json" });
        }

        var opencode = new ExecutionSelection("opencode", "opencode/muse-spark-1.2-contributor-free", "OpenCode", "Custom", null);
        var codex = new ExecutionSelection("codex", "fixture-model", "Codex CLI", "Custom", "high");
        var claude = new ExecutionSelection("claude", "claude-fixture-model", "Claude Code", "Custom", "high");

        var handoff = EvalPreparationCommand.BuildRunnerPrompt(temp.Path, 1, manifestEvals, opencode, requestedConcurrency: 2, perArmTimeoutSeconds: 900);
        Assert.Contains("evaluation is incomplete and a fresh package/code fix is required", handoff, StringComparison.Ordinal);
        Assert.Contains("Never patch package-local runner code", handoff, StringComparison.Ordinal);
        Assert.Contains("delete orchestration state", handoff, StringComparison.Ordinal);
        Assert.Contains("delete execution results", handoff, StringComparison.Ordinal);
        Assert.Contains("delete or replace `execution-freeze.json`", handoff, StringComparison.Ordinal);
        Assert.Contains("rerun Phase 1", handoff, StringComparison.Ordinal);
        Assert.Contains("manually broaden a capability check", handoff, StringComparison.Ordinal);
        Assert.Contains($"dotnet \"{Path.Combine(temp.Path, "tools", "eval-runners", "cli", "eval-runner.dll")}\" fanout --iteration", handoff, StringComparison.Ordinal);
        Assert.Contains("package-computed Phase 1 allowance", handoff, StringComparison.Ordinal);
        Assert.Contains("must be started exactly once", handoff, StringComparison.Ordinal);
        Assert.Contains("If execution is interrupted and no valid `execution-freeze.json` exists", handoff, StringComparison.Ordinal);
        Assert.Contains("eval-runner.dll\" grading skeleton", handoff, StringComparison.Ordinal);
        Assert.Contains("eval-runner.dll\" grading validate --iteration", handoff, StringComparison.Ordinal);
        Assert.Contains("eval-runner.dll\" bridge --iteration", handoff, StringComparison.Ordinal);
        Assert.Contains("eval-runner.dll\" finalize --iteration", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("pwsh", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain(".ps1", handoff, StringComparison.Ordinal);
        Assert.Contains("Write `grading.json`, then validate it before finalization", handoff, StringComparison.Ordinal);
        Assert.Contains("Grading validation is retryable; finalization is not", handoff, StringComparison.Ordinal);
        Assert.Contains("only after grading validation succeeds", handoff, StringComparison.Ordinal);
        Assert.Contains("allowance of 6240 seconds", handoff, StringComparison.Ordinal);
        Assert.Contains("6 arm(s) × 120-second fixed model-free runner preflight timeout = 720-second serial preflight allowance", handoff, StringComparison.Ordinal);
        Assert.Contains("5490-second execution allowance across 3 batch(es) at concurrency 2", handoff, StringComparison.Ordinal);
        Assert.Contains("2 scripted user turn(s) × profile.timeout_seconds 900 + 30 seconds runner grace", handoff, StringComparison.Ordinal);
        Assert.Contains("+ 30 seconds orchestration grace", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("max(120, profile.timeout_seconds + runner grace)", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("5580-second serial preflight allowance", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("control-runner-owned-phase1.ps1", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("WaitSeconds", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("SAME controller command again", handoff, StringComparison.Ordinal);

        var concurrencyThree = EvalPreparationCommand.BuildRunnerPrompt(temp.Path, 1, manifestEvals, opencode, requestedConcurrency: 3, perArmTimeoutSeconds: 900);
        Assert.Contains("allowance of 4410 seconds", concurrencyThree, StringComparison.Ordinal);
        Assert.Contains("execution allowance across 2 batch(es) at concurrency 3", concurrencyThree, StringComparison.Ordinal);

        var codexHandoff = EvalPreparationCommand.BuildRunnerPrompt(temp.Path, 1, manifestEvals, codex, requestedConcurrency: 2, perArmTimeoutSeconds: 900);
        Assert.Contains("allowance of 6945 seconds", codexHandoff, StringComparison.Ordinal);
        Assert.Contains("900 + 235 seconds Codex preflight/discovery/startup + 30 seconds runner grace", codexHandoff, StringComparison.Ordinal);

        var claudeHandoff = EvalPreparationCommand.BuildRunnerPrompt(temp.Path, 1, manifestEvals, claude, requestedConcurrency: 2, perArmTimeoutSeconds: 900);
        Assert.Contains("allowance of 6870 seconds", claudeHandoff, StringComparison.Ordinal);
        Assert.Contains("900 + 210 seconds Claude Code preflight/projection/session purge + 30 seconds runner grace", claudeHandoff, StringComparison.Ordinal);
    }

    [Fact]
    public void EvalPaths_ShouldEnforceContainmentAndCaseInsensitiveTreeHashOrder()
    {
        using var temp = new TempDirectory();
        Assert.Throws<InvalidOperationException>(() => EvalPaths.AssertSafeRelativePath("../escape", "test"));
        Assert.Throws<InvalidOperationException>(() => EvalPaths.AssertSafeRelativePath("/abs/path", "test"));
        Assert.Throws<InvalidOperationException>(() => EvalPaths.AssertSafeRelativePath("C:\\win\\path", "test"));

        var inside = temp.File("sub/file.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
        File.WriteAllText(inside, "hello");
        Assert.True(EvalPaths.IsPathInside(temp.Path, inside));
        Assert.False(EvalPaths.IsPathInside(temp.Path, Path.GetDirectoryName(temp.Path)!));

        // Verify OrdinalIgnoreCase sort places uppercase README.md after 'a.txt' and before 'z.txt'
        File.WriteAllText(temp.File("a.txt"), "a");
        File.WriteAllText(temp.File("README.md"), "r");
        File.WriteAllText(temp.File("z.txt"), "z");
        var integrity = EvalPaths.GetPackageTreeIntegrity(temp.Path);
        Assert.Equal(4, integrity.FileCount);
        Assert.Equal(64, integrity.Sha256.Length);
    }

    [Fact]
    public async Task EvalPrerequisites_DownloadShouldFailWhenTheBodyStallsAfterTheHeaders()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var release = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            var request = new byte[4096];
            _ = await stream.ReadAsync(request, ct);
            var headers = "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\nContent-Type: application/octet-stream\r\n\r\npartial"u8.ToArray();
            await stream.WriteAsync(headers, ct);
            await stream.FlushAsync(ct);
            try { await Task.Delay(Timeout.Infinite, release.Token); } catch (OperationCanceledException) { }
        }, ct);

        using var temp = new TempDirectory();
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EvalPrerequisites.DownloadAsync(http, $"http://127.0.0.1:{port}/tool.zip", temp.File("tool.zip"), TimeSpan.FromMilliseconds(500), ct));
        await release.CancelAsync();
        await server;

        Assert.Contains("did not finish within", error.Message, StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"The stalled download was not bounded: {watch.Elapsed}");
        Assert.False(File.Exists(temp.File("tool.zip")));
    }

    [Fact]
    public async Task EvalPrerequisites_ShouldValidateHttpsAndStageRestoreProbe()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Throws<InvalidOperationException>(() => EvalPrerequisites.AssertPublicHttpsSource("http://example.com/file"));
        Assert.Throws<InvalidOperationException>(() => EvalPrerequisites.AssertPublicHttpsSource("https://user:pass@example.com/file"));
        Assert.Throws<InvalidOperationException>(() => EvalPrerequisites.AssertPublicHttpsSource("https://example.com/file?token=1"));
        Assert.Throws<InvalidOperationException>(() => EvalPrerequisites.AssertPublicHttpsSource("https://example.com/file#frag"));
        EvalPrerequisites.AssertPublicHttpsSource("https://example.com/releases/file.zip");

        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "repo"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "home"));
        var requirements = new JsonObject
        {
            ["executables"] = new JsonArray("dotnet"),
            ["restore"] = new JsonObject
            {
                ["framework"] = "net10.0",
                ["packages"] = new JsonArray(),
            },
        };

        var staged = await EvalPrerequisites.InitializeAsync(requirements, temp.Path, "readiness-test", RepoRoot, ct);
        Assert.NotNull(staged);
        var probes = staged!["probes"]!.AsArray().OfType<JsonObject>().Select(p => p["id"]?.GetValue<string>()).ToList();
        Assert.Contains("nuget-restore", probes);
        Assert.Contains("dotnet-build", probes);
        Assert.True(File.Exists(Path.Combine(temp.Path, "home", "restore-probe", "Probe.csproj")));
        Assert.True(File.Exists(Path.Combine(temp.Path, "home", "restore-probe", "Probe.cs")));
    }

    [Fact]
    public async Task RunAsync_ShouldPrepareIsolatedPackageRejectUnrunCollectAndRejectUnsafeOutputRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var catalogPath = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalogPath, """
            {
              "models": [
                { "id": "gpt-6-luna", "display_name": "GPT-6 Luna", "availability": "paid", "operation": "language" }
              ]
            }
            """, ct);

        // Placeholder skill-creator assets: preparation only copies them, and the test must not depend on a local install.
        var skillCreator = temp.File("skill-creator");
        foreach (var relative in EvalPreparationCommand.SkillCreatorEvalFiles)
        {
            var asset = Path.Combine(skillCreator, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(asset)!);
            await File.WriteAllTextAsync(asset, $"fixture {relative}", ct);
        }

        // Model without a runner must fail without creating a package
        var missingRoot = Path.Combine(temp.Path, "missing-selection");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var missingExit = await EvalPreparationCommand.RunAsync(new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot,
            Skill = "dotnet-strong-name-signing",
            Evals = [1],
            OutputRoot = missingRoot,
            Model = "custom-model",
            ModelCatalogPath = catalogPath,
        }, stdout, stderr, ct);
        Assert.Equal(1, missingExit);
        Assert.Contains("requires --runner", stderr.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(missingRoot));

        // In-repo path outside .bot/ must be refused
        var unsafeRoot = Path.Combine(RepoRoot, $"unsafe-eval-test-{Guid.NewGuid():N}");
        stdout = new StringWriter();
        stderr = new StringWriter();
        var unsafeExit = await EvalPreparationCommand.RunAsync(new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot,
            Skill = "dotnet-strong-name-signing",
            Evals = [1],
            OutputRoot = unsafeRoot,
            Runner = "codex",
            ModelCatalogPath = catalogPath,
        }, stdout, stderr, ct);
        Assert.Equal(1, unsafeExit);
        Assert.Contains("Eval packages inside this repository must live under .bot/.", stderr.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(unsafeRoot));

        // Valid prepare outside repo
        var outRoot = Path.Combine(temp.Path, "pkg");
        stdout = new StringWriter();
        stderr = new StringWriter();
        var prepExit = await EvalPreparationCommand.RunAsync(new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot,
            Skill = "dotnet-strong-name-signing",
            Evals = [1],
            OutputRoot = outRoot,
            Runner = "codex",
            ModelCatalogPath = catalogPath,
            SkillCreatorPath = skillCreator,
        }, stdout, stderr, ct);
        Assert.True(prepExit == 0, stderr.ToString());


        var iterationDir = Path.Combine(outRoot, "iteration-1");
        Assert.True(File.Exists(Path.Combine(iterationDir, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(iterationDir, "execution-profile.json")));
        Assert.Contains(Path.Combine(iterationDir, "RUN-THIS.prompt.md"), stdout.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(iterationDir, "RUN-THIS.prompt.md")));
        Assert.False(File.Exists(Path.Combine(iterationDir, "execution-freeze.json")));
        Assert.True(File.Exists(Path.Combine(iterationDir, "README.md")));

        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(iterationDir, "manifest.json"), ct));
        Assert.Equal(EvalSchemas.Package, manifest.RootElement.GetProperty("schema").GetString());
        Assert.Equal("codex", manifest.RootElement.GetProperty("execution_selection").GetProperty("runner").GetString());
        Assert.Equal("gpt-6-luna", manifest.RootElement.GetProperty("execution_selection").GetProperty("model").GetString());

        // The package ships eval-runner.cs prebuilt, and its runtime configuration carries no path of this machine.
        var runnerTools = Path.Combine(iterationDir, "tools", "eval-runners");
        Assert.Empty(Directory.GetFiles(runnerTools, "*.ps1", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(runnerTools, "tests")));
        var cli = Path.Combine(runnerTools, "cli", "eval-runner.dll");
        var runtimeConfig = await File.ReadAllTextAsync(Path.Combine(runnerTools, "cli", "eval-runner.runtimeconfig.json"), ct);
        Assert.DoesNotContain("EntryPointFilePath", runtimeConfig, StringComparison.Ordinal);
        Assert.DoesNotContain(RepoRoot, runtimeConfig, StringComparison.OrdinalIgnoreCase);
        var resolved = await SkillScript.RunAsync("dotnet", [cli, "resolve", "codex", "--root", runnerTools], temp.Path, null, ct);
        Assert.True(resolved.ExitCode == 0, resolved.Stderr);
        var resolution = JsonNode.Parse(resolved.Stdout)!.AsObject();
        Assert.Equal(NativeEvalRunners.CliRelativePath, resolution["path"]!.GetValue<string>());
        Assert.Equal(RunnerResolver.NativeEntrypoint, resolution["entrypoint"]!.GetValue<string>());
        var refused = await SkillScript.RunAsync("dotnet", [cli, "resolve", "../codex", "--root", runnerTools], temp.Path, null, ct);
        Assert.Equal(2, refused.ExitCode);
        Assert.Equal(string.Empty, refused.Stdout);
        Assert.Contains("is not a safe package-local runner name", refused.Stderr, StringComparison.Ordinal);

        // Collect on unrun package must fail closed and write only diagnostic comparison.md
        stdout = new StringWriter();
        stderr = new StringWriter();
        var collectExit = await EvalPreparationCommand.RunAsync(new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot,
            CollectResults = iterationDir,
        }, stdout, stderr, ct);
        Assert.Equal(1, collectExit);
        Assert.True(File.Exists(Path.Combine(iterationDir, "comparison.md")));
        Assert.False(File.Exists(Path.Combine(iterationDir, "report.html")));
        Assert.False(File.Exists(Path.Combine(iterationDir, "benchmark.json")));
        Assert.False(File.Exists(Path.Combine(iterationDir, "benchmark.md")));
    }
}
