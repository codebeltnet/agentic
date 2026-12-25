# Repair

## Edit an existing page

1. Read the file immediately before the edit, not from memory, a subagent's output or an earlier excerpt.
2. Replace a named section such as `## Basic usage` from its heading through the end of its body, never from inside the section or a code fence. For a code example, include the opening fence, the whole block, the closing fence and the prose that explains it.
3. Reread the section afterward: the heading appears once, every fence is closed, and no old fragment is left above or below.

## Resolve a validation problem

The validator does not guess replacement APIs. Work from its diagnostics until validation passes:

1. Keep a short repair ledger with, per diagnostic, the result file, the exact message, the affected Basic usage block, the source evidence needed and the planned edit.
2. Inspect the failing snippet and the exact failing line before you speculate about framework internals, overload resolution, dependency injection, logger categories or validator behavior.
3. Allow at most one quick hypothesis. If source, tests or the failing line do not confirm the cause, replace the example with one backed by source, tests or source-valid external usage.
4. Make one focused edit per diagnostic, then validate again.

Never rewrite a passing example because of an unrelated search hit.
