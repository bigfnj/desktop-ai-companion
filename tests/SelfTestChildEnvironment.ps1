#requires -Version 5.1

# Only the directory created by Enter is owned. Never descend through a reparse point. A failed
# child leaves its parent nonempty; continue with the remaining siblings and report each path.
function Remove-SelfTestDataEntry([IO.FileSystemInfo]$Entry) {
    try {
        $Entry.Refresh()
        if ($Entry -is [IO.DirectoryInfo] -and -not ($Entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            foreach ($child in $Entry.GetFileSystemInfos()) { Remove-SelfTestDataEntry $child }
        }
        try { $Entry.Delete() }
        catch [UnauthorizedAccessException] {
            $item = Get-Item -LiteralPath $Entry.FullName -Force -ErrorAction Stop
            $linkType = $item.PSObject.Properties['LinkType']
            # Both Windows PowerShell and pwsh name multiply-linked regular files HardLink.
            # Attribute changes on such a file would also change the caller's other name.
            if (-not ($item.Attributes -band [IO.FileAttributes]::ReadOnly) -or
                ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (-not $item.PSIsContainer -and ($null -eq $linkType -or $linkType.Value))) { throw }
            $item.Attributes = $item.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
            $item.Delete()
        }
    }
    catch [IO.FileNotFoundException] { }
    catch [IO.DirectoryNotFoundException] { }
    catch { Write-Warning ("Could not remove private child data at " + $Entry.FullName + ". " + $_.Exception.GetBaseException().Message) }
}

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
            Remove-SelfTestDataEntry ([IO.DirectoryInfo]::new($State.OwnedData))
        }
    }
}

# Use Windows path boundaries for comparison; the successful caller override itself is kept verbatim.
function Get-SelfTestComparisonPath([string]$Path) {
    if ([IO.Path]::DirectorySeparatorChar -eq '\') {
        $Path = $Path.Replace('/', '\')
        if ($Path -match '^\\\\[?.]\\UNC\\') { $Path = '\\' + $Path.Substring(8) }
        elseif ($Path -match '^\\\\[?.]\\[a-z]:\\') { $Path = $Path.Substring(4) }
        elseif ($Path -match '^\\\\[?.]\\') { throw "Unsupported device path: $Path" }
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::DirectorySeparatorChar -eq '\') {
        # Ordinary Win32 file names disregard trailing dots and spaces in a component.
        $full = $full -replace '[ .]+(?=\\|$)', ''
    }
    return $full.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
}

# AppPaths.Resolve chooses LocalApplicationData\DesktopAICompanion or the launched executable's data folder.
function Get-SelfTestDefaultDataRoots([string[]]$ExecutablePath) {
    foreach ($file in $ExecutablePath) {
        $exe = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($file)
        [IO.Path]::Combine([IO.Path]::GetDirectoryName($exe), 'data')
    }
    foreach ($local in @([Environment]::GetFolderPath('LocalApplicationData', 'DoNotVerify'), $env:LOCALAPPDATA)) {
        if (-not [string]::IsNullOrWhiteSpace($local)) { [IO.Path]::Combine($local, 'DesktopAICompanion') }
    }
}

function Test-SelfTestDataRoot([string]$Path, [string[]]$DefaultRoots) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    try {
        $root = [IO.Path]::GetPathRoot($Path)
        if ([string]::IsNullOrEmpty($root) -or
            ($root.Length -eq 2 -and $root[1] -eq [IO.Path]::VolumeSeparatorChar) -or
            ($root.Length -eq 1 -and $root[0] -in [IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)) { return $false }
        $candidate = Get-SelfTestComparisonPath $Path
    } catch { return $false }
    foreach ($default in $DefaultRoots) {
        $protected = Get-SelfTestComparisonPath $default
        if ($candidate.Equals($protected, [StringComparison]::OrdinalIgnoreCase) -or
            $candidate.StartsWith($protected + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "DESKTOP_AI_COMPANION_DATA_ROOT '$Path' is equal to or inside the product data directory '$default'. Choose a private data root."
        }
    }
    return $true
}

# Some runners start build or cleanup-probe children before entering their private application environment.
function Assert-SelfTestInheritedDataRoot([string[]]$ExecutablePath) {
    $defaults = @(Get-SelfTestDefaultDataRoots $ExecutablePath)
    [void](Test-SelfTestDataRoot $env:DESKTOP_AI_COMPANION_DATA_ROOT $defaults)
}

function Enter-SelfTestChildEnvironment([string]$MarkerDirectory, [Parameter(Mandatory=$true)][string]$ExecutablePath, [switch]$PreserveRealInput) {
    $state = [pscustomobject]@{
        PreviousData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
        PreviousInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT
        OwnedData = $null
    }
    try {
        $defaults = @(Get-SelfTestDefaultDataRoots $ExecutablePath)
        if (-not (Test-SelfTestDataRoot $state.PreviousData $defaults)) {
            # WPF checks reject either directory containing the other. Keep the marker path short and unchanged.
            $markerPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($MarkerDirectory)
            $parent = [IO.DirectoryInfo]::new($markerPath).Parent
            if ($null -eq $parent) { throw "The marker directory needs a parent for private child data: $MarkerDirectory" }
            # The product and host runner sweep aged dp-* directories. An active run can be quiet for an hour.
            # Kept failures and crash orphans keep this exact path for later inspection and manual removal.
            $path = Join-Path $parent.FullName ('sd-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
            if (-not (Test-SelfTestDataRoot $path $defaults)) { throw "Private child data would be inside a product default: $path" }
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
