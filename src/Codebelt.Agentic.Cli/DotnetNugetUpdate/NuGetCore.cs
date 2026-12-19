using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Codebelt.Agentic.Cli.DotnetNugetUpdate;

/// <summary>A literal NuGet version split into its parts. Build metadata is dropped.</summary>
internal sealed record NuGetVersion(long Major, long Minor, long Patch, long[] Rest, string? Pre, string Raw)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex Literal = new(@"^\d+(\.\d+){0,3}(-[0-9A-Za-z\-.]+)?(\+[0-9A-Za-z\-.]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    public bool IsPrerelease => !string.IsNullOrEmpty(Pre);

    /// <summary>True for a plain version such as 1.2.3 or 1.0.0-rc.1; false for property expressions, floating versions and ranges.</summary>
    public static bool IsLiteral(string? version) => !string.IsNullOrWhiteSpace(version) && Literal.IsMatch(version.Trim());

    public static NuGetVersion Parse(string version)
    {
        if (!IsLiteral(version))
        {
            throw new FormatException($"Non-literal NuGet version expression: '{version}'. Property expressions, floating versions, and ranges cannot be compared as literals.");
        }

        var value = version.Trim().Split('+', 2)[0];
        string? pre = null;
        var core = value;
        if (value.Contains('-'))
        {
            var parts = value.Split('-', 2);
            (core, pre) = (parts[0], parts[1]);
        }

        var numbers = core.Split('.').Select(part => Regex.Match(part, @"^\d*", RegexOptions.None, RegexTimeout).Value).Select(digits => digits.Length == 0 ? 0 : long.Parse(digits, CultureInfo.InvariantCulture)).ToList();
        while (numbers.Count < 3) numbers.Add(0);
        return new NuGetVersion(numbers[0], numbers[1], numbers[2], [.. numbers.Skip(3)], pre, version);
    }

    public static int Compare(string a, string b)
    {
        var left = Parse(a);
        var right = Parse(b);
        long[] leftNumbers = [left.Major, left.Minor, left.Patch, .. left.Rest];
        long[] rightNumbers = [right.Major, right.Minor, right.Patch, .. right.Rest];
        for (var index = 0; index < Math.Max(leftNumbers.Length, rightNumbers.Length); index++)
        {
            var leftValue = index < leftNumbers.Length ? leftNumbers[index] : 0;
            var rightValue = index < rightNumbers.Length ? rightNumbers[index] : 0;
            if (leftValue != rightValue) return Math.Sign(leftValue - rightValue);
        }

        if (!left.IsPrerelease && !right.IsPrerelease) return 0;
        if (!left.IsPrerelease) return 1;
        if (!right.IsPrerelease) return -1;

        var leftPre = left.Pre!.Split('.');
        var rightPre = right.Pre!.Split('.');
        for (var index = 0; index < Math.Max(leftPre.Length, rightPre.Length); index++)
        {
            if (index >= leftPre.Length) return -1;
            if (index >= rightPre.Length) return 1;
            var leftIsNumber = int.TryParse(leftPre[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var leftNumber);
            var rightIsNumber = int.TryParse(rightPre[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rightNumber);
            if (leftIsNumber && rightIsNumber)
            {
                if (leftNumber != rightNumber) return Math.Sign(leftNumber - (long)rightNumber);
            }
            else if (leftIsNumber)
            {
                return -1;
            }
            else if (rightIsNumber)
            {
                return 1;
            }
            else
            {
                var compare = string.CompareOrdinal(leftPre[index], rightPre[index]);
                if (compare != 0) return Math.Sign(compare);
            }
        }

        return 0;
    }

    /// <summary>Sorts oldest first. Versions that are not literal are left out.</summary>
    public static List<string> Sort(IEnumerable<string> versions)
    {
        var list = versions.Where(IsLiteral).ToList();
        list.Sort(Compare);
        return list;
    }

    /// <summary>none, major, minor, patch, revision or prerelease: the size of the step from one version to a newer one.</summary>
    public static string Bump(string from, string to)
    {
        if (Compare(from, to) >= 0) return "none";
        var a = Parse(from);
        var b = Parse(to);
        if (a.Major != b.Major) return "major";
        if (a.Minor != b.Minor) return "minor";
        if (a.Patch != b.Patch) return "patch";
        for (var index = 0; index < Math.Max(a.Rest.Length, b.Rest.Length); index++)
        {
            if ((index < a.Rest.Length ? a.Rest[index] : 0) != (index < b.Rest.Length ? b.Rest[index] : 0)) return "revision";
        }
        return "prerelease";
    }

    /// <summary>The modern .NET bands (net5 and later) named in an MSBuild condition, such as 9 and 10.</summary>
    public static List<int> TfmBands(string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition)) return [];
        return [.. Regex.Matches(condition, @"net(\d+)(?:\.\d+)?[^'""]*['""]", RegexOptions.None, TimeSpan.FromSeconds(2)).Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).Where(band => band >= 5).Distinct().Order()];
    }
}

/// <summary>Reads and writes text files while keeping their encoding and line endings.</summary>
internal static class TextFiles
{
    static TextFiles() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static Encoding Detect(string path)
    {
        if (!File.Exists(path)) return new UTF8Encoding(false);
        var bytes = File.ReadAllBytes(path);
        if (bytes is [0x00, 0x00, 0xFE, 0xFF, ..]) return new UTF32Encoding(true, true);
        if (bytes is [0xFF, 0xFE, 0x00, 0x00, ..]) return new UTF32Encoding(false, true);
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) return new UTF8Encoding(true);
        if (bytes is [0xFF, 0xFE, ..]) return new UnicodeEncoding(false, true);
        if (bytes is [0xFE, 0xFF, ..]) return new UnicodeEncoding(true, true);

        // UTF-16 without a byte order mark shows as many zero bytes on one side.
        int evenNulls = 0, oddNulls = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != 0) continue;
            if (index % 2 == 0) evenNulls++;
            else oddNulls++;
        }
        if (evenNulls + oddNulls > 0 && bytes.Length >= 2)
        {
            var threshold = Math.Max(4, bytes.Length / 20);
            if (oddNulls > evenNulls && oddNulls >= threshold) return new UnicodeEncoding(false, false);
            if (evenNulls > oddNulls && evenNulls >= threshold) return new UnicodeEncoding(true, false);
        }

        try
        {
            _ = new UTF8Encoding(false, true).GetString(bytes);
            return new UTF8Encoding(false);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1252);
        }
    }

    public static string Read(string path) => File.ReadAllText(path, Detect(path));

    /// <summary>CRLF, LF, mixed or none.</summary>
    public static string LineEndingStyle(string path)
    {
        if (!File.Exists(path)) return "none";
        var text = Read(path);
        var crlf = Regex.Count(text, "\r\n");
        var lf = Regex.Count(text, "(?<!\r)\n");
        var cr = Regex.Count(text, "\r(?!\n)");
        if (crlf + lf + cr == 0) return "none";
        if (crlf > 0 && lf == 0 && cr == 0) return "CRLF";
        if (lf > 0 && crlf == 0 && cr == 0) return "LF";
        return "mixed";
    }

    /// <summary>
    /// Writes <paramref name="text"/> (any line endings) with the file's existing encoding and line endings. A file with
    /// mixed endings keeps each line's own ending when the line count is unchanged. The write is atomic.
    /// </summary>
    public static void WritePreservingLineEndings(string path, string text)
    {
        var existing = LineEndingStyle(path);
        var encoding = Detect(path);
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        string final;
        if (existing == "CRLF")
        {
            final = normalized.Replace("\n", "\r\n");
        }
        else if (existing == "mixed")
        {
            var original = File.ReadAllText(path, encoding);
            var endings = Regex.Matches(original, "\r\n|\n|\r").Select(match => match.Value).ToList();
            var originalLines = Regex.Split(original, "\r\n|\n|\r");
            var newLines = normalized.Split('\n');
            if (originalLines.Length == newLines.Length && endings.Count == originalLines.Length - 1)
            {
                var builder = new StringBuilder();
                for (var index = 0; index < newLines.Length; index++)
                {
                    builder.Append(newLines[index]);
                    if (index < endings.Count) builder.Append(endings[index]);
                }
                final = builder.ToString();
            }
            else
            {
                final = normalized;
            }
        }
        else
        {
            final = normalized;
        }

        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temporary = full + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temporary, final, encoding);
        File.Move(temporary, full, overwrite: true);
    }
}

/// <summary>Reading MSBuild XML the way the former PowerShell scripts did: whitespace dropped, comments kept, no DTDs.</summary>
internal static class MsBuildXml
{
    public static readonly string[] PackageElements = ["PackageVersion", "PackageReference", "GlobalPackageReference"];

    public static XmlDocument Load(string path) => Parse(TextFiles.Read(path));

    public static XmlDocument Parse(string text)
    {
        var settings = new XmlReaderSettings { IgnoreWhitespace = true, IgnoreComments = false, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(text), settings);
        var document = new XmlDocument { XmlResolver = null };
        document.Load(reader);
        return document;
    }

    public static IEnumerable<XmlElement> Select(XmlNode node, string xpath) => node.SelectNodes(xpath)?.OfType<XmlElement>() ?? [];

    public static IEnumerable<XmlElement> ChildElements(XmlNode node) => node.ChildNodes.OfType<XmlElement>();

    /// <summary>The attribute's value when the attribute exists (even if empty), otherwise null.</summary>
    public static string? Attribute(XmlNode? node, string name) => node?.Attributes?[name]?.Value;

    /// <summary>A non-empty Condition on the element wins; otherwise the item group's.</summary>
    public static string? Condition(XmlNode node, string? groupCondition) => Attribute(node, "Condition") is { Length: > 0 } own ? own : groupCondition;

    public static string? Version(XmlNode node) =>
        Attribute(node, "Version") ?? Attribute(node, "VersionOverride") ?? node.SelectSingleNode("./Version")?.InnerText ?? node.SelectSingleNode("./VersionOverride")?.InnerText;

    /// <summary>
    /// The comment that documents a declaration: the comment right above it, or a trailing comment after the last
    /// declaration of its group. A comment between two declarations belongs to the one that follows it.
    /// </summary>
    public static string? AdjacentComment(XmlNode node)
    {
        var before = Skip(node.PreviousSibling, backwards: true);
        if (before is XmlComment above) return above.Value?.Trim();

        var after = Skip(node.NextSibling, backwards: false);
        if (after is XmlComment below)
        {
            var next = Skip(below.NextSibling, backwards: false);
            if (next is null) return below.Value?.Trim();
            if (next is XmlElement element && PackageElements.Contains(element.Name, StringComparer.OrdinalIgnoreCase)) return null;
            return below.Value?.Trim();
        }
        return null;

        static XmlNode? Skip(XmlNode? cursor, bool backwards)
        {
            while (cursor is not null && (cursor.NodeType == XmlNodeType.Whitespace || (cursor.NodeType == XmlNodeType.Text && string.IsNullOrWhiteSpace(cursor.Value))))
            {
                cursor = backwards ? cursor.PreviousSibling : cursor.NextSibling;
            }
            return cursor;
        }
    }
}

/// <summary>A package declaration found in a central or project file.</summary>
internal sealed class Declaration
{
    public required string Id { get; init; }
    public string? Current { get; set; }
    public required string Element { get; init; }
    public string? Condition { get; init; }
    public string? Note { get; init; }
    public required string SourceFile { get; init; }
}

/// <summary>Finding the files and declarations a repository holds.</summary>
internal static class Repository
{
    private static readonly char[] DirectorySeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    /// <summary>The absolute path of an existing repository folder, without a trailing separator.</summary>
    public static string ResolveRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Cannot find path '{path}' because it does not exist.");
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? full : trimmed;
    }

    /// <summary>
    /// Files under <paramref name="root"/> matching <paramref name="pattern"/>, sorted by path. Hidden and system entries,
    /// symbolic links, and anything inside a bin or obj folder are skipped.
    /// </summary>
    public static List<string> Files(string root, string pattern)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        return [.. Directory.EnumerateFiles(root, pattern, options)
            .Where(file => !Path.GetRelativePath(root, file).Split(DirectorySeparators)[..^1]
                .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)))
            .Order(StringComparer.InvariantCultureIgnoreCase)];
    }

    /// <summary>Central management is on unless the root Directory.Packages.props sets ManagePackageVersionsCentrally to false.</summary>
    public static bool CentralManagementEnabled(string root)
    {
        var path = Path.Combine(root, "Directory.Packages.props");
        return File.Exists(path) && EnablesCentralManagement(path);
    }

    /// <summary>A Directory.Packages.props turns central management on unless it sets ManagePackageVersionsCentrally to false.</summary>
    public static bool EnablesCentralManagement(string path)
    {
        try
        {
            foreach (var group in MsBuildXml.Select(MsBuildXml.Load(path), "/Project/PropertyGroup"))
            {
                foreach (var node in MsBuildXml.ChildElements(group))
                {
                    if (node.Name.Equals("ManagePackageVersionsCentrally", StringComparison.OrdinalIgnoreCase)) return !node.InnerText.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch (XmlException)
        {
            // Malformed Directory.Packages.props cannot be parsed; fall back to treating central management as enabled because the file exists.
        }
        return true;
    }

    /// <summary>PackageVersion items of every Directory.Packages.props, with or without a version.</summary>
    public static List<Declaration> CentralDeclarations(string root, string? package = null) =>
        [.. Files(root, "Directory.Packages.props").SelectMany(file => Declarations(root, file, ["PackageVersion"], requireVersion: false, package))];

    /// <summary>PackageReference and GlobalPackageReference items with an explicit version in every .csproj.</summary>
    public static List<Declaration> ProjectDeclarations(string root, string? package = null) =>
        [.. Files(root, "*.csproj").SelectMany(file => Declarations(root, file, ["PackageReference", "GlobalPackageReference"], requireVersion: true, package))];

    private static IEnumerable<Declaration> Declarations(string root, string file, string[] elements, bool requireVersion, string? package)
    {
        var relative = Path.GetRelativePath(root, file);
        foreach (var group in MsBuildXml.Select(MsBuildXml.Load(file), "/Project/ItemGroup"))
        {
            var groupCondition = MsBuildXml.Attribute(group, "Condition");
            foreach (var node in MsBuildXml.ChildElements(group))
            {
                if (!elements.Contains(node.Name, StringComparer.OrdinalIgnoreCase)) continue;
                var id = MsBuildXml.Attribute(node, "Include");
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (!string.IsNullOrEmpty(package) && !id.Equals(package, StringComparison.OrdinalIgnoreCase)) continue;
                var version = MsBuildXml.Version(node);
                if (requireVersion && string.IsNullOrWhiteSpace(version)) continue;
                yield return new Declaration
                {
                    Id = id,
                    Current = version,
                    Element = node.Name,
                    Condition = MsBuildXml.Condition(node, groupCondition),
                    Note = MsBuildXml.AdjacentComment(node),
                    SourceFile = relative,
                };
            }
        }
    }
}

/// <summary>The versions one feed, or several merged, list for a package.</summary>
internal sealed record FeedResult(string Id, bool Found, string Source, string? Url, string? Error, List<string> Versions);

/// <summary>
/// Reads package version lists from NuGet feeds (HTTP flat containers, HTTP service indexes, or local folders). Each
/// distinct package is read once per feed, with at most <c>limit</c> reads at once, and results come back in the order
/// the packages were first asked for, whatever order the reads finish in.
/// </summary>
internal sealed class PackageFeeds(int limit, TimeSpan timeout, Action<int, int, int, int>? progress = null)
{
    public const string DefaultSource = "https://api.nuget.org/v3-flatcontainer";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly HttpClient Http = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "dotnet-nuget-update" } },
    };

    private sealed record Feed(string Key, string Source, string LookupSource, string NormalizedBase, string EffectiveSource, bool IsHttp, string? Error);

    public async Task<List<FeedResult>> ReadAsync(IEnumerable<string> ids, IEnumerable<string> sources, CancellationToken token)
    {
        var orderedIds = ids.Select(id => id?.Trim()).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (orderedIds.Count == 0) return [];
        var entries = sources.Where(source => !string.IsNullOrWhiteSpace(source)).SelectMany(source => source.Split(';')).Select(part => part.Trim())
            .Where(part => part.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (entries.Count == 0) entries.Add(DefaultSource);

        // Resolve each service index once, before the per-package reads.
        var feeds = new List<Feed>();
        foreach (var entry in entries)
        {
            var isHttp = Regex.IsMatch(entry, "^https?://", RegexOptions.IgnoreCase, RegexTimeout);
            var lookup = entry;
            var effective = entry;
            string? error = null;
            if (isHttp && Regex.IsMatch(entry, @"index\.json\s*$", RegexOptions.IgnoreCase, RegexTimeout))
            {
                try
                {
                    lookup = (await FlatContainerAsync(entry, token)).Trim();
                    effective = $"{entry} (flat-container {lookup})";
                }
                catch (Exception exception) when (IsReadFailure(exception, token))
                {
                    error = $"service-index lookup failed for '{entry}': {Message(exception)}";
                }
            }
            var normalized = isHttp ? lookup.TrimEnd('/') : lookup.TrimEnd('\\', '/');
            var key = normalized.ToLowerInvariant();
            if (feeds.All(feed => feed.Key != key)) feeds.Add(new Feed(key, entry, lookup, normalized, effective, isHttp, error));
        }

        var results = new Dictionary<string, FeedResult>(StringComparer.Ordinal);
        var pending = new List<(string RequestKey, string Id, Feed Feed, string Location)>();
        foreach (var id in orderedIds)
        {
            foreach (var feed in feeds)
            {
                var packageId = id.ToLowerInvariant();
                var location = feed.IsHttp ? $"{feed.NormalizedBase}/{packageId}/index.json" : Path.Combine(feed.NormalizedBase, packageId, "index.json");
                var requestKey = $"{packageId}|{feed.Key}";
                if (feed.Error is not null) results[requestKey] = new FeedResult(id, false, feed.Source, location, feed.Error, []);
                else pending.Add((requestKey, id, feed, location));
            }
        }

        using var slots = new SemaphoreSlim(limit, limit);
        int completed = 0, failed = 0, active = 0;
        progress?.Invoke(pending.Count, 0, 0, 0);
        var reads = pending.Select(async request =>
        {
            await slots.WaitAsync(token);
            progress?.Invoke(pending.Count, Volatile.Read(ref completed), Volatile.Read(ref failed), Interlocked.Increment(ref active));
            try
            {
                var versions = await ReadVersionsAsync(request.Location, request.Feed.IsHttp, token);
                return (request.RequestKey, Result: new FeedResult(request.Id, true, request.Feed.EffectiveSource, request.Location, null, NuGetVersion.Sort(versions)));
            }
            catch (Exception exception) when (IsReadFailure(exception, token))
            {
                Interlocked.Increment(ref failed);
                return (request.RequestKey, Result: new FeedResult(request.Id, false, request.Feed.EffectiveSource, request.Location, Message(exception), []));
            }
            finally
            {
                var stillActive = Interlocked.Decrement(ref active);
                slots.Release();
                progress?.Invoke(pending.Count, Interlocked.Increment(ref completed), Volatile.Read(ref failed), stillActive);
            }
        }).ToList();
        foreach (var (requestKey, result) in await Task.WhenAll(reads)) results[requestKey] = result;

        // Merge in source order so the outcome does not depend on which read finished first.
        var merged = new List<FeedResult>();
        foreach (var id in orderedIds)
        {
            var versions = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var errors = new List<string>();
            var used = new List<string>();
            string? lastUrl = null;
            foreach (var feed in feeds)
            {
                var result = results[$"{id.ToLowerInvariant()}|{feed.Key}"];
                lastUrl = result.Url;
                if (result.Found)
                {
                    used.Add(result.Source);
                    versions.AddRange(result.Versions.Where(seen.Add));
                }
                else
                {
                    errors.Add($"{feed.Source} : {result.Error}");
                }
            }
            merged.Add(used.Count > 0
                ? new FeedResult(id, true, string.Join("; ", used), lastUrl, null, NuGetVersion.Sort(versions))
                : new FeedResult(id, false, string.Join("; ", entries), lastUrl, string.Join(" | ", errors), []));
        }
        return merged;
    }

    private async Task<string> FlatContainerAsync(string serviceIndex, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await GetAsync(serviceIndex.Trim(), token));
        var resources = document.RootElement.TryGetProperty("resources", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        static string? Type(JsonElement resource) => resource.TryGetProperty("@type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;
        var flat = resources.Where(resource => string.Equals(Type(resource), "PackageBaseAddress/3.0.0", StringComparison.OrdinalIgnoreCase)).ToList();
        if (flat.Count == 0) flat = [.. resources.Where(resource => Type(resource)?.StartsWith("PackageBaseAddress", StringComparison.OrdinalIgnoreCase) == true)];
        if (flat.Count == 0) throw new InvalidDataException($"Service index '{serviceIndex.Trim()}' does not expose a PackageBaseAddress resource.");
        return flat[0].TryGetProperty("@id", out var id) ? id.ToString() : string.Empty;
    }

    private async Task<List<string>> ReadVersionsAsync(string location, bool isHttp, CancellationToken token)
    {
        string text;
        if (isHttp)
        {
            text = await GetAsync(location, token);
        }
        else
        {
            if (!File.Exists(location)) throw new FileNotFoundException($"Cannot find path '{location}' because it does not exist.");
            text = await File.ReadAllTextAsync(location, token);
        }
        using var document = JsonDocument.Parse(text);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("versions", out var versions) && versions.ValueKind == JsonValueKind.Array
            ? [.. versions.EnumerateArray().Where(version => version.ValueKind == JsonValueKind.String).Select(version => version.GetString()!)]
            : [];
    }

    private async Task<string> GetAsync(string url, CancellationToken token)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"The request was canceled due to the configured HttpClient.Timeout of {timeout.TotalSeconds:0} seconds elapsing.");
        }
    }

    private static bool IsReadFailure(Exception exception, CancellationToken token) => !token.IsCancellationRequested
        && exception is HttpRequestException or TimeoutException or IOException or JsonException or InvalidDataException or UnauthorizedAccessException or UriFormatException or InvalidOperationException or NotSupportedException;

    private static string Message(Exception exception) => exception is HttpRequestException { InnerException: { } inner } && exception.Message.Length == 0 ? inner.Message : exception.Message;
}
