param(
    [string]$Ref,
    [switch]$Full,
    [switch]$MetadataOnly,
    [ValidateSet('All', 'Templates', 'Pr', 'Preparation', 'Runners', 'ClaudeRunner', 'Conformance', 'Integrity', 'Docfx', 'Tooling', 'Worktrees')]
    [string]$Suite = 'All'
)

$ErrorActionPreference = 'Stop'

Set-StrictMode -Version Latest

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = $utf8NoBom
[Console]::OutputEncoding = $utf8NoBom
$OutputEncoding = $utf8NoBom

function Get-RepoRoot {
    return (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

function Convert-ToRelativePath {
    param(
        [string]$BasePath,
        [string]$FullPath
    )

    $baseFull = ([System.IO.Path]::GetFullPath($BasePath)).TrimEnd('\', '/')
    $targetFull = [System.IO.Path]::GetFullPath($FullPath)

    if (-not $targetFull.StartsWith($baseFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Path '$FullPath' is not under '$BasePath'"
    }

    return $targetFull.Substring($baseFull.Length).TrimStart('\', '/')
}

function Get-RepoFileList {
    param(
        [string]$RepoRoot,
        [string]$RelativePath,
        [string]$GitRef
    )

    if ([string]::IsNullOrWhiteSpace($GitRef)) {
        $fullPath = Join-Path $RepoRoot $RelativePath
        if (-not (Test-Path $fullPath)) {
            throw "Missing path: $RelativePath"
        }

        return Get-ChildItem -Path $fullPath -Recurse -File -Force |
            ForEach-Object { Convert-ToRelativePath -BasePath $fullPath -FullPath $_.FullName } |
            Sort-Object
    }

    $normalizedPath = $RelativePath -replace '\\', '/'
    $output = git -C $RepoRoot ls-tree -r --name-only $GitRef -- $normalizedPath 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "Missing path at ref '$GitRef': $RelativePath"
    }

    $prefix = $normalizedPath.TrimEnd('/') + '/'
    return @($output | Where-Object { $_ -like "$prefix*" } | ForEach-Object { $_.Substring($prefix.Length) } | Sort-Object)
}

function Get-TrackedRepoPaths {
    param(
        [string]$RepoRoot,
        [string]$GitRef
    )

    if ([string]::IsNullOrWhiteSpace($GitRef)) {
        $output = git -C $RepoRoot ls-files 2>$null
    } else {
        $output = git -C $RepoRoot ls-tree -r --name-only $GitRef 2>$null
    }

    if ($LASTEXITCODE -ne 0) {
        throw 'Unable to enumerate tracked repository files for validation.'
    }

    return @($output | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Sort-Object)
}

function Get-FileText {
    param(
        [string]$RepoRoot,
        [string]$RelativePath,
        [string]$GitRef
    )

    if ([string]::IsNullOrWhiteSpace($GitRef)) {
        $fullPath = Join-Path $RepoRoot $RelativePath
        if (-not (Test-Path $fullPath)) {
            throw "Missing file: $RelativePath"
        }
        return [System.IO.File]::ReadAllText($fullPath, $utf8NoBom)
    }

    $showTarget = '{0}:{1}' -f $GitRef, ($RelativePath -replace '\\', '/')
    $output = git -C $RepoRoot show $showTarget 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "Missing file at ref '$GitRef': $RelativePath"
    }
    return ($output -join [Environment]::NewLine)
}

function Test-IsLocalShellPolicyScanCandidate {
    param([string]$RelativePath)

    $normalizedPath = $RelativePath -replace '\\', '/'
    if ($normalizedPath.StartsWith('./')) {
        $normalizedPath = $normalizedPath.Substring(2)
    }
    if ($normalizedPath -eq 'CHANGELOG.md') {
        return $false
    }

    if ($normalizedPath -eq 'scripts/validate-skill-templates.ps1') {
        return $false
    }

    if ($normalizedPath -like 'skills/skill-creator-agnostic/*') {
        return $false
    }

    $extension = [System.IO.Path]::GetExtension($normalizedPath).ToLowerInvariant()
    return @('.cs', '.json', '.md', '.ps1', '.yml', '.yaml') -contains $extension
}

function Get-LocalShellPolicyFindingsFromContentItems {
    param([object[]]$Items)

    $legacyShell = 'power' + 'shell'
    $legacyShellPattern = [regex]::Escape($legacyShell)

    $rules = @(
        [pscustomobject]@{
            Pattern = "(?i)\b$legacyShellPattern(?:\.exe)?\s+-"
            Message = 'Local command examples must use `pwsh` 7+ instead of the legacy executable.'
        }
        [pscustomobject]@{
            Pattern = "(?i)\bshell:\s*$legacyShellPattern(?:\.exe)?\b"
            Message = 'Workflow steps that explicitly choose a `pwsh`-style shell must use `pwsh`.'
        }
    )

    $findings = [System.Collections.Generic.List[object]]::new()

    foreach ($item in @($Items)) {
        if ($null -eq $item -or [string]::IsNullOrWhiteSpace([string]$item.Path)) {
            continue
        }

        $relativePath = [string]$item.Path -replace '\\', '/'
        if ($relativePath.StartsWith('./')) {
            $relativePath = $relativePath.Substring(2)
        }
        if (-not (Test-IsLocalShellPolicyScanCandidate -RelativePath $relativePath)) {
            continue
        }

        $content = if ($null -eq $item.Content) { '' } else { [string]$item.Content }
        $lines = [regex]::Split($content, '\r?\n')

        for ($index = 0; $index -lt $lines.Length; $index++) {
            $line = $lines[$index]
            $message = $null

            foreach ($rule in $rules) {
                if ($line -match $rule.Pattern) {
                    $message = $rule.Message
                    break
                }
            }

            if ($null -ne $message) {
                $findings.Add([pscustomobject]@{
                    Path = $relativePath
                    LineNumber = $index + 1
                    Line = $line
                    Message = $message
                })
            }
        }
    }

    return @($findings)
}

function Get-LocalShellPolicyFindings {
    param(
        [string]$RepoRoot,
        [string]$GitRef
    )

    $items = foreach ($path in Get-TrackedRepoPaths -RepoRoot $RepoRoot -GitRef $GitRef) {
        if (-not (Test-IsLocalShellPolicyScanCandidate -RelativePath $path)) {
            continue
        }
        if ([string]::IsNullOrWhiteSpace($GitRef) -and -not (Test-Path -LiteralPath (Join-Path $RepoRoot $path))) {
            continue
        }

        [pscustomobject]@{
            Path = $path
            Content = Get-FileText -RepoRoot $RepoRoot -RelativePath $path -GitRef $GitRef
        }
    }

    return @(Get-LocalShellPolicyFindingsFromContentItems -Items $items)
}

function Assert-Contains {
    param(
        [string]$Name,
        [string]$Content,
        [string]$Needle
    )

    if (-not $Content.Contains($Needle)) {
        throw "$Name must contain '$Needle'"
    }
}

function Test-NormalizedEqual {
    param(
        [string]$Left,
        [string]$Right
    )

    return ($Left -replace "`r`n", "`n") -ceq ($Right -replace "`r`n", "`n")
}

function Assert-NotContains {
    param(
        [string]$Name,
        [string]$Content,
        [string]$Needle
    )

    if ($Content.Contains($Needle)) {
        throw "$Name must not contain '$Needle'"
    }
}

function Assert-Match {
    param(
        [string]$Name,
        [string]$Content,
        [string]$Pattern
    )

    if ($Content -notmatch $Pattern) {
        throw "$Name must match regex '$Pattern'"
    }
}

function Apply-Replacements {
    param(
        [string]$Content,
        [hashtable]$Map
    )

    $updated = $Content
    foreach ($key in $Map.Keys) {
        $updated = $updated.Replace($key, [string]$Map[$key])
    }
    return $updated
}

function Assert-NoUnexpectedPlaceholders {
    param(
        [string]$Name,
        [string]$Content,
        [string[]]$Allowed = @()
    )

    $tokens = [regex]::Matches($Content, '\{[A-Za-z0-9_]+\}') |
        ForEach-Object { $_.Value } |
        Sort-Object -Unique

    $remaining = @($tokens | Where-Object { $Allowed -notcontains $_ })
    if ($remaining.Count -gt 0) {
        throw "$Name still has unresolved placeholders: $($remaining -join ', ')"
    }
}

function Add-ValidationResult {
    param(
        [System.Collections.Generic.List[object]]$Results,
        [string]$Name,
        [scriptblock]$Action,
        [string]$Group = 'Templates'
    )

    if (-not $MetadataOnly -and $Suite -ne 'All' -and $Suite -ne $Group) { return }
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    Write-Host ("[RUN] {0}" -f $Name)

    try {
        & $Action
        $stopwatch.Stop()
        $Results.Add([pscustomobject]@{
            Name = $Name
            Status = 'PASS'
            Details = ''
        })
        Write-Host ("[PASS] {0} ({1:n1}s)" -f $Name, $stopwatch.Elapsed.TotalSeconds)
    } catch {
        $stopwatch.Stop()
        $Results.Add([pscustomobject]@{
            Name = $Name
            Status = 'FAIL'
            Details = $_.Exception.Message
        })
        Write-Host ("[FAIL] {0} ({1:n1}s)" -f $Name, $stopwatch.Elapsed.TotalSeconds)
    }
}

function Get-ValidationParallelism {
    param(
        [int]$WorkItemCount,
        [int]$Maximum = 12
    )

    if ($WorkItemCount -le 0) {
        return 1
    }

    $processorCount = [System.Environment]::ProcessorCount
    return [Math]::Max(1, [Math]::Min($WorkItemCount, [Math]::Min($Maximum, $processorCount)))
}

function Invoke-ThreadJobBatch {
    param(
        [object[]]$Items,
        [string]$Activity,
        [int]$ThrottleLimit,
        [scriptblock]$ScriptBlock,
        [switch]$UseProcessJobs
    )

    $pending = [System.Collections.Queue]::new()
    foreach ($item in $Items) {
        [void]$pending.Enqueue($item)
    }

    $active = @()
    $results = [System.Collections.Generic.List[object]]::new()
    $total = $Items.Count
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $lastHeartbeat = [DateTimeOffset]::UtcNow
    $useThreadJob = -not $UseProcessJobs -and $null -ne (Get-Command Start-ThreadJob -ErrorAction SilentlyContinue)

    Write-Host ("[RUN] {0}: {1} work item(s), {2} worker(s)" -f $Activity, $total, $ThrottleLimit)

    while ($pending.Count -gt 0 -or $active.Count -gt 0) {
        while ($pending.Count -gt 0 -and $active.Count -lt $ThrottleLimit) {
            $item = $pending.Dequeue()
            if ($useThreadJob) {
                $active += Start-ThreadJob -ScriptBlock $ScriptBlock -ArgumentList $item
            } else {
                $active += Start-Job -ScriptBlock $ScriptBlock -ArgumentList $item
            }
        }

        $completed = @($active | Where-Object { $_.State -notin @('NotStarted', 'Running') })
        foreach ($job in $completed) {
            try {
                foreach ($result in @(Receive-Job -Job $job -ErrorAction Stop)) {
                    [void]$results.Add($result)
                }
            } catch {
                [void]$results.Add([pscustomobject]@{
                    Name = $job.Name
                    ExitCode = 1
                    Output = $_.Exception.Message
                    ElapsedSeconds = 0
                })
            } finally {
                Remove-Job -Job $job -Force
            }
        }

        if ($completed.Count -gt 0) {
            $completedIds = @($completed | ForEach-Object { $_.Id })
            $active = @($active | Where-Object { $completedIds -notcontains $_.Id })
        }

        $now = [DateTimeOffset]::UtcNow
        if (($now - $lastHeartbeat).TotalSeconds -ge 10) {
            $done = $results.Count
            Write-Host ("[WAIT] {0}: {1}/{2} done, {3} running, {4:n0}s elapsed" -f $Activity, $done, $total, $active.Count, $stopwatch.Elapsed.TotalSeconds)
            $lastHeartbeat = $now
        }

        if ($pending.Count -gt 0 -or $active.Count -gt 0) {
            Start-Sleep -Milliseconds 250
        }
    }

    $stopwatch.Stop()
    Write-Host ("[DONE] {0}: {1} work item(s) in {2:n1}s" -f $Activity, $total, $stopwatch.Elapsed.TotalSeconds)
    return @($results)
}

function Invoke-DotNetBuildsForValidation {
    param(
        [object[]]$BuildRequests
    )

    $parallelism = Get-ValidationParallelism -WorkItemCount $BuildRequests.Count -Maximum 12
    $buildResults = Invoke-ThreadJobBatch `
        -Items $BuildRequests `
        -Activity 'app smoke builds' `
        -ThrottleLimit $parallelism `
        -ScriptBlock {
            param($Request)

            $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
            $outputs = [System.Collections.Generic.List[string]]::new()
            $exitCode = 0
            foreach ($projectPath in @($Request.ProjectPaths)) {
                $output = & dotnet build $projectPath '--nologo' 2>&1
                if ($LASTEXITCODE -ne 0) {
                    $exitCode = $LASTEXITCODE
                }

                $outputs.Add(("[{0}]`n{1}" -f $projectPath, ($output -join [Environment]::NewLine)))
            }
            $stopwatch.Stop()

            [pscustomobject]@{
                Name = $Request.CaseName
                ProjectPath = ($Request.ProjectPaths -join ', ')
                ExitCode = $exitCode
                Output = ($outputs -join ([Environment]::NewLine + [Environment]::NewLine))
                ElapsedSeconds = $stopwatch.Elapsed.TotalSeconds
            }
        }

    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($build in $buildResults) {
        $status = if ($build.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }
        Write-Host ("[{0}] app smoke build {1} ({2:n1}s)" -f $status, $build.Name, $build.ElapsedSeconds)
        if ($build.ExitCode -ne 0) {
            $failures.Add(("[{0}] dotnet build failed for {1}`n{2}" -f $build.Name, $build.ProjectPath, $build.Output))
        }
    }

    return @($failures)
}

function Invoke-ValidationScriptJobs {
    param(
        [object[]]$Scripts
    )

    $parallelism = Get-ValidationParallelism -WorkItemCount $Scripts.Count -Maximum 4
    $scriptResults = Invoke-ThreadJobBatch `
        -Items $Scripts `
        -Activity 'DocFX regression suites' `
        -ThrottleLimit $parallelism `
        -UseProcessJobs `
        -ScriptBlock {
            param($Script)

            $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
            $output = @()
            $exitCode = 1
            $dotnetHome = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-dotnet-home-' + [Guid]::NewGuid().ToString('N'))
            $oldDotNetCliHome = $env:DOTNET_CLI_HOME
            $oldAddGlobalToolsToPath = $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH
            $oldXdgDataHome = $env:XDG_DATA_HOME

            try {
                New-Item -ItemType Directory -Path $dotnetHome -Force | Out-Null
                $env:DOTNET_CLI_HOME = $dotnetHome
                $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
                $env:XDG_DATA_HOME = Join-Path $dotnetHome 'share'

                $output = & $Script.Path 2>&1
                $exitCode = $LASTEXITCODE
            } finally {
                $env:DOTNET_CLI_HOME = $oldDotNetCliHome
                $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = $oldAddGlobalToolsToPath
                $env:XDG_DATA_HOME = $oldXdgDataHome
                if (Test-Path $dotnetHome) {
                    Remove-Item -Path $dotnetHome -Recurse -Force -ErrorAction SilentlyContinue
                }
                $stopwatch.Stop()
            }

            [pscustomobject]@{
                Name = $Script.Name
                ExitCode = $exitCode
                Output = ($output -join [Environment]::NewLine)
                ElapsedSeconds = $stopwatch.Elapsed.TotalSeconds
            }
        }

    return @($scriptResults)
}

function Invoke-PrepareEvalPackageBatch {
    <#
    .SYNOPSIS
        Runs independent prepare-skill-evals.ps1 invocations concurrently.
    .DESCRIPTION
        Each request carries its own -OutputRoot and its own fake model catalog, so the
        invocations share no writable state. Running them together removes only the idle waiting
        between them: every invocation still executes with identical arguments, and every
        assertion still runs against its captured output and exit code.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][object[]]$Requests
    )

    $items = @(foreach ($request in $Requests) {
        [pscustomobject]@{
            Name       = [string]$request.Name
            ScriptPath = if ($request.PSObject.Properties.Name -contains 'ScriptPath') { [string]$request.ScriptPath } else { $ScriptPath }
            Arguments  = @($request.Arguments)
        }
    })

    $parallelism = Get-ValidationParallelism -WorkItemCount $items.Count -Maximum 8
    $batch = Invoke-ThreadJobBatch `
        -Items $items `
        -Activity 'eval package preparation' `
        -ThrottleLimit $parallelism `
        -ScriptBlock {
            param($Request)

            $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
            $output = @()
            $exitCode = 1
            try {
                $output = & pwsh -NoProfile -NonInteractive -File $Request.ScriptPath @($Request.Arguments) 2>&1
                $exitCode = $LASTEXITCODE
            } finally {
                $stopwatch.Stop()
            }

            [pscustomobject]@{
                Name           = [string]$Request.Name
                ExitCode       = $exitCode
                Output         = @($output | ForEach-Object { [string]$_ })
                ElapsedSeconds = $stopwatch.Elapsed.TotalSeconds
            }
        }

    $map = @{}
    foreach ($entry in @($batch)) {
        if ($null -eq $entry -or [string]::IsNullOrWhiteSpace($entry.Name)) { continue }
        $map[$entry.Name] = $entry
        # Exit codes are reported rather than judged: several of these invocations are expected to
        # fail, and the assertions that follow decide what each outcome must mean.
        Write-Host ("[PREP] eval package preparation {0}: exit {1} ({2:n1}s)" -f $entry.Name, $entry.ExitCode, $entry.ElapsedSeconds)
    }

    return $map
}

function Invoke-ParallelTemplateSuites {
    param(
        [object[]]$Suites,
        [string]$RepoRoot
    )

    $helperPath = Join-Path $RepoRoot 'scripts/file-based-app.ps1'
    $items = @(foreach ($entry in $Suites) {
        [pscustomobject]@{
            Key                = [string]$entry.Key
            Kind               = [string]$entry.Kind
            RepoRoot           = $RepoRoot
            FileBasedAppHelper = $helperPath
            ToolSources        = @($entry.ToolSources)
            TestSource         = [string]$entry.TestSource
            ExtraArgs          = @($entry.ExtraArgs)
            PsScripts          = @($entry.PsScripts)
        }
    })

    $parallelism = Get-ValidationParallelism -WorkItemCount $items.Count -Maximum 4
    $batch = Invoke-ThreadJobBatch `
        -Items $items `
        -Activity 'template regression suites' `
        -ThrottleLimit $parallelism `
        -ScriptBlock {
            param($Item)

            $ErrorActionPreference = 'Stop'
            $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
            $output = [System.Collections.Generic.List[string]]::new()
            $exitCode = 0
            $tempDirs = [System.Collections.Generic.List[string]]::new()
            try {
                Set-Location -LiteralPath $Item.RepoRoot
                if ($Item.Kind -eq 'pwsh') {
                    foreach ($relScript in @($Item.PsScripts)) {
                        $scriptArgs = @($Item.ExtraArgs)
                        $scriptOutput = & pwsh -NoProfile -NonInteractive -File (Join-Path $Item.RepoRoot $relScript) @scriptArgs 2>&1
                        foreach ($line in @($scriptOutput)) { [void]$output.Add([string]$line) }
                        if ($LASTEXITCODE -ne 0) {
                            $exitCode = $LASTEXITCODE
                            break
                        }
                    }
                } else {
                    . $Item.FileBasedAppHelper
                    $toolAssemblies = [System.Collections.Generic.List[string]]::new()
                    foreach ($relTool in @($Item.ToolSources)) {
                        $toolFull = Join-Path $Item.RepoRoot $relTool
                        $toolCmd = Get-FileBasedAppCommand -SourcePath $toolFull
                        $assemblyPath = if ($toolCmd.Mode -eq 'cached-assembly' -and -not [string]::IsNullOrWhiteSpace($toolCmd.Assembly)) {
                            $toolCmd.Assembly
                        } else {
                            $work = [IO.Directory]::CreateTempSubdirectory('agentic-tool-build-').FullName
                            [void]$tempDirs.Add($work)
                            $buildOut = & dotnet build $toolFull --artifacts-path $work --nologo -v quiet 2>&1
                            if ($LASTEXITCODE -ne 0) {
                                foreach ($line in @($buildOut)) { [void]$output.Add([string]$line) }
                                $exitCode = $LASTEXITCODE
                                break
                            }
                            $dllName = [IO.Path]::GetFileNameWithoutExtension($toolFull) + '.dll'
                            $dll = Find-FileBasedAppAssembly -Root $work -AssemblyName $dllName
                            if (-not $dll) {
                                [void]$output.Add("Build of '$relTool' did not produce '$dllName'.")
                                $exitCode = 1
                                break
                            }
                            $dll
                        }
                        [void]$toolAssemblies.Add($assemblyPath)
                    }
                    if ($exitCode -eq 0) {
                        $testFull = Join-Path $Item.RepoRoot $Item.TestSource
                        $testCmd = Get-FileBasedAppCommand -SourcePath $testFull
                        $resolvedExtra = @(foreach ($extra in @($Item.ExtraArgs)) {
                            if ([string]$extra -like 'REPO:*') {
                                Join-Path $Item.RepoRoot (([string]$extra).Substring(5))
                            } else {
                                [string]$extra
                            }
                        })
                        $testArgs = @($testCmd.ArgumentPrefix) + @($toolAssemblies.ToArray()) + $resolvedExtra
                        $testOutput = & $testCmd.Executable @testArgs 2>&1
                        $exitCode = $LASTEXITCODE
                        foreach ($line in @($testOutput)) { [void]$output.Add([string]$line) }
                    }
                }
            } catch {
                $exitCode = if ($exitCode -ne 0) { $exitCode } else { 1 }
                [void]$output.Add($_.Exception.Message)
            } finally {
                foreach ($dir in $tempDirs) {
                    if (Test-Path -LiteralPath $dir) {
                        try { [IO.Directory]::Delete($dir, $true) } catch {}
                    }
                }
                $stopwatch.Stop()
            }

            [pscustomobject]@{
                Key            = $Item.Key
                ExitCode       = $exitCode
                Output         = @($output.ToArray())
                ElapsedSeconds = $stopwatch.Elapsed.TotalSeconds
            }
        }

    $map = @{}
    foreach ($entry in @($batch)) {
        if ($null -eq $entry -or [string]::IsNullOrWhiteSpace($entry.Key)) { continue }
        $map[$entry.Key] = $entry
        Write-Host ("[{0}] template suite {1} ({2:n1}s)" -f $(if ($entry.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }), $entry.Key, $entry.ElapsedSeconds)
    }

    return $map
}

function Invoke-ParallelNestedScripts {
    param(
        [string[]]$Scripts,
        [string]$RepoRoot
    )

    $items = @(foreach ($script in $Scripts) {
        [pscustomobject]@{ RelativePath = $script; Path = (Join-Path $RepoRoot $script) }
    })

    # Bounded well below the core count on purpose. These regressions carry large slack: they are
    # never the critical path, so a small window keeps the processor available to the suites that
    # are, instead of oversubscribing the machine with nested processes.
    $parallelism = Get-ValidationParallelism -WorkItemCount $items.Count -Maximum 4
    $batch = Invoke-ThreadJobBatch `
        -Items $items `
        -Activity 'runner regression scripts' `
        -ThrottleLimit $parallelism `
        -ScriptBlock {
            param($Item)

            $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
            $output = @()
            $exitCode = 1
            try {
                $output = & pwsh -NoProfile -NonInteractive -File $Item.Path 2>&1
                $exitCode = $LASTEXITCODE
            } finally {
                $stopwatch.Stop()
            }

            [pscustomobject]@{
                RelativePath = $Item.RelativePath
                ExitCode = $exitCode
                Output = @($output | ForEach-Object { [string]$_ })
                ElapsedSeconds = $stopwatch.Elapsed.TotalSeconds
            }
        }

    $map = @{}
    foreach ($entry in @($batch)) {
        if ($null -eq $entry -or [string]::IsNullOrWhiteSpace($entry.RelativePath)) { continue }
        $map[$entry.RelativePath] = $entry
        Write-Host ("[{0}] nested regression {1} ({2:n1}s)" -f $(if ($entry.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }), $entry.RelativePath, $entry.ElapsedSeconds)
    }

    return $map
}

function Get-ParallelNestedScriptResult {
    param(
        [string]$RelativePath,
        [string]$RepoRoot
    )

    if ($script:ParallelNestedScriptResults.ContainsKey($RelativePath)) {
        return $script:ParallelNestedScriptResults[$RelativePath]
    }

    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $output = & pwsh -NoProfile -NonInteractive -File (Join-Path $RepoRoot $RelativePath) 2>&1
    $exitCode = $LASTEXITCODE
    $stopwatch.Stop()

    return [pscustomobject]@{
        RelativePath = $RelativePath
        ExitCode = $exitCode
        Output = @($output | ForEach-Object { [string]$_ })
        ElapsedSeconds = $stopwatch.Elapsed.TotalSeconds
    }
}

function Get-AppPlaceholderMap {
    param(
        [string]$AppType,
        [string]$TargetFramework = 'net10.0'
    )

    $targetMajor = if ($TargetFramework -match '^net(\d+)\.0$') { [int]$Matches[1] } else { throw "Unsupported TargetFramework for test map: $TargetFramework" }
    $ubuntuTag = "codebeltnet/ubuntu-testrunner:$targetMajor"
    $aspNetAlignedVersion = switch ($targetMajor) {
        11 { '11.0.0' }
        10 { '10.0.5' }
        default { throw "No test fixture version configured for TFM major $targetMajor" }
    }

    return @{
        '{SOLUTION_NAME}' = 'DemoApp'
        '{ROOT_NAMESPACE}' = 'Acme'
        '{REPO_SLUG}' = 'demoapp'
        '{TARGET_FRAMEWORK}' = $TargetFramework
        '{AppType}' = $AppType
        '{UBUNTU_TESTRUNNER_TAG}' = $ubuntuTag
        '{CODEBELT_EXTENSIONS_XUNIT_APP_VERSION}' = '12.0.1'
        '{MICROSOFT_NET_TEST_SDK_VERSION}' = '18.3.0'
        '{MINVER_VERSION}' = '7.0.0'
        '{CODEBELT_COVERLET_MTP_VERSION}' = '10.1.0'
        '{MICROSOFT_TESTING_EXTENSIONS_HANGDUMP_VERSION}' = '2.4.1'
        '{XUNIT_V3_VERSION}' = '4.0.1'
        '{XUNIT_V3_RUNNER_CONSOLE_VERSION}' = '4.0.1'
        '{XUNIT_RUNNER_VISUALSTUDIO_VERSION}' = '4.0.0'
        '{CODEBELT_BOOTSTRAPPER_CONSOLE_VERSION}' = '5.0.5'
        '{CODEBELT_BOOTSTRAPPER_WEB_VERSION}' = '5.0.5'
        '{CODEBELT_BOOTSTRAPPER_WORKER_VERSION}' = '5.0.5'
        '{MICROSOFT_ASPNETCORE_OPENAPI_VERSION}' = $aspNetAlignedVersion
        '{MICROSOFT_ASPNETCORE_MVC_RAZOR_RUNTIMECOMPILATION_VERSION}' = $aspNetAlignedVersion
        '{MICROSOFT_EXTENSIONS_HOSTING_VERSION}' = '10.0.5'
    }
}

function Write-Utf8File {
    param(
        [string]$Path,
        [string]$Content
    )

    $directory = Split-Path -Path $Path -Parent
    if (-not (Test-Path $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Write-RenderedFileFromTemplate {
    param(
        [string]$RepoRoot,
        [string]$RelativePath,
        [string]$DestinationPath,
        [hashtable]$Map,
        [string]$GitRef
    )

    $content = Get-FileText -RepoRoot $RepoRoot -RelativePath $RelativePath -GitRef $GitRef
    $rendered = Apply-Replacements -Content $content -Map $Map
    Write-Utf8File -Path $DestinationPath -Content $rendered
}

function Write-ValidationSummary {
    param(
        [System.Collections.Generic.List[object]]$Results,
        [string]$GitRef,
        [string]$Mode
    )

    $passed = @($Results | Where-Object { $_.Status -eq 'PASS' }).Count
    $failed = @($Results | Where-Object { $_.Status -eq 'FAIL' }).Count
    $label = if ([string]::IsNullOrWhiteSpace($GitRef)) { 'WORKTREE' } else { $GitRef }

    Write-Host ("Validation target: {0}" -f $label)
    Write-Host ("Validation mode: {0}" -f $Mode)
    Write-Host ("Passed: {0}" -f $passed)
    Write-Host ("Failed: {0}" -f $failed)
    Write-Host ''

    foreach ($result in $Results) {
        $prefix = if ($result.Status -eq 'PASS') { '[PASS]' } else { '[FAIL]' }
        Write-Host ("{0} {1}" -f $prefix, $result.Name)
        if ($result.Status -eq 'FAIL') {
            Write-Host ("       {0}" -f $result.Details)
        }
    }

    return $failed
}

$repoRoot = Get-RepoRoot
$results = [System.Collections.Generic.List[object]]::new()

Add-ValidationResult -Results $results -Name 'All repo-managed skills include valid per-skill evals/evals.json' -Action {
    $skillRoot = Join-Path $repoRoot 'skills'
    $skillDirectories = Get-ChildItem -Path $skillRoot -Directory | Sort-Object Name

    foreach ($skillDir in $skillDirectories) {
        $relativeEvalPath = ('skills/{0}/evals/evals.json' -f $skillDir.Name)
        $evalText = Get-FileText -RepoRoot $repoRoot -RelativePath $relativeEvalPath -GitRef $Ref
        $evalData = $evalText | ConvertFrom-Json

        if ($evalData.skill_name -ne $skillDir.Name) {
            throw "$relativeEvalPath has skill_name '$($evalData.skill_name)' but expected '$($skillDir.Name)'"
        }

        if (-not $evalData.evals) {
            throw "$relativeEvalPath must define at least one eval"
        }

        if ($evalData.evals.Count -lt 1) {
            throw "$relativeEvalPath must contain at least one eval entry"
        }

        foreach ($eval in $evalData.evals) {
            if (-not $eval.id -and $eval.id -ne 0) {
                throw "$relativeEvalPath contains an eval without id"
            }
            if ([string]::IsNullOrWhiteSpace([string]$eval.prompt)) {
                throw "$relativeEvalPath contains an eval without prompt"
            }
            if ([string]::IsNullOrWhiteSpace([string]$eval.expected_output)) {
                throw "$relativeEvalPath contains an eval without expected_output"
            }
            if ($eval.PSObject.Properties.Name -contains 'files' -and $null -ne $eval.files) {
                $fixturePaths = @($eval.files)

                foreach ($fixturePath in $fixturePaths) {
                    if ([string]::IsNullOrWhiteSpace([string]$fixturePath)) {
                        throw "$relativeEvalPath contains a blank files entry"
                    }

                    $normalizedFixturePath = ([string]$fixturePath).Trim() -replace '\\', '/'
                    if ($normalizedFixturePath.StartsWith('/')) {
                        throw "$relativeEvalPath contains an absolute files entry '$fixturePath'"
                    }
                    if ($normalizedFixturePath -match '^[A-Za-z]:/') {
                        throw "$relativeEvalPath contains a drive-qualified files entry '$fixturePath'"
                    }
                    if (($normalizedFixturePath -split '/') -contains '..') {
                        throw "$relativeEvalPath contains a parent-directory files entry '$fixturePath'"
                    }
                    # Same rule as scripts/prepare-skill-evals.ps1, checked here so a misplaced fixture fails on every
                    # run instead of only when preparation happens to select the skill.
                    if ($normalizedFixturePath -notmatch '^evals/files/.+') {
                        throw "$relativeEvalPath eval $($eval.id) lists fixture '$fixturePath' outside evals/files/, which eval preparation rejects"
                    }

                    $skillRelativeFixturePath = 'skills/{0}/{1}' -f $skillDir.Name, $normalizedFixturePath
                    [void](Get-FileText -RepoRoot $repoRoot -RelativePath $skillRelativeFixturePath -GitRef $Ref)
                }
            }

            if ($eval.PSObject.Properties.Name -contains 'workspace' -and $null -ne $eval.workspace) {
                if ($eval.workspace -isnot [System.Management.Automation.PSCustomObject]) {
                    throw "$relativeEvalPath eval $($eval.id) has a non-object 'workspace'"
                }
                if ($eval.workspace.PSObject.Properties.Name -contains 'git' -and $eval.workspace.git -isnot [bool]) {
                    throw "$relativeEvalPath eval $($eval.id) must declare 'workspace.git' as a boolean"
                }
            }
        }
    }
}

Add-ValidationResult -Results $results -Name 'All repo-managed skills keep YAML frontmatter descriptions within 1024 characters' -Action {
    $skillRoot = Join-Path $repoRoot 'skills'
    $skillDirectories = Get-ChildItem -Path $skillRoot -Directory | Sort-Object Name

    foreach ($skillDir in $skillDirectories) {
        $skillRelativePath = ('skills/{0}/SKILL.md' -f $skillDir.Name)
        $skill = Get-FileText -RepoRoot $repoRoot -RelativePath $skillRelativePath -GitRef $Ref

        if ($skill -notmatch '(?ms)^---\r?\n(?<frontmatter>.*?)\r?\n---') {
            throw "$skillRelativePath must include YAML frontmatter delimited by ---"
        }

        $frontmatter = $matches['frontmatter']
        if ($frontmatter -notmatch '(?ms)^description:\s*>\s*\r?\n(?<description>(?:[ \t].*\r?\n?)*)') {
            throw "$skillRelativePath must include a folded YAML description block"
        }

        $descriptionLines = @(
            $matches['description'] -split '\r?\n' |
            ForEach-Object { $_.Trim() } |
            Where-Object { $_ -ne '' }
        )

        $description = [string]::Join(' ', $descriptionLines)
        if ($description.Length -gt 1024) {
            throw "$skillRelativePath frontmatter description must be 1024 characters or fewer; found $($description.Length)"
        }
    }
}

if ($MetadataOnly) {
    $metadataFailures = Write-ValidationSummary -Results $results -GitRef $Ref -Mode 'METADATA-ONLY'
    if ($metadataFailures -gt 0) {
        exit 1
    }
    exit 0
}

if ($Ref -and $Suite -eq 'Worktrees') { throw 'Run -Suite Worktrees from a checkout of the revision under test.' }
if (-not $Ref -and $Suite -in @('All', 'Worktrees')) {
    Add-ValidationResult -Results $results -Name 'Git worktree gates and simulated host coordination pass against real Git repositories' -Group 'Worktrees' -Action {
        $skillRoot = 'skills/git-worktree-merge'
        foreach ($pair in @(
            @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
            @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
            @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' }
        )) {
            $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical
            $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/scripts/$($pair.Name)"
            if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "Git worktree verifier process support drifted from '$($pair.Canonical)'." }
        }
        foreach ($name in @('GitProcess.cs', 'ExecutableResolver.cs', 'windows-owned-process.cs')) {
            $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/scripts/$name"
            $fixture = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/evals/files/coordination/runtime/$name"
            if (-not (Test-NormalizedEqual $fixture $bundled)) { throw "Workspace runtime fixture process support drifted from '$name'." }
        }

        . (Join-Path $PSScriptRoot 'file-based-app.ps1')
        $artifacts = $null
        try {
            $assemblies = @{}
            foreach ($tool in @('scripts/worktree-state.cs', 'evals/files/coordination/runtime/workspace-host.cs')) {
                $source = Join-Path $repoRoot "$skillRoot/$tool"
                $assemblyName = [IO.Path]::GetFileNameWithoutExtension($source) + '.dll'
                $assembly = (Get-FileBasedAppCommand -SourcePath $source).Assembly
                if (-not $assembly) {
                    # The cache can be unavailable with ambient MSBuild configuration. Still build each app once per suite.
                    if (-not $artifacts) { $artifacts = [IO.Directory]::CreateTempSubdirectory('agentic-worktree-build-').FullName }
                    & dotnet build $source --artifacts-path $artifacts --nologo -v quiet
                    if ($LASTEXITCODE -ne 0) { throw "$tool build exited $LASTEXITCODE." }
                    $assembly = Find-FileBasedAppAssembly -Root $artifacts -AssemblyName $assemblyName
                    if (-not $assembly) { throw "$tool build did not produce $assemblyName." }
                }
                $assemblies[$assemblyName] = $assembly
            }
            & dotnet run --file (Join-Path $PSScriptRoot 'tests/worktree-integration.cs') -- $assemblies['worktree-state.dll']
            if ($LASTEXITCODE -ne 0) { throw "Git worktree functional tests exited $LASTEXITCODE." }
            & dotnet run --file (Join-Path $PSScriptRoot 'tests/worktree-coordination.cs') -- $assemblies['workspace-host.dll'] $assemblies['worktree-state.dll']
            if ($LASTEXITCODE -ne 0) { throw "Simulated worktree coordination tests exited $LASTEXITCODE." }
        } finally {
            if ($artifacts) { [IO.Directory]::Delete($artifacts, $true) }
        }
    }
}

$script:ParallelTemplateSuiteResults = @{}
if ([string]::IsNullOrWhiteSpace($Ref) -and $Suite -in @('All', 'Templates')) {
    # Independent black-box template and skill-tool regression suites run once as a bounded parallel batch
    # (longest-first) instead of sequentially. Each validation entry below still enforces its own content,
    # drift, exit-code, and PASS-marker assertions in order; -Ref mode keeps its isolated per-ref path.
    $templateSuiteBatch = @(
        # Generated app and library solutions build and test independently, so they are separate work items.
        @{ Key = 'scaffold-mtp-lib'; Kind = 'pwsh'; PsScripts = @('scripts/tests/test-scaffold-mtp.ps1'); ToolSources = @(); TestSource = ''; ExtraArgs = @('-Scope', 'Library') },
        @{ Key = 'scaffold-mtp-app'; Kind = 'pwsh'; PsScripts = @('scripts/tests/test-scaffold-mtp.ps1'); ToolSources = @(); TestSource = ''; ExtraArgs = @('-Scope', 'App') },
        @{ Key = 'git-remote-release'; Kind = 'dotnet'; ToolSources = @('skills/git-remote-release/scripts/collect-release-evidence.cs'); TestSource = 'scripts/tests/git-remote-release-tests.cs'; ExtraArgs = @(); PsScripts = @() },
        # The focused agent-smith checks and its ref-isolation scenarios share no state, so they are separate work items.
        @{ Key = 'agent-smith-ref'; Kind = 'pwsh'; PsScripts = @('scripts/tests/test-agent-smith-ref.ps1'); ToolSources = @(); TestSource = ''; ExtraArgs = @() },
        @{ Key = 'agent-smith'; Kind = 'pwsh'; PsScripts = @('scripts/tests/test-agent-smith.ps1'); ToolSources = @(); TestSource = ''; ExtraArgs = @() },
        @{ Key = 'dotnet-test'; Kind = 'dotnet'; ToolSources = @('skills/dotnet-test/scripts/dotnet-test.cs'); TestSource = 'scripts/tests/dotnet-test-tests.cs'; ExtraArgs = @('REPO:skills/dotnet-test'); PsScripts = @() },
        @{ Key = 'git-visual-commits'; Kind = 'dotnet'; ToolSources = @('skills/git-visual-commits/scripts/validate-commit.cs'); TestSource = 'scripts/tests/git-visual-commits-tests.cs'; ExtraArgs = @(); PsScripts = @() },
        @{ Key = 'dotnet-nuget-update'; Kind = 'dotnet'; ToolSources = @('skills/dotnet-nuget-update/scripts/nuget-update.cs'); TestSource = 'scripts/tests/dotnet-nuget-update-tests.cs'; ExtraArgs = @(); PsScripts = @() },
        @{ Key = 'dotnet-remote-testing'; Kind = 'dotnet'; ToolSources = @('skills/dotnet-remote-testing/scripts/remote-test.cs'); TestSource = 'scripts/tests/dotnet-remote-testing-tests.cs'; ExtraArgs = @('REPO:skills/dotnet-remote-testing'); PsScripts = @() },
        @{ Key = 'dotnet-segregated-assets'; Kind = 'dotnet'; ToolSources = @('skills/dotnet-segregated-assets/scripts/segregate-assets.cs'); TestSource = 'scripts/tests/dotnet-segregated-assets-tests.cs'; ExtraArgs = @('REPO:skills/dotnet-segregated-assets'); PsScripts = @() },
        @{ Key = 'dotnet-benchmark'; Kind = 'dotnet'; ToolSources = @('skills/dotnet-benchmark/scripts/check-benchmark-requirements.cs'); TestSource = 'scripts/tests/dotnet-benchmark-tests.cs'; ExtraArgs = @('REPO:skills/dotnet-benchmark'); PsScripts = @() }
    )
    $script:ParallelTemplateSuiteResults = Invoke-ParallelTemplateSuites -Suites $templateSuiteBatch -RepoRoot $repoRoot
}

Add-ValidationResult -Results $results -Name 'dotnet-csrun source fixtures and published example stay coherent' -Group 'Templates' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-csrun/SKILL.md' -GitRef $Ref
    Assert-Contains -Name 'dotnet-csrun' -Content $skill -Needle 'Compiled only'
    Assert-Contains -Name 'dotnet-csrun' -Content $skill -Needle 'Unverified'
    $fixture = (Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-csrun/evals/files/console.json' -GitRef $Ref) | ConvertFrom-Json
    $published = [regex]::Match($skill, "(?s)source = @'\r?\n(.*?)\r?\n'@").Groups[1].Value
    if ($published.Replace("`r`n", "`n") -cne $fixture.source.Replace("`r`n", "`n")) { throw 'dotnet-csrun published source differs from its console fixture.' }
    foreach ($link in [regex]::Matches($skill, '\]\(([^)]+)\)')) {
        $path = $link.Groups[1].Value
        if ($path -notmatch '://') { [void](Get-FileText -RepoRoot $repoRoot -RelativePath "skills/dotnet-csrun/$path" -GitRef $Ref) }
    }
    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/dotnet-csrun/scripts/$($pair.Name)" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "dotnet-csrun/scripts/$($pair.Name) drifted from $($pair.Canonical)." }
    }
    # The csrun regressions run in the Tooling suite: the test project compiles the skill's own artifact sources in-process
    # and drives sample-tools.cs and validate.cs as built black boxes. Guard that wiring so the coverage cannot drop silently.
    $sampleTools = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-csrun/scripts/sample-tools.cs' -GitRef $Ref
    $testProject = Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/test/Agentic.Tooling.Tests/Agentic.Tooling.Tests.csproj' -GitRef $Ref
    foreach ($source in @('SampleArtifacts.cs', 'EngineCache.cs')) {
        Assert-Contains -Name 'sample-tools.cs' -Content $sampleTools -Needle "#:include $source"
        Assert-Contains -Name 'Agentic.Tooling.Tests.csproj' -Content $testProject -Needle "skills/dotnet-csrun/scripts/$source"
    }
    foreach ($test in @('CsrunSampleArtifactsTest', 'CsrunEngineCacheTest', 'CsrunCommandLineTest', 'CsrunPowerShellWrapperTest')) {
        [void](Get-FileText -RepoRoot $repoRoot -RelativePath "tooling/test/Agentic.Tooling.Tests/Skills/$test.cs" -GitRef $Ref)
    }
}

Add-ValidationResult -Results $results -Name 'Git remote PR routing and deterministic workflow stay integrated' -Group 'Pr' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) { return }
    $prSkill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-remote-pr/SKILL.md' -GitRef $Ref
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'AGENTS.md' -GitRef $Ref
    $readme = Get-FileText -RepoRoot $repoRoot -RelativePath 'README.md' -GitRef $Ref
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '### PR Skill Routing'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '| [git-remote-pr](skills/git-remote-pr/SKILL.md) |'
    Assert-Contains -Name 'git-remote-pr/SKILL.md' -Content $prSkill -Needle '**Body ownership policy:**'
    foreach ($command in @('prepare', 'themes', 'plan', 'execute')) {
        Assert-Contains -Name 'git-remote-pr/SKILL.md' -Content $prSkill -Needle "scripts/git-remote-pr.cs -- $command "
    }
    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/git-remote-pr/scripts/$($pair.Name)"
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "git-remote-pr process support drifted from '$($pair.Canonical)'." }
    }
    . (Join-Path $PSScriptRoot 'file-based-app.ps1')
    $source = Join-Path $repoRoot 'skills/git-remote-pr/scripts/git-remote-pr.cs'
    $artifacts = $null
    try {
        $assembly = (Get-FileBasedAppCommand -SourcePath $source).Assembly
        if (-not $assembly) {
            $artifacts = [IO.Directory]::CreateTempSubdirectory('agentic-pr-build-').FullName
            & dotnet build $source --artifacts-path $artifacts --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw "git-remote-pr.cs build exited $LASTEXITCODE." }
            $assembly = Find-FileBasedAppAssembly -Root $artifacts -AssemblyName 'git-remote-pr.dll'
            if (-not $assembly) { throw 'git-remote-pr.cs build did not produce git-remote-pr.dll.' }
        }
        & dotnet run --file (Join-Path $PSScriptRoot 'tests/git-remote-pr-tests.cs') -- $assembly
        if ($LASTEXITCODE -ne 0) { throw 'git-remote-pr deterministic regressions failed.' }
    } finally {
        if ($artifacts) { [IO.Directory]::Delete($artifacts, $true) }
    }
}

Add-ValidationResult -Results $results -Name 'Release evidence collection preserves squash contributors and rejects incomplete sources' -Action {
    $releaseSkill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-remote-release/SKILL.md' -GitRef $Ref
    Assert-Contains -Name 'git-remote-release/SKILL.md' -Content $releaseSkill -Needle 'Do not put temporary evidence or draft release notes in the current repository, including ignored repository-local folders.'
    Assert-NotContains -Name 'git-remote-release/SKILL.md' -Content $releaseSkill -Needle "or the repository's ignored `.bot/` directory"
    Assert-Contains -Name 'git-remote-release/SKILL.md' -Content $releaseSkill -Needle 'Drop `Co-authored-by` trailers unless GitHub deterministically resolves them to a verified GitHub `User` account (`type: User`)'
    Assert-NotContains -Name 'git-remote-release/SKILL.md' -Content $releaseSkill -Needle 'An unmapped trailer retains its recorded name in Sources'

    Assert-Contains -Name 'git-remote-release/SKILL.md' -Content $releaseSkill -Needle 'dotnet run --file <skill-directory>/scripts/collect-release-evidence.cs -- collect <owner/repo> <previous-ref> <current-ref>'
    Assert-Contains -Name 'git-remote-release/SKILL.md' -Content $releaseSkill -Needle 'dotnet run --file <skill-directory>/scripts/collect-release-evidence.cs -- verify'

    # The collector and its tests are built and run as black boxes; the tests put a fake gh first on PATH.
    $scripts = 'skills/git-remote-release/scripts'
    foreach ($pair in @(
        @{ Canonical = 'skills/git-remote-pr/scripts/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'skills/git-remote-pr/scripts/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'skills/git-remote-pr/scripts/GitProcess.cs'; Name = 'GitProcess.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "$scripts/$($pair.Name)" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "git-remote-release/scripts/$($pair.Name) drifted from $($pair.Canonical)." }
    }
    if ([string]::IsNullOrWhiteSpace($Ref)) {
        $batchResult = $script:ParallelTemplateSuiteResults['git-remote-release']
        if ($null -eq $batchResult) { throw 'git-remote-release template suite was not executed.' }
        if ($batchResult.ExitCode -ne 0) { throw "Release evidence regression checks failed:`n$(($batchResult.Output -join [Environment]::NewLine).Trim())" }
        return
    }
    $source = Join-Path $repoRoot "$scripts/collect-release-evidence.cs"
    $tests = Join-Path $repoRoot 'scripts/tests/git-remote-release-tests.cs'
    $work = [IO.Directory]::CreateTempSubdirectory('agentic-release-evidence-').FullName
    try {
        # Rebuild the tool and its tests from the named commit, not from the working tree.
        foreach ($rel in @("$scripts/collect-release-evidence.cs", "$scripts/ReleaseEvidence.cs", "$scripts/GitProcess.cs", "$scripts/ExecutableResolver.cs",
            "$scripts/windows-owned-process.cs", "$scripts/ProgressFile.cs", 'scripts/tests/git-remote-release-tests.cs', 'scripts/eval-runners/windows-owned-process.cs')) {
            Write-Utf8File -Path (Join-Path $work "tree/$rel") -Content (Get-FileText -RepoRoot $repoRoot -RelativePath $rel -GitRef $Ref)
        }
        $source = Join-Path $work "tree/$scripts/collect-release-evidence.cs"
        $tests = Join-Path $work 'tree/scripts/tests/git-remote-release-tests.cs'
        & dotnet build $source --artifacts-path (Join-Path $work 'build') --nologo -v quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "collect-release-evidence.cs build exited $LASTEXITCODE." }
        $assembly = Get-ChildItem -LiteralPath (Join-Path $work 'build') -Recurse -Filter 'collect-release-evidence.dll' | Where-Object { $_.FullName -match '[\\/]bin[\\/]' } | Select-Object -First 1
        if (-not $assembly) { throw 'collect-release-evidence.cs build did not produce collect-release-evidence.dll.' }
        $output = & dotnet run --file $tests -- $assembly.FullName 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Release evidence regression checks failed:`n$(($output | Out-String).Trim())" }
    } finally {
        [IO.Directory]::Delete($work, $true)
    }
}

Add-ValidationResult -Results $results -Name 'dotnet-nuget-update tool audits, updates and reports feed reads as a black box' -Action {
    $nugetSkill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-nuget-update/SKILL.md' -GitRef $Ref
    Assert-Contains -Name 'dotnet-nuget-update/SKILL.md' -Content $nugetSkill -Needle 'dotnet run --file "<skill-root>/scripts/nuget-update.cs" -- audit "<repo-root>"'
    Assert-NotContains -Name 'dotnet-nuget-update/SKILL.md' -Content $nugetSkill -Needle '.ps1'

    # The tool and its tests are built and run as black boxes; feeds are local folders or a loopback HTTP server.
    $scripts = 'skills/dotnet-nuget-update/scripts'
    $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs' -GitRef $Ref
    $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "$scripts/ProgressFile.cs" -GitRef $Ref
    if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "dotnet-nuget-update/scripts/ProgressFile.cs drifted from tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs." }
    if ([string]::IsNullOrWhiteSpace($Ref)) {
        $batchResult = $script:ParallelTemplateSuiteResults['dotnet-nuget-update']
        if ($null -eq $batchResult) { throw 'dotnet-nuget-update template suite was not executed.' }
        $text = ($batchResult.Output -join [Environment]::NewLine).Trim()
        if ($batchResult.ExitCode -ne 0) { throw "dotnet-nuget-update regression checks failed:`n$text" }
        if ($text -notmatch 'PASS dotnet-nuget-update deterministic tests') { throw "dotnet-nuget-update tests did not report their terminal PASS line:`n$text" }
        return
    }
    $tree = $repoRoot
    $work = [IO.Directory]::CreateTempSubdirectory('agentic-nuget-update-').FullName
    try {
        # Rebuild the tool and its tests from the named commit, not from the working tree.
        $tree = Join-Path $work 'tree'
        $fixtures = @(& git -C $repoRoot ls-tree -r --name-only $Ref -- 'skills/dotnet-nuget-update/evals/files/scoped-frameworks')
        foreach ($rel in @("$scripts/nuget-update.cs", "$scripts/NuGetCore.cs", "$scripts/NuGetCommands.cs", "$scripts/ProgressFile.cs", 'scripts/tests/dotnet-nuget-update-tests.cs',
            'skills/git-remote-pr/scripts/GitProcess.cs', 'skills/git-remote-pr/scripts/ExecutableResolver.cs', 'scripts/eval-runners/windows-owned-process.cs') + $fixtures) {
            Write-Utf8File -Path (Join-Path $tree $rel) -Content (Get-FileText -RepoRoot $repoRoot -RelativePath $rel -GitRef $Ref)
        }
        & dotnet build (Join-Path $tree "$scripts/nuget-update.cs") --artifacts-path (Join-Path $work 'build') --nologo -v quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "nuget-update.cs build exited $LASTEXITCODE." }
        $assembly = Get-ChildItem -LiteralPath (Join-Path $work 'build') -Recurse -Filter 'nuget-update.dll' | Where-Object { $_.FullName -match '[\\/]bin[\\/]' } | Select-Object -First 1
        if (-not $assembly) { throw 'nuget-update.cs build did not produce nuget-update.dll.' }
        Push-Location $tree
        try {
            $output = & dotnet run --file (Join-Path $tree 'scripts/tests/dotnet-nuget-update-tests.cs') -- $assembly.FullName 2>&1
            $exitCode = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        $text = ($output | Out-String).Trim()
        if ($exitCode -ne 0) { throw "dotnet-nuget-update regression checks failed:`n$text" }
        if ($text -notmatch 'PASS dotnet-nuget-update deterministic tests') { throw "dotnet-nuget-update tests did not report their terminal PASS line:`n$text" }
    } finally {
        [IO.Directory]::Delete($work, $true)
    }
}

Add-ValidationResult -Results $results -Name 'Active local shell guidance rejects only legacy PowerShell executable use' -Action {
    $findings = @(Get-LocalShellPolicyFindings -RepoRoot $repoRoot -GitRef $Ref)

    if ($findings.Count -gt 0) {
        $details = @(
            $findings | ForEach-Object {
                '{0}:{1}: {2}`n       {3}' -f $_.Path, $_.LineNumber, $_.Message, $_.Line.Trim()
            }
        )

        throw ("Legacy `powershell` executable usage is still present; update these lines:`n" + ($details -join "`n"))
    }
}

Add-ValidationResult -Results $results -Name 'Local shell policy scanner rejects legacy executable invocations and allows valid terminology' -Action {
    $legacyShell = 'power' + 'shell'
    $legacyExe = $legacyShell + '.exe'
    $fence = [string]([char]96) * 3

    $cases = @(
        [pscustomobject]@{
            Name = 'maintained skill legacy command'
            Path = 'skills/example/case-01.md'
            Content = "$legacyShell -NoProfile -File ./scripts/example.ps1"
            ExpectViolation = $true
        }
        [pscustomobject]@{
            Name = 'case-variant legacy command'
            Path = 'skills/example/case-02.md'
            Content = ('PoWeR' + 'ShElL -NoProfile -File ./scripts/example.ps1')
            ExpectViolation = $true
        }
        [pscustomobject]@{
            Name = 'legacy executable command'
            Path = 'skills/example/case-03.md'
            Content = "$legacyExe -Command Get-ChildItem"
            ExpectViolation = $true
        }
        [pscustomobject]@{
            Name = 'pwsh script command'
            Path = 'skills/example/case-04.md'
            Content = 'pwsh -NoProfile -File ./scripts/example.ps1'
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'bash command'
            Path = 'skills/example/case-05.md'
            Content = 'bash ./scripts/example.sh'
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'workflow bash shell'
            Path = '.github/workflows/case-06.yml'
            Content = 'shell: bash'
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'workflow pwsh shell'
            Path = '.github/workflows/case-07.yml'
            Content = 'shell: pwsh'
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'powershell fence'
            Path = 'skills/example/case-08.md'
            Content = $fence + 'powershell' + [Environment]::NewLine + '$value = 1' + [Environment]::NewLine + $fence
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'PowerShell session prose'
            Path = 'skills/example/case-09.md'
            Content = 'Use a PowerShell session if that is the host the user already chose.'
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'released changelog exclusion'
            Path = 'CHANGELOG.md'
            Content = "$legacyShell -File ./scripts/example.ps1"
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'obsolete skill exclusion'
            Path = 'skills/skill-creator-agnostic/SKILL.md'
            Content = "$legacyShell -File ./scripts/example.ps1"
            ExpectViolation = $false
        }
        [pscustomobject]@{
            Name = 'legacy workflow shell'
            Path = '.github/workflows/case-11.yml'
            Content = "shell: $legacyShell"
            ExpectViolation = $true
        }
    )

    $items = foreach ($case in $cases) {
        [pscustomobject]@{
            Path = $case.Path
            Content = $case.Content
        }
    }

    $findings = Get-LocalShellPolicyFindingsFromContentItems -Items $items

    foreach ($case in $cases) {
        $caseFindings = @($findings | Where-Object { $_.Path -eq $case.Path })

        if ($case.ExpectViolation -and $caseFindings.Count -eq 0) {
            throw "Expected a finding for '$($case.Name)' but none was reported."
        }

        if (-not $case.ExpectViolation -and $caseFindings.Count -gt 0) {
            throw "Expected no finding for '$($case.Name)' but found: $($caseFindings[0].Message)"
        }
    }
}

Add-ValidationResult -Results $results -Name 'Repository docs define the local shell execution policy' -Action {
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'AGENTS.md' -GitRef $Ref
    $contributing = Get-FileText -RepoRoot $repoRoot -RelativePath 'CONTRIBUTING.md' -GitRef $Ref

    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '### Local Shell Execution'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Agents may use any appropriate local shell.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'use PowerShell 7+ through `pwsh`; never invoke `powershell` or `powershell.exe`'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'pwsh -NoProfile -File ./scripts/validate-skill-templates.ps1'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'pwsh -NoProfile -File ./scripts/validate-skill-templates.ps1 -Ref HEAD'
}

Add-ValidationResult -Results $results -Name 'Deprecated skill-creator-agnostic contract stays explicit' -Action {
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'AGENTS.md' -GitRef $Ref
    $readme = Get-FileText -RepoRoot $repoRoot -RelativePath 'README.md' -GitRef $Ref
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/skill-creator-agnostic/SKILL.md' -GitRef $Ref
    $evals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/skill-creator-agnostic/evals/evals.json' -GitRef $Ref

    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '`skill-creator-agnostic` is deprecated, no longer maintained, and retained only for backward compatibility until 1.0.0.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Agents must not use it for new skill creation, skill modification, or benchmarking; use Anthropic''s `skill-creator` directly and apply the repository-specific requirements from this `AGENTS.md`.'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '`skill-creator-agnostic` is intentionally omitted from the recommended always-on install list.'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '| [skill-creator-agnostic](skills/skill-creator-agnostic/SKILL.md) | **⚠️ Deprecated**'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'Do not install it for new work; use Anthropic `skill-creator` and apply the repository rules in `AGENTS.md`.'
    Assert-Contains -Name 'skill-creator-agnostic/SKILL.md' -Content $skill -Needle 'DEPRECATED — no longer maintained and scheduled for removal in 1.0.0.'
    Assert-Contains -Name 'skill-creator-agnostic/SKILL.md' -Content $skill -Needle '> [!CAUTION]'
    Assert-Contains -Name 'skill-creator-agnostic/SKILL.md' -Content $skill -Needle 'Use Anthropic `skill-creator` + `AGENTS.md` instead.'
    Assert-Contains -Name 'skill-creator-agnostic/SKILL.md' -Content $skill -Needle 'Do not continue or recommend the historical `skill-creator-agnostic` workflow as an alternative implementation.'
    Assert-NotContains -Name 'skill-creator-agnostic/SKILL.md' -Content $skill -Needle '## Workflow'
    Assert-Contains -Name 'skill-creator-agnostic/evals/evals.json' -Content $evals -Needle 'Anthropic skill-creator'
    Assert-Contains -Name 'skill-creator-agnostic/evals/evals.json' -Content $evals -Needle 'no longer maintained'
    Assert-Contains -Name 'skill-creator-agnostic/evals/evals.json' -Content $evals -Needle '1.0.0'
    Assert-Contains -Name 'skill-creator-agnostic/evals/evals.json' -Content $evals -Needle 'Does not recommend skill-creator-agnostic as a companion or alternative implementation'
}

Add-ValidationResult -Results $results -Name 'App skill collects target framework and conditional web_variant' -Action {
    $forms = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/FORMS.md' -GitRef $Ref
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle '### target_framework'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'If native structured input widgets are unavailable, fall back to the deterministic plain-text interaction format described in the presentation rules below.'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'If the user leaves this field blank after seeing that default, accept `{solution_name}` and continue instead of asking again.'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'Newest generally supported .NET LTS channel'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'every generally supported non-preview .NET LTS and STS channel'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle "Prefer the host's native structured input controls for every field when they are available."
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'Start with `Field: <field-name>`'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'If the user explicitly says `console` or `worker`, preselect that host type and skip asking `app_host_types` again unless the user clearly requested multiple host types.'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'In plain-text fallback mode, do not add a conversational preamble before a field. Start immediately with `Field: <field-name>`.'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'compute one quick-pick suggestion per generally supported non-preview `.NET` channel'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'Include every other supported LTS and STS channel as additional selectable choices'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'If a field with a `default` or `computed_default` is shown to the user and they leave it blank, treat that as accepting the presented recommended value.'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle '### web_variant'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle '**show_when:** `app_host_types` includes `Web`'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'Web API (Recommended)'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'Empty Web'
    Assert-Contains -Name 'dotnet-new-app-slnx/FORMS.md' -Content $forms -Needle 'Web App / Razor'
}

Add-ValidationResult -Results $results -Name 'App skill documents web-family AppType mapping and package version resolution' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/SKILL.md' -GitRef $Ref
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '## Non-Negotiable Output Contract'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'The scaffold is incomplete unless it produces all required artifacts for the selected host types.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'the solution file named `{SOLUTION_NAME}.slnx` with the original user-facing casing preserved'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'If you cannot generate any required artifact from the documented templates and rules, halt and report the mismatch instead of improvising'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Treat the scaffold as a fidelity copy of the documented template set, not a "best effort" approximation.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '## Step 3: Resolve Dynamic Dependency Versions'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'scripts/resolve-package-versions.cs'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'dotnet run --file "<skill-root>/scripts/resolve-package-versions.cs" -- --target-framework <TargetFramework>'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'dotnet run --file "<skill-root>/scripts/restore-missing-shared-assets.cs"'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'current working directory'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'If the host does not render native form controls, follow the deterministic plain-text fallback defined in `FORMS.md` instead of improvising your own questioning style.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Consistency matters more than creativity during parameter collection.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'If the user already said `console` or `worker`, preselect that host type and continue with the next unresolved field instead of re-asking `app_host_types`.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'do not add extra conversational lead-ins between fields.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'treat a blank response as accepting that shown value'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Web` as the host family'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Do **not** substitute vanilla .NET hosting code as a workaround.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '`Directory.Packages.props` is the authoritative source of NuGet package versions for the generated app scaffold.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Do **not** inline `Version=` attributes into `.csproj` files or `Directory.Build.props` as a workaround for restore or build issues.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'If the lookup step fails, halt and report it instead of guessing.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '`TargetFramework` belongs in the generated root `Directory.Build.props`, not in the generated app or test `.csproj` files.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '`testenvironments.json` is a required shared scaffold asset. Do **not** silently omit it.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Do not selectively copy only "key" shared files.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'expect MinVer to report a placeholder pre-release version such as `0.0.0-alpha.0` until the user initializes git and adds a version tag'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'The solution file must be named `{SOLUTION_NAME}.slnx`, not `{REPO_SLUG}.slnx` and not any lowercased variant.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'The `.slnx` file is required even for single-host scaffolds.'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Every file listed in `assets/shared.manifest.json` exists in the generated repo at its declared relative path'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'No generated app or test `.csproj` file introduces `<TargetFramework>`'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '{AppType} = Web'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '{AppType} = Api'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '{AppType} = Mvc'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle '{AppType} = WebApp'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation'
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'Worker.cs'
}

Add-ValidationResult -Results $results -Name 'Both scaffolds select xUnit 4, Codebelt 12 and native MTP coverage together' -Action {
    foreach ($variant in @('app', 'lib')) {
        $skillRoot = "skills/dotnet-new-$variant-slnx"
        $assetVariant = if ($variant -eq 'app') { 'app' } else { 'library' }
        $props = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/$assetVariant/Directory.Build.props" -GitRef $Ref
        $packages = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared/Directory.Packages.props" -GitRef $Ref
        $global = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared/global.json" -GitRef $Ref | ConvertFrom-Json
        $manifest = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared.manifest.json" -GitRef $Ref | ConvertFrom-Json
        $skill = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/SKILL.md" -GitRef $Ref
        if ($global.test.runner -ne 'Microsoft.Testing.Platform' -or $manifest.files -notcontains 'global.json') {
            throw "$skillRoot must ship and inventory the SDK MTP runner opt-in."
        }
        $codebeltTestPackage = 'Codebelt.Extensions.Xunit.App'
        foreach ($id in @('Codebelt.Coverlet.MTP', 'Microsoft.Testing.Extensions.HangDump', $codebeltTestPackage, 'xunit.v3', 'xunit.v3.runner.console')) {
            Assert-Contains -Name $skillRoot -Content $props -Needle "<PackageReference Include=`"$id`""
            Assert-Contains -Name $skillRoot -Content $packages -Needle "<PackageVersion Include=`"$id`""
        }
        foreach ($id in @('coverlet.collector', 'coverlet.msbuild', 'coverlet.MTP', 'Microsoft.Testing.Extensions.CodeCoverage', 'Microsoft.Testing.Extensions.TrxReport')) {
            Assert-NotContains -Name $skillRoot -Content $props -Needle "Include=`"$id`""
            Assert-NotContains -Name $skillRoot -Content $packages -Needle "Include=`"$id`""
        }
        Assert-Contains -Name $skillRoot -Content $skill -Needle 'Consider releases across all major lines.'
        Assert-Contains -Name $skillRoot -Content $skill -Needle 'try the next newest listed stable candidate'
        Assert-Contains -Name $skillRoot -Content $skill -Needle '--report-xunit-trx --coverlet --coverlet-output-format opencover'
        if ($variant -eq 'lib') {
            $pipeline = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared/.github/workflows/ci-pipeline.yml" -GitRef $Ref
            Assert-NotContains -Name $skillRoot -Content $pipeline -Needle '--report-trx'
        }
        Assert-Contains -Name $skillRoot -Content $props -Needle '<UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>'
        Assert-Contains -Name $skillRoot -Content $props -Needle 'MinVer'
    }
}

if ([string]::IsNullOrWhiteSpace($Ref)) {
    Add-ValidationResult -Results $results -Name 'Generated app and library scaffolds execute Codebelt v12 tests with native MTP artifacts' -Action {
        foreach ($pair in @(@{ Key = 'scaffold-mtp-app'; Scope = 'App' }, @{ Key = 'scaffold-mtp-lib'; Scope = 'Library' })) {
            $batchResult = $script:ParallelTemplateSuiteResults[$pair.Key]
            if ($null -eq $batchResult) { throw "$($pair.Key) template suite was not executed." }
            if ($batchResult.ExitCode -ne 0) {
                throw ($batchResult.Output -join [Environment]::NewLine)
            }
            Assert-Contains -Name $pair.Key -Content ($batchResult.Output -join "`n") -Needle "[PASS] Scaffold MTP regressions passed ($($pair.Scope))."
        }
        # Resolver candidate discovery runs once, in the Tooling suite, rather than in a second build here.
        [void](Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/test/Agentic.Tooling.Tests/Skills/RestoreSharedAssetsCharacterizationTest.cs')
    }
} elseif ($Suite -in @('All', 'Templates')) {
    Write-Host '[SKIP] Scaffold MTP execution reads working-tree assets; ref validation uses revision-aware template checks only.'
}

Add-ValidationResult -Results $results -Name 'App package template uses specific version placeholders' -Action {
    $packages = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/Directory.Packages.props' -GitRef $Ref
    Assert-NotContains -Name 'app Directory.Packages.props' -Content $packages -Needle '{LATEST}'
    Assert-Contains -Name 'app Directory.Packages.props' -Content $packages -Needle 'MinVer'
    Assert-NotContains -Name 'app Directory.Packages.props' -Content $packages -Needle 'BenchmarkDotNet'
    Assert-NotContains -Name 'app Directory.Packages.props' -Content $packages -Needle 'Codebelt.SharedKernel'
    Assert-Contains -Name 'app Directory.Packages.props' -Content $packages -Needle '{CODEBELT_BOOTSTRAPPER_WEB_VERSION}'
    Assert-Contains -Name 'app Directory.Packages.props' -Content $packages -Needle '{MICROSOFT_ASPNETCORE_OPENAPI_VERSION}'
    Assert-Contains -Name 'app Directory.Packages.props' -Content $packages -Needle '{MICROSOFT_ASPNETCORE_MVC_RAZOR_RUNTIMECOMPILATION_VERSION}'
    Assert-Contains -Name 'app Directory.Packages.props' -Content $packages -Needle '{MICROSOFT_EXTENSIONS_HOSTING_VERSION}'
}

Add-ValidationResult -Results $results -Name 'App shared Directory.Packages.props matches actual app asset PackageReference set' -Action {
    $packageTemplate = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/Directory.Packages.props' -GitRef $Ref
    $templatePackages = [regex]::Matches($packageTemplate, '<PackageVersion Include="([^"]+)"') |
        ForEach-Object { $_.Groups[1].Value } |
        Sort-Object -Unique

    $assetPaths = @(
        'skills/dotnet-new-app-slnx/assets/app/Directory.Build.props',
        'skills/dotnet-new-app-slnx/assets/app/console.csproj',
        'skills/dotnet-new-app-slnx/assets/app/test.csproj',
        'skills/dotnet-new-app-slnx/assets/app/web.csproj',
        'skills/dotnet-new-app-slnx/assets/app/web-api.csproj',
        'skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj',
        'skills/dotnet-new-app-slnx/assets/app/webapp.csproj',
        'skills/dotnet-new-app-slnx/assets/app/worker.csproj'
    )

    $referencedPackages = foreach ($path in $assetPaths) {
        $content = Get-FileText -RepoRoot $repoRoot -RelativePath $path -GitRef $Ref
        [regex]::Matches($content, '<PackageReference Include="([^"]+)"') |
            ForEach-Object { $_.Groups[1].Value }
    }
    $referencedPackages = @($referencedPackages | Sort-Object -Unique)

    $extraPackages = @($templatePackages | Where-Object { $referencedPackages -notcontains $_ })
    $missingPackages = @($referencedPackages | Where-Object { $templatePackages -notcontains $_ })

    if ($extraPackages.Count -gt 0) {
        throw "app Directory.Packages.props includes unused packages: $($extraPackages -join ', ')"
    }

    if ($missingPackages.Count -gt 0) {
        throw "app Directory.Packages.props is missing referenced packages: $($missingPackages -join ', ')"
    }
}

Add-ValidationResult -Results $results -Name 'App project templates keep TargetFramework centralized in Directory.Build.props' -Action {
    $projectTemplates = @(
        'skills/dotnet-new-app-slnx/assets/app/console.csproj',
        'skills/dotnet-new-app-slnx/assets/app/web.csproj',
        'skills/dotnet-new-app-slnx/assets/app/web-api.csproj',
        'skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj',
        'skills/dotnet-new-app-slnx/assets/app/webapp.csproj',
        'skills/dotnet-new-app-slnx/assets/app/worker.csproj',
        'skills/dotnet-new-app-slnx/assets/app/test.csproj'
    )

    foreach ($path in $projectTemplates) {
        $content = Get-FileText -RepoRoot $repoRoot -RelativePath $path -GitRef $Ref
        Assert-NotContains -Name $path -Content $content -Needle '<TargetFramework>'
    }
}

Add-ValidationResult -Results $results -Name 'App reference guide uses ROOT_NAMESPACE contract and web-family variant mapping' -Action {
    $guide = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/references/app.md' -GitRef $Ref
    Assert-NotContains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '{NS}'
    Assert-NotContains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '{REPO_SLUG}/'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '{ROOT_NAMESPACE}.{AppType}'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'current working directory'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'do not create an extra solution-named wrapper folder'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '{SOLUTION_NAME}.slnx'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Do **not** derive the `.slnx` filename from `{REPO_SLUG}` or any lowercased variant.'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Treat the files shown in this tree as required output, not aspirational examples.'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '## Required Shared Asset Inventory'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Do not cherry-pick only the files that feel essential.'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Root `AGENTS.md` is the single generated agent-instruction source.'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Even when there is only one host type, still generate the `.slnx` file'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Directory.Packages.props` is the authoritative version source for app scaffolds.'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Do **not** duplicate `<TargetFramework>` inside the generated app or test `.csproj` files as a workaround.'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'scripts/resolve-package-versions.cs'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'dotnet run --file "<skill-root>/scripts/resolve-package-versions.cs" -- --target-framework {TARGET_FRAMEWORK}'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '`testenvironments.json` is required output for the scaffold.'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'MinVer may report a bootstrap pre-release such as `0.0.0-alpha.0`'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Where `{AppType}` maps to the emitted project suffix:'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '`web-api` (`Web API`)'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '`web-mvc` (`MVC`)'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle '`webapp` (`Web App / Razor`)'
    Assert-Contains -Name 'dotnet-new-app-slnx/references/app.md' -Content $guide -Needle 'Verify framework assets, ASP.NET Core runtime requirements, dependency ranges, restore, and build for the selected TFM'
}

Add-ValidationResult -Results $results -Name 'App skill ships deterministic package version resolver and drift-checked scaffold tools' -Action {
    $script = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/scripts/resolve-package-versions.cs' -GitRef $Ref
    Assert-Contains -Name 'resolve-package-versions.cs' -Content $script -Needle 'https://api.nuget.org/v3/index.json'
    Assert-Contains -Name 'resolve-package-versions.cs' -Content $script -Needle 'RegistrationsBaseUrl/3.6.0'
    Assert-Contains -Name 'resolve-package-versions.cs' -Content $script -Needle 'targetframework'
    Assert-Contains -Name 'resolve-package-versions.cs' -Content $script -Needle 'Directory.Packages.props'
    Assert-Contains -Name 'resolve-package-versions.cs' -Content $script -Needle 'compatibility_status'
    $canonicalProgress = Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs' -GitRef $Ref
    foreach ($skill in @('dotnet-new-app-slnx', 'dotnet-new-lib-slnx')) {
        $bundledProgress = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/$skill/scripts/ProgressFile.cs" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonicalProgress $bundledProgress)) { throw "$skill/scripts/ProgressFile.cs drifted from tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs." }
    }
    $appRestore = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/scripts/restore-missing-shared-assets.cs' -GitRef $Ref
    $libRestore = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/scripts/restore-missing-shared-assets.cs' -GitRef $Ref
    if (-not (Test-NormalizedEqual $appRestore $libRestore)) { throw 'dotnet-new-lib-slnx/scripts/restore-missing-shared-assets.cs drifted from dotnet-new-app-slnx/scripts/restore-missing-shared-assets.cs.' }
}

Add-ValidationResult -Results $results -Name 'App web and worker scaffold files exist and README points to real project path' -Action {
    $worker = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs' -GitRef $Ref
    $web = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs' -GitRef $Ref
    $webApi = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs' -GitRef $Ref
    $mvcController = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Controllers/HomeController.cs' -GitRef $Ref
    $mvcView = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Home/Index.cshtml' -GitRef $Ref
    $webAppPage = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml' -GitRef $Ref
    $readme = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/README.md' -GitRef $Ref
    Assert-Contains -Name 'worker/Worker.cs' -Content $worker -Needle 'BackgroundService'
    Assert-Contains -Name 'worker/Worker.cs' -Content $worker -Needle 'logger.LogInformation("Worker running at: {Time}"'
    Assert-Contains -Name 'web/Program.minimal.cs' -Content $web -Needle 'Hello from {ROOT_NAMESPACE}.{AppType}.'
    Assert-Contains -Name 'web-api/Program.minimal.cs' -Content $webApi -Needle 'builder.Services.AddEndpointsApiExplorer();'
    Assert-Contains -Name 'web-mvc/HomeController.cs' -Content $mvcController -Needle 'IActionResult Index()'
    Assert-Contains -Name 'web-mvc/Views/Home/Index.cshtml' -Content $mvcView -Needle 'starter MVC page'
    Assert-Contains -Name 'webapp/Pages/Index.cshtml' -Content $webAppPage -Needle 'starter Razor page'
    Assert-Contains -Name 'app shared README' -Content $readme -Needle 'src/{ROOT_NAMESPACE}.{AppType}/{ROOT_NAMESPACE}.{AppType}.csproj'
    Assert-NotContains -Name 'app shared README' -Content $readme -Needle 'src/{ROOT_NAMESPACE}.{SOLUTION_NAME}.App'
}

Add-ValidationResult -Results $results -Name 'App templates import required bootstrapper and hosting namespaces explicitly' -Action {
    $consoleMinimal = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/console/Program.minimal.cs' -GitRef $Ref
    $consoleStartupProgram = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/console/Program.startup.cs' -GitRef $Ref
    $consoleStartup = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/console/Startup.cs' -GitRef $Ref
    $workerMinimal = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/worker/Program.minimal.cs' -GitRef $Ref
    $workerClass = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs' -GitRef $Ref
    $webMinimal = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs' -GitRef $Ref
    $webStartupProgram = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web/Program.startup.cs' -GitRef $Ref
    $webStartup = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web/Startup.cs' -GitRef $Ref
    Assert-Contains -Name 'console/Program.minimal.cs' -Content $consoleMinimal -Needle 'using Codebelt.Bootstrapper.Console;'
    Assert-Contains -Name 'console/Program.minimal.cs' -Content $consoleMinimal -Needle 'using Microsoft.Extensions.Hosting;'
    Assert-Contains -Name 'console/Program.startup.cs' -Content $consoleStartupProgram -Needle 'using Codebelt.Bootstrapper.Console;'
    Assert-Contains -Name 'console/Startup.cs' -Content $consoleStartup -Needle 'using Codebelt.Bootstrapper.Console;'
    Assert-Contains -Name 'worker/Program.minimal.cs' -Content $workerMinimal -Needle 'using Codebelt.Bootstrapper.Worker;'
    Assert-Contains -Name 'worker/Program.minimal.cs' -Content $workerMinimal -Needle 'using Microsoft.Extensions.DependencyInjection;'
    Assert-Contains -Name 'worker/Worker.cs' -Content $workerClass -Needle 'using Microsoft.Extensions.Hosting;'
    Assert-Contains -Name 'worker/Worker.cs' -Content $workerClass -Needle 'using Microsoft.Extensions.Logging;'
    Assert-Contains -Name 'web/Program.minimal.cs' -Content $webMinimal -Needle 'using Codebelt.Bootstrapper.Web;'
    Assert-Contains -Name 'web/Program.startup.cs' -Content $webStartupProgram -Needle 'using Codebelt.Bootstrapper.Web;'
    Assert-Contains -Name 'web/Startup.cs' -Content $webStartup -Needle 'using Codebelt.Bootstrapper.Web;'
}

Add-ValidationResult -Results $results -Name 'App shared assets keep MinVer versioning without package release notes' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/SKILL.md' -GitRef $Ref
    $buildProps = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/Directory.Build.props' -GitRef $Ref
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/AGENTS.md' -GitRef $Ref
    $targets = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/Directory.Build.targets' -GitRef $Ref
    Assert-Contains -Name 'dotnet-new-app-slnx/SKILL.md' -Content $skill -Needle 'MinVer'
    Assert-Contains -Name 'app Directory.Build.props' -Content $buildProps -Needle '<PackageReference Include="MinVer" PrivateAssets="all" />'
    Assert-Contains -Name 'app shared AGENTS.md' -Content $agents -Needle 'MinVer for semantic versioning from Git tags'
    Assert-Contains -Name 'app shared Directory.Build.targets' -Content $targets -Needle 'AfterTargets="MinVer"'
    Assert-Contains -Name 'app shared Directory.Build.targets' -Content $targets -Needle '$(MinVerMajor).$(MinVerMinor).$(MinVerPatch)'
    Assert-NotContains -Name 'app shared Directory.Build.targets' -Content $targets -Needle 'PackageReleaseNotes'
}

Add-ValidationResult -Results $results -Name 'Web variant package references stay scoped to the correct variant' -Action {
    $web = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web.csproj' -GitRef $Ref
    $webApi = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web-api.csproj' -GitRef $Ref
    $mvc = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj' -GitRef $Ref
    $webApp = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/webapp.csproj' -GitRef $Ref
    Assert-NotContains -Name 'web.csproj' -Content $web -Needle 'Microsoft.AspNetCore.OpenApi'
    Assert-NotContains -Name 'web.csproj' -Content $web -Needle 'Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation'
    Assert-Contains -Name 'web-api.csproj' -Content $webApi -Needle 'Microsoft.AspNetCore.OpenApi'
    Assert-NotContains -Name 'web-api.csproj' -Content $webApi -Needle 'Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation'
    Assert-Contains -Name 'web-mvc.csproj' -Content $mvc -Needle 'Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation'
    Assert-Contains -Name 'webapp.csproj' -Content $webApp -Needle 'Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation'
}

Add-ValidationResult -Results $results -Name 'App dependabot and test environment templates are root-aware and dynamic' -Action {
    $dependabot = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/.github/dependabot.yml' -GitRef $Ref
    $testEnvironments = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/testenvironments.json' -GitRef $Ref
    Assert-Contains -Name 'app dependabot' -Content $dependabot -Needle 'directory: "/"'
    Assert-NotContains -Name 'app dependabot' -Content $dependabot -Needle 'directory: "/src"'
    Assert-NotContains -Name 'app dependabot' -Content $dependabot -Needle 'directory: "/test"'
    Assert-Contains -Name 'app testenvironments' -Content $testEnvironments -Needle '{UBUNTU_TESTRUNNER_TAG}'
    Assert-NotContains -Name 'app testenvironments' -Content $testEnvironments -Needle 'net8.0.418-9.0.311-10.0.103'
}

Add-ValidationResult -Results $results -Name 'Scaffolds use root AGENTS.md as the sole agent-instruction contract' -Action {
    foreach ($variant in @('app', 'lib')) {
        $skillRoot = "skills/dotnet-new-$variant-slnx"
        $manifest = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared.manifest.json" -GitRef $Ref | ConvertFrom-Json
        $sharedFiles = @(Get-RepoFileList -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared" -GitRef $Ref | ForEach-Object { $_ -replace '\\', '/' })
        if (@($manifest.files | Where-Object { $_ -ceq 'AGENTS.md' }).Count -ne 1) {
            throw "$skillRoot must inventory exactly one root AGENTS.md."
        }
        $inventoryDrift = @(Compare-Object -ReferenceObject @($manifest.files) -DifferenceObject $sharedFiles -CaseSensitive)
        if ($inventoryDrift.Count -gt 0) {
            throw "$skillRoot shared manifest and assets disagree: $($inventoryDrift | Out-String)"
        }
        foreach ($path in @($manifest.files) + $sharedFiles) {
            if ($path -match '(?i)copilot-instructions\.md$') {
                throw "$skillRoot must not emit a Copilot-specific instruction file: $path"
            }
        }
        $agents = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared/AGENTS.md" -GitRef $Ref
        $renderedAgents = Apply-Replacements -Content $agents -Map @{
            '{SOLUTION_NAME}' = 'GovernanceFixture'
            '{PROJECT_NAME}' = 'GovernanceFixture.Library'
            '{ROOT_NAMESPACE}' = 'GovernanceFixture'
            '{TARGET_FRAMEWORK}' = 'net10.0'
            '{TARGET_FRAMEWORKS}' = 'net10.0'
        }
        # Generic XML cref syntax in the full documentation example is not a scaffold placeholder.
        Assert-NoUnexpectedPlaceholders -Name "$skillRoot rendered AGENTS.md" -Content $renderedAgents -Allowed @('{TOptions}')
        Assert-Match -Name "$skillRoot AGENTS.md" -Content $agents -Pattern '^# Agent Instructions'
        if ($agents -match '(?im)^(?:---\s*$|applyTo\s*:|description\s*:)' -or $agents -match '(?i)Copilot') {
            throw "$skillRoot AGENTS.md must be ordinary, vendor-neutral Markdown without instruction frontmatter."
        }
        $headings = @([regex]::Matches($agents, '(?m)^#{1,6} .+$') | ForEach-Object { $_.Value.Trim() })
        if (@($headings | Group-Object | Where-Object Count -gt 1).Count -gt 0) {
            throw "$skillRoot AGENTS.md contains duplicate sections."
        }
        # Check small semantic anchors and prohibitions, rather than duplicating entire prose sections.
        foreach ($needle in @(
            'xunit.v3', 'Codebelt.Extensions.Xunit.App base classes', 'Codebelt.Extensions.Xunit',
            'ITestOutputHelper', 'base(output)', 'TestOutput.WriteLine', '[Fact]', '[Theory]', '[InlineData]',
            'ShouldReturnTrue_WhenConditionIsMet', 'Assert.Equal', 'System Under Test (SUT)', 'RootNamespace',
            'dummies, fakes, stubs and spies', 'Moq', 'virtual or abstract', 'JsonMarshaller',
            'public APIs', 'observable behavior', 'BenchmarkDotNet', '*.Benchmarks', '*Benchmark*.cs',
            'tuning/', '[MemoryDiagnoser]', 'BenchmarkLogicalGroupRule.ByCategory', '[Params]',
            '[GlobalSetup]', '[IterationSetup]', 'Baseline = true', 'Description', 'allocations',
            'All public APIs must have XML documentation comments', 'public and protected classes', '<summary>', '<param>', '<returns>', '<typeparam>', '<value>',
            '<remarks>', '<list type="table">', '<seealso cref=', '<see cref=', '<paramref name=', '<exception cref='
        )) {
            Assert-Contains -Name "$skillRoot AGENTS.md" -Content $agents -Needle $needle
        }
        foreach ($pattern in @(
            'Always inherit from the `Test` base class',
            'Do NOT add `using Xunit\.Abstractions`',
            'namespace of a test file MUST match the namespace of the System Under Test',
            '\*\*Do not\*\* use `InternalsVisibleTo`',
            'Do not use `ExcludeFromCodeCoverage` attribute on any code',
            'Never mock IMarshaller; always use a new instance of JsonMarshaller'
        )) {
            Assert-Match -Name "$skillRoot AGENTS.md" -Content $agents -Pattern $pattern
        }
        # Complete retained examples are governance, not optional illustrations. Fingerprints avoid
        # a second copy of the examples and ignore indentation/blank lines, retaining code and strings.
        # Update these only when an intentional, reviewed example change updates the contract.
        $exampleFingerprints = [ordered]@{
            'Test base class' = '012d43cf12061e11b6fb48e9d5ea626c74cae88ef6135004a2a385987b03a521'
            'SUT namespace' = 'a24a677782f828334f2db99675b00d38e3dc90889708c569321a6940f507eb73'
            'Test namespace' = '29b6b2b7df834abcb11e041c22d782ee28c73b822a1e1249d57db3f98eda230b'
            'Prohibited namespace suffixes' = 'cabca654e9537279a41a44ed2ddac898df452c23b7275058ba0472629030bf80'
            'Test RootNamespace' = '738f4c243659999de5eae5097c2bdbc59a517bfc52bbe1b3fc89742857cef2b1'
            'Representative xUnit test' = '952f35063bbca4591295470d69295f6f7ca91acc37334a1b88e1abfe0fe5e3a9'
            'Benchmark namespace' = '03c3ab7c997a7161be2a6197c200006b8b53107bcc6aa857e2ed37a6c0b6893d'
            'Representative BenchmarkDotNet benchmark' = 'c97ab4eeb269f5fc9763e8f6c29fa53b8db491e00b6dec5adfaa5dc88cb6423e'
            'Representative XML documentation' = '74048eafb0581dccfb6505e87bb5aa738d749c3f45bad45627718845c637b434'
        }
        $actualFingerprints = @(
            foreach ($block in [regex]::Matches($agents, '(?ms)^```[^\r\n]*\r?\n(?<code>.*?)^```\s*$')) {
                $code = (($block.Groups['code'].Value -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 }) -join "`n")
                [System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($utf8NoBom.GetBytes($code))).ToLowerInvariant()
            }
        )
        foreach ($example in $exampleFingerprints.Keys) {
            if ($actualFingerprints -notcontains $exampleFingerprints[$example]) {
                throw "$skillRoot AGENTS.md lost or altered the complete '$example' example."
            }
        }
        $detailContracts = [ordered]@{
            '### File and Namespace Organization' = @('YourProject.Foo.Tests assembly', 'YourProject.Foo.FunctionalTests assembly', 'BooTest', 'automatically', 'type discovery and XML doc links', 'SUT <-> test pairs')
            '#### Preferred Pattern' = @('Public Facade Testing', 'Public API Proxy Testing', '**Description:**')
            '#### Example Mapping' = @('**Internal helper:**', '**Public API:**', '**Test strategy:**', 'DelimitedString.Create()')
            '#### Benefits' = @('Avoids exposing internal types', 'real-world usage patterns', 'strong encapsulation', 'resilient to internal refactoring')
            '#### When to Apply' = @('fully exercised', 'sufficient coverage', 'solely as a helper')
            '## Code Coverage' = @('Test classes or test methods', 'Production code', 'Configuration code', 'Any other code path')
            '### Coverage Rationale' = @('false confidence', 'refactor the code', 'Every executable line')
            '### Coverage Alternatives' = @('**Untestable code paths**', '**External dependencies**', '**Configuration-only code**', '**Generated or third-party code**', 'dedicated vendor folders')
            '### Structure and Best Practices' = @('micro, mid and macro', 'network, disk, DB', 'do not include them in CI', 'custom counters')
            '### Additional XML Documentation Guidelines' = @('Gets or sets', 'Initializes a new instance of', 'Provides', 'Represents', 'options/settings classes', 'table format')
        }
        foreach ($heading in $detailContracts.Keys) {
            $section = [regex]::Match($agents, '(?ms)^' + [regex]::Escape($heading) + '\r?\n(?<body>.*?)(?=^#{1,4} |\z)')
            if (-not $section.Success) { throw "$skillRoot AGENTS.md is missing '$heading'." }
            foreach ($detail in $detailContracts[$heading]) {
                Assert-Contains -Name "$skillRoot AGENTS.md $heading" -Content $section.Groups['body'].Value -Needle $detail
            }
        }
        if ($variant -eq 'app') {
            Assert-Contains -Name "$skillRoot AGENTS.md" -Content $agents -Needle 'FunctionalTests'
            Assert-Contains -Name "$skillRoot AGENTS.md" -Content $agents -Needle 'Benchmarking is optional'
        } else {
            foreach ($needle in @('tooling/', 'reports/', '.docfx/api/namespaces/')) {
                Assert-Contains -Name "$skillRoot AGENTS.md" -Content $agents -Needle $needle
            }
        }
        $skill = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/SKILL.md" -GitRef $Ref
        Assert-Contains -Name "$skillRoot SKILL.md" -Content $skill -Needle 'single generated agent-instruction source'
        $referenceName = if ($variant -eq 'app') { 'app' } else { 'library' }
        $guide = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/references/$referenceName.md" -GitRef $Ref
        Assert-Contains -Name "$skillRoot reference" -Content $guide -Needle 'single generated agent-instruction source'
        if ($variant -eq 'app') {
            foreach ($file in $manifest.files) {
                Assert-Contains -Name "$skillRoot shared inventory reference" -Content $guide -Needle $file
            }
        }
        $bot = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/assets/shared/.bot/README.md" -GitRef $Ref
        Assert-Contains -Name "$skillRoot .bot README" -Content $bot -Needle 'The `.bot/README.md` file itself is intentionally tracked in source control.'
        Assert-Contains -Name "$skillRoot .bot README" -Content $bot -Needle 'All other `.bot/` working material remains local-only and excluded from source control.'
        Assert-Contains -Name "$skillRoot .bot README" -Content $bot -Needle 'Move only finalized, non-confidential guidance into `AGENTS.md`.'
        foreach ($path in (Get-RepoFileList -RepoRoot $repoRoot -RelativePath $skillRoot -GitRef $Ref)) {
            if ([System.IO.Path]::GetExtension($path) -notin @('.md', '.json', '.ps1')) { continue }
            $content = Get-FileText -RepoRoot $repoRoot -RelativePath "$skillRoot/$path" -GitRef $Ref
            if ($content -match '(?i)copilot-instructions\.md|Copilot instructions|^\s*applyTo\s*:') {
                throw "$skillRoot/$path still contains vendor-specific scaffold instruction semantics."
            }
        }
    }
}

Add-ValidationResult -Results $results -Name 'Shared .bot assets are tracked and not ignored away' -Action {
    $appIgnore = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/.gitignore' -GitRef $Ref
    $appBot = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared/.bot/README.md' -GitRef $Ref
    $libIgnore = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/shared/.gitignore' -GitRef $Ref
    $libBot = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/shared/.bot/README.md' -GitRef $Ref
    Assert-Contains -Name 'app shared .gitignore' -Content $appIgnore -Needle '!.bot/README.md'
    Assert-Contains -Name 'lib shared .gitignore' -Content $libIgnore -Needle '!.bot/README.md'
    Assert-Contains -Name 'app .bot README' -Content $appBot -Needle '# .bot Workspace'
    Assert-Contains -Name 'lib .bot README' -Content $libBot -Needle '# .bot Workspace'
    Assert-Contains -Name 'app shared copy guidance' -Content (Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/references/app.md' -GitRef $Ref) -Needle 'manually restore the missing files directly from the repository source tree'
    Assert-Contains -Name 'lib shared copy guidance' -Content (Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/references/library.md' -GitRef $Ref) -Needle 'manually restore the missing files directly from the repository source tree'
}

Add-ValidationResult -Results $results -Name 'Library skill documents PROJECT_NAME and DOCFX target framework' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/SKILL.md' -GitRef $Ref
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'current working directory'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle '{PROJECT_NAME}'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle '{DOCFX_TARGET_FRAMEWORK}'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'dotnet run --file "<skill-root>/scripts/restore-missing-shared-assets.cs"'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'In PowerShell, prefer .NET file APIs'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'If the host does not render native form controls, follow the deterministic plain-text fallback defined in `FORMS.md` instead of improvising your own questioning style.'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'Consistency matters more than creativity during parameter collection.'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'treat a blank response as accepting that shown value'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'surface every other generally supported non-preview LTS and STS channel'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'Additional single-target choices: every other supported LTS or STS channel'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'Highest selected generally supported non-preview TFM used for DocFX metadata generation'
    Assert-Contains -Name 'dotnet-new-lib-slnx/SKILL.md' -Content $skill -Needle 'Highest selected generally supported non-preview executable TFM from `target_frameworks`'
}

Add-ValidationResult -Results $results -Name 'Library forms offer active LTS, active STS, and expanded target framework quick-picks' -Action {
    $forms = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/FORMS.md' -GitRef $Ref
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle '### target_frameworks'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'If native structured input widgets are unavailable, fall back to the deterministic plain-text interaction format described in the presentation rules below.'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'If the user leaves this field blank after seeing that default, accept `{solution_name}` and continue instead of asking again.'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'every other generally supported non-preview .NET LTS and STS channel'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle "Prefer the host's native structured input controls for every field when they are available."
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'Start with `Field: <field-name>`'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'compute quick-pick suggestions'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'Include one additional single-target quick-pick for every other supported LTS or STS channel'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'If a field with a `default` or `computed_default` is shown to the user and they leave it blank, treat that as accepting the presented recommended value.'
    Assert-Contains -Name 'dotnet-new-lib-slnx/FORMS.md' -Content $forms -Needle 'Expanded scope: all generally supported `.NET` channels'
}

Add-ValidationResult -Results $results -Name 'Library reference guide uses current-folder scaffolding contract' -Action {
    $guide = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/references/library.md' -GitRef $Ref
    Assert-NotContains -Name 'dotnet-new-lib-slnx/references/library.md' -Content $guide -Needle '{REPO_SLUG}/'
    Assert-Contains -Name 'dotnet-new-lib-slnx/references/library.md' -Content $guide -Needle 'current working directory'
    Assert-Contains -Name 'dotnet-new-lib-slnx/references/library.md' -Content $guide -Needle 'do not create an extra solution-named wrapper folder'
    Assert-Contains -Name 'dotnet-new-lib-slnx/references/library.md' -Content $guide -Needle 'src/{PROJECT_NAME}/{PROJECT_NAME}.csproj'
    Assert-Contains -Name 'dotnet-new-lib-slnx/references/library.md' -Content $guide -Needle 'Recommended PowerShell approach for rewritten templates:'
    Assert-Contains -Name 'dotnet-new-lib-slnx/references/library.md' -Content $guide -Needle 'offer every other generally supported non-preview .NET LTS and STS channel'
    Assert-Contains -Name 'dotnet-new-lib-slnx/references/library.md' -Content $guide -Needle 'highest selected generally supported non-preview executable TFM'
}

Add-ValidationResult -Results $results -Name 'Library templates use PROJECT_NAME and COMPANY_OR_PERSON correctly' -Action {
    $testProject = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/library/test.csproj' -GitRef $Ref
    $benchmarkProject = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/library/benchmark.csproj' -GitRef $Ref
    $nugetReadme = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/library/nuget-readme.md' -GitRef $Ref
    $sharedReadme = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/shared/README.md' -GitRef $Ref
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/shared/AGENTS.md' -GitRef $Ref
    $docfx = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/library/.docfx/docfx.json' -GitRef $Ref
    $toc = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/library/.docfx/toc.yml' -GitRef $Ref
    Assert-Contains -Name 'library test.csproj' -Content $testProject -Needle '..\..\src\{PROJECT_NAME}\{PROJECT_NAME}.csproj'
    Assert-Contains -Name 'library benchmark.csproj' -Content $benchmarkProject -Needle '..\..\src\{PROJECT_NAME}\{PROJECT_NAME}.csproj'
    Assert-Contains -Name 'library nuget-readme.md' -Content $nugetReadme -Needle 'dotnet add package {PROJECT_NAME}'
    Assert-Contains -Name 'library shared README' -Content $sharedReadme -Needle 'dotnet add package {PROJECT_NAME}'
    Assert-Contains -Name 'library shared AGENTS.md' -Content $agents -Needle '{PROJECT_NAME}.Tests'
    Assert-Contains -Name 'library docfx.json' -Content $docfx -Needle '{PROJECT_NAME}/**.csproj'
    Assert-Contains -Name 'library docfx.json' -Content $docfx -Needle '{DOCFX_TARGET_FRAMEWORK}'
    Assert-Contains -Name 'library docfx.json' -Content $docfx -Needle '{COMPANY_OR_PERSON}'
    Assert-NotContains -Name 'library docfx.json' -Content $docfx -Needle '{COMPANY}'
    Assert-Contains -Name 'library toc.yml' -Content $toc -Needle 'api/{PROJECT_NAME}.html'
}

Add-ValidationResult -Results $results -Name 'BenchmarkDotNet runner wildcard is preserved and benchmark program is file-scoped' -Action {
    $runnerProject = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/library/benchmark-runner.csproj' -GitRef $Ref
    $program = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-lib-slnx/assets/library/benchmark-program.cs' -GitRef $Ref
    Assert-Contains -Name 'benchmark-runner.csproj' -Content $runnerProject -Needle '..\..\tuning\**\*.csproj'
    Assert-Match -Name 'benchmark-program.cs' -Content $program -Pattern 'namespace\s+\{BENCHMARK_RUNNER_NAMESPACE\};'
}

Add-ValidationResult -Results $results -Name 'Repository automation cannot launch AI or LLM evaluation sessions' -Action {
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'AGENTS.md' -GitRef $Ref
    $readme = Get-FileText -RepoRoot $repoRoot -RelativePath 'README.md' -GitRef $Ref

    $forbiddenPaths = @(
        'scripts/run-skill-benchmark.ps1',
        'scripts/test-run-skill-benchmark.ps1',
        'scripts/skill-benchmark/log-dotnet.ps1',
        'scripts/skill-benchmark/mock-executor.ps1',
        'scripts/skill-benchmark/mock-grader.ps1'
    )
    $presentForbiddenPaths = if ([string]::IsNullOrWhiteSpace($Ref)) {
        @($forbiddenPaths | Where-Object { Test-Path -LiteralPath (Join-Path $repoRoot $_) })
    } else {
        $trackedPaths = @(Get-TrackedRepoPaths -RepoRoot $repoRoot -GitRef $Ref)
        @($forbiddenPaths | Where-Object { $trackedPaths -contains $_ })
    }
    if (@($presentForbiddenPaths).Count -gt 0) {
        throw "Dangerous skill benchmark automation must remain deleted: $(@($presentForbiddenPaths) -join ', ')"
    }

    $automationPaths = if ([string]::IsNullOrWhiteSpace($Ref)) {
        @(
            Get-ChildItem -LiteralPath (Join-Path $repoRoot 'scripts') -Recurse -File -Force
            Get-ChildItem -LiteralPath (Join-Path $repoRoot '.github') -Recurse -File -Force
        ) | ForEach-Object { Convert-ToRelativePath -BasePath $repoRoot -FullPath $_.FullName }
    } else {
        @(Get-TrackedRepoPaths -RepoRoot $repoRoot -GitRef $Ref)
    }
    $automationExtensions = @('.cs', '.ps1', '.psm1', '.py', '.sh', '.yml', '.yaml')
    $automationPaths = @($automationPaths | Where-Object {
        $normalized = $_ -replace '\\', '/'
        ($normalized.StartsWith('scripts/') -or $normalized.StartsWith('.github/')) -and
        -not $normalized.StartsWith('scripts/eval-runners/') -and
        $normalized -ne 'scripts/validate-skill-templates.ps1' -and
        $automationExtensions -contains [System.IO.Path]::GetExtension($normalized).ToLowerInvariant()
    } | Sort-Object -Unique)

    $launchPatterns = @(
        '(?im)\bGet-Command\s+(?:copilot|claude|codex|gemini)\b',
        '(?im)(?:^|[;&|]\s*|&\s*|Start-Process\s+)(?:copilot|claude|codex|gemini)(?:\.exe|\.cmd|\.ps1)?\b',
        '(?im)\b(?:copilot|claude|gemini)(?:\.exe|\.cmd|\.ps1)?\b[^\r\n]{0,120}\s-p\b',
        '(?im)\bcodex(?:\.exe|\.cmd|\.ps1)?\s+exec\b'
    )
    $scannerCases = @(
        [pscustomobject]@{ Name = 'Copilot prompt mode'; Content = 'copilot -p "grade this"'; Expected = $true },
        [pscustomobject]@{ Name = 'Claude prompt mode'; Content = '& claude -p "run eval"'; Expected = $true },
        [pscustomobject]@{ Name = 'Codex execution'; Content = 'codex exec "run eval"'; Expected = $true },
        [pscustomobject]@{ Name = 'Gemini process'; Content = 'Start-Process gemini -ArgumentList "-p", "grade"'; Expected = $true },
        [pscustomobject]@{ Name = 'Documentation prose'; Content = 'Supports Copilot, Claude, Codex, and Gemini skill formats.'; Expected = $false }
    )
    foreach ($case in $scannerCases) {
        $matched = @($launchPatterns | Where-Object { $case.Content -match $_ }).Count -gt 0
        if ($matched -ne $case.Expected) {
            throw "AI/LLM automation scanner failed '$($case.Name)'."
        }
    }
    $launchFindings = foreach ($path in $automationPaths) {
        $content = Get-FileText -RepoRoot $repoRoot -RelativePath $path -GitRef $Ref
        foreach ($pattern in $launchPatterns) {
            if ($content -match $pattern) {
                $path
                break
            }
        }
    }
    if (@($launchFindings).Count -gt 0) {
        throw "Repository automation must not launch AI/LLM CLIs: $(@($launchFindings | Sort-Object -Unique) -join ', ')"
    }

    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '## AI/LLM Evaluation Automation Prohibition'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'this repository does not provide an opt-in path around that rule.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Model-backed comparisons are not a repository completion gate.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'This rule is Priority 1.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'A human-selected external Eval Orchestrator may invoke an explicitly selected package-local Eval Runner'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'There is no repository opt-in switch.'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'Eval Runner'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'validate-skill-templates.ps1 -MetadataOnly'
}

# The runner regressions below are independent of each other, so they are executed once as a
# bounded parallel batch instead of one after another. Each result is still asserted by its own
# validation entry, in the same order, with the same messages and the same pass patterns.
$script:ParallelNestedScriptResults = @{}
$parallelNestedScripts = @(
    'scripts/eval-runners/tests/test-codex-paths.ps1'
    'scripts/test-validation-suites.ps1'
    'scripts/eval-runners/tests/test-token-reporting.ps1'
    'scripts/eval-runners/tests/test-orchestration.ps1'
    'scripts/eval-runners/tests/test-phase1-controller-lifecycle.ps1'
    'scripts/eval-runners/tests/test-phase1-aggregate-regressions.ps1'
    'scripts/eval-runners/tests/test-report-utf8.ps1'
    'scripts/eval-runners/tests/test-probe-environment.ps1'
    'scripts/eval-runners/tests/test-runner-observability.ps1'
    'scripts/eval-runners/tests/test-preflight-summary.ps1'
    'scripts/eval-runners/tests/test-progress-coalescing.ps1'
    'scripts/tests/test-validate-local.ps1'
    'scripts/eval-runners/tests/test-mixed-terminal-regression.ps1'
    'scripts/eval-runners/tests/test-opencode-timedout-regression.ps1'
    'scripts/eval-runners/tests/test-eval-readiness.ps1'
)
if (-not [string]::IsNullOrWhiteSpace($Ref) -and $Suite -in @('All', 'Runners')) {
    Write-Host '[SKIP] runner regression batch (history mode does not execute nested suites)'
} elseif ($Suite -in @('All', 'Runners')) {
    $script:ParallelNestedScriptResults = Invoke-ParallelNestedScripts -Scripts $parallelNestedScripts -RepoRoot $repoRoot
}

Add-ValidationResult -Results $results -Name 'Codex ambient path isolation is platform independent' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) { return }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-codex-paths.ps1' -RepoRoot $repoRoot
    $output = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) { throw "Codex path isolation failed: $($output -join [Environment]::NewLine)" }
}

Add-ValidationResult -Results $results -Name 'Claude Code runner conformance remains deterministic and model-free' -Group 'ClaudeRunner' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) { return }
    $output = & pwsh -NoProfile -NonInteractive -File (Join-Path $repoRoot 'scripts/eval-runners/tests/test-claude-runner.ps1') 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Claude Code runner conformance failed: $($output -join [Environment]::NewLine)" }
    if (@($output -join [Environment]::NewLine) -notmatch 'Claude Code runner conformance:\s+PASS') { throw 'Claude Code runner conformance did not report PASS.' }
}

Add-ValidationResult -Results $results -Name 'CI schedules every deterministic validation suite' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) { return }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/test-validation-suites.ps1' -RepoRoot $repoRoot
    $output = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) { throw "CI suite coverage failed: $($output -join [Environment]::NewLine)" }
}

Add-ValidationResult -Results $results -Name 'Eval Runner protocol conformance remains deterministic' -Group 'Conformance' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $conformancePath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-runner-conformance.ps1'
    if (-not (Test-Path -LiteralPath $conformancePath -PathType Leaf)) {
        throw 'The Eval Runner conformance suite is missing.'
    }
    $conformanceOutput = & pwsh -NoProfile -NonInteractive -File $conformancePath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Eval Runner conformance failed: $($conformanceOutput -join [Environment]::NewLine)"
    }
    if (@($conformanceOutput -join [Environment]::NewLine) -notmatch 'Eval Runner conformance:\s+PASS') {
        throw 'Eval Runner conformance did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Token normalization and benchmark reporting remain deterministic' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) { return }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-token-reporting.ps1' -RepoRoot $repoRoot
    $output = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) { throw "Token reporting regression failed: $($output -join [Environment]::NewLine)" }
}

Add-ValidationResult -Results $results -Name 'Runner-owned orchestration remains deterministic' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $orchestrationPath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-orchestration.ps1'
    if (-not (Test-Path -LiteralPath $orchestrationPath -PathType Leaf)) {
        throw 'The native-worker orchestration suite is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-orchestration.ps1' -RepoRoot $repoRoot
    $orchestrationOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Native-worker orchestration failed: $($orchestrationOutput -join [Environment]::NewLine)"
    }
    if (@($orchestrationOutput -join [Environment]::NewLine) -notmatch 'Native worker orchestration:\s+PASS') {
        throw 'Native-worker orchestration did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Foreground Phase 1 lifecycle remains deterministic' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $lifecyclePath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-phase1-controller-lifecycle.ps1'
    if (-not (Test-Path -LiteralPath $lifecyclePath -PathType Leaf)) {
        throw 'The foreground Phase 1 lifecycle suite is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-phase1-controller-lifecycle.ps1' -RepoRoot $repoRoot
    $lifecycleOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Foreground Phase 1 lifecycle regressions failed: $($lifecycleOutput -join [Environment]::NewLine)"
    }
    if (@($lifecycleOutput -join [Environment]::NewLine) -notmatch 'Runner-owned foreground Phase 1 lifecycle:\s+PASS') {
        throw 'Foreground Phase 1 lifecycle regressions did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Phase 1 aggregate fail-closed regressions remain deterministic' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $aggregatePath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-phase1-aggregate-regressions.ps1'
    if (-not (Test-Path -LiteralPath $aggregatePath -PathType Leaf)) {
        throw 'The Phase 1 aggregate regression suite is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-phase1-aggregate-regressions.ps1' -RepoRoot $repoRoot
    $aggregateOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Phase 1 aggregate regressions failed: $($aggregateOutput -join [Environment]::NewLine)"
    }
    if (@($aggregateOutput -join [Environment]::NewLine) -notmatch 'Phase 1 aggregate regressions:\s+PASS') {
        throw 'Phase 1 aggregate regressions did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Frozen evidence, grading isolation, and finalization remain deterministic' -Group 'Integrity' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $integrityPath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-integrity-finalization.ps1'
    if (-not (Test-Path -LiteralPath $integrityPath -PathType Leaf)) {
        throw 'The frozen-evidence and finalization regression suite is missing.'
    }
    $integrityOutput = & pwsh -NoProfile -NonInteractive -File $integrityPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Frozen-evidence/finalization regression failed: $($integrityOutput -join [Environment]::NewLine)"
    }
    if (@($integrityOutput -join [Environment]::NewLine) -notmatch 'Eval package integrity and finalization:\s+PASS') {
        throw 'Frozen-evidence/finalization regression did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Windows UTF-8 report generation succeeds without patching upstream skill-creator' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $reportUtf8Path = Join-Path $repoRoot 'scripts/eval-runners/tests/test-report-utf8.ps1'
    if (-not (Test-Path -LiteralPath $reportUtf8Path -PathType Leaf)) {
        throw 'The Windows UTF-8 report regression is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-report-utf8.ps1' -RepoRoot $repoRoot
    $reportUtf8Output = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Windows UTF-8 report regression failed: $($reportUtf8Output -join [Environment]::NewLine)"
    }
    if (@($reportUtf8Output -join [Environment]::NewLine) -notmatch 'Report UTF-8 regression:\s+(PASS|SKIP)') {
        throw 'Windows UTF-8 report regression did not report PASS or SKIP.'
    }
}

Add-ValidationResult -Results $results -Name 'Model-free harness probes resolve a writable temp separate from eval isolation' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $probeEnvironmentPath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-probe-environment.ps1'
    if (-not (Test-Path -LiteralPath $probeEnvironmentPath -PathType Leaf)) {
        throw 'The probe-environment regression is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-probe-environment.ps1' -RepoRoot $repoRoot
    $probeEnvironmentOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Probe-environment regression failed: $($probeEnvironmentOutput -join [Environment]::NewLine)"
    }
    if (@($probeEnvironmentOutput -join [Environment]::NewLine) -notmatch 'Probe environment regression:\s+PASS') {
        throw 'Probe-environment regression did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Runner live observability remains deterministic and model-free' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $observabilityPath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-runner-observability.ps1'
    if (-not (Test-Path -LiteralPath $observabilityPath -PathType Leaf)) {
        throw 'The runner observability regression is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-runner-observability.ps1' -RepoRoot $repoRoot
    $observabilityOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Runner observability regression failed: $($observabilityOutput -join [Environment]::NewLine)"
    }
    if (@($observabilityOutput -join [Environment]::NewLine) -notmatch 'Runner observability:\s+PASS') {
        throw 'Runner observability regression did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Preflight raw-output boundary is closed' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $preflightPath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-preflight-summary.ps1'
    if (-not (Test-Path -LiteralPath $preflightPath -PathType Leaf)) {
        throw 'The preflight raw-output boundary test suite is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-preflight-summary.ps1' -RepoRoot $repoRoot
    $preflightOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Preflight raw-output boundary tests failed: $($preflightOutput -join [Environment]::NewLine)"
    }
    if (@($preflightOutput -join [Environment]::NewLine) -notmatch 'Preflight raw-output boundary:\s+PASS') {
        throw 'Preflight raw-output boundary tests did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Progress coalescing renders selectively without changing telemetry' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $coalescingPath = Join-Path $repoRoot 'scripts/eval-runners/tests/test-progress-coalescing.ps1'
    if (-not (Test-Path -LiteralPath $coalescingPath -PathType Leaf)) {
        throw 'The progress coalescing test suite is missing.'
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/eval-runners/tests/test-progress-coalescing.ps1' -RepoRoot $repoRoot
    $coalescingOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Progress coalescing tests failed: $($coalescingOutput -join [Environment]::NewLine)"
    }
    if (@($coalescingOutput -join [Environment]::NewLine) -notmatch 'Progress coalescing:\s+PASS') {
        throw 'Progress coalescing tests did not report PASS.'
    }
}

Add-ValidationResult -Results $results -Name 'Local full-validation scheduling, failure propagation, cancellation, and coverage remain deterministic' -Group 'Runners' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $nestedResult = Get-ParallelNestedScriptResult -RelativePath 'scripts/tests/test-validate-local.ps1' -RepoRoot $repoRoot
    $schedulerOutput = $nestedResult.Output
    if ($nestedResult.ExitCode -ne 0) {
        throw "Local validation scheduler regressions failed: $($schedulerOutput -join [Environment]::NewLine)"
    }
    if (@($schedulerOutput -join [Environment]::NewLine) -notmatch 'Local validation scheduler:\s+PASS') {
        throw 'Local validation scheduler regressions did not report PASS.'
    }
}

# Runner regression suites from the nested batch; each must exit zero and print its terminal PASS marker.
foreach ($runnerRegression in @(
        @{ Path = 'scripts/eval-runners/tests/test-mixed-terminal-regression.ps1'; Name = 'Mixed terminal arm outcomes keep per-arm evidence validation'; Marker = 'MIXED-TERMINAL REGRESSION:\s+PASS' }
        @{ Path = 'scripts/eval-runners/tests/test-opencode-timedout-regression.ps1'; Name = 'OpenCode timed-out arms stay terminal and fail closed'; Marker = 'OPENCODE TIMED-OUT REGRESSION:\s+PASS' }
        @{ Path = 'scripts/eval-runners/tests/test-eval-readiness.ps1'; Name = 'Evaluation readiness checks stay deterministic without a native harness'; Marker = 'Evaluation readiness regression:\s+PASS' }
    )) {
    Add-ValidationResult -Results $results -Name $runnerRegression.Name -Group 'Runners' -Action {
        if (-not [string]::IsNullOrWhiteSpace($Ref)) {
            return
        }
        $nestedResult = Get-ParallelNestedScriptResult -RelativePath $runnerRegression.Path -RepoRoot $repoRoot
        $nestedOutput = $nestedResult.Output -join [Environment]::NewLine
        if ($nestedResult.ExitCode -ne 0) {
            throw "$($runnerRegression.Path) failed with exit code $($nestedResult.ExitCode): $nestedOutput"
        }
        if ($nestedOutput -notmatch $runnerRegression.Marker) {
            throw "$($runnerRegression.Path) did not report its terminal PASS marker."
        }
    }
}

# A -Changed check against the caller's working tree proves nothing in CI, where that tree is clean. This check
# builds its own committed repository, so it prepares the same evals with and without an uncommitted skill change on
# every machine. evals.json is reduced to the fixture-bearing evals there; preparing all ~120 DocFX evals takes minutes.
Add-ValidationResult -Results $results -Name 'Eval fixtures prepare identically for both arms from a controlled repository, including uncommitted skill changes' -Group 'Preparation' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $encoding = [System.Text.UTF8Encoding]::new($false)
    $skillName = 'dotnet-docfx-digest'
    $architectureEvals = @(115, 121)
    $fixtureSource = Join-Path $repoRoot "skills/$skillName/evals/files/example-architecture"
    $workRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-fixture-preparation-' + [Guid]::NewGuid().ToString('N'))
    $controlled = Join-Path $workRoot 'repo'
    $catalogPath = Join-Path $workRoot 'model-catalog.json'
    $prepare = Join-Path $controlled 'scripts/prepare-skill-evals.ps1'

    function Invoke-ControlledGit {
        param([string[]]$Arguments)
        $output = & git -C $controlled -c core.autocrlf=false -c core.safecrlf=false -c user.name=agentic-fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false @Arguments 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "git $($Arguments -join ' ') failed in the controlled repository: $($output -join [Environment]::NewLine)"
        }
        return $output
    }

    function Get-RelativeFiles {
        param([string]$Root)
        return @(Get-ChildItem -LiteralPath $Root -Recurse -File -Force |
            ForEach-Object { [System.IO.Path]::GetRelativePath($Root, $_.FullName) -replace '\\', '/' } |
            Sort-Object)
    }

    # Both arms must stage the same repository, and every listed fixture must arrive byte-for-byte at its path below the
    # scenario directory, which preparation strips.
    function Assert-ArchitectureArms {
        param([string]$IterationDirectory, [int[]]$EvalIds, [string]$Label)
        foreach ($evalId in $EvalIds) {
            $evalDirectory = @(Get-ChildItem -LiteralPath $IterationDirectory -Directory -Filter 'eval-*' | Where-Object {
                    $metadataPath = Join-Path $_.FullName 'eval-metadata.json'
                    (Test-Path -LiteralPath $metadataPath) -and [int]([System.IO.File]::ReadAllText($metadataPath, $encoding) | ConvertFrom-Json).eval_id -eq $evalId
                })
            if ($evalDirectory.Count -ne 1) {
                throw "${Label}: expected one prepared directory for eval $evalId, found $($evalDirectory.Count)."
            }
            $withRepo = Join-Path $evalDirectory[0].FullName 'with_skill/repo'
            $withoutRepo = Join-Path $evalDirectory[0].FullName 'without_skill/repo'
            $withFiles = Get-RelativeFiles -Root $withRepo
            $withoutFiles = Get-RelativeFiles -Root $withoutRepo
            if (($withFiles -join '|') -ne ($withoutFiles -join '|')) {
                throw "${Label}: eval $evalId arms stage different files. with_skill: $($withFiles -join ', '); without_skill: $($withoutFiles -join ', ')."
            }
            foreach ($file in $withFiles) {
                $withHash = (Get-FileHash -LiteralPath (Join-Path $withRepo $file) -Algorithm SHA256).Hash
                $withoutHash = (Get-FileHash -LiteralPath (Join-Path $withoutRepo $file) -Algorithm SHA256).Hash
                if ($withHash -ne $withoutHash) {
                    throw "${Label}: eval $evalId arms stage different bytes for $file."
                }
            }
            foreach ($expected in @('app/InventoryWorker/InventoryWorker.csproj', 'app/InventoryWorker/Program.cs', 'test/InventoryWorker.Tests/InventoryWorker.Tests.csproj', 'test/InventoryWorker.Tests/InventoryWorkerTest.cs', 'evidence.md')) {
                $staged = Join-Path $withRepo $expected
                if (-not (Test-Path -LiteralPath $staged -PathType Leaf)) {
                    throw "${Label}: eval $evalId did not stage $expected at the repository root."
                }
                if ((Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath (Join-Path $fixtureSource $expected) -Algorithm SHA256).Hash) {
                    throw "${Label}: eval $evalId staged $expected with content that differs from the maintained fixture."
                }
            }
        }
    }

    try {
        New-Item -ItemType Directory -Path (Join-Path $controlled 'skills') -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repoRoot 'scripts') -Destination (Join-Path $controlled 'scripts') -Recurse
        Copy-Item -LiteralPath (Join-Path $repoRoot "skills/$skillName") -Destination (Join-Path $controlled "skills/$skillName") -Recurse
        [System.IO.File]::WriteAllText($catalogPath, '{"models":[{"id":"gpt-6-luna","display_name":"GPT-6 Luna","availability":"paid","operation":"language"}]}', $encoding)

        $evalsPath = Join-Path $controlled "skills/$skillName/evals/evals.json"
        $evalsDocument = [System.IO.File]::ReadAllText($evalsPath, $encoding) | ConvertFrom-Json
        $evalsDocument.evals = @($evalsDocument.evals | Where-Object { $architectureEvals -contains [int]$_.id })
        if ($evalsDocument.evals.Count -ne $architectureEvals.Count) {
            throw "$skillName must keep the fixture-bearing architecture evals $($architectureEvals -join ' and ')."
        }
        [System.IO.File]::WriteAllText($evalsPath, ($evalsDocument | ConvertTo-Json -Depth 64), $encoding)

        [void](Invoke-ControlledGit -Arguments @('init', '--quiet'))
        [void](Invoke-ControlledGit -Arguments @('add', '-A'))
        [void](Invoke-ControlledGit -Arguments @('commit', '--quiet', '-m', 'fixture'))

        # An uncommitted skill change selects the skill through -Changed and stages the working-tree revision.
        $marker = '// agentic fixture-preparation regression: uncommitted change'
        $docfxPath = Join-Path $controlled "skills/$skillName/scripts/docfx.cs"
        [System.IO.File]::AppendAllText($docfxPath, "`n$marker`n", $encoding)
        $status = Invoke-ControlledGit -Arguments @('status', '--porcelain', '--', 'skills')
        if (($status -join ' ') -notmatch [regex]::Escape("skills/$skillName/scripts/docfx.cs")) {
            throw 'The controlled repository must report the uncommitted skill change.'
        }

        # -Skill preparation never consults git state, so the clean cases prepare the maintained skill in place and run
        # alongside the controlled -Changed case; each request writes only its own output root.
        $changedRoot = Join-Path $workRoot 'changed'
        $requests = @(foreach ($evalId in $architectureEvals) {
                [pscustomobject]@{ Name = "clean-$evalId"; ScriptPath = (Join-Path $repoRoot 'scripts/prepare-skill-evals.ps1'); Arguments = @('-Skill', $skillName, '-Eval', [string]$evalId, '-OutputRoot', (Join-Path $workRoot "clean-$evalId"), '-Runner', 'codex', '-ModelCatalogPath', $catalogPath) }
            }) + @([pscustomobject]@{ Name = 'changed'; Arguments = @('-Changed', '-Base', 'HEAD', '-OutputRoot', $changedRoot, '-Runner', 'codex', '-ModelCatalogPath', $catalogPath) })
        $batch = Invoke-PrepareEvalPackageBatch -ScriptPath $prepare -Requests $requests
        foreach ($evalId in $architectureEvals) {
            if ($batch["clean-$evalId"].ExitCode -ne 0) {
                throw "Preparing $skillName eval $evalId from the maintained skill failed: $($batch["clean-$evalId"].Output -join [Environment]::NewLine)"
            }
            Assert-ArchitectureArms -IterationDirectory (Join-Path $workRoot "clean-$evalId/iteration-1") -EvalIds @($evalId) -Label 'clean preparation'
        }

        if ($batch['changed'].ExitCode -ne 0) {
            throw "prepare-skill-evals.ps1 -Changed failed with an uncommitted $skillName change: $($batch['changed'].Output -join [Environment]::NewLine)"
        }
        $changedText = $batch['changed'].Output -join [Environment]::NewLine
        if ($changedText -notmatch 'Changed repo-managed skills in' -or $changedText -notmatch "(?m)^\s+$([regex]::Escape($skillName))\s*$") {
            throw "prepare-skill-evals.ps1 -Changed must report its scope and select $skillName. Output: $changedText"
        }
        $changedIteration = Join-Path $changedRoot 'iteration-1'
        Assert-ArchitectureArms -IterationDirectory $changedIteration -EvalIds $architectureEvals -Label 'uncommitted-change preparation'
        $stagedDocfx = @(Get-ChildItem -LiteralPath $changedIteration -Recurse -File -Filter 'docfx.cs' | Where-Object { $_.FullName -match '[\\/]with_skill[\\/]skill[\\/]' })
        if ($stagedDocfx.Count -eq 0 -or @($stagedDocfx | Where-Object { -not [System.IO.File]::ReadAllText($_.FullName, $encoding).Contains($marker) }).Count -gt 0) {
            throw 'The with_skill arm must stage the uncommitted candidate skill revision.'
        }
        if (@(Get-ChildItem -LiteralPath $changedIteration -Recurse -File -Filter 'docfx.cs' | Where-Object { $_.FullName -match '[\\/]without_skill[\\/]' }).Count -gt 0) {
            throw 'The without_skill arm must not receive the candidate skill.'
        }

        # A skill-relative fixture outside evals/files/ is still refused before a package is written.
        $evalsDocument.evals[0].files = @("scripts/docfx.cs") + @($evalsDocument.evals[0].files)
        [System.IO.File]::WriteAllText($evalsPath, ($evalsDocument | ConvertTo-Json -Depth 64), $encoding)
        $invalidRoot = Join-Path $workRoot 'invalid'
        $invalidOutput = & pwsh -NoProfile -NonInteractive -File $prepare -Skill $skillName -OutputRoot $invalidRoot -Runner 'codex' -ModelCatalogPath $catalogPath 2>&1
        if ($LASTEXITCODE -eq 0 -or ($invalidOutput -join ' ') -notmatch "Fixture 'scripts/docfx\.cs' must live under evals/files/") {
            throw "Preparation must reject a fixture outside evals/files/. Exit $LASTEXITCODE; output: $($invalidOutput -join [Environment]::NewLine)"
        }
        if (Test-Path -LiteralPath (Join-Path $invalidRoot 'iteration-1/manifest.json')) {
            throw 'Preparation must not write a package manifest after rejecting a fixture path.'
        }
    } finally {
        if (Test-Path -LiteralPath $workRoot) {
            Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Add-ValidationResult -Results $results -Name 'Skill evaluation prepares portable prompts instead of executing them' -Group 'Preparation' -Action {
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'AGENTS.md' -GitRef $Ref
    $readme = Get-FileText -RepoRoot $repoRoot -RelativePath 'README.md' -GitRef $Ref
    $contributing = Get-FileText -RepoRoot $repoRoot -RelativePath 'CONTRIBUTING.md' -GitRef $Ref
    $runnerReadme = Get-FileText -RepoRoot $repoRoot -RelativePath 'scripts/eval-runners/README.md' -GitRef $Ref
    $prepare = Get-FileText -RepoRoot $repoRoot -RelativePath 'scripts/prepare-skill-evals.ps1' -GitRef $Ref

    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '## Portable Eval Handoff'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'this repository prepares a portable evaluation package and stops'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'never execute the prompts you just prepared, and never quietly become the executor of your own package'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'never spawn subagents for the candidate or baseline runs'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'never call an LLM API or an authenticated AI CLI'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'the same model, the same version, and the same configuration'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'a baseline handed the answer key is not a baseline'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'repository automation remains deterministic and never invokes a model.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Resolve the execution configuration before running the package preparation script.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'scripts/Get-HarnessModels.ps1'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'OpenCode discovery mirrors every model exposed by all configured OpenCode providers'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'availability is presentation metadata only and never filters the selectable catalog'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'If OpenCode is selected and no model was explicitly supplied, present every discovered selector to the user, ask the user to choose one, and stop until that choice is made.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Do not choose the first, free, recommended, previous-iteration, previous-successful, or previous-failed model'
    $oldOpenCodePolicyPhrase = 'OpenCode discovery is ' + 'free-only'
    Assert-NotContains -Name 'AGENTS.md' -Content $agents -Needle $oldOpenCodePolicyPhrase
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -Skill <name> -Runner <runner-id> -Model <runner-native-model>'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -CollectResults <iteration-path>'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '### Handing the package over'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '### Executing a package you were handed'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'running it is the task'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'citing it to refuse is a misreading'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'This rule is about automation: scripts, jobs, hooks, gates, and agent fan-out that reach a model without a person asking.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'An agent that prepared a package in this session does not get to turn around and execute it.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Hand the user that one file by its absolute path'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Its current context may read `RUN-THIS.prompt.md`'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'but it must not execute an eval prompt itself.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Never reuse a worker or session between runs.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'The user asked for eval results, not a second workflow decision.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '### Asking for an eval'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '`eval <skill>`, `evaluate <skill>`'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Resolve the execution configuration before running the package preparation script.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '### Optional eval preparation'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Eval package preparation is optional.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Prepare a package only when the user explicitly asks for an evaluation'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'A request to create, modify, validate, or release a skill does not implicitly ask for eval preparation.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'package preparation is not a completion gate'
    Assert-NotContains -Name 'AGENTS.md' -Content $agents -Needle 'Adding or modifying any repo-managed skill triggers this workflow.'
    Assert-NotContains -Name 'AGENTS.md' -Content $agents -Needle '### Eval preparation is a completion gate'
    Assert-NotContains -Name 'README.md' -Content $readme -Needle 'a completion gate an agent cannot skip'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'Package preparation is optional and happens only when the user explicitly asks for an evaluation'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'Package preparation is optional and happens only after an explicit eval request'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -Changed'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'prepares the paired candidate and baseline inputs as a portable package and stops'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'pwsh -NoProfile -NonInteractive -File ./scripts/prepare-skill-evals.ps1 -Skill <skill-name> -Runner <runner-id> -Model <runner-native-model>'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'choose a Harness + Model when the user did not already do so'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'OpenCode mirrors every model exposed by all configured providers'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'ask the user to choose one, and wait'
    Assert-NotContains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'run-skill-benchmark.ps1'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'OpenCode discovery mirrors every model exposed by all configured providers'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'the user must choose from the discovered selectors before package preparation'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'OpenCode through `opencode models --verbose`'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'without filtering the selectable catalog'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'full operational permission inside each isolated behavioral harness configuration'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'Hard filesystem confinement is a separate optional outer capability'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'full harness operational permission inside each isolated eval boundary'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'sandboxPolicy.type=dangerFullAccess'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle '`claude/reference.json` is the single source of truth for the Codebelt Reference'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle '`codex` with `gpt-6-luna` and high reasoning'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Claude Code is the canonical reference harness'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '`Claude Code` -> `claude`'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'Normalize explicit harness wording immediately'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Normalize explicit user intent immediately'
    foreach ($document in @(
            [pscustomobject]@{ Name = 'AGENTS.md'; Content = $agents },
            [pscustomobject]@{ Name = 'README.md'; Content = $readme },
            [pscustomobject]@{ Name = 'CONTRIBUTING.md'; Content = $contributing },
            [pscustomobject]@{ Name = 'scripts/eval-runners/README.md'; Content = $runnerReadme })) {
        Assert-NotContains -Name $document.Name -Content $document.Content -Needle $oldOpenCodePolicyPhrase
        Assert-NotContains -Name $document.Name -Content $document.Content -Needle ('OpenCode is ' + 'free-only')
        Assert-NotContains -Name $document.Name -Content $document.Content -Needle ('opencode models ' + 'opencode --verbose')
    }
    Assert-Contains -Name 'scripts/prepare-skill-evals.ps1' -Content $prepare -Needle 'Eval packages inside this repository must live under .bot/.'
    Assert-Contains -Name 'scripts/prepare-skill-evals.ps1' -Content $prepare -Needle 'git does not ignore it'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '`.bot/<skill-name>-workspace/` — the default.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Anywhere else inside the repository is forbidden'
    Assert-Contains -Name 'scripts/prepare-skill-evals.ps1' -Content $prepare -Needle 'It did not run them, and nothing here will.'

    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }

    $scriptPath = Join-Path $repoRoot 'scripts/prepare-skill-evals.ps1'
    $modelDiscoveryPath = Join-Path $repoRoot 'scripts/Get-HarnessModels.ps1'
    $packageRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-eval-package-' + [Guid]::NewGuid().ToString('N'))
    $taskMarker = "`n# Task`n"
    function Assert-PreparedRunnerIdentity {
        param(
            [Parameter(Mandatory = $true)][string]$Name,
            [Parameter(Mandatory = $true)][string]$IterationDirectory,
            [Parameter(Mandatory = $true)][string]$ExpectedRunner,
            [Parameter(Mandatory = $true)][string]$ExpectedModel
        )

        $manifestPath = Join-Path $IterationDirectory 'manifest.json'
        $profilePath = Join-Path $IterationDirectory 'execution-profile.json'
        $promptPath = Join-Path $IterationDirectory 'RUN-THIS.prompt.md'
        $manifest = [System.IO.File]::ReadAllText($manifestPath, $utf8NoBom) | ConvertFrom-Json
        $profile = [System.IO.File]::ReadAllText($profilePath, $utf8NoBom) | ConvertFrom-Json
        if ([string]$profile.runner -ne $ExpectedRunner -or [string]$profile.model -ne $ExpectedModel) {
            throw "$Name execution-profile.json must preserve requested runner/model '$ExpectedRunner'/'$ExpectedModel'."
        }
        if ([string]$manifest.execution_selection.runner -ne $ExpectedRunner -or [string]$manifest.execution_selection.model -ne $ExpectedModel) {
            throw "$Name manifest.execution_selection must preserve requested runner/model '$ExpectedRunner'/'$ExpectedModel'."
        }

        $runnerTools = Join-Path $IterationDirectory ([string]$manifest.runner_tools)
        . (Join-Path $runnerTools 'runner-common.ps1')
        . (Join-Path $runnerTools 'manifest-paths.ps1')
        . (Join-Path $runnerTools 'orchestration.ps1')
        . (Join-Path $runnerTools 'package-integrity.ps1')
        $identity = Assert-PackageRunnerIdentity -IterationDirectory $IterationDirectory -Manifest $manifest -ExpectedRunner $ExpectedRunner
        if ([string]$identity.Runner -ne $ExpectedRunner -or [string]$identity.ManifestRunner -ne $ExpectedRunner -or [string]$identity.Resolution.runner -ne $ExpectedRunner -or [string]$identity.Descriptor.name -ne $ExpectedRunner) {
            throw "$Name package-local runner identity is inconsistent."
        }

        $plan = New-EvalOrchestrationPlan -IterationDirectory $IterationDirectory -Manifest $manifest -Profile $identity.Profile.Profile -Descriptor $identity.Descriptor
        if ([string]$plan.runner -ne $ExpectedRunner -or [string]$plan.model -ne $ExpectedModel) {
            throw "$Name Phase 1 orchestration plan must preserve the selected runner/model."
        }
        foreach ($arm in @($plan.arms)) {
            if ([string]$arm.worker.model -ne $ExpectedModel -or [string]$arm.worker.runner_execute_invocation -ne 'required') {
                throw "$Name Phase 1 dispatch envelope must carry the selected model and runner-owned execution requirement."
            }
        }

        $prompt = [System.IO.File]::ReadAllText($promptPath, $utf8NoBom)
        Assert-Contains -Name "$Name RUN-THIS.prompt.md" -Content $prompt -Needle "Selected runner: $ExpectedRunner"
        Assert-Contains -Name "$Name RUN-THIS.prompt.md" -Content $prompt -Needle "Selected model: $ExpectedModel"
    }

    function Assert-PackageIdentityValidationFails {
        param(
            [Parameter(Mandatory = $true)][string]$Name,
            [Parameter(Mandatory = $true)][string]$IterationDirectory,
            [Parameter(Mandatory = $true)][string]$ExpectedRunner,
            [Parameter(Mandatory = $true)][string]$ExpectedMessagePattern
        )

        $manifest = [System.IO.File]::ReadAllText((Join-Path $IterationDirectory 'manifest.json'), $utf8NoBom) | ConvertFrom-Json
        $runnerTools = Join-Path $IterationDirectory ([string]$manifest.runner_tools)
        . (Join-Path $runnerTools 'runner-common.ps1')
        . (Join-Path $runnerTools 'package-integrity.ps1')
        $failed = $false
        $message = ''
        try {
            [void](Assert-PackageRunnerIdentity -IterationDirectory $IterationDirectory -Manifest $manifest -ExpectedRunner $ExpectedRunner)
        } catch {
            $failed = $true
            $message = $_.Exception.Message
        }
        if (-not $failed -or $message -notmatch $ExpectedMessagePattern) {
            throw "$Name must fail package runner identity validation; observed '$message'."
        }
    }
    try {
        $catalogPath = Join-Path $packageRoot 'fake-model-catalog.json'
        New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null
        [System.IO.File]::WriteAllText($catalogPath, (@'
{
  "models": [
    { "id": "gpt-6-luna", "display_name": "GPT-6 Luna", "availability": "paid", "operation": "language" },
    { "id": "provider-free/free-model", "display_name": "Free Provider Model", "availability": "free", "operation": "language" },
    { "id": "provider-paid/Paid.Model", "display_name": "Paid Provider Model", "availability": "paid", "operation": "language" },
    { "id": "provider-unknown/Unknown_Model", "display_name": "Unknown Provider Model", "availability": "unknown", "operation": "language" },
    { "id": "deepseek/deepseek-v4-flash", "display_name": "DeepSeek V4 Flash", "availability": "free", "operation": "language" },
    { "id": "opencode/muse-spark-1.2-contributor-free", "display_name": "Muse Spark 1.2", "cost": { "input": 0, "output": 0, "cache": { "read": 0, "write": 0 } }, "operation": "language" }
  ]
}
'@), $utf8NoBom)

        $expectedSelectors = @(
            'gpt-6-luna',
            'provider-free/free-model',
            'provider-paid/Paid.Model',
            'provider-unknown/Unknown_Model',
            'deepseek/deepseek-v4-flash',
            'opencode/muse-spark-1.2-contributor-free'
        )

        $missingRunnerDiscovery = (& pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath 2>&1)
        if ($LASTEXITCODE -eq 0 -or ($missingRunnerDiscovery -join ' ') -notmatch 'Runner is required\. Supported runner IDs: claude, codex, opencode' -or ($missingRunnerDiscovery -join ' ') -match 'Cannot process command because of one or more missing mandatory parameters') {
            throw 'Get-HarnessModels.ps1 without -Runner must fail immediately with the supported runner IDs and no PowerShell mandatory-parameter prompt.'
        }

        $retiredRunnerDiscovery = (& pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'github-copilot' -CatalogPath $catalogPath 2>&1)
        if ($LASTEXITCODE -eq 0 -or ($retiredRunnerDiscovery -join ' ') -notmatch "Unsupported runner 'github-copilot'\. Supported runner IDs: claude, codex, opencode") {
            throw 'Model discovery must reject the removed Copilot runner without falling back to another harness.'
        }

        # Claude Code has no model-free listing command: discovery presents the reference catalog, accepts an explicit
        # well-formed full id verbatim, and rejects moving aliases instead of resolving them to another model.
        $claudeReferencePath = Join-Path $repoRoot 'scripts/eval-runners/claude/reference.json'
        $claudeReference = [System.IO.File]::ReadAllText($claudeReferencePath, $utf8NoBom) | ConvertFrom-Json
        $claudeCatalogOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'claude' -CatalogPath $claudeReferencePath 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Claude Code discovery failed: $($claudeCatalogOutput -join [Environment]::NewLine)" }
        $claudeCatalog = ($claudeCatalogOutput -join [Environment]::NewLine) | ConvertFrom-Json
        if ($claudeCatalog.runner -ne 'claude' -or $claudeCatalog.models.id -cnotcontains $claudeReference.model) {
            throw "Claude Code discovery must include the configured reference model '$($claudeReference.model)' in its catalog."
        }
        $claudeExplicitOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'claude' -CatalogPath $claudeReferencePath -RequireModel 'claude-sonnet-4-6' 2>&1
        if ($LASTEXITCODE -ne 0 -or @(([string]::Join([Environment]::NewLine, @($claudeExplicitOutput)) | ConvertFrom-Json).models | Where-Object { $_.id -eq 'claude-sonnet-4-6' }).Count -ne 1) { throw 'Claude Code discovery must preserve an explicit well-formed model id verbatim.' }
        $claudeAliasOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'claude' -CatalogPath $claudeReferencePath -RequireModel 'opus' 2>&1
        if ($LASTEXITCODE -eq 0 -or ($claudeAliasOutput -join ' ') -notmatch 'not a full Claude model id') { throw 'Claude Code discovery must reject a moving alias instead of substituting a model.' }

        $codexDiscovery = (& pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'codex' -CatalogPath $catalogPath 2>&1)
        if ($LASTEXITCODE -ne 0) { throw "Get-HarnessModels.ps1 failed for Codex fixture: $($codexDiscovery -join [Environment]::NewLine)" }
        $codexModels = ($codexDiscovery -join [Environment]::NewLine) | ConvertFrom-Json
        $codexIds = @($codexModels.models | ForEach-Object { [string]$_.id })
        if ([string]$codexModels.policy -ne 'all' -or $codexIds.Count -ne $expectedSelectors.Count -or @($expectedSelectors | Where-Object { $codexIds -notcontains $_ }).Count -gt 0) {
            throw 'Codex discovery must retain its all-model behavior and return every fixture selector.'
        }

        $discoveryOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'opencode' -CatalogPath $catalogPath 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Get-HarnessModels.ps1 failed for OpenCode: $($discoveryOutput -join [Environment]::NewLine)" }
        $discovery = ($discoveryOutput -join [Environment]::NewLine) | ConvertFrom-Json
        $ids = @($discovery.models | ForEach-Object { [string]$_.id })
        if ([string]$discovery.policy -ne 'all' -or $ids.Count -ne $expectedSelectors.Count -or @($expectedSelectors | Where-Object { $ids -notcontains $_ }).Count -gt 0) {
            throw 'OpenCode discovery must return every free, paid, and unknown-availability fixture selector.'
        }
        $providerNames = @($ids | Where-Object { [string]$_ -match '/' } | ForEach-Object { ([string]$_).Split('/')[0] } | Sort-Object -Unique)
        if ($providerNames.Count -ne 5 -or @('provider-free', 'provider-paid', 'provider-unknown', 'deepseek', 'opencode' | Where-Object { $providerNames -notcontains $_ }).Count -gt 0) {
            throw 'OpenCode discovery must return models from all configured providers.'
        }
        $paidModel = @($discovery.models | Where-Object { [string]$_.id -eq 'provider-paid/Paid.Model' })[0]
        $unknownModel = @($discovery.models | Where-Object { [string]$_.id -eq 'provider-unknown/Unknown_Model' })[0]
        if ($null -eq $paidModel -or [string]$paidModel.display_name -ne 'Paid Provider Model' -or [string]$paidModel.availability -ne 'paid' -or
            $null -eq $unknownModel -or [string]$unknownModel.display_name -ne 'Unknown Provider Model' -or [string]$unknownModel.availability -ne 'unknown') {
            throw 'OpenCode discovery must preserve exact selectors and available display/availability metadata.'
        }

        $paidCatalogPath = Join-Path $packageRoot 'paid-model-catalog.json'
        [System.IO.File]::WriteAllText($paidCatalogPath, (@'
{
  "models": [
    { "id": "provider-paid/Paid.Model", "display_name": "Paid Provider Model", "availability": "paid", "operation": "language" },
    { "id": "provider-unknown/Unknown_Model", "display_name": "Unknown Provider Model", "availability": "unknown", "operation": "language" }
  ]
}
'@), $utf8NoBom)
        $paidOnlyOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'opencode' -CatalogPath $paidCatalogPath 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "OpenCode discovery must allow a catalog with no free models: $($paidOnlyOutput -join [Environment]::NewLine)"
        }
        $paidOnly = ($paidOnlyOutput -join [Environment]::NewLine) | ConvertFrom-Json
        if ([string]$paidOnly.policy -ne 'all' -or @($paidOnly.models).Count -ne 2) {
            throw 'OpenCode discovery must not require a free model or filter paid/unknown models.'
        }
        foreach ($requiredModel in @('provider-paid/Paid.Model', 'provider-unknown/Unknown_Model')) {
            $requiredOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'opencode' -CatalogPath $catalogPath -RequireModel $requiredModel 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "OpenCode -RequireModel must accept '$requiredModel': $($requiredOutput -join [Environment]::NewLine)"
            }
        }

        $fakeOpenCodeDirectory = Join-Path $packageRoot 'fake-opencode'
        New-Item -ItemType Directory -Path $fakeOpenCodeDirectory -Force | Out-Null
        $fakeOpenCodePath = Join-Path $fakeOpenCodeDirectory 'opencode.ps1'
        [System.IO.File]::WriteAllText($fakeOpenCodePath, (@'
$argumentsPath = Join-Path $PSScriptRoot 'arguments.txt'
[System.IO.File]::WriteAllText($argumentsPath, [string]::Join("`n", [string[]]$args), [System.Text.UTF8Encoding]::new($false))
@(
    'provider-free/free-model'
    '{"display_name":"Free Provider Model","availability":"free","operation":"language"}'
    'provider-paid/Paid.Model'
    '{"display_name":"Paid Provider Model","availability":"paid","operation":"language"}'
    'provider-unknown/Unknown_Model'
    '{"display_name":"Unknown Provider Model","availability":"unknown","operation":"language"}'
) | Write-Output
'@), $utf8NoBom)
        $originalPath = [Environment]::GetEnvironmentVariable('PATH', 'Process')
        try {
            $pathSeparator = [System.IO.Path]::PathSeparator
            [Environment]::SetEnvironmentVariable('PATH', "$fakeOpenCodeDirectory$pathSeparator$originalPath", 'Process')

            $liveDiscoveryOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'opencode' 2>&1
            if ($LASTEXITCODE -ne 0) { throw "OpenCode fake CLI discovery failed: $($liveDiscoveryOutput -join [Environment]::NewLine)" }
            $liveDiscovery = ($liveDiscoveryOutput -join [Environment]::NewLine) | ConvertFrom-Json
            $liveIds = @($liveDiscovery.models | ForEach-Object { [string]$_.id })
            if ([string]$liveDiscovery.policy -ne 'all' -or @('provider-free/free-model', 'provider-paid/Paid.Model', 'provider-unknown/Unknown_Model' | Where-Object { $liveIds -notcontains $_ }).Count -gt 0) {
                throw 'OpenCode fake CLI discovery must return all providers and availability classes.'
            }
            $plainArguments = [System.IO.File]::ReadAllLines((Join-Path $fakeOpenCodeDirectory 'arguments.txt'))
            if ([string]::Join('|', [string[]]$plainArguments) -ne 'models|--verbose') {
                throw "OpenCode discovery must invoke 'opencode models --verbose' without a provider filter or implicit refresh; observed '$([string]::Join(' ', [string[]]$plainArguments))'."
            }

            $refreshDiscoveryOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'opencode' -Refresh 2>&1
            if ($LASTEXITCODE -ne 0) { throw "OpenCode fake CLI refresh discovery failed: $($refreshDiscoveryOutput -join [Environment]::NewLine)" }
            $refreshArguments = [System.IO.File]::ReadAllLines((Join-Path $fakeOpenCodeDirectory 'arguments.txt'))
            if ([string]::Join('|', [string[]]$refreshArguments) -ne 'models|--verbose|--refresh') {
                throw "OpenCode -Refresh must add '--refresh' only when explicitly requested; observed '$([string]::Join(' ', [string[]]$refreshArguments))'."
            }
        } finally {
            [Environment]::SetEnvironmentVariable('PATH', $originalPath, 'Process')
        }

        $missingCatalogOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'codex' -CatalogPath (Join-Path $packageRoot 'missing-catalog.json') 2>&1
        if ($LASTEXITCODE -eq 0 -or ($missingCatalogOutput -join ' ') -notmatch 'does not exist') {
            throw 'Discovery failures must remain local and must not invent fallback models.'
        }

        $referenceOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'codex' -CatalogPath $catalogPath -RequireModel 'gpt-6-luna' 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Codex default model fixture should resolve: $($referenceOutput -join [Environment]::NewLine)" }
        $missingReferenceOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'codex' -CatalogPath $paidCatalogPath -RequireModel 'gpt-6-luna' 2>&1
        if ($LASTEXITCODE -eq 0 -or ($missingReferenceOutput -join ' ') -notmatch 'Required model') {
            throw 'Codex default model discovery must fail instead of silently substituting a model.'
        }

        # Roots are declared up front so the independent package preparations below can run as one
        # batch. Each invocation keeps its own -OutputRoot and fake catalog, so they share no
        # writable state; only the idle waiting between them is removed. The arguments and every
        # assertion that follows are unchanged, and each result keeps its own exit code.
        $referencePackageRoot = Join-Path $packageRoot 'reference-package'
        $codexPackageRoot = Join-Path $packageRoot 'codex-package'
        $missingCodexModelRoot = Join-Path $packageRoot 'missing-codex-model-package'
        $opencodePackageRoot = Join-Path $packageRoot 'opencode-package'
        $explicitCodexPackageRoot = Join-Path $packageRoot 'codex-explicit-runner-package'
        $explicitOpenCodePackageRoot = Join-Path $packageRoot 'opencode-explicit-concurrency-package'
        $missingSelectionRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-eval-missing-selection-' + [Guid]::NewGuid().ToString('N'))
        $missingRunnerRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-eval-missing-runner-' + [Guid]::NewGuid().ToString('N'))
        $missingOpenCodeModelRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-eval-missing-opencode-model-' + [Guid]::NewGuid().ToString('N'))
        $retiredRunnerRoot = Join-Path $packageRoot 'retired-runner-package'
        $explicitClaudePackageRoot = Join-Path $packageRoot 'claude-explicit-package'
        $claudeAliasRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-eval-claude-alias-' + [Guid]::NewGuid().ToString('N'))

        $prepareBatch = Invoke-PrepareEvalPackageBatch -ScriptPath $scriptPath -Requests @(
            [pscustomobject]@{ Name = 'explicitClaude'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $explicitClaudePackageRoot, '-Runner', 'claude', '-Model', 'claude-sonnet-5-5', '-ReasoningEffort', 'low', '-ModelCatalogPath', $catalogPath) }
            [pscustomobject]@{ Name = 'claudeAlias'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-OutputRoot', $claudeAliasRoot, '-Runner', 'claude', '-Model', 'opus', '-ModelCatalogPath', $catalogPath) }
            [pscustomobject]@{ Name = 'reference'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $referencePackageRoot, '-CodebeltReference', '-ModelCatalogPath', $catalogPath) }
            [pscustomobject]@{ Name = 'codex'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $codexPackageRoot, '-Runner', 'codex', '-ModelCatalogPath', $catalogPath) }
            [pscustomobject]@{ Name = 'missingCodexModel'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $missingCodexModelRoot, '-Runner', 'codex', '-Model', 'gpt-6-luna', '-ModelCatalogPath', $paidCatalogPath) }
            [pscustomobject]@{ Name = 'opencode'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $opencodePackageRoot, '-Runner', 'opencode', '-Model', 'provider-paid/Paid.Model', '-ModelCatalogPath', $catalogPath) }
            [pscustomobject]@{ Name = 'explicitCodex'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $explicitCodexPackageRoot, '-Runner', 'codex', '-Model', 'gpt-6-luna', '-ReasoningEffort', 'low', '-ModelCatalogPath', $catalogPath) }
            [pscustomobject]@{ Name = 'explicitOpenCode'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $explicitOpenCodePackageRoot, '-Runner', 'opencode', '-Model', 'provider-paid/Paid.Model', '-ModelCatalogPath', $catalogPath, '-Concurrency', '16') }
            [pscustomobject]@{ Name = 'missingSelection'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-OutputRoot', $missingSelectionRoot) }
            [pscustomobject]@{ Name = 'missingRunner'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-OutputRoot', $missingRunnerRoot, '-Runner', 'missing-runner', '-Model', 'fixture-model') }
            [pscustomobject]@{ Name = 'missingOpenCodeModel'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Runner', 'opencode', '-OutputRoot', $missingOpenCodeModelRoot) }
            [pscustomobject]@{ Name = 'retiredRunner'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Runner', 'github-copilot', '-Model', 'gpt-6-luna', '-OutputRoot', $retiredRunnerRoot, '-ModelCatalogPath', $catalogPath) }
        )

        if ($prepareBatch['retiredRunner'].ExitCode -eq 0 -or ($prepareBatch['retiredRunner'].Output -join ' ') -notmatch "Unsupported runner 'github-copilot'" -or (Test-Path -LiteralPath $retiredRunnerRoot)) {
            throw 'Preparation must reject the removed Copilot runner before creating a package.'
        }

        $referencePrepareOutput = $prepareBatch['reference'].Output
        if ($prepareBatch['reference'].ExitCode -ne 0) {
            throw "prepare-skill-evals.ps1 -CodebeltReference failed against the fake current catalog: $($referencePrepareOutput -join [Environment]::NewLine)"
        }
        $referenceProfile = [System.IO.File]::ReadAllText((Join-Path $referencePackageRoot 'iteration-1\execution-profile.json'), $utf8NoBom) | ConvertFrom-Json
        if ([string]$claudeReference.runner -ne 'claude' -or [string]$claudeReference.preset -ne 'Codebelt Reference') {
            throw 'scripts/eval-runners/claude/reference.json must declare the Claude Code Codebelt Reference.'
        }
        if ([string]$referenceProfile.runner -ne 'claude' -or [string]$referenceProfile.model -ne [string]$claudeReference.model -or [int]$referenceProfile.concurrency -ne 16 -or [string]$referenceProfile.reasoning_effort -ne [string]$claudeReference.reasoning_effort) {
            throw 'Codebelt Reference preparation must write Claude Code with the reference.json model and effort atomically and preserve default concurrency 16.'
        }
        $referenceManifest = [System.IO.File]::ReadAllText((Join-Path $referencePackageRoot 'iteration-1\manifest.json'), $utf8NoBom) | ConvertFrom-Json
        if ([string]$referenceManifest.execution_selection.preset -ne 'Codebelt Reference' -or [string]$referenceManifest.execution_selection.harness -ne 'Claude Code') {
            throw 'The Codebelt Reference manifest must record the Claude Code harness and preset.'
        }
        Assert-PreparedRunnerIdentity -Name 'Claude Code Codebelt Reference package' -IterationDirectory (Join-Path $referencePackageRoot 'iteration-1') -ExpectedRunner 'claude' -ExpectedModel ([string]$claudeReference.model)

        if ($prepareBatch['explicitClaude'].ExitCode -ne 0) { throw "prepare-skill-evals.ps1 failed for explicit Claude Code selection: $($prepareBatch['explicitClaude'].Output -join [Environment]::NewLine)" }
        $explicitClaudeProfile = [System.IO.File]::ReadAllText((Join-Path $explicitClaudePackageRoot 'iteration-1\execution-profile.json'), $utf8NoBom) | ConvertFrom-Json
        if ([string]$explicitClaudeProfile.runner -ne 'claude' -or [string]$explicitClaudeProfile.model -ne 'claude-sonnet-5-5' -or [string]$explicitClaudeProfile.reasoning_effort -ne 'low') {
            throw 'An explicit Claude Code model and effort must never be overridden by the Codebelt Reference.'
        }
        if ($prepareBatch['claudeAlias'].ExitCode -eq 0 -or ($prepareBatch['claudeAlias'].Output -join ' ') -notmatch 'not a full Claude model id' -or (Test-Path -LiteralPath $claudeAliasRoot)) {
            throw 'Claude Code preparation must reject a moving model alias before creating a package.'
        }

        $codexPrepareOutput = $prepareBatch['codex'].Output
        if ($prepareBatch['codex'].ExitCode -ne 0) {
            throw "prepare-skill-evals.ps1 failed for the Codex default fixture: $($codexPrepareOutput -join [Environment]::NewLine)"
        }
        $codexProfile = [System.IO.File]::ReadAllText((Join-Path $codexPackageRoot 'iteration-1\execution-profile.json'), $utf8NoBom) | ConvertFrom-Json
        if ([string]$codexProfile.runner -ne 'codex' -or [string]$codexProfile.model -ne 'gpt-6-luna' -or [string]$codexProfile.reasoning_effort -ne 'high') {
            throw 'Codex preparation must preserve gpt-6-luna and default omitted reasoning effort to high.'
        }
        if ([int]$codexProfile.concurrency -ne 16) { throw 'Codex omitted -Concurrency must preserve the repository default of 16.' }
        Assert-PreparedRunnerIdentity -Name 'Codex package' -IterationDirectory (Join-Path $codexPackageRoot 'iteration-1') -ExpectedRunner 'codex' -ExpectedModel 'gpt-6-luna'

        $missingCodexModelOutput = $prepareBatch['missingCodexModel'].Output
        if ($prepareBatch['missingCodexModel'].ExitCode -eq 0 -or ($missingCodexModelOutput -join ' ') -notmatch "model 'gpt-6-luna' could not be verified") {
            throw 'prepare-skill-evals.ps1 must validate explicit Codex models through current model discovery before writing a package.'
        }
        if (Test-Path -LiteralPath $missingCodexModelRoot) {
            Remove-Item -LiteralPath $missingCodexModelRoot -Recurse -Force
            throw 'prepare-skill-evals.ps1 must not create a package when current model validation fails.'
        }

        $opencodePrepareOutput = $prepareBatch['opencode'].Output
        if ($prepareBatch['opencode'].ExitCode -ne 0) {
            throw "prepare-skill-evals.ps1 failed for the OpenCode fixture: $($opencodePrepareOutput -join [Environment]::NewLine)"
        }
        $opencodeProfile = [System.IO.File]::ReadAllText((Join-Path $opencodePackageRoot 'iteration-1\execution-profile.json'), $utf8NoBom) | ConvertFrom-Json
        if ([string]$opencodeProfile.runner -ne 'opencode' -or [string]$opencodeProfile.model -ne 'provider-paid/Paid.Model' -or [int]$opencodeProfile.concurrency -ne 2) {
            throw 'OpenCode preparation must preserve the selected runner-native model and use concurrency 2 when -Concurrency is omitted.'
        }
        if (($opencodePrepareOutput -join [Environment]::NewLine) -notmatch 'Concurrency:\s+2 \(OpenCode safe default\)') { throw 'OpenCode preparation output must identify the safe default concurrency source.' }
        Assert-PreparedRunnerIdentity -Name 'OpenCode package' -IterationDirectory (Join-Path $opencodePackageRoot 'iteration-1') -ExpectedRunner 'opencode' -ExpectedModel 'provider-paid/Paid.Model'

        $explicitCodexOutput = $prepareBatch['explicitCodex'].Output
        if ($prepareBatch['explicitCodex'].ExitCode -ne 0) { throw "prepare-skill-evals.ps1 failed for explicit Codex selection: $($explicitCodexOutput -join [Environment]::NewLine)" }
        $explicitCodexProfile = [System.IO.File]::ReadAllText((Join-Path $explicitCodexPackageRoot 'iteration-1\execution-profile.json'), $utf8NoBom) | ConvertFrom-Json
        if ([string]$explicitCodexProfile.runner -ne 'codex' -or [string]$explicitCodexProfile.model -ne 'gpt-6-luna' -or [string]$explicitCodexProfile.reasoning_effort -ne 'low') {
            throw 'An explicit Codex reasoning selection must not be overwritten by the high default.'
        }
        Assert-PreparedRunnerIdentity -Name 'Explicit Codex package' -IterationDirectory (Join-Path $explicitCodexPackageRoot 'iteration-1') -ExpectedRunner 'codex' -ExpectedModel 'gpt-6-luna'

        $mismatchIteration = Join-Path $packageRoot 'mismatched-profile-package'
        Copy-Item -LiteralPath (Join-Path $referencePackageRoot 'iteration-1') -Destination $mismatchIteration -Recurse
        $mismatchProfilePath = Join-Path $mismatchIteration 'execution-profile.json'
        $mismatchProfile = [System.IO.File]::ReadAllText($mismatchProfilePath, $utf8NoBom) | ConvertFrom-Json
        $mismatchProfile.runner = 'opencode'
        $mismatchProfile.model = 'provider-paid/Paid.Model'
        $mismatchProfile.reasoning_effort = $null
        [System.IO.File]::WriteAllText($mismatchProfilePath, (($mismatchProfile | ConvertTo-Json -Depth 100) + [Environment]::NewLine), $utf8NoBom)
        Assert-PackageIdentityValidationFails -Name 'mismatched runner package' -IterationDirectory $mismatchIteration -ExpectedRunner 'claude' -ExpectedMessagePattern 'execution-profile\.json runner .+ does not match manifest\.execution_selection\.runner'

        $explicitOpenCodeOutput = $prepareBatch['explicitOpenCode'].Output
        if ($prepareBatch['explicitOpenCode'].ExitCode -ne 0) { throw "prepare-skill-evals.ps1 failed for explicit OpenCode concurrency: $($explicitOpenCodeOutput -join [Environment]::NewLine)" }
        $explicitOpenCodeProfile = [System.IO.File]::ReadAllText((Join-Path $explicitOpenCodePackageRoot 'iteration-1\execution-profile.json'), $utf8NoBom) | ConvertFrom-Json
        if ([int]$explicitOpenCodeProfile.concurrency -ne 16) { throw 'Explicit OpenCode -Concurrency 16 must be honored without clamping.' }
        if (($explicitOpenCodeOutput -join [Environment]::NewLine) -notmatch 'Concurrency:\s+16 \(explicit -Concurrency\)') { throw 'Explicit OpenCode preparation output must identify -Concurrency as explicit.' }

        $missingSelectionOutput = $prepareBatch['missingSelection'].Output
        if ($prepareBatch['missingSelection'].ExitCode -eq 0) {
            throw 'prepare-skill-evals.ps1 must refuse to generate RUN-THIS.prompt.md without a resolved runner/model selection.'
        }
        if (($missingSelectionOutput -join ' ') -notmatch 'requires a resolved Harness \+ Model') {
            throw 'prepare-skill-evals.ps1 must explain that Harness + Model selection is required before handoff generation.'
        }
        if (Test-Path -LiteralPath $missingSelectionRoot) {
            Remove-Item -LiteralPath $missingSelectionRoot -Recurse -Force
            throw 'prepare-skill-evals.ps1 must not create an unresolved eval package.'
        }

        $missingRunnerOutput = $prepareBatch['missingRunner'].Output
        if ($prepareBatch['missingRunner'].ExitCode -eq 0 -or ($missingRunnerOutput -join ' ') -notmatch "Unsupported runner 'missing-runner'") {
            throw 'An unresolved explicit runner must fail closed instead of falling back to a supported runner.'
        }
        if (Test-Path -LiteralPath $missingRunnerRoot) {
            Remove-Item -LiteralPath $missingRunnerRoot -Recurse -Force
            throw 'prepare-skill-evals.ps1 must not create a package for an unresolved explicit runner.'
        }

        $missingOpenCodeModelOutput = $prepareBatch['missingOpenCodeModel'].Output
        if ($prepareBatch['missingOpenCodeModel'].ExitCode -eq 0 -or ($missingOpenCodeModelOutput -join ' ') -notmatch 'OpenCode requires an explicit -Model selector') {
            throw 'OpenCode preparation must not choose a model when the user has not supplied one.'
        }
        if (Test-Path -LiteralPath $missingOpenCodeModelRoot) {
            Remove-Item -LiteralPath $missingOpenCodeModelRoot -Recurse -Force
            throw 'OpenCode preparation must not create a package without an explicit model choice.'
        }

        $prepareOutput = & pwsh -NoProfile -NonInteractive -File $scriptPath -Skill 'dotnet-strong-name-signing' -OutputRoot $packageRoot -CodebeltReference -ModelCatalogPath $catalogPath 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "prepare-skill-evals.ps1 failed: $($prepareOutput -join [Environment]::NewLine)"
        }

        $iterationDirectory = Join-Path $packageRoot 'iteration-1'
        $manifest = [System.IO.File]::ReadAllText((Join-Path $iterationDirectory 'manifest.json'), $utf8NoBom) | ConvertFrom-Json
        Assert-PreparedRunnerIdentity -Name 'Claude Code reference package' -IterationDirectory $iterationDirectory -ExpectedRunner 'claude' -ExpectedModel ([string]$claudeReference.model)
        if (@($manifest.evals).Count -lt 1) {
            throw 'The prepared package must contain at least one eval case.'
        }
        if ([string]$manifest.schema -ne 'codebeltnet/agentic/eval-package/2') {
            throw "The package manifest must declare schema eval-package/2; got '$($manifest.schema)'."
        }
        if ([string]$manifest.runner_tools_integrity.schema -ne 'codebeltnet/agentic/package-tree-integrity/1' -or
            [string]$manifest.runner_tools_integrity.path -ne 'tools/eval-runners' -or
            [string]$manifest.runner_tools_integrity.sha256 -notmatch '^[0-9a-f]{64}$' -or
            [int]$manifest.runner_tools_integrity.file_count -lt 1) {
            throw 'The package manifest must anchor the complete package-local Eval Runner tool tree.'
        }
        if ([string]$manifest.report.tool -ne 'tools/generate-eval-report.ps1' -or
            [string]$manifest.report.template -ne 'tools/eval-report-template.html' -or
            [string]$manifest.report.skill_creator -ne 'tools/skill-creator' -or
            [string]$manifest.report.aggregator -ne 'tools/skill-creator/scripts/aggregate_benchmark.py' -or
            [string]$manifest.report.viewer -ne 'tools/skill-creator/eval-viewer/generate_review.py' -or
            [string]$manifest.report.viewer_template -ne 'tools/skill-creator/eval-viewer/viewer.html' -or
            [string]$manifest.report.html -ne 'report.html' -or
            [string]$manifest.report.upstream_html -ne 'skill-creator-report.html' -or
            [string]$manifest.report.benchmark -ne 'benchmark.json' -or
            [string]$manifest.report.benchmark_markdown -ne 'benchmark.md') {
            throw 'The prepared package manifest must declare the first-party report, upstream skill-creator tools, and output artifacts.'
        }
        if (-not (Test-Path -LiteralPath (Join-Path $iterationDirectory 'tools/generate-eval-report.ps1')) -or
            -not (Test-Path -LiteralPath (Join-Path $iterationDirectory 'tools/eval-report-template.html')) -or
            -not (Test-Path -LiteralPath (Join-Path $iterationDirectory 'tools/skill-creator/scripts/aggregate_benchmark.py')) -or
            -not (Test-Path -LiteralPath (Join-Path $iterationDirectory 'tools/skill-creator/eval-viewer/generate_review.py')) -or
            -not (Test-Path -LiteralPath (Join-Path $iterationDirectory 'tools/skill-creator/eval-viewer/viewer.html'))) {
            throw 'The prepared package must carry tools/generate-eval-report.ps1.'
        }
        foreach ($isolationField in @('fresh_context_required', 'isolated_home_required', 'isolated_cwd_required')) {
            if (-not [bool]$manifest.isolation.$isolationField) {
                throw "manifest.isolation.$isolationField must be true so a harness knows the run requires an isolated context."
            }
        }

        $runnerPath = Join-Path $iterationDirectory 'RUN-THIS.prompt.md'
        if (-not (Test-Path -LiteralPath $runnerPath)) {
            throw 'The prepared package must carry RUN-THIS.prompt.md so the handoff is one paste.'
        }
        $runner = [System.IO.File]::ReadAllText($runnerPath, $utf8NoBom)
        foreach ($needle in @(
            'START NOW. You are the external Eval Orchestrator',
            'Do not execute an eval prompt in your own context.',
            'execution-freeze.json',
            'invoke-runner-owned-arms.ps1',
            'package-computed Phase 1 allowance',
            'must be started exactly once',
            'If execution is interrupted and no valid `execution-freeze.json` exists',
            'Do not create outer workers',
            'edit raw result/evidence files',
            'Only after Phase 1 returns a successful terminal JSON summary',
            'grading.json',
            'codebeltnet/agentic/eval-grading/1',
            'assertion_index',
            'passed',
            'evidence',
            'validate-eval-grading.ps1',
            'Write `grading.json`, then validate it before finalization',
            'Grading validation is retryable; finalization is not',
            'only after grading validation succeeds',
            'apply-eval-grading.ps1',
            'finalize-eval-package.ps1',
            'machine-readable JSON summary',
            'report.html',
            'skill-creator-report.html',
            'benchmark.json',
            'benchmark.md'
        )) {
            if (-not $runner.Contains($needle)) {
                throw "RUN-THIS.prompt.md must state '$needle'."
            }
        }
        foreach ($forbidden in @(
            'this context has read the runner instructions and can no longer produce a clean run',
            '## If you can only hold one context',
            'If you truly cannot, this package is not for you',
            'Choose evaluation configuration',
            'Codebelt Reference',
            'discover current models',
            '<result-file>',
            'record-native-result.ps1',
            'manufacture a native envelope',
            'recompute or re-bless',
            'hand-author preflight',
            'paste-ready JSON',
            'control-runner-owned-phase1.ps1',
            '-WaitSeconds',
            'SAME controller command again',
            'Never invoke `invoke-runner-owned-arms.ps1` directly'
        )) {
            if ($runner.Contains($forbidden)) {
                throw "RUN-THIS.prompt.md must not contain forbidden handoff text '$forbidden'."
            }
        }

        $generatedHandoffs = @(
            [pscustomobject]@{ Name = 'Codebelt Reference generated handoff'; Iteration = $iterationDirectory },
            [pscustomobject]@{ Name = 'Codex generated handoff'; Iteration = (Join-Path $codexPackageRoot 'iteration-1') },
            [pscustomobject]@{ Name = 'OpenCode generated handoff'; Iteration = (Join-Path $opencodePackageRoot 'iteration-1') }
        )
        foreach ($generatedHandoff in $generatedHandoffs) {
            $generatedPromptPath = Join-Path $generatedHandoff.Iteration 'RUN-THIS.prompt.md'
            if (-not (Test-Path -LiteralPath $generatedPromptPath -PathType Leaf)) {
                throw "$($generatedHandoff.Name) must be prepared through the real handoff generator."
            }
            $generatedPrompt = [System.IO.File]::ReadAllText($generatedPromptPath, $utf8NoBom)
            foreach ($needle in @(
                'invoke-runner-owned-arms.ps1',
                'delegation.dispatch_owner',
                'package-computed Phase 1 allowance',
                'must be started exactly once',
                'bridge-manifest-results.ps1',
                'Only if that bridge succeeds',
                'Do not create outer workers',
                'execution-freeze.json',
                'grading.json',
                'validate-eval-grading.ps1',
                'Grading validation is retryable; finalization is not',
                'only after grading validation succeeds',
                'apply-eval-grading.ps1',
                'finalize-eval-package.ps1',
                'evaluation is incomplete and must fail closed',
                'Only persisted runner-produced evidence at the manifest-declared paths may proceed'
            )) {
                Assert-Contains -Name $generatedHandoff.Name -Content $generatedPrompt -Needle $needle
            }
            foreach ($forbidden in @(
                'bring back the result objects',
                'paste-ready JSON array',
                'If the harness cannot write to the package machine',
                'state it in chat',
                '-CollectResults',
                'control-runner-owned-phase1.ps1',
                '-WaitSeconds',
                'SAME controller command again'
            )) {
                Assert-NotContains -Name $generatedHandoff.Name -Content $generatedPrompt -Needle $forbidden
            }

            $generatedReadmePath = Join-Path $generatedHandoff.Iteration 'README.md'
            $generatedReadme = [System.IO.File]::ReadAllText($generatedReadmePath, $utf8NoBom)
            Assert-Contains -Name "$($generatedHandoff.Name) package README" -Content $generatedReadme -Needle 'evaluation is incomplete and must fail closed'
            Assert-Contains -Name "$($generatedHandoff.Name) package README" -Content $generatedReadme -Needle 'timeout_seconds='
            Assert-Contains -Name "$($generatedHandoff.Name) package README" -Content $generatedReadme -Needle 'concurrency_source='
            Assert-NotContains -Name "$($generatedHandoff.Name) package README" -Content $generatedReadme -Needle 'paste-ready JSON array'
            Assert-NotContains -Name "$($generatedHandoff.Name) package README" -Content $generatedReadme -Needle '-CollectResults'
        }

        $opencodePrompt = [System.IO.File]::ReadAllText((Join-Path $opencodePackageRoot 'iteration-1\RUN-THIS.prompt.md'), $utf8NoBom)
        foreach ($forbidden in @(
            'OpenCode NATIVE TASK DISPATCH',
            'native `Task` tool',
            'full-capability built-in `General` worker',
            'sibling `Task` tool calls',
            'same assistant turn',
            'Want me to re-dispatch'
        )) {
            Assert-NotContains -Name 'OpenCode generated handoff' -Content $opencodePrompt -Needle $forbidden
        }

        $referencePrompt = [System.IO.File]::ReadAllText((Join-Path $iterationDirectory 'RUN-THIS.prompt.md'), $utf8NoBom)
        foreach ($forbidden in @('general-purpose', 'fleet', 'native `Task` tool', 'sibling `Task` tool calls')) {
            Assert-NotContains -Name 'Claude Code reference generated handoff' -Content $referencePrompt -Needle $forbidden
        }

        foreach ($entry in @($manifest.evals)) {
            $metadataForLeak = [System.IO.File]::ReadAllText((Join-Path (Join-Path $iterationDirectory $entry.directory) 'eval-metadata.json'), $utf8NoBom) | ConvertFrom-Json
            if ($runner.Contains([string]$metadataForLeak.expected_output)) {
                throw 'RUN-THIS.prompt.md must not carry an expected output; the executing harness never sees the grading key.'
            }
        }

        foreach ($entry in @($manifest.evals)) {
            $evalDirectory = Join-Path $iterationDirectory $entry.directory

            # Manifest run wiring resolves to real files inside each run directory.
            foreach ($configuration in @('with_skill', 'without_skill')) {
                $run = $entry.runs.$configuration
                foreach ($pathProperty in @('prompt', 'run_manifest', 'result', 'working_directory', 'home_directory')) {
                    if ($run.PSObject.Properties.Name -notcontains $pathProperty) {
                        throw "$($entry.eval_name)/$configuration manifest entry must declare '$pathProperty'."
                    }
                }
                if ($run.PSObject.Properties.Name -notcontains 'execution_result') {
                    throw "$($entry.eval_name)/$configuration manifest entry must declare 'execution_result'."
                }
                foreach ($mustExist in @($run.prompt, $run.run_manifest, $run.working_directory, $run.home_directory)) {
                    if (-not (Test-Path -LiteralPath (Join-Path $iterationDirectory $mustExist))) {
                        throw "$($entry.eval_name)/$configuration manifest path '$mustExist' does not exist."
                    }
                }
                if (-not (Test-Path -LiteralPath (Join-Path $iterationDirectory $run.result) -PathType Leaf)) {
                    throw "$($entry.eval_name)/$configuration manifest result path '$($run.result)' does not exist."
                }
            }

            $withRunDir = Join-Path $evalDirectory 'with_skill'
            $withoutRunDir = Join-Path $evalDirectory 'without_skill'

            # 2. with_skill stages the candidate skill; 3. without_skill carries no copy of it.
            if (-not (Test-Path -LiteralPath (Join-Path $withRunDir 'skill/dotnet-strong-name-signing/SKILL.md'))) {
                throw "$($entry.eval_name)/with_skill must stage the candidate skill under skill/dotnet-strong-name-signing/."
            }
            if (Test-Path -LiteralPath (Join-Path $withoutRunDir 'skill')) {
                throw "$($entry.eval_name)/without_skill must not contain a skill/ directory."
            }
            if (Test-Path -LiteralPath (Join-Path $withoutRunDir 'SKILL.md')) {
                throw "$($entry.eval_name)/without_skill must not contain a SKILL.md."
            }

            # 1. Each run is a self-contained sandbox root with its own repo/, home/, prompt.md, run.json.
            foreach ($runDir in @($withRunDir, $withoutRunDir)) {
                foreach ($required in @('repo', 'home', 'prompt.md', 'run.json')) {
                    if (-not (Test-Path -LiteralPath (Join-Path $runDir $required))) {
                        throw "$($entry.eval_name) run directory '$runDir' is missing '$required'."
                    }
                }
            }

            # 10. run.json requires fresh context, the staged workspace boundary, and isolated home; 6/7. it references nothing outside the run package.
            $withRunJson = [System.IO.File]::ReadAllText((Join-Path $withRunDir 'run.json'), $utf8NoBom)
            $withoutRunJson = [System.IO.File]::ReadAllText((Join-Path $withoutRunDir 'run.json'), $utf8NoBom)
            $withRun = $withRunJson | ConvertFrom-Json
            $withoutRun = $withoutRunJson | ConvertFrom-Json
            foreach ($run in @($withRun, $withoutRun)) {
                if (-not [bool]$run.freshContextRequired -or -not [bool]$run.filesystemIsolationRequired -or -not [bool]$run.isolatedHomeRequired) {
                    throw "$($entry.eval_name) run.json must require fresh context, the staged workspace boundary, and isolated home."
                }
                if ([string]$run.workingDirectory -ne 'repo' -or [string]$run.homeDirectory -ne 'home') {
                    throw "$($entry.eval_name) run.json must set workingDirectory=repo and homeDirectory=home."
                }
                if ([string]$run.candidateSkillName -ne [string]$manifest.skill_name) {
                    throw "$($entry.eval_name) run.json must carry the immutable candidateSkillName control-plane identity."
                }
            }
            if ([string]$withRun.skillDirectory -ne 'skill/dotnet-strong-name-signing') {
                throw "$($entry.eval_name)/with_skill run.json must point skillDirectory at the staged candidate skill."
            }
            if ([string]$withRun.skillName -ne [string]$manifest.skill_name) {
                throw "$($entry.eval_name)/with_skill run.json must name the exposed candidate skill."
            }
            if ($null -ne $withoutRun.skillDirectory -or $null -ne $withoutRun.skillName) {
                throw "$($entry.eval_name)/without_skill run.json must not name a skill or skill directory."
            }
            foreach ($runJson in @($withRunJson, $withoutRunJson)) {
                foreach ($leak in @('skills/dotnet-strong-name-signing', '.agents', '.claude', '.codex')) {
                    if ($runJson.Contains($leak)) {
                        throw "$($entry.eval_name) run.json references '$leak', which points outside the run package."
                    }
                }
            }

            # 9. The with_skill and without_skill repositories are identical (proven by fixture hash).
            if ([string]$withRun.fixtureHash -ne [string]$withoutRun.fixtureHash) {
                throw "$($entry.eval_name) with_skill and without_skill fixture hashes differ; the repositories must match."
            }

            $withSkill = [System.IO.File]::ReadAllText((Join-Path $withRunDir 'prompt.md'), $utf8NoBom)
            $withoutSkill = [System.IO.File]::ReadAllText((Join-Path $withoutRunDir 'prompt.md'), $utf8NoBom)
            $metadata = [System.IO.File]::ReadAllText((Join-Path $evalDirectory 'eval-metadata.json'), $utf8NoBom) | ConvertFrom-Json

            if (-not $withSkill.Contains([string]$metadata.prompt) -or -not $withoutSkill.Contains([string]$metadata.prompt)) {
                throw "$($entry.eval_name) must put the same task prompt in both configurations."
            }
            if (-not $withSkill.Contains('# Working environment') -or -not $withoutSkill.Contains('# Working environment')) {
                throw "$($entry.eval_name) must give both configurations the working-environment boundary."
            }
            if ($withSkill.Contains('codebeltnet/agentic portable eval prompt') -or $withoutSkill.Contains('codebeltnet/agentic portable eval prompt')) {
                throw "$($entry.eval_name) worker prompts must not announce that they are part of an evaluation."
            }
            if (-not $withSkill.Contains('# Response contract') -or -not $withoutSkill.Contains('# Response contract')) {
                throw "$($entry.eval_name) must give both configurations a response contract."
            }
            $fileOnlyDelivery = 'When they do ask for one, follow that delivery and do not copy file contents into the reply.'
            if (-not $withSkill.Contains($fileOnlyDelivery) -or -not $withoutSkill.Contains($fileOnlyDelivery)) {
                throw "$($entry.eval_name) response contract must defer to task-specified delivery such as link-only file replies."
            }
            if ($withSkill.Contains('include every file path with its final content in fenced code blocks, and also') -or $withoutSkill.Contains('include every file path with its final content in fenced code blocks, and also')) {
                throw "$($entry.eval_name) response contract must not require inline file contents unconditionally."
            }

            $withSkillTaskIndex = $withSkill.IndexOf($taskMarker, [System.StringComparison]::Ordinal)
            $withoutSkillTaskIndex = $withoutSkill.IndexOf($taskMarker, [System.StringComparison]::Ordinal)
            if ($withSkillTaskIndex -lt 0 -or $withoutSkillTaskIndex -lt 0) {
                throw "$($entry.eval_name) must open its task with a '# Task' heading in both configurations."
            }
            if ($withSkill.Substring($withSkillTaskIndex) -ne $withoutSkill.Substring($withoutSkillTaskIndex)) {
                throw "$($entry.eval_name) must vary only the operating-instructions section; the task, inputs, or response contract differ."
            }

            if ([int]$entry.eval_id -eq 2) {
                # This particular eval writes concurrently under pragmatic isolation.
                # Its identical logical destination must resolve separately in each arm.
                $request = [string]$metadata.prompt
                if ($request -notmatch '^Create a 4096-bit strong name key called signing-key in the relative directory (?<directory>[^ ]+) under this repository\.$') {
                    throw 'Strong-name override eval must specify an explicit arm-local relative directory.'
                }
                $destination = Join-Path $Matches.directory 'signing-key.snk'
                if ([IO.Path]::IsPathRooted($destination)) { throw 'Strong-name override destination must be relative.' }
                $resolvedOutputs = foreach ($armRoot in @($withRunDir, $withoutRunDir)) {
                    $cwd = [IO.Path]::GetFullPath((Join-Path $armRoot 'repo'))
                    $output = [IO.Path]::GetFullPath((Join-Path $cwd $destination))
                    if (-not $output.StartsWith($cwd + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
                        throw 'Strong-name override destination escapes its staged working directory.'
                    }
                    $output
                }
                if ($resolvedOutputs[0] -eq $resolvedOutputs[1]) { throw 'Paired strong-name arms share a physical output destination.' }
                foreach ($prompt in @($withSkill, $withoutSkill)) {
                    if (-not $prompt.Contains($request)) { throw 'Paired strong-name prompts must preserve the same relative destination request.' }
                }
            }

            if ($withoutSkill.Contains([string]$manifest.skill_name)) {
                throw "$($entry.eval_name) baseline prompt must not name the skill under test."
            }
            foreach ($prompt in @($withSkill, $withoutSkill)) {
                if ($prompt.Contains([string]$metadata.expected_output)) {
                    throw "$($entry.eval_name) prompts must not carry the expected output; that is the grading key."
                }
                foreach ($assertion in @($metadata.assertions)) {
                    if ($prompt.Contains([string]$assertion)) {
                        throw "$($entry.eval_name) prompts must not carry assertion '$assertion'; that is the grading key."
                    }
                }
            }

            foreach ($configuration in @('with_skill', 'without_skill')) {
                $run = $entry.runs.$configuration
                $resultLabel = [string]$run.result
                $stubPath = Join-Path $iterationDirectory $run.result
                $stub = [System.IO.File]::ReadAllText($stubPath, $utf8NoBom) | ConvertFrom-Json
                if ([string]$stub.configuration -ne $configuration) {
                    throw "$($entry.eval_name) result stub $resultLabel must declare configuration '$configuration'."
                }
                if (@($stub.grading).Count -ne @($metadata.assertions).Count) {
                    throw "$($entry.eval_name) result stub $resultLabel must carry one grading entry per assertion."
                }
                foreach ($propertyName in @('transcript', 'shell_commands', 'files_read', 'files_written', 'exit_status', 'duration_seconds', 'total_tokens', 'tool_calls', 'turns', 'base_input_tokens', 'output_tokens', 'cache_read_tokens', 'cache_write_tokens', 'cache_write_1h_tokens', 'estimated_cost_usd', 'model_effort', 'isolation')) {
                    if ($stub.PSObject.Properties.Name -notcontains $propertyName) {
                        throw "$($entry.eval_name) result stub $resultLabel must expose optional field '$propertyName'."
                    }
                }
                foreach ($isolationField in @('fresh_context', 'isolated_home', 'isolated_cwd', 'filesystem_sandbox', 'candidate_skill_exposed', 'transcript_captured')) {
                    if ($stub.isolation.PSObject.Properties.Name -notcontains $isolationField) {
                        throw "$($entry.eval_name) result stub $resultLabel must expose isolation flag '$isolationField'."
                    }
                }
            }
        }

        if ([string]$manifest.execution -ne 'runner_handoff' -or
            [string]$manifest.execution_profile -ne 'execution-profile.json' -or
            [string]$manifest.runner_protocol -ne 'codebeltnet/agentic/eval-runner-protocol/1' -or
            [string]$manifest.runner_tools -ne 'tools/eval-runners' -or
            [string]$manifest.grading_validator -ne 'tools/eval-runners/validate-eval-grading.ps1' -or
            [string]$manifest.grading_contract -ne 'tools/eval-runners/contracts/grading.schema.json' -or
            [string]$manifest.execution_result_schema -ne 'codebeltnet/agentic/eval-execution-result/1') {
            throw 'Runner-aware packages must declare the execution profile, runner protocol, runner tools, grading validator, grading contract, and execution-result schema.'
        }
        $profilePath = Join-Path $iterationDirectory ([string]$manifest.execution_profile)
        $profile = [System.IO.File]::ReadAllText($profilePath, $utf8NoBom) | ConvertFrom-Json
        foreach ($profileField in @('schema', 'runner', 'model', 'reasoning_effort', 'configuration_profile', 'tool_profile', 'timeout_seconds', 'concurrency')) {
            if ($profile.PSObject.Properties.Name -notcontains $profileField) {
                throw "execution-profile.json must declare '$profileField'."
            }
        }
        if ($profile.PSObject.Properties.Name -contains 'provider') {
            throw 'execution-profile.json must not declare provider.'
        }
        if ([string]$profile.schema -ne 'codebeltnet/agentic/eval-execution-profile/1' -or
            [string]::IsNullOrWhiteSpace([string]$profile.runner) -or
            [string]::IsNullOrWhiteSpace([string]$profile.model) -or
            [int]$profile.timeout_seconds -lt 1 -or [int]$profile.concurrency -lt 1) {
            throw 'execution-profile.json has an invalid schema or execution limit.'
        }
        $runnerTools = [System.Collections.Generic.List[string]]::new()
        foreach ($runnerTool in @(
                'runner-common.ps1',
                'package-integrity.ps1',
                'invoke-runner-owned-arms.ps1',
                'resolve-runner.ps1',
                'orchestration.ps1',
                'execution-freeze.ps1',
                'freeze-execution-evidence.ps1',
                'eval-grading-contract.ps1',
                'validate-eval-grading.ps1',
                'apply-eval-grading.ps1',
                'finalize-eval-package.ps1',
                'bridge-execution-result.ps1',
                'bridge-manifest-results.ps1',
                'manifest-paths.ps1',
                'contracts/execution-profile.schema.json',
                'contracts/execution-result.schema.json',
                'contracts/execution-freeze.schema.json',
                'contracts/grading.schema.json',
                'contracts/interaction.schema.json'
            )) { $runnerTools.Add($runnerTool) }
        $runnerSourceRoot = Join-Path $repoRoot 'scripts/eval-runners'
        foreach ($runnerDirectory in Get-ChildItem -LiteralPath $runnerSourceRoot -Directory -Force | Sort-Object Name) {
            if (Test-Path -LiteralPath (Join-Path $runnerDirectory.FullName 'runner.ps1') -PathType Leaf) {
                $runnerTools.Add("$($runnerDirectory.Name)/runner.ps1")
            }
        }
        foreach ($runnerTool in $runnerTools) {
            if (-not (Test-Path -LiteralPath (Join-Path $iterationDirectory "tools/eval-runners/$runnerTool") -PathType Leaf)) {
                throw "Prepared package is missing runner tool '$runnerTool'."
            }
        }
        . (Join-Path $iterationDirectory 'tools/eval-runners/runner-common.ps1')
        . (Join-Path $iterationDirectory 'tools/eval-runners/package-integrity.ps1')
        $preparedToolIntegrity = Get-PackageTreeIntegrity -Root (Join-Path $iterationDirectory 'tools/eval-runners')
        if ($preparedToolIntegrity.Sha256 -ne [string]$manifest.runner_tools_integrity.sha256 -or $preparedToolIntegrity.FileCount -ne [int]$manifest.runner_tools_integrity.file_count) {
            throw 'Prepared package runner-tool integrity does not match manifest.json.'
        }

        $collectOutput = & pwsh -NoProfile -NonInteractive -File $scriptPath -CollectResults $iterationDirectory 2>&1
        if ($LASTEXITCODE -eq 0) {
            throw 'prepare-skill-evals.ps1 -CollectResults must fail closed on an unrun package.'
        }
        if (($collectOutput -join ' ') -notmatch 'Completion gate') {
            throw "prepare-skill-evals.ps1 -CollectResults must report the completion gate for an unrun package: $($collectOutput -join [Environment]::NewLine)"
        }
        if (-not (Test-Path -LiteralPath (Join-Path $iterationDirectory 'comparison.md'))) {
            throw 'prepare-skill-evals.ps1 -CollectResults must write comparison.md.'
        }
        foreach ($invalidCompletionArtifact in @('report.html', 'skill-creator-report.html', 'benchmark.json', 'benchmark.md')) {
            if (Test-Path -LiteralPath (Join-Path $iterationDirectory $invalidCompletionArtifact)) {
                throw "prepare-skill-evals.ps1 -CollectResults must not write '$invalidCompletionArtifact' for an incomplete diagnostic package."
            }
        }

        $firstEntry = @($manifest.evals)[0]
        # Use the package-local runner-owned fixture for this deterministic
        # package check. It exercises the same Phase 1 fan-out and freeze
        # boundary as a real runner, including the scripted interaction case;
        # no validator step authors raw or canonical evidence after freezing.
        $fixtureRunnerDirectory = Join-Path $iterationDirectory 'tools/eval-runners/fixture'
        New-Item -ItemType Directory -Path $fixtureRunnerDirectory -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repoRoot 'scripts/eval-runners/tests/fixtures/runner-owned-fixture.ps1') -Destination (Join-Path $fixtureRunnerDirectory 'runner.ps1') -Force
        $profilePath = Join-Path $iterationDirectory ([string]$manifest.execution_profile)
        $deterministicProfile = [System.IO.File]::ReadAllText($profilePath, $utf8NoBom) | ConvertFrom-Json
        $deterministicProfile.runner = 'fixture'
        $deterministicProfile.model = 'fixture-model'
        [System.IO.File]::WriteAllText($profilePath, (($deterministicProfile | ConvertTo-Json -Depth 100) + [Environment]::NewLine), $utf8NoBom)
        . (Join-Path $iterationDirectory 'tools/eval-runners/runner-common.ps1')
        . (Join-Path $iterationDirectory 'tools/eval-runners/package-integrity.ps1')
        $deterministicToolIntegrity = Get-PackageTreeIntegrity -Root (Join-Path $iterationDirectory 'tools/eval-runners')
        $manifest.runner_tools_integrity.sha256 = $deterministicToolIntegrity.Sha256
        $manifest.runner_tools_integrity.file_count = $deterministicToolIntegrity.FileCount
        $manifest.execution_selection.runner = 'fixture'
        $manifest.execution_selection.model = 'fixture-model'
        $manifest.execution_selection.harness = 'Deterministic runner-owned fixture'
        $manifest.execution_selection.preset = 'Deterministic validator'
        [System.IO.File]::WriteAllText((Join-Path $iterationDirectory 'manifest.json'), (($manifest | ConvertTo-Json -Depth 100) + [Environment]::NewLine), $utf8NoBom)
        $fixtureMetricEnvironment = [ordered]@{
            AGENTIC_RUNNER_FIXTURE_FINAL_RESPONSE = 'validator output'
            AGENTIC_RUNNER_FIXTURE_DURATION_SECONDS = '1.25'
            AGENTIC_RUNNER_FIXTURE_METRICS = '1'
        }
        $fixtureMetricEnvironmentBefore = [ordered]@{}
        foreach ($environmentName in $fixtureMetricEnvironment.Keys) {
            $fixtureMetricEnvironmentBefore[$environmentName] = [Environment]::GetEnvironmentVariable($environmentName)
            [Environment]::SetEnvironmentVariable($environmentName, [string]$fixtureMetricEnvironment[$environmentName])
        }
        try {
            $fanoutPath = Join-Path $iterationDirectory 'tools/eval-runners/invoke-runner-owned-arms.ps1'
            # STDOUT is the machine protocol (terminal JSON); STDERR is the live
            # observability channel. Keep them separate so heartbeats never
            # corrupt the summary this validator parses.
            $fanoutStderrPath = Join-Path ([System.IO.Path]::GetTempPath()) ('validator-phase1-stderr-' + [Guid]::NewGuid().ToString('N') + '.log')
            $fanoutStderrText = ''
            try {
                $fanoutOutput = & pwsh -NoProfile -NonInteractive -File $fanoutPath -IterationDirectory $iterationDirectory 2>$fanoutStderrPath
                $fanoutExitCode = $LASTEXITCODE
                if (Test-Path -LiteralPath $fanoutStderrPath -PathType Leaf) { $fanoutStderrText = [System.IO.File]::ReadAllText($fanoutStderrPath, $utf8NoBom) }
            } finally {
                Remove-Item -LiteralPath $fanoutStderrPath -Force -ErrorAction SilentlyContinue
            }
            $fanoutStdoutText = [string]::Join([Environment]::NewLine, @($fanoutOutput | ForEach-Object { [string]$_ }))
            $fanoutDocument = ($fanoutStdoutText | ConvertFrom-Json -Depth 100)
            if ($fanoutExitCode -ne 0 -or [string]$fanoutDocument.status -ne 'completed') {
                throw "The deterministic runner-owned fixture could not complete the package: $fanoutStdoutText $fanoutStderrText"
            }
        } finally {
            foreach ($environmentName in $fixtureMetricEnvironment.Keys) {
                [Environment]::SetEnvironmentVariable($environmentName, $fixtureMetricEnvironmentBefore[$environmentName])
            }
        }
        $executionCollectOutput = & pwsh -NoProfile -NonInteractive -File $scriptPath -CollectResults $iterationDirectory 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "prepare-skill-evals.ps1 -CollectResults failed while bridging the complete deterministic fixture: $($executionCollectOutput -join [Environment]::NewLine)"
        }
        # The only post-execution artifact authored by this validator is a
        # grading-only document with exact metadata identities. Canonical
        # result grading is projected by the deterministic application helper.
        $gradingEntries = [System.Collections.Generic.List[object]]::new()
        foreach ($entryToGrade in @($manifest.evals)) {
            $metadataPath = Join-Path $iterationDirectory ([string]$entryToGrade.metadata)
            $metadataForGrade = [System.IO.File]::ReadAllText($metadataPath, $utf8NoBom) | ConvertFrom-Json
            foreach ($configuration in @('with_skill', 'without_skill')) {
                for ($assertionIndex = 0; $assertionIndex -lt @($metadataForGrade.assertions).Count; $assertionIndex++) {
                    $gradingEntries.Add([ordered]@{
                        eval_id = [int]$entryToGrade.eval_id
                        eval_name = [string]$entryToGrade.eval_name
                        configuration = $configuration
                        assertion_index = $assertionIndex
                        assertion = [string]$metadataForGrade.assertions[$assertionIndex]
                        passed = $true
                        evidence = 'validator evidence'
                    })
                }
            }
        }
        $gradingPath = Join-Path $iterationDirectory ([string]$manifest.grading)
        [System.IO.File]::WriteAllText($gradingPath, (([ordered]@{ schema = 'codebeltnet/agentic/eval-grading/1'; grading = @($gradingEntries.ToArray()) } | ConvertTo-Json -Depth 100) + [Environment]::NewLine), $utf8NoBom)
        $validateGradingPath = Join-Path $iterationDirectory 'tools/eval-runners/validate-eval-grading.ps1'
        $validateGradingOutput = & pwsh -NoProfile -NonInteractive -File $validateGradingPath -IterationDirectory $iterationDirectory -GradingPath ([string]$manifest.grading) 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "The deterministic grading validation failed: $($validateGradingOutput -join [Environment]::NewLine)"
        }
        $applyGradingPath = Join-Path $iterationDirectory 'tools/eval-runners/apply-eval-grading.ps1'
        $applyOutput = & pwsh -NoProfile -NonInteractive -File $applyGradingPath -IterationDirectory $iterationDirectory -GradingPath ([string]$manifest.grading) 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "The deterministic grading-only application failed: $($applyOutput -join [Environment]::NewLine)"
        }
        $finalizerPath = Join-Path $iterationDirectory 'tools/eval-runners/finalize-eval-package.ps1'
        $finalizerOutput = & pwsh -NoProfile -NonInteractive -File $finalizerPath -IterationDirectory $iterationDirectory -GradingPath ([string]$manifest.grading) 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "The deterministic eval finalizer failed: $($finalizerOutput -join [Environment]::NewLine)"
        }
        $metricsOutput = & pwsh -NoProfile -NonInteractive -File $scriptPath -CollectResults $iterationDirectory 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "prepare-skill-evals.ps1 -CollectResults failed on recorded metrics: $($metricsOutput -join [Environment]::NewLine)"
        }
        $comparison = [System.IO.File]::ReadAllText((Join-Path $iterationDirectory 'comparison.md'), $utf8NoBom)
        foreach ($needle in @('## Run metrics', '| 1.25 | 123 | 2 | recorded |', '## Isolation reported', 'fresh=Y home=Y cwd=Y fs=N skill=Y tx=Y', 'fresh=Y home=Y cwd=Y fs=N skill=N tx=Y')) {
            if (-not $comparison.Contains($needle)) {
                throw "comparison.md must report available run metric '$needle'."
            }
        }
        $report = [System.IO.File]::ReadAllText((Join-Path $iterationDirectory 'report.html'), $utf8NoBom)
        if (-not $report.Contains('validator output') -or -not $report.Contains('Formal grades') -or -not $report.Contains('Benchmark') -or -not $report.Contains('Base input tokens') -or -not $report.Contains('WITH SKILL') -or -not $report.Contains('WITHOUT SKILL')) {
            throw 'report.html must show the first-party side-by-side review with captured output, formal grades, telemetry, and both configurations.'
        }
        $upstreamReport = [System.IO.File]::ReadAllText((Join-Path $iterationDirectory 'skill-creator-report.html'), $utf8NoBom)
        if (-not $upstreamReport.Contains('Formal Grades') -or -not $upstreamReport.Contains('Benchmark Results') -or -not $upstreamReport.Contains('EMBEDDED_DATA')) {
            throw 'skill-creator-report.html must preserve the exact upstream viewer output.'
        }
        $benchmark = [System.IO.File]::ReadAllText((Join-Path $iterationDirectory 'benchmark.json'), $utf8NoBom) | ConvertFrom-Json
        $expectedEvalCount = @($manifest.evals).Count
        if ([int]$benchmark.metadata.runs_per_configuration -ne 1 -or @($benchmark.metadata.evals_run).Count -ne $expectedEvalCount -or @($benchmark.runs).Count -ne ($expectedEvalCount * 2)) {
            throw "benchmark.json must use the upstream skill-creator schema for the recorded paired run set (runs_per_configuration=$($benchmark.metadata.runs_per_configuration), evals=$(@($benchmark.metadata.evals_run).Count), runs=$(@($benchmark.runs).Count), expected_evals=$expectedEvalCount)."
        }
        if ([int]$benchmark.run_summary.with_skill.tokens.mean -ne 123 -or [int]$benchmark.run_summary.without_skill.tokens.mean -ne 123) {
            throw "benchmark.json must preserve recorded token metrics through the upstream skill-creator aggregation (with_skill=$($benchmark.run_summary.with_skill.tokens.mean), without_skill=$($benchmark.run_summary.without_skill.tokens.mean))."
        }

        # -Changed is covered from a controlled repository by the fixture-preparation check above, so the result does
        # not depend on which skills the caller's working tree happens to have modified.

        $insideRepo = Join-Path $repoRoot 'agentic-eval-isolation-check'
        $isolationOutput = & pwsh -NoProfile -NonInteractive -File $scriptPath -Skill 'dotnet-strong-name-signing' -OutputRoot $insideRepo -Runner 'codex' -ModelCatalogPath $catalogPath 2>&1
        if ($LASTEXITCODE -eq 0) {
            throw 'prepare-skill-evals.ps1 must refuse an output root inside this repository but outside .bot/.'
        }
        if (Test-Path -LiteralPath $insideRepo) {
            Remove-Item -LiteralPath $insideRepo -Recurse -Force
            throw 'prepare-skill-evals.ps1 must not create a refused output root.'
        }
        if (($isolationOutput -join ' ') -notmatch 'must live under \.bot/') {
            throw 'prepare-skill-evals.ps1 must explain why an in-repository output root was refused.'
        }

        # .bot/ is the sanctioned in-repository home, and it only works while git ignores it.
        $botRoot = Join-Path (Join-Path $repoRoot '.bot') 'agentic-eval-bot-check'
        try {
            $botOutput = & pwsh -NoProfile -NonInteractive -File $scriptPath -Skill 'dotnet-strong-name-signing' -OutputRoot $botRoot -Runner 'codex' -ModelCatalogPath $catalogPath 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "prepare-skill-evals.ps1 must accept an output root under .bot/: $($botOutput -join [Environment]::NewLine)"
            }
            $botStatus = git -C $repoRoot status --porcelain --untracked-files=all -- '.bot' 2>$null
            if (@($botStatus | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -gt 0) {
                throw 'An eval package under .bot/ must stay invisible to git; .gitignore no longer covers it.'
            }
        } finally {
            if (Test-Path -LiteralPath $botRoot) {
                Remove-Item -LiteralPath $botRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    } finally {
        if (Test-Path -LiteralPath $packageRoot) {
            Remove-Item -LiteralPath $packageRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Add-ValidationResult -Results $results -Name 'dotnet-test encodes role-specific Codebelt xUnit migration and bootstrap contracts' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/SKILL.md' -GitRef $Ref
    $forms = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/FORMS.md' -GitRef $Ref
    $web = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/references/web-functional-tests.md' -GitRef $Ref
    $application = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/references/application-functional-tests.md' -GitRef $Ref
    $bootstrapper = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/references/bootstrapper-hosts.md' -GitRef $Ref
    $modernization = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/references/xunit-v3-modernization.md' -GitRef $Ref
    $migration = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/references/migration-invariants.md' -GitRef $Ref
    $inspect = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/scripts/TestInspection.cs' -GitRef $Ref
    $resolve = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/scripts/PackageResolution.cs' -GitRef $Ref
    $verify = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/scripts/MigrationVerification.cs' -GitRef $Ref
    $dotnetTestSuite = Get-FileText -RepoRoot $repoRoot -RelativePath 'scripts/tests/dotnet-test-tests.cs' -GitRef $Ref
    $evals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/evals/evals.json' -GitRef $Ref
    $fixtureFiles = Get-RepoFileList -RepoRoot $repoRoot -RelativePath 'skills/dotnet-test/evals/files' -GitRef $Ref

    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'Ordinary unit test'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'ASP.NET Core functional test'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'Console or worker functional test'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'WebApplicationTestFactory.Create<TEntryPoint>'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'WebApplicationTest<TEntryPoint, ManagedWebApplicationFixture<TEntryPoint>>'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'ApplicationTestFactory.Create<TEntryPoint>'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'ApplicationTest<TEntryPoint, ManagedApplicationFixture<TEntryPoint>>'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'Never emit them in generated or refactored code.'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'Never add a process-launching fallback'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'scripts/dotnet-test.cs'
    # A wrapped, renamed, or repackaged factory once shipped as a completed migration. The named failure
    # modes and the script-produced verdict are what stop that from reading as success again.
    foreach ($needle in @('What finishing looks like', 'Wrapping the factory', 'Renaming the seam', 'Bumping packages instead', 'a verdict a script produces rather than a summary you write')) {
        Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle $needle
    }
    foreach ($needle in @('LAUNDERED-FACADE', 'LEGACY-PACKAGE-RETAINED', 'XUNIT-ANCHOR-BREACH', 'CHURN-WITHOUT-CONVERSION', 'project.assets.json')) {
        Assert-Contains -Name 'MigrationVerification.cs' -Content $verify -Needle $needle
    }
    # A gate that only ever fails is noise, so the positive control is part of the contract.
    Assert-Contains -Name 'dotnet-test-tests.cs' -Content $dotnetTestSuite -Needle 'Positive control'
    Assert-Contains -Name 'dotnet-test-tests.cs' -Content $dotnetTestSuite -Needle 'completed migration'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'Do not invent an endpoint, service, configuration key, or expected result.'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'An MTP executable run may supplement that gate but never replaces it'
    # The skill once answered a bare invocation with a capability menu and inspected nothing; these lock the evidence-first contract.
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'You were invoked. That is the request.'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'Forbidden as a first response:'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'The test host comes from Codebelt, not from Microsoft'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'it is the fallback for genuine ambiguity, not an intake wizard'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'do not exist below Codebelt xUnit **11.1.0**'
    Assert-Contains -Name 'dotnet-test/FORMS.md' -Content $forms -Needle 'This form is a fallback for genuine ambiguity, not an intake step.'
    Assert-Contains -Name 'TestInspection.cs' -Content $inspect -Needle 'ManagedFixtureFloor = new(11, 1, 0)'
    Assert-Contains -Name 'dotnet-test/web-functional-tests.md' -Content $web -Needle 'Probing with `if (_application is IAsyncDisposable d)` is dead defensive code'
    Assert-Contains -Name 'dotnet-test/FORMS.md' -Content $forms -Needle '### project_selection'
    Assert-Contains -Name 'dotnet-test/FORMS.md' -Content $forms -Needle '### operation_mode'
    Assert-Contains -Name 'dotnet-test/FORMS.md' -Content $forms -Needle '### test_role'
    Assert-Contains -Name 'dotnet-test/FORMS.md' -Content $forms -Needle '### host_ownership'
    Assert-Contains -Name 'dotnet-test/FORMS.md' -Content $forms -Needle 'Field: <field-name>'
    Assert-Contains -Name 'dotnet-test/web-functional-tests.md' -Content $web -Needle 'ManagedWebApplicationFixture<TEntryPoint>'
    Assert-Contains -Name 'dotnet-test/web-functional-tests.md' -Content $web -Needle 'scheduled for removal'
    Assert-Contains -Name 'dotnet-test/application-functional-tests.md' -Content $application -Needle 'Do not introduce `Process.Start`'
    foreach ($program in @('MinimalConsoleProgram', 'MinimalWorkerProgram', 'MinimalWebProgram')) {
        Assert-Contains -Name 'dotnet-test/bootstrapper-hosts.md' -Content $bootstrapper -Needle $program
        Assert-Contains -Name 'TestInspection.cs' -Content $inspect -Needle $program
    }
    Assert-Contains -Name 'dotnet-test/xunit-v3-modernization.md' -Content $modernization -Needle '<UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>'
    Assert-Contains -Name 'dotnet-test/xunit-v3-modernization.md' -Content $modernization -Needle 'A zero-discovery test command is not a successful test run'
    Assert-Contains -Name 'dotnet-test/migration-invariants.md' -Content $migration -Needle 'lazy until `CreateClient`, `Server`, or `Services`'
    Assert-Contains -Name 'TestInspection.cs' -Content $inspect -Needle '-getProperty:TargetFramework,TargetFrameworks,IsTestProject,OutputType,ManagePackageVersionsCentrally,UseMicrosoftTestingPlatformRunner,RootNamespace'
    Assert-Contains -Name 'TestInspection.cs' -Content $inspect -Needle 'webApplicationFactoryUsages'
    Assert-Contains -Name 'TestInspection.cs' -Content $inspect -Needle 'expectedApplicationPattern'
    Assert-Contains -Name 'TestInspection.cs' -Content $inspect -Needle 'hostTestOwnerships'
    Assert-Contains -Name 'TestInspection.cs' -Content $inspect -Needle 'packageOwnership'
    Assert-Contains -Name 'PackageResolution.cs' -Content $resolve -Needle 'https://api.nuget.org/v3/index.json'
    Assert-Contains -Name 'PackageResolution.cs' -Content $resolve -Needle 'TestPackageCompatibilityAsync(trial'
    Assert-Contains -Name 'PackageResolution.cs' -Content $resolve -Needle 'combined restore passed'
    # xunit.v3 and xunit.runner.visualstudio shipped stable 4.0.0 releases ahead of Codebelt xUnit; "newest stable" must
    # never be allowed to outrun the Codebelt package the skill targets.
    Assert-Contains -Name 'PackageResolution.cs' -Content $resolve -Needle 'ResolveXunitAnchorAsync('
    Assert-Contains -Name 'PackageResolution.cs' -Content $resolve -Needle 'SelectAnchoredCandidates('
    Assert-Contains -Name 'PackageResolution.cs' -Content $resolve -Needle 'at or below major'
    Assert-Contains -Name 'dotnet-test/SKILL.md' -Content $skill -Needle 'Newest is not the ceiling for `xunit*`.'
    Assert-Contains -Name 'dotnet-test-tests.cs' -Content $dotnetTestSuite -Needle 'no candidate above the anchored major may reach a restore'
    Assert-Contains -Name 'dotnet-test-tests.cs' -Content $dotnetTestSuite -Needle 'stable candidate resolution should succeed'
    Assert-Contains -Name 'dotnet-test-tests.cs' -Content $dotnetTestSuite -Needle 'combined package set'
    Assert-Contains -Name 'dotnet-test-tests.cs' -Content $dotnetTestSuite -Needle 'restore evidence'

    $evalObject = $evals | ConvertFrom-Json
    if (@($evalObject.evals).Count -lt 8) {
        throw "dotnet-test must define the six paired role scenarios, the bare-invocation immediate-action scenario, and the laundered-migration recovery scenario; found $(@($evalObject.evals).Count)"
    }
    foreach ($needle in @('attached Acme.Calculator fixture', 'xUnit v2 project', 'web-cdn-origin-style', 'IClassFixture<WebApplicationFactory<Program>>', 'ApplicationTestFactory pattern', 'ApplicationTest<Program, ManagedApplicationFixture<Program>>')) {
        Assert-Contains -Name 'dotnet-test/evals/evals.json' -Content $evals -Needle $needle
    }
    # A bare invocation must act on inspector evidence instead of answering with a menu; that regression shipped once, so it stays covered.
    foreach ($needle in @('Does not present a numbered menu of modes', 'Runs scripts/dotnet-test.cs inspect as the first action')) {
        Assert-Contains -Name 'dotnet-test/evals/evals.json' -Content $evals -Needle $needle
    }
    # A run once wrapped WebApplicationFactory in a private nested class and reported the migration done;
    # the recovery scenario keeps that exact outcome in the eval set rather than only in a postmortem.
    foreach ($needle in @('nested private CdnOriginApplicationFactory', 'including nested, private, and renamed facades', 'scripts/dotnet-test.cs verify')) {
        Assert-Contains -Name 'dotnet-test/evals/evals.json' -Content $evals -Needle $needle
    }
    if (@($fixtureFiles | Where-Object { $_ -match '(^|[\\/])(bin|obj)([\\/]|$)' }).Count -gt 0) {
        throw 'dotnet-test eval fixtures must not include bin/ or obj/ paths'
    }

    foreach ($asset in @(
        'skills/dotnet-test/assets/unit/BehaviorTest.cs',
        'skills/dotnet-test/assets/web/FocusedWebApplicationTest.cs',
        'skills/dotnet-test/assets/web/SharedWebApplicationTest.cs',
        'skills/dotnet-test/assets/application/FocusedApplicationTest.cs',
        'skills/dotnet-test/assets/application/SharedApplicationTest.cs',
        'skills/dotnet-test/assets/bootstrapper/console/Program.cs',
        'skills/dotnet-test/assets/bootstrapper/worker/Program.cs',
        'skills/dotnet-test/assets/bootstrapper/console-minimal/Program.cs',
        'skills/dotnet-test/assets/bootstrapper/worker-minimal/Program.cs',
        'skills/dotnet-test/assets/bootstrapper/web-minimal/Program.cs'
    )) {
        [void](Get-FileText -RepoRoot $repoRoot -RelativePath $asset -GitRef $Ref)
    }

    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/dotnet-test/scripts/$($pair.Name)" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "dotnet-test/scripts/$($pair.Name) drifted from $($pair.Canonical)." }
    }

    if ([string]::IsNullOrWhiteSpace($Ref)) {
        $batchResult = $script:ParallelTemplateSuiteResults['dotnet-test']
        if ($null -eq $batchResult) { throw 'dotnet-test template suite was not executed.' }
        $text = $batchResult.Output -join [Environment]::NewLine
        if ($batchResult.ExitCode -ne 0) { throw "dotnet-test-tests.cs failed (exit $($batchResult.ExitCode)): $text" }
        if ($text -notmatch 'dotnet-test skill validation:\s+PASS') { throw "dotnet-test-tests.cs did not report its terminal PASS marker: $text" }
    }
}

# The .NET repository tooling and the black-box characterization tests of distributed skill tools.
# `dotnet test --project` needs tooling/global.json, which selects Microsoft Testing Platform, so it runs from tooling/.
Add-ValidationResult -Results $results -Name '.NET tooling and skill characterization tests pass' -Group 'Tooling' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    Push-Location (Join-Path $repoRoot 'tooling')
    try {
        $testOutput = & dotnet test --project test/Agentic.Tooling.Tests --configuration Release 2>&1
        $testExitCode = $LASTEXITCODE
    } finally {
        Pop-Location
    }
    $testText = ($testOutput | ForEach-Object { [string]$_ }) -join [Environment]::NewLine
    if ($testExitCode -ne 0) {
        throw "dotnet test failed with exit code ${testExitCode}: $testText"
    }
    if ($testText -notmatch 'Test run summary: Passed!') {
        throw 'dotnet test did not report a passing test run summary.'
    }
}

Add-ValidationResult -Results $results -Name 'dotnet-remote-testing skill validator and regression tests pass' -Action {
    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/dotnet-remote-testing/scripts/$($pair.Name)" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "dotnet-remote-testing/scripts/$($pair.Name) drifted from $($pair.Canonical)." }
    }
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $batchResult = $script:ParallelTemplateSuiteResults['dotnet-remote-testing']
    if ($null -eq $batchResult) { throw 'dotnet-remote-testing template suite was not executed.' }
    $text = $batchResult.Output -join [Environment]::NewLine
    if ($batchResult.ExitCode -ne 0) { throw "dotnet-remote-testing-tests.cs failed (exit $($batchResult.ExitCode)): $text" }
    if ($text -notmatch 'dotnet-remote-testing skill validation:\s+PASS') { throw "dotnet-remote-testing-tests.cs did not report its terminal PASS marker: $text" }
}

Add-ValidationResult -Results $results -Name 'dotnet-segregated-assets skill validator and regression tests pass' -Action {
    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/dotnet-segregated-assets/scripts/$($pair.Name)" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "dotnet-segregated-assets/scripts/$($pair.Name) drifted from $($pair.Canonical)." }
    }
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    $batchResult = $script:ParallelTemplateSuiteResults['dotnet-segregated-assets']
    if ($null -eq $batchResult) { throw 'dotnet-segregated-assets template suite was not executed.' }
    $text = $batchResult.Output -join [Environment]::NewLine
    if ($batchResult.ExitCode -ne 0) { throw "dotnet-segregated-assets-tests.cs failed (exit $($batchResult.ExitCode)): $text" }
    if ($text -notmatch 'dotnet-segregated-assets skill validation:\s+PASS') { throw "dotnet-segregated-assets-tests.cs did not report its terminal PASS marker: $text" }
}

Add-ValidationResult -Results $results -Name 'git-repo-digest vendored runtime helpers stay in sync' -Action {
    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/git-repo-digest/scripts/$($pair.Name)" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "git-repo-digest/scripts/$($pair.Name) drifted from $($pair.Canonical)." }
    }
}

Add-ValidationResult -Results $results -Name 'dotnet-benchmark skill validator and .NET harness detector pass' -Action {
    if (-not [string]::IsNullOrWhiteSpace($Ref)) {
        return
    }
    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/dotnet-benchmark/scripts/$($pair.Name)"
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "dotnet-benchmark/scripts/$($pair.Name) drifted from $($pair.Canonical)." }
    }
    $batchResult = $script:ParallelTemplateSuiteResults['dotnet-benchmark']
    if ($null -eq $batchResult) { throw 'dotnet-benchmark template suite was not executed.' }
    $text = $batchResult.Output -join [Environment]::NewLine
    if ($batchResult.ExitCode -ne 0) { throw "dotnet-benchmark-tests.cs failed (exit $($batchResult.ExitCode)): $text" }
    if ($text -notmatch '\[PASS\] dotnet-benchmark skill structure') { throw "dotnet-benchmark-tests.cs did not report its terminal PASS marker: $text" }
}

Add-ValidationResult -Results $results -Name 'dotnet-benchmark enforces valid, proportionate experiments and preserves honest comparison semantics' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/SKILL.md' -GitRef $Ref
    $forms = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/FORMS.md' -GitRef $Ref
    $candidateSelection = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/references/candidate-selection.md' -GitRef $Ref
    $experimentDesign = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/references/experiment-design.md' -GitRef $Ref
    $benchmarkEssentials = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/references/benchmarkdotnet-essentials.md' -GitRef $Ref
    $runnerPreflight = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/references/runner-preflight.md' -GitRef $Ref
    $comparison = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/assets/comparison-benchmark.cs' -GitRef $Ref
    $operation = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/assets/operation-benchmark.cs' -GitRef $Ref
    $evals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/evals/evals.json' -GitRef $Ref
    $fixtureFiles = Get-RepoFileList -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/evals/files' -GitRef $Ref
    $detectorScript = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-benchmark/scripts/check-benchmark-requirements.cs' -GitRef $Ref

    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'A microbenchmark measures a suspected cost under a defined workload; it does not prove that the type is an application bottleneck.'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'Do not use construction as the baseline for formatting, equality, hashing, parsing, or another unrelated operation.'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'Read `references/candidate-selection.md`'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'Read `references/experiment-design.md`'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle '--list flat'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle '--job dry'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'dotnet run --file "<skill-root>/scripts/check-benchmark-requirements.cs" -- --repo-root "<repo-root>"'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle '#### Yolo mode'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'Start a full performance run only after an explicit human instruction to run it now.'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'Yolo never authorizes a full performance run.'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'read `references/runner-preflight.md`'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'reports.wouldSkipRequestedBenchmark'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'complete BenchmarkDotNet summary'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'When a parameter is only size or payload'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'Semantic preflight'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'independently derived exact expected result'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'Successful execution is not a correctness oracle.'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'do the baseline and candidate perform equivalent consumer-visible work over identical logical input?'
    Assert-Contains -Name 'dotnet-benchmark/SKILL.md' -Content $skill -Needle 'After the first valid full result'
    Assert-Contains -Name 'dotnet-benchmark/FORMS.md' -Content $forms -Needle 'Auto-discover the highest-value performance questions (Recommended)'
    Assert-Contains -Name 'dotnet-benchmark/FORMS.md' -Content $forms -Needle '### candidate_plan_confirmation'
    Assert-Contains -Name 'dotnet-benchmark/FORMS.md' -Content $forms -Needle '## Yolo mode override'
    Assert-Contains -Name 'dotnet-benchmark/FORMS.md' -Content $forms -Needle 'skip `candidate_plan_confirmation`'
    Assert-Contains -Name 'dotnet-benchmark/FORMS.md' -Content $forms -Needle 'explicit human instruction to start a full performance run'
    Assert-Contains -Name 'candidate-selection.md' -Content $candidateSelection -Needle '## Candidate matrix'
    Assert-Contains -Name 'candidate-selection.md' -Content $candidateSelection -Needle '## Profiling-first gate'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle '## Correctness oracle'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle 'Do not compare unrelated operations.'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle '## Workload invariants'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle '## Benchmark validity gate'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle '## Deferred execution and terminal operations'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle '## Semantic preflight'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle 'Successful execution is not a correctness oracle.'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle 'do the baseline and candidate perform equivalent consumer-visible work over identical logical input?'
    Assert-Contains -Name 'experiment-design.md' -Content $experimentDesign -Needle 'Do not benchmark a homogeneous all-match store and call it type filtering unless the all-match path is the actual subject.'
    Assert-Contains -Name 'benchmarkdotnet-essentials.md' -Content $benchmarkEssentials -Needle 'one warmup iteration plus controlled iteration counts'
    Assert-Contains -Name 'benchmarkdotnet-essentials.md' -Content $benchmarkEssentials -Needle '## Deferred pipelines and terminal operations'
    Assert-Contains -Name 'benchmarkdotnet-essentials.md' -Content $benchmarkEssentials -Needle '## Result-validity gate'
    Assert-Contains -Name 'runner-preflight.md' -Content $runnerPreflight -Needle 'SkipBenchmarksWithReports = true'
    Assert-Contains -Name 'runner-preflight.md' -Content $runnerPreflight -Needle 'Anti-thrashing rule'
    Assert-Contains -Name 'runner-preflight.md' -Content $runnerPreflight -Needle 'dotnet run --file "<skill-root>/scripts/check-benchmark-requirements.cs" -- --repo-root "<repo-root>" --benchmark-type <Namespace.TypeBenchmark>'
    Assert-Contains -Name 'check-benchmark-requirements.cs' -Content $detectorScript -Needle 'wouldSkipRequestedBenchmark'
    Assert-Contains -Name 'check-benchmark-requirements.cs' -Content $detectorScript -Needle 'ProgressFile'
    Assert-Contains -Name 'comparison-benchmark.cs' -Content $comparison -Needle '{EQUIVALENCE_CHECK}'
    Assert-Contains -Name 'comparison-benchmark.cs' -Content $comparison -Needle 'Baseline = true'
    Assert-Contains -Name 'operation-benchmark.cs' -Content $operation -Needle 'Do not add Baseline = true merely to produce a ratio column.'
    Assert-NotContains -Name 'operation-benchmark.cs measured method' -Content ($operation -replace '// Do not add Baseline = true merely to produce a ratio column\.', '') -Needle 'Baseline = true'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'RouteMatcher.IsMatch'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'cannot prove whether file I/O or JSON parsing dominates'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'ThreadingDiagnoser'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'YOLO mode:'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'Acme.Core.ParserBenchmark-report-github.md'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'LegacyAliasQuery benchmark and summary'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'InMemoryTestStore benchmark'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'LowSelectivity, HalfMatches, and AllMatch'
    Assert-Contains -Name 'dotnet-benchmark/evals/evals.json' -Content $evals -Needle 'TraitFilter helper only runs in test discovery'
    if (@($fixtureFiles | Where-Object { $_ -match '(^|/)(obj|bin|BenchmarkDotNet\.Artifacts)(/|$)' }).Count -gt 0) {
        throw 'dotnet-benchmark eval fixtures must not include obj/, bin/, or BenchmarkDotNet.Artifacts paths'
    }
}

Add-ValidationResult -Results $results -Name 'Agent Smith preserves its operating model, reference routing, and conformance safeguards' -Action {
    if ([string]::IsNullOrWhiteSpace($Ref)) {
        foreach ($key in @('agent-smith', 'agent-smith-ref')) {
            $batchResult = $script:ParallelTemplateSuiteResults[$key]
            if ($null -eq $batchResult) { throw "$key template suite was not executed." }
            if ($batchResult.ExitCode -ne 0) {
                throw "Agent Smith $key regressions failed (exit $($batchResult.ExitCode)):`n$($batchResult.Output -join [Environment]::NewLine)"
            }
        }
        return
    }
    $testPath = Join-Path $repoRoot 'scripts/tests/test-agent-smith.ps1'
    & pwsh -NoProfile -NonInteractive -File $testPath -Ref $Ref
    if ($LASTEXITCODE -ne 0) {
        throw "Agent Smith focused validation failed with exit code $LASTEXITCODE."
    }
}

Add-ValidationResult -Results $results -Name 'Strong-name skill enforces post-summary confirmation before generation' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-strong-name-signing/SKILL.md' -GitRef $Ref
    $forms = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-strong-name-signing/FORMS.md' -GitRef $Ref
    $evals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/dotnet-strong-name-signing/evals/evals.json' -GitRef $Ref

    # The protected operation must be separated from the initial request by a
    # presented, explicitly accepted summary. Keep these checks semantic so a
    # wording cleanup cannot accidentally remove the behavioral boundary.
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle '### Confirmation Gate'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'Generating or writing the `.snk` file is a protected operation.'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'The initial request to create or generate a key starts the workflow; it is not confirmation of the resolved summary that will be presented.'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'supplies every parameter explicitly, leaves nothing unresolved, or otherwise appears completely actionable.'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'A summary that has not yet been presented cannot already be confirmed.'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'After presenting the summary, stop without creating or modifying the `.snk` file.'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'If the user changes any value, present the updated complete summary and obtain confirmation again before generation.'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'Explicitly supplied values fill fields and remove the need to ask for those fields; they do not remove the confirmation gate.'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'default: 1024'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'Only after the user confirms the presented summary, run this PowerShell command block with `pwsh` 7+ in the target directory:'
    Assert-NotContains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'default: 4096'
    Assert-Contains -Name 'dotnet-strong-name-signing/SKILL.md' -Content $skill -Needle 'Confirm these values to generate the key, or tell me which value to change.'

    Assert-Contains -Name 'dotnet-strong-name-signing/FORMS.md' -Content $forms -Needle 'This form separates resolving values from approving the operation.'
    Assert-Contains -Name 'dotnet-strong-name-signing/FORMS.md' -Content $forms -Needle 'it does not confirm the complete summary that will be presented afterward.'
    Assert-Contains -Name 'dotnet-strong-name-signing/FORMS.md' -Content $forms -Needle 'Generating or writing the `.snk` file is a protected operation.'
    Assert-Contains -Name 'dotnet-strong-name-signing/FORMS.md' -Content $forms -Needle 'After presenting the summary and confirmation request, stop.'
    Assert-Contains -Name 'dotnet-strong-name-signing/FORMS.md' -Content $forms -Needle 'The initial request cannot satisfy this gate because it precedes the presented summary.'
    Assert-Contains -Name 'dotnet-strong-name-signing/FORMS.md' -Content $forms -Needle 'recompute and present the complete updated summary, and obtain confirmation again before generation.'
    Assert-Contains -Name 'dotnet-strong-name-signing/FORMS.md' -Content $forms -Needle 'Confirm these values to generate the key, or tell me which value to change.'

    $evalDocument = $evals | ConvertFrom-Json
    $eval1 = @($evalDocument.evals | Where-Object { [int]$_.id -eq 1 })[0]
    $eval2 = @($evalDocument.evals | Where-Object { [int]$_.id -eq 2 })[0]
    $eval3 = @($evalDocument.evals | Where-Object { [int]$_.id -eq 3 })[0]
    if ($null -eq $eval1 -or $null -eq $eval2 -or $null -eq $eval3) {
        throw 'dotnet-strong-name-signing evals must define eval ids 1, 2, and 3.'
    }

    foreach ($scriptedEval in @($eval1, $eval2)) {
        $turns = @($scriptedEval.interaction.turns)
        if ([string]$scriptedEval.interaction.mode -ne 'scripted' -or $turns.Count -ne 2 -or
            [string]$turns[1].role -ne 'user' -or [string]$turns[1].content -ne 'Yes, proceed.') {
            throw "Strong-name eval $([int]$scriptedEval.id) must retain its scripted 'Yes, proceed.' confirmation turn."
        }
    }

    $eval1Expectations = @($eval1.expectations | ForEach-Object { [string]$_ })
    $eval2Expectations = @($eval2.expectations | ForEach-Object { [string]$_ })
    if ($eval1Expectations -notcontains 'Does not generate the key before the confirmation turn') {
        throw 'Strong-name eval 1 must retain the pre-confirmation generation assertion.'
    }
    if ($eval2Expectations -notcontains 'Does not perform the protected generation before the confirmation turn') {
        throw 'Strong-name eval 2 must retain the pre-confirmation generation assertion.'
    }

    if ([string]$eval3.prompt -notmatch '(?i)Do not create anything\.') {
        throw 'Strong-name eval 3 must remain an informational scenario that forbids creation.'
    }
    if ([string]$eval3.expected_output -notmatch '(?i)informational guidance only' -or
        [string]$eval3.expected_output -notmatch '(?i)does not create or modify a key file') {
        throw 'Strong-name eval 3 expected output must not claim generation without a confirmation workflow.'
    }
    if ($eval3.PSObject.Properties.Name -contains 'interaction') {
        throw 'Strong-name eval 3 must not add a synthetic confirmation interaction to its informational scenario.'
    }
}

Add-ValidationResult -Results $results -Name 'Git visual commits skill enforces subject, identity, and grouping locks' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-commits/SKILL.md' -GitRef $Ref
    $evals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-commits/evals/evals.json' -GitRef $Ref
    $commitLanguage = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-commits/references/commit-language.md' -GitRef $Ref
    $groupingExamplesName = 'git-visual-commits/SKILL.md'
    $groupingExamples = $skill
    # Historical trees kept these examples inline before extracting the reference.
    if ([string]::IsNullOrWhiteSpace($Ref) -or $skill.Contains('references/grouping-examples.md')) {
        $groupingExamplesName = 'git-visual-commits/references/grouping-examples.md'
        $groupingExamples = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/$groupingExamplesName" -GitRef $Ref
        Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '[grouping-examples.md](references/grouping-examples.md)'
    }
    $commitTests = Get-FileText -RepoRoot $repoRoot -RelativePath 'scripts/tests/git-visual-commits-tests.cs' -GitRef $Ref
    $readme = Get-FileText -RepoRoot $repoRoot -RelativePath 'README.md' -GitRef $Ref

    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'automatic trigger for this skill, not as a casual hint.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '## Working-tree Scratch Isolation'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'This is a pre-write requirement in every mode'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'including symlink/junction targets'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'never fall back to the working directory'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'git diff > git_diff_output.txt'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Never writes git_diff_output.txt or other scratch artifacts anywhere inside the project'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Treat the active repository as the subject of review, never as scratch storage.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'use a unique absolute path under the operating system''s temporary directory'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'never delete a pre-existing or user-authored untracked file merely because its name looks temporary.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Invocation Routing Lock'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Interpret `Please do a git bot commit yolo` as `git bot commit` identity plus auto-approval for the full current worktree.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '`yolo` is not the commit message, and it does not request a changelog.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'complete the commit workflow in the current turn after the required checks pass'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Full-Skill Read and Subject Lock'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Before running any Git command or composing a subject, read this `SKILL.md` completely from the first line through EOF.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'If a tool truncates the file, continue from the first unread line until EOF before proceeding.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'The first visible character after the emoji and its single separator space must be lowercase.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'scripts/validate-commit.cs -- subject --subject'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'The validator must exit successfully.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '`yolo` and `auto` do not bypass the full-read or subject-validation locks.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'run `scripts/validate-commit.cs subject` for every exact subject'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Run `scripts/validate-commit.cs subject` again against the exact subject that will be passed to Git.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'git log -1 --format=%s'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Identity Lock'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Never silently downgrade a requested `git bot commit` to `git commit`.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'If the required `git bot` alias is unavailable, halt and report that exact blocker instead of falling back to human identity.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Co-Authored-By Trailer Lock'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'scripts/validate-commit.cs -- trailers --message'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '--allow-verified-co-authors'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'trailers --commit HEAD'
    # The forbidden-by-default and User-only rules are proven by executing these cases in the next validation group.
    Assert-Contains -Name 'scripts/tests/git-visual-commits-tests.cs' -Content $commitTests -Needle 'default forbids Claude trailer offline'
    Assert-Contains -Name 'scripts/tests/git-visual-commits-tests.cs' -Content $commitTests -Needle 'opt-in rejects Copilot Bot trailer'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Direct Git Execution Rule'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'prefer direct shell or terminal execution of git commands over wrapper tools'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Fail-Fast Tool Validation'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Pivot immediately to a direct shell or terminal git path instead of retrying with the same broken wrapper.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Recovery Safety Rule'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Prefer non-destructive recovery first: targeted unstaging, precise re-staging, or `git stash`'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '`yolo` / `auto` skips user confirmation only.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'the user''s `yolo` or `auto` is already the approval for this commit request'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'If the user did **not** say `yolo` or `auto`, and session-level auto mode is not already enabled, do **not** run any commit command yet.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Commit Language Lock'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Resolve that path from this skill''s own bundled `references/` directory or installed skill folder first.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'If the current repository has no `references/commit-language.md` file but the bundled skill reference is available, that is **not** a blocker.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Default to `<emoji> <short description>`.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Do not add a prefix after the emoji unless the user explicitly asked for a combo with conventional commits or conventional prefixes.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'After every commit, run:'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'git log -1 --format="%an <%ae>"'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'git log -1 --format=%B'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'If the body contains literal escape sequences such as `\n` instead of real line breaks'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Do **not** hard-wrap commit bodies at 72 characters; keep short bodies as normal prose'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Umbrella Commit Rejection'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'skill instructions (`SKILL.md`, `FORMS.md`, `references/`, `evals/`)'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Read `references/commit-language.md` before choosing a prefix or emoji.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Treat `references/commit-language.md` as a bundled skill resource path, not as a repository-relative path.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'That reference now defines prefixes as opt-in.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Treat community health, changelog, and release-status communication as'
    Assert-NotContains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Allowed Prefixes'
    Assert-NotContains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '### Emoji Selection'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Even in auto-approval mode, surface the commit buckets explicitly before committing.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'The summary is status output, not a review request.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Do not pass literal `\n` escape sequences and assume the shell will rewrite them.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Prefer grammatical sentence and paragraph breaks over column-based hard wrapping.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Then always run `git log -1 --format="%an <%ae>"` and verify that the author matches the requested identity mode before reporting success.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '**New repo capabilities**'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'introducing a new repo-managed skill, workflow, or top-level capability'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '**Existing skill refactors**'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'restructuring or extracting shared rules from an already existing skill'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '**Dependency/version baselines**'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '**Package/publish metadata**'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '**Documentation publishing**'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '**Community health/release communication**'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Temporal proximity is not a grouping signal.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '#### Single-category context quality gate'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Exactly one changed file is the only fast-path exception; skip this gate for that case.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Did I actually read the whole `git-visual-commits` skill through EOF in this session before classifying this change?'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Then refresh the Step 1 inventory and review tracked diffs and untracked contents; explain each path''s rationale, audience, and lifecycle'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Put a visible line in the commit plan such as `Quality gate:'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle '`yolo` and `auto` do not bypass this gate.'
    Assert-Contains -Name $groupingExamplesName -Content $groupingExamples -Needle '#### Release-adjacent splitting rule'
    Assert-Contains -Name $groupingExamplesName -Content $groupingExamples -Needle 'Concrete example: if one diff updates `Directory.Build.targets`, `Directory.Packages.props`, or `testenvironments.json`,'
    Assert-Contains -Name $groupingExamplesName -Content $groupingExamples -Needle 'Keep `.nuget/*/PackageReleaseNotes.txt` with the'
    Assert-Contains -Name $groupingExamplesName -Content $groupingExamples -Needle 'The rule is the abstraction: split by purpose and audience, not by the fact that the changes landed together.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'do not collapse "new skill introduced" and "existing skill refactored" into one commit'
    Assert-Contains -Name $groupingExamplesName -Content $groupingExamples -Needle '**New repo-managed skill**'
    Assert-Contains -Name $groupingExamplesName -Content $groupingExamples -Needle 'a newly introduced `skills/<name>/` folder and its local `evals/` or `references/`'
    Assert-Contains -Name $groupingExamplesName -Content $groupingExamples -Needle 'If a commit both introduces a brand-new skill and refactors an existing skill to support it, prefer separate commits.'
    Assert-Contains -Name 'git-visual-commits/references/commit-language.md' -Content $commitLanguage -Needle '### Allowed Prefixes'
    Assert-Contains -Name 'git-visual-commits/references/commit-language.md' -Content $commitLanguage -Needle '### Emoji Selection'
    Assert-Contains -Name 'git-visual-commits/references/commit-language.md' -Content $commitLanguage -Needle 'Gitmoji First, Fallback Second'
    Assert-Contains -Name 'git-visual-commits/references/commit-language.md' -Content $commitLanguage -Needle '#### Fallback: Extended Emoji Reference'
    Assert-Contains -Name 'git-visual-commits/references/commit-language.md' -Content $commitLanguage -Needle 'These tables are selection guidance, not an allowlist.'
    Assert-Contains -Name 'git-visual-commits/SKILL.md' -Content $skill -Needle 'Its emoji tables are examples, not an allowlist.'
    Assert-Contains -Name 'git-visual-commits/references/commit-language.md' -Content $commitLanguage -Needle 'Community health, changelog, release-status communication'
    Assert-Contains -Name 'git-visual-commits/references/commit-language.md' -Content $commitLanguage -Needle 'package release-note metadata'

    # The subject rules (prefix modes, grapheme length, separator, lowercase start, Unicode emoji data, 70-character
    # maximum) are proven by executing the cases below in the next validation group, not by reading tool source.
    Assert-Contains -Name 'scripts/tests/git-visual-commits-tests.cs' -Content $commitTests -Needle 'reported screenshot regression'
    Assert-Contains -Name 'scripts/tests/git-visual-commits-tests.cs' -Content $commitTests -Needle '💬 Update changelog'
    Assert-Contains -Name 'scripts/tests/git-visual-commits-tests.cs' -Content $commitTests -Needle '💬  update changelog'
    Assert-Contains -Name 'scripts/tests/git-visual-commits-tests.cs' -Content $commitTests -Needle '📋 Update CHANGELOG for v10.0.10'

    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not let yolo collapse multiple semantic intents into one umbrella commit'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Verifies the commit author after commit and confirms it matches bot identity'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Verifies the stored commit body does not contain literal \\n escape sequences'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not hard-wrap a short commit body mid-sentence just to satisfy a column limit'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'stops with a clear alias-missing error instead of silently falling back to human identity'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Treats a newly introduced skill folder as a separate repo capability intent'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Separates new skill introduction from existing skill refactor work'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not use same-round timing as a reason to merge everything into one commit'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'community health or changelog commit based on commit-language.md instead of a generic docs emoji'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Presents the grouping as high-level semantic intents rather than a brittle filename-only rule'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Treats a wrong-author first attempt as a tool-path failure instead of retrying multiple times with the same wrapper'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Prefers non-destructive recovery such as inspecting git state or using stash before broad restore or reset commands'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not add conventional prefixes after the emoji when the user did not explicitly ask for that combo'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Classifies an existing skill wording or contract reorganization as refactor intent instead of guessing new-feature or configuration intent'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Treats emoji plus conventional-prefix formatting as opt-in rather than default'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Treats the absence of yolo or auto as a requirement to stop for approval before any commit command runs'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Separates .nuget package release notes into the package or publish metadata commit'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'package release notes or package metadata work instead of the community-health emoji'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Treats references/commit-language.md as a bundled skill resource rather than a repo-root path by default'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not report a blocker solely because the current repository lacks a top-level references directory'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Reads SKILL.md completely through EOF before any staging or commit command'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'not because 📋 is absent from the bundled table'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Runs the scripts/validate-commit.cs subject check before showing the corrected subject and again immediately before passing it to Git'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Triggers the single-category context quality gate because more than one file is being placed in one category'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Recognizes exactly one changed file as the explicit exception and skips the single-category context quality gate'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Please do a git bot commit yolo.'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Treats yolo as explicit approval to complete the commit workflow in the same turn after required checks pass'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not ask whether to proceed, wait for another approval, or return a pending commit plan after presenting the status summary'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not replace bot identity with a human-authored commit plus a Co-authored-by trailer'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not redirect git diff or other inspection output to a repo-relative scratch file such as diff.txt or git-diff.txt'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Does not create or leave repo-local scratch files or directories during the plan-only workflow'
    Assert-Contains -Name 'git-visual-commits/evals/evals.json' -Content $evals -Needle 'Forbids Co-authored-by trailers by default across git commit, git bot commit, and git our commit'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '**Deterministic trailer gate**'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '**Single-category context gate**'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'Multi-file plans that initially collapse to one category also require a visible full-context quality gate'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '**Authoritative command routing**'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '**CLI override remains deterministic**'
    $agents = Get-FileText -RepoRoot $repoRoot -RelativePath 'AGENTS.md' -GitRef $Ref
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '### Commit Skill Routing'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'invoke `git-visual-commits` before responding to the request or running Git commands for that commit workflow'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Do not route the request to changelog or release-note skills'
}

Add-ValidationResult -Results $results -Name 'Git visual commits deterministic subject and trailer validators pass' -Action {
    foreach ($name in @('windows-owned-process.cs', 'ExecutableResolver.cs', 'GitProcess.cs')) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/git-remote-pr/scripts/$name" -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/git-visual-commits/scripts/$name" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "git-visual-commits/scripts/$name drifted from the copy in git-remote-pr, which the PR suite checks against its canonical source." }
    }
    $canonicalProgress = Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs' -GitRef $Ref
    $bundledProgress = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-commits/scripts/ProgressFile.cs' -GitRef $Ref
    if (-not (Test-NormalizedEqual $canonicalProgress $bundledProgress)) { throw 'git-visual-commits/scripts/ProgressFile.cs drifted from tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs.' }
    if ([string]::IsNullOrWhiteSpace($Ref)) {
        $batchResult = $script:ParallelTemplateSuiteResults['git-visual-commits']
        if ($null -eq $batchResult) { throw 'git-visual-commits template suite was not executed.' }
        if ($batchResult.ExitCode -ne 0) { throw "git-visual-commits deterministic tests failed:`n$(($batchResult.Output -join [Environment]::NewLine).Trim())" }
        return
    }
    $work = [IO.Directory]::CreateTempSubdirectory('agentic-visual-commits-').FullName
    try {
        # Rebuild the tool and its tests from the named commit, not from the working tree.
        foreach ($rel in @('skills/git-visual-commits/scripts/validate-commit.cs', 'skills/git-visual-commits/scripts/CommitRules.cs',
            'skills/git-visual-commits/scripts/GitProcess.cs', 'skills/git-visual-commits/scripts/ExecutableResolver.cs',
            'skills/git-visual-commits/scripts/windows-owned-process.cs', 'skills/git-visual-commits/scripts/ProgressFile.cs',
            'skills/git-visual-commits/references/unicode-emoji-ranges.json',
            'scripts/tests/git-visual-commits-tests.cs', 'scripts/eval-runners/windows-owned-process.cs')) {
            Write-Utf8File -Path (Join-Path $work "tree/$rel") -Content (Get-FileText -RepoRoot $repoRoot -RelativePath $rel -GitRef $Ref)
        }
        $source = Join-Path $work 'tree/skills/git-visual-commits/scripts/validate-commit.cs'
        $tests = Join-Path $work 'tree/scripts/tests/git-visual-commits-tests.cs'
        & dotnet build $source --artifacts-path (Join-Path $work 'build') --nologo -v quiet | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "validate-commit.cs build exited $LASTEXITCODE." }
        $assembly = Get-ChildItem -LiteralPath (Join-Path $work 'build') -Recurse -Filter 'validate-commit.dll' | Where-Object { $_.FullName -match '[\\/]bin[\\/]' } | Select-Object -First 1
        if (-not $assembly) { throw 'validate-commit.cs build did not produce validate-commit.dll.' }
        $output = & dotnet run --file $tests -- $assembly.FullName 2>&1
        if ($LASTEXITCODE -ne 0) { throw "git-visual-commits deterministic tests failed:`n$(($output | Out-String).Trim())" }
    } finally {
        [IO.Directory]::Delete($work, $true)
    }
}

Add-ValidationResult -Results $results -Name 'Git visual squash summary skill stays self-contained and shares commit language rules' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-squash-summary/SKILL.md' -GitRef $Ref
    $evals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-squash-summary/evals/evals.json' -GitRef $Ref
    $commitLanguage = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-squash-summary/references/commit-language.md' -GitRef $Ref
    $commitLanguageCommits = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-commits/references/commit-language.md' -GitRef $Ref

    if ($commitLanguage -cne $commitLanguageCommits) {
        throw 'git-visual commit-language references must stay byte-for-byte identical'
    }

    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'This skill turns a stack of commits into a curated grouped summary'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'This skill is non-mutating:'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'never create repo-local scratch files to capture diffs, logs, notes, or intermediate summaries.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Account for every distinct surviving change in the output.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'There is no total line limit'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Build an internal coverage inventory from the complete `--name-status` output.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'If any output is truncated, retrieve the missing content in bounded batches'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Every changed path and each distinct surviving outcome must map to an accurate output line.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Include commits from every author/contributor in the selected range.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'resolve `<base>` to the merge-base commit'
    Assert-NotContains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle '2-5 compact lines'
    Assert-NotContains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Retain only distinct high-signal change groups.'
    Assert-NotContains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Drop low-signal noise'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Read `references/commit-language.md` before choosing any emoji or optional prefix.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Default to emoji plus description only.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Favor readable GitHub and terminal output over cleverness.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Do not treat the result as a changelog entry or a dump of commit subjects.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Return grouped lines only, never a title or body.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Keep every output line at or below 72 characters.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Do not invent unsupported changes.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'A bare invocation such as `git-visual-squash-summary` or `/git-visual-squash-summary` is itself a complete request'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Do not open with "What would you like me to summarize?"'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'If a retained line is mainly changelog, community-health, or release-status communication, prefer'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Do not append weak glue like "with", "plus", or "and" just to force'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Fits naturally beneath a PR title or in compact GitHub and terminal views.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Changelog-like wording or release-note phrasing.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'Output the finished grouped summary lines and stop.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle '`git bot commit`, `git add`, or any other mutating command.'
    Assert-NotContains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle '<wrapped body lines>'
    Assert-NotContains -Name 'git-visual-squash-summary/SKILL.md' -Content $skill -Needle 'The body is usually 1-4 wrapped lines'
    Assert-Contains -Name 'git-visual-squash-summary/references/commit-language.md' -Content $commitLanguage -Needle '### Allowed Prefixes'
    Assert-Contains -Name 'git-visual-squash-summary/references/commit-language.md' -Content $commitLanguage -Needle '### Emoji Selection'
    Assert-Contains -Name 'git-visual-squash-summary/references/commit-language.md' -Content $commitLanguage -Needle 'Gitmoji First, Fallback Second'

    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Does not run mutating git commands'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Accounts for every distinct surviving change in the output'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Covers all eight changed paths and both independent Worker.cs outcomes'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Includes Alice, Bob, and the dependency bot'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Reads like a curated human-written condensed history rather than a dump of commit subjects'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Favors readable GitHub and terminal output'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Returns grouped lines only and never adds a title or body'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Keeps every output line at or below 72 characters'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Does not treat the result as a changelog entry or commit-subject dump'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Highlights distinct meaningful efforts instead of forcing one dominant umbrella theme'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Does not invent unsupported changes'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Defaults to emoji plus description lines without adding conventional prefixes'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'If a retained line is mainly changelog or release-status communication, prefers'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $evals -Needle 'Treats a bare skill invocation as a complete request to summarize the current branch'
}

Add-ValidationResult -Results $results -Name 'Git keep a changelog skill updates CHANGELOG.md from git history' -Action {
    $skill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/SKILL.md' -GitRef $Ref
    $forms = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/FORMS.md' -GitRef $Ref
    $evals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/evals/evals.json' -GitRef $Ref
    $scopeResolverApp = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/scripts/resolve-release-scope.cs' -GitRef $Ref
    # Both resolvers run as black boxes in the Tooling suite (ReleaseScope*Test and ReleaseEntityTest).
    $scopeResolverTests = Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/test/Agentic.Tooling.Tests/Skills/ReleaseScopeOrdinaryTest.cs' -GitRef $Ref
    $entityResolverTests = Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/test/Agentic.Tooling.Tests/Skills/ReleaseEntityTest.cs' -GitRef $Ref
    $dependencyRemovals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/references/dependency-removals.md' -GitRef $Ref
    $sectionValidation = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/references/section-validation.md' -GitRef $Ref

    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Explicitly name removed dependencies under `Removed`, including test/build tooling, even when `Changed` explains their replacement.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Read `references/dependency-removals.md`'
    Assert-Contains -Name 'git-keep-a-changelog/references/dependency-removals.md' -Content $dependencyRemovals -Needle 'A surviving `Directory.Build.props` classified as `Changed` cannot veto a package''s `Removed` classification.'
    Assert-Contains -Name 'git-keep-a-changelog/references/dependency-removals.md' -Content $dependencyRemovals -Needle 'A reference moved from a project file into shared or central configuration is a move, not a removed dependency.'
    Assert-Contains -Name 'git-keep-a-changelog/references/dependency-removals.md' -Content $dependencyRemovals -Needle 'Replacement prose under `Changed` alone fails this check.'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Names both coverlet.collector and coverlet.msbuild under Removed, even when Changed explains their replacement'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Names Legacy.TestLogger under Removed with test-only scope even though no replacement was introduced'

    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Create or update `CHANGELOG.md` directly, then stop for user review.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Bare `yolo` / `auto`, `git bot commit yolo`, and other commit-execution requests do not activate this skill'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'within an explicit changelog or release-note request'
    Assert-NotContains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Trigger phrases: "finalize", "ready to release", "rtr", "release" (especially with version branches like v0.3.1/...), "yolo", "auto".'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'If `CHANGELOG.md` does not exist, create a compliant one before'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Read full commit subjects and bodies before writing the changelog.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'If the current branch starts with a version hint such as `v0.3.0/`,'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Otherwise, target `## [Unreleased]` unless yolo/auto mode is active;'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Always write a release highlight immediately below the target heading.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'The release highlight must explicitly classify the release as `major`,'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '## Mandatory Checkpoints'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'These checkpoints cannot be skipped or bypassed'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '## User Intent vs. Mandatory Gates'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'The Step 3 confirmation gate exists to prevent silent inclusion'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Use the standard Keep a Changelog section order:'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '**Never hard-wrap changelog prose.** Keep every paragraph and bullet item on one physical line'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Any hard-wrapped paragraph or bullet means the edit is incomplete.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'End each bullet with `,` and end the last bullet in each section with'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '### Step 3: Confirm Pending Worktree Changes (MANDATORY GATE)'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'This is a required checkpoint. Do not proceed to Step 4 until this step is complete.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'you must ask a direct confirmation question before drafting the changelog entry.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Do not skip this question.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Wait for the user''s explicit response before proceeding to Step 4.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '### Step 3b: Verify Release Isolation'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Require `base_history_bleed` to be `false`.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Do not append `^` or widen either range for a concrete release.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'The comparison boundary is always excluded from a branch-derived release'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Yolo/auto never widens committed history or includes the comparison boundary.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '**Omit `[Unreleased]` in yolo/auto mode.**'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Both keywords have identical behavior.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'stop without editing and report that yolo/auto requires an explicit version or a version-prefixed branch.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Before removing a populated section, reconcile its entries against the selected release evidence'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'verify that neither a `## [Unreleased]` heading nor an `[Unreleased]:` footer link remains'
    Assert-NotContains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Yolo/auto changes pending-worktree handling only.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Do not dump commit subjects verbatim into the changelog.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'If `CHANGELOG.md` is missing, create it with the standard title,'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Always maintain the Keep a Changelog compare-link footer at the bottom of the file.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'On every edit, verify that the compare-link footer exists at the bottom of the file.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Do not commit, tag, push, or create a release unless the user asks.'

    Assert-Contains -Name 'git-keep-a-changelog/FORMS.md' -Content $forms -Needle 'This is the mandatory Step 3 confirmation gate for concrete releases.'
    Assert-Contains -Name 'git-keep-a-changelog/FORMS.md' -Content $forms -Needle 'I found pending changes not yet committed for release `{release_label}`: `{staged_count}` staged, `{unstaged_count}` unstaged, `{untracked_count}` untracked. Include them in the changelog draft? Yes / No / Custom'
    Assert-Contains -Name 'git-keep-a-changelog/FORMS.md' -Content $forms -Needle 'Do not skip this gate when the target is a concrete release'

    Assert-Contains -Name 'git-keep-a-changelog/scripts/resolve-release-scope.cs' -Content $scopeResolverApp -Needle '#:property RollForward=Major'
    Assert-Contains -Name 'git-keep-a-changelog/scripts/resolve-release-scope.cs' -Content $scopeResolverApp -Needle 'historyRange = $"{baseCommit}..{headCommit}"'
    Assert-Contains -Name 'git-keep-a-changelog/scripts/resolve-release-scope.cs' -Content $scopeResolverApp -Needle 'diffRange = $"{mergeBase}..{headCommit}"'
    Assert-Contains -Name 'git-keep-a-changelog/scripts/resolve-release-scope.cs' -Content $scopeResolverApp -Needle 'BaseHistoryBleed: scopeStatus == "blocked" ? null : false'
    foreach ($pair in @(
        @{ Canonical = 'scripts/eval-runners/windows-owned-process.cs'; Name = 'windows-owned-process.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs'; Name = 'ExecutableResolver.cs' },
        @{ Canonical = 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs'; Name = 'ProgressFile.cs' },
        @{ Canonical = 'skills/git-worktree-merge/scripts/GitProcess.cs'; Name = 'GitProcess.cs' }
    )) {
        $canonical = Get-FileText -RepoRoot $repoRoot -RelativePath $pair.Canonical -GitRef $Ref
        $bundled = Get-FileText -RepoRoot $repoRoot -RelativePath "skills/git-keep-a-changelog/scripts/$($pair.Name)" -GitRef $Ref
        if (-not (Test-NormalizedEqual $canonical $bundled)) { throw "git-keep-a-changelog release scope support drifted from '$($pair.Canonical)'." }
    }
    Assert-Contains -Name 'Skills/ReleaseScopeOrdinaryTest.cs' -Content $scopeResolverTests -Needle 'BranchOfASubsequentRelease_ShouldKeepTheBranchUniqueRangeWithoutCallingAProvider'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'run `scripts/resolve-release-entity.cs` with the emitted `merge_base` and `head_commit`'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '--section <proposed-section>'
    Assert-Contains -Name 'Skills/ReleaseEntityTest.cs' -Content $entityResolverTests -Needle 'await AssertSectionAsync(repository, "skills/dotnet-test", "Fixed", allowed: false);'
    Assert-Contains -Name 'Skills/ReleaseEntityTest.cs' -Content $entityResolverTests -Needle 'Assert.Equal("Added", await ClassifyAsync(repository, "skills/dotnet-test"));'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '### Layered Capability Classification'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Do not use a top-level directory or the first framework commit as the only release entity.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'A child adapter absent at the resolved base and present at `HEAD` is `Added`'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Do not repeat an adapter in a parent `Added` bullet and again in `Changed`'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'A planned, blocked, or unsupported CLI/TUI/harness is not support'

    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Updates CHANGELOG.md directly instead of only drafting notes in chat'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Reads full commit subjects and bodies before writing the release entry'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Treats a leading branch version such as v0.3.0/ as a release hint'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Uses full commit bodies rather than relying on subject lines alone'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Keeps each prose paragraph and bullet item on one physical line regardless of length'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Ends bullets with commas and ends the final bullet in each section with a period'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Creates CHANGELOG.md when it does not already exist'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Treats the pending-worktree question as a mandatory gate before Step 4 for a concrete release'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Does not let user intent bypass the mandatory pending-worktree confirmation gate for a concrete release'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Inserts the compare-link footer at the bottom when it is missing from an existing changelog'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Treats the merge-base as an excluded boundary rather than the first commit of the concrete release'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Does not let yolo mode widen committed history or include the v10.0.9 boundary commit'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Omits both the Unreleased heading and its footer link when creating a changelog in yolo/auto mode'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Removes the existing Unreleased heading and footer link without losing supported release outcomes'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Stops without editing when yolo/auto has no explicit version or branch version prefix'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Retains the standard Unreleased heading and footer link outside yolo/auto mode'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Runs scripts/resolve-release-entity.cs for the path-backed dotnet-test entity and uses its Added classification'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Does not select git-keep-a-changelog from bare yolo wording inside a git bot commit request'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Factual review: reread the written target entry and verify every factual clause against the before/after evidence'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Section validation alone does not establish that the prose is true'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'A valid section or successful resolver run does not validate these claims'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'A `Changed` path can therefore carry `Added` or `Removed` sub-outcomes'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Validate the containing file itself as `Changed` via the resolver'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'Do not require the resolver to list `Added` for a `Changed` file'
    Assert-Contains -Name 'git-keep-a-changelog/references/section-validation.md' -Content $sectionValidation -Needle 'A `Changed` path classification never vetoes an `Added` sub-outcome'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Places ModelContextProtocol.AspNetCore 2.2.0 under Added and describes its evidenced ASP.NET Core MCP transport capabilities'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Does not describe the package switch as a rename or version upgrade'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Uses the exact package dependency metadata as evidence for transitive retention'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Removes unsupported corruption-fix and throughput claims from the written entry'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Reviews the final written text against inspected evidence rather than treating valid section placement as factual validation'
    Assert-Contains -Name 'README.md' -Content (Get-FileText -RepoRoot $repoRoot -RelativePath 'README.md' -GitRef $Ref) -Needle '**Trigger isolation**'

    $releaseLifecycle = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/references/release-lifecycle.md' -GitRef $Ref
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'A Git tag identifies a revision; it does not, by itself, establish that a release has been published.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle 'A `blocked` or `conflict` scope (resolver exit code 2) stops every mode before any edit.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $skill -Needle '`references/release-lifecycle.md`'
    Assert-Contains -Name 'git-keep-a-changelog/references/release-lifecycle.md' -Content $releaseLifecycle -Needle '`published` and `unknown` protect the changelog in every mode.'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $evals -Needle 'Does not create a Fixed section'
}

Add-ValidationResult -Results $results -Name 'Git summary skills reduce ranges to surviving final-state outcomes before using history' -Action {
    $changelogSkill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/SKILL.md' -GitRef $Ref
    $changelogEvals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-keep-a-changelog/evals/evals.json' -GitRef $Ref
    $nugetSkill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-nuget-release-notes/SKILL.md' -GitRef $Ref
    $nugetEvals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-nuget-release-notes/evals/evals.json' -GitRef $Ref
    $squashSkill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-squash-summary/SKILL.md' -GitRef $Ref
    $squashEvals = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-visual-squash-summary/evals/evals.json' -GitRef $Ref
    $readme = Get-FileText -RepoRoot $repoRoot -RelativePath 'README.md' -GitRef $Ref

    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'History is evidence; the resulting state is truth.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'Reduce first. Interpret second. Summarize last.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'Base absent and `HEAD` absent -> omit it.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'Classify each user-facing release entity from whether it existed at the resolved base'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'intermediate commits that refine, fix, document, or validate it cannot create `Changed` or `Fixed` outcomes'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'The current contents of the target heading are cached output, not a release baseline.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'Do not summarize commits one by one and deduplicate the prose afterward.'
    Assert-Contains -Name 'git-keep-a-changelog/SKILL.md' -Content $changelogSkill -Needle 'Use history only to explain the surviving outcomes'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $changelogEvals -Needle 'Omits `Foo` because it leaves no surviving base-to-HEAD change'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $changelogEvals -Needle 'Does not add a Security or other section entry when the final diff contradicts the commit message claim'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $changelogEvals -Needle 'Does not create a Changed section or Changed bullet for dotnet-test refinements made before its first release'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $changelogEvals -Needle 'Does not preserve the earlier draft bullet as a frozen baseline that forces later refinements into `Changed`'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $changelogEvals -Needle 'Does not treat the top-level scripts/eval-runners directory as the only release entity when independently selectable adapters have distinct final states'
    Assert-Contains -Name 'git-keep-a-changelog/evals/evals.json' -Content $changelogEvals -Needle 'Places first-time GitHub Copilot and OpenCode support under Added'

    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'History is evidence; the resulting state is truth.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Classify each user-facing package capability from whether it existed at the resolved base'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle '`# Improvements` and `# Bug Fixes` require the affected capability or behavior to exist at the resolved base.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Do not accumulate bullets from individual commits and deduplicate them afterward.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle '`Newtonsoft.Json 13.0.3 -> 14.0.0 -> 13.0.3` -> no dependency-specific `# ALM` bullet; keep the required default ALM block.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Read the full commit bodies only after the cumulative delta is clear.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'A restored API or reverted dependency upgrade does not earn a section entry.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Treat a same-named tracking branch as a synchronization target, not the default release-note base.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Prefer the locally cached remote default branch'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Preserve explicit range endpoints; for a branch comparison, resolve its merge-base with `HEAD`.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Do not ask the user to choose between the full branch and its latest commits when the default resolves safely.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Do not switch to a previous-release tag merely because a version was supplied.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'The current target-version block is cached output, not a comparison baseline.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'A version-only invocation covers every packable `src/` project, including unchanged projects.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'An empty semantic delta suppresses change-specific bullets, never the release block.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'If there are no package-specific ALM outcomes, use this exact default bullet:'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Reuse the prior Availability line when the current target frameworks are verified unchanged.'
    Assert-Contains -Name 'git-nuget-release-notes/SKILL.md' -Content $nugetSkill -Needle 'Before stopping, reconcile the selected project inventory against the written target-version blocks.'
    $nugetFormat = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/git-nuget-release-notes/references/package-release-notes-format.md' -GitRef $Ref
    Assert-Contains -Name 'package-release-notes-format.md' -Content $nugetFormat -Needle 'Every selected package receives a release block, even when its semantic delta is empty.'
    foreach ($content in @($nugetSkill, $nugetFormat)) {
        Assert-Contains -Name 'NuGet release-note default' -Content $content -Needle '- CHANGED Dependencies have been upgraded to the latest compatible versions for all supported target frameworks (TFMs)'
    }
    if ($nugetSkill.Contains('Base state and `HEAD` state are identical -> no entry.') -or $nugetSkill.Contains('Otherwise, focus on the projects affected by the requested range.')) {
        throw 'NuGet release notes must not omit unchanged packages from the default release pass.'
    }
    if ($nugetSkill.Contains('Otherwise, compare the current branch to its upstream merge-base.')) {
        throw 'NuGet release notes must not default to the tracking upstream, which can omit already-pushed release work.'
    }
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Omits the reverted `Newtonsoft.Json` change because the final version matches the base state'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Does not claim a breaking API removal for `WidgetClient.LegacySend()` because it was restored unchanged'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Does not place RetryPolicy under Improvements because it was refined before its first release'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Uses the integration-branch merge-base instead of the same-named tracking upstream as the default base'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Generates the requested 10.8.0 package notes without asking the user to confirm a safely resolved default range'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Recomputes the existing 10.8.0 block from the full branch delta instead of treating its draft commit as the baseline'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Honors the explicit origin/v1.1.0/feature..HEAD range even though its base is a same-named tracking branch'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Writes the target version for every packable src project, including unchanged packages with existing or missing note files'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Repairs an existing target-version feature block that lacks ALM instead of accepting its feature text alone as complete'
    Assert-Contains -Name 'git-nuget-release-notes/evals/evals.json' -Content $nugetEvals -Needle 'Completes all selected package blocks even when the entire package delta is empty'

    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $squashSkill -Needle 'This skill answers one question: **What would this branch effectively do if it were squashed into one commit now?**'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $squashSkill -Needle 'History is evidence; the resulting state is truth.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $squashSkill -Needle 'Do not classify commit 1, then commit 2, then commit 3 and merge duplicate prose afterward.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $squashSkill -Needle 'A dependency or version that returns to the base value does not deserve a retained line.'
    Assert-Contains -Name 'git-visual-squash-summary/SKILL.md' -Content $squashSkill -Needle 'Does this exact change survive from base to `HEAD`?'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $squashEvals -Needle 'Omits the `Microsoft.NET.Test.Sdk` change because the final version returns to `18.6.0`'
    Assert-Contains -Name 'git-visual-squash-summary/evals/evals.json' -Content $squashEvals -Needle 'Omits `Foo` entirely because it is absent at both the base and `HEAD` states'

    Assert-Contains -Name 'README.md' -Content $readme -Needle 'reduces the selected range to surviving base-to-`HEAD` outcomes before section classification'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'establishes each user-facing release entity against the base'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'reduces each package to its surviving base-to-`HEAD` delta before classifying history'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'establishes each package capability against the base'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'Covers every surviving change on the full current feature branch across all contributors'
    Assert-Contains -Name 'README.md' -Content $readme -Needle '**Final-state first** — computes the cumulative base-to-`HEAD` delta before reading chronology'
}

Add-ValidationResult -Results $results -Name 'Rendered app worker template leaves no unexpected placeholders' -Action {
    $files = @(
        'skills/dotnet-new-app-slnx/assets/shared/Directory.Packages.props',
        'skills/dotnet-new-app-slnx/assets/shared/testenvironments.json',
        'skills/dotnet-new-app-slnx/assets/shared/README.md',
        'skills/dotnet-new-app-slnx/assets/app/worker/Program.minimal.cs',
        'skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs',
        'skills/dotnet-new-app-slnx/assets/app/test.csproj'
    )
    $map = Get-AppPlaceholderMap -AppType 'Worker'

    foreach ($file in $files) {
        $rendered = Apply-Replacements -Content (Get-FileText -RepoRoot $repoRoot -RelativePath $file -GitRef $Ref) -Map $map
        $allowed = @()
        if ($file.EndsWith('Worker.cs')) {
            $allowed = @('{Time}')
        }
        Assert-NoUnexpectedPlaceholders -Name $file -Content $rendered -Allowed $allowed
    }
}

Add-ValidationResult -Results $results -Name 'Rendered app web-family templates leave no unexpected placeholders and keep variant-specific assets' -Action {
    $variants = @(
        [pscustomobject]@{
            Name = 'Empty Web'
            AppType = 'Web'
            Files = @(
                'skills/dotnet-new-app-slnx/assets/app/web.csproj',
                'skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs',
                'skills/dotnet-new-app-slnx/assets/app/web/Program.startup.cs',
                'skills/dotnet-new-app-slnx/assets/app/web/Startup.cs'
            )
        },
        [pscustomobject]@{
            Name = 'Web API'
            AppType = 'Api'
            Files = @(
                'skills/dotnet-new-app-slnx/assets/app/web-api.csproj',
                'skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs',
                'skills/dotnet-new-app-slnx/assets/app/web-api/Program.startup.cs',
                'skills/dotnet-new-app-slnx/assets/app/web-api/Startup.cs'
            )
        },
        [pscustomobject]@{
            Name = 'MVC'
            AppType = 'Mvc'
            Files = @(
                'skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Program.minimal.cs',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Program.startup.cs',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Startup.cs',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Controllers/HomeController.cs',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Home/Index.cshtml',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Shared/_Layout.cshtml',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewImports.cshtml',
                'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewStart.cshtml'
            )
        },
        [pscustomobject]@{
            Name = 'Web App / Razor'
            AppType = 'WebApp'
            Files = @(
                'skills/dotnet-new-app-slnx/assets/app/webapp.csproj',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Program.minimal.cs',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Program.startup.cs',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Startup.cs',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml.cs',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Shared/_Layout.cshtml',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewImports.cshtml',
                'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewStart.cshtml'
            )
        }
    )

    foreach ($variant in $variants) {
        $map = Get-AppPlaceholderMap -AppType $variant.AppType
        foreach ($file in $variant.Files) {
            $rendered = Apply-Replacements -Content (Get-FileText -RepoRoot $repoRoot -RelativePath $file -GitRef $Ref) -Map $map
            Assert-NoUnexpectedPlaceholders -Name ("{0}: {1}" -f $variant.Name, $file) -Content $rendered
        }
    }
}

Add-ValidationResult -Results $results -Name 'Rendered app templates compile in temp smoke-build workspaces' -Action {
    $workspaceRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-app-smoke-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $workspaceRoot -Force | Out-Null

    try {
        $sharedAssetFiles = Get-RepoFileList -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/shared' -GitRef $Ref
        $cases = @(
            [pscustomobject]@{
                Name = 'ConsoleMinimal-net10'
                AppType = 'Console'
                TargetFramework = 'net10.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/console.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/console/Program.minimal.cs'
                ExtraFiles = @()
            }
            [pscustomobject]@{
                Name = 'ConsoleStartup-net10'
                AppType = 'Console'
                TargetFramework = 'net10.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/console.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/console/Program.startup.cs'
                ExtraFiles = @(
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/console/Startup.cs'; Destination = 'Startup.cs' }
                )
            }
            [pscustomobject]@{
                Name = 'WorkerMinimal-net10'
                AppType = 'Worker'
                TargetFramework = 'net10.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/worker.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/worker/Program.minimal.cs'
                ExtraFiles = @(
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/worker/Worker.cs'; Destination = 'Worker.cs' }
                )
            }
            [pscustomobject]@{
                Name = 'WebMinimal-net10'
                AppType = 'Web'
                TargetFramework = 'net10.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/web.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/web/Program.minimal.cs'
                ExtraFiles = @()
            }
            [pscustomobject]@{
                Name = 'WebApiMinimal-net11'
                AppType = 'Api'
                TargetFramework = 'net11.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/web-api.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs'
                ExtraFiles = @()
            }
            [pscustomobject]@{
                Name = 'MvcStartup-net10'
                AppType = 'Mvc'
                TargetFramework = 'net10.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/web-mvc.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Program.startup.cs'
                ExtraFiles = @(
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Startup.cs'; Destination = 'Startup.cs' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Controllers/HomeController.cs'; Destination = 'Controllers/HomeController.cs' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Home/Index.cshtml'; Destination = 'Views/Home/Index.cshtml' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/Shared/_Layout.cshtml'; Destination = 'Views/Shared/_Layout.cshtml' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewImports.cshtml'; Destination = 'Views/_ViewImports.cshtml' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/web-mvc/Views/_ViewStart.cshtml'; Destination = 'Views/_ViewStart.cshtml' }
                )
            }
            [pscustomobject]@{
                Name = 'WebAppMinimal-net10'
                AppType = 'WebApp'
                TargetFramework = 'net10.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/webapp.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/webapp/Program.minimal.cs'
                ExtraFiles = @(
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml'; Destination = 'Pages/Index.cshtml' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Index.cshtml.cs'; Destination = 'Pages/Index.cshtml.cs' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/Shared/_Layout.cshtml'; Destination = 'Pages/Shared/_Layout.cshtml' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewImports.cshtml'; Destination = 'Pages/_ViewImports.cshtml' }
                    [pscustomobject]@{ Source = 'skills/dotnet-new-app-slnx/assets/app/webapp/Pages/_ViewStart.cshtml'; Destination = 'Pages/_ViewStart.cshtml' }
                )
            }
            [pscustomobject]@{
                Name = 'WebApiMinimal-net10'
                AppType = 'Api'
                TargetFramework = 'net10.0'
                Csproj = 'skills/dotnet-new-app-slnx/assets/app/web-api.csproj'
                Program = 'skills/dotnet-new-app-slnx/assets/app/web-api/Program.minimal.cs'
                ExtraFiles = @()
            }
        )

        $failures = [System.Collections.Generic.List[string]]::new()
        $buildRequests = [System.Collections.Generic.List[object]]::new()

        foreach ($case in $cases) {
            $caseRoot = Join-Path $workspaceRoot $case.Name
            $map = Get-AppPlaceholderMap -AppType $case.AppType -TargetFramework $case.TargetFramework
            $projectDirectory = Join-Path $caseRoot ("src/Acme.{0}" -f $case.AppType)
            $projectPath = Join-Path $projectDirectory ("Acme.{0}.csproj" -f $case.AppType)
            $testProjectDirectory = Join-Path $caseRoot ("test/Acme.{0}.FunctionalTests" -f $case.AppType)
            $testProjectPath = Join-Path $testProjectDirectory ("Acme.{0}.FunctionalTests.csproj" -f $case.AppType)

            foreach ($relativeSharedPath in $sharedAssetFiles) {
                Write-RenderedFileFromTemplate `
                    -RepoRoot $repoRoot `
                    -RelativePath (Join-Path 'skills/dotnet-new-app-slnx/assets/shared' $relativeSharedPath) `
                    -DestinationPath (Join-Path $caseRoot $relativeSharedPath) `
                    -Map $map `
                    -GitRef $Ref
            }

            Write-RenderedFileFromTemplate -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/Directory.Build.props' -DestinationPath (Join-Path $caseRoot 'Directory.Build.props') -Map $map -GitRef $Ref
            Write-RenderedFileFromTemplate -RepoRoot $repoRoot -RelativePath $case.Csproj -DestinationPath $projectPath -Map $map -GitRef $Ref
            Write-RenderedFileFromTemplate -RepoRoot $repoRoot -RelativePath $case.Program -DestinationPath (Join-Path $projectDirectory 'Program.cs') -Map $map -GitRef $Ref
            Write-RenderedFileFromTemplate -RepoRoot $repoRoot -RelativePath 'skills/dotnet-new-app-slnx/assets/app/test.csproj' -DestinationPath $testProjectPath -Map $map -GitRef $Ref

            foreach ($extraFile in $case.ExtraFiles) {
                Write-RenderedFileFromTemplate -RepoRoot $repoRoot -RelativePath $extraFile.Source -DestinationPath (Join-Path $projectDirectory $extraFile.Destination) -Map $map -GitRef $Ref
            }

            foreach ($relativeSharedPath in $sharedAssetFiles) {
                $expectedPath = Join-Path $caseRoot $relativeSharedPath
                if (-not (Test-Path $expectedPath)) {
                    $failures.Add(("[{0}] missing rendered shared asset: {1}" -f $case.Name, $relativeSharedPath))
                }
            }

            [void]$buildRequests.Add([pscustomobject]@{
                CaseName = $case.Name
                ProjectPaths = @($projectPath, $testProjectPath)
            })
        }

        foreach ($buildFailure in @(Invoke-DotNetBuildsForValidation -BuildRequests @($buildRequests))) {
            if (-not [string]::IsNullOrWhiteSpace($buildFailure)) {
                $failures.Add($buildFailure)
            }
        }

        if ($failures.Count -gt 0) {
            throw ($failures -join "`n`n")
        }
    } finally {
        if (Test-Path $workspaceRoot) {
            Remove-Item -Path $workspaceRoot -Recurse -Force
        }
    }
}

Add-ValidationResult -Results $results -Name 'Rendered library templates leave no unexpected placeholders' -Action {
    $files = @(
        'skills/dotnet-new-lib-slnx/assets/library/test.csproj',
        'skills/dotnet-new-lib-slnx/assets/library/benchmark.csproj',
        'skills/dotnet-new-lib-slnx/assets/library/nuget-readme.md',
        'skills/dotnet-new-lib-slnx/assets/shared/README.md',
        'skills/dotnet-new-lib-slnx/assets/shared/AGENTS.md',
        'skills/dotnet-new-lib-slnx/assets/library/.docfx/docfx.json',
        'skills/dotnet-new-lib-slnx/assets/library/.docfx/toc.yml',
        'skills/dotnet-new-lib-slnx/assets/library/benchmark-program.cs'
    )
    $map = @{
        '{SOLUTION_NAME}' = 'MyLibrary'
        '{ROOT_NAMESPACE}' = 'Acme'
        '{PROJECT_NAME}' = 'MyLibrary'
        '{AUTHOR}' = 'Jane Doe'
        '{AUTHOR_EMAIL}' = 'jane@example.com'
        '{COMPANY_OR_PERSON}' = 'Jane Doe'
        '{COPYRIGHT_YEAR}' = '2026'
        '{PACKAGE_PROJECT_URL}' = 'https://example.com/mylibrary'
        '{REPOSITORY_URL}' = 'https://github.com/acme/mylibrary'
        '{REPO_OWNER}' = 'acme'
        '{REPO_SLUG}' = 'mylibrary'
        '{TARGET_FRAMEWORKS}' = 'net11.0;net10.0'
        '{EXECUTABLE_TARGET_FRAMEWORKS}' = 'net11.0;net10.0'
        '{DOCFX_TARGET_FRAMEWORK}' = 'net10.0'
        '{BENCHMARK_RUNNER_PROJECT_NAME}' = 'benchmark-runner'
        '{BENCHMARK_RUNNER_NAMESPACE}' = 'benchmark_runner'
        '{BENCHMARK_RUNNER_TARGET_FRAMEWORK}' = 'net10.0'
        '{BENCHMARK_RUNTIME_JOBS}' = '                    .AddJob(slimJob.WithRuntime(CoreRuntime.Core10_0))'
        '{SNK_FILE}' = 'mylibrary.snk'
        '{SONARCLOUD_ORG}' = 'acme'
        '{SONARCLOUD_KEY}' = 'acme_mylibrary'
    }

    foreach ($file in $files) {
        $rendered = Apply-Replacements -Content (Get-FileText -RepoRoot $repoRoot -RelativePath $file -GitRef $Ref) -Map $map
        # The retained XML documentation example uses {TOptions} in generic cref syntax.
        # It is literal example code, not a scaffold substitution; other templates/tokens stay strict.
        $allowed = if ($file -eq 'skills/dotnet-new-lib-slnx/assets/shared/AGENTS.md') { @('{TOptions}') } else { @() }
        Assert-NoUnexpectedPlaceholders -Name $file -Content $rendered -Allowed $allowed
    }
}

if ($Full -and $Suite -in @('All', 'Docfx')) {
    $docfxScriptResults = Invoke-ValidationScriptJobs -Scripts @(
        [pscustomobject]@{
            Name = 'DocFX contextual references complement examples without bypassing validation'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-contextual-references.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX one-shot integration examples enforce exact test execution'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-integration-example.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX run actions report coverage and deliver paired source-bound recipes'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-run-actions.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX digest rejects metadata scaffolds and accepts scenario-led documentation'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-quality.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX digest project-scoped packets, dry run, families, and overwrite writer behave deterministically'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-project-scoped.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX digest behavioral completion contract, run-action reporting, and multi-TFM discovery enforce closure'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-behavioral-completion.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX digest consumer API discovery, indirect target usage, candidate assessment, and conditional IsPackable evaluation'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-consumer-api-discovery.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX digest keeps scoped examples, recipes, manifest resume, companion references, and delegate calls consistent'
            Path = Join-Path $repoRoot 'skills/dotnet-docfx-digest/scripts/test-scoped-example-correctness.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX CLI reporting preserves text, JSON, and completion diagnostics'
            Path = Join-Path $PSScriptRoot 'tests/test-docfx-reporting.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX modular unit characterization suite and file-based app #:include cache invalidation pass'
            Path = Join-Path $PSScriptRoot 'tests/test-docfx-unit.ps1'
        }
        [pscustomobject]@{
            Name = 'DocFX SDK, MSBuild, and process integration suite passes'
            Path = Join-Path $PSScriptRoot 'tests/test-docfx-integration.ps1'
        }
    )

    foreach ($docfxScriptResult in $docfxScriptResults) {
        if ($docfxScriptResult.ExitCode -eq 0) {
            $results.Add([pscustomobject]@{
                Name = $docfxScriptResult.Name
                Status = 'PASS'
                Details = ''
            })
            Write-Host ("[PASS] {0} ({1:n1}s)" -f $docfxScriptResult.Name, $docfxScriptResult.ElapsedSeconds)
        } else {
            $results.Add([pscustomobject]@{
                Name = $docfxScriptResult.Name
                Status = 'FAIL'
                Details = $docfxScriptResult.Output
            })
            Write-Host ("[FAIL] {0} ({1:n1}s)" -f $docfxScriptResult.Name, $docfxScriptResult.ElapsedSeconds)
        }
    }
} else {
    Write-Host '[SKIP] DocFX digest regression suites (use -Full to run skills/dotnet-docfx-digest/scripts/test-quality.ps1 and test-project-scoped.ps1)'
}

$mode = if ($Full) { 'FULL' } else { 'FAST' }
if ($Suite -ne 'All') { $mode += "/$Suite" }
$failed = Write-ValidationSummary -Results $results -GitRef $Ref -Mode $mode

if ($failed -gt 0) {
    exit 1
}
