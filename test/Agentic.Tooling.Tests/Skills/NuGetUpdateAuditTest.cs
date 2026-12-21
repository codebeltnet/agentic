using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.NuGetUpdateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Version comparison, resolution, the package graph, audit classification and target framework discovery of the dotnet-nuget-update tool, from local folder feeds.</summary>
[Trait("Category", "Integration")]
public class NuGetUpdateAuditTest : Test
{
    public NuGetUpdateAuditTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData("1.0.0-rc.2", "1.0.0", "lt")]
    [InlineData("1.0.0", "1.0.0-rc.2", "gt")]
    [InlineData("1.0.0+abc", "1.0.0", "eq")]
    [InlineData("1.0", "1.0.0.0", "eq")]
    [InlineData("4.0.100.6", "4.0.100.8", "lt")]
    [InlineData("1.0.0-rc.10", "1.0.0-rc.9", "gt")]
    [InlineData("1.0.0-1", "1.0.0-alpha", "lt")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", "lt")]
    [InlineData("1.0.0-beta", "1.0.0-alpha", "gt")]
    [InlineData("13.0.4", "13.0.10", "lt")]
    public void Compare_ShouldOrderPrereleaseBuildMetadataFourPartsAndTokens(string a, string b, string relation)
    {
        var result = Commands.Compare(a, b);
        Assert.Equal(relation, (string?)result["relation"]);
        Assert.Equal(relation == "lt" ? b : a, (string?)result["newer"]);
        Assert.Equal(relation switch { "lt" => -1, "eq" => 0, _ => 1 }, (int)result["compare"]!);
    }

    [Fact]
    public async Task Compare_ShouldAcceptPositionalAndPowerShellStyleArguments()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var positional = Ok(await f.ToolAsync(["compare", "1.0.0-rc.2", "1.0.0"], token));
        Assert.True((string?)positional["relation"] == "lt" && (string?)positional["newer"] == "1.0.0" && (int)positional["compare"]! == -1, $"positional: {positional}");
        var named = Ok(await f.ToolAsync(["compare", "-A", "2.0.0", "-B", "1.0.0", "-AsJson"], token));
        Assert.True((string?)named["relation"] == "gt", $"PowerShell-style names: {named}");
    }

    [Fact]
    public async Task Compare_ShouldRefuseAVersionExpression()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var run = await f.ToolAsync(["compare", "$(Version)", "1.0.0"], token);
        Assert.True(run.Code == 1 && run.Output.Length == 0 && run.Error.Contains("[FAILED]") && run.Error.Contains("Non-literal NuGet version expression"), $"exit {run.Code}: {run.Error}");
    }

    [Fact]
    public async Task Resolve_ShouldReportStablePrereleaseAndSortedVersions()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed(new()
        {
            ["xunit.v3"] = ["2.0.0-pre.2", "1.0.0", "2.0.0-pre.1", "1.1.0"],
            ["somepackage.prerelease"] = ["1.0.0-rc.1", "2.0.0-rc.1", "1.0.0-rc.2"],
            ["newtonsoft.json"] = ["13.0.4", "13.0.2", "13.0.3"],
        });
        var stable = Ok(await f.ToolAsync(["resolve", "xunit.v3", "--source", feed], token));
        Assert.True((string?)stable["latest"] == "1.1.0" && (string?)stable["latestStable"] == "1.1.0" && (string?)stable["latestAny"] == "2.0.0-pre.2", $"stable: {stable}");
        Assert.True(Strings(stable["versions"]).SequenceEqual(["1.0.0", "1.1.0", "2.0.0-pre.1", "2.0.0-pre.2"]), $"sorted: {stable["versions"]}");
        var any = Ok(await f.ToolAsync(["resolve", "somepackage.prerelease", "--source", feed, "--include-prerelease"], token));
        Assert.True((string?)any["latest"] == "2.0.0-rc.1" && any["latestStable"] is null, $"prerelease: {any}");
        var sorted = Ok(await f.ToolAsync(["resolve", "-Id", "Newtonsoft.Json", "-Source", feed], token));
        Assert.True(Strings(sorted["versions"]).SequenceEqual(["13.0.2", "13.0.3", "13.0.4"]), $"semantic sort: {sorted["versions"]}");
        var missing = Ok(await f.ToolAsync(["resolve", "no.such.package", "--source", feed], token));
        Assert.True(missing["found"]!.GetValue<bool>() == false && ((string?)missing["error"])!.Contains("no.such.package"), $"missing: {missing}");
    }

    [Fact]
    public async Task Audit_ShouldClassifyEachKindOfVersionStep()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed(new()
        {
            ["patch.pkg"] = ["1.0.0", "1.0.1"], ["minor.pkg"] = ["1.0.0", "1.1.0"], ["major.pkg"] = ["1.0.0", "2.0.0"],
            ["revision.pkg"] = ["4.0.100.6", "4.0.100.8"], ["prerelease.pkg"] = ["1.0.0-rc.1", "1.0.0-rc.2"], ["current.pkg"] = ["1.0.0"],
            ["ahead.pkg"] = ["1.0.0"],
        });
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = Central("""
                <PackageVersion Include="Patch.Pkg" Version="1.0.0" />
                <PackageVersion Include="Minor.Pkg" Version="1.0.0" />
                <PackageVersion Include="Major.Pkg" Version="1.0.0" />
                <PackageVersion Include="Revision.Pkg" Version="4.0.100.6" />
                <PackageVersion Include="Prerelease.Pkg" Version="1.0.0-rc.1" />
                <PackageVersion Include="Current.Pkg" Version="1.0.0" />
                <PackageVersion Include="Ahead.Pkg" Version="3.0.0" />
                """),
        });
        var audit = Ok(await f.ToolAsync(["audit", repo, "--source", feed], token));
        foreach (var (id, bump, action) in new[] { ("Patch.Pkg", "patch", "auto"), ("Minor.Pkg", "minor", "auto"), ("Major.Pkg", "major", "approval"),
            ("Revision.Pkg", "revision", "auto"), ("Prerelease.Pkg", "prerelease", "auto"), ("Current.Pkg", "none", "current"), ("Ahead.Pkg", "none", "current") })
        {
            var row = Row(audit, id);
            Assert.True((string?)row["bump"] == bump && (string?)row["action"] == action, $"{id}: {row}");
        }
        Assert.True((string?)Row(audit, "Major.Pkg")["reason"] == "major step - requires human approval before applying", $"major reason: {Row(audit, "Major.Pkg")}");
        Assert.True((string?)Row(audit, "Patch.Pkg")["reason"] == "patch step" && (string?)Row(audit, "Current.Pkg")["reason"] == "already newest allowed", "reasons");
    }

    [Fact]
    public async Task Graph_ShouldKeepConditionalRowsNotesAndThePackageFilter()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = CentralHeader + """
                  <ItemGroup Condition="$(TargetFramework.StartsWith('net9'))">
                    <PackageVersion Include="Microsoft.Extensions.Logging" Version="9.0.0" />
                  </ItemGroup>
                  <ItemGroup Condition="$(TargetFramework.StartsWith('net10'))">
                    <PackageVersion Include="Microsoft.Extensions.Logging" Version="10.0.0" />
                    <!-- Pinned until downstream package catches up -->
                    <PackageVersion Include="SomePackage" Version="1.0.0" />
                    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                    <!-- Trailing note -->
                  </ItemGroup>
                </Project>
                """,
        });
        var graph = Ok(await f.ToolAsync(["graph", repo], token));
        Assert.True(graph["found"]!.GetValue<bool>() && (int)graph["packageCount"]! == 4 && (int)graph["groupCount"]! == 2, $"graph: {graph}");
        Assert.True((string?)graph["managePackageVersionsCentrally"] == "true", "managed flag");
        Assert.True(Strings(graph["conditions"]).Count == 2, $"conditions: {graph["conditions"]}");
        var packages = graph["packages"]!.AsArray();
        Assert.True(packages.Count(item => (string?)item!["id"] == "Microsoft.Extensions.Logging") == 2, "two conditional rows");
        Assert.True((string?)packages.Single(item => (string?)item!["id"] == "SomePackage")!["note"] == "Pinned until downstream package catches up", "leading note");
        Assert.True((string?)packages.Single(item => (string?)item!["id"] == "Newtonsoft.Json")!["note"] == "Trailing note", "trailing note documents the last declaration");
        Assert.True(packages.Single(item => (string?)item!["id"] == "Microsoft.Extensions.Logging" && (string?)item["version"] == "10.0.0")!["note"] is null, "a comment between declarations belongs to the next one");
        var filtered = Ok(await f.ToolAsync(["graph", repo, "--package", "microsoft.extensions.logging"], token));
        Assert.True((int)filtered["packageCount"]! == 2 && (int)filtered["groupCount"]! == 2, $"filter: {filtered}");
        var none = Ok(await f.ToolAsync(["graph", f.Repo(new() { ["README.md"] = "none" })], token));
        Assert.True(none["found"]!.GetValue<bool>() == false, $"no file: {none}");
    }

    [Fact]
    public async Task Audit_ShouldKeepBandsNotesMajorsAndUnresolvedRows()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed(new()
        {
            ["microsoft.extensions.logging"] = ["9.0.0", "9.0.1", "10.0.0", "11.0.0-preview.1"],
            ["newtonsoft.json"] = ["12.0.0", "13.0.0", "13.0.1", "13.0.2", "13.0.3"],
            ["asp.versioning.http"] = ["8.0.0", "8.1.0", "8.1.1", "9.0.0"],
            ["somepackage"] = ["1.0.0", "1.0.1"],
        });
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = CentralHeader + """
                  <ItemGroup Condition="$(TargetFramework.StartsWith('net9'))">
                    <PackageVersion Include="Microsoft.Extensions.Logging" Version="9.0.0" />
                  </ItemGroup>
                  <ItemGroup>
                    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                    <!-- Broken until downstream package catches up -->
                    <PackageVersion Include="SomePackage" Version="1.0.0" />
                    <PackageVersion Include="Asp.Versioning.Http" Version="8.1.0" />
                    <PackageVersion Include="Unresolvable.Pkg" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """,
            ["Directory.Build.props"] = "<Project><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>",
        });
        var audit = Ok(await f.ToolAsync(["audit", "-RepoRoot", repo, "-Source", feed, "-AsJson"], token));
        Assert.True((string?)audit["management"] == "central", "central management");
        Assert.True((string?)Row(audit, "Microsoft.Extensions.Logging")["action"] == "auto" && (string?)Row(audit, "Microsoft.Extensions.Logging")["candidate"] == "9.0.1", "net9 band");
        Assert.True((string?)Row(audit, "Asp.Versioning.Http")["action"] == "approval" && (string?)Row(audit, "Asp.Versioning.Http")["candidate"] == "9.0.0", "major");
        var note = Row(audit, "SomePackage");
        Assert.True((string?)note["note"] == "Broken until downstream package catches up" && (string?)note["action"] == "auto"
            && ((string?)note["reason"])!.EndsWith(" - READ THE NOTE before applying"), $"note row: {note}");
        var missing = Row(audit, "Unresolvable.Pkg");
        Assert.True((string?)missing["action"] == "unresolved" && ((string?)missing["reason"])!.StartsWith("not resolvable: "), $"unresolved: {missing}");
        var summary = audit["summary"]!;
        Assert.True((int)summary["declared"]! == 5 && (int)audit["declared"]! == 5, $"declared: {summary}");
        Assert.True((int)summary["current"]! + (int)summary["auto"]! + (int)summary["approval"]! + (int)summary["unresolved"]! == 5, $"summary arithmetic: {summary}");
    }

    [Fact]
    public async Task Audit_ShouldHoldEachDeclarationInItsDotNetBand()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed(new()
        {
            ["microsoft.extensions.logging"] = ["9.0.0", "9.0.5", "10.0.0", "10.0.2", "11.0.0-preview.1"],
            ["microsoft.entityframeworkcore"] = ["10.0.0", "10.0.7", "11.0.0-preview.1"],
            ["asp.versioning.http"] = ["8.0.0", "8.1.0", "8.1.1", "9.0.0"],
        });
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = CentralHeader + """
                  <ItemGroup Condition="$(TargetFramework.StartsWith('net9'))">
                    <PackageVersion Include="Microsoft.Extensions.Logging" Version="9.0.5" />
                    <PackageVersion Include="Asp.Versioning.Http" Version="8.1.0" />
                  </ItemGroup>
                  <ItemGroup Condition="$(TargetFramework.StartsWith('net10'))">
                    <PackageVersion Include="Microsoft.Extensions.Logging" Version="10.0.0" />
                  </ItemGroup>
                  <ItemGroup Condition="$(TargetFramework.StartsWith('net10')) OR $(TargetFramework.StartsWith('net11'))">
                    <PackageVersion Include="Microsoft.EntityFrameworkCore" Version="10.0.0" />
                  </ItemGroup>
                </Project>
                """,
        });
        var audit = Ok(await f.ToolAsync(["audit", repo, "--source", feed], token));
        var rows = audit["rows"]!.AsArray();
        var net9 = rows.Single(row => (string?)row!["id"] == "Microsoft.Extensions.Logging" && ((string?)row["condition"])!.Contains("net9"))!;
        Assert.True((string?)net9["candidate"] == "9.0.5" && (int?)net9["band"] == 9 && (string?)net9["action"] == "current" && net9["heldByBand"]!.GetValue<bool>()
            && (string?)net9["reason"] == "newest within the net9 band; 10.0.2 exists outside it", $"net9: {net9}");
        var net10 = rows.Single(row => (string?)row!["id"] == "Microsoft.Extensions.Logging" && ((string?)row["condition"])!.Contains("net10"))!;
        Assert.True((string?)net10["candidate"] == "10.0.2" && (int?)net10["band"] == 10 && (string?)net10["reason"] == "patch step", $"net10: {net10}");
        var asp = Row(audit, "Asp.Versioning.Http");
        Assert.True(asp["band"] is null && (string?)asp["candidate"] == "9.0.0", $"a major that differs from the band infers no band: {asp}");
        var ef = Row(audit, "Microsoft.EntityFrameworkCore");
        Assert.True((int?)ef["band"] == 10 && (string?)ef["candidate"] == "10.0.7" && (string?)ef["reason"] == "patch step", $"combined condition: {ef}");
    }

    [Fact]
    public async Task Audit_ShouldMarkNonLiteralAndMissingVersionsAndFilterCurrentRows()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed(new() { ["fresh.pkg"] = ["1.0.0"], ["stale.pkg"] = ["1.0.0", "1.0.1"] });
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = Central("""
                <PackageVersion Include="Fresh.Pkg" Version="1.0.0" />
                <PackageVersion Include="Stale.Pkg" Version="1.0.0" />
                <PackageVersion Include="Floating.Pkg" Version="1.*" />
                <PackageVersion Include="Property.Pkg" Version="$(PropertyVersion)" />
                <PackageVersion Include="Bare.Pkg" />
                """),
            ["src/App/App.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <PackageReference Include="Stale.Pkg" VersionOverride="1.0.0" />
                    <PackageReference Include="Fresh.Pkg" />
                  </ItemGroup>
                </Project>
                """,
        });
        var audit = Ok(await f.ToolAsync(["audit", repo, "--source", feed], token));
        Assert.True((int)audit["declared"]! == 6, $"central rows plus the one project override: {audit["summary"]}");
        Assert.True(((string?)Row(audit, "Floating.Pkg")["reason"])!.StartsWith("non-literal version expression '1.*'"), "floating version");
        Assert.True(((string?)Row(audit, "Property.Pkg")["reason"])!.StartsWith("non-literal version expression '$(PropertyVersion)'"), "property version");
        Assert.True((string?)Row(audit, "Bare.Pkg")["reason"] == "declaration has no explicit version" && (string?)Row(audit, "Bare.Pkg")["action"] == "unresolved", "missing version");
        var overrides = audit["rows"]!.AsArray().Where(row => ((string?)row!["sourceFile"])!.EndsWith("App.csproj")).ToList();
        Assert.True(overrides.Count == 1 && (string?)overrides[0]!["candidate"] == "1.0.1", $"VersionOverride row: {string.Join(", ", overrides)}");
        var outdated = Ok(await f.ToolAsync(["audit", repo, "--source", feed, "--outdated-only"], token));
        Assert.True(outdated["rows"]!.AsArray().All(row => (string?)row!["action"] != "current") && (int)outdated["summary"]!["declared"]! == 6, $"outdated only: {outdated["summary"]}");
        var single = Ok(await f.ToolAsync(["audit", repo, "--source", feed, "--package", "stale.pkg"], token));
        Assert.True((int)single["declared"]! == 2, $"package filter: {single["summary"]}");
    }

    [Fact]
    public async Task Audit_ShouldReadProjectReferencesWhenCentralManagementIsOff()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed(new() { ["newtonsoft.json"] = ["13.0.3", "13.0.4"] });
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = """
                <Project>
                  <PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup>
                  <ItemGroup><PackageVersion Include="Ignored.Pkg" Version="1.0.0" /></ItemGroup>
                </Project>
                """,
            ["src/App/App.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>""",
            ["src/App/bin/Debug/Copy.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>""",
        });
        var audit = Ok(await f.ToolAsync(["audit", repo, "--source", feed], token));
        Assert.True((string?)audit["management"] == "project" && (int)audit["declared"]! == 1 && (string?)Row(audit, "Newtonsoft.Json")["candidate"] == "13.0.4", $"project mode: {audit}");
        var empty = Ok(await f.ToolAsync(["audit", f.Repo(new() { ["README.md"] = "none" }), "--source", feed], token));
        Assert.True(empty["found"]!.GetValue<bool>() == false && (int)empty["declared"]! == 0 && empty["rows"]!.AsArray().Count == 0, $"nothing declared: {empty}");
    }

    [Fact]
    public async Task Audit_ShouldMergeFeedsInSourceOrderAndReportEveryFailedFeed()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var first = f.Feed(new() { ["shared.pkg"] = ["1.0.0", "1.0.1"] });
        var second = f.Feed(new() { ["shared.pkg"] = ["1.0.2"], ["only.second"] = ["2.0.0", "2.0.1"] });
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = Central("""
                <PackageVersion Include="Shared.Pkg" Version="1.0.0" />
                <PackageVersion Include="Only.Second" Version="2.0.0" />
                <PackageVersion Include="Nowhere.Pkg" Version="1.0.0" />
                """),
        });
        var audit = Ok(await f.ToolAsync(["audit", repo, "--source", first, "--source", second], token));
        Assert.True((string?)Row(audit, "Shared.Pkg")["candidate"] == "1.0.2", $"merged: {Row(audit, "Shared.Pkg")}");
        Assert.True((string?)Row(audit, "Only.Second")["candidate"] == "2.0.1", "a package only the second feed has");
        var reason = (string?)Row(audit, "Nowhere.Pkg")["reason"];
        Assert.True(reason!.Contains(first) && reason.Contains(second) && reason.Contains(" | "), $"both feed errors: {reason}");
        var joined = Ok(await f.ToolAsync(["audit", repo, "--source", first + ";" + second], token));
        Assert.True((string?)Row(joined, "Shared.Pkg")["candidate"] == "1.0.2", "a semicolon-separated source list");
    }

    [Fact]
    public async Task TargetFrameworks_ShouldFollowImportsInMSBuildOrder()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new()
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><Framework>net8.0</Framework></PropertyGroup></Project>",
            ["a/Directory.Build.props"] = """<Project><Import Project="../shared/first.props" /><PropertyGroup><Framework>net9.0</Framework></PropertyGroup></Project>""",
            ["shared/first.props"] = """<Project><Import Project="$(MSBuildThisFileDirectory)second.props" /></Project>""",
            ["shared/second.props"] = "<Project><PropertyGroup><ExtraFramework>netstandard2.0</ExtraFramework></PropertyGroup></Project>",
            ["a/A.csproj"] = "<Project><PropertyGroup><TargetFrameworks>$(Framework);$(ExtraFramework)</TargetFrameworks></PropertyGroup></Project>",
            ["b/Directory.Build.props"] = "<Project><PropertyGroup><Framework>net10.0</Framework></PropertyGroup></Project>",
            ["b/B.csproj"] = "<Project><PropertyGroup><TargetFramework>$(Framework)</TargetFramework></PropertyGroup></Project>",
            ["c/C.csproj"] = "<Project><PropertyGroup><TargetFramework>$(PrivateFramework)</TargetFramework></PropertyGroup></Project>",
            ["unused.props"] = "<Project><PropertyGroup><PrivateFramework>net7.0</PrivateFramework></PropertyGroup></Project>",
            ["d/D.csproj"] = """<Project><Import Project="local.props" /><PropertyGroup><TargetFramework>$(Framework)</TargetFramework></PropertyGroup></Project>""",
            ["d/local.props"] = "<Project><PropertyGroup><Framework>net6.0</Framework></PropertyGroup></Project>",
            ["e/E.csproj"] = """<Project><Import Project="before.props" /><PropertyGroup><Framework>net5.0</Framework><TargetFramework>$(Framework)</TargetFramework></PropertyGroup><Import Project="after.targets" /></Project>""",
            ["e/before.props"] = """<Project><Import Project="before.props" /><PropertyGroup><Framework>net6.0</Framework></PropertyGroup></Project>""",
            ["e/after.targets"] = "<Project><PropertyGroup><Framework>net7.0</Framework></PropertyGroup></Project>",
            ["e/Directory.Build.targets"] = "<Project><PropertyGroup><Framework>net9.0</Framework></PropertyGroup></Project>",
            ["e/obj/Generated.csproj"] = "<Project><PropertyGroup><TargetFramework>net1.0</TargetFramework></PropertyGroup></Project>",
        });
        var result = Ok(await f.ToolAsync(["target-frameworks", repo], token));
        foreach (var (path, expected) in new[] { ("a/A.csproj", "net9.0,netstandard2.0"), ("b/B.csproj", "net10.0"), ("c/C.csproj", ""), ("d/D.csproj", "net6.0"), ("e/E.csproj", "net5.0") })
        {
            var project = result["projects"]!.AsArray().SingleOrDefault(item => ((string?)item!["path"])!.Replace('\\', '/') == path);
            Assert.True(project is not null && string.Join(',', Strings(project["targetFrameworks"])) == expected, $"{path}: {project}");
        }
        Assert.True(result["projects"]!.AsArray().Count == 5, "obj folders are skipped");
        Assert.True(Strings(result["unresolvedTokens"]).SequenceEqual(["$(PrivateFramework)"]), $"unresolved: {result["unresolvedTokens"]}");
        Assert.True(Strings(result["targetFrameworks"]).SequenceEqual(["net10.0", "net5.0", "net6.0", "net9.0", "netstandard2.0"]), $"all: {result["targetFrameworks"]}");
        var a = result["declaredIn"]!.AsArray().Single(item => ((string?)item!["path"])!.Replace('\\', '/') == "a/A.csproj")!;
        Assert.True((string?)a["scope"] == "Project" && (string?)a["rawValue"] == "$(Framework);$(ExtraFramework)" && (string?)a["property"] == "TargetFrameworks", $"declaration: {a}");

        // The eval fixture of the same layout gives the answer its eval expects.
        var fixture = Path.Combine(SkillScript.RepositoryRoot, "skills", "dotnet-nuget-update", "evals", "files", "scoped-frameworks");
        Assert.True(Directory.Exists(fixture), $"eval fixture missing: {fixture}");
        var scoped = Ok(await f.ToolAsync(["target-frameworks", fixture], token));
        Assert.True(Strings(scoped["targetFrameworks"]).SequenceEqual(["net10.0", "net9.0"]) && Strings(scoped["unresolvedTokens"]).SequenceEqual(["$(PrivateFramework)"]), $"eval fixture: {scoped}");
    }
}
