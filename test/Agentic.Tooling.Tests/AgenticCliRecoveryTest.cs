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
