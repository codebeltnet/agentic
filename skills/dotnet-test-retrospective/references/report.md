# Report

The reader is an experienced developer, often the one who wrote the code. After one case they should be able to say: "I see why my implementation looked correct, why my tests agreed with it, what I assumed, and how I would find it next time." A report that proves the defect but leaves that open has failed, however accurate it is.

[The finished example](../assets/example-report.md) shows one case at full depth. Use it as a measure of quality, not as a form to fill in.

## One document

Everything is in one Markdown file, whatever the number of cases. It stays complete when somebody mails it or copies it to another repository: no sibling documents, local images, relative links to source or JSON, or temporary paths. Length is not a problem that needs a solution; missing explanation is. Use internal anchors for navigation, and add a table of contents once there is more than one case. Renderers derive different anchors from headings with emojis, so put an explicit `<a id="case-1"></a>` on its own line before each heading that is a link target.

A link usually breaks when a section is renamed, merged or skipped after something already points to it. After the last edit, extract every `](#target)`, every reference definition such as `[label]: target`, every HTML `href` and `src`, and every `id="target"` with a command, outside code blocks and inline code. Correct each internal target that has no anchor and each link or image that needs a local file. Reading the file does not find these.

| Part | Content |
| --- | --- |
| Title | Repository, "Test retrospective", and the release or comparison in words |
| Introduction | A few sentences that make the reader curious: what looked fine, and what was not |
| Summary | The most important findings and lessons, readable on their own |
| Contents | Links to the cases and appendices |
| Evidence overview | One compact table: case, original tests, regression on original, regression on corrected, conclusion |
| Case studies | One per lesson, see below |
| Recurring lessons | What several cases share, only if they do |
| Other findings and claims | Findings that were not selected, blocked or merged; claims that are not defects; changed expectations with old value, new value, reason, independent evidence and your reading |
| Limitations | What was not run and what that means for the conclusions |
| Appendix: reproduce | Setup, added test sources, commands, expected results |
| Appendix: provenance | Full SHAs and their roles, environment, test identities, origin of each test |

For a single case, merge the parts that would repeat each other. Open with the story, not with a wall of SHAs, switches and environment data; abbreviate SHAs in the text and keep the full ones in the appendix. Explain differences between the numbers of claims, findings, confirmed defects and cases in a sentence or a small table. A related defect that remains is not one of them: name it in the summary as still open, and keep it out of the evidence overview, which shows what the change corrected.

## A case study

A case is an investigation that the reader follows, not a record of one. The questions below are the usual order. Rename, merge or skip what does not apply, and let the headings speak about the subject. Two cases with the same skeleton and interchangeable sentences are a sign that the thinking stopped.

| Question | What the reader needs |
| --- | --- |
| 🐛 What went wrong? | A concrete scenario with input, expected and actual result, and why a consumer would care. No internals yet. Title the case after what one could observe |
| 📜 What was promised? | The contract before the fix: documented, reasonably expected or left open, and what the .NET abstraction involved guarantees and does not |
| 🔬 How did it work? | The original code, followed step by step on that input to the operation where it goes wrong |
| ✅ What did the tests get right? | The historical test itself, what it establishes, and what it still protects |
| 🔍 What did they not ask? | The assumption that test and implementation share, and why the test looked convincing. Separate the decisive omission from other weaknesses |
| 🧪 Would this have caught it? | The variations with measured results, each with its reason. Start with the ones a reader would try first |
| 💡 What made the difference? | The smallest change that exposes the defect, why it works, and how to arrive at it from the contract |
| 🧑‍💻 What does the better test look like? | The regression test in the repository's framework and style, the purpose of its important assertions, and how it relates to the original test. Judge the change's own test honestly |
| 📊 What did the comparison show? | Observed results before and after, with the decisive failure message. Measurement here, interpretation elsewhere |
| 🔧 How was it corrected? | The corrected code, why it restores the contract, and its costs, compatibility effects and open ends |
| 🔎 Could the same mistake exist elsewhere? | Only when a [related defect](escape-analysis.md#related-defects) or a well-founded suspicion exists: why this defect made you look, where the sibling is, the assumption they share, its excerpt with a link to the exact revision, whether it is still defective and how you know, and what to correct or check next |
| 🎓 What to do differently? | One decision about production design and one about test design, then a principle that applies elsewhere |
| 🔁 How to reproduce it? | A link to the appendix and to the original code, original test, correction and regression test |

A useful lesson names a decision: "When a method accepts a `Stream`, treat the count returned by `Read` as an answer, not as a confirmation." A lesson that could end any report, such as "write more tests" or "cover edge cases", says nothing.

## Excerpts

Each confirmed case shows four pieces of code in fenced `csharp` blocks: original implementation, historical test, better test, corrected implementation. If one does not exist, say so; that no test existed is a finding. A link or a description does not replace the excerpt.

- Quote only the lines that carry the explanation, with enough around them to read them. Mark omissions with `// ...`.
- Explain the important lines next to the block. Do not leave the reader to find the interesting one.
- Say what the block is: verbatim from a revision and file, a reduced test, a test written for this report, or simplified for explanation. Never present a simplified version as historical.
- Link to the exact lines, `https://github.com/<owner>/<repo>/blob/<full-sha>/<path>#L10-L20`, never to a branch. For private or local code cite path, line and SHA.

## Illustrations

When prose would make the reader simulate state, order, lifetime or data movement, show it:

| Subject | Representation |
| --- | --- |
| Enumeration, buffers, stream position | Table with one row per operation: what the caller gets, what the source has left |
| Concurrency, cancellation | Sequence diagram or timeline, before and after |
| Retry, state | State diagram |
| Disposal, ownership | Lifetime as a sequence diagram |
| Equality | Table or graph of reference, value and hash code |
| Encoding | Byte table |
| Missing scenarios | Matrix of scenario against outcome |

A defect about state, order or lifetime almost always deserves one; a wrong constant does not. Say in the text what to look at. Values come from the verified run: trace the real implementation, off-by-one reads included, instead of drawing what the defect should look like in theory. Label a conceptual drawing as such.

Use native Mermaid that GitHub renders: quote labels that contain punctuation, do not use reserved words such as `loop` or `end` as participant or node names, keep it to about ten nodes, and never let color alone carry meaning. Render the diagrams if a renderer is already available. Otherwise check the syntax by reading and say in the reply that rendering was not verified.

## Restricted findings

A security defect that is still undisclosed, and everything that reveals it, is restricted. The deliverable leaks through its weakest file: a neutral report beside a test source named after the attack has disclosed the finding.

- Write about it only in a directory of its own beside the shareable one, such as `.bot/test-retrospective/<scope>-restricted/`, in the same ignored place. Its main file states the violated guarantee, the affected revisions, the evidence status and what the user has to decide.
- Test sources and patches, inputs, commands, reproduction steps, failure messages, logs, diagnostic files and working notes about it go to that directory too, or are deleted with the snapshot. Keep them only while the evidence needs them. The file that somebody may forward first, the main one, contains no working input and no steps to exploit the defect.
- A correction shows the defect. A patch, excerpt or diff that contains it is restricted, also when it belongs to a case about something else. If a case cannot be told without it, that case is restricted as well.
- The shareable report says at most that one finding is handled separately, without its component, revision or kind, and its counts leave the finding out. When the whole scope is restricted, there is no shareable report yet: say so, and offer to write it after disclosure.
- Name the restricted directory in the reply, and ask the user to settle disclosure before anything in it is shared.

## Style

- Speak to the developer as a respected colleague: precise, constructive and calm. The implementation made an assumption; nobody was careless.
- Explain why the original looked convincing. Most defects survive because the code and tests were reasonable for the cases someone had in mind.
- Prefer short paragraphs, concrete values and progressive explanation. Introduce an abstraction before relying on it.
- Use emojis as signposts in headings, consistently and sparingly.
- Keep tables narrow enough to read without scrolling: no long signatures, assertion messages or SHAs in cells.
- Separate what you measured, what you conclude, and what you suggest.
