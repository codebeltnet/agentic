# Delivery and repository engineering

Load for CI/CD, Git, branching, repository structure, releases, automation, containers, and deployment.

## Classify the delivery archetype first

Identify **Package** or **Application** before defining lifecycle boundaries. For a repository containing both, classify each deliverable separately; do not force one lifecycle onto the whole repository.

| Responsibility | Package | Application |
|----------------|---------|-------------|
| PR | Build, full tests, coverage, static analysis, and compatibility validation as applicable | Build, full tests, coverage, and static analysis |
| Release | Version, package, publish the immutable package artifact, and generate/publish documentation where applicable | Create/version the immutable deployable artifact and record its provenance |
| Deploy | Normally absent; consumers acquire the published package | Consume the already-produced release artifact and apply environment-specific runtime configuration; never compile or rebuild the product |

Keep build, release, and deploy as distinct responsibilities even if one workflow coordinates them. PR builds validate proposed changes; they are not automatically the release artifact. Build the release artifact once from the selected source, or promote an eligible PR artifact when policy and provenance permit. Test and identify the exact artifact that is published or deployed; never rebuild it separately per environment.

For packages, documentation hosting or an accompanying application may have its own deployment, but publishing a package does not imply a product deployment phase. Local task validation remains scoped to the requested change and repository authorization; this lifecycle table does not authorize an agent to run a full local test matrix.

## Verify before merge

Exercise affected release-critical execution paths before merging to the mainline. Apply the functional and integration guidance in `testing.md` to the actual release or deployment entry point and the artifact it consumes. When production credentials, publication, or infrastructure are unavailable in PR checks, run the same implementation with representative fixtures, disposable local services, or a scratch registry. Assert the resulting behaviour and artifact identity where applicable.

Name the checks that genuinely require production, such as live authorization or verification of public publication, and identify the pre-merge evidence for the credential-free parts of the path. Keep publication under human control and preserve build-once promotion and artifact integrity during verification. Apply the readiness and exception rules in `core-principles.md` if required evidence remains incomplete.

## Build and promote

Prefer:

- **build once** - produce the artifact a single time;
- **promote the same immutable artifact** across environments rather than rebuilding per environment;
- **runtime configuration** - inject environment-specific settings at deploy/run time, not at build time;
- **deterministic pipelines** - same inputs produce the same outputs;
- **reproducibility** - pinned tool and dependency versions;
- **observability** - pipelines and deployments emit logs, status, and traceable versions;
- **least privilege** for pipeline credentials and tokens;
- **explicit failure handling** - fail loudly, do not swallow errors or mask non-zero exits;
- **versioned automation** - scripts and workflows are reviewed and versioned like code;
- **pinned GitHub Actions** - reference third-party actions by full commit SHA;
- **reusable workflows and focused composite actions** where they improve coherence, not to hide complexity.

Trace artifact identity by immutable version/digest and source commit. Verify it at each promotion, retain rollback artifacts, and fail if the expected artifact or required evidence is missing. A successful build log cannot substitute for tests, coverage, analysis, or compatibility checks that were skipped or suppressed. Apply the false-success principle from `core-principles.md` to every required stage.

## Git and releases

- Respect the repository's **branching and release policy** (trunk-based, GitFlow, release branches). Do not impose a different model.
- Where no repository policy exists, prefer **scaled trunk-based development**: a protected mainline, short-lived branches, small PRs, required checks, and frequent integration. Add release/support branches only for a concrete maintenance need. GitFlow is an established-policy option, not an equally preferred greenfield default.
- Do not automatically commit or push; treat history-mutating and remote operations as requiring explicit human approval unless repository policy says otherwise.
- Keep releases traceable: a released artifact maps to a specific commit and version.

## Repository evidence and supported hosts

Inspect repository-specific instructions, shared configuration, workflows, maintained templates, and supported-host requirements as concrete local evidence. Follow shared tooling and configuration that the repository actually uses. Do not import conventions from another repository without local evidence supporting their use; similarity of technology or naming alone is insufficient.

When an established reference implementation applies, compare the entry points, inputs, execution conditions, and invariants that make it work. Reuse its proven path where applicable, verify that it works in the target composition, and justify and test material deviations.

Preserve required OS and runtime support through build, test, release, and automation choices. If local repository policy requires Windows and Linux, a Linux-only replacement does not establish compliance even when it passes. Restore the required coverage or report the unsupported host and the policy decision needed. Do not invent a universal OS matrix or import another repository's tooling without local evidence.

For automation runtime decisions, load `automation.md`; use its proportional command, PowerShell 7, and .NET defaults only after checking applicable policy and host constraints.

## Repository hygiene

- AVOID editor-specific files such as `.vscode/` unless the repository explicitly standardizes them.
- DO NOT commit generated output, build artifacts, or large binary assets without a justified source-control strategy (e.g. deliberate, documented, or via LFS).
- Keep interim/work artifacts out of source control, even when they must survive several agent sessions; use an ignored `.bot/` workspace or external temporary storage (see `documentation.md`).
- Match existing file layout and naming; a new top-level directory is a convention change - justify it.

## Containers and deployment

- Prefer minimal, pinned base images; security updates produce a new validated release artifact rather than a rebuild during deployment.
- Keep configuration and secrets out of images; inject at runtime.
- Make deployments observable and reversible (health checks, rollback path).
