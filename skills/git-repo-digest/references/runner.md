# Runner behavior

Explains what the `digest` runner does, so that you can judge a failure or a surprising result.

## Options

```text
--progress-file <path>   Write atomic JSON progress snapshots to a separate file (refuses paths inside --output-root or --workspace)
--quiet                  Suppress routine stderr progress and heartbeats while keeping terminal status
--no-heartbeat           Suppress periodic stderr heartbeat lines
--heartbeat-seconds <n>  Heartbeat interval in seconds (1-300, default 10)
--max-parallel <n>       Bound parallel external clones and executable Basic usage validation (1-8)
--timeout-seconds <n>    Cancel the overall digest or validation run after N seconds (1-1800)
```

A host can also set the validation concurrency with `GIT_REPO_DIGEST_VALIDATE_PARALLELISM`.

## Packages and tests

- The runner makes one shallow clone of the digest repository. Source projects live under `src/`, owned tests under `test/`, and owned test projects are named after the package plus `.Tests` for libraries or `.FunctionalTests` for apps. It does not scan `tests/` or suffixes such as `.UnitTests` and `.IntegrationTests`.
- It prefers a dedicated test project, then a single unambiguous direct project reference. When only tests of downstream packages match a shared name prefix, `Test path` stays undiscovered instead of borrowing another package's tests.
- Files under `src/` are source evidence even when a name ends in `Test`, such as `WebHostTest`. Test evidence comes only from the discovered owned `test/` path.

## Evidence

- The packer is local C# code. It takes the tracked files from `git ls-files`, applies the runner's classifiers, keeps text files and writes stable XML. It needs no Node/npm, Repomix, browser automation or public packing service, and produces no token counts, compression summaries, GitHub search results or Secretlint results.
- It skips generated and low-signal files such as `GlobalSuppressions.cs`. Do not recreate them or infer claims from them.

## External usage

- The runner uses only the repositories that the user supplied, with one shallow clone each, and never searches GitHub; do not do that instead.
- It fails before any prose is written when one of them cannot be cloned or inspected, and rejects one that normalizes to the digest repository.
- A project counts when it references the package, or a discovered package that transitively references it, in its `.csproj` or the nearest ancestor `Directory.Build.props` or `Directory.Build.targets`. MSBuild conditions on these references are not evaluated. A C# file from a source or test project is packed only when it also contains a strong marker of the package, such as its id or namespace; matches of public symbols then affect only the ranking.

## Title and documentation links

- The index title comes from a literal `<Product>` in the root `Directory.Build.props`, then from one on the most-referenced top-level packable `.csproj`. Without either, generation fails instead of using `repo-id`.
- The documentation host comes from `PackageProjectUrl` first. When package URLs built from it do not return `200 OK`, the runner uses exact documentation links from `README.md` or `.nuget/<PackageName>/README.md` that pass its host filter, including emoji-prefixed Documentation headings and "More documentation..." blocks before Related Packages.
- Package API paths come from the `metadata[].dest` entries in `.docfx/**/docfx.json` that name the package, with the namespaces declared under `src/<PackageName>/**/*.cs` as further page candidates. A package without a DocFX API entry gets the docs root of `result/Index.md`.
- Only URLs that return `200 OK` are emitted, never a repository `#readme` fallback. Generation fails before prose is written when none does.
