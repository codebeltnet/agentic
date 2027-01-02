# Dependency changes

Read this when a dependency or version manifest is in the Step 4a inventory. Readers who scan `Removed` need to find every dependency that disappeared, so a replacement mentioned under `Changed` is not enough. This covers runtime, development, build, test, analyzer, and tool dependencies. Test-only scope is context to state, not a reason to omit a removal.

## Collect the manifest evidence

Manifests include `Directory.Packages.props`, `Directory.Build.props`, `*.csproj`, `*.fsproj`, `*.vbproj`, `package.json`, `pnpm-lock.yaml`, `yarn.lock`, `pom.xml`, `build.gradle`, `go.mod`, `go.sum`, `#:package` directives of file-based apps, and similar.

1. Discover them from committed and selected pending paths together, including deletions. Pending paths come from `git diff --cached --name-only`, `git diff --name-only`, and `git ls-files --others --exclude-standard`. They count even when `diff_range` is empty. Do not stage files to make Git show them.
2. Read the cumulative diff of every manifest: `git diff <diff_range> -- <manifest>`.
3. With all pending changes included, also compare the base with the working copy: `git diff <merge_base> -- <manifest>`, with a single endpoint. For a custom subset, reconstruct only that subset from committed content and its selected deltas.
4. Read included untracked manifests and shared imports in full, and compare their packages with the base and the other final manifests.
5. Record each exact package identity, the affected project or target framework, and its direct declarations and versions at the base and in the final state.

A deleted line alone does not prove that a dependency disappeared. A reference can move into a shared or untracked file, and a staged removal can be restored in the worktree.

## Classify each identity

| Evidence | Outcome |
|---|---|
| Absent at the base, in the final direct declarations | `Added`, also when it replaces another package. Describe a new integration capability only when metadata or source shows it. |
| At the base, absent from all final direct declarations | `Removed`, with its exact identifier. Related removals can share a bullet when every identifier is named. |
| Same identity, different version | `Changed`, one upgrade or downgrade. Account for every surviving version pair. |
| Removed from one project or target framework but still used by another | `Removed`, naming only that scope |
| Moved between a project file and shared or central configuration | No dependency outcome |
| Only an unused central version declaration was deleted | A declaration cleanup when relevant, not a removed dependency |
| Temporary, or restored before the final state | Omit |

The entity resolver classifies the manifest file as `Changed`. That never vetoes `Added` or `Removed` for a package inside it; validate the package from the manifest evidence.

## Switches, renames, and transitive packages

- Only publisher migration notes or package metadata prove a rename. Similar spelling, the same publisher, equal versions, adjacent diff lines, Git rename detection, and commit wording do not.
- Compare versions only within one identity. The incoming version is not an upgrade of the outgoing package. When continuity is unknown, say that the direct reference switched from A to B at its declared version, without a reason.
- Report the switch as one `Added` and one `Removed` bullet. Add a `Changed` bullet only for an independently evidenced effect that those two do not express.
- An integration, extension, or metapackage can depend on the package it replaces. Claim that the outgoing package is retained transitively, or absent from the resolved graph, only with evidence from a lockfile, resolved assets, or the exact version's dependency metadata for the affected project and target framework. Stale restore output is no proof. With such evidence, describe the removal as a removal of the direct reference and say what retains it. Without it, state only the direct-reference change.
- Do not claim that the project uses new APIs because a package makes them available.

For example, when the manifests prove that test-only Coverlet references were replaced:

```markdown
### Added

- Added `Microsoft.Testing.Extensions.CodeCoverage` for test coverage collection.

### Removed

- Removed `coverlet.collector` and `coverlet.msbuild` from test project dependencies.
```

State test or build scope when conditions such as `IsTestProject` or asset metadata support it. Do not imply a runtime or public API removal, invent migration steps, or call the release breaking because `Removed` is populated.

## Verify before writing

Check that every surviving removal is named under `Removed` with the scope it needs, and that every rename, upgrade, and transitive claim has its own evidence, in existing bullets as well as new ones. On later edits, consolidate existing bullets instead of appending duplicates.
