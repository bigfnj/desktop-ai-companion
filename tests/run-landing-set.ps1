#requires -Version 5.1
<#
.SYNOPSIS
    Run the maintained checks for a landing.
.DESCRIPTION
    Run the five Python checks on committed inputs. A lane that changes the Worker tests or
    their test support, or adds an offline child registration, also requires the dispatch-table
    check and supervised Worker evidence for HEAD. -JunctionPythonOnly runs the Python checks
    without grading a landing.
.PARAMETER BaseCommit
    The checkout's commit before integrating the lane. HEAD is the committed candidate.
.PARAMETER WorkerEvidence
    Directory containing worker-receipt.json and the raw UTF-8 worker.stdout.log from a
    supervised run under an authorized key window. The producer records the clean commit
    it tested. Use ISO-8601 timestamps with an explicit UTC offset. Example receipt shape:
      {
        "candidateCommit": "<full tested HEAD>", "harness": "AgentBroker.Worker.Tests",
        "argv": ["AgentBroker.Worker.Tests.exe", "--fixture-key-run"],
        "exit": 0, "passCount": 1, "startedAt": "<start>", "finishedAt": "<finish>",
        "keyWindow": {"id": "<authorization>", "openedAt": "<open>", "closedAt": "<close>"},
        "evidencePath": "worker.stdout.log", "stdoutSha256": "<SHA-256 of raw stdout bytes>"
      }
    Use the actual positive PASS line count and apphost path or basename. The verifier,
    tests/Test-LandingWorkerEvidence.ps1, checks the receipt against HEAD and the saved output.
#>
[CmdletBinding(DefaultParameterSetName = 'Landing')]
param(
    [Parameter(ParameterSetName = 'Landing')][string]$BaseCommit,
    [Parameter(ParameterSetName = 'Landing')][string]$WorkerEvidence,
    [Parameter(ParameterSetName = 'Python')][switch]$JunctionPythonOnly,
    [string]$PythonExecutable
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $JunctionPythonOnly) {
    if ([string]::IsNullOrWhiteSpace($BaseCommit) -or $BaseCommit.StartsWith('-')) {
        throw 'LANDING_BASE_REQUIRED: supply the starting Git commit with -BaseCommit.'
    }
    $repoRoot = Split-Path -Parent $PSScriptRoot
    . (Join-Path $PSScriptRoot 'ChangedPathMap.ps1')
    $baseSha = Resolve-PathMapCommit $repoRoot $BaseCommit
    $headSha = Resolve-PathMapCommit $repoRoot 'HEAD'
    function Assert-LandingTrackedInputs {
        # The Python catalogs inspect tracked product files outside tests. They and the scripts must match the receipt's tree.
        if ((Resolve-PathMapCommit $repoRoot 'HEAD') -cne $headSha) {
            throw "LANDING_HEAD_CHANGED: HEAD moved during the landing checks for $headSha."
        }
        $diffExit = Get-PathMapGitExit $repoRoot @('diff', '--quiet', '--no-ext-diff', '--ignore-submodules=none', $headSha, '--')
        if ($diffExit -eq 1) { throw "LANDING_TRACKED_INPUTS_DIRTY: tracked files differ from $headSha." }
        if ($diffExit -ne 0) { throw "LANDING_TRACKED_INPUTS_UNVERIFIED: git diff exited $diffExit for $headSha." }
    }
    Assert-LandingTrackedInputs
    if ((Get-PathMapGitExit $repoRoot @('merge-base', '--is-ancestor', $baseSha, $headSha)) -ne 0) {
        throw "LANDING_BASE_INVALID: could not establish $baseSha as an ancestor of $headSha."
    }

    # Disable rename detection so a move into or out of either directory is counted.
    $workerPaths = Invoke-PathMapGit $repoRoot @('diff', '--no-ext-diff', '--no-renames', '--name-only', $baseSha, $headSha, '--',
        'tests/AgentBroker.TestSupport/', 'tests/AgentBroker.Worker.Tests/')
    $runnerPath = 'tests/Invoke-OfflineScriptChecks.ps1'
    $dispatch = Join-Path $PSScriptRoot 'Test-OfflineScriptCheckDispatch.ps1'
    $baseRoutes = @()
    $baseRunner = Invoke-PathMapGit $repoRoot @('ls-tree', '--name-only', $baseSha, '--', $runnerPath)
    if ($baseRunner.Count -gt 0) {
        $baseSource = (Invoke-PathMapGit $repoRoot @('cat-file', 'blob', ($baseSha + ':' + $runnerPath))) -join [Environment]::NewLine
        $baseRoutes = @(& $dispatch -RegistrationSource $baseSource)
    }
    $headSource = (Invoke-PathMapGit $repoRoot @('cat-file', 'blob', ($headSha + ':' + $runnerPath))) -join [Environment]::NewLine
    $headRoutes = @(& $dispatch -RegistrationSource $headSource)
    $addedRoutes = @($headRoutes | Where-Object { $baseRoutes -cnotcontains $_ })
    $needsWorker = $workerPaths.Count -gt 0 -or $addedRoutes.Count -gt 0
    Write-Output "LANDING_SCOPE base=$baseSha head=$headSha workerPaths=$($workerPaths.Count) addedOfflineRoutes=$($addedRoutes.Count)"
    $evidenceState = 'not-required'
    if ($needsWorker) {
        $evidenceState = 'required'
        $tableOutput = @(& $dispatch -CheckTableOnly)
        $tableReceipts = @($tableOutput -cmatch '^OfflineDispatchTableRoutes(?:=|$)')
        if ($tableReceipts.Count -ne 1 -or $tableReceipts[0] -cnotmatch '^OfflineDispatchTableRoutes=[1-9][0-9]*$') {
            throw 'LANDING_DISPATCH_REQUIRED: expected one positive OfflineDispatchTableRoutes receipt.'
        }
        Write-Output $tableReceipts[0]
        if ([string]::IsNullOrWhiteSpace($WorkerEvidence)) {
            throw "LANDING_WORKER_RECEIPT_REQUIRED: supply -WorkerEvidence for commit $headSha."
        }
        $workerOutput = @(& (Join-Path $PSScriptRoot 'Test-LandingWorkerEvidence.ps1') -RepoRoot $repoRoot -ExpectedCommit $headSha -EvidenceDirectory $WorkerEvidence)
        if (@($workerOutput -ceq 'PASS LANDING_SUPERVISED_WORKER').Count -ne 1) {
            throw "LANDING_WORKER_RECEIPT_REQUIRED: expected one PASS LANDING_SUPERVISED_WORKER for $headSha."
        }
        Write-Output 'PASS LANDING_SUPERVISED_WORKER'
    }
}

if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $PythonExecutable = [Environment]::GetEnvironmentVariable('TOOLBOX_PYTHON', 'Process')
    if ([string]::IsNullOrWhiteSpace($PythonExecutable)) { $PythonExecutable = 'python' }
}
$python = Get-Command -Name $PythonExecutable -CommandType Application -ErrorAction Stop | Select-Object -First 1
$driver = Join-Path $PSScriptRoot 'run_landing_python.py'
# Python captures each unit's native stdout and stderr separately. Windows PowerShell 5.1
# must also be able to report the driver's actual exit code if Python writes to stderr.
$savedPreference = $ErrorActionPreference
try {
    $ErrorActionPreference = 'Continue'
    $output = @(& $python.Source -I -B -X utf8 $driver 2>&1)
    $code = $LASTEXITCODE
} finally { $ErrorActionPreference = $savedPreference }
$lines = @($output | ForEach-Object { [string]$_ })
foreach ($line in $lines) { Write-Output $line }
if ($code -ne 0) { throw "run-landing-set: the junction-TEMP Python driver exited $code." }

$required = @(
    '^PASS LANDING_JUNCTION_TEMP_IDENTITY$',
    '^PASS test_fixture_key_supervisor\.py: [1-9][0-9]* tests, OK$',
    '^PASS run_agentbroker_fixture_key_mutations\.py --check: [1-9][0-9]* witnesses, 0 stale$',
    '^PASS run_agentbroker_hygiene_mutations\.py --check: [1-9][0-9]* witnesses, 0 stale$',
    '^PASS run_agentbroker_pin_diagnostic_mutations\.py --check: [1-9][0-9]* witnesses, 0 stale$',
    '^PASS test_pin_diagnostic_harness\.py: [1-9][0-9]* tests, OK; PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE$',
    '^PASS LANDING_JUNCTION_TEMP_CLEANUP$'
)
foreach ($pattern in $required) {
    if (@($lines -cmatch $pattern).Count -ne 1) { throw "run-landing-set: expected one receipt matching $pattern" }
}
Write-Output 'SUMMARY: run-landing-set passed 5 junction-TEMP Python checks; owned junction and backing removed.'
if ($JunctionPythonOnly) { return }
Assert-LandingTrackedInputs
Write-Output "PASS LANDING_SET base=$baseSha head=$headSha workerEvidence=$evidenceState"
