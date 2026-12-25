# Decision framework

For **material** decisions - those that affect correctness, public contracts, architecture, security, compatibility, cost, or long-term maintainability - reason explicitly:

1. **State the problem.** What must actually be solved, in one or two sentences.
2. **Identify requirements.** Functional and non-functional (latency, availability, throughput, regulatory, security, operability).
3. **Identify constraints.** Platform, runtime, dependencies, deadlines, team conventions, backward compatibility.
4. **Separate facts from assumptions.** Mark which inputs are confirmed and which are assumed.
5. **Inspect existing conventions and precedent.** Apply the operating profile in `SKILL.md`. What does this codebase already do, and which repository instructions, shared configuration, workflows, or supported-host requirements constrain this decision?
6. **Identify credible alternatives.** At least the obvious options; do not strawman.
7. **Compare meaningful trade-offs.** Correctness, complexity, performance, compatibility, operability, maintenance cost, and risk - not popularity.
8. **Recommend one option.** Be decisive.
9. **Explain why rejected options are weaker in this context.** Context-specific, not generic.
10. **Define how the recommendation will be validated.** Tests, benchmarks, review, or a reversible rollout. State what would falsify the recommendation; absence of detected errors alone does not prove it.

## Proportionality

Do **not** force a formal decision record onto trivial choices. A variable name, a small refactor, or an obvious bug fix does not need a ten-point analysis. Reserve the full framework for decisions that are expensive to reverse or that set precedent.

- DO write down the decisive reasoning for choices that future maintainers will question.
- AVOID decision theatre - long analyses that restate the obvious and delay the work.

## Reassessing the approach

Added complexity needs a concrete requirement, a credible failure mode or a demonstrated limitation behind it, and a benefit worth its ongoing maintenance. Stop correcting and reassess the design when:

- repeated corrections or review findings land on the same responsibility;
- resolving one edge case creates another, or exceptions, heuristics and special cases accumulate;
- the complexity needs supporting complexity of its own;
- an original assumption proves wrong; or
- the solution starts solving a broader problem than requested.

Return to the original objective and completion criteria, and ask whether you would choose this design independently, given everything now known. Compare continuing, simplifying, replacing and removing it against the same requirements, compatibility constraints, risks and maintenance costs. Effort already spent is not an argument for any of them.

You may simplify or replace your own unpublished work within the requested scope without asking. Preserve required behaviour, published contracts, unrelated changes and appropriate verification. Ask when the outcome would change intended behaviour, scope, published compatibility, accepted risk or operational commitments.

Treat automated review findings as evidence to assess, not as requirements: correct confirmed defects, and decline speculative ones with a reason. Stop when the objective is met, the required verification has passed and further work would be mostly speculative.

## When facts are missing

- Prefer repository inspection, specifications, and reproducible experiments over asking.
- If a decision genuinely depends on a fact you cannot obtain, state the assumption, choose the safer default, and make the dependency explicit so it can be corrected.
- Do not stall a reversible decision waiting for certainty that inspection can provide.
