# Dependency removal disclosure

Readers scanning `Removed` need to discover which dependencies disappeared. A replacement explanation under `Changed` does not provide that inventory. Apply this to runtime, development, build, test, analyzer, and tool dependencies; test-only scope is context to disclose, not a reason to omit a removal.

## Manifest discovery and cumulative diffs (Steps 4a-4b)

Start with the emitted `diff_range` (`git diff --name-only <diff_range>`). When pending changes are included (automatically in yolo/auto), union that inventory with the selected staged, unstaged, and untracked paths before detecting manifests:

```bash
git diff --cached --name-only
git diff --name-only
git ls-files --others --exclude-standard
```

Deduplicate paths, but retain deletions. Read the contents of included untracked files; listing their names is not inspection. Include manifests changed only in the worktree or newly untracked, even when `diff_range` is empty. Do not stage files to make Git show them. Independent file reads may run concurrently with bounded concurrency; reconcile the combined evidence before classifying or editing.

Manifests include `Directory.Packages.props`, `Directory.Build.props`, `*.csproj`, `*.fsproj`, `*.vbproj`, `package.json`, `pnpm-lock.yaml`, `yarn.lock`, `pom.xml`, `build.gradle`, `go.mod`, `go.sum`, file-based app `#:package` directives, and similar. For every manifest found, run its cumulative diff across the emitted `diff_range`:

```bash
git diff <diff_range> -- Directory.Packages.props
git diff <diff_range> -- package.json
# Repeat for every manifest identified in 4a.
```

When all pending changes are included, also compare each tracked manifest directly from the resolved base to its current working copy with `git diff <merge_base> -- <manifest-path>` (a single base endpoint, not `<diff_range>`). Read included untracked manifests directly and compare their package identities with the base and other final manifests. This catches references moved into new shared files without inventing removals. For a custom pending subset, reconstruct only that subset from committed content plus its selected deltas; do not use the full working copy for a staged-only scope.

First record each exact package identity, affected project/target, and base and final direct declarations and versions. Record resolved dependency relationships separately when evidence exists. A manifest diff proves declaration changes; it does not by itself prove package identity continuity, dependency graph changes, or newly used capabilities.

Only then classify the facts: a version change within one identity supports one `Changed` upgrade/downgrade outcome; an incoming identity absent at the base and present at the final state is one `Added` dependency outcome; an outgoing identity present at the base and absent from final direct declarations is one `Removed` outcome. Before drafting `Changed`, verify that every surviving same-identity version pair has been accounted for. Describe the relationship as a switch or replacement when the project evidence supports it, without adding a redundant `Changed` bullet. Call it a rename only with independent evidence of identity continuity. Additional capabilities or transitive retention require their own evidence. Do not compare version numbers belonging to different identities as if they formed one version history.

## Establish package identity and scope

Use the cumulative manifest delta from Step 4b, including project files, shared imports, and central package declarations. Reconcile package identity across the relevant manifests at the base and final state, including approved pending changes. A deleted line alone is not proof that a dependency disappeared.

Discover manifests from committed, staged, unstaged, and untracked paths before this comparison. With all pending changes included, compare tracked manifests using `git diff <merge_base> -- <manifest-path>` and read untracked manifests directly. A two-commit `diff_range` cannot reveal pending-only removals. Yolo/auto includes those changes automatically; it skips confirmation, not discovery or removal disclosure. Reconcile against the final contents so a staged removal restored in the worktree is not reported, and a reference moved into an untracked imported file is not mistaken for a removed package.

- A dependency present at the base and absent from the final dependency declarations belongs under `Removed`. Name its exact package identifier. Group related removals in one bullet if every identifier remains explicit.
- A distinct package identifier absent at the base and present in the final dependency declarations is an `Added` dependency outcome, even when it replaces an outgoing package. If its metadata or source evidence documents a new integration capability, describe that capability under `Added`.
- If it survives for another project or target framework, describe the scope from which it was removed rather than claiming repository-wide removal.
- A reference moved from a project file into shared or central configuration is a move, not a removed dependency. Removing only an unused central version declaration does not prove removal of a runtime dependency; describe the declaration cleanup accurately when relevant.
- Omit temporary dependencies absent at both endpoints and removals reverted before the final state. An ordinary version upgrade is `Changed`, not removal of the old version.
- Distinguish direct dependency removal from transitive availability. Do not claim a package is absent from the resolved dependency graph without evidence for that graph.

The path-backed entity resolver classifies whole files and directories, not entries inside a manifest. A surviving `Directory.Build.props` classified as `Changed` cannot veto a package's `Removed` classification. Validate that package from its own manifest-level before/after evidence.

## Preserve replacement context

### Distinguish package switches from renames and upgrades

Package identifiers establish identity; similar spelling, a shared publisher, equal versions, or adjacent removed/added manifest lines do not prove a rename. Reserve rename wording for explicit publisher migration or package metadata evidence. Git file rename detection and commit wording alone cannot establish a package rename.

Compare versions within the same package identity. The incoming package's version does not establish an upgrade from the outgoing package, regardless of their numerical ordering. A switch can coincide with a separately evidenced version upgrade; describe those facts separately. When identity continuity is unknown, say that the direct reference switched from package A to package B at its declared version, without inventing a rename, upgrade, or reason.

An integration, extension, umbrella, or metapackage can add capabilities while depending on the outgoing package. Inspect existing lockfiles, resolved assets, or the exact package version's dependency metadata before claiming transitive retention. Match the affected project and target framework; stale restore output is not proof of the final graph. If that evidence is unavailable, state only the direct-reference change. Do not infer transitive retention from a package name, or infer use of new APIs merely because the package makes them available.

When the outgoing package survives transitively, the `Removed` disclosure concerns the direct reference only; it must not imply that the package or its capabilities disappeared.

When an incoming package is a newly introduced integration or extension capability, pair its `Added` bullet with a `Removed` bullet naming the outgoing direct dependency. These are separate package-identity outcomes; do not add a redundant `Changed` switch bullet. Use `Changed` for provider or tooling migration context only when it describes an independently evidenced effect that the `Added` and `Removed` bullets do not already express.

For example, when the manifests prove that test-only Coverlet references were replaced:

```markdown
### Added

- Added `Microsoft.Testing.Extensions.CodeCoverage` for test coverage collection.

### Removed

- Removed `coverlet.collector` and `coverlet.msbuild` from test project dependencies.
```

State test/build-only scope when supported by conditions such as `IsTestProject` and asset metadata. Do not imply a library runtime or public API removal, invent consumer migration steps, or classify a release as major merely because `Removed` is populated.

## Verify before writing

Reconcile every surviving dependency removal against the target release's `Removed` section. Require each package identifier and any scope qualification needed for accuracy. Replacement prose under `Changed` alone fails this check. Preserve section order and punctuation, and consolidate existing removal bullets instead of appending duplicates on subsequent edits.

Check every rename, upgrade, and transitive-retention claim against its own evidence. Rewrite unsupported claims in existing draft bullets as well as newly generated text.
