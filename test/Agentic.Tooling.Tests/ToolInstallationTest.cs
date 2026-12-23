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
        Assert.Equal(installation.Origin == ToolOrigin.PackageCache ? ["0.9.0", "1.0.0"] : [], installation.CachedVersions);
        Assert.Equal(installation.Origin == ToolOrigin.PackageCache, installation.Invocation.StartsWith("dnx ", StringComparison.Ordinal));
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

        Manifest(".", """{ "isRoot": true, "tools": { "Codebelt.Agentic.CLI": { "version": "0.1.0" } } }""");
        Assert.Equal("0.1.0", ManifestPin.Find(inner)!.Version);

        Manifest("repo/src", """{ "isRoot": false, "tools": { "other": { "version": "9.0.0" } } }""");
        Assert.Equal("0.1.0", ManifestPin.Find(inner)!.Version);

        Manifest("repo", """{ "isRoot": true, "tools": { "codebelt.agentic.cli": { "version": "0.2.0" } } }""");
        Assert.Equal("0.2.0", ManifestPin.Find(inner)!.Version);

        Manifest("repo", """{ "isRoot": true, "tools": {} }""");
        Assert.Null(ManifestPin.Find(inner));

        Manifest("repo", "{ not json");
        Assert.Equal("0.1.0", ManifestPin.Find(inner)!.Version);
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
        var facts = new DoctorFacts(Installed(ToolOrigin.PackageCache), null, Sdks, "11.0.101", lookup);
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
    public void Check_ShouldCallOnlyAMissingSdkAProblem()
    {
        string Status(string name, IReadOnlyList<InstalledSdk> sdks, string? selected, ManifestPin? pin = null, PackageLookup? lookup = null) =>
            DoctorCommand.Check(new(Installed(ToolOrigin.PackageCache), pin, sdks, selected, lookup)).Single(check => check.Name == name).Status;

        Assert.Equal("problem", Status("sdk", [], null));
        Assert.Equal("problem", Status("sdk", [new("9.0.300", "9")], "9.0.300"));
        Assert.Equal("warning", Status("sdk", Sdks, "8.0.428"));
        Assert.Equal("warning", Status("sdk", Sdks, null));
        Assert.Equal("ok", Status("sdk", Sdks, "11.0.101"));
        Assert.Equal("warning", Status("pin", Sdks, "11.0.101", new("m", "0.9.0"), Offers("1.0.0")));
        Assert.Equal("ok", Status("pin", Sdks, "11.0.101", new("m", "1.0.0"), Offers("1.0.0")));
        Assert.Equal("warning", Status("update", Sdks, "11.0.101", lookup: Offers("1.1.0")));
        Assert.Equal("warning", Status("sources", Sdks, "11.0.101", lookup: new PackageLookup([], "offline")));
    }

    [Fact]
    public void ToJson_ShouldKeepItsDocumentedShape()
    {
        var facts = new DoctorFacts(Installed(ToolOrigin.PackageCache), null, Sdks, "11.0.101", null);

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

    private static ToolInstallation Installed(ToolOrigin origin) => new("1.0.0", origin, "tools dir", ["1.0.0"]);

    private static PackageLookup Offers(string version) => new([new SourceStatus("nuget.org", true, version)]);
}
