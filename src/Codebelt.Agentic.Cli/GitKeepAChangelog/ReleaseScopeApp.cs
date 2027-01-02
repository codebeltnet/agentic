using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Agentic.Changelog;
using Agentic.Tooling.CommandLine;
using Agentic.Evals;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Versioning;
using Codebelt.Agentic.Cli.BranchInspection;

namespace Codebelt.Agentic.Cli.GitKeepAChangelog;

internal static class ReleaseScopeApp
{
    private const string TagRefs = "refs/tags";
    private const string SemanticVersionPattern = ReleaseVersionConvention.SemanticVersionPattern;
    private static readonly Regex ReleaseVersionRegex = new($@"^v?({SemanticVersionPattern})(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex ChangelogHeadingRegex = new($@"^##\s+\[?v?({SemanticVersionPattern})(?:\+[0-9A-Za-z.-]+)?(?=\]|\s|$)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex GitHubRemoteRegex = new(@"^(?:https://(?:[^@/]+@)?|ssh://git@|git@)github\.com[:/]([^/]+)/(.+?)(?:\.git)?/?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex RateLimitRegex = new(@"rate limit|HTTP 429", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex AuthErrorRegex = new(@"HTTP 401|gh auth login", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex ForbiddenRegex = new(@"HTTP 403", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex NotFoundRegex = new(@"HTTP 404", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private const string Usage = """
        resolve-release-scope [--repository <path>] [--base-ref <ref>] [--head-ref <ref>] [--target-version <version>]
                              [--continue-release] [--publication-evidence <path>] [--check-publication]
                              [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
        Defaults: the current directory and HEAD. Only --check-publication contacts a remote, through gh.
        The scope is the history unique to the branch. When the comparison branch carries merged pull requests that name an
        unreleased version (V0.19.0/topic), it is the complete release since the preceding published release instead, and
        the highest version named by the branch or those pull requests is the target.
        stdout carries the JSON scope. Exit codes: 0 resolved, 2 blocked or conflict (see scope_status), 1 failure or usage error.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        Options options;
        string? progressPath;
        CommandArguments arguments;
        try
        {
            arguments = CommandArguments.Parse(args,
                ["repository", "baseref", "headref", "targetversion", "publicationevidence", .. CommandArguments.ObservabilityValues],
                ["continuerelease", "checkpublication", .. CommandArguments.ObservabilitySwitches]);
            options = new Options(arguments.Single("repository") ?? ".", arguments.Single("baseref"), arguments.Single("headref") ?? "HEAD",
                arguments.Single("targetversion"), arguments.Has("continuerelease"), arguments.Single("publicationevidence"), arguments.Has("checkpublication"));
            progressPath = arguments.ProgressTarget(
                new ProgressGuardPath("--repository", options.Repository),
                new ProgressGuardPath("--publication-evidence", options.PublicationEvidence));
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{Usage}");
            return 1;
        }

        using var progress = ProgressWriter.Begin("resolve-release-scope", $"{options.HeadRef} in {Path.GetFullPath(options.Repository)}", progressPath,
            "resolve-release-scope", arguments.HeartbeatInterval, arguments.Quiet, arguments.NoHeartbeat);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var interrupted = false;
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Volatile.Write(ref interrupted, true);
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;

        try
        {
            var resolver = new ScopeResolver(options, progress, cancellation.Token);
            var (scope, exitCode) = await resolver.ResolveAsync();
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(scope, OutputJsonOptions));
            var summary = $"{scope.ScopeStatus} | {scope.DecisionReason}";
            progress.Finish(exitCode == 0, summary, new { exitCode, summary });
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            var cancelled = Volatile.Read(ref interrupted);
            if (cancelled) progress.Cancelled("cancelled", new { exitCode = 1, summary = "cancelled" });
            else progress.Failed("timed out after 2 minutes", new { exitCode = 1, summary = "timed out after 2 minutes" });
            return 1;
        }
        catch (Exception exception)
        {
            progress.Failed(exception.Message, new { exitCode = 1, summary = exception.Message });
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private sealed record Options(
        string Repository,
        string? BaseRef,
        string HeadRef,
        string? TargetVersion,
        bool ContinueRelease,
        string? PublicationEvidence,
        bool CheckPublication);

    private sealed class ScopeResolver(Options options, ProgressWriter progress, CancellationToken token)
    {
        private readonly string gitExecutable = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "git.exe" : "git");
        private string trackingRemote = "origin";
        private string[] channels = [];
        private EvidenceRecord[] suppliedEvidence = [];
        private readonly List<EvidenceRecord> evaluatedEvidence = [];
        private readonly List<SupersededTag> supersededTags = [];
        private GitHubReleaseListing? gitHubListing;
        private string baseRef = options.BaseRef ?? string.Empty;
        private string? baseCommit;
        private string headCommit = string.Empty;
        private string headFullName = string.Empty;
        private SemVer? target;
        private ReleaseTag[] targetTags = [];
        private SemVer[] baseChangelogVersions = [];
        private MergedIntent[] intents = [];
        private string? versionSource;
        private string? versionNote;
        private SemVer? branchVersion;
        private string? targetState;

        public async Task<(ScopeOutput Scope, int ExitCode)> ResolveAsync()
        {
            var insideWorkTree = await InvokeGitAsync(["rev-parse", "--is-inside-work-tree"]);
            if (insideWorkTree.Lines.Length == 0 || insideWorkTree.Lines[0] != "true")
            {
                throw new InvalidOperationException($"Repository path is not inside a Git worktree: {options.Repository}");
            }

            if (!await TestGitRefAsync(options.HeadRef))
            {
                throw new InvalidOperationException($"Head ref does not resolve to a commit: {options.HeadRef}");
            }

            var explicitBase = !string.IsNullOrWhiteSpace(options.BaseRef);
            if (!explicitBase)
            {
                baseRef = await ResolveDefaultBaseRefAsync();
            }
            else if (!await TestGitRefAsync(baseRef))
            {
                throw new InvalidOperationException($"Base ref does not resolve to a commit: {baseRef}");
            }

            // The third line is the full name of HeadRef; it is absent when HeadRef is not a symbolic name.
            var resolved = (await InvokeGitAsync(["rev-parse", $"{baseRef}^{{commit}}", $"{options.HeadRef}^{{commit}}", "--symbolic-full-name", options.HeadRef])).Lines;
            baseCommit = resolved.Length > 0 ? resolved[0] : null;
            headCommit = resolved.Length > 1 ? resolved[1] : string.Empty;
            headFullName = resolved.Length > 2 ? resolved[2] : string.Empty;

            var baseSource = explicitBase ? "explicit-base" : "default-branch";
            string? scopeMode = "ordinary";
            var scopeStatus = "resolved";
            string? releaseState = null;
            var decisionReason = $"no release version is targeted; the scope is the history that is unique to {options.HeadRef}";
            string? requiredInput = null;
            string? completeHistoryRange = null;
            Boundary? boundary = null;

            target = ResolveTargetVersion();
            if (target is null)
            {
                if (options.ContinueRelease)
                {
                    throw new InvalidOperationException("ContinueRelease needs a target version. Pass -TargetVersion or use a version-prefixed branch.");
                }
            }
            else
            {
                ReadPublicationEvidence();
                baseChangelogVersions = baseCommit is null ? [] : await GetChangelogVersionsAsync(baseCommit);
                var sharedIntents = await ReadReleaseIntentsAsync(explicitBase);
                ReconcileTargetWithIntents();
                targetTags = await GetReleaseTagsAsync([$"refs/tags/v{target}", $"refs/tags/{target}"]);
                releaseState = "planned";
                decisionReason = $"{target} has no release tag and no entry on {baseRef}; the scope is the history that is unique to {options.HeadRef}";

                // Release content exists outside the ordinary scope when the target left traces on the shared line, or when
                // the shared line carries merged work that was intended for a release that is still open.
                var traced = options.ContinueRelease || targetTags.Length > 0 || baseChangelogVersions.Contains(target);
                if (!traced && sharedIntents.Length > 0)
                {
                    if (explicitBase)
                    {
                        decisionReason = $"{decisionReason}; {baseRef} also carries unreleased work intended for {JoinVersions(sharedIntents)}, which the explicit base leaves out";
                    }
                    else
                    {
                        scopeMode = "release-consolidation";
                        boundary = await ResolveReleaseBoundaryAsync();
                        if (boundary.Problem is null)
                        {
                            // An unpublished tag on the way moves the boundary back, which can uncover further intents.
                            intents = SelectEligible(await ReadIntentsAsync(headCommit, boundary.Commit), boundary.Version);
                            ReconcileTargetWithIntents();
                            boundary = await GetPublicationProblemAsync(boundary.Commit, []) ?? boundary with { State = targetState };
                        }

                        if (boundary.Problem is not null)
                        {
                            scopeStatus = "blocked";
                            releaseState = boundary.State ?? releaseState;
                            decisionReason = $"{baseRef} carries unreleased work intended for {JoinVersions(sharedIntents)}, but {boundary.Problem}";
                            requiredInput = boundary.RequiredInput;
                        }
                        else
                        {
                            completeHistoryRange = boundary.Commit is not null ? $"{boundary.Commit}..{headCommit}" : headCommit;
                            releaseState = boundary.State ?? releaseState;
                            baseRef = boundary.Ref ?? string.Empty;
                            baseCommit = boundary.Commit;
                            baseSource = boundary.Source ?? baseSource;
                            var absorbed = intents.Where(intent => intent.Version.CompareTo(target) < 0).ToArray();
                            decisionReason = $"{target} consolidates the unreleased history after {boundary.Ref} ({boundary.Source})"
                                + (absorbed.Length > 0 ? $"; the earlier intent {JoinVersions(absorbed)} is included in it" : string.Empty);
                        }
                    }
                }
                else if (!traced && !explicitBase && await CountUnversionedSharedCommitsAsync() is var unversioned and > 0)
                {
                    decisionReason = $"{decisionReason}; {unversioned} commit(s) that {baseRef} gained after its newest release tag carry no open release intent and are not included";
                }
                else if (traced)
                {
                    scopeMode = null;
                    var publication = await ResolvePublicationAsync(target, tagged: targetTags.Length > 0);
                    decisionReason = publication.Reason;

                    if (publication.State == "published")
                    {
                        scopeStatus = "blocked";
                        releaseState = "published";
                        requiredInput = $"The {target} section is released history. Choose the version these changes belong to and pass it as -TargetVersion.";
                    }
                    else if (publication.State == "unknown")
                    {
                        scopeStatus = "blocked";
                        releaseState = "unknown";
                        requiredInput = $"Establish whether {target} was published: collect evidence for every distribution channel (-CheckPublication, -PublicationEvidence), or have the operator state that it was not distributed through any channel.";
                    }
                    else
                    {
                        scopeMode = "corrective-continuation";
                        releaseState = targetTags.Length > 0 || publication.State == "prepared" ? "prepared" : "planned";
                        foreach (var tag in targetTags)
                        {
                            supersededTags.Add(new SupersededTag(tag.Name, tag.Commit, "unpublished target tag"));
                        }

                        boundary = await ResolveReleaseBoundaryAsync();
                        if (boundary.Problem is not null && explicitBase && !boundary.Fatal)
                        {
                            boundary = new Boundary(
                                Ref: baseRef,
                                Commit: baseCommit,
                                MergeBase: baseCommit,
                                Source: "explicit-base",
                                Version: null,
                                Problem: await GetExplicitBaseProblemAsync(),
                                RequiredInput: "Pass -BaseRef with the preceding release.",
                                Fatal: false);
                        }

                        if (boundary.Problem is not null)
                        {
                            scopeStatus = "blocked";
                            decisionReason = $"{publication.Reason}, but {boundary.Problem}";
                            requiredInput = boundary.RequiredInput;
                        }
                        else
                        {
                            completeHistoryRange = boundary.Commit is not null ? $"{boundary.Commit}..{headCommit}" : headCommit;
                            decisionReason = $"{publication.Reason}; the release starts after {boundary.Ref} ({boundary.Source})";
                            if (!explicitBase)
                            {
                                baseRef = boundary.Ref ?? string.Empty;
                                baseCommit = boundary.Commit;
                                baseSource = boundary.Source ?? baseSource;
                            }
                            else
                            {
                                var explicitBoundary = (await InvokeGitAsync(["merge-base", headCommit, baseCommit!])).Lines[0];
                                if (explicitBoundary != boundary.Commit)
                                {
                                    var narrower = boundary.Commit is null
                                        || (await InvokeGitAsync(["merge-base", "--is-ancestor", boundary.Commit, explicitBoundary], allowFailure: true)).ExitCode == 0;
                                    scopeStatus = narrower ? "conflict" : "blocked";
                                    decisionReason = $"{decisionReason}; explicit base {baseRef} selects {(narrower ? "less than the complete release" : "history that belongs to an earlier release")}";
                                    requiredInput = $"Drop the explicit base to use the complete release scope{(narrower ? $", or confirm that only the changes after {baseRef} are wanted. That scope never supports a complete-coverage claim" : string.Empty)}.";
                                }
                            }
                        }
                    }
                }
            }

            // An explicit base needs no evidence. What is supplied for its range still counts.
            if (explicitBase && target is not null && scopeMode == "ordinary" && options.PublicationEvidence is not null)
            {
                var problem = await GetPublicationProblemAsync(baseCommit, await GetTagVersionsAfterBaseAsync());
                releaseState = problem?.State ?? targetState ?? releaseState;
                if (problem is not null)
                {
                    scopeStatus = "blocked";
                    decisionReason = $"the explicit base {baseRef} selects the range of {target}, but {problem.Problem}";
                    requiredInput = problem.RequiredInput;
                }
            }

            if (versionNote is not null)
            {
                decisionReason = $"{decisionReason}; {versionNote}";
            }

            // An explicit version is a user constraint: a contradiction is reported, never resolved in either direction.
            if (scopeStatus == "resolved" && versionSource == "explicit" && HighestIntent() is { } intended && intended.CompareTo(target) > 0)
            {
                scopeStatus = "conflict";
                requiredInput = $"Choose {intended}, or confirm that {target} is the version of all work in this range. This scope is already the one for {target}, so a confirmed choice needs no other run.";
            }

            string? mergeBase = null;
            string? historyRange = null;
            string? diffRange = null;
            string? excludedBoundary = null;
            string[] selectedCommits = [];
            var bleedCommits = new List<string>();

            if (scopeStatus != "blocked" && baseCommit is null)
            {
                // First release with content in its root commit: no commit is excluded, and the empty tree is the diff base.
                mergeBase = boundary!.MergeBase;
                historyRange = headCommit;
                diffRange = $"{mergeBase}..{headCommit}";
                selectedCommits = (await InvokeGitAsync(["rev-list", "--reverse", historyRange])).Lines;
            }
            else if (scopeStatus != "blocked")
            {
                mergeBase = (await InvokeGitAsync(["merge-base", headCommit, baseCommit!])).Lines[0];
                excludedBoundary = mergeBase;
                historyRange = $"{baseCommit}..{headCommit}";
                diffRange = $"{mergeBase}..{headCommit}";
                selectedCommits = (await InvokeGitAsync(["rev-list", "--reverse", historyRange])).Lines;

                var notOnBase = new HashSet<string>((await InvokeGitAsync(["rev-list", headCommit, $"^{baseRef}"])).Lines, StringComparer.Ordinal);
                foreach (var commit in selectedCommits)
                {
                    if (!notOnBase.Contains(commit))
                    {
                        bleedCommits.Add(commit);
                    }
                }

                if (selectedCommits.Contains(mergeBase, StringComparer.Ordinal) || selectedCommits.Contains(baseCommit!, StringComparer.Ordinal))
                {
                    bleedCommits.Add(mergeBase);
                }
            }

            if (bleedCommits.Count > 0)
            {
                throw new InvalidOperationException($"Release scope contains commits already reachable from {baseRef}: {string.Join(", ", bleedCommits)}");
            }

            var scope = new ScopeOutput(
                ComparisonRef: baseRef,
                ComparisonCommit: baseCommit,
                HeadRef: options.HeadRef,
                HeadCommit: headCommit,
                MergeBase: mergeBase,
                HistoryRange: historyRange,
                DiffRange: diffRange,
                ExcludedBoundaryCommit: excludedBoundary,
                SelectedCommitCount: selectedCommits.Length,
                SelectedCommits: selectedCommits,
                BaseHistoryBleed: scopeStatus == "blocked" ? null : false,
                TargetVersion: target?.ToString(),
                VersionSource: versionSource,
                ReleaseIntents: [.. intents.Select(intent => new IntentRecord(intent.Version.ToString(), intent.Commit))],
                VersionTransition: await ResolveVersionTransitionAsync(),
                ReleaseState: releaseState,
                ScopeMode: scopeMode,
                ScopeStatus: scopeStatus,
                BaseSource: baseSource,
                CompleteHistoryRange: completeHistoryRange,
                SupersededTags: [.. supersededTags],
                PublicationEvidence: [.. evaluatedEvidence],
                DecisionReason: decisionReason,
                RequiredInput: requiredInput);

            return (scope, scopeStatus == "resolved" ? 0 : 2);
        }

        private async Task<bool> TestGitRefAsync(string gitRef) =>
            (await InvokeGitAsync(["rev-parse", "--verify", "--quiet", $"{gitRef}^{{commit}}"], allowFailure: true)).ExitCode == 0;

        private async Task<string> ResolveDefaultBaseRefAsync()
        {
            var upstreamResult = await InvokeGitAsync(["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}"], allowFailure: true);
            string? remoteName = null;

            if (upstreamResult.ExitCode == 0 && upstreamResult.Lines.Length > 0)
            {
                var upstream = upstreamResult.Lines[0];
                var separator = upstream.IndexOf('/');
                if (separator > 0)
                {
                    remoteName = upstream[..separator];
                    trackingRemote = remoteName;
                }
            }

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(remoteName))
            {
                var remoteHead = await InvokeGitAsync(["symbolic-ref", "--quiet", $"refs/remotes/{remoteName}/HEAD"], allowFailure: true);
                if (remoteHead.ExitCode == 0 && remoteHead.Lines.Length > 0)
                {
                    candidates.Add(StripRemotesPrefix(remoteHead.Lines[0]));
                }

                candidates.Add($"{remoteName}/main");
                candidates.Add($"{remoteName}/master");
            }

            var originHead = await InvokeGitAsync(["symbolic-ref", "--quiet", "refs/remotes/origin/HEAD"], allowFailure: true);
            if (originHead.ExitCode == 0 && originHead.Lines.Length > 0)
            {
                candidates.Add(StripRemotesPrefix(originHead.Lines[0]));
            }

            candidates.Add("origin/main");
            candidates.Add("origin/master");
            candidates.Add("main");
            candidates.Add("master");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? own = null;
            foreach (var candidate in candidates)
            {
                if (seen.Add(candidate) && await TestGitRefAsync(candidate))
                {
                    own = candidate;
                    break;
                }
            }

            return await PreferCanonicalBranchAsync(own)
                ?? throw new InvalidOperationException("Unable to resolve a default comparison branch. Pass -BaseRef with the PR target or release base instead of guessing.");
        }

        /// <summary>
        /// In a fork the tracking remote is a copy that can be outdated. Compared with its default branch, what others merged into the
        /// canonical repository looks like work of this branch, and the releases of the fork say nothing about those of the repository.
        /// A fork that carries work of its own keeps its own release line.
        /// </summary>
        private async Task<string?> PreferCanonicalBranchAsync(string? own)
        {
            var reader = new BranchComparisonReader(options.Repository, token);
            var (remotes, _) = await reader.ReadDefaultBranchesAsync();
            var designated = await reader.ReadRecordedRemoteAsync() is { } recorded && remotes.ContainsKey(recorded) ? recorded : "upstream";
            // Without either, origin is the canonical repository only when it proves the tracking remote to be outdated.
            var remote = remotes.ContainsKey(designated) ? designated : "origin";
            if (!remotes.TryGetValue(remote, out var branch) || own == BranchComparisonReader.ShortName(branch))
            {
                return own;
            }

            var canonical = BranchComparisonReader.ShortName(branch);
            if (own is not null)
            {
                if ((await InvokeGitAsync(["merge-base", branch, options.HeadRef], allowFailure: true)).ExitCode != 0)
                {
                    return own;
                }

                var hasOwnWork = await reader.ContainsWorkOfAsync(options.HeadRef, own, branch);
                var isOutdated = await reader.ContainsWorkOfAsync(options.HeadRef, branch, own);
                if (hasOwnWork && isOutdated)
                {
                    throw new InvalidOperationException($"{options.HeadRef} contains commits that only {own} has and commits that only {canonical} has, so neither separates the work of this branch. Pass -BaseRef {canonical} to release the work of {own} with it, or -BaseRef {own} when this fork has releases of its own.");
                }

                if (hasOwnWork || (!isOutdated && remote != designated))
                {
                    return own;
                }
            }

            trackingRemote = remote;
            return canonical;
        }

        private static string StripRemotesPrefix(string value) =>
            value.StartsWith("refs/remotes/", StringComparison.Ordinal) ? value["refs/remotes/".Length..] : value;

        private SemVer? ResolveTargetVersion()
        {
            // A blank version is an unusable constraint, not an absent one, so it never falls back to the branch.
            if (options.TargetVersion is not null)
            {
                versionSource = "explicit";
                return TryParseReleaseVersion(options.TargetVersion, out var explicitVersion)
                    ? explicitVersion
                    : throw new InvalidOperationException($"TargetVersion is not a semantic version: {options.TargetVersion}");
            }

            if (headFullName.StartsWith("refs/", StringComparison.Ordinal)
                && ReleaseVersionConvention.TryParseBranchVersion(headFullName, out var branchText)
                && TryParseReleaseVersion(branchText, out var parsedBranchVersion))
            {
                versionSource = "branch";
                branchVersion = parsedBranchVersion;
                return parsedBranchVersion;
            }

            return null;
        }

        /// <summary>
        /// Reads the stable release intents after the newest stable release tag in the history of HEAD into
        /// <see cref="intents"/>, and returns those that the comparison branch already carries. With an explicit base,
        /// only the intents inside its range count for the version. A prerelease target keeps its own rules. A tag that the
        /// supplied evidence shows to be unpublished ends no release, so it is unreleased work itself.
        /// </summary>
        private async Task<MergedIntent[]> ReadReleaseIntentsAsync(bool explicitBase)
        {
            if (baseCommit is null || target!.PreRelease is not null)
            {
                return [];
            }

            var (newest, unpublished) = await GetNewestStableTagAsync();

            // Work that the comparison branch documents under a lower version is accounted for by that entry.
            var documented = baseChangelogVersions.Where(version => version.PreRelease is null && version.CompareTo(target) < 0).Max();
            var floor = documented is not null && documented.CompareTo(newest?.Version) > 0 ? documented : newest?.Version;
            var all = SelectEligible([.. await ReadIntentsAsync(headCommit, newest?.Commit), .. unpublished.Select(tag => new MergedIntent(tag.Version, tag.Commit))], floor);
            if (all.Length == 0)
            {
                return [];
            }

            var unique = (await InvokeGitAsync(["rev-list", headCommit, $"^{baseCommit}"])).Lines.ToHashSet(StringComparer.Ordinal);
            intents = explicitBase ? [.. all.Where(intent => unique.Contains(intent.Commit))] : all;
            return [.. all.Where(intent => !unique.Contains(intent.Commit))];
        }

        /// <summary>The newest stable tag that may be a release, and the newer ones that are known to be unpublished.</summary>
        private async Task<(ReleaseTag? Newest, ReleaseTag[] Unpublished)> GetNewestStableTagAsync()
        {
            var tags = (await GetReleaseTagsAsync([$"--merged={headCommit}", TagRefs]))
                .Where(tag => tag.Version.PreRelease is null)
                .OrderByDescending(tag => tag.Version)
                .ToArray();
            // Without evidence nothing can show that a tag is unpublished, so an ordinary scope stays offline.
            var count = 0;
            if (options.PublicationEvidence is not null)
            {
                while (count < tags.Length && await IsUnpublishedAsync(tags[count].Version)) count++;
            }

            return (tags.ElementAtOrDefault(count), tags[..count]);

            // A listing that could not be read says nothing, so it takes nothing away from what was supplied.
            async Task<bool> IsUnpublishedAsync(SemVer version)
            {
                IReadOnlyCollection<EvidenceRecord> records = await ReadEvidenceAsync(version, tagged: true);
                if (gitHubListing?.Failure is not null) records = GetSuppliedEvidence(version, tagged: true);
                return Decide(version, records).State is "unpublished" or "prepared";
            }
        }

        /// <summary>The stable release tags that an explicit base leaves inside its range.</summary>
        private async Task<SemVer[]> GetTagVersionsAfterBaseAsync() =>
            [.. (await GetReleaseTagsAsync([$"--merged={headCommit}", $"--no-merged={baseCommit}", TagRefs])).Select(tag => tag.Version).Where(version => version.PreRelease is null)];

        /// <summary>Counts what an ordinary scope leaves on the comparison branch, so that an empty scope is not read as "nothing is unreleased".</summary>
        private async Task<int> CountUnversionedSharedCommitsAsync()
        {
            if (baseCommit is null || target!.PreRelease is not null)
            {
                return 0;
            }

            var (newest, _) = await GetNewestStableTagAsync();
            if (newest is null)
            {
                return 0;
            }

            var mergeBase = (await InvokeGitAsync(["merge-base", headCommit, baseCommit])).Lines[0];
            return (await InvokeGitAsync(["rev-list", mergeBase, $"^{newest.Commit}"])).Lines.Length;
        }

        private async Task<MergedIntent[]> ReadIntentsAsync(string head, string? exclude)
        {
            string[] range = exclude is null ? [head] : [head, $"^{exclude}"];
            var found = new List<MergedIntent>();
            foreach (var line in (await InvokeGitAsync(["log", "--reverse", "--no-show-signature", "--format=%H%x09%s", .. range, "--"])).Lines)
            {
                var separator = line.IndexOf('\t');
                if (separator > 0
                    && ReleaseIntent.TryParse(line[(separator + 1)..], out var text)
                    && TryParseReleaseVersion(text, out var version)
                    && version.PreRelease is null)
                {
                    found.Add(new MergedIntent(version, line[..separator]));
                }
            }

            return [.. found];
        }

        private static MergedIntent[] SelectEligible(MergedIntent[] candidates, SemVer? floor) =>
            [.. candidates.Where(intent => intent.Version.CompareTo(floor) > 0)];

        private SemVer? HighestIntent() => intents.Select(intent => intent.Version).Max();

        private static string JoinVersions(IEnumerable<MergedIntent> selected) =>
            string.Join(", ", selected.Select(intent => intent.Version).Distinct().Order());

        /// <summary>The highest intent wins over a lower branch version; an explicit version is never changed.</summary>
        private void ReconcileTargetWithIntents()
        {
            if (HighestIntent() is not { } highest || highest.CompareTo(target) <= 0)
            {
                return;
            }

            if (versionSource == "explicit")
            {
                versionNote = $"the requested version {target} is lower than the merged intent {highest}";
                return;
            }

            versionNote = $"the branch names {branchVersion}, but merged work was intended for {highest}, so {highest} is the target";
            versionSource = "release-intent";
            target = highest;
        }

        /// <summary>
        /// A version without a tag or changelog entry is planned, as in an ordinary scope. Evidence that it was
        /// distributed anyway, or that leaves its distribution in doubt, ends the consolidation or the explicit range.
        /// </summary>
        /// <param name="tagged">Versions whose tags are inside the range and were not evaluated by a boundary search.</param>
        private async Task<Boundary?> GetPublicationProblemAsync(string? boundaryCommit, SemVer[] tagged)
        {
            foreach (var version in intents.Select(intent => intent.Version).Append(target!).Concat(tagged).Distinct().Order().ToArray())
            {
                var tags = await GetReleaseTagsAsync([$"refs/tags/v{version}", $"refs/tags/{version}"]);
                if (tags.Length > 0)
                {
                    var inside = (await InvokeGitAsync(["merge-base", "--is-ancestor", tags[0].Commit, headCommit], allowFailure: true)).ExitCode == 0;
                    if (!inside)
                    {
                        return Blocked($"tag {tags[0].Name} is not an ancestor of {options.HeadRef}, so {version} belongs to another release line",
                            "Pass -BaseRef with the preceding release of this line.", null);
                    }

                    if (!tagged.Contains(version))
                    {
                        // The boundary search has evaluated every release tag inside the scope.
                        continue;
                    }
                }

                var publication = await ResolvePublicationAsync(version, tagged: tags.Length > 0);
                var records = evaluatedEvidence.Where(record => record.Version == version.ToString()).ToArray();
                if (publication.State == "published" && tags.Length > 0)
                {
                    return Blocked($"{publication.Reason} and is part of that range", $"Pass -BaseRef with {tags[0].Name}, or with a later release.", "published");
                }

                if (publication.State == "published")
                {
                    return Blocked($"{publication.Reason} and has no local tag",
                        $"Fetch the tag of {version}, or pass -BaseRef with the preceding release.", "published");
                }

                if (version.Equals(target!) && publication.State == "prepared")
                {
                    targetState = "prepared";
                }

                var settled = publication.State != "unknown";
                if (!settled && records.Any(record => record.Status is "published" or "unknown"))
                {
                    return Blocked($"it is unclear whether {version} was published: {publication.Reason}",
                        $"Settle the publication evidence for {version}.", "unknown");
                }
            }

            return null;

            Boundary Blocked(string problem, string requiredInput, string? state) =>
                new(null, boundaryCommit, null, null, null, problem, requiredInput, Fatal: true, State: state);
        }

        /// <summary>
        /// Reads the target's version transition from the preceding stable release: a stable release tag in the history
        /// of HEAD, otherwise a stable version documented in CHANGELOG.md at HEAD. Publication state plays no part, and
        /// the release evidence never changes the result.
        /// </summary>
        private async Task<VersionTransition?> ResolveVersionTransitionAsync()
        {
            if (target is null || string.IsNullOrEmpty(headCommit))
            {
                return null;
            }

            var targetCore = new ReleaseCore(target.Major, target.Minor, target.Patch);
            var stableTags = (await GetReleaseTagsAsync([$"--merged={headCommit}", TagRefs]))
                .Where(tag => tag.Version.PreRelease is null)
                .Select(tag => new ReleaseCore(tag.Version.Major, tag.Version.Minor, tag.Version.Patch))
                .ToArray();
            ReleaseCore? latest = stableTags.Length > 0 ? stableTags.Max() : null;
            var previous = Preceding(stableTags, targetCore);
            var source = previous is null ? null : "release-tag";
            if (previous is null)
            {
                var documented = (await GetChangelogVersionsAsync(headCommit))
                    .Where(version => version.PreRelease is null)
                    .Select(version => new ReleaseCore(version.Major, version.Minor, version.Patch));
                previous = Preceding(documented, targetCore);
                source = previous is null ? null : "changelog-heading";
            }

            return VersionTransitionRules.Classify(previous, source, target.ToString(), targetCore, latest);

            static ReleaseCore? Preceding(IEnumerable<ReleaseCore> versions, ReleaseCore target)
            {
                var lower = versions.Where(version => version.CompareTo(target) < 0).ToArray();
                return lower.Length > 0 ? lower.Max() : null;
            }
        }

        private async Task<ReleaseTag[]> GetReleaseTagsAsync(string[] filter)
        {
            const string format = "%(refname:strip=2)%09%(objecttype)%09%(objectname)%09%(*objecttype)%09%(*objectname)";
            var lines = (await InvokeGitAsync(["for-each-ref", $"--format={format}", .. filter])).Lines;
            var tags = new List<ReleaseTag>();
            foreach (var line in lines)
            {
                var fields = line.Split('\t');
                if (fields.Length < 5)
                {
                    continue;
                }

                if (!TryParseReleaseVersion(fields[0], out var version))
                {
                    continue;
                }

                string? commit = null;
                if (fields[1] == "commit") commit = fields[2];
                else if (fields[3] == "commit") commit = fields[4];
                if (!string.IsNullOrEmpty(commit))
                {
                    tags.Add(new ReleaseTag(fields[0], version, commit));
                }
            }

            return [.. tags];
        }

        private async Task<SemVer[]> GetChangelogVersionsAsync(string commit)
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_NO_LAZY_FETCH"] = "1" };
            var headings = await InvokeGitAsync(
                ["grep", "-h", "-a", "-G", "--no-line-number", "--no-column", "--no-color", "-e", "^## ", commit, "--", ":/CHANGELOG.md"],
                allowFailure: true,
                environment: env);
            var versions = new List<SemVer>();
            foreach (var line in headings.Lines)
            {
                var match = ChangelogHeadingRegex.Match(line);
                if (match.Success && TryParseReleaseVersion(match.Groups[1].Value, out var version))
                {
                    versions.Add(version);
                }
            }

            return [.. versions];
        }

        private void ReadPublicationEvidence()
        {
            if (string.IsNullOrWhiteSpace(options.PublicationEvidence))
            {
                return;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(options.PublicationEvidence));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException($"Publication evidence must be a JSON object: {options.PublicationEvidence}");
            }

            var root = document.RootElement;
            var parsedChannels = new List<string>();
            if (root.TryGetProperty("channels", out var channelsElement) && channelsElement.ValueKind != JsonValueKind.Null)
            {
                IEnumerable<JsonElement> rawChannels = channelsElement.ValueKind == JsonValueKind.Array
                    ? channelsElement.EnumerateArray()
                    : [channelsElement];
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in rawChannels)
                {
                    var text = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var normalized = text.Trim().ToLowerInvariant();
                        if (seen.Add(normalized))
                        {
                            parsedChannels.Add(normalized);
                        }
                    }
                }
            }

            channels = [.. parsedChannels];
            var channelsSource = ReadStringProperty(root, "channels_source");
            if (channels.Length > 0 && string.IsNullOrWhiteSpace(channelsSource))
            {
                throw new InvalidOperationException("Publication evidence that declares channels must cite channels_source.");
            }

            var records = new List<EvidenceRecord>();
            if (root.TryGetProperty("evidence", out var evidenceElement) && evidenceElement.ValueKind != JsonValueKind.Null)
            {
                IEnumerable<JsonElement> entries = evidenceElement.ValueKind == JsonValueKind.Array
                    ? evidenceElement.EnumerateArray()
                    : [evidenceElement];
                foreach (var entry in entries)
                {
                    if (entry.ValueKind == JsonValueKind.Null)
                    {
                        continue;
                    }

                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        throw new InvalidOperationException("Every publication evidence entry needs a semantic version, a channel, and a source.");
                    }

                    var rawVersion = ReadStringProperty(entry, "version") ?? string.Empty;
                    var rawChannel = (ReadStringProperty(entry, "channel") ?? string.Empty).Trim().ToLowerInvariant();
                    var source = ReadStringProperty(entry, "source");
                    if (!TryParseReleaseVersion(rawVersion, out var version) || rawChannel.Length == 0 || string.IsNullOrWhiteSpace(source))
                    {
                        throw new InvalidOperationException("Every publication evidence entry needs a semantic version, a channel, and a source.");
                    }

                    var status = ReadStringProperty(entry, "status") ?? string.Empty;
                    if (status is not ("published" or "prepared" or "unpublished" or "unknown"))
                    {
                        throw new InvalidOperationException($"Unsupported publication evidence status: {status}");
                    }

                    var authority = ReadStringProperty(entry, "authority") ?? string.Empty;
                    if (authority is not ("observed" or "operator"))
                    {
                        throw new InvalidOperationException($"Unsupported publication evidence authority: {authority}. Use observed or operator; repository prose is neither.");
                    }

                    if (rawChannel == "*" && authority != "operator")
                    {
                        throw new InvalidOperationException("Only an operator assertion may cover every channel ('*').");
                    }

                    records.Add(new EvidenceRecord(version.ToString(), rawChannel, status, authority, source));
                }
            }

            suppliedEvidence = [.. records];
        }

        private static string? ReadStringProperty(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        }

        private async Task<GitHubReleaseListing> GetGitHubReleaseListingAsync()
        {
            var url = await InvokeGitAsync(["remote", "get-url", trackingRemote], allowFailure: true);
            var match = url.ExitCode == 0 && url.Lines.Length > 0 ? GitHubRemoteRegex.Match(url.Lines[0]) : null;
            if (match is null || !match.Success)
            {
                return new GitHubReleaseListing($"unsupported provider: remote '{trackingRemote}' is not a github.com repository", []);
            }

            string ghPath;
            try
            {
                ghPath = ExecutableResolver.Resolve("gh");
            }
            catch (FileNotFoundException)
            {
                return new GitHubReleaseListing("tooling unavailable: gh is not installed", []);
            }

            var owner = match.Groups[1].Value;
            var repo = match.Groups[2].Value;
            string[] ghArgs = ["api", "--paginate", $"repos/{owner}/{repo}/releases?per_page=100", "--jq", ".[] | [.tag_name, .draft] | @tsv"];
            var environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GH_PROMPT_DISABLED"] = "1",
                ["GH_NO_UPDATE_NOTIFIER"] = "1",
            };

            progress.Progress("waiting for gh: publication check started | GitHub Releases");
            var result = await RunExternalProcessAsync(ghPath, ghArgs, options.Repository, environment, TimeSpan.FromSeconds(30), token);
            string? failure = null;
            if (result.TimedOut)
            {
                failure = "network: the GitHub lookup timed out after 30 seconds";
            }
            else if (result.DrainFailed)
            {
                failure = "provider error: the GitHub lookup output could not be read";
            }
            else if (result.ExitCode != 0)
            {
                var detail = result.Error;
                if (RateLimitRegex.IsMatch(detail)) failure = "rate limit: GitHub refused the lookup";
                else if (result.ExitCode == 4 || AuthErrorRegex.IsMatch(detail)) failure = "authentication failed: gh is not signed in";
                else if (ForbiddenRegex.IsMatch(detail)) failure = "authorization failed: GitHub denied the lookup";
                else if (NotFoundRegex.IsMatch(detail)) failure = "ambiguous not-found: the repository is missing or not visible to this account";
                else failure = "network or provider error: the GitHub lookup failed";
            }

            var releases = new List<GitHubRelease>();
            if (failure is null)
            {
                foreach (var line in result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var fields = line.Split('\t');
                    if (fields.Length >= 2 && TryParseReleaseVersion(fields[0], out var version))
                    {
                        releases.Add(new GitHubRelease(version, string.Equals(fields[1], "true", StringComparison.Ordinal)));
                    }
                }
            }

            progress.Progress(failure is null
                ? $"publication check finished | {releases.Count} versioned release(s)"
                : $"publication check failed | {failure}");
            return new GitHubReleaseListing(failure, [.. releases]);
        }

        private async Task<PublicationDecision> ResolvePublicationAsync(SemVer version, bool tagged)
        {
            var records = await ReadEvidenceAsync(version, tagged);
            evaluatedEvidence.AddRange(records);
            return Decide(version, records);
        }

        /// <summary>What the release listing, when it was asked for, and the supplied evidence say about one version.</summary>
        private async Task<List<EvidenceRecord>> ReadEvidenceAsync(SemVer version, bool tagged)
        {
            var records = new List<EvidenceRecord>();
            if (options.CheckPublication)
            {
                gitHubListing ??= await GetGitHubReleaseListingAsync();
                var matching = gitHubListing.Releases.Where(r => r.Version.Equals(version)).ToArray();
                string status, source;
                if (gitHubListing.Failure is not null) (status, source) = ("unknown", gitHubListing.Failure);
                else if (matching.Any(r => !r.Draft)) (status, source) = ("published", "non-draft GitHub Release");
                else if (matching.Length > 0) (status, source) = ("prepared", "draft GitHub Release");
                else (status, source) = ("unpublished", "complete GitHub Release listing without this version");
                records.Add(new EvidenceRecord(version.ToString(), "github-release", status, "observed", source));
            }

            records.AddRange(GetSuppliedEvidence(version, tagged));
            return records;
        }

        private EvidenceRecord[] GetSuppliedEvidence(SemVer version, bool tagged)
        {
            var supplied = suppliedEvidence.Where(record => record.Version == version.ToString());
            return tagged && channels.Contains("git-tag", StringComparer.Ordinal)
                ? [new EvidenceRecord(version.ToString(), "git-tag", "published", "observed", "the repository policy defines the tag as its publication boundary"), .. supplied]
                : [.. supplied];
        }

        private PublicationDecision Decide(SemVer version, IReadOnlyCollection<EvidenceRecord> records)
        {
            var published = records.Where(r => r.Status == "published").ToArray();
            var negative = records.Where(r => r.Status is "prepared" or "unpublished").ToArray();
            foreach (var positive in published)
            {
                if (negative.Any(n => n.Channel == positive.Channel || n.Channel == "*" || positive.Channel == "*"))
                {
                    return new PublicationDecision("unknown", $"contradictory publication evidence for {version} in channel {positive.Channel}");
                }
            }

            if (published.Length > 0)
            {
                return new PublicationDecision("published", $"{version} is published through {published[0].Channel}");
            }

            var state = negative.Any(r => r.Status == "prepared") ? "prepared" : "unpublished";
            if (negative.Any(r => r.Channel == "*"))
            {
                return new PublicationDecision(state, $"the operator states that {version} is not distributed through any channel");
            }

            if (channels.Length == 0)
            {
                return new PublicationDecision("unknown", $"the complete set of distribution channels for {version} is not established");
            }

            // A channel is settled by the operator, or by observed absence that no other observation puts in doubt.
            var unsettled = new List<string>();
            foreach (var channel in channels)
            {
                var inChannel = records.Where(r => r.Channel == channel).ToArray();
                var negativeInChannel = inChannel.Where(r => r.Status is "prepared" or "unpublished").ToArray();
                var operatorSettled = negativeInChannel.Any(r => r.Authority == "operator");
                var doubt = inChannel.Any(r => r.Status == "unknown");
                if (!operatorSettled && (negativeInChannel.Length == 0 || doubt))
                {
                    unsettled.Add(channel);
                }
            }

            if (unsettled.Count > 0)
            {
                return new PublicationDecision("unknown", $"no conclusive evidence for {version} in channel(s): {string.Join(", ", unsettled)}");
            }

            return new PublicationDecision(state, $"{version} is not distributed through any declared channel ({string.Join(", ", channels)})");
        }

        private async Task<string?> GetLineageProblemAsync(string? boundaryCommit, SemVer? boundaryVersion)
        {
            var insideFilter = new List<string> { $"--merged={headCommit}" };
            if (boundaryCommit is not null)
            {
                insideFilter.Add($"--no-merged={boundaryCommit}");
            }

            insideFilter.Add(TagRefs);
            var insideTags = await GetReleaseTagsAsync([.. insideFilter]);
            var insideNames = insideTags.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            var outsideTarget = targetTags.Where(t => !insideNames.Contains(t.Name)).ToArray();
            if (outsideTarget.Length > 0)
            {
                return $"target tag {outsideTarget[0].Name} is not inside the release scope";
            }

            var supersededNames = supersededTags.Select(t => t.Tag).ToHashSet(StringComparer.Ordinal);
            var foreign = insideTags
                .Where(t => !t.Version.Equals(target!) && !supersededNames.Contains(t.Name))
                .Select(t => t.Name)
                .ToArray();
            if (foreign.Length > 0)
            {
                return $"the scope contains another release tag: {string.Join(", ", foreign)}";
            }

            var settled = boundaryCommit is not null
                ? (await GetChangelogVersionsAsync(boundaryCommit)).ToHashSet()
                : new HashSet<SemVer>();
            var documented = (await GetChangelogVersionsAsync(headCommit))
                .Concat(baseChangelogVersions)
                .Where(v => !v.Equals(target!) && !settled.Contains(v) && (boundaryVersion is null || v.CompareTo(boundaryVersion) > 0))
                .Distinct()
                .OrderBy(v => v)
                .ToArray();
            if (documented.Length > 0)
            {
                return $"CHANGELOG.md documents another release inside the scope: {string.Join(", ", documented)}";
            }

            // Without a preceding tag, no publication check has read the listing yet.
            if (options.CheckPublication)
            {
                gitHubListing ??= await GetGitHubReleaseListingAsync();
                var localVersions = (await GetReleaseTagsAsync([TagRefs])).Select(t => t.Version).ToHashSet();
                var untagged = gitHubListing.Releases
                    .Where(r => !r.Draft && r.Version.CompareTo(target!) < 0
                        && (boundaryVersion is null || r.Version.CompareTo(boundaryVersion) > 0)
                        && !localVersions.Contains(r.Version))
                    .Select(r => r.Version.ToString())
                    .ToArray();
                if (untagged.Length > 0)
                {
                    return $"published releases have no local tag: {string.Join(", ", untagged)}";
                }
            }

            return null;
        }

        /// <summary>
        /// Checks that no history is missing after <paramref name="commit"/>. A shallow clone cuts parents away, so a commit
        /// without parents after it marks a cut inside the release. A cut behind it hides nothing of the release.
        /// </summary>
        private async Task<bool> IsHistoryCompleteAsync(string? commit) =>
            (await InvokeGitAsync(["rev-parse", "--is-shallow-repository"])).Lines.FirstOrDefault() != "true"
            || (commit is not null && (await InvokeGitAsync(["rev-list", "--max-parents=0", headCommit, $"^{commit}"])).Lines.Length == 0);

        private async Task<Boundary> ResolveReleaseBoundaryAsync()
        {
            const string chooseBase = "Fetch missing release tags, or pass -BaseRef with the preceding release.";
            var shallow = new Boundary(null, null, null, null, null,
                Problem: "the clone is shallow, so the complete release history is not available",
                RequiredInput: "Provide a complete clone.",
                Fatal: true);
            var mergedTags = await GetReleaseTagsAsync([$"--merged={headCommit}", TagRefs]);
            if (!await IsHistoryCompleteAsync(mergedTags.Where(t => t.Version.CompareTo(target!) < 0).MaxBy(t => t.Version)?.Commit))
            {
                return shallow;
            }

            var mergedNames = mergedTags.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            var divergent = targetTags.Where(t => !mergedNames.Contains(t.Name)).ToArray();
            if (divergent.Length > 0)
            {
                return new Boundary(null, null, null, null, null,
                    Problem: $"target tag {divergent[0].Name} is not an ancestor of {options.HeadRef}",
                    RequiredInput: "Check out the branch that contains the tagged revision.",
                    Fatal: true);
            }

            Boundary? boundary = null;
            var precedingGroups = mergedTags
                .Where(t => t.Version.CompareTo(target!) < 0)
                .GroupBy(t => t.Version)
                .OrderByDescending(g => g.Key)
                .ToArray();

            foreach (var group in precedingGroups)
            {
                var tags = group.ToArray();
                var candidate = tags[0];
                if (tags.Select(t => t.Commit).Distinct(StringComparer.Ordinal).Count() > 1)
                {
                    return new Boundary(null, null, null, null, null,
                        Problem: $"tags for {candidate.Version} identify different commits",
                        RequiredInput: chooseBase,
                        Fatal: false);
                }

                var publication = await ResolvePublicationAsync(candidate.Version, tagged: true);
                if (publication.State == "unknown")
                {
                    return new Boundary(null, null, null, null, null,
                        Problem: $"the preceding release boundary is unclear: {publication.Reason}",
                        RequiredInput: $"Provide publication evidence for {candidate.Version}, or pass -BaseRef with the preceding release.",
                        Fatal: false);
                }

                if (publication.State == "published")
                {
                    if (string.IsNullOrEmpty(target!.PreRelease) && candidate.Version.ToString().StartsWith($"{target}-", StringComparison.Ordinal))
                    {
                        return new Boundary(null, null, null, null, null,
                            Problem: $"prerelease {candidate.Version} of the target is published",
                            RequiredInput: "State whether the entry starts after that prerelease or after the previous stable release, and pass it as -BaseRef.",
                            Fatal: false);
                    }

                    boundary = new Boundary(candidate.Name, candidate.Commit, candidate.Commit, "published-tag", candidate.Version, null, null, false);
                    break;
                }

                foreach (var tag in tags)
                {
                    supersededTags.Add(new SupersededTag(tag.Name, tag.Commit, "unpublished preceding tag"));
                }
            }

            // Unpublished tags move the boundary back, possibly behind a cut.
            if (!await IsHistoryCompleteAsync(boundary?.Commit))
            {
                return shallow;
            }

            if (boundary is null)
            {
                var roots = (await InvokeGitAsync(["rev-list", "--max-parents=0", headCommit])).Lines;
                if (roots.Length != 1)
                {
                    return new Boundary(null, null, null, null, null,
                        Problem: $"the history has {roots.Length} root commits and no preceding published release",
                        RequiredInput: "Pass -BaseRef with the initial baseline of this release.",
                        Fatal: false);
                }

                // An empty seed commit is a baseline. A root commit with content is part of the first release.
                var emptyTree = (await InvokeGitAsync(["hash-object", "-t", "tree", "--stdin"])).Lines[0];
                var rootTree = (await InvokeGitAsync(["rev-parse", $"{roots[0]}^{{tree}}"])).Lines[0];
                boundary = rootTree == emptyTree
                    ? new Boundary(roots[0], roots[0], roots[0], "empty-root-commit", null, null, null, false)
                    : new Boundary("empty-tree", null, emptyTree, "empty-tree", null, null, null, false);
            }

            var problem = await GetLineageProblemAsync(boundary.Commit, boundary.Version);
            if (problem is not null)
            {
                return new Boundary(null, null, null, null, null, Problem: problem, RequiredInput: chooseBase, Fatal: false);
            }

            return boundary;
        }

        private async Task<string?> GetExplicitBaseProblemAsync()
        {
            if ((await InvokeGitAsync(["merge-base", "--is-ancestor", baseCommit!, headCommit], allowFailure: true)).ExitCode != 0)
            {
                return $"explicit base {baseRef} is not an ancestor of {options.HeadRef}";
            }

            if (!await IsHistoryCompleteAsync(baseCommit))
            {
                return "the clone is shallow, so the complete release history is not available";
            }

            var baseTags = (await GetReleaseTagsAsync([$"--merged={baseCommit}", TagRefs]))
                .Where(t => t.Version.CompareTo(target!) < 0)
                .OrderByDescending(t => t.Version)
                .ToArray();
            var baseVersion = baseTags.Length > 0 ? baseTags[0].Version : null;
            return await GetLineageProblemAsync(baseCommit, baseVersion);
        }

        private async Task<GitResult> InvokeGitAsync(
            string[] arguments,
            bool allowFailure = false,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            var result = await RunExternalProcessAsync(
                gitExecutable,
                ["-C", options.Repository, .. arguments],
                Directory.GetCurrentDirectory(),
                environment,
                TimeSpan.FromSeconds(30),
                token);
            if (result.TimedOut)
            {
                throw new InvalidOperationException($"git {string.Join(' ', arguments)} timed out.");
            }

            if (result.DrainFailed)
            {
                throw new InvalidOperationException($"git {string.Join(' ', arguments)} output could not be read completely.");
            }

            if (result.ExitCode != 0 && !allowFailure)
            {
                var detail = string.Join(Environment.NewLine, new[] { result.Output.TrimEnd(), result.Error.TrimEnd() }.Where(s => s.Length > 0));
                throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed with exit code {result.ExitCode}: {detail}");
            }

            return new GitResult(result.ExitCode ?? 1, SplitLines(result.Output));
        }

        private static string[] SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return [];
            }

            var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (normalized.EndsWith('\n'))
            {
                normalized = normalized[..^1];
            }

            return normalized.Length == 0 ? [] : normalized.Split('\n');
        }

        // The vendored runner owns the process tree, drains both pipes within a bound and reports a lingering descendant.
        private static async Task<ProcessResult> RunExternalProcessAsync(
            string executablePath,
            string[] arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environment,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var startInfo = Git.CreateStartInfo(executablePath, workingDirectory, arguments);
            // History and release listings are decoded leniently: an undecodable byte must not fail the resolution.
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            foreach (var (key, value) in environment ?? new Dictionary<string, string>())
            {
                startInfo.Environment[key] = value;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                var result = await Git.RunProcessAsync(startInfo, deadline.Token);
                return new ProcessResult(result.Code, result.Output, result.Error, TimedOut: false, DrainFailed: false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ProcessResult(null, string.Empty, string.Empty, TimedOut: true, DrainFailed: false);
            }
            catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException)
            {
                // Output that could not be read is not empty output: an empty listing counts as publication evidence.
                return new ProcessResult(null, string.Empty, string.Empty, TimedOut: false, DrainFailed: true);
            }
        }

        private static bool TryParseReleaseVersion(string? text, out SemVer version)
        {
            version = null!;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            var match = ReleaseVersionRegex.Match(text);
            return match.Success && SemVer.TryParse(match.Groups[1].Value, out version);
        }
    }

    private sealed class SemVer : IComparable<SemVer>, IEquatable<SemVer>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public string? PreRelease { get; }
        private readonly string[] preReleaseParts;

        private SemVer(int major, int minor, int patch, string? preRelease, string[] preReleaseParts)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            PreRelease = preRelease;
            this.preReleaseParts = preReleaseParts;
        }

        public static bool TryParse(string value, out SemVer result)
        {
            result = null!;
            var dash = value.IndexOf('-');
            var core = dash >= 0 ? value[..dash] : value;
            var pre = dash >= 0 ? value[(dash + 1)..] : null;
            var coreParts = core.Split('.');
            if (coreParts.Length != 3
                || !TryParseCoreComponent(coreParts[0], out var major)
                || !TryParseCoreComponent(coreParts[1], out var minor)
                || !TryParseCoreComponent(coreParts[2], out var patch))
            {
                return false;
            }

            string[] preParts = [];
            if (pre is not null)
            {
                if (pre.Length == 0)
                {
                    return false;
                }

                preParts = pre.Split('.');
                foreach (var part in preParts)
                {
                    if (part.Length == 0 || (IsAllDigits(part) && part.Length > 1 && part[0] == '0'))
                    {
                        return false;
                    }
                }
            }

            result = new SemVer(major, minor, patch, pre, preParts);
            return true;
        }

        private static bool TryParseCoreComponent(string text, out int number)
        {
            number = 0;
            if (text.Length == 0 || (text.Length > 1 && text[0] == '0'))
            {
                return false;
            }

            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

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

        public int CompareTo(SemVer? other)
        {
            if (other is null) return 1;
            var cmp = Major.CompareTo(other.Major);
            if (cmp != 0) return cmp;
            cmp = Minor.CompareTo(other.Minor);
            if (cmp != 0) return cmp;
            cmp = Patch.CompareTo(other.Patch);
            if (cmp != 0) return cmp;

            if (PreRelease is null && other.PreRelease is null) return 0;
            if (PreRelease is null) return 1;
            if (other.PreRelease is null) return -1;

            var count = Math.Min(preReleaseParts.Length, other.preReleaseParts.Length);
            for (var index = 0; index < count; index++)
            {
                var left = preReleaseParts[index];
                var right = other.preReleaseParts[index];
                var leftNum = IsAllDigits(left);
                var rightNum = IsAllDigits(right);
                if (leftNum && rightNum)
                {
                    cmp = BigInteger.Parse(left, CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(right, CultureInfo.InvariantCulture));
                }
                else if (leftNum != rightNum)
                {
                    cmp = leftNum ? -1 : 1;
                }
                else
                {
                    cmp = string.CompareOrdinal(left, right);
                }

                if (cmp != 0) return cmp;
            }

            return preReleaseParts.Length.CompareTo(other.preReleaseParts.Length);
        }

        public bool Equals(SemVer? other) => other is not null && CompareTo(other) == 0;
        public override bool Equals(object? obj) => obj is SemVer other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, PreRelease);
        public override string ToString() => PreRelease is null
            ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}")
            : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-{PreRelease}");
    }

    private sealed record GitResult(int ExitCode, string[] Lines);
    private sealed record ProcessResult(int? ExitCode, string Output, string Error, bool TimedOut, bool DrainFailed);
    private sealed record ReleaseTag(string Name, SemVer Version, string Commit);
    private sealed record GitHubRelease(SemVer Version, bool Draft);
    private sealed record GitHubReleaseListing(string? Failure, GitHubRelease[] Releases);
    private sealed record PublicationDecision(string State, string Reason);
    private sealed record Boundary(string? Ref, string? Commit, string? MergeBase, string? Source, SemVer? Version, string? Problem, string? RequiredInput, bool Fatal, string? State = null);
    private sealed record MergedIntent(SemVer Version, string Commit);

    private sealed record IntentRecord(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("commit")] string Commit);

    private sealed record SupersededTag(
        [property: JsonPropertyName("tag")] string Tag,
        [property: JsonPropertyName("commit")] string Commit,
        [property: JsonPropertyName("reason")] string Reason);

    private sealed record EvidenceRecord(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("channel")] string Channel,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("authority")] string Authority,
        [property: JsonPropertyName("source")] string Source);

    private sealed record ScopeOutput(
        [property: JsonPropertyName("comparison_ref")] string ComparisonRef,
        [property: JsonPropertyName("comparison_commit")] string? ComparisonCommit,
        [property: JsonPropertyName("head_ref")] string HeadRef,
        [property: JsonPropertyName("head_commit")] string HeadCommit,
        [property: JsonPropertyName("merge_base")] string? MergeBase,
        [property: JsonPropertyName("history_range")] string? HistoryRange,
        [property: JsonPropertyName("diff_range")] string? DiffRange,
        [property: JsonPropertyName("excluded_boundary_commit")] string? ExcludedBoundaryCommit,
        [property: JsonPropertyName("selected_commit_count")] int SelectedCommitCount,
        [property: JsonPropertyName("selected_commits")] string[] SelectedCommits,
        [property: JsonPropertyName("base_history_bleed")] bool? BaseHistoryBleed,
        [property: JsonPropertyName("target_version")] string? TargetVersion,
        [property: JsonPropertyName("version_source")] string? VersionSource,
        [property: JsonPropertyName("release_intents")] IntentRecord[] ReleaseIntents,
        [property: JsonPropertyName("version_transition")] VersionTransition? VersionTransition,
        [property: JsonPropertyName("release_state")] string? ReleaseState,
        [property: JsonPropertyName("scope_mode")] string? ScopeMode,
        [property: JsonPropertyName("scope_status")] string ScopeStatus,
        [property: JsonPropertyName("base_source")] string BaseSource,
        [property: JsonPropertyName("complete_history_range")] string? CompleteHistoryRange,
        [property: JsonPropertyName("superseded_tags")] SupersededTag[] SupersededTags,
        [property: JsonPropertyName("publication_evidence")] EvidenceRecord[] PublicationEvidence,
        [property: JsonPropertyName("decision_reason")] string DecisionReason,
        [property: JsonPropertyName("required_input")] string? RequiredInput);
}
