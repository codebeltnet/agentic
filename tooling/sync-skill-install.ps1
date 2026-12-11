param(
    [string[]]$Skill,
    [switch]$VerifyOnly,
    [switch]$Prune
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$arguments = @('--repository-root', $repositoryRoot)
if ($PSBoundParameters.ContainsKey('Skill')) {
    if (!$Skill) { throw 'Specify at least one skill name with -Skill.' }
    foreach ($name in $Skill) { $arguments += @('--skill', $name) }
}
if ($VerifyOnly) { $arguments += '--verify-only' }
if ($Prune) { $arguments += '--prune' }

Push-Location $repositoryRoot
try {
    dotnet run --project tooling/Agentic.Tooling --configuration Release --no-launch-profile -- sync-skill-install @arguments
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
