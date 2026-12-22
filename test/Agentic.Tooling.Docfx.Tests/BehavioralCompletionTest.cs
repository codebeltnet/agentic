using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal static class BehavioralTestSupport
{
    public static string FileSha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public static void SaveLedger(string path, JsonObject ledger)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ledger.ToJsonString(), new UTF8Encoding(false));
    }

    public static JsonObject CloneLedger(string path) =>
        JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    public static JsonObject FindExample(JsonObject ledger, string exampleId) =>
        ledger["examples"]!.AsArray().Single(e => e!["exampleId"]!.GetValue<string>() == exampleId)!.AsObject();

    public static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectory(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }
}

/// <summary>
/// Part 1 of behavioral completion contract (Scenarios 1-7, 9, 10): ledger missing/empty/unreviewed,
/// scope mismatch, transport-only rejection, executable source-only rejection, unavailable execution,
/// duplicate records, open findings, unverified transport, complete repair-csrun, byte-identical
/// already-correct pages, and stale source/claim/output-fence/dependency/implementation/recipe detection.
/// </summary>
public sealed class BehavioralCompletionContractTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task BehavioralCompletionContract_ShouldEnforceAllEvidenceStalenessAndClosureGatesAsync()
    {
        DocfxEnvironment.RequireDocfxCli();
        var ct = TestContext.Current.CancellationToken;
        using var repoDir = new TempDirectory();
        using var ledgerDir = new TempDirectory();
        var repo = repoDir.Path;

        repoDir.Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """);
        var csprojPath = repoDir.Write("src/Acme.Demo/Acme.Demo.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <Version>1.2.3</Version>
              </PropertyGroup>
            </Project>
            """);
        var calcImplPath = repoDir.Write("src/Acme.Demo/Calculator.cs", """
            namespace Acme.Demo;

            /// <summary>Performs simple arithmetic calculations.</summary>
            public sealed class Calculator
            {
                /// <summary>Adds two integers and returns the sum.</summary>
                public int Add(int left, int right) => left + right;
            }

            /// <summary>Formats calculation labels for reports.</summary>
            public sealed class LabelFormatter
            {
                /// <summary>Formats a named value.</summary>
                public string Format(string name, int value) => $"{name}={value}";
            }
            """);
        repoDir.Write(".docfx/docfx.json", """
            {
              "metadata": [
                {
                  "src": [
                    {
                      "files": ["Acme.Demo/Acme.Demo.csproj"],
                      "src": "../src"
                    }
                  ],
                  "dest": "api"
                }
              ],
              "build": {
                "content": [
                  {
                    "files": ["api/**/*.yml"],
                    "exclude": ["api/namespaces/**", "api/types/**"]
                  }
                ],
                "overwrite": [
                  {
                    "files": ["api/namespaces/**/*.md", "api/types/**/*.md"]
                  }
                ],
                "dest": "_site",
                "template": ["default", "modern"]
              }
            }
            """);
        repoDir.Write(".docfx/includes/availability.md", "Available on .NET 10.0.\n");
        repoDir.Write(".docfx/api/namespaces/Acme.Demo.md", """
            ---
            uid: Acme.Demo
            summary: *content
            ---
            The `Acme.Demo` namespace computes deterministic totals and formats human-readable labels for command-line reports. Use it when you need lightweight arithmetic and formatted output without external dependencies. Start with `Calculator` to compute totals and `LabelFormatter` to render them.

            [!INCLUDE [availability](../../includes/availability.md)]
            """);
        var calcPage = repoDir.Write(".docfx/api/types/Acme.Demo.Calculator.md", """
            ---
            uid: Acme.Demo.Calculator
            example:
            - *content
            ---
            The following standalone program creates a `Calculator`, adds two values, and prints the resulting sum `7` to standard output.

            ```csharp
            // Program.cs
            using System;
            using Acme.Demo;

            var calculator = new Calculator();
            var total = calculator.Add(3, 4);
            Console.WriteLine($"Total={total}");
            ```

            Expected output:

            ```text
            Total=7
            ```
            """);
        var fmtPage = repoDir.Write(".docfx/api/types/Acme.Demo.LabelFormatter.md", """
            ---
            uid: Acme.Demo.LabelFormatter
            example:
            - *content
            ---
            The following library class uses `LabelFormatter` to produce a labelled summary string for downstream reporting.

            ```csharp
            using Acme.Demo;

            namespace Acme.Samples;

            public sealed class SummaryBuilder
            {
                public string BuildTotal(int total)
                {
                    var formatter = new LabelFormatter();
                    return formatter.Format("Total", total);
                }
            }
            ```
            """);

        const string calcSource = """
            // Program.cs
            using System;
            using Acme.Demo;

            var calculator = new Calculator();
            var total = calculator.Add(3, 4);
            Console.WriteLine($"Total={total}");
            """;
        var calcSourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(calcSource.ReplaceLineEndings("\n"))));
        var settingsPath = repoDir.Write(".docfx/run-actions.settings.json", new JsonObject
        {
            ["examples"] = new JsonArray(
                new JsonObject
                {
                    ["uid"] = "Acme.Demo.Calculator",
                    ["exampleId"] = "Acme.Demo.Calculator#1",
                    ["fenceOrdinal"] = 1,
                    ["sourceSha256"] = calcSourceHash,
                    ["manifest"] = new JsonObject
                    {
                        ["schemaVersion"] = 1,
                        ["mode"] = "console",
                        ["framework"] = "net10.0",
                        ["dependsOn"] = new JsonArray(),
                    },
                }),
        }.ToJsonString());

        var genRes = await DocfxEnvironment.RunGenerateRunActionsAsync(repo, [], ct);
        Assert.True(genRes.ExitCode is 0 or 2, $"Run-action generation failed (exit={genRes.ExitCode}): {genRes.StdOut}{genRes.StdErr}");
        await DocfxEnvironment.RunAgentsAsync(repo, ct);

        string[] finalGateArgs = ["--build-api-model", "--validate-samples", "--verify-docfx-build"];

        var calcOrigHash = BehavioralTestSupport.FileSha256(calcPage);
        var fmtOrigHash = BehavioralTestSupport.FileSha256(fmtPage);

        // Scenario 10: Ordinary non-repair validation retains established semantics.
        var ordinary = DocfxInProcess.Run(repo, finalGateArgs);
        Assert.Equal(0, ordinary.ExitCode);
        Assert.Empty(DocfxReportAssert.Errors(ordinary.Report));
        var ordSummary = DocfxReportAssert.Summary(ordinary.Report);
        Assert.False(ordSummary["behaviorReviewRequired"]!.GetValue<bool>());
        Assert.Equal("validate", ordSummary["operation"]!.GetValue<string>());
        Assert.True(ordSummary["canClaimCompletion"]!.GetValue<bool>());
        Assert.True(ordSummary["deterministicGatesPassed"]!.GetValue<bool>());

        // Scenario 1: Repair without behavioral ledger fails completion while distinguishing deterministic gates.
        var noLedger = DocfxInProcess.Run(repo, ["--operation", "repair", .. finalGateArgs]);
        Assert.Equal(1, noLedger.ExitCode);
        var noLedgerSum = DocfxReportAssert.Summary(noLedger.Report);
        Assert.False(noLedgerSum["canClaimCompletion"]!.GetValue<bool>());
        Assert.True(noLedgerSum["behaviorReviewRequired"]!.GetValue<bool>());
        Assert.Equal(2, noLedgerSum["examplesInScope"]!.GetValue<int>());
        Assert.Equal(2, noLedgerSum["examplesUnreviewed"]!.GetValue<int>());
        Assert.True(noLedgerSum["deterministicGatesPassed"]!.GetValue<bool>());
        DocfxReportAssert.HasError(noLedger.Report, "BEHAVIORAL_LEDGER_MISSING");

        // Scenario 2a: Empty ledger cannot establish repair completion.
        var emptyLedgerPath = ledgerDir.Combine("empty.json");
        BehavioralTestSupport.SaveLedger(emptyLedgerPath, new JsonObject
        {
            ["schemaVersion"] = 1,
            ["operation"] = "repair",
            ["docfxPath"] = ".docfx/docfx.json",
            ["scopeMode"] = "full",
            ["changedOnly"] = false,
            ["examples"] = new JsonArray(),
        });
        var emptyRes = DocfxInProcess.Run(repo, "--operation", "repair", "--behavioral-ledger", emptyLedgerPath);
        Assert.Equal(1, emptyRes.ExitCode);
        Assert.False(DocfxReportAssert.Summary(emptyRes.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(2, DocfxReportAssert.Summary(emptyRes.Report)["examplesUnreviewed"]!.GetValue<int>());
        DocfxReportAssert.HasError(emptyRes.Report, "BEHAVIORAL_REVIEW_INCOMPLETE");

        // Scenario 2b: Materialize authoritative ledger via --init-behavioral-ledger.
        var ledgerPath = ledgerDir.Combine("behavioral-ledger.json");
        var initRes = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--init-behavioral-ledger", ledgerPath);
        Assert.Equal(1, initRes.ExitCode);
        Assert.False(DocfxReportAssert.Summary(initRes.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(2, DocfxReportAssert.Summary(initRes.Report)["examplesInScope"]!.GetValue<int>());
        Assert.Equal(2, DocfxReportAssert.Summary(initRes.Report)["examplesUnreviewed"]!.GetValue<int>());
        var ledger = BehavioralTestSupport.CloneLedger(ledgerPath);
        Assert.Equal(2, ledger["examples"]!.AsArray().Count);
        var calcEntry = BehavioralTestSupport.FindExample(ledger, "Acme.Demo.Calculator#1");
        var fmtEntry = BehavioralTestSupport.FindExample(ledger, "Acme.Demo.LabelFormatter#1");
        Assert.Equal("standalone-console", calcEntry["executionTopology"]!.GetValue<string>());
        Assert.True(calcEntry["executionApplicable"]!.GetValue<bool>());
        Assert.Equal("library-snippet", fmtEntry["executionTopology"]!.GetValue<string>());
        Assert.False(fmtEntry["executionApplicable"]!.GetValue<bool>());

        // Scenario 2c: Narrowed-scope ledger rejected for repository-wide repair.
        var narrowLedgerPath = ledgerDir.Combine("narrow-scope.json");
        var narrowLedger = BehavioralTestSupport.CloneLedger(ledgerPath);
        narrowLedger["changedOnly"] = true;
        BehavioralTestSupport.SaveLedger(narrowLedgerPath, narrowLedger);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--operation", "repair", "--behavioral-ledger", narrowLedgerPath).Report, "BEHAVIORAL_LEDGER_SCOPE_MISMATCH");

        var evidenceLog = ledgerDir.Write("calculator-run.log", "Total=7\n");

        // Scenario 7: Exit-code-only observation cannot substitute for behavioral comparison.
        var transportOnlyPath = ledgerDir.Combine("transport-only.json");
        var transportOnly = BehavioralTestSupport.CloneLedger(ledgerPath);
        foreach (var node in transportOnly["examples"]!.AsArray())
        {
            var ex = node!.AsObject();
            ex["documentedOperation"] = "Calculator.Add(int, int)";
            ex["consumerScenario"] = "Adds 3 and 4 and prints the computed sum.";
            ex["authoritativeEvidence"] = "src/Acme.Demo/Calculator.cs";
            ex["expectedObservation"] = "Prints Total=7 to standard output.";
            if (ex["exampleId"]!.GetValue<string>() == "Acme.Demo.Calculator#1")
            {
                ex["actualObservation"] = "Process exited with exit code 0.";
                ex["observationEvidencePath"] = evidenceLog;
                ex["disposition"] = "verified-behavior";
                ex["transportStatus"] = new JsonObject { ["native"] = "Verified", ["docker"] = "Verified" };
            }
            else
            {
                ex["disposition"] = "source-reviewed-only";
            }
        }
        BehavioralTestSupport.SaveLedger(transportOnlyPath, transportOnly);
        var transportOnlyRes = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", transportOnlyPath);
        Assert.Equal(1, transportOnlyRes.ExitCode);
        Assert.False(DocfxReportAssert.Summary(transportOnlyRes.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(0, DocfxReportAssert.Summary(transportOnlyRes.Report)["examplesBehaviorVerified"]!.GetValue<int>());
        DocfxReportAssert.HasError(transportOnlyRes.Report, "BEHAVIORAL_TRANSPORT_ONLY_REJECTED");

        // Executable example marked source-reviewed-only must be rejected.
        var sourceOnlyExecPath = ledgerDir.Combine("source-only-exec.json");
        var sourceOnlyExec = BehavioralTestSupport.CloneLedger(transportOnlyPath);
        BehavioralTestSupport.FindExample(sourceOnlyExec, "Acme.Demo.Calculator#1")["disposition"] = "source-reviewed-only";
        BehavioralTestSupport.SaveLedger(sourceOnlyExecPath, sourceOnlyExec);
        var sourceOnlyExecRes = DocfxInProcess.Run(repo, "--operation", "repair", "--behavioral-ledger", sourceOnlyExecPath);
        DocfxReportAssert.HasError(sourceOnlyExecRes.Report, "BEHAVIORAL_EXECUTION_REQUIRED");
        Assert.False(DocfxReportAssert.Summary(sourceOnlyExecRes.Report)["canClaimCompletion"]!.GetValue<bool>());

        // Unavailable execution never silently becomes verified behavior.
        var unavailPath = ledgerDir.Combine("unavailable.json");
        var unavailLedger = BehavioralTestSupport.CloneLedger(transportOnlyPath);
        var uCalc = BehavioralTestSupport.FindExample(unavailLedger, "Acme.Demo.Calculator#1");
        uCalc["disposition"] = "unavailable-execution";
        uCalc["actualObservation"] = "Docker daemon is not running on this host.";
        BehavioralTestSupport.SaveLedger(unavailPath, unavailLedger);
        var unavailRes = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", unavailPath);
        DocfxReportAssert.HasError(unavailRes.Report, "BEHAVIORAL_EVIDENCE_UNAVAILABLE");
        Assert.False(DocfxReportAssert.Summary(unavailRes.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(0, DocfxReportAssert.Summary(unavailRes.Report)["examplesBehaviorVerified"]!.GetValue<int>());

        // Build complete ledger (Scenario 6).
        var completeLedgerPath = ledgerDir.Combine("complete.json");
        var completeLedger = BehavioralTestSupport.CloneLedger(ledgerPath);
        foreach (var node in completeLedger["examples"]!.AsArray())
        {
            var ex = node!.AsObject();
            if (ex["exampleId"]!.GetValue<string>() == "Acme.Demo.Calculator#1")
            {
                ex["documentedOperation"] = "Calculator.Add(int, int)";
                ex["consumerScenario"] = "Constructs Calculator, adds 3 and 4, and prints Total=7.";
                ex["authoritativeEvidence"] = "src/Acme.Demo/Calculator.cs (Calculator.Add returns left + right)";
                ex["expectedObservation"] = "Stdout emits Total=7 matching 3 + 4.";
                ex["actualObservation"] = "Observed stdout line Total=7, matching expected sum 7.";
                ex["observationEvidencePath"] = evidenceLog;
                ex["executionCommand"] = "dotnet run --file Program.cs";
                ex["disposition"] = "verified-behavior";
                ex["transportStatus"] = new JsonObject { ["native"] = "Verified", ["docker"] = "Verified" };
                ex["findings"] = new JsonArray(new JsonObject { ["id"] = "F-1", ["status"] = "repaired", ["summary"] = "Confirmed sum output matches implementation." });
            }
            else
            {
                ex["documentedOperation"] = "LabelFormatter.Format(string, int)";
                ex["consumerScenario"] = "Library helper invokes LabelFormatter.Format(\"Total\", total) to produce name=value.";
                ex["authoritativeEvidence"] = "src/Acme.Demo/Calculator.cs (LabelFormatter.Format returns $\"{name}={value}\")";
                ex["expectedObservation"] = "BuildTotal(7) returns \"Total=7\".";
                ex["disposition"] = "source-reviewed-only";
            }
        }
        BehavioralTestSupport.SaveLedger(completeLedgerPath, completeLedger);

        // Scenario 3: Duplicate records cannot inflate review coverage.
        var dupPath = ledgerDir.Combine("duplicate.json");
        var dupLedger = BehavioralTestSupport.CloneLedger(completeLedgerPath);
        var dupCalc = BehavioralTestSupport.FindExample(dupLedger, "Acme.Demo.Calculator#1");
        dupLedger["examples"] = new JsonArray(dupCalc.DeepClone(), dupCalc.DeepClone());
        BehavioralTestSupport.SaveLedger(dupPath, dupLedger);
        var dupRes = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", dupPath);
        DocfxReportAssert.HasError(dupRes.Report, "BEHAVIORAL_LEDGER_DUPLICATE");
        Assert.False(DocfxReportAssert.Summary(dupRes.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(0, DocfxReportAssert.Summary(dupRes.Report)["examplesReviewed"]!.GetValue<int>());
        Assert.Equal(0, DocfxReportAssert.Summary(dupRes.Report)["examplesBehaviorVerified"]!.GetValue<int>());

        // Scenario 5: Open behavioral finding prevents completion.
        var unresolvedPath = ledgerDir.Combine("unresolved.json");
        var unresolvedLedger = BehavioralTestSupport.CloneLedger(completeLedgerPath);
        BehavioralTestSupport.FindExample(unresolvedLedger, "Acme.Demo.Calculator#1")["findings"] = new JsonArray(
            new JsonObject { ["id"] = "F-OPEN", ["status"] = "open", ["summary"] = "Output label contradicts documented formula." });
        BehavioralTestSupport.SaveLedger(unresolvedPath, unresolvedLedger);
        var unresolvedRes = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", unresolvedPath);
        DocfxReportAssert.HasError(unresolvedRes.Report, "BEHAVIORAL_FINDING_UNRESOLVED");
        Assert.False(DocfxReportAssert.Summary(unresolvedRes.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(1, DocfxReportAssert.Summary(unresolvedRes.Report)["behavioralFindingsRemaining"]!.GetValue<int>());

        // Unverified transport under repair-csrun blocks completion.
        var unverifiedTrPath = ledgerDir.Combine("unverified-transport.json");
        var unverifiedTrLedger = BehavioralTestSupport.CloneLedger(completeLedgerPath);
        BehavioralTestSupport.FindExample(unverifiedTrLedger, "Acme.Demo.Calculator#1")["transportStatus"] = new JsonObject { ["native"] = "Verified", ["docker"] = "Unverified" };
        BehavioralTestSupport.SaveLedger(unverifiedTrPath, unverifiedTrLedger);
        DocfxReportAssert.HasError(DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", unverifiedTrPath).Report, "BEHAVIORAL_TRANSPORT_UNVERIFIED");

        // Scenario 6: Complete, current ledger permits completion.
        var completeRes = DocfxInProcess.Run(repo, ["--operation", "repair-csrun", "--behavioral-ledger", completeLedgerPath, .. finalGateArgs]);
        Assert.Equal(0, completeRes.ExitCode);
        Assert.Empty(DocfxReportAssert.Errors(completeRes.Report));
        var cs = DocfxReportAssert.Summary(completeRes.Report);
        Assert.True(cs["behaviorReviewRequired"]!.GetValue<bool>());
        Assert.Equal(2, cs["examplesInScope"]!.GetValue<int>());
        Assert.Equal(2, cs["examplesReviewed"]!.GetValue<int>());
        Assert.Equal(1, cs["examplesBehaviorVerified"]!.GetValue<int>());
        Assert.Equal(1, cs["examplesSourceReviewedOnly"]!.GetValue<int>());
        Assert.Equal(0, cs["examplesUnreviewed"]!.GetValue<int>());
        Assert.Equal(0, cs["behavioralFindingsRemaining"]!.GetValue<int>());
        Assert.Equal(0, cs["behavioralEvidenceMissing"]!.GetValue<int>());
        Assert.Equal(0, cs["behavioralEvidenceStale"]!.GetValue<int>());
        Assert.True(cs["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal("complete", cs["completionState"]!.GetValue<string>());

        // Scenario 9: Already-correct examples remain byte-identical.
        Assert.Equal(calcOrigHash, BehavioralTestSupport.FileSha256(calcPage));
        Assert.Equal(fmtOrigHash, BehavioralTestSupport.FileSha256(fmtPage));

        // Scenario 4: Stale source, claim, output fence, dependency, implementation, and recipe detection.
        var savedCalcText = await File.ReadAllTextAsync(calcPage, ct);
        var savedCsprojText = await File.ReadAllTextAsync(csprojPath, ct);
        var savedCalcImplText = await File.ReadAllTextAsync(calcImplPath, ct);
        var savedSettingsText = await File.ReadAllTextAsync(settingsPath, ct);

        // A successful pinned test cannot certify a class prefix, even with both transports verified.
        try
        {
            var prefix = savedCalcImplText[..savedCalcImplText.IndexOf('}')].TrimEnd();
            var malformed = "// docfx-context: src/Acme.Demo/Acme.Demo.csproj\n// docfx-source: src/Acme.Demo/Calculator.cs\n" + prefix;
            var page = savedCalcText.ReplaceLineEndings("\n").Replace(calcSource.ReplaceLineEndings("\n"), malformed, StringComparison.Ordinal);
            await File.WriteAllTextAsync(calcPage, page, ct);
            var repositoryLedger = BehavioralTestSupport.CloneLedger(completeLedgerPath);
            var verified = BehavioralTestSupport.FindExample(repositoryLedger, "Acme.Demo.Calculator#1");
            verified["executionTopology"] = "repository";
            verified["executionCommand"] = "dotnet test --filter AddTest";
            verified["actualObservation"] = "AddTest passed with the expected sum of seven.";
            var path = ledgerDir.Combine("repository.json");
            BehavioralTestSupport.SaveLedger(path, repositoryLedger);
            var rejected = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", path).Report;
            DocfxReportAssert.HasError(rejected, "SAMPLE_CONTEXT_INVALID");
            Assert.Equal(0, DocfxReportAssert.Summary(rejected)["examplesBehaviorVerified"]!.GetValue<int>());
            Assert.False(DocfxReportAssert.Summary(rejected)["canClaimCompletion"]!.GetValue<bool>());
        }
        finally
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText, new UTF8Encoding(false), ct);
        }

        // 4a. Stale source
        try
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText.Replace("calculator.Add(3, 4)", "calculator.Add(3, 5)", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var staleSrc = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", completeLedgerPath).Report;
            DocfxReportAssert.HasErrorMessage(staleSrc, "BEHAVIORAL_EVIDENCE_STALE", "sourceSha256");
            Assert.Equal(1, DocfxReportAssert.Summary(staleSrc)["behavioralEvidenceStale"]!.GetValue<int>());
            Assert.False(DocfxReportAssert.Summary(staleSrc)["canClaimCompletion"]!.GetValue<bool>());
        }
        finally
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText, new UTF8Encoding(false), ct);
        }

        // 4b. Stale prose claim + refresh preserves matching capture/transport and unchanged control
        try
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText.Replace("resulting sum `7`", "resulting sum `99`", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var staleClaim = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", completeLedgerPath).Report;
            DocfxReportAssert.HasErrorMessage(staleClaim, "BEHAVIORAL_EVIDENCE_STALE", "claimSha256");

            var claimRefreshPath = ledgerDir.Combine("claim-refresh.json");
            File.Copy(completeLedgerPath, claimRefreshPath, overwrite: true);
            var claimRefresh = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--init-behavioral-ledger", claimRefreshPath).Report;
            DocfxReportAssert.HasError(claimRefresh, "BEHAVIORAL_REVIEW_INCOMPLETE");

            var beforeLedger = BehavioralTestSupport.CloneLedger(completeLedgerPath);
            var afterLedger = BehavioralTestSupport.CloneLedger(claimRefreshPath);
            var beforeCalc = BehavioralTestSupport.FindExample(beforeLedger, "Acme.Demo.Calculator#1");
            var afterCalc = BehavioralTestSupport.FindExample(afterLedger, "Acme.Demo.Calculator#1");
            Assert.Equal(beforeCalc["sourceSha256"]!.GetValue<string>(), afterCalc["sourceSha256"]!.GetValue<string>());
            Assert.NotEqual(beforeCalc["claimSha256"]!.GetValue<string>(), afterCalc["claimSha256"]!.GetValue<string>());
            Assert.Equal("unreviewed", afterCalc["disposition"]!.GetValue<string>());
            Assert.True(string.IsNullOrEmpty(afterCalc["actualObservation"]?.GetValue<string>()));
            Assert.Equal(beforeCalc["observationEvidencePath"]!.GetValue<string>(), afterCalc["observationEvidencePath"]!.GetValue<string>());
            Assert.Equal(beforeCalc["executionCommand"]!.GetValue<string>(), afterCalc["executionCommand"]!.GetValue<string>());
            Assert.Equal("Verified", afterCalc["transportStatus"]!["native"]!.GetValue<string>());
            Assert.Equal("Verified", afterCalc["transportStatus"]!["docker"]!.GetValue<string>());

            var beforeFmt = BehavioralTestSupport.FindExample(beforeLedger, "Acme.Demo.LabelFormatter#1");
            var afterFmt = BehavioralTestSupport.FindExample(afterLedger, "Acme.Demo.LabelFormatter#1");
            Assert.Equal("source-reviewed-only", afterFmt["disposition"]!.GetValue<string>());
            Assert.Equal(beforeFmt["expectedObservation"]!.GetValue<string>(), afterFmt["expectedObservation"]!.GetValue<string>());
            Assert.Equal(beforeFmt["claimSha256"]!.GetValue<string>(), afterFmt["claimSha256"]!.GetValue<string>());
        }
        finally
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText, new UTF8Encoding(false), ct);
        }

        // 4b-output: Non-C# expected output fence change invalidates claimSha256
        try
        {
            var edited = savedCalcText.Replace("Total=7", "Total=99", StringComparison.Ordinal);
            Assert.NotEqual(savedCalcText, edited);
            await File.WriteAllTextAsync(calcPage, edited, new UTF8Encoding(false), ct);
            var staleOutput = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", completeLedgerPath).Report;
            DocfxReportAssert.HasErrorMessage(staleOutput, "BEHAVIORAL_EVIDENCE_STALE", "claimSha256");
        }
        finally
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText, new UTF8Encoding(false), ct);
        }

        // 4c. Stale dependency (.csproj Version change)
        try
        {
            await File.WriteAllTextAsync(csprojPath, savedCsprojText.Replace("<Version>1.2.3</Version>", "<Version>2.0.0</Version>", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", completeLedgerPath).Report, "BEHAVIORAL_EVIDENCE_STALE", "dependencySha256");
        }
        finally
        {
            await File.WriteAllTextAsync(csprojPath, savedCsprojText, new UTF8Encoding(false), ct);
        }

        // 4c-impl. Stale implementation (library C# changed)
        try
        {
            await File.WriteAllTextAsync(calcImplPath, savedCalcImplText.Replace("left + right", "left - right", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", completeLedgerPath).Report, "BEHAVIORAL_EVIDENCE_STALE", "dependencySha256");
        }
        finally
        {
            await File.WriteAllTextAsync(calcImplPath, savedCalcImplText, new UTF8Encoding(false), ct);
        }

        // 4d. Stale recipe (run-actions.settings.json changed)
        try
        {
            await File.WriteAllTextAsync(settingsPath, savedSettingsText.Replace("\"net10.0\"", "\"net11.0\"", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--behavioral-ledger", completeLedgerPath).Report, "BEHAVIORAL_EVIDENCE_STALE", "recipeSha256");
        }
        finally
        {
            await File.WriteAllTextAsync(settingsPath, savedSettingsText, new UTF8Encoding(false), ct);
        }

        // 4e. Re-initializing stale ledger preserves recorded findings while clearing stale execution evidence
        var preservePath = ledgerDir.Combine("preserve-findings.json");
        var preserveSeed = BehavioralTestSupport.CloneLedger(completeLedgerPath);
        BehavioralTestSupport.FindExample(preserveSeed, "Acme.Demo.Calculator#1")["findings"] = new JsonArray(
            new JsonObject { ["id"] = "4713030185", ["status"] = "open", ["summary"] = "Verify repaired output after implementation edit." });
        BehavioralTestSupport.SaveLedger(preservePath, preserveSeed);
        try
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText.Replace("calculator.Add(3, 4)", "calculator.Add(3, 5)", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var reinitRes = DocfxInProcess.Run(repo, "--operation", "repair-csrun", "--init-behavioral-ledger", preservePath);
            Assert.Equal(1, reinitRes.ExitCode);
            Assert.False(DocfxReportAssert.Summary(reinitRes.Report)["canClaimCompletion"]!.GetValue<bool>());

            var reinitLedger = BehavioralTestSupport.CloneLedger(preservePath);
            var reinitCalc = BehavioralTestSupport.FindExample(reinitLedger, "Acme.Demo.Calculator#1");
            Assert.Equal("unreviewed", reinitCalc["disposition"]!.GetValue<string>());
            Assert.True(string.IsNullOrEmpty(reinitCalc["actualObservation"]?.GetValue<string>()));
            Assert.True(string.IsNullOrEmpty(reinitCalc["observationEvidencePath"]?.GetValue<string>()));
            Assert.Equal("Unverified", reinitCalc["transportStatus"]!["native"]!.GetValue<string>());
            Assert.Contains("4713030185", reinitCalc["findings"]!.AsArray().Select(f => f!["id"]!.GetValue<string>()));
            DocfxReportAssert.HasError(reinitRes.Report, "BEHAVIORAL_FINDING_UNRESOLVED");
        }
        finally
        {
            await File.WriteAllTextAsync(calcPage, savedCalcText, new UTF8Encoding(false), ct);
        }
    }
}

/// <summary>
/// Part 2 (Scenario 8 + PR #181 token-reader failure sequence): transport verification reporting semantics
/// distinguish fresh, cached, and explicitly reused runs, and cached transport never unlocks repair-csrun.
/// </summary>
public sealed class BehavioralRunActionReportingTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task RunActionReporting_ShouldDistinguishFreshCachedReusedAndBlockUnreviewedRepairCsrunAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var pr181Repo = dir.Combine("pr181-token-reader");
        var fixtureRoot = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "evals", "files", "token-reader");
        BehavioralTestSupport.CopyDirectory(fixtureRoot, pr181Repo);

        await DocfxEnvironment.RunAgentsAsync(pr181Repo, ct);

        var mockEngine = dir.Write("mock-csrun.ps1", "param([string]$ManifestJson)\n[Console]::WriteLine('True')\n[Console]::WriteLine('Alice,30,New YorkE')\n");

        var verifyRes = await DocfxEnvironment.RunGenerateRunActionsAsync(pr181Repo, ["--verify", "Native", "--engine-path", mockEngine, "--summary-json"], ct);
        var verifyRun = DocfxEnvironment.ParseJsonOutput(verifyRes, "verify native").AsObject();
        Assert.True(verifyRun["verification"]!["executed"]!.GetValue<int>() >= 1);
        Assert.True(verifyRun["verified"]!.GetValue<int>() >= 1);
        Assert.True(verifyRun["verificationRequested"]!.GetValue<bool>());
        Assert.True(verifyRun["verification"]!["freshNativeVerified"]!.GetValue<int>() >= 1);
        Assert.True(verifyRun["verification"]!["transportOnly"]!.GetValue<bool>());
        Assert.Equal("not-evaluated", verifyRun["verification"]!["behavioralVerification"]!.GetValue<string>());

        var genOnlyRes = await DocfxEnvironment.RunGenerateRunActionsAsync(pr181Repo, ["--summary-json"], ct);
        var genOnly = DocfxEnvironment.ParseJsonOutput(genOnlyRes, "gen only").AsObject();
        Assert.Equal("none", genOnly["verifyScope"]!.GetValue<string>());
        Assert.False(genOnly["verificationRequested"]!.GetValue<bool>());
        Assert.Equal(0, genOnly["verified"]!.GetValue<int>());
        Assert.False(genOnly["verification"]!["requested"]!.GetValue<bool>());
        Assert.Equal(0, genOnly["verification"]!["executed"]!.GetValue<int>());
        Assert.Equal(0, genOnly["verification"]!["reused"]!.GetValue<int>());
        Assert.Equal(0, genOnly["verification"]!["nativeVerified"]!.GetValue<int>());
        Assert.Equal(0, genOnly["verification"]!["dockerVerified"]!.GetValue<int>());
        Assert.Equal(0, genOnly["verification"]!["freshNativeVerified"]!.GetValue<int>());
        Assert.Equal(0, genOnly["verification"]!["reusedNativeVerified"]!.GetValue<int>());
        Assert.True(genOnly["verification"]!["cachedNativeVerified"]!.GetValue<int>() >= 1);
        Assert.True(genOnly["cachedVerified"]!.GetValue<int>() >= 1);
        Assert.True(genOnly["verification"]!["transportOnly"]!.GetValue<bool>());
        Assert.Equal("not-evaluated", genOnly["verification"]!["behavioralVerification"]!.GetValue<string>());
        var cachedEx = genOnly["examples"]!.AsArray().First(e => e!["native"]?.GetValue<string>() == "Verified")!.AsObject();
        Assert.Equal("cached", cachedEx["nativeVerificationSource"]!.GetValue<string>());

        var reuseRes = await DocfxEnvironment.RunGenerateRunActionsAsync(pr181Repo, ["--verify-changed", "--engine-path", mockEngine, "--summary-json"], ct);
        var reuseRun = DocfxEnvironment.ParseJsonOutput(reuseRes, "verify-changed").AsObject();
        Assert.Equal("changed", reuseRun["verifyScope"]!.GetValue<string>());
        Assert.True(reuseRun["verificationRequested"]!.GetValue<bool>());
        Assert.Equal(0, reuseRun["verification"]!["executed"]!.GetValue<int>());
        Assert.True(reuseRun["verification"]!["reused"]!.GetValue<int>() >= 1);
        Assert.True(reuseRun["verification"]!["reusedNativeVerified"]!.GetValue<int>() >= 1);
        Assert.Equal(0, reuseRun["verification"]!["freshNativeVerified"]!.GetValue<int>());
        Assert.True(reuseRun["verified"]!.GetValue<int>() >= 1);
        var reusedEx = reuseRun["examples"]!.AsArray().First(e => e!["native"]?.GetValue<string>() == "Verified")!.AsObject();
        Assert.Equal("reused", reusedEx["nativeVerificationSource"]!.GetValue<string>());

        // PR #181 failure-sequence reproduction: cached transport green, zero behavioral review -> fails closed.
        var pr181Check = DocfxInProcess.Run(pr181Repo, "--operation", "repair-csrun", "--build-api-model", "--validate-samples");
        Assert.Equal(1, pr181Check.ExitCode);
        var prSum = DocfxReportAssert.Summary(pr181Check.Report);
        Assert.False(prSum["canClaimCompletion"]!.GetValue<bool>());
        Assert.True(prSum["behaviorReviewRequired"]!.GetValue<bool>());
        Assert.True(prSum["examplesUnreviewed"]!.GetValue<int>() >= 1);
        DocfxReportAssert.HasError(pr181Check.Report, "BEHAVIORAL_LEDGER_MISSING");
    }
}

/// <summary>
/// Part 3 (Scenarios 11 &amp; 12): Unrestricted multi-TFM API discovery, stale dropped-TFM DLL rejection,
/// and explicit <c>--framework</c> scope reporting.
/// </summary>
public sealed partial class MultiTfmDiscoveryTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"^11\.0\.", RegexOptions.Multiline)]
    private static partial Regex Sdk11Regex();

    [GeneratedRegex(@"^8\.0\.", RegexOptions.Multiline)]
    private static partial Regex Sdk8Regex();

    [Fact]
    public async Task MultiTfmDiscovery_ShouldDiscoverAllCurrentTfmsRejectStaleDllsAndScopeExplicitFrameworkAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var sdkList = await BuiltDocfxApp.RunAsync(DocfxEnvironment.DotnetPath, ["--list-sdks"], RepositoryPaths.Root, ct);
        string? secondTfm = Sdk11Regex().IsMatch(sdkList.StdOut) ? "net11.0" : Sdk8Regex().IsMatch(sdkList.StdOut) ? "net8.0" : null;
        var aspNetTfms = secondTfm is not null ? $"{secondTfm};net10.0" : "net10.0";
        var secondDefine = secondTfm == "net11.0" ? "NET11_0_OR_GREATER" : secondTfm == "net8.0" ? "NET8_0" : "NEVER_DEFINED";

        using var dir = new TempDirectory();
        dir.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>
                <LangVersion>latest</LangVersion>
              </PropertyGroup>
            </Project>
            """);
        dir.Write("src/Demo.Kernel/Demo.Kernel.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
              </PropertyGroup>
            </Project>
            """);
        dir.Write("src/Demo.Kernel/Polyfill.cs", """
            namespace Demo.Kernel;

            public sealed class CoreHelper
            {
                public int Value => 1;
            }

            #if NETSTANDARD2_0
            public sealed class NetStandardOnlyPolyfill
            {
                public string Tag => "ns20";
            }
            #endif

            #if NET10_0_OR_GREATER
            public sealed class Net10OnlyFeature
            {
                public string Tag => "net10";
            }
            #endif
            """);
        dir.Write("src/Demo.AspNetCore/Demo.AspNetCore.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>{aspNetTfms}</TargetFrameworks>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
              </PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
              </ItemGroup>
            </Project>
            """);
        dir.Write("src/Demo.AspNetCore/WebHelper.cs", $$"""
            using Microsoft.AspNetCore.Http;

            namespace Demo.AspNetCore;

            public sealed class WebHelper
            {
                public PathString Path => new("/ok");
            }

            #if {{secondDefine}}
            public sealed class SecondTfmWebFeature
            {
                public string Version => "{{secondTfm}}";
            }
            #endif
            """);
        dir.Write("src/Demo.AspNetCore.Auth/Demo.AspNetCore.Auth.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>{aspNetTfms}</TargetFrameworks>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Demo.AspNetCore\Demo.AspNetCore.csproj" />
              </ItemGroup>
            </Project>
            """);
        dir.Write("src/Demo.AspNetCore.Auth/CustomAuthHandler.cs", """
            using System.Text.Encodings.Web;
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Authentication;
            using Microsoft.Extensions.Logging;
            using Microsoft.Extensions.Options;

            namespace Demo.AspNetCore.Auth;

            public sealed class CustomAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
            {
                public CustomAuthHandler(
                    IOptionsMonitor<AuthenticationSchemeOptions> options,
                    ILoggerFactory logger,
                    UrlEncoder encoder)
                    : base(options, logger, encoder)
                {
                }

                protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
                    Task.FromResult(AuthenticateResult.NoResult());
            }

            public static class AuthBuilderExtensions
            {
                public static AuthenticationBuilder AddCustomScheme(this AuthenticationBuilder builder) => builder;
            }
            """);
        dir.Write(".docfx/docfx.json", """
            {
              "metadata": [
                {
                  "src": [
                    {
                      "files": ["**.csproj"],
                      "src": "../src"
                    }
                  ],
                  "dest": "api"
                }
              ],
              "build": {
                "content": [
                  {
                    "files": ["api/**/*.yml"],
                    "exclude": ["api/namespaces/**", "api/types/**"]
                  }
                ],
                "overwrite": [
                  {
                    "files": ["api/namespaces/**/*.md", "api/types/**/*.md"]
                  }
                ],
                "dest": "_site"
              }
            }
            """);
        await DocfxEnvironment.RunAgentsAsync(dir.Path, ct);

        // Scenario 11: Unrestricted multi-TFM discovery
        var unrestricted = DocfxInProcess.Run(dir.Path, "--build-api-model").Report;
        DocfxReportAssert.NoError(unrestricted, "PUBLIC_API_DISCOVERY_FAILED");
        var unSum = DocfxReportAssert.Summary(unrestricted);
        Assert.Equal("all-target-frameworks", unSum["frameworkScope"]!.GetValue<string>());
        Assert.False(unSum.ContainsKey("requestedFramework"));
        Assert.False(unSum.ContainsKey("omittedFrameworks"));
        var discovered = unSum["discoveredFrameworks"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains("net10.0", discovered);
        Assert.Contains("netstandard2.0", discovered);
        if (secondTfm is not null)
        {
            Assert.Contains(secondTfm, discovered);
        }

        var missingMessages = string.Join("\n", DocfxReportAssert.ErrorObjects(unrestricted)
            .Where(e => e["code"]?.GetValue<string>() == "EXAMPLE_MISSING")
            .Select(e => e["message"]?.GetValue<string>() ?? string.Empty));
        foreach (var symbol in new[] { "CoreHelper", "NetStandardOnlyPolyfill", "Net10OnlyFeature", "WebHelper", "CustomAuthHandler", "AuthBuilderExtensions", "AddCustomScheme" })
        {
            Assert.Contains(symbol, missingMessages, StringComparison.Ordinal);
        }

        if (secondTfm is not null)
        {
            Assert.Contains("SecondTfmWebFeature", missingMessages, StringComparison.Ordinal);
        }

        // Stale bin/Release/net6.0 DLL must not be resurrected when project.assets.json has current TFMs
        var staleDir = dir.Combine("src", "Demo.Kernel", "bin", "Release", "net6.0");
        Directory.CreateDirectory(staleDir);
        File.Copy(
            dir.Combine("src", "Demo.Kernel", "bin", "Release", "net10.0", "Demo.Kernel.dll"),
            Path.Combine(staleDir, "Demo.Kernel.dll"),
            overwrite: true);
        var afterStale = DocfxInProcess.Run(dir.Path, "--build-api-model").Report;
        DocfxReportAssert.NoError(afterStale, "PUBLIC_API_DISCOVERY_FAILED");
        Assert.DoesNotContain("net6.0", DocfxReportAssert.Summary(afterStale)["discoveredFrameworks"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Scenario 12: Explicit --framework scope
        var scopedNet10 = DocfxInProcess.Run(dir.Path, "--build-api-model", "--framework", "net10.0").Report;
        DocfxReportAssert.NoError(scopedNet10, "PUBLIC_API_DISCOVERY_FAILED");
        var scopedSum = DocfxReportAssert.Summary(scopedNet10);
        Assert.Equal("explicit-framework", scopedSum["frameworkScope"]!.GetValue<string>());
        Assert.Equal("net10.0", scopedSum["requestedFramework"]!.GetValue<string>());
        Assert.Equal(["net10.0"], scopedSum["discoveredFrameworks"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Contains("netstandard2.0", scopedSum["omittedFrameworks"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("unrestricted-multi-tfm", scopedSum["remainingGates"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(scopedSum["canClaimCompletion"]!.GetValue<bool>());
        Assert.StartsWith("framework-scoped-", scopedSum["completionState"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}

/// <summary>
/// The three-project repository of the <c>--uid</c> scenarios, in which unrelated examples intentionally do not compile.
/// Every scenario class owns one, so they can run in parallel.
/// </summary>
internal sealed class UidScopedRepository : IDisposable
{
    public static readonly string[] FinalGateArgs = ["--build-api-model", "--validate-samples", "--verify-docfx-build"];

    public TempDirectory Repository { get; } = new();

    public TempDirectory Ledgers { get; } = new();

    public string TokenBuilderPage { get; private set; } = string.Empty;

    public static async Task<UidScopedRepository> CreateAsync(CancellationToken ct)
    {
        var scenario = new UidScopedRepository();
        var repoDir = scenario.Repository;
        repoDir.Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
              </PropertyGroup>
            </Project>
            """);
        repoDir.Write("src/Demo.Data/Demo.Data.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <Version>1.0.0</Version>
              </PropertyGroup>
            </Project>
            """);
        repoDir.Write("src/Demo.Data/DataTypes.cs", """
            namespace Demo.Data;

            /// <summary>Builds delimited records incrementally.</summary>
            public sealed class TokenBuilder
            {
                private readonly System.Text.StringBuilder _sb = new();
                /// <summary>Appends a token.</summary>
                public TokenBuilder Append(string token) { if (_sb.Length > 0) _sb.Append(','); _sb.Append(token); return this; }
                /// <summary>Returns the built record.</summary>
                public override string ToString() => _sb.ToString();
            }

            /// <summary>Reads delimiter-separated values.</summary>
            public sealed class DsvDataReader
            {
                /// <summary>Splits a CSV line.</summary>
                public string[] ReadRow(string line) => line.Split(',');
            }

            /// <summary>Unrelated type whose example intentionally fails compilation if compiled out of scope.</summary>
            public sealed class BrokenUnrelated
            {
                /// <summary>Returns a tag.</summary>
                public string Tag => "broken";
            }

            /// <summary>Colliding simple type name in Demo.Data.</summary>
            public sealed class SharedResult
            {
                /// <summary>Result code.</summary>
                public int Code => 1;
            }
            """);
        repoDir.Write("src/Demo.Mvc/Demo.Mvc.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <Version>1.0.0</Version>
              </PropertyGroup>
            </Project>
            """);
        repoDir.Write("src/Demo.Mvc/MvcTypes.cs", """
            namespace Demo.Mvc.Filters.Diagnostics;

            /// <summary>Records request server timing metrics.</summary>
            public sealed class ServerTimingFilter
            {
                /// <summary>Formats a timing header value.</summary>
                public string FormatHeader(string name, double ms) => $"{name};dur={ms:F1}";
            }

            /// <summary>Unrelated MVC filter whose example intentionally fails compilation if compiled out of scope.</summary>
            public sealed class UnrelatedFilter
            {
                /// <summary>Returns filter name.</summary>
                public string Name => "unrelated";
            }

            /// <summary>Colliding simple type name in Demo.Mvc.Filters.Diagnostics.</summary>
            public sealed class SharedResult
            {
                /// <summary>Result code.</summary>
                public int Code => 2;
            }
            """);
        repoDir.Write("src/Demo.Pipeline/Demo.Pipeline.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <Version>1.0.0</Version>
              </PropertyGroup>
            </Project>
            """);
        repoDir.Write("src/Demo.Pipeline/PipelineExtensions.cs", """
            namespace Demo.Extensions.Authentication
            {
                /// <summary>Represents a minimal application pipeline builder.</summary>
                public sealed class PipelineBuilder
                {
                    /// <summary>Registered middleware steps.</summary>
                    public System.Collections.Generic.List<string> Steps { get; } = new();
                }

                /// <summary>Authentication extension methods for PipelineBuilder.</summary>
                public static class ApplicationBuilderExtensions
                {
                    /// <summary>Registers Basic authentication on the pipeline.</summary>
                    public static PipelineBuilder UseBasicAuthentication(this PipelineBuilder builder)
                    {
                        builder.Steps.Add("Basic");
                        return builder;
                    }
                }
            }

            namespace Demo.Extensions.Mvc.Formatters.Xml
            {
                /// <summary>Represents an MVC formatter builder.</summary>
                public sealed class FormatterBuilder
                {
                    /// <summary>Whether XML output is indented.</summary>
                    public bool Indent { get; set; }
                }

                /// <summary>XML formatter extension methods for FormatterBuilder.</summary>
                public static class MvcBuilderExtensions
                {
                    /// <summary>Configures XML serialization formatters.</summary>
                    public static FormatterBuilder AddXmlSerializationFormatters(this FormatterBuilder builder, bool indent = false)
                    {
                        builder.Indent = indent;
                        return builder;
                    }
                }

                /// <summary>Unrelated pipeline type with intentionally broken example.</summary>
                public sealed class UnrelatedMiddleware
                {
                    /// <summary>Returns step label.</summary>
                    public string Label => "noop";
                }
            }
            """);
        repoDir.Write(".docfx/docfx.json", """
            {
              "metadata": [
                {
                  "src": [
                    {
                      "files": ["Demo.Data/Demo.Data.csproj", "Demo.Mvc/Demo.Mvc.csproj", "Demo.Pipeline/Demo.Pipeline.csproj"],
                      "src": "../src"
                    }
                  ],
                  "dest": "api"
                }
              ],
              "build": {
                "content": [
                  {
                    "files": ["api/**/*.yml"],
                    "exclude": ["api/namespaces/**", "api/types/**"]
                  }
                ],
                "overwrite": [
                  {
                    "files": ["api/namespaces/**/*.md", "api/types/**/*.md"]
                  }
                ],
                "dest": "_site",
                "template": ["default", "modern"]
              }
            }
            """);
        repoDir.Write(".docfx/includes/availability.md", "Available on .NET 10.0.\n");
        repoDir.Write(".docfx/api/namespaces/Demo.Data.md", """
            ---
            uid: Demo.Data
            summary: *content
            ---
            The `Demo.Data` namespace builds and reads delimited records for structured data exchange. Use it when you need lightweight token assembly or CSV row parsing. Start with `TokenBuilder` or `DsvDataReader`.

            [!INCLUDE [availability](../../includes/availability.md)]
            """);
        repoDir.Write(".docfx/api/namespaces/Demo.Mvc.Filters.Diagnostics.md", """
            ---
            uid: Demo.Mvc.Filters.Diagnostics
            summary: *content
            ---
            The `Demo.Mvc.Filters.Diagnostics` namespace captures server-side timing metrics for diagnostic HTTP headers. Use it when profiling MVC actions. Start with `ServerTimingFilter`.

            [!INCLUDE [availability](../../includes/availability.md)]
            """);
        repoDir.Write(".docfx/api/namespaces/Demo.Extensions.Authentication.md", """
            ---
            uid: Demo.Extensions.Authentication
            summary: *content
            ---
            The `Demo.Extensions.Authentication` namespace configures authentication steps on a pipeline builder. Use it when protecting endpoints with pluggable schemes. Start with `UseBasicAuthentication`.

            [!INCLUDE [availability](../../includes/availability.md)]

            ### Extension Members

            |Type|Ext|Methods|
            |--:|:-:|---|
            |PipelineBuilder|⬇️|`UseBasicAuthentication`|
            """);
        repoDir.Write(".docfx/api/namespaces/Demo.Extensions.Mvc.Formatters.Xml.md", """
            ---
            uid: Demo.Extensions.Mvc.Formatters.Xml
            summary: *content
            ---
            The `Demo.Extensions.Mvc.Formatters.Xml` namespace registers XML serialization formatters with indentation control. Use it when endpoints serve XML payloads. Start with `AddXmlSerializationFormatters`.

            [!INCLUDE [availability](../../includes/availability.md)]

            ### Extension Members

            |Type|Ext|Methods|
            |--:|:-:|---|
            |FormatterBuilder|⬇️|`AddXmlSerializationFormatters`|
            """);
        scenario.TokenBuilderPage = repoDir.Write(".docfx/api/types/Demo.Data.TokenBuilder.md", """
            ---
            uid: Demo.Data.TokenBuilder
            example:
            - *content
            ---
            The following two standalone console programs require the `Demo.Data` package and demonstrate how `TokenBuilder` assembles comma-delimited records step by step: the first builds a person record and prints `Alice,30`, and the second builds a product record and prints `Widget,49.99`.

            ```csharp
            // Program.cs
            using System;
            using Demo.Data;

            var person = new TokenBuilder().Append("Alice").Append("30").ToString();
            Console.WriteLine(person);
            ```

            ```csharp
            // Program.cs
            using System;
            using Demo.Data;

            var product = new TokenBuilder().Append("Widget").Append("49.99").ToString();
            Console.WriteLine(product);
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Data.DsvDataReader.md", """
            ---
            uid: Demo.Data.DsvDataReader
            example:
            - *content
            ---
            The following standalone program parses a comma-separated row with `DsvDataReader` and prints the column count.

            ```csharp
            // Program.cs
            using System;
            using Demo.Data;

            var columns = new DsvDataReader().ReadRow("Alice,30,Engineer");
            Console.WriteLine(columns.Length);
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Data.BrokenUnrelated.md", """
            ---
            uid: Demo.Data.BrokenUnrelated
            example:
            - *content
            ---
            The following broken example intentionally fails compilation to verify out-of-scope fences are not compiled.

            ```csharp
            // Program.cs
            using Demo.Data;

            var broken = new BrokenUnrelated();
            THIS_SYMBOL_DOES_NOT_EXIST_DATA(broken.Tag);
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Data.SharedResult.md", """
            ---
            uid: Demo.Data.SharedResult
            example:
            - *content
            ---
            The following standalone program prints the result code from `Demo.Data.SharedResult`.

            ```csharp
            // Program.cs
            using System;
            using Demo.Data;

            Console.WriteLine(new SharedResult().Code);
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Mvc.Filters.Diagnostics.ServerTimingFilter.md", """
            ---
            uid: Demo.Mvc.Filters.Diagnostics.ServerTimingFilter
            example:
            - *content
            ---
            The following standalone program formats a `Server-Timing` metric using `ServerTimingFilter` and prints the header value.

            ```csharp
            // Program.cs
            using System;
            using Demo.Mvc.Filters.Diagnostics;

            var filter = new ServerTimingFilter();
            Console.WriteLine(filter.FormatHeader("db", 12.5));
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Mvc.Filters.Diagnostics.UnrelatedFilter.md", """
            ---
            uid: Demo.Mvc.Filters.Diagnostics.UnrelatedFilter
            example:
            - *content
            ---
            The following broken example intentionally fails compilation to verify out-of-scope MVC fences are not compiled.

            ```csharp
            // Program.cs
            using Demo.Mvc.Filters.Diagnostics;

            var filter = new UnrelatedFilter();
            THIS_SYMBOL_DOES_NOT_EXIST_MVC(filter.Name);
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Mvc.Filters.Diagnostics.SharedResult.md", """
            ---
            uid: Demo.Mvc.Filters.Diagnostics.SharedResult
            example:
            - *content
            ---
            The following standalone program prints the result code from `Demo.Mvc.Filters.Diagnostics.SharedResult`.

            ```csharp
            // Program.cs
            using System;
            using Demo.Mvc.Filters.Diagnostics;

            Console.WriteLine(new SharedResult().Code);
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Extensions.Authentication.PipelineBuilder.md", """
            ---
            uid: Demo.Extensions.Authentication.PipelineBuilder
            example:
            - *content
            ---
            The following standalone program creates a `PipelineBuilder`, registers a middleware step, and prints the configured count.

            ```csharp
            // Program.cs
            using System;
            using Demo.Extensions.Authentication;

            var pipeline = new PipelineBuilder();
            pipeline.Steps.Add("Auth");
            Console.WriteLine(pipeline.Steps.Count);
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Extensions.Authentication.ApplicationBuilderExtensions.md", """
            ---
            uid: Demo.Extensions.Authentication.ApplicationBuilderExtensions
            example:
            - *content
            ---
            The following standalone program registers Basic authentication with `UseBasicAuthentication` and prints the configured step.

            ```csharp
            // Program.cs
            using System;
            using Demo.Extensions.Authentication;

            var pipeline = new PipelineBuilder().UseBasicAuthentication();
            Console.WriteLine(string.Join(",", pipeline.Steps));
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Extensions.Mvc.Formatters.Xml.MvcBuilderExtensions.md", """
            ---
            uid: Demo.Extensions.Mvc.Formatters.Xml.MvcBuilderExtensions
            example:
            - *content
            ---
            The following standalone program configures indented XML formatting via `AddXmlSerializationFormatters` and prints the setting.

            ```csharp
            // Program.cs
            using System;
            using Demo.Extensions.Mvc.Formatters.Xml;

            var builder = new FormatterBuilder().AddXmlSerializationFormatters(indent: true);
            Console.WriteLine($"Indent={builder.Indent}");
            ```
            """);
        repoDir.Write(".docfx/api/types/Demo.Extensions.Mvc.Formatters.Xml.UnrelatedMiddleware.md", """
            ---
            uid: Demo.Extensions.Mvc.Formatters.Xml.UnrelatedMiddleware
            example:
            - *content
            ---
            The following broken example intentionally fails compilation to verify unrelated pipeline examples are not compiled.

            ```csharp
            // Program.cs
            using Demo.Extensions.Mvc.Formatters.Xml;

            var m = new UnrelatedMiddleware();
            THIS_SYMBOL_DOES_NOT_EXIST_PIPELINE(m.Label);
            ```
            """);

        await DocfxEnvironment.RunAgentsAsync(repoDir.Path, ct);
        await DocfxEnvironment.InitGitRepoAsync(repoDir.Path, ct);
        return scenario;
    }

    public void Dispose()
    {
        Repository.Dispose();
        Ledgers.Dispose();
    }
}

/// <summary>Part 4a (Scenarios 13a, 13e-13g): scoped review of two selected UIDs from initialization to complete evidence, dirty projects, scope consistency and stale claims.</summary>
public sealed class UidScopedRepairTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task UidScopedRepair_ShouldCompleteOnlyTheSelectedScopeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        DocfxEnvironment.RequireDocfxCli();
        using var scenario = await UidScopedRepository.CreateAsync(ct);
        var uidRepo = scenario.Repository.Path;
        var ledgerDir = scenario.Ledgers;
        var tokenBuilderPage = scenario.TokenBuilderPage;
        var finalGateArgs = UidScopedRepository.FinalGateArgs;

        // 13a. Targeted two-UID scenario across two projects
        var twoUidLedger = ledgerDir.Combine("two-uid-ledger.json");
        var twoUidQueue = ledgerDir.Combine("two-uid-queue.md");
        string[] twoUidArgs = ["--operation", "repair", "--uid", "Demo.Data.TokenBuilder", "--uid", "Demo.Mvc.Filters.Diagnostics.ServerTimingFilter"];
        var twoUidInit = DocfxInProcess.Run(uidRepo, [.. twoUidArgs, "--init-behavioral-ledger", twoUidLedger, "--assessment-queue", twoUidQueue, .. finalGateArgs]);
        Assert.Equal(1, twoUidInit.ExitCode);
        Assert.False(DocfxReportAssert.Summary(twoUidInit.Report)["canClaimCompletion"]!.GetValue<bool>());
        DocfxReportAssert.NoError(twoUidInit.Report, "SAMPLE_COMPILE_FAILED");
        DocfxReportAssert.HasError(twoUidInit.Report, "BEHAVIORAL_REVIEW_INCOMPLETE");
        var s2 = DocfxReportAssert.Summary(twoUidInit.Report);
        Assert.Equal("repair", s2["operation"]!.GetValue<string>());
        Assert.True(s2["behaviorReviewRequired"]!.GetValue<bool>());
        Assert.Equal("scoped", s2["runMode"]!.GetValue<string>());
        Assert.Equal(3, s2["examplesInScope"]!.GetValue<int>());
        Assert.Equal(3, s2["examplesUnreviewed"]!.GetValue<int>());
        Assert.Equal(3, s2["samplesCompiled"]!.GetValue<int>());
        Assert.Equal(["Demo.Data.TokenBuilder", "Demo.Mvc.Filters.Diagnostics.ServerTimingFilter"], s2["selectedUids"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        var scope = twoUidInit.Report["scope"]!.AsObject();
        Assert.Equal("uid", scope["scopeKind"]!.GetValue<string>());
        Assert.Equal("repository", scope["sharedValidation"]!["apiDiscovery"]!.GetValue<string>());
        Assert.Equal("repository", scope["sharedValidation"]!["dependencyBuild"]!.GetValue<string>());
        Assert.Equal("uid-scoped", scope["sharedValidation"]!["sampleCompilation"]!.GetValue<string>());
        Assert.Equal("uid-scoped", scope["sharedValidation"]!["behavioralReview"]!.GetValue<string>());

        var twoUidLedgerDoc = BehavioralTestSupport.CloneLedger(twoUidLedger);
        Assert.Equal("scoped", twoUidLedgerDoc["scopeMode"]!.GetValue<string>());
        Assert.Equal("uid", twoUidLedgerDoc["scopeKind"]!.GetValue<string>());
        Assert.Equal(["Demo.Data.TokenBuilder", "Demo.Mvc.Filters.Diagnostics.ServerTimingFilter"], twoUidLedgerDoc["selectedUids"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(3, twoUidLedgerDoc["examples"]!.AsArray().Count);

        var queueText = await File.ReadAllTextAsync(twoUidQueue, ct);
        Assert.Contains("Operation: `repair`", queueText, StringComparison.Ordinal);
        Assert.Contains("Demo.Data.TokenBuilder", queueText, StringComparison.Ordinal);
        Assert.Contains("Behavioral Review Obligations", queueText, StringComparison.Ordinal);
        Assert.DoesNotContain("BrokenUnrelated", queueText, StringComparison.Ordinal);
        Assert.Contains("scoped-passed", queueText, StringComparison.Ordinal);

        // 13e. Explicitly selected unchanged examples stay in scope under --changed-only, and dirty-project behavior
        var savedTokenText = await File.ReadAllTextAsync(tokenBuilderPage, ct);
        try
        {
            await File.WriteAllTextAsync(tokenBuilderPage, savedTokenText.Replace("assembles comma-delimited records", "builds comma-delimited records", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var changedWithUid = DocfxInProcess.Run(uidRepo, [.. twoUidArgs, "--changed-only", "--behavioral-ledger", twoUidLedger, "--validate-samples"]).Report;
            Assert.Equal(3, DocfxReportAssert.Summary(changedWithUid)["examplesInScope"]!.GetValue<int>());
            Assert.Equal(3, DocfxReportAssert.Summary(changedWithUid)["samplesCompiled"]!.GetValue<int>());
            Assert.DoesNotContain(DocfxReportAssert.WarningObjects(changedWithUid), w => w["code"]?.GetValue<string>() == "PROJECT_DIRTY_SKIPPED");

            var projAfterEdit = DocfxInProcess.Run(uidRepo, "--project", "Demo.Data").Report;
            Assert.DoesNotContain(DocfxReportAssert.WarningObjects(projAfterEdit), w => w["code"]?.GetValue<string>() == "PROJECT_DIRTY_SKIPPED");
            Assert.Single(projAfterEdit["scope"]!["selectedProjects"]!.AsArray());

            var dryRunDirty = DocfxInProcess.Run(uidRepo, "--dry-run", "--project", "Demo.Data").Report;
            DocfxReportAssert.HasWarning(dryRunDirty, "PROJECT_DIRTY_SKIPPED");
            Assert.Empty(dryRunDirty["scope"]!["selectedProjects"]!.AsArray());
        }
        finally
        {
            await File.WriteAllTextAsync(tokenBuilderPage, savedTokenText, new UTF8Encoding(false), ct);
        }

        // 13f. Scope consistency between initialization and reconciliation
        DocfxReportAssert.HasError(DocfxInProcess.Run(uidRepo, "--operation", "repair", "--uid", "Demo.Data.TokenBuilder", "--behavioral-ledger", twoUidLedger).Report, "BEHAVIORAL_LEDGER_SCOPE_MISMATCH");
        DocfxReportAssert.HasError(DocfxInProcess.Run(uidRepo, "--operation", "repair", "--behavioral-ledger", twoUidLedger).Report, "BEHAVIORAL_LEDGER_SCOPE_MISMATCH");

        // 13g. Complete UID-scoped behavioral evidence passes with scoped-passed and canClaimCompletion=false
        var uidEvidenceLog = ledgerDir.Write("uid-run.log", "Alice,30\nWidget,49.99\ndb;dur=12.5\n");
        var completeTwoUidPath = ledgerDir.Combine("two-uid-complete.json");
        var completeTwoUid = BehavioralTestSupport.CloneLedger(twoUidLedger);
        foreach (var node in completeTwoUid["examples"]!.AsArray())
        {
            var ex = node!.AsObject();
            var uid = ex["uid"]!.GetValue<string>();
            var id = ex["exampleId"]!.GetValue<string>();
            ex["documentedOperation"] = $"{uid} primary operation";
            ex["consumerScenario"] = $"Executes {id} and verifies printed consumer output.";
            ex["authoritativeEvidence"] = $"src/ implementation for {uid}";
            ex["expectedObservation"] = $"Emits the exact formatted consumer output for {id}.";
            ex["actualObservation"] = $"Observed exact output line matching {id} expectation.";
            ex["observationEvidencePath"] = uidEvidenceLog;
            ex["executionCommand"] = "dotnet run --file Program.cs";
            ex["disposition"] = "verified-behavior";
            ex["transportStatus"] = new JsonObject { ["native"] = "Verified", ["docker"] = "Verified" };
        }
        BehavioralTestSupport.SaveLedger(completeTwoUidPath, completeTwoUid);

        var twoUidPassed = DocfxInProcess.Run(uidRepo, [.. twoUidArgs, "--behavioral-ledger", completeTwoUidPath, .. finalGateArgs]);
        Assert.Equal(0, twoUidPassed.ExitCode);
        Assert.Empty(DocfxReportAssert.Errors(twoUidPassed.Report));
        var sp = DocfxReportAssert.Summary(twoUidPassed.Report);
        Assert.False(sp["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(3, sp["examplesInScope"]!.GetValue<int>());
        Assert.Equal(3, sp["examplesReviewed"]!.GetValue<int>());
        Assert.Equal(3, sp["examplesBehaviorVerified"]!.GetValue<int>());
        Assert.Equal(0, sp["examplesUnreviewed"]!.GetValue<int>());
        Assert.Equal(3, sp["samplesCompiled"]!.GetValue<int>());
        Assert.Equal("scoped-passed", sp["completionState"]!.GetValue<string>());

        // Stale claim on selected UID blocks scoped completion
        try
        {
            await File.WriteAllTextAsync(tokenBuilderPage, savedTokenText.Replace("assembles comma-delimited records", "emits a changed claim", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var uidStale = DocfxInProcess.Run(uidRepo, [.. twoUidArgs, "--behavioral-ledger", completeTwoUidPath]);
            DocfxReportAssert.HasError(uidStale.Report, "BEHAVIORAL_EVIDENCE_STALE");
            Assert.Equal(1, uidStale.ExitCode);
            Assert.Equal("scoped-failed", DocfxReportAssert.Summary(uidStale.Report)["completionState"]!.GetValue<string>());
        }
        finally
        {
            await File.WriteAllTextAsync(tokenBuilderPage, savedTokenText, new UTF8Encoding(false), ct);
        }

        // Shared cross-reference validation remains active under --uid scope
        try
        {
            await File.WriteAllTextAsync(tokenBuilderPage, savedTokenText + "\nSee [Append](xref:Demo.Data.TokenBuilder.Append(System.String)).\n", new UTF8Encoding(false), ct);
            DocfxReportAssert.HasError(DocfxInProcess.Run(uidRepo, [.. twoUidArgs, "--behavioral-ledger", completeTwoUidPath]).Report, "XREF_MEMBER_LINK");
        }
        finally
        {
            await File.WriteAllTextAsync(tokenBuilderPage, savedTokenText, new UTF8Encoding(false), ct);
        }
    }
}

/// <summary>Part 4b (Scenarios 13b-13d): single-fence, unknown, ambiguous, multi-project and namespace <c>--uid</c> selection.</summary>
public sealed class UidSelectionTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task UidSelection_ShouldResolveExactlyTheRequestedExamplesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scenario = await UidScopedRepository.CreateAsync(ct);
        var uidRepo = scenario.Repository.Path;
        var ledgerDir = scenario.Ledgers;

        // 13b. Individual example selection via uid#ordinal
        var singleFenceLedger = ledgerDir.Combine("single-fence.json");
        var singleFenceRes = DocfxInProcess.Run(uidRepo, "--operation", "repair", "--uid", "Demo.Data.TokenBuilder#2", "--init-behavioral-ledger", singleFenceLedger, "--build-api-model", "--validate-samples").Report;
        Assert.Equal(1, DocfxReportAssert.Summary(singleFenceRes)["examplesInScope"]!.GetValue<int>());
        Assert.Equal(1, DocfxReportAssert.Summary(singleFenceRes)["samplesCompiled"]!.GetValue<int>());
        Assert.Equal(["Demo.Data.TokenBuilder#2"], DocfxReportAssert.Summary(singleFenceRes)["selectedUids"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        var sfDoc = BehavioralTestSupport.CloneLedger(singleFenceLedger);
        Assert.Single(sfDoc["examples"]!.AsArray());
        Assert.Equal("Demo.Data.TokenBuilder#2", sfDoc["examples"]![0]!["exampleId"]!.GetValue<string>());

        // 13c. Unknown and ambiguous UIDs fail clearly without expanding repository-wide
        var badLedger = ledgerDir.Combine("should-not-exist.json");
        var unknownUid = DocfxInProcess.Run(uidRepo, "--operation", "repair", "--uid", "Demo.Data.DoesNotExist", "--init-behavioral-ledger", badLedger);
        DocfxReportAssert.HasError(unknownUid.Report, "UID_SELECTOR_NOT_FOUND");
        Assert.Equal(1, unknownUid.ExitCode);
        Assert.False(DocfxReportAssert.Summary(unknownUid.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Empty(unknownUid.Report["scope"]!["selectedProjects"]!.AsArray());
        Assert.False(File.Exists(badLedger));

        var ambiguousUid = DocfxInProcess.Run(uidRepo, "--operation", "repair", "--uid", "SharedResult");
        DocfxReportAssert.HasError(ambiguousUid.Report, "UID_SELECTOR_AMBIGUOUS");
        Assert.Equal(1, ambiguousUid.ExitCode);
        Assert.False(DocfxReportAssert.Summary(ambiguousUid.Report)["canClaimCompletion"]!.GetValue<bool>());
        Assert.Empty(ambiguousUid.Report["scope"]!["selectedProjects"]!.AsArray());

        DocfxReportAssert.HasError(DocfxInProcess.Run(uidRepo, "--operation", "repair", "--uid", "Demo.Data.TokenBuilder#99").Report, "UID_SELECTOR_NOT_FOUND");

        // 13d. Eval #135 pipeline scenario (reuses API model already built in 13b)
        var eval135Ledger = ledgerDir.Combine("eval135-ledger.json");
        var eval135Res = DocfxInProcess.Run(uidRepo, "--operation", "repair",
            "--uid", "Demo.Extensions.Authentication.ApplicationBuilderExtensions",
            "--uid", "Demo.Extensions.Mvc.Formatters.Xml.MvcBuilderExtensions",
            "--init-behavioral-ledger", eval135Ledger,
            "--validate-samples").Report;
        DocfxReportAssert.NoError(eval135Res, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(2, DocfxReportAssert.Summary(eval135Res)["examplesInScope"]!.GetValue<int>());
        Assert.Equal(2, DocfxReportAssert.Summary(eval135Res)["samplesCompiled"]!.GetValue<int>());
        Assert.False(DocfxReportAssert.Summary(eval135Res)["canClaimCompletion"]!.GetValue<bool>());

        // Namespace UID selection remains compatible
        var nsUidRes = DocfxInProcess.Run(uidRepo, "--uid", "Demo.Extensions.Authentication", "--validate-samples");
        Assert.Equal(0, nsUidRes.ExitCode);
        Assert.Equal(1, DocfxReportAssert.Summary(nsUidRes.Report)["namespacePagesValidated"]!.GetValue<int>());
        Assert.Equal(2, DocfxReportAssert.Summary(nsUidRes.Report)["samplesCompiled"]!.GetValue<int>());
    }
}

/// <summary>Part 4c (Scenario 13h): run-actions <c>--uid</c> planning, generation and verification preserve siblings and the manifest.</summary>
public sealed partial class UidScopedRunActionsTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"<!-- docfx-run-actions:start -->")]
    private static partial Regex RunActionStartMarkerRegex();

    [Fact]
    public async Task UidScopedRunActions_ShouldPreserveSiblingsAndManifestAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scenario = await UidScopedRepository.CreateAsync(ct);
        var uidRepo = scenario.Repository.Path;

        // 13h. Run-actions --uid planning, invalid selector rejection, generation/verification, sibling & manifest preservation
        var planRes = await DocfxEnvironment.RunGenerateRunActionsAsync(uidRepo, ["--run-action-plan", "--uid", "Demo.Data.TokenBuilder", "--uid", "Demo.Mvc.Filters.Diagnostics.ServerTimingFilter", "--json"], ct);
        var plan = DocfxEnvironment.ParseJsonOutput(planRes, "run-action-plan uid").AsObject();
        Assert.Equal(0, planRes.ExitCode);
        Assert.Equal("uid", plan["scopeMode"]!.GetValue<string>());
        Assert.Equal(3, plan["summary"]!["total"]!.GetValue<int>());

        Assert.Equal(3, (await DocfxEnvironment.RunGenerateRunActionsAsync(uidRepo, ["--run-action-plan", "--uid", "Demo.DoesNotExist", "--json"], ct)).ExitCode);
        Assert.Equal(3, (await DocfxEnvironment.RunGenerateRunActionsAsync(uidRepo, ["--run-action-plan", "--uid", "SharedResult", "--json"], ct)).ExitCode);

        using var raUidDir = new TempDirectory();
        raUidDir.Write("docfx.json", """
            {
              "build": {
                "content": [{ "files": ["docs/*.md"] }],
                "template": ["default", "modern"],
                "dest": "_site"
              }
            }
            """);
        var alphaPath = raUidDir.Write("docs/Alpha.md", """
            ---
            uid: Demo.Alpha
            example: *content
            ---
            Alpha fences.

            ```csharp
            using System;
            Console.WriteLine("alpha-1");
            ```

            ```csharp
            using System;
            Console.WriteLine("alpha-2");
            ```
            """);
        var betaPath = raUidDir.Write("docs/Beta.md", """
            ---
            uid: Demo.Beta
            example: *content
            ---
            Beta fence.

            ```csharp
            using System;
            Console.WriteLine("beta-1");
            ```
            """);
        var raMockEngine = scenario.Ledgers.Write("ra-uid-mock-csrun.ps1", "param([string]$ManifestJson)\n[Console]::WriteLine('ok')\n");

        var raFullRes = await DocfxEnvironment.RunGenerateRunActionsAsync(raUidDir.Path, ["--summary-json"], ct);
        var raFull = DocfxEnvironment.ParseJsonOutput(raFullRes, "ra full").AsObject();
        Assert.Equal(0, raFullRes.ExitCode);
        Assert.Equal(3, raFull["total"]!.GetValue<int>());

        var betaHashBefore = BehavioralTestSupport.FileSha256(betaPath);
        var alphaTextBefore = await File.ReadAllTextAsync(alphaPath, ct);
        Assert.Equal(2, RunActionStartMarkerRegex().Count(alphaTextBefore));

        await File.WriteAllTextAsync(alphaPath, alphaTextBefore.Replace("alpha-1", "alpha-1-updated", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        var raScopedRes = await DocfxEnvironment.RunGenerateRunActionsAsync(raUidDir.Path, ["--uid", "Demo.Alpha#1", "--verify", "Native", "--engine-path", raMockEngine, "--summary-json"], ct);
        var raScoped = DocfxEnvironment.ParseJsonOutput(raScopedRes, "ra scoped").AsObject();
        Assert.Equal(0, raScopedRes.ExitCode);
        Assert.Equal("uid", raScoped["scopeMode"]!.GetValue<string>());
        Assert.Equal("uid", raScoped["verifyScope"]!.GetValue<string>());
        Assert.Equal(1, raScoped["total"]!.GetValue<int>());
        Assert.Equal(1, raScoped["verification"]!["executed"]!.GetValue<int>());
        Assert.Equal(1, raScoped["verified"]!.GetValue<int>());
        Assert.Equal(["Demo.Alpha#1"], DocfxEnvironment.ToStringArray(raScoped["selectedUids"]));

        Assert.Equal(betaHashBefore, BehavioralTestSupport.FileSha256(betaPath));
        Assert.Equal(2, RunActionStartMarkerRegex().Count(await File.ReadAllTextAsync(alphaPath, ct)));
        var mergedManifest = JsonNode.Parse(await File.ReadAllTextAsync(raUidDir.Combine("run-actions.manifest.json"), ct))!.AsObject();
        Assert.Equal(3, mergedManifest["examples"]!.AsArray().Count);
    }
}
