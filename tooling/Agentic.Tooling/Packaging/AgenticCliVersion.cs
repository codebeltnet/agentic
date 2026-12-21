using System.Text;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Versioning;

namespace Agentic.Tooling.Packaging;

/// <summary>How the intended <c>Codebelt.Agentic.Cli</c> version was established.</summary>
internal enum VersionAuthoritySource
{
    Explicit,
    FeatureBranch,
    PullRequestHeadBranch,
    ReleaseTag,
}

/// <summary>An authoritative <c>Codebelt.Agentic.Cli</c> version and the Git or explicit source that established it.</summary>
internal sealed record ResolvedVersion(string Version, VersionAuthoritySource Source, string Detail);

/// <summary>
/// Resolves the authoritative intended version of <c>Codebelt.Agentic.Cli</c> from explicit input, the Codebelt
/// version-prefixed feature branch convention (<c>v&lt;version&gt;/&lt;topic&gt;</c>), the pull request head branch
/// (<c>GITHUB_HEAD_REF</c>), or an exact <c>v&lt;version&gt;</c> release tag on <c>HEAD</c> (matching MinVer).
/// Never guesses the next version from the latest tag and never derives the version by scanning skill files.
/// </summary>
internal static class AgenticCliVersion
{
    public const string PackageId = "Codebelt.Agentic.Cli";

    public const string Project = "src/Codebelt.Agentic.Cli/Codebelt.Agentic.Cli.csproj";

    /// <summary>The documented versionless invocation prefix: <c>dnx Codebelt.Agentic.Cli --yes --</c>.</summary>
    public const string CommandPrefix = $"dnx {PackageId} --yes --";

    /// <summary>
    /// The SDK launcher for Bash, Git Bash included: it runs the <c>dnx</c> command of the newest installed SDK, the last
    /// one <c>dotnet --list-sdks</c> lists, in the same call, whatever a <c>global.json</c> pins.
    /// </summary>
    public const string BashLauncher = """dotnet exec "$(dotnet --list-sdks | sed -nE '$s/^([^ ]+) \[(.*)\][[:space:]]*$/\2\/\1/p')/dotnet.dll" dnx""";

    /// <summary>The PowerShell form of <see cref="BashLauncher"/>.</summary>
    public const string PowerShellLauncher = """dotnet exec "$(@(dotnet --list-sdks)[-1] -replace '^(\S+) \[(.+)\]$','$2/$1')/dotnet.dll" dnx""";

    /// <summary>
    /// Shared launcher contract stamped into independently installed skills as <see cref="LauncherReferencePath"/>. The
    /// Windows <c>dnx.cmd</c> shim can lose the tool's exit code and cut an argument at its first line break, and a missing
    /// <c>dnx</c> costs a failed call and a discovery turn, so the SDK launcher replaces <c>dnx</c> in the first real call instead.
    /// </summary>
    public const string LauncherGuidance = $"""Replace the leading `dnx` of each CLI command this skill documents with the SDK launcher, which finds the newest SDK inside that same call: Bash `{BashLauncher}` or PowerShell `{PowerShellLauncher}`. Keep native `dnx` only where it already succeeded in this shell, outside Windows. Keep the working directory and arguments, and never retry a failed call unchanged.""";

    /// <summary>The skill-relative reference that carries <see cref="LauncherGuidance"/> in every skill that runs the CLI tool.</summary>
    public const string LauncherReferencePath = "references/sdk-launcher.md";

    /// <summary>The exact content of <see cref="LauncherReferencePath"/>, stamped by <c>agentic-tooling stamp-launcher-guidance</c>.</summary>
    public const string LauncherReference = $"# SDK launcher\n\n{LauncherGuidance}\n";

    /// <summary>The one line in <c>SKILL.md</c> that sends the agent to <see cref="LauncherReferencePath"/> before its first CLI call.</summary>
    public const string LauncherPointer = $"Before running any `dnx` command in this skill, read [{LauncherReferencePath}]({LauncherReferencePath}) and apply it.";

    /// <summary>Skill documents (Markdown, JSON and C# under <c>skills/</c>) that may invoke the CLI tool.</summary>
    public static bool IsSkillDocument(string relativePath) =>
        relativePath.StartsWith("skills/", StringComparison.Ordinal) &&
        (relativePath.EndsWith(".md", StringComparison.Ordinal) || relativePath.EndsWith(".json", StringComparison.Ordinal) || relativePath.EndsWith(".cs", StringComparison.Ordinal));

    /// <summary>Whether <paramref name="content"/> invokes or names <c>Codebelt.Agentic.Cli</c>.</summary>
    public static bool UsesAgenticCli(string content) =>
        content.Contains(PackageId, StringComparison.Ordinal);

    /// <summary>
    /// Resolves the authoritative version from explicit inputs and Git metadata without invoking external processes.
    /// Throws <see cref="ArgumentException"/> when <paramref name="explicitVersion"/> is supplied but not a valid SemVer.
    /// </summary>
    public static bool TryResolveFromContext(
        string? explicitVersion,
        string? symbolicHead,
        string? pullRequestHeadRef,
        IReadOnlyList<string> headTags,
        string? refType,
        string? refName,
        out ResolvedVersion? resolved,
        out string reason)
    {
        if (!string.IsNullOrWhiteSpace(explicitVersion))
        {
            if (!ReleaseVersionConvention.TryParseVersion(explicitVersion, out var parsed) || IsPrerelease(parsed))
            {
                throw new ArgumentException($"Invalid version '{explicitVersion.Trim()}'. Expected a stable semantic version (MAJOR.MINOR.PATCH, such as 0.15.0) because versionless dnx excludes prerelease packages.");
            }

            resolved = new ResolvedVersion(parsed, VersionAuthoritySource.Explicit, $"explicit version '{explicitVersion.Trim()}'");
            reason = string.Empty;
            return true;
        }

        var trimmedHead = string.IsNullOrWhiteSpace(symbolicHead) ? null : symbolicHead.Trim();
        if (trimmedHead is not null && ReleaseVersionConvention.TryParseBranchVersion(trimmedHead, out var branchVersion, requireVPrefix: true))
        {
            if (IsPrerelease(branchVersion))
            {
                resolved = null;
                reason = $"branch '{ShortBranch(trimmedHead)}' specifies prerelease version '{branchVersion}', which versionless dnx excludes; use a stable vMAJOR.MINOR.PATCH/<topic> branch or pass --version <MAJOR.MINOR.PATCH>";
                return false;
            }

            resolved = new ResolvedVersion(branchVersion, VersionAuthoritySource.FeatureBranch, $"branch '{ShortBranch(trimmedHead)}'");
            reason = string.Empty;
            return true;
        }

        var trimmedPrHead = string.IsNullOrWhiteSpace(pullRequestHeadRef) ? null : pullRequestHeadRef.Trim();
        if (trimmedPrHead is not null)
        {
            if (ReleaseVersionConvention.TryParseBranchVersion(trimmedPrHead, out var prVersion, requireVPrefix: true))
            {
                if (IsPrerelease(prVersion))
                {
                    resolved = null;
                    reason = $"PR head branch '{trimmedPrHead}' specifies prerelease version '{prVersion}', which versionless dnx excludes; use a stable vMAJOR.MINOR.PATCH/<topic> branch or pass --version <MAJOR.MINOR.PATCH>";
                    return false;
                }

                resolved = new ResolvedVersion(prVersion, VersionAuthoritySource.PullRequestHeadBranch, $"PR head branch '{trimmedPrHead}'");
                reason = string.Empty;
                return true;
            }

            resolved = null;
            reason = $"PR head branch '{trimmedPrHead}' does not follow the v<version>/<topic> convention";
            return false;
        }

        var matchingTags = new List<(string Tag, string Version)>();
        foreach (var tag in headTags)
        {
            if (ReleaseVersionConvention.TryParseTagVersion(tag, out var tagVersion, requireVPrefix: true) && !IsPrerelease(tagVersion))
            {
                matchingTags.Add((tag.Trim(), tagVersion));
            }
        }

        if (string.Equals(refType?.Trim(), "tag", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(refName))
        {
            var expectedTag = refName.Trim();
            var matched = matchingTags.FirstOrDefault(entry => string.Equals(entry.Tag, expectedTag, StringComparison.Ordinal));
            if (matched.Tag is not null)
            {
                resolved = new ResolvedVersion(matched.Version, VersionAuthoritySource.ReleaseTag, $"release tag '{matched.Tag}'");
                reason = string.Empty;
                return true;
            }

            resolved = null;
            reason = $"release ref tag '{expectedTag}' is not an exact stable v<version> tag pointing to HEAD";
            return false;
        }

        var distinctTagVersions = matchingTags
            .GroupBy(entry => entry.Version, StringComparer.Ordinal)
            .ToArray();
        if (distinctTagVersions.Length == 1)
        {
            var tag = distinctTagVersions[0].First();
            resolved = new ResolvedVersion(tag.Version, VersionAuthoritySource.ReleaseTag, $"release tag '{tag.Tag}'");
            reason = string.Empty;
            return true;
        }

        if (distinctTagVersions.Length > 1)
        {
            resolved = null;
            reason = $"HEAD carries multiple release tags ({string.Join(", ", matchingTags.Select(entry => entry.Tag).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))})";
            return false;
        }

        resolved = null;
        reason = trimmedHead is not null
            ? $"checked-out branch '{ShortBranch(trimmedHead)}' has no v<version> prefix and HEAD has no exact v<version> release tag"
            : "detached HEAD has no exact v<version> release tag and GITHUB_HEAD_REF is not set";
        return false;
    }

    public static async Task<(ResolvedVersion? Resolved, string Reason)> TryResolveAsync(
        string repositoryRoot,
        string? explicitVersion = null,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(explicitVersion))
        {
            TryResolveFromContext(explicitVersion, null, null, [], null, null, out var direct, out var directReason);
            return (direct, directReason);
        }

        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var inside = await RunGitAsync(repositoryRoot, ["rev-parse", "--is-inside-work-tree"], cancellationToken).ConfigureAwait(false);
        if (inside.ExitCode != 0 || inside.Lines.FirstOrDefault() != "true")
        {
            var prOnly = env("GITHUB_HEAD_REF");
            if (!string.IsNullOrWhiteSpace(prOnly) &&
                TryResolveFromContext(null, null, prOnly, [], env("GITHUB_REF_TYPE"), env("GITHUB_REF_NAME"), out var fromEnv, out var envReason))
            {
                return (fromEnv, envReason);
            }

            return (null, $"'{Path.GetFullPath(repositoryRoot)}' is not inside a Git worktree");
        }

        var head = await RunGitAsync(repositoryRoot, ["symbolic-ref", "--quiet", "HEAD"], cancellationToken).ConfigureAwait(false);
        var symbolicHead = head.ExitCode == 0 ? head.Lines.FirstOrDefault() : null;
        var tags = await RunGitAsync(repositoryRoot, ["tag", "--points-at", "HEAD"], cancellationToken).ConfigureAwait(false);
        var headTags = tags.ExitCode == 0 ? tags.Lines : [];

        TryResolveFromContext(
            explicitVersion: null,
            symbolicHead: symbolicHead,
            pullRequestHeadRef: env("GITHUB_HEAD_REF"),
            headTags: headTags,
            refType: env("GITHUB_REF_TYPE"),
            refName: env("GITHUB_REF_NAME"),
            out var resolved,
            out var reason);
        return (resolved, reason);
    }

    public static async Task<ResolvedVersion> ResolveAsync(
        string repositoryRoot,
        string? explicitVersion = null,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default)
    {
        var (resolved, reason) = await TryResolveAsync(repositoryRoot, explicitVersion, getEnvironmentVariable, cancellationToken).ConfigureAwait(false);
        return resolved ?? throw new InvalidDataException(FormatMissingAuthority(reason));
    }

    public static string Read(string repositoryRoot, string? explicitVersion = null, Func<string, string?>? getEnvironmentVariable = null) =>
        ResolveAsync(repositoryRoot, explicitVersion, getEnvironmentVariable).GetAwaiter().GetResult().Version;

    public static string FormatMissingAuthority(string reason) =>
        $"Cannot determine the intended {PackageId} version: {reason}. Check out a version-prefixed feature branch (for example v0.15.0/<topic>), check out an exact v<version> release tag, or pass --version <version> explicitly. The version is never guessed from the latest tag or read from skill files.";

    private static bool IsPrerelease(string version) =>
        version.Contains('-', StringComparison.Ordinal);

    private static string ShortBranch(string symbolicRef) =>
        symbolicRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? symbolicRef["refs/heads/".Length..] : symbolicRef;

    private static async Task<(int? ExitCode, string[] Lines)> RunGitAsync(string repositoryRoot, string[] arguments, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", arguments, repositoryRoot, Timeout: TimeSpan.FromSeconds(15)),
            (line, isStderr) =>
            {
                if (!isStderr)
                {
                    lock (output)
                    {
                        output.AppendLine(line);
                    }
                }
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var lines = output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (outcome.TimedOut ? null : outcome.ExitCode, lines);
    }
}
