# Testing

Load for test design, test review, regression work, and functional, integration, or contract testing.

## Purpose

Tests provide evidence that the required behaviour works. A test that cannot fail for a real defect is noise.

## Outside-In verification

1. Establish the expected observable outcome before implementation. Trace the complete execution path and identify the collaborating components, including external dependencies.
2. Verify the capability through its normal entry point with a functional or end-to-end test under representative conditions. For a composed capability, this is the primary evidence of overall correctness. Exercise the production orchestration, configuration, sequencing, state transitions, permissions, failure propagation, recovery, and artifact handling where they affect the outcome.
3. Use integration tests for real collaborations and wiring, and contract tests for boundary agreements. Exercise real executables, protocols, dependencies, and infrastructure interactions when correctness depends on their behaviour.
4. Use unit tests for isolated logic, edge cases, and precise failure semantics.

Run the production implementation with real collaborators. Substitute external infrastructure only where necessary and preserve the relevant behavioural contract. Choose operating systems, CPU architectures, runtime and tool versions, filesystem semantics, permissions, and execution identities that can expose the relevant failures. A check that runs as root cannot establish behaviour that depends on an unprivileged runner's permissions.

Use the lowest-cost check that can establish the required behaviour at each level. Scale functional verification to the complexity and consequences of the collaboration, even when the diff is small. A focused check may suffice for a trivial isolated change. Report unit-test coverage, integration verification, and functional or end-to-end acceptance as distinct evidence, with the execution scope of each.

## Qualities of a good test

- **Deterministic** - no reliance on timing, ordering, network flakiness, or ambient state.
- **Diagnostic** - when it fails, the failure message points at the cause.
- **Readable** - intent is obvious; the test documents the behaviour.
- **Explicit about intent** - arrange/act/assert (or given/when/then) is clear.
- **Isolated where appropriate** - independent of other tests' side effects.
- **Fast enough for its tier** - matched to how often it runs.

## Do not

- DO NOT over-mock. Mocking everything tests the mocks, not the system. Mock at real seams (I/O, time, external services), not every collaborator.
- DO NOT copy implementation logic into the test; assert against expected results, not a re-derivation.
- DO NOT weaken an assertion just to make a test pass. Change an assertion only when the **prior expectation was actually wrong**, and say so.

## Regression

For an observed defect, reproduce the failure with a regression test and verify that the same test fails before the correction and passes afterwards. Use the affected production path and the conditions that exposed the defect. Report any part of that verification that could not be completed.

## Reviewing tests

Ask: What real defect would this catch? If the answer is "none," the test is decoration. Flag tests that assert on incidental detail (call counts, private state) rather than observable behaviour.
