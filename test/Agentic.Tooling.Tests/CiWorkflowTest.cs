using System.IO.Enumeration;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The CI workflow schedules every deterministic validation suite exactly once, runs the Windows-specific process
/// ownership tests and the ARM64 file-based app tests on their own runners, runs SonarCloud and Codecov in parallel
/// for trusted pull requests, and gates the required check on all of them.
/// </summary>
public sealed partial class CiWorkflowTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string WorkflowPath = Path.Combine(SkillScript.RepositoryRoot, ".github", "workflows", "verify.yml");
    private static readonly string CodecovConfigPath = Path.Combine(SkillScript.RepositoryRoot, ".github", "codecov.yml");

    private const string VisitedClass = """
        <Classes><Class><Methods><Method><SequencePoints><SequencePoint vc="1" /></SequencePoints></Method></Methods></Class></Classes>
        """;
    private const string OpenCoverReport = $"""
        <CoverageSession><Modules>
          <Module><ModuleName>agentic</ModuleName>{VisitedClass}</Module>
          <Module><ModuleName>agentic-tooling</ModuleName>{VisitedClass}</Module>
        </Modules></CoverageSession>
        """;
    private const string JUnitReport = "<testsuites><testsuite><testcase name=\"passes\" /></testsuite></testsuites>";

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
        Assert.Contains("Agentic.Tooling.Tests.UnversionedContributorPackageTest", classes);
        Assert.Contains("Agentic.Tooling.Tests.ContributorCliRenewalTest", classes);
        Assert.Contains("needs: init", job, StringComparison.Ordinal);
        Assert.Contains("build-switches: -p:MinVerVersionOverride=${{ needs.init.outputs.version }}", job, StringComparison.Ordinal);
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
        Assert.Contains("needs: [init, validate, validate-windows, validate-arm64, contributor-package, sonarcloud, codecov]", gate, StringComparison.Ordinal);
        foreach (var job in new[] { "init", "validate", "validate-windows", "validate-arm64", "contributor-package" })
        {
            Assert.Contains("needs." + job + ".result }}\" = success", gate, StringComparison.Ordinal);
        }

        // Every trusted pull request needs both SonarCloud and Codecov to succeed; every other run must have skipped both.
        Assert.Contains("test \"${{ needs.sonarcloud.result }}\" = \"${{ needs.init.outputs.run-privileged-jobs == 'true' && 'success' || 'skipped' }}\"", gate, StringComparison.Ordinal);
        Assert.Contains("test \"${{ needs.codecov.result }}\" = \"${{ needs.init.outputs.run-privileged-jobs == 'true' && 'success' || 'skipped' }}\"", gate, StringComparison.Ordinal);
        Assert.DoesNotContain("run-sonarcloud", Workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("continue-on-error", Workflow, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pull_request", "codebeltnet/agentic", "codebeltnet/agentic", "gimlichael", true)]
    [InlineData("pull_request", "contributor/agentic", "codebeltnet/agentic", "contributor", false)]
    [InlineData("pull_request", "codebeltnet/agentic", "codebeltnet/agentic", "dependabot[bot]", false)]
    [InlineData("push", "", "codebeltnet/agentic", "gimlichael", false)]
    public void PrivilegedJobsDecision_ShouldAllowOnlyTrustedPullRequests(string eventName, string headRepo, string repository, string actor, bool expected)
    {
        var init = Job("init");
        const string expression = "github.event_name == 'pull_request' && github.event.pull_request.head.repo.full_name == github.repository && github.actor != 'dependabot[bot]'";
        Assert.Contains($"RUN_PRIVILEGED_JOBS: ${{{{ {expression} }}}}", init, StringComparison.Ordinal);
        Assert.Contains("run-privileged-jobs: ${{ steps.vars.outputs.run-privileged-jobs }}", init, StringComparison.Ordinal);

        var actual = EvaluatePrivilegedJobsExpression(expression, eventName, headRepo, repository, actor);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(true, "success", "success", "success", true)]
    [InlineData(true, "success", "failure", "success", false)]
    [InlineData(true, "success", "cancelled", "success", false)]
    [InlineData(true, "success", "skipped", "success", false)]
    [InlineData(true, "success", "success", "failure", false)]
    [InlineData(true, "success", "success", "cancelled", false)]
    [InlineData(true, "success", "success", "skipped", false)]
    [InlineData(true, "failure", "success", "success", false)]
    [InlineData(true, "cancelled", "success", "success", false)]
    [InlineData(true, "skipped", "success", "success", false)]
    [InlineData(false, "success", "skipped", "skipped", true)]
    [InlineData(false, "success", "success", "skipped", false)]
    [InlineData(false, "success", "failure", "skipped", false)]
    [InlineData(false, "success", "cancelled", "skipped", false)]
    [InlineData(false, "success", "skipped", "success", false)]
    [InlineData(false, "success", "skipped", "failure", false)]
    [InlineData(false, "success", "skipped", "cancelled", false)]
    [InlineData(false, "failure", "skipped", "skipped", false)]
    public void QualityGate_ShouldEvaluateTrustedAndUntrustedOutcomes(bool runPrivilegedJobs, string validateResult, string sonarResult, string codecovResult, bool expectedPass)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["init"] = "success",
            ["validate"] = validateResult,
            ["validate-windows"] = "success",
            ["validate-arm64"] = "success",
            ["contributor-package"] = "success",
            ["sonarcloud"] = sonarResult,
            ["codecov"] = codecovResult,
        };

        var actualPass = EvaluateQualityGate(Job("quality-gate"), runPrivilegedJobs, results);
        Assert.Equal(expectedPass, actualPass);
    }

    [Fact]
    public void SonarCloud_ShouldAnalyzeTheCliWithTheCoverageOfTheValidateSuites()
    {
        var job = Job("sonarcloud", ReadWorkflow("sonarcloud.yml"));
        Assert.Contains("uses: codebeltnet/jobs-sonarcloud/.github/workflows/default.yml@v3", job, StringComparison.Ordinal);
        Assert.Contains("organization: geekle", job, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^\s+projectKey: codebelt_agentic\s*$", job);
        Assert.Contains("configuration: Debug", job, StringComparison.Ordinal);
        Assert.Contains("projects: src/Codebelt.Agentic.Cli/Codebelt.Agentic.Cli.csproj", job, StringComparison.Ordinal);
        Assert.Contains("-d:sonar.scanner.scanAll=false", job, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^\s+coverage-mode: normalized\s*$", job);
    }

    [Fact]
    public void Artifacts_ShouldKeepTestExecutionReportsOutOfTheCoverageThatAnalysisServicesDownload()
    {
        // The pattern both shared integrations (sonarcloud-scan and codecov-scan) download by.
        const string discoveryPattern = "TestResults*";
        const string resultsRoot = "${{ runner.temp }}/TestResults/";
        string[] reports = ["coverage.opencover.20261222.xml", "Agentic.Tooling.Tests.trx", "Agentic.Tooling.Tests.junit.xml"];

        // Normalized SonarCloud coverage rejects a report that is not below a target framework directory in its artifact.
        Assert.Matches(@"(?m)^\s+AGENTIC_TEST_RESULTS: \$\{\{ runner\.temp \}\}/TestResults/net10\.0\s*$", Job("validate"));
        var uploads = GetSequence(GetMap(GetJobs(LoadWorkflowYaml("verify.yml")), "validate"), "steps")
            .Where(step => ScalarValue(GetNode(step, "uses")).StartsWith("actions/upload-artifact@", StringComparison.Ordinal))
            .ToArray();
        Assert.All(uploads, upload => Assert.Equal("matrix.name == 'docfx' || matrix.name == 'tooling'", ScalarValue(GetNode(upload, "if"))));

        var discovered = uploads.ToLookup(upload => FileSystemName.MatchesSimpleExpression(discoveryPattern, ArtifactName(upload)));
        var coverage = Assert.Single(discovered[true]);
        Assert.Equal(["coverage.opencover.20261222.xml"], Uploaded(coverage));
        Assert.Equal("error", ScalarValue(GetNode(GetMap(coverage, "with"), "if-no-files-found")));

        var execution = Assert.Single(discovered[false]);
        Assert.Contains("${{ matrix.name }}", ArtifactName(execution), StringComparison.Ordinal);
        Assert.Equal(["Agentic.Tooling.Tests.trx", "Agentic.Tooling.Tests.junit.xml"], Uploaded(execution));

        static string ArtifactName(YamlNode upload) => ScalarValue(GetNode(GetMap(upload, "with"), "name"));

        string[] Uploaded(YamlNode upload)
        {
            var patterns = ScalarValue(GetNode(GetMap(upload, "with"), "path")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.All(patterns, pattern => Assert.StartsWith(resultsRoot, pattern, StringComparison.Ordinal));
            return [.. reports.Where(report => patterns.Any(pattern => FileSystemName.MatchesSimpleExpression(Path.GetFileName(pattern), report)))];
        }
    }

    [Fact]
    public void HostSpecificTests_ShouldRunThroughTheSharedWorkflowThatReportsCoverage()
    {
        var jobs = GetJobs(LoadWorkflowYaml("verify.yml"));
        foreach (var name in new[] { "validate-windows", "validate-arm64" })
        {
            var job = GetMap(jobs, name);
            Assert.Equal("codebeltnet/jobs-dotnet-test/.github/workflows/default.yml@v3", ScalarValue(GetNode(job, "uses")));
            var with = GetMap(job, "with");
            Assert.True(File.Exists(Path.Combine(SkillScript.RepositoryRoot, ScalarValue(GetNode(with, "projects")))));
            Assert.Equal("true", ScalarValue(GetNode(with, "restore")));
            Assert.Equal("true", ScalarValue(GetNode(with, "build")));
        }

        // A hand-written test step would silently drop coverage and the shared reporting.
        Assert.DoesNotContain("dotnet test ", Workflow, StringComparison.Ordinal);

        // The shared action reads the test runner from the repository root only, and falls back to VSTest without it.
        var globalJson = JsonNode.Parse(File.ReadAllText(Path.Combine(SkillScript.RepositoryRoot, "global.json")));
        Assert.Equal("Microsoft.Testing.Platform", globalJson?["test"]?["runner"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("verify.yml")]
    [InlineData("release.yml")]
    public void Codecov_ShouldReportCoverageAloneThroughTheSharedWorkflowWithOidc(string file)
    {
        var config = LoadYaml(CodecovConfigPath);
        Assert.Contains("test", GetSequence(config, "ignore").Select(ScalarValue));
        Assert.Null(GetNode(config, "coverage"));
        Assert.Null(GetNode(config, "status"));

        var job = GetMap(GetJobs(LoadWorkflowYaml(file)), "codecov");
        Assert.Equal("codebeltnet/jobs-codecov/.github/workflows/default.yml@v1", ScalarValue(GetNode(job, "uses")));
        Assert.Null(GetNode(job, "secrets"));

        var with = GetMap(job, "with");
        Assert.Equal("codebeltnet/agentic", ScalarValue(GetNode(with, "repository")));
        Assert.Equal(".github/codecov.yml", ScalarValue(GetNode(with, "configuration")));
        Assert.Equal("true", ScalarValue(GetNode(with, "use-oidc")));
        Assert.Equal("false", ScalarValue(GetNode(with, "upload-test-results")));
        Assert.Equal("true", ScalarValue(GetNode(with, "fail-on-error")));
    }

    [Fact]
    public void OidcPermissions_ShouldBeJobScopedAndPropagatedOnlyThroughCodecovAndPublishChains()
    {
        var expectedOidcJobs = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["pr.yml"] = ["verification"],
            ["verify.yml"] = ["codecov"],
            ["release.yml"] = ["validate", "publish", "codecov"],
            ["sonarcloud.yml"] = [],
        };

        foreach (var (file, expectedJobs) in expectedOidcJobs)
        {
            var raw = ReadWorkflow(file);
            Assert.DoesNotContain("CODECOV_TOKEN", raw, StringComparison.Ordinal);

            var root = LoadWorkflowYaml(file);
            var rootPermissions = GetMap(root, "permissions");
            Assert.Equal("read", ScalarValue(GetNode(rootPermissions, "contents")));
            Assert.Null(GetNode(rootPermissions, "id-token"));

            var jobs = GetJobs(root);
            var oidcJobs = new List<string>();
            foreach (var (jobNameNode, jobNode) in jobs.Children)
            {
                var jobName = ScalarValue(jobNameNode);
                var permissions = GetNode(jobNode, "permissions") as YamlMappingNode;
                if (permissions is null)
                {
                    continue;
                }

                var idToken = ScalarValue(GetNode(permissions, "id-token"));
                if (idToken.Length > 0)
                {
                    Assert.Equal("write", idToken);
                    Assert.Equal("read", ScalarValue(GetNode(permissions, "contents")));
                    oidcJobs.Add(jobName);
                }
            }

            Assert.Equal(expectedJobs.Order(StringComparer.Ordinal), oidcJobs.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void PrivilegedIntegrations_ShouldRunInParallelForTrustedPullRequestsAndAfterPublishingForReleases()
    {
        var verifyRoot = LoadWorkflowYaml("verify.yml");
        var verifySecrets = GetMap(GetMap(GetMap(verifyRoot, "on"), "workflow_call"), "secrets");
        Assert.Equal(["SONAR_TOKEN"], verifySecrets.Children.Keys.Select(ScalarValue));
        Assert.Equal("false", ScalarValue(GetNode(GetMap(verifySecrets, "SONAR_TOKEN"), "required")));

        var verifyJobs = GetJobs(verifyRoot);
        var prSonar = GetMap(verifyJobs, "sonarcloud");
        Assert.Equal("./.github/workflows/sonarcloud.yml", ScalarValue(GetNode(prSonar, "uses")));
        Assert.Equal("needs.init.outputs.run-privileged-jobs == 'true'", ScalarValue(GetNode(prSonar, "if")));
        Assert.Equal(["init", "validate", "validate-windows", "validate-arm64"], GetNeeds(prSonar));
        Assert.Equal("${{ secrets.SONAR_TOKEN }}", ScalarValue(GetNode(GetMap(prSonar, "secrets"), "SONAR_TOKEN")));

        var prCodecov = GetMap(verifyJobs, "codecov");
        Assert.Equal("needs.init.outputs.run-privileged-jobs == 'true'", ScalarValue(GetNode(prCodecov, "if")));
        Assert.Equal(["init", "validate", "validate-windows", "validate-arm64"], GetNeeds(prCodecov));
        // Without a reporting identity, Codecov detects the pull request's branch and commit.
        Assert.All(new[] { "ref", "branch", "commit" }, input => Assert.Null(GetNode(GetMap(prCodecov, "with"), input)));

        var prVerification = GetMap(GetJobs(LoadWorkflowYaml("pr.yml")), "verification");
        Assert.Equal(["SONAR_TOKEN"], GetMap(prVerification, "secrets").Children.Keys.Select(ScalarValue));
        Assert.Equal("${{ secrets.SONAR_TOKEN }}", ScalarValue(GetNode(GetMap(prVerification, "secrets"), "SONAR_TOKEN")));

        var releaseJobs = GetJobs(LoadWorkflowYaml("release.yml"));
        var releaseSonar = GetMap(releaseJobs, "sonarcloud");
        Assert.Equal("./.github/workflows/sonarcloud.yml", ScalarValue(GetNode(releaseSonar, "uses")));
        Assert.Equal(["preflight", "validate", "publish"], GetNeeds(releaseSonar));
        Assert.Equal("main", ScalarValue(GetNode(GetMap(releaseSonar, "with"), "branch")));
        Assert.Equal("${{ github.sha }}", ScalarValue(GetNode(GetMap(releaseSonar, "with"), "revision")));
        Assert.Equal("${{ secrets.SONAR_TOKEN }}", ScalarValue(GetNode(GetMap(releaseSonar, "secrets"), "SONAR_TOKEN")));

        var releaseCodecov = GetMap(releaseJobs, "codecov");
        Assert.Equal(["preflight", "validate", "publish"], GetNeeds(releaseCodecov));
        var releaseCodecovWith = GetMap(releaseCodecov, "with");
        Assert.Equal("${{ github.sha }}", ScalarValue(GetNode(releaseCodecovWith, "ref")));
        Assert.Equal("main", ScalarValue(GetNode(releaseCodecovWith, "branch")));
        Assert.Equal("${{ github.sha }}", ScalarValue(GetNode(releaseCodecovWith, "commit")));

        Assert.Null(GetNode(GetMap(releaseJobs, "validate"), "secrets"));

        // Neither publishing nor post-publish verification/drafting waits on SonarCloud or Codecov.
        foreach (var downstream in new[] { "publish", "smoke", "draft" })
        {
            var needs = GetNeeds(GetMap(releaseJobs, downstream));
            Assert.DoesNotContain("sonarcloud", needs);
            Assert.DoesNotContain("codecov", needs);
        }
    }

    [Fact]
    public void Coverage_ShouldBeCollectedOnlyWhenAResultsDirectoryIsSet()
    {
        Assert.Empty(RepositoryValidation.CoverageArguments(null));
        Assert.Empty(RepositoryValidation.CoverageArguments(""));
        Assert.Equal(["--results-directory", "results", "--", "--coverlet", "--coverlet-output-format", "opencover", "--report-xunit-trx", "--report-xunit-junit"], RepositoryValidation.CoverageArguments("results"));
    }

    [Fact]
    public void OpenCoverReports_ShouldOnlyCountReportsFromTheCurrentRun()
    {
        using var temp = new TempDirectory();
        const string project = "Agentic.Tooling.Tests";
        var previous = Directory.CreateDirectory(RepositoryValidation.TestRunDirectory(temp.Path, project)!);
        var report = Path.Combine(previous.FullName, "coverage.opencover.xml");
        File.WriteAllText(report, OpenCoverReport);

        var current = Directory.CreateDirectory(RepositoryValidation.TestRunDirectory(temp.Path, project)!);
        Assert.Equal(temp.Path, current.Parent!.FullName);
        Assert.Throws<InvalidDataException>(() => RepositoryValidation.RequireOpenCoverReports(current.FullName));

        File.WriteAllText(report, "<CoverageSession><Modules /></CoverageSession>");
        File.WriteAllText(Path.Combine(current.FullName, "coverage.opencover.xml"), OpenCoverReport);
        RepositoryValidation.RequireOpenCoverReports(current.FullName);
    }

    [Fact]
    public void OpenCoverReports_ShouldBeAcceptedBesideTestExecutionReports()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.File("coverage.opencover.xml"), OpenCoverReport);
        File.WriteAllText(temp.File("run.junit.xml"), JUnitReport);

        RepositoryValidation.RequireOpenCoverReports(temp.Path);
    }

    [Theory]
    [InlineData(">agentic<", ">unrelated<")]
    [InlineData("agentic-tooling", "unrelated")]
    [InlineData("vc=\"1\"", "vc=\"0\"")]
    [InlineData("</CoverageSession>", "")]
    public void OpenCoverReports_ShouldRequireACompleteReportWithProductionHits(string original, string replacement)
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.File("coverage.opencover.xml"), OpenCoverReport.Replace(original, replacement, StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => RepositoryValidation.RequireOpenCoverReports(temp.Path));
    }

    [Theory]
    [InlineData("coverage.opencover.xml", "")]
    [InlineData("coverage.opencover.xml", "<CoverageSession><Modules /></CoverageSession>")]
    [InlineData("coverage.opencover.xml", "<CoverageSession><Modules>")]
    [InlineData("opencover.junit.xml", JUnitReport)]
    public void OpenCoverReports_ShouldBeRejectedWhenAnyHoldsNoCoverage(string name, string content)
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.File("valid.opencover.xml"), OpenCoverReport);
        File.WriteAllText(temp.File(name), content);

        var failure = Assert.Throws<InvalidDataException>(() => RepositoryValidation.RequireOpenCoverReports(temp.Path));
        Assert.Contains(name, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenCoverReports_ShouldBeRequiredEvenWhenTestExecutionReportsExist()
    {
        using var temp = new TempDirectory();
        Assert.Throws<InvalidDataException>(() => RepositoryValidation.RequireOpenCoverReports(temp.File("missing")));

        File.WriteAllText(temp.File("run.trx"), "<TestRun />");
        File.WriteAllText(temp.File("run.junit.xml"), JUnitReport);
        var failure = Assert.Throws<InvalidDataException>(() => RepositoryValidation.RequireOpenCoverReports(temp.Path));
        Assert.Contains(temp.Path, failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The gate compares what every test job recorded. A failed or cancelled job uploads no report, so its result is checked
    /// first, and a step without a condition of its own does not run after that check has failed.
    /// </summary>
    [Fact]
    public void QualityGate_ShouldCompareTheReportsOfEveryTestJobAfterTheirResults()
    {
        var jobs = GetJobs(LoadWorkflowYaml("verify.yml"));
        var steps = GetSequence(GetMap(jobs, "quality-gate"), "steps").ToArray();
        Assert.Contains("needs.validate-windows.result", ScalarValue(GetNode(steps[0], "run")), StringComparison.Ordinal);
        Assert.All(steps, step => Assert.Null(GetNode(step, "if")));

        var download = GetMap(steps.Single(step => ScalarValue(GetNode(step, "uses")).StartsWith("actions/download-artifact@", StringComparison.Ordinal)), "with");
        var command = ScalarValue(GetNode(steps[^1], "run"));
        Assert.Contains(" verify-test-execution ", command, StringComparison.Ordinal);
        Assert.Equal("${{ runner.temp }}/" + Regex.Match(command, "--results \"\\$RUNNER_TEMP/([\\w-]+)\"").Groups[1].Value, ScalarValue(GetNode(download, "path")));

        // The names under which this workflow and the shared test workflow upload the reports.
        var expected = SuiteMatrix.Load(WorkflowPath).Where(entry => entry.Suite != "Templates").Select(entry => $"TestExecution-{entry.Name}")
            .Concat(jobs.Children.Values.Where(job => ScalarValue(GetNode(job, "uses")).StartsWith("codebeltnet/jobs-dotnet-test/", StringComparison.Ordinal)).Select(job =>
            {
                var with = GetMap(job, "with");
                var host = ScalarValue(GetNode(with, "runs-on"));
                return $"TestResults-{ScalarValue(GetNode(with, "configuration"))}-{(host.StartsWith("windows", StringComparison.Ordinal) ? "Windows" : "Linux")}-{(host.EndsWith("-arm", StringComparison.Ordinal) ? "ARM64-" : string.Empty)}";
            }));
        var artifacts = Regex.Matches(command, @"--artifact ([\w-]+)").Select(match => match.Groups[1].Value).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), artifacts.Order(StringComparer.Ordinal));
        Assert.All(artifacts, artifact => Assert.True(FileSystemName.MatchesSimpleExpression(ScalarValue(GetNode(download, "pattern")), artifact)));
    }

    [Fact]
    public void BothFlows_ShouldCallSharedVerification()
    {
        const string call = "uses: ./.github/workflows/verify.yml";
        var pr = ReadWorkflow("pr.yml");
        var release = ReadWorkflow("release.yml");
        var sonarcloud = ReadWorkflow("sonarcloud.yml");
        Assert.Contains("workflow_call:", Workflow, StringComparison.Ordinal);
        Assert.Contains("pull_request:", pr, StringComparison.Ordinal);
        Assert.Contains(call, Job("verification", pr), StringComparison.Ordinal);
        Assert.Contains(call, Job("validate", release), StringComparison.Ordinal);
        Assert.Contains("needs: preflight", Job("validate", release), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(WorkflowPath)!, "deploy" + ".yml")));
        foreach (var flow in new[] { pr, Workflow, release, sonarcloud })
        {
            Assert.DoesNotContain("ubuntu-latest", flow, StringComparison.Ordinal);
            Assert.DoesNotContain("actions/checkout@", flow, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Runs the script of the release smoke test as it stands in the workflow. A native program stands in for the published
    /// CLI, because only a native program writes to the real stderr, and a retry ends the script instead of waiting.
    /// </summary>
    [Theory]
    [InlineData("1.2.3", "", 0, true)]
    [InlineData("1.2.3", "[WARN] agentic | a diagnostic", 0, true)]
    [InlineData("1.2.4", "", 0, false)]
    [InlineData("1.2.3-preview.1", "", 0, false)]
    [InlineData("1.2.3", "a failure", 1, false)]
    [Trait("Category", "Integration")]
    public async Task ReleaseSmoke_ShouldAcceptOnlyTheExactVersionOnStdoutWithExitCodeZero(string stdout, string stderr, int exitCode, bool isAccepted)
    {
        var step = GetSequence(GetMap(GetJobs(LoadWorkflowYaml("release.yml")), "smoke"), "steps").Single(node => ScalarValue(GetNode(node, "run")).Length > 0);
        Assert.Equal("pwsh", ScalarValue(GetNode(step, "shell")));
        using var temp = new TempDirectory();
        var diagnostic = stderr.Length > 0 ? $"--stderr '{stderr}'" : string.Empty;
        // GitHub Actions puts the same preference before every pwsh script.
        await File.WriteAllTextAsync(temp.File("smoke.ps1"), $$"""
            $ErrorActionPreference = 'stop'
            function dotnet { "$args" | Set-Content '{{temp.File("arguments.txt")}}'; & '{{FakeProcess.Executable}}' --stdout '{{stdout}}' {{diagnostic}} --exit {{exitCode}} }
            function Start-Sleep { "retry after $args"; exit 3 }
            {{ScalarValue(GetNode(step, "run"))}}
            """, TestContext.Current.CancellationToken);

        var result = await SkillScript.RunAsync("pwsh", ["-NoProfile", "-NonInteractive", "-File", temp.File("smoke.ps1")], temp.Path,
            new Dictionary<string, string> { ["VERSION"] = "1.2.3", ["RUNNER_TEMP"] = temp.Path }, TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == (isAccepted ? 0 : 3), result.Stdout + result.Stderr);
        Assert.Equal(!isAccepted, result.Stdout.Contains("retry after -Seconds 30", StringComparison.Ordinal));
        Assert.Contains(stderr, result.Stderr, StringComparison.Ordinal);
        Assert.Contains("Codebelt.Agentic.Cli@1.2.3", await File.ReadAllTextAsync(temp.File("arguments.txt"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    /// <summary>An ordinary branch name must pass, and the version that makes it pass must never reach a release.</summary>
    [Fact]
    public void DevelopmentVersion_ShouldServeVerificationAndNeverTheReleaseFlow()
    {
        const string command = "cli-development-version";
        Assert.Contains($"-- {command})", Job("init"), StringComparison.Ordinal);
        Assert.DoesNotContain("-- cli-version", Workflow, StringComparison.Ordinal);
        Assert.DoesNotContain(command, ReadWorkflow("release.yml"), StringComparison.Ordinal);

        // The suites resolve the same version themselves, so none of them waits for the initialization.
        var jobs = GetJobs(LoadWorkflowYaml("verify.yml"));
        Assert.All(new[] { "validate", "validate-arm64", "contributor-package" }, name => Assert.Null(GetNode(GetMap(jobs, name), "needs")));

        // The lifecycle check must see a build of the checkout run, not only an official package.
        Assert.Contains(@"\+local\.[0-9a-f]{12}$", Job("contributor-package"), StringComparison.Ordinal);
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

    private static bool EvaluatePrivilegedJobsExpression(string expression, string eventName, string headRepo, string repository, string actor)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["github.event_name"] = eventName,
            ["github.event.pull_request.head.repo.full_name"] = headRepo,
            ["github.repository"] = repository,
            ["github.actor"] = actor,
        };

        var clauses = expression.Split("&&", StringSplitOptions.TrimEntries);
        Assert.Equal(3, clauses.Length);
        foreach (var clause in clauses)
        {
            var match = ComparisonClause().Match(clause);
            Assert.True(match.Success, $"recognized boolean clause '{clause}'");
            var left = ResolveOperand(match.Groups["left"].Value, values);
            var right = ResolveOperand(match.Groups["right"].Value, values);
            var passed = match.Groups["op"].Value switch
            {
                "==" => string.Equals(left, right, StringComparison.Ordinal),
                "!=" => !string.Equals(left, right, StringComparison.Ordinal),
                _ => throw new InvalidOperationException($"Unsupported operator '{match.Groups["op"].Value}'."),
            };
            if (!passed)
            {
                return false;
            }
        }

        return true;

        static string ResolveOperand(string token, IReadOnlyDictionary<string, string> context) =>
            token.Length >= 2 && token[0] == '\'' && token[^1] == '\''
                ? token[1..^1]
                : context[token];
    }

    private static bool EvaluateQualityGate(string gateJob, bool runPrivilegedJobs, IReadOnlyDictionary<string, string> jobResults)
    {
        var lines = gateJob.Split('\n', StringSplitOptions.TrimEntries);
        var evaluated = 0;
        foreach (var line in lines)
        {
            if (!line.StartsWith("test ", StringComparison.Ordinal))
            {
                continue;
            }

            var match = GateTestLine().Match(line);
            Assert.True(match.Success, $"recognized quality-gate check '{line}'");
            evaluated++;

            var actual = jobResults[match.Groups["job"].Value];
            var expectedToken = match.Groups["expected"].Value;
            var expected = expectedToken switch
            {
                "success" => "success",
                "\"${{ needs.init.outputs.run-privileged-jobs == 'true' && 'success' || 'skipped' }}\"" => runPrivilegedJobs ? "success" : "skipped",
                _ => throw new InvalidOperationException($"Unsupported expected token '{expectedToken}'."),
            };
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                return false;
            }
        }

        Assert.Equal(7, evaluated);
        return true;
    }

    private static string ReadWorkflow(string file) => File.ReadAllText(Path.Combine(Path.GetDirectoryName(WorkflowPath)!, file));

    private static YamlMappingNode LoadWorkflowYaml(string file) => LoadYaml(Path.Combine(Path.GetDirectoryName(WorkflowPath)!, file));

    private static YamlMappingNode LoadYaml(string path)
    {
        var stream = new YamlStream();
        using var reader = File.OpenText(path);
        stream.Load(reader);
        return Assert.IsType<YamlMappingNode>(stream.Documents.Single().RootNode);
    }

    private static YamlNode? GetNode(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static YamlMappingNode GetMap(YamlNode? node, string key) =>
        Assert.IsType<YamlMappingNode>(GetNode(node, key));

    private static YamlSequenceNode GetSequence(YamlNode? node, string key) =>
        Assert.IsType<YamlSequenceNode>(GetNode(node, key));

    private static YamlMappingNode GetJobs(YamlMappingNode root) => GetMap(root, "jobs");

    private static string ScalarValue(YamlNode? node) => (node as YamlScalarNode)?.Value ?? string.Empty;

    private static string[] GetNeeds(YamlMappingNode job) => GetNode(job, "needs") switch
    {
        YamlScalarNode scalar => [scalar.Value ?? string.Empty],
        YamlSequenceNode seq => [.. seq.Select(ScalarValue)],
        _ => [],
    };

    private static string Job(string name, string? workflow = null)
    {
        var match = Regex.Match(workflow ?? Workflow, $@"(?ms)^  {Regex.Escape(name)}:\s*$(?<body>.*?)(?=^  [\w-]+:\s*$|\z)", RegexOptions.None, TimeSpan.FromSeconds(2));
        Assert.True(match.Success, $"the workflow defines the job '{name}'");
        return match.Groups["body"].Value;
    }

    private static string[] FilterClasses(string job) => [.. FilterClass().Matches(job).Select(match => match.Groups["name"].Value)];

    [GeneratedRegex(@"--filter-class (?<name>[\w.]+)")]
    private static partial Regex FilterClass();

    [GeneratedRegex(@"^(?<left>[\w.']+)\s+(?<op>==|!=)\s+(?<right>[\w.'\[\]-]+)$")]
    private static partial Regex ComparisonClause();

    [GeneratedRegex(@"^test ""\$\{\{ needs\.(?<job>[\w-]+)\.result \}\}"" = (?<expected>.+)$")]
    private static partial Regex GateTestLine();
}
