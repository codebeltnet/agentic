using System.Runtime.Versioning;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Microsoft.Win32;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Host environment integrity (CODING_STANDARDS.md): a .NET SDK first run in a fresh <c>DOTNET_CLI_HOME</c> adds its global tool
/// directory to the persistent user <c>PATH</c> unless <c>DOTNET_ADD_GLOBAL_TOOLS_TO_PATH</c> is <c>false</c>. Every
/// Agentic process start forces that value after the environment is cleared, filtered and merged, whatever the parent
/// supplied. Each case drives a real SDK first run through the real launcher. It first confirms, with a harmless shell,
/// that the launcher delivers <c>false</c>, so a regression fails before the SDK could touch the host. On Windows it then
/// compares the persistent User and Machine <c>PATH</c> before and after. Each case uses its own isolated CLI home
/// directory and a 60-second process timeout, so it does not require process-timing serialization.
/// </summary>
[Trait("Category", "Integration")]
public sealed class HostEnvironmentIntegrityTest(ITestOutputHelper output) : Test(output)
{
    private const string Variable = RunnerEnvironment.AddGlobalToolsToPathVariable;

    public static TheoryData<string, string?> Cases()
    {
        var data = new TheoryData<string, string?>();
        foreach (var launcher in new[] { "child-cleared", "child-inherited", "runner" })
        {
            foreach (var parent in new[] { null, "true", "false" })
            {
                data.Add(launcher, parent);
            }
        }

        return data;
    }

    [Fact]
    public void CreateProbeEnvironment_ShouldDisableTheGlobalToolPathWrite()
    {
        Assert.Equal("false", ProbeEnvironment.CreateProbeEnvironment()[Variable]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Launch_ShouldRunAnSdkFirstRunWithoutTouchingThePersistentPath(string launcher, string? parent)
    {
        using var temp = new TempDirectory();
        var cliHome = Directory.CreateDirectory(temp.File("cli-home")).FullName;
        var environment = Environment(cliHome, parent);

        var seen = (await LaunchAsync(launcher, RunnerEnvironment.ResolvePowerShellPath(),
            ["-NoProfile", "-NonInteractive", "-Command", $"$env:{Variable}"], temp.Path, environment)).Trim();
        Assert.True(seen == "false", $"{launcher} delivered {Variable}='{seen}' for parent value '{parent ?? "<absent>"}'; the SDK was not started");

        var before = PersistentPath.Read();
        var sdk = await LaunchAsync(launcher, ExecutableResolver.Resolve("dotnet"), ["help"], temp.Path, environment);
        var after = PersistentPath.Read();

        var files = Directory.GetFiles(cliHome, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToArray();
        TestOutput.WriteLine($"{launcher}, parent '{parent ?? "<absent>"}': {string.Join(", ", files)}");
        Assert.True(files.Any(name => name!.EndsWith(".dotnetFirstUseSentinel", StringComparison.Ordinal)), $"the SDK ran its first run in the fresh home: {sdk}");
        Assert.DoesNotContain(files, name => name!.EndsWith(".toolpath.sentinel", StringComparison.Ordinal));
        Assert.Equal(before, after);
    }

    private static Dictionary<string, string> Environment(string cliHome, string? parent)
    {
        var environment = ProbeEnvironment.CreateProbeEnvironment();
        environment.Remove(Variable);
        if (parent is not null) environment[Variable] = parent;
        var dotnetRoot = System.Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot)) environment["DOTNET_ROOT"] = dotnetRoot;
        environment["HOME"] = cliHome;
        environment["DOTNET_CLI_HOME"] = cliHome;
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["DOTNET_NOLOGO"] = "1";
        // The test itself keeps the host clean: no developer certificate in the user's store.
        environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        return environment;
    }

    private static async Task<string> LaunchAsync(string launcher, string fileName, IReadOnlyList<string> arguments, string workingDirectory, Dictionary<string, string> environment)
    {
        var token = TestContext.Current.CancellationToken;
        if (launcher == "runner")
        {
            var result = await RunnerEnvironment.InvokeProcessAsync(fileName, arguments, workingDirectory, environment, timeoutSeconds: 60, ownWindowsProcessTree: true, cancellationToken: token);
            Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
            return result.Stdout;
        }

        var lines = new System.Text.StringBuilder();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(fileName, arguments, workingDirectory, environment, TimeSpan.FromSeconds(60), ClearEnvironment: launcher == "child-cleared"),
            (line, error) =>
            {
                if (!error) lock (lines) lines.AppendLine(line);
            },
            null, token);
        Assert.True(outcome.ExitCode == 0, lines.ToString());
        return lines.ToString();
    }

    /// <summary>The persistent User and Machine <c>PATH</c> exactly as stored, unexpanded; empty outside Windows.</summary>
    internal static class PersistentPath
    {
        public static string Read() => OperatingSystem.IsWindows() ? ReadWindows() : string.Empty;

        [SupportedOSPlatform("windows")]
        private static string ReadWindows() =>
            $"User[{Value(Registry.CurrentUser, "Environment")}]|Machine[{Value(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment")}]";

        [SupportedOSPlatform("windows")]
        private static string Value(RegistryKey hive, string subKey)
        {
            using var key = hive.OpenSubKey(subKey);
            var value = key?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return value is null ? "<absent>" : $"{key!.GetValueKind("Path")}:{value}";
        }
    }
}
