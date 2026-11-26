#requires -Version 5
<#
.SYNOPSIS
    The newest PUBLISHED app release, for catalog.json's app.version and the freshness check that judges it.

.DESCRIPTION
    N-bd-w2-packaging-ci-1-01, decision 189 option (a) (owner-delegated 2026-11-25). Since a red release test step
    stops the publish (b513b35), a pushed v* tag can stand with no release behind it, and only GitHub's Releases list
    knows what a user can download. catalog.json's app.version is what every installed app reads to decide that an
    update exists, so packaging\Test-ModulePublishFreshness.ps1 (check 2) and packaging\New-ContentCatalog.ps1 both
    take the newest release from Get-NewestPublishedRelease:

      - gh release list, published releases only (drafts and pre-releases excluded), whenever gh can answer;
      - in CI (GITHUB_ACTIONS=true) a gh that cannot answer is a FAILURE, PUBLISHED_RELEASES_UNREADABLE: CI must
        read releases, and its step gives gh a token (GH_TOKEN in build.yml);
      - on a local run, a gh that is missing or cannot answer is DEGRADED: said on a warning line and in the
        result's Source, and the newest local v* tag stands in, which is what both scripts read before this.

    The two list readers are parameters so tests\Test-ModulePublishFreshnessRules.ps1 can hand in synthetic ones;
    the defaults run gh and git. Windows PowerShell 5.1 and PowerShell 7.
#>

# The repository the Releases list is read from: GITHUB_REPOSITORY in CI, else the repository catalog.json's
# app.releases link names (packaging\New-ContentCatalog.ps1).
$script:ReleaseRepository = 'bigfnj/desktop-ai-companion'

function Read-PublishedReleaseTags([string]$Repository) {
    $gh = @(Get-Command gh -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
    if ($null -eq $gh) { return [pscustomobject]@{ Ok = $false; Reason = 'gh is not on PATH'; Tags = @() } }
    $previousPreference = $ErrorActionPreference
    try {
        # Continue for the native call: under Windows PowerShell 5.1 a gh stderr line is otherwise a terminating error.
        $ErrorActionPreference = 'Continue'
        $text = (@(& $gh.Source release list --repo $Repository --exclude-drafts --exclude-pre-releases --limit 100 --json tagName 2>$null) -join "`n")
        $exit = $LASTEXITCODE
    }
    catch { return [pscustomobject]@{ Ok = $false; Reason = ('gh release list could not run: ' + $_.Exception.GetType().Name); Tags = @() } }
    finally { $ErrorActionPreference = $previousPreference }
    if ($exit -ne 0) { return [pscustomobject]@{ Ok = $false; Reason = "gh release list failed (exit $exit)"; Tags = @() } }
    try { $tags = @(ConvertFrom-ReleaseListJson $text) }
    catch { return [pscustomobject]@{ Ok = $false; Reason = 'gh release list answered with text that is not JSON'; Tags = @() } }
    return [pscustomobject]@{ Ok = $true; Reason = ''; Tags = $tags }
}

# gh's --json tagName answer, [{"tagName":"v1.12.0"},...], as tag names. Assigned before it is enumerated: Windows
# PowerShell 5.1's ConvertFrom-Json writes a JSON array as ONE pipeline object, so piping its result straight on read
# every row's tagName as one joined string, and the real list read as "no published v* release" there (measured
# 2026-11-25; PowerShell 7 enumerates).
function ConvertFrom-ReleaseListJson([string]$Text) {
    $parsed = ConvertFrom-Json -InputObject $Text
    foreach ($row in @($parsed)) { [string]$row.tagName }
}

function Read-LocalVersionTags([string]$RepoRoot) {
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $tags = @(& git -C $RepoRoot tag --list 'v*' 2>$null)
        $exit = $LASTEXITCODE
    }
    catch { return [pscustomobject]@{ Ok = $false; Tags = @() } }
    finally { $ErrorActionPreference = $previousPreference }
    return [pscustomobject]@{ Ok = ($exit -eq 0); Tags = @($tags | ForEach-Object { [string]$_ }) }
}

# The newest version among v* tag names; $null when none parses.
function Select-NewestVersionTag([string[]]$Tags) {
    $newest = $null
    foreach ($tag in @($Tags)) {
        if ([string]::IsNullOrEmpty($tag) -or -not $tag.StartsWith('v', [StringComparison]::Ordinal)) { continue }
        $parsed = $null
        if ([version]::TryParse($tag.Substring(1), [ref]$parsed)) {
            if ($null -eq $newest -or $parsed -gt $newest) { $newest = $parsed }
        }
    }
    return $newest
}

function Get-NewestPublishedRelease {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [string]$Repository = '',
        # CI must read releases; a local run may fall back. Decided by the caller's environment unless given.
        [Nullable[bool]]$RequireReleases = $null,
        [scriptblock]$ListReleases = $null,
        [scriptblock]$ListTags = $null
    )
    if ([string]::IsNullOrWhiteSpace($Repository)) {
        $Repository = if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_REPOSITORY)) { $env:GITHUB_REPOSITORY } else { $script:ReleaseRepository }
    }
    $require = if ($null -ne $RequireReleases) { [bool]$RequireReleases } else { $env:GITHUB_ACTIONS -eq 'true' }
    if ($null -eq $ListReleases) { $ListReleases = { param($repo) Read-PublishedReleaseTags $repo } }
    if ($null -eq $ListTags) { $ListTags = { param($root) Read-LocalVersionTags $root } }

    $releases = & $ListReleases $Repository
    $reason = [string]$releases.Reason
    if ($releases.Ok) {
        $newest = Select-NewestVersionTag @($releases.Tags)
        if ($null -ne $newest) {
            return [pscustomobject]@{ Version = $newest; Degraded = $false
                Source = "the newest published release of $Repository (gh release list)" }
        }
        $reason = 'gh release list named no published v* release'
    }
    if ($require) {
        throw ('PUBLISHED_RELEASES_UNREADABLE: CI must read the published releases of ' + $Repository + ', and ' + $reason +
               '. Give the step a token (GH_TOKEN) so gh can read them; a local v* tag can stand with no release behind it.')
    }
    Write-Warning ('DEGRADED  the published releases could not be read (' + $reason + '), so the newest local v* tag stands ' +
                   'in for the newest release. A tag whose release failed would be taken as published.')
    $tags = & $ListTags $RepoRoot
    if (-not $tags.Ok -or @($tags.Tags).Count -eq 0) {
        throw ('Coverage narrowed silently: neither the published releases (' + $reason + ') nor any v* tag could be read, ' +
               'so the newest release is unknown. Fetch tags (CI uses fetch-depth: 0) or install gh, and re-run.')
    }
    $newestTag = Select-NewestVersionTag @($tags.Tags)
    if ($null -eq $newestTag) { throw 'No v* tag parsed as a version number, so the newest release could not be determined.' }
    return [pscustomobject]@{ Version = $newestTag; Degraded = $true
        Source = ('the newest local v* tag, DEGRADED: ' + $reason) }
}
