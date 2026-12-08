#requires -Version 5.1
# Exercise the receipt verifier with invented files and a small fixture inventory.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$verifier = Join-Path $PSScriptRoot 'Test-LandingWorkerEvidence.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('dp-worker-receipt-' + [guid]::NewGuid().ToString('N'))
$tests = Join-Path $root 'tests'
$evidence = Join-Path $root 'evidence'
$gate = Join-Path $tests 'Test-AgentBroker.ps1'
$pin = Join-Path $tests 'agentbroker-pin-existing-counts.json'
$receiptPath = Join-Path $evidence 'worker-receipt.json'
$logPath = Join-Path $evidence 'worker.stdout.log'
$candidate = '1' * 40
$utf8 = New-Object Text.UTF8Encoding($false)
$checks = 0

function Case([string]$Name, [scriptblock]$Change, [string]$Expected = '') {
    $receipt = [ordered]@{
        candidateCommit = $candidate; harness = 'AgentBroker.Worker.Tests'
        passCount = 3; evidencePath = 'worker.stdout.log'
        keyWindow = @{ id = 'fixture-window'; openedAt = '2026-12-07T09:00:00-08:00'; closedAt = '2026-12-07T17:30:00Z' }
        startedAt = '2026-12-07T17:02:00Z'; finishedAt = '2026-12-07T09:20:00-08:00'
        argv = @('X:\fixture\AgentBroker.Worker.Tests.exe', '--fixture-key-run'); exit = 0
        stdoutSha256 = ''
    }
    $lines = @('FIXTURE_KEY_RUN=X:\fixture\manifest','WITNESS: POSTPUSH_WORKER_EXECUTED',
        'WITNESS: POSTPUSH_WORKER_ATTACHMENTS_EXECUTED',
        'PASS: additional full-suite case','PASS: first existing case','PASS: second existing case',
        'WORKER_EXISTING_SUITE_ASSERTIONS=2','FIXTURE_KEY_NEW_UNRELATED=0','RESULT=PASS assertions=3',
        'FIXTURE_KEY_RESULT={"Deleted":[],"NotFound":[],"Unregistered":[],"Failed":{},"HasResidue":false,"NewUnrelated":0}')
    . $Change
    [IO.File]::WriteAllLines($logPath, [string[]]$lines, $utf8)
    if ($receipt.Contains('stdoutSha256') -and $receipt.stdoutSha256 -eq '') {
        $receipt.stdoutSha256 = (Get-FileHash -LiteralPath $logPath -Algorithm SHA256).Hash
    }
    [IO.File]::WriteAllText($receiptPath, ($receipt | ConvertTo-Json -Depth 4), $utf8)
    $reason = ''
    $output = @()
    try { $output = @(& $verifier -RepoRoot $root -ExpectedCommit $candidate -EvidenceDirectory $evidence) }
    catch { $reason = $_.Exception.Message }
    if ($Expected -eq '') {
        if ($reason -ne '' -or $output.Count -ne 1 -or $output[0] -cne 'PASS LANDING_SUPERVISED_WORKER') {
            throw "Test-LandingWorkerEvidenceContract.ps1: $Name ($reason)"
        }
    } elseif (-not $reason.StartsWith($Expected, [StringComparison]::Ordinal)) {
        throw "Test-LandingWorkerEvidenceContract.ps1: $Name (expected $Expected, observed '$reason')"
    }
    $script:checks++
}

try {
    [void][IO.Directory]::CreateDirectory($tests)
    [void][IO.Directory]::CreateDirectory($evidence)
    [IO.File]::WriteAllText($gate, '$assertionFloors = @{ Worker = 3 }', $utf8)
    [IO.File]::WriteAllText($pin, '{"worker":2}', $utf8)
    $reason = ''
    try { & $verifier -RepoRoot $root -ExpectedCommit $candidate -EvidenceDirectory $evidence }
    catch { $reason = $_.Exception.Message }
    if ($reason -cne 'LANDING_WORKER_FILES_REQUIRED') { throw "Missing Worker evidence should be refused ($reason)" }
    $checks++
    Case 'complete supervised receipt' {}
    Case 'run starts and finishes at the inclusive window boundaries' {
        $receipt.startedAt = '2026-12-07T17:00:00Z'; $receipt.finishedAt = '2026-12-07T09:30:00-08:00'
    }
    Case 'historical base receipt has no clean candidate attestation' { $receipt = @{ base = $candidate } } 'LANDING_WORKER_RECEIPT_SCHEMA'
    Case 'receipt belongs to another commit' { $receipt.candidateCommit = '2' * 40 } 'LANDING_WORKER_COMMIT_MISMATCH'
    Case 'different harness' { $receipt.harness = 'Another.Tests' } 'LANDING_WORKER_HARNESS'
    Case 'unexpected log path' { $receipt.evidencePath = 'alternate.stdout.log' } 'LANDING_WORKER_EVIDENCE_PATH'
    Case 'receipt needs a lead window' { $receipt.keyWindow.id = '' } 'LANDING_WORKER_KEY_WINDOW'
    Case 'naive time cannot qualify the run' { $receipt.finishedAt = '2026-12-07T17:20:00' } 'LANDING_WORKER_KEY_WINDOW_TIME'
    Case 'invalid calendar date' { $receipt.finishedAt = '2026-02-30T17:20:00Z' } 'LANDING_WORKER_KEY_WINDOW_TIME'
    Case 'reversed run timestamps' { $receipt.finishedAt = '2026-12-07T17:01:00Z' } 'LANDING_WORKER_KEY_WINDOW_INTERVAL'
    Case 'reversed window timestamps' { $receipt.keyWindow.closedAt = '2026-12-07T16:00:00Z' } 'LANDING_WORKER_KEY_WINDOW_INTERVAL'
    Case 'run began before the window' { $receipt.startedAt = '2026-12-07T16:59:59.9999999Z' } 'LANDING_WORKER_KEY_WINDOW_INTERVAL'
    Case 'run finished after the window' { $receipt.finishedAt = '2026-12-07T17:30:00.0000001Z' } 'LANDING_WORKER_KEY_WINDOW_INTERVAL'
    Case 'focused arguments cannot stand in for the full suite' { $receipt.argv += '--fixture-key-cleanup-only' } 'LANDING_WORKER_FULL_SUPERVISED_ARGV'
    Case 'unsupervised invocation cannot stand in for a full supervised run' { $receipt.argv = @($receipt.argv[0]) } 'LANDING_WORKER_FULL_SUPERVISED_ARGV'
    Case 'supervisor must exit successfully' { $receipt.exit = 1 } 'LANDING_WORKER_SUPERVISOR_EXIT'
    Case 'stdout must match the receipt' { $receipt.stdoutSha256 = '0' * 64 } 'LANDING_WORKER_STDOUT_HASH'
    Case 'declared pass count differs from stdout' { $receipt.passCount = 4 } 'LANDING_WORKER_FULL_SUITE_COUNT'
    Case 'filtered report loses its full-suite witness' { $lines = @($lines -cne 'WITNESS: POSTPUSH_WORKER_ATTACHMENTS_EXECUTED') } 'LANDING_WORKER_FULL_SUITE_WITNESS'
    Case 'stock existing-suite marker is stale' { $lines = @($lines -replace 'ASSERTIONS=2','ASSERTIONS=1') } 'HarnessOutput.ps1: agentbroker-pin-existing-counts.json'
    Case 'truncated PASS inventory' { $lines = @($lines -cne 'PASS: first existing case') } 'LANDING_WORKER_FULL_SUITE_COUNT'
    Case 'stock Worker summary is below the gate floor' { $lines = @($lines -creplace '^RESULT=PASS assertions=3$','RESULT=PASS assertions=2') } 'HarnessOutput.ps1: Worker assertion inventory'
    Case 'child PASS footer cannot stand in for supervisor completion' { $lines = @($lines -cnotlike 'FIXTURE_KEY_RESULT=*') } 'LANDING_WORKER_SUPERVISOR_TRANSCRIPT'
    Case 'supervisor residue refuses the receipt' { $lines = @($lines -creplace '"HasResidue":false','"HasResidue":true') } 'LANDING_WORKER_SUPERVISOR_CLEANUP'
    Case 'supervisor recorded cleanup despite a clean summary' { $lines = @($lines -creplace '"Deleted":\[\]','"Deleted":["fixture-item"]') } 'LANDING_WORKER_SUPERVISOR_CLEANUP'
    Case 'unrelated provider changes refuse the receipt' { $lines = @($lines -creplace '"NewUnrelated":0','"NewUnrelated":1') } 'LANDING_WORKER_SUPERVISOR_CLEANUP'
}
finally {
    foreach ($ownedFile in @($gate, $pin, $receiptPath, $logPath)) { [IO.File]::Delete($ownedFile) }
    foreach ($directory in @($evidence, $tests, $root)) {
        if ([IO.Directory]::Exists($directory)) { [IO.Directory]::Delete($directory, $false) }
    }
}
Write-Output "LandingWorkerEvidenceContractChecks=$checks"
exit 0
