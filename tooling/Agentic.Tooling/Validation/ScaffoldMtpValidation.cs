using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// End-to-end scaffold MTP regression tests for <c>dotnet-new-app-slnx</c> and <c>dotnet-new-lib-slnx</c>,
/// replacing <c>test/regression-drivers/test-scaffold-mtp.ps1</c>.
/// </summary>
internal static partial class ScaffoldMtpValidation
{
    private static readonly Dictionary<string, string> FixedVersions = new(StringComparer.Ordinal)
    {
        ["{CODEBELT_EXTENSIONS_XUNIT_APP_VERSION}"] = "12.0.1",
        ["{XUNIT_V3_VERSION}"] = "4.0.1",
        ["{XUNIT_V3_RUNNER_CONSOLE_VERSION}"] = "4.0.1",
        ["{XUNIT_RUNNER_VISUALSTUDIO_VERSION}"] = "4.0.0",
        ["{CODEBELT_COVERLET_MTP_VERSION}"] = "10.1.0",
        ["{MICROSOFT_TESTING_EXTENSIONS_HANGDUMP_VERSION}"] = "2.4.1",
        ["{MICROSOFT_NET_TEST_SDK_VERSION}"] = "18.10.1",
        ["{MINVER_VERSION}"] = "8.0.0",
        ["{CODEBELT_BOOTSTRAPPER_WEB_VERSION}"] = "5.2.2",
        ["{CODEBELT_BOOTSTRAPPER_CONSOLE_VERSION}"] = "5.2.2",
        ["{CODEBELT_BOOTSTRAPPER_WORKER_VERSION}"] = "5.2.2",
        ["{MICROSOFT_ASPNETCORE_OPENAPI_VERSION}"] = "10.0.12",
        ["{MICROSOFT_ASPNETCORE_MVC_RAZOR_RUNTIMECOMPILATION_VERSION}"] = "10.0.12",
        ["{MICROSOFT_EXTENSIONS_HOSTING_VERSION}"] = "10.0.12",
        ["{BENCHMARKDOTNET_VERSION}"] = "0.15.8",
        ["{BENCHMARKDOTNET_DIAGNOSTICS_WINDOWS_VERSION}"] = "0.15.8",
        ["{CODEBELT_EXTENSIONS_BENCHMARKDOTNET_CONSOLE_VERSION}"] = "1.3.4",
    };

    public static async Task<int> RunAsync(string root, string scope, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        if (scope is not ("All" or "App" or "Library"))
        {
            diagnostics.WriteLine($"Unsupported scaffold MTP scope '{scope}'. Expected All, App, or Library.");
            return 2;
        }

        var progress = new ProgressWriter(diagnostics, "validate-scaffold-mtp", quiet: false, heartbeats: true, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(scope);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => $"running scaffold MTP ({scope})", heartbeatStop.Token);
        var workspace = Directory.CreateTempSubdirectory("agentic-scaffold-mtp-");
        var cliHome = Directory.CreateTempSubdirectory("agentic-scaffold-dotnet-home-");
        var completed = false;
        try
        {
            var env = RepositoryValidation.CreateIsolatedDotNetEnvironment(cliHome.FullName);
            var sdk = await FindNet11SdkAsync(root, env, cancellationToken).ConfigureAwait(false);
            var utf8NoBom = new UTF8Encoding(false);

            ScaffoldCase[] allCases =
            [
                new("app", "web", "Web", "net10.0"),
                new("app", "console", "Console", "net10.0"),
                new("app", "worker", "Worker", "net11.0"),
                new("lib", null, null, "net10.0"),
                new("lib", null, null, "net11.0"),
                new("lib", null, null, "netstandard2.0;net10.0;net11.0"),
            ];
            var selected = allCases
                .Where(c => scope == "All" || (scope == "App") == (c.Variant == "app"))
                .ToArray();

            foreach (var item in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await RunCaseAsync(root, workspace.FullName, sdk, item, env, utf8NoBom, output, cancellationToken).ConfigureAwait(false);
            }

            output.WriteLine($"[PASS] Scaffold MTP regressions passed ({scope}).");
            progress.Complete($"Scaffold MTP regressions passed ({scope}).");
            completed = true;
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.Xml.XmlException)
        {
            progress.Failed(exception.Message);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            DeleteQuietly(cliHome);
            if (completed)
            {
                DeleteQuietly(workspace);
            }
            else
            {
                output.WriteLine($"Failed scaffold workspace retained for diagnosis: {workspace.FullName}");
            }
        }
    }

    private static async Task RunCaseAsync(
        string repoRoot,
        string workspace,
        string sdkVersion,
        ScaffoldCase item,
        IReadOnlyDictionary<string, string> env,
        Encoding utf8,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var isApp = item.Variant == "app";
        var assetVariant = isApp ? "app" : "library";
        var skillRoot = $"skills/dotnet-new-{item.Variant}-slnx";
        var projectName = isApp ? $"Acme.{item.AppType}" : "Acme.Library";
        var testSuffix = isApp ? "FunctionalTests" : "Tests";
        var runtimeTfms = item.Tfm.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(tfm => !tfm.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var caseName = $"{projectName}-{item.Tfm.Replace(';', '-')}";
        var caseRoot = Path.Combine(workspace, caseName);

        var map = new Dictionary<string, string>(FixedVersions, StringComparer.Ordinal)
        {
            ["{ROOT_NAMESPACE}"] = isApp ? "Acme" : "Acme.Library",
            ["{PROJECT_NAME}"] = projectName,
            ["{SOLUTION_NAME}"] = "MtpScaffold",
            ["{AppType}"] = isApp ? item.AppType! : string.Empty,
            ["{TARGET_FRAMEWORK}"] = item.Tfm,
            ["{TARGET_FRAMEWORKS}"] = item.Tfm,
            ["{EXECUTABLE_TARGET_FRAMEWORKS}"] = string.Join(';', runtimeTfms),
            ["{BENCHMARK_RUNNER_TARGET_FRAMEWORK}"] = runtimeTfms[^1],
            ["{BENCHMARK_RUNNER_NAMESPACE}"] = "benchmark_runner",
            ["{BENCHMARK_RUNTIME_JOBS}"] = string.Join(Environment.NewLine, runtimeTfms.Select(tfm =>
                $"                    .AddJob(slimJob.WithRuntime(CoreRuntime.CreateForNewVersion(\"{tfm}\", \"{tfm}\")))")),
            ["{AUTHOR}"] = "Scaffold Regression",
            ["{AUTHOR_EMAIL}"] = "fixture@example.invalid",
            ["{COMPANY_OR_PERSON}"] = "Scaffold Regression",
            ["{COPYRIGHT_YEAR}"] = "2026",
            ["{PACKAGE_PROJECT_URL}"] = "https://example.invalid/library",
            ["{REPOSITORY_URL}"] = "https://example.invalid/scaffold",
            ["{SNK_FILE}"] = "fixture.snk",
        };

        using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repoRoot, $"{skillRoot}/assets/shared.manifest.json"), utf8, cancellationToken).ConfigureAwait(false));
        foreach (var fileElement in manifestDoc.RootElement.GetProperty("files").EnumerateArray())
        {
            var file = fileElement.GetString()!;
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/shared/{file}", Path.Combine(caseRoot, file), map, utf8, cancellationToken).ConfigureAwait(false);
        }

        var agentsPath = Path.Combine(caseRoot, "AGENTS.md");
        if (!File.Exists(agentsPath))
        {
            throw new InvalidDataException($"{caseName} is missing root AGENTS.md.");
        }

        if (Directory.EnumerateFiles(caseRoot, "copilot-instructions.md", SearchOption.AllDirectories).Any())
        {
            throw new InvalidDataException($"{caseName} emitted a Copilot-specific instruction file.");
        }

        var agents = await File.ReadAllTextAsync(agentsPath, utf8, cancellationToken).ConfigureAwait(false);
        foreach (var rule in new[] { "InternalsVisibleTo", "ExcludeFromCodeCoverage", "Xunit.Abstractions", "BenchmarkDotNet", "RootNamespace", "<summary>" })
        {
            if (!agents.Contains(rule, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"{caseName} root AGENTS.md lost the {rule} guidance.");
            }
        }

        if (FunctionalTestsNamespaceRulePattern().Matches(agents).Count != 1)
        {
            throw new InvalidDataException($"{caseName} must keep the functional-test namespace rule exactly once.");
        }

        var bot = await File.ReadAllTextAsync(Path.Combine(caseRoot, ".bot", "README.md"), utf8, cancellationToken).ConfigureAwait(false);
        if (!agents.Contains("`.bot/README.md` is intentionally tracked. Include it in the initial scaffold commit.", StringComparison.Ordinal) ||
            !agents.Contains("Never stage or commit any other file under `.bot/`.", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{caseName} AGENTS.md must explicitly allow the .bot README and prohibit staging or committing other .bot files.");
        }

        if (!bot.Contains("Move only finalized, non-confidential guidance into `AGENTS.md`.", StringComparison.Ordinal) ||
            bot.Contains("Copilot", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{caseName} .bot guidance must direct finalized, non-confidential guidance to AGENTS.md.");
        }

        output.WriteLine($"[PASS] {caseName} emits the complete shared inventory with vendor-neutral root AGENTS.md.");

        var globalPath = Path.Combine(caseRoot, "global.json");
        var globalNode = JsonNode.Parse(await File.ReadAllTextAsync(globalPath, utf8, cancellationToken).ConfigureAwait(false))!.AsObject();
        if (!string.Equals(globalNode["test"]?["runner"]?.GetValue<string>(), "Microsoft.Testing.Platform", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{caseName} did not select MTP.");
        }

        globalNode["sdk"] = new JsonObject
        {
            ["version"] = sdkVersion,
            ["rollForward"] = "latestPatch",
            ["allowPrerelease"] = false,
        };
        await WriteTextAsync(globalPath, globalNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), utf8, cancellationToken).ConfigureAwait(false);

        await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/{assetVariant}/Directory.Build.props", Path.Combine(caseRoot, "Directory.Build.props"), map, utf8, cancellationToken).ConfigureAwait(false);
        var sourceProject = $"src/{projectName}/{projectName}.csproj";
        var testProject = $"test/{projectName}.{testSuffix}/{projectName}.{testSuffix}.csproj";
        var sourceTemplate = isApp ? $"{item.HostType}.csproj" : "source.csproj";
        await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/{assetVariant}/{sourceTemplate}", Path.Combine(caseRoot, sourceProject), map, utf8, cancellationToken).ConfigureAwait(false);
        await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/{assetVariant}/test.csproj", Path.Combine(caseRoot, testProject), map, utf8, cancellationToken).ConfigureAwait(false);

        if (isApp)
        {
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/app/{item.HostType}/Program.minimal.cs", Path.Combine(caseRoot, $"src/{projectName}/Program.cs"), map, utf8, cancellationToken).ConfigureAwait(false);
            if (item.HostType == "worker")
            {
                await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/app/worker/Worker.cs", Path.Combine(caseRoot, $"src/{projectName}/Worker.cs"), map, utf8, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await WriteTextAsync(Path.Combine(caseRoot, $"src/{projectName}/PriceCalculator.cs"), """
                namespace Acme.Library;

                /// <summary>Computes a price including sales tax.</summary>
                public static class PriceCalculator
                {
                    /// <summary>Applies the specified sales tax rate to a price.</summary>
                    /// <param name="price">The untaxed price.</param>
                    /// <param name="taxRate">The fractional tax rate.</param>
                    /// <returns>The price including sales tax.</returns>
                    public static decimal AddTax(decimal price, decimal taxRate)
                    {
                        return price * (1 + taxRate);
                    }
                }
                """, utf8, cancellationToken).ConfigureAwait(false);
        }

        var body = !isApp
            ? "Assert.Equal(120m, PriceCalculator.AddTax(100m, 0.20m));"
            : item.HostType switch
            {
                "web" => """
                    using (var application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>()))
                    using (var client = application.Host.GetTestClient())
                    {
                        Assert.Equal("Hello from Acme.Web.", await client.GetStringAsync("/"));
                    }
                    """,
                "worker" => """
                    using (var application = ApplicationTestFactory.Create<Program>(hostFixture: new ManagedApplicationFixture<Program>()))
                    {
                        Assert.Contains(application.Host.Services.GetServices<IHostedService>(), service => service is Worker);
                    }
                    """,
                _ => """
                    var configured = false;
                    using (var application = ApplicationTestFactory.Create<Program>(
                        hostSetup: builder => builder.ConfigureServices((_, services) =>
                        {
                            configured = true;
                            Assert.NotEmpty(services);
                        }),
                        hostFixture: new ManagedApplicationFixture<Program>()))
                    {
                        Assert.NotNull(application.Host);
                        Assert.True(configured);
                        Assert.NotNull(application.Environment);
                    }
                    """,
            };

        var returnType = isApp && item.HostType == "web" ? "async Task" : "void";
        var imports = !isApp
            ? string.Empty
            : item.HostType == "web"
                ? "using Codebelt.Extensions.Xunit.Hosting;\nusing Microsoft.Extensions.DependencyInjection;\nusing Microsoft.Extensions.Hosting;\nusing Codebelt.Extensions.Xunit.Hosting.AspNetCore;\nusing Microsoft.AspNetCore.TestHost;"
                : "using Codebelt.Extensions.Xunit.Hosting;\nusing Microsoft.Extensions.DependencyInjection;\nusing Microsoft.Extensions.Hosting;";

        var testCode = $$"""
            using System.Threading.Tasks;
            using Codebelt.Extensions.Xunit;
            using Xunit;
            {{imports}}

            namespace {{projectName}};

            public class BehaviorTest : Test
            {
                public BehaviorTest(ITestOutputHelper output) : base(output) { }

                [Fact]
                public {{returnType}} PublicBehavior_ShouldWork_WithScaffoldTestStack()
                {
                    {{body}}
                }
            }
            """;
        await WriteTextAsync(Path.Combine(caseRoot, $"test/{projectName}.{testSuffix}/BehaviorTest.cs"), testCode, utf8, cancellationToken).ConfigureAwait(false);

        var solutionProjects = new List<string> { sourceProject, testProject };
        string? benchmarkProject = null;
        string? runnerProject = null;
        if (!isApp)
        {
            benchmarkProject = $"tuning/{projectName}.Benchmarks/{projectName}.Benchmarks.csproj";
            runnerProject = "tooling/benchmark-runner/benchmark-runner.csproj";
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/library/benchmark.csproj", Path.Combine(caseRoot, benchmarkProject), map, utf8, cancellationToken).ConfigureAwait(false);
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/library/benchmark-runner.csproj", Path.Combine(caseRoot, runnerProject), map, utf8, cancellationToken).ConfigureAwait(false);
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/library/benchmark-program.cs", Path.Combine(caseRoot, "tooling/benchmark-runner/Program.cs"), map, utf8, cancellationToken).ConfigureAwait(false);
            await WriteTextAsync(Path.Combine(caseRoot, $"tuning/{projectName}.Benchmarks/PriceCalculatorBenchmark.cs"), """
                using BenchmarkDotNet.Attributes;

                namespace Acme.Library;

                public class PriceCalculatorBenchmark
                {
                    [Benchmark]
                    public decimal AddTax() => PriceCalculator.AddTax(100m, 0.20m);
                }
                """, utf8, cancellationToken).ConfigureAwait(false);
            solutionProjects.Add(benchmarkProject);
            solutionProjects.Add(runnerProject);
        }

        var slnx = "<Solution>" + string.Concat(solutionProjects.Select(p => $"<Project Path=\"{p}\" />")) + "</Solution>";
        await WriteTextAsync(Path.Combine(caseRoot, "MtpScaffold.slnx"), slnx, utf8, cancellationToken).ConfigureAwait(false);

        if (!isApp)
        {
            foreach (var (project, expectedTfm) in new[]
            {
                (sourceProject, item.Tfm),
                (testProject, string.Join(';', runtimeTfms)),
                (benchmarkProject!, string.Join(';', runtimeTfms)),
            })
            {
                var actual = await GetMsBuildPropertyAsync(caseRoot, workspace, project, "TargetFrameworks", env, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actual, expectedTfm, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"{caseName} rendered incorrect TargetFrameworks for {project}: {actual}");
                }
            }

            var runnerTfm = await GetMsBuildPropertyAsync(caseRoot, workspace, runnerProject!, "TargetFramework", env, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(runnerTfm, runtimeTfms[^1], StringComparison.Ordinal))
            {
                throw new InvalidDataException($"{caseName} benchmark runner must target the highest executable TFM.");
            }

            output.WriteLine($"[PASS] {caseName}: source matrix retained; tests, benchmarks and runner use executable TFMs only.");
        }

        await RunDotNetAsync(caseRoot, ["build", "MtpScaffold.slnx", "-c", "Release", "-p:SkipSignAssembly=true", "--nologo", "-m:2", "-nodeReuse:false"], env, cancellationToken).ConfigureAwait(false);

        foreach (var runtimeTfm in runtimeTfms)
        {
            var help = await RunDotNetAsync(caseRoot, ["test", "--project", testProject, "--framework", runtimeTfm, "-c", "Release", "--no-build", "--help"], env, cancellationToken).ConfigureAwait(false);
            foreach (var option in new[] { "--report-xunit-trx", "--coverlet", "--coverlet-output-format", "--hangdump", "--hangdump-timeout" })
            {
                if (!help.Contains(option, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"{caseName} runner is missing {option}.");
                }
            }

            var resultsDirectory = $"TestResults/{runtimeTfm}";
            var run = await RunDotNetAsync(caseRoot,
                ["test", "--project", testProject, "--framework", runtimeTfm, "-c", "Release", "--no-build", "--results-directory", resultsDirectory, "--", "--report-xunit-trx", "--coverlet", "--coverlet-output-format", "opencover"],
                env, cancellationToken).ConfigureAwait(false);

            var resultsPath = Path.Combine(caseRoot, resultsDirectory);
            var trxFiles = Directory.Exists(resultsPath) ? Directory.GetFiles(resultsPath, "*.trx", SearchOption.AllDirectories) : [];
            var coverageFiles = Directory.Exists(resultsPath)
                ? Directory.GetFiles(resultsPath, "*.xml", SearchOption.AllDirectories).Where(f => new FileInfo(f).Length > 0).ToArray()
                : [];
            if (trxFiles.Length == 0)
            {
                throw new InvalidDataException($"{caseName} emitted no TRX.\n{run}");
            }

            foreach (var trxFile in trxFiles)
            {
                var trx = XDocument.Parse(await File.ReadAllTextAsync(trxFile, utf8, cancellationToken).ConfigureAwait(false));
                var counters = trx.Descendants().FirstOrDefault(e => e.Name.LocalName == "Counters")
                    ?? throw new InvalidDataException($"{caseName} TRX is missing Counters.\n{run}");
                if (counters.Attribute("total")?.Value != "1" || counters.Attribute("passed")?.Value != "1" || counters.Attribute("failed")?.Value != "0")
                {
                    throw new InvalidDataException($"{caseName} did not discover and pass its behavior test.\n{run}");
                }
            }

            var covered = false;
            foreach (var coverageFile in coverageFiles)
            {
                var coverage = XDocument.Parse(await File.ReadAllTextAsync(coverageFile, utf8, cancellationToken).ConfigureAwait(false));
                var matchingModules = coverage.Descendants("Module")
                    .Where(m => string.Equals(m.Element("ModuleName")?.Value, projectName, StringComparison.Ordinal));
                if (matchingModules.SelectMany(m => m.Descendants("SequencePoint"))
                    .Any(sp => int.TryParse(sp.Attribute("vc")?.Value, out var vc) && vc > 0))
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
            {
                throw new InvalidDataException($"{caseName} emitted no visited source sequence points in OpenCover.\n{run}");
            }

            output.WriteLine($"[PASS] {caseName}/{runtimeTfm}: passing behavior test, xUnit TRX, visited OpenCover points and HangDump options.");
        }

        var assetsPath = Path.Combine(caseRoot, Path.GetDirectoryName(testProject)!, "obj", "project.assets.json");
        var assets = await File.ReadAllTextAsync(assetsPath, utf8, cancellationToken).ConfigureAwait(false);
        foreach (var id in new[] { "Codebelt.Extensions.Xunit.App/12.0.1", "xunit.v3/4.0.1", "Codebelt.Coverlet.MTP/10.1.0", "Microsoft.Testing.Extensions.HangDump/2.4.1" })
        {
            if (!assets.Contains(id, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"{caseName} is missing restored dependency {id}.");
            }
        }

        using var graph = JsonDocument.Parse(assets);
        if (graph.RootElement.GetProperty("libraries").EnumerateObject()
            .Any(prop => prop.Name.StartsWith("Microsoft.Testing.Extensions.TrxReport/", StringComparison.Ordinal)))
        {
            throw new InvalidDataException($"{caseName} restored an out-of-scope TRX provider.");
        }

        output.WriteLine($"[PASS] {caseName}: Release build with compatible dependencies and no separate TRX provider.");
    }

    private static async Task<string> FindNet11SdkAsync(string root, IReadOnlyDictionary<string, string> env, CancellationToken cancellationToken)
    {
        var list = await RunDotNetAsync(root, ["--list-sdks"], env, cancellationToken).ConfigureAwait(false);
        var minVersion = new Version(11, 0, 100);
        var match = list.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => SdkVersionPattern().Match(line))
            .Where(m => m.Success)
            .Select(m => Version.Parse(m.Groups[1].Value))
            .Where(v => v >= minVersion)
            .OrderDescending()
            .FirstOrDefault();
        return match?.ToString() ?? throw new InvalidDataException("A supported non-preview .NET 11+ SDK is required for scaffold MTP tests.");
    }

    private static async Task<string> GetMsBuildPropertyAsync(
        string caseRoot,
        string workspace,
        string project,
        string property,
        IReadOnlyDictionary<string, string> env,
        CancellationToken cancellationToken)
    {
        var resultPath = Path.Combine(workspace, $"property-{Guid.NewGuid():N}.txt");
        await RunDotNetAsync(caseRoot, ["msbuild", project, $"-getProperty:{property}", $"-getResultOutputFile:{resultPath}", "--nologo", "-nodeReuse:false"], env, cancellationToken).ConfigureAwait(false);
        return (await File.ReadAllTextAsync(resultPath, cancellationToken).ConfigureAwait(false)).Trim();
    }

    private static async Task<string> RunDotNetAsync(
        string workingDirectory,
        string[] arguments,
        IReadOnlyDictionary<string, string> env,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", arguments, workingDirectory, Environment: env, Timeout: TimeSpan.FromMinutes(4)),
            (line, _) =>
            {
                lock (gate)
                {
                    output.AppendLine(line);
                }
            }, onStarted: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (outcome.TimedOut || outcome.ExitCode != 0)
        {
            throw new InvalidDataException($"dotnet {string.Join(' ', arguments)} failed (exit {outcome.ExitCode}):\n{output.ToString().Trim()}");
        }

        return output.ToString();
    }

    private static async Task RenderTemplateAsync(
        string repoRoot,
        string sourceRelative,
        string destination,
        IReadOnlyDictionary<string, string> map,
        Encoding utf8,
        CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(Path.Combine(repoRoot, sourceRelative), utf8, cancellationToken).ConfigureAwait(false);
        await WriteTextAsync(destination, RepoSourceReader.ApplyReplacements(content, map), utf8, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteTextAsync(string path, string content, Encoding utf8, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, utf8, cancellationToken).ConfigureAwait(false);
    }

    private static void DeleteQuietly(DirectoryInfo directory)
    {
        try
        {
            if (directory.Exists)
            {
                directory.Delete(recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [GeneratedRegex(@"^(\d+\.\d+\.\d+)\s", RegexOptions.CultureInvariant)]
    private static partial Regex SdkVersionPattern();

    [GeneratedRegex(@"Do not append `?\.FunctionalTests`? to test namespaces", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionalTestsNamespaceRulePattern();

    private sealed record ScaffoldCase(string Variant, string? HostType, string? AppType, string Tfm);
}
