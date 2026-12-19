using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiModelDiscovery;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Project discovery from docfx.json metadata, assembly location per target framework, the reflection classification and
/// formatting helpers, and build-backed API discovery over emitted assemblies. No test starts a dotnet build.
/// </summary>
public sealed class ApiModelDiscoveryTest(ITestOutputHelper output) : Test(output)
{
    private const string Sdk = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";

    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    [Fact]
    public void HasRootStrongNameKey_ShouldDetectARootKeyAndTolerateAMissingDirectory()
    {
        var directory = _temp.Combine("no-snk");
        Directory.CreateDirectory(directory);

        Assert.False(HasRootStrongNameKey(directory));
        _temp.Write("no-snk/key.snk", "snk");
        Assert.True(HasRootStrongNameKey(directory));
        Assert.False(HasRootStrongNameKey(_temp.Combine("does-not-exist")));
    }

    [Theory]
    [InlineData("{ invalid")] // unreadable JSON
    [InlineData("{}")] // no metadata property
    [InlineData("""{"metadata":["ignored-string",{"dest":"no-src"},{"src":[{"files":["","nope/**/*.csproj"],"exclude":[""]}]}]}""")] // nothing matches
    public void DiscoverProjects_ShouldReportAConfigurationThatDiscoversNothing(string json)
    {
        var docfx = _temp.Write("bad/docfx.json", json);
        var report = new Report();

        Assert.Empty(DiscoverProjects(docfx, Path.GetDirectoryName(docfx)!, report));
        Assert.Single(report.Errors);
    }

    private string ProjectRepository()
    {
        _temp.Write("repo/src/LibA/LibA.csproj", Sdk);
        _temp.Write("repo/src/LibB/LibB.csproj", Sdk);
        _temp.Write("repo/test/LibA.Tests/LibA.Tests.csproj", Sdk);
        _temp.Write("repo/src/Exact/Exact.csproj", Sdk);
        _temp.Write("repo/src/Exact/Readme.txt", "not a csproj");
        return _temp.Combine("repo");
    }

    [Fact]
    public void DiscoverProjects_ShouldMergeDestinationsDeduplicateAndExclude()
    {
        var repo = ProjectRepository();
        var docfx = _temp.Write("repo/.docfx/docfx.json", """
            {
              "metadata": [
                {
                  "src": ["../src/LibA/LibA.csproj", {"src": "..", "files": ["src/**/*.csproj", "src/Exact/Exact.csproj", "src/Exact/Readme.txt"], "exclude": ["**/LibB.csproj"]}],
                  "properties": {"TargetFramework": "net10.0", "NumericProp": 5}
                },
                {"dest": "api", "src": [{"src": "..", "files": ["src/LibA/LibA.csproj"]}]},
                {"dest": "api-extra", "src": [{"src": "..", "files": ["src/LibB/LibB.csproj", "test/**/*.csproj"], "exclude": ["test/**"]}]}
              ]
            }
            """);

        var projects = DiscoverProjects(docfx, Path.GetDirectoryName(docfx)!, new Report(), out var groups);

        Assert.Equal(["src/Exact/Exact.csproj", "src/LibA/LibA.csproj", "src/LibB/LibB.csproj"],
            projects.Select(p => Path.GetRelativePath(repo, p.Path).Replace('\\', '/')).Order(StringComparer.Ordinal)); // the excluded test project is omitted
        Assert.Equal(2, groups.Count); // the default and explicit 'api' destinations merge
    }

    [Theory]
    [InlineData("src/Exact/Exact.csproj", "", "src/Exact/Exact.csproj")] // found from its existing parent
    [InlineData("src/Exact/Exact.csproj", "**/Exact.csproj", "")]
    [InlineData("src/Exact/Readme.txt|src/Exact/Missing.csproj", "", "")]
    [InlineData("src/Absent/[literal]/../../Exact/Exact.csproj", "", "src/Exact/Exact.csproj")] // normalizes outside the missing glob prefix
    [InlineData("src/Absent/[literal]/../../Exact/Exact.csproj", "**/Exact.csproj", "")]
    [InlineData("src/Absent/[literal]/../../Exact/Readme.txt", "", "")] // the fallback still requires a project extension
    public void ResolveCsprojGlobPatterns_ShouldResolveExactPaths(string patterns, string excludes, string expected)
    {
        var repo = ProjectRepository();

        var resolved = ResolveCsprojGlobPatterns(repo, patterns.Split('|'), excludes.Length == 0 ? [] : [excludes]);

        Assert.Equal(expected, string.Join(",", resolved.Select(p => Path.GetRelativePath(repo, p).Replace('\\', '/'))));
    }

    private static ProjectInfo Project(string path, string assemblyName, params string[] frameworks) => new(path, assemblyName, [.. frameworks], false);

    [Fact]
    public void FindAssembly_ShouldPreferTheReferenceAssembly()
    {
        var multi = Project(_temp.Write("repo/src/Multi/Multi.csproj", Sdk), "Multi", "net10.0", "netstandard2.0");
        _temp.Write("repo/src/Multi/bin/Release/net10.0/Multi.dll", "bin10");
        var reference = _temp.Write("repo/src/Multi/obj/Release/net10.0/ref/Multi.dll", "ref10");
        var regular = _temp.Write("repo/src/Multi/bin/Release/netstandard2.0/Multi.dll", "bin20");

        Assert.Equal(reference, FindAssembly(multi, "Release", "net10.0"));
        Assert.Equal(regular, FindAssembly(multi, "Release", "netstandard2.0"));
        Assert.Null(FindAssembly(Project(_temp.Write("repo/src/Missing/Missing.csproj", Sdk), "Missing", "net10.0"), "Release", "net10.0"));
    }

    [Fact]
    public void FindAssembliesForDiscovery_ShouldDeduplicateAndFallBackToAnyBuiltFramework()
    {
        var repo = _temp.Combine("repo");
        var multi = Project(_temp.Write("repo/src/Multi/Multi.csproj", Sdk), "Multi", "net10.0", "netstandard2.0");
        var fallback = Project(_temp.Write("repo/src/Fallback/Fallback.csproj", Sdk), "Fallback", "net8.0");
        var missing = Project(_temp.Write("repo/src/Missing/Missing.csproj", Sdk), "Missing", "net10.0");
        var reference = _temp.Write("repo/src/Multi/obj/Release/net10.0/ref/Multi.dll", "ref10");
        _temp.Write("repo/src/Multi/bin/Release/netstandard2.0/Multi.dll", "bin20");
        var fallbackDll = _temp.Write("repo/src/Fallback/bin/Release/net9.0/Fallback.dll", "fb9");

        var explicitFramework = FindAssembliesForDiscovery([multi, multi, missing], repo, "Release", "net10.0");
        var all = FindAssembliesForDiscovery([multi, fallback, missing], repo, "Release", null);

        Assert.Equal(reference, Assert.Single(explicitFramework).AssemblyPath);
        Assert.Equal(3, all.Count);
        Assert.Equal("net9.0", all.Single(x => x.AssemblyPath == fallbackDll).TargetFramework); // inferred from the path
    }

    private static readonly Lazy<Assembly> Sample = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), "agentic-docfx-tests-sample-" + Guid.NewGuid().ToString("N")[..12], "SampleApi.dll");
        try
        {
            return Assembly.Load(File.ReadAllBytes(TestCompilation.EmitLibrary(path, "SampleApi", """
                using System.Collections.Generic;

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
                """)));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    });

    private static Type T(string name) => Sample.Value.GetType("Sample.Api." + name, throwOnError: true)!;

    private static Type SyntheticContainer => Sample.Value.GetTypes().First(t => t.DeclaringType == T("ModernExtensions") && t.Name.Contains("<G>$", StringComparison.Ordinal));

    private static MethodInfo Extension(string name) => T("ClassicExtensions").GetMethod(name)!;

    [Fact]
    public void TypeAndMethodNames_ShouldFollowDocfxUidConventions()
    {
        var generic = Extension("FirstOrDefaultEx");

        Assert.Equal("Concrete", SimpleTypeName(T("Concrete`1")));
        Assert.Equal("ValuePoint", SimpleTypeName(T("ValuePoint")));
        Assert.Equal("Sample.Api.Concrete`1.NestedPublic", TypeUid(T("Concrete`1+NestedPublic")));
        Assert.Null(TypeUid(T("Concrete`1").GetGenericArguments()[0]));
        Assert.Equal("Sample.Api.ClassicExtensions.Shout(System.String)", MethodUid("Sample.Api.ClassicExtensions", Extension("Shout")));
        Assert.Contains("FirstOrDefaultEx``1(", MethodUid("Sample.Api.ClassicExtensions", generic), StringComparison.Ordinal);
        Assert.Equal("Shout", MethodDisplayName(Extension("Shout")));
        Assert.Equal("FirstOrDefaultEx<T>", MethodDisplayName(generic));
        Assert.Equal("T[]", ExtensionReceiverDisplayName(generic.GetParameters()[0].ParameterType));
        Assert.Equal("ValuePoint", ExtensionReceiverDisplayName(Extension("Touch").GetParameters()[0].ParameterType)); // by-ref unwrapped
        Assert.Equal("IList<T>", ExtensionReceiverDisplayName(generic.GetParameters()[1].ParameterType));
        Assert.Equal("String", ExtensionReceiverDisplayName(typeof(string)));
    }

    [Theory]
    [InlineData("Concrete`1", true)]
    [InlineData("InternalOuter", false)]
    [InlineData("Concrete`1+NestedPublic", true)]
    [InlineData("Concrete`1+NestedPrivate", false)]
    [InlineData("InternalOuter+NestedInsideInternal", false)]
    public void IsExternallyVisible_ShouldRequireEveryEnclosingTypeToBePublic(string type, bool expected)
    {
        Assert.Equal(expected, IsExternallyVisible(T(type)));
    }

    [Theory]
    [InlineData("IContract", false)]
    [InlineData("AbstractBase", false)]
    [InlineData("ClassicExtensions", true)]
    [InlineData("Concrete`1", true)]
    [InlineData("ValuePoint", true)]
    public void IsExampleRequiredType_ShouldExcludeInterfacesAndAbstractClasses(string type, bool expected)
    {
        Assert.Equal(expected, IsExampleRequiredType(T(type)));
    }

    [Fact]
    public void ExtensionBlocks_ShouldBeUnwrappedToTheirStaticOwner()
    {
        Assert.True(IsSyntheticExtensionBlockContainer(SyntheticContainer));
        Assert.False(IsSyntheticExtensionBlockContainer(T("Concrete`1+NestedPublic")));
        Assert.False(IsSyntheticExtensionBlockContainer(T("Concrete`1")));
        Assert.Equal(T("ModernExtensions"), DocumentedApiOwnerType(SyntheticContainer));
        Assert.Equal(T("Concrete`1"), DocumentedApiOwnerType(T("Concrete`1")));
        Assert.True(HasExtensionAttribute(Extension("Shout")));
        Assert.False(HasExtensionAttribute(Extension("NotAnExtension")));
    }

    [Theory]
    [InlineData("ValuePoint", false)] // a struct owner
    [InlineData("Concrete`1", false)] // a non-abstract class
    [InlineData("AbstractBase", false)] // an abstract class that is not sealed
    [InlineData("InternalOuter", false)] // a non-public class
    [InlineData(null, true)] // nested in a real container, which resolves to a static public owner
    public void IsSyntheticExtensionBlockContainer_ShouldRequireAStaticPublicOwner(string? owner, bool expected)
    {
        var declaring = owner is null ? SyntheticContainer : T(owner);

        Assert.Equal(expected, IsSyntheticExtensionBlockContainer(new FakeNestedType(typeof(object), "<G>$12345678", declaring)));
    }

    [Fact]
    public void CollectApiTargets_ShouldRegisterEachPublicTargetAndExtensionOnce()
    {
        var ns = new NamespaceInfo("Sample.Api");
        var classic = T("ClassicExtensions");

        foreach (var type in new[] { T("Concrete`1").GetGenericArguments()[0], T("Concrete`1"), T("Concrete`1"), classic, classic, SyntheticContainer })
        {
            CollectApiTargets(type, ns);
        }
        foreach (var type in new[] { T("ValuePoint"), T("InternalOuter"), classic, classic })
        {
            CollectExtensionMethods(type, ns);
        }

        var targets = ns.RequiredExampleTargets.Select(t => t.Uid).ToList();
        Assert.Contains("Sample.Api.Concrete`1", targets);
        Assert.Contains("Sample.Api.ClassicExtensions.Shout(System.String)", targets);
        Assert.Equal(["FirstOrDefaultEx", "Shout", "Touch"], ns.ExtensionMethods.Select(e => e.MethodName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ReflectionHelpers_ShouldSwallowMissingDependencies()
    {
        var ns = new NamespaceInfo("Sample.Api");
        var throwing = new ThrowingMethodsType(T("Concrete`1"));

        CollectApiTargets(throwing, ns);
        CollectExtensionMethods(throwing, ns);

        Assert.False(HasExtensionAttribute(new FakeMethodInfo(Extension("Shout"), MethodAttributes.Public | MethodAttributes.Static, throwOnAttributes: true)));
        Assert.False(IsExternallyVisible(new ThrowingVisibilityType(T("Concrete`1"))));
    }

    [Fact]
    public void CollectExtensionMethods_ShouldIgnoreInstancePrivateAndParameterlessMethods()
    {
        var ns = new NamespaceInfo("Sample.Api");
        var shout = Extension("Shout");

        CollectExtensionMethods(new CustomMethodsType(T("ClassicExtensions"), [
            new FakeMethodInfo(shout, MethodAttributes.Public),
            new FakeMethodInfo(shout, MethodAttributes.Private | MethodAttributes.Static),
            new FakeMethodInfo(shout, MethodAttributes.Public | MethodAttributes.Static, zeroParameters: true),
        ]), ns);

        Assert.Empty(ns.ExtensionMethods);
    }

    [Fact]
    public void DiscoverApi_ShouldReturnAnEmptyModelWithoutAssemblies()
    {
        Assert.Empty(DiscoverApi([], _temp.Path, "Release", null, new Report(), out _).Namespaces);
    }

    [Fact]
    public void DiscoverApi_ShouldConsolidateFrameworksAndRecoverFromBrokenAssemblies()
    {
        var repo = _temp.Combine("repo");
        var dependency = TestCompilation.EmitLibrary(_temp.Combine("ephemeral", "MissingDep.dll"), "MissingDep", "namespace MissingDep; public class DepBase {}");
        var good = Project(_temp.Write("repo/src/Good/Good.csproj", Sdk), "Good", "net10.0", "netstandard2.0");
        var corrupt = Project(_temp.Write("repo/src/Corrupt/Corrupt.csproj", Sdk), "Corrupt", "net10.0");
        var partial = Project(_temp.Write("repo/src/Partial/Partial.csproj", Sdk), "Partial", "net10.0");
        var missingModule = Project(_temp.Write("repo/src/MissingModule/MissingModule.csproj", Sdk), "MissingModule", "net10.0");
        var noFramework = Project(_temp.Write("repo/src/NoTfm/NoTfm.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"), "NoTfm");
        TestCompilation.EmitLibrary(Path.Combine(repo, "src", "Good", "bin", "Release", "net10.0", "Good.dll"), "Good", """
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
            """);
        TestCompilation.EmitLibrary(Path.Combine(repo, "src", "Good", "bin", "Release", "netstandard2.0", "Good.dll"), "Good",
            "namespace Acme.Good { public class Widget { } public class LegacyOnly { } }");
        _temp.Write("repo/src/Corrupt/bin/Release/net10.0/Corrupt.dll", "not-a-valid-pe");
        TestCompilation.EmitLibrary(Path.Combine(repo, "src", "Partial", "bin", "Release", "net10.0", "Partial.dll"), "Partial",
            "namespace Acme.Partial { public class HealthyType { } public class UsesDep { public void Accept(MissingDep.DepBase dep) { } } }", dependency);
        File.Delete(dependency); // types stay enumerable without the missing parameter type
        WriteAssemblyWithMissingModule(Path.Combine(repo, "src", "MissingModule", "bin", "Release", "net10.0", "MissingModule.dll"));
        TestCompilation.EmitLibrary(Path.Combine(repo, "src", "NoTfm", "bin", "Release", "NoTfm.dll"), "NoTfm", "namespace Acme.NoTfm { public class Plain { } }");
        var report = new Report();

        // The missing-module assembly precedes NoTfm, so discovery must recover across projects.
        var model = DiscoverApi([good, corrupt, partial, missingModule, noFramework], repo, "Release", null, report, out var frameworks);

        Assert.Equal(["net10.0", "netstandard2.0"], frameworks);
        var targets = model.RequiredExampleTargets.Select(t => t.Uid).ToList();
        Assert.Contains("Acme.Good.Widget", targets);
        Assert.Contains("Acme.Good.LegacyOnly", targets); // a netstandard2.0-only type is consolidated
        Assert.Contains("Acme.Partial.HealthyType", targets);
        Assert.Contains("Acme.NoTfm.Plain", targets);
        Assert.Contains("DOCFX_EXTENSION_BLOCK_UNSUPPORTED", report.Warnings.Select(w => w.Code));
    }

    /// <summary>An assembly whose manifest loads but whose type enumeration must open a missing linked module.</summary>
    private static void WriteAssemblyWithMissingModule(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("MissingModule.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("MissingModule"), new Version(1, 0), default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddAssemblyFile(metadata.GetOrAddString("Missing.netmodule"), default, containsMetadata: true);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
        using var stream = File.Create(path);
        image.WriteContentTo(stream);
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

    private sealed class CustomMethodsType(Type inner, MethodInfo[] methods) : TypeDelegator(inner)
    {
        public override MethodInfo[] GetMethods(BindingFlags bindingAttr) => methods;
    }

    private sealed class FakeMethodInfo(MethodInfo inner, MethodAttributes attributes, bool zeroParameters = false, bool throwOnAttributes = false) : MethodInfo
    {
        public override IList<CustomAttributeData> GetCustomAttributesData() => throwOnAttributes ? throw new FileNotFoundException("missing attr") : inner.GetCustomAttributesData();
        public override ICustomAttributeProvider ReturnTypeCustomAttributes => inner.ReturnTypeCustomAttributes;
        public override MethodAttributes Attributes => attributes;
        public override RuntimeMethodHandle MethodHandle => inner.MethodHandle;
        public override Type? DeclaringType => inner.DeclaringType;
        public override string Name => inner.Name;
        public override Type? ReflectedType => inner.ReflectedType;
        public override MethodInfo GetBaseDefinition() => inner.GetBaseDefinition();
        public override object[] GetCustomAttributes(bool inherit) => [];
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => [];
        public override MethodImplAttributes GetMethodImplementationFlags() => inner.GetMethodImplementationFlags();
        public override ParameterInfo[] GetParameters() => zeroParameters ? [] : inner.GetParameters();
        public override object? Invoke(object? obj, BindingFlags invokeAttr, Binder? binder, object?[]? parameters, System.Globalization.CultureInfo? culture) => null;
        public override bool IsDefined(Type attributeType, bool inherit) => false;
    }
}

/// <summary>A scoped API build fails before MSBuild starts when its generated solution cannot be written.</summary>
[Collection(ConsoleCollection.Name)] // changes the process-wide temporary directory
public sealed class ScopedApiBuildTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void BuildDocfxProjects_ShouldReportAnUnwritableSolutionDirectory()
    {
        using var temp = new TempDirectory();
        var blocking = temp.Write("unavailable-temp", "A file cannot hold the generated solution.");
        var variable = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, blocking);
            // Windows service accounts can have a system-managed temp path that ignores TMP.
            Assert.SkipUnless(string.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), blocking, StringComparison.Ordinal),
                "The host overrides the temporary-directory setting.");

            var (ok, buildOutput) = BuildDocfxProjects([DocfxModels.Project(temp.Combine("Demo.csproj"), "Demo")], temp.Path, "Release", false, 1, null!);

            Assert.False(ok);
            Assert.Contains("Unable to prepare a scoped build solution", buildOutput, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }
}
