using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Versioning;

namespace Agentic.Tooling.Evals;

/// <summary>
/// Deterministic prerequisite staging for prepared eval packages (ports <c>scripts/prepare-eval-prerequisites.ps1</c>).
/// Validates declarations via <see cref="EvalReadiness"/>, downloads HTTPS assets with SHA-256 verification, installs
/// pinned run-local .NET tools, writes offline restore probe projects, and checks out pinned public Git commits.
/// </summary>
internal static partial class EvalPrerequisites
{
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Downloads <paramref name="url"/> to <paramref name="destination"/> within one deadline covering the headers and the body.</summary>
    internal static async Task DownloadAsync(HttpClient http, string url, string destination, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(destination, bytes, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Infrastructure blocked: download {url} did not finish within {timeout.TotalSeconds:0.#} seconds. Verify the tool and any declared public source on the preparation host.", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Infrastructure blocked: download {url} failed ({ex.Message}). Verify the tool and any declared public source on the preparation host.", ex);
        }
    }

    public static void AssertPublicHttpsSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)
            || !Uri.TryCreate(source, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException("Prerequisite sources must use HTTPS without embedded credentials, a query, or a fragment.");
        }
    }

    public static async Task<JsonObject?> InitializeAsync(
        JsonObject? requirements,
        string runRoot,
        string candidateName,
        string repoRoot,
        CancellationToken cancellationToken,
        Func<string, string>? resolveSkill = null)
    {
        if (requirements is null)
        {
            return null;
        }

        EvalReadiness.AssertDeclarations(requirements.ToJsonString(EvalPaths.CompactJson));

        var workingDir = Path.Combine(runRoot, "repo");
        var homeDir = Path.Combine(runRoot, "home");
        var dependencyRoot = Path.Combine(runRoot, "dependencies");

        var executables = ReadStringArray(requirements["executables"]);
        var probes = new JsonArray();
        if (requirements["probes"] is JsonArray declaredProbes)
        {
            foreach (var probe in declaredProbes)
            {
                if (probe is not null) probes.Add(probe.DeepClone());
            }
        }

        var skills = new JsonArray();
        var downloads = new JsonArray();
        var dotnetTools = new JsonArray();
        var stagedHome = new JsonArray();
        JsonObject? stagedRepository = null;

        foreach (var name in ReadStringArray(requirements["skills"]))
        {
            if (!SkillNamePattern().IsMatch(name)
                || string.Equals(name, candidateName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "tools", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Invalid complementary skill '{name}'.");
            }

            var source = resolveSkill?.Invoke(name) ?? Path.Combine(repoRoot, "skills", name);
            if (!File.Exists(Path.Combine(source, "SKILL.md")))
            {
                throw new InvalidOperationException($"Complementary skill '{name}' is missing from the source tree.");
            }

            var destination = Path.Combine(dependencyRoot, name);
            EvalPreparationCommand.CopySkillTree(source, destination);
            skills.Add(new JsonObject
            {
                ["path"] = $"dependencies/{name}",
                ["sha256"] = EvalPaths.TreeSha256Hex(destination),
            });
        }

        if (requirements["downloads"] is JsonArray downloadEntries)
        {
            using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
            // The deadline covers the whole download: HttpClient.Timeout stops at the headers with ResponseHeadersRead.
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-eval-prep/1.0");

            foreach (var node in downloadEntries)
            {
                if (node is not JsonObject asset) continue;
                var url = asset["url"]?.GetValue<string>() ?? string.Empty;
                var sha = asset["sha256"]?.GetValue<string>() ?? string.Empty;
                var file = asset["file"]?.GetValue<string>() ?? string.Empty;
                AssertPublicHttpsSource(url);
                if (!EvalPaths.IsSha256Hex(sha) || !AssetFileNamePattern().IsMatch(file))
                {
                    throw new InvalidOperationException("Downloads require a SHA-256 and a filename under dependencies/tools.");
                }

                var relative = $"dependencies/tools/{file}";
                var destination = Path.Combine(runRoot, "dependencies", "tools", file);
                if (File.Exists(destination))
                {
                    throw new InvalidOperationException($"Duplicate prerequisite download '{relative}'.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await DownloadAsync(http, url, destination, DownloadTimeout, cancellationToken).ConfigureAwait(false);

                if (!string.Equals(EvalPaths.FileSha256Hex(destination), sha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Infrastructure blocked: checksum mismatch for '{relative}'.");
                }

                downloads.Add(new JsonObject
                {
                    ["path"] = relative,
                    ["sha256"] = sha.ToLowerInvariant(),
                });
            }
        }

        if (requirements["dotnetTools"] is JsonArray toolEntries)
        {
            foreach (var node in toolEntries)
            {
                if (node is not JsonObject tool) continue;
                var packageId = tool["package"]?.GetValue<string>() ?? string.Empty;
                var version = tool["version"]?.GetValue<string>() ?? string.Empty;
                var executable = tool["executable"]?.GetValue<string>() ?? string.Empty;
                if (!IsPackageId(packageId)
                    || !ExactVersionPattern().IsMatch(version)
                    || !executables.Contains(executable, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("A .NET tool requires a package ID, an exact version, and a declared executable.");
                }

                var installed = EvalProbeEnvironment.ResolveExternalCommand(executable);
                var supported = false;
                if (installed is not null)
                {
                    var probe = await TryRunPreparationCommandAsync(
                        installed, ["--version"], workingDir, homeDir, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                    supported = probe.ExitCode == 0 && Regex.IsMatch(probe.Stdout, "^" + Regex.Escape(version) + @"(?:\+|\s|$)", RegexOptions.CultureInvariant, RegexTimeout);
                }

                if (supported)
                {
                    dotnetTools.Add(new JsonObject
                    {
                        ["executable"] = executable,
                        ["source"] = "installed",
                        ["requested_version"] = version,
                    });
                    continue;
                }

                var nugetConfig = Path.Combine(homeDir, "tool-restore.config");
                EvalPaths.WriteUtf8Lf(nugetConfig, "<configuration><packageSources><clear/><add key='nuget.org' value='https://api.nuget.org/v3/index.json'/></packageSources></configuration>");
                await RunPreparationCommandAsync(
                    "dotnet",
                    ["tool", "install", packageId, "--version", version, "--tool-path", Path.Combine(homeDir, "tools"), "--configfile", nugetConfig],
                    workingDir,
                    homeDir,
                    TimeSpan.FromSeconds(120),
                    cancellationToken).ConfigureAwait(false);
                dotnetTools.Add(new JsonObject
                {
                    ["executable"] = executable,
                    ["source"] = "run-local",
                    ["requested_version"] = version,
                });
            }
        }

        if (requirements["restore"] is JsonObject restore)
        {
            var framework = restore["framework"]?.GetValue<string>() ?? string.Empty;
            if (!NetFrameworkPattern().IsMatch(framework) || !executables.Contains("dotnet", StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("A restore prerequisite requires a target framework and the dotnet executable.");
            }

            var references = new StringBuilder();
            if (restore["packages"] is JsonArray packages)
            {
                foreach (var node in packages)
                {
                    if (node is not JsonObject pkg) continue;
                    var id = pkg["id"]?.GetValue<string>() ?? string.Empty;
                    var version = pkg["version"]?.GetValue<string>() ?? string.Empty;
                    if (!IsPackageId(id) || !ExactVersionPattern().IsMatch(version))
                    {
                        throw new InvalidOperationException("Restore prerequisite package IDs and versions must be exact.");
                    }

                    references.Append(CultureInfo.InvariantCulture, $"<PackageReference Include='{id}' Version='[{version}]'/>");
                }
            }

            var restoreRoot = Path.Combine(homeDir, "restore-probe");
            Directory.CreateDirectory(restoreRoot);
            var probeProject =
                $"<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>{framework}</TargetFramework><Deterministic>true</Deterministic><ContinuousIntegrationBuild>true</ContinuousIntegrationBuild><PublishRepositoryUrl>true</PublishRepositoryUrl><EmbedUntrackedSources>true</EmbedUntrackedSources><RepositoryUrl>https://example.invalid/readiness-probe</RepositoryUrl><RepositoryType>git</RepositoryType><NuGetAudit>false</NuGetAudit></PropertyGroup><ItemGroup Condition=\"'$(NuGetPackageRoot)' != ''\"><SourceRoot Include='$(NuGetPackageRoot)' RepositoryUrl='https://example.invalid/readiness-probe'/></ItemGroup><ItemGroup>{references}</ItemGroup></Project>";
            EvalPaths.WriteUtf8Lf(Path.Combine(restoreRoot, "Probe.csproj"), probeProject);
            EvalPaths.WriteUtf8Lf(Path.Combine(restoreRoot, "Probe.cs"), "public static class ReadinessProbe {}");
            EvalPaths.WriteUtf8Lf(Path.Combine(restoreRoot, "NuGet.Config"), "<configuration><packageSources><clear/><add key='nuget.org' value='https://api.nuget.org/v3/index.json'/></packageSources></configuration>");

            probes.Add(new JsonObject
            {
                ["id"] = "nuget-restore",
                ["command"] = new JsonArray("dotnet", "restore", "{run}/home/restore-probe/Probe.csproj", "--configfile", "{run}/home/restore-probe/NuGet.Config"),
                ["timeoutMs"] = 45000,
            });
            probes.Add(new JsonObject
            {
                ["id"] = "dotnet-build",
                ["command"] = new JsonArray("dotnet", "build", "{run}/home/restore-probe/Probe.csproj", "--no-restore", "--nologo"),
                ["timeoutMs"] = 45000,
            });
        }

        if (requirements["repository"] is JsonObject repository)
        {
            if (!executables.Contains("git", StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("A repository prerequisite requires the git executable.");
            }

            var url = repository["url"]?.GetValue<string>() ?? string.Empty;
            var commit = repository["commit"]?.GetValue<string>() ?? string.Empty;
            var directory = repository["directory"]?.GetValue<string>() ?? string.Empty;
            AssertPublicHttpsSource(url);
            if (!FullCommitShaPattern().IsMatch(commit) || !RepoDirectoryPattern().IsMatch(directory))
            {
                throw new InvalidOperationException("A repository prerequisite requires a full commit SHA and a directory name under repo/.");
            }

            var destination = Path.Combine(workingDir, directory);
            if (Path.Exists(destination))
            {
                throw new InvalidOperationException($"Repository prerequisite overlaps existing fixture '{directory}'.");
            }

            await RunPreparationCommandAsync("git", ["init", "--template=", destination], workingDir, homeDir, TimeSpan.FromSeconds(120), cancellationToken).ConfigureAwait(false);
            await RunPreparationCommandAsync("git", ["-C", destination, "-c", "credential.helper=", "fetch", "--depth=1", "--no-tags", "--", url, commit], workingDir, homeDir, TimeSpan.FromSeconds(120), cancellationToken).ConfigureAwait(false);
            await RunPreparationCommandAsync("git", ["-C", destination, "-c", "core.autocrlf=false", "checkout", "--detach", commit], workingDir, homeDir, TimeSpan.FromSeconds(120), cancellationToken).ConfigureAwait(false);
            var actual = await RunPreparationCommandAsync("git", ["-C", destination, "rev-parse", "--verify", "HEAD"], workingDir, homeDir, TimeSpan.FromSeconds(120), cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, commit, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Repository prerequisite HEAD '{actual}' differs from '{commit}'.");
            }

            stagedRepository = new JsonObject
            {
                ["path"] = $"repo/{directory}",
                ["commit"] = actual,
            };
            probes.Add(new JsonObject
            {
                ["id"] = "pinned-repository",
                ["command"] = new JsonArray("git", "-C", $"{{run}}/repo/{directory}", "rev-parse", "--verify", "HEAD"),
                ["outputPattern"] = "^" + actual + @"\s*$",
            });
        }

        var hasRunLocalTools = dotnetTools.Any(t => string.Equals(t?["source"]?.GetValue<string>(), "run-local", StringComparison.Ordinal));
        foreach (var relative in new[] { "home/tools", "home/restore-probe" })
        {
            if (relative == "home/tools" && !hasRunLocalTools) continue;
            var path = Path.Combine(runRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(path))
            {
                stagedHome.Add(new JsonObject
                {
                    ["path"] = relative,
                    ["sha256"] = EvalReadiness.HashTree(path, []),
                });
            }
        }

        var staged = new JsonObject
        {
            ["executables"] = ToJsonArray(executables),
            ["probes"] = probes,
            ["skills"] = skills,
            ["downloads"] = downloads,
            ["dotnetTools"] = dotnetTools,
            ["stagedHome"] = stagedHome,
            ["repository"] = stagedRepository,
        };

        EvalReadiness.AssertDeclarations(staged.ToJsonString(EvalPaths.CompactJson));
        return staged;
    }

    private static async Task<string> RunPreparationCommandAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDir,
        string homeDir,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var command = EvalProbeEnvironment.ResolveExternalCommand(executable)
            ?? throw new InvalidOperationException($"Infrastructure blocked: install '{executable}' or make it discoverable before preparing this evaluation.");
        var result = await TryRunPreparationCommandAsync(command, arguments, workingDir, homeDir, timeout, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var exit = result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "timeout or launch failure";
            throw new InvalidOperationException(
                $"Infrastructure blocked: {executable} {string.Join(' ', arguments)} (exit {exit}). {result.Stderr.Trim()} Verify the tool and any declared public source on the preparation host.");
        }

        return result.Stdout.Trim();
    }

    private static async Task<(int? ExitCode, string Stdout, string Stderr)> TryRunPreparationCommandAsync(
        ExternalCommandInfo command,
        IReadOnlyList<string> arguments,
        string workingDir,
        string homeDir,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var env = CreatePreparationShellEnvironment(homeDir);
        var fullArgs = new List<string>(command.Prefix.Count + arguments.Count);
        fullArgs.AddRange(command.Prefix);
        fullArgs.AddRange(arguments);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(command.FileName, fullArgs, workingDir, env, timeout, ClearEnvironment: true),
            (line, isStderr) =>
            {
                lock (gate) (isStderr ? stderr : stdout).AppendLine(line);
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        if (outcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return (outcome.TimedOut ? null : outcome.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static Dictionary<string, string> CreatePreparationShellEnvironment(string homeDir)
    {
        var env = ProbeEnvironment.CreateProbeEnvironment();
        var tempDir = Path.Combine(homeDir, "tmp");
        var nugetDir = Path.Combine(homeDir, ".nuget", "packages") + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(nugetDir);
        env["HOME"] = homeDir;
        env["USERPROFILE"] = homeDir;
        env["APPDATA"] = Path.Combine(homeDir, "AppData", "Roaming");
        env["LOCALAPPDATA"] = Path.Combine(homeDir, "AppData", "Local");
        env["XDG_CONFIG_HOME"] = Path.Combine(homeDir, ".config");
        env["XDG_DATA_HOME"] = Path.Combine(homeDir, ".local", "share");
        env["XDG_CACHE_HOME"] = Path.Combine(homeDir, ".cache");
        env["TEMP"] = tempDir;
        env["TMP"] = tempDir;
        env["TMPDIR"] = tempDir;
        env["DOTNET_CLI_HOME"] = homeDir;
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        env["DOTNET_NOLOGO"] = "1";
        env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        env["NUGET_PACKAGES"] = nugetDir;
        env["GIT_TERMINAL_PROMPT"] = "0";
        return env;
    }

    private static List<string> ReadStringArray(JsonNode? node) =>
        node is JsonArray arr
            ? arr.Select(item => item?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
            : [];

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var value in values) arr.Add(value);
        return arr;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex AssetFileNamePattern();

    /// <summary>
    /// A NuGet package id, further limited to ASCII and to a letter or digit first, because an eval definition names it as an
    /// argument of <c>dotnet tool install</c> and in a generated project file.
    /// </summary>
    internal static bool IsPackageId(string id) => PackageIdentifier.IsValid(id) && char.IsAsciiLetterOrDigit(id[0]) && id.All(char.IsAscii);

    [GeneratedRegex(@"^\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ExactVersionPattern();

    [GeneratedRegex(@"^net\d+\.\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex NetFrameworkPattern();

    [GeneratedRegex(@"^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex FullCommitShaPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex RepoDirectoryPattern();
}
