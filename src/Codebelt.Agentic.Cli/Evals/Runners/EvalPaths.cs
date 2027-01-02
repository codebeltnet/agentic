using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

internal sealed record PackageTreeIntegrity(string Path, int FileCount, string Sha256);

/// <summary>
/// Containment, hashing, LF UTF-8 file output, and canonical JSON fingerprinting helpers shared by eval
/// preparation and package-local runner/integrity tools.
/// </summary>
internal static partial class EvalPaths
{
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    public static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool IsSha256Hex(string? value) =>
        !string.IsNullOrEmpty(value) && Sha256Pattern().IsMatch(value);

    public static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string FileSha256Hex(string path) =>
        Sha256Hex(File.ReadAllBytes(path));

    public static string? TreeSha256Hex(string root, IReadOnlyCollection<string>? excludeSegments = null, string? excludeDirectory = null)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(root);
        var entries = new List<string>();
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            if (excludeDirectory is not null && relative.StartsWith(excludeDirectory + "/", StringComparison.OrdinalIgnoreCase)) continue;
            if (excludeSegments is { Count: > 0 }
                && relative.Split('/').Any(seg => excludeSegments.Contains(seg, StringComparer.OrdinalIgnoreCase)))
            {
                continue;
            }

            entries.Add($"{relative}:{FileSha256Hex(file)}");
        }

        var joined = string.Join("\n", entries.OrderBy(e => e, StringComparer.OrdinalIgnoreCase));
        return Sha256Hex(Utf8NoBom.GetBytes(joined));
    }

    public static PackageTreeIntegrity GetPackageTreeIntegrity(string root)
    {
        var fullRoot = Path.GetFullPath(root);
        if (!Directory.Exists(fullRoot))
        {
            throw new DirectoryNotFoundException($"Directory '{root}' does not exist.");
        }

        var entries = new List<string>();
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            entries.Add($"{relative}:{FileSha256Hex(file)}");
        }

        var joined = string.Join("\n", entries.OrderBy(e => e, StringComparer.OrdinalIgnoreCase));
        return new PackageTreeIntegrity(fullRoot, entries.Count, Sha256Hex(Utf8NoBom.GetBytes(joined)));
    }

    public static void AssertSafeRelativePath(string? relativePath, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException($"{fieldName} must be a non-empty relative path.");
        }

        if (Path.IsPathRooted(relativePath) || DrivePrefixPattern().IsMatch(relativePath)
            || relativePath.StartsWith('/') || relativePath.StartsWith('\\'))
        {
            throw new InvalidOperationException($"{fieldName} must be relative, not '{relativePath}'.");
        }

        var normalized = relativePath.Replace('\\', '/');
        foreach (var segment in normalized.Split('/'))
        {
            if (segment is "..")
            {
                throw new InvalidOperationException($"{fieldName} '{relativePath}' escapes its container.");
            }
        }
    }

    public static bool IsPathInside(string basePath, string candidatePath)
    {
        var baseFull = Path.GetFullPath(basePath).TrimEnd('\\', '/');
        var candidateFull = Path.GetFullPath(candidatePath).TrimEnd('\\', '/');
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(candidateFull, baseFull, comparison)
            || candidateFull.StartsWith(baseFull + Path.DirectorySeparatorChar, comparison);
    }

    public static string ResolveContainedPath(string basePath, string relativePath, string fieldName, string kind = "Any", bool requireExists = true)
    {
        AssertSafeRelativePath(relativePath, fieldName);
        var resolvedBase = ResolveRealPath(basePath);
        var candidate = Path.GetFullPath(Path.Combine(resolvedBase, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsPathInside(resolvedBase, candidate))
        {
            throw new InvalidOperationException($"{fieldName} resolves outside its container.");
        }

        var exists = kind switch
        {
            "File" => File.Exists(candidate),
            "Directory" => Directory.Exists(candidate),
            _ => Path.Exists(candidate),
        };
        if (requireExists && !exists)
        {
            throw new InvalidOperationException($"{fieldName} '{relativePath}' does not exist.");
        }

        // Every existing segment counts, not only the last: a linked parent directory would otherwise lead outside,
        // also for a path that does not exist yet and is about to be written.
        var resolvedCandidate = ResolveRealPath(candidate);
        if (!IsPathInside(resolvedBase, resolvedCandidate))
        {
            throw new InvalidOperationException($"{fieldName} resolves through a link outside its container.");
        }

        return resolvedCandidate;
    }

    /// <summary>
    /// Resolves <paramref name="path"/> to the path it really reaches: every existing segment that is a symbolic link
    /// or junction is replaced by its final target, and the segments that do not exist yet are appended unchanged.
    /// </summary>
    public static string ResolveRealPath(string path) => ResolveRealPath(Path.GetFullPath(path), depth: 0);

    /// <summary>
    /// Requires <paramref name="path"/> to lie inside <paramref name="container"/> both as written and where its links
    /// really lead, and returns its full path as written, so that paths derived from it stay relative to the container.
    /// </summary>
    public static string RequireInside(string container, string path, string message)
    {
        var full = Path.GetFullPath(path);
        return IsPathInside(container, full) && IsPathInside(ResolveRealPath(container), ResolveRealPath(full))
            ? full
            : throw new InvalidOperationException(message);
    }

    private static string ResolveRealPath(string full, int depth)
    {
        // The same bound as the usual ELOOP limit: a link cycle ends here instead of recursing forever.
        if (depth > 40)
        {
            throw new InvalidOperationException($"Too many levels of links while resolving '{full}'.");
        }

        var root = Path.GetPathRoot(full) ?? string.Empty;
        var segments = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var index = 0; index < segments.Length; index++)
        {
            var next = Path.Combine(current, segments[index]);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (!info.Exists)
            {
                return Path.Combine([current, .. segments[index..]]);
            }

            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                {
                    next = ResolveRealPath(Path.GetFullPath(target.FullName), depth + 1);
                }
            }

            current = next;
        }

        return current;
    }

    public static void WriteUtf8Lf(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        File.WriteAllText(path, normalized, Utf8NoBom);
    }

    public static void WriteJsonFile(string path, JsonNode node) =>
        WriteUtf8Lf(path, node.ToJsonString(PrettyJson) + "\n");

    public static int ReadInt(JsonNode? node, int fallback = 0)
    {
        if (node is not JsonValue value)
        {
            return fallback;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        // An integral number such as 2.0 is an integer; 1.5 is not, and is never rounded into one.
        if (value.TryGetValue<double>(out var d))
        {
            return double.IsInteger(d) && d >= int.MinValue && d <= int.MaxValue ? (int)d : fallback;
        }

        if (value.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    public static JsonNode ReadJsonNode(string path) =>
        JsonNode.Parse(File.ReadAllText(path, Utf8NoBom))
        ?? throw new InvalidDataException($"JSON file '{path}' parsed to null.");

    public static string JsonFingerprint(JsonNode? node)
    {
        var canonical = CanonicalizeNode(node);
        var json = canonical is null ? "null" : canonical.ToJsonString(CompactJson);
        return Sha256Hex(Utf8NoBom.GetBytes(json));
    }

    public static JsonObject WithoutProperty(JsonObject source, string propertyName)
    {
        var copy = new JsonObject();
        foreach (var (key, value) in source)
        {
            if (string.Equals(key, propertyName, StringComparison.Ordinal)) continue;
            copy[key] = value?.DeepClone();
        }

        return copy;
    }

    public static string FormatUtcTimestamp(DateTime utc) =>
        utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    public static bool IsBinaryFile(string path)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[8000];
        var read = stream.Read(buffer, 0, buffer.Length);
        for (var i = 0; i < read; i++)
        {
            if (buffer[i] == 0) return true;
        }

        return false;
    }

    public static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDirectory, file);
            var target = Path.Combine(destinationDirectory, relative);
            var targetDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);
            File.Copy(file, target, overwrite: true);
        }
    }

    public static void ClearReadOnlyAttributes(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReparsePoint) == 0 && (attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }
    }

    private static JsonNode? CanonicalizeNode(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var sorted = new JsonObject();
                foreach (var key in obj.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
                {
                    sorted[key] = CanonicalizeNode(obj[key]);
                }

                return sorted;
            case JsonArray arr:
                var copy = new JsonArray();
                foreach (var item in arr)
                {
                    copy.Add(CanonicalizeNode(item));
                }

                return copy;
            default:
                return node.DeepClone();
        }
    }

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^[A-Za-z]:", RegexOptions.CultureInvariant)]
    private static partial Regex DrivePrefixPattern();
}
