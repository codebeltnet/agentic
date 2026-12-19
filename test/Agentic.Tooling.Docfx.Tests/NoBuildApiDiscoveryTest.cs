using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxNoBuildApiDiscovery;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// No-build API discovery: the YAML-versus-source-scan choice, DocFX YAML (metadata destinations, toc skip, type kinds, static extension
/// containers, C# 14 extension blocks, namespace and parent fallbacks), the source scanner (file-scoped, same-line, next-line and unpaired
/// block namespaces; types, delegates, extension methods and blocks), and the shared namespace-model helpers.
/// </summary>
public sealed class NoBuildApiDiscoveryTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    private static List<string> WarningCodes(Report report) => report.Warnings.Select(d => d.Code).ToList();

    private static List<string> Targets(ApiModel model) => model.RequiredExampleTargets.Select(t => t.Uid).ToList();

    [Fact]
    public void NamespaceHelpers_ShouldDeduplicateTargetsAndExtensionMethods()
    {
        var ns = new NamespaceInfo("Acme.Core");
        DocfxApiModelDiscovery.AddTypeUid(ns, "");
        DocfxApiModelDiscovery.AddTypeUid(ns, "Acme.Core.Widget");
        DocfxApiModelDiscovery.AddTypeTarget(ns, "Acme.Core.Widget", "Acme.Core", "Widget");
        DocfxApiModelDiscovery.AddTypeTarget(ns, "Acme.Core.Widget", "Acme.Core", "Widget");
        Assert.Single(ns.RequiredExampleTargets);

        DocfxApiModelDiscovery.AddExtensionTarget(ns, "Acme.Core.Ext.Ping(System.String)", "Acme.Core", "Ping", "Acme.Core.Ext");
        DocfxApiModelDiscovery.AddExtensionTarget(ns, "Acme.Core.Ext.Ping(System.String)", "Acme.Core", "Ping", "Acme.Core.Ext");
        Assert.Equal(2, ns.RequiredExampleTargets.Count);

        DocfxApiModelDiscovery.AddExtensionMethod(ns, "Ping", "Ping", "String", "Ext");
        DocfxApiModelDiscovery.AddExtensionMethod(ns, "Ping", "Ping", "String", "Ext");
        Assert.Single(ns.ExtensionMethods);
    }

    [Fact]
    public void DiscoverApiFromYaml_ShouldReturnNullWithoutNamespacedTypes()
    {
        var docfx = _temp.Write(".docfx/docfx.json", """
            {
              "metadata": [
                { "src": [{ "files": ["src/**/*.csproj"], "src": ".." }], "dest": "api-missing" },
                { "src": [{ "files": ["src/**/*.csproj"], "src": ".." }], "dest": "api" }
              ]
            }
            """);
        var ws = DocfxModels.DiscoveryWorkspace(_temp.Path, docfx, Path.GetDirectoryName(docfx)!);
        _temp.Write(".docfx/api/toc.yml", "- uid: Acme\n");

        Assert.Null(DiscoverApiFromYaml(ws, new Report())); // only toc.yml
        _temp.Write(".docfx/api/Empty.yml", """
            ### YamlMime:ManagedReference
            items:
            - uid: GlobalOnly
              type: Class
              syntax:
                content: public class GlobalOnly
            - uid: Acme.Prop
              type: Property
            """);
        Assert.Null(DiscoverApiFromYaml(ws, new Report()));
    }

    [Fact]
    public void DiscoverApiFromYaml_ShouldPromoteConcreteTypesAndExtensionContainers()
    {
        var docfx = _temp.Write(".docfx/docfx.json", """{ "metadata": [{ "src": [{ "files": ["src/**/*.csproj"], "src": ".." }], "dest": "api" }] }""");
        var ws = DocfxModels.DiscoveryWorkspace(_temp.Path, docfx, Path.GetDirectoryName(docfx)!);
        _temp.Write(".docfx/api/Acme.yml", """
            ### YamlMime:ManagedReference
            items:
            - uid: Acme.NoTypeItem
              namespace: Acme.Core
            - uid: Acme.Core.Widget
              type: Class
              namespace: Acme.Core
              syntax:
                content: public class Widget
            - uid: Acme.Core.BaseWidget
              type: Class
              namespace: Acme.Core
              syntax:
                content: public abstract class BaseWidget
            - uid: Acme.Core.InferredStruct
              type: Struct
              syntax:
                content: public struct InferredStruct
            - uid: Acme.Core.StaticEmpty
              type: Class
              namespace: Acme.Core
              syntax:
                content: public static class StaticEmpty
            - uid: Acme.Core.StringExtensions
              type: Class
              namespace: Acme.Core
              syntax:
                content: public static class StringExtensions
            - uid: Acme.Core.StringExtensions.Normal
              type: Method
              parent: Acme.Core.StringExtensions
              namespace: Acme.Core
              syntax:
                content: public static void Normal(string value)
            - uid: Acme.Core.StringExtensions.Shout(System.String)
              type: Method
              parent: Acme.Core.StringExtensions
              namespace: Acme.Core
              syntax:
                content: public static string Shout(this string value)
            - uid: Acme.Core.OrphanExtensions.Whisper(System.String)
              type: Method
              namespace: Acme.Core
              syntax:
                content: public static string Whisper(this string value)
            - uid: Acme.Other.InferredExt.Echo(System.String)
              type: Method
              syntax:
                content: public static string Echo(this string value)
            - uid: NoDotMethod
              type: Method
              syntax:
                content: public static string Bad(this string value)
            - uid: NoNamespaceType.BadExt(System.String)
              type: Method
              parent: NoNamespaceType
              syntax:
                content: public static string BadExt(this string value)
            - uid: Acme.Modern.BlockExtensions
              type: Class
              namespace: Acme.Modern
              syntax:
                content: public static class BlockExtensions
            - uid: Acme.Modern.BlockExtensions.<G>$12345678
              type: Class
              namespace: Acme.Modern
              syntax:
                content: public sealed class <G>$12345678
            - uid: Acme.Modern.BlockExtensions.<G>$12345678.ModernOp(System.String)
              type: Method
              parent: Acme.Modern.BlockExtensions.<G>$12345678
              namespace: Acme.Modern
              syntax:
                content: public static string ModernOp(this string value)
            """);
        var report = new Report();

        var model = DiscoverApiFromYaml(ws, report)!;
        var targets = Targets(model);

        Assert.Equal(3, model.Namespaces.Count); // Acme.Core, Acme.Other, Acme.Modern
        Assert.Contains("Acme.Core.Widget", targets);
        Assert.DoesNotContain("Acme.Core.BaseWidget", targets); // abstract
        Assert.Contains("Acme.Core.InferredStruct", targets); // inferred namespace
        Assert.DoesNotContain("Acme.Core.StaticEmpty", targets); // static without extensions
        Assert.Contains("Acme.Core.StringExtensions", targets);
        Assert.Contains("Acme.Core.StringExtensions.Shout(System.String)", targets);
        Assert.Contains("Acme.Modern.BlockExtensions", targets); // C# 14 extension block container owner
        Assert.Contains("DOCFX_EXTENSION_BLOCK_UNSUPPORTED", WarningCodes(report));
    }

    [Fact]
    public void DiscoverApiFromSource_ShouldScanTopLevelPublicTypesInEveryNamespaceForm()
    {
        var project = _temp.Write("src/Demo/Demo.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        _temp.Write("src/Demo/FileScoped.cs", """
            using System;

            namespace Demo.FileScoped;

            public class Alpha<T, U>
            {
                public class NestedIgnored { }
            }

            internal class InternalIgnored { }
            public abstract class AbstractIgnored { }
            public struct Point { }
            public enum Mode { Fast }
            public record Summary(string Name);
            public record struct Tag(int Id);
            public delegate TResult Mapper<in TIn, out TResult>(TIn input);
            public delegate void SimpleCallback();

            public static class StringExtensions
            {
                public static string TrimPlus(this string input) => input.Trim();
                public static string PlainHelper(string input) => input;
            }

            public static class EmptyFactory
            {
                public static int Answer() => 42;
            }

            extension(string text)
            {
                public int WordCount => text.Length;
            }
            """);
        _temp.Write("src/Demo/SameLineBlock.cs", "namespace Demo.SameLine {\n    public class SameLineType { }\n}\n");
        _temp.Write("src/Demo/NextLineBlock.cs", "namespace Demo.NextLine\n// comment before opening brace\n{\n    public sealed class NextLineType { }\n}\n");
        _temp.Write("src/Demo/UnpairedBlock.cs", "namespace Demo.Unpaired\n// missing opening brace on purpose\n");
        var docfx = _temp.Write(".docfx/docfx.json", """{"metadata":[{"src":[{"files":["src/**/*.csproj"],"src":".."}]}]}""");
        var ws = DocfxModels.DiscoveryWorkspace(_temp.Path, docfx, Path.GetDirectoryName(docfx)!, new ProjectInfo(project, "Demo", ["net10.0"], false, null));
        var locked = _temp.Write("src/Demo/Locked.cs", "namespace Demo.Locked; public class Unreadable {}");
        var report = new Report();

        ApiModel model;
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            model = DiscoverApiFromSource(ws, report);
        }
        var targets = Targets(model);
        var warnings = WarningCodes(report);

        Assert.DoesNotContain("Demo.Locked.Unreadable", targets); // an unreadable file does not stop its neighbors
        Assert.Contains("Demo.FileScoped.Alpha`2", targets);
        Assert.DoesNotContain("Demo.FileScoped.NestedIgnored", targets);
        Assert.DoesNotContain("Demo.FileScoped.InternalIgnored", targets);
        Assert.DoesNotContain("Demo.FileScoped.AbstractIgnored", targets);
        Assert.Contains("Demo.FileScoped.Point", targets);
        Assert.Contains("Demo.FileScoped.Summary", targets);
        Assert.Contains("Demo.FileScoped.Tag", targets);
        Assert.Contains("Demo.FileScoped.Mapper`2", targets);
        Assert.Contains("Demo.FileScoped.SimpleCallback", targets);
        Assert.Contains("Demo.FileScoped.StringExtensions", targets);
        Assert.Contains("Demo.FileScoped.StringExtensions.TrimPlus", targets);
        Assert.Contains("Demo.FileScoped.EmptyFactory", targets);
        Assert.Contains("Demo.SameLine.SameLineType", targets);
        Assert.Contains("Demo.NextLine.NextLineType", targets);
        Assert.Contains("API_MODEL_SOURCE_SCANNER_INCOMPLETE", warnings); // the unpaired block namespace
        Assert.Contains("DOCFX_EXTENSION_BLOCK_UNSUPPORTED", warnings); // the source extension(...) block
    }

    [Fact]
    public void BuildNoBuildApiModel_ShouldPreferYamlAndFallBackToTheSourceScan()
    {
        var project = _temp.Write("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        _temp.Write("src/App/Thing.cs", "namespace App;\npublic class Thing {}\n");
        var docfx = _temp.Write(".docfx/docfx.json", """{"metadata":[{"src":[{"files":["src/**/*.csproj"],"src":".."}],"dest":"api"}]}""");
        var ws = DocfxModels.DiscoveryWorkspace(_temp.Path, docfx, Path.GetDirectoryName(docfx)!, new ProjectInfo(project, "App", ["net10.0"], false, null));
        var fallbackReport = new Report();

        var fallback = BuildNoBuildApiModel(ws, fallbackReport, out var fallbackSource);
        Assert.Equal(ApiModelSource.SourceScan, fallbackSource);
        Assert.Contains("API_MODEL_SOURCE_SCANNER_LIMITED", WarningCodes(fallbackReport));
        Assert.Single(fallback.Namespaces);

        _temp.Write(".docfx/api/App.yml", """
            ### YamlMime:ManagedReference
            items:
            - uid: App.Thing
              type: Class
              namespace: App
              syntax:
                content: public class Thing
            """);
        var yamlReport = new Report();
        var yaml = BuildNoBuildApiModel(ws, yamlReport, out var yamlSource);
        Assert.Equal(ApiModelSource.DocfxYaml, yamlSource);
        Assert.DoesNotContain("API_MODEL_SOURCE_SCANNER_LIMITED", WarningCodes(yamlReport));
        Assert.Single(yaml.Namespaces);
    }
}
