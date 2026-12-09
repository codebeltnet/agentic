using System.Text;
using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box tests of the distributed <c>skills/dotnet-segregated-assets/scripts/segregate-assets.cs</c> command line:
/// its self-test, inspection, planning and publish verification against small fixture applications, with stdout kept
/// for JSON and progress on stderr.
/// </summary>
public sealed class SegregatedAssetsCommandLineTest(ITestOutputHelper output) : Test(output)
{
    private const string Tool = "skills/dotnet-segregated-assets/scripts/segregate-assets.cs";
    private static readonly UTF8Encoding Utf8 = new(false);

    [Fact]
    public async Task SelfTest_ShouldReportEveryInternalCheckPassed()
    {
        using var workspace = new TempDirectory();

        var result = await RunAsync(workspace.Path, "--self-test", "--json");

        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Stdout);
        Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(0, document.RootElement.GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task Inspect_ShouldClassifyASimpleAppRecordProgressAndRefuseToOverwriteAProjectFile()
    {
        using var workspace = new TempDirectory();
        var project = WebApp(workspace.Path, "Web");
        var progress = workspace.File("seg-progress.json");

        var inspect = await RunAsync(workspace.Path, "inspect", "--repo-root", workspace.Path, "--json", "--progress-file", progress);
        var overlap = await RunAsync(workspace.Path, "inspect", "--repo-root", workspace.Path, "--json", "--progress-file", project);

        Assert.Equal(0, inspect.ExitCode);
        Assert.Matches("\"classification\":\\s*\"Simple\"", inspect.Stdout);
        Assert.Contains("[START]", inspect.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", inspect.Stderr, StringComparison.Ordinal);
        using (var snapshot = JsonDocument.Parse(File.ReadAllText(progress)))
        {
            Assert.Equal("succeeded", snapshot.RootElement.GetProperty("state").GetString());
        }

        Assert.Equal(64, overlap.ExitCode);
        Assert.StartsWith("<Project", File.ReadAllText(project), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plan_ShouldExcludeAppAssetsFromPublishAndSkipTheCdnEquivalentQuietly()
    {
        using var workspace = new TempDirectory();
        WebApp(workspace.Path, "Web");

        var plan = await RunAsync(workspace.Path, "plan", "--repo-root", workspace.Path, "--json", "--quiet", "--no-heartbeat");

        Assert.Equal(0, plan.ExitCode);
        Assert.Contains("publish-exclusion", plan.Stdout, StringComparison.Ordinal);
        Assert.Contains("Assets.Dockerfile", plan.Stdout, StringComparison.Ordinal);
        Assert.Contains("compose.assets.yml", plan.Stdout, StringComparison.Ordinal);
        Assert.Matches("\"cdn-equivalent\"[\\s\\S]*?\"status\":\\s*\"skip\"", plan.Stdout);
        Assert.DoesNotContain("[START]", plan.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plan_ShouldCreateTheCdnEquivalentForAnApiWithoutAppAssets()
    {
        using var workspace = new TempDirectory();
        Directory.CreateDirectory(workspace.File("Api"));
        File.WriteAllText(workspace.File("Api/Api.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""", Utf8);
        File.WriteAllText(workspace.File("Api/Program.cs"), "// entrypoint", Utf8);

        var plan = await RunAsync(workspace.Path, "plan", "--repo-root", workspace.Path, "-p", "Api/Api.csproj", "--cdn-equivalent", "--json");

        Assert.Equal(0, plan.ExitCode);
        Assert.Matches("\"step\":\\s*\"cdn-equivalent\"[\\s\\S]*?\"status\":\\s*\"create\"", plan.Stdout);
        Assert.DoesNotMatch("\"status\":\\s*\"blocked\"", plan.Stdout);
    }

    [Fact]
    public async Task Inspect_ShouldRecognizeCuemonTagHelpersAndTheirCompetingAbstractions()
    {
        using var workspace = new TempDirectory();
        var app = workspace.File("Cuemon");
        Directory.CreateDirectory(Path.Combine(app, "Views", "Shared"));
        File.WriteAllText(Path.Combine(app, "Cuemon.csproj"), """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Cuemon.AspNetCore.Razor.TagHelpers" Version="1.0.0" /></ItemGroup></Project>""", Utf8);
        File.WriteAllText(Path.Combine(app, "Program.cs"), "using Cuemon.AspNetCore.Razor.TagHelpers;\nbuilder.Services.Configure<AppTagHelperOptions>(builder.Configuration.GetSection(\"App\"));\nbuilder.Services.Configure<CdnTagHelperOptions>(builder.Configuration.GetSection(\"Cdn\"));\nbuilder.Services.AddAssemblyCacheBusting();\nbuilder.Services.Configure<AppAssetOptions>(builder.Configuration.GetSection(\"Assets\"));\n", Utf8);
        File.WriteAllText(Path.Combine(app, "AppAssetOptions.cs"), "public sealed class AppAssetOptions { public string GetUrl(string path) => path; }", Utf8);
        File.WriteAllText(Path.Combine(app, "Views", "_ViewImports.cshtml"), "@addTagHelper *, Cuemon.AspNetCore.Razor.TagHelpers", Utf8);
        File.WriteAllText(Path.Combine(app, "Views", "Shared", "_Layout.cshtml"), "@inject Microsoft.Extensions.Options.IOptions<AppAssetOptions> AppAssets\n<app-link href=\"css/site.css\" />\n<app-img src=\"images/logo.svg\" alt=\"Logo\" />\n<cdn-script src=\"packages/htmx/2.0.4/htmx.min.js\"></cdn-script>\n<cdn-img src=\"packages/icons/logo.svg\" alt=\"Shared logo\" />\n@AppAssets.Value.GetUrl(\"~/css/site.css\")\n", Utf8);

        var inspect = await RunAsync(workspace.Path, "inspect", "--repo-root", app, "--json");

        Assert.Equal(0, inspect.ExitCode);
        foreach (var (signal, expected) in new[]
        {
            ("packageReference", true), ("appLinkMarkup", true), ("appImageMarkup", true), ("cdnImageMarkup", true),
            ("cuemonCacheBusting", true), ("competingAbstractions", true), ("legacyAttributeSyntax", false),
        })
        {
            Assert.Matches($"\"{signal}\":\\s*{(expected ? "true" : "false")}", inspect.Stdout);
        }
    }

    [Fact]
    public async Task Verify_ShouldRejectALeakedAppAssetAndAnIncompleteLocalTopologyButAcceptACleanPublish()
    {
        using var workspace = new TempDirectory();
        WebApp(workspace.Path, "Web");
        var leaked = workspace.File("pub-leak");
        Directory.CreateDirectory(Path.Combine(leaked, "wwwroot", "css"));
        File.WriteAllText(Path.Combine(leaked, "wwwroot", "css", "site.css"), "body{}", Utf8);
        var clean = workspace.File("pub-clean");
        Directory.CreateDirectory(Path.Combine(clean, "wwwroot", "_content", "Lib"));
        File.WriteAllText(Path.Combine(clean, "wwwroot", "_content", "Lib", "shared.css"), "/*shared*/", Utf8);

        var leak = await RunAsync(workspace.Path, "verify", "--repo-root", workspace.Path, "-p", "Web/Web.csproj", "--publish-dir", leaked, "--json");
        var accepted = await RunAsync(workspace.Path, "verify", "--repo-root", workspace.Path, "-p", "Web/Web.csproj", "--publish-dir", clean, "--json");
        var local = await RunAsync(workspace.Path, "verify", "--repo-root", workspace.Path, "-p", "Web/Web.csproj", "--publish-dir", clean, "--check-local", "--json");

        Assert.Equal(66, leak.ExitCode);
        Assert.Contains("css/site.css", leak.Stdout, StringComparison.Ordinal);
        Assert.Equal(0, accepted.ExitCode);
        Assert.Contains("_content/Lib/shared.css", accepted.Stdout, StringComparison.Ordinal);
        Assert.Equal(66, local.ExitCode);
        Assert.Matches("\"ok\":\\s*false", local.Stdout);
    }

    private static string WebApp(string root, string name)
    {
        var app = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(app, "wwwroot", "css"));
        var project = Path.Combine(app, name + ".csproj");
        File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""", Utf8);
        File.WriteAllText(Path.Combine(app, "Program.cs"), "// entrypoint", Utf8);
        File.WriteAllText(Path.Combine(app, "wwwroot", "css", "site.css"), "body{}", Utf8);
        return project;
    }

    private static async Task<SkillScriptResult> RunAsync(string workingDirectory, params string[] arguments)
    {
        var assembly = await BuiltSkillApp.GetAsync(Tool);
        return await SkillScript.RunAsync("dotnet", [assembly, .. arguments], workingDirectory, null, TestContext.Current.CancellationToken);
    }
}
