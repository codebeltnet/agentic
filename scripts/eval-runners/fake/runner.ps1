<#
.SYNOPSIS
    Runs the package-local deterministic Eval Runner.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('describe', 'preflight', 'execute')]
    [string]$Command,
    [string]$Run,
    [string]$Profile,
    [ValidateSet('normal', 'refusal', 'timeout', 'failure', 'incompatible', 'escape', 'unknown-event')]
    [string]$Scenario
)

$ErrorActionPreference = 'Stop'
$runnerArguments = @('runner', 'fake', $Command)
foreach ($name in @('Run', 'Profile', 'Scenario')) {
    if ($PSBoundParameters.ContainsKey($name)) {
        $runnerArguments += @("--$($name.ToLowerInvariant())", $PSBoundParameters[$name])
    }
}

# A prepared package ships eval-runner.cs prebuilt under cli/, so the runner starts
# without the SDK. The source tree has no build and runs the file-based app.
$assembly = Join-Path $PSScriptRoot '../cli/eval-runner.dll'
if (Test-Path -LiteralPath $assembly -PathType Leaf) {
    dotnet $assembly @runnerArguments
    exit $LASTEXITCODE
}

$entryPoint = Join-Path $PSScriptRoot '../eval-runner.cs'

# A package descriptor can be probed without a user profile. The SDK still
# needs NuGet's Windows paths and a writable home on a cold build.
$sdkEnvironment = @{ DOTNET_NOLOGO = '1' }
$sdkScratch = $null
$previous = @{}
$exitCode = 2
try {
    if (-not $env:DOTNET_CLI_HOME -and -not $env:USERPROFILE -and -not $env:HOME) {
        $sdkScratch = [IO.Directory]::CreateTempSubdirectory('agentic-fake-sdk-')
        $sdkEnvironment['DOTNET_CLI_HOME'] = $sdkScratch.FullName
        if ($IsWindows) {
            $sdkEnvironment['APPDATA'] = $sdkScratch.FullName
            $sdkEnvironment['LOCALAPPDATA'] = $sdkScratch.FullName
            $sdkEnvironment['ProgramFiles(x86)'] = [Environment]::GetFolderPath('ProgramFilesX86')
            $sdkEnvironment['ProgramFiles'] = [Environment]::GetFolderPath('ProgramFiles')
            $sdkEnvironment['ProgramData'] = [Environment]::GetFolderPath('CommonApplicationData')
        }
    }

    foreach ($name in $sdkEnvironment.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $sdkEnvironment[$name])
    }
    dotnet run --file $entryPoint --no-launch-profile --disable-build-servers -- @runnerArguments
    $exitCode = $LASTEXITCODE
} finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name])
    }
    if ($null -ne $sdkScratch) {
        $sdkScratch.Delete($true)
    }
}
exit $exitCode
