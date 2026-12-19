using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal static class WorkPacketCliSupport
{
    public static async Task<CliRunResult> InvokeAsync(string repo, params string[] args)
    {
        var assembly = await BuiltDocfxApp.DocfxAsync();
        return await BuiltDocfxApp.RunAsync("dotnet", [assembly, "docfx", "--repo-root", repo, .. args], repo, TestContext.Current.CancellationToken);
    }

    public static JsonObject ParseJson(CliRunResult result) =>
        (JsonNode.Parse(result.StdOut) ?? throw new InvalidOperationException($"Expected JSON stdout; stderr: {result.StdErr}")).AsObject();

    public static Task<CliRunResult> SaveAsync(string repo, string[] queue, List<JsonObject> examples)
    {
        var reviews = new JsonArray(examples.Select(e => (JsonNode)new JsonObject
        {
            ["exampleId"] = Text(e, "exampleId"),
            ["revision"] = Text(e, "revision"),
            ["documentedOperation"] = "Synthetic documented operation",
            ["consumerScenario"] = "Synthetic consumer scenario",
            ["authoritativeEvidence"] = "src/Synthetic.cs: deterministic double for queue mechanics",
            ["expectedObservation"] = "Synthetic expected observation",
            ["actualObservation"] = "Synthetic actual observation",
            ["executionCommand"] = "dotnet run synthetic.cs",
            ["disposition"] = "verified-behavior"
        }).ToArray());
        var path = Path.Combine(repo, "..", "reviews.json");
        File.WriteAllText(path, new JsonObject { ["reviews"] = reviews }.ToJsonString());
        return InvokeAsync(repo, [.. queue, "--record-reviews", path]);
    }

    public static List<JsonObject> Examples(JsonObject response) =>
        response["packet"]!["examples"]!.AsArray().Select(e => e!.AsObject()).ToList();

    public static string Text(JsonNode node, string name) => node[name]!.GetValue<string>();

    public static int Number(JsonObject response, string name) => response["progress"]![name]!.GetValue<int>();
}

/// <summary>Black-box CLI test: progress files must never overwrite ledger or review inputs.</summary>
public sealed class WorkPacketCliProgressOverlapTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task ProgressFile_ShouldNeverOverwriteLedgerOrReviewInputs()
    {
        var repo = _temp.Combine("overlap");
        CliFixtureRepositories.CreateAcmeRepository(repo, projects: 1, examplesPerProject: 2);
        Directory.CreateDirectory(Path.Combine(repo, "session"));
        var ledger = Path.Combine(repo, "session", "ledger.json");
        string[] queue = ["--operation", "repair", "--behavioral-ledger", "session/ledger.json", "--quiet"];

        async Task RefusedAsync(string path, params string[] args)
        {
            var before = File.Exists(path) ? File.ReadAllText(path) : null;
            var result = await WorkPacketCliSupport.InvokeAsync(repo, [.. args, "--progress-file", path]);
            Assert.True(result.ExitCode == 2, "an overlapping progress file is refused: " + result.StdErr);
            Assert.Equal(string.Empty, result.StdOut);
            Assert.Contains("[FAILED]", result.StdErr, StringComparison.Ordinal);
            Assert.Equal(before, File.Exists(path) ? File.ReadAllText(path) : null);
        }

        await RefusedAsync(ledger, [.. queue, "--next-packet"]);
        var first = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet"]));
        Assert.Equal(0, (await WorkPacketCliSupport.SaveAsync(repo, queue, [.. WorkPacketCliSupport.Examples(first).Take(1)])).ExitCode);
        await RefusedAsync(ledger, [.. queue, "--next-packet"]);
        var reviews = Path.GetFullPath(Path.Combine(repo, "..", "reviews.json"));
        await RefusedAsync(reviews, [.. queue, "--record-reviews", "../reviews.json"]);

        string[] automatic = ["--operation", "repair", "--next-packet", "--quiet"];
        var autoLedger = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.InvokeAsync(repo, automatic))["session"]!["ledger"]!.GetValue<string>();
        await RefusedAsync(Path.GetFullPath(autoLedger, repo), automatic);

        var progress = Path.Combine(repo, "session", "progress.json");
        Assert.Equal(0, (await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet", "--progress-file", progress])).ExitCode);
        var resumed = await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet", "--progress-file", progress]);
        Assert.True(resumed.ExitCode == 0, "an earlier snapshot is replaced: " + resumed.StdErr);
        Assert.Equal(1, WorkPacketCliSupport.Number(WorkPacketCliSupport.ParseJson(resumed), "behaviorVerified"));
    }
}

/// <summary>Black-box CLI test: killed work-packet commands preserve saved reviews and resume cleanly.</summary>
public sealed class WorkPacketCliResumeTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task NextPacket_ShouldResumeCleanlyAfterKilledCommands()
    {
        var repo = _temp.Combine("killed");
        CliFixtureRepositories.CreateAcmeRepository(repo, projects: 3, examplesPerProject: 4);
        var ledger = Path.Combine(repo, "..", "killed-session", "ledger.json");
        string[] queue = ["--operation", "repair", "--behavioral-ledger", ledger, "--quiet"];
        var first = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet"]));
        var expected = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.SaveAsync(repo, queue, [.. WorkPacketCliSupport.Examples(first).Take(2)]));
        var assembly = await BuiltDocfxApp.DocfxAsync();

        foreach (var delay in new[] { 50, 300, 600, 900, 1200 })
        {
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = repo
            };
            foreach (var argument in (string[])[assembly, "docfx", "--repo-root", repo, .. queue, "--next-packet"])
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            process.WaitForExit(delay);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            await Task.WhenAll(stdout, stderr);
        }

        var resumed = await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet"]);
        Assert.True(resumed.ExitCode == 0, "the queue resumes after its commands were killed: " + resumed.StdErr);
        var resumedJson = WorkPacketCliSupport.ParseJson(resumed);
        Assert.Equal(2, WorkPacketCliSupport.Number(resumedJson, "behaviorVerified"));
        Assert.Equal(
            WorkPacketCliSupport.Examples(expected).Select(e => WorkPacketCliSupport.Text(e, "exampleId")),
            WorkPacketCliSupport.Examples(resumedJson).Select(e => WorkPacketCliSupport.Text(e, "exampleId")));
        Assert.NotEmpty(WorkPacketCliSupport.Text(resumedJson, "nextAction"));
        Assert.NotEmpty(WorkPacketCliSupport.Text(resumedJson["commands"]!, "save"));
    }
}

/// <summary>Black-box CLI test: <c>--consumer-apis</c> lists every candidate for one example without mutating the ledger.</summary>
public sealed class WorkPacketCliConsumerApisTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task ConsumerApis_ShouldListEveryCandidateForOneExampleWithoutMutatingLedger()
    {
        var repo = _temp.Combine("consumers");
        CliFixtureRepositories.CreateAcmeRepository(repo, projects: 1, examplesPerProject: 2);
        var methods = string.Join("\n", Enumerable.Range(0, 40).Select(i =>
            $"    /// <summary>Reads a value.</summary>\n    public static int Read{i:00}(int value) => new Box00().Read(value);"));
        File.WriteAllText(Path.Combine(repo, "src", "Acme.P00", "Readers.cs"),
            "namespace Acme.P00;\n\n/// <summary>Reads values.</summary>\npublic static class Readers\n{\n" + methods + "\n}\n");
        var ledger = Path.Combine(repo, "..", "consumers-session", "ledger.json");

        var packet = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.InvokeAsync(repo, "--operation", "repair", "--behavioral-ledger", ledger, "--next-packet", "--quiet"));
        var direct = WorkPacketCliSupport.Text(WorkPacketCliSupport.Examples(packet).Single(e => WorkPacketCliSupport.Text(e, "exampleId") == "Acme.P00.Box00#1")["consumerApis"]!, "direct");
        Assert.Contains("36 more, listed by commands.consumerApis", direct, StringComparison.Ordinal);
        Assert.Contains("--consumer-apis '<exampleId>'", WorkPacketCliSupport.Text(packet["commands"]!, "consumerApis"), StringComparison.Ordinal);

        var before = File.ReadAllText(ledger);
        var all = await WorkPacketCliSupport.InvokeAsync(repo, "--operation", "repair", "--consumer-apis", "Acme.P00.Box00#1", "--quiet");
        Assert.True(all.ExitCode == 0, "consumer APIs can be listed: " + all.StdErr);
        Assert.Equal(40, WorkPacketCliSupport.ParseJson(all)["count"]!.GetValue<int>());
        for (var i = 0; i < 40; i++)
        {
            Assert.Contains($"Read{i:00} (", all.StdOut, StringComparison.Ordinal);
        }

        Assert.True(all.StdOut.Length < 8_000, $"the list stays compact ({all.StdOut.Length})");
        Assert.Equal(before, File.ReadAllText(ledger));
        Assert.Equal(1, (await WorkPacketCliSupport.InvokeAsync(repo, "--operation", "repair", "--consumer-apis", "Acme.P00.Nope#1", "--quiet")).ExitCode);
    }
}

/// <summary>Black-box CLI test: end-to-end work-packet repair loop across multiple projects and post-edit reopening.</summary>
public sealed class WorkPacketCliLoopTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task RepairLoop_ShouldAdvanceThroughEveryProjectAndReopenOnEdits()
    {
        var repo = _temp.Combine("loop");
        CliFixtureRepositories.CreateAcmeRepository(repo, projects: 3, examplesPerProject: 2);
        var ledger = Path.Combine(repo, "..", "loop-session", "ledger.json");
        string[] queue = ["--operation", "repair", "--behavioral-ledger", ledger];

        var report = await WorkPacketCliSupport.InvokeAsync(repo, "--operation", "repair", "--json", "--quiet");
        var reportJson = WorkPacketCliSupport.ParseJson(report);
        Assert.Equal(1, report.ExitCode);
        Assert.Equal("work-remaining", reportJson["nextAction"]!["state"]!.GetValue<string>());
        Assert.False(reportJson["nextAction"]!["stopAllowed"]!.GetValue<bool>());
        Assert.Contains("--next-packet", reportJson["nextAction"]!["command"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(reportJson["summary"]!["canClaimCompletion"]!.GetValue<bool>());

        var console = await WorkPacketCliSupport.InvokeAsync(repo, "--operation", "repair", "--quiet");
        Assert.Contains("[next] work-remaining", console.StdOut, StringComparison.Ordinal);

        var progressFile = Path.Combine(repo, "..", "loop-session", "progress.json");
        var first = await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet", "--progress-file", progressFile]);
        Assert.True(first.ExitCode == 0, "issuing work succeeds: " + first.StdErr);
        var firstJson = WorkPacketCliSupport.ParseJson(first);
        Assert.Equal("review", WorkPacketCliSupport.Text(firstJson, "phase"));
        Assert.Null(firstJson["commands"]!["finalGate"]);
        Assert.Contains("[START]", first.StdErr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", first.StdErr, StringComparison.Ordinal);
        Assert.Equal(6, WorkPacketCliSupport.Number(firstJson, "examples"));
        Assert.True(File.Exists(progressFile));

        var progressDoc = JsonNode.Parse(File.ReadAllText(progressFile))!.AsObject();
        Assert.Equal("codebeltnet/agentic/progress/1", WorkPacketCliSupport.Text(progressDoc, "schema"));
        Assert.Equal("succeeded", WorkPacketCliSupport.Text(progressDoc, "state"));
        Assert.True(progressDoc["pid"]!.GetValue<int>() > 0);
        Assert.False(string.IsNullOrWhiteSpace(WorkPacketCliSupport.Text(progressDoc, "operationId")));
        Assert.Null(progressDoc["staleAfterUtc"]);
        Assert.Equal(0, progressDoc["outcome"]!["exitCode"]!.GetValue<int>());

        var quiet = await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet", "--quiet"]);
        var quietJson = WorkPacketCliSupport.ParseJson(quiet);
        Assert.DoesNotContain("[START]", quiet.StdErr, StringComparison.Ordinal);
        Assert.True(quietJson["session"]!["resumed"]!.GetValue<bool>());
        Assert.Equal(WorkPacketCliSupport.Text(WorkPacketCliSupport.Examples(firstJson)[0], "exampleId"), WorkPacketCliSupport.Text(WorkPacketCliSupport.Examples(quietJson)[0], "exampleId"));

        var stale = WorkPacketCliSupport.Examples(quietJson)[0];
        var page = Path.Combine(repo, WorkPacketCliSupport.Text(stale, "file").Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllText(page, File.ReadAllText(page).Replace("prints the value", "prints the stored value", StringComparison.Ordinal));
        var rejected = await WorkPacketCliSupport.SaveAsync(repo, queue, WorkPacketCliSupport.Examples(quietJson));
        var rejectedJson = WorkPacketCliSupport.ParseJson(rejected);
        Assert.Equal(1, rejected.ExitCode);
        Assert.Contains("[FAILED]", rejected.StdErr, StringComparison.Ordinal);
        Assert.Equal(1, rejectedJson["saved"]!.AsArray().Count(s => !s!["saved"]!.GetValue<bool>()));
        Assert.Equal(WorkPacketCliSupport.Text(stale, "exampleId"), WorkPacketCliSupport.Text(WorkPacketCliSupport.Examples(rejectedJson)[0], "exampleId"));

        var current = rejectedJson;
        var projects = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 10 && WorkPacketCliSupport.Text(current, "phase") == "review"; i++)
        {
            projects.Add(current["packet"]!["project"]!.GetValue<string>());
            var saved = await WorkPacketCliSupport.SaveAsync(repo, queue, WorkPacketCliSupport.Examples(current));
            Assert.True(saved.ExitCode == 0, "current reviews are saved: " + saved.StdOut);
            current = WorkPacketCliSupport.ParseJson(saved);
        }

        Assert.Equal(3, projects.Count);
        Assert.Equal("repair-diagnostics", WorkPacketCliSupport.Text(current, "phase"));
        Assert.NotNull(current["diagnostics"]!["byCode"]!["EXAMPLE_TEMPLATE_REPETITION"]);
        Assert.False(current["stopAllowed"]!.GetValue<bool>());
        Assert.False(current["canClaimCompletion"]!.GetValue<bool>());

        var gate = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--json", "--quiet"]));
        Assert.Equal(0, gate["summary"]!["examplesUnreviewed"]!.GetValue<int>());
        Assert.DoesNotContain(gate["errors"]!.AsArray(), e => WorkPacketCliSupport.Text(e!, "code").StartsWith("BEHAVIORAL_", StringComparison.Ordinal));
        Assert.False(gate["summary"]!["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal("repair-diagnostics", gate["nextAction"]!["state"]!.GetValue<string>());

        File.WriteAllText(page, File.ReadAllText(page).Replace("the stored value", "the saved value", StringComparison.Ordinal));
        var failedGate = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--json", "--quiet"]));
        Assert.Equal("work-remaining", failedGate["nextAction"]!["state"]!.GetValue<string>());
        Assert.Contains("loop-session/ledger.json --next-packet", failedGate["nextAction"]!["command"]!.GetValue<string>(), StringComparison.Ordinal);
        var reopened = WorkPacketCliSupport.ParseJson(await WorkPacketCliSupport.InvokeAsync(repo, [.. queue, "--next-packet", "--quiet"]));
        Assert.Equal("review", WorkPacketCliSupport.Text(reopened, "phase"));
        Assert.Single(WorkPacketCliSupport.Examples(reopened));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(ledger))!, "*.tmp-*"));
        Assert.False(File.Exists(ledger + ".lock"));
    }
}

/// <summary>Black-box CLI test: a 570-example repository starts with bounded packet and init output.</summary>
public sealed class WorkPacketCliLargeRepoTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task LargeRepository_ShouldStartWithBoundedOutput()
    {
        var repo = _temp.Combine("large");
        CliFixtureRepositories.CreateAcmeRepository(repo, projects: 38, examplesPerProject: 15);
        var elapsed = Stopwatch.StartNew();
        var first = await WorkPacketCliSupport.InvokeAsync(repo, "--operation", "repair-csrun", "--behavioral-ledger", Path.Combine(repo, "..", "large-session", "ledger.json"), "--next-packet");
        Assert.True(first.ExitCode == 0, "a large repository issues work: " + first.StdErr);
        var firstJson = WorkPacketCliSupport.ParseJson(first);
        Assert.Equal(570, WorkPacketCliSupport.Number(firstJson, "examples"));
        Assert.Equal(570, WorkPacketCliSupport.Number(firstJson, "unreviewed"));
        Assert.InRange(WorkPacketCliSupport.Examples(firstJson).Count, 1, 15);
        Assert.True(first.StdOut.Length < 32_000, $"the packet stays small ({first.StdOut.Length})");
        Assert.True(elapsed.Elapsed < TimeSpan.FromMinutes(1), $"the first packet is issued quickly ({elapsed.Elapsed})");
        Assert.Contains("--uid=", WorkPacketCliSupport.Text(firstJson["commands"]!, "runActions"), StringComparison.Ordinal);

        var init = await WorkPacketCliSupport.InvokeAsync(repo, "--operation", "repair-csrun", "--init-behavioral-ledger", Path.Combine(repo, "..", "large-init", "ledger.json"), "--json", "--quiet");
        var initJson = WorkPacketCliSupport.ParseJson(init);
        Assert.Equal(1, init.ExitCode);
        Assert.Equal(570, initJson["summary"]!["examplesUnreviewed"]!.GetValue<int>());
        Assert.Equal(570, initJson["summary"]!["remainingDiagnosticsByCode"]!["BEHAVIORAL_REVIEW_INCOMPLETE"]!.GetValue<int>());
        Assert.Equal(10, initJson["errors"]!.AsArray().Count(e => WorkPacketCliSupport.Text(e!, "code") == "BEHAVIORAL_REVIEW_INCOMPLETE"));
        Assert.NotEmpty(initJson["omittedFromOutput"]!.AsArray());
        Assert.True(init.StdOut.Length < 150_000, $"the initialization report stays readable ({init.StdOut.Length})");
        Assert.Equal("work-remaining", initJson["nextAction"]!["state"]!.GetValue<string>());
    }
}
