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

function Invoke-ParallelCommandBatch {
    param(
        [string]$Label,
        [int]$MaxConcurrency,
        [int]$TimeoutSeconds,
        [object[]]$Entries
    )

    . (Join-Path $PSScriptRoot 'agentic-tooling.ps1')
    $assembly = Resolve-AgenticToolingAssembly
    $work = [System.IO.Directory]::CreateTempSubdirectory('agentic-validation-batch-').FullName
    try {
        $items = @(for ($i = 0; $i -lt $Entries.Count; $i++) {
            @{
                name = "item-$i"
                workingDirectory = $Entries[$i].WorkingDirectory
                steps = @(@{ command = @($Entries[$i].Command) })
            }
        })
        $itemsPath = Join-Path $work 'items.json'
        $outDir = Join-Path $work 'out'
        $payload = @{
            schema = 'codebeltnet/agentic/parallel-items/1'
            items = $items
        } | ConvertTo-Json -Depth 6
        [System.IO.File]::WriteAllText($itemsPath, $payload, $utf8NoBom)

        $rawResultsPath = & dotnet $assembly run-parallel --items $itemsPath --out $outDir --label $Label --max-concurrency $MaxConcurrency --timeout-seconds $TimeoutSeconds
        $batchExitCode = $LASTEXITCODE
        $global:LASTEXITCODE = 0
        $resultsPath = [string](@($rawResultsPath | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Last 1))[0]
        if ([string]::IsNullOrWhiteSpace($resultsPath) -or -not (Test-Path -LiteralPath $resultsPath)) {
            throw "$Label did not produce results.json (exit $batchExitCode)."
        }

        $parsed = [System.IO.File]::ReadAllText($resultsPath, $utf8NoBom) | ConvertFrom-Json
        $byName = @{}
        foreach ($row in @($parsed.results)) {
            $lines = if ($row.log -and (Test-Path -LiteralPath $row.log)) {
                @([System.IO.File]::ReadAllLines($row.log, $utf8NoBom))
            } else {
                @()
            }
            if ($row.details) {
                $lines += @($row.details)
            }
            $hasExitCode = $null -ne $row.PSObject.Properties['exitCode'] -and $null -ne $row.exitCode
            $exitCode = if ($row.status -eq 'PASS') { 0 } elseif ($hasExitCode) { [int]$row.exitCode } else { 1 }
            $byName[$row.name] = [pscustomobject]@{
                ExitCode = $exitCode
                Output = $lines
                ElapsedSeconds = [double]$row.seconds
            }
        }

        $mapped = @()
        for ($i = 0; $i -lt $Entries.Count; $i++) {
            $row = $byName["item-$i"]
            $mapped += [pscustomobject]@{
                Key = $Entries[$i].Key
                ExitCode = $row.ExitCode
                Output = $row.Output
                ElapsedSeconds = $row.ElapsedSeconds
            }
        }
        return $mapped
    } finally {
        if (Test-Path -LiteralPath $work) {
            Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Invoke-PrepareEvalPackageBatch {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][object[]]$Requests
    )

    $entries = @(foreach ($request in $Requests) {
        $targetScript = if ($request.PSObject.Properties.Name -contains 'ScriptPath') { [string]$request.ScriptPath } else { $ScriptPath }
        [pscustomobject]@{
            Key = [string]$request.Name
            WorkingDirectory = $repoRoot
            Command = @('pwsh', '-NoProfile', '-NonInteractive', '-File', $targetScript) + @($request.Arguments | ForEach-Object { [string]$_ })
        }
    })

    $limit = [Math]::Max(1, [Math]::Min($entries.Count, [Math]::Min(8, [System.Environment]::ProcessorCount)))
    $batch = Invoke-ParallelCommandBatch -Label 'eval package preparation' -MaxConcurrency $limit -TimeoutSeconds 240 -Entries $entries
    $map = @{}
    foreach ($entry in @($batch)) {
        $map[$entry.Key] = [pscustomobject]@{
            Name = $entry.Key
            ExitCode = $entry.ExitCode
            Output = $entry.Output
            ElapsedSeconds = $entry.ElapsedSeconds
        }
        Write-Host ("[PREP] eval package preparation {0}: exit {1} ({2:n1}s)" -f $entry.Key, $entry.ExitCode, $entry.ElapsedSeconds)
    }

    return $map
}

function Invoke-ParallelNestedScripts {
    param(
        [string[]]$Scripts,
        [string]$RepoRoot
    )

    $entries = @(foreach ($script in $Scripts) {
        [pscustomobject]@{
            Key = $script
            WorkingDirectory = $RepoRoot
            Command = @('pwsh', '-NoProfile', '-NonInteractive', '-File', (Join-Path $RepoRoot $script))
        }
    })

    $limit = [Math]::Max(1, [Math]::Min($entries.Count, [Math]::Min(4, [System.Environment]::ProcessorCount)))
    $batch = Invoke-ParallelCommandBatch -Label 'runner regression scripts' -MaxConcurrency $limit -TimeoutSeconds 240 -Entries $entries
    $map = @{}
    foreach ($entry in @($batch)) {
        $map[$entry.Key] = [pscustomobject]@{
            RelativePath = $entry.Key
            ExitCode = $entry.ExitCode
            Output = $entry.Output
            ElapsedSeconds = $entry.ElapsedSeconds
        }
        Write-Host ("[{0}] nested regression {1} ({2:n1}s)" -f $(if ($entry.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }), $entry.Key, $entry.ElapsedSeconds)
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

function Invoke-ManagedChecks([string[]]$Arguments, [System.Collections.Generic.List[object]]$Results) {
    . (Join-Path $PSScriptRoot 'agentic-tooling.ps1')
    $assembly = Resolve-AgenticToolingAssembly
    $json = & dotnet $assembly @Arguments
    $exitCode = $LASTEXITCODE
    if (!$json) { throw "$($Arguments[0]) exited $exitCode before reporting results." }
    $checks = @($json | ConvertFrom-Json)
    if ($checks.Count -eq 0 -or ($exitCode -ne 0 -and @($checks | Where-Object Status -eq 'FAIL').Count -eq 0)) {
        throw "$($Arguments[0]) did not report a valid result (exit $exitCode)."
    }
    foreach ($check in $checks) { $Results.Add($check) }
}

$repoRoot = Get-RepoRoot
$results = [System.Collections.Generic.List[object]]::new()

if ($MetadataOnly -or $Suite -in @('All', 'Templates')) {
    $metadataArgs = @('validate-metadata', '--repository-root', $repoRoot)
    if (![string]::IsNullOrWhiteSpace($Ref)) { $metadataArgs += @('--ref', $Ref) }
    Invoke-ManagedChecks -Arguments $metadataArgs -Results $results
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
    Invoke-ManagedChecks -Arguments @('validate-repository', '--repository-root', $repoRoot, '--suite', 'Worktrees') -Results $results
}

if ($Suite -in @('All', 'Templates')) {
    Invoke-ManagedChecks -Arguments (@('validate-repository', '--repository-root', $repoRoot, '--suite', 'Templates') + $(if (![string]::IsNullOrWhiteSpace($Ref)) { @('--ref', $Ref) } else { @() })) -Results $results
}

if (!$Ref -and $Suite -in @('All', 'Pr')) {
    Invoke-ManagedChecks -Arguments @('validate-repository', '--repository-root', $repoRoot, '--suite', 'Pr') -Results $results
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

    $previousToolingAssembly = [Environment]::GetEnvironmentVariable('AGENTIC_TOOLING_ASSEMBLY')
    try {
        . (Join-Path $repoRoot 'scripts/agentic-tooling.ps1'); [Environment]::SetEnvironmentVariable('AGENTIC_TOOLING_ASSEMBLY', (Resolve-AgenticToolingAssembly))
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
        [Environment]::SetEnvironmentVariable('AGENTIC_TOOLING_ASSEMBLY', $previousToolingAssembly)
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
    $prepare = Get-FileText -RepoRoot $repoRoot -RelativePath 'tooling/src/Agentic.Tooling/Evals/EvalPreparationCommand.cs' -GitRef $Ref
    $liveSkill = Get-FileText -RepoRoot $repoRoot -RelativePath 'skills/skill-evaluations/SKILL.md' -GitRef $Ref

    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '## Portable Eval Handoff'
    foreach ($rule in @(
        'Explicit requests such as `eval <skill>` and `evaluate <skill>` authorize package preparation.'
        'Resolve the harness and model before preparation. Honor explicit choices.'
        'OpenCode requires the user''s exact `provider/model` selector.'
        'present the entire discovered catalog and wait for their choice'
        'absolute path to the generated `RUN-THIS.prompt.md` and stop'
        'Authorization must come from the user''s current request'
        'that delegates the package once to a fresh evaluator'
        'Run the requested package only in a fresh external context. The agent that prepared it cannot execute it.'
        'the same harness, model version, configuration, tools, limits, and inputs'
        'Keep the candidate skill exclusive to its own arm and the grading key outside both.'
        'Read the grading key only after the execution freeze validates.'
    )) {
        Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle $rule
    }
    foreach ($rule in @(
        'If this skill loaded implicitly, require an explicit live request before dispatch.'
        '-CodebeltReference'
        '-Runner codex -Model gpt-6-luna -ReasoningEffort xhigh'
        'confirmed free access, and a score from 22 through 28 inclusive'
        'After a launch attempt, observe the same evaluator handle and follow the package''s interruption rules.'
    )) {
        Assert-Contains -Name 'skills/skill-evaluations/SKILL.md' -Content $liveSkill -Needle $rule
    }
    $oldOpenCodePolicyPhrase = 'OpenCode discovery is ' + 'free-only'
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
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'OpenCode v2 through `opencode models` and `opencode api model.list`'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'without filtering the selectable catalog'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'full operational permission inside each isolated behavioral harness configuration'
    Assert-Contains -Name 'README.md' -Content $readme -Needle 'Hard filesystem confinement is a separate optional outer capability'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'full harness operational permission inside each isolated eval boundary'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle 'sandboxPolicy.type=dangerFullAccess'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle '`claude/reference.json` is the single source of truth for the Codebelt Reference'
    Assert-Contains -Name 'scripts/eval-runners/README.md' -Content $runnerReadme -Needle '`codex` with `gpt-6-luna` and high reasoning'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Claude Code is the canonical reference harness'
    Assert-Contains -Name 'CONTRIBUTING.md' -Content $contributing -Needle 'Normalize explicit harness wording immediately'
    foreach ($document in @(
            [pscustomobject]@{ Name = 'AGENTS.md'; Content = $agents },
            [pscustomobject]@{ Name = 'README.md'; Content = $readme },
            [pscustomobject]@{ Name = 'CONTRIBUTING.md'; Content = $contributing },
            [pscustomobject]@{ Name = 'scripts/eval-runners/README.md'; Content = $runnerReadme })) {
        Assert-NotContains -Name $document.Name -Content $document.Content -Needle $oldOpenCodePolicyPhrase
        Assert-NotContains -Name $document.Name -Content $document.Content -Needle ('OpenCode is ' + 'free-only')
        Assert-NotContains -Name $document.Name -Content $document.Content -Needle ('opencode models ' + 'opencode --verbose')
    }
    Assert-Contains -Name 'tooling/src/Agentic.Tooling/Evals/EvalPreparationCommand.cs' -Content $prepare -Needle 'Eval packages inside this repository must live under .bot/.'
    Assert-Contains -Name 'tooling/src/Agentic.Tooling/Evals/EvalPreparationCommand.cs' -Content $prepare -Needle 'git does not ignore it'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle '`.bot/<skill-name>-workspace/` — the default.'
    Assert-Contains -Name 'AGENTS.md' -Content $agents -Needle 'Anywhere else inside the repository is forbidden'
    Assert-Contains -Name 'tooling/src/Agentic.Tooling/Evals/EvalPreparationCommand.cs' -Content $prepare -Needle 'It did not run them, and nothing here will.'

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
        # Discovery prints its JSON on stdout and its progress on stderr; merged output keeps diagnostics for failures.
        function ConvertFrom-StdoutJson([object[]]$Output) {
            return [string]::Join([Environment]::NewLine, @($Output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { [string]$_ })) | ConvertFrom-Json
        }
        $claudeReferencePath = Join-Path $repoRoot 'scripts/eval-runners/claude/reference.json'
        $claudeReference = [System.IO.File]::ReadAllText($claudeReferencePath, $utf8NoBom) | ConvertFrom-Json
        $claudeCatalogOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'claude' -CatalogPath $claudeReferencePath 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Claude Code discovery failed: $($claudeCatalogOutput -join [Environment]::NewLine)" }
        $claudeCatalog = ConvertFrom-StdoutJson $claudeCatalogOutput
        if ($claudeCatalog.runner -ne 'claude' -or $claudeCatalog.models.id -cnotcontains $claudeReference.model) {
            throw "Claude Code discovery must include the configured reference model '$($claudeReference.model)' in its catalog."
        }
        $claudeExplicitOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'claude' -CatalogPath $claudeReferencePath -RequireModel 'claude-sonnet-4-6' 2>&1
        if ($LASTEXITCODE -ne 0 -or @((ConvertFrom-StdoutJson $claudeExplicitOutput).models | Where-Object { $_.id -eq 'claude-sonnet-4-6' }).Count -ne 1) { throw 'Claude Code discovery must preserve an explicit well-formed model id verbatim.' }
        $claudeAliasOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'claude' -CatalogPath $claudeReferencePath -RequireModel 'opus' 2>&1
        if ($LASTEXITCODE -eq 0 -or ($claudeAliasOutput -join ' ') -notmatch 'not a full Claude model id') { throw 'Claude Code discovery must reject a moving alias instead of substituting a model.' }

        $codexDiscovery = (& pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'codex' -CatalogPath $catalogPath 2>&1)
        if ($LASTEXITCODE -ne 0) { throw "Get-HarnessModels.ps1 failed for Codex fixture: $($codexDiscovery -join [Environment]::NewLine)" }
        $codexModels = ConvertFrom-StdoutJson $codexDiscovery
        $codexIds = @($codexModels.models | ForEach-Object { [string]$_.id })
        if ([string]$codexModels.policy -ne 'all' -or $codexIds.Count -ne $expectedSelectors.Count -or @($expectedSelectors | Where-Object { $codexIds -notcontains $_ }).Count -gt 0) {
            throw 'Codex discovery must retain its all-model behavior and return every fixture selector.'
        }

        $discoveryOutput = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner 'opencode' -CatalogPath $catalogPath 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Get-HarnessModels.ps1 failed for OpenCode: $($discoveryOutput -join [Environment]::NewLine)" }
        $discovery = ConvertFrom-StdoutJson $discoveryOutput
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
        $paidOnly = ConvertFrom-StdoutJson $paidOnlyOutput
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
if ($args -contains '--version') {
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'v2')) { 'opencode v2.4.5' } else { '1.18.2' }
    exit 0
}
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'v2')) {
    switch ($args -join ' ') {
        'models' { 'opencode/free-model'; 'provider/Paid.Model'; 'provider/Unlisted_Model' }
        'api model.list' { '{"data":[{"id":"free-model","providerID":"opencode","name":"Free model","cost":[{"input":0,"output":0}],"variants":[{"id":"high"}]},{"id":"Paid.Model","providerID":"provider","name":"Paid model","cost":[{"input":1,"output":2}]}]}' }
        default { throw "Unexpected OpenCode v2 discovery command: $args" }
    }
    exit 0
}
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
            $liveDiscovery = ConvertFrom-StdoutJson $liveDiscoveryOutput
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
            [IO.File]::WriteAllText((Join-Path $fakeOpenCodeDirectory 'v2'), '')
            $v2Output = & pwsh -NoProfile -NonInteractive -File $modelDiscoveryPath -Runner opencode -RequireModel 'opencode/free-model#high' 2>&1
            if ($LASTEXITCODE -ne 0) { throw "OpenCode v2 fake CLI discovery failed: $($v2Output -join [Environment]::NewLine)" }
            $v2Catalog = ConvertFrom-StdoutJson $v2Output
            $availability = @{}
            foreach ($model in $v2Catalog.models) { $availability[[string]$model.id] = [string]$model.availability }
            if ($availability['opencode/free-model#high'] -ne 'free' -or $availability['provider/Paid.Model'] -ne 'paid' -or $availability['provider/Unlisted_Model'] -ne 'unknown') {
                throw 'OpenCode v2 discovery must preserve selectors and verified cost data, including an explicit variant and models missing from the metadata snapshot.'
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
            [pscustomobject]@{ Name = 'explicitCodex'; Arguments = @('-Skill', 'dotnet-strong-name-signing', '-Eval', '1', '-OutputRoot', $explicitCodexPackageRoot, '-Runner', 'codex', '-Model', 'gpt-6-luna', '-ReasoningEffort', 'xhigh', '-ModelCatalogPath', $catalogPath) }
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
        if ([string]$explicitCodexProfile.runner -ne 'codex' -or [string]$explicitCodexProfile.model -ne 'gpt-6-luna' -or [string]$explicitCodexProfile.reasoning_effort -ne 'xhigh') {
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
                'cli/eval-runner.dll',
                'cli/eval-runner.runtimeconfig.json',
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

if (!$Ref -and $Suite -in @('All', 'Tooling')) {
    Invoke-ManagedChecks -Arguments @('validate-repository', '--repository-root', $repoRoot, '--suite', 'Tooling') -Results $results
}

if ($Full -and $Suite -in @('All', 'Docfx')) {
    Invoke-ManagedChecks -Arguments @('validate-repository', '--repository-root', $repoRoot, '--suite', 'Docfx') -Results $results
} else {
    Write-Host '[SKIP] DocFX digest regression suites (use -Full to run tooling/test/Agentic.Tooling.Docfx.Tests)'
}

$mode = if ($Full) { 'FULL' } else { 'FAST' }
if ($Suite -ne 'All') { $mode += "/$Suite" }
$failed = Write-ValidationSummary -Results $results -GitRef $Ref -Mode $mode

if ($failed -gt 0) {
    exit 1
}
