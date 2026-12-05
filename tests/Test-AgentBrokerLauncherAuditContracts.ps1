[CmdletBinding()]
param([string]$HelperPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $PSBoundParameters.ContainsKey('HelperPath')) {
    $HelperPath = Join-Path $PSScriptRoot 'AgentBrokerLauncherFixtureKeys.ps1'
}
. $HelperPath
# Retain the actual caller's first statement before installing the in-memory cleanup double.
$removeDefinition = (Get-Command Remove-RegisteredLauncherKey -CommandType Function).ScriptBlock.Ast
$recordCheck = $removeDefinition.Body.EndBlock.Statements[0]
if ($recordCheck.Extent.Text -cne 'Assert-LauncherRemovalRecord $Audit $Confirmed $Name') {
    throw 'FIXTURE_LAUNCHER_REMOVAL_RECORD: the real removal must check eligibility before touching the provider.'
}

# Supply every name that the real registration and finalization code can observe.
# A removal records its exact argument and acts only on this in-memory collection.
$names = [Collections.Generic.List[string]]::new()
$removed = [Collections.Generic.List[string]]::new()
function Get-LauncherProviderNames { $names.ToArray() }
function Remove-RegisteredLauncherKey($Audit, $Confirmed, [string]$Name) {
    $removed.Add($Name)
    return $names.Remove($Name)
}

function Test-LauncherRemovalRecord {
    $registered = @{ 'owned-baseline' = $true; 'owned-without-journal' = $true; 'owned-fresh' = $true }
    $confirmed = @{ 'owned-baseline' = $true; 'owned-fresh' = $true }
    $baseline = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    [void]$baseline.Add('owned-baseline')
    $audit = @{ Registered = $registered; Baseline = $baseline }
    $checkRecord = [scriptblock]::Create($recordCheck.Extent.Text)
    $name = 'owned-fresh'
    & $checkRecord
    foreach ($name in 'owned-baseline', 'owned-without-journal') {
        $message = ''
        try { & $checkRecord } catch { $message = $_.Exception.Message }
        if ($message -cne 'Missing exact fresh journal record.') {
            throw 'FIXTURE_LAUNCHER_REMOVAL_RECORD: expected exact fresh-record refusal for each ineligible fixture label.'
        }
    }
    Write-Output 'PASS FIXTURE_LAUNCHER_REMOVAL_RECORD'
}

function Test-UnrelatedObservation([string]$Parent) {
    $root = Join-Path $Parent ('run-' + [guid]::NewGuid().ToString('N'))
    $preexisting = 'AgentBroker.v1.' + [guid]::NewGuid().ToString('N') + '.0111111111111111'
    $foreign = 'AgentBroker.v1.' + [guid]::NewGuid().ToString('N') + '.0222222222222222'
    $names.Add($preexisting)
    $audit = New-LauncherFixtureKeyAudit $root @($root)
    $names.Add($foreign)
    $names.Add($foreign.ToUpperInvariant())
    $report = Complete-LauncherFixtureKeyAudit $audit -PassThru
    if ($report.NewUnrelated -ne 1 -or $report.Unregistered.Count -or $removed.Count -or
        -not $names.Contains($foreign) -or -not $names.Contains($preexisting) -or
        ($report | ConvertTo-Json -Compress).Contains($foreign) -or [IO.File]::Exists($audit.Journal)) {
        throw 'FIXTURE_LAUNCHER_UNRELATED_COUNT: expected one distinct new unrelated observation, kept private and retained.'
    }
    foreach ($aliasFirst in @($true, $false)) {
        $names.Clear()
        $root = Join-Path $Parent ('run-' + [guid]::NewGuid().ToString('N'))
        $audit = New-LauncherFixtureKeyAudit $root @($root)
        $id = [guid]::NewGuid()
        Register-LauncherFixtureKey $audit $root $id
        $registered = 'AgentBroker.v1.' + $id.ToString('N') + '.' + $audit.Folders[$root]
        $owned = 'AgentBroker.v1.' + [guid]::NewGuid().ToString('N') + '.' + $audit.Folders[$root]
        $names.Add($registered)
        $names.Add($registered.ToUpperInvariant())
        if ($aliasFirst) { $names.Add($owned.ToUpperInvariant()) }
        $names.Add($owned)
        if (-not $aliasFirst) { $names.Add($owned.ToUpperInvariant()) }
        $names.Add($foreign)
        $names.Add($foreign.ToUpperInvariant())
        $failure = ''
        try { $null = Complete-LauncherFixtureKeyAudit $audit } catch { $failure = $_.Exception.Message }
        $marker = 'FIXTURE_LAUNCHER_KEYS: '
        if (-not $failure.StartsWith($marker)) {
            throw 'FIXTURE_LAUNCHER_UNRELATED_COUNT: owned residue must fail the audit in either enumeration order.'
        }
        $report = $failure.Substring($marker.Length) | ConvertFrom-Json
        if ($report.NewUnrelated -ne 1 -or $report.Unregistered.Count -ne 1 -or $report.Unregistered[0] -cne $owned -or
            $removed.Count -ne 1 -or $removed[0] -cne $registered -or -not $names.Contains($owned) -or
            -not $names.Contains($foreign) -or $failure.Contains($foreign) -or $failure.Contains($foreign.ToUpperInvariant()) -or
            -not [IO.File]::Exists($audit.Journal)) {
            throw 'FIXTURE_LAUNCHER_UNRELATED_COUNT: case aliases must preserve the exact ownership report and unrelated count.'
        }
        $removed.Clear()
    }
    $names.Clear()
    Write-Output 'PASS FIXTURE_LAUNCHER_UNRELATED_COUNT'
}

function Test-CompleteRecovery([string]$Parent) {
    $root = Join-Path $Parent ('run-' + [guid]::NewGuid().ToString('N'))
    $audit = New-LauncherFixtureKeyAudit $root @($root)
    $hash = $audit.Folders[$root]
    $id = [guid]::NewGuid()
    $name = 'AgentBroker.v1.' + $id.ToString('N') + '.' + $hash
    $intent = [ordered]@{ directory=$root; brokerId=$id.ToString('D'); name=$name } | ConvertTo-Json -Compress
    $names.Add($name)
    $private = $audit.Journal + '.process'
    $watch = [pscustomobject]@{ File=(Join-Path $private ($hash + '.intent.json')); Text=$intent }
    $watch | Add-Member -MemberType ScriptMethod -Name Restart -Value {
        [IO.File]::WriteAllText($this.File, $this.Text)
        throw 'Synthetic exit before Process.Start.'
    }
    $failure = ''
    $warnings = @()
    try { $null = Invoke-LauncherKeySample $audit '' @('synthetic') $watch 3>&1 | ForEach-Object {
        if ($_ -is [Management.Automation.WarningRecord]) { $warnings += $_.Message }
    } } catch { $failure = $_.Exception.Message }
    if (-not $failure.StartsWith('FIXTURE_LAUNCHER_RECOVERED:') -or $warnings.Count -or
        $removed.Count -ne 1 -or $removed[0] -cne $name -or $names.Contains($name) -or
        [IO.File]::Exists($audit.Journal) -or [IO.Directory]::Exists($private)) {
        throw 'FIXTURE_LAUNCHER_RECOVERY_COMPLETE: the benchmark must fail distinctly after complete recovery and cleanup.'
    }
    Write-Output 'PASS FIXTURE_LAUNCHER_RECOVERY_COMPLETE'
}

function Test-NonAsciiRefusal([string]$Parent) {
    $queries = [Collections.Generic.List[int]]::new()
    function Get-LauncherProviderNames { $queries.Add(1) }
    $leaf = 'run-' + [guid]::NewGuid().ToString('N')
    $ascii = Join-Path $Parent $leaf
    foreach ($character in @([char]0x03C2, [char]0x10D0)) {
        $unicodeRoot = Join-Path (Join-Path $Parent ([string]$character)) $leaf
        foreach ($case in @(@($unicodeRoot, $unicodeRoot), @($ascii, (Join-Path $ascii ([string]$character))))) {
            $failure = ''
            try { $null = New-LauncherFixtureKeyAudit $case[0] @($case[1]) } catch { $failure = $_.Exception.Message }
            if (-not $failure.StartsWith('Use an ASCII fixture path:') -or $queries.Count -or
                [IO.File]::Exists($case[0] + '.fixture-keys.jsonl')) {
                throw 'FIXTURE_LAUNCHER_NONASCII_REFUSED: expected a path refusal before provider access or journaling.'
            }
        }
    }
    $audit = New-LauncherFixtureKeyAudit $ascii @($ascii)
    $null = Complete-LauncherFixtureKeyAudit $audit
    if ((Get-LauncherDirectoryHash 'C:\fixture\case-a') -cne 'E02F54FD1B2EE51C' -or
        $audit.Folders[$ascii] -cne (Get-LauncherDirectoryHash $ascii) -or $queries.Count -ne 2 -or
        [IO.File]::Exists($audit.Journal)) {
        throw 'FIXTURE_LAUNCHER_NONASCII_REFUSED: existing ASCII registration and finalization must succeed.'
    }
    Write-Output 'PASS FIXTURE_LAUNCHER_NONASCII_REFUSED'
}

function Test-LegacyTreeStop {
    $code = 0
    $seen = [Collections.Generic.List[string]]::new()
    function taskkill.exe { $seen.Add(($args -join ' ')); $global:LASTEXITCODE = $code }
    $process = [pscustomobject]@{ Id=425; HasExited=$true }
    Stop-LegacyLauncherProcessTree $process 'synthetic.journal'
    $code = 17
    $failure = ''
    try { Stop-LegacyLauncherProcessTree $process 'synthetic.journal' } catch { $failure = $_.Exception.Message }
    if ($seen.Count -ne 2 -or $seen[0] -cne '/PID 425 /T /F' -or $seen[1] -cne $seen[0] -or
        -not $failure.Contains('taskkill exit 17') -or -not $failure.Contains('synthetic.journal')) {
        throw 'FIXTURE_LAUNCHER_LEGACY_STOP_REFUSED: an unsuccessful legacy tree kill must retain its journal.'
    }
    Write-Output 'PASS FIXTURE_LAUNCHER_LEGACY_STOP_REFUSED'
}

$owner = Join-Path ([IO.Path]::GetTempPath()) ('launcher-contracts-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $owner -ErrorAction Stop
try {
    Test-LauncherRemovalRecord
    Test-UnrelatedObservation $owner
    Test-CompleteRecovery $owner
    Test-LegacyTreeStop
    Test-NonAsciiRefusal $owner
} finally {
    # Remove only this test's newly allocated tree, with the real launcher's reparse refusal.
    Remove-LauncherProcessDirectory $owner $owner
}
$global:LASTEXITCODE = 0
