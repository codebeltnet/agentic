using System.Collections;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Wave 7A API model and project discovery unit tests (no dotnet build processes): HasRootStrongNameKey,
// DiscoverProjects, ResolveCsprojGlobPatterns, FindAssembly, FindAssembliesForDiscovery, DiscoverApi over
// Roslyn-emitted assemblies (classic extensions, C# 14 extension blocks, multi-TFM, corrupt DLL, missing
// dependency ReflectionTypeLoadException), and every reflection classification/formatting helper.
internal static class ApiModelDiscoveryTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-apimodel");
        try
        {
            StrongNameKeyCheck(h, root);
            ScopedBuildReportsUnavailableTempDirectory(h, root);
            ProjectDiscoveryAndGlobs(h, root);
            AssemblyLocationAndDiscoveryList(h, root);
            ReflectionHelpersAndTargets(h, root);
            BuildBackedDiscoverApi(h, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void ScopedBuildReportsUnavailableTempDirectory(DocfxTestHost h, string root)
    {
        var blockingFile = RunActionTarget.Write(root, "unavailable-temp", "A file cannot hold the generated solution.");
        var project = ScopeTarget.Project(h, Path.Combine(root, "Demo.csproj"), "Demo");
        var variable = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, blockingFile);
            // Windows service accounts can have a system-managed temp path that ignores TMP.
            if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), blockingFile, StringComparison.Ordinal))
            {
                Console.WriteLine("The host overrides the temporary-directory setting. The scoped build failure runs on Linux.");
                return;
            }

            var (ok, output) = ((bool, string))ApiDiscoveryTarget.Call(h, "BuildDocfxProjects",
                RunActionTarget.ProjectInfoList(h, project), root, "Release", false, 1, null)!;
            h.False(ok, "a scoped API build fails before starting MSBuild when its solution cannot be written");
            h.Contains("Unable to prepare a scoped build solution", output, "the preparation error preserves its context");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    private static void StrongNameKeyCheck(DocfxTestHost h, string root)
    {
        var emptyDir = Path.Combine(root, "no-snk");
        Directory.CreateDirectory(emptyDir);
        h.False((bool)ApiDiscoveryTarget.Call(h, "HasRootStrongNameKey", emptyDir)!, "directory without .snk returns false");

        RunActionTarget.Write(emptyDir, "key.snk", "snk");
        h.True((bool)ApiDiscoveryTarget.Call(h, "HasRootStrongNameKey", emptyDir)!, "directory with root .snk returns true");
        h.False((bool)ApiDiscoveryTarget.Call(h, "HasRootStrongNameKey", Path.Combine(root, "does-not-exist"))!,
            "non-existent directory is caught and returns false");
    }

    private static void ProjectDiscoveryAndGlobs(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "proj-disc");
        var libA = RunActionTarget.Write(repo, "src/LibA/LibA.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var libB = RunActionTarget.Write(repo, "src/LibB/LibB.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var testP = RunActionTarget.Write(repo, "test/LibA.Tests/LibA.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        RunActionTarget.Write(repo, "src/Exact/Exact.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        RunActionTarget.Write(repo, "src/Exact/Readme.txt", "not a csproj");

        // 1. Unreadable / invalid JSON
        var badJson = RunActionTarget.Write(repo, "bad/docfx.json", "{ invalid");
        var rBad = h.New("Report");
        var pBad = (IList)ApiDiscoveryTarget.Call(h, "DiscoverProjects", badJson, Path.GetDirectoryName(badJson)!, rBad)!;
        h.Equal(0, pBad.Count, "invalid docfx.json returns empty project list");
        h.Equal(1, ((IList)h.GetObj(rBad, "Errors")!).Count, "invalid docfx.json records PROJECT_DISCOVERY_FAILED");

        // 2. Missing metadata property
        var noMeta = RunActionTarget.Write(repo, "nometa/docfx.json", "{}");
        var rNoMeta = h.New("Report");
        var pNoMeta = (IList)ApiDiscoveryTarget.Call(h, "DiscoverProjects", noMeta, Path.GetDirectoryName(noMeta)!, rNoMeta)!;
        h.Equal(0, pNoMeta.Count, "docfx.json without metadata returns empty list");
        h.Equal(1, ((IList)h.GetObj(rNoMeta, "Errors")!).Count, "missing metadata records PROJECT_DISCOVERY_FAILED");

        // 3. Metadata resolves zero projects (also tests skipped non-object / missing-src entries and empty patterns)
        var emptyMeta = RunActionTarget.Write(repo, "empty/docfx.json", """
        {
          "metadata": [
            "ignored-string",
            { "dest": "no-src" },
            { "src": [{ "files": ["", "nope/**/*.csproj"], "exclude": [""] }] }
          ]
        }
        """);
        var rEmpty = h.New("Report");
        var pEmpty = (IList)ApiDiscoveryTarget.Call(h, "DiscoverProjects", emptyMeta, Path.GetDirectoryName(emptyMeta)!, rEmpty)!;
        h.Equal(0, pEmpty.Count, "zero matched projects returns empty list");
        h.Equal(1, ((IList)h.GetObj(rEmpty, "Errors")!).Count, "zero matched projects records PROJECT_DISCOVERY_FAILED");

        // 4. Full discovery: default dest + custom dest + merging same dest + string src + object src + properties (string & non-string) + exclude + duplicate dedup + exact file path!
        var docfx = RunActionTarget.Write(repo, ".docfx/docfx.json", """
        {
          "metadata": [
            {
              "src": [
                "../src/LibA/LibA.csproj",
                {
                  "src": "..",
                  "files": ["src/**/*.csproj", "src/Exact/Exact.csproj", "src/Exact/Readme.txt"],
                  "exclude": ["**/LibB.csproj"]
                }
              ],
              "properties": { "TargetFramework": "net10.0", "NumericProp": 5 }
            },
            {
              "dest": "api",
              "src": [{ "src": "..", "files": ["src/LibA/LibA.csproj"] }]
            },
            {
              "dest": "api-extra",
              "src": [{ "src": "..", "files": ["src/LibB/LibB.csproj", "test/**/*.csproj"], "exclude": ["test/**"] }]
            }
          ]
        }
        """);
        var report = h.New("Report");
        var args = new object?[] { docfx, Path.GetDirectoryName(docfx)!, report, null };
        var projects = ((IEnumerable)ApiDiscoveryTarget.CallWithOut(h, "DiscoverProjects", args)!).Cast<object>().ToList();
        var groups = ((IEnumerable)args[3]!).Cast<object>().ToList();

        h.Equal(3, projects.Count, "discovers Exact, LibA, LibB with dedup and test exclusion");
        h.Equal(2, groups.Count, "merges duplicate 'api' destinations and preserves 'api-extra'");
        h.False(projects.Any(p => string.Equals(h.Get<string>(p, "Path"), testP, StringComparison.OrdinalIgnoreCase)),
            "excluded test project is omitted");
        h.True(projects.Any(p => string.Equals(h.Get<string>(p, "Path"), libA, StringComparison.OrdinalIgnoreCase)), "LibA discovered");
        h.True(projects.Any(p => string.Equals(h.Get<string>(p, "Path"), libB, StringComparison.OrdinalIgnoreCase)), "LibB discovered");

        // An ordinary exact path is found by enumerating its existing parent.
        var exactHit = ((IEnumerable<string>)ApiDiscoveryTarget.Call(h, "ResolveCsprojGlobPatterns",
            repo, (IEnumerable<string>)["src/Exact/Exact.csproj"], (IEnumerable<string>)[])!).ToList();
        h.Equal(1, exactHit.Count, "an exact .csproj path resolves from its parent directory");

        var exactExcluded = ((IEnumerable<string>)ApiDiscoveryTarget.Call(h, "ResolveCsprojGlobPatterns",
            repo, (IEnumerable<string>)["src/Exact/Exact.csproj"], (IEnumerable<string>)["**/Exact.csproj"])!).ToList();
        h.Equal(0, exactExcluded.Count, "exact .csproj path respects exclude patterns");

        var exactNonCsproj = ((IEnumerable<string>)ApiDiscoveryTarget.Call(h, "ResolveCsprojGlobPatterns",
            repo, (IEnumerable<string>)["src/Exact/Readme.txt", "src/Exact/Missing.csproj"], (IEnumerable<string>)[])!).ToList();
        h.Equal(0, exactNonCsproj.Count, "exact non-.csproj and missing files yield nothing");

        var fallbackPath = "src/Absent/[literal]/../../Exact/Exact.csproj";
        var fallback = (IEnumerable<string>)ApiDiscoveryTarget.Call(h, "ResolveCsprojGlobPatterns",
            repo, (IEnumerable<string>)[fallbackPath], Array.Empty<string>())!;
        h.Equal(Path.Combine(repo, "src", "Exact", "Exact.csproj"), fallback.Single(),
            "an exact path can normalize outside the missing glob search prefix");
        var excludedFallback = (IEnumerable<string>)ApiDiscoveryTarget.Call(h, "ResolveCsprojGlobPatterns",
            repo, (IEnumerable<string>)[fallbackPath], (IEnumerable<string>)["**/Exact.csproj"])!;
        h.Equal(0, excludedFallback.Count(), "the exact-path fallback honors the normalized exclusion");
        var nonProjectFallback = (IEnumerable<string>)ApiDiscoveryTarget.Call(h, "ResolveCsprojGlobPatterns",
            repo, (IEnumerable<string>)[fallbackPath.Replace("Exact.csproj", "Readme.txt")], Array.Empty<string>())!;
        h.Equal(0, nonProjectFallback.Count(), "an exact-path fallback still requires a project extension");
    }

    private static void AssemblyLocationAndDiscoveryList(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "find-asm");
        var projPath = RunActionTarget.Write(repo, "src/Multi/Multi.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup></Project>");
        var projFallbackPath = RunActionTarget.Write(repo, "src/Fallback/Fallback.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        var projMissingPath = RunActionTarget.Write(repo, "src/Missing/Missing.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

        var multi = RunActionTarget.ProjectInfo(h, projPath, "Multi", ["net10.0", "netstandard2.0"], false);
        var fallback = RunActionTarget.ProjectInfo(h, projFallbackPath, "Fallback", ["net8.0"], false);
        var missing = RunActionTarget.ProjectInfo(h, projMissingPath, "Missing", ["net10.0"], false);

        // Create both bin and obj/ref assemblies; ref/ should win over regular output!
        var binNet10 = RunActionTarget.Write(repo, "src/Multi/bin/Release/net10.0/Multi.dll", "bin10");
        var refNet10 = RunActionTarget.Write(repo, "src/Multi/obj/Release/net10.0/ref/Multi.dll", "ref10");
        var binNs20 = RunActionTarget.Write(repo, "src/Multi/bin/Release/netstandard2.0/Multi.dll", "bin20");
        var fallbackDll = RunActionTarget.Write(repo, "src/Fallback/bin/Release/net9.0/Fallback.dll", "fb9");

        h.Equal(refNet10, (string?)ApiDiscoveryTarget.Call(h, "FindAssembly", multi, "Release", "net10.0"),
            "FindAssembly prefers ref/ assembly over regular bin output");
        h.Equal(binNs20, (string?)ApiDiscoveryTarget.Call(h, "FindAssembly", multi, "Release", "netstandard2.0"),
            "FindAssembly returns regular output when no ref/ exists");
        h.Equal(null, (string?)ApiDiscoveryTarget.Call(h, "FindAssembly", missing, "Release", "net10.0"),
            "FindAssembly returns null when bin and obj do not exist");
        h.True(File.Exists(binNet10), "regular bin output exists alongside ref");

        // Explicit framework
        var explicitList = (IList)ApiDiscoveryTarget.Call(h, "FindAssembliesForDiscovery",
            RunActionTarget.ProjectInfoList(h, multi, multi, missing), repo, "Release", "net10.0")!;
        h.Equal(1, explicitList.Count, "explicit framework deduplicates identical assembly paths and skips missing");
        h.Equal(refNet10, h.Get<string>(explicitList[0]!, "AssemblyPath"), "explicit framework picks ref assembly");

        // All TFMs + fallback when declared TFM output does not exist
        var allList = (IList)ApiDiscoveryTarget.Call(h, "FindAssembliesForDiscovery",
            RunActionTarget.ProjectInfoList(h, multi, fallback, missing), repo, "Release", null)!;
        h.Equal(3, allList.Count, "discovers both TFMs for Multi plus fallback DLL for Fallback");
        var fbItem = allList.Cast<object>().Single(x => h.Get<string>(x, "AssemblyPath") == fallbackDll);
        h.Equal("net9.0", h.Get<string>(fbItem, "TargetFramework"), "fallback infers framework from assembly path");
    }

    private static void ReflectionHelpersAndTargets(DocfxTestHost h, string root)
    {
        var r = new RoslynTestHelper(h.Assembly);
        var asmPath = ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(root, "refl", "SampleApi.dll"), """
        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;

        public class GlobalType { }

        namespace Sample.Api
        {
            public interface IContract { }
            public abstract class AbstractBase { }
            public struct ValuePoint { }
            public enum Color { Red }

            public class Concrete<T>
            {
                public class NestedPublic { }
                private class NestedPrivate { }
            }

            internal class InternalOuter
            {
                public class NestedInsideInternal { }
            }

            public class NonStaticWithMarker
            {
                public sealed class SyntheticFake { }
            }

            public static class ClassicExtensions
            {
                public static string Shout(this string text) => text;
                public static T FirstOrDefaultEx<T>(this T[] items, IList<T> list) => items[0];
                public static void Touch(this ref ValuePoint point) { }
                public static void NotAnExtension(string s) { }
                public static int Prop { get; }
            }

            public static class ModernExtensions
            {
                extension(string value)
                {
                    public string Whisper() => value;
                }
            }
        }
        """);

        var asm = Assembly.Load(File.ReadAllBytes(asmPath));
        var concreteType = asm.GetType("Sample.Api.Concrete`1")!;
        var nestedPublic = asm.GetType("Sample.Api.Concrete`1+NestedPublic")!;
        var nestedPrivate = asm.GetType("Sample.Api.Concrete`1+NestedPrivate")!;
        var internalOuter = asm.GetType("Sample.Api.InternalOuter")!;
        var nestedInInternal = asm.GetType("Sample.Api.InternalOuter+NestedInsideInternal")!;
        var iface = asm.GetType("Sample.Api.IContract")!;
        var abs = asm.GetType("Sample.Api.AbstractBase")!;
        var classicExt = asm.GetType("Sample.Api.ClassicExtensions")!;
        var modernExt = asm.GetType("Sample.Api.ModernExtensions")!;
        var synthContainer = asm.GetTypes().First(t => t.DeclaringType == modernExt && t.Name.Contains("<G>$", StringComparison.Ordinal));
        var shout = classicExt.GetMethod("Shout")!;
        var genericExt = classicExt.GetMethod("FirstOrDefaultEx")!;
        var refExt = classicExt.GetMethod("Touch")!;
        var notExt = classicExt.GetMethod("NotAnExtension")!;

        // SimpleTypeName, TypeUid, MethodUid, MethodDisplayName, ExtensionReceiverDisplayName
        h.Equal("Concrete", (string)ApiDiscoveryTarget.Call(h, "SimpleTypeName", concreteType)!, "SimpleTypeName strips generic backtick");
        h.Equal("ValuePoint", (string)ApiDiscoveryTarget.Call(h, "SimpleTypeName", asm.GetType("Sample.Api.ValuePoint")!)!, "SimpleTypeName preserves non-generic name");
        h.Equal("Sample.Api.Concrete`1.NestedPublic", (string?)ApiDiscoveryTarget.Call(h, "TypeUid", nestedPublic), "TypeUid replaces '+' with '.'");
        h.Equal(null, (string?)ApiDiscoveryTarget.Call(h, "TypeUid", concreteType.GetGenericArguments()[0]), "TypeUid returns null for generic parameter");
        h.Equal("Sample.Api.ClassicExtensions.Shout(System.String)",
            (string)ApiDiscoveryTarget.Call(h, "MethodUid", "Sample.Api.ClassicExtensions", shout)!, "non-generic MethodUid");
        h.Contains("FirstOrDefaultEx``1(",
            (string)ApiDiscoveryTarget.Call(h, "MethodUid", "Sample.Api.ClassicExtensions", genericExt)!, "generic MethodUid uses double-backtick arity");
        h.Equal("Shout", (string)ApiDiscoveryTarget.Call(h, "MethodDisplayName", shout)!, "non-generic MethodDisplayName");
        h.Equal("FirstOrDefaultEx<T>", (string)ApiDiscoveryTarget.Call(h, "MethodDisplayName", genericExt)!, "generic MethodDisplayName");

        h.Equal("T[]", (string)ApiDiscoveryTarget.Call(h, "ExtensionReceiverDisplayName", genericExt.GetParameters()[0].ParameterType)!,
            "ExtensionReceiverDisplayName unwraps Array + GenericParameter");
        h.Equal("ValuePoint", (string)ApiDiscoveryTarget.Call(h, "ExtensionReceiverDisplayName", refExt.GetParameters()[0].ParameterType)!,
            "ExtensionReceiverDisplayName unwraps ByRef");
        h.Equal("IList<T>", (string)ApiDiscoveryTarget.Call(h, "ExtensionReceiverDisplayName", genericExt.GetParameters()[1].ParameterType)!,
            "ExtensionReceiverDisplayName formats generic types");
        h.Equal("String", (string)ApiDiscoveryTarget.Call(h, "ExtensionReceiverDisplayName", typeof(string))!,
            "ExtensionReceiverDisplayName formats plain types");

        // IsExternallyVisible & IsExampleRequiredType
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsExternallyVisible", concreteType)!, "public top-level type is visible");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsExternallyVisible", internalOuter)!, "internal top-level type is not visible");
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsExternallyVisible", nestedPublic)!, "nested public inside public is visible");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsExternallyVisible", nestedPrivate)!, "nested private is not visible");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsExternallyVisible", nestedInInternal)!, "nested public inside internal is not visible");

        h.False((bool)ApiDiscoveryTarget.Call(h, "IsExampleRequiredType", iface)!, "interface is not required");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsExampleRequiredType", abs)!, "abstract class is not required");
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsExampleRequiredType", classicExt)!, "static class is required");
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsExampleRequiredType", concreteType)!, "concrete class is required");
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsExampleRequiredType", asm.GetType("Sample.Api.ValuePoint")!)!, "struct is required");

        // IsSyntheticExtensionBlockContainer & DocumentedApiOwnerType & HasExtensionAttribute
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", synthContainer)!, "detects real Roslyn C# 14 extension container");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", nestedPublic)!, "normal nested type is not synthetic container");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", concreteType)!, "top-level type is not synthetic container");
        h.Equal(modernExt, (Type)ApiDiscoveryTarget.Call(h, "DocumentedApiOwnerType", synthContainer)!, "DocumentedApiOwnerType unwraps to static owner class");
        h.Equal(concreteType, (Type)ApiDiscoveryTarget.Call(h, "DocumentedApiOwnerType", concreteType)!, "DocumentedApiOwnerType preserves ordinary type");
        h.True((bool)ApiDiscoveryTarget.Call(h, "HasExtensionAttribute", shout)!, "classic extension has ExtensionAttribute");
        h.False((bool)ApiDiscoveryTarget.Call(h, "HasExtensionAttribute", notExt)!, "normal method has no ExtensionAttribute");

        // CollectApiTargets & CollectExtensionMethods (including duplicate dedup, generic parameter null TypeUid, non-class skip, zero-param skip)
        var ns = h.New("NamespaceInfo", "Sample.Api");
        ApiDiscoveryTarget.Call(h, "CollectApiTargets", concreteType.GetGenericArguments()[0], ns);
        ApiDiscoveryTarget.Call(h, "CollectApiTargets", concreteType, ns);
        ApiDiscoveryTarget.Call(h, "CollectApiTargets", concreteType, ns);
        ApiDiscoveryTarget.Call(h, "CollectApiTargets", classicExt, ns);
        ApiDiscoveryTarget.Call(h, "CollectApiTargets", classicExt, ns);
        ApiDiscoveryTarget.Call(h, "CollectApiTargets", synthContainer, ns);

        ApiDiscoveryTarget.Call(h, "CollectExtensionMethods", asm.GetType("Sample.Api.ValuePoint")!, ns);
        ApiDiscoveryTarget.Call(h, "CollectExtensionMethods", internalOuter, ns);
        ApiDiscoveryTarget.Call(h, "CollectExtensionMethods", classicExt, ns);
        ApiDiscoveryTarget.Call(h, "CollectExtensionMethods", classicExt, ns);

        var targets = ((IEnumerable)h.GetObj(ns, "RequiredExampleTargets")!).Cast<object>().Select(t => h.Get<string>(t, "Uid")).ToList();
        var exts = ((IEnumerable)h.GetObj(ns, "ExtensionMethods")!).Cast<object>().Select(e => h.Get<string>(e, "MethodName")).ToList();
        h.True(targets.Contains("Sample.Api.Concrete`1"), "CollectApiTargets registers concrete type");
        h.True(targets.Contains("Sample.Api.ClassicExtensions.Shout(System.String)"), "CollectApiTargets registers classic extension");
        h.True(exts.Contains("Shout") && exts.Contains("FirstOrDefaultEx") && exts.Contains("Touch"),
            "CollectExtensionMethods records valid extensions");

        // Synthetic TypeDelegator edge cases: non-static/non-class/internal synthetic container owners,
        // nested synthetic containers, throwing GetMethods / GetCustomAttributesData / IsNested, and
        // CollectExtensionMethods defensive checks (non-static, non-public, zero-param).
        var structType = asm.GetType("Sample.Api.ValuePoint")!;
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", new FakeNestedType(typeof(object), "<G>$12345678", structType))!,
            "synthetic container inside struct is rejected");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", new FakeNestedType(typeof(object), "<G>$12345678", concreteType))!,
            "synthetic container inside non-abstract class is rejected");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", new FakeNestedType(typeof(object), "<G>$12345678", abs))!,
            "synthetic container inside non-sealed abstract class is rejected");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", new FakeNestedType(typeof(object), "<G>$12345678", internalOuter))!,
            "synthetic container inside non-public class is rejected");
        var doubleNestedSynth = new FakeNestedType(typeof(object), "<G>$87654321", synthContainer);
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsSyntheticExtensionBlockContainer", doubleNestedSynth)!,
            "doubly nested synthetic container resolves to static public owner");

        var throwingType = new ThrowingMethodsType(concreteType);
        ApiDiscoveryTarget.Call(h, "CollectApiTargets", throwingType, ns);
        ApiDiscoveryTarget.Call(h, "CollectExtensionMethods", throwingType, ns);
        h.False((bool)ApiDiscoveryTarget.Call(h, "HasExtensionAttribute", new ThrowingAttributesMember(shout))!,
            "HasExtensionAttribute swallows attribute inspection exceptions");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsExternallyVisible", new ThrowingVisibilityType(concreteType))!,
            "IsExternallyVisible swallows reflection exceptions");

        var customMethodsType = new CustomMethodsType(classicExt, [
            new FakeMethodInfo(shout, MethodAttributes.Public), // non-static
            new FakeMethodInfo(shout, MethodAttributes.Private | MethodAttributes.Static), // non-public
            new FakeMethodInfo(shout, MethodAttributes.Public | MethodAttributes.Static, zeroParams: true) // zero-param [Extension]
        ]);
        ApiDiscoveryTarget.Call(h, "CollectExtensionMethods", customMethodsType, ns);
        h.Equal(3, ((IList)h.GetObj(ns, "ExtensionMethods")!).Count,
            "non-static, non-public, and zero-parameter methods are ignored by CollectExtensionMethods");
    }

    private sealed class FakeNestedType(Type inner, string name, Type declaringType) : TypeDelegator(inner)
    {
        public override string Name => name;
        public override Type DeclaringType => declaringType;
        protected override TypeAttributes GetAttributeFlagsImpl() => TypeAttributes.NestedPublic | TypeAttributes.Sealed;
    }

    private sealed class ThrowingMethodsType(Type inner) : TypeDelegator(inner)
    {
        public override MethodInfo[] GetMethods(BindingFlags bindingAttr) => throw new FileNotFoundException("missing dep");
    }

    private sealed class ThrowingVisibilityType(Type inner) : TypeDelegator(inner)
    {
        protected override TypeAttributes GetAttributeFlagsImpl() => throw new FileNotFoundException("missing dep");
    }

    private sealed class ThrowingAttributesMember(MethodInfo inner) : MethodInfo
    {
        public override IList<CustomAttributeData> GetCustomAttributesData() => throw new FileNotFoundException("missing attr");
        public override ICustomAttributeProvider ReturnTypeCustomAttributes => inner.ReturnTypeCustomAttributes;
        public override MethodAttributes Attributes => inner.Attributes;
        public override RuntimeMethodHandle MethodHandle => inner.MethodHandle;
        public override Type? DeclaringType => inner.DeclaringType;
        public override string Name => inner.Name;
        public override Type? ReflectedType => inner.ReflectedType;
        public override MethodInfo GetBaseDefinition() => inner.GetBaseDefinition();
        public override object[] GetCustomAttributes(bool inherit) => [];
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => [];
        public override MethodImplAttributes GetMethodImplementationFlags() => inner.GetMethodImplementationFlags();
        public override ParameterInfo[] GetParameters() => inner.GetParameters();
        public override object? Invoke(object? obj, BindingFlags invokeAttr, Binder? binder, object?[]? parameters, System.Globalization.CultureInfo? culture) => null;
        public override bool IsDefined(Type attributeType, bool inherit) => false;
    }

    private sealed class CustomMethodsType(Type inner, MethodInfo[] methods) : TypeDelegator(inner)
    {
        public override MethodInfo[] GetMethods(BindingFlags bindingAttr) => methods;
    }

    private sealed class FakeMethodInfo(MethodInfo inner, MethodAttributes attrs, bool zeroParams = false) : MethodInfo
    {
        public override IList<CustomAttributeData> GetCustomAttributesData() => inner.GetCustomAttributesData();
        public override ICustomAttributeProvider ReturnTypeCustomAttributes => inner.ReturnTypeCustomAttributes;
        public override MethodAttributes Attributes => attrs;
        public override RuntimeMethodHandle MethodHandle => inner.MethodHandle;
        public override Type? DeclaringType => inner.DeclaringType;
        public override string Name => inner.Name;
        public override Type? ReflectedType => inner.ReflectedType;
        public override MethodInfo GetBaseDefinition() => inner.GetBaseDefinition();
        public override object[] GetCustomAttributes(bool inherit) => [];
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => [];
        public override MethodImplAttributes GetMethodImplementationFlags() => inner.GetMethodImplementationFlags();
        public override ParameterInfo[] GetParameters() => zeroParams ? [] : inner.GetParameters();
        public override object? Invoke(object? obj, BindingFlags invokeAttr, Binder? binder, object?[]? parameters, System.Globalization.CultureInfo? culture) => null;
        public override bool IsDefined(Type attributeType, bool inherit) => false;
    }

    private static void BuildBackedDiscoverApi(DocfxTestHost h, string root)
    {
        var r = new RoslynTestHelper(h.Assembly);
        var repo = Path.Combine(root, "disc-api");

        // 1. Empty assembly list -> empty model
        var emptyReport = h.New("Report");
        var emptyArgs = new object?[] { RunActionTarget.ProjectInfoList(h), repo, "Release", null, emptyReport, null };
        var emptyModel = ApiDiscoveryTarget.CallWithOut(h, "DiscoverApi", emptyArgs)!;
        h.Equal(0, ((IList)h.GetObj(emptyModel, "Namespaces")!).Count, "no assemblies yields empty ApiModel");

        // 2. Multi-TFM + C# 14 extension block + corrupt DLL + ReflectionTypeLoadException assembly + null-framework fallback
        var depPath = ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(root, "ephemeral", "MissingDep.dll"),
            "namespace MissingDep; public class DepBase {}");
        var pGoodPath = RunActionTarget.Write(repo, "src/Good/Good.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks></PropertyGroup></Project>");
        var pCorruptPath = RunActionTarget.Write(repo, "src/Corrupt/Corrupt.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var pPartialPath = RunActionTarget.Write(repo, "src/Partial/Partial.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var pNoTfmPath = RunActionTarget.Write(repo, "src/NoTfm/NoTfm.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var moduleProject = RunActionTarget.Write(repo, "src/MissingModule/MissingModule.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

        ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(repo, "src", "Good", "bin", "Release", "net10.0", "Good.dll"), """
        public class GlobalSkipped { }
        namespace Acme.Good
        {
            internal class InternalSkipped { }
            public class Widget { }
            public static class WidgetExtensions
            {
                public static string Tag(this Widget w) => "ok";
                extension(Widget w)
                {
                    public string ModernTag() => "m";
                }
            }
        }
        """, assemblyName: "Good");

        ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(repo, "src", "Good", "bin", "Release", "netstandard2.0", "Good.dll"), """
        namespace Acme.Good
        {
            public class Widget { }
            public class LegacyOnly { }
        }
        """, assemblyName: "Good");

        // Corrupt assembly -> mlc.LoadFromAssemblyPath catch
        RunActionTarget.Write(repo, "src/Corrupt/bin/Release/net10.0/Corrupt.dll", "not-a-valid-pe");

        // The metadata loader can enumerate types without resolving missing parameter types.
        ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(repo, "src", "Partial", "bin", "Release", "net10.0", "Partial.dll"), """
        namespace Acme.Partial
        {
            public class HealthyType { }
            public class UsesDep { public void Accept(MissingDep.DepBase dep) { } }
        }
        """, extraRefPaths: [depPath], assemblyName: "Partial");
        File.Delete(depPath);

        // The manifest loads successfully, but GetTypes must open the missing linked module.
        // Keep this assembly before NoTfm in discovery order to verify recovery across projects.
        var moduleDll = Path.Combine(repo, "src", "MissingModule", "bin", "Release", "net10.0", "MissingModule.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(moduleDll)!);
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("MissingModule.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("MissingModule"), new Version(1, 0), default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddAssemblyFile(metadata.GetOrAddString("Missing.netmodule"), default, containsMetadata: true);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var peBytes = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(peBytes);
        using (var stream = File.Create(moduleDll))
        {
            peBytes.WriteContentTo(stream);
        }

        // No-TFM output directly under bin/Release -> exercises bucketFramework == null
        ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(repo, "src", "NoTfm", "bin", "Release", "NoTfm.dll"), """
        namespace Acme.NoTfm
        {
            public class Plain { }
        }
        """, assemblyName: "NoTfm");

        var pGood = RunActionTarget.ProjectInfo(h, pGoodPath, "Good", ["net10.0", "netstandard2.0"], false);
        var pCorrupt = RunActionTarget.ProjectInfo(h, pCorruptPath, "Corrupt", ["net10.0"], false);
        var pPartial = RunActionTarget.ProjectInfo(h, pPartialPath, "Partial", ["net10.0"], false);
        var pNoTfm = RunActionTarget.ProjectInfo(h, pNoTfmPath, "NoTfm", [], false);
        var pMissingModule = RunActionTarget.ProjectInfo(h, moduleProject, "MissingModule", ["net10.0"], false);

        var report = h.New("Report");
        var discArgs = new object?[] { RunActionTarget.ProjectInfoList(h, pGood, pCorrupt, pPartial, pMissingModule, pNoTfm), repo, "Release", null, report, null };
        var model = ApiDiscoveryTarget.CallWithOut(h, "DiscoverApi", discArgs)!;
        var discoveredTfms = (List<string>)discArgs[5]!;
        var targets = ((IEnumerable)h.GetObj(model, "RequiredExampleTargets")!).Cast<object>()
            .Select(t => h.Get<string>(t, "Uid")).ToList();
        var warnings = ((IEnumerable)h.GetObj(report, "Warnings")!).Cast<object>()
            .Select(w => h.Get<string>(w, "Code")).ToList();

        h.Equal("net10.0,netstandard2.0", string.Join(",", discoveredTfms), "discovers sorted multi-TFM list");
        h.True(targets.Contains("Acme.Good.Widget"), "discovers net10.0 type");
        h.True(targets.Contains("Acme.Good.LegacyOnly"), "consolidates netstandard2.0-only type");
        h.True(targets.Contains("Acme.Partial.HealthyType"), "a missing dependency used in a signature leaves healthy types discoverable");
        h.True(targets.Contains("Acme.NoTfm.Plain"), "discovery continues to a valid assembly after a missing linked module");
        h.True(warnings.Contains("DOCFX_EXTENSION_BLOCK_UNSUPPORTED"), "C# 14 extension block warning is emitted from reflection discovery");
    }
}
