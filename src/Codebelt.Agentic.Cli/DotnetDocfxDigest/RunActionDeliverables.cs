using System.Text.Json;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

// Two separate questions about run-action files:
//   1. Classification: is this path maintained documentation source, or generated output?
//   2. Correctness: is the content valid, and is the delivery complete?
// Classification never depends on whether generation has succeeded.
internal static class DocfxRunActionDeliverables
{
    public const string SettingsFileName = "run-actions.settings.json";
    public const string ManifestFileName = "run-actions.manifest.json";
    public const string MaterializerFileName = "BuildRunActions.ps1";
    public const string MaterializedDirectoryName = "run-actions";

    private const string ToolbarFileName = "run-actions.js";
    private const string ToolbarImport = "import './run-actions.js';";
    private const string OverlayTemplate = "templates/modern";
    private const string RunGenerator = "Run `dnx Codebelt.Agentic.Cli --yes -- docfx --generate-run-actions` and resolve what it reports.";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private sealed record ManifestEntry(string Id, string? ExampleId, string? Source);

    public static string MaterializedDirectory(string docfxWorkspace) => Path.Combine(docfxWorkspace, MaterializedDirectoryName);

    public static bool IsMaterializedOutput(string docfxWorkspace, string path) =>
        IsPathUnderDirectory(path, MaterializedDirectory(docfxWorkspace));

    public static bool IsSource(string repoRoot, string docfxPath, string docfxWorkspace, string candidate)
    {
        if (PathsEqual(candidate, Path.Combine(docfxWorkspace, SettingsFileName)) ||
            PathsEqual(candidate, Path.Combine(docfxWorkspace, ManifestFileName)) ||
            PathsEqual(candidate, Path.Combine(docfxWorkspace, MaterializerFileName)))
        {
            return true;
        }

        if (PathsEqual(candidate, Path.Combine(repoRoot, ".gitignore")) ||
            PathsEqual(candidate, Path.Combine(docfxWorkspace, ".gitignore")))
        {
            return IgnoresOnlyMaterializedOutput(docfxWorkspace, candidate);
        }

        var publicDirectory = EffectiveTemplatePublicDirectory(repoRoot, docfxPath, docfxWorkspace);
        if (PathsEqual(candidate, Path.Combine(publicDirectory, ToolbarFileName)))
        {
            return true;
        }

        // The generator creates main.js only in its own overlay. Every other main.js belongs to the consumer.
        var overlayPublic = Path.GetFullPath(Path.Combine(docfxWorkspace, OverlayTemplate, "public"));
        return PathsEqual(candidate, Path.Combine(overlayPublic, "main.js")) &&
               PathsEqual(publicDirectory, overlayPublic) &&
               ReadTextOrEmpty(candidate).Contains(ToolbarImport, StringComparison.Ordinal);
    }

    // Broken content is always an error. An incomplete delivery is an error for repair-csrun, which promises that
    // delivery, and a warning for every other operation.
    public static void Validate(
        string repoRoot,
        string docfxPath,
        string docfxWorkspace,
        ValidationWorkspace workspace,
        ScopePlan scope,
        bool csrunRequested,
        IReadOnlyCollection<BehavioralInventoryItem> inventory,
        Report report)
    {
        var settingsPath = Path.Combine(docfxWorkspace, SettingsFileName);
        var manifestPath = Path.Combine(docfxWorkspace, ManifestFileName);
        var delivery = csrunRequested ? report.Errors : report.Warnings;
        var recipeUids = ValidateSettings(repoRoot, settingsPath, report);
        var runnable = csrunRequested
            ? inventory.Where(i => i.HasOwnerUid && i.ApplicableTransports.Count > 0).ToList()
            : [];

        List<ManifestEntry> entries = [];
        if (File.Exists(manifestPath))
        {
            if (ReadManifest(repoRoot, manifestPath, report) is not { } read)
            {
                return;
            }

            entries = read;
            ValidateEntries(repoRoot, manifestPath, runnable, entries, report);
            if (entries.Count > 0)
            {
                ValidateSourceSet(repoRoot, docfxPath, docfxWorkspace, delivery);
            }
        }
        else if (runnable.Count > 0 ||
                 recipeUids.Any(uid => uid.Length == 0 ? !scope.HasUidScope : scope.IncludesUid(uid)))
        {
            delivery.Add(new Diagnostic("RUN_ACTION_MANIFEST_MISSING", Rel(repoRoot, manifestPath), null,
                $"Run actions are not generated yet: there are recipes or runnable examples, but no {ManifestFileName}. {RunGenerator} Never create this file by hand."));
        }

        ValidateAssociations(repoRoot, workspace, scope, entries, report);
    }

    // Wrappers that are already tracked are invisible to the new-file check, so they are reported here.
    public static void ValidateTrackedWrappers(string repoRoot, string docfxWorkspace, IReadOnlyCollection<string> trackedFiles, Report report)
    {
        if (trackedFiles.Count == 0)
        {
            return;
        }

        var directory = NormalizeDocfxPath(Rel(repoRoot, MaterializedDirectory(docfxWorkspace)));
        var enriched = File.Exists(Path.Combine(docfxWorkspace, ManifestFileName));
        var remedy = enriched
            ? $"Run `git rm -r --cached {directory}` and ignore `/{directory}/`."
            : $"This is the older layout without {ManifestFileName}. It stays usable until the run actions are regenerated.";
        (enriched ? report.Errors : report.Warnings).Add(new Diagnostic("RUN_ACTION_WRAPPER_COMMITTED", directory, null,
            $"Git tracks {trackedFiles.Count} generated file(s) under {directory}. Run scripts are created at DocFX build time. {remedy}"));
    }

    // Mirrors docfx.cs --generate-run-actions: the last configured template within the repository with public/main.js,
    // otherwise the overlay it creates.
    private static string EffectiveTemplatePublicDirectory(string repoRoot, string docfxPath, string docfxWorkspace)
    {
        var effective = Path.GetFullPath(Path.Combine(docfxWorkspace, OverlayTemplate, "public"));
        foreach (var template in ReadTemplates(docfxPath))
        {
            var directory = Path.GetFullPath(Path.Combine(docfxWorkspace, template, "public"));
            if (IsPathUnderDirectory(directory, repoRoot) && File.Exists(Path.Combine(directory, "main.js")))
            {
                effective = directory;
            }
        }

        return effective;
    }

    private static List<string> ReadTemplates(string docfxPath) =>
        ReadBuildProperty(docfxPath, "template", template =>
            (template.ValueKind == JsonValueKind.Array ? template.EnumerateArray().ToArray() : [template])
            .Where(value => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            .Select(value => value.GetString()!)
            .ToList()) ?? [];

    private static T? ReadBuildProperty<T>(string docfxPath, string name, Func<JsonElement, T> read)
    {
        if (!TryParseDocfxJson(docfxPath, out var document, out _))
        {
            return default;
        }

        using (document)
        {
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.Object &&
                   build.TryGetProperty(name, out var property)
                ? read(property)
                : default;
        }
    }

    // A broader new ignore file could hide scratch files from the new-file check, so only rules for run-actions/ qualify.
    private static bool IgnoresOnlyMaterializedOutput(string docfxWorkspace, string ignoreFile)
    {
        var relative = NormalizeDocfxPath(Path.GetRelativePath(Path.GetDirectoryName(ignoreFile)!, MaterializedDirectory(docfxWorkspace)));
        var rules = ReadTextOrEmpty(ignoreFile).Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && line[0] != '#')
            .ToList();
        return rules.Count > 0 && rules.All(rule =>
            Regex.IsMatch(rule, "^/?" + Regex.Escape(relative) + @"(?:/\*{0,2})?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)));
    }

    private static List<string> ValidateSettings(string repoRoot, string settingsPath, Report report)
    {
        var uids = new List<string>();
        if (!File.Exists(settingsPath))
        {
            return uids;
        }

        void Invalid(string problem) => report.Errors.Add(new Diagnostic("RUN_ACTION_SETTINGS_INVALID", Rel(repoRoot, settingsPath), null,
            $"{problem} Correct the recipe file. It is maintained documentation source, so do not delete it."));

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(settingsPath), JsonOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("examples", out var examples) || examples.ValueKind != JsonValueKind.Array)
            {
                Invalid("The recipe file must be a JSON object with an 'examples' array.");
                return uids;
            }

            var number = 0;
            foreach (var recipe in examples.EnumerateArray())
            {
                number++;
                if (DescribeRecipeProblem(recipe) is { } problem)
                {
                    Invalid($"Recipe {number}: {problem}");
                }
                else if (!Has(recipe, "intrinsicLimitation"))
                {
                    uids.Add(ReadJsonString(recipe, "uid")?.Trim() ?? string.Empty);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Invalid($"The recipe file cannot be read: {ex.Message}");
        }

        return uids;
    }

    private static string? DescribeRecipeProblem(JsonElement recipe)
    {
        if (recipe.ValueKind != JsonValueKind.Object)
        {
            return "a recipe must be a JSON object.";
        }

        if (!Regex.IsMatch(ReadJsonString(recipe, "sourceSha256")?.Trim() ?? string.Empty, "^[0-9A-Fa-f]{64}$", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return "'sourceSha256' must be the 64-character SHA-256 of the displayed C#.";
        }

        if (Has(recipe, "harness"))
        {
            return "'harness' is no longer supported; move the executable C# into the displayed sample.";
        }

        var executable = Has(recipe, "manifest") || Has(recipe, "repository") || Has(recipe, "hostHarness") ||
                         string.Equals(ReadJsonString(recipe, "mode"), "host", StringComparison.OrdinalIgnoreCase);
        if (Has(recipe, "intrinsicLimitation"))
        {
            return executable ? "'intrinsicLimitation' cannot be combined with an execution recipe." : null;
        }

        return executable ? null : "a recipe needs 'manifest', 'hostHarness', 'repository' or 'intrinsicLimitation'.";
    }

    // Null, false and blank values count as absent, which is how the generator reads optional properties.
    private static bool Has(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind is not (JsonValueKind.Null or JsonValueKind.False) &&
        !(value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));

    private static List<ManifestEntry>? ReadManifest(string repoRoot, string manifestPath, Report report)
    {
        string problem;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath), JsonOptions);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("examples", out var examples) && examples.ValueKind == JsonValueKind.Array &&
                examples.EnumerateArray().All(e => e.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(ReadJsonString(e, "id"))))
            {
                return examples.EnumerateArray()
                    .Select(e => new ManifestEntry(ReadJsonString(e, "id")!, ReadJsonString(e, "exampleId")?.Trim(), ReadEntrySource(e)))
                    .ToList();
            }

            problem = "It must be a JSON object with an 'examples' array whose entries have an 'id'.";
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            problem = ex.Message;
        }

        report.Errors.Add(new Diagnostic("RUN_ACTION_MANIFEST_INVALID", Rel(repoRoot, manifestPath), null,
            $"The generated run-action manifest is not usable. {problem} {RunGenerator}"));
        return null;
    }

    private static string? ReadEntrySource(JsonElement entry) =>
        ReadJsonString(entry, "source") ??
        (entry.TryGetProperty("manifest", out var manifest) && manifest.ValueKind == JsonValueKind.Object
            ? ReadJsonString(manifest, "source")
            : null);

    private static void ValidateEntries(string repoRoot, string manifestPath, List<BehavioralInventoryItem> runnable,
        List<ManifestEntry> entries, Report report)
    {
        foreach (var item in runnable)
        {
            // Older manifests have no example ids, so their entries are recognized by the code they run.
            var entry = entries.FirstOrDefault(e => string.Equals(e.ExampleId, item.ExampleId, StringComparison.OrdinalIgnoreCase)) ??
                        entries.FirstOrDefault(e => e.ExampleId is null && Runs(e.Source, item.Code));
            if (entry is null)
            {
                report.Errors.Add(new Diagnostic("RUN_ACTION_ENTRY_MISSING", item.File, item.Namespace,
                    $"Runnable example '{item.ExampleId}' has no entry in {Rel(repoRoot, manifestPath)}. {RunGenerator}", uid: item.Uid));
            }
            else if ((item.BoundRunActionId is not null && entry.Id != item.BoundRunActionId) ||
                     (entry.Source is not null && !Runs(entry.Source, item.Code)))
            {
                report.Errors.Add(new Diagnostic("RUN_ACTION_ENTRY_STALE", item.File, item.Namespace,
                    $"The entry for '{item.ExampleId}' in {Rel(repoRoot, manifestPath)} was generated from different C#. {RunGenerator}", uid: item.Uid));
            }
        }
    }

    private static void ValidateSourceSet(string repoRoot, string docfxPath, string docfxWorkspace, List<Diagnostic> delivery)
    {
        void Missing(string path, string what) => delivery.Add(new Diagnostic("RUN_ACTION_SOURCE_MISSING", Rel(repoRoot, path), null,
            $"A clean checkout cannot reproduce the run actions: {what}. {RunGenerator}"));

        var materializer = Path.Combine(docfxWorkspace, MaterializerFileName);
        if (!File.Exists(materializer))
        {
            Missing(materializer, "the build-time script that writes the run scripts is missing");
        }

        var publicDirectory = EffectiveTemplatePublicDirectory(repoRoot, docfxPath, docfxWorkspace);
        var toolbar = Path.Combine(publicDirectory, ToolbarFileName);
        if (!File.Exists(toolbar))
        {
            Missing(toolbar, "the toolbar module is missing from the effective template");
        }

        var main = Path.Combine(publicDirectory, "main.js");
        if (!ReadTextOrEmpty(main).Contains(ToolbarImport, StringComparison.Ordinal))
        {
            Missing(main, "the effective template's main.js does not import the toolbar module");
        }

        if (!ReadBuildProperty(docfxPath, "resource", r => r.GetRawText().Contains(MaterializedDirectoryName + "/**", StringComparison.Ordinal)))
        {
            Missing(docfxPath, $"build.resource does not publish {MaterializedDirectoryName}/**");
        }
    }

    private static void ValidateAssociations(string repoRoot, ValidationWorkspace workspace, ScopePlan scope,
        List<ManifestEntry> entries, Report report)
    {
        var knownIds = entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var file in workspace.MarkdownFiles.Where(f => !scope.HasUidScope || scope.IncludesMarkdownFile(f)))
        {
            var normalized = workspace.ReadMarkdown(file).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var blocks = Regex.Matches(normalized,
                "<!-- docfx-run-actions:start -->(?<block>.*?)<!-- docfx-run-actions:end -->", RegexOptions.Singleline, TimeSpan.FromSeconds(5));
            if (blocks.Count == 0)
            {
                continue;
            }

            List<OverwriteSection>? sections = null;
            List<(int ClosingEndOffset, bool InScope)>? fencedExamples = null;
            if (scope.HasUidScope)
            {
                sections = ExtractOverwriteSections(file, normalized);
                fencedExamples = MapFenceScopes(repoRoot, workspace, scope, file, normalized, sections);
            }

            var staleIds = blocks
                .Where(block => !scope.HasUidScope || IsBlockInScope(normalized, block.Index, scope, sections!, fencedExamples!))
                .SelectMany(block => Regex.Matches(block.Groups["block"].Value, "data-example-id=\"(?<id>[^\"]+)\"", RegexOptions.None, TimeSpan.FromSeconds(5)))
                .Select(match => match.Groups["id"].Value)
                .Where(id => !knownIds.Contains(id))
                .Distinct(StringComparer.Ordinal);
            foreach (var id in staleIds)
            {
                report.Errors.Add(new Diagnostic("RUN_ACTION_ASSOCIATION_STALE", Rel(repoRoot, file), null,
                    $"The run-action links for '{id}' have no entry in {ManifestFileName}, so the linked scripts will not exist. {RunGenerator}"));
            }
        }
    }

    private static List<(int ClosingEndOffset, bool InScope)> MapFenceScopes(
        string repoRoot,
        ValidationWorkspace workspace,
        ScopePlan scope,
        string file,
        string normalized,
        List<OverwriteSection> sections)
    {
        var fences = ExtractFences(file, normalized);
        if (fences.Count == 0)
        {
            return [];
        }

        var lines = normalized.Split('\n');
        var lineStarts = new int[lines.Length];
        var offset = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            lineStarts[i] = offset;
            offset += lines[i].Length + 1;
        }

        var relFile = NormalizeDocfxPath(Rel(repoRoot, file));
        var seenByUid = new Dictionary<string, int>(StringComparer.Ordinal);
        var mapped = new List<(int ClosingEndOffset, bool InScope)>(fences.Count);
        foreach (var sample in fences)
        {
            var owner = ResolveSampleOwner(sections, sample);
            var uidKey = owner.Uid ?? relFile;
            seenByUid.TryGetValue(uidKey, out var ordinal);
            ordinal++;
            seenByUid[uidKey] = ordinal;
            var exampleId = $"{uidKey}#{ordinal}";
            var ns = LongestNamespacePrefix(owner.Uid ?? Path.GetFileNameWithoutExtension(file), workspace);
            var inScope = scope.IncludesExample(uidKey, exampleId, ns);

            var end = sample.StartLine;
            while (end < lines.Length && !lines[end].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                end++;
            }

            var closingEndOffset = end < lines.Length ? lineStarts[end] + lines[end].Length : normalized.Length;
            mapped.Add((closingEndOffset, inScope));
        }

        return mapped;
    }

    private static bool IsBlockInScope(
        string normalized,
        int blockIndex,
        ScopePlan scope,
        List<OverwriteSection> sections,
        List<(int ClosingEndOffset, bool InScope)> fencedExamples)
    {
        for (var i = fencedExamples.Count - 1; i >= 0; i--)
        {
            if (fencedExamples[i].ClosingEndOffset <= blockIndex)
            {
                if (string.IsNullOrWhiteSpace(normalized[fencedExamples[i].ClosingEndOffset..blockIndex]))
                {
                    return fencedExamples[i].InScope;
                }

                break;
            }
        }

        // Unattached blocks are skipped for unselected sections and partial-page example scopes (where scoped generation preserves sibling blocks).
        var blockLine = GetLineNumberForIndex(normalized, blockIndex);
        var section = sections.FirstOrDefault(s => blockLine >= s.BodyStartLine && blockLine <= s.BodyEndLine);
        if (section is not null && !scope.IncludesUid(section.Uid))
        {
            return false;
        }

        return fencedExamples.All(f => f.InScope);
    }

    private static bool Runs(string? source, string code) =>
        source is not null && Normalize(source).EndsWith(Normalize(code), StringComparison.Ordinal);

    private static string Normalize(string text) => text.Replace("\r\n", "\n").TrimEnd('\r', '\n');

    private static string ReadTextOrEmpty(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
