#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../file-based-app.ps1')

$validator = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot '../../skills/dotnet-docfx-digest/scripts/docfx.cs')
if ($validator.Mode -ne 'cached-assembly' -or -not $validator.Assembly) {
    throw "Expected cached-assembly mode for DocFX validator, got '$($validator.Mode)'."
}

$tests = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot 'docfx-integration-tests.cs')
& $tests.Executable @($tests.ArgumentPrefix + @($validator.Assembly))
exit $LASTEXITCODE
