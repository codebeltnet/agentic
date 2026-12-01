# dotnet-docfx-digest script reference

Two deterministic .NET 10 file-based apps back the skill so repository guidance and documentation rules are enforced by code instead of AI memory. Each script is a single `.cs` file with no `.csproj` and runs directly:

```bash
dotnet run --file <script>.cs -- <arguments>
dotnet build <script>.cs
```

Both scripts declare `#:property TargetFramework=net10.0` and `#:property PublishAot=false`, return deterministic exit codes, and emit machine-readable JSON with `--json`.

When invoking the scripts from an installed skill, resolve the script path from the loaded `dotnet-docfx-digest` skill directory and pass the target repository separately with `--repo-root "<repo-root>"`. Do not assume the target repository contains `skills/dotnet-docfx-digest/scripts/*.cs`. If the loaded skill directory cannot be resolved, a repo-managed source checkout may use the repo-relative `skills/dotnet-docfx-digest/scripts/*.cs` path after confirming it exists.

## agents.cs

Ensures the repository root `AGENTS.md` contains a marker-bounded DocFX documentation-maintenance block. It is idempotent, so repeated runs never duplicate the block. Content outside the markers is preserved, the host file's line endings are respected, and new files are written as UTF-8 without a BOM.

```bash
dotnet run --file "agents.cs" -- --repo-root "."            # write (default)
dotnet run --file "agents.cs" -- --repo-root "." --check    # CI enforcement
dotnet run --file agents.cs -- --repo-root . --dry-run  # preview
dotnet run --file agents.cs -- --repo-root . --json     # machine-readable
```

Markers:

```markdown
<!-- dotnet-docfx-digest:start -->
<!-- dotnet-docfx-digest:end -->
```

If both markers exist, only the content between them, inclusive, is replaced. If neither exists, the block is appended. If exactly one marker exists, the file is treated as corrupt and the script exits non-zero.

Exit codes:

| Code | Meaning |
|-----:|---------|
| 0 | Success; file already compliant or successfully updated |
| 1 | Validation failed in `--check` mode |
| 2 | Invalid arguments |
| 3 | Repository root does not exist |
| 4 | `AGENTS.md` contains a corrupt managed block |
| 5 | Write failed |

## docfx.cs

Validates the deterministic documentation requirements against the repository. By default it runs a **fast, no-build path**: it validates Markdown, prose, DocFX API-overwrite layout, encoding, namespace overview pages, extension-member tables, availability, and required per-type/extension-method examples **without compiling the product**. The default path never invokes `dotnet`, `msbuild`, `docfx`, or `gh`. A process guard enforces this: any attempt to launch one of those tools outside an explicitly enabled mode throws immediately, and every run ends with a `[processes] dotnet=… msbuild=… docfx=… gh=…` summary (mirrored in JSON under `summary.processes`) plus per-phase timings under `summary.phases`.

The public API model the fast path validates against is discovered without building, in this preference order: (1) existing DocFX ManagedReference YAML under the configured `metadata.dest` (typically `.docfx/api/**/*.yml`); (2) a conservative source scan of the `.cs` files in the projects referenced by `docfx.json` when no YAML metadata exists. The source scanner discovers public namespaces, public non-abstraction types that require examples (including public static classes, not just extension containers), classic `this`-parameter extension methods, and static extension containers; it intentionally errs toward under-reporting and emits an `API_MODEL_SOURCE_SCANNER_LIMITED` warning noting that `--build-api-model` provides reflection-backed precision. The fast path never deletes existing YAML metadata.

Compilation and network access are strictly opt-in, and each option enables exactly one class of external process:

- `--validate-samples` compiles the generated C# documentation samples (`dotnet`). Unbound fences get isolated projects referencing only the documented owner, any explicitly imported documented/companion repository namespaces, and their transitive references. Explicitly project-bound fences/excerpts match maintained source, require evaluated Compile membership, and build their real projects in a temp repository copy. The existing temporary `.slnx` graph build and `--sample-parallelism` remain responsible for bounded compilation; related fences do not become one invented source file. See [example architecture](example-architecture.md) for the binding syntax and compilation/runtime limits.
- `--build-api-model` (alias `--strict-api-discovery`) performs reflection-backed API discovery from compiled assemblies (`dotnet`). It builds only the documented project graph through a single temporary `.slnx` graph build rather than N per-project builds, then loads metadata through `System.Reflection.MetadataLoadContext`. Use it when conservative no-build discovery is not enough.
- `--verify-docfx-build` runs DocFX against a temp copy of the repository (`docfx`).
- `--search-examples` runs GitHub code search per documented package (`gh`).

Final verification is machine-adaptive. `--execution-profile auto` is the default. It selects `high-capacity` when `Environment.ProcessorCount` reports more than 8 processors available to the process and `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes` reports more than 32 GiB. In that profile, DocFX verification starts in its isolated temp copy while the primary lane builds the documented project graph, discovers API, and compiles samples; the sample phase still follows API discovery because project-scoped sample references depend on the discovered namespace-to-project map. Build and sample MSBuild parallelism default to half the available processors, capped at 16. Other machines use `conservative`, which keeps final phases sequential and defaults to at most 2 workers. Force a profile with `--execution-profile` or `DOCFX_DIGEST_EXECUTION_PROFILE`; override workers with `--build-parallelism`, `DOCFX_DIGEST_BUILD_PARALLELISM`, `--sample-parallelism`, or `DOCFX_DIGEST_SAMPLE_PARALLELISM`.

External child processes have a 30-minute default timeout. Override it with `--process-timeout-minutes` or `DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES` (1-180). The calling agent/tool must use `outer command timeout >= process timeout + 5 minutes`; otherwise the caller can terminate the validator before it kills the child process and emits `DOCFX_BUILD_FAILED` or another deterministic diagnostic. With the default child timeout, use an outer timeout of at least 35 minutes.

API builds, sample graph builds, and DocFX verification emit append-only progress events to `stderr`. The validator writes `[ ]` when a child starts, another `[ ]` heartbeat every 10 seconds, and `[✓]` or `[x]` when it completes. Each heartbeat includes the phase, project/sample workload, runner count, child PID, elapsed time, time since the child last wrote output, and the latest non-empty output line when available. This makes a quiet restore/build distinguishable from a stale process without corrupting `--json`, which remains exclusively on `stdout`. Redirected logs use plain markers; interactive terminals color the completion marker when ANSI color is available. In `high-capacity`, heartbeat lines from concurrent phases may be interleaved; parse stdout JSON and final phase markers as authoritative rather than inferring order from the visual log. Use `--quiet` or `--no-heartbeat` when a host such as PowerShell promotes heartbeat `stderr` noise into distracting terminal records; quiet mode suppresses start/heartbeat chatter and project packet progress lines while preserving final `[✓]`/`[x]` child-process markers.

For Codebelt strong-name signed repositories, build and sample paths use the root `.snk` when present and automatically pass `-p:SkipSignAssembly=true` when no root `.snk` exists, so missing local signing keys do not masquerade as documentation failures.

```bash
dotnet run --file docfx.cs -- --repo-root .                                  # fast, no-build (default)
dotnet run --file docfx.cs -- --repo-root . --json
dotnet run --file docfx.cs -- --repo-root . --json --quiet
dotnet run --file docfx.cs -- --repo-root . --validate-samples              # compile C# samples (dotnet)
dotnet run --file docfx.cs -- --repo-root . --build-api-model               # reflection-backed API discovery (dotnet)
dotnet run --file docfx.cs -- --repo-root . --changed-only
dotnet run --file docfx.cs -- --repo-root . --verify-docfx-build            # DocFX build verification (docfx)
dotnet run --file docfx.cs -- --repo-root . --json --assessment-queue <temp-path>
dotnet run --file docfx.cs -- --repo-root . --json --assessment-queue <temp-path> --search-examples
dotnet run --file docfx.cs -- --repo-root . --validate-samples --sample-reference-mode package
dotnet run --file docfx.cs -- --repo-root . --build-api-model --configuration Debug --framework net10.0
```

Resolve `<temp-path>` outside the repository working tree (for example, `$env:TEMP\docfx-assessment-queue.md` on Windows or `/tmp/docfx-assessment-queue.md` on Unix).

Arguments: `--repo-root`, `--docfx`, `--configuration` (default `Release`, only used by build/sample paths), `--framework`, `--validate-samples` / `--no-validate-samples` (default off — opt-in), `--sample-reference-mode <project|package>` (default `project`), `--sample-parallelism <n>` (1-16, adaptive default; env `DOCFX_DIGEST_SAMPLE_PARALLELISM`; passed as the maximum node count for the batched sample graph build), `--build-parallelism <n>` (1-16, adaptive default; env `DOCFX_DIGEST_BUILD_PARALLELISM`), `--execution-profile <auto|conservative|high-capacity>` (env `DOCFX_DIGEST_EXECUTION_PROFILE`), `--process-timeout-minutes <n>` (1-180, default 30; env `DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES`), `--build-api-model` / `--strict-api-discovery` (default off — opt-in), `--changed-only`, `--verify-docfx-build`, `--assessment-queue <path>`, `--search-examples`, `--clean-generated-metadata` / `--no-clean-generated-metadata` (default off — opt-in), `--json`, `--help`. When `--framework` is omitted and `docfx.json` declares a single `metadata.properties.TargetFramework`, that framework is used as the validation target. For conditional APIs, override it with the runnable consumer TFM that selects the asset containing the API. In particular, use `--framework net48` for `NETSTANDARD2_0` / `NETSTANDARD2_0_OR_GREATER` APIs when a package's modern assets omit them; never use `netstandard*` as an executable test target. Add `--sample-reference-mode package` when package asset selection itself must be verified.

Project-scoped and UID-scoped authoring arguments: `--uid <uid-or-uid#ordinal>` (repeatable; restricts assessment queues, behavioral ledger initialization/reconciliation, sample compilation, `--run-action-inventory`, and completion reporting to the exact selected DocFX UID(s) or individual `uid#ordinal` fence identities; explicitly selected unchanged examples stay in scope even with `--changed-only`; rejects unknown selectors with `UID_SELECTOR_NOT_FOUND` and ambiguous selectors with `UID_SELECTOR_AMBIGUOUS` rather than expanding repository-wide; preserves shared API discovery, dependency builds, and DocFX cross-reference validation while distinguishing them in `scope.sharedValidation`; reports `selectedUids` in both `summary` and `scope` and keeps `summary.canClaimCompletion` false), `--project <hint>` (repeatable; resolves against project path, file name, assembly name, or package id and must match exactly one project; non-dry-run scoped verification/repair never skips a selected project after documentation edits), `--dry-run` (voluntary representative working-tree run; use only when explicitly requested; skips dirty candidates via `PROJECT_DIRTY_SKIPPED` or `DRY_RUN_GROUP_UNSELECTED`), `--seed <integer>` (reproducible dry-run selection; reported when generated), `--project-manifest <path>` (write a deterministic BOM-less packet manifest, initial dirty baseline, and sibling review template), `--resume-project-manifest <path>` (resume exactly those selected packets after authoring), `--review-report <path>` (required on resume; validates page-specific evidence, purpose/outcome, observable result, and pattern comparison), and `--write-overwrite <path>` (safe structured overwrite-writer command). Repository size and diagnostic volume never alter scope. Only explicit `--dry-run` selects a representative subset.

Operation-aware behavioral review arguments: `--operation <validate|audit|repair|repair-csrun>` (default `validate` preserves ordinary deterministic semantics and must never be used as an alternative completion path for `audit`, `repair`, or `repair-csrun`; `audit`, `repair`, and `repair-csrun` activate behavioral review accounting), `--init-behavioral-ledger <path>` (materializes or refreshes a schema-version-1 JSON ledger in temporary/session storage from the authoritative in-scope example inventory with `scopeKind`, `selectedUids`, `sourceSha256`, `claimSha256`, `dependencySha256`, `recipeSha256`, `executionTopology`, `applicableTransports`, `changedPriority`, and—when deterministic source discovery finds related public consumer APIs—`consumerApiCandidates` and `consumerApiCandidatesSha256`, preserving still-current entries), and `--behavioral-ledger <path>` (reconciles the ledger independently against the current in-scope inventory using consistent scope identities, requiring candidate suitability assessment via an adopted consumer API invocation or substantive rationale in `authoritativeEvidence`/`findings` whenever `consumerApiCandidates` exist, without deterministically deciding semantic suitability). When behavioral review is active, `summary` reports `operation`, `selectedUids` (when UID-scoped), `behaviorReviewRequired`, `deterministicGatesPassed`, `examplesInScope`, `examplesReviewed`, `examplesBehaviorVerified`, `examplesSourceReviewedOnly`, `examplesUnreviewed`, `behavioralFindingsRemaining`, `behavioralEvidenceMissing`, and `behavioralEvidenceStale`, and blocks `summary.canClaimCompletion` via `BEHAVIORAL_LEDGER_MISSING`, `BEHAVIORAL_LEDGER_INVALID`, `BEHAVIORAL_LEDGER_SCOPE_MISMATCH`, `BEHAVIORAL_LEDGER_DUPLICATE`, `BEHAVIORAL_LEDGER_ORPHANED`, `BEHAVIORAL_REVIEW_INCOMPLETE`, `BEHAVIORAL_EVIDENCE_MISSING`, `BEHAVIORAL_EVIDENCE_STALE`, `BEHAVIORAL_TRANSPORT_ONLY_REJECTED`, `BEHAVIORAL_EXECUTION_REQUIRED`, `BEHAVIORAL_FINDING_UNRESOLVED`, `BEHAVIORAL_EVIDENCE_UNAVAILABLE`, and `BEHAVIORAL_TRANSPORT_UNVERIFIED` until every applicable obligation is satisfied.

Deterministic consumer API discovery and indirect target usage: for in-scope public non-static, non-enum types, `docfx.cs` resolves the documented type in authoritative C# source, inspects owning, dependency, and reverse-dependent library projects (including companion packages outside DocFX metadata inputs without expanding repair scope) using Roslyn symbol identity, and exposes compact `consumerApiCandidates` (method identity, owning package, source location, relationship scope/kind, indirect-usage eligibility, and concrete evidence) in JSON output, behavioral ledgers, and assessment queues. `EXAMPLE_TARGET_NOT_USED` recognizes reachable, non-unused invocations of verified direct consumer APIs whose implementation constructs, registers, configures, returns, or delegates to the documented type—without requiring artificial lexical type references and without weakening rejection of arbitrary method names, unrelated same-name methods, related-only helpers, metadata-only lookups, unused calls, or prose/comment mentions.

Multi-TFM discovery reporting: unrestricted `--build-api-model` discovers every evaluated target framework of each documented project (from `obj/project.assets.json`, build outputs, `.csproj`, and `Directory.Build.props`) and isolates `MetadataLoadContext` per target framework with matching runtime and reference packs (`Microsoft.AspNetCore.App.Ref`, `Microsoft.NETCore.App.Ref`, `NETStandard.Library.Ref`, etc.) before consolidating the public API model. `summary` reports `frameworkScope` (`all-target-frameworks`, `explicit-framework`, or `docfx-default-framework`), `requestedFramework`, `discoveredFrameworks`, and `omittedFrameworks`; an explicit `--framework` that omits other evaluated target frameworks adds `unrestricted-multi-tfm` to `remainingGates`, reports `framework-scoped-passed`/`framework-scoped-failed`, and keeps `summary.canClaimCompletion` false.

```bash
dotnet run --file docfx.cs -- --repo-root . --dry-run --build-api-model --project-manifest <temp-manifest>
                                                                            # select one clean project per dest group
dotnet run --file docfx.cs -- --repo-root . --dry-run --seed 1234 --build-api-model --project-manifest <temp-manifest>
                                                                            # reproduce and persist selection
dotnet run --file docfx.cs -- --repo-root . --project Cuemon.Core            # scoped run (no random selection)
dotnet run --file docfx.cs -- --repo-root . --dry-run --project Cuemon.Core --project src/Cuemon.Net/Cuemon.Net.csproj --build-api-model --project-manifest <temp-manifest>
dotnet run --file docfx.cs -- --repo-root . --resume-project-manifest <temp-manifest> --review-report <temp-review> --build-api-model --validate-samples --verify-docfx-build --json
dotnet run --file docfx.cs -- --repo-root . --build-api-model --project-manifest <temp-manifest>
dotnet run --file docfx.cs -- --repo-root . --write-overwrite <temp-request>
```

The scanner correctly handles block namespaces whose opening brace is on the next line; when it cannot pair a declaration with its brace it warns `API_MODEL_SOURCE_SCANNER_INCOMPLETE`. Project discovery groups projects by their DocFX metadata destination (`metadata[].dest`, default `api`): a group is a sampling unit, and distinct destinations are never collapsed into one ownership-free list. A run is `full`, `scoped` (explicit `--project` hints), or `dry-run` (seeded one-per-group selection). When the API model is `source-scan` and authoring scope is requested, `summary.scopeState` is `provisional` and `BUILD_BACKED_SCOPE_REQUIRED` fires; DocFX YAML or `--build-api-model` make scope `authoritative`. A `dry-run`/`scoped` run never sets `summary.canClaimCompletion`; `*-passed` requires zero diagnostics and all three final gates (`--build-api-model`, `--validate-samples`, `--verify-docfx-build`), otherwise it is `*-failed`. Dirty related paths (staged, unstaged, renamed, deleted, untracked) mark a packet dirty so initial dry-run selection skips it (`DRY_RUN_GROUP_UNSELECTED` when a group has no clean candidate). A resumed manifest reuses only the initial dirty baseline, allowing newly authored files to be verified while continuing to protect pre-existing work; invalid manifests fail closed.

The JSON `scope` object contains `mode`, `scopeKind` (`repository`, `project`, `uid`, or `dry-run`), `seed`, `scopeState`, `selectedUids`, `selectedExamples`, `sharedValidation` (`apiDiscovery`, `dependencyBuild`, `docfxCrossReferenceValidation`, `sampleCompilation`, `behavioralReview`), `metadataGroups` (with the `selectedProject` per group), `selectedProjects`, `skippedProjects`, `packets` (project identity, metadata groups, owned/shared namespaces, target counts, overwrite paths, review paths, dirty related paths, per-packet diagnostic counts), `dirty`, `skippedFamilies`, `reproduceCommand`, and, after manifest creation, `resumeCommand`. The top-level report includes `reviewReportPath` and `assessmentQueuePath`. `--project-manifest` writes the packet evidence and initial git baseline as schema version 2 plus a sibling schema-version-1 review template. The resumed run requires every changed selected page to have non-placeholder `evidence`, `purpose`, `observableOutcome`, and `patternComparison` fields before `dry-run-passed` or `scoped-passed` is possible.

`--write-overwrite <path>` reads a JSON request (`file`, `uid`, `mapping` of `example`/`summary`/`remarks`, optional `prose`, optional `fence`), validates the YAML and balanced fences, refuses duplicate UIDs (`OVERWRITE_UID_DUPLICATE`), unbalanced fences (`OVERWRITE_FENCE_UNBALANCED`), and replacing a pre-existing dirty file (`OVERWRITE_DIRTY_REFUSED`), preserves the target's existing BOM and line endings, and prints a change preview. It only writes structured content the agent already authored; it never generates prose, selects members, or synthesizes examples.

`--changed-only` scopes namespace-page, required-example, and sample validation to the changed documentation or source inputs that affect those checks. It still does not build by default: Markdown/overwrite-only changes are validated against the no-build API model, and it uses `git` (read-only) to discover changes. It includes both tracked changes from `git diff` and untracked documentation files from `git ls-files --others --exclude-standard`, so brand-new overwrite Markdown still has its C# samples compiled (under `--validate-samples`) before the file is staged. New or changed public APIs must still surface `EXAMPLE_MISSING` diagnostics when their supporting overwrite examples are absent.

`--assessment-queue <path>` writes a deterministic Markdown assessment work queue derived from the same diagnostics emitted in JSON/console output. Use it for repo-wide audits or noisy validation runs before editing documentation. The queue groups repository guidance failures, interim scratch cleanup, encoding repairs, symbol-ownership repairs, namespace and extension-table repairs, a required-example inventory with GitHub search commands, sample compilation repairs, other errors, and warnings, then adds completion gates that preserve authored Markdown, require generated-artifact cleanup paths to be listed before deletion, forbid broad restore/checkout recovery, require related namespace pages to be repaired together, and require `git diff` review before final verification. The required-example inventory includes missing examples and semantic failures such as duplicate UID mappings, placeholders, `default!`/`null!` holders, no-observable-outcome and mass-forwarding scaffolds, repeated code templates across unrelated targets, reflection-only scaffolds, target types that are never used, and extension methods that are never invoked. For public non-abstraction types, it names the expected type-targeting overwrite path such as `.docfx/api/types/X.Y.Z.Class1.md`; namespace overview examples and `Extension Members` tables do not complete those items. For extension methods, the queue points agents toward the declaring extension class or namespace page rather than odd URL-encoded method-UID filenames, and config/layout diagnostics require both `api/namespaces/**/*.md` and `api/types/**/*.md` under `build.overwrite` while moving legacy `.docfx/api/*.md` authored overwrite files into the appropriate subdirectory. Write the queue to a temp path unless the user explicitly wants a checked-in artifact, and keep captured validator JSON/stdout/stderr, progress notes, and helper scripts there too. The validator reports `INTERIM_ARTIFACT_IN_WORKTREE` when a new repo-root or DocFX-workspace file is not a known `dotnet-docfx-digest` deliverable: only the managed `AGENTS.md` block, the active `docfx.json`, and DocFX-authored namespace/type Markdown with real public-API equivalence are legitimate new working-tree outputs. The queue always includes a "GitHub Example Sources" section with `gh search code` commands and GitHub search URLs for each documented package, even when no `EXAMPLE_MISSING` diagnostics are present.

`--search-examples` runs `gh search code` for each discovered package ID and embeds the top matching file paths in the assessment work queue under "GitHub Search Results". Requires the `gh` CLI to be authenticated. Combine with `--assessment-queue` so results are written to a file the agent can read. If `gh` is unavailable or returns no results, the queue still includes the pre-computed search URLs and CLI commands.

`--verify-docfx-build` copies the repository to a temp workspace, resolves the DocFX CLI from `PATH`, runs it against the resolved `docfx.json` there, and removes the temp workspace afterward. Use it instead of running `docfx .docfx/docfx.json` directly from the working tree so generated API YAML, manifest files, and site output such as a configured `build.dest` folder do not flood git status. The temp copy preserves a root `.snk` when the source checkout has one; otherwise the DocFX process receives `SkipSignAssembly=true` in its environment so Codebelt signed projects can still build in keyless workspaces.

`--clean-generated-metadata` is opt-in and disabled by default, so the fast path never deletes existing DocFX YAML metadata it may have read for API discovery. When enabled, cleanup runs only after the API model has been built and all validation has completed, so it never removes metadata the current run depended on and never deletes-then-rebuilds. It derives `metadata[].dest` and `build.dest` from `docfx.json`, removes generated `*.yml`, `.manifest`, and `*.manifest` files under metadata destinations, and removes the configured build output directory only when it is safely inside the repository and does not contain authored Markdown, source, project, solution, or DocFX configuration files. Authored `.md` overwrite files, namespace pages, and type pages are documentation output, not cleanup targets.

Process execution drains stdout and stderr concurrently so verbose `dotnet build` or DocFX runs cannot deadlock on a full pipe while the validator waits for exit.

Exit codes:

| Code | Meaning |
|-----:|---------|
| 0 | Validation passed |
| 1 | Validation failed |
| 2 | Invalid arguments |
| 3 | Repository root does not exist |
| 4 | DocFX configuration file not found |
| 5 | Build failed (only reachable with `--build-api-model`) |
| 6 | Public API discovery failed (only reachable with `--build-api-model`) |
| 7 | Sample compilation failed (only reachable with `--validate-samples`) |
| 8 | Unexpected internal error |

Every run records a process tally, per-phase timings, and execution settings. Non-JSON output prints a `[processes] dotnet=… msbuild=… docfx=… gh=…` line and `[phase] <name>: <seconds>s` lines; JSON output exposes the same data under `summary.processes`, `summary.phases`, and `summary.execution`. Long-running child progress is intentionally written to `stderr`, not embedded in the JSON report. The execution object reports profile, logical processors, available memory bytes, build/sample parallelism, process timeout, and whether DocFX verification used the concurrent lane. `summary.validationMode` is `fast-markdown` or `build-backed-api-model`, and `summary.apiModelSource` is `docfx-yaml`, `source-scan`, or `build-backed`. For a default fast run on any repository, the process counts for `dotnet`, `msbuild`, `docfx`, and `gh` are all `0`.

The top-level `summary` contains the [completion fields](../SKILL.md#work-to-completion). A clean fast run reports `verification-required`. Inspect `summary.warningDiagnosticsByCode` and `summary.preExistingApprovedSkipMarkers` separately.

Error codes emitted in JSON include `AGENTS_BLOCK_MISSING`, `DOCFX_CONFIG_MISSING`, `API_OVERWRITE_CONFIG_INVALID`, `API_OVERWRITE_FILE_MISPLACED`, `API_OVERWRITE_SYNTHETIC_UID_FILENAME`, `API_INCLUDE_OUTSIDE_NAMESPACES`, `BUILD_FAILED`, `PUBLIC_API_DISCOVERY_FAILED`, `INTERIM_ARTIFACT_IN_WORKTREE`, `SYMBOL_COLLISION_UNRESOLVED`, `EXTENSION_OWNER_AMBIGUOUS`, `NAMESPACE_PAGE_MISSING`, `NAMESPACE_UID_MISSING`, `NAMESPACE_UID_MISMATCH`, `NAMESPACE_SUMMARY_MISSING`, `NAMESPACE_FLYIN_MISSING`, `NAMESPACE_PROSE_INVENTORY_ONLY`, `NAMESPACE_APPEND_ONLY_REPAIR`, `NAMESPACE_PROSE_TEMPLATE_REPETITION`, `NAMESPACE_USAGE_GUIDANCE_MISSING`, `NAMESPACE_START_HERE_MISSING`, `AVAILABILITY_MISSING`, `EXTENSION_SECTION_MISSING`, `EXTENSION_TABLE_MISSING`, `EXTENSION_TABLE_ENCODING`, `EXTENSION_RECEIVER_MISMATCH`, `EXTENSION_METHOD_SIGNATURE_MISSING`, `EXTENSION_METHOD_MISSING`, `EXTENSION_METHOD_UNKNOWN`, `ENCODING_CORRUPTION`, `EXAMPLE_MISSING`, `EXAMPLE_UID_DUPLICATE`, `EXAMPLE_REDUNDANT_HEADING`, `EXAMPLE_PLACEHOLDER`, `EXAMPLE_DEFAULT_PLACEHOLDER`, `EXAMPLE_NO_OBSERVABLE_OUTCOME`, `EXAMPLE_FORWARDING_SCAFFOLD`, `EXAMPLE_TEMPLATE_REPETITION`, `EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS`, `EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE`, `EXAMPLE_LEAD_MISSING`, `EXAMPLE_ADVANCED_LEAD_MISSING`, `EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME`, `EXAMPLE_EMPTY_ENTRY_POINT_STUB`, `EXAMPLE_REFLECTION_ONLY`, `EXAMPLE_TARGET_NOT_USED`, `EXTENSION_EXAMPLE_NOT_INVOKED`, `SAMPLE_COMPILE_FAILED`, `SAMPLE_SKIP_REASON_MISSING`, `SAMPLE_SKIP_REASON_INSUFFICIENT`, `SAMPLE_SKIP_NOT_ALLOWLISTED`, `FAIL_NEW_SKIP_MARKER_INTRODUCED`, `SKIP_ALLOWLIST_INVALID`, `DOCFX_BUILD_FAILED`, `ASSESSMENT_QUEUE_WRITE_FAILED`, `GENERATED_METADATA_CLEANUP_FAILED`, `GENERATED_METADATA_CLEANUP_SKIPPED`, `GENERATED_OUTPUT_CLEANUP_FAILED`, and `GENERATED_OUTPUT_CLEANUP_SKIPPED`. `SYMBOL_COLLISION_UNRESOLVED` clears only when every colliding type has a C# example mapped to its exact type UID. `EXTENSION_OWNER_AMBIGUOUS` clears only when every affected method has receiver-style invocation evidence under its exact declaring-type or method UID; namespace-level mappings and static container calls do not count. Project-scoped and UID-scoped error codes are `PROJECT_HINT_NOT_FOUND` and `PROJECT_HINT_AMBIGUOUS` for `--project` hints, `UID_SELECTOR_NOT_FOUND` and `UID_SELECTOR_AMBIGUOUS` for `--uid` selectors, `FAMILY_ANCHOR_EXAMPLE_MISSING` and `FAMILY_NAMESPACE_GUIDANCE_MISSING` for auto-detected generic-arity family skips, and `OVERWRITE_UID_DUPLICATE`, `OVERWRITE_FENCE_UNBALANCED`, `OVERWRITE_DIRTY_REFUSED`, `OVERWRITE_REQUEST_MISSING`, and `OVERWRITE_REQUEST_INVALID` for the `--write-overwrite` writer. `API_OVERWRITE_SYNTHETIC_UID_FILENAME` rejects authored Markdown filenames that mirror compiler-generated C# extension-block UIDs such as literal `<G>$...`, percent-encoded `%3CG%3E%24...`, or DocFX private-use angle forms. The semantic example codes reject the filler patterns that pass a naive token match: `EXAMPLE_DEFAULT_PLACEHOLDER` for a target parked in a `default!`/`null!` holder property or field, `EXAMPLE_NO_OBSERVABLE_OUTCOME` for an example that only holds, returns, or constructs the target with no visible result, `EXAMPLE_FORWARDING_SCAFFOLD` for a shell dominated by one-line pass-through members, `EXAMPLE_TEMPLATE_REPETITION` for one normalized code skeleton reused across three or more distinct authored sections, `EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS` for an extension-container lead paragraph that foregrounds C# extension-block syntax instead of the caller task/outcome, `EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE` for avoidable `System.*` / `Microsoft.*` framework references carried into the sample body instead of simplified `using`-based code, `EXAMPLE_LEAD_MISSING` for a C# example that starts with code or thin placeholder prose instead of a human fly-in, `EXAMPLE_ADVANCED_LEAD_MISSING` for a large or multi-part example whose lead does not explain setup, prerequisites, or workflow outcome, `EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME` for `.GetType().Name` or `.GetType().FullName` used as a reader-facing result, and `EXAMPLE_EMPTY_ENTRY_POINT_STUB` for an application factory or fixture sample that declares an empty local `Program` type to make a generic entry-point call compile. The empty-entry-point check applies to `ApplicationFactory`, `ApplicationTestFactory`, `WebApplicationFactory`, `WebApplicationTestFactory`, `AppFactory`, `WebTestFactory`, `HostFactory`, and the corresponding `Fixture` suffixes; anchoring this convention avoids treating unrelated types such as `ApplicationRepositoryFactory` as application bootstrap targets. Both diagnostics require source-backed application behavior such as configured state, a resolved domain service, an HTTP response, or lifecycle evidence. One type- or namespace-level section may legitimately satisfy several extension targets and is counted once. `NAMESPACE_APPEND_ONLY_REPAIR` flags an inventory-led opening left intact while usage or start-here guidance is appended below it (rewrite the opening cohesively instead), and `NAMESPACE_PROSE_TEMPLATE_REPETITION` flags three or more namespace overviews that share one normalized prose skeleton. `INTERIM_ARTIFACT_IN_WORKTREE` flags unexpected new repo-root or DocFX-workspace files that are not known `dotnet-docfx-digest` deliverables, so scratch output must live in temp/session storage and authored Markdown must map to real public namespace/type targets. `EXTENSION_METHOD_UNKNOWN` flags invented or stale method names in `Extension Members` tables, such as plausible `AddX` setup names that do not exist in the public extension API model. `SAMPLE_SKIP_NOT_ALLOWLISTED` means the marker exists but does not match a pre-existing approved entry in `skip-compile-allowlist.json`, so compilation still runs. `FAIL_NEW_SKIP_MARKER_INTRODUCED` is an execution-protocol failure: the working tree now contains a new skip marker, which remains fail-level even when an allowlist entry was added in the same run. `SKIP_ALLOWLIST_INVALID` means the allowlist file itself is malformed or missing required fields. Warnings include `API_MODEL_SOURCE_SCANNER_LIMITED` when the no-build source scanner is the API-model source (run `--build-api-model` for reflection-backed precision), `API_MODEL_SOURCE_SCANNER_INCOMPLETE` when the scanner cannot pair a block namespace declaration with its opening brace and may under-report public types, `BUILD_BACKED_SCOPE_REQUIRED` when authoring scope is requested on the provisional source-scan model, `PROJECT_DIRTY_SKIPPED` when an explicitly selected `--dry-run --project` has pre-existing related changes, `DRY_RUN_GROUP_UNSELECTED` when an explicitly requested dry run has no clean project to sample, `TYPE_FORWARDING_UNRESOLVED` when source forwarding cannot be attributed safely, `API_MODEL_EMPTY` when no-build discovery found no public API (Markdown, encoding, and overwrite-layout checks still run; `--build-api-model` is required for namespace and required-example validation), `DOCFX_EXTENSION_BLOCK_UNSUPPORTED` when C# 14 extension blocks are detected in the public API (see DocFX issue #11010), and `API_OVERWRITE_CONFIG_UNREADABLE` when the validator cannot parse the DocFX config well enough to inspect the overwrite layout. Warnings remain separate from `remainingDiagnosticsByCode`; unresolved collision and extension ownership do not use that warning path.

`ENCODING_CORRUPTION` fires when a documentation file contains the byte sequence `C3 A2 C2 AC` — the UTF-8 re-encoding of the `â¬` pair produced by a Windows-1252 round-trip of `U+2B07` (⬇, the Extension Members table arrow). Inspect the diff first. Recover only corrupted bytes, preserving uncommitted edits. Never use `Get-Content` / `Set-Content` or `[System.Text.Encoding]::UTF8.GetBytes(Get-Content)` to rewrite documentation files that contain multi-byte characters.

`EXTENSION_TABLE_ENCODING` fires when a data row in an Extension Members table is missing the `U+2B07` (⬇️) character in the Ext column, indicating that the emoji is either absent or has been corrupted. The correct literal is `⬇️`, not an HTML entity, a Unicode escape, or a look-alike character.

`EXTENSION_RECEIVER_MISMATCH` fires when the table lists a decorated receiver such as `IDecorator<Type>` under the wrapped inner type (`Type`) instead of preserving the real receiver signature in the Type column. `EXTENSION_METHOD_SIGNATURE_MISSING` fires when the table flattens a generic extension method such as `As<T>` or `Configure<TOptions>` to a bare method name.

UTF-8 BOM presence is not validated. `ENCODING_BOM_MISSING` is intentionally not emitted. The BOM is optional for DocFX and has no documentation value by itself, so the validator preserves existing BOM and line-ending state rather than creating encoding-only diffs. `ENCODING_CORRUPTION` and `EXTENSION_TABLE_ENCODING` remain active checks because they detect damaged content rather than a harmless encoding marker difference.

### Architectural context diagnostics

`SAMPLE_CONTEXT_INVALID` rejects invalid explicit project/source bindings: missing or external paths, source drift, or (with `--validate-samples`) missing Compile membership, conditionally excluded displayed code, or unavailable native compiler evidence. Both fast binding checks and sample extraction select unchanged pages when a bound source/project changes, including deletion/rename. Build-backed context validation reads actual Csc symbols and per-project outcomes from a disposable MSBuild binary log; successful bound projects retain their results when an unrelated sample fails, and compilation diagnostics contain their own project/dependency errors. Repair the declared context or source; this diagnostic is not a waiver. `EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED` applies narrowly to the exact Codebelt entrypoint-owned fixture/test contract when a test base uses a locally declared application marker in the same fence. Preserve Main and separate application/test assemblies. See [example architecture](example-architecture.md) for evidence, syntax, and limits. Registration ownership, lifecycle equivalence, pipeline semantics, prose/assertion agreement and runtime claims still require evidence-backed review; these diagnostics do not certify them.

### Sample opt-out

A C# fence may opt out of compilation only when the marker was already present before the current run **and** matches a deterministic allowlist entry in `<docfx-workspace>/skip-compile-allowlist.json`. The inline marker still needs a mandatory reason:

```csharp
// dotnet-docfx-digest:skip-compile - requires a configured database connection
```

A skip marker without a reason is reported as `SAMPLE_SKIP_REASON_MISSING`.

A skip marker with a weak reason such as "full example requires X package" or "example shows the framework pattern" is reported as `SAMPLE_SKIP_REASON_INSUFFICIENT`. Package requirements and framework setup belong in the documentation around a compiling sample; they are not enough to skip compilation by themselves.

Reasons involving missing compile-time references are also rejected as insufficient. These include wording such as "transitive assembly", "transitive dependency", "sample worker does not include", "missing assembly", "referenced assembly", "does not include that assembly", "public signature includes", or "base class from a transitive assembly". Ordinary NuGet package references, project references, framework references, base classes, and extension-method dependencies all resolve correctly because sample worker projects reference documented library projects via `ProjectReference` items, which gives the full compile-time dependency closure. If a sample fails to compile because a dependency type is unresolved, that is a validator defect or a sample authoring error to fix — not a valid skip reason. Fix the example, or fix the validator worker setup; do not add `dotnet-docfx-digest:skip-compile` to hide the gap.

Approved waivers live in `<docfx-workspace>/skip-compile-allowlist.json` and each entry must include:

- `diagnosticCode`
- `filePath`
- `uid` or `symbol`
- `reason`
- `approval`
- `lifetime` (`temporary` or `permanent`)

Only a pre-existing allowlisted entry suppresses compilation. If the marker is new in the current run, the validator emits `FAIL_NEW_SKIP_MARKER_INTRODUCED` and still compiles the sample. If the marker has no matching allowlist entry, the validator emits `SAMPLE_SKIP_NOT_ALLOWLISTED` and still compiles the sample. This makes skip markers waivers, not fixes.

### Example detection

The validator first locates example code in one of:

- A DocFX front-matter anchor (`example: *content`, the flow-sequence form `example: [*content]`, or the block-sequence form `example:\n- *content`) followed by a body that contains a fenced `csharp`/`cs` block; **or**
- A `## Example` / `### Example` heading in the body followed by a fenced `csharp`/`cs` block.

The first form is preferred for type pages and extension-class pages. Do **not** include a manual `## Example`, `### Example`, or `### Examples` heading inside an `example:`-mapped body: DocFX renders the `Examples` section heading automatically from the front matter, so the validator rejects manual `Example`/`Examples` headings outside fenced code blocks with `EXAMPLE_REDUNDANT_HEADING` — keep only the complementary explanatory prose directly before the C# fence. Add a `### Example` / `### Examples` heading only when the front matter anchors the body to `summary` and you intend the heading to delimit the embedded example. Locating a fence is only the structural gate. The validator then rejects duplicate example mappings for the same UID, redundant `Example`/`Examples` headings in `example:`-mapped sections, generated placeholder phrases and helper names, reflection-only metadata lookup, type examples that never use the target in C# code, extension examples that never invoke the method, examples that start with code or thin placeholder prose instead of a human fly-in, large or multi-part examples whose fly-in does not explain setup/prerequisites/workflow outcome, extension-container pages whose lead paragraph foregrounds C# extension-block syntax instead of the caller task/outcome, and avoidable `System.*` / `Microsoft.*` fully qualified framework references left in the sample body when a normal `using` keeps the code clearer. It additionally rejects examples that name the target but never exercise it: `default!`/`null!` holder properties, classes whose only interaction is holding or returning the target with no observable result, mass-forwarding shells of one-line pass-through members, and a single normalized code skeleton reused across three or more unrelated targets. Prose, comments, and string literals do not prove target use.

### Extension-method detection note

Extension methods are detected from compiled metadata: a public static method carrying `System.Runtime.CompilerServices.ExtensionAttribute`, declared on a public class (which may be generic or a static extension container) with at least one parameter. The first parameter's type is recorded as the extended type. The C# compiler marks the method, not the first parameter, with `ExtensionAttribute`, so detection keys off the method attribute to match real metadata. Generic declaring classes and generic extension methods are both valid targets and are not excluded.

C# 14 extension-block types are collapsed back to their authored outer static class so that synthetic compiler-generated nested types such as `<G>$...` and its nested `<M>$...` implementation container, percent-encoded forms, or DocFX private-use angle forms are never treated as standalone documentation targets. When C# 14 extension blocks are detected the validator emits a `DOCFX_EXTENSION_BLOCK_UNSUPPORTED` warning noting that DocFX issue #11010 means generated API metadata for those members may be missing. Classic `this`-parameter extension methods remain fully supported and unaffected.


## Run-action command reference


`generate-run-actions.ps1` accepts both PowerShell-style (`-RunActionPlan`, `-Json`, `-Verify Native`, `-EnginePath <path>`) and CLI-style (`--run-action-plan`, `--json`, `--verify Native`, `--engine-path <path>`) flags:

```powershell
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --run-action-plan [--uid <uid-or-uid#ordinal> ...] --json
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --explain <uid-or-uid#ordinal>
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --check-recipes [--uid <uid-or-uid#ordinal> ...] --json
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --resolve-dependencies <uid-or-uid#ordinal>
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --validate-run-action <uid-or-uid#ordinal>
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --apply-run-action <uid-or-uid#ordinal>
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --uid <uid-or-uid#ordinal> [--uid <uid-or-uid#ordinal> ...] --verify Native --engine-path <csrun.ps1> --summary-json
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --verify Native --engine-path <csrun.ps1> --summary-json
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --verify Docker --engine-path <csrun.ps1> --summary-json
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --verify Both --max-parallel 4 --max-docker-parallel 2 --engine-path <csrun.ps1> --summary-json
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --verify-changed --engine-path <csrun.ps1> --summary-json
pwsh scripts/generate-run-actions.ps1 -RepoRoot . --verify Native --id <uid-or-uid#ordinal> --engine-path <csrun.ps1> --quiet
```

### 1. Deterministic classification (`--run-action-plan --json` and `--explain <uid>`)

`--run-action-plan --json` emits schema version 2 JSON without mutating repository files. Every fence includes its stable `exampleId` (`<uid>#<ordinal>`), `category`, `reasonCode`, `convertible` (`true`/`false`), `suggestedMode` (`console`, `test`, or `host`), `entryPoint`, `blockingConstruct`, `blockingLine` (1-based line inside the fence), `manualHarness`, `recipeStatus`, and resolved `dependencies`:

| Category | Convertible | Meaning |
| --- | --- | --- |
| `already-standalone` | `true` | Complete standalone program (`Main`, eligible top-level statements, or xUnit v3 `[Fact]`/`[Theory]`). |
| `top-level` | `true` | Top-level statements that still require resolved `dependsOn` package pins. |
| `wrapper-clean` | `true` | Single non-generic wrapper class with one parameterless entry method and no extra fields, properties, constructors, or helper members; safely convertible via Roslyn AST. |
| `wrapper-members` | `true` | Wrapper class with a parameterless entry method plus fields, properties, constructors, helper methods, or sibling types; convertible by hoisting a top-level invocation before preserved declarations rather than naively stripping the class. |
| `host-blocking` | `true` | Starts a blocking ASP.NET Core or Generic Host (`app.Run()` / `host.Run()`); convertible via a `mode: host` / `hostHarness` recipe. |
| `host-parameterized` | `false` | Contains parameterized DI/host setup methods (`ConfigureServices(IServiceCollection)`, `Configure(IApplicationBuilder)`, etc.) with no parameterless entry point; requires a host harness or driver. |
| `no-entry` | `false` | Contains type or member declarations (`abstract-or-interface-only`, `generic-type-only`, `parameterized-methods-only`, or `no-entry-point`) with no usable entry point. |
| `syntax-error` | `false` | Fence fails C# syntax parsing; `blockingConstruct` and `blockingLine` report the exact syntax error. |
| `intrinsic` | `false` | Explicit `intrinsicLimitation` recorded in `run-actions.settings.json`. |

`--explain <uid>` prints the same classification, blocking construct/line, dependency ownership, and recommended manual harness in readable prose (or JSON when `--json` is also passed).

### 2. Assembly/type-ownership dependency resolution (`--resolve-dependencies <uid>`)

`--resolve-dependencies <uid>` resolves `dependsOn` from actual project/type/extension ownership across MSBuild-evaluated project metadata (`IsPackable`, `PackageId`, `AssemblyName`, `Version`, `TargetFrameworks`, `ProjectReference`, `PackageReference`, `FrameworkReference`, and central `PackageVersion` items, respecting MSBuild `Condition` attributes in `.csproj`, `Directory.Build.props`, and `Directory.Packages.props`), existing recipe pins, local NuGet cache, and BCL metadata rather than guessing package IDs from namespace strings or parsing conditional XML properties blindly. It runs a deterministic preflight that checks every `using` directive and unqualified referenced type:

- Split-package namespaces (for example a namespace `Acme.Net.Http` whose types are declared in package `Acme.Net`) resolve to the actual owning package.
- Types owned by unpublished projects (`<IsPackable>false</IsPackable>`) fail preflight with `missing-package: <type> -> <package> (unpublished project <path>)`.
- Unresolved `using` namespaces fail preflight with `missing-package: <namespace> -> <unknown>`.
- Unqualified type collisions across imported BCL and repository namespaces (such as `System.Xml.XmlConvert` vs `Cuemon.Xml.Serialization.XmlConvert`) fail preflight with `ambiguous-type: <type> -> <candidate1> | <candidate2>`.

### 3. Candidate validation and guarded apply (`--validate-run-action` and `--apply-run-action`)

`--validate-run-action <uid>` converts a convertible candidate in an isolated OS temp workspace (never modifying the repository), runs `dotnet run --file` (with `#:property TargetFramework=...` and `#:package ...` pins) or the host harness with a hard `--timeout-seconds` timeout (default 60s), enforces exit code `0` and non-empty stdout for `console` mode (or full `Assert-CsrunTestOutput` for `test` mode), persists a hash-bound validation receipt in the private cache, and exits `0` only on success.

`--apply-run-action <uid>` refuses with `validation-required` (exit `1`, zero repository edits) unless a matching passing validation receipt exists for the exact `exampleId`, candidate source hash, and canonical recipe hash. On success, it surgically updates only the target fence (preserving BOM, line endings, and sibling fences), atomically updates `run-actions.settings.json` without ever overwriting an existing recipe that matches a different fence, and reports the generated `recipeSha256`.

### 4. Multi-fence identity, recipe health, and whitespace normalization (`--check-recipes --json`)

Source hashes are computed over **LF-normalized** fence text (`\r\n` -> `\n`) with **outer trailing newlines trimmed** (`\n`, `\r`), while **preserving trailing spaces/tabs on individual lines**. `--check-recipes --json` reports this normalization contract alongside every recipe issue:

- `moved`: a recipe's `exampleId`/`fenceOrdinal` (or previous manifest ordinal) pointed to fence `#N`, but its `sourceSha256` now matches fence `#M`.
- `duplicate-uid`: duplicate recipes target the same `exampleId`, the same `uid|sourceSha256`, or share a `uid` without distinguishing `fenceOrdinal`/`exampleId`.
- `orphaned`: a recipe's `sourceSha256` matches no current fence. The check compares against `whitespaceSha256`, previous `run-actions.manifest.json` source, or read-only `git show HEAD:<file>` to classify `diffKind` as `whitespace-only` (LF + per-line trailing horizontal whitespace trimmed matches), `semantic` (non-whitespace code changed), `uid-removed`, or `unknown`, and emits `currentSourceSha256` plus the exact `suggestedUpdate`.

## Run-action generator diagnostics

| Exit code | Meaning |
| ---: | --- |
| `0` | Success: every in-scope example is paired (or documented `intrinsic`), all requested validations/verifications passed, and `--check-recipes` reported zero issues. |
| `1` | Failure: recipe error, generation error, verification failure (including engine preflight failures such as `github-403-no-cached-engine`), candidate validation failure, `--apply-run-action` refusal (`validation-required`), dependency preflight failure (`missing-package` / `ambiguous-type`), or `--check-recipes` issues (`moved`, `duplicate-uid`, `orphaned`). |
| `2` | Incomplete coverage: no hard failures occurred, but one or more examples remain `Unresolved`. |
| `3` | Invalid CLI arguments, unmatched `--id`/`<uid>` selector, or ambiguous multi-fence UID without `#<ordinal>`. |

Pass `--summary-json` to receive a schema-versioned (`schemaVersion: 2`) JSON summary with `generated`, `unchanged`, `verified` (examples verified in this invocation only — always `0` when `verifyScope` is `none`), `cachedVerified` (examples with previously cached transport status), `failed`, `unresolved`, `intrinsic`, `skipped-by-category`, `failureReason`, `verifyScope` (`none`, `all`, `changed`, `id`), `verificationRequested`, `manifestPreserved`, `verification` (`requested`, `transportOnly`, `behavioralVerification: "not-evaluated"`, `nativeVerified`, `dockerVerified`, `freshNativeVerified`, `freshDockerVerified`, `reusedNativeVerified`, `reusedDockerVerified`, `cachedNativeVerified`, `cachedDockerVerified`, `executed`, `reused`, `failed`, `maxParallel`, `maxDockerParallel`), and the full `examples` array.

Each example result includes `exampleId`, `fenceOrdinal`, `coverage`, generation `status` (`generated` when its manifest entry changed vs previous `run-actions.manifest.json`, `unchanged` when identical), `category`, `reasonCode`, independent Native and Docker verification states, and per-transport provenance (`nativeVerificationSource`, `dockerVerificationSource`: `executed`, `reused`, `cached`, `unsupported`, or `unverified`). Verification records and logs live in a private `.docfx-run-verification` directory under the current user's home on Unix or Local AppData on Windows. Reruns reuse a transport's cached state and log path when its script SHA-256 matches and both cache files pass ownership and link checks.
