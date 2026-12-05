#!/usr/bin/env pwsh
# Deterministic historical-validation regressions; all mutations stay in temporary repositories.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
$testRoot = [System.IO.Path]::GetFullPath((Join-Path $tempRoot ('agent-smith-ref-' + [guid]::NewGuid().ToString('N'))))
if (-not $testRoot.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Test workspace escaped the temporary root: $testRoot"
}

$regressionRelative = 'scripts/tests/agent-smith-repair-tests.cs'
$repairRelative = 'skills/agent-smith/scripts/repair-roslyn-multiproject-artifacts.cs'
$passMarker = 'Console.Out.WriteLine("All Roslyn multi-project artifact repair tests passed.");'
$encodingMarker = 'Console.OutputEncoding = new UTF8Encoding(false);'

function Invoke-FixtureGit {
    param([string]$Root, [string[]]$Arguments)
    $output = & git -C $Root @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Fixture git $Arguments failed (exit $LASTEXITCODE): $output" }
    return $output
}

function Save-FixtureCommit {
    param([string]$Root, [string]$Message)
    $null = Invoke-FixtureGit $Root @('add', '.')
    $null = Invoke-FixtureGit $Root @('-c', 'user.name=Validation Fixture', '-c', 'user.email=fixture@example.invalid', '-c', 'commit.gpgsign=false', '-c', 'core.hooksPath=/dev/null', 'commit', '--quiet', '-m', $Message)
    return [string](Invoke-FixtureGit $Root @('rev-parse', 'HEAD'))
}

function Set-FixtureFile {
    param([string]$Root, [string]$RelativePath, [string]$Content)
    [System.IO.File]::WriteAllText((Join-Path $Root $RelativePath), $Content)
}

# A fixture is a minimal repository holding the passing sources in its first commit. Each fixture then takes one
# worktree state, so the scenarios that share a state never observe another scenario's mutation.
function New-Fixture {
    param([string]$Name)
    $root = Join-Path $testRoot $Name
    $null = New-Item -ItemType Directory -Path (Join-Path $root 'scripts/tests'), (Join-Path $root 'scripts/eval-runners'), (Join-Path $root 'skills/git-worktree-merge/scripts'), (Join-Path $root 'tooling/src/Agentic.Tooling/Diagnostics'), (Join-Path $root 'tooling/src/Agentic.Tooling/Execution') -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../file-based-app.ps1') -Destination (Join-Path $root 'scripts')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'test-agent-smith.ps1') -Destination (Join-Path $root 'scripts/tests')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'agent-smith-repair-tests.cs') -Destination (Join-Path $root 'scripts/tests')
    Copy-Item -LiteralPath (Join-Path $repoRoot 'scripts/eval-runners/windows-owned-process.cs') -Destination (Join-Path $root 'scripts/eval-runners')
    Copy-Item -LiteralPath (Join-Path $repoRoot 'skills/git-worktree-merge/scripts/GitProcess.cs') -Destination (Join-Path $root 'skills/git-worktree-merge/scripts')
    Copy-Item -LiteralPath (Join-Path $repoRoot 'tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs') -Destination (Join-Path $root 'tooling/src/Agentic.Tooling/Diagnostics')
    Copy-Item -LiteralPath (Join-Path $repoRoot 'tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs') -Destination (Join-Path $root 'tooling/src/Agentic.Tooling/Execution')
    Copy-Item -LiteralPath (Join-Path $repoRoot 'skills/agent-smith') -Destination (Join-Path $root 'skills') -Recurse
    $null = Invoke-FixtureGit $root @('init', '--quiet')
    $passing = Save-FixtureCommit $root 'Passing historical fixture'
    return [pscustomobject]@{ Root = $root; PassingRef = $passing }
}

try {
    $regression = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'agent-smith-repair-tests.cs'))
    $repair = [System.IO.File]::ReadAllText((Join-Path $repoRoot $repairRelative))

    # Keep content assertions intact while making the worktree executable observably different.
    $failingRegression = New-Fixture 'failing-worktree-regression'
    Set-FixtureFile $failingRegression.Root $regressionRelative $regression.Replace($passMarker, 'throw new InvalidOperationException("WORKTREE REGRESSION SENTINEL");')

    $failingSibling = New-Fixture 'failing-worktree-sibling'
    Set-FixtureFile $failingSibling.Root $repairRelative $repair.Replace($encodingMarker, 'throw new InvalidOperationException("WORKTREE REPAIR SENTINEL");')

    # Store a regression that fails after exercising the real repair cases, then restore a passing worktree.
    $failingHistory = New-Fixture 'failing-history'
    Set-FixtureFile $failingHistory.Root $regressionRelative $regression.Replace($passMarker, 'throw new InvalidOperationException("HISTORICAL REGRESSION SENTINEL");')
    $failingRef = Save-FixtureCommit $failingHistory.Root 'Failing historical fixture'
    Set-FixtureFile $failingHistory.Root $regressionRelative $regression

    $scenarios = @(
        [pscustomobject]@{ Name = 'Historical regression ignores failing worktree regression'; Root = $failingRegression.Root; GitRef = $failingRegression.PassingRef; ShouldPass = $true; Evidence = 'All Roslyn multi-project artifact repair tests passed.' }
        [pscustomobject]@{ Name = 'No-ref validation executes the worktree regression'; Root = $failingRegression.Root; GitRef = ''; ShouldPass = $false; Evidence = 'WORKTREE REGRESSION SENTINEL' }
        [pscustomobject]@{ Name = 'Historical regression ignores failing worktree sibling'; Root = $failingSibling.Root; GitRef = $failingSibling.PassingRef; ShouldPass = $true; Evidence = 'All Roslyn multi-project artifact repair tests passed.' }
        [pscustomobject]@{ Name = 'Passing worktree cannot hide historical regression failure'; Root = $failingHistory.Root; GitRef = $failingRef; ShouldPass = $false; Evidence = 'HISTORICAL REGRESSION SENTINEL' }
        [pscustomobject]@{ Name = 'No-ref validation still passes with the restored worktree'; Root = $failingHistory.Root; GitRef = ''; ShouldPass = $true; Evidence = 'All Agent Smith focused checks passed' }
        [pscustomobject]@{ Name = 'Invalid ref fails with an actionable read diagnostic'; Root = $failingHistory.Root; GitRef = 'refs/heads/missing-ref'; ShouldPass = $false; Evidence = "Cannot read 'skills/agent-smith/SKILL.md' at 'refs/heads/missing-ref'" }
    )

    # Scenarios only read their fixture, so `agentic-tooling run-parallel` runs them concurrently, bounded, with
    # process-tree ownership; results are asserted in declaration order.
    . (Join-Path $repoRoot 'scripts/agentic-tooling.ps1')
    $tooling = Resolve-AgenticToolingAssembly
    $items = @(for ($index = 0; $index -lt $scenarios.Count; $index++) {
        $arguments = @('pwsh', '-NoProfile', '-NonInteractive', '-File', (Join-Path $scenarios[$index].Root 'scripts/tests/test-agent-smith.ps1'))
        if ($scenarios[$index].GitRef) { $arguments += @('-Ref', $scenarios[$index].GitRef) }
        @{ name = "scenario-$index"; workingDirectory = $scenarios[$index].Root; steps = @(@{ command = $arguments }) }
    })
    $itemsPath = Join-Path $testRoot 'scenarios.json'
    [System.IO.File]::WriteAllText($itemsPath, (@{ schema = 'codebeltnet/agentic/parallel-items/1'; items = $items } | ConvertTo-Json -Depth 8), [System.Text.UTF8Encoding]::new($false))
    $resultsPath = & dotnet $tooling run-parallel --items $itemsPath --out (Join-Path $testRoot 'scenarios') --max-concurrency ([Math]::Min($scenarios.Count, [Environment]::ProcessorCount)) --timeout-seconds 240 --label 'agent-smith ref scenarios' --quiet 2>$null
    # Half of the scenarios must fail, so the batch exit code says nothing; each outcome is asserted below.
    $global:LASTEXITCODE = 0
    if (-not $resultsPath -or -not (Test-Path -LiteralPath $resultsPath)) { throw "run-parallel produced no results (exit $LASTEXITCODE)." }
    $outcomes = @{}
    foreach ($result in @((Get-Content -LiteralPath $resultsPath -Raw | ConvertFrom-Json).results)) {
        $scenario = $scenarios[[int]$result.name.Substring('scenario-'.Length)]
        $exitCode = if ($result.status -eq 'PASS') { 0 } elseif ($result.exitCode) { $result.exitCode } else { -1 }
        $outcomes[$scenario.Name] = [pscustomobject]@{ Name = $scenario.Name; ExitCode = $exitCode; Output = ((Get-Content -LiteralPath $result.log -Raw) + ($result.details -join "`n")) }
    }

    foreach ($scenario in $scenarios) {
        $outcome = $outcomes[$scenario.Name]
        if ($null -eq $outcome) { throw "$($scenario.Name): scenario produced no outcome." }
        if (($outcome.ExitCode -eq 0) -ne $scenario.ShouldPass -or -not $outcome.Output.Contains($scenario.Evidence)) {
            throw "$($scenario.Name): expected pass=$($scenario.ShouldPass) and evidence '$($scenario.Evidence)'; exit $($outcome.ExitCode):`n$($outcome.Output)"
        }
        if (-not $scenario.ShouldPass -and $outcome.Output.Contains('All Agent Smith focused checks passed')) {
            throw "$($scenario.Name): validator reported success after a required regression failed."
        }
        Write-Output "[PASS] $($scenario.Name)"
    }
    Write-Output "All Agent Smith ref isolation tests passed ($($scenarios.Count) scenarios)."
} finally {
    if (Test-Path -LiteralPath $testRoot) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
