#requires -Version 5.1

function Exit-SelfTestChildEnvironment($State, [switch]$KeepData) {
    if ($null -eq $State) { return }
    if ($null -eq $State.PreviousData) {
        Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue
    } else { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $State.PreviousData }
    if ($null -eq $State.PreviousInput) {
        Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ErrorAction SilentlyContinue
    } else { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = $State.PreviousInput }

    if ($null -ne $State.OwnedData) {
        if ($KeepData) { Write-Host ("  private child data kept for inspection: " + $State.OwnedData) }
        else {
            try { [IO.Directory]::Delete($State.OwnedData, $true) }
            catch { Write-Warning ("Could not remove private child data at " + $State.OwnedData + ". " + $_.Exception.Message) }
        }
    }
}

# AppPaths.ResolveCurrentProcess ignores overrides that depend on the caller's current directory.
function Test-SelfTestDataRoot([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    try { $root = [IO.Path]::GetPathRoot($Path) } catch { return $false }
    if ([string]::IsNullOrEmpty($root)) { return $false }
    if ($root.Length -eq 2 -and $root[1] -eq [IO.Path]::VolumeSeparatorChar) { return $false }
    return -not ($root.Length -eq 1 -and
        ($root[0] -eq [IO.Path]::DirectorySeparatorChar -or $root[0] -eq [IO.Path]::AltDirectorySeparatorChar))
}

function Enter-SelfTestChildEnvironment([string]$MarkerDirectory, [switch]$PreserveRealInput) {
    $state = [pscustomobject]@{
        PreviousData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
        PreviousInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT
        OwnedData = $null
    }
    try {
        if (-not (Test-SelfTestDataRoot $state.PreviousData)) {
            # WPF checks reject either directory containing the other. Keep the marker path short and unchanged.
            $markerPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($MarkerDirectory)
            $parent = [IO.DirectoryInfo]::new($markerPath).Parent
            if ($null -eq $parent) { throw "The marker directory needs a parent for private child data: $MarkerDirectory" }
            $path = Join-Path $parent.FullName ('dp-sd-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
            $state.OwnedData = (New-Item -ItemType Directory -Path $path -ErrorAction Stop).FullName
            $env:DESKTOP_AI_COMPANION_DATA_ROOT = $state.OwnedData
        }
        if (-not $PreserveRealInput) { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = '1' }
        return $state
    }
    catch {
        Exit-SelfTestChildEnvironment -State $state
        throw
    }
}
