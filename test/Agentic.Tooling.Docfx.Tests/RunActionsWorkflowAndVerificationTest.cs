using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal static class DeterministicWorkflowFixture
{
    public const string CleanWrapperMd = "---\nuid: Demo.WrapperClean\n---\n# Clean wrapper\n\n```csharp\nusing System;\n\npublic sealed class CleanExample\n{\n    public void Demonstrate()\n    {\n        Console.WriteLine(\"clean ok\");\n    }\n}\n```";

    public static (string CleanPath, string AsyncExprPath, string MultiPath, string SettingsPath, string FenceTwoHash) Populate(TempDirectory dir)
    {
        dir.Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Shared.Telemetry" Version="2.1.0" />
              </ItemGroup>
            </Project>
            """);
        dir.Write("src/Acme.AppSubtree/Directory.Build.props", "<Project><PropertyGroup><IsPackable>false</IsPackable><Version>99.0.0</Version></PropertyGroup></Project>");
        dir.Write("src/Acme.AppSubtree/Directory.Packages.props", "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include=\"Shared.Telemetry\" Version=\"9.9.9\" /></ItemGroup></Project>");
        dir.Write("src/Acme.AppSubtree/Acme.AppSubtree.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Shared.Telemetry\" /></ItemGroup></Project>");
        dir.Write("src/Acme.AppSubtree/AppOnlyHelper.cs", "namespace Acme.AppSubtree;\npublic sealed class AppOnlyHelper { }");

        dir.Write("src/Acme.Net/Acme.Net.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><PackageId>Acme.Net</PackageId><Version>11.0.0</Version></PropertyGroup><ItemGroup><PackageReference Include=\"Shared.Telemetry\" /></ItemGroup></Project>");
        dir.Write("src/Acme.Net/HttpManager.cs", "namespace Acme.Net.Http;\npublic sealed class HttpManager { }");

        dir.Write("src/Acme.Internal/Acme.Internal.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup></Project>");
        dir.Write("src/Acme.Internal/SecretHelper.cs", "namespace Acme.Internal;\npublic sealed class SecretHelper { }");

        dir.Write("src/Acme.Xml/Acme.Xml.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><PackageId>Acme.Xml</PackageId><Version>11.0.0</Version></PropertyGroup></Project>");
        dir.Write("src/Acme.Xml/XmlConvert.cs", "namespace Acme.Xml.Serialization;\npublic static class XmlConvert { }");

        dir.Write("docfx.json", """
            {
              "metadata": [{
                "src": [{ "files": ["src/Acme.Net/Acme.Net.csproj", "src/Acme.Internal/Acme.Internal.csproj", "src/Acme.Xml/Acme.Xml.csproj"] }],
                "properties": { "TargetFramework": "net10.0" }
              }],
              "build": {
                "content": [{ "files": ["docs/*.md"] }],
                "template": ["default", "modern"],
                "dest": "_site"
              }
            }
            """);

        var cleanPath = dir.Write("docs/WrapperClean.md", CleanWrapperMd);
        var asyncExprPath = dir.Write("docs/AsyncExprWrapper.md", "---\nuid: Demo.AsyncExprWrapper\n---\n# Async expression-bodied wrapper\n\n```csharp\nusing System;\nusing System.Threading.Tasks;\n\npublic sealed class AsyncExprExample\n{\n    public async Task<int> DemonstrateAsync() => await Task.FromResult(42);\n}\n```");
        dir.Write("docs/WebConsole.md", "---\nuid: Demo.WebConsole\n---\n# Non-blocking ASP.NET Core console sample\n\n```csharp\nusing System;\nusing Microsoft.AspNetCore.Http;\n\nvar context = new DefaultHttpContext();\ncontext.Request.Method = HttpMethods.Get;\nConsole.WriteLine(context.Request.Method);\n```");
        dir.Write("docs/WrapperMembers.md", "---\nuid: Demo.WrapperMembers\n---\n# Wrapper with members\n\n```csharp\nusing System;\n\nnamespace Demo;\n\npublic sealed class MemberExample\n{\n    private readonly string _msg = \"members-ok\";\n    public void Demonstrate() => Console.WriteLine(Format());\n    private string Format() => _msg;\n}\n```");
        dir.Write("docs/HostParam.md", "---\nuid: Demo.HostParam\n---\n# Parameterized host method\n\n```csharp\nusing Microsoft.Extensions.DependencyInjection;\n\npublic sealed class StartupExample\n{\n    public void ConfigureServices(IServiceCollection services)\n    {\n    }\n}\n```");
        dir.Write("docs/NoEntry.md", "---\nuid: Demo.NoEntry\n---\n# Options model without entry\n\n```csharp\npublic sealed class JustOptions\n{\n    public int Timeout { get; set; } = 30;\n}\n```");
        dir.Write("docs/SilentConsole.md", "---\nuid: Demo.SilentConsole\n---\n# Silent console\n\n```csharp\nvar x = 1 + 1;\n```");
        dir.Write("docs/HostBlocking.md", "---\nuid: Demo.AppTagHelperOptions\n---\n# Blocking ASP.NET Core host\n\n```csharp\nvar builder = WebApplication.CreateBuilder(args);\nvar app = builder.Build();\napp.MapGet(\"/\", () => \"host-harness-ok\");\napp.Run();\n```");
        dir.Write("docs/SplitPkg.md", "---\nuid: Acme.Net.Http.HttpManager\n---\n# Split package type ownership\n\n```csharp\nusing Acme.Net.Http;\nusing Shared.Telemetry;\n\nvar mgr = new HttpManager();\n```");
        dir.Write("docs/Unpublished.md", "---\nuid: Acme.Internal.SecretHelper\n---\n# Unpublished project ownership\n\n```csharp\nusing Acme.Internal;\n\nvar helper = new SecretHelper();\n```");
        dir.Write("docs/Ambiguous.md", "---\nuid: Acme.Xml.Serialization.XmlConvert\n---\n# Ambiguous type collision\n\n```csharp\nusing System.Xml;\nusing Acme.Xml.Serialization;\n\nvar t = typeof(XmlConvert);\n```");
        var multiPath = dir.Write("docs/MultiFence.md", "---\nuid: Demo.MultiFence\n---\n# Multi-fence page\n\nFirst example:\n\n```csharp\nusing System;\nConsole.WriteLine(\"fence-one\");\n```\n\nSecond example:\n\n```csharp\nusing System;\nConsole.WriteLine(\"fence-two\");\n```");
        dir.Write("docs/Intrinsic.md", "---\nuid: Demo.IntrinsicOnly\n---\n# Intrinsic only\n\n```csharp\npublic interface IMarkerOnly { }\n```");

        var intrinsicHash = RunActionsTestSupport.Sha256Upper("public interface IMarkerOnly { }");
        var fenceTwoHash = RunActionsTestSupport.Sha256Upper("using System;\nConsole.WriteLine(\"fence-two\");");
        var settingsPath = dir.Write("run-actions.settings.json", new JsonObject
        {
            ["examples"] = new JsonArray(
                new JsonObject
                {
                    ["uid"] = "Demo.IntrinsicOnly",
                    ["exampleId"] = "Demo.IntrinsicOnly#1",
                    ["fenceOrdinal"] = 1,
                    ["sourceSha256"] = intrinsicHash,
                    ["intrinsicLimitation"] = "Marker interface with no observable runtime behavior.",
                },
                new JsonObject
                {
                    ["uid"] = "Demo.MultiFence",
                    ["exampleId"] = "Demo.MultiFence#2",
                    ["fenceOrdinal"] = 2,
                    ["sourceSha256"] = fenceTwoHash,
                    ["manifest"] = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "console", ["framework"] = "net10.0", ["dependsOn"] = new JsonArray() },
                }),
        }.ToJsonString());

        return (cleanPath, asyncExprPath, multiPath, settingsPath, fenceTwoHash);
    }
}

/// <summary>
/// Section C1: <c>--run-action-plan</c>, <c>--explain</c>, <c>--resolve-dependencies</c>, unvalidated apply refusal,
/// silent console rejection, and ambiguous multi-fence UID rejection.
/// </summary>
public sealed class RunActionsPlanningAndDependenciesTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task PlanExplainDependencyResolutionAndPreApplyGuards_ShouldPassAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var (cleanPath, _, _, _, _) = DeterministicWorkflowFixture.Populate(dir);
        var detRoot = dir.Path;

        var planRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--run-action-plan", "--json"], ct);
        Assert.Equal(0, planRes.ExitCode);
        var plan = DocfxEnvironment.ParseJsonOutput(planRes, "plan").AsObject();
        Assert.Equal(2, plan["schemaVersion"]!.GetValue<int>());
        var planById = plan["examples"]!.AsArray().ToDictionary(e => e!["exampleId"]!.GetValue<string>(), e => e!.AsObject(), StringComparer.Ordinal);
        Assert.Equal("wrapper-clean", planById["Demo.WrapperClean#1"]["category"]!.GetValue<string>());
        Assert.True(planById["Demo.WrapperClean#1"]["convertible"]!.GetValue<bool>());
        Assert.Contains("CleanExample", planById["Demo.WrapperClean#1"]["blockingConstruct"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("wrapper-members", planById["Demo.WrapperMembers#1"]["category"]!.GetValue<string>());
        Assert.True(planById["Demo.WrapperMembers#1"]["convertible"]!.GetValue<bool>());
        Assert.Contains("_msg", planById["Demo.WrapperMembers#1"]["blockingConstruct"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("host-parameterized", planById["Demo.HostParam#1"]["category"]!.GetValue<string>());
        Assert.False(planById["Demo.HostParam#1"]["convertible"]!.GetValue<bool>());
        Assert.Contains("ConfigureServices", planById["Demo.HostParam#1"]["blockingConstruct"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("no-entry", planById["Demo.NoEntry#1"]["category"]!.GetValue<string>());
        Assert.False(planById["Demo.NoEntry#1"]["convertible"]!.GetValue<bool>());
        Assert.Equal("host-blocking", planById["Demo.AppTagHelperOptions#1"]["category"]!.GetValue<string>());
        Assert.True(planById["Demo.AppTagHelperOptions#1"]["convertible"]!.GetValue<bool>());
        Assert.Equal("host", planById["Demo.AppTagHelperOptions#1"]["suggestedMode"]!.GetValue<string>());
        Assert.Equal("intrinsic", planById["Demo.IntrinsicOnly#1"]["category"]!.GetValue<string>());
        Assert.False(planById["Demo.IntrinsicOnly#1"]["convertible"]!.GetValue<bool>());
        Assert.True(planById.ContainsKey("Demo.MultiFence#1") && planById.ContainsKey("Demo.MultiFence#2"));

        var explainRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--explain", "Demo.HostParam"], ct);
        Assert.Equal(0, explainRes.ExitCode);
        Assert.Contains("host-parameterized", explainRes.StdOut, StringComparison.Ordinal);
        Assert.Contains("ConfigureServices", explainRes.StdOut, StringComparison.Ordinal);

        var splitRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--resolve-dependencies", "Acme.Net.Http.HttpManager"], ct);
        var splitDep = DocfxEnvironment.ParseJsonOutput(splitRes, "split dep").AsObject();
        var splitDeps = DocfxEnvironment.ToStringArray(splitDep["dependsOn"]);
        Assert.Equal(0, splitRes.ExitCode);
        Assert.True(splitDep["preflightPassed"]!.GetValue<bool>());
        Assert.Contains("Acme.Net@11.0.0", splitDeps);
        Assert.DoesNotContain("Acme.Net.Http@11.0.0", splitDeps);
        Assert.Contains("Shared.Telemetry@2.1.0", splitDeps);
        Assert.DoesNotContain("Shared.Telemetry@9.9.9", splitDeps);

        var unpubRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--resolve-dependencies", "Acme.Internal.SecretHelper"], ct);
        var unpubDep = DocfxEnvironment.ParseJsonOutput(unpubRes, "unpub dep").AsObject();
        Assert.Equal(1, unpubRes.ExitCode);
        Assert.False(unpubDep["preflightPassed"]!.GetValue<bool>());
        Assert.Contains(DocfxEnvironment.ToStringArray(unpubDep["errors"]), e => e.StartsWith("missing-package: SecretHelper -> Acme.Internal", StringComparison.Ordinal));

        var ambigRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--resolve-dependencies", "Acme.Xml.Serialization.XmlConvert"], ct);
        var ambigDep = DocfxEnvironment.ParseJsonOutput(ambigRes, "ambig dep").AsObject();
        Assert.Equal(1, ambigRes.ExitCode);
        Assert.False(ambigDep["preflightPassed"]!.GetValue<bool>());
        Assert.Contains(DocfxEnvironment.ToStringArray(ambigDep["errors"]), e => e.StartsWith("ambiguous-type: XmlConvert ->", StringComparison.Ordinal) && e.Contains("System.Xml.XmlConvert", StringComparison.Ordinal) && e.Contains("Acme.Xml.Serialization.XmlConvert", StringComparison.Ordinal));

        var refusedRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--apply-run-action", "Demo.WrapperClean"], ct);
        var refused = DocfxEnvironment.ParseJsonOutput(refusedRes, "refused apply").AsObject();
        Assert.Equal(1, refusedRes.ExitCode);
        Assert.False(refused["applied"]!.GetValue<bool>());
        Assert.Equal("validation-required", refused["reasonCode"]!.GetValue<string>());
        Assert.Equal(DeterministicWorkflowFixture.CleanWrapperMd, await File.ReadAllTextAsync(cleanPath, ct));

        var silentRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.SilentConsole"], ct);
        var silent = DocfxEnvironment.ParseJsonOutput(silentRes, "silent").AsObject();
        Assert.Equal(1, silentRes.ExitCode);
        Assert.False(silent["validated"]!.GetValue<bool>());
        Assert.Equal("empty-console-output", silent["reasonCode"]!.GetValue<string>());

        var ambigFenceRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.MultiFence"], ct);
        Assert.Equal(3, ambigFenceRes.ExitCode);
        Assert.Equal("ambiguous-multi-fence-uid", DocfxEnvironment.ParseJsonOutput(ambigFenceRes, "ambig fence")["reasonCode"]!.GetValue<string>());
    }
}

/// <summary>
/// Section C2: Host harness &amp; Web SDK validation/apply, <c>--summary-json</c>, and <c>BuildRunActions.ps1</c> parity.
/// </summary>
public sealed class RunActionsHostAndWebValidationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task HostHarnessAndWebConsoleValidation_ShouldApplyAndMaterializeWithExactParityAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var (_, _, _, settingsPath, _) = DeterministicWorkflowFixture.Populate(dir);
        var detRoot = dir.Path;

        var webValRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.WebConsole"], ct);
        var webVal = DocfxEnvironment.ParseJsonOutput(webValRes, "web val").AsObject();
        Assert.Equal(0, webValRes.ExitCode);
        Assert.True(webVal["validated"]!.GetValue<bool>());
        Assert.Equal("GET", webVal["stdout"]!.GetValue<string>().Trim());
        var webAppRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--apply-run-action", "Demo.WebConsole"], ct);
        Assert.Equal(0, webAppRes.ExitCode);
        Assert.True(DocfxEnvironment.ParseJsonOutput(webAppRes, "web apply")["applied"]!.GetValue<bool>());
        var webSaved = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath, ct))!["examples"]!.AsArray()
            .First(e => e!["uid"]?.GetValue<string>() == "Demo.WebConsole")!.AsObject();
        Assert.Equal("Microsoft.NET.Sdk.Web", webSaved["manifest"]!["sdk"]!.GetValue<string>());
        Assert.Contains("Microsoft.AspNetCore.App", DocfxEnvironment.ToStringArray(webSaved["manifest"]!["frameworkReferences"]));

        var hostValRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.AppTagHelperOptions"], ct);
        var hostVal = DocfxEnvironment.ParseJsonOutput(hostValRes, "host val").AsObject();
        Assert.Equal(0, hostValRes.ExitCode);
        Assert.True(hostVal["validated"]!.GetValue<bool>());
        Assert.Equal("host", hostVal["mode"]!.GetValue<string>());
        Assert.Contains("host-harness-ok", hostVal["stdout"]!.GetValue<string>(), StringComparison.Ordinal);
        var hostAppRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--apply-run-action", "Demo.AppTagHelperOptions"], ct);
        Assert.Equal(0, hostAppRes.ExitCode);
        Assert.True(DocfxEnvironment.ParseJsonOutput(hostAppRes, "host apply")["applied"]!.GetValue<bool>());

        var detGenRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--summary-json"], ct);
        var detGen = DocfxEnvironment.ParseJsonOutput(detGenRes, "det summary").AsObject();
        Assert.Equal(2, detGenRes.ExitCode);
        Assert.Equal(2, detGen["schemaVersion"]!.GetValue<int>());
        Assert.Equal(1, detGen["intrinsic"]!.GetValue<int>());
        Assert.True(detGen["unresolved"]!.GetValue<int>() >= 1);
        Assert.NotNull(detGen["skipped-by-category"]);

        var detExamples = RunActionsTestSupport.ToObjectArray(detGen["examples"]);
        var hostEntry = detExamples.Single(e => e["exampleId"]!.GetValue<string>() == "Demo.AppTagHelperOptions#1");
        Assert.Equal("host", hostEntry["strategy"]!.GetValue<string>());
        Assert.Equal("Paired", hostEntry["coverage"]!.GetValue<string>());
        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(dir.Combine("BuildRunActions.ps1"), detRoot, ct)).ExitCode);
        foreach (var t in new[] { "native", "docker" })
        {
            var hostScript = dir.Combine("run-actions", hostEntry["id"]!.GetValue<string>(), $"{t}.ps1");
            Assert.True(File.Exists(hostScript));
            Assert.Equal(hostEntry[$"{t}Sha256"]!.GetValue<string>(), RunActionsTestSupport.Sha256FileUpper(hostScript));
        }

        var webEntry = detExamples.Single(e => e["exampleId"]!.GetValue<string>() == "Demo.WebConsole#1");
        Assert.Equal("standalone", webEntry["strategy"]!.GetValue<string>());
        var webManifest = JsonNode.Parse(await DocfxEnvironment.ExtractCsrunWrapperManifestAsync(
            await File.ReadAllTextAsync(dir.Combine("run-actions", webEntry["id"]!.GetValue<string>(), "native.ps1"), ct), ct))!.AsObject();
        Assert.Equal("Microsoft.NET.Sdk.Web", webManifest["sdk"]!.GetValue<string>());
        Assert.Contains("Microsoft.AspNetCore.App", DocfxEnvironment.ToStringArray(webManifest["frameworkReferences"]));
    }
}

/// <summary>
/// Section C3a: Wrapper/multi-fence validation &amp; apply, and <c>--check-recipes</c> positive &amp; negative checks.
/// </summary>
public sealed partial class RunActionsWrapperApplyAndRecipeHealthTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"await\s+await")]
    private static partial Regex DoubleAwaitRegex();

    [Fact]
    public async Task WrapperValidationApplyAndRecipeHealth_ShouldPassAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var (cleanPath, asyncExprPath, multiPath, settingsPath, fenceTwoHash) = DeterministicWorkflowFixture.Populate(dir);
        var detRoot = dir.Path;

        var cleanValRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.WrapperClean"], ct);
        var cleanVal = DocfxEnvironment.ParseJsonOutput(cleanValRes, "clean val").AsObject();
        Assert.Equal(0, cleanValRes.ExitCode);
        Assert.True(cleanVal["validated"]!.GetValue<bool>() && cleanVal["converted"]!.GetValue<bool>());
        Assert.Contains("clean ok", cleanVal["stdout"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(cleanVal["recipeSha256"]?.GetValue<string>()));
        Assert.Equal(DeterministicWorkflowFixture.CleanWrapperMd, await File.ReadAllTextAsync(cleanPath, ct));

        var cleanAppRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--apply-run-action", "Demo.WrapperClean"], ct);
        var cleanApp = DocfxEnvironment.ParseJsonOutput(cleanAppRes, "clean apply").AsObject();
        Assert.Equal(0, cleanAppRes.ExitCode);
        Assert.True(cleanApp["applied"]!.GetValue<bool>() && cleanApp["fenceUpdated"]!.GetValue<bool>());
        Assert.Equal(cleanVal["recipeSha256"]!.GetValue<string>(), cleanApp["recipeSha256"]!.GetValue<string>());

        var asyncValRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.AsyncExprWrapper"], ct);
        var asyncVal = DocfxEnvironment.ParseJsonOutput(asyncValRes, "async val").AsObject();
        Assert.Equal(0, asyncValRes.ExitCode);
        Assert.True(asyncVal["validated"]!.GetValue<bool>() && asyncVal["converted"]!.GetValue<bool>());
        Assert.Equal("42", asyncVal["stdout"]!.GetValue<string>().Trim());
        var asyncAppRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--apply-run-action", "Demo.AsyncExprWrapper"], ct);
        Assert.Equal(0, asyncAppRes.ExitCode);
        Assert.True(DocfxEnvironment.ParseJsonOutput(asyncAppRes, "async apply")["applied"]!.GetValue<bool>());
        Assert.DoesNotMatch(DoubleAwaitRegex(), await File.ReadAllTextAsync(asyncExprPath, ct));

        var memValRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.WrapperMembers"], ct);
        var memVal = DocfxEnvironment.ParseJsonOutput(memValRes, "mem val").AsObject();
        Assert.Equal(0, memValRes.ExitCode);
        Assert.True(memVal["validated"]!.GetValue<bool>());
        Assert.Contains("members-ok", memVal["stdout"]!.GetValue<string>(), StringComparison.Ordinal);
        var memAppRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--apply-run-action", "Demo.WrapperMembers"], ct);
        Assert.Equal(0, memAppRes.ExitCode);
        Assert.True(DocfxEnvironment.ParseJsonOutput(memAppRes, "mem apply")["applied"]!.GetValue<bool>());

        var mf1ValRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--validate-run-action", "Demo.MultiFence#1"], ct);
        Assert.Equal(0, mf1ValRes.ExitCode);
        Assert.True(DocfxEnvironment.ParseJsonOutput(mf1ValRes, "mf1 val")["validated"]!.GetValue<bool>());
        var mf1AppRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--apply-run-action", "Demo.MultiFence#1"], ct);
        Assert.Equal(0, mf1AppRes.ExitCode);
        Assert.True(DocfxEnvironment.ParseJsonOutput(mf1AppRes, "mf1 apply")["applied"]!.GetValue<bool>());
        var settingsAfterMf1 = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath, ct))!["examples"]!.AsArray();
        Assert.Contains(settingsAfterMf1, e => e!["uid"]?.GetValue<string>() == "Demo.MultiFence" && e["sourceSha256"]?.GetValue<string>() == fenceTwoHash);

        var cleanCheckRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--check-recipes", "--json"], ct);
        var cleanCheck = DocfxEnvironment.ParseJsonOutput(cleanCheckRes, "clean check").AsObject();
        Assert.Equal(0, cleanCheckRes.ExitCode);
        Assert.Empty(cleanCheck["issues"]!.AsArray());
        Assert.Equal("LF", cleanCheck["normalization"]!["lineEndings"]!.GetValue<string>());

        var genBeforeMutate = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--summary-json"], ct);
        Assert.Equal(2, genBeforeMutate.ExitCode);

        var savedSettings = await File.ReadAllTextAsync(settingsPath, ct);
        var savedMulti = await File.ReadAllTextAsync(multiPath, ct);
        var savedClean = await File.ReadAllTextAsync(cleanPath, ct);
        try
        {
            await File.WriteAllTextAsync(multiPath, savedMulti.Replace("fence-one", "__TMP__", StringComparison.Ordinal).Replace("fence-two", "fence-one", StringComparison.Ordinal).Replace("__TMP__", "fence-two", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var movedRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--check-recipes", "--json"], ct);
            Assert.Equal(1, movedRes.ExitCode);
            Assert.Contains(RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(movedRes, "moved")["issues"]), i => i["kind"]!.GetValue<string>() == "moved");
            await File.WriteAllTextAsync(multiPath, savedMulti, new UTF8Encoding(false), ct);

            await File.WriteAllTextAsync(cleanPath, savedClean.Replace("Console.WriteLine(\"clean ok\");", "Console.WriteLine(\"clean ok\");   ", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var wsRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--check-recipes", "--json"], ct);
            Assert.Equal(1, wsRes.ExitCode);
            var wsIssue = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(wsRes, "ws")["issues"]).First(i => i["kind"]!.GetValue<string>() == "orphaned" && i["uid"]!.GetValue<string>() == "Demo.WrapperClean");
            Assert.Equal("whitespace-only", wsIssue["diffKind"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(wsIssue["currentSourceSha256"]?.GetValue<string>()));
            Assert.Equal("update-source-sha256", wsIssue["suggestedUpdate"]!["action"]!.GetValue<string>());

            await File.WriteAllTextAsync(cleanPath, savedClean.Replace("clean ok", "cleanok", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var litWsRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--check-recipes", "--json"], ct);
            Assert.Equal(1, litWsRes.ExitCode);
            var litWsIssue = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(litWsRes, "litws")["issues"]).First(i => i["kind"]!.GetValue<string>() == "orphaned" && i["uid"]!.GetValue<string>() == "Demo.WrapperClean");
            Assert.Equal("semantic", litWsIssue["diffKind"]!.GetValue<string>());
            Assert.Equal("re-validate-and-apply", litWsIssue["suggestedUpdate"]!["action"]!.GetValue<string>());

            await File.WriteAllTextAsync(cleanPath, savedClean.Replace("clean ok", "changed-semantics", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var semRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--check-recipes", "--json"], ct);
            Assert.Equal(1, semRes.ExitCode);
            var semIssue = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(semRes, "sem")["issues"]).First(i => i["kind"]!.GetValue<string>() == "orphaned" && i["uid"]!.GetValue<string>() == "Demo.WrapperClean");
            Assert.Equal("semantic", semIssue["diffKind"]!.GetValue<string>());
            Assert.Equal("re-validate-and-apply", semIssue["suggestedUpdate"]!["action"]!.GetValue<string>());
            await File.WriteAllTextAsync(cleanPath, savedClean, new UTF8Encoding(false), ct);

            var dupDoc = JsonNode.Parse(savedSettings)!.AsObject();
            var dupExamples = dupDoc["examples"]!.AsArray();
            dupExamples.Add(dupExamples.First(e => e!["uid"]?.GetValue<string>() == "Demo.WrapperClean")!.DeepClone());
            await File.WriteAllTextAsync(settingsPath, dupDoc.ToJsonString(), new UTF8Encoding(false), ct);
            var dupRes = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--check-recipes", "--json"], ct);
            Assert.Equal(1, dupRes.ExitCode);
            Assert.Contains(RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(dupRes, "dup")["issues"]), i => i["kind"]!.GetValue<string>() == "duplicate-uid");
        }
        finally
        {
            await File.WriteAllTextAsync(settingsPath, savedSettings, new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(multiPath, savedMulti, new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(cleanPath, savedClean, new UTF8Encoding(false), ct);
        }
    }
}

/// <summary>
/// Section C3b: GitHub 403 atomic preservation, and <c>--verify</c>/<c>--verify-changed</c>/engine-hash invalidation/
/// runtime-failure atomic preservation/<c>--verify --id</c> lifecycle (runs in parallel with wrapper validation).
/// </summary>
public sealed class RunActionsVerifyAndPreservationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task VerifyChangedEngineInvalidationAndAtomicManifestPreservation_ShouldPassAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var detRoot = dir.Path;

        dir.Write("docfx.json", """
            {
              "build": {
                "content": [{ "files": ["docs/*.md"] }],
                "template": ["default", "modern"],
                "dest": "_site"
              }
            }
            """);

        var cleanPath = dir.Write("docs/WrapperClean.md", "---\nuid: Demo.WrapperClean\n---\n# Clean\n\n```csharp\nusing System;\nConsole.WriteLine(\"clean ok\");\n```");
        dir.Write("docs/WrapperMembers.md", "---\nuid: Demo.WrapperMembers\n---\n# Members\n\n```csharp\nusing System;\nConsole.WriteLine(\"members-ok\");\n```");
        dir.Write("docs/AsyncExprWrapper.md", "---\nuid: Demo.AsyncExprWrapper\n---\n# Async\n\n```csharp\nusing System;\nConsole.WriteLine(42);\n```");
        dir.Write("docs/MultiFence.md", "---\nuid: Demo.MultiFence\n---\n# Multi\n\n```csharp\nusing System;\nConsole.WriteLine(\"fence-one\");\n```\n\n```csharp\nusing System;\nConsole.WriteLine(\"fence-two\");\n```");

        _ = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, ["--summary-json"], ct);

        // GitHub 403 preserves previous manifest and pages atomically
        var manifestPath = dir.Combine("run-actions.manifest.json");
        var manifestBefore403 = await File.ReadAllTextAsync(manifestPath, ct);
        var pageBefore403 = await File.ReadAllTextAsync(cleanPath, ct);
        var emptyCache403 = dir.Combine("empty-cache-403");
        await using (var server403 = MockCsrunHttpServer.Start(403))
        {
            var res403 = await DocfxEnvironment.RunGenerateRunActionsAsync(
                detRoot, ["--verify", "Native", "--summary-json"], ct,
                environment: new Dictionary<string, string>
                {
                    ["CSRUN_CACHE_DIR"] = emptyCache403,
                    ["CSRUN_RELEASE_API_URL"] = server403.Url,
                });
            var fail403 = DocfxEnvironment.ParseJsonOutput(res403, "403").AsObject();
            Assert.Equal(1, res403.ExitCode);
            Assert.Equal("github-403-no-cached-engine", fail403["failureReason"]!.GetValue<string>());
            Assert.True(fail403["manifestPreserved"]!.GetValue<bool>());
        }
        Assert.Equal(manifestBefore403, await File.ReadAllTextAsync(manifestPath, ct));
        Assert.Equal(pageBefore403, await File.ReadAllTextAsync(cleanPath, ct));

        const string mockEngineContent = "param([string]$ManifestJson)\n[Console]::Write($ManifestJson)";
        var detEngine = dir.Write("det-csrun.ps1", mockEngineContent);
        var detEngineB = dir.Write("det-csrun-b.ps1", mockEngineContent + "\n# engine-b");

        async Task<(CliRunResult Result, int CallCount)> RunWithMockPwshAsync(string[] args, bool failFirst = false)
        {
            var calls = 0;
            int MockRunner(RunActionScriptExecution execution, CancellationToken _) =>
                Interlocked.Increment(ref calls) == 1 && failFirst ? 1 : 0;
            var res = await DocfxEnvironment.RunGenerateRunActionsAsync(detRoot, args, ct, scriptRunner: MockRunner);
            return (res, Volatile.Read(ref calls));
        }

        var (vAllRes, vAllCount) = await RunWithMockPwshAsync(["--verify", "Native", "--engine-path", detEngine, "--summary-json"]);
        var vAll = DocfxEnvironment.ParseJsonOutput(vAllRes, "vAll").AsObject();
        Assert.True(vAllCount >= 5 && vAll["verified"]!.GetValue<int>() >= 5);

        var (vChangedRes, vChangedCount) = await RunWithMockPwshAsync(["--verify-changed", "--engine-path", detEngine, "--summary-json"]);
        var vChanged = DocfxEnvironment.ParseJsonOutput(vChangedRes, "vChanged").AsObject();
        Assert.Equal(0, vChangedCount);
        Assert.True(vChanged["verification"]!["reused"]!.GetValue<int>() >= 5);
        Assert.Equal("changed", vChanged["verifyScope"]!.GetValue<string>());

        var (_, vChangedEngineBCount) = await RunWithMockPwshAsync(["--verify-changed", "--engine-path", detEngineB, "--summary-json"]);
        Assert.True(vChangedEngineBCount >= 4);

        var manifestBeforeRuntimeFail = await File.ReadAllTextAsync(manifestPath, ct);
        var pageBeforeRuntimeFail = await File.ReadAllTextAsync(cleanPath, ct);
        try
        {
            await File.WriteAllTextAsync(cleanPath, pageBeforeRuntimeFail.Replace("Console.WriteLine(\"clean ok\");", "Console.WriteLine(\"failing-update\");", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var (vRuntimeRes, _) = await RunWithMockPwshAsync(["--verify", "Native", "--engine-path", detEngineB, "--summary-json"], failFirst: true);
            var vRuntime = DocfxEnvironment.ParseJsonOutput(vRuntimeRes, "runtime fail").AsObject();
            Assert.Equal(1, vRuntimeRes.ExitCode);
            Assert.True(vRuntime["manifestPreserved"]!.GetValue<bool>());
            Assert.Equal(manifestBeforeRuntimeFail, await File.ReadAllTextAsync(manifestPath, ct));
        }
        finally
        {
            await File.WriteAllTextAsync(cleanPath, pageBeforeRuntimeFail, new UTF8Encoding(false), ct);
        }

        var (vSingleRes, vSingleCount) = await RunWithMockPwshAsync(["--verify", "--id", "Demo.WrapperMembers#1", "--engine-path", detEngineB, "--summary-json"]);
        var vSingle = DocfxEnvironment.ParseJsonOutput(vSingleRes, "vSingle").AsObject();
        Assert.Equal(1, vSingleCount);
        Assert.Equal("id", vSingle["verifyScope"]!.GetValue<string>());
        Assert.True(JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, ct))!["examples"]!.AsArray().Count >= 5);

        var (vMissingRes, _) = await RunWithMockPwshAsync(["--verify", "--id", "Does.Not.Exist", "--engine-path", detEngineB, "--summary-json"]);
        Assert.Equal(3, vMissingRes.ExitCode);
    }

    [Fact]
    public async Task HardGenerationFailureWithoutVerification_ShouldPreserveEveryDeliverableAndLeaveStaleCleanupToASuccessfulRunAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var root = dir.Path;
        dir.Write("docfx.json", """
            {
              "build": {
                "content": [{ "files": ["docs/*.md"] }],
                "template": ["default", "modern"],
                "dest": "_site"
              }
            }
            """);
        dir.Write("docs/Clean.md", "---\nuid: Demo.Clean\n---\n# Clean\n\n```csharp\nusing System;\nConsole.WriteLine(\"clean ok\");\n```");
        var multiPath = dir.Write("docs/Multi.md", "---\nuid: Demo.Multi\n---\n# Multi\n\n```csharp\nusing System;\nConsole.WriteLine(\"fence-one\");\n```\n\n```csharp\nusing System;\nConsole.WriteLine(\"fence-two\");\n```");
        var settingsPath = dir.Combine("run-actions.settings.json");
        var manifestPath = dir.Combine("run-actions.manifest.json");

        static JsonObject Summary(CliRunResult result, string label) => DocfxEnvironment.ParseJsonOutput(result, label).AsObject();
        static JsonObject Example(JsonObject summary, string exampleId) =>
            summary["examples"]!.AsArray().Single(e => e!["exampleId"]!.GetValue<string>() == exampleId)!.AsObject();
        static string[] ManifestExampleIds(string manifestText) =>
            JsonNode.Parse(manifestText)!["examples"]!.AsArray().Select(e => e!["exampleId"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        Dictionary<string, string> Snapshot() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(path, settingsPath, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), path => RunActionsTestSupport.Sha256FileUpper(path), StringComparer.Ordinal);

        var firstRes = await DocfxEnvironment.RunGenerateRunActionsAsync(root, ["--summary-json"], ct);
        var first = Summary(firstRes, "first");
        Assert.Equal(0, firstRes.ExitCode);
        Assert.Equal(["Demo.Clean#1", "Demo.Multi#1", "Demo.Multi#2"], ManifestExampleIds(await File.ReadAllTextAsync(manifestPath, ct)));
        var clean = Example(first, "Demo.Clean#1");
        var fenceTwoId = Example(first, "Demo.Multi#2")["id"]!.GetValue<string>();
        Assert.Contains(fenceTwoId, await File.ReadAllTextAsync(multiPath, ct), StringComparison.Ordinal);

        // Make the second fence stale and give the clean example an invalid recipe: a hard generation failure without --verify.
        var multiText = await File.ReadAllTextAsync(multiPath, ct);
        var fenceTwoStart = multiText.IndexOf("```csharp\nusing System;\nConsole.WriteLine(\"fence-two\");", StringComparison.Ordinal);
        Assert.True(fenceTwoStart > 0);
        await File.WriteAllTextAsync(multiPath, multiText.Remove(fenceTwoStart, multiText.IndexOf("```", fenceTwoStart + 3, StringComparison.Ordinal) + 3 - fenceTwoStart), new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(settingsPath, new JsonObject
        {
            ["examples"] = new JsonArray(new JsonObject
            {
                ["uid"] = "Demo.Clean",
                ["sourceSha256"] = clean["sourceSha256"]!.GetValue<string>(),
                ["harness"] = new JsonObject { ["members"] = "public sealed class HiddenTest { }" },
            }),
        }.ToJsonString(), new UTF8Encoding(false), ct);
        var before = Snapshot();

        var failedRes = await DocfxEnvironment.RunGenerateRunActionsAsync(root, ["--summary-json"], ct);
        var failed = Summary(failedRes, "hard failure");
        Assert.Equal(1, failedRes.ExitCode);
        Assert.Equal("generate", failed["mode"]!.GetValue<string>());
        Assert.Equal(1, failed["failed"]!.GetValue<int>());
        Assert.True(failed["manifestPreserved"]!.GetValue<bool>());
        Assert.Equal("failed", Example(failed, "Demo.Clean#1")["status"]!.GetValue<string>());
        Assert.Equal(before, Snapshot());

        // A run without a hard failure still prunes the stale entry and its association.
        File.Delete(settingsPath);
        var repairedRes = await DocfxEnvironment.RunGenerateRunActionsAsync(root, ["--summary-json"], ct);
        var repaired = Summary(repairedRes, "repaired");
        Assert.Equal(0, repairedRes.ExitCode);
        Assert.False(repaired["manifestPreserved"]!.GetValue<bool>());
        Assert.Equal(["Demo.Clean#1", "Demo.Multi#1"], ManifestExampleIds(await File.ReadAllTextAsync(manifestPath, ct)));
        Assert.DoesNotContain(fenceTwoId, await File.ReadAllTextAsync(multiPath, ct), StringComparison.Ordinal);
    }
}

/// <summary>
/// Section D of run-actions delivery: host harness build deadline &amp; process-tree teardown,
/// empty <c>probePath</c> truncated/full <c>startupDelayMs</c> behavior, and <c>BuildRunActions.ps1</c> parity.
/// </summary>
public sealed class RunActionsHostHarnessTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task HostHarness_ShouldEnforceBuildDeadlineStartupDelayAndBuildRunActionsParityAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var work = new TempDirectory();
        string WritePair(string name, RunActionScriptPair pair) =>
            work.Write(name + ".native.ps1", pair.Native).Replace("'", "''", StringComparison.Ordinal);
        string WritePairDocker(string name, RunActionScriptPair pair) =>
            work.Write(name + ".docker.ps1", pair.Docker).Replace("'", "''", StringComparison.Ordinal);
        var stalled = DocfxRunActionScriptPairs.HostPair("Console.WriteLine(\"never\");", "net10.0", "Microsoft.NET.Sdk.Web", timeoutSeconds: 3);
        var truncated = DocfxRunActionScriptPairs.HostPair("Console.WriteLine(\"worker\");", "net10.0", "Microsoft.NET.Sdk.Worker", probePath: "", timeoutSeconds: 3, startupDelayMs: 10000);
        var fullDelay = DocfxRunActionScriptPairs.HostPair("Console.WriteLine(\"worker\");", "net10.0", "Microsoft.NET.Sdk.Worker", probePath: "", timeoutSeconds: 5, startupDelayMs: 200);
        // The host exits at once, so this window costs nothing; it only has to outlast a slow process start.
        var earlyExit = DocfxRunActionScriptPairs.HostPair("Console.WriteLine(\"worker\");", "net10.0", "Microsoft.NET.Sdk.Worker", probePath: "", timeoutSeconds: 30, startupDelayMs: 20000);
        var stalledNative = WritePair("stalled", stalled);
        var truncatedNative = WritePair("truncated", truncated);
        var truncatedDocker = WritePairDocker("truncated", truncated);
        var fullDelayNative = WritePair("full-delay", fullDelay);
        var earlyExitNative = WritePair("early-exit", earlyExit);
        var buildRunActionsAsset = Path.Combine(RepositoryPaths.DocfxAssets, "BuildRunActions.ps1").Replace("'", "''", StringComparison.Ordinal);
        var escapedWork = work.Path.Replace("'", "''", StringComparison.Ordinal);
        var escapedPwsh = DocfxEnvironment.PwshPath.Replace("'", "''", StringComparison.Ordinal);
        var escapedFakeProcess = FakeProcess.Executable.Replace("'", "''", StringComparison.Ordinal);

        var driver = $$"""
            $ErrorActionPreference = 'Stop'
            function Read-Pair([string]$native, [string]$docker) {
                [pscustomobject]@{ Native = [IO.File]::ReadAllText($native); Docker = if ($docker) { [IO.File]::ReadAllText($docker) } else { $null } }
            }
            $work = '{{escapedWork}}'
            $pwshExe = '{{escapedPwsh}}'
            $escapedPwsh = $pwshExe.Replace("'", "''")
            $fakeExe = '{{escapedFakeProcess}}'
            $escapedFake = $fakeExe.Replace("'", "''")

            # 9. Stalled host build deadline & child process-tree teardown
            $stalledPair = Read-Pair '{{stalledNative}}' ''
            $childPidFile = Join-Path $work 'stalled-child.pid'
            $buildArgsPattern = "foreach (`$a in @('build', `$csprojPath, '-c', 'Release', '--nologo', '-v', 'quiet', '--disable-build-servers')) { `$buildStartInfo.ArgumentList.Add(`$a) }"
            if (-not $stalledPair.Native.Contains($buildArgsPattern)) { throw 'Host runner script no longer launches dotnet build via bounded ProcessStartInfo.' }
            $escapedPidFile = $childPidFile.Replace("'", "''")
            $stallCmd = "`$c = Start-Process -FilePath '$escapedFake' -ArgumentList @('--sleep','30000') -PassThru; [IO.File]::WriteAllText('$escapedPidFile', [string]`$c.Id); Start-Sleep -Seconds 30"
            $escapedStallCmd = $stallCmd.Replace("'", "''")
            $stalledScript = $stalledPair.Native.Replace(
                $buildArgsPattern,
                "`$buildStartInfo.FileName = '$escapedPwsh'; foreach (`$a in @('-NoProfile', '-NonInteractive', '-Command', '$escapedStallCmd')) { `$buildStartInfo.ArgumentList.Add(`$a) }"
            )
            $stalledScriptPath = Join-Path $work 'stalled-host.ps1'
            [IO.File]::WriteAllText($stalledScriptPath, $stalledScript, [Text.UTF8Encoding]::new($false))
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $stalledOut = & $pwshExe -NoProfile -NonInteractive -File $stalledScriptPath 2>&1 | Out-String
            $stalledExit = $LASTEXITCODE
            $sw.Stop()
            if ($stalledExit -eq 0 -or $stalledOut -notlike '*Host sample build timed out after 3s*' -or $sw.Elapsed.TotalSeconds -ge 15) {
                throw "Stalled host build was not bounded by timeoutSeconds (exit=$stalledExit, elapsed=$([Math]::Round($sw.Elapsed.TotalSeconds,2))s): $stalledOut"
            }
            if (Test-Path -LiteralPath $childPidFile) {
                $childPid = [int]([IO.File]::ReadAllText($childPidFile).Trim())
                Start-Sleep -Milliseconds 300
                $stillRunning = Get-Process -Id $childPid -ErrorAction SilentlyContinue
                if ($stillRunning) {
                    try { Stop-Process -Id $childPid -Force -ErrorAction SilentlyContinue } catch {}
                    throw "Timed-out host build did not kill its child process tree (PID $childPid survived)."
                }
            }

            # 10. Empty probePath truncated & full startupDelayMs + BuildRunActions.ps1 parity
            $runArgsPattern = "foreach (`$a in @('run','--no-build','-c','Release','--project',`$csprojPath)) { `$startInfo.ArgumentList.Add(`$a) }"
            $truncatedDelayPair = Read-Pair '{{truncatedNative}}' '{{truncatedDocker}}'
            if (-not $truncatedDelayPair.Native.Contains($runArgsPattern)) { throw 'Host runner script no longer launches dotnet run via ProcessStartInfo.' }
            $truncatedDelayScript = $truncatedDelayPair.Native.Replace(
                $buildArgsPattern,
                "`$buildStartInfo.FileName = '$escapedFake'; foreach (`$a in @('--sleep', '500')) { `$buildStartInfo.ArgumentList.Add(`$a) }"
            ).Replace(
                $runArgsPattern,
                "`$startInfo.FileName = '$escapedFake'; foreach (`$a in @('--sleep', '30000')) { `$startInfo.ArgumentList.Add(`$a) }"
            )
            $truncatedDelayScriptPath = Join-Path $work 'truncated-delay-host.ps1'
            [IO.File]::WriteAllText($truncatedDelayScriptPath, $truncatedDelayScript, [Text.UTF8Encoding]::new($false))
            $swDelay = [Diagnostics.Stopwatch]::StartNew()
            $truncatedDelayOut = & $pwshExe -NoProfile -NonInteractive -File $truncatedDelayScriptPath 2>&1 | Out-String
            $truncatedDelayExit = $LASTEXITCODE
            $swDelay.Stop()
            if ($truncatedDelayExit -eq 0 -or $truncatedDelayOut -notlike '*Host startup observation (10000ms) timed out after 3s*' -or $truncatedDelayOut -like '*Host started cleanly*' -or $swDelay.Elapsed.TotalSeconds -ge 15) {
                throw "Truncated startupDelayMs did not fail with timeout (exit=$truncatedDelayExit): $truncatedDelayOut"
            }

            $fullDelayPair = Read-Pair '{{fullDelayNative}}' ''
            $fullDelayScript = $fullDelayPair.Native.Replace(
                $buildArgsPattern,
                "`$buildStartInfo.FileName = '$escapedFake'; foreach (`$a in @('--exit', '0')) { `$buildStartInfo.ArgumentList.Add(`$a) }"
            ).Replace(
                $runArgsPattern,
                "`$startInfo.FileName = '$escapedFake'; foreach (`$a in @('--sleep', '30000')) { `$startInfo.ArgumentList.Add(`$a) }"
            )
            $fullDelayScriptPath = Join-Path $work 'full-delay-host.ps1'
            [IO.File]::WriteAllText($fullDelayScriptPath, $fullDelayScript, [Text.UTF8Encoding]::new($false))
            $fullDelayOut = & $pwshExe -NoProfile -NonInteractive -File $fullDelayScriptPath 2>&1 | Out-String
            $fullDelayExit = $LASTEXITCODE
            if ($fullDelayExit -ne 0 -or $fullDelayOut -notlike '*Host started cleanly and ran for 200ms.*') {
                throw "Full startupDelayMs did not succeed cleanly (exit=$fullDelayExit): $fullDelayOut"
            }

            # A blocking host that exits with code 0 inside the window did not run for it.
            $earlyExitPair = Read-Pair '{{earlyExitNative}}' ''
            $earlyExitScript = $earlyExitPair.Native.Replace(
                $buildArgsPattern,
                "`$buildStartInfo.FileName = '$escapedFake'; foreach (`$a in @('--exit', '0')) { `$buildStartInfo.ArgumentList.Add(`$a) }"
            ).Replace(
                $runArgsPattern,
                "`$startInfo.FileName = '$escapedFake'; foreach (`$a in @('--exit', '0')) { `$startInfo.ArgumentList.Add(`$a) }"
            )
            $earlyExitScriptPath = Join-Path $work 'early-exit-host.ps1'
            [IO.File]::WriteAllText($earlyExitScriptPath, $earlyExitScript, [Text.UTF8Encoding]::new($false))
            $earlyExitOut = & $pwshExe -NoProfile -NonInteractive -File $earlyExitScriptPath 2>&1 | Out-String
            $earlyExitCode = $LASTEXITCODE
            if ($earlyExitCode -eq 0 -or $earlyExitOut -notlike '*Host exited with code 0 before the 20000ms startup observation ended*' -or $earlyExitOut -like '*Host started cleanly*') {
                throw "A host that exited early was reported as started (exit=$earlyExitCode): $earlyExitOut"
            }

            $emptyProbeDir = Join-Path $work 'empty-probe-parity'
            $null = [IO.Directory]::CreateDirectory($emptyProbeDir)
            $emptyProbeManifest = [ordered]@{
                schemaVersion = 1
                examples = @([ordered]@{
                    id = 'abcdef0123456789abcdef01'
                    strategy = 'host'
                    source = 'Console.WriteLine("worker");'
                    image = 'codebeltnet/csrun:10'
                    transports = @('native', 'docker')
                    hostHarness = [ordered]@{
                        sdk = 'Microsoft.NET.Sdk.Worker'
                        framework = 'net10.0'
                        probePath = ''
                        timeoutSeconds = 3
                        startupDelayMs = 10000
                    }
                })
            }
            $emptyProbeManifestPath = Join-Path $emptyProbeDir 'run-actions.manifest.json'
            $emptyProbeOutRoot = Join-Path $emptyProbeDir 'run-actions'
            [IO.File]::WriteAllText($emptyProbeManifestPath, ($emptyProbeManifest | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
            $global:LASTEXITCODE = 0
            & '{{buildRunActionsAsset}}' -ManifestPath $emptyProbeManifestPath -OutputRoot $emptyProbeOutRoot | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'BuildRunActions.ps1 failed for empty-probePath host parity check.' }
            foreach ($t in @('native', 'docker')) {
                $expectedProp = if ($t -eq 'native') { 'Native' } else { 'Docker' }
                $expectedNorm = $truncatedDelayPair.$expectedProp.Replace("`r`n", "`n").TrimEnd("`n", "`r")
                $actualNorm = ([IO.File]::ReadAllText((Join-Path $emptyProbeOutRoot "abcdef0123456789abcdef01/$t.ps1"))).Replace("`r`n", "`n").TrimEnd("`n", "`r")
                if ($actualNorm -cne $expectedNorm) {
                    throw "BuildRunActions.ps1 drifted from DocfxRunActionScriptPairs for empty-probePath host $t transport."
                }
            }
            Write-Output 'HOST_HARNESS_OK'
            exit 0
            """;

        var driverPath = work.Write("host-harness-driver.ps1", driver);
        await DocfxInProcess.HeavyBuildGate.WaitAsync(ct);
        CliRunResult res;
        try
        {
            res = await BuiltDocfxApp.RunAsync(DocfxEnvironment.PwshPath, ["-NoProfile", "-NonInteractive", "-File", driverPath], work.Path, ct, TimeSpan.FromMinutes(2));
        }
        finally
        {
            DocfxInProcess.HeavyBuildGate.Release();
        }
        Assert.True(res.ExitCode == 0, $"Host harness checks failed (exit={res.ExitCode}): {res.StdOut}{res.StdErr}");
        Assert.Contains("HOST_HARNESS_OK", res.StdOut, StringComparison.Ordinal);
    }
}

/// <summary>
/// Section E of run-actions delivery: bounded parallel verification, append-only stderr progress and heartbeat,
/// <c>--no-heartbeat</c>, <c>--quiet</c>, <c>--verify-changed</c> reuse, generate-only reporting,
/// atomic manifest preservation on parallel partial failure, and invalid <c>--max-parallel 0</c>.
/// </summary>
public sealed partial class RunActionsParallelVerificationTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"^\[PROGRESS\] run-actions generate-verify-native \| \[\d+/4\] Verifying Para\.(One|Two|Three|Four)#1 \(Native\) -> Verified \(\d+\.\ds\) \| elapsed: ")]
    private static partial Regex ParallelProgressLineRegex();

    [GeneratedRegex(@"\[1/1\] Verifying Para\.One#1 \(Native\) -> Verified")]
    private static partial Regex SingleVerifiedLineRegex();

    [Fact]
    public async Task ParallelVerification_ShouldOverlapWorkersEmitProgressRespectQuietAndPreserveManifestOnFailureAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var paraRoot = dir.Combine("parallel-verify");
        Directory.CreateDirectory(Path.Combine(paraRoot, "docs"));
        await File.WriteAllTextAsync(Path.Combine(paraRoot, "docfx.json"), """
            {
              "build": {
                "content": [{ "files": ["docs/*.md"] }],
                "template": ["default", "modern"],
                "dest": "_site"
              }
            }
            """, new UTF8Encoding(false), ct);
        foreach (var label in new[] { "One", "Two", "Three", "Four" })
        {
            await File.WriteAllTextAsync(Path.Combine(paraRoot, "docs", $"{label}.md"),
                $"---\nuid: Para.{label}\n---\n# Parallel {label}\n\n```csharp\nSystem.Console.WriteLine(\"para-{label}\");\n```\n",
                new UTF8Encoding(false), ct);
        }

        var traceDir = dir.Combine("parallel-trace");
        Directory.CreateDirectory(traceDir);
        var paraEngine = dir.Write("parallel-csrun.ps1", $$"""
            param([string]$ManifestJson)
            $startTicks = [DateTimeOffset]::UtcNow.UtcTicks
            Start-Sleep -Milliseconds 400
            $endTicks = [DateTimeOffset]::UtcNow.UtcTicks
            $traceFile = Join-Path '{{traceDir.Replace("'", "''", StringComparison.Ordinal)}}' ([guid]::NewGuid().ToString('N') + '.txt')
            [IO.File]::WriteAllText($traceFile, "$startTicks|$endTicks", [Text.UTF8Encoding]::new($false))
            [Console]::Write('ok')
            """);

        var paraRun = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--verify", "Native", "--max-parallel", "4", "--engine-path", paraEngine, "--summary-json"], ct);
        Assert.True(paraRun.ExitCode == 0, $"Parallel verify failed: {paraRun.StdOut}{paraRun.StdErr}");
        var paraSummary = DocfxEnvironment.ParseJsonOutput(paraRun, "para summary").AsObject();
        Assert.Equal(2, paraSummary["schemaVersion"]!.GetValue<int>());
        Assert.Equal(4, paraSummary["verified"]!.GetValue<int>());
        Assert.Equal(4, paraSummary["verification"]!["executed"]!.GetValue<int>());
        Assert.Equal(4, paraSummary["verification"]!["maxParallel"]!.GetValue<int>());

        var errLines = paraRun.StdErr.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(4, errLines.Count(l => ParallelProgressLineRegex().IsMatch(l)));

        var intervals = Directory.GetFiles(traceDir, "*.txt")
            .Select(f =>
            {
                var parts = File.ReadAllText(f).Trim().Split('|');
                return (Start: long.Parse(parts[0], CultureInfo.InvariantCulture), End: long.Parse(parts[1], CultureInfo.InvariantCulture));
            })
            .ToArray();
        Assert.Equal(4, intervals.Length);
        var overlap = false;
        for (var a = 0; a < intervals.Length && !overlap; a++)
        {
            for (var b = a + 1; b < intervals.Length; b++)
            {
                if (intervals[a].Start < intervals[b].End && intervals[b].Start < intervals[a].End)
                {
                    overlap = true;
                    break;
                }
            }
        }
        Assert.True(overlap, "Parallel verification did not execute workers concurrently.");

        var manifestPath = Path.Combine(paraRoot, "run-actions.manifest.json");
        var paraManifestAfterGood = await File.ReadAllTextAsync(manifestPath, ct);
        Assert.Equal(4, JsonNode.Parse(paraManifestAfterGood)!["examples"]!.AsArray().Count);

        // --verify-changed reuses all 4
        var changedRun = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--verify-changed", "--max-parallel", "4", "--engine-path", paraEngine, "--summary-json"], ct);
        Assert.Equal(0, changedRun.ExitCode);
        var changedSummary = DocfxEnvironment.ParseJsonOutput(changedRun, "para changed").AsObject();
        Assert.Equal(0, changedSummary["verification"]!["executed"]!.GetValue<int>());
        Assert.Equal(4, changedSummary["verification"]!["reused"]!.GetValue<int>());
        Assert.Equal(4, changedSummary["verification"]!["reusedNativeVerified"]!.GetValue<int>());
        Assert.Equal(0, changedSummary["verification"]!["freshNativeVerified"]!.GetValue<int>());
        Assert.DoesNotContain("Verifying Para.", changedRun.StdErr, StringComparison.Ordinal);

        // Generate-only reports cachedVerified without claiming fresh verification
        var genOnlyRun = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--summary-json"], ct);
        Assert.Equal(0, genOnlyRun.ExitCode);
        var genOnly = DocfxEnvironment.ParseJsonOutput(genOnlyRun, "para gen-only").AsObject();
        Assert.Equal("none", genOnly["verifyScope"]!.GetValue<string>());
        Assert.False(genOnly["verificationRequested"]!.GetValue<bool>());
        Assert.Equal(0, genOnly["verified"]!.GetValue<int>());
        Assert.Equal(4, genOnly["cachedVerified"]!.GetValue<int>());
        Assert.False(genOnly["verification"]!["requested"]!.GetValue<bool>());
        Assert.Equal(0, genOnly["verification"]!["executed"]!.GetValue<int>());
        Assert.Equal(0, genOnly["verification"]!["reused"]!.GetValue<int>());
        Assert.Equal(0, genOnly["verification"]!["nativeVerified"]!.GetValue<int>());
        Assert.Equal(4, genOnly["verification"]!["cachedNativeVerified"]!.GetValue<int>());
        Assert.True(genOnly["verification"]!["transportOnly"]!.GetValue<bool>());
        Assert.Equal("not-evaluated", genOnly["verification"]!["behavioralVerification"]!.GetValue<string>());

        // Heartbeat, --no-heartbeat, --quiet
        var slowEngine = dir.Write("slow-csrun.ps1", "param([string]$ManifestJson)\nStart-Sleep -Milliseconds 1300\n[Console]::Write('slow-ok')");
        var hbRun = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--verify", "Native", "--id", "Para.One#1", "--engine-path", slowEngine, "--heartbeat-seconds", "1", "--summary-json"], ct);
        Assert.Equal(0, hbRun.ExitCode);
        Assert.Equal(1, DocfxEnvironment.ParseJsonOutput(hbRun, "hb")["verification"]!["executed"]!.GetValue<int>());
        Assert.Contains("[HEARTBEAT] run-actions generate-verify-native | still verifying run actions (0/1 done", hbRun.StdErr, StringComparison.Ordinal);
        Assert.Matches(SingleVerifiedLineRegex(), hbRun.StdErr);

        var noHbRun = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--verify", "Native", "--id", "Para.One#1", "--engine-path", slowEngine, "--heartbeat-seconds", "1", "--no-heartbeat", "--summary-json"], ct);
        Assert.Equal(0, noHbRun.ExitCode);
        _ = DocfxEnvironment.ParseJsonOutput(noHbRun, "noHb");
        Assert.DoesNotContain("[HEARTBEAT]", noHbRun.StdErr, StringComparison.Ordinal);
        Assert.Matches(SingleVerifiedLineRegex(), noHbRun.StdErr);

        var quietRun = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--verify", "Native", "--id", "Para.One#1", "--engine-path", slowEngine, "--heartbeat-seconds", "1", "--quiet", "--summary-json"], ct);
        Assert.Equal(0, quietRun.ExitCode);
        _ = DocfxEnvironment.ParseJsonOutput(quietRun, "quiet");
        var quietLines = quietRun.StdErr.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(quietLines is [var terminal] && terminal.StartsWith("[COMPLETE]", StringComparison.Ordinal), $"Expected only the terminal line with --quiet, got: {quietRun.StdErr}");

        // Parallel partial failure preserves last good manifest atomically
        var partialFailEngine = dir.Write("partial-fail-csrun.ps1", "param([string]$ManifestJson)\nif ($ManifestJson -like '*para-Two*') { exit 1 }\n[Console]::Write('ok')");
        var onePath = Path.Combine(paraRoot, "docs", "One.md");
        var savedOne = await File.ReadAllTextAsync(onePath, ct);
        try
        {
            await File.WriteAllTextAsync(onePath, savedOne.Replace("para-One", "para-One-modified", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            var failRun = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--verify", "Native", "--max-parallel", "4", "--engine-path", partialFailEngine, "--summary-json"], ct);
            Assert.Equal(1, failRun.ExitCode);
            var failSum = DocfxEnvironment.ParseJsonOutput(failRun, "para fail").AsObject();
            Assert.True(failSum["manifestPreserved"]!.GetValue<bool>());
            Assert.Equal(1, failSum["verification"]!["failed"]!.GetValue<int>());
            Assert.Contains("Para.Two#1 (Native) -> Failed", failRun.StdErr, StringComparison.Ordinal);
            Assert.Equal(paraManifestAfterGood, await File.ReadAllTextAsync(manifestPath, ct));
        }
        finally
        {
            await File.WriteAllTextAsync(onePath, savedOne, new UTF8Encoding(false), ct);
        }

        var invalidParallel = await DocfxEnvironment.RunGenerateRunActionsAsync(paraRoot, ["--verify", "Native", "--max-parallel", "0", "--engine-path", paraEngine, "--summary-json"], ct);
        Assert.Equal(3, invalidParallel.ExitCode);
    }
}

/// <summary>
/// Section F of run-actions delivery: legacy .NET Framework (<c>net48</c>) standalone recipes —
/// automatic Native-only delivery, Windows validation, <c>BuildRunActions.ps1</c> materialization,
/// explicit Docker reason preservation, and simulated non-Windows host guards.
/// </summary>
public sealed class RunActionsNet48Test(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Net48StandaloneRecipes_ShouldDeliverNativeOnlyAndGuardNonWindowsHostsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDirectory();
        var net48Root = dir.Combine("net48-native-only");
        Directory.CreateDirectory(Path.Combine(net48Root, "docs"));
        await File.WriteAllTextAsync(Path.Combine(net48Root, "docfx.json"), """
            {
              "build": {
                "content": [{ "files": ["docs/*.md"] }],
                "template": ["default", "modern"],
                "dest": "_site"
              }
            }
            """, new UTF8Encoding(false), ct);

        const string net48Source = "using System;\nusing System.Runtime.InteropServices;\n\nConsole.WriteLine(\"NET48_OK:\" + RuntimeInformation.FrameworkDescription);";
        const string net48ExplicitSource = "using System;\n\nConsole.WriteLine(\"NET48_EXPLICIT_OK\");";
        var polyfillPath = Path.Combine(net48Root, "docs", "Polyfill.md");
        await File.WriteAllTextAsync(polyfillPath, $"---\nuid: Polyfill.CallerArgumentExpressionAttribute\n---\n# Polyfill\n\n```csharp\n{net48Source}\n```\n", new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(net48Root, "docs", "ExplicitReason.md"), $"---\nuid: Polyfill.ExplicitDockerReason\n---\n# Explicit reason\n\n```csharp\n{net48ExplicitSource}\n```\n", new UTF8Encoding(false), ct);

        await File.WriteAllTextAsync(Path.Combine(net48Root, "run-actions.settings.json"), new JsonObject
        {
            ["examples"] = new JsonArray(
                new JsonObject
                {
                    ["uid"] = "Polyfill.CallerArgumentExpressionAttribute",
                    ["exampleId"] = "Polyfill.CallerArgumentExpressionAttribute#1",
                    ["fenceOrdinal"] = 1,
                    ["sourceSha256"] = RunActionsTestSupport.Sha256Upper(net48Source),
                    ["manifest"] = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "console", ["framework"] = "net48", ["dependsOn"] = new JsonArray() },
                },
                new JsonObject
                {
                    ["uid"] = "Polyfill.ExplicitDockerReason",
                    ["exampleId"] = "Polyfill.ExplicitDockerReason#1",
                    ["fenceOrdinal"] = 1,
                    ["sourceSha256"] = RunActionsTestSupport.Sha256Upper(net48ExplicitSource),
                    ["manifest"] = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "console", ["framework"] = "net48", ["dependsOn"] = new JsonArray() },
                    ["unsupportedTransports"] = new JsonObject { ["docker"] = "Custom explicit .NET Framework Docker limitation." },
                }),
        }.ToJsonString(), new UTF8Encoding(false), ct);

        if (OperatingSystem.IsWindows())
        {
            var valRes = await DocfxEnvironment.RunGenerateRunActionsAsync(net48Root, ["--validate-run-action", "Polyfill.CallerArgumentExpressionAttribute#1"], ct);
            var val = DocfxEnvironment.ParseJsonOutput(valRes, "net48 val").AsObject();
            Assert.Equal(0, valRes.ExitCode);
            Assert.True(val["validated"]!.GetValue<bool>());
            Assert.Equal("net48", val["framework"]!.GetValue<string>());
            Assert.Contains("NET48_OK:.NET Framework", val["stdout"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        var net48Engine = dir.Write("net48-csrun.ps1", "param([string]$ManifestJson)\n$m = $ManifestJson | ConvertFrom-Json\nif ($m.framework -cne 'net48') { throw \"Expected net48 framework, got $($m.framework)\" }\n[Console]::Write('net48-verified')");
        var verifyRes = await DocfxEnvironment.RunGenerateRunActionsAsync(net48Root, ["--verify", "Native", "--engine-path", net48Engine, "--summary-json"], ct);
        var verifySum = DocfxEnvironment.ParseJsonOutput(verifyRes, "net48 verify").AsObject();
        Assert.Equal(0, verifyRes.ExitCode);
        Assert.Equal(0, verifySum["exitCode"]!.GetValue<int>());
        Assert.Equal(0, verifySum["failed"]!.GetValue<int>());
        Assert.Equal(0, verifySum["unresolved"]!.GetValue<int>());

        var examples = RunActionsTestSupport.ToObjectArray(verifySum["examples"]);
        var net48Entry = examples.Single(e => e["exampleId"]!.GetValue<string>() == "Polyfill.CallerArgumentExpressionAttribute#1");
        var explicitEntry = examples.Single(e => e["exampleId"]!.GetValue<string>() == "Polyfill.ExplicitDockerReason#1");
        var expectedNative = OperatingSystem.IsWindows() ? "Verified" : "Unverified";
        Assert.Equal(expectedNative, net48Entry["native"]!.GetValue<string>());
        Assert.Equal("Unsupported", net48Entry["docker"]!.GetValue<string>());
        Assert.Contains(".NET Framework", net48Entry["dockerReason"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("Unsupported", explicitEntry["docker"]!.GetValue<string>());
        Assert.Equal("Custom explicit .NET Framework Docker limitation.", explicitEntry["dockerReason"]!.GetValue<string>());

        var manifestPath = Path.Combine(net48Root, "run-actions.manifest.json");
        var manifestDoc = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, ct))!.AsObject();
        var manifestEntry = manifestDoc["examples"]!.AsArray().Single(e => e!["exampleId"]!.GetValue<string>() == "Polyfill.CallerArgumentExpressionAttribute#1")!.AsObject();
        Assert.Equal(["native"], DocfxEnvironment.ToStringArray(manifestEntry["transports"]));
        Assert.Equal("net48", manifestEntry["manifest"]!["framework"]!.GetValue<string>());

        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(Path.Combine(net48Root, "BuildRunActions.ps1"), net48Root, ct)).ExitCode);
        var nativeScriptPath = Path.Combine(net48Root, "run-actions", net48Entry["id"]!.GetValue<string>(), "native.ps1");
        var dockerScriptPath = Path.Combine(net48Root, "run-actions", net48Entry["id"]!.GetValue<string>(), "docker.ps1");
        Assert.True(File.Exists(nativeScriptPath));
        Assert.False(File.Exists(dockerScriptPath));
        Assert.Equal(net48Entry["nativeSha256"]!.GetValue<string>(), RunActionsTestSupport.Sha256FileUpper(nativeScriptPath));

        var polyfillPageText = await File.ReadAllTextAsync(polyfillPath, ct);
        Assert.Contains("View Native Script", polyfillPageText, StringComparison.Ordinal);
        Assert.DoesNotContain("View Docker Script", polyfillPageText, StringComparison.Ordinal);

        // Simulated non-Windows host guard
        var manifestBeforeNonWin = await File.ReadAllTextAsync(manifestPath, ct);
        var nonWinSumRes = await DocfxEnvironment.RunGenerateRunActionsAsync(net48Root, ["--verify", "Native", "--summary-json"], ct, isWindowsHost: false);
        var nonWinSum = DocfxEnvironment.ParseJsonOutput(nonWinSumRes, "nonwin sum").AsObject();
        var nonWinEntry = RunActionsTestSupport.ToObjectArray(nonWinSum["examples"]).Single(e => e["exampleId"]!.GetValue<string>() == "Polyfill.CallerArgumentExpressionAttribute#1");
        Assert.Equal(0, nonWinSumRes.ExitCode);
        Assert.Equal(0, nonWinSum["failed"]!.GetValue<int>());
        Assert.Equal("Unverified", nonWinEntry["native"]!.GetValue<string>());
        Assert.Equal("Unsupported", nonWinEntry["docker"]!.GetValue<string>());
        Assert.Contains("Windows", nonWinEntry["nativeReason"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(manifestBeforeNonWin, await File.ReadAllTextAsync(manifestPath, ct));

        var nonWinValRes = await DocfxEnvironment.RunGenerateRunActionsAsync(net48Root, ["--validate-run-action", "Polyfill.CallerArgumentExpressionAttribute#1"], ct, isWindowsHost: false);
        var nonWinVal = DocfxEnvironment.ParseJsonOutput(nonWinValRes, "nonwin val").AsObject();
        Assert.Equal(1, nonWinValRes.ExitCode);
        Assert.False(nonWinVal["validated"]!.GetValue<bool>());
        Assert.Equal("windows-required-for-netframework", nonWinVal["reasonCode"]!.GetValue<string>());
    }
}
