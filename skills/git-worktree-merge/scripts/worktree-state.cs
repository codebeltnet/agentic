#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property PublishAot=false
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include GitProcess.cs
#:include ProgressFile.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Agentic.Tooling.Diagnostics;

return await WorktreeState.RunAsync(args);

internal static class WorktreeState
{
    private const string Heads = "refs/heads/";
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly string[] OperationMarkers =
    [
        "MERGE_HEAD", "MERGE_AUTOSTASH", "AUTO_MERGE", "SQUASH_MSG", "CHERRY_PICK_HEAD", "REVERT_HEAD", "REBASE_HEAD", "rebase-apply",
        "rebase-merge", "sequencer", "BISECT_START", "index.lock", "HEAD.lock"
    ];

    public static async Task<int> RunAsync(string[] arguments)
    {
        var clock = Stopwatch.StartNew();
        var quiet = false;
        var noHeartbeat = false;
        var heartbeatSeconds = 10;
        string? progressFileOption = null;
        var positional = new List<string>();
        string? parseError = null;

        for (var index = 0; index < arguments.Length; index++)
        {
            var value = arguments[index];
            switch (value)
            {
                case "--quiet":
                    quiet = true;
                    break;
                case "--no-heartbeat":
                    noHeartbeat = true;
                    break;
                case "--progress-file":
                    if (index + 1 >= arguments.Length || string.IsNullOrWhiteSpace(arguments[index + 1]))
                    {
                        parseError = "Missing value for --progress-file.";
                    }
                    else
                    {
                        progressFileOption = arguments[++index];
                    }
                    break;
                case "--heartbeat-seconds":
                    if (index + 1 >= arguments.Length || !int.TryParse(arguments[++index], NumberStyles.Integer, CultureInfo.InvariantCulture, out heartbeatSeconds)
                        || heartbeatSeconds < 1 || heartbeatSeconds > 300)
                    {
                        parseError = "--heartbeat-seconds must be an integer between 1 and 300.";
                    }
                    break;
                default:
                    positional.Add(value);
                    break;
            }
            if (parseError is not null) break;
        }

        noHeartbeat = noHeartbeat || quiet;
        var args = positional.ToArray();
        var command = args.FirstOrDefault() ?? "help";
        if (parseError is null && command is "help" or "--help")
        {
            Console.Error.WriteLine("inspect <target-directory> [<source> ...] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat] | cleanup-check <target-directory> <target-ref> <validated-target-oid> <source-ref> <integrated-source-oid> <source-path-or-> <default-ref> [<protected-ref> ...] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]");
            return 0;
        }

        if (parseError is not null)
        {
            await WriteAsync(new ErrorResult(parseError), ResultJson.Default.ErrorResult);
            Report("FAILED", parseError);
            return 2;
        }

        var heartbeatInterval = TimeSpan.FromSeconds(heartbeatSeconds);
        var progressPath = string.IsNullOrWhiteSpace(progressFileOption)
            ? Path.Combine(Path.GetTempPath(), "git-worktree-merge", "progress", $"worktree-state-{Guid.NewGuid():N}.json")
            : Path.GetFullPath(progressFileOption);

        if (!string.IsNullOrWhiteSpace(progressFileOption) && !IsReplaceableProgressFile(progressPath))
        {
            var conflict = $"--progress-file '{progressPath}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.";
            await WriteAsync(new ErrorResult(conflict), ResultJson.Default.ErrorResult);
            Report("FAILED", conflict);
            return 2;
        }

        var totalUnits = command == "inspect" && args.Length >= 2 ? 1 + (args.Length - 2) : 1;
        var progressGate = new Lock();
        var finished = false;
        var completedUnits = 0;
        var activeUnits = 1;
        var activeName = command is "inspect" or "cleanup-check" ? $"{command} Git worktree state" : "verify arguments";
        var progress = new ProgressFile(progressPath, $"worktree-state:{command}", heartbeatInterval, warning => Report("WARNING", warning));

        PublishRunning("started");

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var heartbeat = new Timer(_ =>
        {
            var current = PublishRunning("heartbeat");
            if (current is not null && !noHeartbeat) Report("HEARTBEAT", $"{command} is still {current}");
        }, null, heartbeatInterval, heartbeatInterval);
        if (!quiet) Report("START", $"{(command is "inspect" or "cleanup-check" ? command + " Git worktree state" : "Verify arguments")} | progressFile={progress.Path}");

        try
        {
            if (command == "inspect" && args.Length >= 2)
            {
                var inspection = await InspectAsync(args[1], args[2..], OnInspectStep, cancellation.Token);
                await WriteAsync(inspection, ResultJson.Default.Inspection);
                PublishTerminal("succeeded", completed: totalUnits, failed: 0, "Git inventory recorded",
                    new { exitCode = 0, command, sources = inspection.Sources.Length });
                Report("COMPLETE", "Git inventory recorded");
                return 0;
            }

            if (command == "cleanup-check" && args.Length >= 8)
            {
                var blockers = await CleanupBlockersAsync(args, cancellation.Token);
                await WriteAsync(new CleanupResult(blockers.Count == 0, blockers), ResultJson.Default.CleanupResult);
                var message = blockers.Count == 0
                    ? "Git cleanup checks passed"
                    : $"Git cleanup checks found {blockers.Count} blocker(s)";
                PublishTerminal(blockers.Count == 0 ? "succeeded" : "failed", completed: 1, failed: blockers.Count == 0 ? 0 : 1, message,
                    new { exitCode = blockers.Count == 0 ? 0 : 1, command, gitEligible = blockers.Count == 0, blockerCount = blockers.Count });
                Report(blockers.Count == 0 ? "COMPLETE" : "FAILED", message);
                return blockers.Count == 0 ? 0 : 1;
            }

            throw new InvalidOperationException("Invalid command or arguments. See --help.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            var cancelled = exception is OperationCanceledException;
            var message = cancelled ? "Git verification timed out or was cancelled." : exception.Message;
            await WriteAsync(new ErrorResult(message), ResultJson.Default.ErrorResult);
            PublishTerminal(cancelled ? "cancelled" : "failed", completed: Volatile.Read(ref completedUnits), failed: 1, message,
                new { exitCode = 2, command, error = message });
            Report("FAILED", message);
            return 2;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }

        void OnInspectStep(string step, bool incrementCompleted)
        {
            lock (progressGate)
            {
                if (finished) return;
                if (incrementCompleted) completedUnits = Math.Min(totalUnits, completedUnits + 1);
                activeName = step;
                activeUnits = Math.Max(0, Math.Min(1, totalUnits - completedUnits));
                progress.Running(BuildCountsLocked(), BuildActiveLocked(), step);
            }
        }

        string? PublishRunning(string lastEvent)
        {
            lock (progressGate)
            {
                if (finished) return null;
                progress.Running(BuildCountsLocked(), BuildActiveLocked(), lastEvent);
                return activeName;
            }
        }

        void PublishTerminal(string state, int completed, int failed, string lastEvent, object outcome)
        {
            lock (progressGate)
            {
                if (finished) return;
                finished = true;
                completedUnits = completed;
                activeUnits = 0;
                var pending = Math.Max(0, totalUnits - completed);
                progress.Terminal(state, new ProgressCounts(totalUnits, completed, failed, 0, pending), lastEvent, outcome);
            }
        }

        ProgressCounts BuildCountsLocked() => new(totalUnits, completedUnits, 0, activeUnits, Math.Max(0, totalUnits - completedUnits - activeUnits));

        ActiveWork[] BuildActiveLocked() => activeUnits > 0
            ? [new ActiveWork(activeName, Math.Round(clock.Elapsed.TotalSeconds, 1), null)]
            : [];

        void Report(string kind, string message) => Console.Error.WriteLine(
            FormattableString.Invariant($"[{kind}] +{clock.Elapsed.TotalSeconds:F2}s {message}"));
    }

    private static bool IsReplaceableProgressFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return true;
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

    private static async Task<Inspection> InspectAsync(string directory, string[] selectors, Action<string, bool> reportStep, CancellationToken token)
    {
        var repository = await OpenAsync(directory, token);
        var target = await ReadStateAsync(repository, repository.Target, includeIgnored: false, token);
        reportStep(selectors.Length > 0 ? $"inspecting {selectors.Length} source(s)" : "verifying inventory", true);
        var results = new SourceResult[selectors.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, selectors.Length),
            new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 }, async (index, stop) =>
            {
                var selector = selectors[index];
                var possiblePath = TryPath(selector, directory);
                var worktrees = repository.Worktrees.Where(tree => Paths.Equals(tree.Path, possiblePath)
                    || Paths.Equals(Path.GetFileName(tree.Path), selector) || Paths.Equals(tree.Id, selector)).ToArray();
                var refs = repository.Branches.Where(branch => branch.Name == selector || branch.Name[Heads.Length..] == selector)
                    .Concat(worktrees.Where(tree => tree.Branch is not null)
                        .SelectMany(tree => repository.Branches.Where(branch => branch.Name == tree.Branch)))
                    .Distinct().ToArray();
                var candidates = refs.Select(branch => branch.Name)
                    .Concat(worktrees.Where(tree => tree.Branch is null || !refs.Any(branch => branch.Name == tree.Branch))
                        .Select(tree => tree.Path)).ToArray();
                if (candidates.Length != 1)
                {
                    results[index] = new(selector, candidates.Length == 0 ? "unresolved" : "ambiguous", candidates);
                    reportStep($"inspected {selector}", true);
                    return;
                }

                var branch = refs.SingleOrDefault();
                var attached = branch is null ? worktrees : repository.Worktrees.Where(tree => tree.Branch == branch.Name).ToArray();
                if (attached.Length > 1)
                {
                    results[index] = new(selector, "ambiguous", attached.Select(tree => tree.Path).ToArray());
                    reportStep($"inspected {selector}", true);
                    return;
                }

                var tree = attached.SingleOrDefault();
                var state = tree is null ? null : await ReadStateAsync(repository, tree, includeIgnored: false, stop);
                var tip = branch?.Tip ?? tree?.Tip;
                Comparison? comparison = null;
                if (IsOid(tip) && IsOid(repository.Target.Tip))
                {
                    comparison = await CompareAsync(repository, repository.Target.Tip!, tip!, stop);
                }

                results[index] = new(selector, "resolved", candidates, branch, tree, state, comparison);
                reportStep($"inspected {selector}", true);
            });

        await VerifyInventoryAsync(repository, token);
        return new(repository.CommonDirectory, repository.Shallow, repository.Target, target,
            repository.DefaultCandidates, repository.Worktrees, repository.Branches, results);
    }

    private static async Task<List<string>> CleanupBlockersAsync(string[] args, CancellationToken token)
    {
        var protectedRefs = args[7..];
        if (!IsOid(args[3]) || !IsOid(args[5]) || !args[2].StartsWith(Heads, StringComparison.Ordinal)
            || !args[4].StartsWith(Heads, StringComparison.Ordinal) || protectedRefs.Any(value => !value.StartsWith(Heads, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Cleanup requires exact local refs and full expected commit IDs.");
        }

        var repository = await OpenAsync(args[1], token);
        var target = repository.Target;
        var source = repository.Branches.SingleOrDefault(branch => branch.Name == args[4]);
        var blockers = new List<string>();
        foreach (var reference in protectedRefs)
        {
            await Git.RunAsync(target.Path, token, ["check-ref-format", reference]);
        }

        var protectedBranches = protectedRefs.Concat(repository.DefaultCandidates).ToHashSet(StringComparer.Ordinal);
        if (target.Branch != args[2] || target.Tip != args[3]) blockers.Add("validated-target-changed");
        if (protectedBranches.Contains(args[2])) blockers.Add("protected-target");
        if (source?.Tip != args[5]) blockers.Add("integrated-source-changed-or-missing");
        if (args[4] == args[2] || protectedBranches.Contains(args[4])) blockers.Add("protected-source");
        if (repository.Shallow) blockers.Add("shallow-history");

        var targetState = await ReadStateAsync(repository, target, includeIgnored: false, token);
        if (!targetState.Clean) blockers.Add("target-state-unverified-or-dirty");
        var attached = repository.Worktrees.Where(tree => tree.Branch == args[4]).ToArray();
        if (args[6] == "-")
        {
            if (attached.Length != 0) blockers.Add("source-still-checked-out");
        }
        else
        {
            var sourcePath = NormalizePath(args[6], args[1]);
            if (attached.Length != 1 || !Paths.Equals(attached[0].Path, sourcePath))
            {
                blockers.Add("source-worktree-missing-or-mismatched");
            }
            else
            {
                var tree = attached[0];
                if (tree.Primary || Paths.Equals(tree.Path, target.Path)) blockers.Add("protected-worktree");
                if (tree.Locked is not null || tree.Prunable is not null) blockers.Add("locked-or-prunable-worktree");
                if (repository.Worktrees.Any(other => IsNested(tree.Path, other.Path))) blockers.Add("nested-registered-worktree");
                var state = await ReadStateAsync(repository, tree, includeIgnored: true, token);
                if (!state.Clean) blockers.Add("source-state-unverified-or-dirty");
                if (state.HasGitlinks) blockers.Add("source-has-submodules");
                if (state.Available && await HasUnreferencedHistoryAsync(tree.Path, token)) blockers.Add("unreferenced-worktree-history");
            }
        }

        if (source?.Tip == args[5] && IsOid(target.Tip))
        {
            if ((await Git.RunAsync(target.Path, token, ["merge-base", "--is-ancestor", source.Tip, target.Tip!], allowOne: true)).Code == 1)
                blockers.Add("source-ancestry-unproven");
            if (await HasUnreferencedReflogAsync(target.Path, source.Name, token)) blockers.Add("unreferenced-source-branch-history");
        }

        await VerifyInventoryAsync(repository, token);
        return blockers;
    }

    private static async Task<Repository> OpenAsync(string directory, CancellationToken token)
    {
        var root = Path.GetFullPath((await Git.RunAsync(directory, token, ["rev-parse", "--show-toplevel"])).Line);
        var common = Path.GetFullPath((await Git.RunAsync(root, token, ["rev-parse", "--path-format=absolute", "--git-common-dir"])).Line);
        if (Exists(Path.Combine(common, "info", "grafts"))) throw new InvalidOperationException("Local grafts prevent verification of commit ancestry.");
        var inventory = (await Git.RunAsync(root, token, ["worktree", "list", "--porcelain", "-z"])).Output;
        var refs = await ReadRefsAsync(root, token);
        var shallow = (await Git.RunAsync(root, token, ["rev-parse", "--is-shallow-repository"])).Line == "true";
        var trees = ParseWorktrees(inventory);
        var targetIndex = Array.FindIndex(trees, tree => Paths.Equals(tree.Path, root));
        if (targetIndex < 0) throw new InvalidOperationException("Current checkout was not found in Git's worktree registry.");

        await Parallel.ForEachAsync(Enumerable.Range(0, trees.Length),
            new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 }, async (index, stop) =>
            {
                var tree = trees[index];
                if (tree.Primary || tree.Bare || tree.Prunable is not null || !Directory.Exists(tree.Path)) return;
                var location = await Git.RunAsync(tree.Path, stop, ["rev-parse", "--absolute-git-dir"], probe: true);
                if (location.Code != 0) return;
                var admin = Path.GetFullPath(location.Line);
                if (Paths.Equals(Path.GetDirectoryName(admin), Path.Combine(common, "worktrees")))
                {
                    trees[index] = tree with { Id = Path.GetFileName(admin) };
                }
            });

        var defaults = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\0'))
            .Where(fields => fields[0].StartsWith("refs/remotes/", StringComparison.Ordinal) && fields[0].EndsWith("/HEAD", StringComparison.Ordinal)
                && fields[2].StartsWith(fields[0][..^4], StringComparison.Ordinal))
            .Select(fields => Heads + fields[2][(fields[0].Length - 4)..]).Distinct(StringComparer.Ordinal).ToArray();
        var branches = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\0'))
            .Where(fields => fields[0].StartsWith(Heads, StringComparison.Ordinal) && fields[2].Length == 0)
            .Select(fields => new Branch(fields[0], fields[1], string.IsNullOrEmpty(fields[3].TrimEnd('\r')) ? null : fields[3].TrimEnd('\r'))).ToArray();
        return new(common, shallow, root, trees[targetIndex], trees, branches, defaults, inventory, refs);
    }

    private static async Task<WorktreeStatus> ReadStateAsync(Repository repository, Worktree tree, bool includeIgnored, CancellationToken token)
    {
        if (tree.Bare || tree.Prunable is not null || !Directory.Exists(tree.Path)) return new(false, [], [], false, false);

        var commonLocation = await Git.RunAsync(tree.Path, token, ["rev-parse", "--path-format=absolute", "--git-common-dir"], probe: true);
        if (commonLocation.Code != 0) return new(false, [], [], false, false);
        var common = Path.GetFullPath(commonLocation.Line);
        var root = Path.GetFullPath((await Git.RunAsync(tree.Path, token, ["rev-parse", "--show-toplevel"])).Line);
        if (!Paths.Equals(common, repository.CommonDirectory) || !Paths.Equals(root, tree.Path)) return new(false, [], [], false, false);

        var admin = (await Git.RunAsync(tree.Path, token, ["rev-parse", "--absolute-git-dir"])).Line;
        string[] statusArgs = ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--ignore-submodules=none"];
        if (includeIgnored) statusArgs = [.. statusArgs, "--ignored=traditional"];
        var status = (await Git.RunAsync(tree.Path, token, statusArgs)).Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var head = status.FirstOrDefault(record => record.StartsWith("# branch.oid ", StringComparison.Ordinal))?[13..];
        var branch = status.FirstOrDefault(record => record.StartsWith("# branch.head ", StringComparison.Ordinal))?[14..];
        var fullBranch = branch is null or "(detached)" ? null : Heads + branch;
        if (head != tree.Tip || fullBranch != tree.Branch) return new(false, [], [], false, false);

        var entries = new List<string>();
        for (var index = 0; index < status.Length; index++)
        {
            var record = status[index];
            if (record[0] == '#') continue;
            entries.Add(record);
            if (record[0] == '2') entries.Add(status[++index]); // Porcelain v2 emits the rename origin as a second field.
        }

        var indexEntries = (await Git.RunAsync(tree.Path, token, ["ls-files", "-v", "--stage", "--sparse", "-z"])).Output
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return new(true, entries.ToArray(), OperationMarkers.Where(marker => Exists(Path.Combine(admin, marker))).ToArray(),
            indexEntries.Any(entry => entry[0] == 'S' || char.IsAsciiLetterLower(entry[0])),
            indexEntries.Any(entry => entry.AsSpan(2).StartsWith("160000 ", StringComparison.Ordinal)));
    }

    private static async Task<Comparison> CompareAsync(Repository repository, string target, string source, CancellationToken token)
    {
        var bases = await Git.RunAsync(repository.Root, token, ["merge-base", "--all", target, source], allowOne: true);
        var counts = (await Git.RunAsync(repository.Root, token, ["rev-list", "--left-right", "--count", $"{target}...{source}"])).Line.Split('\t');
        var targetOnly = int.Parse(counts[0], CultureInfo.InvariantCulture);
        var sourceOnly = int.Parse(counts[1], CultureInfo.InvariantCulture);
        var mergeBases = bases.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(value => value.TrimEnd('\r')).ToArray();
        return new(mergeBases, targetOnly, sourceOnly, mergeBases.Contains(source, StringComparer.Ordinal));
    }

    private static async Task<bool> HasUnreferencedHistoryAsync(string path, CancellationToken token)
    {
        var privateRefs = await Git.RunAsync(path, token, ["for-each-ref", "--count=1", "refs/bisect/", "refs/rewritten/", "refs/worktree/"]);
        if (privateRefs.Output.Length != 0) return true;
        var headReflog = await Git.RunAsync(path, token, ["reflog", "show", "--format=%H", "HEAD"]);
        var previousHead = await Git.RunAsync(path, token, ["rev-parse", "--verify", "--quiet", "ORIG_HEAD^{commit}"], allowOne: true);
        return await HasUnreferencedCommitsAsync(path, headReflog.Output + previousHead.Output, token);
    }

    private static async Task<bool> HasUnreferencedReflogAsync(string path, string reference, CancellationToken token)
    {
        var reflog = await Git.RunAsync(path, token, ["reflog", "show", "--format=%H", reference]);
        return await HasUnreferencedCommitsAsync(path, reflog.Output, token);
    }

    private static async Task<bool> HasUnreferencedCommitsAsync(string path, string commits, CancellationToken token)
    {
        if (commits.Length == 0) return false;
        var missing = await Git.RunAsync(path, token, ["rev-list", "--max-count=1", "--stdin", "--not", "--branches", "--tags", "--remotes"], input: commits);
        return missing.Output.Length != 0;
    }

    private static async Task VerifyInventoryAsync(Repository repository, CancellationToken token)
    {
        if ((await Git.RunAsync(repository.Root, token, ["worktree", "list", "--porcelain", "-z"])).Output != repository.Inventory
            || await ReadRefsAsync(repository.Root, token) != repository.Refs)
        {
            throw new InvalidOperationException("Worktree registry or local refs changed during inspection. Retry with fresh evidence.");
        }
    }

    private static async Task<string> ReadRefsAsync(string root, CancellationToken token) => (await Git.RunAsync(root, token,
        ["for-each-ref", "--format=%(refname)%00%(objectname)%00%(symref)%00%(upstream)", "refs/heads/", "refs/remotes/"])).Output;

    private static Worktree[] ParseWorktrees(string inventory) => inventory.Split("\0\0", StringSplitOptions.RemoveEmptyEntries)
        .Select((record, index) =>
        {
            var fields = record.Split('\0');
            if (!fields[0].StartsWith("worktree ", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected Git worktree record.");
            return new Worktree(Path.GetFullPath(fields[0][9..]), Field("HEAD"), Field("branch"), index == 0,
                fields.Contains("bare"), Field("locked"), Field("prunable"));

            string? Field(string name) => fields.FirstOrDefault(field => field == name || field.StartsWith(name + " ", StringComparison.Ordinal))
                is { } match ? match.Length == name.Length ? "" : match[(name.Length + 1)..] : null;
        }).ToArray();

    private static bool IsOid(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit) && value.Any(character => character != '0');

    private static string? TryPath(string value, string directory)
    {
        try { return NormalizePath(value, directory); }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private static string NormalizePath(string path, string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, Path.GetFullPath(directory)));

    private static bool IsNested(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative != "." && relative != ".." && !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task WriteAsync<T>(T result, JsonTypeInfo<T> type) => Console.Out.WriteLineAsync(JsonSerializer.Serialize(result, type));

    internal sealed record Inspection(string CommonDirectory, bool Shallow, Worktree Target, WorktreeStatus TargetState,
        string[] DefaultCandidates, Worktree[] Worktrees, Branch[] Branches, SourceResult[] Sources);
    internal sealed record CleanupResult(bool GitEligible, List<string> Blockers);
    internal sealed record ErrorResult(string Error);
    internal sealed record Worktree(string Path, string? Tip, string? Branch, bool Primary, bool Bare, string? Locked, string? Prunable, string? Id = null);
    internal sealed record Branch(string Name, string Tip, string? Upstream);
    private sealed record Repository(string CommonDirectory, bool Shallow, string Root, Worktree Target, Worktree[] Worktrees,
        Branch[] Branches, string[] DefaultCandidates, string Inventory, string Refs);
    internal sealed record WorktreeStatus(bool Available, string[] Status, string[] Operations, bool HasHiddenIndexEntries, bool HasGitlinks)
    {
        public bool Clean => Available && Status.Length == 0 && Operations.Length == 0 && !HasHiddenIndexEntries;
    }

    internal sealed record Comparison(string[] MergeBases, int TargetOnly, int SourceOnly, bool SourceInTarget);
    internal sealed record SourceResult(string Selector, string Resolution, string[] Candidates, Branch? Branch = null,
        Worktree? Worktree = null, WorktreeStatus? State = null, Comparison? Comparison = null);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WorktreeState.Inspection))]
[JsonSerializable(typeof(WorktreeState.CleanupResult))]
[JsonSerializable(typeof(WorktreeState.ErrorResult))]
internal sealed partial class ResultJson : JsonSerializerContext;
