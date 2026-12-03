# The readiness logic lives in eval-readiness.cs. These functions only pass PowerShell values to it.
function ConvertTo-EvalReadinessJson {
    param([Parameter(Mandatory)][object]$Value)

    Import-EvalRunnerTypes
    ConvertTo-Json -InputObject $Value -Depth 32 -Compress
}

function Get-EvalDependencyTreeHash {
    param([Parameter(Mandatory)][string]$Root, [string[]]$ExcludeSegments = @())

    Import-EvalRunnerTypes
    [Agentic.Evals.EvalReadiness]::HashTree((Get-Item -LiteralPath $Root -Force -ErrorAction Stop).FullName, $ExcludeSegments)
}

function Assert-EvalStagedDependencies {
    param([string]$RunRoot, [object]$Contract)

    if ($null -eq (Get-JsonProperty -Object $Contract -Name 'prerequisites')) { return }
    $json = ConvertTo-EvalReadinessJson -Value $Contract
    try { [Agentic.Evals.EvalReadiness]::AssertStagedDependencies((Resolve-Path -LiteralPath $RunRoot).ProviderPath, $json) }
    catch { throw $_.Exception.GetBaseException().Message }
}

function Assert-EvalReadinessDeclarations {
    param([Parameter(Mandatory)][object]$Requirements)

    $json = ConvertTo-EvalReadinessJson -Value $Requirements
    try { [Agentic.Evals.EvalReadiness]::AssertDeclarations($json) }
    catch { throw $_.Exception.GetBaseException().Message }
}

function Get-EvalReadinessProbes {
    param(
        [Parameter(Mandatory)][object]$Run,
        [System.Collections.IDictionary]$Environment = (New-RunnerShellEnvironment -Run $Run),
        [string]$VisibleRunRoot = $Run.RunRoot
    )

    $json = ConvertTo-EvalReadinessJson -Value $Run.Contract
    try { [Agentic.Evals.EvalReadiness]::CreateProbes($json, $Environment, $VisibleRunRoot) }
    catch { throw $_.Exception.GetBaseException().Message }
}

function New-EvalReadinessObservation {
    param([Parameter(Mandatory)][object]$Probe, [object]$Response, [string]$Transport = 'codex-command-exec')

    Import-EvalRunnerTypes
    $result = Get-JsonProperty -Object $Response -Name 'result'
    $errorMessage = [string](Get-JsonProperty -Object (Get-JsonProperty -Object $Response -Name 'error') -Name 'message')
    [Agentic.Evals.EvalReadiness]::Observe($Probe, (Get-JsonProperty -Object $result -Name 'exitCode'),
        [string](Get-JsonProperty -Object $result -Name 'stdout'), [string](Get-JsonProperty -Object $result -Name 'stderr'), $errorMessage, $Transport)
}

function Add-EvalReadinessFailureReasons {
    param([object[]]$Readiness, [System.Collections.Generic.List[string]]$Reasons)

    foreach ($observation in $Readiness | Where-Object status -ne 'ready') {
        $Reasons.Add("Infrastructure blocked at '$($observation.id)' (command: $($observation.command -join ' '), exit: $($observation.exit_code)): $($observation.diagnostic) $($observation.remediation)")
    }
}

function Get-EvalStagedReadinessFailure {
    param([Parameter(Mandatory)][object]$Run, [switch]$VerifyFixture)

    if ($null -eq (Get-JsonProperty -Object $Run.Contract -Name 'prerequisites')) { return }
    $json = ConvertTo-EvalReadinessJson -Value $Run.Contract
    $fixtureHash = if ($VerifyFixture) { $Run.FixtureHash }
    $failure = [Agentic.Evals.EvalReadiness]::FindStagedFailure($Run.RunRoot, $Run.WorkingDirectoryPath, $VerifyFixture.IsPresent, $fixtureHash, $json)
    if ($null -ne $failure) { return $failure }
}

function New-EvalReadinessFailureResult {
    param($Descriptor, $Inputs, [object[]]$Readiness, [string]$SessionId, [datetime]$Started)

    $reasons = [System.Collections.Generic.List[string]]::new()
    Add-EvalReadinessFailureReasons -Readiness $Readiness -Reasons $reasons
    $finished = [datetime]::UtcNow
    return New-ExecutionResult -Descriptor $Descriptor -Profile $Inputs.Profile -Run $Inputs.Run -Status incompatible -FinalResponseReason 'infrastructure_blocked' -StartedUtc $Started.ToString('o') -FinishedUtc $finished.ToString('o') -Failure (New-ExecutionFailure -Code 'infrastructure_blocked' -Message ($reasons -join ' ')) -SessionId $SessionId -IsolationCapabilities ([ordered]@{}) -IsolationMechanisms @('preflight-only') -Evidence ([ordered]@{ readiness = $Readiness; resume = $false }) -AttemptCount 1
}

function Invoke-EvalProjectedReadiness {
    param(
        [Parameter(Mandatory)][object]$Run,
        [System.Collections.IDictionary]$Environment,
        [object]$Sandbox,
        [object]$SandboxCommand,
        [string]$SandboxProfile
    )

    if (-not (Test-JsonProperty -Object $Run.Contract -Name 'prerequisites')) { return }
    if ($null -eq $Environment) { $Environment = New-RunnerShellEnvironment -Run $Run }
    $visibleRunRoot = $Run.RunRoot
    $visibleEnvironment = $Environment
    $file = $shell = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
    $prefix = @()
    if ($null -ne $Sandbox -and $IsLinux) {
        $visibleRunRoot = '/run'
        $visibleEnvironment = ConvertTo-LinuxEvalSandboxEnvironment -Environment $Environment -RunRoot $Run.RunRoot
        $file = $Sandbox.FileName
        $prefix = @(Get-LinuxEvalSandboxArguments -Inputs @{ Run = $Run } -CommandInfo $SandboxCommand -InsideEnvironment $visibleEnvironment -Command @($shell))
    } elseif ($SandboxProfile) {
        $file = $Sandbox.FileName
        $prefix = @('-f', $SandboxProfile, '--', $shell)
    }
    $json = ConvertTo-EvalReadinessJson -Value $Run.Contract
    try {
        [Agentic.Evals.EvalReadiness]::Run($json, $Run.RunRoot, $Run.WorkingDirectoryPath, $visibleRunRoot, $Environment, $visibleEnvironment,
            $file, [string[]]$prefix, 1000 * (Get-EvalReadinessTimeoutSeconds))
    } catch { throw $_.Exception.GetBaseException().Message }
}

function Get-ObservedSkillReferenceReads {
    param([object[]]$Commands, [string]$SkillRoot)

    if (-not $SkillRoot -or -not (Test-Path -LiteralPath (Join-Path $SkillRoot 'references') -PathType Container)) { return }
    foreach ($resource in Get-ChildItem -LiteralPath (Join-Path $SkillRoot 'references') -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($SkillRoot, $resource.FullName).Replace('\', '/')
        $pathPattern = '(?i)(?:^|[/\s''"])' + [regex]::Escape($relative) + '(?=$|[\s''";|)])'
        foreach ($command in $Commands) {
            $text = ([string](Get-JsonProperty -Object $command -Name 'command')).Replace('\', '/')
            if ((Get-JsonProperty -Object $command -Name 'exit_code') -eq 0 -and
                (Get-JsonProperty -Object $command -Name 'output_bytes' -Default 0) -gt 0 -and
                $text -match '(?i)\b(Get-Content|cat|sed|head|tail|bat|gc|type)\b[^;|\r\n]*' -and
                $Matches[0] -match $pathPattern) {
                $relative
                break
            }
        }
    }
}
