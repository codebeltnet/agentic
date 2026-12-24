using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitRemotePr;

/// <summary>The deterministic rules of the workflow. Nothing here starts a process or touches the network.</summary>
internal static partial class PullRequestRules
{
    public const string ApprovalPlaceholder = "{{APPROVAL_ID}}";

    public const string EditTitle = "title";

    /// <summary>A targeted change of an existing description.</summary>
    public const string EditDescription = "description";

    /// <summary>A complete replacement of an existing description, held to the same rules as the description of a new pull request.</summary>
    public const string EditFullDescription = "full-description";

    public const string EditAssignee = "assignee";

    private static readonly string[] EditFields = [EditTitle, EditDescription, EditFullDescription, EditAssignee];

    private static readonly string[] SnapshotPrFields = ["number", "state", "head_sha", "base_sha", "draft"];

    private static readonly string[] IntentFields =
    [
        "schema", "snapshot_key", "evidence_file", "evidence_hash", "body_file", "body_hash", "preview_file", "repository", "action", "base",
        "head_repository", "head", "edit", "template", "title", "draft", "assignee", "push_required", "set_upstream_required", "metadata_write", "assignment_write",
        "existing_pr_number", "existing_pr_url", "commit_count", "changed_file_count", "review_hash",
    ];

    public static readonly UTF8Encoding Utf8 = new(false);

    public static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true };

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string HashFile(string path) => Hash(File.ReadAllBytes(path));

    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    public static bool SameJson(JsonNode? left, JsonNode? right) => Canonical(left) == Canonical(right);

    public static IEnumerable<string> Names(JsonNode? array) => (array as JsonArray ?? []).Select(item => Text(item) ?? string.Empty);

    /// <summary>
    /// The fields of an open pull request that this plan may write, in a fixed order. Others may have reviewed or changed
    /// what is there, so content for a field that <paramref name="edit"/> does not name is an error, never a silent write.
    /// </summary>
    public static string[] GetEdits(JsonObject? existing, string? edit, bool hasTitle, bool hasBody)
    {
        var requested = (edit ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (existing is null)
        {
            if (edit is not null) throw new InvalidOperationException("--edit applies to an open pull request, and this branch has none. Create one with --title and --body-file.");
            return hasTitle && hasBody ? [] : throw new InvalidOperationException("A new pull request needs both --title and --body-file.");
        }

        if (edit is not null && requested.Length == 0) throw new InvalidOperationException($"--edit names no field. Use {string.Join(", ", EditFields)}.");
        if (requested.FirstOrDefault(field => !EditFields.Contains(field, StringComparer.Ordinal)) is { } unknown)
        {
            throw new InvalidOperationException($"Unknown --edit field '{unknown}'. Use {string.Join(", ", EditFields)}.");
        }

        if (requested.Contains(EditDescription) && requested.Contains(EditFullDescription)) throw new InvalidOperationException("--edit accepts either description or full-description, not both.");
        AssertContent(existing, "title", EditTitle, "--title", requested.Contains(EditTitle), hasTitle);
        AssertContent(existing, "description", $"{EditDescription} or {EditFullDescription}", "--body-file", EditsBody(requested), hasBody);
        return [.. EditFields.Where(requested.Contains)];
    }

    private static void AssertContent(JsonObject existing, string name, string field, string option, bool authorized, bool supplied)
    {
        if (authorized && !supplied) throw new InvalidOperationException($"--edit {field} needs {option}.");
        if (supplied && !authorized)
        {
            throw new InvalidOperationException($"{Text(existing["url"])} is already open and keeps its {name}. {option} needs --edit {field}, which only an explicit request to change that field authorizes.");
        }
    }

    private static bool EditsBody(string[] edits) => edits.Contains(EditDescription) || edits.Contains(EditFullDescription);

    public static IEnumerable<string> GetPreserved(string[] edits)
    {
        if (!edits.Contains(EditTitle)) yield return "title";
        if (!EditsBody(edits)) yield return "description";
        if (!edits.Contains(EditAssignee)) yield return "assignees";
        yield return "labels, milestone, reviewers and comments";
    }

    /// <summary>The GitHub fields behind <paramref name="edits"/>: those whose change by someone else must end an approval.</summary>
    public static IEnumerable<string> GetEditedPrFields(string[] edits)
    {
        if (edits.Contains(EditTitle)) yield return "title";
        if (EditsBody(edits)) yield return "body";
        if (edits.Contains(EditAssignee)) yield return "assignees";
    }

    /// <summary>Whether local <c>HEAD</c> has commits that GitHub does not, also when the evidence leaves them out.</summary>
    public static bool HasUnpushedCommits(JsonObject evidence) => Text(evidence["remote_sha"]) != Text(evidence["local_head_sha"]);

    /// <summary>Whether the compared head itself is not on GitHub, so that text written from this evidence would describe unpublished changes.</summary>
    public static bool CoversUnpublishedCommits(JsonObject evidence) => Text(evidence["remote_sha"]) != Text(evidence["head_sha"]);

    /// <summary>Checks the access that the planned writes need. An account can often edit a pull request without being able to push to it or to be assigned.</summary>
    public static void AssertAccess(JsonObject evidence, bool push, bool assign)
    {
        if (push && !Flag(evidence["can_push"])) throw new InvalidOperationException($"Authenticated account {Text(evidence["assignee"])} cannot push to {Text(evidence["head_repository"])}.");
        if (assign && Text(evidence["assignee_error"]) is { } error)
        {
            throw new InvalidOperationException($"Authenticated account {Text(evidence["assignee"])} is not assignable in {Text(evidence["repository"])}. GitHub assignee preflight failed: {error}");
        }
    }

    public static void AssertDraft(JsonObject? existing, bool draft)
    {
        if (draft && existing is not null && !Flag(existing["draft"])) throw new InvalidOperationException("An existing ready PR cannot be converted to draft by this workflow.");
    }

    /// <summary>The template behind a complete description. Only that content depends on one, so nothing else fails when several exist.</summary>
    public static string? GetTemplate(JsonObject evidence, string? chosen, bool isGenerated)
    {
        string[] candidates = [.. Names(evidence["template_candidates"])];
        if (chosen is null)
        {
            return isGenerated && candidates.Length > 0
                ? throw new InvalidOperationException($"Multiple PR templates exist without a default: {string.Join(", ", candidates)}. Ask which PR type to use, then name its template with --template <path>.")
                : Text(evidence["template_path"]);
        }

        if (isGenerated && candidates.Contains(chosen, StringComparer.Ordinal)) return chosen;
        var choices = candidates.Length > 0 ? string.Join(", ", candidates) : "none needed";
        throw new InvalidOperationException($"--template chooses between several templates for a complete description. '{chosen}' is no such choice here: {choices}.");
    }

    /// <summary>Whether this workflow writes the whole description, so that its structure and theme rules apply.</summary>
    public static bool IsGeneratedBody(JsonObject? existing, string[] edits) => existing is null || edits.Contains(EditFullDescription);

    /// <summary>
    /// Checks a description that this workflow is about to write. A complete one has to meet every rule. A targeted change is
    /// answerable only for what it changes: text that others left there stays, whatever today's rules say about it.
    /// </summary>
    public static void AssertBody(JsonObject evidence, string[] edits, string body)
    {
        var existing = evidence["existing_pr"] as JsonObject;
        var isGenerated = IsGeneratedBody(existing, edits);
        var current = isGenerated ? string.Empty : Text(existing!["body"]) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            if (isGenerated) throw new InvalidOperationException("PR title and body must both be nonempty.");
            var paragraphs = ParagraphBreak().Split(current.Trim()).Length;
            if (paragraphs > 1) throw new InvalidOperationException($"The body file is empty and would clear all {paragraphs} paragraphs of the description. A targeted change removes only what the request names.");
        }

        var known = DiffHunk().Matches(current).GroupBy(match => match.Value, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        if (DiffHunk().Matches(body).GroupBy(match => match.Value, StringComparer.Ordinal).Any(group => group.Count() > known.GetValueOrDefault(group.Key)))
        {
            throw new InvalidOperationException("PR body adds a non-portable diffhunk reference.");
        }

        if (isGenerated) AssertThemeCoverage(evidence, body);
    }

    public static string GetTitle(string branch)
    {
        if (string.IsNullOrWhiteSpace(branch)) throw new InvalidOperationException("Head branch is empty.");
        var title = branch.Replace('-', ' ').Replace('_', ' ');
        return char.ToUpperInvariant(title[0]) + title[1..];
    }

    public static string? GetGitHubRepository(string url)
    {
        var match = HttpsOrSshUrl().Match(url);
        if (!match.Success) match = ScpUrl().Match(url);
        return match.Success ? match.Groups["repo"].Value : null;
    }

    public static void AssertBodyStructure(string body)
    {
        var hasOpening = false;
        var openingEnded = false;
        var hasBullet = false;
        string? theme = null;
        foreach (var line in body.Split('\n').Select(line => line.EndsWith('\r') ? line[..^1] : line))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                openingEnded |= hasOpening;
                continue;
            }

            var heading = ThemeHeading().Match(line);
            if (heading.Success && heading.Groups["theme"].Value.Trim().Length > 0)
            {
                if (!hasOpening) throw new InvalidOperationException("PR body structure: exactly one opening prose paragraph is required before the first theme.");
                if (theme is not null && !hasBullet) throw new InvalidOperationException($"PR body structure: theme '{theme}' needs at least one dash bullet.");
                theme = heading.Groups["theme"].Value.Trim();
                hasBullet = false;
                continue;
            }

            if (OtherHeading().IsMatch(line)) throw new InvalidOperationException("PR body structure: thematic headings must use **<Reviewer theme>:**.");
            if (theme is not null)
            {
                if (!DashBullet().IsMatch(line)) throw new InvalidOperationException($"PR body structure: only dash bullets are allowed beneath '{theme}'; prose paragraphs are not allowed.");
                hasBullet = true;
            }
            else
            {
                if (openingEnded || NotProse().IsMatch(line)) throw new InvalidOperationException("PR body structure: exactly one opening prose paragraph is required before the first theme.");
                hasOpening = true;
            }
        }

        if (!hasOpening) throw new InvalidOperationException("PR body structure: an opening prose paragraph is required.");
        if (theme is null) throw new InvalidOperationException("PR body structure: at least one thematic heading is required.");
        if (!hasBullet) throw new InvalidOperationException($"PR body structure: theme '{theme}' needs at least one dash bullet.");
        if (ClosingSummary().IsMatch(theme)) throw new InvalidOperationException($"PR body structure: redundant final summary section '{theme}' is not allowed.");
    }

    public static IReadOnlyList<(string Theme, string[] Paths)> GetThemes(JsonObject evidence) =>
    [
        .. Files(evidence)
            .Where(file => !string.IsNullOrWhiteSpace(Text(file["theme"])))
            .GroupBy(file => Text(file["theme"])!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, group.Select(file => Text(file["path"])!).ToArray())),
    ];

    public static string[] GetUnassignedPaths(JsonObject evidence) =>
        [.. Files(evidence).Where(file => string.IsNullOrWhiteSpace(Text(file["theme"]))).Select(file => Text(file["path"])!)];

    public static void AssertThemeCoverage(JsonObject evidence, string body)
    {
        var errors = new List<string>();
        var unassigned = GetUnassignedPaths(evidence);
        if (unassigned.Length > 0) errors.Add($"Unassigned paths: {string.Join(", ", unassigned)}. Assign a reviewer theme to each path.");
        foreach (var (theme, paths) in GetThemes(evidence))
        {
            if (!body.Contains(theme.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Missing theme '{theme}' ({paths.Length} paths: {string.Join(", ", paths)}). Use this phrase in a heading or bullet, or correct the coverage map.");
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Theme coverage failed (case-insensitive literal matching; Markdown heading punctuation may surround the phrase):\n" + string.Join('\n', errors));
        }
    }

    /// <summary>Only the generated third line and the final line are slots. Matching text in the proposed title or body is never touched.</summary>
    public static string SetApprovalSlots(string preview, string expectedId, string replacementId)
    {
        var lines = preview.Split('\n');
        if (lines.Length < 4 || lines[2] != $"Approval ID: {expectedId}" || lines[^1] != $"To approve this exact preview, reply: approve {expectedId}")
        {
            throw new InvalidOperationException("Prepared preview approval-ID slots are invalid.");
        }

        lines[2] = $"Approval ID: {replacementId}";
        lines[^1] = $"To approve this exact preview, reply: approve {replacementId}";
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Fixed property order and JSON types form the canonical write intent. Artifact paths scope the transaction to its
    /// workspace. <c>review_hash</c> binds the normalized preview; <c>preview_hash</c> checks the final file separately.
    /// </summary>
    public static string GetApprovalId(JsonObject plan)
    {
        var intent = new JsonObject();
        foreach (var name in IntentFields) intent[name] = Clone(plan[name]);
        return "APR-" + Hash(Utf8.GetBytes(Canonical(intent)))[..12];
    }

    /// <summary>
    /// The state that an approval depends on. Of the editorial fields it covers only those the plan edits, so a colleague's
    /// change to the description ends the approval of a description edit but not of a title edit.
    /// </summary>
    public static string GetSnapshotKey(JsonObject evidence, string[] edits)
    {
        var pr = evidence["existing_pr"] as JsonObject;
        var paths = new JsonArray();
        foreach (var file in Files(evidence)) paths.Add($"{Text(file["status"])}:{Text(file["old_path"])}:{Text(file["path"])}");
        var fields = new JsonObject();
        foreach (var name in new[] { "repository", "head_repository", "base", "head", "head_remote", "remote_branch", "set_upstream_required", "assignee", "template_path", "base_sha", "head_sha", "remote_sha", "merge_base" })
        {
            fields[name] = Clone(evidence[name]);
        }

        foreach (var name in SnapshotPrFields.Concat(GetEditedPrFields(edits))) fields["pr_" + name] = Clone(pr?[name]);
        fields["paths"] = paths;
        return Hash(Utf8.GetBytes(Canonical(fields)));
    }

    public static string GetDrift(JsonObject approved, JsonObject current)
    {
        var lines = new List<string>();
        foreach (var (label, value) in new[] { ("Approved", approved), ("Current", current) })
        {
            lines.Add($"{label} snapshot:");
            lines.Add($"- HEAD: {Text(value["head_sha"])}");
            lines.Add($"- Base: {Text(value["base"])} ({Text(value["base_sha"])})");
            lines.Add($"- Commits: {Canonical(value["commit_count"])}");
            lines.Add($"- Changed files: {Canonical(value["changed_file_count"])}");
        }

        foreach (var name in new[] { "repository", "head_repository", "head", "head_remote", "remote_branch", "remote_sha", "set_upstream_required", "merge_base", "assignee", "template_path" })
        {
            if (!SameJson(approved[name], current[name])) lines.Add($"- {name}: {Canonical(approved[name])} -> {Canonical(current[name])}");
        }

        var before = approved["existing_pr"] as JsonObject;
        var after = current["existing_pr"] as JsonObject;
        if (before is not null && after is not null)
        {
            foreach (var name in new[] { "number", "url", "state", "title", "draft", "head_sha", "base_sha", "assignees" })
            {
                if (!SameJson(before[name], after[name])) lines.Add($"- PR {name}: {Canonical(before[name])} -> {Canonical(after[name])}");
            }

            if (!SameJson(before["body"], after["body"])) lines.Add("- PR body: complete body differs from the approved snapshot.");
        }
        else if (before is not null || after is not null)
        {
            lines.Add($"- Existing PR present: {before is not null} -> {after is not null}");
        }

        return string.Join('\n', lines);
    }

    public static IEnumerable<JsonObject> Files(JsonObject evidence) => (evidence["files"] as JsonArray ?? []).OfType<JsonObject>();

    private static string Canonical(JsonNode? node) => Clone(node)?.ToJsonString(Compact) ?? "null";

    /// <summary>Rebuilds a node from plain values, so a parsed node and a freshly created one always serialize alike.</summary>
    private static JsonNode? Clone(JsonNode? node) => node switch
    {
        null => null,
        JsonObject value => new JsonObject(value.Select(pair => KeyValuePair.Create(pair.Key, Clone(pair.Value)))),
        JsonArray value => new JsonArray([.. value.Select(Clone)]),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(text),
        JsonValue value when value.TryGetValue<bool>(out var flag) => JsonValue.Create(flag),
        JsonValue value when value.TryGetValue<long>(out var number) => JsonValue.Create(number),
        JsonValue value when value.TryGetValue<int>(out var number) => JsonValue.Create((long)number),
        _ => node.DeepClone(),
    };

    [GeneratedRegex(@"^(?:https?://|ssh://git@)github\.com[:/](?<repo>[^/]+/[^/]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HttpsOrSshUrl();

    [GeneratedRegex(@"^git@github\.com:(?<repo>[^/]+/[^/]+?)(?:\.git)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScpUrl();

    [GeneratedRegex(@"\r?\n(?:[ \t]*\r?\n)+")]
    private static partial Regex ParagraphBreak();

    [GeneratedRegex(@"diffhunk://[^\s)\]>""']*")]
    private static partial Regex DiffHunk();

    [GeneratedRegex(@"^\*\*(?<theme>[^*]+):\*\*\s*$")]
    private static partial Regex ThemeHeading();

    [GeneratedRegex(@"^\s*(?:#{1,6}\s|\*\*|__)")]
    private static partial Regex OtherHeading();

    [GeneratedRegex(@"^-\s+\S")]
    private static partial Regex DashBullet();

    [GeneratedRegex(@"^\s*(?:[-+*]\s|\d+[.)]\s|>|`{3}|~{3}|\|)|^(?:\t| {4})")]
    private static partial Regex NotProse();

    [GeneratedRegex(@"^(?:changes?\s+summary|summary(?:\s+of\s+changes)?|conclusion)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClosingSummary();
}
