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

# Bind only these read-only Win32 calls. Reflection.Emit works in-process in both editions;
# Windows PowerShell's Add-Type would start csc.exe before the preflight could refuse a child.
function Get-SelfTestPathNativeType {
    $name = 'DesktopAICompanion.SelfTestDirectoryHandles'
    $existing = $name -as [type]
    if ($null -ne $existing) { return $existing }
    $assemblyName = [Reflection.AssemblyName]::new($name)
    $assembly = if ($PSVersionTable.PSEdition -eq 'Desktop') {
        [AppDomain]::CurrentDomain.DefineDynamicAssembly($assemblyName, 'Run')
    } else { [Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly($assemblyName, 'Run') }
    $type = $assembly.DefineDynamicModule($name).DefineType($name, 'Public, Abstract, Sealed')
    foreach ($declaration in @(
        @{ Name = 'CreateFileW'; Result = [Microsoft.Win32.SafeHandles.SafeFileHandle]
           Args = [type[]]@([string], [uint32], [uint32], [IntPtr], [uint32], [uint32], [IntPtr]) }
        @{ Name = 'GetFinalPathNameByHandleW'; Result = [uint32]
           Args = [type[]]@([Microsoft.Win32.SafeHandles.SafeFileHandle], [Text.StringBuilder], [uint32], [uint32]) }
    )) {
        $method = $type.DefinePInvokeMethod($declaration.Name, 'kernel32.dll', 'Public, Static, PinvokeImpl',
            'Standard', $declaration.Result, $declaration.Args, 'Winapi', 'Unicode')
        $method.SetImplementationFlags([Reflection.MethodImplAttributes]::PreserveSig)
    }
    return $type.CreateType()
}

# Compare the nearest existing local ancestor by its normalized NT device name. Missing descendants need no
# filesystem entries; append their components in original order. Never treat access denial or a dangling link
# as a missing directory. UNC (including loopback) and network-mapped drives stay lexical: a share has no reliable local name.
function Get-SelfTestPhysicalPath([string]$Path) {
    $spelling = Get-SelfTestComparisonPath $Path
    if ([IO.Path]::DirectorySeparatorChar -ne '\' -or $spelling.StartsWith('\\')) { return $spelling }
    $drive = [IO.Path]::GetPathRoot($spelling + '\')
    if (([IO.DriveInfo]::new($drive)).DriveType -eq [IO.DriveType]::Network) { return $spelling }
    # Open the original local spelling. An extended-path component can have literal trailing dots or
    # spaces whose ordinary DOS spelling names a different entry.
    $current = [IO.Path]::GetFullPath($Path.Replace('/', '\'))
    # GetDirectoryName/GetFileName split a missing path ending in a separator into an empty leaf.
    $rootLength = [IO.Path]::GetPathRoot($current).Length
    while ($current.Length -gt $rootLength -and $current.EndsWith('\')) { $current = $current.Substring(0, $current.Length - 1) }
    $literal = $current.StartsWith('\\?\') -or $current.StartsWith('\\.\')
    $tail = [Collections.Generic.Stack[string]]::new()
    while ($true) {
        try { $attributes = [IO.File]::GetAttributes($current); break }
        catch {
            $errorCode = $_.Exception.GetBaseException().HResult -band 0xffff
            if ($errorCode -notin 2, 3) { throw }
            $parent = [IO.Path]::GetDirectoryName($current)
            if ([string]::IsNullOrEmpty($parent)) { throw }
            $name = [IO.Path]::GetFileName($current)
            if (-not $literal) { $name = $name.TrimEnd(' ', '.') }
            if (-not $name -or $name -in '.', '..') { throw "Cannot resolve ambiguous directory '$current'." }
            $tail.Push($name)
            $current = $parent
        }
    }
    if (-not ($attributes -band [IO.FileAttributes]::Directory)) { throw "Not a directory: '$current'." }
    $native = Get-SelfTestPathNativeType
    # OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS; follow directory links and allow all sharing modes.
    $handle = $native::CreateFileW($current, 0, 7, [IntPtr]::Zero, 3, 0x02000000, [IntPtr]::Zero)
    try {
        if ($handle.IsInvalid) { throw "Cannot open directory '$current' to establish its identity." }
        $buffer = [Text.StringBuilder]::new(512)
        # FILE_NAME_NORMALIZED | VOLUME_NAME_NT also collapses local drive-letter aliases.
        $size = $native::GetFinalPathNameByHandleW($handle, $buffer, $buffer.Capacity, 2)
        if ($size -ge $buffer.Capacity) {
            $buffer = [Text.StringBuilder]::new([int]$size + 1)
            $size = $native::GetFinalPathNameByHandleW($handle, $buffer, $buffer.Capacity, 2)
        }
        if ($size -eq 0 -or $size -ge $buffer.Capacity) { throw "Cannot resolve directory '$current' to its final name." }
        $resolved = $buffer.ToString().TrimEnd('\')
    } finally { $handle.Dispose() }
    foreach ($component in $tail) { $resolved += '\' + $component }
    return $resolved
}

function Test-SelfTestPathWithin([string]$Path, [string]$Root) {
    return $Path.Equals($Root, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($Root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
}

function Test-SelfTestDataRoot([string]$Path, [string[]]$DefaultRoots, [string]$MarkerDirectory) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    $subject = if ($MarkerDirectory) { "Marker directory '$MarkerDirectory'" } else { "DESKTOP_AI_COMPANION_DATA_ROOT '$Path'" }
    if ([IO.Path]::DirectorySeparatorChar -eq '\' -and $Path.Replace('/', '\') -match '^\\\\[?.]\\(?!UNC\\|[a-z]:\\)') {
        throw "$subject has an unsupported device path. Choose a private local directory."
    }
    try {
        $root = [IO.Path]::GetPathRoot($Path)
        if ([string]::IsNullOrEmpty($root) -or
            ($root.Length -eq 2 -and $root[1] -eq [IO.Path]::VolumeSeparatorChar) -or
            ($root.Length -eq 1 -and $root[0] -in [IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)) { return $false }
    } catch {
        if ($Path -match '^(?:[a-z]:[\\/]|[\\/]{2})') { throw "$subject could not be normalized: $($_.Exception.GetBaseException().Message)" }
        return $false
    }
    try { $candidate = Get-SelfTestComparisonPath $Path }
    catch { throw "$subject could not be normalized: $($_.Exception.GetBaseException().Message)" }
    $physical = $null
    foreach ($default in $DefaultRoots) {
        $protected = Get-SelfTestComparisonPath $default
        $overlap = Test-SelfTestPathWithin $candidate $protected
        if (-not $overlap) {
            try {
                if ($null -eq $physical) { $physical = Get-SelfTestPhysicalPath $Path }
                $overlap = Test-SelfTestPathWithin $physical (Get-SelfTestPhysicalPath $default)
            } catch { throw "$subject could not be checked against product data directory '$default'. $($_.Exception.GetBaseException().Message)" }
        }
        if ($overlap) {
            if ($MarkerDirectory) { throw "$subject would place private child data inside the product data directory '$default'. Choose another marker directory." }
            throw "$subject is equal to or inside the product data directory '$default'. Choose a private data root."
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
            # The derived path is absolute. A protected overlap throws with the caller's marker name.
            if (-not (Test-SelfTestDataRoot $path $defaults -MarkerDirectory $MarkerDirectory)) {
                throw "Marker directory '$MarkerDirectory' did not yield a valid private child data root."
            }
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
