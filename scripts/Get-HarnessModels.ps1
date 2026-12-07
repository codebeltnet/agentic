<#
.SYNOPSIS
    Lists current model selectors for a supported eval harness.

.DESCRIPTION
    Thin parameter-forwarding shim to `agentic-tooling eval-models`.
#>
[CmdletBinding()]
param(
    [string]$Runner,

    [string]$CatalogPath,

    [string]$RequireModel,

    [switch]$Refresh
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'agentic-tooling.ps1')
$assembly = Resolve-AgenticToolingAssembly -Quiet
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$arguments = [System.Collections.Generic.List[string]]::new()
$arguments.Add('eval-models')
$arguments.Add('--repository-root')
$arguments.Add($repositoryRoot)
if (-not [string]::IsNullOrWhiteSpace($Runner)) {
    $arguments.Add('--runner')
    $arguments.Add($Runner)
}
if (-not [string]::IsNullOrWhiteSpace($CatalogPath)) {
    $arguments.Add('--catalog-path')
    $arguments.Add($CatalogPath)
}
if (-not [string]::IsNullOrWhiteSpace($RequireModel)) {
    $arguments.Add('--require-model')
    $arguments.Add($RequireModel)
}
if ($Refresh) {
    $arguments.Add('--refresh')
}

& dotnet $assembly @arguments
exit $LASTEXITCODE
