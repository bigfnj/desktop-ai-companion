<#
.SYNOPSIS
Prepare or remove a private Gallery file-link fixture for the self-test guards harness.
.DESCRIPTION
Preparation requires permission to create a file symbolic link. Keep the returned
CleanupReceipt or the printed cleanup command. The matching .owner.json file
sits beside TempRoot until cleanup completes. The receipt can be used from
another shell after the harness finishes. Removal checks the recorded identities
of the directories, file, link and ownership manifest. If another file was added,
leave it in place or move it before retrying. No directory is removed recursively.
.EXAMPLE
$fixture = & .\tests\New-GalleryFileLinkFixture.ps1
$env:TEMP = $fixture.TempRoot
$env:TMP = $fixture.TempRoot
$env:DESKTOP_AI_COMPANION_GALLERY_LINK_FIXTURE = $fixture.FixtureRoot
.EXAMPLE
# Restore the previous environment and finish inspecting any retained evidence first.
& .\tests\New-GalleryFileLinkFixture.ps1 -Remove $fixture.CleanupReceipt
#>
[CmdletBinding()]
param([ValidateNotNullOrEmpty()][string]$Remove)
$ErrorActionPreference = 'Stop'

# Windows PowerShell has no file-ID or unlink-by-handle API. Open the link itself and
# deny writes and renames until the same checked handle has been used for deletion.
if (-not ('GalleryFixtureNode' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class GalleryFixtureNode {
    [StructLayout(LayoutKind.Sequential)]
    private struct Info {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WrittenLow, WrittenHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte delete, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputSize,
        [Out] byte[] output, uint outputSize, out uint used, IntPtr overlapped);

    public static SafeFileHandle Open(string path, bool read, bool allowMissing) {
        const uint Delete = 0x10000, ReadAttributes = 0x80, GenericRead = 0x80000000;
        const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
        var handle = CreateFile(path, Delete | ReadAttributes | (read ? GenericRead : 0), 1, IntPtr.Zero,
            3, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) {
            int error = Marshal.GetLastWin32Error(); handle.Dispose();
            if (allowMissing && (error == 2 || error == 3)) return null;
            throw new Win32Exception(error, "Cannot open fixture entry: " + path);
        }
        return handle;
    }
    public static string Identity(SafeFileHandle file, uint shape) {
        Info info;
        if (!GetFileInformationByHandle(file, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & (0x10 | 0x400)) != shape || (info.IndexHigh | info.IndexLow) == 0)
            throw new IOException("Fixture entry type or file identity is unverified.");
        return String.Format("{0:X8}:{1:X8}{2:X8}:{3:X8}{4:X8}", info.Volume, info.IndexHigh, info.IndexLow,
            info.CreatedHigh, info.CreatedLow);
    }
    public static byte[] ReadSmall(SafeFileHandle handle) {
        // The stream borrows this handle. The caller keeps it open until removal is finished.
        using (var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), false))
        using (var stream = new FileStream(borrowed, FileAccess.Read))
        using (var reader = new BinaryReader(stream)) {
            if (stream.Length > 8192) throw new IOException("Unexpected fixture file size.");
            return reader.ReadBytes((int)stream.Length);
        }
    }
    public static byte[] LinkData(SafeFileHandle handle) {
        var data = new byte[16384]; uint used;
        // FSCTL_GET_REPARSE_POINT reads the link's stored target without opening the destination.
        if (!DeviceIoControl(handle, 0x900A8, IntPtr.Zero, 0, data, (uint)data.Length, out used, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (used < 8 || BitConverter.ToUInt32(data, 0) != 0xA000000C) throw new IOException("Expected a file symbolic link.");
        Array.Resize(ref data, (int)used);
        return data;
    }
    public static void Remove(SafeFileHandle handle) {
        byte yes = 1; // FileDispositionInfo. Windows refuses to unlink a nonempty directory.
        if (!SetFileInformationByHandle(handle, 4, ref yes, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
'@
}
function Get-FixtureDigest([byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}

$removing = $PSBoundParameters.ContainsKey('Remove')
if ($removing) {
    if ($Remove -cnotmatch '^([0-9A-F]{64})\|([A-Za-z]:\\.+)$') { throw 'Invalid Gallery cleanup receipt.' }
    $digest = $Matches[1]
    $runRoot = $Matches[2]
    if ([IO.Path]::GetFullPath($runRoot) -cne $runRoot -or
        [IO.Path]::GetFileName($runRoot) -cnotmatch '^gallery-link-run-[0-9a-f]{32}$') { throw 'Invalid Gallery fixture root.' }
} else {
    $runRoot = Join-Path ([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) ('gallery-link-run-' + [Guid]::NewGuid().ToString('N'))
}
$drive = [IO.Path]::GetPathRoot($runRoot)
if ($drive -notmatch '^[A-Za-z]:\\$' -or [IO.DriveInfo]::new($drive).DriveType -notin @('Fixed', 'Removable', 'Ram')) {
    throw 'The Gallery file-link fixture requires a local temporary directory.'
}
$fixtureRoot = Join-Path $runRoot 'gallery-link-fixture'
$entry = Join-Path $fixtureRoot 'gallery-leaf'
$target = Join-Path $entry 'fixture.xml'
$link = Join-Path $entry 'animations.xml'
$manifest = $runRoot + '.owner.json'
$paths = @($runRoot, $fixtureRoot, $entry, $target, $link, $manifest)
$shapes = @(16, 16, 16, 0, 1024, 0)
$handles = @{}
$ids = @()
$xml = [Text.Encoding]::UTF8.GetBytes('<animations/>')
try {
    $order = if ($removing) { 5, 0, 1, 2, 3, 4 } else { 0..5 }
    foreach ($index in $order) {
        $path = $paths[$index]
        if ($removing -and $index -gt 0 -and $index -lt 5 -and -not $handles.ContainsKey([IO.Path]::GetDirectoryName($path))) { continue }
        $createdId = $null
        if (-not $removing) {
            if ($index -lt 3) { $null = New-Item -ItemType Directory -Path $path -ErrorAction Stop }
            elseif ($path -eq $link) { $null = New-Item -ItemType SymbolicLink -Path $link -Target $target -ErrorAction Stop }
            else {
                $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try {
                    $createdId = [GalleryFixtureNode]::Identity($stream.SafeFileHandle, 0)
                    if ($path -eq $target) { $bytes = $xml }
                    else {
                        $record = [ordered]@{ Version = 1; Root = $runRoot; Ids = @($ids) + $createdId; Link = $linkDigest }
                        $bytes = [Text.Encoding]::UTF8.GetBytes(($record | ConvertTo-Json -Compress))
                        $digest = Get-FixtureDigest $bytes
                    }
                    $stream.Write($bytes, 0, $bytes.Length)
                } finally { $stream.Dispose() }
            }
        }
        $handle = [GalleryFixtureNode]::Open($path, ($path -eq $target -or $path -eq $manifest), ($removing -and $path -ne $manifest))
        if ($null -eq $handle) { continue }
        try {
            $id = [GalleryFixtureNode]::Identity($handle, $shapes[$index])
            if ($null -ne $createdId -and $createdId -cne $id) { throw "Fixture entry changed while being prepared: $path" }
            if ($path -eq $link) { $linkDigest = Get-FixtureDigest ([GalleryFixtureNode]::LinkData($handle)) }
            if ($removing) {
                if ($path -eq $manifest) {
                    $bytes = [GalleryFixtureNode]::ReadSmall($handle)
                    if ((Get-FixtureDigest $bytes) -cne $digest) { throw 'Gallery ownership manifest does not match the cleanup receipt.' }
                    $record = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
                    if ($record.Version -ne 1 -or $record.Root -cne $runRoot -or @($record.Ids).Count -ne 6) { throw 'Invalid Gallery ownership manifest.' }
                }
                if ($id -cne $record.Ids[$index] -or ($path -eq $link -and $record.Link -cne $linkDigest) -or
                    ($path -eq $target -and (Get-FixtureDigest ([GalleryFixtureNode]::ReadSmall($handle))) -cne (Get-FixtureDigest $xml))) {
                    throw "Gallery fixture identity or contents changed. Cleanup refused: $path"
                }
            } else { $ids += $id }
            $handles[$path] = $handle
        } catch { $handle.Dispose(); throw }
    }
    if ($removing) {
        # Inspect only the three held plain directories, one level each. Keep other harness evidence in place.
        foreach ($dir in @($runRoot, $fixtureRoot, $entry)) {
            if (-not $handles.ContainsKey($dir)) { continue }
            $expected = @($paths | Where-Object { [IO.Path]::GetDirectoryName($_) -eq $dir })
            foreach ($child in [IO.Directory]::GetFileSystemEntries($dir)) {
                if ($expected -cnotcontains $child) { throw "Gallery fixture contains an unrelated entry. Cleanup refused: $child" }
            }
        }
        foreach ($path in @($link, $target, $entry, $fixtureRoot, $runRoot, $manifest)) {
            if (-not $handles.ContainsKey($path)) { continue }
            [GalleryFixtureNode]::Remove($handles[$path])
            $handles[$path].Dispose()
        }
        Write-Output "Removed Gallery fixture: $runRoot"
    } else {
        $receipt = $digest + '|' + $runRoot
        Write-Host "DESKTOP_AI_COMPANION_GALLERY_LINK_FIXTURE=$fixtureRoot"
        Write-Host ("Cleanup: & '" + $PSCommandPath.Replace("'", "''") + "' -Remove '" + $receipt.Replace("'", "''") + "'")
        [pscustomobject]@{ TempRoot = $runRoot; FixtureRoot = $fixtureRoot; CleanupReceipt = $receipt }
    }
} catch {
    if (-not $removing) {
        foreach ($path in @($link, $target, $entry, $fixtureRoot, $runRoot, $manifest)) {
            if ($handles.ContainsKey($path)) {
                try { [GalleryFixtureNode]::Remove($handles[$path]) } catch { Write-Warning "Could not remove fixture entry: $path" }
                $handles[$path].Dispose()
            }
        }
    }
    throw
} finally {
    foreach ($handle in $handles.Values) { $handle.Dispose() }
}
