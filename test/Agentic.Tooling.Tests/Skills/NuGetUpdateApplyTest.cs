using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.NuGetUpdateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>The dotnet-nuget-update tool's edits: central and project versions, encodings and layouts, conflicts and the update command's safe steps.</summary>
[Trait("Category", "Integration")]
public class NuGetUpdateApplyTest : Test
{
    public NuGetUpdateApplyTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Apply_ShouldUpdateCentralVersionsAndKeepCommentsLineEndingsAndOtherFiles()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = (CentralHeader + """
                  <ItemGroup>
                    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                    <!-- Keep this comment exactly where it is -->
                    <PackageVersion Include="SomePackage" Version="1.0.0" />
                    <PackageVersion Include="Asp.Versioning.Http" Version="8.1.0" />
                  </ItemGroup>
                </Project>
                """).ReplaceLineEndings("\r\n"),
            ["README.txt"] = "do not touch",
        });
        var props = Path.Combine(repo, "Directory.Packages.props");
        var before = File.ReadAllText(props);
        var result = Ok(await f.ToolAsync(["apply", repo, "--updates", """[{"id":"Newtonsoft.Json","condition":null,"from":"13.0.3","to":"13.0.4"},{"id":"Asp.Versioning.Http","condition":null,"from":"8.1.0","to":"8.1.1"}]"""], token));
        Assert.True((string?)result["mode"] == "central" && Outcomes(result).SequenceEqual(["applied", "applied"]), $"applied: {result}");
        var after = File.ReadAllText(props);
        Assert.True(after == before.Replace("\"13.0.3\"", "\"13.0.4\"").Replace("\"8.1.0\"", "\"8.1.1\""), $"only the two versions changed:\n{after}");
        Assert.True(File.ReadAllText(Path.Combine(repo, "README.txt")) == "do not touch", "unrelated file");
        var conflict = Ok(await f.ToolAsync(["apply", repo, "--updates", """[{"id":"Newtonsoft.Json","condition":null,"from":"13.0.3","to":"13.0.5"}]"""], token));
        Assert.True(Outcomes(conflict).SequenceEqual(["conflict"]) && File.ReadAllText(props) == after, $"stale from is a conflict: {conflict}");
        var unknown = Ok(await f.ToolAsync(["apply", repo, "--updates", """{"id":"Nope","from":"1.0.0","to":"1.0.1"}"""], token));
        Assert.True(Outcomes(unknown).SequenceEqual(["not-found"]), $"unknown package: {unknown}");
    }

    [Fact]
    public async Task Apply_ShouldUpdateProjectReferencesInProjectMode()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new()
        {
            ["src/App/App.csproj"] = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                    <PackageReference Include="Asp.Versioning.Http" Version="8.1.0" />
                  </ItemGroup>
                </Project>
                """,
            ["src/Lib/Lib.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>""",
            ["Directory.Build.props"] = "<Project />",
        });
        var result = Ok(await f.ToolAsync(["apply", "-RepoRoot", repo, "-Updates", """[{"id":"Newtonsoft.Json","condition":null,"from":"13.0.3","to":"13.0.4"},{"id":"Asp.Versioning.Http","condition":null,"from":"8.1.0","to":"8.1.1"}]"""], token));
        Assert.True((string?)result["mode"] == "project" && Outcomes(result).SequenceEqual(["applied", "applied", "applied"]), $"every matching project is updated: {result}");
        var app = File.ReadAllText(Path.Combine(repo, "src", "App", "App.csproj"));
        Assert.True(app.Contains("""Newtonsoft.Json" Version="13.0.4""") && app.Contains("""Asp.Versioning.Http" Version="8.1.1"""), app);
        Assert.True(File.ReadAllText(Path.Combine(repo, "src", "Lib", "Lib.csproj")).Contains("""Version="13.0.4"""), "second project");
        var targeted = Ok(await f.ToolAsync(["apply", repo, "--updates", $$"""[{"id":"Newtonsoft.Json","from":"13.0.4","to":"13.0.5","sourceFile":"{{Path.Combine("src", "Lib", "Lib.csproj").Replace("\\", "\\\\")}}"}]"""], token));
        Assert.True(Outcomes(targeted).SequenceEqual(["applied"]) && File.ReadAllText(Path.Combine(repo, "src", "App", "App.csproj")).Contains("13.0.4"), $"sourceFile narrows the edit: {targeted}");
        var stale = Ok(await f.ToolAsync(["apply", repo, "--updates", """[{"id":"Newtonsoft.Json","from":"1.0.0","to":"2.0.0"}]"""], token));
        Assert.True(Outcomes(stale).SequenceEqual(["conflict", "conflict"]), $"one conflict per file: {stale}");
    }

    [Fact]
    public async Task Apply_ShouldKeepEncodingsAndEditElementVersionsAndConditions()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = CentralHeader + """
                  <ItemGroup Condition="$(TargetFramework.StartsWith(&apos;net9&apos;))">
                    <PackageVersion Include="Logging" Version="9.0.0" />
                  </ItemGroup>
                  <ItemGroup Condition="$(TargetFramework.StartsWith('net10'))">
                    <PackageVersion Include="Logging" Version="9.0.0" />
                    <PackageVersion
                        Include="Spread"
                        Version="1.0.0" />
                    <PackageVersion Include="Element">
                      <Version>2.0.0</Version>
                    </PackageVersion>
                  </ItemGroup>
                </Project>
                """,
            ["src/App/App.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Spread" VersionOverride="1.0.0" /></ItemGroup></Project>""",
        });
        var props = Path.Combine(repo, "Directory.Packages.props");
        File.WriteAllText(props, File.ReadAllText(props), new UTF8Encoding(true));
        var project = Path.Combine(repo, "src", "App", "App.csproj");
        File.WriteAllText(project, File.ReadAllText(project), new UnicodeEncoding(false, true));
        var net10 = "$(TargetFramework.StartsWith('net10'))";
        var updates = new JsonArray(
            Update("Logging", "$(TargetFramework.StartsWith('net9'))", "9.0.0", "9.0.1"),
            Update("Logging", net10, "9.0.0", "10.0.0"),
            Update("Spread", net10, "1.0.0", "1.0.1"),
            Update("Element", net10, "2.0.0", "2.1.0"),
            Update("Spread", null, "1.0.0", "1.2.0", Path.Combine("src", "App", "App.csproj")));
        var file = Path.Combine(repo, "..", Path.GetFileName(repo) + "-updates.json");
        File.WriteAllText(file, updates.ToJsonString());
        var dry = Ok(await f.ToolAsync(["apply", repo, "--updates-file", file, "--dry-run"], token));
        Assert.True(Outcomes(dry).All(outcome => outcome == "dry-run") && Outcomes(dry).Count == 5, $"dry run: {dry}");
        var result = Ok(await f.ToolAsync(["apply", repo, "--updates-file", file], token));
        Assert.True(Outcomes(result).All(outcome => outcome == "applied"), $"applied: {result}");
        var bytes = File.ReadAllBytes(props);
        Assert.True(bytes is [0xEF, 0xBB, 0xBF, ..], "UTF-8 byte order mark kept");
        var text = File.ReadAllText(props);
        Assert.True(text.Contains("""Include="Logging" Version="9.0.1""") && text.Contains("""Include="Logging" Version="10.0.0""") && text.Contains("""Version="1.0.1" />""")
            && text.Contains("<Version>2.1.0</Version>") && text.Contains("&apos;net9&apos;"), text);
        Assert.True(File.ReadAllBytes(project) is [0xFF, 0xFE, ..] && File.ReadAllText(project).Contains("""VersionOverride="1.2.0"""), "UTF-16 project edited in place");
    }

    [Fact]
    public async Task Apply_ShouldTreatDuplicatesInTwoCentralFilesAsConflicts()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = Central("""<PackageVersion Include="Shared" Version="1.0.0" />"""),
            ["nested/Directory.Packages.props"] = Central("""<PackageVersion Include="Shared" Version="1.0.0" />"""),
        });
        var result = Ok(await f.ToolAsync(["apply", repo, "--updates", """[{"id":"Shared","from":"1.0.0","to":"1.0.1"}]"""], token));
        Assert.True(Outcomes(result).SequenceEqual(["conflict", "conflict"]), $"ambiguous update: {result}");
        var nested = Path.Combine("nested", "Directory.Packages.props");
        var targeted = Ok(await f.ToolAsync(["apply", repo, "--updates", $$"""[{"id":"Shared","from":"1.0.0","to":"1.0.1","sourceFile":"{{nested.Replace("\\", "\\\\")}}"}]"""], token));
        Assert.True(Outcomes(targeted).SequenceEqual(["applied"]) && File.ReadAllText(Path.Combine(repo, nested)).Contains("1.0.1")
            && File.ReadAllText(Path.Combine(repo, "Directory.Packages.props")).Contains("1.0.0"), $"targeted: {targeted}");
    }

    [Fact]
    public async Task Apply_ShouldRejectMissingDoubledAndMalformedUpdateLists()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new() { ["Directory.Packages.props"] = Central("""<PackageVersion Include="A" Version="1.0.0" />""") });
        var none = await f.ToolAsync(["apply", repo], token);
        Assert.True(none.Code == 2 && none.Error.Contains("One of --updates or --updates-file is required."), $"none: {none.Code} {none.Error}");
        var both = await f.ToolAsync(["apply", repo, "--updates", "[]", "--updates-file", "x.json"], token);
        Assert.True(both.Code == 2 && both.Error.Contains("not both"), $"both: {both.Code} {both.Error}");
        var bad = await f.ToolAsync(["apply", repo, "--updates", """[{"id":"A","to":"1.0.1"}]"""], token);
        Assert.True(bad.Code == 1 && bad.Error.Contains("Update 1 has no 'from'"), $"missing from: {bad.Code} {bad.Error}");
        var broken = await f.ToolAsync(["apply", repo, "--updates", "[{"], token);
        Assert.True(broken.Code == 1 && broken.Output.Length == 0, $"broken JSON: {broken.Code} {broken.Error}");
    }

    [Fact]
    public async Task Update_ShouldApplySafeStepsAndHoldNotesAndMajors()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed(new() { ["safe.package"] = ["1.0.0", "1.0.1"], ["note.package"] = ["1.0.0", "1.0.1"], ["major.package"] = ["1.0.0", "2.0.0"] });
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = Central("""
                <PackageVersion Include="Safe.Package" Version="1.0.0" />
                <!-- Hold until downstream package catches up -->
                <PackageVersion Include="Note.Package" Version="1.0.0" />
                <PackageVersion Include="Major.Package" Version="1.0.0" />
                """),
        });
        var props = Path.Combine(repo, "Directory.Packages.props");
        var original = File.ReadAllText(props);
        var preview = Ok(await f.ToolAsync(["update", repo, "--yolo", "--source", feed, "--dry-run"], token));
        Assert.True(preview["updates"]!.AsArray().Count == 1 && Outcomes(preview["apply"]!).SequenceEqual(["dry-run"]), $"preview: {preview["apply"]}");
        Assert.True((int)preview["appliedCount"]! == 0 && preview["applyComplete"]!.GetValue<bool>() == false && preview["dryRun"]!.GetValue<bool>(), "a dry run is not complete");
        Assert.True(File.ReadAllText(props) == original, "the dry run wrote nothing");

        var result = Ok(await f.ToolAsync(["update", repo, "-Yolo", "-Source", feed, "-AsJson"], token));
        Assert.True((string?)result["mode"] == "yolo" && (int)result["appliedCount"]! == 1 && result["applyComplete"]!.GetValue<bool>(), $"yolo: {result["apply"]}");
        Assert.True(result["heldMajors"]!.AsArray().Count == 1 && result["noteHeld"]!.AsArray().Count == 1 && result["unresolved"]!.AsArray().Count == 0, "held rows");
        var text = File.ReadAllText(props);
        Assert.True(text.Contains("""Safe.Package" Version="1.0.1""") && text.Contains("""Note.Package" Version="1.0.0""") && text.Contains("""Major.Package" Version="1.0.0"""), text);

        var again = Ok(await f.ToolAsync(["update", repo, "--apply-auto", "--source", feed, "--dry-run"], token));
        Assert.True((string?)again["mode"] == "apply-auto" && (int)again["appliedCount"]! == 0 && again["applyComplete"]!.GetValue<bool>(), $"nothing left: {again["apply"]}");
        Assert.True(again["apply"]!["skipped"]!.GetValue<bool>() && (string?)again["apply"]!["reason"] == "no note-bearing auto candidates were applied automatically", $"skip reason: {again["apply"]}");

        var mode = await f.ToolAsync(["update", repo, "--source", feed], token);
        Assert.True(mode.Code == 2 && mode.Error.Contains("Specify --yolo"), $"no mode: {mode.Code} {mode.Error}");
    }
}
