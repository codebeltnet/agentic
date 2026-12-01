using System.Reflection;
using System.Text.Json;

// Wave 7A reference-assembly and dependency-resolver unit tests: pack version ordering, TFM parsing,
// shared-framework lookup, pack resolution, assembly-path framework detection, project output/assets/deps.json
// resolution, NuGet folder discovery, and distinct assembly identity deduplication.
internal static class ReferenceAssemblyResolutionTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-refres");
        try
        {
            ParseVersionsAndFrameworks(h);
            DistinctResolverPathsTest(h, root);
            DotNetRuntimeAndPacks(h, root);
            DetectFrameworkFromPath(h, root);
            ProjectOutputAndAssets(h, root);
            DepsJsonAndNuGetFolders(h, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void ParseVersionsAndFrameworks(DocfxTestHost h)
    {
        var stable = ((int Major, int Minor, int Patch, int IsStable, string PreRelease))
            ApiDiscoveryTarget.Call(h, "ParsePackVersionKey", "10.0.5")!;
        h.Equal((10, 0, 5, 1, ""), stable, "stable 3-part pack version parses");

        var preview = ((int Major, int Minor, int Patch, int IsStable, string PreRelease))
            ApiDiscoveryTarget.Call(h, "ParsePackVersionKey", "11.0.0-preview.2")!;
        h.Equal((11, 0, 0, 0, "preview.2"), preview, "prerelease pack version parses with IsStable=0");

        var shortVer = ((int Major, int Minor, int Patch, int IsStable, string PreRelease))
            ApiDiscoveryTarget.Call(h, "ParsePackVersionKey", "9")!;
        h.Equal((9, 0, 0, 1, ""), shortVer, "single-segment pack version defaults minor and patch to 0");

        var garbage = ((int Major, int Minor, int Patch, int IsStable, string PreRelease))
            ApiDiscoveryTarget.Call(h, "ParsePackVersionKey", "x.y.z")!;
        h.Equal((0, 0, 0, 1, ""), garbage, "non-numeric version segments fall back to 0");

        bool TryMajorMinor(string? tfm, out int major, out int minor)
        {
            var args = new object?[] { tfm, 0, 0 };
            var ok = (bool)ApiDiscoveryTarget.CallWithOut(h, "TryParseDotNetMajorMinor", args)!;
            major = (int)args[1]!;
            minor = (int)args[2]!;
            return ok;
        }

        h.False(TryMajorMinor(null, out _, out _), "null TFM fails major/minor parse");
        h.False(TryMajorMinor("   ", out _, out _), "whitespace TFM fails major/minor parse");
        h.False(TryMajorMinor("netstandard2.0", out _, out _), "netstandard2.0 is not a modern .NET major.minor TFM");
        h.False(TryMajorMinor("net48", out _, out _), "net48 fails modern .NET major/minor parse");
        h.False(TryMajorMinor("net999999999999999.0", out _, out _), "overflowing major fails int.TryParse");
        h.False(TryMajorMinor("net10.999999999999999", out _, out _), "overflowing minor fails int.TryParse");
        h.True(TryMajorMinor("net10.0", out var maj10, out var min10) && maj10 == 10 && min10 == 0, "net10.0 parses as 10.0");
        h.True(TryMajorMinor("net11.0-windows", out var maj11, out var min11) && maj11 == 11 && min11 == 0, "OS-qualified TFM parses major/minor");
        h.True(TryMajorMinor("netcoreapp3.1", out var maj3, out var min3) && maj3 == 3 && min3 == 1, "netcoreapp3.1 parses as 3.1");
    }

    private static void DistinctResolverPathsTest(DocfxTestHost h, string root)
    {
        var r = new RoslynTestHelper(h.Assembly);
        var dll1 = ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(root, "distinct", "a", "Dup.dll"), "namespace D; public class C {}", assemblyName: "Dup");
        var dll2 = ApiDiscoveryTarget.EmitAssembly(r, Path.Combine(root, "distinct", "b", "Dup.dll"), "namespace D; public class C {}", assemblyName: "Dup");
        var corrupt = RunActionTarget.Write(root, "distinct/corrupt.dll", "not a pe image");

        var distinct = (List<string>)ApiDiscoveryTarget.Call(h, "DistinctResolverPaths",
            (object)new[] { dll1, dll2, corrupt })!;
        h.Equal(2, distinct.Count, "duplicate assembly identities keep first path while non-PE paths fall through");
        h.True(distinct.Contains(dll1) && distinct.Contains(corrupt), "first assembly and fallback path are preserved");
    }

    private static void DotNetRuntimeAndPacks(DocfxTestHost h, string root)
    {
        var fakeDotnet = Path.Combine(root, "dotnet-fake");
        var hostRuntime = Path.Combine(fakeDotnet, "shared", "Microsoft.NETCore.App", "10.0.1");
        var olderRuntime = Path.Combine(fakeDotnet, "shared", "Microsoft.NETCore.App", "10.0.0-preview.1");
        var newerRuntime = Path.Combine(fakeDotnet, "shared", "Microsoft.NETCore.App", "11.0.2");
        var aspNet = Path.Combine(fakeDotnet, "shared", "Microsoft.AspNetCore.App", "10.0.1");
        var coreRef = Path.Combine(fakeDotnet, "packs", "Microsoft.NETCore.App.Ref", "10.0.1", "ref", "net10.0");
        var coreRefOld = Path.Combine(fakeDotnet, "packs", "Microsoft.NETCore.App.Ref", "10.0.0-rc.1", "ref", "net10.0");
        var customPack = Path.Combine(fakeDotnet, "packs", "Custom.Ref", "2.0.0", "ref", "net10.0");
        var emptyPack = Path.Combine(fakeDotnet, "packs", "Other.Ref", "1.0.0", "ref", "net8.0");
        foreach (var d in new[] { hostRuntime, olderRuntime, newerRuntime, aspNet, coreRef, coreRefOld, customPack, emptyPack })
        {
            Directory.CreateDirectory(d);
        }

        File.WriteAllText(Path.Combine(hostRuntime, "System.Private.CoreLib.dll"), "core10");
        File.WriteAllText(Path.Combine(newerRuntime, "System.Private.CoreLib.dll"), "core11");
        File.WriteAllText(Path.Combine(aspNet, "Microsoft.AspNetCore.Http.dll"), "aspnet");
        File.WriteAllText(Path.Combine(coreRef, "System.Private.CoreLib.dll"), "ref-corelib-ignored");
        File.WriteAllText(Path.Combine(coreRef, "System.Runtime.dll"), "ref-runtime");
        File.WriteAllText(Path.Combine(customPack, "Custom.dll"), "custom");

        h.Equal(null, (string?)ApiDiscoveryTarget.Call(h, "FindBestSharedFrameworkDir", fakeDotnet, "Missing.App", 10, 0),
            "missing shared framework root returns null");
        h.Equal(hostRuntime, (string?)ApiDiscoveryTarget.Call(h, "FindBestSharedFrameworkDir", fakeDotnet, "Microsoft.NETCore.App", 10, 0),
            "stable 10.0.1 beats 10.0.0-preview.1");
        h.Equal(null, (string?)ApiDiscoveryTarget.Call(h, "FindBestSharedFrameworkDir", fakeDotnet, "Microsoft.NETCore.App", 9, 0),
            "non-matching major/minor returns null");

        var collected = new List<string>();
        ApiDiscoveryTarget.Call(h, "AddDotNetRuntimeAndPackResolverPaths", hostRuntime, "net11.0", (Action<string>)collected.Add);
        h.True(collected.Any(p => p.StartsWith(newerRuntime, StringComparison.OrdinalIgnoreCase)), "matching target shared runtime is added first");
        h.True(collected.Any(p => p.StartsWith(hostRuntime, StringComparison.OrdinalIgnoreCase)), "host runtime fallback is always added");

        // OS-qualified TFM falls back to base TFM in packs, skips ref System.Private.CoreLib, and adds shared AspNetCore.
        var packSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApiDiscoveryTarget.Call(h, "AddDotNetPackResolverPaths", hostRuntime, "net10.0-windows", packSet);
        h.True(packSet.Contains(Path.Combine(coreRef, "System.Runtime.dll")), "base TFM ref pack is resolved for OS-qualified TFM");
        h.False(packSet.Contains(Path.Combine(coreRef, "System.Private.CoreLib.dll")), "ref-pack System.Private.CoreLib is skipped");
        h.True(packSet.Contains(Path.Combine(customPack, "Custom.dll")), "other packs matching base TFM are added");
        h.True(packSet.Contains(Path.Combine(aspNet, "Microsoft.AspNetCore.Http.dll")), "matching shared AspNetCore is added");

        // Edge cases: blank framework, root path with null dotnetRoot, trailing-dash TFM (" -"), no packs dir, non-dotnet TFM.
        var emptySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApiDiscoveryTarget.Call(h, "AddDotNetPackResolverPaths", hostRuntime, " ", emptySet);
        h.Equal(0, emptySet.Count, "blank framework adds no pack paths");

        var pathRoot = Path.GetPathRoot(root)!;
        ApiDiscoveryTarget.Call(h, "AddDotNetPackResolverPaths", Path.Combine(pathRoot, "a"), "net10.0", emptySet);
        ApiDiscoveryTarget.Call(h, "AddDotNetPackResolverPaths", Path.Combine(pathRoot, "a", "b"), "net10.0", emptySet);
        h.Equal(0, emptySet.Count, "shallow runtimeDir with null dotnetRoot returns early");

        // A depth-one directory exercises the fallback without assuming the user's home has a parent below the root.
        var shallowRuntime = new DirectoryInfo(root);
        var twoLevelsDeep = shallowRuntime;
        while (shallowRuntime.Parent?.Parent is not null)
        {
            twoLevelsDeep = shallowRuntime;
            shallowRuntime = shallowRuntime.Parent;
        }

        foreach (var runtime in new[] { shallowRuntime, twoLevelsDeep }.DistinctBy(directory => directory.FullName))
        {
            var shallowPaths = new List<string>();
            ApiDiscoveryTarget.Call(h, "AddDotNetRuntimeAndPackResolverPaths", runtime.FullName,
                "net10.0", (Action<string>)shallowPaths.Add);
            var hostDlls = Directory.GetFiles(runtime.FullName, "*.dll");
            h.Equal(string.Join("|", hostDlls.Order(StringComparer.Ordinal)), string.Join("|", shallowPaths.Order(StringComparer.Ordinal)),
                "a shallow runtime directory supplies only its own DLLs when no SDK root can be inferred");
        }

        // No packs directory and no matching shared runtime.
        var bareDotnet = Path.Combine(root, "dotnet-bare");
        var bareRuntime = Path.Combine(bareDotnet, "shared", "Microsoft.NETCore.App", "10.0.0");
        Directory.CreateDirectory(bareRuntime);
        File.WriteAllText(Path.Combine(bareRuntime, "System.Private.CoreLib.dll"), "bare");
        var bareCollected = new List<string>();
        ApiDiscoveryTarget.Call(h, "AddDotNetRuntimeAndPackResolverPaths", bareRuntime, "net9.0", (Action<string>)bareCollected.Add);
        h.Equal(1, bareCollected.Count, "missing target runtime and packs falls back to host runtime only");

        var bareSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApiDiscoveryTarget.Call(h, "AddDotNetPackResolverPaths", bareRuntime, "netstandard2.0", bareSet);
        h.Equal(0, bareSet.Count, "netstandard2.0 without packs adds nothing");

        // Dash with blank prefix (" -x") exercises dash > 0 with IsNullOrWhiteSpace(baseTfm).
        ApiDiscoveryTarget.Call(h, "AddDotNetPackResolverPaths", hostRuntime, " -windows", bareSet);
        h.Equal(0, bareSet.Count, "whitespace base TFM before dash is ignored");

        var nullFwList = new List<string>();
        ApiDiscoveryTarget.Call(h, "AddDotNetRuntimeAndPackResolverPaths", bareRuntime, null, (Action<string>)nullFwList.Add);
        h.Equal(1, nullFwList.Count, "null framework skips target shared runtime lookup");
    }

    private static void DetectFrameworkFromPath(DocfxTestHost h, string root)
    {
        var projDeclared = RunActionTarget.ProjectInfo(h, Path.Combine(root, "P1", "P1.csproj"), "P1", ["net10.0", "netstandard2.0"], false);
        var projEmpty = RunActionTarget.ProjectInfo(h, Path.Combine(root, "P2", "P2.csproj"), "P2", [], false);

        h.Equal("netstandard2.0",
            (string?)ApiDiscoveryTarget.Call(h, "DetectFrameworkFromAssemblyPath", projDeclared, root,
                Path.Combine(root, "P1", "bin", "Release", "netstandard2.0", "P1.dll")),
            "matches declared target framework segment");
        h.Equal("net9.0",
            (string?)ApiDiscoveryTarget.Call(h, "DetectFrameworkFromAssemblyPath", projDeclared, root,
                Path.Combine(root, "P1", "bin", "Release", "net9.0", "P1.dll")),
            "falls back to TFM-looking segment when declared TFMs do not match");
        h.Equal("net8.0",
            (string?)ApiDiscoveryTarget.Call(h, "DetectFrameworkFromAssemblyPath", projEmpty, root,
                Path.Combine(root, "P2", "bin", "Release", "net8.0", "P2.dll")),
            "recognizes inherited TFM segment when project declares no TFMs");
        h.Equal(null,
            (string?)ApiDiscoveryTarget.Call(h, "DetectFrameworkFromAssemblyPath", projEmpty, root,
                Path.Combine(root, "P2", "out", "P2.dll")),
            "returns null when no segment looks like a TFM");
    }

    private static void ProjectOutputAndAssets(DocfxTestHost h, string root)
    {
        var projDir = Path.Combine(root, "Lib");
        var projPath = RunActionTarget.Write(projDir, "Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var proj = RunActionTarget.ProjectInfo(h, projPath, "Lib", ["net10.0"], false);

        // AddProjectOutputResolverPaths
        var outSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApiDiscoveryTarget.Call(h, "AddProjectOutputResolverPaths", proj, "Release", "net10.0", outSet);
        h.Equal(0, outSet.Count, "missing output directory adds nothing");

        var outDll = RunActionTarget.Write(projDir, "bin/Release/net10.0/Helper.dll", "dll");
        var rootOutDll = RunActionTarget.Write(projDir, "bin/Release/RootHelper.dll", "dll");
        ApiDiscoveryTarget.Call(h, "AddProjectOutputResolverPaths", proj, "Release", "net10.0", outSet);
        h.True(outSet.Contains(outDll), "output directory DLLs for framework are added");

        var noFwSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApiDiscoveryTarget.Call(h, "AddProjectOutputResolverPaths", proj, "Release", null, noFwSet);
        h.True(noFwSet.Contains(rootOutDll), "output directory DLLs without framework search bin/<cfg>");

        // IsMatchingAssetsTarget
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsMatchingAssetsTarget", "net10.0", null)!, "null framework matches any target");
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsMatchingAssetsTarget", "net10.0/win-x64", "net10.0")!, "RID-suffixed target matches base TFM");
        h.True((bool)ApiDiscoveryTarget.Call(h, "IsMatchingAssetsTarget", ".NETCoreApp,Version=v10.0", "net10.0")!, "NuGet framework name normalizes to TFM");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsMatchingAssetsTarget", ".NETCoreApp,Version=v8.0", "net10.0")!, "mismatched normalized framework fails");
        h.False((bool)ApiDiscoveryTarget.Call(h, "IsMatchingAssetsTarget", "WeirdTarget", "net10.0")!, "unknown framework name fails");

        // ReadPackageFolders
        using var noFoldersDoc = JsonDocument.Parse("{}");
        h.Equal(0, ((List<string>)ApiDiscoveryTarget.Call(h, "ReadPackageFolders", noFoldersDoc.RootElement)!).Count, "missing packageFolders yields empty list");
        using var badFoldersDoc = JsonDocument.Parse("""{"packageFolders": []}""");
        h.Equal(0, ((List<string>)ApiDiscoveryTarget.Call(h, "ReadPackageFolders", badFoldersDoc.RootElement)!).Count, "non-object packageFolders yields empty list");
        using var goodFoldersDoc = JsonDocument.Parse("""{"packageFolders": {" ": {}, "C:/pkgs": {}}}""");
        h.Equal(1, ((List<string>)ApiDiscoveryTarget.Call(h, "ReadPackageFolders", goodFoldersDoc.RootElement)!).Count, "blank folder names are skipped");

        // AddProjectAssetsResolverPaths: missing file, invalid json, missing targets, non-object targets, and full resolution.
        var assetsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApiDiscoveryTarget.Call(h, "AddProjectAssetsResolverPaths", proj, "net10.0", assetsSet);
        h.Equal(0, assetsSet.Count, "missing project.assets.json is ignored");

        var assetsFile = RunActionTarget.Write(projDir, "obj/project.assets.json", "{ invalid");
        ApiDiscoveryTarget.Call(h, "AddProjectAssetsResolverPaths", proj, "net10.0", assetsSet);
        h.Equal(0, assetsSet.Count, "invalid JSON in project.assets.json is swallowed");

        File.WriteAllText(assetsFile, """{"targets": []}""");
        ApiDiscoveryTarget.Call(h, "AddProjectAssetsResolverPaths", proj, "net10.0", assetsSet);
        h.Equal(0, assetsSet.Count, "non-object targets in project.assets.json returns early");

        File.WriteAllText(assetsFile, "{}");
        ApiDiscoveryTarget.Call(h, "AddProjectAssetsResolverPaths", proj, "net10.0", assetsSet);
        h.Equal(0, assetsSet.Count, "missing targets in project.assets.json returns early");

        var pkgRoot = Path.Combine(root, "pkgs");
        var lowerDll = RunActionTarget.Write(pkgRoot, "acme.lower/1.0.0/lib/net10.0/Acme.Lower.dll", "dll");
        var pkgRootMissing = Path.Combine(root, "pkgs-empty");
        Directory.CreateDirectory(pkgRootMissing);
        var originalCaseDll = RunActionTarget.Write(pkgRoot, "Acme.Mixed/2.0.0/lib/net10.0/Mixed.dll", "dll");
        var lowercaseProbe = Path.Combine(pkgRoot, "acme.mixed", "2.0.0", "lib", "net10.0", "Mixed.dll");
        var assetsJson = JsonSerializer.Serialize(new
        {
            packageFolders = new Dictionary<string, object> { [pkgRootMissing] = new { }, [pkgRoot] = new { } },
            targets = new Dictionary<string, object>
            {
                ["net8.0"] = new Dictionary<string, object>(),
                ["net10.0"] = new Dictionary<string, object>
                {
                    ["BadNonObject/1.0.0"] = "not-an-object",
                    ["NoType/1.0.0"] = new { },
                    ["NonStringType/1.0.0"] = new { type = 42 },
                    ["ProjRef/1.0.0"] = new { type = "project", compile = new Dictionary<string, object>() },
                    ["BadGroup/1.0.0"] = new { type = "package", compile = "not-an-object" },
                    ["NoSlash"] = new { type = "package", compile = new Dictionary<string, object>() },
                    ["/1.0.0"] = new { type = "package", compile = new Dictionary<string, object>() },
                    ["Trailing/"] = new { type = "package", compile = new Dictionary<string, object>() },
                    ["Acme.Mixed/2.0.0"] = new
                    {
                        type = "package",
                        compile = new Dictionary<string, object> { ["lib/net10.0/Mixed.dll"] = new { } }
                    },
                    ["Acme.Lower/1.0.0"] = new
                    {
                        type = "package",
                        compile = new Dictionary<string, object>
                        {
                            ["lib/net10.0/readme.txt"] = new { },
                            ["lib/net10.0/_._"] = new { },
                            ["lib/net10.0/Missing.dll"] = new { },
                            ["lib/net10.0/Acme.Lower.dll"] = new { }
                        },
                        runtime = new Dictionary<string, object>
                        {
                            ["lib/net10.0/Acme.Lower.dll"] = new { }
                        }
                    }
                }
            }
        });
        File.WriteAllText(assetsFile, assetsJson);
        ApiDiscoveryTarget.Call(h, "AddProjectAssetsResolverPaths", proj, "net10.0", assetsSet);
        h.True(assetsSet.Contains(lowerDll), "valid package compile/runtime DLL is resolved from project.assets.json");
        var resolvedMixed = assetsSet.Single(path => Path.GetFileName(path) == "Mixed.dll");
        h.Equal(File.Exists(lowercaseProbe) ? lowercaseProbe : originalCaseDll, resolvedMixed,
            "packages are resolved from their original-case directory when the lowercase path is unavailable");
        h.Equal(2, assetsSet.Count, "non-dll, placeholder, missing, and non-package entries are excluded");
    }

    private static void DepsJsonAndNuGetFolders(DocfxTestHost h, string root)
    {
        var projDir = Path.Combine(root, "DepsProj");
        var projPath = RunActionTarget.Write(projDir, "DepsProj.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var proj = RunActionTarget.ProjectInfo(h, projPath, "DepsProj", ["net10.0"], false);
        var asmPath = RunActionTarget.Write(projDir, "bin/Release/net10.0/ref/DepsProj.dll", "asm");
        var customNuget = Path.Combine(root, "nuget-cache");
        var depDll = RunActionTarget.Write(customNuget, "demo.dep/2.1.0/lib/net10.0/Demo.Dep.dll", "dep");

        var prevNuget = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        try
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", null);
            var defaultFolders = (List<string>)ApiDiscoveryTarget.Call(h, "ResolveNuGetPackageFolders")!;
            h.True(defaultFolders is not null, "ResolveNuGetPackageFolders works when NUGET_PACKAGES is unset");

            Environment.SetEnvironmentVariable("NUGET_PACKAGES", customNuget);
            var folders = (List<string>)ApiDiscoveryTarget.Call(h, "ResolveNuGetPackageFolders")!;
            h.Equal(customNuget, folders[0], "NUGET_PACKAGES is prioritized first when set and existing");

            // No deps.json yet -> nothing added.
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ApiDiscoveryTarget.Call(h, "AddDepsJsonResolverPaths", proj, asmPath, "Release", null, set);
            h.Equal(0, set.Count, "missing deps.json adds nothing");

            // Invalid JSON & missing targets & non-object targets in bin/Release/net10.0/DepsProj.deps.json.
            var depsFile = RunActionTarget.Write(projDir, "bin/Release/net10.0/DepsProj.deps.json", "{ broken");
            ApiDiscoveryTarget.Call(h, "AddDepsJsonResolverPaths", proj, asmPath, "Release", "net10.0", set);
            h.Equal(0, set.Count, "invalid JSON in deps.json is swallowed");

            File.WriteAllText(depsFile, "{}");
            ApiDiscoveryTarget.Call(h, "AddDepsJsonResolverPaths", proj, asmPath, "Release", "net10.0", set);
            h.Equal(0, set.Count, "missing targets in deps.json returns early");

            File.WriteAllText(depsFile, """{"targets": 123}""");
            ApiDiscoveryTarget.Call(h, "AddDepsJsonResolverPaths", proj, asmPath, "Release", "net10.0", set);
            h.Equal(0, set.Count, "non-object targets in deps.json returns early");

            var depsJson = JsonSerializer.Serialize(new
            {
                targets = new Dictionary<string, object>
                {
                    [".NETCoreApp,Version=v10.0"] = new Dictionary<string, object>
                    {
                        ["NonObj/1.0.0"] = "bad",
                        ["NoRuntime/1.0.0"] = new { },
                        ["BadRuntime/1.0.0"] = new { runtime = 7 },
                        ["NoSlash"] = new { runtime = new Dictionary<string, object>() },
                        ["/1.0.0"] = new { runtime = new Dictionary<string, object>() },
                        ["Trail/"] = new { runtime = new Dictionary<string, object>() },
                        ["Demo.Dep/2.1.0"] = new
                        {
                            runtime = new Dictionary<string, object>
                            {
                                ["lib/net10.0/notes.xml"] = new { },
                                ["lib/net10.0/Missing.dll"] = new { },
                                ["lib/net10.0/Demo.Dep.dll"] = new { }
                            }
                        }
                    }
                }
            });
            File.WriteAllText(depsFile, depsJson);

            // Call via AddProjectDependencyResolverPaths with both null framework (auto-detected) and explicit framework.
            ApiDiscoveryTarget.Call(h, "AddProjectDependencyResolverPaths", proj, asmPath, "Release", null, set);
            h.True(set.Contains(depDll), "AddProjectDependencyResolverPaths resolves deps.json package DLL via detected TFM");

            var set2 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ApiDiscoveryTarget.Call(h, "AddProjectDependencyResolverPaths", proj, asmPath, "Release", "net10.0", set2);
            h.True(set2.Contains(depDll), "AddProjectDependencyResolverPaths resolves deps.json package DLL via explicit TFM");
        }
        finally
        {
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", prevNuget);
        }
    }
}
