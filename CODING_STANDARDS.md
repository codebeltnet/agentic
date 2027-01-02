# Coding Standards

Task-specific engineering standards for this repository. [AGENTS.md](AGENTS.md) holds the safeguards that apply to every task and points to the section to read before each kind of work. Read the section you need, not the whole file.

## Repository tooling

Read before writing or changing a validator, generator, verifier, audit or update runner, test driver, CI logic, packaged CLI capability or any other first-party executable, here or in a distributed skill.

These standards apply to every first-party executable in this repository and in its distributed skills: validators, generators, verifiers, audit and update runners, test drivers, CI logic and other bundled tools. They are permanent requirements.

### .NET first

- First-party executable automation is implemented in C# on .NET. Do not add new PowerShell or Python implementations; the existing ones are being migrated.
- Distributed skill tools are capabilities of one NuGet-packaged .NET tool, `Codebelt.Agentic.Cli` (`src/Codebelt.Agentic.Cli`), which skills run versionlessly as `dnx Codebelt.Agentic.Cli --yes -- <capability> [arguments]`. The Templates suite rejects hardcoded version pins and any other invocation form; the `--` keeps capability options away from `dnx` itself. Document `dnx`, not `dotnet dnx`: from the 10.0.400 SDK on, `dnx` runs the newest installed SDK whatever a consumer `global.json` pins, while `dotnet dnx` obeys the pin and fails when it selects an SDK older than 10. Every skill invoking the CLI, including through a reference, carries `references/sdk-launcher.md` stamped from the single source `AgenticCliVersion.LauncherReference` (launcher, acquisition and [recovery](#cli-version-recovery)) by `dotnet run --project tooling/Agentic.Tooling -c Release -- stamp-launcher-guidance`, and its SKILL.md points to that file once, in its own wording, so independent installs retain the fallback; after changing the guidance, run the stamp command and commit the result, and the Templates suite rejects a SKILL.md that does not name the reference, an inline copy of the guidance or a stale reference. The fallback mirrors the SDK launcher without changing directories or passing arguments through cmd.exe. If a consumer repository explicitly pins `codebelt.agentic.cli` in `.config/dotnet-tools.json`, native versionless `dnx` honors that repository-local manifest pin. Downstream consumers must use the published capability contract; any requirement to retrieve and execute internal source files from another repository constitutes an architectural exception that must be explicitly surfaced, justified and approved before adoption. Repository infrastructure lives in `tooling/` and its tests in `test/`, built through the root `Agentic.slnx` with central package management and the Codebelt test conventions (see [Product Layout and Lifecycle](#product-layout-and-lifecycle)).
- Agentic's own tools target .NET 10 (LTS) and roll forward to newer major runtimes, so that a machine with only .NET 11 (STS) can run them: file-based apps declare `#:property TargetFramework=net10.0` together with `#:property RollForward=Major`, and `Directory.Build.props` sets `RollForward`. This governs Agentic's tooling only; it never narrows the target frameworks of projects that skills create or modify.
- Code that several skills need follows [DRY by design](#dry-by-design).
- Exceptions are explicit and recorded: unmodified third-party code such as Anthropic's `skill-creator` and its runtime dependencies, browser-native JavaScript, minimal platform-required command sequences and declarative configuration, the POSIX shell script of `git-worktree-hardlink`, which Git runs as a hook without .NET or the skill (`ToolingLanguagePolicy.PlatformRequiredScripts`), and historical evaluation packages, which keep the toolchain they were prepared with.

### DRY by design

DRY by design is a permanent engineering requirement, alongside SOLID, the Framework Design Guidelines, Performance by Design, Observable by Default and Fast Tests by Design. Each shared responsibility has one authoritative implementation. Duplicated knowledge is a defect, and moving a responsibility to C# never means writing it a second time.

- **Inspect before adding.** Before you write a process runner, progress reporter, argument parser, path-containment or private-cache check, atomic write, test fixture or test driver, find the existing implementation and use it. Prefer the BCL and established Codebelt packages to first-party code.
- **The shared implementations.**
  - Skill tools, compiled once into `Codebelt.Agentic.Cli`: `ProgressWriter` and `ProgressFile` cover progress, heartbeats, snapshots, terminal states and the `--progress-file` rule. `CommandArguments` is the command-line grammar. `GitProcess` handles child processes, output capture, timeouts and descendants. `windows-owned-process.cs` owns process trees on Windows. `BranchComparisonReader`, behind the `inspect-branch` capability, decides what an ordinary branch contributes and reads its diff; skills consume it instead of describing merge-base rules in prose, while release scopes, hosted pull requests and worktree integration keep their own rules. `ChangedFile` parses every Git file inventory. `ExecutableResolver` and `PrivateCacheDirectory` complete the set.
  - Repository tooling: `ChildProcess`, `FileBasedAppBuild` and `run-parallel`.
  - Tests: `BuiltSkillApp`, `SkillScript`, `FeedServer`, `TempDirectory` and the `agentic-fake-process` executable.
- **Packaged, not vendored.** Every distributed skill capability lives once in `Codebelt.Agentic.Cli`. The remaining internal file-based apps (`tooling/eval-runners/` and skill eval fixtures) still vendor helpers from one canonical source where needed. The source is registered in `VendoredSourceValidation` and checked for drift deterministically. Edit the canonical file and propagate it; never edit a copy.
- **Consolidate what is shared, nothing more.**
  - Consolidate only a responsibility that more than one tool demonstrably needs.
  - Keep a rule that only one skill needs, such as an extra protected path or an exit code, beside the shared call. Do not widen the shared API for a single consumer.
  - Do not build a universal abstraction over unrelated responsibilities, or a framework ahead of its consumers.
  - Add a dependency only with concrete justification. Prefer subtraction to addition.
- **Verify behavior, not text.**
  - Tests and validators assert observable behavior and meaningful structural, executable, metadata, authorization, and security contracts. They never pin exact human-readable prose, README wording, documentation headings, table formatting, starter-page wording, implementation details, wiring that the build already proves, or the presence of a test file.
  - A skill's structural contracts live in `SkillContractsValidation`, its deterministic behavioral tests in xUnit tests under `test/`, and its metadata in `validate-metadata`. A check belongs in exactly one of them.
- **Justified duplication is recorded.** Keep duplication only for a concrete reason, stated where it lives. For example, standalone eval runner entry points stay file-based apps so prepared evaluation packages remain self-contained and portable.

### Process lifecycle

- Own the whole process tree. On Windows, create the child suspended and assign it to a Job Object before it runs (`src/Codebelt.Agentic.Cli/Execution/windows-owned-process.cs`); elsewhere, kill it as a tree. Timeouts and cancellation terminate the whole tree, and a timeout is a failure, never a pass.
- Recorded exception: on Windows that file serializes its starts with the .NET runtime's private `Process.Start` lock, so a concurrently started process cannot inherit an owned child's pipe ends. It is the only dependency on private runtime members, verified for .NET 10 and .NET 11 by `WindowsOwnedProcessTest`, and a runtime without the lock is refused rather than started unserialized. Supported process APIs replace it after v0.14.0.
- Recorded limitation, accepted for v0.14.0: outside Windows no process ownership is established. A timeout or cancellation kills the root and the descendants it still parents; a descendant that has re-parented away is reported only while it holds the output pipes and cannot be found or killed. The vendored `GitProcess` and the DocFX run-action processes also start the root through `setsid` when it is available and signal and await that session's process group, which still misses a descendant that leaves the group and does not exist where `setsid` is absent, such as macOS. Unix runs are reported as `process-tree`, never as process-group or job ownership. Separately, the DocFX tool's own `dotnet`, `git`, `pwsh` and `gh` launches (`DocfxProcessRunner`) use no Job Object on Windows either; they kill the reachable tree on timeout.
- Drain stdout and stderr concurrently, bound the wait for the pipes after the process exits, and report descendants that outlive it.
- Give each run its own temporary directory, keep diagnostics when an operation fails, and report a deterministic terminal state.

### Host environment integrity

**Host environment integrity:** Agentic-managed automation, validation, evaluation and measurement must never implicitly mutate persistent User or Machine environment variables. Temporary executable paths and SDK configuration belong to the process environment.

- Prevent the mutation rather than repairing it afterward. Cleaning up existing pollution, such as stale `PATH` entries, is a separate operation that needs explicit authorization.
- A .NET SDK first run, which every fresh `DOTNET_CLI_HOME` triggers, adds its global tool directory to the persistent user `PATH` unless `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH` is `false`. `ChildProcess` and the eval runners' `OwnedProcessHandle` force that value through `RunnerEnvironment.ProtectHostEnvironment` after the environment is cleared, filtered and merged, so start Agentic-managed processes through them.
- `HostEnvironmentIntegrityTest` drives real SDK first runs through those launchers with the variable absent, `true` and `false`, and on Windows proves the persistent User and Machine `PATH` unchanged. It runs in the mandatory Windows CI job.
- `dnx` installs nothing: it caches the package in the NuGet global packages folder and registers no global or local tool. `AgenticCliPackageTest` proves this with an isolated CLI home, NuGet configuration and package cache, and checks the persistent `PATH`. The contributor package lifecycle changes only the contributor feed and its own package's cache entry; `ContributorPackageTest` covers it against an isolated feed, cache and official source.
- Reproduce a suspected host mutation destructively only in a disposable environment, never in a maintainer's normal user profile.

### Observability

Every potentially long-running operation reports what it is doing, truthfully, while it runs.

- **Streams.** stdout carries only the established machine-readable result (`--json`, `--summary-json`, a result path). Progress, heartbeats and diagnostics go to stderr as append-only plain text, flushed promptly, without cursor movement, colour or other ANSI sequences.
- **Shape.** A `[START]` line as soon as the tool's own code runs, naming the operation and its scope; `[PROGRESS]` lines with known totals and completed, failed and active counts; a terminal `[COMPLETE]` or `[FAILED]` line with duration and the relevant diagnostics. Every line carries the elapsed time.
- **Heartbeats.** When no substantive event has occurred, a `[HEARTBEAT]` line about every 10 seconds (configurable) names the active work and its elapsed time. Heartbeats run on a timer, not on work-item completion, so a long silent build still produces them. A heartbeat states liveness, not progress, and never implies that work advanced.
- **Honesty.** Never fabricate percentages or completion estimates, and never print credentials or secrets.
- **Hosts that buffer output.** When asked with `--progress-file`, a long-running tool also writes a small JSON progress file, atomically: correlated to the operation (operation id and process id), with the time after which a `running` snapshot counts as stale, and a truthful terminal state once the outcome is known. It writes no snapshot that nobody requested, unless the file is part of the command's documented output, such as `progress.json` in a `validate-local`, `run-parallel` or `measure` output directory.
- **Options.** `--quiet` reduces stderr to warnings and the terminal line; `--no-heartbeat` turns heartbeats off. Neither changes stdout.
- Observability works out of the box: no daemon, server, database, collector or subscription.

### Performance and concurrency

- **Resource Efficiency and Balanced Parallelism.** Treat balanced resource utilization as a universal engineering requirement across servers, workstations, virtual machines, containers, CI runners, and agent-hosted execution—applying equally to production code, libraries, CLI tooling, test infrastructure, and automation. Do not introduce workstation-specific execution modes or special cases.
  - Remove unnecessary work before parallelizing what remains.
  - Distribute parallel workloads efficiently across available processing resources, avoiding sustained saturation of individual processors while other suitable processing capacity remains available.
  - Preserve reasonable resource headroom for competing workloads and accept modest increases in execution time when they materially improve resource efficiency, latency stability, and coexistence with other workloads.
  - Apply this by default on every entry point: a complete run, one suite, one filtered test class and a directly started test host get the same governance without a caller calculating, exporting or remembering anything.
  - Prefer smooth, sustained throughput over aggressive utilization that introduces run-queue congestion, excessive process creation/termination fanout, contention, starvation, or latency spikes.
- Run independent work items with bounded concurrency: hardware-adaptive defaults derived from effective available processor capacity, available memory and active workloads, configurable (for example `--max-parallel`), and conservative, separate limits for heavy shared resources such as Docker or external APIs. Choose defaults from measurements without hardcoded machine-specific ceilings; more parallelism is not automatically faster.
- **Separate processor visibility from concurrency.** Preserve native .NET runtime resource detection (`Environment.ProcessorCount`, `GC.GetGCMemoryInfo()`) and respect any externally supplied runtime configuration (including container limits or caller-set `DOTNET_PROCESSOR_COUNT`). Do not set `DOTNET_PROCESSOR_COUNT` indiscriminately to throttle a child process: artificially lowering visible processors also shrinks the .NET ThreadPool minimum threads, GC heaps, and Roslyn/MSBuild capacity, causing thread-pool starvation and slower wall-clock execution even when workload concurrency is identical. Bound test collection parallelism explicitly at the test runner layer (for example xUnit `--max-threads` via Microsoft.Testing.Platform) instead.
- **Coordinate nested parallelism and budget from deterministic capacity.** Outer suite scheduling, inner test-collection parallelism, and per-test or per-tool child-process fanout share the same host, so one layer owns suite concurrency and delegates collection parallelism (`--max-threads`) without multiplying independent budgets across layers. Derive budgets from deterministic host capacity (`Environment.ProcessorCount` and `GC.GetGCMemoryInfo().TotalAvailableMemoryBytes`, which reflect container and runtime limits rather than volatile instantaneous free RAM) and active workloads, reserving headroom for nested child processes (`dotnet`, `pwsh`, `git`, `docfx`, MSBuild) and competing workloads without oversubscribing small hosts (1–8 logical processors) or capping large hosts (32–64+ logical processors). Keep concurrency logic architecture-neutral across Intel, AMD, ARM64 and homogeneous or heterogeneous topologies; never add vendor-specific detection, processor affinity masks or priority elevation. `ResourceBudget` is the one source of these defaults for repository tooling and test hosts; take a limit from it instead of calculating another.
- **Separate concurrency from operating-system scheduling.** A budget decides how many workers run, the operating system where they run. Windows ranks processes without a visible window low and may prefer efficient cores for them; how far it goes depends on the Windows version, the power configuration and the processor. On a hybrid processor it can confine a whole process tree to the efficiency cores at any concurrency. `BackgroundThrottling` (`src/Codebelt.Agentic.Cli/Execution/BackgroundThrottling.cs`) is the one implementation of the exemption and the only permitted scheduling control: it covers the process and its descendants while the process runs, changes no priority, affinity or power setting, and stands down for Windows energy saver and for a process that was put in efficiency mode. Applying it is a responsibility of executable startup, never of a command: the entry point of every first-party executable calls `BackgroundThrottling.Initialize` before it dispatches a command or starts a process, so a new command needs no scheduling code, registration or classification. Governed trees nest: each process takes back only the exemptions it gave, and an ancestor takes over what a nested one gives back. An unexpected failure is a `[WARN]` line on stderr and never fails the command. The only exclusions are the coverage controller in `test/Shared/TestHost.cs`, which must not load production assemblies before Coverlet instruments them and whose test process governs itself; the `Agentic.Tooling.Fake*` programs, which stand in for foreign programs whose treatment the tests observe; and eval fixtures and scaffold templates, which run without Agentic's code.
- **Use native asynchronous process and I/O waits rather than sync-over-async or polling.** Prefer `WaitForExitAsync`, event-driven pipe draining, timers and `Task.WhenAny` over sync-over-async (`.GetAwaiter().GetResult()`), `Thread.Sleep` polling loops, or indiscriminate `TaskCreationOptions.LongRunning` threads; retain dedicated synchronous pipe readers only where a blocking native pipe contract requires them.
- **Optimize for throughput and reliability, not CPU utilization alone.** High aggregate CPU utilization accompanied by per-core saturation, deep processor run queues, timeouts, excessive process bursts, or latency spikes is worse than balanced utilization with smooth, deterministic completion.
- Isolate per-worker temporary files and logs, aggregate results deterministically, and write shared outputs atomically (temporary file and rename), preserving the last good state on failure.

### File-based apps

A file-based app (`dotnet run --file <app>.cs`) evaluates the SDK, restore and MSBuild on every call. When the app is already built that costs a fraction of a second; the first build of a path costs seconds.

- Test code that invokes the same file-based app repeatedly builds it once and executes the built assembly. Use `FileBasedAppBuild` in `tooling/Agentic.Tooling` or its `agentic-tooling build-file-app` command. It caches the build artifact by source hash and SDK version under the user temp directory and defers to MSBuild's incremental build when it cannot determine all inputs. Every validation still executes.
- Independent work items inside a validation suite run through `agentic-tooling run-parallel` (bounded concurrency, Job Object ownership on Windows and process-tree termination elsewhere, per-item timeouts, logs and progress), not through PowerShell jobs or `ForEach-Object -Parallel`. A caller keeps only a minimal adapter that describes the items and reads `results.json`.
- Do not reintroduce per-call `dotnet run --file` in a deterministic suite. Measure the suite end to end before and after any change to how it invokes a file-based app.

### Measurement

Record a before and an after for every optimization, captured before the first edit, and report both. A change to how a tool executes is measured with the repository harness (`agentic-tooling measure` in `tooling/Agentic.Tooling`) on identical workloads, reporting the median, the range and the sample count. Other optimizations, such as pruning a skill's context load, record the metric they improve, such as word and byte counts. Investigate every material regression; a regression that cannot be explained needs explicit maintainer acceptance. Report maintainer-facing (test and CI) and consumer-facing results separately. For test suites, record cold and warm durations, test execution time apart from compilation and restore, process counts, the slowest tests or scenarios, total suite duration, and CI duration with its remaining timeout headroom. Be alert to environmental scheduling effects that can distort measurements (for example, on some Windows 11 hybrid-CPU hosts, Windows can keep hidden, minimized, or occluded console process trees on efficiency cores, slowing execution by 2x or more; Agentic executables and what they start are exempt; `dnx`, `dotnet run` and build servers that were already running are not); record host execution context and verify consistent conditions before attributing timing differences to code changes. Workload files and results of one investigation are working files (see [Scratch File Isolation](AGENTS.md#scratch-file-isolation)).

### Tests

Cover each tool's bounded parallel execution, cache reuse where it applies, clean stdout and append-only stderr progress, heartbeats, cancellation and timeout in its deterministic tests. Preserve the contracts being verified, not the mechanism an earlier test used to verify them.

### Fast tests by design

Test execution performance is a permanent engineering requirement, not an optional optimization. Migrating a test suite to another language never means reproducing its inefficient patterns there.

- Ordinary unit tests execute in milliseconds and normally complete within one second. Lightweight integration tests normally complete within a few seconds. A focused deterministic regression suite targets a few seconds of execution after compilation.
- A test that runs longer than 30 seconds needs a concrete justification based on the integration or end-to-end boundary it actually exercises. A slow test is engineering debt unless its cost is intrinsic to the behavior it verifies.
- These are engineering targets, not per-test stopwatch assertions. Measure test execution separately from compilation, restore, environment preparation and orchestration, and also measure the complete developer feedback loop (see [Measurement](#measurement)).
- A material test-performance regression is a blocking regression: correct it or obtain explicit maintainer acceptance. Never delete meaningful coverage, weaken assertions, hide slow tests or move required tests out of mandatory CI to get a green result. A genuine exception needs measured evidence and maintainer acceptance.
- **Be pragmatic about CI limits and transient errors.** CI runs on shared hosted runners. Transient errors and slow or degraded machines are normal there, and on GitHub they are frequent. They must never fail good code or hold up a delivery.
  - A time limit exists only to stop a run that hangs. It is not a performance target or a quality gate. Set a generous round number, such as 30 minutes where less than 12 are normal.
  - When a healthy but slow run reaches a limit, raise the limit right away, in the change at hand. That needs no separate pull request, restructured suite or further approval.
  - When a job fails for a transient reason, such as a download, network or runner problem, rerun it and carry on.
  - A test that fails, or a run that hangs again, is a real problem: find the cause. Slow tests are still corrected, but from measurements and not through a limit.

**Architecture.** Repository-maintained deterministic tests are conventional xUnit v3 projects on Microsoft.Testing.Platform that follow the Codebelt testing conventions, under `test/` in the root `Agentic.slnx`. Add another project only where isolation or a compilation boundary warrants it, and never build a bespoke regression driver, custom test loop, or custom runner where xUnit v3 and Microsoft.Testing.Platform already provide the capability.

- **Production assembly coverage integrity.** Reference actual production assemblies (`Codebelt.Agentic.Cli`, `Agentic.Tooling`) through `ProjectReference` and `InternalsVisibleTo` rather than compiling linked production `.cs` files into test assemblies or using `ReferenceOutputAssembly="false"`. Coverlet instruments referenced production assemblies directly, giving truthful OpenCover coverage for Codecov and SonarCloud without coverage exclusions or duplicated compilation.
- **In-process unit tests first, proportionate integration tests second.** Exercise deterministic business logic directly in-process with `[Fact]`, `[Theory]`, data sources, fixtures, and collections. Reserve out-of-process tests for behavior that genuinely needs a process boundary: CLI argument handling and exit codes, stdout/stderr contracts, process ownership, cancellation and timeout, runtime compatibility, real Git/external-tool integration, and representative end-to-end package/scaffold workflows. Tag out-of-process integration tests with `[Trait("Category", "Integration")]` so developers have a fast unit-test feedback loop (`dotnet run --project test/Agentic.Tooling.Tests -c Release -- --filter-not-trait Category=Integration`) while PR and release validation run the complete suite.
- **Single-pass standardized reporting.** When `AGENTIC_TEST_RESULTS` is set, one Microsoft.Testing.Platform test execution emits OpenCover (`--coverlet --coverlet-output-format opencover` via `Codebelt.Coverlet.MTP`), TRX (`--report-xunit-trx`), and JUnit XML (`--report-xunit-junit`) together, without duplicating test execution. OpenCover is the only format SonarCloud and Codecov receive: the suite fails unless the run wrote a non-empty OpenCover report, and CI uploads it in the `TestResults-*` artifacts that both services download, below a target framework directory such as `net10.0`. SonarCloud imports them with `coverage-mode: normalized`, which matches the paths of every host to the repository. Every test job reports coverage, whatever its host: run tests in CI through the shared `codebeltnet/jobs-dotnet-test` workflow, as the Windows and ARM64 jobs do, never through a hand-written `dotnet test` step. Only the validation suites that need their own setup run through `run-ci-suite`, which puts TRX and JUnit in separate `TestExecution-*` artifacts for download from GitHub Actions. A test may skip itself where a platform or capability is missing, but some CI job must run it: the quality gate compares the TRX reports of every test job with `agentic-tooling verify-test-execution` and names each test that was skipped and that no job ran. A missing or unusable report fails it, and a skip on the hosted Windows runner counts as not run.
- Classify a test by the boundary it actually verifies, not by the skill it belongs to; a skill's regression suite is not black-box integration testing as a whole.
- Repository tests run the built `agentic.dll` for representative black-box CLI coverage, from their own output directory: Coverlet instruments only that copy, and one started from `src/**/bin` reports no coverage. In addition, `AgenticCliPackageTest` runs the packed tool through `dnx` from an isolated package source, on the newest SDK and on .NET 10 through a pinned `dotnet dnx`. Never maintain a second production implementation for tests.

**Eliminate unnecessary work.**

- Do not launch an external process to test logic that can be invoked directly.
- Do not restore or build an application repeatedly within a test suite: build once and reuse the exact compiled artifact. Avoid repeated file-based app evaluation, SDK discovery, script compilation, temporary project creation and serialization round-trips.
- Avoid real network services when deterministic local fixtures are sufficient.
- Avoid arbitrary sleeps. Use synchronization primitives, controllable clocks, readiness signals and bounded waits; use real time only to test an actual timing or process-lifecycle boundary.
- Run independent tests and validation workloads concurrently with resource-aware bounds; never parallelize unsafe shared mutations merely to improve timing.
- Cache build artifacts and immutable setup where appropriate, never test outcomes.

## Product layout and lifecycle

Read before changing project layout, packaging, versioning, the contributor package lifecycle, release or publication.

Agentic is a Codebelt .NET product: one repository, one distributable package, `Codebelt.Agentic.Cli`, and two kinds of version: the authoritative one that a release needs, and the development one that makes a build of any checkout usable.

- `src/` holds distributable production code: `src/Codebelt.Agentic.Cli`, including the evaluation engine, packaged resources and helpers it shares with repository tooling. Code in `src/` never depends on `tooling/` or `test/`.
- `test/` holds every automated test: the xUnit v3 projects and their fake executables (`Agentic.Tooling.Fake*`). The root `global.json` selects Microsoft.Testing.Platform for `dotnet test`, as in the other Codebelt repositories; the shared `codebeltnet/jobs-dotnet-test` workflow reads it there.
- `tooling/` holds repository engineering tools: `tooling/Agentic.Tooling` (validation, evaluation preparation, measurement, install sync), the runner test entry point in `tooling/eval-runners` and `tooling/sync-skill-install.ps1`. It references `src/Codebelt.Agentic.Cli`, never the reverse.
- `skills/` holds agent instructions, workflows and genuinely skill-specific assets.
- `Agentic.slnx`, `Directory.Build.props`, `Directory.Build.targets` and `Directory.Packages.props` live at the root. They apply only to `.csproj` projects under `src/`, `test/` and `tooling/` (`IsRepositoryProject`), so skill assets, eval fixtures, file-based apps and eval packages under `.bot/` never inherit them. The root `global.json` does reach nested directories, so `prepare-evals` writes an empty one into every eval package, which keeps the repository's test runner away from the fixtures.
- Package metadata follows Codebelt conventions: `.nuget/icon.png`, `.nuget/Codebelt.Agentic.Cli/README.md` and the cumulative `.nuget/Codebelt.Agentic.Cli/PackageReleaseNotes.txt`, maintained with `git-nuget-readme` and `git-nuget-release-notes`. `CHANGELOG.md` describes the Agentic product; the release notes describe the package.

### Versions

Version intent flows from Git conventions and MinVer to the product and its consumers, never from skill documentation.

- MinVer versions the package from `v`-prefixed release tags (`<MinVerTagPrefix>v</MinVerTagPrefix>`). An official release is packed without overrides, so its version comes from the Git tag alone.
- `dotnet run --project tooling/Agentic.Tooling -c Release -- cli-version [--version <version>]` resolves the authoritative version, which every release operation needs, in strict order: (1) an explicit `--version <version>` argument, (2) the checked-out Codebelt version-prefixed feature branch (`v<version>/<topic>`, for example `v0.15.0/dnx` → `0.15.0`, `v0.15.1/bugfix` → `0.15.1`, `v0.16.0/new-capability` → `0.16.0`), (3) the actual pull request head branch (`GITHUB_HEAD_REF`) during PR validation rather than GitHub's synthetic `refs/pull/<n>/merge` ref, and (4) an exact `v<version>` release tag pointing directly to `HEAD` (matching MinVer).
- A version prefix on a branch is useful but optional. Ordinary branches, untagged `main` and untagged detached `HEAD` have no authoritative version, and `cli-version` fails there: it never guesses the next version from the latest tag and never scans `skills/`.
- **Development versions.** Local validation, pull request validation, eval preparation and the install sync need a stable package version, because versionless `dnx` excludes prereleases, but no release authority. `AgenticCliDevelopmentVersion` is the only place that chooses it, and `cli-development-version` prints it: the authoritative version, or, only when the checkout names none, the latest listed stable version on NuGet.org plus one patch (`0.18.0` → `0.18.1`). An invalid `--version`, a prerelease branch, a mismatched release ref or several release tags on `HEAD` still fail. When NuGet.org is needed and cannot be read, the operation fails with a remedy; a `v<version>/<topic>` branch needs no lookup.
- A temporary version has no release authority. It is no `VersionAuthoritySource`, reserves nothing and never decides a changelog section, tag, release note or publication; a later release may use the same number. `release.yml` accepts only `cli-version` and packs without an override, and the release package check requires the packed tool to report exactly the tag's version, so a `+local.<fingerprint>` build cannot pass.
- Development builds set `-p:MinVerVersionOverride=<version>`. Two checkouts can carry the same version, so a version never identifies sources: contributor and eval packages carry a fingerprint of theirs, and the manifest of a `validate-local` run records the fingerprint and the hash of the assembly it built. No development tags, incrementing development versions, or `-dev`/`-ci` suffixes.
- Skills invoke `dnx Codebelt.Agentic.Cli --yes -- <capability>` without hardcoded version pins; internal development, CI, evaluation, and retirement operations may continue using explicit `Codebelt.Agentic.Cli@<version>` where deterministic artifact selection or verification requires it.
- **CLI provenance.** The directory `dnx` starts in selects the CLI through its feeds, source mapping, package folder, tool manifest and `global.json`. A repository that the user works in keeps that right, so enterprise feeds, pins and contributor builds work. A repository that is only inspected does not: the launcher guidance starts `dnx` in the home directory and names the repository with the root option `--directory`. Do not replace this with `--source` or `--configfile`; both still run a package from a folder that the repository ships. `AgenticCliRecoveryTest` proves each case on .NET 10 and 11.
- **CLI under evaluation.** An evaluation of a skill that runs the CLI names the exact build. `AgenticCliPackage` establishes it before any worker is prepared: `prepare-evals`, and `skill-evaluations` started from a build output, pack the checkout; `skill-evaluations` from an acquired package stages that very package. A missing identity, a build that differs from the checkout of the skill, or a worker home that resolves something else fails before a model session. There is no fallback to another package. `--cli-version` (`--version` in `prepare-evals`) selects one explicitly. Versions never prove sameness here: development builds are compared by source fingerprint, because packing is not reproducible, and published ones by digest. `AgenticCliProvenanceTest` and `SkillEvaluationProvenanceTest` protect this.
- <a id="cli-version-recovery"></a>**CLI version recovery.** Skills and the CLI are updated separately, and from .NET 11 a versionless `dnx` gives the feeds 100 ms before it runs a cached package, so a new skill can meet an old CLI indefinitely. The only evidence is the CLI's own first message rejecting a documented command or option before any work began. A failed check, a partial result, a timeout, an error from `git`, `gh` or `dotnet`, or an unclear outcome never is, because the command may already have changed something. The skill then repeats that one command once with `--no-http-cache`, which acquires the newest stable package from the configured sources and keeps manifest pins in force. It announces this in one progress message, outside any result with a fixed form. `AgenticCliVersion.RecoveryGuidance` is the only copy of this policy; no skill adds its own, records a minimum version or treats an old CLI as a blocker first. Recovery relies on two properties that `RootCommandTest` protects: the CLI rejects an unknown command or option by name before any work, and a rejected call is therefore safe to repeat. `AgenticCliRecoveryTest` reproduces the stale-cache incident on .NET 10 and 11. Both prove the commands, not that an agent follows the guidance; only an evaluation shows that.
- The release flow requires the tag, MinVer, `cli-version`, the top `Version:` of `PackageReleaseNotes.txt`, and a `CHANGELOG.md` section to agree.

### Contributor package lifecycle

Public availability is never a prerequisite for developing Agentic. The install sync owns package readiness: when a synced skill uses `Codebelt.Agentic.Cli`, the sync makes the implementation of the checkout runnable through `dnx` first, and changes no skill file when it cannot. One lock per profile covers both, whatever feed a sync uses, so competing syncs never mix the package of one checkout with the skills of another. The last explicit sync wins.

- Contributors enroll once, natively: `dotnet nuget add source "<home>/.nuget/agentic-local-feed" --name codebelt-agentic-local`. Without it, only the .NET 11 SDK runs the interim package from the cache; a repository whose own `nuget.config` clears sources also needs the .NET 11 SDK (on .NET 10 alone, versionless `dnx` falls back to the latest published stable version on that repository's configured feed). Ordinary skill consumers need nothing of this and run the latest published stable version automatically.
- **An explicit sync activates the selected checkout.** The version identifies the intended release, the fingerprint identifies the build, and several branches and worktrees may name one version. The sync needs no approval, flag or `-Version` to replace the build of another checkout, and it names the build and checkout that it replaced. Never make a contributor merge, rename a branch, remove a worktree or clear a cache to run the sources they selected. `-VerifyOnly` replaces nothing and fails while another build is active, and no other command changes the active CLI.
- **A contribution without CLI changes does not renew the CLI.** Every interim package has a record beside it (`<package>.builder`) with the build, checkout and commit it came from. A checkout keeps the working build of another checkout and synchronizes its skills only when that checkout still exists, when it changed no CLI build inputs itself since it parted from the default branch, remote or local, and when the build contains the CLI that it started from. An outdated build of the same checkout, such as a reverted experiment, is always replaced, and so is a build without a record. The inputs are those of the fingerprint; committed, staged, unstaged, untracked and ignored additions, modifications and deletions count, because the build reads them all.
- A checkout with a changed CLI packs its authoritative version when that is newer than the latest official one. Without one, or when it is already published or outdated, it continues an interim version that this sync built and that is known to be unpublished. Without an interim version it runs the official package if its CLI build inputs equal that release's tag, and is otherwise packed under the temporary version above, or the next patch that was never published when that one is unlisted. An explicit `-Version` is used as given, and a warning says when that is an official package that is not verified to have the checkout's CLI build inputs. The package goes into that feed, stamped with a fingerprint of its inputs, so `dnx Codebelt.Agentic.Cli --yes -- --version` prints `<version>+local.<fingerprint>`. NuGet never refreshes a cached version, so the sync replaces only `codebelt.agentic.cli/<version>` in the global packages folder, acquires it from the feed alone, and verifies that the new fingerprint executes. Unchanged sources are not rebuilt; skill-only changes cost a version check.
- A failed pack, acquisition, or verification restores the previous feed package and cache entry, and so does a source file that changes while it is packed. A sync of named skills lists the other installed skills that use the CLI and differ from the checkout. A package that a running process holds is not replaced; retry when it finishes.
- Retirement is reconciliation, not a hook, and never precedes a working replacement. A published target is first acquired and run from the official source with empty caches; only then does the sync remove its interim package and any cached copy whose content hash differs. Once the checkout's own implementation runs, the sync also retires other interim packages in the feed: those whose version was published, and those that it built itself whose version was never published but is older than a newer official package that it has acquired and run. A version that was published and then unlisted stays taken: its interim package is not reused, and nothing is built under it. An unpublished interim package newer than the official one belongs to other work and stays, unless it outranks the version that the selected checkout needs: versionless `dnx` would run it instead, so a build of this sync is set aside then, and its checkout builds it again with its next sync. The sync never removes a package that it did not build, and fails naming it.
- When the official source cannot be reached, an authoritative version that already has an interim package keeps being rebuilt under it, and a checkout without a version is ready only if the interim package runs its current sources or its contribution needs no other CLI. Anything else fails until the source answers. An official package never stands in for changed sources unless `-Version` names it.
- The sync uses `dotnet dnx` from a directory of its own, so neither a repository `global.json` nor a missing `dnx` command affects it. It never clears NuGet caches, touches other packages, or edits NuGet configuration.

### Release and publication

Implement only the lifecycle responsibilities a product owns. Integration continuously checks source changes. Build compiles them, package produces versioned artifacts, and publication distributes them. Release establishes an authoritative version for consumers. Promotion moves an existing artifact without rebuilding. Deployment activates it in an operational runtime.

- PR Flow and Release Flow share `verify.yml`. Keep the required `validate-skill-templates` check in `pr.yml`. Pull requests cannot publish.
- On a validated tag on `main`, `release.yml` packs once with MinVer. Require all verification gates and explicit Production approval before publishing the same checksum-verified package through NuGet Trusted Publishing.
- Run the exact published version from NuGet.org before drafting the GitHub Release for manual review and publication.

## Validation and evals

Read before adding or changing a skill's evals or fixtures, and before choosing which checks to run. The approval gates in AGENTS.md apply.

Every repo-managed skill must include its own `evals/evals.json` file at `skills/<name>/evals/evals.json`.

- Treat this as a required artifact for every first-party skill in this repo
- Eval entries may include an optional `files` array of skill-relative fixture paths such as `evals/files/example.md`
- When `files` is present, keep the paths relative to `skills/<name>/` and under `evals/files/`, and validate that every fixture exists; eval preparation rejects any other location, and a fixture that deterministic test drivers also use is still owned by `evals/files/`
- Treat eval prompts, expected outcomes, and assertions as versioned review specifications. A score belongs to the definition, fixtures and profile it was made with: never compare scores across a change of one of them, and say so when reporting. The `definition_hash` and `fixture_hash` of a case in `manifest.json` show whether they changed.
- A case without `files` starts in an empty workspace. Its prompt must ask for the fixture that it needs, such as a temporary repository, and the shared working-environment text then lets the worker create it. Do not add evaluator instructions to single prompts to work around that text; correct the text.
- Start with `dotnet run --project tooling/Agentic.Tooling -c Release -- validate-metadata` for a fast repository-wide metadata and fixture check
- **Proportionate validation.** Validation must be proportionate to the change:
  - Prefer the smallest meaningful verification scope and reuse existing valid verification evidence rather than automatically repeating complete validation matrices.
  - After a focused correction, rerun only the affected tests or suite; reserve expensive full validation (`validate-local`) for significant cross-cutting changes or explicitly justified final acceptance.
  - Factor compute consumption, energy efficiency, and feedback latency into verification scope selection while preserving mandatory hosted CI quality gates.
- Run only the changed skill's deterministic validator and focused tests during iteration; run independent checks concurrently with bounded local parallelism, while shared-file mutations stay sequential.
- Full local validation requires explicit human approval for that specific run. A request to create, fix, test, validate, finalize, or release a skill, including `auto` or `yolo`, does not authorize the full matrix. Default to focused deterministic checks for the changed skill or component. Complete that work before proposing a full run, explain its scope and cost, and wait for approval. Without approval, focused checks satisfy the local completion gate; state that the full matrix was not run. After approval, run the complete CI matrix locally with the permanent parallel scheduler: `dotnet run --project tooling/Agentic.Tooling -c Release -- validate-local`. It derives every suite from `.github/workflows/verify.yml`, so local and CI coverage stay aligned, and that matrix remains the source of truth for the suite names. The scheduler runs each suite as a separate `agentic-tooling validate-repository --suite <name>` process with bounded concurrency, streams a log per suite, kills timed-out process trees, isolates temporary fixtures, and exits non-zero unless every suite passed and printed its terminal success marker. It reports progress and heartbeats on stderr and in `progress.json` under the output root, and writes `summary.json` beside the logs with per-suite status, exit codes, timings, and coverage counts. A timeout or a skipped check is a failure, never a pass.
- `validate-local` is the only sanctioned local full-run entry point. Do not hand-roll process fan-out, and do not rely on ad hoc, under-parallelized dispatch. For focused iteration, run a single suite directly (`dotnet run --project tooling/Agentic.Tooling -c Release -- validate-repository --suite <Templates|Docfx|Tooling>`), the fast unit-test loop (`dotnet run --project test/Agentic.Tooling.Tests -c Release -- --filter-not-trait Category=Integration`), a single test class (`dotnet run --project test/Agentic.Tooling.Tests -c Release -- --filter-class <class>`), or `validate-metadata` for the metadata and fixture check. The test projects are Microsoft.Testing.Platform executables, so `dotnet run` works from the repository root; `dotnet test` needs `test/` as its working directory, where `global.json` selects that runner. Do not run the CI suite matrix in a sequential loop. If concurrent execution is unavailable, report the limitation instead of silently falling back to sequential execution. Each of these commands manages its own resources in any shell, hidden or visible, from the moment its program starts; the build that `dotnet run` does first belongs to the SDK and its shared build servers, compiles only what changed, and `--no-build` skips it when nothing did. Set `--max-concurrency`, `--max-threads` or `AGENTIC_MAX_TEST_THREADS` only to override the defaults deliberately.
- `validate-local` is covered by `ValidateLocalCommandTest` and `CiWorkflowTest` in `test/Agentic.Tooling.Tests`, which assert scheduling, concurrency bounding, failure propagation, silent-skip detection, timeout and process-tree teardown, deadline cancellation, coverage parity, and output-root safety against fixture workflows. Update those tests when the scheduler's contract changes.
- An explicit user instruction to skip or stop testing overrides these validation gates for that session. Stop any tests you started, run no further validation, and report the unvalidated work.
- Deterministic scaffold/template skills must keep local deterministic validators as well; evals supplement validators, they do not replace them

Update `evals/evals.json` when its definitions or fixtures change.

## Skill authoring

Read before creating or editing a skill, its frontmatter or its directory layout.

### Skill Directory Structure

Every skill follows this layout:

```
skills/<name>/
├── SKILL.md              # Required — the skill definition (loaded by Claude)
├── FORMS.md              # Optional — structured form fields for parameter collection
├── assets/               # Optional — file templates, fonts, icons used in output
│   └── <variant>/        # Group by variant when a skill supports multiple (e.g. library/, app/)
├── scripts/              # Optional — executable code (Python, Bash, etc.)
├── references/           # Optional — detailed reference docs the agent consults during generation
└── evals/                # Required for repo-managed skills — per-skill eval prompts and expectations
    └── files/            # Optional — input fixtures referenced by evals/evals.json files[]
```

- `SKILL.md` is the entry point — it contains the workflow, conventions, and step-by-step instructions
- `assets/` holds file templates, fonts, icons, and other static content used in output (the agent reads and substitutes placeholders)
- Branding images shown on skill catalogs such as skills.sh are not output resources: keep a skill's hero image at the repository level as `assets/skills/<name>/hero.jpg` and reference it from SKILL.md through its absolute `https://raw.githubusercontent.com/codebeltnet/agentic/main/assets/skills/<name>/hero.jpg` URL, so installers that copy the skill folder do not download it
- `references/` holds detailed specs that `SKILL.md` references but are too long to inline
- `evals/` holds the per-skill `evals.json` definitions used to verify that the skill still works after changes
- `evals/files/` holds optional skill-local fixture inputs referenced by `evals/evals.json` when a benchmark needs attached source material

### Independent distribution

Every distributed skill must be independently usable from its installed location. Consumer-facing behavior, requirements, safeguards and recovery instructions reside in the skill, its bundled references or the accompanying CLI. Never assume consumers have this repository, its `AGENTS.md`, `CODING_STANDARDS.md` or its tooling. A skill respects the applicable instructions in the consumer's own environment.

`AGENTS.md` governs work on Agentic itself. State a shared principle there concisely and name the skill that implements it instead of repeating its policy.

### Specification

Skills MUST follow the Agent Skills specification and remain compatible with Anthropic's skill guidance. Repository conventions below may intentionally be stricter than the specification.

#### Structure

```text
skill-name/
├── SKILL.md       # Required
├── scripts/       # Optional executable automation
├── references/    # Optional supporting documentation
└── assets/        # Optional templates and output resources
```

- `SKILL.md` MUST use that exact case-sensitive name.
- Skill folders MUST use kebab-case.
- Frontmatter `name` MUST match the folder name.
- Do NOT place `README.md` inside a skill folder. Put skill documentation in `SKILL.md` or `references/`.
- Keep `SKILL.md` focused. Move detailed or rarely needed material to `references/`.
- Keep `SKILL.md` below 5,000 words.

#### Progressive Disclosure

Design every skill around three levels of context:

1. **Metadata:** `name` and `description` are available before activation.
2. **Instructions:** the `SKILL.md` body is loaded when the skill is selected.
3. **Resources:** scripts, references, and assets are loaded or used only when needed.

Minimize content at earlier levels. Do not put instructions into metadata merely to advertise skill capabilities.

#### Frontmatter

```yaml
---
name: skill-name
description: Use when ...
---
```

Required:

- `name`: 1-64 characters, lowercase alphanumeric characters and hyphens only; MUST match the skill directory.
- `description`: 1-1024 characters and MUST communicate both what the skill is for and when it should activate.

Optional fields such as `license`, `compatibility`, `metadata`, and supported tool restrictions MAY be used when they provide meaningful runtime or distribution information.

#### Description Is a Trigger

Treat `description` as **activation metadata, not documentation**.

- SHOULD begin with trigger-oriented language such as `Use when...`.
- SHOULD describe **user intent**, not the skill's implementation.
- SHOULD stay at or below a **300-character soft ceiling**.
- MAY be shorter than 150 characters when that is sufficient. Never pad a description to meet a minimum length.
- MAY exceed 300 characters only when additional wording materially improves trigger precision or recall.
- MUST remain within the 1024-character specification limit.
- SHOULD include distinctive tasks, artifacts, technologies, file types, or domain terms that help discriminate the skill from others.
- SHOULD cover natural paraphrases conceptually rather than stuffing exact trigger phrases or keywords.
- SHOULD add exclusions only when needed to prevent realistic near-miss or overlapping skills from triggering.
- MUST NOT summarize workflows, scripts, implementation details, references, rationale, or every capability of the skill.
- MUST NOT broaden the description merely to advertise functionality.

Prefer:

```yaml
description: Use when creating or refactoring .NET tests that require deterministic remote or containerized execution across supported test harnesses.
```

Avoid:

```yaml
description: Provides comprehensive guidance, scripts, configuration options, troubleshooting procedures, and best practices for running .NET tests remotely using containers and multiple supported test harnesses.
```

Optimize for **trigger precision and recall per character**, not descriptive completeness.

#### Instructions

Inside `SKILL.md`:

- Make instructions specific, actionable, and ordered where sequencing matters.
- Put critical constraints near the top.
- Include error handling where failures are predictable.
- When a workload can outgrow one tool output or context window, state in the skill how it continues and what ends the run, following [Execution autonomy](AGENTS.md#execution-autonomy). An installed skill cannot rely on that section, and a batch size without a completion contract reads as a reason to stop.
- Use validation and refinement loops where output quality benefits from iteration.
- Prefer deterministic scripts for repeatable or critical validation rather than lengthy natural-language procedures.
- Prefer values discoverable from the repository, environment, or authoritative machine-readable sources over hardcoded defaults.
- Keep detailed reference material out of the main instruction path.

#### Validation

Before shipping or materially changing a skill, verify that it:

- triggers for obvious relevant requests;
- triggers for realistic paraphrases and implicit intent;
- does not trigger for realistic near-miss requests;
- behaves correctly after activation;
- improves the intended outcome compared with not using the skill.

When a skill produces an artifact for people to read, acceptance includes reading a representative artifact in the form in which they receive it. Successful execution, valid metadata and structural compliance do not establish that it is readable, useful or professionally presented. Evals for such a skill assess the artifact itself, never the agent's description of it, and include one that is technically correct but fails its reader. For a generated Markdown report, `agentic-tooling check-report --path <file>` finds broken internal links, dependencies on neighboring files and machine-specific paths; the rest needs a reader.

When optimizing a description, test both **should-trigger** and **should-not-trigger** cases. Prefer measured trigger behavior over arbitrary description length, and avoid tailoring descriptions to individual evaluation phrases.

### Convention discovery

Across skills, discover consumer conventions before applying defaults. Keep repository-specific requirements local. Independent consumers can retain compatible workflows, providers and naming. Prefer destination-specific protected environments for publication (NuGet.org, Docker Hub or GitHub Packages) and reserve deployment stages for applications. Keep current protections until replacement policies and approvals have been verified.

## Scaffolds

Read before changing scaffold templates, generated defaults or their assets.

### Template Files Are Literal

Asset files in `assets/` are **not** processed by a templating engine. They contain real file content with placeholder values (e.g. `{ProjectName}`, `{TargetFramework}`) that the agent must read, understand, and substitute during generation. Agents should never copy asset files blindly — always read the content and adapt it to the user's specific parameters.

### Prefer Dynamic Defaults

When a skill needs time-sensitive or environment-sensitive values, prefer computing them from a reliable source instead of hardcoding them into prompts, defaults, or examples.

- Prefer repo state, git metadata, official APIs, or vendor-maintained machine-readable feeds over date-stamped literals
- Use hardcoded fallback examples only when a dynamic source is unavailable or would add unreasonable complexity
- When a dynamic default exists, describe both the source and the fallback behavior in `FORMS.md` / `SKILL.md`
- If a value changes over time (supported frameworks, current versions, generated paths, repo-derived names), assume hardcoding will drift and design for refreshable computation

### Scaffold Invariants

For repo-managed .NET scaffolding skills, preserve semantic versioning infrastructure unless you are replacing it end-to-end in the same change.

- App and library scaffolds rely on `MinVer` for versioning from git tags
- Do not remove `MinVer`, its package version, or its MSBuild hooks from scaffold templates unless a complete replacement workflow is implemented and validated in the same change
- Preserve the user-facing solution/product name in `PascalCase` for generated solution filenames such as `.slnx`; do not silently lowercase the solution filename
- Only derive lowercase values for fields that explicitly require them, such as repo slugs, package feeds, or Docker/image-style identifiers

## Input UX

Read before making a skill collect parameters from the user.

When a skill collects parameters from the user, define the form in a dedicated `FORMS.md` file (Level 3 resource) rather than inlining field definitions in `SKILL.md`. This separates form structure from workflow logic and gives agents a parseable format to present fields correctly.

Native input widgets are a **host/runtime feature**, not a guaranteed model capability. Treat them as an enhancement, not a dependency.

- Skills must remain fully usable whether the host renders native fields or not
- When native fields are unavailable, the agent must follow a deterministic plain-text fallback defined in `FORMS.md` instead of improvising the interaction
- The fallback path must preserve the same field order, defaults, recommended choices, and final confirmation flow as the native-field path
- Do not switch interaction styles mid-collection unless the host explicitly upgrades from plain text to native controls
- Favor consistency and low-friction UX over conversational variety during parameter collection

`FORMS.md` defines each field with:
- **type** — `text`, `single-choice`, or `multi-choice`
- **prompt** — the question to ask
- **choices** — options for choice types
- **default** — pre-filled value (mark as Recommended)
- **required** — whether the field is mandatory

Presentation rules (enforced in every `FORMS.md`):
- Ask one field at a time — never bundle multiple questions
- Use selectable choices for `single-choice` and `multi-choice` fields — not free text
- When a default exists, present it first and append "(Recommended)"
- For `text` fields with a computed default, offer the computed value as a selectable choice alongside free text
- After all fields are collected, present a summary and ask for confirmation. Skip the confirmation when the skill only analyzes and writes a new local report: the last answer then starts the work

This applies to all skills that collect user input, not just scaffolding skills.

## Git workflow details

Read before an authorized worktree-based or multi-agent workflow. The authorization rules in AGENTS.md apply.

Development is human-led until a dedicated autonomous orchestrator is operational, and simplicity is the default. Additional workflow complexity is justified only when it reduces the maintainer's cognitive workload.

Autonomous multi-agent orchestration may use separate worktrees only when explicitly authorized, and its orchestrator takes full responsibility for coordination, integration, verification, and cleanup. Such orchestration follows a single-writer principle:

- Give each concurrent implementation agent its own Git worktree and task branch, created within the delivery scope when needed. Multiple agent sessions sharing one worktree are not implementation isolation.
- The designated orchestrator owns the integration worktree during integration. Before any merge or other mutating integration operation, coordinate exclusive write ownership of that worktree, then revalidate its state immediately before mutating it.
- Never silently stash, commit, discard, or overwrite another agent's outstanding changes. Report a conflicting change to its owner and coordinate.
- Coordinate directly with other agents through available native capabilities. Route routine coordination through agents rather than back to the user; involve the user only for decisions outside the grant or for remote or destructive actions.
- Coordination ledgers, ownership records, and handover notes are working files under [Scratch File Isolation](AGENTS.md#scratch-file-isolation).

**Why:** Automatic commits can pollute history with incomplete work, debugging code, or unintended changes. Unexpected remote operations can overwrite or lose commits on shared branches. Never treat silence, urgency, or momentum as approval; an explicit delivery request is its own approval under the [Delivery Lifecycle](AGENTS.md#delivery-lifecycle), and `yolo` or `auto` counts as approval only when attached to the explicit request it modifies, whether a commit, lifecycle, PR, or repository-protection request, and only within that request's authorization boundary. A grant applies only to the delivery scope it names and is never extended by inference.

## Commit discipline

Read before grouping commits in this repository.

When committing changes to this repo, group by technology and logical purpose — don't mix unrelated changes. For example:

- Skill instruction changes (`SKILL.md`) get their own commit
- Template files (`.csproj`, `.yml`, `.cs`) get their own commit(s)
- Documentation updates (`README.md`, `CONTRIBUTING.md`) get their own commit

## Install sync

Read before running or changing the local install sync.

Repo-managed skills live in four places that must stay in sync:

- `skills/<name>/` — source control (and source of truth for edits)
- `~/.claude/skills/<name>/` — local Claude install
- `~/.agents/skills/<name>/` — local global agent install
- `~/.gemini/antigravity-cli/skills/<name>/` — local Gemini Antigravity install

The sync is a **mirror** of the whole skill tree with the repository as the source of truth: new files are added, modified files overwritten and files the repository no longer has deleted. Always pass `-Prune`, which performs the deletions; without it, a deleted or renamed file stays in the installs and the sync fails with `EXTRA`. These deletions are part of the sync and need no separate approval. The hashes prove the result:

```
pwsh -NoProfile -File ./tooling/sync-skill-install.ps1 -Prune -Skill <name>
```

When a synced skill uses `Codebelt.Agentic.Cli`, the script first makes the checkout's CLI runnable (see [Contributor package lifecycle](#contributor-package-lifecycle)). It then copies every file under `skills/<name>/` into the installs that exist, compares SHA-256 across all locations and exits non-zero on any difference. `-VerifyOnly` checks without changing anything (never combine it with `-Prune`), `-Version <version>` sets an explicit version, which no checkout requires, and omitting `-Skill` sweeps every repo-managed skill. Generated build output (`bin/`, `obj/`) is excluded because it is regenerated per location and never matches; a file that exists only in an install is drift too, because a rename or deletion otherwise leaves the old one loading forever. Matching hashes are not enough on their own: the report must also show the package as current, packed and verified, or published.

**Run it as the last action before the completion message, after the final edit is in place.** Do not copy a remembered list of touched files: that list goes stale the moment you edit one more file, and a sync performed earlier in the session says nothing about what changed after it. Never report "synced" or "hash-identical" from memory, from an earlier turn, or from a partial per-file copy — the claim must be backed by this command's output in the same response that makes it. This is a [blocking completion gate](AGENTS.md#completion-gates).

If a change starts in `~/.claude/skills/<name>/` or another install, mirror the edited file back into `skills/<name>/` first, then run the script so the repository stays authoritative.

When renaming a skill, update **all four** locations — the repo folder, the local Claude install folder, the local global agent install folder, and the local Gemini Antigravity install folder. The folder name and the `name:` field in the SKILL.md frontmatter must match. A mismatch causes the skill to disappear from tooling or show stale instructions.

A sync mismatch means one side runs a stale version, which leads to confusing eval results and wasted iterations.

After the source copy passes its deterministic tests, SHA-256 identity across the repo and all three local installs is sufficient installation verification. Do not rerun the same deterministic suites from a hash-identical installed copy; that duplicates time, compute, and token use without adding evidence. Run an installed-copy test only when install-path resolution, loader behavior, permissions, or an actual hash mismatch is the subject of the test.

## Reporting

Read before running long operations or writing progress updates.

### Reporting long-running work

- Run long operations so their feedback can be read while they execute. When the host shows a foreground command's output only after it exits, run the command in the background and read its stderr log or progress file.
- Relay periodic progress and heartbeat updates to the user while tests or validation suites are running (for example, about every 60 seconds and whenever a suite or major phase finishes or fails). Read the live stderr log or `progress.json` so the user sees active work, elapsed time, and pass/fail counts instead of waiting in silence.
- Treat heartbeats as liveness. A silent child process is not evidence of failure, and a healthy operation is not stopped merely because it takes time. A stale progress file, a timeout or a `[FAILED]` line is evidence; report it promptly.
- When a check or suite fails during local verification, report the failure, step out to diagnose and fix it, and re-verify with a focused test before considering a broader re-run.
- Never report completion before the operation's terminal result exists and has been checked.

### Status Update Hygiene

Interim progress updates should describe user-relevant progress, evidence, blockers, and next steps. Do not narrate runner internals, sandbox mechanics, approved command paths, or retry plumbing unless that detail affects user approval, reproducibility, validation, or the final outcome.

- Say what changed in the task state, not how the host executed the command
- Mention tool/runtime failures only when they block progress, require approval, or change the planned validation
- Prefer concise phrasing such as "The first read attempt failed before returning file content; I'm retrying and will report only if that changes the result"

## Engineering behavior

Read before planning, implementing or reviewing a code change.

Exercise independent engineering judgment: deliver the smallest coherent solution that fully satisfies the demonstrated requirements, preserves established contracts and provides appropriate evidence of correctness.

### 1. Think Before Coding

**Don't assume. Don't hide confusion. Surface tradeoffs.**

Before substantive implementation:
- Establish the original objective, constraints and completion criteria. They stay authoritative throughout the task.
- State your assumptions explicitly.
- Resolve routine engineering decisions autonomously. Ask when a material decision changes intended behavior, authorized scope, published compatibility, accepted risk or operational commitments, or when the objective itself is unclear; present the interpretations instead of picking one silently.
- If a simpler approach exists, say so. Push back when warranted.
- When the root cause is uncertain, do not present hypotheses as facts. State the uncertainty explicitly and ask whether to investigate before applying a fix.

### 2. Simplicity First

**Minimum code that solves the problem. Nothing speculative.**

- No features beyond what was asked.
- No abstractions for single-use code.
- No "flexibility" or "configurability" that wasn't requested.
- No error handling for impossible scenarios.
- Added complexity must address a concrete requirement, credible failure mode or demonstrated limitation. Name the benefit and weigh the ongoing maintenance cost.
- Prefer existing capabilities and established conventions when they adequately satisfy the requirement.
- If you write 200 lines and it could be 50, rewrite it.

Ask yourself: "Would a senior engineer say this is overcomplicated?" If yes, simplify.

### 3. Surgical Changes

**Touch only what you must. Clean up only your own mess.**

When editing existing code:
- Don't "improve" adjacent code, comments, or formatting.
- Don't refactor things that aren't broken.
- Match existing style, even if you'd do it differently.
- If you notice unrelated dead code, mention it - don't delete it.

When your changes create orphans:
- Remove imports/variables/functions that YOUR changes made unused.
- Don't remove pre-existing dead code unless asked.

The test: Every changed line should trace directly to the user's request.

### 4. Goal-Driven Execution

**Define success criteria. Loop until verified.**

Transform tasks into verifiable goals:
- "Add validation" → "Write tests for invalid inputs, then make them pass"
- "Fix the bug" → "Write a test that reproduces it, then make it pass"
- "Refactor X" → "Ensure tests pass before and after"

For multi-step tasks, state a brief plan:
```
1. [Step] → verify: [check]
2. [Step] → verify: [check]
3. [Step] → verify: [check]
```

Strong success criteria let you loop independently. Weak criteria ("make it work") require constant clarification.

Stop when the original objective is satisfied, required verification has succeeded and further work would be primarily speculative. Report material trade-offs and relevant deferred observations concisely; routine decisions need no extra documentation or approval.

### 5. Reassess the Approach

**Previous effort is not a reason to keep an inferior design.**

Reassess when:
- Repeated corrections target the same underlying responsibility, or review findings repeatedly concern the same design.
- Resolving one edge case creates another.
- Exceptions, heuristics or special cases accumulate.
- Implementation complexity creates additional supporting complexity.
- An original assumption proves incorrect.
- The solution begins addressing a broader problem than requested.

Return to the original objective and ask whether you would independently choose the current design given everything now known. Compare continuing, simplifying, replacing and removing it against the same requirements, compatibility constraints, risks and maintenance costs.

You may simplify or replace your own unpublished work within the established scope without asking. Preserve required behavior, published contracts, unrelated changes and appropriate verification.

### 6. Assess Review Findings

Automated review findings are evidence that requires independent engineering assessment. Correct confirmed defects. Do not manufacture requirements to satisfy speculative observations or improve review scores.
