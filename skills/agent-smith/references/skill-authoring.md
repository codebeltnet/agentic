# Skill authoring

Load when creating, modifying, reviewing, describing, or evaluating agent skills.

## Critical

- Ground instructions in real tasks, repository artifacts, execution traces, corrections, and failure cases. Generic advice adds little value.
- Inspect the current skill, applicable repository instructions, execution traces, repeated helper work, and failures before choosing changes. When artifacts are unavailable, make this the first required action instead of treating a hypothetical design as confirmed.
- Make every distributed skill independently usable from its installed location. Keep consumer-facing behavior, requirements, safeguards, and recovery instructions in the skill, its bundled references, or its accompanying CLI. Never assume consumers have the authoring repository, its agent instructions, standards, or tooling; have the skill respect the instructions in the consumer's own environment instead.
- Always map the task graph. Identify independent reads, searches, API calls, validators, and any explicitly authorized executors or graders. Suggest bounded parallel execution only when beneficial and permitted; mapping work does not authorize model calls or delegation.
- Keep true dependencies, shared-file mutations, rate-limited operations, and fragile ordered workflows sequential. Parallelism must preserve deterministic outputs, stable ordering, error attribution, cancellation, and service limits.
- Batch independent retrieval through one multi-call request where the tool supports it. Otherwise fan out with an explicit concurrency bound. Avoid sequential fetching by habit.
- Measure the result. Compare elapsed time, tokens/cost, error rate, and output quality; do not assume concurrency improved the workflow.
- Protect host environment integrity, as the repository's `AGENTS.md` requirement defines it. Assess whether executable automation implicitly changes persistent User or Machine environment variables, shell profiles, global tool configuration, or other host-wide settings. Temporary `PATH` additions, SDK homes, caches, credentials, and execution configuration stay process-scoped or explicitly isolated; a persistent host change is acceptable only as the intended, explicitly authorized outcome of the requested operation. Where a skill manipulates environments or isolates subprocesses, require regression coverage that runs the real tool and proves the host unchanged.

## Proportional bundled automation

Load `automation.md` before choosing or changing a bundled script runtime. It defines the default decision order: a sufficient native command, PowerShell 7 for small focused scripts, then C#/.NET when complexity, reuse, or growth benefits from application structure. Preserve a sound small script; justify migrating substantial automation by maintainability and validation evidence. Use `agentic-engineering.md` when designing model selection or worker orchestration.

## Required authoring feedback

Keep the response compact, but cover every item:

- **Evidence** - inspected skill, repository rules, traces/repeated work, and failures; name anything unavailable.
- **Parallelism** - independent operations, concurrency bound, sequential constraints, deterministic ordering, failure attribution, cancellation, and rate limits.
- **Scripts** - proportional runtime choice, repository/host evidence, and validation behavior; SDK/target-framework resolution when .NET is selected.
- **Size** - measured `SKILL.md` size before and after in each applicable unit, the limit it was checked against, whether that limit is a requirement or a recommendation, and any extracted references.
- **Description** - concise imperative user intent, trigger boundaries, 1,024-character gate, and realistic positive and near-miss cases; distinguish inspected cases from measured trigger behavior.
- **Evaluation** - updated objective assertions and deterministic checks; distinguish these from authorized clean-context comparisons, timing/cost/error/quality metrics, aggregation, and human review that actually occurred.
- **Status** - commands and evidence actually produced; blockers, compatibility impact, validation limits, and material risk.

## Skill content

- Keep `SKILL.md` focused on instructions required on every activation, within the limits established under [Size and progressive disclosure](#size-and-progressive-disclosure).
- Add what the agent would otherwise miss: domain procedures, project conventions, gotchas, defaults, failure handling, and validation loops.
- Prefer concise procedures over declarations. Give a clear default and a reasoned escape hatch instead of an unranked menu.
- Match control to fragility. Explain intent where judgment is safe; use exact commands and fail-closed gates where sequence or correctness is fragile.
- Bundle a tested script when execution traces show agents repeatedly recreating the same deterministic logic.

When authoring or editing Markdown skill files, keep each prose paragraph and list item on one physical line regardless of length. Do not hard-wrap at a fixed column width; rely on editor soft wrapping and insert physical line breaks only between Markdown structures. Rejoin unnecessary hard wraps in prose you touch.

See [Best practices for skill creators](https://agentskills.io/skill-creation/best-practices) for deeper guidance on real-task grounding, context economy, progressive disclosure, calibrated control, reusable scripts, and validation loops.

## Size and progressive disclosure

The whole `SKILL.md` enters the context on every activation and competes with the task for attention. A bundled reference costs nothing until it is read. Settle the size budget before drafting, not after a validator or reviewer objects.

1. **Discover the constraints.** Search the target repository's agent instructions, coding standards, contribution guides, validators, and CI for size rules, and note the unit and scope of each. Skills in the same repository may already exceed a rule; that is existing debt, not permission.
2. **Separate requirements from recommendations.** A repository rule stated as mandatory or enforced by a check must be met. External guidance is a target: exceed it only with a stated reason. Never present one as the other, and when several limits apply, check each in its own unit.
3. **Measure the result.** Count the finished file with a tool, using the repository's own counting method where one exists. Do not estimate by eye or convert one unit into another.
4. **Disclose progressively** when a requirement is exceeded, a recommendation is exceeded without good reason, or a large part of the file serves only some activations. Remove repetition and generic advice first, then extract.
5. **Verify the extraction**, then report the measured size with the completion evidence.

Words, tokens, and lines are different measurements. Passing one limit does not establish another: a file with few long lines can pass a line limit and still exceed a word or token limit.

| Unit | Limit | Source and force | How to measure |
| --- | --- | --- | --- |
| Tokens | under 5,000 for the `SKILL.md` body | [Agent Skills specification](https://agentskills.io/specification#progressive-disclosure), recommendation | The target model's tokenizer or token-counting API. Label anything else an estimate and name the method. |
| Lines | under 500 for `SKILL.md` | Agent Skills specification, recommendation | Physical line count |
| Words | fewer than 5,000 for `SKILL.md` | Codebelt's Agentic repository, `CODING_STANDARDS.md`, requirement in that repository only | Whitespace-separated words in the whole file, frontmatter included |

Other repositories set their own limits or none. Do not carry the Codebelt word limit into them.

### What stays and what moves

Keep in `SKILL.md` whatever the agent needs before it could know to open another file: routing and mode selection, safety boundaries, approval and authorization requirements, execution decisions and their defaults, stop conditions, and gotchas the agent would not recognize on its own. A safeguard that lives only in an optional reference is skipped whenever that reference is not read. If the core alone exceeds the limit, tighten its wording or reconsider the skill's scope rather than moving a safeguard out.

Move detailed procedures, extended examples, long templates, schemas, and material for a single mode, platform, or variant into `references/` or `assets/`. Split by when the content is needed, so that one activation loads only its own branch. Content needed on every activation gains nothing from extraction.

### Verify extracted references

- **Discoverable** - `SKILL.md` links each reference directly and states the condition for reading it, such as "Read `references/api-errors.md` when the API returns a non-200 status". Avoid chains in which one reference leads to another.
- **Packaged** - the files sit inside the skill folder and are included by the repository's packaging or distribution rules. Links never depend on files outside the skill, which an independent install lacks.
- **Installed** - after the repository's install or sync step, the files exist in the installed copy and their relative paths resolve from there.
- **Complete** - every rule from the original survives in exactly one place, and a realistic task for each affected mode reaches the reference it needs.

## Descriptions

Treat the frontmatter `description` as the activation contract:

- use imperative phrasing;
- describe user intent and trigger contexts, not internal mechanics;
- include realistic positive contexts and precise near-miss boundaries;
- remain concise and within the specification's 1,024-character limit;
- test triggering with realistic should-trigger and should-not-trigger queries;
- when model-backed trigger testing is explicitly authorized, run queries repeatedly because activation is nondeterministic and keep a fixed train/validation split while iterating to avoid overfitting.

See [Optimizing skill descriptions](https://agentskills.io/skill-creation/optimizing-descriptions) for query design, repeated trigger testing, train/validation splits, and the optimization loop.

## Evaluation

Follow the host repository’s evaluation workflow after focused validation. In Agentic, invoke `skill-evaluations` automatically for new skills and behavior changes. Respect explicit opt-outs and keep description optimization separate. Content checks alone cannot demonstrate behavioral improvement.

1. Start with a small varied set of realistic prompts, expected outcomes, and required fixtures.
2. Use the repository's baseline protocol in clean contexts. For a skill-effect comparison, vary only skill presence; for an explicitly designed revision comparison, use the original/previous skill. Hold model, configuration, inputs, and environment constant, and disable cross-session memory.
3. Run independent paired executors concurrently when resources allow. Do the same for independent deterministic grading. Do not let configurations share mutable state.
4. Add objective assertions after inspecting initial outputs. Use scripts for mechanical checks and concrete evidence for every pass.
5. Capture timing and token/cost data. Aggregate quality and performance deltas; inspect non-discriminating, always-failing, and high-variance assertions.
6. Generate the standard human-review artifact. Review qualitative output and benchmark data before sign-off.
7. Revise, rerun, and compare until the skill improves without overfitting.

See [Evaluating skill output quality](https://agentskills.io/skill-creation/evaluating-skills) for workspace structure, paired runs, assertions, grading, aggregation, analysis, and human review.
