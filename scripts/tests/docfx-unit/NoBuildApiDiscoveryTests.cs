using System.Collections;

// Wave 7A no-build API discovery unit tests: BuildNoBuildApiModel (YAML vs source-scan fallback),
// DiscoverApiFromYaml (metadata destinations, toc skip, type kinds, static extension containers, C# 14
// extension blocks, namespace/parent fallbacks), DiscoverApiFromSource, ScanSourceFile (file-scoped,
// same-line, next-line, and unpaired block namespaces; types, delegates, extension methods, extension blocks),
// and the shared namespace-model helpers.
internal static class NoBuildApiDiscoveryTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-nobuild");
        try
        {
            NamespaceHelperDedup(h);
            YamlDiscovery(h, root);
            SourceDiscoveryAndScanner(h, root);
            BuildNoBuildSelection(h, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static List<string> WarningCodes(DocfxTestHost h, object report) =>
        ((IEnumerable)h.GetObj(report, "Warnings")!).Cast<object>().Select(d => h.Get<string>(d, "Code")).ToList();

    private static void NamespaceHelperDedup(DocfxTestHost h)
    {
        var nsInfoType = h.Type("NamespaceInfo");
        var ns = h.New(nsInfoType, "Acme.Core");
        ApiDiscoveryTarget.Call(h, "AddTypeUid", ns, "");
        ApiDiscoveryTarget.Call(h, "AddTypeUid", ns, "Acme.Core.Widget");
        ApiDiscoveryTarget.Call(h, "AddTypeTarget", ns, "Acme.Core.Widget", "Acme.Core", "Widget");
        ApiDiscoveryTarget.Call(h, "AddTypeTarget", ns, "Acme.Core.Widget", "Acme.Core", "Widget");
        h.Equal(1, ((IList)h.GetObj(ns, "RequiredExampleTargets")!).Count, "AddTypeTarget deduplicates targets");

        ApiDiscoveryTarget.Call(h, "AddExtensionTarget", ns, "Acme.Core.Ext.Ping(System.String)", "Acme.Core", "Ping", "Acme.Core.Ext");
        ApiDiscoveryTarget.Call(h, "AddExtensionTarget", ns, "Acme.Core.Ext.Ping(System.String)", "Acme.Core", "Ping", "Acme.Core.Ext");
        h.Equal(2, ((IList)h.GetObj(ns, "RequiredExampleTargets")!).Count, "AddExtensionTarget deduplicates targets");

        ApiDiscoveryTarget.Call(h, "AddExtensionMethod", ns, "Ping", "Ping", "String", "Ext");
        ApiDiscoveryTarget.Call(h, "AddExtensionMethod", ns, "Ping", "Ping", "String", "Ext");
        h.Equal(1, ((IList)h.GetObj(ns, "ExtensionMethods")!).Count, "AddExtensionMethod deduplicates extension methods");
    }

    private static void YamlDiscovery(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "yaml-repo");
        var docfxPath = RunActionTarget.Write(repo, ".docfx/docfx.json", """
        {
          "metadata": [
            { "src": [{ "files": ["src/**/*.csproj"], "src": ".." }], "dest": "api-missing" },
            { "src": [{ "files": ["src/**/*.csproj"], "src": ".." }], "dest": "api" }
          ]
        }
        """);
        var docfxDir = Path.GetDirectoryName(docfxPath)!;
        var ws = ApiDiscoveryTarget.NewWorkspace(h, repo, docfxPath, docfxDir, RunActionTarget.ProjectInfoList(h));

        // No YAML files yet (only toc.yml inside api/) -> returns null.
        RunActionTarget.Write(repo, ".docfx/api/toc.yml", "- uid: Acme\n");
        var report0 = h.New("Report");
        h.Equal(null, ApiDiscoveryTarget.Call(h, "DiscoverApiFromYaml", ws, report0), "only toc.yml yields null model");

        // YAML with no valid type namespaces -> returns null.
        var emptyYaml = RunActionTarget.Write(repo, ".docfx/api/Empty.yml", """
        ### YamlMime:ManagedReference
        items:
        - uid: GlobalOnly
          type: Class
          syntax:
            content: public class GlobalOnly
        - uid: Acme.Prop
          type: Property
        """);
        h.Equal(null, ApiDiscoveryTarget.Call(h, "DiscoverApiFromYaml", ws, report0), "YAML with no namespaced types yields null");
        File.Delete(emptyYaml);

        // Rich YAML: class, abstract class, static class with & without extensions, inferred namespace,
        // non-extension method, extension with explicit parent vs inferred declaring type, extension with
        // missing declaring type, extension with missing namespace, and C# 14 synthetic extension block container.
        RunActionTarget.Write(repo, ".docfx/api/Acme.yml", """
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

        var report = h.New("Report");
        var model = ApiDiscoveryTarget.Call(h, "DiscoverApiFromYaml", ws, report)!;
        var namespaces = ((IEnumerable)h.GetObj(model, "Namespaces")!).Cast<object>().ToList();
        var targets = ((IEnumerable)h.GetObj(model, "RequiredExampleTargets")!).Cast<object>()
            .Select(t => h.Get<string>(t, "Uid")).ToList();

        h.Equal(3, namespaces.Count, "YAML discovers Acme.Core, Acme.Other, and Acme.Modern");
        h.True(targets.Contains("Acme.Core.Widget"), "concrete class is a required target");
        h.False(targets.Contains("Acme.Core.BaseWidget"), "abstract class is excluded from required targets");
        h.True(targets.Contains("Acme.Core.InferredStruct"), "struct with inferred namespace is discovered");
        h.False(targets.Contains("Acme.Core.StaticEmpty"), "static class without extensions is not promoted");
        h.True(targets.Contains("Acme.Core.StringExtensions"), "static class with extension methods is promoted to required target");
        h.True(targets.Contains("Acme.Core.StringExtensions.Shout(System.String)"), "extension method target is added");
        h.True(targets.Contains("Acme.Modern.BlockExtensions"), "C# 14 extension block container owner is promoted");
        h.Contains("DOCFX_EXTENSION_BLOCK_UNSUPPORTED", string.Join(",", WarningCodes(h, report)),
            "C# 14 extension block emits DOCFX_EXTENSION_BLOCK_UNSUPPORTED warning");
    }

    private static void SourceDiscoveryAndScanner(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "src-repo");
        var projPath = RunActionTarget.Write(repo, "src/Demo/Demo.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        RunActionTarget.Write(repo, "src/Demo/FileScoped.cs", """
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

        RunActionTarget.Write(repo, "src/Demo/SameLineBlock.cs", """
        namespace Demo.SameLine {
            public class SameLineType { }
        }
        """);

        RunActionTarget.Write(repo, "src/Demo/NextLineBlock.cs", """
        namespace Demo.NextLine
        // comment before opening brace
        {
            public sealed class NextLineType { }
        }
        """);

        RunActionTarget.Write(repo, "src/Demo/UnpairedBlock.cs", """
        namespace Demo.Unpaired
        // missing opening brace on purpose
        """);

        var proj = RunActionTarget.ProjectInfo(h, projPath, "Demo", ["net10.0"], false);
        var docfxPath = RunActionTarget.Write(repo, ".docfx/docfx.json", """{"metadata":[{"src":[{"files":["src/**/*.csproj"],"src":".."}]}]}""");
        var ws = ApiDiscoveryTarget.NewWorkspace(h, repo, docfxPath, Path.GetDirectoryName(docfxPath)!,
            RunActionTarget.ProjectInfoList(h, proj));

        var locked = RunActionTarget.Write(repo, "src/Demo/Locked.cs", "namespace Demo.Locked; public class Unreadable {}");
        using var exclusive = File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var report = h.New("Report");
        var model = ApiDiscoveryTarget.Call(h, "DiscoverApiFromSource", ws, report)!;
        var targets = ((IEnumerable)h.GetObj(model, "RequiredExampleTargets")!).Cast<object>()
            .Select(t => h.Get<string>(t, "Uid")).ToList();
        var warnings = WarningCodes(h, report);

        h.False(targets.Contains("Demo.Locked.Unreadable"), "an unreadable source file does not prevent scanning its neighbors");
        h.True(targets.Contains("Demo.FileScoped.Alpha`2"), "generic class UID includes arity");
        h.False(targets.Contains("Demo.FileScoped.NestedIgnored"), "nested class is ignored by top-level scan");
        h.False(targets.Contains("Demo.FileScoped.InternalIgnored"), "internal class is ignored");
        h.False(targets.Contains("Demo.FileScoped.AbstractIgnored"), "abstract class is ignored");
        h.True(targets.Contains("Demo.FileScoped.Point"), "struct is discovered");
        h.True(targets.Contains("Demo.FileScoped.Summary"), "record is discovered");
        h.True(targets.Contains("Demo.FileScoped.Tag"), "record struct is discovered");
        h.True(targets.Contains("Demo.FileScoped.Mapper`2"), "generic delegate is discovered");
        h.True(targets.Contains("Demo.FileScoped.SimpleCallback"), "non-generic delegate is discovered");
        h.True(targets.Contains("Demo.FileScoped.StringExtensions"), "static extension container is discovered");
        h.True(targets.Contains("Demo.FileScoped.StringExtensions.TrimPlus"), "classic extension method is discovered");
        h.True(targets.Contains("Demo.FileScoped.EmptyFactory"), "non-extension static class is discovered");
        h.True(targets.Contains("Demo.SameLine.SameLineType"), "same-line block namespace type is discovered");
        h.True(targets.Contains("Demo.NextLine.NextLineType"), "next-line block namespace type is discovered");
        h.True(warnings.Contains("API_MODEL_SOURCE_SCANNER_INCOMPLETE"), "unpaired block namespace warns");
        h.True(warnings.Contains("DOCFX_EXTENSION_BLOCK_UNSUPPORTED"), "source extension(...) block warns");
    }

    private static void BuildNoBuildSelection(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "select-repo");
        var projPath = RunActionTarget.Write(repo, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        RunActionTarget.Write(repo, "src/App/Thing.cs", "namespace App;\npublic class Thing {}\n");
        var docfxPath = RunActionTarget.Write(repo, ".docfx/docfx.json", """{"metadata":[{"src":[{"files":["src/**/*.csproj"],"src":".."}],"dest":"api"}]}""");
        var proj = RunActionTarget.ProjectInfo(h, projPath, "App", ["net10.0"], false);
        var ws = ApiDiscoveryTarget.NewWorkspace(h, repo, docfxPath, Path.GetDirectoryName(docfxPath)!,
            RunActionTarget.ProjectInfoList(h, proj));

        // Without YAML -> falls back to SourceScan and warns.
        var reportFallback = h.New("Report");
        var args1 = new object?[] { ws, reportFallback, null };
        var model1 = ApiDiscoveryTarget.CallWithOut(h, "BuildNoBuildApiModel", args1)!;
        h.Equal("SourceScan", args1[2]!.ToString(), "missing YAML falls back to SourceScan");
        h.True(WarningCodes(h, reportFallback).Contains("API_MODEL_SOURCE_SCANNER_LIMITED"), "SourceScan emits limited warning");
        h.Equal(1, ((IList)h.GetObj(model1, "Namespaces")!).Count, "SourceScan discovers App namespace");

        // With YAML -> prefers DocfxYaml and does not emit source-scanner warning.
        RunActionTarget.Write(repo, ".docfx/api/App.yml", """
        ### YamlMime:ManagedReference
        items:
        - uid: App.Thing
          type: Class
          namespace: App
          syntax:
            content: public class Thing
        """);
        var reportYaml = h.New("Report");
        var args2 = new object?[] { ws, reportYaml, null };
        var model2 = ApiDiscoveryTarget.CallWithOut(h, "BuildNoBuildApiModel", args2)!;
        h.Equal("DocfxYaml", args2[2]!.ToString(), "existing YAML selects DocfxYaml");
        h.False(WarningCodes(h, reportYaml).Contains("API_MODEL_SOURCE_SCANNER_LIMITED"), "DocfxYaml emits no source-scanner warning");
        h.Equal(1, ((IList)h.GetObj(model2, "Namespaces")!).Count, "DocfxYaml discovers App namespace");
    }
}
