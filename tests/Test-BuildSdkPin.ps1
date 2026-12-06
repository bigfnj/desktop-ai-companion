#requires -Version 5
<#
.SYNOPSIS
    build.ps1 resolves the .NET SDK from THIS repository's global.json whatever directory it is called from.

.DESCRIPTION
    codexA F-A9. The dotnet muxer resolves global.json from the current directory upward, not from the project path, so
    build.ps1 called from another project's folder used to run `dotnet --version`, restore and build under that folder's
    pin. This runs the REAL build.ps1 in a child of this edition, from a scratch folder whose global.json pins an SDK no
    box has (99.0.999, rollForward disable), with a dotnet shim first on PATH. The shim records every call's working
    directory and arguments, hands `--version` to the real dotnet (an inert SDK query that restores and compiles
    nothing), and refuses every other verb with exit 41, so the script stops at its first restore and nothing is built.
    Every recorded call must have run from the repository root, the version query must have resolved this repository's
    pin, and the script must have reached its restore. Scratch lives under TEMP and is removed at the end.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot)).TrimEnd('\')
$real = @(Get-Command -Name 'dotnet' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
if ($null -eq $real) { throw 'BUILD_SDK_PIN_NO_DOTNET: the dotnet CLI is not on PATH, so the SDK query cannot be judged.' }
$parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$fixture = Join-Path $parent ('dac-build-sdk-pin-' + [guid]::NewGuid().ToString('N'))
$caller = Join-Path $fixture 'caller'
$shim = Join-Path $fixture 'shim'
$log = Join-Path $fixture 'dotnet-calls.txt'
$checks = 0
$saved = @{}
foreach ($name in @('PATH', 'BUILD_SDK_PIN_LOG', 'BUILD_SDK_PIN_REAL')) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
try {
    [void][IO.Directory]::CreateDirectory($caller)
    [void][IO.Directory]::CreateDirectory($shim)
    $ascii = New-Object Text.UTF8Encoding($false)
    [IO.File]::WriteAllText((Join-Path $caller 'global.json'), '{"sdk":{"version":"99.0.999","rollForward":"disable"}}', $ascii)
    [IO.File]::WriteAllText((Join-Path $shim 'dotnet.cmd'), (@(
        '@echo off',
        '>>"%BUILD_SDK_PIN_LOG%" echo CWD=%CD% ARGS=%*',
        'if "%~1"=="--version" goto version',
        'exit /b 41',
        ':version',
        '"%BUILD_SDK_PIN_REAL%" --version',
        'exit /b %ERRORLEVEL%') -join "`r`n") + "`r`n", $ascii)
    [Environment]::SetEnvironmentVariable('PATH', $shim + ';' + $saved['PATH'], 'Process')
    [Environment]::SetEnvironmentVariable('BUILD_SDK_PIN_LOG', $log, 'Process')
    [Environment]::SetEnvironmentVariable('BUILD_SDK_PIN_REAL', $real.Source, 'Process')
    $edition = (Get-Process -Id $PID).Path
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    Push-Location -LiteralPath $caller
    try { $output = @(& $edition -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot 'build.ps1') 2>&1 | ForEach-Object { "$_" }) }
    finally { Pop-Location; $ErrorActionPreference = $previous }
    $text = $output -join "`n"
    $calls = @(if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log })
    if ($calls.Count -lt 1 -or $calls[0] -cnotmatch ' ARGS=--version\s*$') {
        throw ('BUILD_SDK_PIN_SHIM: the shim did not see build.ps1''s version query first (' + $calls.Count + ' call(s)): ' +
               ($calls -join ' | ') + ' -- ' + (($output | Select-Object -Last 3) -join ' '))
    }
    $checks++
    $elsewhere = @($calls | Where-Object { $_ -notmatch '^CWD=(.*?) ARGS=' -or
        -not [string]::Equals($Matches[1].TrimEnd('\'), $repoRoot, [StringComparison]::OrdinalIgnoreCase) })
    if ($elsewhere.Count -ne 0) {
        throw ('BUILD_SDK_PIN_CALLER_CWD: build.ps1 ran dotnet outside the repository root, so the caller''s global.json ' +
               'chose the SDK: ' + ($elsewhere -join ' | '))
    }
    $checks++
    if ($calls.Count -lt 2 -or $text -cmatch 'Unable to determine the \.NET SDK version' -or $text -cnotmatch 'restore failed \(exit 41\)') {
        throw ('BUILD_SDK_PIN_RESOLVED: the version query did not resolve the repository''s pin, or the script stopped before its restore: ' +
               (($output | Select-Object -Last 4) -join ' '))
    }
    $checks++
}
finally {
    # A variable that was unset is removed again rather than set to an empty string (the null-guard invariant).
    foreach ($name in @($saved.Keys)) { if ($null -eq $saved[$name]) { Remove-Item -LiteralPath ('Env:' + $name) -ErrorAction SilentlyContinue } else { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') } }
    $resolved = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($resolved) -cne $parent -or -not [IO.Path]::GetFileName($resolved).StartsWith('dac-build-sdk-pin-')) { throw 'Scratch cleanup scope mismatch.' }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
    if (Test-Path -LiteralPath $resolved) { throw 'Scratch folder remains after cleanup.' }
}
Write-Output ('BuildSdkPinChecks=' + $checks)
exit 0
