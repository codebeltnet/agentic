using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The input key that lets <see cref="FileBasedAppBuild"/> skip MSBuild for an unchanged file-based app. It must
/// change with every build input it covers and refuse (null) whenever it cannot establish the inputs on its own.
/// </summary>
public class FileBasedAppBuildTest : Test
{
    public FileBasedAppBuildTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void InputKey_ShouldStayEqualForUnchangedInputsAndChangeWithEveryCoveredInput()
    {
        using var root = new TempDirectory();
        var app = Write(root, "app/app.cs", "#!/usr/bin/env dotnet\n#:property TargetFramework=net10.0\n#:include lib/Shared.cs\n// comment\nConsole.WriteLine(Shared.Value);\n");
        var shared = Write(root, "app/lib/Shared.cs", "static class Shared { public const int Value = 1; }\n");

        var key = FileBasedAppBuild.InputKey(app, "10.0.100");

        Assert.NotNull(key);
        Assert.Equal(key, FileBasedAppBuild.InputKey(app, "10.0.100"));
        Assert.NotEqual(key, FileBasedAppBuild.InputKey(app, "10.0.200"));
        File.WriteAllText(shared, "static class Shared { public const int Value = 2; }\n");
        var changedInclude = FileBasedAppBuild.InputKey(app, "10.0.100");
        Assert.NotEqual(key, changedInclude);
        File.AppendAllText(app, "// edited\n");
        Assert.NotEqual(changedInclude, FileBasedAppBuild.InputKey(app, "10.0.100"));
    }

    [Theory]
    [InlineData("#:project ../other/other.csproj\nreturn 0;\n")]
    [InlineData("#:include lib/*.cs\nreturn 0;\n")]
    [InlineData("#:include lib/missing.cs\nreturn 0;\n")]
    [InlineData("#:property Root=$(MSBuildProjectDirectory)\nreturn 0;\n")]
    [InlineData("/* header */\n#:include lib/Shared.cs\nreturn 0;\n")]
    public void InputKey_ShouldRefuseInputsItCannotEstablish(string content)
    {
        using var root = new TempDirectory();
        Write(root, "app/lib/Shared.cs", "static class Shared { }\n");
        var app = Write(root, "app/app.cs", content);

        Assert.Null(FileBasedAppBuild.InputKey(app, "10.0.100"));
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("global.json")]
    [InlineData("NuGet.Config")]
    public void InputKey_ShouldRefuseAnAppUnderAmbientBuildConfiguration(string ambient)
    {
        using var root = new TempDirectory();
        var app = Write(root, "app/nested/app.cs", "return 0;\n");
        Write(root, ambient, "{}");

        Assert.Null(FileBasedAppBuild.InputKey(app, "10.0.100"));
    }

    [Fact]
    public void StampedAssembly_ShouldOnlyVouchForTheRecordedOutputOfTheSameInputs()
    {
        using var root = new TempDirectory();
        var assembly = Write(root, "bin/app.dll", "dll");
        var runtimeConfig = Write(root, "bin/app.runtimeconfig.json", "{}");
        const string inputs = "sdk 10.0.100\n. ABC\n";

        Assert.Equal(assembly, FileBasedAppBuild.StampedAssembly(inputs + "target " + assembly + "\n", inputs, "app", root.Path));
        Assert.Null(FileBasedAppBuild.StampedAssembly(inputs + "target " + assembly + "\n", inputs, "app", root.File("other-artifacts")));
        Assert.Null(FileBasedAppBuild.StampedAssembly(inputs, inputs, "app"));
        Assert.Null(FileBasedAppBuild.StampedAssembly("sdk 10.0.200\n. ABC\ntarget " + assembly + "\n", inputs, "app"));
        Assert.Null(FileBasedAppBuild.StampedAssembly(inputs + "target " + root.File("other.dll") + "\n", inputs, "app"));
        Assert.Null(FileBasedAppBuild.StampedAssembly(inputs + "target bin/app.dll\n", inputs, "app"));
        File.Delete(runtimeConfig);
        Assert.Null(FileBasedAppBuild.StampedAssembly(inputs + "target " + assembly + "\n", inputs, "app"));
    }

    /// <summary>
    /// Pays for real SDK builds: output of an earlier configuration beside the current one must never be returned,
    /// neither right after a rebuild nor from the input stamp on a later call.
    /// </summary>
    [Fact]
    public async Task BuildAsync_ShouldReturnTheExactOutputOfTheCurrentBuildDespiteStaleSiblingOutput()
    {
        using var root = new TempDirectory();
        var app = Write(root, "app/app.cs", "#:property TargetFramework=net10.0\n#:property RollForward=Major\nConsole.WriteLine(1);\n");
        var cache = root.File("cache");
        var token = TestContext.Current.CancellationToken;

        var first = await FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, TimeSpan.FromMinutes(5), token, cache);

        // An earlier configuration's output that sorts before the current one.
        var stale = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(first)!)!, "aaa-stale");
        Directory.CreateDirectory(stale);
        File.Copy(first, Path.Combine(stale, "app.dll"));
        File.WriteAllText(Path.Combine(stale, "app.runtimeconfig.json"), "{}");
        File.AppendAllText(app, "Console.WriteLine(2);\n");

        var rebuilt = await FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, TimeSpan.FromMinutes(5), token, cache);
        var stamped = await FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, TimeSpan.FromMinutes(5), token, cache);

        Assert.Equal(first, rebuilt);
        Assert.Equal(first, stamped);
        Assert.StartsWith(cache, first, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildAsync_ShouldExecuteTheCurrentIncludeAndRecoverADeletedAssembly()
    {
        using var root = new TempDirectory();
        var app = Write(root, "app/app.cs", """
            #:property TargetFramework=net10.0
            #:property RollForward=Major
            #:include parts/Value.cs
            #if AMBIENT
            Console.WriteLine($"{Value.Text}:ambient");
            #else
            Console.WriteLine(Value.Text);
            #endif
            """);
        var included = Write(root, "app/parts/Value.cs", "static class Value { public const string Text = \"A\"; }");
        var cache = root.File("cache");
        var timeout = TimeSpan.FromMinutes(2);
        var token = TestContext.Current.CancellationToken;

        async Task<string> BuildAndRunAsync(string expected)
        {
            var assembly = await FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, timeout, token, cache);
            var lines = new List<string>();
            var result = await ChildProcess.RunAsync(new ChildProcessRequest("dotnet", [assembly], Path.GetDirectoryName(app)!, Timeout: timeout),
                (line, isError) => { if (!isError) lines.Add(line); }, onStarted: null, token);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expected, Assert.Single(lines));
            return assembly;
        }

        await BuildAndRunAsync("A");
        File.WriteAllText(included, "static class Value { public const string Text = \"B\"; }");
        await BuildAndRunAsync("B");
        File.WriteAllText(included, "static class Value { public const string Text = \"A\"; }");
        var assembly = await BuildAndRunAsync("A");
        File.Delete(assembly);
        await BuildAndRunAsync("A");

        var ambient = Write(root, "app/Directory.Build.props", "<Project><PropertyGroup><DefineConstants>AMBIENT</DefineConstants></PropertyGroup></Project>");
        await BuildAndRunAsync("A:ambient");
        File.Delete(ambient);
        await BuildAndRunAsync("A");
    }

    [Fact]
    public void DefaultCacheRoot_ShouldBeScopedPerUser()
    {
        Assert.Contains(PrivateCacheDirectory.CurrentUserTag(), Path.GetFileName(FileBasedAppBuild.DefaultCacheRoot), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_ShouldRejectSymlinkedCacheDirectory()
    {
        using var root = new TempDirectory();
        var app = Write(root, "app/app.cs", "Console.WriteLine(1);\n");
        var realCache = root.File("real-cache");
        Directory.CreateDirectory(realCache);
        var linkedCache = root.File("linked-cache");
        await CreateDirectoryLinkAsync(linkedCache, realCache);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken, linkedCache));
    }

    [Fact]
    public async Task BuildAsync_ShouldRejectCacheDirectoryWritableByOthers()
    {
        using var root = new TempDirectory();
        var app = Write(root, "app/app.cs", "Console.WriteLine(1);\n");
        var cache = root.File("shared-cache");
        Directory.CreateDirectory(cache);
        if (OperatingSystem.IsWindows())
        {
            GrantUsersWrite(cache);
        }
        else
        {
            File.SetUnixFileMode(cache, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken, cache));
    }

    [Fact]
    public async Task BuildAsync_ShouldIgnoreTamperedStampPointingOutsideArtifactsDirectory()
    {
        using var root = new TempDirectory();
        var app = Write(root, "app/app.cs", "#:property TargetFramework=net10.0\n#:property RollForward=Major\nConsole.WriteLine(1);\n");
        var cache = root.File("cache");
        var token = TestContext.Current.CancellationToken;

        var built = await FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, TimeSpan.FromMinutes(2), token, cache);
        var stamp = Directory.GetFiles(cache, "*.inputs").Single();
        var plantedDir = root.File("planted");
        var plantedDll = Write(root, "planted/app.dll", "fake");
        Write(root, "planted/app.runtimeconfig.json", "{}");
        var stampText = await File.ReadAllTextAsync(stamp, token);
        var tampered = stampText.Replace(built, plantedDll, StringComparison.Ordinal);
        PrivateCacheDirectory.WritePrivateTextAtomic(stamp, tampered);

        var resolved = await FileBasedAppBuild.BuildAsync(app, TestOutput.WriteLine, TimeSpan.FromMinutes(2), token, cache);

        Assert.NotEqual(plantedDll, resolved);
        Assert.Equal(built, resolved);
        Assert.False(PrivateCacheDirectory.IsPathInsideDirectory(plantedDll, cache));
        Assert.True(Directory.Exists(plantedDir));
    }

    private static async Task CreateDirectoryLinkAsync(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var result = await SkillScript.RunAsync(
            "pwsh",
            ["-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path $env:FBA_LINK_PATH -Target $env:FBA_LINK_TARGET | Out-Null"],
            Path.GetDirectoryName(link)!,
            new Dictionary<string, string> { ["FBA_LINK_PATH"] = link, ["FBA_LINK_TARGET"] = target },
            TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, $"Junction creation failed: {result.Stdout} {result.Stderr}");
    }

    [SupportedOSPlatform("windows")]
    private static void GrantUsersWrite(string directory)
    {
        var info = new DirectoryInfo(directory);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    private static string Write(TempDirectory root, string relative, string content)
    {
        var path = root.File(relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
}
