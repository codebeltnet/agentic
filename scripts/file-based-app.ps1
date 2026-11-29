<#
.SYNOPSIS
    Executes .NET file-based apps without paying the `dotnet run --file` CLI overhead per call.

.DESCRIPTION
    `dotnet run --file` re-evaluates the SDK, restore graph, and MSBuild pipeline on every
    invocation. On a current SDK that costs several seconds even when the built output is already
    up to date and the app itself runs in a fraction of a second. Deterministic validation suites
    invoke the same file-based app dozens of times per run, so that fixed cost dominates their
    runtime.

    Get-FileBasedAppCommand builds the app once per source revision and returns the command that
    executes the built assembly directly. The executed code, the arguments, the current directory,
    and the environment are identical to `dotnet run --file`; only the redundant SDK startup is
    removed. The build cache is content-addressed by source hash plus SDK version and lives outside
    the repository, under the user temp directory.

    Custom caching is used only when build inputs can be reliably established from the entry-point
    file and explicit `#:include` file paths. When globbed includes, `#:project` references,
    MSBuild expressions, unsupported directives, or ambient build configuration files
    (`Directory.Build.*`, `Directory.Packages.props`, `global.json`, `NuGet.Config`) are present,
    the helper bypasses custom caching and falls back to `dotnet run --file`.

    This helper caches a build artifact, never a validation result. Every assertion still runs on
    every execution. When the cache cannot be prepared for any reason the helper falls back to
    `dotnet run --file`, so a caller is never worse off than before.

    Callers keep full control of redirection and exit codes:

        $app = Get-FileBasedAppCommand -SourcePath $ValidatorPath
        $output = & $app.Executable @($app.ArgumentPrefix + @('--repo-root', $Workspace, '--json')) 2>$null
#>

$script:FileBasedAppCache = @{}
$script:FileBasedAppSdkVersion = $null
$script:FileBasedAppAmbientConfigNames = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@(
        'Directory.Build.props',
        'Directory.Build.targets',
        'Directory.Packages.props',
        'Directory.Build.rsp',
        'msbuild.rsp',
        'global.json',
        'NuGet.Config'
    ),
    [System.StringComparer]::OrdinalIgnoreCase
)

function Get-FileBasedAppCacheRoot {
    return (Join-Path ([System.IO.Path]::GetTempPath()) 'agentic-file-based-app-cache')
}

function Get-FileBasedAppSdkVersion {
    if ($null -ne $script:FileBasedAppSdkVersion) {
        return $script:FileBasedAppSdkVersion
    }

    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $version = & dotnet --version 2>$null | Select-Object -First 1
    } finally {
        $ErrorActionPreference = $previousErrorAction
    }

    $script:FileBasedAppSdkVersion = if ([string]::IsNullOrWhiteSpace([string]$version)) { 'unknown' } else { ([string]$version).Trim() }
    return $script:FileBasedAppSdkVersion
}

function Get-FileBasedAppFallbackCommand {
    param([Parameter(Mandatory = $true)][string]$SourcePath)

    return [pscustomobject]@{
        Executable     = 'dotnet'
        ArgumentPrefix = @('run', '--file', $SourcePath, '--')
        Mode           = 'dotnet-run'
        Assembly       = $null
    }
}

function Find-FileBasedAppAssembly {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$AssemblyName
    )

    if (-not (Test-Path -LiteralPath $Root -PathType Container)) {
        return $null
    }

    $runtimeConfigName = [System.IO.Path]::GetFileNameWithoutExtension($AssemblyName) + '.runtimeconfig.json'
    $assembly = Get-ChildItem -LiteralPath $Root -Recurse -File -Filter $AssemblyName -ErrorAction SilentlyContinue |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.DirectoryName $runtimeConfigName) -PathType Leaf } |
        Sort-Object FullName |
        Select-Object -First 1

    if ($null -eq $assembly) {
        return $null
    }

    return $assembly.FullName
}

function Build-FileBasedAppRevision {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$RevisionDirectory,
        [Parameter(Mandatory = $true)][string]$AssemblyName
    )

    $cacheRoot = Split-Path -Parent $RevisionDirectory
    $staging = Join-Path $cacheRoot ('.staging-' + [Guid]::NewGuid().ToString('N'))

    $previousErrorAction = $ErrorActionPreference
    $nativePreferenceVariable = Get-Variable -Name 'PSNativeCommandUseErrorActionPreference' -ErrorAction SilentlyContinue
    if ($null -ne $nativePreferenceVariable) {
        $previousNativePreference = $nativePreferenceVariable.Value
    }
    $ErrorActionPreference = 'Continue'
    if ($null -ne $nativePreferenceVariable) {
        $PSNativeCommandUseErrorActionPreference = $false
    }
    try {
        New-Item -ItemType Directory -Path $staging -Force | Out-Null
        & dotnet build $SourcePath --artifacts-path $staging --nologo -v quiet 1>$null 2>$null
        $buildExitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousErrorAction
        if ($null -ne $nativePreferenceVariable) {
            $PSNativeCommandUseErrorActionPreference = $previousNativePreference
        }
    }

    if ($buildExitCode -ne 0) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        return $null
    }

    if ($null -eq (Find-FileBasedAppAssembly -Root $staging -AssemblyName $AssemblyName)) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        return $null
    }

    if (Test-Path -LiteralPath $RevisionDirectory) {
        if ($null -ne (Find-FileBasedAppAssembly -Root $RevisionDirectory -AssemblyName $AssemblyName)) {
            Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
            return $RevisionDirectory
        }
        Remove-Item -LiteralPath $RevisionDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }

    try {
        [System.IO.Directory]::Move($staging, $RevisionDirectory)
    } catch {
        # A concurrent suite built the same revision first; prefer that copy.
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path -LiteralPath $RevisionDirectory)) {
            return $null
        }
    }

    return $RevisionDirectory
}

function Remove-StaleFileBasedAppRevisions {
    param(
        [Parameter(Mandatory = $true)][string]$AppDirectory,
        [Parameter(Mandatory = $true)][string]$KeepRevision
    )

    Get-ChildItem -LiteralPath $AppDirectory -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne $KeepRevision } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue }
}

function Remove-StaleFileBasedAppSessionEntries {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [Parameter(Mandatory = $true)][string]$KeepCacheKey
    )

    $prefix = $SourcePath + '|'
    $staleKeys = @($script:FileBasedAppCache.Keys | Where-Object {
        $_.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase) -and
        -not $_.Equals($KeepCacheKey, [System.StringComparison]::OrdinalIgnoreCase)
    })
    foreach ($key in $staleKeys) {
        $script:FileBasedAppCache.Remove($key)
    }
}

function Test-FileBasedAppAmbientBuildConfig {
    param([Parameter(Mandatory = $true)][string]$StartDirectory)

    $current = [System.IO.DirectoryInfo]::new($StartDirectory)
    while ($null -ne $current -and $current.Exists) {
        try {
            foreach ($file in $current.EnumerateFiles()) {
                if ($script:FileBasedAppAmbientConfigNames.Contains($file.Name)) {
                    return $true
                }
            }
        } catch {
            # If an ancestor directory cannot be inspected, fail closed by bypassing custom caching.
            return $true
        }
        $current = $current.Parent
    }

    return $false
}

function Get-FileBasedAppCacheInputs {
    param([Parameter(Mandatory = $true)][string]$SourcePath)

    $sourceDirectory = Split-Path -Parent $SourcePath
    if (Test-FileBasedAppAmbientBuildConfig -StartDirectory $sourceDirectory) {
        return [pscustomobject]@{
            CanCache      = $false
            Reason        = 'ambient-build-config'
            IncludedFiles = @()
        }
    }

    $includedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $inHeader = $true
    $sawBlockCommentHeader = $false
    foreach ($line in [System.IO.File]::ReadAllLines($SourcePath)) {
        $trimmed = $line.Trim()
        if ($inHeader) {
            if ($trimmed.Length -eq 0 -or
                $trimmed.StartsWith('//', [System.StringComparison]::Ordinal) -or
                $trimmed.StartsWith('#!', [System.StringComparison]::Ordinal)) {
                continue
            }
            if ($trimmed.StartsWith('#:', [System.StringComparison]::Ordinal)) {
                if ($trimmed.Contains('$(') -or $trimmed.Contains('@(') -or $trimmed.Contains('%(')) {
                    return [pscustomobject]@{
                        CanCache      = $false
                        Reason        = 'msbuild-expression'
                        IncludedFiles = @()
                    }
                }
                if ($trimmed -match '^#:(property|package|sdk)\s+.+$') {
                    continue
                }
                if ($trimmed -match '^#:include\s+(.+)$') {
                    $spec = $Matches[1].Trim().Trim('"', "'")
                    if ([string]::IsNullOrWhiteSpace($spec) -or
                        $spec.Contains('*') -or
                        $spec.Contains('?') -or
                        $spec.Contains(';')) {
                        return [pscustomobject]@{
                            CanCache      = $false
                            Reason        = 'non-explicit-include'
                            IncludedFiles = @()
                        }
                    }

                    $candidate = [System.IO.Path]::GetFullPath((Join-Path $sourceDirectory $spec))
                    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
                        return [pscustomobject]@{
                            CanCache      = $false
                            Reason        = 'missing-included-file'
                            IncludedFiles = @()
                        }
                    }

                    [void]$includedSet.Add($candidate)
                    continue
                }

                # Unsupported directives such as #:project or #:exclude require MSBuild/SDK dependency evaluation.
                return [pscustomobject]@{
                    CanCache      = $false
                    Reason        = 'unsupported-directive'
                    IncludedFiles = @()
                }
            }

            $inHeader = $false
            if ($trimmed.StartsWith('/*', [System.StringComparison]::Ordinal)) {
                # Block comments may hide directives further down; bypass if any #: directive exists later.
                $sawBlockCommentHeader = $true
            } else {
                break
            }
        } elseif ($sawBlockCommentHeader -and $trimmed.StartsWith('#:', [System.StringComparison]::Ordinal)) {
            return [pscustomobject]@{
                CanCache      = $false
                Reason        = 'directive-after-block-comment'
                IncludedFiles = @()
            }
        }
    }

    $orderedIncludes = @($includedSet | Sort-Object { [System.IO.Path]::GetRelativePath($sourceDirectory, $_).Replace('\', '/') })
    return [pscustomobject]@{
        CanCache      = $true
        Reason        = $null
        IncludedFiles = $orderedIncludes
    }
}

function Get-FileBasedAppSourceHash {
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [string[]]$IncludedFiles = @()
    )

    $entryHash = (Get-FileHash -LiteralPath $SourcePath -Algorithm SHA256).Hash
    if ($IncludedFiles.Count -eq 0) {
        return $entryHash
    }

    $sourceDirectory = Split-Path -Parent $SourcePath
    $builder = [System.Text.StringBuilder]::new()
    [void]$builder.Append($entryHash)
    foreach ($included in $IncludedFiles) {
        $rel = [System.IO.Path]::GetRelativePath($sourceDirectory, $included).Replace('\', '/')
        $hash = (Get-FileHash -LiteralPath $included -Algorithm SHA256).Hash
        [void]$builder.Append("`n").Append($rel).Append('=').Append($hash)
    }

    $bytes = [System.Text.Encoding]::UTF8.GetBytes($builder.ToString())
    return [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes))
}

function Get-FileBasedAppDirectoryName {
    param([Parameter(Mandatory = $true)][string]$SourcePath)

    $stem = [System.IO.Path]::GetFileNameWithoutExtension($SourcePath)
    $normalizedPath = $SourcePath.Replace('\', '/').ToLowerInvariant()
    $pathHash = [System.Convert]::ToHexString(
        [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($normalizedPath))
    ).Substring(0, 12).ToLowerInvariant()
    return "$stem-$pathHash"
}

function Get-FileBasedAppCommand {
    <#
    .SYNOPSIS
        Resolves the command that runs a file-based app, building it once per revision.
    .OUTPUTS
        An object with Executable, ArgumentPrefix, Mode, and Assembly. Append the app's own
        arguments to ArgumentPrefix and invoke Executable, e.g.
        `& $command.Executable @($command.ArgumentPrefix + $arguments)`.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$SourcePath,
        [switch]$NoCache
    )

    if ($NoCache) {
        return (Get-FileBasedAppFallbackCommand -SourcePath $SourcePath)
    }

    try {
        $source = (Resolve-Path -LiteralPath $SourcePath -ErrorAction Stop).Path
    } catch {
        return (Get-FileBasedAppFallbackCommand -SourcePath $SourcePath)
    }

    $fallback = Get-FileBasedAppFallbackCommand -SourcePath $source

    try {
        $inputs = Get-FileBasedAppCacheInputs -SourcePath $source
        if (-not $inputs.CanCache) {
            return $fallback
        }

        $sourceHash = Get-FileBasedAppSourceHash -SourcePath $source -IncludedFiles $inputs.IncludedFiles
        $sdkVersion = Get-FileBasedAppSdkVersion
        $cacheKey = $source + '|' + $sourceHash + '|' + $sdkVersion
        if ($script:FileBasedAppCache.ContainsKey($cacheKey)) {
            $cached = $script:FileBasedAppCache[$cacheKey]
            if ($cached.Mode -eq 'cached-assembly' -and
                -not [string]::IsNullOrWhiteSpace($cached.Assembly) -and
                (Test-Path -LiteralPath $cached.Assembly -PathType Leaf)) {
                return $cached
            }
            $script:FileBasedAppCache.Remove($cacheKey)
        }

        $assemblyName = [System.IO.Path]::GetFileNameWithoutExtension($source) + '.dll'
        $sdkTag = [regex]::Replace($sdkVersion, '[^A-Za-z0-9._-]', '_')
        $revision = $sourceHash + '-' + $sdkTag
        $appDirectory = Join-Path (Get-FileBasedAppCacheRoot) (Get-FileBasedAppDirectoryName -SourcePath $source)
        $revisionDirectory = Join-Path $appDirectory $revision

        $assembly = Find-FileBasedAppAssembly -Root $revisionDirectory -AssemblyName $assemblyName
        if ($null -eq $assembly) {
            [void](Build-FileBasedAppRevision -SourcePath $source -RevisionDirectory $revisionDirectory -AssemblyName $assemblyName)
            $assembly = Find-FileBasedAppAssembly -Root $revisionDirectory -AssemblyName $assemblyName
        }

        if ($null -eq $assembly) {
            return $fallback
        }

        Remove-StaleFileBasedAppRevisions -AppDirectory $appDirectory -KeepRevision $revision
        Remove-StaleFileBasedAppSessionEntries -SourcePath $source -KeepCacheKey $cacheKey

        $command = [pscustomobject]@{
            Executable     = 'dotnet'
            ArgumentPrefix = @($assembly)
            Mode           = 'cached-assembly'
            Assembly       = $assembly
        }
        $script:FileBasedAppCache[$cacheKey] = $command
        return $command
    } catch {
        return $fallback
    }
}
