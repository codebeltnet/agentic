# Escape analysis

How to explain, precisely and fairly, why a passing test suite did not reveal a defect, and how to judge the regression tests that a change adds.

## Find the gap

Read each relevant historical test completely, in its historical version, and write down what it establishes: which input, which action, which observable result. Then ask where the defect slips through.

| Layer | Questions | Typical gaps |
| --- | --- | --- |
| Input | Which equivalence class does the data represent? What does it never vary? | Lists where the API accepts any sequence; no empty, boundary, negative, descending or fractional values; seekable, fully buffered streams |
| Action | Which path runs? Who cancels, fails or disposes, and when? | Success only; cancellation before the start but never during the work; one batch where the defect needs two |
| Assertion | Would a wrong result satisfy it? | Counts without content; "throws something"; wide ranges; order ignored by sorting first |
| Doubles | Is the fake better behaved than reality? | Streams that always fill the buffer; mocks that verify a call but not its effect |
| Expectation | Where does the expected value come from? | Copied from the implementation; a comment that explains the code instead of the contract |
| Existence | Is there a test at all? | The type is covered only through a caller that uses its easy path |

Name one primary reason for each case, and secondary ones only when they matter. Useful labels: missing test, missing input variation, missing boundary, missing negative scenario, missing assertion, incomplete assertion, overly permissive assertion, incorrect expected result, implementation-coupled assertion, unrealistic double, unrepresentative data, missing concurrency, cancellation or lifetime scenario, ambiguous requirement.

**Look for the assumption that the test and the implementation share.** If both assume that a sequence can be read twice, no amount of similar tests reveals the problem. This is usually the most instructive sentence of a case study.

## Counterfactual analysis

The gap above is a hypothesis. Test it by asking the question that the developer will ask: "What if I had written the test a little better?"

Start from the historical test and list the changes that a careful colleague would plausibly propose in review. Then run each against the original code:

| Kind of change | Examples | What a pass on the original tells |
| --- | --- | --- |
| Stronger assertion, same input | Content instead of count, exact exception, order | The input satisfies the hidden assumption, so "assert more" would not have helped |
| Different input, same assertion | Lazy, larger, random or boundary data | The variation looks new but belongs to the same class of input |
| Different scenario | Failure, cancellation in progress, second call, disposal | The scenario lacks the state in which the defect lives |
| Different observable | Reads, active workers, open handles, bytes left | The library or runtime may compensate, or the observable is not affected |

Change one thing at a time. When input and assertion both look weak, run the four combinations. Four to seven variations usually settle a case; stop when each remaining idea would repeat an answer you have. A full matrix of every combination hides the point.

Then name three things in plain words:

1. **The decisive difference:** the smallest change that turns the test red, and the operation in the original code that it reaches. It can be the input alone, the assertion alone, both together, or a moment in time.
2. **The near misses:** the changes that sound right and still pass, each with the reason. This is where most readers recognize themselves.
3. **How to get there without knowing the defect:** the property of the signature, type or contract that leads to the decisive change. Do not present the revealing input as a trick. A reader should learn how to derive it, not to memorize it.

Look also at what the historical test already had in its hands. Sometimes it recorded or printed the revealing value and never compared it.

Mark each outcome as one of these, and never mix them in a table without a label:

- **Executed:** you ran it on that revision. Give the observed value, not only pass or fail.
- **Static reasoning:** follows from source you read. Say from which lines.
- **Proposed:** a suggestion that was not run.
- **Unverified:** a hypothesis, with what would settle it.

A variation that depends on probability or timing passes or fails by chance. Repeat it, report how often each result occurred, and look for a deterministic variant. Explain the odds when they are the reason why the original test was unlikely to ever be lucky. Give them as an estimate, state the runtime and the distribution that it assumes, and keep calculated values apart from measured ones. "Practically certain under these assumptions" is honest; "certain" and "impossible" are not, however small the remainder.

## Judge tests fairly

- A test with a wrong expectation is incorrect. A test that establishes part of the contract correctly is incomplete, and usually worth keeping. Say which one it is and what it still protects.
- Say first what the test was right about. It gave its author confidence for a reason, and that reason is usually sound for the cases it covers.
- Do not recommend deleting a test because it missed this defect. Say whether to keep it beside the better one or to extend it.
- A test that pins an implementation detail can turn a defect into expected behavior. Point it out, and check whether the correction had to keep that behavior.
- Coverage shows which lines ran, not which inputs or outcomes were distinguished. Mention coverage when it helps explain the case, with numbers only if you measured them.

## Related defects

A defect that came from an assumption may have more than one home, because neighboring code is often written with the same picture of an API. Search for the assumption, not for the corrected line: the sibling often uses another member, type or name.

| Confirmed defect | Assumption to look for | Where it may recur |
| --- | --- | --- |
| Equality that compares hash codes | Equal hash codes mean equal values | Other `Equals`, `==` and comparer implementations |
| One `Read` treated as a full buffer | A call delivers everything that was requested | The asynchronous counterpart, sockets, text readers |
| A guard added to one overload | Callers always enter through this overload | Other overloads, extension methods, builders |

These rows show the step from defect to assumption. They are not a checklist; derive yours from the case at hand.

Read every candidate that you mention, with its callers' view: what does its own documentation, signature or test promise, and which input would break that promise? The same expression can be right in one place and wrong in another, because the contract differs or a surrounding line compensates. Then place it:

| Finding | Requires | In the report |
| --- | --- | --- |
| Related defect, still present | Its own contract is violated, and a focused test fails on the corrected revision for that reason | Contract, excerpt, input, expected and actual value |
| Suspicious | The assumption is visible, but the contract is unclear or nothing was run | What was read, and what would settle it |
| Legitimate | The contract or the surrounding code makes it right | Mention it only when the contrast teaches something, with the reason |

Give the focused test an input that triggers the assumption and one that does not, so that a pass beside the failure shows what matters. There is no corrected version to compare with, so call the result "still present at" the revision, not "Confirmed" in the sense of the classification. If local history already holds a later correction, say so.

When a search returns many candidates, read the closest ones and say how many you did not read. Offer the correction as a recommendation; the change being assessed did not promise it.

## Changed expectations

A change that alters the expected result of an existing test moves the measure along with the code. Afterwards both agree, which proves nothing about who was right. Look for altered values, exception types, ranges and tolerances, for assertions that were loosened or removed, and for tests that were deleted, skipped or replaced under a new name.

For each one report:

| Question | Where to look |
| --- | --- |
| What was expected before, and what is expected now? | The test at both revisions, for the same input |
| Why did it change? | Commit message, pull request, linked issue. Say "not stated" if nothing explains it. |
| Does independent historical evidence support the new value? | Documentation, specification, examples, other tests or callers that existed before the change. The new code and its message are not independent. |
| Did the old assertion expose something the new one hides? | Run the old assertion against the corrected code and the new one against the original |

The last run almost always fails in both directions; that shows the change, not which side is right. The evidence decides:

- **The old expectation was wrong.** Earlier documentation or a specification supports the new value. The change is a legitimate correction, and the old test had pinned the defect.
- **The contract was redefined.** The old value was documented or deliberate, and the new one is a decision. Classify it as a behavioral change and name the consequence for consumers.
- **The assertion conceals a regression.** The old value still follows from the contract, and the test was adapted to make the new code pass.
- **Undecided.** Nothing independent supports either value. Present both readings.

A changed expectation is a question, not a fault. Many are correct and necessary.

## Assess the regression tests of the change

Run them against the original code. The result sorts them:

- **Fails for the expected reason:** real regression evidence.
- **Fails for another reason:** a neighboring defect or an earlier assertion stops it. It does not yet show that the claimed property is protected.
- **Passes on the original:** it does not detect the claimed defect. It may still document a preserved behavior or a rejected alternative; say which.
- **Cannot compile on the original:** it verifies a new capability. If it claims to guard an older contract, suggest a version that uses only the older API.

Then look at quality: assertions on attributes, private members or type names instead of behavior; delays that make a result depend on machine speed; ranges wide enough to accept the defect; only one of several affected entry points; duplicates without new evidence. Suggest the smallest improvement.

Permanent regression tests are ordinary tests of the current code. Never recommend that they depend on old revisions, old packages, a second checkout or this process.
