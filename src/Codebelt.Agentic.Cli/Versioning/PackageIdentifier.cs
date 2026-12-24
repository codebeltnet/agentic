using System.Text.RegularExpressions;

namespace Agentic.Tooling.Versioning;

/// <summary>
/// The package id grammar that NuGet itself enforces. An id read from a repository, a digest page or a command line reaches
/// project files, feed URLs and file names, so anything else, such as a path, a list or an MSBuild expression, is no id.
/// </summary>
internal static partial class PackageIdentifier
{
    private const int MaximumLength = 100;

    public static bool IsValid(string? id) => id is { Length: > 0 and <= MaximumLength } && Grammar().IsMatch(id);

    [GeneratedRegex(@"^\w+(?:[.-]\w+)*\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Grammar();
}
