function Get-EvalDependencyTreeHash {
    param([Parameter(Mandatory)][string]$Root, [string[]]$ExcludeSegments = @())

    if ((Get-Item -LiteralPath $Root -ErrorAction Stop).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Dependency contains an unsupported link: $Root"
    }
    $entries = foreach ($item in Get-ChildItem -LiteralPath $Root -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Dependency contains an unsupported link: $($item.FullName)" }
        if ($item.PSIsContainer) { continue }
        $relative = [IO.Path]::GetRelativePath($Root, $item.FullName).Replace('\', '/')
        if (@($relative.Split('/') | Where-Object { $_ -in $ExcludeSegments }).Count -gt 0) { continue }
        "$relative`:$(Get-Sha256HexFromFile -Path $item.FullName)"
    }
    Get-Sha256HexFromBytes -Bytes ([Text.Encoding]::UTF8.GetBytes((@($entries | Sort-Object) -join "`n")))
}

function Assert-EvalStagedDependencies {
    param([string]$RunRoot, [object]$Contract)

    $requirements = Get-JsonProperty -Object $Contract -Name 'prerequisites'
    if ($null -eq $requirements) { return }
    foreach ($relative in @('dependencies', 'dependencies/tools', 'home', 'home/tools', 'home/restore-probe')) {
        $directory = Join-Path $RunRoot $relative
        if ((Test-Path -LiteralPath $directory) -and (Get-Item -LiteralPath $directory).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Staged prerequisite directory '$relative' must be an ordinary directory."
        }
    }
    foreach ($asset in @(Get-JsonProperty -Object $requirements -Name 'stagedHome' -Default @())) {
        if ($asset.path -cnotin @('home/tools', 'home/restore-probe')) { throw "Invalid staged home prerequisite '$($asset.path)'." }
        $path = Resolve-ContainedPath -BasePath $RunRoot -RelativePath $asset.path -FieldName 'staged home prerequisite' -Kind Directory
        if ((Get-EvalDependencyTreeHash -Root $path) -ne $asset.sha256) { throw "Staged home prerequisite hash mismatch: $($asset.path)" }
    }
    $expected = [Collections.Generic.List[string]]::new()
    $candidate = [string](Get-JsonProperty -Object $Contract -Name 'skillDirectory' -Default '')
    if ($candidate -like 'dependencies/*') { $expected.Add($candidate) }
    foreach ($dependency in @(Get-JsonProperty -Object $requirements -Name 'skills' -Default @())) {
        if ($dependency.path -notmatch '^dependencies/[a-z0-9][a-z0-9-]*$' -or
            $dependency.path -eq ('dependencies/' + $Contract.candidateSkillName) -or $expected.Contains($dependency.path)) {
            throw "Invalid staged skill prerequisite '$($dependency.path)'."
        }
        $expected.Add($dependency.path)
        $path = Resolve-ContainedPath -BasePath $RunRoot -RelativePath $dependency.path -FieldName 'skill prerequisite' -Kind Directory
        if ((Get-EvalDependencyTreeHash -Root $path) -ne $dependency.sha256) { throw "Staged skill prerequisite hash mismatch: $($dependency.path)" }
    }
    foreach ($asset in @(Get-JsonProperty -Object $requirements -Name 'downloads' -Default @())) {
        if ($asset.path -notmatch '^dependencies/tools/[A-Za-z0-9][A-Za-z0-9._-]*$') { throw "Invalid staged file prerequisite '$($asset.path)'." }
        $path = Resolve-ContainedPath -BasePath $RunRoot -RelativePath $asset.path -FieldName 'file prerequisite' -Kind File
        if ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint -or (Get-Sha256HexFromFile -Path $path) -ne $asset.sha256) {
            throw "Staged file prerequisite hash mismatch: $($asset.path)"
        }
    }
    $dependencyRoot = Join-Path $RunRoot 'dependencies'
    if (Test-Path -LiteralPath $dependencyRoot) {
        if ((Get-Item -LiteralPath $dependencyRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Staged dependencies must be ordinary directories.' }
        foreach ($item in Get-ChildItem -LiteralPath $dependencyRoot -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint -or (-not $item.PSIsContainer) -or
                ($item.Name -ne 'tools' -and -not $expected.Contains("dependencies/$($item.Name)"))) {
                throw "Undeclared staged dependency '$($item.Name)'."
            }
            if ($item.Name -eq 'tools') {
                $downloadPaths = @(Get-JsonProperty -Object $requirements -Name 'downloads' -Default @() | ForEach-Object path)
                foreach ($tool in Get-ChildItem -LiteralPath $item.FullName -Force) {
                    if ($tool.PSIsContainer -or "dependencies/tools/$($tool.Name)" -cnotin $downloadPaths) { throw "Undeclared staged tool '$($tool.Name)'." }
                }
            }
        }
    }
}

function Assert-EvalReadinessDeclarations {
    param([Parameter(Mandatory)][object]$Requirements)

    $executables = @(Get-JsonProperty -Object $Requirements -Name 'executables' -Default @())
    foreach ($name in $executables) {
        if ($name -notmatch '^[A-Za-z0-9][A-Za-z0-9._+-]*$' -or
            $name -match '^(claude|codex|opencode|copilot|gemini)(\.|$)') {
            throw "Invalid prerequisite executable '$name'. Declare a model-free engineering tool by its application name."
        }
    }
    $ids = @('isolated-shell-environment')
    foreach ($probe in @(Get-JsonProperty -Object $Requirements -Name 'probes' -Default @())) {
        $command = @($probe.command)
        if ($probe.id -notmatch '^[a-z0-9][a-z0-9-]*$' -or $probe.id -in $ids -or
            $command.Count -eq 0 -or $command[0] -notin $executables) {
            throw "Invalid readiness probe '$($probe.id)'. Use a unique id and a declared model-free executable."
        }
        $ids += $probe.id
        $match = [string](Get-JsonProperty -Object $probe -Name 'outputPattern' -Default '')
        if ($match) { [void][regex]::new($match, [Text.RegularExpressions.RegexOptions]::Multiline, [TimeSpan]::FromSeconds(1)) }
        $timeoutMs = [int](Get-JsonProperty -Object $probe -Name 'timeoutMs' -Default 10000)
        if ($timeoutMs -lt 1 -or $timeoutMs -gt 90000) { throw "Invalid timeoutMs for readiness probe '$($probe.id)'." }
    }
}

function Get-EvalReadinessProbes {
    param(
        [Parameter(Mandatory)][object]$Run,
        [System.Collections.IDictionary]$Environment = (New-RunnerShellEnvironment -Run $Run),
        [string]$VisibleRunRoot = $Run.RunRoot
    )

    $requirements = Get-JsonProperty -Object $Run.Contract -Name 'prerequisites'
    if ($null -ne $requirements) { Assert-EvalReadinessDeclarations -Requirements $requirements }
    $pairs = foreach ($key in $environment.Keys) {
        if ($key -in @('PATH', 'PATHEXT')) { continue }
        "'{0}'='{1}'" -f $key, ([string]$environment[$key]).Replace("'", "''")
    }
    $environmentCheck = @'
$expected = @{ ENVIRONMENT_PAIRS }
foreach ($name in $expected.Keys) {
    if ([Environment]::GetEnvironmentVariable($name) -cne $expected[$name]) { throw "Missing or unexpected environment value: $name" }
}
foreach ($name in 'OPENAI_API_KEY', 'CODEX_API_KEY', 'ANTHROPIC_API_KEY', 'GH_TOKEN', 'GITHUB_TOKEN', 'CODEX_HOME', 'NODE_PATH') {
    if ([Environment]::GetEnvironmentVariable($name)) { throw "Unexpected shell variable: $name" }
}
foreach ($path in ($env:PATH -split [IO.Path]::PathSeparator)) {
    if (-not [IO.Path]::IsPathFullyQualified($path)) { throw "PATH contains a relative or empty entry: $path" }
}
if ($IsWindows -and @('.EXE', '.CMD' | Where-Object { $_ -notin ($env:PATHEXT -split ';') }).Count -gt 0) { throw 'PATHEXT cannot discover Windows executables.' }
if ([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -ne $env:TEMP) { throw 'OS temporary directory differs from the isolated TEMP path.' }
if (-not [IO.Path]::EndsInDirectorySeparator($env:NUGET_PACKAGES)) { throw 'NUGET_PACKAGES must end with a directory separator for MSBuild SourceRoot compatibility.' }
'@
    # PowerShell uses the Unix temp API, which reads TMPDIR, and the Windows
    # temp API, which reads TMP/TEMP. All three point to the same directory.
    [ordered]@{
        id = 'isolated-shell-environment'
        script = $environmentCheck.Replace('ENVIRONMENT_PAIRS', ($pairs -join '; '))
        command = @('pwsh', '-NoProfile', '-NonInteractive', '-Command', '<verify isolated environment>')
        expected = ''
        timeoutMs = 8000
    }

    foreach ($name in @(Get-JsonProperty -Object $requirements -Name 'executables' -Default @())) {
        [ordered]@{
            id = "executable:$name"
            script = 'if (-not (Get-Command -Name ''{0}'' -CommandType Application -ErrorAction SilentlyContinue)) {{ throw "Executable ''{0}'' was not found on the isolated PATH." }}' -f $name
            command = @('Get-Command', '-CommandType', 'Application', $name)
            expected = ''
            timeoutMs = 8000
        }
    }

    $declaredProbes = @(Get-JsonProperty -Object $requirements -Name 'probes' -Default @())
    foreach ($tool in @(Get-JsonProperty -Object $requirements -Name 'dotnetTools' -Default @())) {
        if ($tool.executable -notin @(Get-JsonProperty -Object $requirements -Name 'executables' -Default @()) -or
            $tool.requested_version -notmatch '^\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?$') {
            throw "Invalid staged .NET tool prerequisite '$($tool.executable)'."
        }
        $declaredProbes += @{
            id = "tool-version:$($tool.executable)"
            command = @($tool.executable, '--version')
            outputPattern = '^' + [regex]::Escape($tool.requested_version) + '(?:\+|\s|$)'
        }
    }
    foreach ($probe in $declaredProbes) {
        $id = [string]$probe.id
        $command = @($probe.command | ForEach-Object { ([string]$_).Replace('{run}', $VisibleRunRoot) })
        $match = [string](Get-JsonProperty -Object $probe -Name 'outputPattern' -Default '')
        $timeoutMs = [int](Get-JsonProperty -Object $probe -Name 'timeoutMs' -Default 10000)
        $quoted = @($command | ForEach-Object { "'" + $_.Replace("'", "''") + "'" })
        [ordered]@{
            id = $id
            script = '$ErrorActionPreference = "Stop"; $app = Get-Command -CommandType Application ' + $quoted[0] +
                ' | Select-Object -First 1; & $app.Source ' + ($quoted | Select-Object -Skip 1 | Join-String -Separator ' ') + '; exit $LASTEXITCODE'
            command = $command
            expected = $match
            timeoutMs = $timeoutMs
        }
    }
}

function New-EvalReadinessObservation {
    param([Parameter(Mandatory)][object]$Probe, [object]$Response, [string]$Transport = 'codex-command-exec')

    $result = Get-JsonProperty -Object $Response -Name 'result'
    $exit = Get-JsonProperty -Object $result -Name 'exitCode'
    $stdout = [string](Get-JsonProperty -Object $result -Name 'stdout')
    $stderr = [string](Get-JsonProperty -Object $result -Name 'stderr')
    $matched = -not $Probe.expected -or [regex]::IsMatch($stdout, $Probe.expected, [Text.RegularExpressions.RegexOptions]::Multiline, [TimeSpan]::FromSeconds(1))
    $passed = $null -ne $exit -and $exit -eq 0 -and $matched
    $diagnostic = if ($null -eq $exit) {
        $errorMessage = [string](Get-JsonProperty -Object (Get-JsonProperty -Object $Response -Name 'error') -Name 'message')
        if ($stderr) { $stderr.Trim() }
        elseif ($errorMessage) { $errorMessage }
        else { "No exit status from $Transport." }
    } elseif ($exit -ne 0) {
        if ($stderr) { $stderr.Trim() } else { $stdout.Trim() }
    } elseif (-not $matched) {
        "Output did not match $($Probe.expected). Observed: $($stdout.Trim())"
    } else {
        $stdout.Trim()
    }
    [ordered]@{
        id = $Probe.id
        command = @($Probe.command)
        exit_code = $exit
        transport = $Transport
        status = if ($passed) { 'ready' } else { 'infrastructure_blocked' }
        diagnostic = $diagnostic.Substring(0, [Math]::Min($diagnostic.Length, 2000))
        remediation = if (-not $passed) {
            if ($Probe.id -eq 'isolated-shell-environment') { 'Check isolated PATH, home, and temporary directory configuration on the execution host.' }
            else { 'Check the reported command on the execution host and install the required tool or version, or restore the required service.' }
        }
    }
}

function Add-EvalReadinessFailureReasons {
    param([object[]]$Readiness, [System.Collections.Generic.List[string]]$Reasons)

    foreach ($observation in $Readiness | Where-Object status -ne 'ready') {
        $Reasons.Add("Infrastructure blocked at '$($observation.id)' (command: $($observation.command -join ' '), exit: $($observation.exit_code)): $($observation.diagnostic) $($observation.remediation)")
    }
}

function Get-EvalStagedReadinessFailure {
    param([Parameter(Mandatory)][object]$Run, [switch]$VerifyFixture)

    $requirements = Get-JsonProperty -Object $Run.Contract -Name 'prerequisites'
    if ($null -eq $requirements) { return }
    try {
        Assert-EvalReadinessDeclarations -Requirements $requirements
        Assert-EvalStagedDependencies -RunRoot $Run.RunRoot -Contract $Run.Contract
        if ($VerifyFixture -and (Get-EvalDependencyTreeHash -Root $Run.WorkingDirectoryPath -ExcludeSegments '.git') -ne $Run.FixtureHash) {
            throw 'Staged repository fixture hash mismatch: repo/'
        }
    } catch {
        return [ordered]@{
            id = 'staged-prerequisites'; command = @('Verify staged prerequisites'); exit_code = $null
            transport = 'runner-filesystem'; status = 'infrastructure_blocked'; diagnostic = $_.Exception.Message
            remediation = 'Prepare a fresh iteration with intact fixtures and declared dependencies.'
        }
    }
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
    $linuxSandbox = $null -ne $Sandbox -and $IsLinux
    $visibleRunRoot = if ($linuxSandbox) { '/run' } else { $Run.RunRoot }
    $visibleEnvironment = if ($linuxSandbox) { ConvertTo-LinuxEvalSandboxEnvironment -Environment $Environment -RunRoot $Run.RunRoot } else { $Environment }
    $deadline = [DateTime]::UtcNow.AddSeconds((Get-EvalReadinessTimeoutSeconds))
    $stagedFailure = Get-EvalStagedReadinessFailure -Run $Run
    if ($null -ne $stagedFailure) { return $stagedFailure }
    $shell = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
    foreach ($probe in Get-EvalReadinessProbes -Run $Run -Environment $visibleEnvironment -VisibleRunRoot $visibleRunRoot) {
        $remaining = [int][Math]::Max(0, ($deadline - [DateTime]::UtcNow).TotalMilliseconds)
        $timeoutMs = [Math]::Min($remaining, $probe.timeoutMs)
        try {
            if ($timeoutMs -lt 1) { throw 'The readiness deadline expired before this probe could start.' }
            $arguments = @('-NoProfile', '-NonInteractive', '-Command', $probe.script)
            $file = $shell
            if ($linuxSandbox) {
                $file = $Sandbox.FileName
                $arguments = @(Get-LinuxEvalSandboxArguments -Inputs @{ Run = $Run } -CommandInfo $SandboxCommand -InsideEnvironment $visibleEnvironment -Command (@($shell) + $arguments))
            } elseif ($SandboxProfile) {
                $file = $Sandbox.FileName
                $arguments = @('-f', $SandboxProfile, '--', $shell) + $arguments
            }
            $process = Invoke-RunnerProcess -FileName $file -ArgumentList $arguments -WorkingDirectory $Run.WorkingDirectoryPath -Environment $Environment -TimeoutMilliseconds $timeoutMs -OwnWindowsProcessTree
            $response = @{ result = @{
                exitCode = if (-not $process.TimedOut) { $process.ExitCode }
                stdout = $process.Stdout
                stderr = if ($process.TimedOut) { "Probe exceeded its deadline of $timeoutMs ms. $($process.Stderr)" } else { $process.Stderr }
            } }
        } catch {
            $response = @{ result = @{ stderr = $_.Exception.Message } }
        }
        $observation = New-EvalReadinessObservation -Probe $probe -Response $response -Transport 'runner-process'
        $observation
        if ($observation.status -ne 'ready') { break }
    }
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
