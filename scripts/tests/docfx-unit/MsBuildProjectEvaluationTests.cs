using System.Collections;
using System.Text.Json;

internal static class MsBuildProjectEvaluationTests
{
    // A repository exercising evaluated MSBuild semantics: conditional properties, central package management,
    // multi-targeting, project references, Web SDK, executable and tool packability, dynamic versioning,
    // and projects MSBuild cannot evaluate (which force the per-project retry and the static XML fallback).
    public static string CreateRepository(string root)
    {
        var repo = Path.Combine(root, "repo");
        RunActionTarget.Write(repo, "Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(MSBuildProjectName)' == 'Hidden.Lib'">
                <IsPackable>false</IsPackable>
              </PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageVersion Include="MinVer" Version="6.0.0" />
                <PackageVersion Include="Demo.External.Client" Version="2.5.0" />
                <PackageVersion Include="NoVersion" />
              </ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Core/Demo.Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>
                <Version>3.1.0</Version>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" />
                <PackageReference Include="Unpinned.Package" />
                <PackageReference Include="Newtonsoft.Json" />
                <PackageReference Include="Net8.Only" Condition="'$(TargetFramework)' == 'net8.0'" />
              </ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Core/Widget.cs", """
            namespace Demo.Core
            {
                public class Widget { }
                internal class Hidden { }
                public static class WidgetExtensions
                {
                    public static Widget Tune(this Widget widget) => widget;
                    public static Widget Tune(this Widget widget, int level) => widget;
                    internal static Widget Secret(this Widget widget) => widget;
                    public static Widget Create() => new Widget();
                    public static Widget Plain(Widget widget) => widget;
                }
                public sealed class NotStatic { public static Widget Tune(this Widget widget) => widget; }
                public class Timer { }
                namespace Nested { public enum Mode { A } }
            }
            public class GlobalThing { }
            """);
        RunActionTarget.Write(repo, "src/Demo.Core/Widget.g.cs", "namespace Demo.Generated { public class Skipped { } }");
        RunActionTarget.Write(repo, "src/Demo.Web/Demo.Web.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup>
              <ItemGroup><ProjectReference Include="..\Demo.Core\Demo.Core.csproj" /></ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Web/Endpoint.cs", "namespace Demo.Web; public class Endpoint { }");
        RunActionTarget.Write(repo, "src/Demo.Web/UiWidget.cs", "namespace Demo.Web.Ui; public class Widget { }");
        RunActionTarget.Write(repo, "src/Demo.Aspire/Demo.Aspire.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><PackageId>Demo.Aspire.Package</PackageId><AssemblyName>Demo.Aspire.Runtime</AssemblyName></PropertyGroup>
              <ItemGroup>
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <PackageReference Include="Demo.External.Client" />
                <PackageReference Include="Newtonsoft.Json" VersionOverride="12.0.1" Version="12.0.1" />
                <PackageReference Include="System.CommandLine" Version="2.0.0" />
                <PackageReference Include="xunit.v3.assert" Version="4.0.3" />
                <PackageReference Include="Demo.Core" Version="3.0.0" />
              </ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Hidden.Lib/Hidden.Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Hidden.Lib/Secret.cs", "namespace Demo.Core; public class Secret { }");
        RunActionTarget.Write(repo, "src/Hidden.Lib/Vault.cs", "namespace Secret { public class Vault { } }");
        RunActionTarget.Write(repo, "src/Demo.Tool/Demo.Tool.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Cli/Demo.Cli.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>WinExe</OutputType><PackAsTool>true</PackAsTool></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Packed/Demo.Packed.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><IsPackable>true</IsPackable></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Versioned/Demo.Versioned.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><Version>1.0.0</Version></PropertyGroup>
              <ItemGroup><PackageReference Include="MinVer" /></ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Dynamic/Demo.Dynamic.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Nerdbank.GitVersioning" /></ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Dynamic/Clock.cs", "namespace Demo.Dynamic; public class Clock { }");
        RunActionTarget.Write(repo, "src/Demo.Aspire/AspireHost.cs", "namespace Demo.Aspire; public class AspireHost { }");
        RunActionTarget.Write(repo, "src/Demo.Spec/Demo.Spec.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Spec/Directory.Build.props", "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        RunActionTarget.Write(repo, "tests/Demo.Helpers/Demo.Helpers.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Suffixed/Demo.Suffixed.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><PackageVersion>1.0.0</PackageVersion><VersionSuffix>rc</VersionSuffix></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Default/Demo.Default.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Default/Directory.Build.targets", """
            <Project><PropertyGroup><VersionPrefix>1.0.0</VersionPrefix></PropertyGroup></Project>
            """);
        RunActionTarget.Write(repo, "tests/Demo.Core.Tests/Demo.Core.Tests.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "tests/Demo.Core.Tests/CoreTests.cs", "namespace Demo.Core.Tests; public class CoreTests { }");

        // Unevaluable projects use the static fallback.
        RunActionTarget.Write(repo, "src/legacy/Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(X)' == 'y'"><Version>9.0.0</Version></PropertyGroup>
              <PropertyGroup>
                <Version>4.0.0</Version>
                <Version>$(Computed)</Version>
                <IsPackable>true</IsPackable>
                <IsPackable>unknown</IsPackable>
              </PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/legacy/Directory.Packages.props", """
            <Project>
              <ItemGroup>
                <PackageVersion Include="Legacy.Central" Version="7.0.0" />
                <PackageVersion Include="Legacy.NoVersion" />
                <PackageVersion Version="1.0.0" />
                <PackageVersion Include="" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/legacy/Broken.Sdk/Broken.Sdk.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <PackageId>Legacy.Broken</PackageId>
                <IsPackable Condition="'$(X)' == 'y'">false</IsPackable>
                <PackAsTool Condition="'$(X)' == 'y'">true</PackAsTool>
                <PackAsTool>maybe</PackAsTool>
                <OutputType Condition="'$(X)' == 'y'">Exe</OutputType>
                <OutputType>Library</OutputType>
                <Version Condition="'$(X)' == 'y'">8.0.0</Version>
                <PackageVersion>5.0.0</PackageVersion>
                <VersionPrefix>$(Computed)</VersionPrefix>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Legacy.Central" />
                <PackageReference Include="Legacy.Attribute" Version="1.2.3" />
                <PackageReference Include="Legacy.Element"><Version>4.5.6</Version></PackageReference>
                <PackageReference Include="Legacy.Unknown" />
                <PackageReference Version="0.0.1" />
                <ProjectReference Include="..\..\Demo.Core\Demo.Core.csproj" />
                <ProjectReference Include="" />
                <ProjectReference />
                <FrameworkReference Include="Microsoft.WindowsDesktop.App" />
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <FrameworkReference />
              </ItemGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/legacy/Broken.Sdk/Broken.cs", "namespace Legacy; public static class LegacyExtensions { public static int Twice(this int x) => x * 2; }");
        RunActionTarget.Write(repo, "src/legacy/Broken.Tool/Broken.Tool.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFrameworks>net8.0;net9.0</TargetFrameworks></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/legacy/Broken.Explicit/Broken.Explicit.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><OutputType>WinExe</OutputType><IsPackable>false</IsPackable><PackAsTool>true</PackAsTool></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/legacy/Broken.Explicit/Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net7.0</TargetFramework></PropertyGroup></Project>");
        RunActionTarget.Write(repo, "src/legacy/Broken.ToolPack/Broken.ToolPack.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><PackAsTool>true</PackAsTool></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/legacy/Broken.Element/Broken.Element.csproj", """
            <Project>
              <Sdk Name="Does.Not.Exist.Sdk" />
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Element/Demo.Element.csproj", """
            <Project>
              <Sdk Name="Microsoft.NET.Sdk" />
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "src/Demo.Element/Partial.cs", """
            namespace Demo.Element
            {
                public partial class Gauge { }
                public static class GaugeExtensions { public static Demo.Core.Widget Tune(this Gauge gauge) => null!; }
            }
            namespace Demo.Element.Other
            {
                public static class MoreGaugeExtensions { public static Demo.Core.Widget Tune(this Demo.Element.Gauge gauge, int level) => null!; }
            }
            """);
        RunActionTarget.Write(repo, "src/Demo.Element/Partial2.cs", "namespace Demo.Element { public partial class Gauge { } }");
        RunActionTarget.Write(repo, "src/legacy/Malformed/Malformed.csproj", "<Project><PropertyGroup>");
        RunActionTarget.Write(repo, "src/legacy/Malformed/Directory.Build.props", "<Project>");
        RunActionTarget.Write(repo, "src/legacy/Malformed/Directory.Packages.props", "<Project>");
        RunActionTarget.Write(repo, "tests/Broken.Tests/Broken.Tests.csproj", """
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><IsPackable>true</IsPackable></PropertyGroup>
            </Project>
            """);
        return repo;
    }

    public static string Describe(DocfxTestHost h, object evaluated) =>
        JsonSerializer.Serialize(new
        {
            IsPackable = h.Get<bool>(evaluated, "IsPackable"),
            IsTestProject = h.Get<bool>(evaluated, "IsTestProject"),
            PackageId = h.GetObj(evaluated, "PackageId"),
            AssemblyName = h.GetObj(evaluated, "AssemblyName"),
            Version = h.GetObj(evaluated, "Version"),
            OutputType = h.GetObj(evaluated, "OutputType"),
            Sdk = h.Get<string>(evaluated, "Sdk"),
            TargetFrameworks = h.Get<List<string>>(evaluated, "TargetFrameworks"),
            ProjectReferences = h.Get<List<string>>(evaluated, "ProjectReferences").Select(Path.GetFileName),
            PackageReferences = ((IEnumerable)h.GetObj(evaluated, "PackageReferences")!).Cast<object>().Select(p => p.ToString()),
            FrameworkReferences = h.Get<List<string>>(evaluated, "FrameworkReferences"),
            CentralPackageVersions = ((IDictionary)h.GetObj(evaluated, "CentralPackageVersions")!).Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal)
        });

    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-msbuild");
        try
        {
            var repo = CreateRepository(root);
            var projects = Directory.GetFiles(repo, "*.csproj", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

            // Batch evaluation fails because of the unloadable projects; the per-project retry still evaluates every
            // valid project. A missing path and a duplicate are dropped before MSBuild runs.
            var evaluated = RunActionTarget.EvaluateWithRealMsBuild(h, repo,
                projects.Append(Path.Combine(repo, "missing", "Missing.csproj")).Append(projects[0]).ToList(), null);
            string Lib(string id, bool packable = true, string? version = null, string output = "Library", string sdk = "Microsoft.NET.Sdk",
                string tfms = """["net8.0"]""", string projectRefs = "[]", string packageRefs = "[]", string frameworkRefs = "[]",
                bool test = false, string? assembly = null) =>
                $$"""{"IsPackable":{{(packable ? "true" : "false")}},"IsTestProject":{{(test ? "true" : "false")}},"PackageId":"{{id}}","AssemblyName":"{{assembly ?? id}}","Version":{{(version is null ? "null" : $"\"{version}\"")}},"OutputType":"{{output}}","Sdk":"{{sdk}}","TargetFrameworks":{{tfms}},"ProjectReferences":{{projectRefs}},"PackageReferences":{{packageRefs}},"FrameworkReferences":{{frameworkRefs}},"CentralPackageVersions":["Demo.External.Client","MinVer","Newtonsoft.Json"]}""";
            var expected = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Demo.Aspire.csproj"] = Lib("Demo.Aspire.Package", assembly: "Demo.Aspire.Runtime", sdk: "Microsoft.NET.Sdk.Web",
                    packageRefs: """["(Demo.External.Client, 2.5.0)","(Newtonsoft.Json, 12.0.1)","(System.CommandLine, 2.0.0)","(xunit.v3.assert, 4.0.3)","(Demo.Core, 3.0.0)"]""",
                    frameworkRefs: """["Microsoft.AspNetCore.App"]"""),
                ["Demo.Cli.csproj"] = Lib("Demo.Cli", output: "WinExe"),
                ["Demo.Core.csproj"] = Lib("Demo.Core", version: "3.1.0", tfms: """["netstandard2.0","net8.0"]""",
                    packageRefs: """["(Newtonsoft.Json, 13.0.3)","(Unpinned.Package, )","(Net8.Only, )"]"""),
                ["Demo.Default.csproj"] = Lib("Demo.Default", version: "1.0.0"),
                ["Demo.Dynamic.csproj"] = Lib("Demo.Dynamic", packageRefs: """["(Nerdbank.GitVersioning, )"]"""),
                ["Demo.Packed.csproj"] = Lib("Demo.Packed", output: "Exe"),
                ["Demo.Suffixed.csproj"] = Lib("Demo.Suffixed", version: "1.0.0"),
                ["Demo.Tool.csproj"] = Lib("Demo.Tool", packable: false, output: "Exe"),
                ["Demo.Versioned.csproj"] = Lib("Demo.Versioned", version: "1.0.0", packageRefs: """["(MinVer, 6.0.0)"]"""),
                ["Demo.Web.csproj"] = Lib("Demo.Web", packable: false, sdk: "Microsoft.NET.Sdk.Web", projectRefs: """["Demo.Core.csproj"]"""),
                ["Hidden.Lib.csproj"] = Lib("Hidden.Lib", packable: false),
                ["Demo.Core.Tests.csproj"] = Lib("Demo.Core.Tests", packable: false, test: true),
                ["Demo.Spec.csproj"] = Lib("Demo.Spec", packable: false, test: true),
                ["Demo.Helpers.csproj"] = Lib("Demo.Helpers"),
                ["Demo.Element.csproj"] = Lib("Demo.Element"),
            };
            h.Equal(string.Join("|", expected.Keys.OrderBy(k => k, StringComparer.Ordinal)),
                string.Join("|", evaluated.Keys.Cast<string>().Select(Path.GetFileName).OrderBy(k => k, StringComparer.Ordinal)),
                "every evaluable project is evaluated; unloadable and missing projects are omitted");
            foreach (DictionaryEntry entry in evaluated)
            {
                var name = Path.GetFileName((string)entry.Key)!;
                h.Equal(Path.GetFullPath((string)entry.Key), (string)entry.Key, $"{name} is keyed by its full path");
                h.Equal((string)entry.Key, h.Get<string>(entry.Value!, "FullPath"), $"{name} records its full path");
                h.Equal(expected[name], Describe(h, entry.Value!), $"evaluated metadata for {name}");
            }

            // A preferred framework selects the inner build used for TFM-conditional items.
            var core = projects.Single(p => p.EndsWith("Demo.Core.csproj", StringComparison.Ordinal));
            var preferred = RunActionTarget.EvaluateWithRealMsBuild(h, repo, [core], "netstandard2.0");
            h.Contains("""
                "PackageReferences":["(Newtonsoft.Json, 13.0.3)","(Unpinned.Package, )","(NETStandard.Library, 2.0.3)"]
                """, Describe(h, preferred[core]!), "a preferred netstandard2.0 inner build omits the net8.0-only reference and adds the implicit NETStandard.Library");

            // No existing project, or a refused process, yields no evaluated metadata.
            h.Equal(0, RunActionTarget.EvaluateWithRealMsBuild(h, repo, [Path.Combine(repo, "none.csproj")], null).Count, "no existing project is evaluated without MSBuild");
            h.Equal(0, RunActionTarget.EvaluateWithRefusedProcess(h, repo, [core]).Count, "a refused MSBuild process yields no evaluated metadata");

            ExplicitDeclarations(h, root);
            StaticFallbackItemMetadataVersion(h, root);
            if (RunActionTarget.HasInjectedMsBuildRunner(h))
            {
                InjectedRunner(h, root);
                ProjectMetadata(h, root);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Process output that real MSBuild does not produce, reachable once the process runner is injected.
    private static void InjectedRunner(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "runner");
        var a = RunActionTarget.Write(repo, "A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        var b = RunActionTarget.Write(repo, "B/B.csproj", "<Project />");
        var calls = new List<string>();
        IDictionary Evaluate(IReadOnlyList<string> paths, params (int ExitCode, string StdOut)[] responses)
        {
            calls.Clear();
            return RunActionTarget.EvaluateWithRunner(h, repo, paths, null, (arguments, workingDirectory) =>
            {
                h.Equal(repo, workingDirectory, "MSBuild runs from the repository root");
                calls.Add(arguments);
                return responses[Math.Min(calls.Count - 1, responses.Length - 1)];
            });
        }

        h.Equal(0, Evaluate([a, b], (1, ""), (1, "")).Count, "failed batch and empty retry output yield nothing");
        h.Equal(2, calls.Count, "a failed batch over several projects is retried per project");
        h.Contains("-t:CollectAll", calls[0], "the batch collects all projects in parallel");
        h.Contains("-t:CollectPerProject", calls[1], "the retry collects projects one at a time");
        h.Equal(0, Evaluate([a], (1, "")).Count, "a single failed project is not retried");
        h.Equal(1, calls.Count, "a single project is evaluated once");
        h.Equal(0, Evaluate([a, b], (0, "   "), (0, "warnings only")).Count, "retry output without JSON yields nothing");
        h.Equal(0, Evaluate([a], (0, "{}")).Count, "JSON without Items yields nothing");
        h.Equal(0, Evaluate([a], (0, """{ "Items": {} }""")).Count, "JSON without CollectedMeta yields nothing");
        h.Equal(0, Evaluate([a], (0, """{ "Items": { "CollectedMeta": {} } }""")).Count, "a non-array CollectedMeta yields nothing");
        h.Equal(0, Evaluate([a], (0, "{ not json")).Count, "malformed JSON yields nothing");

        string Items(params string[] items) => "MSBuild noise\n{ \"Items\": { \"CollectedMeta\": [" + string.Join(",", items) + "] } }";
        string Json(string value) => JsonSerializer.Serialize(value);
        var missing = Path.Combine(repo, "Gone", "Gone.csproj");
        var evaluated = Evaluate([a, b], (1, "batch failed"), (0, Items(
            "{}",
            """{ "Identity": " " }""",
            $$"""{ "Identity": {{Json(a)}} }""",
            $$"""
            {
              "Identity": {{Json(b)}},
              "IsPackable": "true", "IsTestProject": "true", "OutputType": " Exe ", "PackAsTool": "true",
              "CentralVersions": "=1.0; NoEquals ;A=;B=2.0",
              "PackageRefs": "Plain;=1.0;B;C=3.0;C=4.0",
              "ProjectRefs": "bad\u0000path;{{Json(a)[1..^1]}};{{Json(a)[1..^1]}}",
              "FrameworkRefs": "NoPipe;|true;Implicit|true;Microsoft.NETCore.App|false;Explicit|false;Explicit|false",
              "TargetFramework": "$(Tfm)", "TargetFrameworks": "net8.0;net8.0;net9.0",
              "PackageVersion": "", "Version": "$(Computed)", "VersionSuffix": "",
              "UsingMicrosoftNETSdkWeb": "", "AssemblyName": " ", "PackageId": ""
            }
            """,
            $$"""{ "Identity": {{Json(missing)}}, "IsPackable": "no", "OutputType": "WinExe", "Version": "1.0.0", "VersionSuffix": " " }""")));
        h.Equal(3, evaluated.Count, "items without an identity are skipped");
        h.Equal("""{"IsPackable":true,"IsTestProject":false,"PackageId":null,"AssemblyName":null,"Version":null,"OutputType":null,"Sdk":"Microsoft.NET.Sdk.Web","TargetFrameworks":[],"ProjectReferences":[],"PackageReferences":[],"FrameworkReferences":[],"CentralPackageVersions":[]}""",
            Describe(h, evaluated[a]!), "an item with only an identity defaults every value; the SDK comes from the project file");
        h.Equal("""{"IsPackable":false,"IsTestProject":true,"PackageId":null,"AssemblyName":null,"Version":null,"OutputType":"Exe","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0","net9.0"],"ProjectReferences":["A.csproj"],"PackageReferences":["(Plain, )","(B, 2.0)","(C, 3.0)"],"FrameworkReferences":["NoPipe","Explicit"],"CentralPackageVersions":["B"]}""",
            Describe(h, evaluated[b]!), "malformed entries, implicit frameworks, computed values and duplicates are dropped; a project without an Sdk attribute keeps the default SDK");
        h.Equal("""{"IsPackable":false,"IsTestProject":false,"PackageId":null,"AssemblyName":null,"Version":null,"OutputType":"WinExe","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":[],"ProjectReferences":[],"PackageReferences":[],"FrameworkReferences":[],"CentralPackageVersions":[]}""",
            Describe(h, evaluated[missing]!), "an unreadable project file keeps the default SDK; an unparsable IsPackable on an executable is not packable");
    }

    // Per-project run-action metadata from evaluated values, and the static props reader's ancestor walk.
    private static void ProjectMetadata(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "metadata");
        var project = RunActionTarget.Write(repo, "src/P/P.csproj", "<Project />");
        var props = h.New(RunActionTarget.Model(h, "StaticProjectPropsReader"), repo);
        object Evaluated(string? packageId, string? assemblyName, List<string> tfms) =>
            h.New(RunActionTarget.Model(h, "EvaluatedProjectMetadata"), project, true, false, packageId, assemblyName, "1.2.3", "Library",
                "Microsoft.NET.Sdk", tfms, new List<string>(), new List<(string, string?)>(), new List<string>(), new Dictionary<string, string>());
        string Meta(object info, object evaluated) =>
            RunActionDependenciesTests.DescribeMeta(h, RunActionTarget.Call(h, "CreateProjectMeta", repo, project, info, evaluated, props)!);

        var withPackage = RunActionTarget.ProjectInfo(h, project, "Info.Assembly", ["net6.0"], false, "Info.Package");
        h.Contains("\"AssemblyName\":\"Info.Assembly\",\"PackageId\":\"Info.Package\"", Meta(withPackage, Evaluated(null, null, [])),
            "missing evaluated names fall back to the project file's names");
        h.Contains("\"TargetFrameworks\":[\"net6.0\"]", Meta(withPackage, Evaluated(null, null, [])), "missing evaluated frameworks fall back to declared frameworks");
        var withoutPackage = RunActionTarget.ProjectInfo(h, project, "Info.Assembly", [], false, " ");
        h.Contains("\"AssemblyName\":\"Eval.Assembly\",\"PackageId\":\"Eval.Assembly\"", Meta(withoutPackage, Evaluated(null, "Eval.Assembly", ["net8.0"])),
            "a blank declared package id falls back to the evaluated assembly name");

        List<string> Chain(object reader, string start) => (List<string>)h.InvokeInstance(reader, "GetAncestorChain", start)!;
        h.Equal(3, Chain(props, Path.GetDirectoryName(project)!).Count, "the ancestor chain stops at the repository root");
        h.Equal(0, Chain(props, root).Count, "a directory outside the repository has no ancestor chain");
        var driveProps = h.New(RunActionTarget.Model(h, "StaticProjectPropsReader"), Path.GetPathRoot(project)!);
        var driveChain = Chain(driveProps, Path.GetDirectoryName(project)!);
        h.Equal(Path.GetPathRoot(project), driveChain[0], "a filesystem-root repository walks until the directory chain ends");
    }

    // Regression: in the static fallback, a PackageReference <Version> child is item metadata and must not become the project's version.
    private static void StaticFallbackItemMetadataVersion(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "item-metadata");
        var props = h.New(RunActionTarget.Model(h, "StaticProjectPropsReader"), repo);
        string Meta(string projectXml)
        {
            var project = RunActionTarget.Write(repo, "src/P/P.csproj", projectXml);
            var info = RunActionTarget.ProjectInfo(h, project, "P", ["net8.0"], false);
            return RunActionDependenciesTests.DescribeMeta(h, RunActionTarget.Call(h, "CreateProjectMeta", repo, project, info, null, props)!);
        }

        var declared = Meta("""
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><Version>2.0.0</Version></PropertyGroup>
              <ItemGroup><PackageReference Include="Pkg.Element"><Version>4.5.6</Version></PackageReference></ItemGroup>
            </Project>
            """);
        h.Contains("\"Version\":\"2.0.0\"", declared, "a PackageReference Version child does not overwrite the declared project version");
        h.Contains("(Pkg.Element, 4.5.6)", declared, "the PackageReference Version child remains the package reference version");

        var undeclared = Meta("""
            <Project Sdk="Does.Not.Exist.Sdk">
              <ItemGroup><PackageReference Include="Pkg.Element"><Version>4.5.6</Version></PackageReference></ItemGroup>
            </Project>
            """);
        h.Contains("\"Version\":null", undeclared, "item metadata alone leaves the project version unset");
        h.Contains("(Pkg.Element, 4.5.6)", undeclared, "the PackageReference Version child is still read without a project version");
    }

    private static void ExplicitDeclarations(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "declarations");
        bool Declares(string path) => (bool)RunActionTarget.Call(h, "FileDeclaresExplicitVersion", path)!;
        h.False(Declares(Path.Combine(repo, "missing.props")), "missing file declares no version");
        h.False(Declares(RunActionTarget.Write(repo, "broken.props", "<Project>")), "malformed file declares no version");
        h.False(Declares(RunActionTarget.Write(repo, "blank.props", "<Project><PropertyGroup><Version> </Version><Version>2.0.0</Version></PropertyGroup></Project>")),
            "blank and non-1.0.0 versions are not explicit 1.0.0 declarations");
        h.True(Declares(RunActionTarget.Write(repo, "one.props", "<Project><PropertyGroup><PackageVersion> 1.0.0 </PackageVersion></PropertyGroup></Project>")), "PackageVersion 1.0.0 is explicit");
        h.True(Declares(RunActionTarget.Write(repo, "prefix.props", "<Project><PropertyGroup><VersionPrefix>$(Base)</VersionPrefix></PropertyGroup></Project>")), "computed VersionPrefix is explicit");

        var project = RunActionTarget.Write(repo, "a/b/P.csproj", "<Project />");
        bool Explicit(string path, bool dynamic) => (bool)RunActionTarget.Call(h, "HasExplicitProjectVersionDeclaration", path, repo, dynamic)!;
        h.False(Explicit(project, false), "no declaration anywhere");
        RunActionTarget.Write(repo, "a/Directory.Build.targets", "<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>");
        h.True(Explicit(project, false), "ancestor Directory.Build.targets declares the version");
        h.False(Explicit(project, true), "dynamic versioning only accepts the project file itself");
        var declared = RunActionTarget.Write(repo, "c/Q.csproj", "<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>");
        h.True(Explicit(declared, true), "dynamic versioning accepts a project-file declaration");
        h.True(Explicit(declared, false), "a project-file declaration is explicit");
        RunActionTarget.Write(repo, "d/Directory.Build.props", "<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>");
        h.True(Explicit(RunActionTarget.Write(repo, "d/R.csproj", "<Project />"), false), "ancestor Directory.Build.props declares the version");
        h.False(Explicit(RunActionTarget.Write(root, "outside/S.csproj", "<Project />"), false), "projects outside the repository have no ancestor declarations");
        var undeclared = RunActionTarget.Write(repo, "e/U.csproj", "<Project />");
        h.True(RunActionTarget.Call(h, "HasExplicitProjectVersionDeclaration", undeclared, Path.GetPathRoot(undeclared)!, false) is bool,
            "a filesystem-root repository walks until the directory chain ends");

        bool Packable(string path) => (bool)RunActionTarget.Call(h, "HasExplicitPackableTrue", path, repo)!;
        const string conditional = "Condition=\"'$(X)' == 'y'\"";
        h.True(Packable(RunActionTarget.Write(repo, "p1/P.csproj", $"<Project><PropertyGroup {conditional}><IsPackable> TRUE </IsPackable></PropertyGroup></Project>")),
            "conditional IsPackable true in the project file counts");
        h.False(Packable(RunActionTarget.Write(repo, "p2/P.csproj", "<Project><PropertyGroup><IsPackable>false</IsPackable></PropertyGroup></Project>")), "IsPackable false does not count");
        h.False(Packable(RunActionTarget.Write(repo, "p3/P.csproj", "<Project>")), "malformed project does not count");
        RunActionTarget.Write(repo, "p4/Directory.Build.props", $"<Project><PropertyGroup {conditional}><IsPackable>true</IsPackable></PropertyGroup></Project>");
        h.False(Packable(RunActionTarget.Write(repo, "p4/P.csproj", "<Project />")), "conditional IsPackable in Directory.Build.props does not count");
        RunActionTarget.Write(repo, "p5/Directory.Build.targets", "<Project><PropertyGroup><IsPackable>true</IsPackable></PropertyGroup></Project>");
        h.True(Packable(RunActionTarget.Write(repo, "p5/P.csproj", "<Project />")), "unconditional IsPackable in Directory.Build.targets counts");
        RunActionTarget.Write(repo, "p6/Directory.Build.props", "<Project><PropertyGroup><IsPackable>true</IsPackable></PropertyGroup></Project>");
        h.True(Packable(RunActionTarget.Write(repo, "p6/P.csproj", "<Project />")), "unconditional IsPackable in Directory.Build.props counts");
        h.False(Packable(RunActionTarget.Write(root, "outside/T.csproj", "<Project />")), "projects outside the repository have no ancestor declarations");
        var unpackable = RunActionTarget.Write(repo, "p7/P.csproj", "<Project />");
        h.True(RunActionTarget.Call(h, "HasExplicitPackableTrue", unpackable, Path.GetPathRoot(unpackable)!) is bool,
            "a filesystem-root repository walks until the directory chain ends");
    }
}
