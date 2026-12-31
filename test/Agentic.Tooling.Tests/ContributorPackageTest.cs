using System.Text;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The contributor-local lifecycle of Codebelt.Agentic.Cli against the real dotnet pack, versionless dnx and NuGet cache
/// behavior, isolated from the contributor's own state: a minimal PackAsTool fixture with the same package identity,
/// MinVer versioning, SourceRevisionId stamping and .nuget metadata inside a real Git repository with a version-prefixed
/// feature branch, a private feed, a private global packages folder, and a folder source standing in for nuget.org.
/// Real production CLI construction, embedded resources and capability execution are covered by
/// <see cref="AgenticCliPackageTest"/> and the hosted CI contributor-package job. One scenario per lifecycle flow,
/// because each step starts from the state the previous one leaves.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ContributorPackageTest(ITestOutputHelper output) : Test(output)
{
    /// <summary>NuGet refuses plain HTTP at once; a missing folder would count as an empty source instead.</summary>
    internal const string UnreachableSource = "http://nuget.invalid/v3/index.json";

    private const string PreviousVersion = "0.0.1";
    private const string Version = "0.0.2";

    [Fact]
    public async Task Lifecycle_ShouldRunTheCurrentBuildOfAnUnpublishedVersionAndRetireItOncePublishedAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = await CreatePackageFixtureAsync(temp.File("repo"), "v0.0.2/test", cancellation);
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(packages, "unrelated.package", "1.0.0")).FullName;
        File.WriteAllText(Path.Combine(unrelated, "marker"), "untouched");
        var options = new ContributorPackageOptions(repository, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        var interim = Path.Combine(options.Feed, $"Codebelt.Agentic.Cli.{Version}.nupkg");
        var cached = Path.Combine(packages, "codebelt.agentic.cli", Version);
        using var log = new StringWriter();
        using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
        Task<PackageReadiness> Ensure(bool verifyOnly = false) => ContributorPackage.EnsureAsync(options, verifyOnly, progress, cancellation);

        try
        {
            // An older official version (0.0.1) is already published while the contributor develops 0.0.2 on v0.0.2/test.
            await PackOfficialAsync(repository, official, PreviousVersion, cancellation);

            // Initial setup: 0.0.2 unpublished, nothing cached. The interim package is packed, acquired and runs via versionless dnx.
            Assert.False((await Ensure(verifyOnly: true)).Ready);
            var checkoutBuild = Path.Combine(repository, "src", "Codebelt.Agentic.Cli", "bin", "Release", "net10.0", "agentic.dll");
            var checkoutBuildHash = ContributorPackage.Sha512(checkoutBuild);
            var first = await Ensure();
            Assert.True(first.Ready, first.Summary);
            Assert.Equal(checkoutBuildHash, ContributorPackage.Sha512(checkoutBuild));
            var firstBuild = $"{Version}+local.{ContributorPackage.Fingerprint(repository)}";
            Assert.Equal(firstBuild, await RunVersionlessAsync(packages, [official, options.Feed]));

            // An unchanged checkout is current: nothing is packed again.
            var stamp = File.GetLastWriteTimeUtc(interim);
            var current = await Ensure();
            Assert.True(current.Ready, current.Summary);
            Assert.Contains("nothing to rebuild", current.Summary, StringComparison.Ordinal);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(interim));

            // The .NET 10 SDK records another hash for the same package, which is no reason to reject it.
            File.WriteAllText(Path.Combine(cached, ".nupkg.metadata"), """{ "version": 2, "contentHash": "another", "source": null }""");
            Assert.True((await Ensure(verifyOnly: true)).Ready);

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

                Assert.Equal(firstBuild, await RunVersionlessAsync(packages, [official, options.Feed]));
            }

            var rebuilt = await Ensure();
            Assert.True(rebuilt.Ready, rebuilt.Summary);
            Assert.Equal(secondBuild, await RunVersionlessAsync(packages, [official, options.Feed]));
            Assert.Equal(ContributorPackage.Sha512(interim), ContributorPackage.ContentHash(cached));

            // A build that fails leaves the working package in place.
            var working = ContributorPackage.Sha512(interim);
            File.AppendAllText(program, "\nthis does not compile\n");
            var broken = await Ensure();
            Assert.False(broken.Ready);
            Assert.Contains("packing failed", broken.Summary, StringComparison.Ordinal);
            Assert.Equal(working, ContributorPackage.Sha512(interim));
            Assert.Equal(secondBuild, await RunVersionlessAsync(packages, [official, options.Feed]));
            File.WriteAllText(program, File.ReadAllText(program).Replace("\nthis does not compile\n", "", StringComparison.Ordinal));

            // A delayed or failed publication: the official source cannot be reached, and the interim package stays.
            var unreachable = await ContributorPackage.EnsureAsync(options with { OfficialSource = UnreachableSource }, false, progress, cancellation);
            Assert.True(unreachable.Ready, unreachable.Summary);
            Assert.True(File.Exists(interim));
            Assert.Contains("publication could not be established", log.ToString(), StringComparison.Ordinal);

            // Publication: the release tag names exactly these sources, and the official package is acquired from the official source alone, then the interim one is retired.
            await GitAsync(repository, ["commit", "-am", "release"], cancellation);
            await GitAsync(repository, ["tag", $"v{Version}"], cancellation);
            await PackOfficialAsync(repository, official, Version, cancellation);
            var retired = await Ensure();
            Assert.True(retired.Ready, retired.Summary);
            Assert.Contains("interim package was retired", retired.Summary, StringComparison.Ordinal);
            Assert.False(File.Exists(interim));
            Assert.Equal(ContributorPackage.Sha512(Path.Combine(official, $"Codebelt.Agentic.Cli.{Version}.nupkg")), ContributorPackage.ContentHash(cached));
            Assert.Equal(Version, await RunVersionlessAsync(packages, [official, options.Feed]));

            // Retirement is idempotent, and a published version is never rebuilt locally.
            var again = await Ensure();
            Assert.True(again.Ready, again.Summary);
            Assert.Contains("official package runs", again.Summary, StringComparison.Ordinal);
            Assert.False(File.Exists(interim));
            Assert.True((await Ensure(verifyOnly: true)).Ready);

            // Further uncommitted work on the released branch is not the release: the checkout runs, under a temporary version.
            File.AppendAllText(program, "\n// after the release\n");
            Assert.False((await Ensure(verifyOnly: true)).Ready);
            var continued = await Ensure();
            Assert.True(continued.Ready, continued.Summary);
            Assert.Equal($"0.0.3+local.{ContributorPackage.Fingerprint(repository)}", await RunVersionlessAsync(packages, [official, options.Feed]));

            Assert.Equal("untouched", File.ReadAllText(Path.Combine(unrelated, "marker")));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    [Fact]
    public async Task Sync_ShouldSetAHigherBuildOfOtherWorkAsideForTheSelectedCheckoutAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = await CreatePackageFixtureAsync(temp.File("repo"), "v0.0.3/topic", cancellation);
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var options = new ContributorPackageOptions(repository, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        using var log = new StringWriter();
        using var progress = new ProgressWriter(log, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));

        try
        {
            var higher = await ContributorPackage.EnsureAsync(options, verifyOnly: false, progress, cancellation);
            Assert.True(higher.Ready, higher.Summary);

            await GitAsync(repository, ["checkout", "-b", "v0.0.2/fix"], cancellation);
            // The same CLI under another branch name is still the right one; only a changed CLI needs the lower version.
            var renamed = await ContributorPackage.EnsureAsync(options, verifyOnly: false, progress, cancellation);
            Assert.True(renamed.Ready, renamed.Summary);
            File.AppendAllText(Path.Combine(repository, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// fix\n");
            var lower = await ContributorPackage.EnsureAsync(options, verifyOnly: false, progress, cancellation);
            Assert.True(lower.Ready, lower.Summary);
            Assert.Contains("0.0.3+local.", lower.Summary, StringComparison.Ordinal);
            Assert.Equal($"0.0.2+local.{ContributorPackage.Fingerprint(repository)}", await RunVersionlessAsync(packages, [official, options.Feed]));
            Assert.Equal(["Codebelt.Agentic.Cli.0.0.2.nupkg", "Codebelt.Agentic.Cli.0.0.2.nupkg.builder"], Directory.EnumerateFiles(options.Feed).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.False(Directory.Exists(Path.Combine(packages, "codebelt.agentic.cli", "0.0.3")));

            // The way back, and down again while the lower package is current already.
            await GitAsync(repository, ["stash", "--quiet"], cancellation);
            await GitAsync(repository, ["checkout", "--quiet", "v0.0.3/topic"], cancellation);
            Assert.True((await ContributorPackage.EnsureAsync(options, verifyOnly: false, progress, cancellation)).Ready);
            Assert.StartsWith("0.0.3+local.", await RunVersionlessAsync(packages, [official, options.Feed]), StringComparison.Ordinal);
            await GitAsync(repository, ["checkout", "--quiet", "v0.0.2/fix"], cancellation);
            await GitAsync(repository, ["stash", "pop", "--quiet"], cancellation);
            // Windows refuses to delete a read-only file. The working package must survive that its backup stays.
            File.SetAttributes(Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.3.nupkg.builder"), FileAttributes.ReadOnly);
            Assert.True((await ContributorPackage.EnsureAsync(options, verifyOnly: false, progress, cancellation)).Ready);
            var build = $"0.0.2+local.{ContributorPackage.Fingerprint(repository)}";
            Assert.Equal(build, await RunVersionlessAsync(packages, [official, options.Feed]));

            // An explicit version tells what it displaces as well, and only then.
            var named = await ContributorPackage.EnsureAsync(options with { Version = "0.0.4" }, verifyOnly: false, progress, cancellation);
            Assert.True(named.Ready, named.Summary);
            Assert.Contains(build, named.Summary, StringComparison.Ordinal);
            Assert.Contains(repository, named.Summary, StringComparison.Ordinal);
            var unchanged = await ContributorPackage.EnsureAsync(options with { Version = "0.0.4" }, verifyOnly: false, progress, cancellation);
            Assert.DoesNotContain(repository, unchanged.Summary, StringComparison.Ordinal);

            // Naming the displaced build is a courtesy. That its record cannot be read stops no explicit sync.
            using (File.Open(Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.4.nupkg.builder"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True((await ContributorPackage.EnsureAsync(options with { Version = "0.0.4" }, verifyOnly: false, progress, cancellation)).Ready);
            }
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
            // An early failure leaves no feed, and must not be hidden by this cleanup.
            if (Directory.Exists(options.Feed)) foreach (var file in Directory.EnumerateFiles(options.Feed)) File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Sync_ShouldKeepTheWorkingPackageAndInstalledSkillsWhenAHigherVersionShadowsTheRebuildOrTheReplacementIsCancelledAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var repository = await CreatePackageFixtureAsync(temp.File("repo"), "v0.0.2/fix", cancellation);
        var official = Directory.CreateDirectory(temp.File("nuget.org")).FullName;
        var packages = Directory.CreateDirectory(temp.File("packages")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(temp.File("profile"), ".claude")).Parent!.FullName;
        var options = new ContributorPackageOptions(repository, temp.File("feed"), official, packages, GetEnvironmentVariable: _ => null);
        var interim = Path.Combine(options.Feed, $"Codebelt.Agentic.Cli.{Version}.nupkg");
        var cached = Path.Combine(packages, "codebelt.agentic.cli", Version);
        var installed = Path.Combine(profile, ".claude", "skills", "example", "SKILL.md");
        using var log = new StringWriter();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var cancelInReplacement = false;
        var movedAside = false;
        // The acquisition line is written after the working package was moved aside and the new one put in its place.
        using var writer = new ObservedWriter(log, line =>
        {
            if (cancelInReplacement && line.Contains("from the local feed", StringComparison.Ordinal))
            {
                movedAside = Directory.EnumerateFileSystemEntries(options.Feed, "*.agentic-previous-*").Any();
                cancel.Cancel();
            }
        });

        async Task<int> SyncAsync(CancellationToken token)
        {
            using var progress = new ProgressWriter(writer, "sync-skill-install", quiet: false, heartbeats: false, TimeSpan.FromMinutes(1));
            return await SkillInstallSync.RunAsync(repository, profile, ["example"], verifyOnly: false, prune: false, log, token, progress, options);
        }

        try
        {
            // The working state: the branch's 0.0.2 build runs through versionless dnx and its skill is installed.
            Assert.Equal(0, await SyncAsync(cancellation));
            var working = ContributorPackage.Sha512(interim);
            var workingBuild = $"{Version}+local.{ContributorPackage.Fingerprint(repository)}";
            var workingSkill = File.ReadAllText(installed);
            Assert.Equal(working, ContributorPackage.ContentHash(cached));
            Assert.Equal(workingBuild, await RunVersionlessAsync(packages, [official, options.Feed]));

            void AssertWorkingStateKept()
            {
                Assert.Equal(working, ContributorPackage.Sha512(interim));
                Assert.Equal(working, ContributorPackage.ContentHash(cached));
                Assert.False(File.Exists(interim + ".tmp"));
                Assert.Empty(Directory.EnumerateFileSystemEntries(options.Feed, "*.agentic-previous-*"));
                Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(cached)!, "*.agentic-previous-*"));
                Assert.Equal(workingSkill, File.ReadAllText(installed));
            }

            // The branch changes its compiled code and its skill while other work has left a higher version, 0.0.3, in the feed.
            File.AppendAllText(Path.Combine(repository, "src", "Codebelt.Agentic.Cli", "Program.cs"), "\n// changed\n");
            File.WriteAllText(Path.Combine(repository, "skills", "example", "SKILL.md"), "Run `dnx Codebelt.Agentic.Cli --yes -- --version` after the change.\n");
            var rebuild = $"{Version}+local.{ContributorPackage.Fingerprint(repository)}";
            await PackOfficialAsync(repository, options.Feed, "0.0.3", cancellation);

            // Versionless dnx selects 0.0.3 instead of the rebuild: the sync rejects it and keeps the working package and skills.
            Assert.Equal(1, await SyncAsync(cancellation));
            AssertWorkingStateKept();
            Assert.Contains($"ran '0.0.3' instead of expected '{rebuild}'", log.ToString(), StringComparison.Ordinal);
            Assert.Contains("The previous package was restored. Installed skills were left unchanged.", log.ToString(), StringComparison.Ordinal);

            // Without the higher version, a sync cancelled inside the replacement restores the working package as well.
            File.Delete(Path.Combine(options.Feed, "Codebelt.Agentic.Cli.0.0.3.nupkg"));
            Directory.Delete(Path.Combine(packages, "codebelt.agentic.cli", "0.0.3"), recursive: true);
            cancelInReplacement = true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SyncAsync(cancel.Token));
            Assert.True(movedAside, "the sync was cancelled while the working package was moved aside");
            AssertWorkingStateKept();
            Assert.Equal(workingBuild, await RunVersionlessAsync(packages, [official, options.Feed]));
        }
        finally
        {
            TestOutput.WriteLine(log.ToString());
        }
    }

    /// <summary>
    /// Minimal functional PackAsTool fixture matching the Codebelt.Agentic.Cli identity, MinVer versioning,
    /// IncludeSourceRevisionInInformationalVersion contract and .nuget metadata inside a real Git repo, without compiling
    /// unrelated production analyzers or Roslyn/PowerShell/DocFX dependencies on every lifecycle pack.
    /// </summary>
    internal static async Task<string> CreatePackageFixtureAsync(string destination, string branch, CancellationToken cancellationToken)
    {
        var root = SkillScript.RepositoryRoot;
        Directory.CreateDirectory(destination);
        foreach (var file in new[] { "Directory.Build.targets", "Directory.Packages.props" })
        {
            File.Copy(Path.Combine(root, file), Path.Combine(destination, file));
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, ".nuget"), "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        File.WriteAllText(Path.Combine(destination, "Directory.Build.props"),
            """
            <Project>
              <PropertyGroup>
                <_AgenticRoot>$(MSBuildThisFileDirectory.ToLowerInvariant().Replace('\', '/'))</_AgenticRoot>
                <_AgenticProjectDirectory>$(MSBuildProjectDirectory.ToLowerInvariant().Replace('\', '/'))/</_AgenticProjectDirectory>
                <IsRepositoryProject>false</IsRepositoryProject>
                <IsRepositoryProject Condition="Exists('$(MSBuildProjectDirectory)/$(MSBuildProjectName).csproj') AND $(_AgenticProjectDirectory.StartsWith('$(_AgenticRoot)src/'))">true</IsRepositoryProject>
                <IsSourceProject Condition="'$(IsRepositoryProject)' == 'true'">true</IsSourceProject>
              </PropertyGroup>
              <PropertyGroup Condition="'$(IsRepositoryProject)' == 'true'">
                <TargetFramework>net10.0</TargetFramework>
                <RollForward>Major</RollForward>
                <LangVersion>latest</LangVersion>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>
                <IsPackable>true</IsPackable>
                <PackageIcon>icon.png</PackageIcon>
                <PackageReadmeFile>README.md</PackageReadmeFile>
                <PackageReleaseNotesFile>$(MSBuildThisFileDirectory).nuget/$(MSBuildProjectName)/PackageReleaseNotes.txt</PackageReleaseNotesFile>
                <MinVerTagPrefix>v</MinVerTagPrefix>
              </PropertyGroup>
              <ItemGroup Condition="'$(IsSourceProject)' == 'true'">
                <PackageReference Include="MinVer" PrivateAssets="all" />
                <None Include="$(MSBuildThisFileDirectory).nuget/icon.png" Pack="true" Visible="false" PackagePath="icon.png" />
                <None Include="$(MSBuildThisFileDirectory).nuget/$(MSBuildProjectName)/README.md" Pack="true" Visible="false" PackagePath="\" />
              </ItemGroup>
            </Project>
            """);

        var projectDir = Directory.CreateDirectory(Path.Combine(destination, "src", "Codebelt.Agentic.Cli")).FullName;
        File.WriteAllText(Path.Combine(projectDir, "Codebelt.Agentic.Cli.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <AssemblyName>agentic</AssemblyName>
                <RootNamespace>Codebelt.Agentic.Cli</RootNamespace>
                <PackAsTool>true</PackAsTool>
                <ToolCommandName>agentic</ToolCommandName>
                <PackageId>Codebelt.Agentic.Cli</PackageId>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(projectDir, "Program.cs"),
            """
            using System.Reflection;

            namespace Codebelt.Agentic.Cli;

            internal static class Program
            {
                private static int Main(string[] args)
                {
                    if (args is ["--version"])
                    {
                        Console.Out.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
                        return 0;
                    }

                    return 2;
                }
            }
            """);

        var skill = Directory.CreateDirectory(Path.Combine(destination, "skills", "example")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "Run `dnx Codebelt.Agentic.Cli --yes -- --version`.\n");

        await GitAsync(destination, ["init", "-b", branch], cancellationToken);
        await GitAsync(destination, ["config", "user.name", "Test"], cancellationToken);
        await GitAsync(destination, ["config", "user.email", "test@example.invalid"], cancellationToken);
        File.WriteAllText(Path.Combine(destination, ".gitignore"), "bin/\nobj/\n");
        await GitAsync(destination, ["add", "."], cancellationToken);
        await GitAsync(destination, ["commit", "-m", "seed"], cancellationToken);
        return destination;
    }

    internal static async Task GitAsync(string repository, string[] arguments, CancellationToken cancellationToken)
    {
        var outcome = await ChildProcess.RunAsync(new ChildProcessRequest("git", arguments, repository, Timeout: TimeSpan.FromSeconds(30)),
            (_, _) => { }, onStarted: null, cancellationToken);
        Assert.Equal(0, outcome.ExitCode);
    }

    /// <summary>The official release build: MinVer's version without a local fingerprint.</summary>
    internal static async Task PackOfficialAsync(string repository, string official, string version, CancellationToken cancellationToken)
    {
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["pack", Path.Combine(repository, AgenticCliVersion.Project), "-c", "Release", "-o", official, "--nologo", $"-p:MinVerVersionOverride={version}"],
                repository, new Dictionary<string, string> { ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_NOLOGO"] = "1" }, TimeSpan.FromMinutes(5)),
            (_, _) => { }, onStarted: null, cancellationToken);
        Assert.Equal(0, outcome.ExitCode);
    }

    /// <summary>Forwards every line to <paramref name="inner"/> and lets the test act on each line as it is written.</summary>
    private sealed class ObservedWriter(TextWriter inner, Action<string> observe) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value) => inner.Write(value);

        public override void WriteLine(string? value)
        {
            inner.WriteLine(value);
            observe(value ?? string.Empty);
        }
    }

    /// <summary>What a consumer that uses <paramref name="sources"/> runs: versionless <c>dotnet dnx</c>, from a directory of its own.</summary>
    internal static async Task<string> RunVersionlessAsync(string packages, IReadOnlyList<string> sources)
    {
        using var consumer = new TempDirectory();
        var entries = string.Concat(sources.Select((source, index) => $"<add key=\"s{index}\" value=\"{System.Security.SecurityElement.Escape(source)}\" />"));
        File.WriteAllText(consumer.File("nuget.config"), $"<configuration><packageSources><clear />{entries}</packageSources></configuration>");
        var lines = new List<string>();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["dnx", AgenticCliVersion.PackageId, "--yes", "--", "--version"], consumer.Path,
                new Dictionary<string, string>
                {
                    ["NUGET_PACKAGES"] = packages,
                    ["DOTNET_NOLOGO"] = "1",
                    ["DNX_FEED_TIMEOUT_MILLISECONDS"] = "30000",
                }, TimeSpan.FromMinutes(2)),
            (line, isStderr) => { if (!isStderr) lock (lines) { lines.Add(line); } }, onStarted: null, TestContext.Current.CancellationToken);
        Assert.Equal(0, outcome.ExitCode);
        return lines.First(line => line.Trim().Length > 0).Trim();
    }
}
