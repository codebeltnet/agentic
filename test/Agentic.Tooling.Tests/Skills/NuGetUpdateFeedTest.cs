using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.NuGetUpdateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>HTTP feeds of the dotnet-nuget-update tool, served by a loopback server: flat containers, service indexes, errors, timeouts and bounded parallel reads.</summary>
[Trait("Category", "Integration")]
public class NuGetUpdateFeedTest : Test
{
    public NuGetUpdateFeedTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task HttpFeeds_ShouldReadFlatContainersAndServiceIndexes()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        await using var server = new FeedServer();
        server.Package("newtonsoft.json", "13.0.3", "13.0.4");
        server.Routes["/v3/index.json"] = (200, $$"""{"version":"3.0.0","resources":[{"@id":"{{server.Url}}/flat/","@type":"PackageBaseAddress/3.0.0"}]}""", 0);
        var repo = f.Repo(new() { ["Directory.Packages.props"] = Central("""<PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />""") });
        var flat = Ok(await f.ToolAsync(["audit", repo, "--source", server.Url + "/flat"], token));
        Assert.True((string?)Row(flat, "Newtonsoft.Json")["candidate"] == "13.0.4", $"flat container: {Row(flat, "Newtonsoft.Json")}");
        var index = Ok(await f.ToolAsync(["resolve", "Newtonsoft.Json", "--source", server.Url + "/v3/index.json"], token));
        Assert.True((string?)index["latest"] == "13.0.4" && ((string?)index["source"])!.Contains("(flat-container " + server.Url + "/flat/)"), $"service index: {index}");
        Assert.True(server.Requests.Count(request => request == "/flat/newtonsoft.json/index.json") == 2, $"requests: {string.Join(", ", server.Requests)}");
    }

    [Fact]
    public async Task HttpFeeds_ShouldLeaveRowsUnresolvedOnErrorsAndTimeouts()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        await using var server = new FeedServer();
        server.Package("good.pkg", "1.0.0", "1.0.1");
        server.Routes["/flat/broken.pkg/index.json"] = (500, "boom", 0);
        server.Routes["/flat/slow.pkg/index.json"] = (200, """{"versions":["1.0.0","1.0.1"]}""", 5000);
        server.Routes["/bad/index.json"] = (200, """{"resources":[]}""", 0);
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = Central("""
                <PackageVersion Include="Good.Pkg" Version="1.0.0" />
                <PackageVersion Include="Broken.Pkg" Version="1.0.0" />
                <PackageVersion Include="Slow.Pkg" Version="1.0.0" />
                <PackageVersion Include="Missing.Pkg" Version="1.0.0" />
                """),
        });
        var clock = Stopwatch.StartNew();
        var audit = Ok(await f.ToolAsync(["audit", repo, "--source", server.Url + "/flat", "--timeout-seconds", "1"], token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4.5), $"the one-second read timeout took {clock.Elapsed.TotalSeconds:0.0}s");
        Assert.True((string?)Row(audit, "Good.Pkg")["candidate"] == "1.0.1", "a good package still resolves");
        Assert.True(((string?)Row(audit, "Broken.Pkg")["reason"])!.Contains("500"), $"HTTP 500: {Row(audit, "Broken.Pkg")}");
        Assert.True(((string?)Row(audit, "Missing.Pkg")["reason"])!.Contains("404"), $"HTTP 404: {Row(audit, "Missing.Pkg")}");
        Assert.True(((string?)Row(audit, "Slow.Pkg")["reason"])!.Contains("Timeout of 1 seconds"), $"timeout: {Row(audit, "Slow.Pkg")}");
        var index = Ok(await f.ToolAsync(["resolve", "Good.Pkg", "--source", server.Url + "/bad/index.json"], token));
        Assert.True(((string?)index["error"])!.Contains("service-index lookup failed") && ((string?)index["error"])!.Contains("PackageBaseAddress"), $"bad service index: {index}");
    }

    [Fact]
    public async Task FeedReads_ShouldStayWithinTheParallelLimitAndGiveTheSameResult()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        await using var server = new FeedServer(delayMilliseconds: 150);
        var lines = new StringBuilder();
        for (var index = 0; index < 16; index++)
        {
            server.Package($"pkg{index}", "1.0.0", "1.0.1");
            lines.AppendLine($"""<PackageVersion Include="Pkg{index}" Version="1.0.0" />""");
            lines.AppendLine($"""<PackageVersion Include="PKG{index}" Version="1.0.0" Condition="'$(X)' == 'y'" />""");
        }
        var repo = f.Repo(new() { ["Directory.Packages.props"] = Central(lines.ToString()) });
        var one = await f.ToolAsync(["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "1"], token);
        Assert.True(server.Requests.Count == 16, $"each distinct package is read once: {server.Requests.Count} reads");
        var oneMaximum = server.TakeMaximum();
        var four = await f.ToolAsync(["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "4"], token);
        var fourMaximum = server.TakeMaximum();
        Assert.True(oneMaximum == 1 && fourMaximum is > 1 and <= 4, $"at once: {oneMaximum} with 1, {fourMaximum} with 4");
        Assert.True(Ok(one).ToJsonString() == Ok(four).ToJsonString(), "the result does not depend on the read order");
        Assert.True(Ok(four)["rows"]!.AsArray().Count == 32 && (int)Ok(four)["summary"]!["auto"]! == 32, $"rows: {Ok(four)["summary"]}");
    }
}
