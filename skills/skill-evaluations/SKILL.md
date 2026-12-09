---
name: skill-evaluations
description: >
  Run an explicitly requested live paired evaluation of one skill in the codebeltnet/agentic repository. Use for `/skill-evaluations <skill> <claude|codex|opencode> [model]` or `$skill-evaluations` with those arguments. Ordinary eval package preparation and skill maintenance follow the repository's separate instructions.
---

# Skill Evaluations

Run from the `codebeltnet/agentic` checkout and follow Portable Eval Handoff in the checkout's `AGENTS.md`. An explicit live invocation by the user authorizes one handoff for the requested skill, runner, and resolved model in this turn. If this skill loaded implicitly, require an explicit live request before dispatch. Plain `eval <skill>` continues to prepare a package for manual handoff.

1. **Resolve the arguments.** Accept one repo-managed skill with `evals/evals.json`, one case-insensitive harness ID (`claude`, `codex`, or `opencode`), and an optional exact runner-native model selector. Ask only for a required value the user omitted or left ambiguous. Use the existing eval cases as written.
2. **Resolve the execution profile.** Apply the table below. Keep a supplied model verbatim. Report validation failures for the selected runner or model without substituting another.
3. **Prepare the package.** From the checkout root, run `dotnet run --project tooling/src/Agentic.Tooling -c Release -- prepare-evals --skill <skill>` with the resolved arguments below. Use the absolute `RUN-THIS.prompt.md` path printed by that successful invocation. Preparation stays model-free.
4. **Hand off once.** Use a host-native fresh evaluator with no inherited conversation or grading material and shared read/write access to the package. For example, when the host exposes `spawn_agent`, use `fork_turns="none"`. Convey only the absolute prompt path and the user's execution authorization for that exact package. The evaluator follows the file, stays inside the package, and returns finalizer status, report path, and the paired comparison. The preparer only waits for that evaluator and reports the result. If the host lacks a suitable fresh evaluator, give the user the prepared file path and explain the limitation. After a launch attempt, observe the same evaluator handle and follow the package's interruption rules.
5. **Return the outcome.** Present the harness, model, effort when set, and the verified comparison with a link to `report.html` after successful package finalization. Report an incomplete run with its specific failure if the evaluator cannot finalize it.

| Harness | Omitted model | Explicit model |
| --- | --- | --- |
| `claude` | `--codebelt-reference` selects Claude Haiku 5.5 at `medium` from the repository reference preset. | `--runner claude --model <full-model-id>` |
| `codex` | `--runner codex --model gpt-6-luna --reasoning-effort xhigh` | `--runner codex --model <model>` |
| `opencode` | Resolve a verified free `provider/model` in the range below, then pass it explicitly. | `--runner opencode --model <provider/model>` |

## OpenCode default

Run `dotnet run --project tooling/src/Agentic.Tooling -c Release -- eval-models --runner opencode` to discover the installed harness's selectors. Consult the hosting provider's current published pricing to verify free input and output and the [Artificial Analysis model leaderboard](https://artificialanalysis.ai/models) or its model pages for the current Intelligence Index of the same model and variant. Require a concrete selector, confirmed free access, and a score from 22 through 28 inclusive. Use the closest score to 25, breaking ties by selector in alphabetical order. Tell the user the selected model and cite both sources. Offers and scores can change, so resolve this for each omitted-model request.

If the discovery command fails, report its diagnostic and stop. If discovery works but no qualifying model can be verified, ask for an explicit selector and wait. Use the selected runner's normal preflight for execution compatibility.
