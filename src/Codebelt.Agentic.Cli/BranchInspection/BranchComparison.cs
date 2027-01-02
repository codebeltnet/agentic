using System.Globalization;
using System.Text;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.BranchInspection;

/// <summary>A comparison that cannot be established. An empty comparison is a result, never one of these.</summary>
/// <param name="reason">A stable identifier that callers can test, such as <c>base-unavailable</c>.</param>
internal sealed class ComparisonException(string reason, string message) : InvalidOperationException(message)
{
    public string Reason { get; } = reason;
}

/// <summary>Two committed states of a repository that an inspection compares. Everything Git reads afterwards takes the two commit IDs, so a moving branch cannot change the evidence.</summary>
/// <param name="Mode">
/// <c>branch</c> compares the merge base of a base branch with the head, <c>range</c> an ancestor with its descendant, and
/// <c>endpoints</c> exactly the two named states, also when they have diverged.
/// </param>
/// <param name="From">The commit that the comparison starts from: the merge base for a branch, otherwise the named start.</param>
internal sealed record BranchComparison(string Mode, string BaseRef, string BaseTip, string HeadRef, string From, string To, string? MergeBase, string? Warning = null, bool OnBaseBranch = false)
{
    /// <summary>The options that make <c>diff</c> read this comparison.</summary>
    public string DiffArguments => Mode == "endpoints" ? $"--from {From} --to {To}" : $"--range {From}..{To}";
}

/// <summary>
/// Resolves what a branch contributes, or another comparison that was asked for, and reads its evidence. It only reads the local
/// repository and never contacts a remote. Release scopes and hosted pull requests have rules of their own and resolvers of their own.
/// </summary>
internal sealed class BranchComparisonReader(string directory, CancellationToken token)
{
    private const string Heads = "refs/heads/";
    private const string Remotes = "refs/remotes/";
    private const string SectionStart = "diff --git ";

    /// <summary>Resolves the one comparison that the options <c>base</c>, <c>head</c>, <c>range</c>, <c>from</c> and <c>to</c> describe.</summary>
    /// <param name="pinned">Accepts only full commit IDs, so that evidence is read for the comparison that was inspected.</param>
    public async Task<BranchComparison> ResolveAsync(CommandArguments options, bool pinned = false)
    {
        var (from, to, range) = (options.Single("from"), options.Single("to"), options.Single("range"));
        var isBranch = options.Single("base") is not null || options.Single("head") is not null;
        if ((isBranch ? 1 : 0) + (range is null ? 0 : 1) + (from is null && to is null ? 0 : 1) > 1)
        {
            throw new UsageException("Choose one comparison: --base and --head, --range, or --from and --to.");
        }

        if (from is not null || to is not null)
        {
            if (from is null || to is null) throw new UsageException("--from and --to belong together.");
            return await CompareEndpointsAsync(from, to, pinned);
        }

        if (range is null)
        {
            return pinned
                ? throw new UsageException("Name the comparison with the diffArguments that scope printed.")
                : await CompareBranchAsync(options.Single("base"), options.Single("head"));
        }

        var symmetric = range.Contains("...", StringComparison.Ordinal);
        var ends = range.Split(symmetric ? "..." : "..", 2);
        if (ends.Length != 2) throw new UsageException("--range needs two revisions, such as A..B.");
        var (start, end) = (ends[0].Length == 0 ? "HEAD" : ends[0], ends[1].Length == 0 ? "HEAD" : ends[1]);
        if (!symmetric) return await CompareRangeAsync(start, end, pinned);
        // Git defines A...B as what B changed since it parted from A, which is the branch comparison.
        return pinned ? throw new UsageException("diff reads A..B only.") : await CompareBranchAsync(start, end);
    }

    /// <summary>How many commits only the head and only the base have.</summary>
    public async Task<(int Ahead, int Behind)> CountCommitsAsync(BranchComparison scope)
    {
        var counts = (await GitAsync("rev-list", "--left-right", "--count", $"{scope.BaseTip}...{scope.To}")).Trim().Split('\t');
        return (int.Parse(counts[1], CultureInfo.InvariantCulture), int.Parse(counts[0], CultureInfo.InvariantCulture));
    }

    public async Task<bool> IsShallowAsync() => (await GitAsync("rev-parse", "--is-shallow-repository")).Trim() == "true";

    /// <summary>Every changed path, in the order in which Git prints the diff.</summary>
    public async Task<IReadOnlyList<ChangedFile>> ReadInventoryAsync(BranchComparison scope) =>
        ChangedFile.Parse(await CompareTreesAsync(scope, "--raw", "--numstat", "-z"));

    /// <summary>
    /// The raw diff of <paramref name="paths"/>, or of every path when there are none. The whole comparison is always computed and
    /// then cut, because Git limited to some paths reports a rename or copy without its source as a new file.
    /// </summary>
    public async Task<(string Patch, int Files, int TotalFiles)> ReadPatchAsync(BranchComparison scope, IReadOnlyList<string> paths)
    {
        var inventory = await ReadInventoryAsync(scope);
        var patch = await CompareTreesAsync(scope, "--patch");
        if (paths.Count == 0) return (patch, inventory.Count, inventory.Count);

        var selected = new HashSet<int>();
        foreach (var path in paths)
        {
            var matches = Enumerable.Range(0, inventory.Count).Where(index => inventory[index].Path == path).ToArray();
            // Otherwise a former path, or a directory, which also covers what was moved out of it.
            if (matches.Length == 0) matches = [.. Enumerable.Range(0, inventory.Count).Where(index => Covers(path, inventory[index].Path) || Covers(path, inventory[index].OldPath))];
            if (matches.Length == 0) throw new ComparisonException("path-not-changed", $"Nothing changed at '{path}' in this comparison. Use a path, or a directory of paths, as scope lists them.");
            selected.UnionWith(matches);
        }

        var starts = FindSections(patch);
        // Git prints a changed file type, such as a file that became a symbolic link, as a deletion and an addition.
        var sections = inventory.SelectMany((file, index) => Enumerable.Repeat(index, file.Status[0] == 'T' ? 2 : 1)).ToArray();
        if (starts.Count != sections.Length) throw new InvalidOperationException($"Git printed {starts.Count} diffs for {sections.Length} expected. Read the diff without --path.");
        var text = new StringBuilder();
        for (var section = 0; section < sections.Length; section++)
        {
            if (!selected.Contains(sections[section])) continue;
            var end = section + 1 < starts.Count ? starts[section + 1] : patch.Length;
            text.Append(patch, starts[section], end - starts[section]);
        }

        return (text.ToString(), selected.Count, inventory.Count);

        static bool Covers(string path, string? changed) => changed == path || changed?.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal) == true;
    }

    /// <summary>Content lines start with a space, a sign or a backslash, so only a header can start a line with this text.</summary>
    private static List<int> FindSections(string patch)
    {
        var starts = new List<int>();
        for (var line = 0; line >= 0 && line < patch.Length;)
        {
            if (string.CompareOrdinal(patch, line, SectionStart, 0, SectionStart.Length) == 0) starts.Add(line);
            var next = patch.IndexOf('\n', line);
            line = next < 0 ? -1 : next + 1;
        }

        return starts;
    }

    private async Task<BranchComparison> CompareBranchAsync(string? baseName, string? headName)
    {
        var headRef = headName ?? await ReadCurrentBranchAsync();
        var to = await ResolveCommitAsync(headName ?? "HEAD", "revision-unavailable");
        var (baseRef, revision, tip) = baseName is null
            ? await FindBaseAsync(headRef, to)
            : (baseName, baseName, await ResolveCommitAsync(baseName, "base-unavailable"));
        var mergeBase = await FindMergeBaseAsync(baseRef, tip, headRef, to);
        return new("branch", baseRef, tip, headRef, mergeBase, to, mergeBase, await DescribeStaleBaseAsync(baseRef, revision, mergeBase, to),
            OnBaseBranch: headRef == baseRef || headRef == baseRef[(baseRef.IndexOf('/') + 1)..]);
    }

    private async Task<BranchComparison> CompareRangeAsync(string start, string end, bool pinned)
    {
        var (from, to) = (await ResolveEndpointAsync(start, pinned), await ResolveEndpointAsync(end, pinned));
        var ancestry = await TryGitAsync("merge-base", "--is-ancestor", from, to);
        return ancestry.Code switch
        {
            0 => new("range", start, from, end, from, to, from),
            1 => throw new ComparisonException("diverged-range", $"'{start}' is not an ancestor of '{end}', so their difference also holds the inverse of what only '{start}' has. For what '{end}' contributes, use --base {start} --head {end}. Only to compare the two states literally, use --from {start} --to {end}."),
            _ => throw Failure("merge-base", ancestry),
        };
    }

    private async Task<BranchComparison> CompareEndpointsAsync(string start, string end, bool pinned)
    {
        var (from, to) = (await ResolveEndpointAsync(start, pinned), await ResolveEndpointAsync(end, pinned));
        var bases = await ReadMergeBasesAsync(from, to);
        return new("endpoints", start, from, end, from, to, bases.Length == 1 ? bases[0] : null);
    }

    /// <summary>
    /// The integration branch when nobody names one: the default branch of the canonical remote, or a local main or master. What the
    /// comparison with it contains plays no part, because an empty one is an answer. Nor does the tracking branch of the head, which
    /// only proves that the head was pushed.
    /// </summary>
    private async Task<(string Name, string Revision, string Tip)> FindBaseAsync(string headRef, string to)
    {
        var defaults = await ReadDefaultBranchesAsync();
        var revision = await ChooseRemoteBranchAsync(defaults.Remotes, headRef, to) ?? defaults.Local
            ?? throw new ComparisonException("base-unavailable", "No integration branch exists here: looked for HEAD, main and master of the remotes, and for a local main and master. Name one with --base.");
        return (ShortName(revision), revision, await ResolveCommitAsync(revision, "base-unavailable"));
    }

    /// <summary>The full name of the default branch of every remote that has one here, and of a local main or master.</summary>
    public async Task<(IReadOnlyDictionary<string, string> Remotes, string? Local)> ReadDefaultBranchesAsync()
    {
        var refs = (await GitAsync("for-each-ref", "--format=%(refname)%00%(symref)", Remotes + "*/HEAD", Remotes + "*/main", Remotes + "*/master", Heads + "main", Heads + "master"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r').Split('\0')).ToDictionary(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        var remotes = refs.Keys.Where(name => name.StartsWith(Remotes, StringComparison.Ordinal)).Select(name => name.Split('/')[2]).Distinct(StringComparer.Ordinal)
            .ToDictionary(remote => remote, remote => Find($"{Remotes}{remote}/HEAD", $"{Remotes}{remote}/main", $"{Remotes}{remote}/master")!, StringComparer.Ordinal);
        return (remotes, Find(Heads + "main", Heads + "master"));

        string? Find(params string[] candidates)
        {
            var found = candidates.FirstOrDefault(refs.ContainsKey);
            return found is not null && refs[found].Length > 0 ? refs[found] : found;
        }
    }

    /// <summary>The remote that <c>gh repo set-default</c>, or cloning a fork with gh, recorded as the canonical repository.</summary>
    public async Task<string?> ReadRecordedRemoteAsync()
    {
        var line = (await TryGitAsync("config", "--get-regexp", @"^remote\..*\.gh-resolved$")).Output.Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => line.EndsWith(" base", StringComparison.Ordinal));
        return line?["remote.".Length..line.LastIndexOf('.')];
    }

    /// <summary>
    /// Whether <paramref name="revision"/> contains commits that <paramref name="branch"/> has and <paramref name="other"/> lacks.
    /// Compared with <paramref name="other"/>, they look like work of <paramref name="revision"/>.
    /// </summary>
    public async Task<bool> ContainsWorkOfAsync(string revision, string branch, string other)
    {
        var shared = await ReadMergeBasesAsync(branch, revision);
        return shared.Length > 0 && (await GitAsync(["rev-list", "--max-count=1", .. shared, "--not", other, "--"])).Trim().Length > 0;
    }

    public static string ShortName(string branch) => branch.StartsWith(Heads, StringComparison.Ordinal) ? branch[Heads.Length..] : branch[Remotes.Length..];

    /// <summary>Picks the remote that contributions go to. In a fork that is usually <c>upstream</c>, and <c>origin</c> is a copy that can be outdated.</summary>
    private async Task<string?> ChooseRemoteBranchAsync(IReadOnlyDictionary<string, string> defaults, string headRef, string to)
    {
        if (await ReadRecordedRemoteAsync() is { } remote && defaults.TryGetValue(remote, out var recorded)) return recorded;
        var (origin, upstream) = (defaults.GetValueOrDefault("origin"), defaults.GetValueOrDefault("upstream"));
        if (origin is null || upstream is null) return origin ?? upstream ?? (defaults.Count == 1 ? defaults.Values.Single() : null);
        // On the default branch of the fork, origin has only the pushed copy of that branch.
        if (origin == $"{Remotes}origin/{headRef}") return upstream;
        if ((await ReadMergeBasesAsync(upstream, to)).Length == 0) return origin;
        if (!await ContainsWorkOfAsync(to, origin, upstream)) return upstream;
        var (own, canonical) = (ShortName(origin), ShortName(upstream));
        throw new ComparisonException("ambiguous-base", $"'{headRef}' contains commits that '{own}' has and '{canonical}' lacks. Use --base {canonical} when they belong to this contribution, or --base {own} when this repository integrates into its own branch or '{canonical}' is outdated.");
    }

    private async Task<string> FindMergeBaseAsync(string baseRef, string tip, string headRef, string to)
    {
        var bases = await ReadMergeBasesAsync(tip, to);
        if (bases.Length == 1) return bases[0];
        if (bases.Length > 1)
        {
            throw new ComparisonException("ambiguous-merge-base", $"'{baseRef}' and '{headRef}' were merged into each other and have {bases.Length} merge bases, so none separates their changes: {string.Join(", ", bases)}. Compare one of them with --range <merge-base>..{to}.");
        }

        var cause = await IsShallowAsync() ? "This clone is shallow, so the history that connects them may be missing." : "Their histories are unrelated.";
        throw new ComparisonException("no-merge-base", $"'{baseRef}' and '{headRef}' have no common commit. {cause}");
    }

    private async Task<string[]> ReadMergeBasesAsync(string left, string right)
    {
        var result = await TryGitAsync("merge-base", "--all", left, right);
        return result.Code is 0 or 1 ? result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : throw Failure("merge-base", result);
    }

    /// <summary>A local base branch that was not updated lacks commits that the head already got from its upstream, which then look like work of the head.</summary>
    private async Task<string?> DescribeStaleBaseAsync(string baseRef, string revision, string mergeBase, string to)
    {
        var upstream = await TryGitAsync("rev-parse", "--verify", "--quiet", $"{revision}@{{upstream}}^{{commit}}");
        if (upstream.Code != 0) return null;
        var bases = await ReadMergeBasesAsync(upstream.Output.Trim(), to);
        if (bases.Length != 1 || bases[0] == mergeBase || (await TryGitAsync("merge-base", "--is-ancestor", mergeBase, bases[0])).Code != 0) return null;
        var name = (await GitAsync("rev-parse", "--abbrev-ref", $"{revision}@{{upstream}}")).Trim();
        return $"'{baseRef}' is behind '{name}', and this comparison includes commits that '{name}' already has. Use --base {name} unless the outdated '{baseRef}' itself was asked for.";
    }

    private async Task<string> ReadCurrentBranchAsync()
    {
        var symbolic = await TryGitAsync("symbolic-ref", "--quiet", "--short", "HEAD");
        return symbolic.Code == 0 ? symbolic.Output.Trim() : "HEAD";
    }

    private async Task<string> ResolveEndpointAsync(string revision, bool pinned)
    {
        var commit = await ResolveCommitAsync(revision, "revision-unavailable");
        return !pinned || commit == revision ? commit : throw new UsageException($"'{revision}' can move. diff takes the full commit IDs in the diffArguments that scope printed.");
    }

    private async Task<string> ResolveCommitAsync(string revision, string reason)
    {
        if (revision.Length == 0 || revision[0] == '-') throw new UsageException($"'{revision}' is not a revision.");
        var result = await TryGitAsync("rev-parse", "--verify", $"{revision}^{{commit}}");
        // Git resolves a name that is both a branch and a tag to the tag and only warns.
        if (result.Error.Contains("is ambiguous", StringComparison.Ordinal)) throw new ComparisonException("ambiguous-revision", $"'{revision}' names more than one object. Use a full name such as refs/heads/{revision}.");
        return result.Code == 0 ? result.Output.Trim() : throw new ComparisonException(reason, $"'{revision}' is not a commit in this repository: {result.Error.Trim()}");
    }

    /// <summary>The plumbing command, because configuration such as <c>diff.noprefix</c> or <c>diff.relative</c> changes what <c>git diff</c> prints.</summary>
    private Task<string> CompareTreesAsync(BranchComparison scope, params string[] output) =>
        GitAsync(["diff-tree", "-r", "-M", "-C", "--no-ext-diff", "--no-textconv", "--ignore-submodules=none", .. output, scope.From, scope.To, "--"]);

    private async Task<string> GitAsync(params string[] arguments)
    {
        var result = await TryGitAsync(arguments);
        return result.Code == 0 ? result.Output : throw Failure(arguments[0], result);
    }

    private Task<Git.Result> TryGitAsync(params string[] arguments)
    {
        var startInfo = Git.CreateStartInfo("git", directory, ["--no-pager", "--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false", "-c", "core.quotePath=false", "-c", "core.warnAmbiguousRefs=true", .. arguments]);
        // Changed files can hold any bytes, so invalid UTF-8 must not stop the inspection as it does in Git.RunAsync.
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        Git.ClearRepositoryContext(startInfo);
        startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["LC_ALL"] = "C";
        return Git.RunProcessAsync(startInfo, token);
    }

    private static InvalidOperationException Failure(string command, Git.Result result) => new($"git {command} exited {result.Code}: {result.Error.Trim()}");
}
