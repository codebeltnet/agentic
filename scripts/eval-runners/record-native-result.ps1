<#!
.SYNOPSIS
    Records a native worker terminal envelope as the runner-owned raw result.

.DESCRIPTION
    This command is deterministic. It never starts a harness or a model. The
    external orchestrator uses it after a harness-native worker has finished so
    that the selected package runner, rather than the orchestrator, owns the
    eval-execution-result/1 serialization boundary.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Runner,
    [Parameter(Mandatory = $true)][string]$Run,
    [Parameter(Mandatory = $true)][string]$Profile,
    [Parameter(Mandatory = $true)][string]$NativeResult,
    [Parameter(Mandatory = $true)][string]$Output
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'runner-common.ps1')

try {
    $runPath = (Resolve-Path -LiteralPath $Run -ErrorAction Stop).Path
    $profilePath = (Resolve-Path -LiteralPath $Profile -ErrorAction Stop).Path
    $nativePath = (Resolve-Path -LiteralPath $NativeResult -ErrorAction Stop).Path
    $outputPath = [IO.Path]::GetFullPath($Output, (Get-Location).Path)
    $summary = Invoke-EvalRunnerCli -ArgumentList @(
        'record-native-result', '--runner', $Runner, '--run', $runPath,
        '--profile', $profilePath, '--native-result', $nativePath,
        '--output', $outputPath, '--tools-root', $PSScriptRoot
    )
    Write-RunnerJson -Value $summary -AsOutput
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 2
}
