using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>The command line of <c>git-remote-deliver</c>: streams, progress, timeout and cancellation.</summary>
[Trait("Category", "Integration")]
public sealed class GitRemoteDeliverExecutionTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task CommandLine_ShouldKeepStdoutCleanAndAppendProgress()
    {
        using var f = new GitRemoteDeliverFixture();
        var progress = f.PathOf("progress.json");

        var result = await f.RunAsync("inspect", "--pull-request", "7", "--progress-file", progress);

        Assert.True(result.Code == 0, result.Stdout);
        Assert.Single(result.Stdout.Trim().Split('\n'));
        var lines = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith("[START]", lines[0], StringComparison.Ordinal);
        Assert.Contains(lines, line => line.StartsWith("[PROGRESS]", StringComparison.Ordinal));
        Assert.StartsWith("[COMPLETE]", lines[^1], StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.Stderr);
        Assert.Equal("succeeded", State(progress));

        var body = f.PathOf("reply.md");
        File.WriteAllText(body, "Because.");
        f.AddThread("T1", GitRemoteDeliverFixture.Comment(1, "greptile-apps", "Bot"));
        var overlap = await f.RunAsync("reply", "--repository", "acme/widget", "--pull-request", "7", "--expected-head", GitRemoteDeliverFixture.Head, "--thread", "T1", "--last-comment", "1", "--thread-version", "x", "--body-file", body, "--progress-file", body);
        f.AssertRefused(overlap, "--body-file");
        Assert.Equal("Because.", File.ReadAllText(body));
    }

    [Collection(ProcessTimingCollection.Name)]
    [Trait("Category", "Integration")]
    public sealed class Interruption(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task Timeout_ShouldFailWithHeartbeatsAndStopTheChild()
        {
            using var f = new GitRemoteDeliverFixture();
            f.GitHub["hangs"] = true;
            var progress = f.PathOf("progress.json");
            var clock = Stopwatch.StartNew();

            var result = await f.RetryAsync("--job", "51", "--timeout-seconds", "3", "--heartbeat-seconds", "1", "--progress-file", progress);

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
            f.AssertRefused(result, "timed out after 3 seconds. A write may have reached GitHub");
            Assert.Contains("[HEARTBEAT]", result.Stderr, StringComparison.Ordinal);
            Assert.StartsWith("[FAILED]", result.Stderr.TrimEnd().Split('\n')[^1], StringComparison.Ordinal);
            Assert.Equal("failed", State(progress));
            await AssertGoneAsync(f);
        }

        /// <remarks>Windows offers no way to interrupt one child without its console group, which includes the test runner.</remarks>
        [Fact]
        public async Task Interrupt_ShouldEndAsCancelledAndStopTheChild()
        {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "needs SIGINT");
            using var f = new GitRemoteDeliverFixture();
            f.GitHub["hangs"] = true;
            var progress = f.PathOf("progress.json");
            var startInfo = f.CreateStartInfo("inspect", "--pull-request", "7", "--progress-file", progress);
            startInfo.RedirectStandardOutput = startInfo.RedirectStandardError = true;
            using var process = Process.Start(startInfo)!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            for (var attempt = 0; attempt < 200 && !File.Exists(f.PathOf("hanging-pid")); attempt++) await Task.Delay(50, TestContext.Current.CancellationToken);

            using (var interrupt = Process.Start("kill", ["-INT", process.Id.ToString(CultureInfo.InvariantCulture)])) await interrupt.WaitForExitAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            Assert.Equal(1, process.ExitCode);
            Assert.Contains("The operation was cancelled.", await stdout, StringComparison.Ordinal);
            Assert.StartsWith("[CANCELLED]", (await stderr).TrimEnd().Split('\n')[^1], StringComparison.Ordinal);
            Assert.Equal("cancelled", State(progress));
            await AssertGoneAsync(f);
        }

        private static async Task AssertGoneAsync(GitRemoteDeliverFixture f)
        {
            var id = int.Parse(File.ReadAllText(f.PathOf("hanging-pid")), CultureInfo.InvariantCulture);
            for (var attempt = 0; attempt < 40; attempt++)
            {
                try
                {
                    using var child = Process.GetProcessById(id);
                    if (child.HasExited) return;
                }
                catch (ArgumentException)
                {
                    return;
                }

                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.Fail("The child process is still running.");
        }
    }

    private static string? State(string progress) => (string?)JsonNode.Parse(File.ReadAllText(progress))!["state"];
}
