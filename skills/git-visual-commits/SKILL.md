---
name: git-visual-commits
description: >
  Use when the user asks to stage or commit changes, write, suggest, or review a commit message, or says `git bot commit`, `git commit`, or `git our commit`. Treat commit wording as an automatic trigger for this skill, not as a casual hint. `yolo` and `auto` only modify an explicit commit request.
---

# Git Visual Commits

![Git Visual Commits](https://raw.githubusercontent.com/codebeltnet/agentic/main/assets/skills/git-visual-commits/hero.jpg)

Before running any `dnx` command in this skill, read [references/sdk-launcher.md](references/sdk-launcher.md) and apply it.

This skill drives the entire git commit workflow — reviewing changes, grouping them logically, composing messages, committing, and verifying. It supports three identity modes: bot-attributed (`git bot commit`), human-attributed (`git commit`), and collaborative (`git our commit`), plus a dedicated read-only **Suggestion Mode** (`suggest`) that returns one validated plain-text commit subject without modifying the repository.

## Working-tree Scratch Isolation

Treat the active repository as the subject of review, never as scratch storage. Do not create or leave ad-hoc files or directories there for captured diffs, command output, logs, notes, draft messages, or intermediate state. In particular, never redirect a diff to repo-relative paths such as `diff.txt`, `git-diff.txt`, `status.txt`, `*.log`, `tmp/`, or `.cache/`.

- Keep `git status`, `git diff`, and related inspection output in the terminal or memory by default. Size large tracked changes with `git diff --stat` / `git diff --staged --stat` first, then inspect specific paths or other bounded sections instead of dumping an unbounded full-worktree diff.
- If output must be persisted for a concrete reason, use a unique absolute path under the operating system's temporary directory (for example, `[System.IO.Path]::GetTempPath()` / `$env:TEMP`) or another session-storage location. Before any redirection, `Out-File`, `Set-Content`, `Tee-Object`, or tool output-file option, resolve the destination and verify its physical location is outside the project and all worktrees, including symlink/junction targets. If it cannot be verified, keep the output in the terminal or memory instead.
- This applies in every mode, including `yolo`, plan-only, and recovery. Never let truncation workarounds or host-created output land in the project folder, any worktree, `.git/`, or ignored directories such as `.bot/`, `tmp/`, and `.cache/`, even briefly.
- Refresh `git status --short --untracked-files=all` after inspection and before the final report. Remove only scratch artifacts created by this workflow, verify they are gone, and never delete a pre-existing or user-authored untracked file merely because its name looks temporary.

## Critical Rules

### Invocation Routing Lock

- An explicit `git bot commit`, `git commit`, or `git our commit` phrase is an authoritative request to use this skill. Do not substitute a changelog, release-note, squash-summary, or generic commit workflow.
- Interpret `Please do a git bot commit yolo` as `git bot commit` identity plus auto-approval for the full current worktree. `yolo` is not the commit message, and it does not request a changelog.
- That exact combination is also an instruction to complete the commit workflow in the current turn after the required checks pass.
- Equivalent word order and punctuation, such as `git bot commit, yolo` or `yolo — do a git bot commit`, preserve the same routing when both the explicit commit command and modifier are present.
- Treat `suggest` or a request to suggest a commit message (such as `git commit suggest`, `git bot commit suggest`, `Please suggest a git commit message.`, `Suggest a one-line commit message.`, `/git-visual-commits suggest`, and natural variations in punctuation, capitalization, or wording) as read-only [Suggestion Mode](#suggestion-mode-read-only), which takes precedence over per-request and session-level `yolo` and `auto`.
- A competing skill may run only when the user also explicitly requests its distinct output, such as updating `CHANGELOG.md`, drafting release notes, or producing a squash summary.

### Full-Skill Read and Subject Lock

Before running any Git command or composing a subject, read this `SKILL.md` completely from the first line through EOF, then read in full each bundled reference at the point your mode requires it. A metadata preview, excerpt, cached recollection, or partial read is not sufficient. If a tool truncates a file, continue from the first unread line until EOF before proceeding.

| Reference | Read it |
| --- | --- |
| [references/commit-language.md](references/commit-language.md) | in every mode, before choosing any emoji or prefix |
| [references/sdk-launcher.md](references/sdk-launcher.md) | in every mode, before the first `dnx` command |
| [references/grouping-examples.md](references/grouping-examples.md) | when two or more changed paths are in scope for a commit plan, before classifying them in Step 2 |
| [references/commit-execution.md](references/commit-execution.md) | when executing commits, before staging anything in Step 5 |

Read these files directly from this skill's own `references/` folder; never run broad filesystem scans (such as `find /`) or background searches to locate them, and do not treat a missing repo-root `references/` folder as a blocker. If a required reference is genuinely unreadable in the skill folder, stop and report that blocker instead of guessing.

The first visible character after the emoji and its single separator space must be lowercase. This is a blocking requirement, not a style suggestion. Every proposed subject must have this exact default shape:

```text
<emoji><one ASCII space><lowercase-beginning description>
```

After selecting the emoji, run the bundled deterministic validator before showing the subject in a plan and again immediately before passing it to Git:

```text
dnx Codebelt.Agentic.Cli --yes -- validate-commit subject --subject '<subject>'
```

Add `--prefix-mode Required` only when the user explicitly requested the conventional-prefix combo. The validator requires .NET 10+ SDK, prints JSON on stdout and problems on stderr, and must exit successfully; if it reports a problem with the subject, fix the subject and rerun it. Never show, commit, or preserve an invalid subject. `yolo` and `auto` do not bypass the full-read or subject-validation locks.

The validator checks structure (one Unicode emoji sequence, one ASCII space, lowercase description start, opt-in prefix contract, 70-character maximum) without restricting emojis to the bundled tables; semantic selection still comes from the reference and the actual diff.

### Identity Lock

- If the user asked for `git bot commit`, you must use `git bot commit`.
- If the user asked for `git commit`, you must use `git commit`.
- If the user asked for `git our commit`, follow the attribution workflow and then use the matching command per group.
- Never silently downgrade a requested `git bot commit` to `git commit`.
- If the required `git bot` alias is unavailable, halt and report that exact blocker instead of falling back to human identity.
- Exception: read-only Suggestion Mode executes no commit command and therefore never requires a configured `git bot` alias or bot identity.

### Co-Authored-By Trailer Lock

- `Co-authored-by` trailers are forbidden by default across `git commit`, `git bot commit`, and `git our commit`. Never emit or preserve harness-injected coding-agent trailers such as `Claude`, `Copilot`, or `Freebuff`.
- Allow a `Co-authored-by` trailer only when the user explicitly requests it and `validate-commit trailers --allow-verified-co-authors` deterministically verifies via `gh` that the trailer resolves to a GitHub `User` account (`type: User`, not `Bot`, `Mannequin`, or unmapped). If verification fails or `gh` is unavailable, remove the trailer.
- Run `dnx Codebelt.Agentic.Cli --yes -- validate-commit trailers --message '<message>'` before committing and `validate-commit trailers --commit HEAD` after every commit, adding `--allow-verified-co-authors` only when the user explicitly requested a verified collaborator trailer. If a hook or harness injected an unrequested or unverified trailer, amend the commit to remove it and re-verify before reporting success. `yolo` and `auto` do not bypass this lock.

### Direct Git Execution and Fail-Fast Tool Validation

- For identity-sensitive commit work, use direct shell or terminal git execution rather than wrapper tools that may bypass aliases, alter commit behavior, or hide the exact command.
- Validate the commit path before the first commit: confirm alias availability, confirm the tool can execute the requested identity mode (especially `git bot commit`), and confirm post-commit verification commands work.
- Keep one direct git execution path throughout the commit flow unless a verified blocker forces a pivot.
- If the first attempt produces a wrong author, broken body format, or other identity-path mismatch, treat it as a tool-path failure: preserve the worktree safely, pivot immediately to direct shell git, and then repair the commit instead of retrying a broken wrapper.

### Auto-Approval Guard

`yolo` or `auto` inside an explicit commit request skips the Step 4 approval wait for that request. `enable yolo mode` or `enable auto mode` keeps it active until the user disables it. An active delivery that the user requested through `git-remote-deliver` counts as such a request for the paths that it hands over, in every repair round; when the user asked to be asked, their approval of the round counts instead. Auto-approval applies to all identity modes and skips user confirmation only. It never skips:

- skill activation
- the full-skill read
- identity selection
- semantic classification and grouping
- mixed-scope validation
- deterministic subject validation
- deterministic trailer validation
- post-commit verification, including the author check

In auto-approval mode, the user's `yolo` or `auto` is already the approval for this commit request. After the required checks pass, execute the commit command(s) in the same turn. Do not ask "Proceed?", "Should I commit?", or any equivalent confirmation question, and do not return a plan as if approval were still pending. Stop only for a concrete blocker such as a missing alias or failed validation, and report that blocker directly.

If the user did **not** say `yolo` or `auto`, session-level auto mode is not already enabled, and no active delivery hands over the commit, do **not** run any commit command yet. You must stop after Step 4, present the plan, and wait for approval.

### Default Scope Rule

Without narrowing language, `git bot commit`, `git commit`, and `git our commit` cover the **full current worktree**: all staged, unstaged, deleted, renamed, and non-ignored untracked files visible in `git status`, including files inside new directories. Group that full worktree by semantic intent; never silently narrow to recently touched files. `yolo` removes the approval wait without narrowing scope.

Narrow scope only when the user explicitly names a path, file, module, project, or slice, uses limiting language (`just`, `only`, `for this`, `for X`, `commit the README changes`), or asks for a subset plan.

Use the expanded Step 1 inventory as the scope of record (`git diff` omits untracked files). Untracked status alone is neither an exclusion nor a reason to ask permission. Respect `.gitignore` for untracked files (never force-add ignored files); already tracked files remain in scope even if now matched by an ignore pattern.

### Recovery Safety Rule

- Before any destructive recovery command, inspect the current git state again with commands such as `git status`, `git diff`, `git diff --staged`, and when relevant `git reflog`.
- Prefer non-destructive recovery first: targeted unstaging, precise re-staging, or `git stash` when you need to preserve work before changing tactics.
- Do not use broad restore or hard reset commands as a first recovery move just because a commit attempt went wrong.
- If recovery is needed because the execution path itself was wrong, stabilize the worktree first, then switch tools; do not continue digging with the same failing approach.

### Approval and Clarification Lock

- User feedback that something is "wrong" is not, by itself, permission to edit files, revert changes, amend commits, or regroup the plan.
- If the feedback could refer to multiple things such as the emoji, prefix, subject, body, grouping, or the underlying code change, ask one concise clarification question before changing anything.
- Preserve the current approved worktree and staged state until the user explicitly asks for a fix, revert, amend, or regrouping.
- Do not treat frustration, urgency, or strong wording as implicit authorization to undo work on the user's behalf.

### Commit Language Lock

- Treat the inspected reference as the default guide for emoji meaning and the source of truth for allowed prefixes. Its emoji tables are examples, not an allowlist. Honor explicit user emoji choices and repository conventions; use other Unicode emojis when they better express the actual change, including in non-coding repositories. Correct mismatches before presenting the plan instead of waiting for the user to catch them.
- Treat community health, changelog, and release-status communication as `💬` intent by default. Do not collapse that category back into generic `📝` or `📚` docs wording when the main audience is humans reading repo health or release status.

### Post-Commit Verification

After every commit, run each check and compare it with what was requested:

```text
git log --oneline -5
git log -1 --format=%s
git log -1 --format="%an <%ae>"
git log -1 --format=%B
dnx Codebelt.Agentic.Cli --yes -- validate-commit trailers --commit HEAD
```

- **Subject**: run `validate-commit subject` against the exact stored subject.
- **Author**: it must match the requested identity mode.
- **Body**: it must be readable prose with real line breaks, without literal escape sequences such as `\n`, and not hard-wrapped mid-sentence just to satisfy a column limit.
- **Trailers**: apply the [Co-Authored-By Trailer Lock](#co-authored-by-trailer-lock).

If any check fails, treat the commit as invalid and amend it immediately, then re-verify before reporting success, instead of merely warning about it. A wrong author or ignored alias is a tool-path failure: correct the path first, as described above.

### Umbrella Commit Rejection

Reject a single umbrella commit when the diff spans multiple intents such as:

- skill instructions (`SKILL.md`, `FORMS.md`, `references/`, `evals/`)
- scaffold/template/runtime files (`assets/`, scaffold helper scripts)
- validation/tooling (`scripts/`, repo validators)
- repo docs or repo policy (`README.md`, `AGENTS.md`, `CONTRIBUTING.md`)

`yolo`, small file count, or "the changes are related" are not valid reasons to collapse these into one commit.

## Prerequisites

The `git bot commit` command requires a one-time alias setup in your global git config. Run this once per machine:

```bash
git config --global alias.bot '!git -c user.name="<bot-name>" -c user.email="<bot-email>"'
```

Replace `<bot-name>` and `<bot-email>` with the identity you want AI-authored commits to appear under.

If `git config --global --get alias.bot` returns nothing when the user asked for `git bot commit`, stop and report that the bot alias is missing. Do not proceed with `git commit` as a fallback.

---

## When to use `git bot commit` vs `git commit` vs `git our commit`

In all cases, **the AI does all the work** — reviewing changes, grouping them logically, composing the message, staging files, and running the command. The only difference is which identity the commit is attributed to; message format, emoji conventions, and grouping are identical.

| | `git bot commit` | `git commit` | `git our commit` |
|---|---|---|---|
| **When** | User asks the AI to commit (e.g. "commit your changes", "do a git bot commit") | User asks to commit under their own identity (e.g. "please do a git commit") | User says "our commit" or the work was collaborative (both human and agent edited files) |
| **Who gets credit** | Bot alias (e.g. `aicia[bot]`) | Human's default git profile | Agent analyzes authorship, human picks attribution |
| **Command** | `git bot commit -m "..."` | `git commit -m "..."` | Either, based on human's choice |

### How `git our commit` works

When the user says "our commit", analyze which changed files were agent-authored, human-authored, or mixed/unclear. Group by semantic intent first, then assign each all-agent group to `git bot commit` and each all-human group to `git commit`. For mixed/unclear groups, ask who should be the author. Present the attribution beside every planned commit; the user may override it. Do not add `Co-authored-by` trailers because the pull-request flow already records collaboration.

Never add or modify git remotes. Never set `git user.name` or `git user.email` locally.

---

## Commit Message Format

Default format:

```
<emoji> <short description>

<body>
```

Only when the user explicitly asks for an emoji plus conventional-commit combo:

```
<emoji> <prefix>: <short description>

<body>
```

- **Emoji** comes first — selected using `references/commit-language.md` as guidance, with other Unicode emojis allowed
- **Prefix** is omitted by default. Only add one when the user explicitly asked for an emoji plus conventional-commit combo. When combo mode is active, the prefix is lowercase (see `references/commit-language.md`) — **never use `feat:`**. Maintainers keep that reference byte-for-byte identical to the `git-visual-squash-summary` copy
- **Description** begins with a lowercase letter, uses imperative wording, and keeps the full subject to at most 70 characters (including emoji and any explicit-request prefix)
- **Body** is included by default — a short paragraph explaining *why* the change was made, not just *what* changed. Separate from the subject with a blank line. Do **not** hard-wrap commit bodies at 72 characters; keep short bodies as normal prose and add line breaks only when they improve readability. Can be suppressed with `no-body` (see below).
- One logical change per commit — don't bundle unrelated things

### Source Discipline for Explanations

Anchor emoji, prefix, and grouping explanations to sources inspected in the current session. Distinguish verified sources from inference, and never claim that a document, attachment, screenshot, or image contained guidance unless you verified it.

---

## No-Body Mode

Commits include a body by default. `no-body` or `tmi` suppresses it for one request; `enable no-body mode` or `enable tmi mode` keeps subjects-only until disabled. This mode suppresses only the body. Subject, emoji, prefix, classification, grouping, and validation rules still apply. It governs commit execution only and is independent of `suggest`.

---

## Suggestion Mode (Read-Only)

Use this mode whenever the user invokes `suggest` or asks for a commit message suggestion — including `git commit suggest`, `git bot commit suggest`, `Please suggest a git commit message.`, `Suggest a one-line commit message.`, `/git-visual-commits suggest`, and natural variations in punctuation, capitalization, or wording.

### Read-Only Guarantees

- Stay strictly read-only with respect to the repository. Never run `git add`, `git commit`, `git bot commit`, `git push`, or create, modify, or delete any file (including scratch files) in the repository.
- Never ask for commit approval, present a multi-commit plan, or run `validate-commit trailers` or post-commit verification.
- Never require a configured `git bot` alias or bot identity, even for `git bot commit suggest`.
- Always take precedence over per-request and session-level `yolo` and `auto` modes.
- Remain independent of `no-body` and `tmi`, and never implicitly activate another lifecycle skill.

### Change Selection Precedence

Resolve the inspected scope in strict order:

1. **Explicitly requested files or changes** — inspect the exact paths, files, modules, or diff slices named by the user.
2. **Staged changes when present** — check `git diff --staged --name-status`. When staged changes exist, inspect the staged diff (`git diff --staged -- <path>`) and do not pull unrelated unstaged or untracked files into the suggestion.
3. **Working-tree changes otherwise** — when nothing is staged, inspect the full working tree via `git status --short --untracked-files=all`, read tracked diffs (`git diff -- <path>`), and read relevant non-ignored untracked files directly (respecting `.gitignore`).

Always inspect the actual changes before choosing the emoji and description. When the resolved scope contains unrelated intentions or multiple distinct changes (such as a code fix paired with a documentation or configuration update), reflect all material parts concisely in that single subject within 70 characters rather than switching to a multi-commit plan or silently dropping a material change just to simplify the subject. When no meaningful changes exist in the resolved scope, return **only** one concise plain-text diagnostic line (for example, `No uncommitted changes to suggest a commit message for.`) as your entire response — no setup recaps, repository paths, or extra prose — and never fabricate a commit message.

### Subject Validation and Output Contract

1. Read this `SKILL.md` through EOF, then read `references/commit-language.md` and `references/sdk-launcher.md` directly from this skill's own directory (never run `find /`, broad filesystem scans, or background searches to locate them).
2. Compose one subject using the same canonical rules as commit execution: Gitmoji-first selection with extended emoji fallback when Gitmoji has no suitable match, actual Unicode emoji, exactly one ASCII separator space, lowercase imperative opening, maximum 70 characters including emoji and separator, exact casing for technical names, and no conventional prefixes unless explicitly requested.
3. Choose the emoji from the primary semantic intent of the actual diff. Never use `✨` as a generic default or uncertainty fallback; reserve `✨` strictly for genuinely introduced functionality.
4. Validate the exact subject before responding using the launcher in `references/sdk-launcher.md`:

```text
dnx Codebelt.Agentic.Cli --yes -- validate-commit subject --subject '<subject>'
```

Add `--prefix-mode Required` only when the user explicitly requested a conventional-prefix combo. Fix any failure and rerun the validator. If `references/commit-language.md` or the validator cannot be accessed, return one concise plain-text diagnostic naming the blocker instead of returning an unvalidated subject.

5. Run a final read-only `git status --short --untracked-files=all` in the target repository to verify that no files were staged, committed, modified, or created.
6. On success, return **only the exact subject string accepted by `validate-commit subject` verbatim** as your entire response — never change the emoji or wording after validation succeeds without re-running `validate-commit subject`, and include no Markdown, no code fences or backticks, no prepended status emoji or label, no explanations, no headings, no tables, no bullet lists, no alternatives, and no notes, repository paths, validation summaries, or setup recaps.

Example output:

```text
⬆️ update Microsoft.Testing.Platform to 2.5.3
```

Stop immediately after returning that line. Do not continue into the commit workflow below.

---

## Commit Workflow

### Step 1: Review changes

From the repository root, run `git status --short --untracked-files=all` to enumerate individual paths even when Git configuration hides untracked files. Keep this inventory through final verification. For programmatic parsing, use `git status --porcelain=v1 --untracked-files=all -z` and parse NUL-delimited records, including rename pairs; do not split filenames on whitespace.

Start tracked-change inspection with `git diff --stat` and `git diff --staged --stat` so you can size the review before reading full hunks. Then inspect tracked files with path-specific `git diff -- <path>` and `git diff --staged -- <path>` calls; batch only small related sets when the output stays bounded. If terminal inspection is still insufficient, persist the needed diff only as [Working-tree Scratch Isolation](#working-tree-scratch-isolation) allows, and delete it before completion.

Inspect every untracked file directly with an appropriate text or binary viewer. An empty diff does not mean a clean worktree. Do not stage files just to make them appear in a diff.

Inspect the **entire current worktree** unless the user explicitly narrowed scope, as the [Default Scope Rule](#default-scope-rule) defines.

Before planning commits for `git bot commit` or other identity-sensitive flows, also verify the execution path itself as described in [Direct Git Execution and Fail-Fast Tool Validation](#direct-git-execution-and-fail-fast-tool-validation).

### Step 2: Classify changes

Before composing any commit message, bucket every path in the Step 1 inventory by its **semantic intent** — not its tracking status or file type. Read the actual diff for tracked files and contents of untracked files and ask: *"What is this change trying to accomplish?"* Two files of the same type (e.g. two test files) may have completely different intents and belong in separate commits.

Use the inspected commit-language reference as the meaning source, not your gut, and derive categories from the actual diff rather than a fixed set. Sparkles (`✨`) is only for a capability that did not exist before; it is never a generic default or uncertainty fallback. When two or more paths are in scope, read [references/grouping-examples.md](references/grouping-examples.md) now for example categories and the distinctions that most often go wrong; a single changed path does not need it.

A supporting change, such as a guard, regression test, or helper that exists because of a behavioral change, shares that change's intent and category. Files with different semantic intents almost never belong in the same commit.

### Step 3: Group into logical commits

The governing principle is **atomicity of intent**: each commit carries one complete intent that can be understood, reviewed, and reverted on its own.

- **Keep together** a behavioral change and the guard, regression test, or supporting implementation that directly belongs to it. Describe the commit by its primary change. Different files, implementation techniques, or emoji categories alone are not a reason to split.
- **Keep apart** changes that would still make sense without each other, even when they share a file type, directory, or emoji. If you need "and" to join two unrelated purposes in one sentence, it's likely two commits.

Temporal proximity is not a grouping signal. Changes made in the same round, same editor session, or same PR are still separate commits when their rationale, audience, or lifecycle role differs.

For every proposed commit, verify that all files share the same *rationale*, using the splitting signals in `references/grouping-examples.md`. When only two files changed but their rationales differ, **explicitly state that two commits are warranted** in the commit plan. Small file count does not justify bundling.

#### Single-category context quality gate

When more than one file is changed and your first classification puts every changed file into one semantic category or commit bucket, stop before Step 3 and run this gate. Exactly one changed file is the only fast-path exception; skip this gate for that case.

Follow the audit under "Single-category audit" in `references/grouping-examples.md`: confirm you read this whole skill through EOF in this session, refresh the inventory, review every path again, and consider whether any path has an independent intent. If the full read is in doubt, redo it and restart Step 1 and Step 2.

Only keep one category after this audit if every path still has one rationale. Put a visible line in the commit plan, or under auto-approval in the completion report, such as `Quality gate: 3 files, one category retained; full skill read, full diff review, per-file rationale check, and alternative-category check confirmed.` If any check fails or any file has a materially different intent, split the groups and rerun the normal validation. `yolo` and `auto` do not bypass this gate.

#### Mixed-scope guard

After grouping, validate each proposed commit. If a single commit contains files from **three or more different categories** from Step 2 (e.g. docs + package props + solution files + API removals), **force a split**. A commit that touches documentation, build configuration, and source code at the same time is almost always an umbrella commit that should be broken apart.

This guard runs unconditionally — including in auto-approval mode.

#### Documentation separation rule

Documentation files (`CHANGELOG.md`, `AGENTS.md`, `README.md`, `CONTRIBUTING.md`, release notes) are **separate-by-default**. They only belong in the same commit as non-doc files when the commit is explicitly documentation-focused (e.g. `📝 add api usage guide` where the docs are the point, not a side effect).

#### Detailed grouping rules

Apply the release-adjacent splitting rule, the rename-versus-removal distinction, and the repository examples from `references/grouping-examples.md` alongside the guards above.

### Step 4: Present commit plan for review

Before staging or committing anything, present the full commit plan:

```
1. 🚚 rename auth module to identity
   Files: src/Auth/ → src/Identity/, README.md

2. ✅ add integration tests for identity module
   Files: tests/Identity.Tests/
```

Validate every emoji and prefix against `references/commit-language.md` and run `validate-commit subject` on every exact subject before rendering the plan (stripping prefixes unless combo mode was explicitly requested). Fix failures first; a plan with an unvalidated subject is invalid, including in auto-approval mode.

Reconcile the plan's exact path lists against a fresh Step 1 inventory before presenting it so every in-scope path is accounted for (splitting a file across groups must account for all its changes; record explicit user exclusions separately). Show a coverage line such as `Scope: 7 changed paths (3 untracked), 7 planned, 0 omitted.` Counts supplement path comparison; apply this check in every mode, including single-file and auto-approved requests.

**If auto-approval is active** (`yolo`/`auto` or session auto mode), print a short status summary and proceed immediately to Step 5 in the same turn:

```
Auto-committing: 🔧 build config → 🚚 rename auth to identity → 💬 update changelog
Scope: 7 changed paths (3 untracked), 7 planned, 0 omitted.
```

**Otherwise**, Step 4 is a hard stop: wait for explicit approval, apply requested adjustments and re-present the plan, and use the [Approval and Clarification Lock](#approval-and-clarification-lock) for ambiguous feedback.

Validate each message against its file list before committing: `💥` / breaking-change subjects require most staged files to implement or document that break (split build/CI/tooling files), and the subject must match every staged file consistently (split renames from compatibility-shim removal).

### Step 5: Stage and commit each group

Once approved or auto-approved, read [references/commit-execution.md](references/commit-execution.md) before staging anything and follow its sequential staging, multiline-body, validation (`validate-commit subject` and `validate-commit trailers --message`), and commit procedure using the requested identity (`git bot commit`, `git commit`, or the chosen `git our commit` command).

### Step 6: Verify

After each commit, run [Post-Commit Verification](#post-commit-verification) and reconcile recorded paths per `references/commit-execution.md`. After the last group, reconcile remaining status against the Step 1 inventory and explicit exclusions; a full-worktree request is complete only when no in-scope changes (including untracked files) remain.

Under auto-approval, include the `Quality gate:` line in the completion report for each commit that passed the single-category gate, because hosts may hide text written between tool calls. Omit it when the gate did not run (such as a single changed file).

---

## Branching (for reference)

When explicitly requested, use `[version]/[description]` (for example `v1.2.0/admin-dashboard`). Do not create, rename, or delete branches unless the user explicitly asks.
