# Documentation

Load for public API documentation, README files, architecture documentation, guides, release notes, examples, and DocFX. Also load before adding a documentation file or directory, or persisting a plan, PRD, investigation, audit, or handover record.

**Documentation is part of the product.** Wrong documentation is worse than none, because it is trusted.

## Requirements

Documentation must be:

- **accurate** - consistent with actual behaviour, not aspirational;
- **audience-aware** - written for the reader (consumer, operator, contributor), at their level;
- **concise** - no filler; respect the reader's time;
- **navigable** - findable, with structure and links that lead somewhere;
- **example-driven** - show real usage, not just prose;
- **version-aware** - states what version/behaviour it describes and flags version-specific notes;
- **consistent with the surface** - updated in the same change as the code it documents.

## Examples

- Examples must use **real APIs** and **compile where technically feasible**.
- DO NOT invent members, overloads, or options to make an example look cleaner. A compiling, honest example beats an elegant, fictional one.
- Show the consumer task the example solves before the code, so the reader knows why they would use it.

## Reference documentation

- DO NOT merely repeat the signature in prose. Explain **defaults, constraints, lifecycle, side effects, compatibility, and exceptions** where relevant.
- Document nullability, thread-safety, ownership/disposal, and cancellation where they matter.

## READMEs, guides, release notes

- A README should orient a newcomer: what it is, why they would use it, how to install, and a quick start that works.
- Guides should follow a real task end to end.
- Release notes should state what changed and, critically, **what consumers must do** - especially for breaking changes.

## Minimal repository documentation

Prefer a minimal, consistent documentation structure that grows organically with demonstrated consumer and maintainer needs. Every extra file is another place that can go stale, so let the repository earn its complexity.

| File | Role |
|------|------|
| `README.md` | Primary consumer-facing documentation |
| `AGENTS.md` | Authoritative source of repository-specific engineering guidance and agent governance |
| `CHANGELOG.md` | Meaningful release history |
| `LICENSE` | Licensing terms |
| Anything else | Introduced only when a concrete need warrants its existence |

- DO prefer extending existing documentation over creating new files. Avoid fragmentation, duplication, and speculative documentation structures.
- DO NOT introduce a `docs/` directory, architectural decision record hierarchy, design documentation framework, release-specific documentation hierarchy, or similar structure by default.
- DO keep temporary engineering artifacts in an ignored `.bot/` workspace or an appropriate external temporary location. These include PRDs, implementation plans, migration ledgers, architectural explorations, investigations, raw measurements, audit reports, and agent handover records. Confirm that Git ignores `.bot/` before writing there; otherwise use the external location.
- DO NOT commit an artifact because a later agent session needs it. Persistence across agent sessions does not imply persistence in source control.
- When existing documentation becomes insufficient, explain the concrete need and recommend an appropriate extension. Obtain maintainer approval before introducing a new documentation hierarchy. An explicit maintainer request for that hierarchy is approval for the requested scope.
- Respect established documentation structures in existing repositories. DO NOT remove intentional documentation, published documentation sources, or consumer-facing assets without explicit authorization. This default is not a reason to migrate or tidy a structure the repository already chose.

## Consistency

Match the repository's documentation conventions (tone, formatting, wrapping, DocFX layout). If the repo mandates natural paragraph flow, do not hard-wrap; if it uses a specific overwrite/layout structure, follow it rather than inventing a parallel one.

Unless the artifact's local convention requires otherwise, keep each Markdown paragraph and list item on one physical line regardless of length. Do not hard-wrap to a fixed column width; rely on editor soft wrapping and insert physical line breaks only between Markdown structures. When modifying existing Markdown, rejoin unnecessary hard wraps in the prose you touch.
