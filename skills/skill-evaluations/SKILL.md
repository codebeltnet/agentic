---
name: skill-evaluations
description: >
  Evaluate skills through isolated, reproducible comparisons using Claude Code, Codex or OpenCode. Discover evaluation cases, compare behavior with and without a skill, and return verified results, metrics and reports. Use for skill development, regression evaluation, cross-model comparisons and portable evaluation packages.
---

# Skill Evaluations

![Skill Evaluations](https://raw.githubusercontent.com/codebeltnet/agentic/main/assets/skills/skill-evaluations/hero.jpg)

Before running any `dnx` command in this skill, read [references/sdk-launcher.md](references/sdk-launcher.md) and apply it.

Own the batch through reporting. Never start evaluations inside a worker or grader. Respect explicit opt-outs and the workspace's invocation policy. An explicit evaluation request authorizes that batch. Use the first applicable route.

| Trigger | Authorization | Actions in order |
| --- | --- | --- |
| skip | any | stop |
| portable | any | select resolve prepare export |
| direct | any | select resolve reuse run verify report |
| automatic | granted | select resolve reuse run verify report |
| automatic | required | select resolve reuse approve run verify report |

Use `dnx Codebelt.Agentic.Cli --yes -- skill-evaluations` followed by the subcommand below. The host agent and execution CLI are independent. Use an existing authenticated CLI and .NET 10+ SDK. The packaged benchmark and viewer require Python 3. Never install, sign in, copy credentials, edit settings or switch providers on failure.

- **stop** ends the batch before preparation or model use. Preserve unrelated requested checks.
- **select** honors explicit names, directories, case IDs and definitions. Use `discover` for local and installed skills, or `discover --changed` from a Git root for staged, unstaged and untracked changes. Add `--base-ref <revision>` for branch changes when the base is known. Resolve duplicate names by path. Prefer maintained cases in `evals/evals.json`, `evals.json` or a supplied file. Explain a focused selection covering distinct decisions and failure modes. For full evaluation include every case.
- **resolve** uses the packaged Claude Code reference profile under [Evaluation profile](#evaluation-profile). Use `models --runner claude|codex|opencode` for model-free discovery. Preserve the `--runner`, `--model` and `--reasoning-effort` that the human requested. Claude requires a full ID. Let the tool resolve omitted Codex settings. For OpenCode obtain the exact provider/model selector from the user if missing. Compare multiple requested profiles in separate iterations with identical cases and inputs. Never mix profiles within a pair.
- **reuse** only previously verified results when candidate bytes including tools, inputs, fixtures, assertions and complete profiles match. Run model-free `verify --previous <iteration>` with the same selection arguments as `run` to check the frozen ledger, finalization and unchanged reports. When uncertain or asked for fresh evidence, run anew.
- **approve** asks once if policy requires consent for an automatic batch. Include targets, case IDs, paired arm count, grading sessions and profiles. Wait for authorization. Refusal ends the batch. Never ask again per case, arm or grader.
- **run** invokes `run --skill <directory-or-name>` per target and profile. Repeat `--eval <id>` to select cases, omit for all. Include requested overrides with `--authorized-profile`, `--human-request` and `--definitions <file>` where applicable. Use the default temporary workspace. Monitor progress and heartbeats through completion. The tool prepares, preflights, dispatches bounded independent workers, freezes, bridges, grades in fresh CLI sessions and finalizes. Never execute an arm or grade in your own conversation. A skill that runs `Codebelt.Agentic.Cli` is evaluated with the CLI that runs this command. If the tool refuses because the skill's checkout has another build, run that checkout's build. Add `--cli-version <version>` only when the user wants the running package evaluated.
- **resume** completes a run that names open grading operations. Run `resume --iteration <directory>` once within the same authorization. It keeps all workers and validated grades and starts a session only for what is open. Never rerun workers for this or regrade a failed assertion. While an operation is open there is no aggregate result: report incomplete and name the open operations.
- **prepare** uses `prepare` with the same arguments for model-free portable generation only.
- **export** returns the absolute `RUN-THIS.prompt.md` path and marks the package unexecuted. If explicitly requested, delegate the package through a fresh native context with only that path and batch authorization. Follow the enclosed protocol and its fixed profile without exposing the grading key to workers.
- **verify** requires successful finalization, runner-produced evidence, identical profiles and fixtures, a candidate-free baseline and immutable execution freeze before grading. Observe an existing launch instead of duplicating it. An interrupted execution without a valid freeze requires a fresh iteration.
- **report** gives the actual profile, paired per-case results, aggregate metrics, limitations and verified links to `report.html`, `skill-creator-report.html`, `benchmark.json` and `benchmark.md`. On failure report incomplete with the concrete blocker and affected cases. Never claim preparation or partial evidence as success. When `finalization.json` has an `agentic_cli` record, name the build. Only status `resolved` shows that workers ran it. Compare scores across iterations only when the definitions, fixtures and profile are the same.

## Evaluation profile

The packaged reference profile is a spending limit. Only the human may choose another runner, model or reasoning effort. This binds every worker, grader, comparison, retry, rerun, portable package and delegate, for every provider.

- Use the reference unless the human explicitly asks for an alternative in this batch. An earlier request carries over only if the human said so.
- Never switch because of complexity, quality, cost, availability, rate limits, timeouts, failures or inconclusive results, and never adopt the host agent's model.
- Permission to evaluate, `yolo`, `auto`, an automatic policy or a delegated grant is not permission to change the profile.
- For a requested alternative pass `--human-request` with the one whole sentence in which the human directly instructs it, such as "Use Codex at low effort". A question, comparison of merits, condition, prohibition or passing mention is not a request. If no such sentence exists, ask for one. Never write, trim, complete or paraphrase it, and never include other conversation content or secrets.
- With it pass `--authorized-profile <runner>/<model>/<effort>`, the one complete profile that sentence asks for, such as `codex/gpt-6-luna/low`, with `default` when no effort is selected. Fill in only what the human left to the runner's default. If the sentence leaves the model or effort open to more than one reading, ask. When several profiles are compared, run each with its own. The tool requires an exact match with the selected profile and records both values, but cannot prove who wrote the sentence or whether you read it correctly.
- If the profile cannot finish, report the concrete blocker and stop until the human decides.

## Designing cases

When cases are missing, read the candidate and derive concrete prompts and assertions from its intended behavior. If the behavior is unknown, ask for that missing detail. Do not request approval again. Include a normal use and a boundary or regression case. Use observable, independently gradeable expectations. Keep prompts neutral and withhold the desired answer. Adapt existing consumer formats in a temporary file outside the skill, preserving IDs and assertions. Freeze it before dispatch. Explain that neither execution worker sees the definitions file, expected outputs or assertions. Only fresh grading sessions receive that key after the execution freeze is verified. Never change grading criteria after observing outputs.

```json
{"evals":[{"id":1,"prompt":"Format a high priority label.","expected_output":"HIGH","expectations":["Returns only HIGH"]}]}
```

Optional `files` entries are skill-relative paths under `evals/files/`. Optional `deliverables` entries are paths in the workspace of the worker where the result is expected, with `*` for part of a name. Declare them when the result lands in a working directory such as `.bot`, which the grader otherwise does not see. Keep definitions outside the candidate or under `evals/`. Avoid permanent files unless requested.
