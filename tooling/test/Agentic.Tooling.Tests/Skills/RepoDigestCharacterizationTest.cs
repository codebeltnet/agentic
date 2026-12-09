using System.Text.Json;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Characterization of <c>skills/git-repo-digest/scripts/digest.cs</c>.
/// The repository URL is rewritten to a local fixture repository through <c>GIT_CONFIG_*</c> environment variables (no
/// git configuration is written), and documentation URLs are validated against a loopback HTTP server, so the tests are
/// offline. The file-based app is built once per fixture and executed via its built assembly for every test.
/// </summary>
public partial class RepoDigestCharacterizationTest : Test, IClassFixture<RepoDigestCharacterizationTest.DigestAppFixture>
{
    private const string Digest = "skills/git-repo-digest/scripts/digest.cs";
    private const string RepositoryUrl = "https://example.invalid/acme/demo-repo";
    private readonly DigestAppFixture app;

    public RepoDigestCharacterizationTest(DigestAppFixture app, ITestOutputHelper output) : base(output)
    {
        this.app = app;
    }

    [Fact]
    public async Task Help_ShouldPrintUsageOnStdoutAndExitZero()
    {
        using var workspace = new TempDirectory();

        var result = await RunAsync(workspace.Path, null, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("git-repo-digest deterministic evidence generator", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("--validate-results", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsupportedUrlScheme_ShouldFailOnStderrWithExitCodeOne()
    {
        using var workspace = new TempDirectory();

        var result = await RunAsync(workspace.Path, null, "--repo-url", "file:///tmp/repo", "--output-root", workspace.File("out"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Error: --repo-url must use the http, https, ssh, or git scheme.", result.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(workspace.File("out")), "nothing is written for rejected input");
    }

    [Fact]
    public async Task UnknownOption_ShouldFailOnStderrWithExitCodeOne()
    {
        using var workspace = new TempDirectory();

        var result = await RunAsync(workspace.Path, null, "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"), "--unknown", "x");

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("Error: ", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_ShouldWriteTheDeterministicWorkspaceAndLeaveResultsToTheAgent()
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        await CreateFixtureRepositoryAsync(workspace.File("fixture"), docs.BaseUrl, withProduct: true);

        var result = await RunAsync(workspace.Path, workspace.File("fixture"), "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        TestOutput.WriteLine(result.Stdout + result.Stderr);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("[digest] discovered 1 package(s)", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("[digest] result files are agent-authored and were not overwritten.", result.Stdout, StringComparison.Ordinal);
        var run = Assert.Single(Directory.GetDirectories(Path.Combine(workspace.File("out"), "demo-repo")));
        Assert.Matches(RunId(), Path.GetFileName(run));
        foreach (var file in new[] { "instructions.md", "manifest.json", "prompts/Demo.Core.prompt.md", "prompts/overview.prompt.md", "evidence/Demo.Core/source.xml", "evidence/Demo.Core/api-summary.md" })
        {
            Assert.True(File.Exists(Path.Combine(run, file)), $"{file} is written");
        }

        Assert.False(Directory.Exists(Path.Combine(run, "result")) && Directory.EnumerateFileSystemEntries(Path.Combine(run, "result")).Any(), "result files are not generated");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run, "manifest.json"), TestContext.Current.CancellationToken));
        Assert.Equal(1, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("demo-repo", manifest.RootElement.GetProperty("repository").GetProperty("id").GetString());
        Assert.Equal(RepositoryUrl, manifest.RootElement.GetProperty("repository").GetProperty("url").GetString());
        Assert.Contains("\"Demo.Core\"", manifest.RootElement.GetProperty("phases").GetRawText(), StringComparison.Ordinal);
        Assert.Contains("/Demo.Core", docs.Requests);

        // Baseline behavior: a freshly prepared workspace without any authored result validates successfully.
        var validation = await RunAsync(workspace.Path, null, "--validate-results", "--workspace", run);
        Assert.Equal(0, validation.ExitCode);
        Assert.Contains("[digest] result validation passed.", validation.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_ShouldFailWhenTheRepositoryDeclaresNoProduct()
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        await CreateFixtureRepositoryAsync(workspace.File("fixture"), docs.BaseUrl, withProduct: false);

        var result = await RunAsync(workspace.Path, workspace.File("fixture"), "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Error: Could not resolve repository Product for result/Index.md.", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrepareAndValidate_ShouldEmitObservabilityWriteProgressAndRejectOverlaps()
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        await CreateFixtureRepositoryAsync(workspace.File("fixture"), docs.BaseUrl, withProduct: true);
        var progressPath = workspace.File("digest-progress.json");

        var result = await RunAsync(
            workspace.Path,
            workspace.File("fixture"),
            "--repo-url", RepositoryUrl,
            "--output-root", workspace.File("out"),
            "--max-parallel", "2",
            "--heartbeat-seconds", "5",
            "--progress-file", progressPath);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("[START]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[PROGRESS]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", result.Stderr, StringComparison.Ordinal);
        Assert.True(File.Exists(progressPath), "progress file is written");
        using (var progress = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken)))
        {
            Assert.Equal("codebeltnet/agentic/progress/1", progress.RootElement.GetProperty("schema").GetString());
            Assert.Equal("succeeded", progress.RootElement.GetProperty("state").GetString());
        }

        var run = Assert.Single(Directory.GetDirectories(Path.Combine(workspace.File("out"), "demo-repo")));

        // Regression test: boolean flags (--validate-results, --quiet, --no-heartbeat) must not consume following options.
        var validateProgress = workspace.File("validate-progress.json");
        var validation = await RunAsync(
            workspace.Path,
            null,
            "--validate-results",
            "--quiet",
            "--no-heartbeat",
            "--workspace", run,
            "--progress-file", validateProgress);

        Assert.Equal(0, validation.ExitCode);
        Assert.Contains("[digest] result validation passed.", validation.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("[START]", validation.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", validation.Stderr, StringComparison.Ordinal);
        Assert.True(File.Exists(validateProgress));

        // Overlap guard: refuse --progress-file inside --output-root, inside --workspace, or over a foreign file.
        var overlapOut = await RunAsync(
            workspace.Path,
            workspace.File("fixture"),
            "--repo-url", RepositoryUrl,
            "--output-root", workspace.File("out2"),
            "--progress-file", Path.Combine(workspace.File("out2"), "nested.json"));
        Assert.Equal(1, overlapOut.ExitCode);
        Assert.StartsWith("Error: ", overlapOut.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(workspace.File("out2")));

        var overlapWorkspace = await RunAsync(
            workspace.Path,
            null,
            "--validate-results",
            "--workspace", run,
            "--progress-file", Path.Combine(run, "nested.json"));
        Assert.Equal(1, overlapWorkspace.ExitCode);
        Assert.StartsWith("Error: ", overlapWorkspace.Stderr, StringComparison.Ordinal);

        var foreign = workspace.File("foreign.json");
        await File.WriteAllTextAsync(foreign, """{"hello":"world"}""", TestContext.Current.CancellationToken);
        var foreignOverlap = await RunAsync(
            workspace.Path,
            null,
            "--validate-results",
            "--workspace", run,
            "--progress-file", foreign);
        Assert.Equal(1, foreignOverlap.ExitCode);
        Assert.StartsWith("Error: ", foreignOverlap.Stderr, StringComparison.Ordinal);
        Assert.Equal("""{"hello":"world"}""", await File.ReadAllTextAsync(foreign, TestContext.Current.CancellationToken));
    }

    private static LoopbackHttpServer DocumentationServer() => new(new Dictionary<string, byte[]>
    {
        ["/"] = "docs"u8.ToArray(),
        ["/Demo.Core"] = "docs"u8.ToArray(),
    });

    private Task<SkillScriptResult> RunAsync(string workingDirectory, string? fixtureRepository, params string[] arguments)
    {
        var environment = new Dictionary<string, string>
        {
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };
        if (fixtureRepository is not null)
        {
            environment["GIT_CONFIG_COUNT"] = "1";
            environment["GIT_CONFIG_KEY_0"] = "url." + new Uri(fixtureRepository).AbsoluteUri + ".insteadOf";
            environment["GIT_CONFIG_VALUE_0"] = RepositoryUrl;
        }

        return SkillScript.RunAsync("dotnet", [app.AssemblyPath, .. arguments], workingDirectory, environment, TestContext.Current.CancellationToken);
    }

    public sealed class DigestAppFixture : IAsyncLifetime
    {
        private readonly TempDirectory artifacts = new();

        public string AssemblyPath { get; private set; } = string.Empty;

        public async ValueTask InitializeAsync()
        {
            var sourcePath = SkillScript.Path(Digest);
            var build = await SkillScript.RunAsync(
                "dotnet",
                ["build", sourcePath, "--artifacts-path", artifacts.Path, "--nologo", "-v", "quiet"],
                SkillScript.RepositoryRoot,
                new Dictionary<string, string>
                {
                    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                    ["DOTNET_NOLOGO"] = "1",
                },
                CancellationToken.None);
            Assert.True(build.ExitCode == 0, $"dotnet build {Digest} failed (exit {build.ExitCode}):\n{build.Stdout}\n{build.Stderr}");

            var assemblyName = Path.GetFileNameWithoutExtension(sourcePath) + ".dll";
            var runtimeConfigName = Path.GetFileNameWithoutExtension(sourcePath) + ".runtimeconfig.json";
            var assembly = Directory.EnumerateFiles(artifacts.Path, assemblyName, SearchOption.AllDirectories)
                .FirstOrDefault(path => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, runtimeConfigName)));
            AssemblyPath = assembly ?? throw new FileNotFoundException($"Built assembly '{assemblyName}' was not found under '{artifacts.Path}'.");
        }

        public ValueTask DisposeAsync()
        {
            artifacts.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task CreateFixtureRepositoryAsync(string path, string documentationRoot, bool withProduct)
    {
        var project = Path.Combine(path, "src", "Demo.Core");
        Directory.CreateDirectory(project);
        var product = withProduct ? "\n    <Product>Demo</Product>" : string.Empty;
        await File.WriteAllTextAsync(Path.Combine(project, "Demo.Core.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <PackageId>Demo.Core</PackageId>{product}
                <Description>Demo core library.</Description>
                <PackageProjectUrl>{documentationRoot}/Demo.Core</PackageProjectUrl>
              </PropertyGroup>
            </Project>
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(project, "Widget.cs"), """
            namespace Demo.Core;

            /// <summary>A widget.</summary>
            public sealed class Widget
            {
                /// <summary>Gets the widget name.</summary>
                public string Name { get; init; } = "widget";
            }
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(path, "README.md"), "# Demo\n", TestContext.Current.CancellationToken);
        foreach (var arguments in new[]
                 {
                     new[] { "init", "-q", "-b", "main" },
                     ["add", "-A"],
                     ["-c", "user.email=fixture@example.invalid", "-c", "user.name=Fixture", "-c", "commit.gpgsign=false", "commit", "-qm", "init"],
                 })
        {
            var git = await SkillScript.RunAsync("git", arguments, path, null, TestContext.Current.CancellationToken);
            Assert.True(git.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {git.Stderr}");
        }
    }

    [GeneratedRegex(@"^\d{8}-\d{6}Z$")]
    private static partial Regex RunId();
}
