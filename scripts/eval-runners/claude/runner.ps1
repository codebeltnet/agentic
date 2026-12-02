<#!
.SYNOPSIS
    Claude Code Eval Runner adapter (Codebelt Reference harness).

.DESCRIPTION
    This is the only place where Claude Code CLI flags, environment isolation,
    and stream-json event parsing are defined. The runner owns one fresh,
    headless Claude Code session per eval arm (`claude -p --output-format
    stream-json`), the same native non-interactive surface Anthropic's
    skill-creator uses for its own `claude -p` evaluation runs.

    The eval is meant to run inside the harness: each session authenticates
    with the same Claude Code login the Eval Orchestrator already uses (the
    host Claude configuration directory), so no credential has to be exported.
    `--safe-mode` disables every customization that configuration carries
    (CLAUDE.md, user and project skills, plugins, hooks, MCP servers, agents,
    output styles) while auth and model selection keep working, and
    `--setting-sources project,local` excludes user settings. Each arm runs
    from a fresh physical projection outside the source repository and the
    prepared run, so its per-project session state starts empty; the runner
    deletes that state with `claude purge` afterwards. HOME and the tool
    environment stay isolated per arm.

    The with_skill candidate reaches the session only through its inlined
    entry point and staged skill/<name>/ copy; no native skill is installed in
    either arm. The exact model, session id, working directory, and the absence
    of the candidate and of any host user skill in the native catalogue are
    verified from Claude Code's own stream-json events, never from assistant
    text. describe and preflight are model-free.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('describe', 'preflight', 'execute')]
    [string]$Command,

    [string]$Run,
    [string]$Profile
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot '..\runner-common.ps1')

$descriptor = [ordered]@{
    schema = (Get-RunnerSchemaNames).Descriptor
    protocol_version = (Get-RunnerSchemaNames).Protocol
    name = 'claude'
    version = '0.13.3'
    platforms = @('windows', 'linux', 'macos')
    harness = [ordered]@{ name = 'Claude Code'; version = 'unavailable' }
    capabilities = [ordered]@{
        single_turn = 'supported'
        # Later scripted turns continue the exact runner-assigned session with
        # --resume <session-id>; every turn's events must report that id.
        scripted_multi_turn_same_session = 'conditional'
        fresh_context = 'supported'
        isolated_home_config = 'supported'
        isolated_working_directory = 'supported'
        filesystem_confinement = 'unsupported'
        ambient_candidate_skill_exclusion = 'supported'
        candidate_skill_exposure = 'supported'
        prompt_fidelity = 'supported'
        model_configuration_lock = 'supported'
        response_capture = 'supported'
        transcript_event_capture = 'supported'
        token_telemetry = 'conditional'
        cache_token_telemetry = 'conditional'
        tool_call_telemetry = 'supported'
        command_evidence = 'conditional'
        file_evidence = 'conditional'
        cost_telemetry = 'conditional'
        native_skill_activation_evidence = 'conditional'
        # Runner-owned transport: one fresh `claude -p` process per arm with a
        # runner-assigned --session-id. Terminal stream-json evidence proves the
        # concrete session, model, cwd, and skill catalogue, so these remain
        # conditional until that evidence arrives.
        native_worker_delegation = 'conditional'
        delegated_worker_full_capability = 'conditional'
        delegated_worker_model_lock = 'conditional'
        delegated_worker_working_directory = 'conditional'
        delegated_worker_result_capture = 'conditional'
        delegated_worker_capacity_signal = 'conditional'
    }
    delegation = [ordered]@{
        dispatch_owner = 'runner'
        mode = 'native_worker'
        mechanism = 'Runner-owned Claude Code headless session (claude -p --output-format stream-json): the runner starts one fresh foreground process with a runner-assigned --session-id and verifies the session, model, and working directory from the structured init/assistant/result events'
        worker_role = 'primary-session'
        full_capability = 'conditional'
        model_lock = 'conditional'
        working_directory = 'conditional'
        result_capture = 'conditional'
        capacity = 'harness_authoritative'
        nested_model_execution = $false
    }
    supported_telemetry = @('transcript_event_capture', 'token_telemetry', 'cache_token_telemetry', 'tool_call_telemetry', 'command_evidence', 'cost_telemetry', 'native_skill_activation_evidence')
    configuration_profiles = @('isolated-default')
    tool_profiles = @('default')
}

# Optional documented credentials are passed through only when the harness
# itself was started with them; the default is the harness's own login.
$script:ClaudeAuthenticationVariables = @('ANTHROPIC_API_KEY', 'CLAUDE_CODE_OAUTH_TOKEN')
$script:ClaudeRequiredHelpTokens = @('--print', '--output-format', 'stream-json', '--verbose', '--model', '--session-id', '--permission-mode', 'bypassPermissions', '--setting-sources', '--strict-mcp-config', '--safe-mode')

function Write-ProtocolError {
    param([string]$Message)

    [Console]::Error.WriteLine($Message)
    exit 2
}

function Get-ClaudeReference {
    $path = Join-Path $PSScriptRoot 'reference.json'
    return Read-RunnerJson -Path $path
}

function Resolve-ClaudeInputs {
    if ([string]::IsNullOrWhiteSpace($Run) -or [string]::IsNullOrWhiteSpace($Profile)) {
        throw 'preflight and execute require -Run and -Profile.'
    }
    return [pscustomobject]@{
        Run = Resolve-RunContract -RunPath $Run -DeferStagedDependencyValidation
        Profile = Resolve-ExecutionProfile -ProfilePath $Profile
    }
}

function Get-ClaudeDescriptor {
    $copy = [ordered]@{}
    foreach ($key in $descriptor.Keys) { $copy[$key] = $descriptor[$key] }
    $commandInfo = Resolve-ExternalCommand -Name 'claude'
    $version = 'unavailable'
    if ($null -ne $commandInfo) {
        $version = [string](Get-ExternalCommandVersion -CommandInfo $commandInfo).Version
    }
    $copy.harness = [ordered]@{ name = 'Claude Code'; version = $version }
    return $copy
}

function Get-ClaudeCandidateSkillName {
    param([Parameter(Mandatory = $true)][object]$Run)

    if (-not [bool]$Run.CandidateSkillExposed) { return $null }
    $skillName = [System.IO.Path]::GetFileName(([System.IO.Path]::GetFullPath([string]$Run.SkillDirectoryPath)).TrimEnd([char[]]@('\', '/')))
    if ($skillName -notmatch '^[a-z0-9][a-z0-9-]*$') {
        throw "Claude Code prepared candidate skill directory has an unsupported native skill name: '$skillName'."
    }
    return $skillName
}

function Get-ClaudeHelpText {
    param([Parameter(Mandatory = $true)][object]$CommandInfo)

    $environment = New-RunnerProbeEnvironment
    $work = Join-Path ([string]$environment['TEMP']) ('agentic-claude-help-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    try {
        $process = Invoke-RunnerProcess -FileName $CommandInfo.FileName -ArgumentList (@($CommandInfo.Prefix) + @('--help')) -WorkingDirectory $work -Environment $environment -TimeoutSeconds 30
        if ($process.TimedOut -or $process.ExitCode -ne 0) { return $null }
        return [string]::Join("`n", @($process.Stdout, $process.Stderr))
    } finally {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Get-ClaudeHostConfigDirectory {
    # The Claude Code configuration the harness itself runs with: an explicit
    # CLAUDE_CONFIG_DIR, otherwise the documented default ~/.claude.
    $configured = [Environment]::GetEnvironmentVariable('CLAUDE_CONFIG_DIR')
    if (-not [string]::IsNullOrWhiteSpace($configured)) { return [System.IO.Path]::GetFullPath($configured) }
    return Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)) '.claude'
}

function Get-ClaudeHostUserSkillNames {
    param([Parameter(Mandatory = $true)][string]$ConfigDirectory)

    $skillsRoot = Join-Path $ConfigDirectory 'skills'
    if (-not (Test-Path -LiteralPath $skillsRoot -PathType Container)) { return @() }
    return @(Get-ChildItem -LiteralPath $skillsRoot -Directory -Force | ForEach-Object { $_.Name })
}

function Get-ClaudeSourceRepositoryRoot {
    param([Parameter(Mandatory = $true)][string]$RunRoot)

    foreach ($start in @($RunRoot, $PSScriptRoot)) {
        $current = [System.IO.Path]::GetFullPath([string]$start)
        while (-not [string]::IsNullOrWhiteSpace($current)) {
            if (Test-Path -LiteralPath (Join-Path $current '.git')) { return $current }
            $parent = Split-Path -Parent $current
            if ([string]::IsNullOrWhiteSpace($parent) -or [string]::Equals($parent, $current, [StringComparison]::OrdinalIgnoreCase)) { break }
            $current = $parent
        }
    }
    return $null
}

function Get-ClaudeProjectionParent {
    <#
      Chooses a writable projection parent outside the prepared run and the
      source repository, so the session never starts inside this checkout.
      Ancestor CLAUDE.md discovery is disabled by --safe-mode.
    #>
    param([Parameter(Mandatory = $true)][object]$Run)

    $sourceRoot = Get-ClaudeSourceRepositoryRoot -RunRoot $Run.RunRoot
    $candidates = [System.Collections.Generic.List[string]]::new()
    $candidates.Add([System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()))
    foreach ($folder in @([Environment+SpecialFolder]::LocalApplicationData, [Environment+SpecialFolder]::CommonApplicationData)) {
        $path = [Environment]::GetFolderPath($folder)
        if (-not [string]::IsNullOrWhiteSpace($path)) { $candidates.Add([System.IO.Path]::GetFullPath($path)) }
    }
    $rejections = [System.Collections.Generic.List[string]]::new()
    foreach ($candidate in @($candidates | Select-Object -Unique)) {
        if ($null -ne $sourceRoot -and (Test-PathInside -BasePath $sourceRoot -CandidatePath $candidate)) { $rejections.Add("$candidate is inside the source repository"); continue }
        if (Test-PathInside -BasePath $Run.RunRoot -CandidatePath $candidate) { $rejections.Add("$candidate is inside the prepared run"); continue }
        if (-not (Test-RunnerDirectoryWritable -Path $candidate)) { $rejections.Add("$candidate is not writable"); continue }
        return [pscustomobject]@{ Path = $candidate; SourceRepositoryRoot = $sourceRoot; Rejections = @($rejections) }
    }
    return [pscustomobject]@{ Path = $null; SourceRepositoryRoot = $sourceRoot; Rejections = @($rejections) }
}

function Get-ClaudeCapabilityMap {
    param([Parameter(Mandatory = $true)][object]$Inputs)

    $capabilities = [ordered]@{}
    foreach ($name in @(Get-JsonPropertyNames -Object $descriptor.capabilities)) {
        $capabilities[$name] = [string](Get-JsonProperty -Object $descriptor.capabilities -Name $name)
    }
    $capabilities['candidate_skill_exposure'] = if ($Inputs.Run.CandidateSkillExposed) { 'supported' } else { 'excluded' }
    if ($null -ne $Inputs.Run.Interaction) { $capabilities['scripted_multi_turn_same_session'] = 'supported' }
    return $capabilities
}

function Get-ClaudePreflight {
    param([Parameter(Mandatory = $true)][object]$Inputs, [switch]$Execution)

    $checks = [System.Collections.Generic.List[object]]::new()
    $reasons = [System.Collections.Generic.List[string]]::new()
    $warnings = [System.Collections.Generic.List[string]]::new()
    $profile = $Inputs.Profile
    $run = $Inputs.Run
    $reference = Get-ClaudeReference
    $effectiveDescriptor = Get-ClaudeDescriptor

    if ($profile.Runner -ne 'claude') {
        $reasons.Add("execution-profile.json selects '$($profile.Runner)' rather than claude.")
    } else {
        $checks.Add((New-PreflightCheck -Name 'runner_selection' -Status passed -Detail 'The selected runner is claude.'))
    }
    if ($profile.ConfigurationProfile -notin @($descriptor.configuration_profiles)) { $reasons.Add("configuration_profile '$($profile.ConfigurationProfile)' is not supported by claude.") }
    if ($profile.ToolProfile -notin @($descriptor.tool_profiles)) { $reasons.Add("tool_profile '$($profile.ToolProfile)' is not supported by claude.") }

    if ([string]$profile.Model -notmatch [string]$reference.model_selector_pattern) {
        $reasons.Add("Claude Code model '$($profile.Model)' is not a full Claude model id. Aliases such as 'opus' resolve to a moving target and cannot satisfy the exact model lock; pass a full id such as '$($reference.model)'.")
    } else {
        $checks.Add((New-PreflightCheck -Name 'model_selector' -Status passed -Detail ([string]$profile.Model)))
    }
    $effort = [string]$profile.ReasoningEffort
    if (-not [string]::IsNullOrWhiteSpace($effort) -and $effort -notin @($reference.reasoning_efforts)) {
        $reasons.Add("Claude Code effort '$effort' is not one of: $(@($reference.reasoning_efforts) -join ', ').")
    }

    if ($null -ne $run.Interaction) {
        foreach ($turn in @($run.Interaction.turns)) {
            $source = [string](Get-JsonProperty -Object $turn -Name 'source' -Default '')
            if ([string]::IsNullOrWhiteSpace($source)) { continue }
            $sourcePath = Resolve-ContainedPath -BasePath $run.RunRoot -RelativePath $source -FieldName 'interaction turn source' -Kind File
            if ((Test-PathInside -BasePath $run.WorkingDirectoryPath -CandidatePath $sourcePath) -or (Test-PathInside -BasePath $run.HomeDirectoryPath -CandidatePath $sourcePath)) {
                $reasons.Add("Scripted turn source '$source' lies inside the worker-visible repo/ or home/ and would expose a future turn early.")
            }
        }
    }
    $commandInfo = Resolve-ExternalCommand -Name 'claude'
    if ($null -eq $commandInfo) {
        $reasons.Add('Claude Code CLI (claude) is not available on PATH.')
    } else {
        $version = [string]$effectiveDescriptor.harness.version
        if ($version -eq 'unavailable') { $reasons.Add('Claude Code CLI did not report a version.') } else { $checks.Add((New-PreflightCheck -Name 'harness_version' -Status passed -Detail $version)) }
        $help = Get-ClaudeHelpText -CommandInfo $commandInfo
        $requiredTokens = @($script:ClaudeRequiredHelpTokens) + @(if (-not [string]::IsNullOrWhiteSpace($effort)) { '--effort' }) + @(if ($null -ne $run.Interaction) { '--resume' })
        $missing = @(if ($null -eq $help) { $requiredTokens } else { $requiredTokens | Where-Object { -not $help.Contains($_) } })
        if ($missing.Count -gt 0) {
            $reasons.Add("The installed Claude Code CLI does not advertise required headless options: $($missing -join ', ').")
        } else {
            $checks.Add((New-PreflightCheck -Name 'headless_surface' -Status passed -Detail 'claude --help advertises every required headless option.'))
        }
    }

    # Authentication is the harness's own Claude Code login. Whether that login
    # is valid can only be proven by a model call, so preflight checks the
    # configuration exists and execution reports an auth failure as failed.
    $hostConfig = Get-ClaudeHostConfigDirectory
    $environmentCredential = Test-EnvironmentVariablePresent -Names $script:ClaudeAuthenticationVariables
    if (-not (Test-Path -LiteralPath $hostConfig -PathType Container) -and -not $environmentCredential) {
        $reasons.Add("Claude Code has no configuration for this user at '$hostConfig'. Run the eval from a signed-in Claude Code harness (or sign in with ``claude auth login``).")
    } else {
        $checks.Add((New-PreflightCheck -Name 'harness_login' -Status passed -Detail ("Sessions use the harness's Claude Code login from '$hostConfig'" + $(if ($environmentCredential) { '; a documented environment credential set on the harness is passed through.' } else { '.' }))))
    }

    $parent = Get-ClaudeProjectionParent -Run $run
    if ($null -eq $parent.Path) {
        $reasons.Add("No writable projection parent outside the source repository and prepared run is available: $($parent.Rejections -join '; ').")
    } else {
        $checks.Add((New-PreflightCheck -Name 'projection_parent' -Status passed -Detail ([string]$parent.Path)))
    }
    $checks.Add((New-PreflightCheck -Name 'candidate_skill_boundary' -Status passed -Detail "candidate_skill_exposed=$($run.CandidateSkillExposed); --safe-mode disables every native skill, so the candidate reaches only the with_skill prompt and staged skill/ copy."))
    $warnings.Add('Filesystem isolation is pragmatic: Claude Code runs with bypassPermissions inside the projection without an outer hard sandbox.')

    $readiness = @(Get-EvalStagedReadinessFailure -Run $run -VerifyFixture)
    if ($readiness.Count -eq 0 -and $reasons.Count -eq 0 -and -not $Execution -and (Test-JsonProperty -Object $run.Contract -Name 'prerequisites')) {
        $projection = New-ClaudeProjection -Inputs $Inputs
        try { $readiness = @(Invoke-EvalProjectedReadiness -Run $projection.Run) }
        finally { Remove-ClaudeProjection -Projection $projection }
    }
    Add-EvalReadinessFailureReasons -Readiness $readiness -Reasons $reasons
    $document = New-PreflightDocument -Descriptor $effectiveDescriptor -Profile $profile -Run $run -Compatible ($reasons.Count -eq 0) -Checks @($checks) -Mechanisms @('claude -p --output-format stream-json', 'runner-assigned --session-id', 'harness Claude Code login', '--safe-mode', '--setting-sources project,local', '--strict-mcp-config', 'fresh projection outside the source repository', 'claude purge of per-arm session state', 'prompt on stdin') -ResolvedCapabilities (Get-ClaudeCapabilityMap -Inputs $Inputs) -Warnings @($warnings) -Reasons @($reasons)
    if ($readiness.Count -gt 0) { $document.readiness = $readiness }
    return $document
}

function Copy-ClaudeTree {
    param([string]$Source, [string]$Destination)

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    if (-not (Test-Path -LiteralPath $Source -PathType Container)) { return }
    $reparse = [System.IO.FileAttributes]::ReparsePoint
    foreach ($item in @(Get-ChildItem -LiteralPath $Source -Recurse -Force)) {
        if (($item.Attributes -band $reparse) -ne 0) { throw "Claude Code projection refuses reparse-point input '$($item.FullName)'." }
        $target = Join-Path $Destination ([System.IO.Path]::GetRelativePath($Source, $item.FullName))
        if ($item.PSIsContainer) { New-Item -ItemType Directory -Path $target -Force | Out-Null }
        else { New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null; Copy-Item -LiteralPath $item.FullName -Destination $target -Force }
    }
}

function Get-ClaudeFileSet {
    param([string]$Root)

    if (-not (Test-Path -LiteralPath $Root -PathType Container)) { return @() }
    return @(Get-ChildItem -LiteralPath $Root -Recurse -File -Force | ForEach-Object { [System.IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/') } | Sort-Object)
}

function New-ClaudeProjection {
    param([Parameter(Mandatory = $true)][object]$Inputs)

    $parent = Get-ClaudeProjectionParent -Run $Inputs.Run
    if ($null -eq $parent.Path) { throw "Claude Code could not select a clean projection parent: $($parent.Rejections -join '; ')." }
    $root = Join-Path $parent.Path ('agentic-claude-projection-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    try {
        $repo = Join-Path $root 'repo'
        $homeDirectory = Join-Path $root 'home'
        Copy-ClaudeTree -Source $Inputs.Run.WorkingDirectoryPath -Destination $repo
        Copy-ClaudeTree -Source $Inputs.Run.HomeDirectoryPath -Destination $homeDirectory
        $dependencies = Join-Path $Inputs.Run.RunRoot 'dependencies'
        if (Test-Path -LiteralPath $dependencies -PathType Container) {
            Copy-ClaudeTree -Source $dependencies -Destination (Join-Path $root 'dependencies')
        }
        $skillName = Get-ClaudeCandidateSkillName -Run $Inputs.Run
        if ($null -ne $skillName -and -not (Test-PathInside -BasePath $dependencies -CandidatePath $Inputs.Run.SkillDirectoryPath)) {
            Copy-ClaudeTree -Source $Inputs.Run.SkillDirectoryPath -Destination (Join-Path $root ([System.IO.Path]::GetRelativePath($Inputs.Run.RunRoot, $Inputs.Run.SkillDirectoryPath)))
        }
        return [pscustomobject]@{
            Root = $root
            Parent = $parent.Path
            PhysicalWorkingDirectory = $repo
            PhysicalHomeDirectory = $homeDirectory
            ConfigDirectory = Get-ClaudeHostConfigDirectory
            CandidateSkillName = $skillName
            InitialLogicalFiles = @(Get-ClaudeFileSet -Root $Inputs.Run.WorkingDirectoryPath)
            Run = [pscustomobject]@{
                RunRoot = $root
                WorkingDirectoryPath = $repo
                HomeDirectoryPath = $homeDirectory
                Contract = $Inputs.Run.Contract
            }
        }
    } catch {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
        throw
    }
}

function Sync-ClaudeProjection {
    <# Copies task output (changed, created, and deleted files) back to the logical repo. #>
    param([Parameter(Mandatory = $true)][object]$Projection, [Parameter(Mandatory = $true)][string]$LogicalRepository)

    $physical = [string]$Projection.PhysicalWorkingDirectory
    foreach ($relative in @($Projection.InitialLogicalFiles)) {
        if (-not (Test-Path -LiteralPath (Join-Path $physical $relative) -PathType Leaf)) {
            $logical = Join-Path $LogicalRepository $relative
            if (Test-Path -LiteralPath $logical -PathType Leaf) { Remove-Item -LiteralPath $logical -Force }
        }
    }
    foreach ($relative in @(Get-ClaudeFileSet -Root $physical)) {
        $logical = Join-Path $LogicalRepository $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $logical) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $physical $relative) -Destination $logical -Force
    }
}

function Remove-ClaudeProjection {
    param([Parameter(Mandatory = $true)][object]$Projection)

    $root = [System.IO.Path]::GetFullPath([string]$Projection.Root)
    if (-not (Test-PathInside -BasePath ([string]$Projection.Parent) -CandidatePath $root) -or [System.IO.Path]::GetFileName($root) -notmatch '^agentic-claude-projection-[0-9a-f]+$') {
        throw "Refusing to remove a Claude Code projection outside its validated parent: '$root'."
    }
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

function New-ClaudeEnvironment {
    param([Parameter(Mandatory = $true)][object]$Projection, [Parameter(Mandatory = $true)][object]$Inputs)

    $additional = @{
        CLAUDE_CONFIG_DIR = [string]$Projection.ConfigDirectory
        # Pins subagents spawned inside the arm to the same model, so the model
        # lock covers the whole session rather than only the primary loop.
        CLAUDE_CODE_SUBAGENT_MODEL = [string]$Inputs.Profile.Model
        CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC = '1'
        DISABLE_AUTOUPDATER = '1'
    }
    $gitBash = [Environment]::GetEnvironmentVariable('CLAUDE_CODE_GIT_BASH_PATH')
    if (-not [string]::IsNullOrWhiteSpace($gitBash)) { $additional['CLAUDE_CODE_GIT_BASH_PATH'] = $gitBash }
    return New-RunnerEnvironment -Run $Projection.Run -AuthenticationVariables $script:ClaudeAuthenticationVariables -Additional $additional
}

function Invoke-ClaudeSessionPurge {
    <#
      Deletes the per-arm project data (transcripts, tasks, file history, and the
      ~/.claude.json project entry) that the sessions wrote into the harness's
      Claude Code configuration. Model-free; failures are reported, not hidden.
    #>
    param([Parameter(Mandatory = $true)][object]$Projection, [Parameter(Mandatory = $true)][System.Collections.IDictionary]$Environment)

    try {
        $commandInfo = Resolve-ExternalCommand -Name 'claude'
        $process = Invoke-RunnerProcess -FileName $commandInfo.FileName -ArgumentList (@($commandInfo.Prefix) + @('purge', [string]$Projection.PhysicalWorkingDirectory, '--yes')) -WorkingDirectory ([string]$Projection.Root) -Environment $Environment -TimeoutSeconds (Get-ClaudeSessionPurgeTimeoutSeconds)
        if ($process.TimedOut -or $process.ExitCode -ne 0) { return "failed: claude purge exited with $(if ($process.TimedOut) { 'timeout' } else { $process.ExitCode })" }
        return 'purged'
    } catch {
        return "failed: $($_.Exception.Message)"
    }
}

function New-ClaudeCliArguments {
    param([Parameter(Mandatory = $true)][object]$Inputs, [Parameter(Mandatory = $true)][string]$SessionId, [switch]$Resume)

    $sessionArguments = if ($Resume) { @('--resume', $SessionId) } else { @('--session-id', $SessionId) }
    $arguments = @('-p', '--output-format', 'stream-json', '--verbose', '--model', [string]$Inputs.Profile.Model) + $sessionArguments + @('--permission-mode', 'bypassPermissions', '--safe-mode', '--setting-sources', 'project,local', '--strict-mcp-config')
    if (-not [string]::IsNullOrWhiteSpace([string]$Inputs.Profile.ReasoningEffort)) { $arguments += @('--effort', [string]$Inputs.Profile.ReasoningEffort) }
    return $arguments
}

function Get-ClaudeNameList {
    param([object]$Value)

    return @(@($Value) | Where-Object { $null -ne $_ } | ForEach-Object {
            if ($_ -is [string]) { [string]$_ } else { [string](Get-JsonProperty -Object $_ -Name 'name' -Default (Get-JsonProperty -Object $_ -Name 'path' -Default '')) }
        } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

function Read-ClaudeEventStream {
    param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$Text)

    $parsed = ConvertFrom-JsonLines -Text $Text
    $state = [ordered]@{
        ParseErrors = @($parsed.Errors)
        Inits = [System.Collections.Generic.List[object]]::new()
        Results = [System.Collections.Generic.List[object]]::new()
        SessionIds = [System.Collections.Generic.List[string]]::new()
        AssistantModels = [System.Collections.Generic.List[string]]::new()
        ToolCalls = 0
        Tools = [System.Collections.Generic.List[object]]::new()
        SkillActivations = [System.Collections.Generic.List[string]]::new()
        EventCounts = [ordered]@{}
        UnknownTypes = [System.Collections.Generic.List[string]]::new()
    }
    foreach ($event in @($parsed.Events)) {
        $type = [string](Get-JsonProperty -Object $event -Name 'type' -Default '')
        $subtype = [string](Get-JsonProperty -Object $event -Name 'subtype' -Default '')
        $key = if ([string]::IsNullOrWhiteSpace($subtype)) { $type } else { "$type/$subtype" }
        if ($state.EventCounts.Contains($key)) { $state.EventCounts[$key]++ } else { $state.EventCounts[$key] = 1 }
        $eventSession = [string](Get-JsonProperty -Object $event -Name 'session_id' -Default '')
        if (-not [string]::IsNullOrWhiteSpace($eventSession) -and $state.SessionIds -notcontains $eventSession) { $state.SessionIds.Add($eventSession) }
        switch ($type) {
            'system' { if ($subtype -eq 'init') { $state.Inits.Add($event) } }
            'result' { $state.Results.Add($event) }
            'assistant' {
                $message = Get-JsonProperty -Object $event -Name 'message' -Default $null
                $model = [string](Get-JsonProperty -Object $message -Name 'model' -Default '')
                if (-not [string]::IsNullOrWhiteSpace($model) -and $model -ne '<synthetic>' -and $state.AssistantModels -notcontains $model) { $state.AssistantModels.Add($model) }
                foreach ($block in @(Get-JsonProperty -Object $message -Name 'content' -Default @())) {
                    if ([string](Get-JsonProperty -Object $block -Name 'type' -Default '') -ne 'tool_use') { continue }
                    $state.ToolCalls++
                    $toolName = [string](Get-JsonProperty -Object $block -Name 'name' -Default '')
                    $state.Tools.Add([ordered]@{ tool = $toolName; subagent = -not [string]::IsNullOrWhiteSpace([string](Get-JsonProperty -Object $event -Name 'parent_tool_use_id' -Default '')) })
                    if ($toolName -eq 'Skill') {
                        $toolInput = Get-JsonProperty -Object $block -Name 'input' -Default $null
                        $skill = [string](Get-JsonProperty -Object $toolInput -Name 'skill' -Default (Get-JsonProperty -Object $toolInput -Name 'command' -Default ''))
                        if (-not [string]::IsNullOrWhiteSpace($skill)) { $state.SkillActivations.Add($skill) }
                    }
                }
            }
            { $_ -in @('user', 'stream_event', 'rate_limit_event') } { }
            default { if ($state.UnknownTypes -notcontains $key) { $state.UnknownTypes.Add($key) } }
        }
    }
    return [pscustomobject]$state
}

function New-ClaudeTokenTelemetry {
    param([object]$ResultEvent)

    $usage = Get-JsonProperty -Object $ResultEvent -Name 'usage' -Default $null
    if ($null -eq $usage) { return $null }
    $inputTokens = Get-JsonProperty -Object $usage -Name 'input_tokens' -Default $null
    $output = Get-JsonProperty -Object $usage -Name 'output_tokens' -Default $null
    if ($null -eq $inputTokens -or $null -eq $output) { return $null }
    $cacheCreation = [long](Get-JsonProperty -Object $usage -Name 'cache_creation_input_tokens' -Default 0)
    $cacheRead = [long](Get-JsonProperty -Object $usage -Name 'cache_read_input_tokens' -Default 0)
    # Claude reports uncached input separately from cache reads/writes, so the
    # explicit total counts every billed input bucket plus output.
    return [ordered]@{
        input_tokens = [long]$inputTokens
        cache_creation_input_tokens = $cacheCreation
        cached_input_tokens = $cacheRead
        output_tokens = [long]$output
        total_tokens = [long]$inputTokens + $cacheCreation + $cacheRead + [long]$output
    }
}

function Invoke-ClaudeExecute {
    param([Parameter(Mandatory = $true)][object]$Inputs)

    $preflight = Get-ClaudePreflight -Inputs $Inputs -Execution
    $started = [DateTime]::UtcNow
    $sessionId = [Guid]::NewGuid().ToString('D')
    $executionDescriptor = [ordered]@{}
    foreach ($key in $descriptor.Keys) { $executionDescriptor[$key] = $descriptor[$key] }
    $executionDescriptor.harness = $preflight.harness
    if ($preflight.status -ne 'compatible') {
        $finished = [DateTime]::UtcNow
        return New-ExecutionResult -Descriptor $executionDescriptor -Profile $Inputs.Profile -Run $Inputs.Run -Status incompatible -FinalResponseReason 'preflight_incompatible' -StartedUtc $started.ToString('o') -FinishedUtc $finished.ToString('o') -DurationSeconds ($finished - $started).TotalSeconds -Failure (New-ExecutionFailure -Code 'incompatible' -Message ([string]::Join('; ', @($preflight.reasons)))) -SessionId $sessionId -IsolationCapabilities ([ordered]@{}) -IsolationMechanisms @('preflight-only') -Evidence ([ordered]@{ preflight = $preflight; resume = $false }) -AttemptCount 1
    }

    $projection = $null
    $environment = $null
    $result = $null
    try {
        $projection = New-ClaudeProjection -Inputs $Inputs
        $readiness = @(Invoke-EvalProjectedReadiness -Run $projection.Run)
        if (@($readiness | Where-Object status -ne 'ready').Count -gt 0) {
            return New-EvalReadinessFailureResult -Descriptor $executionDescriptor -Inputs $Inputs -Readiness $readiness -SessionId $sessionId -Started $started
        }
        $environment = New-ClaudeEnvironment -Projection $projection -Inputs $Inputs
        $commandInfo = Resolve-ExternalCommand -Name 'claude'
        $utf8 = [System.Text.UTF8Encoding]::new($false)
        # Single-turn runs send prompt.md; scripted runs send each package turn in
        # order, continuing the exact runner-assigned session after turn 1.
        $turnTexts = @(if ($null -eq $Inputs.Run.Interaction) { $null } else { @($Inputs.Run.Interaction.turns) | ForEach-Object { Get-InteractionTurnText -Turn $_ -RunData $Inputs.Run } })
        # timeout_seconds is a per-turn model deadline, matching the shared
        # runner-child budget (turns × timeout_seconds) and the other runners.
        $turnTimeoutSeconds = [Math]::Max(1, [int]$Inputs.Profile.TimeoutSeconds)
        $stdoutParts = [System.Collections.Generic.List[string]]::new()
        $stderrParts = [System.Collections.Generic.List[string]]::new()
        $turnRecords = [System.Collections.Generic.List[object]]::new()
        $firstProcess = $null
        $process = $null
        for ($turnIndex = 0; $turnIndex -lt $turnTexts.Count; $turnIndex++) {
            $inputBytes = if ($null -eq $turnTexts[$turnIndex]) { [byte[]]$Inputs.Run.PromptBytes } else { $utf8.GetBytes([string]$turnTexts[$turnIndex]) }
            $arguments = New-ClaudeCliArguments -Inputs $Inputs -SessionId $sessionId -Resume:($turnIndex -gt 0)
            $process = Invoke-RunnerProcess -FileName $commandInfo.FileName -ArgumentList (@($commandInfo.Prefix) + @($arguments)) -WorkingDirectory $projection.PhysicalWorkingDirectory -Environment $environment -InputBytes $inputBytes -TimeoutSeconds $turnTimeoutSeconds -ProgressContext (Get-RunnerModelProgressContext -Runner 'claude' -Phase 'claude-cli')
            if ($null -eq $firstProcess) { $firstProcess = $process }
            $stdoutParts.Add(([string]$process.Stdout).TrimEnd("`r", "`n"))
            $stderrParts.Add([string]$process.Stderr)
            $turnStream = Read-ClaudeEventStream -Text ([string]$process.Stdout)
            $turnResult = if ($turnStream.Results.Count -gt 0) { $turnStream.Results[$turnStream.Results.Count - 1] } else { $null }
            $turnRecords.Add([ordered]@{ sequence = ($turnIndex * 2) + 1; role = 'user'; content_sha256 = Get-Sha256HexFromBytes -Bytes $inputBytes; session_id = $sessionId; timestamp_utc = Format-UtcTimestamp -Value $process.StartedUtc })
            $turnRecords.Add([ordered]@{ sequence = ($turnIndex * 2) + 2; role = 'assistant'; text = [string](Get-JsonProperty -Object $turnResult -Name 'result' -Default ''); session_id = [string](Get-JsonProperty -Object $turnResult -Name 'session_id' -Default ''); timestamp_utc = Format-UtcTimestamp -Value $process.FinishedUtc })
            $turnSucceeded = -not $process.TimedOut -and $process.ExitCode -eq 0 -and $null -ne $turnResult -and -not [bool](Get-JsonProperty -Object $turnResult -Name 'is_error' -Default $false)
            if (-not $turnSucceeded) { break }
        }
        $turnsCompleted = $turnRecords.Count -eq ($turnTexts.Count * 2) -and -not $process.TimedOut -and $process.ExitCode -eq 0

        $evidenceDirectory = Join-Path $Inputs.Run.RunRoot 'evidence'
        New-Item -ItemType Directory -Path $evidenceDirectory -Force | Out-Null
        $allStdout = [string]::Join("`n", @($stdoutParts | Where-Object { $_ })) + "`n"
        [System.IO.File]::WriteAllText((Join-Path $evidenceDirectory 'claude-events.jsonl'), $allStdout, $utf8)
        [System.IO.File]::WriteAllText((Join-Path $evidenceDirectory 'claude-stderr.txt'), [string]::Join("`n", $stderrParts), $utf8)
        $transcriptPath = 'evidence/claude-events.jsonl'
        $artifacts = @(
            (New-ArtifactReference -Run $Inputs.Run -Path $transcriptPath -Scope run -MediaType 'application/x-ndjson'),
            (New-ArtifactReference -Run $Inputs.Run -Path 'evidence/claude-stderr.txt' -Scope run -MediaType 'text/plain; charset=utf-8')
        )

        $stream = Read-ClaudeEventStream -Text $allStdout
        $warnings = [System.Collections.Generic.List[string]]::new()
        foreach ($parseError in @($stream.ParseErrors)) { $warnings.Add("Claude Code event parse error: $parseError") }
        foreach ($unknown in @($stream.UnknownTypes)) { $warnings.Add("Unknown Claude Code event '$unknown' was preserved as a warning.") }

        $model = [string]$Inputs.Profile.Model
        $init = if ($stream.Inits.Count -gt 0) { $stream.Inits[0] } else { $null }
        $resultEvent = if ($stream.Results.Count -gt 0) { $stream.Results[$stream.Results.Count - 1] } else { $null }
        $initModel = [string](Get-JsonProperty -Object $init -Name 'model' -Default '')
        $initCwd = [string](Get-JsonProperty -Object $init -Name 'cwd' -Default '')
        $skills = @(Get-ClaudeNameList -Value (Get-JsonProperty -Object $init -Name 'skills' -Default @()))
        $plugins = @(Get-ClaudeNameList -Value (Get-JsonProperty -Object $init -Name 'plugins' -Default @()))
        $mcpServers = @(Get-ClaudeNameList -Value (Get-JsonProperty -Object $init -Name 'mcp_servers' -Default @()))
        $candidate = [string]$Inputs.Run.CandidateSkillName
        $nativeNames = @(@($skills) + @($plugins))
        $candidateListed = -not [string]::IsNullOrWhiteSpace($candidate) -and @($nativeNames | Where-Object { $_ -eq $candidate -or $_ -like "*:$candidate" }).Count -gt 0
        # Host user skills (this repository syncs its skills into ~/.claude/skills)
        # must be suppressed by --safe-mode in both arms.
        $ambientSkills = @(Get-ClaudeHostUserSkillNames -ConfigDirectory ([string]$projection.ConfigDirectory) | Where-Object { $nativeNames -contains $_ })
        if ($plugins.Count -gt 0) { $warnings.Add("Claude Code reported plugins despite --safe-mode (managed policy): $($plugins -join ', ').") }
        if ($mcpServers.Count -gt 0) { $warnings.Add("Claude Code reported MCP servers despite --safe-mode and --strict-mcp-config (managed policy): $($mcpServers -join ', ').") }

        $incompatible = [System.Collections.Generic.List[string]]::new()
        if (@($stream.ParseErrors).Count -gt 0) { $incompatible.Add('Claude Code did not produce a complete structured stream-json event stream.') }
        if ($null -eq $init) { $incompatible.Add('Claude Code did not emit a system/init event.') }
        else {
            if ($initModel -ne $model) { $incompatible.Add("Claude Code init reported model '$initModel' instead of the requested '$model'.") }
            if (-not (Test-ExactObservedPath -Expected $projection.PhysicalWorkingDirectory -Observed $initCwd)) { $incompatible.Add("Claude Code init reported cwd '$initCwd' instead of the projected working directory.") }
            if ($candidateListed) { $incompatible.Add("The $($Inputs.Run.Mode) Claude Code session listed the candidate skill '$candidate' natively; only the staged package copy may expose it.") }
            if ($ambientSkills.Count -gt 0) { $incompatible.Add("The Claude Code session listed host user skills despite --safe-mode: $($ambientSkills -join ', ').") }
            $safeMode = Get-JsonProperty -Object $init -Name 'safe_mode' -Default $null
            if ($null -ne $safeMode -and -not [bool]$safeMode) { $incompatible.Add('The Claude Code init event reported that safe mode was not active.') }
        }
        if (@($stream.SessionIds | Where-Object { $_ -ne $sessionId }).Count -gt 0) { $incompatible.Add("Claude Code events reported a session other than the runner-assigned '$sessionId'.") }
        $foreignModels = @($stream.AssistantModels | Where-Object { $_ -ne $model })
        if ($foreignModels.Count -gt 0) { $incompatible.Add("Claude Code assistant messages used models other than '$model': $($foreignModels -join ', ').") }

        $resultSubtype = [string](Get-JsonProperty -Object $resultEvent -Name 'subtype' -Default '')
        $resultIsError = [bool](Get-JsonProperty -Object $resultEvent -Name 'is_error' -Default $false)
        $finalText = [string](Get-JsonProperty -Object $resultEvent -Name 'result' -Default '')
        $status = 'completed'; $reason = $null; $failure = $null
        $exitStatus = if ($process.TimedOut) { $null } else { [Nullable[int]]$process.ExitCode }
        if ($process.TimedOut) {
            $status = 'timed_out'; $reason = 'claude_timeout'; $failure = New-ExecutionFailure -Code 'timed_out' -Message 'Claude Code did not finish before timeout_seconds.'
        } elseif ($incompatible.Count -gt 0) {
            $status = 'incompatible'; $reason = 'native_interaction_incompatible'; $failure = New-ExecutionFailure -Code 'native_interaction_incompatible' -Message ([string]::Join(' ', $incompatible))
        } elseif ($null -eq $resultEvent) {
            $status = 'failed'; $reason = 'claude_failure'; $failure = New-ExecutionFailure -Code 'claude_failure' -Message "Claude Code exited with code $($process.ExitCode) without a terminal result event."
        } elseif ($process.ExitCode -ne 0 -or $resultIsError -or $resultSubtype -ne 'success') {
            $status = 'failed'; $reason = 'claude_failure'; $failure = New-ExecutionFailure -Code 'claude_failure' -Message "Claude Code result subtype '$resultSubtype' (is_error=$resultIsError, exit=$($process.ExitCode)). $finalText".Trim()
        } elseif (-not $turnsCompleted) {
            $status = 'failed'; $reason = 'claude_failure'; $failure = New-ExecutionFailure -Code 'claude_failure' -Message "Claude Code completed $([int]($turnRecords.Count / 2)) of $($turnTexts.Count) scripted turns."
        } elseif ([string]::IsNullOrWhiteSpace($finalText)) {
            $reason = 'claude_did_not_return_final_response'; $warnings.Add('Claude Code completed without a text result.')
        }
        if ($status -ne 'completed') { $finalText = $null }

        $tokens = New-ClaudeTokenTelemetry -ResultEvent $resultEvent
        $cost = Get-JsonProperty -Object $resultEvent -Name 'total_cost_usd' -Default $null
        $telemetry = [ordered]@{
            transcript = New-AvailableMetric -Value ([ordered]@{ artifact = $transcriptPath; complete = ($null -ne $resultEvent) })
            tokens = if ($null -eq $tokens) { New-UnavailableMetric -Reason 'claude_did_not_expose_usage' } else { New-AvailableMetric -Value $tokens }
            tool_calls = New-AvailableMetric -Value ([int]$stream.ToolCalls)
            cost = if ($null -eq $cost) { New-UnavailableMetric -Reason 'claude_did_not_expose_cost' } else { New-AvailableMetric -Value $cost }
        }
        $transcriptArtifact = @($artifacts | Where-Object { $_.path -eq $transcriptPath })[0]
        $terminalCapture = $status -eq 'completed' -and $null -ne $resultEvent -and -not $process.TimedOut
        $evidence = [ordered]@{
            execution_paths = [ordered]@{
                logical_working_directory = [string]$Inputs.Run.WorkingDirectoryPath
                logical_home_directory = [string]$Inputs.Run.HomeDirectoryPath
                physical_working_directory = [string]$projection.PhysicalWorkingDirectory
                physical_home_directory = [string]$projection.PhysicalHomeDirectory
                claude_config_directory = [string]$projection.ConfigDirectory
                projection_parent = [string]$projection.Parent
                projection_cleanup = 'pending'
            }
            event_counts = $stream.EventCounts
            commands = @($stream.Tools)
            observed_session_ids = @($stream.SessionIds)
            prompt_first_input = $true
            resume = $false
            model_argument = $model
            observed_model = $initModel
            observed_models = @($stream.AssistantModels)
            claude_code_version = [string](Get-JsonProperty -Object $init -Name 'claude_code_version' -Default ([string]$preflight.harness.version))
            permission_mode = [string](Get-JsonProperty -Object $init -Name 'permissionMode' -Default '')
            api_key_source = [string](Get-JsonProperty -Object $init -Name 'apiKeySource' -Default '')
            native_skills = @($skills)
            native_plugins = @($plugins)
            native_mcp_servers = @($mcpServers)
            native_skill_activations = @($stream.SkillActivations)
            claude_configuration = [ordered]@{
                source = 'harness_login'
                config_directory = [string]$projection.ConfigDirectory
                customizations = 'disabled_by_safe_mode'
                setting_sources = 'project,local'
                session_data_cleanup = 'pending'
            }
            candidate_skill_exposure = [ordered]@{
                exposed = [bool]$Inputs.Run.CandidateSkillExposed
                mechanism = if ($Inputs.Run.CandidateSkillExposed) { 'inlined entry point plus staged skill/<name>/ copy' } else { 'excluded' }
                listed_in_native_catalogue = [bool]$candidateListed
                ambient_host_skills_listed = @($ambientSkills)
            }
            result = [ordered]@{
                subtype = $resultSubtype
                is_error = $resultIsError
                num_turns = Get-JsonProperty -Object $resultEvent -Name 'num_turns' -Default $null
                duration_ms = Get-JsonProperty -Object $resultEvent -Name 'duration_ms' -Default $null
                duration_api_ms = Get-JsonProperty -Object $resultEvent -Name 'duration_api_ms' -Default $null
            }
            preflight = $preflight
            capture = [ordered]@{
                source = 'harness_native_transport'
                terminal = [bool]$terminalCapture
                worker_authored = $false
                artifact = $transcriptPath
                sha256 = [string]$transcriptArtifact.sha256
            }
            delegation = [ordered]@{
                dispatch_owner = 'runner'
                mechanism = [string]$descriptor.delegation.mechanism
                worker_session_id = $sessionId
                observed_model = if ([string]::IsNullOrWhiteSpace($initModel)) { $model } else { $initModel }
                observed_working_directory = if ([string]::IsNullOrWhiteSpace($initCwd)) { [string]$projection.PhysicalWorkingDirectory } else { $initCwd }
                observed_home = [string]$projection.PhysicalHomeDirectory
                effective_claude_config_dir = [string]$projection.ConfigDirectory
                fresh_worker = $true
                home_config_isolated = $true
                prompt_fidelity = $true
                prompt_sha256 = [string]$Inputs.Run.PromptHash
                terminal_result_capture = [bool]$terminalCapture
                paired_arm_visible = $false
                grading_material_visible = $false
                nested_model_execution = $false
                model_execution_count = 1
            }
        }
        if ($status -eq 'incompatible') { $evidence['native_worker_evidence_failures'] = @('native_interaction_incompatible') }
        if ($null -ne $Inputs.Run.Interaction) {
            $evidence['interaction'] = [ordered]@{
                schema = (Get-RunnerSchemaNames).Interaction
                mode = 'scripted'
                same_session = [bool]$terminalCapture
                session_id = $sessionId
                turns = @($turnRecords)
                final_response_sequence = $turnRecords.Count
                transport = 'claude-print-exact-session-resume'
            }
        }
        $startedUtc = $firstProcess.StartedUtc
        $finishedUtc = $process.FinishedUtc
        $mechanisms = @('claude -p --output-format stream-json', 'runner-assigned --session-id', 'harness Claude Code login', '--safe-mode (no CLAUDE.md, skills, plugins, hooks, MCP, agents)', '--setting-sources project,local', '--strict-mcp-config', 'fresh projection outside the source repository', 'isolated HOME and tool environment', 'claude purge of per-arm session state', 'CLAUDE_CODE_SUBAGENT_MODEL pinned to the requested model', 'prompt on stdin', 'pragmatic process/environment isolation without hard filesystem confinement')
        if ($readiness.Count -gt 0) { $evidence.readiness = $readiness }
        $result = New-ExecutionResult -Descriptor $executionDescriptor -Profile $Inputs.Profile -Run $Inputs.Run -Status $status -FinalResponse $finalText -FinalResponseReason $reason -StartedUtc $startedUtc.ToString('o') -FinishedUtc $finishedUtc.ToString('o') -DurationSeconds ($finishedUtc - $startedUtc).TotalSeconds -ExitStatus $exitStatus -Failure $failure -SessionId $sessionId -IsolationCapabilities (Get-ClaudeCapabilityMap -Inputs $Inputs) -IsolationMechanisms $mechanisms -ResolvedConfiguration $(if ([string]::IsNullOrWhiteSpace($initModel)) { [ordered]@{ status = 'unavailable'; reason = 'Claude Code did not emit an init event reporting the executed model.' } } else { [ordered]@{ status = 'resolved'; reason = 'Claude Code reported the executed model in its stream-json init event.'; model = $initModel; reasoning_effort = $Inputs.Profile.ReasoningEffort } }) -Telemetry $telemetry -Artifacts $artifacts -Warnings @($warnings) -Evidence $evidence -AttemptCount 1
        return $result
    } finally {
        if ($null -ne $projection) {
            try { if ($null -ne $environment) { Sync-ClaudeProjection -Projection $projection -LogicalRepository $Inputs.Run.WorkingDirectoryPath } }
            finally {
                if ($null -ne $environment) {
                    $purge = Invoke-ClaudeSessionPurge -Projection $projection -Environment $environment
                    if ($null -ne $result) {
                        $result.evidence.claude_configuration.session_data_cleanup = $purge
                        if ($purge -ne 'purged') { $result.warnings = @(@($result.warnings) + "Per-arm Claude Code session data was not removed from the harness configuration ($purge).") }
                    }
                }
                Remove-ClaudeProjection -Projection $projection
                if ($null -ne $result) { $result.evidence.execution_paths.projection_cleanup = 'removed' }
            }
        }
    }
}

try {
    [void](Assert-RunnerDescriptor -Descriptor $descriptor)
    switch ($Command) {
        'describe' { Write-RunnerJson -Value (Get-ClaudeDescriptor) -AsOutput }
        'preflight' {
            $inputs = Resolve-ClaudeInputs
            Write-RunnerJson -Value (Get-ClaudePreflight -Inputs $inputs) -AsOutput
        }
        'execute' {
            $inputs = Resolve-ClaudeInputs
            [void](Assert-PhaseOneEvidenceWritable -Run $inputs.Run)
            $result = Invoke-ClaudeExecute -Inputs $inputs
            [void](Assert-ExecutionResult -Result $result)
            Write-RunnerJson -Value $result -AsOutput
        }
    }
} catch {
    Write-ProtocolError -Message $_.Exception.Message
}
