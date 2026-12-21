using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Positive and negative unit and CLI tests for Codebelt caller workflow naming conventions
/// (<c>validate-workflows</c>).
/// </summary>
public sealed class WorkflowConventionsTest : Test
{
    public WorkflowConventionsTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void ValidateFiles_ShouldAcceptConformingCallerWorkflowAndPreservedExternalOrSharedContracts()
    {
        const string yaml = """
            name: Reference Verification
            on:
              workflow_dispatch:
                inputs:
                  run-mac-tests:
                    type: boolean
                    default: false
                  source-run-id:
                    type: string
                    required: true
              workflow_call:
                inputs:
                  analysis-branch:
                    type: string
                    default: ''
                outputs:
                  package-ids:
                    description: Verified package IDs
                    value: ${{ jobs.release_preflight.outputs.package-ids }}
            env:
              DOTNET_NOLOGO: 'true'
              CONNECTIONSTRINGS__ADVENTUREWORKS: Server=localhost
            jobs:
              release_preflight:
                runs-on: ubuntu-26.04
                outputs:
                  commit-sha: ${{ steps.resolve-meta.outputs.commit-sha }}
                  package-ids: ${{ steps.resolve-meta.outputs.package-ids }}
                steps:
                  - id: resolve-meta
                    env:
                      RELEASE_TAG: ${{ github.ref_name }}
                    run: |
                      {
                        echo "commit-sha=$GITHUB_SHA"
                        echo "package-ids=Codebelt.Example"
                      } >> "$GITHUB_OUTPUT"
                  - name: Download key via shared Codebelt camelCase contract
                    uses: codebeltnet/gcp-download-file@v1
                    with:
                      serviceAccountKey: ${{ secrets.GCP_TOKEN }}
                      bucketName: ${{ secrets.GCP_BUCKETNAME }}
                      objectName: example.snk
                  - name: Install .NET via shared Codebelt camelCase contract
                    uses: codebeltnet/install-dotnet@v3
                    with:
                      versionPrecision: patch
                  - name: Third-party snake_case contract preserved
                    uses: ossf/scorecard-action@v2
                    with:
                      results_file: results.sarif
                      publish_results: true
              local_verify:
                needs: [release_preflight]
                uses: ./.github/workflows/verify.yml
                with:
                  analysis-branch: main
                  run-mac-tests: true
              sonarcloud:
                needs: [release_preflight]
                uses: codebeltnet/jobs-sonarcloud/.github/workflows/default.yml@v3
                with:
                  organization: geekle
                  projectKey: Cuemon
                  coverage-mode: normalized
              publish_nuget:
                needs: [local_verify]
                runs-on: ubuntu-26.04
                environment: nuget-org
                steps:
                  - run: echo publish
              promote_docfx_image:
                needs: [publish_nuget]
                runs-on: ubuntu-26.04
                environment:
                  name: codebelt-net
                steps:
                  - run: echo promote
            """;

        var report = WorkflowConventionsValidator.ValidateFiles([("verify.yml", yaml)]);
        Assert.True(report.Passed, string.Join('\n', report.Violations.Select(v => $"{v.File}:{v.Line} [{v.Rule}] {v.Message}")));
        Assert.Empty(report.Violations);
    }

    [Fact]
    public void ValidateFiles_ShouldRejectViolationsAcrossAllSevenCallerNamingCategories()
    {
        const string yaml = """
            name: Nonconforming Flow
            on:
              workflow_dispatch:
                inputs:
                  source_run_id:
                    type: string
              workflow_call:
                inputs:
                  runMacTests:
                    type: boolean
                outputs:
                  package_ids:
                    value: ${{ jobs.docker-build.outputs.commit_sha }}
            env:
              lower_var: '1'
            jobs:
              docker-build:
                runs-on: ubuntu-26.04
                environment: Production
                env:
                  camelVar: '2'
                outputs:
                  commit_sha: ${{ steps.resolve_meta.outputs.bad_output }}
                steps:
                  - id: resolve_meta
                    env:
                      kebab-var: '3'
                    run: |
                      echo "bad_output=123" >> "$GITHUB_OUTPUT"
                  - name: Bad shared Codebelt snake_case argument
                    uses: codebeltnet/docfx-oci-build@v1
                    with:
                      output_path: out.tar
              local_call:
                uses: ./.github/workflows/verify.yml
                with:
                  projectKey: local-camel-disallowed
                  environment: NuGet.org
            """;

        var report = WorkflowConventionsValidator.ValidateFiles([("bad.yml", yaml)]);
        Assert.False(report.Passed);

        void ExpectViolation(string rule, string identifier) =>
            Assert.Contains(report.Violations, v => v.Rule == rule && v.Identifier == identifier);

        ExpectViolation("job_id_naming", "docker-build");
        ExpectViolation("step_id_naming", "resolve_meta");
        ExpectViolation("input_naming", "source_run_id");
        ExpectViolation("input_naming", "runMacTests");
        ExpectViolation("output_naming", "package_ids");
        ExpectViolation("output_naming", "commit_sha");
        ExpectViolation("output_naming", "bad_output");
        ExpectViolation("named_argument_naming", "output_path");
        ExpectViolation("named_argument_naming", "projectKey");
        ExpectViolation("environment_naming", "Production");
        ExpectViolation("environment_naming", "NuGet.org");
        ExpectViolation("env_var_naming", "lower_var");
        ExpectViolation("env_var_naming", "camelVar");
        ExpectViolation("env_var_naming", "kebab-var");
    }

    [Fact]
    public void ValidateFiles_ShouldReportInvalidYamlWithoutThrowing()
    {
        const string broken = "name: Broken\non:\n  push: [\n";
        var report = WorkflowConventionsValidator.ValidateFiles([("broken.yml", broken)]);
        Assert.False(report.Passed);
        Assert.Contains(report.Violations, v => v.Rule == "yaml_parse_error");
    }

    [Fact]
    public void ValidateFiles_ShouldRejectArbitraryCamelCaseOnCodebeltTargetsAndPreserveLegacyDispatchCompatibility()
    {
        const string arbitraryCodebeltCamelCase = """
            name: Strict Shared Contract Check
            on:
              workflow_dispatch:
            jobs:
              check_contracts:
                runs-on: ubuntu-26.04
                steps:
                  - name: Arbitrary camelCase on newer Codebelt action must fail
                    uses: codebeltnet/docfx-oci-build@v1
                    with:
                      outputPath: out.tar
                  - name: Unlisted camelCase on legacy Codebelt action must fail
                    uses: codebeltnet/install-dotnet@v3
                    with:
                      versionPrecision: patch
                      arbitraryFlag: true
              build_call:
                uses: codebeltnet/jobs-dotnet-build/.github/workflows/default.yml@v3
                with:
                  projectKey: wrong-target-for-projectKey
            """;

        var report = WorkflowConventionsValidator.ValidateFiles([("strict.yml", arbitraryCodebeltCamelCase)]);
        Assert.False(report.Passed);
        Assert.Equal(3, report.Violations.Count);
        Assert.Contains(report.Violations, v => v.Rule == "named_argument_naming" && v.Identifier == "outputPath" && v.Message.Contains("codebeltnet/docfx-oci-build@v1", StringComparison.Ordinal));
        Assert.Contains(report.Violations, v => v.Rule == "named_argument_naming" && v.Identifier == "arbitraryFlag" && v.Message.Contains("codebeltnet/install-dotnet@v3", StringComparison.Ordinal));
        Assert.Contains(report.Violations, v => v.Rule == "named_argument_naming" && v.Identifier == "projectKey" && v.Message.Contains("codebeltnet/jobs-dotnet-build/.github/workflows/default.yml@v3", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Violations, v => v.Identifier == "versionPrecision");

        // Legacy repository_dispatch payload fallback keys inside run scripts (e.g. service-update.yml) remain valid.
        const string legacyDispatchCompatibility = """
            name: Service Update
            on:
              repository_dispatch:
                types: [downstream-service-update]
              workflow_dispatch:
                inputs:
                  source-repo:
                    type: string
                  source-version:
                    type: string
            jobs:
              service_update:
                runs-on: ubuntu-26.04
                steps:
                  - id: resolve-payload
                    env:
                      SOURCE_REPO: ${{ github.event.client_payload['source-repo'] || github.event.client_payload.source_repo || inputs.source-repo }}
                      SOURCE_VERSION: ${{ github.event.client_payload['source-version'] || github.event.client_payload.source_version || inputs.source-version }}
                    run: |
                      {
                        echo "source-repo=$SOURCE_REPO"
                        echo "source-version=$SOURCE_VERSION"
                      } >> "$GITHUB_OUTPUT"
            """;

        var dispatchReport = WorkflowConventionsValidator.ValidateFiles([("service-update.yml", legacyDispatchCompatibility)]);
        Assert.True(dispatchReport.Passed, string.Join('\n', dispatchReport.Violations.Select(v => $"{v.File}:{v.Line} [{v.Rule}] {v.Message}")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CliCommand_ShouldValidateDirectoriesEmitJsonAndReturnExpectedExitCodes()
    {
        using var temp = new TempDirectory();
        var workflowsDir = Path.Combine(temp.Path, ".github", "workflows");
        Directory.CreateDirectory(workflowsDir);

        File.WriteAllText(Path.Combine(workflowsDir, "pr.yml"), """
            name: PR Flow
            on:
              pull_request:
                branches: [main]
            jobs:
              pr_quality_gate:
                runs-on: ubuntu-26.04
                steps:
                  - id: check-gate
                    env:
                      GATE_STATUS: ok
                    run: echo "$GATE_STATUS"
            """);

        var passResult = await RunCliAsync(["validate-workflows", "--repo-root", temp.Path, "--json", "--quiet"]);
        Assert.Equal(0, passResult.Code);
        var passJson = JsonNode.Parse(passResult.Output)!.AsObject();
        Assert.True(passJson["passed"]!.GetValue<bool>());
        Assert.Equal(1, passJson["file_count"]!.GetValue<int>());
        Assert.Equal(0, passJson["violation_count"]!.GetValue<int>());

        var badFile = Path.Combine(workflowsDir, "bad.yml");
        File.WriteAllText(badFile, """
            name: Bad Flow
            on:
              workflow_dispatch:
            jobs:
              bad-job:
                runs-on: ubuntu-26.04
                environment: Production
                steps:
                  - run: echo bad
            """);

        var failResult = await RunCliAsync(["validate-workflows", "--path", Path.Combine(workflowsDir, "pr.yml"), "--path", badFile, "--json", "--quiet"]);
        Assert.Equal(1, failResult.Code);
        var failJson = JsonNode.Parse(failResult.Output)!.AsObject();
        Assert.False(failJson["passed"]!.GetValue<bool>());
        Assert.Equal(2, failJson["file_count"]!.GetValue<int>());
        Assert.Equal(2, failJson["violation_count"]!.GetValue<int>());

        // Cover human-readable output (pass and fail), directory --path, duplicate --path deduplication, --help, invalid options, and missing paths.
        var humanPass = await RunCliAsync(["validate-workflows", "--path", Path.Combine(workflowsDir, "pr.yml"), "--path", Path.Combine(workflowsDir, "pr.yml"), "--quiet"]);
        Assert.Equal(0, humanPass.Code);
        Assert.Contains("PASS: 1 workflow file(s)", humanPass.Output, StringComparison.Ordinal);

        var humanFail = await RunCliAsync(["validate-workflows", "--path", workflowsDir, "--quiet"]);
        Assert.Equal(1, humanFail.Code);
        Assert.Contains("[job_id_naming]", humanFail.Output, StringComparison.Ordinal);
        Assert.Contains("[environment_naming]", humanFail.Output, StringComparison.Ordinal);

        var helpResult = await RunCliAsync(["validate-workflows", "--help"]);
        Assert.Equal(0, helpResult.Code);

        var badOption = await RunCliAsync(["validate-workflows", "--unknown-flag"]);
        Assert.Equal(2, badOption.Code);

        using var emptyTemp = new TempDirectory();
        var missingWorkflowsDir = await RunCliAsync(["validate-workflows", "--repo-root", emptyTemp.Path, "--quiet"]);
        Assert.Equal(2, missingWorkflowsDir.Code);

        var missingExplicitPath = await RunCliAsync(["validate-workflows", "--path", Path.Combine(emptyTemp.Path, "does-not-exist.yml"), "--quiet"]);
        Assert.Equal(2, missingExplicitPath.Code);
    }

    [Fact]
    public void ValidateDirectoryAndEdgeCases_ShouldHandleEmptyNonExistentDynamicEnvAndNonOutputBlocks()
    {
        using var temp = new TempDirectory();
        var missingReport = WorkflowConventionsValidator.ValidateDirectory(Path.Combine(temp.Path, "nope"));
        Assert.True(missingReport.Passed);
        Assert.Empty(missingReport.CheckedFiles);

        var wfPath = Path.Combine(temp.Path, "edge.yml");
        File.WriteAllText(wfPath, """
            name: Edge Cases
            on:
              workflow_dispatch:
            jobs:
              edge_job:
                runs-on: ubuntu-26.04
                environment: ${{ inputs.target-env }}
                steps:
                  - run: |
                      {
                        echo "not_an_output=1"
                      }
                      echo "real-output=2" >> "$GITHUB_OUTPUT"
                      {
                        # unclosed brace test for helper boundary
                        echo "plain"
              blank_env:
                runs-on: ubuntu-26.04
                environment: ''
                steps:
                  - uses: codebeltnet/install-dotnet@v3
                  - run: echo ok
            """);
        File.WriteAllText(Path.Combine(temp.Path, "empty.yaml"), "");
        File.WriteAllText(Path.Combine(temp.Path, "ignored.txt"), "not a workflow");

        var dirReport = WorkflowConventionsValidator.ValidateDirectory(temp.Path);
        Assert.True(dirReport.Passed, string.Join('\n', dirReport.Violations.Select(v => v.Message)));
        Assert.Equal(2, dirReport.CheckedFiles.Count);
    }

    private static async Task<Git.Result> RunCliAsync(string[] arguments)
    {
        var command = AgenticCli.Command(arguments[0]);
        var startInfo = Git.CreateStartInfo(
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet",
            SkillScript.RepositoryRoot,
            [.. command, .. arguments[1..]]);
        return await Git.RunProcessAsync(startInfo, TestContext.Current.CancellationToken);
    }
}
