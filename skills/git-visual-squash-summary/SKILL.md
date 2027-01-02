---
name: git-visual-squash-summary
description: >
  Use when the user wants a read-only, ready-to-paste grouped squash-and-merge or PR branch summary from a commit range or the current feature branch. Do not use to mutate history, write changelog or release notes, execute commits, or summarize a single commit message.
---

# Git Visual Squash Summary

![Git Visual Squash Summary](https://raw.githubusercontent.com/codebeltnet/agentic/main/assets/skills/git-visual-squash-summary/hero.jpg)

This skill turns a stack of commits into a curated grouped summary without touching the index, the worktree, or git history. It is the wording companion to `git-visual-commits`: same emoji-first language, with conventional prefixes only when the user explicitly asks for that combo, optimized for the grouped summary shown beneath a PR title or in a squash-and-merge description field.

This skill is non-mutating: it inspects committed history and diffs with read-only commands, then returns grouped summary lines only. Keep inspection output in the terminal; never create repo-local scratch files to capture diffs, logs, notes, or intermediate summaries. The one file it may keep is the temporary [progress record](#progress-record), always outside the repository.

This skill answers one question: **What would this branch effectively do if it were squashed into one commit now?** The default scope is the full current feature branch; a narrower range applies only when the user names one. Full means every distinct surviving change from every contributor. There is no total line limit; the 72-character limit applies to each line only.

## Start Here: The First Response Is the Summary

A bare invocation such as `git-visual-squash-summary` or `/git-visual-squash-summary` is itself a complete request, and so is any squash-summary request. The skill mutates nothing and Step 1 derives the scope, so act directly: run Step 1 first and make the finished summary the first thing the user sees. The summary is the acknowledgment. `yolo` and `auto` approve mutating workflows and play no part here.

A response from this skill is one of exactly four things:

1. The grouped summary lines. This is the normal case and covers nearly every invocation.
2. `No branch changes to summarize.` when the comparison that Step 1 resolved is empty.
3. One direct question naming the missing base branch or range, asked only when Step 1 could not establish a comparison.
4. A concise blocker identifying the evidence that stayed inaccessible after the available recovery, or the CLI report from `references/sdk-launcher.md` when its recovery did not help.

Anything else, such as restating these instructions, announcing a plan, reporting partial progress, or offering to generate or continue the summary that was just requested, is a failed invocation. When a drafted sentence starts with "I will" or "Would you like", replace it with the next command.

## Finish in the Same Run

The request already authorizes the complete scope. Its size decides how to read, never whether to continue. Commit, file and line counts, an estimated number of batches or tool calls, and expected context pressure or compaction are planning inputs, not blockers. Batching, retries, progress records and recovery are yours to decide: never ask the user to narrow the range, approve batching or authorize continuation.

Before ending the run, check in this order:

1. The outcome is complete: every path is read, every outcome is covered and the validator accepted the lines. Return them.
2. It is incomplete, but an available read-only operation can still advance it. Perform that operation now, then check again.
3. It is incomplete and nothing available can advance it. Only then return the question or blocker that the list above allows.

A finished batch, a saved progress record, a partly read file, a high percentage, a compacted context, a draft with a list of what is unread or unvalidated, and a wish to resume in a fresh turn are intermediate states. Whatever such a caveat would name is the next operation. Ending there abandons the request, because nothing resumes until the user comes back. Let the host compact the context when it needs to and carry on afterwards. A limit counts as a blocker only once it has actually stopped an operation and recovery has failed, never because you expect it. If the host shows interim text, keep it to one line beside the next tool call.

## Deterministic Reduction Model

Use this model for every resolved scope:

```text
Result = semantic_delta(from, to)
History = provenance used to explain Result
```

History is evidence; the resulting state is truth. Reduce first, interpret second, summarize last:

```text
resolve scope
    ↓
compute cumulative delta
    ↓
eliminate reverted / cancelled / superseded work
    ↓
identify surviving semantic outcomes
    ↓
consult history for intent and terminology
    ↓
group related surviving outcomes
    ↓
render and validate grouped summary lines
```

Classify the cumulative result. Do not classify commit 1, then commit 2, then commit 3 and merge duplicate prose afterward. That approach preserves contradictory intermediate states.

## Rules

These hold throughout the workflow; each step below owns its own details.

- Use only `inspect-branch`, `validate-commit summary` and read-only `git` commands. Never stage, commit, amend, rebase, or otherwise mutate git state.
- Read `references/commit-language.md` before choosing any emoji or optional prefix. Read it whole, once, in the same turn as the Step 1 command.
- Take the scope only from `inspect-branch scope`, never from a comparison of your own. Include commits from every author/contributor in the selected range. Filter by author only when the user explicitly asks for an author-filtered summary.
- Every commit on the branch is in scope by default, including late changelog, version-bump, and release-finalization commits.
- Account for every distinct surviving change in the output. Importance, contributor, recency, and size are never reasons to omit one.
- Back every claim with inspected diff evidence. Do not invent unsupported changes.

## Workflow

### Step 1: Resolve the scope

Before running any `dnx` command in this skill, read [references/sdk-launcher.md](references/sdk-launcher.md) and apply it. Then let the CLI resolve the scope, silently:

```text
dnx Codebelt.Agentic.Cli --yes -- inspect-branch scope
```

It compares the current branch with the repository's integration branch, also in a fork, and prints the one comparison that this summary describes, pinned to commit IDs: `from` (the merge base) and `to`, `diffArguments` for Step 2, `ahead` and `behind`, `statistics`, and every changed path under `files`. Never build the comparison, its file list or its statistics with `git` instead. `base.tipSha` is only where the base branch stands now: work that others merged lies between it and `from`, and a diff against it shows that work as if this branch had reverted it.

Add arguments only when the user named a comparison:

| The user named | Arguments |
| --- | --- |
| a base branch, a PR branch or a branch comparison | `--base <branch>`, and `--head <branch>` when it is not the current one |
| a narrower commit range | `--range <A>..<B>` |
| the literal difference between two states, such as two tags | `--from <A> --to <B>` |

Then follow the result:

- **`files` is empty:** that is the answer, not a missing base. Return `No branch changes to summarize.` and stop; never try another base.
- **`warning`:** inspect again with the base it names, unless the user asked for the outdated branch itself.
- **`error` is `diverged-range`:** use the `--base` form that the message gives. `--from` and `--to` are right only when the user wants the literal difference.
- **`error` is `inspection-failed`:** Git failed. Recover if a read-only operation can, otherwise return the blocker.
- **Any other `error`:** no comparison could be chosen or exists. Inspect again only when the request or the message identifies the right one, otherwise ask for the base branch or range in one direct question.

### Step 2: Inspect the cumulative branch delta

Build an internal coverage inventory from the complete `files` list. It holds one row per changed path, including documentation, tests, CI, configuration, dependencies, release files, binary assets, file modes, and submodule updates. Commit subjects and diff statistics locate changes; only the diff itself establishes them. For non-text changes, inspect the available metadata and describe only what it establishes.

```text
dnx Codebelt.Agentic.Cli --yes -- inspect-branch diff <diffArguments>
dnx Codebelt.Agentic.Cli --yes -- inspect-branch diff <diffArguments> --path '<path>' --path '<path>'
dnx Codebelt.Agentic.Cli --yes -- inspect-branch diff <diffArguments> --path '<path>' --start-line 401 --line-count 400
git log --reverse --format="%h %an <%ae> %s" <from>..<to>
```

`diff` prints the raw diff of exactly the inspected comparison. It accepts only commit IDs, so a moving branch never mixes evidence from two revisions. Its last line on stderr says which lines of how many it printed and where to continue.

Read the diff in path batches sized from `additions` and `deletions`. Batch size is a heuristic for getting whole output back, so adapt it to what the host returns:

- Read the diff whole when it is likely to fit in one tool output, usually up to about 1,500 changed lines.
- Otherwise pass `--path` for each row of a batch, in `files` order, starting near 400 changed lines per batch. Go larger while output arrives whole, and smaller when it is truncated or its lines are long. Many small files fit one batch, and independent batches can run in parallel. A rename or copy needs only its `path`: the diff names its source.
- When one file's diff exceeds the output window, read it in consecutive ranges with `--start-line` and `--line-count` until the last line is read.
- Read batches and ranges raw from the first path to the last. Do not cut long lines, drop context, blank or repetitive lines, or list only declarations, because a single different line hides exactly there. Trimming more as the run grows is a way of stopping early: keep the batches raw and let the host compact. Close a gap by reading the missing lines, not by a pattern check. The one line you may drop is the `index <old>..<new>` header, which only names blobs; headers for renames, copies, modes, and binary files are evidence.
- When any output is truncated, retrieve the missing part at once with fewer paths or by line range, including from output the host saved to a file. Truncation is routine, not a blocker.

Read every path the same way, whatever its size, age, or author. A row is read only when its whole diff has passed through your context, in one piece or in ranges without gaps; samples, lone excerpts, and hash or pattern comparisons can locate changes but never complete a row. Keep log count or date limits and `--first-parent` off the evidence, because merged contributors' surviving work belongs in the cumulative diff too.

For each row, record its surviving outcomes. A file can hold several unrelated outcomes, and one outcome can span several files; track both, so that reading every filename is never mistaken for covering every change. Record outcomes as each batch is read, so that the raw diff need not stay in context. Never show the inventory to the user.

The summary is drafted from these records after the diff has left your context, so a record must say what changed, not only which names appear. For changed behavior, write `before -> after` with the condition and scope, such as `timeout: always fatal -> fatal only without a cached copy`. Note as well whether something is new, or existed at base and was extended, moved, or ported. A bare constant, type name, or `check changed` forces the draft to guess. When the hunk does not show enough to tell, read the surrounding code with `git show <from>:<path>` or `git show <to>:<path>` before recording it; a condition can change its text and not its behavior.

#### Progress record

When inspection needs more than a few batches, keep the inventory in one temporary file in session storage or the operating system's temporary directory, so that it survives compaction or an interruption. Use an absolute path outside the repository. Create it before the first batch, because compaction gives no warning and reduces these instructions to a paraphrase. Record only:

- the user's request, the absolute path of this `SKILL.md`, and the line `Not finished until every row is read and validate-commit summary accepts the lines; otherwise run the next read`;
- the arguments of the `scope` call, its `from` (base) and `to` (`HEAD`), and its `diffArguments`;
- every changed path in `files` order, marked read or outstanding;
- the next unread diff line of a partly read file;
- the surviving outcomes of each path read so far, as `before -> after` for changed behavior, each with the other paths it relies on, such as a counterpart, a caller or the place a default comes from.

Update it after each batch and go straight on to the next one. After compaction or an interruption, first read this `SKILL.md` and the record again, then run the recorded `scope` call and compare its `from` and `to` with the record. A base branch that only moved on changes neither:

- **Both match:** keep the read rows and continue from the first outstanding one without asking. Their diffs are finished evidence: do not read them again to double-check, only to settle a specific ambiguity that you can name, such as an outcome recorded without its earlier behavior or marked as uncertain.
- **Only `to` differs:** rebuild the inventory from the new `files`. `inspect-branch scope --from <recorded to> --to <to>` lists the paths that changed since, each with its old name. The diff of a row stays read when that list has neither its path nor its old name and the new inventory gives it the same status and old path. Read every other row again and drop its outcomes. A recorded outcome is a conclusion, not evidence, and can become false although its own diff did not change: check it again when a path it relies on changed, or when it claims something about the whole branch, such as new, moved, removed, unused, everywhere or default. Reread only what that check needs.
- **`from` differs, or the record is incomplete or doubtful:** discard it and start over.

**Step 2 is done when** every path in `files` has an inventory row, every row's diff has been read in full, and every row lists its surviving outcomes. Draft nothing until then.

### Step 3: Collapse to semantic intent

Reduce the inventory into complete, non-repetitive groups. For every file, dependency, version pin, config value, API, or behavior, ask: Does this exact change survive from base to `HEAD`?

- Omit what left no cumulative change: features added and later removed, behavior changed and reverted exactly, files or APIs deleted and restored identically, temporary files, and experiments abandoned before `HEAD`.
- Describe a capability absent at base and present at `HEAD` once, in its final form. Intermediate fixes, repeated fixes, redesigns, and follow-ups fold into the outcome they affected.
- Fold typo corrections, fixups, and trivial follow-ups into an accurately described parent outcome; give independent surviving corrections their own line when no parent covers them.
- Describe a rename or move as one outcome when the cumulative diff supports it. Describe a delete-and-recreate-differently as one modification or replacement unless the evidence clearly shows a different entity.
- Before a line says that something was added or removed, look for its counterpart in the inventory: what a deletion took away may survive elsewhere at `HEAD`, and what looks new may have existed elsewhere at base. Name a migration, port, relocation, consolidation, or replacement as such, and give behavior that is new on top of it its own line. Follow only the counterparts that paths, names, or recorded outcomes suggest, not every pair.
- Pick the verb from the recorded before and after. `block`, `require`, `limit`, and `add` claim that the result is stricter or new: when a check now applies in fewer cases, the line says that it was relaxed, and when it existed at base, the line does not add it. A change without a behavioral effect is a refactor, not a fix.
- Keep the qualifiers that decide what an outcome means: a changed default versus an enforced value, opt-in versus opt-out, the condition under which it applies, and whether it covers one component or all of them. Without them a line claims a different or broader change than the diff shows. When a line runs too long, shorten other words or split it before dropping such a qualifier.
- Keep surviving dependency and version changes in their own groups, separate from build-system, configuration, project-structure, or refactor work that landed beside them. A dependency or version that returns to the base value does not deserve a retained line.
- Keep surviving documentation-only work, even small corrections. Merge it with related documentation only when the line still describes the correction accurately.
- Cover late changelog, version-bump, and release-finalization changes in a parent group whose line explicitly names their outcome, or give them their own line.
- Highlight distinct meaningful efforts instead of forcing one dominant umbrella theme.
- Use chronological history after this reduction to confirm rename intent, extract accurate terminology, and understand bug context. When a commit message contradicts the final diff, trust the final diff.

Then ask: "Which surviving changes are still missing from these groups?" Add groups until every outcome in the inventory is represented. Reduction removes duplicate descriptions and cancelled history, never independent final changes.

### Step 4: Draft the grouped summary

Use this exact output shape:

```text
<emoji> <lowercase short summary line>
<emoji> <lowercase short summary line>
<emoji> <lowercase short summary line>
```

- Return grouped lines only, never a title or body. Bullets, numbering, rationale paragraphs, and chronology recaps belong nowhere in the output.
- Use one line per distinct surviving group, adding lines when a group needs more than one to cover its outcomes.
- Keep every output line at or below 72 characters.
- Default to emoji plus description only. Use `<emoji> <prefix>: ...` only when the user explicitly asked to mirror conventional-commit prefixes.
- Start each description with a lowercase imperative verb such as `add`, `update`, `refresh`, `preserve`, `split`, or `remove`. Keep original casing only when the first word is a case-sensitive identifier: `🧪 add ValidateSkillTemplates coverage`, or `📝 refresh README.md install steps`.
- Preserve technical identifiers exactly: commands, types, files, APIs, flags, paths, and names such as `Directory.Packages.props`.
- Use strong concrete verbs and specific nouns; "various improvements", "misc cleanup", and "updates" name no outcome.
- Write each line as one complete intent. Do not append weak glue like "with", "plus", or "and" just to force several top-level intents into one line.
- Favor readable GitHub and terminal output over cleverness.
- Do not treat the result as a changelog entry or a dump of commit subjects. Write a curated, human-condensed history that fits naturally beneath a PR title or in compact GitHub and terminal views.

#### Emoji choice

Choose each emoji from `references/commit-language.md` by what the change actually does:

- ✨ is only for a capability that did not exist before. Updates to an existing skill or feature, bug fixes, documentation or description clarifications, refactors, and tests for existing code take 📝, ♻️, 🐛, 🩹, ⚡️, ✅, or 🧪 instead. For example, `📝 clarify git-keep-a-changelog skill description`, not `✨ update git-keep-a-changelog skill description`.
- If a retained line is primarily dependency or version-alignment work that survives in the final diff, prefer `⬆️`, `⬇️`, `➕`, `➖`, or `📌`.
- If a retained line is mainly changelog, community-health, or release-status communication, prefer `💬` rather than a generic docs emoji.

### Step 5: Reconcile, validate, and return

Reconcile the draft against the coverage inventory before the first validator call, because a valid result is easily mistaken for a finished summary. Every changed path and each distinct surviving outcome must map to an accurate output line; reread the progress record for this instead of relying on memory. An umbrella such as "update tooling" does not cover unnamed independent tool changes. Check the reverse mapping too, line by line: the record must support the verb's direction, what the line acts on, its condition and scope, and whether the thing is really new or gone. Read every line that adds something beside every line that removes something: two that serve the same purpose are one migration, port, or replacement, and the lines must say so. When the record does not settle one of these, read that path's hunk again and correct the line; this targeted check never repeats the whole inspection. The validator accepts a line that states the opposite of the diff, so its success says nothing about this. If evidence remains inaccessible after recovery, return only the blocker, naming the affected paths and the observed error, instead of a partial summary.

Pass each drafted line as its own `--line` argument, in output order:

```text
dnx Codebelt.Agentic.Cli --yes -- validate-commit summary --line '<line 1>' --line '<line 2>'
```

Add `--prefix-mode Required` only when the user explicitly requested the conventional-prefix combo. The validator checks each line's shape: one Unicode emoji sequence, one ASCII space, a lowercase start or leading case-sensitive identifier, the opt-in prefix contract, and at most 72 characters. It prints a JSON result on stdout and each problem as `Line <n>: ...` on stderr. Correct every reported line and validate the whole revised draft again in one call. If the CLI rejects a command or option of this skill as unknown, it is older than this skill: recover as the launcher reference describes and continue. Always make the call: only its actual failure shows that the validator cannot run. If it still cannot run after that recovery, return only the report that reference asks for: a manual check never replaces it. The validator checks structure, not meaning; emoji meaning still comes from the reference.

Return only the exact lines accepted by the last successful validation, in order, and stop. The user pastes the reply as it is, so the whole reply is those lines: no introduction, coverage or validation note, remark about setup, a moved `HEAD` or recovery, or observation about the code. A line changed after a validation is validated again with the whole draft. This skill never runs `git commit`, `git bot commit`, `git add`, or any other mutating command.
