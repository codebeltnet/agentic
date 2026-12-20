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

With either request, `yolo` gives the agent approval to commit once the checks pass. Leave it out to review the plan first.

To try another workflow, pick a skill from the [catalog](#available-skills) and use its name after `--skill`.

**Requirements**: The installer uses `npx` from Node.js. Skills that run [Codebelt.Agentic.Cli](https://www.nuget.org/packages/Codebelt.Agentic.Cli) need the [.NET 10 SDK](https://dotnet.microsoft.com/download) or newer. The first run downloads the tool from NuGet.

<details>
<summary>Installation scope and troubleshooting</summary>

Choose a project install to share conventions with a team, or a global install for your own projects. Your agent determines where skills live. For example, Copilot reads `.github/skills/` and Claude Code reads `.claude/skills/` in a repository.

- **Missing files?** Compare the installed folder with the [source](skills), including hidden files and reference documents. Restore missing files before using the skill.
- **Package resolution failed?** Check your NuGet sources and any version pinned in `.config/dotnet-tools.json`. On .NET 10, let the first invocation finish before starting others. .NET 11 can reuse an acquired package offline.
- **Running on Windows?** Follow the skill’s SDK launcher instructions to preserve arguments and exit codes.

</details>

## Available skills

Select a skill to read its instructions, examples and approval rules.

### Git and GitHub

| Skill | When to use it |
| --- | --- |
| [git-visual-commits](skills/git-visual-commits/SKILL.md) | Group changes into commits and review the plan. |
| [git-visual-squash-summary](skills/git-visual-squash-summary/SKILL.md) | Summarize a branch for a squash merge. |
| [git-remote-pr](skills/git-remote-pr/SKILL.md) | Preview a pull request or refresh its description. |
| [git-remote-protect](skills/git-remote-protect/SKILL.md) | Check branch protection and plan governance changes. |
| [git-worktree-merge](skills/git-worktree-merge/SKILL.md) | Merge worktree contributions into a feature branch. |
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

### Documentation and releases

| Skill | When to use it |
| --- | --- |
| [dotnet-docfx-digest](skills/dotnet-docfx-digest/SKILL.md) | Check DocFX documentation and executable examples. |
| [markdown-illustrator](skills/markdown-illustrator/SKILL.md) | Create illustrations for Markdown documents. |
| [git-nuget-readme](skills/git-nuget-readme/SKILL.md) | Prepare a package README for NuGet. |
| [git-keep-a-changelog](skills/git-keep-a-changelog/SKILL.md) | Turn branch changes into a changelog entry. |
| [git-nuget-release-notes](skills/git-nuget-release-notes/SKILL.md) | Write release notes for each NuGet package. |
| [git-nuget-tp](skills/git-nuget-tp/SKILL.md) | Configure NuGet Trusted Publishing. |
| [git-remote-release](skills/git-remote-release/SKILL.md) | Prepare a GitHub release and credit contributors. |

### Agent workflows

| Skill | When to use it |
| --- | --- |
| [agent-smith](skills/agent-smith/SKILL.md) | Apply engineering conventions to a development task. |
| [skill-evaluations](skills/skill-evaluations/SKILL.md) | Compare agent results with and without a skill. |

## Why use separate skills?

A change to a public API can affect several packages. Start with `dotnet-change-impact` to identify affected consumers. Use `git-keep-a-changelog` for the repository summary and `git-nuget-release-notes` for what changed in each package. Each step can run independently.

<details>
<summary>How commit and release reviews work</summary>

### Why git-visual-commits?

- **Authoritative command routing** keeps commit requests in the commit workflow. **Trigger isolation** keeps a commit request from editing the changelog.
- **Single-category context gate**: Multi-file plans that initially collapse to one category also require a visible full-context quality gate.
- **Deterministic trailer gate** checks commit attribution before and after the commit.
- **CLI override remains deterministic** when you invoke `/git-visual-commits` directly.

### Why compare the whole branch?

- **Final-state first** — computes the cumulative base-to-`HEAD` delta before reading chronology. A change added and reverted on the branch does not belong in the squash summary.
- **Pull request review**: Covers every surviving change on the full current feature branch across all contributors.
- **Changelog**: The skill reduces the selected range to surviving base-to-`HEAD` outcomes before section classification and establishes each user-facing release entity against the base.
- **NuGet release notes**: The skill reduces each package to its surviving base-to-`HEAD` delta before classifying history and establishes each package capability against the base.

</details>

## Contributing

Start with the [contribution guide](CONTRIBUTING.md) and [coding standards](CODING_STANDARDS.md), including [validation and evals](CODING_STANDARDS.md#validation-and-evals). To check skill metadata from the repository root, run:

```sh
dotnet run --project tooling/Agentic.Tooling -c Release -- validate-metadata
```

SonarCloud checks code quality. Codecov tracks coverage from the same tooling and DocFX test runs. Both report on trusted pull requests and on `main` after publication.

[Agent instructions](AGENTS.md) · [Changelog](CHANGELOG.md) · [MIT license](LICENSE)
