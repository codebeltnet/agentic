# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.19.0] - 2026-12-31

This minor release adds the `git-worktree-hardlink` and `git-remote-deliver` skills and the `cli-development-version` repository tooling command. It consolidates the unpublished work intended for 0.18.1 and 0.19.0 into this entry, so that `git-keep-a-changelog` writes one entry for 0.19.0 and blocks when the publication of 0.18.0 is unclear. It also fixes how `git-remote-pr` identifies a remote and refuses an authorized push when a remote's push URL leads to another repository. The `git-remote-deliver` skill needs `Codebelt.Agentic.Cli` 0.19.0, because an older CLI does not have its command.

### Added

- Added the `git-worktree-hardlink` skill (`skills/git-worktree-hardlink/SKILL.md`), which shares explicitly selected Git-ignored local files, such as keys or local settings, across existing and future worktrees as hard links, installs a native `post-checkout` hook for worktrees created later, validates the selection, leaves conflicting files untouched, asks for confirmation before it changes a shared hook, and checks or uninstalls the links through `scripts/worktree-hardlink.sh`,
- Added the `git-remote-deliver` skill (`skills/git-remote-deliver/SKILL.md`) and its `git-remote-deliver` capability in `Codebelt.Agentic.Cli` (`src/Codebelt.Agentic.Cli/GitRemoteDeliver/DeliverApp.cs`), which takes approved work through commit, publication, hosted validation and automated review until a person can merge it, with `inspect`, `watch`, `retry`, `reply` and `resolve` subcommands. One delivery request covers every repair round, with or without `yolo`, and `--ask` asks once for each round,
- Added `git-remote-deliver watch` (`src/Codebelt.Agentic.Cli/GitRemoteDeliver/DeliverWatch.cs`), which observes a pull request until a check fails, a review changes, a conflict or another push appears or every check ends, survives temporary GitHub failures, and reports a deadline or a failed observation as such instead of ending silently,
- Added `--replaces` to `git-remote-pr plan` (`src/Codebelt.Agentic.Cli/GitRemotePr/PlanReplacement.cs`), which replaces a plan whose execution failed with one for the same commits, branch, target and content, refuses anything else, also when it would overwrite a title or description that somebody edited in the meantime, and stops after three failed plans,
- Added bounded retries of transient CI failures to `git-remote-deliver retry`, which limits job retries per commit and refuses runs of other pull requests, and added progress heartbeats and time limits to its commands,
- Added `cli-development-version` to the repository tooling (`tooling/Agentic.Tooling/Packaging/AgenticCliDevelopmentVersion.cs`), which prints the stable package version that development builds of an unversioned checkout use: the authoritative version or, without one, the latest listed NuGet.org version plus one patch.

### Changed

- Changed `git-keep-a-changelog` (`skills/git-keep-a-changelog/SKILL.md`) to write one entry for the target version of unpublished merged work, to treat version prefixes of merged pull requests as release intent rather than release boundaries, and to write no entry under a lower version heading,
- Changed the release-scope resolution (`src/Codebelt.Agentic.Cli/GitKeepAChangelog/ReleaseScopeApp.cs`) to block rather than guess when the publication of the preceding release is unclear, and to name the publication evidence that is missing, which `--check-publication` and `--publication-evidence` collect. Supplied evidence also counts for an explicit base and for a tag that was never published,
- Changed `git-remote-pr` (`skills/git-remote-pr/SKILL.md`) to disclose the co-author trailers of the commits that a plan publishes without rejecting them (`src/Codebelt.Agentic.Cli/GitRemotePr/PullRequestCommands.cs`), so that a person decides whether the repository wants them, and to recover a failed publication within a delivery that the user already requested instead of asking for another approval,
- Changed `agent-smith` (`skills/agent-smith/references/dotnet.md`) to keep .NET guard diagnostics that state the constraint the caller must meet, and to accept duplication that improves diagnostics,
- Changed `dotnet-test-retrospective` (`skills/dotnet-test-retrospective/SKILL.md`) to start at once when the request names a comparison, to check every finding for security impact before it writes notes or evidence, to read each reference in full when its step begins, to write no report for a direct question or a review of an existing retrospective, and never to run commands or test code from the report,
- Changed `AGENTS.md` and `CODING_STANDARDS.md` to define delivery authority and routing, to forbid automatically generated co-author trailers in agent commits, and to document development versions and the renewal of the contributor CLI,
- Changed the CI workflow (`.github/workflows/verify.yml`) to run the hardlink provisioning and unversioned contributor tests, to check a changed CLI sync with the .NET 10 SDK alone, and to raise job time limits to 30 or 35 minutes,
- Changed the contributor package and the install sync (`tooling/Agentic.Tooling/Packaging/ContributorPackage.cs`, `tooling/sync-skill-install.ps1`) to activate the CLI of the checkout that is synchronized, also when other worktrees work on the same version, to name the build that it replaces, to keep a working build for contributions that change only skills, and to retire interim packages only when their replacement runs.

### Fixed

- Fixed the release scope of `git-keep-a-changelog` (`src/Codebelt.Agentic.Cli/GitKeepAChangelog/ReleaseScopeApp.cs`), which ignored merged work when the branch was named for a lower version than that work was intended for, so that unreleased pull requests could be written under the wrong version or left out,
- Fixed `git-remote-pr` (`src/Codebelt.Agentic.Cli/GitRemotePr/PullRequestCollector.cs`) to identify a remote by the URL that Git actually reads, after `url.*.insteadOf` rewriting, and to read the first URL of a remote that has several,
- Fixed `skill-evaluations` (`src/Codebelt.Agentic.Cli/Evals/Runners/ClaudeRunner.cs`) to finish evaluations with a Git workspace on Windows, where the read-only object files of Git stopped the run after the models had finished.

### Security

- Made `git-remote-pr` (`src/Codebelt.Agentic.Cli/GitRemotePr/PullRequestCollector.cs`) refuse an authorized push when a remote's push URL leads to a repository other than the one that was compared, and to name the setting to correct without printing the URL, because the URL can hold credentials.

## [0.18.0] - 2026-12-25

This minor release adds the `dotnet-test-retrospective` skill, makes pushing to an open pull request and editing its title, description or assignees separate, explicit choices in `git-remote-pr`, and adds `--directory` to the CLI so that inspected repositories no longer choose the CLI that inspects them. It also hardens several skills against untrusted input, including package ids, symbolic links and fetched text, makes `digest` run examples only with approved packages, and corrects `git-visual-squash-summary` for large branches and for summary lines that reversed or overstated a change.

Two changes are breaking. `git-remote-pr prepare` now requires `--operation create` or `--operation update`. For an open pull request, `plan` calls that pass `--title` and `--body-file` alone fail, unpushed commits stay local, and the authenticated account is no longer assigned. `execute` now reports the title, assignees and totals that GitHub has after the write, so `assignee` is `null` for an unassigned pull request. Add `--push` to push, and `--edit` with the fields to change. `digest --validate-results` now runs nothing until every package it lists is approved with `--approve-package`. Update the skills and `Codebelt.Agentic.Cli` together: an older CLI rejects the new `git-remote-pr` commands before any work, and an older skill gets an error that names the missing option.

### Added

- Added the `dotnet-test-retrospective` skill (`skills/dotnet-test-retrospective/SKILL.md`) for pull requests, commits, ranges, release tags and local changes, which delivers one self-contained, illustrated Markdown document with a full case study for every distinct defect: the original code and test, executed variations that show which test improvement would have revealed the defect and which would not, the better test, the correction and steps to reproduce it; it offers the available comparisons when none is named (`FORMS.md`), ships a worked example (`assets/example-report.md`), keeps evidence local and leaves the analyzed repository unchanged, reports every changed expectation of an existing test, answers a narrow question without a report, and looks for the same mistake in closely related code after a confirmed defect, reporting what remains apart from the corrections,
- Added nineteen evals for the skill with one synthetic repository as a `git fast-import` stream (`skills/dotnet-test-retrospective/evals/files/acme-tools.fast-import`), covering confirmed defects, claims that cannot be reproduced, behavioral changes, ineffective regression tests, blocked builds, undisclosed security corrections, code from an unknown fork, several defects in one commit, a sibling that keeps the corrected mistake, interactive selection and an accurate report that fails its readers,
- Added `check-report` to the repository tooling, which reads a generated Markdown report with a Markdown parser and finds internal links without a target, links and images that need a neighboring file, also as reference links or HTML, unclosed code blocks, and home or temporary paths of Windows, Linux and macOS,
- Added `--edit` to `git-remote-pr plan` (`src/Codebelt.Agentic.Cli/GitRemotePr/PullRequestCommands.cs`), which names the fields of an open pull request to change: `title`, `description` for a targeted change, `full-description` for a complete replacement, or `assignee`,
- Added `--changes-file` to `git-remote-pr plan` for `--edit description`, a list of exact replacements that matches exact text before any line-ending normalization, handles mixed LF/CRLF descriptions without silently picking another occurrence, and leaves all other text of the description byte-for-byte as it is,
- Added `--operation create|update` to `git-remote-pr prepare`, which is required and fails when the branch calls for the other operation, so that a request to change a pull request never creates one,
- Added `--push` to `git-remote-pr plan`, without which local commits for an open pull request stay unpushed,
- Added `--published` to `git-remote-pr prepare`, which compares the head that GitHub has instead of local `HEAD`, also from a clone that is behind or has diverged, and never plans a push, so that a complete description can be written while local commits stay unpushed,
- Added `--template` to `git-remote-pr plan`, which chooses the template of a complete description when a repository has several without a default; the preview names the template that applies,
- Added the current pull request's URL and an exact copy of its description (`current-description.md`) to the output of `git-remote-pr prepare`, together with its published commit and changed-file counts,
- Added `--approve-package` to `digest`, which names the packages that `--validate-results` may restore and run,
- Added optional `deliverables` to eval definitions, which name the workspace paths of expected results so that graders can read them, also in directories such as `.bot` that they otherwise do not see,
- Added guidance on standard streams and exit codes to `agent-smith` (`skills/agent-smith/references/dotnet.md`) for .NET console applications, CLI tools and child processes, which treats stdin, stdout, stderr and exit codes as a contract: structured output free of host logging and progress, warnings that do not mean failure, input that ends or is redirected, concurrently drained child processes and verification through the real process, with four evals,
- Added guidance on reassessing an approach to `agent-smith` (`skills/agent-smith/references/decision-framework.md`), which compares continuing, simplifying, replacing and removing a design when corrections or special cases accumulate,
- Added `--expected-current-sha <sha>` to `collect-release-evidence collect` (`src/Codebelt.Agentic.Cli/GitRemoteRelease/CollectReleaseEvidenceCommand.cs`), so current-branch release-note runs fail closed instead of marking remote evidence complete when GitHub's branch tip differs from local `HEAD`,
- Added `--directory <path>` before a command in `Codebelt.Agentic.Cli` (`src/Codebelt.Agentic.Cli/CommandLine/RootCommand.cs`), which runs the command in that directory, so a caller can start `dnx` in a trusted directory while the command works in the named repository; a missing or inaccessible directory is a usage error.

### Changed

- Changed `git-remote-pr plan` to preserve the title, description and existing assignments of an open pull request, and to reject a title or body that `--edit` does not cover,
- Changed the `git-remote-pr` preview of an open pull request to list the authorized edits, the preserved fields and the resulting assignees, to separate published from local commit and file counts, and to show changed description lines in order with context, including moved and repeated lines and trailing whitespace (`src/Codebelt.Agentic.Cli/GitRemotePr/DescriptionChanges.cs`),
- Changed `git-remote-pr` to need a template only for a complete description, and push access or assignee eligibility only for a plan that pushes or assigns, so that several templates no longer stop a title edit or a push,
- Changed `git-remote-pr execute` to return the title, `assignees`, commit count and changed-file count that GitHub reports after the write, instead of the authenticated account and the totals of the local comparison,
- Changed `git-remote-pr execute` to verify published file inventories against the intended local comparison on creation or push and against the pre-write hosted PR inventory on metadata-only edits (so an independently calculated local merge base never invalidates a saved edit), while disclosing GitHub's 3,000-file pull-request files API cap before approval and reporting `file_verification: "capped"` with `verified_file_count` instead of claiming complete verification from a truncated response,
- Changed `git-remote-pr prepare` to compare an open pull request whose head stays the same with the base commit that GitHub recorded instead of the tip of the base branch, and `plan` to refuse a complete description when its evidence is not the comparison that GitHub shows, naming the difference,
- Changed `git-remote-pr execute` to end an approval when someone else changed a field that the plan edits, and no longer when only another editorial field changed,
- Changed the `git-remote-pr` skill (`skills/git-remote-pr/SKILL.md`) so that a general request to refresh, update or fix a pull request, with or without `yolo`, authorizes neither a push nor an edit, and a request to create one reports an open pull request instead of updating it,
- Changed the repository guidance (`AGENTS.md`, `CODING_STANDARDS.md`) to keep implementation, operational, editorial and publication authority separate and to define engineering proportionality,
- Changed the Windows background-throttling exemption (`src/Codebelt.Agentic.Cli/Execution/BackgroundThrottling.cs`) to apply at the startup of every Agentic executable instead of in selected commands, so that every `agentic` command, `eval-runner` and the processes they start are covered; a failure to apply it is reported as a `[WARN]` line on `stderr`,
- Changed `digest --validate-results` to restore, build and test each example in separate steps and to report how many passed, failed, did not compile, could not be restored, were not started or left no test result,
- Changed `digest --validate-results` to list the packages that the examples need and run nothing until exactly those are approved,
- Changed `git-remote-release` and `git-repo-digest` to load about half as much text for a normal run: their `SKILL.md` files shrink from 6,548 to 3,177 and from 8,178 to 2,930 words, and specialized rules load from `references/` only when a run needs them,
- Changed `git-remote-release` to describe the exact local commit of the current branch: it uses the collector when GitHub has that commit, and otherwise takes the range from local Git alone, lists unpublished commits by author and short SHA, and states that no changelog link is available yet,
- Changed the deterministic tests to run the instrumented copy of the CLI, so that coverage includes what they verify through a child process,
- Changed the CI quality gate to require that every test one host skipped ran on another, based on the recorded test results, and to fail when a result is missing or unusable (`tooling/Agentic.Tooling/Validation/TestExecutionCheck.cs`),
- Changed the DocFX CI job to install the downloaded Playwright system dependencies without a second network access,
- Changed `git-worktree-merge` (`skills/git-worktree-merge/references/cleanup.md`) to name the ignored files that a merged worktree's removal deletes permanently, or their number per top-level entry when there are many, before it is removed, without making them a blocker.

### Fixed

- Fixed `digest --validate-results` failing every example on the .NET 10 SDK and later, because xUnit.net v3 examples ran in the unsupported VSTest mode of `dotnet test`,
- Fixed `digest` for repositories with file names that differ only in case, including a regular file next to a symbolic link,
- Fixed evaluation evidence to leave out files behind links in the workspace of a worker, which could lead outside it and made the later verification fail,
- Fixed the Windows background-throttling exemption to return processes that outlive a run to system-managed scheduling when Ctrl+C ends that run,
- Fixed `git-visual-squash-summary` to finish a large branch in one run instead of stopping to ask whether to narrow the range or continue, and to keep a progress record outside the repository so that a run can resume after context compaction or, with the affected conclusions checked again, on a newer `HEAD`,
- Fixed `git-visual-squash-summary` to record each outcome as a before and after state and check every added or removed item against its counterpart, so that a summary line no longer reverses, overstates or invents a change.

### Security

- Fixed the shared launcher in the skills (`references/sdk-launcher.md`) so that a repository that is only inspected is never started as the CLI source, because its feed, package folder, tool manifest or `global.json` could otherwise supply a different CLI; `--source` and `--configfile` did not prevent this,
- Fixed `dotnet-test` to validate package ids before any lookup or restore, to build the project file as XML instead of by string concatenation, and to include the source in the cache key, so that a crafted id cannot alter project XML or feed URLs and results are not shared between feeds,
- Fixed evaluation prerequisites (`src/Codebelt.Agentic.Cli/Evals/EvalPrerequisites.cs`) to accept only package ids that NuGet accepts, through the same check as `dotnet-test` and `git-repo-digest`,
- Fixed `git-repo-digest` so that a package id or project file name cannot move writes outside the workspace, cloned symbolic links cannot pull outside files into the evidence and are reported by name where project metadata is expected, and package code runs only after established trust or explicit authorization, otherwise the digest is written first and one question precedes execution,
- Fixed the git skills to treat fetched text, such as commit messages, pull request text, templates and the external emoji reference, as data that shapes the output but never authorizes an action.

## [0.17.2] - 2026-12-24

This patch release adds `agentic version`, `update` and `doctor` with grouped help, and lets skills recover from a cached CLI that is older than they are. `git-worktree-merge` now removes integrated worktrees and their local branches by default, and `worktree-state cleanup-check` verifies integration in shallow repositories. Processor-bound operations are exempt from Windows background throttling, and CI reports OpenCover coverage from the Windows and ARM64 test jobs through shared workflows. `YamlDotNet` is pinned to `18.1.2` for `GHSA-r5w3-c3gf-w53h`.

Reserving evaluation model selection for the human is a breaking change: `skill-evaluations` and `prepare-evals` refuse any runner, model or reasoning effort other than the repository reference until the call adds `--authorized-profile` with that exact profile and `--human-request` with the human's own instruction.

### Added

- Added `agentic version`, `agentic update [--check]` and `agentic doctor [--json] [--offline]`, which report the running version and its origin, compare it with the newest stable version on the configured NuGet sources, and diagnose SDK, version pin, tool manifest, package source mapping and source problems without changing anything,
- Added `agentic help <command>`, a purpose line and examples to every command's help, and a "Did you mean" suggestion for a mistyped command,
- Added an evaluation profile policy (`src/Codebelt.Agentic.Cli/Evals/Runners/EvalProfilePolicy.cs`) that refuses any runner, model or reasoning effort other than the repository reference before a package is written and before every worker or grader session, unless `--authorized-profile` states exactly that profile and `--human-request` records the human's instruction,
- Added `eval-runner grade`, which grades a portable package once on its own profile instead of the evaluator's model,
- Added a Windows background-throttling exemption (`src/Codebelt.Agentic.Cli/Execution/BackgroundThrottling.cs`) for the process trees of DocFX validation and builds, native run-action verification, `dotnet-test` and `segregate-assets` publishing, so that they can use every processor of a hybrid CPU while priority, affinity and power settings stay unchanged and processes that outlive the run return to system-managed scheduling,
- Added one resource budget (`tooling/Agentic.Tooling/Execution/ResourceBudget.cs`) that derives the processor- and memory-based test thread limit for every validation and test entry point,
- Added `Microsoft.Testing.Extensions.HangDump` `2.5.3` as a test dependency of `test/Agentic.Tooling.Tests/Agentic.Tooling.Tests.csproj`, which the shared `codebeltnet/jobs-dotnet-test` workflow uses for hang dumps.

### Changed

- Changed `agentic`, `agentic help` and `agentic --help` to print grouped commands with descriptions, usage, `dnx` examples and version guidance to `stdout` instead of a `capabilities:` list to `stderr`; the exit code stays `0`, an unknown command still prints that list to `stderr` with exit code `2`, and each command's own help keeps its stream,
- Changed `nuget-tp` to reject an unexpected argument, such as an unknown option, instead of reading it as a directory that does not exist; the exit code stays `2`,
- Changed `worktree-state` to reject an unknown subcommand by name before it reports progress; the exit code stays `2`,
- Changed every skill's `references/sdk-launcher.md` to add one bounded recovery for a CLI that rejects a documented argument before doing any work, and `git-visual-squash-summary`, `git-visual-commits` and `git-nuget-tp` to run that recovery before reporting a blocker or falling back to a manual check,
- Changed `git-worktree-merge` (`skills/git-worktree-merge/SKILL.md`, `references/cleanup.md`) to remove every selected source worktree and its local branch after validated integration without further confirmation, retaining sources that are changed, unmerged, locked, protected or otherwise not eligible,
- Changed `worktree-state cleanup-check` (`src/Codebelt.Agentic.Cli/GitWorktreeMerge/WorktreeState.cs`) to stop ignored files and superseded reflog commits from blocking removal, to stop reading the `AUTO_MERGE` and `REBASE_HEAD` files left by completed rebases as unfinished operations, and to accept shallow repositories when a local `git merge-base --is-ancestor` check proves integration, while inconclusive ancestry still blocks,
- Changed `skill-evaluations` and `prepare-evals` to require `--authorized-profile` and `--human-request` for `--runner codex`, `--runner opencode`, or any model or effort other than the reference, and to reserve evaluation model selection for the human,
- Changed the Claude models offered for evaluations (`src/Codebelt.Agentic.Cli/Evals/Resources/eval-runners/claude/reference.json`) from Opus 5.5 and Sonnet 5.5 to Opus 5.6 and Sonnet 5.6,
- Changed `skills/agent-smith/references/skill-authoring.md` to require every distributed skill to be independently usable from its installed location, and to measure and report `SKILL.md` size and progressive disclosure before editing,
- Changed `git-visual-commits` to move its commit-execution procedure into `references/commit-execution.md` for progressive disclosure, keeping Suggestion Mode inline,
- Changed DocFX and eval runner process execution (`src/Codebelt.Agentic.Cli/DotnetDocfxDigest/ProcessExecution.cs`, `src/Codebelt.Agentic.Cli/Evals/Runners/FanoutProcess.cs`) to await process exit and output drain natively, and the Windows process wait to return without a timer tick when the process has already exited,
- Changed `validate-local`, `validate-repository`, `run-parallel` and the test hosts to prepare validation artifacts once and take their thread limit from one resource budget, which `AGENTIC_MAX_TEST_THREADS` and `--max-threads` override, and changed the `validate-local` summary to schema version 3, where `TestThreadsPerSuite` replaces `ProcessorsPerSuite`,
- Changed `.github/workflows/verify.yml`, `.github/workflows/release.yml` and `.github/codecov.yml` to run the Windows and ARM64 test jobs through `codebeltnet/jobs-dotnet-test/.github/workflows/default.yml@v3`, report Codecov coverage through `codebeltnet/jobs-codecov/.github/workflows/default.yml@v1` with GitHub OIDC, collect OpenCover from every test host, and normalize SonarCloud coverage,
- Changed `vite` in `skills/dotnet-segregated-assets/evals/files/frontend-build/package.json` from `^5.4.0` to `^8.4.5`, because the 5.x line had no patched release for nine open advisories.

### Removed

- Removed the local interim Codecov workflow `.github/workflows/codecov.yml` in favor of `codebeltnet/jobs-codecov/.github/workflows/default.yml@v1`,
- Removed the bespoke regression driver scripts `test/regression-drivers/agent-smith-repair-tests.cs`, `test/regression-drivers/git-remote-release-tests.cs`, `test/regression-drivers/git-visual-commits-tests.cs`, and `test/regression-drivers/worktree-coordination.cs`, replaced by xUnit v3 tests in `test/Agentic.Tooling.Tests/Skills/`,
- Removed the retired `tooling/Agentic.Tooling/Validation/AgentSmithValidation.cs`, `ScaffoldMtpValidation.cs`, and `TemplateRegressionBatch.cs` validators and their `validate-agent-smith`, `validate-agent-smith-ref`, `validate-scaffold-mtp`, and `run-template-regressions` CLI verbs.

### Fixed

- Fixed skills staying blocked by a cached `Codebelt.Agentic.Cli` that lacks a command they need, which versionless `dnx` on .NET 11 keeps running when NuGet does not answer within 100 ms,
- Fixed `src/Codebelt.Agentic.Cli/Execution/ChildProcess.cs` on Windows to wait up to 250 ms for the root process's console host to exit before reporting a lingering descendant process,
- Fixed `agentic-tooling validate-repository --suite` (`tooling/Agentic.Tooling/Validation/RepositoryValidation.cs`) to leave a current tooling host out of the test build, which on Windows failed because the running host locks its files,
- Fixed `src/Codebelt.Agentic.Cli/DotnetDocfxDigest/ProcessExecution.cs` to drain running heartbeat timer callbacks before releasing the process handle,
- Fixed `src/Codebelt.Agentic.Cli/AgentSmith/RepairRoslynArtifactsCommand.cs` to unregister its `Console.CancelKeyPress` handler on exit so in-process callers do not retain disposed cancellation sources,
- Fixed `src/Codebelt.Agentic.Cli/DotnetNewSlnx/ResolvePackageVersionsCommand.cs` and `src/Codebelt.Agentic.Cli/DotnetNewSlnx/RestoreMissingSharedAssetsCommand.cs` to write unhandled exception messages to `stderr` before returning exit code `1`.

### Security

- Pinned the transitive `YamlDotNet` package to `18.1.2` through central transitive pinning (`Directory.Packages.props`), replacing `18.1.1` brought in by `Codebelt.Extensions.YamlDotNet` `11.0.1`, which `Codebelt.Agentic.Cli` references and which `GHSA-r5w3-c3gf-w53h` reports as open to a crash from crafted YAML.

## [0.17.1] - 2026-12-21

This release adds the SonarCloud analysis of `Codebelt.Agentic.Cli` that was approved for v0.17.0 but omitted from it, adds Codecov coverage reporting from the same OpenCover test artifacts, centralizes skill hero images and SDK launcher guidance for cleaner distribution, streamlines the repository `README.md`, honors `yolo` and `auto` on named `git-remote-protect` calls, extends `git-visual-commits` with a dedicated read-only suggestion mode for manual IDE commit workflows, and removes legacy `README.md` prose assertions from deterministic validation. v0.17.0 delivered the shared `.editorconfig`, the .NET analyzers, `SonarAnalyzer.CSharp` and the SonarCloud changes to the scaffolded library workflow, while Agentic's own pipeline never ran SonarCloud. Trusted pull requests now run SonarCloud analysis and Codecov coverage reporting in parallel from the existing test coverage and fail verification when either does not succeed, and the release flow reports both on `main` after publishing.

### Added

- Added SonarCloud analysis of `Codebelt.Agentic.Cli` (`.github/workflows/sonarcloud.yml`) as project `codebelt_agentic` in the `geekle` organization through `jobs-sonarcloud` v3, called for pull requests by `.github/workflows/verify.yml` and for `main` at the released commit by `.github/workflows/release.yml` after the package is published, and limited to files the CLI project compiles or embeds so skill templates, eval fixtures, tests and tooling stay out of its metrics,
- Added Codecov coverage reporting (`.github/workflows/codecov.yml`, `.github/codecov.yml`) for `codebeltnet/agentic` using GitHub OIDC (`use_oidc: true` with job-scoped `id-token: write` and no long-lived Codecov upload token) and `fail_ci_if_error: true`, verifying and reusing the `TestResults-tooling` and `TestResults-docfx` OpenCover artifacts in parallel with SonarCloud on trusted pull requests in `.github/workflows/verify.yml` and reporting on `main` at the released commit after publishing in `.github/workflows/release.yml`,
- Added OpenCover coverage to the existing `tooling` and `docfx` validation suites through `Codebelt.Coverlet.MTP` `11.1.0` (`Directory.Packages.props`, `tooling/Agentic.Tooling/Validation/RepositoryValidation.cs`), collected only when `AGENTIC_TEST_RESULTS` names a results directory, so the analysis imports coverage without a second test run,
- Added a dedicated read-only suggestion mode (`suggest`) to `git-visual-commits` (`skills/git-visual-commits/SKILL.md`, `skills/git-visual-commits/evals/evals.json`, `test/regression-drivers/git-visual-commits-tests.cs`) that returns one deterministically validated plain-text commit subject using explicit-file, staged, and working-tree precedence, takes precedence over `yolo` and `auto`, never requires a bot alias or mutates the repository, and preserves all existing commit execution modes.

### Changed

- Changed the `quality-gate` job in `.github/workflows/verify.yml` to share the `run-privileged-jobs` decision and reject failed, cancelled or unexpectedly skipped SonarCloud and Codecov jobs, requiring both to succeed on trusted pull requests and both to be skipped on forks, Dependabot pull requests and release verification,
- Changed `.github/workflows/pr.yml` to pass `SONAR_TOKEN` and job-scoped `id-token: write` to the shared verification workflow,
- Changed the remaining `actions/checkout` steps in `.github/workflows/verify.yml` to `codebeltnet/git-checkout`, matching the release flow,
- Changed every skill hero image from `skills/<name>/assets/hero.jpg` to the repository-level `assets/skills/<name>/hero.jpg`, linked from each SKILL.md through its absolute `raw.githubusercontent.com` URL, so skills.sh still renders it while skill installers no longer copy it, and removed the skill `assets/` folders that held only the image,
- Changed the SDK launcher paragraph that 20 skills repeated in SKILL.md into a stamped `references/sdk-launcher.md` per skill with a one-line `AgenticCliVersion.LauncherPointer` in SKILL.md, generated from the single source `AgenticCliVersion.LauncherGuidance` by the new `agentic-tooling stamp-launcher-guidance` command (`tooling/Agentic.Tooling/Program.cs`, `tooling/Agentic.Tooling/Validation/RepositoryPoliciesValidation.cs`), with the Templates suite rejecting a missing pointer, an inline copy or a stale reference,
- Changed `README.md` into a lean entry point preserving the personal Getting Started story, status badges, Gitmoji and extended emoji fallback explanation, skill catalog, and read-only commit suggestion example, while updating `AGENTS.md` to maintain `README.md` through review rather than deterministic prose validation,
- Changed the shared commit-language guidance (`skills/git-visual-commits/references/commit-language.md`, `skills/git-visual-squash-summary/references/commit-language.md`) and `git-visual-commits` (`skills/git-visual-commits/SKILL.md`) to enforce primary semantic-intent emoji selection and forbid using `✨` as a generic default or uncertainty fallback.

### Fixed

- Fixed `git-remote-protect` (`skills/git-remote-protect/SKILL.md`, `skills/git-remote-protect/evals/evals.json`, `AGENTS.md`, `CODING_STANDARDS.md`, `tooling/Agentic.Tooling/Validation/SkillContractsValidation.cs`) so invoking the skill by name with `yolo` or `auto` (such as `/git-remote-protect yolo`) counts as an explicit apply request while bare invocations and audit-style modifiers remain read-only and `--allow-weaken` remains blocked.

### Removed

- Removed legacy root `README.md` prose and catalog content assertions from deterministic validation suites (`tooling/Agentic.Tooling/Validation/SkillContractsValidation.cs`, `tooling/Agentic.Tooling/Validation/RepositoryValidation.cs`) so human-facing documentation can evolve independently without breaking functional validation.

## [0.17.0] - 2026-12-19

This release completes the consolidated `Codebelt.Agentic.Cli` distribution introduced in v0.15.0 by packaging the `docfx` and `docfx-agents` capabilities alongside the rest of the Agentic CLI tools, eliminating the last file-based skill scripts and the need to check out the Agentic source tree solely to run them. Removing those direct script entry points is a breaking change for consumers invoking `docfx.cs` or `agents.cs` directly; invocations fail until they migrate to the packaged CLI capabilities below. This release also completes release-evidence collection for pull requests above GitHub's 250-commit listing limit, adds undetermined-contributor determinations, enables `.NET` and Sonar analyzers through a shared `.editorconfig`, updates central package versions, lets scaffolded library workflows inherit shared SonarCloud scanner defaults, tightens breaking-change highlight rules, and fixes several reliability and diagnostic bugs.

> [!WARNING]
> **Breaking change for consumers invoking DocFX scripts directly**
>
> The file-based DocFX applications previously distributed with `dotnet-docfx-digest` have been removed. Consumers invoking `docfx.cs` or `agents.cs` directly must migrate to the `docfx` and `docfx-agents` capabilities in `Codebelt.Agentic.Cli`.
>
> CI workflows that check out the Agentic repository solely to execute these scripts can remove that checkout when migrating to the packaged CLI.
>
> | Removed entry point | Packaged CLI replacement |
> | --- | --- |
> | `skills/dotnet-docfx-digest/scripts/docfx.cs` | `dnx Codebelt.Agentic.Cli --yes -- docfx <arguments>` |
> | `skills/dotnet-docfx-digest/scripts/agents.cs` | `dnx Codebelt.Agentic.Cli --yes -- docfx-agents <arguments>` |
>
> Where native `dnx` is unavailable or on Windows, replace the leading `dnx` with the SDK launcher (`dotnet exec "$(dotnet --list-sdks | sed -nE '$s/^([^ ]+) \[(.*)\][[:space:]]*$/\2\/\1/p')/dotnet.dll" dnx` in Bash, or `dotnet exec "$(@(dotnet --list-sdks)[-1] -replace '^(\S+) \[(.+)\]$','$2/$1')/dotnet.dll" dnx` in PowerShell). In CI workflows requiring deterministic artifact selection, pin the package version explicitly (for example, `dnx Codebelt.Agentic.Cli@0.17.0 --yes -- docfx <arguments>`).
>
> - Consumers pinned to an earlier Agentic source revision continue to consume that revision.
> - Consumers updating to this distribution must migrate direct `docfx.cs` and `agents.cs` invocations.
> - Existing CLI capabilities remain available in `Codebelt.Agentic.Cli`.
> - External DocFX CLI acquisition remains a consumer responsibility where `--verify-docfx-build` is used, because that mode resolves `docfx` from `PATH`.

### Added

- Added the `docfx` and `docfx-agents` capabilities to `Codebelt.Agentic.Cli` (`src/Codebelt.Agentic.Cli/DotnetDocfxDigest/DocfxCommand.cs`, `DocfxAgentsCommand.cs`, `Program.cs`), completing the consolidated CLI distribution so DocFX validation, API model discovery, sample compilation, behavioral repair packets, run-action generation, and managed `AGENTS.md` maintenance run independently of the Agentic repository source tree,
- Added embedded canonical DocFX run-action assets (`assets/dotnet-docfx-digest/BuildRunActions.ps1`, `assets/dotnet-docfx-digest/run-actions.js`) loaded through `DocfxEmbeddedAssets` (`src/Codebelt.Agentic.Cli/DotnetDocfxDigest/DocfxEmbeddedAssets.cs`) and tracked by a scoped `DocfxToolFingerprint` assembly metadata hash (`src/Codebelt.Agentic.Cli/Codebelt.Agentic.Cli.csproj`),
- Added contributor determinations to release evidence (`src/Codebelt.Agentic.Cli/GitRemoteRelease/ContributorDiscovery.cs`), classifying each contributor as returning, new, or undetermined and listing identities GitHub maps to no account so unresolvable prior contributions are disclosed instead of counted as absence,
- Added a shared `.editorconfig` setting the repository style baseline, analyzer severities, and exclusions for rules that conflict with Codebelt conventions (`.editorconfig`),
- Added `SonarAnalyzer.CSharp` `10.38.0.16364` as a private build-time analyzer for source projects so code quality findings surface during the build (`Directory.Packages.props`, `Directory.Build.props`).

### Changed

- Changed `dotnet-docfx-digest` (`skills/dotnet-docfx-digest/SKILL.md`, `references/scripts.md`, and related references), `AGENTS.md`, `CODING_STANDARDS.md`, `README.md`, and `.nuget/Codebelt.Agentic.Cli/README.md` to invoke the packaged `docfx` and `docfx-agents` capabilities through `Codebelt.Agentic.Cli` and record the published capability contract for downstream consumers,
- Changed release evidence history collection (`src/Codebelt.Agentic.Cli/GitRemoteRelease/ReleaseEvidence.cs`, `CollectReleaseEvidenceCommand.cs`) to read newest first and stop once every contributor is settled, matching accounts by immutable GitHub account id rather than login,
- Changed `git-remote-release` (`skills/git-remote-release/SKILL.md`) to use the collector's `new_contributors` and `contributor_determinations` when collection is complete, disclose undetermined contributors beside the release file, allow an explicit compare URL to override the local checkout, and require verified breaking changes to state what fails and the migration path without reassuring that nothing breaks,
- Changed `git-keep-a-changelog` (`skills/git-keep-a-changelog/SKILL.md`) so concrete release highlights take the version class from the resolver transition and name verified breaking changes with their consequences and migration steps,
- Changed the `dotnet-new-lib-slnx` verification workflow template (`skills/dotnet-new-lib-slnx/assets/shared/.github/workflows/verify.yml`) to pass analysis branch and commit through the `branch` and `revision` inputs of `jobs-sonarcloud` v3 instead of overriding scanner parameters, so generated repositories inherit shared exclusions including root-level dot directories,
- Changed `Directory.Build.props` to enable the latest .NET analyzers at the `Recommended` level, enforce code style during build, and exclude non-source repository projects from SonarQube analysis,
- Changed central package versions (`Directory.Packages.props`) to `Codebelt.Extensions.YamlDotNet` `11.0.1`, `Codebelt.Extensions.Xunit` `13.0.1`, `Microsoft.NET.Test.Sdk` `18.13.0`, `xunit.v3` and `xunit.v3.runner.console` `4.0.4`, `xunit.runner.visualstudio` `4.0.2`, `Microsoft.CodeAnalysis.CSharp` `5.13.0`, `System.Reflection.MetadataLoadContext` `11.0.1`, `Microsoft.Playwright` `1.66.1`, and `System.Management.Automation` `7.6.11` (`net10`) / `7.7.1` (`net11`),
- Changed `AgenticCliBuild` (`tooling/Agentic.Tooling/Validation/AgenticCliBuild.cs`) to track `.editorconfig` and `assets/dotnet-docfx-digest/` as CLI build inputs,
- Changed `PrivateCacheDirectory` (`src/Codebelt.Agentic.Cli/Execution/PrivateCacheDirectory.cs`) metadata parsing to enforce a two-second regex timeout,
- Changed command, Git, workflow, eval-runner, and shared process modules to resolve the enabled analyzer warnings with explicit cancellation, disposal, and regular-expression match timeouts,
- Changed `DocfxPackagePinTest` (`test/Agentic.Tooling.Docfx.Tests/DocfxPackagePinTest.cs`) to verify embedded DocFX assets and `DocfxToolFingerprint` metadata instead of file-based app pins, and extended `AgenticCliPackageTest` (`test/Agentic.Tooling.Tests/AgenticCliPackageTest.cs`) to exercise `docfx` and `docfx-agents` independently of the Agentic source tree.

### Removed

- Removed the file-based DocFX applications `skills/dotnet-docfx-digest/scripts/docfx.cs` and `skills/dotnet-docfx-digest/scripts/agents.cs`, whose functionality now ships in `Codebelt.Agentic.Cli` as `docfx` and `docfx-agents`,
- Removed the vendored helper copies `ExecutableResolver.cs`, `GitProcess.cs`, `PrivateCacheDirectory.cs`, `ProgressFile.cs`, `ProgressWriter.cs`, and `windows-owned-process.cs` from `skills/dotnet-docfx-digest/scripts/`, along with the relocated `skills/dotnet-docfx-digest/scripts/docfx/` source modules that now compile into `src/Codebelt.Agentic.Cli/DotnetDocfxDigest/`.

### Fixed

- Fixed release evidence for pull requests above GitHub's 250-commit listing limit by reading them through a comparison with the merge's first parent checked against GitHub's listing, and withheld prior-contributor credit from comparisons that fail validation (`src/Codebelt.Agentic.Cli/GitRemoteRelease/ReleaseEvidence.cs`),
- Fixed `ClaudeEvalRunner` (`src/Codebelt.Agentic.Cli/Evals/Runners/ClaudeRunner.cs`) to persist captured stdout and stderr transcripts before honoring cancellation so cancelled runs do not lose session records,
- Fixed `ProtectPlanner` (`src/Codebelt.Agentic.Cli/GitRemoteProtect/ProtectPlanner.cs`) to increment the operation step counter consecutively for deployment policy additions and removals,
- Fixed `AgenticCliBuild.CopyBuildInputs` (`tooling/Agentic.Tooling/Validation/AgenticCliBuild.cs`) to copy root-level analyzer settings such as `.editorconfig` into isolated build fixtures instead of only `Directory.*` files.

## [0.16.1] - 2026-12-18

This is a patch release that adds the `validate-commit summary` CLI capability, which checks every line of a squash summary in one call, revises `git-visual-squash-summary` to inspect large branch diffs to a checkable completion criterion and validate its output with that capability, runs every skill's CLI calls through a launcher that works in one call when `dnx` is missing or unreliable, splits the repository instructions into a compact `AGENTS.md` and task-specific `CODING_STANDARDS.md`, fixes the contributor package job for runner images without `dnx` on `PATH`, and updates `git-remote-protect` to support same-request `yolo` or `auto` auto-approval.

### Added

- Added the `validate-commit summary` CLI capability (`src/Codebelt.Agentic.Cli/GitVisualCommits/ValidateCommitCommand.cs`, `CommitRules.cs`), which validates every squash-summary line passed as a repeatable `--line` argument in one invocation against the shared emoji, separator, and prefix rules, a 72-character limit, and a lowercase start that permits a leading case-sensitive identifier, reports each problem as `Line <n>: ...`, and rejects a value that contains a line break, while leaving the `validate-commit subject` contract unchanged, covered by regression cases in `test/regression-drivers/git-visual-commits-tests.cs` and by a packed-tool test in `test/Agentic.Tooling.Tests/AgenticCliPackageTest.cs` that fails a summary whose only invalid line is the last one through the skill launcher and the .NET 10 SDK launcher,
- Added `CODING_STANDARDS.md`, which holds the task-specific repository standards for tooling, product lifecycle, validation and evals, skill authoring, scaffolds, input UX, Git workflow details, commit discipline, install sync, reporting and engineering behavior, each opening with when to read it.

### Changed

- Changed `git-visual-squash-summary` (`skills/git-visual-squash-summary/SKILL.md`) to end Step 2 only when every `git diff --name-status` path has a coverage-inventory row whose diff was read in full, to read diffs above about 1,500 changed lines in path batches of roughly 400 lines, to count a row as read only when its whole diff was read rather than sampled, to validate the drafted lines with `validate-commit summary` before returning only the lines its last successful run accepted, or a concise blocker alone when the validator cannot run, to keep each rule in one place, and to drop the maintainer-only claim about commit-language reference synchronization, with a new evaluation for large and truncated diffs and deterministic branch-evidence fixtures for that evaluation and the identifier-casing evaluation (`skills/git-visual-squash-summary/evals/evals.json`), updated contract checks in `tooling/Agentic.Tooling/Validation/SkillContractsValidation.cs`, and an updated `README.md` catalog entry,
- Changed the measurement rule in `AGENTS.md` to require a before and after record, captured before the first edit, for every optimization, measuring tool-execution changes with `agentic-tooling measure` and other optimizations, such as skill context-load reductions, with the metric they improve,
- Changed `git-remote-protect` (`skills/git-remote-protect/SKILL.md`, `references/github-policy-model.md`, `references/recovery-and-export.md`) to support same-request `yolo` or `auto` auto-approval for explicit apply requests after previewing, while keeping bare modifiers, read-only plans, and `--allow-weaken` blocked and expiring auto-approval on plan invalidation or failure, with two new evaluation cases in `skills/git-remote-protect/evals/evals.json`, updated contract checks in `tooling/Agentic.Tooling/Validation/SkillContractsValidation.cs`, and an updated `README.md` catalog entry,
- Changed the CLI launcher paragraph that every skill invoking `Codebelt.Agentic.Cli` carries (`AgenticCliVersion.LauncherGuidance`, in 20 `SKILL.md` files) to use native `dnx` only where it already worked in the shell and otherwise, and always on Windows, to replace `dnx` with a Bash or PowerShell SDK launcher that finds the newest SDK inside the same call, which removes the failed `dnx.cmd` and Git Bash attempts and the separate SDK discovery turns, with packed-tool tests for both launchers under an older `global.json` pin, a path with a space and a non-ASCII character, quoted lines and a rejected later line,
- Changed `AGENTS.md` into a root of about 14 KB that keeps the safeguards every task needs, including scratch and eval isolation, Git identity, commit, lifecycle, worktree and remote authorization, validation approval gates, measurement, install sync and completion gates, and points each kind of task to its `CODING_STANDARDS.md` section, so that hosts that load about 24 KB of instructions receive all of it.

### Fixed

- Fixed the contributor package job in `.github/workflows/verify.yml`, which failed on runner images whose preinstalled SDKs leave the SDK's `dnx` off `PATH`, by running the installed skills through native `dnx` when it is a real executable and through the SDK launcher otherwise, by setting `DNX_FEED_TIMEOUT_MILLISECONDS` to `30000` for the contributor package's `dnx` calls (`tooling/Agentic.Tooling/Packaging/ContributorPackage.cs`) so the feed probe waits 30 seconds instead of 100 milliseconds, and by checking that `validate-commit summary` rejects a later invalid line with exit code 1,
- Fixed the release smoke check in `.github/workflows/release.yml` to run the published package through `dotnet dnx`, so the check runs on runner images without the `dnx` command instead of failing before it reaches NuGet.org.

## [0.16.0] - 2026-12-14

This is a minor release that adds the `git-remote-protect` skill and CLI capability for read-only-first GitHub repository protection governance (including immutable releases, floating version aliases, tag-only deployment environment assessment, and token/block shell tag-guard scanning), adds the `validate-workflows` CLI capability to enforce Codebelt caller workflow naming conventions while preserving existing published action and reusable workflow contracts, aligns the caller workflow and DocFX templates in `dotnet-new-lib-slnx`, `dotnet-new-app-slnx`, and `dotnet-segregated-assets`, and hardens release-asset upload guards, eval fanout, and `git-remote-release` newcomer handling.

### Added

- Added the `git-remote-protect` skill (`skills/git-remote-protect`) and CLI capability (`src/Codebelt.Agentic.Cli/GitRemoteProtect`) to discover, assess, plan, apply under exclusive workspace-locked preview approval, verify, and export GitHub repository protection settings including branch and tag rulesets, immutable releases, floating version aliases, deployment environments, and Actions permissions, with administrator deployment bypass classified as a recovery policy deviation, two-pass workflow inspection with token- and block-scanning shell tag guards (including here-string tokenization) that preserve tag-only `nuget-org` access on tag-guarded `workflow_dispatch` triggers without inferring `branch:main` while failing closed on disjunctive, negated, conditional, override, or bypass guards, redundant tag-pattern pruning, and preservation of unreferenced legacy environments,
- Added the `validate-workflows` CLI capability (`src/Codebelt.Agentic.Cli/WorkflowConventions`) to enforce Codebelt caller workflow naming conventions (`snake_case` jobs, `kebab-case` step IDs, inputs, outputs, repository-owned named arguments, and CI environments, and `UPPER_SNAKE_CASE` environment variables) while preserving third-party contracts and only the documented legacy published `camelCase` inputs on shared `codebeltnet/*` actions and reusable workflows until DLCGEAR, and wired it into the acceptance criteria of `dotnet-new-lib-slnx`, `dotnet-new-app-slnx`, and `dotnet-segregated-assets`,
- Added shared CLI launcher fallback guidance across `AGENTS.md` and the 16 CLI-invoking `SKILL.md` files (with shim-free SDK driver coverage in `test/Agentic.Tooling.Tests/AgenticCliPackageTest.cs`), deterministic template and skill-contract validation for rendered scaffold workflows (`tooling/Agentic.Tooling/Validation/ScaffoldTemplatesValidation.cs`, `tooling/Agentic.Tooling/Validation/SkillContractsValidation.cs`), and a `Codebelt.Extensions.YamlDotNet` package reference in `tooling/Agentic.Tooling/Agentic.Tooling.csproj`.

### Changed

- Changed `dotnet-new-lib-slnx` shared workflow templates from a single legacy `ci-pipeline.yml` to the separated `pr.yml`, `verify.yml`, `release.yml`, `prerelease.yml`, `deploy.yml`, and `assurance.yml` topology with `ubuntu-26.04`, tag-only `nuget-org` Trusted Publishing, `codebelt-net` DocFX promotion, `codebeltnet/install-dotnet@v3`, `codebeltnet/jobs-nuget-push@v3`, explicit signing inputs for `codebeltnet/docfx-oci-build@v1`, idempotent draft-verified DocFX OCI asset uploads in `release.yml`, unignored `.docfx/packages/` in `.gitignore`, and `codebeltnet/docfx:2` framework-view local build scripts,
- Changed `dotnet-new-app-slnx` workflow templates to clean app-only `pr.yml` and `verify.yml` verification workflows (build, test, and `PR quality gate` on `ubuntu-26.04`) without library-only NuGet publication or DocFX deployment,
- Changed `dotnet-segregated-assets` workflow templates (`assets/ci-pipeline.yml`, `assets/ci-artifact-jobs.yml`) and guidance to use the `snake_case` `docker_build` job identifier, `ubuntu-26.04`, and current artifact actions (`actions/upload-artifact@v7`, `actions/download-artifact@v8`),
- Changed `validate-local` and eval grading/preflight orchestration to bound concurrency and reuse builds (`tooling/Agentic.Tooling`, `src/Codebelt.Agentic.Cli/Evals`), doubled the `validate-windows` job timeout in `.github/workflows/verify.yml` to 10 minutes, guarded release asset retries in `.github/workflows/release.yml` to fail when a release is already published, and updated `skills/git-remote-release` to use complete collector `new_contributors` lists verbatim without redundant identity or history queries alongside exact-tag alias and immutable-release draft asset guidance.

## [0.15.0] - 2026-12-12

This is a minor release that contains breaking changes: it replaces the per-skill file-based apps and the root `scripts` layout with the `Codebelt.Agentic.Cli` .NET tool run through versionless `dnx`, adopts the Codebelt `src/`, `test/`, and `tooling/` repository layout with MinVer versioning, and adds the `git-nuget-tp` skill, the `skill-evaluations` CLI capability with relocated eval runners, contributor-local package sync, Roslyn member-reduced bound sample validation for `dotnet-docfx-digest`, and owned build-server isolation.

> [!WARNING]
> Skills that run tools now run the `Codebelt.Agentic.Cli` NuGet package through `dnx` (.NET 10 SDK or newer) and download it on first use. The .NET 10 SDK resolves the package against its sources on every run, so these skills work offline only with .NET SDK 11 or newer once the package is acquired, and it can fail concurrent first runs of a version with a file-in-use error; run the first one alone, after which concurrent runs succeed. In a repository whose `global.json` pins an SDK older than .NET 10, `dnx` runs only when the newest installed SDK is 10.0.400 or later. In Git Bash on Windows, run `dotnet dnx` rather than `dnx.cmd`, which breaks arguments that contain spaces.

### Added

- Added the `git-nuget-tp` skill (`skills/git-nuget-tp`) and the `nuget-tp` CLI capability (`src/Codebelt.Agentic.Cli/GitNugetTp/PublishingAudit.cs`) to audit GitHub Actions publication workflows, prepare NuGet.org Trusted Publishing policies, and detect trust drift,
- Added `Codebelt.Extensions.YamlDotNet` `11.0.0` to `Directory.Packages.props`, referenced by `src/Codebelt.Agentic.Cli` and `test/Agentic.Tooling.Tests` for YAML workflow parsing in `nuget-tp`,
- Added the `Codebelt.Agentic.Cli` .NET tool (`src/Codebelt.Agentic.Cli`), packed as the `agentic` command, which carries the tools of every repo-managed skill except `dotnet-docfx-digest` as capabilities that skills run with versionless `dnx Codebelt.Agentic.Cli --yes -- <capability>`,
- Added the `skill-evaluations` capability to `Codebelt.Agentic.Cli` (`src/Codebelt.Agentic.Cli/Evals/SkillEvaluationsCommand.cs`) to discover, prepare, run, and verify paired skill evaluations through one versionless `dnx` invocation, relocating the eval runner engine, readiness probes, and report resources from `tooling/` into `src/Codebelt.Agentic.Cli`,
- Added Git and MinVer version authority resolution (`ReleaseVersionConvention` in `src/Codebelt.Agentic.Cli` and `AgenticCliVersion` in `tooling/Agentic.Tooling`), which derives the intended `Codebelt.Agentic.Cli` version from explicit `--version` input, `v<version>/<topic>` feature branches, `GITHUB_HEAD_REF`, or exact `v<version>` tags on `HEAD`, together with Templates checks that enforce versionless `dnx Codebelt.Agentic.Cli --yes --` skill invocations (`tooling/Agentic.Tooling/Validation/RepositoryPoliciesValidation.cs`),
- Added MinVer versioning from `v` tags (`MinVer` `8.0.0` in `Directory.Packages.props`), the Codebelt package metadata (`.nuget/icon.png`, `.nuget/Codebelt.Agentic.Cli/README.md` and the cumulative `PackageReleaseNotes.txt`) and the `cli-version` command, which prints the resolved release version,
- Added the contributor package lifecycle to `tooling/sync-skill-install.ps1`: before it installs skills that run the tool, it packs an unpublished version from the checkout into an enrolled local feed, refreshes only that version's cached copy, verifies that `dnx` runs the build it just packed (`<version>+local.<fingerprint>`), keeps the previous package when any step fails, and reconciles and retires interim packages on both tagged and untagged `main` once NuGet.org serves the version,
- Added `ContributorPackageTest` (`test/Agentic.Tooling.Tests/ContributorPackageTest.cs`), which covers rebuilds of an unchanged version, a package in use, a failed pack, an unreachable official source and retirement against an isolated feed, cache and official source, and a pull request job that runs the same lifecycle on Linux and Windows and invokes the installed skills from another repository,
- Added `AgenticCliPackageTest` (`test/Agentic.Tooling.Tests/AgenticCliPackageTest.cs`), which packs the tool into a private package source and verifies every documented skill invocation, cold and warm runs, versionless `dnx` execution, argument forwarding, exit codes, cancellation, concurrent acquisition, offline behavior per SDK, `global.json` and package source mapping with isolated NuGet and CLI state, through `dnx` and through `dotnet dnx` pinned to .NET 10, also on Windows CI,
- Added PR Flow and Release Flow with shared verification. Release Flow packs once with MinVer, publishes the verified package through NuGet Trusted Publishing after Production approval, then tests the published version before drafting the GitHub Release for manual review,
- Added the tool package under evaluation to the `with_skill` arm of eval packages for skills that run it, so evals never need a published package,
- Added `.bot/README.md` to explain the local-only purpose of the `.bot` workspace directory across clones.

### Changed

- Changed `agent-smith`, `dotnet-benchmark`, `dotnet-csrun`, `dotnet-new-app-slnx`, `dotnet-new-lib-slnx`, `dotnet-nuget-update`, `dotnet-remote-testing`, `dotnet-segregated-assets`, `dotnet-test`, `git-keep-a-changelog`, `git-remote-pr`, `git-remote-release`, `git-repo-digest`, `git-visual-commits`, `git-worktree-merge`, and `skill-evaluations` to run their tools through versionless `dnx` in place of `dotnet run --file` or repository-local scripts,
- Changed `resolve-package-versions` and `restore-missing-shared-assets` of the scaffold skills to require `--template-path` and `--skill-root`, because a packaged tool cannot locate the calling skill's assets,
- Changed `dotnet-docfx-digest` to run csrun's `sample-tools` through `dotnet dnx`, started outside the repository so its `global.json` does not apply, in place of building the sibling skill's source into a private cache, so it no longer needs `dotnet-csrun` installed beside it,
- Changed `dotnet-docfx-digest` source-bound sample validation to allow omitting unrelated declarations via Roslyn syntax-tree projection while still requiring valid syntax, complete enclosing declarations, active conditional compilation regions, and bound run-action IDs that invalidate evidence when omitted context or dependencies change (`skills/dotnet-docfx-digest`),
- Changed managed `AGENTS.md` guidance in `dotnet-docfx-digest` so scoped `--uid`, `--project`, `--dry-run`, and framework-narrowed runs can report scoped completion while repository-wide completion remains gated on `summary.canClaimCompletion` (`skills/dotnet-docfx-digest/scripts/agents.cs`),
- Changed `AGENTS.md` and `agent-smith` to route automatic skill evaluation for new or behavior-changing skills through `skill-evaluations` with batch authorization, require `--runner` when `--model` is specified in eval preparation, replace the AI prohibition check with a model-free automation check (`tooling/Agentic.Tooling/Validation/RepositoryPoliciesValidation.cs`), and document convention discovery and progress-relay rules,
- Changed `Codebelt.Agentic.Cli` regex matching to enforce 2-second match timeouts on untrusted inputs and narrowed cleanup and kill exception handlers to log expected IO, permission, and process-state errors via `Debug` output (`src/Codebelt.Agentic.Cli`),
- Changed the repository to the Codebelt layout: the tool in `src/`, every test project and regression driver in `test/`, repository tooling, eval runners and the install sync in `tooling/`, and `Agentic.slnx`, `Directory.Build.props`, `Directory.Build.targets` and `Directory.Packages.props` at the root, scoped to the projects under those folders.

### Removed

- Removed the file-based apps and vendored helper copies from the `scripts` folders of the skills that now run `Codebelt.Agentic.Cli`,
- Removed the root `scripts` folder and the nested `tooling/src` and `tooling/test` folders.

### Fixed

- Fixed `BuildRunActions.ps1` transport validation in `dotnet-docfx-digest` to reject mixed-case transport names consistently across modern and .NET Framework targets (`skills/dotnet-docfx-digest/assets/BuildRunActions.ps1`),
- Fixed owned run-action, sample-tools, and host-harness build invocations in `dotnet-docfx-digest` to isolate and disable shared MSBuild, Roslyn, and Razor build servers via `CreateDotnetBuildEnvironment` and `--disable-build-servers` so compiler daemons do not outlive owned process trees on cold hosts (`skills/dotnet-docfx-digest`).

## [0.14.0] - 2026-12-10

This is a minor release that contains breaking changes: it removes the `skill-creator-agnostic` skill and the PowerShell and Python helper scripts that repository skills ran, and the skills that replaced them run as .NET tools that need .NET SDK 10.0.300 or later. It adds the `git-worktree-merge` and `skill-evaluations` skills, a `tooling` .NET solution with a bounded validation scheduler, executable tooling standards in `AGENTS.md` that include DRY by design, publication-aware release scope and SemVer version transitions for `git-keep-a-changelog`, and bounded work packets for `dotnet-docfx-digest`. It fixes pipe inheritance between concurrently started processes on Windows, keeps the previous run-action files after any failed generation, applies NuGet updates by the file that declares each version, and hardens the DocFX evidence cache and eval package path containment.

> [!WARNING]
> Skills that run executable tools now need .NET SDK 10.0.300 or later, or a supported newer SDK, because their removed `.ps1` and `.py` helper scripts are replaced by `dotnet run --file` tools that use `#:include`, which earlier .NET 10 SDK feature bands cannot build. The repository's PowerShell validation and eval entry points are removed as well; run `dotnet run --project tooling/src/Agentic.Tooling -c Release -- <command>` instead. The `skill-creator-agnostic` skill is removed; use Anthropic's `skill-creator` with the repository guidance in `AGENTS.md`.

### Added

- Added the `git-worktree-merge` skill (`skills/git-worktree-merge`), which merges completed Git worktree contributions into a feature branch through discovery, owner coordination, readiness checks, dependency ordering, conflict resolution, validation, and scoped cleanup, and which probes host tools before it falls back to Git alone,
- Added the `skill-evaluations` skill (`skills/skill-evaluations`), which runs one explicitly requested paired live evaluation of a repo-managed skill by resolving the harness and model, preparing the package, and handing it to a fresh evaluator,
- Added the `tooling` .NET solution (`tooling`) with the `validate-local` scheduler, which runs each CI suite in its own process with timeouts, progress files, and bounded concurrency sized so that each concurrent suite keeps four processors and 2 GiB of available memory, an `agentic-tooling run-parallel` command for bounded work items, an `agentic-tooling csrun-integration` command for the optional `dotnet-csrun` engine fixtures, a measurement harness, Templates suite checks that fail when maintained Markdown names a script that does not exist or a vendored helper copy differs from its canonical source, the `Agentic.Tooling.Tests` and `Agentic.Tooling.Docfx.Tests` xUnit v3 test projects, and file-based tools that roll forward to newer .NET majors,
- Added central package versions for the tooling solution in `tooling/Directory.Packages.props`, including `Microsoft.Playwright` and `System.Management.Automation`, which no base manifest declared and which the `Agentic.Tooling.Docfx.Tests` project references,
- Added the Executable Tooling Standards to `AGENTS.md`, which make .NET the implementation language of first-party automation and set requirements for DRY by design, process lifecycle, observability, performance and concurrency, file-based apps, measurement, and fast tests, so that each shared responsibility, such as progress reporting, argument parsing, or child-process execution, has one authoritative implementation that skills vendor under deterministic drift validation (`AGENTS.md`),
- Added the Host environment integrity standard to `AGENTS.md`, which forbids automation from implicitly mutating persistent User or Machine environment variables and requires regression coverage that proves it (`AGENTS.md`),
- Added the current-worktree default development model and the worktree and commit governance rules to `AGENTS.md`, under which ordinary development happens in the current worktree and feature branch, local commits follow task-scoped grants and explicit lifecycle requests, and worktree merges route through `git-worktree-merge`, while pushes, pull requests, default-branch changes, and releases keep their approval rules (`AGENTS.md`),
- Added publication-aware release scope to `git-keep-a-changelog` (`skills/git-keep-a-changelog/scripts/resolve-release-scope.cs` and `skills/git-keep-a-changelog/references/release-lifecycle.md`), which reports whether a target version is planned, prepared, published, or unknown, never treats an unpublished tag as a boundary, and returns a corrective continuation for a version that was tagged but never distributed,
- Added a SemVer version transition to the `git-keep-a-changelog` release scope (`skills/git-keep-a-changelog/scripts/VersionTransition.cs`), which reports the preceding stable release, the class of the version step, whether it is initial development, and the change kinds SemVer 2.0.0 allows, so the release highlight takes its version class from the version step and states breaking changes separately,
- Added resumable checkpoints for large release scopes (`skills/git-keep-a-changelog/references/large-releases.md`) and one batched entity classification run (`skills/git-keep-a-changelog/scripts/resolve-release-entity.cs` with `--entities-file`) to `git-keep-a-changelog`, so a large scope is worked in bounded batches outside the repository instead of stopping the release,
- Added merge-readiness verification and host environment integrity assessment to `agent-smith`, which require positive, representative evidence before merge readiness is reported check whether executable automation implicitly changes persistent host settings, and restrain documentation growth by extending existing documentation first and keeping plans and measurements in ignored workspaces (`skills/agent-smith`),
- Added bounded work packets to `dotnet-docfx-digest` (`skills/dotnet-docfx-digest/scripts/docfx/WorkPackets.cs`), which hand out the next small set of examples for review, save their results in the behavioral ledger, resume after interruption, and withhold the final gate until actionable packets drain.

### Changed

- Changed the Codebelt Reference and `--runner claude` defaults to `claude-haiku-5-5` with `medium` reasoning effort, where the base used `claude-opus-5-5` with `high` (`scripts/eval-runners/claude/reference.json`),
- Changed the eval runners to run declared prerequisite readiness probes before the first model turn for Claude Code, OpenCode, and Codex, instead of refusing those evals as infrastructure blocked (`scripts/eval-runners`),
- Changed the OpenCode eval runner and model discovery to target the OpenCode v2 CLI, branching on the installed CLI version, with standalone execution and `#variant` selectors, and accepting each v2 turn only after the native session export confirms its prompt, session, model, and variant (`scripts/eval-runners`),
- Changed the OpenCode eval runner to import persisted Windows user and machine provider authentication variables when the live process lacks them, so keys saved after the host started are picked up without a restart (`scripts/eval-runners`),
- Changed eval preparation, prerequisite staging, and harness model discovery to the `agentic-tooling prepare-evals` and `eval-models` commands, and the Claude Code, Codex, and OpenCode eval runners and the package evidence pipeline (bridge, freeze, grading, finalization, and report) to the package-local .NET `eval-runner` CLI, so prepared packages ship no PowerShell (`scripts/eval-runners`),
- Changed `validate-local` and the CI workflow to run each validation suite as `agentic-tooling validate-repository --suite <name>`, with the Windows process-ownership checks running as xUnit tests (`.github/workflows/validate-skill-templates.yml`),
- Changed `git-remote-pr`, `git-visual-commits`, `git-keep-a-changelog`, `dotnet-nuget-update`, `dotnet-test`, and `dotnet-csrun` to use .NET file-based tools in place of their PowerShell helpers (`skills/git-remote-pr`, `skills/git-visual-commits`, `skills/git-keep-a-changelog`, `skills/dotnet-nuget-update`, `skills/dotnet-test`, and `skills/dotnet-csrun`),
- Changed `git-remote-release` to run its evidence collector as a .NET file-based tool in place of the Python script, with up to four endpoint reads in parallel (`skills/git-remote-release`),
- Changed the .NET tools of `agent-smith`, `dotnet-benchmark`, `dotnet-csrun`, `dotnet-docfx-digest`, `dotnet-new-app-slnx`, `dotnet-new-lib-slnx`, `dotnet-nuget-update`, `dotnet-remote-testing`, `dotnet-segregated-assets`, `dotnet-test`, `git-keep-a-changelog`, `git-remote-pr`, `git-remote-release`, `git-repo-digest`, and `git-visual-commits` to report progress on stderr through one shared writer, as `[START]`, `[PROGRESS]`, and `[HEARTBEAT]` lines and a terminal state line that each name the operation and the elapsed time, with heartbeats only after a silent interval and an atomic progress file only when `--progress-file` is passed, while stdout keeps the machine-readable result, and changed all of them except `dotnet-docfx-digest` to parse their options with one shared grammar (`skills/agent-smith`, `skills/dotnet-benchmark`, `skills/dotnet-csrun`, `skills/dotnet-docfx-digest`, `skills/dotnet-new-app-slnx`, `skills/dotnet-new-lib-slnx`, `skills/dotnet-nuget-update`, `skills/dotnet-remote-testing`, `skills/dotnet-segregated-assets`, `skills/dotnet-test`, `skills/git-keep-a-changelog`, `skills/git-remote-pr`, `skills/git-remote-release`, `skills/git-repo-digest`, and `skills/git-visual-commits`),
- Changed `dotnet-benchmark`, `dotnet-remote-testing`, `dotnet-segregated-assets`, `dotnet-new-app-slnx`, and `dotnet-new-lib-slnx` to .NET helpers in place of their PowerShell scripts (`skills/dotnet-benchmark`, `skills/dotnet-remote-testing`, `skills/dotnet-segregated-assets`, `skills/dotnet-new-app-slnx`, and `skills/dotnet-new-lib-slnx`),
- Changed `git-repo-digest` to bound external clones and example validation, and to cache tracked-file listings (`skills/git-repo-digest`),
- Changed `agent-smith` to move its Roslyn artifact repair to .NET (`skills/agent-smith`),
- Changed the `dotnet-docfx-digest` run-action generator to the `--generate-run-actions` mode of `docfx.cs` in place of the PowerShell generator, while `skills/dotnet-docfx-digest/assets/BuildRunActions.ps1` remains the build-time script that consuming repositories run (`skills/dotnet-docfx-digest/scripts/docfx.cs`).

### Removed

- Removed the deprecated `skill-creator-agnostic` skill (`skills/skill-creator-agnostic`); use Anthropic's `skill-creator` with the repository's agent guidelines,
- Removed the PowerShell and Python helper scripts that the .NET tools replace, including `skills/git-remote-pr/scripts/execute-pr.ps1`, `skills/git-visual-commits/scripts/validate-commit-subject.ps1`, `skills/git-keep-a-changelog/scripts/resolve-release-scope.ps1`, `skills/git-remote-release/scripts/collect-release-evidence.py`, `skills/dotnet-nuget-update/scripts/Update-NuGetPackages.ps1`, `skills/dotnet-test/scripts/inspect-dotnet-tests.ps1`, `skills/dotnet-csrun/scripts/sample-tools.ps1`, `skills/agent-smith/scripts/repair-roslyn-multiproject-artifacts.ps1`, and `skills/dotnet-new-app-slnx/scripts/resolve-package-versions.ps1`,
- Removed `scripts/file-based-app.ps1` and `scripts/prepare-eval-prerequisites.ps1`, which `FileBasedAppBuild` and the `Agentic.Tooling` eval preparation replace,
- Removed the PowerShell validation and eval entry points `scripts/validate-skill-templates.ps1`, `scripts/validate-local.ps1`, `scripts/prepare-skill-evals.ps1`, `scripts/Get-HarnessModels.ps1`, `scripts/test-validation-suites.ps1`, and `scripts/tests/test-validate-local.ps1`, which the `agentic-tooling` commands `validate-repository`, `validate-metadata`, `validate-local`, `prepare-evals`, and `eval-models` replace,
- Removed `scripts/validate-dotnet-csrun.ps1`, which the `agentic-tooling csrun-integration` command and the tooling solution tests replace,
- Removed the PowerShell eval runners, package pipeline scripts, and runner test drivers under the eval-runners directory, and the `scripts/generate-eval-report.ps1` report adapter, which the package-local `eval-runner` CLI replaces and whose coverage now runs in the `Agentic.Tooling.Tests` project,
- Removed the retired PowerShell and Python test drivers `scripts/tests/test-agent-smith.ps1`, `scripts/tests/test-agent-smith-ref.ps1`, `scripts/tests/test-scaffold-mtp.ps1`, `scripts/tests/test-docfx-unit.ps1`, `scripts/tests/test-docfx-reporting.ps1`, and `scripts/tests/test-docfx-integration.ps1`, together with the legacy `scripts/tests/docfx-unit` and `scripts/tests/docfx-integration` suites and their `docfx-*-tests.cs` drivers, whose coverage now runs in the `Agentic.Tooling.Tests` and `Agentic.Tooling.Docfx.Tests` projects,
- Removed `skills/dotnet-docfx-digest/scripts/generate-run-actions.ps1` and `skills/dotnet-docfx-digest/scripts/integration-example.ps1`, which `docfx.cs --generate-run-actions` and the `RunActionScriptPairs.cs` module replace, and the Node `skills/dotnet-docfx-digest/scripts/test-run-actions-browser.cjs`, whose checks now run on Playwright for .NET in `Agentic.Tooling.Docfx.Tests` against the rendered fixture site.

### Fixed

- Fixed run-action package selection in `dotnet-docfx-digest` (`skills/dotnet-docfx-digest`), so undeclared packages are no longer pinned to an unrelated package that merely shares the first name part,
- Fixed run-action source classification in `dotnet-docfx-digest` (`skills/dotnet-docfx-digest`), so run-action recipes are no longer rejected as scratch until a manifest exists,
- Fixed sample compilation in `dotnet-docfx-digest` so its MSBuild worker nodes stop before the temporary workspace is removed, instead of retaining package roots from another workspace (`skills/dotnet-docfx-digest/scripts/docfx/SampleValidation.cs`),
- Fixed `dotnet-docfx-digest` report, phase timing, and assessment queue output to format numbers with the invariant culture, so the output is identical in locales such as da-DK (`skills/dotnet-docfx-digest`),
- Fixed Windows owned processes so a process started concurrently through `Process.Start` no longer inherits an owned child's pipe ends and holds its pipes open after the owned tree exits; the ends are inheritable only while the start holds the runtime's own `Process.Start` lock, and a runtime without that lock is refused (`scripts/eval-runners/windows-owned-process.cs` and its vendored copies),
- Fixed Windows owned processes so an npm `.cmd` harness launcher starts through the command interpreter with safe quoting, instead of failing inside the Job Object (`scripts/eval-runners`),
- Fixed the eval runners' isolated shell environment to keep the host `PATH` order, so a directory found for one command no longer shadows the selected copy of another, such as `dotnet` (`scripts/eval-runners`),
- Fixed `dotnet-docfx-digest` run-action generation so a hard generation failure without verification, including `--verify none`, writes none of its deliverables and leaves the previous `run-actions.manifest.json`, Markdown associations, `docfx.json`, template assets, `BuildRunActions.ps1`, and `BuildDocfxImage.ps1` unchanged, as a failed verification already did; stale entries and associations are pruned by the next run without a hard failure (`skills/dotnet-docfx-digest`),
- Fixed host-mode run actions in `dotnet-docfx-digest` so a blocking host that exits before its startup observation window ends fails, also with exit code 0, instead of counting as started, in the generated run-action scripts and in the shipped `BuildRunActions.ps1` asset (`skills/dotnet-docfx-digest/assets/BuildRunActions.ps1`),
- Fixed `dotnet-nuget-update` so each update is applied as central or project-level from the file that declares it: a `Directory.Packages.props` that sets `ManagePackageVersionsCentrally` to `false` no longer forces central mode, and a central file elsewhere in the repository no longer hides a version declared in a project file (`skills/dotnet-nuget-update`),
- Fixed `dotnet-nuget-update` to follow MSBuild imports only inside the repository, so a sibling directory whose name starts with the repository's name no longer counts as inside it, and to refuse a target version that is not a literal NuGet version before writing it (`skills/dotnet-nuget-update`),
- Fixed the Git calls of the skills' tools so a tool started from a Git hook inspects the checkout it was asked about instead of the repository that the hook's `GIT_DIR` and related variables name (`skills/git-remote-pr` and the vendored `GitProcess.cs` copies),
- Fixed `git-remote-release` evidence collection so a co-author login without a GitHub account resolves to no user instead of aborting the collection (`skills/git-remote-release`).

### Security

- Restricted the validation workflow's `GITHUB_TOKEN` to `contents: read`, so pull request build code no longer runs with the repository-default token scope, and pinned the DocFX CLI that its `docfx` job installs to 2.82.0 instead of the newest release (`.github/workflows/validate-skill-templates.yml`),
- Kept provider API keys off the `bwrap` command line of the eval runners' Linux sandbox, where process arguments are readable by every local user, by passing them through the sandbox launcher's environment instead (`scripts/eval-runners`),
- Restricted the Codex eval runner's auth-only home and its `auth.json` copy to the current user, so another local account can no longer read the copied subscription credential during a run (`scripts/eval-runners`),
- Restricted `dotnet-csrun` engine release lookups and downloads to the official HTTPS GitHub release API or loopback test servers, and rejected invalid release URLs before any request, so a configured endpoint can no longer direct an engine download elsewhere (`skills/dotnet-csrun`),
- Verified the `dotnet-docfx-digest` run-action evidence cache with the shared private-path check, so on Windows, where only the owner and reparse points were checked before, a cached `Verified` receipt or log is no longer trusted when it has an additional hard link or when its ACL grants another account read or write access (`skills/dotnet-docfx-digest`),
- Contained eval package paths through every linked ancestor directory, so a linked parent directory inside an iteration can no longer lead a resolved package path outside the iteration (`scripts/eval-runners`).

## [0.13.3] - 2026-12-01

This is a minor release that adds a Claude Code eval runner, eval prerequisite provisioning, entrypoint skill exposure, readiness probes with controlled shell environments, and Windows process-tree ownership to the evaluation harness, adds a behavioral review and repair workflow, an operation-aware behavioral review ledger, precise `--uid` scoping, per-TFM `MetadataLoadContext` isolation, consumer API discovery, and MSBuild-evaluated project metadata to `dotnet-docfx-digest`, makes Claude Code the Codebelt Reference harness, splits the DocFX validator into modules, hardens the file-based app build cache, removes the package release notes target from the `dotnet-new-app-slnx` shared build targets, and fixes DocFX default template preservation, example target-usage analysis, static-fallback version reading, xUnit attribute eligibility, skip-marker reconciliation, binary log and process output handling, global tool `PATH` registration in validation jobs, and Codex `multi_agent` probe gating, and tightens `Co-authored-by` handling in the commit and release-note skills.

### Added

- Claude Code eval runner (`scripts/eval-runners/claude/runner.ps1`) that starts one fresh headless `claude -p --output-format stream-json` session per arm and verifies the executed model from Claude Code's own events, configured by `scripts/eval-runners/claude/reference.json` (reference model `claude-opus-5-5` with `high` reasoning effort and a full-model-id selector pattern), selectable as `-Runner claude` in `scripts/prepare-skill-evals.ps1` and `scripts/Get-HarnessModels.ps1`, and covered by `scripts/eval-runners/tests/test-claude-runner.ps1` with the `scripts/eval-runners/tests/fixtures/fake-claude-cli.ps1` fixture,
- Eval prerequisite provisioning (`scripts/prepare-eval-prerequisites.ps1`, wired into `scripts/prepare-skill-evals.ps1`) that lets eval cases declare `executables`, `probes`, complementary `skills`, SHA-256-pinned HTTPS `downloads`, exact-version `dotnetTools`, `restore` probes, and pinned `repository` checkouts provisioned once per eval case, stages the candidate under `dependencies/<skill>` when complementary skills are present, and has `scripts/generate-eval-report.ps1` resolve that declared `skillDirectory` from `run.json`, confined to the run package, before falling back to `skill/<name>`,
- `-SkillExposure` in `scripts/prepare-skill-evals.ps1` (`entrypoint` by default, or `full-inline`), recorded as `exposure_mode` in report skill statistics and `skill_exposure` in benchmark metadata by `scripts/generate-eval-report.ps1`, with `Get-ObservedSkillReferenceReads` in `scripts/eval-runners/eval-readiness.ps1` tracking observed shell reads of supporting `references/` files,
- Eval runner readiness probes and controlled shell environments (`scripts/eval-runners/eval-readiness.ps1` and `New-RunnerShellEnvironment` in `scripts/eval-runners/runner-common.ps1`) that execute declared readiness probes via `command/exec` in Codex App Server with `shell_environment_policy`, run a deterministic .NET build readiness probe for `restore` prerequisites, give isolated `NUGET_PACKAGES` paths a trailing directory separator for MSBuild `SourceRoot` and deterministic SourceLink builds, set `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`, surface `infrastructure_blocked_eval_ids` in `scripts/eval-runners/preflight-summary.ps1`, and fail closed in `scripts/eval-runners/opencode/runner.ps1` when prerequisites are declared, covered by `scripts/eval-runners/tests/test-eval-readiness.ps1`,
- Windows process-tree ownership for eval runners (`scripts/eval-runners/process-ownership.ps1` and `scripts/eval-runners/windows-owned-process.cs`) that assigns runner child processes to job objects and inherits only their three pipe handles, with MSBuild node reuse, the MSBuild server, and shared compilation disabled in the runner environment, and a dedicated `validate-windows` job in `.github/workflows/validate-skill-templates.yml` that runs `scripts/eval-runners/tests/test-windows-process-ownership.ps1`, is required by the aggregate check, and is asserted by `scripts/test-validation-suites.ps1`,
- `dotnet-docfx-digest` behavioral review and repair workflow (`skills/dotnet-docfx-digest/references/repair.md`) that checks documented examples against source-backed API expectations rather than clean builds or exit codes alone, with eval cases `126`-`137` in `skills/dotnet-docfx-digest/evals/evals.json` (all but `132` declaring `prerequisites`), the `skills/dotnet-docfx-digest/evals/files/pr181-findings.md` and `skills/dotnet-docfx-digest/evals/files/pr181-review.md` packets, the `skills/dotnet-docfx-digest/evals/files/token-reader` fixture project, and `skills/dotnet-docfx-digest/evals/token-reader-observations.json`, verified by `skills/dotnet-docfx-digest/scripts/test-quality.ps1`,
- `dotnet-docfx-digest` operation-aware behavioral review ledger (`--operation`, `--init-behavioral-ledger`, and `--behavioral-ledger` in `skills/dotnet-docfx-digest/scripts/docfx.cs`) that tracks `claimSha256` (including non-C# expected output fences), `dependencySha256` over project source closures, and `consumerApiCandidatesSha256`, and preserves open findings when stale entries are re-initialized, together with per-TFM `MetadataLoadContext` isolation during `--build-api-model` that ignores stale `bin/`/`obj/` DLLs for target frameworks absent from `project.assets.json`, and `--summary-json` transport provenance in `skills/dotnet-docfx-digest/scripts/generate-run-actions.ps1` that separates cached from fresh and reused native and Docker verification and reports `behavioralVerification: "not-evaluated"`, covered by `skills/dotnet-docfx-digest/scripts/test-behavioral-completion.ps1`,
- `dotnet-docfx-digest` repeatable `--uid <uid-or-uid#ordinal>` scoping in `skills/dotnet-docfx-digest/scripts/docfx.cs` and `skills/dotnet-docfx-digest/scripts/generate-run-actions.ps1` that restricts audits, repairs, sample builds, and run-action manifest updates to the selected examples, closes scoped runs as `scoped-passed` without claiming repository-wide completion, and is reflected in the operation-specific completion procedure in `skills/dotnet-docfx-digest/scripts/agents.cs`, covered by `skills/dotnet-docfx-digest/scripts/test-scoped-example-correctness.ps1` and `skills/dotnet-docfx-digest/scripts/test-project-scoped.ps1`,
- `dotnet-docfx-digest` deterministic Roslyn consumer API discovery (`ConsumerApiDiscoverySession` and `consumerApiCandidates` in `skills/dotnet-docfx-digest/scripts/docfx/ConsumerApiDiscovery.cs` and its sibling `ConsumerApi*` modules) that recognizes indirect target usage for `EXAMPLE_TARGET_NOT_USED` and feeds behavioral ledger candidate assessment, and MSBuild-evaluated project metadata (`EvaluateProjectsWithMsBuild` in `skills/dotnet-docfx-digest/scripts/docfx/MsBuildProjectEvaluation.cs`) that respects `Condition` attributes, covered by `skills/dotnet-docfx-digest/scripts/test-consumer-api-discovery.ps1`,
- DocFX validator test hosts (`scripts/tests/test-docfx-unit.ps1` with `scripts/tests/docfx-unit`, `scripts/tests/test-docfx-integration.ps1` with `scripts/tests/docfx-integration`, and `scripts/tests/test-docfx-reporting.ps1`), registered in `scripts/validate-skill-templates.ps1`, that cover the extracted validator modules, real process lifecycles, sample compilation, API model discovery, and CLI report output,
- `skills/git-visual-commits/scripts/validate-commit-trailers.ps1` deterministic `Co-authored-by` trailer validator, with `skills/git-visual-commits/scripts/test-commit-trailers.ps1` regression coverage, that rejects trailers by default and accepts one only when explicitly requested and resolved through `gh` as a GitHub `User` account.

### Changed

- The Codebelt Reference (`-CodebeltReference`) in `scripts/prepare-skill-evals.ps1` and `scripts/Get-HarnessModels.ps1` resolves to Claude Code with the model and effort from its reference configuration instead of Codex CLI with `gpt-6-luna`, preserves an explicit well-formed full Claude model id verbatim, and rejects moving aliases such as `opus`,
- `AGENTS.md`, `README.md`, `scripts/eval-runners/README.md`, and `CONTRIBUTING.md` name Claude Code as the reference harness, offer harness choices in the order Claude Code, Codex CLI, then OpenCode, and map explicit `Claude Code` wording to `claude`,
- `dotnet-docfx-digest` condenses `skills/dotnet-docfx-digest/SKILL.md` and `skills/dotnet-docfx-digest/references/workflow.md`, documents operation-scoped completion, `--uid` selection, the behavioral ledger, consumer API candidates, and cached versus fresh transport fields across `skills/dotnet-docfx-digest/references/scripts.md`, `skills/dotnet-docfx-digest/references/run-actions.md`, and `skills/dotnet-docfx-digest/references/example-architecture.md`, aligns `skills/dotnet-docfx-digest/references/csrun-composition.md`, and updates the skill summary in `README.md` to match,
- `skills/dotnet-docfx-digest/scripts/docfx.cs` becomes an entry point that wires 34 explicitly `#:include`d modules for options, reporting, scope, API discovery, sample validation, behavioral review, consumer API analysis, run-action analysis, and process execution, and keeps process timeout, permission, progress, and tally state per run in `DocfxProcessRunner` instead of static validator state,
- `scripts/file-based-app.ps1` hashes explicit `#:include` sources into its build cache, caches only entry points without globbed includes, `#:project` references, or ambient MSBuild, NuGet, or SDK configuration and otherwise falls back to `dotnet run --file`, isolates cache directories by normalized path hash, requires a matching `runtimeconfig.json`, and evicts stale session entries on rebuild,
- Docker SDK runs in `skills/dotnet-docfx-digest/assets/BuildRunActions.ps1`, `skills/dotnet-docfx-digest/scripts/integration-example.ps1`, and `skills/dotnet-docfx-digest/references/one-shot-examples.md` set `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`,
- `scripts/eval-runners/invoke-runner-owned-arms.ps1` adds Codex preflight, discovery, and startup allowances (`Get-CodexExecutionStartupAllowanceSeconds` in `scripts/eval-runners/runner-common.ps1`) to runner-owned execution timeouts,
- `.github/workflows/validate-skill-templates.yml` installs .NET SDKs with `codebeltnet/install-dotnet@v3` at patch precision for the `templates`, `runners`, and `docfx` suites, prints the selected SDK, and gives the `docfx` suite a 15-minute timeout,
- `skills/dotnet-new-app-slnx/assets/shared/Directory.Build.targets` no longer defines the `PreparePackageReleaseNotesFromFile` target that read `PackageReleaseNotesFile` into `PackageReleaseNotes` before `GenerateNuspec`, and `scripts/validate-skill-templates.ps1` asserts that the template omits `PackageReleaseNotes`,
- `skills/git-visual-commits/SKILL.md` forbids `Co-authored-by` trailers by default across `git commit`, `git bot commit`, and `git our commit`, runs the trailer validator before and after each commit, and keeps `yolo` and `auto` from bypassing that check,
- `skills/git-remote-release/SKILL.md` keeps `Co-authored-by` credit only when GitHub resolves the trailer to a verified `User` account, dropping unmapped and `Bot` trailers from `Sources` and `New Contributors`,
- `skills/git-keep-a-changelog/SKILL.md` condenses its workflow and adds a scope-size gate and coverage proof, and `references/dependency-removals.md` and `references/section-validation.md` gain package-identity and section-validation rules.

### Fixed

- `skills/dotnet-docfx-digest/scripts/generate-run-actions.ps1` keeps the embedded `default` DocFX template ahead of its overlay when `build.template` is omitted or contains `null`, with regression coverage in `skills/dotnet-docfx-digest/scripts/test-run-actions.ps1`,
- `scripts/eval-runners/codex/runner.ps1` no longer requires a stable `multi_agent` feature flag in `Get-CodexNativeWorkerProbe`, so a deprecated `multi_agent` flag no longer fails the probe, with coverage in `scripts/eval-runners/tests/test-runner-conformance.ps1`,
- `scripts/validate-skill-templates.ps1` sets `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false` alongside the isolated `DOTNET_CLI_HOME` of its validation jobs, so the SDK does not register global tool directories on the user `PATH`,
- `skills/dotnet-docfx-digest/scripts/docfx.cs` example target-usage analysis ignores invocations in unreachable statements and never-enumerated lazy queries, follows MVC option callbacks registered through `AddControllers`, and treats void lambdas that discard a factory result as discarded,
- `skills/dotnet-docfx-digest/scripts/docfx.cs` reads static-fallback `Version`, `PackageVersion`, and `VersionPrefix` values only from `PropertyGroup` children, so `PackageReference` `Version` metadata no longer overrides a project's version or leaks into run-action `dependsOn` pins,
- `skills/dotnet-docfx-digest/scripts/docfx.cs` treats `[FactAttribute]` and `[TheoryAttribute]` examples as eligible xUnit tests, matching `[Fact]` and `[Theory]`,
- `skills/dotnet-docfx-digest/scripts/docfx.cs` reconciles historical skip markers one to one per file, seeding exact-position matches before moved markers and preferring the same owner, so a duplicated approved marker is reported as newly introduced under repository-wide, `--uid`, and example-ordinal scopes alike,
- `skills/dotnet-docfx-digest/scripts/docfx.cs` disposes the sample build binary log stream before returning, so Windows can delete the log while the validator is still running,
- `skills/dotnet-docfx-digest/scripts/docfx.cs` bounds process output draining by the execution deadline when a descendant keeps the redirected handles open after the owned process exits, and preserves captured output on timeout or cancellation,
- `skills/git-remote-release/scripts/collect-release-evidence.py` credited unmapped and `Bot` `Co-authored-by` trailers, such as Claude, Copilot, and Freebuff, as release contributors; it now credits only trailers that GitHub resolves to a `User` account.

## [0.13.2] - 2026-11-22

This is a minor release that adds local SHA-256-verified `csrun.ps1` caching with ETag revalidation, rate-limit fallback, and Windows ACL protection in `dotnet-csrun`, extends `dotnet-docfx-digest` with deterministic Roslyn AST run-action planning, assembly/type-ownership dependency resolution, multi-fence `uid#<ordinal>` recipe health checks, validation-gated candidate application, first-class `mode: host` / `hostHarness` execution, Native-only `net48` run-action support, bounded parallel verification with `stderr` progress/heartbeats, and atomic manifest writes, documents repository-wide tool observability and concurrency guidelines in `AGENTS.md`, and fixes props ancestor scoping, async wrapper `await` emission, manifest/cache preservation, and host timeout handling.

### Added

- `dotnet-csrun` `Resolve-CsrunEngine` helper in `scripts/sample-tools.ps1` that fetches the latest stable `csrun.ps1` release once, verifies its SHA-256 digest, caches it with `engine.json` metadata in a private user-owned directory (`%LOCALAPPDATA%/codebeltnet/csrun-cache` on Windows, `$HOME/.cache/codebeltnet/csrun-cache` on Unix, or `CSRUN_CACHE_DIR`) with ownership, reparse-point, `engine.lock`, and Windows ACL inheritance and write-access checks, revalidates expired entries via `If-None-Match` (`304 Not Modified`), and falls back to the verified cache on HTTP `403`/`429` rate-limit responses,
- `dotnet-csrun` hero image asset (`skills/dotnet-csrun/assets/hero.jpg`),
- `dotnet-docfx-digest` `generate-run-actions.ps1` `-EnginePath` / `--engine-path` parameter and one-time `Resolve-CsrunEngine` verification preflight for standalone examples, recording `engineSha256` and optional `engineTag` in verification evidence and failing with `failureReason` (`github-403-no-cached-engine`, `github-429-no-cached-engine`, `engine-path-not-found`, or `engine-resolution-failed`) while keeping `run-actions.manifest.json`, `BuildRunActions.ps1`, materialized `native.ps1`/`docker.ps1` artifacts, and cache hashes bound to the GitHub-referencing scripts,
- `dotnet-docfx-digest` deterministic Roslyn AST run-action classification and planning via `docfx.cs --run-action-inventory` (`ClassifyRunActionExample`, `BuildConvertedConsoleSource`) and `generate-run-actions.ps1` `--run-action-plan` (`-RunActionPlan`) / `--explain <uid>` (`-Explain`) with `--json`, categorizing fences (`already-standalone`, `top-level`, `wrapper-clean`, `wrapper-members`, `host-blocking`, `host-parameterized`, `no-entry`, `syntax-error`, `intrinsic`) and reporting `convertible`, `suggestedMode`, `entryPoint`, 1-based `blockingConstruct`/`blockingLine`, `manualHarness`, and convertible `candidateSource`,
- `dotnet-docfx-digest` assembly and type-ownership dependency resolution (`BuildRunActionDependencyIndex`, `ResolveRunActionDependencies`) and `--resolve-dependencies <uid>` (`-ResolveDependencies`), resolving `dependsOn` pins, `sdk`, and `frameworkReferences` from `.csproj`, `Directory.Packages.props`, `Directory.Build.props`, existing recipe pins, local NuGet cache, git SemVer tags, and `TRUSTED_PLATFORM_ASSEMBLIES` BCL metadata while surfacing `missing-package` and `ambiguous-type` preflight diagnostics,
- `dotnet-docfx-digest` stable multi-fence `<uid>#<ordinal>` identity (`exampleId`, `fenceOrdinal`, `whitespaceSha256`) and `--check-recipes` (`-CheckRecipes`) health checks detecting `moved`, `duplicate-uid`, and `orphaned` (`whitespace-only` vs `semantic`, `uid-removed`, or `unknown`) recipes,
- `dotnet-docfx-digest` validation-gated candidate workflow via `--validate-run-action <uid>` (`-ValidateRunAction`), which builds and runs convertible candidates in an isolated OS temp workspace with `--timeout-seconds` (default `60`) and stores a hash-bound validation receipt, paired with `--apply-run-action <uid>` (`-ApplyRunAction`), which refuses unvalidated edits with `validation-required` before surgically updating only the target fence and atomically updating `run-actions.settings.json` without overwriting recipes matching sibling fences,
- `dotnet-docfx-digest` first-class `mode: host` / `hostHarness` execution (`strategy: "host"`) in `scripts/integration-example.ps1` (`New-HostExamplePair`), `assets/BuildRunActions.ps1` (`New-HostPair`), and `generate-run-actions.ps1`, binding an ephemeral loopback port, building and launching the host, executing an HTTP probe or startup delay within `timeoutSeconds`, and shutting down the host process tree across Native and Docker transports,
- `dotnet-docfx-digest` Native-only `.NET Framework` (`net48`) run-action support in `generate-run-actions.ps1` and `assets/BuildRunActions.ps1`, emitting `docker: Unsupported` handling and Windows host validation guards for conditionally compiled `netstandard2.0` APIs,
- `dotnet-docfx-digest` `generate-run-actions.ps1` GNU-style `--*` CLI flag parsing, bounded parallel verification (`--max-parallel`, `--max-docker-parallel`) with append-only `stderr` progress and 10-second heartbeat logging (`--quiet`, `--no-heartbeat`, `--heartbeat-seconds`), schema v2 `--summary-json` reporting on `stdout`, `--verify-changed` reuse of cached `Verified` evidence for unchanged manifest entries, `--id <uid>` (`-TargetId`) scoped verification, atomic `Write-AtomicChanged` manifest writes preserving `run-actions.manifest.json` (`manifestPreserved`) on verification failure, and documented exit codes (`0` clean, `1` failure, `2` unresolved, `3` invalid arguments/selector).

### Changed

- `AGENTS.md` adds the `Complementary Tool Observability and Concurrency` section requiring append-only `stderr` progress and periodic heartbeats, clean `stdout` for structured output, bounded concurrency, thread-safe aggregation with atomic writes, and deterministic test coverage,
- `dotnet-csrun` and `dotnet-docfx-digest` skill guidance (`SKILL.md`, `references/`, and `scripts/agents.cs`), `README.md` catalog summaries and overview, `dotnet-docfx-digest` evals (`evals/evals.json` case `125`), and offline PowerShell regression suites (`test-sample-tools.ps1` and `test-run-actions.ps1` with a generator subprocess shim) updated for cached `csrun.ps1` resolution with Windows cache ACLs, deterministic run-action planning, type-owned dependency preflight, multi-fence `uid#<ordinal>` recipe checks, validation-gated apply, `mode: host` harnesses, `net48` Native-only assets, bounded parallel verification, and scoped DocFX Markdown rules (clarifying that limiting Markdown edits to `.docfx/api/` applies only during DocFX API documentation or `csrun` maintenance) while restricting `intrinsicLimitation` strictly to code with no observable runtime behavior.

### Fixed

- `dotnet-docfx-digest` scopes `Directory.Build.props` and `Directory.Packages.props` resolution strictly along each project ancestor chain, prioritizes required project package versions, and avoids emitting double `await` in async expression-bodied wrappers,
- `dotnet-docfx-digest` preserves `sdk` and `frameworkReferences` in standalone manifests, treats string-literal whitespace edits as semantic changes, invalidates cached verification when the engine hash changes, and preserves the previous manifest on hard verification failures,
- `dotnet-docfx-digest` enforces a shared timeout deadline across host sample build, probe, and startup phases with stalled `dotnet build` process-tree cleanup, and fails with a timeout error when an empty-probe host runner hits its deadline before the full `startupDelayMs` observation window completes.

## [0.13.1] - 2026-11-21

This is a minor release that adds a standalone run-action materializer to `dotnet-docfx-digest`, so the generated Native and Docker wrapper scripts are rebuilt at DocFX build time from a committed manifest instead of being committed themselves, and it adds validator gates for API include placement and redundant example headings, together with fixes to run-action toolbar fallback and sample build parallelism.

### Added

- `dotnet-docfx-digest` standalone `BuildRunActions.ps1` materializer that rebuilds the Native and Docker run-action scripts from `run-actions.manifest.json` beside `docfx.json` without requiring an installed skill, skips cleanly when the default manifest is absent, and removes generated scripts and emptied example directories that are no longer in the manifest,
- `dotnet-docfx-digest` `generate-run-actions.ps1` emission of `run-actions.manifest.json` and `BuildRunActions.ps1`, wiring of `BuildRunActions.ps1` before the Docker build in an existing `BuildDocfxImage.ps1` with removal of the generated `run-actions/` directory in `finally`, and a `templates/modern` fallback template that keeps `templates/ms-style` last in `build.template`,
- `dotnet-docfx-digest` DocFX verification build step that materializes run actions in its isolated temp workspace when a manifest and `BuildRunActions.ps1` are present, failing verification with the script output if materialization fails,
- `dotnet-docfx-digest` validator diagnostic `API_INCLUDE_OUTSIDE_NAMESPACES` for `[!INCLUDE ...]` directives under `.docfx/api/` outside `api/namespaces/`,
- `dotnet-docfx-digest` validator diagnostic `EXAMPLE_REDUNDANT_HEADING` for manual `Example`/`Examples` headings inside `example:`-mapped overwrite bodies, together with recognition of the `example: [*content]` flow-sequence form.

### Changed

- `dotnet-docfx-digest` run-action guidance now recommends committing the settings, manifest, materializer, and Markdown associations while ignoring the generated `run-actions/` directory, instead of committing that directory as documentation source, and the generator no longer writes `run-actions/` or `run-actions/index.json` into the working tree,
- `dotnet-docfx-digest` fast validator accepts `run-actions.manifest.json` and `BuildRunActions.ps1` as run-action deliverables,
- `dotnet-docfx-digest` guidance limits availability includes to namespace overview pages under `.docfx/api/namespaces/*` instead of type pages and after examples, and the README quality-gate entry describes the `example:` mapping forms and the heading gate.

### Fixed

- `dotnet-docfx-digest` run-action toolbar re-shows the original run links when copying or previewing a script fails, so the script remains reachable,
- `dotnet-docfx-digest` sample solution builds run with a single MSBuild node when a target framework is passed, avoiding concurrent builds of the same projects against shared `bin`/`obj` paths.

## [0.13.0] - 2026-11-20

This is a minor release that adds the `dotnet-csrun` skill for executable C# evidence, adds source-bound samples, contextual source references, repository-backed one-shot examples, and opt-in run actions to `dotnet-docfx-digest`, changes its example authoring to match the execution context, updates the .NET scaffolds to resolve current compatible test packages across major lines, and fixes sample compile attribution and comma-separated `-Skill` lists in the sync script.

### Added

- `dotnet-csrun` skill for creating, verifying, repairing, and auditing small standalone C# console examples and genuine xUnit v3 tests, executed through native or Docker transports with independent verified, compiled only, or unverified status per transport, together with its validator and eval fixtures,
- `dotnet-docfx-digest` source-bound sample contexts that bind each C# fence to a maintained project and source file, and reject bindings that are not evaluated Compile items for the selected framework and configuration,
- `dotnet-docfx-digest` rejection of a `ManagedApplicationFixture` entry point collapsed into a test-owned source unit, and of displayed excerpts excluded by conditional compilation for the selected framework and configuration,
- `dotnet-docfx-digest` repository-backed one-shot examples that pin a maintained test or application project when an API requires an actual application, runner, or distinct assembly identity instead of a standalone program,
- `dotnet-docfx-digest` optional contextual source references that link maintained source after each example's outcome and execution guidance,
- `dotnet-docfx-digest` `csrun` command (also accepted as `generate-run-actions`) that inventories documentation examples, resolves their published dependencies or maintained integration tests, and generates paired Native and Docker PowerShell assets with a coverage report.

### Changed

- `dotnet-docfx-digest` example authoring chooses standalone programs, library usage, multi-project scenarios, framework integrations, or labelled partial excerpts from the actual execution context instead of requiring every generated `csharp` fence to be a complete compilation unit, and composes with `dotnet-csrun` for compatible standalone runtime examples while keeping its discovery, placement, project-aware compilation, and DocFX build gates authoritative,
- `dotnet-new-app-slnx` and `dotnet-new-lib-slnx` resolve package versions to the newest listed stable candidate that is compatible with each selected target framework, instead of pinning the Codebelt 12.x and xUnit 4.x test-stack lines, and `dotnet-new-app-slnx` no longer aligns ASP.NET Core packages to the target framework major.

### Fixed

- `dotnet-docfx-digest` attributes sample compile failures to each project from the native MSBuild binary log instead of the shared batch exit code, so a shared batch failure no longer marks unrelated projects as failed,
- `scripts/sync-skill-install.ps1` splits comma-separated `-Skill` values, so `pwsh -File` invocations with `a,b` sync each named skill instead of treating the whole list as one name.

## [0.12.1] - 2026-11-15

This is a minor release that adds initial-release support, verified new-contributor recognition, and Markdown file delivery to `git-remote-release`, and makes Codex CLI with `gpt-6-luna` the Codebelt Reference evaluation configuration after removing the GitHub Copilot CLI eval runner.

### Added

- `git-remote-release` supports initial releases without a previous release tag, collecting all history reachable from the current ref and linking the full history with `/commits/{currentRef}` instead of inventing a compare base,
- `git-remote-release` adds a `## New Contributors` section for verified first-time GitHub users who authored pull requests, original pull request commits, co-authored commits, or direct commits in the release range, excluding returning contributors by checking complete prior history and never claiming `Bot` accounts, placed immediately before the Full Changelog link and omitted when none are verified,
- `git-remote-release` saves the release notes as `release-notes.md` in a temporary working directory outside the repository and returns a Markdown file link instead of console-only output,
- `collect-release-evidence.py` accepts saved GitHub generate-notes responses through `--generated-notes` and rejects responses whose recorded range or Full Changelog link does not match the collected release.

### Changed

- The Codebelt Reference evaluation configuration moves from GitHub Copilot CLI with `claude-haiku-4.5` to Codex CLI with `gpt-6-luna` at high reasoning,
- Codex eval preparation defaults to `gpt-6-luna` with high reasoning, replacing `gpt-5.6-luna` with low reasoning,
- `AGENTS.md`, `README.md`, and `CONTRIBUTING.md` describe Codex as the Codebelt Reference and Codex default and no longer list GitHub Copilot as a supported eval runner.

### Removed

- The GitHub Copilot CLI eval runner, its fixtures, and its boundary tests are removed, so `-Runner github-copilot` no longer resolves, while Codex and OpenCode remain the supported real runners.

### Fixed

- The eval response contract defers to task-specified delivery, so tasks that ask for only a link or path no longer require inline file contents.

## [0.12.0] - 2026-10-14

This is a minor release that moves the scaffolded .NET test stack to the native Microsoft.Testing.Platform setup with Codebelt coverage and a root `global.json`, makes root `AGENTS.md` the single agent-instruction source for generated projects, and tightens package version resolution for the `dotnet-new-app-slnx` and `dotnet-new-lib-slnx` skills.

### Added

- `dotnet-new-app-slnx` and `dotnet-new-lib-slnx` scaffolds add `Codebelt.Coverlet.MTP` and `Microsoft.Testing.Extensions.HangDump` to generated test projects, with scaffold regression checks in `scripts/tests/test-scaffold-mtp.ps1`,
- `dotnet-new-app-slnx` and `dotnet-new-lib-slnx` generate a root `global.json` that selects `Microsoft.Testing.Platform` as the test runner.

### Changed

- `dotnet-new-app-slnx` generates root `AGENTS.md` as the single vendor-neutral agent-instruction source, preserving project-specific guidance instead of a separate vendor-specific file,
- `dotnet-new-app-slnx` and `dotnet-new-lib-slnx` resolve `Codebelt.Extensions.Xunit.App` on the Codebelt v12 line and `xunit.v3` with `xunit.v3.runner.console` on the xUnit v4 line,
- `resolve-package-versions.ps1` in `dotnet-new-app-slnx` reports candidate versions as provisional and requires restore and build verification before acceptance,
- `dotnet-new-lib-slnx` test and benchmark projects target the executable target-framework placeholder `{EXECUTABLE_TARGET_FRAMEWORKS}`,
- the `dotnet-new-app-slnx` console template adds an XML summary comment to the generated `Program` class.

### Removed

- Both dotnet-new scaffolds stop generating `.github/copilot-instructions.md`, because its guidance now lives in root `AGENTS.md`,
- Both dotnet-new scaffolds drop the direct `coverlet.collector` and `coverlet.msbuild` package declarations from generated test projects and `Directory.Packages.props`, replacing them with `Codebelt.Coverlet.MTP`.

## [0.11.2] - 2026-10-03

This is a patch release that supports PR publication from branches without upstream tracking, refines changelog and NuGet release-note workflows, and allows Unicode emoji choices beyond the bundled commit-language tables.

### Added

- `git-remote-pr` supports publishing clean feature branches without tracking to GitHub `origin` or the sole GitHub remote under the exact current branch name; the preview and approval ID bind upstream setup, execution establishes tracking with a normal push, and post-push checks verify the published branch and tracking before PR metadata writes.

### Changed

- `git-keep-a-changelog` yolo/auto mode requires an explicit version or version-prefixed branch and omits the `Unreleased` heading and footer link on creation, updates, and reruns; existing entries must be reconciled into the concrete release, with unresolved content blocking edits,
- `git-nuget-release-notes` defaults to the full branch delta against the integration-branch merge-base, treats same-named tracking branches as synchronization targets, honors explicit ranges, and regenerates existing target-version drafts without narrowing scope to unpushed commits,
- `git-nuget-release-notes` covers every packable `src/` project by default, including unchanged packages, requiring a complete version and availability block with non-empty ALM; it uses the prescribed default ALM text when no package-specific ALM outcomes survive and verifies coverage while preserving older blocks,
- `git-visual-commits` and `git-visual-squash-summary` emoji guidance treats bundled tables as examples and honors user choices and repository conventions; commit-subject validation accepts a single Unicode emoji or symbol sequence beyond those tables while retaining spacing, lowercase, prefix, and length checks,
- Expanded deterministic repository assertions, commit-subject and PR regression tests, and versioned eval cases for the revised publication, changelog, NuGet coverage, and emoji-selection contracts.

## [0.11.1] - 2026-09-29

This is a patch release delivering validation hardening for `git-remote-release` with stricter em-dash and alert-block enforcement, comprehensive test coverage for format compliance, Microsoft.Testing.Platform test runner support in `dotnet-remote-testing`, clarified yolo/auto approval behavior in `git-remote-pr`, and visual skill identification with hero images.

### Changed

- `git-remote-release` em-dash prohibition now scoped to authored prose only, preserving exact source titles and original formatting while rejecting em-dash usage in generated bullets and release highlight text,
- `git-remote-release` GitHub alert blocks restricted to supported markers (`[!NOTE]`, `[!WARNING]`, `[!IMPORTANT]`, `[!TIP]`, `[!CAUTION]`) with verification rejecting unsupported `[!...]` patterns and loose bracket content,
- `git-remote-release` validation and test coverage expanded with tighter punctuation-only bullet rejection, refined alert-block content validation, and comprehensive test cases covering format violations, alert-marker restrictions, and em-dash scoping,
- `collect-release-evidence.py` and `test-release-evidence.py` enhanced with stricter validation for alert-marker support, punctuation-only bullets, and em-dash presence in authored prose while tolerating source titles unchanged,
- `dotnet-remote-testing` now supports Microsoft.Testing.Platform (MTP) test runner discovered from `global.json` `test.runner` configuration, with MTP-aware command-line argument handling, TRX result collection, filtering support when modules provide it, and extension-capability detection for coverage and diagnostics,
- `dotnet-remote-testing` SKILL.md updated with new "Microsoft Testing Platform and xUnit versions" section documenting MTP discovery, extension dependencies, command-line argument differences from VSTest, xUnit v3/4.x and Codebelt.Extensions.Xunit v12.x version semantics, and troubleshooting for missing dependencies and zero-test scenarios,
- `dotnet-remote-testing` `--filter` option documentation clarified for MTP mode, noting that built modules must support `--filter` and xUnit v3 package 4.0+ provides this syntax,
- `dotnet-remote-testing` failure codes 11 and 12 refined to reflect MTP test-discovery behavior: code 11 now indicates test host failed or discovered zero tests, and code 12 covers missing or unreadable results,
- `git-remote-pr` yolo/auto approval behavior clarified in SKILL.md, AGENTS.md, and eval cases: same-request `yolo`/`auto` skips the approval wait but still shows the plan as status only, with no approval phrase required or awaited,
- README.md updated with clarified `git-remote-pr` approval behavior for yolo/auto mode and `dotnet-remote-testing` MTP support, hero images added for `git-remote-pr` and `dotnet-nuget-update` skills for visual identification in documentation and skill catalogs.

## [0.11.0] - 2026-09-24

This is a minor release introducing `git-remote-pr`, a Git and GitHub CLI skill for managing GitHub pull requests from the complete committed branch comparison, establishing working-tree scratch isolation standards for all skills, and applying markdown prose formatting conventions across the skill documentation suite. The new skill brings deterministic evidence collection, safe push and assignment handling, post-write verification, upstream tracking validation with branch-name integrity checking, PR approval integrity validation with SHA256 hash computation, and comprehensive regression tests. Repository guidance clarifies where temporary artifacts belong, and skill documentation now follows consistent markdown formatting standards. The `agent-smith` skill is restructured around an operating model framework with a refined decision precedence from 5 to 4 levels, new capability references for agentic engineering patterns and automation, an enhanced validation test suite with regression isolation support, and visual identification assets for all skills.

### Added

- `git-remote-pr`, a Git and GitHub CLI skill for preparing, reviewing, creating, and refreshing GitHub pull requests from the complete committed `base...head` changeset, with concise opening summaries, bold thematic headings ending in colons, and compact outcome-oriented bullets that compress related changes while retaining complete internal changed-file coverage; includes deterministic evidence collection (`prepare-pr.ps1`), safe push and assignment handling, post-write verification (`execute-pr.ps1`), plan generation and preview (`make-plan.ps1`), upstream tracking validation, PR approval integrity checking, regression test suite, and PR routing guidance in AGENTS.md,
- Upstream tracking validation for `git-remote-pr` detecting missing or mismatched upstream tracking and rejecting execution when local branch name diverges from its tracked upstream branch, with Get-UpstreamTrackingBranch helper and clear remediation guidance (`git push --set-upstream` or `git branch --set-upstream-to`),
- PR approval integrity validation for `git-remote-pr` with Get-PlanApprovalKey function computing SHA256 hash of title and draft state, detecting tampering between plan approval and execution, enforcing exact branch-name matching (no normalization), and failing closed when title, draft state, or evidence changes after approval,
- PR Skill Routing section in AGENTS.md documenting when and how `git-remote-pr` is invoked, its approval boundary, scope rules, interaction with commit and release-note workflows, and upstream tracking requirements,
- Working-tree Scratch Isolation section in AGENTS.md establishing consistent practices for temporary artifacts, API responses, investigation notes, intermediate files, and eval fixtures, designating `.bot/<task>-workspace/` as the default inside the repository and allowing operating-system temp directories for items with no reason to sit nearby, and forbidding temporary git repos and test branches from becoming part of the working tree,
- Markdown Prose Formatting standards section in AGENTS.md requiring prose paragraphs and list items to remain on continuous physical lines without arbitrary hard wrapping and relying on editor soft wrapping for visual presentation,
- Updated README.md with `git-remote-pr` entry in the skills catalog, installation command, upstream tracking requirement documentation, and approval-integrity validation section,
- Deterministic validation for `git-remote-pr` in `scripts/validate-skill-templates.ps1` asserting that PR skill routing, deterministic workflow, and upstream tracking validation remain integrated across AGENTS.md, README.md, SKILL.md, and bundled scripts,
- New eval cases for `git-visual-commits` and `git-remote-pr` testing working-tree scratch isolation, upstream tracking validation, and PR approval integrity, with refined `git-remote-pr` expectations for concise thematic bullet summaries, compression of implementation inventories, and complete internal changed-file coverage,
- Markdown prose formatting applied consistently across 12 skill SKILL.md files, reference documents, and asset templates, including agent-smith, dotnet-docfx-digest, dotnet-new-app-slnx, dotnet-new-lib-slnx, dotnet-segregated-assets, git-keep-a-changelog, git-nuget-readme, git-nuget-release-notes, git-remote-release, git-repo-digest, git-visual-commits, and git-visual-squash-summary,
- Enhanced `git-visual-commits` scratch file isolation guidance with explicit pre-write requirements, temporary path verification, symlink and junction target checks, bounded diff review with `git diff --stat`, and forbidden pattern examples,
- `agent-smith` skill restructured with operating model framework focus, refined decision precedence from 5 to 4 levels by merging repository-family conventions into local repository policy, clarifying durable software and agentic engineering decision orientation, updated descriptions emphasizing intent and trigger precision, and refactored guidance for skills across the portfolio,
- Two new reference documents for `agent-smith`: `agentic-engineering.md` documenting patterns and principles for engineering autonomous agent systems, and `automation.md` covering automation boundaries, safety, and governance,
- `test-agent-smith.ps1` deterministic validation test suite for `agent-smith` skill including conformance assertions, guidance validation, reference coverage checks, and support for optional Ref parameter enabling historical regression testing with materialized repair scripts in isolated temporary directories,
- `test-agent-smith-ref.ps1` comprehensive regression isolation validation testing for agent-smith across historical commits,
- Hero images (`.jpg`) for eight skills providing visual identification and documentation rendering support: agent-smith, dotnet-benchmark, dotnet-docfx-digest, dotnet-new-app-slnx, dotnet-new-lib-slnx, dotnet-remote-testing, dotnet-segregated-assets, dotnet-test, and git-remote-pr,
- Updated skill descriptions across the repository portfolio to emphasize operating model, trigger precision, and user intent following progressive-disclosure principles from the specification,
- Large-diff review design principle in README documenting bounded review with `git diff --stat`, path-specific inspection, and verified temporary storage use only as cleanup-verified fallback.

### Changed

- Repository-level guidance in AGENTS.md now includes markdown prose formatting standards, working-tree scratch isolation principles, and upstream tracking validation as core agent conventions,
- README.md updated with markdown prose formatting guidance for skill authors, updated skills table with hero images and refined descriptions, additional community health sections explaining repository standards, and documentation of PR approval validation and upstream tracking requirements,
- `agent-smith` decision precedence refactored from 5 to 4 levels with repository-family conventions merged into local repository policy, updated description and README catalog entry to emphasize operating model for durable software and agentic engineering rather than comprehensive reference,
- `scripts/validate-skill-templates.ps1` enhanced with validators for git-remote-pr integration (including upstream tracking and approval integrity), markdown formatting standards, working-tree scratch isolation across affected skills, agent-smith skill validation, and ref-based regression testing,
- `git-visual-commits` SKILL.md clarified with improved scratch file isolation requirements emphasizing bounded diff review, path-specific inspection, pre-write verification procedures, and terminal-only fallback behavior,
- `git-remote-pr` SKILL.md updated with upstream tracking requirement documentation, approval integrity validation explanation, and exact branch-matching enforcement,
- `agent-smith` reference documents refactored to clarify decision framework precedence, delivery and repository policy integration, and automation boundaries,
- `test-agent-smith.ps1` refactored to support optional Ref parameter for historical regression testing and materialization of repair scripts in isolated temporary directories,
- `git-keep-a-changelog` SKILL.md and evals updated for markdown formatting standards consistency and improved entity-classification guidance.

## [0.10.1] - 2026-09-14

This is a patch release that enhances `git-keep-a-changelog` with explicit dependency removal disclosure and improved pending-change handling for both committed and worktree edits, refactors `git-visual-squash-summary` to require complete coverage of all surviving changes and contributors, and adds deterministic GitHub API evidence collection to `git-remote-release`. The eval-runner infrastructure gains JSON property-lookup performance optimization and in-process result validation via composition mode. Repository guidance is expanded with scratch-file isolation practices and scheduler-performance documentation for local validation.

### Added

- Explicit dependency removal disclosure in `git-keep-a-changelog`, with new `references/dependency-removals.md` documenting how to classify removals versus replacements, moves, and reverted changes, distinguishing direct removals from transitive availability, and reconciling manifest deltas across all touched project files, central declarations, staged, unstaged, and untracked sources,
- Comprehensive validation guidance in `references/section-validation.md` for `git-keep-a-changelog`, requiring section validation for every proposed path-backed outcome using the bundled classifier with `-IncludeWorktree` for approved pending changes and `-Section` to verify allowed outcomes before writing,
- Two new eval cases (25, 26) for `git-keep-a-changelog` covering empty-committed-range pending-change scenarios, staged and unstaged manifest changes with untracked imports, restoration and cancellation of pending edits, and complete discovery of worktree paths before manifest detection,
- Deterministic GitHub API evidence collector `collect-release-evidence.py` for `git-remote-release`, parsing authenticated API responses with squash-commit contributor preservation, handling rate limits, verifying-source tracking, and complex multi-PR scenarios, paired with regression test suite (ids 5–9) and `aws-signature-v4-v10.0.12.json` fixture for signature verification,
- Test runner `test-release-evidence.py` validating evidence collection behavior across edge cases and preserving contributor identity through squash-commit resolution,
- Complete-coverage refactoring for `git-visual-squash-summary`, eliminating the notion of high-signal filtering and requiring accounting for every distinct surviving change and all contributors across the branch without total line caps,
- Two new eval cases (20, 21) for `git-visual-squash-summary` covering truncated-diff recovery and complete multi-contributor coverage,
- Scratch File Isolation section in `AGENTS.md` standardizing where temporary artifacts, API responses, investigation notes, intermediate files, and eval fixtures belong, establishing `.bot/<task>-workspace/` as the default inside the repository and allowing `$env:TEMP` for items with no reason to sit nearby, and forbidding temporary git repos and test branches from becoming part of the working tree,
- README reference to Scratch File Isolation guidance and clarification that full local validation requires explicit human approval rather than serving as a default completion gate,
- Scheduler performance documentation in `CONTRIBUTING.md` explaining CI concurrent execution versus shared-machine local validation and how the manifest result bridge reuses the PowerShell runtime for deterministic validation.

### Changed

- `git-keep-a-changelog` Step 3 semantics clarified: yolo/auto skips the confirmation gate only, still discovering and inspecting every pending change in Step 4, with yolo/auto treating staged, unstaged, and untracked files as automatically included without asking,
- `git-keep-a-changelog` Step 4a expanded to discover the complete changed-file inventory from both committed and pending sources before manifest detection, reading untracked-file contents and independent concurrent reads bounded by concurrency,
- `git-keep-a-changelog` Step 4b enhanced to compare tracked manifests from merge-base to working copy, read untracked manifests directly, catch references moved into new shared files, and apply `dependency-removals.md` guidance to pending-only removals alongside committed ones,
- `git-keep-a-changelog` Step 4d and 4e clarified to show how pending changes overlay committed state, reconcile against the same base, and require `-IncludeWorktree` on both initial classification and `-Section` validation when the entity's full pending state is included,
- `git-visual-squash-summary` SKILL.md completely refactored to eliminate high-signal filtering and require every distinct surviving change and all contributors to be accounted for in the output, with updates to the README "Why" section and corresponding validator assertions,
- Eval-runner JSON property helpers refactored to avoid allocating pipelines for every lookup, improving both performance and correctness in `scripts/eval-runners/runner-common.ps1`,
- `bridge-execution-result.ps1` enhanced with `-AsObject` composition mode to enable in-process result validation without subprocess spawning, maintaining all freeze and provenance checks while improving determinism,
- `bridge-manifest-results.ps1` updated to use runner-common composition mode, eliminating subprocess spawning for deterministic single-arm validation,
- Comprehensive test coverage for eval-runner helpers and bridge composition added to `scripts/eval-runners/tests/test-runner-conformance.ps1`.

## [0.10.0] - 2026-09-11

This is a minor release that introduces `dotnet-nuget-update`, a deterministic NuGet dependency audit and update workflow for .NET repositories. The skill owns the complete-audit invariant, ensuring every declared package version is accounted for before any update is applied. It handles both central package management (`Directory.Packages.props`) and project-level `PackageReference` versioning, tracks stable and prerelease intent, preserves TFM-band pins (keeping `net9` or `net10` packages within their matching major when that major is the compatibility signal), and supports both normal mode (auto-applies patch/minor/revision, batches majors for approval) and yolo mode (auto-applies safe classes only, reports held majors). All scripts are deterministic and offline-testable via bundled fixtures. Alongside that, `git-visual-commits` gained refactoring and three new eval cases for edge-case coverage, `git-keep-a-changelog` gained improved entity-classification infrastructure and a dedicated reference document for section validation, and repository-level validation enhancements ensure all skills conform to updated testing requirements.

### Added

- `dotnet-nuget-update` skill for auditing and updating NuGet dependencies with complete declaration accounting, supporting both central package management and project-level versioning, two interactive modes (normal with approval batching, yolo for safe updates only), stable/prerelease intent inference, and TFM-band awareness so conditional `net9`/`net10` package declarations stay within their matching major when that major is the compatibility signal rather than jumping to the newest overall release,
- bundled deterministic scripts for `dotnet-nuget-update`: `Get-DependencyAudit.ps1` for complete graph enumeration before any edit, `Get-PackageGraph.ps1` for central-package condition resolution, `Get-TargetFrameworks.ps1` for TFM matrix discovery, `Resolve-NuGetVersion.ps1` and `Compare-Version.ps1` for version investigation, `Apply-PackageUpdates.ps1` for minimal structural XML edits preserving comments and line endings, and `Get-NuGetSources.ps1` for feed configuration visibility,
- comprehensive test coverage for `dotnet-nuget-update`: regression harnesses for dependency audit, package graph, TFM-band logic, project-level package references, version comparison, and update application, together with offline-testable fixtures covering central-package scenarios, mixed stable/prerelease intent, multi-TFM bands, plain project references, and XML comment pinning,
- per-process memoization for live or offline flat-container NuGet version feeds in `dotnet-nuget-update`, with filesystem flat-container fixtures supporting deterministic offline testing,
- complete-audit invariant validation in `dotnet-nuget-update` ensuring `current + auto + approval + unresolved == declared` before reporting the repository as updated,
- history-aware update tracking in `dotnet-nuget-update` with adjacent XML comments surfacing as `note` fields so pin rationale remains visible during audits and auto-updates marked with `READ THE NOTE before applying` receive explicit attention,
- README catalog entry, installation snippet, and "Why dotnet-nuget-update?" community health section explaining the need for complete dependency graph auditing, TFM-band awareness, and preservation of intentional pins and compatibility markers,
- `references/section-validation.md` in `git-keep-a-changelog` documenting the section-classification contract for resolved release entities,
- test harness `scripts/test-resolve-release-entity.ps1` in `git-keep-a-changelog` validating entity-classification behavior across multiple release scenarios.

### Changed

- `git-visual-commits` SKILL.md refactored for improved clarity, with single-category quality-gate guidance hardened and commit-language best practices restructured to emphasize inventory refresh and per-path explanation before classification,
- `git-visual-commits` evals expanded with three new eval cases (26, 27, 28) covering untracked file discovery, path handling with spaces and untracked directories, and explicit scope narrowing,
- `git-keep-a-changelog` SKILL.md improved with clarifications on entity classification workflow, pending-change handling, and section-validation procedures,
- `git-keep-a-changelog` evals updated to reflect improved entity-classification guidance and concurrent validation requirements,
- Repository validation infrastructure in `scripts/validate-skill-templates.ps1` hardened with concurrent suite dispatch, bounded concurrency of at least two workers, per-suite exit codes, and explicit prohibition on sequential aggregate runs,
- Repository agent guidelines in `AGENTS.md` clarified with explicit concurrent execution guidance, per-suite validation, and user-instruction overrides for testing suspension,
- README.md documentation updated with concurrent validation procedures and explicit messaging about running independent validation suites in parallel with bounded concurrency.

## [0.9.1] - 2026-09-07

This patch release adds harness-agnostic Eval Runner execution boundary infrastructure without changing the paired evaluation methodology or existing report schemas, while optimizing skill descriptions and refactoring repository-level authoring guidance. Prepared packages now carry `execution-profile.json`, package-local runner protocol tools, and normalized `execution-result.json` evidence. The deterministic fake runner is the conformance reference, with Codex, GitHub Copilot CLI, and OpenCode as supported real adapters. Repository automation remains model-free; only a human-directed external Eval Orchestrator may invoke the selected runner, and unsupported isolation fails closed.

### Added

- `scripts/eval-runners/` with the common `describe`/`preflight`/`execute` process contract, execution-profile and execution-result schemas, deterministic fake runner, Codex adapter, GitHub Copilot CLI adapter, OpenCode adapter, runner resolution, artifact/hash validation, and bridge into the existing `eval-result/2` result shape,
- GitHub Copilot CLI as a supported Eval Runner with authentication handling (GitHub tokens, OS keychain, CLI fallback), JSONL-based event output parsing, stdin-based prompt delivery for byte fidelity, repository instruction visibility, and conformance tests covering token management and authentication source detection,
- deterministic fake-runner conformance coverage for fresh paired sessions, prompt fidelity, isolation boundaries, candidate-skill exposure, status normalization, unavailable telemetry, event warnings, artifact references, and report compatibility,
- runner-aware package preparation that reuses `run.json`, keeps runner selection outside `evals/evals.json`, and preserves Anthropic-compatible benchmark/report artifacts.

### Changed

- Eval preparation now resolves Harness + Model before writing `RUN-THIS.prompt.md`, removes the redundant portable `provider` field from `execution-profile.json` and result reporting, treats model selectors as runner-native opaque strings, and adds `scripts/Get-HarnessModels.ps1` for current model discovery with Codebelt Reference verification and free-only OpenCode filtering,
- `AGENTS.md`, `README.md`, and `CONTRIBUTING.md` now distinguish the Eval Runner, Eval Orchestrator, Grader, and Human Reviewer and clarify that runner execution is an explicit external-handoff boundary rather than repository automation,
- All 21 repo-managed skill descriptions refactored to lean, trigger-oriented activation metadata following progressive-disclosure principles and specification compliance,
- `AGENTS.md` Skill Authoring section restructured for clarity, brevity, and progressive disclosure of form fields, asset handling, and dynamic defaults,
- report timing output omits unavailable duration and token telemetry instead of writing zero placeholders,
- GitHub Copilot runner added to the eval runner lineup alongside existing Codex and OpenCode support,
- Runner conformance tests enhanced with additional event fixtures and isolation capability assessment.

### Fixed

- Codex runner now ensures the evidence directory is created before writing output files, preventing file-not-found errors,
- Test runner conformance validation now requires the output parent directory to exist upfront with explicit error reporting when the directory structure is misconfigured.

## [0.9.0] - 2026-08-20

This is a minor release that adds three .NET skills — `dotnet-test`, `dotnet-remote-testing`, and `dotnet-segregated-assets` — replaces the repository's model-backed eval benchmark workflow with deterministic, local-only validation, and finalizes the portable eval handoff. The selected external evaluator now runs the paired workers, grades their results, and invokes Anthropic's skill-creator aggregator and eval viewer without sending the user back for a second collection command. `dotnet-test` bootstraps and modernizes xUnit test projects against Codebelt conventions with role-aware fixtures; `dotnet-remote-testing` runs .NET tests inside official Microsoft SDK containers using either an existing `testenvironments.json` or zero-config, offline-safe release discovery; and `dotnet-segregated-assets` migrates ASP.NET Core applications to an artifact-first topology where `wwwroot` stays the authoring root while deployed static content is served by a separate hardened origin. Alongside those, `git-keep-a-changelog` and `git-nuget-release-notes` gained deterministic release-entity classification, and `git-visual-commits` gained an invocation routing lock. No published skill was removed or renamed, so adopting this release is non-breaking for existing installs.

> [!NOTE]
> Contributor workflow changed. Repository scripts, CI jobs, skill runners, graders, optimizers, and executor hooks must never invoke an authenticated AI/LLM CLI or API. The previously mandatory paired `with_skill` / `without_skill` model-backed benchmark is no longer a completion gate; deterministic local validators and human inspection of the eval specifications take its place. The paired comparison remains available as prepared prompts you execute yourself: `pwsh -NoProfile -File ./scripts/prepare-skill-evals.ps1 -Skill <name>` writes both arms to a gitignored `.bot/` workspace, and `-CollectResults` brings the externally produced results back for deterministic and human grading.

### Added

- `dotnet-test` skill that bootstraps and refactors xUnit test projects to Codebelt conventions, classifying each selected project as an ordinary unit test, an ASP.NET Core functional test, or a console/worker functional test, then applying the matching focused or shared fixture pattern while preserving test names, lifecycle behavior, package ownership, and target frameworks,
- `dotnet-test` bundled tooling: `inspect-dotnet-tests.ps1` emits machine-readable role, framework, xUnit-generation, inheritance, migration, and blocker evidence before any mutation, and `resolve-test-package-versions.ps1` resolves stable NuGet candidates and proves the combined package set restores across the selected target frameworks while anchoring every `xunit*` package to the Codebelt xUnit release — an id that release declares resolves 1:1 to the declared version and every other `xunit*` id stays at or below its major, so a new xUnit generation on NuGet cannot outrun the Codebelt API the skill targets — each covered by its own PowerShell regression harness,
- `dotnet-test` migration gate `verify-dotnet-test-migration.ps1`, which closes a migration with a `PASSED`/`FAILED` verdict rather than a self-assessment: it reruns the inspector under the expected focused or shared postcondition and adds the checks that only exist once the edits do — a type still deriving from `WebApplicationFactory` behind a wrapper or rename, a retained `Microsoft.AspNetCore.Mvc.Testing` reference, `xunit*` pins past the major the restored Codebelt package declares in `project.assets.json`, and files changed under the selected project while the target pattern appears nowhere in it — each violation reported with its file and line, and covered by a regression harness that includes a completed-migration positive control,
- `dotnet-test` assets and reference documentation covering unit-test behavior patterns, focused and shared web-application fixtures, application-focused fixtures, bootstrapper hosts for console and worker services in both minimal and Program/Startup form, xUnit v2-to-v3 modernization, and migration-invariant preservation,
- `dotnet-remote-testing` skill that runs .NET tests inside Docker using official `mcr.microsoft.com/dotnet/sdk` images, honoring an existing `testenvironments.json` as authoritative when present and otherwise deriving environments from Microsoft's live release index, while reporting WSL and SSH as unsupported instead of silently falling back to the host,
- `dotnet-remote-testing` deterministic runner `remote-test.cs` owning configuration discovery, release parsing, digest-pinned image resolution, isolated source staging, NuGet caching, execution, result parsing, distinct failure classification, and cleanup behind a single entry point, with a built-in `--self-test` alongside a PowerShell harness,
- Offline-safe release discovery for `dotnet-remote-testing`: successful release metadata is cached outside the repository so later runs work without network access, and the parameter form surfaces the exact runner-computed target as the recommended option,
- Build-tooling preparation in `dotnet-remote-testing`, probing the resolved image for the `git` that MinVer, Nerdbank.GitVersioning, GitInfo, and SourceLink invoke during `dotnet build`, and layering it on through a digest-addressed image cached outside the repository when the image lacks it, so a minimal runner image no longer fails a sound build with `MINVER1007` while the reported image and digest stay the resolved base,
- Git metadata in the staged workspace for `dotnet-remote-testing`, copying the repository's `.git` directory into the disposable staged copy and resolving a linked worktree's `gitdir:` pointer to the real directory, so version stamping, SourceLink, and any repository-root probe that walks up to a `.git` directory behave as they do on the host instead of silently resolving elsewhere and changing what the tests observe, with `--no-git-metadata` as an explicit, reported opt-out for a repository whose history dominates staging cost,
- `dotnet test`-shaped result reporting in `dotnet-remote-testing`, breaking results down per test assembly and target framework and reporting each failure with its fully-qualified name, target framework, elapsed time, assertion message, stack trace, and test-written output, reporting an infrastructure failure with its own phase's log rather than a tail of the whole run, and adding `--show-log` for the complete container log,
- `dotnet-segregated-assets` skill that migrates an ASP.NET Core application to serve deployed static content from Codebelt Static Content Provider (`codebeltnet/web-cdn-origin:2.0.0`) while `wwwroot` remains the authoring root, separating app-owned assets from shared CDN assets and preserving Razor Class Library, framework, and generated Static Web Assets,
- `dotnet-segregated-assets` deterministic runner `segregate-assets.cs` that inspects static-asset topology, classifies existing segregation state, escalates Blazor, Razor Class Library, scoped-CSS, and frontend-build risk instead of blindly excluding it, resolves Cuemon TagHelper package versions from the NuGet V3 service index at plan time, reports cache-busting interfaces and registrations without rewriting Razor or C# source, and proves the publish invariant through `verify --run-publish` against an isolated temp directory,
- Artifact-first container contract for `dotnet-segregated-assets` in which both application Dockerfiles package an already-published `artifacts/publish/` directory rather than compiling source, with the validator rejecting an SDK stage, a `dotnet build` or `dotnet publish` step, an `mcr.microsoft.com` runtime, or a missing artifact copy,
- CI producer enforcement for that artifact-first image, shipping `ci-artifact-jobs.yml` for repositories that already have a GitHub Actions workflow and a complete standalone `ci-pipeline.yml` template for repositories that have none, so an image whose only instruction is `COPY artifacts/publish/ .` always has a job producing what it copies,
- Docker- and Compose-aligned local development topology for `dotnet-segregated-assets` using the documented `<Something>.Dockerfile` PascalCase form (`Assets.Dockerfile`, `LocalDevelopment.Dockerfile`), a `compose.assets.yml` origin service mounting `wwwroot` into `/cdnroot` read-only as a non-root user, a `Microsoft.Docker.Sdk` `.dcproj`, and an `<ordinary-profile>.Assets` Compose launch profile whose port is derived from the ordinary Project profile,
- `ComposeFileSelector` in the segregation runner, correlating asset-origin Compose files to the selected project and restricting candidates to the repository root or the project's own directory so a sibling project or an unrelated subtree such as `docs/` or `samples/` cannot satisfy verification,
- `resolve-release-entity.ps1` and its regression harness for `git-keep-a-changelog`, classifying a release entity as `Added`, `Removed`, `Changed`, or `Unchanged` from its existence at the resolved base and at HEAD rather than from intermediate commit verbs,
- AI/LLM Evaluation Automation Prohibition as a Priority 1 rule in `AGENTS.md`, forbidding repository scripts, CI jobs, skill runners, graders, optimizers, and executor hooks from invoking an authenticated AI/LLM CLI or API, and declaring that it wins over any conflicting rule, skill, test, or completion gate,
- Invocation Routing Lock in `git-visual-commits`, making `git bot commit`, `git commit`, and `git our commit` authoritative selections of that skill so `yolo` is never read as the commit message nor routed to a changelog, release-note, or squash-summary skill,
- `scripts/prepare-skill-evals.ps1`, which turns a skill's `evals/evals.json` into a portable evaluation package under gitignored `.bot/` storage by default: one directory per eval holding a `with-skill.prompt.md` with the effective skill instructions inlined, a `without-skill.prompt.md` carrying the identical task, input files, and response contract with no skill and no mention of which skill is under test, an `eval-metadata.json` with the expected output, assertions, fixtures, and reproduction assumptions, the fixtures themselves, and prefilled result stubs, with `-CollectResults` validating returned results, flagging a missing arm or two arms run on different models, and writing `comparison.md`,
- `-Changed` mode in `scripts/prepare-skill-evals.ps1`, resolving every repo-managed skill a branch touched, uncommitted and untracked work included, and preparing a package for each, so adding or modifying a skill triggers evaluation instead of relying on someone remembering to ask,
- Eval preparation as a blocking completion gate in `AGENTS.md`, ordered after the last skill edit and before `scripts/sync-skill-install.ps1`, satisfied by preparing the packages and reporting the prompt paths and never by executing one, together with the trigger phrases (`eval <skill>`, `evaluate <skill>`, `prepare evals for <skill>`) that route a request straight to the script instead of to a plan or a menu,
- `RUN-THIS.prompt.md` in every prepared package, making the user-selected agent an eval orchestrator that creates one isolated worker per run, exposes only the matching prompt and inputs, never reuses a worker, and records the complete response plus any transcript, duration, token, and tool-call data the harness provides,
- Blind worker prompts that omit eval headers, configuration labels, grading criteria, runner instructions, and sibling results, while keeping the task, inputs, response contract, model, tools, and limits identical across `with_skill` and `without_skill`,
- An explicit executor role in `AGENTS.md`, separating the repository agent that prepares a package from the harness a person selects to execute that package, while keeping the Priority 1 prohibition in force for repository scripts, jobs, hooks, gates, and unrequested agent fan-out,
- `.bot/<skill>-workspace/` as the default eval package location, covered by the existing `.bot/*` ignore rule, so harnesses that refuse to work outside the repository folder have a home that git never sees, while `-OutputRoot` still refuses any other in-repository path and refuses `.bot/` itself if git stops ignoring it,
- Portable Eval Handoff in `AGENTS.md`, which keeps Anthropic `skill-creator`'s controlled with-skill versus baseline methodology and replaces only its execution transport: the repository prepares prompts and stops, the user picks the harness, provider, and model, and the agent never executes a generated prompt, never spawns candidate or baseline subagents, never calls a model API, and never treats model-backed execution as a completion gate,
- `-MetadataOnly` mode in `scripts/validate-skill-templates.ps1` for a sub-second repository-wide manifest, eval-fixture, and frontmatter check, together with a validation summary that reports the target ref, the mode, and per-check pass/fail detail.

### Changed

- `git-keep-a-changelog` now classifies each user-facing release entity from its base-state existence, treats a concrete heading whose matching `vX.Y.Z` tag is absent as a regenerable draft rather than a second baseline, and requires the bundled classifier in Step 4e instead of inferring sections from commit verbs,
- `git-keep-a-changelog` triggering narrowed so `yolo` and `auto` act only as autonomy modifiers after explicit changelog or release-note intent, and never select the skill for `git bot commit yolo`, `git commit auto`, or another commit-execution request,
- `git-nuget-release-notes` aligned with the same model, keeping a package capability that is absent at the base and present at HEAD as a single `ADDED` outcome under `# New Features` and requiring the affected behavior to exist at the resolved base before `# Improvements` or `# Bug Fixes` may be used,
- `git-visual-commits` description rewritten around authoritative command routing, with auto-approval scoped to `yolo` and `auto` appearing inside an explicit commit request,
- Repository eval guidance in `AGENTS.md`, `README.md`, and `CONTRIBUTING.md` reframed around deterministic local validation, treating each `evals/evals.json` as a versioned review specification and describing a layered path from `-MetadataOnly` through the changed skill's own validator to the full repository gate,
- `scripts/validate-skill-templates.ps1` extended with deterministic skill-content validation, release-entity classifier enforcement, `git-keep-a-changelog` trigger validation, resolver-script presence checks, GitHub Actions opinionation checks that reject multi-vendor CI references, and worktree-aware local shell policy scanning,
- `README.md` install snippets, skill catalog, and capability sections updated for `dotnet-test`, `dotnet-remote-testing`, and `dotnet-segregated-assets`,
- `CONTRIBUTING.md` eval instructions replaced the removed `run-skill-benchmark.ps1` flow with the prepare-and-collect workflow, and `README.md` now documents that the generated prompts are self-contained enough to paste into any capable agent environment,
- `scripts/validate-skill-templates.ps1` extended with a deterministic check that a prepared eval package keeps its controlled-experiment shape: both configurations share one task, one input set, and one response contract, the baseline never names the skill under test, neither prompt carries the expected output or the assertions, each result stub declares its own configuration with one grading entry per assertion, and an output root inside the repository is refused before it is created,
- Eval collection now reports available duration, token, tool-call, and transcript status per run instead of accepting those fields without surfacing them in `comparison.md`,
- `RUN-THIS.prompt.md` now explicitly starts the evaluator immediately, keeps workers blind to the grading key, grades after collection, and reports the completed comparison in the same handoff,
- prepared packages now carry a thin `tools/generate-eval-report.ps1` adapter plus the exact Anthropic skill-creator grader, aggregator, and eval-viewer assets; the adapter writes the upstream `report.html`, `benchmark.json`, and `benchmark.md` artifacts from the portable result files.

### Removed

- The mandatory paired `with_skill` / `without_skill` model-backed benchmark completion gate for repo-managed skill work, along with the eval-viewer review artifacts it required, superseded by deterministic local validators and human inspection of the eval specifications,

### Fixed

- Eval documentation and repository guidance no longer describe `-CollectResults` as the normal post-run step or leave grading and HTML review as an unexplained follow-up; the deprecated compatibility shim's historical references remain intact for backward compatibility.

## [0.8.2] - 2026-08-07

This is a patch release focused on skill refinement and documentation hardening. The release significantly expands `git-keep-a-changelog` with step-by-step workflow improvements, strengthens `git-nuget-release-notes` and `git-visual-squash-summary` skills, deprecates `skill-creator-agnostic` in favor of the upstream Anthropic `skill-creator`, enhances skill validation tooling, and improves repository guidance documentation in `AGENTS.md` and `README.md`.

### Added

- Comprehensive step-by-step workflow sections in `git-keep-a-changelog` covering release-scope resolution, changelog-target determination, pending-worktree-change confirmation gates, cumulative-result inspection, release classification, content curation, and careful changelog editing,
- Deterministic reduction model in `git-keep-a-changelog` for semantic-delta analysis using cumulative manifests and net diffs before commit-body interpretation, with detailed reconciliation rules to avoid duplicate or conflicting changelog entries,
- Release highlight contract in `git-keep-a-changelog` requiring every concrete release entry to open with a human-written paragraph that explicitly classifies the release as `major`, `minor`, or `patch`, with optional warning callouts for migration risk,
- Mandatory checkpoint enforcement in `git-keep-a-changelog` including release-isolation verification, base-history-bleed detection, release-highlight presence, and bullet-punctuation consistency before completing edits,
- Enhanced `git-keep-a-changelog` good and bad output characteristics sections documenting silent-boundary inclusion as a critical failure mode, proper use of `history_range` and `diff_range`, comprehensive commit-body reading, and complete changelog maintenance,
- Expanded `git-keep-a-changelog` user-intent vs. gates guidance clarifying that yolo/auto mode bypasses the Step 3 confirmation gate but never widens committed history or changes Git range inclusivity,
- New eval coverage for `git-keep-a-changelog` including deterministic reduction model validation, reconciliation rule verification, manifest-diff prioritization, pending-change handling, and step-by-step workflow validation,
- Enhanced `git-nuget-release-notes` skill with improved guidance on per-package release notes generation from git history and manifest deltas,
- Expanded `git-nuget-release-notes` eval coverage documenting package discovery, release version resolution, cumulative-history preservation, and per-assembly changelog generation patterns,
- Enhanced `git-visual-squash-summary` skill documentation with improved commit-language reference compliance and semantic-grouping guidance,
- Expanded `git-visual-squash-summary` eval coverage documenting author-neutral scope, base-branch resolution, commit-grouping validation, and curated-summary quality standards,
- Enhanced `scripts/validate-skill-templates.ps1` with improved skill content validation, SKILL.md structure verification, and asset consistency checking,
- Deprecation notice for `skill-creator-agnostic` with clear redirect to Anthropic's `skill-creator` and repository-specific `AGENTS.md` guidance.

### Changed

- Refactored `git-keep-a-changelog` SKILL.md with new mandatory workflow sections (Steps 1–8) replacing implicit procedures with explicit, checkpointed guidance for all changelog-generation paths,
- Enhanced `git-keep-a-changelog` yolo/auto mode documentation to clarify that full autonomy applies only to pending-worktree decisions, never to committed-history scope or range inclusivity,
- Restructured `git-keep-a-changelog` non-negotiable rules to emphasize deterministic scope resolution, git-history authority, author-agnostic scope by default, and mandatory release highlights,
- Updated `git-keep-a-changelog` Step 3 confirmation-gate guidance to clarify plain-text fallback paths when native structured input is unavailable, with mandatory `Yes / No / Custom` meaning preserved across both paths,
- Expanded `git-keep-a-changelog` Step 3b release-isolation verification to require explicit base-history-bleed detection and boundary-commit validation before proceeding,
- Reorganized `git-keep-a-changelog` Step 4 into explicit sub-steps (4a–4f) with clear sequencing: base-commit inspection, manifest detection, cumulative manifest-diff inspection, approved pending-change inspection, surviving-outcome determination, and chronological commit-body reading,
- Enhanced `git-keep-a-changelog` reconciliation rules with detailed examples showing how churn elimination and surviving-outcome classification prevent duplicate changelog entries,
- Updated README.md descriptions for `git-keep-a-changelog`, `git-nuget-release-notes`, and `git-visual-squash-summary` to reflect enhanced skill guidance and workflow improvements,
- Simplified `skill-creator-agnostic` SKILL.md to a deprecation shim with only redirect guidance, removing all deprecated workflow documentation,
- Updated AGENTS.md with explicit deprecation notice for `skill-creator-agnostic` and clear directive to use Anthropic's `skill-creator` with repository `AGENTS.md` rules,
- Enhanced AGENTS.md third-party-skills guidance to clarify that companion overlays around third-party skills must not be created; instead, document repo-specific behavior in `AGENTS.md` itself.

### Deprecated

- `skill-creator-agnostic` is now explicitly deprecated, no longer maintained, and retained only for backward compatibility until **1.0.0**; new skill creation, modification, and benchmarking should use Anthropic's `skill-creator` directly together with the repository rules in `AGENTS.md`.

## [0.8.1] - 2026-08-01

This is a patch release focused on agent-smith refinement, skill-validator hardening, and improved git-visual-commits quality gating. The release refactors agent-smith guidance for conciseness and parallelism, introduces skill-template validators to the repository, hardens the git-visual-commits single-category quality gate, and clarifies auto-approval triggering behavior with new eval coverage.

### Added

- Skill template validators in `scripts/validate-skill-templates.ps1` that check skill directory structure, SKILL.md frontmatter, description completeness, FORMS.md usage patterns, eval coverage, and cross-reference consistency,
- Deterministic skill content validation including presence of required `name` and `description` fields, YAML frontmatter correctness, file-extension consistency, and description character-count verification,
- New `skills/agent-smith/references/skill-authoring.md` reference document providing comprehensive skill-creation guidance covering real-task grounding, repository inspection, parallelism mapping, sequential-constraint identification, script-language selection with .NET-first defaults, evaluation workflow, and required authoring-feedback elements,
- Eval cases documenting skill validation behavior, template consistency checking, and edge-case handling across repo-managed skills,
- Enhanced eval coverage for `agent-smith` and `git-visual-commits` including new single-category quality-gate scenarios, auto-approval edge cases, and subject-validation lock verification.

### Changed

- Refactored `agent-smith` SKILL.md with improved guidance on conciseness, parallelism identification, task-graph mapping, and sequential-vs-concurrent constraint analysis,
- Enhanced `agent-smith` section organization for clearer progressive disclosure of domain-specific guidance across engineering disciplines,
- Refined `git-visual-commits` SKILL.md with improved single-category quality gate documentation, clarifying when multi-file changes collapse to one semantic category and when the gate requires full-context review,
- Enhanced `git-visual-commits` auto-approval triggering documentation to explicitly document yolo/auto mode and when auto-approval bypasses confirmation steps,
- Updated README.md with improved descriptions for `agent-smith` and `git-visual-commits` highlighting new skill-validation capabilities and quality-gate refinements.

## [0.8.0] - 2026-07-18

This is a minor release introducing the `agent-smith` skill for rigorous software-craftsmanship standards across design, architecture, implementation, testing, performance, security, DevSecOps, and CI/CD, alongside the `dotnet-benchmark` skill for evidence-driven performance testing. The release resolves a critical git-keep-a-changelog bug that could silently include already-released commits when determining scope boundaries, replaces implicit caret notation with deterministic branch-derived scope validation, and introduces deterministic commit-subject validation infrastructure to `git-visual-commits` with a bundled PowerShell validator and full-skill-read gating. PowerShell execution is standardized to pwsh 7+, and skill validation tooling is strengthened across the repository.

### Added

- `agent-smith` skill with comprehensive workflow guidance for rigorous software-craftsmanship standards across engineering tasks, including design, architecture, implementation, refactoring, code review, public API analysis, testing, benchmarking, performance, security, DevSecOps, CI/CD, delivery, and repository governance,
- Detailed reference documentation for agent-smith covering core principles, decision frameworks, architecture guidelines, implementation patterns, testing strategies, performance considerations, security and DevSecOps guidance, CI/CD workflows, delivery discipline, repository governance, engineering assessment templates, and agent handoff protocols,
- Eval coverage for `agent-smith` including discipline verification, review scenarios, and governance application across multiple engineering contexts,
- README updates with `agent-smith` installation snippet, capability showcase, and "Why agent-smith?" section explaining technology-neutral core, progressive disclosure, evidence-driven reporting, local-convention respect, and honest completion gates,
- `dotnet-benchmark` skill with evidence-driven workflow for identifying high-value benchmark targets, designed to avoid low-signal performance testing and over-measurement; includes step-by-step discovery phases from intent resolution through experiment planning,
- Discovery-focused FORMS.md parameter collection for `dotnet-benchmark` reducing implementation-tier choice friction by deferring tier selection to workflow inspection,
- New template assets `operation-benchmark.cs` and `comparison-benchmark.cs` providing refined structural guidance for single-operation and comparative-implementation benchmarks,
- `candidate-selection.md` reference documenting evidence ladders, call-site inspection, profiling integration, and candidate-ranking heuristics to drive the discovery phase,
- `experiment-design.md` reference detailing performance questions, workload selection, semantic preflight and correctness oracle validation, measurement fitness assessment, and early-stop conditions,
- Mandatory semantic preflight validation gate in `dotnet-benchmark` SKILL.md requiring deterministic correctness oracle derivation before accepting full-run results, preventing false-positive baseline misinterpretation,
- Proportionate-stopping decision logic in `dotnet-benchmark` recognizing when measurement is complete and cost does not justify deeper investigation; includes case studies and selectivity-drift repair guidance,
- Yolo mode support in `dotnet-benchmark` for autonomous candidate selection and progress-update-only planning when user intent is explicit,
- Report-aware runner preflight in `dotnet-benchmark` recognizing when SkipBenchmarksWithReports plus matching reports/tuning/ artifacts intentionally filter a benchmark type, preserving benchmark code unchanged,
- Comprehensive eval coverage for `dotnet-benchmark` with 12 test cases covering discovery workflow, candidate selection, evidence gathering, cost-signal analysis, implementation-comparison patterns, semantic preflight validation, selectivity-drift repair, proportionate stopping, yolo mode, and report-aware preflight; includes fixture code supporting five representative benchmark scenarios,
- Enhanced `check-benchmark-requirements.ps1` and new `validate-skill.ps1` tooling supporting discovery workflow validation and template-asset consistency checking,
- Deterministic release-scope resolver script `scripts/resolve-release-scope.ps1` for git-keep-a-changelog providing bleed-guard validation and branch-unique commit identification with JSON output,
- Base history bleed validation guard in git-keep-a-changelog ensuring that only commits unique to the selected branch are included in changelog entries, preventing accidental duplication of already-released work,
- Deterministic commit-subject validator `scripts/validate-commit-subject.ps1` for git-visual-commits enforcing emoji presence in bundled reference table, exactly one ASCII space separator, lowercase description beginning, opt-in conventional-prefix contract, and 70-character maximum,
- Comprehensive test coverage for deterministic subject validation via `scripts/test-commit-subject.ps1` covering validator behavior, error cases, and edge conditions,
- Full-skill-read and subject-validation gates in git-visual-commits requiring complete SKILL.md read before any Git command, bundled deterministic validator invocation before plan display and before commit, and subject validation lock that bypasses `yolo`/`auto` mode.
- Deterministic `repair-roslyn-multiproject-artifacts.ps1` recovery for `agent-smith` that detects Roslyn merge artifacts independently of diagnostic ID, collapses only the registered whole-document namespace-conversion pattern, fails closed on differing or unrecognized candidates, preflights directory repairs before writing, and includes fixture-backed tests for encoding, idempotence, unsupported localized artifacts, and partial-write prevention.

### Changed

- Hardened `agent-smith` EditorConfig conformance guidance so informational workflows preserve explicit `--severity info` across discovery, recovery, and final verification, targeted checks use category-specific formatter subcommands, Roslyn multi-project recovery is based on proven artifact structure rather than diagnostic ID, and `--no-restore` cannot be mistaken for conformance evidence,
- Standardized local PowerShell execution to `pwsh` 7+ while preserving Bash and workflow-specific shell choices; updated all local command examples and contributor guidance accordingly,
- Refactored git-keep-a-changelog scope resolution from implicit caret-notation to deterministic branch-derived ranges using the bundled `resolve-release-scope.ps1` resolver, providing explicit separation between `history_range` (for commits) and `diff_range` (for manifest diffs),
- Enhanced git-keep-a-changelog Step 1 guidance to use the resolver script for all branch-derived scope, eliminating manual range construction and the risk of incorrect inclusivity or boundary drift,
- Improved skill-template validator to recognize and validate git-keep-a-changelog's new deterministic resolver behavior and bleed-guard validation requirements,
- Restructured git-visual-commits SKILL.md with new Critical Rules section documenting full-skill-read requirement, deterministic subject validation lock, identity lock, direct Git execution rule, fail-fast tool validation, auto-approval guard, default scope rule, recovery safety rule, and approval-and-clarification lock,
- Enhanced git-visual-commits description to highlight deterministic validation, full-skill-read requirement, and exact subject format enforcement (approved emoji, one space, lowercase beginning, 70-character maximum),
- Updated repo validator to check git-visual-commits subject-validation infrastructure presence including validate-commit-subject.ps1, test-commit-subject.ps1, and SKILL.md documentation of full-skill-read and subject-validation gates,
- Updated README with documentation of git-visual-commits deterministic subject validation gating and rejection criteria.

### Fixed

- Resolved critical git-keep-a-changelog bug where implicit caret notation and loose range handling could inadvertently include already-released commits in new changelog entries, causing silent duplication of previous release content; now requires explicit bleed-guard validation via the deterministic resolver,
- Corrected skill-validator behavior to account for git-keep-a-changelog's updated scope-resolution contract and bleed-guard validation requirements.

## [0.7.5] - 2026-07-15

This is a patch release focused on extending `trunk-first-repo` with a push-remote workflow mode that safely handles first-time remote pushes by pushing `main` before feature branches, ensuring the remote defaults to the correct branch while maintaining the PR-first workflow philosophy.

### Added

- Push Remote Workflow mode in `trunk-first-repo` for safely pushing to a newly-established remote without manually switching branches or checking out `main`, allowing `push remote <url>` invocation from the feature branch to send `main` by ref (`main:main`) before the feature branch,
- Enhanced eval coverage for `trunk-first-repo` documenting push-remote workflow and Step 0 mode selection behavior,
- Updated README description for `trunk-first-repo` to document safe first-push capability and `push remote <url>` mode alongside the Initialize Workflow.

### Changed

- Extended `trunk-first-repo` SKILL.md with Step 0 mode selector to distinguish between Initialize Workflow (repository creation) and Push Remote Workflow (remote establishment),
- Refined README guidance to emphasize that `push remote <url>` can be invoked later from the feature branch for safer first-push without switching branches,
- Added explicit push-remote documentation to trunk-first-repo "Why?" section explaining safer first-push behavior and benefits of sending `main` by ref.

## [0.7.4] - 2026-07-03

This is a patch release focused on strengthening `git-keep-a-changelog` with mandatory Step 4a base-commit inspection for concrete releases, ensuring that foundational version bumps, release-prep changes, and dependency baseline updates are never omitted from release narratives. The skill now requires explicit inspection of the base commit before manifest diffs and commit bodies, with output verification and structured reporting.

### Added
- Step 4a mandatory checkpoint in `git-keep-a-changelog` that inspects and explicitly reports the base commit for concrete releases (e.g., `## [X.Y.Z]`), showing changed files, identifying dependency/version manifests, and confirming release-prep file modifications before proceeding to Step 4b manifest diffs,
- Explicit base-commit-inclusion enforcement using `<base>^..HEAD` (with caret) throughout Step 4 for concrete releases, ensuring the base commit itself is included in the changelog narrative,
- Verification and confirmation gates in Step 4a requiring agents to show full base commit output, identify manifests, and explicitly state whether manifests or release-prep files were touched before proceeding to 4b,
- Detailed comparison matrix in Step 3b distinguishing between `base^..HEAD` (for concrete releases, inclusive of base) and `base..HEAD` (for [Unreleased], exclusive of base),
- Eval coverage validating base-commit inclusion, manifest detection, and Step 4a output verification for concrete release scenarios.
### Changed

- Restructured `git-keep-a-changelog` Step 4 into explicit sub-steps (4a through 4f) with clear sequencing: base-commit inspection first (4a), manifest detection (4b), manifest diff inspection (4c), commit-body reading (4d), net-diff inspection (4e), and pending-change integration (4f),
- Enhanced `git-keep-a-changelog` SKILL.md with critical range-extension guidance for concrete releases, emphasizing that `<base>^..HEAD` (with caret) must be used consistently to include the base commit itself,
- Strengthened "Bad Output Characteristics" section with **CRITICAL** emphasis on the consequences of omitting the base commit: silently-wrong output that breaks release narratives and loses foundational version bumps,
- Updated README with enhanced description of `git-keep-a-changelog` base-commit enforcement and Step 4a mandatory checkpoint.
## [0.7.3] - 2026-07-01

This is a patch release focused on skill refinement and documentation improvements, including xref member-link validation enhancements to dotnet-docfx-digest, structural improvements to git-keep-a-changelog's manifest-diff reading, and emoji discipline improvements across git-visual skills.

### Added

- xref member link validator to docfx diagnostic engine for precise cross-assembly reference validation,
- Expanded test coverage in docfx-digest `test-quality.ps1` for xref member-link scenarios.

### Changed

- git-keep-a-changelog: restructured Step 4 to read manifest diffs before commit bodies, ensuring the full cumulative dependency picture when multiple commits touched version files,
- git-keep-a-changelog: added mandatory Step 4a for concrete releases to inspect the base commit before reading manifests, capturing foundational release-prep changes and version bumps,
- dotnet-docfx-digest: enhanced SKILL.md documentation to cover xref member link validation rules for interface and abstract types,
- git-visual-commits and git-visual-squash-summary: improved emoji discipline and alignment across commit-language references,
- README: updated skill inventory and capability summaries to reflect enhanced xref validation and changelog-automation improvements.

### Fixed

- xref member-link false positives for interface and abstract types in docfx diagnostic engine,
- manifest inspection steps documentation in git-keep-a-changelog to reflect new Step 4a–4b–4c sequencing for concrete releases.

## [0.7.2] - 2026-06-29

This is a minor release that further refines adaptive execution profiles, enhances heartbeat suppression options, strengthens parallel skill validation support, and expands evaluation coverage for git-visual-squash-summary.

### Added

- Enhanced eval coverage for git-visual-squash-summary documenting semantic grouping, commit language reference compliance, and attribution workflows,
- Parallel skill validation in `validate-skill-templates.ps1` using ThreadJob/Start-Job with adaptive throttling based on processor count, `-Full` flag for comprehensive validation suites, and improved timing/result tracking.

### Changed

- Refined docfx-digest `docfx.cs` with expanded adaptive profile selection logic, multi-phase coordination improvements, and enhanced worker-count scaling,
- Extended docfx-digest SKILL.md with refined adaptive execution profile documentation, heartbeat configuration guidance, and process timeout tuning,
- Enhanced validation workflow in `scripts/validate-skill-templates.ps1` with parallel execution support, per-test timing metrics, and comprehensive `-Full` mode for extended test suites,
- Improved README with current skill capability inventory reflecting validation tooling enhancements and adaptive execution features.

### Fixed

- Corrected heartbeat output suppression in docfx-digest to support `--quiet` and `--no-heartbeat` flags for cleaner output when heartbeats obscure JSON inspection.

## [0.7.1] - 2026-06-25

This is a minor release introducing adaptive execution profiles for long-running operations, comprehensive test coverage expansion, and enhanced docfx-digest skill documentation.

### Added

- Adaptive execution profiles in docfx-digest that select between `conservative` (sequential phases, low worker counts) and `high-capacity` (concurrent phases, scaled workers) based on available processors and memory, with runtime selection heuristics and `--execution-profile` override support,
- Progress heartbeat protocol in docfx-digest with 10-second intervals, elapsed-time tracking, phase context, and optional `--quiet` / `--no-heartbeat` suppression for cleaner output when heartbeats obscure JSON inspection,
- Eval cases covering entry-point detection refinement, test-quality validation scenarios, and enhanced diagnostic guidance in docfx-digest,
- Expanded `test-quality.ps1` comprehensive test validator with extended coverage for quality gates, diagnostic categories, timeout handling, and multi-phase execution scenarios.

### Changed

- Refined entry-point detection logic in docfx-digest with improved test coverage and diagnostic accuracy,
- Enhanced SKILL.md documentation for docfx-digest with clarified validation workflows, completion contract enforcement, and adaptive execution profile guidance,
- Expanded validation scripts and diagnostics in docfx-digest `docfx.cs` and supporting utilities for better failure detection and reporting,
- Extended `references/scripts.md` and `references/workflow.md` with detailed validation guidance, edge-case handling, and heartbeat configuration documentation.

## [0.7.0] - 2026-06-20

This is a minor release adding scope-aware ownership validation, completion contract enforcement, and enhanced conditional API validation guidance to the dotnet-docfx-digest skill.

### Added

- Scope-aware ownership validation in dotnet-docfx-digest that requires exact-UID examples or receiver-style examples to resolve cross-assembly collisions, converting SYMBOL_COLLISION_UNRESOLVED and EXTENSION_OWNER_AMBIGUOUS from warnings to blocking errors,
- Blocking completion contract enforcement: diagnostics such as EXAMPLE_LEAD_MISSING, EXAMPLE_ADVANCED_LEAD_MISSING, FAMILY_ANCHOR_EXAMPLE_MISSING, SAMPLE_STRUCTURE_INVALID, and INTERIM_ARTIFACT_IN_WORKTREE are now blocking repair items rather than optional quality backlog,
- Enhanced conditional API validation guidance for selecting executable test frameworks from the asset containing a conditionally compiled API, with specific rules for NETSTANDARD2_0, modern asset variants, and framework selection via asset resolution confirmation,
- Eval cases 106, 107, and 108 covering completion contract enforcement, scope-aware ownership validation, and conditional API framework selection.

### Changed

- Extended dotnet-docfx-digest SKILL.md with completion contract details, scope-aware ownership validation rules, and conditional API framework selection logic,
- Enhanced docfx.cs help text and agents.cs prompt guidance with ownership validation and conditional API framework selection documentation,
- Expanded workflow.md and scripts.md references with scope-aware validation logic and framework selection rules.

## [0.6.0] - 2026-06-08

This is a minor release introducing the `dotnet-change-impact` skill for classifying .NET library and NuGet package changes against Microsoft's official compatibility rules. The skill automatically resolves the current branch against the upstream default branch, compares commits and diffs, and recommends the correct SemVer release bump (Major, Minor, or Patch) along with structured compatibility reasoning.

### Added

- `dotnet-change-impact` skill that classifies .NET library changes and recommends version bumps according to Microsoft's official .NET library compatibility model, supporting breaking changes, API diffs, public API changes, dependency updates, TFM and platform support changes, interface and enum modifications, overloads, analyzers, and source generators,
- Automatic default-branch resolution in `dotnet-change-impact` when no explicit change details or compare range are provided; the skill inspects the current Git branch and compares against the upstream default branch, with fallback to `main` or `master`,
- Comprehensive compatibility-categories reference documentation in `references/compatibility-categories.md` covering Major (breaking changes, removals, contract modifications), Minor (new capabilities without breaking changes), and Patch (fixes, maintenance, non-breaking refinement) classifications,
- Per-skill evals coverage for `dotnet-change-impact` including current-branch detection, breaking-change scenarios, API compatibility assessments, dependency updates, and SemVer classification validation,
- `dotnet-change-impact` registered in README skill index with install snippet and detailed "Why dotnet-change-impact?" section explaining Microsoft compatibility grounding and key capabilities,
- Hero image asset for `dotnet-change-impact`.

### Changed

- Enhanced README with `dotnet-change-impact` installation guidance and capability showcase, including examples of breaking changes, API diffs, and compatibility assessment workflows,
- Improved prose readability in `dotnet-change-impact` SKILL.md by removing artificial line breaks to enhance natural reading flow.

## [0.5.0] - 2026-06-07

This is a minor release introducing the `git-remote-release` skill for generating GitHub release notes by summarizing commits and pull requests between git tags or branches. This complements the existing changelog and release-notes workflow by providing a GitHub-specific release entry point.

### Added

- `git-remote-release` skill that reads a commit range or github.com compare URL, summarizes all commits and pull requests between two git references, and generates GitHub release notes with proper markdown formatting,
- `FORMS.md` for `git-remote-release` with structured input collection for branch/tag range specification,
- Hero image asset for `git-remote-release`,
- Evals coverage for `git-remote-release` release notes generation.

### Changed

- Expanded README with `git-remote-release` installation snippet and capability showcase documenting release notes generation from commits, PRs, and branch comparisons.

## [0.4.6] - 2026-06-07

This is a patch release focused on strengthening scaffolding templates with safeguards and coverage guidance, plus clarifying the author-neutral scope of `git-visual-squash-summary` to prevent stale same-named tracking branches from hiding work.

### Added

- Safeguards and coverage guidance in `dotnet-new-app-slnx` and `dotnet-new-lib-slnx` shared assets (`AGENTS.md` and `.github/copilot-instructions.md`) documenting bot workspace management, eval isolation discipline, and git identity rules,
- Eval coverage for `git-visual-squash-summary` documenting author-neutral scope and base-branch resolution behavior.

### Changed

- Enhanced `git-visual-squash-summary` SKILL.md guidance to clarify author-neutral scope and to explicitly document how the skill compares against repository base branches rather than same-named tracking remotes, preventing stale tracking copies from masking real work,
- Updated `git-visual-squash-summary` shared documentation in scaffold templates to reflect author-neutral behavior and base-branch-first resolution.

## [0.4.5] - 2026-05-31

This is a patch release focused on improving `git-repo-digest` documentation link extraction and validation logic, expanding eval coverage, and establishing explicit git operations safeguards policy for agent-driven repositories. The skill now validates documentation URLs with HTTP HEAD requests before accepting them, provides fallback chains across multiple documentation sources, and fails fast when no valid URL is found.

### Added

- Enhanced `git-repo-digest` documentation URL resolution with HTTP validation, probing multiple fallback sources (package URLs, `.docfx/docfx.json` hints, `README.md` links) and requiring at least one `200 OK` response before generating digest prose,
- Evals 43–45 covering HTTP-validated documentation URL fallback chains, convenience package documentation linking, and edge cases,
- Git Operations Safeguards section in `AGENTS.md` establishing mandatory approval gates for agent-driven commits and remote operations, explicitly forbidding automatic pushes, pulls, or fetches without user instruction,
- Additional safeguards context in README and AGENTS.md clarifying that automatic commits pollute history and unexpected remote operations risk data loss.

### Changed

- Refined `git-repo-digest` SKILL.md guidance to preserve generated `title` from repository-owned `<Product>` metadata instead of replacing with invented prose, and to treat generated documentation links as validated HTTP URLs,
- Enhanced `git-repo-digest` `digest.cs` with robust HTTP client setup, 10-second timeout for documentation validation, improved error handling for failed URL validation requests, and clear retry guidance when candidates fail,
- Updated manifest documentation for `frontmatterHints` to clarify that documentation entries are validated HTTP URLs and that overview `title` comes from repository metadata,
- Expanded eval contracts and test case documentation to cover HTTP validation failures, timeout behavior, and fallback chain exhaustion,
- Updated README.md guidance to highlight HTTP-validated documentation URL resolution and documented git operations safeguards.

## [0.4.4] - 2026-05-18

This is a minor release strengthening `git-repo-digest` with HTTP-validated documentation URL resolution and repository-owned product title discovery, plus clarifying `git-visual-squash-summary` base branch resolution behavior to prevent stale same-named tracking branches from hiding work. The `git-repo-digest` runner now resolves documentation hosts from package URLs and project configuration, validates candidate documentation URLs with HTTP HEAD requests, falls back across multiple sources (root `PackageProjectUrl`, `.docfx/docfx.json`, README `## Documentation` links), and fails fast when no candidate returns `200 OK`. Repository titles for `result/Index.md` are sourced from a root `Directory.Build.props` `<Product>` value, with fallback to the highest-referenced top-level packable `.csproj` `<Product>` when the root value is absent. The `git-visual-squash-summary` skill now explicitly avoids using a same-named tracking remote such as `origin/<current-branch>` as a squash base; instead it resolves against the repository's actual base branch such as `origin/main`, `origin/master`, `main`, or `master` before declaring there is nothing to summarize.

### Added

- HTTP-validated documentation URL resolution in `git-repo-digest` `digest.cs` that accepts `PackageProjectUrl` as the primary candidate, probes package-specific API URLs derived from `.docfx/docfx.json`, falls back to `## Documentation` links in `README.md` and `.nuget/**/README.md`, and requires at least one `200 OK` response before generating digest prose,
- Repository product title discovery in `git-repo-digest` `digest.cs` that reads `<Product>` from root `Directory.Build.props` first, then from the most-referenced top-level packable `.csproj` when the root value is absent, failing fast when no literal product metadata is available,
- `ResolveRepositoryProductTitle`, `ReadRootProduct`, `DiscoverProjectProductCandidates`, `ResolveDocumentationUrlAsync`, and `ResolveRepositoryPackageProjectUrl` methods in `git-repo-digest` `digest.cs` to support robust title and documentation resolution,
- HTTP client with 10-second timeout for documentation URL validation in `git-repo-digest` `digest.cs`,
- Evals 40, 41, and 42 covering repository product title resolution, HTTP-validated documentation URL fallback chains, and convenience package documentation linking behavior,
- Eval 13 for `git-visual-squash-summary` covering the case where a feature branch is in sync with a same-named tracking remote but has real changes versus the repository base branch, ensuring the skill compares against the base branch and not the tracking copy.

### Changed

- Enhanced `git-repo-digest` SKILL.md guidance to preserve generated `title` from repository-owned `<Product>` metadata instead of replacing it with invented prose, and to treat generated documentation links as already validated by the runner,
- Updated `git-repo-digest` manifest documentation for `frontmatterHints` to clarify that documentation entries are validated HTTP URLs and that the overview `title` is repository-owned product metadata, not a URL-derived repository id,
- Updated `git-repo-digest` eval 24 to use a direct documentation URL candidate instead of a generic documentation host, ensuring tests exercise the URL validation path,
- Refined `git-visual-squash-summary` SKILL.md to clarify base branch resolution order: prefer the remote default branch such as `origin/HEAD`, then `origin/main`, `origin/master`, local `main`, and local `master` automatically; treat a same-named tracking branch as a sync target only and never as a squash base unless explicitly requested,
- Updated `git-visual-squash-summary` README description to highlight base-branch-not-tracking-copy behavior and to remove outdated non-mutating language in favor of read-only clarity.

## [0.4.3] - 2026-05-15

This is a patch release focused on strengthening `git-repo-digest` with external usage evidence collection, a deterministic `--validate-results` validation gate, Codebelt.Extensions.Xunit test shape enforcement, bounded validation repair discipline, enhanced output-root path labeling, and comprehensive eval coverage for all new capabilities. A Status Update Hygiene section is also added to `AGENTS.md` to keep agents focused on user-relevant outcomes rather than sandbox mechanics.

### Added

- External usage evidence collection in `digest.cs` that accepts user-provided public consumer repositories, clones them locally, rejects the digest repo itself, and writes reference-plus-code matches to `external-usage.xml` including direct package references and transitive graph matches where external projects reference the target package,
- `--validate-results --workspace <workspace>` entry point in `digest.cs` for deterministic API-shape checks, quality diagnostics for toy and greeting examples, non-Codebelt-style xUnit snippets, and malformed Basic usage sections, plus NuGet-backed executable xUnit tests for every Basic usage C# block,
- `CodebeltTestConstructorExpression`, `TestOutputExpression`, `FenceLineInsideCodeExpression`, `MarkdownHeadingInsideCodeExpression`, `FileScopedNamespaceExpression`, and `BlockScopedNamespaceExpression` regex constants in `digest.cs` for Codebelt xUnit shape detection,
- `ValidateCodebeltXunitShape`, `ValidateFileScopedNamespace`, `ValidateBasicUsageCodeBlockStructure`, `HasCodebeltTestBaseClass`, and `IsTestOrDerivedFromTest` validation functions in `digest.cs` that catch non-Codebelt-style snippets as blocking diagnostics and walk the source type graph for recursive base class resolution,
- Validation Repair Discipline section in the embedded digest prompt guiding agents to treat targeted `rg` searches as triage, create a concise repair ledger per diagnostic, inspect the exact failing line before theorizing, allow at most one hypothesis pass, and prefer one focused source-backed edit followed by rerun,
- Evals 24–39 covering YAML frontmatter authoring, `IsPackable` regression, fresh vs. reuse workspace behavior, positional URL mapping, API-shape validation with fixture types, indirect producer/consumer examples, executable xUnit validation, Codebelt xUnit shape, malformed fence boundaries, source-backed generic base class acceptance, and bounded validation repair loops,
- Status Update Hygiene section in `AGENTS.md` requiring agents to report user-relevant progress and evidence without narrating sandbox mechanics or retry plumbing.

### Changed

- Refactored `git-repo-digest` output-root path labeling to use `{output-root}/{repo-id}/{yyyyMMdd-HHmmssZ}`, with explicit guidance for recommending `.bot/digests` only when a `.bot` folder exists and no output path was supplied,
- Enhanced evidence-precedence hierarchy in `digest.cs`: source files are authoritative for APIs and method signatures, tests for usage patterns, and project files for dependencies and package relationships,
- Strengthened validation rules for C# Basic usage examples with explicit rejection of helper methods, fake services, missing namespaces, and unverified inheritance or signature claims,
- Expanded Basic usage guidance to distinguish normal packages (single focused example) from convenience and aggregate packages (one focused example per referenced code package with subheadings),
- Clarified positional URL mapping in `git-repo-digest` SKILL.md so slash commands, bare pasted URLs, and prose invocations all follow the same first-URL-is-digest-repo rule,
- Added YAML frontmatter contract requirement for every authored result file and introduced `frontmatterHints` in package manifest entries and the overview prompt,
- Strengthened result-edit discipline in `git-repo-digest` SKILL.md and the embedded prompt: read the file before editing, replace whole sections including fences, verify fence balance after every edit, and rerun `--validate-results` after the final write,
- Strengthened metadata guidance in package digests to reject framework claims, dependency lists, and repository facts from Overview sections,
- Updated README to reflect external usage evidence, URL mapping, frontmatter contract, Codebelt.Extensions.Xunit snippet requirements, deterministic validation gate, and validation repair discipline.

### Fixed

- Fixed `CSharpCodeBlockExpression` regex in `digest.cs` to correctly handle info strings after the `csharp` language tag and enforce strict line endings on the closing fence, preventing false matches on adjacent code blocks,
- Fixed `ClassDeclarationExpression` regex in `digest.cs` to match `sealed`, `abstract`, and `partial` class modifiers that were previously missed, causing false negatives in class declaration detection.

## [0.4.2] - 2026-05-05

This is a minor release focused on simplifying `git-story-teller` architecture, removing external dependencies, consolidating on deterministic local context packing, and renaming the skill to `git-repo-digest` for improved clarity. The skill no longer depends on Node/npm, Repomix, or public packing services; instead, it performs a shallow git clone and uses the bundled C# packer to extract tracked files via `git ls-files`, making the skill fully self-contained and deterministic.

### Changed

- Refactored `git-story-teller` to remove Repomix-first architecture with web API and .NET fallback paths in favor of a single local C# packer,
- Updated `story.cs` to perform deterministic tracked-file discovery using `git ls-files -z` instead of filesystem enumeration, eliminating gitignore parsing and directory scanning variance,
- Removed HTTP client dependency and all Repomix integration code (`PackWithRepomixAsync`, `PackWithRepomixWebApiAsync`, `CanUseRepomixWebApi`, `BuildRepomixWebOptions`) from `story.cs`,
- Updated XML repository-context metadata to reflect the new "git-story-teller-local-packer" source and emit deterministic generation notes instead of fallback disclaimers,
- Updated SKILL.md description and runtime notes to document the shift from Repomix-first with fallbacks to single local packing path,
- Updated eval contract (eval 6) to verify that the runner no longer requires Node/npm, Repomix, or public packing services and recognizes the C# packer as the primary deterministic strategy,
- Added `.vs` to `.gitignore` to exclude Visual Studio settings folder,
- Updated README.md to reflect deterministic local file packing with `git ls-files` instead of external packing dependencies,
- Renamed `git-story-teller` skill to `git-repo-digest` across all references, README, and installation instructions,
- Renamed runner script from `scripts/story.cs` to `scripts/digest.cs` to align with the new skill name,
- Updated all SKILL.md terminology from "story"/"storyteller"/"target stories" to "digest"/"repo-digest"/"package digests",
- Updated eval contracts to reference "digest" generation and package digest workflows instead of story generation,
- Updated README.md table, install examples, and "Why git-repo-digest?" section to reflect the renamed skill and digest-focused narrative,
- Clarified `git-repo-digest` test project discovery to use Codebelt conventions: source projects from `src/`, owned tests from `test/`, matching `.Tests` or `.FunctionalTests` suffixes, avoiding generic `tests/` roots or broader suffix variants,
- Updated `git-repo-digest` README description and "Why" section to document Codebelt-shaped include patterns and Codebelt test ownership strategy,
- Corrected `git-repo-digest` bad output characteristics to reference a separate `.NET project` instead of legacy `ContentSync` terminology,
- Added context index chunk label inference to `git-repo-digest` context index generation, replacing `(none)` placeholders with deterministic inferred labels based on packed file paths,
- Implemented `BuildInferredChunkHeading()` and `ClassifyPackedFilePath()` in `digest.cs` to assign meaningful labels such as Source Code, Test Coverage, NuGet Documentation, Project Metadata, and Documentation based on chunk file composition,
- Added eval 12 to validate deterministic chunk label assignment for headingless packed-content chunks, ensuring agents can navigate large evidence sets with meaningful descriptions.

### Removed

- Repomix integration and all fallback-detection logic from `story.cs`,
- HTTP-based communication with the public Repomix web API,
- Node/npm executable resolution and `npx` invocation for `repomix` command execution,
- Optional Repomix token counts, Secretlint checks, and compression features from the packer output.

## [0.4.1] - 2026-05-04

This is a minor release focused on strengthening `git-story-teller` with complete-read grounding rules, optional subagent delegation, evidence-based language validation, and enhanced deterministic output artifacts, plus clarifying `git-visual-squash-summary` emoji-first output conventions with explicit lowercase-start guidance. The `git-story-teller` skill now enforces that agents read full context and target stories as primary sources, supports delegation of independent target contexts to subagents, and provides tooling to detect and prevent unmeasured frequency or behavior claims without source evidence. The `git-visual-squash-summary` skill clarifies its emoji-first output rule to start descriptions lowercase after the emoji unless a leading technical identifier requires original casing.

### Added

- Complete-read grounding rules in `git-story-teller` requiring agents to fully inspect target contexts and overview sources, with explicit guidance on using chunk indices and range reads to handle truncated output,
- Optional subagent strategy in `git-story-teller` for delegating independent target contexts to isolated subagents, reducing prompt budget contention while maintaining strict grounding requirements,
- Evidence-based language validation patterns and regex detection in `git-story-teller` to distinguish structural facts from unmeasured behavior claims, with explicit guidance on conditional language like "if you only need X, aggregate adds Y" instead of "most common" or "developers often" without evidence,
- Public API summary generation in `story.cs` to help agents orient around consumer-facing types, inheritance chains, and key members before reading raw source,
- Engineering signal map in `story.cs` highlighting source-backed validation guards, lifecycle callbacks, factories, hosting styles, and test evidence for narrative-driven explanations instead of mechanical API lists,
- Conservative test ownership mapping in `story.cs` preferring dedicated test projects with matching names over downstream package tests, only using direct references as fallback, and leaving Test path undiscovered when no unambiguous match exists,
- Chunked context navigation in `story.cs` with `*.context.index.md` and ordered `*.context.chunks/*.md` files alongside full contexts for robust reading even when tools cap single-file output,
- Explicit lowercase-start guidance in `git-visual-squash-summary` for emoji-first output, clarifying that descriptions should start lowercase unless a leading technical identifier requires original casing,
- Eval test coverage for `git-visual-squash-summary` lowercase-start rule including preservation of case-sensitive identifiers and distinction from conventional-commit prefixes.

### Changed

- Refined `git-story-teller` SKILL.md with explicit complete-read contract, mandatory target-story sourcing for overview phase, subagent orchestration patterns, and conservative test mapping rules,
- Enhanced `story.cs` to emit complete context files, public API summaries, engineering signal maps, conservative test ownership logic, context indexes, and ordered chunk files for improved agent navigation and grounding,
- Updated README description and "Why git-story-teller?" section to document full output artifacts, public-API-first orientation, engineering signals, conservative test mapping, chunked navigation, and complete-read grounding,
- Updated README description and "Why git-visual-squash-summary?" section to clarify lowercase-start rule and technical identifier preservation in emoji-first output,
- Expanded `git-visual-squash-summary` SKILL.md formatting rules and good/bad characteristics sections with explicit lowercase-start guidance and case-sensitive identifier handling,
- Expanded AGENTS.md with four-way skill sync guidance including Gemini Antigravity install location and folder-name requirements,
- Refined eval contracts for complete-read patterns, subagent coordination, evidence-based prose, target-story-sourced overview synthesis, conservative test ownership mapping, and emoji-first lowercase output conventions.

### Fixed

- Clarified validator and documentation alignment to enforce complete-read requirements, evidence-based language rules, and target-story sourcing for overview workflows,
- Refined conservative test project matching to use exact suffix matching instead of stripping, preventing false positives when project names contain partial test-suffix overlap,
- Updated eval 11 expectations to clarify handling of dedicated test projects with explicit "Tests" suffix patterns,
- Standardized `git-visual-squash-summary` output guidance across SKILL.md, references/commit-language.md, and eval contracts to enforce consistent lowercase-start and technical-identifier preservation rules.

## [0.4.0] - 2026-05-03

This is a minor release focused on deterministic repository story generation and foundational agent guidelines. It introduces a new `git-story-teller` skill with a bundled .NET context extractor, enhanced bot workspace management, and Karpathy programming principles for LLM agents.

### Added

- `git-story-teller` skill that reads a repository URL and generates a deterministic story overview and per-package target stories from grounded evidence,
- Bundled C# context packer (`scripts/story.cs`) that clones repositories, discovers package targets, extracts grounded evidence via Repomix, and stages deterministic fixtures for story generation,
- Karpathy rules in `AGENTS.md` for LLM-driven coding: think before implementing, favor simplicity, make surgical changes, and execute goal-driven with clear verification criteria,
- `.bot/` workspace pattern to `.gitignore` for local agentic workspaces and ephemeral state.

### Changed

- Updated README to document `git-story-teller` installation, usage, and bundled C# runner approach,
- Implemented Repomix web API and .NET packer fallbacks in `git-story-teller` for robust context extraction when network or CLI tools are unavailable.

## [0.3.4] - 2026-04-24

This is a patch release that hardens the .NET scaffold guidance around hidden asset recovery and makes `git-keep-a-changelog` safer in yolo/auto mode. Incomplete `npx skills add` installs now pivot immediately to an upstream restore path driven by the shared asset manifest, while the changelog skill treats yolo/auto as an explicit full-autonomy mode instead of asking for scope confirmation.

### Changed

- Clarified `dotnet-new-app-slnx` and `dotnet-new-lib-slnx` so missing required or dot-prefixed files in an installed skill copy immediately trigger the manifest-driven restore path from upstream before generation continues,
- Aligned the app and library variant references, `AGENTS.md`, and `README.md` with the same hidden-asset recovery rule so incomplete `npx skills add` copies get repaired consistently across the repo,
- Expanded `git-keep-a-changelog` with an explicit yolo/auto mode that skips the pending-change confirmation gate and folds staged, unstaged, and untracked worktree changes into the draft automatically.

### Fixed

- Tightened `scripts/validate-skill-templates.ps1` so it now asserts the shared hidden-asset recovery wording in both scaffold references, keeping the validator synchronized with the documented install-fallback behavior,
- Added validator coverage for the new manifest-driven restore guidance and the yolo/auto changelog bypass contract.

## [0.3.3] - 2026-03-25

This is a patch release focused on strengthening all git workflow skills with concrete eval contracts, enhanced validator enforcement, and comprehensive documentation alignment across the skill suite. Evaluations now cover semantic intent classification, emoji/prefix consistency, bot identity handling, and cross-runner compatibility. The pending-worktree confirmation checkpoint in `git-keep-a-changelog` is now explicitly mandatory for concrete releases, with documentation and validator enforcement to prevent bypass. Compare-link footer maintenance is now explicitly required for both changelog create and update paths, with validator assertions and eval coverage.

### Changed

- Tightened `git-visual-commits` classification and grouping guidance so same-round edits do not collapse into one umbrella commit and release-adjacent work is split by purpose and audience,
- Clarified `git-visual-commits` prefix behavior to default to emoji-first subjects with no prefix, and only allow emoji plus conventional-commit prefix combos when the user explicitly requests that form,
- Hardened `git-visual-commits` bot-commit execution guidance to prefer direct git paths, fail fast when wrapper tools cannot honor aliases, and recover conservatively after wrong-author attempts,
- Refined `git-visual-commits` and `git-visual-squash-summary` skill descriptions and critical rules for consistency and clarity around semantic intent, identity modes, and reference documentation,
- Reorganized `git-visual-commits`, `git-visual-squash-summary`, and `git-keep-a-changelog` skills with explicit workflow steps, clarified parameter forms, and synchronized emoji/prefix reference contract,
- Enhanced `skill-creator-agnostic` for eval directory structure, Codex CLI Windows benchmarking, and runner-agnostic parity validation,
- Clarified `git-keep-a-changelog` pending-worktree confirmation gate as mandatory for concrete releases with new "Mandatory Checkpoints" and "User Intent vs. Mandatory Gates" sections that distinguish between optional scope refinements and required safety checkpoints,
- Strengthened `git-keep-a-changelog` compare-link footer rules to explicitly document insertion, verification, and repair on every edit path.

### Fixed

- Extended `validate-skill-templates.ps1` to enforce release-adjacent grouping rules, direct git execution guidance, fail-fast tool-path checks, non-destructive recovery rules, refined prefix behavior, and commit-language consistency across all git skills,
- Updated the README skill summary so the published repo guidance reflects stronger semantic grouping, direct bot-path execution, conservative commit-repair workflow, clarified prefix defaults, and updated skill entry documentation,
- Added concrete eval contracts with test cases for all git workflow skills: `git-visual-commits` (six tests), `git-visual-squash-summary` (five tests), and `git-keep-a-changelog` (six tests, including pending-worktree gate bypass validation), covering plan review, identity handling, emoji/prefix preservation, SemVer classification, prose wrapping, and consistency validation,
- Added per-skill eval coverage for `markdown-illustrator` and strengthened `skill-creator-agnostic` with benchmark contract reference and Windows PowerShell benchmarking guidance,
- Hardened skill-template validators to enforce the mandatory pending-worktree gate documentation in `git-keep-a-changelog`, requiring SKILL.md sections on mandatory checkpoints, FORMS.md gate emphasis, and evals.json test expectations for gate enforcement,
- Extended validator assertions for `git-keep-a-changelog` to enforce compare-link footer documentation and require eval test case for missing-footer insertion behavior.

## [0.3.2] - 2026-03-23

This is a minor release introducing the markdown-illustrator skill for visualization-first document analysis, with expanded repository branding, comprehensive skill documentation, and foundational eval fixture file infrastructure across the skill suite.

### Added

- `markdown-illustrator` skill that reads markdown files and generates a document-wide Visual Brief plus one compiled diffusion-ready prompt, with zero follow-up questions and inferred visual strategy defaults (hero-focused cinematic editorial by default, steerable toward whiteboard, blackboard, isometric, or blueprint styles),
- Hero image assets for repository branding at `/assets/hero.jpg` and for individual skills (`trunk-first-repo/assets/hero.jpg`),
- Optional `files` array support in eval infrastructure (`evals/evals.json`) to stage skill-relative fixture paths into temporary eval workspaces for both `with_skill` and `without_skill` runs,
- Eval fixtures for `markdown-illustrator` with real-world examples (microservices architecture, product launch, transformers explanation),
- Benchmark contract reference documentation in `skill-creator-agnostic` with fixture guidance patterns.

### Changed

- Enhanced README with markdown-illustrator installation snippet and comprehensive "Why markdown-illustrator?" section explaining visual-brief anchoring, inferred defaults, good trigger examples, and reference visual directions for users,
- Extended AGENTS.md with detailed eval fixture file documentation, explaining the optional `files` property and fixture staging workflow for skill evaluation,
- Updated CONTRIBUTING.md with eval fixture guidance and temp-workspace isolation setup instructions,
- Improved validation script (`validate-skill-templates.ps1`) to enforce fixture file path checks and consistency across skills,
- Applied fixture guidance pattern to `skill-creator-agnostic` with benchmark contract examples and reference documentation.

## [0.3.1] - 2026-03-19

This is a patch release introducing three new NuGet-focused skills and runner-agnostic benchmark tooling, with enhanced release automation, comprehensive documentation standardization, and skill refinements.

### Added

- `git-nuget-release-notes` skill that creates or updates per-package `.nuget/{ProjectName}/PackageReleaseNotes.txt` files from git history for .NET repositories, with per-skill evals and extracted package release-notes format reference,
- `git-nuget-readme` skill that writes package-facing NuGet READMEs from actual project metadata, git history, and source-backed capability cues, with per-skill evals and README blueprint reference,
- `skill-creator-agnostic` skill that adds runner-agnostic guardrails on top of Anthropic's skill-creator for creating, modifying, and benchmarking skills across Codex, GitHub Copilot, Opus, and similar agents, with enforced temp-workspace isolation and valid benchmark layout.

### Changed

- Enhanced `git-keep-a-changelog` with explicit release-intent trigger words ("finalize", "ready to release", "rtr", "release") that automatically extract and use versions from branch names, streamlining release finalization without manual version input,
- Tightened `git-visual-commits` commit body repair checks to treat short prose bodies wrapped mid-sentence as verification failures that must be repaired before success is reported, with targeted eval coverage,
- Clarified that unscoped `git bot commit` requests apply to the entire worktree unless the user explicitly narrows scope, with eval coverage ensuring yolo mode still groups the full diff,
- Standardized documentation across AGENTS.md, CONTRIBUTING.md, and README.md to explicitly instruct users to resolve the installed Anthropic skill-creator path (typically under `~/.agents/skills/skill-creator/` or `~/.claude/skills/skill-creator/`) before running benchmark and review tools,
- Updated benchmark layout specification from `eval-N` pattern to `iteration-N/eval-name/{config}/run-N/` for clarity and consistency, with PowerShell resolver logic that probes both skill-creator install locations,
- Normalized line wrapping and formatting across all SKILL.md, FORMS.md, and references/ files for improved readability and consistent presentation, removing extra blank lines and compacting multi-line YAML descriptions,
- Normalized line wrapping in shared asset templates including .github/copilot-instructions.md, asset CHANGELOG.md bootstrap files, and package documentation templates,
- Refreshed README catalog to reflect the current skill set and commit-behavior guidance, with updated benchmark and eval workflow documentation.

## [0.3.0] - 2026-03-17

This is a minor release that introduces two complementary git workflow skills, extracts a shared commit-language reference, and backs the whole skill suite with pull-request validation plus stricter skill metadata checks.

### Added

- `git-visual-squash-summary` skill that turns a noisy commit stack into grouped summary lines — preserving distinct high-signal efforts, merging overlapping commits, and dropping low-signal noise — without mutating git state,
- `git-keep-a-changelog` skill that creates or updates `CHANGELOG.md` directly from the current branch, reads full commit message bodies for context, infers release headings from branch version hints, and writes a required SemVer-aware release highlight with natural prose,
- GitHub Actions workflow that runs `validate-skill-templates.ps1` on pull requests as the merge safety net,
- Per-skill `evals/evals.json` coverage for `git-visual-squash-summary` and `git-keep-a-changelog`.

### Changed

- Extracted the shared commit-language guidance into `references/commit-language.md`, used by both `git-visual-commits` and `git-visual-squash-summary`, so prefix, emoji, and wording rules have one maintained source,
- Tightened git skill metadata so frontmatter descriptions stay within the repo limit and `git-visual-commits` points directly at `references/commit-language.md` instead of stale in-file “below” references,
- Tightened `git-visual-commits` grouping rules to classify new repo capabilities, existing-skill refactors, and shared-reference sync as separate intents, with eval coverage for mixed-diff cases,
- Hardened `validate-skill-templates.ps1` with UTF-8 and BOM handling, grouped squash summary rule checks, changelog formatting enforcement, repo-wide frontmatter description-length enforcement, and consistent behavior across Windows PowerShell and CI,
- Updated `CONTRIBUTING.md` to explain the local-first validation workflow: run the script locally for fast feedback while GitHub Actions reruns the same checks as the safety net.

## [0.2.0] - 2026-03-16

### Added

- Added per-skill `evals/evals.json` coverage across the repo, including deterministic validation for scaffold behavior and skill contracts.
- Expanded `dotnet-new-app-slnx` with explicit web-family variants for Empty Web, Web API, MVC, and Web App / Razor scaffolds.
- Introduced a NuGet-backed app package resolver so generated `Directory.Packages.props` files use current compatible versions.

### Changed

- Hardened the .NET app and library scaffold skills around required outputs, current-folder generation, supported TFM choices, and clearer usage guidance.
- Tightened repo documentation and local skill-sync guidance so README, policy, and install expectations stay aligned.
- Strengthened `git-visual-commits` with identity lock, `yolo` guardrails, post-commit verification, and clearer umbrella-commit rejection rules.

### Fixed

- Improved scaffold fidelity so generated assets stay complete, shared files remain synchronized, and emitted app templates are validation- and compile-ready.

## [0.1.0] - 2026-03-15

### Added

- Launched the initial skill suite with `git-visual-commits`, `trunk-first-repo`, `dotnet-strong-name-signing`, `dotnet-new-lib-slnx`, and `dotnet-new-app-slnx`.
- Added repo governance and contributor guidance, including the initial `README`, `CONTRIBUTING`, `AGENTS.md`, license, and ignore rules.
- Added shared scaffold assets for CI, packaging, documentation, benchmarking, and TFM-aware test environments for the .NET skills.

### Changed

- Split the original combined .NET scaffolder into dedicated app and library skills with clearer scope boundaries and lower-friction prompts.
- Refined scaffold defaults to derive more metadata from repo state, official .NET support data, and current package feeds instead of stale hardcoded values.
- Evolved `git-visual-commits` from a basic commit helper into an opinionated workflow with reviewable commit plans, collaborative attribution modes, richer gitmoji coverage, and body-by-default support.

### Fixed

- Improved scaffold fidelity with hidden `.bot` asset preservation, explicit UTF-8 and BOM handling, and checks aimed at preventing mojibake or incomplete generated output.

[0.19.0]: https://github.com/codebeltnet/agentic/compare/v0.18.0...v0.19.0
[0.18.0]: https://github.com/codebeltnet/agentic/compare/v0.17.2...v0.18.0
[0.17.2]: https://github.com/codebeltnet/agentic/compare/v0.17.1...v0.17.2
[0.17.1]: https://github.com/codebeltnet/agentic/compare/v0.17.0...v0.17.1
[0.17.0]: https://github.com/codebeltnet/agentic/compare/v0.16.1...v0.17.0
[0.16.1]: https://github.com/codebeltnet/agentic/compare/v0.16.0...v0.16.1
[0.16.0]: https://github.com/codebeltnet/agentic/compare/v0.15.0...v0.16.0
[0.15.0]: https://github.com/codebeltnet/agentic/compare/v0.14.0...v0.15.0
[0.14.0]: https://github.com/codebeltnet/agentic/compare/v0.13.3...v0.14.0
[0.13.3]: https://github.com/codebeltnet/agentic/compare/v0.13.2...v0.13.3
[0.13.2]: https://github.com/codebeltnet/agentic/compare/v0.13.1...v0.13.2
[0.13.1]: https://github.com/codebeltnet/agentic/compare/v0.13.0...v0.13.1
[0.13.0]: https://github.com/codebeltnet/agentic/compare/v0.12.1...v0.13.0
[0.12.1]: https://github.com/codebeltnet/agentic/compare/v0.12.0...v0.12.1
[0.12.0]: https://github.com/codebeltnet/agentic/compare/v0.11.2...v0.12.0
[0.11.2]: https://github.com/codebeltnet/agentic/compare/v0.11.1...v0.11.2
[0.11.1]: https://github.com/codebeltnet/agentic/compare/v0.11.0...v0.11.1
[0.11.0]: https://github.com/codebeltnet/agentic/compare/v0.10.1...v0.11.0
[0.10.1]: https://github.com/codebeltnet/agentic/compare/v0.10.0...v0.10.1
[0.10.0]: https://github.com/codebeltnet/agentic/compare/v0.9.1...v0.10.0
[0.9.1]: https://github.com/codebeltnet/agentic/compare/v0.9.0...v0.9.1
[0.9.0]: https://github.com/codebeltnet/agentic/compare/v0.8.2...v0.9.0
[0.8.2]: https://github.com/codebeltnet/agentic/compare/v0.8.1...v0.8.2
[0.8.1]: https://github.com/codebeltnet/agentic/compare/v0.8.0...v0.8.1
[0.8.0]: https://github.com/codebeltnet/agentic/compare/v0.7.5...v0.8.0
[0.7.5]: https://github.com/codebeltnet/agentic/compare/v0.7.4...v0.7.5
[0.7.4]: https://github.com/codebeltnet/agentic/compare/v0.7.3...v0.7.4
[0.7.3]: https://github.com/codebeltnet/agentic/compare/v0.7.2...v0.7.3
[0.7.2]: https://github.com/codebeltnet/agentic/compare/v0.7.1...v0.7.2
[0.7.1]: https://github.com/codebeltnet/agentic/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/codebeltnet/agentic/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/codebeltnet/agentic/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/codebeltnet/agentic/compare/v0.4.6...v0.5.0
[0.4.6]: https://github.com/codebeltnet/agentic/compare/v0.4.5...v0.4.6
[0.4.5]: https://github.com/codebeltnet/agentic/compare/v0.4.4...v0.4.5
[0.4.4]: https://github.com/codebeltnet/agentic/compare/v0.4.3...v0.4.4
[0.4.3]: https://github.com/codebeltnet/agentic/compare/v0.4.2...v0.4.3
[0.4.2]: https://github.com/codebeltnet/agentic/compare/v0.4.1...v0.4.2
[0.4.1]: https://github.com/codebeltnet/agentic/compare/v0.4.0...v0.4.1
[0.4.0]: https://github.com/codebeltnet/agentic/compare/v0.3.4...v0.4.0
[0.3.4]: https://github.com/codebeltnet/agentic/compare/v0.3.3...v0.3.4
[0.3.3]: https://github.com/codebeltnet/agentic/compare/v0.3.2...v0.3.3
[0.3.2]: https://github.com/codebeltnet/agentic/compare/v0.3.1...v0.3.2
[0.3.1]: https://github.com/codebeltnet/agentic/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/codebeltnet/agentic/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/codebeltnet/agentic/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/codebeltnet/agentic/compare/7eaf364...v0.1.0
