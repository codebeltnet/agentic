#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../file-based-app.ps1')

$validator = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot '../../skills/dotnet-docfx-digest/scripts/docfx.cs')
if (-not $validator.Assembly) {
    throw 'Could not build the DocFX validator assembly for in-process reporting tests.'
}

$tests = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot 'docfx-reporting-tests.cs')
& $tests.Executable @($tests.ArgumentPrefix + @($validator.Assembly))
exit $LASTEXITCODE
