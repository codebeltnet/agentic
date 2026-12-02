[CmdletBinding()]
param(
    [Parameter()]
    [string] $Repository = '.',

    [Parameter()]
    [string] $BaseRef,

    [Parameter()]
    [string] $HeadRef = 'HEAD',

    # Release intent. Defaults to the version prefix of the branch behind HeadRef.
    [Parameter()]
    [string] $TargetVersion,

    # The operator states that the target version continues work that is already merged into the comparison branch.
    [Parameter()]
    [switch] $ContinueRelease,

    # JSON file with the distribution channels and the collected evidence (see references/release-lifecycle.md).
    [Parameter()]
    [string] $PublicationEvidence,

    # Opt-in GitHub Releases lookup. It runs only when the publication status decides the scope.
    [Parameter()]
    [switch] $CheckPublication
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Git {
    param(
        [Parameter(Mandatory)]
        [string[]] $Arguments,

        [Parameter()]
        [switch] $AllowFailure
    )

    $output = @(& git -C $Repository @Arguments 2>&1)
    $exitCode = $LASTEXITCODE

    if ($exitCode -ne 0 -and -not $AllowFailure) {
        $detail = ($output | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
        throw "git $($Arguments -join ' ') failed with exit code ${exitCode}: $detail"
    }

    # Warnings on stderr (for example a broken ref) are not data.
    [pscustomobject]@{
        ExitCode = $exitCode
        Lines = @(foreach ($line in $output) { if ($line -isnot [System.Management.Automation.ErrorRecord]) { $line.ToString() } })
    }
}

function Test-GitRef {
    param(
        [Parameter(Mandatory)]
        [string] $Ref
    )

    (Invoke-Git -Arguments @('rev-parse', '--verify', '--quiet', "$Ref^{commit}") -AllowFailure).ExitCode -eq 0
}

function Resolve-DefaultBaseRef {
    $upstreamResult = Invoke-Git -Arguments @('rev-parse', '--abbrev-ref', '--symbolic-full-name', '@{upstream}') -AllowFailure
    $remoteName = $null

    if ($upstreamResult.ExitCode -eq 0 -and $upstreamResult.Lines.Count -gt 0) {
        $upstream = $upstreamResult.Lines[0]
        $separator = $upstream.IndexOf('/')
        if ($separator -gt 0) {
            $remoteName = $upstream.Substring(0, $separator)
            $script:trackingRemote = $remoteName
        }
    }

    $candidates = [System.Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($remoteName)) {
        $remoteHead = Invoke-Git -Arguments @('symbolic-ref', '--quiet', "refs/remotes/$remoteName/HEAD") -AllowFailure
        if ($remoteHead.ExitCode -eq 0 -and $remoteHead.Lines.Count -gt 0) {
            $candidates.Add(($remoteHead.Lines[0] -replace '^refs/remotes/', ''))
        }

        $candidates.Add("$remoteName/main")
        $candidates.Add("$remoteName/master")
    }

    $originHead = Invoke-Git -Arguments @('symbolic-ref', '--quiet', 'refs/remotes/origin/HEAD') -AllowFailure
    if ($originHead.ExitCode -eq 0 -and $originHead.Lines.Count -gt 0) {
        $candidates.Add(($originHead.Lines[0] -replace '^refs/remotes/', ''))
    }

    $candidates.Add('origin/main')
    $candidates.Add('origin/master')
    $candidates.Add('main')
    $candidates.Add('master')

    foreach ($candidate in $candidates | Select-Object -Unique) {
        if (Test-GitRef -Ref $candidate) {
            return $candidate
        }
    }

    throw 'Unable to resolve a default comparison branch. Pass -BaseRef with the PR target or release base instead of guessing.'
}

# --- Release lifecycle ----------------------------------------------------------------------------------------------
# A Git tag identifies a revision. It does not, by itself, establish that a release has been published.

$semanticVersionPattern = '\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?'

function ConvertTo-ReleaseVersion {
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string] $Text
    )

    $match = [regex]::Match($Text, "^v?($semanticVersionPattern)(?:\+[0-9A-Za-z.-]+)?$")
    $parsed = $null
    if ($match.Success -and [System.Management.Automation.SemanticVersion]::TryParse($match.Groups[1].Value, [ref] $parsed)) {
        return $parsed
    }

    $null
}

function Resolve-TargetVersion {
    if (-not [string]::IsNullOrWhiteSpace($TargetVersion)) {
        $explicit = ConvertTo-ReleaseVersion -Text $TargetVersion
        if ($null -eq $explicit) {
            throw "TargetVersion is not a semantic version: $TargetVersion"
        }

        return $explicit
    }

    $match = [regex]::Match("$headFullName", "^refs/(?:heads|remotes/[^/]+)/v?($semanticVersionPattern)(?:/|$)")
    if ($match.Success) {
        return ConvertTo-ReleaseVersion -Text $match.Groups[1].Value
    }

    $null
}

# Version tags that peel to a commit, as name, version and commit.
function Get-ReleaseTags {
    param(
        [Parameter(Mandatory)]
        [string[]] $Filter
    )

    $format = '%(refname:strip=2)%09%(objecttype)%09%(objectname)%09%(*objecttype)%09%(*objectname)'
    foreach ($line in (Invoke-Git -Arguments (@('for-each-ref', "--format=$format") + $Filter)).Lines) {
        $fields = $line -split "`t"
        $version = ConvertTo-ReleaseVersion -Text $fields[0]
        $commit = if ($fields[1] -eq 'commit') { $fields[2] } elseif ($fields[3] -eq 'commit') { $fields[4] } else { $null }
        if ($null -ne $version -and $null -ne $commit) {
            [pscustomobject]@{ Name = $fields[0]; Version = $version; Commit = $commit }
        }
    }
}

# Versioned changelog headings at a commit. A heading shows release preparation, never publication.
function Get-ChangelogVersions {
    param(
        [Parameter(Mandatory)]
        [string] $Commit
    )

    # A partial clone must not download the file just to look for a heading.
    $previous = $env:GIT_NO_LAZY_FETCH
    $env:GIT_NO_LAZY_FETCH = '1'
    try {
        $headings = Invoke-Git -Arguments @('grep', '-h', '-a', '-G', '--no-line-number', '--no-column', '--no-color', '-e', '^## ', $Commit, '--', ':/CHANGELOG.md') -AllowFailure
    }
    finally {
        $env:GIT_NO_LAZY_FETCH = $previous
    }

    foreach ($line in $headings.Lines) {
        $match = [regex]::Match($line, "^##\s+\[?v?($semanticVersionPattern)(?:\+[0-9A-Za-z.-]+)?(?=\]|\s|$)")
        if ($match.Success) {
            ConvertTo-ReleaseVersion -Text $match.Groups[1].Value
        }
    }
}

function New-EvidenceRecord {
    param($Version, [string] $Channel, [string] $Status, [string] $Authority, [string] $Source)

    [pscustomobject][ordered]@{ version = "$Version"; channel = $Channel; status = $Status; authority = $Authority; source = $Source }
}

function Read-PublicationEvidence {
    if ([string]::IsNullOrWhiteSpace($PublicationEvidence)) {
        return
    }

    $document = Get-Content -LiteralPath $PublicationEvidence -Raw | ConvertFrom-Json -AsHashtable
    if ($document -isnot [System.Collections.IDictionary]) {
        throw "Publication evidence must be a JSON object: $PublicationEvidence"
    }

    $script:channels = @($document['channels'] | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { ([string] $_).Trim().ToLowerInvariant() } | Select-Object -Unique)
    if ($script:channels.Count -gt 0 -and [string]::IsNullOrWhiteSpace($document['channels_source'])) {
        throw 'Publication evidence that declares channels must cite channels_source.'
    }

    $script:suppliedEvidence = @(foreach ($entry in @($document['evidence'] | Where-Object { $null -ne $_ })) {
            $version = ConvertTo-ReleaseVersion -Text ([string] $entry['version'])
            $channel = ([string] $entry['channel']).Trim().ToLowerInvariant()
            if ($null -eq $version -or $channel -eq '' -or [string]::IsNullOrWhiteSpace($entry['source'])) {
                throw 'Every publication evidence entry needs a semantic version, a channel, and a source.'
            }

            if ($entry['status'] -cnotin @('published', 'prepared', 'unpublished', 'unknown')) {
                throw "Unsupported publication evidence status: $($entry['status'])"
            }

            if ($entry['authority'] -cnotin @('observed', 'operator')) {
                throw "Unsupported publication evidence authority: $($entry['authority']). Use observed or operator; repository prose is neither."
            }

            if ($channel -eq '*' -and $entry['authority'] -cne 'operator') {
                throw "Only an operator assertion may cover every channel ('*')."
            }

            New-EvidenceRecord -Version $version -Channel $channel -Status $entry['status'] -Authority $entry['authority'] -Source $entry['source']
        })
}

# Lists GitHub Releases once through gh. Anything but a complete listing is a failure category, never non-publication.
function Get-GitHubReleaseListing {
    $url = Invoke-Git -Arguments @('remote', 'get-url', $script:trackingRemote) -AllowFailure
    $match = if ($url.ExitCode -eq 0 -and $url.Lines.Count -gt 0) { [regex]::Match($url.Lines[0], '^(?:https://(?:[^@/]+@)?|ssh://git@|git@)github\.com[:/]([^/]+)/(.+?)(?:\.git)?/?$') } else { $null }
    if ($null -eq $match -or -not $match.Success) {
        return [pscustomobject]@{ Failure = "unsupported provider: remote '$($script:trackingRemote)' is not a github.com repository"; Releases = @() }
    }

    $gh = Get-Command gh -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $gh) {
        return [pscustomobject]@{ Failure = 'tooling unavailable: gh is not installed'; Releases = @() }
    }

    $start = [System.Diagnostics.ProcessStartInfo]::new($gh.Source)
    foreach ($argument in @('api', '--paginate', "repos/$($match.Groups[1].Value)/$($match.Groups[2].Value)/releases?per_page=100", '--jq', '.[] | [.tag_name, .draft] | @tsv')) {
        $start.ArgumentList.Add($argument)
    }

    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.UseShellExecute = $false
    $start.Environment['GH_PROMPT_DISABLED'] = '1'
    $start.Environment['GH_NO_UPDATE_NOTIFIER'] = '1'
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    [Console]::Error.WriteLine('[START] 0.0s publication check | GitHub Releases')
    $process = [System.Diagnostics.Process]::Start($start)
    $failure = $null
    try {
        $process.StandardInput.Close()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        while ($null -eq $failure -and -not $process.WaitForExit(10000)) {
            [Console]::Error.WriteLine("[HEARTBEAT] $([Math]::Round($watch.Elapsed.TotalSeconds, 1))s publication check | waiting for gh")
            if ($watch.Elapsed.TotalSeconds -ge 30) {
                $process.Kill($true)
                $failure = 'network: the GitHub lookup timed out after 30 seconds'
            }
        }

        if ($null -eq $failure) {
            if (-not [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]] @($stdout, $stderr), 5000)) {
                $failure = 'provider error: the GitHub lookup output could not be read'
            }
            elseif ($process.ExitCode -ne 0) {
                $detail = $stderr.Result
                $failure = if ($detail -match 'rate limit|HTTP 429') { 'rate limit: GitHub refused the lookup' }
                elseif ($process.ExitCode -eq 4 -or $detail -match 'HTTP 401|gh auth login') { 'authentication failed: gh is not signed in' }
                elseif ($detail -match 'HTTP 403') { 'authorization failed: GitHub denied the lookup' }
                elseif ($detail -match 'HTTP 404') { 'ambiguous not-found: the repository is missing or not visible to this account' }
                else { 'network or provider error: the GitHub lookup failed' }
            }
        }

        $releases = @(if ($null -eq $failure) {
                foreach ($line in ($stdout.Result -split '\r?\n')) {
                    $fields = $line -split "`t"
                    $version = ConvertTo-ReleaseVersion -Text $fields[0]
                    if ($null -ne $version) {
                        [pscustomobject]@{ Version = $version; Draft = $fields[1] -eq 'true' }
                    }
                }
            })
        $outcome = if ($null -eq $failure) { "[COMPLETE] $([Math]::Round($watch.Elapsed.TotalSeconds, 1))s publication check | $($releases.Count) versioned release(s)" }
        else { "[FAILED] $([Math]::Round($watch.Elapsed.TotalSeconds, 1))s publication check | $failure" }
        [Console]::Error.WriteLine($outcome)
        [pscustomobject]@{ Failure = $failure; Releases = $releases }
    }
    finally {
        $process.Dispose()
    }
}

# Decides one version from every available record. Absence in one channel says nothing about another channel.
function Resolve-Publication {
    param(
        [Parameter(Mandatory)]
        $Version,

        [Parameter(Mandatory)]
        [bool] $Tagged
    )

    $records = [System.Collections.Generic.List[object]]::new()
    if ($CheckPublication) {
        if ($null -eq $script:gitHubListing) {
            $script:gitHubListing = Get-GitHubReleaseListing
        }

        $releases = @($script:gitHubListing.Releases | Where-Object { $_.Version -eq $Version })
        $status, $source = if ($null -ne $script:gitHubListing.Failure) { 'unknown', $script:gitHubListing.Failure }
        elseif (@($releases | Where-Object { -not $_.Draft }).Count -gt 0) { 'published', 'non-draft GitHub Release' }
        elseif ($releases.Count -gt 0) { 'prepared', 'draft GitHub Release' }
        else { 'unpublished', 'complete GitHub Release listing without this version' }
        $records.Add((New-EvidenceRecord -Version $Version -Channel 'github-release' -Status $status -Authority 'observed' -Source $source))
    }

    if ($Tagged -and $script:channels -contains 'git-tag') {
        $records.Add((New-EvidenceRecord -Version $Version -Channel 'git-tag' -Status 'published' -Authority 'observed' -Source 'the repository policy defines the tag as its publication boundary'))
    }

    foreach ($record in @($script:suppliedEvidence | Where-Object { $_.version -eq "$Version" })) {
        $records.Add($record)
    }

    foreach ($record in $records) {
        $script:evaluatedEvidence.Add($record)
    }

    $published = @($records | Where-Object { $_.status -eq 'published' })
    $negative = @($records | Where-Object { $_.status -in @('prepared', 'unpublished') })
    foreach ($positive in $published) {
        if (@($negative | Where-Object { $_.channel -eq $positive.channel -or $_.channel -eq '*' -or $positive.channel -eq '*' }).Count -gt 0) {
            return [pscustomobject]@{ State = 'unknown'; Reason = "contradictory publication evidence for $Version in channel $($positive.channel)" }
        }
    }

    if ($published.Count -gt 0) {
        return [pscustomobject]@{ State = 'published'; Reason = "$Version is published through $($published[0].channel)" }
    }

    $state = if (@($negative | Where-Object { $_.status -eq 'prepared' }).Count -gt 0) { 'prepared' } else { 'unpublished' }
    if (@($negative | Where-Object { $_.channel -eq '*' }).Count -gt 0) {
        return [pscustomobject]@{ State = $state; Reason = "the operator states that $Version is not distributed through any channel" }
    }

    if ($script:channels.Count -eq 0) {
        return [pscustomobject]@{ State = 'unknown'; Reason = "the complete set of distribution channels for $Version is not established" }
    }

    # A channel is settled by the operator, or by observed absence that no other observation puts in doubt.
    $unsettled = @(foreach ($channel in $script:channels) {
            $inChannel = @($records | Where-Object { $_.channel -eq $channel })
            $negativeInChannel = @($inChannel | Where-Object { $_.status -in @('prepared', 'unpublished') })
            $operator = @($negativeInChannel | Where-Object { $_.authority -eq 'operator' }).Count -gt 0
            $doubt = @($inChannel | Where-Object { $_.status -eq 'unknown' }).Count -gt 0
            if (-not $operator -and ($negativeInChannel.Count -eq 0 -or $doubt)) { $channel }
        })
    if ($unsettled.Count -gt 0) {
        return [pscustomobject]@{ State = 'unknown'; Reason = "no conclusive evidence for $Version in channel(s): $($unsettled -join ', ')" }
    }

    [pscustomobject]@{ State = $state; Reason = "$Version is not distributed through any declared channel ($($script:channels -join ', '))" }
}

function New-Boundary {
    param([string] $Ref, $Commit, [string] $MergeBase, [string] $Source, $Version, $Problem, $RequiredInput, [switch] $Fatal)

    [pscustomobject]@{ Ref = $Ref; Commit = $Commit; MergeBase = $MergeBase; Source = $Source; Version = $Version; Problem = $Problem; RequiredInput = $RequiredInput; Fatal = [bool] $Fatal }
}

# Returns why the scope after a boundary would not belong to the target release alone, or nothing.
function Get-LineageProblem {
    param($BoundaryCommit, $BoundaryVersion)

    $insideFilter = @("--merged=$headCommit")
    if ($null -ne $BoundaryCommit) {
        $insideFilter += "--no-merged=$BoundaryCommit"
    }

    $insideTags = @(Get-ReleaseTags -Filter ($insideFilter + 'refs/tags'))
    $insideNames = @($insideTags | ForEach-Object { $_.Name })
    $outsideTarget = @($targetTags | Where-Object { $_.Name -notin $insideNames })
    if ($outsideTarget.Count -gt 0) {
        return "target tag $($outsideTarget[0].Name) is not inside the release scope"
    }

    $supersededNames = @($supersededTags | ForEach-Object { $_.tag })
    $foreign = @($insideTags | Where-Object { $_.Version -ne $target -and $_.Name -notin $supersededNames } | ForEach-Object { $_.Name })
    if ($foreign.Count -gt 0) {
        return "the scope contains another release tag: $($foreign -join ', ')"
    }

    $settled = @(if ($null -ne $BoundaryCommit) { Get-ChangelogVersions -Commit $BoundaryCommit })
    $documented = @(@(Get-ChangelogVersions -Commit $headCommit) + $baseChangelogVersions |
        Where-Object { $_ -ne $target -and $_ -notin $settled -and ($null -eq $BoundaryVersion -or $_ -gt $BoundaryVersion) } |
        Sort-Object -Unique)
    if ($documented.Count -gt 0) {
        return "CHANGELOG.md documents another release inside the scope: $($documented -join ', ')"
    }

    if ($null -ne $gitHubListing) {
        $localVersions = @(Get-ReleaseTags -Filter @('refs/tags') | ForEach-Object { $_.Version })
        $untagged = @($gitHubListing.Releases |
            Where-Object { -not $_.Draft -and $_.Version -lt $target -and ($null -eq $BoundaryVersion -or $_.Version -gt $BoundaryVersion) -and $_.Version -notin $localVersions } |
            ForEach-Object { "$($_.Version)" })
        if ($untagged.Count -gt 0) {
            return "published releases have no local tag: $($untagged -join ', ')"
        }
    }
}

# The preceding effective release boundary: the newest published release before the target, or the initial baseline.
function Resolve-ReleaseBoundary {
    $chooseBase = 'Fetch missing release tags, or pass -BaseRef with the preceding release.'
    if ((Invoke-Git -Arguments @('rev-parse', '--is-shallow-repository')).Lines[0] -eq 'true') {
        return New-Boundary -Fatal -Problem 'the clone is shallow, so the complete release history is not available' -RequiredInput 'Provide a complete clone.'
    }

    $mergedTags = @(Get-ReleaseTags -Filter @("--merged=$headCommit", 'refs/tags'))
    $mergedNames = @($mergedTags | ForEach-Object { $_.Name })
    $divergent = @($targetTags | Where-Object { $_.Name -notin $mergedNames })
    if ($divergent.Count -gt 0) {
        return New-Boundary -Fatal -Problem "target tag $($divergent[0].Name) is not an ancestor of $HeadRef" -RequiredInput 'Check out the branch that contains the tagged revision.'
    }

    $boundary = $null
    foreach ($group in @($mergedTags | Where-Object { $_.Version -lt $target } | Group-Object { "$($_.Version)" } | Sort-Object { $_.Group[0].Version } -Descending)) {
        $candidate = $group.Group[0]
        if (@($group.Group | ForEach-Object { $_.Commit } | Select-Object -Unique).Count -gt 1) {
            return New-Boundary -Problem "tags for $($candidate.Version) identify different commits" -RequiredInput $chooseBase
        }

        $publication = Resolve-Publication -Version $candidate.Version -Tagged $true
        if ($publication.State -eq 'unknown') {
            return New-Boundary -Problem "the preceding release boundary is unclear: $($publication.Reason)" -RequiredInput "Provide publication evidence for $($candidate.Version), or pass -BaseRef with the preceding release."
        }

        if ($publication.State -eq 'published') {
            if ([string]::IsNullOrEmpty($target.PreReleaseLabel) -and "$($candidate.Version)".StartsWith("$target-", [StringComparison]::Ordinal)) {
                return New-Boundary -Problem "prerelease $($candidate.Version) of the target is published" -RequiredInput 'State whether the entry starts after that prerelease or after the previous stable release, and pass it as -BaseRef.'
            }

            $boundary = New-Boundary -Ref $candidate.Name -Commit $candidate.Commit -MergeBase $candidate.Commit -Source 'published-tag' -Version $candidate.Version
            break
        }

        foreach ($tag in $group.Group) {
            $supersededTags.Add([pscustomobject][ordered]@{ tag = $tag.Name; commit = $tag.Commit; reason = 'unpublished preceding tag' })
        }
    }

    if ($null -eq $boundary) {
        $roots = @((Invoke-Git -Arguments @('rev-list', '--max-parents=0', $headCommit)).Lines)
        if ($roots.Count -ne 1) {
            return New-Boundary -Problem "the history has $($roots.Count) root commits and no preceding published release" -RequiredInput 'Pass -BaseRef with the initial baseline of this release.'
        }

        # An empty seed commit is a baseline. A root commit with content is part of the first release.
        $emptyTree = (Invoke-Git -Arguments @('hash-object', '-t', 'tree', '/dev/null')).Lines[0]
        $rootTree = (Invoke-Git -Arguments @('rev-parse', "$($roots[0])^{tree}")).Lines[0]
        $boundary = if ($rootTree -eq $emptyTree) { New-Boundary -Ref $roots[0] -Commit $roots[0] -MergeBase $roots[0] -Source 'empty-root-commit' }
        else { New-Boundary -Ref 'empty-tree' -MergeBase $emptyTree -Source 'empty-tree' }
    }

    $problem = Get-LineageProblem -BoundaryCommit $boundary.Commit -BoundaryVersion $boundary.Version
    if ($null -ne $problem) {
        return New-Boundary -Problem $problem -RequiredInput $chooseBase
    }

    $boundary
}

# An explicit base may settle an unclear boundary, but never by pulling in another release.
function Get-ExplicitBaseProblem {
    if ((Invoke-Git -Arguments @('merge-base', '--is-ancestor', $baseCommit, $headCommit) -AllowFailure).ExitCode -ne 0) {
        return "explicit base $BaseRef is not an ancestor of $HeadRef"
    }

    $baseTags = @(Get-ReleaseTags -Filter @("--merged=$baseCommit", 'refs/tags') | Where-Object { $_.Version -lt $target } | Sort-Object { $_.Version } -Descending)
    $baseVersion = if ($baseTags.Count -gt 0) { $baseTags[0].Version } else { $null }
    Get-LineageProblem -BoundaryCommit $baseCommit -BoundaryVersion $baseVersion
}

$trackingRemote = 'origin'
$channels = @()
$suppliedEvidence = @()
$evaluatedEvidence = [System.Collections.Generic.List[object]]::new()
$supersededTags = [System.Collections.Generic.List[object]]::new()
$gitHubListing = $null

$insideWorkTree = Invoke-Git -Arguments @('rev-parse', '--is-inside-work-tree')
if ($insideWorkTree.Lines.Count -eq 0 -or $insideWorkTree.Lines[0] -ne 'true') {
    throw "Repository path is not inside a Git worktree: $Repository"
}

if (-not (Test-GitRef -Ref $HeadRef)) {
    throw "Head ref does not resolve to a commit: $HeadRef"
}

$explicitBase = -not [string]::IsNullOrWhiteSpace($BaseRef)
if (-not $explicitBase) {
    $BaseRef = Resolve-DefaultBaseRef
}
elseif (-not (Test-GitRef -Ref $BaseRef)) {
    throw "Base ref does not resolve to a commit: $BaseRef"
}

# The third line is the full name of HeadRef; it is absent when HeadRef is not a symbolic name.
$baseCommit, $headCommit, $headFullName = (Invoke-Git -Arguments @('rev-parse', "$BaseRef^{commit}", "$HeadRef^{commit}", '--symbolic-full-name', $HeadRef)).Lines
$baseSource = if ($explicitBase) { 'explicit-base' } else { 'default-branch' }
$scopeMode = 'ordinary'
$scopeStatus = 'resolved'
$releaseState = $null
$decisionReason = "no release version is targeted; the scope is the history that is unique to $HeadRef"
$requiredInput = $null
$completeHistoryRange = $null
$targetTags = @()
$baseChangelogVersions = @()

$target = Resolve-TargetVersion
if ($null -eq $target) {
    if ($ContinueRelease) {
        throw 'ContinueRelease needs a target version. Pass -TargetVersion or use a version-prefixed branch.'
    }
}
else {
    $targetTags = @(Get-ReleaseTags -Filter @("refs/tags/v$target", "refs/tags/$target"))
    $baseChangelogVersions = @(Get-ChangelogVersions -Commit $baseCommit)
    $releaseState = 'planned'
    $decisionReason = "$target has no release tag and no entry on $BaseRef; the scope is the history that is unique to $HeadRef"

    # Only a target that already left traces on the shared line can have release content outside the ordinary scope.
    if ($ContinueRelease -or $targetTags.Count -gt 0 -or $baseChangelogVersions -contains $target) {
        Read-PublicationEvidence
        $scopeMode = $null
        $publication = Resolve-Publication -Version $target -Tagged ($targetTags.Count -gt 0)
        $decisionReason = $publication.Reason

        if ($publication.State -eq 'published') {
            $scopeStatus = 'blocked'
            $releaseState = 'published'
            $requiredInput = "The $target section is released history. Choose the version these changes belong to and pass it as -TargetVersion."
        }
        elseif ($publication.State -eq 'unknown') {
            $scopeStatus = 'blocked'
            $releaseState = 'unknown'
            $requiredInput = "Establish whether $target was published: collect evidence for every distribution channel (-CheckPublication, -PublicationEvidence), or have the operator state that it was not distributed through any channel."
        }
        else {
            $scopeMode = 'corrective-continuation'
            $releaseState = if ($targetTags.Count -gt 0 -or $publication.State -eq 'prepared') { 'prepared' } else { 'planned' }
            foreach ($tag in $targetTags) {
                $supersededTags.Add([pscustomobject][ordered]@{ tag = $tag.Name; commit = $tag.Commit; reason = 'unpublished target tag' })
            }

            $boundary = Resolve-ReleaseBoundary
            if ($null -ne $boundary.Problem -and $explicitBase -and -not $boundary.Fatal) {
                $boundary = New-Boundary -Ref $BaseRef -Commit $baseCommit -MergeBase $baseCommit -Source 'explicit-base' -Problem (Get-ExplicitBaseProblem) -RequiredInput 'Pass -BaseRef with the preceding release.'
            }

            if ($null -ne $boundary.Problem) {
                $scopeStatus = 'blocked'
                $decisionReason = "$($publication.Reason), but $($boundary.Problem)"
                $requiredInput = $boundary.RequiredInput
            }
            else {
                $completeHistoryRange = if ($null -ne $boundary.Commit) { "$($boundary.Commit)..$headCommit" } else { $headCommit }
                $decisionReason = "$($publication.Reason); the release starts after $($boundary.Ref) ($($boundary.Source))"
                if (-not $explicitBase) {
                    $BaseRef = $boundary.Ref
                    $baseCommit = $boundary.Commit
                    $baseSource = $boundary.Source
                }
                else {
                    $explicitBoundary = (Invoke-Git -Arguments @('merge-base', $headCommit, $baseCommit)).Lines[0]
                    if ($explicitBoundary -ne $boundary.Commit) {
                        $narrower = $null -eq $boundary.Commit -or (Invoke-Git -Arguments @('merge-base', '--is-ancestor', $boundary.Commit, $explicitBoundary) -AllowFailure).ExitCode -eq 0
                        $scopeStatus = if ($narrower) { 'conflict' } else { 'blocked' }
                        $decisionReason = "$decisionReason; explicit base $BaseRef selects $(if ($narrower) { 'less than the complete release' } else { 'history that belongs to an earlier release' })"
                        $requiredInput = "Drop the explicit base to use the complete release scope$(if ($narrower) { ", or confirm that only the changes after $BaseRef are wanted. That scope never supports a complete-coverage claim" })."
                    }
                }
            }
        }
    }
}

$mergeBase = $null
$historyRange = $null
$diffRange = $null
$excludedBoundary = $null
$selectedCommits = @()
$bleedCommits = [System.Collections.Generic.List[string]]::new()

if ($scopeStatus -ne 'blocked' -and $null -eq $baseCommit) {
    # First release with content in its root commit: no commit is excluded, and the empty tree is the diff base.
    $mergeBase = $boundary.MergeBase
    $historyRange = $headCommit
    $diffRange = "$mergeBase..$headCommit"
    $selectedCommits = @((Invoke-Git -Arguments @('rev-list', '--reverse', $historyRange)).Lines)
}
elseif ($scopeStatus -ne 'blocked') {
    $mergeBase = (Invoke-Git -Arguments @('merge-base', $headCommit, $baseCommit)).Lines[0]
    $excludedBoundary = $mergeBase
    $historyRange = "$baseCommit..$headCommit"
    $diffRange = "$mergeBase..$headCommit"
    $selectedCommits = @((Invoke-Git -Arguments @('rev-list', '--reverse', $historyRange)).Lines)

    $notOnBase = [System.Collections.Generic.HashSet[string]]::new([string[]] @((Invoke-Git -Arguments @('rev-list', $headCommit, "^$BaseRef")).Lines))
    foreach ($commit in $selectedCommits) {
        if (-not $notOnBase.Contains($commit)) {
            $bleedCommits.Add($commit)
        }
    }

    if ($selectedCommits -contains $mergeBase -or $selectedCommits -contains $baseCommit) {
        $bleedCommits.Add($mergeBase)
    }
}

if ($bleedCommits.Count -gt 0) {
    throw "Release scope contains commits already reachable from ${BaseRef}: $($bleedCommits -join ', ')"
}

$scope = [pscustomobject]@{
    comparison_ref = $BaseRef
    comparison_commit = $baseCommit
    head_ref = $HeadRef
    head_commit = $headCommit
    merge_base = $mergeBase
    history_range = $historyRange
    diff_range = $diffRange
    excluded_boundary_commit = $excludedBoundary
    selected_commit_count = $selectedCommits.Count
    selected_commits = $selectedCommits
    base_history_bleed = $false
    target_version = if ($null -ne $target) { "$target" } else { $null }
    release_state = $releaseState
    scope_mode = $scopeMode
    scope_status = $scopeStatus
    base_source = $baseSource
    complete_history_range = $completeHistoryRange
    superseded_tags = $supersededTags.ToArray()
    publication_evidence = $evaluatedEvidence.ToArray()
    decision_reason = $decisionReason
    required_input = $requiredInput
}

if ($scopeStatus -eq 'blocked') {
    # No scope was established, so nothing was checked for bleed.
    $scope.base_history_bleed = $null
}

$scope | ConvertTo-Json -Depth 4

if ($scopeStatus -ne 'resolved') {
    [Console]::Error.WriteLine("[FAILED] release scope $scopeStatus | $decisionReason")
    exit 2
}
