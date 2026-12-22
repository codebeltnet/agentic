using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.DotnetNewSlnx;

/// <summary>The <c>resolve-package-versions</c> capability of dotnet-new-app-slnx.</summary>
internal static class ResolvePackageVersionsCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Resolves stable listed NuGet candidate versions for placeholders in Directory.Packages.props.
        // stdout carries only the JSON map; progress, heartbeats, warnings and errors go to stderr.
        const string defaultServiceIndex = "https://api.nuget.org/v3/index.json";
        const string usage = """
            resolve-package-versions --target-framework <tfm> --template-path <path> [--service-index-url <url>]
                                     [--max-parallel <1-16>] [--timeout-seconds <1-300>]
                                     [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>] [--progress-file <path>]
            --template-path is the skill's assets/shared/Directory.Packages.props. PowerShell-style names such as -TargetFramework and -TemplatePath are accepted too.
            Exit codes: 0 done, 1 failed, 2 usage error.
            """;

        string[] valueOptions = ["targetframework", "templatepath", "serviceindexurl", "maxparallel", "timeoutseconds", .. CommandArguments.ObservabilityValues];
        string[] switchOptions = CommandArguments.ObservabilitySwitches;

        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(usage);
            return 0;
        }

        CommandArguments options;
        try
        {
            options = CommandArguments.Parse(args, valueOptions, switchOptions);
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
            var targetFramework = Single("targetframework");
            if (string.IsNullOrWhiteSpace(targetFramework))
            {
                throw new UsageException("--target-framework is required.");
            }

            // The tool runs from its package, so the template comes from the skill that calls it.
            var templatePath = Path.GetFullPath(Single("templatepath") ?? throw new UsageException("--template-path is required: pass <skill-root>/assets/shared/Directory.Packages.props."));
            if (!File.Exists(templatePath))
            {
                throw new FileNotFoundException($"Template file not found: {templatePath}", templatePath);
            }

            var serviceIndexUrl = Single("serviceindexurl") ?? defaultServiceIndex;
            var maxParallel = Number("maxparallel", 8, 1, 16);
            var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 15, 1, 300));
            var progressPath = options.ProgressTarget(new ProgressGuardPath("--template-path", templatePath));
            reporter = ProgressWriter.Begin("resolve-package-versions", $"targetFramework={targetFramework}", progressPath, "scaffold:resolve-package-versions",
                options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
            void Reads(int total, int completed, int failed, int active) => reporter.Count("resolving package registrations",
                new ProgressCounts(total, completed, failed, active, Math.Max(total - completed - failed - active, 0)), $"packages: {completed}/{total} done, {failed} failed, {active} active");

            var entries = ReadTemplateEntries(templatePath);
            if (entries.Count == 0)
            {
                throw new InvalidOperationException($"No PackageVersion entries found in {templatePath}");
            }

            // The output is keyed by placeholder, so a shared one would silently keep only the last package's versions.
            if (entries.GroupBy(entry => entry.Placeholder, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } duplicate)
            {
                throw new InvalidOperationException($"Version placeholder '{duplicate.Key}' is used by more than one PackageVersion in {templatePath}: {string.Join(", ", duplicate.Select(entry => entry.PackageId))}.");
            }

            using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-scaffold-resolver/1.0");

            reporter.Progress("reading NuGet service index");
            var registrationBase = await GetRegistrationBaseAsync(http, serviceIndexUrl, timeout, stop.Token);

            var resolved = new (string Placeholder, string PackageId, List<string> Versions)[entries.Count];
            var total = entries.Count;
            var completed = 0;
            var failed = 0;
            var active = 0;
            Reads(total, 0, 0, 0);

            using var gate = new SemaphoreSlim(maxParallel, maxParallel);
            var tasks = entries.Select(async (entry, index) =>
            {
                await gate.WaitAsync(stop.Token);
                var nowActive = Interlocked.Increment(ref active);
                Reads(total, Volatile.Read(ref completed), Volatile.Read(ref failed), nowActive);
                try
                {
                    var versions = await ResolvePackageVersionsAsync(http, registrationBase, entry.PackageId, timeout, stop.Token);
                    resolved[index] = (entry.Placeholder, entry.PackageId, versions);
                    var nowCompleted = Interlocked.Increment(ref completed);
                    nowActive = Interlocked.Decrement(ref active);
                    Reads(total, nowCompleted, Volatile.Read(ref failed), nowActive);
                }
                catch
                {
                    var nowFailed = Interlocked.Increment(ref failed);
                    nowActive = Interlocked.Decrement(ref active);
                    Reads(total, Volatile.Read(ref completed), nowFailed, nowActive);
                    throw;
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);

            var output = new JsonObject();
            foreach (var item in resolved)
            {
                var candidates = new JsonArray();
                foreach (var version in item.Versions) candidates.Add(version);
                output[item.Placeholder] = new JsonObject
                {
                    ["package_id"] = item.PackageId,
                    ["version"] = item.Versions[0],
                    ["candidate_versions"] = candidates,
                    ["target_framework"] = targetFramework,
                    ["compatibility_status"] = "provisional",
                };
            }

            reporter.Warning("Inspect package assets and dependency ranges, then restore and build the combined scaffold for the selected framework before accepting a candidate.");
            await Console.Out.WriteLineAsync(output.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            reporter.Finish(true, $"resolved {resolved.Length} package placeholder(s) for {targetFramework}");
            return 0;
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

        static List<(string PackageId, string Placeholder)> ReadTemplateEntries(string templatePath)
        {
            var document = XDocument.Load(templatePath);
            var list = new List<(string, string)>();
            var root = document.Root;
            if (root is null || root.Name.LocalName != "Project") return list;
            foreach (var group in root.Elements().Where(e => e.Name.LocalName == "ItemGroup"))
            {
                foreach (var node in group.Elements().Where(e => e.Name.LocalName == "PackageVersion"))
                {
                    var include = node.Attribute("Include")?.Value;
                    var version = node.Attribute("Version")?.Value;
                    if (!string.IsNullOrWhiteSpace(include) && !string.IsNullOrWhiteSpace(version))
                    {
                        list.Add((include, version));
                    }
                }
            }
            return list;
        }

        static async Task<string> GetRegistrationBaseAsync(HttpClient http, string serviceIndexUrl, TimeSpan timeout, CancellationToken token)
        {
            using var document = await GetJsonAsync(http, serviceIndexUrl, timeout, token);
            if (document.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
            {
                foreach (var resource in resources.EnumerateArray())
                {
                    // JSON-LD allows @type to be one type or an array of them.
                    if (resource.TryGetProperty("@type", out var typeProp)
                        && (typeProp.ValueKind == JsonValueKind.Array ? typeProp.EnumerateArray().ToArray() : [typeProp])
                            .Any(type => type.ValueKind == JsonValueKind.String && type.GetString() == "RegistrationsBaseUrl/3.6.0")
                        && resource.TryGetProperty("@id", out var idProp)
                        && !string.IsNullOrWhiteSpace(idProp.GetString()))
                    {
                        return idProp.GetString()!;
                    }
                }
            }
            throw new InvalidOperationException("Could not locate RegistrationsBaseUrl/3.6.0 in the NuGet service index.");
        }

        static async Task<List<string>> ResolvePackageVersionsAsync(HttpClient http, string registrationBase, string packageId, TimeSpan timeout, CancellationToken token)
        {
            var indexUrl = $"{registrationBase.TrimEnd('/')}/{packageId.ToLowerInvariant()}/index.json";
            using var index = await GetJsonAsync(http, indexUrl, timeout, token);
            var versions = new List<string>();
            if (index.RootElement.TryGetProperty("items", out var pages) && pages.ValueKind == JsonValueKind.Array)
            {
                foreach (var page in pages.EnumerateArray())
                {
                    if (page.TryGetProperty("items", out var inlineLeaves) && inlineLeaves.ValueKind == JsonValueKind.Array)
                    {
                        CollectLeaves(inlineLeaves, versions);
                    }
                    else if (page.TryGetProperty("@id", out var pageUrlProp) && !string.IsNullOrWhiteSpace(pageUrlProp.GetString()))
                    {
                        using var remotePage = await GetJsonAsync(http, pageUrlProp.GetString()!, timeout, token);
                        if (remotePage.RootElement.TryGetProperty("items", out var remoteLeaves) && remoteLeaves.ValueKind == JsonValueKind.Array)
                        {
                            CollectLeaves(remoteLeaves, versions);
                        }
                    }
                }
            }

            var sorted = versions
                .Select(v => (Raw: v, Parsed: ParseVersionKey(v)))
                .OrderByDescending(item => item.Parsed)
                .Select(item => item.Raw)
                .ToList();

            if (sorted.Count == 0)
            {
                throw new InvalidOperationException($"No stable listed versions returned for {packageId} from {indexUrl}");
            }
            return sorted;

            static void CollectLeaves(JsonElement leaves, List<string> target)
            {
                foreach (var leaf in leaves.EnumerateArray())
                {
                    if (!leaf.TryGetProperty("catalogEntry", out var entry) || entry.ValueKind != JsonValueKind.Object) continue;
                    var listed = entry.TryGetProperty("listed", out var listedProp) && listedProp.ValueKind == JsonValueKind.True;
                    var version = entry.TryGetProperty("version", out var versionProp) ? versionProp.GetString() : null;
                    if (listed && !string.IsNullOrWhiteSpace(version) && !version.Split('+', 2)[0].Contains('-'))
                    {
                        target.Add(version);
                    }
                }
            }
        }

        static Version ParseVersionKey(string versionText)
        {
            var core = versionText.Split('+', 2)[0];
            return Version.TryParse(core, out var parsed)
                ? new Version(parsed.Major, Math.Max(parsed.Minor, 0), Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0))
                : throw new FormatException($"Could not parse version '{versionText}'.");
        }

        static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, TimeSpan timeout, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);
            try
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
                return await JsonDocument.ParseAsync(stream, cancellationToken: linked.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s requesting {url}.");
            }
        }

        string? Single(string name) => options.Single(name);

        int Number(string name, int fallback, int minimum, int maximum) => options.Number(name, fallback, minimum, maximum);
    }
}
