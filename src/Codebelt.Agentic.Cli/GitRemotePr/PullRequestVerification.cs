using System.Text.Json.Nodes;

namespace Codebelt.Agentic.Cli.GitRemotePr;

/// <summary>
/// Authoritative published file-inventory normalization and verification shared across preparation, planning and post-write
/// checks. GitHub's pull-request files endpoint returns at most <see cref="FilesApiCap"/> entries across all pages.
/// </summary>
internal static class PullRequestVerification
{
    public const int FilesApiCap = 3000;

    public const string CompleteStatus = "complete";

    public const string CappedStatus = "capped";

    public static string PlannedStatus(int changedFileCount) =>
        changedFileCount > FilesApiCap ? CappedStatus : CompleteStatus;

    public static string? CappedNote(int totalFileCount, int verifiedFileCount) =>
        totalFileCount > FilesApiCap
            ? $"GitHub's pull-request files API returns at most {FilesApiCap} files; verified the total count ({totalFileCount}) and path, status, and rename source for {verifiedFileCount} listed files."
            : null;

    /// <summary>
    /// Reads and validates a hosted pull request's commit count, total changed-file count and listed files before any write.
    /// Rejects incomplete pagination below <see cref="FilesApiCap"/> and duplicate or missing paths.
    /// </summary>
    public static (PublishedInventory Inventory, int Commits) ReadHostedInventory(JsonObject pr, JsonObject[] listedFiles)
    {
        var commits = ReadRequiredCount(pr, PullRequestFields.Commits, "Hosted pull request verification");
        var totalFiles = ReadRequiredCount(pr, PullRequestFields.ChangedFiles, "Hosted pull request verification");
        var entries = ParseHostedFiles(listedFiles, totalFiles, "Hosted pull request verification");
        return (new PublishedInventory(totalFiles, entries, totalFiles > FilesApiCap, "hosted"), commits);
    }

    public static JsonArray ToJsonArray(FileEntry[] files) =>
        new([.. files.Select(file => (JsonNode)new JsonObject
        {
            ["path"] = file.Path,
            ["status"] = file.Status,
            ["old_path"] = file.PreviousPath,
        })]);

    /// <summary>Builds the expected published inventory from the local <c>base...head</c> diff for creation or push.</summary>
    public static PublishedInventory FromLocalComparison(JsonObject evidence)
    {
        var entries = PullRequestRules.Files(evidence)
            .Select(file => new FileEntry(
                PullRequestRules.Text(file["path"])!,
                NormalizeGitStatus(PullRequestRules.Text(file["status"])),
                PullRequestRules.Text(file["old_path"])))
            .ToArray();
        return new PublishedInventory(entries.Length, entries, entries.Length > FilesApiCap, "local");
    }

    /// <summary>Builds the expected published inventory from the pre-write hosted PR snapshot for metadata-only operations.</summary>
    public static PublishedInventory FromHostedEvidence(JsonObject evidence)
    {
        var totalFiles = ReadRequiredCount(evidence, PullRequestFields.PublishedChangedFileCount, "Post-write verification");
        var entries = (evidence[PullRequestFields.PublishedFiles] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(file => new FileEntry(
                PullRequestRules.Text(file["path"])!,
                PullRequestRules.Text(file["status"]),
                PullRequestRules.Text(file["old_path"])))
            .ToArray();
        return new PublishedInventory(totalFiles, entries, totalFiles > FilesApiCap, "hosted");
    }

    /// <summary>
    /// Says how evidence of the published head differs from the comparison that GitHub shows, or returns <see langword="null"/>
    /// when it is that comparison. The head and the base commit that GitHub recorded decide, because with another one the
    /// same paths can stand for other changes. The files are a cross-check. A rename counts as a removal and an addition,
    /// because GitHub and Git may detect renames differently, and above <see cref="FilesApiCap"/> the listed files and the total count.
    /// </summary>
    public static string? DescribeMismatch(JsonObject evidence)
    {
        var shownHead = PullRequestRules.Text(evidence[PullRequestFields.ExistingPr]?[PullRequestFields.HeadSha]);
        var comparedHead = PullRequestRules.Text(evidence[PullRequestFields.HeadSha]);
        if (shownHead != comparedHead)
        {
            return $"GitHub shows head commit {shownHead ?? "(unknown)"}, and the evidence has {comparedHead ?? "(unknown)"}. The branch changed while it was read, or GitHub has not caught up with a push: prepare again.";
        }

        var recorded = PullRequestRules.Text(evidence[PullRequestFields.ExistingPr]?[PullRequestFields.BaseSha]);
        if (string.IsNullOrEmpty(recorded) || PullRequestRules.Text(evidence[PullRequestFields.ComparisonBaseSha]) != recorded)
        {
            return $"GitHub compares it with base commit {recorded ?? "(unknown)"}, which cannot be compared with the head here. In a shallow clone, git fetch --unshallow brings the missing history.";
        }

        var hosted = FromHostedEvidence(evidence);
        var compared = Changes(FromLocalComparison(evidence));
        var shown = Changes(hosted);
        var missing = shown.Keys.Where(path => !compared.ContainsKey(path));
        var extra = hosted.IsCapped ? [] : compared.Keys.Where(path => !shown.ContainsKey(path));
        var different = shown.Where(pair => compared.TryGetValue(pair.Key, out var change) && change != pair.Value).Select(pair => pair.Key);
        // GitHub counts a rename once, so its total never exceeds the number of paths of the same comparison.
        var count = compared.Count < hosted.TotalCount ? $"GitHub counts {hosted.TotalCount} changed files, and the evidence has {compared.Count} paths." : null;
        string[] differences = [.. new[] { Name("Only on GitHub", missing), Name("Only in the evidence", extra), Name("Changed differently on GitHub", different), count }.OfType<string>()];
        return differences.Length == 0 ? null : string.Join(' ', differences);

        static Dictionary<string, string> Changes(PublishedInventory inventory)
        {
            var changes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in inventory.Files)
            {
                changes[file.Path] = file.Status switch { "added" or "renamed" or "copied" => "added", "removed" => "removed", _ => "modified" };
                if (file is { Status: "renamed", PreviousPath: { } previous }) changes.TryAdd(previous, "removed");
            }

            return changes;
        }

        static string? Name(string label, IEnumerable<string> found)
        {
            const int Named = 10;
            string[] paths = [.. found.Order(StringComparer.Ordinal)];
            if (paths.Length == 0) return null;
            var rest = paths.Length > Named ? $" and {paths.Length - Named} more" : string.Empty;
            return $"{label}: {string.Join(", ", paths.Take(Named))}{rest}.";
        }
    }

    /// <summary>
    /// Verifies GitHub's post-write pull-request totals and file listing against the authoritative expected inventory.
    /// Rejects count drift, incomplete pagination below <see cref="FilesApiCap"/>, missing or duplicate paths, and status
    /// or rename mismatches. Never reports <see cref="CompleteStatus"/> when <paramref name="expected"/> exceeds the API cap.
    /// </summary>
    public static VerificationOutcome VerifyInventory(PublishedInventory expected, JsonObject actualPr, JsonObject[] actualFiles, int? expectedCommits = null)
    {
        var actualChangedFiles = ReadRequiredCount(actualPr, PullRequestFields.ChangedFiles, "Post-write verification");
        if (actualChangedFiles != expected.TotalCount)
        {
            throw new InvalidOperationException($"Post-write verification: GitHub reports {actualChangedFiles} changed files, expected {expected.TotalCount}.");
        }

        if (expectedCommits is not null)
        {
            var actualCommits = ReadRequiredCount(actualPr, PullRequestFields.Commits, "Post-write verification");
            if (actualCommits != expectedCommits.Value)
            {
                throw new InvalidOperationException($"Post-write verification: GitHub reports {actualCommits} commits, expected {expectedCommits.Value}.");
            }
        }

        var actualEntries = ParseHostedFiles(actualFiles, expected.TotalCount, "Post-write verification");
        var expectedByPath = expected.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        foreach (var actual in actualEntries)
        {
            if (!expectedByPath.TryGetValue(actual.Path, out var match))
            {
                throw new InvalidOperationException($"Post-write verification: changed path '{actual.Path}' is unexpected on GitHub.");
            }

            if (match.Status is not null && actual.Status != match.Status)
            {
                throw new InvalidOperationException($"Post-write verification: status differs for '{actual.Path}'.");
            }

            if (match.Status == "renamed" && actual.PreviousPath != match.PreviousPath)
            {
                throw new InvalidOperationException($"Post-write verification: rename source differs for '{actual.Path}'.");
            }
        }

        var status = expected.IsCapped ? CappedStatus : CompleteStatus;
        return new VerificationOutcome(status, actualEntries.Length, actualChangedFiles, CappedNote(actualChangedFiles, actualEntries.Length));
    }

    public static string? NormalizeGitStatus(string? gitStatus)
    {
        if (string.IsNullOrEmpty(gitStatus)) return null;
        return gitStatus[0] switch
        {
            'A' => "added",
            'M' => "modified",
            'D' => "removed",
            'R' => "renamed",
            'C' => "copied",
            'T' => "changed",
            _ => null,
        };
    }

    private static FileEntry[] ParseHostedFiles(JsonObject[] listedFiles, int totalFiles, string prefix)
    {
        var expectedListed = Math.Min(totalFiles, FilesApiCap);
        if (listedFiles.Length != expectedListed)
        {
            if (totalFiles > FilesApiCap && listedFiles.Length < FilesApiCap)
            {
                throw new InvalidOperationException($"{prefix}: GitHub returned {listedFiles.Length} file entries, fewer than the {FilesApiCap}-file API cap for a {totalFiles}-file pull request (incomplete pagination).");
            }

            throw new InvalidOperationException($"{prefix}: GitHub lists {listedFiles.Length} files, expected {expectedListed} (of {totalFiles} changed files).");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new FileEntry[listedFiles.Length];
        for (var i = 0; i < listedFiles.Length; i++)
        {
            var file = listedFiles[i];
            var path = PullRequestRules.Text(file["filename"]);
            if (string.IsNullOrEmpty(path) || !seen.Add(path))
            {
                throw new InvalidOperationException($"{prefix}: changed path '{path}' is missing or duplicated on GitHub.");
            }

            entries[i] = new FileEntry(path, PullRequestRules.Text(file["status"]), PullRequestRules.Text(file["previous_filename"]));
        }

        return entries;
    }

    private static int ReadRequiredCount(JsonObject source, string field, string prefix) =>
        source[field] is JsonValue value && value.TryGetValue<int>(out var count) && count >= 0
            ? count
            : throw new InvalidOperationException($"{prefix}: GitHub did not return a valid '{field}' count.");

    internal sealed record FileEntry(string Path, string? Status, string? PreviousPath);

    internal sealed record PublishedInventory(int TotalCount, FileEntry[] Files, bool IsCapped, string Source);

    internal sealed record VerificationOutcome(string Status, int VerifiedFileCount, int TotalFileCount, string? Note);
}
