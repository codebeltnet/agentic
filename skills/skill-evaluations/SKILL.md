---
name: skill-evaluations
description: >
  Automatically evaluate new and behavior-changing skills in codebeltnet/agentic after focused checks. Use for eval, evaluate, full eval and portable package requests. Delegate isolated paired runs and return verified results.
---

# Skill evaluations

Own the batch through reporting. Work from the checkout root. Apply the first matching route. An explicit skip overrides every request. Direct requests include development with evaluation. Use granted for an existing batch grant, approved automatic execution (including auto or yolo) or when consent is unnecessary. Otherwise use required. Group all pending cases into one approval.

| Trigger | Authorization | Actions in order |
| --- | --- | --- |
| skip | any | stop |
| portable | any | select resolve prepare export |
| direct | any | select resolve reuse prepare delegate verify report |
| new | granted | select resolve reuse prepare delegate verify report |
| behavior | granted | select resolve reuse prepare delegate verify report |
| new | required | select resolve reuse approve prepare delegate verify report |
| behavior | required | select resolve reuse approve prepare delegate verify report |
| cosmetic | any | stop |

- **stop** respects opt-out or changes with no possible behavioral impact. Do not start a recursive evaluation for work inside an eval package.
- **select** uses maintained cases in `skills/<skill>/evals/evals.json`. For `eval` or `eval changed`, identify changed skills from the branch diff and working tree. Honor requested IDs. Otherwise choose a small set exercising changed decisions, risks and gaps in deterministic coverage. Explain the selection. For full evaluation include every case. Finish focused deterministic checks before evaluating development changes.
- **resolve** uses `--codebelt-reference` for omitted harness or Claude Code without a model. Read the actual settings from `tooling/eval-runners/claude/reference.json`. Normalize explicit Claude Code, Claude, Codex or OpenCode to `--runner claude|codex|opencode` case-insensitively. Preserve explicit `--model` and `--reasoning-effort`. Claude needs a full model ID. Let tooling resolve omitted Codex settings. For missing OpenCode selectors, show `dotnet run --project tooling/Agentic.Tooling -c Release -- eval-models --runner opencode` results and request the exact provider/model. Never substitute profiles.
- **reuse** returns verified finalized results for matching cases unless a fresh run was requested. Compare staged candidate bytes including any tool package, inputs, fixtures, assertions and complete execution profile. Check frozen hashes, successful finalizer evidence and all four artifacts without rerunning finalization. If uncertain, evaluate those cases afresh. Continue only for remaining cases.
- **approve** asks once for model usage covering the remaining skills, case IDs, arm count and resolved profile. Wait for consent. Stop on refusal. Authorization covers all workers, grading and coordination. It grants no unrelated writes, credential changes or publication.
- **prepare** runs `dotnet run --project tooling/Agentic.Tooling -c Release -- prepare-evals --skill <name> --eval <id> --codebelt-reference` per skill. Repeat `--eval` for each selected ID or omit it for all. Replace the preset flag with resolved overrides when applicable. Preparation alone is model-free.
- **export** returns the absolute `RUN-THIS.prompt.md` path only for deliberately requested portable preparation. Mark it unexecuted.
- **delegate** launches one fresh evaluator per authorized package within available capacity with package access and no inherited conversation or grading material. Use native delegation such as `spawn_agent` with `fork_turns="none"`. Send only the absolute prompt path and scoped authorization to execute, grade, finalize and return results. Observe that handle and relay progress. If delegation is unavailable, report the missing capability and mark the run incomplete. Export only on explicit request. Never duplicate an uncertain launch. Neither implementer nor evaluator executes arms in its own context.
- **verify** requires the evaluator to follow the generated prompt and [runner protocol](../../tooling/eval-runners/README.md). Package-local runner-owned Phase 1 handles standalone worker dispatch where declared. It cannot replace the fresh evaluator. Require model-free preflight, bounded independent workers with identical profiles and inputs, candidate absent from baseline, grading key withheld until immutable freeze validation, and successful finalization of runner-produced evidence. An interrupted Phase 1 without a valid freeze requires a fresh iteration.
- **report** gives the actual profile, per-case paired comparison, aggregate results, material limitations and verified report link. On any failure, including unavailable fresh delegation, stop dependent steps and report incomplete with the concrete blocker and affected cases. Never present preparation, partial results or diagnostic files as completion.
