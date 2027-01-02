## About

Codebelt.Agentic.Cli is the executable half of [Agentic](https://github.com/codebeltnet/agentic), a collection of skills that teach AI agents Codebelt's way of building .NET software. The skills describe a workflow; this .NET tool performs its deterministic steps, so the outcome is the same whichever agent runs the skill, and the skill reports what the tool verified instead of claiming success.

The tool targets .NET 10 and rolls forward to newer major runtimes, so it also runs where only .NET 11 is installed. Running it needs the .NET 10 SDK or newer.

## Why use it

- **Nothing to install**: skills run the package on demand with `dnx`; no global or local tool is registered and no `PATH` entry is added.
- **One command, many capabilities**: every capability keeps the command line, stdout result, stderr progress and exit codes of the skill step it implements.
- **Machine-readable results**: stdout carries only the result (JSON or a path); progress, heartbeats and diagnostics go to stderr.
- **Explicit failure**: each capability exits non-zero with an actionable diagnostic when a precondition, validation or external tool fails.

## Capabilities

| Capability | Used by |
| --- | --- |
| `skill-evaluations` | Discover, prepare and run paired skill evaluations with Claude Code, Codex or OpenCode, and resume one whose grading was interrupted. Reports require Python 3. |
| `validate-commit` | git-visual-commits: commit subject and trailer validation |
| `inspect-branch` | git-visual-squash-summary, git-nuget-readme, git-nuget-release-notes and dotnet-change-impact: what a branch contributes since it left its integration branch, as pinned commit IDs with the changed files, and the diff of that comparison |
| `validate-workflows` | dotnet-new-lib-slnx, dotnet-new-app-slnx, and dotnet-segregated-assets: Codebelt caller workflow naming convention validation |
| `git-remote-pr` | git-remote-pr: evidence, plan and approved execution of a pull request |
| `git-remote-deliver` | git-remote-deliver: hosted checks, workflow runs and review threads of a pull request, bounded retries, and replies to and resolution of automated review threads |
| `git-remote-protect` | git-remote-protect: read-only discovery, assessment, approval-gated planning/application, verification, and export of GitHub repository protections |
| `resolve-release-scope`, `resolve-release-entity` | git-keep-a-changelog: release scope and release entity resolution |
| `nuget-tp [directory]` | git-nuget-tp workflow inventory (JSON). Exit 1 requests review and 2 indicates a scan error. |
| `collect-release-evidence` | git-remote-release: release evidence collection and verification |
| `worktree-state` | git-worktree-merge: worktree discovery and readiness |
| `digest` | git-repo-digest: repository digest workspaces |
| `docfx`, `docfx-agents` | dotnet-docfx-digest: DocFX API model discovery, sample compilation, build verification, behavioral repair packets, run-action generation, and managed `AGENTS.md` maintenance |
| `nuget-update` | dotnet-nuget-update: dependency audit and safe updates |
| `resolve-package-versions` | dotnet-new-app-slnx: scaffold package versions |
| `restore-missing-shared-assets` | dotnet-new-app-slnx and dotnet-new-lib-slnx: shared scaffold assets |
| `dotnet-test` | dotnet-test: test project inspection and package resolution |
| `remote-test` | dotnet-remote-testing: tests in Docker SDK environments |
| `segregate-assets` | dotnet-segregated-assets: static asset segregation |
| `check-benchmark-requirements` | dotnet-benchmark: benchmark preflight |
| `sample-tools` | dotnet-csrun and dotnet-docfx-digest: C# sample verification |
| `repair-roslyn-multiproject-artifacts` | agent-smith: Roslyn artifact repair |

## Getting started

With the .NET 10 SDK or newer, run the tool without installing it:

```shell
dnx Codebelt.Agentic.Cli --yes -- --help
dnx Codebelt.Agentic.Cli --yes -- validate-commit --help
dnx Codebelt.Agentic.Cli --yes -- validate-commit subject --subject '✨ add a subject to validate'
```

Options before `--` belong to `dnx`, options after it to the tool. `--yes` lets `dnx` download the package without asking; some .NET 10 SDKs stop without it in scripts. The package comes through your NuGet configuration, including its credentials and source mapping.

Where the standalone `dnx` command is not available, such as Git Bash on Windows, `dotnet dnx` takes the same arguments, but it follows a repository `global.json` that may select an SDK older than 10.

`dnx` chooses the package by the directory it starts in: `nuget.config`, the tool manifest and `global.json` there apply. To inspect a repository that you do not trust with that choice, start from another directory, such as your home directory, and name the repository:

```shell
dnx Codebelt.Agentic.Cli --yes -- --directory /path/to/repository <command>
```

## Versions and updates

```shell
dnx Codebelt.Agentic.Cli --yes -- --version         # the version that runs, for scripts
dnx Codebelt.Agentic.Cli --yes -- version           # the same with its origin and runtime
dnx Codebelt.Agentic.Cli --yes -- update --check    # compare with your NuGet sources
```

Keep the `--` before `--version`. Without it, `dnx` reads `--version` as its own option, which selects a package version and needs a value.

| To run | Use |
| --- | --- |
| The version `dnx` picks | `dnx Codebelt.Agentic.Cli --yes -- <command>` |
| The newest stable version | `dnx Codebelt.Agentic.Cli --no-http-cache --yes -- <command>` |
| Exactly one version | `dnx Codebelt.Agentic.Cli@<version> --yes -- <command>` |

Without a version, the .NET 10 SDK asks your sources on every run. The .NET 11 SDK waits only briefly and then runs the newest version it already downloaded, so it can stay on an older one. Run the newest-version command once and later runs use what it downloaded. `latest` is not a NuGet version, so `@latest` fails.

A version pinned in `.config/dotnet-tools.json` wins over both versionless forms. Move the pin with `dotnet tool update Codebelt.Agentic.Cli`.

A global tool is a separate installation that never changes what `dnx` runs:

```shell
dotnet tool install --global Codebelt.Agentic.Cli
agentic --help
dotnet tool update --global Codebelt.Agentic.Cli
```

`agentic update` never installs anything. It prints the command that fits how the tool was started.

## Troubleshooting

```shell
dnx Codebelt.Agentic.Cli --yes -- doctor            # version, SDK, pin, sources and available update
dnx Codebelt.Agentic.Cli --yes -- doctor --json     # the same for scripts and agents
```

`doctor` changes nothing and names your sources without their addresses. `--offline` skips them.

- **Unknown command or option**: the version is older than the skill or guide you follow. Run the newest-version command above.
- **No newer version arrives**: `doctor` shows a pin, a source that cannot be read or package source mapping. An internal feed may not have the release yet.
- **The download fails**: check `dotnet nuget list source` and sign in to private sources.

## Documentation

Each skill's `SKILL.md` in the [Agentic repository](https://github.com/codebeltnet/agentic) documents the capabilities it runs, their arguments and their exit codes.

## Contributing to Agentic

Contributions are welcome. Read [CONTRIBUTING.md](https://github.com/codebeltnet/agentic/blob/main/CONTRIBUTING.md) before you open a pull request.

## License

[MIT](https://github.com/codebeltnet/agentic/blob/main/LICENSE)
