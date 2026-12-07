<#!
.SYNOPSIS
    Closes Phase 1 by writing the package execution-freeze.json ledger.

.DESCRIPTION
    This is the shared deterministic boundary for orchestrator-owned packages.
    It requires every worker to be terminal, the package-local runner tools to
    be unchanged and the selected runner identity to be proven; it never
    overwrites an existing freeze and never repairs raw evidence. The
    package-local eval runner (`eval-runner freeze`) performs the work.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$IterationDirectory,
    [string]$OrchestrationStatePath = 'orchestration-state.json'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'runner-common.ps1')

try {
    $iteration = (Resolve-Path -LiteralPath $IterationDirectory -ErrorAction Stop).Path
    $summary = Invoke-EvalRunnerCli -ArgumentList @('freeze', '--iteration', $iteration, '--state', $OrchestrationStatePath)
    Write-RunnerJson -Value $summary -AsOutput
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 2
}
