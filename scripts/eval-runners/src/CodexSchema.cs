using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>Model-free structural validation of the installed Codex app-server v2 protocol schema.</summary>
internal sealed partial class CodexEvalRunner
{
    private static readonly string[] RequiredSchemaNames = ["SkillsListParams", "SkillsListResponse", "ThreadStartParams", "ThreadStartResponse", "TurnStartParams", "TurnStartResponse", "ModelReroutedNotification"];
    private static readonly string[] SupplementalSchemaNames = ["ThreadReadParams", "ThreadReadResponse"];

    internal static JsonNode? GetSchemaProperty(JsonNode? schema, string propertyName) => schema?["properties"]?[propertyName];

    internal static string GetSchemaReference(JsonNode? schema)
    {
        var direct = J.Str(schema?["$ref"]);
        if (!string.IsNullOrWhiteSpace(direct)) return direct;
        foreach (var keyword in new[] { "anyOf", "allOf" })
        {
            foreach (var alternative in J.Items(schema?[keyword]))
            {
                var reference = J.Str(alternative?["$ref"]);
                if (!string.IsNullOrWhiteSpace(reference)) return reference;
            }
        }

        return string.Empty;
    }

    private static JsonNode? RequireSchemaProperty(JsonNode? schema, string propertyName, List<string> errors, string schemaName)
    {
        if (schema is null)
        {
            errors.Add($"{schemaName} schema is missing.");
            return null;
        }

        var property = GetSchemaProperty(schema, propertyName);
        if (property is null)
        {
            errors.Add($"{schemaName}.properties.{propertyName} is missing.");
            return null;
        }

        if (!J.Items(schema["required"]).Select(J.Str).Contains(propertyName, StringComparer.Ordinal))
        {
            errors.Add($"{schemaName}.required does not contain '{propertyName}'.");
        }

        return property;
    }

    private static JsonNode? GetSchemaDefinition(JsonNode? schema, string definitionName, List<string> errors, string schemaName, JsonNode? definitions)
    {
        var source = definitions ?? schema?["definitions"];
        var definition = source?[definitionName];
        if (definition is null) errors.Add($"{schemaName}.definitions.{definitionName} is missing.");
        return definition;
    }

    internal static bool SchemaHasType(JsonNode? schema, string typeName) => J.Items(schema?["type"]).Select(J.Str).Contains(typeName, StringComparer.Ordinal);

    internal sealed record SchemaSource(bool Available, string Detail, Dictionary<string, JsonNode> Schemas, JsonNode? Definitions, string? SourcePath, string? SourceKind,
        List<string> Missing, List<string> SupplementalMissing)
    {
        public bool SupplementalAvailable => SupplementalMissing.Count == 0;
    }

    internal static SchemaSource ResolveSchemaSource(string schemaDirectory, IReadOnlyList<string> requiredNames, IReadOnlyList<string> optionalNames)
    {
        var files = Directory.EnumerateFiles(schemaDirectory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        var bundleCandidates = files.Where(f => System.IO.Path.GetFileName(f) == "codex_app_server_protocol.v2.schemas.json").ToList();
        var cache = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        JsonNode? definitions = null;
        var errors = new List<string>();
        var missingRequired = new List<string>();
        var missingOptional = new List<string>();
        string? sourcePath = null;
        string? sourceKind = null;
        void AddMissing(string name)
        {
            if (requiredNames.Contains(name)) missingRequired.Add(name);
            else missingOptional.Add(name);
        }

        if (bundleCandidates.Count > 1)
        {
            errors.Add($"Installed Codex app-server has multiple v2 schema bundles: {string.Join(", ", bundleCandidates)}.");
        }
        else if (bundleCandidates.Count == 1)
        {
            sourcePath = bundleCandidates[0];
            sourceKind = "aggregate_v2_bundle";
            try
            {
                definitions = JsonNode.Parse(File.ReadAllText(sourcePath, Utf8NoBom))?["definitions"];
                if (definitions is null)
                {
                    errors.Add($"Installed Codex v2 schema bundle '{sourcePath}' has no definitions object.");
                    missingRequired.AddRange(requiredNames);
                    missingOptional.AddRange(optionalNames);
                }
                else
                {
                    foreach (var name in requiredNames.Concat(optionalNames))
                    {
                        if (definitions[name] is { } definition) cache[name] = definition;
                        else AddMissing(name);
                    }
                }
            }
            catch (System.Text.Json.JsonException ex)
            {
                errors.Add($"Installed Codex v2 schema bundle '{sourcePath}' is not valid JSON: {ex.Message}");
            }
        }
        else
        {
            sourceKind = "recursive_individual_files";
            foreach (var name in requiredNames.Concat(optionalNames))
            {
                var matches = files.Where(f => System.IO.Path.GetFileName(f) == name + ".json").ToList();
                if (matches.Count == 0)
                {
                    AddMissing(name);
                    continue;
                }

                if (matches.Count > 1)
                {
                    errors.Add($"Installed Codex app-server has multiple unambiguous schema files for '{name}': {string.Join(", ", matches)}.");
                    continue;
                }

                try
                {
                    var parsed = JsonNode.Parse(File.ReadAllText(matches[0], Utf8NoBom));
                    if (parsed is null) errors.Add($"Installed app-server schema file '{matches[0]}' is empty.");
                    else cache[name] = parsed;
                }
                catch (System.Text.Json.JsonException ex)
                {
                    errors.Add($"Installed app-server schema file '{matches[0]}' is not valid JSON: {ex.Message}");
                }
            }
        }

        if (missingRequired.Count > 0)
        {
            errors.Insert(0, missingRequired.Count == 1
                ? $"Installed Codex app-server schema is missing required v2 schema: {missingRequired[0]}."
                : $"Installed Codex app-server schemas are missing required v2 schemas: {string.Join(", ", missingRequired)}.");
        }

        if (missingOptional.Count == 1)
        {
            errors.Add($"Installed Codex app-server schema is missing one member of the supplemental thread/read v2 schema pair: {missingOptional[0]}.");
        }

        return new SchemaSource(errors.Count == 0 && missingRequired.Count == 0, string.Join(' ', errors), cache, definitions, sourcePath, sourceKind, missingRequired, missingOptional);
    }

    internal sealed record NativeWorkerProbe(bool Available, string Detail, bool SupportsProviderModelFallback = false, string? SchemaDirectory = null, string? SchemaSource = null,
        string? SchemaSourceKind = null, IReadOnlyList<string>? SandboxModes = null, bool ThreadReadSchemaAvailable = false);

    private static async Task<NativeWorkerProbe> GetNativeWorkerProbeAsync(ResolvedExternalCommand command, Inputs inputs, CancellationToken cancellationToken)
    {
        var environment = RunnerEnvironment.CreateRunnerEnvironment(inputs.Run);
        var help = await InvokeCliAsync(command, ["app-server", "--help"], inputs, environment, timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (help.TimedOut || help.ExitCode != 0)
        {
            return new NativeWorkerProbe(false, $"codex app-server --help failed with exit status {help.ExitCode}.");
        }

        if (!(help.Stdout + "\n" + help.Stderr).Contains("generate-json-schema", StringComparison.OrdinalIgnoreCase))
        {
            return new NativeWorkerProbe(false, "The installed Codex CLI does not advertise app-server schema generation.");
        }

        // The runner opens a fresh app-server thread per arm. Model-driven subagent feature flags do not govern
        // thread/start or turn/start.
        var schemaRelativeDirectory = System.IO.Path.Combine(System.IO.Path.GetRelativePath(inputs.Run.WorkingDirectoryPath, inputs.Run.HomeDirectoryPath), "evidence/codex-app-server-schema");
        var schemaDirectory = System.IO.Path.GetFullPath(System.IO.Path.Combine(inputs.Run.WorkingDirectoryPath, schemaRelativeDirectory));
        Directory.CreateDirectory(schemaDirectory);
        var schemaProcess = await InvokeCliAsync(command, ["app-server", "generate-json-schema", $"--out={schemaRelativeDirectory}"], inputs, environment, timeoutSeconds: 60, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (schemaProcess.TimedOut || schemaProcess.ExitCode != 0)
        {
            return new NativeWorkerProbe(false, $"Codex app-server schema generation failed with exit status {schemaProcess.ExitCode}: {schemaProcess.Stdout} {schemaProcess.Stderr}.");
        }

        var resolution = ResolveSchemaSource(schemaDirectory, RequiredSchemaNames, SupplementalSchemaNames);
        if (!resolution.Available)
        {
            return new NativeWorkerProbe(false, resolution.Detail, false, schemaDirectory, resolution.SourcePath, resolution.SourceKind);
        }

        var schemas = resolution.Schemas;
        var defs = resolution.Definitions;
        var errors = new List<string>();
        schemas.TryGetValue("ThreadStartParams", out var threadStartParams);
        schemas.TryGetValue("ThreadStartResponse", out var threadStartResponse);
        schemas.TryGetValue("TurnStartParams", out var turnStartParams);
        schemas.TryGetValue("TurnStartResponse", out var turnStartResponse);
        schemas.TryGetValue("SkillsListParams", out var skillsListParams);
        schemas.TryGetValue("SkillsListResponse", out var skillsListResponse);
        schemas.TryGetValue("ThreadReadParams", out var threadReadParams);
        schemas.TryGetValue("ThreadReadResponse", out var threadReadResponse);
        schemas.TryGetValue("ModelReroutedNotification", out var modelRerouted);
        var threadReadSchemaAvailable = resolution.SupplementalAvailable;

        if (!SchemaHasType(GetSchemaProperty(skillsListParams, "cwds"), "array")) errors.Add("SkillsListParams.properties.cwds must include type array.");
        if (!SchemaHasType(GetSchemaProperty(skillsListParams, "forceReload"), "boolean")) errors.Add("SkillsListParams.properties.forceReload must include type boolean.");
        var skillsListData = RequireSchemaProperty(skillsListResponse, "data", errors, "SkillsListResponse");
        if (!SchemaHasType(skillsListData, "array")) errors.Add("SkillsListResponse.properties.data must include type array.");
        var skillsListEntry = GetSchemaDefinition(skillsListResponse, "SkillsListEntry", errors, "SkillsListResponse", defs);
        var skillMetadata = GetSchemaDefinition(skillsListResponse, "SkillMetadata", errors, "SkillsListResponse", defs);
        RequireSchemaProperty(skillsListEntry, "skills", errors, "SkillsListResponse.definitions.SkillsListEntry");
        foreach (var field in new[] { "name", "path", "enabled" }) RequireSchemaProperty(skillMetadata, field, errors, "SkillsListResponse.definitions.SkillMetadata");
        if (!SchemaHasType(GetSchemaProperty(skillMetadata, "name"), "string")) errors.Add("SkillMetadata.name must include type string.");
        if (!SchemaHasType(GetSchemaProperty(skillMetadata, "enabled"), "boolean")) errors.Add("SkillMetadata.enabled must include type boolean.");

        foreach (var field in new[] { "model", "cwd", "approvalPolicy", "sandbox", "ephemeral" })
        {
            if (GetSchemaProperty(threadStartParams, field) is null) errors.Add($"ThreadStartParams.properties.{field} is missing.");
        }

        foreach (var field in new[] { "model", "cwd" })
        {
            if (!SchemaHasType(GetSchemaProperty(threadStartParams, field), "string")) errors.Add($"ThreadStartParams.properties.{field} must include type string.");
        }

        if (!SchemaHasType(GetSchemaProperty(threadStartParams, "ephemeral"), "boolean")) errors.Add("ThreadStartParams.properties.ephemeral must include type boolean.");
        if (GetSchemaReference(GetSchemaProperty(threadStartParams, "approvalPolicy")) != "#/definitions/AskForApproval") errors.Add("ThreadStartParams.approvalPolicy must reference definitions.AskForApproval.");
        var sandboxReference = GetSchemaReference(GetSchemaProperty(threadStartParams, "sandbox"));
        var sandboxDefinition = sandboxReference == "#/definitions/SandboxMode" ? GetSchemaDefinition(threadStartParams, "SandboxMode", errors, "ThreadStartParams", defs) : null;
        if (sandboxReference != "#/definitions/SandboxMode" || sandboxDefinition is null) errors.Add("ThreadStartParams.sandbox must reference definitions.SandboxMode.");
        var sandboxEnum = J.Items(sandboxDefinition?["enum"]).Select(J.Str).ToList();
        foreach (var mode in new[] { "read-only", "workspace-write", "danger-full-access" })
        {
            if (!sandboxEnum.Contains(mode)) errors.Add($"ThreadStartParams.definitions.SandboxMode.enum is missing '{mode}'.");
        }

        var fallbackProperty = GetSchemaProperty(threadStartParams, "allowProviderModelFallback");
        var supportsProviderModelFallback = fallbackProperty is not null;
        if (supportsProviderModelFallback && !SchemaHasType(fallbackProperty, "boolean")) errors.Add("ThreadStartParams.allowProviderModelFallback must include type boolean when installed.");

        foreach (var field in new[] { "model", "cwd", "thread" }) RequireSchemaProperty(threadStartResponse, field, errors, "ThreadStartResponse");
        var instructionSources = GetSchemaProperty(threadStartResponse, "instructionSources");
        if (instructionSources is null) errors.Add("ThreadStartResponse.properties.instructionSources is missing.");
        else if (!SchemaHasType(instructionSources, "array")) errors.Add("ThreadStartResponse.instructionSources must be an array when present.");
        else if (GetSchemaReference(instructionSources["items"]) != "#/definitions/LegacyAppPathString") errors.Add("ThreadStartResponse.instructionSources.items must reference definitions.LegacyAppPathString.");
        if (GetSchemaReference(GetSchemaProperty(threadStartResponse, "thread")) != "#/definitions/Thread") errors.Add("ThreadStartResponse.thread must reference definitions.Thread.");
        if (!SchemaHasType(GetSchemaProperty(threadStartResponse, "model"), "string")) errors.Add("ThreadStartResponse.model must include type string.");
        if (GetSchemaReference(GetSchemaProperty(threadStartResponse, "cwd")) != "#/definitions/AbsolutePathBuf") errors.Add("ThreadStartResponse.cwd must reference definitions.AbsolutePathBuf.");
        var threadDefinition = GetSchemaDefinition(threadStartResponse, "Thread", errors, "ThreadStartResponse", defs);
        foreach (var field in new[] { "id", "cwd", "ephemeral", "sessionId" }) RequireSchemaProperty(threadDefinition, field, errors, "ThreadStartResponse.definitions.Thread");
        if (!SchemaHasType(GetSchemaProperty(threadDefinition, "id"), "string")) errors.Add("ThreadStartResponse.definitions.Thread.id must include type string.");
        if (GetSchemaReference(GetSchemaProperty(threadDefinition, "cwd")) != "#/definitions/AbsolutePathBuf") errors.Add("ThreadStartResponse.definitions.Thread.cwd must reference definitions.AbsolutePathBuf.");
        if (!SchemaHasType(GetSchemaProperty(threadDefinition, "ephemeral"), "boolean")) errors.Add("ThreadStartResponse.definitions.Thread.ephemeral must include type boolean.");
        if (!SchemaHasType(GetSchemaProperty(threadDefinition, "sessionId"), "string")) errors.Add("ThreadStartResponse.definitions.Thread.sessionId must include type string.");

        foreach (var field in new[] { "input", "threadId" }) RequireSchemaProperty(turnStartParams, field, errors, "TurnStartParams");
        if (!SchemaHasType(GetSchemaProperty(turnStartParams, "input"), "array")) errors.Add("TurnStartParams.input must be an array.");
        if (GetSchemaReference(GetSchemaProperty(turnStartParams, "input")?["items"]) != "#/definitions/UserInput") errors.Add("TurnStartParams.input.items must reference definitions.UserInput.");
        if (!SchemaHasType(GetSchemaProperty(turnStartParams, "threadId"), "string")) errors.Add("TurnStartParams.threadId must include type string.");
        foreach (var field in new[] { "cwd", "model" })
        {
            var property = GetSchemaProperty(turnStartParams, field);
            if (property is null) errors.Add($"TurnStartParams.properties.{field} is missing.");
            else if (!SchemaHasType(property, "string")) errors.Add($"TurnStartParams.properties.{field} must include type string.");
        }

        foreach (var (name, reference) in new[] { ("effort", "#/definitions/ReasoningEffort"), ("approvalPolicy", "#/definitions/AskForApproval"), ("sandboxPolicy", "#/definitions/SandboxPolicy") })
        {
            var property = GetSchemaProperty(turnStartParams, name);
            if (property is null) errors.Add($"TurnStartParams.properties.{name} is missing.");
            else if (GetSchemaReference(property) != reference) errors.Add($"TurnStartParams.{name} must reference {reference.Replace("#/definitions/", "definitions.", StringComparison.Ordinal)}.");
        }

        var sandboxPolicyDefinition = GetSchemaDefinition(turnStartParams, "SandboxPolicy", errors, "TurnStartParams", defs);
        var dangerFullAccess = J.Items(sandboxPolicyDefinition?["oneOf"]).Any(option => J.Items(option?["properties"]?["type"]?["enum"]).Select(J.Str).Contains("dangerFullAccess"));
        if (!dangerFullAccess) errors.Add("TurnStartParams.definitions.SandboxPolicy must advertise the dangerFullAccess policy used by the runner.");
        var turnProperty = RequireSchemaProperty(turnStartResponse, "turn", errors, "TurnStartResponse");
        if (GetSchemaReference(turnProperty) != "#/definitions/Turn") errors.Add("TurnStartResponse.turn must reference definitions.Turn.");
        var turnDefinition = GetSchemaDefinition(turnStartResponse, "Turn", errors, "TurnStartResponse", defs);
        foreach (var field in new[] { "id", "items", "status" }) RequireSchemaProperty(turnDefinition, field, errors, "TurnStartResponse.definitions.Turn");
        if (!SchemaHasType(GetSchemaProperty(turnDefinition, "id"), "string")) errors.Add("TurnStartResponse.definitions.Turn.id must include type string.");
        if (!SchemaHasType(GetSchemaProperty(turnDefinition, "items"), "array")) errors.Add("TurnStartResponse.definitions.Turn.items must include type array.");
        if (GetSchemaReference(GetSchemaProperty(turnDefinition, "status")) != "#/definitions/TurnStatus") errors.Add("TurnStartResponse.definitions.Turn.status must reference definitions.TurnStatus.");

        if (threadReadSchemaAvailable)
        {
            RequireSchemaProperty(threadReadParams, "threadId", errors, "ThreadReadParams");
            if (!SchemaHasType(GetSchemaProperty(threadReadParams, "threadId"), "string")) errors.Add("ThreadReadParams.threadId must include type string.");
            if (!SchemaHasType(GetSchemaProperty(threadReadParams, "includeTurns"), "boolean")) errors.Add("ThreadReadParams.includeTurns must be an optional boolean.");
            var threadReadProperty = RequireSchemaProperty(threadReadResponse, "thread", errors, "ThreadReadResponse");
            if (GetSchemaReference(threadReadProperty) != "#/definitions/Thread") errors.Add("ThreadReadResponse.thread must reference definitions.Thread.");
        }

        foreach (var field in new[] { "threadId", "turnId", "fromModel", "toModel", "reason" }) RequireSchemaProperty(modelRerouted, field, errors, "ModelReroutedNotification");
        foreach (var field in new[] { "threadId", "turnId", "fromModel", "toModel" })
        {
            if (!SchemaHasType(GetSchemaProperty(modelRerouted, field), "string")) errors.Add($"ModelReroutedNotification.{field} must include type string.");
        }

        if (GetSchemaReference(GetSchemaProperty(modelRerouted, "reason")) != "#/definitions/ModelRerouteReason") errors.Add("ModelReroutedNotification.reason must reference definitions.ModelRerouteReason.");

        if (errors.Count > 0)
        {
            return new NativeWorkerProbe(false, "Installed Codex app-server schema failed structural validation: " + string.Join(' ', errors), supportsProviderModelFallback, schemaDirectory,
                resolution.SourcePath, resolution.SourceKind, sandboxEnum, threadReadSchemaAvailable);
        }

        var detail = threadReadSchemaAvailable
            ? "The installed Codex v2 app-server schema structurally proves the consumed skills/list, thread/start, turn/start, thread/read, and model/rerouted fields."
            : "The installed Codex v2 app-server schema structurally proves the consumed skills/list, thread/start, turn/start, and model/rerouted fields; thread/read is supplemental and not advertised.";
        detail += supportsProviderModelFallback
            ? " allowProviderModelFallback is supported and will be sent as false; reroute notifications remain fail-closed."
            : " allowProviderModelFallback is not exposed by the installed protocol; reroute notifications remain fail-closed.";
        return new NativeWorkerProbe(true, detail, supportsProviderModelFallback, schemaDirectory, resolution.SourcePath, resolution.SourceKind, sandboxEnum, threadReadSchemaAvailable);
    }
}
