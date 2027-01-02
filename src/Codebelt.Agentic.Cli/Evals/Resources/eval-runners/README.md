# Eval Runner protocol

## Evaluation prerequisites and skill exposure

An eval can declare a `prerequisites` object in `evals/evals.json`. Omit it for cases that need no readiness probes. The preparer provisions declared files once per case and copies them into both arms before staging the candidate separately.

- `executables` lists application names to resolve onto the controlled PATH. `probes` give an `id`, a `command` argument array starting with a declared executable, an optional `outputPattern`, and an optional `timeoutMs`. Arguments can use `{run}` for the projected run root. These are trusted repository-authored commands. Use probes for SDK versions, runtimes, service connectivity, and any required network access.
- `skills` names complementary skills from this repository. The staged files are identical in both arms and their hashes are checked before execution. For a case with complementary skills the candidate sits beside them in the candidate arm, so it can resolve sibling tools without using a global skill installation.
- `downloads` pins an HTTPS asset with `url`, `file`, and `sha256`. `dotnetTools` reuses a matching executable or installs the declared package and version into the isolated tool directory. `restore` defines a target `framework` and optional exact package `id` and `version` pairs for NuGet restore and deterministic `.NET` build readiness probes.
- `repository` specifies an HTTPS Git `url`, a full `commit`, and a child `directory` of the working tree. Both arms get independent detached checkouts. Preparation checks HEAD, records the fixture hash, and adds a HEAD probe.

Preparation validates declarations and hashes shared staged inputs, including run-local tools and restore projects. Phase 1 preflight verifies executable discovery, pinned tool versions, staged input hashes, and declared probe results on the execution host. The runner repeats the probes in the actual projection before the first model turn so restore and build outputs are available there.

Codex App Server uses `command/exec` with an empty authentication home and an explicit child shell environment. Claude Code, OpenCode, and Codex CLI compatibility use runner-owned processes with the projected working directory and isolated tool environment. OpenCode and Codex CLI compatibility also apply the selected filesystem sandbox to those processes. Readiness evidence records the transport separately from native session and isolation evidence. Probes run without provider credentials, ambient shell profiles, or access paths to the grading inputs. Only repository-authored deterministic engineering commands belong in declarations.

A readiness failure reports the prerequisite, attempted command, exit status, observed diagnostic, and remediation under `readiness`. Phase 1 identifies affected eval IDs and starts workers only after every arm passes preflight.

Preparation defaults to `--skill-exposure entrypoint`. Each candidate receives its entry-point instructions and a path to its staged skill tree. The model can read supporting files selectively. `--skill-exposure full-inline` embeds referenced text resources up to `--max-inline-bytes`. The manifest and benchmark record the exposure mode. Codex execution evidence also records successful shell commands that name supporting references and return output. Reads via tools or commands that cannot identify an individual file are unmeasured.

## Native worker orchestration

The fresh evaluator uses this topology:

```text
Eval Orchestrator
    |
    +-- Eval Worker -> one eval arm
    +-- Eval Worker -> one eval arm
    +-- Eval Worker -> one eval arm
    +-- ...
```

The Eval Orchestrator observes the phase boundary and does not execute an eval
arm in its own model context. Each descriptor declares
`delegation.dispatch_owner`: `orchestrator` means the orchestrator creates the
declared native subagent/task, while `runner` means the orchestrator starts the
runner-owned native execution surface directly. One arm equals one fresh
native Eval Worker and one model-backed execution. A runner-owned process or
thread is that worker; it must not be nested inside an outer model session.

The package runner's deterministic orchestration plan creates one worker envelope per exact manifest arm, keeps unrelated arms dependency-free, exposes at most the requested `execution-profile.json.concurrency` active slots, and leaves a capacity rejection pending without incrementing the eval attempt count. Independent arms must use at least two active slots when the requested concurrency and harness capacity permit it. The concurrency gate rejects a serial run that has no explicit capacity-limit evidence; `eval-runner bridge --require-parallel-dispatch` applies that gate before completion. It contains no harness-specific concurrency ceiling. The native-delegation gate fails closed: an unavailable/unsupported native mechanism cannot fall back to parent execution, while a conditional mechanism may dispatch only when terminal evidence will be checked. The dispatch owner is part of the same descriptor/preflight contract, so generic orchestration does not infer it from a runner name.

For `delegation.dispatch_owner=runner`, the fresh evaluator invokes the package-local `eval-runner fanout --iteration <directory>` exactly once as a foreground Phase 1 command and sets the caller shell/tool timeout to at least the package-computed allowance. It returns one terminal JSON summary. After an interruption or caller timeout, a package without a valid `execution-freeze.json` requires a fresh iteration.

The foreground fan-out reads the manifest/profile, resolves the runner and descriptor, requires
`delegation.dispatch_owner=runner`, preflights every pending manifest run, and
validates the native delegation contract for every preflight result. Any
incompatible preflight produces a concise machine-readable summary, starts zero
`execute` processes, and exits non-zero. Preflight has its own deterministic
120-second model-free capability-probe timeout; it does not inherit the model
execution timeout. Only after every preflight passes does
it use the exact orchestration-plan worker IDs and manifest-declared
execution-result paths, start runner-owned `execute` processes concurrently,
redirect each process's single JSON stdout directly to its declared path,
register the runner-produced session/result once, persist
`orchestration-state.json`, and enforce the parallel-dispatch gate. Child
processes are headless isolation boundaries: they start through
the C# process helper with `CreateNoWindow` so no per-child console window
appears on Windows, and a freed slot is refilled as soon as ANY child completes
(not only the oldest), so a slow eval execution never blocks a faster sibling.
The foreground helper is not called by preparation, validation, CI, hooks, or
automatic completion gates.
Behavioral evaluation for Claude Code, Codex, and OpenCode is runner-owned:
each declares `delegation.dispatch_owner=runner`, is driven by
the one foreground Phase 1 fan-out, and produces its own terminal
`execution-result.json`. The orchestrator-owned envelope and `eval-runner record-native-result` remain available for any runner that still declares `dispatch_owner=orchestrator` (for example the deterministic conformance fake).

Phase 1 closes with `execution-freeze.json`. The shared freeze records the exact
manifest arm paths, runner/harness/model/session identity, terminal status, and
SHA-256 hashes for every raw `execution-result.json` and every referenced
transcript/event artifact. `eval-runner bridge`, grading, and reporting must validate that ledger; none of them can replace it or bless changed bytes.
If a raw result or referenced artifact changes, the package is corrupted and
requires a fresh Phase 1 execution.

The eval runner uses the same `orchestration-state.json` fingerprint when creating and verifying a freeze. `eval-runner freeze --iteration <directory>` closes an orchestrator-owned Phase 1. `eval-runner fanout` closes runner-owned Phase 1 directly. `eval-runner verify-freeze --iteration <directory> [--require-orchestration-state]` verifies the freeze and prints the Phase 1 aggregate.

The normal post-execution boundary is deterministic: `eval-runner grade --iteration <directory>` grades every bridged arm in a fresh session of the package's own runner and model and writes only the package-root `grading.json` artifact (`codebeltnet/agentic/eval-grading/1`) with exact assertion identities and `passed`/`evidence` decisions. It holds `grading.lock` meanwhile, so a second `grade` of the same iteration stops before it starts a session.

Each arm is one grading operation, and a failure stays within it:

| Outcome | Handling |
| --- | --- |
| A valid response, also one with failed assertions | Saved at once in `grading-decisions/<eval>-<configuration>.json`. Never graded again. |
| A malformed or incomplete response | Kept in `grading-decisions/rejected/`, at most 16 KiB of it, and retried once in a fresh session of the same profile. |
| `timed_out`, `session_failed`, `infrastructure_failure` or `session_evidence_invalid` | Reported and not retried. |
| Cancellation | Stops every operation. Decisions that were already saved stay. |

While an operation is open, `grade` exits nonzero, names the open operations and writes no `grading.json`, so nothing is aggregated. Running it again grades only those operations. A saved decision is reused only while the manifest, profile, freeze, case definition and grader prompt that it was made for are unchanged; otherwise `grade` refuses and keeps it. `skill-evaluations resume --iteration <directory>` does the same for an evaluation that `skill-evaluations run` started, and then finalizes it. Neither ever starts a worker.

`manifest.json` records the `Codebelt.Agentic.Cli` under evaluation in `agentic_cli`: its version, the build that it reports, `development` or `published`, the source fingerprint of a development build, the SHA-256 of the package, and whether it came from a checkout or is the acquired package that ran the command. Preparation runs the tool once in a scratch copy of a worker home and fails when another build answers. Before the first session, `fanout` checks the staged package of every candidate, and that no baseline has one. Runners record which packages the isolated home acquired, and how many commands named the tool where the harness exposes commands. Before grading, a candidate that ran another build, or a baseline that ran the development build, fails the evaluation. `finalize` reports the result in `agentic_cli.status`: `resolved` is evidence that candidates ran the intended build, `available` only that it was offered, and `unobserved` and `unrecorded` are no evidence. Each case also has a `definition_hash` over its prompt, expected output, assertions, turns and deliverables; compare scores of a case across iterations only when it, `fixture_hash` and the profile agree.

`eval-runner grading apply` projects those decisions onto canonical `result.json` files and verifies that every non-grading field is unchanged. `eval-runner finalize` then validates the freeze, bridge, canonical results, and complete grading, invokes the existing report adapter, and fails unless `report.html`, `skill-creator-report.html`, `benchmark.json`, and `benchmark.md` are all non-empty. A prose success message cannot substitute for its JSON success summary.

The delegation contract has three distinct evidence levels:

```text
descriptor        advertised harness capability
preflight         locally observable readiness
terminal evidence proof for the actual delegated Eval Worker
```

Descriptor fields describe a possible native mechanism; they do not prove an
individual child. Preflight may prove that the installed API, plugin, or CLI
surface is present, but child-specific model, cwd, HOME/config, fresh-session,
prompt, exclusion, and result facts remain `conditional` until terminal
evidence arrives. A worker is accepted only when `evidence.delegation` proves
the requested model, exact arm identity, exact run working directory, exact
isolated home/config boundary, prompt hash/fidelity, terminal capture, paired
arm/grading exclusion, fresh worker/session identity, and exactly one model
execution. Missing or mismatched evidence makes the arm `incompatible`; it is
never a reason to invoke the parent or a different transport.

For `dispatch_owner=orchestrator`, the harness-native transport returns a
terminal envelope with schema `codebeltnet/agentic/eval-native-worker-result/1`.
The envelope declares `capture.source = harness_native_transport`,
`capture.terminal = true`, and `capture.worker_authored = false`; the model
worker's answer is data inside the envelope, never its author. The
orchestrator preserves that envelope and invokes `eval-runner record-native-result`.
For `dispatch_owner=runner`, the runner's one-arm native execution surface
produces the canonical `execution-result.json` directly; the orchestrator does
not invoke the recorder, manufacture an envelope, or copy assistant text into
transport evidence. In both modes, transport-owned timestamps, identity,
isolation observations, prompt fidelity, terminal completion, and a hashed raw
transcript/event artifact are mandatory. A parent-created summary or repaired
result is incompatible. Native bridging also checks the result's runner
identity, the descriptor's exact delegation mechanism, and the hashed artifact.
An `incompatible` arm is diagnostic-only: it is never gradeable and fails the
completion/benchmark gate.

The descriptor's `delegation` object records the dispatch owner, native mechanism, worker role,
advertised full-capability/model-lock/working-directory/result-capture
properties, harness-authoritative capacity, and the invariant
`nested_model_execution = false`. The direct `execute` process surface is the
runner-owned native worker surface when `dispatch_owner=runner`; for
orchestrator-owned runners it remains a compatibility/conformance surface and
must not be invoked inside the native subagent.

Native delegation mechanisms use full harness operational permission inside each isolated eval boundary. That permission lets the evaluated agent perform ordinary engineering work without interactive prompts. It is separate from eval isolation: fresh session/process identity, isolated harness home/config, exact model lock, correct working directory, baseline skill exclusion, with-skill candidate exposure, prompt fidelity, and terminal evidence remain mandatory.

Operational permission, native skill isolation, and filesystem isolation are distinct. Operational permission is full inside the behavioral eval (`dangerFullAccess`/`danger-full-access`) so normal engineering work can proceed. Native skill isolation suppresses native skill catalogue injection, disables the evaluated candidate in the native registry when the harness exposes such a registry, verifies the effective candidate state before model execution, and fails closed when structured runtime evidence shows ambient native skill access outside the staged eval boundary. Filesystem isolation is `pragmatic` on native Windows unless an outer hard sandbox is actually proven; the runner does not claim that a native Windows worker cannot access the rest of the host filesystem. Hard filesystem confinement is an optional outer capability supplied by `bwrap`, `sandbox-exec`, or another already-supported platform mechanism; it raises isolation confidence to `strict` when proven, and otherwise the run reports `pragmatic` isolation without downgrading valid mandatory controls.

Native delegation mechanisms:

- Claude Code (Codebelt Reference): runner-owned headless transport, the same native non-interactive surface Anthropic's `skill-creator` uses for its own `claude -p` runs. The runner starts one fresh `claude -p --output-format stream-json --verbose` process per arm with the prompt on stdin, `--model <full-id>`, `--effort <level>` when the profile sets one, a runner-assigned `--session-id`, `--permission-mode bypassPermissions` (full operational permission inside the eval boundary), `--safe-mode`, `--setting-sources project,local`, and `--strict-mcp-config`. The eval is meant to run inside the harness: every arm authenticates with the Claude Code login of the delegated evaluator (its own Claude configuration directory), so nothing has to be exported, and documented environment credentials are only passed through when that harness was itself started with one. `--safe-mode` disables everything that login carries besides auth and model selection: `CLAUDE.md` (including ancestor discovery), user and project skills, plugins, hooks, MCP servers, agents, and output styles; `--setting-sources project,local` additionally excludes user settings. Each arm runs from a fresh physical projection of its `repo/`, `home/`, and staged `skill/` outside the source repository and the prepared run, so its per-project session state starts empty, and the runner deletes that state with the model-free `claude purge <projection> --yes` afterwards, recording the outcome. HOME, TEMP, and the tool environment stay isolated per arm, and `CLAUDE_CODE_SUBAGENT_MODEL` pins any subagent to the requested model. No native skill is installed in either arm: the with_skill candidate reaches the session only through its inlined entry point and staged `skill/<name>/` copy. Terminal evidence comes from Claude Code's own events: the `system/init` event must report the exact requested model, the projected cwd, and the assigned session id; neither arm's native catalogue may list the candidate or any skill installed in the harness user's `skills/` directory (this repository syncs its skills there); every assistant message must report the requested model; and the `result` event supplies the final response, token buckets, and `total_cost_usd`. Scripted turns continue the exact session with `--resume <session-id>`; `--continue`, `--fork-session`, and `--fallback-model` are never used. Filesystem isolation is pragmatic. Claude Code subagents remain a harness capability inside an arm, never the benchmark transport.
- Codex: the installed CLI's runner-owned app-server child-session surface, `skills/list(forceReload=true)` before `thread/start`, then `thread/start` followed by `turn/start`, with supplemental post-completion `thread/read` when available, and the arm's `cwd`, selected model, and ephemeral/fresh session settings. The schema/feature probe is preflight readiness only; terminal evidence must prove the actual thread. Every Codex eval session passes session-level `-c` controls that set `skills.include_instructions=false` and disable the evaluated `candidateSkillName` through `skills.config`. The app-server path does not read back the effective `skills.include_instructions` value: the session control is defense in depth, recorded as `include_instructions_verification_method: defense_in_depth_session_config` with `include_instructions_effective: null`, and the authoritative check is `skills/list`, accepted only when the candidate is either absent or every matching native entry is disabled. The compatibility `codex exec` path uses the same session controls and additionally verifies model-visible suppression with `debug prompt-input` before it can start `codex exec`. Subscription auth uses a temporary auth-only `CODEX_HOME` containing only `auth.json`; that excludes copied ambient config but is not, by itself, candidate-skill exclusion proof. The runner physically projects only the arm's `repo/`, `home/`, and candidate `skill/` outside the source-repository ancestor chain, does not copy ambient config, skills, agents, sessions, memories, plugins, MCP configuration, or AGENTS.md, and removes the projection/home in `finally`. `model/rerouted`, instruction sources outside that physical arm boundary, an enabled native candidate entry, unproven native catalogue suppression, unavailable runtime path-bearing evidence, or observed access to an ambient native skill path outside the staged with-skill copy is incompatible. `turn/start` requests `approvalPolicy=never` with `sandboxPolicy.type=dangerFullAccess`; the compatibility `codex exec` path uses `--ask-for-approval never --sandbox danger-full-access`. Do not wrap a native Codex app-server worker in another Codex subagent.
- OpenCode: runner-owned behavioral transport. The runner starts one fresh
  OpenCode session per eval execution (`opencode run --format json --auto
  --model <model>`, prompt on stdin) and captures that session's structured
  events as terminal evidence. Scripted interactions use only help-proven
  `--session <exact-session-id>` continuation after turn 1; `--continue` is
  never used. Parallelism comes from the deterministic
  foreground internal process fan-out (`eval-runner fanout`), not from an
  orchestrator emitting sibling Task calls in one assistant turn. OpenCode's
  native Task/General subagent (and read-only `Explore`/`Scout`) remain
  advertised harness capabilities but are not the benchmark transport.
This directory contains the package-local implementation of the v0.9.1 Eval
Runner protocol. It is copied into prepared packages so the external Eval
Orchestrator can use the same runner implementation that was validated with the
package. It is not a model executor used by repository automation.

The boundary is owner-dependent:

```text
dispatch_owner=orchestrator: run.json + execution-profile.json -> native worker envelope -> eval-runner record-native-result -> execution-result.json
dispatch_owner=runner:       run.json + execution-profile.json -> runner-owned native execute -> execution-result.json
```

`run.json` is the existing portable one-arm contract. It owns the prompt,
working directory, isolated home, staged candidate skill, and required
experimental controls. `candidateSkillName` is immutable runner/control-plane
metadata present in both arms so the runner can disable and verify the evaluated
native skill without adding candidate instructions to the baseline prompt;
`skillName` and `skillDirectory` remain populated only for the with-skill arm
that receives the staged candidate copy. Its `filesystemIsolationRequired` and
`mustNotReadOutsideSandbox` fields describe the staged worker-facing package
boundary; they do not claim that the host has a hard OS filesystem sandbox.
`execution-profile.json` selects the runner, runner-native model selector, and
execution configuration. The model string is opaque to the portable layer: a
runner may pass it through unchanged or split it internally when its native CLI
requires separate provider/model arguments. The profile contains no credentials,
secrets, or portable provider field.
`execution-result.json` normalizes one blind execution and keeps grading
separate from raw evidence. Its `exit.status` is a numeric process exit code or
`null`, never a textual lifecycle label such as `completed`. Ordinary runs are
single-turn; an optional package-local `interaction.json` sidecar can request
scripted user turns, but only a runner that advertises and preflights
`scripted_multi_turn_same_session` may continue one fresh session. The runner
captures ordered user/assistant turns, the shared session/thread identity,
timestamps when available, and the complete final transcript/event artifact.

Every runner exposes the same process surface through the package CLI:

```text
dotnet cli/eval-runner.dll runner <name> describe
dotnet cli/eval-runner.dll runner <name> preflight --run <run.json> --profile <execution-profile.json>
dotnet cli/eval-runner.dll runner <name> execute --run <run.json> --profile <execution-profile.json>
```

The native handoff additionally uses:

```text
dotnet cli/eval-runner.dll record-native-result --runner <runner> --run <run.json> --profile <execution-profile.json> --native-result <native-worker-result.json> --output <execution-result.json> --tools-root <directory>
```

`record-native-result` validates orchestrator-owned native envelopes and writes the runner's raw execution result without starting a harness or model.
The direct `execute` command runs exactly one arm and is the runner-owned native transport
when the descriptor says `dispatch_owner=runner`. It must not be nested inside
an outer model worker. A scripted interaction still uses one `execute` process
and one exact native session identity; later turns are runner-owned
continuation invocations, never fresh sessions or implicit last-session resumes.

The commands emit one JSON document. `describe` and `preflight` do not consume
model tokens. `execute` runs exactly one arm, never grades or retries for answer
quality, and returns a normalized result even for refusals, timeouts, failures,
and incompatibility. Single-turn execution always starts a fresh session;
scripted continuation is an explicit capability-gated exception inside that
same runner-owned execution.

The package resolver selects a runner by name from the runners compiled into `cli/eval-runner.dll` and refuses a name it does not host. It does not guess a runner and does not fall back to an improvised worker. A selected runner that cannot satisfy the required contract returns `incompatible`. Hard OS-level filesystem confinement is a confidence signal, not a universal prerequisite: a run with all mandatory experimental controls proven reports `strict` isolation when hard confinement is proven and `pragmatic` isolation when it is not. A missing fresh context, controlled skill boundary, prompt fidelity, result capture, or other mandatory control remains incompatible.

The fake runner is deterministic and is the conformance reference. It has no harness-native delegation surface and its compatibility output is never proof for a real harness. Claude Code, Codex, and OpenCode are thin harness-specific adapters. Their native CLI flags, environment setup, event parsing, authentication injection, and isolation checks stay inside their own runner sources under `src/`. Windows is supported in pragmatic mode when the native CLI satisfies the mandatory controls.

`eval-runner resolve <runner> --root <directory>` locates the selected package runner, and `eval-runner runner fake ...` runs the deterministic conformance reference. Preparation ships the prebuilt CLI under `cli/eval-runner.dll`. The package starts it with `dotnet cli/eval-runner.dll` using a .NET 10 or later runtime. `runner_tools_integrity` covers the prebuilt CLI.

`claude/reference.json` is the single source of truth for the Codebelt Reference: the `claude` runner, a full Claude model id, and an effort level. Omitted selection, `--codebelt-reference` and `--runner claude` without `--model` resolve from it, and an explicit model or effort is never replaced.

`EvalProfilePolicy` is the one place that decides which profile may run. Without an authorization, only the reference runs. Any other profile needs `--authorized-profile <runner>/<model>/<effort>`, with `default` when no effort is selected, and `--human-request` with the human's own sentence. The authorized profile must equal the selected one character for character, and an authorization for another profile also stops the reference, so the default never replaces a requested profile. The sentence is never interpreted: the caller is responsible for reading it. It must be one short line that does not resemble a credential. Preparation refuses an unauthorized profile before it writes a package and records both values in `execution_selection`. Phase 1 refuses an `execution-profile.json` that differs from the prepared selection. Every `execute`, for workers and graders alike, repeats the check before a harness starts, so a profile without a package manifest runs only when it is the reference. The recorded authorization is a statement by the caller for a human to audit. It is not proof of consent: an agent that invents a request, rewrites the manifest and the profile together, or starts a harness outside this protocol is stopped only by its instructions.

Historical packages keep the runner, model, and preset recorded in their own manifests.

Cross-runner and cross-model numbers are never blended into one score; a paired
`with_skill` versus `without_skill` comparison is only meaningful within one
identical runner, model, and configuration stratum.

The following CLI details describe compatibility `execute` behavior where a
runner owns a different native surface; they are not a second model layer for
native worker orchestration. The native worker mechanisms above are
authoritative for the fresh evaluator. A runner-owned runner may use its
`execute` command as that native surface; an orchestrator-owned runner must
keep `execute` out of the native subagent.

Codex's compatibility API-key path uses `--ask-for-approval never` with `exec --sandbox danger-full-access`; subscription eval arms use the runner-owned app-server path described above. It does not combine explicit sandbox selection with `--approve-for-me`. OpenCode single-turn execution uses `run --format json --auto --model <runner-native-model>` with isolated global/config roots and preserves repository-owned project configuration; it does not depend on `OPENCODE_DISABLE_PROJECT_CONFIG` or use `--pure`. For a scripted interaction, turn 1 uses those same arguments and later turns add the exact captured session id using the installed-help-proven `--session` form; `--continue` is rejected.

Each captures an exact observable
CLI version and passes only documented environment credentials when the selected
runner supports them. None copies a global skill directory, memory store, plugin
set, or normal agent profile into a run.

Model discovery lives in `dnx Codebelt.Agentic.Cli --yes -- skill-evaluations models`. It queries Codex through `codex debug models` and OpenCode v2 through `opencode models` and `opencode api model.list`. The v2 CLI list determines available selectors and the API supplies display names, variants, and pricing when present. Availability metadata is retained without filtering the selectable catalog. OpenCode v1 discovery uses `opencode models --verbose` and supports `--refresh`. Claude Code verifies the installed CLI with `claude --version` and presents the catalog in `claude/reference.json`. Claude Code accepts full model IDs and proves the executed model from the `init` event. Direct package preparation requires a resolved OpenCode `provider/model` selector.

OpenCode v2 executes `opencode --standalone run` from the projected working directory with a private per-arm home and database. Optional reasoning effort becomes `#variant` in the CLI model selector. The runner captures structured events and reads the native session export after each successful turn to verify the exact prompt, working directory, session, model, and requested variant. It saves the export with the other execution artifacts and verifies the previous turn before sending another prompt. On Windows, the adapter resolves the npm shim's native executable to preserve the original stdin bytes. Its generated v2 config uses ordered permission rules and disables auxiliary title and compaction turns.

## Live observability

Observability is part of the runner contract, so a long, quiet execution is never indistinguishable from a hung one. The C# fan-out and the native runners use shared helpers for heartbeats, timing, lifecycle events, relay, and persistence. STDOUT stays reserved for the single machine-readable terminal result, and every progress signal goes to STDERR instead, so the existing one-terminal-JSON protocol and structured result parsing are unchanged.

The shared process primitives tee each child's captured streams: every byte still reaches the exact evidence or result file while a wrapper exposes safe live activity metadata (real stdout/stderr event and byte counts, the age of the most recent real output) and pulls structured child progress out of the captured STDERR for relay. Actual model output is only ever counted, never echoed to the operator console. An actively running arm emits an operator-visible heartbeat at least every ~15 seconds (`AGENTIC_RUNNER_HEARTBEAT_SECONDS` shortens it for fast, deterministic tests) carrying the runner, worker/arm, PID, elapsed runtime, remaining timeout budget, last-activity age, phase, and observed counts. Lifecycle uses a small generic vocabulary (`queued`, `preflight`, `starting`, `running`, `active`, `idle`, `completing`, `completed`, `failed`, `timed-out`, `terminating`, `terminated`). The runner-owned fan-out relays each child's structured progress through its own STDERR, re-stamped with the correct worker identity so concurrent arms never interleave anonymously. When a runner reaches its timeout or fails, a final diagnostic snapshot is emitted before control returns, recording the last-known PID, elapsed, timeout, last-activity age, phase, counts, exit code, whether termination was required and observed, and whether the output streams drained. Observability never blocks completion and never weakens the authoritative watchdog: a dead child stays killable and Phase 1 still reaches a deterministic terminal state.

Each foreground invocation writes an atomic progress snapshot to `progress/phase1-<pid>-<id>.json` in the iteration. The startup line prints the path. The terminal summary returns it in `progress_snapshot`. The snapshot identifies the operation and process, refreshes during preflight and execution, and records the terminal outcome. A running snapshot past `staleAfterUtc` indicates that its writer stopped updating it.

`eval-runner finalize` and `eval-runner report` report the same way: a startup line naming their own `progress/finalize-<pid>-<id>.json` or `progress/report-<pid>-<id>.json` snapshot, heartbeats while a step or a buffered Python helper is silent, and one terminal line, also on failure or Ctrl+C. Without a package progress directory no snapshot is written; stderr carries the same events. STDOUT carries only their JSON result. `report` writes a partial report from ungraded results; `--require-complete`, which the finalizer sets, also requires every arm in the benchmark and every report artifact.

Progress is also persisted for post-mortem inspection. The fan-out appends every event as one JSON line to `progress/phase1-progress.jsonl` inside the iteration and advertises that relative path as `progress_log` in the terminal summary, so a caller can always discover where ongoing and recent activity can be inspected. A runner's own model-process lifecycle and heartbeats are opt-in through the orchestration environment: the fan-out sets `AGENTIC_RUNNER_PROGRESS`, every runner's model-CLI call relays its process lifecycle through STDERR, and a runner invoked standalone or under the conformance tests stays byte-identical and silent. Observability never prints authentication tokens, API keys, environment values, credential contents, full prompts, candidate skill contents, or full model responses; it prefers safe activity metadata and redacts secret-looking values in any surfaced tail.
