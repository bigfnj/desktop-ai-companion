#requires -Version 5.1
<#
.SYNOPSIS
    Run tools\ci\Get-ChangeScope.ps1 against a throwaway git repository, one range per rule, and assert the scope each
    range gets.

.DESCRIPTION
    build.yml skips the x64 job only when Get-ChangeScope.ps1 answers records-only, so a classifier that says
    records-only too often skips the build for a code change. Every case below is a real git range in a scratch
    repository under artifacts\ (gitignored), including a real shallow clone, a blob:none partial clone that
    cannot fetch a missing blob, and a code edit reverted inside the range. The classifier runs as a child of the
    same PowerShell edition that runs this file, so `powershell.exe -File` checks Windows PowerShell 5.1 and
    `pwsh -File` checks PowerShell 7. Each case reads the scope from the -GitHubOutput file, the protocol build.yml
    reads, and requires it to agree with the CHANGE_SCOPE line and the exit code to be 0.

    Prints one 'CASE <id> expected=<scope> observed=<scope> PASS|FAIL' line per case, the classifier's SHA-256 (so a
    mutation run can prove which classifier it ran), and 'ChangeScopeChecks=<n> failed=<m>'. Throws after the last case
    when any failed, and removes the scratch repository either way.

    -Classifier runs another copy of the classifier (a mutation harness points it at a mutant); the default is the one
    in this repository.

.EXAMPLE
    pwsh -NoProfile -File tests/Test-ChangeScope.ps1
    powershell.exe -NoProfile -File tests/Test-ChangeScope.ps1
#>
[CmdletBinding()]
param([string]$Classifier = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([string]::IsNullOrEmpty($Classifier)) { $Classifier = Join-Path $PSScriptRoot '..\tools\ci\Get-ChangeScope.ps1' }
$Classifier = [IO.Path]::GetFullPath($Classifier)
if (-not [IO.File]::Exists($Classifier)) { throw ('Test-ChangeScope.ps1: no classifier at ' + $Classifier) }
. (Join-Path $PSScriptRoot 'OwnedTestTree.ps1')

$shell = (Get-Process -Id $PID).Path
$edition = [string]$PSVersionTable.PSEdition + ' ' + [string]$PSVersionTable.PSVersion
$sha256 = [Security.Cryptography.SHA256]::Create()
$classifierHash = ([BitConverter]::ToString($sha256.ComputeHash([IO.File]::ReadAllBytes($Classifier)))).Replace('-', '').ToLowerInvariant()
Write-Output ('CLASSIFIER=' + $Classifier + ' SHA256=' + $classifierHash + ' EDITION=' + $edition)

$parent = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'
$scratch = Join-Path $parent ('change-scope-' + [guid]::NewGuid().ToString('N'))
[void](Assert-OwnedTestPath $scratch)
[void][IO.Directory]::CreateDirectory($scratch)
$hooks = Join-Path $scratch 'no-hooks'
[void][IO.Directory]::CreateDirectory($hooks)
$utf8 = New-Object Text.UTF8Encoding($false)
$results = New-Object 'Collections.Generic.List[string]'
$failedCases = New-Object 'Collections.Generic.List[string]'
$failed = $false

function Invoke-FixtureGit([string]$Root, [string[]]$Arguments) {
    # The fixture's own git: a fixed identity, no signing, hooks or background maintenance, so the owner's global git
    # configuration cannot change what is committed or keep a file open during cleanup.
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = @(& git -C $Root -c user.name=change-scope-test -c user.email=change-scope-test@example.invalid `
            -c commit.gpgsign=false -c core.autocrlf=false -c gc.auto=0 -c maintenance.auto=false `
            -c ('core.hooksPath=' + $hooks) -c init.defaultBranch=master @Arguments 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $saved }
    if ($code -ne 0) { throw ('fixture git ' + ($Arguments -join ' ') + ' exited ' + $code + ': ' + ($out -join ' | ')) }
    return $out
}

function Set-FixtureFile([string]$Relative, [string]$Text) {
    $full = Join-Path $script:repo $Relative
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($full))
    [IO.File]::WriteAllText($full, $Text, $script:utf8)
}

function Save-FixtureCommit([string]$Message) {
    $null = Invoke-FixtureGit $script:repo @('add', '-A')
    $null = Invoke-FixtureGit $script:repo @('commit', '-q', '-m', $Message)
    return [string](@(Invoke-FixtureGit $script:repo @('rev-parse', 'HEAD'))[0]).Trim()
}

function Test-Case([string]$Id, [string]$Root, [string]$EventName, [string]$Before, [string]$After, [string]$Expected) {
    $outFile = Join-Path $script:scratch ('github-output-' + $Id + '.txt')
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = @(& $script:shell -NoProfile -ExecutionPolicy Bypass -File $script:Classifier -EventName $EventName `
            -Before $Before -After $After -RepoRoot $Root -GitHubOutput $outFile 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $saved }
    $scopeLines = @($lines | Where-Object { $_ -cmatch '\ACHANGE_SCOPE=' })
    $lineScope = ''
    $reason = ''
    if ($scopeLines.Count -eq 1 -and $scopeLines[0] -cmatch '\ACHANGE_SCOPE=(?<scope>\S+) reason=(?<reason>.*)\z') {
        $lineScope = $Matches['scope']
        $reason = $Matches['reason']
    }
    $written = if ([IO.File]::Exists($outFile)) { [IO.File]::ReadAllText($outFile) } else { '' }
    $observed = if ($written -cmatch '\Ascope=(?<scope>[a-z-]+)\n\z') { $Matches['scope'] } else { '(none)' }
    $problems = @()
    if ($code -ne 0) { $problems += ('exit ' + $code) }
    if ($scopeLines.Count -ne 1) { $problems += ([string]$scopeLines.Count + ' CHANGE_SCOPE lines') }
    elseif ($lineScope -cne $observed) { $problems += ('CHANGE_SCOPE says ' + $lineScope + ', GITHUB_OUTPUT says ' + $observed) }
    if ($observed -cne $Expected) { $problems += ('expected ' + $Expected) }
    $verdict = if ($problems.Count -eq 0) { 'PASS' } else { 'FAIL' }
    $line = 'CASE ' + $Id + ' expected=' + $Expected + ' observed=' + $observed + ' ' + $verdict + ' reason=' + $reason
    if ($problems.Count -gt 0) {
        $line += ' problems=' + ($problems -join '; ')
        $script:failedCases.Add($Id)
        foreach ($output in $lines) { Write-Output ('  child: ' + $output) }
    }
    $script:results.Add($line)
    Write-Output $line
}

try {
    $repo = Join-Path $scratch 'repo'
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-FixtureGit $repo @('init', '-q')
    foreach ($seed in @('BACKLOG.md', 'docs/BACKLOG-CLOSED.md', 'docs/BLOCKED.md', 'docs/backlog-20261129-ledger.md',
                        'docs/backlog-20261201-ledger.md', 'docs/agentbroker.md', 'src/app.cs', 'src/old.cs', 'src/notes.cs',
                        '.github/workflows/build.yml')) {
        Set-FixtureFile $seed ("seed for " + $seed + "`nsecond line`nthird line`n")
    }
    $c0 = Save-FixtureCommit 'base'
    foreach ($record in @('BACKLOG.md', 'docs/BACKLOG-CLOSED.md', 'docs/BLOCKED.md', 'docs/backlog-20261201-ledger.md')) {
        Set-FixtureFile $record ("seed for " + $record + "`nsecond line`nthird line`nrecords edit`n")
    }
    Set-FixtureFile 'docs/backlog-20261203-ledger.md' "a new ledger`n"
    $c1 = Save-FixtureCommit 'records only'
    Set-FixtureFile 'BACKLOG.md' "records plus code`n"
    Set-FixtureFile 'src/app.cs' "code edit`n"
    $c2 = Save-FixtureCommit 'records plus code'
    Set-FixtureFile 'BACKLOG.md' "records plus a deleted code file`n"
    $null = Invoke-FixtureGit $repo @('rm', '-q', 'src/old.cs')
    $c3 = Save-FixtureCommit 'records plus a deleted code file'
    $null = Invoke-FixtureGit $repo @('mv', 'docs/backlog-20261129-ledger.md', 'src/ledger.cs')
    $c4 = Save-FixtureCommit 'rename a records path to a code path'
    $null = Invoke-FixtureGit $repo @('mv', 'src/notes.cs', 'docs/backlog-20261202-ledger.md')
    $c5 = Save-FixtureCommit 'rename a code path to a records path'
    Set-FixtureFile 'BACKLOG.md' "records plus a workflow`n"
    Set-FixtureFile '.github/workflows/build.yml' "workflow edit`n"
    $c6 = Save-FixtureCommit 'records plus a workflow file'
    Set-FixtureFile 'BACKLOG.md' "records plus a docs file off the allowlist`n"
    Set-FixtureFile 'docs/agentbroker.md' "docs edit`n"
    $c7 = Save-FixtureCommit 'records plus docs/agentbroker.md'
    # Matches docs/backlog-*-ledger.md only if the wildcard may cross a slash; the allowlist is one path segment.
    Set-FixtureFile 'BACKLOG.md' "records plus a nested ledger name`n"
    Set-FixtureFile 'docs/backlog-2026/12-ledger.md' "two path segments`n"
    $c8 = Save-FixtureCommit 'records plus a ledger name one folder down'
    Set-FixtureFile 'docs/BLOCKED.md' "records only again`n"
    $c9 = Save-FixtureCommit 'records only after code'
    # A force push: the old tip is a records-only commit on a line that the new tip does not descend from.
    $null = Invoke-FixtureGit $repo @('checkout', '-q', '-b', 'side', $c0)
    Set-FixtureFile 'BACKLOG.md' "side line`n"
    $s1 = Save-FixtureCommit 'side line records edit'
    # A merge of an unrelated history whose only file is a ledger: every path is a record, but the range holds a root
    # commit with no parent to diff against, so a git command fails and the answer must be full.
    $null = Invoke-FixtureGit $repo @('checkout', '-q', '--orphan', 'unrelated')
    $null = Invoke-FixtureGit $repo @('rm', '-r', '-q', '--cached', '.')
    $null = Invoke-FixtureGit $repo @('clean', '-f', '-d', '-q')
    Set-FixtureFile 'docs/backlog-20261204-ledger.md' "an unrelated history`n"
    $null = Save-FixtureCommit 'unrelated root'
    $null = Invoke-FixtureGit $repo @('checkout', '-q', '-b', 'merged', $c9)
    $null = Invoke-FixtureGit $repo @('merge', '-q', '--no-ff', '--allow-unrelated-histories', '-m', 'merge an unrelated history', 'unrelated')
    $m1 = [string](@(Invoke-FixtureGit $repo @('rev-parse', 'HEAD'))[0]).Trim()
    # A reverted intermediate edit: v1 changes a code file, v2 puts it back byte for byte and edits BACKLOG.md. The
    # endpoints differ in BACKLOG.md alone, so only the per-commit half of the changed set sees the code path.
    $null = Invoke-FixtureGit $repo @('checkout', '-q', '-b', 'reverted', $c9)
    $appBefore = [IO.File]::ReadAllText((Join-Path $repo 'src\app.cs'))
    Set-FixtureFile 'src/app.cs' "an intermediate code edit`n"
    $null = Save-FixtureCommit 'intermediate code edit'
    Set-FixtureFile 'src/app.cs' $appBefore
    Set-FixtureFile 'BACKLOG.md' "records after a reverted code edit`n"
    $v2 = Save-FixtureCommit 'revert the code edit, edit the backlog'
    $endpointOnly = @(Invoke-FixtureGit $repo @('diff', '--name-only', $c9, $v2))
    if (($endpointOnly -join '|') -cne 'BACKLOG.md') { throw ('fixture: the reverted range''s endpoints differ in ' + ($endpointOnly -join ', ')) }
    $null = Invoke-FixtureGit $repo @('checkout', '-q', 'master')
    # A shallow clone of master's tip: c8, the base of the records-only range c8..c9, is not in it.
    $shallow = Join-Path $scratch 'shallow'
    $null = Invoke-FixtureGit $scratch @('clone', '-q', '--depth', '1', '--branch', 'master', ('file:///' + $repo.Replace('\', '/')), $shallow)
    # A blob:none partial clone of master, as build.yml's scope job checks out, with its remote pointed at a path that does
    # not exist so git cannot fetch a missing blob on demand. If the classifier needed one, git would fail and the
    # records-only case below would answer full.
    $null = Invoke-FixtureGit $repo @('config', 'uploadpack.allowFilter', 'true')
    $partial = Join-Path $scratch 'partial'
    $null = Invoke-FixtureGit $scratch @('clone', '-q', '--filter=blob:none', '--branch', 'master', ('file:///' + $repo.Replace('\', '/')), $partial)
    $null = Invoke-FixtureGit $partial @('remote', 'set-url', 'origin', ('file:///' + (Join-Path $scratch 'no-such-remote').Replace('\', '/')))
    $oldBacklogBlob = [string](@(Invoke-FixtureGit $repo @('rev-parse', ($c0 + ':BACKLOG.md')))[0]).Trim()
    $blobPresent = $true
    try { $null = Invoke-FixtureGit $partial @('cat-file', '-e', $oldBacklogBlob) } catch { $blobPresent = $false }
    if ($blobPresent) { throw 'fixture: the partial clone holds a blob from c0, so it does not test a blob-less history' }
    $zeros = '0000000000000000000000000000000000000000'

    Test-Case 'records-only' $repo 'push' $c0 $c1 'records-only'
    Test-Case 'records-only-pull-request' $repo 'pull_request' $c0 $c1 'records-only'
    Test-Case 'records-only-after-code' $repo 'push' $c8 $c9 'records-only'
    Test-Case 'records-plus-code' $repo 'push' $c1 $c2 'full'
    Test-Case 'records-plus-deleted-code' $repo 'push' $c2 $c3 'full'
    Test-Case 'rename-records-to-code' $repo 'push' $c3 $c4 'full'
    Test-Case 'rename-code-to-records' $repo 'push' $c4 $c5 'full'
    Test-Case 'records-plus-workflow' $repo 'push' $c5 $c6 'full'
    Test-Case 'records-plus-docs-off-allowlist' $repo 'push' $c6 $c7 'full'
    Test-Case 'records-plus-nested-ledger-name' $repo 'push' $c7 $c8 'full'
    Test-Case 'multi-commit-range-with-code' $repo 'push' $c0 $c9 'full'
    Test-Case 'reverted-intermediate-code-edit' $repo 'push' $c9 $v2 'full'
    Test-Case 'partial-clone-records-only' $partial 'push' $c0 $c1 'records-only'
    Test-Case 'partial-clone-records-plus-code' $partial 'push' $c1 $c2 'full'
    Test-Case 'before-all-zeros' $repo 'push' $zeros $c1 'full'
    Test-Case 'before-not-ancestor' $repo 'push' $s1 $c1 'full'
    Test-Case 'range-with-unrelated-root' $repo 'push' $c9 $m1 'full'
    Test-Case 'empty-range' $repo 'push' $c1 $c1 'full'
    Test-Case 'workflow-dispatch' $repo 'workflow_dispatch' $c0 $c1 'full'
    Test-Case 'before-not-a-sha' $repo 'push' 'HEAD~1' $c1 'full'
    Test-Case 'shallow-clone-without-base' $shallow 'push' $c8 $c9 'full'
    # WITNESS for the shallow case: the same range in the full repository is records-only, so the shallow case is full
    # because its base is missing, not because of what the range changes.
    Test-Case 'shallow-witness-full-clone' $repo 'push' $c8 $c9 'records-only'
}
catch { $failed = $true; throw }
finally { Complete-OwnedTestTree $scratch $parent $failed }
if (Test-Path -LiteralPath $scratch) { throw 'Test-ChangeScope.ps1: the scratch repository was not removed' }

Write-Output ('ChangeScopeChecks=' + $results.Count + ' failed=' + $failedCases.Count + ' edition=' + $edition + ' classifier_sha256=' + $classifierHash)
if ($failedCases.Count -gt 0) { throw ('Test-ChangeScope.ps1: ' + $failedCases.Count + ' case(s) failed: ' + ($failedCases -join ', ')) }
