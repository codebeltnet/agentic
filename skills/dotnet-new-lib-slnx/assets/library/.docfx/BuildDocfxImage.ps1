#requires -Version 7.3
# Builds the framework-view documentation image with the shared codebeltnet/docfx builder and its
# orchestration script. Generated site, NGINX configuration and logs are written to .bot/docfx (ignored by Git).
[CmdletBinding()]
param([string] $Platform = 'linux/amd64,linux/arm64')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$builder = 'codebeltnet/docfx:2'
$tools = $null
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $version = minver -i -t v -v w
    $inputs = @()
    $signed = Test-Path -LiteralPath '{SNK_FILE}' -PathType Leaf
    if ($signed) { $inputs += '{SNK_FILE}' }

    docker pull --quiet $builder
    $id = docker image inspect --format '{{.Id}}' $builder
    $tools = [IO.Directory]::CreateTempSubdirectory('{REPO_SLUG}-docfx-tools-').FullName
    $container = docker create $id
    try { docker cp "${container}:/opt/docfx" $tools }
    finally { docker rm $container | Out-Null }

    & "$tools/docfx/tools/Build-FrameworkViewImage.ps1" -Builder $id -Image "{REPO_SLUG}-docfx:$version" -Platform $Platform `
        -Include $inputs -Properties @{ SignAssembly = "$signed"; SkipSignAssembly = "$(-not $signed)" }
}
finally {
    if ($tools) { Remove-Item -LiteralPath $tools -Recurse -Force -ErrorAction Ignore }
    Pop-Location
}
