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
. (Join-Path $PSScriptRoot 'agentic-tooling.ps1')
$assembly = Resolve-AgenticToolingAssembly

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
