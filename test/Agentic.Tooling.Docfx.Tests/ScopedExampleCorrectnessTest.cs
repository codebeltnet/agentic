using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal static class ScopedExampleFixture
{
    public const string ProjectXml = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";
    public const string WidgetUid = "Demo.Core.Widget";
    public const string MethodUid = "Demo.Core.TextExtensions.NormalizeName(System.String)";
    public const string WidgetPage = ".docfx/api/types/Demo.Core.Widget.md";

    public static string NewExample(string uid, string code) =>
        $"---\nuid: {uid}\nexample: *content\n---\n\nCreate a widget in a standalone console application and print its name to confirm the default value is alpha.\n\n```csharp\n{code}\n```\n";

    public static void Populate(TempDirectory dir)
    {
        dir.Write("src/Demo.Core/Demo.Core.csproj", ProjectXml);
        dir.Write("src/Demo.Core/Widget.cs", """
            namespace Demo.Core;
            public sealed class Widget { public string Name => "alpha"; }
            public static class WidgetFactory { public static Widget Create() => new(); }
            public static class TextExtensions
            {
                public static string NormalizeName(this string value) => value.Trim();
                public static string OtherName(this string value) => value.ToUpperInvariant();
            }
            """);
        dir.Write(".docfx/docfx.json", """
            {
              "metadata": [{"src":[{"src":"../","files":["src/Demo.Core/Demo.Core.csproj"]}],"dest":"api","properties":{"TargetFramework":"net10.0"}}],
              "build":{"content":[{"files":["*.md"],"exclude":["api/types/**","api/namespaces/**"]}],"overwrite":[{"files":["api/types/**/*.md","api/namespaces/**/*.md"]}],"dest":"_site"}
            }
            """);
        dir.Write("AGENTS.md", "<!-- dotnet-docfx-digest:start -->\nManaged DocFX guidance.\n<!-- dotnet-docfx-digest:end -->");
        dir.Write(".docfx/api/namespaces/Demo.Core.md", "---\nuid: Demo.Core\n---\n\nProvides widget operations.");
        dir.Write(WidgetPage, NewExample(WidgetUid, "// Program.cs\nusing System;\nusing Demo.Core;\nConsole.WriteLine(new Widget().Name);"));
        dir.Write(".docfx/api/types/Demo.Core.TextExtensions.md", """
            ---
            uid: Demo.Core.TextExtensions
            example: *content
            ---

            Normalize a name by trimming surrounding spaces.

            ```csharp
            // Program.cs
            using System;
            using Demo.Core;
            var name = " alpha ";
            Console.WriteLine(name.NormalizeName());
            ```

            Convert a name to uppercase.

            ```csharp
            // Program.cs
            using System;
            using Demo.Core;
            var name = "alpha";
            Console.WriteLine(name.OtherName());
            ```
            """);
    }
}

public sealed class ScopedExampleExtensionTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void ExtensionMethodUid_ShouldScopeCompilationAndLedgerToMatchingDeclaringClassFence()
    {
        using var dir = new TempDirectory();
        using var ledgerDir = new TempDirectory();
        ScopedExampleFixture.Populate(dir);

        var ledgerPath = ledgerDir.Combine("ledger.json");
        var result = DocfxInProcess.Run(dir.Path, "--build-api-model", "--uid", ScopedExampleFixture.MethodUid, "--validate-samples", "--init-behavioral-ledger", ledgerPath);

        Assert.True(File.Exists(ledgerPath), $"Fixture did not initialize a ledger: {DocfxReportAssert.Errors(result.Report).ToJsonString()}");
        var ledger = JsonNode.Parse(File.ReadAllText(ledgerPath))!.AsObject();
        var ids = ledger["examples"]!.AsArray().Select(e => e!["exampleId"]!.GetValue<string>()).ToArray();

        Assert.Equal(1, DocfxReportAssert.Summary(result.Report)["samplesCompiled"]!.GetValue<int>());
        Assert.Equal(["Demo.Core.TextExtensions#1"], ids);
    }
}

public sealed class ScopedExampleRecipesTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task CheckRecipesWithUidSelector_ShouldCheckOnlySelectedIndexedOrBareUidRecipesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        ScopedExampleFixture.Populate(dir);

        const string firstCode = "System.Console.WriteLine(\"one\");";
        const string secondCode = "System.Console.WriteLine(\"two\");";
        const string uid = "Demo.Core.Multi";

        var page = ScopedExampleFixture.NewExample(uid, firstCode) + $"\n```csharp\n{secondCode}\n```\n";
        dir.Write(".docfx/api/types/Demo.Core.Multi.md", page);

        static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var settings = new JsonObject
        {
            ["examples"] = new JsonArray(
                new JsonObject
                {
                    ["uid"] = uid,
                    ["exampleId"] = $"{uid}#1",
                    ["fenceOrdinal"] = 1,
                    ["sourceSha256"] = Sha(firstCode),
                    ["manifest"] = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "console", ["framework"] = "net10.0", ["dependsOn"] = new JsonArray() },
                },
                new JsonObject
                {
                    ["uid"] = uid,
                    ["exampleId"] = $"{uid}#2",
                    ["fenceOrdinal"] = 2,
                    ["sourceSha256"] = Sha(secondCode),
                    ["manifest"] = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "console", ["framework"] = "net10.0", ["dependsOn"] = new JsonArray() },
                }),
        };
        dir.Write(".docfx/run-actions.settings.json", settings.ToJsonString());

        var singleResult = await DocfxEnvironment.RunGenerateRunActionsAsync(dir.Path, ["--check-recipes", "--json", "--uid", $"{uid}#1"], ct);
        var singleReport = DocfxEnvironment.ParseJsonOutput(singleResult, "check-recipes single").AsObject();
        Assert.Equal(0, singleResult.ExitCode);
        Assert.Empty(singleReport["issues"]!.AsArray());
        Assert.Equal(1, singleReport["summary"]!["matched"]!.GetValue<int>());

        var bothResult = await DocfxEnvironment.RunGenerateRunActionsAsync(dir.Path, ["--check-recipes", "--json", "--uid", uid], ct);
        var bothReport = DocfxEnvironment.ParseJsonOutput(bothResult, "check-recipes bare uid").AsObject();
        Assert.Equal(0, bothResult.ExitCode);
        Assert.Equal(2, bothReport["summary"]!["matched"]!.GetValue<int>());
    }
}

public sealed class ScopedExampleResumeTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void UidScopedManifest_ShouldPreserveScopeOnResumeAndFailClosedOnConflictingSelector()
    {
        using var dir = new TempDirectory();
        using var manifestDir = new TempDirectory();
        ScopedExampleFixture.Populate(dir);

        var manifest = manifestDir.Combine("scope.json");
        var prepared = DocfxInProcess.Run(dir.Path, "--uid", $"{ScopedExampleFixture.WidgetUid}#1", "--project-manifest", manifest).Report;
        Assert.Equal("uid", prepared["scope"]!["scopeKind"]!.GetValue<string>());
        Assert.Contains($"{ScopedExampleFixture.WidgetUid}#1", prepared["scope"]!["selectedExamples"]!.AsArray().Select(n => n!.GetValue<string>()));

        var resumed = DocfxInProcess.Run(dir.Path, "--resume-project-manifest", manifest, "--validate-samples").Report;
        Assert.Contains($"{ScopedExampleFixture.WidgetUid}#1", resumed["scope"]!["selectedExamples"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(1, DocfxReportAssert.Summary(resumed)["samplesCompiled"]!.GetValue<int>());

        var mismatch = DocfxInProcess.Run(dir.Path, "--resume-project-manifest", manifest, "--uid", "Demo.Core.TextExtensions#2", "--validate-samples").Report;
        DocfxReportAssert.HasError(mismatch, "PROJECT_MANIFEST_INVALID");
        Assert.Equal(0, DocfxReportAssert.Summary(mismatch)["samplesCompiled"]!.GetValue<int>());
    }
}

public sealed class ScopedExampleCompanionTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void CompanionReference_ShouldCompileConsistentlyInUidScopedAndRepositoryWideValidation()
    {
        using var dir = new TempDirectory();
        ScopedExampleFixture.Populate(dir);

        dir.Write("src/Demo.Companion/Demo.Companion.csproj",
            ScopedExampleFixture.ProjectXml.Replace("</Project>", "<ItemGroup><ProjectReference Include=\"../Demo.Core/Demo.Core.csproj\" /></ItemGroup></Project>", StringComparison.Ordinal));
        dir.Write("src/Demo.Companion/Names.cs", """
            using Demo.Core;
            namespace Demo.Companion;
            public static class Names { public static string Read(Widget widget) => widget.Name; }
            """);
        dir.Write(ScopedExampleFixture.WidgetPage,
            ScopedExampleFixture.NewExample(ScopedExampleFixture.WidgetUid, "// Program.cs\nusing System;\nusing Demo.Core;\nusing Demo.Companion;\nConsole.WriteLine(Names.Read(new Widget()));"));

        var scoped = DocfxInProcess.Run(dir.Path, "--uid", ScopedExampleFixture.WidgetUid, "--validate-samples").Report;
        Assert.Equal(1, DocfxReportAssert.Summary(scoped)["samplesCompiled"]!.GetValue<int>());

        var whole = DocfxInProcess.Run(dir.Path, "--validate-samples").Report;
        DocfxReportAssert.NoError(whole, "SAMPLE_COMPILE_FAILED");
        Assert.True(DocfxReportAssert.Summary(whole)["samplesCompiled"]!.GetValue<int>() >= 3);
    }
}

public sealed class ScopedExampleDelegateTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void DelegateAndLinqCallbacks_ShouldDistinguishExecutedFromDeferredOrUnreachableCalls()
    {
        using var dir = new TempDirectory();
        ScopedExampleFixture.Populate(dir);

        const string delegatePrefix = "// Program.cs\nusing System;\nusing Demo.Core;\nFunc<string> read = () => WidgetFactory.Create().Name;\n";
        dir.Write(ScopedExampleFixture.WidgetPage, ScopedExampleFixture.NewExample(ScopedExampleFixture.WidgetUid, delegatePrefix + "Console.WriteLine(read());"));
        DocfxReportAssert.NoError(DocfxInProcess.Run(dir.Path, "--uid", ScopedExampleFixture.WidgetUid).Report, "EXAMPLE_TARGET_NOT_USED", "direct delegate invocation");

        dir.Write(ScopedExampleFixture.WidgetPage, ScopedExampleFixture.NewExample(ScopedExampleFixture.WidgetUid, delegatePrefix + "Console.WriteLine(\"ready\");"));
        DocfxReportAssert.HasError(DocfxInProcess.Run(dir.Path, "--uid", ScopedExampleFixture.WidgetUid).Report, "EXAMPLE_TARGET_NOT_USED", "uncalled delegate");

        const string query = "names.Select(name => WidgetFactory.Create().Name)";
        const string program = "// Program.cs\nusing System;\nusing System.Linq;\nusing Demo.Core;\nvar names = new[] { \"alpha\" };\n";
        (string Code, bool Executed)[] callbacks =
        [
            ($"Console.WriteLine({query}.ToArray()[0]);", true),
            ($"Console.WriteLine(Enumerable.ToArray(source: {query})[0]);", true),
            ($"var pending = {query}; Console.WriteLine(\"ready\");", false),
            ($"return; Console.WriteLine({query}.ToArray()[0]);", false),
            ($"if (false) {{ Console.WriteLine({query}.ToArray()[0]); }}", false),
            ($"Console.WriteLine({query}.Count());", false),
            ("return; Console.WriteLine(((Func<string>)(() => WidgetFactory.Create().Name))());", false),
        ];

        foreach (var (code, executed) in callbacks)
        {
            dir.Write(ScopedExampleFixture.WidgetPage, ScopedExampleFixture.NewExample(ScopedExampleFixture.WidgetUid, program + code));
            var report = DocfxInProcess.Run(dir.Path, "--uid", ScopedExampleFixture.WidgetUid).Report;
            var used = !DocfxReportAssert.ErrorObjects(report).Any(e => e["code"]?.GetValue<string>() == "EXAMPLE_TARGET_NOT_USED");
            Assert.True(used == executed, $"Expected callback execution={executed} for '{code}', actual errors={DocfxReportAssert.Errors(report).ToJsonString()}");
        }
    }
}
