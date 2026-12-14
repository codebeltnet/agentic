---
name: git-remote-protect
description: >
  Use when auditing, planning, applying, verifying, or exporting GitHub repository protection settings: branch and tag rulesets, required checks, deployment environments, reviewer policies, and Actions permissions. Excludes PR authoring, releases, and NuGet OIDC registration.
---

# Git Remote Protect

Resolve the CLI launcher once and reuse it. Prefer native `dnx`. If missing, a Windows `.cmd` shim, or blocked by an older SDK pin, use the last `VERSION [ROOT]` from `dotnet --list-sdks` (10+). Replace only `dnx` with `dotnet exec "ROOT/VERSION/dotnet.dll" dnx` throughout. In Windows Git Bash go straight to this fallback when only `dnx.cmd` is installed. Keep the working directory, quote paths and never retry tool errors.

Audit, plan, apply, verify, and export GitHub repository protection settings through deterministic .NET tooling backed by authenticated `gh` CLI and documented GitHub REST APIs. Default to read-only assessment and require explicit preview approval before any remote write. All scratch outputs must stay outside the repository or beneath Git-ignored `.bot/`.

The bundled capability runs versionlessly via `dnx Codebelt.Agentic.Cli --yes -- git-remote-protect <command>` on the .NET 10 SDK or newer. Read stdout for the JSON summary or `ERROR:` diagnostic; stderr carries append-only progress and heartbeats.

## Authorization and safety posture

- **Default read-only:** `discover`, `assess`, `plan`, `verify`, and `export` perform zero remote writes. If the user asks to inspect, audit, check drift, or review protections, stay read-only and do not propose mutating unless requested.
- **Explicit approval gate:** Before running `apply`, present a clickable Markdown link to `preview.md` containing every planned API write, preserved unrelated settings, inherited policies, and the exact `Approval ID: APR-...` phrase, then stop and wait for the exact `approve APR-...` reply. Bare `approved`, `yes`, `go ahead`, or bare `yolo`/`auto` never authorize remote protection mutations.
- **Idempotency and preservation:** Preserve unrelated repository rulesets, unrelated rules on matched rulesets, unrelated deployment environments (such as `copilot`), legacy branch protections, and unrelated repository settings. Never issue an empty environment `PUT`.
- **Never silently weaken (and distinguish intentional recovery policy deviations):** Lowering review counts, disabling stale-review dismissal, widening allowed merge methods, relaxing multi-reviewer `prevent_self_review`, loosening deployment ref restrictions, adding bypass actors to an existing ruleset, or broadening Actions workflow permissions from `read` to `write` is blocked by default; only pass `--allow-weaken` when the user explicitly authorizes a specific relaxation. Separately, the Codebelt baseline preserves administrator deployment bypass (`can_admins_bypass: true`) as an explicit, auditable recovery mechanism and preserves sole-reviewer self-approval (`prevent_self_review: false`) where preventing it would cause operational deadlocks. An existing `can_admins_bypass: false` configuration is therefore reported as a policy deviation (`admin_bypass_recovery_policy`) rather than treated as compliant or lumped into security weakening, and still requires explicit preview approval before mutating GitHub.
- **Immutable releases.** Enable immutability for future publications. Preserve owner enforcement. Require explicit evidence for disabled state. Treat ambiguous responses as unknown. Disabling requires weakening authorization and an approved plan. Never edit published releases.
- **Floating tags.** Review observed tags, GitHub Releases and workflows before migration. Only ordinary literal major and minor aliases may move. Preview each exclusion and require explicit weakening authorization. Never create an alias or publish one as a release.
- **Tag immutability separation:** Always keep authorized release-tag creation (`creation` rule with authorized creator bypass actors) in a separate ruleset from tag immutability (`update` and `deletion` rules with zero bypass actors). Explain why when declining a combined ruleset. GitHub applies each bypass actor to every rule in the ruleset, so creators could overwrite or delete released tags.
- **Honest permission reporting:** Never turn HTTP 401/403 read failures into an assertion that a policy or setting is absent. Insufficient administrative permission allows read-only discovery/assessment and blocks remote mutations.

## Workflow responsibilities

When given offline discovery evidence, copy it into a fresh scratch directory and use `--snapshot-file` with `assess`, `plan` or `export` instead of querying GitHub. Include the supplied `--policy-file` when assessing or planning explicit settings. Inspect the resulting files for the requested details and report visibility gaps. A saved snapshot cannot authorize a write.

Execute only the stages needed for the user's request, reusing one scratch directory outside the repository (or under ignored `.bot/`) per transaction:

1. **Discover** — Inspect remote repository metadata, viewer permissions, collaborators, repository and inherited rulesets (`includes_parents=true`), effective branch rules, legacy branch protection, deployment environments with custom branch/tag policies, GitHub Actions permissions, recent check runs, and local/remote `.github/workflows/*.yml|*.yaml` files.

   ```text
   dnx Codebelt.Agentic.Cli --yes -- git-remote-protect discover [--repository owner/repo] --output-directory <temp-directory>
   ```

2. **Assess** — Compare the discovered snapshot against an explicit `--policy-file` or a dynamically derived baseline policy. Evaluate configuration drift, inherited policy coverage, preserved unrelated resources, and preflight safety blockers (lockouts, tag-immutability bypass hazards, untrusted status check providers without `integration_id`, unavailable required checks, incompatible deployment refs, sole-reviewer deadlocks, silent weakenings, and insufficient admin permissions).

   ```text
   dnx Codebelt.Agentic.Cli --yes -- git-remote-protect assess --snapshot-file <temp-directory>/snapshot.json [--policy-file <path>]
   ```

   Read `assessment.json` completely before reporting findings or proceeding. Stop and report blockers clearly whenever `status` is `blocked` or `incomplete`.

3. **Plan** — Convert a passing assessment into an ordered, minimal, idempotent mutation plan (`plan.json`), human review preview (`preview.md` with deterministic `APR-...` approval ID), and rollback guide (`recovery.md`). Install alias restrictions before narrowing broad immutable coverage. Keep exact tag immutability ahead of release tag creation.

   ```text
   dnx Codebelt.Agentic.Cli --yes -- git-remote-protect plan --snapshot-file <temp-directory>/snapshot.json --assessment-file <temp-directory>/assessment.json [--policy-file <path>]
   ```

   Link `[Preview repository protection changes](<absolute-temp-path>/preview.md)` and display the exact `approve APR-...` phrase, then wait for user approval.

4. **Apply** — Execute only after receiving the exact displayed `approve APR-...` phrase. The tool verifies `preview.md`, `plan.json`, `snapshot.json`, `assessment.json`, and `policy.json` hashes, re-discovers live remote state to confirm zero drift and active admin access, writes `pre-apply-export.json` before the first write, executes each step sequentially, and automatically runs post-apply compliance and preservation verification.

   ```text
   dnx Codebelt.Agentic.Cli --yes -- git-remote-protect apply --plan-file <temp-directory>/plan.json --approval-id <APR-...>
   ```

   **Hard stop on invalidation or partial failure:** If remote state drifted before writing, zero writes occur and the approval is permanently invalidated. If a step fails mid-apply, `apply-result.json` records completed, failed, and remaining steps alongside `pre-apply-export.json` and invalidates the approval. Preserve the failed workspace. In recovery guidance, cite `apply-result.json` for what ran and `pre-apply-export.json` for the previous values. Compare both with fresh discovery before proposing any rollback so later changes survive. Start a fresh `discover -> assess -> plan` cycle in a new scratch workspace. Review only the remaining operations and obtain new approval before applying them.

5. **Verify** — Independently re-discover live GitHub state and assert zero drift and preservation of unrelated configuration against a policy or completed plan.

   ```text
   dnx Codebelt.Agentic.Cli --yes -- git-remote-protect verify [--plan-file <temp-directory>/plan.json | --policy-file <path>] [--repository owner/repo]
   ```

6. **Export and recovery** — Export a portable JSON backup (`export.json`) and concrete restoration guide (`recovery.md`) at any time without mutating GitHub.

   ```text
   dnx Codebelt.Agentic.Cli --yes -- git-remote-protect export [--repository owner/repo] --output-directory <temp-directory>
   ```

## References

- Read [github-policy-model.md](references/github-policy-model.md) for the policy JSON schema, GitHub REST API semantics, trusted status check providers (`integration_id: 15368`), sole-reviewer and deployment-ref rules, and the Cuemon/xUnit reference model.
- Read [recovery-and-export.md](references/recovery-and-export.md) for backup structure, partial-failure handling, idempotent retry steps, and inherited policy escalation.
