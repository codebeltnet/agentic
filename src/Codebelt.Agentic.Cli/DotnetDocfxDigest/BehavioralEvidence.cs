using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxBehavioralEvidence
{
    public static string? ReadJsonString(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static List<string> ReadJsonStringArray(JsonElement element, string name)
    {
        var list = new List<string>();
        if (element.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    list.Add(item.GetString()!.Trim());
                }
            }
        }

        return list;
    }

    public static string ResolveEvidencePath(string location, string ledgerDirectory, string repoRoot)
    {
        if (Path.IsPathRooted(location))
        {
            return location;
        }

        var fromLedger = Path.GetFullPath(location, ledgerDirectory);
        return File.Exists(fromLedger) ? fromLedger : Path.GetFullPath(location, repoRoot);
    }

    public static string ComputeSha256Hex(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string ResolveSectionBodyForFence(List<OverwriteSection> sections, SampleFence sample, string fullMarkdownText)
    {
        var matching = sections.FirstOrDefault(s =>
            sample.StartLine >= s.BodyStartLine &&
            (s.BodyEndLine == 0 || sample.StartLine <= s.BodyEndLine));
        if (matching is not null)
        {
            return matching.Body;
        }

        return fullMarkdownText;
    }

    public static string ComputeClaimSha256(string sectionBody)
    {
        var normalized = sectionBody.Replace("\r\n", "\n").Replace("\r", "\n");
        // Strip generated run-action HTML association blocks so run-action asset refreshes
        // do not falsely invalidate documentation claims.
        normalized = Regex.Replace(
            normalized,
            @"<!--\s*docfx-run-actions:start\s*-->.*?<!--\s*docfx-run-actions:end\s*-->",
            string.Empty,
            RegexOptions.Singleline | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));
        // Strip only C# code fences (tracked separately by sourceSha256); preserve prose and
        // non-C# fenced blocks (such as expected console/text/JSON/XML output blocks) so edits
        // to documented expected results invalidate claimSha256.
        normalized = StripCSharpFences(normalized);
        var lines = normalized.Split('\n').Select(l => l.TrimEnd(' ', '\t'));
        var canonical = string.Join("\n", lines).Trim();
        return ComputeSha256Hex(canonical);
    }

    public static (string Topology, bool ExecutionApplicable, List<string> ApplicableTransports) ClassifyBehavioralTopology(
        JsonElement? settingsEntry,
        JsonElement? manifestEntry,
        bool hasSampleContext,
        bool isStandaloneSyntax,
        bool isTestSyntax)
    {
        var unsupported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settingsEntry is { } seUnsupported &&
            seUnsupported.TryGetProperty("unsupportedTransports", out var utEl) &&
            utEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in utEl.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(prop.Value.GetString()))
                {
                    unsupported.Add(prop.Name);
                }
            }
        }

        string? framework = null;
        if (settingsEntry is { } seFw)
        {
            framework = ReadJsonString(seFw, "framework");
            if (framework is null && seFw.TryGetProperty("manifest", out var mEl) && mEl.ValueKind == JsonValueKind.Object)
            {
                framework = ReadJsonString(mEl, "framework");
            }
            if (framework is null && seFw.TryGetProperty("hostHarness", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
            {
                framework = ReadJsonString(hEl, "framework");
            }
        }

        if (framework is null && manifestEntry is { } meFw)
        {
            framework = ReadJsonString(meFw, "framework");
            if (framework is null && meFw.TryGetProperty("manifest", out var mEl) && mEl.ValueKind == JsonValueKind.Object)
            {
                framework = ReadJsonString(mEl, "framework");
            }
        }

        if (framework is not null && Regex.IsMatch(framework, @"^net4\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)))
        {
            unsupported.Add("docker");
        }

        List<string> BuildTransports()
        {
            if (manifestEntry is { } meTr &&
                meTr.TryGetProperty("transports", out var trEl) &&
                trEl.ValueKind == JsonValueKind.Array)
            {
                var explicitTransports = trEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                    .Select(e => e.GetString()!.Trim().ToLowerInvariant())
                    .Where(t => !unsupported.Contains(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (explicitTransports.Count > 0)
                {
                    return explicitTransports;
                }
            }

            var list = new List<string>();
            if (!unsupported.Contains("native")) { list.Add("native"); }
            if (!unsupported.Contains("docker")) { list.Add("docker"); }
            return list;
        }

        if (settingsEntry is { } se)
        {
            if (!string.IsNullOrWhiteSpace(ReadJsonString(se, "intrinsicLimitation")))
            {
                return ("intrinsic", false, new List<string>());
            }

            if (!string.IsNullOrWhiteSpace(ReadJsonString(se, "repository")))
            {
                return ("repository", true, BuildTransports());
            }

            if (string.Equals(ReadJsonString(se, "mode"), "host", StringComparison.OrdinalIgnoreCase) ||
                (se.TryGetProperty("hostHarness", out var hh) && hh.ValueKind == JsonValueKind.Object))
            {
                return ("host", true, BuildTransports());
            }

            if (se.TryGetProperty("manifest", out var mObj) && mObj.ValueKind == JsonValueKind.Object)
            {
                var mode = ReadJsonString(mObj, "mode");
                var topo = string.Equals(mode, "test", StringComparison.OrdinalIgnoreCase) ? "standalone-test" : "standalone-console";
                return (topo, true, BuildTransports());
            }
        }

        if (manifestEntry is { } me)
        {
            var strategy = ReadJsonString(me, "strategy");
            if (string.Equals(strategy, "repository", StringComparison.OrdinalIgnoreCase))
            {
                return ("repository", true, BuildTransports());
            }

            if (string.Equals(strategy, "host", StringComparison.OrdinalIgnoreCase))
            {
                return ("host", true, BuildTransports());
            }

            if (string.Equals(strategy, "standalone", StringComparison.OrdinalIgnoreCase))
            {
                var mode = me.TryGetProperty("manifest", out var mObj) && mObj.ValueKind == JsonValueKind.Object
                    ? ReadJsonString(mObj, "mode")
                    : null;
                var topo = string.Equals(mode, "test", StringComparison.OrdinalIgnoreCase) ? "standalone-test" : "standalone-console";
                return (topo, true, BuildTransports());
            }
        }

        if (hasSampleContext)
        {
            return ("project-bound", false, new List<string>());
        }

        if (isTestSyntax)
        {
            return ("standalone-test", true, BuildTransports());
        }

        if (isStandaloneSyntax)
        {
            return ("standalone-console", true, BuildTransports());
        }

        return ("library-snippet", false, new List<string>());
    }

    public static void AppendRecipeDependencyFingerprint(StringBuilder sb, JsonElement? settingsEntry, JsonElement? manifestEntry)
    {
        void AppendObj(string label, JsonElement? entry)
        {
            if (entry is not { } el || el.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var key in new[] { "repository", "commit", "project", "test", "framework", "image", "csrunImage" })
            {
                var val = ReadJsonString(el, key);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    sb.Append(label).Append('.').Append(key).Append('=').Append(val).Append('\n');
                }
            }

            foreach (var nestedName in new[] { "manifest", "hostHarness" })
            {
                if (el.TryGetProperty(nestedName, out var nested) && nested.ValueKind == JsonValueKind.Object)
                {
                    var fw = ReadJsonString(nested, "framework");
                    if (!string.IsNullOrWhiteSpace(fw))
                    {
                        sb.Append(label).Append('.').Append(nestedName).Append(".framework=").Append(fw).Append('\n');
                    }

                    var sdk = ReadJsonString(nested, "sdk");
                    if (!string.IsNullOrWhiteSpace(sdk))
                    {
                        sb.Append(label).Append('.').Append(nestedName).Append(".sdk=").Append(sdk).Append('\n');
                    }

                    if (nested.TryGetProperty("dependsOn", out var deps) && deps.ValueKind == JsonValueKind.Array)
                    {
                        var depList = deps.EnumerateArray()
                            .Where(d => d.ValueKind == JsonValueKind.String)
                            .Select(d => d.GetString() ?? string.Empty)
                            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
                        sb.Append(label).Append('.').Append(nestedName).Append(".dependsOn=")
                            .Append(string.Join(";", depList)).Append('\n');
                    }
                }
            }
        }

        AppendObj("settings", settingsEntry);
        AppendObj("manifest", manifestEntry);
    }

    public static string ComputeRecipeSha256(
        string topology,
        IReadOnlyList<string> applicableTransports,
        JsonElement? settingsEntry,
        JsonElement? manifestEntry)
    {
        var recipeBuilder = new StringBuilder();
        recipeBuilder.Append("topology:").Append(topology).Append('\n');
        recipeBuilder.Append("transports:").Append(string.Join(",", applicableTransports)).Append('\n');
        if (settingsEntry is { } se)
        {
            recipeBuilder.Append("settings:").Append(CanonicalizeJsonElement(se)).Append('\n');
        }

        if (manifestEntry is { } me)
        {
            recipeBuilder.Append("manifest:").Append(CanonicalizeJsonElement(me)).Append('\n');
        }

        return ComputeSha256Hex(recipeBuilder.ToString());
    }

    public static string CanonicalizeJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var props = element.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .Select(p => $"{JsonSerializer.Serialize(p.Name)}:{CanonicalizeJsonElement(p.Value)}");
                return "{" + string.Join(",", props) + "}";
            case JsonValueKind.Array:
                var items = element.EnumerateArray().Select(CanonicalizeJsonElement);
                return "[" + string.Join(",", items) + "]";
            default:
                return element.GetRawText();
        }
    }

    public static int CountOpenBehavioralFindings(JsonElement entry)
    {
        if (!entry.TryGetProperty("findings", out var findingsEl) || findingsEl.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        var open = 0;
        foreach (var item in findingsEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                if (!string.IsNullOrWhiteSpace(item.GetString()))
                {
                    open++;
                }

                continue;
            }

            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (item.TryGetProperty("resolved", out var resolvedEl) && resolvedEl.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var status = ReadJsonString(item, "status")?.Trim().ToLowerInvariant();
            if (status is "resolved" or "repaired" or "already-resolved" or "inapplicable")
            {
                continue;
            }

            open++;
        }

        return open;
    }

    public static bool IsSubstantiveBehavioralText(string? value, int minimumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length < minimumLength)
        {
            return false;
        }

        return !Regex.IsMatch(trimmed,
            @"(?i)^(?:todo|tbd|n/?a|none|ok|pass(?:ed)?|verified|green|cached|same as above|looks good|lgtm)[.!]?$",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    public static bool IsTransportOnlyObservation(string observation)
    {
        var trimmed = observation.Trim();
        return Regex.IsMatch(trimmed,
            @"(?i)^(?:(?:the\s+)?(?:process|command|script|example|run|execution|transport|native|docker|cached(?:\s+transport)?)\s+(?:exited|completed|succeeded|passed|returned|was\s+verified|is\s+verified|is\s+green)(?:\s+(?:with\s+)?(?:exit\s*code\s*0|code\s*0|successfully|cleanly|ok|without\s+errors?))?|(?:exit\s*code\s*[:=]?\s*0)|(?:(?:native|docker|both)\s+(?:and\s+(?:native|docker)\s+)?(?:transport(?:s)?\s+)?(?:verified|passed|green|cached))|(?:cached\s+(?:native|docker|transport)\s+(?:verification|status)\s+(?:is\s+)?(?:verified|green|passed)))[.!]?$",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    public static bool HasRecordedConsumerApiAssessment(
        JsonElement entry,
        IReadOnlyList<ConsumerApiCandidateReport> candidates)
    {
        var narrativeParts = new List<string>();
        var authEvidence = ReadJsonString(entry, "authoritativeEvidence");
        if (!string.IsNullOrWhiteSpace(authEvidence))
        {
            narrativeParts.Add(authEvidence.Trim());
        }

        var assessmentField = ReadJsonString(entry, "consumerApiAssessment");
        if (!string.IsNullOrWhiteSpace(assessmentField))
        {
            narrativeParts.Add(assessmentField.Trim());
        }

        if (entry.TryGetProperty("findings", out var findingsEl) && findingsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in findingsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) { continue; }
                var isResolved = (item.TryGetProperty("resolved", out var resEl) && resEl.ValueKind == JsonValueKind.True) ||
                                 ReadJsonString(item, "status")?.Trim().ToLowerInvariant() is "resolved" or "repaired" or "already-resolved" or "inapplicable";
                if (!isResolved) { continue; }

                var itemParts = new List<string>();
                foreach (var propName in new[] { "id", "summary", "description", "resolution", "rationale", "evidence", "notes", "reason", "message" })
                {
                    var val = ReadJsonString(item, propName);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        itemParts.Add(val.Trim());
                    }
                }

                var combinedItem = string.Join(" ", itemParts);
                if (combinedItem.Length > 0)
                {
                    narrativeParts.Add(combinedItem);
                    if (ReferencesAnyCandidate(combinedItem, candidates) &&
                        HasSubstantiveAssessmentRationale(combinedItem, candidates))
                    {
                        return true;
                    }
                }
            }
        }

        var combined = string.Join(" ", narrativeParts);
        return ReferencesAnyCandidate(combined, candidates) &&
               HasSubstantiveAssessmentRationale(combined, candidates);
    }

    internal static bool ReferencesAnyCandidate(string text, IReadOnlyList<ConsumerApiCandidateReport> candidates)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var c in candidates)
        {
            if (text.Contains(c.MethodIdentity, StringComparison.OrdinalIgnoreCase) ||
                ContainsCaseInsensitiveIdentifier(text, c.MethodName) ||
                ContainsCaseInsensitiveIdentifier(text, SimpleNameFromUid(c.DeclaringType)))
            {
                return true;
            }

            var sourcePath = c.SourceLocation;
            var colon = sourcePath.LastIndexOf(':');
            if (colon > 0) { sourcePath = sourcePath[..colon]; }
            var fileName = Path.GetFileName(sourcePath);
            if (!string.IsNullOrEmpty(fileName) &&
                text.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ContainsCaseInsensitiveIdentifier(string text, string identifier)
    {
        if (string.IsNullOrEmpty(identifier))
        {
            return false;
        }

        var idx = 0;
        while ((idx = text.IndexOf(identifier, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = idx == 0 || !(char.IsLetterOrDigit(text[idx - 1]) || text[idx - 1] == '_');
            var afterIdx = idx + identifier.Length;
            var afterOk = afterIdx >= text.Length || !(char.IsLetterOrDigit(text[afterIdx]) || text[afterIdx] == '_');
            if (beforeOk && afterOk)
            {
                return true;
            }
            idx += identifier.Length;
        }
        return false;
    }

    internal static bool HasSubstantiveAssessmentRationale(string text, IReadOnlyList<ConsumerApiCandidateReport> candidates)
    {
        if (!IsSubstantiveBehavioralText(text, 20))
        {
            return false;
        }

        var stripped = Regex.Replace(text, @"(?:[A-Za-z0-9_.-]+/)+[A-Za-z0-9_.-]+(?::\d+)?", " ", RegexOptions.None, TimeSpan.FromSeconds(5));
        foreach (var c in candidates)
        {
            stripped = stripped.Replace(c.MethodIdentity, " ", StringComparison.OrdinalIgnoreCase);
            stripped = stripped.Replace(c.DeclaringType, " ", StringComparison.OrdinalIgnoreCase);
            stripped = stripped.Replace(SimpleNameFromUid(c.DeclaringType), " ", StringComparison.OrdinalIgnoreCase);
            stripped = stripped.Replace(c.MethodName, " ", StringComparison.OrdinalIgnoreCase);
            stripped = stripped.Replace(c.OwningPackage, " ", StringComparison.OrdinalIgnoreCase);
        }

        var words = Regex.Matches(stripped, @"\b[A-Za-z]{2,}\b", RegexOptions.None, TimeSpan.FromSeconds(5))
            .Select(m => m.Value)
            .Where(w => !Regex.IsMatch(w, @"^(?:todo|tbd|na|none|ok|pass|passed|verified|green|cached|lgtm|src|cs|csproj)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
            .ToList();
        return words.Count >= 4;
    }
}
