[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$validator = Join-Path $PSScriptRoot 'validate-commit-trailers.ps1'
$failures = [System.Collections.Generic.List[string]]::new()
$passes = 0

function Invoke-TrailerCase {
    param(
        [Parameter(Mandatory)]
        [string] $Name,

        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string] $Message,

        [switch] $AllowVerifiedCoAuthors,

        [scriptblock] $AccountResolver,

        [Parameter(Mandatory)]
        [bool] $ShouldPass,

        [string[]] $ExpectedError = @()
    )

    $succeeded = $false
    $output = ''
    try {
        $params = @{ Message = $Message }
        if ($AllowVerifiedCoAuthors) { $params.AllowVerifiedCoAuthors = $true }
        if ($null -ne $AccountResolver) { $params.AccountResolver = $AccountResolver }
        $output = (& $validator @params 2>&1 | Out-String).Trim()
        $succeeded = $true
    }
    catch {
        $output = $_.Exception.Message
    }

    if ($succeeded -ne $ShouldPass) {
        $script:failures.Add("$Name expected pass=$ShouldPass but pass=$succeeded. Output: $output")
        return
    }

    foreach ($needle in $ExpectedError) {
        if (-not $output.Contains($needle, [System.StringComparison]::OrdinalIgnoreCase)) {
            $script:failures.Add("$Name did not report expected text '$needle'. Output: $output")
            return
        }
    }

    $script:passes++
}

$neverCalledResolver = {
    param([string] $Endpoint)
    throw "Unexpected resolver call for '$Endpoint'"
}

$mockResolver = {
    param([string] $Endpoint)
    switch ($Endpoint) {
        'user/12345' { return [pscustomobject]@{ login = 'janedoe'; type = 'User' } }
        'user/223556219' { return [pscustomobject]@{ login = 'Copilot'; type = 'Bot' } }
        'user/99999' { return [pscustomobject]@{ login = 'otheruser'; type = 'User' } }
        'user/77777' { return [pscustomobject]@{ login = 'migrated'; type = 'Mannequin' } }
        'users/janedoe' { return [pscustomobject]@{ login = 'janedoe'; type = 'User'; email = 'jane@example.com' } }
        'users/mismatch' { return [pscustomobject]@{ login = 'mismatch'; type = 'User'; email = 'different@example.com' } }
        'search/users?q=jane%40example.com%20in%3Aemail' { return [pscustomobject]@{ total_count = 1; items = @([pscustomobject]@{ login = 'janedoe' }) } }
        'search/users?q=mismatch%40example.com%20in%3Aemail' { return [pscustomobject]@{ total_count = 1; items = @([pscustomobject]@{ login = 'mismatch' }) } }
        'search/users?q=noreply%40anthropic.com%20in%3Aemail' { return [pscustomobject]@{ total_count = 0; items = @() } }
        'search/users?q=noreply%40freebuff.dev%20in%3Aemail' { return [pscustomobject]@{ total_count = 0; items = @() } }
        'search/users?q=ambiguous%40example.com%20in%3Aemail' { return [pscustomobject]@{ total_count = 2; items = @([pscustomobject]@{ login = 'a' }, [pscustomobject]@{ login = 'b' }) } }
        default { throw "HTTP 404 Not Found for $Endpoint" }
    }
}

$failingResolver = {
    param([string] $Endpoint)
    throw 'GitHub CLI (gh) is unavailable'
}

Invoke-TrailerCase -Name 'clean message passes offline' -Message "🐛 fix parser edge case`n`nPreserve empty trailing segments." -AccountResolver $neverCalledResolver -ShouldPass $true
Invoke-TrailerCase -Name 'empty body passes offline' -Message '' -AccountResolver $neverCalledResolver -ShouldPass $true

Invoke-TrailerCase -Name 'default forbids Claude trailer offline' -Message "🐛 fix parser`n`nCo-Authored-By: Claude <noreply@anthropic.com>" -AccountResolver $neverCalledResolver -ShouldPass $false -ExpectedError @('forbidden by default', 'Claude')
Invoke-TrailerCase -Name 'default forbids Copilot trailer offline' -Message "🐛 fix parser`n`nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>" -AccountResolver $neverCalledResolver -ShouldPass $false -ExpectedError @('forbidden by default', 'Copilot')
Invoke-TrailerCase -Name 'default forbids Freebuff trailer offline' -Message "🐛 fix parser`n`nCo-Authored-By: Freebuff <noreply@freebuff.dev>" -AccountResolver $neverCalledResolver -ShouldPass $false -ExpectedError @('forbidden by default', 'Freebuff')
Invoke-TrailerCase -Name 'default forbids even human trailer without explicit opt-in' -Message "🐛 fix parser`n`nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>" -AccountResolver $neverCalledResolver -ShouldPass $false -ExpectedError @('forbidden by default')

Invoke-TrailerCase -Name 'opt-in allows verified noreply id User' -Message "🐛 fix parser`n`nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $true
Invoke-TrailerCase -Name 'opt-in allows verified noreply login User' -Message "🐛 fix parser`n`nCo-authored-by: Jane Doe <janedoe@users.noreply.github.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $true
Invoke-TrailerCase -Name 'opt-in allows verified public email User' -Message "🐛 fix parser`n`nCo-authored-by: Jane Doe <jane@example.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $true

Invoke-TrailerCase -Name 'opt-in rejects Copilot Bot trailer' -Message "🐛 fix parser`n`nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $false -ExpectedError @('GitHub Bot', '@Copilot', 'remove this trailer')
Invoke-TrailerCase -Name 'opt-in rejects unmapped Claude trailer' -Message "🐛 fix parser`n`nCo-Authored-By: Claude <noreply@anthropic.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $false -ExpectedError @('could not be deterministically resolved', 'remove this trailer')
Invoke-TrailerCase -Name 'opt-in rejects unmapped Freebuff trailer' -Message "🐛 fix parser`n`nCo-Authored-By: Freebuff <noreply@freebuff.dev>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $false -ExpectedError @('could not be deterministically resolved', 'remove this trailer')
Invoke-TrailerCase -Name 'opt-in rejects Mannequin account' -Message "🐛 fix parser`n`nCo-authored-by: Migrated <77777+migrated@users.noreply.github.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $false -ExpectedError @('GitHub Mannequin', 'remove this trailer')
Invoke-TrailerCase -Name 'opt-in rejects mismatched noreply id and login' -Message "🐛 fix parser`n`nCo-authored-by: Jane <99999+janedoe@users.noreply.github.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $false -ExpectedError @('does not match', 'remove this trailer')
Invoke-TrailerCase -Name 'opt-in rejects non-matching public email' -Message "🐛 fix parser`n`nCo-authored-by: Mismatch <mismatch@example.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $false -ExpectedError @('does not match the verified public email', 'remove this trailer')
Invoke-TrailerCase -Name 'opt-in rejects ambiguous email match' -Message "🐛 fix parser`n`nCo-authored-by: Ambiguous <ambiguous@example.com>" -AllowVerifiedCoAuthors -AccountResolver $mockResolver -ShouldPass $false -ExpectedError @('ambiguous', 'remove this trailer')
Invoke-TrailerCase -Name 'opt-in rejects malformed trailer' -Message "🐛 fix parser`n`nCo-authored-by: Claude" -AllowVerifiedCoAuthors -AccountResolver $neverCalledResolver -ShouldPass $false -ExpectedError @('Malformed Co-authored-by trailer')
Invoke-TrailerCase -Name 'opt-in fails closed when gh is unavailable' -Message "🐛 fix parser`n`nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>" -AllowVerifiedCoAuthors -AccountResolver $failingResolver -ShouldPass $false -ExpectedError @('could not be verified', 'remove this trailer')

$tempRepo = Join-Path ([System.IO.Path]::GetTempPath()) ('git-visual-commits-trailer-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRepo -Force | Out-Null
try {
    & git -C $tempRepo init --quiet | Out-Null
    & git -C $tempRepo config user.name 'Test User'
    & git -C $tempRepo config user.email 'test@example.com'
    Set-Content -LiteralPath (Join-Path $tempRepo 'sample.txt') -Value 'one'
    & git -C $tempRepo add sample.txt | Out-Null
    & git -C $tempRepo commit --quiet -m '📝 add sample file' -m 'Keep commit body free of trailers.' | Out-Null

    $cleanOutput = (& $validator -Commit HEAD -RepositoryPath $tempRepo -AccountResolver $neverCalledResolver 2>&1 | Out-String).Trim()
    $cleanJson = $cleanOutput | ConvertFrom-Json
    if (-not $cleanJson.Valid -or $cleanJson.TrailerCount -ne 0) {
        $failures.Add("commit HEAD clean check failed: $cleanOutput")
    }
    else {
        $passes++
    }

    Set-Content -LiteralPath (Join-Path $tempRepo 'sample.txt') -Value 'two'
    & git -C $tempRepo add sample.txt | Out-Null
    & git -C $tempRepo commit --quiet -m '🐛 update sample file' -m "Injected trailer test.`n`nCo-Authored-By: Claude <noreply@anthropic.com>" | Out-Null

    $caught = $false
    try {
        & $validator -Commit HEAD -RepositoryPath $tempRepo -AccountResolver $neverCalledResolver | Out-Null
    }
    catch {
        if ($_.Exception.Message -match 'forbidden by default') {
            $caught = $true
        }
    }
    if (-not $caught) {
        $failures.Add('commit HEAD check failed to reject injected Claude Co-Authored-By trailer')
    }
    else {
        $passes++
    }
}
finally {
    if (Test-Path -LiteralPath $tempRepo) {
        Remove-Item -LiteralPath $tempRepo -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($failures.Count -gt 0) {
    throw ("Commit-trailer validation failed:`n- " + ($failures -join "`n- "))
}

"Commit-trailer validation passed: $passes cases."
