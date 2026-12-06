<#
.SYNOPSIS
Prepare one private Gallery file-link fixture for the self-test guards harness.
.DESCRIPTION
Run explicitly in a Windows PowerShell or pwsh session that can create file
symbolic links. This script returns two paths. In the shell that runs the
ordinary harness, set TEMP and TMP to TempRoot and set
DESKTOP_AI_COMPANION_GALLERY_LINK_FIXTURE to FixtureRoot. The harness creates
its own marker directory under TempRoot. Other processes need no privilege.
Restore the previous environment after the run. If retaining a failed harness
run, keep its other evidence under TempRoot until the investigation is finished.
.EXAMPLE
$fixture = & .\tests\New-GalleryFileLinkFixture.ps1
$env:TEMP = $fixture.TempRoot
$env:TMP = $fixture.TempRoot
$env:DESKTOP_AI_COMPANION_GALLERY_LINK_FIXTURE = $fixture.FixtureRoot
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'

$parent = [IO.Path]::GetTempPath()
$drive = [IO.Path]::GetPathRoot($parent)
if ($drive -notmatch '^[A-Za-z]:\\$' -or
    [IO.DriveInfo]::new($drive).DriveType -notin @('Fixed', 'Removable', 'Ram')) {
    throw 'The Gallery file-link fixture requires a local temporary directory.'
}
$runRoot = Join-Path $parent ('gallery-link-run-' + [Guid]::NewGuid().ToString('N'))
$fixtureRoot = Join-Path $runRoot 'gallery-link-fixture'
$entry = Join-Path $fixtureRoot 'gallery-leaf'
$target = Join-Path $entry 'fixture.xml'
$link = Join-Path $entry 'animations.xml'

# Each name is new. Never adopt an existing fixture or remove any caller files.
$created = [Collections.Generic.Stack[string]]::new()
try {
    foreach ($path in @($runRoot, $fixtureRoot, $entry)) {
        $null = New-Item -ItemType Directory -Path $path -ErrorAction Stop
        $created.Push($path)
    }
    $stream = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $created.Push($target)
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes('<animations/>')
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
    $null = New-Item -ItemType SymbolicLink -Path $link -Target $target -ErrorAction Stop
    $created.Push($link)
    Write-Host "DESKTOP_AI_COMPANION_GALLERY_LINK_FIXTURE=$fixtureRoot"
    [pscustomobject]@{ TempRoot = $runRoot; FixtureRoot = $fixtureRoot }
} catch {
    while ($created.Count -gt 0) {
        $owned = $created.Pop()
        if ($owned -eq $link -or $owned -eq $target) { [IO.File]::Delete($owned) }
        else { [IO.Directory]::Delete($owned, $false) }
    }
    throw
}

