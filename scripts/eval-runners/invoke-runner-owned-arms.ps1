<#!
.SYNOPSIS
    Deterministically fans out runner-owned native Eval Worker arms.

.DESCRIPTION
    This helper is the runner-owned Phase 1 external-handoff surface. It is
    invoked exactly once by the external Eval Orchestrator, runs in the
    foreground, and returns one terminal JSON summary. It does not run during
    preparation, validation, CI, hooks, or reporting. It starts the selected
    package-local runner once per manifest arm, redirects each runner's sole
    JSON stdout directly to the manifest-declared execution_result path, and
    owns acceptance/terminal registration and orchestration state.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$IterationDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'runner-common.ps1')

try {
    $iteration = (Resolve-Path -LiteralPath $IterationDirectory -ErrorAction Stop).Path
    $assembly = Resolve-EvalRunnerCliAssembly
    $dotnet = Get-RunnerDotnetPath
    $previousPwsh = [Environment]::GetEnvironmentVariable('AGENTIC_EVAL_RUNNER_PWSH')
    [Environment]::SetEnvironmentVariable('AGENTIC_EVAL_RUNNER_PWSH', (Get-RunnerPowerShellPath))
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        if ($null -ne $assembly) {
            & $dotnet $assembly fanout --iteration $iteration
        } else {
            & $dotnet run --file (Join-Path $PSScriptRoot 'eval-runner.cs') -- fanout --iteration $iteration
        }
        exit $LASTEXITCODE
    } finally {
        [Environment]::SetEnvironmentVariable('AGENTIC_EVAL_RUNNER_PWSH', $previousPwsh)
    }
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 2
}
