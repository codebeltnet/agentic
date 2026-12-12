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

Eval preparation (`agentic-tooling prepare-evals`) enforces this: it writes to `.bot/` by default, refuses an `--output-root` that is inside the repository but outside `.bot/`, and refuses `.bot/` itself if git has stopped ignoring it.

**Why:** Eval artifacts leak into the real repo history and are painful to clean up. `.bot/` is the one place inside the repository where that cannot happen, and the ignore rule is what makes it safe. Never commit a package, its prompts, or its results unless the user explicitly asks for checked-in artifacts.

An executing harness stays inside its package. Building, testing, or writing anywhere else in this repository is the failure this rule exists to prevent, and it has happened: an eval run once left 68 `bin/` and `obj/` directories across four skills' `evals/files/` fixtures.

## AI/LLM Evaluation Automation Prohibition

This rule is Priority 1. Repository preparation, validation, CI, hooks, tests, completion gates, and automatic agent fan-out must never invoke an authenticated AI CLI or model API. Skill maintenance, urgency, prior approval, and `yolo` or `auto` provide no exception. Use deterministic validators for routine skill work. Model-backed comparisons are not a repository completion gate.

A human-selected external Eval Orchestrator may invoke the selected package-local Eval Runner for an exact package. Authorization must come from the user's current request, either directly to the evaluator or through an explicit live invocation of [skill-evaluations](skills/skill-evaluations/SKILL.md) that delegates the package once to a fresh evaluator. Keep any future model-backed research workflow separately designed and explicitly approved by the user.

## Portable Eval Handoff

### Asking for an eval

Explicit requests such as `eval <skill>` and `evaluate <skill>` authorize package preparation. Use `--changed` for `eval` with no skill or `eval changed`. Validate routine skill changes deterministically.

For a live comparison, explicitly invoke [skill-evaluations](skills/skill-evaluations/SKILL.md). Its invocation supplies the authorization for one fresh evaluator handoff and defines its own model selection before using the same preparation command.

Resolve the harness and model before preparation. Honor explicit choices. Normalize harness names case-insensitively as Claude Code or Claude (`claude`), Codex (`codex`), and OpenCode (`opencode`). If the user omitted the harness, offer Claude Code — Codebelt Reference (Recommended), Codex CLI, then OpenCode. If the selected configuration is unavailable, report the reason and let the user choose.

- Claude Code is the canonical reference harness. Use `--codebelt-reference` for that option. `--runner claude` without a model applies the same model and effort from `tooling/eval-runners/claude/reference.json`. Explicit Claude models require a full model ID.
- `--runner codex` without a model applies the repository default.
- OpenCode requires the user's exact `provider/model` selector. If they omitted it, present the entire discovered catalog and wait for their choice. Availability is display metadata. Preserve an explicit selector verbatim even if discovery fails.

Use `dotnet run --project tooling/Agentic.Tooling -c Release -- eval-models --runner <runner-id>` for manual model selection.

```shell
dotnet run --project tooling/Agentic.Tooling -c Release -- prepare-evals --skill <name> --runner <runner-id> --model <runner-native-model>
```

Run the repository commands from the checkout root; `dotnet run` builds the tool only when it changed.

Follow [Eval Isolation](#eval-isolation). Give the user the absolute path to the generated `RUN-THIS.prompt.md` and stop. Pass the file by path so package paths stay intact. If the selected harness cannot read files, the user can open the file and paste its contents directly.

### Executing a package you were handed

Run the requested package only in a fresh external context. The agent that prepared it cannot execute it. Stay inside the package and follow `RUN-THIS.prompt.md` for dispatch, grading, and reporting. The orchestrator coordinates the phases without executing any eval arm in its own context.

- Use a fresh, memory-isolated worker for every arm. Pair `with_skill` and `without_skill` on the same harness, model version, configuration, tools, limits, and inputs. Keep the candidate skill exclusive to its own arm and the grading key outside both. Report mixed harnesses or models separately.
- Honor the declared dispatch owner and package timeout. Finish preflight before dispatch and preserve runner-produced evidence at the manifest paths. An interrupted Phase 1 without a valid freeze requires a fresh iteration.
- Read the grading key only after the execution freeze validates. Follow the packaged `skill-creator` grading guidance and return the paired report and comparison after the package finalizer succeeds. Report incomplete execution if evidence is missing or invalid.

See [Adding evals](CONTRIBUTING.md#adding-evals-required-for-repo-managed-skills) for preparation options and forensic collection, and the [Eval Runner protocol](tooling/eval-runners/README.md) for prerequisite readiness, isolation, and execution evidence.

## Per-Skill Evals

Every repo-managed skill must include its own `evals/evals.json` file at `skills/<name>/evals/evals.json`.

- Treat this as a required artifact for every first-party skill in this repo
- Eval entries may include an optional `files` array of skill-relative fixture paths such as `evals/files/example.md`
- When `files` is present, keep the paths relative to `skills/<name>/` and under `evals/files/`, and validate that every fixture exists; eval preparation rejects any other location, and a fixture that deterministic test drivers also use is still owned by `evals/files/`
- Treat eval prompts, expected outcomes, and assertions as versioned review specifications; their presence never authorizes automated model execution
- Start with `dotnet run --project tooling/Agentic.Tooling -c Release -- validate-metadata` for a fast repository-wide metadata and fixture check
- Run only the changed skill's deterministic validator and focused regression scripts during iteration; run independent checks concurrently with bounded local parallelism, while shared-file mutations stay sequential.
- Full local validation requires explicit human approval for that specific run. A request to create, fix, test, validate, finalize, or release a skill, including `auto` or `yolo`, does not authorize the full matrix. Default to focused deterministic checks for the changed skill or component. Complete that work before proposing a full run, explain its scope and cost, and wait for approval. Without approval, focused checks satisfy the local completion gate; state that the full matrix was not run. After approval, run the complete CI matrix locally with the permanent parallel scheduler: `dotnet run --project tooling/Agentic.Tooling -c Release -- validate-local`. It derives every suite from `.github/workflows/verify.yml`, so local and CI coverage stay aligned, and that matrix remains the source of truth for the suite names. The scheduler runs each suite as a separate `agentic-tooling validate-repository --suite <name>` process with bounded concurrency, streams a log per suite, kills timed-out process trees, isolates temporary fixtures, and exits non-zero unless every suite passed and printed its terminal success marker. It reports progress and heartbeats on stderr and in `progress.json` under the output root, and writes `summary.json` beside the logs with per-suite status, exit codes, timings, and coverage counts. A timeout or a skipped check is a failure, never a pass.
- `validate-local` is the only sanctioned local full-run entry point. Do not hand-roll process fan-out, and do not rely on ad hoc, under-parallelized dispatch. For focused iteration, run a single suite directly (`dotnet run --project tooling/Agentic.Tooling -c Release -- validate-repository --suite <Templates|Pr|Docfx|Tooling|Worktrees>`), a single test class (`dotnet test --project test/Agentic.Tooling.Tests -- --filter-class <class>`), or `validate-metadata` for the metadata and fixture check. Do not run the CI suite matrix in a sequential loop. If concurrent execution is unavailable, report the limitation instead of silently falling back to sequential execution.
- `validate-local` is covered by `ValidateLocalCommandTest` and `CiWorkflowTest` in `test/Agentic.Tooling.Tests`, which assert scheduling, concurrency bounding, failure propagation, silent-skip detection, timeout and process-tree teardown, deadline cancellation, coverage parity, and output-root safety against fixture workflows. Update those tests when the scheduler's contract changes.
- An explicit user instruction to skip or stop testing overrides these validation gates for that session. Stop any tests you started, run no further validation, and report the unvalidated work.
- Follow the top-level **AI/LLM Evaluation Automation Prohibition** for every eval. No per-skill or third-party requirement overrides it.
- Deterministic scaffold/template skills must keep local deterministic validators as well; evals supplement validators, they do not replace them

Update `evals/evals.json` when its definitions or fixtures change. Follow [Portable Eval Handoff](#portable-eval-handoff) for explicit eval requests.

## Git Identity

Never set or override `git user.name`, `git user.email`, or `alias.bot` in the **local** git config of this repository. Always use the global config. Local overrides silently shadow global settings and produce commits with the wrong author.

## Git Operations Safeguards

Agents must never commit code changes or push to remote repositories without explicit authorization: either approval for the current request, a task-scoped grant under [Local Commit Authorization](#local-commit-authorization), `yolo` or `auto` attached to an explicit lifecycle request under [Lifecycle Authorization](#lifecycle-authorization), or `yolo` or `auto` attached to an explicit PR request under [PR Skill Routing](#pr-skill-routing). A direct commit request that includes `yolo` or `auto` is explicit approval for the current commit request; it authorizes the agent to complete that commit workflow in the same turn after the required checks pass.

- **Commits**: Request confirmation from the user before staging and committing code unless the same explicit commit request includes `yolo` or `auto`, or an applicable task-scoped grant or lifecycle authorization covers the commit. In an auto-approved case, present the plan as status information and continue directly to staging and committing; do not ask a second confirmation question or end with a pending plan. Required review, scope, identity, message-validation, and post-commit checks still apply.
- **Remote Operations**: Do not push, pull, fetch, or interact with `origin` or any remote repository without explicit user instruction. Local authorization never reaches remote operations; see [Remote Governance](#remote-governance). An explicit PR request authorizes read-only remote preparation; PR writes follow [PR Skill Routing](#pr-skill-routing), including its own `yolo` or `auto` behavior for that explicit request.

**Why:** Automatic commits can pollute history with incomplete work, debugging code, or unintended changes. Unexpected remote operations can overwrite or lose commits on shared branches. Never treat silence, urgency, or momentum as approval; `yolo` or `auto` counts as approval only when attached to the explicit request it modifies, whether a commit, lifecycle, or PR request, and only within that request's authorization boundary. A grant applies only to the delivery scope it names and is never extended by inference.

### Local Commit Authorization

An explicit grant to execute a delegated implementation, orchestration, or worktree merge lifecycle may include the local commits that lifecycle needs. A request only to implement, review, or investigate does not authorize commits by itself.

A grant names its **delivery scope** by a task, feature, delivery, workspace, delegated contribution, or clearly defined set of child worktrees. It never needs to enumerate worktree identifiers, branch names, or changed paths. Within that scope, changed paths may be discovered dynamically, and worktrees and branches may be discovered, or created when the maintainer has authorized a worktree-based workflow under [Worktree Ownership and Coordination](#worktree-ownership-and-coordination). The orchestrator ensures that every discovered resource and change belongs to the authorized delivery; unrelated changes remain outside the grant. Where a grant covers commits:

- An implementation agent may commit its assigned and validated changes on its own task branch, within the granted scope.
- An orchestrator may relay the grant to implementation agents. A relayed grant never exceeds the scope the orchestrator received.
- An orchestrator may create merge and conflict-resolution commits within the integration scope.
- No per-commit approval is needed while the grant applies.
- Commit only changes that belong to the delivery. Unrelated changes, including another agent's uncommitted files, stay uncommitted and untouched unless separately authorized.
- Commit workflows still route through `git-visual-commits`. Under a grant or lifecycle authorization, that skill runs in auto-approval mode: the authorization supplies the approval, while its classification, validation, identity, and post-commit checks still apply.
- Merge and conflict-resolution commits are commits. They follow the same message, identity, and post-commit checks and need no separate plan approval once the authorization covers them.

Without an applicable grant, the explicit approval requirement above applies unchanged.

### Worktree Ownership and Coordination

Development is human-led until a dedicated autonomous orchestrator is operational, and simplicity is the default. Additional workflow complexity is justified only when it reduces the maintainer's cognitive workload.

- Work directly in the current worktree and its active feature branch. Do not create additional branches or worktrees on your own initiative, whether for implementation, investigation, testing, migration waves, or independent subtasks.
- Parallelize independent operations inside the current workspace where it is safe, such as reads, searches, and validation suites with isolated outputs. Parallel execution does not imply separate worktrees.
- Create additional worktrees only when the maintainer explicitly requests or authorizes a worktree-based workflow. Worktrees the maintainer creates through their own development environment are theirs: work in the one you were started in and leave the others untouched.
- Do not simulate orchestration by handing workspace coordination, branch integration, or worktree cleanup back to the maintainer. Work that would need such coordination stays in the current worktree.
- For the remainder of v0.14.0, run every migration wave directly in the `v0.14.0/dotnet-pure-blood` branch and its current workspace.

Before returning from a worktree-based workflow to the current workspace, account for every outstanding contribution: report uncommitted changes, unmerged branches, and remaining worktrees to their owner. Never discard uncommitted changes or delete worktrees without authorization.

Autonomous multi-agent orchestration may use separate worktrees only when explicitly authorized, and its orchestrator takes full responsibility for coordination, integration, verification, and cleanup. Such orchestration follows a single-writer principle:

- Give each concurrent implementation agent its own Git worktree and task branch, created within the delivery scope when needed. Multiple agent sessions sharing one worktree are not implementation isolation.
- The designated orchestrator owns the integration worktree during integration. Before any merge or other mutating integration operation, coordinate exclusive write ownership of that worktree, then revalidate its state immediately before mutating it.
- Never silently stash, commit, discard, or overwrite another agent's outstanding changes. Report a conflicting change to its owner and coordinate.
- Coordinate directly with other agents through available native capabilities. Route routine coordination through agents rather than back to the user; involve the user only for decisions outside the grant or for remote or destructive actions.
- Coordination ledgers, ownership records, and handover notes are working files under [Scratch File Isolation](#scratch-file-isolation).

`git-worktree-merge` owns the operational procedure for discovery, readiness, dependency ordering, and conflict resolution. It is an opt-in capability for explicitly requested multi-agent workflows, not the default development model. This section sets the ownership rules that procedure must respect.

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

Use Anthropic's `skill-creator` when creating or modifying skills or designing eval cases. Its paired methodology and packaged grading guidance apply to existing eval cases. Follow [Portable Eval Handoff](#portable-eval-handoff) to prepare or run them.

## Convention discovery

Across skills, discover consumer conventions before applying defaults. Keep repository-specific requirements local. Independent consumers can retain compatible workflows, providers and naming. Prefer destination-specific protected environments for publication (NuGet.org, Docker Hub or GitHub Packages) and reserve deployment stages for applications. Keep current protections until replacement policies and approvals have been verified.

## Third-Party Skills

Never modify skills maintained by others (e.g. `skill-creator` by Anthropic). If a third-party skill needs repo-specific behavior, add the rule here in `AGENTS.md` — not in the skill file itself, and not in a companion overlay around the third-party skill. Upstream updates will overwrite local edits without warning.

## Product Layout and Lifecycle

Agentic is a Codebelt .NET product: one repository, one distributable package, `Codebelt.Agentic.Cli`, and one intended release version that development, pull request validation, evaluation and the release share.

- `src/` holds distributable production code: `src/Codebelt.Agentic.Cli`, including the helpers it shares with repository tooling. Code in `src/` never depends on `tooling/` or `test/`.
- `test/` holds every automated test: the xUnit v3 projects, their fake executables (`Agentic.Tooling.Fake*`) and the file-based regression drivers in `test/regression-drivers/`. `test/global.json` selects Microsoft.Testing.Platform, so run `dotnet test` from `test/`.
- `tooling/` holds repository engineering tools: `tooling/Agentic.Tooling` (validation, evaluation preparation, measurement, install sync), `tooling/eval-runners` and `tooling/sync-skill-install.ps1`. It may compile sources from `src/`, never the reverse.
- `skills/` holds agent instructions, workflows and genuinely skill-specific assets.
- `Agentic.slnx`, `Directory.Build.props`, `Directory.Build.targets` and `Directory.Packages.props` live at the root. They apply only to `.csproj` projects under `src/`, `test/` and `tooling/` (`IsRepositoryProject`), so skill assets, eval fixtures, file-based apps and eval packages under `.bot/` never inherit them. Do not add a root `global.json`: it would change `dotnet test` for every fixture and eval workspace.
- Package metadata follows Codebelt conventions: `.nuget/icon.png`, `.nuget/Codebelt.Agentic.Cli/README.md` and the cumulative `.nuget/Codebelt.Agentic.Cli/PackageReleaseNotes.txt`, maintained with `git-nuget-readme` and `git-nuget-release-notes`. `CHANGELOG.md` describes the Agentic product; the release notes describe the package.

### Versions

Version intent flows from Git conventions and MinVer to the product and its consumers, never from skill documentation.

- MinVer versions the package from `v`-prefixed release tags (`<MinVerTagPrefix>v</MinVerTagPrefix>`). An official release is packed without overrides, so its version comes from the Git tag alone.
- `dotnet run --project tooling/Agentic.Tooling -c Release -- cli-version [--version <version>]` resolves the authoritative intended version in strict order: (1) an explicit `--version <version>` argument, (2) the checked-out Codebelt version-prefixed feature branch (`v<version>/<topic>`, for example `v0.15.0/dnx` → `0.15.0`, `v0.15.1/bugfix` → `0.15.1`, `v0.16.0/new-capability` → `0.16.0`), (3) the actual pull request head branch (`GITHUB_HEAD_REF`) during PR validation rather than GitHub's synthetic `refs/pull/<n>/merge` ref, and (4) an exact `v<version>` release tag pointing directly to `HEAD` (matching MinVer).
- Untagged `main`, untagged detached `HEAD`, and non-versioned branches have no authoritative development version. Tooling never guesses the next version from the latest tag and never derives a version by scanning `skills/`; pass `--version <version>` when an operation needs an intended version outside an authoritative branch or tag context.
- Before its tag exists, the intended version is packed with `-p:MinVerVersionOverride=<version>` by the install sync, pull request validation, test suites, and eval preparation. No development tags, incrementing development versions, or `-dev`/`-ci` suffixes.
- Skills invoke `dnx Codebelt.Agentic.Cli --yes -- <capability>` without hardcoded version pins; internal development, CI, evaluation, and retirement operations may continue using explicit `Codebelt.Agentic.Cli@<version>` where deterministic artifact selection or verification requires it.
- The release flow requires the tag, MinVer, `cli-version`, the top `Version:` of `PackageReleaseNotes.txt`, and a `CHANGELOG.md` section to agree.

### Contributor package lifecycle

Public availability is never a prerequisite for developing Agentic. The install sync owns package readiness: when a synced skill uses `Codebelt.Agentic.Cli`, the sync makes the authoritative package runnable through `dnx` first, and changes no skill file when it cannot.

- Contributors enroll once, natively: `dotnet nuget add source "<home>/.nuget/agentic-local-feed" --name codebelt-agentic-local`. Without it, only the .NET 11 SDK runs the interim package from the cache; a repository whose own `nuget.config` clears sources also needs the .NET 11 SDK (on .NET 10 alone, versionless `dnx` falls back to the latest published stable version on that repository's configured feed). Ordinary skill consumers need nothing of this and run the latest published stable version automatically.
- An unpublished authoritative version is packed from the checkout into that feed and stamped with a fingerprint of its inputs, so `dnx Codebelt.Agentic.Cli --yes -- --version` prints `<version>+local.<fingerprint>`. NuGet never refreshes a cached version, so the sync replaces only `codebelt.agentic.cli/<version>` in the global packages folder, acquires it from the feed alone, and verifies that the new fingerprint executes. Unchanged sources are not rebuilt; skill-only changes cost a version check.
- A failed pack, acquisition, or verification restores the previous feed package and cache entry. A package that a running process holds is not replaced; retry when it finishes.
- Retirement is reconciliation, not a hook: every sync asks the official source, with empty caches, whether the target version (and any stale interim package left in the contributor feed from earlier branches) can be acquired and run. Once it can, the sync removes the interim package and any cached copy whose content hash differs from the official package, acquires the official one, and verifies it. On `main` at a release tag, the tag establishes the version and triggers retirement directly; on untagged `main` or detached `HEAD` without `--version`, the sync reconciles and retires published interim packages and verifies that the published package runs without ever guessing a new version. Until publication succeeds, or when the source cannot be reached, the interim package stays. A published version is never rebuilt locally; further compiled changes target the next version branch.
- The sync uses `dotnet dnx` from a directory of its own, so neither a repository `global.json` nor a missing `dnx` command affects it. It never clears NuGet caches, touches other packages, or edits NuGet configuration.

### Release and publication

Implement only the lifecycle responsibilities a product owns. Integration continuously checks source changes. Build compiles them, package produces versioned artifacts, and publication distributes them. Release establishes an authoritative version for consumers. Promotion moves an existing artifact without rebuilding. Deployment activates it in an operational runtime.

- PR Flow and Release Flow share `verify.yml`. Keep the required `validate-skill-templates` check in `pr.yml`. Pull requests cannot publish.
- On a validated tag on `main`, `release.yml` packs once with MinVer. Require all verification gates and explicit Production approval before publishing the same checksum-verified package through NuGet Trusted Publishing.
- Run the exact published version from NuGet.org before drafting the GitHub Release for manual review and publication.

## Local Install Sync

Repo-managed skills live in four places that must stay in sync:

- `skills/<name>/` — source control (and source of truth for edits)
- `~/.claude/skills/<name>/` — local Claude install
- `~/.agents/skills/<name>/` — local global agent install
- `~/.gemini/antigravity-cli/skills/<name>/` — local Gemini Antigravity install

Sync the **whole skill tree** with the repository as the source of truth, and prove it with hashes:

```
pwsh -NoProfile -File ./tooling/sync-skill-install.ps1 -Skill <name>
```

When a synced skill uses `Codebelt.Agentic.Cli`, the script first makes the authoritative version runnable (see [Contributor package lifecycle](#contributor-package-lifecycle)). It then copies every file under `skills/<name>/` into the installs that exist, compares SHA-256 across all locations and exits non-zero on any difference. `-VerifyOnly` checks without copying, `-Prune` deletes install files that no longer exist in the repository, `-Version <version>` supplies an explicit intended version outside a version-prefixed branch or release tag, and omitting `-Skill` sweeps every repo-managed skill. Generated build output (`bin/`, `obj/`) is excluded because it is regenerated per location and never matches; a file that exists only in an install is drift too, because a rename or deletion otherwise leaves the old one loading forever. Matching hashes are not enough on their own: the report must also show the package as current, packed and verified, or published.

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
- Distributed skill tools are capabilities of one NuGet-packaged .NET tool, `Codebelt.Agentic.Cli` (`src/Codebelt.Agentic.Cli`), which skills run versionlessly as `dnx Codebelt.Agentic.Cli --yes -- <capability> [arguments]`. The Templates suite rejects hardcoded version pins and any other invocation form; the `--` keeps capability options away from `dnx` itself. Document `dnx`, not `dotnet dnx`: from the 10.0.400 SDK on, `dnx` runs the newest installed SDK whatever a consumer `global.json` pins, while `dotnet dnx` obeys the pin and fails when it selects an SDK older than 10. Where `dnx` is not a command, run `dotnet dnx` (or `dotnet tool exec`) with the same arguments; in Git Bash on Windows do not call `dnx.cmd`, because `cmd.exe` breaks arguments that contain spaces. If a consumer repository explicitly pins `codebelt.agentic.cli` in `.config/dotnet-tools.json`, native versionless `dnx` honors that repository-local manifest pin. A tool whose dependency closure would burden every skill stays a file-based app inside its skill and is recorded here: `dotnet-docfx-digest` (PowerShell SDK, Roslyn, MSBuild structured logs). Repository infrastructure lives in `tooling/` and its tests in `test/`, built through the root `Agentic.slnx` with central package management and the Codebelt test conventions (see [Product Layout and Lifecycle](#product-layout-and-lifecycle)).
- Agentic's own tools target .NET 10 (LTS) and roll forward to newer major runtimes, so that a machine with only .NET 11 (STS) can run them: file-based apps declare `#:property TargetFramework=net10.0` together with `#:property RollForward=Major`, and `Directory.Build.props` sets `RollForward`. This governs Agentic's tooling only; it never narrows the target frameworks of projects that skills create or modify.
- Code that several skills need follows [DRY by design](#dry-by-design).
- Exceptions are explicit and recorded: unmodified third-party code such as Anthropic's `skill-creator` and its runtime dependencies, browser-native JavaScript, minimal platform-required command sequences and declarative configuration, and historical evaluation packages, which keep the toolchain they were prepared with.

### DRY by design

DRY by design is a permanent engineering requirement, alongside SOLID, the Framework Design Guidelines, Performance by Design, Observable by Default and Fast Tests by Design. Each shared responsibility has one authoritative implementation. Duplicated knowledge is a defect, and moving a responsibility to C# never means writing it a second time.

- **Inspect before adding.** Before you write a process runner, progress reporter, argument parser, path-containment or private-cache check, atomic write, test fixture or test driver, find the existing implementation and use it. Prefer the BCL and established Codebelt packages to first-party code.
- **The shared implementations.**
  - Skill tools, compiled once into `Codebelt.Agentic.Cli`: `ProgressWriter` and `ProgressFile` cover progress, heartbeats, snapshots, terminal states and the `--progress-file` rule. `CommandArguments` is the command-line grammar. `GitProcess` handles child processes, output capture, timeouts and descendants. `windows-owned-process.cs` owns process trees on Windows. `ExecutableResolver` and `PrivateCacheDirectory` complete the set.
  - Repository tooling: `ChildProcess`, `FileBasedAppBuild` and `run-parallel`.
  - Tests: `BuiltSkillApp`, `SkillScript`, `FeedServer`, `TempDirectory` and the `agentic-fake-process` executable.
- **Packaged, not vendored.** A capability that several skills need lives once in `Codebelt.Agentic.Cli`. The remaining file-based apps, `dotnet-docfx-digest` and the eval fixtures, still vendor helpers from one canonical source. The source is registered in `VendoredSourceValidation` and checked for drift deterministically. Edit the canonical file and propagate it; never edit a copy.
- **Consolidate what is shared, nothing more.**
  - Consolidate only a responsibility that more than one tool demonstrably needs.
  - Keep a rule that only one skill needs, such as an extra protected path or an exit code, beside the shared call. Do not widen the shared API for a single consumer.
  - Do not build a universal abstraction over unrelated responsibilities, or a framework ahead of its consumers.
  - Add a dependency only with concrete justification. Prefer subtraction to addition.
- **Verify behavior, not text.**
  - Tests and validators assert what a tool does and what a deliverable contains. They never pin implementation text, wiring that the build already proves, or the presence of a test file.
  - A skill's documentation contracts live in `SkillContractsValidation`, its command-line behavior in xUnit tests, and its metadata in `validate-metadata`. A check belongs in exactly one of them.
- **Justified duplication is recorded.** Keep duplication only for a concrete reason, stated where it lives. For example, a regression driver stays a file-based app so that validating a ref runs that ref's own driver against that ref's tool.

### Local Shell Execution

Agents may use any appropriate local shell. When using PowerShell syntax or executing a `.ps1` script locally, use PowerShell 7+ through `pwsh`; never invoke `powershell` or `powershell.exe`. This does not prescribe GitHub Actions shell choices.

### Process lifecycle

- Own the whole process tree. On Windows, create the child suspended and assign it to a Job Object before it runs (`src/Codebelt.Agentic.Cli/Execution/windows-owned-process.cs`); elsewhere, kill it as a tree. Timeouts and cancellation terminate the whole tree, and a timeout is a failure, never a pass.
- Recorded exception: on Windows that file serializes its starts with the .NET runtime's private `Process.Start` lock, so a concurrently started process cannot inherit an owned child's pipe ends. It is the only dependency on private runtime members, verified for .NET 10 and .NET 11 by `WindowsOwnedProcessTest`, and a runtime without the lock is refused rather than started unserialized. Supported process APIs replace it after v0.14.0.
- Recorded limitation, accepted for v0.14.0: outside Windows no process ownership is established. A timeout or cancellation kills the root and the descendants it still parents; a descendant that has re-parented away is reported only while it holds the output pipes and cannot be found or killed. The vendored `GitProcess` and the DocFX run-action processes also start the root through `setsid` when it is available and signal and await that session's process group, which still misses a descendant that leaves the group and does not exist where `setsid` is absent, such as macOS. Unix runs are reported as `process-tree`, never as process-group or job ownership. Separately, the DocFX tool's own `dotnet`, `git`, `pwsh` and `gh` launches (`DocfxProcessRunner`) use no Job Object on Windows either; they kill the reachable tree on timeout.
- Drain stdout and stderr concurrently, bound the wait for the pipes after the process exits, and report descendants that outlive it.
- Give each run its own temporary directory, keep diagnostics when an operation fails, and report a deterministic terminal state.

### Host environment integrity

**Host environment integrity:** Agentic-managed automation, validation, evaluation and measurement must never implicitly mutate persistent User or Machine environment variables. Temporary executable paths and SDK configuration belong to the process environment.

- Prevent the mutation rather than repairing it afterward. Cleaning up existing pollution, such as stale `PATH` entries, is a separate operation that needs explicit authorization.
- A .NET SDK first run, which every fresh `DOTNET_CLI_HOME` triggers, adds its global tool directory to the persistent user `PATH` unless `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH` is `false`. `ChildProcess` and the eval runners' `OwnedProcessHandle` force that value through `RunnerEnvironment.ProtectHostEnvironment` after the environment is cleared, filtered and merged, so start Agentic-managed processes through them.
- `HostEnvironmentIntegrityTest` drives real SDK first runs through those launchers with the variable absent, `true` and `false`, and on Windows proves the persistent User and Machine `PATH` unchanged. It runs in the mandatory Windows CI job.
- `dnx` installs nothing: it caches the package in the NuGet global packages folder and registers no global or local tool. `AgenticCliPackageTest` proves this with an isolated CLI home, NuGet configuration and package cache, and checks the persistent `PATH`. The contributor package lifecycle changes only the contributor feed and its own package's cache entry; `ContributorPackageTest` covers it against an isolated feed, cache and official source.
- Reproduce a suspected host mutation destructively only in a disposable environment, never in a maintainer's normal user profile.

### Observability

Every potentially long-running operation reports what it is doing, truthfully, while it runs.

- **Streams.** stdout carries only the established machine-readable result (`--json`, `--summary-json`, a result path). Progress, heartbeats and diagnostics go to stderr as append-only plain text, flushed promptly, without cursor movement, colour or other ANSI sequences.
- **Shape.** A `[START]` line as soon as the tool's own code runs, naming the operation and its scope; `[PROGRESS]` lines with known totals and completed, failed and active counts; a terminal `[COMPLETE]` or `[FAILED]` line with duration and the relevant diagnostics. Every line carries the elapsed time.
- **Heartbeats.** When no substantive event has occurred, a `[HEARTBEAT]` line about every 10 seconds (configurable) names the active work and its elapsed time. Heartbeats run on a timer, not on work-item completion, so a long silent build still produces them. A heartbeat states liveness, not progress, and never implies that work advanced.
- **Honesty.** Never fabricate percentages or completion estimates, and never print credentials or secrets.
- **Hosts that buffer output.** When asked with `--progress-file`, a long-running tool also writes a small JSON progress file, atomically: correlated to the operation (operation id and process id), with the time after which a `running` snapshot counts as stale, and a truthful terminal state once the outcome is known. It writes no snapshot that nobody requested, unless the file is part of the command's documented output, such as `progress.json` in a `validate-local`, `run-parallel` or `measure` output directory.
- **Options.** `--quiet` reduces stderr to warnings and the terminal line; `--no-heartbeat` turns heartbeats off. Neither changes stdout.
- Observability works out of the box: no daemon, server, database, collector or subscription.

### Performance and concurrency

- Remove unnecessary work before parallelizing what remains.
- Run independent work items with bounded concurrency: CPU-aware defaults with a hard upper bound, configurable (for example `--max-parallel`), and conservative, separate limits for heavy shared resources such as Docker or external APIs. Choose defaults from measurements; more parallelism is not automatically faster.
- Isolate per-worker temporary files and logs, aggregate results deterministically, and write shared outputs atomically (temporary file and rename), preserving the last good state on failure.

### File-based apps

A file-based app (`dotnet run --file <app>.cs`) evaluates the SDK, restore and MSBuild on every call. When the app is already built that costs a fraction of a second; the first build of a path costs seconds.

- Test code that invokes the same file-based app repeatedly builds it once and executes the built assembly. Use `FileBasedAppBuild` in `tooling/Agentic.Tooling` or its `agentic-tooling build-file-app` command. It caches the build artifact by source hash and SDK version under the user temp directory and defers to MSBuild's incremental build when it cannot determine all inputs. Every validation still executes.
- Independent work items inside a validation suite run through `agentic-tooling run-parallel` (bounded concurrency, Job Object ownership on Windows and process-tree termination elsewhere, per-item timeouts, logs and progress), not through PowerShell jobs or `ForEach-Object -Parallel`. A caller keeps only a minimal adapter that describes the items and reads `results.json`.
- Do not reintroduce per-call `dotnet run --file` in a deterministic suite. Measure the suite end to end before and after any change to how it invokes a file-based app.

### Measurement

Measure a change to how a tool executes with the repository harness (`agentic-tooling measure` in `tooling/Agentic.Tooling`) before and after, on identical workloads, and report the median, the range and the sample count. Investigate every material regression; a regression that cannot be explained needs explicit maintainer acceptance. Report maintainer-facing (test and CI) and consumer-facing results separately. For test suites, record cold and warm durations, test execution time apart from compilation and restore, process counts, the slowest tests or scenarios, total suite duration, and CI duration with its remaining timeout headroom. Workload files and results of one investigation are working files (see [Scratch File Isolation](#scratch-file-isolation)).

### Tests

Cover each tool's bounded parallel execution, cache reuse where it applies, clean stdout and append-only stderr progress, heartbeats, cancellation and timeout in its deterministic tests. Preserve the contracts being verified, not the mechanism an earlier test used to verify them.

### Fast tests by design

Test execution performance is a permanent engineering requirement, not an optional optimization. Migrating a test suite to another language never means reproducing its inefficient patterns there.

- Ordinary unit tests execute in milliseconds and normally complete within one second. Lightweight integration tests normally complete within a few seconds. A focused deterministic regression suite targets a few seconds of execution after compilation.
- A test that runs longer than 30 seconds needs a concrete justification based on the integration or end-to-end boundary it actually exercises. A slow test is engineering debt unless its cost is intrinsic to the behavior it verifies.
- These are engineering targets, not per-test stopwatch assertions. Measure test execution separately from compilation, restore, environment preparation and orchestration, and also measure the complete developer feedback loop (see [Measurement](#measurement)).
- A material test-performance regression is a blocking regression: correct it or obtain explicit maintainer acceptance. Never increase timeouts, delete meaningful coverage, weaken assertions, hide slow tests or move required tests out of mandatory CI to get a green result. A genuine exception needs measured evidence and maintainer acceptance.

**Architecture.** Repository-maintained tests are conventional xUnit v3 projects on Microsoft.Testing.Platform that follow the Codebelt testing conventions, under `test/` in the root `Agentic.slnx`. Add another project only where isolation or a compilation boundary warrants it, and never build a custom test framework or runner where the .NET ecosystem already provides the capability.

- Exercise deterministic business logic directly in-process, with parameterized tests, isolated fixtures, appropriate shared setup and bounded parallel execution.
- Reserve out-of-process tests for behavior that genuinely needs a process boundary: command-line argument handling and exit codes, the stdout and stderr contracts, process ownership, cancellation and timeout, runtime compatibility, actual external-tool integration, and representative end-to-end consumer workflows. Keep meaningful black-box command-line coverage of every distributed tool, but do not launch an executable for every behavioral permutation.
- Classify a test by the boundary it actually verifies, not by the skill it belongs to; a skill's regression suite is not black-box integration testing as a whole.
- Repository tests run the built `agentic.dll` for black-box coverage of a capability and `AgenticCliPackageTest` runs the packed tool through `dnx` from an isolated package source, on the newest SDK and on .NET 10 through a pinned `dotnet dnx`. Where needed, separate command-line composition from testable C# with the existing source-inclusion mechanisms (`#:include` in a file-based app, `<Compile Include>` in the test project) or an appropriately scoped project. Never maintain a second production implementation for tests.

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

When a repo-managed skill was edited, `tooling/sync-skill-install.ps1` runs last, because every other step can still change a file. Report its actual output; an earlier run in the same session satisfies neither. If the user explicitly requested an eval, prepare the package before handing it over as described in [Asking for an eval](#asking-for-an-eval), but do not treat that preparation as a completion gate. See [Local Install Sync](#local-install-sync).

### Reporting long-running work

- Run long operations so their feedback can be read while they execute. When the host shows a foreground command's output only after it exits, run the command in the background and read its stderr log or progress file.
- Relay periodic progress and heartbeat updates to the user while tests or validation suites are running (for example, about every 60 seconds and whenever a suite or major phase finishes or fails). Read the live stderr log or `progress.json` so the user sees active work, elapsed time, and pass/fail counts instead of waiting in silence.
- Treat heartbeats as liveness. A silent child process is not evidence of failure, and a healthy operation is not stopped merely because it takes time. A stale progress file, a timeout or a `[FAILED]` line is evidence; report it promptly.
- When a check or suite fails during local verification, report the failure, step out to diagnose and fix it, and re-verify with a focused test before considering a broader re-run.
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
