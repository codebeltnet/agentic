using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Optional maintainer integration for <c>dotnet-csrun</c>: executes the focused fixtures through the actual csrun engine,
/// natively (a trusted local <c>csrun.ps1</c>) or in the official Docker images, and preserves the evidence of every run
/// (canonical manifest, both generated blocks, separate stdout and stderr, source and manifest hashes, engine and SDK
/// identity) in a unique directory under the OS temp location. Positive cases run the complete generated copy/paste block
/// in a fresh PowerShell process, because that block is the reader-facing contract (exception X6); negative cases call
/// the engine directly so the original compiler or test-platform status is kept. Nothing is downloaded automatically.
/// </summary>
internal static class CsrunIntegrationCommand
{
    internal sealed record Case(string Name, int ExpectedExit, string Pattern)
    {
        /// <summary>-1 means any non-zero exit: a compiler or restore failure whose exact code the engine chooses.</summary>
        public bool Accepts(int? exitCode, string output) =>
            exitCode is { } code &&
            (ExpectedExit == -1 ? code != 0 : code == ExpectedExit) &&
            Regex.IsMatch(StripAnsi(output), Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private const string PassingSummary = @"(?is)total:\s*1.*failed:\s*0.*succeeded:\s*1.*skipped:\s*0";

    internal static readonly IReadOnlyList<Case> Cases =
    [
        new("console", 0, @"(?m)^42\s*$"),
        new("passing", 0, PassingSummary),
        new("failing", 2, @"Assert.Equal\(\) Failure"),
        new("empty", 8, @"(?i)(zero tests|no tests|total:\s*0)"),
        new("invalid", -1, "CS0103"),
        new("package", 0, @"(?m)^273\s*$"),
        new("unicode", 0, "Hello \"C#\" — æøå 世界\\r?\\nsecond line"),
        new("standalone-host", 0, PassingSummary),
        new("safe-adaptation", -1, "CS0246"),
        new("safe-adaptation-corrected", 0, PassingSummary),
        new("inventory-worker", -1, "CS0017"),
        new("multiple-entrypoints", -1, "CS0017"),
        new("incorrect-package", -1, "NU1101"),
        new("markdown-before", -1, "CS1002"),
        new("markdown-after", 0, @"(?m)^1970\s*$"),
    ];

    internal static readonly string[] DockerTags = ["10", "11"];

    private static readonly TimeSpan CaseTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InventoryTimeout = TimeSpan.FromMinutes(5);

    internal static string StripAnsi(string text) => Regex.Replace(text, @"\x1B\[[0-?]*[ -/]*[@-~]", string.Empty);

    /// <summary>
    /// Locates the first complete <c>csharp</c> fence of a Markdown document: the offset where its source starts and the
    /// source without its trailing line break. Later fences, including partial ones, are not part of the region.
    /// </summary>
    internal static (int Start, string Source) FindFirstCsharpFence(string document)
    {
        const string opening = "```csharp";
        var fence = document.IndexOf(opening, StringComparison.Ordinal);
        if (fence < 0)
        {
            throw new InvalidDataException("The Markdown fixture has no ```csharp fence.");
        }

        var lineEnd = document.IndexOf('\n', fence + opening.Length);
        if (lineEnd < 0)
        {
            throw new InvalidDataException("The ```csharp fence has no source line.");
        }

        var start = lineEnd + 1;
        var end = document.IndexOf("```", start, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidDataException("The first ```csharp fence is not closed.");
        }

        return (start, document[start..end].TrimEnd('\r', '\n'));
    }

    internal static async Task<int> RunAsync(string repositoryRoot, string? enginePath, bool docker, TextWriter stdout, TextWriter stderr,
        ProgressWriter progress, CancellationToken cancellationToken)
    {
        if ((enginePath is null) == !docker)
        {
            throw new ArgumentException("Choose exactly one transport: --engine-path <csrun.ps1> or --docker.");
        }

        if (enginePath is not null)
        {
            enginePath = Path.GetFullPath(enginePath);
            if (!File.Exists(enginePath))
            {
                throw new ArgumentException($"--engine-path '{enginePath}' does not exist.");
            }
        }

        var skillRoot = Path.Combine(repositoryRoot, "skills", "dotnet-csrun");
        var transport = docker ? "docker" : "native";
        var evidence = Path.Combine(Path.GetTempPath(), "dotnet-csrun-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(evidence);
        progress.Start($"{Cases.Count} dotnet-csrun cases through the {transport} engine; evidence {evidence}");

        var active = "building the skills' .NET tool";
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => $"{active} ({ProgressWriter.FormatElapsed(progress.Elapsed)})", heartbeatStop.Token);
        var passed = 0;
        try
        {
            // sample-tools is a capability of the skills' .NET tool, built here from the working tree.
            var sampleTools = await AgenticCliBuild.BuildAsync(repositoryRoot, Path.Combine(evidence, "cli"), stderr.WriteLine, cancellationToken).ConfigureAwait(false);

            active = "recording the engine environment";
            var environment = docker
                ? await DescribeDockerAsync(cancellationToken).ConfigureAwait(false)
                : await DescribeNativeAsync(enginePath!, cancellationToken).ConfigureAwait(false);
            await WriteTextAsync(Path.Combine(evidence, "environment.json"), environment.ToJsonString(Indented), cancellationToken).ConfigureAwait(false);

            foreach (var item in Cases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                active = $"case {item.Name} ({passed + 1}/{Cases.Count})";
                var (manifestJson, framework) = await PrepareManifestAsync(item, skillRoot, evidence, sampleTools, cancellationToken).ConfigureAwait(false);
                var image = framework == "net11.0" ? "codebeltnet/csrun:11" : "codebeltnet/csrun:10";
                var pairArguments = new List<string> { "pair", "--manifest-json", manifestJson, "--image", image, "--quiet", "--no-heartbeat" };
                if (enginePath is not null)
                {
                    pairArguments.AddRange(["--engine-path", enginePath]);
                }

                var pairText = await RunToolAsync(sampleTools, pairArguments, cancellationToken).ConfigureAwait(false);
                using var pair = JsonDocument.Parse(pairText);
                string Field(string name) => pair.RootElement.GetProperty(name).GetString() ?? string.Empty;
                await WriteTextAsync(Path.Combine(evidence, $"{item.Name}.manifest.json"), Field("ManifestJson"), cancellationToken).ConfigureAwait(false);
                await WriteTextAsync(Path.Combine(evidence, $"{item.Name}.native.ps1"), Field("Native"), cancellationToken).ConfigureAwait(false);
                await WriteTextAsync(Path.Combine(evidence, $"{item.Name}.docker.ps1"), Field("Docker"), cancellationToken).ConfigureAwait(false);

                // Positive fixtures exercise the complete generated copy/paste block in a fresh process.
                ChildProcessRequest request = item.ExpectedExit == 0
                    ? new("pwsh", ["-NoProfile", "-NonInteractive", "-File", Path.Combine(evidence, $"{item.Name}.{transport}.ps1")], evidence, Timeout: CaseTimeout)
                    : docker
                        ? new("docker", ["run", "--rm", "-i", image], evidence, Timeout: CaseTimeout, StandardInput: Field("ManifestJson"))
                        : new("pwsh", ["-NoProfile", "-NonInteractive", "-File", enginePath!, "-ManifestJson", Field("ManifestJson")], evidence, Timeout: CaseTimeout);
                var output = await CaptureAsync(request, cancellationToken).ConfigureAwait(false);
                var combined = output.Stdout + output.Stderr;
                await WriteTextAsync(Path.Combine(evidence, $"{item.Name}.stdout.log"), output.Stdout, cancellationToken).ConfigureAwait(false);
                await WriteTextAsync(Path.Combine(evidence, $"{item.Name}.stderr.log"), output.Stderr, cancellationToken).ConfigureAwait(false);
                await WriteTextAsync(Path.Combine(evidence, $"{item.Name}.log"), combined, cancellationToken).ConfigureAwait(false);
                var record = new JsonObject
                {
                    ["fixture"] = item.Name,
                    ["exitCode"] = output.ExitCode,
                    ["timedOut"] = output.TimedOut,
                    ["lingeringProcesses"] = output.LingeringProcesses,
                    ["transport"] = docker ? image : enginePath,
                    ["sourceSha256"] = Field("SourceSha256"),
                    ["manifestSha256"] = Field("ManifestSha256"),
                    ["expectedExit"] = item.ExpectedExit,
                    ["expectedObservation"] = item.Pattern,
                    ["observedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    ["environment"] = "environment.json",
                    ["stdout"] = $"{item.Name}.stdout.log",
                    ["stderr"] = $"{item.Name}.stderr.log",
                };
                await WriteTextAsync(Path.Combine(evidence, $"{item.Name}.evidence.json"), record.ToJsonString(Indented), cancellationToken).ConfigureAwait(false);
                if (output.LingeringProcesses)
                {
                    progress.Warning($"{item.Name}: descendant processes outlived the engine process or held its output open");
                }

                if (!item.Accepts(output.ExitCode, combined))
                {
                    var exit = output.TimedOut ? $"timed out after {CaseTimeout.TotalMinutes:0} min" : $"exit {output.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}";
                    progress.Failed($"{item.Name} did not match its expected exit and observation ({exit}); {passed}/{Cases.Count} passed. See {Path.Combine(evidence, item.Name + ".log")}");
                    stdout.WriteLine(evidence);
                    return 1;
                }

                passed++;
                var observation = item.Name is "inventory-worker" or "multiple-entrypoints"
                    ? "expected compiler failure; no xUnit test executed"
                    : "expected observation matched";
                progress.Progress($"PASS {item.Name} (exit {output.ExitCode}; {observation}); {passed}/{Cases.Count} passed, 0 failed");
            }

            progress.Complete($"dotnet-csrun execution checks passed: {passed}/{Cases.Count}; evidence {evidence}");
            stdout.WriteLine(evidence);
            return 0;
        }
        catch (Exception exception) when (exception is InvalidDataException or FileBasedAppBuildException or JsonException or KeyNotFoundException)
        {
            progress.Failed($"{exception.Message} ({passed}/{Cases.Count} passed; evidence {evidence})");
            stdout.WriteLine(evidence);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static async Task<(string ManifestJson, string? Framework)> PrepareManifestAsync(Case item, string skillRoot, string evidence,
        string sampleTools, CancellationToken cancellationToken)
    {
        string manifestJson;
        if (item.Name.StartsWith("markdown-", StringComparison.Ordinal))
        {
            // An explicit, inspected first-fence region; the partial second fence stays untouched.
            var document = await File.ReadAllTextAsync(Path.Combine(skillRoot, "evals", "files", "repair.md"), cancellationToken).ConfigureAwait(false);
            var (start, source) = FindFirstCsharpFence(document);
            var path = Path.Combine(evidence, "repair.md");
            if (item.Name == "markdown-before")
            {
                await File.WriteAllTextAsync(path, document, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RunToolAsync(sampleTools, ["replace-region", "--path", path, "--start", start.ToString(CultureInfo.InvariantCulture),
                    "--expected-source", source, "--replacement-source", source + ";", "--quiet", "--no-heartbeat"], cancellationToken).ConfigureAwait(false);
                source += ";";
            }

            manifestJson = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "console", ["framework"] = "net10.0", ["source"] = source }.ToJsonString(Indented);
        }
        else
        {
            manifestJson = await File.ReadAllTextAsync(Path.Combine(skillRoot, "evals", "files", item.Name + ".json"), cancellationToken).ConfigureAwait(false);
        }

        var framework = JsonNode.Parse(manifestJson)?["framework"]?.GetValue<string>();
        return (manifestJson, framework);
    }

    private static async Task<JsonObject> DescribeNativeAsync(string enginePath, CancellationToken cancellationToken)
    {
        await using var engine = File.OpenRead(enginePath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(engine, cancellationToken).ConfigureAwait(false));
        var info = await RequireAsync(new("dotnet", ["--info"], Directory.GetCurrentDirectory(), Timeout: InventoryTimeout), "Native SDK inventory", cancellationToken).ConfigureAwait(false);
        var runtimes = await RequireAsync(new("dotnet", ["--list-runtimes"], Directory.GetCurrentDirectory(), Timeout: InventoryTimeout), "Native runtime inventory", cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["engineSha256"] = hash,
            ["dotnetInfo"] = Lines(info),
            ["runtimes"] = Lines(runtimes),
        };
    }

    private static async Task<JsonObject> DescribeDockerAsync(CancellationToken cancellationToken)
    {
        var images = new JsonObject();
        foreach (var tag in DockerTags)
        {
            var image = $"codebeltnet/csrun:{tag}";
            var directory = Directory.GetCurrentDirectory();
            // Inventory first so docker run can pull an image that is not cached locally.
            var sdks = await RequireAsync(new("docker", ["run", "--rm", "--entrypoint", "dotnet", image, "--list-sdks"], directory, Timeout: InventoryTimeout), $"SDK inventory of {image}", cancellationToken).ConfigureAwait(false);
            var inspectText = await RequireAsync(new("docker", ["image", "inspect", image, "--format", "{{json .}}"], directory, Timeout: InventoryTimeout), $"Inspect of {image}", cancellationToken).ConfigureAwait(false);
            var runtimes = await RequireAsync(new("docker", ["run", "--rm", "--entrypoint", "dotnet", image, "--list-runtimes"], directory, Timeout: InventoryTimeout), $"Runtime inventory of {image}", cancellationToken).ConfigureAwait(false);
            var inspect = JsonNode.Parse(inspectText) ?? throw new InvalidDataException($"docker image inspect returned no JSON for {image}.");
            images[image] = new JsonObject
            {
                ["imageId"] = inspect["Id"]?.DeepClone(),
                ["digests"] = inspect["RepoDigests"]?.DeepClone(),
                ["labels"] = inspect["Config"]?["Labels"]?.DeepClone(),
                ["os"] = inspect["Os"]?.DeepClone(),
                ["architecture"] = inspect["Architecture"]?.DeepClone(),
                ["sdks"] = Lines(sdks),
                ["runtimes"] = Lines(runtimes),
            };
        }

        return images;
    }

    private static JsonArray Lines(string text) =>
        new(text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).Select(line => (JsonNode?)line).ToArray());

    private static async Task<string> RunToolAsync(string assembly, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        await RequireAsync(new("dotnet", [assembly, "sample-tools", .. arguments], Directory.GetCurrentDirectory(), Timeout: InventoryTimeout),
            $"sample-tools {arguments[0]}", cancellationToken).ConfigureAwait(false);

    private static async Task<string> RequireAsync(ChildProcessRequest request, string description, CancellationToken cancellationToken)
    {
        var output = await CaptureAsync(request, cancellationToken).ConfigureAwait(false);
        if (output.ExitCode != 0)
        {
            var reason = output.TimedOut ? "timed out" : $"failed with exit code {output.ExitCode}";
            throw new InvalidDataException($"{description} {reason}: {output.Stderr.Trim()}");
        }

        return output.Stdout;
    }

    internal sealed record Captured(int? ExitCode, bool TimedOut, bool LingeringProcesses, string Stdout, string Stderr);

    internal static async Task<Captured> CaptureAsync(ChildProcessRequest request, CancellationToken cancellationToken)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outcome = await ChildProcess.RunAsync(request, (line, isError) =>
        {
            var target = isError ? stderr : stdout;
            lock (target)
            {
                target.Append(line).Append('\n');
            }
        }, onStarted: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new Captured(outcome.ExitCode, outcome.TimedOut, outcome.LingeringProcesses, stdout.ToString(), stderr.ToString());
    }

    private static Task WriteTextAsync(string path, string text, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(path, text, new UTF8Encoding(false), cancellationToken);
}
