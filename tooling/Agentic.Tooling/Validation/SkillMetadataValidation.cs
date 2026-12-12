using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static partial class SkillMetadataValidation
{
    public static async Task<int> RunAsync(string root, string? reference, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        var workingTree = string.IsNullOrWhiteSpace(reference);
        var target = workingTree ? "WORKTREE" : reference!;
        var progress = new ProgressWriter(diagnostics, "validate-metadata", quiet: false, heartbeats: true, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(target);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => "reading skill definitions and fixtures", heartbeatStop.Token);
        try
        {
            var skillsRoot = Path.Combine(root, "skills");
            var tree = workingTree ? null : (await GitAsync(root, cancellationToken, "rev-parse", "--verify", "--end-of-options", target + "^{tree}")
                .ConfigureAwait(false)).TrimEnd();
            var tracked = tree is null ? null : (await GitAsync(root, cancellationToken, "ls-tree", "-r", "-z", "--name-only", tree, "--", "skills")
                .ConfigureAwait(false)).TrimEnd('\n').Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var names = tree is null
                ? Directory.EnumerateDirectories(skillsRoot).Select(path => Path.GetFileName(path)!)
                : tracked!.Select(path => path.Split('/', 3)).Where(parts => parts.Length == 3).Select(parts => parts[1]).Distinct(StringComparer.Ordinal);
            var skills = names.Order(StringComparer.Ordinal).ToArray();
            if (skills.Length == 0)
            {
                throw new InvalidDataException("The selected tree has no skills to validate.");
            }

            Task<string> ReadAsync(string path) => tree is null
                ? File.ReadAllTextAsync(Path.Combine(root, path), cancellationToken)
                : GitAsync(root, cancellationToken, "show", $"{tree}:{path}");
            bool Exists(string path) => tracked is null ? File.Exists(Path.Combine(root, path)) : tracked.Contains(path);

            var results = new List<MetadataResult>(2);
            await CheckAsync("All repo-managed skills include valid per-skill evals/evals.json", async skill =>
            {
                var path = $"skills/{skill}/evals/evals.json";
                CheckEvals(skill, path, await ReadAsync(path).ConfigureAwait(false), Exists);
            }).ConfigureAwait(false);
            await CheckAsync("All repo-managed skills keep YAML frontmatter descriptions within 1024 characters", async skill =>
            {
                var path = $"skills/{skill}/SKILL.md";
                CheckDescription(path, await ReadAsync(path).ConfigureAwait(false));
            }).ConfigureAwait(false);

            output.WriteLine(JsonSerializer.Serialize(results));
            var failed = results.Count(result => result.Status == "FAIL");
            if (failed > 0)
            {
                progress.Failed($"{failed} of {results.Count} checks failed");
                return 1;
            }

            progress.Complete($"{results.Count} checks passed for {skills.Length} skills");
            return 0;

            async Task CheckAsync(string name, Func<string, Task> check)
            {
                try
                {
                    foreach (var skill in skills)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            await check(skill).ConfigureAwait(false);
                        }
                        catch (JsonException exception)
                        {
                            throw new InvalidDataException($"skills/{skill}/evals/evals.json: {exception.Message}", exception);
                        }
                    }

                    results.Add(new MetadataResult(name, "PASS", string.Empty));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    results.Add(new MetadataResult(name, "FAIL", exception.Message));
                }

                progress.Progress($"{results.Count}/2 finished, {results.Count(result => result.Status == "FAIL")} failed");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            progress.Failed(exception.Message);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    internal static void CheckEvals(string skill, string path, string content, Func<string, bool> exists)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var metadata = document.RootElement;
        Require(HasText(metadata, "skill_name", out var name) && string.Equals(name, skill, StringComparison.OrdinalIgnoreCase),
            $"{path} has skill_name '{name}' but expected '{skill}'.");
        if (!metadata.TryGetProperty("evals", out var evals) || evals.ValueKind != JsonValueKind.Array || evals.GetArrayLength() == 0)
        {
            throw new InvalidDataException($"{path} must define at least one eval.");
        }

        foreach (var eval in evals.EnumerateArray())
        {
            if (eval.ValueKind != JsonValueKind.Object || !eval.TryGetProperty("id", out var id) ||
                (id.ValueKind != JsonValueKind.Number && (id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()))))
            {
                throw new InvalidDataException($"{path} contains an eval without id.");
            }

            Require(HasText(eval, "prompt", out _), $"{path} contains an eval without prompt.");
            Require(HasText(eval, "expected_output", out _), $"{path} contains an eval without expected_output.");
            if (eval.TryGetProperty("files", out var files) && files.ValueKind != JsonValueKind.Null)
            {
                Require(files.ValueKind == JsonValueKind.Array, $"{path} eval {id} must declare a files array.");
                foreach (var file in files.EnumerateArray())
                {
                    var fixture = file.ValueKind == JsonValueKind.String ? file.GetString()!.Trim().Replace('\\', '/') : string.Empty;
                    Require(fixture.StartsWith("evals/files/", StringComparison.Ordinal) && fixture.Length > "evals/files/".Length &&
                        !fixture.Split('/').Contains("..") && !fixture.Contains(':'),
                        $"{path} eval {id} lists an invalid fixture '{fixture}'. Fixtures must be under evals/files/.");
                    Require(exists($"skills/{skill}/{fixture}"), $"{path} eval {id} lists a missing fixture '{fixture}'.");
                }
            }

            if (eval.TryGetProperty("workspace", out var workspace) && workspace.ValueKind != JsonValueKind.Null)
            {
                Require(workspace.ValueKind == JsonValueKind.Object, $"{path} eval {id} has a non-object 'workspace'.");
                Require(!workspace.TryGetProperty("git", out var git) || git.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    $"{path} eval {id} must declare 'workspace.git' as a boolean.");
            }
        }
    }

    internal static void CheckDescription(string path, string content)
    {
        var frontmatter = Frontmatter().Match(content);
        Require(frontmatter.Success, $"{path} must include YAML frontmatter delimited by ---.");
        var description = FoldedDescription().Match(frontmatter.Groups[1].Value);
        Require(description.Success, $"{path} must include a folded YAML description block.");
        var length = string.Join(' ', description.Groups[1].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Length;
        Require(length <= 1024, $"{path} frontmatter description must be 1024 characters or fewer; found {length}.");
    }

    private static bool HasText(JsonElement element, string property, out string? text)
    {
        text = element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        return !string.IsNullOrWhiteSpace(text);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }

    private static async Task<string> GitAsync(string root, CancellationToken cancellationToken, params string[] arguments)
    {
        var output = new System.Text.StringBuilder();
        var diagnostics = new System.Text.StringBuilder();
        var result = await ChildProcess.RunAsync(new ChildProcessRequest("git", arguments, root, Timeout: TimeSpan.FromSeconds(30)),
            (line, isError) => (isError ? diagnostics : output).Append(line).Append('\n'), onStarted: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.ExitCode != 0 || result.TimedOut)
        {
            var reason = result.TimedOut ? "timed out" : $"exited {result.ExitCode}";
            throw new InvalidDataException($"git {string.Join(' ', arguments)} {reason}: {diagnostics.ToString().Trim()}");
        }

        return output.ToString();
    }

    [GeneratedRegex(@"\A---\r?\n(.*?)\r?\n---[ \t]*(?:\r?\n|\z)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Frontmatter();

    [GeneratedRegex(@"^description:[ \t]*>[ \t]*\r?\n((?:[ \t][^\r\n]*(?:\r?\n|\z))*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FoldedDescription();

    private sealed record MetadataResult(string Name, string Status, string Details);
}
