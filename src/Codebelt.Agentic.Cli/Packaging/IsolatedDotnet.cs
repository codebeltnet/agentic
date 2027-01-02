using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Packaging;

/// <summary>Runs the .NET SDK where neither a repository nor the user's NuGet configuration decides what it does.</summary>
internal static class IsolatedDotnet
{
    internal const string ProbeProject = "probe.proj";

    internal static void DeleteScratch(DirectoryInfo scratch)
    {
        try
        {
            scratch.Delete(recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A scanner or indexer can hold a file briefly; the temp folder is the operating system's to clean.
        }
    }

    /// <summary>
    /// Runs <c>dotnet</c> in a consumer directory of its own: no repository nuget.config or global.json applies, so dotnet
    /// selects the newest SDK and NuGet sees exactly <paramref name="sources"/>. <paramref name="project"/> is written there as
    /// <see cref="ProbeProject"/>. <c>Output</c> holds both streams.
    /// </summary>
    internal static async Task<(int? Exit, string Stdout, string Output)> RunAsync(IReadOnlyList<string> sources, IReadOnlyList<string> arguments, string? packages, string? httpCache,
        TimeSpan timeout, CancellationToken cancellationToken, string? project = null)
    {
        var consumer = Directory.CreateTempSubdirectory("agentic-dnx-");
        try
        {
            // Plain HTTP stays refused, except to this machine.
            var entries = string.Concat(sources.Select((source, index) =>
                $"<add key=\"source{index}\" value=\"{System.Security.SecurityElement.Escape(source)}\"{(Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri is { Scheme: "http", IsLoopback: true } ? " allowInsecureConnections=\"true\"" : "")} />"));
            await File.WriteAllTextAsync(Path.Combine(consumer.FullName, "nuget.config"),
                $"<configuration><packageSources><clear />{entries}</packageSources></configuration>", cancellationToken).ConfigureAwait(false);
            if (project is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(consumer.FullName, ProbeProject), project, cancellationToken).ConfigureAwait(false);
            }

            var stdout = new StringBuilder();
            var output = new StringBuilder();
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest("dotnet", [.. arguments], consumer.FullName, CreateEnvironment(packages, httpCache), timeout),
                (line, isStderr) =>
                {
                    lock (output)
                    {
                        output.AppendLine(line);
                        if (!isStderr)
                        {
                            stdout.AppendLine(line);
                        }
                    }
                },
                onStarted: null,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return (outcome.TimedOut ? null : outcome.ExitCode, stdout.ToString(), output.ToString());
        }
        finally
        {
            DeleteScratch(consumer);
        }
    }

    internal static Dictionary<string, string> CreateEnvironment(string? packages, string? httpCache = null)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_UI_LANGUAGE"] = "en",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            // .NET 11 versionless dnx probes feeds with a 100 ms default timeout when a version is already cached and silently falls back to the cache.
            ["DNX_FEED_TIMEOUT_MILLISECONDS"] = "30000",
        };
        if (packages is not null)
        {
            environment["NUGET_PACKAGES"] = packages;
        }

        if (httpCache is not null)
        {
            environment["NUGET_HTTP_CACHE_PATH"] = httpCache;
        }

        return environment;
    }
}
