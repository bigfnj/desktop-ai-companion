[CmdletBinding()]
param([ValidateSet('Worker','Network')][string]$Project = 'Worker', [switch]$LauncherAudit,
    [ValidateSet('Release','Debug')][string]$Configuration = 'Release', [switch]$CheckOwnedSentinel)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$assemblyName = "AgentBroker.$Project.Tests"
$assembly = Join-Path $PSScriptRoot "$assemblyName\bin\$Configuration\net10.0-windows\$assemblyName.dll"
if (-not [IO.File]::Exists($assembly)) { throw "Build the $Configuration test executable first: $assembly" }
if ($LauncherAudit -and $CheckOwnedSentinel) { throw 'The owned sentinel requires the managed supervisor.' }
$scratch = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetDirectoryName($assembly)) 'scratch'))
$token = [guid]::NewGuid().ToString('N')
. (Join-Path $PSScriptRoot 'AgentBrokerLauncherFixtureKeys.ps1')
$root = Get-LauncherFixturePath (Join-Path $scratch "run-$token")
# The supervisor needs an empty run root at prepare. The independent proof owner keeps its
# custody and child environment in a different newly allocated directory, including during prepare.
$private = Join-Path $scratch "fixture-proof-$token"
$privateTemp = Join-Path $private 'temp'
$privateData = Join-Path $private 'data'
$manifest = Join-Path $root 'key-intents.jsonl'
$provider = [Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider
$silent = [Security.Cryptography.CngKeyOpenOptions]::Silent

function Start-Fixture([string]$Mode) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = 'dotnet'
    $info.Arguments = '"' + $assembly + '" ' + $Mode
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables['AGENTBROKER_TEST_KEY_MANIFEST'] = $manifest
    $info.EnvironmentVariables['DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'] = '1'
    $info.EnvironmentVariables['MSBUILDDISABLENODEREUSE'] = '1'
    $info.EnvironmentVariables['TEMP'] = $privateTemp
    $info.EnvironmentVariables['TMP'] = $privateTemp
    $info.EnvironmentVariables['DESKTOP_AI_COMPANION_DATA_ROOT'] = $privateData
    return [Diagnostics.Process]::Start($info)
}

function Wait-Fixture([Diagnostics.Process]$Process) {
    if (-not $Process.WaitForExit(20000)) {
        $Process.Kill()
        if (-not $Process.WaitForExit(10000)) { throw 'The owned fixture process did not exit.' }
        throw 'The fixture timed out.'
    }
}

function Invoke-Fixture([string]$Mode) {
    $process = Start-Fixture $Mode
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Close()
        Wait-Fixture $process
        return [pscustomobject]@{ Code = $process.ExitCode; Out = $out.GetAwaiter().GetResult(); Err = $err.GetAwaiter().GetResult() }
    } finally { $process.Dispose() }
}

function Get-ProofName([string]$Path, [guid]$Id) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($full.ToUpperInvariant()))
        $suffix = [BitConverter]::ToString($bytes).Replace('-','').Substring(0,16)
    } finally { $hash.Dispose() }
    return 'AgentBroker.v1.' + $Id.ToString('N') + '.' + $suffix
}

function Reserve-Holder {
    $answer = Invoke-Fixture '--fixture-key-proof-reserve'
    if ($answer.Code -ne 0) { throw "Reserve failed: $($answer.Err) $($answer.Out)" }
    # The assembly may emit a build witness before the record.
    $json = @($answer.Out -split '\r?\n' | Where-Object { $_.StartsWith('{') })
    if ($json.Count -ne 1) { throw "Expected exactly one reservation: $($answer.Out)" }
    $record = $json[0] | ConvertFrom-Json
    $path = [IO.Path]::GetFullPath([string]$record.Directory)
    if ([IO.Path]::GetDirectoryName($path) -ne $root -or
        [IO.Path]::GetFileName($path) -cnotmatch '^fixture-key-holder-[a-f0-9]{32}$' -or
        [IO.Directory]::Exists($path)) { throw 'The reserved directory must be a fresh, direct child of this run.' }
    $expected = Get-ProofName $path ([guid]$record.BrokerId)
    if ($expected -cne $record.Name -or [Security.Cryptography.CngKey]::Exists($expected,$provider,$silent)) {
        throw 'The reservation must identify one absent key under this run.'
    }
    return $record
}

function Remove-ProofTree([string]$Path) {
    # Walk only plain entries under the one newly allocated invocation, including on failed proofs.
    $full = [IO.Path]::GetFullPath($Path)
    if ($full -ne $root -and -not $full.StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase) -and
        $full -ne $private -and -not $full.StartsWith($private + '\',[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Proof cleanup escaped its run.'
    }
    $attr = [IO.File]::GetAttributes($full)
    if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Linked fixture path: $full" }
    if (($attr -band [IO.FileAttributes]::Directory) -ne 0) {
        foreach ($entry in [IO.Directory]::GetFileSystemEntries($full)) { Remove-ProofTree $entry }
        [IO.Directory]::Delete($full)
    } else { [IO.File]::Delete($full) }
}

[void][IO.Directory]::CreateDirectory($scratch)
if (([IO.File]::GetAttributes($scratch) -band [IO.FileAttributes]::ReparsePoint) -or [IO.Directory]::Exists($root)) {
    throw 'The fixture proof needs a fresh run directory under plain scratch.'
}
[void](New-Item -ItemType Directory -Path $root -ErrorAction Stop)
$holder = $null
$decoyKey = $null
$ownedNames = @()
$launcher = $null
$privateOwned = $false
try {
    [void](New-Item -ItemType Directory -Path $private -ErrorAction Stop)
    $privateOwned = $true
    [void][IO.Directory]::CreateDirectory($privateTemp)
    [void][IO.Directory]::CreateDirectory($privateData)
    $custody = Join-Path $private 'proof-owner.txt'
    $parameters = New-Object Security.Cryptography.CngKeyCreationParameters
    $parameters.Provider = $provider
    if ($CheckOwnedSentinel) {
        $baselineLeaf = 'fixture-key-holder-' + [guid]::NewGuid().ToString('N')
        $baselineId = [guid]::NewGuid()
        $baselineName = Get-ProofName (Join-Path $root $baselineLeaf) $baselineId
        if ([Security.Cryptography.CngKey]::Exists($baselineName,$provider,$silent)) { throw 'The owned sentinel must be fresh.' }
        [IO.File]::WriteAllLines($custody, [string[]]@($baselineName))
        $baselineKey = [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::Rsa,$baselineName,$parameters)
        $ownedNames += $baselineName
        $baselineKey.Dispose()
    }
    $setup = Invoke-Fixture '--fixture-key-supervisor prepare'
    if ($setup.Code -ne 0) { throw "Prepare failed: $($setup.Err) $($setup.Out)" }
    $target = Reserve-Holder
    $missing = Reserve-Holder
    if ($LauncherAudit) {
        $launcher = New-LauncherFixtureKeyAudit $root @($target.Directory,$missing.Directory)
        Register-LauncherFixtureKey $launcher $missing.Directory ([guid]$missing.BrokerId)
    }
    $decoy = 'AgentBroker.v1.' + [guid]::NewGuid().ToString('N') + '.' + $target.Name.Split('.')[3]
    if ($decoy -ceq $target.Name -or [Security.Cryptography.CngKey]::Exists($decoy,$provider,$silent)) {
        throw 'The independent decoy must start absent.'
    }
    # The proof owner, outside the finalizer under test, records its own exact cleanup authority.
    [IO.File]::AppendAllLines($custody, [string[]]@($target.Name, $decoy))
    $decoyKey = [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::Rsa,$decoy,$parameters)
    $ownedNames += $decoy
    $ownedNames += $target.Name
    $holder = Start-Fixture '--fixture-key-proof-hold'
    $errText = $holder.StandardError.ReadToEndAsync()
    $holder.StandardInput.WriteLine(($target | ConvertTo-Json -Compress))
    $holder.StandardInput.Flush()
    $ready = $false
    $observedHash = ''
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.ElapsedMilliseconds -lt 20000) {
        $line = $holder.StandardOutput.ReadLineAsync()
        if (-not $line.Wait([Math]::Max(1,20000 - [int]$timer.ElapsedMilliseconds))) { break }
        if ($null -eq $line.Result) { break }
        if ($line.Result.StartsWith('FIXTURE_KEY_HOLDER_SHA256=')) {
            $observedHash = $line.Result.Substring('FIXTURE_KEY_HOLDER_SHA256='.Length)
            Write-Output $line.Result
        }
        if ($line.Result -eq 'FIXTURE_KEY_HOLDER_READY') { $ready = $true; break }
    }
    if (-not $ready) {
        if ($holder.HasExited) { throw "Holder exited before readiness: $($errText.GetAwaiter().GetResult())" }
        throw 'Holder did not report readiness before the deadline.'
    }
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $fileHash = [BitConverter]::ToString($hash.ComputeHash([IO.File]::ReadAllBytes($assembly))).Replace('-','') }
    finally { $hash.Dispose() }
    if ($observedHash -cne $fileHash) {
        throw 'The live holder did not identify the current test assembly.'
    }
    if (-not [Security.Cryptography.CngKey]::Exists($target.Name,$provider,$silent)) { throw 'Holder never created its target.' }
    if ($LauncherAudit) { Register-LauncherFixtureKey $launcher $target.Directory ([guid]$target.BrokerId) }
    $holder.Kill()
    if (-not $holder.WaitForExit(10000)) { throw 'The killed holder did not exit.' }
    $prefix = 'FIXTURE_KEY_RESULT='
    if ($LauncherAudit) {
        try { Complete-LauncherFixtureKeyAudit $launcher; throw 'Launcher failed to report its unregistered decoy.' }
        catch {
            $marker = 'FIXTURE_LAUNCHER_KEYS: '
            if (-not $_.Exception.Message.StartsWith($marker)) { throw }
            $result = [pscustomobject]@{Code=1; Out=($prefix + $_.Exception.Message.Substring($marker.Length)); Err=''}
        }
    } else { $result = Invoke-Fixture '--fixture-key-supervisor finish' }
    $rows = @($result.Out -split '\r?\n' | Where-Object { $_.StartsWith($prefix) })
    if ($rows.Count -ne 1) { throw "Finalizer returned no unique result: $($result.Err) $($result.Out)" }
    $report = $rows[0].Substring($prefix.Length) | ConvertFrom-Json
    $targetExists = [Security.Cryptography.CngKey]::Exists($target.Name,$provider,$silent)
    $decoyExists = [Security.Cryptography.CngKey]::Exists($decoy,$provider,$silent)
    Write-Output $rows[0]
    Write-Output "FIXTURE_KEY_POST_KILL target=$($target.Name) exists=$targetExists decoy=$decoy exists=$decoyExists missing=$($missing.Name)"
    if ($targetExists) { throw "FIXTURE_KEY_KILLED_CHILD_CLEAN: $($target.Name)" }
    if ($CheckOwnedSentinel -and -not [Security.Cryptography.CngKey]::Exists($baselineName,$provider,$silent)) {
        throw "FIXTURE_KEY_OWNED_SENTINEL_SURVIVES_HEALTHY_CLEANUP: $baselineName"
    }
    if (-not $decoyExists) { throw "FIXTURE_KEY_DECOY_SURVIVES: $decoy" }
    $failedCount = if ($LauncherAudit) { @($report.Failed).Count } else { @($report.Failed.PSObject.Properties | ForEach-Object { $_.Name }).Count }
    if ($result.Code -ne 1 -or @($report.Deleted).Count -ne 1 -or $report.Deleted[0] -cne $target.Name -or
        @($report.NotFound).Count -ne 1 -or $report.NotFound[0] -cne $missing.Name -or
        @($report.Unregistered).Count -ne 1 -or $report.Unregistered[0] -cne $decoy -or
        $failedCount -ne 0) {
        throw 'FIXTURE_KEY_REPORT: unexpected exact-name dispositions or supervisor exit status.'
    }
    Write-Output 'PASS FIXTURE_KEY_KILLED_CHILD_CLEAN'
    if ($CheckOwnedSentinel) {
        Write-Output 'PASS FIXTURE_KEY_OWNED_SENTINEL_SURVIVES_HEALTHY_CLEANUP'
    }
} finally {
    if ($null -ne $holder) {
        if (-not $holder.HasExited) { $holder.Kill(); Wait-Fixture $holder }
        $holder.Dispose()
    }
    if ($null -ne $decoyKey) { $decoyKey.Dispose() }
    # Cleanup authority comes from this test's private custody and successful fixture setup.
    # Always try every owned name, retaining custody if any cleanup fails.
    $cleanupFailures = @()
    foreach ($name in $ownedNames) {
        try {
            if ([Security.Cryptography.CngKey]::Exists($name,$provider,$silent)) {
                $key = [Security.Cryptography.CngKey]::Open($name,$provider,$silent)
                try { $key.Delete() } finally { $key.Dispose() }
            }
            if ([Security.Cryptography.CngKey]::Exists($name,$provider,$silent)) { throw 'Owned fixture remains.' }
        } catch { $cleanupFailures += "$name $($_.Exception.Message)" }
    }
    if ($cleanupFailures.Count) { throw ('FIXTURE_KEY_CUSTODY_CLEAN: ' + ($cleanupFailures -join ', ')) }
    Write-Output "FIXTURE_KEY_CUSTODY_CLEAN remaining=0 count=$($ownedNames.Count)"
    if ($null -ne $launcher -and [IO.File]::Exists($launcher.Journal)) { [IO.File]::Delete($launcher.Journal) }
    if ([IO.Directory]::Exists($root)) { Remove-ProofTree $root }
    if ($privateOwned) { Remove-ProofTree $private }
}
