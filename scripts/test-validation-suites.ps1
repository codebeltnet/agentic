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
        $prCheck = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-ValidationResult' -and $node.Extent.Text.Contains("-Name 'Git remote PR routing and deterministic workflow stay integrated'") }, $true))
        if ($prCheck.Count -ne 1 -or $prCheck[0].Extent.Text -notmatch "-Group 'Pr'") { throw 'PR workflow regressions must run exactly once in their own Pr suite so template builds can execute concurrently in CI and locally.' }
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
    $workflow -notmatch 'scripts/eval-runners/tests/test-windows-process-ownership\.ps1') {
    throw 'CI must register scripts/eval-runners/tests/test-windows-process-ownership.ps1 in a dedicated Windows validation job.'
}
if ($workflow -notmatch '(?m)^  validate-skill-templates:' -or
    $workflow -notmatch '(?m)^\s+needs:\s+\[validate,\s*validate-windows\]\s*$' -or
    $workflow -notmatch "VALIDATION_RESULT -ne 'success'" -or
    $workflow -notmatch "WINDOWS_VALIDATION_RESULT -ne 'success'") {
    throw 'The required aggregate check must reject failed, skipped, or cancelled Linux or Windows suites.'
}
Write-Output 'CI suite coverage: PASS'

# Exercise the production validation block against both supported content layouts.
& {
    $tokens = $null
    $parseErrors = $null
    $validatorAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repoRoot 'scripts/validate-skill-templates.ps1'), [ref]$tokens, [ref]$parseErrors)
    foreach ($name in @('Assert-Contains', 'Assert-NotContains')) {
        $definition = $validatorAst.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    $command = $validatorAst.Find({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-ValidationResult' -and $node.Extent.Text.Contains("-Name 'Git visual commits skill enforces subject, identity, and grouping locks'") }, $true)
    $action = @($command.CommandElements | Where-Object { $_ -is [Management.Automation.Language.ScriptBlockExpressionAst] })[0].ScriptBlock.GetScriptBlock()
    $skillPath = 'skills/git-visual-commits/SKILL.md'
    $examplesPath = 'skills/git-visual-commits/references/grouping-examples.md'
    $currentSkill = [IO.File]::ReadAllText((Join-Path $repoRoot $skillPath))
    $examples = [IO.File]::ReadAllText((Join-Path $repoRoot $examplesPath))
    function Get-FileText {
        param($RepoRoot, $RelativePath, $GitRef)
        if ($RelativePath -eq $skillPath) { return $fixtureSkill }
        if ($RelativePath -eq $examplesPath -and $missingExamples) { throw 'Missing grouping examples fixture' }
        return [IO.File]::ReadAllText((Join-Path $RepoRoot $RelativePath))
    }
    foreach ($case in @('current', 'historical-inline', 'historical-linked', 'broken-historical-link', 'missing-current-reference', 'missing-historical-content')) {
        $Ref = if ($case -in @('current', 'missing-current-reference')) { '' } else { 'fixture-ref' }
        $fixtureSkill = $currentSkill
        $missingExamples = $case -in @('historical-inline', 'broken-historical-link', 'missing-current-reference', 'missing-historical-content')
        if ($case -in @('historical-inline', 'missing-historical-content')) {
            $fixtureSkill = $currentSkill.Replace('[grouping-examples.md](references/grouping-examples.md)', '')
            if ($case -eq 'historical-inline') { $fixtureSkill += "`n$examples" }
        }
        $failure = $null
        try { & $action } catch { $failure = $_ }
        $shouldFail = $case -in @('broken-historical-link', 'missing-current-reference', 'missing-historical-content')
        if ($shouldFail -ne ($null -ne $failure)) { throw "Grouping reference regression '$case' failed: $failure" }
    }
    Write-Output 'Grouping reference layouts: PASS (6 cases)'
}

# A revision check must never register a regression that reads working-tree scaffolds.
& {
    $tokens = $null
    $parseErrors = $null
    $validatorAst = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repoRoot 'scripts/validate-skill-templates.ps1'), [ref]$tokens, [ref]$parseErrors)
    $command = $validatorAst.Find({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-ValidationResult' -and $node.Extent.Text.Contains("-Name 'Generated app and library scaffolds execute Codebelt v12 tests with native MTP artifacts'") }, $true)
    if ($null -eq $command) { throw 'Missing scaffold MTP validation entry.' }
    $guard = $command.Parent
    while ($null -ne $guard -and $guard -isnot [Management.Automation.Language.IfStatementAst]) { $guard = $guard.Parent }
    if ($null -eq $guard) { throw 'Working-tree scaffold execution must be guarded in ref mode.' }
    $registered = [Collections.Generic.List[string]]::new()
    function Add-ValidationResult {
        param($Results, $Name, $Action)
        $registered.Add($Name)
    }
    $results = @()
    $Suite = 'Templates'
    foreach ($Ref in @('', ' ', 'HEAD', 'fixture-ref')) {
        $registered.Clear()
        & ([scriptblock]::Create($guard.Extent.Text))
        $expected = if ([string]::IsNullOrWhiteSpace($Ref)) { 1 } else { 0 }
        if ($registered.Count -ne $expected) { throw "Scaffold MTP ref guard failed for '$Ref'." }
    }
    Write-Output 'Scaffold MTP ref scope: PASS (4 cases)'
}
