# Agent Guidelines

Repository-level rules for AI agents developing and maintaining Agentic itself; [distributed skills never depend on them](CODING_STANDARDS.md#independent-distribution). This file holds the safeguards that apply to every task. Task-specific standards live in [CODING_STANDARDS.md](CODING_STANDARDS.md): before an action below, read only the section it names.

| Before you | Read |
| --- | --- |
| write or change tooling, tests, CI logic or a CLI capability | [Repository tooling](CODING_STANDARDS.md#repository-tooling) |
| optimize anything | [Measurement](CODING_STANDARDS.md#measurement) |
| change layout, packaging, versions or the release flow | [Product layout and lifecycle](CODING_STANDARDS.md#product-layout-and-lifecycle) |
| create or edit a skill | [Skill authoring](CODING_STANDARDS.md#skill-authoring), then [Size and progressive disclosure](skills/agent-smith/references/skill-authoring.md#size-and-progressive-disclosure): measure `SKILL.md` and report its size |
| change evals or choose which checks to run | [Validation and evals](CODING_STANDARDS.md#validation-and-evals) |
| change scaffold templates | [Scaffolds](CODING_STANDARDS.md#scaffolds) |
| make a skill collect user input | [Input UX](CODING_STANDARDS.md#input-ux) |
| run an authorized worktree or multi-agent workflow | [Git workflow details](CODING_STANDARDS.md#git-workflow-details) |
| group commits in this repository | [Commit discipline](CODING_STANDARDS.md#commit-discipline) |
| run or change the install sync | [Install sync](CODING_STANDARDS.md#install-sync) |
| run long operations or report progress | [Reporting](CODING_STANDARDS.md#reporting) |
| plan, implement or review a change, act on review findings, or correct the same area repeatedly | [Engineering behavior](CODING_STANDARDS.md#engineering-behavior) |

## Skill Routing

### Commit Skill Routing

When the user asks to commit or stage changes, write, suggest, or review a commit message, or says `git bot commit`, `git commit`, or `git our commit`, invoke `git-visual-commits` before responding to the request or running Git commands for that commit workflow. `git bot commit` selects bot identity, and `yolo` or `auto` in that request enables the skill's auto-approval, as in `Please do a git bot commit yolo`. `suggest` or a request to suggest a commit message activates read-only suggestion mode, takes precedence over `yolo` and `auto`, never mutates the repository or requires a bot alias, and returns one validated plain-text subject. Do not route the request to changelog or release-note skills, treat `yolo` as the message, replace bot identity with a human commit plus a co-author trailer, or bypass the skill because the commit looks simple. Bare `yolo` or `auto` invokes neither `git-visual-commits` nor `git-keep-a-changelog`. `/git-visual-commits` forces selection.

### PR Skill Routing

When the user asks to create, open, make, or refresh a GitHub pull request, or to edit the title or description of an open one, invoke `git-remote-pr` before remote PR operations. It previews the title, body and exact mutations of the complete committed `base...head` changeset. For an open pull request it pushes only when the request includes pushing and writes only the fields that the request names, under [Human Ownership and Delegated Authority](#human-ownership-and-delegated-authority). `git push` and PR writes need explicit approval of that plan's APR ID; `yolo` or `auto` in the same request, or an active [delivery](#delivery-lifecycle), skips only the wait, continuing with the just-presented plan. A delivery with `--ask` skips it only for the round that the human approved. Bare `yolo` or `auto` does not invoke it. Dirty worktrees are never auto-committed, and approval never covers force pushes or history rewriting. Commits stay with `git-visual-commits`, release notes with `git-remote-release`. `/git-remote-pr` forces selection.

### Delivery Skill Routing

When the user asks to deliver a branch or pull request, to monitor or assess one, to recover its failed CI or to address its automated review findings, invoke `git-remote-deliver`. Selecting the skill grants nothing: only an explicit delivery request opens the [Delivery Lifecycle](#delivery-lifecycle), and a request to assess, monitor, investigate CI or address findings grants only what it names. Requests only to commit or to open a pull request keep their own routes. `/git-remote-deliver` forces selection.

### Worktree Merge Skill Routing

Merging contributions from Git worktrees or agent sessions into a feature branch goes to `git-worktree-merge`, under the safeguards below. `/git-worktree-merge` forces selection.

### Skills

- Use Anthropic's `skill-creator` to create or modify skills and design eval cases, applied through [Skill evaluation](#skill-evaluation).
- Never modify skills maintained by others, such as `skill-creator`. Record repository-specific behavior for them here, never in the skill or an overlay: upstream updates overwrite local edits.

## Scratch File Isolation

Keep scratch files and temporary artifacts outside this repository or under its ignored `.bot/` directory: API responses, notes, intermediate files, logs, drafts, downloads, caches and temporary test or build workspaces. Never write them elsewhere in the working tree, even briefly. Prefer a task-specific directory under the OS temporary location (`[System.IO.Path]::GetTempPath()` or the runtime equivalent). Use `.bot/<task>-workspace/` when proximity is needed, after verifying Git ignores it. Do not add ignore rules elsewhere.

Source control holds maintained capabilities, source code, deterministic tests, intentional fixtures, reusable tooling, configuration, consumer documentation and permanent engineering standards. Plans, PRDs, ledgers, handovers, investigations, inventories, raw measurements, environment snapshots, progress logs and intermediate reports are working files under `.bot/` or OS temp, even when several sessions need them. Never commit them, and never create release-specific documentation for internal work. Investigation data does not become a fixture by moving under `evals/`. Promote a finding only when it has lasting value. `.bot/` is local: move working files between machines with a maintainer-controlled backup, not Git.

## Eval Isolation

Eval workspaces, temporary Git repositories, test branches, throwaway commits and local config overrides such as Git aliases never enter this working tree. Use `.bot/<skill-name>-workspace/` (the default; `.gitignore` covers `.bot/*`) or `<OS temp>/<skill-name>-workspace/`. `agentic-tooling prepare-evals` writes to `.bot/` by default and refuses an `--output-root` inside the repository but outside `.bot/`, or `.bot/` itself once Git stops ignoring it. An executing harness stays inside its package: one run left 68 `bin/` and `obj/` directories in four skills' `evals/files/`. Commit a package, its prompts or its results only when the user explicitly asks.

## Skill evaluation

After focused deterministic validation of a new skill or a substantive behavior change, automatically invoke [skill-evaluations](skills/skill-evaluations/SKILL.md), and route direct evaluation requests there. The implementing agent owns completion and reports the outcome, using the same distributed CLI as consumers. CI, hooks, deterministic validators, tests and package preparation stay model-free; regression tests use fixture runners. A fresh evaluator given an authorized package follows its `RUN-THIS.prompt.md`; the delegated authorization covers the workers and finalization.

### Evaluation model selection

The repository reference profile (`src/Codebelt.Agentic.Cli/Evals/Resources/eval-runners/claude/reference.json`) is a financial and operational boundary. Only the human may choose another evaluation runner, model or reasoning effort, for any provider.

- Always use the reference unless the human explicitly requests an alternative for that batch. A request covers later batches only when the human says so.
- Never upgrade, downgrade, substitute or inherit the host agent's model, whatever the complexity, quality, availability, rate limits, timeouts, failures or earlier results.
- Authorization to evaluate, `yolo`, `auto`, the automatic evaluation above and delegated or lifecycle grants never include model selection.
- `--human-request` carries the one whole sentence in which the human directly instructs the alternative, and nothing else. A question, condition, prohibition or passing mention is not a request. Never write, trim or paraphrase it yourself.
- `--authorized-profile` states the one complete profile that sentence asks for, as `runner/model/effort`, with `default` when no effort is selected. The CLI compares it exactly and never interprets the sentence, so reading it correctly is your responsibility. When it is ambiguous, ask the human.
- If the reference cannot complete an evaluation, report the concrete blocker and stop.

This binds workers, graders, comparisons, retries, reruns, portable packages and delegates, and any other tool that evaluates a skill, including the scripts of `skill-creator`.

## Execution autonomy

Execution autonomy is implicit within an authorized task; expanding its scope or changing its authorization boundaries is not. The size of an authorized task determines the execution strategy, never whether further authorization is required.

- Batching, retries, temporary progress records and context recovery are execution decisions. Make them without asking.
- Changing the requested scope, weakening acceptance criteria, switching models, adding paid execution and unrelated mutations are separate decisions under the authorization rules in this file.
- Before ending a turn, check whether the task is complete. If it is not and an available authorized operation can advance it, perform that operation. A finished batch, checkpoint or progress report is an intermediate state, and an expected limit is not a blocker. Stop for a decision that is genuinely the user's, or for an observed blocker that recovery did not clear.

## Validation gates

- Every repo-managed skill keeps `skills/<name>/evals/evals.json`. See [Validation and evals](CODING_STANDARDS.md#validation-and-evals).
- Validation must be proportionate to the change: prefer the smallest meaningful verification scope, reuse existing valid verification evidence, rerun only affected tests after focused corrections, and consider compute, energy efficiency, and feedback latency. Do not automatically repeat complete validation matrices; reserve full local validation for significant cross-cutting changes or explicitly justified final acceptance while preserving mandatory hosted CI quality gates.
- Iterate with focused checks: `dotnet run --project tooling/Agentic.Tooling -c Release -- validate-metadata`, the fast unit-test loop (`dotnet run --project test/Agentic.Tooling.Tests -c Release -- --filter-not-trait Category=Integration`), one suite (`validate-repository --suite <name>`) or one test class. Run independent checks concurrently; keep shared-file mutations sequential.
- Full local validation requires explicit human approval for that specific run. A request to create, fix, test, validate, finalize or release, including `yolo` or `auto`, does not grant it. Complete the focused checks, explain the full run's scope and cost, and wait. Without approval, state that the full matrix was not run.
- With approval, run only `dotnet run --project tooling/Agentic.Tooling -c Release -- validate-local`. Never hand-roll process fan-out or run the suite matrix in a sequential loop; if concurrency is unavailable, report it. A timeout or a skipped check is a failure.
- An explicit instruction to skip or stop testing overrides these gates for the session: stop started tests, run nothing more, and report the unvalidated work.
- Deterministic scaffold and template skills keep their validators; evals supplement them.

## Git Identity

Never set or override `git user.name`, `git user.email`, or `alias.bot` in the **local** git config of this repository or any worktree. Always use the global config. Local overrides silently shadow global settings and produce commits with the wrong author.

Commits must not include automatically generated co-author or attribution trailers, including those introduced by agent hosts. Include co-author attribution only when explicitly requested by the human and verified through the established commit validation workflow of `git-visual-commits`.

## Human Ownership and Delegated Authority

Authority covers the operation the human authorized and nothing inferred from convenience, technical capability, related responsibilities or good intentions. Implementation, operational, editorial and publication authority are separate: a grant in one is not a grant in another. `yolo`, `auto`, delegation and similar autonomy modes remove intermediate approvals only within the authorized operation; they never widen its scope or transfer ownership.

**Existing editorial content is human-controlled**, whoever wrote it, because the human may have reviewed, accepted or changed it since. Preserve it unless the human's request names the field or the edit:

- titles and descriptions of existing pull requests, issues and releases
- human-authored comments and review responses
- labels, milestones, assignees, reviewer assignments and other externally visible metadata

Authorization to implement, commit, push, synchronize branches, repair CI, address review findings or reach merge readiness, or to refresh, update, synchronize, fix or prepare a pull request for merge, leaves its title and description as they are. Such generic pull request instructions do not authorize a push either; that needs an explicit instruction or an authorized delivery workflow. Authority over the title does not cover the description, or the reverse; a request to regenerate both covers both. When they become inaccurate or incomplete, report the discrepancy and recommend a correction without applying it; an optional editorial improvement never blocks the task. An authorized edit follows the skill that owns the workflow and preserves unrelated human-authored content unless a complete replacement is explicitly requested. An authorized request to create a pull request includes its initial title and description.

Continue all independently authorized work without interruption, and ask only when an unresolved authorization decision materially prevents completion.

## Git Operations Safeguards

Never commit or push without explicit authorization: approval of the current request, a task-scoped grant, an explicit [delivery request](#delivery-lifecycle), or `yolo` or `auto` attached to an explicit commit, lifecycle, PR or repository-protection request, within that request's boundary. Silence, urgency or momentum is never approval, and bare `yolo` or `auto` authorizes nothing. Approval never transfers from one operation to another.

- **Commits**: ask before staging and committing unless the same explicit commit request includes `yolo` or `auto`, or a grant, lifecycle or delivery authorization covers it. Then present the plan as status and continue without a second question or a pending plan; review, scope, identity, message-validation and post-commit checks still apply.
- **Remote**: never push, pull, fetch or otherwise contact `origin` or any remote without explicit instruction. An explicit PR request authorizes read-only remote preparation; PR writes follow [PR Skill Routing](#pr-skill-routing). An explicit delivery request authorizes the remote operations of the [Delivery Lifecycle](#delivery-lifecycle). An explicit repository-protection request, such as `/git-remote-protect yolo`, authorizes the remote reads and protection writes that `git-remote-protect` permits for it, never weakening an existing protection.

### Local Commit Authorization

An explicit grant to execute a delegated implementation, orchestration or worktree merge lifecycle may include the local commits it needs; a request only to implement, review or investigate does not. A grant names its delivery scope: a task, feature, delivery, workspace, delegated contribution or defined set of child worktrees, without enumerating worktrees, branches or paths. Paths, worktrees and branches inside it may be discovered, and created only in an authorized worktree workflow; the orchestrator ensures each belongs to the delivery. Within the scope, an implementation agent commits its validated changes on its own task branch, and an orchestrator may relay the grant without widening it and create merge and conflict-resolution commits, without per-commit approval. Commit only the delivery's changes; unrelated changes, including another agent's uncommitted files, stay untouched. Every commit, merges included, goes through `git-visual-commits` in auto-approval mode with its checks. A grant is never extended by inference.

### Worktree Ownership and Coordination

Agent worktrees are short-lived, disposable execution environments; the integrated contribution is the deliverable. Once a selected source is integrated and validated, its worktree and local branch have fulfilled their purpose and are removed automatically, whoever created them.

Development is human-led, and simplicity is the default. Work directly in the current worktree and branch, and parallelize safe operations inside it. Create branches or worktrees only when the maintainer explicitly requests or authorizes a worktree-based workflow; worktrees the maintainer created are theirs, so work in the one you started in. Never hand workspace coordination, integration or cleanup back to the maintainer. Before leaving a worktree workflow, report uncommitted changes, unmerged branches and remaining worktrees to their owner, and never discard changes or delete worktrees without authorization. Selection for an authorized integration is that authorization. Authorized orchestration follows the single-writer rules in [Git workflow details](CODING_STANDARDS.md#git-workflow-details); `git-worktree-merge` owns the procedure.

**The branch of an assigned worktree is authoritative for the task.** When execution begins inside an assigned worktree, work on its existing branch and keep its name. A branch name proposed in an implementation brief does not authorize replacing, renaming or switching that branch; report the difference and continue. Branch creation instructions apply only when no existing task branch or explicit worktree assignment satisfies the request. Keep the workstream branch distinct from its integration target: a brief that names a version or feature branch as the destination says where the work is merged later, not where it is done.

### Lifecycle Authorization

A complete worktree merge or orchestration lifecycle is authorized by a grant naming its delivery scope, or by `yolo` or `auto` attached to an explicit lifecycle request such as `/git-worktree-merge all children auto`. It covers the scoped local operations: coordination, finalization, local commits, merges, conflict resolution, validation and safe cleanup, and may be relayed within that scope. It never bypasses review, validation, single-writer, integration or cleanup gates; report an unresolved gate as a blocker. Cleanup of the selected sources needs no ownership check or further confirmation, only the safeguards `git-worktree-merge` defines. It never authorizes force deletion, discarding work, removing unrelated resources, remote interaction, protected-branch changes, PR publication, releases or deployment.

### Delivery Lifecycle

An explicit delivery request is `/git-remote-deliver` without `--assess` or `--monitor`, or a sentence that asks to deliver a branch or pull request, such as `Please deliver this branch yolo`. Asking to implement, fix, finish or prepare something for merge is not one, and neither is the delivery scope that a [local commit](#local-commit-authorization) or [lifecycle](#lifecycle-authorization) grant names. A delivery request authorizes, for the branch or pull requests it selects, commits of the approved work and its corrections, their normal push, creation of a missing pull request, bounded retries of transient CI failures, and replies to and resolution of automated review threads. It does so without further approval, with or without `yolo` or `auto`, for every repair round until the work is ready for a human merge, a decision is genuinely the human's or the human withdraws it. With `--ask`, or when the human asks to be asked, one approval covers each round. Commits, pushes and pull requests still go through `git-visual-commits` and `git-remote-pr`, with one approval ID per plan that binds what is executed to what was planned. A failed plan is never executed again, and its replacement needs no new authorization while it publishes the same work. It never covers merging, existing pull request metadata, threads in which a person took part, weaker gates or protection, releases, deployment or cleanup.

### Remote Governance

Local authorization never implies pushing (task branches included), creating, updating or merging pull requests, modifying or merging into the protected default branch, publishing releases or deploying. Integration into shared or protected branches follows the PR-based Scaled Trunk-Based Development route and its own approvals.

## Local Shell Execution

Agents may use any appropriate local shell. When using PowerShell syntax or executing a `.ps1` script locally, use PowerShell 7+ through `pwsh`; never invoke `powershell` or `powershell.exe`. This does not prescribe GitHub Actions shell choices.

## Measurement first

Record a before and an after for every optimization, captured before the first edit, and report both. See [Measurement](CODING_STANDARDS.md#measurement).

## Local Install Sync

Repo-managed skills live in `skills/<name>/`, the source of truth, and in `~/.claude/skills/<name>/`, `~/.agents/skills/<name>/` and `~/.gemini/antigravity-cli/skills/<name>/`. As the last action before a completion message, after the final edit, run `pwsh -NoProfile -File ./tooling/sync-skill-install.ps1 -Prune -Skill <name>` and report its output in that response. The sync is a mirror: it adds, updates and deletes until each install equals `skills/<name>/`, so always pass `-Prune`; deleting install files that the repository no longer has needs no separate approval. Never claim a sync from memory, an earlier turn or a partial copy. Mirror a change made in an install back into `skills/<name>/` first. A rename updates all four locations, and the folder name matches the `name:` frontmatter. See [Install sync](CODING_STANDARDS.md#install-sync).

## README Sync

After changing a skill (`SKILL.md`, `FORMS.md`), `AGENTS.md` or `CODING_STANDARDS.md`, update `README.md` before the task is done so its skill catalog, install examples and overview reflect the current skills. A new skill without a README entry is incomplete. Maintain `README.md` through human and agent review rather than coupling human-facing prose or catalog entries to deterministic validation assertions.

## Completion gates

Treat follow-up work that guidance, an active skill or a conversation summary marks as pending, critical or blocking as the task's completion checklist. Before any completion message or claim that verification succeeded, reread the active skill and the summary's pending items, then run each required script, validator or maintenance step, or report its exact command, exit code and blocker. Editing files does not complete a script-backed workflow. For `dotnet-docfx-digest`, `dnx Codebelt.Agentic.Cli --yes -- docfx-agents` and `dnx Codebelt.Agentic.Cli --yes -- docfx --build-api-model --validate-samples --verify-docfx-build` block completion when required. After editing a repo-managed skill, the install sync runs last. Never report completion before a terminal result exists and has been checked.

## Published Capability Contract

Downstream consumers must use the published `Codebelt.Agentic.Cli` capability contract. Any requirement to retrieve and execute internal source files from another repository constitutes an architectural exception that must be explicitly surfaced, justified and approved before adoption.

## Markdown Prose Formatting

Do not hard-wrap prose to a column width. Keep paragraphs and list items on continuous lines, break only where Markdown structure requires it, and remove hard wrapping from prose you touch.
