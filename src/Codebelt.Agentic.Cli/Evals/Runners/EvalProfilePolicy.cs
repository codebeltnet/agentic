using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// The runner, model and reasoning effort that every worker and grader of a package uses, written as
/// <c>runner/model/effort</c> with <c>default</c> when no effort is passed to the runner. "none" is an effort of its own.
/// </summary>
internal sealed record EvalProfile(string Runner, string Model, string? ReasoningEffort)
{
    public const string NoEffort = "default";

    public override string ToString() => $"{Runner}/{Model}/{ReasoningEffort ?? NoEffort}";
}

/// <summary>
/// Decides which evaluation profile may start model sessions: the repository reference, or exactly the one recorded as
/// authorized. Preparation applies it before it writes a package, package identity before Phase 1, and
/// <see cref="NativeEvalRunner.ExecuteAsync"/> before each worker or grader session.
/// </summary>
/// <remarks>
/// The caller reads what the human asked for and states it as one complete profile. This class compares that profile and
/// never interprets the human's sentence, which is recorded for a human to audit. No local check can prove who wrote it.
/// </remarks>
internal static class EvalProfilePolicy
{
    public const string StopGuidance =
        "Report this blocker and stop. Only the human can choose another evaluation profile; a failure, rate limit, unavailable model or general authorization never does.";

    private const int MaxRequestLength = 200;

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

    /// <summary>
    /// Accepts the reference when nothing else was authorized, and otherwise only the profile that
    /// <paramref name="authorizedProfile"/> states in full, together with the human's request for it.
    /// </summary>
    public static void AssertAuthorized(EvalProfile profile, string? authorizedProfile, string? humanRequest)
    {
        if (string.IsNullOrWhiteSpace(authorizedProfile) && string.IsNullOrWhiteSpace(humanRequest))
        {
            var reference = Reference;
            if (profile == reference) return;
            throw new InvalidOperationException($"Evaluation profile '{profile}' is not the repository default '{reference}', and no human authorization for it is recorded. {StopGuidance}");
        }

        if (string.IsNullOrWhiteSpace(authorizedProfile) || string.IsNullOrWhiteSpace(humanRequest))
        {
            throw new InvalidOperationException($"An authorization needs both the complete profile as runner/model/effort and the human's own request for it. {StopGuidance}");
        }

        // Either value would let one text stand for two profiles.
        if (profile.ReasoningEffort is { } effort && (effort == EvalProfile.NoEffort || effort.Contains('/')))
        {
            throw new InvalidOperationException($"Reasoning effort '{effort}' cannot be authorized unambiguously. {StopGuidance}");
        }

        if (authorizedProfile != profile.ToString())
        {
            throw new InvalidOperationException($"Evaluation profile '{profile}' is selected, but '{authorizedProfile}' is authorized. {StopGuidance}");
        }

        if (humanRequest.Length > MaxRequestLength || humanRequest.AsSpan().ContainsAny('\r', '\n'))
        {
            throw new InvalidOperationException($"The recorded human request must be one line of at most {MaxRequestLength} characters, without other conversation content. {StopGuidance}");
        }

        if (humanRequest.Split(' ').Any(part => LooksSecret(part, profile.Model)))
        {
            throw new InvalidOperationException($"The recorded human request seems to hold a credential, which must never be recorded. {StopGuidance}");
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

        if (!readsEvidence) AssertAuthorized(profile, Optional(selection?["authorized_profile"]), Optional(selection?["human_request"]));
    }

    /// <summary>Applies <see cref="AssertPackage"/> to a profile file and the package manifest beside it, if there is one.</summary>
    public static void AssertExecutable(string profilePath)
    {
        var profile = RunnerContracts.ResolveExecutionProfile(profilePath);
        var manifest = Path.Combine(Path.GetDirectoryName(profile.Path)!, "manifest.json");
        AssertPackage(File.Exists(manifest) ? EvalPaths.ReadJsonNode(manifest).AsObject() : null, profile);
    }

    private static bool LooksSecret(string part, string model) =>
        !part.Contains(model, StringComparison.OrdinalIgnoreCase)
        && (part.Contains('=') || (part.Length >= 20 && part.Any(char.IsLetter) && part.Any(char.IsDigit)));

    private static string? Optional(JsonNode? node) => PackageIntegrity.JsonText(node) is { Length: > 0 } text ? text : null;
}
