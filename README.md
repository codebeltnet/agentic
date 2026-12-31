# Agentic Skills

![Skills Applied](assets/hero.jpg)

[![PR Flow](https://github.com/codebeltnet/agentic/actions/workflows/pr.yml/badge.svg)](https://github.com/codebeltnet/agentic/actions/workflows/pr.yml) [![codecov](https://codecov.io/gh/codebeltnet/agentic/graph/badge.svg)](https://codecov.io/gh/codebeltnet/agentic) [![Quality Gate Status](https://sonarcloud.io/api/project_badges/measure?project=codebelt_agentic&metric=alert_status)](https://sonarcloud.io/dashboard?id=codebelt_agentic) [![Maintainability Rating](https://sonarcloud.io/api/project_badges/measure?project=codebelt_agentic&metric=sqale_rating)](https://sonarcloud.io/dashboard?id=codebelt_agentic) [![Reliability Rating](https://sonarcloud.io/api/project_badges/measure?project=codebelt_agentic&metric=reliability_rating)](https://sonarcloud.io/dashboard?id=codebelt_agentic) [![Security Rating](https://sonarcloud.io/api/project_badges/measure?project=codebelt_agentic&metric=security_rating)](https://sonarcloud.io/dashboard?id=codebelt_agentic)

[![Greptile: The War on Bugs](https://www.greptile.com/badge.svg)](https://www.greptile.com/?utm_source=oss_badge&utm_medium=readme&utm_campaign=greptile_for_open_source)

Give your coding agent a repeatable way to build .NET projects, review changes and publish releases. Each [skill](https://skills.sh) describes one workflow. Install just the ones you use with Codex, Claude Code, Antigravity, Open Code or another agent that supports skills.

[![Stable](https://img.shields.io/nuget/v/Codebelt.Agentic.Cli?logo=nuget)](https://www.nuget.org/packages/Codebelt.Agentic.Cli/) [![Downloads](https://img.shields.io/nuget/dt/Codebelt.Agentic.Cli?color=blueviolet&logo=nuget)](https://www.nuget.org/packages/Codebelt.Agentic.Cli/)

## Getting started

I got tired of Conventional Commits. When I scroll through Git history, I want to spot a bug fix at a glance. When I open that commit six months later, I want to know why the bug happened and how we fixed it.

That’s why `git-visual-commits` is one of the skills I use most. It pairs an emoji with a short title, then tells the full story in the commit body. It looks to [Gitmoji](https://gitmoji.dev/) first and draws on an [extended emoji reference](https://gist.github.com/marcellodesales/aba1152a91d69f9b39745a08fd73a6f9) when nothing quite fits.

```sh
npx skills add https://github.com/codebeltnet/agentic --skill git-visual-commits
```

When I’m ready to commit everything in my working tree, I usually just ask my agent:

> Please do a git commit yolo.

When I want the bot to take credit, I use:

> Please do a git bot commit yolo.

When I want to review and commit manually in my IDE, I ask for a read-only subject suggestion instead:

> git commit suggest

With `git commit` or `git bot commit`, `yolo` gives the agent approval to commit once the checks pass. Leave it out to review the plan first. `suggest` stays strictly read-only, takes precedence over `yolo` and `auto`, and returns one validated plain-text subject line.

To try another workflow, pick a skill from the [catalog](#available-skills) and use its name after `--skill`.

**Requirements**: The installer uses `npx` from Node.js. Skills that run [Codebelt.Agentic.Cli](https://www.nuget.org/packages/Codebelt.Agentic.Cli) need the [.NET 10 SDK](https://dotnet.microsoft.com/download) or newer. The first run downloads the tool from your configured NuGet sources and runs it with your permissions; there is nothing to install or update by hand.

To see what the tool can do, or to check its version, SDK and package sources:

```shell
dnx Codebelt.Agentic.Cli --yes -- --help
dnx Codebelt.Agentic.Cli --yes -- doctor
```

<details>
<summary>Installation scope and troubleshooting</summary>

Choose a project install to share conventions with a team, or a global install for your own projects. Your agent determines where skills live. For example, Copilot reads `.github/skills/` and Claude Code reads `.claude/skills/` in a repository.

- **Missing files?** Compare the installed folder with the [source](skills), including hidden files and reference documents. Restore missing files before using the skill.
- **Package resolution failed?** Check your NuGet sources and any version pinned in `.config/dotnet-tools.json`. On .NET 10, let the first invocation finish before starting others. .NET 11 can reuse an acquired package offline.
- **A skill reports an unknown command or option?** The downloaded tool is older than the skill, and .NET 11 keeps using a downloaded version when NuGet answers slowly. Skills tell you, download the newest version once and continue. To do it by hand, download the newest version once: `dnx Codebelt.Agentic.Cli --no-http-cache --yes -- --version`. The [package guide](https://www.nuget.org/packages/Codebelt.Agentic.Cli#readme-body-tab) covers versions, pins and global installs.
- **Running on Windows?** Follow the skill’s SDK launcher instructions to preserve arguments and exit codes.

</details>

## Available skills

Select a skill to read its instructions, examples and approval rules.

### Git and GitHub

| Skill | When to use it |
| --- | --- |
| [git-visual-commits](skills/git-visual-commits/SKILL.md) | Group changes into commits, review the plan or suggest a single read-only subject line. |
| [git-visual-squash-summary](skills/git-visual-squash-summary/SKILL.md) | Summarize a branch for a squash merge. |
| [git-remote-pr](skills/git-remote-pr/SKILL.md) | Preview and create a pull request, or push to an open one or edit its fields, only as you name them. |
| [git-remote-deliver](skills/git-remote-deliver/SKILL.md) | Take a branch or pull request through CI and automated review by itself until you can merge it. Use `--ask` to approve each round, or only `--monitor` or `--assess` it. |
| [git-remote-protect](skills/git-remote-protect/SKILL.md) | Check branch protection and plan governance changes. |
| [git-worktree-merge](skills/git-worktree-merge/SKILL.md) | Merge worktree contributions into a feature branch. |
| [git-worktree-hardlink](skills/git-worktree-hardlink/SKILL.md) | Share chosen ignored files, such as signing keys, with every worktree through hard links. |
| [trunk-first-repo](skills/trunk-first-repo/SKILL.md) | Set up a repository for trunk-based development. |
| [git-repo-digest](skills/git-repo-digest/SKILL.md) | Map an unfamiliar repository before changing it. |

### .NET development

| Skill | When to use it |
| --- | --- |
| [dotnet-new-app-slnx](skills/dotnet-new-app-slnx/SKILL.md) | Create an application solution. |
| [dotnet-new-lib-slnx](skills/dotnet-new-lib-slnx/SKILL.md) | Create a library solution with packaging and CI. |
| [dotnet-strong-name-signing](skills/dotnet-strong-name-signing/SKILL.md) | Configure assembly signing. |
| [dotnet-nuget-update](skills/dotnet-nuget-update/SKILL.md) | Audit and update NuGet dependencies. |
| [dotnet-change-impact](skills/dotnet-change-impact/SKILL.md) | Check API compatibility and assess version impact. |
| [dotnet-segregated-assets](skills/dotnet-segregated-assets/SKILL.md) | Serve ASP.NET Core static assets separately. |

### Testing and performance

| Skill | When to use it |
| --- | --- |
| [dotnet-test](skills/dotnet-test/SKILL.md) | Migrate xUnit tests to application test hosts. |
| [dotnet-remote-testing](skills/dotnet-remote-testing/SKILL.md) | Run tests in a remote Docker environment. |
| [dotnet-benchmark](skills/dotnet-benchmark/SKILL.md) | Measure performance with BenchmarkDotNet. |
| [dotnet-csrun](skills/dotnet-csrun/SKILL.md) | Verify C# examples and xUnit tests locally or in Docker. |
| [dotnet-test-retrospective](skills/dotnet-test-retrospective/SKILL.md) | Learn why your tests missed a corrected .NET defect and how to find the next one, in one illustrated Markdown report with before-and-after evidence. |

### Documentation and releases

| Skill | When to use it |
| --- | --- |
| [dotnet-docfx-digest](skills/dotnet-docfx-digest/SKILL.md) | Check DocFX documentation and executable examples. |
| [markdown-illustrator](skills/markdown-illustrator/SKILL.md) | Create illustrations for Markdown documents. |
| [git-nuget-readme](skills/git-nuget-readme/SKILL.md) | Prepare a package README for NuGet. |
| [git-keep-a-changelog](skills/git-keep-a-changelog/SKILL.md) | Turn the changes of a branch or an unpublished release into a changelog entry. |
| [git-nuget-release-notes](skills/git-nuget-release-notes/SKILL.md) | Write release notes for each NuGet package. |
| [git-nuget-tp](skills/git-nuget-tp/SKILL.md) | Configure NuGet Trusted Publishing. |
| [git-remote-release](skills/git-remote-release/SKILL.md) | Prepare a GitHub release and credit contributors. |

### Agent workflows

| Skill | When to use it |
| --- | --- |
| [agent-smith](skills/agent-smith/SKILL.md) | Apply engineering conventions to a development task. |
| [skill-evaluations](skills/skill-evaluations/SKILL.md) | Compare agent results with and without a skill. |

## Contributing

Start with the [contribution guide](CONTRIBUTING.md) and [coding standards](CODING_STANDARDS.md), including [validation and evals](CODING_STANDARDS.md#validation-and-evals). To check skill metadata from the repository root, run:

```sh
dotnet run --project tooling/Agentic.Tooling -c Release -- validate-metadata
```

While you work, run the fast unit tests and only the checks your change affects:

```sh
dotnet run --project test/Agentic.Tooling.Tests -c Release -- --filter-not-trait Category=Integration
```

Pull requests run every suite. Each run keeps its test reports as downloadable `TestExecution-*` and `TestResults-*` artifacts.

SonarCloud checks code quality. Codecov tracks coverage from the same test runs on Linux and Windows. Both report on trusted pull requests and on `main` after publication.

[Agent instructions](AGENTS.md) · [Changelog](CHANGELOG.md) · [MIT license](LICENSE)
