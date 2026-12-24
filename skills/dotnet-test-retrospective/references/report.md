# Report

The report teaches through evidence. The reader is an experienced developer who did not take part in the change. After one case they should understand the defect, believe the evidence, and design the next API and its tests a little differently.

## Shape

Scale the structure to the investigation. This guide is for a retrospective; a narrow question is answered in the reply, without it.

- **One to three cases:** one document. A single simple correction usually fits on one to two pages, with headings merged where a section would hold one sentence.
- **More:** `report.md` as overview, with one file per significant case under `cases/`, linked with relative links in a suggested reading order. Give minor confirmed cases a short section in the overview rather than a thin file.

Start with the summary: repository and change, immutable revisions, framework and environment, how many defects were claimed and how many confirmed, what could not be reproduced, the main lessons, and material limitations. Follow with the evidence matrix:

| Case | Area | Original tests | Regression on original | Regression on corrected | Conclusion |
| --- | --- | --- | --- | --- | --- |
| 01 | Partitioning | PASSED | FAILED | PASSED | Confirmed |

Write "none" when no original test covered the area. When the change altered the expected result of an existing test, add a table with the test, the old value, the new value, the reason, the independent evidence and your reading. After the cases, list the claims that are not defects (hardening, performance, new capabilities, documentation), then the assessment of the change's regression tests, and the limitations.

## Case study

Use this order, and drop a section only when it does not apply. Title the case after the observable failure, not after the class.

1. **At a glance:** affected API, concepts, classification, and since which published version if known.
2. **What went wrong?** The observable failure and what it means for a consumer. No internals yet.
3. **What was the contract?** What was documented, what a consumer could reasonably expect, and what was left open.
4. **How did the original implementation work?** The smallest historical excerpt, the control flow, and the condition that makes it fail.
5. **Why did the tests pass?** The historical test, what it establishes, the assumption it shares with the implementation, and what it is still good for.
6. **The overlooked scenario:** the smallest input that exposes the defect. Compare it side by side with the original data.
7. **What should have been tested?** The better test in the repository's own framework and style, the purpose of its important assertions, and, if possible, the smallest change to the original test that would have revealed the defect.
8. **Before and after:** expected, observed on the original, observed on the corrected code, failure message, test identity and provenance.
9. **How was it corrected?** The smallest excerpt of the correction, why it restores the contract, and its trade-offs, compatibility effects and open ends.
10. **What to do differently next time:** production design and test design, separately.
11. **Engineering lesson:** one principle that this case earns and that applies elsewhere.
12. **Reproduce it:** exact commands and links to the four sources: original code, original test, correction, regression test.

A good lesson names a decision: "When a method accepts `IEnumerable<T>`, decide whether it needs repeatability, a count or random access, and test with the weakest sequence the signature allows." A weak one could end any report: "Write more tests."

## Excerpts and provenance

- Quote only the lines that carry the explanation, in fenced `csharp` blocks. Mark omissions with `// ...`.
- State whether an excerpt is verbatim, and from which revision and file, or simplified for explanation.
- Link to revision-specific permalinks, `https://github.com/<owner>/<repo>/blob/<full-sha>/<path>#L10-L20`, never to a branch. For private or local code cite path, line and SHA.
- Label every test as historical, introduced by the change, reduced from the change, strengthened from a historical test, or written for this report.

## Illustrations

Add a diagram when the defect is about order, lifetime, state or data flow, and prose would make the reader simulate it. Use a table for exact values. Skip it when the excerpt already says it.

| Defect | Representation |
| --- | --- |
| Enumeration, buffers, stream position | Data flow, or a table of positions |
| Concurrency, cancellation | Sequence diagram or timeline |
| Retry, state | State diagram |
| Disposal, ownership | Lifetime as a sequence diagram |
| Equality | Reference and value relations |
| Encoding | Byte table |
| Missing scenarios | Matrix of scenario against coverage |

Use native Mermaid that GitHub renders: quote labels that contain punctuation, do not use reserved words such as `loop` or `end` as participant or node names, keep it to about ten nodes, and say in the text what the diagram shows. Never let color alone carry meaning. Values in a diagram come from the verified run: trace the real implementation, off-by-one reads included, instead of drawing what the defect should look like in theory.

Render the diagrams if a renderer is already available. Otherwise check the syntax by reading and say that rendering was not verified.

## Style

- Precise, constructive and calm. The implementation made an assumption; nobody was careless.
- Explain why the original looked convincing. Most defects survive because the code and tests were reasonable for the cases someone had in mind.
- Give each case its own reasoning. If two cases read alike, merge them or cut the repetition.
- Separate what you measured, what you conclude, and what you suggest.
