using System.Diagnostics;
using System.Text.Json;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The release entity resolver classifies a path from its existence at the resolved base and in the final state.
/// These are the cases of the former PowerShell test-resolve-release-entity.ps1, run against the .NET tool.
/// </summary>
public class ReleaseEntityTest : Test
{
    private const string Resolver = "skills/git-keep-a-changelog/scripts/resolve-release-entity.cs";

    public ReleaseEntityTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Entities_ShouldBeClassifiedFromBaseAndFinalStateExistence()
    {
        using var repository = await ArrangeAsync();

        Assert.Equal("Added", await ClassifyAsync(repository, "skills/dotnet-test"));
        Assert.Equal("Changed", await ClassifyAsync(repository, "skills/existing"));
        Assert.Equal("Removed", await ClassifyAsync(repository, "skills/legacy"));
        Assert.Equal("Unchanged", await ClassifyAsync(repository, "README.md"));
    }

    [Fact]
    public async Task RepeatedDraftRuns_ShouldRejectChangedAndFixedForANewCapability()
    {
        using var repository = await ArrangeAsync();
        await AssertSectionAsync(repository, "skills/dotnet-test", "Added", allowed: true);

        // An earlier changelog run recorded a draft; more commits followed on the same branch.
        repository.Write("CHANGELOG.md", "## [2.0.0]\n\n### Added\n\n- New dotnet-test capability.");
        await repository.CommitAsync("record unreleased draft");
        repository.Write("skills/dotnet-test/references/testing.md", "scoped properties, XML decoding, conflict routing, encoding fixes");
        await repository.CommitAsync("fix and harden new capability after draft");

        await AssertSectionAsync(repository, "skills/dotnet-test", "Added", allowed: true);
        await AssertSectionAsync(repository, "skills/dotnet-test", "Changed", allowed: false);
        await AssertSectionAsync(repository, "skills/dotnet-test", "Fixed", allowed: false);
        await AssertSectionAsync(repository, "skills/existing", "Changed", allowed: true);
        await AssertSectionAsync(repository, "skills/existing", "Fixed", allowed: true);
        await AssertSectionAsync(repository, "skills/existing", "Added", allowed: false);
        await AssertSectionAsync(repository, "skills/legacy", "Removed", allowed: true);
        await AssertSectionAsync(repository, "README.md", "Changed", allowed: false);
    }

    [Fact]
    public async Task PendingWork_ShouldCountOnlyWithIncludeWorktree()
    {
        using var repository = await ArrangeAsync();
        repository.Write("skills/pending/SKILL.md", "pending");

        Assert.Equal("Unchanged", await ClassifyAsync(repository, "skills/pending"));
        Assert.Equal("Added", await ClassifyAsync(repository, "skills/pending", "--include-worktree"));
        await AssertSectionAsync(repository, "skills/pending", "Added", allowed: true, "--include-worktree");
        await AssertSectionAsync(repository, "skills/pending", "Fixed", allowed: false, "--include-worktree");
    }

    [Theory]
    [InlineData("../outside", "without parent traversal")]
    [InlineData("", "Missing --entitypath")]
    public async Task InvalidEntityPaths_ShouldFailWithoutAResult(string path, string message)
    {
        using var repository = await ArrangeAsync();

        var result = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entity-path", path);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains(message, result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownBase_ShouldFailWithoutAResult()
    {
        using var repository = await ArrangeAsync();

        var result = await RunAsync(repository, "--base-commit", "no-such-ref", "--entity-path", "README.md");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("Git ref does not resolve to a commit: no-such-ref", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Observability_ShouldEmitProgressAndAtomicSnapshotAndSupportQuiet()
    {
        using var repository = await ArrangeAsync();
        using var scratch = new TempDirectory();
        var progressFile = scratch.File("progress.json");

        var result = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entity-path", "skills/dotnet-test", "--progress-file", progressFile);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Added", JsonDocument.Parse(result.Stdout).RootElement.GetProperty("classification").GetString());
        Assert.Contains("[START]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[PROGRESS]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("progressFile=", result.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.Stderr);
        using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(progressFile, TestContext.Current.CancellationToken)))
        {
            Assert.Equal("codebeltnet/agentic/progress/1", document.RootElement.GetProperty("schema").GetString());
            Assert.Equal("resolve-release-entity", document.RootElement.GetProperty("operation").GetString());
            Assert.Equal("succeeded", document.RootElement.GetProperty("state").GetString());
            Assert.Equal(0, document.RootElement.GetProperty("outcome").GetProperty("exitCode").GetInt32());
            Assert.False(document.RootElement.TryGetProperty("staleAfterUtc", out _));
        }

        var quiet = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entity-path", "skills/dotnet-test", "--quiet", "--progress-file", scratch.File("quiet.json"));
        Assert.Equal(0, quiet.ExitCode);
        Assert.Equal(result.Stdout, quiet.Stdout);
        Assert.DoesNotContain("[START]", quiet.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("[PROGRESS]", quiet.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("[HEARTBEAT]", quiet.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", quiet.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedCheck_ShouldRecordTerminalFailedProgressSnapshot()
    {
        using var repository = await ArrangeAsync();
        using var scratch = new TempDirectory();
        var progressFile = scratch.File("failed.json");

        var result = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entity-path", "skills/dotnet-test", "--section", "Fixed", "--progress-file", progressFile);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("[FAILED]", result.Stderr, StringComparison.Ordinal);
        Assert.Matches("section .+ is invalid", result.Stderr);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(progressFile, TestContext.Current.CancellationToken));
        Assert.Equal("failed", document.RootElement.GetProperty("state").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("outcome").GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task ProgressFile_ShouldRejectForeignFileAndEntityOverlap()
    {
        using var repository = await ArrangeAsync();
        using var scratch = new TempDirectory();
        var foreign = scratch.File("foreign.json");
        await File.WriteAllTextAsync(foreign, """{"mine":true}""", TestContext.Current.CancellationToken);

        var foreignResult = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entity-path", "README.md", "--progress-file", foreign);
        Assert.Equal(1, foreignResult.ExitCode);
        Assert.Empty(foreignResult.Stdout);
        Assert.Equal("""{"mine":true}""", await File.ReadAllTextAsync(foreign, TestContext.Current.CancellationToken));

        var readmePath = repository.File("README.md");
        var originalReadme = await File.ReadAllTextAsync(readmePath, TestContext.Current.CancellationToken);
        var overlapResult = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entity-path", "README.md", "--progress-file", readmePath);
        Assert.Equal(1, overlapResult.ExitCode);
        Assert.Empty(overlapResult.Stdout);
        Assert.Contains("overlaps", overlapResult.Stderr, StringComparison.Ordinal);
        Assert.Equal(originalReadme, await File.ReadAllTextAsync(readmePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SlowAndTimedOutGit_ShouldEmitHeartbeatsAndFailWithTerminalSnapshot()
    {
        using var repository = await ArrangeAsync();
        using var scratch = new TempDirectory();
        var shimDir = await BuildSlowGitShimAsync(scratch);
        var realGit = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "git.exe" : "git");
        var basePath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        Dictionary<string, string> Env(int delayMs) => new(StringComparer.Ordinal)
        {
            ["PATH"] = shimDir + Path.PathSeparator + basePath,
            ["ENTITY_TEST_REAL_GIT"] = realGit,
            ["ENTITY_TEST_DELAY_MS"] = delayMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        var slowProgress = scratch.File("slow.json");
        var slow = await RunAsync(repository, Env(2200), "--base-commit", repository.BaseCommit, "--entity-path", "skills/existing", "--heartbeat-seconds", "1", "--progress-file", slowProgress);
        Assert.Equal(0, slow.ExitCode);
        Assert.Equal("Changed", JsonDocument.Parse(slow.Stdout).RootElement.GetProperty("classification").GetString());
        Assert.Contains("[HEARTBEAT]", slow.Stderr, StringComparison.Ordinal);

        var noHeartbeat = await RunAsync(repository, Env(2200), "--base-commit", repository.BaseCommit, "--entity-path", "skills/existing", "--heartbeat-seconds", "1", "--no-heartbeat", "--progress-file", scratch.File("nobeat.json"));
        Assert.Equal(0, noHeartbeat.ExitCode);
        Assert.DoesNotContain("[HEARTBEAT]", noHeartbeat.Stderr, StringComparison.Ordinal);

        var timeoutProgress = scratch.File("timeout.json");
        var clock = Stopwatch.StartNew();
        var timedOut = await RunAsync(repository, Env(20000), "--base-commit", repository.BaseCommit, "--entity-path", "skills/existing", "--timeout-seconds", "5", "--heartbeat-seconds", "1", "--progress-file", timeoutProgress);
        Assert.Equal(1, timedOut.ExitCode);
        Assert.Empty(timedOut.Stdout);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"Expected timeout teardown under 12s, took {clock.Elapsed}");
        Assert.Contains("[HEARTBEAT]", timedOut.Stderr, StringComparison.Ordinal);
        Assert.Contains("[FAILED]", timedOut.Stderr, StringComparison.Ordinal);
        Assert.Contains("timed out", timedOut.Stderr, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(timeoutProgress, TestContext.Current.CancellationToken));
        Assert.Equal("failed", document.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task EntitiesFile_ShouldClassifyEveryEntityInOneRun()
    {
        using var repository = await ArrangeAsync();
        using var scratch = new TempDirectory();
        repository.Write("skills/pending/SKILL.md", "pending");
        repository.Write("README.md", "catalog with a pending edit");
        Directory.Delete(repository.File("skills/legacy")); // a checkout of HEAD leaves no empty folder behind
        var entities = scratch.File("entities.txt");
        await File.WriteAllTextAsync(entities, "skills/dotnet-test\nskills/existing\r\nskills/existing/SKILL.md\n\nskills/legacy\nREADME.md\nskills/pending\nskills/never\n", TestContext.Current.CancellationToken);

        var committed = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entities-file", entities, "--progress-file", scratch.File("committed.json"));
        var pending = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entities-file", entities, "--include-worktree", "--progress-file", scratch.File("pending.json"));

        Assert.True(committed.ExitCode == 0, committed.Stderr);
        Assert.Equal(["Added", "Changed", "Changed", "Removed", "Unchanged", "Unchanged", "Unchanged"], Classifications(committed));
        Assert.Contains("[COMPLETE]", committed.Stderr, StringComparison.Ordinal);
        Assert.Contains("7 entities: 1 Added, 2 Changed, 1 Removed, 3 Unchanged; 0 of 0 sections valid", committed.Stderr, StringComparison.Ordinal);
        var root = JsonDocument.Parse(committed.Stdout).RootElement;
        Assert.Equal(7, root.GetProperty("entity_count").GetInt32());
        Assert.Equal(0, root.GetProperty("section_checks").GetInt32());
        Assert.False(root.GetProperty("entities")[0].TryGetProperty("section", out _));

        Assert.True(pending.ExitCode == 0, pending.Stderr);
        Assert.Equal(["Added", "Changed", "Changed", "Removed", "Changed", "Added", "Unchanged"], Classifications(pending));
    }

    [Fact]
    public async Task EntitiesFile_ShouldReturnTheCompleteResultAndExitTwoWhenAProposedSectionIsRejected()
    {
        using var repository = await ArrangeAsync();
        using var scratch = new TempDirectory();
        var entities = scratch.File("entities.txt");
        var progressFile = scratch.File("progress.json");
        await File.WriteAllTextAsync(entities, "skills/dotnet-test\tAdded\nskills/dotnet-test\tfixed\nskills/legacy\tRemoved\nREADME.md\tChanged\nskills/existing\n", TestContext.Current.CancellationToken);

        var result = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entities-file", entities, "--progress-file", progressFile);

        Assert.Equal(2, result.ExitCode);
        var root = JsonDocument.Parse(result.Stdout).RootElement;
        Assert.Equal(4, root.GetProperty("section_checks").GetInt32());
        Assert.Equal(2, root.GetProperty("section_failures").GetInt32());
        var rows = root.GetProperty("entities").EnumerateArray().ToArray();
        Assert.Equal([true, false, true, false], rows.Take(4).Select(row => row.GetProperty("section_valid").GetBoolean()));
        Assert.Equal("Fixed", rows[1].GetProperty("section").GetString());
        Assert.False(rows[4].TryGetProperty("section_valid", out _));
        Assert.Contains("[FAILED]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("2 of 4 proposed sections rejected", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("skills/dotnet-test is Added, not Fixed (allowed: Added)", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("README.md is Unchanged, not Changed (allowed: none)", result.Stderr, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(progressFile, TestContext.Current.CancellationToken));
        Assert.Equal("failed", document.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("outcome").GetProperty("exitCode").GetInt32());
    }

    [Theory]
    [InlineData("skills/existing\n../outside\n", "--entities-file line 2: EntityPath must be a non-empty repository-relative path without parent traversal")]
    [InlineData("skills/existing\tAdded\tChanged\n", "--entities-file line 1: expected a path, optionally followed by one tab and a section.")]
    [InlineData("skills/existing\tLater\n", "--entities-file line 1: --section must be one of")]
    [InlineData("\n \n", "lists no entities")]
    public async Task MalformedEntitiesFile_ShouldFailWithoutAResult(string content, string message)
    {
        // The entities file is read before any Git process starts, so no repository history is needed.
        using var repository = new EntityRepository();
        using var scratch = new TempDirectory();
        var entities = scratch.File("entities.txt");
        await File.WriteAllTextAsync(entities, content, TestContext.Current.CancellationToken);

        var result = await RunAsync(repository, "--base-commit", "HEAD", "--entities-file", entities);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains(message, result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntitiesFile_ShouldNotCombineWithASingleEntityOrOverlapTheProgressFile()
    {
        using var repository = await ArrangeAsync();
        using var scratch = new TempDirectory();
        var entities = scratch.File("entities.txt");
        await File.WriteAllTextAsync(entities, "README.md\n", TestContext.Current.CancellationToken);

        var combined = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entities-file", entities, "--entity-path", "README.md");
        var overlap = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entities-file", entities, "--progress-file", entities);

        Assert.Equal(1, combined.ExitCode);
        Assert.Contains("--entities-file cannot be combined with --entity-path or --section.", combined.Stderr, StringComparison.Ordinal);
        Assert.Equal(1, overlap.ExitCode);
        Assert.Empty(overlap.Stdout);
        Assert.Contains("overlaps --entities-file", overlap.Stderr, StringComparison.Ordinal);
        Assert.Equal("README.md\n", await File.ReadAllTextAsync(entities, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// The large-release eval fixture: 211 branch commits and an early, partial 2.0.0 draft. Its designed outcomes are the
    /// truths the eval specifications grade against, and one resolver run classifies every changed path and module.
    /// </summary>
    [Fact]
    public async Task LargeReleaseFixture_ShouldClassifyEveryChangedPathAndModuleInOneRun()
    {
        using var fixture = new ReleaseScopeFixture();
        await fixture.ImportAsync("v2.0.0/platform", await File.ReadAllTextAsync(SkillScript.Path("skills/git-keep-a-changelog/evals/files/large-release/history.fi"), TestContext.Current.CancellationToken));
        var baseCommit = (await fixture.GitAsync("rev-parse", "v1.0.0^{commit}")).Trim();
        Assert.Equal("211", (await fixture.GitAsync("rev-list", "--count", $"{baseCommit}..HEAD")).Trim());
        var paths = (await fixture.GitAsync("diff", "--name-only", "--no-renames", baseCommit, "HEAD")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(123, paths.Length);
        var modules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["parquet-export"] = "Added", ["slack-delivery"] = "Added", ["webhook-delivery"] = "Added", ["s3-storage"] = "Added", ["scheduling"] = "Added",
            ["templating"] = "Added", ["localization"] = "Added", ["charts"] = "Added", ["row-filters"] = "Added", ["column-masking"] = "Added",
            ["encryption-at-rest"] = "Added", ["health-check"] = "Added", ["metrics"] = "Added", ["cli"] = "Added",
            ["csv-export"] = "Changed", ["json-export"] = "Changed", ["pdf-render"] = "Changed", ["mail-delivery"] = "Changed", ["retention"] = "Changed",
            ["audit-log"] = "Changed", ["currency"] = "Changed", ["timezone"] = "Changed", ["pagination"] = "Changed", ["auth-token"] = "Changed",
            ["legacy-xml"] = "Removed", ["legacy-ftp"] = "Removed", ["legacy-soap"] = "Removed",
            ["theme"] = "Unchanged", ["beta-sync"] = "Unchanged", ["rate-limit"] = "Unchanged", ["cache"] = "Unchanged",
        };
        using var scratch = new TempDirectory();
        var entities = scratch.File("entities.txt");
        await File.WriteAllLinesAsync(entities, [.. paths, .. modules.Keys.Select(name => $"modules/{name}")], TestContext.Current.CancellationToken);

        var result = await SkillScript.RunAsync(
            "dotnet",
            [await BuiltSkillApp.GetAsync(Resolver), "--repository", fixture.Repository, "--base-commit", baseCommit, "--entities-file", entities, "--quiet"],
            fixture.Repository,
            null,
            TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Stderr);
        var rows = JsonDocument.Parse(result.Stdout).RootElement.GetProperty("entities").EnumerateArray()
            .Select(row => (Path: row.GetProperty("entity_path").GetString()!, Classification: row.GetProperty("classification").GetString()!)).ToArray();
        Assert.Equal(paths.Length + modules.Count, rows.Length);
        Assert.DoesNotContain(rows.Take(paths.Length), row => row.Classification == "Unchanged");
        Assert.Equal(modules.Values, rows.Skip(paths.Length).Select(row => row.Classification));
        Assert.Contains(rows, row => row is { Path: "CHANGELOG.md", Classification: "Changed" });
    }

    private static string?[] Classifications(SkillScriptResult result) =>
        [.. JsonDocument.Parse(result.Stdout).RootElement.GetProperty("entities").EnumerateArray().Select(row => row.GetProperty("classification").GetString())];

    private static async Task<EntityRepository> ArrangeAsync()
    {
        var repository = new EntityRepository();
        await repository.GitAsync("init", "-q", "--initial-branch=main");
        repository.Write("skills/existing/SKILL.md", "existing v1");
        repository.Write("skills/legacy/SKILL.md", "legacy");
        repository.Write("README.md", "catalog");
        await repository.CommitAsync("base release");
        repository.BaseCommit = (await repository.GitAsync("rev-parse", "HEAD")).Trim();

        await repository.GitAsync("switch", "-q", "-c", "v2.0.0/entity-classification");
        repository.Write("skills/dotnet-test/SKILL.md", "initial");
        await repository.CommitAsync("introduce dotnet-test");
        repository.Write("skills/dotnet-test/references/testing.md", "refined");
        await repository.CommitAsync("refine dotnet-test");
        repository.Write("skills/existing/SKILL.md", "existing v2");
        File.Delete(repository.File("skills/legacy/SKILL.md"));
        await repository.CommitAsync("change existing and remove legacy");
        return repository;
    }

    private static async Task<string?> ClassifyAsync(EntityRepository repository, string path, params string[] extra)
    {
        var result = await RunAsync(repository, ["--base-commit", repository.BaseCommit, "--entity-path", path, .. extra]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return JsonDocument.Parse(result.Stdout).RootElement.GetProperty("classification").GetString();
    }

    private static async Task AssertSectionAsync(EntityRepository repository, string path, string section, bool allowed, params string[] extra)
    {
        var result = await RunAsync(repository, ["--base-commit", repository.BaseCommit, "--entity-path", path, "--section", section, .. extra]);
        if (allowed)
        {
            Assert.True(result.ExitCode == 0, $"{path} / {section}: {result.Stderr}");
            Assert.Contains(section, JsonDocument.Parse(result.Stdout).RootElement.GetProperty("allowed_sections").EnumerateArray().Select(item => item.GetString()));
        }
        else
        {
            Assert.True(result.ExitCode == 1, $"{path} / {section} should be rejected: {result.Stdout}");
            Assert.Matches("section .+ is invalid", result.Stderr);
        }
    }

    private static Task<SkillScriptResult> RunAsync(EntityRepository repository, params string[] arguments) =>
        RunAsync(repository, null, arguments);

    private static async Task<SkillScriptResult> RunAsync(EntityRepository repository, IReadOnlyDictionary<string, string>? environment, params string[] arguments) =>
        await SkillScript.RunAsync("dotnet", [await BuiltSkillApp.GetAsync(Resolver), "--repository", repository.Path, .. arguments], repository.Path, environment, TestContext.Current.CancellationToken);

    private static async Task<string> BuildSlowGitShimAsync(TempDirectory scratch)
    {
        var source = scratch.File("git.cs");
        await File.WriteAllTextAsync(source, """
            #:property TargetFramework=net10.0
            #:property RollForward=Major
            #:property PublishAot=false
            using System.Diagnostics;
            var delay = int.Parse(Environment.GetEnvironmentVariable("ENTITY_TEST_DELAY_MS") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            if (delay > 0 && args.Contains("diff")) Thread.Sleep(delay);
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ENTITY_TEST_REAL_GIT")!) { UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            child.WaitForExit();
            return child.ExitCode;
            """, TestContext.Current.CancellationToken);
        var artifacts = scratch.File("shim-build");
        var build = await SkillScript.RunAsync(
            "dotnet",
            ["build", source, "--artifacts-path", artifacts, "--nologo", "-v", "quiet"],
            scratch.Path,
            new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1" },
            TestContext.Current.CancellationToken);
        Assert.True(build.ExitCode == 0, $"git shim build failed: {build.Stdout}\n{build.Stderr}");
        var executable = Directory.EnumerateFiles(artifacts, OperatingSystem.IsWindows() ? "git.exe" : "git", SearchOption.AllDirectories)
            .First(path => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "git.runtimeconfig.json")));
        return Path.GetDirectoryName(executable)!;
    }

    private sealed class EntityRepository : IDisposable
    {
        private readonly TempDirectory workspace = new();

        public string Path => workspace.Path;

        public string BaseCommit { get; set; } = string.Empty;

        public string File(string relative) => System.IO.Path.Combine(Path, relative);

        public void Write(string relative, string content)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(File(relative))!);
            System.IO.File.WriteAllText(File(relative), content);
        }

        public Task CommitAsync(string message) => CommitAllAsync(message);

        public async Task<string> GitAsync(params string[] arguments)
        {
            var result = await SkillScript.RunAsync("git", arguments, Path, null, TestContext.Current.CancellationToken);
            Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {result.Stderr}");
            return result.Stdout;
        }

        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                System.IO.File.SetAttributes(file, FileAttributes.Normal);
            }

            workspace.Dispose();
        }

        private async Task CommitAllAsync(string message)
        {
            await GitAsync("add", "--all");
            await GitAsync("-c", "user.name=Test Author", "-c", "user.email=test-author@example.invalid", "-c", "maintenance.auto=false", "-c", "gc.auto=0", "commit", "-q", "-m", message);
        }
    }
}
