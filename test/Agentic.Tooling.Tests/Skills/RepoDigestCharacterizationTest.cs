using System.Text.Json;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Characterization of the <c>digest</c> capability of <c>Codebelt.Agentic.Cli</c> that git-repo-digest runs.
/// The repository URL is rewritten to a local fixture repository through <c>GIT_CONFIG_*</c> environment variables (no
/// git configuration is written), and documentation URLs are validated against a loopback HTTP server, so the tests are
/// offline. Every test runs the built tool as a black box.
/// </summary>
[Trait("Category", "Integration")]
public partial class RepoDigestCharacterizationTest : Test
{
    private const string RepositoryUrl = "https://example.invalid/acme/demo-repo";

    public RepoDigestCharacterizationTest(ITestOutputHelper output) : base(output)
    {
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

    [Theory]
    [InlineData("../../../escaped")]
    [InlineData("$(MSBuildProjectName)")]
    public async Task Prepare_ShouldKeepEveryWriteInsideTheWorkspaceWhenThePackageIdIsNoId(string packageId)
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        await CreateFixtureRepositoryAsync(workspace.File("fixture"), docs.BaseUrl, withProduct: true, packageId);

        var result = await RunAsync(workspace.Path, workspace.File("fixture"), "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        Assert.True(result.ExitCode == 0, result.Stderr);
        var run = Assert.Single(Directory.GetDirectories(Path.Combine(workspace.File("out"), "demo-repo")));
        Assert.Equal([Path.Combine(workspace.File("out"), "demo-repo")], Directory.GetFileSystemEntries(workspace.File("out")));
        Assert.True(File.Exists(Path.Combine(run, "evidence", "Demo.Core", "source.xml")), "the project file name replaces the invalid id");
    }

    [Fact]
    public async Task Prepare_ShouldRejectAProjectNameThatIsAPathOnUnix()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows cannot check out a file name with a backslash.");
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        // The file that the name points to when its backslashes are read as separators; without it, reading the clone fails.
        Directory.CreateDirectory(workspace.File("fixture"));
        await File.WriteAllTextAsync(workspace.File("fixture/escaped.csproj"), "<Project />", TestContext.Current.CancellationToken);
        await CreateFixtureRepositoryAsync(workspace.File("fixture"), docs.BaseUrl, withProduct: true, "$(None)", @"..\..\escaped");

        var result = await RunAsync(workspace.Path, workspace.File("fixture"), "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        // The name stays inside the clone, so Git's own paths are fine, but it would leave evidence/ and the workspace.
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(workspace.File("out"), "demo-repo")));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("package id", result.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("result")]
    [InlineData("evidence")]
    [InlineData("evidence/Demo.Core")]
    public async Task ValidateResults_ShouldRejectAWorkspaceThatLinksOutOfItself(string linked)
    {
        using var workspace = new TempDirectory();
        var outside = Directory.CreateDirectory(workspace.File("outside")).FullName;
        foreach (var directory in new[] { "result", "evidence" }.Where(name => name != linked)) Directory.CreateDirectory(workspace.File("run/" + directory));
        Directory.CreateDirectory(workspace.File("run"));
        await DirectoryLink.CreateAsync(workspace.File("run/" + linked), outside);

        var result = await RunAsync(workspace.Path, null, "--validate-results", "--workspace", workspace.File("run"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("link", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("validation passed", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateResults_ShouldAcceptAWorkspaceReachedThroughALink()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(workspace.File("run/evidence"));
        Directory.CreateDirectory(workspace.File("run/result"));
        await DirectoryLink.CreateAsync(workspace.File("shortcut"), workspace.File("run"));

        var result = await RunAsync(workspace.Path, null, "--validate-results", "--workspace", workspace.File("shortcut"));

        Assert.True(result.ExitCode == 0, result.Stderr);
    }

    [Fact]
    public async Task Prepare_ShouldPackATrackedSymbolicLinkAsItsTextAndNeverItsTarget()
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        var fixture = workspace.File("fixture");
        await CreateFixtureRepositoryAsync(fixture, docs.BaseUrl, withProduct: true);
        var secret = workspace.File("outside.txt");
        await File.WriteAllTextAsync(secret, "content-outside-the-clone", TestContext.Current.CancellationToken);
        await CommitLinkAsync(workspace, fixture, "src/Demo.Core/Linked.cs", secret);

        var result = await RunAsync(workspace.Path, fixture, "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        Assert.True(result.ExitCode == 0, result.Stderr);
        var run = Assert.Single(Directory.GetDirectories(Path.Combine(workspace.File("out"), "demo-repo")));
        var source = await File.ReadAllTextAsync(Path.Combine(run, "evidence", "Demo.Core", "source.xml"), TestContext.Current.CancellationToken);
        Assert.Contains("Linked.cs", source, StringComparison.Ordinal);
        Assert.DoesNotContain("content-outside-the-clone", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Directory.Build.props", "outside.props")]
    [InlineData("src/Demo.Core/Demo.Core.csproj", "../../shared/Demo.Core.csproj")]
    public async Task Prepare_ShouldNameAProjectFileThatIsASymbolicLinkInsteadOfReadingIt(string link, string target)
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        var fixture = workspace.File("fixture");
        await CreateFixtureRepositoryAsync(fixture, docs.BaseUrl, withProduct: true);
        await CommitLinkAsync(workspace, fixture, link, target);

        var result = await RunAsync(workspace.Path, fixture, "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        TestOutput.WriteLine(result.Stderr);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("symbolic link", result.Stderr, StringComparison.Ordinal);
        Assert.Contains(link, result.Stderr, StringComparison.Ordinal);
        Assert.Contains(target, result.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("directory.build.props", "Directory.Build.props")]
    [InlineData("src/Demo.Core/demo.core.csproj", "src/Demo.Core/Demo.Core.csproj")]
    public async Task Prepare_ShouldTellALinkFromARegularFileAsTheFileSystemDoes(string link, string regular)
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        var fixture = workspace.File("fixture");
        await CreateFixtureRepositoryAsync(fixture, docs.BaseUrl, withProduct: true);
        if (!File.Exists(Path.Combine(fixture, regular)))
        {
            await File.WriteAllTextAsync(Path.Combine(fixture, regular), "<Project />", TestContext.Current.CancellationToken);
            var add = await SkillScript.RunAsync("git", ["add", regular], fixture, null, TestContext.Current.CancellationToken);
            Assert.True(add.ExitCode == 0, add.Stderr);
        }

        var distinct = !File.Exists(Path.Combine(fixture, link));
        await CommitLinkAsync(workspace, fixture, link, "outside.props");

        var result = await RunAsync(workspace.Path, fixture, "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        // One file for both names holds whichever Git wrote last, so there the link still counts; two files are two files.
        TestOutput.WriteLine($"The file system tells the names apart: {distinct}. {result.Stderr}");
        var usable = distinct && !link.EndsWith(".csproj", StringComparison.Ordinal);
        Assert.Equal(usable ? 0 : 1, result.ExitCode);
        Assert.Equal(!usable, result.Stderr.Contains($"'{link}' is a symbolic link", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Prepare_ShouldReadAnExternalRepositoryWhoseFileNamesDifferOnlyInCase()
    {
        const string externalUrl = "https://example.invalid/acme/consumer";
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        await CreateFixtureRepositoryAsync(workspace.File("fixture"), docs.BaseUrl, withProduct: true);
        var consumer = workspace.File("consumer");
        await CreateFixtureRepositoryAsync(consumer, docs.BaseUrl, withProduct: true, "Demo.Consumer");
        await File.WriteAllTextAsync(Path.Combine(consumer, "Directory.Build.props"), """<Project><ItemGroup><PackageReference Include="Demo.Core" /></ItemGroup></Project>""", TestContext.Current.CancellationToken);
        var add = await SkillScript.RunAsync("git", ["add", "-A"], consumer, null, TestContext.Current.CancellationToken);
        Assert.True(add.ExitCode == 0, add.Stderr);
        // Through the index, so the repository holds both names on a file system that cannot.
        await CommitLinkAsync(workspace, consumer, "readme.md", "README.md");

        var result = await SkillScript.RunAsync("dotnet",
            [.. AgenticCli.Command("digest"), "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"), "--external-repo-url", externalUrl],
            workspace.Path,
            new Dictionary<string, string>
            {
                ["GIT_CONFIG_COUNT"] = "2",
                ["GIT_CONFIG_KEY_0"] = "url." + new Uri(workspace.File("fixture")).AbsoluteUri + ".insteadOf",
                ["GIT_CONFIG_VALUE_0"] = RepositoryUrl,
                ["GIT_CONFIG_KEY_1"] = "url." + new Uri(consumer).AbsoluteUri + ".insteadOf",
                ["GIT_CONFIG_VALUE_1"] = externalUrl,
            },
            TestContext.Current.CancellationToken);

        TestOutput.WriteLine(result.Stdout + result.Stderr);
        Assert.Equal(0, result.ExitCode);
        var run = Assert.Single(Directory.GetDirectories(Path.Combine(workspace.File("out"), "demo-repo")));
        var usage = await File.ReadAllTextAsync(Path.Combine(run, "evidence", "Demo.Core", "external-usage.xml"), TestContext.Current.CancellationToken);
        Assert.Contains("Directory.Build.props", usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_ShouldNameAProjectFileThatIsNoXml()
    {
        using var workspace = new TempDirectory();
        await using var docs = DocumentationServer();
        await CreateFixtureRepositoryAsync(workspace.File("fixture"), docs.BaseUrl, withProduct: true, "<broken");

        var result = await RunAsync(workspace.Path, workspace.File("fixture"), "--repo-url", RepositoryUrl, "--output-root", workspace.File("out"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Demo.Core.csproj", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("symbolic link", result.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Demo.Core", "none", 1, 0, "passed=1")]
    [InlineData("Demo.Core", "none", 1, 1, "failed=1")]
    [InlineData("Demo.Core", "none", 0, 0, "no test result=1")]
    [InlineData("Demo.Core", "test", 0, 0, "no test result=1")]
    [InlineData("Demo.Core", "build", 0, 0, "not compiled=1")]
    [InlineData("Demo.Core", "restore", 0, 0, "not restored=1")]
    [InlineData("Demo.Core;Other.Package", "none", 1, 0, "not started=1")]
    [InlineData("$([System.IO.Path]::GetTempPath())", "none", 1, 0, "not started=1")]
    public async Task ValidateResults_ShouldSayHowFarAnExampleCameAndPassOnlyATestThatRan(string packageId, string failingStep, int ran, int failed, string outcome)
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(workspace.File("run/evidence"));
        Directory.CreateDirectory(workspace.File("run/result"));
        await File.WriteAllTextAsync(workspace.File("run/result/Demo.Core.md"), """
            ---
            packageId: PACKAGE_ID
            ---
            ## Basic usage

            ```csharp
            using Codebelt.Extensions.Xunit;
            using Xunit;

            namespace MyProject.Tests;

            public class ReorderPolicyTest : Test
            {
                public ReorderPolicyTest(ITestOutputHelper output) : base(output)
                {
                }

                [Fact]
                public void Evaluate_StockBelowThreshold_RequestsReplenishment()
                {
                    var remaining = 3;
                    TestOutput.WriteLine($"Remaining stock: {remaining}");
                    Assert.True(remaining < 5);
                }
            }
            ```
            """.Replace("PACKAGE_ID", packageId, StringComparison.Ordinal), TestContext.Current.CancellationToken);
        // A fake dotnet, so the test neither restores nor runs a package.
        var bin = workspace.File("bin");
        await WriteFakeDotnetAsync(bin, failingStep, ran, failed);
        var environment = new Dictionary<string, string> { ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") };

        var result = await SkillScript.RunAsync(Agentic.Tooling.Execution.ExecutableResolver.Resolve("dotnet"),
            [.. AgenticCli.Command("digest"), "--validate-results", "--workspace", workspace.File("run"), .. Approve("Demo.Core")], workspace.Path, environment, TestContext.Current.CancellationToken);

        TestOutput.WriteLine(result.Stdout + result.Stderr);
        var passed = outcome == "passed=1";
        Assert.Contains(outcome, result.Stdout, StringComparison.Ordinal);
        Assert.Contains($"run with dotnet test: {(passed || outcome == "failed=1" ? 1 : 0)} of 1", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(passed ? 0 : 1, result.ExitCode);
        Assert.Equal(passed, result.Stdout.Contains("validation passed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateResults_ShouldNotJudgeAnExampleWhenTheSdkIsMissing()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(workspace.File("run/evidence"));
        Directory.CreateDirectory(workspace.File("run/result"));
        await File.WriteAllTextAsync(workspace.File("run/result/Demo.Core.md"), "---\npackageId: Demo.Core\n---\n## Basic usage\n\n```csharp\nvar remaining = 3;\n```\n", TestContext.Current.CancellationToken);
        var environment = new Dictionary<string, string> { ["PATH"] = Directory.CreateDirectory(workspace.File("empty")).FullName };

        var result = await SkillScript.RunAsync(Agentic.Tooling.Execution.ExecutableResolver.Resolve("dotnet"),
            [.. AgenticCli.Command("digest"), "--validate-results", "--workspace", workspace.File("run"), .. Approve("Demo.Core")], workspace.Path, environment, TestContext.Current.CancellationToken);

        TestOutput.WriteLine(result.Stdout + result.Stderr);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("not started=1", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("does not compile", result.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "Demo.Core")] // no packageId, so the file name names the package
    [InlineData("packageId: Demo.Other", "Demo.Other")]
    public async Task ValidateResults_ShouldNameThePackagesAndRunNothingUntilTheyAreApproved(string frontmatter, string package)
    {
        using var workspace = new TempDirectory();
        await WriteResultPageAsync(workspace, "Demo.Core", frontmatter);

        var result = await ValidateWithFakeDotnetAsync(workspace);

        Assert.Equal(1, result.ExitCode);
        Assert.Null(RestoredProjects(workspace));
        Assert.Contains("not approved=1", result.Stdout, StringComparison.Ordinal);
        Assert.Contains(string.Join(' ', Approve(package)), result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("validation passed", result.Stdout, StringComparison.Ordinal);

        var approved = await ValidateWithFakeDotnetAsync(workspace, Approve(package.ToLowerInvariant()));

        Assert.True(approved.ExitCode == 0, approved.Stdout + approved.Stderr);
        Assert.Equal(new[] { "Codebelt.Extensions.Xunit", package, "xunit.v3" }.Order(StringComparer.Ordinal), RestoredPackages(workspace));
    }

    [Theory]
    [InlineData("Demo.Core", "")] // a page added after the approval, whose file name names its package
    [InlineData("Demo.Core", "packageId: Demo.Late")]
    [InlineData("Demo.Core;Demo.Added;Demo.Late;Demo.Gone", "")] // an approval that names more than the workspace holds
    public async Task ValidateResults_ShouldRunNothingWhenTheApprovalDiffersFromTheWorkspace(string approved, string laterFrontmatter)
    {
        using var workspace = new TempDirectory();
        await WriteResultPageAsync(workspace, "Demo.Core", "packageId: Demo.Core");
        await WriteResultPageAsync(workspace, "Demo.Added", laterFrontmatter);

        var result = await ValidateWithFakeDotnetAsync(workspace, Approve(approved.Split(';')));

        Assert.Equal(1, result.ExitCode);
        Assert.Null(RestoredProjects(workspace));
        Assert.Contains("not approved=2", result.Stdout, StringComparison.Ordinal);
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

    /// <summary>The options that approve exactly the packages which the examples of <paramref name="packages"/> restore.</summary>
    private static string[] Approve(params string[] packages) =>
        [.. packages.Append("Codebelt.Extensions.Xunit").Append("xunit.v3").Order(StringComparer.OrdinalIgnoreCase).SelectMany(package => new[] { "--approve-package", package })];

    private static async Task WriteResultPageAsync(TempDirectory workspace, string name, string frontmatter)
    {
        Directory.CreateDirectory(workspace.File("run/evidence"));
        Directory.CreateDirectory(workspace.File("run/result"));
        await File.WriteAllTextAsync(workspace.File($"run/result/{name}.md"), $$"""
            ---
            {{frontmatter}}
            ---
            ## Basic usage

            ```csharp
            using Codebelt.Extensions.Xunit;
            using Xunit;

            namespace MyProject.Tests;

            public class ReorderPolicyTest : Test
            {
                public ReorderPolicyTest(ITestOutputHelper output) : base(output)
                {
                }

                [Fact]
                public void Evaluate_StockBelowThreshold_RequestsReplenishment()
                {
                    var remaining = 3;
                    TestOutput.WriteLine($"Remaining stock: {remaining}");
                    Assert.True(remaining < 5);
                }
            }
            ```
            """, TestContext.Current.CancellationToken);
    }

    private async Task<SkillScriptResult> ValidateWithFakeDotnetAsync(TempDirectory workspace, params string[] approval)
    {
        // A fake dotnet, so the test neither restores nor runs a package.
        await WriteFakeDotnetAsync(workspace.File("bin"), "none", ran: 1, failed: 0);
        var environment = new Dictionary<string, string> { ["PATH"] = workspace.File("bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") };
        var result = await SkillScript.RunAsync(Agentic.Tooling.Execution.ExecutableResolver.Resolve("dotnet"),
            [.. AgenticCli.Command("digest"), "--validate-results", "--workspace", workspace.File("run"), .. approval], workspace.Path, environment, TestContext.Current.CancellationToken);
        TestOutput.WriteLine(result.Stdout + result.Stderr);
        return result;
    }

    /// <summary>The project files that the fake <c>dotnet</c> restored, or <see langword="null"/> when nothing was restored.</summary>
    private static string? RestoredProjects(TempDirectory workspace) =>
        File.Exists(workspace.File("bin/restored.txt")) ? File.ReadAllText(workspace.File("bin/restored.txt")) : null;

    private static IEnumerable<string> RestoredPackages(TempDirectory workspace) =>
        PackageReference().Matches(RestoredProjects(workspace) ?? string.Empty).Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal);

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

        return SkillScript.RunAsync("dotnet", [.. AgenticCli.Command("digest"), .. arguments], workingDirectory, environment, TestContext.Current.CancellationToken);
    }

    /// <summary>Commits a symbolic link through the index, because creating one on disk needs a privilege on Windows.</summary>
    private static async Task CommitLinkAsync(TempDirectory workspace, string repository, string link, string target)
    {
        var content = workspace.File("link-target");
        await File.WriteAllTextAsync(content, target, TestContext.Current.CancellationToken);
        var blob = (await SkillScript.RunAsync("git", ["hash-object", "-w", content], repository, null, TestContext.Current.CancellationToken)).Stdout.Trim();
        foreach (var arguments in new[]
                 {
                     new[] { "update-index", "--add", "--cacheinfo", $"120000,{blob},{link}" },
                     ["-c", "user.email=fixture@example.invalid", "-c", "user.name=Fixture", "-c", "commit.gpgsign=false", "commit", "-qm", "link"],
                 })
        {
            var git = await SkillScript.RunAsync("git", arguments, repository, null, TestContext.Current.CancellationToken);
            Assert.True(git.ExitCode == 0, git.Stderr);
        }
    }

    /// <summary>A <c>dotnet</c> whose <paramref name="failingStep"/> fails and whose test step records the given counts, or nothing when it is the failing one. It keeps every restored project in <c>restored.txt</c>. Like the .NET 10 SDK, it runs no test without the opt-in to Microsoft.Testing.Platform.</summary>
    private static async Task WriteFakeDotnetAsync(string bin, string failingStep, int ran, int failed)
    {
        Directory.CreateDirectory(bin);
        await File.WriteAllTextAsync(Path.Combine(bin, "result.trx"), $"""<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary><Counters total="{ran}" executed="{ran}" passed="{ran - failed}" failed="{failed}" /></ResultSummary></TestRun>""", TestContext.Current.CancellationToken);
        var testExit = failed > 0 ? 1 : 0;
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(Path.Combine(bin, "dotnet.cmd"), $"@echo off\r\nif \"%~1\"==\"{failingStep}\" exit /b 1\r\nif \"%~1\"==\"restore\" type *.csproj >> \"%~dp0restored.txt\" 2>nul\r\nif not \"%~1\"==\"test\" exit /b 0\r\nfindstr Microsoft.Testing.Platform global.json >nul || exit /b 1\r\nmkdir results\r\ncopy \"%~dp0result.trx\" results\\example.trx >nul\r\nexit /b {testExit}\r\n", TestContext.Current.CancellationToken);
            return;
        }

        var path = Path.Combine(bin, "dotnet");
        await File.WriteAllTextAsync(path, $"#!/bin/sh\n[ \"$1\" = \"{failingStep}\" ] && exit 1\n[ \"$1\" = restore ] && cat *.csproj >> \"$(dirname \"$0\")/restored.txt\"\n[ \"$1\" = test ] || exit 0\ngrep -q Microsoft.Testing.Platform global.json || exit 1\nmkdir results\ncp \"$(dirname \"$0\")/result.trx\" results/example.trx\nexit {testExit}\n", TestContext.Current.CancellationToken);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task CreateFixtureRepositoryAsync(string path, string documentationRoot, bool withProduct, string packageId = "Demo.Core", string projectName = "Demo.Core")
    {
        var project = Path.Combine(path, "src", "Demo.Core");
        Directory.CreateDirectory(project);
        var product = withProduct ? "\n    <Product>Demo</Product>" : string.Empty;
        await File.WriteAllTextAsync(Path.Combine(project, projectName + ".csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <PackageId>{packageId}</PackageId>{product}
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

    [GeneratedRegex("PackageReference Include=\"([^\"]+)\"")]
    private static partial Regex PackageReference();
}
