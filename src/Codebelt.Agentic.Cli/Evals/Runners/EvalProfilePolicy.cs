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

        var words = InstructedWords(humanRequest, profile);
        var fallback = DefaultFor(profile.Runner);
        var modelNamed = ModelNames(profile, fallback).Any(names => names.All(words.Contains));
        var missing = new List<string>();
        if (profile.Model != fallback?.Model)
        {
            if (!modelNamed) missing.Add($"model '{profile.Model}'");
        }
        else if (profile.Runner != reference.Runner && !modelNamed && !words.Contains(profile.Runner))
        {
            missing.Add($"runner '{profile.Runner}'");
        }

        if (profile.ReasoningEffort != fallback?.ReasoningEffort && (profile.ReasoningEffort is not { } effort || !Words(effort).All(words.Contains)))
        {
            missing.Add($"reasoning effort '{profile.ReasoningEffort ?? "none"}'");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"The recorded human request does not name the {string.Join(" or the ", missing)}. {RequestForm} {StopGuidance}");
        }
    }

    /// <summary>Refuses a package whose execution profile is not the one it was prepared with and authorized for.</summary>
    public static void AssertPackage(JsonObject? manifest, ResolvedExecutionProfile resolved)
    {
        if (NativeEvalRunners.Find(resolved.Runner) is { Selectable: false }) return; // Conformance runners reach no model.
        var profile = new EvalProfile(resolved.Runner, resolved.Model, resolved.ReasoningEffort);
        var selection = manifest?["execution_selection"] as JsonObject;
        if (selection is not null)
        {
            var prepared = new EvalProfile(PackageIntegrity.JsonText(selection["runner"]), PackageIntegrity.JsonText(selection["model"]), Optional(selection["reasoning_effort"]));
            if (profile != prepared)
            {
                throw new InvalidOperationException($"execution-profile.json selects '{profile}', but the package was prepared for '{prepared}'. {StopGuidance}");
            }
        }

        AssertAuthorized(profile, Optional(selection?["human_request"]));
    }

    /// <summary>Applies <see cref="AssertPackage"/> to a profile file and the package manifest beside it, if there is one.</summary>
    public static void AssertExecutable(string profilePath)
    {
        var profile = RunnerContracts.ResolveExecutionProfile(profilePath);
        var manifest = Path.Combine(Path.GetDirectoryName(profile.Path)!, "manifest.json");
        AssertPackage(File.Exists(manifest) ? EvalPaths.ReadJsonNode(manifest).AsObject() : null, profile);
    }

    /// <summary>
    /// The alternative word sets that name a model: any one word that sets it apart from the runner's default, or, when
    /// only the version differs, every differing number. "use Sonnet" therefore names a Sonnet model, but "run 5 evals"
    /// names none.
    /// </summary>
    private static IEnumerable<string[]> ModelNames(EvalProfile profile, EvalProfile? fallback)
    {
        var words = Words(profile.Model).Where(word => word != profile.Runner).Distinct(StringComparer.Ordinal).ToArray();
        var distinct = profile.Model == fallback?.Model ? words : words.Except(Words(fallback?.Model ?? string.Empty)).ToArray();
        if (distinct.Length == 0) distinct = words;
        var named = distinct.Where(word => word.Any(char.IsLetter)).ToArray();
        return named.Length > 0 ? named.Select(word => new[] { word }) : [distinct];
    }

    /// <summary>
    /// The words that a request instructs. This is a closed list of accepted forms, not language understanding: whatever
    /// it does not recognize is refused, and no refusal repeats the text, which might hold something private.
    /// </summary>
    private static HashSet<string> InstructedWords(string request, EvalProfile profile)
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

        return words.TakeWhile(word => !Contrasts.Contains(word)).ToHashSet(StringComparer.Ordinal);
    }

    private static bool LooksSecret(string part, string model) =>
        !part.Contains(model, StringComparison.OrdinalIgnoreCase)
        && (part.Contains('=') || (part.Length >= 20 && part.Any(char.IsLetter) && part.Any(char.IsDigit)));

    private static IEnumerable<string> Words(string text) => WordPattern().Matches(text.ToLowerInvariant()).Select(match => match.Value);

    private static string? Optional(JsonNode? node) => PackageIntegrity.JsonText(node) is { Length: > 0 } text ? text : null;

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"[\r\n;?]|[.!]\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBreakPattern();

    [GeneratedRegex(@"n['\u2019]t\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NegationPattern();
}
