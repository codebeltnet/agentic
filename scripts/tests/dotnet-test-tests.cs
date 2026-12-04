#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../skills/git-worktree-merge/scripts/GitProcess.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Execution;

// A copy of this compiled apphost named `fake-dotnet` handles `restore` calls for offline resolver tests.
if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "fake-dotnet")
{
    return FakeDotNetRestore.Run(args);
}

if (args.Length < 2 || !File.Exists(args[0]) || !Directory.Exists(args[1]))
{
    throw new ArgumentException("Pass <built dotnet-test.dll> <skills/dotnet-test directory>.");
}

var app = Path.GetFullPath(args[0]);
var skillRoot = Path.GetFullPath(args[1]);
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var utf8NoBom = new UTF8Encoding(false);
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));

var workRoot = Path.Combine(Path.GetTempPath(), "dotnet-test-suite-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workRoot);

static void WriteFile(string path, string content)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content, new UTF8Encoding(false));
}

static void AssertTrue(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void AssertEqual<T>(T actual, T expected, string because)
{
    if (!EqualityComparer<T>.Default.Equals(actual, expected))
        throw new InvalidOperationException($"Assertion failed: {because}. Expected '{expected}', got '{actual}'.");
}

async Task<Git.Result> RunToolAsync(string workingDirectory, IReadOnlyDictionary<string, string>? env, params string[] toolArgs)
{
    var psi = Git.CreateStartInfo(dotnet, workingDirectory, [app, .. toolArgs]);
    if (env is not null)
    {
        foreach (var (k, v) in env) psi.Environment[k] = v;
    }
    return await Git.RunProcessAsync(psi, stop.Token);
}

try
{
    // === 1. Skill structure and contract checks (from validate-skill.ps1) ===
    string[] required =
    [
        "SKILL.md", "FORMS.md", "evals/evals.json",
        "scripts/dotnet-test.cs", "scripts/TestInspection.cs", "scripts/PackageResolution.cs", "scripts/MigrationVerification.cs",
        "scripts/ExecutableResolver.cs", "scripts/GitProcess.cs", "scripts/ProgressFile.cs", "scripts/windows-owned-process.cs",
        "references/unit-tests.md", "references/web-functional-tests.md", "references/application-functional-tests.md",
        "references/bootstrapper-hosts.md", "references/xunit-v3-modernization.md", "references/migration-invariants.md",
        "assets/unit/BehaviorTest.cs", "assets/web/FocusedWebApplicationTest.cs", "assets/web/SharedWebApplicationTest.cs",
        "assets/application/FocusedApplicationTest.cs", "assets/application/SharedApplicationTest.cs",
        "assets/bootstrapper/console/Program.cs", "assets/bootstrapper/console/Startup.cs",
        "assets/bootstrapper/worker/Program.cs", "assets/bootstrapper/worker/Startup.cs", "assets/bootstrapper/worker/Worker.cs",
        "assets/bootstrapper/console-minimal/Program.cs", "assets/bootstrapper/worker-minimal/Program.cs",
        "assets/bootstrapper/web-minimal/Program.cs",
    ];
    foreach (var rel in required)
    {
        AssertTrue(File.Exists(Path.Combine(skillRoot, rel.Replace('/', Path.DirectorySeparatorChar))), $"Missing required dotnet-test file: {rel}");
    }

    var skillText = File.ReadAllText(Path.Combine(skillRoot, "SKILL.md"));
    foreach (var needle in new[] { "WebApplicationTestFactory", "ApplicationTestFactory", "ManagedWebApplicationFixture", "ManagedApplicationFixture", "scripts/dotnet-test.cs", "--expected-web-pattern", "--expected-application-pattern", "second composition root" })
        AssertTrue(skillText.Contains(needle, StringComparison.Ordinal), $"SKILL.md is missing required contract: {needle}");
    AssertTrue(skillText.Contains("An MTP executable run may supplement that gate but never replaces it", StringComparison.Ordinal), "SKILL.md must reject MTP executable substitution for requested dotnet test validation.");
    foreach (var needle in new[] { "What finishing looks like", "Wrapping the factory", "Renaming the seam", "Bumping packages instead" })
        AssertTrue(skillText.Contains(needle, StringComparison.Ordinal), $"SKILL.md must keep the named laundering failure mode: {needle}");

    var evalsText = File.ReadAllText(Path.Combine(skillRoot, "evals", "evals.json"));
    foreach (var needle in new[] { "WebApplicationTestFactory.Create<Program>", "ManagedWebApplicationFixture<Program>", "WebApplication.CreateBuilder", "scripts/dotnet-test.cs", "nested private CdnOriginApplicationFactory" })
        AssertTrue(evalsText.Contains(needle, StringComparison.Ordinal), $"Web eval is missing regression contract: {needle}");

    // === 2. Inspection regressions (from test-inspect-dotnet-tests.ps1) ===
    var inspectWorkspace = Path.Combine(workRoot, "inspect");
    Directory.CreateDirectory(inspectWorkspace);
    WriteFile(Path.Combine(inspectWorkspace, "Directory.Packages.props"), """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="xunit" Version="2.9.3" /><PackageVersion Include="xunit.v3" Version="3.2.2" /><PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" /></ItemGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "app/App.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "app/Program.cs"), """using Codebelt.Bootstrapper.Web; public class Program : MinimalWebProgram { public static void Main(string[] args) { var builder = CreateHostBuilder(args); var app = builder.Build(); app.MapGet("/", () => "ok"); app.Run(); } }""");
    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/App.FunctionalTests.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="xunit" /><PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/HealthTest.cs"), """using Microsoft.AspNetCore.Mvc.Testing; using Xunit.Abstractions; public class HealthTest : IClassFixture<WebApplicationFactory<Program>> { }""");
    WriteFile(Path.Combine(inspectWorkspace, "src/Widget/Widget.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "test/Widget.Tests/Widget.Tests.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="xunit.v3" /><ProjectReference Include="../../src/Widget/Widget.csproj" /></ItemGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "worker/Worker.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Worker"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "worker/Program.cs"), """using Codebelt.Bootstrapper.Worker; public class Program : MinimalWorkerProgram { public static async Task Main(string[] args) { var builder = CreateHostBuilder(args); await builder.Build().RunAsync(); } }""");
    WriteFile(Path.Combine(inspectWorkspace, "test/Worker.FunctionalTests/Worker.FunctionalTests.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../worker/Worker.csproj" /></ItemGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "console/Console.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "console/Program.cs"), """using Codebelt.Bootstrapper.Console; public class Program : MinimalConsoleProgram<Program> { public static async Task Main(string[] args) { var builder = CreateHostBuilder(args); await builder.Build().RunAsync(); } public override Task RunAsync(IServiceProvider services, CancellationToken token) => Task.CompletedTask; }""");
    WriteFile(Path.Combine(inspectWorkspace, "test/Console.FunctionalTests/Console.FunctionalTests.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../console/Console.csproj" /></ItemGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "legacy/Legacy.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "legacy/Program.cs"), """System.Console.WriteLine("legacy");""");
    WriteFile(Path.Combine(inspectWorkspace, "test/Legacy.FunctionalTests/Legacy.FunctionalTests.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><ProjectReference Include="../../legacy/Legacy.csproj" /></ItemGroup></Project>""");

    var inspectProgress = Path.Combine(workRoot, "inspect-progress.json");
    var allRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--progress-file", inspectProgress);
    AssertEqual(allRun.Code, 0, $"Full inspection should succeed: {allRun.Error}");
    AssertTrue(allRun.Error.Contains("[START]", StringComparison.Ordinal) && allRun.Error.Contains("[COMPLETE]", StringComparison.Ordinal), "inspect should emit stderr progress lines.");
    using (var pDoc = JsonDocument.Parse(File.ReadAllText(inspectProgress)))
        AssertEqual(pDoc.RootElement.GetProperty("state").GetString(), "succeeded", "inspect progress file should end in succeeded state");

    // Progress file overlap check.
    var overlapInspect = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--progress-file", Path.Combine(inspectWorkspace, "Directory.Packages.props"));
    AssertEqual(overlapInspect.Code, 2, "Overlapping progress file should exit 2");

    using (var reportDoc = JsonDocument.Parse(allRun.Output))
    {
        var report = reportDoc.RootElement;
        AssertEqual(report.GetProperty("projectCount").GetInt32(), 5, "Expected five projects");
        var byPath = report.GetProperty("projects").EnumerateArray().ToDictionary(p => p.GetProperty("project").GetString()!, p => p);
        var webProj = byPath["test/App.FunctionalTests/App.FunctionalTests.csproj"];
        var unitProj = byPath["test/Widget.Tests/Widget.Tests.csproj"];
        var workerProj = byPath["test/Worker.FunctionalTests/Worker.FunctionalTests.csproj"];
        var consoleProj = byPath["test/Console.FunctionalTests/Console.FunctionalTests.csproj"];
        var legacyProj = byPath["test/Legacy.FunctionalTests/Legacy.FunctionalTests.csproj"];
        AssertEqual(webProj.GetProperty("role").GetString(), "ASP.NET Core functional test", "web role");
        AssertEqual(unitProj.GetProperty("role").GetString(), "Ordinary unit test", "unit role");
        AssertEqual(workerProj.GetProperty("role").GetString(), "Console or worker functional test", "worker role");
        AssertEqual(consoleProj.GetProperty("role").GetString(), "Console or worker functional test", "console role");
        AssertTrue(legacyProj.GetProperty("role").GetString() == "Console or worker functional test" && legacyProj.GetProperty("blockers").GetArrayLength() >= 1, "Expected legacy executable Generic Host blocker");
        AssertEqual(webProj.GetProperty("xunitGeneration").GetString(), "v2", "web xUnit generation");
        AssertTrue(webProj.GetProperty("webApplicationFactoryUsages").GetArrayLength() >= 1, "Expected WebApplicationFactory usage");
        AssertTrue(webProj.GetProperty("packageOwnership").EnumerateArray().Any(p => p.GetProperty("id").GetString() == "xunit" && p.GetProperty("ownership").GetString() == "central"), "Expected central xunit package ownership");
        AssertEqual(webProj.GetProperty("referencedApplications")[0].GetProperty("hostPattern").GetString(), "MinimalWebProgram", "MinimalWebProgram");
        AssertEqual(workerProj.GetProperty("referencedApplications")[0].GetProperty("hostPattern").GetString(), "MinimalWorkerProgram", "MinimalWorkerProgram");
        AssertEqual(consoleProj.GetProperty("referencedApplications")[0].GetProperty("hostPattern").GetString(), "MinimalConsoleProgram", "MinimalConsoleProgram");
    }

    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/HealthTest.cs"), """using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest { public void Create() { using var application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>()); } }""");
    var focusedRun = await RunToolAsync(inspectWorkspace, null, "inspect", "-RepoRoot", inspectWorkspace, "-ProjectPath", "test/App.FunctionalTests/App.FunctionalTests.csproj", "-ExpectedWebPattern", "Focused");
    AssertEqual(focusedRun.Code, 0, $"Focused web postcondition should pass: {focusedRun.Error}");
    using (var doc = JsonDocument.Parse(focusedRun.Output))
    {
        var p = doc.RootElement.GetProperty("projects")[0];
        AssertEqual(p.GetProperty("focusedWebApplicationTestFactoryUsages").GetArrayLength(), 1, "focused usage");
        AssertEqual(p.GetProperty("managedWebApplicationFixtureUsages").GetArrayLength(), 1, "managed web fixture");
        AssertEqual(p.GetProperty("directWebHostConstructions").GetArrayLength(), 0, "no direct host");
    }

    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/HealthTest.cs"), """using Codebelt.Extensions.Xunit; using Codebelt.Extensions.Xunit.Hosting; using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : Test { private readonly IHostTest _application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>()); protected override void OnDisposeManagedResources() { _application.Dispose(); base.OnDisposeManagedResources(); } protected override async ValueTask OnDisposeManagedResourcesAsync() { await _application.DisposeAsync(); await base.OnDisposeManagedResourcesAsync(); } }""");
    var harnessRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/App.FunctionalTests/App.FunctionalTests.csproj", "--expected-web-pattern", "Focused");
    AssertEqual(harnessRun.Code, 0, "Focused harness with both dispose hooks should pass");
    using (var doc = JsonDocument.Parse(harnessRun.Output))
        AssertEqual(doc.RootElement.GetProperty("projects")[0].GetProperty("hostTestOwnerships").GetArrayLength(), 1, "IHostTest ownership record");

    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/HealthTest.cs"), """using Codebelt.Extensions.Xunit; using Codebelt.Extensions.Xunit.Hosting; using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : Test { private readonly IHostTest _application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>()); protected override void OnDisposeManagedResources() { _application.Dispose(); base.OnDisposeManagedResources(); } }""");
    var leakingRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/App.FunctionalTests/App.FunctionalTests.csproj", "--expected-web-pattern", "Focused");
    AssertEqual(leakingRun.Code, 2, "Incomplete disposal hooks should exit 2");
    using (var doc = JsonDocument.Parse(leakingRun.Output))
        AssertTrue(doc.RootElement.GetProperty("projects")[0].GetProperty("blockers").EnumerateArray().Any(b => b.GetString()!.Contains("both synchronous and asynchronous")), "Expected disposal blocker");

    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/HealthTest.cs"), """using Microsoft.AspNetCore.Builder; using Microsoft.AspNetCore.TestHost; public class HealthTest { public void Create() { var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer(); } }""");
    var manualRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/App.FunctionalTests/App.FunctionalTests.csproj", "--expected-web-pattern", "Focused");
    AssertEqual(manualRun.Code, 2, "Direct host reconstruction should exit 2");
    using (var doc = JsonDocument.Parse(manualRun.Output))
    {
        var p = doc.RootElement.GetProperty("projects")[0];
        AssertEqual(p.GetProperty("directWebHostConstructions").GetArrayLength(), 1, "direct construction evidence");
        AssertTrue(p.GetProperty("blockers").EnumerateArray().Any(b => b.GetString()!.Contains("replacement host")), "replacement-host blocker");
    }

    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/HealthTest.cs"), """using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : WebApplicationTest<Program, ManagedWebApplicationFixture<Program>> { public HealthTest(ManagedWebApplicationFixture<Program> fixture) : base(fixture) { } }""");
    var sharedWebRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/App.FunctionalTests/App.FunctionalTests.csproj", "--expected-web-pattern", "Shared");
    AssertEqual(sharedWebRun.Code, 0, "Shared web postcondition should pass");

    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/HealthTest.cs"), """using Codebelt.Extensions.Xunit.Hosting.AspNetCore; public class HealthTest : WebApplicationTest<Program, BlockingManagedWebApplicationFixture<Program>> { public HealthTest(BlockingManagedWebApplicationFixture<Program> fixture) : base(fixture) { } }""");
    var blockingRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/App.FunctionalTests/App.FunctionalTests.csproj", "--expected-web-pattern", "Shared");
    AssertEqual(blockingRun.Code, 2, "Blocking fixture should exit 2");

    WriteFile(Path.Combine(inspectWorkspace, "test/Worker.FunctionalTests/WorkerTest.cs"), """using Codebelt.Extensions.Xunit.Hosting; public class WorkerTest { public void Create() { using var application = ApplicationTestFactory.Create<Program>(hostFixture: new ManagedApplicationFixture<Program>()); } }""");
    var focusedAppRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/Worker.FunctionalTests/Worker.FunctionalTests.csproj", "--expected-application-pattern", "Focused");
    AssertEqual(focusedAppRun.Code, 0, "Focused application postcondition should pass");

    WriteFile(Path.Combine(inspectWorkspace, "test/Console.FunctionalTests/ConsoleTest.cs"), """using Codebelt.Extensions.Xunit.Hosting; public class ConsoleTest : ApplicationTest<Program, ManagedApplicationFixture<Program>> { public ConsoleTest(ManagedApplicationFixture<Program> fixture) : base(fixture) { } }""");
    var sharedAppRun = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/Console.FunctionalTests/Console.FunctionalTests.csproj", "--expected-application-pattern", "Shared");
    AssertEqual(sharedAppRun.Code, 0, "Shared application postcondition should pass");

    WriteFile(Path.Combine(inspectWorkspace, "Directory.Packages.props"), """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="xunit.v3" Version="3.2.2" /><PackageVersion Include="Codebelt.Extensions.Xunit.App" Version="11.0.10" /></ItemGroup></Project>""");
    WriteFile(Path.Combine(inspectWorkspace, "test/App.FunctionalTests/App.FunctionalTests.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="xunit.v3" /><PackageReference Include="Codebelt.Extensions.Xunit.App" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""");
    var belowFloor = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/App.FunctionalTests/App.FunctionalTests.csproj");
    AssertTrue(belowFloor.Output.Contains("Raise Codebelt.Extensions.Xunit.App from 11.0.10 to at least 11.1.0", StringComparison.Ordinal), "Expected version-floor recommendation");

    WriteFile(Path.Combine(inspectWorkspace, "Directory.Packages.props"), """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="xunit.v3" Version="3.2.2" /><PackageVersion Include="Codebelt.Extensions.Xunit.App" Version="11.2.1" /></ItemGroup></Project>""");
    var atFloor = await RunToolAsync(inspectWorkspace, null, "inspect", "--repo-root", inspectWorkspace, "--project-path", "test/App.FunctionalTests/App.FunctionalTests.csproj");
    AssertTrue(!atFloor.Output.Contains("to at least 11.1.0", StringComparison.Ordinal), "Did not expect version-floor recommendation at/above 11.1.0");

    // === 3. Package resolution regressions (from test-resolve-test-package-versions.ps1) ===
    var fakeDotnetPath = CreateFakeDotNetCopy(workRoot);
    var restoreLogFile = Path.Combine(workRoot, "restore-requests.log");
    await using var nugetServer = new MockNuGetFlatContainer();

    async Task<Git.Result> InvokeResolverAsync(string[] packages, int? maxCandidates = null, string? cacheDir = null, string? anchorVersion = null, Dictionary<string, string>? extraEnv = null)
    {
        var env = new Dictionary<string, string>
        {
            ["FAKE_DOTNET_LOG"] = restoreLogFile,
            ["FAKE_DOTNET_MODE"] = nugetServer.RestoreMode,
            ["FAKE_DOTNET_FAIL_PKG"] = nugetServer.FailPackageId ?? string.Empty,
            ["FAKE_DOTNET_FAIL_VER"] = nugetServer.FailVersion ?? string.Empty,
            ["FAKE_DOTNET_FAIL_COMBO"] = nugetServer.FailCombination ?? string.Empty,
        };
        if (extraEnv is not null) foreach (var (k, v) in extraEnv) env[k] = v;
        List<string> toolArgs = ["resolve-packages", "--target-framework", "net10.0", "--role", "Unit", "--service-index-url", $"{nugetServer.BaseUrl}/v3/index.json", "--restore-executable", fakeDotnetPath];
        foreach (var pkg in packages) { toolArgs.Add("--package-id"); toolArgs.Add(pkg); }
        if (maxCandidates is not null) { toolArgs.Add("--maximum-candidates"); toolArgs.Add(maxCandidates.Value.ToString()); }
        if (cacheDir is not null) { toolArgs.Add("--cache-directory"); toolArgs.Add(cacheDir); }
        if (anchorVersion is not null) { toolArgs.Add("--xunit-anchor-version"); toolArgs.Add(anchorVersion); }
        return await RunToolAsync(workRoot, env, [.. toolArgs]);
    }

    int CountRestoreRequests() => File.Exists(restoreLogFile) ? File.ReadAllLines(restoreLogFile).Count(l => !string.IsNullOrWhiteSpace(l)) : 0;
    string[] ReadRestoreRequests() => File.Exists(restoreLogFile) ? File.ReadAllLines(restoreLogFile).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray() : [];
    void ResetMocks()
    {
        nugetServer.Reset();
        if (File.Exists(restoreLogFile)) File.Delete(restoreLogFile);
    }

    // 3a. Stable candidate resolution
    ResetMocks();
    nugetServer.SetVersions("Stable.Package", ["11.0.0-rc.1", "10.0.0", "9.99.0", "9.98.0"]);
    var stable = await InvokeResolverAsync(["Stable.Package"], 2);
    AssertEqual(stable.Code, 0, $"stable candidate resolution should succeed: {stable.Error}");
    using (var doc = JsonDocument.Parse(stable.Output))
        AssertEqual(doc.RootElement.GetProperty("packages")[0].GetProperty("version").GetString(), "10.0.0", "stable versions must be numerically ordered and prereleases excluded");

    // 3b. Candidate fallback
    ResetMocks();
    nugetServer.SetVersions("Fallback.Package", ["3.0.0", "2.0.0"]);
    nugetServer.RestoreMode = "FailPackageVersion";
    nugetServer.FailPackageId = "Fallback.Package";
    nugetServer.FailVersion = "3.0.0";
    var fallback = await InvokeResolverAsync(["Fallback.Package"], 2);
    AssertEqual(fallback.Code, 0, "an older restorable candidate should be selected");
    using (var doc = JsonDocument.Parse(fallback.Output))
        AssertEqual(doc.RootElement.GetProperty("packages")[0].GetProperty("version").GetString(), "2.0.0", "candidate fallback should continue after a restore failure");
    AssertEqual(CountRestoreRequests(), 2, "the failed newest candidate and fallback candidate should both be tested");

    // 3c. Combined package set compatibility recovery
    ResetMocks();
    nugetServer.SetVersions("Package.A", ["2.0.0", "1.0.0"]);
    nugetServer.SetVersions("Package.B", ["2.0.0", "1.0.0"]);
    nugetServer.RestoreMode = "FailCombination";
    nugetServer.FailCombination = "Package.A=2.0.0;Package.B=2.0.0";
    var combined = await InvokeResolverAsync(["Package.A", "Package.B"], 2);
    AssertEqual(combined.Code, 0, "resolver should recover from an incompatible combined package set");
    using (var doc = JsonDocument.Parse(combined.Output))
    {
        var map = doc.RootElement.GetProperty("packages").EnumerateArray().ToDictionary(p => p.GetProperty("packageId").GetString()!, p => p);
        AssertEqual(map["Package.A"].GetProperty("version").GetString(), "2.0.0", "first package retained");
        AssertEqual(map["Package.B"].GetProperty("version").GetString(), "1.0.0", "second package fell back");
        AssertEqual(map["Package.A"].GetProperty("compatibility").GetString(), "combined restore passed", "compatibility label");
    }
    AssertTrue(ReadRestoreRequests().Any(r => r.Contains(';')), "compatibility must be tested with the combined package set");

    // 3d. Fail-closed with restore evidence
    ResetMocks();
    nugetServer.SetVersions("Failure.Package", ["2.0.0", "1.0.0"]);
    nugetServer.RestoreMode = "FailAll";
    var failed = await InvokeResolverAsync(["Failure.Package"], 2);
    AssertTrue(failed.Code != 0, "resolver restore failure must fail closed");
    AssertTrue(failed.Error.Contains("No stable 'Failure.Package' version", StringComparison.Ordinal), "failure output must identify package");
    AssertTrue(failed.Error.Contains("NU_TEST_RESTORE_FAILURE", StringComparison.Ordinal), "failure output must preserve restore evidence");

    // 3e. Cache reuse skips HTTP and restores
    ResetMocks();
    nugetServer.SetVersions("Cached.Package", ["5.0.0", "4.0.0"]);
    var cacheRoot = Path.Combine(workRoot, "resolver-cache");
    var firstCache = await InvokeResolverAsync(["Cached.Package"], 1, cacheDir: cacheRoot);
    AssertEqual(firstCache.Code, 0, "cache seed should succeed");
    using (var doc = JsonDocument.Parse(firstCache.Output))
        AssertEqual(doc.RootElement.GetProperty("cache").GetProperty("hit").GetBoolean(), false, "first call is live");
    var restoresBefore = CountRestoreRequests();
    var httpBefore = nugetServer.HttpRequests;
    var secondCache = await InvokeResolverAsync(["Cached.Package"], 1, cacheDir: cacheRoot);
    AssertEqual(secondCache.Code, 0, "cache reuse should succeed");
    using (var doc = JsonDocument.Parse(secondCache.Output))
    {
        AssertEqual(doc.RootElement.GetProperty("cache").GetProperty("hit").GetBoolean(), true, "second call is cache hit");
        AssertEqual(doc.RootElement.GetProperty("packages")[0].GetProperty("version").GetString(), "5.0.0", "cached package preserved");
    }
    AssertEqual(CountRestoreRequests(), restoresBefore, "cache reuse skips restores");
    AssertEqual(nugetServer.HttpRequests, httpBefore, "cache reuse skips NuGet HTTP lookups");

    // 3f. DOTNET_TEST_MAXIMUM_CANDIDATES env var
    ResetMocks();
    nugetServer.SetVersions("Limited.Package", ["4.0.0", "3.0.0"]);
    nugetServer.RestoreMode = "FailPackageVersion";
    nugetServer.FailPackageId = "Limited.Package";
    nugetServer.FailVersion = "4.0.0";
    var limited = await InvokeResolverAsync(["Limited.Package"], extraEnv: new() { ["DOTNET_TEST_MAXIMUM_CANDIDATES"] = "1" });
    AssertTrue(limited.Code != 0 && limited.Error.Contains("newest 1 candidates", StringComparison.Ordinal), "env candidate limit constrains default breadth");

    // 3g. xUnit anchor ceiling and 1:1 pinning
    ResetMocks();
    nugetServer.SetVersions("Codebelt.Extensions.Xunit", ["11.2.1", "11.1.0"]);
    nugetServer.SetNuspec("Codebelt.Extensions.Xunit", "11.2.1", new() { ["xunit.v3.assert"] = "3.2.2", ["xunit.v3.extensibility.core"] = "3.2.2" });
    nugetServer.SetVersions("xunit.v3.assert", ["4.0.0", "3.3.0", "3.2.2"]);
    nugetServer.SetVersions("xunit.v3", ["4.0.0", "3.3.0", "3.2.2"]);
    var anchored = await InvokeResolverAsync(["Codebelt.Extensions.Xunit", "xunit.v3", "xunit.v3.assert"], 1);
    AssertEqual(anchored.Code, 0, $"anchored resolution should succeed: {anchored.Error}");
    using (var doc = JsonDocument.Parse(anchored.Output))
    {
        AssertEqual(doc.RootElement.GetProperty("xunitAnchor").GetProperty("packageId").GetString(), "Codebelt.Extensions.Xunit", "anchor package");
        AssertEqual(doc.RootElement.GetProperty("xunitAnchor").GetProperty("major").GetInt32(), 3, "anchor major");
        var map = doc.RootElement.GetProperty("packages").EnumerateArray().ToDictionary(p => p.GetProperty("packageId").GetString()!, p => p);
        AssertEqual(map["xunit.v3.assert"].GetProperty("version").GetString(), "3.2.2", "1:1 anchor match");
        AssertTrue(map["xunit.v3.assert"].GetProperty("constraint").GetString()!.Contains("matched 1:1"), "1:1 constraint message");
        AssertEqual(map["xunit.v3"].GetProperty("version").GetString(), "3.3.0", "newest below anchor major");
        AssertEqual(map["Codebelt.Extensions.Xunit"].GetProperty("version").GetString(), "11.2.1", "anchor itself unconstrained");
    }
    AssertTrue(!ReadRestoreRequests().Any(r => r.Contains("=4.0.0")), "no candidate above the anchored major may reach a restore");

    // 3h. Anchor precedes candidate trim
    ResetMocks();
    nugetServer.SetVersions("Codebelt.Extensions.Xunit", ["11.2.1"]);
    nugetServer.SetNuspec("Codebelt.Extensions.Xunit", "11.2.1", new() { ["xunit.v3.assert"] = "3.2.2" });
    nugetServer.SetVersions("xunit.v3", ["4.0.1", "4.0.0", "3.2.2"]);
    var trimmed = await InvokeResolverAsync(["Codebelt.Extensions.Xunit", "xunit.v3"], 2);
    AssertEqual(trimmed.Code, 0, "candidate limit applies after anchored ceiling");
    using (var doc = JsonDocument.Parse(trimmed.Output))
        AssertEqual(doc.RootElement.GetProperty("packages").EnumerateArray().First(p => p.GetProperty("packageId").GetString() == "xunit.v3").GetProperty("version").GetString(), "3.2.2", "3.2.2 survived trim");

    // 3i. Ceiling failure when no version at/below anchor major exists
    ResetMocks();
    nugetServer.SetVersions("Codebelt.Extensions.Xunit", ["11.2.1"]);
    nugetServer.SetNuspec("Codebelt.Extensions.Xunit", "11.2.1", new() { ["xunit.v3.assert"] = "3.2.2" });
    nugetServer.SetVersions("xunit.runner.visualstudio", ["4.0.0"]);
    var ceiling = await InvokeResolverAsync(["Codebelt.Extensions.Xunit", "xunit.runner.visualstudio"], 2);
    AssertTrue(ceiling.Code != 0 && ceiling.Error.Contains("at or below major 3", StringComparison.Ordinal), "ceiling failure must name anchored major");

    // 3j. Explicit --xunit-anchor-version
    ResetMocks();
    nugetServer.SetVersions("Codebelt.Extensions.Xunit", ["12.0.0", "11.2.1"]);
    nugetServer.SetNuspec("Codebelt.Extensions.Xunit", "12.0.0", new() { ["xunit.v3.assert"] = "4.0.0" });
    nugetServer.SetNuspec("Codebelt.Extensions.Xunit", "11.2.1", new() { ["xunit.v3.assert"] = "3.2.2" });
    nugetServer.SetVersions("xunit.v3", ["4.0.0", "3.2.2"]);
    var pinned = await InvokeResolverAsync(["xunit.v3"], 1, anchorVersion: "11.2.1");
    AssertEqual(pinned.Code, 0, "explicit anchor version should resolve");
    using (var doc = JsonDocument.Parse(pinned.Output))
    {
        AssertEqual(doc.RootElement.GetProperty("xunitAnchor").GetProperty("version").GetString(), "11.2.1", "explicit anchor honored");
        AssertEqual(doc.RootElement.GetProperty("packages")[0].GetProperty("version").GetString(), "3.2.2", "ceiling followed pinned anchor");
    }

    // === 4. Migration verification gate regressions (from test-verify-dotnet-test-migration.ps1) ===
    var verifyWorkspace = Path.Combine(workRoot, "verify");
    Directory.CreateDirectory(verifyWorkspace);
    const string projectRel = "test/App.FunctionalTests/App.FunctionalTests.csproj";
    var packagesPath = Path.Combine(verifyWorkspace, "Directory.Packages.props");
    var testProjectPath = Path.Combine(verifyWorkspace, projectRel.Replace('/', Path.DirectorySeparatorChar));
    var harnessPath = Path.Combine(verifyWorkspace, "test/App.FunctionalTests/AppTestApplication.cs".Replace('/', Path.DirectorySeparatorChar));
    var assetsPath = Path.Combine(verifyWorkspace, "test/App.FunctionalTests/obj/project.assets.json".Replace('/', Path.DirectorySeparatorChar));

    const string anchoredPackages = """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="Codebelt.Extensions.Xunit.App" Version="11.2.1" /><PackageVersion Include="Microsoft.AspNetCore.Mvc.Testing" Version="10.0.0" /><PackageVersion Include="xunit.v3" Version="3.2.2" /><PackageVersion Include="xunit.v3.assert" Version="3.2.2" /><PackageVersion Include="xunit.runner.visualstudio" Version="3.1.5" /></ItemGroup></Project>""";
    const string legacyRefs = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="Codebelt.Extensions.Xunit.App" /><PackageReference Include="Microsoft.AspNetCore.Mvc.Testing" /><PackageReference Include="xunit.v3" /><PackageReference Include="xunit.v3.assert" /><PackageReference Include="xunit.runner.visualstudio" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""";
    const string migratedRefs = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="Codebelt.Extensions.Xunit.App" /><PackageReference Include="xunit.v3" /><PackageReference Include="xunit.v3.assert" /><PackageReference Include="xunit.runner.visualstudio" /><ProjectReference Include="../../app/App.csproj" /></ItemGroup></Project>""";
    const string launderedHarness = """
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
        """;
    const string migratedHarness = """
        using Codebelt.Extensions.Xunit;
        using Codebelt.Extensions.Xunit.Hosting;
        using Codebelt.Extensions.Xunit.Hosting.AspNetCore;
        public class HealthTest : Test
        {
            private readonly IHostTest _application = WebApplicationTestFactory.Create<Program>(hostFixture: new ManagedWebApplicationFixture<Program>());
            protected override void OnDisposeManagedResources() { _application.Dispose(); base.OnDisposeManagedResources(); }
            protected override async ValueTask OnDisposeManagedResourcesAsync() { await _application.DisposeAsync(); await base.OnDisposeManagedResourcesAsync(); }
        }
        """;

    WriteFile(Path.Combine(verifyWorkspace, "app/App.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
    WriteFile(Path.Combine(verifyWorkspace, "app/Program.cs"), """public class Program { public static void Main(string[] args) { var builder = WebApplication.CreateBuilder(args); builder.Build().Run(); } }""");
    WriteFile(packagesPath, anchoredPackages);
    WriteFile(testProjectPath, legacyRefs);
    WriteFile(harnessPath, launderedHarness);
    WriteFile(assetsPath, """{"version":3,"targets":{"net10.0":{"Codebelt.Extensions.Xunit.App/11.2.1":{"type":"package","dependencies":{"Codebelt.Extensions.Xunit":"11.2.1","xunit.v3.assert":"3.2.2","xunit.v3.extensibility.core":"3.2.2"}}}},"libraries":{}}""");

    void AssertCodes(string scenario, Git.Result run, int expectedExit, string[] expected, string[] forbidden)
    {
        AssertEqual(run.Code, expectedExit, $"[{scenario}] exit code. Out: {run.Output} Err: {run.Error}");
        foreach (var code in expected) AssertTrue(run.Output.Contains($"[{code}]", StringComparison.Ordinal), $"[{scenario}] expected violation [{code}].\n{run.Output}");
        foreach (var code in forbidden) AssertTrue(!run.Output.Contains($"[{code}]", StringComparison.Ordinal), $"[{scenario}] did not expect [{code}].\n{run.Output}");
    }

    var noGit = await RunToolAsync(verifyWorkspace, null, "verify", "--repo-root", verifyWorkspace, "--project-path", projectRel, "--expected-web-pattern", "Focused");
    AssertCodes("laundered facade without git", noGit, 1, ["LAUNDERED-FACADE", "WAF-RETAINED", "PATTERN-MISSING", "FIXTURE-MISSING", "LEGACY-PACKAGE-RETAINED"], ["CHURN-WITHOUT-CONVERSION"]);

    await Git.RunAsync(verifyWorkspace, stop.Token, ["init", "--quiet"]);
    var laundered = await RunToolAsync(verifyWorkspace, null, "verify", "--repo-root", verifyWorkspace, "--project-path", projectRel, "--expected-web-pattern", "Focused");
    AssertCodes("laundered facade", laundered, 1, ["LAUNDERED-FACADE", "CHURN-WITHOUT-CONVERSION"], []);
    AssertTrue(Regex.IsMatch(laundered.Output, @"result\s+:\s+FAILED"), "Expected FAILED verdict line");

    // Positive control: completed migration passes.
    File.Delete(harnessPath);
    WriteFile(Path.Combine(verifyWorkspace, "test/App.FunctionalTests/HealthTest.cs"), migratedHarness);
    WriteFile(testProjectPath, migratedRefs);
    var migrated = await RunToolAsync(verifyWorkspace, null, "verify", "--repo-root", verifyWorkspace, "--project-path", projectRel, "--expected-web-pattern", "Focused");
    AssertCodes("completed migration", migrated, 0, [], ["LAUNDERED-FACADE", "WAF-RETAINED", "PATTERN-MISSING", "FIXTURE-MISSING", "LEGACY-PACKAGE-RETAINED", "CHURN-WITHOUT-CONVERSION", "XUNIT-ANCHOR-BREACH"]);
    AssertTrue(Regex.IsMatch(migrated.Output, @"result\s+:\s+PASSED"), "Expected PASSED verdict line");
    AssertTrue(Regex.IsMatch(migrated.Output, @"anchor\s+:\s+Codebelt\.Extensions\.Xunit\.App 11\.2\.1"), "Expected resolved anchor in verdict");

    // xunit major breach
    WriteFile(packagesPath, anchoredPackages.Replace("Include=\"xunit.v3\" Version=\"3.2.2\"", "Include=\"xunit.v3\" Version=\"4.0.0\""));
    var anchorBreach = await RunToolAsync(verifyWorkspace, null, "verify", "--repo-root", verifyWorkspace, "--project-path", projectRel, "--expected-web-pattern", "Focused");
    AssertCodes("xunit major breach", anchorBreach, 1, ["XUNIT-ANCHOR-BREACH"], []);
    AssertTrue(anchorBreach.Output.Contains("xunit.v3 is pinned to 4.0.0", StringComparison.Ordinal), "Expected offending id and version");

    // anchored id exact drift
    WriteFile(packagesPath, anchoredPackages.Replace("Include=\"xunit.v3.assert\" Version=\"3.2.2\"", "Include=\"xunit.v3.assert\" Version=\"3.1.0\""));
    var exactBreach = await RunToolAsync(verifyWorkspace, null, "verify", "--repo-root", verifyWorkspace, "--project-path", projectRel, "--expected-web-pattern", "Focused");
    AssertCodes("anchored id drift", exactBreach, 1, ["XUNIT-ANCHOR-BREACH"], []);
    AssertTrue(exactBreach.Output.Contains("declares 3.2.2", StringComparison.Ordinal), "Expected declared anchor version");

    // unrestored anchor warning
    WriteFile(packagesPath, anchoredPackages);
    File.Delete(assetsPath);
    var unverified = await RunToolAsync(verifyWorkspace, null, "verify", "--repo-root", verifyWorkspace, "--project-path", projectRel, "--expected-web-pattern", "Focused", "--quiet", "--no-heartbeat");
    AssertCodes("unrestored anchor", unverified, 0, [], ["XUNIT-ANCHOR-BREACH"]);
    AssertTrue(unverified.Output.Contains("XUNIT-ANCHOR-UNVERIFIED", StringComparison.Ordinal), "Expected unverified warning");
    AssertTrue(!unverified.Error.Contains("[START]", StringComparison.Ordinal), "--quiet should suppress [START]");

    // missing expected pattern usage error
    var missingExp = await RunToolAsync(verifyWorkspace, null, "verify", "--repo-root", verifyWorkspace, "--project-path", projectRel);
    AssertEqual(missingExp.Code, 2, "Expected exit 2 without expected pattern");

    Console.Out.WriteLine("dotnet-test skill validation: PASS");
    return 0;
}
finally
{
    if (Directory.Exists(workRoot))
    {
        try { Directory.Delete(workRoot, recursive: true); } catch { }
    }
}

static string CreateFakeDotNetCopy(string root)
{
    var dir = Path.Combine(root, "fake-bin");
    Directory.CreateDirectory(dir);
    var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Process path unavailable.");
    var ext = Path.GetExtension(processPath);
    var dest = Path.Combine(dir, "fake-dotnet" + ext);
    var sourceDir = Path.GetDirectoryName(processPath)!;
    var baseName = Path.GetFileNameWithoutExtension(processPath);
    File.Copy(processPath, dest, overwrite: true);
    foreach (var sibling in Directory.EnumerateFiles(sourceDir))
    {
        var fileName = Path.GetFileName(sibling);
        if (fileName.Equals(Path.GetFileName(processPath), StringComparison.OrdinalIgnoreCase)) continue;
        File.Copy(sibling, Path.Combine(dir, fileName), overwrite: true);
    }
    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(dest, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
    return dest;
}

internal static class FakeDotNetRestore
{
    public static int Run(string[] arguments)
    {
        if (arguments.Length < 2 || arguments[0] != "restore")
        {
            Console.Error.WriteLine($"Unexpected fake-dotnet invocation: {string.Join(' ', arguments)}");
            return 2;
        }
        var projectPath = arguments[1];
        var doc = XDocument.Load(projectPath);
        var refs = doc.Descendants().Where(e => e.Name.LocalName == "PackageReference")
            .Select(e => (Id: e.Attribute("Include")?.Value ?? "", Version: e.Attribute("Version")?.Value ?? ""))
            .OrderBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
        var key = string.Join(';', refs.Select(r => $"{r.Id}={r.Version}"));
        var logFile = Environment.GetEnvironmentVariable("FAKE_DOTNET_LOG");
        if (!string.IsNullOrWhiteSpace(logFile)) File.AppendAllText(logFile, key + Environment.NewLine);

        var mode = Environment.GetEnvironmentVariable("FAKE_DOTNET_MODE") ?? "Success";
        var failPkg = Environment.GetEnvironmentVariable("FAKE_DOTNET_FAIL_PKG") ?? "";
        var failVer = Environment.GetEnvironmentVariable("FAKE_DOTNET_FAIL_VER") ?? "";
        var failCombo = Environment.GetEnvironmentVariable("FAKE_DOTNET_FAIL_COMBO") ?? "";

        string? failure = mode switch
        {
            "FailAll" => "NU_TEST_RESTORE_FAILURE: forced restore failure.",
            "FailPackageVersion" when refs.Any(r => r.Id == failPkg && r.Version == failVer) => "NU_TEST_RESTORE_FAILURE: forced candidate failure.",
            "FailCombination" when key == failCombo => "NU_TEST_RESTORE_FAILURE: forced combined-package failure.",
            _ => null,
        };
        if (failure is not null)
        {
            Console.Out.WriteLine(failure);
            return 1;
        }
        Console.Out.WriteLine("restore succeeded");
        return 0;
    }
}

internal sealed class MockNuGetFlatContainer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;
    private readonly Dictionary<string, string[]> versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> nuspecs = new(StringComparer.OrdinalIgnoreCase);

    public MockNuGetFlatContainer()
    {
        listener.Start();
        loop = Task.Run(AcceptAsync);
    }

    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    public int HttpRequests { get; private set; }
    public string RestoreMode { get; set; } = "Success";
    public string? FailPackageId { get; set; }
    public string? FailVersion { get; set; }
    public string? FailCombination { get; set; }

    public void Reset()
    {
        lock (versions) { versions.Clear(); nuspecs.Clear(); }
        HttpRequests = 0;
        RestoreMode = "Success";
        FailPackageId = null;
        FailVersion = null;
        FailCombination = null;
    }

    public void SetVersions(string id, string[] list)
    {
        lock (versions) versions[id.ToLowerInvariant()] = list;
    }

    public void SetNuspec(string id, string version, Dictionary<string, string> deps)
    {
        var entries = string.Join("", deps.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"<dependency id=\"{kv.Key}\" version=\"{kv.Value}\" exclude=\"Build,Analyzers\" />"));
        var groups = string.Join("", new[] { "net10.0", "net9.0" }.Select(tfm => $"<group targetFramework=\"{tfm}\">{entries}</group>"));
        var xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><package xmlns=\"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd\"><metadata><id>{id}</id><version>{version}</version><dependencies>{groups}</dependencies></metadata></package>";
        lock (versions) nuspecs[$"{id.ToLowerInvariant()}/{version.ToLowerInvariant()}"] = xml;
    }

    private async Task AcceptAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(cts.Token) ?? string.Empty;
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cts.Token))) { }

            HttpRequests++;
            var path = requestLine.Split(' ') is [_, var target, ..] ? target : "/";
            byte[] body;
            var status = "200 OK";
            var contentType = "application/json";

            if (path == "/v3/index.json")
            {
                body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    resources = new[]
                    {
                        new Dictionary<string, string> { ["@type"] = "PackageBaseAddress/3.0.0", ["@id"] = $"{BaseUrl}/flat/" },
                    },
                }));
            }
            else if (path.StartsWith("/flat/", StringComparison.Ordinal) && path.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            {
                var parts = path.Trim('/').Split('/');
                var key = $"{parts[1]}/{parts[2]}";
                string? xml;
                lock (versions) nuspecs.TryGetValue(key, out xml);
                if (xml is null) { status = "404 Not Found"; body = Encoding.UTF8.GetBytes("not found"); }
                else { contentType = "application/xml"; body = Encoding.UTF8.GetBytes(xml); }
            }
            else if (path.StartsWith("/flat/", StringComparison.Ordinal) && path.EndsWith("/index.json", StringComparison.OrdinalIgnoreCase))
            {
                var parts = path.Trim('/').Split('/');
                var id = parts[1];
                string[]? list;
                lock (versions) versions.TryGetValue(id, out list);
                if (list is null) { status = "404 Not Found"; body = Encoding.UTF8.GetBytes("not found"); }
                else { body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { versions = list })); }
            }
            else
            {
                status = "404 Not Found";
                body = Encoding.UTF8.GetBytes("not found");
            }

            var header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cts.Token);
            await stream.WriteAsync(body, cts.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync();
        listener.Stop();
        try { await loop; } catch { }
        cts.Dispose();
    }
}
