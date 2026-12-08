#requires -Version 5.1
<#
.SYNOPSIS
    Exercise the public landing command against committed changes in a private Git repository.
    Registration discovery and table grading are real. The Python and Worker leaves report
    synthetic receipts; the Worker leaf verifies its arguments and never opens a key window.
#>
[CmdletBinding()]
param([string]$PythonExecutable = '')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'ChangedPathMap.ps1')
. (Join-Path $PSScriptRoot 'OwnedTestTree.ps1')
$utf8 = New-Object Text.UTF8Encoding($false)
$parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$scratch = Join-Path $parent ('landing-coverage-' + [guid]::NewGuid().ToString('N'))
$repo = Join-Path $scratch 'repo'
$fixtureTests = Join-Path $repo 'tests'
$evidence = Join-Path $scratch 'evidence'
$trace = Join-Path $scratch 'calls.txt'
$checks = 0

function Write-FixtureFile([string]$Relative, [string]$Text) {
    $file = Join-Path $repo $Relative
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    [IO.File]::WriteAllText($file, $Text, $utf8)
}
function Save-FixtureCommit([string[]]$Paths) {
    $null = Invoke-PathMapGit $repo (@('add', '--') + $Paths)
    $null = Invoke-PathMapGit $repo @('commit', '--quiet', '-m', 'Synthetic landing fixture')
    return (Invoke-PathMapGit $repo @('rev-parse', 'HEAD'))[0]
}
function Invoke-LandingCase([hashtable]$Options) {
    [IO.File]::WriteAllText($trace, '')
    if ($PythonExecutable) { $Options.PythonExecutable = $PythonExecutable }
    $lines = [Collections.Generic.List[string]]::new()
    $failure = ''
    try {
        & (Join-Path $fixtureTests 'run-landing-set.ps1') @Options | ForEach-Object { $lines.Add([string]$_) }
    } catch { $failure = $_.Exception.Message }
    return @{ Failure = $failure; Lines = $lines; Full = @($lines -clike 'PASS LANDING_SET*')
              Calls = ([IO.File]::ReadAllLines($trace) -join ',') }
}
function Check([bool]$Value, [string]$Name, $Outcome) {
    if (-not $Value) {
        throw ($Name + ': ' + $Outcome.Failure + ' / calls=' + $Outcome.Calls + ' / output=' + ($Outcome.Lines -join ' | '))
    }
    $script:checks++
}
function Check-LandingSelection([string]$Base, [string]$Head, [bool]$Required, [string]$Name) {
    $options = @{ BaseCommit = $Base }
    $need = 'not-required'
    $expectedCalls = ''
    if ($Required) {
        $options.WorkerEvidence = $evidence
        [IO.File]::WriteAllText((Join-Path $evidence 'head.txt'), $Head)
        $need = 'required'
        $expectedCalls = 'table,worker'
    }
    $result = Invoke-LandingCase $options
    Check (-not $result.Failure -and $result.Calls -ceq $expectedCalls -and $result.Full.Count -eq 1 -and
        $result.Full[0] -ceq "PASS LANDING_SET base=$Base head=$Head workerEvidence=$need") $Name $result
}

$originalGit = @{}
foreach ($entry in @(Get-ChildItem Env:GIT_*)) { $originalGit[$entry.Name] = $entry.Value }
$failed = $true
[void](Assert-OwnedTestPath $scratch)
try {
    [void][IO.Directory]::CreateDirectory($fixtureTests)
    [void][IO.Directory]::CreateDirectory($evidence)
    # Ignore inherited repository/index paths, hooks, templates and signing policy.
    foreach ($name in $originalGit.Keys) { Remove-Item -LiteralPath ('Env:' + $name) }
    $env:GIT_CEILING_DIRECTORIES = $scratch
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:GIT_CONFIG_GLOBAL = Join-Path $scratch 'no-global-config'
    $env:GIT_TEMPLATE_DIR = Join-Path $scratch 'empty-template'
    [void][IO.Directory]::CreateDirectory($env:GIT_TEMPLATE_DIR)
    $null = Invoke-PathMapGit $repo @('init', '--quiet')
    $top = (Invoke-PathMapGit $repo @('rev-parse', '--show-toplevel'))[0]
    if ([IO.Path]::GetFullPath($top) -ine $repo) { throw 'Git selected a different fixture root.' }
    $null = Invoke-PathMapGit $repo @('config', '--local', 'user.name', 'bigfnj')
    $null = Invoke-PathMapGit $repo @('config', '--local', 'user.email', 'bigfnj@users.noreply.github.com')
    foreach ($name in 'run-landing-set.ps1', 'ChangedPathMap.ps1', 'HarnessOutput.ps1') {
        [IO.File]::Copy((Join-Path $PSScriptRoot $name), (Join-Path $fixtureTests $name))
    }
    $dispatch = 'Test-OfflineScriptCheckDispatch.ps1'
    [IO.File]::Copy((Join-Path $PSScriptRoot $dispatch), (Join-Path $fixtureTests 'StockDispatch.ps1'))
    Write-FixtureFile ('tests/' + $dispatch) @'
[CmdletBinding()]
param([string]$PythonExecutable, [switch]$CheckTableOnly, [string]$RegistrationSource)
if ($CheckTableOnly) {
    [IO.File]::AppendAllText((Join-Path $PSScriptRoot '..\..\calls.txt'), "table`n")
    $reply = Join-Path $PSScriptRoot '..\..\table-reply.txt'
    if ([IO.File]::Exists($reply)) { [IO.File]::ReadAllLines($reply); return }
}
elseif (-not $PSBoundParameters.ContainsKey('RegistrationSource')) { throw 'Fixture refuses full offline dispatch.' }
& (Join-Path $PSScriptRoot 'StockDispatch.ps1') @PSBoundParameters
'@
    Write-FixtureFile 'tests/Test-LandingWorkerEvidence.ps1' @'
[CmdletBinding()]
param([string]$RepoRoot, [string]$ExpectedCommit, [string]$EvidenceDirectory)
$repo = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$owned = Join-Path (Split-Path -Parent $repo) 'evidence'
if ([IO.Path]::GetFullPath($RepoRoot) -ine $repo -or [IO.Path]::GetFullPath($EvidenceDirectory) -ine $owned) {
    throw 'Wrong Worker evidence binding.'
}
[IO.File]::AppendAllText((Join-Path $PSScriptRoot '..\..\calls.txt'), "worker`n")
if ([IO.File]::ReadAllText((Join-Path $owned 'head.txt')) -cne $ExpectedCommit) { return }
'PASS LANDING_SUPERVISED_WORKER'
'@
    Write-FixtureFile 'tests/run_landing_python.py' @'
print("""PASS LANDING_JUNCTION_TEMP_IDENTITY
PASS test_fixture_key_supervisor.py: 1 tests, OK
PASS run_agentbroker_fixture_key_mutations.py --check: 1 witnesses, 0 stale
PASS run_agentbroker_hygiene_mutations.py --check: 1 witnesses, 0 stale
PASS run_agentbroker_pin_diagnostic_mutations.py --check: 1 witnesses, 0 stale
PASS test_pin_diagnostic_harness.py: 1 tests, OK; PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE
PASS LANDING_JUNCTION_TEMP_CLEANUP""")
'@
    $registryPath = 'tests/Invoke-OfflineScriptChecks.ps1'
    $registry = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Invoke-OfflineScriptChecks.ps1'))
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput($registry, [ref]$null, [ref]$errors)
    $row = @($ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Invoke-CheckedChild' -and
            $node.CommandElements[1].Extent.Text -ceq "'test_pin_diagnostic_harness.py'"
    }, $true))
    if ($errors.Count -or $row.Count -ne 1) { throw 'Expected one pin diagnostic registration in the real offline runner.' }
    $extent = $row[0].Extent
    Write-FixtureFile $registryPath ($registry.Remove($extent.StartOffset, $extent.EndOffset - $extent.StartOffset))
    $worker = 'tests/AgentBroker.Worker.Tests/LandingFixture.cs'
    $support = 'tests/AgentBroker.TestSupport/LandingFixture.cs'
    $unregistered = 'Test-LandingUnregisteredFixture.ps1'
    foreach ($leaf in 'Test-TrayIconRecords.ps1', $unregistered) {
        Write-FixtureFile ('tests/' + $leaf) "throw 'The landing table check must not execute a legacy child.'"
    }
    Write-FixtureFile 'tests/Test-LandingUnmodelledChild.ps1' @'
[IO.File]::WriteAllText((Join-Path $PSScriptRoot '..\..\unmodelled-child-ran'), 'ran')
'@
    Write-FixtureFile $worker '// synthetic Worker test'
    Write-FixtureFile $support '// synthetic test support'
    $base = Save-FixtureCommit @('tests')
    Write-FixtureFile $registryPath $registry
    $head = Save-FixtureCommit @($registryPath)
    Check-LandingSelection $base $head $true 'LANDING_ADDED_REGISTRATION_REQUIRES_WORKER'
    # The same changed registration and qualified Worker receipt still require exactly one positive table receipt.
    $tableReply = Join-Path $scratch 'table-reply.txt'
    $badReplies = [ordered]@{
        Missing = ''
        Malformed = 'OfflineDispatchTableRoutes=invalid'
        Duplicate = "OfflineDispatchTableRoutes=2`nOfflineDispatchTableRoutes=2"
        Conflicting = "OfflineDispatchTableRoutes=2`nOfflineDispatchTableRoutes=invalid"
    }
    foreach ($variant in $badReplies.Keys) {
        [IO.File]::WriteAllText($tableReply, $badReplies[$variant], $utf8)
        $outcome = Invoke-LandingCase @{ BaseCommit = $base; WorkerEvidence = $evidence }
        if ($outcome.Failure -cnotlike '*LANDING_DISPATCH_REQUIRED*' -or $outcome.Full.Count -ne 0 -or $outcome.Calls -cne 'table') {
            throw "LANDING_INVALID_TABLE_RECEIPTS_REFUSED: $variant receipt, calls=$($outcome.Calls), failure=$($outcome.Failure)."
        }
    }
    [IO.File]::Delete($tableReply)

    # Only the invocation is new. Its child is already tracked, and writes an owned sentinel if ever called.
    $directCall = '& (Join-Path $PSScriptRoot ''Test-LandingUnmodelledChild.ps1'')'
    Write-FixtureFile $registryPath ($registry + "`n" + $directCall + "`n")
    $directHead = Save-FixtureCommit @($registryPath)
    [IO.File]::WriteAllText((Join-Path $evidence 'head.txt'), $directHead)
    $direct = Invoke-LandingCase @{ BaseCommit = $head; WorkerEvidence = $evidence }
    $refusal = 'LANDING_OFFLINE_DISPATCH_UNCLASSIFIED: use Invoke-CheckedChild for a new direct invocation, or extend its dispatch fixture.'
    Check ($direct.Failure -ceq $refusal -and $direct.Calls -ceq '' -and $direct.Full.Count -eq 0 -and
        -not [IO.File]::Exists((Join-Path $scratch 'unmodelled-child-ran'))) 'LANDING_UNCLASSIFIED_DIRECT_CHILD_REFUSED' $direct

    # Start from the complete registry. Only the extra legacy child lacks an independent fixture row.
    $legacyTail = ", 'Test-TrayIconRecords.ps1'"
    if ([regex]::Matches($registry, [regex]::Escape($legacyTail)).Count -ne 1) { throw 'Expected one legacy tray dispatch entry.' }
    $base = $head
    Write-FixtureFile $registryPath ($registry.Replace($legacyTail, $legacyTail + ", '$unregistered'"))
    $head = Save-FixtureCommit @($registryPath)
    [IO.File]::WriteAllText((Join-Path $evidence 'head.txt'), $head)
    $unpaired = Invoke-LandingCase @{ BaseCommit = $base; WorkerEvidence = $evidence }
    Check ($unpaired.Failure -ceq "Offline dispatch table mismatch: missing fixture: $unregistered" -and
        $unpaired.Lines -ccontains "LANDING_SCOPE base=$base head=$head workerPaths=0 addedOfflineRoutes=1" -and
        $unpaired.Calls -ceq 'table' -and $unpaired.Full.Count -eq 0) 'LANDING_UNREGISTERED_LEGACY_CHILD_REFUSED' $unpaired

    # Restore a single recognized legacy child across two commits; every checked-child registration is identical.
    Write-FixtureFile $registryPath ($registry.Replace($legacyTail, ''))
    $base = Save-FixtureCommit @($registryPath)
    Write-FixtureFile $registryPath $registry
    $head = Save-FixtureCommit @($registryPath)
    Check-LandingSelection $base $head $true 'LANDING_ADDED_LEGACY_CHILD_REQUIRES_WORKER'

    $base = $head
    Write-FixtureFile $worker '// changed synthetic Worker test'
    $head = Save-FixtureCommit @($worker)
    $missing = Invoke-LandingCase @{ BaseCommit = $base }
    Check ($missing.Failure -clike '*LANDING_WORKER_RECEIPT_REQUIRED*' -and $missing.Full.Count -eq 0 -and
        $missing.Calls -cnotlike '*worker*') 'LANDING_REQUIRED_WORKER_OMISSION_IS_REFUSED' $missing
    # The previous receipt names the old HEAD. The verifier returns no qualification for it.
    $stale = Invoke-LandingCase @{ BaseCommit = $base; WorkerEvidence = $evidence }
    Check ($stale.Failure -clike '*LANDING_WORKER_RECEIPT_REQUIRED*' -and $stale.Full.Count -eq 0 -and
        $stale.Calls -ceq 'table,worker') 'LANDING_UNQUALIFIED_WORKER_REFUSED' $stale
    Check-LandingSelection $base $head $true 'LANDING_WORKER_TEST_CHANGE_REQUIRES_WORKER'

    $base = $head
    Write-FixtureFile $support '// changed synthetic test support'
    $head = Save-FixtureCommit @($support)
    Check-LandingSelection $base $head $true 'LANDING_TEST_SUPPORT_CHANGE_REQUIRES_WORKER'

    $base = $head
    Write-FixtureFile 'README.md' 'Ordinary synthetic landing'
    $head = Save-FixtureCommit @('README.md')
    Check-LandingSelection $base $head $false 'LANDING_ORDINARY_EDIT_NEEDS_NO_WORKER'

    $base = $head
    Write-FixtureFile $registryPath ($registry + "`n# Synthetic comment only.`n")
    $head = Save-FixtureCommit @($registryPath)
    Check-LandingSelection $base $head $false 'LANDING_RUNNER_COMMENT_NEEDS_NO_WORKER'

    foreach ($bad in @(@{}, @{ BaseCommit = 'absent-landing-fixture-ref' })) {
        $result = Invoke-LandingCase $bad
        Check ($result.Failure -and $result.Full.Count -eq 0) 'LANDING_BASE_REQUIRED' $result
    }
    $gate = Invoke-LandingCase @{ JunctionPythonOnly = $true }
    Check (-not $gate.Failure -and $gate.Full.Count -eq 0 -and $gate.Calls -ceq '' -and
        $gate.Lines -ccontains 'PASS LANDING_JUNCTION_TEMP_CLEANUP') 'LANDING_GATE_ONLY_NEVER_REPORTS_FULL_PASS' $gate
    & (Join-Path $PSScriptRoot 'Test-LandingTempCleanup.ps1') -PythonExecutable $PythonExecutable
    $checks++
    Write-FixtureFile 'tests/run_landing_python.py' @'
from pathlib import Path
(Path(__file__).resolve().parents[2] / 'dirty-driver-ran').touch()
'@
    $dirty = Invoke-LandingCase @{ BaseCommit = $base }
    Check ($dirty.Failure -clike '*LANDING_TRACKED_INPUTS_DIRTY*' -and $dirty.Full.Count -eq 0 -and
        $dirty.Calls -ceq '' -and -not [IO.File]::Exists((Join-Path $scratch 'dirty-driver-ran'))) 'LANDING_DIRTY_INPUTS_REFUSED' $dirty
    $failed = $false
} finally {
    foreach ($name in 'GIT_CEILING_DIRECTORIES', 'GIT_CONFIG_NOSYSTEM', 'GIT_CONFIG_GLOBAL', 'GIT_TEMPLATE_DIR') {
        Remove-Item -LiteralPath ('Env:' + $name) -ErrorAction SilentlyContinue
    }
    foreach ($name in $originalGit.Keys) { [Environment]::SetEnvironmentVariable($name, $originalGit[$name], 'Process') }
    Complete-OwnedTestTree $scratch $parent $failed
}
Write-Output "LandingSetCoverageChecks=$checks"
exit 0
