using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Build invalidation of the transitional <c>scripts/validate-local.ps1</c> shim and its shared
/// <c>scripts/agentic-tooling.ps1</c> build helper. The shim runs the
/// built scheduler and asks MSBuild to build only when a build input changed since the last successful build. The real
/// shim runs against a copy of its layout with a fake <c>dotnet</c> first on <c>PATH</c> that records each call, so the
/// tests observe the decision without paying for real builds.
/// </summary>
public class ValidateLocalShimTest : Test
{
    public ValidateLocalShimTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Shim_ShouldBuildOnFirstUseAndNotAgainWhileNothingChanged()
    {
        using var shim = new ShimFixture();

        Assert.True(await shim.RunAsync(), "the first call builds");
        Assert.False(await shim.RunAsync(), "an unchanged layout reuses the build");
        Assert.Contains("validate-local", shim.LastCalls[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shim_ShouldRebuildWhenASourceIsAddedWithAnOlderTimestamp()
    {
        using var shim = await ShimFixture.BuiltAsync();
        var added = shim.Write("tooling/src/Agentic.Tooling/Added.cs", "internal static class Added { }");
        File.SetLastWriteTimeUtc(added, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(await shim.RunAsync(), "a copied or checked-out file keeps an old timestamp and must still count");
    }

    [Fact]
    public async Task Shim_ShouldRebuildWhenASourceChangesButKeepsItsTimestamp()
    {
        using var shim = await ShimFixture.BuiltAsync();
        var program = shim.PathOf("tooling/src/Agentic.Tooling/Program.cs");
        var timestamp = File.GetLastWriteTimeUtc(program);
        await File.AppendAllTextAsync(program, "// edited\n", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(program, timestamp);

        Assert.True(await shim.RunAsync());
    }

    [Fact]
    public async Task Shim_ShouldRebuildWhenASourceIsDeleted()
    {
        using var shim = await ShimFixture.BuiltAsync(("tooling/src/Agentic.Tooling/Obsolete.cs", "internal static class Obsolete { }"));
        File.Delete(shim.PathOf("tooling/src/Agentic.Tooling/Obsolete.cs"));

        Assert.True(await shim.RunAsync(), "deleting a source makes nothing newer, yet the old assembly still contains it");
    }

    [Theory]
    [InlineData("tooling/src/Agentic.Tooling/Agentic.Tooling.csproj")]
    [InlineData("tooling/Directory.Build.props")]
    [InlineData("tooling/Directory.Packages.props")]
    [InlineData("tooling/global.json")]
    [InlineData("scripts/eval-runners/windows-owned-process.cs")]
    [InlineData("scripts/eval-runners/eval-readiness.cs")]
    public async Task Shim_ShouldRebuildWhenProjectPackageOrSdkConfigurationChanges(string relativePath)
    {
        using var shim = await ShimFixture.BuiltAsync();
        await File.AppendAllTextAsync(shim.PathOf(relativePath), "\n", TestContext.Current.CancellationToken);

        Assert.True(await shim.RunAsync(), $"{relativePath} is a build input");
    }

    [Fact]
    public async Task Shim_ShouldRebuildWhenMsBuildConfigurationIsAdded()
    {
        using var shim = await ShimFixture.BuiltAsync();
        shim.Write("tooling/Directory.Build.targets", "<Project />");

        Assert.True(await shim.RunAsync());
    }

    [Fact]
    public async Task Shim_ShouldRebuildWhenTheInstalledSdksChange()
    {
        using var shim = await ShimFixture.BuiltAsync();
        Directory.CreateDirectory(shim.PathOf("fake-dotnet/sdk/11.0.100"));

        Assert.True(await shim.RunAsync(), "a new SDK can change the compiler and analyzers");
    }

    [Fact]
    public async Task Shim_ShouldIgnoreItsOwnBuildOutput()
    {
        using var shim = await ShimFixture.BuiltAsync();
        shim.Write("tooling/src/Agentic.Tooling/obj/Release/net10.0/generated.cs", "// generated");
        shim.Write("tooling/src/Agentic.Tooling/bin/Release/net10.0/extra.json", "{}");

        Assert.False(await shim.RunAsync());
    }

    [Fact]
    public async Task Shim_ShouldReportAFailedBuildAndRetryItOnTheNextCall()
    {
        using var shim = await ShimFixture.BuiltAsync();
        await File.AppendAllTextAsync(shim.PathOf("tooling/src/Agentic.Tooling/Program.cs"), "// broken\n", TestContext.Current.CancellationToken);

        shim.BuildExitCode = 3;
        var failed = await shim.InvokeAsync();
        TestOutput.WriteLine(failed.Stderr);
        Assert.Equal(3, failed.ExitCode);
        Assert.Contains("[FAILED] agentic-tooling build | exit 3", failed.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(shim.LastCalls, call => call.Contains("validate-local", StringComparison.Ordinal));

        shim.BuildExitCode = 0;
        Assert.True(await shim.RunAsync(), "a failed build is not recorded as the last successful one");
        Assert.False(await shim.RunAsync());
    }

    private sealed class ShimFixture : IDisposable
    {
        private readonly TempDirectory root = new();

        public ShimFixture()
        {
            Directory.CreateDirectory(PathOf("scripts/eval-runners"));
            File.Copy(SkillScript.Path("scripts/validate-local.ps1"), PathOf("scripts/validate-local.ps1"));
            File.Copy(SkillScript.Path("scripts/agentic-tooling.ps1"), PathOf("scripts/agentic-tooling.ps1"));
            Write("scripts/eval-runners/windows-owned-process.cs", "// owned process");
            Write("scripts/eval-runners/eval-readiness.cs", "// readiness");
            Write("tooling/Directory.Build.props", "<Project />");
            Write("tooling/Directory.Packages.props", "<Project />");
            Write("tooling/global.json", "{}");
            Write("tooling/src/Agentic.Tooling/Agentic.Tooling.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("tooling/src/Agentic.Tooling/Program.cs", "return 0;\n");
            Directory.CreateDirectory(PathOf("fake-dotnet/sdk/10.0.100"));
            if (OperatingSystem.IsWindows())
            {
                Write("fake-dotnet/dotnet.cmd", """
                    @echo off
                    >>"%FAKE_DOTNET_LOG%" echo %*
                    if /I not "%~1"=="build" exit /b 0
                    if not "%FAKE_DOTNET_BUILD_EXIT%"=="0" exit /b %FAKE_DOTNET_BUILD_EXIT%
                    for %%I in ("%FAKE_DOTNET_ASSEMBLY%") do if not exist "%%~dpI" mkdir "%%~dpI"
                    type nul > "%FAKE_DOTNET_ASSEMBLY%"
                    exit /b 0
                    """.Replace("\n", "\r\n", StringComparison.Ordinal));
            }
            else
            {
                var fake = Write("fake-dotnet/dotnet", """
                    #!/bin/sh
                    printf '%s\n' "$*" >> "$FAKE_DOTNET_LOG"
                    [ "$1" = "build" ] || exit 0
                    [ "$FAKE_DOTNET_BUILD_EXIT" = "0" ] || exit "$FAKE_DOTNET_BUILD_EXIT"
                    mkdir -p "$(dirname "$FAKE_DOTNET_ASSEMBLY")"
                    : > "$FAKE_DOTNET_ASSEMBLY"
                    """);
                File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public int BuildExitCode { get; set; }

        public IReadOnlyList<string> LastCalls { get; private set; } = [];

        public static async Task<ShimFixture> BuiltAsync(params (string Path, string Content)[] extraFiles)
        {
            var fixture = new ShimFixture();
            foreach (var (path, content) in extraFiles)
            {
                fixture.Write(path, content);
            }

            Assert.True(await fixture.RunAsync(), "the fixture starts from a successful build");
            return fixture;
        }

        public string PathOf(string relative) => Path.Combine(root.Path, relative.Replace('/', Path.DirectorySeparatorChar));

        public string Write(string relative, string content)
        {
            var path = PathOf(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        /// <summary>Runs the shim successfully and reports whether it asked <c>dotnet</c> to build.</summary>
        public async Task<bool> RunAsync()
        {
            var result = await InvokeAsync();
            Assert.True(result.ExitCode == 0, $"the shim failed with {result.ExitCode}: {result.Stderr}");
            Assert.Contains(LastCalls, call => call.Contains("validate-local", StringComparison.Ordinal) && call.Contains("--list-suites", StringComparison.Ordinal));
            return LastCalls.Any(call => call.StartsWith("build ", StringComparison.Ordinal));
        }

        public async Task<SkillScriptResult> InvokeAsync()
        {
            var log = PathOf("fake-dotnet.log");
            File.Delete(log);
            var environment = new Dictionary<string, string>
            {
                ["PATH"] = PathOf("fake-dotnet") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["FAKE_DOTNET_LOG"] = log,
                ["FAKE_DOTNET_ASSEMBLY"] = PathOf("tooling/src/Agentic.Tooling/bin/Release/net10.0/agentic-tooling.dll"),
                ["FAKE_DOTNET_BUILD_EXIT"] = BuildExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            var result = await SkillScript.RunAsync(
                "pwsh",
                ["-NoProfile", "-NonInteractive", "-File", PathOf("scripts/validate-local.ps1"), "-ListSuites"],
                root.Path,
                environment,
                TestContext.Current.CancellationToken);
            LastCalls = File.Exists(log) ? [.. (await File.ReadAllLinesAsync(log, TestContext.Current.CancellationToken)).Select(line => line.Trim())] : [];
            return result;
        }

        public void Dispose() => root.Dispose();
    }
}
