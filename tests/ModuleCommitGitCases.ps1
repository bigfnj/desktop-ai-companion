# Called by the cleanup suite. All repositories and diverted metadata belong to its existing scratch tree.
param([Parameter(Mandatory = $true)][string]$Suite)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$checkout = Split-Path -Parent $PSScriptRoot
$Suite = Assert-OwnedTestPath $Suite
if ([IO.Path]::GetDirectoryName($Suite) -ine (Join-Path $checkout 'artifacts') -or
    [IO.Path]::GetFileName($Suite) -cnotmatch '^dac-commit-cleanup-[0-9a-f]{32}\z') { throw 'Unexpected Git test parent.' }
$nativeGit = (Get-Command git -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$outer = Join-Path $Suite 'o'
$decoy = Join-Path $Suite 'd'
$otherRoot = Join-Path $Suite 'w'
$privateChecker = Join-Path $outer 'tests\Test-ModulePublishCommit.ps1'
$oldEnvironment = @{}
$incomingCeiling = $env:GIT_CEILING_DIRECTORIES
$incomingDirectory = $env:GIT_DIR
$incomingIndex = $env:GIT_INDEX_FILE

function Read-PrivateGit([string[]]$Words) {
    $ErrorActionPreference = 'Continue'
    $lines = @(& $nativeGit @Words 2>&1)
    if ($LASTEXITCODE -ne 0) { throw ('Private Git setup failed: ' + ($lines -join ' ')) }
    $lines | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] }
}
function Get-RepositorySnapshot([string]$Repository) {
    $metadata = Join-Path $Repository '.git'
    $head = Read-PrivateGit @('--git-dir', $metadata, 'rev-parse', 'HEAD')
    $index = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $metadata 'index')))
    $config = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $metadata 'config')))
    return "$head $index $config"
}
try {
    # The test itself must be isolated even when the checker's clearing loop has been removed by a mutant.
    $locals = @(Read-PrivateGit @('rev-parse', '--local-env-vars'))
    if ($locals -cnotcontains 'GIT_DIR') { throw 'Cannot isolate private Git test setup.' }
    foreach ($name in $locals) {
        $original = [Environment]::GetEnvironmentVariable($name)
        if ($null -ne $original) {
            $oldEnvironment[$name] = $original
            Microsoft.PowerShell.Management\Remove-Item -LiteralPath ('Env:' + $name)
        }
    }
    $env:GIT_CEILING_DIRECTORIES = $Suite
    foreach ($root in @($outer, $decoy)) {
        [void](New-Item -ItemType Directory -Path $root -ErrorAction Stop)
        $null = Read-PrivateGit @('-C', $root, 'init', '-q')
        if (-not [IO.Directory]::Exists((Join-Path $root '.git'))) { throw 'Private Git setup produced no metadata.' }
        [IO.File]::WriteAllText((Join-Path $root 'marker'), 'baseline')
        $null = Read-PrivateGit @('-C', $root, 'add', '--', 'marker')
        $null = Read-PrivateGit @('-C', $root, '-c', 'user.name=bigfnj', '-c', 'user.email=bigfnj@users.noreply.github.com',
            'commit', '-qm', 'private routing baseline', '--', 'marker')
        [IO.File]::WriteAllText((Join-Path $root 'marker'), 'staged')
        $null = Read-PrivateGit @('-C', $root, 'add', '--', 'marker')
    }
    $testRoot = [IO.Directory]::CreateDirectory((Join-Path $outer 'tests')).FullName
    [void][IO.Directory]::CreateDirectory($otherRoot)
    foreach ($file in @('ModuleCommitFixture.ps1', 'OwnedTestTree.ps1', 'Test-ModulePublishCommit.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination (Join-Path $testRoot $file)
    }
    $ignore = Join-Path $outer '.gitignore'
    [IO.File]::WriteAllText($ignore, "artifacts/`n")
    $outerBefore = Get-RepositorySnapshot $outer
    $decoyBefore = Get-RepositorySnapshot $decoy
    foreach ($case in @('decoy', 'unignored', 'gitfile', 'worktree')) {
        if ($case -ceq 'unignored') { [IO.File]::WriteAllText($ignore, "!artifacts/`n!artifacts/**`n") }
        if ($case -ceq 'decoy') {
            $env:GIT_DIR = Join-Path $decoy '.git'
            $env:GIT_INDEX_FILE = Join-Path $env:GIT_DIR 'index'
        }
        $priorDirectory = $env:GIT_DIR
        $priorIndex = $env:GIT_INDEX_FILE
        $seen = @{ Init = 0; MissingExit = $null; Ceiling = ''; Fallback = ''; BeforeConfig = $false }
        $errorText = ''
        $output = @()
        try {
            $output = @(& {
                # Change only the private checker's git init. Both malformed repositories are real Git layouts.
                function git {
                    if ($args.Count -ge 3 -and $args[0] -ceq '-C' -and $args[2] -ceq 'init') {
                        $leaf = [string]$args[1]
                        if ([IO.Path]::GetDirectoryName($leaf) -ine (Join-Path $outer 'artifacts')) { throw 'Unowned Git test fixture.' }
                        $seen.Init++
                        if ($case -ceq 'unignored') { throw 'Reached init for an unignored fixture.' }
                        $seen.Ceiling = $env:GIT_CEILING_DIRECTORIES
                        $null = & $nativeGit -C $leaf rev-parse --show-toplevel 2>&1
                        $seen.MissingExit = $LASTEXITCODE
                        if ($case -ceq 'decoy') {
                            # The identical lookup without the fixture boundary discovers the disposable outer repo.
                            try {
                                $env:GIT_CEILING_DIRECTORIES = $Suite
                                $seen.Fallback = [IO.Path]::GetFullPath([string](Read-PrivateGit @('-C', $leaf, 'rev-parse', '--show-toplevel')))
                            } finally { $env:GIT_CEILING_DIRECTORIES = $seen.Ceiling }
                        }
                        if ($case -ceq 'gitfile') {
                            & $nativeGit @args ('--separate-git-dir=' + (Join-Path $Suite 'm'))
                            return
                        }
                        & $nativeGit @args
                        if ($case -ceq 'worktree' -and $LASTEXITCODE -eq 0 -and [IO.Directory]::Exists((Join-Path $leaf '.git'))) {
                            & $nativeGit -C $leaf config core.worktree $otherRoot
                        }
                        return
                    }
                    if ($case -in @('gitfile', 'worktree') -and $args.Count -ge 4 -and $args[2] -ceq 'config') {
                        $seen.BeforeConfig = $true
                        throw 'Reached fixture configuration with rejected metadata.'
                    }
                    & $nativeGit @args
                }
                & $privateChecker -RepoRoot $checkout
            })
        } catch { $errorText = $_.Exception.Message }
        $restored = $env:GIT_DIR -ceq $priorDirectory -and $env:GIT_INDEX_FILE -ceq $priorIndex -and $env:GIT_CEILING_DIRECTORIES -ceq $Suite
        $env:GIT_DIR = $null
        $env:GIT_INDEX_FILE = $null
        $env:GIT_CEILING_DIRECTORIES = $Suite
        if ($case -ceq 'unignored') { [IO.File]::WriteAllText($ignore, "artifacts/`n") }
        if (-not $restored) { throw ('MODULE_COMMIT_GIT_RESTORE_CASE: caller routing changed after ' + $case) }
        if ((Get-RepositorySnapshot $outer) -cne $outerBefore -or (Get-RepositorySnapshot $decoy) -cne $decoyBefore) {
            throw ('MODULE_COMMIT_GIT_DECOY_CASE: outer or decoy repository changed in ' + $case)
        }
        switch ($case) {
            'decoy' {
                if ($errorText -or $seen.Init -ne 1 -or @($output -cmatch '^SUMMARY: Test-ModulePublishCommit passed [1-9][0-9]* checks\.$').Count -ne 1) {
                    throw ('MODULE_COMMIT_GIT_DECOY_CASE: expected checker success with redirected Git. ' + $errorText)
                }
                if ($seen.MissingExit -ne 128 -or $seen.Fallback -ine $outer -or $seen.Ceiling -ine (Join-Path $outer 'artifacts')) {
                    throw ('MODULE_COMMIT_GIT_CEILING_CASE: missing fixture metadata must block discovery, exit=' + $seen.MissingExit)
                }
            }
            'unignored' {
                if ($seen.Init -ne 0 -or $errorText -cnotlike 'MODULE_COMMIT_GIT_IGNORE:*') {
                    throw ('MODULE_COMMIT_GIT_IGNORE_CASE: unignored fixture must be refused before init. ' + $errorText)
                }
            }
            'gitfile' {
                if ($seen.Init -ne 1 -or $seen.BeforeConfig -or $errorText -cnotlike 'MODULE_COMMIT_GIT_METADATA:*') {
                    throw ('MODULE_COMMIT_GIT_METADATA_CASE: expected refusal of a gitfile before configuration. ' + $errorText)
                }
            }
            'worktree' {
                if ($seen.Init -ne 1 -or $seen.BeforeConfig -or $errorText -cnotlike 'MODULE_COMMIT_GIT_TOPLEVEL:*') {
                    throw ('MODULE_COMMIT_GIT_TOPLEVEL_CASE: expected refusal of another worktree before configuration. ' + $errorText)
                }
            }
        }
        Write-Output ("PASS Git boundary $case, init=" + $seen.Init + ', discovery=' + $seen.MissingExit + ', caller routing restored')
    }
} finally {
    $env:GIT_DIR = $incomingDirectory
    $env:GIT_INDEX_FILE = $incomingIndex
    $env:GIT_CEILING_DIRECTORIES = $incomingCeiling
    foreach ($entry in $oldEnvironment.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
}
