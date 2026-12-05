using System.Collections;
using System.Text.Json;

internal static class RunActionDependenciesTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-run-action-deps");
        try
        {
            var repo = MsBuildProjectEvaluationTests.CreateRepository(root);
            var discovered = RunActionTarget.ProjectInfoList(h,
                RunActionTarget.Call(h, "ReadProject", Path.Combine(repo, "src", "Demo.Core", "Demo.Core.csproj"))!,
                RunActionTarget.Call(h, "ReadProject", Path.Combine(repo, "tests", "Demo.Core.Tests", "Demo.Core.Tests.csproj"))!,
                RunActionTarget.Call(h, "ReadProject", Path.Combine(repo, "tests", "Broken.Tests", "Broken.Tests.csproj"))!,
                RunActionTarget.Call(h, "ReadProject", Path.Combine(repo, "tests", "Demo.Helpers", "Demo.Helpers.csproj"))!);
            var bogus = RunActionTarget.Write(root, "platform/System.Bogus.dll", "not an assembly");
            var globalTypes = EmitAssembly(new RoslynTestHelper(h.Assembly), Path.Combine(root, "platform", "System.GlobalTypes.dll"),
                "public class GlobalPlatformType { } namespace System.GlobalTypes { public class Scoped { } }");
            // On Windows an exclusively locked source file is unreadable and skipped; elsewhere the lock is advisory.
            // The file declares nothing, so the index is the same either way.
            var locked = RunActionTarget.Write(repo, "src/Demo.Dynamic/Locked.cs", "// no declarations");
            object index;
            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                index = RunActionTarget.BuildIndex(h, repo, discovered, RunActionTarget.PlatformAssemblyPaths().Append(bogus).Append(globalTypes).ToArray(), null);
            }
            h.False(((IDictionary)h.GetObj(index, "BclTypesBySimpleName")!).Contains("GlobalPlatformType"), "platform types without a namespace are not indexed");
            h.True(((ICollection<string>)h.GetObj(index, "BclNamespaces")!).Contains("System.GlobalTypes"), "namespaced types in the same platform assembly are indexed");
            h.True(((ICollection<string>)h.GetObj(index, "BclNamespaces")!).Contains("System.Threading"), "platform namespaces are indexed despite an unloadable platform file");
            h.Equal("System.Threading|System.Timers", string.Join("|", ((IEnumerable<string>)((IDictionary)h.GetObj(index, "BclTypesBySimpleName")!)["Timer"]!).OrderBy(x => x, StringComparer.Ordinal)),
                "generic arity is stripped and platform types are indexed by simple name");
            h.True(((IDictionary)h.GetObj(index, "BclTypesBySimpleName")!).Contains("List"), "generic platform type names drop their arity suffix");
            h.Equal(ExpectedIndex.ReplaceLineEndings("\n"), DescribeIndex(h, index, repo), "dependency index built from evaluated metadata, the static fallback and source declarations");
            var r = new RoslynTestHelper(h.Assembly);
            foreach (var (label, code, owner, isTest, host) in Cases)
            {
                h.Equal(ExpectedCases[label], Resolve(h, r, index, code, owner, isTest, host), $"resolved dependencies: {label}");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        UndeclaredPackages(h);

        // Without platform assemblies or projects, the index is empty and MSBuild is never started.
        var empty = RunActionTarget.NewTempRoot("docfx-unit-run-action-empty");
        try
        {
            var emptyIndex = RunActionTarget.BuildIndex(h, empty, RunActionTarget.ProjectInfoList(h), [], null);
            h.Equal(0, ((ICollection<string>)h.GetObj(emptyIndex, "BclNamespaces")!).Count, "a metadata load failure leaves the BCL index empty");
            h.Equal(0, ((IDictionary)h.GetObj(emptyIndex, "ProjectsByPath")!).Count, "a repository without src or discovered projects indexes nothing");
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    // An example may import a namespace whose package no project references directly.
    private static void UndeclaredPackages(DocfxTestHost h)
    {
        var repo = RunActionTarget.NewTempRoot("docfx-unit-run-action-undeclared");
        try
        {
            RunActionTarget.Write(repo, "src/Acme.Lib/Acme.Lib.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net9.0;net10.0;netstandard2.0</TargetFrameworks><Version>1.0.0</Version></PropertyGroup>" +
                "<ItemGroup><PackageReference Include=\"Engine\" Version=\"1.0.0\" /></ItemGroup></Project>");
            RunActionTarget.Write(repo, "src/Acme.Lib/Api.cs", "namespace Acme.Lib; public sealed class Api { }");
            RunActionTarget.Write(repo, "src/Acme.Tools/Acme.Tools.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>" +
                "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.0\" /><PackageReference Include=\"Contoso.A\" Version=\"1.0.0\" /><PackageReference Include=\"Contoso.Data.Sql\" Version=\"2.0.0\" /></ItemGroup></Project>");
            var index = RunActionTarget.BuildIndex(h, repo, RunActionTarget.ProjectInfoList(h), RunActionTarget.PlatformAssemblyPaths(), null);
            var r = new RoslynTestHelper(h.Assembly);
            string Summary(string imports)
            {
                using var result = JsonDocument.Parse(Resolve(h, r, index, imports + "\nusing Acme.Lib;\nvar api = new Api();", "Acme.Lib.Api", false, false));
                return string.Join(",", result.RootElement.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString())) +
                       " | " + string.Join(",", result.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString()));
            }

            const string di = "using Microsoft.Extensions.DependencyInjection;";
            const string missingDi = "Acme.Lib@1.0.0 | missing-package: Microsoft.Extensions.DependencyInjection -> <unknown>";
            h.Equal(missingDi, Summary(di), "a test SDK that only shares 'Microsoft' is never chosen");
            h.Equal("Acme.Lib@1.0.0 | ", Summary("using Microsoft.AspNetCore.Builder;\n" + di), "the ASP.NET Core framework contains Microsoft.Extensions");
            h.Equal("Acme.Lib@1.0.0,Contoso.Data.Sql@2.0.0 | ", Summary("using Contoso.Data.Core;"), "the closest related package is chosen, not the shortest");

            // Contents of project.assets.json after a restore: Engine brings DI along on both modern frameworks.
            static string Target(string framework, string extra) =>
                $"\"{framework}\":{{\"Engine/1.0.0\":{{\"type\":\"package\",\"dependencies\":{{\"Microsoft.Extensions.DependencyInjection\":\"10.0.0\"{extra}}}}}," +
                "\"Microsoft.Extensions.DependencyInjection/10.0.0\":{\"type\":\"package\"},\"Only.Nine/1.0.0\":{\"type\":\"package\"},\"Hidden/1.0.0\":{\"type\":\"package\"}}";
            static string Framework(string framework, string engineAssets) =>
                $"\"{framework}\":{{\"dependencies\":{{\"Engine\":{{\"target\":\"Package\"{engineAssets}}},\"Hidden\":{{\"target\":\"Package\",\"suppressParent\":\"All\"}}}}}}";
            void Restore(string engineAssets) => RunActionTarget.Write(repo, "src/Acme.Lib/obj/project.assets.json",
                "{\"targets\":{\".NETStandard,Version=v2.0\":{}," + Target("net9.0", ",\"Only.Nine\":\"1.0.0\"") + "," + Target("net10.0", "") +
                "},\"project\":{\"frameworks\":{" + Framework("net9.0", engineAssets) + "," + Framework("net10.0", engineAssets) + "}}}");

            Restore("");
            h.Equal("Acme.Lib@1.0.0 | ", Summary(di), "a package that comes along with a required project needs no pin");
            h.Equal("Acme.Lib@1.0.0 | missing-package: Only.Nine -> <unknown>", Summary("using Only.Nine;"), "a package must come along on every modern framework");
            h.Equal("Acme.Lib@1.0.0 | missing-package: Hidden -> <unknown>", Summary("using Hidden;"), "a private dependency does not reach consumers");
            Restore(",\"suppressParent\":\"Compile\"");
            h.Equal(missingDi, Summary(di), "dependencies of a private dependency do not reach consumers");
            foreach (var broken in (string[])["{", "{}", "[]", "{\"targets\":[],\"project\":{\"frameworks\":{}}}"])
            {
                RunActionTarget.Write(repo, "src/Acme.Lib/obj/project.assets.json", broken);
                h.Equal(missingDi, Summary(di), "unusable restore output is no evidence");
            }
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    private const string ExpectedIndex = """
        {"RelPath":"src/Demo.Aspire/Demo.Aspire.csproj","AssemblyName":"Demo.Aspire.Runtime","PackageId":"Demo.Aspire.Package","IsPackable":true,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk.Web","TargetFrameworks":["net8.0"],"PackageReferences":["(Demo.External.Client, 2.5.0)","(Newtonsoft.Json, 12.0.1)","(System.CommandLine, 2.0.0)","(xunit.v3.assert, 4.0.3)","(Demo.Core, 3.0.0)"],"ProjectReferences":[],"FrameworkReferences":["Microsoft.AspNetCore.App"],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Cli/Demo.Cli.csproj","AssemblyName":"Demo.Cli","PackageId":"Demo.Cli","IsPackable":true,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Core/Demo.Core.csproj","AssemblyName":"Demo.Core","PackageId":"Demo.Core","IsPackable":true,"IsTest":false,"Version":"3.1.0","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["netstandard2.0","net8.0"],"PackageReferences":["(Newtonsoft.Json, 13.0.3)","(Unpinned.Package, )","(Net8.Only, )"],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Default/Demo.Default.csproj","AssemblyName":"Demo.Default","PackageId":"Demo.Default","IsPackable":true,"IsTest":false,"Version":"1.0.0","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Dynamic/Demo.Dynamic.csproj","AssemblyName":"Demo.Dynamic","PackageId":"Demo.Dynamic","IsPackable":true,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":["(Nerdbank.GitVersioning, )"],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Element/Demo.Element.csproj","AssemblyName":"Demo.Element","PackageId":"Demo.Element","IsPackable":true,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Packed/Demo.Packed.csproj","AssemblyName":"Demo.Packed","PackageId":"Demo.Packed","IsPackable":true,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Spec/Demo.Spec.csproj","AssemblyName":"Demo.Spec","PackageId":"Demo.Spec","IsPackable":false,"IsTest":true,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Suffixed/Demo.Suffixed.csproj","AssemblyName":"Demo.Suffixed","PackageId":"Demo.Suffixed","IsPackable":true,"IsTest":false,"Version":"1.0.0","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Tool/Demo.Tool.csproj","AssemblyName":"Demo.Tool","PackageId":"Demo.Tool","IsPackable":false,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Versioned/Demo.Versioned.csproj","AssemblyName":"Demo.Versioned","PackageId":"Demo.Versioned","IsPackable":true,"IsTest":false,"Version":"1.0.0","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":["(MinVer, 6.0.0)"],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Demo.Web/Demo.Web.csproj","AssemblyName":"Demo.Web","PackageId":"Demo.Web","IsPackable":false,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk.Web","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":["Demo.Core.csproj"],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/Hidden.Lib/Hidden.Lib.csproj","AssemblyName":"Hidden.Lib","PackageId":"Hidden.Lib","IsPackable":false,"IsTest":false,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/legacy/Broken.Element/Broken.Element.csproj","AssemblyName":"Broken.Element","PackageId":"Broken.Element","IsPackable":true,"IsTest":false,"Version":"4.0.0","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","Legacy.Central=7.0.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/legacy/Broken.Explicit/Broken.Explicit.csproj","AssemblyName":"Broken.Explicit","PackageId":"Broken.Explicit","IsPackable":false,"IsTest":false,"Version":"4.0.0","Sdk":"Does.Not.Exist.Sdk","TargetFrameworks":["net7.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","Legacy.Central=7.0.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/legacy/Broken.Sdk/Broken.Sdk.csproj","AssemblyName":"Broken.Sdk","PackageId":"Legacy.Broken","IsPackable":true,"IsTest":false,"Version":"5.0.0","Sdk":"Microsoft.NET.Sdk.Web","TargetFrameworks":["net8.0"],"PackageReferences":["(Legacy.Central, 7.0.0)","(Legacy.Attribute, 1.2.3)","(Legacy.Element, 4.5.6)","(Legacy.Unknown, )"],"ProjectReferences":["Demo.Core.csproj"],"FrameworkReferences":["Microsoft.WindowsDesktop.App","Microsoft.AspNetCore.App"],"CentralPackageVersions":["Demo.External.Client=2.5.0","Legacy.Central=7.0.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/legacy/Broken.Tool/Broken.Tool.csproj","AssemblyName":"Broken.Tool","PackageId":"Broken.Tool","IsPackable":false,"IsTest":false,"Version":"4.0.0","Sdk":"Does.Not.Exist.Sdk","TargetFrameworks":["net8.0","net9.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","Legacy.Central=7.0.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/legacy/Broken.ToolPack/Broken.ToolPack.csproj","AssemblyName":"Broken.ToolPack","PackageId":"Broken.ToolPack","IsPackable":true,"IsTest":false,"Version":"4.0.0","Sdk":"Does.Not.Exist.Sdk","TargetFrameworks":[],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","Legacy.Central=7.0.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"src/legacy/Malformed/Malformed.csproj","AssemblyName":"Malformed","PackageId":"Malformed","IsPackable":true,"IsTest":false,"Version":"4.0.0","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":[],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","Legacy.Central=7.0.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"tests/Broken.Tests/Broken.Tests.csproj","AssemblyName":"Broken.Tests","PackageId":"Broken.Tests","IsPackable":false,"IsTest":true,"Version":null,"Sdk":"Does.Not.Exist.Sdk","TargetFrameworks":[],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"tests/Demo.Core.Tests/Demo.Core.Tests.csproj","AssemblyName":"Demo.Core.Tests","PackageId":"Demo.Core.Tests","IsPackable":false,"IsTest":true,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        {"RelPath":"tests/Demo.Helpers/Demo.Helpers.csproj","AssemblyName":"Demo.Helpers","PackageId":"Demo.Helpers","IsPackable":false,"IsTest":true,"Version":null,"Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0"],"PackageReferences":[],"ProjectReferences":[],"FrameworkReferences":[],"CentralPackageVersions":["Demo.External.Client=2.5.0","MinVer=6.0.0","Newtonsoft.Json=13.0.3"]}
        TYPES AspireHost=>[Demo.Aspire.AspireHost@Demo.Aspire.Package]; Clock=>[Demo.Dynamic.Clock@Demo.Dynamic]; Endpoint=>[Demo.Web.Endpoint@Demo.Web]; Gauge=>[Demo.Element.Gauge@Demo.Element]; GaugeExtensions=>[Demo.Element.GaugeExtensions@Demo.Element]; LegacyExtensions=>[Legacy.LegacyExtensions@Legacy.Broken]; Mode=>[Demo.Core.Nested.Mode@Demo.Core]; MoreGaugeExtensions=>[Demo.Element.Other.MoreGaugeExtensions@Demo.Element]; NotStatic=>[Demo.Core.NotStatic@Demo.Core]; Secret=>[Demo.Core.Secret@Hidden.Lib]; Timer=>[Demo.Core.Timer@Demo.Core]; Vault=>[Secret.Vault@Hidden.Lib]; Widget=>[Demo.Core.Widget@Demo.Core, Demo.Web.Ui.Widget@Demo.Web]; WidgetExtensions=>[Demo.Core.WidgetExtensions@Demo.Core]
        NAMESPACES Demo.Aspire=>[Demo.Aspire.Package]; Demo.Core=>[Demo.Core, Hidden.Lib]; Demo.Core.Nested=>[Demo.Core]; Demo.Dynamic=>[Demo.Dynamic]; Demo.Element=>[Demo.Element]; Demo.Element.Other=>[Demo.Element]; Demo.Web=>[Demo.Web]; Demo.Web.Ui=>[Demo.Web]; Legacy=>[Legacy.Broken]; Nested=>[Demo.Core]; Secret=>[Hidden.Lib]
        EXTENSIONS Tune=>[Demo.Core.WidgetExtensions@Demo.Core, Demo.Element.GaugeExtensions@Demo.Element, Demo.Element.Other.MoreGaugeExtensions@Demo.Element]; Twice=>[Legacy.LegacyExtensions@Legacy.Broken]
        CENTRAL Demo.External.Client=2.5.0,MinVer=6.0.0,Newtonsoft.Json=13.0.3
        """;

    private static readonly Dictionary<string, string> ExpectedCases = new(StringComparer.Ordinal)
    {
        ["type-and-extension"] = """
            {"dependsOn":["Demo.Core@3.1.0"],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[{"type":"Widget","namespace":"Demo.Core","package":"Demo.Core","project":"src/Demo.Core/Demo.Core.csproj","packable":true,"version":"3.1.0"}],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["owner-fallback-unpublished"] = """
            {"dependsOn":[],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[{"type":"Endpoint","namespace":"Demo.Web","package":"Demo.Web","project":"src/Demo.Web/Demo.Web.csproj","packable":false}],"missingPackages":[{"type":"Endpoint","package":"Demo.Web","project":"src/Demo.Web/Demo.Web.csproj","reason":"unpublished-project","diagnostic":"missing-package: Endpoint -\u003E Demo.Web (unpublished project src/Demo.Web/Demo.Web.csproj)"}],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":false,"errors":["missing-package: Endpoint -\u003E Demo.Web (unpublished project src/Demo.Web/Demo.Web.csproj)"]}
            """,
        ["owner-fallback-null-owner"] = """
            {"dependsOn":[],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["owner-fallback-other-owner"] = """
            {"dependsOn":[],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["two-owners-no-fallback"] = """
            {"dependsOn":[],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["duplicate-unpublished-label"] = """
            {"dependsOn":[],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[{"type":"Secret","namespace":"Demo.Core","package":"Hidden.Lib","project":"src/Hidden.Lib/Hidden.Lib.csproj","packable":false}],"missingPackages":[{"type":"Secret","package":"Hidden.Lib","project":"src/Hidden.Lib/Hidden.Lib.csproj","reason":"unpublished-project","diagnostic":"missing-package: Secret -\u003E Hidden.Lib (unpublished project src/Hidden.Lib/Hidden.Lib.csproj)"}],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":false,"errors":["missing-package: Secret -\u003E Hidden.Lib (unpublished project src/Hidden.Lib/Hidden.Lib.csproj)"]}
            """,
        ["ambiguous-timer"] = """
            {"dependsOn":["Demo.Core@3.1.0"],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[{"type":"Timer","namespace":"Demo.Core","package":"Demo.Core","project":"src/Demo.Core/Demo.Core.csproj","packable":true,"version":"3.1.0"}],"missingPackages":[],"ambiguousTypes":[{"type":"Timer","candidates":["Demo.Core.Timer","System.Threading.Timer","System.Timers.Timer"],"diagnostic":"ambiguous-type: Timer -\u003E Demo.Core.Timer | System.Threading.Timer | System.Timers.Timer"}],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":false,"errors":["ambiguous-type: Timer -\u003E Demo.Core.Timer | System.Threading.Timer | System.Timers.Timer"]}
            """,
        ["aliased-timer"] = """
            {"dependsOn":[],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["imports"] = """
            {"dependsOn":["Demo.External.Client@2.5.0","Newtonsoft.Json@12.0.1","System.CommandLine@2.0.0","xunit.v3@4.0.3"],"sdk":"Microsoft.NET.Sdk.Web","frameworkReferences":["Microsoft.AspNetCore.App"],"typeOwnership":[],"missingPackages":[{"type":"Contoso.Unknown","package":"unknown","reason":"unresolved-using","diagnostic":"missing-package: Contoso.Unknown -\u003E \u003Cunknown\u003E"},{"type":"xunit.v3.assert.Extra","package":"unknown","reason":"unresolved-using","diagnostic":"missing-package: xunit.v3.assert.Extra -\u003E \u003Cunknown\u003E"}],"ambiguousTypes":[],"unresolvedUsings":["Contoso.Unknown","xunit.v3.assert.Extra"],"unversionedPackages":[],"preflightPassed":false,"errors":["missing-package: Contoso.Unknown -\u003E \u003Cunknown\u003E","missing-package: xunit.v3.assert.Extra -\u003E \u003Cunknown\u003E"]}
            """,
        ["namespace-only-repo"] = """
            {"dependsOn":["Demo.Core@3.1.0","Demo.Dynamic","xunit.v3@4.0.3"],"sdk":"Microsoft.NET.Sdk.Web","frameworkReferences":[],"typeOwnership":[],"missingPackages":[{"type":"Demo.Web","package":"Demo.Web","project":"src/Demo.Web/Demo.Web.csproj","reason":"unpublished-project","diagnostic":"missing-package: Demo.Web -\u003E Demo.Web (unpublished project src/Demo.Web/Demo.Web.csproj)"}],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":["Demo.Dynamic"],"preflightPassed":false,"errors":["missing-package: Demo.Web -\u003E Demo.Web (unpublished project src/Demo.Web/Demo.Web.csproj)"]}
            """,
        ["namespace-only-first-packable"] = """
            {"dependsOn":["Demo.Core@3.1.0"],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["required-project-versions"] = """
            {"dependsOn":["Demo.Core@3.1.0","Newtonsoft.Json@13.0.3"],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[{"type":"Widget","namespace":"Demo.Core","package":"Demo.Core","project":"src/Demo.Core/Demo.Core.csproj","packable":true,"version":"3.1.0"}],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["unrequired-project-versions"] = """
            {"dependsOn":["Newtonsoft.Json@12.0.1"],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
        ["web-project-requirement"] = """
            {"dependsOn":["Demo.Aspire.Package"],"sdk":"Microsoft.NET.Sdk.Web","frameworkReferences":["Microsoft.AspNetCore.App"],"typeOwnership":[{"type":"AspireHost","namespace":"Demo.Aspire","package":"Demo.Aspire.Package","project":"src/Demo.Aspire/Demo.Aspire.csproj","packable":true}],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":["Demo.Aspire.Package"],"preflightPassed":true,"errors":[]}
            """,
        ["framework-and-version-ordering"] = """
            {"dependsOn":["Demo.Aspire.Package","Demo.Dynamic","Legacy.Broken@5.0.0"],"sdk":"Microsoft.NET.Sdk.Web","frameworkReferences":["Microsoft.AspNetCore.App","Microsoft.WindowsDesktop.App"],"typeOwnership":[],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":["Demo.Aspire.Package","Demo.Dynamic"],"preflightPassed":true,"errors":[]}
            """,
        ["syntax-shapes"] = """
            {"dependsOn":["Demo.Core@3.1.0"],"sdk":"Microsoft.NET.Sdk","frameworkReferences":[],"typeOwnership":[{"type":"Widget","namespace":"Demo.Core","package":"Demo.Core","project":"src/Demo.Core/Demo.Core.csproj","packable":true,"version":"3.1.0"}],"missingPackages":[],"ambiguousTypes":[],"unresolvedUsings":[],"unversionedPackages":[],"preflightPassed":true,"errors":[]}
            """,
    };

    private static readonly JsonSerializerOptions CliJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public static string Resolve(DocfxTestHost h, RoslynTestHelper r, object index, string code, string? ownerUid, bool isTest, bool isHost)
    {
        var root = r.GetCompilationUnitRoot(r.ParseTree(code));
        return JsonSerializer.Serialize(RunActionTarget.Call(h, "ResolveRunActionDependencies", root, index, ownerUid, isTest, isHost), CliJson);
    }

    private static readonly (string Label, string Code, string? Owner, bool IsTest, bool IsHost)[] Cases =
    [
        ("type-and-extension", "using Demo.Core;\nvar w = new Widget();\nw.Tune();", "Demo.Core.Widget", false, false),
        ("owner-fallback-unpublished", "Endpoint e = null;", "Demo.Web.Endpoint", false, false),
        ("owner-fallback-null-owner", "Endpoint e = null;", null, false, false),
        ("owner-fallback-other-owner", "Endpoint e = null;", "Other.Endpoint", false, false),
        ("two-owners-no-fallback", "Widget w = null;", "Demo.Core.Widget", false, false),
        ("duplicate-unpublished-label", "using Demo.Core;\nusing Secret;\nvar s = new Secret();", null, false, false),
        ("ambiguous-timer", "using System.Threading;\nusing System.Timers;\nusing Demo.Core;\nTimer t = null;", "Demo.Core.Timer", false, false),
        ("aliased-timer", "using System.Threading;\nusing System.Timers;\nusing Timer = System.Threading.Timer;\nTimer t = null;", null, false, false),
        ("imports", "using Xunit;\nusing Xunit.Abstractions;\nusing Microsoft.AspNetCore.Builder;\nusing System.Linq;\nusing System.CommandLine;\nusing System.Reactive;\nusing Newtonsoft.Json.Linq;\nusing Demo.External.Abstractions;\nusing Contoso.Unknown;\nusing xunit.v3.assert.Extra;\nnamespace Local.Ns { }\nusing Local.Ns;", null, false, false),
        ("namespace-only-repo", "using Demo.Dynamic;\nusing Demo.Web;\nusing Demo.Core;", "Demo.Core.Widget", true, true),
        ("namespace-only-first-packable", "using Demo.Core;", null, false, false),
        ("required-project-versions", "using Demo.Core;\nusing Newtonsoft.Json;\nusing Demo.Core.Remote;\nvar w = new Widget();", null, false, false),
        ("unrequired-project-versions", "using Newtonsoft.Json;", null, false, false),
        ("web-project-requirement", "using Demo.Aspire;\nvar h = new AspireHost();", null, false, false),
        ("framework-and-version-ordering", "using Legacy;\nusing Demo.Aspire;\nusing Demo.Dynamic;\nusing Microsoft.AspNetCore;\nnamespace Local.Ns { }\nnamespace Other { using Local.Ns; }\nRun();", null, false, false),
        ("syntax-shapes", "using Demo.Core;\nusing System;\nclass Local : Widget { void M(Widget p, Local l) { var a = typeof(Widget); var b = (Widget)p; var c = new Demo.Core.Widget(); System.Collections.Generic.List<int> d = null; lower.Call(); this.X.Y(); Console.WriteLine(); var e = new Local(); } }\n[Obsolete] [SerializableAttribute] class Other { }\nvar bad = .Value;", null, false, false),
    ];

    private static string EmitAssembly(RoslynTestHelper r, string path, string code)
    {
        var compilation = r.CreateCompilation(Path.GetFileNameWithoutExtension(path), [r.ParseTree(code)]);
        var emit = compilation.GetType().GetMethods()
            .First(m => m.Name == "Emit" && m.GetParameters().Length > 1 && m.GetParameters()[0].ParameterType == typeof(Stream) &&
                        m.GetParameters().Skip(1).All(p => p.HasDefaultValue));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = File.Create(path))
        {
            var args = emit.GetParameters().Select((p, i) => i == 0 ? stream : p.DefaultValue).ToArray();
            var result = emit.Invoke(compilation, args)!;
            if (!(bool)result.GetType().GetProperty("Success")!.GetValue(result)!)
            {
                throw new InvalidOperationException("Test assembly emit failed.");
            }
        }
        return path;
    }

    public static IEnumerable<DictionaryEntry> Entries(object dictionary)
    {
        foreach (DictionaryEntry entry in (IDictionary)dictionary)
        {
            yield return entry;
        }
    }

    public static string DescribeMeta(DocfxTestHost h, object meta) =>
        JsonSerializer.Serialize(new
        {
            RelPath = h.Get<string>(meta, "RelPath"),
            AssemblyName = h.Get<string>(meta, "AssemblyName"),
            PackageId = h.Get<string>(meta, "PackageId"),
            IsPackable = h.Get<bool>(meta, "IsPackable"),
            IsTest = h.Get<bool>(meta, "IsTest"),
            Version = h.GetObj(meta, "Version"),
            Sdk = h.Get<string>(meta, "Sdk"),
            TargetFrameworks = h.Get<List<string>>(meta, "TargetFrameworks"),
            PackageReferences = ((IEnumerable)h.GetObj(meta, "PackageReferences")!).Cast<object>().Select(p => p.ToString()),
            ProjectReferences = h.Get<List<string>>(meta, "ProjectReferences").Select(Path.GetFileName),
            FrameworkReferences = h.Get<List<string>>(meta, "FrameworkReferences"),
            CentralPackageVersions = Entries(h.GetObj(meta, "CentralPackageVersions")!)
                .OrderBy(e => (string)e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}")
        });

    public static string DescribeIndex(DocfxTestHost h, object index, string repo)
    {
        var projects = Entries(h.GetObj(index, "ProjectsByPath")!)
            .OrderBy(e => ((string)e.Key).Replace('\\', '/'), StringComparer.OrdinalIgnoreCase) // separator-independent order across platforms
            .Select(e => DescribeMeta(h, e.Value!));
        string Owners(string property, Func<object, string> describe) =>
            string.Join("; ", Entries(h.GetObj(index, property)!)
                .OrderBy(e => (string)e.Key, StringComparer.Ordinal)
                .Select(e => $"{e.Key}=>[{string.Join(", ", ((IEnumerable)e.Value!).Cast<object>().Select(describe))}]"));
        return string.Join("\n", projects) + "\nTYPES " +
               Owners("RepoTypesBySimpleName", o => $"{h.Get<string>(o, "FullName")}@{h.Get<string>(h.GetObj(o, "Project")!, "PackageId")}") +
               "\nNAMESPACES " + Owners("RepoNamespaces", m => h.Get<string>(m, "PackageId")) +
               "\nEXTENSIONS " + Owners("RepoExtensionMethods", o => $"{h.Get<string>(o, "Namespace")}.{h.Get<string>(o, "DeclaringType")}@{h.Get<string>(h.GetObj(o, "Project")!, "PackageId")}") +
               "\nCENTRAL " + string.Join(",", Entries(h.GetObj(index, "CentralPackageVersions")!).OrderBy(e => (string)e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"));
    }
}
