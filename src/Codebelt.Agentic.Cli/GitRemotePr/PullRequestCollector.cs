using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitRemotePr;

/// <summary>Runs Git and the GitHub CLI without prompts. Only stdout is data; stderr is used in failures.</summary>
internal sealed class Tools(string directory, CancellationToken token)
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public async Task<string> GitAsync(params string[] arguments)
    {
        var result = await TryAsync("git", ["-c", "core.fsmonitor=false", .. arguments]);
        return result.Code == 0 ? result.Output : throw Failure("git", arguments[0], result);
    }

    public Task<Git.Result> TryGitAsync(params string[] arguments) => TryAsync("git", arguments);

    public async Task<string> GhAsync(params string[] arguments)
    {
        var result = await TryAsync("gh", arguments);
        return result.Code == 0 ? result.Output : throw Failure("gh", arguments[0], result);
    }

    public Task<Git.Result> TryGhAsync(params string[] arguments) => TryAsync("gh", arguments);

    public async Task<JsonObject> GetAsync(string endpoint)
    {
        var text = await GhAsync("api", endpoint);
        return (string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text)) as JsonObject ?? [];
    }

    public async Task<JsonObject[]> GetPagesAsync(string endpoint)
    {
        var pages = JsonNode.Parse(await GhAsync("api", "--paginate", "--slurp", endpoint)) as JsonArray ?? [];
        return [.. pages.OfType<JsonArray>().SelectMany(page => page.OfType<JsonObject>())];
    }

    public async Task<string?> GetRemoteShaAsync(string remote, string branch)
    {
        var text = await GitAsync("ls-remote", "--heads", remote, $"refs/heads/{branch}");
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = Regex.Match(text, @"^([0-9a-f]{40,64})\s+refs/heads/", RegexOptions.None, RegexTimeout);
        return match.Success ? match.Groups[1].Value : throw new InvalidOperationException($"Cannot parse remote head for {remote}/{branch}.");
    }

    /// <summary>
    /// Why a push would miss the repository that was compared, or <see langword="null"/>. Everything is read through the fetch URL,
    /// but Git pushes to the push URLs. The answer leaves the URL out, because it can hold credentials.
    /// </summary>
    public async Task<string?> FindPushIssueAsync(string remote, string repository)
    {
        var fetch = (await GitAsync("remote", "get-url", remote)).Trim();
        var push = await GitAsync("remote", "get-url", "--push", "--all", remote);
        return push.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).All(url => url == fetch || repository.Equals(PullRequestRules.GetPushRepository(url), StringComparison.OrdinalIgnoreCase))
            ? null
            : $"Remote '{remote}' reads from {repository} but pushes to another location. Correct its push URL (remote.{remote}.pushurl or url.*.pushInsteadOf) before retrying.";
    }

    /// <summary>Checked for an authorized push alone, because nothing else goes to the push URL.</summary>
    public async Task AssertPushTargetAsync(string remote, string repository)
    {
        if (await FindPushIssueAsync(remote, repository) is { } issue) throw new InvalidOperationException(issue);
    }

    public async Task<string> GetScratchPathAsync(string path, string repositoryRoot)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var target = Path.GetFullPath(path, directory);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        if (target.Equals(root, comparison) || target.StartsWith(root + Path.DirectorySeparatorChar, comparison))
        {
            if (!Path.GetRelativePath(root, target).Replace('\\', '/').StartsWith(".bot/", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("PR scratch output must be outside the repository or beneath ignored .bot/.");
            }

            if ((await TryAsync("git", ["-C", root, "check-ignore", "-q", ".bot/__git_remote_pr_probe__"])).Code != 0)
            {
                throw new InvalidOperationException(".bot/ is not ignored; choose an operating-system temporary directory.");
            }
        }

        return target;
    }

    private async Task<Git.Result> TryAsync(string name, string[] arguments)
    {
        System.Diagnostics.ProcessStartInfo startInfo;
        try
        {
            startInfo = Git.CreateStartInfo(name, directory, arguments);
        }
        catch (FileNotFoundException)
        {
            throw new InvalidOperationException($"Required command '{name}' is unavailable. Install it and retry.");
        }

        // Changed files can hold any bytes, so invalid UTF-8 must not stop the collection.
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        Git.ClearRepositoryContext(startInfo);
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        return await Git.RunProcessAsync(startInfo, token);
    }

    private static InvalidOperationException Failure(string name, string argument, Git.Result result) =>
        new($"{name} {argument} failed (exit {result.Code}): {string.Join('\n', new[] { result.Output.Trim(), result.Error.Trim() }.Where(text => text.Length > 0))}");
}

/// <summary>Collects the complete committed comparison. It reads GitHub and the remotes, and never writes to either.</summary>
internal sealed partial class Collector(Tools tools, Action<string> step)
{
    private static readonly string[] DefaultTemplates =
        [".github/PULL_REQUEST_TEMPLATE.md", ".github/pull_request_template.md", "PULL_REQUEST_TEMPLATE.md", "docs/PULL_REQUEST_TEMPLATE.md", "docs/pull_request_template.md"];

    /// <param name="writeArtifacts">
    /// Writes <c>final.patch</c> and <c>template.md</c>. A recheck compares the snapshot only, so it skips that work.
    /// </param>
    /// <param name="publishedOnly">Compares the head that GitHub has instead of local <c>HEAD</c>, wherever that is, so unpushed commits stay out of the evidence.</param>
    /// <param name="operation">What the user authorized, <see cref="PullRequestRules.Create"/> or <see cref="PullRequestRules.Update"/>, or <see langword="null"/> for a recheck, which compares the snapshot.</param>
    /// <param name="afterPublishing">Keeps the comparison of the evidence that led to a push, so that a recheck compares like with like while GitHub still records the new base.</param>
    public async Task<(JsonObject Evidence, string Directory)> CollectAsync(string? repository, string? baseName, string? output, bool writeArtifacts, bool publishedOnly, string? operation = null, bool afterPublishing = false)
    {
        var (root, localSha, branch) = await ReadLocalWorkspaceAsync();
        var directory = writeArtifacts ? await PrepareScratchDirectoryAsync(output, root) : string.Empty;
        var (headRemote, remoteBranch, setUpstream, remotes) = await ResolveHeadAsync(branch);

        step("reading GitHub repository details");
        await tools.GhAsync("auth", "status");
        var viewer = Text((await tools.GetAsync("user"))["login"]);
        if (string.IsNullOrEmpty(viewer)) throw new InvalidOperationException("GitHub authentication did not return an account. Run gh auth login.");
        var headRepository = remotes[headRemote];
        var (baseRepository, baseBranch, canPush) = await ResolveBaseAsync(headRepository, repository, baseName, viewer);
        if (baseRepository.Equals(headRepository, StringComparison.OrdinalIgnoreCase) && baseBranch.Equals(remoteBranch, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The current branch is the resolved base branch.");
        }

        var assignable = await tools.TryGhAsync("api", $"repos/{baseRepository}/assignees/{viewer}");
        step($"fetching {baseRepository} {baseBranch}");
        var baseRemote = remotes.Where(pair => pair.Value.Equals(baseRepository, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            ?? $"https://github.com/{baseRepository}.git";
        var baseSha = await FetchAsync(baseRemote, baseBranch);

        step("comparing with the remote branch");
        var remoteSha = await tools.GetRemoteShaAsync(headRemote, remoteBranch);
        var unpushed = await CountUnpushedAsync(headRemote, remoteBranch, remoteSha, localSha, publishedOnly);

        var headSha = publishedOnly ? remoteSha ?? throw new InvalidOperationException($"--published needs a branch on GitHub, and {headRemote}/{remoteBranch} does not exist there.") : localSha;
        step("looking for an open pull request");
        var existing = await FindExistingAsync(baseRepository, baseBranch, headRepository, remoteBranch);
        PullRequestRules.AssertOperation(operation, existing, $"{headRepository}:{remoteBranch}", unpushed);
        if (publishedOnly && existing is null) throw new InvalidOperationException("--published applies to an open pull request, and this branch has none.");
        var (publishedInventory, publishedCommits) = existing is null
            ? ((PullRequestVerification.PublishedInventory?)null, (int?)null)
            : await ReadHostedStateAsync(baseRepository, existing);

        step("reading the committed comparison");
        var comparisonBase = existing is not null && headSha == remoteSha && !afterPublishing ? await GetRecordedBaseAsync(existing, baseRemote, baseSha, headSha) : baseSha;
        var (mergeBase, commits, files) = await ReadComparisonAsync(baseBranch, remoteBranch, comparisonBase, headSha, writeArtifacts, directory);

        var (template, templateCandidates) = await FindTemplateAsync(baseSha);
        if (template is not null && writeArtifacts)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "template.md"), await tools.GitAsync("show", $"{baseSha}:{template}"), PullRequestRules.Utf8);
        }

        var evidence = new JsonObject
        {
            ["schema"] = "codebeltnet/git-remote-pr/evidence/1",
            [PullRequestFields.Repository] = baseRepository,
            [PullRequestFields.HeadRepository] = headRepository,
            [PullRequestFields.HeadRemote] = headRemote,
            [PullRequestFields.RemoteBranch] = remoteBranch,
            [PullRequestFields.Base] = baseBranch,
            [PullRequestFields.Head] = branch,
            [PullRequestFields.BaseSha] = baseSha,
            [PullRequestFields.HeadSha] = headSha,
            ["local_head_sha"] = localSha,
            [PullRequestFields.PublishedOnly] = publishedOnly,
            [PullRequestFields.RemoteSha] = remoteSha,
            ["unpushed_commit_count"] = unpushed,
            [PullRequestFields.ComparisonBaseSha] = comparisonBase,
            [PullRequestFields.MergeBase] = mergeBase,
            [PullRequestFields.PushRequired] = !publishedOnly && (remoteSha != headSha || setUpstream),
            [PullRequestFields.SetUpstreamRequired] = setUpstream,
            ["can_push"] = canPush,
            ["assignee_error"] = assignable.Code == 0 ? null : (assignable.Output + assignable.Error).Trim(),
            [PullRequestFields.Assignee] = viewer,
            [PullRequestFields.Title] = PullRequestRules.GetTitle(remoteBranch),
            [PullRequestFields.Action] = existing is null ? PullRequestRules.Create : PullRequestRules.Update,
            [PullRequestFields.ExistingPr] = existing,
            [PullRequestFields.TemplatePath] = template,
            ["template_candidates"] = new JsonArray([.. templateCandidates.Select(path => (JsonNode)path)]),
            [PullRequestFields.Commits] = commits,
            [PullRequestFields.Files] = files,
            [PullRequestFields.CommitCount] = commits.Count,
            [PullRequestFields.ChangedFileCount] = files.Count,
            [PullRequestFields.PublishedCommitCount] = publishedCommits,
            [PullRequestFields.PublishedChangedFileCount] = publishedInventory?.TotalCount,
            [PullRequestFields.PublishedFiles] = publishedInventory is null ? null : PullRequestVerification.ToJsonArray(publishedInventory.Files),
            [PullRequestFields.PublishedFilesCapped] = publishedInventory?.IsCapped ?? false,
        };

        // Creating always pushes and assigns, so it fails here. What an open pull request needs depends on the plan.
        if (existing is null) PullRequestRules.AssertAccess(evidence, push: true, assign: true);
        return (evidence, directory);
    }

    /// <summary>
    /// Where the current branch stands: its publication target, what GitHub has of it and its open pull request, resolved by the
    /// same rules as <see cref="CollectAsync"/>. A caller that must choose between creating and pushing asks this first, so an
    /// uncommitted change or a diverged branch is an answer here instead of a failure.
    /// </summary>
    public async Task<JsonObject> DiscoverAsync(string? repository, string? baseName)
    {
        var workspace = await ReadWorkspaceAsync();
        var headRepository = Text(workspace[PullRequestFields.HeadRepository]) ?? throw new InvalidOperationException(Text(workspace["publication_issue"]));
        var remoteBranch = Text(workspace[PullRequestFields.RemoteBranch])!;
        var viewer = Text((await tools.GetAsync("user"))["login"]) ?? string.Empty;
        var (baseRepository, baseBranch, canPush) = await ResolveBaseAsync(headRepository, repository, baseName, viewer);
        var isBase = baseRepository.Equals(headRepository, StringComparison.OrdinalIgnoreCase) && baseBranch.Equals(remoteBranch, StringComparison.OrdinalIgnoreCase);
        // Without a requested base, a pull request to any base counts, so that nobody creates a second one for the branch.
        var open = isBase ? [] : await FindOpenAsync(baseRepository, baseName, headRepository, remoteBranch);
        if (open.Length > 1)
        {
            workspace["publication_issue"] ??= $"This branch has {open.Length} open pull requests: {string.Join(", ", open.Select(pr => $"#{pr["number"]} to {Text(pr["base"]?["ref"])}"))}. Name the one to deliver with --pull-request.";
        }

        workspace[PullRequestFields.Repository] = baseRepository;
        workspace[PullRequestFields.Base] = open.Length == 1 ? Text(open[0]["base"]?["ref"]) : baseBranch;
        workspace["is_base_branch"] = isBase;
        workspace["can_push"] = canPush;
        workspace["pull_request_number"] = open.Length == 1 ? open[0]["number"]?.DeepClone() : null;
        return workspace;
    }

    /// <summary>
    /// The state of the current checkout and of its branch on the remote. It fetches nothing, so it changes neither refs nor
    /// <c>FETCH_HEAD</c>. A remote commit that this clone does not have already proves that local <c>HEAD</c> does not contain it.
    /// What the remote or its configuration does not answer is the <c>publication_issue</c>, and the local facts stay.
    /// </summary>
    /// <param name="isWanted">Decides from the head repository and branch whether the remote is worth asking.</param>
    public async Task<JsonObject> ReadWorkspaceAsync(Func<string, string, bool>? isWanted = null)
    {
        var (_, localSha, branch, dirty) = await ReadLocalStateAsync();
        var workspace = new JsonObject
        {
            ["branch"] = branch,
            [PullRequestFields.HeadSha] = localSha,
            ["uncommitted_paths"] = dirty.Length == 0 ? 0 : dirty.Split('\n').Length,
        };
        try
        {
            var (headRemote, remoteBranch, _, remotes) = await ResolveHeadAsync(branch);
            workspace[PullRequestFields.HeadRepository] = remotes[headRemote];
            workspace[PullRequestFields.RemoteBranch] = remoteBranch;
            if (isWanted?.Invoke(remotes[headRemote], remoteBranch) != false) await AddPublishedStateAsync(workspace, headRemote, remoteBranch, localSha);
        }
        catch (InvalidOperationException exception)
        {
            workspace["publication_issue"] = exception.Message;
        }

        return workspace;
    }

    private async Task AddPublishedStateAsync(JsonObject workspace, string headRemote, string remoteBranch, string localSha)
    {
        var remoteSha = await tools.GetRemoteShaAsync(headRemote, remoteBranch);
        int? unpushed = null;
        string? issue = null;
        if (remoteSha is not null && (await tools.TryGitAsync("merge-base", "--is-ancestor", remoteSha, localSha)).Code != 0)
        {
            issue = $"Remote branch {headRemote}/{remoteBranch} is at {remoteSha}, which local HEAD does not contain: the branches have diverged or this checkout is behind. Resolve it separately; a delivery never force pushes.";
        }
        else if (remoteSha is not null)
        {
            unpushed = await CountCommitsAsync(remoteSha, localSha);
        }

        workspace["published_sha"] = remoteSha;
        workspace["unpushed_commits"] = unpushed;
        workspace["publication_issue"] = issue ?? (unpushed == 0 ? null : await tools.FindPushIssueAsync(headRemote, Text(workspace[PullRequestFields.HeadRepository])!));
    }

    private async Task<(string Root, string LocalSha, string Branch)> ReadLocalWorkspaceAsync()
    {
        var (root, localSha, branch, dirty) = await ReadLocalStateAsync();
        if (dirty.Length > 0)
        {
            throw new InvalidOperationException($"Working tree contains uncommitted or untracked files. Commit them in a separate workflow before opening or updating a PR. No files were staged, committed, stashed, or discarded.\n{dirty}");
        }

        return (root, localSha, branch);
    }

    private async Task<(string Root, string LocalSha, string Branch, string Dirty)> ReadLocalStateAsync()
    {
        step("reading the local repository");
        if ((await tools.GitAsync("rev-parse", "--is-inside-work-tree")).Trim() != "true") throw new InvalidOperationException("The current directory is not a Git working repository.");
        var locations = (await tools.GitAsync("rev-parse", "--show-toplevel", "HEAD")).Split('\n');
        var root = locations[0].TrimEnd('\r');
        var localSha = locations[1].Trim();
        var symbolic = await tools.TryGitAsync("symbolic-ref", "--quiet", "--short", "HEAD");
        var branch = symbolic.Output.Trim();
        if (symbolic.Code != 0 || branch.Length == 0) throw new InvalidOperationException("Detached HEAD cannot be used as a PR head.");
        var dirty = (await tools.GitAsync("--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all")).TrimEnd();
        return (root, localSha, branch, dirty);
    }

    private async Task<string> PrepareScratchDirectoryAsync(string? output, string root)
    {
        var directory = await tools.GetScratchPathAsync(string.IsNullOrEmpty(output) ? Path.Combine(Path.GetTempPath(), $"git-remote-pr-{Guid.NewGuid():N}") : output, root);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private async Task<(string MergeBase, JsonArray Commits, JsonArray Files)> ReadComparisonAsync(string baseBranch, string remoteBranch, string baseSha, string headSha, bool writeArtifacts, string directory)
    {
        var mergeBase = (await tools.GitAsync("merge-base", baseSha, headSha)).Trim();
        var commits = await ReadCommitsAsync(mergeBase, headSha);
        var files = await ReadFilesAsync(mergeBase, headSha);
        if (files.Count == 0) throw new InvalidOperationException($"The {baseBranch}...{remoteBranch} comparison has no changed files. No PR will be written.");
        if (writeArtifacts)
        {
            // Encoded binary payloads add no reviewer-readable evidence. Git keeps binary change markers.
            var patch = await tools.GitAsync("diff", "--no-ext-diff", "--no-textconv", "--full-index", "-M", mergeBase, headSha);
            await File.WriteAllTextAsync(Path.Combine(directory, "final.patch"), patch, PullRequestRules.Utf8);
        }

        return (mergeBase, commits, files);
    }

    /// <summary>
    /// The base commit that GitHub compares an open pull request with. Only a push to the head moves it to the tip of the base
    /// branch, so while the head stays, comparing with the tip would hide the commits that the base branch has taken since.
    /// A commit that is missing, or that a shallow clone cannot connect with the head, falls back to the tip, and <see cref="PullRequestVerification.DescribeMismatch"/> reports that.
    /// </summary>
    private async Task<string> GetRecordedBaseAsync(JsonObject existing, string remote, string tip, string headSha)
    {
        var recorded = Text(existing[PullRequestFields.BaseSha]);
        if (string.IsNullOrEmpty(recorded) || recorded == tip) return tip;
        // The base branch may have been rewritten since, and then fetching it did not bring this commit along.
        return await IsComparableAsync() || ((await tools.TryGitAsync("fetch", "--no-tags", "--no-auto-maintenance", "--quiet", remote, recorded)).Code == 0 && await IsComparableAsync()) ? recorded : tip;

        async Task<bool> IsComparableAsync() => (await tools.TryGitAsync("merge-base", recorded, headSha)).Code == 0;
    }

    /// <summary>
    /// Reads the authoritative hosted PR details and file inventory from GitHub, because GitHub's PR diff can use a different
    /// merge base than a local <c>git merge-base</c> and its files endpoint caps listings at 3,000 entries.
    /// </summary>
    private async Task<(PullRequestVerification.PublishedInventory Inventory, int Commits)> ReadHostedStateAsync(string baseRepository, JsonObject existing)
    {
        var number = existing[PullRequestFields.Number]!.ToJsonString();
        var detail = await tools.GetAsync($"repos/{baseRepository}/pulls/{number}");
        var listed = await tools.GetPagesAsync($"repos/{baseRepository}/pulls/{number}/files?per_page=100");
        var (inventory, commits) = PullRequestVerification.ReadHostedInventory(detail, listed);
        existing[PullRequestFields.HeadSha] = detail[PullRequestFields.Head]?["sha"]?.DeepClone() ?? existing[PullRequestFields.HeadSha];
        existing[PullRequestFields.BaseSha] = detail[PullRequestFields.Base]?["sha"]?.DeepClone() ?? existing[PullRequestFields.BaseSha];
        existing[PullRequestFields.Title] = detail[PullRequestFields.Title]?.DeepClone() ?? existing[PullRequestFields.Title];
        existing[PullRequestFields.Body] = detail[PullRequestFields.Body]?.DeepClone();
        existing[PullRequestFields.Draft] = detail[PullRequestFields.Draft]?.DeepClone() ?? existing[PullRequestFields.Draft];
        existing[PullRequestFields.Assignees] = new JsonArray([.. (detail[PullRequestFields.Assignees] as JsonArray ?? []).Select(user => (JsonNode?)Text(user?["login"]))]);
        existing[PullRequestFields.Commits] = commits;
        existing[PullRequestFields.ChangedFiles] = inventory.TotalCount;
        return (inventory, commits);
    }

    private async Task<(string Remote, string Branch, bool SetUpstream, Dictionary<string, string> Remotes)> ResolveHeadAsync(string branch)
    {
        // One call reads every remote URL and all tracking settings. The last value of a key wins, as in `git config --get`,
        // except for a remote with several URLs: Git reads from the first one.
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in (await tools.TryGitAsync("config", "-z", "--get-regexp", @"^(remote\..*\.url|branch\..*\.(remote|merge))$")).Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = entry.IndexOf('\n');
            if (split <= 0) continue;
            var (key, value) = (entry[..split], entry[(split + 1)..].Trim());
            if (!key.StartsWith("remote.", StringComparison.Ordinal) || !settings.ContainsKey(key)) settings[key] = value;
        }

        var remotes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, url) in settings)
        {
            if (!key.StartsWith("remote.", StringComparison.Ordinal) || !key.EndsWith(".url", StringComparison.Ordinal)) continue;
            var name = key["remote.".Length..^".url".Length];
            // Git can rewrite the URL through url.*.insteadOf, and the result is the repository that it reads from and pushes to.
            // The configured URL counts only when that result is not a GitHub address, such as a local mirror.
            var parsed = PullRequestRules.GetPushRepository((await tools.TryGitAsync("remote", "get-url", name)).Output.Trim()) ?? PullRequestRules.GetPushRepository(url);
            if (parsed is not null) remotes[name] = parsed;
        }

        var remote = settings.GetValueOrDefault($"branch.{branch}.remote", string.Empty);
        var merge = settings.GetValueOrDefault($"branch.{branch}.merge", string.Empty);
        if (remote.Length == 0 && merge.Length == 0)
        {
            string? publish = null;
            if (remotes.ContainsKey("origin"))
            {
                publish = "origin";
            }
            else if (remotes.Count == 1)
            {
                publish = remotes.Keys.Single();
            }
            return publish is null
                ? throw new InvalidOperationException("No unambiguous GitHub publication remote. Configure a GitHub origin or explicit branch tracking before retrying.")
                : (publish, branch, true, remotes);
        }

        if (remote.Length == 0 || merge.Length == 0) throw new InvalidOperationException($"Current branch '{branch}' has incomplete upstream tracking configuration. Repair tracking before retrying.");
        const string heads = "refs/heads/";
        if (!merge.StartsWith(heads, StringComparison.OrdinalIgnoreCase) || merge.Length == heads.Length)
        {
            throw new InvalidOperationException($"Current branch '{branch}' has a configured merge ref '{merge}' that is not a GitHub branch under refs/heads/. Update the upstream before retrying.");
        }

        var remoteBranch = merge[heads.Length..];
        if (!remotes.ContainsKey(remote))
        {
            var target = remotes.ContainsKey("origin") ? "origin" : remotes.Keys.Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? "<remote>";
            throw new InvalidOperationException($"Current branch '{branch}' tracks '{remote}/{remoteBranch}', but remote '{remote}' is not a GitHub remote the skill can use. Point the branch at the intended GitHub remote with: git branch --set-upstream-to={target}/{branch}");
        }

        if (branch != remoteBranch)
        {
            throw new InvalidOperationException($"Local branch '{branch}' does not match upstream tracking branch '{remote}/{remoteBranch}'. This usually means a local rename left tracking stale or the remote branch still uses the old name. Update tracking with: git branch --set-upstream-to={remote}/{branch} after the remote branch name is corrected. If the remote still needs the renamed branch, publish it first with: git push {remote} HEAD:refs/heads/{branch}");
        }

        return (remote, remoteBranch, false, remotes);
    }

    private async Task<(string Repository, string Branch, bool CanPush)> ResolveBaseAsync(string headRepository, string? repository, string? baseName, string viewer)
    {
        var head = await tools.GetAsync($"repos/{headRepository}");
        if (Text(head["full_name"]) is null) throw new InvalidOperationException($"Cannot resolve GitHub head repository {headRepository}.");
        var fork = PullRequestRules.Flag(head["fork"]);
        var parent = Text((head["parent"] as JsonObject)?["full_name"]);
        if (string.IsNullOrEmpty(repository) && fork && string.IsNullOrEmpty(parent))
        {
            throw new InvalidOperationException($"Fork parent for {headRepository} is ambiguous. Supply the canonical base repository with -Repository owner/repo.");
        }

        string requested;
        if (!string.IsNullOrEmpty(repository))
        {
            requested = repository;
        }
        else if (fork)
        {
            requested = parent!;
        }
        else
        {
            requested = headRepository;
        }
        var meta = requested.Equals(headRepository, StringComparison.OrdinalIgnoreCase) ? head : await tools.GetAsync($"repos/{requested}");
        var resolved = Text(meta["full_name"]) ?? throw new InvalidOperationException($"Cannot resolve GitHub base repository {requested}.");
        if (IsFalse(meta["permissions"]?["pull"])) throw new InvalidOperationException($"Authenticated account {viewer} cannot read {requested} or create a PR against it.");
        var branch = !string.IsNullOrEmpty(baseName) ? baseName : Text(meta["default_branch"]);
        return string.IsNullOrEmpty(branch)
            ? throw new InvalidOperationException("GitHub did not identify the repository default branch. Supply an explicit base branch.")
            : (resolved, branch, !IsFalse(head["permissions"]?["push"]));
    }

    /// <summary>
    /// How many local commits GitHub does not have, or <see langword="null"/> when it does not have the branch. The published
    /// commit is fetched, because later steps read it. Only evidence that can lead to a push needs local <c>HEAD</c> to
    /// contain it; published evidence is as good from a clone that is behind, rebased or reset.
    /// </summary>
    private async Task<int?> CountUnpushedAsync(string remote, string branch, string? remoteSha, string localSha, bool publishedOnly)
    {
        if (remoteSha is null) return null;
        if (remoteSha == localSha) return 0;
        if (await FetchAsync(remote, branch) != remoteSha) throw new InvalidOperationException($"Remote branch {remote}/{branch} changed while it was read. Prepare again.");
        if (!publishedOnly && (await tools.TryGitAsync("merge-base", "--is-ancestor", remoteSha, localSha)).Code != 0)
        {
            throw new InvalidOperationException($"Remote branch {remote}/{branch} has diverged or is not a fast-forward ancestor of local HEAD. Resolve it separately; this skill never force pushes. A change to an open pull request that pushes nothing can use prepare --published instead.");
        }

        return await CountCommitsAsync(remoteSha, localSha);
    }

    private async Task<int> CountCommitsAsync(string from, string to) =>
        int.Parse((await tools.GitAsync("rev-list", "--count", $"{from}..{to}")).Trim(), CultureInfo.InvariantCulture);

    private async Task<string> FetchAsync(string remote, string branch)
    {
        await tools.GitAsync("fetch", "--no-tags", "--no-auto-maintenance", "--quiet", remote, $"refs/heads/{branch}");
        return (await tools.GitAsync("rev-parse", "FETCH_HEAD")).Trim();
    }

    private async Task<JsonArray> ReadCommitsAsync(string mergeBase, string headSha)
    {
        var commits = new JsonArray();
        foreach (var record in (await tools.GitAsync("log", "--reverse", "--format=%H%x00%B%x1e", $"{mergeBase}..{headSha}")).Split('\x1e'))
        {
            if (record.Trim().Length == 0) continue;
            var parts = record.Trim('\r', '\n').Split('\0', 2);
            commits.Add(new JsonObject { ["sha"] = parts[0], ["message"] = parts.Length > 1 ? parts[1].TrimEnd() : string.Empty });
        }

        return commits;
    }

    /// <summary>One diff supplies the status, the paths and the line counts, so rename detection runs once.</summary>
    private async Task<JsonArray> ReadFilesAsync(string mergeBase, string headSha)
    {
        var fields = (await tools.GitAsync("diff", "--no-ext-diff", "--raw", "--numstat", "-z", "-M", mergeBase, headSha)).Split('\0');
        var files = new JsonArray();
        var byPath = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        for (var index = 0; index < fields.Length && fields[index].Length > 0;)
        {
            var field = fields[index++];
            if (field[0] == ':')
            {
                var status = field[(field.LastIndexOf(' ') + 1)..];
                var oldPath = status[0] is 'R' or 'C' ? fields[index++] : null;
                var path = fields[index++];
                var file = new JsonObject { ["status"] = status, ["path"] = path, ["old_path"] = oldPath, ["binary"] = false, ["additions"] = null, ["deletions"] = null, ["theme"] = null };
                byPath.TryAdd(path, file);
                files.Add(file);
                continue;
            }

            var counts = field.Split('\t', 3);
            if (counts.Length < 3) throw new InvalidOperationException("Cannot parse Git diff --numstat output.");
            var changed = counts[2];
            if (changed.Length == 0)
            {
                index++;
                changed = fields[index++];
            }

            if (!byPath.TryGetValue(changed, out var target)) continue;
            if (counts[0] == "-")
            {
                target["binary"] = true;
            }
            else
            {
                target["additions"] = int.Parse(counts[0], CultureInfo.InvariantCulture);
                target["deletions"] = int.Parse(counts[1], CultureInfo.InvariantCulture);
            }
        }

        return files;
    }

    private async Task<JsonObject?> FindExistingAsync(string baseRepository, string baseBranch, string headRepository, string remoteBranch)
    {
        var matches = await FindOpenAsync(baseRepository, baseBranch, headRepository, remoteBranch);
        if (matches.Length > 1) throw new InvalidOperationException("Multiple matching open PRs exist; resolve the ambiguity before writing.");
        if (matches.Length == 0) return null;
        var match = matches[0];
        return new JsonObject
        {
            ["number"] = match["number"]?.DeepClone(),
            ["url"] = match["html_url"]?.DeepClone(),
            ["state"] = match["state"]?.DeepClone(),
            ["title"] = match["title"]?.DeepClone(),
            ["body"] = match["body"]?.DeepClone(),
            ["draft"] = match["draft"]?.DeepClone(),
            ["head_sha"] = match["head"]?["sha"]?.DeepClone(),
            ["base_sha"] = match["base"]?["sha"]?.DeepClone(),
            ["assignees"] = new JsonArray([.. (match["assignees"] as JsonArray ?? []).Select(user => (JsonNode?)Text(user?["login"]))]),
        };
    }

    /// <summary>The open pull requests of a head branch, to every base when <paramref name="baseBranch"/> is <see langword="null"/>.</summary>
    private async Task<JsonObject[]> FindOpenAsync(string baseRepository, string? baseBranch, string headRepository, string remoteBranch) =>
    [
        .. (await tools.GetPagesAsync($"repos/{baseRepository}/pulls?state=open&per_page=100"))
            .Where(pr => (baseBranch is null || Text(pr["base"]?["ref"]) == baseBranch)
                && Text(pr["head"]?["ref"]) == remoteBranch
                && headRepository.Equals(Text((pr["head"]?["repo"] as JsonObject)?["full_name"]), StringComparison.OrdinalIgnoreCase)),
    ];

    /// <summary>The template to use, or every candidate when several exist without a default.</summary>
    private async Task<(string? Path, string[] Candidates)> FindTemplateAsync(string baseSha)
    {
        var templates = (await tools.GitAsync("ls-tree", "-r", "-z", "--name-only", baseSha)).Split('\0').Where(path => TemplatePath().IsMatch(path)).ToArray();
        var chosen = DefaultTemplates.FirstOrDefault(templates.Contains) ?? (templates.Length == 1 ? templates[0] : null);
        return (chosen, chosen is null ? templates : []);
    }

    private static string? Text(JsonNode? node) => PullRequestRules.Text(node);

    private static bool IsFalse(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && !flag;

    [GeneratedRegex(@"^(?:\.github/|docs/)?pull_request_template(?:/.*|\.md)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TemplatePath();
}
