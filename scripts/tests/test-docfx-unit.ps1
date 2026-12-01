#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../file-based-app.ps1')

function Invoke-TestApp {
    param([Parameter(Mandatory = $true)]$Command)
    $out = (& $Command.Executable @($Command.ArgumentPrefix) | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "Test file-based app exited with code $LASTEXITCODE (mode=$($Command.Mode)): $out"
    }
    return $out
}

# Verify file-based-app.ps1 cache lifecycle, invalidation, and unsafe-input bypass behavior.
$cacheTestRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('fba-cache-tests-' + [Guid]::NewGuid().ToString('N'))
try {
    # 1. Explicit #:include, included-file change, and A -> B -> A lifecycle in same session
    $explicitDir = Join-Path $cacheTestRoot 'explicit'
    New-Item -ItemType Directory -Path (Join-Path $explicitDir 'parts') -Force | Out-Null
    $entryPath = Join-Path $explicitDir 'entry.cs'
    $partPath = Join-Path $explicitDir 'parts/part.cs'

    $entryRevA = @'
#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property PublishAot=false
#:include parts/part.cs
#if AMBIENT_TWO
var ambient = "ambient-2";
#elif AMBIENT_ONE
var ambient = "ambient-1";
#else
var ambient = "default";
#endif
#if CFG_BETA
var cfg = "beta";
#else
var cfg = "alpha";
#endif
Console.WriteLine($"entry-1|{Part.Token}|{cfg}|{ambient}");
'@
    $partRevA = 'internal static class Part { public const string Token = "part-1"; }'
    $partRevB = 'internal static class Part { public const string Token = "part-2"; }'

    Set-Content -LiteralPath $entryPath -Value $entryRevA
    Set-Content -LiteralPath $partPath -Value $partRevA

    $first = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($first.Mode -ne 'cached-assembly' -or -not (Test-Path -LiteralPath $first.Assembly -PathType Leaf)) {
        throw "Expected valid cached-assembly for explicit #:include app, got mode '$($first.Mode)'."
    }
    $out1 = Invoke-TestApp $first
    if ($out1 -ne 'entry-1|part-1|alpha|default') {
        throw "Unexpected rev-A output: '$out1'."
    }

    # Included-file change (A -> B)
    Set-Content -LiteralPath $partPath -Value $partRevB
    $second = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($second.Mode -ne 'cached-assembly' -or $second.Assembly -eq $first.Assembly) {
        throw 'Expected cache invalidation when explicit #:include file changed.'
    }
    $out2 = Invoke-TestApp $second
    if ($out2 -ne 'entry-1|part-2|alpha|default') {
        throw "Unexpected rev-B included-file output: '$out2'."
    }

    # Restore earlier included-file revision (A -> B -> A) in the same PowerShell session
    Set-Content -LiteralPath $partPath -Value $partRevA
    $restoredPart = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($restoredPart.Mode -ne 'cached-assembly' -or -not (Test-Path -LiteralPath $restoredPart.Assembly -PathType Leaf)) {
        throw 'Expected restored rev-A to rebuild a valid existing cached assembly after B evicted A.'
    }
    $outRestoredPart = Invoke-TestApp $restoredPart
    if ($outRestoredPart -ne 'entry-1|part-1|alpha|default') {
        throw "Unexpected A->B->A included-file output: '$outRestoredPart'."
    }

    # Entry-point source change and A -> B -> A restoration
    $entryRevB = $entryRevA.Replace('entry-1', 'entry-2')
    Set-Content -LiteralPath $entryPath -Value $entryRevB
    $entryChanged = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($entryChanged.Mode -ne 'cached-assembly' -or $entryChanged.Assembly -eq $restoredPart.Assembly) {
        throw 'Expected cache invalidation when entry-point source changed.'
    }
    $outEntryB = Invoke-TestApp $entryChanged
    if ($outEntryB -ne 'entry-2|part-1|alpha|default') {
        throw "Unexpected entry-point rev-B output: '$outEntryB'."
    }

    Set-Content -LiteralPath $entryPath -Value $entryRevA
    $entryRestored = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($entryRestored.Mode -ne 'cached-assembly' -or -not (Test-Path -LiteralPath $entryRestored.Assembly -PathType Leaf)) {
        throw 'Expected entry-point A->B->A restoration to return an existing cached assembly.'
    }
    $outEntryRestored = Invoke-TestApp $entryRestored
    if ($outEntryRestored -ne 'entry-1|part-1|alpha|default') {
        throw "Unexpected entry-point A->B->A output: '$outEntryRestored'."
    }

    # External deletion of cached assembly while session entry is still cached
    Remove-Item -LiteralPath (Split-Path -Parent $entryRestored.Assembly) -Recurse -Force
    $rebuiltAfterDelete = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($rebuiltAfterDelete.Mode -ne 'cached-assembly' -or -not (Test-Path -LiteralPath $rebuiltAfterDelete.Assembly -PathType Leaf)) {
        throw 'Expected cache lookup to detect externally deleted cached assembly and rebuild.'
    }
    $outAfterDelete = Invoke-TestApp $rebuiltAfterDelete
    if ($outAfterDelete -ne 'entry-1|part-1|alpha|default') {
        throw "Unexpected output after rebuilding externally deleted assembly: '$outAfterDelete'."
    }

    # Build configuration change via #:property directive
    $entryCfgBeta = $entryRevA.Replace('#:property PublishAot=false', "#:property PublishAot=false`n#:property DefineConstants=CFG_BETA")
    Set-Content -LiteralPath $entryPath -Value $entryCfgBeta
    $cfgBetaCmd = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($cfgBetaCmd.Mode -ne 'cached-assembly' -or $cfgBetaCmd.Assembly -eq $rebuiltAfterDelete.Assembly) {
        throw 'Expected cache invalidation when #:property build configuration changed.'
    }
    $outCfgBeta = Invoke-TestApp $cfgBetaCmd
    if ($outCfgBeta -ne 'entry-1|part-1|beta|default') {
        throw "Unexpected #:property build configuration output: '$outCfgBeta'."
    }
    Set-Content -LiteralPath $entryPath -Value $entryRevA

    # Ambient build configuration changes (Directory.Build.props creation, edit, removal) -> bypass custom caching
    $propsPath = Join-Path $explicitDir 'Directory.Build.props'
    Set-Content -LiteralPath $propsPath -Value '<Project><PropertyGroup><DefineConstants>$(DefineConstants);AMBIENT_ONE</DefineConstants></PropertyGroup></Project>'
    $ambient1 = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($ambient1.Mode -ne 'dotnet-run' -or $null -ne $ambient1.Assembly) {
        throw "Expected custom caching bypass when Directory.Build.props is present, got mode '$($ambient1.Mode)'."
    }
    $outAmbient1 = Invoke-TestApp $ambient1
    if ($outAmbient1 -ne 'entry-1|part-1|alpha|ambient-1') {
        throw "Unexpected Directory.Build.props rev-1 output: '$outAmbient1'."
    }

    Set-Content -LiteralPath $propsPath -Value '<Project><PropertyGroup><DefineConstants>$(DefineConstants);AMBIENT_TWO</DefineConstants></PropertyGroup></Project>'
    $ambient2 = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($ambient2.Mode -ne 'dotnet-run') {
        throw "Expected custom caching bypass after Directory.Build.props change, got mode '$($ambient2.Mode)'."
    }
    $outAmbient2 = Invoke-TestApp $ambient2
    if ($outAmbient2 -ne 'entry-1|part-1|alpha|ambient-2') {
        throw "Unexpected Directory.Build.props rev-2 output: '$outAmbient2'."
    }

    Remove-Item -LiteralPath $propsPath -Force
    $afterAmbientRemoved = Get-FileBasedAppCommand -SourcePath $entryPath
    if ($afterAmbientRemoved.Mode -ne 'cached-assembly') {
        throw "Expected cached-assembly mode to resume after Directory.Build.props removal, got '$($afterAmbientRemoved.Mode)'."
    }
    $outAfterAmbient = Invoke-TestApp $afterAmbientRemoved
    if ($outAfterAmbient -ne 'entry-1|part-1|alpha|default') {
        throw "Unexpected output after Directory.Build.props removal: '$outAfterAmbient'."
    }

    # Ambient global.json / Directory.Packages.props / NuGet.Config -> bypass custom caching
    foreach ($ambientFile in @('global.json', 'Directory.Packages.props', 'NuGet.Config')) {
        $ambientPath = Join-Path $explicitDir $ambientFile
        Set-Content -LiteralPath $ambientPath -Value '{}'
        try {
            $bypassCmd = Get-FileBasedAppCommand -SourcePath $entryPath
            if ($bypassCmd.Mode -ne 'dotnet-run' -or $null -ne $bypassCmd.Assembly) {
                throw "Expected custom caching bypass when ambient '$ambientFile' is present, got '$($bypassCmd.Mode)'."
            }
        } finally {
            Remove-Item -LiteralPath $ambientPath -Force -ErrorAction SilentlyContinue
        }
    }

    # 2. Bypass custom caching when build inputs cannot be reliably established (globs, #:project, MSBuild expressions, missing include)
    $globDir = Join-Path $cacheTestRoot 'glob'
    New-Item -ItemType Directory -Path (Join-Path $globDir 'parts') -Force | Out-Null
    $globEntry = Join-Path $globDir 'glob.cs'
    Set-Content -LiteralPath (Join-Path $globDir 'parts/part.cs') -Value 'internal static class GlobPart { public const string Token = "glob-ok"; }'
    Set-Content -LiteralPath $globEntry -Value @'
#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property PublishAot=false
#:include parts/*.cs
Console.WriteLine(GlobPart.Token);
'@
    $globCmd = Get-FileBasedAppCommand -SourcePath $globEntry
    if ($globCmd.Mode -ne 'dotnet-run' -or $null -ne $globCmd.Assembly) {
        throw "Expected custom caching bypass for glob #:include, got mode '$($globCmd.Mode)'."
    }
    $globOut = Invoke-TestApp $globCmd
    if ($globOut -ne 'glob-ok') {
        throw "Unexpected glob fallback output: '$globOut'."
    }

    $projectDirectiveEntry = Join-Path $globDir 'project-ref.cs'
    Set-Content -LiteralPath $projectDirectiveEntry -Value "#:property TargetFramework=net10.0`n#:project ../Other/Other.csproj`nConsole.WriteLine(1);"
    $projCmd = Get-FileBasedAppCommand -SourcePath $projectDirectiveEntry
    if ($projCmd.Mode -ne 'dotnet-run' -or $null -ne $projCmd.Assembly) {
        throw "Expected custom caching bypass for #:project directive, got mode '$($projCmd.Mode)'."
    }

    $exprDirectiveEntry = Join-Path $globDir 'msbuild-expr.cs'
    Set-Content -LiteralPath $exprDirectiveEntry -Value "#:property TargetFramework=net10.0`n#:property DefineConstants=`$(CustomFlag)`nConsole.WriteLine(1);"
    $exprCmd = Get-FileBasedAppCommand -SourcePath $exprDirectiveEntry
    if ($exprCmd.Mode -ne 'dotnet-run' -or $null -ne $exprCmd.Assembly) {
        throw "Expected custom caching bypass for MSBuild expression in directive, got mode '$($exprCmd.Mode)'."
    }

    $missingIncludeEntry = Join-Path $globDir 'missing-include.cs'
    Set-Content -LiteralPath $missingIncludeEntry -Value "#:property TargetFramework=net10.0`n#:include parts/does-not-exist.cs`nConsole.WriteLine(1);"
    $missingCmd = Get-FileBasedAppCommand -SourcePath $missingIncludeEntry
    if ($missingCmd.Mode -ne 'dotnet-run' -or $null -ne $missingCmd.Assembly) {
        throw "Expected custom caching bypass for missing explicit #:include, got mode '$($missingCmd.Mode)'."
    }
} finally {
    Remove-Item -LiteralPath $cacheTestRoot -Recurse -Force -ErrorAction SilentlyContinue
}

$validator = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot '../../skills/dotnet-docfx-digest/scripts/docfx.cs')
if ($validator.Mode -ne 'cached-assembly' -or -not $validator.Assembly) {
    throw "Expected cached-assembly mode for DocFX validator, got '$($validator.Mode)'."
}

$tests = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot 'docfx-unit-tests.cs')
& $tests.Executable @($tests.ArgumentPrefix + @($validator.Assembly))
exit $LASTEXITCODE
