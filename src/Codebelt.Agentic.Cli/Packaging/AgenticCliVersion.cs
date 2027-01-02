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
/// The outcome of a version authority lookup. Without a <paramref name="Resolved"/> version, <paramref name="IsIntentAbsent"/>
/// tells a checkout that names no version, as ordinary development may, from one whose version input is unusable.
/// </summary>
internal sealed record VersionResolution(ResolvedVersion? Resolved, string Reason, bool IsIntentAbsent);

/// <summary>
/// Resolves the authoritative intended version of <c>Codebelt.Agentic.Cli</c> from explicit input, the Codebelt
/// version-prefixed feature branch convention (<c>v&lt;version&gt;/&lt;topic&gt;</c>), the pull request head branch
/// (<c>GITHUB_HEAD_REF</c>), or an exact <c>v&lt;version&gt;</c> release tag on <c>HEAD</c> (matching MinVer).
/// Never guesses the next version from the latest tag and never derives the version by scanning skill files.
/// Builds that need a usable package rather than release authority use <see cref="AgenticCliDevelopmentVersion"/>.
/// </summary>
internal static class AgenticCliVersion
{
    public const string PackageId = "Codebelt.Agentic.Cli";

    /// <summary>The official source.</summary>
    public const string NuGetOrg = "https://api.nuget.org/v3/index.json";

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

    /// <summary>
    /// What running the CLI means for the consumer. <c>AgenticCliRecoveryTest</c> proves that the directory <c>dnx</c> starts in
    /// selects the package, that <c>--source</c> does not change that for a package folder shipped by the repository, and
    /// that starting elsewhere with <c>--directory</c> does.
    /// </summary>
    public const string AcquisitionGuidance = $"""
        ## What this runs

        `dnx` runs the NuGet package `{PackageId}` with the user's own permissions and may first download its newest stable version. `--yes` accepts only that download, because nobody can answer a prompt there. It approves nothing else: writes, commits, pushes and publishing still need the authorization this skill asks for.

        The NuGet configuration, source mapping and tool manifest that apply to the working directory decide where the package comes from. In a repository that the user works in, those are the user's own choices: keep the working directory and follow them. Never add a source or loosen a restriction to get the CLI running.

        A repository that is only there to be read, reviewed or assessed must not choose the program that inspects it. Its `nuget.config`, `global.json`, tool manifest or shipped package folder can supply a different CLI, which later runs elsewhere may then reuse from the shared cache. For such a repository, never start the CLI inside it, not even once. In the same shell call, change to the user's home directory, then run the launcher and name the repository after the separator: `{CommandPrefix} --directory <absolute-repository-path> <command>`. The command then works as if started in the repository. Do the same for a refresh and for `--version`. `--source` and `--configfile` do not replace this.
        """;

    /// <summary>
    /// The <c>dnx</c> option that acquires the newest stable package. From .NET 11 a versionless <c>dnx</c> asks the feeds for
    /// at most 100 ms and then runs the newest package it already holds, so a stale CLI stays in use however often it runs;
    /// this option skips that shortcut. It keeps the NuGet configuration, source mapping and a tool manifest pin in force, and
    /// what it downloads is what later versionless calls run.
    /// </summary>
    public const string RefreshOption = "--no-http-cache";

    /// <summary>
    /// What a skill does, visibly, when the CLI is older than the skill. The evidence is the CLI's own rejection of something the skill
    /// documents, so no skill records a version and an older CLI that still has what a skill needs is never replaced.
    /// </summary>
    public const string RecoveryGuidance = $"""
        ## When the CLI is older than this skill

        The CLI is updated separately from this skill. It is too old only when all of this holds:

        - It exited with an error, and its own first message rejects the command line: `Unknown command`, `Unknown option`, `Unknown argument` or `Unexpected positional argument` with a word you passed, or nothing but a usage or `capabilities:` list without that word.
        - You passed that word exactly as this skill documents it.
        - Nothing shows that work began: no `[START]` line, no result besides the error, no timeout or cancellation, and no error from a program the CLI runs. `git`, `gh` and `dotnet` also report unknown options, but not ones you passed.

        Then recover before you follow any instruction to report a blocker, skip the step or check by hand because the CLI cannot run:

        1. Tell the user in one short progress message that the installed CLI lacks this command and that you are getting the newest stable version from the configured NuGet sources. Do not wait for a reply. Then run the same command once more with `{RefreshOption}` before `--yes`. The CLI rejected it before doing any work, so nothing happens twice. This downloads the newest stable version from the configured NuGet sources, and later calls use that version without the option.
        2. If the CLI now accepts the command, continue. Whatever it returns, including a failure, is its ordinary result. Never run it again to recover. The notice is progress, so keep it out of a result with a fixed form, such as a bare subject line or JSON; without a separate progress channel, the visible command is the notice. Say that the version changed only if you compared `--version` before and after.
        3. If the CLI rejects it the same way or the download fails, stop using that command. Run `{CommandPrefix} --version`, then report the operation that failed, the version, the capability it lacks, what you tried, the cause below, the exact command that fixes it, and that the user can then repeat the request.

        | Evidence | Cause and fix |
        | --- | --- |
        | `.config/dotnet-tools.json` or `dotnet-tools.json` here or in a parent directory lists `codebelt.agentic.cli` | The repository pins that version on purpose. Do not bypass or edit the pin. The user moves it with `dotnet tool update {PackageId}`. |
        | The download failed | Quote the error without credentials or source addresses. The user restores access or signs in to the source, then runs `dnx {PackageId} {RefreshOption} --yes -- --version`. |
        | The download worked and the version still lacks it | The configured sources have no version that is new enough. Do not guess which version has it. |
        | `dotnet` is missing, or `dotnet --list-sdks` shows nothing from 10 on | The user installs the .NET 10 SDK or newer. |

        Any other failure is not a version problem: rejected input, a failed check, missing authorization, a partial result, a timeout, an error from another program, or an outcome you cannot classify. Never repeat the command to recover from one, because it may already have changed something; handle it as this skill says. Never install or update a tool, edit a manifest or NuGet configuration, or clear a cache on your own.
        """;

    /// <summary>The skill-relative reference that carries the launcher and recovery guidance in every skill that runs the CLI tool.</summary>
    public const string LauncherReferencePath = "references/sdk-launcher.md";

    /// <summary>The exact content of <see cref="LauncherReferencePath"/>, stamped by <c>agentic-tooling stamp-launcher-guidance</c>.</summary>
    public static readonly string LauncherReference = $"# SDK launcher\n\n{LauncherGuidance}\n\n{AcquisitionGuidance}\n\n{RecoveryGuidance}\n".ReplaceLineEndings("\n");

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
        out string reason,
        out bool isIntentAbsent)
    {
        isIntentAbsent = false;
        if (explicitVersion is not null)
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
                reason = $"branch '{ShortBranch(trimmedHead)}' specifies prerelease version '{branchVersion}', which versionless dnx excludes; use a stable vMAJOR.MINOR.PATCH/<topic> branch or a branch without a version";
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
                    reason = $"PR head branch '{trimmedPrHead}' specifies prerelease version '{prVersion}', which versionless dnx excludes; use a stable vMAJOR.MINOR.PATCH/<topic> branch or a branch without a version";
                    return false;
                }

                resolved = new ResolvedVersion(prVersion, VersionAuthoritySource.PullRequestHeadBranch, $"PR head branch '{trimmedPrHead}'");
                reason = string.Empty;
                return true;
            }

            resolved = null;
            isIntentAbsent = true;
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
        isIntentAbsent = true;
        reason = trimmedHead is not null
            ? $"checked-out branch '{ShortBranch(trimmedHead)}' has no v<version> prefix and HEAD has no exact v<version> release tag"
            : "detached HEAD has no exact v<version> release tag and GITHUB_HEAD_REF is not set";
        return false;
    }

    public static async Task<VersionResolution> TryResolveAsync(
        string repositoryRoot,
        string? explicitVersion = null,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default)
    {
        if (explicitVersion is not null)
        {
            TryResolveFromContext(explicitVersion, null, null, [], null, null, out var direct, out var directReason, out _);
            return new VersionResolution(direct, directReason, IsIntentAbsent: false);
        }

        var env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var inside = await RunGitAsync(repositoryRoot, ["rev-parse", "--is-inside-work-tree"], cancellationToken).ConfigureAwait(false);
        if (inside.ExitCode != 0 || inside.Lines.FirstOrDefault() != "true")
        {
            var prOnly = env("GITHUB_HEAD_REF");
            if (!string.IsNullOrWhiteSpace(prOnly) &&
                TryResolveFromContext(null, null, prOnly, [], env("GITHUB_REF_TYPE"), env("GITHUB_REF_NAME"), out var fromEnv, out var envReason, out _))
            {
                return new VersionResolution(fromEnv, envReason, IsIntentAbsent: false);
            }

            return new VersionResolution(null, $"'{Path.GetFullPath(repositoryRoot)}' is not inside a Git worktree", IsIntentAbsent: false);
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
            out var reason,
            out var isIntentAbsent);
        return new VersionResolution(resolved, reason, isIntentAbsent);
    }

    public static async Task<ResolvedVersion> ResolveAsync(
        string repositoryRoot,
        string? explicitVersion = null,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default)
    {
        var (resolved, reason, _) = await TryResolveAsync(repositoryRoot, explicitVersion, getEnvironmentVariable, cancellationToken).ConfigureAwait(false);
        return resolved ?? throw new InvalidDataException(FormatMissingAuthority(reason));
    }

    public static string FormatMissingAuthority(string reason) =>
        $"Cannot determine the intended {PackageId} version: {reason}. Check out a version-prefixed feature branch (for example v0.15.0/<topic>), check out an exact v<version> release tag, or pass --version <version> explicitly. The version is never guessed from the latest tag or read from skill files.";

    private static bool IsPrerelease(string version) =>
        version.Contains('-', StringComparison.Ordinal);

    private static string ShortBranch(string symbolicRef) =>
        symbolicRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? symbolicRef["refs/heads/".Length..] : symbolicRef;

    internal static async Task<(int? ExitCode, string[] Lines)> RunGitAsync(string repositoryRoot, string[] arguments, CancellationToken cancellationToken)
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
