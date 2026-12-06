[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$workflow = [IO.File]::ReadAllText((Join-Path $repoRoot '.github/workflows/validate-skill-templates.yml'))
$entries = @([regex]::Matches($workflow, '\{ name: (?<name>[\w-]+), script: (?<script>[\w/.-]+), suite: (?<suite>\w+) \}') | ForEach-Object {
    [pscustomobject]@{ Name = $_.Groups['name'].Value; Script = $_.Groups['script'].Value; Suite = $_.Groups['suite'].Value }
})
if ($entries.Count -eq 0) { throw 'The CI validation matrix has no literal suite entries.' }
if (@($entries.Name | Sort-Object -Unique).Count -ne $entries.Count) { throw 'CI suite names must be unique.' }

foreach ($script in @('scripts/validate-skill-templates.ps1', 'scripts/eval-runners/tests/test-runner-conformance.ps1', 'scripts/eval-runners/tests/test-integrity-finalization.ps1')) {
    $tokens = $null
    $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repoRoot $script), [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw "Cannot parse '$script'." }
    $parameter = @($ast.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'Suite' })[0]
    $attribute = @($parameter.Attributes | Where-Object { $_.TypeName.Name -eq 'ValidateSet' })[0]
    $expected = @($attribute.PositionalArguments | ForEach-Object { $_.SafeGetValue() } | Where-Object { $_ -ne 'All' })
    if ($script -eq 'scripts/validate-skill-templates.ps1') {
        $prCheck = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Invoke-ManagedChecks' -and $node.Extent.Text.Contains("'--suite', 'Pr'") }, $true))
        if ($prCheck.Count -ne 1) { throw 'PR workflow regressions must run exactly once in their own Pr suite so template builds can execute concurrently in CI and locally.' }
        $templatesCheck = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Invoke-ManagedChecks' -and $node.Extent.Text.Contains("'--suite', 'Templates'") }, $true))
        if ($templatesCheck.Count -ne 1) { throw 'Templates validation checks must delegate to the .NET Templates suite.' }
        # These two aggregate groups are expanded into their own test suites.
        $expected = @($expected | Where-Object { $_ -notin @('Conformance', 'Integrity') })
        $groups = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-ValidationResult' }, $true) | ForEach-Object {
            $elements = $_.CommandElements
            for ($index = 0; $index -lt $elements.Count; $index++) {
                if ($elements[$index] -is [Management.Automation.Language.CommandParameterAst] -and $elements[$index].ParameterName -eq 'Group') { $elements[$index + 1].SafeGetValue() }
            }
        })
        $batchAssignment = $ast.Find({ param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq '$parallelNestedScripts' }, $true)
        $batch = @($batchAssignment.Right.FindAll({ param($node) $node -is [Management.Automation.Language.StringConstantExpressionAst] }, $true) | ForEach-Object Value)
        $consumed = @([regex]::Matches($ast.Extent.Text, "(?:Get-ParallelNestedScriptResult -RelativePath|@\{ Path =) '(?<path>scripts/[^']+\.ps1)'") | ForEach-Object { $_.Groups['path'].Value })
        $unbatched = @($consumed | Where-Object { $_ -notin $batch })
        if ($consumed.Count -eq 0 -or $unbatched.Count) { throw "Nested runner regressions must run in the parallel batch, not alone after it: $($unbatched -join ', ')" }
        foreach ($group in $groups) {
            if ($group -notin @($expected + 'Conformance' + 'Integrity')) { throw "Unscheduled validation group '$group'." }
        }
    }
    $actual = @($entries | Where-Object Script -eq $script | ForEach-Object Suite)
    if (@(Compare-Object ($expected | Sort-Object) ($actual | Sort-Object)).Count) { throw "CI does not schedule every suite exactly once for '$script'." }
}
if ($workflow -notmatch '(?m)^  validate-windows:' -or
    $workflow -notmatch '(?m)^\s+runs-on:\s+windows-latest\s*$' -or
    $workflow -notmatch 'run-ci-suite .*--name windows-process-ownership') {
    throw 'CI must register scripts/eval-runners/tests/test-windows-process-ownership.ps1 in a dedicated Windows validation job.'
}
if ($workflow -notmatch '(?m)^  validate-arm64:' -or
    $workflow -notmatch '(?m)^\s+runs-on:\s+ubuntu-24\.04-arm\s*$' -or
    $workflow -notmatch '--filter-class Agentic\.Tooling\.Tests\.FileBasedAppBuildTest') {
    throw 'CI must exercise the file-based app build tests on a Linux ARM64 runner.'
}
if ($workflow -notmatch '(?m)^  validate-skill-templates:' -or
    $workflow -notmatch '(?m)^\s+needs:\s+\[validate,\s*validate-windows,\s*validate-arm64\]\s*$' -or
    $workflow -notmatch "VALIDATION_RESULT -ne 'success'" -or
    $workflow -notmatch "WINDOWS_VALIDATION_RESULT -ne 'success'" -or
    $workflow -notmatch "ARM64_VALIDATION_RESULT -ne 'success'") {
    throw 'The required aggregate check must reject failed, skipped, or cancelled Linux or Windows suites.'
}
Write-Output 'CI suite coverage: PASS'
