using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Runs the packed <c>Codebelt.Agentic.Cli</c> tool as a skill does, <c>dnx Codebelt.Agentic.Cli --yes -- &lt;capability&gt;</c>,
/// never through the built assembly: the documented <c>dnx</c> command, which selects the newest installed SDK, and
/// <c>dotnet dnx</c> under a <c>global.json</c> that pins the newest installed .NET 10 SDK, so both SDK majors are
/// covered on one machine. Also verifies explicit <c>Codebelt.Agentic.Cli@&lt;version&gt;</c> pinning for internal,
/// CI and release operations. The package is the one this build packs, or, when <c>AGENTIC_CLI_PACKAGE_SOURCE</c>
/// names a directory, the release artifact found there. Each case isolates the NuGet global packages folder, HTTP cache,
/// user-level NuGet configuration and the .NET CLI home, so nothing reaches the host's caches, configuration or tool
/// registrations. Each test owns an isolated temporary consumer directory and cache, so this class can run in parallel
/// with other test collections. <see cref="AgenticCliRecoveryTest"/> shares its packed tool through <see cref="PackedToolCollection"/>.
/// </summary>
[Trait("Category", "Integration")]
[Collection(nameof(PackedToolCollection))]
public sealed partial class AgenticCliPackageTest(ITestOutputHelper output, AgenticCliPackageTest.PackedTool tool) : Test(output)
{
    private const string PackageId = "Codebelt.Agentic.Cli";
    private const string PrereleaseVersion = "99.0.0-alpha.1";
    private const string ValidSubject = "💬 update --source and --version docs";

    public enum Launcher
    {
        /// <summary>The skill launcher, bypassing the Windows batch shim.</summary>
        Dnx,

        /// <summary>The unmodified SDK launcher, including the Windows shim.</summary>
        Native,

        /// <summary><c>dotnet dnx</c> under a <c>global.json</c> that pins the newest installed .NET 10 SDK.</summary>
        Sdk10,

        /// <summary>The literal Bash SDK launcher that skills document (Git Bash on Windows).</summary>
        BashLauncher,

        /// <summary>The literal PowerShell 7 SDK launcher that skills document.</summary>
        PowerShellLauncher,
    }

    [Fact]
    public async Task Evaluations_ShouldRunAnIndependentConsumerThroughThePackedTool()
    {
        using var consumer = new Consumer(tool, Launcher.Dnx);
        using var output = new TempDirectory();
        var skill = Directory.CreateDirectory(Path.Combine(consumer.Root, "custom", "label")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: label\n---\nFormat a label.");
        File.WriteAllText(Path.Combine(consumer.Root, "cases.json"),
            """{"evals":[{"id":7,"prompt":"Label this","expected_output":"Fixture","expectations":["Secret assertion"]}]}""");
        var bin = Path.Combine(consumer.Root, "bin");
        Evals.FakeHarness.WriteShim(bin, "claude", Evals.FakeHarness.Assembly("Agentic.Tooling.FakeClaude", "claude"));
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = bin + Path.PathSeparator + Evals.FakeHarness.HostPathWithoutSandbox(),
            ["CLAUDE_CONFIG_DIR"] = Directory.CreateDirectory(Path.Combine(consumer.Root, "fake-config")).FullName,
            ["ANTHROPIC_API_KEY"] = string.Empty, ["CLAUDE_CODE_OAUTH_TOKEN"] = string.Empty,
        };
        var result = await consumer.RunAsync([PackageId, "--yes", "--", "skill-evaluations", "run", "--skill", "label",
            "--definitions", "cases.json", "--eval", "7", "--output-root", output.Path], overrides: environment);
        Assert.True(result.ExitCode == 0, result.Stderr + result.Stdout);
        var summary = JsonNode.Parse(result.Stdout)!;
        Assert.Equal("claude", summary["runner"]!.GetValue<string>());
        Assert.Equal(2, summary["graded_assertions"]!.GetValue<int>());
        Assert.Equal(4, summary["artifacts"]!.AsArray().Count);
        var iteration = output.File("iteration-1");
        var pair = Directory.GetDirectories(iteration, "eval-*").Single();
        Assert.True(File.Exists(Path.Combine(pair, "with_skill", "skill", "label", "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(pair, "without_skill", "skill")));
        foreach (var prompt in Directory.GetFiles(pair, "prompt.md", SearchOption.AllDirectories))
            Assert.DoesNotContain("Secret assertion", File.ReadAllText(prompt), StringComparison.Ordinal);
        Agentic.Evals.ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        string[] verify = [PackageId, "--yes", "--", "skill-evaluations", "verify", "--previous", iteration,
            "--skill", skill, "--definitions", "cases.json", "--eval", "7"];
        var reusable = await consumer.RunAsync(verify, overrides: environment);
        Assert.True(reusable.ExitCode == 0, reusable.Stderr);
        var different = await consumer.RunAsync([.. verify, "--reasoning-effort", "high", "--authorized-profile", Agentic.Evals.EvalProfilePolicy.Reference with { ReasoningEffort = "high" } + "", "--human-request", "use high effort"], overrides: environment);
        Assert.NotEqual(0, different.ExitCode);
        File.AppendAllText(Path.Combine(iteration, "report.html"), "changed");
        var changed = await consumer.RunAsync(verify, overrides: environment);
        Assert.NotEqual(0, changed.ExitCode);
    }

    [Theory]
    [InlineData(Launcher.Dnx)]
    [InlineData(Launcher.Sdk10)]
    public async Task Dnx_ShouldAcquireTheLatestStablePackageColdAndRunItWarmWithoutInstallingIt(Launcher launcher)
    {
        using var consumer = new Consumer(tool, launcher);
        var before = HostEnvironmentIntegrityTest.PersistentPath.Read();

        // Feed also holds a higher prerelease (99.0.0-alpha.1); versionless dnx must select the latest stable version.
        var cold = await consumer.DnxAsync(["validate-commit", "subject", "--subject", ValidSubject]);
        var warm = await consumer.DnxAsync(["validate-commit", "subject", "--subject", "💬 Update docs"]);
        TestOutput.WriteLine($"SDK {consumer.SdkMajor}: cold {cold.Elapsed.TotalMilliseconds:F0} ms, warm {warm.Elapsed.TotalMilliseconds:F0} ms");

        Assert.Equal(0, cold.ExitCode);
        Assert.Equal(ValidSubject, JsonNode.Parse(cold.Stdout)!["Subject"]!.GetValue<string>());
        Assert.Equal(1, warm.ExitCode);
        Assert.Equal(string.Empty, warm.Stdout);
        Assert.Contains("Description must begin with a lowercase letter.", warm.Stderr, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(consumer.Packages, PackageId.ToLowerInvariant(), tool.Version)), "dnx keeps the stable package in the isolated global packages folder");
        Assert.False(Directory.Exists(Path.Combine(consumer.Packages, PackageId.ToLowerInvariant(), PrereleaseVersion)), "versionless dnx ignores prereleases");
        Assert.False(Directory.Exists(Path.Combine(consumer.CliHome, ".dotnet", "tools")), "dnx registers no global tool");
        Assert.Equal(before, HostEnvironmentIntegrityTest.PersistentPath.Read());
    }

    [Theory]
    [InlineData(Launcher.Dnx)]
    [InlineData(Launcher.Sdk10)]
    [InlineData(Launcher.BashLauncher)]
    [InlineData(Launcher.PowerShellLauncher)]
    public async Task Dnx_ShouldFailSquashSummaryValidationWhenOnlyALaterLineIsInvalid(Launcher launcher)
    {
        using var consumer = new Consumer(tool, launcher);
        if (consumer.IsShellLauncher)
        {
            // The documented launchers bypass an older SDK pin, as native dnx does.
            File.WriteAllText(Path.Combine(consumer.Root, "global.json"), """{ "sdk": { "version": "8.0.100", "rollForward": "disable" } }""");
        }

        string[] valid = ["📝 clarify step 2 completion criterion", "🧪 ValidateSkillTemplates covers the user's \"quoted\" config", "💬 update CHANGELOG for v0.16.1"];

        var pass = await consumer.DnxAsync(["validate-commit", "summary", .. valid.SelectMany(line => new[] { "--line", line })]);
        var fail = await consumer.DnxAsync(["validate-commit", "summary", .. valid[..2].SelectMany(line => new[] { "--line", line }), "--line", "📝 Update docs"]);

        Assert.True(pass.ExitCode == 0, pass.Stderr);
        var result = JsonNode.Parse(pass.Stdout)!;
        Assert.True(result["Valid"]!.GetValue<bool>());
        Assert.Equal(valid.Length, result["LineCount"]!.GetValue<int>());
        Assert.Equal(valid, result["Lines"]!.AsArray().Select(line => line!["Line"]!.GetValue<string>()).ToArray());
        Assert.Equal(1, fail.ExitCode);
        Assert.Equal(string.Empty, fail.Stdout);
        Assert.Contains("Line 3: Description must begin with a lowercase letter or a case-sensitive identifier", fail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Line 1:", fail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Line 2:", fail.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Launcher.BashLauncher)]
    [InlineData(Launcher.PowerShellLauncher)]
    public async Task Dnx_ShouldRunSuccessiveCommitValidationsThroughTheDocumentedLauncher(Launcher launcher)
    {
        // git-visual-commits validates a subject before committing and the message trailers after it, each a new call.
        using var consumer = new Consumer(tool, launcher);
        const string message = "✨ add a feature\n\nCo-Authored-By: Claude <noreply@anthropic.com>";

        var subject = await consumer.DnxAsync(["validate-commit", "subject", "--subject", ValidSubject]);
        var trailers = await consumer.DnxAsync(["validate-commit", "trailers", "--message", message]);
        var clean = await consumer.DnxAsync(["validate-commit", "trailers", "--message", message[..message.IndexOf("\n\n", StringComparison.Ordinal)]]);

        Assert.True(subject.ExitCode == 0, subject.Stderr);
        Assert.Equal(ValidSubject, JsonNode.Parse(subject.Stdout)!["Subject"]!.GetValue<string>());
        Assert.Equal(1, trailers.ExitCode);
        Assert.Contains("- Co-Authored-By: Claude <noreply@anthropic.com>", trailers.Stderr, StringComparison.Ordinal);
        Assert.True(clean.ExitCode == 0, clean.Stderr);
    }

    [Fact]
    public async Task Dnx_ShouldRunEveryDocumentedSkillInvocationAndDispatchExactlyTheDocumentedCapabilities()
    {
        using var consumer = new Consumer(tool, Launcher.Dnx);
        var documented = Directory.EnumerateFiles(Path.Combine(SkillScript.RepositoryRoot, "skills"), "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".md" or ".json")
            .SelectMany(path => DocumentedInvocation().Matches(File.ReadAllText(path)).Select(match => match.Value))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(documented);

        // An unknown command lists the capabilities; it also makes the one cold acquisition before the rest run.
        var usage = await consumer.RunAsync([PackageId, "--yes", "--", "no-such-capability"]);
        Assert.Equal(2, usage.ExitCode);
        var dispatched = usage.Stderr.Split('\n').Single(line => line.TrimStart().StartsWith("capabilities: ", StringComparison.Ordinal))
            .Trim()["capabilities: ".Length..].Split(", ");

        // Each documented command line, word for word up to its capability, reaches that capability in the package.
        // One at a time: this test already occupies one worker of the shared budget.
        var runs = new List<(string Invocation, DnxResult Result)>();
        foreach (var invocation in documented)
        {
            runs.Add((invocation, await consumer.RunAsync([.. invocation.Split(' ')[1..], "--help"])));
        }

        Assert.All(runs, run => Assert.True(run.Result.ExitCode == 0 && !run.Result.Stderr.Contains("capabilities: ", StringComparison.Ordinal),
            $"{run.Invocation} --help: exit {run.Result.ExitCode}\n{run.Result.Stderr}"));
        Assert.Equal(dispatched.Order(StringComparer.Ordinal), documented.Select(invocation => invocation[(invocation.LastIndexOf(' ') + 1)..]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Dnx_ShouldForwardArgumentsVerbatimAfterTheSeparator()
    {
        using var consumer = new Consumer(tool, Launcher.Dnx);

        var version = await consumer.DnxAsync(["--version"]);
        var unknown = await consumer.DnxAsync(["no-such-capability", "--source", "x"]);

        Assert.Equal(0, version.ExitCode);
        Assert.Equal(tool.Version, version.Stdout.Trim());
        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("capabilities: ", unknown.Stderr, StringComparison.Ordinal);
        Assert.Contains("validate-commit", unknown.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dnx_ShouldRunExactlyAnExplicitlyPinnedVersionAndFailNoninteractivelyForAnUnavailableOne()
    {
        using var consumer = new Consumer(tool, Launcher.Dnx);

        var other = await consumer.DnxPinnedAsync(PrereleaseVersion, ["--version"]);
        var missing = await consumer.DnxPinnedAsync("99.0.0", ["--version"]);

        Assert.Equal(0, other.ExitCode);
        Assert.True(Directory.Exists(Path.Combine(consumer.Packages, PackageId.ToLowerInvariant(), PrereleaseVersion)));
        Assert.False(Directory.Exists(Path.Combine(consumer.Packages, PackageId.ToLowerInvariant(), tool.Version)), "only the explicitly pinned version is acquired");
        Assert.NotEqual(0, missing.ExitCode);
        Assert.False(missing.TimedOut);
    }

    [Theory]
    [InlineData(Launcher.Dnx)]
    [InlineData(Launcher.Sdk10)]
    public async Task Dnx_ShouldRunAnAcquiredPackageOfflineOnlyFromSdk11(Launcher launcher)
    {
        using var consumer = new Consumer(tool, launcher);
        var unavailable = Path.Combine(consumer.Root, "no-such-feed");

        var offlineCold = await consumer.DnxAsync(["--version"], source: unavailable);
        var acquired = await consumer.DnxAsync(["--version"]);
        var offlineWarm = await consumer.DnxAsync(["--version"], source: unavailable);

        // Measured behavior, not an assumption: SDK 10 resolves against its sources on every run, so a warm cache alone
        // does not run offline; SDK 11 runs an acquired versionless package without reaching any source.
        TestOutput.WriteLine($"SDK {consumer.SdkMajor}: offline warm run exit {offlineWarm.ExitCode}: {offlineWarm.Stderr.Trim()}");
        Assert.NotEqual(0, offlineCold.ExitCode);
        Assert.Equal(0, acquired.ExitCode);
        if (consumer.SdkMajor >= 11)
        {
            Assert.Equal(0, offlineWarm.ExitCode);
            Assert.Equal(tool.Version, offlineWarm.Stdout.Trim());
        }
        else
        {
            Assert.NotEqual(0, offlineWarm.ExitCode);
            Assert.Contains("not found in NuGet feeds", offlineWarm.Stdout + offlineWarm.Stderr, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(Launcher.Dnx)]
    [InlineData(Launcher.Sdk10)]
    public async Task Dnx_ShouldShareOneColdCacheBetweenConcurrentRunsAndRecoverFromSdk10ExtractionRaces(Launcher launcher)
    {
        using var consumer = new Consumer(tool, launcher);

        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => consumer.DnxAsync(["validate-commit", "subject", "--subject", ValidSubject])));
        var after = await consumer.DnxAsync(["validate-commit", "subject", "--subject", ValidSubject]);

        // The .NET 10 SDK can fail concurrent first acquisitions while another run extracts the same package ("being
        // used by another process"), observed for every one of four runs on Linux; SDK 11 serializes them. Either way the
        // shared cache stays usable for the next run.
        var succeeded = consumer.SdkMajor >= 11 ? runs : runs.Where(run => run.ExitCode == 0).ToArray();
        TestOutput.WriteLine($"SDK {consumer.SdkMajor}: {runs.Length - succeeded.Length} of {runs.Length} concurrent cold runs failed");
        // With the larger runner payload SDK 10 also observes a partially extracted directory, or looks for this package's
        // .nupkg in the cache before another run has put it there. Accept only these specific cold-cache diagnostics, and
        // require both files and a working command after the race.
        var cachedPackage = Path.Combine(consumer.Packages, PackageId.ToLowerInvariant(), tool.Version, $"{PackageId.ToLowerInvariant()}.{tool.Version}.nupkg");
        foreach (var run in runs.Except(succeeded))
        {
            Assert.Equal(10, consumer.SdkMajor);
            Assert.True(run.Stderr.Contains("being used by another process", StringComparison.Ordinal)
                || run.Stderr.Trim() == $"Unhandled exception: Could not find a part of the path '{cachedPackage}'."
                || run.Stderr.Trim() is "Unhandled exception: Settings file 'DotnetToolSettings.xml' was not found in the package."
                    or "Unhandled exception: Entry point file 'agentic.dll' for command 'agentic' was not found in the package.", run.Stderr);
        }

        var extracted = Path.Combine(consumer.Packages, PackageId.ToLowerInvariant(), tool.Version, "tools", "net10.0", "any");
        Assert.True(File.Exists(Path.Combine(extracted, "DotnetToolSettings.xml")));
        Assert.True(File.Exists(Path.Combine(extracted, "agentic.dll")));
        Assert.All(succeeded.Append(after), run => Assert.Equal(0, run.ExitCode));
        Assert.All(succeeded.Append(after), run => Assert.Equal(ValidSubject, JsonNode.Parse(run.Stdout)!["Subject"]!.GetValue<string>()));
        var versions = Directory.GetDirectories(Path.Combine(consumer.Packages, PackageId.ToLowerInvariant()));
        Assert.Equal([tool.Version], versions.Select(Path.GetFileName));
    }

    [Fact]
    public async Task Dnx_ShouldStopWhenCancelledDuringAcquisitionAndLeaveTheCacheUsable()
    {
        using var consumer = new Consumer(tool, Launcher.Dnx);
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start(); // Accepts connections at the TCP level and never answers, so acquisition stalls.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromSeconds(3));

        var stalled = await consumer.DnxAsync(["--version"], source: $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/v3/index.json", cancellationToken: cancel.Token);
        var after = await consumer.DnxAsync(["--version"]);

        Assert.True(stalled.Cancelled, $"exit {stalled.ExitCode}: {stalled.Stderr}");
        Assert.False(stalled.LingeringProcesses);
        Assert.True(stalled.Elapsed < TimeSpan.FromSeconds(30), $"cancellation took {stalled.Elapsed}");
        Assert.Equal(0, after.ExitCode);
    }

    [Fact]
    public async Task Dnx_ShouldIgnoreAConsumerGlobalJsonThatPinsAnOlderSdkAndHonorPackageSourceMapping()
    {
        using var consumer = new Consumer(tool, Launcher.Dnx);
        File.WriteAllText(Path.Combine(consumer.Root, "global.json"), """{ "sdk": { "version": "8.0.100", "rollForward": "disable" } }""");

        var unmapped = await consumer.DnxAsync(["--version"], mapping: "Other.*");
        var mapped = await consumer.DnxAsync(["--version"], mapping: "Codebelt.*");
        var sdkCommand = await consumer.RunAsync(["dnx", PackageId, "--yes", "--", "--version"], dotnet: true);

        // Compare with the unmodified launcher where it is installed, and otherwise with the documented SDK launcher.
        using var native = new Consumer(tool, OperatingSystem.IsWindows() && tool.NativeDnx is not null ? Launcher.Native : Launcher.BashLauncher);
        File.Copy(Path.Combine(consumer.Root, "global.json"), Path.Combine(native.Root, "global.json"));
        var alternate = await native.DnxAsync(["--version"], mapping: "Codebelt.*");
        Assert.Equal(mapped.ExitCode, alternate.ExitCode);
        Assert.Equal(mapped.Stdout, alternate.Stdout);

        // The dnx command of the 10.0.400 SDK and later selects the newest installed SDK; dotnet dnx obeys the pin and,
        // with the 8.0.100 SDK unavailable or without dnx, cannot run at all. That is why skills document dnx.
        Assert.NotEqual(0, unmapped.ExitCode);
        Assert.Equal(0, mapped.ExitCode);
        Assert.Equal(tool.Version, mapped.Stdout.Trim());
        Assert.NotEqual(0, sdkCommand.ExitCode);
    }

    [Theory]
    [InlineData(Launcher.Dnx)]
    [InlineData(Launcher.Sdk10)]
    public async Task Docfx_ShouldRunIndependentlyOfAgenticSourceThroughThePackedTool(Launcher launcher)
    {
        using var consumer = new Consumer(tool, launcher);
        var repo = Directory.CreateDirectory(Path.Combine(consumer.Root, "target-repo")).FullName;
        Directory.CreateDirectory(Path.Combine(repo, "src", "Demo"));
        Directory.CreateDirectory(Path.Combine(repo, ".docfx", "api", "namespaces"));
        Directory.CreateDirectory(Path.Combine(repo, ".docfx", "api", "types"));
        File.WriteAllText(Path.Combine(repo, "src", "Demo", "Demo.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(repo, "src", "Demo", "Greeter.cs"),
            """
            namespace Demo;

            public sealed class Greeter
            {
                public string Greet(string name) => $"Hello, {name}!";
            }
            """);
        File.WriteAllText(Path.Combine(repo, ".docfx", "docfx.json"),
            """
            {
              "metadata": [{ "src": [{ "files": ["src/Demo/Demo.csproj"], "src": ".." }], "dest": "api" }],
              "build": {
                "content": [{ "files": ["api/**.yml", "api/index.md"], "exclude": ["api/namespaces/**", "api/types/**"] }],
                "overwrite": [{ "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] }],
                "dest": "_site"
              }
            }
            """);
        File.WriteAllText(Path.Combine(repo, ".docfx", "api", "namespaces", "Demo.md"),
            """
            ---
            uid: Demo
            summary: *content
            ---
            The `Demo` namespace provides greeting formatters for console and service applications. Start with `Greeter` when you need deterministic caller-specific greeting strings for user-facing output.

            Availability: .NET 10.
            """);
        File.WriteAllText(Path.Combine(repo, ".docfx", "api", "types", "Demo.Greeter.md"),
            """
            ---
            uid: Demo.Greeter
            example: *content
            ---
            Create a greeter and format a greeting for a caller name.

            ```csharp
            using System;
            using Demo;

            var greeter = new Greeter();
            Console.WriteLine(greeter.Greet("World"));
            ```
            """);

        // Run from consumer.Root (not repo) to verify working-directory independence and complete isolation from Agentic source.
        var agentsMissing = await consumer.DnxAsync(["docfx-agents", "--repo-root", repo, "--check", "--json"]);
        Assert.Equal(1, agentsMissing.ExitCode);
        Assert.Equal("would-create", JsonNode.Parse(agentsMissing.Stdout)!["status"]!.GetValue<string>());

        var agentsCreated = await consumer.DnxAsync(["docfx-agents", "--repo-root", repo, "--json"]);
        Assert.True(agentsCreated.ExitCode == 0, agentsCreated.Stderr + agentsCreated.Stdout);
        Assert.Equal("created", JsonNode.Parse(agentsCreated.Stdout)!["status"]!.GetValue<string>());
        Assert.Contains("dnx Codebelt.Agentic.Cli --yes -- docfx", File.ReadAllText(Path.Combine(repo, "AGENTS.md")), StringComparison.Ordinal);

        var validated = await consumer.DnxAsync(["docfx", "--repo-root", repo, "--operation", "validate", "--json", "--quiet"]);
        Assert.True(validated.ExitCode == 0, validated.Stderr + validated.Stdout);
        var summary = JsonNode.Parse(validated.Stdout)!["summary"]!;
        Assert.Equal(0, summary["errors"]!.GetValue<int>());

        var plan = await consumer.DnxAsync(["docfx", "--generate-run-actions", "--repo-root", repo, "--run-action-plan", "--json", "--quiet"]);
        Assert.True(plan.ExitCode == 0, plan.Stderr + plan.Stdout);
        var planJson = JsonNode.Parse(plan.Stdout)!;
        Assert.Equal(2, planJson["schemaVersion"]!.GetValue<int>());

        // Deliberate failure path: missing repo root exits non-zero deterministically.
        var missingRepo = await consumer.DnxAsync(["docfx", "--repo-root", Path.Combine(consumer.Root, "does-not-exist"), "--json", "--quiet"]);
        Assert.NotEqual(0, missingRepo.ExitCode);
    }

    [GeneratedRegex(@"(?<!dotnet )dnx Codebelt\.Agentic\.Cli --yes -- [a-z][a-z-]*", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentedInvocation();

    /// <summary>The tool packed once per test class: its current version, and a second version for the pinning case.</summary>
    public sealed class PackedTool : IAsyncLifetime
    {
        private readonly TempDirectory feed = new();

        public string Feed => feed.Path;

        public string Version { get; } = FileVersionInfo.GetVersionInfo(AgenticCli.BuildOutput).ProductVersion!;

        /// <summary>The installed SDK versions, oldest first, as <c>dotnet --list-sdks</c> orders them.</summary>
        public IReadOnlyList<string> Sdks { get; private set; } = [];
        public string SdkDriver { get; private set; } = "";

        /// <summary>The unmodified <c>dnx</c> launcher on PATH, or <see langword="null"/> where the SDK installed none on PATH.</summary>
        public string? NativeDnx { get; } = TryResolve("dnx");

        /// <summary>The shell that runs <see cref="Launcher.BashLauncher"/>: Git Bash on Windows, never the WSL <c>bash.exe</c>.</summary>
        public string? Bash { get; } = OperatingSystem.IsWindows() ? FindGitBash() : TryResolve("bash");

        public string? PowerShell { get; } = TryResolve("pwsh");

        private static string? TryResolve(string command)
        {
            try
            {
                return ExecutableResolver.Resolve(command);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        private static string? FindGitBash()
        {
            // Git for Windows keeps bin/bash.exe at its installation root, above cmd/git.exe or <mingw>/bin/git.exe.
            for (var directory = Path.GetDirectoryName(TryResolve("git")); directory is not null; directory = Path.GetDirectoryName(directory))
            {
                var bash = Path.Combine(directory, "bin", "bash.exe");
                if (File.Exists(bash)) return bash;
            }

            return null;
        }

        public async ValueTask InitializeAsync()
        {
            var sdks = new List<string>();
            await ChildProcess.RunAsync(new ChildProcessRequest("dotnet", ["--list-sdks"], Feed, Timeout: TimeSpan.FromMinutes(1)),
                (line, isStderr) =>
                {
                    if (isStderr || line.Length == 0) return;
                    var version = line.Split(' ')[0];
                    lock (sdks)
                    {
                        sdks.Add(version);
                        SdkDriver = Path.Combine(line[(version.Length + 2)..^1], version, "dotnet.dll");
                    }
                }, onStarted: null, CancellationToken.None);
            Sdks = sdks;

            // Release validation runs the immutable release artifact; otherwise pack the build this test project already
            // made (bin/<Configuration>/<tfm>/agentic.dll), as the release does.
            var release = Environment.GetEnvironmentVariable("AGENTIC_CLI_PACKAGE_SOURCE");
            if (!string.IsNullOrEmpty(release))
            {
                var artifact = Path.Combine(release, $"{PackageId}.{Version}.nupkg");
                File.Copy(File.Exists(artifact) ? artifact : throw new FileNotFoundException("AGENTIC_CLI_PACKAGE_SOURCE does not hold the package of this build's version.", artifact), Path.Combine(Feed, Path.GetFileName(artifact)));
            }

            // The tool under test must be built at the version that validation resolved, or at the authoritative one. A checkout
            // that names none still needs a stable version, because versionless dnx ignores MinVer's untagged prerelease.
            // A release artifact always needs the authoritative version.
            var stated = Environment.GetEnvironmentVariable("AGENTIC_CLI_VERSION") is { Length: > 0 } value ? value : null;
            var intended = string.IsNullOrEmpty(release)
                ? (await Packaging.AgenticCliVersion.TryResolveAsync(SkillScript.RepositoryRoot, stated)).Resolved?.Version
                : (await Packaging.AgenticCliVersion.ResolveAsync(SkillScript.RepositoryRoot, stated)).Version;
            if (Version != (intended ?? Version) || Version.Contains('-', StringComparison.Ordinal)) throw new InvalidOperationException($"The tool under test was built as {Version}, not as {intended ?? "a stable version"}. Run the tests through 'agentic-tooling validate-repository --suite Tooling', or build them with -p:MinVerVersionOverride=<version>, where 'agentic-tooling cli-development-version' prints the version.");

            var configuration = new DirectoryInfo(Path.GetDirectoryName(AgenticCli.BuildOutput)!).Parent!.Name;
            var project = Path.Combine(SkillScript.RepositoryRoot, Packaging.AgenticCliVersion.Project);
            // MinVer owns the package version, so each version is packed through its override. This fixture is the only
            // packer of the shared build, and --no-build never rewrites the assemblies that other tests run.
            var packs = string.IsNullOrEmpty(release) ? new[] { Version, PrereleaseVersion } : [PrereleaseVersion];
            foreach (var packVersion in packs)
            {
                var log = new StringBuilder();
                var pack = await ChildProcess.RunAsync(
                    new ChildProcessRequest("dotnet", ["pack", project, "-c", configuration, "--no-build", "-o", Feed, "--nologo", $"-p:MinVerVersionOverride={packVersion}"],
                        Feed, new Dictionary<string, string> { ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_NOLOGO"] = "1" }, TimeSpan.FromMinutes(2)),
                    (line, _) => { lock (log) { log.AppendLine(line); } }, onStarted: null, CancellationToken.None);
                if (pack.ExitCode != 0) throw new InvalidOperationException($"dotnet pack failed:\n{log}");
            }
        }

        public ValueTask DisposeAsync()
        {
            feed.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed record DnxResult(int? ExitCode, string Stdout, string Stderr, TimeSpan Elapsed, bool TimedOut, bool Cancelled, bool LingeringProcesses);

    /// <summary>A consumer directory outside the repository, with its own nuget.config and fully isolated caches.</summary>
    internal sealed class Consumer : IDisposable
    {
        private readonly TempDirectory root = new();
        private readonly PackedTool tool;
        private readonly Launcher launcher;

        public Consumer(PackedTool tool, Launcher launcher)
        {
            this.tool = tool;
            this.launcher = launcher;
            if (IsShellLauncher)
            {
                var shell = launcher == Launcher.BashLauncher ? tool.Bash : tool.PowerShell;
                Assert.SkipWhen(shell is null, $"{launcher} needs {(launcher == Launcher.BashLauncher ? "Bash (Git Bash on Windows)" : "PowerShell 7")}.");
                // Skills run from consumer repositories whose paths can hold spaces and non-ASCII characters.
                work = Directory.CreateDirectory(Path.Combine(root.Path, "consumer repo ü")).FullName;
            }

            if (launcher == Launcher.Native) Assert.SkipWhen(tool.NativeDnx is null, "The SDK installed no dnx launcher on PATH.");
            if (launcher == Launcher.Sdk10)
            {
                var sdk10 = tool.Sdks.LastOrDefault(sdk => sdk.StartsWith("10.", StringComparison.Ordinal));
                Assert.SkipWhen(sdk10 is null, "No .NET 10 SDK is installed; CI installs it beside .NET 11.");
                File.WriteAllText(Path.Combine(Root, "global.json"), $$"""{ "sdk": { "version": "{{sdk10}}", "rollForward": "disable" } }""");
                SdkMajor = 10;
            }
            else
            {
                // The dnx command runs the newest installed SDK, the last one listed.
                SdkMajor = int.Parse(tool.Sdks[^1].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        private readonly string? work;

        public bool IsShellLauncher => launcher is Launcher.BashLauncher or Launcher.PowerShellLauncher;

        public string Root => work ?? root.Path;

        public string Packages => Path.Combine(Root, "home", "packages");

        public string CliHome => Path.Combine(Root, "home");

        /// <summary>The major version of the SDK that runs <c>dnx</c> for this consumer.</summary>
        public int SdkMajor { get; }

        public Task<DnxResult> DnxAsync(string[] arguments, string? source = null, string? mapping = null, CancellationToken? cancellationToken = null) =>
            RunAsync([PackageId, "--yes", "--", .. arguments], source, mapping, cancellationToken: cancellationToken);

        public Task<DnxResult> DnxPinnedAsync(string version, string[] arguments, string? source = null, string? mapping = null, CancellationToken? cancellationToken = null) =>
            RunAsync([$"{PackageId}@{version}", "--yes", "--", .. arguments], source, mapping, cancellationToken: cancellationToken);

        /// <summary>Runs <c>dnx</c> with <paramref name="arguments"/> through this consumer's launcher, or <c>dotnet</c> itself.</summary>
        public async Task<DnxResult> RunAsync(string[] arguments, string? source = null, string? mapping = null, bool dotnet = false, CancellationToken? cancellationToken = null, Dictionary<string, string>? overrides = null, string? directory = null)
        {
            var mappingXml = mapping is null ? string.Empty : $"""<packageSourceMapping><packageSource key="local"><package pattern="{mapping}" /></packageSource></packageSourceMapping>""";
            var config = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration><packageSources><clear /><add key="local" value="{source ?? tool.Feed}" allowInsecureConnections="true" /></packageSources>{mappingXml}</configuration>
                """;
            lock (root)
            {
                var path = Path.Combine(Root, "nuget.config");
                if (!File.Exists(path) || File.ReadAllText(path) != config) File.WriteAllText(path, config);
            }

            var home = Directory.CreateDirectory(CliHome).FullName;
            var environment = new Dictionary<string, string>
            {
                ["DOTNET_CLI_HOME"] = home,
                ["HOME"] = home,
                ["APPDATA"] = Path.Combine(home, "appdata"),
                ["XDG_CONFIG_HOME"] = Path.Combine(home, "config"),
                ["NUGET_PACKAGES"] = Packages,
                ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(home, "http-cache"),
                ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(home, "plugins-cache"),
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["DOTNET_NOLOGO"] = "1",
            };

            if (overrides != null) foreach (var entry in overrides) environment[entry.Key] = entry.Value;

            // The Windows batch shim can lose the tool's exit code at endlocal, and some runner images put no dnx on PATH;
            // the skill launcher then uses the SDK driver, as skills do. The shell launchers run the documented text verbatim.
            (string FileName, string[] Arguments) command = dotnet ? ("dotnet", arguments) : launcher switch
            {
                Launcher.Sdk10 => ("dotnet", ["dnx", .. arguments]),
                Launcher.Native => (tool.NativeDnx!, arguments),
                Launcher.BashLauncher => (tool.Bash!, ["--noprofile", "--norc", "-c", $"{Packaging.AgenticCliVersion.BashLauncher} \"$@\"", "agentic", .. arguments]),
                Launcher.PowerShellLauncher => (tool.PowerShell!, ["-NoProfile", "-NonInteractive", "-Command",
                    $"{Packaging.AgenticCliVersion.PowerShellLauncher} {string.Join(' ', arguments.Select(QuotePowerShell))}; exit $LASTEXITCODE"]),
                Launcher.Dnx when !OperatingSystem.IsWindows() && tool.NativeDnx is not null => (tool.NativeDnx, arguments),
                _ => ("dotnet", ["exec", tool.SdkDriver, "dnx", .. arguments])
            };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest(command.FileName, command.Arguments, directory ?? Root, environment, TimeSpan.FromMinutes(2)),
                (line, isStderr) =>
                {
                    lock (stdout)
                    {
                        (isStderr ? stderr : stdout).AppendLine(line);
                    }
                },
                onStarted: null,
                cancellationToken ?? TestContext.Current.CancellationToken).ConfigureAwait(false);
            return new(outcome.ExitCode, stdout.ToString(), stderr.ToString(), outcome.Elapsed, outcome.TimedOut, outcome.Cancelled, outcome.LingeringProcesses);
        }

        // A single-quoted PowerShell literal keeps quotes, line breaks and $ verbatim.
        private static string QuotePowerShell(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

        public void Dispose() => root.Dispose();
    }
}

/// <summary>Shares one packed tool between the classes that run it, because packs of the same project cannot overlap.</summary>
[CollectionDefinition(nameof(PackedToolCollection))]
public sealed class PackedToolCollection : ICollectionFixture<AgenticCliPackageTest.PackedTool>;
