using System.Text;
using System.Text.Json;
using Agentic.Tooling.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box tests for <c>scripts/restore-missing-shared-assets.cs</c> in both .NET scaffold skills
/// and <c>scripts/resolve-package-versions.cs</c> in <c>dotnet-new-app-slnx</c>.
/// All upstream lookups hit a loopback HTTP server so tests are offline and deterministic.
/// </summary>
[Trait("Category", "Integration")]
public class RestoreSharedAssetsCharacterizationTest : Test
{
    private const string Root = "skills/demo/assets/shared";

    public RestoreSharedAssetsCharacterizationTest(ITestOutputHelper output) : base(output)
    {
    }

    public static TheoryData<string> Skills => new() { "dotnet-new-app-slnx", "dotnet-new-lib-slnx" };

    [Theory]
    [MemberData(nameof(Skills))]
    public async Task MissingManifest_ShouldFailWithExitCodeOneOnStderr(string skill)
    {
        using var skillRoot = new TempDirectory();

        var result = await RunAsync(skill, skillRoot.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Manifest not found at:", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[FAILED]", result.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Skills))]
    public async Task NothingMissing_ShouldReportAndExitZeroWithoutContactingUpstream(string skill)
    {
        using var skillRoot = new TempDirectory();
        WriteManifest(skillRoot.Path, "http://127.0.0.1:9/acme/agentic", ".editorconfig");
        WriteShared(skillRoot.Path, ".editorconfig", "root = true");

        var result = await RunAsync(skill, skillRoot.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("All shared assets present", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("[START]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", result.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Skills))]
    public async Task DryRun_ShouldListMissingFilesAndWriteNothing(string skill)
    {
        using var skillRoot = new TempDirectory();
        WriteManifest(skillRoot.Path, "http://127.0.0.1:9/acme/agentic", ".editorconfig", ".github/workflows/ci.yml", "present.txt");
        WriteShared(skillRoot.Path, "present.txt", "here");

        var result = await RunAsync(skill, skillRoot.Path, "-DryRun");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Missing shared assets (2):", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("   - .editorconfig", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("   - .github/workflows/ci.yml", result.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("present.txt", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("[DryRun] No files downloaded.", result.Stdout, StringComparison.Ordinal);
        Assert.False(File.Exists(SharedPath(skillRoot.Path, ".editorconfig")));
    }

    [Theory]
    [MemberData(nameof(Skills))]
    public async Task Restore_ShouldDownloadEveryMissingFileFromTheRawUpstreamPathAndWriteProgress(string skill)
    {
        using var skillRoot = new TempDirectory();
        using var progressRoot = new TempDirectory();
        var progressPath = progressRoot.File("restore-progress.json");
        var editorConfig = Encoding.UTF8.GetBytes("root = true\r\n[*]\r\nindent_style = space\r\n");
        var workflow = Encoding.UTF8.GetBytes("name: ci\non: push\n");
        await using var upstream = new LoopbackHttpServer(new Dictionary<string, byte[]>
        {
            [$"/acme/agentic/main/{Root}/.editorconfig"] = editorConfig,
            [$"/acme/agentic/main/{Root}/.github/workflows/ci.yml"] = workflow,
        });
        WriteManifest(skillRoot.Path, upstream.BaseUrl + "/acme/agentic", ".editorconfig", ".github/workflows/ci.yml");

        var result = await RunAsync(skill, skillRoot.Path, "--max-parallel", "2", "--progress-file", progressPath);

        TestOutput.WriteLine(result.Stdout);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Restored 2 file(s).", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(editorConfig, await File.ReadAllBytesAsync(SharedPath(skillRoot.Path, ".editorconfig"), TestContext.Current.CancellationToken));
        Assert.Equal(workflow, await File.ReadAllBytesAsync(SharedPath(skillRoot.Path, ".github/workflows/ci.yml"), TestContext.Current.CancellationToken));
        Assert.Equal(2, upstream.Requests.Count);
        Assert.True(File.Exists(progressPath));
        using var progressDoc = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken));
        Assert.Equal(ProgressFile.Schema, progressDoc.RootElement.GetProperty("schema").GetString());
        Assert.Equal("succeeded", progressDoc.RootElement.GetProperty("state").GetString());
    }

    [Theory]
    [MemberData(nameof(Skills))]
    public async Task UpstreamFailure_ShouldRestoreWhatItCanListTheRestAndExitOne(string skill)
    {
        using var skillRoot = new TempDirectory();
        await using var upstream = new LoopbackHttpServer(new Dictionary<string, byte[]>
        {
            [$"/acme/agentic/main/{Root}/.editorconfig"] = Encoding.UTF8.GetBytes("root = true"),
        });
        WriteManifest(skillRoot.Path, upstream.BaseUrl + "/acme/agentic", ".editorconfig", "gone.txt");

        var result = await RunAsync(skill, skillRoot.Path);

        TestOutput.WriteLine(result.Stdout);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Restored 1 file(s).", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("Failed to restore 1 file(s):", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("   - gone.txt", result.Stdout, StringComparison.Ordinal);
        Assert.True(File.Exists(SharedPath(skillRoot.Path, ".editorconfig")));
    }

    [Fact]
    public async Task ProgressFileOverlap_ShouldBeRejectedBeforeWriting()
    {
        using var skillRoot = new TempDirectory();
        WriteManifest(skillRoot.Path, "http://127.0.0.1:9/acme/agentic", ".editorconfig");
        var manifestPath = Path.Combine(skillRoot.Path, "assets", "shared.manifest.json");
        var before = await File.ReadAllTextAsync(manifestPath, TestContext.Current.CancellationToken);

        var result = await RunAsync("dotnet-new-app-slnx", skillRoot.Path, "--progress-file", manifestPath);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("overlaps", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await File.ReadAllTextAsync(manifestPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolvePackageVersions_ShouldNameAMissingTemplateOnStderr()
    {
        using var workspace = new TempDirectory();
        var templatePath = workspace.File("missing.props");

        var result = await SkillScript.RunAsync(
            "dotnet",
            [.. AgenticCli.Command("resolve-package-versions"), "--target-framework", "net10.0", "--template-path", templatePath],
            workspace.Path,
            null,
            TestContext.Current.CancellationToken);

        Assert.Equal((1, string.Empty), (result.ExitCode, result.Stdout));
        Assert.Contains($"Template file not found: {templatePath}", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolvePackageVersions_ShouldReturnStableListedCandidatesAcrossPagesAndWriteProgress()
    {
        using var workspace = new TempDirectory();
        var templatePath = workspace.File("Directory.Packages.props");
        await File.WriteAllTextAsync(templatePath, """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Codebelt.Extensions.Xunit.App" Version="{CODEBELT_EXTENSIONS_XUNIT_APP_VERSION}" />
                <PackageVersion Include="xunit.v3" Version="{XUNIT_V3_VERSION}" />
                <PackageVersion Include="Microsoft.AspNetCore.OpenApi" Version="{MICROSOFT_ASPNETCORE_OPENAPI_VERSION}" />
              </ItemGroup>
            </Project>
            """, TestContext.Current.CancellationToken);

        var progressPath = workspace.File("resolve-progress.json");
        var assembly = AgenticCli.Command("resolve-package-versions");
        await using var finalFeed = CreateSelfReferencingNuGetServer();

        var result = await SkillScript.RunAsync(
            "dotnet",
            [.. assembly, "--target-framework", "net10.0", "--template-path", templatePath, "--service-index-url", $"{finalFeed.BaseUrl}/v3/index.json", "--max-parallel", "2", "--progress-file", progressPath],
            workspace.Path,
            null,
            TestContext.Current.CancellationToken);

        TestOutput.WriteLine(result.Stderr);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("[START]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", result.Stderr, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(result.Stdout);
        var xunitApp = json.RootElement.GetProperty("{CODEBELT_EXTENSIONS_XUNIT_APP_VERSION}");
        Assert.Equal("13.0.0+build-1", xunitApp.GetProperty("version").GetString());
        Assert.Equal("provisional", xunitApp.GetProperty("compatibility_status").GetString());
        Assert.Equal("net10.0", xunitApp.GetProperty("target_framework").GetString());
        Assert.Equal(
            new[] { "13.0.0+build-1", "12.0.10", "12.0.2", "11.2.1" },
            xunitApp.GetProperty("candidate_versions").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("5.0.0", json.RootElement.GetProperty("{XUNIT_V3_VERSION}").GetProperty("version").GetString());
        Assert.Equal("11.0.0", json.RootElement.GetProperty("{MICROSOFT_ASPNETCORE_OPENAPI_VERSION}").GetProperty("version").GetString());

        using var progressDoc = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken));
        Assert.Equal("succeeded", progressDoc.RootElement.GetProperty("state").GetString());

        // Reject --progress-file overlapping --template-path without altering the template.
        var overlap = await SkillScript.RunAsync(
            "dotnet",
            [.. assembly, "--target-framework", "net10.0", "--template-path", templatePath, "--progress-file", templatePath],
            workspace.Path,
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, overlap.ExitCode);
        Assert.Contains("overlaps", overlap.Stderr, StringComparison.OrdinalIgnoreCase);

        // A placeholder shared by two packages would keep only one package's versions in the keyed output.
        var shared = workspace.File("Shared.props");
        await File.WriteAllTextAsync(shared, """
            <Project>
              <ItemGroup>
                <PackageVersion Include="xunit.v3" Version="{SHARED_VERSION}" />
                <PackageVersion Include="Microsoft.AspNetCore.OpenApi" Version="{SHARED_VERSION}" />
              </ItemGroup>
            </Project>
            """, TestContext.Current.CancellationToken);
        var duplicate = await SkillScript.RunAsync(
            "dotnet",
            [.. assembly, "--target-framework", "net10.0", "--template-path", shared, "--service-index-url", $"{finalFeed.BaseUrl}/v3/index.json"],
            workspace.Path,
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(1, duplicate.ExitCode);
        Assert.Contains("{SHARED_VERSION}' is used by more than one PackageVersion", duplicate.Stderr, StringComparison.Ordinal);
    }

    private static LoopbackHttpServer CreateSelfReferencingNuGetServer()
    {
        var routes = new Dictionary<string, byte[]>();
        var server = new LoopbackHttpServer(routes);
        foreach (var pair in BuildNuGetRoutes(server.BaseUrl))
        {
            routes[pair.Key] = pair.Value;
        }
        return server;
    }

    private static Dictionary<string, byte[]> BuildNuGetRoutes(string baseUrl) => new()
    {
        ["/v3/index.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            // JSON-LD lets @type be an array; a resource of another type comes first.
            resources = new[]
            {
                new Dictionary<string, object> { ["@type"] = new[] { "SearchQueryService", "SearchQueryService/3.0.0-rc" }, ["@id"] = $"{baseUrl}/search/" },
                new Dictionary<string, object> { ["@type"] = new[] { "RegistrationsBaseUrl/3.6.0" }, ["@id"] = $"{baseUrl}/reg/" },
            },
        })),
        ["/reg/codebelt.extensions.xunit.app/index.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                new
                {
                    items = new object[]
                    {
                        new { catalogEntry = new { version = "12.0.2", listed = true } },
                        new { catalogEntry = new { version = "12.0.10", listed = true } },
                        new { catalogEntry = new { version = "12.1.0-preview.1", listed = true } },
                        new { catalogEntry = new { version = "13.0.0+build-1", listed = true } },
                        new { catalogEntry = new { version = "14.0.0", listed = false } },
                    },
                },
                new Dictionary<string, string> { ["@id"] = $"{baseUrl}/reg/older-page.json" },
            },
        })),
        ["/reg/older-page.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                new { catalogEntry = new { version = "11.2.1", listed = true } },
            },
        })),
        ["/reg/xunit.v3/index.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                new
                {
                    items = new object[]
                    {
                        new { catalogEntry = new { version = "3.2.2", listed = true } },
                        new { catalogEntry = new { version = "4.0.1", listed = true } },
                        new { catalogEntry = new { version = "4.1.0-preview.1", listed = true } },
                        new { catalogEntry = new { version = "5.0.0", listed = true } },
                    },
                },
            },
        })),
        ["/reg/microsoft.aspnetcore.openapi/index.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            items = new object[]
            {
                new
                {
                    items = new object[]
                    {
                        new { catalogEntry = new { version = "10.0.12", listed = true } },
                        new { catalogEntry = new { version = "11.0.0", listed = true } },
                    },
                },
            },
        })),
    };

    private static async Task<SkillScriptResult> RunAsync(string skill, string skillRoot, params string[] extra)
    {
        var assembly = AgenticCli.Command("restore-missing-shared-assets");
        return await SkillScript.RunAsync("dotnet", [.. assembly, "--skill-root", skillRoot, .. extra], skillRoot, null, TestContext.Current.CancellationToken);
    }

    private static void WriteManifest(string skillRoot, string repository, params string[] files)
    {
        Directory.CreateDirectory(Path.Combine(skillRoot, "assets"));
        File.WriteAllText(Path.Combine(skillRoot, "assets", "shared.manifest.json"), JsonSerializer.Serialize(new
        {
            upstream = new { repo = repository, branch = "main", root = Root },
            files,
        }));
    }

    private static void WriteShared(string skillRoot, string file, string content)
    {
        var path = SharedPath(skillRoot, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string SharedPath(string skillRoot, string file) => Path.Combine(skillRoot, "assets", "shared", file.Replace('/', Path.DirectorySeparatorChar));
}
