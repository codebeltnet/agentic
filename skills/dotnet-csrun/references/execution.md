# One manifest, two transports

Check Docker daemon availability, selected image SDK/runtime inventory, and engine labels before promising execution. [Docker documentation](https://hub.docker.com/r/codebeltnet/csrun) and [upstream container guidance](https://github.com/codebeltnet/csrun#disposable-container-execution) describe official images. Registry tags inspected on 2026-11-16 include `10`, `11`, and `10-11`; these identify environments, not engine releases.

| Target | Suitable environment |
| --- | --- |
| net10.0 | :10 or :10-11 |
| net11.0 | :11 or :10-11 |
| Omitted framework | Engine's supported GA LTS default; currently net10.0. :11 alone cannot supply its runtime. |
| Windows-specific code | Compatible native Windows environment; Linux images cannot establish Windows behavior. |

Never fix a mismatch by changing the target. The engine validates support against Microsoft's release metadata; unavailable metadata and a stale/missing cache can block execution. It installs no SDKs and performs no implicit runtime roll-forward.

The paired wrappers fetch the latest stable csrun release from GitHub and check the asset SHA-256 digest before execution. The Docker wrapper streams the verified asset and UTF-8 manifest over stdin and runs the asset in a Linux image that provides PowerShell and the target SDK. Metadata and uncached NuGet restores need network access.

## Cached engine resolution for skill verification

During skill-driven verification, repairs, and multi-example or parallel sweeps, do not execute the GitHub-fetching wrapper repeatedly per example: `GET https://api.github.com/repos/codebeltnet/csrun/releases/latest` is subject to GitHub's 60-requests/hour unauthenticated REST rate limit and burst abuse detection. Instead, resolve the verified engine once with `scripts/sample-tools.cs` (`resolve-engine`), then pass `--engine-path <path>` to `pair` for verification execution only:

```console
dotnet run --file "<resolved-skill-dir>/scripts/sample-tools.cs" -- resolve-engine
dotnet run --file "<resolved-skill-dir>/scripts/sample-tools.cs" -- pair --manifest-file "<manifest.json>" --image codebeltnet/csrun:10 --engine-path "<engine-path>"
dotnet run --file "<resolved-skill-dir>/scripts/sample-tools.cs" -- pair --manifest-file "<manifest.json>" --image codebeltnet/csrun:10
```

`resolve-engine` fetches the latest stable `csrun.ps1`, verifies its SHA-256 digest against the release asset metadata, and caches it with its tag, digest, ETag, and timestamp in a private user-owned cache outside any repository (`%LOCALAPPDATA%/codebeltnet/csrun-cache` on Windows, `$HOME/.cache/codebeltnet/csrun-cache` on Unix; override with `--cache-directory` or `CSRUN_CACHE_DIR`). Progress and heartbeats stream to stderr (with optional `--progress-file <path>`), while stdout carries only JSON. Subsequent calls within the freshness window (default 60 minutes) re-verify the local file's SHA-256 and reuse it with zero GitHub calls. Expired entries revalidate with `If-None-Match` (`304 Not Modified` does not consume GitHub REST quota), concurrent callers serialize on a cache lock, and rate-limited (`403`/`429`) revalidations fall back to an existing SHA-256-verified cached copy with a warning citing the cached tag and digest. Always generate final developer-facing and published artifacts **without** `--engine-path` so they remain self-contained and continue to fetch and verify from GitHub.

Record `docker image inspect codebeltnet/csrun:10 --format '{{json .Config.Labels}}'` and `docker image inspect codebeltnet/csrun:10 --format '{{json .RepoDigests}}'` where reproducibility matters. Tags are mutable and cached images persist until updated. A registry-confirmed digest pin improves identity; never invent one. Engine release/hash labels and SDK/runtime inventories are separate identities. Use `docker run --rm --entrypoint dotnet codebeltnet/csrun:10 --list-sdks` and `--list-runtimes` to inspect them.

## Independent environment selection

Probe native SDK/runtime and a trusted engine separately from Docker daemon/Linux-container/image availability. A missing native prerequisite must not block Docker; an unavailable Docker daemon must not block native. Use either available compatible path. If both are available, verify both where practical and compare the same expected behavior, especially when source quoting or transport parity is material. If neither is available, generate both complete templates and report each as Unverified with its concrete prerequisites. Never claim that shared manifests prove an unexecuted transport.

Keep four versions distinct: manifest `schemaVersion`, target TFM, SDK environment, and engine release/hash. Check the publisher's current tags before delivery. Record the observed image digest for the SDK environment and the downloaded engine release and digest separately.

Registry inspection on 2026-11-17 found SDK selectors `10`, `10.0`, `10.0.404`, `11`, `11.0`, `11.0.100`, `10-11`, `10.0-11.0`, and `10.0.404-11.0.100`, with no engine-versioned tag. The SDK patch selectors still do not pin the engine. This is an observation, not a substitute for checking current tags.

## Native execution

Prefer a previously obtained, reviewed local engine: `& ./csrun.ps1 -ManifestJson $manifest`. Native execution requires PowerShell 7 and the appropriate installed SDK/runtime; applicable `global.json` can influence SDK selection. When a remote option is useful, explain that downloading and running the publisher's script and C#/NuGet build inputs grants them the developer's permissions. It is not sandboxed.

```powershell
& ([scriptblock]::Create((irm 'https://github.com/codebeltnet/csrun/releases/latest/download/csrun.ps1'))) -ManifestJson $manifest
$code = $LASTEXITCODE
if ($code -ne 0) { throw "csrun execution failed with exit code $code." }
```

The delivered native block must include its own complete manifest, not merely this transport line. Use the paired generator in [presentation](presentation.md). Do not use `irm | iex` to pass parameters. Latest is mutable; retain a trusted release asset/hash for stronger reproduction. No global tool, template, or new CLI is required.

A compatible SDK/container cannot fix a source topology that needs separate application and test assemblies. Distinguish this execution-model limitation from environment prerequisites using [feasibility and recovery](feasibility.md); preserve source and framework in either diagnosis.
