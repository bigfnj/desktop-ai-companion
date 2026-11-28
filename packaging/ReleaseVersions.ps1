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
      - the whole list is read (gh api --paginate); a list that is only partly read is refused as RELEASE_LIST_INCOMPLETE;
      - a list gh DID read in full that holds no published v<version> release is refused, NO_PUBLISHED_APP_RELEASE, in CI
        and locally: that is the server's answer, and a local tag must not stand in for it;
      - in CI (GITHUB_ACTIONS=true) a gh that cannot answer is a FAILURE, PUBLISHED_RELEASES_UNREADABLE: CI must
        read releases, and its step gives gh a token (GH_TOKEN in build.yml);
      - on a local run, a gh that is missing or cannot answer is DEGRADED: said on a warning line and in the
        result's Source, and the newest local v* tag stands in, which is what both scripts read before this.

    The two list readers are parameters so tests\Test-ModulePublishFreshnessRules.ps1 can hand in synthetic ones;
    the defaults run gh and git. Windows PowerShell 5.1 and PowerShell 7.
#>

# ONE repository for the release the catalog advertises: the Releases list is read from it, the freshness check judges
# against it, and catalog.json's app.releases link (Get-ReleasePageUrl, packaging\New-ContentCatalog.ps1) opens it.
# GITHUB_REPOSITORY is NOT read: in a fork's CI it named the fork, so the selector reported the fork's release while the
# generated link opened this repository's page, and the generator and its check could agree on the wrong version
# (Codex's review of lane E, 14ca9b52). A fork that wants its own releases changes this one line, and every use follows.
$script:ReleaseRepository = 'bigfnj/desktop-ai-companion'

# The releases page catalog.json's app.releases names, built from the same repository the selector reads.
function Get-ReleasePageUrl { return ('https://github.com/' + $script:ReleaseRepository + '/releases') }

# The WHOLE Releases list (Codex's round-2 review, c85e1e74): `gh release list --limit 100` stopped at 100 releases, and 100
# non-app releases are no proof that no older app release exists. gh api --paginate follows every page to the end; the jq
# filter keeps published releases only (no drafts, no pre-releases) and prints one tag per line, so no JSON is parsed here
# (Windows PowerShell 5.1's ConvertFrom-Json once read the whole list as one joined value). Complete is true only when gh
# exited 0 having followed every page; a reader that cannot say so is taken as incomplete by Get-NewestPublishedRelease.
function Read-PublishedReleaseTags([string]$Repository) {
    $gh = @(Get-Command gh -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
    if ($null -eq $gh) { return [pscustomobject]@{ Ok = $false; Complete = $false; Reason = 'gh is not on PATH'; Tags = @() } }
    $previousPreference = $ErrorActionPreference
    try {
        # Continue for the native call: under Windows PowerShell 5.1 a gh stderr line is otherwise a terminating error.
        $ErrorActionPreference = 'Continue'
        $text = (@(& $gh.Source api --paginate ('repos/' + $Repository + '/releases?per_page=100') --jq '.[] | select(.draft == false and .prerelease == false) | .tag_name' 2>$null) -join "`n")
        $exit = $LASTEXITCODE
    }
    catch { return [pscustomobject]@{ Ok = $false; Complete = $false; Reason = ('gh api could not run: ' + $_.Exception.GetType().Name); Tags = @() } }
    finally { $ErrorActionPreference = $previousPreference }
    if ($exit -ne 0) { return [pscustomobject]@{ Ok = $false; Complete = $false; Reason = "gh api releases failed (exit $exit)"; Tags = @() } }
    return [pscustomobject]@{ Ok = $true; Complete = $true; Reason = ''; Tags = @(ConvertFrom-ReleaseTagLines $text) }
}

# gh's --jq answer, one tag per line, as tag names: CR and blank lines dropped.
function ConvertFrom-ReleaseTagLines([string]$Text) {
    foreach ($line in ($Text -split "`n")) {
        $tag = $line.Trim()
        if ($tag.Length -gt 0) { $tag }
    }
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
        # CI must read releases; a local run may fall back. Decided by the caller's environment unless given.
        [Nullable[bool]]$RequireReleases = $null,
        [scriptblock]$ListReleases = $null,
        [scriptblock]$ListTags = $null
    )
    $Repository = $script:ReleaseRepository
    $require = if ($null -ne $RequireReleases) { [bool]$RequireReleases } else { $env:GITHUB_ACTIONS -eq 'true' }
    if ($null -eq $ListReleases) { $ListReleases = { param($repo) Read-PublishedReleaseTags $repo } }
    if ($null -eq $ListTags) { $ListTags = { param($root) Read-LocalVersionTags $root } }

    $releases = & $ListReleases $Repository
    $reason = [string]$releases.Reason
    # An INCOMPLETE list is said to be incomplete (Codex's round-2 review): it can neither prove that no app release exists
    # (an older one may sit past what was read) nor name the newest (a later page can hold a higher version). A reader that
    # does not say whether its list is complete is taken as incomplete.
    $complete = ($null -ne $releases.PSObject.Properties['Complete']) -and [bool]$releases.Complete
    if ($releases.Ok -and -not $complete) {
        throw ('RELEASE_LIST_INCOMPLETE: only part of the Releases list of ' + $Repository + ' was read' +
               $(if ($reason) { ' (' + $reason + ')' } else { '' }) + ', so the newest published release cannot be named. ' +
               'Re-run when the whole list can be read.')
    }
    if ($releases.Ok) {
        $newest = Select-NewestVersionTag @($releases.Tags)
        if ($null -ne $newest) {
            return [pscustomobject]@{ Version = $newest; Degraded = $false
                Source = "the newest published release of $Repository (gh api, every page)" }
        }
        # An ANSWER, not an outage (Codex's review of lane E, 14ca9b52): gh read the list and it holds no published app
        # release, so a local v* tag must not stand in for one, in CI or locally. Before this, such an answer took the
        # same warned fallback as an unreadable list, and a local run could write a catalog advertising a tag the server
        # had just said was not released.
        throw ('NO_PUBLISHED_APP_RELEASE: gh read every page of ' + $Repository + '''s releases' + ' and it names no published v<version> ' +
               'release (' + @($releases.Tags).Count + ' release(s) listed, none an app release), so no app.version can be ' +
               'advertised. Publish the release first; a local tag is not a release.')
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
