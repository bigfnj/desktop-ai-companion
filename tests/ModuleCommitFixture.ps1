# Both module-publish test wrappers remove scratch containing newly created Git repositories.
. (Join-Path $PSScriptRoot 'OwnedTestTree.ps1')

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
            $remaining = 2000 - $clock.ElapsedMilliseconds
            if ($remaining -le 0) { return $false }
            Start-Sleep -Milliseconds ([int][Math]::Min([long]100, $remaining))
        }
    }
}

function Complete-ModuleCommitFixture([string]$Path, [string]$Parent, [bool]$HadFailure,
    [ValidateSet('dac-module-commit-', 'dac-commit-cleanup-')][string]$Prefix = 'dac-module-commit-') {
    try {
        if (-not (Remove-ModuleCommitFixture $Path $Parent $Prefix)) {
            Write-Warning -WarningAction Continue ("MODULE_COMMIT_CLEANUP_FAILED: sharing violation persisted for two seconds. Retained: " + $Path)
        }
    } catch {
        if (-not $HadFailure) { throw }
        Write-Warning -WarningAction Continue ("MODULE_COMMIT_CLEANUP_FAILED: " + $_.Exception.Message + ". Retained: " + $Path)
    }
}
