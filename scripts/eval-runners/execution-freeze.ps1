<#!
.SYNOPSIS
    Shared immutable raw-evidence freeze and validation helpers.

.DESCRIPTION
    The freeze is created only after every Phase 1 arm has a terminal,
    runner-produced result.  It records the exact manifest destinations and
    hashes of those results and every raw artifact they reference.  Later
    bridge, grading, and reporting operations validate this ledger; none of
    them can replace it when a file changes. The package-local eval runner
    (eval-runner.cs) creates and verifies the freeze; these functions call it.
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Get-Command Get-RunnerSchemaNames -ErrorAction SilentlyContinue)) {
    . (Join-Path $PSScriptRoot 'runner-common.ps1')
}
if (-not (Get-Command Get-ManifestRunRecords -ErrorAction SilentlyContinue)) {
    . (Join-Path $PSScriptRoot 'manifest-paths.ps1')
}

function Get-ExecutionFreezePath {
    param(
        [Parameter(Mandatory = $true)][string]$IterationDirectory,
        [string]$RelativePath = 'execution-freeze.json'
    )

    Assert-SafeRelativePath -RelativePath $RelativePath -FieldName 'execution freeze path'
    return [System.IO.Path]::GetFullPath((Join-Path ((Resolve-Path -LiteralPath $IterationDirectory -ErrorAction Stop).Path) ($RelativePath -replace '/', [System.IO.Path]::DirectorySeparatorChar)))
}

function Get-FreezeArmKey {
    param([Parameter(Mandatory = $true)][object]$Record)

    return ('arm-{0}-{1}' -f [int]$Record.EvalId, [string]$Record.Configuration)
}

function Get-OrchestrationCompletedEntries {
    param([AllowNull()][object]$State)

    if ($null -eq $State) { return @() }
    $completed = Get-JsonProperty -Object $State -Name 'completed' -Default $null
    if ($null -eq $completed) { return @() }

    return @((Get-JsonPropertyNames -Object $completed | Sort-Object) | ForEach-Object {
        $entry = Get-JsonProperty -Object $completed -Name ([string]$_) -Default $null
        if ($null -ne $entry) { $entry }
    })
}

function Test-FanoutPhase1Success {
    param([Parameter(Mandatory = $true)][object]$Aggregate)

    return (
        [int](Get-JsonProperty -Object $Aggregate -Name 'terminal_count' -Default 0) -eq [int](Get-JsonProperty -Object $Aggregate -Name 'expected_count' -Default 0) -and
        [int](Get-JsonProperty -Object $Aggregate -Name 'completed_count' -Default 0) -eq [int](Get-JsonProperty -Object $Aggregate -Name 'expected_count' -Default 0) -and
        [int](Get-JsonProperty -Object $Aggregate -Name 'failed_count' -Default 0) -eq 0 -and
        [int](Get-JsonProperty -Object $Aggregate -Name 'timed_out_count' -Default 0) -eq 0 -and
        [int](Get-JsonProperty -Object $Aggregate -Name 'cancelled_count' -Default 0) -eq 0 -and
        [int](Get-JsonProperty -Object $Aggregate -Name 'incompatible_count' -Default 0) -eq 0 -and
        [int](Get-JsonProperty -Object $Aggregate -Name 'evidence_validation_failed_count' -Default 0) -eq 0
    )
}

function Get-FanoutPhase1Aggregate {
    param(
        [Parameter(Mandatory = $true)][int]$ExpectedCount,
        [AllowNull()][object]$State
    )

    $entries = @(Get-OrchestrationCompletedEntries -State $State)
    $aggregate = [ordered]@{
        expected_count = $ExpectedCount
        terminal_count = $entries.Count
        completed_count = @($entries | Where-Object { [string](Get-JsonProperty -Object $_ -Name 'status' -Default '') -eq 'completed' }).Count
        failed_count = @($entries | Where-Object { [string](Get-JsonProperty -Object $_ -Name 'status' -Default '') -eq 'failed' }).Count
        timed_out_count = @($entries | Where-Object { [string](Get-JsonProperty -Object $_ -Name 'status' -Default '') -eq 'timed_out' }).Count
        cancelled_count = @($entries | Where-Object { [string](Get-JsonProperty -Object $_ -Name 'status' -Default '') -eq 'cancelled' }).Count
        incompatible_count = @($entries | Where-Object { [string](Get-JsonProperty -Object $_ -Name 'status' -Default '') -eq 'incompatible' }).Count
        evidence_validation_failed_count = @($entries | Where-Object {
                [string](Get-JsonProperty -Object (Get-JsonProperty -Object $_ -Name 'evidence_validation' -Default $null) -Name 'status' -Default '') -ne 'passed'
            }).Count
    }
    $aggregate.status = if (Test-FanoutPhase1Success -Aggregate $aggregate) { 'completed' } else { 'failed' }
    return $aggregate
}

function Format-FanoutPhase1Aggregate {
    param([Parameter(Mandatory = $true)][object]$Aggregate)

    $orderedFields = @(
        'expected_count',
        'terminal_count',
        'completed_count',
        'failed_count',
        'timed_out_count',
        'cancelled_count',
        'incompatible_count',
        'evidence_validation_failed_count'
    )
    return [string]::Join(', ', @($orderedFields | ForEach-Object {
                "$_=$(Get-JsonProperty -Object $Aggregate -Name $_ -Default 0)"
            }))
}

function Assert-FanoutPhase1Success {
    param(
        [Parameter(Mandatory = $true)][object]$Aggregate,
        [string]$MessagePrefix = 'Phase 1'
    )

    if (-not (Test-FanoutPhase1Success -Aggregate $Aggregate)) {
        throw "$MessagePrefix completion gate failed: $(Format-FanoutPhase1Aggregate -Aggregate $Aggregate)."
    }
    return $true
}

function Write-ExecutionFreeze {
    # Writes the freeze document once for a caller that already proved every worker terminal. The eval runner creates
    # it, because creation and verification must fingerprint the orchestration state with the same implementation.
    param(
        [Parameter(Mandatory = $true)][string]$IterationDirectory,
        [string]$RelativePath = 'execution-freeze.json'
    )

    $iterationPath = (Resolve-Path -LiteralPath $IterationDirectory -ErrorAction Stop).Path
    return Invoke-EvalRunnerCli -ArgumentList @('write-freeze', '--iteration', $iterationPath, '--path', $RelativePath)
}

function Assert-ExecutionFreeze {
    # The eval runner verifies the freeze, every frozen raw result and artifact, and the orchestration-state
    # fingerprint. This wrapper only reads back the verified files its callers consume.
    param(
        [Parameter(Mandatory = $true)][string]$IterationDirectory,
        [string]$RelativePath = 'execution-freeze.json',
        [switch]$RequireOrchestrationState
    )

    $iterationPath = (Resolve-Path -LiteralPath $IterationDirectory -ErrorAction Stop).Path
    $arguments = @('verify-freeze', '--iteration', $iterationPath, '--path', $RelativePath)
    if ($RequireOrchestrationState) { $arguments += '--require-orchestration-state' }
    $verification = Invoke-EvalRunnerCli -ArgumentList $arguments

    $manifest = Read-RunnerJson -Path (Join-Path $iterationPath 'manifest.json')
    $statePath = Join-Path $iterationPath 'orchestration-state.json'
    $aggregate = Get-JsonProperty -Object $verification -Name 'aggregate' -Default $null
    return [pscustomobject]@{
        Path = [string]$verification.execution_freeze
        Freeze = Read-RunnerJson -Path ([string]$verification.execution_freeze)
        Manifest = $manifest
        Profile = Resolve-ExecutionProfile -ProfilePath (Join-Path $iterationPath 'execution-profile.json')
        Records = @(Get-ManifestRunRecords -IterationDirectory $iterationPath -Manifest $manifest | Sort-Object EvalId, Configuration)
        State = if (Test-Path -LiteralPath $statePath -PathType Leaf) { Read-RunnerJson -Path $statePath } else { $null }
        Aggregate = $aggregate
        PhaseOneSuccess = if ($null -eq $aggregate) { $null } else { [bool]$verification.phase_one_success }
    }
}
