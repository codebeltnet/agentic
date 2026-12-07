<#
.SYNOPSIS
    Prepares portable with-skill and baseline eval prompts for a repo-managed skill, and collects externally produced results.

.DESCRIPTION
    Thin parameter-forwarding shim to `agentic-tooling prepare-evals`.
    Never executes a prompt, never spawns an agent, and never calls a model.
#>
[CmdletBinding(DefaultParameterSetName = 'Prepare')]
param(
    [Parameter(ParameterSetName = 'Prepare', Mandatory = $true, Position = 0)]
    [string]$Skill,

    [Parameter(ParameterSetName = 'Prepare')]
    [int[]]$Eval,

    [Parameter(ParameterSetName = 'Prepare')]
    [int]$Iteration,

    [Parameter(ParameterSetName = 'Changed', Mandatory = $true)]
    [switch]$Changed,

    [Parameter(ParameterSetName = 'Changed')]
    [string]$Base,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [string]$OutputRoot,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [int]$MaxInlineBytes = 120000,

    [ValidateSet('entrypoint', 'full-inline')]
    [string]$SkillExposure = 'entrypoint',

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [switch]$Force,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [string]$Runner,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [string]$Model,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [switch]$CodebeltReference,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [string]$ModelCatalogPath,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [string]$ReasoningEffort,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [string]$ConfigurationProfile = 'isolated-default',

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [string]$ToolProfile = 'default',

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [ValidateRange(1, 86400)]
    [int]$TimeoutSeconds = 900,

    [Parameter(ParameterSetName = 'Prepare')]
    [Parameter(ParameterSetName = 'Changed')]
    [ValidateRange(1, 128)]
    [int]$Concurrency = 16,

    [Parameter(ParameterSetName = 'Collect', Mandatory = $true)]
    [string]$CollectResults
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'agentic-tooling.ps1')
$assembly = Resolve-AgenticToolingAssembly -Quiet
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$arguments = [System.Collections.Generic.List[string]]::new()
$arguments.Add('prepare-evals')
$arguments.Add('--repository-root')
$arguments.Add($repositoryRoot)
$arguments.Add('--working-directory')
$arguments.Add((Get-Location).Path)

switch ($PSCmdlet.ParameterSetName) {
    'Collect' {
        $arguments.Add('--collect-results')
        $arguments.Add($CollectResults)
    }
    'Changed' {
        $arguments.Add('--changed')
        if (-not [string]::IsNullOrWhiteSpace($Base)) {
            $arguments.Add('--base')
            $arguments.Add($Base)
        }
    }
    default {
        $arguments.Add('--skill')
        $arguments.Add($Skill)
        if ($PSBoundParameters.ContainsKey('Eval')) {
            foreach ($evalId in @($Eval)) {
                $arguments.Add('--eval')
                $arguments.Add([string]$evalId)
            }
        }
        if ($PSBoundParameters.ContainsKey('Iteration')) {
            $arguments.Add('--iteration')
            $arguments.Add([string]$Iteration)
        }
    }
}

if ($PSCmdlet.ParameterSetName -ne 'Collect') {
    if (-not [string]::IsNullOrWhiteSpace($OutputRoot)) {
        $arguments.Add('--output-root')
        $arguments.Add($OutputRoot)
    }
    $arguments.Add('--max-inline-bytes')
    $arguments.Add([string]$MaxInlineBytes)
    $arguments.Add('--skill-exposure')
    $arguments.Add($SkillExposure)
    if ($Force) { $arguments.Add('--force') }
    if (-not [string]::IsNullOrWhiteSpace($Runner)) {
        $arguments.Add('--runner')
        $arguments.Add($Runner)
    }
    if (-not [string]::IsNullOrWhiteSpace($Model)) {
        $arguments.Add('--model')
        $arguments.Add($Model)
    }
    if ($CodebeltReference) { $arguments.Add('--codebelt-reference') }
    if (-not [string]::IsNullOrWhiteSpace($ModelCatalogPath)) {
        $arguments.Add('--model-catalog-path')
        $arguments.Add($ModelCatalogPath)
    }
    if (-not [string]::IsNullOrWhiteSpace($ReasoningEffort)) {
        $arguments.Add('--reasoning-effort')
        $arguments.Add($ReasoningEffort)
    }
    $arguments.Add('--configuration-profile')
    $arguments.Add($ConfigurationProfile)
    $arguments.Add('--tool-profile')
    $arguments.Add($ToolProfile)
    $arguments.Add('--timeout-seconds')
    $arguments.Add([string]$TimeoutSeconds)
    $arguments.Add('--concurrency')
    $arguments.Add([string]$Concurrency)
    if ($PSBoundParameters.ContainsKey('Concurrency')) {
        $arguments.Add('--concurrency-explicit')
    }
}

& dotnet $assembly @arguments
exit $LASTEXITCODE
