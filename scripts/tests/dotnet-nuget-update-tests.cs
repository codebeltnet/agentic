#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../skills/git-remote-pr/scripts/GitProcess.cs
#:include ../../skills/git-remote-pr/scripts/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Execution;

// Black-box tests for the dotnet-nuget-update tool (scripts/nuget-update.cs). Every case runs the built tool as a
// separate process against its own temporary repository. Package feeds are local folders or a small HTTP server on
// the loopback address, so no case reaches nuget.org. The cases cover the eight former PowerShell test scripts, plus
// HTTP feeds, timeouts, bounded parallel reads, progress output and usage errors.
if (args.Length < 1 || !File.Exists(args[0])) throw new ArgumentException("Pass the built nuget-update.dll, then optional case name filters.");
var app = Path.GetFullPath(args[0]);
var watch = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var root = Path.Combine(Path.GetTempPath(), "dotnet-nuget-update-test-" + Guid.NewGuid().ToString("N")[..12]);
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var dotnetRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;
var runs = 0;
var folders = 0;
// The repository root: the folder above scripts/tests, found from the working directory (the validator runs from the root).
var repositoryRoot = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(repositoryRoot, "scripts", "tests", "dotnet-nuget-update-tests.cs")))
{
    repositoryRoot = Path.GetDirectoryName(repositoryRoot) ?? throw new InvalidOperationException("Run the tests from inside the repository.");
}

var cases = new List<(string Name, Func<CancellationToken, Task> Body)>();
void Case(string name, Func<CancellationToken, Task> body) => cases.Add((name, body));

const string CentralHeader = """
    <Project>
      <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
      </PropertyGroup>
    """;

// ---- versions (former test-version-comparison.ps1) ------------------------------------------------------------------

Case("compare orders prerelease, build metadata, four parts and tokens", async token =>
{
    (string A, string B, string Relation)[] pairs =
    [
        ("1.0.0-rc.2", "1.0.0", "lt"), ("1.0.0", "1.0.0-rc.2", "gt"), ("1.0.0+abc", "1.0.0", "eq"), ("1.0", "1.0.0.0", "eq"),
        ("4.0.100.6", "4.0.100.8", "lt"), ("1.0.0-rc.10", "1.0.0-rc.9", "gt"), ("1.0.0-1", "1.0.0-alpha", "lt"),
        ("1.0.0-alpha", "1.0.0-alpha.1", "lt"), ("1.0.0-beta", "1.0.0-alpha", "gt"), ("13.0.4", "13.0.10", "lt"),
    ];
    foreach (var (a, b, relation) in pairs)
    {
        var result = Ok(await ToolAsync(["compare", a, b], token));
        Must((string?)result["relation"] == relation, $"{a} vs {b}: {result}");
        Must((string?)result["newer"] == (relation == "lt" ? b : a), $"newer of {a} and {b}: {result}");
        Must((int)result["compare"]! == relation switch { "lt" => -1, "eq" => 0, _ => 1 }, $"compare of {a} and {b}: {result}");
    }
    var named = Ok(await ToolAsync(["compare", "-A", "2.0.0", "-B", "1.0.0", "-AsJson"], token));
    Must((string?)named["relation"] == "gt", $"PowerShell-style names: {named}");
});

Case("compare refuses a version expression", async token =>
{
    var run = await ToolAsync(["compare", "$(Version)", "1.0.0"], token);
    Must(run.Code == 1 && run.Output.Length == 0 && run.Error.Contains("[FAILED]") && run.Error.Contains("Non-literal NuGet version expression"), $"exit {run.Code}: {run.Error}");
});

Case("resolve reports stable, prerelease and sorted versions", async token =>
{
    var feed = Feed(new()
    {
        ["xunit.v3"] = ["2.0.0-pre.2", "1.0.0", "2.0.0-pre.1", "1.1.0"],
        ["somepackage.prerelease"] = ["1.0.0-rc.1", "2.0.0-rc.1", "1.0.0-rc.2"],
        ["newtonsoft.json"] = ["13.0.4", "13.0.2", "13.0.3"],
    });
    var stable = Ok(await ToolAsync(["resolve", "xunit.v3", "--source", feed], token));
    Must((string?)stable["latest"] == "1.1.0" && (string?)stable["latestStable"] == "1.1.0" && (string?)stable["latestAny"] == "2.0.0-pre.2", $"stable: {stable}");
    Must(Strings(stable["versions"]).SequenceEqual(["1.0.0", "1.1.0", "2.0.0-pre.1", "2.0.0-pre.2"]), $"sorted: {stable["versions"]}");
    var any = Ok(await ToolAsync(["resolve", "somepackage.prerelease", "--source", feed, "--include-prerelease"], token));
    Must((string?)any["latest"] == "2.0.0-rc.1" && any["latestStable"] is null, $"prerelease: {any}");
    var sorted = Ok(await ToolAsync(["resolve", "-Id", "Newtonsoft.Json", "-Source", feed], token));
    Must(Strings(sorted["versions"]).SequenceEqual(["13.0.2", "13.0.3", "13.0.4"]), $"semantic sort: {sorted["versions"]}");
    var missing = Ok(await ToolAsync(["resolve", "no.such.package", "--source", feed], token));
    Must(missing["found"]!.GetValue<bool>() == false && ((string?)missing["error"])!.Contains("no.such.package"), $"missing: {missing}");
});

Case("audit classifies each kind of version step", async token =>
{
    var feed = Feed(new()
    {
        ["patch.pkg"] = ["1.0.0", "1.0.1"], ["minor.pkg"] = ["1.0.0", "1.1.0"], ["major.pkg"] = ["1.0.0", "2.0.0"],
        ["revision.pkg"] = ["4.0.100.6", "4.0.100.8"], ["prerelease.pkg"] = ["1.0.0-rc.1", "1.0.0-rc.2"], ["current.pkg"] = ["1.0.0"],
        ["ahead.pkg"] = ["1.0.0"],
    });
    var repo = Repo(new()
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
    var audit = Ok(await ToolAsync(["audit", repo, "--source", feed], token));
    foreach (var (id, bump, action) in new[] { ("Patch.Pkg", "patch", "auto"), ("Minor.Pkg", "minor", "auto"), ("Major.Pkg", "major", "approval"),
        ("Revision.Pkg", "revision", "auto"), ("Prerelease.Pkg", "prerelease", "auto"), ("Current.Pkg", "none", "current"), ("Ahead.Pkg", "none", "current") })
    {
        var row = Row(audit, id);
        Must((string?)row["bump"] == bump && (string?)row["action"] == action, $"{id}: {row}");
    }
    Must((string?)Row(audit, "Major.Pkg")["reason"] == "major step - requires human approval before applying", $"major reason: {Row(audit, "Major.Pkg")}");
    Must((string?)Row(audit, "Patch.Pkg")["reason"] == "patch step" && (string?)Row(audit, "Current.Pkg")["reason"] == "already newest allowed", "reasons");
});

// ---- graph (former test-package-graph.ps1) --------------------------------------------------------------------------

Case("graph keeps conditional rows, notes and the package filter", async token =>
{
    var repo = Repo(new()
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
    var graph = Ok(await ToolAsync(["graph", repo], token));
    Must(graph["found"]!.GetValue<bool>() && (int)graph["packageCount"]! == 4 && (int)graph["groupCount"]! == 2, $"graph: {graph}");
    Must((string?)graph["managePackageVersionsCentrally"] == "true", "managed flag");
    Must(Strings(graph["conditions"]).Count == 2, $"conditions: {graph["conditions"]}");
    var packages = graph["packages"]!.AsArray();
    Must(packages.Count(item => (string?)item!["id"] == "Microsoft.Extensions.Logging") == 2, "two conditional rows");
    Must((string?)packages.Single(item => (string?)item!["id"] == "SomePackage")!["note"] == "Pinned until downstream package catches up", "leading note");
    Must((string?)packages.Single(item => (string?)item!["id"] == "Newtonsoft.Json")!["note"] == "Trailing note", "trailing note documents the last declaration");
    Must(packages.Single(item => (string?)item!["id"] == "Microsoft.Extensions.Logging" && (string?)item["version"] == "10.0.0")!["note"] is null, "a comment between declarations belongs to the next one");
    var filtered = Ok(await ToolAsync(["graph", repo, "--package", "microsoft.extensions.logging"], token));
    Must((int)filtered["packageCount"]! == 2 && (int)filtered["groupCount"]! == 2, $"filter: {filtered}");
    var none = Ok(await ToolAsync(["graph", Repo(new() { ["README.md"] = "none" })], token));
    Must(none["found"]!.GetValue<bool>() == false, $"no file: {none}");
});

// ---- audit (former test-dependency-audit.ps1 and test-tfm-band.ps1) -------------------------------------------------

Case("audit keeps bands, notes, majors and unresolved rows", async token =>
{
    var feed = Feed(new()
    {
        ["microsoft.extensions.logging"] = ["9.0.0", "9.0.1", "10.0.0", "11.0.0-preview.1"],
        ["newtonsoft.json"] = ["12.0.0", "13.0.0", "13.0.1", "13.0.2", "13.0.3"],
        ["asp.versioning.http"] = ["8.0.0", "8.1.0", "8.1.1", "9.0.0"],
        ["somepackage"] = ["1.0.0", "1.0.1"],
    });
    var repo = Repo(new()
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
    var audit = Ok(await ToolAsync(["audit", "-RepoRoot", repo, "-Source", feed, "-AsJson"], token));
    Must((string?)audit["management"] == "central", "central management");
    Must((string?)Row(audit, "Microsoft.Extensions.Logging")["action"] == "auto" && (string?)Row(audit, "Microsoft.Extensions.Logging")["candidate"] == "9.0.1", "net9 band");
    Must((string?)Row(audit, "Asp.Versioning.Http")["action"] == "approval" && (string?)Row(audit, "Asp.Versioning.Http")["candidate"] == "9.0.0", "major");
    var note = Row(audit, "SomePackage");
    Must((string?)note["note"] == "Broken until downstream package catches up" && (string?)note["action"] == "auto"
        && ((string?)note["reason"])!.EndsWith(" - READ THE NOTE before applying"), $"note row: {note}");
    var missing = Row(audit, "Unresolvable.Pkg");
    Must((string?)missing["action"] == "unresolved" && ((string?)missing["reason"])!.StartsWith("not resolvable: "), $"unresolved: {missing}");
    var summary = audit["summary"]!;
    Must((int)summary["declared"]! == 5 && (int)audit["declared"]! == 5, $"declared: {summary}");
    Must((int)summary["current"]! + (int)summary["auto"]! + (int)summary["approval"]! + (int)summary["unresolved"]! == 5, $"summary arithmetic: {summary}");
});

Case("audit holds each declaration in its .NET band", async token =>
{
    var feed = Feed(new()
    {
        ["microsoft.extensions.logging"] = ["9.0.0", "9.0.5", "10.0.0", "10.0.2", "11.0.0-preview.1"],
        ["microsoft.entityframeworkcore"] = ["10.0.0", "10.0.7", "11.0.0-preview.1"],
        ["asp.versioning.http"] = ["8.0.0", "8.1.0", "8.1.1", "9.0.0"],
    });
    var repo = Repo(new()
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
    var audit = Ok(await ToolAsync(["audit", repo, "--source", feed], token));
    var rows = audit["rows"]!.AsArray();
    var net9 = rows.Single(row => (string?)row!["id"] == "Microsoft.Extensions.Logging" && ((string?)row["condition"])!.Contains("net9"))!;
    Must((string?)net9["candidate"] == "9.0.5" && (int?)net9["band"] == 9 && (string?)net9["action"] == "current" && net9["heldByBand"]!.GetValue<bool>()
        && (string?)net9["reason"] == "newest within the net9 band; 10.0.2 exists outside it", $"net9: {net9}");
    var net10 = rows.Single(row => (string?)row!["id"] == "Microsoft.Extensions.Logging" && ((string?)row["condition"])!.Contains("net10"))!;
    Must((string?)net10["candidate"] == "10.0.2" && (int?)net10["band"] == 10 && (string?)net10["reason"] == "patch step", $"net10: {net10}");
    var asp = Row(audit, "Asp.Versioning.Http");
    Must(asp["band"] is null && (string?)asp["candidate"] == "9.0.0", $"a major that differs from the band infers no band: {asp}");
    var ef = Row(audit, "Microsoft.EntityFrameworkCore");
    Must((int?)ef["band"] == 10 && (string?)ef["candidate"] == "10.0.7" && (string?)ef["reason"] == "patch step", $"combined condition: {ef}");
});

Case("audit marks non-literal and missing versions and filters current rows", async token =>
{
    var feed = Feed(new() { ["fresh.pkg"] = ["1.0.0"], ["stale.pkg"] = ["1.0.0", "1.0.1"] });
    var repo = Repo(new()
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
    var audit = Ok(await ToolAsync(["audit", repo, "--source", feed], token));
    Must((int)audit["declared"]! == 6, $"central rows plus the one project override: {audit["summary"]}");
    Must(((string?)Row(audit, "Floating.Pkg")["reason"])!.StartsWith("non-literal version expression '1.*'"), "floating version");
    Must(((string?)Row(audit, "Property.Pkg")["reason"])!.StartsWith("non-literal version expression '$(PropertyVersion)'"), "property version");
    Must((string?)Row(audit, "Bare.Pkg")["reason"] == "declaration has no explicit version" && (string?)Row(audit, "Bare.Pkg")["action"] == "unresolved", "missing version");
    var overrides = audit["rows"]!.AsArray().Where(row => ((string?)row!["sourceFile"])!.EndsWith("App.csproj")).ToList();
    Must(overrides.Count == 1 && (string?)overrides[0]!["candidate"] == "1.0.1", $"VersionOverride row: {string.Join(", ", overrides)}");
    var outdated = Ok(await ToolAsync(["audit", repo, "--source", feed, "--outdated-only"], token));
    Must(outdated["rows"]!.AsArray().All(row => (string?)row!["action"] != "current") && (int)outdated["summary"]!["declared"]! == 6, $"outdated only: {outdated["summary"]}");
    var single = Ok(await ToolAsync(["audit", repo, "--source", feed, "--package", "stale.pkg"], token));
    Must((int)single["declared"]! == 2, $"package filter: {single["summary"]}");
});

Case("audit of project references when central management is off", async token =>
{
    var feed = Feed(new() { ["newtonsoft.json"] = ["13.0.3", "13.0.4"] });
    var repo = Repo(new()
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
    var audit = Ok(await ToolAsync(["audit", repo, "--source", feed], token));
    Must((string?)audit["management"] == "project" && (int)audit["declared"]! == 1 && (string?)Row(audit, "Newtonsoft.Json")["candidate"] == "13.0.4", $"project mode: {audit}");
    var empty = Ok(await ToolAsync(["audit", Repo(new() { ["README.md"] = "none" }), "--source", feed], token));
    Must(empty["found"]!.GetValue<bool>() == false && (int)empty["declared"]! == 0 && empty["rows"]!.AsArray().Count == 0, $"nothing declared: {empty}");
});

Case("audit merges feeds in source order and reports every failed feed", async token =>
{
    var first = Feed(new() { ["shared.pkg"] = ["1.0.0", "1.0.1"] });
    var second = Feed(new() { ["shared.pkg"] = ["1.0.2"], ["only.second"] = ["2.0.0", "2.0.1"] });
    var repo = Repo(new()
    {
        ["Directory.Packages.props"] = Central("""
            <PackageVersion Include="Shared.Pkg" Version="1.0.0" />
            <PackageVersion Include="Only.Second" Version="2.0.0" />
            <PackageVersion Include="Nowhere.Pkg" Version="1.0.0" />
            """),
    });
    var audit = Ok(await ToolAsync(["audit", repo, "--source", first, "--source", second], token));
    Must((string?)Row(audit, "Shared.Pkg")["candidate"] == "1.0.2", $"merged: {Row(audit, "Shared.Pkg")}");
    Must((string?)Row(audit, "Only.Second")["candidate"] == "2.0.1", "a package only the second feed has");
    var reason = (string?)Row(audit, "Nowhere.Pkg")["reason"];
    Must(reason!.Contains(first) && reason.Contains(second) && reason.Contains(" | "), $"both feed errors: {reason}");
    var joined = Ok(await ToolAsync(["audit", repo, "--source", first + ";" + second], token));
    Must((string?)Row(joined, "Shared.Pkg")["candidate"] == "1.0.2", "a semicolon-separated source list");
});

// ---- HTTP feeds --------------------------------------------------------------------------------------------------

Case("http feeds read flat containers and service indexes", async token =>
{
    await using var server = new FeedServer();
    server.Package("newtonsoft.json", "13.0.3", "13.0.4");
    server.Routes["/v3/index.json"] = (200, $$"""{"version":"3.0.0","resources":[{"@id":"{{server.Url}}/flat/","@type":"PackageBaseAddress/3.0.0"}]}""", 0);
    var repo = Repo(new() { ["Directory.Packages.props"] = Central("""<PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />""") });
    var flat = Ok(await ToolAsync(["audit", repo, "--source", server.Url + "/flat"], token));
    Must((string?)Row(flat, "Newtonsoft.Json")["candidate"] == "13.0.4", $"flat container: {Row(flat, "Newtonsoft.Json")}");
    var index = Ok(await ToolAsync(["resolve", "Newtonsoft.Json", "--source", server.Url + "/v3/index.json"], token));
    Must((string?)index["latest"] == "13.0.4" && ((string?)index["source"])!.Contains("(flat-container " + server.Url + "/flat/)"), $"service index: {index}");
    Must(server.Requests.Count(request => request == "/flat/newtonsoft.json/index.json") == 2, $"requests: {string.Join(", ", server.Requests)}");
});

Case("http errors and timeouts leave rows unresolved", async token =>
{
    await using var server = new FeedServer();
    server.Package("good.pkg", "1.0.0", "1.0.1");
    server.Routes["/flat/broken.pkg/index.json"] = (500, "boom", 0);
    server.Routes["/flat/slow.pkg/index.json"] = (200, """{"versions":["1.0.0","1.0.1"]}""", 5000);
    server.Routes["/bad/index.json"] = (200, """{"resources":[]}""", 0);
    var repo = Repo(new()
    {
        ["Directory.Packages.props"] = Central("""
            <PackageVersion Include="Good.Pkg" Version="1.0.0" />
            <PackageVersion Include="Broken.Pkg" Version="1.0.0" />
            <PackageVersion Include="Slow.Pkg" Version="1.0.0" />
            <PackageVersion Include="Missing.Pkg" Version="1.0.0" />
            """),
    });
    var clock = Stopwatch.StartNew();
    var audit = Ok(await ToolAsync(["audit", repo, "--source", server.Url + "/flat", "--timeout-seconds", "1"], token));
    Must(clock.Elapsed < TimeSpan.FromSeconds(4.5), $"the one-second read timeout took {clock.Elapsed.TotalSeconds:0.0}s");
    Must((string?)Row(audit, "Good.Pkg")["candidate"] == "1.0.1", "a good package still resolves");
    Must(((string?)Row(audit, "Broken.Pkg")["reason"])!.Contains("500"), $"HTTP 500: {Row(audit, "Broken.Pkg")}");
    Must(((string?)Row(audit, "Missing.Pkg")["reason"])!.Contains("404"), $"HTTP 404: {Row(audit, "Missing.Pkg")}");
    Must(((string?)Row(audit, "Slow.Pkg")["reason"])!.Contains("Timeout of 1 seconds"), $"timeout: {Row(audit, "Slow.Pkg")}");
    var index = Ok(await ToolAsync(["resolve", "Good.Pkg", "--source", server.Url + "/bad/index.json"], token));
    Must(((string?)index["error"])!.Contains("service-index lookup failed") && ((string?)index["error"])!.Contains("PackageBaseAddress"), $"bad service index: {index}");
});

Case("parallel feed reads stay within the limit and give the same result", async token =>
{
    await using var server = new FeedServer(delayMilliseconds: 150);
    var lines = new StringBuilder();
    for (var index = 0; index < 16; index++)
    {
        server.Package($"pkg{index}", "1.0.0", "1.0.1");
        lines.AppendLine($"""<PackageVersion Include="Pkg{index}" Version="1.0.0" />""");
        lines.AppendLine($"""<PackageVersion Include="PKG{index}" Version="1.0.0" Condition="'$(X)' == 'y'" />""");
    }
    var repo = Repo(new() { ["Directory.Packages.props"] = Central(lines.ToString()) });
    var one = await ToolAsync(["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "1"], token);
    Must(server.Requests.Count == 16, $"each distinct package is read once: {server.Requests.Count} reads");
    var oneMaximum = server.TakeMaximum();
    var four = await ToolAsync(["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "4"], token);
    var fourMaximum = server.TakeMaximum();
    Must(oneMaximum == 1 && fourMaximum is > 1 and <= 4, $"at once: {oneMaximum} with 1, {fourMaximum} with 4");
    Must(Ok(one).ToJsonString() == Ok(four).ToJsonString(), "the result does not depend on the read order");
    Must(Ok(four)["rows"]!.AsArray().Count == 32 && (int)Ok(four)["summary"]!["auto"]! == 32, $"rows: {Ok(four)["summary"]}");
});

// ---- apply (former test-apply-updates.ps1 and test-project-package-refs.ps1) ---------------------------------------

Case("apply central updates keeps comments, CRLF and other files", async token =>
{
    var repo = Repo(new()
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
    var result = Ok(await ToolAsync(["apply", repo, "--updates", """[{"id":"Newtonsoft.Json","condition":null,"from":"13.0.3","to":"13.0.4"},{"id":"Asp.Versioning.Http","condition":null,"from":"8.1.0","to":"8.1.1"}]"""], token));
    Must((string?)result["mode"] == "central" && Outcomes(result).SequenceEqual(["applied", "applied"]), $"applied: {result}");
    var after = File.ReadAllText(props);
    Must(after == before.Replace("\"13.0.3\"", "\"13.0.4\"").Replace("\"8.1.0\"", "\"8.1.1\""), $"only the two versions changed:\n{after}");
    Must(File.ReadAllText(Path.Combine(repo, "README.txt")) == "do not touch", "unrelated file");
    var conflict = Ok(await ToolAsync(["apply", repo, "--updates", """[{"id":"Newtonsoft.Json","condition":null,"from":"13.0.3","to":"13.0.5"}]"""], token));
    Must(Outcomes(conflict).SequenceEqual(["conflict"]) && File.ReadAllText(props) == after, $"stale from is a conflict: {conflict}");
    var unknown = Ok(await ToolAsync(["apply", repo, "--updates", """{"id":"Nope","from":"1.0.0","to":"1.0.1"}"""], token));
    Must(Outcomes(unknown).SequenceEqual(["not-found"]), $"unknown package: {unknown}");
});

Case("apply project references in project mode", async token =>
{
    var repo = Repo(new()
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
    var result = Ok(await ToolAsync(["apply", "-RepoRoot", repo, "-Updates", """[{"id":"Newtonsoft.Json","condition":null,"from":"13.0.3","to":"13.0.4"},{"id":"Asp.Versioning.Http","condition":null,"from":"8.1.0","to":"8.1.1"}]"""], token));
    Must((string?)result["mode"] == "project" && Outcomes(result).SequenceEqual(["applied", "applied", "applied"]), $"every matching project is updated: {result}");
    var app = File.ReadAllText(Path.Combine(repo, "src", "App", "App.csproj"));
    Must(app.Contains("""Newtonsoft.Json" Version="13.0.4""") && app.Contains("""Asp.Versioning.Http" Version="8.1.1"""), app);
    Must(File.ReadAllText(Path.Combine(repo, "src", "Lib", "Lib.csproj")).Contains("""Version="13.0.4"""), "second project");
    var targeted = Ok(await ToolAsync(["apply", repo, "--updates", $$"""[{"id":"Newtonsoft.Json","from":"13.0.4","to":"13.0.5","sourceFile":"{{Path.Combine("src", "Lib", "Lib.csproj").Replace("\\", "\\\\")}}"}]"""], token));
    Must(Outcomes(targeted).SequenceEqual(["applied"]) && File.ReadAllText(Path.Combine(repo, "src", "App", "App.csproj")).Contains("13.0.4"), $"sourceFile narrows the edit: {targeted}");
    var stale = Ok(await ToolAsync(["apply", repo, "--updates", """[{"id":"Newtonsoft.Json","from":"1.0.0","to":"2.0.0"}]"""], token));
    Must(Outcomes(stale).SequenceEqual(["conflict", "conflict"]), $"one conflict per file: {stale}");
});

Case("apply keeps encodings and edits element versions and conditions", async token =>
{
    var repo = Repo(new()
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
    var dry = Ok(await ToolAsync(["apply", repo, "--updates-file", file, "--dry-run"], token));
    Must(Outcomes(dry).All(outcome => outcome == "dry-run") && Outcomes(dry).Count == 5, $"dry run: {dry}");
    var result = Ok(await ToolAsync(["apply", repo, "--updates-file", file], token));
    Must(Outcomes(result).All(outcome => outcome == "applied"), $"applied: {result}");
    var bytes = File.ReadAllBytes(props);
    Must(bytes is [0xEF, 0xBB, 0xBF, ..], "UTF-8 byte order mark kept");
    var text = File.ReadAllText(props);
    Must(text.Contains("""Include="Logging" Version="9.0.1""") && text.Contains("""Include="Logging" Version="10.0.0""") && text.Contains("""Version="1.0.1" />""")
        && text.Contains("<Version>2.1.0</Version>") && text.Contains("&apos;net9&apos;"), text);
    Must(File.ReadAllBytes(project) is [0xFF, 0xFE, ..] && File.ReadAllText(project).Contains("""VersionOverride="1.2.0"""), "UTF-16 project edited in place");
});

Case("apply finds duplicates in two central files", async token =>
{
    var repo = Repo(new()
    {
        ["Directory.Packages.props"] = Central("""<PackageVersion Include="Shared" Version="1.0.0" />"""),
        ["nested/Directory.Packages.props"] = Central("""<PackageVersion Include="Shared" Version="1.0.0" />"""),
    });
    var result = Ok(await ToolAsync(["apply", repo, "--updates", """[{"id":"Shared","from":"1.0.0","to":"1.0.1"}]"""], token));
    Must(Outcomes(result).SequenceEqual(["conflict", "conflict"]), $"ambiguous update: {result}");
    var nested = Path.Combine("nested", "Directory.Packages.props");
    var targeted = Ok(await ToolAsync(["apply", repo, "--updates", $$"""[{"id":"Shared","from":"1.0.0","to":"1.0.1","sourceFile":"{{nested.Replace("\\", "\\\\")}}"}]"""], token));
    Must(Outcomes(targeted).SequenceEqual(["applied"]) && File.ReadAllText(Path.Combine(repo, nested)).Contains("1.0.1")
        && File.ReadAllText(Path.Combine(repo, "Directory.Packages.props")).Contains("1.0.0"), $"targeted: {targeted}");
});

Case("apply rejects missing, doubled and malformed update lists", async token =>
{
    var repo = Repo(new() { ["Directory.Packages.props"] = Central("""<PackageVersion Include="A" Version="1.0.0" />""") });
    var none = await ToolAsync(["apply", repo], token);
    Must(none.Code == 2 && none.Error.Contains("One of --updates or --updates-file is required."), $"none: {none.Code} {none.Error}");
    var both = await ToolAsync(["apply", repo, "--updates", "[]", "--updates-file", "x.json"], token);
    Must(both.Code == 2 && both.Error.Contains("not both"), $"both: {both.Code} {both.Error}");
    var bad = await ToolAsync(["apply", repo, "--updates", """[{"id":"A","to":"1.0.1"}]"""], token);
    Must(bad.Code == 1 && bad.Error.Contains("Update 1 has no 'from'"), $"missing from: {bad.Code} {bad.Error}");
    var broken = await ToolAsync(["apply", repo, "--updates", "[{"], token);
    Must(broken.Code == 1 && broken.Output.Length == 0, $"broken JSON: {broken.Code} {broken.Error}");
});

// ---- update (former test-update-nuget-packages.ps1) -----------------------------------------------------------------

Case("update applies safe steps and holds notes and majors", async token =>
{
    var feed = Feed(new() { ["safe.package"] = ["1.0.0", "1.0.1"], ["note.package"] = ["1.0.0", "1.0.1"], ["major.package"] = ["1.0.0", "2.0.0"] });
    var repo = Repo(new()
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
    var preview = Ok(await ToolAsync(["update", repo, "--yolo", "--source", feed, "--dry-run"], token));
    Must(preview["updates"]!.AsArray().Count == 1 && Outcomes(preview["apply"]!).SequenceEqual(["dry-run"]), $"preview: {preview["apply"]}");
    Must((int)preview["appliedCount"]! == 0 && preview["applyComplete"]!.GetValue<bool>() == false && preview["dryRun"]!.GetValue<bool>(), "a dry run is not complete");
    Must(File.ReadAllText(props) == original, "the dry run wrote nothing");

    var result = Ok(await ToolAsync(["update", repo, "-Yolo", "-Source", feed, "-AsJson"], token));
    Must((string?)result["mode"] == "yolo" && (int)result["appliedCount"]! == 1 && result["applyComplete"]!.GetValue<bool>(), $"yolo: {result["apply"]}");
    Must(result["heldMajors"]!.AsArray().Count == 1 && result["noteHeld"]!.AsArray().Count == 1 && result["unresolved"]!.AsArray().Count == 0, "held rows");
    var text = File.ReadAllText(props);
    Must(text.Contains("""Safe.Package" Version="1.0.1""") && text.Contains("""Note.Package" Version="1.0.0""") && text.Contains("""Major.Package" Version="1.0.0"""), text);

    var again = Ok(await ToolAsync(["update", repo, "--apply-auto", "--source", feed, "--dry-run"], token));
    Must((string?)again["mode"] == "apply-auto" && (int)again["appliedCount"]! == 0 && again["applyComplete"]!.GetValue<bool>(), $"nothing left: {again["apply"]}");
    Must(again["apply"]!["skipped"]!.GetValue<bool>() && (string?)again["apply"]!["reason"] == "no note-bearing auto candidates were applied automatically", $"skip reason: {again["apply"]}");

    var mode = await ToolAsync(["update", repo, "--source", feed], token);
    Must(mode.Code == 2 && mode.Error.Contains("Specify --yolo"), $"no mode: {mode.Code} {mode.Error}");
});

// ---- target frameworks (former test-target-frameworks.ps1) ---------------------------------------------------------

Case("target frameworks follow imports in MSBuild order", async token =>
{
    var repo = Repo(new()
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
    var result = Ok(await ToolAsync(["target-frameworks", repo], token));
    foreach (var (path, expected) in new[] { ("a/A.csproj", "net9.0,netstandard2.0"), ("b/B.csproj", "net10.0"), ("c/C.csproj", ""), ("d/D.csproj", "net6.0"), ("e/E.csproj", "net5.0") })
    {
        var project = result["projects"]!.AsArray().SingleOrDefault(item => ((string?)item!["path"])!.Replace('\\', '/') == path);
        Must(project is not null && string.Join(',', Strings(project["targetFrameworks"])) == expected, $"{path}: {project}");
    }
    Must(result["projects"]!.AsArray().Count == 5, "obj folders are skipped");
    Must(Strings(result["unresolvedTokens"]).SequenceEqual(["$(PrivateFramework)"]), $"unresolved: {result["unresolvedTokens"]}");
    Must(Strings(result["targetFrameworks"]).SequenceEqual(["net10.0", "net5.0", "net6.0", "net9.0", "netstandard2.0"]), $"all: {result["targetFrameworks"]}");
    var a = result["declaredIn"]!.AsArray().Single(item => ((string?)item!["path"])!.Replace('\\', '/') == "a/A.csproj")!;
    Must((string?)a["scope"] == "Project" && (string?)a["rawValue"] == "$(Framework);$(ExtraFramework)" && (string?)a["property"] == "TargetFrameworks", $"declaration: {a}");

    // The eval fixture of the same layout gives the answer its eval expects.
    var fixture = Path.Combine(repositoryRoot, "skills", "dotnet-nuget-update", "evals", "files", "scoped-frameworks");
    Must(Directory.Exists(fixture), $"eval fixture missing: {fixture}");
    var scoped = Ok(await ToolAsync(["target-frameworks", fixture], token));
    Must(Strings(scoped["targetFrameworks"]).SequenceEqual(["net10.0", "net9.0"]) && Strings(scoped["unresolvedTokens"]).SequenceEqual(["$(PrivateFramework)"]), $"eval fixture: {scoped}");
});

// ---- sources ------------------------------------------------------------------------------------------------------

Case("sources lists feeds and never prints secrets", async token =>
{
    var repo = Repo(new()
    {
        ["NuGet.Config"] = """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
                <add key="Private" value="https://example.invalid/v3/index.json" />
              </packageSources>
              <packageSourceCredentials>
                <Private>
                  <add key="Username" value="builder" />
                  <add key="ClearTextPassword" value="TopSecretValue" />
                </Private>
              </packageSourceCredentials>
            </configuration>
            """,
    });
    var run = await ToolAsync(["sources", repo], token);
    var result = Ok(run);
    Must(!run.Output.Contains("TopSecretValue") && !run.Error.Contains("TopSecretValue"), "the password stays out of the output");
    var sources = result["sources"]!.AsArray();
    Must(sources.Count == 2 && (string?)sources[0]!["protocolVersion"] == "3" && sources[0]!["hasCredentials"]!.GetValue<bool>() == false, $"sources: {sources}");
    Must((string?)sources[1]!["username"] == "builder" && sources[1]!["hasCredentials"]!.GetValue<bool>(), $"credentials: {sources[1]}");

    var home = Repo(new() { ["placeholder.txt"] = "" });
    var fallback = Ok(await ToolAsync(["sources"], token, new() { ["HOME"] = home, ["USERPROFILE"] = home, ["APPDATA"] = home }));
    Must(fallback["configPath"] is null && (string?)fallback["sources"]![0]!["value"] == "https://api.nuget.org/v3/index.json", $"default: {fallback}");
});

// ---- progress and usage -----------------------------------------------------------------------------------------

Case("progress goes to stderr and stdout stays pure JSON", async token =>
{
    // The feed holds every answer until the tool itself records a heartbeat a full interval after its last line, so
    // each run below has a genuine silent stretch: a heartbeat line is then required, or required to be absent.
    await using var server = new FeedServer(gated: true);
    server.Package("slow.one", "1.0.0", "1.0.1");
    server.Package("slow.two", "1.0.0", "1.0.1");
    var repo = Repo(new() { ["Directory.Packages.props"] = Central("""<PackageVersion Include="Slow.One" Version="1.0.0" /><PackageVersion Include="Slow.Two" Version="1.0.0" />""") });
    var progressFile = Path.Combine(repo, "..", Path.GetFileName(repo) + "-progress.json");
    var run = await HeldUntilSilentAsync(server, progressFile, ["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "1", "--heartbeat-seconds", "1", "--progress-file", progressFile], token);
    _ = Ok(run);
    foreach (var marker in new[] { "[START]", "[PROGRESS]", "[HEARTBEAT]", "[COMPLETE]", "feed reads: 2/2 done, 0 failed", "progressFile=" })
    {
        Must(run.Error.Contains(marker), $"stderr lacks {marker}: {run.Error}");
    }
    Must(!run.Error.Contains('\u001b'), "no terminal escape sequences");
    var progress = JsonNode.Parse(File.ReadAllText(progressFile))!;
    Must((string?)progress["state"] == "succeeded" && (string?)progress["schema"] == "codebeltnet/agentic/progress/1" && (int)progress["counts"]!["completed"]! == 2, $"progress file: {progress}");

    var quietProgress = Path.Combine(repo, "..", Path.GetFileName(repo) + "-quiet-progress.json");
    var quiet = await HeldUntilSilentAsync(server, quietProgress, ["audit", repo, "--source", server.Url + "/flat", "--heartbeat-seconds", "1", "--quiet", "--progress-file", quietProgress], token);
    Must(quiet.Code == 0 && !quiet.Error.Contains("[START]") && !quiet.Error.Contains("[PROGRESS]") && !quiet.Error.Contains("[HEARTBEAT]") && quiet.Error.Contains("[COMPLETE]"), $"quiet: {quiet.Error}");
    var silentProgress = Path.Combine(repo, "..", Path.GetFileName(repo) + "-silent-progress.json");
    var silent = await HeldUntilSilentAsync(server, silentProgress, ["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "1", "--heartbeat-seconds", "1", "--no-heartbeat", "--progress-file", silentProgress], token);
    Must(silent.Code == 0 && !silent.Error.Contains("[HEARTBEAT]") && silent.Output == quiet.Output, $"no heartbeat: {silent.Error}");
});

Case("progress file rejects overlaps with inputs and repository source files", async token =>
{
    var originalCentral = Central("""<PackageVersion Include="Example.Pkg" Version="1.0.0" />""");
    var originalProject = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Example.Pkg" /></ItemGroup></Project>""";
    var repo = Repo(new()
    {
        ["Directory.Packages.props"] = originalCentral,
        ["src/App/App.csproj"] = originalProject,
    });
    var updatesPath = Path.Combine(repo, "..", Path.GetFileName(repo) + "-updates.json");
    var originalUpdates = """[{"id":"Example.Pkg","from":"1.0.0","to":"1.1.0"}]""";
    File.WriteAllText(updatesPath, originalUpdates);
    var localFeed = Path.Combine(repo, "..", Path.GetFileName(repo) + "-feed");
    Directory.CreateDirectory(Path.Combine(localFeed, "example.pkg"));
    var feedIndex = Path.Combine(localFeed, "example.pkg", "index.json");
    var originalFeed = """{"versions":["1.0.0","1.1.0"]}""";
    File.WriteAllText(feedIndex, originalFeed);
    var foreignFile = Path.Combine(repo, "..", Path.GetFileName(repo) + "-foreign.json");
    File.WriteAllText(foreignFile, """{"mine":true}""");

    var applyOverlap = await ToolAsync(["apply", repo, "--updates-file", updatesPath, "--progress-file", updatesPath], token);
    Must(applyOverlap.Code == 2 && applyOverlap.Output.Length == 0 && applyOverlap.Error.Contains("overlaps"), $"apply overlap: {applyOverlap.Code} {applyOverlap.Error}");
    Must(File.ReadAllText(updatesPath) == originalUpdates, "updates file was overwritten");

    var propsPath = Path.Combine(repo, "Directory.Packages.props");
    var propsOverlap = await ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", propsPath], token);
    Must(propsOverlap.Code == 2 && propsOverlap.Output.Length == 0 && propsOverlap.Error.Contains("overlaps"), $"props overlap: {propsOverlap.Code} {propsOverlap.Error}");
    Must(File.ReadAllText(propsPath) == originalCentral, "Directory.Packages.props was overwritten");

    var csprojPath = Path.Combine(repo, "src", "App", "App.csproj");
    var csprojOverlap = await ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", csprojPath], token);
    Must(csprojOverlap.Code == 2 && csprojOverlap.Output.Length == 0 && csprojOverlap.Error.Contains("overlaps"), $"csproj overlap: {csprojOverlap.Code} {csprojOverlap.Error}");
    Must(File.ReadAllText(csprojPath) == originalProject, "App.csproj was overwritten");

    var feedOverlap = await ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", feedIndex], token);
    Must(feedOverlap.Code == 2 && feedOverlap.Output.Length == 0 && feedOverlap.Error.Contains("overlaps"), $"feed overlap: {feedOverlap.Code} {feedOverlap.Error}");
    Must(File.ReadAllText(feedIndex) == originalFeed, "local feed file was overwritten");

    var foreignOverlap = await ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", foreignFile], token);
    Must(foreignOverlap.Code == 2 && foreignOverlap.Output.Length == 0 && foreignOverlap.Error.Contains("not a progress snapshot"), $"foreign overlap: {foreignOverlap.Code} {foreignOverlap.Error}");
    Must(File.ReadAllText(foreignFile) == """{"mine":true}""", "foreign file was overwritten");
});

Case("failures and usage errors have clear exit codes", async token =>
{
    var missing = await ToolAsync(["graph", Path.Combine(root, "no-such-folder")], token);
    Must(missing.Code == 1 && missing.Output.Length == 0 && missing.Error.Contains("[FAILED]") && missing.Error.Contains("does not exist"), $"missing root: {missing.Code} {missing.Error}");
    foreach (var arguments in new[] { new[] { "nonsense" }, ["graph", ".", "--bogus"], ["audit", ".", "--max-parallel", "0"], ["audit", ".", "--timeout-seconds", "301"],
        ["compare", "1.0.0"], ["graph", "--package"], ["graph", ".", "--package", "a", "--package", "b"] })
    {
        var run = await ToolAsync(arguments, token);
        Must(run.Code == 2 && run.Output.Length == 0 && run.Error.Contains("nuget-update audit <repo-root>"), $"{string.Join(' ', arguments)}: exit {run.Code} {run.Error}");
    }
    var help = await ToolAsync(["--help"], token);
    Must(help.Code == 0 && help.Error.Contains("nuget-update update <repo-root>"), $"help: {help.Code}");
});

// ---- runner -------------------------------------------------------------------------------------------------------

Directory.CreateDirectory(root);
try
{
    var results = new string?[cases.Count];
    Console.Error.WriteLine($"[START] +0.00s dotnet-nuget-update tests ({cases.Count} cases)");
    var selected = Enumerable.Range(0, cases.Count).Where(index => args.Length == 1 || args.Skip(1).Any(filter => cases[index].Name.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
    var done = 0;
    using var heartbeat = new Timer(_ => Console.Error.WriteLine(FormattableString.Invariant($"[HEARTBEAT] +{watch.Elapsed.TotalSeconds:F2}s {Volatile.Read(ref done)}/{selected.Length} cases finished")),
        null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    await Parallel.ForEachAsync(selected, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8), CancellationToken = stop.Token }, async (index, token) =>
    {
        var clock = Stopwatch.StartNew();
        try
        {
            await cases[index].Body(token);
            results[index] = FormattableString.Invariant($"PASS {cases[index].Name} ({clock.Elapsed.TotalSeconds:F1}s)");
        }
        catch (Exception exception)
        {
            results[index] = $"FAIL {cases[index].Name}: {exception.Message}";
        }
        Console.Error.WriteLine(FormattableString.Invariant($"[PROGRESS] +{watch.Elapsed.TotalSeconds:F2}s {Interlocked.Increment(ref done)}/{selected.Length} {results[index]}"));
    });

    var failed = selected.Where(index => results[index]?.StartsWith("PASS ", StringComparison.Ordinal) != true).ToArray();
    Console.Error.WriteLine(FormattableString.Invariant($"[{(failed.Length == 0 ? "COMPLETE" : "FAILED")}] +{watch.Elapsed.TotalSeconds:F2}s {selected.Length - failed.Length}/{selected.Length} cases, {runs} tool runs"));
    foreach (var index in failed) Console.WriteLine(results[index] ?? $"FAIL {cases[index].Name}: did not run");
    if (failed.Length == 0) Console.WriteLine($"PASS dotnet-nuget-update deterministic tests ({selected.Length} cases)");
    return failed.Length == 0 ? 0 : 1;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

// ---- helpers ------------------------------------------------------------------------------------------------------

async Task<Run> ToolAsync(string[] arguments, CancellationToken token, Dictionary<string, string>? environment = null)
{
    Interlocked.Increment(ref runs);
    var startInfo = Git.CreateStartInfo(dotnet, root, [app, .. arguments]);
    startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
    foreach (var (key, value) in environment ?? []) startInfo.Environment[key] = value;
    var result = await Git.RunProcessAsync(startInfo, token);
    return new Run(result.Code, result.Output, result.Error);
}

/// <summary>
/// Runs the tool while <paramref name="server"/> holds every feed answer, and releases them only once the tool's own
/// progress file shows a heartbeat at least one second (the 1 s interval, above the tool's 0.9 x interval line
/// threshold) after the first snapshot in which feed reading had begun. Nothing else prints while reads are held, so a
/// heartbeat line is due by then unless --quiet or --no-heartbeat suppresses it. The wait is bounded.
/// </summary>
async Task<Run> HeldUntilSilentAsync(FeedServer server, string progressFile, string[] arguments, CancellationToken token)
{
    server.Hold();
    var tool = ToolAsync(arguments, token);
    try
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        DateTime? readingSince = null;
        while (true)
        {
            if (tool.IsCompleted) throw new Failure($"the tool finished while its feed reads were held: {(await tool).Error}");
            if (TryReadJson(progressFile) is { } snapshot && (int?)snapshot["counts"]?["total"] > 0)
            {
                var updated = DateTime.Parse((string)snapshot["updatedUtc"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
                readingSince ??= updated;
                if ((string?)snapshot["lastEvent"] == "heartbeat" && updated - readingSince >= TimeSpan.FromSeconds(1)) break;
            }

            try
            {
                await Task.Delay(25, deadline.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new Failure($"no silent heartbeat interval was recorded in {progressFile} within 60 s");
            }
        }
    }
    finally
    {
        server.Release();
    }

    return await tool;
}

static JsonNode? TryReadJson(string path)
{
    try
    {
        return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
    {
        // The tool replaces the file atomically; a read that races the rename simply tries again.
        return null;
    }
}

/// <summary>A new folder holding the given files, relative path to content.</summary>
string Repo(Dictionary<string, string> files)
{
    var directory = Path.Combine(root, "repo-" + Interlocked.Increment(ref folders));
    foreach (var (relative, content) in files)
    {
        var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
    Directory.CreateDirectory(directory);
    return directory;
}

/// <summary>A local folder feed: &lt;feed&gt;/&lt;lowercase id&gt;/index.json.</summary>
string Feed(Dictionary<string, string[]> packages) =>
    Repo(packages.ToDictionary(package => $"{package.Key}/index.json", package => new JsonObject { ["versions"] = Json.Strings(package.Value) }.ToJsonString()));

static string Central(string items) => CentralHeader + "\n  <ItemGroup>\n" + string.Join('\n', items.Split('\n').Select(line => "    " + line.Trim())) + "\n  </ItemGroup>\n</Project>\n";

static JsonObject Update(string id, string? condition, string from, string to, string? sourceFile = null)
{
    var update = new JsonObject { ["id"] = id, ["condition"] = condition, ["from"] = from, ["to"] = to };
    if (sourceFile is not null) update["sourceFile"] = sourceFile;
    return update;
}

static JsonObject Ok(Run run)
{
    Must(run.Code == 0, $"exit {run.Code}: {run.Error}");
    Must(run.Error.Contains("[COMPLETE]"), $"no [COMPLETE] line: {run.Error}");
    try
    {
        return JsonNode.Parse(run.Output)!.AsObject();
    }
    catch (JsonException exception)
    {
        throw new Failure($"stdout is not one JSON object ({exception.Message}): {run.Output}");
    }
}

static JsonNode Row(JsonNode audit, string id) =>
    audit["rows"]!.AsArray().SingleOrDefault(row => (string?)row!["id"] == id) ?? throw new Failure($"no single row for {id}: {audit["rows"]}");

static List<string> Outcomes(JsonNode result) => [.. result["results"]!.AsArray().Select(item => (string)item!["outcome"]!)];

static List<string> Strings(JsonNode? node) => node is JsonArray array ? [.. array.Select(item => item!.GetValue<string>())] : [];

static void Must(bool condition, string message)
{
    if (!condition) throw new Failure(message);
}

internal sealed class Failure(string message) : Exception(message);

internal sealed record Run(int Code, string Output, string Error);

internal static class Json
{
    public static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(item => (JsonNode?)JsonValue.Create(item))]);
}

/// <summary>
/// A tiny HTTP/1.1 server on the loopback address. Each route answers with a status, a body and an optional delay; any
/// other path is a 404. It records the paths it was asked for and the most requests it held at once. A gated server
/// also holds every answer while <see cref="Hold"/> is in effect, until <see cref="Release"/>.
/// </summary>
internal sealed class FeedServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private readonly int delay;
    private readonly bool gated;
    private TaskCompletionSource released = CreateReleased();
    private int active, maximum;

    public FeedServer(int delayMilliseconds = 0, bool gated = false)
    {
        delay = delayMilliseconds;
        this.gated = gated;
        listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        loop = Task.Run(AcceptAsync);
    }

    public string Url { get; }

    public Dictionary<string, (int Status, string Body, int DelayMs)> Routes { get; } = new(StringComparer.Ordinal);

    public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; private set; } = new();

    public void Package(string id, params string[] versions) => Routes[$"/flat/{id}/index.json"] = (200, new JsonObject { ["versions"] = Json.Strings(versions) }.ToJsonString(), delay);

    /// <summary>Holds every answer until <see cref="Release"/>.</summary>
    public void Hold()
    {
        if (!gated) throw new InvalidOperationException("Only a gated feed server can hold its answers.");
        Volatile.Write(ref released, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    public void Release() => Volatile.Read(ref released).TrySetResult();

    private static TaskCompletionSource CreateReleased()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completed.SetResult();
        return completed;
    }

    /// <summary>The most requests held at once since the last call; also clears the request log.</summary>
    public int TakeMaximum()
    {
        var value = Interlocked.Exchange(ref maximum, 0);
        Requests = new();
        return value;
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = Task.Run(() => AnswerAsync(client));
        }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(stop.Token) ?? string.Empty;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token)))
                {
                }
                var path = requestLine.Split(' ') is [_, var target, ..] ? target : "/";
                Requests.Enqueue(path);
                var now = Interlocked.Increment(ref active);
                int seen;
                while ((seen = Volatile.Read(ref maximum)) < now && Interlocked.CompareExchange(ref maximum, now, seen) != seen)
                {
                }
                try
                {
                    var (status, body, wait) = Routes.TryGetValue(path, out var route) ? route : (404, "not found", 0);
                    if (wait > 0) await Task.Delay(wait, stop.Token);
                    if (gated) await Volatile.Read(ref released).Task.WaitAsync(stop.Token);
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 404 ? "Not Found" : "Error")}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), stop.Token);
                    await stream.WriteAsync(bytes, stop.Token);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        try
        {
            await loop;
        }
        catch (OperationCanceledException)
        {
        }
        stop.Dispose();
    }
}
