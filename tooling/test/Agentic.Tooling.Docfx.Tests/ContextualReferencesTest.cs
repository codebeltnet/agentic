using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Verifies curated reference destinations in skill docs and confirms contextual references complement
/// concise, runnable, and bound-excerpt examples without bypassing DocFX validation or completion gates.
/// </summary>
public sealed partial class ContextualReferencesTest(ITestOutputHelper output) : Test(output)
{
    private const string PinnedRevision = "84b13767cb9484f8f3a36a71875662edfdb3e511";

    private static readonly string[] UsagePaths =
    [
        "app/Codebelt.Extensions.Xunit.Hosting.BootstrapperMinimalWorker.App/Program.cs",
        "test/Codebelt.Extensions.Xunit.Hosting.FunctionalTests/BootstrapperMinimalWorkerApplicationTestTest.cs",
        "test/Codebelt.Extensions.Xunit.Hosting.FunctionalTests/Codebelt.Extensions.Xunit.Hosting.FunctionalTests.csproj",
    ];

    [GeneratedRegex(@"\]\((https://github\.com/[^)]+)\)")]
    private static partial Regex GitHubLinkRegex();

    [Theory]
    [InlineData("contextual-source-references.md", "main", false)]
    [InlineData("one-shot-examples.md", PinnedRevision, true)]
    public void CuratedReferenceDestinations_ShouldMatchPinnedPaths(string fileName, string gitRef, bool includeFixtureSource)
    {
        var path = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "references", fileName);
        var content = File.ReadAllText(path);

        var actual = GitHubLinkRegex().Matches(content)
            .Select(m => m.Groups[1].Value)
            .OrderBy(static url => url, StringComparer.Ordinal)
            .ToArray();

        IEnumerable<string> paths = includeFixtureSource
            ? [.. UsagePaths, "src/Codebelt.Extensions.Xunit.Hosting/ManagedApplicationFixture.cs"]
            : UsagePaths;
        var expected = paths
            .Select(p => $"https://github.com/codebeltnet/xunit/blob/{gitRef}/{p}")
            .OrderBy(static url => url, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ContextualReferences_ShouldComplementExamplesWithoutBypassingValidationAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();

        dir.Write("src/Inventory.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        dir.Write("src/StockQuantity.cs", """
            namespace Acme.Inventory;
            public sealed record StockQuantity(int Value)
            {
                public static StockQuantity Parse(string text) => new(int.Parse(text));
            }
            """);
        dir.Write("samples/Quantity/Quantity.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup><ItemGroup><ProjectReference Include=\"../../src/Inventory.csproj\" /></ItemGroup></Project>");
        dir.Write("samples/Quantity/Program.cs", """
            using System;
            using Acme.Inventory;
            Console.WriteLine(StockQuantity.Parse(args.Length == 0 ? "42" : args[0]).Value);
            """);
        dir.Write(".docfx/docfx.json", """
            {"metadata":[{"src":[{"src":"../","files":["src/Inventory.csproj"]}],"dest":"api","properties":{"TargetFramework":"net10.0"}}],"build":{"content":[{"files":["*.md"],"exclude":["api/namespaces/**","api/types/**"]}],"overwrite":[{"files":["api/namespaces/**/*.md","api/types/**/*.md"]}],"dest":"_site"}}
            """);
        dir.Write(".docfx/api/namespaces/Acme.Inventory.md", """
            ---
            uid: Acme.Inventory
            summary: *content
            ---
            Parse inventory quantities from text before reporting stock levels. Use `StockQuantity.Parse` to obtain the numeric value for a stock report.

            Available on .NET 10.0.
            """);

        const string page = ".docfx/api/types/Acme.Inventory.StockQuantity.md";
        const string header = "---\nuid: Acme.Inventory.StockQuantity\nexample:\n- *content\n---\n";
        const string simple = """
            Parse a stock quantity from text and print its numeric value.

            ```csharp
            // Program.cs
            using System;
            using Acme.Inventory;
            Console.WriteLine(StockQuantity.Parse("42").Value);
            ```

            Expected output: `42`.
            """;

        dir.Write(page, header + simple);
        var plain = RunCheck(dir.Path);
        AssertNoSampleErrors(plain);
        var processes = DocfxReportAssert.Summary(plain)["processes"]!.AsObject();
        foreach (var proc in new[] { "dotnet", "msbuild", "docfx", "gh" })
        {
            Assert.Equal(0, processes[proc]!.GetValue<int>());
        }

        const string related = "Related: [quantity implementation](../../../src/StockQuantity.cs).";
        const string exploration = """
            ### Further exploration

            The maintained [quantity application](../../../samples/Quantity/Program.cs) accepts command-line input as well as the default value. Its [project](../../../samples/Quantity/Quantity.csproj) shows how a console consumer references the inventory library.
            """;

        var runnable = header + simple + "\n\nRun the maintained application with `dotnet run --project samples/Quantity/Quantity.csproj -- 42` from the repository root using the .NET 10 SDK.\n\n" + exploration + "\n\n" + related + "\n";
        var fullPagePath = dir.Write(page, runnable);
        var beforeBytes = await File.ReadAllBytesAsync(fullPagePath, ct);

        var compiled = RunCheck(dir.Path, "--validate-samples");
        AssertNoSampleErrors(compiled);
        var compiledSummary = DocfxReportAssert.Summary(compiled);
        Assert.Equal(1, compiledSummary["samplesCompiled"]!.GetValue<int>());
        Assert.False(compiledSummary["canClaimCompletion"]!.GetValue<bool>());
        Assert.False(compiledSummary["fullVerificationRan"]!.GetValue<bool>());
        Assert.NotEmpty(compiledSummary["remainingGates"]!.AsArray());

        var runResult = await BuiltDocfxApp.RunAsync(
            DocfxEnvironment.DotnetPath,
            ["run", "--project", dir.Combine("samples", "Quantity", "Quantity.csproj"), "--disable-build-servers", "--", "42"],
            dir.Path,
            ct);
        Assert.True(runResult.ExitCode == 0 && runResult.StdOut.Trim() == "42",
            $"Runnable exploration example failed (exit={runResult.ExitCode}): {runResult.StdOut}{runResult.StdErr}");
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(fullPagePath, ct));

        const string partial = """
            This non-standalone excerpt prints the parsed quantity inside the maintained console application. It omits imports and command-line setup, requires the .NET 10 SDK and referenced inventory project, and is compiled in that project context; no execution of this excerpt is claimed.

            ```csharp
            // docfx-context: samples/Quantity/Quantity.csproj
            // docfx-source: samples/Quantity/Program.cs
            Console.WriteLine(StockQuantity.Parse(args.Length == 0 ? "42" : args[0]).Value);
            ```

            Expected output with no arguments: `42`.
            """;
        dir.Write(page, header + partial + "\n\n" + exploration + "\n\n" + related + "\n");
        var bound = RunCheck(dir.Path, "--validate-samples");
        AssertNoSampleErrors(bound);
        Assert.Equal(1, DocfxReportAssert.Summary(bound)["samplesCompiled"]!.GetValue<int>());

        // Optional references never fulfill the C# obligation or hide a compiler failure.
        dir.Write(page, header + "Read the maintained application to parse stock quantities.\n\n" + exploration + "\n\n" + related + "\n");
        var linksOnly = RunCheck(dir.Path);
        DocfxReportAssert.HasError(linksOnly, "EXAMPLE_MISSING", "links must not replace required C#");

        dir.Write(page, runnable.Replace("StockQuantity.Parse(\"42\")", "StockQuantity.Missing(\"42\")", StringComparison.Ordinal));
        var broken = RunCheck(dir.Path, "--validate-samples");
        DocfxReportAssert.HasError(broken, "SAMPLE_COMPILE_FAILED", "links must not bypass compilation");
    }

    private static JsonObject RunCheck(string repoRoot, params string[] extraArgs)
    {
        var result = DocfxInProcess.Run(repoRoot, extraArgs);
        Assert.True(result.ExitCode is 0 or 1, $"Validator failed with exit {result.ExitCode}: {result.StdOut}{result.StdErr}");
        return result.Report;
    }

    private static void AssertNoSampleErrors(JsonObject report)
    {
        var failures = DocfxReportAssert.ErrorObjects(report)
            .Where(e =>
            {
                var code = e["code"]?.GetValue<string>() ?? string.Empty;
                return code.StartsWith("SAMPLE_", StringComparison.Ordinal) || code.StartsWith("EXAMPLE_", StringComparison.Ordinal);
            })
            .ToList();
        Assert.True(failures.Count == 0, $"Unexpected sample/example diagnostics: {string.Join("; ", failures.Select(f => f.ToJsonString()))}");
    }
}
