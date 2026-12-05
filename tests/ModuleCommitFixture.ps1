# Both module-publish test wrappers remove scratch containing newly created Git repositories.
. (Join-Path $PSScriptRoot 'OwnedTestTree.ps1')
$script:ModuleCommitRetrySeconds = 2

function New-ModuleCommitFixture(
    [ValidateSet('dac-module-commit-', 'dac-commit-cleanup-')][string]$Prefix = 'dac-module-commit-',
    [string]$SuiteDirectoryName) {
    $parent = Assert-OwnedTestPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts')
    if ($SuiteDirectoryName) {
        if ($SuiteDirectoryName -cnotmatch '^dac-commit-cleanup-[0-9a-f]{32}\z') { throw 'Invalid module cleanup suite name.' }
        $parent = Assert-OwnedTestPath (Join-Path $parent $SuiteDirectoryName)
        if (-not [IO.Directory]::Exists($parent)) { throw 'Module cleanup suite directory does not exist.' }
    }
    $path = Assert-OwnedTestPath (Join-Path $parent ($Prefix + [guid]::NewGuid().ToString('N')))
    [void][IO.Directory]::CreateDirectory($parent)
    # New-Item without Force refuses an existing leaf. The shared artifacts directory is never a cleanup target.
    [void](New-Item -Path $path -ItemType Directory -ErrorAction Stop)
    return $path
}

function Remove-ModuleCommitFixture([string]$Path, [string]$Parent,
    [ValidateSet('dac-module-commit-', 'dac-commit-cleanup-')][string]$Prefix = 'dac-module-commit-') {
    if ([IO.Path]::GetFileName($Path) -cnotmatch ('^' + [regex]::Escape($Prefix) + '[0-9a-f]{32}\z')) {
        throw 'Synthetic cleanup scope mismatch.'
    }
    $clock = $null
    while ($true) {
        try {
            Remove-OwnedTestTree $Path $Parent
            return $true
        } catch {
            $cause = $_.Exception.GetBaseException()
            if ($cause -isnot [IO.IOException] -or $cause.HResult -ne -2147024864) { throw }
            # Retry only ERROR_SHARING_VIOLATION. Every attempt rechecks ownership and links after a partial removal.
            if ($null -eq $clock) { $clock = [Diagnostics.Stopwatch]::StartNew() }
            $remaining = (1000 * $script:ModuleCommitRetrySeconds) - $clock.ElapsedMilliseconds
            if ($remaining -le 0) { return $false }
            Start-Sleep -Milliseconds ([int][Math]::Min([long]100, $remaining))
        }
    }
}

function Complete-ModuleCommitFixture([string]$Path, [string]$Parent, [bool]$HadFailure,
    [ValidateSet('dac-module-commit-', 'dac-commit-cleanup-')][string]$Prefix = 'dac-module-commit-') {
    try {
        if (-not (Remove-ModuleCommitFixture $Path $Parent $Prefix)) {
            Write-Warning -WarningAction Continue ("MODULE_COMMIT_CLEANUP_FAILED: sharing violation persisted for $script:ModuleCommitRetrySeconds seconds. Retained: " + $Path)
        }
    } catch {
        if (-not $HadFailure) { throw }
        Write-Warning -WarningAction Continue ("MODULE_COMMIT_CLEANUP_FAILED: " + $_.Exception.Message + ". Retained: " + $Path)
    }
}
