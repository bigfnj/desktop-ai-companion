#requires -Version 5.1
# Probe this token and temporary volume independently of Test-SelfTestChildEnvironment's alias discovery.
$ErrorActionPreference = 'Stop'
if (-not ('OfflineAliasProbe.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
namespace OfflineAliasProbe {
    public static class Native {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetShortPathNameW(string path, StringBuilder result, uint capacity);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint QueryDosDeviceW(string name, StringBuilder result, uint capacity);
        public static string ShortPath(string path) {
            var buffer = new StringBuilder(32768);
            uint count = GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
            if (count == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (count >= buffer.Capacity) throw new InvalidOperationException("Short path exceeds the Windows path limit.");
            return buffer.ToString();
        }
        public static string DriveTarget(string name) {
            var buffer = new StringBuilder(32768);
            if (QueryDosDeviceW(name, buffer, (uint)buffer.Capacity) == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return buffer.ToString();
        }
    }
}
'@
}
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $temp ('child-env-observer-' + [guid]::NewGuid().ToString('N'))
$physical = Join-Path $fixture 'Long protected-data directory'
$link = Join-Path $fixture 'symbolic'
$available = [Collections.Generic.List[string]]::new()
[void][IO.Directory]::CreateDirectory($physical)
try {
    $short = [OfflineAliasProbe.Native]::ShortPath($physical)
    if ($short -ine $physical -and [IO.Directory]::Exists($short)) { $available.Add('8.3 directory alias') }

    try {
        [void](New-Item -ItemType SymbolicLink -Path $link -Target $physical -ErrorAction Stop)
        $available.Add('directory symbolic link')
    } catch {
        if ($_.FullyQualifiedErrorId -notmatch 'Privilege|Elevation|Unauthorized|Permission' -and
            ($_.Exception.GetBaseException().HResult -band 0xffff) -notin 5, 50, 1314) { throw }
    }

    # A SUBST target is a DOS path. Native devices and network redirectors are not local substitutions.
    # Compare only names: do not open unrelated drives or create a shared drive-letter mapping.
    foreach ($drive in [Environment]::GetLogicalDrives()) {
        $name = $drive.Substring(0, 2)
        $target = [OfflineAliasProbe.Native]::DriveTarget($name)
        if ($target -notmatch '^\\\?\?\\([A-Za-z]:\\.*)$') { continue }
        $backing = $Matches[1].TrimEnd('\') + '\'
        if ($physical.StartsWith($drive, [StringComparison]::OrdinalIgnoreCase) -or
            $physical.StartsWith($backing, [StringComparison]::OrdinalIgnoreCase)) {
            $available.Add('substituted drive')
            break
        }
    }
} finally {
    if ([IO.Directory]::Exists($link)) { [IO.Directory]::Delete($link) }
    [IO.Directory]::Delete($physical)
    [IO.Directory]::Delete($fixture)
}
$names = if ($available.Count) { $available -join ',' } else { 'none' }
Write-Output ("ChildEnvironmentAvailableAliases=" + $names)
