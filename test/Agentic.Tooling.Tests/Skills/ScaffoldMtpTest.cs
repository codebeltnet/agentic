using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// End-to-end scaffold MTP build, execution, TRX, OpenCover, and HangDump integration tests migrated from
/// <c>ScaffoldMtpValidation</c>. The cases are independent, so each variant is its own class and they run in parallel.
/// </summary>
public abstract partial class ScaffoldMtpTest(ITestOutputHelper output) : Test(output)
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

    protected static async Task VerifyGeneratedScaffoldAsync(string variant, string? hostType, string? appType, string tfm)
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = SkillScript.RepositoryRoot;
        using var workspace = new TempDirectory();
        using var cliHome = new TempDirectory();
        var env = RepositoryValidation.CreateIsolatedDotNetEnvironment(cliHome.Path);
        var sdkVersion = await FindNet11SdkAsync(repoRoot, env, ct);
        var utf8 = new UTF8Encoding(false);

        var isApp = variant == "app";
        var assetVariant = isApp ? "app" : "library";
        var skillRoot = $"skills/dotnet-new-{variant}-slnx";
        var projectName = isApp ? $"Acme.{appType}" : "Acme.Library";
        var testSuffix = isApp ? "FunctionalTests" : "Tests";
        var runtimeTfms = tfm.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !t.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var caseName = $"{projectName}-{tfm.Replace(';', '-')}";
        var caseRoot = Path.Combine(workspace.Path, caseName);

        var map = new Dictionary<string, string>(FixedVersions, StringComparer.Ordinal)
        {
            ["{ROOT_NAMESPACE}"] = isApp ? "Acme" : "Acme.Library",
            ["{PROJECT_NAME}"] = projectName,
            ["{SOLUTION_NAME}"] = "MtpScaffold",
            ["{AppType}"] = isApp ? appType! : string.Empty,
            ["{TARGET_FRAMEWORK}"] = tfm,
            ["{TARGET_FRAMEWORKS}"] = tfm,
            ["{EXECUTABLE_TARGET_FRAMEWORKS}"] = string.Join(';', runtimeTfms),
            ["{BENCHMARK_RUNNER_TARGET_FRAMEWORK}"] = runtimeTfms[^1],
            ["{BENCHMARK_RUNNER_NAMESPACE}"] = "benchmark_runner",
            ["{BENCHMARK_RUNTIME_JOBS}"] = string.Join(Environment.NewLine, runtimeTfms.Select(t =>
                $"                    .AddJob(slimJob.WithRuntime(CoreRuntime.CreateForNewVersion(\"{t}\", \"{t}\")))")),
            ["{AUTHOR}"] = "Scaffold Regression",
            ["{AUTHOR_EMAIL}"] = "fixture@example.invalid",
            ["{COMPANY_OR_PERSON}"] = "Scaffold Regression",
            ["{COPYRIGHT_YEAR}"] = "2026",
            ["{PACKAGE_PROJECT_URL}"] = "https://example.invalid/library",
            ["{REPOSITORY_URL}"] = "https://example.invalid/scaffold",
            ["{SNK_FILE}"] = "fixture.snk",
        };

        using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(repoRoot, $"{skillRoot}/assets/shared.manifest.json"), utf8, ct));
        foreach (var fileElement in manifestDoc.RootElement.GetProperty("files").EnumerateArray())
        {
            var file = fileElement.GetString()!;
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/shared/{file}", Path.Combine(caseRoot, file), map, utf8, ct);
        }

        Assert.True(File.Exists(Path.Combine(caseRoot, "AGENTS.md")));
        Assert.Empty(Directory.EnumerateFiles(caseRoot, "copilot-instructions.md", SearchOption.AllDirectories));

        var globalPath = Path.Combine(caseRoot, "global.json");
        var globalNode = JsonNode.Parse(await File.ReadAllTextAsync(globalPath, utf8, ct))!.AsObject();
        Assert.Equal("Microsoft.Testing.Platform", globalNode["test"]?["runner"]?.GetValue<string>());
        globalNode["sdk"] = new JsonObject
        {
            ["version"] = sdkVersion,
            ["rollForward"] = "latestPatch",
            ["allowPrerelease"] = false,
        };
        await WriteTextAsync(globalPath, globalNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), utf8, ct);

        await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/{assetVariant}/Directory.Build.props", Path.Combine(caseRoot, "Directory.Build.props"), map, utf8, ct);
        var sourceProject = $"src/{projectName}/{projectName}.csproj";
        var testProject = $"test/{projectName}.{testSuffix}/{projectName}.{testSuffix}.csproj";
        var sourceTemplate = isApp ? $"{hostType}.csproj" : "source.csproj";
        await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/{assetVariant}/{sourceTemplate}", Path.Combine(caseRoot, sourceProject), map, utf8, ct);
        await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/{assetVariant}/test.csproj", Path.Combine(caseRoot, testProject), map, utf8, ct);

        if (isApp)
        {
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/app/{hostType}/Program.minimal.cs", Path.Combine(caseRoot, $"src/{projectName}/Program.cs"), map, utf8, ct);
            if (hostType == "worker")
            {
                await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/app/worker/Worker.cs", Path.Combine(caseRoot, $"src/{projectName}/Worker.cs"), map, utf8, ct);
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
                """, utf8, ct);
        }

        var body = !isApp
            ? "Assert.Equal(120m, PriceCalculator.AddTax(100m, 0.20m));"
            : hostType switch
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

        var returnType = isApp && hostType == "web" ? "async Task" : "void";
        var imports = !isApp
            ? string.Empty
            : hostType == "web"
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
        await WriteTextAsync(Path.Combine(caseRoot, $"test/{projectName}.{testSuffix}/BehaviorTest.cs"), testCode, utf8, ct);

        var solutionProjects = new List<string> { sourceProject, testProject };
        string? benchmarkProject = null;
        string? runnerProject = null;
        if (!isApp)
        {
            benchmarkProject = $"tuning/{projectName}.Benchmarks/{projectName}.Benchmarks.csproj";
            runnerProject = "tooling/benchmark-runner/benchmark-runner.csproj";
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/library/benchmark.csproj", Path.Combine(caseRoot, benchmarkProject), map, utf8, ct);
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/library/benchmark-runner.csproj", Path.Combine(caseRoot, runnerProject), map, utf8, ct);
            await RenderTemplateAsync(repoRoot, $"{skillRoot}/assets/library/benchmark-program.cs", Path.Combine(caseRoot, "tooling/benchmark-runner/Program.cs"), map, utf8, ct);
            await WriteTextAsync(Path.Combine(caseRoot, $"tuning/{projectName}.Benchmarks/PriceCalculatorBenchmark.cs"), """
                using BenchmarkDotNet.Attributes;

                namespace Acme.Library;

                public class PriceCalculatorBenchmark
                {
                    [Benchmark]
                    public decimal AddTax() => PriceCalculator.AddTax(100m, 0.20m);
                }
                """, utf8, ct);
            solutionProjects.Add(benchmarkProject);
            solutionProjects.Add(runnerProject);
        }

        await WriteTextAsync(Path.Combine(caseRoot, "MtpScaffold.slnx"), "<Solution>" + string.Concat(solutionProjects.Select(p => $"<Project Path=\"{p}\" />")) + "</Solution>", utf8, ct);

        if (!isApp)
        {
            foreach (var (project, expectedTfm) in new[]
            {
                (sourceProject, tfm),
                (testProject, string.Join(';', runtimeTfms)),
                (benchmarkProject!, string.Join(';', runtimeTfms)),
            })
            {
                Assert.Equal(expectedTfm, await GetMsBuildPropertyAsync(caseRoot, workspace.Path, project, "TargetFrameworks", env, ct));
            }

            Assert.Equal(runtimeTfms[^1], await GetMsBuildPropertyAsync(caseRoot, workspace.Path, runnerProject!, "TargetFramework", env, ct));
        }

        await RunDotNetAsync(caseRoot, ["build", "MtpScaffold.slnx", "-c", "Release", "-p:SkipSignAssembly=true", "--nologo", "-m:2", "-nodeReuse:false"], env, ct);

        foreach (var runtimeTfm in runtimeTfms)
        {
            var help = await RunDotNetAsync(caseRoot, ["test", "--project", testProject, "--framework", runtimeTfm, "-c", "Release", "--no-build", "--help"], env, ct);
            foreach (var option in new[] { "--report-xunit-trx", "--coverlet", "--coverlet-output-format", "--hangdump", "--hangdump-timeout" })
            {
                Assert.Contains(option, help, StringComparison.Ordinal);
            }

            var resultsDirectory = $"TestResults/{runtimeTfm}";
            var run = await RunDotNetAsync(caseRoot,
                ["test", "--project", testProject, "--framework", runtimeTfm, "-c", "Release", "--no-build", "--results-directory", resultsDirectory, "--", "--report-xunit-trx", "--coverlet", "--coverlet-output-format", "opencover"],
                env, ct);

            var resultsPath = Path.Combine(caseRoot, resultsDirectory);
            var trxFiles = Directory.Exists(resultsPath) ? Directory.GetFiles(resultsPath, "*.trx", SearchOption.AllDirectories) : [];
            var coverageFiles = Directory.Exists(resultsPath)
                ? Directory.GetFiles(resultsPath, "*.xml", SearchOption.AllDirectories).Where(f => new FileInfo(f).Length > 0).ToArray()
                : [];
            Assert.NotEmpty(trxFiles);

            foreach (var trxFile in trxFiles)
            {
                var trx = XDocument.Parse(await File.ReadAllTextAsync(trxFile, utf8, ct));
                var counters = trx.Descendants().FirstOrDefault(e => e.Name.LocalName == "Counters");
                Assert.NotNull(counters);
                Assert.Equal("1", counters.Attribute("total")?.Value);
                Assert.Equal("1", counters.Attribute("passed")?.Value);
                Assert.Equal("0", counters.Attribute("failed")?.Value);
            }

            var covered = false;
            foreach (var coverageFile in coverageFiles)
            {
                var coverage = XDocument.Parse(await File.ReadAllTextAsync(coverageFile, utf8, ct));
                var matchingModules = coverage.Descendants("Module")
                    .Where(m => string.Equals(m.Element("ModuleName")?.Value, projectName, StringComparison.Ordinal));
                if (matchingModules.SelectMany(m => m.Descendants("SequencePoint"))
                    .Any(sp => int.TryParse(sp.Attribute("vc")?.Value, out var vc) && vc > 0))
                {
                    covered = true;
                    break;
                }
            }

            Assert.True(covered, $"{caseName}/{runtimeTfm} emitted no visited source sequence points in OpenCover.\n{run}");
        }

        var assetsPath = Path.Combine(caseRoot, Path.GetDirectoryName(testProject)!, "obj", "project.assets.json");
        var assets = await File.ReadAllTextAsync(assetsPath, utf8, ct);
        foreach (var id in new[] { "Codebelt.Extensions.Xunit.App/12.0.1", "xunit.v3/4.0.1", "Codebelt.Coverlet.MTP/10.1.0", "Microsoft.Testing.Extensions.HangDump/2.4.1" })
        {
            Assert.Contains(id, assets, StringComparison.Ordinal);
        }

        using var graph = JsonDocument.Parse(assets);
        Assert.DoesNotContain(graph.RootElement.GetProperty("libraries").EnumerateObject(),
            prop => prop.Name.StartsWith("Microsoft.Testing.Extensions.TrxReport/", StringComparison.Ordinal));
    }

    private static async Task<string> FindNet11SdkAsync(string root, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var list = await RunDotNetAsync(root, ["--list-sdks"], env, ct);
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
        string caseRoot, string workspace, string project, string property, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var resultPath = Path.Combine(workspace, $"property-{Guid.NewGuid():N}.txt");
        await RunDotNetAsync(caseRoot, ["msbuild", project, $"-getProperty:{property}", $"-getResultOutputFile:{resultPath}", "--nologo", "-nodeReuse:false"], env, ct);
        return (await File.ReadAllTextAsync(resultPath, ct)).Trim();
    }

    private static async Task<string> RunDotNetAsync(string workingDirectory, string[] arguments, IReadOnlyDictionary<string, string> env, CancellationToken ct)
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
            },
            onStarted: null,
            ct);
        ct.ThrowIfCancellationRequested();
        Assert.True(!outcome.TimedOut && outcome.ExitCode == 0, $"dotnet {string.Join(' ', arguments)} failed (exit {outcome.ExitCode}):\n{output.ToString().Trim()}");
        return output.ToString();
    }

    private static async Task RenderTemplateAsync(string repoRoot, string sourceRelative, string destination, IReadOnlyDictionary<string, string> map, Encoding utf8, CancellationToken ct)
    {
        var content = await File.ReadAllTextAsync(Path.Combine(repoRoot, sourceRelative), utf8, ct);
        await WriteTextAsync(destination, RepoSourceReader.ApplyReplacements(content, map), utf8, ct);
    }

    private static async Task WriteTextAsync(string path, string content, Encoding utf8, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, utf8, ct);
    }

    [GeneratedRegex(@"^(\d+\.\d+\.\d+)\s", RegexOptions.CultureInvariant)]
    private static partial Regex SdkVersionPattern();
}

/// <summary>The scaffold cases of <c>dotnet-new-app-slnx</c>.</summary>
[Trait("Category", "Integration")]
public sealed class ScaffoldMtpAppTest(ITestOutputHelper output) : ScaffoldMtpTest(output)
{
    [Theory]
    [InlineData("web", "Web", "net10.0")]
    [InlineData("console", "Console", "net10.0")]
    [InlineData("worker", "Worker", "net11.0")]
    public Task GeneratedScaffold_ShouldBuildExecuteBehaviorTestsAndEmitTrxAndOpenCover(string hostType, string appType, string tfm) =>
        VerifyGeneratedScaffoldAsync("app", hostType, appType, tfm);
}

/// <summary>The scaffold cases of <c>dotnet-new-lib-slnx</c>.</summary>
[Trait("Category", "Integration")]
public sealed class ScaffoldMtpLibraryTest(ITestOutputHelper output) : ScaffoldMtpTest(output)
{
    [Theory]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    [InlineData("netstandard2.0;net10.0;net11.0")]
    public Task GeneratedScaffold_ShouldBuildExecuteBehaviorTestsAndEmitTrxAndOpenCover(string tfm) =>
        VerifyGeneratedScaffoldAsync("lib", null, null, tfm);
}
