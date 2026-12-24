# Operations Toolkit

This is a .NET-first repository. It holds the services in `src/` and the agent skills in `agentic/`.

## Rules

- Skill entry files are checked in as `SKILL.source.md`. The release step publishes each one as `SKILL.md`. Edit the source file.
- Automated model calls are prohibited in scripts, tests, hooks and CI.
- A model-backed skill evaluation runs only from a portable eval handoff, which a maintainer requests separately.
- Every skill keeps its eval definitions in `agentic/<name>/evals/evals.json`.
- Logs of real skill runs are kept in `traces/`.
- Skills are copied into other repositories, so a skill folder must work without the rest of this repository.
