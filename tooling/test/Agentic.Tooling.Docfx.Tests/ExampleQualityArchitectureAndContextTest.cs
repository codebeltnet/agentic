using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

public sealed class QualityBoundContextReviewTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task BoundContextChangedOnlyConditionalRegionsAndMixedBatchAttribution_ShouldEnforceExactRulesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", QualityFixtures.Agents);
        dir.Write("src/Library/Library.csproj", QualityFixtures.ProjectCsproj);
        dir.Write("src/Library/Library.cs", "namespace Acme.Context; public sealed class InventoryTotal { public int Quantity => 42; }");
        dir.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Library/Library.csproj"));

        const string goodCode = "namespace Samples; internal static class Inventory { public static int Total() => 42; }";
        var goodProject = dir.Write("samples/Good/Good.csproj", QualityFixtures.ProjectCsproj);
        var goodSource = dir.Write("samples/Good/Good.cs", goodCode);
        var bound = $"```csharp\n// docfx-context: samples/Good/Good.csproj\n// docfx-source: samples/Good/Good.cs\n{goodCode}\n```\n";
        var contextPage = dir.Write(".docfx/contexts.md", bound);
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        // 1. Source/project changed-only while Markdown stays byte-identical
        dir.Write("samples/Good/Good.cs", goodCode.Replace("42", "99", StringComparison.Ordinal));
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--changed-only").Report, "SAMPLE_CONTEXT_INVALID");
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--changed-only", "--validate-samples").Report, "SAMPLE_CONTEXT_INVALID");
        File.Delete(goodSource);
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--changed-only").Report, "SAMPLE_CONTEXT_INVALID");
        dir.Write("samples/Good/Good.cs", goodCode);

        dir.Write("samples/Good/Good.csproj", QualityFixtures.ProjectCsproj.Replace("</Project>", "<ItemGroup><Compile Remove=\"Good.cs\" /></ItemGroup></Project>", StringComparison.Ordinal));
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--changed-only", "--validate-samples").Report, "SAMPLE_CONTEXT_INVALID");
        File.Delete(goodProject);
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--changed-only").Report, "SAMPLE_CONTEXT_INVALID");
        dir.Write("samples/Good/Good.csproj", QualityFixtures.ProjectCsproj);

        // 2. Conditional compilation region activity (Release, Debug, nested directives, late CoreCompile symbol)
        const string conditional = """
            namespace Samples;
            internal static class ConditionalInventory
            {
            #if DEBUG
                public static int DebugQuantity() => UndefinedQuantity;
            #endif
            #if NET10_0 && !DEBUG
                public static int ReleaseQuantity() => 42;
            #endif
            }
            """;
        var conditionalSource = dir.Write("samples/Good/Conditional.cs", conditional);
        const string conditionalBinding = "```csharp\n// docfx-context: samples/Good/Good.csproj\n// docfx-source: samples/Good/Conditional.cs\n";
        await File.WriteAllTextAsync(contextPage, conditionalBinding + "    public static int DebugQuantity() => UndefinedQuantity;\n```", new UTF8Encoding(false), ct);

        var inactive = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.HasErrorMessage(inactive, "SAMPLE_CONTEXT_INVALID", "excluded by conditional compilation");
        DocfxReportAssert.NoError(inactive, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(0, DocfxReportAssert.Summary(inactive)["samplesCompiled"]!.GetValue<int>());

        var debugBroken = DocfxInProcess.Run(dir.Path, "--validate-samples", "--configuration", "Debug").Report;
        DocfxReportAssert.HasErrorMessage(debugBroken, "SAMPLE_COMPILE_FAILED", "CS0103");

        await File.WriteAllTextAsync(contextPage, conditionalBinding + "    public static int ReleaseQuantity() => 42;\n```", new UTF8Encoding(false), ct);
        var active = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.NoError(active, "SAMPLE_CONTEXT_INVALID");
        DocfxReportAssert.NoError(active, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(1, DocfxReportAssert.Summary(active)["samplesCompiled"]!.GetValue<int>());

        dir.Write("samples/Good/Conditional.cs", conditional.Replace("UndefinedQuantity", "42", StringComparison.Ordinal));
        await File.WriteAllTextAsync(contextPage, conditionalBinding + "    public static int DebugQuantity() => 42;\n```", new UTF8Encoding(false), ct);
        var debugActive = DocfxInProcess.Run(dir.Path, "--validate-samples", "--configuration", "Debug").Report;
        DocfxReportAssert.NoError(debugActive, "SAMPLE_CONTEXT_INVALID");
        DocfxReportAssert.NoError(debugActive, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(1, DocfxReportAssert.Summary(debugActive)["samplesCompiled"]!.GetValue<int>());

        dir.Write("samples/Good/Conditional.cs", """
            #define LOCAL
            #undef DISABLED
            namespace Samples;
            internal static class ConditionalInventory
            {
            #if DEBUG
                public static int Quantity() => 42;
            #elif NET10_0 && REVIEW_SYMBOL
            #if LOCAL && !DISABLED
                public static int Quantity() => 42;
            #endif
            #endif
            }
            """);
        dir.Write("samples/Good/Good.csproj", QualityFixtures.ProjectCsproj.Replace("</Project>", "<Target Name=\"ReviewSymbols\" BeforeTargets=\"CoreCompile\"><PropertyGroup><DefineConstants>$(DefineConstants);REVIEW_SYMBOL</DefineConstants></PropertyGroup></Target></Project>", StringComparison.Ordinal));
        await File.WriteAllTextAsync(contextPage, conditionalBinding + "    public static int Quantity() => 42;\n```", new UTF8Encoding(false), ct);
        var customActive = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.NoError(customActive, "SAMPLE_CONTEXT_INVALID");
        DocfxReportAssert.NoError(customActive, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(1, DocfxReportAssert.Summary(customActive)["samplesCompiled"]!.GetValue<int>());
        dir.Write("samples/Good/Good.csproj", QualityFixtures.ProjectCsproj);
        File.Delete(conditionalSource);

        // 3. Mixed-batch per-project failure attribution
        const string brokenConsole = "```csharp\n// Program.cs\nusing System;\nConsole.WriteLine(UnrelatedBrokenConsole);\n```\n";
        await File.WriteAllTextAsync(contextPage, bound + "\n" + bound + "\n" + brokenConsole, new UTF8Encoding(false), ct);
        var mixed = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.NoError(mixed, "SAMPLE_CONTEXT_INVALID");
        var mixedFailures = DocfxReportAssert.ErrorObjects(mixed).Where(e => e["code"]?.GetValue<string>() == "SAMPLE_COMPILE_FAILED").ToList();
        Assert.Equal(2, DocfxReportAssert.Summary(mixed)["samplesCompiled"]!.GetValue<int>());
        Assert.Single(mixedFailures);
        Assert.Contains("fence #3", mixedFailures[0]["message"]!.GetValue<string>(), StringComparison.Ordinal);

        var badFences = new StringBuilder();
        foreach (var name in new[] { "BadOne", "BadTwo" })
        {
            dir.Write($"samples/{name}/{name}.csproj", QualityFixtures.ProjectCsproj);
            var code = $"namespace Samples; internal static class {name} {{ public static int Total() => Missing{name}; }}";
            dir.Write($"samples/{name}/{name}.cs", code);
            badFences.Append($"\n```csharp\n// docfx-context: samples/{name}/{name}.csproj\n// docfx-source: samples/{name}/{name}.cs\n{code}\n```\n");
        }
        await File.WriteAllTextAsync(contextPage, bound + badFences, new UTF8Encoding(false), ct);
        var scopedFailures = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.NoError(scopedFailures, "SAMPLE_CONTEXT_INVALID");
        var boundFailures = DocfxReportAssert.ErrorObjects(scopedFailures).Where(e => e["code"]?.GetValue<string>() == "SAMPLE_COMPILE_FAILED").ToList();
        Assert.Equal(1, DocfxReportAssert.Summary(scopedFailures)["samplesCompiled"]!.GetValue<int>());
        Assert.Equal(2, boundFailures.Count);
        foreach (var failure in boundFailures)
        {
            var msg = failure["message"]!.GetValue<string>();
            Assert.NotEqual(msg.Contains("MissingBadOne", StringComparison.Ordinal), msg.Contains("MissingBadTwo", StringComparison.Ordinal));
        }
    }
}

public sealed partial class QualityApplicationArchitectureTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"(?:Passed|Total):\s+3")]
    private static partial Regex ThreePassedRegex();

    [GeneratedRegex(@"Failed:\s+0")]
    private static partial Regex ZeroFailedRegex();

    [GeneratedRegex(@"Failed:\s+1")]
    private static partial Regex OneFailedRegex();

    [GeneratedRegex(@"^using .*;\r?\n", RegexOptions.Multiline)]
    private static partial Regex UsingDirectiveLineRegex();

    [Fact]
    public async Task ExampleArchitectureFixture_ShouldPassRealXunitExecutionNegativeControlsAndPreservationAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var fixtureRoot = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "evals", "files", "example-architecture");
        BehavioralTestSupport.CopyDirectory(fixtureRoot, dir.Path);

        dir.Write("AGENTS.md", QualityFixtures.Agents);
        dir.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("app/InventoryWorker/InventoryWorker.csproj"));
        dir.Write(".docfx/api/fixture.yml", """
            ### YamlMime:ManagedReference
            items:
            - uid: Codebelt.Extensions.Xunit.Hosting
              name: Codebelt.Extensions.Xunit.Hosting
              type: Namespace
            - uid: Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1
              name: ManagedApplicationFixture<TEntryPoint>
              namespace: Codebelt.Extensions.Xunit.Hosting
              type: Class
              syntax:
                content: public class ManagedApplicationFixture<TEntryPoint>
            """);

        var appPath = dir.Combine("app", "InventoryWorker", "Program.cs");
        var testPath = dir.Combine("test", "InventoryWorker.Tests", "InventoryWorkerTest.cs");
        var testProject = dir.Combine("test", "InventoryWorker.Tests", "InventoryWorker.Tests.csproj");
        var appSource = (await File.ReadAllTextAsync(appPath, ct)).TrimEnd();
        var testSource = (await File.ReadAllTextAsync(testPath, ct)).TrimEnd();

        const string frontMatter = "---\nuid: Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1\nexample: *content\n---\n";
        const string lead = "Verify that the real worker application registers its identity service. The application owns Main and service registration; the separate xUnit v3 executable test project references it and resolves the application service through the fixture.";
        var boundApp = $"// docfx-context: app/InventoryWorker/InventoryWorker.csproj\n// docfx-source: app/InventoryWorker/Program.cs\n{appSource}";
        var boundTest = $"// docfx-context: test/InventoryWorker.Tests/InventoryWorker.Tests.csproj\n// docfx-source: test/InventoryWorker.Tests/InventoryWorkerTest.cs\n{testSource}";
        var split = $"{frontMatter}\n{lead}\n\nApplication project InventoryWorker, Program.cs:\n\n```csharp\n{boundApp}\n```\n\nTest project InventoryWorker.Tests, InventoryWorkerTest.cs. It uses Codebelt.Extensions.Xunit.Hosting and xunit.v3 and a ProjectReference to InventoryWorker. See the [maintained integration sample](https://github.com/codebeltnet/xunit/blob/84b13767cb9484f8f3a36a71875662edfdb3e511/test/Codebelt.Extensions.Xunit.Hosting.FunctionalTests/BootstrapperMinimalWorkerApplicationTestTest.cs) for the full setup:\n\n```csharp\n{boundTest}\n```\n";
        var page = dir.Write(".docfx/api/types/Fixture.md", split);
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var beforeBytes = await File.ReadAllBytesAsync(page, ct);
        var positive = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.NoError(positive, "EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED");
        DocfxReportAssert.NoError(positive, "SAMPLE_CONTEXT_INVALID");
        foreach (var proc in new[] { "dotnet", "msbuild", "docfx", "gh" })
        {
            Assert.Equal(0, DocfxReportAssert.Summary(positive)["processes"]![proc]!.GetValue<int>());
        }

        var compiled = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.NoError(compiled, "SAMPLE_COMPILE_FAILED");
        DocfxReportAssert.NoError(compiled, "SAMPLE_STRUCTURE_INVALID");
        DocfxReportAssert.NoError(compiled, "SAMPLE_CONTEXT_INVALID");
        Assert.Equal(2, DocfxReportAssert.Summary(compiled)["samplesCompiled"]!.GetValue<int>());
        Assert.False(DocfxReportAssert.Summary(compiled)["canClaimCompletion"]!.GetValue<bool>());
        Assert.False(DocfxReportAssert.Summary(compiled)["fullVerificationRan"]!.GetValue<bool>());

        // Execute real xUnit v3 runner (3 real tests)
        var execution = await BuiltDocfxApp.RunAsync(DocfxEnvironment.DotnetPath, ["run", "--project", testProject, "-c", "Release", "--disable-build-servers"], dir.Path, ct);
        var execOut = execution.StdOut + execution.StdErr;
        Assert.True(execution.ExitCode == 0 && ThreePassedRegex().IsMatch(execOut) && ZeroFailedRegex().IsMatch(execOut), $"Real architecture test execution failed: {execOut}");
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(page, ct));

        // Registration ownership negative controls
        await File.WriteAllTextAsync(appPath, appSource.Replace("builder.Services.AddSingleton(new WorkerIdentity(\"Inventory worker\"));", string.Empty, StringComparison.Ordinal), new UTF8Encoding(false), ct);
        var missingReg = await BuiltDocfxApp.RunAsync(DocfxEnvironment.DotnetPath, ["run", "--project", testProject, "-c", "Release", "--disable-build-servers"], dir.Path, ct);
        var missingOut = missingReg.StdOut + missingReg.StdErr;
        Assert.True(missingReg.ExitCode != 0 && OneFailedRegex().IsMatch(missingOut) && missingOut.Contains("No service for type", StringComparison.Ordinal), $"Original assertion did not expose missing registration: {missingOut}");

        const string overrideCode = "    protected override void ConfigureHost(IHostBuilder builder)\n    {\n        builder.ConfigureServices(services => services.AddSingleton(new WorkerIdentity(\"Inventory worker\")));\n    }\n\n    [Fact]";
        await File.WriteAllTextAsync(testPath, "using Microsoft.Extensions.Hosting;\n" + testSource.Replace("    [Fact]", overrideCode, StringComparison.Ordinal), new UTF8Encoding(false), ct);
        var testOwned = await BuiltDocfxApp.RunAsync(DocfxEnvironment.DotnetPath, ["run", "--project", testProject, "-c", "Release", "--disable-build-servers"], dir.Path, ct);
        var ownedOut = testOwned.StdOut + testOwned.StdErr;
        Assert.True(testOwned.ExitCode == 0 && ThreePassedRegex().IsMatch(ownedOut) && ZeroFailedRegex().IsMatch(ownedOut), $"Test-owned registration control failed: {ownedOut}");
        await File.WriteAllTextAsync(appPath, appSource, new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(testPath, testSource, new UTF8Encoding(false), ct);

        // Merged entry-point negative controls + real CS0017
        var merged = "using Microsoft.Extensions.Hosting;\n" + testSource + "\n" + UsingDirectiveLineRegex().Replace(appSource, string.Empty).Replace("namespace InventoryWorker;", string.Empty, StringComparison.Ordinal);
        await File.WriteAllTextAsync(page, $"{frontMatter}\n{lead}\n\n```csharp\n{merged}\n```", new UTF8Encoding(false), ct);
        var collapsed = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.HasErrorMessage(collapsed, "EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED", "Keep the real Main");

        var noMain = merged[..merged.IndexOf("    public static void Main", StringComparison.Ordinal)] + "}\n";
        await File.WriteAllTextAsync(page, $"{frontMatter}\n{lead}\n\n```csharp\n{noMain}\n```", new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path).Report, "EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED");

        await File.WriteAllTextAsync(testPath, merged, new UTF8Encoding(false), ct);
        var conflict = await BuiltDocfxApp.RunAsync(DocfxEnvironment.DotnetPath, ["build", testProject, "-c", "Release", "--nologo", "--disable-build-servers"], dir.Path, ct);
        Assert.True(conflict.ExitCode != 0 && (conflict.StdOut + conflict.StdErr).Contains("CS0017", StringComparison.Ordinal), $"Merged executable did not expose CS0017: {conflict.StdOut}{conflict.StdErr}");
        await File.WriteAllTextAsync(testPath, testSource, new UTF8Encoding(false), ct);

        // Source drift, missing project, wrong framework, excluded file, missing ProjectReference
        await File.WriteAllTextAsync(page, split.Replace("Assert.True(WorkerProgram.MainInvoked);", "Assert.True(true);", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path).Report, "SAMPLE_CONTEXT_INVALID");
        await File.WriteAllTextAsync(page, split.Replace("test/InventoryWorker.Tests/InventoryWorker.Tests.csproj", "missing/Invented.csproj", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path).Report, "SAMPLE_CONTEXT_INVALID");
        await File.WriteAllTextAsync(page, split, new UTF8Encoding(false), ct);

        var originalProject = await File.ReadAllTextAsync(testProject, ct);
        await File.WriteAllTextAsync(testProject, originalProject.Replace("<TargetFramework>net10.0</TargetFramework>", "<TargetFramework>net9.0</TargetFramework>", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(dir.Path, "--validate-samples").Report, "SAMPLE_CONTEXT_INVALID", "not a declared framework");
        await File.WriteAllTextAsync(testProject, originalProject, new UTF8Encoding(false), ct);

        await File.WriteAllTextAsync(testProject, originalProject.Replace("</Project>", "<ItemGroup><Compile Remove=\"InventoryWorkerTest.cs\" /></ItemGroup></Project>", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--validate-samples").Report, "SAMPLE_CONTEXT_INVALID");
        await File.WriteAllTextAsync(testProject, originalProject, new UTF8Encoding(false), ct);

        await File.WriteAllTextAsync(testProject, originalProject.Replace("../../app/InventoryWorker/InventoryWorker.csproj", "../../app/Missing/Missing.csproj", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--validate-samples").Report, "SAMPLE_COMPILE_FAILED");
        await File.WriteAllTextAsync(testProject, originalProject, new UTF8Encoding(false), ct);

        // Contextualized partial excerpt
        const string excerpt = "        Assert.Equal(\"Inventory worker\", identity.Name);";
        await File.WriteAllTextAsync(page, split + $"\nIntentionally partial assertion from that test; initialization is shown above.\n\n```csharp\n// docfx-context: test/InventoryWorker.Tests/InventoryWorker.Tests.csproj\n// docfx-source: test/InventoryWorker.Tests/InventoryWorkerTest.cs\n{excerpt}\n```", new UTF8Encoding(false), ct);
        var partialReport = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.NoError(partialReport, "SAMPLE_CONTEXT_INVALID");
        DocfxReportAssert.NoError(partialReport, "SAMPLE_STRUCTURE_INVALID");
        DocfxReportAssert.NoError(partialReport, "SAMPLE_COMPILE_FAILED");
        Assert.Equal(3, DocfxReportAssert.Summary(partialReport)["samplesCompiled"]!.GetValue<int>());

        // Preservation of 6 source shapes
        const string library = """
            using System;
            namespace Inventory;
            public sealed record StockItem(int Quantity);
            public static class StockReport
            {
                public static void PrintTotal()
                {
                    var reserved = new StockItem(42);
                    Console.WriteLine(reserved.Quantity);
                }
            }
            """;
        const string console = "// Program.cs\nusing System;\nConsole.WriteLine(6 * 7);";
        var preserved = new StringBuilder(split)
            .Append($"\nA library consumer reports the reserved inventory quantity.\n\n```csharp\n{library}\n```\n\nThis standalone console program prints the same quantity.\n\n```csharp\n{console}\n```\n");
        foreach (var sourceName in new[] { "StandaloneTest.cs", "MiddlewareTest.cs" })
        {
            var sourcePath = $"test/InventoryWorker.Tests/{sourceName}";
            var source = (await File.ReadAllTextAsync(dir.Combine("test", "InventoryWorker.Tests", sourceName), ct)).TrimEnd();
            preserved.Append($"\nThe maintained {sourceName} uses the real xUnit v3 runner. The middleware test registers the pipeline before sending HTTP and verifies both body and header.\n\n```csharp\n// docfx-context: test/InventoryWorker.Tests/InventoryWorker.Tests.csproj\n// docfx-source: {sourcePath}\n{source}\n```\n");
        }
        await File.WriteAllTextAsync(page, preserved.ToString(), new UTF8Encoding(false), ct);
        var preservation = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        foreach (var code in new[] { "SAMPLE_CONTEXT_INVALID", "SAMPLE_STRUCTURE_INVALID", "SAMPLE_COMPILE_FAILED", "EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED" })
        {
            DocfxReportAssert.NoError(preservation, code);
        }
        Assert.Equal(6, DocfxReportAssert.Summary(preservation)["samplesCompiled"]!.GetValue<int>());

        // Invented dependency -> NU1101
        var feed = dir.Combine("empty-feed");
        Directory.CreateDirectory(feed);
        await File.WriteAllTextAsync(testProject, originalProject.Replace("</Project>", "<ItemGroup><PackageReference Include=\"Codebelt.Docfx.Nonexistent.Architecture.Dependency\" Version=\"1.0.0\" /></ItemGroup></Project>", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        dir.Write("NuGet.Config", $"<configuration><packageSources><clear/><add key=\"fixture\" value=\"{feed}\" /></packageSources></configuration>");
        var depFail = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.HasErrorMessage(depFail, "SAMPLE_COMPILE_FAILED", "NU1101");
    }
}

public sealed partial class QualityHeadingsIncludesAndTokenReaderTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"^```csharp\r?\n(.+?)\r?\n```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex CSharpFenceRegex();

    [Fact]
    public async Task ExampleFlowSequenceHeadingsIncludesAndTokenReaderObservations_ShouldPassAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", QualityFixtures.Agents);
        dir.Write("src/Widgets/Widgets.csproj", QualityFixtures.ProjectCsproj);
        dir.Write("src/Widgets/Spinner.cs", "namespace Acme.Widgets;\npublic sealed class Spinner { public string Spin(string label) => $\"Spinning: {label}\"; }");
        dir.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Widgets/Widgets.csproj"));
        var includeNs = dir.Write(".docfx/api/namespaces/Acme.Widgets.md", """
            ---
            uid: Acme.Widgets
            summary: *content
            ---
            The `Acme.Widgets` namespace helps console applications render deterministic spinner labels without duplicating status formatting. Use it when long-running tasks need clear progress text; start with `Spinner` to format and display each state.

            Availability: .NET 10.
            """);

        const string sampleCode = """
            ```csharp
            using System;
            using Acme.Widgets;

            namespace Acme.Samples;

            public sealed class ProgressPrinter
            {
                public void Run()
                {
                    var spinner = new Spinner();
                    Console.WriteLine(spinner.Spin("Indexing"));
                }
            }
            ```
            """;

        // 1. Flow sequence `example: [*content]`
        var spinnerPage = dir.Write(".docfx/api/types/Acme.Widgets.Spinner.md", $"---\nuid: Acme.Widgets.Spinner\nexample: [*content]\n---\nThe `Spinner` formats progress labels for command-line tools. The following example creates a spinner and prints the formatted status text to standard output:\n\n    ### Example\n\n<!--\n### Examples\n-->\n\n{sampleCode}");
        var flowClean = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.NoError(flowClean, "EXAMPLE_MISSING");
        DocfxReportAssert.NoError(flowClean, "EXAMPLE_REDUNDANT_HEADING");
        DocfxReportAssert.NoError(flowClean, "EXAMPLE_LEAD_MISSING");

        // 2. Spaced flow sequence `example: [ *content ]`
        dir.Write(".docfx/api/types/Acme.Widgets.Spinner.md", """
            ---
            uid: Acme.Widgets.Spinner
            example: [ *content ]
            ---
            The `Spinner` formats progress labels for command-line tools. The following example creates a spinner and prints the formatted status text to standard output:

            ### Custom label formatting

            ```csharp
            using System;
            using Acme.Widgets;

            namespace Acme.Samples;

            public sealed class ProgressPrinter
            {
                public void Run()
                {
                    var spinner = new Spinner();
                    var note = @"
            ### Example
            ";
                    Console.WriteLine(spinner.Spin(note.Trim()));
                }
            }
            ```
            """);
        var spacedClean = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.NoError(spacedClean, "EXAMPLE_MISSING");
        DocfxReportAssert.NoError(spacedClean, "EXAMPLE_REDUNDANT_HEADING");

        // 3. Flow sequence + `### Example` -> EXAMPLE_REDUNDANT_HEADING
        dir.Write(".docfx/api/types/Acme.Widgets.Spinner.md", $"---\nuid: Acme.Widgets.Spinner\nexample: [*content]\n---\nThe `Spinner` formats progress labels for command-line tools.\n\n### Example\n\nThe following example creates a spinner and prints the formatted status text to standard output:\n\n{sampleCode}");
        var flowRedundant = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.NoError(flowRedundant, "EXAMPLE_MISSING");
        DocfxReportAssert.HasErrorMessage(flowRedundant, "EXAMPLE_REDUNDANT_HEADING", "### Example");

        // 4. Scalar `example: *content` + `### Examples`
        dir.Write(".docfx/api/types/Acme.Widgets.Spinner.md", $"---\nuid: Acme.Widgets.Spinner\nexample: *content\n---\n### Examples\n\nThe following example creates a spinner and prints the formatted status text to standard output:\n\n{sampleCode}");
        DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(dir.Path).Report, "EXAMPLE_REDUNDANT_HEADING", "### Examples");

        // 5. Block sequence `example:\n  - *content` + `## Example`
        dir.Write(".docfx/api/types/Acme.Widgets.Spinner.md", $"---\nuid: Acme.Widgets.Spinner\nexample:\n  - *content\n---\n## Example\n\nThe following example creates a spinner and prints the formatted status text to standard output:\n\n{sampleCode}");
        DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(dir.Path).Report, "EXAMPLE_REDUNDANT_HEADING", "## Example");

        // 6. Form B (`summary: *content` + `### Example`) remains valid
        dir.Write(".docfx/api/types/Acme.Widgets.Spinner.md", $"---\nuid: Acme.Widgets.Spinner\nsummary: *content\n---\nFormats progress labels for command-line tools.\n\n### Example\n\nThe following example creates a spinner and prints the formatted status text to standard output:\n\n{sampleCode}");
        var formB = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.NoError(formB, "EXAMPLE_MISSING");
        DocfxReportAssert.NoError(formB, "EXAMPLE_REDUNDANT_HEADING");

        // Include placement checks
        const string include = "[!INCLUDE [availability](../../includes/availability.md)]";
        dir.Write(".docfx/api/namespaces/Acme.Widgets.md", $"{include}\n\n## Examples\n\n{sampleCode}\n\n<!-- {include} -->");
        dir.Write(".docfx/api/types/Acme.Widgets.Spinner.md", "---\nuid: Acme.Widgets.Spinner\nsummary: *content\n---\nWrite the directive as `[!INCLUDE [availability](example.md)]`.\n\n<!--\n[!INCLUDE [availability](example.md)]\n-->\n\n    [!INCLUDE [availability](example.md)]\n\n1. Literal directive example\n\n       [!INCLUDE [availability](example.md)]");
        DocfxReportAssert.NoError(DocfxInProcess.Run(dir.Path).Report, "API_INCLUDE_OUTSIDE_NAMESPACES");

        await File.AppendAllTextAsync(includeNs, $"\n\n{include}\n", new UTF8Encoding(false), ct);
        DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(dir.Path).Report, "API_INCLUDE_OUTSIDE_NAMESPACES", "after the examples begin");

        await File.AppendAllTextAsync(spinnerPage, $"\n\n1. Availability\n\n    {include}\n", new UTF8Encoding(false), ct);
        DocfxReportAssert.HasErrorMessage(DocfxInProcess.Run(dir.Path).Report, "API_INCLUDE_OUTSIDE_NAMESPACES", "outside");

        // Real token-reader eval observations execution
        var fixtureDir = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "evals", "files", "token-reader");
        var appDir = dir.Combine("token-reader");
        dir.Write("token-reader/Example.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.Copy(Path.Combine(fixtureDir, "src", "Cuemon.Data", "TokenBuilder.cs"), Path.Combine(appDir, "TokenBuilder.cs"), overwrite: true);

        var observationsPath = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "evals", "token-reader-observations.json");
        var cases = JsonNode.Parse(await File.ReadAllTextAsync(observationsPath, ct))!.AsArray();
        foreach (var node in cases)
        {
            var item = node!.AsObject();
            var pageName = item["Page"]!.GetValue<string>();
            var expectedLines = item["Expected"]!.AsArray().Select(e => e!.GetValue<string>()).ToArray();
            var pageText = await File.ReadAllTextAsync(Path.Combine(fixtureDir, ".docfx", "api", "types", $"{pageName}.md"), ct);
            var fenceMatch = CSharpFenceRegex().Match(pageText);
            Assert.True(fenceMatch.Success, $"Missing C# fence in {pageName}");
            var source = fenceMatch.Groups[1].Value;
            if (pageName == "RecordReader")
            {
                source += "\ninternal class Program { static void Main() { RecordReader.ReadPerson(); RecordReader.ReadProduct(); } }";
            }

            await File.WriteAllTextAsync(Path.Combine(appDir, "Program.cs"), source, new UTF8Encoding(false), ct);
            var run = await BuiltDocfxApp.RunAsync(DocfxEnvironment.DotnetPath, ["run", "--project", Path.Combine(appDir, "Example.csproj"), "--verbosity", "quiet"], appDir, ct);
            var actualLines = run.StdOut.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
            Assert.Equal(0, run.ExitCode);
            Assert.Equal(expectedLines, actualLines);
        }
    }
}
