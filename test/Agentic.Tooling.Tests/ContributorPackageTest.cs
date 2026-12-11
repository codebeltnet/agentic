using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The contributor-local lifecycle of Codebelt.Agentic.Cli against the real dotnet pack, dnx and NuGet cache behavior,
/// isolated from the contributor's own state: a copy of the tool's sources, a private feed, a private global packages
/// folder, and a folder source standing in for nuget.org. One scenario, because each step starts from the state the
/// previous one leaves, exactly as a contributor's machine does. Its cost is the four real packs it verifies.
/// </summary>
public sealed class ContributorPackageTest(ITestOutputHelper output) : Test(output)
{
    private const string Version = "0.0.1";

    [Fact]
    public async Task Lifecycle_ShouldRunTheCurrentBuildOfAnUnpublishedVersionAndRetireItOncePublishedAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = CopyToolSources(temp.File("repo"));
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(packages, "unrelated.package", "1.0.0")).FullName;
        File.WriteAllText(Path.Combine(unrelated, "marker"), "untouched");
        var options = new ContributorPackageOptions(repository, temp.File("feed"), official, packages);
        var interim = Path.Combine(options.Feed, $"Codebelt.Agentic.Cli.{Version}.nupkg");
        var cached = Path.Combine(packages, "codebelt.agentic.cli", Version);
        using var log = new StringWriter();
        using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
        Task<PackageReadiness> Ensure(bool verifyOnly = false) => ContributorPackage.EnsureAsync(options, verifyOnly, progress, cancellation);

        try
        {
            // Initial setup: nothing published, nothing cached. The interim package is packed, acquired and runs.
            Assert.False((await Ensure(verifyOnly: true)).Ready);
            var first = await Ensure();
            Assert.True(first.Ready, first.Summary);
            var firstBuild = $"{Version}+local.{ContributorPackage.Fingerprint(repository)}";
            Assert.Equal(firstBuild, await RunAsync(packages, options.Feed));

            // An unchanged checkout is current: nothing is packed again.
            var stamp = File.GetLastWriteTimeUtc(interim);
            var current = await Ensure();
            Assert.True(current.Ready, current.Summary);
            Assert.Contains("nothing to rebuild", current.Summary, StringComparison.Ordinal);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(interim));

            // Changed compiled code under the same version replaces the cached package, which NuGet would otherwise keep.
            var program = Path.Combine(repository, "src", "Codebelt.Agentic.Cli", "Program.cs");
            File.AppendAllText(program, "\n// changed\n");
            var secondBuild = $"{Version}+local.{ContributorPackage.Fingerprint(repository)}";
            Assert.NotEqual(firstBuild, secondBuild);
            if (OperatingSystem.IsWindows())
            {
                // A running tool holds its files: the replacement fails before anything changes.
                var held = Directory.EnumerateFiles(cached, "agentic.dll", SearchOption.AllDirectories).Single();
                using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var inUse = await Ensure();
                    Assert.False(inUse.Ready);
                    Assert.Contains("running process", inUse.Summary, StringComparison.Ordinal);
                }

                Assert.Equal(firstBuild, await RunAsync(packages, options.Feed));
            }

            var rebuilt = await Ensure();
            Assert.True(rebuilt.Ready, rebuilt.Summary);
            Assert.Equal(secondBuild, await RunAsync(packages, options.Feed));
            Assert.Equal(ContributorPackage.Sha512(interim), ContributorPackage.ContentHash(cached));

            // A build that fails leaves the working package in place.
            var working = ContributorPackage.Sha512(interim);
            File.AppendAllText(program, "\nthis does not compile\n");
            var broken = await Ensure();
            Assert.False(broken.Ready);
            Assert.Contains("packing failed", broken.Summary, StringComparison.Ordinal);
            Assert.Equal(working, ContributorPackage.Sha512(interim));
            Assert.Equal(secondBuild, await RunAsync(packages, options.Feed));
            File.WriteAllText(program, File.ReadAllText(program).Replace("\nthis does not compile\n", "", StringComparison.Ordinal));

            // A delayed or failed publication: the official source cannot be reached, and the interim package stays.
            var unreachable = await ContributorPackage.EnsureAsync(options with { OfficialSource = "http://127.0.0.1:9/v3/index.json" }, false, progress, cancellation);
            Assert.True(unreachable.Ready, unreachable.Summary);
            Assert.True(File.Exists(interim));
            Assert.Contains("publication could not be established", log.ToString(), StringComparison.Ordinal);

            // Publication: the official package is acquired from the official source alone, then the interim one is retired.
            await PackOfficialAsync(repository, official, cancellation);
            var retired = await Ensure();
            Assert.True(retired.Ready, retired.Summary);
            Assert.Contains("interim package was retired", retired.Summary, StringComparison.Ordinal);
            Assert.False(File.Exists(interim));
            Assert.Equal(ContributorPackage.Sha512(Path.Combine(official, $"Codebelt.Agentic.Cli.{Version}.nupkg")), ContributorPackage.ContentHash(cached));
            Assert.Equal(Version, await RunAsync(packages, official));

            // Retirement is idempotent, and a published version is never rebuilt locally.
            var again = await Ensure();
            Assert.True(again.Ready, again.Summary);
            Assert.Contains("official package runs", again.Summary, StringComparison.Ordinal);
            Assert.False(File.Exists(interim));
            Assert.True((await Ensure(verifyOnly: true)).Ready);

            Assert.Equal("untouched", File.ReadAllText(Path.Combine(unrelated, "marker")));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    /// <summary>The tool's sources, the root build settings, its package metadata and one skill that pins <see cref="Version"/>.</summary>
    private static string CopyToolSources(string destination)
    {
        var root = SkillScript.RepositoryRoot;
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, ".nuget"), "*", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(root, "Directory.*", SearchOption.TopDirectoryOnly));
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            {
                continue;
            }

            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        var skill = Directory.CreateDirectory(Path.Combine(destination, "skills", "example")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), $"Run `dnx Codebelt.Agentic.Cli@{Version} --yes -- --version`.\n");
        return destination;
    }

    /// <summary>The official release build: MinVer's version without a local fingerprint.</summary>
    private static async Task PackOfficialAsync(string repository, string official, CancellationToken cancellationToken)
    {
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["pack", Path.Combine(repository, AgenticCliVersion.Project), "-c", "Release", "-o", official, "--nologo", $"-p:MinVerVersionOverride={Version}"],
                repository, new Dictionary<string, string> { ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_NOLOGO"] = "1" }, TimeSpan.FromMinutes(5)),
            (_, _) => { }, onStarted: null, cancellationToken);
        Assert.Equal(0, outcome.ExitCode);
    }

    /// <summary>What a consumer that uses <paramref name="source"/> runs: <c>dotnet dnx</c>, from a directory of its own.</summary>
    private static async Task<string> RunAsync(string packages, string source)
    {
        using var consumer = new TempDirectory();
        File.WriteAllText(consumer.File("nuget.config"), $"<configuration><packageSources><clear /><add key=\"only\" value=\"{source}\" /></packageSources></configuration>");
        var lines = new List<string>();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["dnx", $"Codebelt.Agentic.Cli@{Version}", "--yes", "--", "--version"], consumer.Path,
                new Dictionary<string, string> { ["NUGET_PACKAGES"] = packages, ["DOTNET_NOLOGO"] = "1" }, TimeSpan.FromMinutes(2)),
            (line, isStderr) => { if (!isStderr) lock (lines) { lines.Add(line); } }, onStarted: null, TestContext.Current.CancellationToken);
        Assert.Equal(0, outcome.ExitCode);
        return lines.First(line => line.Trim().Length > 0).Trim();
    }
}
