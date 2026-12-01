[CmdletBinding(DefaultParameterSetName = 'Message')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Message')]
    [AllowEmptyString()]
    [string] $Message,

    [Parameter(Mandatory, ParameterSetName = 'Commit')]
    [string] $Commit,

    [Parameter(ParameterSetName = 'Commit')]
    [string] $RepositoryPath,

    [switch] $AllowVerifiedCoAuthors,

    [scriptblock] $AccountResolver
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($PSCmdlet.ParameterSetName -eq 'Commit') {
    $gitArgs = @()
    if (-not [string]::IsNullOrWhiteSpace($RepositoryPath)) {
        $gitArgs += @('-C', $RepositoryPath)
    }
    $gitArgs += @('log', '-1', '--format=%B', $Commit)
    $rawCommit = & git @gitArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to read commit message for '$Commit': $(($rawCommit | Out-String).Trim())"
    }
    $Message = ($rawCommit -join "`n")
}

$trailerLines = [System.Collections.Generic.List[string]]::new()
foreach ($line in ($Message -split '\r?\n')) {
    if ($line -imatch '^\s*Co-authored-by\s*:') {
        $trailerLines.Add($line.Trim())
    }
}

if ($trailerLines.Count -eq 0) {
    [pscustomobject]@{
        Valid             = $true
        TrailerCount      = 0
        VerifiedCoAuthors = @()
    } | ConvertTo-Json -Depth 4
    return
}

if (-not $AllowVerifiedCoAuthors) {
    $details = ($trailerLines | ForEach-Object { "- $_" }) -join [Environment]::NewLine
    throw ("Co-authored-by trailers are forbidden by default. Remove every Co-authored-by trailer before committing (or amend the commit to strip it), unless the user explicitly requested a verified GitHub User co-author:" + [Environment]::NewLine + $details)
}

if ($null -eq $AccountResolver) {
    $AccountResolver = {
        param([string] $Endpoint)
        $gh = Get-Command gh -ErrorAction SilentlyContinue
        if (-not $gh) {
            throw 'GitHub CLI (gh) is unavailable; cannot verify Co-authored-by identity.'
        }
        $output = & $gh.Source api --method GET $Endpoint 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "GitHub API lookup failed for '$Endpoint': $(($output | Out-String).Trim())"
        }
        return ($output | Out-String | ConvertFrom-Json)
    }
}

$errors = [System.Collections.Generic.List[string]]::new()
$verified = [System.Collections.Generic.List[object]]::new()

foreach ($line in $trailerLines) {
    $match = [regex]::Match($line, '(?i)^Co-authored-by:\s*(?<name>.+?)\s*<(?<email>[^<>\s]+@[^<>\s]+)>\s*$')
    if (-not $match.Success) {
        $errors.Add("Malformed Co-authored-by trailer '$line'; remove this trailer.")
        continue
    }

    $email = $match.Groups['email'].Value.Trim()
    try {
        $noreply = [regex]::Match($email, '(?i)^(?:(?<id>\d+)\+)?(?<login>[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)@users\.noreply\.github\.com$')
        if ($noreply.Success) {
            $id = $noreply.Groups['id'].Value
            $login = $noreply.Groups['login'].Value
            $endpoint = if ($id) { "user/$id" } else { "users/$([uri]::EscapeDataString($login))" }
            $account = & $AccountResolver $endpoint
            if ($null -eq $account -or [string]::IsNullOrWhiteSpace([string] $account.login)) {
                $errors.Add("Co-authored-by '$line' did not resolve to a GitHub account; remove this trailer.")
                continue
            }
            if ([string] $account.type -cne 'User') {
                $errors.Add("Co-authored-by '$line' resolves to GitHub $($account.type) '@$($account.login)', not a GitHub User; remove this trailer.")
                continue
            }
            if ([string] $account.login -ine $login) {
                $errors.Add("Co-authored-by '$line' resolves to '@$($account.login)', which does not match '$login'; remove this trailer.")
                continue
            }
            $verified.Add([pscustomobject]@{
                Line  = $line
                Login = [string] $account.login
                Type  = [string] $account.type
            })
        }
        else {
            $searchEndpoint = "search/users?q=$([uri]::EscapeDataString("$email in:email"))"
            $search = & $AccountResolver $searchEndpoint
            $items = @()
            if ($null -ne $search -and $null -ne $search.items) {
                $items = @($search.items)
            }
            $totalCount = if ($null -ne $search -and $null -ne $search.total_count) { [int] $search.total_count } else { $items.Count }
            if ($totalCount -eq 0 -or $items.Count -eq 0) {
                $errors.Add("Co-authored-by '$line' could not be deterministically resolved to a GitHub User account; remove this trailer.")
                continue
            }
            if ($totalCount -gt 1 -or $items.Count -gt 1) {
                $errors.Add("Co-authored-by '$line' matched multiple GitHub accounts and is ambiguous; remove this trailer.")
                continue
            }
            $candidateLogin = [string] $items[0].login
            $account = & $AccountResolver "users/$([uri]::EscapeDataString($candidateLogin))"
            if ($null -eq $account -or [string]::IsNullOrWhiteSpace([string] $account.login)) {
                $errors.Add("Co-authored-by '$line' did not resolve to a GitHub account; remove this trailer.")
                continue
            }
            if ([string] $account.type -cne 'User') {
                $errors.Add("Co-authored-by '$line' resolves to GitHub $($account.type) '@$($account.login)', not a GitHub User; remove this trailer.")
                continue
            }
            if ([string]::IsNullOrWhiteSpace([string] $account.email) -or [string] $account.email -ine $email) {
                $errors.Add("Co-authored-by '$line' does not match the verified public email of '@$($account.login)'; remove this trailer.")
                continue
            }
            $verified.Add([pscustomobject]@{
                Line  = $line
                Login = [string] $account.login
                Type  = [string] $account.type
            })
        }
    }
    catch {
        $errors.Add("Co-authored-by '$line' could not be verified as a GitHub User ($($_.Exception.Message)); remove this trailer.")
    }
}

if ($errors.Count -gt 0) {
    throw ($errors -join [Environment]::NewLine)
}

[pscustomobject]@{
    Valid             = $true
    TrailerCount      = $trailerLines.Count
    VerifiedCoAuthors = @($verified)
} | ConvertTo-Json -Depth 4
