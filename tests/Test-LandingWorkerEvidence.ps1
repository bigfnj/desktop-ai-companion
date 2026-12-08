#requires -Version 5.1
<#
.SYNOPSIS
Grades a full supervised Worker report from a lead-authorized isolated host.
.DESCRIPTION
Pass the clean candidate checkout and resolved landing HEAD. Supply two ordinary
files from the same authorized run in EvidenceDirectory: worker.stdout.log (the
unmodified UTF-8 stdout bytes from the supervisor) and worker-receipt.json.

The authorized producer records candidateCommit from the clean landing HEAD
actually built and run, harness "AgentBroker.Worker.Tests", argv including
the test apphost and its sole argument --fixture-key-run, numeric exit from
that process, and numeric passCount from the individual PASS: lines in stdout.
Record startedAt and finishedAt from the supervised process lifetime and
keyWindow {id, openedAt, closedAt} from the lead's authorization for that host.
Use ISO-8601 timestamps with explicit UTC offsets (or Z) for all four times.
Set evidencePath to "worker.stdout.log" and stdoutSha256 to the SHA-256 of
that completed file. The candidate and window are producer attestations.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$RepoRoot,
    [Parameter(Mandatory = $true)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$ExpectedCommit,
    [Parameter(Mandatory = $true)][string]$EvidenceDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'HarnessOutput.ps1')

function Require([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw "LANDING_WORKER_$Name" }
}
function Is-ZeroInteger($Value) {
    return (($Value -is [int] -or $Value -is [long]) -and $Value -eq 0)
}

$receiptPath = Join-Path $EvidenceDirectory 'worker-receipt.json'
$logPath = Join-Path $EvidenceDirectory 'worker.stdout.log'
Require ((Test-Path -LiteralPath $receiptPath -PathType Leaf) -and
    (Test-Path -LiteralPath $logPath -PathType Leaf)) 'FILES_REQUIRED'
$json = [IO.File]::ReadAllText($receiptPath)
$receipt = $json | ConvertFrom-Json
$fields = @('candidateCommit','harness','argv','exit','passCount','startedAt','finishedAt',
    'keyWindow','evidencePath','stdoutSha256')
foreach ($name in $fields) {
    Require ($null -ne $receipt.PSObject.Properties[$name]) 'RECEIPT_SCHEMA'
}
Require ($receipt.candidateCommit -is [string] -and $receipt.candidateCommit -ieq $ExpectedCommit) 'COMMIT_MISMATCH'
Require ($receipt.harness -is [string] -and $receipt.harness -ceq 'AgentBroker.Worker.Tests') 'HARNESS'
Require ($receipt.evidencePath -is [string] -and $receipt.evidencePath -ceq 'worker.stdout.log') 'EVIDENCE_PATH'
Require ($receipt.keyWindow -is [pscustomobject] -and $null -ne $receipt.keyWindow.PSObject.Properties['id'] -and
    $receipt.keyWindow.id -is [string] -and -not [string]::IsNullOrWhiteSpace($receipt.keyWindow.id)) 'KEY_WINDOW'
function Get-ReceiptInstant($Container, [string]$Name) {
    # Some PowerShell editions convert JSON date strings to local DateTime. Read the written offset.
    $property = $Container.PSObject.Properties[$Name]
    Require ($null -ne $property -and ($property.Value -is [string] -or $property.Value -is [datetime] -or
        $property.Value -is [DateTimeOffset])) 'KEY_WINDOW_TIME'
    $pattern = '"' + $Name + '"\s*:\s*"(?<stamp>[^"\\]*)"'
    $values = [regex]::Matches($json, $pattern)
    Require ($values.Count -eq 1) 'KEY_WINDOW_TIME'
    $stamp = $values[0].Groups['stamp'].Value
    $instant = [DateTimeOffset]::MinValue
    Require ($stamp -cmatch '\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z' -and
        [DateTimeOffset]::TryParse($stamp, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$instant)) 'KEY_WINDOW_TIME'
    return $instant
}
$opened = Get-ReceiptInstant $receipt.keyWindow openedAt
$closed = Get-ReceiptInstant $receipt.keyWindow closedAt
$started = Get-ReceiptInstant $receipt startedAt
$finished = Get-ReceiptInstant $receipt finishedAt
Require ($opened -lt $closed -and $started -lt $finished -and $opened -le $started -and $finished -le $closed) 'KEY_WINDOW_INTERVAL'
Require ($receipt.argv -is [array] -and $receipt.argv.Count -eq 2 -and
    $receipt.argv[0] -is [string] -and [IO.Path]::GetFileName($receipt.argv[0]) -ieq 'AgentBroker.Worker.Tests.exe' -and
    $receipt.argv[1] -is [string] -and $receipt.argv[1] -ceq '--fixture-key-run') 'FULL_SUPERVISED_ARGV'
Require (Is-ZeroInteger $receipt.exit) 'SUPERVISOR_EXIT'

$bytes = [IO.File]::ReadAllBytes($logPath)
$sha = [Security.Cryptography.SHA256]::Create()
try { $logHash = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
finally { $sha.Dispose() }
Require ($receipt.stdoutSha256 -is [string] -and $receipt.stdoutSha256 -ieq $logHash) 'STDOUT_HASH'
$utf8 = New-Object Text.UTF8Encoding($false, $true)
$lines = @($utf8.GetString($bytes).TrimStart([char]0xFEFF).TrimEnd([char]13, [char]10) -split '\r?\n')
Require (@($lines -ceq 'WITNESS: POSTPUSH_WORKER_EXECUTED').Count -eq 1) 'EXECUTION_WITNESS'

# Read the literal floor from the same checked-out script used by CI.
$tests = Join-Path $RepoRoot 'tests'
$parseErrors = $null
$gate = [Management.Automation.Language.Parser]::ParseFile((Join-Path $tests 'Test-AgentBroker.ps1'), [ref]$null, [ref]$parseErrors)
$assignments = @($gate.FindAll({ param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -ceq '$assertionFloors'
}, $true))
Require ($parseErrors.Count -eq 0 -and $assignments.Count -eq 1) 'STOCK_FLOOR'
$floorTable = $assignments[0].Right.Find({ param($node) $node -is [Management.Automation.Language.HashtableAst] }, $true)
Require ($null -ne $floorTable) 'STOCK_FLOOR'
$floor = $floorTable.SafeGetValue()['Worker']
Require ($floor -is [int] -and $floor -gt 0) 'STOCK_FLOOR'
$pins = [IO.File]::ReadAllText((Join-Path $tests 'agentbroker-pin-existing-counts.json')) | ConvertFrom-Json
$count = Assert-HarnessSummary $lines 'Worker' '^RESULT=PASS assertions=([1-9][0-9]*)$' $floor
Assert-WorkerExistingSuiteCount $lines $pins.worker
Require (($receipt.passCount -is [int] -or $receipt.passCount -is [long]) -and $receipt.passCount -eq $count -and
    $count -gt $pins.worker -and @($lines -clike 'PASS: *').Count -eq $count) 'FULL_SUITE_COUNT'
Require (@($lines -ceq 'WITNESS: POSTPUSH_WORKER_ATTACHMENTS_EXECUTED').Count -eq 1) 'FULL_SUITE_WITNESS'

function Only-Line([string]$Prefix) {
    $records = @($lines -clike ($Prefix + '*'))
    Require ($records.Count -eq 1) 'SUPERVISOR_TRANSCRIPT'
    return $records[0]
}
$prepare = Only-Line 'FIXTURE_KEY_RUN='
$innerAudit = Only-Line 'FIXTURE_KEY_NEW_UNRELATED='
$footer = Only-Line 'RESULT='
$finish = Only-Line 'FIXTURE_KEY_RESULT='
Require ($prepare.Length -gt 'FIXTURE_KEY_RUN='.Length -and
    [Array]::IndexOf($lines, $prepare) -lt [Array]::IndexOf($lines, 'WITNESS: POSTPUSH_WORKER_EXECUTED') -and
    [Array]::IndexOf($lines, $innerAudit) -lt [Array]::IndexOf($lines, $footer) -and
    [Array]::IndexOf($lines, $footer) -lt [Array]::IndexOf($lines, $finish) -and $lines[-1] -ceq $finish) 'SUPERVISOR_ORDER'
$cleanup = $finish.Substring('FIXTURE_KEY_RESULT='.Length) | ConvertFrom-Json
Require ($innerAudit -ceq 'FIXTURE_KEY_NEW_UNRELATED=0' -and
    $null -ne $cleanup.PSObject.Properties['HasResidue'] -and $cleanup.HasResidue -is [bool] -and -not $cleanup.HasResidue -and
    $null -ne $cleanup.PSObject.Properties['NewUnrelated'] -and (Is-ZeroInteger $cleanup.NewUnrelated) -and
    $null -ne $cleanup.PSObject.Properties['Deleted'] -and $cleanup.Deleted -is [array] -and $cleanup.Deleted.Count -eq 0 -and
    $null -ne $cleanup.PSObject.Properties['Unregistered'] -and $cleanup.Unregistered -is [array] -and $cleanup.Unregistered.Count -eq 0 -and
    $null -ne $cleanup.PSObject.Properties['Failed'] -and $cleanup.Failed -is [pscustomobject] -and @($cleanup.Failed.PSObject.Properties).Count -eq 0 -and
    $null -ne $cleanup.PSObject.Properties['NotFound'] -and $cleanup.NotFound -is [array]) 'SUPERVISOR_CLEANUP'
Write-Output 'PASS LANDING_SUPERVISED_WORKER'
