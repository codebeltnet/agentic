using System.Globalization;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.DotnetCsrun;

/// <summary>The <c>sample-tools</c> capability of dotnet-csrun.</summary>
internal static class SampleToolsCommand
{
    private static readonly string[] ProgressGuardOptionNames = ["path", "manifestfile", "blockfile", "expectedfile", "replacementfile", "enginepath"];

    public static async Task<int> RunAsync(string[] args)
    {
        // Command line for the dotnet-csrun artifact helpers in SampleArtifacts.cs (canonical identity, execution-pair generation,
        // literal manifest extraction, encoding-preserving source region replacement) and EngineCache.cs (verified engine resolution).
        // stdout carries only the machine-readable result; progress, heartbeats, warnings and errors go to stderr.
        const string usage = """
            sample-tools identity (--manifest-json <json> | --manifest-file <path>)
            sample-tools pair (--manifest-json <json> | --manifest-file <path>) --image <image> [--engine-path <path>]
            sample-tools extract-manifest (--block <text> | --block-file <path>)
            sample-tools replace-region --path <file> --start <int> (--expected-source <text> | --expected-file <path>) (--replacement-source <text> | --replacement-file <path>)
            sample-tools resolve-engine [--cache-directory <dir>] [--max-age-minutes <0-10080>] [--force-refresh] [--release-api-url <url>] [--timeout-seconds <1-300>]

            output options: --quiet  --no-heartbeat  --heartbeat-seconds <n>  --progress-file <path>
            PowerShell-style option names such as -ManifestJson, -EnginePath and -CacheDirectory are accepted too.
            Exit codes: 0 done, 1 failed, 2 usage error.
            """;

        string[] commands = ["identity", "pair", "extract-manifest", "replace-region", "resolve-engine"];
        string[] valueOptions =
        [
            "manifestjson", "manifestfile", "image", "enginepath",
            "block", "blockfile",
            "path", "start", "expectedsource", "expectedfile", "replacementsource", "replacementfile",
            "cachedirectory", "maxageminutes", "releaseapiurl", "timeoutseconds",
            .. CommandArguments.ObservabilityValues
        ];
        string[] switchOptions = ["forcerefresh", .. CommandArguments.ObservabilitySwitches];

        var jsonPrettyOptions = SampleArtifacts.PrettyJson;

        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is [] or ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(usage);
            return args.Length == 0 ? 2 : 0;
        }

        string command;
        CommandArguments options;
        try
        {
            command = args[0].ToLowerInvariant();
            if (!commands.Contains(command)) throw new ArgumentException($"Unknown command '{args[0]}'.");
            options = CommandArguments.Parse(args[1..], valueOptions, switchOptions);
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };

        ProgressWriter? reporter = null;
        try
        {
            // The snapshot must not replace one of the command's files, nor anything in the engine cache.
            var progressPath = options.ProgressTarget([
                .. ProgressGuardOptionNames.Select(name => new ProgressGuardPath($"--{name}", Single(name))),
                new ProgressGuardPath("--cache-directory", Single("cachedirectory"), ProgressGuard.Tree)]);
            reporter = ProgressWriter.Begin($"sample-tools {command}", $"in {Directory.GetCurrentDirectory()}", progressPath, $"dotnet-csrun:sample-tools:{command}",
                options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);

            switch (command)
            {
                case "identity":
                {
                    var manifestJson = ReadTextOption("manifestjson", "manifestfile", "manifest");
                    var identity = SampleArtifacts.ComputeIdentity(manifestJson);
                    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(identity, jsonPrettyOptions));
                    reporter.Finish(true, $"manifestSha256={identity.ManifestSha256[..12]}");
                    return 0;
                }
                case "pair":
                {
                    var manifestJson = ReadTextOption("manifestjson", "manifestfile", "manifest");
                    var image = Single("image");
                    if (string.IsNullOrWhiteSpace(image)) throw new UsageException("--image is required.");
                    var pair = SampleArtifacts.BuildExecutionPair(manifestJson, image, Single("enginepath"));
                    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(pair, jsonPrettyOptions));
                    reporter.Finish(true, $"generated native and docker wrappers for {image}");
                    return 0;
                }
                case "extract-manifest":
                {
                    var block = ReadTextOption("block", "blockfile", "block");
                    var extracted = SampleArtifacts.ExtractWrapperManifest(block);
                    await Console.Out.WriteAsync(extracted);
                    reporter.Finish(true, $"extracted manifest ({extracted.Length} chars)");
                    return 0;
                }
                case "replace-region":
                {
                    var path = Single("path");
                    if (string.IsNullOrWhiteSpace(path)) throw new UsageException("--path is required.");
                    var startText = Single("start");
                    if (string.IsNullOrWhiteSpace(startText) || !int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                        throw new UsageException("--start must be an integer.");
                    var expected = ReadAllowEmptyOption("expectedsource", "expectedfile", "expected source");
                    var replacement = ReadAllowEmptyOption("replacementsource", "replacementfile", "replacement source");
                    SampleArtifacts.ReplaceSourceRegion(path, start, expected, replacement);
                    reporter.Finish(true, $"updated {Path.GetFullPath(path)}");
                    return 0;
                }
                default: // resolve-engine
                {
                    var cacheDir = Single("cachedirectory");
                    var maxAge = Number("maxageminutes", 60, 0, 10080);
                    var forceRefresh = options.Has("forcerefresh");
                    var releaseApiUrl = Single("releaseapiurl") ?? EngineCache.OfficialReleaseApiUrl;
                    var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 30, 1, 300));
                    var resolved = await EngineCache.ResolveAsync(cacheDir, maxAge, forceRefresh, releaseApiUrl, timeout, reporter.Progress, reporter.Warning, stop.Token);
                    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(resolved, jsonPrettyOptions));
                    reporter.Finish(true, $"source={resolved.Source} tag={resolved.Tag}");
                    return 0;
                }
            }
        }
        catch (UsageException exception)
        {
            reporter?.Finish(false, exception.Message);
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 2;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            reporter?.Finish(false, "cancelled before it finished");
            return 1;
        }
        catch (Exception exception)
        {
            reporter?.Finish(false, exception.Message);
            await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }
        finally
        {
            reporter?.Dispose();
        }

        string ReadTextOption(string inlineName, string fileName, string label)
        {
            var inline = Single(inlineName);
            var file = Single(fileName);
            if (inline is not null && file is not null) throw new UsageException($"Specify either --{inlineName} or --{fileName}, not both.");
            if (file is not null) return File.ReadAllText(file);
            if (string.IsNullOrWhiteSpace(inline)) throw new UsageException($"One of --{inlineName} or --{fileName} is required for {label}.");
            return inline;
        }

        string ReadAllowEmptyOption(string inlineName, string fileName, string label)
        {
            var inline = Single(inlineName);
            var file = Single(fileName);
            if (inline is not null && file is not null) throw new UsageException($"Specify either --{inlineName} or --{fileName}, not both.");
            if (file is not null) return File.ReadAllText(file);
            if (inline is null) throw new UsageException($"One of --{inlineName} or --{fileName} is required for {label}.");
            return inline;
        }

        string? Single(string name) => options.Single(name);

        int Number(string name, int fallback, int minimum, int maximum) => options.Number(name, fallback, minimum, maximum);
    }
}
