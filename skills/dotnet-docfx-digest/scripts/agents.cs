#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

return AgentsScript.Run(args);

internal static class AgentsScript
{
    private const string ScriptId = "ensure-agents-docfx-digest";
    private const string AgentsFileName = "AGENTS.md";
    private const string StartMarker = "<!-- dotnet-docfx-digest:start -->";
    private const string EndMarker = "<!-- dotnet-docfx-digest:end -->";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    // Canonical managed block content. Stored with LF line endings; rendered with the
    // host file's detected line ending at write time. Begins with StartMarker and ends
    // with EndMarker so the prefix/suffix of the host file is preserved exactly.
    private const string ManagedBlock =
        """
        <!-- dotnet-docfx-digest:start -->
        ## DocFX Documentation Maintenance

        When changing public .NET APIs, keep the DocFX documentation current in the same change set.

        Documentation updates must cover public API only. Do not document private or internal types or members. Do not create namespace overview pages for namespaces that contain no public API.

        Public non-abstraction types — including enums, structs, records, plain classes, and static extension containers — are valid documentation targets. Generic public types and generic extension methods are valid documentation targets too. Do not exclude a type solely because it is generic or because reflection reports it as abstract and sealed (that is the IL pattern for a static class).

        For public non-abstraction types, include at least one realistic, copy/paste-ready usage example on the generated type page/overwrite section for that type UID. For example, a public `Class1` requires an example on the `Class1` API page, not only on the namespace page. Prefer deriving examples from existing unit, functional, or integration tests, but convert test code into real-life consumer-oriented usage.

        Missing type examples must be added through per-type DocFX overwrite files under `.docfx/api/types/{TypeUid}.md` in Codebelt repositories. Namespace overview text and `Extension Members` tables are not substitutes for type-page examples. When front matter maps the body to `example` (`example: *content`, `example: [*content]`, or `example:\n- *content`), DocFX renders the `Examples` section heading automatically — never add a manual `## Example`, `### Example`, or `### Examples` heading in the body; place the complementary explanatory prose directly before the C# fence instead.

        Public extension methods must have examples too. Listing an extension method in an `Extension Members` table is required, but it is not enough.

        All added or changed code samples must be deterministic and verified to compile. Do not add pseudo-code, ellipses, hidden test helpers, or examples that rely on unverified behavior.

        Compilation is necessary but not sufficient. Do not present runtime implementation names such as `services.GetType().Name` or `host.GetType().FullName` as the example outcome. Show application behavior, configured state, a resolved domain service, an HTTP response, or another result that explains why a caller uses the API. Application-entry-point examples must not declare an empty local `Program` type merely to compile; show a real entry point or clearly identify the referenced application project.

        Every namespace containing public API must have a DocFX namespace overview page named after the namespace, such as `X.Y.Z.md`, under `.docfx/api/namespaces/`, using DocFX overwrite front matter with the namespace `uid`.

        Namespace pages must identify key entry points from release notes, package documentation, public factories/builders, and strong functional tests, then help readers choose among adjacent workflows. When the package complements a well-known upstream API, compare concrete acquisition, customization, lifecycle, and sharing tradeoffs from current official guidance; do not claim drop-in replacement compatibility without evidence.

        Namespaces exposing public extension methods must document those extension members at namespace level. The namespace page must include an `Extension Members` table listing the extended type, the extension marker, and the public extension methods. Extension members are rendered under the heading `Extension Members`.

        Both namespace overwrite files and type overwrite files are required deliverables in the same run. Generating only namespace pages or only type pages is incomplete.

        `docfx.json` must keep namespace and type overwrite files in separate subdirectories. `build.overwrite` must include both `api/namespaces/**/*.md` (for namespace pages) and `api/types/**/*.md` (for type pages). `build.content` must exclude both `api/namespaces/**` and `api/types/**` to prevent overwrite Markdown from being treated as conceptual content. Do not use `api/**/*.md` under `build.overwrite` or `build.content`.

        Availability must be documented on namespace overview pages under `.docfx/api/namespaces/*` by referencing the appropriate `[!INCLUDE ...]` file when one exists, or by adding explicit availability text when no suitable include exists. Under `.docfx/api/`, `[!INCLUDE ...]` directives are only allowed in `.docfx/api/namespaces/*` — never on type pages (`.docfx/api/types/*`), never in other files under `.docfx/api/`, and never after examples. When performing DocFX API documentation maintenance or applying `dotnet-docfx-digest` / `csrun` run-action updates, limit DocFX Markdown edits to `.docfx/api/` and leave unrelated Markdown files outside `.docfx/api/` (such as `README.md`, `CHANGELOG.md`, guides, articles, or conceptual docs) untouched; this DocFX scope rule does not restrict normal repository documentation updates in other changes. Availability must reflect the actual target frameworks, conditional compilation, and project configuration.

        For conditionally compiled APIs, choose the executable test framework from the asset that contains the API. Inspect the preprocessor condition, project TFMs, package `lib/` assets, and resolved consumer asset before changing a sample. For APIs under `NETSTANDARD2_0` or `NETSTANDARD2_0_OR_GREATER`, when modern `lib/netX.0/` assets also exist, use `net48` (or another supported .NET Framework target from `net462` onward) so the consumer selects `lib/netstandard2.0/`. Never use `netstandard*` as an executable target, and never use a modern `netX.0` target when it selects an asset where the API is absent. For other TFM guards, select a runnable consumer TFM that resolves to the containing asset and confirm that selection from restore or build evidence.

        Preserve manual documentation edits. Prefer additive changes, but correct stale or contradictory information so documentation remains accurate.

        Preserve working Markdown links, `Related:` references, and historical URL citations during prose rewrites. Remove or replace a URL only after directly verifying that the current destination returns HTTP 404. Timeouts, 403s, rate limits, DNS failures, and other lookup problems are not removal evidence.

        New working-tree files must be documentation source. That is the managed `AGENTS.md` block, the active `docfx.json`, `skip-compile-allowlist.json` when a waiver is truly required, and namespace/type Markdown that maps to a real public namespace or type. When run actions (`csrun`) are requested, it also includes the files the generator maintains, without separate approval and before the first successful generation: `run-actions.settings.json` (when recipes are needed), `run-actions.manifest.json` and `BuildRunActions.ps1` beside `docfx.json`, the run-action links in the Markdown, `public/run-actions.js` and its import in the effective template's `public/main.js`, the matching edits to existing build scripts, and an ignore rule for the `run-actions/` folder beside `docfx.json`.

        Everything else is scratch and must be moved or deleted: assessment queues, project manifests, behavioral ledgers, review reports, captured output, verification logs, progress notes, one-off helper scripts, generated DocFX output, and the `native.ps1`/`docker.ps1` scripts in `run-actions/`, which are created at DocFX build time and never committed. Keep scratch files in temp or session storage. An allowed file can still have invalid content, so repair `RUN_ACTION_*` diagnostics separately. Cleanup is a repair task; continue independent review and verification while it is open. No family-skip manifest is ever written into the repository, because the validator detects generic-arity type families (such as `MutableTuple`1`..`MutableTuple`N`) from the public API.

        Skip markers are waivers, not fixes. A skip marker only suppresses compilation when it both existed before the current run and matches an entry in `.docfx/skip-compile-allowlist.json`. Each allowlist entry must include `diagnosticCode`, `filePath`, `uid` or `symbol`, `reason`, `approval`, and `lifetime` (`temporary` or `permanent`). Newly introduced or unallowlisted skip markers remain fail-level diagnostics and do not permit a completion claim.

        For repository-wide runs, do not emit a final report, audit result, completion summary, or handoff while `summary.canClaimCompletion` is false, `summary.remainingWorkItems` is greater than zero, `summary.remainingGates` is non-empty, `summary.fullVerificationRan` is false, fail-level diagnostics remain, `summary.newlyIntroducedSkipMarkers` is non-zero, or `summary.interimArtifacts` is non-zero. Successful scoped (`--uid`, `--project`, `--dry-run`) or framework-narrowed runs may emit a scoped completion report once they reach `scoped-passed`, `dry-run-passed`, or `framework-scoped-passed` with zero errors and zero outstanding obligations for the selected scope, keeping `summary.canClaimCompletion: false` and never claiming repository-wide completion. Large queues, many changed files, repetitive next steps, long runtimes, context pressure, session length, task size, or a "stable queue" are not valid stop reasons; the next action must be another remediation batch, a validator rerun, a validator/tooling fix, or a true blocker with exact evidence.

        Context pressure is not a completion condition. If the session feels constrained while work remains, continue with a smaller deterministic batch, regenerate deterministic queue state such as `--assessment-queue`, `--project-manifest`, or the active dry-run manifest/review pair, or report a true tooling failure with the exact command, exit code, and output. When naming a queue-state regeneration command, resolve it to a concrete temp/session path instead of leaving `<temp-path>` as a placeholder. Do not stop with phrases like "given context constraints", "best done in a follow-up", "remaining work requires authoring", "this is a massive task", or "I will provide a focused summary". A context-sized handoff while work remains is `FAIL_CONTEXT_HANDOFF_WITH_REMAINING_WORK`; the remediation is to continue with a smaller deterministic batch.

        During audit and repair, save each completed packet's evidence and follow the current response's `nextAction`. Use scoped checks until the queue offers `commands.finalGate`. Run the repository build, tests and active operation's final verification after all actionable repairs, reviews and applicable run-action checks. If verification uncovers new work or files change afterward, refresh the queue, finish reopened work and rerun final verification against the final files. Use repeatable `--uid <uid-or-uid#ordinal>` for specific types/members/examples, repeatable `--project <hint>` for projects, or no scope flags for repository-wide runs.

        ```bash
        dotnet build
        dotnet test
        # Ordinary non-repair validation only (never an alternative completion path for audit, repair, or repair-csrun):
        dotnet run --file <resolved-skill-dir>/scripts/docfx.cs -- --repo-root . --operation validate --build-api-model --validate-samples --verify-docfx-build --json
        # Audit, repair, and repair-csrun: repeat until the current queue offers commands.finalGate (the same command resumes an interrupted run):
        dotnet run --file <resolved-skill-dir>/scripts/docfx.cs -- --repo-root . --operation <audit|repair|repair-csrun> [<scope>] --next-packet
        # Then run the final gate with the exact same operation, scope, and ledger:
        dotnet run --file <resolved-skill-dir>/scripts/docfx.cs -- --repo-root . --operation <audit|repair|repair-csrun> [<scope>] --behavioral-ledger <temp-ledger> --build-api-model --validate-samples --verify-docfx-build --json
        ```

        Codebelt repositories are normally strong-name signed with a `.snk` file in the repository root on the main author's codespace. Preserve and copy that root `.snk` file when building a temporary copy. If the repository or temp copy has no root `.snk`, run build and test verification with `-p:SkipSignAssembly=true`, for example `dotnet build -p:SkipSignAssembly=true` and `dotnet test -p:SkipSignAssembly=true`.

        The final DocFX verification must run outside the working tree when possible. The `--verify-docfx-build` option copies the repository to a temp workspace, runs DocFX against the resolved `docfx.json` there, and removes the temp workspace afterward so generated API YAML, manifest files, and site output do not flood git status. Do not call repository-wide work complete until the final JSON reports `summary.fullVerificationRan: true`, `summary.canClaimCompletion: true`, `summary.remainingWorkItems: 0`, an empty `summary.remainingGates`, an empty `summary.remainingDiagnosticsByCode`, `summary.newlyIntroducedSkipMarkers: 0`, `summary.interimArtifacts: 0`, and zero outstanding behavioral obligations when `summary.behaviorReviewRequired` is true. A scoped (`--uid`, `--project`, `--dry-run`) or framework-narrowed run closes at `scoped-passed`, `dry-run-passed`, or `framework-scoped-passed` with zero errors and zero outstanding obligations for the selected scope; `summary.canClaimCompletion` stays `false` and never implies repository-wide completion.

        If a command cannot be run, report the exact limitation or failure instead of claiming the documentation was verified.
        <!-- dotnet-docfx-digest:end -->
        """;

    public static int Run(string[] args)
    {
        var options = new Options();
        try
        {
            if (!TryParse(args, options, out var parseError, out var wantHelp))
            {
                if (wantHelp)
                {
                    PrintUsage(Console.Out);
                    return 0;
                }

                return Fail(options.Json, ExitCode.InvalidArguments, "failed", parseError, options);
            }

            if (options.Help)
            {
                PrintUsage(Console.Out);
                return 0;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{ScriptId}: argument parsing failed: {ex.Message}");
            return (int)ExitCode.InvalidArguments;
        }

        string repoRoot;
        try
        {
            repoRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(options.RepoRoot) ? "." : options.RepoRoot);
        }
        catch (Exception ex)
        {
            return Fail(options.Json, ExitCode.RepoRootMissing, "failed", $"Invalid repository root: {ex.Message}", options);
        }

        options.ResolvedRepoRoot = repoRoot;

        if (!Directory.Exists(repoRoot))
        {
            return Fail(options.Json, ExitCode.RepoRootMissing, "failed", $"Repository root does not exist: {repoRoot}", options);
        }

        var agentsPath = Path.Combine(repoRoot, AgentsFileName);
        options.AgentsPath = agentsPath;

        string? existing = null;
        if (File.Exists(agentsPath))
        {
            try
            {
                existing = File.ReadAllText(agentsPath);
            }
            catch (Exception ex)
            {
                return Fail(options.Json, ExitCode.WriteFailed, "failed", $"Unable to read {AgentsFileName}: {ex.Message}", options);
            }
        }

        var eol = DetectLineEnding(existing);
        var renderedBlock = RenderBlock(eol);

        // Locate markers and reject a corrupt (single-marker or out-of-order) block.
        int startIdx = existing?.IndexOf(StartMarker, StringComparison.Ordinal) ?? -1;
        int endIdx = existing?.IndexOf(EndMarker, StringComparison.Ordinal) ?? -1;

        bool hasStart = startIdx >= 0;
        bool hasEnd = endIdx >= 0;

        if (hasStart ^ hasEnd)
        {
            return Fail(options.Json, ExitCode.CorruptBlock, "failed",
                $"{AgentsFileName} contains a corrupt managed block: only one of the start/end markers was found.", options);
        }

        if (hasStart && hasEnd && startIdx > endIdx)
        {
            return Fail(options.Json, ExitCode.CorruptBlock, "failed",
                $"{AgentsFileName} contains a corrupt managed block: the end marker appears before the start marker.", options);
        }

        string newContent;
        bool fileMissing = existing is null;
        if (hasStart && hasEnd)
        {
            var prefix = existing!.Substring(0, startIdx);
            var suffix = existing.Substring(endIdx + EndMarker.Length);
            newContent = prefix + renderedBlock + suffix;
        }
        else if (fileMissing)
        {
            newContent = renderedBlock + eol;
        }
        else
        {
            var baseText = existing!;
            if (baseText.Length == 0)
            {
                newContent = renderedBlock + eol;
            }
            else
            {
                if (!baseText.EndsWith("\n", StringComparison.Ordinal))
                {
                    baseText += eol;
                }

                baseText += eol;
                newContent = baseText + renderedBlock + eol;
            }
        }

        bool changed = fileMissing || !string.Equals(existing, newContent, StringComparison.Ordinal);

        // CHECK: read-only CI enforcement.
        if (options.Mode == RunMode.Check)
        {
            if (!changed)
            {
                return Done(options, ExitCode.Success, "unchanged", false,
                    $"{AgentsFileName} already contains an up-to-date managed block.");
            }

            var status = fileMissing ? "would-create" : "would-update";
            var msg = fileMissing
                ? $"{AgentsFileName} is missing and would be created."
                : $"{AgentsFileName} managed block is stale and would be updated.";
            return Done(options, ExitCode.ValidationFailed, status, true, msg);
        }

        // DRY-RUN: report intended action without writing.
        if (options.Mode == RunMode.DryRun)
        {
            if (!changed)
            {
                return Done(options, ExitCode.Success, "unchanged", false,
                    $"{AgentsFileName} already contains an up-to-date managed block.");
            }

            var status = fileMissing ? "would-create" : "would-update";
            var msg = fileMissing
                ? $"{AgentsFileName} would be created with the managed block."
                : $"{AgentsFileName} managed block would be updated.";
            return Done(options, ExitCode.Success, status, true, msg);
        }

        // WRITE: persist changes.
        if (!changed)
        {
            return Done(options, ExitCode.Success, "unchanged", false,
                $"{AgentsFileName} already contains an up-to-date managed block.");
        }

        try
        {
            File.WriteAllText(agentsPath, newContent, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return Fail(options.Json, ExitCode.WriteFailed, "failed", $"Failed to write {AgentsFileName}: {ex.Message}", options);
        }

        var writeStatus = fileMissing ? "created" : "updated";
        var writeMsg = fileMissing
            ? $"Created {AgentsFileName} with the managed DocFX documentation maintenance block."
            : $"Updated the managed DocFX documentation maintenance block in {AgentsFileName}.";
        return Done(options, ExitCode.Success, writeStatus, true, writeMsg);
    }

    private static string RenderBlock(string eol)
    {
        // ManagedBlock is normalized to LF; render with the host file's line ending.
        var normalized = ManagedBlock.Replace("\r\n", "\n").Replace("\r", "\n");
        return eol == "\n" ? normalized : normalized.Replace("\n", eol);
    }

    private static string DetectLineEnding(string? content)
    {
        if (!string.IsNullOrEmpty(content) && content.Contains("\r\n", StringComparison.Ordinal))
        {
            return "\r\n";
        }

        return "\n";
    }

    private static bool TryParse(string[] args, Options options, out string error, out bool wantHelp)
    {
        error = string.Empty;
        wantHelp = false;
        bool sawCheck = false, sawWrite = false, sawDryRun = false;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help":
                case "-h":
                    options.Help = true;
                    wantHelp = true;
                    return true;
                case "--repo-root":
                    if (i + 1 >= args.Length)
                    {
                        error = "--repo-root requires a path argument.";
                        return false;
                    }

                    options.RepoRoot = args[++i];
                    break;
                case "--check":
                    sawCheck = true;
                    break;
                case "--write":
                    sawWrite = true;
                    break;
                case "--dry-run":
                    sawDryRun = true;
                    break;
                case "--json":
                    options.Json = true;
                    break;
                default:
                    if (arg.StartsWith("--repo-root=", StringComparison.Ordinal))
                    {
                        options.RepoRoot = arg["--repo-root=".Length..];
                        break;
                    }

                    error = $"Unknown argument: {arg}";
                    return false;
            }
        }

        // Precedence: --check wins over --dry-run wins over --write; default is write.
        if (sawCheck)
        {
            options.Mode = RunMode.Check;
        }
        else if (sawDryRun)
        {
            options.Mode = RunMode.DryRun;
        }
        else
        {
            options.Mode = RunMode.Write;
        }

        _ = sawWrite;
        return true;
    }

    private static int Fail(bool json, ExitCode code, string status, string message, Options options)
    {
        if (json)
        {
            EmitJson(options, status, message, changed: false);
        }
        else
        {
            Console.Error.WriteLine($"{ScriptId}: {message}");
        }

        return (int)code;
    }

    private static int Done(Options options, ExitCode code, string status, bool changed, string message)
    {
        if (options.Json)
        {
            EmitJson(options, status, message, changed);
        }
        else
        {
            Console.WriteLine($"{ScriptId}: {status}: {message}");
        }

        return (int)code;
    }

    private static void EmitJson(Options options, string status, string message, bool changed)
    {
        var payload = new JsonSummary
        {
            Script = ScriptId,
            RepoRoot = options.ResolvedRepoRoot ?? options.RepoRoot ?? string.Empty,
            AgentsPath = options.AgentsPath ?? string.Empty,
            Mode = options.Mode switch
            {
                RunMode.Check => "check",
                RunMode.DryRun => "dry-run",
                _ => "write"
            },
            Status = status,
            Changed = changed,
            Message = message
        };

        Console.WriteLine(JsonSerializer.Serialize(payload, JsonContext.Default.JsonSummary));
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine(
            $"""
            {ScriptId} - ensure the repository AGENTS.md contains the dotnet-docfx-digest managed block.

            Usage:
              dotnet run --file agents.cs -- [options]

            Options:
              --repo-root <path>   Repository root. Default: current directory.
              --check              Do not write. Exit non-zero if AGENTS.md is missing or stale.
              --write              Write changes. Default mode when neither --check nor --dry-run is supplied.
              --dry-run            Show what would change without writing.
              --json               Emit a machine-readable JSON summary.
              --help               Print this usage.

            Exit codes:
              0  Success; file already compliant or successfully updated.
              1  Validation failed in --check mode.
              2  Invalid arguments.
              3  Repository root does not exist.
              4  AGENTS.md contains a corrupt managed block.
              5  Write failed.
            """);
    }

    private enum RunMode
    {
        Write,
        Check,
        DryRun
    }

    private enum ExitCode
    {
        Success = 0,
        ValidationFailed = 1,
        InvalidArguments = 2,
        RepoRootMissing = 3,
        CorruptBlock = 4,
        WriteFailed = 5
    }

    private sealed class Options
    {
        public string? RepoRoot { get; set; }
        public string? ResolvedRepoRoot { get; set; }
        public string? AgentsPath { get; set; }
        public bool Json { get; set; }
        public bool Help { get; set; }
        public RunMode Mode { get; set; } = RunMode.Write;
    }
}

internal sealed class JsonSummary
{
    [JsonPropertyName("script")] public string Script { get; set; } = string.Empty;
    [JsonPropertyName("repoRoot")] public string RepoRoot { get; set; } = string.Empty;
    [JsonPropertyName("agentsPath")] public string AgentsPath { get; set; } = string.Empty;
    [JsonPropertyName("mode")] public string Mode { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
    [JsonPropertyName("changed")] public bool Changed { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

[JsonSerializable(typeof(JsonSummary))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class JsonContext : JsonSerializerContext
{
}
