using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitRemotePr;

/// <summary>Shared JSON property names and command tokens for the <c>git-remote-pr</c> workflow.</summary>
internal static class PullRequestFields
{
    public const string Action = "action";
    public const string Assignee = "assignee";
    public const string Assignees = "assignees";
    public const string AssignmentWrite = "assignment_write";
    public const string Base = "base";
    public const string BaseSha = "base_sha";
    public const string Body = "body";
    public const string ChangedFileCount = "changed_file_count";
    public const string ChangedFiles = "changed_files";
    public const string CommitCount = "commit_count";
    public const string CoAuthorTrailers = "co_author_trailers";
    public const string Commits = "commits";
    public const string ComparisonBaseSha = "comparison_base_sha";
    public const string Description = "description";
    public const string Draft = "draft";
    public const string Edit = "edit";
    public const string ExistingPr = "existing_pr";
    public const string Files = "files";
    public const string FileVerification = "file_verification";
    public const string Head = "head";
    public const string HeadRemote = "head_remote";
    public const string HeadRepository = "head_repository";
    public const string HeadSha = "head_sha";
    public const string MergeBase = "merge_base";
    public const string MetadataWrite = "metadata_write";
    public const string Number = "number";
    public const string Operation = "operation";
    public const string Prepare = "prepare";
    public const string PublishedChangedFileCount = "published_changed_file_count";
    public const string PublishedCommitCount = "published_commit_count";
    public const string PublishedFiles = "published_files";
    public const string PublishedFilesCapped = "published_files_capped";
    public const string PublishedOnly = "published_only";
    public const string PushRequired = "push_required";
    public const string RemoteBranch = "remote_branch";
    public const string RemoteSha = "remote_sha";
    public const string Repository = "repository";
    public const string SetUpstreamRequired = "set_upstream_required";
    public const string State = "state";
    public const string Template = "template";
    public const string TemplatePath = "template_path";
    public const string Title = "title";
    public const string Url = "url";
}

/// <summary>The deterministic rules of the workflow. Nothing here starts a process or touches the network.</summary>
internal static partial class PullRequestRules
{
    public const string ApprovalPlaceholder = "{{APPROVAL_ID}}";

    public const string Create = "CREATE";

    public const string Update = "UPDATE";

    public const string EditTitle = PullRequestFields.Title;

    /// <summary>A targeted change of an existing description.</summary>
    public const string EditDescription = PullRequestFields.Description;

    /// <summary>A complete replacement of an existing description, held to the same rules as the description of a new pull request.</summary>
    public const string EditFullDescription = "full-description";

    public const string EditAssignee = PullRequestFields.Assignee;

    private static readonly string[] EditFields = [EditTitle, EditDescription, EditFullDescription, EditAssignee];

    private static readonly string[] SnapshotPrFields = [PullRequestFields.Number, PullRequestFields.State, PullRequestFields.HeadSha, PullRequestFields.BaseSha, PullRequestFields.Draft];

    private static readonly string[] IntentFields =
    [
        "schema", "snapshot_key", "evidence_file", "evidence_hash", "body_file", "body_hash", "preview_file", PullRequestFields.Repository, PullRequestFields.Action, PullRequestFields.Base,
        PullRequestFields.HeadRepository, PullRequestFields.Head, PullRequestFields.Edit, PullRequestFields.Template, PullRequestFields.Title, PullRequestFields.Draft, PullRequestFields.Assignee,
        PullRequestFields.PushRequired, PullRequestFields.SetUpstreamRequired, PullRequestFields.MetadataWrite, PullRequestFields.AssignmentWrite,
        "existing_pr_number", "existing_pr_url", PullRequestFields.CommitCount, PullRequestFields.ChangedFileCount, PullRequestFields.FileVerification, "review_hash",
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
    public static string[] GetEdits(JsonObject? existing, string? edit, bool hasTitle, bool hasBody, bool hasChanges)
    {
        var requested = (edit ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (existing is null)
        {
            if (edit is not null || hasChanges) throw new InvalidOperationException("--edit and --changes-file apply to an open pull request, and this branch has none.");
            return hasTitle && hasBody ? [] : throw new InvalidOperationException("A new pull request needs both --title and --body-file.");
        }

        if (edit is not null && requested.Length == 0) throw new InvalidOperationException($"--edit names no field. Use {string.Join(", ", EditFields)}.");
        if (requested.FirstOrDefault(field => !EditFields.Contains(field, StringComparer.Ordinal)) is { } unknown)
        {
            throw new InvalidOperationException($"Unknown --edit field '{unknown}'. Use {string.Join(", ", EditFields)}.");
        }

        if (requested.Contains(EditDescription) && requested.Contains(EditFullDescription)) throw new InvalidOperationException("--edit accepts either description or full-description, not both.");
        AssertContent(existing, PullRequestFields.Title, EditTitle, "--title", requested.Contains(EditTitle), hasTitle);
        AssertContent(existing, PullRequestFields.Description, EditDescription, "--changes-file", requested.Contains(EditDescription), hasChanges);
        AssertContent(existing, PullRequestFields.Description, EditFullDescription, "--body-file", requested.Contains(EditFullDescription), hasBody);
        return [.. EditFields.Where(requested.Contains)];
    }

    private static void AssertContent(JsonObject existing, string name, string field, string option, bool authorized, bool supplied)
    {
        if (authorized && !supplied) throw new InvalidOperationException($"--edit {field} needs {option}.");
        if (supplied && !authorized)
        {
            throw new InvalidOperationException($"{Text(existing[PullRequestFields.Url])} is already open and keeps its {name}. {option} needs --edit {field}, which only an explicit request to change that field authorizes.");
        }
    }

    /// <summary>
    /// Refuses when the open pull request that preparation found, or its absence, calls for another operation than the one
    /// the user authorized: a request to change a pull request never creates one, and a request to create one never changes another.
    /// </summary>
    public static void AssertOperation(string? operation, JsonObject? existing, string head, int? unpushed)
    {
        if (operation == Update && existing is null)
        {
            throw new InvalidOperationException($"{head} has no open pull request to change. Nothing was written. Creating one, which also publishes the branch and assigns it, needs its own request.");
        }

        if (operation == Create && existing is not null)
        {
            throw new InvalidOperationException($"{Text(existing[PullRequestFields.Url])} is already open for {head}, so none is created. Its title, description and assignees are unchanged, and {unpushed ?? 0} local commits are not pushed. Changing it or pushing to it needs its own request.");
        }
    }

    private static bool EditsBody(string[] edits) => edits.Contains(EditDescription) || edits.Contains(EditFullDescription);

    public static IEnumerable<string> GetPreserved(string[] edits)
    {
        if (!edits.Contains(EditTitle)) yield return PullRequestFields.Title;
        if (!EditsBody(edits)) yield return PullRequestFields.Description;
        if (!edits.Contains(EditAssignee)) yield return PullRequestFields.Assignees;
        yield return "labels, milestone, reviewers and comments";
    }

    /// <summary>The GitHub fields behind <paramref name="edits"/>: those whose change by someone else must end an approval.</summary>
    public static IEnumerable<string> GetEditedPrFields(string[] edits)
    {
        if (edits.Contains(EditTitle)) yield return PullRequestFields.Title;
        if (EditsBody(edits)) yield return PullRequestFields.Body;
        if (edits.Contains(EditAssignee)) yield return PullRequestFields.Assignees;
    }

    /// <summary>Whether local <c>HEAD</c> has commits that GitHub does not, also when the evidence leaves them out.</summary>
    public static bool HasUnpushedCommits(JsonObject evidence) => evidence["unpushed_commit_count"] is not JsonValue count || count.GetValue<int>() > 0;

    /// <summary>Whether the compared head itself is not on GitHub, so that text written from this evidence would describe unpublished changes.</summary>
    public static bool CoversUnpublishedCommits(JsonObject evidence) => Text(evidence[PullRequestFields.RemoteSha]) != Text(evidence[PullRequestFields.HeadSha]);

    /// <summary>Checks the access that the planned writes need. An account can often edit a pull request without being able to push to it or to be assigned.</summary>
    public static void AssertAccess(JsonObject evidence, bool push, bool assign)
    {
        if (push && !Flag(evidence["can_push"])) throw new InvalidOperationException($"Authenticated account {Text(evidence[PullRequestFields.Assignee])} cannot push to {Text(evidence[PullRequestFields.HeadRepository])}.");
        if (assign && Text(evidence["assignee_error"]) is { } error)
        {
            throw new InvalidOperationException($"Authenticated account {Text(evidence[PullRequestFields.Assignee])} is not assignable in {Text(evidence[PullRequestFields.Repository])}. GitHub assignee preflight failed: {error}");
        }
    }

    public static void AssertDraft(JsonObject? existing, bool draft)
    {
        if (draft && existing is not null && !Flag(existing[PullRequestFields.Draft])) throw new InvalidOperationException("An existing ready PR cannot be converted to draft by this workflow.");
    }

    /// <summary>The template behind a complete description. Only that content depends on one, so nothing else fails when several exist.</summary>
    public static string? GetTemplate(JsonObject evidence, string? chosen, bool isGenerated)
    {
        string[] candidates = [.. Names(evidence["template_candidates"])];
        if (chosen is null)
        {
            return isGenerated && candidates.Length > 0
                ? throw new InvalidOperationException($"Multiple PR templates exist without a default: {string.Join(", ", candidates)}. Ask which PR type to use, then name its template with --template <path>.")
                : Text(evidence[PullRequestFields.TemplatePath]);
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
        var existing = evidence[PullRequestFields.ExistingPr] as JsonObject;
        var isGenerated = IsGeneratedBody(existing, edits);
        var current = isGenerated ? string.Empty : Text(existing![PullRequestFields.Body]) ?? string.Empty;
        if (isGenerated && string.IsNullOrWhiteSpace(body)) throw new InvalidOperationException("PR title and body must both be nonempty.");
        var known = DiffHunk().Matches(current).GroupBy(match => match.Value, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        if (DiffHunk().Matches(body).GroupBy(match => match.Value, StringComparer.Ordinal).Any(group => group.Count() > known.GetValueOrDefault(group.Key)))
        {
            throw new InvalidOperationException("PR body adds a non-portable diffhunk reference.");
        }

        if (isGenerated) AssertThemeCoverage(evidence, body);
    }

    /// <summary>
    /// Applies a targeted edit: each change replaces the one place where the description holds its <c>old</c> text, and
    /// everything that no change quotes stays byte-for-byte as it is, so an edit of one paragraph cannot rewrite another.
    /// Exact matching runs before any line-ending normalization; normalized matching is used only when the exact text is
    /// absent and matches unambiguously. When the changes together quote a whole description of several paragraphs, that is
    /// a replacement and needs the scope for one.
    /// </summary>
    public static (string Body, bool ReplacesAll) ApplyChanges(string current, JsonNode? changes)
    {
        if (changes is not JsonArray { Count: > 0 } array || array.Any(change => Text(change?["old"]) is null || Text(change?["new"]) is null))
        {
            throw new InvalidOperationException("""The changes file must hold a JSON array of changes, each with the text to replace and its replacement: [{"old": "Tuesday", "new": "Thursday"}].""");
        }

        if (string.IsNullOrWhiteSpace(current) && array.Count == 1 && Text(array[0]!["old"])!.Length == 0)
        {
            return (AdaptReplacement(Text(array[0]!["new"])!, DetectEnding(current, 0, current.Length)), false);
        }

        (string Normalized, int[] Map)? normalized = null;
        var resolved = new List<(int Start, int Length, string Old, string Replacement)>(array.Count);
        foreach (var change in array)
        {
            var rawOld = Text(change!["old"])!;
            var rawNew = Text(change["new"])!;
            var (start, length) = LocateSpan(current, rawOld, ref normalized);
            resolved.Add((start, length, rawOld, AdaptReplacement(rawNew, DetectEnding(current, start, length))));
        }

        resolved.Sort(static (left, right) =>
        {
            var byStart = left.Start.CompareTo(right.Start);
            return byStart != 0 ? byStart : left.Length.CompareTo(right.Length);
        });

        var body = new StringBuilder();
        var kept = new StringBuilder();
        var position = 0;
        foreach (var (start, length, old, replacement) in resolved)
        {
            if (start < position) throw new InvalidOperationException($"Two changes overlap at '{Excerpt(old)}'. Combine them into one.");
            kept.Append(current, position, start - position);
            body.Append(current, position, start - position).Append(replacement);
            position = start + length;
        }

        kept.Append(current, position, current.Length - position);
        body.Append(current, position, current.Length - position);
        var replacesAll = string.IsNullOrWhiteSpace(kept.ToString());
        var paragraphs = ParagraphBreak().Split(current.Trim()).Length;
        return replacesAll && paragraphs > 1
            ? throw new InvalidOperationException($"These changes quote all {paragraphs} paragraphs of the description, which replaces the whole of it. Quote only the text that changes. A complete replacement is --edit {EditFullDescription}, which only an explicit request for one authorizes.")
            : (body.ToString(), replacesAll);
    }

    private static (int Start, int Length) LocateSpan(string current, string rawOld, ref (string Normalized, int[] Map)? normalized)
    {
        if (rawOld.Length == 0) throw new InvalidOperationException("A change has no old text. To add text, quote what stands next to it and repeat that in the new text.");
        var exact = IndexOfExact(current, rawOld, 0);
        if (exact >= 0)
        {
            return IndexOfExact(current, rawOld, exact + 1) < 0
                ? (exact, rawOld.Length)
                : throw new InvalidOperationException($"The description contains '{Excerpt(rawOld)}' more than once. Quote more of the text around the place that changes.");
        }

        normalized ??= NormalizeWithMap(current);
        var (normText, map) = normalized.Value;
        var normOld = rawOld.Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = normText.IndexOf(normOld, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException($"The description does not contain '{Excerpt(rawOld)}'. Quote the text exactly as current-description.md has it.");
        if (normText.IndexOf(normOld, start + 1, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidOperationException($"The description contains '{Excerpt(rawOld)}' more than once. Quote more of the text around the place that changes.");
        }

        var originalStart = map[start];
        return (originalStart, map[start + normOld.Length] - originalStart);
    }

    private static int IndexOfExact(string current, string target, int startIndex)
    {
        for (var index = startIndex; index <= current.Length - target.Length;)
        {
            var found = current.IndexOf(target, index, StringComparison.Ordinal);
            if (found < 0) return -1;
            var splitsStart = target[0] == '\n' && found > 0 && current[found - 1] == '\r';
            var splitsEnd = target[^1] == '\r' && found + target.Length < current.Length && current[found + target.Length] == '\n';
            if (!splitsStart && !splitsEnd) return found;
            index = found + 1;
        }

        return -1;
    }

    private static (string Normalized, int[] Map) NormalizeWithMap(string text)
    {
        var builder = new StringBuilder(text.Length);
        var map = new List<int>(text.Length + 1);
        var i = 0;
        while (i < text.Length)
        {
            map.Add(i);
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                builder.Append('\n');
                i += 2;
            }
            else
            {
                builder.Append(text[i]);
                i++;
            }
        }

        map.Add(text.Length);
        return (builder.ToString(), [.. map]);
    }

    private static string? DetectEnding(string current, int start, int length)
    {
        var hasCrlf = false;
        var hasBareLf = false;
        var end = start + length;
        for (var i = start; i < end; i++)
        {
            if (current[i] != '\n') continue;
            if (i > start && current[i - 1] == '\r') hasCrlf = true;
            else hasBareLf = true;
        }

        if (hasCrlf && hasBareLf) return null;
        if (hasCrlf) return "\r\n";
        if (hasBareLf) return "\n";

        var after = current.IndexOf('\n', end);
        if (after >= 0) return after > 0 && current[after - 1] == '\r' ? "\r\n" : "\n";
        if (start > 0)
        {
            var before = current.LastIndexOf('\n', start - 1);
            if (before >= 0) return before > 0 && current[before - 1] == '\r' ? "\r\n" : "\n";
        }

        return null;
    }

    private static string AdaptReplacement(string replacement, string? ending) =>
        ending is null
            ? replacement
            : replacement.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", ending, StringComparison.Ordinal);

    private static string Excerpt(string text)
    {
        var line = text.Trim().Split('\n')[0].TrimEnd('\r');
        return line.Length > 60 ? line[..60] + "..." : line;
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

    /// <summary>
    /// The repository of a push URL. Unlike the address that identifies a remote, it may carry credentials, a port or the SSH
    /// host for port 443, which all lead to the same repository.
    /// </summary>
    public static string? GetPushRepository(string url) => GetGitHubRepository(url) ?? (PushUrl().Match(url) is { Success: true } match ? match.Groups["repo"].Value : null);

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
        var pr = evidence[PullRequestFields.ExistingPr] as JsonObject;
        var paths = new JsonArray();
        foreach (var file in Files(evidence)) paths.Add($"{Text(file["status"])}:{Text(file["old_path"])}:{Text(file["path"])}");
        var fields = new JsonObject();
        foreach (var name in new[] { PullRequestFields.Repository, PullRequestFields.HeadRepository, PullRequestFields.Base, PullRequestFields.Head, PullRequestFields.HeadRemote, PullRequestFields.RemoteBranch, PullRequestFields.SetUpstreamRequired, PullRequestFields.Assignee, PullRequestFields.TemplatePath, PullRequestFields.BaseSha, PullRequestFields.HeadSha, PullRequestFields.RemoteSha, PullRequestFields.MergeBase, PullRequestFields.PublishedCommitCount, PullRequestFields.PublishedChangedFileCount })
        {
            fields[name] = Clone(evidence[name]);
        }

        foreach (var name in SnapshotPrFields.Concat(GetEditedPrFields(edits))) fields["pr_" + name] = Clone(pr?[name]);
        fields["paths"] = paths;
        if (evidence[PullRequestFields.PublishedFiles] is JsonArray published)
        {
            var publishedPaths = new JsonArray();
            foreach (var file in published.OfType<JsonObject>()) publishedPaths.Add($"{Text(file["status"])}:{Text(file["old_path"])}:{Text(file["path"])}");
            fields[PullRequestFields.PublishedFiles] = publishedPaths;
        }

        return Hash(Utf8.GetBytes(Canonical(fields)));
    }

    public static string GetDrift(JsonObject approved, JsonObject current)
    {
        var lines = new List<string>();
        foreach (var (label, value) in new[] { ("Approved", approved), ("Current", current) })
        {
            lines.Add($"{label} snapshot:");
            lines.Add($"- HEAD: {Text(value[PullRequestFields.HeadSha])}");
            lines.Add($"- Base: {Text(value[PullRequestFields.Base])} ({Text(value[PullRequestFields.BaseSha])})");
            lines.Add($"- Commits: {Canonical(value[PullRequestFields.CommitCount])}");
            lines.Add($"- Changed files: {Canonical(value[PullRequestFields.ChangedFileCount])}");
        }

        foreach (var name in new[] { PullRequestFields.Repository, PullRequestFields.HeadRepository, PullRequestFields.Head, PullRequestFields.HeadRemote, PullRequestFields.RemoteBranch, PullRequestFields.RemoteSha, PullRequestFields.SetUpstreamRequired, PullRequestFields.MergeBase, PullRequestFields.Assignee, PullRequestFields.TemplatePath, PullRequestFields.PublishedCommitCount, PullRequestFields.PublishedChangedFileCount })
        {
            if (!SameJson(approved[name], current[name])) lines.Add($"- {name}: {Canonical(approved[name])} -> {Canonical(current[name])}");
        }

        if (!SameJson(approved[PullRequestFields.PublishedFiles], current[PullRequestFields.PublishedFiles]))
        {
            lines.Add("- published_files: hosted PR file inventory differs from the approved snapshot.");
        }

        var before = approved[PullRequestFields.ExistingPr] as JsonObject;
        var after = current[PullRequestFields.ExistingPr] as JsonObject;
        if (before is not null && after is not null)
        {
            foreach (var name in new[] { PullRequestFields.Number, PullRequestFields.Url, PullRequestFields.State, PullRequestFields.Title, PullRequestFields.Draft, PullRequestFields.HeadSha, PullRequestFields.BaseSha, PullRequestFields.Assignees })
            {
                if (!SameJson(before[name], after[name])) lines.Add($"- PR {name}: {Canonical(before[name])} -> {Canonical(after[name])}");
            }

            if (!SameJson(before[PullRequestFields.Body], after[PullRequestFields.Body])) lines.Add("- PR body: complete body differs from the approved snapshot.");
        }
        else if (before is not null || after is not null)
        {
            lines.Add($"- Existing PR present: {before is not null} -> {after is not null}");
        }

        return string.Join('\n', lines);
    }

    public static IEnumerable<JsonObject> Files(JsonObject evidence) => (evidence[PullRequestFields.Files] as JsonArray ?? []).OfType<JsonObject>();

    internal static string Canonical(JsonNode? node) => Clone(node)?.ToJsonString(Compact) ?? "null";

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

    [GeneratedRegex(@"^(?:https?://(?:[^@/\s]*@)?github\.com(?::\d+)?|ssh://(?:[^@/\s]*@)?(?:ssh\.)?github\.com(?::\d+)?)/(?<repo>[^/\s]+/[^/\s]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PushUrl();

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
