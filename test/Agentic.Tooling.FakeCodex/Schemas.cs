using System.Text.Json.Nodes;

namespace Agentic.Tooling.FakeCodex;

/// <summary>
/// The recorded Codex app-server v2 protocol schema that <c>app-server generate-json-schema</c> writes: an aggregate bundle
/// and one namespaced file per logical schema, shaped like the installed CLI's output.
/// </summary>
internal static class Schemas
{
    public const string Draft = "http://json-schema.org/draft-07/schema#";

    public static readonly string[] LogicalNames =
    [
        "ConfigReadParams", "ConfigReadResponse", "SkillsListParams", "SkillsListResponse", "ThreadStartParams", "ThreadStartResponse",
        "TurnStartParams", "TurnStartResponse", "ThreadReadParams", "ThreadReadResponse", "ModelReroutedNotification",
    ];

    public static JsonObject Definitions() => JsonNode.Parse("""
        {
          "AbsolutePathBuf": { "type": "string" },
          "LegacyAppPathString": { "type": "string" },
          "SandboxMode": { "type": "string", "enum": ["read-only", "workspace-write", "danger-full-access"] },
          "AskForApproval": { "oneOf": [{ "type": "string", "enum": ["untrusted", "on-request", "never"] }] },
          "ReasoningEffort": { "type": "string", "minLength": 1 },
          "ModelRerouteReason": { "type": "string", "enum": ["highRiskCyberActivity"] },
          "TurnStatus": { "type": "string", "enum": ["inProgress", "completed", "failed", "interrupted"] },
          "UserInput": { "oneOf": [{ "type": "object", "required": ["text", "type"], "properties": { "type": { "type": "string", "enum": ["text"] }, "text": { "type": "string" } } }] },
          "SandboxPolicy": { "oneOf": [
            { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "enum": ["dangerFullAccess"] } } },
            { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "enum": ["readOnly"] }, "networkAccess": { "type": "boolean" } } },
            { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "enum": ["workspaceWrite"] }, "writableRoots": { "type": "array", "items": { "$ref": "#/definitions/AbsolutePathBuf" } }, "networkAccess": { "type": "boolean" } } }
          ] },
          "Thread": { "type": "object", "required": ["id", "cwd", "ephemeral", "sessionId", "turns"], "properties": { "id": { "type": "string" }, "cwd": { "allOf": [{ "$ref": "#/definitions/AbsolutePathBuf" }] }, "ephemeral": { "type": "boolean" }, "sessionId": { "type": "string" }, "turns": { "type": "array" } } },
          "Turn": { "type": "object", "required": ["id", "items", "status"], "properties": { "id": { "type": "string" }, "items": { "type": "array" }, "status": { "$ref": "#/definitions/TurnStatus" } } },
          "SkillMetadata": { "type": "object", "required": ["name", "path", "enabled"], "properties": { "name": { "type": "string" }, "path": { "$ref": "#/definitions/AbsolutePathBuf" }, "enabled": { "type": "boolean" }, "scope": { "type": "string", "enum": ["user", "repo", "system", "admin"] }, "description": { "type": "string" } } },
          "SkillsListEntry": { "type": "object", "required": ["cwd", "errors", "skills"], "properties": { "cwd": { "type": "string" }, "errors": { "type": "array" }, "skills": { "type": "array", "items": { "$ref": "#/definitions/SkillMetadata" } } } },
          "Config": { "type": "object", "additionalProperties": true },
          "ConfigReadParams": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "ConfigReadParams", "type": "object", "properties": { "includeLayers": { "type": "boolean" }, "cwd": { "type": ["string", "null"] } } },
          "ConfigReadResponse": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "ConfigReadResponse", "type": "object", "required": ["config"], "properties": { "config": { "$ref": "#/definitions/Config" } } },
          "SkillsListParams": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "SkillsListParams", "type": "object", "properties": { "cwds": { "type": "array", "items": { "type": "string" } }, "forceReload": { "type": "boolean" } } },
          "SkillsListResponse": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "SkillsListResponse", "type": "object", "required": ["data"], "properties": { "data": { "type": "array", "items": { "$ref": "#/definitions/SkillsListEntry" } } } },
          "ThreadStartParams": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "ThreadStartParams", "type": "object", "properties": {
            "model": { "type": ["string", "null"] },
            "cwd": { "type": ["string", "null"] },
            "approvalPolicy": { "anyOf": [{ "$ref": "#/definitions/AskForApproval" }, { "type": "null" }] },
            "sandbox": { "anyOf": [{ "$ref": "#/definitions/SandboxMode" }, { "type": "null" }] },
            "ephemeral": { "type": ["boolean", "null"] } } },
          "ThreadStartResponse": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "ThreadStartResponse", "type": "object", "required": ["approvalPolicy", "approvalsReviewer", "cwd", "model", "modelProvider", "sandbox", "thread"], "properties": {
            "approvalPolicy": { "$ref": "#/definitions/AskForApproval" },
            "cwd": { "$ref": "#/definitions/AbsolutePathBuf" },
            "instructionSources": { "type": "array", "items": { "$ref": "#/definitions/LegacyAppPathString" } },
            "model": { "type": "string" },
            "sandbox": { "allOf": [{ "$ref": "#/definitions/SandboxPolicy" }] },
            "thread": { "$ref": "#/definitions/Thread" } } },
          "TurnStartParams": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "TurnStartParams", "type": "object", "required": ["input", "threadId"], "properties": {
            "threadId": { "type": "string" },
            "input": { "type": "array", "items": { "$ref": "#/definitions/UserInput" } },
            "cwd": { "type": ["string", "null"] },
            "model": { "type": ["string", "null"] },
            "effort": { "anyOf": [{ "$ref": "#/definitions/ReasoningEffort" }, { "type": "null" }] },
            "approvalPolicy": { "anyOf": [{ "$ref": "#/definitions/AskForApproval" }, { "type": "null" }] },
            "sandboxPolicy": { "anyOf": [{ "$ref": "#/definitions/SandboxPolicy" }, { "type": "null" }] } } },
          "TurnStartResponse": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "TurnStartResponse", "type": "object", "required": ["turn"], "properties": { "turn": { "$ref": "#/definitions/Turn" } } },
          "ThreadReadParams": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "ThreadReadParams", "type": "object", "required": ["threadId"], "properties": { "threadId": { "type": "string" }, "includeTurns": { "type": "boolean" } } },
          "ThreadReadResponse": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "ThreadReadResponse", "type": "object", "required": ["thread"], "properties": { "thread": { "$ref": "#/definitions/Thread" } } },
          "ModelReroutedNotification": { "$schema": "http://json-schema.org/draft-07/schema#", "title": "ModelReroutedNotification", "type": "object", "required": ["fromModel", "reason", "threadId", "toModel", "turnId"], "properties": {
            "fromModel": { "type": "string" },
            "reason": { "$ref": "#/definitions/ModelRerouteReason" },
            "threadId": { "type": "string" },
            "toModel": { "type": "string" },
            "turnId": { "type": "string" } } }
        }
        """)!.AsObject();

    /// <summary>Writes the schema files into <paramref name="directory"/>, shaped by the fixture markers in <paramref name="home"/>.</summary>
    public static void Write(string directory, Func<string, bool> marker)
    {
        if (Directory.Exists(directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
        }

        Directory.CreateDirectory(directory);
        var definitions = Definitions();
        if (marker("codex-schema-missing-ThreadStartParams")) definitions.Remove("ThreadStartParams");
        if (marker("codex-schema-missing-required"))
        {
            definitions.Remove("ThreadStartParams");
            definitions.Remove("TurnStartResponse");
        }

        if (marker("codex-schema-without-thread-read"))
        {
            definitions.Remove("ThreadReadParams");
            definitions.Remove("ThreadReadResponse");
        }

        var files = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (!marker("codex-schema-individual-v2"))
        {
            files["codex_app_server_protocol.v2.schemas.json"] = new JsonObject
            {
                ["$schema"] = Draft,
                ["title"] = "codex_app_server_protocol.v2.schemas",
                ["type"] = "object",
                ["definitions"] = definitions.DeepClone(),
            };
        }

        foreach (var name in LogicalNames)
        {
            if (definitions[name] is not JsonObject source) continue;
            var individual = new JsonObject { ["$schema"] = Draft };
            foreach (var property in new[] { "title", "type", "properties", "required" })
            {
                if (source[property] is { } value) individual[property] = value.DeepClone();
            }

            individual["definitions"] = definitions.DeepClone();
            files[Path.Combine("v2", name + ".json")] = individual;
        }

        foreach (var (name, content) in files)
        {
            var path = Path.Combine(directory, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content.ToJsonString(), Program.Utf8);
        }
    }
}
