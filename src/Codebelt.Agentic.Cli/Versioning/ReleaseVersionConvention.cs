using System.Globalization;
using System.Text.RegularExpressions;

namespace Agentic.Tooling.Versioning;

/// <summary>
/// Shared Codebelt Semantic Versioning 2.0.0 parsing for release versions, version-prefixed branches
/// (such as <c>v0.15.0/dnx</c>) and <c>v</c>-prefixed release tags (such as <c>v0.15.0</c>).
/// </summary>
internal static partial class ReleaseVersionConvention
{
    public const string SemanticVersionPattern = @"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?";

    /// <summary>
    /// Validates and normalizes <paramref name="raw"/> to a canonical <c>MAJOR.MINOR.PATCH[-prerelease]</c> string.
    /// Rejects leading zeros in numeric core and pre-release identifiers per SemVer 2.0.0.
    /// </summary>
    public static bool TryParseVersion(string? raw, out string version, bool allowBuildMetadata = false, bool requireVPrefix = false)
    {
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        var hasVPrefix = trimmed.StartsWith('v');
        if (requireVPrefix && !hasVPrefix)
        {
            return false;
        }

        var candidate = hasVPrefix ? trimmed[1..] : trimmed;
        var plus = candidate.IndexOf('+');
        if (plus >= 0)
        {
            if (!allowBuildMetadata || plus == candidate.Length - 1 || !BuildMetadataRegex().IsMatch(candidate[(plus + 1)..]))
            {
                return false;
            }

            candidate = candidate[..plus];
        }

        if (!IsStrictSemanticVersion(candidate))
        {
            return false;
        }

        version = candidate;
        return true;
    }

    /// <summary>
    /// Extracts the intended semantic version from a Git branch ref (<c>refs/heads/v0.15.0/dnx</c>,
    /// <c>refs/remotes/origin/v0.15.0/dnx</c>) or bare branch name (<c>v0.15.0/dnx</c>, as in <c>GITHUB_HEAD_REF</c>).
    /// Synthetic refs such as <c>refs/pull/123/merge</c> and non-versioned branches such as <c>main</c> return <see langword="false"/>.
    /// </summary>
    public static bool TryParseBranchVersion(string? branchOrRef, out string version, bool requireVPrefix = false)
    {
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(branchOrRef))
        {
            return false;
        }

        var trimmed = branchOrRef.Trim();
        string branch;
        if (trimmed.StartsWith("refs/heads/", StringComparison.Ordinal))
        {
            branch = trimmed["refs/heads/".Length..];
        }
        else if (trimmed.StartsWith("refs/remotes/", StringComparison.Ordinal))
        {
            var rest = trimmed["refs/remotes/".Length..];
            var slash = rest.IndexOf('/');
            if (slash <= 0 || slash == rest.Length - 1)
            {
                return false;
            }

            branch = rest[(slash + 1)..];
        }
        else if (trimmed.StartsWith("refs/", StringComparison.Ordinal))
        {
            // Synthetic refs such as refs/pull/<n>/merge or refs/tags/... are not branches.
            return false;
        }
        else
        {
            branch = trimmed;
        }

        var separator = branch.IndexOf('/');
        var prefix = separator >= 0 ? branch[..separator] : branch;
        return TryParseVersion(prefix, out version, allowBuildMetadata: false, requireVPrefix: requireVPrefix);
    }

    /// <summary>
    /// Extracts the semantic version from a Git tag name or ref (<c>v0.15.0</c> or <c>refs/tags/v0.15.0</c>).
    /// </summary>
    public static bool TryParseTagVersion(string? tagOrRef, out string version, bool requireVPrefix = true)
    {
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(tagOrRef))
        {
            return false;
        }

        var trimmed = tagOrRef.Trim();
        var tag = trimmed.StartsWith("refs/tags/", StringComparison.Ordinal)
            ? trimmed["refs/tags/".Length..]
            : trimmed;
        return TryParseVersion(tag, out version, allowBuildMetadata: false, requireVPrefix: requireVPrefix);
    }

    private static bool IsStrictSemanticVersion(string value)
    {
        var dash = value.IndexOf('-');
        var core = dash >= 0 ? value[..dash] : value;
        var pre = dash >= 0 ? value[(dash + 1)..] : null;
        var coreParts = core.Split('.');
        if (coreParts.Length != 3
            || !IsCoreComponent(coreParts[0])
            || !IsCoreComponent(coreParts[1])
            || !IsCoreComponent(coreParts[2]))
        {
            return false;
        }

        if (pre is null)
        {
            return true;
        }

        if (pre.Length == 0)
        {
            return false;
        }

        foreach (var part in pre.Split('.'))
        {
            if (part.Length == 0 || !IdentifierRegex().IsMatch(part))
            {
                return false;
            }

            if (IsAllDigits(part) && part.Length > 1 && part[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCoreComponent(string text) =>
        text.Length > 0
        && (text.Length == 1 || text[0] != '0')
        && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static bool IsAllDigits(string text)
    {
        foreach (var ch in text)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return text.Length > 0;
    }

    [GeneratedRegex(@"^[0-9A-Za-z-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierRegex();

    [GeneratedRegex(@"^[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex BuildMetadataRegex();
}
