<#!
.SYNOPSIS
    Deterministic conformance suite for the Claude Code Eval Runner.

.DESCRIPTION
    Puts a fake `claude` transport first on PATH, refuses to continue unless the
    runner resolves that fake, and then exercises describe, preflight, and
    execute for paired arms, scripted turns, and fail-closed scenarios. It never
    invokes the real Claude Code CLI, never authenticates, and never reaches a
    model. Passing it proves protocol conformance only; it is not evidence of
    live Claude Code behavior.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$runnerRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $runnerRoot 'runner-common.ps1')
. (Join-Path $PSScriptRoot 'fixtures/readiness-cases.ps1')
$runnerPath = Join-Path $runnerRoot 'claude\runner.ps1'
$utf8 = [System.Text.UTF8Encoding]::new($false)

function Assert-True { param([bool]$Condition, [string]$Message) if (-not $Condition) { throw "ASSERT: $Message" } }
function Assert-Equal { param([object]$Expected, [object]$Actual, [string]$Message) if ([string]$Expected -ne [string]$Actual) { throw "ASSERT: $Message (expected '$Expected', got '$Actual')" } }

function Write-TestJson {
    param([string]$Path, [object]$Value)
    New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    [System.IO.File]::WriteAllText($Path, ((ConvertTo-Json -InputObject $Value -Depth 100) + [Environment]::NewLine), $utf8)
}

function Get-TestTreeHash {
    param([string]$Root)
    $entries = foreach ($file in @(Get-ChildItem -LiteralPath $Root -Recurse -File -Force | Sort-Object FullName)) {
        "$([System.IO.Path]::GetRelativePath($Root, $file.FullName).Replace('\', '/')):$((Get-Sha256HexFromFile -Path $file.FullName))"
    }
    return Get-Sha256HexFromBytes -Bytes ($utf8.GetBytes([string]::Join("`n", @($entries | Sort-Object))))
}

function New-TestRun {
    param([string]$IterationDirectory, [string]$EvalName, [ValidateSet('with_skill', 'without_skill')][string]$Configuration, [string]$Scenario = 'normal', [object]$Interaction = $null)

    $runRoot = Join-Path (Join-Path $IterationDirectory $EvalName) $Configuration
    $repo = Join-Path $runRoot 'repo'
    $homeDirectory = Join-Path $runRoot 'home'
    New-Item -ItemType Directory -Path $repo, $homeDirectory -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $repo 'README.md'), '# fixture', $utf8)
    [System.IO.File]::WriteAllText((Join-Path $homeDirectory 'claude-fake-scenario.txt'), $Scenario, $utf8)
    [System.IO.File]::WriteAllBytes((Join-Path $runRoot 'prompt.md'), $utf8.GetBytes("# task`r`nByte fidelity: Δ 🚀 ÆØÅ`r`n"))
    $skillDirectory = $null; $skillHash = $null
    if ($Configuration -eq 'with_skill') {
        $skill = Join-Path $runRoot 'skill\candidate'
        New-Item -ItemType Directory -Path $skill -Force | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $skill 'SKILL.md'), "---`nname: candidate`ndescription: Use when testing.`n---`n# candidate", $utf8)
        $skillDirectory = 'skill/candidate'
        $skillHash = Get-TestTreeHash -Root $skill
    }
    $run = [ordered]@{
        schema = (Get-RunnerSchemaNames).Run
        evalId = 1
        evalName = $EvalName
        candidateSkillName = 'candidate'
        skillName = if ($Configuration -eq 'with_skill') { 'candidate' } else { $null }
        iteration = 1
        mode = $Configuration
        promptFile = 'prompt.md'
        workingDirectory = 'repo'
        homeDirectory = 'home'
        skillDirectory = $skillDirectory
        freshContextRequired = $true
        filesystemIsolationRequired = $true
        isolatedHomeRequired = $true
        gitWorkspace = $false
        inputFiles = @()
        fixtureHash = Get-TestTreeHash -Root $repo
        skillHash = $skillHash
        contract = [ordered]@{ sandboxRoot = '.'; workingDirectory = 'repo'; homeDirectory = 'home'; mustNotReadOutsideSandbox = $true; mustNotExposeGlobalSkillsOrConfig = $true }
    }
    if ($null -ne $Interaction) {
        Write-TestJson -Path (Join-Path $runRoot 'interaction.json') -Value $Interaction
        $run.interactionFile = 'interaction.json'
        $run.interactionHash = Get-Sha256HexFromFile -Path (Join-Path $runRoot 'interaction.json')
    }
    Write-TestJson -Path (Join-Path $runRoot 'run.json') -Value $run
    return [pscustomobject]@{ Root = $runRoot; Path = (Join-Path $runRoot 'run.json'); Repo = $repo }
}

function Invoke-ClaudeRunner {
    param([string]$Command, [string]$RunPath, [string]$ProfilePath)
    $arguments = @('-NoProfile', '-NonInteractive', '-File', $runnerPath, $Command)
    if ($RunPath) { $arguments += @('-Run', $RunPath, '-Profile', $ProfilePath) }
    $output = & pwsh @arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Claude runner '$Command' failed: $([string]::Join(' ', @($output)))" }
    return ([string]::Join([Environment]::NewLine, @($output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }))) | ConvertFrom-Json
}

function Read-FakeLog {
    param([object]$TestRun)
    return @(Get-Content -LiteralPath (Join-Path $TestRun.Repo 'claude-fake-cli-log.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
}

$testRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('agentic-claude-runner-' + [Guid]::NewGuid().ToString('N'))
$fakeBin = Join-Path $testRoot 'bin'
$iteration = Join-Path $testRoot 'iteration-1'
New-Item -ItemType Directory -Path $fakeBin, $iteration -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'fixtures\fake-claude-cli.ps1') -Destination (Join-Path $fakeBin 'claude.ps1')
$originalPath = $env:PATH
$originalToken = $env:CLAUDE_CODE_OAUTH_TOKEN
$originalKey = $env:ANTHROPIC_API_KEY
$originalConfig = $env:CLAUDE_CONFIG_DIR
# Stands in for the harness's own signed-in Claude Code configuration. The user
# skill mirrors this repository syncing its skills into ~/.claude/skills.
$hostConfig = Join-Path $testRoot 'host-claude-config'
New-Item -ItemType Directory -Path (Join-Path $hostConfig 'skills\ambient-skill') -Force | Out-Null
try {
    $env:PATH = $fakeBin + [System.IO.Path]::PathSeparator + $originalPath
    $env:ANTHROPIC_API_KEY = $null
    $env:CLAUDE_CODE_OAUTH_TOKEN = $null
    $env:CLAUDE_CONFIG_DIR = Join-Path $testRoot 'missing-config'

    # Safety gate: nothing below may run unless the runner resolves the fake transport.
    $describe = Invoke-ClaudeRunner -Command describe
    Assert-Equal '9.9.9-fixture (Claude Code)' $describe.harness.version 'the runner must resolve the fake Claude transport before any execute'
    [void](Assert-RunnerDescriptor -Descriptor $describe)
    Assert-Equal 'runner' $describe.delegation.dispatch_owner 'Claude Code dispatch is runner-owned'
    Assert-Equal 'claude' $describe.name 'descriptor name'

    $reference = Read-RunnerJson -Path (Join-Path $runnerRoot 'claude\reference.json')
    $profilePath = Join-Path $iteration 'execution-profile.json'
    Write-TestJson -Path $profilePath -Value ([ordered]@{ schema = (Get-RunnerSchemaNames).Profile; runner = 'claude'; model = [string]$reference.model; reasoning_effort = [string]$reference.reasoning_effort; configuration_profile = 'isolated-default'; tool_profile = 'default'; timeout_seconds = 60; concurrency = 2 })

    # A harness with no Claude Code configuration fails closed before any session starts.
    $noLogin = New-TestRun -IterationDirectory $iteration -EvalName 'no-login' -Configuration without_skill
    $preflight = Invoke-ClaudeRunner -Command preflight -RunPath $noLogin.Path -ProfilePath $profilePath
    Assert-Equal 'incompatible' $preflight.status 'a harness without Claude Code configuration makes preflight incompatible'
    Assert-True ((@($preflight.reasons) -join ' ') -match 'signed-in Claude Code harness') 'the reason points at the signed-in harness'
    $noLoginResult = Invoke-ClaudeRunner -Command execute -RunPath $noLogin.Path -ProfilePath $profilePath
    Assert-Equal 'incompatible' $noLoginResult.status 'execute refuses without a harness login'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $noLogin.Repo 'claude-fake-cli-log.jsonl'))) 'no session starts without a harness login'

    # From here on the harness is signed in and no credential is exported.
    $env:CLAUDE_CONFIG_DIR = $hostConfig

    # Paired arms: same model, fresh sessions, candidate exposed only to with_skill.
    $with = New-TestRun -IterationDirectory $iteration -EvalName 'paired' -Configuration with_skill
    $without = New-TestRun -IterationDirectory $iteration -EvalName 'paired' -Configuration without_skill
    Assert-Equal 'compatible' (Invoke-ClaudeRunner -Command preflight -RunPath $with.Path -ProfilePath $profilePath).status 'with_skill preflight is compatible'
    $withResult = Invoke-ClaudeRunner -Command execute -RunPath $with.Path -ProfilePath $profilePath
    $withoutResult = Invoke-ClaudeRunner -Command execute -RunPath $without.Path -ProfilePath $profilePath
    foreach ($pair in @(@{ Name = 'with_skill'; Run = $with; Result = $withResult }, @{ Name = 'without_skill'; Run = $without; Result = $withoutResult })) {
        $result = $pair.Result
        [void](Assert-ExecutionResult -Result $result)
        Assert-Equal 'completed' $result.status "$($pair.Name) completes"
        Assert-True ([string]$result.final_response.text -like 'Claude fixture final response*') "$($pair.Name) final response comes from the terminal result event"
        $validation = Test-NativeWorkerTerminalEvidence -ExecutionEvidence $result -Run (Resolve-RunContract -RunPath $pair.Run.Path) -RequestedModel ([string]$reference.model) -ExpectedRunner 'claude' -ExpectedMechanism ([string]$describe.delegation.mechanism)
        Assert-True $validation.Valid "$($pair.Name) terminal evidence validates: $($validation.Failures -join ', ')"
        [void](Assert-NativeTerminalCaptureArtifact -ExecutionResult $result)
        Assert-Equal 470 $result.telemetry.tokens.value.total_tokens "$($pair.Name) total tokens count uncached, cache-write, cache-read, and output buckets"
        Assert-Equal 0.0125 $result.telemetry.cost.value "$($pair.Name) cost comes from total_cost_usd"
        $log = @(Read-FakeLog -TestRun $pair.Run)
        Assert-Equal 1 $log.Count "$($pair.Name) starts exactly one session"
        $arguments = @($log[0].arguments)
        Assert-Equal ([string]$reference.model) $arguments[[Array]::IndexOf($arguments, '--model') + 1] "$($pair.Name) passes the exact model"
        Assert-Equal ([string]$reference.reasoning_effort) $arguments[[Array]::IndexOf($arguments, '--effort') + 1] "$($pair.Name) passes the effort"
        Assert-Equal $result.session.id $arguments[[Array]::IndexOf($arguments, '--session-id') + 1] "$($pair.Name) uses the runner-assigned session id"
        Assert-True ($arguments -notcontains '--resume' -and $arguments -notcontains '--continue' -and $arguments -notcontains '--fallback-model') "$($pair.Name) never resumes, continues, or enables a fallback model"
        Assert-Equal ([string]$reference.model) $log[0].subagent_model "$($pair.Name) pins subagents to the requested model"
        Assert-True ($arguments -contains '--safe-mode') "$($pair.Name) disables every Claude Code customization with --safe-mode"
        Assert-True (Test-ExactObservedPath -Expected $hostConfig -Observed ([string]$log[0].claude_config_dir)) "$($pair.Name) authenticates with the harness's own Claude Code configuration"
        Assert-True (-not (Test-ExactObservedPath -Expected ([string]$log[0].home) -Observed (Split-Path -Parent $hostConfig))) "$($pair.Name) keeps HOME isolated from the harness profile"
        Assert-True (-not [bool]$log[0].credential_present) "$($pair.Name) needs no exported credential"
        Assert-True (-not (Test-PathInside -BasePath $pair.Run.Root -CandidatePath ([string]$log[0].cwd))) "$($pair.Name) runs from a projection outside the prepared run"
        Assert-Equal 'purged' $result.evidence.claude_configuration.session_data_cleanup "$($pair.Name) purges its per-arm session data"
        Assert-True (@(Get-Content -LiteralPath (Join-Path $hostConfig 'purge-log.txt')) -contains [string]$log[0].cwd) "$($pair.Name) purges exactly its projected project path"
        Assert-True (-not [bool]$log[0].interaction_visible) "$($pair.Name) projection never exposes interaction.json"
        Assert-True (-not (Test-Path -LiteralPath $result.evidence.execution_paths.physical_working_directory)) "$($pair.Name) projection is removed"
    }
    Assert-True ($withResult.session.id -ne $withoutResult.session.id) 'paired arms use distinct fresh sessions'
    Assert-True ([bool](Read-FakeLog -TestRun $with)[0].staged_skill_visible) 'with_skill keeps the staged skill path referenced by the prompt'
    Assert-True (-not [bool](Read-FakeLog -TestRun $without)[0].staged_skill_visible) 'without_skill has no staged skill'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $with.Repo '.claude'))) 'no native skill is injected into or synced back to the logical repo'

    # Fail-closed scenarios.
    foreach ($case in @(
            @{ Scenario = 'model-mismatch'; Configuration = 'without_skill'; Status = 'incompatible'; Pattern = 'instead of the requested' },
            @{ Scenario = 'session-mismatch'; Configuration = 'without_skill'; Status = 'incompatible'; Pattern = 'session other than' },
            @{ Scenario = 'candidate-leak'; Configuration = 'without_skill'; Status = 'incompatible'; Pattern = 'without_skill .* listed the candidate' },
            @{ Scenario = 'candidate-leak'; Configuration = 'with_skill'; Status = 'incompatible'; Pattern = 'with_skill .* listed the candidate' },
            @{ Scenario = 'ambient-leak'; Configuration = 'without_skill'; Status = 'incompatible'; Pattern = 'host user skills despite --safe-mode: ambient-skill' },
            @{ Scenario = 'error'; Configuration = 'without_skill'; Status = 'failed'; Pattern = 'error_during_execution' }
        )) {
        $run = New-TestRun -IterationDirectory $iteration -EvalName $case.Scenario -Configuration $case.Configuration -Scenario $case.Scenario
        $result = Invoke-ClaudeRunner -Command execute -RunPath $run.Path -ProfilePath $profilePath
        Assert-Equal $case.Status $result.status "$($case.Scenario) fails closed"
        Assert-True ([string]$result.exit.failure.message -match $case.Pattern) "$($case.Scenario) explains the failure: $($result.exit.failure.message)"
        Assert-True ($result.final_response.status -ne 'available') "$($case.Scenario) never reports a gradeable response"
    }

    $timeoutProfile = Join-Path $iteration 'timeout-profile.json'
    $timeoutData = Read-RunnerJson -Path $profilePath; $timeoutData.timeout_seconds = 3
    Write-TestJson -Path $timeoutProfile -Value $timeoutData
    $timeoutRun = New-TestRun -IterationDirectory $iteration -EvalName 'timeout' -Configuration without_skill -Scenario timeout
    $timeoutResult = Invoke-ClaudeRunner -Command execute -RunPath $timeoutRun.Path -ProfilePath $timeoutProfile
    Assert-Equal 'timed_out' $timeoutResult.status 'a session exceeding timeout_seconds is terminated and reported as timed_out'

    $aliasProfile = Join-Path $iteration 'alias-profile.json'
    $aliasData = Read-RunnerJson -Path $profilePath; $aliasData.model = 'opus'
    Write-TestJson -Path $aliasProfile -Value $aliasData
    $aliasPreflight = Invoke-ClaudeRunner -Command preflight -RunPath $without.Path -ProfilePath $aliasProfile
    Assert-Equal 'incompatible' $aliasPreflight.status 'model aliases cannot satisfy the exact model lock'

    # Scripted interaction continues the exact same session.
    $interaction = [ordered]@{ schema = (Get-RunnerSchemaNames).Interaction; mode = 'scripted'; turns = @([ordered]@{ role = 'user'; source = 'prompt.md' }, [ordered]@{ role = 'user'; content = 'Yes, proceed.' }) }
    $scripted = New-TestRun -IterationDirectory $iteration -EvalName 'scripted' -Configuration with_skill -Interaction $interaction
    $scriptedResult = Invoke-ClaudeRunner -Command execute -RunPath $scripted.Path -ProfilePath $profilePath
    Assert-Equal 'completed' $scriptedResult.status 'scripted interaction completes'
    [void](Assert-InteractionResultEvidence -ExecutionResult $scriptedResult -RunData (Resolve-RunContract -RunPath $scripted.Path))
    $scriptedLog = @(Read-FakeLog -TestRun $scripted)
    Assert-Equal 2 $scriptedLog.Count 'scripted interaction runs one invocation per turn'
    Assert-Equal $scriptedResult.session.id @($scriptedLog[1].arguments)[[Array]::IndexOf(@($scriptedLog[1].arguments), '--resume') + 1] 'turn 2 resumes the exact runner-assigned session'
    Assert-True (@($scriptedLog[1].arguments) -notcontains '--session-id') 'turn 2 never starts a second session'
    Assert-Equal 'Claude fixture final response turn 2' $scriptedResult.final_response.text 'the final response is the last assistant turn'

    # timeout_seconds is per turn: two ~5-second turns under an 8-second
    # timeout exceed one shared deadline but fit the per-turn budget.
    $slowProfile = Join-Path $iteration 'slow-turns-profile.json'
    $slowData = Read-RunnerJson -Path $profilePath; $slowData.timeout_seconds = 8
    Write-TestJson -Path $slowProfile -Value $slowData
    $slowScripted = New-TestRun -IterationDirectory $iteration -EvalName 'slow-turns' -Configuration without_skill -Scenario slow-turns -Interaction $interaction
    $slowResult = Invoke-ClaudeRunner -Command execute -RunPath $slowScripted.Path -ProfilePath $slowProfile
    Assert-Equal 'completed' $slowResult.status 'each scripted turn receives the full timeout_seconds rather than the remainder of a shared deadline'
    Assert-Equal 2 @(Read-FakeLog -TestRun $slowScripted).Count 'both slow scripted turns ran'
    Assert-Equal 210 (Get-RunnerExecutionOverheadAllowanceSeconds -Runner 'claude') 'Claude execute budgets repeated preflight, projection sync, and session purge outside the model deadline'
    Assert-True ((Get-ClaudeExecutionOverheadAllowanceSeconds) -ge (Get-RunnerPreflightTimeoutSeconds) + (Get-ClaudeSessionPurgeTimeoutSeconds)) 'the Claude overhead allowance covers the preflight and purge bounds'

    Add-ReadinessFixtureExecutables -Bin $fakeBin
    $probe = { param($path) Invoke-ClaudeRunner -Command preflight -RunPath $path -ProfilePath $profilePath }
    foreach ($evalId in 138, 139) {
        $arms = @(foreach ($mode in 'with_skill', 'without_skill') {
            $case = New-TestRun -IterationDirectory $iteration -EvalName "readiness-$evalId" -Configuration $mode
            New-ReadinessFixtureRun -TestRun $case -EvalId $evalId
        })
        Assert-ReadinessFixturePreflights -Arms $arms -Preflight $probe -Transport 'runner-process'
        foreach ($arm in $arms) {
            Assert-True (-not (Test-Path -LiteralPath (Join-Path $arm.Run.Repo 'claude-fake-cli-log.jsonl'))) 'Preflight must never invoke Claude print mode.'
        }
    }

    $changedArm = $arms[0]
    $originalDownload = [IO.File]::ReadAllBytes($changedArm.DownloadPath)
    Remove-Item -LiteralPath $changedArm.DownloadPath
    $missing = & $probe $changedArm.Run.Path
    Assert-Equal 'incompatible' $missing.status 'a missing download fails before any probe or model invocation'
    Assert-True ($missing.readiness[0].diagnostic -match 'csrun\.ps1') 'missing staged dependency diagnostic identifies the exact download'
    [IO.File]::WriteAllText($changedArm.DownloadPath, 'modified asset')
    $modified = & $probe $changedArm.Run.Path
    Assert-Equal 'incompatible' $modified.status 'a modified download fails before any probe or model invocation'
    Assert-True ($modified.readiness[0].diagnostic -match 'hash mismatch.*csrun\.ps1') 'modified staged dependency diagnostic identifies the hash and download'
    [IO.File]::WriteAllBytes($changedArm.DownloadPath, $originalDownload)

    $changedArm.Contract.prerequisites.probes[0].outputPattern = '^PowerShell 0\.'
    Write-RunnerJsonFile -Path $changedArm.Run.Path -Value $changedArm.Contract
    $badVersion = & $probe $changedArm.Run.Path
    Assert-Equal 'incompatible' $badVersion.status 'a wrong version fails readiness'
    $lastCheck = @($badVersion.readiness)[-1]
    Assert-True ($lastCheck.id -eq 'powershell' -and $lastCheck.diagnostic -match 'Observed: PowerShell 7' -and $lastCheck.remediation) 'version failure states the observed output and remediation'
    $changedArm.Contract.prerequisites.executables += 'agentic-nonexistent-prerequisite'
    Write-RunnerJsonFile -Path $changedArm.Run.Path -Value $changedArm.Contract
    $missingExecutable = & $probe $changedArm.Run.Path
    Assert-Equal 'incompatible' $missingExecutable.status 'a missing executable fails even without a custom probe'
    Assert-Equal 'executable:agentic-nonexistent-prerequisite' @($missingExecutable.readiness)[-1].id 'missing executable diagnostic names the application'

    Write-Host 'Claude Code runner conformance: PASS'
} finally {
    $env:PATH = $originalPath
    $env:CLAUDE_CODE_OAUTH_TOKEN = $originalToken
    $env:ANTHROPIC_API_KEY = $originalKey
    $env:CLAUDE_CONFIG_DIR = $originalConfig
    if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
