using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal static class QualityFixtures
{
    public const string Agents = """
        <!-- dotnet-docfx-digest:start -->
        Managed DocFX guidance.
        <!-- dotnet-docfx-digest:end -->
        """;

    public const string ProjectCsproj = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    public const string Arrow = "\u2B07\uFE0F";

    public static string NewDocfxJson(params string[] projectFiles)
    {
        var files = string.Join(", ", projectFiles.Select(f => $"\"{f}\""));
        return $$"""
            {
              "metadata": [{
                "src": [{ "src": "../", "files": [{{files}}] }],
                "dest": "api",
                "properties": { "TargetFramework": "net10.0" }
              }],
              "build": {
                "content": [{ "files": ["*.md"], "exclude": ["api/namespaces/**", "api/types/**"] }],
                "overwrite": [{ "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] }],
                "dest": "_site"
              }
            }
            """;
    }
}

public sealed class QualityConfigAndSkipAllowlistTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void TemplateOnlyAndInvalidOverwriteConfig_ShouldEmitExpectedDiagnostics()
    {
        using (var templateOnly = new TempDirectory())
        {
            templateOnly.Write("AGENTS.md", QualityFixtures.Agents);
            templateOnly.Write("src/Utility/Utility.csproj", QualityFixtures.ProjectCsproj);
            templateOnly.Write("src/Utility/Utility.cs", "namespace Acme.Utility;\npublic sealed class Tool { public int Attempts { get; set; } }");
            templateOnly.Write("skills/dotnet-new-lib-slnx/assets/library/.docfx/docfx.json", """
                {
                  "metadata": [{
                    "src": [{ "src": "../src", "files": ["{PROJECT_NAME}/**.csproj"] }],
                    "dest": "api",
                    "properties": { "TargetFramework": "{DOCFX_TARGET_FRAMEWORK}" }
                  }],
                  "build": {
                    "content": [{ "files": ["*.md"] }],
                    "overwrite": [{ "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] }],
                    "dest": "_site"
                  }
                }
                """);

            var report = DocfxInProcess.Run(templateOnly.Path).Report;
            DocfxReportAssert.HasError(report, "DOCFX_CONFIG_MISSING");
            DocfxReportAssert.NoError(report, "PROJECT_DISCOVERY_FAILED");
            Assert.True(report["docfxPath"] is null || string.IsNullOrEmpty(report["docfxPath"]!.GetValue<string>()));
        }

        using (var badConfig = new TempDirectory())
        {
            badConfig.Write("AGENTS.md", QualityFixtures.Agents);
            badConfig.Write("src/Utility/Utility.csproj", QualityFixtures.ProjectCsproj);
            badConfig.Write("src/Utility/Utility.cs", "namespace Acme.Utility;\npublic sealed class Tool { public int Attempts { get; set; } }");
            badConfig.Write(".docfx/docfx.json", """
                {
                  "metadata": [{
                    "src": [{ "src": "../", "files": ["src/Utility/Utility.csproj"] }],
                    "dest": "api",
                    "properties": { "TargetFramework": "net10.0" }
                  }],
                  "build": {
                    "content": [{ "files": ["*.md"], "exclude": ["api/namespaces/**", "api/types/**"] }],
                    "overwrite": [{ "files": ["api/namespaces/**.md", "api/types/**/*.md"] }],
                    "dest": "_site"
                  }
                }
                """);

            var report = DocfxInProcess.Run(badConfig.Path).Report;
            DocfxReportAssert.HasError(report, "API_OVERWRITE_CONFIG_INVALID");
            DocfxReportAssert.HasErrorMessage(report, "API_OVERWRITE_CONFIG_INVALID", "normalized literal equality");
            DocfxReportAssert.HasErrorMessage(report, "API_OVERWRITE_CONFIG_INVALID", "Closest configured pattern(s): `api/namespaces/**.md`");
        }
    }

    [Fact]
    public async Task InterimArtifacts_ShouldFlagScratchFilesWhileAllowingDeliverablesAndAllowlistAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", QualityFixtures.Agents);
        dir.Write("src/Utility/Utility.csproj", QualityFixtures.ProjectCsproj);
        dir.Write("src/Utility/Utility.cs", "namespace Acme.Utility;\npublic sealed class Tool { public int Attempts { get; set; } }");
        dir.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Utility/Utility.csproj"));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        dir.Write(".docfx/family-exemptions.json", "{\n  \"families\": []\n}");
        dir.Write(".docfx/skip-compile-allowlist.json", """
            {
              "entries": [
                {
                  "diagnosticCode": "SAMPLE_COMPILE_FAILED",
                  "filePath": ".docfx/api/types/Acme.Utility.Tool.md",
                  "uid": "Acme.Utility.Tool",
                  "reason": "requires a provisioned SQL Server schema managed outside the isolated sample compiler",
                  "approval": "2026-06-20 issue #1234",
                  "lifetime": "temporary"
                }
              ]
            }
            """);
        dir.Write(".docfx/api/namespaces/Acme.Utility.md", "---\nuid: Acme.Utility\n---\n\nNamespace overview.");
        dir.Write(".docfx/api/types/Acme.Utility.Tool.md", "---\nuid: Acme.Utility.Tool\n---\n\nType overview.");
        dir.Write("docfx_json_only.json", "{}");
        dir.Write("docfx_output.txt", "captured output");
        dir.Write(".docfx/docfx_verify.txt", "captured verification");
        dir.Write(".docfx/api/types/Acme.Utility.ScratchNotes.md", "---\nuid: Scratch.Temp\n---\n\nScratch notes.");

        var report = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.HasError(report, "INTERIM_ARTIFACT_IN_WORKTREE");
        var interimPaths = DocfxReportAssert.ErrorObjects(report)
            .Where(e => e["code"]?.GetValue<string>() == "INTERIM_ARTIFACT_IN_WORKTREE")
            .Select(e => e["path"]?.GetValue<string>() ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var flagged in new[] { "docfx_json_only.json", "docfx_output.txt", ".docfx/docfx_verify.txt", ".docfx/api/types/Acme.Utility.ScratchNotes.md", ".docfx/family-exemptions.json" })
        {
            Assert.Contains(flagged, interimPaths);
        }

        foreach (var allowed in new[] { "AGENTS.md", ".docfx/docfx.json", ".docfx/api/namespaces/Acme.Utility.md", ".docfx/api/types/Acme.Utility.Tool.md", ".docfx/skip-compile-allowlist.json" })
        {
            Assert.DoesNotContain(allowed, interimPaths);
        }
    }

    [Fact]
    public async Task SkipCompileAllowlist_ShouldAllowPreExistingRejectNewAndTrackDuplicateFencesByOrdinalAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        const string allowlistJson = """
            {
              "entries": [
                {
                  "diagnosticCode": "SAMPLE_COMPILE_FAILED",
                  "filePath": ".docfx/api/types/Acme.Utility.Tool.md",
                  "uid": "Acme.Utility.Tool",
                  "reason": "requires a provisioned SQL Server schema managed outside the isolated sample compiler",
                  "approval": "2026-06-20 issue #1234",
                  "lifetime": "temporary"
                }
              ]
            }
            """;
        const string nsPage = """
            ---
            uid: Acme.Utility
            summary: *content
            ---
            Use `Tool` when a caller needs to carry retry-attempt metadata through a small workflow.

            Start with `Tool` to hold the attempt count before passing it to another operation.

            Availability: `Acme.Utility`
            """;
        const string typeHeader = """
            ---
            uid: Acme.Utility.Tool
            example: *content
            ---
            The following example records retry attempts before handing them to a database helper that is intentionally unavailable to the isolated sample compiler.

            """;
        const string skipFence = """
            ```csharp
            // dotnet-docfx-digest:skip-compile - requires a provisioned SQL Server schema managed outside the isolated sample compiler
            using Acme.Utility;

            namespace Acme.Utility.Samples;

            public sealed class ToolConsumer
            {
                public int Execute()
                {
                    var tool = new Tool { Attempts = 3 };
                    return ExternalDatabase.RecordAttempt(tool.Attempts);
                }
            }
            ```
            """;

        // 1. Pre-existing approved skip marker
        using (var approved = new TempDirectory())
        {
            approved.Write("AGENTS.md", QualityFixtures.Agents);
            approved.Write("src/Utility/Utility.csproj", QualityFixtures.ProjectCsproj);
            approved.Write("src/Utility/Utility.cs", "namespace Acme.Utility;\npublic sealed class Tool { public int Attempts { get; set; } }");
            approved.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Utility/Utility.csproj"));
            approved.Write(".docfx/api/namespaces/Acme.Utility.md", nsPage);
            approved.Write(".docfx/api/types/Acme.Utility.Tool.md", typeHeader + "\n" + skipFence);
            approved.Write(".docfx/skip-compile-allowlist.json", allowlistJson);
            await DocfxEnvironment.InitGitRepoAsync(approved.Path, ct);

            var r = DocfxInProcess.Run(approved.Path, "--validate-samples").Report;
            DocfxReportAssert.NoError(r, "FAIL_NEW_SKIP_MARKER_INTRODUCED");
            DocfxReportAssert.NoError(r, "SAMPLE_SKIP_NOT_ALLOWLISTED");
            DocfxReportAssert.NoError(r, "SAMPLE_COMPILE_FAILED");
            Assert.Equal(1, DocfxReportAssert.Summary(r)["samplesSkipped"]!.GetValue<int>());
            Assert.Equal(1, DocfxReportAssert.Summary(r)["preExistingApprovedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(0, DocfxReportAssert.Summary(r)["newlyIntroducedSkipMarkers"]!.GetValue<int>());
            Assert.Contains(r["skipMarkers"]!.AsArray(), m => m!["approved"]!.GetValue<bool>() && m["existedBeforeRun"]!.GetValue<bool>() && m["uid"]!.GetValue<string>() == "Acme.Utility.Tool");
        }

        // 2. Newly introduced skip marker
        using (var newSkip = new TempDirectory())
        {
            newSkip.Write("AGENTS.md", QualityFixtures.Agents);
            newSkip.Write("src/Utility/Utility.csproj", QualityFixtures.ProjectCsproj);
            newSkip.Write("src/Utility/Utility.cs", "namespace Acme.Utility;\npublic sealed class Tool { public int Attempts { get; set; } }");
            newSkip.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Utility/Utility.csproj"));
            newSkip.Write(".docfx/api/namespaces/Acme.Utility.md", nsPage);
            // The raw literals carry the checkout's line endings (CRLF where Git converts on checkout), so the marker line is
            // removed whatever its ending, and the baseline is checked to have lost it.
            var unmarkedFence = Regex.Replace(skipFence, @"^// dotnet-docfx-digest:skip-compile - [^\r\n]*\r?\n", string.Empty, RegexOptions.Multiline, TimeSpan.FromSeconds(2));
            Assert.DoesNotContain("dotnet-docfx-digest:skip-compile", unmarkedFence, StringComparison.Ordinal);
            newSkip.Write(".docfx/api/types/Acme.Utility.Tool.md", typeHeader + "\n" + unmarkedFence);
            await DocfxEnvironment.InitGitRepoAsync(newSkip.Path, ct);

            newSkip.Write(".docfx/api/types/Acme.Utility.Tool.md", typeHeader + "\n" + skipFence);
            newSkip.Write(".docfx/skip-compile-allowlist.json", allowlistJson);

            var r = DocfxInProcess.Run(newSkip.Path, "--validate-samples").Report;
            DocfxReportAssert.HasError(r, "FAIL_NEW_SKIP_MARKER_INTRODUCED");
            DocfxReportAssert.HasError(r, "SAMPLE_COMPILE_FAILED");
            DocfxReportAssert.NoError(r, "SAMPLE_SKIP_NOT_ALLOWLISTED");
            Assert.Equal(0, DocfxReportAssert.Summary(r)["samplesSkipped"]!.GetValue<int>());
            Assert.Equal(1, DocfxReportAssert.Summary(r)["newlyIntroducedSkipMarkers"]!.GetValue<int>());
            Assert.Contains(r["skipMarkers"]!.AsArray(), m => m!["approved"]!.GetValue<bool>() && !m["existedBeforeRun"]!.GetValue<bool>() && m["uid"]!.GetValue<string>() == "Acme.Utility.Tool");
        }

        // 3. Duplicate approved fence must not reuse original's historical marker regardless of scope
        using (var dup = new TempDirectory())
        {
            dup.Write("AGENTS.md", QualityFixtures.Agents);
            dup.Write("src/Utility/Utility.csproj", QualityFixtures.ProjectCsproj);
            dup.Write("src/Utility/Utility.cs", "namespace Acme.Utility;\npublic sealed class Tool { public int Attempts { get; set; } }");
            dup.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Utility/Utility.csproj"));
            dup.Write(".docfx/api/namespaces/Acme.Utility.md", nsPage);
            dup.Write(".docfx/api/types/Acme.Utility.Tool.md", typeHeader + "\n" + skipFence);
            dup.Write(".docfx/skip-compile-allowlist.json", allowlistJson);
            await DocfxEnvironment.InitGitRepoAsync(dup.Path, ct);

            dup.Write(".docfx/api/types/Acme.Utility.Tool.md", typeHeader + "\n" + skipFence + "\n\n" + skipFence);
            // Representative end-to-end --validate-samples runs: repository-wide duplicate (1 real compile failure)
            // and UID#1 scope (0 builds — skipped cleanly).
            var dupRepo = DocfxInProcess.Run(dup.Path, "--validate-samples").Report;
            Assert.Equal(1, DocfxReportAssert.Summary(dupRepo)["preExistingApprovedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(1, DocfxReportAssert.Summary(dupRepo)["newlyIntroducedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(1, dupRepo["skipMarkers"]!.AsArray().Count(m => m!["existedBeforeRun"]!.GetValue<bool>()));
            DocfxReportAssert.HasError(dupRepo, "FAIL_NEW_SKIP_MARKER_INTRODUCED");
            DocfxReportAssert.HasError(dupRepo, "SAMPLE_COMPILE_FAILED");

            var dupFirstOnly = DocfxInProcess.Run(dup.Path, "--validate-samples", "--uid", "Acme.Utility.Tool#1").Report;
            Assert.Equal(1, DocfxReportAssert.Summary(dupFirstOnly)["preExistingApprovedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(0, DocfxReportAssert.Summary(dupFirstOnly)["newlyIntroducedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(1, dupFirstOnly["skipMarkers"]!.AsArray().Count(m => m!["existedBeforeRun"]!.GetValue<bool>()));
            DocfxReportAssert.NoError(dupFirstOnly, "FAIL_NEW_SKIP_MARKER_INTRODUCED");

            // Deterministic ordinal reconciliation for remaining duplicate-fence permutations (in-process, 0 builds).
            var skipMarker = new BaselineSkipMarker(1, "// dotnet-docfx-digest:skip-compile", "requires a provisioned sql server schema managed outside the isolated sample compiler", "Acme.Utility.Tool", string.Empty);
            var dupMatched = DocfxSampleValidation.ReconcileSkipMarkers(
                [skipMarker],
                [skipMarker, skipMarker with { FenceIndex = 2 }]);
            Assert.Equal([1], dupMatched.Order().ToArray());
            Assert.Equal(0, DocfxInProcess.Run(dup.Path, "--uid", "Acme.Utility.Tool").ExitCode);
            Assert.Equal(0, DocfxInProcess.Run(dup.Path, "--uid", "Acme.Utility.Tool#2").ExitCode);

            const string plainFence = """
                ```csharp
                using Acme.Utility;

                var tool = new Tool { Attempts = 3 };
                System.Console.WriteLine(tool.Attempts);
                ```
                """;
            dup.Write(".docfx/api/types/Acme.Utility.Tool.md", typeHeader + "\n" + plainFence + "\n\n" + skipFence);
            await DocfxEnvironment.CommitAllGitChangesAsync(dup.Path, "approve second fence", ct);
            dup.Write(".docfx/api/types/Acme.Utility.Tool.md", typeHeader + "\n" + skipFence + "\n\n" + skipFence);

            // Representative end-to-end --validate-samples runs after approving fence #2 and introducing fence #1:
            // UID#1 must fail as newly introduced; UID#2 stays skipped (0 builds).
            var introFirst = DocfxInProcess.Run(dup.Path, "--validate-samples", "--uid", "Acme.Utility.Tool#1").Report;
            Assert.Equal(0, DocfxReportAssert.Summary(introFirst)["preExistingApprovedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(1, DocfxReportAssert.Summary(introFirst)["newlyIntroducedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(0, introFirst["skipMarkers"]!.AsArray().Count(m => m!["existedBeforeRun"]!.GetValue<bool>()));
            DocfxReportAssert.HasError(introFirst, "FAIL_NEW_SKIP_MARKER_INTRODUCED");

            var introSecond = DocfxInProcess.Run(dup.Path, "--validate-samples", "--uid", "Acme.Utility.Tool#2").Report;
            Assert.Equal(1, DocfxReportAssert.Summary(introSecond)["preExistingApprovedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(0, DocfxReportAssert.Summary(introSecond)["newlyIntroducedSkipMarkers"]!.GetValue<int>());
            Assert.Equal(1, introSecond["skipMarkers"]!.AsArray().Count(m => m!["existedBeforeRun"]!.GetValue<bool>()));
            DocfxReportAssert.NoError(introSecond, "FAIL_NEW_SKIP_MARKER_INTRODUCED");

            var introMatched = DocfxSampleValidation.ReconcileSkipMarkers(
                [skipMarker with { FenceIndex = 2 }],
                [skipMarker, skipMarker with { FenceIndex = 2 }]);
            Assert.Equal([2], introMatched.Order().ToArray());
        }
    }
}

public sealed class QualitySemanticAndProseTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void SemanticQualityAndAssessmentQueue_ShouldRejectScaffoldsAndAcceptScenarioLedDocs()
    {
        using var dir = new TempDirectory();
        using var queueDir = new TempDirectory();
        dir.Write("AGENTS.md", QualityFixtures.Agents);
        dir.Write("src/Acme.Core.csproj", QualityFixtures.ProjectCsproj);
        dir.Write("src/Api.cs", """
            namespace Acme.Core;

            public sealed class Options { public int Attempts { get; set; } }

            public static class StringExtensions
            {
                public static string Normalize(this string value) => value.Trim().ToUpperInvariant();
            }
            """);
        dir.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Core.csproj"));

        dir.Write(".docfx/api/namespaces/Acme.Core.md", $"""
            ---
            uid: Acme.Core
            summary: *content
            ---
            The Acme.Core namespace contains types and extension methods for common work.

            Availability: `Acme.Core`

            ## Extension Members

            |Type|Ext|Methods|
            |---|---|---|
            |String|{QualityFixtures.Arrow}|`Normalize`|
            """);
        dir.Write(".docfx/api/types/Acme.Core.Options.md", """
            ---
            uid: Acme.Core.Options
            example: *content
            ---
            ```csharp
            namespace Samples;

            public static class MetadataLookup
            {
                public static Type? Find() => Type.GetType("Acme.Core.Options, Acme.Core");
            }
            ```
            """);
        dir.Write(".docfx/api/namespaces/Acme.Core.StringExtensions.md", """
            ---
            uid: Acme.Core.StringExtensions
            example: *content
            ---
            The documented extension method is available at runtime.

            ```csharp
            namespace Cuemon.DocFxExamples;

            public static class DocumentedExtensionExample
            {
                public static string Describe() => "Normalize";
            }
            ```

            ---
            uid: Acme.Core.StringExtensions
            example: *content
            ---
            The documented type is an extension surface.

            ```csharp
            namespace Cuemon.DocFxExamples;

            public static class DocumentedTypeExample
            {
                public static string Describe() => "StringExtensions";
            }
            ```
            """);

        var bad = DocfxInProcess.Run(dir.Path).Report;
        foreach (var code in new[] { "NAMESPACE_PROSE_INVENTORY_ONLY", "NAMESPACE_USAGE_GUIDANCE_MISSING", "NAMESPACE_START_HERE_MISSING", "EXAMPLE_UID_DUPLICATE", "EXAMPLE_REFLECTION_ONLY", "EXAMPLE_PLACEHOLDER" })
        {
            DocfxReportAssert.HasError(bad, code);
        }

        dir.Write(".docfx/api/namespaces/Acme.Core.md", $"""
            ---
            uid: Acme.Core
            summary: *content
            ---
            Use `Options` when a caller needs to keep retry policy values together before configuring a client. It gives validation and composition code one explicit object to pass across boundaries.

            Start with `Options` for policy values; use `Normalize` at text-ingress boundaries when identifiers need stable casing and whitespace before comparison or storage.

            Availability: `Acme.Core`

            ## Extension Members

            |Type|Ext|Methods|
            |---|---|---|
            |String|{QualityFixtures.Arrow}|`Normalize`|
            """);
        dir.Write(".docfx/api/types/Acme.Core.Options.md", """
            ---
            uid: Acme.Core.Options
            example: *content
            ---
            ```csharp
            namespace Samples;

            using Acme.Core;

            public static class RetryConfiguration
            {
                public static Options Create() => new() { Attempts = 3 };
            }
            ```
            """);
        dir.Write(".docfx/api/namespaces/Acme.Core.StringExtensions.md", """
            ---
            uid: Acme.Core.StringExtensions
            example: *content
            ---
            ```csharp
            namespace Samples;

            using Acme.Core;

            public static class IdentifierInput
            {
                public static string Prepare(string value) => value.Normalize();
            }
            ```
            """);

        var queuePath = queueDir.Combine("queue.md");
        _ = DocfxInProcess.Run(dir.Path, "--assessment-queue", queuePath);
        Assert.True(File.Exists(queuePath));
        Assert.StartsWith("# DocFX Assessment Work Queue", File.ReadAllText(queuePath), StringComparison.Ordinal);

        var good = DocfxInProcess.Run(dir.Path).Report;
        string[] qualityCodes =
        [
            "NAMESPACE_FLYIN_MISSING", "NAMESPACE_PROSE_INVENTORY_ONLY", "NAMESPACE_USAGE_GUIDANCE_MISSING",
            "NAMESPACE_START_HERE_MISSING", "EXAMPLE_UID_DUPLICATE", "EXAMPLE_PLACEHOLDER",
            "EXAMPLE_REFLECTION_ONLY", "EXAMPLE_TARGET_NOT_USED", "EXTENSION_EXAMPLE_NOT_INVOKED", "EXAMPLE_MISSING",
        ];
        foreach (var code in qualityCodes)
        {
            DocfxReportAssert.NoError(good, code);
        }
    }

    [Fact]
    public async Task NextLineNamespaceBracesStaticFactoryAndTransitiveProjectReferences_ShouldDiscoverAllTargetsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var discovery = new TempDirectory())
        {
            discovery.Write("AGENTS.md", QualityFixtures.Agents);
            discovery.Write("src/Acme.Widgets.csproj", QualityFixtures.ProjectCsproj);
            discovery.Write("src/Widgets.cs", """
                namespace Acme.Widgets
                {
                    public sealed class Gadget { public int Size { get; set; } }
                    public sealed class Sprocket { public int Teeth { get; set; } }
                    public sealed class Cog { public int Radius { get; set; } }
                    public static class WidgetExtensions
                    {
                        public static string Describe(this Gadget gadget) => gadget.Size.ToString();
                    }
                }
                """);
            discovery.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Widgets.csproj"));

            var report = DocfxInProcess.Run(discovery.Path).Report;
            Assert.True(DocfxReportAssert.Summary(report)["requiredExampleTargets"]!.GetValue<int>() >= 4);
            Assert.Contains(DocfxReportAssert.ErrorObjects(report), e => e["code"]?.GetValue<string>() == "EXAMPLE_MISSING" && e["namespace"]?.GetValue<string>() == "Acme.Widgets");
        }

        using (var staticFactory = new TempDirectory())
        {
            staticFactory.Write("AGENTS.md", QualityFixtures.Agents);
            staticFactory.Write("src/Acme.Hosting.csproj", QualityFixtures.ProjectCsproj);
            staticFactory.Write("src/Hosting.cs", """
                namespace Acme.Hosting;
                public sealed class HostHarness { public string Name { get; set; } = string.Empty; }
                public static class HostTestFactory { public static HostHarness Create(string name) => new() { Name = name }; }
                """);
            staticFactory.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Hosting.csproj"));
            await DocfxEnvironment.InitGitRepoAsync(staticFactory.Path, ct);
            staticFactory.Write(".docfx/api/namespaces/Acme.Hosting.md", "---\nuid: Acme.Hosting\n---\n\nNamespace overview.");
            staticFactory.Write(".docfx/api/types/Acme.Hosting.HostHarness.md", "---\nuid: Acme.Hosting.HostHarness\nexample: *content\n---\n```csharp\nusing Acme.Hosting;\nnamespace Samples;\npublic static class HostHarnessExample { public static string ReadName() { HostHarness harness = HostTestFactory.Create(\"integration\"); return harness.Name; } }\n```");
            staticFactory.Write(".docfx/api/types/Acme.Hosting.HostTestFactory.md", "---\nuid: Acme.Hosting.HostTestFactory\nexample: *content\n---\n```csharp\nusing Acme.Hosting;\nnamespace Samples;\npublic static class HostTestFactoryExample { public static string CreateName() { HostHarness harness = HostTestFactory.Create(\"integration\"); return harness.Name; } }\n```");

            var report = DocfxInProcess.Run(staticFactory.Path, "--build-api-model").Report;
            Assert.Equal(2, DocfxReportAssert.Summary(report)["requiredExampleTargets"]!.GetValue<int>());
            DocfxReportAssert.NoError(report, "INTERIM_ARTIFACT_IN_WORKTREE");
        }

        using (var transitive = new TempDirectory())
        {
            transitive.Write("AGENTS.md", QualityFixtures.Agents);
            transitive.Write("src/Acme.Shared/Acme.Shared.csproj", QualityFixtures.ProjectCsproj);
            transitive.Write("src/Acme.Shared/BaseContext.cs", "namespace Acme.Shared;\npublic abstract class BaseContext { public string Name { get; protected set; } = string.Empty; }");
            transitive.Write("src/Acme.Hosting/Acme.Hosting.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Acme.Shared/Acme.Shared.csproj" /></ItemGroup>
                </Project>
                """);
            transitive.Write("src/Acme.Hosting/HostContext.cs", "using Acme.Shared;\nnamespace Acme.Hosting;\npublic sealed class HostContext : BaseContext { public HostContext() { Name = \"integration\"; } }");
            transitive.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Hosting/Acme.Hosting.csproj"));
            transitive.Write(".docfx/api/namespaces/Acme.Hosting.md", "---\nuid: Acme.Hosting\nsummary: *content\n---\nUse `HostContext` when an integration workflow needs the configured host name exposed by the shared context contract.\n\nStart with `HostContext` to create the context and read its inherited `Name` result.\n\nAvailability: `Acme.Hosting`");
            transitive.Write(".docfx/api/types/Acme.Hosting.HostContext.md", "---\nuid: Acme.Hosting.HostContext\nexample: *content\n---\nCreate the context when a caller needs the integration host name supplied through the shared base contract.\n\n```csharp\nusing Acme.Hosting;\nnamespace Samples;\npublic static class HostContextExample { public static string ReadName() { var context = new HostContext(); return context.Name; } }\n```");

            var report = DocfxInProcess.Run(transitive.Path, "--build-api-model").Report;
            DocfxReportAssert.NoError(report, "PUBLIC_API_DISCOVERY_FAILED");
            Assert.Equal(1, DocfxReportAssert.Summary(report)["requiredExampleTargets"]!.GetValue<int>());
        }
    }

    [Fact]
    public void CuemonExampleAntiPatternsExtensionTablesAndProseRepetition_ShouldEmitDedicatedDiagnostics()
    {
        // 1. Known-bad example quality anti-patterns
        using (var quality = new TempDirectory())
        {
            quality.Write("AGENTS.md", QualityFixtures.Agents);
            quality.Write("src/Acme.Demo.csproj", QualityFixtures.ProjectCsproj);
            quality.Write("src/Demo.cs", """
                namespace Acme.Demo;

                public sealed class Holder { public int Value { get; set; } }
                public sealed class Outcome { public int Value { get; set; } }
                public sealed class RuntimeNamed { public int Value { get; set; } }
                public sealed class Forwarder { public int Value { get; set; } }
                public sealed class RepA { public int Value { get; set; } }
                public sealed class RepB { public int Value { get; set; } }
                public sealed class RepC { public int Value { get; set; } }
                public sealed class ReadySignal { public bool IsReady { get; set; } }
                public sealed class Leadless { public int Value { get; set; } public void Apply(int value) => Value = value; }
                public sealed class AdvancedSetup { public int Value { get; set; } public void Apply(int value) => Value = value; }
                public static class ApplicationTestFactory { public static Outcome Create<TEntryPoint>() where TEntryPoint : class => new() { Value = 42 }; }
                public static class AppFactory { public static Outcome Create<TEntryPoint>() where TEntryPoint : class => new() { Value = 42 }; }
                public static class WebTestFactory { public static Outcome Create<TEntryPoint>() where TEntryPoint : class => new() { Value = 42 }; }
                public static class HostFixture { public static Outcome Create<TEntryPoint>() where TEntryPoint : class => new() { Value = 42 }; }
                public static class ApplicationRepositoryFactory { public static Outcome Create<TModel>() where TModel : class => new() { Value = 42 }; }
                """);
            quality.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Demo.csproj"));
            quality.Write(".docfx/api/namespaces/Acme.Demo.md", "---\nuid: Acme.Demo\nsummary: *content\n---\nThe Acme.Demo namespace contains types and helpers that enable common demo work across the package.\n\nStart with `Holder` to keep state together; reach for `Forwarder` when callers need pass-through access.\n\nAvailability: `Acme.Demo`");
            quality.Write(".docfx/api/types/Acme.Demo.Holder.md", "---\nuid: Acme.Demo.Holder\nexample: *content\n---\n```csharp\nnamespace Samples;\nusing Acme.Demo;\npublic static class HolderState { public static Holder Current { get; } = default!; }\n```");
            quality.Write(".docfx/api/types/Acme.Demo.Outcome.md", "---\nuid: Acme.Demo.Outcome\nexample: *content\n---\n```csharp\nnamespace Samples;\nusing Acme.Demo;\npublic static class UseOutcome { public static Outcome Build() { var result = new Outcome(); return result; } }\n```");
            quality.Write(".docfx/api/types/Acme.Demo.RuntimeNamed.md", "---\nuid: Acme.Demo.RuntimeNamed\nexample: *content\n---\nThe following example prints the runtime implementation name after constructing the documented type.\n\n```csharp\nusing System;\nusing Acme.Demo;\nnamespace Samples;\npublic static class RuntimeNameReporter { public static void Report() { var item = new RuntimeNamed { Value = 42 }; Console.WriteLine(item.GetType().Name); } }\n```");
            quality.Write(".docfx/api/types/Acme.Demo.ApplicationTestFactory.md", "---\nuid: Acme.Demo.ApplicationTestFactory\nexample: *content\n---\nThe following example claims to bootstrap an application and read its configured result.\n\n```csharp\nusing Acme.Demo;\nnamespace Samples;\npublic static class ApplicationFactoryExample { public static int Read() { var application = ApplicationTestFactory.Create<Program>(); return application.Value; } }\npublic class Program { }\n```");
            foreach (var entryPointType in new[] { "AppFactory", "WebTestFactory", "HostFixture" })
            {
                quality.Write($".docfx/api/types/Acme.Demo.{entryPointType}.md", $"---\nuid: Acme.Demo.{entryPointType}\nexample: *content\n---\nThe following example claims to bootstrap an application and read its configured result.\n\n```csharp\nusing Acme.Demo;\nnamespace Samples;\npublic static class EntryPointExample {{ public static int Read() => {entryPointType}.Create<Program>().Value; }}\npublic class Program {{ }}\n```");
            }
            quality.Write(".docfx/api/types/Acme.Demo.ApplicationRepositoryFactory.md", "---\nuid: Acme.Demo.ApplicationRepositoryFactory\nexample: *content\n---\nThis repository factory example uses a local model and returns the configured value.\n\n```csharp\nusing Acme.Demo;\nnamespace Samples;\npublic static class RepositoryFactoryExample { public static int Read() => ApplicationRepositoryFactory.Create<Program>().Value; }\npublic class Program { }\n```");
            quality.Write(".docfx/api/types/Acme.Demo.Forwarder.md", "---\nuid: Acme.Demo.Forwarder\nexample: *content\n---\n```csharp\nnamespace Samples;\nusing Acme.Demo;\npublic static class ForwarderFacade\n{\n    public static int Read(Forwarder source) => source.Read();\n    public static int Peek(Forwarder source) => source.Peek();\n    public static int Count(Forwarder source) => source.Count();\n}\n```");
            quality.Write(".docfx/api/types/Acme.Demo.ReadySignal.md", "---\nuid: Acme.Demo.ReadySignal\nexample: *content\n---\n```csharp\nnamespace Samples;\nusing Acme.Demo;\npublic static class UseReadySignal\n{\n    public static System.Threading.Tasks.Task BuildAsync()\n    {\n        var signal = new ReadySignal { IsReady = true };\n        System.Console.WriteLine(signal.IsReady);\n        return System.Threading.Tasks.Task.CompletedTask;\n    }\n}\n```");
            quality.Write(".docfx/api/types/Acme.Demo.Leadless.md", "---\nuid: Acme.Demo.Leadless\nexample: *content\n---\n```csharp\nnamespace Samples;\nusing System;\nusing Acme.Demo;\npublic static class UseLeadless { public static void Run() { var item = new Leadless(); item.Apply(42); Console.WriteLine(item.Value); } }\n```");
            quality.Write(".docfx/api/types/Acme.Demo.AdvancedSetup.md", """
                ---
                uid: Acme.Demo.AdvancedSetup
                example: *content
                ---
                The following example shows an advanced processing sample.

                ```csharp
                namespace Samples;

                using System;
                using System.Collections.Generic;
                using Acme.Demo;

                public sealed class AdvancedSetupWorkflow
                {
                    private readonly Dictionary<string, int> values = new();

                    public void Run()
                    {
                        var setup = new AdvancedSetup();
                        setup.Apply(1);
                        values["first"] = setup.Value;

                        setup.Apply(2);
                        values["second"] = setup.Value;

                        setup.Apply(3);
                        values["third"] = setup.Value;

                        Console.WriteLine(values["first"]);
                        Console.WriteLine(values["second"]);
                        Console.WriteLine(values["third"]);
                    }
                }

                public sealed class AdvancedSetupReport { public int First { get; set; } public int Second { get; set; } }
                public sealed class AdvancedSetupResult { public int Total { get; set; } }
                ```
                """);
            foreach (var name in new[] { "RepA", "RepB", "RepC" })
            {
                quality.Write($".docfx/api/types/Acme.Demo.{name}.md", $"---\nuid: Acme.Demo.{name}\nexample: *content\n---\nThe following example creates a repeatable item and applies one value before returning it.\n\n```csharp\nnamespace Samples;\nusing Acme.Demo;\npublic static class Use{name} {{ public static {name} Create() {{ var item = new {name}(); item.Apply(1); return item; }} }}\n```");
            }

            var bad = DocfxInProcess.Run(quality.Path).Report;
            foreach (var code in new[]
            {
                "EXAMPLE_DEFAULT_PLACEHOLDER", "EXAMPLE_NO_OBSERVABLE_OUTCOME", "EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME",
                "EXAMPLE_EMPTY_ENTRY_POINT_STUB", "EXAMPLE_FORWARDING_SCAFFOLD", "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE",
                "EXAMPLE_LEAD_MISSING", "EXAMPLE_ADVANCED_LEAD_MISSING", "EXAMPLE_TEMPLATE_REPETITION", "NAMESPACE_APPEND_ONLY_REPAIR",
            })
            {
                DocfxReportAssert.HasError(bad, code);
            }
            foreach (var ep in new[] { "AppFactory", "WebTestFactory", "HostFixture" })
            {
                DocfxReportAssert.HasErrorForPath(bad, "EXAMPLE_EMPTY_ENTRY_POINT_STUB", $"Acme.Demo.{ep}.md");
            }
            DocfxReportAssert.NoErrorForPath(bad, "EXAMPLE_EMPTY_ENTRY_POINT_STUB", "Acme.Demo.ApplicationRepositoryFactory.md");
            DocfxReportAssert.HasErrorMessage(bad, "EXAMPLE_NO_OBSERVABLE_OUTCOME", "placeholder comments still fails");

            quality.Write(".docfx/api/types/Acme.Demo.ReadySignal.md", "---\nuid: Acme.Demo.ReadySignal\nexample: *content\n---\n```csharp\nnamespace Samples;\nusing System;\nusing System.Threading.Tasks;\nusing Acme.Demo;\npublic static class UseReadySignal { public static Task BuildAsync() { var signal = new ReadySignal { IsReady = true }; Console.WriteLine(signal.IsReady); return Task.CompletedTask; } }\n```");
            DocfxReportAssert.NoError(DocfxInProcess.Run(quality.Path).Report, "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE");
        }

        // 2. Decorated extension receivers, invented extension method, shared extension fingerprint
        using (var dec = new TempDirectory())
        {
            dec.Write("AGENTS.md", QualityFixtures.Agents);
            dec.Write("src/Acme.Core.csproj", QualityFixtures.ProjectCsproj);
            dec.Write("src/Decorators.cs", """
                namespace Acme.Core;
                public interface IDecorator<T> { T Inner { get; } }
                public static class TypeDecoratorExtensions
                {
                    public static string AsName<T>(this IDecorator<Type> decorator) => typeof(T).Name + ":" + decorator.Inner.Name;
                    public static string AsName(this IDecorator<Type> decorator) => decorator.Inner.Name;
                }
                """);
            dec.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Core.csproj"));
            dec.Write(".docfx/api/namespaces/Acme.Core.md", $"---\nuid: Acme.Core\nsummary: *content\n---\nUse `TypeDecoratorExtensions` when you need to keep type-focused helper calls available behind a decorator abstraction instead of exposing them as direct `Type` extension methods.\n\nStart with `TypeDecoratorExtensions` when a pipeline already works with `IDecorator<Type>` values and still needs readable type names.\n\nAvailability: `Acme.Core`\n\n## Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|Type|{QualityFixtures.Arrow}|`AsName`, `AsName`|");
            dec.Write(".docfx/api/types/Acme.Core.TypeDecoratorExtensions.md", "---\nuid: Acme.Core.TypeDecoratorExtensions\nexample: *content\n---\n```csharp\nusing System;\nusing Acme.Core;\nnamespace Samples;\npublic sealed class InlineTypeDecorator : IDecorator<Type> { public InlineTypeDecorator(Type inner) => Inner = inner; public Type Inner { get; } }\npublic static class DecoratedTypeExample { public static void Print() { IDecorator<Type> decorator = new InlineTypeDecorator(typeof(Guid)); Console.WriteLine(decorator.AsName()); Console.WriteLine(decorator.AsName<string>()); } }\n```");

            var bad = DocfxInProcess.Run(dec.Path).Report;
            DocfxReportAssert.HasError(bad, "EXTENSION_RECEIVER_MISMATCH");
            DocfxReportAssert.HasError(bad, "EXTENSION_METHOD_SIGNATURE_MISSING");

            dec.Write(".docfx/api/namespaces/Acme.Core.md", $"---\nuid: Acme.Core\nsummary: *content\n---\nUse `TypeDecoratorExtensions` when you need to keep type-focused helper calls available behind a decorator abstraction instead of exposing them as direct `Type` extension methods.\n\nStart with `TypeDecoratorExtensions` when a pipeline already works with `IDecorator<Type>` values and still needs readable type names.\n\nAvailability: `Acme.Core`\n\n## Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|IDecorator<Type>|{QualityFixtures.Arrow}|`AsName<T>`, `AsName`|");
            var good = DocfxInProcess.Run(dec.Path).Report;
            DocfxReportAssert.NoError(good, "EXTENSION_RECEIVER_MISMATCH");
            DocfxReportAssert.NoError(good, "EXTENSION_METHOD_SIGNATURE_MISSING");
            DocfxReportAssert.NoError(good, "EXAMPLE_MISSING");
        }

        using (var inv = new TempDirectory())
        {
            inv.Write("AGENTS.md", QualityFixtures.Agents);
            inv.Write("src/Acme.AspNetCore.Text.Json.csproj", QualityFixtures.ProjectCsproj);
            inv.Write("src/ServiceCollectionExtensions.cs", "namespace Acme.AspNetCore.Text.Json;\npublic interface IServiceCollection {}\npublic static class ServiceCollectionExtensions { public static IServiceCollection AddMinimalJsonOptions(this IServiceCollection services) => services; }");
            inv.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.AspNetCore.Text.Json.csproj"));
            inv.Write(".docfx/api/namespaces/Acme.AspNetCore.Text.Json.md", $"---\nuid: Acme.AspNetCore.Text.Json\nsummary: *content\n---\nConfigure JSON options for ASP.NET Core applications with source-backed Cuemon conventions. Start with `AddMinimalJsonOptions` on `IServiceCollection`.\n\nAvailability: `Acme.AspNetCore.Text.Json`\n\n## Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|IServiceCollection|{QualityFixtures.Arrow}|`AddCuemonTextJson`, `AddMinimalJsonOptions`|");
            inv.Write(".docfx/api/types/Acme.AspNetCore.Text.Json.ServiceCollectionExtensions.md", "---\nuid: Acme.AspNetCore.Text.Json.ServiceCollectionExtensions\nexample: *content\n---\n```csharp\nusing Acme.AspNetCore.Text.Json;\nnamespace Samples;\npublic static class MinimalJsonOptionsExample { public static IServiceCollection ConfigureJson(IServiceCollection services) => services.AddMinimalJsonOptions(); }\n```");

            DocfxReportAssert.HasError(DocfxInProcess.Run(inv.Path).Report, "EXTENSION_METHOD_UNKNOWN");

            inv.Write(".docfx/api/namespaces/Acme.AspNetCore.Text.Json.md", $"---\nuid: Acme.AspNetCore.Text.Json\nsummary: *content\n---\nConfigure JSON options for ASP.NET Core applications with source-backed Cuemon conventions. Start with `AddMinimalJsonOptions` on `IServiceCollection`.\n\nAvailability: `Acme.AspNetCore.Text.Json`\n\n## Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|IServiceCollection|{QualityFixtures.Arrow}|`AddMinimalJsonOptions`|");
            var good = DocfxInProcess.Run(inv.Path).Report;
            DocfxReportAssert.NoError(good, "EXTENSION_METHOD_UNKNOWN");
            DocfxReportAssert.NoError(good, "EXTENSION_METHOD_MISSING");
        }

        using (var shared = new TempDirectory())
        {
            shared.Write("AGENTS.md", QualityFixtures.Agents);
            shared.Write("src/Acme.Extensions.csproj", QualityFixtures.ProjectCsproj);
            shared.Write("src/Extensions.cs", "namespace Acme.Extensions;\npublic static class TextExtensions { public static string Trimmed(this string value) => value.Trim(); public static string Uppercase(this string value) => value.ToUpperInvariant(); public static int WordCount(this string value) => value.Split(' ', System.StringSplitOptions.RemoveEmptyEntries).Length; }");
            shared.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Extensions.csproj"));
            shared.Write(".docfx/api/namespaces/Acme.Extensions.md", $"---\nuid: Acme.Extensions\nsummary: *content\n---\nChoose these text operations when input needs small, explicit transformations before display or comparison. `TextExtensions` keeps each operation available directly on the source string.\n\n## Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|String|{QualityFixtures.Arrow}|`Trimmed`, `Uppercase`, `WordCount`|\n\nAvailability: `Acme.Extensions`");
            shared.Write(".docfx/api/types/Acme.Extensions.TextExtensions.md", "---\nuid: Acme.Extensions.TextExtensions\nexample: *content\n---\nThis example prepares a user-entered title and reports the resulting word count.\n\n```csharp\nusing System;\nusing Acme.Extensions;\nnamespace Samples;\npublic static class TextPreparationExample { public static void PrintPreparedTitle() { const string input = \"  release notes  \"; var prepared = input.Trimmed().Uppercase(); Console.WriteLine(prepared); Console.WriteLine(prepared.WordCount()); } }\n```");

            var report = DocfxInProcess.Run(shared.Path).Report;
            DocfxReportAssert.NoError(report, "EXAMPLE_TEMPLATE_REPETITION");
            DocfxReportAssert.NoError(report, "EXAMPLE_MISSING");
        }

        // 3. Namespace prose template repetition across 4 rhetorical frames
        using (var prose = new TempDirectory())
        {
            prose.Write("AGENTS.md", QualityFixtures.Agents);
            prose.Write("src/Acme.Families.csproj", QualityFixtures.ProjectCsproj);
            prose.Write("src/Families.cs", """
                namespace Alpha
                {
                    public sealed class AlphaType { public int Value { get; set; } }
                }

                namespace Beta
                {
                    public sealed class BetaType { public int Value { get; set; } }
                }

                namespace Gamma
                {
                    public sealed class GammaType { public int Value { get; set; } }
                }
                """);
            prose.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Families.csproj"));

            foreach (var (ns, type) in new[] { ("Alpha", "AlphaType"), ("Beta", "BetaType"), ("Gamma", "GammaType") })
            {
                prose.Write($".docfx/api/namespaces/{ns}.md", $"---\nuid: {ns}\nsummary: *content\n---\nUse `{type}` when callers need a single entry point for the workflow. It keeps configuration explicit and easy to pass across boundaries.\n\nAvailability: `{ns}`");
            }
            DocfxReportAssert.HasError(DocfxInProcess.Run(prose.Path).Report, "NAMESPACE_PROSE_TEMPLATE_REPETITION", "three exact skeletons");

            prose.Write(".docfx/api/namespaces/Alpha.md", "---\nuid: Alpha\nsummary: *content\n---\nThe `Alpha` namespace helps you retry transient work without scattering recovery bookkeeping across call sites.\n\nUse it when a caller owns the retry decision and needs a bounded attempt count. If you are defining the recovery policy, begin with `AlphaType` to execute the protected operation.\n\nAvailability: `Alpha`");
            prose.Write(".docfx/api/namespaces/Beta.md", "---\nuid: Beta\nsummary: *content\n---\nThe `Beta` namespace helps you divide a large import into predictable processing windows.\n\nUse it when workers need bounded ranges instead of hand-maintained indexes. If you are dividing a new workload, start with `BetaType` to plan each assignment.\n\nAvailability: `Beta`");
            prose.Write(".docfx/api/namespaces/Gamma.md", "---\nuid: Gamma\nsummary: *content\n---\nChoose `GammaType` when a boundary needs one explicit value that can be inspected before work begins. It keeps the decision local to the caller rather than hiding it in shared state.\n\nAvailability: `Gamma`");
            DocfxReportAssert.HasError(DocfxInProcess.Run(prose.Path).Report, "NAMESPACE_PROSE_TEMPLATE_REPETITION", "rhetorical cadence");

            prose.Write(".docfx/api/namespaces/Alpha.md", "---\nuid: Alpha\nsummary: *content\n---\nUse the `Alpha` namespace when operations can fail transiently and callers need bounded retries. The namespace separates recovery policy from the work itself.\n\nStart with `AlphaType` to define the attempt budget, then execute the protected operation. Choose this namespace when retry behavior belongs to application flow.\n\nAvailability: `Alpha`");
            prose.Write(".docfx/api/namespaces/Beta.md", "---\nuid: Beta\nsummary: *content\n---\nUse the `Beta` namespace when imports need predictable windows instead of handwritten indexes. The namespace keeps range planning in one place.\n\nStart with `BetaType` to select the window size, then create each assignment. Choose this namespace when the caller controls batching directly.\n\nAvailability: `Beta`");
            DocfxReportAssert.HasError(DocfxInProcess.Run(prose.Path).Report, "NAMESPACE_PROSE_TEMPLATE_REPETITION", "imperative cadence");

            prose.Write(".docfx/api/namespaces/Alpha.md", "---\nuid: Alpha\nsummary: *content\n---\nThe `Alpha` namespace turns transient failures into bounded recovery attempts without spreading retry bookkeeping across call sites. Use it when application code owns the recovery decision.\n\nStart with `AlphaType` to choose the attempt budget, then pass that policy to the operation that performs the work.\n\nAvailability: `Alpha`");
            prose.Write(".docfx/api/namespaces/Beta.md", "---\nuid: Beta\nsummary: *content\n---\nThe `Beta` namespace divides large imports into predictable processing windows for workers and queues. It is useful when callers need bounded ranges instead of handwritten indexes.\n\nStart with `BetaType` to select the window size, then use the resulting assignments in the processing loop.\n\nAvailability: `Beta`");
            DocfxReportAssert.HasError(DocfxInProcess.Run(prose.Path).Report, "NAMESPACE_PROSE_TEMPLATE_REPETITION", "repeated navigation paragraph");
        }
    }
}

public sealed class QualityExtensionBlocksAndDiscoveryTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task YamlAndReflectionExtensionBlocksFactoryOriginMissingUsingDelegatesXrefAndVisibility_ShouldAllPassAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Fast YAML extension blocks + synthetic filename rejection
        using (var yamlExt = new TempDirectory())
        {
            yamlExt.Write("AGENTS.md", QualityFixtures.Agents);
            yamlExt.Write("src/Acme.Core.csproj", QualityFixtures.ProjectCsproj);
            yamlExt.Write("src/Extensions.cs", "namespace Acme.Core;\npublic static class EndpointExtensions {}");
            yamlExt.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Core.csproj"));
            const string literalSyn = "<G>$AB12CD34";
            const string literalUid = "Acme.Core.EndpointExtensions." + literalSyn;
            var puaSyn = "\uF03CG\uF03E$6D0D8037DBBD61D10816ECA5F93B896F";
            var puaUid = "Acme.Core.EndpointExtensions." + puaSyn;
            yamlExt.Write(".docfx/api/Acme.Core.EndpointExtensions.yml", $"""
                items:
                - uid: Acme.Core.EndpointExtensions
                  parent: Acme.Core
                  type: Class
                  namespace: Acme.Core
                  name: EndpointExtensions
                  syntax:
                    content: public static class EndpointExtensions
                - uid: {literalUid}
                  parent: Acme.Core.EndpointExtensions
                  type: Class
                  namespace: Acme.Core
                  name: {literalSyn}
                  syntax:
                    content: public sealed class {literalSyn}
                - uid: {literalUid}.Normalize(System.String)
                  parent: {literalUid}
                  type: Method
                  namespace: Acme.Core
                  name: Normalize
                  syntax:
                    content: public static string Normalize(this string value)
                - uid: {puaUid}
                  parent: Acme.Core.EndpointExtensions
                  type: Class
                  namespace: Acme.Core
                  name: {puaSyn}
                  syntax:
                    content: public sealed class {puaSyn}
                - uid: {puaUid}.Normalize(System.String)
                  parent: {puaUid}
                  type: Method
                  namespace: Acme.Core
                  name: Normalize
                  syntax:
                    content: public static string Normalize(this string value)
                """);
            yamlExt.Write(".docfx/api/namespaces/Acme.Core.md", $"---\nuid: Acme.Core\nsummary: *content\n---\nUse `EndpointExtensions` when text should be normalized at an ingress boundary before validation or comparison.\n\nStart with `EndpointExtensions` when callers want one explicit `Normalize` call directly on the incoming string.\n\nAvailability: `Acme.Core`\n\n## Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|String|{QualityFixtures.Arrow}|`Normalize`|");
            yamlExt.Write(".docfx/api/types/Acme.Core.EndpointExtensions.md", "---\nuid: Acme.Core.EndpointExtensions\nexample: *content\n---\nThe `EndpointExtensions` class provides extension methods for `string` through C# 14 extension blocks.\n\n```csharp\nusing Acme.Core;\nnamespace Samples;\npublic static class BoundaryInput { public static string Normalize(string value) => value.Normalize(); }\n```");

            var syntaxRep = DocfxInProcess.Run(yamlExt.Path).Report;
            Assert.Equal("docfx-yaml", DocfxReportAssert.Summary(syntaxRep)["apiModelSource"]!.GetValue<string>());
            DocfxReportAssert.HasWarning(syntaxRep, "DOCFX_EXTENSION_BLOCK_UNSUPPORTED");
            DocfxReportAssert.HasError(syntaxRep, "EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS");

            yamlExt.Write(".docfx/api/types/Acme.Core.EndpointExtensions.md", "---\nuid: Acme.Core.EndpointExtensions\nexample: *content\n---\nUse `EndpointExtensions` when incoming text should be normalized at the boundary before validation or comparison.\n\n```csharp\nusing Acme.Core;\nnamespace Samples;\npublic static class BoundaryInput { public static string Normalize(string value) => value.Normalize(); }\n```");
            var clean = DocfxInProcess.Run(yamlExt.Path).Report;
            DocfxReportAssert.HasWarning(clean, "DOCFX_EXTENSION_BLOCK_UNSUPPORTED");
            DocfxReportAssert.NoError(clean, "EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS");
            DocfxReportAssert.NoError(clean, "EXAMPLE_MISSING");
            DocfxReportAssert.NoError(clean, "EXAMPLE_TARGET_NOT_USED");
            DocfxReportAssert.NoError(clean, "EXTENSION_EXAMPLE_NOT_INVOKED");

            yamlExt.Write($".docfx/api/types/{puaUid}.md", "Synthetic extension-block filenames must be rejected.");
            DocfxReportAssert.HasError(DocfxInProcess.Run(yamlExt.Path).Report, "API_OVERWRITE_SYNTHETIC_UID_FILENAME");
        }

        // 2. Factory-origin example compile failure and producer fix
        using (var fo = new TempDirectory())
        {
            fo.Write("AGENTS.md", QualityFixtures.Agents);
            fo.Write("src/Acme.Measure.csproj", QualityFixtures.ProjectCsproj);
            fo.Write("src/OperationMeasure.cs", """
                using System;
                using System.Diagnostics;
                namespace Acme.Measure;
                public class OperationProfiler { public TimeSpan Elapsed { get; set; } }
                public sealed class OperationProfiler<TResult> : OperationProfiler { internal OperationProfiler() {} public TResult Result { get; set; } = default!; }
                public static class OperationMeasure
                {
                    public static OperationProfiler<TResult> WithFunc<TResult>(Func<TResult> callback)
                    {
                        var stopwatch = Stopwatch.StartNew();
                        var result = callback();
                        stopwatch.Stop();
                        return new OperationProfiler<TResult>() { Result = result, Elapsed = stopwatch.Elapsed };
                    }
                }
                """);
            fo.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Measure.csproj"));
            fo.Write(".docfx/api/types/Acme.Measure.OperationProfiler.md", "---\nuid: Acme.Measure.OperationProfiler\nexample: *content\n---\n```csharp\nusing Acme.Measure;\nnamespace Samples;\npublic static class ManualProfilerExample { public static int Measure() { var profiler = new OperationProfiler<int>(); profiler.Result = 42; return profiler.Result; } }\n```");
            DocfxReportAssert.HasError(DocfxInProcess.Run(fo.Path, "--build-api-model", "--validate-samples").Report, "SAMPLE_COMPILE_FAILED");

            fo.Write(".docfx/api/types/Acme.Measure.OperationProfiler.md", "---\nuid: Acme.Measure.OperationProfiler\nexample: *content\n---\nUse `OperationMeasure` when callers need to time a callback and inspect the returned profiler.\n\n```csharp\nusing System.Threading;\nusing Acme.Measure;\nnamespace Samples;\npublic static class OperationMeasureExample { public static int Measure() { OperationProfiler<int> profiler = OperationMeasure.WithFunc(() => { Thread.Sleep(10); return 42; }); return profiler.Result; } }\n```");
            DocfxReportAssert.NoError(DocfxInProcess.Run(fo.Path, "--validate-samples").Report, "SAMPLE_COMPILE_FAILED");
        }

        // 3. Missing-using compile diagnostic hint
        using (var mu = new TempDirectory())
        {
            mu.Write("AGENTS.md", QualityFixtures.Agents);
            mu.Write("src/Acme.Linq.csproj", QualityFixtures.ProjectCsproj);
            mu.Write("src/QueryRunner.cs", "namespace Acme.Linq;\npublic sealed class QueryRunner { public int[] Values { get; } = new[] { 1, 2, 3 }; }");
            mu.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Linq.csproj"));
            mu.Write(".docfx/api/types/Acme.Linq.QueryRunner.md", "---\nuid: Acme.Linq.QueryRunner\nexample: *content\n---\nUse `QueryRunner` when callers need to transform the produced values before displaying them.\n\n```csharp\nnamespace Samples;\nusing System;\nusing Acme.Linq;\npublic static class QueryRunnerExample { public static void PrintValues() { var runner = new QueryRunner(); var doubled = runner.Values.Select(value => value * 2); Console.WriteLine(string.Join(\", \", doubled)); } }\n```");
            var report = DocfxInProcess.Run(mu.Path, "--validate-samples").Report;
            DocfxReportAssert.HasErrorMessage(report, "SAMPLE_COMPILE_FAILED", "missing `using System.Linq;`");
        }

        // 4. Build-backed reflection C# 14 extension blocks
        using (var refl = new TempDirectory())
        {
            refl.Write("AGENTS.md", QualityFixtures.Agents);
            refl.Write("src/Acme.Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><LangVersion>preview</LangVersion></PropertyGroup></Project>");
            refl.Write("src/Extensions.cs", "namespace Acme.Core;\npublic static class EndpointExtensions { extension(string value) { public string NormalizeForBoundary() => value.Trim(); } }");
            refl.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Core.csproj"));
            refl.Write(".docfx/api/namespaces/Acme.Core.md", $"---\nuid: Acme.Core\nsummary: *content\n---\nUse `EndpointExtensions` when text should be normalized at an ingress boundary before validation or comparison.\n\nStart with `EndpointExtensions` when callers want one explicit `NormalizeForBoundary` call directly on the incoming string.\n\nAvailability: `Acme.Core`\n\n## Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|String|{QualityFixtures.Arrow}|`NormalizeForBoundary`|");
            refl.Write(".docfx/api/types/Acme.Core.EndpointExtensions.md", "---\nuid: Acme.Core.EndpointExtensions\nexample: *content\n---\n```csharp\nusing Acme.Core;\nnamespace Samples;\npublic static class BoundaryInput { public static string Normalize(string value) => value.NormalizeForBoundary(); }\n```");
            var report = DocfxInProcess.Run(refl.Path, "--build-api-model").Report;
            DocfxReportAssert.HasWarning(report, "DOCFX_EXTENSION_BLOCK_UNSUPPORTED");
            DocfxReportAssert.NoError(report, "EXAMPLE_MISSING");
            DocfxReportAssert.NoError(report, "EXAMPLE_TARGET_NOT_USED");
            DocfxReportAssert.NoError(report, "EXTENSION_EXAMPLE_NOT_INVOKED");
        }

        // 5. Public delegate discovery
        using (var del = new TempDirectory())
        {
            del.Write("AGENTS.md", QualityFixtures.Agents);
            del.Write("src/Acme.Delegates.csproj", QualityFixtures.ProjectCsproj);
            del.Write("src/Delegates.cs", "namespace Acme.Delegates;\npublic delegate string PlainHandler(string input);\npublic delegate T GenericHandler<T>(T value);\npublic delegate TSuccess TesterFunc<TResult, out TSuccess>(out TResult result);\npublic sealed class Counter { public int Value { get; set; } }");
            del.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Delegates.csproj"));
            await DocfxEnvironment.InitGitRepoAsync(del.Path, ct);
            del.Write(".docfx/api/namespaces/Acme.Delegates.md", "---\nuid: Acme.Delegates\n---\n\nNamespace overview.");

            var before = DocfxInProcess.Run(del.Path).Report;
            Assert.Equal(4, DocfxReportAssert.Summary(before)["requiredExampleTargets"]!.GetValue<int>());
            DocfxReportAssert.HasError(before, "EXAMPLE_MISSING");

            del.Write(".docfx/api/types/Acme.Delegates.PlainHandler.md", "---\nuid: Acme.Delegates.PlainHandler\nexample: *content\n---\n```csharp\nusing Acme.Delegates;\nnamespace Samples;\npublic static class PlainHandlerExample { public static string Run() => ((PlainHandler)(input => input.ToUpperInvariant()))(\"hello\"); }\n```");
            del.Write(".docfx/api/types/Acme.Delegates.Counter.md", "---\nuid: Acme.Delegates.Counter\nexample: *content\n---\n```csharp\nusing Acme.Delegates;\nnamespace Samples;\npublic static class CounterExample { public static int Next() => new Counter { Value = 42 }.Value; }\n```");
            var after = DocfxInProcess.Run(del.Path).Report;
            DocfxReportAssert.NoError(after, "INTERIM_ARTIFACT_IN_WORKTREE");
            Assert.Equal(2, DocfxReportAssert.ErrorObjects(after).Count(e => e["code"]?.GetValue<string>() == "EXAMPLE_MISSING"));
        }

        // 6. Build-backed type-level xref validation (interface & abstract class not treated as member UIDs)
        using (var xref = new TempDirectory())
        {
            xref.Write("AGENTS.md", QualityFixtures.Agents);
            xref.Write("src/Acme.Xref.csproj", QualityFixtures.ProjectCsproj);
            xref.Write("src/Types.cs", "namespace Acme.Xref;\npublic interface IMyService { string Name { get; } }\npublic abstract class AbstractBase { public string Name => GetType().Name; }\npublic sealed class Concrete { public string Value => \"ok\"; public string GetValue() => Value; }");
            xref.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Xref.csproj"));
            await DocfxEnvironment.InitGitRepoAsync(xref.Path, ct);
            xref.Write(".docfx/api/namespaces/Acme.Xref.md", "---\nuid: Acme.Xref\n---\n\nUse <xref:Acme.Xref.IMyService> for service contracts and [AbstractBase](xref:Acme.Xref.AbstractBase) for shared behavior.\nAvoid method-level links such as <xref:Acme.Xref.Concrete.GetValue()>.");

            var report = DocfxInProcess.Run(xref.Path, "--build-api-model").Report;
            var xrefMsgs = string.Join("\n", DocfxReportAssert.ErrorObjects(report)
                .Where(e => e["code"]?.GetValue<string>() == "XREF_MEMBER_LINK")
                .Select(e => e["message"]?.GetValue<string>() ?? string.Empty));
            Assert.DoesNotContain("Acme.Xref.IMyService", xrefMsgs, StringComparison.Ordinal);
            Assert.DoesNotContain("Acme.Xref.AbstractBase", xrefMsgs, StringComparison.Ordinal);
            Assert.Contains("Acme.Xref.Concrete.GetValue()", xrefMsgs, StringComparison.Ordinal);
        }

        // 7. Extension visibility filter (only public static extension methods)
        using (var vis = new TempDirectory())
        {
            vis.Write("AGENTS.md", QualityFixtures.Agents);
            vis.Write("src/Acme.Visibility.csproj", QualityFixtures.ProjectCsproj);
            vis.Write("src/Visibility.cs", "namespace Acme.Visibility;\npublic static class TextExtensions { public static string PublicNormalize(this string value) => value.Trim().ToUpperInvariant(); private static string PrivateNormalize(this string value) => value.ToLowerInvariant(); internal static string InternalNormalize(this string value) => value; }");
            vis.Write(".docfx/docfx.json", QualityFixtures.NewDocfxJson("src/Acme.Visibility.csproj"));
            await DocfxEnvironment.InitGitRepoAsync(vis.Path, ct);
            vis.Write(".docfx/api/namespaces/Acme.Visibility.md", "---\nuid: Acme.Visibility\n---\n\nNamespace overview.");

            var report = DocfxInProcess.Run(vis.Path).Report;
            Assert.Equal(1, DocfxReportAssert.Summary(report)["extensionMethods"]!.GetValue<int>());
            var missing = string.Join("\n", DocfxReportAssert.ErrorObjects(report)
                .Where(e => e["code"]?.GetValue<string>() == "EXAMPLE_MISSING")
                .Select(e => e["message"]?.GetValue<string>() ?? string.Empty));
            Assert.Contains("PublicNormalize", missing, StringComparison.Ordinal);
            Assert.DoesNotContain("PrivateNormalize", missing, StringComparison.Ordinal);
            Assert.DoesNotContain("InternalNormalize", missing, StringComparison.Ordinal);
        }
    }
}
