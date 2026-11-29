#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../file-based-app.ps1')

# Verify file-based-app.ps1 invalidates its cached assembly when an #:include source file changes.
$includeTestRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('fba-include-' + [Guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path (Join-Path $includeTestRoot 'parts') -Force | Out-Null
    $entryPath = Join-Path $includeTestRoot 'entry.cs'
    $partPath = Join-Path $includeTestRoot 'parts/part.cs'
    Set-Content -LiteralPath $entryPath -Value @'
#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property PublishAot=false
#:include parts/*.cs
Console.WriteLine(Part.Token);
'@
    Set-Content -LiteralPath $partPath -Value 'internal static class Part { public const string Token = "rev-1"; }'

    $first = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($first.Mode -ne 'cached-assembly') {
        throw "Expected cached-assembly mode for included file-based app, got '$($first.Mode)'."
    }
    $firstOutput = (& $first.Executable @($first.ArgumentPrefix) | Out-String).Trim()
    if ($firstOutput -ne 'rev-1') {
        throw "Expected 'rev-1' from included file-based app, got '$firstOutput'."
    }

    Set-Content -LiteralPath $partPath -Value 'internal static class Part { public const string Token = "rev-2"; }'
    $second = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($second.Assembly -eq $first.Assembly) {
        throw 'Expected Get-FileBasedAppCommand to invalidate its cache when an #:include source file changed.'
    }
    $secondOutput = (& $second.Executable @($second.ArgumentPrefix) | Out-String).Trim()
    if ($secondOutput -ne 'rev-2') {
        throw "Expected 'rev-2' after included file change, got '$secondOutput'."
    }
} finally {
    Remove-Item -LiteralPath $includeTestRoot -Recurse -Force -ErrorAction SilentlyContinue
}

$validator = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot '../../skills/dotnet-docfx-digest/scripts/docfx.cs')
if (-not $validator.Assembly) {
    throw 'Could not build the DocFX validator assembly for unit tests.'
}

$tests = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot 'docfx-unit-tests.cs')
& $tests.Executable @($tests.ArgumentPrefix + @($validator.Assembly))
exit $LASTEXITCODE
