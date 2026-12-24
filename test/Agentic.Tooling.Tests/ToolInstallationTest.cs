using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.Installation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>What <c>version</c>, <c>update</c> and <c>doctor</c> conclude from paths, manifests and SDK output.</summary>
public sealed class ToolInstallationTest(ITestOutputHelper output) : Test(output)
{
    private const string Package = "codebelt.agentic.cli/1.0.0/tools/net10.0/any";
    private static readonly IReadOnlyList<InstalledSdk> Sdks = [new("8.0.428", "8"), new("11.0.101", "11")];

    [Theory]
    [InlineData("packages/" + Package, ToolOrigin.PackageCache)]
    [InlineData("home/.dotnet/tools/.store/codebelt.agentic.cli/1.0.0/" + Package, ToolOrigin.GlobalTool)]
    [InlineData("bin/.store/codebelt.agentic.cli/1.0.0/" + Package, ToolOrigin.ToolPath)]
    [InlineData("src/Codebelt.Agentic.Cli/bin/Release/net10.0", ToolOrigin.Unpackaged)]
    public void Locate_ShouldClaimOnlyWhatThePathProves(string relative, object expected)
    {
        using var temp = new TempDirectory();
        var directory = Directory.CreateDirectory(temp.File(relative)).FullName;
        if (relative.StartsWith("packages/", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(temp.File("packages/codebelt.agentic.cli/0.9.0"));
            Directory.CreateDirectory(temp.File("packages/codebelt.agentic.cli/.partial"));
        }

        var installation = ToolInstallation.Locate(directory + Path.DirectorySeparatorChar, "1.0.0", temp.File("home/.dotnet/tools"));

        Assert.Equal(expected, installation.Origin);
        Assert.Equal(installation.Origin == ToolOrigin.PackageCache ? ["0.9.0", "1.0.0"] : [], installation.ReadCachedVersions());
        Assert.Equal(installation.Origin == ToolOrigin.PackageCache, installation.Invocation.StartsWith("dnx ", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadCachedVersions_ShouldLeaveTheRunningVersionKnownWhenTheCacheCannotBeListed()
    {
        // A file in place of the directory fails to list on every platform, as a cache without list permission does.
        using var temp = new TempDirectory();
        var installation = ToolInstallation.Locate(Path.Combine(temp.Path, Package), "1.0.0", temp.File("tools"));
        File.WriteAllText(temp.File("codebelt.agentic.cli"), string.Empty);

        var facts = Facts(installation) with { CachedVersions = installation.ReadCachedVersions() };

        Assert.Equal("1.0.0", installation.Version);
        Assert.Null(facts.CachedVersions);
        Assert.Equal("warning", DoctorCommand.Check(facts).Single(check => check.Name == "cache").Status);
    }

    [Theory]
    [InlineData("tools", false)]
    [InlineData("my tools", true)]
    public void Invocation_ShouldNameTheExecutableOfAToolPathInstallation(string directory, bool quoted)
    {
        var invocation = new ToolInstallation("1.0.0", ToolOrigin.ToolPath, directory).Invocation;

        var path = Path.Combine(directory, "agentic");
        var callOperator = OperatingSystem.IsWindows() ? "& " : string.Empty;
        Assert.Equal(quoted ? $"{callOperator}\"{path}\"" : path, invocation);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    [InlineData("1", true, true)]
    [InlineData("TRUE", true, true)]
    [InlineData("0", false, false)]
    public void Candidates_ShouldIncludeTheFilesystemRootOnlyWhereTheSdkDoes(string? variable, bool isWindows, bool expected)
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;

        var candidates = ManifestPin.Candidates(Path.Combine(root, "repo"), ManifestPin.AllowsManifestInRoot(variable, isWindows)).ToArray();

        Assert.Equal(Path.Combine(root, "repo", ".config", "dotnet-tools.json"), candidates[0]);
        Assert.Equal(expected, candidates.Contains(Path.Combine(root, "dotnet-tools.json")));
    }

    [Fact]
    public void Find_ShouldReturnTheNearestPinUpToTheRootManifest()
    {
        using var temp = new TempDirectory();
        var inner = Directory.CreateDirectory(temp.File("repo/src/app")).FullName;
        void Manifest(string directory, string content)
        {
            Directory.CreateDirectory(Path.Combine(temp.Path, directory, ".config"));
            File.WriteAllText(Path.Combine(temp.Path, directory, ".config", "dotnet-tools.json"), content);
        }

        Manifest(".", """{ "isRoot": true, "tools": { "Codebelt.Agentic.CLI": { "version": "0.1.0", "commands": ["agentic"] } } }""");
        Assert.Equal("0.1.0", ManifestPin.Find(inner)!.Version);

        Manifest("repo/src", """{ "isRoot": false, "tools": { "other": { "version": "9.0.0", "commands": ["other"] } } }""");
        Assert.Equal("0.1.0", ManifestPin.Find(inner)!.Version);

        Manifest("repo", """{ "isRoot": true, "tools": { "codebelt.agentic.cli": { "version": "0.2.0", "commands": ["agentic"] } } }""");
        Assert.Equal("0.2.0", ManifestPin.Find(inner)!.Version);

        Manifest("repo", """{ "isRoot": true, "tools": {} }""");
        Assert.Null(ManifestPin.Find(inner));

        // The SDK stops at a manifest it rejects, so the parent pin does not apply.
        foreach (var rejected in new[] { "{ not json", """{ "tools": {} }""", """{ "isRoot": false, "tools": { "codebelt.agentic.cli": { "commands": ["agentic"] } } }""",
            """{ "version": 2, "isRoot": true, "tools": {} }""", """{ "isRoot": true, "tools": { "codebelt.agentic.cli": { "version": "0.2.0", "commands": [1] } } }""" })
        {
            Manifest("repo", rejected);
            var pin = ManifestPin.Find(inner)!;
            Assert.Equal((Path.GetFullPath(temp.File("repo/.config/dotnet-tools.json")), null), (pin.ManifestPath, pin.Version));
        }
    }

    [Fact]
    public void Parse_ShouldReportSourcesByNameWithoutTheirAddresses()
    {
        var lookup = PackageLookup.Parse("""
            { "version": 2, "problems": [], "searchResult": [
              { "sourceName": "nuget.org", "packages": [ { "id": "x", "version": "0.9.0" }, { "id": "x", "version": "0.10.0" }, { "id": "x", "version": "1.0.0-rc.1" } ] },
              { "sourceName": "corp", "problems": [ { "text": "Unable to load the service index for source https://user:secret@corp.example/v3/index.json.", "problemType": "Error" } ], "packages": [] } ] }
            """);

        Assert.Equal("0.10.0", lookup.LatestStable);
        Assert.Equal(["corp"], lookup.UnreadableSources());
        var report = string.Join('\n', UpdateCommand.Report(Installed(ToolOrigin.PackageCache), null, lookup));
        var facts = Facts(Installed(ToolOrigin.PackageCache), lookup: lookup);
        Assert.DoesNotContain("corp.example", report + DoctorCommand.ToJson(facts, DoctorCommand.Check(facts)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{ "searchResult": [] }""")]
    public void Parse_ShouldExplainWhyNothingWasFound(string json)
    {
        var lookup = PackageLookup.Parse(json);

        Assert.Null(lookup.LatestStable);
        Assert.NotNull(lookup.Failure);
    }

    [Theory]
    [InlineData(ToolOrigin.PackageCache, false, "dnx Codebelt.Agentic.Cli --no-http-cache --yes -- version")]
    [InlineData(ToolOrigin.PackageCache, true, "dotnet tool update Codebelt.Agentic.Cli")]
    [InlineData(ToolOrigin.GlobalTool, true, "dotnet tool update --global Codebelt.Agentic.Cli")]
    [InlineData(ToolOrigin.ToolPath, false, "dotnet tool update --tool-path \"tools dir\" Codebelt.Agentic.Cli")]
    public void Report_ShouldGiveTheCommandThatFitsHowTheToolRuns(object origin, bool pinned, string command)
    {
        var report = UpdateCommand.Report(Installed((ToolOrigin)origin), pinned ? new ManifestPin("dotnet-tools.json", "1.0.0") : null, Offers("1.1.0"));

        Assert.Equal(command, report[^1].Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Report_ShouldNameARejectedManifestWhetherOrNotTheSourcesAnswer(bool sourcesAnswer)
    {
        var report = UpdateCommand.Report(Installed(ToolOrigin.PackageCache), new ManifestPin("dotnet-tools.json", null), sourcesAnswer ? Offers("1.1.0") : new PackageLookup([], "offline"));

        Assert.Contains(report, line => line.StartsWith("dotnet-tools.json is not a valid tool manifest", StringComparison.Ordinal));
    }

    [Fact]
    public void Report_ShouldMoveAnOutdatedPinWithoutUpdatingACurrentGlobalTool()
    {
        var installation = Installed(ToolOrigin.GlobalTool) with { Version = "1.1.0" };

        var report = UpdateCommand.Report(installation, new ManifestPin("dotnet-tools.json", "1.0.0"), Offers("1.1.0"));

        Assert.Equal("dotnet tool update Codebelt.Agentic.Cli", report[^1].Trim());
        Assert.DoesNotContain(report, line => line.Contains("--global", StringComparison.Ordinal));
    }

    [Fact]
    public void Report_ShouldNotPromiseAVersionThatSourceMappingMayWithhold()
    {
        var lookup = new PackageLookup([new("corp", true, "1.0.0"), new("nuget.org", true, "2.0.0")]) { IsSourceMapped = true };
        var installation = Installed(ToolOrigin.PackageCache);

        var report = UpdateCommand.Report(installation, null, lookup);
        var checks = DoctorCommand.Check(Facts(installation, lookup: lookup));

        Assert.Contains(report, line => line.Contains("1.0.0 on corp, 2.0.0 on nuget.org", StringComparison.Ordinal));
        Assert.DoesNotContain(report, line => line.Contains("is available", StringComparison.Ordinal));
        Assert.Equal("warning", checks.Single(check => check.Name == "mapping").Status);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.0.0+local.abc", "1.0.0")]
    [InlineData("1.1.0", "1.0.0")]
    public void Report_ShouldSuggestNothingWhenTheRunningVersionIsNotOlder(string running, string newest)
    {
        var report = UpdateCommand.Report(Installed(ToolOrigin.PackageCache) with { Version = running }, null, Offers(newest));

        Assert.DoesNotContain(report, line => line.StartsWith("  ", StringComparison.Ordinal));
        Assert.Equal(running.Contains("+local.", StringComparison.Ordinal), report.Any(line => line.Contains("contributor build", StringComparison.Ordinal)));
    }

    [Fact]
    public void Check_ShouldCallOnlyWhatStopsDnxAProblem()
    {
        string Status(string name, IReadOnlyList<InstalledSdk> sdks, string? selected, ManifestPin? pin = null, PackageLookup? lookup = null) =>
            DoctorCommand.Check(new(Installed(ToolOrigin.PackageCache), [], pin, sdks, selected, lookup)).Single(check => check.Name == name).Status;

        Assert.Equal("problem", Status("sdk", [], null));
        Assert.Equal("problem", Status("sdk", [new("9.0.300", "9")], "9.0.300"));
        Assert.Equal("warning", Status("sdk", Sdks, "8.0.428"));
        Assert.Equal("warning", Status("sdk", Sdks, null));
        Assert.Equal("ok", Status("sdk", Sdks, "11.0.101"));
        Assert.Equal("warning", Status("pin", Sdks, "11.0.101", new("m", "0.9.0"), Offers("1.0.0")));
        Assert.Equal("ok", Status("pin", Sdks, "11.0.101", new("m", "1.0.0"), Offers("1.0.0")));
        Assert.Equal("problem", Status("pin", Sdks, "11.0.101", new("m", null)));
        Assert.Equal("warning", Status("update", Sdks, "11.0.101", lookup: Offers("1.1.0")));
        Assert.Equal("warning", Status("sources", Sdks, "11.0.101", lookup: new PackageLookup([], "offline")));
    }

    [Fact]
    public void ToJson_ShouldKeepItsDocumentedShape()
    {
        var facts = Facts(Installed(ToolOrigin.PackageCache));

        var json = JsonNode.Parse(DoctorCommand.ToJson(facts, DoctorCommand.Check(facts)))!.AsObject();

        Assert.Equal(["schemaVersion", "version", "origin", "runtime", "sdks", "selectedSdk", "pin", "cachedVersions", "latestStable", "sources", "capabilities", "checks"], json.Select(entry => entry.Key));
        Assert.Contains("validate-commit", json["capabilities"]!.AsArray().Select(name => name!.GetValue<string>()));
        Assert.Equal(["8.0.428", "11.0.101"], json["sdks"]!.AsArray().Select(name => name!.GetValue<string>()));
    }

    [Fact]
    public void ParseSdks_ShouldReadPathsWithSpacesAndIgnoreOtherLines()
    {
        var sdks = DotnetHost.ParseSdks("Welcome!\r\n10.0.405 [C:\\Program Files\\dotnet\\sdk]\r\n11.0.100-rc.1.25451.107 [/usr/share/dotnet/sdk]\n");

        Assert.Equal(["10.0.405", "11.0.100-rc.1.25451.107"], sdks.Select(sdk => sdk.Version));
        Assert.StartsWith("C:\\Program Files\\dotnet\\sdk", sdks[0].Driver, StringComparison.Ordinal);
        Assert.Equal(11, sdks[1].Major);
    }

    private static ToolInstallation Installed(ToolOrigin origin) => new("1.0.0", origin, "tools dir");

    private static DoctorFacts Facts(ToolInstallation installation, PackageLookup? lookup = null) => new(installation, ["1.0.0"], null, Sdks, "11.0.101", lookup);

    private static PackageLookup Offers(string version) => new([new SourceStatus("nuget.org", true, version)]);
}
