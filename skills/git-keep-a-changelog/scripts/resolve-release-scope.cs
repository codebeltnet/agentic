#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include ProgressFile.cs
#:include VersionTransition.cs

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Agentic.Changelog;
using Agentic.Evals;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

return await ReleaseScopeApp.RunAsync(args);

internal static class ReleaseScopeApp
{
    private const string SemanticVersionPattern = @"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?";
    private static readonly Regex ReleaseVersionRegex = new($@"^v?({SemanticVersionPattern})(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex BranchVersionRegex = new($@"^refs/(?:heads|remotes/[^/]+)/v?({SemanticVersionPattern})(?:/|$)", RegexOptions.CultureInvariant);
    private static readonly Regex ChangelogHeadingRegex = new($@"^##\s+\[?v?({SemanticVersionPattern})(?:\+[0-9A-Za-z.-]+)?(?=\]|\s|$)", RegexOptions.CultureInvariant);
    private static readonly Regex GitHubRemoteRegex = new(@"^(?:https://(?:[^@/]+@)?|ssh://git@|git@)github\.com[:/]([^/]+)/(.+?)(?:\.git)?/?$", RegexOptions.CultureInvariant);
    private static readonly Regex RateLimitRegex = new(@"rate limit|HTTP 429", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AuthErrorRegex = new(@"HTTP 401|gh auth login", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ForbiddenRegex = new(@"HTTP 403", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NotFoundRegex = new(@"HTTP 404", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static async Task<int> RunAsync(string[] args)
    {
        Options options;
        try
        {
            options = ParseArgs(args);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }

        if (options.ShowHelp)
        {
            Console.Error.WriteLine("resolve-release-scope [--repository <path>] [--base-ref <ref>] [--head-ref <ref>] [--target-version <version>] [--continue-release] [--publication-evidence <path>] [--check-publication] [--progress-file <path>] [--quiet] [--no-heartbeat]");
            return 0;
        }

        if (!string.IsNullOrWhiteSpace(options.ProgressFile) && !IsReplaceableProgressFile(Path.GetFullPath(options.ProgressFile)))
        {
            Console.Error.WriteLine($"--progress-file '{Path.GetFullPath(options.ProgressFile)}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
            return 1;
        }

        using var progress = new ResolutionProgress(options);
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
            Console.Out.WriteLine(JsonSerializer.Serialize(scope, OutputJsonOptions));
            progress.Finish(exitCode == 0 ? "succeeded" : "failed", exitCode, $"{scope.ScopeStatus} | {scope.DecisionReason}");
            return exitCode;
        }
        catch (OperationCanceledException)
        {
            var cancelled = Volatile.Read(ref interrupted);
            progress.Finish(cancelled ? "cancelled" : "failed", 1, cancelled ? "cancelled" : "timed out after 2 minutes");
            return 1;
        }
        catch (Exception exception)
        {
            progress.Finish("failed", 1, exception.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static Options ParseArgs(string[] args)
    {
        var repository = ".";
        string? baseRef = null;
        var headRef = "HEAD";
        string? targetVersion = null;
        var continueRelease = false;
        string? publicationEvidence = null;
        var checkPublication = false;
        string? progressFile = null;
        var quiet = false;
        var noHeartbeat = false;
        var showHelp = false;

        for (var index = 0; index < args.Length; index++)
        {
            var arg = ToLongOption(args[index]);
            switch (arg)
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
                case "--repository":
                    repository = NextValue(args, ref index, arg);
                    break;
                case "--base-ref":
                    baseRef = NextValue(args, ref index, arg);
                    break;
                case "--head-ref":
                    headRef = NextValue(args, ref index, arg);
                    break;
                case "--target-version":
                    targetVersion = NextValue(args, ref index, arg);
                    break;
                case "--continue-release":
                    continueRelease = true;
                    break;
                case "--publication-evidence":
                    publicationEvidence = NextValue(args, ref index, arg);
                    break;
                case "--check-publication":
                    checkPublication = true;
                    break;
                case "--progress-file":
                    progressFile = NextValue(args, ref index, arg);
                    break;
                case "--quiet":
                    quiet = true;
                    break;
                case "--no-heartbeat":
                    noHeartbeat = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {arg}");
            }
        }

        return new Options(repository, baseRef, headRef, targetVersion, continueRelease, publicationEvidence, checkPublication, progressFile, quiet, noHeartbeat || quiet, showHelp);
    }

    // PowerShell-style names such as -BaseRef still work, so instructions written for the former PowerShell entry point keep working.
    private static string ToLongOption(string arg) =>
        arg.Length > 2 && arg[0] == '-' && char.IsAsciiLetterUpper(arg[1])
            ? "--" + Regex.Replace(arg[1..], "(?<!^)([A-Z])", "-$1", RegexOptions.CultureInvariant).ToLowerInvariant()
            : arg;

    private static string NextValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value for {option}");
        }

        return args[++index];
    }

    private static bool IsReplaceableProgressFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0)
            {
                return true;
            }

            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.String
                && schema.GetString() == ProgressFile.Schema;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private sealed record Options(
        string Repository,
        string? BaseRef,
        string HeadRef,
        string? TargetVersion,
        bool ContinueRelease,
        string? PublicationEvidence,
        bool CheckPublication,
        string? ProgressFile,
        bool Quiet,
        bool NoHeartbeat,
        bool ShowHelp);

    /// <summary>Reports one resolution from its first step to its terminal state, on stderr and in the progress file.</summary>
    private sealed class ResolutionProgress : IDisposable
    {
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);
        private readonly Options options;
        private readonly Stopwatch watch = Stopwatch.StartNew();
        private readonly Lock gate = new();
        private readonly ProgressFile file;
        private readonly Timer heartbeat;
        private string step = "reading Git history";
        private double stepStarted;
        private bool finished;

        public ResolutionProgress(Options options)
        {
            this.options = options;
            var path = string.IsNullOrWhiteSpace(options.ProgressFile)
                ? Path.Combine(Path.GetTempPath(), "git-keep-a-changelog", "progress", $"resolve-release-scope-{Guid.NewGuid():N}.json")
                : Path.GetFullPath(options.ProgressFile);
            file = new ProgressFile(path, "resolve-release-scope", HeartbeatInterval, warning => Write("WARNING", warning));
            if (!options.Quiet)
            {
                Write("START", $"{options.HeadRef} in {Path.GetFullPath(options.Repository)} | progressFile={file.Path}");
            }

            lock (gate)
            {
                Publish("started");
            }

            heartbeat = new Timer(_ => Beat(), null, HeartbeatInterval, HeartbeatInterval);
        }

        public void Step(string name, string lastEvent)
        {
            lock (gate)
            {
                step = name;
                stepStarted = watch.Elapsed.TotalSeconds;
                Publish(lastEvent);
                if (!options.Quiet)
                {
                    Write("PROGRESS", lastEvent);
                }
            }
        }

        public void Finish(string state, int exitCode, string summary)
        {
            lock (gate)
            {
                finished = true;
                file.Terminal(state, new ProgressCounts(1, 1, state == "succeeded" ? 0 : 1, 0, 0), summary, new { exitCode, summary });
                Write(state == "succeeded" ? "COMPLETE" : "FAILED", summary);
            }
        }

        public void Dispose() => heartbeat.Dispose();

        private void Beat()
        {
            lock (gate)
            {
                if (finished)
                {
                    return;
                }

                Publish("heartbeat");
                if (!options.NoHeartbeat)
                {
                    Write("HEARTBEAT", FormattableString.Invariant($"{step} ({watch.Elapsed.TotalSeconds - stepStarted:0.0}s)"));
                }
            }
        }

        private void Publish(string lastEvent) => file.Running(
            new ProgressCounts(1, 0, 0, 1, 0),
            [new ActiveWork(step, Math.Round(watch.Elapsed.TotalSeconds - stepStarted, 1), null)],
            lastEvent);

        private void Write(string kind, string message) =>
            Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s release scope | {message}"));
    }

    private sealed class ScopeResolver(Options options, ResolutionProgress progress, CancellationToken token)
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
                targetTags = await GetReleaseTagsAsync([$"refs/tags/v{target}", $"refs/tags/{target}"]);
                baseChangelogVersions = baseCommit is null ? [] : await GetChangelogVersionsAsync(baseCommit);
                releaseState = "planned";
                decisionReason = $"{target} has no release tag and no entry on {baseRef}; the scope is the history that is unique to {options.HeadRef}";

                // Only a target that already left traces on the shared line can have release content outside the ordinary scope.
                if (options.ContinueRelease || targetTags.Length > 0 || baseChangelogVersions.Contains(target))
                {
                    ReadPublicationEvidence();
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
            foreach (var candidate in candidates)
            {
                if (seen.Add(candidate) && await TestGitRefAsync(candidate))
                {
                    return candidate;
                }
            }

            throw new InvalidOperationException("Unable to resolve a default comparison branch. Pass -BaseRef with the PR target or release base instead of guessing.");
        }

        private static string StripRemotesPrefix(string value) =>
            value.StartsWith("refs/remotes/", StringComparison.Ordinal) ? value["refs/remotes/".Length..] : value;

        private SemVer? ResolveTargetVersion()
        {
            if (!string.IsNullOrWhiteSpace(options.TargetVersion))
            {
                return TryParseReleaseVersion(options.TargetVersion, out var explicitVersion)
                    ? explicitVersion
                    : throw new InvalidOperationException($"TargetVersion is not a semantic version: {options.TargetVersion}");
            }

            var match = BranchVersionRegex.Match(headFullName);
            return match.Success && TryParseReleaseVersion(match.Groups[1].Value, out var branchVersion)
                ? branchVersion
                : null;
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
            var stableTags = (await GetReleaseTagsAsync([$"--merged={headCommit}", "refs/tags"]))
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

                var commit = fields[1] == "commit" ? fields[2] : fields[3] == "commit" ? fields[4] : null;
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

            progress.Step("waiting for gh", "publication check started | GitHub Releases");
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
                failure = RateLimitRegex.IsMatch(detail) ? "rate limit: GitHub refused the lookup"
                    : result.ExitCode == 4 || AuthErrorRegex.IsMatch(detail) ? "authentication failed: gh is not signed in"
                    : ForbiddenRegex.IsMatch(detail) ? "authorization failed: GitHub denied the lookup"
                    : NotFoundRegex.IsMatch(detail) ? "ambiguous not-found: the repository is missing or not visible to this account"
                    : "network or provider error: the GitHub lookup failed";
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

            progress.Step("reading Git history", failure is null
                ? $"publication check finished | {releases.Count} versioned release(s)"
                : $"publication check failed | {failure}");
            return new GitHubReleaseListing(failure, [.. releases]);
        }

        private async Task<PublicationDecision> ResolvePublicationAsync(SemVer version, bool tagged)
        {
            var records = new List<EvidenceRecord>();
            if (options.CheckPublication)
            {
                gitHubListing ??= await GetGitHubReleaseListingAsync();
                var matching = gitHubListing.Releases.Where(r => r.Version.Equals(version)).ToArray();
                var (status, source) = gitHubListing.Failure is not null
                    ? ("unknown", gitHubListing.Failure)
                    : matching.Any(r => !r.Draft) ? ("published", "non-draft GitHub Release")
                    : matching.Length > 0 ? ("prepared", "draft GitHub Release")
                    : ("unpublished", "complete GitHub Release listing without this version");
                records.Add(new EvidenceRecord(version.ToString(), "github-release", status, "observed", source));
            }

            if (tagged && channels.Contains("git-tag", StringComparer.Ordinal))
            {
                records.Add(new EvidenceRecord(version.ToString(), "git-tag", "published", "observed", "the repository policy defines the tag as its publication boundary"));
            }

            foreach (var record in suppliedEvidence.Where(r => r.Version == version.ToString()))
            {
                records.Add(record);
            }

            evaluatedEvidence.AddRange(records);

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

            insideFilter.Add("refs/tags");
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

            if (gitHubListing is not null)
            {
                var localVersions = (await GetReleaseTagsAsync(["refs/tags"])).Select(t => t.Version).ToHashSet();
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

        private async Task<Boundary> ResolveReleaseBoundaryAsync()
        {
            const string chooseBase = "Fetch missing release tags, or pass -BaseRef with the preceding release.";
            if ((await InvokeGitAsync(["rev-parse", "--is-shallow-repository"])).Lines.FirstOrDefault() == "true")
            {
                return new Boundary(null, null, null, null, null,
                    Problem: "the clone is shallow, so the complete release history is not available",
                    RequiredInput: "Provide a complete clone.",
                    Fatal: true);
            }

            var mergedTags = await GetReleaseTagsAsync([$"--merged={headCommit}", "refs/tags"]);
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

            var baseTags = (await GetReleaseTagsAsync([$"--merged={baseCommit}", "refs/tags"]))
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

        private static async Task<ProcessResult> RunExternalProcessAsync(
            string executablePath,
            string[] arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environment,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = Path.GetFullPath(workingDirectory),
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            if (environment is not null)
            {
                foreach (var (key, value) in environment)
                {
                    startInfo.Environment[key] = value;
                }
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(timeout);

            // Windows CreateProcessW cannot launch .cmd/.bat shims directly; PE executables use suspended Job Objects.
            var isBatchScript = OperatingSystem.IsWindows()
                && (executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                    || executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

            if (OperatingSystem.IsWindows() && !isBatchScript)
            {
                using var process = new WindowsOwnedProcess { StartInfo = startInfo };
                process.Start();
                return await CaptureAsync(
                    process.StandardInput,
                    process.StandardOutput,
                    process.StandardError,
                    process.WaitForExitAsync,
                    () => process.ExitCode,
                    () => process.StopOwnedProcesses(5000),
                    linked.Token,
                    cancellationToken);
            }

            using var portable = Process.Start(startInfo) ?? throw new InvalidOperationException($"Failed to start process: {executablePath}");
            return await CaptureAsync(
                portable.StandardInput,
                portable.StandardOutput,
                portable.StandardError,
                portable.WaitForExitAsync,
                () => portable.ExitCode,
                () =>
                {
                    if (!portable.HasExited)
                    {
                        portable.Kill(entireProcessTree: true);
                    }
                },
                linked.Token,
                cancellationToken);
        }

        private static async Task<ProcessResult> CaptureAsync(
            StreamWriter stdin,
            StreamReader stdout,
            StreamReader stderr,
            Func<CancellationToken, Task> waitForExit,
            Func<int> exitCode,
            Action stopTree,
            CancellationToken stopToken,
            CancellationToken callerToken)
        {
            var stdoutPump = Pump(stdout.ReadToEnd);
            var stderrPump = Pump(stderr.ReadToEnd);
            try
            {
                stdin.Close();
            }
            catch (IOException)
            {
            }

            var timedOut = false;
            try
            {
                await waitForExit(stopToken);
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
            {
                timedOut = true;
                stopTree();
            }
            catch
            {
                stopTree();
                throw;
            }

            var allPumps = Task.WhenAll(stdoutPump, stderrPump);
            var completed = await Task.WhenAny(allPumps, Task.Delay(TimeSpan.FromSeconds(5)));
            if (completed != allPumps)
            {
                stopTree();
                return new ProcessResult(timedOut ? null : exitCode(), string.Empty, string.Empty, timedOut, DrainFailed: true);
            }

            // Output that could not be read is not empty output: an empty listing counts as publication evidence.
            var output = await stdoutPump;
            var error = await stderrPump;
            return new ProcessResult(timedOut ? null : exitCode(), output ?? string.Empty, error ?? string.Empty, timedOut, DrainFailed: output is null || error is null);

            static Task<string?> Pump(Func<string> read) => Task.Factory.StartNew<string?>(
                () =>
                {
                    try { return read(); }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException) { return null; }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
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
            ? FormattableString.Invariant($"{Major}.{Minor}.{Patch}")
            : FormattableString.Invariant($"{Major}.{Minor}.{Patch}-{PreRelease}");
    }

    private sealed record GitResult(int ExitCode, string[] Lines);
    private sealed record ProcessResult(int? ExitCode, string Output, string Error, bool TimedOut, bool DrainFailed);
    private sealed record ReleaseTag(string Name, SemVer Version, string Commit);
    private sealed record GitHubRelease(SemVer Version, bool Draft);
    private sealed record GitHubReleaseListing(string? Failure, GitHubRelease[] Releases);
    private sealed record PublicationDecision(string State, string Reason);
    private sealed record Boundary(string? Ref, string? Commit, string? MergeBase, string? Source, SemVer? Version, string? Problem, string? RequiredInput, bool Fatal);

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
