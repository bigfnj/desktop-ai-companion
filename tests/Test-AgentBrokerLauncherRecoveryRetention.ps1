[CmdletBinding()]
param([string]$HelperPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $PSBoundParameters.ContainsKey('HelperPath')) {
    $HelperPath = Join-Path $PSScriptRoot 'AgentBrokerLauncherFixtureKeys.ps1'
}
. $HelperPath

# Use the real intent reader and journal writer. Inject a write error for one case
# and replace the finalizer, whose production implementation touches the key provider.
$realWriteRecord = ${function:Write-LauncherKeyRecord}
function Write-LauncherKeyRecord($Audit, $Record) {
    if ($Audit.FailWrite) { throw 'Synthetic launcher journal write failure.' }
    & $realWriteRecord $Audit $Record
}
function Complete-LauncherFixtureKeyAudit($Audit, [switch]$PassThru) {
    if ($Audit.Registered.Count -ne 1 -or $Audit.IntentNames.Count -ne 1) { throw 'Expected one registered candidate.' }
    $record = [IO.File]::ReadAllText($Audit.Journal) | ConvertFrom-Json -ErrorAction Stop
    if ($record.name -cne $Audit.ExpectedName -or $record.source -cne 'candidate-intent') { throw 'Wrong journal record.' }
    $Audit.Finalized = $true
    if ($PassThru) { return @{ Deleted = @() } }
}

function Test-RetentionCase([string]$Directory, [bool]$FailWrite) {
    $caseName = if ($FailWrite) { 'registration-failure' } else { 'completed' }
    $fixture = Join-Path $Directory $caseName
    $journal = $fixture + '.fixture-keys.jsonl'
    $private = $journal + '.process'
    $folderHash = Get-LauncherDirectoryHash $fixture
    $intentPath = Join-Path $private ($folderHash + '.intent.json')
    $id = [guid]::NewGuid()
    $name = 'AgentBroker.v1.' + $id.ToString('N') + '.' + $folderHash
    $intent = [ordered]@{ directory=$fixture; brokerId=$id.ToString('D'); name=$name } | ConvertTo-Json -Compress
    $folders = @{}
    $folders[$fixture] = $folderHash
    $audit = [pscustomobject]@{
        Journal=$journal; Folders=$folders; Baseline=[Collections.Generic.HashSet[string]]::new()
        Registered=@{}; SeenFolders=@{}; CandidateIntents=$null; IntentNames=@{}
        ExpectedName=$name; FailWrite=$FailWrite; Finalized=$false
    }
    # The timing hook runs after the private directory exists and before Process.Start.
    $watch = [pscustomobject]@{ IntentPath=$intentPath; Intent=$intent }
    $watch | Add-Member -MemberType ScriptMethod -Name Restart -Value {
        [IO.File]::WriteAllText($this.IntentPath, $this.Intent)
        throw 'Synthetic stop before child launch.'
    }

    try {
        $errorText = ''
        try { $null = Invoke-LauncherKeySample $audit '' @('sample') $watch }
        catch { $errorText = $_.Exception.Message }
        if ($FailWrite) {
            if (-not $errorText.Contains('Synthetic launcher journal write failure.') -or $audit.Finalized) {
                throw "Registration failure did not reach the expected path: $errorText"
            }
            if (-not [IO.File]::Exists($intentPath) -or [IO.File]::ReadAllText($intentPath) -cne $intent) {
                throw 'FIXTURE_LAUNCHER_RETAINS_UNREGISTERED_INTENT: registration failed and the original candidate intent was lost.'
            }
        } else {
            if (-not $errorText.Contains('Synthetic stop before child launch.') -or -not $audit.Finalized) {
                throw "The successful registration did not reach finalization: $errorText"
            }
            if ([IO.Directory]::Exists($private)) { throw 'FIXTURE_LAUNCHER_REMOVES_COMPLETED_DIRECTORY: finalized directory remains.' }
        }
    } finally {
        if ([IO.File]::Exists($intentPath)) { [IO.File]::Delete($intentPath) }
        if ([IO.Directory]::Exists($private)) { [IO.Directory]::Delete($private) }
        if ([IO.File]::Exists($journal)) { [IO.File]::Delete($journal) }
    }
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('agentbroker-launcher-retention-' + [guid]::NewGuid().ToString('N'))
$data = Join-Path $root 'data'
$temp = Join-Path $root 'temp'
$values = @{
    TEMP=$temp; TMP=$temp; DESKTOP_AI_COMPANION_DATA_ROOT=$data
    DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT='1'; MSBUILDDISABLENODEREUSE='1'
}
$previous = @{}
$null = New-Item -ItemType Directory -Path $root -ErrorAction Stop
try {
    $null = [IO.Directory]::CreateDirectory($data)
    $null = [IO.Directory]::CreateDirectory($temp)
    foreach ($key in $values.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $values[$key], 'Process')
    }
    Test-RetentionCase $data $false
    Test-RetentionCase $data $true
    Write-Output 'PASS FIXTURE_LAUNCHER_REMOVES_COMPLETED_DIRECTORY'
    Write-Output 'PASS FIXTURE_LAUNCHER_RETAINS_UNREGISTERED_INTENT'
} finally {
    foreach ($key in $previous.Keys) {
        if ($null -eq $previous[$key]) { Remove-Item -LiteralPath ('Env:' + $key) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
    }
    if ([IO.Directory]::Exists($data)) { [IO.Directory]::Delete($data) }
    if ([IO.Directory]::Exists($temp)) { [IO.Directory]::Delete($temp) }
    [IO.Directory]::Delete($root)
}
