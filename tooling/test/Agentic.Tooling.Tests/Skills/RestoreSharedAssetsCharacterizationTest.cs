using System.Text;
using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Characterization of <c>scripts/restore-missing-shared-assets.ps1</c> in both .NET scaffold skills:
/// what it prints, which exit code it returns and which files it writes. The upstream is a loopback HTTP
/// server, so the tests are offline and deterministic.
/// </summary>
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
    public async Task Restore_ShouldDownloadEveryMissingFileFromTheRawUpstreamPath(string skill)
    {
        using var skillRoot = new TempDirectory();
        var editorConfig = Encoding.UTF8.GetBytes("root = true\r\n[*]\r\nindent_style = space\r\n");
        var workflow = Encoding.UTF8.GetBytes("name: ci\non: push\n");
        await using var upstream = new LoopbackHttpServer(new Dictionary<string, byte[]>
        {
            [$"/acme/agentic/main/{Root}/.editorconfig"] = editorConfig,
            [$"/acme/agentic/main/{Root}/.github/workflows/ci.yml"] = workflow,
        });
        WriteManifest(skillRoot.Path, upstream.BaseUrl + "/acme/agentic", ".editorconfig", ".github/workflows/ci.yml");

        var result = await RunAsync(skill, skillRoot.Path);

        TestOutput.WriteLine(result.Stdout);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Restored 2 file(s).", result.Stdout, StringComparison.Ordinal);
        Assert.Equal(editorConfig, await File.ReadAllBytesAsync(SharedPath(skillRoot.Path, ".editorconfig"), TestContext.Current.CancellationToken));
        Assert.Equal(workflow, await File.ReadAllBytesAsync(SharedPath(skillRoot.Path, ".github/workflows/ci.yml"), TestContext.Current.CancellationToken));
        Assert.Equal(2, upstream.Requests.Count);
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

    private static Task<SkillScriptResult> RunAsync(string skill, string skillRoot, params string[] extra) =>
        SkillScript.RunPwshAsync($"skills/{skill}/scripts/restore-missing-shared-assets.ps1", ["-SkillRoot", skillRoot, .. extra], skillRoot, TestContext.Current.CancellationToken);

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
