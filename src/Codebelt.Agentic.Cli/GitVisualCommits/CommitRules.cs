using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitVisualCommits;

/// <summary>Commit subject and Co-authored-by trailer rules. No process or network access happens here.</summary>
internal static class CommitRules
{
    public const int MaxLength = 70;

    public static readonly string[] AllowedPrefixes = ["init", "content", "style", "fix", "refactor", "docs"];

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Checks one subject. Returns the error lines; an empty list means the subject is valid.</summary>
    public static (List<string> Errors, JsonObject Result) CheckSubject(string subject, bool prefixRequired, IReadOnlyList<int[]> emojiRanges)
    {
        var errors = new List<string>();
        if (subject.AsSpan().IndexOfAny('\r', '\n') >= 0) errors.Add("Subject must be exactly one line.");
        if (!string.Equals(subject, subject.Trim(), StringComparison.Ordinal)) errors.Add("Subject must not contain leading or trailing whitespace.");

        var length = new StringInfo(subject).LengthInTextElements;
        if (length > MaxLength) errors.Add($"Subject is {length} characters; the maximum is {MaxLength}.");

        string? emoji = null;
        string? description = null;
        var match = Regex.Match(subject, @"^(?<emoji>\S+)(?<separator>\s+)(?<remainder>.*)$", RegexOptions.None, TimeSpan.FromSeconds(2));
        if (!match.Success)
        {
            errors.Add("Subject must use the exact form <emoji><one ASCII space><description>.");
        }
        else
        {
            emoji = match.Groups["emoji"].Value;
            var remainder = match.Groups["remainder"].Value;

            // Unicode Emoji property data tells emoji bases apart from ordinary symbols.
            // ASCII keycap bases are emoji only together with their enclosing keycap.
            var hasEmojiBase = false;
            foreach (var rune in emoji.EnumerateRunes())
            {
                if (rune.Value <= 0x39) continue;
                if (emojiRanges.Any(range => rune.Value >= range[0] && rune.Value <= range[1])) hasEmojiBase = true;
            }

            var single = new StringInfo(emoji).LengthInTextElements == 1 && (hasEmojiBase || Regex.IsMatch(emoji, "^[0-9#*]️?⃣$", RegexOptions.None, TimeSpan.FromSeconds(2)));
            if (!single) errors.Add("Subject must begin with one Unicode emoji sequence, not text, a shortcode, an ordinary symbol, or multiple emoji.");
            if (match.Groups["separator"].Value != " ") errors.Add("Use exactly one ASCII space between the emoji and the following text.");

            if (!prefixRequired)
            {
                description = remainder;
                if (Regex.IsMatch(remainder, @"^[a-z]+:\s", RegexOptions.None, TimeSpan.FromSeconds(2))) errors.Add("A conventional prefix is forbidden unless the user explicitly requested combo mode.");
            }
            else
            {
                var prefixed = Regex.Match(remainder, "^(?<prefix>[a-z]+): (?<description>.+)$", RegexOptions.None, TimeSpan.FromSeconds(2));
                if (!prefixed.Success)
                {
                    errors.Add("Combo mode requires <emoji><space><allowed-lowercase-prefix>:<space><description>.");
                }
                else
                {
                    var prefix = prefixed.Groups["prefix"].Value;
                    description = prefixed.Groups["description"].Value;
                    if (!AllowedPrefixes.Contains(prefix, StringComparer.Ordinal))
                    {
                        errors.Add($"Prefix '{prefix}:' is not allowed. Allowed prefixes: {string.Join(", ", AllowedPrefixes)}.");
                    }
                }
            }
        }

        if (description is not null)
        {
            if (string.IsNullOrWhiteSpace(description)) errors.Add("Description is required.");
            else if (!Regex.IsMatch(description, @"^\p{Ll}", RegexOptions.None, TimeSpan.FromSeconds(2))) errors.Add("Description must begin with a lowercase letter.");
        }

        var result = new JsonObject
        {
            ["Valid"] = true,
            ["Subject"] = subject,
            ["Emoji"] = emoji,
            ["Length"] = length,
            ["MaxLength"] = MaxLength,
            ["PrefixMode"] = prefixRequired ? "Required" : "Forbidden",
        };
        return (errors, result);
    }

    /// <summary>The Unicode Emoji property ranges bundled with this tool as <c>unicode-emoji-ranges.json</c>.</summary>
    public static IReadOnlyList<int[]> ReadEmojiRanges()
    {
        using var stream = typeof(CommitRules).Assembly.GetManifestResourceStream("unicode-emoji-ranges.json")
            ?? throw new InvalidDataException("The bundled unicode-emoji-ranges.json is missing.");
        var ranges = JsonNode.Parse(stream)?["ranges"]?.AsArray()
            ?? throw new InvalidDataException("The bundled unicode-emoji-ranges.json has no ranges array.");
        return ranges.Select(range => new[] { range![0]!.GetValue<int>(), range[1]!.GetValue<int>() }).ToArray();
    }

    /// <summary>Every line that starts a Co-authored-by trailer, trimmed.</summary>
    public static List<string> GetTrailerLines(string message) =>
        Regex.Split(message, "\r?\n", RegexOptions.None, TimeSpan.FromSeconds(2)).Where(line => Regex.IsMatch(line, @"^\s*Co-authored-by\s*:", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2))).Select(line => line.Trim()).ToList();

    /// <summary>
    /// Verifies trailers against GitHub through <paramref name="lookup"/>, which returns the parsed <c>gh api</c> response
    /// for an endpoint or throws. Only a GitHub User account that matches the trailer passes.
    /// </summary>
    public static async Task<(List<string> Errors, JsonArray Verified)> VerifyTrailersAsync(
        IEnumerable<string> lines,
        Func<string, Task<JsonNode?>> lookup,
        Action<int, int, int, int, string>? progress = null)
    {
        var items = lines as IReadOnlyList<string> ?? [.. lines];
        var errors = new List<string>();
        var verified = new JsonArray();
        var completed = 0;
        var failed = 0;
        for (var index = 0; index < items.Count; index++)
        {
            var line = items[index];
            var step = $"verifying Co-authored-by trailer {index + 1}/{items.Count}";
            progress?.Invoke(items.Count, completed, failed, 1, step);
            var match = Regex.Match(line, @"^Co-authored-by:\s*(?<name>.+?)\s*<(?<email>[^<>\s]+@[^<>\s]+)>\s*$", RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                errors.Add($"Malformed Co-authored-by trailer '{line}'; remove this trailer.");
                completed++;
                failed++;
                progress?.Invoke(items.Count, completed, failed, 0, step);
                continue;
            }

            var email = match.Groups["email"].Value.Trim();
            try
            {
                var error = await VerifyOneAsync(line, email, lookup, verified);
                if (error is not null)
                {
                    errors.Add(error);
                    failed++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                errors.Add($"Co-authored-by '{line}' could not be verified as a GitHub User ({exception.Message}); remove this trailer.");
                failed++;
            }

            completed++;
            progress?.Invoke(items.Count, completed, failed, 0, step);
        }

        return (errors, verified);
    }

    private static async Task<string?> VerifyOneAsync(string line, string email, Func<string, Task<JsonNode?>> lookup, JsonArray verified)
    {
        JsonNode? account;
        var noreply = Regex.Match(email, @"^(?:(?<id>\d+)\+)?(?<login>[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)@users\.noreply\.github\.com$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
        if (noreply.Success)
        {
            var id = noreply.Groups["id"].Value;
            var login = noreply.Groups["login"].Value;
            account = await lookup(id.Length > 0 ? $"user/{id}" : $"users/{Uri.EscapeDataString(login)}");
            if (Text(account, "login") is not { Length: > 0 } found || string.IsNullOrWhiteSpace(found)) return $"Co-authored-by '{line}' did not resolve to a GitHub account; remove this trailer.";
            if (NotUser(line, account) is { } notUser) return notUser;
            if (!string.Equals(found, login, StringComparison.OrdinalIgnoreCase)) return $"Co-authored-by '{line}' resolves to '@{found}', which does not match '{login}'; remove this trailer.";
        }
        else
        {
            var search = await lookup($"search/users?q={Uri.EscapeDataString($"{email} in:email")}");
            var items = search?["items"] as JsonArray ?? [];
            var total = search?["total_count"] is JsonValue count ? count.GetValue<int>() : items.Count;
            if (total == 0 || items.Count == 0) return $"Co-authored-by '{line}' could not be deterministically resolved to a GitHub User account; remove this trailer.";
            if (total > 1 || items.Count > 1) return $"Co-authored-by '{line}' matched multiple GitHub accounts and is ambiguous; remove this trailer.";

            account = await lookup($"users/{Uri.EscapeDataString(Text(items[0], "login") ?? string.Empty)}");
            if (string.IsNullOrWhiteSpace(Text(account, "login"))) return $"Co-authored-by '{line}' did not resolve to a GitHub account; remove this trailer.";
            if (NotUser(line, account) is { } notUser) return notUser;
            if (Text(account, "email") is not { } publicEmail || string.IsNullOrWhiteSpace(publicEmail) || !string.Equals(publicEmail, email, StringComparison.OrdinalIgnoreCase))
            {
                return $"Co-authored-by '{line}' does not match the verified public email of '@{Text(account, "login")}'; remove this trailer.";
            }
        }

        verified.Add(new JsonObject { ["Line"] = line, ["Login"] = Text(account, "login"), ["Type"] = Text(account, "type") });
        return null;
    }

    private static string? NotUser(string line, JsonNode? account) =>
        Text(account, "type") == "User" ? null : $"Co-authored-by '{line}' resolves to GitHub {Text(account, "type")} '@{Text(account, "login")}', not a GitHub User; remove this trailer.";

    private static string? Text(JsonNode? node, string name) => node is JsonObject item && item[name] is JsonValue value ? value.ToString() : null;
}
