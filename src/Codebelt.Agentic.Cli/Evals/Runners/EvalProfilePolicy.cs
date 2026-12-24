using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>The runner, model and reasoning effort that every worker and grader of a package uses.</summary>
internal sealed record EvalProfile(string Runner, string Model, string? ReasoningEffort)
{
    public override string ToString() => $"{Runner}/{Model}/{ReasoningEffort ?? "no effort"}";
}

/// <summary>
/// Decides which evaluation profile may start model sessions: the repository reference, or one that a recorded human
/// request names. Preparation applies it before it writes a package, package identity before Phase 1, and
/// <see cref="NativeEvalRunner.ExecuteAsync"/> before each worker or grader session.
/// </summary>
/// <remarks>
/// The request is a statement by the caller. It blocks implicit and accidental selection and leaves a record that a human
/// can audit, but no local check can prove who wrote it.
/// </remarks>
internal static partial class EvalProfilePolicy
{
    public const string StopGuidance =
        "Report this blocker and stop. Only the human can choose another evaluation profile; a failure, rate limit, unavailable model or general authorization never does.";

    private const string RequestForm =
        "Record one sentence of the human's that directly instructs it, such as \"Use <model>\", without other conversation content.";

    private const int MaxRequestLength = 200;

    // A request starts with one of these. Anything else, such as a question or a remark, only mentions a model.
    private static readonly HashSet<string> Instructions = new(StringComparer.Ordinal) { "use", "run", "rerun", "evaluate", "compare", "switch", "test", "grade" };

    // One of these anywhere makes the sentence negative, conditional or a deliberation.
    private static readonly HashSet<string> Objections = new(StringComparer.Ordinal)
    {
        "not", "never", "no", "dont", "cannot", "without", "avoid", "except", "exclude", "skip", "stop", "drop",
        "if", "unless", "whether", "would", "could", "should", "might", "why", "was", "were", "did",
    };

    // What follows one of these is what the human contrasts with or explains, not what the human asks for.
    private static readonly HashSet<string> Contrasts = new(StringComparer.Ordinal)
        { "instead", "rather", "over", "than", "from", "but", "because", "since", "as", "like", "until", "while", "when", "after", "before" };

    // What prose can put around a selector.
    private static readonly char[] Punctuation = ['.', ':', '!', '"', '\'', '`', '(', ')'];

    // The levels the runners accept. A request that names one instructs it, even when it equals no default.
    private static readonly HashSet<string> Efforts = new(StringComparer.Ordinal) { "minimal", "low", "medium", "high", "xhigh", "max" };

    /// <summary>The Codebelt Reference, read from <c>claude/reference.json</c>, the single source of truth.</summary>
    public static EvalProfile Reference
    {
        get
        {
            var path = ClaudeEvalRunner.ReferencePath;
            if (!File.Exists(path)) throw new InvalidOperationException($"Codebelt Reference configuration '{path}' is missing.");
            var reference = EvalPaths.ReadJsonNode(path);
            var profile = new EvalProfile(PackageIntegrity.JsonText(reference["runner"]), PackageIntegrity.JsonText(reference["model"]), Optional(reference["reasoning_effort"]));
            return profile.Runner == "claude" && !string.IsNullOrWhiteSpace(profile.Model)
                ? profile
                : throw new InvalidOperationException($"Invalid or unavailable Claude reference profile in '{path}'.");
        }
    }

    /// <summary>What a runner uses when the human names the runner only, or <see langword="null"/> when a model must be named too.</summary>
    public static EvalProfile? DefaultFor(string runner) => runner switch
    {
        "claude" => Reference,
        "codex" => new EvalProfile("codex", "gpt-6-luna", "high"),
        _ => null,
    };

    /// <summary>Refuses a profile that is neither the reference nor named, choice by choice, in <paramref name="humanRequest"/>.</summary>
    public static void AssertAuthorized(EvalProfile profile, string? humanRequest)
    {
        var reference = Reference;
        if (profile == reference) return;
        if (string.IsNullOrWhiteSpace(humanRequest))
        {
            throw new InvalidOperationException(
                $"Evaluation profile '{profile}' is not the repository default '{reference}', and no human request for it is recorded. {StopGuidance}");
        }

        // OpenCode accepts the effort as a "#variant" of the model too.
        var selector = profile.Model.Split('#', 2);
        profile = profile with { Model = selector[0], ReasoningEffort = profile.ReasoningEffort ?? selector.ElementAtOrDefault(1) };
        var (instructed, variants) = ResolveSelectors(InstructedText(humanRequest, profile), profile.Model);
        string[] words = [.. Words(instructed)];
        var fallback = DefaultFor(profile.Runner);
        var modelNamed = NamesModel(words, profile, fallback);
        var missing = new List<string>();
        if (profile.Model != fallback?.Model)
        {
            if (!modelNamed) missing.Add($"model '{profile.Model}'");
        }
        else if (profile.Runner != reference.Runner && !modelNamed && !words.Contains(profile.Runner))
        {
            missing.Add($"runner '{profile.Runner}'");
        }

        var own = OwnWords(instructed, profile, fallback);
        var effortNamed = variants.Length > 0
            ? variants.Contains(profile.ReasoningEffort, StringComparer.OrdinalIgnoreCase)
            : profile.ReasoningEffort is { } effort && Words(effort).All(own.Contains);
        if (!effortNamed && (variants.Length > 0 || profile.ReasoningEffort != fallback?.ReasoningEffort || own.Any(Efforts.Contains)))
        {
            missing.Add($"reasoning effort '{profile.ReasoningEffort ?? "none"}'");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"The recorded human request does not name the {string.Join(" or the ", missing)}. {RequestForm} {StopGuidance}");
        }
    }

    /// <summary>
    /// Refuses a package whose execution profile is not the one it was prepared with and, unless the caller only
    /// <paramref name="readsEvidence"/> of finished sessions, authorized for.
    /// </summary>
    public static void AssertPackage(JsonObject? manifest, ResolvedExecutionProfile resolved, bool readsEvidence = false)
    {
        if (NativeEvalRunners.Find(resolved.Runner) is { StartsModel: false }) return;
        var profile = new EvalProfile(resolved.Runner, resolved.Model, resolved.ReasoningEffort);
        var selection = manifest?["execution_selection"] as JsonObject;
        if (selection is not null)
        {
            // A package prepared before the manifest recorded the effort has none to compare.
            var preparedEffort = selection.ContainsKey("reasoning_effort") ? Optional(selection["reasoning_effort"]) : profile.ReasoningEffort;
            var prepared = new EvalProfile(PackageIntegrity.JsonText(selection["runner"]), PackageIntegrity.JsonText(selection["model"]), preparedEffort);
            if (profile != prepared)
            {
                throw new InvalidOperationException($"execution-profile.json selects '{profile}', but the package was prepared for '{prepared}'. {StopGuidance}");
            }
        }

        if (!readsEvidence) AssertAuthorized(profile, Optional(selection?["human_request"]));
    }

    /// <summary>Applies <see cref="AssertPackage"/> to a profile file and the package manifest beside it, if there is one.</summary>
    public static void AssertExecutable(string profilePath)
    {
        var profile = RunnerContracts.ResolveExecutionProfile(profilePath);
        var manifest = Path.Combine(Path.GetDirectoryName(profile.Path)!, "manifest.json");
        AssertPackage(File.Exists(manifest) ? EvalPaths.ReadJsonNode(manifest).AsObject() : null, profile);
    }

    /// <summary>
    /// The instructed text with the provider/model selectors resolved. A selector names exactly one model, so
    /// "openrouter/qwen-max" names neither "alibaba/qwen-max" nor "qwen-max" and is removed. The selector of this profile
    /// stays without its "#variant", which is an effort and is returned as such.
    /// </summary>
    private static (string Text, string[] Variants) ResolveSelectors(string instructed, string model)
    {
        var variants = new List<string>();
        var text = SelectorPattern().Replace(instructed, match =>
        {
            if (!match.Groups["model"].Value.Trim(Punctuation).Equals(model, StringComparison.OrdinalIgnoreCase)) return " ";
            if (match.Groups["variant"].Success) variants.Add(match.Groups["variant"].Value.Trim(Punctuation));
            return model;
        });
        return (text, [.. variants]);
    }

    /// <summary>
    /// The words that instruct this profile, without its model identifier, which can hold an effort word itself, as in
    /// "qwen-max". A comparison instructs each profile only in the part that names it.
    /// </summary>
    private static string[] OwnWords(string text, EvalProfile profile, EvalProfile? fallback)
    {
        var instructed = string.Join(' ', WordOrCommaPattern().Matches(text.ToLowerInvariant()).Select(match => match.Value));
        var parts = Words(instructed).First(word => word != "please") == "compare" ? instructed.Split([",", " and "], StringSplitOptions.None) : [instructed];
        var own = parts.Where(part => NamesModel([.. Words(part)], profile, fallback)).ToArray();
        if (own.Length == 0) own = [.. parts.Where(part => Words(part).Contains(profile.Runner))];
        if (own.Length == 0) own = parts;
        var remaining = string.Join(',', own);
        foreach (var identifier in new[] { profile.Model, profile.Model.Split('/')[^1] })
        {
            remaining = Regex.Replace(remaining, $@"\b{string.Join(' ', Words(identifier))}\b", string.Empty, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        return [.. Words(remaining)];
    }

    private static bool NamesModel(string[] words, EvalProfile profile, EvalProfile? fallback) =>
        ModelNames(profile, fallback).Any(names => names.All(words.Contains) && names.All(name => NamesVersion(words, name, profile.Model)));

    /// <summary>
    /// The alternative word sets that name a model: any one word that sets it apart from the runner's default, or, when
    /// only the version differs, every differing number. "use Sonnet" therefore names a Sonnet model, but "run 5 evals"
    /// names none. A provider or an effort word, as in "alibaba/qwen-max", does not name the model by itself.
    /// </summary>
    private static IEnumerable<string[]> ModelNames(EvalProfile profile, EvalProfile? fallback)
    {
        var words = Words(profile.Model.Split('/')[^1]).Where(word => word != profile.Runner).Distinct(StringComparer.Ordinal).ToArray();
        var distinct = profile.Model == fallback?.Model ? words : words.Except(Words(fallback?.Model ?? string.Empty)).ToArray();
        if (distinct.Length == 0) distinct = words;
        var named = distinct.Where(word => word.Any(char.IsLetter) && !Efforts.Contains(word)).ToArray();
        return named.Length > 0 ? named.Select(word => new[] { word }) : [distinct];
    }

    /// <summary>
    /// Whether a version that the request puts next to <paramref name="name"/> is the version of <paramref name="model"/>:
    /// "Sonnet" and "Sonnet 5" name every Sonnet 5 model, "Sonnet 5.5" does not name 5.6. One number in front of the name
    /// can be a count, as in "3 Sonnet runs", so it says nothing about a model whose version follows its name.
    /// </summary>
    private static bool NamesVersion(string[] words, string name, string model)
    {
        var modelWords = Words(model).ToArray();
        var at = Array.IndexOf(modelWords, name);
        var (before, after) = Versions(modelWords, at);
        var version = after.Length > 0 ? after : before;
        return Enumerable.Range(0, words.Length).Where(index => words[index] == name).Any(index =>
        {
            var (leading, following) = Versions(words, index);
            if (leading.Length == 1 && before.Length == 0) leading = [];
            var requested = following.Length > 0 ? following : leading;
            return requested.SequenceEqual(version.Take(requested.Length));
        });
    }

    /// <summary>The numbers directly before and after a word, also behind "version" or "model", but not a count such as "3 times".</summary>
    private static (string[] Before, string[] After) Versions(string[] words, int index)
    {
        var following = words.Skip(index + 1).SkipWhile(word => word is "version" or "model").ToArray();
        var after = following.TakeWhile(IsNumber).ToArray();
        if (after.Length > 0 && after[^1] != "0" && following.Skip(after.Length).FirstOrDefault() == "times") after = after[..^1];
        return ([.. words.Take(index).Reverse().TakeWhile(IsNumber).Reverse()], after);

        static bool IsNumber(string word) => word.All(char.IsDigit);
    }

    /// <summary>
    /// The part of a request that instructs, up to a contrast. This is a closed list of accepted forms, not language understanding: whatever
    /// it does not recognize is refused, and no refusal repeats the text, which might hold something private.
    /// </summary>
    private static string InstructedText(string request, EvalProfile profile)
    {
        var text = request.Trim();
        var words = Words(text).ToArray();
        var opening = words.FirstOrDefault() == "please" ? words.Skip(1).FirstOrDefault() : words.FirstOrDefault();
        if (text.Length > MaxRequestLength || SentenceBreakPattern().IsMatch(text)
            || opening is null || !Instructions.Contains(opening)
            || words.Any(Objections.Contains) || NegationPattern().IsMatch(text))
        {
            throw new InvalidOperationException($"The recorded human request is not one direct instruction to use another evaluation profile. {RequestForm} {StopGuidance}");
        }

        if (text.Split(' ').Any(part => LooksSecret(part, profile.Model)))
        {
            throw new InvalidOperationException($"The recorded human request seems to hold a credential, which must never be recorded. {RequestForm} {StopGuidance}");
        }

        var contrast = WordPattern().Matches(text).FirstOrDefault(match => Contrasts.Contains(match.Value.ToLowerInvariant()));
        return contrast is null ? text : text[..contrast.Index];
    }

    private static bool LooksSecret(string part, string model) =>
        !part.Contains(model, StringComparison.OrdinalIgnoreCase)
        && (part.Contains('=') || (part.Length >= 20 && part.Any(char.IsLetter) && part.Any(char.IsDigit)));

    private static IEnumerable<string> Words(string text) => WordPattern().Matches(text.ToLowerInvariant()).Select(match => match.Value);

    private static string? Optional(JsonNode? node) => PackageIntegrity.JsonText(node) is { Length: > 0 } text ? text : null;

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"(?<model>[^\s/#,]+(?:/[^\s/#,]+)+)(?:#(?<variant>[^\s/#,]+))?", RegexOptions.CultureInvariant)]
    private static partial Regex SelectorPattern();

    [GeneratedRegex(@"[\p{L}\p{N}]+|,", RegexOptions.CultureInvariant)]
    private static partial Regex WordOrCommaPattern();

    [GeneratedRegex(@"[\r\n;?]|[.!]\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBreakPattern();

    [GeneratedRegex(@"n['\u2019]t\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NegationPattern();
}
