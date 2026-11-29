#requires -Version 7.0
param(
    [ValidateSet('Extension', 'Recipes', 'Resume', 'Companion', 'Delegate')]
    [string[]]$Case = @('Extension', 'Recipes', 'Resume', 'Companion', 'Delegate')
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot '../../../scripts/file-based-app.ps1')
$app = Get-FileBasedAppCommand -SourcePath (Join-Path $PSScriptRoot 'docfx.cs')
$generator = Join-Path $PSScriptRoot 'generate-run-actions.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('docfx-scoped-examples-' + [guid]::NewGuid().ToString('N'))

function Write-Fixture([string]$RelativePath, [string]$Content) {
    $path = Join-Path $repo $RelativePath
    $null = New-Item -ItemType Directory -Force (Split-Path -Parent $path)
    [IO.File]::WriteAllText($path, $Content.Replace("`r`n", "`n"))
}

function Invoke-Validator([string[]]$ExtraArgs) {
    $output = & $app.Executable @($app.ArgumentPrefix + @('--repo-root', $repo, '--quiet', '--json') + $ExtraArgs) 2>$null
    $code = $LASTEXITCODE
    $report = ($output -join "`n") | ConvertFrom-Json
    if ($null -eq $report.summary) { throw "Validator did not produce a report (exit=$code): $output" }
    [pscustomobject]@{ ExitCode = $code; Report = $report }
}

function Invoke-RecipeCheck([string]$Selector) {
    # Reuse the prebuilt validator for inventory, as the run-action regression suite does.
    function dotnet {
        $firstArg = [Array]::IndexOf($args, '--repo-root')
        & (Get-Command $app.Executable -CommandType Application | Select-Object -First 1).Source @(
            $app.ArgumentPrefix + $args[$firstArg..($args.Length - 1)]
        )
        $global:LASTEXITCODE = $LASTEXITCODE
    }
    $output = & $generator --repo-root $repo --check-recipes --json --uid $Selector
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Report = ($output | ConvertFrom-Json) }
}

function New-Example([string]$Uid, [string]$Code) {
    "---`nuid: $Uid`nexample: *content`n---`n`nCreate a widget in a standalone console application and print its name to confirm the default value is alpha.`n`n``````csharp`n$Code`n```````n"
}

$project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>'
$widgetUid = 'Demo.Core.Widget'
$methodUid = 'Demo.Core.TextExtensions.NormalizeName(System.String)'
$widgetPage = '.docfx/api/types/Demo.Core.Widget.md'
$failures = [Collections.Generic.List[string]]::new()
try {
    foreach ($scenario in $Case) {
        $repo = Join-Path $root $scenario
        Write-Fixture 'src/Demo.Core/Demo.Core.csproj' $project
        Write-Fixture 'src/Demo.Core/Widget.cs' @'
namespace Demo.Core;
public sealed class Widget { public string Name => "alpha"; }
public static class WidgetFactory { public static Widget Create() => new(); }
public static class TextExtensions
{
    public static string NormalizeName(this string value) => value.Trim();
    public static string OtherName(this string value) => value.ToUpperInvariant();
}
'@
        Write-Fixture '.docfx/docfx.json' @'
{
  "metadata": [{"src":[{"src":"../","files":["src/Demo.Core/Demo.Core.csproj"]}],"dest":"api","properties":{"TargetFramework":"net10.0"}}],
  "build":{"content":[{"files":["*.md"],"exclude":["api/types/**","api/namespaces/**"]}],"overwrite":[{"files":["api/types/**/*.md","api/namespaces/**/*.md"]}],"dest":"_site"}
}
'@
        Write-Fixture 'AGENTS.md' "<!-- dotnet-docfx-digest:start -->`nManaged DocFX guidance.`n<!-- dotnet-docfx-digest:end -->"
        Write-Fixture '.docfx/api/namespaces/Demo.Core.md' "---`nuid: Demo.Core`n---`n`nProvides widget operations."
        Write-Fixture $widgetPage (New-Example $widgetUid "// Program.cs`nusing System;`nusing Demo.Core;`nConsole.WriteLine(new Widget().Name);")
        Write-Fixture '.docfx/api/types/Demo.Core.TextExtensions.md' (@'
---
uid: Demo.Core.TextExtensions
example: *content
---

Normalize a name by trimming surrounding spaces.

```csharp
// Program.cs
using System;
using Demo.Core;
var name = " alpha ";
Console.WriteLine(name.NormalizeName());
```

Convert a name to uppercase.

```csharp
// Program.cs
using System;
using Demo.Core;
var name = "alpha";
Console.WriteLine(name.OtherName());
```
'@)
        try {
            switch ($scenario) {
                'Extension' {
                    $ledgerPath = Join-Path $root 'ledger.json'
                    $result = Invoke-Validator @('--build-api-model', '--uid', $methodUid, '--validate-samples', '--init-behavioral-ledger', $ledgerPath)
                    if (-not (Test-Path -LiteralPath $ledgerPath)) {
                        throw "Fixture did not initialize a ledger: $($result.Report.errors | ConvertTo-Json -Compress)"
                    }
                    $ledger = Get-Content -LiteralPath $ledgerPath -Raw | ConvertFrom-Json
                    $ids = @($ledger.examples | ForEach-Object exampleId)
                    if ($result.Report.summary.samplesCompiled -ne 1 -or $ids.Count -ne 1 -or $ids[0] -cne 'Demo.Core.TextExtensions#1') {
                        throw "Expected one compiled and reviewed-in-scope declaring-class fence. Compiled=$($result.Report.summary.samplesCompiled), ledger=[$ids], errors=$($result.Report.errors.code -join ',')."
                    }
                }
                'Recipes' {
                    $firstCode = 'System.Console.WriteLine("one");'
                    $secondCode = 'System.Console.WriteLine("two");'
                    $uid = 'Demo.Core.Multi'
                    $page = New-Example $uid $firstCode
                    Write-Fixture '.docfx/api/types/Demo.Core.Multi.md' ($page + "`n``````csharp`n$secondCode`n```````n")
                    $ordinal = 0
                    $recipes = foreach ($code in $firstCode, $secondCode) {
                        $ordinal++
                        @{
                            uid = $uid
                            exampleId = "$uid#$ordinal"
                            fenceOrdinal = $ordinal
                            sourceSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($code)))
                            manifest = @{ schemaVersion = 1; mode = 'console'; framework = 'net10.0'; dependsOn = @() }
                        }
                    }
                    Write-Fixture '.docfx/run-actions.settings.json' (@{ examples = @($recipes) } | ConvertTo-Json -Depth 8)
                    $result = Invoke-RecipeCheck "$uid#1"
                    if ($result.ExitCode -ne 0 -or $result.Report.issues.Count -ne 0 -or $result.Report.summary.matched -ne 1) {
                        throw "Expected only the selected recipe to be checked: $($result.Report | ConvertTo-Json -Compress -Depth 8)"
                    }
                    $both = Invoke-RecipeCheck $uid
                    if ($both.ExitCode -ne 0 -or $both.Report.summary.matched -ne 2) {
                        throw 'A bare UID must still check both indexed recipes.'
                    }
                }
                'Resume' {
                    $manifest = Join-Path $root 'scope.json'
                    $prepared = Invoke-Validator @('--uid', "$widgetUid#1", '--project-manifest', $manifest)
                    if ($prepared.Report.scope.scopeKind -ne 'uid' -or $prepared.Report.scope.selectedExamples -cnotcontains "$widgetUid#1") {
                        throw "Fixture did not create the requested UID scope: $($prepared.Report.scope | ConvertTo-Json -Compress)"
                    }
                    $resumed = Invoke-Validator @('--resume-project-manifest', $manifest, '--validate-samples')
                    if ($resumed.Report.scope.selectedExamples -cnotcontains "$widgetUid#1" -or $resumed.Report.summary.samplesCompiled -ne 1) {
                        throw "UID resume widened or lost its scope. Compiled=$($resumed.Report.summary.samplesCompiled), errors=$($resumed.Report.errors.code -join ',')."
                    }
                    $mismatch = Invoke-Validator @('--resume-project-manifest', $manifest, '--uid', 'Demo.Core.TextExtensions#2', '--validate-samples')
                    if ($mismatch.Report.errors.code -notcontains 'PROJECT_MANIFEST_INVALID' -or $mismatch.Report.summary.samplesCompiled -ne 0) {
                        throw 'Conflicting selectors must fail closed when resuming a UID-scoped manifest.'
                    }
                }
                'Companion' {
                    Write-Fixture 'src/Demo.Companion/Demo.Companion.csproj' ($project.Replace('</Project>', '<ItemGroup><ProjectReference Include="../Demo.Core/Demo.Core.csproj" /></ItemGroup></Project>'))
                    Write-Fixture 'src/Demo.Companion/Names.cs' @'
using Demo.Core;
namespace Demo.Companion;
public static class Names { public static string Read(Widget widget) => widget.Name; }
'@
                    Write-Fixture $widgetPage (New-Example $widgetUid "// Program.cs`nusing System;`nusing Demo.Core;`nusing Demo.Companion;`nConsole.WriteLine(Names.Read(new Widget()));")
                    $scoped = Invoke-Validator @('--uid', $widgetUid, '--validate-samples')
                    if ($scoped.Report.summary.samplesCompiled -ne 1) { throw "UID control did not compile: $($scoped.Report.errors | ConvertTo-Json -Compress)" }
                    $whole = Invoke-Validator @('--validate-samples')
                    if (@($whole.Report.errors | Where-Object code -eq 'SAMPLE_COMPILE_FAILED').Count -gt 0 -or $whole.Report.summary.samplesCompiled -lt 3) {
                        throw "Repository-wide compile failed with the same companion import: $($whole.Report.errors | Where-Object code -eq 'SAMPLE_COMPILE_FAILED' | ConvertTo-Json -Compress)"
                    }
                }
                'Delegate' {
                    $delegate = "// Program.cs`nusing System;`nusing Demo.Core;`nFunc<string> read = () => WidgetFactory.Create().Name;`n"
                    Write-Fixture $widgetPage (New-Example $widgetUid ($delegate + 'Console.WriteLine(read());'))
                    $called = Invoke-Validator @('--uid', $widgetUid)
                    if ($called.Report.errors.code -contains 'EXAMPLE_TARGET_NOT_USED') { throw 'Direct delegate invocation must count as target usage.' }
                    Write-Fixture $widgetPage (New-Example $widgetUid ($delegate + 'Console.WriteLine("ready");'))
                    $uncalled = Invoke-Validator @('--uid', $widgetUid)
                    if ($uncalled.Report.errors.code -notcontains 'EXAMPLE_TARGET_NOT_USED') { throw 'An uncalled delegate was counted as target usage.' }

                    $query = 'names.Select(name => WidgetFactory.Create().Name)'
                    $program = "// Program.cs`nusing System;`nusing System.Linq;`nusing Demo.Core;`nvar names = new[] { `"alpha`" };`n"
                    $callbacks = @(
                        @{ Code = "Console.WriteLine($query.ToArray()[0]);"; Executed = $true },
                        @{ Code = "Console.WriteLine(Enumerable.ToArray(source: $query)[0]);"; Executed = $true },
                        @{ Code = "var pending = $query; Console.WriteLine(`"ready`" );"; Executed = $false },
                        @{ Code = "return; Console.WriteLine($query.ToArray()[0]);"; Executed = $false },
                        @{ Code = "if (false) { Console.WriteLine($query.ToArray()[0]); }"; Executed = $false },
                        @{ Code = "Console.WriteLine($query.Count());"; Executed = $false },
                        @{ Code = "return; Console.WriteLine(((Func<string>)(() => WidgetFactory.Create().Name))());"; Executed = $false }
                    )
                    foreach ($callback in $callbacks) {
                        Write-Fixture $widgetPage (New-Example $widgetUid ($program + $callback.Code))
                        $result = Invoke-Validator @('--uid', $widgetUid)
                        $used = $result.Report.errors.code -notcontains 'EXAMPLE_TARGET_NOT_USED'
                        if ($used -ne $callback.Executed) {
                            throw "Expected callback execution=$($callback.Executed) for $($callback.Code) Errors=$($result.Report.errors.code -join ',')."
                        }
                    }
                }
            }
            Write-Host "[PASS] $scenario"
        } catch {
            $failures.Add("${scenario}: $($_.Exception.Message)")
            Write-Host "[FAIL] $($failures[-1])"
        }
    }
    if ($failures.Count) { throw ($failures -join "`n") }
    Write-Host 'Scoped example correctness regressions passed.'
} finally {
    if (Test-Path -LiteralPath $root) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
exit 0
