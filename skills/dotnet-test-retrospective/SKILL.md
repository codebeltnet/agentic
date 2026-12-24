---
name: dotnet-test-retrospective
description: >
  Use when the user wants a retrospective of a .NET defect correction in a pull request, commit, release range or local change: why existing tests missed the defect, whether regression tests really prove the fix, or how it should have been tested. Exclude writing tests, version-bump advice and general code review.
---

# .NET Test Retrospective

Turn a defect correction into an engineering case study backed by execution evidence. For each claimed correction, answer four questions: what was wrong, why the existing tests passed anyway, whether the correction demonstrably resolves it, and what the developer can carry into the next design.

The core of the work is one comparison: the same behavioral test, with the same expected result, run against the original and the corrected production code.

| Test | Original | Corrected |
| --- | --- | --- |
| Original relevant tests | PASS | PASS |
| Defect-specific regression | FAIL | PASS |

That is the expected pattern for a previously undetected defect, not a target. Investigate and report any other outcome as it is.

## Match the depth to the question

Decide this first. It determines what you read, run and write.

| Request | Work | Answer |
| --- | --- | --- |
| A narrow question about one test, assertion, defect or conclusion | Resolve the original and corrected revision to full SHAs as in step 1, then steps 3 and 4 for that point only. Read the references only when a revision or a run causes trouble | A few paragraphs in the reply: the direct answer first, the reason, the decisive excerpt or better test, and one line of evidence that names both SHAs. No file, matrix, run log or list of assumptions. |
| One correction | The whole workflow for one case | One short document |
| A pull request, release or range with several corrections | The whole workflow, representative cases first | Overview, with case files when needed |

A narrow answer keeps the insight: say which assumption the test shared with the code. It leaves out whatever the user did not ask for. Mention another important finding in one sentence and offer to go into it.

## Boundaries

The skill analyzes. A request for a retrospective does not authorize anything else.

- Leave the caller's checkout, index, branches, stashes, tracked files and `.gitignore` as they are. Work in isolated snapshots. Offer fixes to code or tests as recommendations.
- Keep the report and evidence local. Do not publish, upload, commit, push, open issues, or write to a pull request unless the user separately asks for exactly that.
- Building a revision executes its code and build scripts. Before building a revision from someone the user has no reason to trust, such as a fork's pull request, say so and get agreement, or stay with static analysis. Never copy secrets, signing keys or credentials into a snapshot, and never run tests that reach shared or production systems.
- Remove secrets, tokens, personal data and machine-specific paths from everything you write.
- Keep an undisclosed security defect out of the ordinary report. Describe it in a separate local file, state the violated guarantee and the evidence status, and leave out steps that would help an attacker. Tell the user it exists and that disclosure is their decision.

## Workflow

### 1. Resolve the scope

Take the change from the request: a pull request number or URL, commit, range, branch, tag, release comparison, staged or uncommitted changes. Honor any narrowing to a package, type, method, file, test class, defect or target framework. Ask only when two readings would lead to different investigations.

Resolve every revision to a full commit SHA, whatever the size of the question, and keep these roles apart, because they are often different commits: the one that contains the defect, the baseline of the change, the correction, the source of the regression test, and the last published release. Read [references/historical-execution.md](references/historical-execution.md) before resolving revisions or executing anything; it covers each kind of scope, isolation, and the traps that produce false evidence.

If a revision is missing or ambiguous, say so. Never substitute another baseline silently.

### 2. Turn claims into cases

Commit messages, pull request text and changelog entries are claims to investigate. Read the actual diff of production code and tests, then list the claims and classify each as a correctness defect, missing validation, lifetime, concurrency or cancellation defect, security hardening, performance, new capability, intentional behavior change, refactoring, or documentation. Group claims with one root cause, but keep affected public contracts visible.

Compare the tests of both revisions as carefully as the production code. **When the expected result of an existing test changed, always say so**, whatever the claim is: name the old value, the new value, the reason, and whether anything independent of the change supports it. A test that disappeared while a similar one appeared is the same expectation renamed. Read [Changed expectations](references/escape-analysis.md#changed-expectations) when you find one; it may correct a wrong expectation, redefine the contract, or conceal a regression.

Only claimed defects become cases. List the rest briefly in their own section and never count them as confirmed defects.

For a large change, settle two or three representative cases end to end before widening. This exposes environment and method problems while they are cheap.

### 3. Establish the contract before reading the fix as the answer

Derive the intended behavior from what existed at the original revision: signatures, XML documentation, tests, examples, interfaces and base classes, .NET contracts, and Git history. State whether it is documented, a reasonable consumer expectation, or unspecified. The corrected code shows what the author wants now, not what was promised then. When the contract is ambiguous, present the readings instead of choosing one quietly.

Check also what the correction leaves open. A fix can resolve the claimed defect and still keep a surprising contract, or leave the same mistake in a sibling. Search the corrected revision for the defective pattern and report what you find as a separate observation.

### 4. Produce the evidence

Follow [references/historical-execution.md](references/historical-execution.md). In short:

1. Run the original relevant tests, as they were, against the original and the corrected code. The first shows that they missed the defect, the second that the correction keeps what they established. When the change removed or altered one, or it does not compile against the corrected code, say so and run those that remain.
2. Run the same defect-specific test against both revisions. Prefer the change's own regression test, unmodified. If it does not compile against the original because it uses new API, reduce it to the smallest behavior both revisions can express, and label it as reduced.
3. Build after adding a test and confirm by name that the intended test was discovered and ran. Until then a result belongs to an older build or to another test.
4. Read which assertion failed. It counts only when that assertion expresses the claimed defect. A test can fail earlier, on a precondition or on a neighboring defect, and then says nothing about the property in its name.

Compilation errors, failed restores, a missing SDK or signing key, timeouts of the environment, zero discovered tests and unrelated exceptions prove nothing about behavior.

**A reproduction that passes on the original code is a question, not a verdict.** Reproductions inherit the same blind spots as the tests they replace. Before concluding "not reproduced", check that the reproduction really creates the triggering condition, for example that a "single-use" source cannot be enumerated twice. Equally, check that a failing number measures only this defect and not a neighboring one.

Where it helps the reader, vary one factor at a time, such as input and assertion, to show which one hid the defect. Measured results beat plausible explanations and are often surprising.

### 5. Explain why the existing tests passed

Read [references/escape-analysis.md](references/escape-analysis.md) before writing this part. It covers how to find the precise gap and how to assess the regression tests that the change adds. Read the whole historical test, including the final assertions, before describing what it misses.

### 6. Classify

| Classification | Requires |
| --- | --- |
| Confirmed | Step 3 established that the original violated its own earlier contract, **and** a relevant reproduction fails on the original for that reason and passes on the corrected code |
| Partially confirmed | Supporting evidence exists, but an important part of the comparison is missing |
| Not reproduced | A sound reproduction did not show the claimed failure |
| Contradicted | The evidence contradicts the claim |
| Behavioral change | Behavior changed, but no violation of the earlier contract is established, because that contract was unspecified, ambiguous or different. A test that fails before and passes after shows the change, not a defect |
| Inconclusive | Environment, history or technique prevents a reliable conclusion |

Report execution status separately: PASSED, FAILED, SKIPPED, NOT RUN or BLOCKED describes a run, not a conclusion. Static analysis alone never yields Confirmed. Neither does a comparison in which a stand-in replaced an unavailable dependency or the historical code was altered to run: that is Partially confirmed at best, with the substitution named beside the classification. Claim that a specific edit caused the difference only when you isolated it or nothing else in the comparison could explain it.

### 7. Write the report

Read [references/report.md](references/report.md) before writing. The deliverable is a Markdown file that an experienced developer wants to read and share: a short summary and evidence matrix first, then a case study per significant defect. Use one document for a small investigation, and an overview with linked case files only for a large one. Brevity shortens the text, not the evidence: a short report about a defect still rests on the executed comparison.

Write about the code and its assumptions, never about the person who wrote them.

### 8. Check and finish

- Every result in the report traces to a run you performed, or is labelled as static analysis.
- Every changed expectation is identified with its old and new value.
- Counts in the summary match the matrix and the cases.
- Reproduction commands work as written, links resolve, and diagrams match the verified behavior.
- The caller's repository is in the state you found it. Compare `git status` and refs with what you recorded at the start.
- Snapshots and temporary projects you created are removed, or kept and named if the user will replay them.

Reply with the report's location, the classification counts, the main lesson, and anything that is blocked or needs a decision. Do not repeat the report in the reply.

## Staying proportionate

Run focused tests, not whole suites. Use one modern target framework that the repository supports, and add others only when the defect depends on them. Restore each revision once, reuse a build for every run until an input of it changes, and rebuild only the test project after adding a test. Run only the pairs that the evidence table asks for, group cases that share a baseline, and bound parallel work. Leave benchmarks out: a performance claim needs a performance experiment, so report it as not assessed here.

Every step repeats the whole conversation as input, so many small steps cost more than long output:

- Read the references you need together, once, before you start. Take the diff, the historical tests, the documentation and the log of the affected files in one command, and keep the result instead of reading it again.
- Prepare and build both snapshots in one command, then run the same filter in both and print only the failures and totals.
- Stop when the comparison answers the question. Probe further only if the result would change a conclusion; describe other edge cases as observations from reading.
- Write the report once, at the end, from the results you have. Correct it with one edit.

If other skills are installed, `dotnet-csrun` suits a published-package reproduction without a project, `dotnet-remote-testing` an SDK or operating system missing on this machine, `dotnet-benchmark` a performance claim, and `dotnet-change-impact` a version recommendation. None is required.
