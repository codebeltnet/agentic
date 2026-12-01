<#!
.SYNOPSIS
    Deterministic stand-in for the Claude Code CLI. Never contacts a model.

.DESCRIPTION
    Emulates the model-free `--version`/`--help` probes and the headless
    `-p --output-format stream-json` surface. The scenario is read from
    `$HOME/claude-fake-scenario.txt` because the runner launches the session with
    a clean environment. Every session invocation appends one JSON line to
    `claude-fake-cli-log.jsonl` in its working directory; `purge` records its
    path in `purge-log.txt` under CLAUDE_CONFIG_DIR (the fake host config).
#>
$ErrorActionPreference = 'Stop'
$arguments = [string[]]$args

if ($arguments -contains '--version') { Write-Output '9.9.9-fixture (Claude Code)'; exit 0 }
if ($arguments.Length -gt 0 -and $arguments[0] -eq 'purge') {
    [IO.File]::AppendAllText((Join-Path $env:CLAUDE_CONFIG_DIR 'purge-log.txt'), ($arguments[1] + "`n"), [Text.UTF8Encoding]::new($false))
    exit 0
}
if ($arguments -contains '--help') {
    Write-Output 'Usage: claude [options]'
    Write-Output '  -p, --print  --output-format <format> (choices: "text", "json", "stream-json")  --verbose'
    Write-Output '  --model <model>  --session-id <uuid>  -r, --resume [value]  --effort <level>'
    Write-Output '  --permission-mode <mode> (choices: "acceptEdits", "bypassPermissions", "plan")'
    Write-Output '  --setting-sources <sources>  --strict-mcp-config  --safe-mode'
    exit 0
}

function Get-ArgumentValue([string]$Name) {
    $index = [Array]::IndexOf($arguments, $Name)
    if ($index -lt 0 -or $index + 1 -ge $arguments.Length) { return $null }
    return $arguments[$index + 1]
}

$utf8 = [Text.UTF8Encoding]::new($false)
$stdin = [Console]::OpenStandardInput()
$buffer = [IO.MemoryStream]::new()
$stdin.CopyTo($buffer)
$promptBytes = $buffer.ToArray()
$sha = [Security.Cryptography.SHA256]::Create()
$promptSha = ([BitConverter]::ToString($sha.ComputeHash($promptBytes))).Replace('-', '').ToLowerInvariant()

$scenarioPath = Join-Path $env:HOME 'claude-fake-scenario.txt'
$scenario = if (Test-Path -LiteralPath $scenarioPath) { ([IO.File]::ReadAllText($scenarioPath)).Trim() } else { 'normal' }
$model = Get-ArgumentValue '--model'
$resume = Get-ArgumentValue '--resume'
$sessionId = if ($resume) { $resume } else { Get-ArgumentValue '--session-id' }
$cwd = (Get-Location).Path
# Safe mode suppresses every user and project skill; only a broken suppression lists them.
$skills = @()

$logPath = Join-Path $cwd 'claude-fake-cli-log.jsonl'
$log = [ordered]@{
    arguments = $arguments
    scenario = $scenario
    prompt_sha256 = $promptSha
    cwd = $cwd
    home = $env:HOME
    claude_config_dir = $env:CLAUDE_CONFIG_DIR
    subagent_model = $env:CLAUDE_CODE_SUBAGENT_MODEL
    credential_present = -not [string]::IsNullOrWhiteSpace($env:CLAUDE_CODE_OAUTH_TOKEN) -or -not [string]::IsNullOrWhiteSpace($env:ANTHROPIC_API_KEY)
    staged_skill_visible = Test-Path -LiteralPath (Join-Path (Split-Path -Parent $cwd) 'skill')
    interaction_visible = Test-Path -LiteralPath (Join-Path (Split-Path -Parent $cwd) 'interaction.json')
}
[IO.File]::AppendAllText($logPath, (($log | ConvertTo-Json -Compress -Depth 5) + "`n"), $utf8)

if ($scenario -eq 'timeout') { Start-Sleep -Seconds 30; exit 0 }
if ($scenario -eq 'slow-turns') { Start-Sleep -Seconds 5 }
if ($scenario -eq 'candidate-leak') { $skills = @('candidate') }
if ($scenario -eq 'ambient-leak') { $skills = @('ambient-skill') }
$initModel = if ($scenario -eq 'model-mismatch') { 'claude-other-model' } else { $model }
$reportedSession = if ($scenario -eq 'session-mismatch') { [guid]::NewGuid().ToString() } else { $sessionId }
$turn = @(Get-Content -LiteralPath $logPath).Count

function Write-Event([object]$Value) { [Console]::Out.WriteLine(($Value | ConvertTo-Json -Compress -Depth 10)) }
Write-Event ([ordered]@{ type = 'system'; subtype = 'init'; session_id = $reportedSession; cwd = $cwd; model = $initModel; permissionMode = 'bypassPermissions'; apiKeySource = 'none'; claude_code_version = '9.9.9-fixture'; skills = @($skills); plugins = @(); mcp_servers = @(); tools = @('Bash', 'Read', 'Skill') })
$content = @([ordered]@{ type = 'text'; text = "fake turn $turn" }, [ordered]@{ type = 'tool_use'; id = 'toolu_fixture'; name = 'Read'; input = [ordered]@{ file_path = 'README.md' } })
Write-Event ([ordered]@{ type = 'assistant'; session_id = $reportedSession; parent_tool_use_id = $null; message = [ordered]@{ model = $initModel; content = $content } })
$isError = $scenario -eq 'error'
Write-Event ([ordered]@{ type = 'result'; subtype = if ($isError) { 'error_during_execution' } else { 'success' }; is_error = $isError; session_id = $reportedSession; result = "Claude fixture final response turn $turn"; num_turns = 1; duration_ms = 10; duration_api_ms = 8; total_cost_usd = 0.0125; usage = [ordered]@{ input_tokens = 100; cache_creation_input_tokens = 20; cache_read_input_tokens = 300; output_tokens = 50 } })
if ($isError) { exit 1 }
exit 0
