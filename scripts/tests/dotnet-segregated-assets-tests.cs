#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../skills/git-worktree-merge/scripts/GitProcess.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

// Deterministic structural, contract, and black-box CLI tests for dotnet-segregated-assets.
if (args.Length < 2 || !File.Exists(args[0]) || !Directory.Exists(args[1]))
{
    throw new ArgumentException("Pass <built segregate-assets.dll> <skills/dotnet-segregated-assets directory>.");
}

var app = Path.GetFullPath(args[0]);
var skillRoot = Path.GetFullPath(args[1]);
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var utf8NoBom = new UTF8Encoding(false);
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));

void AssertTrue(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// === 1. Skill structure and contract checks (from validate-skill.ps1) ===
string[] required =
[
    "SKILL.md", "FORMS.md", "evals/evals.json",
    "scripts/segregate-assets.cs", "scripts/ExecutableResolver.cs", "scripts/GitProcess.cs", "scripts/ProgressFile.cs", "scripts/windows-owned-process.cs",
    "references/app-vs-cdn.md", "references/local-development.md",
    "references/production-image.md", "references/static-web-assets-guardrail.md",
    "assets/Dockerfile", "assets/LocalDevelopment.Dockerfile", "assets/Assets.Dockerfile",
    "assets/compose.assets.yml", "assets/.dockerignore", "assets/docker-compose.dcproj",
    "assets/launchSettings.json", "assets/LocalPublishTarget.targets", "assets/ci-artifact-jobs.yml",
    "assets/ci-pipeline.yml",
];
foreach (var rel in required)
    AssertTrue(File.Exists(Path.Combine(skillRoot, rel.Replace('/', Path.DirectorySeparatorChar))), $"Missing required dotnet-segregated-assets file: {rel}");

var skill = File.ReadAllText(Path.Combine(skillRoot, "SKILL.md"));
foreach (var needle in new[]
{
    "codebeltnet/web-cdn-origin:2.0.0", "/cdnroot", "wwwroot", "authoring root", "<ordinary-project-profile>.Assets",
    "App assets", "CDN assets", "CopyToPublishDirectory=\"Never\"", "Static Web Assets", "65532", "orchestrat",
    "segregate-assets.cs", "generated-static-assets", "Boundaries", "AppTagHelperOptions", "CdnTagHelperOptions",
    "app-link", "app-script", "app-img", "cdn-link", "cdn-script", "cdn-img", "Automatic", "BaseUrlMode",
    "TagHelperBaseUrlMode", "ProtocolUriScheme", "ICacheBusting", "CacheBustingTagHelper", "AddCacheBusting",
    "runner never edits", "NuGet.org", "resolvedNuGetPackages", "latest-stable",
})
{
    AssertTrue(skill.Contains(needle, StringComparison.Ordinal), $"SKILL.md is missing required contract: {needle}");
}

var productionImage = File.ReadAllText(Path.Combine(skillRoot, "references", "production-image.md"));
var appVsCdn = File.ReadAllText(Path.Combine(skillRoot, "references", "app-vs-cdn.md"));
var localDevelopment = File.ReadAllText(Path.Combine(skillRoot, "references", "local-development.md"));
var runner = File.ReadAllText(Path.Combine(skillRoot, "scripts", "segregate-assets.cs"));

foreach (var needle in new[] { "https://api.nuget.org/v3/index.json", "PackageBaseAddress/3.0.0", "latest-stable", "DependencyResolutionFailed", "nuget-package-version", "AssetsProfileSuffix", "LaunchProfileNaming.Resolve", "ASSET_SOURCE_NOT_VERSIONED", "ASSET_IMAGE_NOT_VALIDATED_IN_CI", "com.microsoft.visual-studio.project-name", "HasVisualStudioProjectOptOut", "ArtifactFirstValidator", "UnsafeOriginDetector", "NoObsoleteVersionKey", "DockerfilesColocated", "NoSourceCompilation", "CiPublishesArtifact", "ComposeFileSelector", "BelongsToAnotherProject" })
    AssertTrue(runner.Contains(needle, StringComparison.Ordinal), $"segregate-assets.cs is missing required contract: {needle}");

foreach (var needle in new[] { "resolvedNuGetPackages", "Directory.Packages.props", "prerelease", "stop without proposing a package edit" })
    AssertTrue(appVsCdn.Contains(needle, StringComparison.OrdinalIgnoreCase), $"references/app-vs-cdn.md is missing package-version guidance: {needle}");

foreach (var staleSyntax in new[] { "app-href", "cdn-src", "app-src", "cdn-href", "app-image", "cdn-image" })
    AssertTrue(!appVsCdn.Contains(staleSyntax, StringComparison.OrdinalIgnoreCase), $"references/app-vs-cdn.md contains stale syntax: {staleSyntax}");

// Compose naming, Visual Studio Compose guidance and file placement (validate-skill.ps1 contracts dropped by the C# port).
foreach (var (name, text) in new[] { ("SKILL.md", skill), ("references/local-development.md", localDevelopment), ("references/production-image.md", productionImage) })
    AssertTrue(text.Contains("compose.assets.yml", StringComparison.Ordinal), $"{name} is missing Compose naming contract: compose.assets.yml");
AssertTrue(localDevelopment.Contains("docker compose -f compose.assets.yml", StringComparison.Ordinal), "references/local-development.md must show the canonical compose.assets.yml invocation.");
foreach (var needle in new[] { "Microsoft.Docker.Sdk", "DockerComposeBaseFilePath", "DockerDevelopmentMode", "DockerComposeProjectPath", "commandName: DockerCompose", "StartDebugging", "StartWithoutDebugging", "dhi.io/aspnetcore", "Dockerfile", "LocalDevelopment.Dockerfile", "LocalPublishDirectory", "artifacts/publish/", "dhi.io/aspnetcore:<channel>-alpine<version>-dev", "/remote_debugger/linux-musl-x64/vsdbg", "vsdbg --interpreter=vscode", "A `.dcproj` build or Compose CLI smoke test is not proof of debugger attachment", "directly builds the web service with `LocalDevelopment.Dockerfile`", "do not add `DockerfileFile` or `BuildingInsideVisualStudio`", "com.microsoft.visual-studio.project-name", "do not add `docker-compose.vs.release.yml`" })
    AssertTrue(skill.Contains(needle, StringComparison.Ordinal) || localDevelopment.Contains(needle, StringComparison.Ordinal) || productionImage.Contains(needle, StringComparison.Ordinal), $"The Visual Studio Compose guidance is missing required contract: {needle}");
foreach (var needle in new[] { "beside the web `.csproj`", "Never place a Dockerfile at the repository root", "assets/", "artifact-first" })
    AssertTrue(skill.Contains(needle, StringComparison.Ordinal) || localDevelopment.Contains(needle, StringComparison.Ordinal), $"The file-placement contract is missing from SKILL.md and references/local-development.md: {needle}");

using (var evalDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(skillRoot, "evals", "evals.json"))))
{
    var evals = evalDoc.RootElement.GetProperty("evals").EnumerateArray().ToList();
    string EvalText(JsonElement e) => (e.GetProperty("expected_output").GetString() ?? "") + "\n" + string.Join("\n", e.GetProperty("expectations").EnumerateArray().Select(x => x.GetString()));

    var cuemonEval = evals.FirstOrDefault(e => e.GetProperty("id").GetInt32() == 3);
    AssertTrue(cuemonEval.ValueKind == JsonValueKind.Object, "evals.json must retain Cuemon eval id 3");
    var cuemonText = EvalText(cuemonEval);
    foreach (var expected in new[] { "app-link", "app-script", "app-img", "cdn-link", "cdn-script", "cdn-img", "AppAssetOptions", "latest stable", "NuGet.org", "PackageVersion" })
        AssertTrue(cuemonText.Contains(expected, StringComparison.Ordinal), $"Cuemon eval missing: {expected}");

    var vsEval = evals.FirstOrDefault(e => e.GetProperty("id").GetInt32() == 14);
    AssertTrue(vsEval.ValueKind == JsonValueKind.Object, "evals.json must retain Visual Studio eval id 14");
    var placementEval = evals.FirstOrDefault(e => e.GetProperty("id").GetInt32() == 15);
    AssertTrue(placementEval.ValueKind == JsonValueKind.Object, "evals.json must retain placement eval id 15");
}

var cuemonFixtureLayout = File.ReadAllText(Path.Combine(skillRoot, "evals", "files", "cuemon-app", "Views", "Shared", "_Layout.cshtml"));
foreach (var staleSyntax in new[] { "app-href", "cdn-src", "app-src", "cdn-href", "app-image", "cdn-image" })
    AssertTrue(!cuemonFixtureLayout.Contains(staleSyntax, StringComparison.OrdinalIgnoreCase), $"Cuemon fixture contains stale syntax: {staleSyntax}");

foreach (var selector in new[] { "app-link", "app-script", "app-img", "cdn-link", "cdn-script", "cdn-img" })
    AssertTrue(runner.Contains($"<{selector}\\b", StringComparison.Ordinal), $"segregate-assets.cs missing selector: {selector}");
foreach (var invalid in new[] { "app-image", "cdn-image" })
    AssertTrue(!runner.Contains($"<{invalid}\\b", StringComparison.Ordinal), $"segregate-assets.cs contains invalid selector: {invalid}");

AssertTrue(File.ReadAllText(Path.Combine(skillRoot, "evals", "files", "cuemon-app", "Directory.Packages.props")).Contains("<PackageVersion Include=\"Cuemon.AspNetCore.Razor.TagHelpers\" Version=\"6.1.0\" />", StringComparison.Ordinal), "Cuemon fixture CPM version drifted");
AssertTrue(File.ReadAllText(Path.Combine(skillRoot, "evals", "files", "cuemon-app", "Tolk.Web.csproj")).Contains("<PackageReference Include=\"Cuemon.AspNetCore.Razor.TagHelpers\" />", StringComparison.Ordinal), "Cuemon fixture PackageReference drifted");

foreach (var vendor in new[] { "azure-pipelines", "gitlab-ci", "Jenkinsfile", "bitbucket-pipelines", "circleci", "teamcity" })
    AssertTrue(!productionImage.Contains(vendor, StringComparison.OrdinalIgnoreCase) && !runner.Contains(vendor, StringComparison.OrdinalIgnoreCase), $"Multi-vendor CI branch found: {vendor}");

var assetRoot = Path.Combine(skillRoot, "assets");
foreach (var dockerfile in new[] { "Dockerfile", "LocalDevelopment.Dockerfile" })
{
    var text = File.ReadAllText(Path.Combine(assetRoot, dockerfile));
    AssertTrue(text.Contains("COPY --chown=65532:65532 artifacts/publish/ .", StringComparison.Ordinal), $"assets/{dockerfile} missing artifact copy");
    AssertTrue(text.Contains("dhi.io/aspnetcore:", StringComparison.Ordinal), $"assets/{dockerfile} missing dhi.io/aspnetcore");
    foreach (var forbidden in new[] { "dotnet/sdk", "dotnet publish", "dotnet build", "dotnet restore", "adduser", "addgroup", "mcr.microsoft.com" })
        AssertTrue(!text.Contains(forbidden, StringComparison.OrdinalIgnoreCase), $"assets/{dockerfile} contains forbidden: {forbidden}");
}
AssertTrue(File.ReadAllText(Path.Combine(assetRoot, "Assets.Dockerfile")).Contains("FROM codebeltnet/web-cdn-origin:2.0.0", StringComparison.Ordinal), "Assets.Dockerfile missing base image");
var assetCompose = File.ReadAllText(Path.Combine(assetRoot, "compose.assets.yml"));
foreach (var needle in new[] { "web-app:", "app-assets:", "com.microsoft.visual-studio.project-name: \"\"", "read_only: true", "no-new-privileges:true", "LocalDevelopment.Dockerfile", "Assets.Dockerfile" })
    AssertTrue(assetCompose.Contains(needle, StringComparison.Ordinal), $"compose.assets.yml missing: {needle}");
foreach (var forbidden in new[] { "version:", "networks:" })
    AssertTrue(!assetCompose.Contains(forbidden, StringComparison.Ordinal), $"compose.assets.yml must not declare: {forbidden}");
AssertTrue(!Regex.IsMatch(File.ReadAllText(Path.Combine(assetRoot, ".dockerignore")), @"(?m)^\s*(\*\*/)?artifacts"), ".dockerignore must not exclude artifacts/");

var forms = File.ReadAllText(Path.Combine(skillRoot, "FORMS.md"));
foreach (var needle in new[] { "### cdn_equivalent", "plain-text", "### visual_studio_compose", "### web_host_port" })
    AssertTrue(forms.Contains(needle, StringComparison.Ordinal), $"FORMS.md missing: {needle}");

// === 2. Black-box CLI tests (from test-segregated-assets.ps1 + observability) ===
var workspace = Path.Combine(Path.GetTempPath(), "segregated-harness-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workspace);

async Task<Git.Result> InvokeRunnerAsync(params string[] runnerArgs) =>
    await Git.RunProcessAsync(Git.CreateStartInfo(dotnet, workspace, [app, .. runnerArgs]), stop.Token);

try
{
    var selfTest = await InvokeRunnerAsync("--self-test", "--json");
    AssertTrue(selfTest.Code == 0, $"--self-test exited {selfTest.Code}: {selfTest.Error}");
    using (var stDoc = JsonDocument.Parse(selfTest.Output))
    {
        AssertTrue(stDoc.RootElement.GetProperty("ok").GetBoolean(), "self-test ok should be true");
        AssertTrue(stDoc.RootElement.GetProperty("failed").GetInt32() == 0, "self-test failed should be 0");
    }

    var appDir = Path.Combine(workspace, "Web");
    Directory.CreateDirectory(Path.Combine(appDir, "wwwroot", "css"));
    File.WriteAllText(Path.Combine(appDir, "Web.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""", utf8NoBom);
    File.WriteAllText(Path.Combine(appDir, "Program.cs"), "// entrypoint", utf8NoBom);
    File.WriteAllText(Path.Combine(appDir, "wwwroot", "css", "site.css"), "body{}", utf8NoBom);

    var progressPath = Path.Combine(workspace, "seg-progress.json");
    var inspect = await InvokeRunnerAsync("inspect", "--repo-root", workspace, "--json", "--progress-file", progressPath);
    AssertTrue(inspect.Code == 0, $"inspect exited {inspect.Code}: {inspect.Error}");
    AssertTrue(Regex.IsMatch(inspect.Output, "\"classification\":\\s*\"Simple\""), "inspect did not classify Simple");
    AssertTrue(inspect.Error.Contains("[START]", StringComparison.Ordinal) && inspect.Error.Contains("[COMPLETE]", StringComparison.Ordinal), "inspect missing stderr observability");
    using (var pDoc = JsonDocument.Parse(File.ReadAllText(progressPath)))
        AssertTrue(pDoc.RootElement.GetProperty("state").GetString() == "succeeded", "progress file did not record succeeded");

    // Progress file overlap rejection.
    var overlap = await InvokeRunnerAsync("inspect", "--repo-root", workspace, "--json", "--progress-file", Path.Combine(appDir, "Web.csproj"));
    AssertTrue(overlap.Code == 64, $"progress file overlap should exit 64, got {overlap.Code}");

    var plan = await InvokeRunnerAsync("plan", "--repo-root", workspace, "--json", "--quiet", "--no-heartbeat");
    AssertTrue(plan.Code == 0, $"plan exited {plan.Code}: {plan.Error}");
    AssertTrue(plan.Output.Contains("publish-exclusion", StringComparison.Ordinal) && plan.Output.Contains("Assets.Dockerfile", StringComparison.Ordinal) && plan.Output.Contains("compose.assets.yml", StringComparison.Ordinal), "plan missing expected decisions");
    AssertTrue(Regex.IsMatch(plan.Output, "\"cdn-equivalent\"[\\s\\S]*?\"status\":\\s*\"skip\""), "plan did not skip cdn-equivalent");
    AssertTrue(!plan.Error.Contains("[START]", StringComparison.Ordinal), "--quiet should suppress [START] on stderr");

    var cuemonDir = Path.Combine(workspace, "Cuemon");
    Directory.CreateDirectory(Path.Combine(cuemonDir, "Views", "Shared"));
    File.WriteAllText(Path.Combine(cuemonDir, "Cuemon.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Cuemon.AspNetCore.Razor.TagHelpers" Version="1.0.0" /></ItemGroup></Project>""", utf8NoBom);
    File.WriteAllText(Path.Combine(cuemonDir, "Program.cs"), "using Cuemon.AspNetCore.Razor.TagHelpers;\nbuilder.Services.Configure<AppTagHelperOptions>(builder.Configuration.GetSection(\"App\"));\nbuilder.Services.Configure<CdnTagHelperOptions>(builder.Configuration.GetSection(\"Cdn\"));\nbuilder.Services.AddAssemblyCacheBusting();\nbuilder.Services.Configure<AppAssetOptions>(builder.Configuration.GetSection(\"Assets\"));\n", utf8NoBom);
    File.WriteAllText(Path.Combine(cuemonDir, "AppAssetOptions.cs"), "public sealed class AppAssetOptions { public string GetUrl(string path) => path; }", utf8NoBom);
    File.WriteAllText(Path.Combine(cuemonDir, "Views", "_ViewImports.cshtml"), "@addTagHelper *, Cuemon.AspNetCore.Razor.TagHelpers", utf8NoBom);
    File.WriteAllText(Path.Combine(cuemonDir, "Views", "Shared", "_Layout.cshtml"), "@inject Microsoft.Extensions.Options.IOptions<AppAssetOptions> AppAssets\n<app-link href=\"css/site.css\" />\n<app-img src=\"images/logo.svg\" alt=\"Logo\" />\n<cdn-script src=\"packages/htmx/2.0.4/htmx.min.js\"></cdn-script>\n<cdn-img src=\"packages/icons/logo.svg\" alt=\"Shared logo\" />\n@AppAssets.Value.GetUrl(\"~/css/site.css\")\n", utf8NoBom);

    var cuemonInspect = await InvokeRunnerAsync("inspect", "--repo-root", cuemonDir, "--json");
    AssertTrue(cuemonInspect.Code == 0, $"Cuemon inspect exited {cuemonInspect.Code}");
    AssertTrue(Regex.IsMatch(cuemonInspect.Output, "\"packageReference\":\\s*true")
        && Regex.IsMatch(cuemonInspect.Output, "\"appLinkMarkup\":\\s*true")
        && Regex.IsMatch(cuemonInspect.Output, "\"appImageMarkup\":\\s*true")
        && Regex.IsMatch(cuemonInspect.Output, "\"cdnImageMarkup\":\\s*true")
        && Regex.IsMatch(cuemonInspect.Output, "\"cuemonCacheBusting\":\\s*true")
        && Regex.IsMatch(cuemonInspect.Output, "\"competingAbstractions\":\\s*true")
        && Regex.IsMatch(cuemonInspect.Output, "\"legacyAttributeSyntax\":\\s*false"), "Cuemon inspect assertions failed");

    var apiDir = Path.Combine(workspace, "Api");
    Directory.CreateDirectory(apiDir);
    File.WriteAllText(Path.Combine(apiDir, "Api.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""", utf8NoBom);
    File.WriteAllText(Path.Combine(apiDir, "Program.cs"), "// entrypoint", utf8NoBom);
    var cdnOnlyPlan = await InvokeRunnerAsync("plan", "--repo-root", workspace, "-p", "Api/Api.csproj", "--cdn-equivalent", "--json");
    AssertTrue(cdnOnlyPlan.Code == 0 && Regex.IsMatch(cdnOnlyPlan.Output, "\"step\":\\s*\"cdn-equivalent\"[\\s\\S]*?\"status\":\\s*\"create\"") && !Regex.IsMatch(cdnOnlyPlan.Output, "\"status\":\\s*\"blocked\""), "CDN-only plan failed");

    var leakedPub = Path.Combine(workspace, "pub-leak");
    Directory.CreateDirectory(Path.Combine(leakedPub, "wwwroot", "css"));
    File.WriteAllText(Path.Combine(leakedPub, "wwwroot", "css", "site.css"), "body{}", utf8NoBom);
    var verifyLeak = await InvokeRunnerAsync("verify", "--repo-root", workspace, "-p", "Web/Web.csproj", "--publish-dir", leakedPub, "--json");
    AssertTrue(verifyLeak.Code == 66 && verifyLeak.Output.Contains("css/site.css", StringComparison.Ordinal), "verify did not detect leaked app asset");

    var cleanPub = Path.Combine(workspace, "pub-clean");
    Directory.CreateDirectory(Path.Combine(cleanPub, "wwwroot", "_content", "Lib"));
    File.WriteAllText(Path.Combine(cleanPub, "wwwroot", "_content", "Lib", "shared.css"), "/*shared*/", utf8NoBom);
    var verifyClean = await InvokeRunnerAsync("verify", "--repo-root", workspace, "-p", "Web/Web.csproj", "--publish-dir", cleanPub, "--json");
    AssertTrue(verifyClean.Code == 0 && verifyClean.Output.Contains("_content/Lib/shared.css", StringComparison.Ordinal), "verify failed on clean publish");

    var verifyIncompleteLocal = await InvokeRunnerAsync("verify", "--repo-root", workspace, "-p", "Web/Web.csproj", "--publish-dir", cleanPub, "--check-local", "--json");
    AssertTrue(verifyIncompleteLocal.Code == 66 && Regex.IsMatch(verifyIncompleteLocal.Output, "\"ok\":\\s*false"), "verify did not reject incomplete local topology");
}
finally
{
    if (Directory.Exists(workspace))
    {
        try { Directory.Delete(workspace, recursive: true); } catch { }
    }
}

Console.Out.WriteLine("dotnet-segregated-assets skill validation: PASS");
return 0;
