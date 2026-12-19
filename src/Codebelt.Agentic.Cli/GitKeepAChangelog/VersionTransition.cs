using System.Globalization;
using System.Text.Json.Serialization;

namespace Agentic.Changelog;

/// <summary>The <c>MAJOR.MINOR.PATCH</c> core of a release version, ordered numerically.</summary>
internal readonly record struct ReleaseCore(int Major, int Minor, int Patch) : IComparable<ReleaseCore>
{
    public int CompareTo(ReleaseCore other)
    {
        var comparison = Major.CompareTo(other.Major);
        if (comparison == 0)
        {
            comparison = Minor.CompareTo(other.Minor);
        }

        return comparison == 0 ? Patch.CompareTo(other.Patch) : comparison;
    }

    public static bool operator <(ReleaseCore left, ReleaseCore right) => left.CompareTo(right) < 0;
    public static bool operator <=(ReleaseCore left, ReleaseCore right) => left.CompareTo(right) <= 0;
    public static bool operator >(ReleaseCore left, ReleaseCore right) => left.CompareTo(right) > 0;
    public static bool operator >=(ReleaseCore left, ReleaseCore right) => left.CompareTo(right) >= 0;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
}

/// <summary>
/// The Semantic Versioning 2.0.0 reading of a release's version number: which number the release increments and which
/// kinds of change that increment permits. It says nothing about what the release actually changed; that is decided
/// from the release evidence and compared with <see cref="AllowedChanges"/>.
/// </summary>
internal sealed record VersionTransition(
    [property: JsonPropertyName("previous_version")] string? PreviousVersion,
    [property: JsonPropertyName("previous_source")] string? PreviousSource,
    [property: JsonPropertyName("target_version")] string TargetVersion,
    [property: JsonPropertyName("class")] string Class,
    [property: JsonPropertyName("initial_development")] bool InitialDevelopment,
    [property: JsonPropertyName("allowed_changes")] string[] AllowedChanges,
    [property: JsonPropertyName("problem")] string? Problem);

internal static class VersionTransitionRules
{
    public const string Breaking = "breaking";
    public const string Additions = "additions";
    public const string Fixes = "fixes";

    /// <summary>
    /// Classifies the step from <paramref name="previous"/>, the preceding stable release, to <paramref name="target"/>.
    /// A pre-release target is classified by its core, so <c>2.0.0-rc.1</c> after <c>1.4.0</c> is <c>major</c>.
    /// <paramref name="latest"/> is the highest stable release already in the history, used to detect a target that
    /// does not follow it.
    /// </summary>
    public static VersionTransition Classify(ReleaseCore? previous, string? previousSource, string targetVersion, ReleaseCore target, ReleaseCore? latest)
    {
        // SemVer 2.0.0 item 4: during initial development (0.y.z) anything may change at any time.
        var initialDevelopment = target.Major == 0;
        var problem = latest is { } highest && highest.CompareTo(target) > 0
            ? $"{targetVersion} does not follow {highest}, a stable release that is already in the history of HEAD."
            : null;
        if (previous is not { } from)
        {
            return new VersionTransition(null, null, targetVersion, "initial", initialDevelopment, [Breaking, Additions, Fixes], problem);
        }

        string transitionClass;
        if (target.Major != from.Major)
        {
            transitionClass = "major";
        }
        else if (target.Minor != from.Minor)
        {
            transitionClass = "minor";
        }
        else
        {
            transitionClass = "patch";
        }

        string[] allowed;
        if (initialDevelopment || transitionClass == "major")
        {
            allowed = [Breaking, Additions, Fixes];
        }
        else if (transitionClass == "minor")
        {
            allowed = [Additions, Fixes];
        }
        else
        {
            allowed = [Fixes];
        }

        if (problem is null && !initialDevelopment && transitionClass == "major" && (target.Minor != 0 || target.Patch != 0))
        {
            // Items 7 and 8 apply once the major version is above zero.
            problem = $"SemVer 2.0.0 resets minor and patch to 0 when the major version increments: {from} is followed by {target.Major}.0.0, not {target}.";
        }
        else if (problem is null && !initialDevelopment && transitionClass == "minor" && target.Patch != 0)
        {
            problem = $"SemVer 2.0.0 resets patch to 0 when the minor version increments: {from} is followed by {target.Major}.{target.Minor}.0, not {target}.";
        }

        return new VersionTransition(from.ToString(), previousSource, targetVersion, transitionClass, initialDevelopment, allowed, problem);
    }
}
