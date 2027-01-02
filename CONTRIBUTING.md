# Contributing

Thanks for wanting to add or improve a skill. Here's what to know.

## Skill structure

Each skill lives in its own folder:

```
skills/
  <skill-name>/
    SKILL.md          # Required — the skill content
    FORMS.md          # Optional — structured input collection for agents
    assets/           # Optional — literal templates and static files
    scripts/          # Optional — file-based apps that only this skill needs
    references/       # Optional — deeper docs loaded on demand
    evals/            # Required for repo-managed skills — test prompts for validation
      evals.json
```

## Skill tools

Executable tools that skills share are capabilities of one .NET tool, `Codebelt.Agentic.Cli` in `src/Codebelt.Agentic.Cli`. A skill runs one versionlessly as `dnx Codebelt.Agentic.Cli --yes -- <capability> [arguments]`, which needs the .NET 10 SDK or newer and acquires the latest stable package from NuGet on first use. Skills document `dnx` rather than `dotnet dnx`, because from the 10.0.400 SDK on it runs the newest installed SDK even where a `global.json` pins an older one.

- Add a capability as a folder under the tool project and one entry in `CommandLine/CommandCatalog.cs`, which dispatch, help and `doctor` all read: its group, a one-line summary and examples. Its own `--help` documents arguments, defaults and exit codes, and it rejects an unknown option by name before doing any work. A capability takes everything it needs from its arguments; a packaged tool cannot find skill files next to its own code.
- A skill that runs the tool opens SKILL.md with one pointer line to `references/sdk-launcher.md`. Never write that file by hand: run `dotnet run --project tooling/Agentic.Tooling -c Release -- stamp-launcher-guidance` to stamp it from `AgenticCliVersion.LauncherReference` into every skill that needs it. It also tells agents how to [recover from a CLI older than the skill](CODING_STANDARDS.md#cli-version-recovery), so a skill needs no version check of its own.
- Keep a skill's hero image in `assets/skills/<skill-name>/hero.jpg` at the repository root, never inside the skill folder, and link it from SKILL.md through its absolute `raw.githubusercontent.com` URL on `main`.
- Skills must not hardcode `Codebelt.Agentic.Cli@<version>` pins; the Templates suite enforces versionless `dnx Codebelt.Agentic.Cli --yes -- <capability>` references across `skills/`, `README.md`, `AGENTS.md`, and this file. Name your branch as you like: a `v<version>/<topic>` branch states the intended release version, and any other checkout is validated under a temporary one, the latest NuGet.org version plus one patch, which has no release authority. `dotnet run --project tooling/Agentic.Tooling -c Release -- cli-development-version` prints it, and [Versions](CODING_STANDARDS.md#versions) has the rules.
- Tests run the built `agentic.dll`; `AgenticCliPackageTest` packs the tool into a private source and runs every documented invocation through `dnx`, and through `dotnet dnx` pinned to .NET 10, with isolated NuGet and CLI state.
- Nothing needs a published package before release. Pull request validation packs the tool locally, and `prepare-evals` gives the `with_skill` arm of a skill that runs the tool the package packed from your checkout, through a NuGet configuration inside that arm's isolated home. `dotnet run --project src/Codebelt.Agentic.Cli -c Release -- skill-evaluations` does the same. An installed CLI evaluates a skill of this checkout only when the install sync activated the checkout's build.
- To use your skills in other repositories while you change the tool, enroll once and then just sync (see [Local sync](#local-sync)):

  ```shell
  dotnet nuget add source "$HOME/.nuget/agentic-local-feed" --name codebelt-agentic-local
  pwsh -NoProfile -File ./tooling/sync-skill-install.ps1 -Prune
  ```

  On Windows use `%USERPROFILE%\.nuget\agentic-local-feed`. The sync packs your checkout into that feed when its sources changed, makes `dnx` run exactly that build (`--version` prints `<version>+local.<fingerprint>`), and only then installs the skills. The checkout you sync from wins, also when another worktree works on the same version, and the sync says which build it replaced. A contribution that changes only skills keeps the CLI that another worktree installed, as long as that build contains the CLI you started from. Once a release replaces your build, the next sync removes the interim package, and a checkout whose CLI equals that release runs the NuGet.org package. No cache cleanup, version bump or tool install is needed.

### Releasing the tool

The release tag names the tool version: `v<version>` must equal the version MinVer derives from the tag, the version `cli-version` resolves, the top `Version:` in `.nuget/Codebelt.Agentic.Cli/PackageReleaseNotes.txt`, and a section of `CHANGELOG.md`.

1. Merge after PR Flow passes and tag the squash commit on `main`. Release Flow checks ancestry and version agreement, runs the same `verify.yml` gates and packs once. It checks metadata, retains the package and SHA-256 for 90 days and tests those bytes through `dnx` on Linux and Windows with .NET 10 and 11.
2. After verification, approve publication in `Production`. The job verifies the checksum and pushes the retained package through NuGet Trusted Publishing with `--skip-duplicate`. Rerun failed jobs in the same run to reuse the artifact.
3. Clean Linux and Windows consumers must run `Codebelt.Agentic.Cli@<version>` from NuGet.org before the workflow drafts the GitHub Release. Review the generated notes, package and checksum, then publish the draft manually.

Configure NuGet.org Trusted Publishing for `codebeltnet/agentic`, workflow `release.yml`, environment `Production`. Keep the policy creator's username in the `NUGET_USER` Actions variable or secret. Require reviewers and allow only release tags (`v*`) in the environment. This approval governs publication.

## Local sync

`skills/<name>/` in this repo is the source of truth. The sync mirrors it, additions, changes and deletions alike, to the installs that exist:

- `~/.claude/skills/<name>/`
- `~/.agents/skills/<name>/`
- `~/.gemini/antigravity-cli/skills/<name>/`

Run it with `-Prune`, which performs the deletions. If you edited an install copy first, copy the change back into the repo before you sync, because the sync overwrites or deletes whatever differs.

## SKILL.md format

Every `SKILL.md` must start with a YAML front matter block:

```yaml
---
name: your-skill-name
description: >
  One or two sentences describing what this skill does and when the AI
  should automatically invoke it. Be specific about trigger phrases and
  use cases — this description is what the AI reads to decide whether
  to load the skill.
---
```

The rest of the file is free-form Markdown. Include:

- **When to use** — what scenarios or requests trigger this skill
- **Rules / conventions** — the core content the AI should follow
- **Examples** — good and bad, so the AI can calibrate
- **Prerequisites** — anything the human needs to set up first (tools, config, etc.)

## Naming

- Skill folder and `name` field: `kebab-case`
- Be specific — `git-bot-commits` is better than `git` or `commits`
- Avoid version numbers in names; use the description to note maturity

## Writing good descriptions (the front matter field)

The `description` is the most important field — it's how the AI decides to load the skill. Include:

- What the skill enables
- Specific trigger phrases (e.g. "Use when user says 'commit this' or 'stage changes'")
- What it enforces or prevents

## Adding evals (required for repo-managed skills)

Evals let you verify the skill works and measure improvement over a baseline. Every repo-managed skill in this repository must include `evals/evals.json`:

```json
{
  "skill_name": "your-skill-name",
  "evals": [
    {
      "id": 0,
      "prompt": "The user message to test against",
      "expected_output": "What a correct response looks like — used for manual or automated grading",
      "files": ["evals/files/example.md"]
    }
  ]
}
```

`files` is optional. When present, list one or more fixture files relative to `skills/<name>/`. A common pattern is to store those fixtures under `evals/files/` so the eval package can attach the same source inputs to both the `with_skill` and `without_skill` prompt.

Aim for 3–5 evals that cover distinct scenarios: happy path, edge cases, and cases where the skill should *not* do something.

The implementing agent follows [skill-evaluations](skills/skill-evaluations/SKILL.md) after focused checks for new skills and behavior changes. It owns the paired comparison through finalization. Use the same capability for direct requests, explicit opt-outs and optional portable packages. See the [Eval Runner protocol](src/Codebelt.Agentic.Cli/Evals/Resources/eval-runners/README.md) for readiness, transport and evidence contracts.

Evaluations run on the repository reference profile. To use another runner, model or reasoning effort, say so in one direct English sentence, such as "Use Codex". The agent then passes that sentence unchanged with `--human-request` and the exact profile it asks for with `--authorized-profile <runner>/<model>/<effort>`, using `default` when no effort is selected, and the package records both. When you run `prepare-evals` or `skill-evaluations` yourself, pass both options too, for example `--runner codex --authorized-profile codex/gpt-6-luna/high --human-request "Use Codex"`.

An explicitly authorized forensic recovery of an old or broken package may validate an existing iteration with:

```console
dotnet run --project tooling/Agentic.Tooling -c Release -- prepare-evals --collect-results <iteration-path>
```

Collection may write diagnostic `comparison.md` on failure. Only successful package finalization establishes a completed evaluation.

The eval package is a temp artifact. Do not commit it, its prompts, or its results unless the change explicitly calls for checked-in examples.

For scaffold/template skills, keep deterministic validators alongside evals. In this repo, `evals/evals.json` is mandatory, and validators like `dotnet run --project tooling/Agentic.Tooling -c Release -- validate-repository --suite Templates` are additional protection.

## Prefer dynamic defaults

When a skill needs defaults for versions, paths, repository names, or support windows, prefer deriving them from a reliable source instead of baking in values that will drift.

- Good sources: git metadata, repo folder names, environment values, official JSON feeds, vendor docs APIs
- Use hardcoded examples as examples only — not as the real defaulting mechanism — when the value can be computed

## Template validation

Use the repo validation harness before submitting scaffold or template changes:

```console
dotnet run --project tooling/Agentic.Tooling -c Release -- validate-repository --suite Templates
```

Run the validator locally first for the fastest feedback loop. GitHub Actions also runs the same suite on pull requests, but CI is the backstop, not the primary authoring loop.

That command runs one suite, which is fine for a focused check but covers only part of the repository. Full local validation requires explicit human approval for that specific run. Without approval, focused checks satisfy the local completion gate; state that the full matrix was not run. After approval, run the complete gate — the CI matrix in parallel — instead:

```console
dotnet run --project tooling/Agentic.Tooling -c Release -- validate-local
```

The scheduler reads every suite from `.github/workflows/verify.yml`, runs each as a separate `validate-repository --suite <name>` process with bounded concurrency and a streamed log, enforces per-suite timeouts by killing the process tree, and keeps going after a failure so a single run reports every problem. Concurrency adapts to the host: every concurrent suite gets at least four processors and 2 GiB of available memory, a CI runner's share, and the test threads of a suite are limited so that nested builds and child processes do not oversubscribe the machine. A single suite, a filtered test class and a directly started test project use the same thread limit; `AGENTIC_MAX_TEST_THREADS` or `--max-threads` overrides it. The `[START]` line reports the chosen concurrency and test threads per suite. It exits non-zero unless every suite exited zero and reported at least one passed check, and it writes `summary.json` with the coverage counts beside the logs. Use `--list-suites` to see what will run, and `--max-concurrency`, `--timeout-seconds`, and `--deadline-seconds` to tune. The scheduler's own behavior is covered by `ValidateLocalCommandTest` and `CiWorkflowTest` in `test/Agentic.Tooling.Tests`.

For performance comparisons, inspect `ElapsedSeconds` and the per-suite `Seconds` in that summary. The CI matrix runs on separate Ubuntu runners concurrently; local suites share one machine, including their nested builds and child processes. Once every suite is running, increasing `--max-concurrency` cannot shorten the slowest suite.

To compare a change against the initial imported version, run the same harness against a git ref:

```console
dotnet run --project tooling/Agentic.Tooling -c Release -- validate-metadata --ref HEAD
dotnet run --project tooling/Agentic.Tooling -c Release -- validate-repository --suite Templates --ref HEAD
```

## Checklist before submitting

- [ ] `SKILL.md` has valid front matter with `name` and `description`
- [ ] Skill is stack-agnostic (or clearly scoped to a specific tech in the name/description)
- [ ] Examples are generic — no personal emails, usernames, or project-specific identifiers
- [ ] At least one eval in `evals/evals.json`
- [ ] The skill's `evals/evals.json` exists and its `skill_name` matches the folder/frontmatter name
- [ ] Any optional `files` entries in `evals/evals.json` point to real fixture files under the same skill folder
- [ ] For new or behavior-changing skills, report the verified comparison, explicit skip or concrete blocker.
- [ ] If an external evaluation was run, each result includes the producing model and the package contains the first-party `report.html`, exact upstream `skill-creator-report.html`, `benchmark.json`, and `benchmark.md`; use `--collect-results` only for explicitly authorized forensic recovery of an existing package
- [ ] When changing scaffold or template behavior, either the explicitly approved `validate-local` run passes for the current working tree with every CI-matrix suite reported as passed and verified, or focused checks satisfy the local gate and the full matrix was not run for lack of approval
- [ ] Focused iteration used `validate-repository --suite <name>` or another single suite rather than a sequential loop over the matrix
- [ ] If CI is enabled for the branch, the GitHub Actions validation job passes too
- [ ] Eval packages live in `.bot/<skill-name>-workspace/` or a temp path, never anywhere else in the working tree
- [ ] Changed skill files are synced across `skills/<name>/`, `~/.claude/skills/<name>/`, and `~/.agents/skills/<name>/`
- [ ] Skill added to the table in `README.md`
