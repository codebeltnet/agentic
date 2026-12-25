# Historical execution

How to compare two revisions without disturbing the caller and without fooling yourself. Commands use Git and the .NET SDK only; adapt them to the shell and to the repository's own test runner.

## Resolve revisions

First record the caller's state, so you can prove later that it did not change: `git status --porcelain=v2 --branch`, `git for-each-ref` and `git stash list`.

| Scope | Original (baseline) | Corrected |
| --- | --- | --- |
| Pull request | merge base of the base branch and the head | the head SHA the host reports now |
| Commit | its first parent | the commit |
| Merge commit | first parent for "what did merging bring"; the parents individually for a conflict resolution | the merge |
| Release comparison: two named releases, tags or versions | `A`, also when the two have diverged | `B` |
| Range `A..B` | `A` if it is an ancestor of `B`; otherwise the merge base, reported as such | `B` |
| Branch or HEAD | merge base with the default branch | the tip |
| Staged changes | `HEAD` | the index |
| Uncommitted changes | `HEAD` | the working tree, untracked files included |

- A release comparison asks what users of `A` get in `B`, so both named endpoints stay. `git merge-base --is-ancestor <A> <B>` tells whether they diverged. If so, report it with the merge base: the difference then also contains what only `A` had, such as a fix on a servicing branch that `B` never received. Use the merge base as an additional baseline when the question is which line introduced or corrected something, never as a silent replacement for `A`.
- Peel tags with `git rev-parse <tag>^{commit}`.
- Read a pull request with `gh pr view <n> --json baseRefOid,headRefOid,state,title,body,commits` or the host's equivalent. Reuse local objects when they already contain both SHAs. A fetch into the caller's repository creates objects and refs there, so fetch into the snapshot instead.
- A squash-merged pull request has one commit on the default branch; compare that commit with its parent when the head is gone.
- `git rev-parse --is-shallow-repository` tells whether history can be trusted. A missing parent in a shallow clone is missing evidence, not a root commit.
- The previous release is not automatically the baseline. Use `git tag --contains <introducing-commit>` to tell whether published versions carried the defect, and `git log -S'<code>' --reverse -- <path>` to find where it came from. An import or squash commit bounds the origin; it does not identify it.

When one commit in a larger change makes the correction, comparing that commit with its parent isolates the cause better than comparing the whole change.

## Create isolated snapshots

Use one independent clone per revision, in a short path outside the repository, such as a new directory under the OS temporary location:

```shell
git clone --no-checkout <repository> <work>/o
git -C <work>/o -c core.longpaths=true checkout --detach <original-sha>
git clone --no-checkout <repository> <work>/c
git -C <work>/c -c core.longpaths=true checkout --detach <corrected-sha>
```

A clone keeps tags and history, which builds that derive their version from Git need, and it has its own index, refs and build output. `git worktree add` would write to the caller's `.git`, and `git archive` drops the metadata. Submodules and Git LFS content need separate handling; report it when they are unavailable.

For staged changes, write the difference with `git diff --cached --binary`, then apply it in a clone of `HEAD` with `git apply`. For uncommitted changes use `git diff HEAD --binary` and copy the files listed by `git ls-files --others --exclude-standard -z`. These commands only read the caller's repository.

Local state has no commit to cite, so identify the whole materialized input instead, not only the patch: a patch leaves untracked files out. Before adding any test, stage the snapshot inside its own clone, and cite its tree with the `HEAD` it is based on. The tree ID covers every path, mode and content, and the same input always gives the same ID:

```shell
git -C <work>/c add --all
git -C <work>/c rev-parse HEAD
git -C <work>/c write-tree
```

Copy only untracked files that belong to the change or its build, and name those you left out.

Never share `bin`, `obj` or artifact directories between the two snapshots.

## Run the comparison

1. Build only the relevant test project, with the same options in both snapshots: `dotnet build <test-project> -f <tfm> -c Release`. Use the repository's own runner configuration.
2. Run the original relevant tests before any overlay: in the original snapshot as they are, and in the corrected snapshot in their original version. Where the change left those test files alone, or only added to them, the corrected snapshot already contains them. Where it altered them, the original version is an overlay of its own; if it does not compile there, report that, because it is a changed contract and not a failure.
3. Add the same defect-specific test to both snapshots, then build the test project again. A run with `--no-build` or of the built output otherwise still executes the tests from before the overlay:
   - Copy the test file of the change unmodified over the original snapshot, with any helper it needs. When the change only adds lines to that file, one run covers the original tests and the new ones.
   - If it does not compile there, keep the methods that use only API available in both revisions. Otherwise write a small new test. Put reduced and new tests in the same, clearly named folder in both snapshots.
4. Run the same filter in both snapshots. Confirm from the runner's output that the intended test ran, by its full name and not only by a count.
5. Save the output, the test identity, the failure message and the exit code.

Overlay tests only. Copying corrected production code into the original, or defective code into a fixture, no longer executes history.

The filter syntax depends on the runner, and a wrong one costs a run or finds zero tests. Check the project file and the repository's instructions first: `dotnet test --filter "FullyQualifiedName~<name>"` for VSTest, `-- --filter-class <name>` for xUnit.net v3 on Microsoft.Testing.Platform, `-- -class <name>` for the native xUnit.net v3 runner. Running the same built output several times is faster than rebuilding and valid while production code, tests, packages and options stay as they were. Any change to one of them needs a new build.

## Traps that produce false evidence

| Symptom | Likely cause | Response |
| --- | --- | --- |
| Both revisions fail to build in the same way | Environment: missing SDK, feed, workload, or an untracked strong-name key | Fix the environment with a switch the repository provides, or report BLOCKED. Never copy a private key. |
| A package or feed no longer exists | The revision cannot be restored as it was | Report BLOCKED for the real revision. A minimal stand-in for the missing API can still support the reasoning, but it is a substitute and never full confirmation. |
| Only the original fails to compile with the new test | The test uses new API | Reduce the test. This is not a defect. |
| The reproduction passes on both | It does not create the triggering condition, or there is no defect | Check the reproduction first, then the claim |
| The reproduction fails on both | Wrong expectation, incomplete correction, or a contract the fix does not promise | Return to the contract |
| It fails on the original with another exception than expected | A different defect or a setup problem | Not evidence for this case |
| A counter shows an impossible value | The measurement includes a second defect | Measure something the other defect cannot influence |
| The regression test fails, but on an assertion before the one that matters | A second defect or a changed detail, such as the number of exceptions | Write a test that reaches the property, or call the evidence partial |
| Zero tests ran and the exit code is 0 | Wrong filter or framework, or a build from before the overlay | Fix the filter, or build again |
| The run passes, but the overlaid tests are not in its output | The build failed and `--no-build` ran the previous output, or an overlaid file kept an older timestamp and the incremental build skipped it | Check the exit code of the build, set the file's last write time to now or build with `--no-incremental`, and look for the test by name |
| The result changes between runs | Timing | Replace delays with signals, then repeat |

## Concurrency, cancellation and hangs

- Let the workload signal its state, and assert on state: how many workers have started, how many are still running when the call returns, which elements were read. Prefer `TaskCompletionSource`, `CountdownEvent` or `Barrier` over sleeping.
- Make the failing direction deterministic. A bounded wait is acceptable when only the correct implementation has to sit it out, because then a slow machine cannot hide the defect.
- Do not give the held work a duration, such as `await Task.Delay(200)` in its body. On a slow machine it ends before the check, and the defect passes unseen. Let it wait for a gate that only the test opens. To show that a canceled call leaves work behind, wait until the work has started, cancel, and check with a bounded wait that the call has not returned while the gate is still closed: the defective version returns at once and fails. Then open the gate and check that the call ends. That bounded wait is the only timing left, so make it generous and say what it assumes.
- Whatever a test holds, it must let go, also when it fails. Release gates and cancel pending work in a `finally` block that starts before the first assertion or wait, and let the started work finish before you dispose what it uses. Otherwise a failed assertion turns into a hang, or into workers that disturb the next test. The better tests that you offer to the reader need this as much as your own reproductions.
- If the defect can hang or loop without end, bound the source, and run the test in its own process with a timeout that ends the process tree. A timeout is evidence only when you can show that the code under test, and not the environment, failed to make progress.
- Repeat a concurrency reproduction several times on both revisions and report how often each result occurred.

## Trimming, Native AOT and publishing

A claim about trimmed, single-file or Native AOT applications is not tested by an ordinary unit test, and a test that only checks an attribute by reflection is static evidence. Publish a minimal application that references each snapshot, and run it.

## Keep notes, not a second report

While you investigate, keep what the report will need: for each case the excerpts with path, lines and SHA, the source of reduced and new tests, the commands, and the observed results with their failure messages. For a large investigation write them to `evidence/` next to the report, one short file per case, so that a later context continues from them. Save them before you delete a snapshot.

These notes are for you and for a later replay. The report never refers to them, and it stays complete when somebody copies it alone. Mention the folder in your reply if you leave it.

## Write the reproduction

The report carries its own reproduction, because your snapshots and temporary files will be gone. Describe the shared setup once in an appendix and link to it from the cases:

1. Preconditions: SDK version, target framework, operating system if it matters, tools.
2. Two clones in a new directory, checked out at the full SHAs.
3. The tests to add, and to which snapshots. If a file comes from one of the revisions, take it from there with `git show <sha>:<path>`. If you wrote or reduced it, include the complete source in the report. A reader cannot get it anywhere else.
4. The build, then the focused run of each case with its filter, and the expected result on each revision: test names, failure message, values. Say which values vary between runs.
5. Cleanup of that directory only.

Use PowerShell 7 or the shell of the repository's audience, and use variables instead of paths from your machine. Do not use `--no-build` in a command unless a build of the same project with the same options precedes it after the last change of its input.

Then run the text of the report, not your memory of it: copy the commands into a clean directory and compare. If a part cannot be verified, say which.

## Write to an ignored place

Write to the repository's established ignored location for working files if it has one, confirmed with `git check-ignore`; `.bot/test-retrospective/<scope>/` is a good choice where `.bot/` is ignored. Otherwise use a directory outside the repository and tell the user where it is. Do not edit `.gitignore`. Name `<scope>` after the comparison, such as `pr-186` or `v1.0.0-v1.1.0`, and add a suffix when that directory already holds a report.

Finish by comparing the caller's repository with the state recorded at the start, and delete only the snapshots you created. A build server can keep files in a snapshot open; if deletion fails once, name the directory in the reply instead of shutting down servers that others may use.
