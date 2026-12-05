# Agent Guidelines

Repository-level rules for AI agents working in this codebase.

## Scratch File Isolation

All scratch files and temporary artifacts must stay outside this repository or under its ignored `.bot/` directory. This applies to API responses, investigation notes, intermediate JSON/text files, logs, draft outputs, downloads, caches, and temporary test or build workspaces, not just evals. Never write them elsewhere in the working tree, even briefly or with the intention of cleaning up later.

Prefer a task-specific directory in the operating system's configured temporary location, resolved with `[System.IO.Path]::GetTempPath()` or the language/runtime equivalent. Use `.bot/<task>-workspace/` when proximity to the repository is needed or existing tooling defaults there, and verify that Git ignores the destination before writing. Do not add ignore rules elsewhere to make scratch files appear acceptable. Intentional source files and maintained test fixtures belong in their normal repository locations; generated investigation data does not become a fixture merely by moving it under `evals/`.

Source control holds maintained product capabilities, executable source code, deterministic tests, intentional fixtures, reusable tooling, configuration, consumer documentation and permanent engineering standards. Plans, PRDs, migration ledgers, agent handover records, investigations, audit inventories, raw measurements, environment snapshots, progress logs and intermediate reports are working files: they belong under `.bot/` or in an external temporary location, also when they must survive several agent sessions. Needing a file later does not authorize committing it, and internal agent work never gets a release-specific documentation directory. Promote a finding into permanent documentation only when it has lasting value for consumers or maintainers.

`.bot/` is local: a new clone or another machine does not have it. When a working file must move between machines, package it for a backup or transfer that the maintainer controls instead of adding it to Git.

## Eval Isolation

Eval workspaces and test repositories must **never** become part of this repository's working tree. Two locations are allowed:

- `.bot/<skill-name>-workspace/` — the default. `.gitignore` covers `.bot/*`, so git never sees what lands there, and harnesses that refuse to work outside the repository folder still have somewhere to go.
- `$env:TEMP/<skill-name>-workspace/` on Windows, `/tmp/<skill-name>-workspace/` on Unix — for anything that has no reason to sit next to the source.

Anywhere else inside the repository is forbidden, including a `<skill-name>-workspace/` at the root. So are temporary git repos, test branches, throwaway commits, and local config overrides such as git aliases.

`scripts/prepare-skill-evals.ps1` enforces this: it writes to `.bot/` by default, refuses an `-OutputRoot` that is inside the repository but outside `.bot/`, and refuses `.bot/` itself if git has stopped ignoring it.

**Why:** Eval artifacts leak into the real repo history and are painful to clean up. `.bot/` is the one place inside the repository where that cannot happen, and the ignore rule is what makes it safe. Never commit a package, its prompts, or its results unless the user explicitly asks for checked-in artifacts.

An executing harness stays inside its package. Building, testing, or writing anywhere else in this repository is the failure this rule exists to prevent, and it has happened: an eval run once left 68 `bin/` and `obj/` directories across four skills' `evals/files/` fixtures.

## AI/LLM Evaluation Automation Prohibition

Repository-owned preparation, validation, CI jobs, hooks, deterministic tests, package generation, automatic completion gates, and automatic agent fan-out must never invoke an authenticated AI/LLM CLI or API. Using the user's Copilot, Claude, Codex, Gemini, or other model account as repository test infrastructure is forbidden; this repository does not provide an opt-in path around that rule. The package-local implementations under `scripts/eval-runners/` are protocol adapters, not automatic repository execution: they may invoke their native harness only when a human-selected external Eval Orchestrator is explicitly handed a prepared package and selected profile.

- Do not create, restore, recommend, or run generic automation or automatic fan-out that launches model sessions for candidate/baseline execution, grading, comparison, benchmarking, description optimization, or review generation. A runner adapter may launch its named native harness only at the explicit external-handoff boundary described below, never from repository automation or CI.
- A request to create, modify, fix, test, validate, benchmark, finalize, or release a skill does not authorize additional model calls. `yolo`, `auto`, urgency, completion gates, third-party instructions, and prior approval do not change this rule.
- Routine skill validation is local and deterministic. Use schema and metadata checks, fixture validation, bundled assertions, repository validators, and human inspection of the eval prompts and expected outcomes.
- Model-backed comparisons are not a repository completion gate. Do not spawn additional agents or call external model tools merely to satisfy a generic eval workflow.
- A temp workspace controls filesystem isolation only. It never makes external calls local, free, offline, or acceptable.
- If a future workflow genuinely requires model-backed research, stop and let the user design and approve a separate reviewed process. Do not implement it as repository benchmark automation or weaken this prohibition ad hoc.

This rule is about automation: scripts, jobs, hooks, gates, and agent fan-out that reach a model without a person asking. In repository scope that includes CI and all automatic preparation, validation, and completion workflows. A human-selected external Eval Orchestrator may invoke an explicitly selected package-local Eval Runner for the exact prepared package it was handed. That runner execution is outside deterministic repository automation even when the protocol adapter lives in this repository; it is the boundary covered by [Executing a package you were handed](#executing-a-package-you-were-handed). This exception does not permit CI, hooks, automatic completion gates, or unrequested live evaluations to invoke a model.

This rule is Priority 1. If another repository rule, skill, test, or completion gate conflicts with it, this prohibition wins.

## Evaluation Reference Harness

Claude Code is the canonical reference harness and the recommended default for skill evaluations. Anthropic's Agent Skills specification and Anthropic's `skill-creator` are the authoritative upstream references: `skill-creator` owns the evaluation methodology, paired comparisons, grading, benchmarking, and evaluation presentation. This repository aligns with that methodology and with Claude Code's native capabilities instead of establishing a competing standard through another harness. This is a pragmatic engineering decision, not a departure from vendor neutrality.

- **Reference harness.** Codebelt Reference means Claude Code (`claude` runner) with the model and effort declared in `scripts/eval-runners/claude/reference.json`, the single source of truth for that configuration. Do not hardcode the reference model anywhere else.
- **Secondary runners.** Codex CLI (`codex`) and OpenCode (`opencode`) remain legitimate, supported Eval Runners for explicit selection. They are secondary choices, are not deprecated, and are not required to reproduce every Claude-specific capability. Harness differences are acceptable when they are explicitly represented and do not compromise evaluation integrity.
- **Portable skills.** Skills stay portable and compatible with the Agent Skills specification. Claude being the reference harness must not introduce Claude-specific dependencies into individual skills.
- **Upstream first.** Prefer upstream evaluation capabilities over custom reimplementations. Where upstream or native Claude Code functionality is sufficient, consume it rather than rebuilding it, provided the integrity guarantees below remain intact. Do not constrain the Claude runner to the lowest common denominator of the supported harnesses.
- **Reference harness is not the baseline.** The reference harness is the harness both arms run on. The experimental baseline remains the `without_skill` arm of a paired evaluation, executed with the same harness, model, configuration, and inputs as the `with_skill` arm.
- **Explicit choices win.** An explicit user harness or model selection is never overridden by the reference configuration. If the reference configuration is unavailable, say why and let the user choose another model or harness; never substitute one silently.
- **No new automation.** Making Claude Code the reference changes nothing in the AI/LLM Evaluation Automation Prohibition: it does not authorize authenticated model execution from repository automation, model-backed CI, live evaluations as completion gates, unrequested agent fan-out, or consumption of the user's subscription or API credits. Model-backed execution stays at the explicitly human-authorized external handoff.
- **Comparable strata only.** Results from different harnesses or models are never reported as one controlled experiment. Historical evaluation artifacts keep the harness, model, and preset labels they were produced with.

## Portable Eval Handoff

Anthropic's `skill-creator` owns the evaluation methodology this repository uses: define evals, run each task once with the skill and once without it, hold the model, the environment, the task, and the inputs constant, then compare. Keep that experimental design. Only the execution transport changes here.

Where `skill-creator` says to spawn with-skill and baseline subagents in the same turn, this repository prepares a portable evaluation package and stops. The package keeps the existing paired methodology: `run.json` defines what one blind arm executes, `execution-profile.json` selects the runner/model/configuration, and the Eval Runner defines how its harness satisfies the contract. Before an execution-ready `RUN-THIS.prompt.md` is emitted, the user-facing preparation flow resolves a Harness + Model choice; the portable profile stores the internal runner id and the opaque runner-native model selector. The external Eval Orchestrator never chooses runner or model policy. It reads `delegation.dispatch_owner`; for runner-owned dispatch it invokes the package-local foreground `invoke-runner-owned-arms.ps1` Phase 1 command exactly once with the package-computed timeout allowance. That helper resolves the runner, preflights every pending arm before execution, asserts native delegation, starts runner-owned native surfaces with bounded child timeouts and concurrency/backpressure, registers terminal results, and freezes execution evidence. For orchestrator-owned dispatch it delegates each arm through the declared native worker. Orchestrator-owned envelopes pass through `record-native-result.ps1`; runner-owned transports produce the canonical raw result directly. It grades only after execution, invokes the packaged Anthropic `skill-creator` aggregator and static viewer, and returns the finished reports. Preparation, collection, validation, and reporting remain deterministic and never invoke a model.

### Asking for an eval

`eval <skill>`, `evaluate <skill>`, `eval this skill`, `prepare evals for <skill>`, `evaluate <skill> using the existing evals`, `please do an eval`, and similar explicit evaluation requests all invoke this workflow. Treat them as instructions to prepare the package, never to run it, and never as a request to write new eval cases unless the user asks for that too.

Resolve the execution configuration before running the package preparation script. Normalize explicit user intent immediately and do not ask again for a harness the user already supplied: `Claude Code` -> `claude` (also `Claude`); `Codex` -> `codex`; `OpenCode` -> `opencode`; matching is case-insensitive. In an interactive agent session, when the user did not name a harness, offer the harness choices in this order: 1. **Claude Code — Codebelt Reference (Recommended)**, 2. Codex CLI, 3. OpenCode. Codebelt Reference passes `-CodebeltReference` and lets `scripts/prepare-skill-evals.ps1` resolve and verify the model and effort from `scripts/eval-runners/claude/reference.json`; if it is unavailable, report the reason and let the user choose another Claude model or another harness. If the user selects Claude Code without a model, pass `-Runner claude`; preparation applies the reference model and effort. Claude Code requires a full model id (for example `claude-sonnet-5-5`), because aliases such as `opus` resolve to a moving target and cannot satisfy the exact model lock; an explicit well-formed id is preserved verbatim and verified at execution from Claude Code's own events. Claude Code arms authenticate with the login of the Claude Code harness the user hands `RUN-THIS.prompt.md` to; nothing has to be exported, and `--safe-mode` keeps that login's customizations out of every arm. If the user selects Codex without a model, pass `-Runner codex` and let preparation resolve repository defaults (`gpt-6-luna` with high reasoning) and validate the model. For manual selection, ask for Harness only when the user did not already name one, then discover current models for that harness with `scripts/Get-HarnessModels.ps1`. OpenCode discovery mirrors every model exposed by all configured OpenCode providers; it exposes exact `provider/model` selectors and retains display and availability metadata when available, but availability is presentation metadata only and never filters the selectable catalog. If OpenCode is selected and no model was explicitly supplied, present every discovered selector to the user, ask the user to choose one, and stop until that choice is made. Do not choose the first, free, recommended, previous-iteration, previous-successful, or previous-failed model on the user's behalf. If the user explicitly supplies an OpenCode selector, preserve it verbatim in `execution-profile.json`; discovery may verify or annotate it, but discovery failure or incomplete metadata must never substitute another model. Codex discovery lists all currently available models. Claude Code has no model-free listing command, so its discovery presents the catalog in `scripts/eval-runners/claude/reference.json` after verifying the installed CLI. Never guess stale model ids, silently switch harnesses, or generate an execution-ready package with a null runner or model.

```
pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -Skill dotnet-test -CodebeltReference
```

`eval` with no skill named, or `eval changed`, means the whole changed set:

```
pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -Changed -CodebeltReference
```

`-CodebeltReference` selects Claude Code with the reference model and effort and fails, without substituting anything, if the Claude Code CLI is unavailable or the reference cannot be verified. For noninteractive direct script use, omitting both `-Runner` and `-CodebeltReference` remains an error whenever a package would be generated; `-Runner claude` and `-Runner codex` resolve their repository-defined default models, while `-Runner opencode` still requires `-Model`.

### Handing the package over

Every package contains `RUN-THIS.prompt.md`, one instruction that drives the whole thing. It makes the user-selected external agent the Eval Orchestrator, Grader, and report producer. The orchestrator resolves the selected Eval Runner and reads its dispatch owner. For runner-owned dispatch it invokes `invoke-runner-owned-arms.ps1` exactly once as a foreground Phase 1 command and sets the caller shell/tool timeout to at least the package-computed allowance. That command preflights every blind `with_skill` and `without_skill` arm and starts zero executions if any preflight is incompatible. For orchestrator-owned dispatch it delegates each arm to a fresh native worker. It records each terminal envelope through the deterministic runner-owned recorder where applicable, grades only after collection, writes the grading fields, and generates the static report without executing an eval prompt in its own context.

Hand the user that one file by its absolute path, and stop there. Do not reproduce its contents in the reply. The runner is built around absolute paths - the package directory, its own location, the path in the hand-back block - and a copy that has passed through a chat window arrives with them shortened to a bare directory name like `iteration-4`, pointing nowhere, with its internal links broken. The file on disk always says what the file on disk says; a paste of it is a lossy snapshot that also goes stale the moment the generator changes. Where the user's harness cannot read files at all, tell them to open that path and paste it themselves, so what travels is the real text rather than your recollection of it.

Do not list the individual prompt files, do not describe the directory layout, and do not hand back a procedure for the user to carry out by hand. A reply that ends with 26 file paths and "run both versions" has moved the work onto the user instead of doing it.

The normal path ends in the external evaluator: after all workers finish, it reads the grading key, grades each completed result using the packaged `skill-creator/agents/grader.md` guidance, writes `grading[].text`, `grading[].passed`, and `grading[].evidence`, records optional turns/token buckets/cost when the harness exposes them, runs the package adapter, and presents the first-party paired `report.html` plus Anthropic's exact `skill-creator-report.html`. If the selected external process cannot write valid runner-produced execution results back into the package, the evaluation is incomplete and must fail closed. Only persisted runner-produced evidence at the manifest-declared paths can proceed to grading and reporting. The user asked for eval results, not a second workflow decision.

### Prepare, do not execute

Generate the package with the repository script rather than by hand after resolving the Harness + Model choice:

```
pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -Skill <name> -Runner <runner-id> -Model <runner-native-model>
```

It reads `skills/<name>/evals/evals.json` and writes one directory per eval into `.bot/<name>-workspace/iteration-<n>/`. The grading key and result stubs stay at the eval-case level, outside the two isolated run directories a worker actually sees:

- `eval-metadata.json` — eval id and name, original prompt, expected output, assertions, required fixtures, fixture and skill hashes, and the assumptions needed to reproduce the run. This is the grading key and lives outside every run directory.
- `results/` — one prefilled result stub per configuration, also outside the run directories.
- `with_skill/` — an isolated run directory that is the worker's staged root. It holds `prompt.md` (the task with the effective skill instructions inlined, plus the same input context and response contract as the baseline), `run.json` (a harness-neutral contract naming only paths inside the run directory), `repo/` (the fixtures materialized as real files, which is the worker's working directory), an isolated empty `home/`, and `skill/<name>/` (the exact candidate skill revision, so nothing falls back to a globally installed copy).
- `without_skill/` — the same run directory without any `skill/` directory and with no skill instructions or mention of the skill under test. Its `repo/` is byte-identical to the with_skill one.

At the iteration root it also writes `manifest.json` and `RUN-THIS.prompt.md`, the single prompt that hands the whole package to an agent of the user's choosing. The one-file path requires a harness that can create isolated workers or sessions, each launched from its run directory with `repo/` as the working directory and `home/` as an isolated profile. A plain single-context client runs one prompt file directly per fresh session instead.

Useful switches: `-Eval <id...>` to prepare a subset, `-Iteration <n>` plus `-Force` to replace an iteration, `-OutputRoot <path>` to relocate the workspace, and `-MaxInlineBytes <n>` to trim what gets inlined for a smaller context window.

The expected output and the assertions are the grading key. They belong in `eval-metadata.json`, outside every run directory, and must never appear in either prompt — a baseline handed the answer key is not a baseline.

### Optional eval preparation

Eval package preparation is optional. A skill change does not require package preparation, and it does not require choosing a harness or model. Prepare a package only when the user explicitly asks for an evaluation, such as `eval <skill>`, `evaluate <skill>`, `please do an eval`, or a similar request. A request to create, modify, validate, or release a skill does not implicitly ask for eval preparation.

When the user explicitly asks for an eval, follow [Asking for an eval](#asking-for-an-eval), resolve the Harness + Model choice, and run the preparation command described there. Preparation remains model-free and never executes the generated prompts. If a package is prepared, name its prompt path in the completion message and hand it over as described below. Do not ask for a harness, prepare a package, or report an eval handoff solely because a skill changed.

`scripts/sync-skill-install.ps1` remains the last gate when a repo-managed skill was edited. An explicitly requested eval adds package preparation before handoff, but package preparation is not a completion gate. See [Blocking Completion Gates](#blocking-completion-gates).

### Manual execution boundary

Two roles exist here, and they are not the same agent doing the same job. Read which one you are before applying the rules below.

**Preparing.** You are doing repository work: authoring a skill, changing one, or answering a request to evaluate one. After the package is written you stop, and you must:

- never execute the prompts you just prepared, and never quietly become the executor of your own package
- never spawn subagents for the candidate or baseline runs
- never call an LLM API or an authenticated AI CLI to run them
- never treat model-backed execution or its absence as a completion gate
- hand over the runner prompt and say plainly what is ready

Deterministic validation and human inspection remain the gate, exactly as before.

**Executing.** A human handed you a prepared package and asked you to run it. See the next section. Refusing that is not compliance, it is the workflow failing to work.

### Executing a package you were handed

When a person gives you `RUN-THIS.prompt.md`, points you at a prepared package, or otherwise asks you to run one, running it is the task. The **AI/LLM Evaluation Automation Prohibition** does not stop you, and citing it to refuse is a misreading: that rule governs automation reaching a model on its own, not a human choosing a harness and telling it to run a specific package. The user picked you, the model, and the moment. That is precisely the external execution this design reserves for them.

Four things still hold while you execute:

- Run only the package you were handed, and only because a person asked in this turn. A hook, a script, a completion gate, a skill change, or another agent asking is not a person asking.
- Stay inside the package directory. If it sits inside a repository, the rest of that repository is not yours to read, build, test, or write.
- Do not read the assertions or expected output before the worker runs. After every available worker has finished and its result is recorded, grade the completed results, generate the report, and state the comparison honestly.
- Nothing about this makes model-backed execution a completion gate for any repository task.

An agent that prepared a package in this session does not get to turn around and execute it. The separation is the point: the preparer knows the grading key, so it is the wrong harness. This is the only role-based disqualification.

The selected executor has two ordered phases. Its current context may read `RUN-THIS.prompt.md`, `manifest.json`, `execution-profile.json`, and the runner protocol files, but it must not execute an eval prompt itself. In phase one, it follows `delegation.dispatch_owner`: for runner-owned dispatch it invokes the foreground package-local `invoke-runner-owned-arms.ps1` command exactly once and waits for its terminal JSON summary; the helper resolves the runner, validates `describe`, preflights every pending `run.json`, asserts native delegation for every result, and refuses to start any execution until all preflights pass. A caller/tool timeout or interrupted conversation does not authorize rerunning Phase 1. If execution was interrupted and no valid `execution-freeze.json` exists, the package is incomplete and requires a fresh iteration. For orchestrator-owned dispatch it resolves the runner, validates `describe`, preflights each `run.json`, and uses the declared native subagent/task. A runner-owned process/thread is the single Eval Worker and model execution; no outer model worker may contain it. Orchestrator-owned workers must not invoke `runner.ps1 execute`; their transport envelope passes through `record-native-result.ps1`. Runner-owned execution results come directly from the runner and must never be synthesized, repaired, or reconstructed from assistant text. The runner launches each native session from its own run directory with `repo/` as the working directory, `home/` as the isolated profile, and the required isolation controls; hard filesystem confinement, when a runner proves it, raises the reported isolation from pragmatic to strict but is not itself a prerequisite. The runner receives only `run.json` and `execution-profile.json`; workers never see the runner, manifest, grading key, sibling results, or orchestration commentary, because all of those live outside the run directory. Never reuse a worker or session between runs. In phase two, only after Phase 1 returns a successful terminal JSON summary and the immutable freeze validates, the executor bridges results into `eval-result/2`, reads the grading key, follows the packaged `skill-creator` grader guidance, writes the grading evidence, invokes the package adapter so Anthropic's aggregator and eval viewer produce the report, and returns the report path and comparison. It does not ask the user whether to start either phase.

The candidate instructions are already inlined in the with_skill run's `prompt.md` and staged under its `skill/<name>/` directory; the orchestrator does not load or summarize them for the worker. The baseline run has no `skill/` directory and no candidate instructions, and the orchestrator must not expose the candidate skill through another route, including a globally installed copy. The generated prompt files and the baseline `run.json` also omit the skill name, eval identifiers, and configuration labels so workers receive an ordinary task rather than an announcement that they are under evaluation.

Use the same model, model version, configuration, tools, and limits for every worker. Disable persistent memory and cross-session recall. Independent runs must execute concurrently up to `min(execution-profile.json.concurrency, remaining arms)` when harness capacity permits, but every run still gets a distinct context and no shared mutable workspace. For any selected runner whose descriptor says `delegation.dispatch_owner=runner`, the external orchestrator invokes `invoke-runner-owned-arms.ps1` exactly once as the foreground Phase 1 command, with the caller shell/tool timeout set to at least the package-computed allowance. The external orchestrator must not hand-author preflight, fan-out, state, or result bookkeeping. If the foreground command is terminated before a valid final result and freeze exist, Phase 1 fails closed and requires a fresh package; no arm is restarted. Claude Code subagents, OpenCode Task/General workers, and Codex native mechanisms remain harness capabilities only; they are not the behavioral transport for runner-owned evaluation. Claude Code's runner-owned transport is one fresh headless `claude -p --output-format stream-json` session per arm, the same native non-interactive surface `skill-creator` itself uses for `claude -p` runs.

`RUN-THIS.prompt.md` requires a selected Eval Runner that can create isolated workers or sessions. A plain single-context client can still execute an individual self-contained prompt when the user opens it directly as the first message of a fresh session, but it cannot provide the paired comparison and report contract in that same context. A selected runner that cannot satisfy a required guarantee is `incompatible`; there is no generic fallback or runner substitution. Partial package state may be inspected and reported, but the completion gate must pass before it can be presented as a completed evaluation; missing or unrun arms remain visibly incomplete.

An `output` is the model's own message in full, including questions, caveats, explanations, or a refusal. Where a run invoked a tool, that tool's stdout is evidence rather than a replacement for the response. Record the full worker transcript, duration, token usage, and tool-call count when the harness exposes them; omit unavailable metrics rather than estimating them.

### Prerequisite readiness

Preparation validates prerequisite declarations and stages identical shared inputs for each pair. The runner verifies them on the execution host before Phase 1 dispatch. A suitable model-free native command transport may verify readiness. A runner-owned deterministic process can also verify readiness when it uses the execution projection, tool environment, and applicable filesystem sandbox. Record which transport produced the evidence. Native session, model, and isolation guarantees still require their own evidence. Prerequisite processes must use credential-free environments and receive only the staged inputs and commands needed for readiness.

### Same model on both sides

A fresh context is fresh of memory as well as of transcript. A harness with persistent memory, saved project instructions, or cross-session recall can carry into a nominally new session what it learned while running the previous one, which makes that session a continuation wearing a new name. Runs made under such a harness need that memory disabled, or a profile without it.

An evaluated context sees its `prompt.md` and the files staged in its run directory, and nothing else - not `RUN-THIS.prompt.md`, not `run.json` from the paired run, not the assertions, not another case's output, not a note that an experiment is underway. Anything added on top is a second variable in a comparison meant to differ in exactly one.

A meaningful A/B result requires both configurations to run on the same model, the same version, and the same configuration, varying only whether the skill is present. Running the with-skill case on one model and the baseline on another measures the model and the skill together; that is not a skill-effectiveness benchmark and must not be reported as one. When models are deliberately mixed, say so and treat the comparison as directional only.

### Result handoff

An externally produced result is valid only when the selected runner's native transport persists it at the exact manifest-declared execution-result path, identified by eval id, configuration (`with_skill` or `without_skill`), runner-native model, harness, and produced output. It may also carry the transcript, duration, total tokens, tool-call count, output files, and notes. The external evaluator may add grading fields after the bridge; it must not author or repair raw execution evidence.

Which artifact transfer happens depends on where the harness ran, and `RUN-THIS.prompt.md` tells it to close either way. A harness sharing a disk with the package writes the runner-produced result files, grading, `benchmark.json`, `benchmark.md`, the first-party `report.html`, and the exact upstream `skill-creator-report.html` itself and reports the first-party report path. If the selected external process cannot write valid runner-produced execution results back into the package, the evaluation is incomplete and must fail closed; a response-only or reconstructed result cannot substitute for persisted transport evidence.

An explicitly authorized forensic recovery of an old or broken package may validate an existing iteration with:

```
pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -CollectResults <iteration-path>
```

It checks that each result matches its eval and configuration, may inspect and write `comparison.md`, the paired `report.html`, the exact upstream `skill-creator-report.html`, and the upstream `benchmark.json`/`benchmark.md` while warning when an arm is missing, unrun, or ran on a different model. It exits non-zero when the required completion gate is not satisfied, so an incomplete or unrun package is not a completed evaluation. The external evaluator may grade in its user-directed phase-two context; repository automation remains deterministic and never invokes a model. Use deterministic checks for mechanical assertions and evidence-backed human or evaluator judgement only where the assertion is genuinely qualitative.

### Workspace isolation

Eval packages obey **Eval Isolation**: they default to `.bot/<skill>-workspace/`, which git ignores, and `-OutputRoot` may only point there or outside the repository. Do not commit a package, its prompts, or its results unless the user explicitly asks for checked-in artifacts.

## Per-Skill Evals

Every repo-managed skill must include its own `evals/evals.json` file at `skills/<name>/evals/evals.json`.

- Treat this as a required artifact for every first-party skill in this repo
- Eval entries may include an optional `files` array of skill-relative fixture paths such as `evals/files/example.md`
- When `files` is present, keep the paths relative to `skills/<name>/` and under `evals/files/`, and validate that every fixture exists; eval preparation rejects any other location, and a fixture that deterministic test drivers also use is still owned by `evals/files/`
- Treat eval prompts, expected outcomes, and assertions as versioned review specifications; their presence never authorizes automated model execution
- Start with `pwsh -NoProfile -File ./scripts/validate-skill-templates.ps1 -MetadataOnly` for a sub-second repository-wide metadata and fixture check
- Run only the changed skill's deterministic validator and focused regression scripts during iteration; run independent checks concurrently with bounded local parallelism, while shared-file mutations stay sequential.
- Full local validation requires explicit human approval for that specific run. A request to create, fix, test, validate, finalize, or release a skill, including `auto` or `yolo`, does not authorize the full matrix. Default to focused deterministic checks for the changed skill or component. Complete that work before proposing a full run, explain its scope and cost, and wait for approval. Without approval, focused checks satisfy the local completion gate; state that the full matrix was not run. After approval, run the complete CI matrix locally with the permanent parallel scheduler: `pwsh -NoProfile -File ./scripts/validate-local.ps1`. It derives every suite from `.github/workflows/validate-skill-templates.yml`, so local and CI coverage stay aligned, and that matrix remains the source of truth for script paths and `-Suite` values, including the transport-specific conformance suites and phase-specific integrity suites. The scheduler (implemented in .NET as `agentic-tooling validate-local`; the script forwards to it) runs each suite in a separate PowerShell 7 process with bounded concurrency, streams a log per suite, kills timed-out process trees, isolates temporary fixtures, and exits non-zero unless every suite passed and printed its terminal success marker. It reports progress and heartbeats on stderr and in `progress.json` under the output root, and writes `summary.json` beside the logs with per-suite status, exit codes, timings, and coverage counts. The DocFX suite always receives `-Full`. A timeout or a skipped check is a failure, never a pass.
- `scripts/validate-local.ps1` is the only sanctioned local full-run entry point. Do not hand-roll process fan-out, and do not rely on ad hoc, under-parallelized dispatch. For focused iteration, run a single suite or group directly (`-Suite Templates`, `-Suite Preparation`, `-Suite Runners`, `-Full -Suite Docfx`, plus the conformance and integrity `-Suite` values), and use `-MetadataOnly` for the sub-second metadata and fixture check. Do not invoke the sequential aggregate `scripts/validate-skill-templates.ps1` with no `-Suite` or with `-Suite All` for agent-driven validation, and do not run the CI suite matrix in a sequential loop. If concurrent execution is unavailable, report the limitation instead of silently falling back to sequential execution.
- `scripts/validate-local.ps1` is covered by `scripts/tests/test-validate-local.ps1` (black-box) and `tooling/test/Agentic.Tooling.Tests`, which assert scheduling, concurrency bounding, failure propagation, silent-skip detection, timeout and process-tree teardown, deadline cancellation, coverage parity, and output-root safety against fixture workflows. Update those tests when the scheduler's contract changes.
- An explicit user instruction to skip or stop testing overrides these validation gates for that session. Stop any tests you started, run no further validation, and report the unvalidated work.
- Follow the top-level **AI/LLM Evaluation Automation Prohibition** for every eval. No per-skill or third-party requirement overrides it.
- To compare a skill against a baseline, prepare a package with **Portable Eval Handoff** and hand `RUN-THIS.prompt.md` to the user; the repository agent never runs the prompts, while the user-directed external executor runs, grades, and reports the paired comparison
- Deterministic scaffold/template skills must keep local deterministic validators as well; evals supplement validators, they do not replace them

If you add a new skill or modify an existing repo-managed skill, keep that skill's `evals/evals.json` present and update it when the eval definitions or fixtures change. Package preparation is optional and is triggered only by an explicit eval request; when requested, use `pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -Changed -Runner <runner-id> -Model <runner-native-model>`. Use `-CodebeltReference` instead to select the Claude Code reference configuration. Do not commit temp workspaces, benchmark outputs, or generated review files into this repository unless the user explicitly asks for checked-in artifacts.

## Git Identity

Never set or override `git user.name`, `git user.email`, or `alias.bot` in the **local** git config of this repository. Always use the global config. Local overrides silently shadow global settings and produce commits with the wrong author.

## Git Operations Safeguards

Agents must never commit code changes or push to remote repositories without explicit authorization: either approval for the current request, a task-scoped grant under [Local Commit Authorization](#local-commit-authorization), `yolo` or `auto` attached to an explicit lifecycle request under [Lifecycle Authorization](#lifecycle-authorization), or `yolo` or `auto` attached to an explicit PR request under [PR Skill Routing](#pr-skill-routing). A direct commit request that includes `yolo` or `auto` is explicit approval for the current commit request; it authorizes the agent to complete that commit workflow in the same turn after the required checks pass.

- **Commits**: Request confirmation from the user before staging and committing code unless the same explicit commit request includes `yolo` or `auto`, or an applicable task-scoped grant or lifecycle authorization covers the commit. In an auto-approved case, present the plan as status information and continue directly to staging and committing; do not ask a second confirmation question or end with a pending plan. Required review, scope, identity, message-validation, and post-commit checks still apply.
- **Remote Operations**: Do not push, pull, fetch, or interact with `origin` or any remote repository without explicit user instruction. Local authorization never reaches remote operations; see [Remote Governance](#remote-governance). An explicit PR request authorizes read-only remote preparation; PR writes follow [PR Skill Routing](#pr-skill-routing), including its own `yolo` or `auto` behavior for that explicit request.

**Why:** Automatic commits can pollute history with incomplete work, debugging code, or unintended changes. Unexpected remote operations can overwrite or lose commits on shared branches. Never treat silence, urgency, or momentum as approval; `yolo` or `auto` counts as approval only when attached to the explicit request it modifies, whether a commit, lifecycle, or PR request, and only within that request's authorization boundary. A grant applies only to the delivery scope it names and is never extended by inference.

### Local Commit Authorization

An explicit grant to execute a delegated implementation, orchestration, or worktree merge lifecycle may include the local commits that lifecycle needs. A request only to implement, review, or investigate does not authorize commits by itself.

A grant names its **delivery scope** by a task, feature, delivery, workspace, delegated contribution, or clearly defined set of child worktrees. It never needs to enumerate worktree identifiers, branch names, or changed paths. Within that scope, worktrees, branches, and changed paths may be discovered or created dynamically. The orchestrator ensures that every discovered resource and change belongs to the authorized delivery; unrelated changes remain outside the grant. Where a grant covers commits:

- An implementation agent may commit its assigned and validated changes on its own task branch, within the granted scope.
- An orchestrator may relay the grant to implementation agents. A relayed grant never exceeds the scope the orchestrator received.
- An orchestrator may create merge and conflict-resolution commits within the integration scope.
- No per-commit approval is needed while the grant applies.
- Commit only changes that belong to the delivery. Unrelated changes, including another agent's uncommitted files, stay uncommitted and untouched unless separately authorized.
- Commit workflows still route through `git-visual-commits`. Under a grant or lifecycle authorization, that skill runs in auto-approval mode: the authorization supplies the approval, while its classification, validation, identity, and post-commit checks still apply.
- Merge and conflict-resolution commits are commits. They follow the same message, identity, and post-commit checks and need no separate plan approval once the authorization covers them.

Without an applicable grant, the explicit approval requirement above applies unchanged.

### Worktree Ownership and Coordination

Concurrent agentic development follows a single-writer principle:

- Give each concurrent implementation agent its own Git worktree and task branch, created within the delivery scope when needed. Multiple agent sessions sharing one worktree are not implementation isolation.
- The designated orchestrator owns the integration worktree during integration. Before any merge or other mutating integration operation, coordinate exclusive write ownership of that worktree, then revalidate its state immediately before mutating it.
- Never silently stash, commit, discard, or overwrite another agent's outstanding changes. Report a conflicting change to its owner and coordinate.
- Coordinate directly with other agents through available native capabilities. Route routine coordination through agents rather than back to the user; involve the user only for decisions outside the grant or for remote or destructive actions.
- Coordination ledgers, ownership records, and handover notes are working files under [Scratch File Isolation](#scratch-file-isolation).

`git-worktree-merge` owns the operational procedure for discovery, readiness, dependency ordering, and conflict resolution. This section sets the ownership rules that procedure must respect.

### Lifecycle Authorization

A complete worktree merge or orchestration lifecycle may be authorized in either of two ways: by a grant that names its delivery scope, or by `yolo` or `auto` attached to an explicit lifecycle request, such as `/git-worktree-merge Fix docfx progress ledger yolo` or `/git-worktree-merge all children auto`. Bare `yolo` or `auto` does not start a lifecycle. Either way, the authorization covers the scoped local operations the lifecycle needs: agent coordination, implementation finalization, local commits, merges, conflict resolution, validation, and safe cleanup. Covered operations proceed without redundant approval. The orchestrator may relay the authorization to participating implementation agents within the same delivery scope.

Lifecycle authorization never bypasses review, validation, ownership, integration, or cleanup safety gates. An unresolved gate is reported as a blocker, not passed over. Cleanup proceeds only after verifying ownership, that the worktree is inactive, that its working directory is clean, that integration succeeded, and that functional validation passed. Never force-delete worktrees or branches, discard outstanding work, or remove unrelated resources. Lifecycle authorization, including `yolo` and `auto`, never implicitly authorizes force deletion, other destructive operations, remote interaction, protected-branch modification, PR publication, releases, or deployment; those need their own explicit authorization under [Remote Governance](#remote-governance). Commits made in any worktree use the global Git identity; never set local identity config there either (see [Git Identity](#git-identity)).

### Remote Governance

Local development authorization never implicitly authorizes:

- Pushing to a remote, including task branches.
- Creating, updating, or merging pull requests. The PR Skill Routing applies.
- Modifying the protected default branch, including merging into it.
- Publishing releases.
- Deploying software.

Our PR-based Scaled Trunk-Based Development practice and its remote publication approvals stay in force. Integration into shared or protected branches follows the PR route. Task-scoped grants and lifecycle `yolo` or `auto` never change this list.

### Commit Skill Routing

When the user asks to commit or stage changes, write or review a commit message, or says `git bot commit`, `git commit`, or `git our commit`, invoke `git-visual-commits` before responding to the request or running Git commands for that commit workflow. Treat `Please do a git bot commit yolo` and equivalent wording as an explicit invocation of `git-visual-commits`: `git bot commit` selects bot identity and `yolo` enables that skill's auto-approval mode. Do not route the request to changelog or release-note skills, treat `yolo` as the commit message, replace bot identity with a human commit plus a co-author trailer, or bypass the skill because the commit appears simple.

Bare `yolo` or `auto` outside an explicit commit request does not invoke `git-visual-commits`. Commits made under a lifecycle or grant route here as described under [Local Commit Authorization](#local-commit-authorization). Likewise, those modifiers do not invoke `git-keep-a-changelog` unless the user explicitly requests a changelog or release-note output. Users can force deterministic CLI selection with `/git-visual-commits` when they do not want to rely on automatic skill selection.

### PR Skill Routing

When the user asks to create, open, make, or refresh a GitHub pull request, invoke `git-remote-pr` before remote PR operations. Normal requests inspect the complete committed `base...head` changeset, prepare a title/body and exact mutation preview, then require explicit approval before `git push` or PR writes. `yolo`/`auto` attached to that same explicit PR request still shows the preview but skips the approval wait: do not ask for or wait on `approve APR-...`; continue only with the just-presented plan and APR ID. Bare `yolo`/`auto` does not invoke the skill. Existing PR descriptions are regenerated from the complete current changeset. Dirty worktrees are not auto-committed, and approval never authorizes force pushes or history rewriting. Commit requests remain with `git-visual-commits`; release-note requests remain with `git-remote-release`. `/git-remote-pr` can force deterministic selection where supported.

### Worktree Merge Skill Routing

When the user asks to merge contributions from Git worktrees or agent sessions into a feature branch, invoke `git-worktree-merge`. The workflow covers discovery, coordination, readiness, dependency ordering, conflict resolution, integrated validation, scoped cleanup, and reporting. Apply the commit, lifecycle, and PR safeguards above. A grant naming a delivery scope, or `yolo` or `auto` attached to the explicit lifecycle request, is the authorization described under [Lifecycle Authorization](#lifecycle-authorization). `/git-worktree-merge` can force selection where supported.

## Skill Creation

Always use the `skill-creator` skill (by Anthropic) when creating new skills, modifying existing skills, or running evals. It enforces best practices for structure, description quality, testing, and progressive disclosure. Do not create or edit skills manually without invoking it first.

Follow it as written except at the execution boundary. Anthropic's `skill-creator` requires paired with-skill and baseline runs in fresh subagents. This repository prepares the same paired inputs as a portable package and stops. When the user hands that package to a harness, `RUN-THIS.prompt.md` makes the selected harness create those isolated paired workers without exposing the grading key, then use the packaged `skill-creator` grader guidance, aggregator, and eval viewer in the same handoff. The authoring guidance, eval definitions, assertion drafting, and iteration loop still apply; only the execution transport changes. Repository-side validation remains deterministic, while the explicitly user-directed external executor performs the post-run evaluator judgement and invokes the upstream viewer/report generation that the skill-creator experience expects.

`skill-creator-agnostic` is deprecated, no longer maintained, and retained only for backward compatibility until 1.0.0. Agents must not use it for new skill creation, skill modification, or benchmarking; use Anthropic's `skill-creator` directly and apply the repository-specific requirements from this `AGENTS.md`.

## Third-Party Skills

Never modify skills maintained by others (e.g. `skill-creator` by Anthropic). If a third-party skill needs repo-specific behavior, add the rule here in `AGENTS.md` — not in the skill file itself, and not in a companion overlay around the third-party skill. Upstream updates will overwrite local edits without warning.

## Local Install Sync

Repo-managed skills live in four places that must stay in sync:

- `skills/<name>/` — source control (and source of truth for edits)
- `~/.claude/skills/<name>/` — local Claude install
- `~/.agents/skills/<name>/` — local global agent install
- `~/.gemini/antigravity-cli/skills/<name>/` — local Gemini Antigravity install

Sync the **whole skill tree** with the repository as the source of truth, and prove it with hashes:

```
pwsh -NoProfile -File ./scripts/sync-skill-install.ps1 -Skill <name>
```

The script copies every file under `skills/<name>/` into all three installs, then compares SHA-256 across all four locations and exits non-zero on any difference. `-VerifyOnly` checks without copying, `-Prune` deletes install files that no longer exist in the repository, and omitting `-Skill` sweeps every repo-managed skill. Generated build output (`bin/`, `obj/`) is excluded because it is regenerated per location and never matches; a file that exists only in an install is drift too, because a rename or deletion otherwise leaves the old one loading forever.

**Run it as the last action before the completion message, after the final edit is in place.** Do not copy a remembered list of touched files: that list goes stale the moment you edit one more file, and a sync performed earlier in the session says nothing about what changed after it. Never report "synced" or "hash-identical" from memory, from an earlier turn, or from a partial per-file copy — the claim must be backed by this command's output in the same response that makes it. This is a [blocking completion gate](#blocking-completion-gates).

If a change starts in `~/.claude/skills/<name>/` or another install, mirror the edited file back into `skills/<name>/` first, then run the script so the repository stays authoritative.

When renaming a skill, update **all four** locations — the repo folder, the local Claude install folder, the local global agent install folder, and the local Gemini Antigravity install folder. The folder name and the `name:` field in the SKILL.md frontmatter must match. A mismatch causes the skill to disappear from tooling or show stale instructions.

A sync mismatch means one side runs a stale version, which leads to confusing eval results and wasted iterations.

After the source copy passes its deterministic tests, SHA-256 identity across the repo and all three local installs is sufficient installation verification. Do not rerun the same deterministic suites from a hash-identical installed copy; that duplicates time, compute, and token use without adding evidence. Run an installed-copy test only when install-path resolution, loader behavior, permissions, or an actual hash mismatch is the subject of the test.

## Skill Directory Structure

Every skill follows this layout:

```
skills/<name>/
├── SKILL.md              # Required — the skill definition (loaded by Claude)
├── FORMS.md              # Optional — structured form fields for parameter collection
├── assets/               # Optional — file templates, fonts, icons used in output
│   └── <variant>/        # Group by variant when a skill supports multiple (e.g. library/, app/)
├── scripts/              # Optional — executable code (Python, Bash, etc.)
├── references/           # Optional — detailed reference docs the agent consults during generation
└── evals/                # Required for repo-managed skills — per-skill eval prompts and expectations
    └── files/            # Optional — input fixtures referenced by evals/evals.json files[]
```

- `SKILL.md` is the entry point — it contains the workflow, conventions, and step-by-step instructions
- `assets/` holds file templates, fonts, icons, and other static content used in output (the agent reads and substitutes placeholders)
- `references/` holds detailed specs that `SKILL.md` references but are too long to inline
- `evals/` holds the per-skill `evals.json` definitions used to verify that the skill still works after changes
- `evals/files/` holds optional skill-local fixture inputs referenced by `evals/evals.json` when a benchmark needs attached source material

## Template Files Are Literal

Asset files in `assets/` are **not** processed by a templating engine. They contain real file content with placeholder values (e.g. `{ProjectName}`, `{TargetFramework}`) that the agent must read, understand, and substitute during generation. Agents should never copy asset files blindly — always read the content and adapt it to the user's specific parameters.

## Prefer Dynamic Defaults

When a skill needs time-sensitive or environment-sensitive values, prefer computing them from a reliable source instead of hardcoding them into prompts, defaults, or examples.

- Prefer repo state, git metadata, official APIs, or vendor-maintained machine-readable feeds over date-stamped literals
- Use hardcoded fallback examples only when a dynamic source is unavailable or would add unreasonable complexity
- When a dynamic default exists, describe both the source and the fallback behavior in `FORMS.md` / `SKILL.md`
- If a value changes over time (supported frameworks, current versions, generated paths, repo-derived names), assume hardcoding will drift and design for refreshable computation

## Executable Tooling Standards

These standards apply to every first-party executable in this repository and in its distributed skills: validators, generators, verifiers, audit and update runners, test drivers, CI logic and other bundled tools. They are permanent requirements.

### .NET first

- First-party executable automation is implemented in C# on .NET. Do not add new PowerShell or Python implementations; the existing ones are being migrated.
- Distributed skill tools are single file-based apps inside the skill (`dotnet run --file`), so every skill stays self-contained. Repository infrastructure lives in the `tooling/` solution, with central package management and the Codebelt test conventions. Its `Directory.Build.props`, `Directory.Packages.props` and `global.json` stay inside `tooling/`, because root-level MSBuild files would become ambient configuration for every skill app and eval fixture.
- Agentic's own tools target .NET 10 (LTS) and roll forward to newer major runtimes, so that a machine with only .NET 11 (STS) can run them: file-based apps declare `#:property TargetFramework=net10.0` together with `#:property RollForward=Major`, and `tooling/Directory.Build.props` sets `RollForward`. This governs Agentic's tooling only; it never narrows the target frameworks of projects that skills create or modify.
- Code that several skills need is vendored into each of them from one canonical source and checked for drift deterministically. Reuse the established process and ownership code, and consolidate only responsibilities that more than one tool demonstrably needs; do not build a generic framework ahead of its consumers.
- Exceptions are explicit and recorded: unmodified third-party code such as Anthropic's `skill-creator` and its runtime dependencies, browser-native JavaScript, minimal platform-required command sequences and declarative configuration, and historical evaluation packages, which keep the toolchain they were prepared with.

### Local Shell Execution

Agents may use any appropriate local shell. When using PowerShell syntax or executing a `.ps1` script locally, use PowerShell 7+ through `pwsh`; never invoke `powershell` or `powershell.exe`. This does not prescribe GitHub Actions shell choices.

### Process lifecycle

- Own the whole process tree. On Windows, create the child suspended and assign it to a Job Object before it runs (`scripts/eval-runners/windows-owned-process.cs`); elsewhere, kill it as a tree. Timeouts and cancellation terminate the whole tree, and a timeout is a failure, never a pass.
- Drain stdout and stderr concurrently, bound the wait for the pipes after the process exits, and report descendants that outlive it.
- Give each run its own temporary directory, keep diagnostics when an operation fails, and report a deterministic terminal state.

### Observability

Every potentially long-running operation reports what it is doing, truthfully, while it runs.

- **Streams.** stdout carries only the established machine-readable result (`--json`, `--summary-json`, a result path). Progress, heartbeats and diagnostics go to stderr as append-only plain text, flushed promptly, without cursor movement, colour or other ANSI sequences.
- **Shape.** A `[START]` line as soon as the tool's own code runs, naming the operation and its scope; `[PROGRESS]` lines with known totals and completed, failed and active counts; a terminal `[COMPLETE]` or `[FAILED]` line with duration and the relevant diagnostics. Every line carries the elapsed time.
- **Heartbeats.** When no substantive event has occurred, a `[HEARTBEAT]` line about every 10 seconds (configurable) names the active work and its elapsed time. Heartbeats run on a timer, not on work-item completion, so a long silent build still produces them. A heartbeat states liveness, not progress, and never implies that work advanced.
- **Honesty.** Never fabricate percentages or completion estimates, and never print credentials or secrets.
- **Hosts that buffer output.** A long-running tool also writes a small JSON progress file, atomically: correlated to the operation (operation id and process id), with the time after which a `running` snapshot counts as stale, and a truthful terminal state once the outcome is known.
- **Options.** `--quiet` reduces stderr to warnings and the terminal line; `--no-heartbeat` turns heartbeats off. Neither changes stdout.
- Observability works out of the box: no daemon, server, database, collector or subscription.

### Performance and concurrency

- Remove unnecessary work before parallelizing what remains.
- Run independent work items with bounded concurrency: CPU-aware defaults with a hard upper bound, configurable (for example `--max-parallel`), and conservative, separate limits for heavy shared resources such as Docker or external APIs. Choose defaults from measurements; more parallelism is not automatically faster.
- Isolate per-worker temporary files and logs, aggregate results deterministically, and write shared outputs atomically (temporary file and rename), preserving the last good state on failure.

### File-based apps

A file-based app (`dotnet run --file <app>.cs`) evaluates the SDK, restore and MSBuild on every call. When the app is already built that costs a fraction of a second; the first build of a path costs seconds.

- Test code that invokes the same file-based app repeatedly builds it once and executes the built assembly. Until those drivers move to .NET, that is `scripts/file-based-app.ps1` (`Get-FileBasedAppCommand`): it caches the build artifact by source hash and SDK version under the user temp directory, never caches a validation result, and falls back to `dotnet run --file` when it cannot prepare a build, so behavior is never worse than the direct path, only slower. .NET code, including the xUnit tests, uses `FileBasedAppBuild` in `tooling/src/Agentic.Tooling`, which applies the same input rule and otherwise defers to MSBuild's incremental build.
- Independent work items inside a validation suite run through `agentic-tooling run-parallel` (bounded concurrency, process-tree ownership, per-item timeouts, logs and progress), not through PowerShell jobs or `ForEach-Object -Parallel`. A caller keeps only a minimal adapter that describes the items and reads `results.json`; `scripts/agentic-tooling.ps1` builds the tool when its inputs changed.
- Do not reintroduce per-call `dotnet run --file` in a deterministic suite. Measure the suite end to end before and after any change to how it invokes a file-based app.

### Measurement

Measure a change to how a tool executes with the repository harness (`agentic-tooling measure` in `tooling/src/Agentic.Tooling`) before and after, on identical workloads, and report the median, the range and the sample count. Investigate every material regression; a regression that cannot be explained needs explicit maintainer acceptance. Report maintainer-facing (test and CI) and consumer-facing results separately. For test suites, record cold and warm durations, test execution time apart from compilation and restore, process counts, the slowest tests or scenarios, total suite duration, and CI duration with its remaining timeout headroom. Workload files and results of one investigation are working files (see [Scratch File Isolation](#scratch-file-isolation)).

### Tests

Cover each tool's bounded parallel execution, cache reuse where it applies, clean stdout and append-only stderr progress, heartbeats, cancellation and timeout in its deterministic tests. Preserve the contracts being verified, not the mechanism an earlier test used to verify them.

### Fast tests by design

Test execution performance is a permanent engineering requirement, not an optional optimization. Migrating a test suite to another language never means reproducing its inefficient patterns there.

- Ordinary unit tests execute in milliseconds and normally complete within one second. Lightweight integration tests normally complete within a few seconds. A focused deterministic regression suite targets a few seconds of execution after compilation.
- A test that runs longer than 30 seconds needs a concrete justification based on the integration or end-to-end boundary it actually exercises. A slow test is engineering debt unless its cost is intrinsic to the behavior it verifies.
- These are engineering targets, not per-test stopwatch assertions. Measure test execution separately from compilation, restore, environment preparation and orchestration, and also measure the complete developer feedback loop (see [Measurement](#measurement)).
- A material test-performance regression is a blocking regression: correct it or obtain explicit maintainer acceptance. Never increase timeouts, delete meaningful coverage, weaken assertions, hide slow tests or move required tests out of mandatory CI to get a green result. A genuine exception needs measured evidence and maintainer acceptance.

**Architecture.** Repository-maintained tests are conventional xUnit v3 projects on Microsoft.Testing.Platform that follow the Codebelt testing conventions, inside the `tooling/` solution. Add another project only where isolation or a compilation boundary warrants it, and never build a custom test framework or runner where the .NET ecosystem already provides the capability.

- Exercise deterministic business logic directly in-process, with parameterized tests, isolated fixtures, appropriate shared setup and bounded parallel execution.
- Reserve out-of-process tests for behavior that genuinely needs a process boundary: command-line argument handling and exit codes, the stdout and stderr contracts, process ownership, cancellation and timeout, runtime compatibility, actual external-tool integration, and representative end-to-end consumer workflows. Keep meaningful black-box command-line coverage of every distributed tool, but do not launch an executable for every behavioral permutation.
- Classify a test by the boundary it actually verifies, not by the skill it belongs to; a skill's regression suite is not black-box integration testing as a whole.
- Distributed tools stay self-contained file-based apps; their repository tests need not be file-based apps. Where needed, separate command-line composition from testable C# with the existing source-inclusion mechanisms (`#:include` in the app, `<Compile Include>` in the test project) or an appropriately scoped project. Never maintain a second production implementation for tests.

**Eliminate unnecessary work.**

- Do not launch an external process to test logic that can be invoked directly.
- Do not restore or build an application repeatedly within a test suite: build once and reuse the exact compiled artifact. Avoid repeated file-based app evaluation, SDK discovery, script compilation, temporary project creation and serialization round-trips.
- Avoid real network services when deterministic local fixtures are sufficient.
- Avoid arbitrary sleeps. Use synchronization primitives, controllable clocks, readiness signals and bounded waits; use real time only to test an actual timing or process-lifecycle boundary.
- Run independent tests and validation workloads concurrently with resource-aware bounds; never parallelize unsafe shared mutations merely to improve timing.
- Cache build artifacts and immutable setup where appropriate, never test outcomes.

These standards change nothing in the [AI/LLM Evaluation Automation Prohibition](#aillm-evaluation-automation-prohibition): no tool, test or CI step invokes a model.

## Scaffold Invariants

For repo-managed .NET scaffolding skills, preserve semantic versioning infrastructure unless you are replacing it end-to-end in the same change.

- App and library scaffolds rely on `MinVer` for versioning from git tags
- Do not remove `MinVer`, its package version, or its MSBuild hooks from scaffold templates unless a complete replacement workflow is implemented and validated in the same change
- Preserve the user-facing solution/product name in `PascalCase` for generated solution filenames such as `.slnx`; do not silently lowercase the solution filename
- Only derive lowercase values for fields that explicitly require them, such as repo slugs, package feeds, or Docker/image-style identifiers

## Commit Discipline

When committing changes to this repo, group by technology and logical purpose — don't mix unrelated changes. For example:

- Skill instruction changes (`SKILL.md`) get their own commit
- Template files (`.csproj`, `.yml`, `.cs`) get their own commit(s)
- Documentation updates (`README.md`, `CONTRIBUTING.md`) get their own commit

## Markdown Prose Formatting

Do not hard-wrap prose to a fixed column width. Keep paragraphs and Markdown list items on continuous natural lines regardless of their length. Do not insert line breaks merely to satisfy 80, 100, 120, or any other column-width limit; rely on editor soft wrapping for visual presentation. Insert physical line breaks only where Markdown structure requires them, such as between paragraphs, headings, list items, code blocks, and tables. When modifying existing Markdown, remove unnecessary hard wrapping from the prose you touch.

**Why:** Natural paragraphs and list items are easier to read and edit, and they render consistently across Markdown viewers. Arbitrary line breaks create maintenance friction and noisy diffs.

## README Sync

After modifying any skill (`SKILL.md`, `FORMS.md`) or repo-level config (`AGENTS.md`), **always update `README.md` before considering the task done**. This is a mandatory gate — not a nice-to-have. The README's "Available Skills" table, install examples, and "Why" sections must reflect the current state of all skills. A new skill without a README entry is incomplete work.

## Completion and Progress Reporting

### Blocking Completion Gates

When repository guidance, an active skill, or a conversation summary identifies required follow-up work as pending, critical, blocking, or equivalent, treat those items as the active completion checklist for the current task rather than as background context. Do not call `task_complete`, describe the task as complete, or claim verification succeeded until every blocking item has either run successfully or been reported with the exact command, exit code, and remaining blocker.

Before any completion message, reread the skill instructions and the current conversation summary's pending-task or blocker sections. If either one names a required script, validator, or maintenance step, that step is a hard gate, not optional polish.

For script-backed workflows, creating or editing files is not enough on its own. If a skill requires deterministic maintenance or verification commands, run them before completion and report their concrete outcome. For `dotnet-docfx-digest`, `scripts/agents.cs` and `scripts/docfx.cs --build-api-model --validate-samples --verify-docfx-build` are blocking completion gates whenever the skill or task summary says they are required.

When a repo-managed skill was edited, `scripts/sync-skill-install.ps1` runs last, because every other step can still change a file. Report its actual output; an earlier run in the same session satisfies neither. If the user explicitly requested an eval, prepare the package before handing it over as described in [Optional eval preparation](#optional-eval-preparation), but do not treat that preparation as a completion gate. See [Local Install Sync](#local-install-sync).

### Reporting long-running work

- Run long operations so their feedback can be read while they execute. When the host shows a foreground command's output only after it exits, run the command in the background and read its stderr log or progress file.
- Treat heartbeats as liveness. A silent child process is not evidence of failure, and a healthy operation is not stopped merely because it takes time. A stale progress file, a timeout or a `[FAILED]` line is evidence; report it promptly.
- Never report completion before the operation's terminal result exists and has been checked.

### Status Update Hygiene

Interim progress updates should describe user-relevant progress, evidence, blockers, and next steps. Do not narrate runner internals, sandbox mechanics, approved command paths, or retry plumbing unless that detail affects user approval, reproducibility, validation, or the final outcome.

- Say what changed in the task state, not how the host executed the command
- Mention tool/runtime failures only when they block progress, require approval, or change the planned validation
- Prefer concise phrasing such as "The first read attempt failed before returning file content; I'm retrying and will report only if that changes the result"

## User Input UX

When a skill collects parameters from the user, define the form in a dedicated `FORMS.md` file (Level 3 resource) rather than inlining field definitions in `SKILL.md`. This separates form structure from workflow logic and gives agents a parseable format to present fields correctly.

Native input widgets are a **host/runtime feature**, not a guaranteed model capability. Treat them as an enhancement, not a dependency.

- Skills must remain fully usable whether the host renders native fields or not
- When native fields are unavailable, the agent must follow a deterministic plain-text fallback defined in `FORMS.md` instead of improvising the interaction
- The fallback path must preserve the same field order, defaults, recommended choices, and final confirmation flow as the native-field path
- Do not switch interaction styles mid-collection unless the host explicitly upgrades from plain text to native controls
- Favor consistency and low-friction UX over conversational variety during parameter collection

`FORMS.md` defines each field with:
- **type** — `text`, `single-choice`, or `multi-choice`
- **prompt** — the question to ask
- **choices** — options for choice types
- **default** — pre-filled value (mark as Recommended)
- **required** — whether the field is mandatory

Presentation rules (enforced in every `FORMS.md`):
- Ask one field at a time — never bundle multiple questions
- Use selectable choices for `single-choice` and `multi-choice` fields — not free text
- When a default exists, present it first and append "(Recommended)"
- For `text` fields with a computed default, offer the computed value as a selectable choice alongside free text
- After all fields are collected, present a summary and ask for confirmation

This applies to all skills that collect user input, not just scaffolding skills.

## Skill Authoring

Skills MUST follow the Agent Skills specification and remain compatible with Anthropic's skill guidance. Repository conventions below may intentionally be stricter than the specification.

### Structure

```text
skill-name/
├── SKILL.md       # Required
├── scripts/       # Optional executable automation
├── references/    # Optional supporting documentation
└── assets/        # Optional templates and output resources
```

- `SKILL.md` MUST use that exact case-sensitive name.
- Skill folders MUST use kebab-case.
- Frontmatter `name` MUST match the folder name.
- Do NOT place `README.md` inside a skill folder. Put skill documentation in `SKILL.md` or `references/`.
- Keep `SKILL.md` focused. Move detailed or rarely needed material to `references/`.
- Keep `SKILL.md` below 5,000 words.

### Progressive Disclosure

Design every skill around three levels of context:

1. **Metadata:** `name` and `description` are available before activation.
2. **Instructions:** the `SKILL.md` body is loaded when the skill is selected.
3. **Resources:** scripts, references, and assets are loaded or used only when needed.

Minimize content at earlier levels. Do not put instructions into metadata merely to advertise skill capabilities.

### Frontmatter

```yaml
---
name: skill-name
description: Use when ...
---
```

Required:

- `name`: 1-64 characters, lowercase alphanumeric characters and hyphens only; MUST match the skill directory.
- `description`: 1-1024 characters and MUST communicate both what the skill is for and when it should activate.

Optional fields such as `license`, `compatibility`, `metadata`, and supported tool restrictions MAY be used when they provide meaningful runtime or distribution information.

### Description Is a Trigger

Treat `description` as **activation metadata, not documentation**.

- SHOULD begin with trigger-oriented language such as `Use when...`.
- SHOULD describe **user intent**, not the skill's implementation.
- SHOULD stay at or below a **300-character soft ceiling**.
- MAY be shorter than 150 characters when that is sufficient. Never pad a description to meet a minimum length.
- MAY exceed 300 characters only when additional wording materially improves trigger precision or recall.
- MUST remain within the 1024-character specification limit.
- SHOULD include distinctive tasks, artifacts, technologies, file types, or domain terms that help discriminate the skill from others.
- SHOULD cover natural paraphrases conceptually rather than stuffing exact trigger phrases or keywords.
- SHOULD add exclusions only when needed to prevent realistic near-miss or overlapping skills from triggering.
- MUST NOT summarize workflows, scripts, implementation details, references, rationale, or every capability of the skill.
- MUST NOT broaden the description merely to advertise functionality.

Prefer:

```yaml
description: Use when creating or refactoring .NET tests that require deterministic remote or containerized execution across supported test harnesses.
```

Avoid:

```yaml
description: Provides comprehensive guidance, scripts, configuration options, troubleshooting procedures, and best practices for running .NET tests remotely using containers and multiple supported test harnesses.
```

Optimize for **trigger precision and recall per character**, not descriptive completeness.

### Instructions

Inside `SKILL.md`:

- Make instructions specific, actionable, and ordered where sequencing matters.
- Put critical constraints near the top.
- Include error handling where failures are predictable.
- Use validation and refinement loops where output quality benefits from iteration.
- Prefer deterministic scripts for repeatable or critical validation rather than lengthy natural-language procedures.
- Prefer values discoverable from the repository, environment, or authoritative machine-readable sources over hardcoded defaults.
- Keep detailed reference material out of the main instruction path.

### Validation

Before shipping or materially changing a skill, verify that it:

- triggers for obvious relevant requests;
- triggers for realistic paraphrases and implicit intent;
- does not trigger for realistic near-miss requests;
- behaves correctly after activation;
- improves the intended outcome compared with not using the skill.

When optimizing a description, test both **should-trigger** and **should-not-trigger** cases. Prefer measured trigger behavior over arbitrary description length, and avoid tailoring descriptions to individual evaluation phrases.

## Karpathy Rules

Behavioral guidelines to reduce common LLM coding mistakes. Merge with project-specific instructions as needed.

### 1. Think Before Coding

**Don't assume. Don't hide confusion. Surface tradeoffs.**

Before implementing:
- State your assumptions explicitly. If uncertain, ask.
- If multiple interpretations exist, present them - don't pick silently.
- If a simpler approach exists, say so. Push back when warranted.
- If something is unclear, stop. Name what's confusing. Ask.
- When the root cause is uncertain, do not present hypotheses as facts. State the uncertainty explicitly and ask whether to investigate before applying a fix.

### 2. Simplicity First

**Minimum code that solves the problem. Nothing speculative.**

- No features beyond what was asked.
- No abstractions for single-use code.
- No "flexibility" or "configurability" that wasn't requested.
- No error handling for impossible scenarios.
- If you write 200 lines and it could be 50, rewrite it.

Ask yourself: "Would a senior engineer say this is overcomplicated?" If yes, simplify.

### 3. Surgical Changes

**Touch only what you must. Clean up only your own mess.**

When editing existing code:
- Don't "improve" adjacent code, comments, or formatting.
- Don't refactor things that aren't broken.
- Match existing style, even if you'd do it differently.
- If you notice unrelated dead code, mention it - don't delete it.

When your changes create orphans:
- Remove imports/variables/functions that YOUR changes made unused.
- Don't remove pre-existing dead code unless asked.

The test: Every changed line should trace directly to the user's request.

### 4. Goal-Driven Execution

**Define success criteria. Loop until verified.**

Transform tasks into verifiable goals:
- "Add validation" → "Write tests for invalid inputs, then make them pass"
- "Fix the bug" → "Write a test that reproduces it, then make it pass"
- "Refactor X" → "Ensure tests pass before and after"

For multi-step tasks, state a brief plan:
```
1. [Step] → verify: [check]
2. [Step] → verify: [check]
3. [Step] → verify: [check]
```

Strong success criteria let you loop independently. Weak criteria ("make it work") require constant clarification.
