# Use the maintained eval declarations. Replace network assets and external
# services with offline fixtures, keeping the declared commands and patterns.
function Add-ReadinessFixtureExecutables {
    param([string]$Bin)

    $outputs = [ordered]@{
        dotnet = @('--info=.NET SDK fixture', '--list-sdks=10.0.404 [fixture]', '--list-runtimes=Microsoft.NETCore.App 10.0.0 [fixture]', 'restore=restored', 'build=built')
        docfx = @('--version=2.81.0')
        docker = @('info=29.0.0/linux')
        rg = @('--version=ripgrep fixture')
    }
    foreach ($tool in $outputs.Keys) {
        $lines = @(if ($IsWindows) { '@echo off' } else { '#!/bin/sh'; 'case "$1" in' })
        foreach ($entry in $outputs[$tool]) {
            $argument, $output = $entry -split '=', 2
            $lines += if ($IsWindows) { 'if "%~1"=="{0}" (echo {1} & exit /b 0)' -f $argument, $output } else { "'$argument') printf '%s\n' '$output'; exit 0 ;;" }
        }
        $lines += if ($IsWindows) { 'exit /b 79' } else { @('esac', 'exit 79') }
        $path = Join-Path $Bin $(if ($IsWindows) { "$tool.cmd" } else { $tool })
        [IO.File]::WriteAllText($path, ($lines -join [Environment]::NewLine) + [Environment]::NewLine)
        if (-not $IsWindows) { & chmod '+x' $path; if ($LASTEXITCODE -ne 0) { throw "Cannot make '$path' executable." } }
    }
}

function New-ReadinessFixtureRun {
    param([object]$TestRun, [ValidateSet(138, 139)][int]$EvalId)

    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../../..')).Path
    $cases = Read-RunnerJson -Path (Join-Path $repoRoot 'skills/dotnet-docfx-digest/evals/evals.json')
    $declared = ($cases.evals | Where-Object id -eq $EvalId).prerequisites
    $contract = Get-Content -LiteralPath $TestRun.Path -Raw | ConvertFrom-Json -AsHashtable
    $contract.evalId = $EvalId
    $contract.skillExposure = 'entrypoint'
    $requirements = [ordered]@{
        executables = @($declared.executables)
        probes = @($declared.probes)
        dotnetTools = @($declared.dotnetTools | ForEach-Object { @{ executable = $_.executable; source = 'installed'; requested_version = $_.version } })
        skills = @()
        downloads = @()
        stagedHome = @()
    }
    $restoreDir = Join-Path $TestRun.Root 'home/restore-probe'
    New-Item -ItemType Directory -Path $restoreDir -Force | Out-Null
    $restoreProject = Join-Path $restoreDir 'Probe.csproj'
    [IO.File]::WriteAllText($restoreProject, "<Project><TargetFramework>$($declared.restore.framework)</TargetFramework></Project>")
    [IO.File]::WriteAllText((Join-Path $restoreDir 'NuGet.Config'), '<configuration/>')
    $requirements.stagedHome += @{ path = 'home/restore-probe'; sha256 = Get-EvalDependencyTreeHash -Root $restoreDir }
    $requirements.probes += @(
        @{ id = 'nuget-restore'; command = @('dotnet', 'restore', '{run}/home/restore-probe/Probe.csproj', '--configfile', '{run}/home/restore-probe/NuGet.Config'); timeoutMs = 45000 }
        @{ id = 'dotnet-build'; command = @('dotnet', 'build', '{run}/home/restore-probe/Probe.csproj', '--no-restore', '--nologo'); timeoutMs = 45000 }
    )
    $downloadPath = $null
    if ($EvalId -eq 139) {
        $dependencies = Join-Path $TestRun.Root 'dependencies'
        $toolsDir = Join-Path $dependencies 'tools'
        New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null
        foreach ($name in $declared.skills) {
            $path = Join-Path $dependencies $name
            New-Item -ItemType Directory -Path $path -Force | Out-Null
            Copy-Item -LiteralPath (Join-Path $repoRoot "skills/$name/SKILL.md") -Destination $path
            $requirements.skills += @{ path = "dependencies/$name"; sha256 = Get-EvalDependencyTreeHash -Root $path }
        }
        $downloadName = $declared.downloads[0].file
        $downloadPath = Join-Path $toolsDir $downloadName
        [IO.File]::WriteAllText($downloadPath, @'
param($Framework, $Source)
if ($Framework -ne 'net10.0' -or $Source -notmatch 'agentic-csrun-ready') { throw 'Incorrect engine arguments.' }
if ($env:OPENAI_API_KEY -or $env:ANTHROPIC_API_KEY -or $env:CLAUDE_CONFIG_DIR -or $env:CODEX_HOME -or $env:AGENTIC_GLOBAL_SECRET) { throw 'Readiness inherited credentials or ambient configuration.' }
$projection = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ((Get-Location).Path -ne (Join-Path $projection 'repo') -or $env:HOME -ne (Join-Path $projection 'home')) { throw 'Readiness used the wrong working directory or home.' }
if (-not (Test-Path -LiteralPath '../dependencies/dotnet-csrun/SKILL.md') -or (Test-Path -LiteralPath '../eval-metadata.json')) { throw 'Readiness has the wrong staged inputs.' }
Write-Output 'agentic-csrun-ready'
'@)
        $requirements.downloads += @{ path = "dependencies/tools/$downloadName"; sha256 = Get-Sha256HexFromFile -Path $downloadPath }
        if ($contract.mode -eq 'with_skill') {
            $target = "dependencies/$($contract.candidateSkillName)"
            Move-Item -LiteralPath (Join-Path $TestRun.Root $contract.skillDirectory) -Destination (Join-Path $TestRun.Root $target)
            $contract.skillDirectory = $target
        }
    }
    $contract.prerequisites = $requirements
    Write-RunnerJsonFile -Path $TestRun.Path -Value $contract
    return [pscustomobject]@{ Run = $TestRun; Contract = $contract; DownloadPath = $downloadPath }
}

function Assert-ReadinessFixturePreflights {
    param([object[]]$Arms, [scriptblock]$Preflight, [string]$Transport)

    $left, $right = $Arms
    if ((Get-JsonFingerprint -Object $left.Contract.prerequisites) -ne (Get-JsonFingerprint -Object $right.Contract.prerequisites)) { throw 'The two arms have different prerequisites.' }
    foreach ($arm in $Arms) {
        $result = & $Preflight $arm.Run.Path
        if ($result.status -ne 'compatible') { throw "Eval $($arm.Contract.evalId) $($arm.Contract.mode) preflight failed: $($result.reasons -join ' ')" }
        $checks = @($result.readiness)
        $expected = @('isolated-shell-environment') + @($arm.Contract.prerequisites.executables | ForEach-Object { "executable:$_" }) +
            @($arm.Contract.prerequisites.probes | ForEach-Object id) + @('tool-version:docfx')
        if (@(Compare-Object $expected @($checks | ForEach-Object id)).Count -gt 0 -or
            @($checks | Where-Object { $_.transport -ne $Transport -or $_.status -ne 'ready' }).Count -gt 0) {
            throw "Eval $($arm.Contract.evalId) $($arm.Contract.mode) did not verify every prerequisite using $Transport."
        }
    }
}
