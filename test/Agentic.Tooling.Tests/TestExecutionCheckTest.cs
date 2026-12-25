using System.Xml.Linq;
using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>A test may be skipped on one CI host only when another host recorded that it ran.</summary>
public sealed class TestExecutionCheckTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string[] Artifacts = ["TestExecution-tooling", "TestResults-Release-Windows"];

    [Theory]
    [InlineData("NotExecuted", "Passed", true)]
    [InlineData("Passed", "NotExecuted", true)]
    [InlineData("NotExecuted", "Failed", true)] // it ran, and its own job reports the failure
    [InlineData("NotExecuted", "NotExecuted", false)] // the class was selected on Windows, but the test skipped itself there too
    [InlineData("NotExecuted", null, false)]
    [InlineData("NotExecuted", "Aborted", false)]
    [InlineData("NotExecuted", "AnOutcomeOfTheFuture", false)]
    public void Inspect_ShouldAcceptASkipOnlyWhenAnotherHostRanTheTest(string linux, string? windows, bool accepted)
    {
        using var temp = new TempDirectory();
        Report(temp, "TestExecution-tooling", ("Demo.Everywhere", "Passed"), ("Demo.NeedsAPlatform", linux));
        Report(temp, "TestResults-Release-Windows-X64-0123", windows is null ? [("Demo.Everywhere", "Passed")] : [("Demo.Everywhere", "Passed"), ("Demo.NeedsAPlatform", windows)]);

        var findings = TestExecutionCheck.Inspect(temp.Path, Artifacts);

        if (accepted)
        {
            Assert.Empty(findings);
        }
        else
        {
            Assert.StartsWith("Demo.NeedsAPlatform:", Assert.Single(findings), StringComparison.Ordinal);
        }
    }

    /// <summary>xUnit shortens long arguments, so two cases of a theory can have the same name.</summary>
    [Theory]
    [InlineData("NotExecuted", false)]
    [InlineData("Passed", true)]
    public void Inspect_ShouldNotLetACaseThatRanHideASkippedOneOfTheSameName(string second, bool accepted)
    {
        using var temp = new TempDirectory();
        const string name = "Demo.Theory(text: \"the same beginning\"···)";
        Report(temp, "TestExecution-tooling", (name, "Passed"), (name, "NotExecuted"));
        Report(temp, "TestResults-Release-Windows-X64-0123", (name, "Passed"), (name, second));

        Assert.Equal(accepted, TestExecutionCheck.Inspect(temp.Path, Artifacts).Count == 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("<TestRun><Results>")]
    [InlineData("<TestRun><Results /></TestRun>")]
    [InlineData("<TestRun><Results><UnitTestResult testName=\"Demo.Test\" /></Results></TestRun>")]
    public void Inspect_ShouldRejectAnArtifactWithoutAUsableReport(string? content)
    {
        using var temp = new TempDirectory();
        Report(temp, "TestExecution-tooling", ("Demo.Everywhere", "Passed"));
        var windows = Directory.CreateDirectory(temp.File("TestResults-Release-Windows-X64-0123")).FullName;
        if (content is not null)
        {
            File.WriteAllText(Path.Combine(windows, "run.trx"), content);
        }

        Assert.StartsWith("TestResults-Release-Windows:", Assert.Single(TestExecutionCheck.Inspect(temp.Path, Artifacts)), StringComparison.Ordinal);
    }

    /// <summary>Through the executable, with the repeated option that the workflow passes.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Command_ShouldFailForWhatNoHostRanAndForEveryArtifactThatIsMissing()
    {
        using var temp = new TempDirectory();
        Report(temp, "TestExecution-tooling", ("Demo.NeedsWindows", "NotExecuted"));

        var incomplete = await RunAsync(temp, Artifacts);
        Assert.Equal(1, incomplete.ExitCode);
        Assert.Contains("TestResults-Release-Windows: ", incomplete.Stdout, StringComparison.Ordinal);
        Assert.Contains("Demo.NeedsWindows: ", incomplete.Stdout, StringComparison.Ordinal);

        Report(temp, "TestResults-Release-Windows-X64-0123", ("Demo.NeedsWindows", "Passed"));
        var complete = await RunAsync(temp, Artifacts);
        Assert.Equal(0, complete.ExitCode);
        Assert.Empty(complete.Stdout);
        Assert.Matches(@"\[START\] verify-test-execution \| 2 artifact\(s\)[^\n]+ \| elapsed: [^\n]+\n\[COMPLETE\] verify-test-execution \| [^\n]+ \| elapsed: ", complete.Stderr.ReplaceLineEndings("\n"));

        Assert.Equal(1, (await RunAsync(temp, [.. Artifacts, "TestExecution-docfx"])).ExitCode);
        Assert.Equal(2, (await RunAsync(temp, [])).ExitCode);
    }

    private static Task<SkillScriptResult> RunAsync(TempDirectory temp, string[] artifacts) =>
        SkillScript.RunAsync("dotnet", [typeof(TestExecutionCheck).Assembly.Location, "verify-test-execution", "--results", temp.Path, .. artifacts.SelectMany(artifact => new[] { "--artifact", artifact })],
            temp.Path, null, TestContext.Current.CancellationToken);

    private static void Report(TempDirectory temp, string artifact, params (string Name, string Outcome)[] tests)
    {
        var directory = Directory.CreateDirectory(Path.Combine(temp.Path, artifact, "net10.0", "Demo.Tests")).FullName;
        File.WriteAllText(Path.Combine(directory, "run.trx"), $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
              {string.Concat(tests.Select(test => new XElement("UnitTestResult", new XAttribute("testName", test.Name), new XAttribute("outcome", test.Outcome))))}
            </Results></TestRun>
            """);
    }
}
