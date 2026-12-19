using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.GitKeepAChangelog;

/// <summary>The <c>resolve-release-entity</c> capability of git-keep-a-changelog.</summary>
internal static class ResolveReleaseEntityCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Classifies release entities (files or folders) as Added, Removed, Changed or Unchanged between the resolved
        // release base and the final state, and checks proposed changelog sections against those classifications.
        // Every run costs the same handful of Git processes, whether it checks one entity or thousands.
        const string usage = """
            resolve-release-entity --base-commit <commit> (--entity-path <path> [--section <section>] | --entities-file <path>)
                                   [--repository <path>] [--head-commit <ref>] [--include-worktree]
                                   [--timeout-seconds <n>] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
            <section> is Added, Changed, Deprecated, Removed, Fixed or Security.
            --entities-file checks many entities in one run: one repository-relative path per line, optionally followed by a tab
            and a proposed section. Its JSON lists every entity in input order; exit code 2 means that the result is complete
            and at least one proposed section was rejected (see section_valid).
            PowerShell-style names such as -BaseCommit are accepted too. stdout carries the JSON result; progress and errors go to stderr with exit code 1 on failure.
            """;
        string[] classifications = ["Added", "Changed", "Removed", "Unchanged"];
        // A first release without an excluded commit uses the empty tree as its base (see resolve-release-scope.cs).
        string[] emptyTrees = ["4b825dc642cb6eb9a060e54bf8d69288fbee4904", "6ef19b41225c5369f1c104d45d8d85efa9b057b53b14b4b9b939dd74decc5321"];

        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is [] or ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(usage);
            return args.Length == 0 ? 1 : 0;
        }

        ProgressWriter? progress = null;
        CancellationTokenSource? stop = null;
        ConsoleCancelEventHandler? cancel = null;
        var interrupted = false;
        var seconds = 120;
        try
        {
            var options = CommandArguments.Parse(args,
                ["repository", "basecommit", "headcommit", "entitypath", "entitiesfile", "section", "timeoutseconds", .. CommandArguments.ObservabilityValues],
                ["includeworktree", .. CommandArguments.ObservabilitySwitches]);
            seconds = options.Number("timeoutseconds", 120, 1, 3600);
            var repository = options.Single("repository") ?? ".";
            var entitiesFile = options.Single("entitiesfile");
            var batch = entitiesFile is not null;
            List<Entry> entries;
            if (batch)
            {
                if (options.Single("entitypath") is not null || options.Single("section") is not null) throw new ArgumentException("--entities-file cannot be combined with --entity-path or --section.");
                entries = ReadEntries(entitiesFile!);
            }
            else
            {
                var entityPath = options.Required("entitypath");
                entries = [new Entry(NormalizeEntity(entityPath, string.Empty), SectionName(options.Single("section"), string.Empty))];
            }

            var baseCommit = options.Required("basecommit");
            var includeWorktree = options.Has("includeworktree");

            // The snapshot must replace neither the repository, the entities file nor an entity being classified.
            var progressPath = options.ProgressTarget([
                new ProgressGuardPath("--repository", repository),
                new ProgressGuardPath("--entities-file", entitiesFile),
                .. entries.Select(entry => new ProgressGuardPath("--entity-path", Path.Combine(Path.GetFullPath(repository), entry.Path.Replace('/', Path.DirectorySeparatorChar)), ProgressGuard.Tree))]);

            stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            cancel = (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                Volatile.Write(ref interrupted, true);
                stop.Cancel();
            };
            Console.CancelKeyPress += cancel;
            var token = stop.Token;

            var label = batch ? $"{entries.Count} entities from {Path.GetFullPath(entitiesFile!)}" : entries[0].Path;
            progress = ProgressWriter.Begin("resolve-release-entity", $"{label} in {Path.GetFullPath(repository)}", progressPath, "resolve-release-entity",
                options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);

            progress.Progress("resolving repository root");
            var root = (await Git.RunAsync(repository, token, ["rev-parse", "--show-toplevel"])).Line;

            progress.Progress("resolving base and head commits");
            var resolvedBase = emptyTrees.Contains(baseCommit) ? baseCommit : await ResolveCommitAsync(baseCommit);
            var resolvedHead = await ResolveCommitAsync(options.Single("headcommit") ?? "HEAD");

            progress.Count("classifying entities", new ProgressCounts(entries.Count, 0, 0, entries.Count, 0), $"checking existence of {entries.Count} {(entries.Count == 1 ? "entity" : "entities")}");
            var paths = entries.Select(entry => entry.Path).Distinct(StringComparer.Ordinal).ToArray();
            var atBase = await ExistingAsync(resolvedBase, paths);
            var atHead = await ExistingAsync(resolvedHead, paths);
            var final = includeWorktree
                ? paths.Where(path => Path.Exists(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))).ToHashSet(StringComparer.Ordinal)
                : atHead;

            // A path in both states changed when any file at or below it differs. Each diff covers every entity at once;
            // a single entity limits it to a literal pathspec, so Git compares only that entity.
            var surviving = paths.Where(path => atBase.Contains(path) && final.Contains(path)).ToArray();
            var changed = new HashSet<string>(StringComparer.Ordinal);
            if (surviving.Length > 0)
            {
                string[] scope = batch ? [] : ["--", $":(top,literal){paths[0]}"];
                progress.Progress("comparing base and head");
                AddChangedPaths(changed, await GitAsync(["diff", "--name-only", "-z", "--no-renames", resolvedBase, resolvedHead, .. scope]));
                if (includeWorktree && surviving.Any(path => !changed.Contains(path)))
                {
                    progress.Progress("comparing pending changes");
                    AddChangedPaths(changed, await GitAsync(["diff", "--name-only", "-z", "--no-renames", resolvedHead, .. scope]));
                    AddChangedPaths(changed, await GitAsync(["ls-files", "--others", "--exclude-standard", "-z", .. scope]));
                }
            }

            var results = entries.Select(entry =>
            {
                var baseExists = atBase.Contains(entry.Path);
                var finalExists = final.Contains(entry.Path);
                var classification = (baseExists, finalExists) switch
                {
                    (false, true) => "Added",
                    (true, false) => "Removed",
                    (true, true) when changed.Contains(entry.Path) => "Changed",
                    _ => "Unchanged",
                };
                string[] allowed = classification switch
                {
                    "Added" => ["Added"],
                    "Removed" => ["Removed"],
                    "Changed" => ["Changed", "Deprecated", "Fixed", "Security"],
                    _ => [],
                };
                return new Outcome(entry, baseExists, finalExists, classification, allowed);
            }).ToArray();

            if (!batch)
            {
                var outcome = results[0];
                if (outcome.Rejected)
                {
                    throw new ArgumentException($"Entity '{outcome.Entry.Path}' is {outcome.Classification} from the resolved base to the final state; section '{outcome.Entry.Section}' is invalid. Allowed sections: {string.Join(", ", outcome.Allowed)}. Regenerate the outcome from the full release scope.");
                }

                var single = new JsonObject
                {
                    ["entity_path"] = outcome.Entry.Path,
                    ["base_commit"] = resolvedBase,
                    ["head_commit"] = resolvedHead,
                    ["include_worktree"] = includeWorktree,
                    ["base_exists"] = outcome.BaseExists,
                    ["final_exists"] = outcome.FinalExists,
                    ["classification"] = outcome.Classification,
                    ["allowed_sections"] = Names(outcome.Allowed),
                };
                await Console.Out.WriteLineAsync(single.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                Finished(progress, 0, $"{outcome.Classification} ({outcome.Entry.Path})", entries.Count, 0);
                return 0;
            }

            var rejected = results.Where(outcome => outcome.Rejected).ToArray();
            var checks = results.Count(outcome => outcome.Entry.Section is not null);
            var counts = new JsonObject();
            foreach (var name in classifications) counts[name] = results.Count(outcome => outcome.Classification == name);
            var result = new JsonObject
            {
                ["base_commit"] = resolvedBase,
                ["head_commit"] = resolvedHead,
                ["include_worktree"] = includeWorktree,
                ["entity_count"] = results.Length,
                ["classification_counts"] = counts,
                ["section_checks"] = checks,
                ["section_failures"] = rejected.Length,
                ["entities"] = new JsonArray([.. results.Select(outcome =>
                {
                    var item = new JsonObject
                    {
                        ["entity_path"] = outcome.Entry.Path,
                        ["base_exists"] = outcome.BaseExists,
                        ["final_exists"] = outcome.FinalExists,
                        ["classification"] = outcome.Classification,
                        ["allowed_sections"] = Names(outcome.Allowed),
                    };
                    if (outcome.Entry.Section is not null)
                    {
                        item["section"] = outcome.Entry.Section;
                        item["section_valid"] = !outcome.Rejected;
                    }

                    return (JsonNode)item;
                })]),
            };
            await Console.Out.WriteLineAsync(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            var tally = string.Join(", ", classifications.Select(name => $"{counts[name]} {name}"));
            if (rejected.Length == 0)
            {
                Finished(progress, 0, $"{results.Length} entities: {tally}; {checks} of {checks} sections valid", entries.Count, 0);
                return 0;
            }

            var listed = string.Join("; ", rejected.Take(10).Select(outcome => $"{outcome.Entry.Path} is {outcome.Classification}, not {outcome.Entry.Section} (allowed: {(outcome.Allowed.Length == 0 ? "none" : string.Join(", ", outcome.Allowed))})"));
            var more = rejected.Length > 10 ? $"; and {rejected.Length - 10} more" : string.Empty;
            Finished(progress, 2, $"{rejected.Length} of {checks} proposed sections rejected: {listed}{more}. Regenerate those outcomes from the full release scope.", entries.Count, rejected.Length);
            return 2;

            Task<Git.Result> GitAsync(string[] arguments) => Git.RunAsync(root, token, arguments);

            async Task<string> ResolveCommitAsync(string reference)
            {
                var result = await Git.RunAsync(root, token, ["rev-parse", "--verify", "--quiet", reference + "^{commit}"], probe: true);
                return result.Code == 0 && result.Line.Length > 0 ? result.Line : throw new ArgumentException($"Git ref does not resolve to a commit: {reference}");
            }

            // One cat-file process answers every existence question for a commit; "<name> missing" marks an absent path.
            async Task<HashSet<string>> ExistingAsync(string commit, string[] candidates)
            {
                var names = candidates.Select(path => $"{commit}:{path}").ToArray();
                var answer = await Git.RunAsync(root, token, ["cat-file", "--batch-check=%(objecttype)"], input: string.Concat(names.Select(name => name + "\n")));
                var lines = answer.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length != names.Length) throw new InvalidOperationException($"git cat-file answered {lines.Length} of {names.Length} existence checks.");
                return candidates.Where((_, index) => lines[index] != $"{names[index]} missing").ToHashSet(StringComparer.Ordinal);
            }
        }
        catch (OperationCanceledException)
        {
            var cancelled = Volatile.Read(ref interrupted);
            var message = cancelled ? "The entity check was cancelled before it finished." : $"The entity check timed out after {seconds} seconds.";
            if (progress is null) await Console.Error.WriteLineAsync(message);
            else if (cancelled) progress.Cancelled(message, new { exitCode = 1, summary = message });
            else progress.Failed(message, new { exitCode = 1, summary = message });
            return 1;
        }
        catch (UsageException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 1;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or IOException)
        {
            if (progress is not null) progress.Failed(exception.Message, new { exitCode = 1, summary = exception.Message });
            else await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }
        finally
        {
            if (cancel is not null) Console.CancelKeyPress -= cancel;
            progress?.Dispose();
            stop?.Dispose();
        }

        // The terminal snapshot counts every entity, and the rejected ones as failed; exit code 2 is a complete result.
        static void Finished(ProgressWriter progress, int exitCode, string summary, int total, int rejected)
        {
            progress.Count("classifying entities", new ProgressCounts(total, total - rejected, rejected, 0, 0), $"classified {total} {(total == 1 ? "entity" : "entities")}");
            progress.Finish(exitCode == 0, summary, new { exitCode, summary });
        }

        static string NormalizeEntity(string entityPath, string location)
        {
            var normalized = entityPath.Replace('\\', '/').Trim('/');
            var segments = normalized.Split('/');
            if (normalized.Length == 0 || Path.IsPathRooted(entityPath) || segments.Any(segment => segment is "" or "." or ".."))
            {
                throw new ArgumentException($"{location}EntityPath must be a non-empty repository-relative path without parent traversal: {entityPath}");
            }

            return normalized;
        }

        static string? SectionName(string? section, string location)
        {
            if (section is null) return null;
            string[] names = ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security"];
            return names.FirstOrDefault(name => name.Equals(section.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"{location}--section must be one of {string.Join(", ", names)}.");
        }

        static List<Entry> ReadEntries(string file)
        {
            var entries = new List<Entry>();
            var number = 0;
            foreach (var line in File.ReadLines(file))
            {
                number++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                var fields = line.Split('\t');
                var location = $"--entities-file line {number}: ";
                if (fields.Length > 2) throw new ArgumentException($"{location}expected a path, optionally followed by one tab and a section.");
                entries.Add(new Entry(NormalizeEntity(fields[0], location), fields.Length == 2 ? SectionName(fields[1], location) : null));
            }

            return entries.Count > 0 ? entries : throw new ArgumentException($"--entities-file '{file}' lists no entities.");
        }

        // Records every changed path together with each folder that contains it, so a folder entity matches any change below it.
        static void AddChangedPaths(HashSet<string> changed, Git.Result diff)
        {
            foreach (var path in diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                for (var current = path.TrimEnd('/'); current.Length > 0 && changed.Add(current);)
                {
                    var slash = current.LastIndexOf('/');
                    if (slash < 0) break;
                    current = current[..slash];
                }
            }
        }

        static JsonArray Names(string[] names) => new([.. names.Select(name => JsonValue.Create(name))]);
    }
}

/// <summary>One entity to classify and, when <see cref="Section"/> is set, the changelog section proposed for it.</summary>
internal sealed record Entry(string Path, string? Section);

internal sealed record Outcome(Entry Entry, bool BaseExists, bool FinalExists, string Classification, string[] Allowed)
{
    public bool Rejected => Entry.Section is not null && !Allowed.Contains(Entry.Section);
}
