using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Agentic.Tooling.Execution;
using Xunit;

namespace Agentic.Tooling.Tests;

// TEMPORARY root-cause diagnostics for the versionless dnx failures on PR #55; remove once the cause is established.
public sealed partial class AgenticCliPackageTest
{
    private const string DiagnosticsVariable = "AGENTIC_DNX_DIAGNOSTICS";

    /// <summary>
    /// Reports how <c>dnx</c> resolves and behaves on this host: every dotnet and dnx candidate on PATH, the shim that
    /// <see cref="ExecutableResolver"/> selects and its contents, the installed and selected SDKs, and the same commands,
    /// from the same isolated consumer and package as the dnx tests, through every launch route, without and with a
    /// consumer global.json pin. It asserts nothing; the file that AGENTIC_DNX_DIAGNOSTICS names also receives the report.
    /// </summary>
    [Fact]
    public async Task Diagnostics_ShouldReportHowDnxResolvesAndBehavesOnThisHost()
    {
        var report = new StringBuilder();
        try
        {
            await DiagnoseAsync(report);
        }
        catch (Exception exception)
        {
            report.AppendLine($"DIAGNOSTICS FAILED: {exception}");
        }
        finally
        {
            TestOutput.WriteLine(report.ToString());
            if (Environment.GetEnvironmentVariable(DiagnosticsVariable) is { Length: > 0 } file)
            {
                File.WriteAllText(file, report.ToString());
            }
        }
    }

    private async Task DiagnoseAsync(StringBuilder report)
    {
        void Line(string text) => report.AppendLine(text);

        Line($"== host: {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}; test runtime {RuntimeInformation.FrameworkDescription}; package {PackageId} {tool.Version}");
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_HOST_PATH", "DOTNET_INSTALL_DIR", "DOTNET_MULTILEVEL_LOOKUP", "DOTNET_CLI_HOME", "MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBUILD_EXE_PATH", "PATHEXT", "ComSpec" })
        {
            Line($"{name}={Environment.GetEnvironmentVariable(name) ?? "<unset>"}");
        }

        Line("== PATH in order, with every dotnet and dnx candidate");
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            List<string> candidates;
            try
            {
                var directory = entry.Trim().Trim('"');
                candidates = Directory.Exists(directory)
                    ? Directory.EnumerateFiles(directory).Where(path => Path.GetFileNameWithoutExtension(path) is "dotnet" or "dnx").Order(StringComparer.Ordinal).Select(DescribeFile).ToList()
                    : [];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                candidates = [$"unreadable: {exception.Message}"];
            }

            Line($"  {entry}{(candidates.Count == 0 ? string.Empty : " -> " + string.Join(", ", candidates))}");
        }

        var dnx = ExecutableResolver.Resolve("dnx");
        var dotnet = ExecutableResolver.Resolve("dotnet");
        Line($"== ExecutableResolver: dnx -> {DescribeFile(dnx)} at {dnx}; dotnet -> {dotnet}");
        var shim = File.ReadAllText(dnx);
        if (shim.Contains('\0', StringComparison.Ordinal))
        {
            Line($"== {dnx} is a binary, not a script");
        }
        else
        {
            Line($"== shim selects the newest SDK itself: {shim.Contains("--list-sdks", StringComparison.Ordinal)}; Windows shim returns dotnet's exit code explicitly: {shim.Contains("exit /b %ERRORLEVEL%", StringComparison.OrdinalIgnoreCase)}");
            Line($"== shim contents ({dnx}):");
            Line(shim.TrimEnd());
        }

        using var consumer = new Consumer(tool, Launcher.Dnx);
        Line($"== installed SDKs (dotnet --list-sdks): {string.Join(", ", tool.Sdks)}; the dnx tests expect SDK {consumer.SdkMajor}");
        var warmup = await consumer.DnxAsync(["--version"]);
        Line($"== warm-up through the dnx tests' own launcher: exit {Code(warmup.ExitCode)}, {warmup.Elapsed.TotalMilliseconds:F0} ms, stdout [{Tail(warmup.Stdout)}], stderr [{Tail(warmup.Stderr)}]");

        // Mirrors Consumer.RunAsync, so every route runs in the dnx tests' isolated environment.
        var home = consumer.CliHome;
        var environment = new Dictionary<string, string>
        {
            ["DOTNET_CLI_HOME"] = home,
            ["HOME"] = home,
            ["APPDATA"] = Path.Combine(home, "appdata"),
            ["XDG_CONFIG_HOME"] = Path.Combine(home, "config"),
            ["NUGET_PACKAGES"] = consumer.Packages,
            ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(home, "http-cache"),
            ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(home, "plugins-cache"),
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
        };
        var script = Path.Combine(consumer.Root, "run-dnx.ps1");
        // The contributor-package job's own PowerShell invocation.
        File.WriteAllText(script, "$arguments = $env:AGENTIC_DNX_ARGS -split \"`n\"\n& $arguments[0] $arguments[1..($arguments.Length - 1)]\nexit $LASTEXITCODE\n");

        var scenarios = new (string Name, string Expected, string[] Arguments)[]
        {
            ("--version", $"exit 0 and {tool.Version}", [PackageId, "--yes", "--", "--version"]),
            ("unknown capability", "exit 2", [PackageId, "--yes", "--", "no-such-capability"]),
        };
        foreach (var pinned in new[] { false, true })
        {
            var globalJson = Path.Combine(consumer.Root, "global.json");
            if (pinned)
            {
                File.WriteAllText(globalJson, """{ "sdk": { "version": "8.0.100", "rollForward": "disable" } }""");
            }
            else
            {
                File.Delete(globalJson);
            }

            var state = pinned ? "global.json pins 8.0.100 (rollForward disable)" : "no global.json";
            var selected = await OwnedAsync("dotnet", ["--version"]);
            Line($"== {state}: dotnet --version -> {selected}");
            foreach (var (name, expected, arguments) in scenarios)
            {
                Line($"-- {state} | dnx ... {name} | expected {expected}");
                Line($"   Agentic ChildProcess (ExecutableResolver + {(OperatingSystem.IsWindows() ? "WindowsOwnedProcess" : "Process")}): {await OwnedAsync("dnx", arguments)}");
                Line($"   Process.Start of the resolved shim: {await StartAsync(dnx, arguments)}");
                Line(OperatingSystem.IsWindows()
                    ? $"   cmd.exe /d /c dnx ...: {await StartAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/d", "/c", "dnx", .. arguments])}"
                    : $"   /bin/sh -c 'dnx \"$@\"': {await StartAsync("/bin/sh", ["-c", "dnx \"$@\"", "sh", .. arguments])}");
                Line($"   pwsh & dnx ... (the contributor-package job's route): {await StartAsync("pwsh", ["-NoProfile", "-NonInteractive", "-File", script], string.Join('\n', ["dnx", .. arguments]))}");
                Line($"   Agentic ChildProcess, dotnet dnx ...: {await OwnedAsync("dotnet", ["dnx", .. arguments])}");
            }
        }

        File.Delete(Path.Combine(consumer.Root, "global.json"));

        async Task<string> OwnedAsync(string fileName, string[] arguments)
        {
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var outcome = await ChildProcess.RunAsync(new ChildProcessRequest(fileName, arguments, consumer.Root, environment, TimeSpan.FromMinutes(2)),
                (line, isStderr) => { lock (stdout) { (isStderr ? stderr : stdout).AppendLine(line); } }, onStarted: null, TestContext.Current.CancellationToken);
            return $"exit {Code(outcome.ExitCode)}, {outcome.Elapsed.TotalMilliseconds:F0} ms, ownership {outcome.Ownership}, processes {outcome.Accounting?.TotalProcesses.ToString() ?? "n/a"}, " +
                $"timed out {outcome.TimedOut}, lingering {outcome.LingeringProcesses}, stdout [{Tail(stdout.ToString())}], stderr [{Tail(stderr.ToString())}]";
        }

        async Task<string> StartAsync(string fileName, string[] arguments, string? dnxArguments = null)
        {
            var info = new ProcessStartInfo(fileName) { WorkingDirectory = consumer.Root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            foreach (var (key, value) in environment)
            {
                info.Environment[key] = value;
            }

            if (dnxArguments is not null)
            {
                info.Environment["AGENTIC_DNX_ARGS"] = dnxArguments;
            }

            var clock = Stopwatch.StartNew();
            using var process = Process.Start(info)!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            int? exit = null;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                exit = process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
            }

            return $"exit {Code(exit)}, {clock.Elapsed.TotalMilliseconds:F0} ms, stdout [{Tail(await stdout)}], stderr [{Tail(await stderr)}]";
        }
    }

    private static string DescribeFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var link = info.LinkTarget is { } target ? $", link -> {target}" : string.Empty;
            return $"{info.Name} [{info.Length} B, sha256 {Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))[..12]}{link}]";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"{Path.GetFileName(path)} [unreadable: {exception.Message}]";
        }
    }

    private static string Code(int? exit) => exit is { } code ? $"{code} (0x{code:X8}, low byte {code & 0xFF})" : "none (killed)";

    private static string Tail(string text)
    {
        var joined = string.Join(" / ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3));
        return joined.Length > 300 ? joined[..300] + "..." : joined;
    }
}
