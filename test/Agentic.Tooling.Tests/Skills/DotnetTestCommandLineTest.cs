using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box tests of the distributed <c>dotnet-test</c> capability: project inspection
/// and its postconditions, package resolution against a loopback feed with <c>agentic-fake-process restore</c> standing
/// in for <c>dotnet restore</c>, and the migration verification gate.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DotnetTestCommandLineTest(ITestOutputHelper output) : Test(output)
{
    private const string Tool = "dotnet-test";
    private const string WebTest = "test/App.FunctionalTests/App.FunctionalTests.csproj";
    private static readonly UTF8Encoding Utf8 = new(false);

    [Fact]
    public async Task Inspect_ShouldClassifyEveryProjectByRoleHostAndPackageOwnership()
    {
        using var workspace = InspectWorkspace();
        var progress = workspace.File("inspect-progress.json");

        var run = await RunAsync(workspace.Path, null, "inspect", "--repo-root", workspace.Path, "--progress-file", progress);
        var overlap = await RunAsync(workspace.Path, null, "inspect", "--repo-root", workspace.Path, "--progress-file", workspace.File("Directory.Packages.props"));

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("[START]", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", run.Stderr, StringComparison.Ordinal);
        Assert.Equal("succeeded", JsonNode.Parse(File.ReadAllText(progress))!["state"]!.GetValue<string>());
        var report = JsonDocument.Parse(run.Stdout).RootElement;
        Assert.Equal(5, report.GetProperty("projectCount").GetInt32());
        var projects = report.GetProperty("projects").EnumerateArray().ToDictionary(p => p.GetProperty("project").GetString()!);
        var web = projects[WebTest];
        Assert.Equal("ASP.NET Core functional test", web.GetProperty("role").GetString());
        Assert.Equal("Ordinary unit test", projects["test/Widget.Tests/Widget.Tests.csproj"].GetProperty("role").GetString());
        Assert.Equal("v2", web.GetProperty("xunitGeneration").GetString());
        Assert.NotEqual(0, web.GetProperty("webApplicationFactoryUsages").GetArrayLength());
        Assert.Contains(web.GetProperty("packageOwnership").EnumerateArray(), p => p.GetProperty("id").GetString() == "xunit" && p.GetProperty("ownership").GetString() == "central");
        foreach (var (project, host) in new[]
        {
            (WebTest, "MinimalWebProgram"),
            ("test/Worker.FunctionalTests/Worker.FunctionalTests.csproj", "MinimalWorkerProgram"),
            ("test/Console.FunctionalTests/Console.FunctionalTests.csproj", "MinimalConsoleProgram"),
        })
        {
            Assert.Equal(host, projects[project].GetProperty("referencedApplications")[0].GetProperty("hostPattern").GetString());
        }

        foreach (var project in new[] { "test/Worker.FunctionalTests/Worker.FunctionalTests.csproj", "test/Console.FunctionalTests/Console.FunctionalTests.csproj", "test/Legacy.FunctionalTests/Legacy.FunctionalTests.csproj" })
        {
            Assert.Equal("Console or worker functional test", projects[project].GetProperty("role").GetString());
        }

        Assert.NotEqual(0, projects["test/Legacy.FunctionalTests/Legacy.FunctionalTests.csproj"].GetProperty("blockers").GetArrayLength());
        Assert.Equal(2, overlap.ExitCode);
    }

    [Fact]
    public async Task Inspect_ShouldAcceptAFocusedWebApplicationThatTheTestOwnsAndDisposes()
    {
        using var workspace = InspectWorkspace();
        Write(workspace, "test/App.FunctionalTests/HealthTest.cs", """using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest { public void Create() { using var application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>()); } }""");
        var focused = await RunAsync(workspace.Path, null, "inspect", "-RepoRoot", workspace.Path, "-ProjectPath", WebTest, "-ExpectedWebPattern", "Focused");
        Write(workspace, "test/App.FunctionalTests/HealthTest.cs", """using Codebelt.Extensions.Xunit; using Codebelt.Extensions.Xunit.Hosting; using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : Test { private readonly IHostTest _application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>()); protected override void OnDisposeManagedResources() { _application.Dispose(); base.OnDisposeManagedResources(); } protected override async ValueTask OnDisposeManagedResourcesAsync() { await _application.DisposeAsync(); await base.OnDisposeManagedResourcesAsync(); } }""");
        var owned = await RunAsync(workspace.Path, null, "inspect", "--repo-root", workspace.Path, "--project-path", WebTest, "--expected-web-pattern", "Focused");

        Assert.Equal(0, focused.ExitCode);
        var project = JsonDocument.Parse(focused.Stdout).RootElement.GetProperty("projects")[0];
        Assert.Equal(1, project.GetProperty("focusedWebApplicationTestFactoryUsages").GetArrayLength());
        Assert.Equal(1, project.GetProperty("managedWebApplicationFixtureUsages").GetArrayLength());
        Assert.Equal(0, project.GetProperty("directWebHostConstructions").GetArrayLength());
        Assert.Equal(0, owned.ExitCode);
        Assert.Equal(1, JsonDocument.Parse(owned.Stdout).RootElement.GetProperty("projects")[0].GetProperty("hostTestOwnerships").GetArrayLength());
    }

    [Theory]
    [InlineData("""using Codebelt.Extensions.Xunit; using Codebelt.Extensions.Xunit.Hosting; using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : Test { private readonly IHostTest _application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>()); protected override void OnDisposeManagedResources() { _application.Dispose(); base.OnDisposeManagedResources(); } }""", "both synchronous and asynchronous")]
    [InlineData("""using Microsoft.AspNetCore.Builder; using Microsoft.AspNetCore.TestHost; public class HealthTest { public void Create() { var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer(); } }""", "replacement host")]
    public async Task Inspect_ShouldBlockAFocusedWebTestThatLeaksOrRebuildsItsHost(string test, string blocker)
    {
        using var workspace = InspectWorkspace();
        Write(workspace, "test/App.FunctionalTests/HealthTest.cs", test);

        var run = await RunAsync(workspace.Path, null, "inspect", "--repo-root", workspace.Path, "--project-path", WebTest, "--expected-web-pattern", "Focused");

        Assert.Equal(2, run.ExitCode);
        Assert.Contains(JsonDocument.Parse(run.Stdout).RootElement.GetProperty("projects")[0].GetProperty("blockers").EnumerateArray(), b => b.GetString()!.Contains(blocker, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("test/App.FunctionalTests/HealthTest.cs", """using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : WebApplicationTest<Program, ManagedWebApplicationFixture<Program>> { public HealthTest(ManagedWebApplicationFixture<Program> fixture) : base(fixture) { } }""", WebTest, "--expected-web-pattern", "Shared", 0)]
    [InlineData("test/App.FunctionalTests/HealthTest.cs", """using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : WebApplicationTest<Program, BlockingManagedWebApplicationFixture<Program>> { public HealthTest(BlockingManagedWebApplicationFixture<Program> fixture) : base(fixture) { } }""", WebTest, "--expected-web-pattern", "Shared", 2)]
    [InlineData("test/Worker.FunctionalTests/WorkerTest.cs", """using Codebelt.Extensions.Xunit.Hosting; public class WorkerTest { public void Create() { using var application = ApplicationTestFactory.Create<Program>(hostFixture: new ManagedApplicationFixture<Program>()); } }""", "test/Worker.FunctionalTests/Worker.FunctionalTests.csproj", "--expected-application-pattern", "Focused", 0)]
    [InlineData("test/Console.FunctionalTests/ConsoleTest.cs", """using Codebelt.Extensions.Xunit.Hosting; public class ConsoleTest : ApplicationTest<Program, ManagedApplicationFixture<Program>> { public ConsoleTest(ManagedApplicationFixture<Program> fixture) : base(fixture) { } }""", "test/Console.FunctionalTests/Console.FunctionalTests.csproj", "--expected-application-pattern", "Shared", 0)]
    public async Task Inspect_ShouldCheckTheExpectedHostPattern(string file, string test, string project, string option, string pattern, int exitCode)
    {
        using var workspace = InspectWorkspace();
        Write(workspace, file, test);

        var run = await RunAsync(workspace.Path, null, "inspect", "--repo-root", workspace.Path, "--project-path", project, option, pattern);

        Assert.Equal(exitCode, run.ExitCode);
    }

    [Theory]
    [InlineData("11.0.10", true)]
    [InlineData("11.2.1", false)]
    public async Task Inspect_ShouldRecommendRaisingCodebeltXunitAppBelowItsFloor(string version, bool recommended)
    {
        using var workspace = InspectWorkspace();
        Write(workspace, "Directory.Packages.props", $"""<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="xunit.v3" Version="3.2.2" /><PackageVersion Include="Codebelt.Extensions.Xunit.App" Version="{version}" /></ItemGroup></Project>""");
        Write(workspace, WebTest, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="xunit.v3" /><PackageReference Include="Codebelt.Extensions.Xunit.App" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""");

        var run = await RunAsync(workspace.Path, null, "inspect", "--repo-root", workspace.Path, "--project-path", WebTest);

        Assert.Equal(recommended, run.Stdout.Contains($"Raise Codebelt.Extensions.Xunit.App from {version} to at least 11.1.0", StringComparison.Ordinal));
        Assert.Equal(recommended, run.Stdout.Contains("to at least 11.1.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvePackages_ShouldPickTheNewestStableVersionInVersionOrder()
    {
        await using var resolver = new Resolver();
        resolver.Feed.Package("stable.package", "11.0.0-rc.1", "10.0.0", "9.99.0", "9.98.0");

        var run = await resolver.RunAsync(["Stable.Package"], 2);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("10.0.0", Packages(run)["Stable.Package"].GetProperty("version").GetString());
    }

    [Fact]
    public async Task ResolvePackages_ShouldFallBackPastACandidateThatFailsToRestore()
    {
        await using var resolver = new Resolver(("FAKE_DOTNET_MODE", "FailPackageVersion"), ("FAKE_DOTNET_FAIL_PKG", "Fallback.Package"), ("FAKE_DOTNET_FAIL_VER", "3.0.0"));
        resolver.Feed.Package("fallback.package", "3.0.0", "2.0.0");

        var run = await resolver.RunAsync(["Fallback.Package"], 2);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("2.0.0", Packages(run)["Fallback.Package"].GetProperty("version").GetString());
        Assert.Equal(2, resolver.Restores().Length);
    }

    [Fact]
    public async Task ResolvePackages_ShouldRestoreTheCombinedSetAndRecoverFromAnIncompatibleCombination()
    {
        await using var resolver = new Resolver(("FAKE_DOTNET_MODE", "FailCombination"), ("FAKE_DOTNET_FAIL_COMBO", "Package.A=2.0.0;Package.B=2.0.0"));
        resolver.Feed.Package("package.a", "2.0.0", "1.0.0");
        resolver.Feed.Package("package.b", "2.0.0", "1.0.0");

        var run = await resolver.RunAsync(["Package.A", "Package.B"], 2);

        Assert.Equal(0, run.ExitCode);
        var packages = Packages(run);
        Assert.Equal("2.0.0", packages["Package.A"].GetProperty("version").GetString());
        Assert.Equal("1.0.0", packages["Package.B"].GetProperty("version").GetString());
        Assert.Equal("combined restore passed", packages["Package.A"].GetProperty("compatibility").GetString());
        Assert.Contains(resolver.Restores(), restore => restore.Contains(';', StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvePackages_ShouldFailClosedWithTheRestoreEvidence()
    {
        await using var resolver = new Resolver(("FAKE_DOTNET_MODE", "FailAll"));
        resolver.Feed.Package("failure.package", "2.0.0", "1.0.0");

        var run = await resolver.RunAsync(["Failure.Package"], 2);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("No stable 'Failure.Package' version", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("NU_TEST_RESTORE_FAILURE", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--package-id", "Evil\" /><Import Project=\"x")]
    [InlineData("--package-id", "../other")]
    [InlineData("--package-id", "$(Evil)")]
    [InlineData("--xunit-anchor-package-id", "../other")]
    public async Task ResolvePackages_ShouldRejectAnInvalidPackageIdBeforeAnyLookupOrRestore(string option, string id)
    {
        await using var resolver = new Resolver();

        var run = await resolver.RunAsync(["Stable.Package"], 1, [option, id]);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("is not a valid NuGet package id", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(resolver.Restores());
        Assert.Empty(resolver.Feed.Requests);
    }

    [Fact]
    public async Task ResolvePackages_ShouldNotServeAResultCachedFromAnotherSource()
    {
        await using var first = new Resolver();
        await using var second = new Resolver();
        first.Feed.Package("shared.package", "5.0.0");
        second.Feed.Package("shared.package", "4.0.0");
        var cache = first.Workspace.File("resolver-cache");

        var before = await first.RunAsync(["Shared.Package"], 1, ["--cache-directory", cache]);
        var after = await second.RunAsync(["Shared.Package"], 1, ["--cache-directory", cache]);

        Assert.Equal("5.0.0", Packages(before)["Shared.Package"].GetProperty("version").GetString());
        Assert.Equal("4.0.0", Packages(after)["Shared.Package"].GetProperty("version").GetString());
    }

    [Fact]
    public async Task ResolvePackages_ShouldReuseItsCacheWithoutFeedLookupsOrRestores()
    {
        await using var resolver = new Resolver();
        resolver.Feed.Package("cached.package", "5.0.0", "4.0.0");
        var cache = resolver.Workspace.File("resolver-cache");

        var first = await resolver.RunAsync(["Cached.Package"], 1, ["--cache-directory", cache]);
        var (restores, requests) = (resolver.Restores().Length, resolver.Feed.Requests.Count);
        var second = await resolver.RunAsync(["Cached.Package"], 1, ["--cache-directory", cache]);

        Assert.Equal(0, first.ExitCode);
        Assert.False(JsonDocument.Parse(first.Stdout).RootElement.GetProperty("cache").GetProperty("hit").GetBoolean());
        Assert.Equal(0, second.ExitCode);
        Assert.True(JsonDocument.Parse(second.Stdout).RootElement.GetProperty("cache").GetProperty("hit").GetBoolean());
        Assert.Equal("5.0.0", Packages(second)["Cached.Package"].GetProperty("version").GetString());
        Assert.Equal(restores, resolver.Restores().Length);
        Assert.Equal(requests, resolver.Feed.Requests.Count);
    }

    [Fact]
    public async Task ResolvePackages_ShouldTakeTheCandidateLimitFromTheEnvironment()
    {
        await using var resolver = new Resolver(("FAKE_DOTNET_MODE", "FailPackageVersion"), ("FAKE_DOTNET_FAIL_PKG", "Limited.Package"), ("FAKE_DOTNET_FAIL_VER", "4.0.0"), ("DOTNET_TEST_MAXIMUM_CANDIDATES", "1"));
        resolver.Feed.Package("limited.package", "4.0.0", "3.0.0");

        var run = await resolver.RunAsync(["Limited.Package"]);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("newest 1 candidates", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolvePackages_ShouldKeepXunitBelowTheAnchorMajorAndPinTheAnchorsOwnPackages()
    {
        await using var resolver = new Resolver();
        resolver.Feed.Package("codebelt.extensions.xunit", "11.2.1", "11.1.0");
        resolver.Nuspec("Codebelt.Extensions.Xunit", "11.2.1", ("xunit.v3.assert", "3.2.2"), ("xunit.v3.extensibility.core", "3.2.2"));
        resolver.Feed.Package("xunit.v3.assert", "4.0.0", "3.3.0", "3.2.2");
        resolver.Feed.Package("xunit.v3", "4.0.0", "3.3.0", "3.2.2");

        var run = await resolver.RunAsync(["Codebelt.Extensions.Xunit", "xunit.v3", "xunit.v3.assert"], 1);

        Assert.Equal(0, run.ExitCode);
        var anchor = JsonDocument.Parse(run.Stdout).RootElement.GetProperty("xunitAnchor");
        Assert.Equal("Codebelt.Extensions.Xunit", anchor.GetProperty("packageId").GetString());
        Assert.Equal(3, anchor.GetProperty("major").GetInt32());
        var packages = Packages(run);
        Assert.Equal("3.2.2", packages["xunit.v3.assert"].GetProperty("version").GetString());
        Assert.Contains("matched 1:1", packages["xunit.v3.assert"].GetProperty("constraint").GetString(), StringComparison.Ordinal);
        Assert.Equal("3.3.0", packages["xunit.v3"].GetProperty("version").GetString());
        Assert.Equal("11.2.1", packages["Codebelt.Extensions.Xunit"].GetProperty("version").GetString());
        Assert.DoesNotContain(resolver.Restores(), restore => restore.Contains("=4.0.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolvePackages_ShouldApplyTheAnchorCeilingBeforeLimitingCandidates()
    {
        await using var resolver = new Resolver();
        resolver.Feed.Package("codebelt.extensions.xunit", "11.2.1");
        resolver.Nuspec("Codebelt.Extensions.Xunit", "11.2.1", ("xunit.v3.assert", "3.2.2"));
        resolver.Feed.Package("xunit.v3", "4.0.1", "4.0.0", "3.2.2");

        var run = await resolver.RunAsync(["Codebelt.Extensions.Xunit", "xunit.v3"], 2);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("3.2.2", Packages(run)["xunit.v3"].GetProperty("version").GetString());
    }

    [Fact]
    public async Task ResolvePackages_ShouldFailWhenNoVersionFitsUnderTheAnchorMajor()
    {
        await using var resolver = new Resolver();
        resolver.Feed.Package("codebelt.extensions.xunit", "11.2.1");
        resolver.Nuspec("Codebelt.Extensions.Xunit", "11.2.1", ("xunit.v3.assert", "3.2.2"));
        resolver.Feed.Package("xunit.runner.visualstudio", "4.0.0");

        var run = await resolver.RunAsync(["Codebelt.Extensions.Xunit", "xunit.runner.visualstudio"], 2);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("at or below major 3", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolvePackages_ShouldFollowAnExplicitAnchorVersion()
    {
        await using var resolver = new Resolver();
        resolver.Feed.Package("codebelt.extensions.xunit", "12.0.0", "11.2.1");
        resolver.Nuspec("Codebelt.Extensions.Xunit", "12.0.0", ("xunit.v3.assert", "4.0.0"));
        resolver.Nuspec("Codebelt.Extensions.Xunit", "11.2.1", ("xunit.v3.assert", "3.2.2"));
        resolver.Feed.Package("xunit.v3", "4.0.0", "3.2.2");

        var run = await resolver.RunAsync(["xunit.v3"], 1, ["--xunit-anchor-version", "11.2.1"]);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("11.2.1", JsonDocument.Parse(run.Stdout).RootElement.GetProperty("xunitAnchor").GetProperty("version").GetString());
        Assert.Equal("3.2.2", Packages(run)["xunit.v3"].GetProperty("version").GetString());
    }

    [Fact]
    public async Task Verify_ShouldRejectALaunderedFactoryFacadeWithAndWithoutGitHistory()
    {
        using var workspace = VerifyWorkspace();

        var withoutGit = await VerifyAsync(workspace);
        await GitInitAsync(workspace);
        var withGit = await VerifyAsync(workspace);

        AssertViolations(withoutGit, 1, ["LAUNDERED-FACADE", "WAF-RETAINED", "PATTERN-MISSING", "FIXTURE-MISSING", "LEGACY-PACKAGE-RETAINED"], ["CHURN-WITHOUT-CONVERSION"]);
        AssertViolations(withGit, 1, ["LAUNDERED-FACADE", "CHURN-WITHOUT-CONVERSION"], []);
        Assert.Matches(@"result\s+:\s+FAILED", withGit.Stdout);
    }

    [Fact]
    public async Task Verify_ShouldPassACompletedMigrationAndNameItsResolvedAnchor()
    {
        using var workspace = MigratedWorkspace();
        await GitInitAsync(workspace);

        var run = await VerifyAsync(workspace);

        AssertViolations(run, 0, [], ["LAUNDERED-FACADE", "WAF-RETAINED", "PATTERN-MISSING", "FIXTURE-MISSING", "LEGACY-PACKAGE-RETAINED", "CHURN-WITHOUT-CONVERSION", "XUNIT-ANCHOR-BREACH"]);
        Assert.Matches(@"result\s+:\s+PASSED", run.Stdout);
        Assert.Matches(@"anchor\s+:\s+Codebelt\.Extensions\.Xunit\.App 11\.2\.1", run.Stdout);
    }

    [Theory]
    [InlineData("Include=\"xunit.v3\" Version=\"3.2.2\"", "Include=\"xunit.v3\" Version=\"4.0.0\"", "xunit.v3 is pinned to 4.0.0")]
    [InlineData("Include=\"xunit.v3.assert\" Version=\"3.2.2\"", "Include=\"xunit.v3.assert\" Version=\"3.1.0\"", "declares 3.2.2")]
    public async Task Verify_ShouldRejectAnXunitPackageThatLeavesTheAnchor(string pinned, string drifted, string evidence)
    {
        using var workspace = MigratedWorkspace();
        await GitInitAsync(workspace);
        Write(workspace, "Directory.Packages.props", AnchoredPackages.Replace(pinned, drifted, StringComparison.Ordinal));

        var run = await VerifyAsync(workspace);

        AssertViolations(run, 1, ["XUNIT-ANCHOR-BREACH"], []);
        Assert.Contains(evidence, run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_ShouldOnlyWarnQuietlyWhenTheAnchorWasNeverRestored()
    {
        using var workspace = MigratedWorkspace();
        await GitInitAsync(workspace);
        File.Delete(workspace.File("test/App.FunctionalTests/obj/project.assets.json"));

        var run = await VerifyAsync(workspace, "--quiet", "--no-heartbeat");

        AssertViolations(run, 0, [], ["XUNIT-ANCHOR-BREACH"]);
        Assert.Contains("XUNIT-ANCHOR-UNVERIFIED", run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("[START]", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_ShouldRequireTheExpectedPattern()
    {
        using var workspace = MigratedWorkspace();

        var run = await RunAsync(workspace.Path, null, "verify", "--repo-root", workspace.Path, "--project-path", WebTest);

        Assert.Equal(2, run.ExitCode);
    }

    private const string AnchoredPackages = """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="Codebelt.Extensions.Xunit.App" Version="11.2.1" /><PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" /><PackageVersion Include="xunit.v3" Version="3.2.2" /><PackageVersion Include="xunit.v3.assert" Version="3.2.2" /><PackageVersion Include="xunit.runner.visualstudio" Version="3.1.5" /></ItemGroup></Project>""";

    private static TempDirectory InspectWorkspace()
    {
        var workspace = new TempDirectory();
        Write(workspace, "Directory.Packages.props", """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="xunit" Version="2.9.3" /><PackageVersion Include="xunit.v3" Version="3.2.2" /><PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" /></ItemGroup></Project>""");
        Write(workspace, "app/App.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
        Write(workspace, "app/Program.cs", """using Codebelt.Bootstrapper.Web; public class Program : MinimalWebProgram { public static void Main(string[] args) { var builder = CreateHostBuilder(args); var app = builder.Build(); app.MapGet("/", () => "ok"); app.Run(); } }""");
        Write(workspace, WebTest, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="xunit" /><PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""");
        Write(workspace, "test/App.FunctionalTests/HealthTest.cs", """using Microsoft.AspNetCore.Mvc.Testing; using Xunit.Abstractions; public class HealthTest : IClassFixture<WebApplicationFactory<Program>> { }""");
        Write(workspace, "src/Widget/Widget.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        Write(workspace, "test/Widget.Tests/Widget.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="xunit.v3" /><ProjectReference Include="../../src/Widget/Widget.csproj" /></ItemGroup></Project>""");
        Write(workspace, "worker/Worker.csproj", """<Project Sdk="Microsoft.NET.Sdk.Worker"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
        Write(workspace, "worker/Program.cs", """using Codebelt.Bootstrapper.Worker; public class Program : MinimalWorkerProgram { public static async Task Main(string[] args) { var builder = CreateHostBuilder(args); await builder.Build().RunAsync(); } }""");
        Write(workspace, "test/Worker.FunctionalTests/Worker.FunctionalTests.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../worker/Worker.csproj" /></ItemGroup></Project>""");
        Write(workspace, "console/Console.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
        Write(workspace, "console/Program.cs", """using Codebelt.Bootstrapper.Console; public class Program : MinimalConsoleProgram<Program> { public static async Task Main(string[] args) { var builder = CreateHostBuilder(args); await builder.Build().RunAsync(); } public override Task RunAsync(IServiceProvider services, CancellationToken token) => Task.CompletedTask; }""");
        Write(workspace, "test/Console.FunctionalTests/Console.FunctionalTests.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../console/Console.csproj" /></ItemGroup></Project>""");
        Write(workspace, "legacy/Legacy.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
        Write(workspace, "legacy/Program.cs", """System.Console.WriteLine("legacy");""");
        Write(workspace, "test/Legacy.FunctionalTests/Legacy.FunctionalTests.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../legacy/Legacy.csproj" /></ItemGroup></Project>""");
        return workspace;
    }

    // A web test still on a private WebApplicationFactory facade, with the anchor restored.
    private static TempDirectory VerifyWorkspace()
    {
        var workspace = new TempDirectory();
        Write(workspace, "app/App.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
        Write(workspace, "app/Program.cs", """public class Program { public static void Main(string[] args) { var builder = WebApplication.CreateBuilder(args); builder.Build().Run(); } }""");
        Write(workspace, "Directory.Packages.props", AnchoredPackages);
        Write(workspace, WebTest, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="Codebelt.Extensions.Xunit.App" /><PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" /><PackageReference Include="xunit.v3" /><PackageReference Include="xunit.v3.assert" /><PackageReference Include="xunit.runner.visualstudio" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""");
        Write(workspace, "test/App.FunctionalTests/AppTestApplication.cs", """
            using Microsoft.AspNetCore.Mvc.Testing;
            public sealed class AppTestApplication : IDisposable
            {
                private readonly WebApplicationFactory<Program> _factory;
                private AppTestApplication(WebApplicationFactory<Program> factory) { _factory = factory; }
                public static AppTestApplication Create() => new AppTestApplication(new AppApplicationFactory());
                public HttpClient CreateClient() => _factory.CreateClient();
                public void Dispose() { _factory.Dispose(); }
                private sealed class AppApplicationFactory : WebApplicationFactory<Program> { }
            }
            """);
        Write(workspace, "test/App.FunctionalTests/obj/project.assets.json", """{"version":3,"targets":{"net10.0":{"Codebelt.Extensions.Xunit.App/11.2.1":{"type":"package","dependencies":{"Codebelt.Extensions.Xunit":"11.2.1","xunit.v3.assert":"3.2.2","xunit.v3.extensibility.core":"3.2.2"}}}},"libraries":{}}""");
        return workspace;
    }

    // The same web test after a completed migration to the Codebelt host.
    private static TempDirectory MigratedWorkspace()
    {
        var workspace = VerifyWorkspace();
        File.Delete(workspace.File("test/App.FunctionalTests/AppTestApplication.cs"));
        Write(workspace, WebTest, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="Codebelt.Extensions.Xunit.App" /><PackageReference Include="xunit.v3" /><PackageReference Include="xunit.v3.assert" /><PackageReference Include="xunit.runner.visualstudio" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""");
        Write(workspace, "test/App.FunctionalTests/HealthTest.cs", """
            using Codebelt.Extensions.Xunit;
            using Codebelt.Extensions.Xunit.Hosting;
            using Codebelt.Extensions.Xunit.Hosting.AspNetCore;
            public class HealthTest : Test
            {
                private readonly IHostTest _application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>());
                protected override void OnDisposeManagedResources() { _application.Dispose(); base.OnDisposeManagedResources(); }
                protected override async ValueTask OnDisposeManagedResourcesAsync() { await _application.DisposeAsync(); await base.OnDisposeManagedResourcesAsync(); }
            }
            """);
        return workspace;
    }

    private static Task<SkillScriptResult> VerifyAsync(TempDirectory workspace, params string[] extra) =>
        RunAsync(workspace.Path, null, ["verify", "--repo-root", workspace.Path, "--project-path", WebTest, "--expected-web-pattern", "Focused", .. extra]);

    private static async Task GitInitAsync(TempDirectory workspace) =>
        Assert.Equal(0, (await SkillScript.RunAsync("git", ["init", "--quiet"], workspace.Path, null, TestContext.Current.CancellationToken)).ExitCode);

    private static void AssertViolations(SkillScriptResult run, int exitCode, string[] expected, string[] forbidden)
    {
        Assert.True(run.ExitCode == exitCode, $"Expected exit {exitCode}, got {run.ExitCode}.\n{run.Stdout}\n{run.Stderr}");
        Assert.All(expected, code => Assert.Contains($"[{code}]", run.Stdout, StringComparison.Ordinal));
        Assert.All(forbidden, code => Assert.DoesNotContain($"[{code}]", run.Stdout, StringComparison.Ordinal));
    }

    private static Dictionary<string, JsonElement> Packages(SkillScriptResult run) =>
        JsonDocument.Parse(run.Stdout).RootElement.GetProperty("packages").EnumerateArray().ToDictionary(p => p.GetProperty("packageId").GetString()!);

    private static void Write(TempDirectory workspace, string relative, string text)
    {
        var path = workspace.File(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, Utf8);
    }

    private static async Task<SkillScriptResult> RunAsync(string workingDirectory, IReadOnlyDictionary<string, string>? environment, params string[] arguments)
    {
        var assembly = AgenticCli.Command(Tool);
        return await SkillScript.RunAsync("dotnet", [.. assembly, .. arguments], workingDirectory, environment, TestContext.Current.CancellationToken);
    }

    // One resolver run's world: a loopback flat-container feed and a fake restore whose requests are logged.
    private sealed class Resolver(params (string Name, string Value)[] environment) : IAsyncDisposable
    {
        public TempDirectory Workspace { get; } = new();

        public FeedServer Feed { get; } = Flat(new FeedServer());

        public void Nuspec(string id, string version, params (string Id, string Version)[] dependencies)
        {
            var entries = string.Concat(dependencies.Select(d => $"<dependency id=\"{d.Id}\" version=\"{d.Version}\" exclude=\"Build,Analyzers\" />"));
            var groups = string.Concat(new[] { "net10.0", "net9.0" }.Select(tfm => $"<group targetFramework=\"{tfm}\">{entries}</group>"));
            var lower = id.ToLowerInvariant();
            Feed.Routes[$"/flat/{lower}/{version}/{lower}.nuspec"] = (200,
                $"<?xml version=\"1.0\" encoding=\"utf-8\"?><package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\"><metadata><id>{id}</id><version>{version}</version><dependencies>{groups}</dependencies></metadata></package>", 0);
        }

        public string[] Restores() => File.Exists(Log) ? [.. File.ReadAllLines(Log).Where(line => line.Length > 0)] : [];

        public Task<SkillScriptResult> RunAsync(string[] packages, int? maximumCandidates = null, string[]? extra = null)
        {
            List<string> arguments = ["resolve-packages", "--target-framework", "net10.0", "--role", "Unit", "--service-index-url", $"{Feed.Url}/v3/index.json", "--restore-executable", FakeProcess.Executable];
            foreach (var package in packages)
            {
                arguments.AddRange(["--package-id", package]);
            }

            if (maximumCandidates is { } maximum)
            {
                arguments.AddRange(["--maximum-candidates", maximum.ToString(CultureInfo.InvariantCulture)]);
            }

            var variables = environment.ToDictionary(variable => variable.Name, variable => variable.Value);
            variables["FAKE_DOTNET_LOG"] = Log;
            return DotnetTestCommandLineTest.RunAsync(Workspace.Path, variables, [.. arguments, .. extra ?? []]);
        }

        public async ValueTask DisposeAsync()
        {
            await Feed.DisposeAsync();
            Workspace.Dispose();
        }

        private string Log => Workspace.File("restore-requests.log");

        private static FeedServer Flat(FeedServer feed)
        {
            feed.Routes["/v3/index.json"] = (200, $$"""{"resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"{{feed.Url}}/flat/"}]}""", 0);
            return feed;
        }
    }
}
