#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Runs the complete deterministic validation matrix locally, in parallel.

.DESCRIPTION
    Transitional entry point. The scheduler is implemented in .NET as `agentic-tooling validate-local`
    (tooling/src/Agentic.Tooling/Validation); this script only forwards its established parameters to it,
    so existing callers keep working until they move to the .NET command directly.

    The CI workflow (.github/workflows/validate-skill-templates.yml) is the coverage source of truth: every
    `{ name, script, suite }` entry is one suite, run as its own process with bounded concurrency, a per-suite
    timeout that kills the whole process tree, terminal-marker verification, a per-suite log, and an atomic
    summary.json (schema codebeltnet/agentic/local-validation/1). Progress and heartbeats go to stderr and to
    <OutputRoot>/progress.json; stdout receives the summary path. Exit 0 only when every suite passed verified.

.PARAMETER MaxConcurrency
    Maximum number of suites executing at the same time. Defaults to the processor count.

.PARAMETER TimeoutSeconds
    Per-suite wall-clock budget. Use 0 to disable.

.PARAMETER DeadlineSeconds
    Wall-clock budget for the entire run. Use 0 to disable.

.PARAMETER OutputRoot
    Directory that receives the logs, summary.json and progress.json. Defaults to <repo>/.bot/validation-workspace.
    Paths inside the repository must stay under `.bot/`.

.PARAMETER WorkflowPath
    Workflow file that defines the suite matrix. Defaults to the repository CI workflow.

.PARAMETER RepositoryRoot
    Repository root the matrix script paths are resolved against. Defaults to the parent of the script directory.

.PARAMETER ListSuites
    Print the resolved suite matrix and exit without running anything.

.EXAMPLE
    pwsh -NoProfile -File ./scripts/validate-local.ps1
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 128)][int]$MaxConcurrency = [Environment]::ProcessorCount,
    [ValidateRange(0, 86400)][int]$TimeoutSeconds = 900,
    [ValidateRange(0, 86400)][int]$DeadlineSeconds = 0,
    [string]$OutputRoot,
    [string]$WorkflowPath,
    [string]$RepositoryRoot,
    [switch]$ListSuites
)

$ErrorActionPreference = 'Stop'
$tooling = (Resolve-Path (Join-Path $PSScriptRoot '../tooling')).Path
$projectDirectory = Join-Path $tooling 'src/Agentic.Tooling'
$project = Join-Path $projectDirectory 'Agentic.Tooling.csproj'
$assembly = Join-Path $projectDirectory 'bin/Release/net10.0/agentic-tooling.dll'
$stamp = Join-Path $projectDirectory 'obj/validate-local.build-inputs'

# `dotnet run` re-evaluates the project on every call, so the shim runs the built assembly and asks MSBuild to build
# only when something that can change the build differs from the last successful build: the content of every project
# input (additions, edits, deletions and renames, whatever their timestamps), the MSBuild, package and SDK
# configuration under tooling/, and the .NET host with its installed SDKs. MSBuild's own incremental build then
# decides what to recompile.
function Get-BuildInputFingerprint {
    $inputs = @(Get-ChildItem -LiteralPath $projectDirectory -Recurse -File -Force |
            Where-Object { [System.IO.Path]::GetRelativePath($projectDirectory, $_.FullName) -notmatch '^(bin|obj)[\\/]' }) +
        @(Get-ChildItem -LiteralPath $tooling -File -Force |
            Where-Object { $_.Name -match '^(Directory\.(Build|Packages)\.(props|targets)|global\.json|nuget\.config)$' }) +
        @(Get-Item -LiteralPath (Join-Path $PSScriptRoot 'eval-runners/windows-owned-process.cs'), (Join-Path $PSScriptRoot 'eval-runners/eval-readiness.cs'))
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($file in @($inputs | Sort-Object { [System.IO.Path]::GetRelativePath($tooling, $_.FullName) } -Culture '')) {
        $lines.Add(('{0} {1}' -f ([System.IO.Path]::GetRelativePath($tooling, $file.FullName) -replace '\\', '/'), (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash))
    }
    # A new, removed or different SDK can change the compiler and analyzers. Listing the host's SDK directories is
    # far cheaper than `dotnet --version`; installing an unrelated SDK costs one incremental build at most.
    $dotnet = (Get-Command -Name 'dotnet' -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $resolved = [System.IO.File]::ResolveLinkTarget($dotnet, $true)
    $hostPath = if ($null -ne $resolved) { $resolved.FullName } else { $dotnet }
    $sdkRoot = Join-Path (Split-Path -Parent $hostPath) 'sdk'
    $sdks = if (Test-Path -LiteralPath $sdkRoot) { @(Get-ChildItem -LiteralPath $sdkRoot -Directory | ForEach-Object Name | Sort-Object -Culture '') } else { @() }
    $lines.Add("host $hostPath")
    $lines.Add("sdks $($sdks -join ',')")
    $bytes = [System.Text.Encoding]::UTF8.GetBytes(($lines -join "`n"))
    return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes))
}

# One build at a time per tooling directory, so concurrent callers never race on bin/ and obj/.
$mutexName = 'agentic-tooling-build-' + [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($tooling.ToLowerInvariant())))[0..15] -join ''
$mutex = [System.Threading.Mutex]::new($false, $mutexName)
try {
    try { [void]$mutex.WaitOne() } catch [System.Threading.AbandonedMutexException] { }
    try {
        $fingerprint = Get-BuildInputFingerprint
        $previous = if (Test-Path -LiteralPath $stamp -PathType Leaf) { [System.IO.File]::ReadAllText($stamp).Trim() } else { $null }
        if (-not (Test-Path -LiteralPath $assembly -PathType Leaf) -or $previous -ne $fingerprint) {
            $clock = [System.Diagnostics.Stopwatch]::StartNew()
            [Console]::Error.WriteLine('[START] agentic-tooling build | inputs changed since the last successful build')
            $buildOutput = & dotnet build $project --configuration Release --verbosity quiet --nologo 2>&1
            if ($LASTEXITCODE -ne 0) {
                $buildOutput | ForEach-Object { [Console]::Error.WriteLine([string]$_) }
                [Console]::Error.WriteLine(('[FAILED] agentic-tooling build | exit {0} after {1:0.0} s' -f $LASTEXITCODE, $clock.Elapsed.TotalSeconds))
                exit $LASTEXITCODE
            }
            # Recorded only after success, so a failed or interrupted build is retried on the next call.
            $stampDirectory = Split-Path -Parent $stamp
            if (-not (Test-Path -LiteralPath $stampDirectory)) { New-Item -ItemType Directory -Path $stampDirectory -Force | Out-Null }
            $pending = "$stamp.$PID.tmp"
            [System.IO.File]::WriteAllText($pending, $fingerprint)
            Move-Item -LiteralPath $pending -Destination $stamp -Force
            [Console]::Error.WriteLine(('[COMPLETE] agentic-tooling build | {0:0.0} s' -f $clock.Elapsed.TotalSeconds))
        }
    } finally {
        $mutex.ReleaseMutex()
    }
} finally {
    $mutex.Dispose()
}

$arguments = @(
    $assembly,
    'validate-local',
    '--repository-root', $(if ($RepositoryRoot) { $RepositoryRoot } else { Join-Path $PSScriptRoot '..' }),
    '--max-concurrency', $MaxConcurrency,
    '--timeout-seconds', $TimeoutSeconds,
    '--deadline-seconds', $DeadlineSeconds
)
if ($OutputRoot) { $arguments += @('--output-root', $OutputRoot) }
if ($WorkflowPath) { $arguments += @('--workflow-path', $WorkflowPath) }
if ($ListSuites) { $arguments += '--list-suites' }

& dotnet @arguments
exit $LASTEXITCODE
