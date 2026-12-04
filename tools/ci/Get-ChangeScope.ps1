#requires -Version 5.1
<#
.SYNOPSIS
    Decide whether a build.yml run changes backlog records only (scope records-only) or needs the full x64 build
    (scope full).

.DESCRIPTION
    Marathon-1201 DECISIONS 174 (cut testing time): every push ran the full x64 job, 37 to 53 minutes, including pushes
    that changed only backlog record files. build.yml's first job runs this script. The x64 job is skipped only when it
    answers records-only; a light job then runs the checks a records change can break.

    RECORDS-ONLY means every path changed in the range is on this allowlist, compared case-sensitively:
        BACKLOG.md
        docs/BACKLOG-CLOSED.md
        docs/BLOCKED.md
        docs/backlog-<one path segment>-ledger.md
    The changed set is the union of the endpoint diff Before..After and each commit's own diff in that range (a merge
    against its first parent), with rename detection off, so a delete is a changed path and both sides of a rename are
    counted. Paths come from git with core.quotePath=true, so a path with unusual bytes arrives quoted and can never equal
    an allowlisted name.

    FAIL CLOSED. Whatever this script cannot decide is the full build: an event other than push or pull_request
    (workflow_dispatch always), a value that is not a 40- or 64-digit lowercase hex sha, an all-zero sha (a new or deleted
    branch), Before equal to After (an empty range), Before not an ancestor of After (a force push), more than
    -MaxCommits commits, an empty changed set, any git command that exits non-zero (a commit missing from a shallow clone
    is one), and any exception. The exit code is 0 for either answer: the answer is the CHANGE_SCOPE line and the
    GITHUB_OUTPUT entry, never the exit code. A failure to write -GitHubOutput is not caught, so the step fails, the
    output stays empty, and build.yml reads an empty scope as full.

    Output: one line 'CHANGE_SCOPE=<records-only|full> reason=<text>', then one 'CHANGED_PATH=<path>' line per changed
    path (the first 200). With -GitHubOutput, 'scope=<records-only|full>' is appended to that file.

    Runs under Windows PowerShell 5.1 and PowerShell 7. tests\Test-ChangeScope.ps1 runs it against a throwaway git
    repository, one case per rule above.

.EXAMPLE
    .\tools\ci\Get-ChangeScope.ps1 -EventName push -Before <sha> -After <sha>
#>
[CmdletBinding()]
param(
    [string]$EventName = '',
    [string]$Before = '',
    [string]$After = '',
    [string]$RepoRoot = '',
    [string]$GitHubOutput = '',
    [int]$MaxCommits = 1000
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Here, not in the param block: Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults.
if ([string]::IsNullOrEmpty($RepoRoot)) { $RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }

$RecordPaths = @('BACKLOG.md', 'docs/BACKLOG-CLOSED.md', 'docs/BLOCKED.md')
$LedgerPattern = '\Adocs/backlog-[^/]*-ledger\.md\z'

function Test-RecordPath([string]$Path) {
    if ($RecordPaths -ccontains $Path) { return $true }
    return ($Path -cmatch $LedgerPattern)
}

function New-Decision([string]$Scope, [string]$Reason, [string[]]$Paths) {
    return [pscustomobject]@{ Scope = $Scope; Reason = $Reason; Paths = @($Paths) }
}

function Invoke-Git([string[]]$Arguments, [int[]]$Accepted = @(0)) {
    # stdout lines and the exit code; stderr is discarded. Under Continue, so a git warning on stderr is not a terminating
    # error under Windows PowerShell 5.1 (the S-016 trap). An exit code outside -Accepted throws, and the caller's catch
    # turns every such throw into the full build.
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = @(& git -C $RepoRoot -c core.quotePath=true @Arguments 2>$null | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $saved }
    if ($Accepted -notcontains $code) { throw ('git ' + ($Arguments -join ' ') + ' exited ' + $code) }
    return [pscustomobject]@{ Code = $code; Lines = $lines }
}

function Get-Decision {
    if ($EventName -cne 'push' -and $EventName -cne 'pull_request') {
        return New-Decision 'full' ("event '" + $EventName + "' always runs the full build") @()
    }
    foreach ($pair in @(@('Before', $Before), @('After', $After))) {
        if ($pair[1] -cnotmatch '\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z') {
            return New-Decision 'full' ($pair[0] + " '" + $pair[1] + "' is not a commit sha") @()
        }
        if ($pair[1] -cmatch '\A0+\z') {
            return New-Decision 'full' ($pair[0] + ' is all zeros (a new or deleted branch has no range to compare)') @()
        }
    }
    if ($Before -ceq $After) { return New-Decision 'full' 'the range is empty (Before equals After)' @() }
    # Both ends must be commits in this clone; a shallow checkout without the base exits non-zero here and throws.
    foreach ($sha in @($Before, $After)) { $null = Invoke-Git @('cat-file', '-e', ($sha + '^{commit}')) }
    $ancestry = Invoke-Git @('merge-base', '--is-ancestor', $Before, $After) @(0, 1)
    if ($ancestry.Code -ne 0) {
        return New-Decision 'full' 'Before is not an ancestor of After (a force push, or a base this range does not descend from)' @()
    }
    $commits = @((Invoke-Git @('rev-list', ($Before + '..' + $After))).Lines | Where-Object { $_ })
    if ($commits.Count -eq 0) { return New-Decision 'full' 'the range holds no commits' @() }
    if ($commits.Count -gt $MaxCommits) {
        return New-Decision 'full' ('the range holds ' + $commits.Count + ' commits, more than ' + $MaxCommits) @()
    }
    $ranges = New-Object 'Collections.Generic.List[string[]]'
    $ranges.Add(@($Before, $After))
    foreach ($commit in $commits) { $ranges.Add(@(($commit + '^1'), $commit)) }
    $paths = New-Object 'Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal)
    foreach ($range in $ranges) {
        $diff = Invoke-Git @('diff', '--name-only', '--no-renames', '--no-ext-diff', $range[0], $range[1])
        foreach ($line in $diff.Lines) { if ($line.Length -gt 0) { [void]$paths.Add($line) } }
    }
    $changed = @($paths)
    if ($changed.Count -eq 0) { return New-Decision 'full' 'the range changes no path' @() }
    $outside = @($changed | Where-Object { -not (Test-RecordPath $_) })
    if ($outside.Count -gt 0) {
        return New-Decision 'full' ([string]$outside.Count + ' of ' + $changed.Count + ' changed path(s) are not backlog records, first ' + $outside[0]) $changed
    }
    return New-Decision 'records-only' ('all ' + $changed.Count + ' changed path(s) across ' + $commits.Count + ' commit(s) are backlog records') $changed
}

try { $decision = Get-Decision }
catch { $decision = New-Decision 'full' ('the classifier could not decide: ' + $_.Exception.Message) @() }

Write-Output ('CHANGE_SCOPE=' + $decision.Scope + ' reason=' + $decision.Reason)
for ($index = 0; $index -lt $decision.Paths.Count -and $index -lt 200; $index++) { Write-Output ('CHANGED_PATH=' + $decision.Paths[$index]) }
if (-not [string]::IsNullOrEmpty($GitHubOutput)) {
    [IO.File]::AppendAllText($GitHubOutput, ('scope=' + $decision.Scope + "`n"), (New-Object Text.UTF8Encoding($false)))
}
exit 0
