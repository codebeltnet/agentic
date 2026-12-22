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

    private static readonly string[] IntentFields =
    [
        "schema", "snapshot_key", "evidence_file", "evidence_hash", "body_file", "body_hash", "preview_file", "repository", "action", "base",
        "head_repository", "head", "title", "draft", "assignee", "push_required", "set_upstream_required", "metadata_write", "assignment_write",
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

    public static string GetSnapshotKey(JsonObject evidence)
    {
        var pr = evidence["existing_pr"] as JsonObject;
        var paths = new JsonArray();
        foreach (var file in Files(evidence)) paths.Add($"{Text(file["status"])}:{Text(file["old_path"])}:{Text(file["path"])}");
        var fields = new JsonObject();
        foreach (var name in new[] { "repository", "head_repository", "base", "head", "head_remote", "remote_branch", "set_upstream_required", "assignee", "template_path", "base_sha", "head_sha", "remote_sha", "merge_base" })
        {
            fields[name] = Clone(evidence[name]);
        }

        foreach (var name in new[] { "number", "state", "head_sha", "base_sha", "title", "body", "draft" }) fields["pr_" + name] = Clone(pr?[name]);
        fields["pr_assignees"] = Clone(pr?["assignees"]) ?? new JsonArray();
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
