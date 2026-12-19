using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Evals;

internal sealed record HarnessModelsOptions(
    string? Runner,
    string? CatalogPath,
    string? RequireModel,
    bool Refresh,
    string RepositoryRoot,
    string? PathOverride = null,
    string? PwshPathOverride = null);

internal sealed record HarnessModelChoice(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("availability")] string Availability,
    [property: JsonPropertyName("source")] string Source);

internal sealed record HarnessModelsOutput(
    [property: JsonPropertyName("schema")] string Schema,
    [property: JsonPropertyName("runner")] string Runner,
    [property: JsonPropertyName("harness")] string Harness,
    [property: JsonPropertyName("policy")] string Policy,
    [property: JsonPropertyName("models")] IReadOnlyList<HarnessModelChoice> Models);

/// <summary>
/// Lists current model selectors for a supported eval harness (<c>claude</c>, <c>codex</c>, <c>opencode</c>) without
/// ever executing a model prompt (<c>agentic-tooling eval-models</c>, JSON schema <c>codebeltnet/agentic/harness-models/1</c>).
/// </summary>
internal static partial class HarnessModelsCommand
{
    public const string Schema = "codebeltnet/agentic/harness-models/1";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly string[] SupportedRunnerIds = ["claude", "codex", "opencode"];

    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly HashSet<string> PaidAvailabilityTokens = new(StringComparer.OrdinalIgnoreCase)
        { "paid", "subscription", "metered" };

    private static readonly HashSet<string> TextOperations = new(StringComparer.OrdinalIgnoreCase)
        { "language", "chat", "completion" };

    public static async Task<int> RunAsync(
        HarnessModelsOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Runner))
        {
            await stderr.WriteLineAsync($"Runner is required. Supported runner IDs: {string.Join(", ", SupportedRunnerIds)}.").ConfigureAwait(false);
            return 2;
        }

        var runner = SupportedRunnerIds.FirstOrDefault(id => string.Equals(id, options.Runner, StringComparison.OrdinalIgnoreCase));
        if (runner is null)
        {
            await stderr.WriteLineAsync($"Unsupported runner '{options.Runner}'. Supported runner IDs: {string.Join(", ", SupportedRunnerIds)}.").ConfigureAwait(false);
            return 2;
        }

        try
        {
            var output = await DiscoverAsync(options with { Runner = runner }, cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(output, OutputJsonOptions)).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await stderr.WriteLineAsync(exception.Message).ConfigureAwait(false);
            return 2;
        }
    }

    internal static async Task<HarnessModelsOutput> DiscoverAsync(HarnessModelsOptions options, CancellationToken cancellationToken)
    {
        var runner = options.Runner!;
        var models = new List<HarnessModelChoice>(
            !string.IsNullOrWhiteSpace(options.CatalogPath)
                ? ParseCatalogFile(options.CatalogPath, runner)
                : runner switch
                {
                    "claude" => await DiscoverClaudeAsync(options, cancellationToken).ConfigureAwait(false),
                    "codex" => await DiscoverCodexAsync(options, cancellationToken).ConfigureAwait(false),
                    "opencode" => await DiscoverOpenCodeAsync(options, cancellationToken).ConfigureAwait(false),
                    _ => throw new InvalidOperationException($"Unsupported runner '{runner}'."),
                });

        if (models.Count == 0)
        {
            throw new InvalidOperationException($"No models were returned for {GetHarnessDisplayName(runner)}.");
        }

        if (runner == "claude" && !string.IsNullOrWhiteSpace(options.RequireModel))
        {
            var pattern = ReadClaudeSelectorPattern();
            if (!Regex.IsMatch(options.RequireModel, pattern, RegexOptions.CultureInvariant, RegexTimeout))
            {
                throw new InvalidOperationException(
                    $"Claude Code model '{options.RequireModel}' is not a full Claude model id. Aliases resolve to a moving target and cannot satisfy the exact model lock; choose a full id such as: {string.Join(", ", models.Select(m => m.Id))}");
            }

            if (!models.Any(m => string.Equals(m.Id, options.RequireModel, StringComparison.OrdinalIgnoreCase)))
            {
                models.Add(new HarnessModelChoice(
                    options.RequireModel,
                    options.RequireModel,
                    "unknown",
                    "explicit selector (verified at execution)"));
            }
        }

        if (!string.IsNullOrWhiteSpace(options.RequireModel)
            && !models.Any(m => string.Equals(m.Id, options.RequireModel, StringComparison.OrdinalIgnoreCase)))
        {
            var available = string.Join(", ", models.Select(m => m.Id));
            throw new InvalidOperationException(
                $"Required model '{options.RequireModel}' was not returned by current {GetHarnessDisplayName(runner)} discovery. Available models: {available}");
        }

        return new HarnessModelsOutput(Schema, runner, GetHarnessDisplayName(runner), "all", models);
    }

    internal static IReadOnlyList<HarnessModelChoice> ParseOpenCodeV1TextCatalog(string text)
    {
        var models = new List<HarnessModelChoice>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? currentSelector = null;
        var buffer = new List<string>();
        var depth = 0;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;

            if (depth == 0 && OpenCodeV1SelectorPattern().IsMatch(trimmed))
            {
                currentSelector = trimmed;
                continue;
            }

            if (trimmed.StartsWith('{') || depth > 0)
            {
                buffer.Add(line);
                foreach (var ch in line)
                {
                    if (ch == '{') depth++;
                    else if (ch == '}') depth--;
                }

                if (depth <= 0 && buffer.Count > 0)
                {
                    using var doc = JsonDocument.Parse(string.Join("\n", buffer));
                    var choice = ConvertModelChoice(doc.RootElement, "opencode", "opencode models --verbose", currentSelector);
                    if (choice is not null)
                    {
                        models.Add(choice);
                    }

                    buffer.Clear();
                    depth = 0;
                    currentSelector = null;
                }
            }
        }

        return models;
    }

    internal static IReadOnlyList<HarnessModelChoice> ParseCatalogJson(JsonElement catalog, string runner, string source)
    {
        var raw = new List<(JsonElement Element, string? FallbackId)>();
        if (catalog.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in catalog.EnumerateArray())
            {
                raw.Add((item, null));
            }
        }
        else if (catalog.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(catalog, "models", out var modelsProp) && modelsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in modelsProp.EnumerateArray())
                {
                    raw.Add((item, null));
                }
            }
            else
            {
                foreach (var property in catalog.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Object && property.Value.EnumerateObject().Any())
                    {
                        raw.Add((property.Value, property.Name));
                    }
                }
            }
        }

        var choices = new List<HarnessModelChoice>();
        foreach (var (element, fallbackId) in raw)
        {
            var choice = ConvertModelChoice(element, runner, source, explicitSelector: null, fallbackId: fallbackId);
            if (choice is not null)
            {
                choices.Add(choice);
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<HarnessModelChoice>();
        foreach (var choice in choices.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(choice.Id))
            {
                deduped.Add(choice);
            }
        }

        return deduped;
    }

    private static IReadOnlyList<HarnessModelChoice> ParseCatalogFile(string catalogPath, string runner)
    {
        if (!File.Exists(catalogPath))
        {
            throw new InvalidOperationException($"Catalog fixture '{catalogPath}' does not exist.");
        }

        var full = Path.GetFullPath(catalogPath);
        using var doc = JsonDocument.Parse(File.ReadAllText(full, new UTF8Encoding(false)));
        return ParseCatalogJson(doc.RootElement, runner, catalogPath);
    }

    private static async Task<IReadOnlyList<HarnessModelChoice>> DiscoverClaudeAsync(HarnessModelsOptions options, CancellationToken cancellationToken)
    {
        var command = EvalProbeEnvironment.ResolveExternalCommand("claude", options.PathOverride, options.PwshPathOverride)
            ?? throw new InvalidOperationException("Claude Code CLI executable (claude) is not available on PATH.");
        var version = await RunDiscoveryCommandAsync(command, ["--version"], TimeSpan.FromSeconds(60), options.PathOverride, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException("Claude Code CLI did not report a version.");
        }

        var referencePath = Path.Combine(EvalPreparationCommand.Resources, "eval-runners", "claude", "reference.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(referencePath, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false));
        return ParseCatalogJson(doc.RootElement, "claude", "Claude reference profile (Claude Code has no model-free listing command)");
    }

    private static async Task<IReadOnlyList<HarnessModelChoice>> DiscoverCodexAsync(HarnessModelsOptions options, CancellationToken cancellationToken)
    {
        var command = EvalProbeEnvironment.ResolveExternalCommand("codex", options.PathOverride, options.PwshPathOverride)
            ?? throw new InvalidOperationException("Codex CLI executable is not available on PATH.");
        var stdout = await RunDiscoveryCommandAsync(command, ["debug", "models"], TimeSpan.FromSeconds(60), options.PathOverride, cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(stdout);
        return ParseCatalogJson(doc.RootElement, "codex", "codex debug models");
    }

    private static async Task<IReadOnlyList<HarnessModelChoice>> DiscoverOpenCodeAsync(HarnessModelsOptions options, CancellationToken cancellationToken)
    {
        var command = EvalProbeEnvironment.ResolveExternalCommand("opencode", options.PathOverride, options.PwshPathOverride)
            ?? throw new InvalidOperationException("OpenCode CLI executable is not available on PATH.");
        var version = await RunDiscoveryCommandAsync(command, ["--version"], TimeSpan.FromSeconds(60), options.PathOverride, cancellationToken).ConfigureAwait(false);
        if (EvalProbeEnvironment.IsOpenCodeV2Version(version))
        {
            if (options.Refresh)
            {
                throw new InvalidOperationException("OpenCode v2 model discovery has no explicit refresh flag. Retry without --refresh.");
            }

            var listStdout = await RunDiscoveryCommandAsync(command, ["models"], TimeSpan.FromSeconds(60), options.PathOverride, cancellationToken).ConfigureAwait(false);
            var catalogStdout = await RunDiscoveryCommandAsync(command, ["api", "model.list"], TimeSpan.FromSeconds(60), options.PathOverride, cancellationToken).ConfigureAwait(false);
            return ParseOpenCodeV2Catalog(listStdout, catalogStdout, options.RequireModel);
        }

        var args = options.Refresh ? new[] { "models", "--verbose", "--refresh" } : ["models", "--verbose"];
        var stdout = await RunDiscoveryCommandAsync(command, args, TimeSpan.FromSeconds(180), options.PathOverride, cancellationToken).ConfigureAwait(false);
        return ParseOpenCodeV1TextCatalog(stdout);
    }

    internal static IReadOnlyList<HarnessModelChoice> ParseOpenCodeV2Catalog(string modelsListOutput, string apiModelListJson, string? requireModel)
    {
        using var doc = JsonDocument.Parse(apiModelListJson);
        var bySelector = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (TryGetPropertyIgnoreCase(doc.RootElement, "data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in data.EnumerateArray())
            {
                var providerId = GetFirstString(model, "providerID", "providerId", "provider");
                var modelId = GetFirstString(model, "id");
                if (!string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(modelId))
                {
                    bySelector[$"{providerId}/{modelId}"] = model;
                }
            }
        }

        var results = new List<HarnessModelChoice>();
        foreach (var rawLine in modelsListOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var selector = rawLine.Trim();
            if (!OpenCodeV2SelectorPattern().IsMatch(selector)) continue;

            if (bySelector.TryGetValue(selector, out var model))
            {
                var choice = ConvertModelChoice(model, "opencode", "opencode models and api model.list", explicitSelector: selector);
                if (choice is not null)
                {
                    results.Add(choice);
                }

                if (!string.IsNullOrWhiteSpace(requireModel)
                    && TryGetPropertyIgnoreCase(model, "variants", out var variants)
                    && variants.ValueKind == JsonValueKind.Array)
                {
                    foreach (var variant in variants.EnumerateArray())
                    {
                        var variantId = GetFirstString(variant, "id");
                        if (!string.IsNullOrWhiteSpace(variantId)
                            && string.Equals($"{selector}#{variantId}", requireModel, StringComparison.Ordinal))
                        {
                            var variantChoice = ConvertModelChoice(model, "opencode", "opencode api model.list variant", explicitSelector: requireModel);
                            if (variantChoice is not null)
                            {
                                results.Add(variantChoice);
                            }
                        }
                    }
                }
            }
            else
            {
                results.Add(new HarnessModelChoice(selector, selector, "unknown", "opencode models and api model.list"));
            }
        }

        return results;
    }

    private static async Task<string> RunDiscoveryCommandAsync(
        ExternalCommandInfo command,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        string? pathOverride,
        CancellationToken cancellationToken)
    {
        var work = Path.Combine(ProbeEnvironment.ResolveProbeTempRoot(), "agentic-model-discovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var env = EvalProbeEnvironment.CreateModelDiscoveryEnvironment();
            if (!string.IsNullOrWhiteSpace(pathOverride))
            {
                env["PATH"] = pathOverride;
            }

            var fullArgs = new List<string>(command.Prefix.Count + arguments.Count);
            fullArgs.AddRange(command.Prefix);
            fullArgs.AddRange(arguments);

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var gate = new Lock();
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest(command.FileName, fullArgs, work, env, timeout, ClearEnvironment: true),
                (line, isStderr) =>
                {
                    lock (gate)
                    {
                        (isStderr ? stderr : stdout).AppendLine(line);
                    }
                },
                onStarted: null,
                cancellationToken).ConfigureAwait(false);

            if (outcome.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (outcome.TimedOut)
            {
                throw new InvalidOperationException($"Command '{command.Source}' timed out during model discovery.");
            }

            if (outcome.ExitCode != 0)
            {
                var detail = string.Join("\n", new[] { stdout.ToString(), stderr.ToString() }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
                throw new InvalidOperationException(
                    $"Command '{command.Source} {string.Join(' ', arguments)}' failed during model discovery with exit code {outcome.ExitCode}. {detail}");
            }

            return stdout.ToString();
        }
        finally
        {
            if (Directory.Exists(work))
            {
                try
                {
                    Directory.Delete(work, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup of the temporary model-discovery working directory.
                }
            }
        }
    }

    private static string ReadClaudeSelectorPattern()
    {
        var referencePath = Path.Combine(EvalPreparationCommand.Resources, "eval-runners", "claude", "reference.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(referencePath, new UTF8Encoding(false)));
        if (TryGetPropertyIgnoreCase(doc.RootElement, "model_selector_pattern", out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString()!;
        }

        throw new InvalidOperationException($"Missing model_selector_pattern in '{referencePath}'.");
    }

    private static HarnessModelChoice? ConvertModelChoice(
        JsonElement model,
        string runner,
        string source,
        string? explicitSelector,
        string? fallbackId = null)
    {
        if (model.ValueKind != JsonValueKind.Object) return null;

        var operation = GetFirstString(model, "operation");
        if (!string.IsNullOrWhiteSpace(operation) && !TextOperations.Contains(operation))
        {
            return null;
        }

        var id = !string.IsNullOrWhiteSpace(explicitSelector)
            ? explicitSelector
            : GetFirstString(model, "id", "slug", "model", "modelId", "model_id") ?? fallbackId;
        if (string.IsNullOrWhiteSpace(id)) return null;

        var provider = GetFirstString(model, "providerID", "providerId", "provider");
        if (runner == "opencode" && !id.Contains('/', StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(provider))
        {
            id = $"{provider}/{id}";
        }

        var displayName = GetFirstString(model, "display_name", "displayName", "name");
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = id;
        }

        return new HarnessModelChoice(id, displayName, GetModelAvailability(model), source);
    }

    private static string GetModelAvailability(JsonElement model)
    {
        var explicitAvailability = GetFirstString(model, "availability", "billing", "usageCostDisplay");
        if (!string.IsNullOrWhiteSpace(explicitAvailability))
        {
            if (string.Equals(explicitAvailability, "free", StringComparison.OrdinalIgnoreCase)) return "free";
            if (PaidAvailabilityTokens.Contains(explicitAvailability)) return "paid";
        }

        foreach (var flagName in new[] { "free", "isFree" })
        {
            if (TryGetPropertyIgnoreCase(model, flagName, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return prop.GetBoolean() ? "free" : "paid";
            }
        }

        foreach (var priceName in new[] { "pricing", "cost" })
        {
            if (TryGetPropertyIgnoreCase(model, priceName, out var priceProp))
            {
                var numbers = new List<double>();
                CollectNumbers(priceProp, numbers);
                if (numbers.Count > 0)
                {
                    return numbers.Any(n => n > 0) ? "paid" : "free";
                }
            }
        }

        return "unknown";
    }

    private static void CollectNumbers(JsonElement element, List<double> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetDouble(out var number)) target.Add(number);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CollectNumbers(item, target);
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject()) CollectNumbers(prop.Value, target);
                break;
        }
    }

    private static string? GetFirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(element, name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value)) return true;
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string GetHarnessDisplayName(string runner) => runner switch
    {
        "claude" => "Claude Code",
        "codex" => "Codex CLI",
        "opencode" => "OpenCode",
        _ => runner,
    };

    [GeneratedRegex(@"^[^\s/]+/.+$", RegexOptions.CultureInvariant)]
    private static partial Regex OpenCodeV1SelectorPattern();

    [GeneratedRegex(@"^[^\s/#]+/[^\s#]+$", RegexOptions.CultureInvariant)]
    private static partial Regex OpenCodeV2SelectorPattern();
}
