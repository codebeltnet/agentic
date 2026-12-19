## About

Codebelt.Agentic.Cli is the executable half of [Agentic](https://github.com/codebeltnet/agentic), a collection of skills that teach AI agents Codebelt's way of building .NET software. The skills describe a workflow; this .NET tool performs its deterministic steps, so the outcome is the same whichever agent runs the skill, and the skill reports what the tool verified instead of claiming success.

The tool targets .NET 10 and rolls forward to newer major runtimes, so it also runs where only .NET 11 is installed. Running it needs the .NET 10 SDK or newer.

## Why use it

- **Nothing to install**: skills run one version-pinned package on demand with `dnx`; no global or local tool is registered and no `PATH` entry is added.
- **One command, many capabilities**: every capability keeps the command line, stdout result, stderr progress and exit codes of the skill step it implements.
- **Machine-readable results**: stdout carries only the result (JSON or a path); progress, heartbeats and diagnostics go to stderr.
- **Explicit failure**: each capability exits non-zero with an actionable diagnostic when a precondition, validation or external tool fails.

## Capabilities

| Capability | Used by |
| --- | --- |
| `skill-evaluations` | Discover, prepare and run paired skill evaluations with Claude Code, Codex or OpenCode. Reports require Python 3. |
| `validate-commit` | git-visual-commits: commit subject and trailer validation |
| `validate-workflows` | dotnet-new-lib-slnx, dotnet-new-app-slnx, and dotnet-segregated-assets: Codebelt caller workflow naming convention validation |
| `git-remote-pr` | git-remote-pr: evidence, plan and approved execution of a pull request |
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

Run a capability with `dnx`, pinning the version:

```shell
dnx Codebelt.Agentic.Cli@<version> --yes -- validate-commit subject --subject '✨ add a subject to validate'
```

The `--` keeps capability options away from `dnx`. The first run downloads the package through your NuGet configuration; later runs reuse it. `dotnet dnx` and `dotnet tool exec` take the same arguments where the standalone `dnx` command is not available, such as Git Bash on Windows, but they follow a repository `global.json` that may select an SDK older than 10.

List the capabilities with `dnx Codebelt.Agentic.Cli@<version> --yes -- --help`.

## Documentation

Each skill's `SKILL.md` in the [Agentic repository](https://github.com/codebeltnet/agentic) documents the capabilities it runs, their arguments and their exit codes.

## Contributing to Agentic

Contributions are welcome. Read [CONTRIBUTING.md](https://github.com/codebeltnet/agentic/blob/main/CONTRIBUTING.md) before you open a pull request.

## License

[MIT](https://github.com/codebeltnet/agentic/blob/main/LICENSE)
