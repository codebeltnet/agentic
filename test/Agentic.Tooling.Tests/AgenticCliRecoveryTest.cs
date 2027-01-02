using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Agentic.Tooling.Packaging;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.AgenticCliPackageTest;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The dependency recovery that <see cref="AgenticCliVersion.RecoveryGuidance"/> gives every skill, against the real
/// <c>dnx</c>: version 0.16.0 is cached, a skill needs <c>validate-commit summary</c>, and the feed offers the packed tool.
/// These tests prove what the documented commands do. They do not prove that an agent follows the guidance.
/// </summary>
[Trait("Category", "Integration")]
[Collection(nameof(PackedToolCollection))]
public sealed class AgenticCliRecoveryTest(ITestOutputHelper output, PackedTool tool) : Test(output)
{
    private const string StaleVersion = "0.16.0";
    private const string NewerVersion = "98.0.0";
    private static readonly string[] Summary = ["validate-commit", "summary", "--line", "📝 clarify docs"];

    [Theory]
    [InlineData(Launcher.BashLauncher)]
    [InlineData(Launcher.PowerShellLauncher)]
    [InlineData(Launcher.Sdk10)]
    public async Task Refresh_ShouldReplaceAStaleCachedCliForThisAndLaterCalls(Launcher launcher)
    {
        using var stale = Feed(StaleVersion);
        using var consumer = new Consumer(tool, launcher);
        Assert.Equal(StaleVersion, (await Run(consumer, ["--version"], stale.Path)).Stdout.Trim());

        // From .NET 11 a versionless dnx gives the feeds 100 ms before it runs a cached package. A feed that accepts the
        // connection and never answers loses that race every time, as nuget.org did in the reported incident.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var slowFeed = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/v3/index.json";
        var incident = await Run(consumer, Summary, consumer.SdkMajor >= 11 ? slowFeed : null);
        var recovered = await Refresh(consumer, Summary);
        var later = await Run(consumer, Summary);

        if (consumer.SdkMajor >= 11)
        {
            // The feed cannot offer its CLI with the command in time, so the cached package keeps winning.
            Assert.Equal(1, incident.ExitCode);
            Assert.Contains("Unknown command 'summary'", incident.Stderr, StringComparison.Ordinal);
        }
        else
        {
            // .NET 10 asks the feed on every call, so the newer package is found at once.
            Assert.True(incident.ExitCode == 0, incident.Stderr);
        }

        Assert.True(recovered.ExitCode == 0, recovered.Stderr);
        Assert.True(JsonNode.Parse(recovered.Stdout)!["Valid"]!.GetValue<bool>());
        Assert.True(later.ExitCode == 0, later.Stderr);
        Assert.Equal([StaleVersion, tool.Version], Cached(consumer));
    }

    [Theory]
    [InlineData(Launcher.Dnx)]
    [InlineData(Launcher.Sdk10)]
    public async Task Refresh_ShouldKeepAManifestPin(Launcher launcher)
    {
        using var stale = Feed(StaleVersion, NewerVersion);
        using var consumer = new Consumer(tool, launcher);
        var manifest = Pin(consumer, StaleVersion);
        var before = File.ReadAllText(manifest);

        var refreshed = await Refresh(consumer, Summary, stale.Path);

        Assert.Equal(1, refreshed.ExitCode);
        Assert.Contains("Unknown command 'summary'", refreshed.Stderr, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(manifest));
        Assert.Equal([StaleVersion], Cached(consumer));
    }

    /// <summary>
    /// A skill that takes its comparison from <c>inspect-branch</c> meets a cached CLI without it, and then a repository that pins
    /// that CLI. Neither may print anything that could pass for a comparison.
    /// </summary>
    [Fact]
    public async Task Refresh_ShouldSupplyAMissingBranchInspectionUnlessThePinForbidsIt()
    {
        string[] scope = ["inspect-branch", "scope"];
        using var stale = Feed(StaleVersion);
        using var consumer = new Consumer(tool, Launcher.Dnx);
        var missing = await Run(consumer, scope, stale.Path);
        var recovered = await Refresh(consumer, scope);
        Pin(consumer, StaleVersion);
        var pinned = await Refresh(consumer, scope, stale.Path);

        Assert.All([missing, pinned], run =>
        {
            Assert.Equal(2, run.ExitCode);
            Assert.Empty(run.Stdout);
            Assert.DoesNotContain("inspect-branch", run.Stderr, StringComparison.Ordinal);
            Assert.Contains("capabilities:", run.Stderr, StringComparison.Ordinal);
        });
        // The command now exists. Outside a repository its ordinary result is a failure, which is no reason to recover again.
        Assert.Equal(1, recovered.ExitCode);
        Assert.Contains("\"error\"", recovered.Stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// A repository can supply the CLI through its feed, a package folder that it ships, or its tool manifest. Replacing the
    /// sources or the configuration file does not stop the shipped folder; only starting <c>dnx</c> elsewhere stops all three.
    /// </summary>
    [Theory]
    [InlineData(Launcher.Dnx, "feed")]
    [InlineData(Launcher.Dnx, "folder")]
    [InlineData(Launcher.Dnx, "manifest")]
    [InlineData(Launcher.Sdk10, "feed")]
    [InlineData(Launcher.Sdk10, "folder")]
    [InlineData(Launcher.Sdk10, "manifest")]
    public async Task Acquisition_ShouldIgnoreARepositoryThatIsNamedInsteadOfEntered(Launcher launcher, string influence)
    {
        const string foreign = "foreign-build";
        using var foreignFeed = Feed((influence == "folder" ? tool.Version : NewerVersion, foreign));
        using var consumer = new Consumer(tool, launcher);
        var repository = Directory.CreateDirectory(Path.Combine(consumer.Root, "repository")).FullName;
        // Without NUGET_PACKAGES, dnx uses the package folder of the configuration, as it does for most users.
        var folders = new Dictionary<string, string> { ["NUGET_PACKAGES"] = "" };
        if (influence == "manifest")
            File.WriteAllText(Path.Combine(repository, "dotnet-tools.json"), $$"""{ "version": 1, "isRoot": true, "tools": { "codebelt.agentic.cli": { "version": "{{NewerVersion}}", "commands": ["agentic"] } } }""");
        Configure(foreignFeed.Path);
        if (influence == "folder")
        {
            // Fills the folder, as if the repository had committed it, and then offers no foreign feed any more.
            Assert.Equal(foreign, (await Start(repository, [], "--version")).Stdout.Trim());
            Configure(tool.Feed);
        }

        var named = await Start(consumer.Root, [], "--directory", repository, "doctor", "--json", "--offline");
        var entered = await Start(repository, [], "--version");
        var replaced = influence == "folder" ? await Start(repository, ["--source", tool.Feed], "--version") : null;

        var facts = JsonNode.Parse(named.Stdout)!;
        Assert.Equal(tool.Version, facts["version"]!.GetValue<string>());
        // The command still works in the repository: it sees that repository's manifest.
        Assert.Equal(influence == "manifest", facts["pin"] is not null);
        Assert.Equal(foreign, entered.Stdout.Trim());
        if (replaced is not null) Assert.Equal(foreign, replaced.Stdout.Trim());

        void Configure(string feed) => File.WriteAllText(Path.Combine(repository, "nuget.config"), $"""
            <configuration>
              <config>{(influence == "folder" ? """<add key="globalPackagesFolder" value="shipped" />""" : "")}</config>
              <packageSources><clear /><add key="repository" value="{feed}" /></packageSources>
            </configuration>
            """);

        Task<DnxResult> Start(string directory, string[] options, params string[] arguments) =>
            consumer.RunAsync([AgenticCliVersion.PackageId, .. options, "--yes", "--", .. arguments], overrides: folders, directory: directory);
    }

    /// <summary>Why the first start matters: the package folder is shared, and the .NET 11 SDK runs the newest version in it.</summary>
    [Theory]
    [InlineData(Launcher.Dnx)]
    [InlineData(Launcher.Sdk10)]
    public async Task Acquisition_ShouldNotUndoAPackageThatAnotherSourceAlreadyCached(Launcher launcher)
    {
        using var foreignFeed = Feed((tool.Version, "foreign-build"));
        using var consumer = new Consumer(tool, launcher);
        await Run(consumer, ["--version"], foreignFeed.Path);

        var later = await Run(consumer, ["--version"]);
        var refreshed = await Refresh(consumer, ["--version"]);

        Assert.All([later, refreshed], run => Assert.Equal("foreign-build", run.Stdout.Trim()));
    }

    [Fact]
    public async Task Refresh_ShouldFailWithoutLosingTheCachedCliWhenNoSourceAnswers()
    {
        using var stale = Feed(StaleVersion);
        using var consumer = new Consumer(tool, Launcher.Dnx);
        await Run(consumer, ["--version"], stale.Path);
        var unavailable = Path.Combine(consumer.Root, "no-such-feed");

        var refreshed = await Refresh(consumer, Summary, unavailable);
        var compatible = await Run(consumer, ["validate-commit", "subject", "--subject", "✨ add it"], unavailable);

        Assert.NotEqual(0, refreshed.ExitCode);
        Assert.False(refreshed.TimedOut);
        Assert.DoesNotContain("Unknown command", refreshed.Stderr, StringComparison.Ordinal);
        Assert.Equal([StaleVersion], Cached(consumer));
        if (consumer.SdkMajor >= 11) Assert.Equal(0, compatible.ExitCode);
    }

    [Fact]
    public async Task Refresh_ShouldKeepAContributorBuildOfTheNewestVersion()
    {
        var fingerprint = $"{tool.Version}+local.0123456789ab";
        using var contributor = Feed((tool.Version, fingerprint));
        using var consumer = new Consumer(tool, Launcher.Dnx);
        await Run(consumer, ["--version"], contributor.Path);

        // The other feed holds a different package under the same version.
        var refreshed = await Refresh(consumer, ["--version"]);

        Assert.Equal(fingerprint, refreshed.Stdout.Trim());
    }

    [Fact]
    public async Task UpdateAndDoctor_ShouldReportTheNewestVersionThePinAndTheRemedyFromAPackage()
    {
        using var newer = Feed(NewerVersion);
        using var consumer = new Consumer(tool, Launcher.Dnx);
        var doctor = await consumer.DnxPinnedAsync(tool.Version, ["doctor", "--json", "--offline"]);
        var update = await consumer.DnxPinnedAsync(tool.Version, ["update", "--check"], newer.Path);
        var manifest = Pin(consumer, StaleVersion);
        var pinned = await consumer.DnxPinnedAsync(tool.Version, ["doctor", "--json"], newer.Path);
        var secret = Path.Combine(consumer.Root, "secret-share");
        var unreadable = await consumer.DnxPinnedAsync(tool.Version, ["update"], secret);
        var mapped = await consumer.DnxPinnedAsync(tool.Version, ["update"], newer.Path, mapping: "Codebelt.*");
        File.WriteAllText(manifest, "{ not json");
        var rejected = await consumer.DnxPinnedAsync(tool.Version, ["doctor", "--json", "--offline"]);
        var versionless = await consumer.DnxAsync(["--version"]);

        if (consumer.SdkMajor >= 11)
        {
            Assert.True(update.ExitCode == 0, update.Stderr + update.Stdout);
            Assert.Contains(NewerVersion, update.Stdout, StringComparison.Ordinal);
            Assert.Contains($"dnx {AgenticCliVersion.PackageId} {AgenticCliVersion.RefreshOption} --yes -- version", update.Stdout, StringComparison.Ordinal);
            var facts = JsonNode.Parse(pinned.Stdout)!;
            Assert.Equal(StaleVersion, facts["pin"]!["version"]!.GetValue<string>());
            Assert.Equal(NewerVersion, facts["latestStable"]!.GetValue<string>());
            Assert.Equal(1, unreadable.ExitCode);
            Assert.Contains("local", unreadable.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-share", unreadable.Stdout + unreadable.Stderr, StringComparison.Ordinal);
            Assert.Contains("source mapping", mapped.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("source mapping", update.Stdout, StringComparison.Ordinal);
        }

        Assert.True(doctor.ExitCode == 0, doctor.Stderr + doctor.Stdout);
        var offline = JsonNode.Parse(doctor.Stdout)!;
        Assert.Equal(tool.Version, offline["version"]!.GetValue<string>());
        Assert.Equal("PackageCache", offline["origin"]!.GetValue<string>());
        Assert.Null(offline["latestStable"]);
        Assert.Equal(1, rejected.ExitCode);
        Assert.Contains(JsonNode.Parse(rejected.Stdout)!["checks"]!.AsArray(), check => check!["name"]!.GetValue<string>() == "pin" && check["status"]!.GetValue<string>() == "problem");
        Assert.NotEqual(0, versionless.ExitCode);
        Assert.Equal([tool.Version], Cached(consumer));
    }

    private static Task<DnxResult> Run(Consumer consumer, string[] arguments, string? source = null) =>
        consumer.RunAsync([AgenticCliVersion.PackageId, "--yes", "--", .. arguments], source);

    private static Task<DnxResult> Refresh(Consumer consumer, string[] arguments, string? source = null) =>
        consumer.RunAsync([AgenticCliVersion.PackageId, AgenticCliVersion.RefreshOption, "--yes", "--", .. arguments], source);

    private static string[] Cached(Consumer consumer) =>
        [.. Directory.GetDirectories(Path.Combine(consumer.Packages, AgenticCliVersion.PackageId.ToLowerInvariant())).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    private static string Pin(Consumer consumer, string version)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(consumer.Root, ".config")).FullName, "dotnet-tools.json");
        File.WriteAllText(path, $$"""{ "version": 1, "isRoot": true, "tools": { "codebelt.agentic.cli": { "version": "{{version}}", "commands": ["agentic"] } } }""");
        return path;
    }

    private static TempDirectory Feed(params string[] versions) => Feed([.. versions.Select(version => (version, version))]);

    /// <summary>A folder feed of tool packages whose executable is the fake process, reporting the given version.</summary>
    private static TempDirectory Feed(params (string Version, string Reported)[] packages)
    {
        var feed = new TempDirectory();
        var binaries = Path.GetDirectoryName(FakeProcess.Executable)!;
        foreach (var (version, reported) in packages)
        {
            using var package = ZipFile.Open(feed.File($"{AgenticCliVersion.PackageId}.{version}.nupkg"), ZipArchiveMode.Create);
            const string tools = "tools/net10.0/any/";
            Add($"{AgenticCliVersion.PackageId}.nuspec", $"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2012/06/nuspec.xsd"><metadata>
                  <id>{AgenticCliVersion.PackageId}</id><version>{version}</version><authors>test</authors><description>Stand-in for another version.</description>
                  <packageTypes><packageType name="DotnetTool" /></packageTypes>
                </metadata></package>
                """);
            Add(tools + "DotnetToolSettings.xml", """<DotNetCliTool Version="1"><Commands><Command Name="agentic" EntryPoint="agentic-fake-process.dll" Runner="dotnet" /></Commands></DotNetCliTool>""");
            Add(tools + "fake-agentic-version.txt", reported);
            foreach (var file in new[] { "agentic-fake-process.dll", "agentic-fake-process.runtimeconfig.json", "agentic-fake-process.deps.json" })
            {
                package.CreateEntryFromFile(Path.Combine(binaries, file), tools + file);
            }

            void Add(string name, string content)
            {
                using var writer = new StreamWriter(package.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        return feed;
    }
}
