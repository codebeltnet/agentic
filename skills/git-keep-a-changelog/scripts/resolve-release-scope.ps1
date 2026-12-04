# Thin adapter over resolve-release-scope.cs so existing callers keep the established PowerShell entry point.
[CmdletBinding()]
param(
    [Parameter()]
    [string] $Repository = '.',

    [Parameter()]
    [string] $BaseRef,

    [Parameter()]
    [string] $HeadRef = 'HEAD',

    # Release intent. Defaults to the version prefix of the branch behind HeadRef.
    [Parameter()]
    [string] $TargetVersion,

    # The operator states that the target version continues work that is already merged into the comparison branch.
    [Parameter()]
    [switch] $ContinueRelease,

    # JSON file with the distribution channels and the collected evidence (see references/release-lifecycle.md).
    [Parameter()]
    [string] $PublicationEvidence,

    # Opt-in GitHub Releases lookup. It runs only when the publication status decides the scope.
    [Parameter()]
    [switch] $CheckPublication,

    # Where the resolver writes its JSON progress snapshots.
    [Parameter()]
    [string] $ProgressFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$source = Join-Path $PSScriptRoot 'resolve-release-scope.cs'
$inputs = @(
    $source,
    (Join-Path $PSScriptRoot 'windows-owned-process.cs'),
    (Join-Path $PSScriptRoot 'ExecutableResolver.cs'),
    (Join-Path $PSScriptRoot 'ProgressFile.cs')
)

$dotnet = (Get-Command -Name 'dotnet' -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$resolvedDotnet = [System.IO.File]::ResolveLinkTarget($dotnet, $true)
$hostPath = if ($null -ne $resolvedDotnet) { $resolvedDotnet.FullName } else { $dotnet }
$sdkRoot = Join-Path (Split-Path -Parent $hostPath) 'sdk'
$sdks = if (Test-Path -LiteralPath $sdkRoot) { @(Get-ChildItem -LiteralPath $sdkRoot -Directory | ForEach-Object Name | Sort-Object -Culture '') } else { @() }

$fingerprint = [System.Collections.Generic.List[string]]::new()
foreach ($file in $inputs) {
    $fingerprint.Add((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash)
}
$fingerprint.Add($hostPath)
$fingerprint.Add($sdks -join ',')
$revision = [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($fingerprint -join "`n"))).Substring(0, 24).ToLowerInvariant()

function Find-CachedAssembly([string] $Root) {
    if (-not (Test-Path -LiteralPath $Root -PathType Container)) { return $null }
    return Get-ChildItem -LiteralPath $Root -Recurse -File -Filter 'resolve-release-scope.dll' -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.DirectoryName 'resolve-release-scope.runtimeconfig.json') -PathType Leaf } |
        Select-Object -First 1 -ExpandProperty FullName
}

$cacheRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'agentic-file-based-app-cache/resolve-release-scope'
$revisionDir = Join-Path $cacheRoot $revision
$assembly = Find-CachedAssembly $revisionDir

if (-not $assembly) {
    $staging = Join-Path $cacheRoot ('.staging-' + [Guid]::NewGuid().ToString('N'))
    try {
        [void](New-Item -ItemType Directory -Path $staging -Force)
        & $dotnet build $source --artifacts-path $staging --nologo -v quiet 1>$null 2>$null
        if ($LASTEXITCODE -eq 0 -and (Find-CachedAssembly $staging)) {
            try {
                [System.IO.Directory]::Move($staging, $revisionDir)
            } catch {
                Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
            }
            $assembly = Find-CachedAssembly $revisionDir
        } else {
            Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        }
    } catch {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$cliArgs = [System.Collections.Generic.List[string]]::new()
$cliArgs.Add('--repository'); $cliArgs.Add($Repository)
if (-not [string]::IsNullOrWhiteSpace($BaseRef)) { $cliArgs.Add('--base-ref'); $cliArgs.Add($BaseRef) }
$cliArgs.Add('--head-ref'); $cliArgs.Add($HeadRef)
if (-not [string]::IsNullOrWhiteSpace($TargetVersion)) { $cliArgs.Add('--target-version'); $cliArgs.Add($TargetVersion) }
if ($ContinueRelease) { $cliArgs.Add('--continue-release') }
if (-not [string]::IsNullOrWhiteSpace($PublicationEvidence)) { $cliArgs.Add('--publication-evidence'); $cliArgs.Add($PublicationEvidence) }
if ($CheckPublication) { $cliArgs.Add('--check-publication') }
if (-not [string]::IsNullOrWhiteSpace($ProgressFile)) { $cliArgs.Add('--progress-file'); $cliArgs.Add($ProgressFile) }

if ($assembly) {
    & $dotnet $assembly @cliArgs
} else {
    & $dotnet run --file $source -- @cliArgs
}
exit $LASTEXITCODE
