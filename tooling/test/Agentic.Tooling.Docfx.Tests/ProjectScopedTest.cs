using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal static class ProjectScopedFixtures
{
    public const string Csproj = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    public const string Agents = """
        <!-- dotnet-docfx-digest:start -->
        Managed DocFX guidance.
        <!-- dotnet-docfx-digest:end -->
        """;

    public static string NewDocfx(params (string Dest, string[] Files)[] groups)
    {
        var entries = string.Join(",\n    ", groups.Select(g =>
        {
            var files = string.Join(", ", g.Files.Select(f => $"\"{f}\""));
            return $"{{ \"src\": [{{ \"src\": \"../\", \"files\": [{files}] }}], \"dest\": \"{g.Dest}\" }}";
        }));

        return $$"""
            {
              "metadata": [
                {{entries}}
              ],
              "build": {
                "content": [{ "files": ["*.md"], "exclude": ["api/namespaces/**", "api/types/**"] }],
                "overwrite": [
                  { "files": ["api/namespaces/**/*.md"] },
                  { "files": ["api/types/**/*.md"] }
                ],
                "dest": "_site"
              }
            }
            """;
    }
}

public sealed class ProjectScopedDryRunAndHintsTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task DryRun_ShouldSelectOneCleanProjectPerMetadataGroupAndReproduceWithSeedAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Core/Acme.Core.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Net/Acme.Net.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Core/Core.cs", "namespace Acme.Core\n{\n    public sealed class Widget { public int N { get; set; } }\n}\n");
        dir.Write("src/Net/Net.cs", "namespace Acme.Net\n{\n    public sealed class Client { public int N { get; set; } }\n}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(
            ("api/core", ["src/Core/Acme.Core.csproj"]),
            ("api/net", ["src/Net/Acme.Net.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var r1 = DocfxInProcess.Run(dir.Path, "--dry-run", "--seed", "7").Report;
        var summary = DocfxReportAssert.Summary(r1);
        Assert.Equal("dry-run", summary["runMode"]!.GetValue<string>());
        Assert.Equal(7, summary["seed"]!.GetValue<long>());
        Assert.Equal("provisional", summary["scopeState"]!.GetValue<string>());
        var groups = r1["scope"]!["metadataGroups"]!.AsArray();
        Assert.Equal(2, groups.Count);
        foreach (var group in groups)
        {
            Assert.False(string.IsNullOrWhiteSpace(group!["selectedProject"]?.GetValue<string>()));
        }

        DocfxReportAssert.HasWarning(r1, "BUILD_BACKED_SCOPE_REQUIRED");
        Assert.StartsWith("dry-run-", summary["completionState"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(summary["canClaimCompletion"]!.GetValue<bool>());

        var r2 = DocfxInProcess.Run(dir.Path, "--dry-run", "--seed", "7").Report;
        var s1 = r1["scope"]!["selectedProjects"]!.AsArray().Select(n => n!.GetValue<string>()).Order().ToArray();
        var s2 = r2["scope"]!["selectedProjects"]!.AsArray().Select(n => n!.GetValue<string>()).Order().ToArray();
        Assert.Equal(s1, s2);
    }

    [Fact]
    public async Task ExplicitProjectHint_ShouldScopeValidationAndNeverClaimCompletionAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Core/Acme.Core.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Net/Acme.Net.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Core/Core.cs", "namespace Acme.Core\n{\n    public sealed class Widget { public int N { get; set; } }\n}\n");
        dir.Write("src/Net/Net.cs", "namespace Acme.Net\n{\n    public sealed class Client { public int N { get; set; } }\n}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(
            ("api/core", ["src/Core/Acme.Core.csproj"]),
            ("api/net", ["src/Net/Acme.Net.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var r = DocfxInProcess.Run(dir.Path, "--project", "Acme.Core").Report;
        Assert.Equal("scoped", DocfxReportAssert.Summary(r)["runMode"]!.GetValue<string>());
        Assert.False(DocfxReportAssert.Summary(r)["canClaimCompletion"]!.GetValue<bool>());

        Assert.DoesNotContain(DocfxReportAssert.ErrorObjects(r), e => e["namespace"]?.GetValue<string>() == "Acme.Net");
        Assert.Contains(DocfxReportAssert.ErrorObjects(r), e => e["namespace"]?.GetValue<string>() == "Acme.Core");
    }

    [Fact]
    public async Task UnknownAndAmbiguousProjectHints_ShouldFailBeforeEditingAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/A/Dup.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/B/Dup.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/A/A.cs", "namespace Dup.A\n{\n    public sealed class One { public int N { get; set; } }\n}\n");
        dir.Write("src/B/B.cs", "namespace Dup.B\n{\n    public sealed class Two { public int N { get; set; } }\n}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/A/Dup.csproj", "src/B/Dup.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--project", "DoesNotExist").Report, "PROJECT_HINT_NOT_FOUND");
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--project", "Dup").Report, "PROJECT_HINT_AMBIGUOUS");
    }

    [Fact]
    public async Task DryRun_ShouldSkipDirtyCandidatesAndFallThroughWhileNonDryRunVerifiesDirtyProjectAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/P1/P1.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/P2/P2.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Q1/Q1.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/P1/P1.cs", "namespace Grp.P1\n{\n    public sealed class A { public int N { get; set; } }\n}\n");
        dir.Write("src/P2/P2.cs", "namespace Grp.P2\n{\n    public sealed class B { public int N { get; set; } }\n}\n");
        dir.Write("src/Q1/Q1.cs", "namespace Grp.Q1\n{\n    public sealed class C { public int N { get; set; } }\n}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(
            ("api/grp", ["src/P1/P1.csproj", "src/P2/P2.csproj"]),
            ("api/q", ["src/Q1/Q1.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        dir.Write("src/P1/P1.cs", "namespace Grp.P1\n{\n    public sealed class A { public int N { get; set; } public int M { get; set; } }\n}\n");
        dir.Write("src/Q1/Q1.cs", "namespace Grp.Q1\n{\n    public sealed class C { public int N { get; set; } public int M { get; set; } }\n}\n");

        var r = DocfxInProcess.Run(dir.Path, "--dry-run", "--seed", "3").Report;
        var grp = r["scope"]!["metadataGroups"]!.AsArray().Single(g => g!["id"]!.GetValue<string>() == "api/grp")!.AsObject();
        var selected = grp["selectedProject"]?.GetValue<string>() ?? string.Empty;
        Assert.Contains("P2", selected, StringComparison.Ordinal);
        DocfxReportAssert.HasWarning(r, "DRY_RUN_GROUP_UNSELECTED");

        var dryExplicit = DocfxInProcess.Run(dir.Path, "--dry-run", "--project", "P1").Report;
        DocfxReportAssert.HasWarning(dryExplicit, "PROJECT_DIRTY_SKIPPED");
        Assert.Empty(dryExplicit["scope"]!["selectedProjects"]!.AsArray());

        var nonDry = DocfxInProcess.Run(dir.Path, "--project", "P1").Report;
        Assert.DoesNotContain(DocfxReportAssert.WarningObjects(nonDry), w => w["code"]?.GetValue<string>() == "PROJECT_DIRTY_SKIPPED");
        Assert.Single(nonDry["scope"]!["selectedProjects"]!.AsArray());
    }
}

public sealed class ProjectScopedGenericArityFamilyTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task AutoDetectedGenericArityFamily_ShouldSkipCoveredSiblingsAndRequireAnchorAndGuidanceAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Fam/Fam.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Fam/Fam.cs", """
            namespace Fam.Tuples
            {
                public sealed class MutableTuple<T1> { public T1 First { get; set; } }
                public sealed class MutableTuple<T1, T2> { public T1 First { get; set; } public T2 Second { get; set; } }
                public sealed class MutableTuple<T1, T2, T3> { public T1 First { get; set; } public T2 Second { get; set; } public T3 Third { get; set; } }
                public sealed class Unrelated { public int N { get; set; } }
            }
            """);
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Fam/Fam.csproj"])));
        dir.Write(".docfx/api/namespaces/Fam.Tuples.md", """
            ---
            uid: Fam.Tuples
            summary: *content
            ---
            Use `MutableTuple<T1>` when you need a small mutable carrier for positional values. Choose the member by arity: the anchor demonstrates the shared workflow and the higher-arity siblings differ only by how many values they carry.

            Availability: `Fam.Tuples`
            """);
        var anchorPath = dir.Write(".docfx/api/types/Fam.Tuples.MutableTuple`1.md", """
            ---
            uid: Fam.Tuples.MutableTuple`1
            example: *content
            ---
            The following example stores one positional value and returns it through the shared tuple workflow.

            ```csharp
            namespace Samples;

            using Fam.Tuples;

            public static class TupleUsage
            {
                public static int FirstValue()
                {
                    var t = new MutableTuple<int> { First = 1 };
                    return t.First;
                }
            }
            ```
            """);
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var r = DocfxInProcess.Run(dir.Path).Report;
        var fam = r["scope"]!["skippedFamilies"]!.AsArray().Single(f => f!["familyId"]!.GetValue<string>() == "MutableTuple-arity")!.AsObject();
        Assert.Equal("Fam.Tuples.MutableTuple`1", fam["anchorUid"]!.GetValue<string>());
        Assert.True(fam["valid"]!.GetValue<bool>());

        Assert.DoesNotContain(DocfxReportAssert.ErrorObjects(r), e =>
            e["code"]?.GetValue<string>() == "EXAMPLE_MISSING" &&
            ((e["message"]?.GetValue<string>()?.Contains("MutableTuple`2", StringComparison.Ordinal) ?? false) ||
             (e["message"]?.GetValue<string>()?.Contains("MutableTuple`3", StringComparison.Ordinal) ?? false)));
        DocfxReportAssert.NoError(r, "FAMILY_ANCHOR_EXAMPLE_MISSING");
        DocfxReportAssert.NoError(r, "FAMILY_NAMESPACE_GUIDANCE_MISSING");
        Assert.Contains(DocfxReportAssert.ErrorObjects(r), e =>
            e["code"]?.GetValue<string>() == "EXAMPLE_MISSING" &&
            (e["message"]?.GetValue<string>()?.Contains("Unrelated", StringComparison.Ordinal) ?? false));

        File.Delete(anchorPath);
        var bad = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.HasError(bad, "FAMILY_ANCHOR_EXAMPLE_MISSING");
        var badFam = bad["scope"]!["skippedFamilies"]!.AsArray().Single(f => f!["familyId"]!.GetValue<string>() == "MutableTuple-arity")!.AsObject();
        Assert.False(badFam["valid"]!.GetValue<bool>());
        Assert.Contains(DocfxReportAssert.ErrorObjects(bad), e =>
            e["code"]?.GetValue<string>() == "EXAMPLE_MISSING" &&
            ((e["message"]?.GetValue<string>()?.Contains("MutableTuple`2", StringComparison.Ordinal) ?? false) ||
             (e["message"]?.GetValue<string>()?.Contains("MutableTuple`3", StringComparison.Ordinal) ?? false)));
    }

    [Fact]
    public async Task AutoDetectedFamily_ShouldFlagMissingAnchorExampleAndNamespaceGuidanceAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Fam/Fam.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Fam/Fam.cs", """
            namespace Fam.Tuples
            {
                public sealed class MutableTuple<T1> { public T1 First { get; set; } }
                public sealed class MutableTuple<T1, T2> { public T1 First { get; set; } public T2 Second { get; set; } }
            }
            """);
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Fam/Fam.csproj"])));
        dir.Write(".docfx/api/namespaces/Fam.Tuples.md", """
            ---
            uid: Fam.Tuples
            summary: *content
            ---
            This area is available for general use across the package and helps applications get work done.

            Availability: `Fam.Tuples`
            """);
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var r = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.HasError(r, "FAMILY_ANCHOR_EXAMPLE_MISSING");
        DocfxReportAssert.HasError(r, "FAMILY_NAMESPACE_GUIDANCE_MISSING");
        var fam = r["scope"]!["skippedFamilies"]!.AsArray().Single(f => f!["familyId"]!.GetValue<string>() == "MutableTuple-arity")!.AsObject();
        Assert.False(fam["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task NormalTargetVolume_ShouldNeverChangeFullRunScopeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Risk/Risk.csproj", ProjectScopedFixtures.Csproj);
        var types = string.Join("\n", Enumerable.Range(1, 6).Select(i => $"    public sealed class T{i} {{ public int N {{ get; set; }} }}"));
        dir.Write("src/Risk/Risk.cs", $"namespace Risk.Surface\n{{\n{types}\n}}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Risk/Risk.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var r = DocfxInProcess.Run(dir.Path).Report;
        Assert.False(r.ContainsKey("qualityRisk"));
        Assert.Equal("full", DocfxReportAssert.Summary(r)["runMode"]!.GetValue<string>());
        Assert.Single(r["scope"]!["selectedProjects"]!.AsArray());
    }
}

public sealed class ProjectScopedOwnershipAndForwardingTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task CrossAssemblyOwnershipDiagnostics_ShouldBlockUntilExactUidAndReceiverEvidenceClearsThemAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/One/One.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Two/Two.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/One/One.cs", """
            namespace Pkg.One
            {
                public sealed class Result { public int N { get; set; } }

                public static class Helpers
                {
                    public static string Describe(this string value) => value.Trim();
                }
            }
            """);
        dir.Write("src/Two/Two.cs", """
            namespace Pkg.Two
            {
                public sealed class Result { public int N { get; set; } }

                public static class Helpers
                {
                    public static string Summarize(this string value) => value.ToUpperInvariant();
                }
            }
            """);
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(
            ("api/one", ["src/One/One.csproj"]),
            ("api/two", ["src/Two/Two.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var initial = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.HasError(initial, "SYMBOL_COLLISION_UNRESOLVED");
        DocfxReportAssert.HasError(initial, "EXTENSION_OWNER_AMBIGUOUS");
        Assert.DoesNotContain(DocfxReportAssert.WarningObjects(initial), w => w["code"]?.GetValue<string>() is "SYMBOL_COLLISION_UNRESOLVED" or "EXTENSION_OWNER_AMBIGUOUS");
        var byCode = DocfxReportAssert.Summary(initial)["remainingDiagnosticsByCode"]!.AsObject();
        Assert.True(byCode.ContainsKey("SYMBOL_COLLISION_UNRESOLVED"));
        Assert.True(byCode.ContainsKey("EXTENSION_OWNER_AMBIGUOUS"));

        dir.Write(".docfx/api/types/Pkg.One.Result.md", """
            ---
            uid: Pkg.One.Result
            example: *content
            ---
            This example records a result from the first package and exposes the stored value.

            ```csharp
            namespace Samples;

            using Pkg.One;

            public static class FirstResult
            {
                public static int Read() => new Result { N = 1 }.N;
            }
            ```
            """);
        dir.Write(".docfx/api/types/Pkg.Two.Result.md", """
            ---
            uid: Pkg.Two.Result
            example: *content
            ---
            This example records a result from the second package and exposes the stored value.

            ```csharp
            namespace Samples;

            using Pkg.Two;

            public static class SecondResult
            {
                public static int Read() => new Result { N = 2 }.N;
            }
            ```
            """);
        dir.Write(".docfx/api/types/Pkg.One.Helpers.md", """
            ---
            uid: Pkg.One.Helpers
            example: *content
            ---
            This example trims text with the helper owned by the first package.

            ```csharp
            namespace Samples;

            using Pkg.One;

            public static class FirstDescription
            {
                public static string Read() => Helpers.Describe(" text ");
            }
            ```
            """);
        dir.Write(".docfx/api/types/Pkg.Two.Helpers.md", """
            ---
            uid: Pkg.Two.Helpers
            example: *content
            ---
            This example normalizes text with the helper owned by the second package.

            ```csharp
            namespace Samples;

            using Pkg.Two;

            public static class SecondDescription
            {
                public static string Read() => Helpers.Summarize("text");
            }
            ```
            """);

        var staticCalls = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.NoError(staticCalls, "SYMBOL_COLLISION_UNRESOLVED");
        DocfxReportAssert.HasError(staticCalls, "EXTENSION_OWNER_AMBIGUOUS");

        dir.Write(".docfx/api/types/Pkg.One.Helpers.md", """
            ---
            uid: Pkg.One.Helpers
            example: *content
            ---
            This example trims text through receiver syntax so ownership remains tied to the first package import.

            ```csharp
            namespace Samples;

            using Pkg.One;

            public static class FirstDescription
            {
                public static string Read()
                {
                    var value = " text ";
                    return value.Describe();
                }
            }
            ```
            """);
        dir.Write(".docfx/api/types/Pkg.Two.Helpers.md", """
            ---
            uid: Pkg.Two.Helpers
            example: *content
            ---
            This example normalizes text through receiver syntax so ownership remains tied to the second package import.

            ```csharp
            namespace Samples;

            using Pkg.Two;

            public static class SecondDescription
            {
                public static string Read()
                {
                    var value = "text";
                    return value.Summarize();
                }
            }
            ```
            """);

        var resolved = DocfxInProcess.Run(dir.Path).Report;
        DocfxReportAssert.NoError(resolved, "SYMBOL_COLLISION_UNRESOLVED");
        DocfxReportAssert.NoError(resolved, "EXTENSION_OWNER_AMBIGUOUS");
        var resolvedByCode = DocfxReportAssert.Summary(resolved)["remainingDiagnosticsByCode"]!.AsObject();
        Assert.False(resolvedByCode.ContainsKey("SYMBOL_COLLISION_UNRESOLVED"));
        Assert.False(resolvedByCode.ContainsKey("EXTENSION_OWNER_AMBIGUOUS"));
    }

    [Fact]
    public async Task UnresolvedTypeForwarding_ShouldEmitWarningAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Fwd/Fwd.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Fwd/Fwd.cs", """
            using System.Runtime.CompilerServices;

            [assembly: TypeForwardedTo(typeof(SomeMovedType))]

            namespace Fwd.Surface
            {
                public sealed class Local { public int N { get; set; } }
            }

            public sealed class SomeMovedType { }
            """);
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Fwd/Fwd.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        DocfxReportAssert.HasWarning(DocfxInProcess.Run(dir.Path).Report, "TYPE_FORWARDING_UNRESOLVED");
    }
}

public sealed partial class ProjectScopedManifestAndResumeTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"```csharp\r?\n(?<code>.*?)```", RegexOptions.Singleline)]
    private static partial Regex CSharpBlockRegex();

    [Fact]
    public async Task ProjectManifest_ShouldBeWrittenDeterministicallyWithoutBomAndWithReviewTemplateAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        using var artifactDir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Core/Acme.Core.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Core/Core.cs", "namespace Acme.Core\n{\n    public sealed class Widget { public int N { get; set; } }\n}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Core/Acme.Core.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var manifestPath = artifactDir.Combine("manifest.json");
        _ = DocfxInProcess.Run(dir.Path, "--project-manifest", manifestPath).Report;

        Assert.True(File.Exists(manifestPath));
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, ct))!.AsObject();
        Assert.Equal(2, manifest["schemaVersion"]!.GetValue<int>());
        var packets = manifest["packets"]!.AsArray();
        Assert.NotEmpty(packets);
        Assert.Contains("Acme.Core", packets[0]!["namespaces"]!.AsArray().Select(n => n!.GetValue<string>()));

        var reviewPath = artifactDir.Combine("manifest.review.json");
        Assert.True(File.Exists(reviewPath));
        var review = JsonNode.Parse(await File.ReadAllTextAsync(reviewPath, ct))!.AsObject();
        var pagePaths = review["pages"]!.AsArray().Select(p => p!["path"]!.GetValue<string>()).ToArray();
        Assert.Contains(".docfx/api/namespaces/Acme.Core.md", pagePaths);
        Assert.Contains(".docfx/api/types/Acme.Core.Widget.md", pagePaths);

        var bytes = await File.ReadAllBytesAsync(manifestPath, ct);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "Manifest must be BOM-less.");
    }

    [Fact]
    public async Task DryRunManifest_ShouldResumeThroughAllScopedAndFullCompletionGatesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        using var artifactDir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Core/Acme.Core.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Core/Core.cs", """
            namespace Acme.Core
            {
                public sealed class Widget
                {
                    public int Capacity { get; set; }
                }
            }
            """);
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Core/Acme.Core.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var manifestPath = artifactDir.Combine("dry-run-manifest.json");
        var initial = DocfxInProcess.Run(dir.Path, "--dry-run", "--seed", "17", "--build-api-model", "--project-manifest", manifestPath).Report;
        Assert.True(File.Exists(manifestPath));
        Assert.Single(initial["scope"]!["selectedProjects"]!.AsArray());
        Assert.False(string.IsNullOrWhiteSpace(initial["scope"]!["resumeCommand"]?.GetValue<string>()));

        dir.Write(".docfx/api/namespaces/Acme.Core.md", """
            ---
            uid: Acme.Core
            summary: *content
            ---
            Use this namespace to configure small work units with an explicit capacity that callers can inspect before dispatch. `Widget` is the concrete entry point when the capacity belongs to one operation rather than shared application state.

            Availability: `Acme.Core`
            """);
        var typePagePath = dir.Write(".docfx/api/types/Acme.Core.Widget.md", """
            ---
            uid: Acme.Core.Widget
            example: *content
            ---
            The example creates a bounded work unit and returns the configured capacity so the observable result can feed admission or batching logic.

            ```csharp
            namespace Samples;

            using System;
            using Acme.Core;

            public static class WidgetCapacity
            {
                public static int ConfigureForBatch(int itemCount)
                {
                    var widget = new Widget { Capacity = Math.Max(1, itemCount) };
                    return widget.Capacity;
                }
            }
            ```
            """);

        var missingReview = DocfxInProcess.Run(dir.Path, "--resume-project-manifest", manifestPath).Report;
        DocfxReportAssert.HasError(missingReview, "REVIEW_REPORT_MISSING");

        var reviewPath = artifactDir.Combine("dry-run-manifest.review.json");
        var reviewData = JsonNode.Parse(await File.ReadAllTextAsync(reviewPath, ct))!.AsObject();
        foreach (var node in reviewData["pages"]!.AsArray())
        {
            var page = node!.AsObject();
            var isNamespace = page["path"]!.GetValue<string>().Contains("namespaces", StringComparison.Ordinal);
            page["evidence"] = isNamespace ? "src/Core/Core.cs and README.md" : "src/Core/Core.cs public Widget API";
            page["purpose"] = isNamespace ? "Explains when bounded work-unit capacity belongs to one operation." : "Shows callers how to configure a bounded work unit before dispatch.";
            page["observableOutcome"] = isNamespace ? "namespace guidance" : "Returns the effective capacity used by batching logic.";
            page["patternComparison"] = "Compared with every page in this one-packet pilot; wording and code are specific to Widget capacity.";
        }

        await File.WriteAllTextAsync(reviewPath, reviewData.ToJsonString(), new UTF8Encoding(false), ct);

        var final = DocfxInProcess.Run(
            dir.Path,
            "--resume-project-manifest", manifestPath,
            "--review-report", reviewPath,
            "--build-api-model",
            "--validate-samples",
            "--verify-docfx-build").Report;

        var finalSummary = DocfxReportAssert.Summary(final);
        Assert.Equal("dry-run", finalSummary["runMode"]!.GetValue<string>());
        Assert.Equal("dry-run-passed", finalSummary["completionState"]!.GetValue<string>());
        Assert.Equal(1, finalSummary["samplesCompiled"]!.GetValue<int>());
        Assert.Equal(1, finalSummary["docfxBuildsVerified"]!.GetValue<int>());
        Assert.Single(final["scope"]!["selectedProjects"]!.AsArray());
        DocfxReportAssert.NoError(final, "PROJECT_DIRTY_SKIPPED");
        DocfxReportAssert.NoError(final, "PROJECT_MANIFEST_DIRTY_CONFLICT");
        DocfxReportAssert.NoError(final, "REVIEW_REPORT_INCOMPLETE");
        DocfxReportAssert.NoError(final, "EXAMPLE_MISSING");
        DocfxReportAssert.NoError(final, "SAMPLE_COMPILE_FAILED");

        // The ordinary full completion boundary also accepts a maintained project-bound example.
        var pageText = await File.ReadAllTextAsync(typePagePath, ct);
        var codeMatch = CSharpBlockRegex().Match(pageText);
        Assert.True(codeMatch.Success);
        var consumer = codeMatch.Groups["code"].Value.Replace("public static class WidgetCapacity", "internal static class WidgetCapacity", StringComparison.Ordinal);
        dir.Write("src/Core/WidgetCapacity.cs", consumer);
        const string binding = "// docfx-context: src/Core/Acme.Core.csproj\n// docfx-source: src/Core/WidgetCapacity.cs\n";
        dir.Write(".docfx/api/types/Acme.Core.Widget.md", pageText.Replace(codeMatch.Groups["code"].Value, binding + consumer, StringComparison.Ordinal));
        await DocfxEnvironment.RunAgentsAsync(dir.Path, ct);

        var complete = DocfxInProcess.Run(dir.Path, "--build-api-model", "--validate-samples", "--verify-docfx-build").Report;
        var completeSummary = DocfxReportAssert.Summary(complete);
        Assert.True(completeSummary["fullVerificationRan"]!.GetValue<bool>());
        Assert.True(completeSummary["canClaimCompletion"]!.GetValue<bool>());
        Assert.Equal(0, completeSummary["remainingWorkItems"]!.GetValue<int>());
        Assert.Empty(completeSummary["remainingGates"]!.AsArray());
        Assert.Empty(completeSummary["remainingDiagnosticsByCode"]!.AsObject());
        Assert.Equal(0, completeSummary["newlyIntroducedSkipMarkers"]!.GetValue<int>());
        Assert.Equal(0, completeSummary["interimArtifacts"]!.GetValue<int>());
    }

    [Fact]
    public async Task InvalidResumeManifest_ShouldFailClosedWithoutSelectingFullRepositoryAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Core/Acme.Core.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Core/Core.cs", "namespace Acme.Core; public sealed class Widget { public int N { get; set; } }");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Core/Acme.Core.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var r = DocfxInProcess.Run(dir.Path, "--resume-project-manifest", dir.Combine("missing.json")).Report;
        DocfxReportAssert.HasError(r, "PROJECT_MANIFEST_INVALID");
        Assert.Empty(r["scope"]!["selectedProjects"]!.AsArray());
    }
}

public sealed class ProjectScopedOverwriteWriterAndCliContractTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task SafeOverwriteWriter_ShouldPreserveEncodingAndRefuseDirtyDuplicateOrUnbalancedWritesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Core/Acme.Core.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Core/Core.cs", "namespace Acme.Core\n{\n    public sealed class Widget { public int N { get; set; } }\n}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Core/Acme.Core.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        const string target = ".docfx/api/types/Acme.Core.Widget.md";
        var reqPath = dir.Write("req.json", new JsonObject
        {
            ["file"] = target,
            ["uid"] = "Acme.Core.Widget",
            ["mapping"] = "example",
            ["prose"] = "Build a widget.",
            ["fence"] = "```csharp\nvar w = new Acme.Core.Widget { N = 1 };\n```",
        }.ToJsonString());

        var writeResult = DocfxInProcess.RunRaw("--repo-root", dir.Path, "--write-overwrite", reqPath, "--json").Report;
        Assert.Equal("passed", writeResult["status"]!.GetValue<string>());

        var writtenPath = dir.Combine(".docfx", "api", "types", "Acme.Core.Widget.md");
        Assert.True(File.Exists(writtenPath));
        var content = await File.ReadAllTextAsync(writtenPath, ct);
        Assert.Contains("uid: Acme.Core.Widget", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\n", content, StringComparison.Ordinal);
        var bytes = await File.ReadAllBytesAsync(writtenPath, ct);
        Assert.NotEqual((byte)0xEF, bytes[0]);

        await DocfxEnvironment.CommitAllGitChangesAsync(dir.Path, "overwrite", ct);

        var dup = DocfxInProcess.RunRaw("--repo-root", dir.Path, "--write-overwrite", reqPath, "--json").Report;
        DocfxReportAssert.HasError(dup, "OVERWRITE_UID_DUPLICATE");

        var badReqPath = dir.Write("bad.json", new JsonObject
        {
            ["file"] = ".docfx/api/types/Acme.Core.Other.md",
            ["uid"] = "Acme.Core.Other",
            ["mapping"] = "example",
            ["fence"] = "```csharp\nvar x = 1;",
        }.ToJsonString());
        var bad = DocfxInProcess.RunRaw("--repo-root", dir.Path, "--write-overwrite", badReqPath, "--json").Report;
        DocfxReportAssert.HasError(bad, "OVERWRITE_FENCE_UNBALANCED");

        await File.AppendAllTextAsync(writtenPath, "\n<!-- edit -->\n", new UTF8Encoding(false), ct);
        var req2Path = dir.Write("req2.json", new JsonObject
        {
            ["file"] = target,
            ["uid"] = "Acme.Core.Widget2",
            ["mapping"] = "example",
            ["fence"] = "```csharp\nvar y = 2;\n```",
        }.ToJsonString());
        var dirty = DocfxInProcess.RunRaw("--repo-root", dir.Path, "--write-overwrite", req2Path, "--json").Report;
        DocfxReportAssert.HasError(dirty, "OVERWRITE_DIRTY_REFUSED");
    }

    [Fact]
    public async Task CliProcessBoundary_ShouldKeepSingleJsonDocumentOnStdoutAndHeartbeatsOnStderrAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        dir.Write("AGENTS.md", ProjectScopedFixtures.Agents);
        dir.Write("src/Core/Acme.Core.csproj", ProjectScopedFixtures.Csproj);
        dir.Write("src/Core/Core.cs", "namespace Acme.Core\n{\n    public sealed class Widget { public int N { get; set; } }\n}\n");
        dir.Write(".docfx/docfx.json", ProjectScopedFixtures.NewDocfx(("api", ["src/Core/Acme.Core.csproj"])));
        await DocfxEnvironment.InitGitRepoAsync(dir.Path, ct);

        var docfxDll = await BuiltDocfxApp.DocfxAsync();

        var normal = await BuiltDocfxApp.RunAsync(
            DocfxEnvironment.DotnetPath,
            [docfxDll, "--repo-root", dir.Path, "--json"],
            dir.Path,
            ct);
        var trimmedOut = normal.StdOut.TrimStart();
        Assert.StartsWith("{", trimmedOut, StringComparison.Ordinal);
        var parsed = JsonNode.Parse(trimmedOut)!.AsObject();
        Assert.NotNull(parsed["summary"]);
        Assert.Contains("[ ] project", normal.StdErr, StringComparison.Ordinal);

        var quiet = await BuiltDocfxApp.RunAsync(
            DocfxEnvironment.DotnetPath,
            [docfxDll, "--repo-root", dir.Path, "--json", "--quiet"],
            dir.Path,
            ct);
        Assert.DoesNotContain("[ ] project", quiet.StdErr, StringComparison.Ordinal);
        Assert.StartsWith("{", quiet.StdOut.TrimStart(), StringComparison.Ordinal);
        Assert.NotNull(JsonNode.Parse(quiet.StdOut.TrimStart())!["summary"]);
    }
}
