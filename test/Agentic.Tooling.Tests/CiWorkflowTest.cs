using System.Text.RegularExpressions;
using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The CI workflow schedules every deterministic validation suite exactly once, runs the Windows-specific process
/// ownership tests and the ARM64 file-based app tests on their own runners, and gates the required check on all of them.
/// </summary>
public sealed partial class CiWorkflowTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string WorkflowPath = Path.Combine(SkillScript.RepositoryRoot, ".github", "workflows", "validate-skill-templates.yml");

    private static string Workflow => File.ReadAllText(WorkflowPath);

    [Fact]
    public void Matrix_ShouldScheduleEveryRepositorySuiteExactlyOnce()
    {
        var entries = SuiteMatrix.Load(WorkflowPath);

        Assert.Equal(SuiteMatrix.RepositorySuites.Order(StringComparer.Ordinal), entries.Select(entry => entry.Suite).Order(StringComparer.Ordinal));
        Assert.Contains("run-ci-suite --repository-root . --name \"$VALIDATION_NAME\"", Workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Workflow_ShouldRunTheWindowsProcessOwnershipTestsOnWindows()
    {
        var job = Job("validate-windows");

        Assert.Matches(@"(?m)^\s+runs-on:\s+windows-latest\s*$", job);
        var classes = FilterClasses(job);
        Assert.Contains("Agentic.Tooling.Tests.Evals.RunnerProcessOwnershipTest", classes);
        Assert.Contains("Agentic.Tooling.Tests.HostEnvironmentIntegrityTest", classes);
        Assert.Contains("Agentic.Tooling.Tests.AgenticCliPackageTest", classes);
        Assert.Contains("Agentic.Tooling.Tests.ContributorPackageTest", classes);
        Assert.Contains("-p:MinVerVersionOverride=$version", job, StringComparison.Ordinal);
        Assert.All(classes, name => Assert.NotNull(typeof(CiWorkflowTest).Assembly.GetType(name)));
    }

    [Fact]
    public void Workflow_ShouldRunTheFileBasedAppTestsOnLinuxArm64()
    {
        var job = Job("validate-arm64");

        Assert.Matches(@"(?m)^\s+runs-on:\s+ubuntu-24\.04-arm\s*$", job);
        Assert.Equal(["Agentic.Tooling.Tests.FileBasedAppBuildTest"], FilterClasses(job));
        Assert.NotNull(typeof(FileBasedAppBuildTest));
    }

    [Fact]
    public void RequiredCheck_ShouldRejectAnyFailedSkippedOrCancelledJob()
    {
        var job = Job("validate-skill-templates");

        Assert.Matches(@"(?m)^\s+needs:\s+\[validate,\s*validate-windows,\s*validate-arm64,\s*contributor-package\]\s*$", job);
        foreach (var result in new[] { "VALIDATION_RESULT", "WINDOWS_VALIDATION_RESULT", "ARM64_VALIDATION_RESULT", "PACKAGE_VALIDATION_RESULT" })
        {
            Assert.Contains($"$env:{result} -ne 'success'", job, StringComparison.Ordinal);
        }
    }

    private static string Job(string name)
    {
        var match = Regex.Match(Workflow, $@"(?ms)^  {Regex.Escape(name)}:\s*$(?<body>.*?)(?=^  [\w-]+:\s*$|\z)");
        Assert.True(match.Success, $"the workflow defines the job '{name}'");
        return match.Groups["body"].Value;
    }

    private static string[] FilterClasses(string job) => [.. FilterClass().Matches(job).Select(match => match.Groups["name"].Value)];

    [GeneratedRegex(@"--filter-class (?<name>[\w.]+)")]
    private static partial Regex FilterClass();
}
