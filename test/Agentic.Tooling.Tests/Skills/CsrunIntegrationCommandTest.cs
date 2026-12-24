using System.Text;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// In-process tests of the deterministic parts of <c>agentic-tooling csrun-integration</c>: the case table, the expected
/// observation rules and the Markdown repair region. The engine runs themselves need a trusted engine or Docker images
/// and stay an explicit maintainer integration.
/// </summary>
[Trait("Category", "Integration")]
public class CsrunIntegrationCommandTest : Test
{
    public CsrunIntegrationCommandTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void Cases_ShouldCoverEveryFocusedFixtureOnceAndPairTheMarkdownRepair()
    {
        var names = CsrunIntegrationCommand.Cases.Select(item => item.Name).ToArray();

        Assert.Equal(15, names.Length);
        Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
        foreach (var name in names.Where(name => !name.StartsWith("markdown-", StringComparison.Ordinal)))
        {
            Assert.True(File.Exists(Path.Combine(Csrun.Root, "evals", "files", name + ".json")), $"{name}.json is missing.");
        }

        Assert.True(File.Exists(Path.Combine(Csrun.Root, "evals", "files", "repair.md")));
        Assert.True(Array.IndexOf(names, "markdown-before") < Array.IndexOf(names, "markdown-after"));
        Assert.Equal(["10", "11"], CsrunIntegrationCommand.DockerTags);
    }

    [Theory]
    [InlineData("console", 0, "42\n", true)]
    [InlineData("console", 0, "43\n", false)]
    [InlineData("console", 1, "42\n", false)]
    [InlineData("invalid", 1, "error CS0103: The name 'missingValue' does not exist", true)]
    [InlineData("invalid", 0, "error CS0103", false)]
    [InlineData("failing", 2, "\u001b[31mAssert.Equal() Failure\u001b[0m", true)]
    [InlineData("empty", 8, "Zero tests ran", true)]
    [InlineData("passing", 0, "Test summary: TOTAL: 1, failed: 0, succeeded: 1, skipped: 0", true)]
    [InlineData("passing", 0, "total: 1, failed: 1, succeeded: 0, skipped: 0", false)]
    [InlineData("unicode", 0, "Hello \"C#\" — æøå 世界\r\nsecond line\n", true)]
    public void Accepts_ShouldRequireTheExpectedExitAndObservation(string name, int exitCode, string output, bool expected)
    {
        var item = CsrunIntegrationCommand.Cases.Single(candidate => candidate.Name == name);

        Assert.Equal(expected, item.Accepts(exitCode, output));
    }

    [Fact]
    public void Accepts_ShouldRejectATimedOutOrKilledRun()
    {
        Assert.All(CsrunIntegrationCommand.Cases, item => Assert.False(item.Accepts(null, item.Pattern)));
    }

    [Fact]
    public void FindFirstCsharpFence_ShouldReturnTheFirstCompleteFenceAndLeaveLaterFencesAlone()
    {
        const string document = "# Title\r\n\r\n```csharp\r\nConsole.WriteLine(1970)\r\n```\r\n\r\n```csharp\r\npartial";

        var (start, source) = CsrunIntegrationCommand.FindFirstCsharpFence(document);

        Assert.Equal("Console.WriteLine(1970)", source);
        Assert.Equal(document.IndexOf("Console", StringComparison.Ordinal), start);
        Assert.Throws<InvalidDataException>(() => CsrunIntegrationCommand.FindFirstCsharpFence("no fence"));
        Assert.Throws<InvalidDataException>(() => CsrunIntegrationCommand.FindFirstCsharpFence("```csharp\nopen"));
    }

    [Fact]
    public void FindFirstCsharpFence_ShouldFindTheRepairFixtureSource()
    {
        var (_, source) = CsrunIntegrationCommand.FindFirstCsharpFence(Csrun.Fixture("repair.md"));

        Assert.False(string.IsNullOrWhiteSpace(source));
        Assert.DoesNotContain("```", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("engine.ps1", true)]
    public async Task RunAsync_ShouldRefuseNoneOrBothTransportsBeforeWritingEvidence(string? enginePath, bool docker)
    {
        var progress = new ProgressWriter(TextWriter.Null, "csrun-integration", quiet: true, heartbeats: false, ProgressWriter.DefaultHeartbeatInterval);

        await Assert.ThrowsAsync<ArgumentException>(() => CsrunIntegrationCommand.RunAsync(
            SkillScript.Path("."), enginePath, docker, TextWriter.Null, TextWriter.Null, progress, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ChildProcess_ShouldWriteStandardInputAsUtf8AndThenCloseIt()
    {
        using var workspace = new TempDirectory();
        const string input = "{\"source\":\"Console.WriteLine(\\\"æøå 世界\\\");\"}";
        var stdout = new StringBuilder();

        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(FakeProcess.Executable, ["--echo-stdin"], workspace.Path, Timeout: TimeSpan.FromSeconds(30), StandardInput: input),
            (line, isError) => { if (!isError) lock (stdout) stdout.Append(line); }, onStarted: null, TestContext.Current.CancellationToken);

        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal(input, stdout.ToString());
    }

    [Fact]
    public async Task CaptureAsync_ShouldReportADescendantThatOutlivesTheEngineProcess()
    {
        // The engine exits at once and successfully, while a descendant it started keeps its output pipes open past the
        // bounded drain, so the case would otherwise look clean.
        var request = new ChildProcessRequest(FakeProcess.Executable, ["--spawn-sleeper", "20000", "--stdout", "engine done"], Directory.GetCurrentDirectory(), Timeout: TimeSpan.FromSeconds(60));

        var output = await CsrunIntegrationCommand.CaptureAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(0, output.ExitCode);
        Assert.Contains("engine done", output.Stdout, StringComparison.Ordinal);
        Assert.True(output.LingeringProcesses, "a descendant holding the engine's output open is reported");
    }
}
