using System.Diagnostics;
using System.Text;
using Codebelt.Agentic.Cli.GitWorktreeMerge;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Fast in-process behavioral tests for deterministic classification of ignored .NET build, test, and coverage artifacts.
/// </summary>
public class IgnoredArtifactClassifierTest : Test
{
    private static readonly byte[] MinimalPeBytes = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];
    private static readonly byte[] MinimalPortablePdbBytes = [0x42, 0x53, 0x4A, 0x42, 0x01, 0x00, 0x01, 0x00];
    private static readonly byte[] MinimalZipBytes = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00];

    public IgnoredArtifactClassifierTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void OrdinaryDotNetBuildAndTestArtifacts_ShouldClassifyAsDisposable()
    {
        using var dir = new TempDir();
        SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
        SeedTestResults(dir.Root, "TestResults");

        var result = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/", "TestResults/"]);

        Assert.True(result.AllDisposable, $"Unexpected retained entries: {string.Join(", ", result.RetainedEntries)}");
        Assert.Empty(result.RetainedEntries);
        Assert.True(result.DisposableFileCount >= 10);
        Assert.False(string.IsNullOrEmpty(result.Fingerprint));
    }

    [Fact]
    public void ManifestListedContentInBin_ShouldClassifyAsDisposableWhileUnlistedSiblingBlocks()
    {
        using var dir = new TempDir();
        var projectDir = SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
        var copiedTemplate = Path.Combine(projectDir, "bin", "Release", "net10.0", "Resources", "template.html");
        Directory.CreateDirectory(Path.GetDirectoryName(copiedTemplate)!);
        File.WriteAllText(copiedTemplate, "<html>generated copy</html>");

        var manifest = Path.Combine(projectDir, "obj", "Release", "net10.0", "App.csproj.FileListAbsolute.txt");
        File.AppendAllLines(manifest, [copiedTemplate]);

        var clean = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.True(clean.AllDisposable);

        // An unlisted file next to the manifest-listed file must fail closed.
        var unlisted = Path.Combine(projectDir, "bin", "Release", "net10.0", "Resources", "manual-notes.html");
        File.WriteAllText(unlisted, "<html>hand-written notes</html>");

        var blocked = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.False(blocked.AllDisposable);
        Assert.Contains("src/App/bin/", blocked.RetainedEntries);
    }

    [Theory]
    [InlineData("bin/Release/net10.0/notes.txt", "user notes")]
    [InlineData("bin/Release/net10.0/notes.sha256", "private checksum")]
    [InlineData("obj/Release/net10.0/Scratch.cs", "public class Scratch {}")]
    [InlineData("bin/Release/net10.0/fake.dll", "not a PE binary")]
    [InlineData("bin/Release/net10.0/fake.pdb", "not a PDB binary")]
    [InlineData("obj/Release/net10.0/custom.json", "{ \"custom\": true }")]
    public void UnknownOrUnverifiedFilesInsideBinAndObj_ShouldBlockCleanup(string relativePath, string content)
    {
        using var dir = new TempDir();
        var projectDir = SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
        var file = Path.Combine(projectDir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);

        var result = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);

        Assert.False(result.AllDisposable);
        Assert.NotEmpty(result.RetainedEntries);
    }

    [Fact]
    public void ValidFileFormatsWithoutGeneratedOriginEvidence_ShouldBlockCleanup()
    {
        // Counterexample 1: bin/backup.zip with valid ZIP magic bytes.
        AssertCounterexampleBlocked("src/App/bin/backup.zip", MinimalZipBytes, "src/App/bin/");

        // Counterexample 2: bin/vendor.dll with valid PE magic bytes.
        AssertCounterexampleBlocked("src/App/bin/vendor.dll", MinimalPeBytes, "src/App/bin/");

        // Counterexample 3: bin/tools/utility.exe with valid PE magic bytes.
        AssertCounterexampleBlocked("src/App/bin/tools/utility.exe", MinimalPeBytes, "src/App/bin/");

        // Counterexample 4: obj/investigation.pdb with valid Portable PDB magic bytes.
        AssertCounterexampleBlocked("src/App/obj/investigation.pdb", MinimalPortablePdbBytes, "src/App/obj/");

        // Counterexample 5: TestResults/baseline.xml containing valid test-result XML.
        using (var dir = new TempDir())
        {
            SeedTestResults(dir.Root, "TestResults");
            var baseline = Path.Combine(dir.Root, "TestResults", "baseline.xml");
            File.WriteAllText(baseline, "<?xml version=\"1.0\"?><TestRun id=\"baseline\" xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\" />");
            var result = IgnoredArtifactClassifier.Classify(dir.Root, ["TestResults/"]);
            Assert.False(result.AllDisposable);
            Assert.Contains("TestResults/", result.RetainedEntries);
        }

        // Counterexample 6: Manually supplied valid PE/PDB alongside legitimate manifest-listed build outputs.
        AssertCounterexampleBlocked("src/App/bin/Release/net10.0/vendor.dll", MinimalPeBytes, "src/App/bin/");
        AssertCounterexampleBlocked("src/App/bin/Release/net10.0/utility.exe", MinimalPeBytes, "src/App/bin/");
        AssertCounterexampleBlocked("src/App/obj/Release/net10.0/investigation.pdb", MinimalPortablePdbBytes, "src/App/obj/");

        static void AssertCounterexampleBlocked(string relativeFilePath, byte[] validFormatBytes, string expectedRetainedContainer)
        {
            using var dir = new TempDir();
            SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
            var target = Path.Combine(dir.Root, relativeFilePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, validFormatBytes);

            var result = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
            Assert.False(result.AllDisposable, $"Counterexample {relativeFilePath} must NOT be classified as disposable.");
            Assert.Contains(expectedRetainedContainer, result.RetainedEntries);
        }
    }

    [Fact]
    public void NuGetAssetListedInProjectAssetsJson_ShouldRequireExactByteMatchAgainstPackageFolder()
    {
        using var dir = new TempDir();
        var projectDir = SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
        var packageRoot = Path.Combine(dir.Root, "nuget-cache");
        var cachedAsset = Path.Combine(packageRoot, "xunit.v3.runner.utility", "1.0.0", "_content", "runners", "netcore", "xunit.v3.runner.utility.netcore.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(cachedAsset)!);
        byte[] genuineNuGetBytes = [.. MinimalPeBytes, 0x11, 0x22, 0x33, 0x44];
        byte[] tamperedPeBytes = [.. MinimalPeBytes, 0x99, 0x88, 0x77, 0x66];
        File.WriteAllBytes(cachedAsset, genuineNuGetBytes);

        var escapedRoot = packageRoot.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(projectDir, "obj", "project.assets.json"),
            $$"""
            {
              "version": 3,
              "targets": {},
              "packageFolders": {
                "{{escapedRoot}}": {}
              },
              "libraries": {
                "xunit.v3.runner.utility/1.0.0": {
                  "path": "xunit.v3.runner.utility/1.0.0",
                  "files": [
                    "_content/runners/netcore/xunit.v3.runner.utility.netcore.dll"
                  ]
                }
              }
            }
            """);

        var runnerDll = Path.Combine(projectDir, "bin", "Release", "net10.0", "xunit.v3.runner.utility.netcore.dll");

        // 1. Exact byte-for-byte copy of the NuGet package asset qualifies.
        File.WriteAllBytes(runnerDll, genuineNuGetBytes);
        var validResult = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.True(validResult.AllDisposable, $"Unexpected retained entries: {string.Join(", ", validResult.RetainedEntries)}");

        // 2. A manually supplied or modified valid PE binary sharing the exact NuGet filename must be blocked.
        File.WriteAllBytes(runnerDll, tamperedPeBytes);
        var tamperedResult = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.False(tamperedResult.AllDisposable);
        Assert.Contains("src/App/bin/", tamperedResult.RetainedEntries);

        // 3. Missing NuGet package cache file must fail closed.
        File.WriteAllBytes(runnerDll, genuineNuGetBytes);
        File.Delete(cachedAsset);
        var missingCacheResult = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.False(missingCacheResult.AllDisposable);
        Assert.Contains("src/App/bin/", missingCacheResult.RetainedEntries);
    }

    [Fact]
    public void ReplacedManifestListedBinary_ShouldBlockCleanup()
    {
        using var dir = new TempDir();
        var projectDir = SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
        var binDll = Path.Combine(projectDir, "bin", "Release", "net10.0", "App.dll");
        var objDll = Path.Combine(projectDir, "obj", "Release", "net10.0", "App.dll");
        var manifest = Path.Combine(projectDir, "obj", "Release", "net10.0", "App.csproj.FileListAbsolute.txt");

        // Record obj/Release/net10.0/App.dll matching bin/Release/net10.0/App.dll, as MSBuild does.
        File.WriteAllBytes(objDll, MinimalPeBytes);
        File.AppendAllLines(manifest, [objDll]);
        Assert.True(IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]).AllDisposable);

        // 1. Replacing manifest-listed App.dll with a different valid PE binary diverges from obj/App.dll -> blocked.
        byte[] manuallySuppliedPe = [.. MinimalPeBytes, 0xDE, 0xAD, 0xBE, 0xEF];
        File.WriteAllBytes(binDll, manuallySuppliedPe);
        var replacedWithPe = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.False(replacedWithPe.AllDisposable);
        Assert.Contains("src/App/bin/", replacedWithPe.RetainedEntries);

        // 2. Replacing manifest-listed App.dll with non-PE text content (even without obj/ counterpart) -> blocked.
        File.Delete(objDll);
        File.WriteAllText(binDll, "manually preserved text content");
        var replacedWithText = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.False(replacedWithText.AllDisposable);
        Assert.Contains("src/App/bin/", replacedWithText.RetainedEntries);

        // 3. Replacing a manifest-listed NuGet dependency DLL with a different valid PE binary -> blocked via packageFolders SHA-256.
        File.WriteAllBytes(binDll, MinimalPeBytes);
        var packageRoot = Path.Combine(dir.Root, "nuget-cache");
        var cachedDep = Path.Combine(packageRoot, "cuemon.core", "1.0.0", "lib", "net10.0", "Cuemon.Core.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(cachedDep)!);
        byte[] genuineDepBytes = [.. MinimalPeBytes, 0x01, 0x02, 0x03, 0x04];
        File.WriteAllBytes(cachedDep, genuineDepBytes);
        var escapedRoot = packageRoot.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(projectDir, "obj", "project.assets.json"),
            $$"""
            {
              "version": 3,
              "targets": {},
              "packageFolders": {
                "{{escapedRoot}}": {}
              },
              "libraries": {
                "Cuemon.Core/1.0.0": {
                  "path": "cuemon.core/1.0.0",
                  "files": [
                    "lib/net10.0/Cuemon.Core.dll"
                  ]
                }
              }
            }
            """);
        var binDep = Path.Combine(projectDir, "bin", "Release", "net10.0", "Cuemon.Core.dll");
        File.WriteAllBytes(binDep, genuineDepBytes);
        File.AppendAllLines(manifest, [binDep]);
        Assert.True(IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]).AllDisposable);

        File.WriteAllBytes(binDep, manuallySuppliedPe);
        var replacedNuGetDep = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);
        Assert.False(replacedNuGetDep.AllDisposable);
        Assert.Contains("src/App/bin/", replacedNuGetDep.RetainedEntries);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData("secrets.json")]
    [InlineData("appsettings.Development.json")]
    [InlineData("appsettings.Local.json")]
    [InlineData("signing.snk")]
    [InlineData("cert.pfx")]
    [InlineData("private.key")]
    [InlineData("App.csproj.user")]
    public void SecretsAndLocalConfiguration_ShouldAlwaysBlockEvenWhenInsideBinOrManifest(string secretFileName)
    {
        using var dir = new TempDir();
        var projectDir = SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
        var secretInBin = Path.Combine(projectDir, "bin", "Release", "net10.0", secretFileName);
        File.WriteAllText(secretInBin, "SECRET=do-not-delete");

        // Even if MSBuild copied it and listed it in FileListAbsolute.txt, secret/config guard must retain it.
        var manifest = Path.Combine(projectDir, "obj", "Release", "net10.0", "App.csproj.FileListAbsolute.txt");
        File.AppendAllLines(manifest, [secretInBin]);

        var result = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);

        Assert.False(result.AllDisposable);
        Assert.Contains("src/App/bin/", result.RetainedEntries);
    }

    [Fact]
    public void DirectoryNamesWithoutPositiveEvidenceOrProjectContext_ShouldBlockCleanup()
    {
        using var dir = new TempDir();
        // Empty bin/ and obj/ beside a real .csproj lack positive generated evidence.
        var projectDir = Path.Combine(dir.Root, "src", "EmptyApp");
        Directory.CreateDirectory(Path.Combine(projectDir, "bin"));
        Directory.CreateDirectory(Path.Combine(projectDir, "obj"));
        File.WriteAllText(Path.Combine(projectDir, "EmptyApp.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var emptyResult = IgnoredArtifactClassifier.Classify(dir.Root, ["src/EmptyApp/bin/", "src/EmptyApp/obj/"]);
        Assert.False(emptyResult.AllDisposable);

        // A bin/ directory without any .NET project file must never be trusted.
        var nonDotNetBin = Path.Combine(dir.Root, "tools", "bin");
        Directory.CreateDirectory(nonDotNetBin);
        File.WriteAllBytes(Path.Combine(nonDotNetBin, "helper.dll"), MinimalPeBytes);
        File.WriteAllText(Path.Combine(nonDotNetBin, "helper.deps.json"), "{ \"runtimeTarget\": {}, \"targets\": {} }");

        var nonProjectResult = IgnoredArtifactClassifier.Classify(dir.Root, ["tools/bin/"]);
        Assert.False(nonProjectResult.AllDisposable);
    }

    [Fact]
    public void ReparsePointsSymlinksAndJunctions_ShouldNotBeTraversedAndShouldBlockCleanup()
    {
        using var dir = new TempDir();
        var projectDir = SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");
        var outsideDir = Path.Combine(dir.Root, "valuable-outside");
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "precious.txt"), "keep me");

        var linkPath = Path.Combine(projectDir, "bin", "Release", "net10.0", "linked-dir");
        var createdLink = TryCreateDirectoryLinkOrJunction(linkPath, outsideDir);
        Assert.True(createdLink, "Test environment should support NTFS junctions on Windows or symlinks on Unix.");

        var result = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/obj/", "src/App/bin/"]);

        Assert.False(result.AllDisposable);
        Assert.Contains("src/App/bin/", result.RetainedEntries);
        Assert.True(File.Exists(Path.Combine(outsideDir, "precious.txt")));
    }

    [Fact]
    public void InspectionErrorsAndPathTraversal_ShouldFailClosed()
    {
        using var dir = new TempDir();
        var projectDir = SeedDotNetProjectArtifacts(dir.Root, "src/App", "App");

        // Path traversal and missing paths must fail closed.
        var traversal = IgnoredArtifactClassifier.Classify(dir.Root, ["../outside/"]);
        Assert.False(traversal.AllDisposable);

        var missing = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/nonexistent/"]);
        Assert.False(missing.AllDisposable);

        // An unreadable/exclusively locked file in bin/ must fail closed on inspection error.
        if (OperatingSystem.IsWindows())
        {
            var depsPath = Path.Combine(projectDir, "bin", "Release", "net10.0", "App.deps.json");
            using var exclusiveLock = new FileStream(depsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var lockedResult = IgnoredArtifactClassifier.Classify(dir.Root, ["src/App/bin/"]);
            Assert.False(lockedResult.AllDisposable);
        }
    }

    [Theory]
    [InlineData("tooling/Agentic.Tooling", "Agentic.Tooling", "agentic-tooling")]
    [InlineData("src/Widget", "Widget", "Widget")]
    public void InputsCopyRequiresRecordedIntermediateAndMatchingBuildInputs(string relative, string projectName, string outputName)
    {
        using var dir = new TempDir();
        var project = SeedDotNetProjectArtifacts(dir.Root, relative, projectName);
        var bin = Path.Combine(project, "bin", "Release", "net10.0");
        var obj = Path.Combine(project, "obj", "Release", "net10.0");
        var list = Path.Combine(obj, $"{projectName}.csproj.FileListAbsolute.txt");
        var dll = Path.Combine(bin, outputName + ".dll");
        File.WriteAllBytes(dll, MinimalPeBytes);
        File.AppendAllLines(list, [dll]);
        var intermediate = Path.Combine(obj, outputName + ".inputs.sha256");
        var copy = Path.Combine(bin, outputName + ".inputs.sha256");
        var projectHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            File.ReadAllBytes(Path.Combine(project, projectName + ".csproj"))));
        var manifest = $"# configuration=Release\n# target-framework=net10.0\n{relative}/{projectName}.csproj={projectHash}\n";
        IgnoredClassificationResult Inspect() => IgnoredArtifactClassifier.Classify(dir.Root, [relative + "/bin/", relative + "/obj/"]);

        File.WriteAllText(intermediate, manifest);
        File.Copy(intermediate, copy);
        Assert.False(Inspect().AllDisposable);
        File.AppendAllLines(list, [intermediate]);
        Assert.True(Inspect().AllDisposable);
        File.AppendAllText(copy, "manual edit");
        Assert.False(Inspect().AllDisposable);
        foreach (var invalid in new[]
        {
            "personal notes", manifest + "notes\n", manifest.Replace("Release", "Debug", StringComparison.Ordinal),
            manifest.Replace(projectHash, new string('0', 64), StringComparison.Ordinal), manifest + $"../outside.cs={projectHash}\n"
        })
        {
            File.WriteAllText(copy, invalid);
            File.WriteAllText(intermediate, invalid);
            Assert.False(Inspect().AllDisposable);
        }
    }

    [Fact]
    public void VersionedPublishRequiresMatchingProjectAndDependencyRecords()
    {
        using var dir = new TempDir();
        const string relative = "src/Codebelt.Agentic.Cli";
        var project = SeedDotNetProjectArtifacts(dir.Root, relative, "Codebelt.Agentic.Cli");
        var bin = Path.Combine(project, "bin", "Release", "net10.0");
        var obj = Path.Combine(project, "obj", "Release", "net10.0");
        var publish = Directory.CreateDirectory(Path.Combine(bin, "publish")).FullName;
        var list = Path.Combine(obj, "Codebelt.Agentic.Cli.csproj.FileListAbsolute.txt");
        var outputs = Path.Combine(obj, "PublishOutputs.79a8c6f636.txt");
        var assembly = typeof(IgnoredArtifactClassifier).Assembly.Location;
        var version = FileVersionInfo.GetVersionInfo(assembly).ProductVersion!;
        var later = (version[0] == '1' ? "2" : "1") + version[1..];

        // Exercise real assembly and apphost metadata without building another project.
        string[] names = OperatingSystem.IsWindows() ? ["agentic.dll", "agentic.exe"] : ["agentic.dll"];
        foreach (var name in names)
        {
            var image = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(assembly)!, name));
            File.WriteAllBytes(Path.Combine(publish, name), image);
            foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
            {
                var index = image.AsSpan().IndexOf(encoding.GetBytes(version));
                if (index >= 0) encoding.GetBytes(later).CopyTo(image, index);
            }
            File.WriteAllBytes(Path.Combine(bin, name), image);
            File.AppendAllLines(list, [Path.Combine(bin, name)]);
            File.AppendAllLines(outputs, [Path.Combine(publish, name)]);
        }

        IgnoredClassificationResult Inspect() => IgnoredArtifactClassifier.Classify(dir.Root, [relative + "/bin/", relative + "/obj/"]);
        var withoutDeps = Inspect();
        foreach (var name in names)
            Assert.Contains($"{relative}/bin/Release/net10.0/publish/{name}", withoutDeps.RetainedEntries);

        const string deps = "agentic.deps.json";
        static string Deps(string v) => """
            {"runtimeTarget":{"name":"net10.0"},"targets":{"net10.0":{"agentic/VERSION":{"runtime":{"agentic.dll":{}}}}},"libraries":{"agentic/VERSION":{"type":"project"}}}
            """.Replace("VERSION", v.Split('+')[0], StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(bin, deps), Deps(later));
        File.WriteAllText(Path.Combine(obj, deps), Deps(version));
        File.Copy(Path.Combine(obj, deps), Path.Combine(publish, deps));
        File.AppendAllLines(list, [Path.Combine(bin, deps)]);
        File.AppendAllLines(outputs, [Path.Combine(publish, deps)]);
        var intermediate = Path.Combine(obj, "agentic.dll");
        File.Copy(Path.Combine(bin, "agentic.dll"), intermediate);
        Assert.Contains($"{relative}/bin/Release/net10.0/publish/agentic.dll", Inspect().RetainedEntries);
        File.AppendAllLines(list, [intermediate]);
        var clean = Inspect();
        Assert.True(clean.AllDisposable, string.Join(", ", clean.RetainedEntries));

        File.WriteAllText(Path.Combine(publish, deps), Deps(later));
        Assert.False(Inspect().AllDisposable);
        File.WriteAllText(Path.Combine(publish, deps), Deps(version));
        if (OperatingSystem.IsWindows())
        {
            File.Copy(Environment.ProcessPath!, Path.Combine(publish, "agentic.exe"), true);
            Assert.Contains($"{relative}/bin/Release/net10.0/publish/agentic.exe", Inspect().RetainedEntries);
        }
        var dll = Path.Combine(publish, "agentic.dll");
        File.Copy(typeof(IgnoredArtifactClassifierTest).Assembly.Location, dll, true);
        Assert.Contains($"{relative}/bin/Release/net10.0/publish/agentic.dll", Inspect().RetainedEntries);
        File.WriteAllBytes(dll, MinimalPeBytes);
        Assert.Contains($"{relative}/bin/Release/net10.0/publish/agentic.dll", Inspect().RetainedEntries);
    }

    [Fact]
    public void PublishCopiesRequireBothSdkListAndMatchingBuildContent()
    {
        using var dir = new TempDir();
        var project = SeedDotNetProjectArtifacts(dir.Root, "App", "App");
        var bin = Path.Combine(project, "bin", "Release", "net10.0");
        var obj = Path.Combine(project, "obj", "Release", "net10.0");
        var publish = Directory.CreateDirectory(Path.Combine(bin, "publish")).FullName;
        var list = Path.Combine(obj, "PublishOutputs.012345abcf.txt");
        var copy = Path.Combine(publish, "App.dll");
        File.Copy(Path.Combine(bin, "App.dll"), copy);
        IgnoredClassificationResult Inspect() => IgnoredArtifactClassifier.Classify(dir.Root, ["App/bin/", "App/obj/"]);

        Assert.False(Inspect().AllDisposable);
        File.WriteAllLines(list, [copy]);
        Assert.True(Inspect().AllDisposable);
        File.AppendAllText(copy, "modified");
        Assert.Contains("App/bin/Release/net10.0/publish/App.dll", Inspect().RetainedEntries);
        File.WriteAllBytes(copy, MinimalPeBytes);
        File.AppendAllLines(list, [Path.Combine(dir.Root, "outside.txt")]);
        Assert.False(Inspect().AllDisposable);
        File.WriteAllLines(list, [copy]);
        File.WriteAllText(Path.Combine(publish, "notes.txt"), "preserve");
        File.WriteAllText(Path.Combine(publish, ".env"), "preserve");
        var blocked = Inspect();
        Assert.Contains("App/bin/Release/net10.0/publish/notes.txt", blocked.RetainedEntries);
        Assert.Contains("App/bin/Release/net10.0/publish/.env", blocked.RetainedEntries);
    }

    [Fact]
    public void DependencyManifestMismatchRequiresPublishedProjectVersionChangeOnly()
    {
        using var dir = new TempDir();
        var project = SeedDotNetProjectArtifacts(dir.Root, "App", "App");
        var bin = Path.Combine(project, "bin", "Release", "net10.0");
        var obj = Path.Combine(project, "obj", "Release", "net10.0");
        var publish = Directory.CreateDirectory(Path.Combine(bin, "publish")).FullName;
        var build = Path.Combine(bin, "App.deps.json");
        var intermediate = Path.Combine(obj, "App.deps.json");
        var copy = Path.Combine(publish, "App.deps.json");
        const string release = """
            {"runtimeTarget":{"name":"net10.0"},"targets":{"net10.0":{"App/1.0.0":{}}},"libraries":{"App/1.0.0":{"type":"project"}}}
            """;
        var preview = release.Replace("1.0.0", "1.0.0-alpha.1", StringComparison.Ordinal);
        File.WriteAllText(build, preview);
        File.WriteAllText(intermediate, release);
        IgnoredClassificationResult Inspect() => IgnoredArtifactClassifier.Classify(dir.Root, ["App/bin/", "App/obj/"]);
        Assert.False(Inspect().AllDisposable);
        File.WriteAllLines(Path.Combine(obj, "PublishOutputs.012345abcf.txt"), [copy]);
        Assert.False(Inspect().AllDisposable);
        File.Copy(intermediate, copy);
        Assert.True(Inspect().AllDisposable);
        File.WriteAllText(build, preview.Replace(":{}}", ":{\"extra\":1}}", StringComparison.Ordinal));
        Assert.False(Inspect().AllDisposable);
        File.WriteAllText(build, "invalid");
        Assert.False(Inspect().AllDisposable);
    }

    [Fact]
    public void PackSpecRequiresMatchingIdentityAndProjectOutput()
    {
        using var dir = new TempDir();
        var project = SeedDotNetProjectArtifacts(dir.Root, "App", "App");
        var spec = Path.Combine(project, "obj", "Release", "App.1.0.0.nuspec");
        var dll = Path.Combine(project, "bin", "Release", "net10.0", "App.dll");
        var xml = $"""
            <package xmlns="http://schemas.microsoft.com/packaging/2011/08/nuspec.xsd">
              <metadata><id>App</id><version>1.0.0</version><authors>Test</authors><description>Sample</description></metadata>
              <files><file src="{System.Security.SecurityElement.Escape(dll)}" target="lib/net10.0/App.dll" /></files>
            </package>
            """;
        bool Eligible() => IgnoredArtifactClassifier.Classify(dir.Root, ["App/bin/", "App/obj/"]).AllDisposable;
        File.WriteAllText(spec, xml);
        Assert.True(Eligible());
        File.WriteAllText(spec, xml.Replace("1.0.0", "2.0.0", StringComparison.Ordinal));
        Assert.False(Eligible());
        File.WriteAllText(spec, xml.Replace("App.dll", "unknown.txt", StringComparison.Ordinal));
        Assert.False(Eligible());
        File.WriteAllText(spec, "<package>");
        Assert.False(Eligible());
        File.WriteAllText(spec, xml);
        File.WriteAllBytes(Path.Combine(project, "bin", "Release", "App.1.0.0.nupkg"), MinimalZipBytes);
        Assert.False(Eligible());
    }

    internal static string SeedDotNetProjectArtifacts(string worktreeRoot, string projectRelativePath, string projectName)
    {
        var projectDir = Path.Combine(worktreeRoot, projectRelativePath);
        var objRoot = Path.Combine(projectDir, "obj");
        var objTfm = Path.Combine(objRoot, "Release", "net10.0");
        var binTfm = Path.Combine(projectDir, "bin", "Release", "net10.0");
        Directory.CreateDirectory(objTfm);
        Directory.CreateDirectory(binTfm);

        File.WriteAllText(Path.Combine(projectDir, $"{projectName}.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(objRoot, "project.assets.json"), "{ \"version\": 3, \"targets\": {}, \"project\": {} }");
        File.WriteAllText(Path.Combine(objRoot, "project.nuget.cache"), "{ \"version\": 2, \"dgSpecHash\": \"abc123\" }");
        File.WriteAllText(Path.Combine(objRoot, $"{projectName}.csproj.nuget.dgspec.json"), "{ \"format\": 1, \"restore\": {} }");
        File.WriteAllText(Path.Combine(objRoot, $"{projectName}.csproj.nuget.g.props"), "<Project ToolsVersion=\"14.0\" />");
        File.WriteAllText(Path.Combine(objTfm, ".NETCoreApp,Version=v10.0.AssemblyAttributes.cs"), "// <autogenerated />\nusing System;\n");
        File.WriteAllText(Path.Combine(objTfm, $"{projectName}.AssemblyInfo.cs"), "// <auto-generated />\nusing System;\n");
        File.WriteAllText(Path.Combine(objTfm, $"{projectName}.GlobalUsings.g.cs"), "// <auto-generated/>\nglobal using System;\n");
        File.WriteAllText(Path.Combine(objTfm, $"{projectName}.GeneratedMSBuildEditorConfig.editorconfig"), "is_global = true\n");
        File.WriteAllText(Path.Combine(objTfm, $"{projectName}.csproj.CoreCompileInputs.cache"), "hash");
        File.WriteAllText(Path.Combine(objTfm, $"{projectName}.Up2Date"), string.Empty);

        var dllPath = Path.Combine(binTfm, $"{projectName}.dll");
        var pdbPath = Path.Combine(binTfm, $"{projectName}.pdb");
        var depsPath = Path.Combine(binTfm, $"{projectName}.deps.json");
        var runtimeConfigPath = Path.Combine(binTfm, $"{projectName}.runtimeconfig.json");
        File.WriteAllBytes(dllPath, MinimalPeBytes);
        File.WriteAllBytes(pdbPath, MinimalPortablePdbBytes);
        File.WriteAllText(depsPath, "{ \"runtimeTarget\": { \"name\": \".NETCoreApp,Version=v10.0\" }, \"targets\": {} }");
        File.WriteAllText(runtimeConfigPath, "{ \"runtimeOptions\": { \"tfm\": \"net10.0\" } }");

        File.WriteAllLines(Path.Combine(objTfm, $"{projectName}.csproj.FileListAbsolute.txt"),
            [dllPath, pdbPath, depsPath, runtimeConfigPath]);

        return projectDir;
    }

    internal static void SeedTestResults(string worktreeRoot, string relativePath)
    {
        var resultsDir = Path.Combine(worktreeRoot, relativePath);
        Directory.CreateDirectory(resultsDir);
        File.WriteAllText(Path.Combine(resultsDir, "run.trx"), "<?xml version=\"1.0\"?><TestRun id=\"1\" xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\" />");
        File.WriteAllText(Path.Combine(resultsDir, "coverage.opencover.xml"), "<?xml version=\"1.0\"?><CoverageSession />");
        File.WriteAllText(Path.Combine(resultsDir, "coverage.cobertura.xml"), "<?xml version=\"1.0\"?><coverage line-rate=\"1\" />");
        File.WriteAllText(Path.Combine(resultsDir, "results.junit.xml"), "<?xml version=\"1.0\"?><testsuites><testsuite name=\"T\" /></testsuites>");
    }

    internal static bool TryCreateDirectoryLinkOrJunction(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception) when (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            process?.WaitForExit(5000);
            return process?.ExitCode == 0 && Directory.Exists(linkPath);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("agentic-artifacts-").FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
