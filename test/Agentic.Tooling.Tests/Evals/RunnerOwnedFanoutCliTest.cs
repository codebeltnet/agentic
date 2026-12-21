using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Black-box test of the package's <c>eval-runner fanout</c> command: stdout carries exactly one terminal JSON summary,
/// while stderr carries timed liveness and progress attributed to the exact worker that produced it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunnerOwnedFanoutCliTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Fanout_ShouldKeepStdoutMachineReadableAndAttributeEveryProgressEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(
            EvalCount: 2, Concurrency: 4, WithConfirmationEval: false,
            ConfigureHome: (_, _, home) => File.WriteAllText(Path.Combine(home, "execute-delay-ms"), "700")));

        var run = await SkillScript.RunAsync(
            DotnetHost.Resolve(),
            [Path.Combine(package.Tools, NativeEvalRunners.CliRelativePath), "fanout", "--iteration", package.Iteration],
            package.Iteration,
            new Dictionary<string, string> { ["AGENTIC_RUNNER_HEARTBEAT_SECONDS"] = "0.3" },
            ct);

        Assert.True(run.ExitCode == 0, run.Stderr);
        var stdout = run.Stdout.Trim();
        Assert.StartsWith("{", stdout, StringComparison.Ordinal);
        Assert.EndsWith("}", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(RunnerProgress.Sentinel, stdout, StringComparison.Ordinal);
        Assert.DoesNotMatch("(?m)^\\[(fixture|HEARTBEAT|PROGRESS)\\]", stdout);
        var terminal = JsonNode.Parse(stdout)!.AsObject();
        Assert.Equal("phase1", PackageIntegrity.JsonText(terminal["phase"]));
        Assert.Equal("completed", PackageIntegrity.JsonText(terminal["status"]));

        Assert.Matches("(?m)^\\[HEARTBEAT\\] eval-runner fanout \\|", run.Stderr);
        var snapshotPath = PackageIntegrity.JsonText(terminal["progress_snapshot"]);
        Assert.Contains(snapshotPath, run.Stderr, StringComparison.Ordinal);
        Assert.Equal("succeeded", PackageIntegrity.JsonText(EvalPaths.ReadJsonNode(snapshotPath)["state"]));
        Assert.Equal("progress/phase1-progress.jsonl", PackageIntegrity.JsonText(terminal["progress_log"]));

        var events = File.ReadAllLines(Path.Combine(package.Iteration, "progress", "phase1-progress.jsonl"))
            .Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.True(events.Count >= 4, $"{events.Count} persisted progress events");
        var workers = events.Select(e => PackageIntegrity.JsonText(e["worker"])).Where(w => w.StartsWith("arm-", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        Assert.Superset(new HashSet<string>(["arm-1-with_skill", "arm-1-without_skill", "arm-2-with_skill", "arm-2-without_skill"], StringComparer.Ordinal), workers);
        Assert.DoesNotContain(events, e =>
            e["configuration"] is not null
            && !PackageIntegrity.JsonText(e["worker"]).EndsWith(PackageIntegrity.JsonText(e["configuration"]), StringComparison.Ordinal));

        var operatorLines = run.Stderr.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith($"[{RunnerOwnedPackage.Runner}]", StringComparison.Ordinal)).ToList();
        Assert.True(operatorLines.Count >= 2, run.Stderr);
        Assert.All(operatorLines, l => Assert.Matches("\\[arm-\\d+-(with_skill|without_skill)\\]", l));
    }
}
