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
    private static readonly string WorkflowPath = Path.Combine(SkillScript.RepositoryRoot, ".github", "workflows", "verify.yml");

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
        var pr = ReadWorkflow("pr.yml");
        var check = Job("validate-skill-templates", pr);
        Assert.DoesNotContain("name:", check, StringComparison.Ordinal);
        Assert.Contains("if: always()", check, StringComparison.Ordinal);
        Assert.Contains("needs: verification", check, StringComparison.Ordinal);
        Assert.Contains("needs.verification.result }}\" = success", check, StringComparison.Ordinal);

        var gate = Job("quality-gate");
        Assert.Contains("if: always()", gate, StringComparison.Ordinal);
        Assert.Contains("needs: [validate, validate-windows, validate-arm64, contributor-package]", gate, StringComparison.Ordinal);
        foreach (var job in new[] { "validate", "validate-windows", "validate-arm64", "contributor-package" })
        {
            Assert.Contains("needs." + job + ".result }}\" = success", gate, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BothFlows_ShouldCallSharedVerification()
    {
        const string call = "uses: ./.github/workflows/verify.yml";
        var pr = ReadWorkflow("pr.yml");
        var release = ReadWorkflow("release.yml");
        Assert.Contains("workflow_call:", Workflow, StringComparison.Ordinal);
        Assert.Contains("pull_request:", pr, StringComparison.Ordinal);
        Assert.Contains(call, Job("verification", pr), StringComparison.Ordinal);
        Assert.Contains(call, Job("validate", release), StringComparison.Ordinal);
        Assert.Contains("needs: preflight", Job("validate", release), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(WorkflowPath)!, "deploy" + ".yml")));
        foreach (var flow in new[] { pr, Workflow, release })
        {
            Assert.DoesNotContain("ubuntu-latest", flow, StringComparison.Ordinal);
            Assert.Equal(flow == release ? 1 : 0, Regex.Count(flow, "id-token:"));
        }
    }

    [Fact]
    public void Release_ShouldPromoteOnlyTheVerifiedPackage()
    {
        var release = ReadWorkflow("release.yml");
        Assert.DoesNotContain("workflow_run", release, StringComparison.Ordinal);
        Assert.DoesNotContain("run-id:", release, StringComparison.Ordinal);
        Assert.DoesNotContain("MinVerVersionOverride", release, StringComparison.Ordinal);
        Assert.Contains("tags: ['v*']", release, StringComparison.Ordinal);
        var preflight = Job("preflight", release);
        foreach (var required in new[] { "git merge-base --is-ancestor", "-t:MinVer", "cli-version", "PackageReleaseNotes.txt", "CHANGELOG.md" })
        {
            Assert.Contains(required, preflight, StringComparison.Ordinal);
        }

        var pack = Job("pack", release);
        Assert.Contains("needs: preflight", pack, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(release, "dotnet pack "));
        Assert.Contains("dotnet pack ", pack, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact@", pack, StringComparison.Ordinal);
        Assert.DoesNotContain("overwrite:", pack, StringComparison.Ordinal);
        Assert.Contains("retention-days: 90", pack, StringComparison.Ordinal);
        const string artifact = "name: Codebelt.Agentic.Cli-${{ needs.preflight.outputs.version }}";
        Assert.Contains(artifact, pack, StringComparison.Ordinal);
        foreach (var name in new[] { "package", "publish", "draft" })
        {
            var job = Job(name, release);
            Assert.Contains("actions/download-artifact@", job, StringComparison.Ordinal);
            Assert.Contains(artifact, job, StringComparison.Ordinal);
            Assert.DoesNotContain("if:", job, StringComparison.Ordinal);
        }

        var package = Job("package", release);
        Assert.Contains("needs: [preflight, pack]", package, StringComparison.Ordinal);
        Assert.Contains("Get-FileHash", package, StringComparison.Ordinal);
        Assert.Contains("AGENTIC_CLI_PACKAGE_SOURCE", package, StringComparison.Ordinal);
        var publish = Job("publish", release);
        Assert.Contains("needs: [preflight, validate, package]", publish, StringComparison.Ordinal);
        Assert.Contains("environment: nuget-org", publish, StringComparison.Ordinal);
        Assert.Contains("id-token: write", publish, StringComparison.Ordinal);
        Assert.Matches(@"(?s)sha256sum --check.*NuGet/login@.*NUGET_USER.*dotnet nuget push.*--skip-duplicate", publish);
        Assert.DoesNotContain("dotnet build", publish, StringComparison.Ordinal);

        var smoke = Job("smoke", release);
        Assert.Contains("needs: [preflight, publish]", smoke, StringComparison.Ordinal);
        Assert.Contains("Codebelt.Agentic.Cli@$env:VERSION", smoke, StringComparison.Ordinal);
        Assert.Contains("https://api.nuget.org/v3/index.json", smoke, StringComparison.Ordinal);
        Assert.DoesNotContain("if:", smoke, StringComparison.Ordinal);
        foreach (var job in new[] { package, smoke })
        {
            Assert.Contains("os: [ubuntu-26.04, windows-latest]", job, StringComparison.Ordinal);
        }
        var draft = Job("draft", release);
        Assert.Contains("needs: [preflight, smoke]", draft, StringComparison.Ordinal);
        Assert.Matches(@"(?s)sha256sum --check.*if assets=\$\(gh release view.*--json assets.*gh release download.*cmp .*else\s+if .*--json isDraft.*!= true.*exit 1.*gh release upload.*else\s+gh release create.*--draft --verify-tag --generate-notes", draft);
        Assert.DoesNotContain("gh release edit", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("--clobber", draft, StringComparison.Ordinal);
    }

    private static string ReadWorkflow(string file) => File.ReadAllText(Path.Combine(Path.GetDirectoryName(WorkflowPath)!, file));

    private static string Job(string name, string? workflow = null)
    {
        var match = Regex.Match(workflow ?? Workflow, $@"(?ms)^  {Regex.Escape(name)}:\s*$(?<body>.*?)(?=^  [\w-]+:\s*$|\z)", RegexOptions.None, TimeSpan.FromSeconds(2));
        Assert.True(match.Success, $"the workflow defines the job '{name}'");
        return match.Groups["body"].Value;
    }

    private static string[] FilterClasses(string job) => [.. FilterClass().Matches(job).Select(match => match.Groups["name"].Value)];

    [GeneratedRegex(@"--filter-class (?<name>[\w.]+)")]
    private static partial Regex FilterClass();
}
