using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.WorktreeStateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Real temporary Git repository tests for generated .NET artifact classification during worktree cleanup verification.
/// </summary>
[Trait("Category", "Integration")]
public class WorktreeStateArtifactsTest : Test
{
    public WorktreeStateArtifactsTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task CleanMergedWorktreeWithDotNetBuildAndTestArtifacts_ShouldPassGateAndRemoveWorktreeAndBranch()
    {
        using var f = await CreateAsync();
        await f.Change(f.Target, ".gitignore", "*.local\nbin/\nobj/\nTestResults/\n.env\n");
        var source = await f.Add("agent/dotnet-clean", "dotnet-clean");
        Directory.CreateDirectory(Path.Combine(source, "src", "Sample"));
        await f.Change(source, Path.Combine("src", "Sample", "Sample.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        await f.Merge("agent/dotnet-clean", "--ff-only");
        var tip = await f.Ref("agent/dotnet-clean");

        IgnoredArtifactClassifierTest.SeedDotNetProjectArtifacts(source, Path.Combine("src", "Sample"), "Sample");
        IgnoredArtifactClassifierTest.SeedTestResults(source, "TestResults");

        await f.Gate("agent/dotnet-clean", source, tip);
        await f.Git(f.Target, "worktree", "remove", "--", source);
        Assert.False(Directory.Exists(source), "eligible worktree with generated .NET artifacts should be removed");

        await f.Gate("agent/dotnet-clean", "-", tip);
        await f.Git(f.Target, "branch", "-d", "--", "agent/dotnet-clean");
        Assert.Equal("unresolved", Source(await f.Inspect("agent/dotnet-clean")).GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task GeneratedArtifactsMixedWithValuableOrUnknownOrLinkedContent_ShouldBlockAndPreserveAllContent()
    {
        using var f = await CreateAsync();
        await f.Change(f.Target, ".gitignore", "*.local\nbin/\nobj/\nTestResults/\n.env\nappsettings.Development.json\n");
        var source = await f.Add("agent/dotnet-mixed", "dotnet-mixed");
        Directory.CreateDirectory(Path.Combine(source, "src", "Sample"));
        await f.Change(source, Path.Combine("src", "Sample", "Sample.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        await f.Merge("agent/dotnet-mixed", "--ff-only");
        var tip = await f.Ref("agent/dotnet-mixed");

        var projectDir = IgnoredArtifactClassifierTest.SeedDotNetProjectArtifacts(source, Path.Combine("src", "Sample"), "Sample");

        // Initially eligible before any valuable/unknown/linked content is added.
        await f.Gate("agent/dotnet-mixed", source, tip);

        // 1. State change before cleanup: valuable ignored file added alongside generated artifacts.
        var secretPath = Path.Combine(source, ".env");
        File.WriteAllText(secretPath, "API_KEY=secret");
        await f.Gate("agent/dotnet-mixed", source, tip, "source-state-unverified-or-dirty");
        Assert.True(File.Exists(secretPath), "ignored secret must be preserved");
        File.Delete(secretPath);

        // 2. Local config file inside bin/.
        var localConfig = Path.Combine(projectDir, "bin", "Release", "net10.0", "appsettings.Development.json");
        File.WriteAllText(localConfig, "{ \"ConnectionStrings\": { \"Default\": \"local\" } }");
        await f.Gate("agent/dotnet-mixed", source, tip, "source-state-unverified-or-dirty");
        Assert.True(File.Exists(localConfig), "local configuration must be preserved");
        File.Delete(localConfig);

        // 3. Unknown file inside obj/.
        var unknownInObj = Path.Combine(projectDir, "obj", "Release", "net10.0", "scratch-notes.txt");
        File.WriteAllText(unknownInObj, "keep these notes");
        await f.Gate("agent/dotnet-mixed", source, tip, "source-state-unverified-or-dirty");
        Assert.True(File.Exists(unknownInObj), "unknown file in obj/ must be preserved");
        File.Delete(unknownInObj);

        // 4. Symlink / junction inside bin/ pointing outside the worktree.
        var outside = Path.Combine(f.Root, "outside-target");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "valuable.txt"), "do not traverse");
        var link = Path.Combine(projectDir, "bin", "Release", "net10.0", "ext-link");
        Assert.True(IgnoredArtifactClassifierTest.TryCreateDirectoryLinkOrJunction(link, outside));
        await f.Gate("agent/dotnet-mixed", source, tip, "source-state-unverified-or-dirty");
        Assert.True(Directory.Exists(source), "blocked worktree must be preserved");
        Assert.True(File.Exists(Path.Combine(outside, "valuable.txt")), "junction target must be preserved");
    }
}
