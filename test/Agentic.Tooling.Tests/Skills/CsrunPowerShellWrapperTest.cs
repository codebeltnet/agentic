using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The generated csrun wrappers are PowerShell, so their syntax and their test-output check are verified by PowerShell itself:
/// one <c>pwsh</c> process parses every generated block with the PowerShell parser (nothing in a block is executed) and runs
/// the generated <c>Assert-CsrunTestOutput</c> function against summary samples.
/// </summary>
[Trait("Category", "Integration")]
public class CsrunPowerShellWrapperTest : Test
{
    private const string Header = "Test run summary: Passed! - C:\\work\\Sample.dll (net10.0|x64)";

    private const string Script = """
        $ErrorActionPreference = 'Stop'
        $data = Get-Content -LiteralPath $args[0] -Raw | ConvertFrom-Json
        $results = [ordered]@{}
        $assert = $null
        foreach ($block in $data.blocks) {
            $tokens = $null; $errors = $null
            $ast = [Management.Automation.Language.Parser]::ParseInput($block.text, [ref]$tokens, [ref]$errors)
            $statements = @($ast.EndBlock.Statements)
            $results[$block.name] = ($errors.Count -eq 0 -and $statements.Count -eq 1 -and
                $statements[0] -is [Management.Automation.Language.PipelineAst] -and $statements[0].Extent.Text.StartsWith('& {'))
            if (-not $assert) {
                $assert = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-CsrunTestOutput' }, $true)
            }
        }
        if (-not $assert) { throw 'No generated block defines Assert-CsrunTestOutput.' }
        . ([scriptblock]::Create($assert.Extent.Text))
        foreach ($sample in $data.summaries) {
            $accepted = $true
            try { Assert-CsrunTestOutput $sample.text } catch { $accepted = $false }
            $results["summary:$($sample.name)"] = $accepted
        }
        $results | ConvertTo-Json -Compress
        """;

    public CsrunPowerShellWrapperTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task GeneratedWrappers_ShouldParseAsOneScriptBlockAndAcceptOnlyACompletePassingTestSummary()
    {
        using var temp = new TempDirectory();
        var engine = Csrun.WriteFakeEngine(temp);
        var blocks = new JsonArray();
        foreach (var fixture in Csrun.SourceFixtures())
        {
            foreach (var enginePath in new[] { engine, null })
            {
                var pair = SampleArtifacts.BuildExecutionPair(Csrun.Fixture(fixture), Csrun.Image, enginePath);
                var label = $"{fixture}:{(enginePath is null ? "published" : "local")}";
                blocks.Add(new JsonObject { ["name"] = $"{label}:native", ["text"] = pair.Native });
                blocks.Add(new JsonObject { ["name"] = $"{label}:docker", ["text"] = pair.Docker });
            }
        }

        var summaries = new Dictionary<string, (string Text, bool Accepted)>
        {
            ["passing"] = (Summary(total: 1, failed: 0, succeeded: 1, skipped: 0), true),
            ["failed"] = (Summary(total: 1, failed: 1, succeeded: 0, skipped: 0), false),
            ["skipped"] = (Summary(total: 1, failed: 0, succeeded: 0, skipped: 1), false),
            ["zero-tests"] = (Summary(total: 0, failed: 0, succeeded: 0, skipped: 0), false),
            ["two-runs"] = (Summary(1, 0, 1, 0) + "\n" + Summary(1, 0, 1, 0), false),
            ["incomplete"] = (Header + "\n  total: 1\n  failed: 0", false),
            ["failed-run"] = (Summary(1, 0, 1, 0).Replace("Passed!", "Failed!", StringComparison.Ordinal), false),
            ["build-failed"] = ("build failed", false),
        };
        var input = temp.File("input.json");
        File.WriteAllText(input, new JsonObject
        {
            ["blocks"] = blocks,
            ["summaries"] = new JsonArray(summaries.Select(entry => (JsonNode)new JsonObject { ["name"] = entry.Key, ["text"] = entry.Value.Text }).ToArray()),
        }.ToJsonString(), new UTF8Encoding(false));
        var script = temp.File("check.ps1");
        File.WriteAllText(script, Script, new UTF8Encoding(false));

        var result = await SkillScript.RunAsync("pwsh", ["-NoProfile", "-NonInteractive", "-File", script, input], temp.Path, null, TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Stderr);
        var verdicts = JsonSerializer.Deserialize<Dictionary<string, bool>>(result.Stdout)!;
        foreach (var block in blocks)
        {
            var name = block!["name"]!.GetValue<string>();
            Assert.True(verdicts[name], $"{name} is not one outer PowerShell script block without syntax errors.");
        }

        foreach (var (name, (_, accepted)) in summaries)
        {
            Assert.True(verdicts[$"summary:{name}"] == accepted, $"Assert-CsrunTestOutput {(accepted ? "rejected" : "accepted")} the '{name}' summary.");
        }
    }

    private static string Summary(int total, int failed, int succeeded, int skipped) =>
        $"{Header}\n  total: {total}\n  failed: {failed}\n  succeeded: {succeeded}\n  skipped: {skipped}\n  duration: 1s 12ms";
}
