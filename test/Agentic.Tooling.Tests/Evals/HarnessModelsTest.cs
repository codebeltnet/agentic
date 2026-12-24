using System.Text;
using System.Text.Json;
using Agentic.Evals;
using Agentic.Tooling.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Fast in-process tests of <see cref="HarnessModelsCommand"/> and <see cref="EvalProbeEnvironment"/>
/// covering Claude, Codex, OpenCode v1, OpenCode v2 (+ #variant), availability metadata, and probe isolation.
/// Uses fake local shims and fixtures only; never invokes a real AI CLI or model API.
/// </summary>
[Trait("Category", "Integration")]
public sealed class HarnessModelsTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string RepoRoot = SkillScript.RepositoryRoot;

    [Fact]
    public async Task RunAsync_ShouldRejectMissingAndUnsupportedRunnerWithoutPrompting()
    {
        var ct = TestContext.Current.CancellationToken;
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var missingExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions(null, null, null, false, RepoRoot), stdout, stderr, ct);
        Assert.Equal(2, missingExit);
        Assert.Contains("Runner is required. Supported runner IDs: claude, codex, opencode.", stderr.ToString(), StringComparison.Ordinal);

        stdout = new StringWriter();
        stderr = new StringWriter();
        var unsupportedExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("github-copilot", null, null, false, RepoRoot), stdout, stderr, ct);
        Assert.Equal(2, unsupportedExit);
        Assert.Contains("Unsupported runner 'github-copilot'. Supported runner IDs: claude, codex, opencode.", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldHandleClaudeReferenceCatalogExplicitFullIdAndRejectAliases()
    {
        var ct = TestContext.Current.CancellationToken;
        var referencePath = Path.Combine(RepoRoot, "src", "Codebelt.Agentic.Cli", "Evals", "Resources", "eval-runners", "claude", "reference.json");
        using var refDoc = JsonDocument.Parse(await File.ReadAllTextAsync(referencePath, ct));
        var referenceModel = refDoc.RootElement.GetProperty("model").GetString()!;

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var catalogExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("claude", referencePath, null, false, RepoRoot), stdout, stderr, ct);
        Assert.Equal(0, catalogExit);
        using var catalogDoc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal(HarnessModelsCommand.Schema, catalogDoc.RootElement.GetProperty("schema").GetString());
        Assert.Equal("claude", catalogDoc.RootElement.GetProperty("runner").GetString());
        Assert.Equal("Claude Code", catalogDoc.RootElement.GetProperty("harness").GetString());
        Assert.Contains(catalogDoc.RootElement.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("id").GetString() == referenceModel);

        // Explicit well-formed full id preserved verbatim
        stdout = new StringWriter();
        stderr = new StringWriter();
        var explicitExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("claude", referencePath, "claude-sonnet-4-6", false, RepoRoot), stdout, stderr, ct);
        Assert.Equal(0, explicitExit);
        using var explicitDoc = JsonDocument.Parse(stdout.ToString());
        Assert.Contains(explicitDoc.RootElement.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("id").GetString() == "claude-sonnet-4-6");

        // Moving alias rejected
        stdout = new StringWriter();
        stderr = new StringWriter();
        var aliasExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("claude", referencePath, "opus", false, RepoRoot), stdout, stderr, ct);
        Assert.Equal(2, aliasExit);
        Assert.Contains("not a full Claude model id", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldPreserveAllModelsMetadataAndFilterNonTextOperations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, """
            {
              "models": [
                { "id": "gpt-6-luna", "display_name": "GPT-6 Luna", "availability": "paid", "operation": "language" },
                { "id": "free-model", "providerID": "provider-free", "displayName": "Free Model", "isFree": true, "operation": "chat" },
                { "id": "provider-paid/Paid.Model", "name": "Paid Model", "pricing": { "input": 1.5, "output": 2.0 }, "operation": "completion" },
                { "id": "opencode/zero-cost", "cost": { "input": 0, "output": 0, "cache": { "read": 0 } } },
                { "id": "provider-unknown/Unknown_Model" },
                { "id": "openai/text-embedding-3", "operation": "embedding" }
              ]
            }
            """, new UTF8Encoding(false), ct);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("opencode", catalog, "provider-paid/Paid.Model", false, RepoRoot), stdout, stderr, ct);
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout.ToString());
        var models = doc.RootElement.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(5, models.Length);
        Assert.DoesNotContain(models, m => m.GetProperty("id").GetString() == "openai/text-embedding-3");
        Assert.Contains(models, m => m.GetProperty("id").GetString() == "provider-free/free-model" && m.GetProperty("availability").GetString() == "free");
        Assert.Contains(models, m => m.GetProperty("id").GetString() == "provider-paid/Paid.Model" && m.GetProperty("availability").GetString() == "paid");
        Assert.Contains(models, m => m.GetProperty("id").GetString() == "opencode/zero-cost" && m.GetProperty("availability").GetString() == "free");
        Assert.Contains(models, m => m.GetProperty("id").GetString() == "provider-unknown/Unknown_Model" && m.GetProperty("availability").GetString() == "unknown");

        // Missing RequireModel fails closed
        stdout = new StringWriter();
        stderr = new StringWriter();
        var missingModelExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("codex", catalog, "not-in-catalog", false, RepoRoot), stdout, stderr, ct);
        Assert.Equal(2, missingModelExit);
        Assert.Contains("Required model 'not-in-catalog' was not returned", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ParseOpenCodeV1AndV2Catalogs_ShouldExtractSelectorsMetadataAndVariants()
    {
        const string v1Text = """
            openai/gpt-5
            {
              "display_name": "GPT-5",
              "cost": { "input": 1.25, "output": 10.0 }
            }
            opencode/free-mini
            {
              "name": "Free Mini",
              "cost": { "input": 0, "output": 0 }
            }
            """;
        var v1 = HarnessModelsCommand.ParseOpenCodeV1TextCatalog(v1Text);
        Assert.Equal(2, v1.Count);
        Assert.Equal(("openai/gpt-5", "paid"), (v1[0].Id, v1[0].Availability));
        Assert.Equal(("opencode/free-mini", "free"), (v1[1].Id, v1[1].Availability));

        const string v2List = "anthropic/claude-4\nopenai/gpt-5\n";
        const string v2Api = """
            {
              "data": [
                {
                  "providerID": "anthropic",
                  "id": "claude-4",
                  "name": "Claude 4",
                  "cost": { "input": 3, "output": 15 },
                  "variants": [{ "id": "high" }, { "id": "max" }]
                }
              ]
            }
            """;
        var v2 = HarnessModelsCommand.ParseOpenCodeV2Catalog(v2List, v2Api, "anthropic/claude-4#high");
        Assert.Equal(3, v2.Count);
        Assert.Contains(v2, m => m.Id == "anthropic/claude-4" && m.DisplayName == "Claude 4" && m.Availability == "paid");
        Assert.Contains(v2, m => m.Id == "anthropic/claude-4#high" && m.Source == "opencode api model.list variant");
        Assert.Contains(v2, m => m.Id == "openai/gpt-5" && m.Availability == "unknown");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ShouldAskOpenCodeV1ToRefreshItsCatalogOnlyWhenRequested(bool refresh)
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var binDir = temp.File("bin");
        Directory.CreateDirectory(binDir);
        // The fake answers only the exact discovery arguments, so an unrequested or missing --refresh fails discovery.
        await File.WriteAllTextAsync(Path.Combine(binDir, "opencode.ps1"), $$"""
            if ($args -contains '--version') {
                Write-Output 'opencode 1.0.0'
                exit 0
            }
            if (($args -join ' ') -ceq '{{(refresh ? "models --verbose --refresh" : "models --verbose")}}') {
                Write-Output 'openai/gpt-5'
                Write-Output '{ "display_name": "GPT-5" }'
                exit 0
            }
            exit 1
            """, new UTF8Encoding(false), ct);
        var pwshPath = EvalProbeEnvironment.ResolveExternalCommand("pwsh")?.FileName;
        Assert.NotNull(pwshPath);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("opencode", null, null, refresh, RepoRoot, PathOverride: binDir, PwshPathOverride: pwshPath),
            stdout, stderr, ct);

        Assert.True(exit == 0, $"OpenCode v1 discovery failed: {stderr}");
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Contains(doc.RootElement.GetProperty("models").EnumerateArray(), m => m.GetProperty("id").GetString() == "openai/gpt-5");
    }

    [Fact]
    public async Task RunAsync_ShouldDiscoverOpenCodeV2ViaFakeCliAndRejectRefresh()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var binDir = temp.File("bin");
        Directory.CreateDirectory(binDir);
        var shimPath = Path.Combine(binDir, "opencode.ps1");
        await File.WriteAllTextAsync(shimPath, """
            if ($args -contains '--version') {
                Write-Output 'opencode v2.4.5'
                exit 0
            }
            if ($args.Count -eq 1 -and $args[0] -eq 'models') {
                Write-Output 'anthropic/claude-4'
                exit 0
            }
            if ($args.Count -ge 2 -and $args[0] -eq 'api' -and $args[1] -eq 'model.list') {
                Write-Output '{"data":[{"providerID":"anthropic","id":"claude-4","name":"Claude 4","cost":{"input":3},"variants":[{"id":"high"}]}]}'
                exit 0
            }
            exit 1
            """, new UTF8Encoding(false), ct);

        var pwshPath = EvalProbeEnvironment.ResolveExternalCommand("pwsh")?.FileName;
        Assert.NotNull(pwshPath);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var okExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("opencode", null, "anthropic/claude-4#high", false, RepoRoot, PathOverride: binDir, PwshPathOverride: pwshPath),
            stdout, stderr, ct);
        Assert.True(okExit == 0, $"OpenCode v2 discovery failed: {stderr}");
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Contains(doc.RootElement.GetProperty("models").EnumerateArray(),
            m => m.GetProperty("id").GetString() == "anthropic/claude-4#high");

        stdout = new StringWriter();
        stderr = new StringWriter();
        var refreshExit = await HarnessModelsCommand.RunAsync(
            new HarnessModelsOptions("opencode", null, null, true, RepoRoot, PathOverride: binDir, PwshPathOverride: pwshPath),
            stdout, stderr, ct);
        Assert.Equal(2, refreshExit);
        Assert.Contains("no explicit refresh flag", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void EvalProbeEnvironment_ShouldIsolateProbeAndRejectSystemTempDirectories()
    {
        var probe = ProbeEnvironment.CreateProbeEnvironment();
        Assert.True(probe.ContainsKey("TEMP") && probe.ContainsKey("TMP"));
        Assert.Equal(probe["TEMP"], probe["TMP"]);
        Assert.Equal("1", probe["CI"]);
        Assert.Equal("1", probe["NO_COLOR"]);
        Assert.False(probe.ContainsKey("HOME"));
        Assert.False(probe.ContainsKey("USERPROFILE"));
        Assert.False(probe.ContainsKey("OPENCODE_CONFIG"));
        Assert.False(ProbeEnvironment.IsSystemDirectory(probe["TEMP"]));
        Assert.True(ProbeEnvironment.IsDirectoryWritable(probe["TEMP"]));

        Assert.True(EvalProbeEnvironment.IsOpenCodeV2Version("opencode v2.4.5"));
        Assert.True(EvalProbeEnvironment.IsOpenCodeV2Version("2.0.0-beta.1"));
        Assert.False(EvalProbeEnvironment.IsOpenCodeV2Version("1.9.3"));
    }
}
