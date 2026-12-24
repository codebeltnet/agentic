using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Versioning;

namespace Codebelt.Agentic.Cli.DotnetTest;

internal static class PackageResolution
{
#pragma warning disable S1075 // Canonical public NuGet.org v3 service index default; overridable via --source.
    public const string DefaultServiceIndexUrl = "https://api.nuget.org/v3/index.json";
#pragma warning restore S1075
    private static readonly Regex XunitPackageRegex = new(@"^xunit(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex StableVersionRegex = new(@"^\d+(?:\.\d+){1,3}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex TfmRegex = new(@"^net(?:standard)?\d+(?:\.\d+)+$|^net\d{2,3}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static async Task<JsonObject> ResolveAsync(
        IReadOnlyList<string> targetFrameworks,
        string role,
        IReadOnlyList<string>? explicitPackageIds,
        string? xunitAnchorPackageId,
        string? xunitAnchorVersion,
        int maximumCandidates,
        string? cacheDirectory,
        string? traceFile,
        string serviceIndexUrl,
        int maxParallel,
        TimeSpan timeout,
        string? restoreExecutable,
        Action<string>? onPhase,
        Action<int, int, int, int>? onReads,
        CancellationToken token)
    {
        if (maximumCandidates is < 1 or > 100)
            throw new ArgumentException($"MaximumCandidates must be between 1 and 100. Found '{maximumCandidates}'.");

        foreach (var framework in targetFrameworks)
        {
            if (!TfmRegex.IsMatch(framework))
                throw new ArgumentException($"Unsupported target framework syntax: '{framework}'.");
        }

        var codebeltPackage = string.Equals(role, "Unit", StringComparison.OrdinalIgnoreCase)
            ? "Codebelt.Extensions.Xunit"
            : "Codebelt.Extensions.Xunit.App";
        List<string> packageIds = explicitPackageIds is { Count: > 0 }
            ? [.. explicitPackageIds]
            : ["Microsoft.NET.Test.Sdk", "xunit.v3", "xunit.v3.runner.console", "xunit.runner.visualstudio", codebeltPackage];

        var anchorPackageId = string.IsNullOrWhiteSpace(xunitAnchorPackageId) ? codebeltPackage : xunitAnchorPackageId;
        // An id becomes part of a project file and of feed URLs.
        if (packageIds.Append(anchorPackageId).FirstOrDefault(id => !PackageIdentifier.IsValid(id)) is { } invalidId)
            throw new ArgumentException($"'{invalidId}' is not a valid NuGet package id.");

        var hasAnchored = packageIds.Any(id => XunitPackageRegex.IsMatch(id));

        using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-dotnet-test/1.0");

        var startedAt = DateTimeOffset.UtcNow;
        string? flatContainerAddress = null;
        XunitAnchor? anchor = null;

        if (hasAnchored)
        {
            onPhase?.Invoke($"resolving xUnit anchor ({anchorPackageId})");
            flatContainerAddress = await GetPackageBaseAddressAsync(http, serviceIndexUrl, timeout, token);
            anchor = await ResolveXunitAnchorAsync(http, flatContainerAddress, anchorPackageId, xunitAnchorVersion, timeout, token);
        }

        var anchorKey = anchor is null ? string.Empty : $"{anchor.PackageId}/{anchor.Version}";
        var cacheKey = string.IsNullOrWhiteSpace(cacheDirectory)
            ? null
            : ComputeCacheKey(role, targetFrameworks, packageIds, maximumCandidates, anchorKey, serviceIndexUrl);
        var cachePath = cacheKey is null ? null : Path.Combine(cacheDirectory!, cacheKey + ".json");

        if (cachePath is not null && File.Exists(cachePath))
        {
            var cachedNode = JsonNode.Parse(await File.ReadAllTextAsync(cachePath, Utf8NoBom, token))!.AsObject();
            var hitDuration = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 3);
            cachedNode["cache"] = new JsonObject
            {
                ["enabled"] = true,
                ["hit"] = true,
                ["key"] = cacheKey,
            };
            cachedNode["timing"] = new JsonObject { ["durationSeconds"] = hitDuration };
            WriteTrace(traceFile, role, targetFrameworks, packageIds, maximumCandidates, true, hitDuration, anchorKey);
            return cachedNode;
        }

        if (flatContainerAddress is null)
        {
            onPhase?.Invoke("reading NuGet service index");
            flatContainerAddress = await GetPackageBaseAddressAsync(http, serviceIndexUrl, timeout, token);
        }

        var uniqueIds = packageIds.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
        var fetched = new PackageCandidateList[uniqueIds.Count];
        var totalReads = uniqueIds.Count;
        var completedReads = 0;
        var failedReads = 0;
        var activeReads = 0;
        onReads?.Invoke(totalReads, 0, 0, 0);

        using (var gate = new SemaphoreSlim(Math.Clamp(maxParallel, 1, 16)))
        {
            var tasks = uniqueIds.Select(async (id, index) =>
            {
                await gate.WaitAsync(token);
                var nowActive = Interlocked.Increment(ref activeReads);
                onReads?.Invoke(totalReads, Volatile.Read(ref completedReads), Volatile.Read(ref failedReads), nowActive);
                try
                {
                    var (source, versions) = await GetStableVersionsAsync(http, flatContainerAddress, id, timeout, token);
                    if (versions.Count == 0)
                        throw new InvalidOperationException($"NuGet returned no stable versions for '{id}'.");
                    // Anchor first, trim second so packages with newest releases above the anchor major keep valid candidates.
                    var candidates = SelectAnchoredCandidates(id, versions, anchor).Take(maximumCandidates).ToList();
                    fetched[index] = new PackageCandidateList(id, source, candidates);
                    var nowCompleted = Interlocked.Increment(ref completedReads);
                    nowActive = Interlocked.Decrement(ref activeReads);
                    onReads?.Invoke(totalReads, nowCompleted, Volatile.Read(ref failedReads), nowActive);
                }
                catch
                {
                    var nowFailed = Interlocked.Increment(ref failedReads);
                    nowActive = Interlocked.Decrement(ref activeReads);
                    onReads?.Invoke(totalReads, Volatile.Read(ref completedReads), nowFailed, nowActive);
                    throw;
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();
            await Task.WhenAll(tasks);
        }

        var workspace = Path.Combine(Path.GetTempPath(), "dotnet-test-package-resolution-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            onPhase?.Invoke("verifying combined package compatibility via dotnet restore");
            string dotnetExe;
            if (string.IsNullOrWhiteSpace(restoreExecutable))
            {
                dotnetExe = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            }
            else
            {
                dotnetExe = restoreExecutable;
            }
            var resolution = await ResolvePackageSetAsync(fetched, 0, [], targetFrameworks, workspace, dotnetExe, timeout, token);
            if (!resolution.Compatible)
            {
                throw new InvalidOperationException(
                    $"No stable '{resolution.PackageId}' version among the newest {resolution.CandidateCount} candidates restored with a compatible package set for '{string.Join(';', targetFrameworks)}'. Last restore output:\n{resolution.Output}");
            }

            var resolvedArray = new JsonArray();
            foreach (var pkg in resolution.Packages.OrderBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase))
            {
                resolvedArray.Add(new JsonObject
                {
                    ["packageId"] = pkg.PackageId,
                    ["version"] = pkg.Version,
                    ["source"] = pkg.Source,
                    ["compatibility"] = "combined restore passed",
                    ["constraint"] = GetAnchorConstraint(pkg.PackageId, pkg.Version, anchor),
                });
            }

            var durationSeconds = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 3);
            JsonObject? anchorJson = null;
            if (anchor is not null)
            {
                var depsObj = new JsonObject();
                foreach (var (k, v) in anchor.Pins) depsObj[k] = v;
                anchorJson = new JsonObject
                {
                    ["packageId"] = anchor.PackageId,
                    ["version"] = anchor.Version,
                    ["major"] = anchor.Major,
                    ["source"] = anchor.Source,
                    ["declaredDependencies"] = depsObj,
                };
            }

            var tfmArray = new JsonArray();
            foreach (var tfm in targetFrameworks) tfmArray.Add(tfm);

            var result = new JsonObject
            {
                ["role"] = role,
                ["targetFrameworks"] = tfmArray,
                ["maximumCandidates"] = maximumCandidates,
                ["xunitAnchor"] = anchorJson,
                ["cache"] = new JsonObject
                {
                    ["enabled"] = cachePath is not null,
                    ["hit"] = false,
                    ["key"] = cacheKey,
                },
                ["timing"] = new JsonObject { ["durationSeconds"] = durationSeconds },
                ["packages"] = resolvedArray,
            };

            if (cachePath is not null)
            {
                var dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                var tmp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(tmp, result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), Utf8NoBom, token);
                File.Move(tmp, cachePath, overwrite: true);
            }

            WriteTrace(traceFile, role, targetFrameworks, packageIds, maximumCandidates, false, durationSeconds, anchorKey);
            return result;
        }
        finally
        {
            if (Directory.Exists(workspace))
            {
                try { Directory.Delete(workspace, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
            }
        }
    }

    private static async Task<SetResolution> ResolvePackageSetAsync(
        PackageCandidateList[] packageCandidates,
        int index,
        List<SelectedPackage> selected,
        IReadOnlyList<string> frameworks,
        string workspace,
        string dotnetExe,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (index >= packageCandidates.Length)
        {
            return new SetResolution(true, selected, null, 0, null);
        }

        var package = packageCandidates[index];
        string? lastFailure = null;
        foreach (var candidate in package.Candidates)
        {
            token.ThrowIfCancellationRequested();
            var pkgWorkspace = Path.Combine(workspace, Path.GetRandomFileName());
            Directory.CreateDirectory(pkgWorkspace);
            var trial = new List<SelectedPackage>(selected)
            {
                new(package.PackageId, candidate.Text, package.Source),
            };
            var compat = await TestPackageCompatibilityAsync(trial, frameworks, pkgWorkspace, dotnetExe, timeout, token);
            if (!compat.Compatible)
            {
                lastFailure = compat.Output;
                continue;
            }

            var nested = await ResolvePackageSetAsync(packageCandidates, index + 1, trial, frameworks, workspace, dotnetExe, timeout, token);
            if (nested.Compatible) return nested;
            lastFailure = nested.Output;
        }

        return new SetResolution(false, [], package.PackageId, package.Candidates.Count, lastFailure);
    }

    private static async Task<(bool Compatible, string Output)> TestPackageCompatibilityAsync(
        List<SelectedPackage> packages,
        IReadOnlyList<string> frameworks,
        string workspace,
        string dotnetExe,
        TimeSpan timeout,
        CancellationToken token)
    {
        var projectPath = Path.Combine(workspace, "compatibility.csproj");
        var project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement(frameworks.Count == 1 ? "TargetFramework" : "TargetFrameworks", string.Join(';', frameworks)),
                new XElement("RestorePackagesPath", Path.Combine(workspace, "packages"))),
            new XElement("ItemGroup", packages.Select(p =>
                new XElement("PackageReference", new XAttribute("Include", p.PackageId), new XAttribute("Version", p.Version)))));
        await File.WriteAllTextAsync(projectPath, project.ToString(), Utf8NoBom, token);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(timeout);
        try
        {
            var startInfo = Git.CreateStartInfo(dotnetExe, workspace, ["restore", projectPath, "--nologo", "--verbosity", "quiet", "--force-evaluate", "-nodeReuse:false"]);
            startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            var res = await Git.RunProcessAsync(startInfo, linked.Token);
            var combined = string.Join(Environment.NewLine, new[] { res.Output.TrimEnd(), res.Error.TrimEnd() }.Where(s => s.Length > 0));
            return (res.Code == 0, combined);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (false, $"dotnet restore timed out after {timeout.TotalSeconds:0.#}s.");
        }
    }

    private static async Task<string> GetPackageBaseAddressAsync(HttpClient http, string serviceIndexUrl, TimeSpan timeout, CancellationToken token)
    {
        var text = await GetStringAsync(http, serviceIndexUrl, timeout, token);
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in resources.EnumerateArray())
            {
                if (r.TryGetProperty("@type", out var t) && string.Equals(t.GetString(), "PackageBaseAddress/3.0.0", StringComparison.Ordinal)
                    && r.TryGetProperty("@id", out var id) && !string.IsNullOrWhiteSpace(id.GetString()))
                {
                    var addr = id.GetString()!;
                    return addr.EndsWith('/') ? addr : addr + "/";
                }
            }
        }
        throw new InvalidOperationException("NuGet service index did not expose PackageBaseAddress/3.0.0.");
    }

    private static async Task<(string Source, List<VersionKey> Versions)> GetStableVersionsAsync(HttpClient http, string baseAddress, string packageId, TimeSpan timeout, CancellationToken token)
    {
        var indexUrl = $"{baseAddress}{packageId.ToLowerInvariant()}/index.json";
        string text;
        try
        {
            text = await GetStringAsync(http, indexUrl, timeout, token);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"NuGet lookup failed for '{packageId}' at '{indexUrl}': {exception.Message}", exception);
        }

        using var doc = JsonDocument.Parse(text);
        var versions = doc.RootElement.GetProperty("versions").EnumerateArray()
            .Select(v => v.GetString() ?? string.Empty)
            .Where(v => StableVersionRegex.IsMatch(v))
            .Select(ParseVersionKey)
            .OrderByDescending(v => v.Major)
            .ThenByDescending(v => v.Minor)
            .ThenByDescending(v => v.Patch)
            .ThenByDescending(v => v.Revision)
            .ToList();
        return (indexUrl, versions);
    }

    private static async Task<XunitAnchor> ResolveXunitAnchorAsync(HttpClient http, string baseAddress, string packageId, string? explicitVersion, TimeSpan timeout, CancellationToken token)
    {
        var anchorVersion = explicitVersion;
        if (string.IsNullOrWhiteSpace(anchorVersion))
        {
            var (_, versions) = await GetStableVersionsAsync(http, baseAddress, packageId, timeout, token);
            if (versions.Count == 0)
                throw new InvalidOperationException($"NuGet returned no stable versions for the xUnit anchor package '{packageId}'.");
            anchorVersion = versions[0].Text;
        }
        if (!StableVersionRegex.IsMatch(anchorVersion))
            throw new ArgumentException($"XunitAnchorVersion must be a stable version such as '11.2.1'. Found '{anchorVersion}'.");

        var nuspecUrl = $"{baseAddress}{packageId.ToLowerInvariant()}/{anchorVersion.ToLowerInvariant()}/{packageId.ToLowerInvariant()}.nuspec";
        string nuspecText;
        try
        {
            nuspecText = await GetStringAsync(http, nuspecUrl, timeout, token);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"NuGet nuspec lookup failed for '{packageId}' {anchorVersion} at '{nuspecUrl}': {exception.Message}", exception);
        }

        var doc = XDocument.Parse(nuspecText);
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in doc.Descendants().Where(e => e.Name.LocalName == "dependency"))
        {
            var depId = node.Attribute("id")?.Value ?? string.Empty;
            if (!XunitPackageRegex.IsMatch(depId)) continue;
            var rawVer = node.Attribute("version")?.Value ?? string.Empty;
            var declared = rawVer.Trim('[', ']', '(', ')', ' ').Split(',')[0].Trim();
            if (!StableVersionRegex.IsMatch(declared)) continue;
            var key = depId.ToLowerInvariant();
            if (pins.TryGetValue(key, out var existing) && CompareVersionKeys(ParseVersionKey(existing), ParseVersionKey(declared)) >= 0) continue;
            pins[key] = declared;
        }

        if (pins.Count == 0)
        {
            throw new InvalidOperationException($"'{packageId}' {anchorVersion} declares no stable xunit* dependency, so the xUnit ceiling cannot be anchored to it. Pass --xunit-anchor-package-id with a Codebelt xUnit package that does.");
        }

        var major = pins.Values.Select(v => ParseVersionKey(v).Major).Max();
        return new XunitAnchor(packageId, anchorVersion, major, nuspecUrl, pins);
    }

    private static List<VersionKey> SelectAnchoredCandidates(string packageId, List<VersionKey> candidates, XunitAnchor? anchor)
    {
        if (anchor is null || !XunitPackageRegex.IsMatch(packageId)) return candidates;
        var allowed = candidates.Where(c => c.Major <= anchor.Major).ToList();
        if (allowed.Count == 0)
        {
            throw new InvalidOperationException($"No stable '{packageId}' version at or below major {anchor.Major} exists. That ceiling comes from {anchor.PackageId} {anchor.Version}; raise the anchor package before raising the xUnit generation.");
        }

        var key = packageId.ToLowerInvariant();
        if (anchor.Pins.TryGetValue(key, out var pinned))
        {
            var exact = allowed.Where(c => string.Equals(c.Text, pinned, StringComparison.Ordinal)).ToList();
            if (exact.Count > 0)
            {
                return exact.Concat(allowed.Where(c => !string.Equals(c.Text, pinned, StringComparison.Ordinal))).ToList();
            }
        }
        return allowed;
    }

    private static string GetAnchorConstraint(string packageId, string version, XunitAnchor? anchor)
    {
        if (anchor is null || !XunitPackageRegex.IsMatch(packageId)) return "unanchored";
        var key = packageId.ToLowerInvariant();
        if (!anchor.Pins.TryGetValue(key, out var pinned))
        {
            return $"capped at major {anchor.Major} by {anchor.PackageId} {anchor.Version}";
        }
        if (string.Equals(pinned, version, StringComparison.Ordinal))
        {
            return $"matched 1:1 to the {pinned} dependency declared by {anchor.PackageId} {anchor.Version}";
        }
        return $"capped at major {anchor.Major} by {anchor.PackageId} {anchor.Version} which declares {pinned}";
    }

    private static async Task<string> GetStringAsync(HttpClient http, string url, TimeSpan timeout, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(timeout);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s requesting {url}.");
        }
    }

    private static string ComputeCacheKey(string role, IReadOnlyList<string> frameworks, IReadOnlyList<string> packages, int limit, string anchor, string source)
    {
        var seed = JsonSerializer.Serialize(new
        {
            role,
            targetFrameworks = frameworks.OrderBy(f => f, StringComparer.Ordinal).ToArray(),
            packageIds = packages.OrderBy(p => p, StringComparer.Ordinal).ToArray(),
            maximumCandidates = limit,
            xunitAnchor = anchor,
            source,
        });
        return Convert.ToHexString(SHA256.HashData(Utf8NoBom.GetBytes(seed))).ToLowerInvariant();
    }

    private static void WriteTrace(string? traceFile, string role, IReadOnlyList<string> frameworks, IReadOnlyList<string> packages, int limit, bool cacheHit, double durationSeconds, string anchor)
    {
        if (string.IsNullOrWhiteSpace(traceFile)) return;
        var dir = Path.GetDirectoryName(traceFile);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var line = JsonSerializer.Serialize(new
        {
            role,
            targetFrameworks = frameworks,
            packageIds = packages,
            maximumCandidates = limit,
            xunitAnchor = anchor,
            cacheHit,
            durationSeconds = Math.Round(durationSeconds, 3),
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
        }) + Environment.NewLine;
        File.AppendAllText(traceFile, line, Utf8NoBom);
    }

    private static VersionKey ParseVersionKey(string version)
    {
        var parts = version.Split('.');
        int Part(int i) => i < parts.Length ? int.Parse(parts[i], CultureInfo.InvariantCulture) : 0;
        return new VersionKey(Part(0), Part(1), Part(2), Part(3), version);
    }

    private static int CompareVersionKeys(VersionKey left, VersionKey right)
    {
        var c = left.Major.CompareTo(right.Major);
        if (c != 0) return c;
        c = left.Minor.CompareTo(right.Minor);
        if (c != 0) return c;
        c = left.Patch.CompareTo(right.Patch);
        if (c != 0) return c;
        return left.Revision.CompareTo(right.Revision);
    }

    private sealed record VersionKey(int Major, int Minor, int Patch, int Revision, string Text);
    private sealed record XunitAnchor(string PackageId, string Version, int Major, string Source, Dictionary<string, string> Pins);
    private sealed record PackageCandidateList(string PackageId, string Source, List<VersionKey> Candidates);
    private sealed record SelectedPackage(string PackageId, string Version, string Source);
    private sealed record SetResolution(bool Compatible, List<SelectedPackage> Packages, string? PackageId, int CandidateCount, string? Output);
}
