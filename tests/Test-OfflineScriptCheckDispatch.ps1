#requires -Version 5.1
<#
.SYNOPSIS
    Run the real offline runner against disposable script fixtures and prove each new dispatch can fail.
.EXAMPLE
    ./tests/Test-OfflineScriptCheckDispatch.ps1 -CheckTableOnly
    Compare the checked-child registrations and fixture names without starting a child process.
#>
[CmdletBinding()]
param([string]$PythonExecutable = '', [switch]$HealthyOnly, [switch]$CheckTableOnly, [switch]$CheckChildEnvironmentOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'HarnessOutput.ps1')
# This expected contract is independent of the runner's registry. Removing a route from that registry
# must fail the healthy fixture too, even though the remaining children all succeed.
$checks = @(
    @{ Name = 'test_source_ir_dispatch.py --check-anchors'; Relative = 'tests/test_source_ir_dispatch.py'; Args = @('--check-anchors'); Summary = 'SOURCE-IR ANCHORS PASS: 2 mutation anchors and 2 witness names'; New = $true },
    @{ Name = 'Test-AgentBrokerReleaseProvenanceRules.ps1'; Relative = 'tests/Test-AgentBrokerReleaseProvenanceRules.ps1'; Summary = 'PROVENANCE_RULES=55 checks passed; no SDK build; owned fixture removed'; New = $true },
    @{ Name = 'Test-AgentBrokerReleaseTestRules.ps1'; Relative = 'tests/Test-AgentBrokerReleaseTestRules.ps1'; Summary = 'AgentBroker release test rules: 3 passed.'; New = $true },
    @{ Name = 'Test-AgentBrokerFixtureReadiness.ps1'; Relative = 'tests/Test-AgentBrokerFixtureReadiness.ps1'; Summary = 'PASS: 3 fixture readiness checks; owned children and fixture files cleaned.'; New = $true },
    @{ Name = 'Test-ModulePublishCommit.ps1'; Relative = 'tests/Test-ModulePublishCommit.ps1'; Summary = 'SUMMARY: Test-ModulePublishCommit passed 1 checks.'; New = $true },
    @{ Name = 'Test-ModulePublishCommitCleanup.ps1'; Relative = 'tests/Test-ModulePublishCommitCleanup.ps1'; Summary = 'ModuleCommitCleanupChecks=1'; New = $true },
    @{ Name = 'Test-BuildSdkPin.ps1'; Relative = 'tests/Test-BuildSdkPin.ps1'; Summary = 'BuildSdkPinChecks=1'; New = $true },
    @{ Name = 'Test-ReleasePublicationRules.ps1'; Relative = 'tests/Test-ReleasePublicationRules.ps1'; CheckMutations = $true; Summary = 'ReleasePublicationMutations=drop-create-draft,publish-before-upload,allow-synthetic-side-branch,omit-ancestry-step,drop-current-tag-exclusion,accept-moved-tag,omit-final-tag-check'; New = $true },
    @{ Name = 'Test-ReleaseNotesRefresh.ps1'; Relative = 'tests/Test-ReleaseNotesRefresh.ps1'; Summary = 'ReleaseNotesChecks=1'; New = $true },
    @{ Name = 'Test-CatalogDeadChild.ps1'; Relative = 'tests/Test-CatalogDeadChild.ps1'; Summary = 'SUMMARY: Test-CatalogDeadChild passed 1 checks; owned children disposed.'; New = $true },
    @{ Name = 'Test-GrantClaudeLocalMcpReadiness.ps1'; Relative = 'tests/Test-GrantClaudeLocalMcpReadiness.ps1'; Summary = 'SUMMARY: Test-GrantClaudeLocalMcpReadiness passed 1 checks; no live policy, CLI or settings access.'; New = $true },
    @{ Name = 'Refresh-AgentBrokerStatus.ps1'; Relative = 'tools/agentbroker/Refresh-AgentBrokerStatus.ps1'; Summary = '{"SelfTestPassed":true,"Checks":1}'; SelfTest = $true; New = $true },
    @{ Name = 'Test-LocalAgentBrokerHealth.ps1'; Relative = 'tools/agentbroker/Test-LocalAgentBrokerHealth.ps1'; Summary = 'PublicMetadataChecks=1'; SelfTest = $true; New = $true },
    @{ Name = 'Test-CompletedWorkerBinaryCleanup.ps1'; Relative = 'tests/Test-CompletedWorkerBinaryCleanup.ps1'; Summary = '  "Result": "PASS",'; New = $true },
    @{ Name = 'Test-BacklogCriteriaSources.ps1'; Relative = 'tests/Test-BacklogCriteriaSources.ps1'; Summary = 'CriteriaSourceChecks=1'; New = $true },
    @{ Name = 'Test-CodexEditorProbePreparation.ps1'; Relative = 'tests/Test-CodexEditorProbePreparation.ps1'; Summary = 'PASS: 1 preparation checks; no GUI launched.'; New = $true },
    @{ Name = 'Test-OwnedTestTree.ps1'; Relative = 'tests/Test-OwnedTestTree.ps1'; Summary = 'OwnedTreeChecks=1'; New = $true },
    @{ Name = 'Test-GateDispatchContracts.ps1'; Relative = 'tests/Test-GateDispatchContracts.ps1'; Summary = 'GateDispatchChecks=1'; New = $true },
    @{ Name = 'Test-HostSelfTestAssertionFloors.ps1'; Relative = 'tests/Test-HostSelfTestAssertionFloors.ps1'; Summary = 'HostMarkerChecks=1'; New = $true },
    @{ Name = 'Test-StandaloneHarnessEnvironment.ps1'; Relative = 'tests/Test-StandaloneHarnessEnvironment.ps1'; Summary = 'StandaloneHarnessEnvironmentChecks=1'; New = $true },
    @{ Name = 'Test-SelfTestChildEnvironment.ps1'; Relative = 'tests/Test-SelfTestChildEnvironment.ps1'; Summary = 'SelfTestChildEnvironmentChecks=22; SkippedAliases=none'; New = $true },
    @{ Name = 'Test-HarnessOutputContracts.ps1'; Relative = 'tests/Test-HarnessOutputContracts.ps1'; Summary = 'HarnessOutputChecks=1'; New = $true },
    @{ Name = 'Install-LocalAgentBroker.ps1'; Relative = 'tools/agentbroker/Install-LocalAgentBroker.ps1'; Summary = 'PathPolicyChecks=1'; SelfTest = $true; New = $true },
    @{ Name = 'Grant-ClaudeLocalMcpAllowance.ps1'; Relative = 'tools/agentbroker/Grant-ClaudeLocalMcpAllowance.ps1'; Summary = '{"SelfTestPassed":true,"Checks":1,"LiveSettingsReadOrChanged":false,"FixtureCleaned":true}'; SelfTest = $true; New = $true },
    @{ Name = 'Inspect-ClaudeMcpPolicy.ps1'; Relative = 'tools/agentbroker/Inspect-ClaudeMcpPolicy.ps1'; Summary = '{"SelfTestPassed":true,"Checks":1,"LivePolicyRead":false}'; SelfTest = $true; New = $true },
    @{ Name = 'Inspect-ClaudeMcpEntry.mjs'; Relative = 'tools/agentbroker/Inspect-ClaudeMcpEntry.mjs'; Summary = '{"status":"self_test_passed","checks":1}'; SelfTest = $true; New = $true },
    @{ Name = 'Probe-IsolatedClaudeMcpSetup.mjs'; Relative = 'tools/agentbroker/Probe-IsolatedClaudeMcpSetup.mjs'; Summary = '{"status":"self_test_passed","checks":1,"fixtureRemoved":true,"publicFilesOpened":false,"cliLaunched":false}'; SelfTest = $true; New = $true },
    @{ Name = 'Test-InstallerMsiCallerSafety.ps1'; Relative = 'tests/Test-InstallerMsiCallerSafety.ps1'; Summary = ''; New = $false },
    @{ Name = 'Test-InstallerNativeCheckTimeout.ps1'; Relative = 'tests/Test-InstallerNativeCheckTimeout.ps1'; Summary = ''; New = $false },
    @{ Name = 'Test-InstallerPathSafety.ps1'; Relative = 'tests/Test-InstallerPathSafety.ps1'; Summary = ''; New = $false },
    @{ Name = 'Test-InstallerMsiLogObservation.ps1'; Relative = 'tests/Test-InstallerMsiLogObservation.ps1'; Summary = ''; New = $false },
    @{ Name = 'Test-TrayIconRecords.ps1'; Relative = 'tests/Test-TrayIconRecords.ps1'; Summary = ''; New = $false },
    @{ Name = 'Test-PublicCommitPrivacy.ps1'; Relative = 'tests/Test-PublicCommitPrivacy.ps1'; Summary = 'Public privacy self-test passed: 1 cases (synthetic).'; SelfTest = $true; New = $true },
    @{ Name = 'Inspect-CodexMcpExposure.ps1'; Relative = 'tools/agentbroker/Inspect-CodexMcpExposure.ps1'; Summary = 'PASS: 1 exposure classification controls; no client or endpoint invoked.'; SelfTest = $true; New = $true },
    @{ Name = 'Invoke-MutationShards.ps1'; Relative = 'tools/agentbroker/Invoke-MutationShards.ps1'; Summary = 'SelfTestChecks=1'; SelfTest = $true; New = $true },
    @{ Name = 'Test-MutationShardRemainder.ps1'; Relative = 'tests/Test-MutationShardRemainder.ps1'; Summary = 'RemainderSyntheticChecks=1'; New = $true },
    @{ Name = 'Test-MutationTempBudget.ps1'; Relative = 'tests/Test-MutationTempBudget.ps1'; Summary = 'Checks=1'; New = $true },
    @{ Name = 'Test-IsolatedDotnetEnvironment.ps1'; Relative = 'tests/Test-IsolatedDotnetEnvironment.ps1'; Summary = '{"Result":"PASS","Checks":1,"Synthetic":true}'; New = $true },
    @{ Name = 'Test-OfflineScriptCheckDispatch.ps1'; Relative = 'tests/Test-OfflineScriptCheckDispatch.ps1'; Summary = 'OfflineDispatchChecks=1'; New = $true },
    @{ Name = 'run_installer_shutdown_mutations.py --self-test'; Relative = 'tests/run_installer_shutdown_mutations.py'; Summary = 'PASS 1 restoration cases (synthetic)'; SelfTest = $true; New = $true },
    @{ Name = 'Test-MutationHarnessRestoration.py'; Relative = 'tests/Test-MutationHarnessRestoration.py'; Summary = 'MutationRestorationChecks=1'; New = $true },
    @{ Name = 'run_mutation_capture_checks.py'; Relative = 'tests/run_mutation_capture_checks.py'; Summary = 'MutationCaptureChecks=1; Failures=0; Errors=0; Skipped=0'; Args = @('--skip-pin-diagnostics'); New = $true },
    @{ Name = 'mutate-selftest-guards.py --check-patterns'; Relative = 'tests/mutate-selftest-guards.py'; Summary = '1 cases, 0 not matching exactly once.'; Args = @('--check-patterns'); New = $true },
    @{ Name = 'mutate-hardening-guards.py --check-patterns'; Relative = 'tests/mutate-hardening-guards.py'; Summary = '1 cases, 0 not matching exactly once.'; Args = @('--check-patterns'); New = $true },
    @{ Name = 'mutate-offline-scripts.py --check-patterns'; Relative = 'tests/mutate-offline-scripts.py'; Summary = '1 cases, 0 not matching exactly once.'; Args = @('--check-patterns'); New = $true },
    @{ Name = 'run_agentbroker_fixture_key_mutations.py --check'; Relative = 'tests/run_agentbroker_fixture_key_mutations.py'; Summary = '1 witnesses, 0 stale'; Args = @('--check'); New = $true },
    @{ Name = 'run_agentbroker_hygiene_mutations.py --check'; Relative = 'tests/run_agentbroker_hygiene_mutations.py'; Summary = '1 witnesses, 0 stale'; Args = @('--check'); New = $true },
    @{ Name = 'run_codex_tolerant_note_mutations.py --check-anchors'; Relative = 'tests/run_codex_tolerant_note_mutations.py'; Summary = '1 witnesses, 0 stale'; Args = @('--check-anchors'); New = $true },
    @{ Name = 'run_agentbroker_pin_diagnostic_mutations.py --check'; Relative = 'tests/run_agentbroker_pin_diagnostic_mutations.py'; Summary = '1 witnesses, 0 stale'; Args = @('--check'); New = $true },
    @{ Name = 'test_pin_diagnostic_harness.py'; Relative = 'tests/test_pin_diagnostic_harness.py'; Summary = 'PASS PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE'; New = $true },
    @{ Name = 'test_shimeji_parity_policy.py --check'; Relative = 'tests/test_shimeji_parity_policy.py'; Summary = 'RESULT=PASS'; Args = @('--check'); New = $true },
    # The corpus and parity fixtures use their own checks. The parity pack generator probes Pillow in the real interpreter.
    @{ Name = 'build-corpus.sh --check'; Relative = 'src/Fortunes/build-corpus.sh'; Summary = ''; New = $false },
    @{ Name = 'Shimeji parity comparer --self-test'; Relative = 'tools/ShimejiParity/comparer/compare.py'; Summary = 'SELF-TEST PASS'; SelfTest = $true; New = $false },
    @{ Name = 'Shimeji parity pack generator --self-test'; Relative = 'tools/ShimejiParity/scenarios/make_packs.py'; Summary = 'MAKE-PACKS SELF-TEST PASS'; SelfTest = $true; New = $false },
    @{ Name = 'mutate-agentflow.py --check-patterns'; Relative = 'tests/mutate-agentflow.py'; Summary = '1 cases, 0 not matching exactly once.'; Args = @('--check-patterns'); New = $true },
    @{ Name = 'mutate-diagnostics.py --check-patterns'; Relative = 'tests/mutate-diagnostics.py'; Summary = '1 cases, 0 not matching exactly once.'; Args = @('--check-patterns'); New = $true },
    @{ Name = 'run_codex_tolerant_note_mutations.py --self-test'; Relative = 'tests/run_codex_tolerant_note_mutations.py'; Summary = '  "result": "PASS",'; SelfTest = $true; New = $true },
    @{ Name = 'test_shimeji_parity_scripts.py --only=offline-runner'; Relative = 'tests/test_shimeji_parity_scripts.py'; Summary = 'SHIMEJI PARITY SCRIPT CHECKS PASS; tracked source unchanged'; Args = @('--only=offline-runner'); New = $true },
    @{ Name = 'Test-IsolatedMsiApiLogging.ps1'; Relative = 'tests/Test-IsolatedMsiApiLogging.ps1'; Summary = 'PASS: 1 in-memory MSI API logging checks; no MSI, registry, process, GUI, configuration or protected fixture access.'; New = $true },
    @{ Name = 'Test-IsolatedMsiApiLoggingCase.ps1'; Relative = 'tests/Test-IsolatedMsiApiLoggingCase.ps1'; Summary = 'PASS: 1 in-memory orchestration checks; no install, process, MSI, registry, GUI, configuration or protected fixtures accessed.'; New = $true }
)
# Compare the checked-child registrations with their independent fixture rows before starting
# children. The full test also exercises the older checks that launch without Invoke-CheckedChild.
$parseErrors = $null
$runnerAst = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'Invoke-OfflineScriptChecks.ps1'), [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count) { throw $parseErrors[0].Message }
$registered = @(foreach ($call in $runnerAst.FindAll({
    param($node)
    $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -ceq 'Invoke-CheckedChild'
}, $true)) {
    $name = $call.CommandElements[1]
    if ($name -is [Management.Automation.Language.StringConstantExpressionAst]) { $name.Value; continue }
    # Expand the table consumed by this call's foreach, including each Python script's mode.
    $loop = $call.Parent
    while ($null -ne $loop -and $loop -isnot [Management.Automation.Language.ForEachStatementAst]) { $loop = $loop.Parent }
    if ($null -eq $loop) { throw ('Unknown checked-child registration: ' + $call.Extent.Text) }
    $tableName = $loop.Condition.Extent.Text
    $table = @($runnerAst.FindAll({
        param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -ceq $tableName
    }, $true))
    if ($table.Count -ne 1) { throw ('Expected one checked-child registration table: ' + $tableName) }
    if ($tableName -ceq '$powerShellChecks' -and $name.Extent.Text -ceq '$check.Name') {
        foreach ($row in $table[0].Right.FindAll({ param($node) $node -is [Management.Automation.Language.HashtableAst] }, $true)) {
            foreach ($pair in $row.KeyValuePairs) {
                if ($pair.Item1.Value -ceq 'Name') { $pair.Item2.PipelineElements[0].Expression.SafeGetValue() }
            }
        }
    } elseif ($tableName -ceq '$mutationPython' -and $name.Extent.Text -ceq '$label') {
        foreach ($row in $table[0].Right.Expression.SafeGetValue()) { $row[0] + ' ' + $row[1] }
    } else { throw ('Unknown checked-child registration: ' + $call.Extent.Text) }
})
$expected = @($checks | Where-Object { $_.New } | ForEach-Object { $_.Name })
$differences = @(Compare-Object -ReferenceObject $registered -DifferenceObject $expected -CaseSensitive)
if ($differences.Count) {
    $details = foreach ($difference in $differences) {
        if ($difference.SideIndicator -eq '<=') { 'missing fixture: ' + $difference.InputObject }
        else { 'unregistered fixture: ' + $difference.InputObject }
    }
    throw ('Offline dispatch table mismatch: ' + ($details -join ', '))
}
if ($CheckTableOnly) {
    Write-Output "OfflineDispatchTableRoutes=$($registered.Count)"
    return
}

# Exercise the actual checked-child loop and its one environment row. Only the child producing
# stdout is substituted, so these floor and skip cases can run without starting the other checks.
& {
    foreach ($functionName in 'Test-ChildEnvironmentSummary', 'Invoke-CheckedChild') {
        $definition = $runnerAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $functionName }, $true)
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    $row = $runnerAst.Find({ param($n) $n -is [Management.Automation.Language.HashtableAst] -and
        $n.Extent.Text -match "Name\s*=\s*'Test-SelfTestChildEnvironment\.ps1'" }, $true)
    # A projected scriptblock has no file of its own. Use the actual runner's directory for its path.
    $sourceTests = [IO.Path]::GetDirectoryName($runnerAst.Extent.File)
    $powerShellChecks = @(& ([scriptblock]::Create($row.Extent.Text.Replace('$PSScriptRoot', '$sourceTests'))))
    $loop = $runnerAst.Find({ param($n) $n -is [Management.Automation.Language.ForEachStatementAst] -and
        $n.Condition.Extent.Text -ceq '$powerShellChecks' }, $true)
    $dispatch = [scriptblock]::Create($loop.Extent.Text)
    $pwshPath = 'Write-EnvironmentFixture'
    function Write-EnvironmentFixture {
        if ($args[-1] -cne $powerShellChecks[0].Path) { throw 'Wrong environment fixture child path.' }
        $global:LASTEXITCODE = 0
        $lines
    }
    function Assert-EnvironmentDispatch([string]$Case, [string[]]$Lines, [bool]$ShouldPass) {
        $script:ran = 0
        $script:failures = [Collections.Generic.List[string]]::new()
        $signals = @(. $dispatch 6>$null)
        $expectedSignal = 'OFFLINE-SUMMARY-MISSING:Test-SelfTestChildEnvironment.ps1'
        $valid = if ($ShouldPass) { $script:failures.Count -eq 0 -and $signals.Count -eq 0 }
                 else { $script:failures.Count -eq 1 -and $signals.Count -eq 1 -and $signals[0] -ceq $expectedSignal }
        if ($script:ran -ne 1 -or -not $valid) { throw "Child environment dispatch summary contract failed: $Case." }
    }
    $aliases = '8.3 directory alias', 'directory symbolic link', 'substituted drive'
    for ($mask = 0; $mask -lt 8; $mask++) {
        $skipped = @(for ($i = 0; $i -lt $aliases.Count; $i++) {
            if ($mask -band (1 -shl $i)) { $aliases[$i] }
        })
        $reasons = @($skipped | ForEach-Object { "SKIP: ${_}: fixture capability unavailable." })
        $names = if ($skipped.Count) { $skipped -join ',' } else { 'none' }
        $floor = 22 - $skipped.Count
        Assert-EnvironmentDispatch "earned floor, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$floor; SkippedAliases=$names") $true
        Assert-EnvironmentDispatch "additional check, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$($floor + 1); SkippedAliases=$names") $true
        Assert-EnvironmentDispatch "one missing check, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$($floor - 1); SkippedAliases=$names") $false
    }
    $oneSkipped = 'SelfTestChildEnvironmentChecks=21; SkippedAliases=substituted drive'
    $oneReason = 'SKIP: substituted drive: fixture capability unavailable.'
    Assert-EnvironmentDispatch 'skip without its reason' @($oneSkipped) $false
    Assert-EnvironmentDispatch 'wrong reported alias' @('SKIP: directory symbolic link: unavailable.', $oneSkipped) $false
    Assert-EnvironmentDispatch 'unknown alias' @('SKIP: other: unavailable.', 'SelfTestChildEnvironmentChecks=21; SkippedAliases=other') $false
    Assert-EnvironmentDispatch 'duplicate alias' @($oneReason, $oneReason, 'SelfTestChildEnvironmentChecks=20; SkippedAliases=substituted drive,substituted drive') $false
    Assert-EnvironmentDispatch 'ambiguous summary' @($oneReason, $oneSkipped, $oneSkipped) $false
    $healthy = 'SelfTestChildEnvironmentChecks=22; SkippedAliases=none'
    Assert-EnvironmentDispatch 'valid plus malformed equals summary' @($healthy, 'SelfTestChildEnvironmentChecks=broken') $false
    Assert-EnvironmentDispatch 'valid plus colon-delimited summary' @($healthy, 'SelfTestChildEnvironmentChecks:22') $false
    Assert-EnvironmentDispatch 'valid plus bare summary stem' @($healthy, 'SelfTestChildEnvironmentChecks') $false
    Assert-EnvironmentDispatch 'old one-check summary' @('SelfTestChildEnvironmentChecks=1') $false
}
if ($CheckChildEnvironmentOnly) {
    Write-Output 'PASS: child environment dispatch summary contract.'
    return
}
$pwsh = @(Get-Command -Name 'pwsh' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
if ($null -eq $pwsh) { throw 'Dispatch fixtures require PowerShell 7.' }
$runnerShell = if ($PSVersionTable.PSEdition -eq 'Desktop') { Join-Path $PSHOME 'powershell.exe' } else { $pwsh.Source }
if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $PythonExecutable = [Environment]::GetEnvironmentVariable('TOOLBOX_PYTHON', 'Process')
    if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
        $python = @(Get-Command -Name 'python' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
        if ($null -eq $python) { throw 'Dispatch fixtures require Python 3.10 or newer.' }
        $PythonExecutable = $python.Source
    }
}

$scratchBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$scratch = Join-Path $scratchBase ('offline-dispatch-' + [guid]::NewGuid().ToString('N'))
$utf8 = New-Object Text.UTF8Encoding($false)
$oldFailure = [Environment]::GetEnvironmentVariable('OFFLINE_DISPATCH_FAILURE', 'Process')
$oldSilent = [Environment]::GetEnvironmentVariable('OFFLINE_DISPATCH_SILENT', 'Process')
$count = 0
try {
    Invoke-CheckedHarnessScript -Path (Join-Path $PSScriptRoot 'Test-OfflineDispatchExitCodes.ps1') -SummaryName 'OfflineDispatchExitCodeChecks'
    $count++

    # The criteria suite deliberately runs a failing child last. A caller forwarding
    # LASTEXITCODE must receive the suite's own verdict after all assertions pass.
    $criteriaPath = Join-Path $PSScriptRoot 'Test-BacklogCriteriaSources.ps1'
    $criteriaOutput = @(& $pwsh.Source -NoProfile -Command {
        param($path)
        & $path
        exit $LASTEXITCODE
    } -Args $criteriaPath)
    $criteriaExit = $LASTEXITCODE
    if ($criteriaExit -ne 0 -or @($criteriaOutput -cmatch '^CriteriaSourceChecks=[1-9][0-9]*$').Count -ne 1) {
        throw "Test-BacklogCriteriaSources.ps1 wrapper failed (exit $criteriaExit); expected one passing summary."
    }
    $count++
    Write-Output 'PASS dispatch fixture: criteria wrapper forwards the suite exit code'

    [void][IO.Directory]::CreateDirectory((Join-Path $scratch 'tests'))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-OfflineScriptChecks.ps1') -Destination (Join-Path $scratch 'tests/Invoke-OfflineScriptChecks.ps1')
    # Capture the thrown message before either shell's error view wraps it at the console width.
    $fixtureRunner = Join-Path $scratch 'tests/Run-DispatchFixture.ps1'
    [IO.File]::WriteAllText($fixtureRunner, @'
param([string]$PythonExecutable)
try {
    & (Join-Path $PSScriptRoot 'Invoke-OfflineScriptChecks.ps1') -PythonExecutable $PythonExecutable
    if (-not $?) { exit $LASTEXITCODE }
} catch {
    Write-Output ('DISPATCH-FAILURE:' + $_.Exception.Message)
    exit 1
}
'@, $utf8)
    foreach ($check in $checks) {
        $path = Join-Path $scratch $check.Relative
        # Python rows match their full Args list. PowerShell rows bind and verify their named switches below.
        if ($check.ContainsKey('Args') -and -not $path.EndsWith('.py', [StringComparison]::Ordinal)) {
            throw ('Args is supported for Python checks only: ' + $check.Name)
        }
        [void][IO.Directory]::CreateDirectory((Split-Path $path -Parent))
        $requiresSelfTest = $check.ContainsKey('SelfTest') -and $check.SelfTest
        if ($path.EndsWith('.py', [StringComparison]::Ordinal)) {
            # A Python script may have more than one offline command. Match the complete argument list for each.
            if ([IO.File]::Exists($path)) { continue }
            $routes = @(foreach ($row in $checks) {
                if ($row.Relative -cne $check.Relative) { continue }
                $arguments = @()
                if ($row.ContainsKey('Args')) { $arguments = @($row.Args) }
                elseif ($row.ContainsKey('SelfTest') -and $row.SelfTest) { $arguments = @('--self-test') }
                @{ name = $row.Name; args = $arguments; summary = $row.Summary }
            })
            $stub = @'
import os, sys
routes = ROUTES
matching = [row for row in routes if row["args"] == sys.argv[1:]]
if len(matching) != 1:
    raise SystemExit(23)
name = matching[0]["name"]
print("DISPATCH-WITNESS:" + name, flush=True)
if os.environ.get("OFFLINE_DISPATCH_FAILURE") == name:
    raise SystemExit(17)
if os.environ.get("OFFLINE_DISPATCH_SILENT") != name:
    print(matching[0]["summary"])
'@
            $stub = $stub.Replace('ROUTES', (ConvertTo-Json -InputObject $routes -Depth 4 -Compress))
        }
        elseif ($path.EndsWith('.mjs', [StringComparison]::Ordinal)) {
            $stub = @'
const name = NAME;
if (JSON.stringify(process.argv.slice(2)) !== '["--self-test"]') process.exit(23);
console.log('DISPATCH-WITNESS:' + name);
if (process.env.OFFLINE_DISPATCH_FAILURE === name) process.exit(17);
if (process.env.OFFLINE_DISPATCH_SILENT !== name) console.log(SUMMARY);
'@
            $stub = $stub.Replace('NAME', ($check.Name | ConvertTo-Json -Compress)).Replace('SUMMARY', ($check.Summary | ConvertTo-Json -Compress))
        }
        elseif ($path.EndsWith('.sh', [StringComparison]::Ordinal)) {
            # build-corpus.sh: the runner starts it in Git Bash with --check, so the PowerShell stub below cannot stand in.
            # It carries no Args key (refused above), so it compares its one argument itself. LF only: bash would read a
            # carriage return as part of the word before it.
            $stub = @'
name='NAME'
if [ "$#" -ne 1 ] || [ "$1" != "--check" ]; then exit 23; fi
echo "DISPATCH-WITNESS:$name"
if [ "${OFFLINE_DISPATCH_FAILURE:-}" = "$name" ]; then exit 17; fi
if [ "${OFFLINE_DISPATCH_SILENT:-}" != "$name" ]; then echo 'SUMMARY'; fi
'@
            $stub = $stub.Replace('NAME', $check.Name).Replace('SUMMARY', $check.Summary).Replace("`r`n", "`n")
        }
        else {
            $stub = @'
[CmdletBinding()]
param([switch]$SelfTest, [switch]$CheckMutations, [string]$PythonExecutable = '')
$name = 'NAME'
if ($SelfTest.IsPresent -ne EXPECT_SELF_TEST) { throw 'fixture_arguments_wrong' }
if ($CheckMutations.IsPresent -ne EXPECT_CHECK_MUTATIONS) { throw 'fixture_check_mutations_wrong' }
Write-Output ('DISPATCH-WITNESS:' + $name)
if ([Environment]::GetEnvironmentVariable('OFFLINE_DISPATCH_FAILURE', 'Process') -ceq $name) { throw 'dispatch_synthetic_failure' }
if ([Environment]::GetEnvironmentVariable('OFFLINE_DISPATCH_SILENT', 'Process') -cne $name) { Write-Output 'SUMMARY' }
'@
            $stub = $stub.Replace('NAME', $check.Name).Replace('SUMMARY', $check.Summary).Replace('EXPECT_SELF_TEST', $(if ($requiresSelfTest) { '$true' } else { '$false' }))
            $expectCheckMutations = $check.ContainsKey('CheckMutations') -and $check.CheckMutations
            $stub = $stub.Replace('EXPECT_CHECK_MUTATIONS', $(if ($expectCheckMutations) { '$true' } else { '$false' }))
        }
        [IO.File]::WriteAllText($path, $stub, $utf8)
    }

    $scenarios = @(@{ Name = 'healthy'; Failure = ''; Silent = '' })
    foreach ($check in $checks) {
        if ($check.New) {
            $scenarios += @{ Name = $check.Name; Failure = $check.Name; Silent = '' }
            $scenarios += @{ Name = ('missing summary: ' + $check.Name); Failure = ''; Silent = $check.Name }
        }
    }
    if ($HealthyOnly) { $scenarios = @($scenarios[0]) }
    foreach ($scenario in $scenarios) {
        [Environment]::SetEnvironmentVariable('OFFLINE_DISPATCH_FAILURE', $scenario.Failure, 'Process')
        [Environment]::SetEnvironmentVariable('OFFLINE_DISPATCH_SILENT', $scenario.Silent, 'Process')
        $savedPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $output = @(& $runnerShell -NoProfile -File $fixtureRunner -PythonExecutable $PythonExecutable 2>&1)
            $code = $LASTEXITCODE
        }
        finally { $ErrorActionPreference = $savedPreference }
        $text = ($output | ForEach-Object { "$_" }) -join "`n"
        foreach ($check in $checks) {
            if (@($output | Where-Object { "$_" -ceq ('DISPATCH-WITNESS:' + $check.Name) }).Count -ne 1) {
                throw ('Dispatch fixture did not run exactly once: ' + $check.Name + ' in ' + $scenario.Name)
            }
        }
        if ($scenario.Name -ceq 'healthy') {
            if ($code -ne 0 -or -not $text.Contains("PASS: $($checks.Count) offline script checks")) {
                throw ('Healthy dispatch fixture failed: ' + $text)
            }
        }
        else {
            $target = if ($scenario.Silent) { $scenario.Silent } else { $scenario.Failure }
            $failurePrefix = "DISPATCH-FAILURE:1 of $($checks.Count) offline script check(s) failed: " + $target
            $namedFailures = @($output | Where-Object {
                ([string]$_).StartsWith($failurePrefix + ': ', [StringComparison]::Ordinal) -or
                    ([string]$_).StartsWith($failurePrefix + ' (exit ', [StringComparison]::Ordinal)
            })
            if ($code -eq 0 -or $namedFailures.Count -ne 1) {
                throw ('Dispatch failure did not name exactly its one check: ' + $target)
            }
            if ($scenario.Silent) {
                $signals = @($output | Where-Object { "$_" -cmatch '^OFFLINE-SUMMARY-MISSING:' })
                if ($signals.Count -ne 1 -or "$($signals[0])" -cne ('OFFLINE-SUMMARY-MISSING:' + $target)) {
                    throw ('Summary-missing signal did not name exactly its check: ' + $target)
                }
            }
        }
        if (-not $scenario.Silent -and @($output | Where-Object { "$_" -cmatch '^OFFLINE-SUMMARY-MISSING:' }).Count -ne 0) {
            throw ('Unexpected summary-missing signal: ' + $scenario.Name)
        }
        $count++
        Write-Output ('PASS dispatch fixture: ' + $scenario.Name)
    }
}
finally {
    # A caller without them gets them back absent, not empty (pwsh sets '' for $null; N-tools-pwsh-null-env-restore-01).
    if ($null -eq $oldFailure) { Remove-Item -LiteralPath 'Env:OFFLINE_DISPATCH_FAILURE' -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable('OFFLINE_DISPATCH_FAILURE', $oldFailure, 'Process') }
    if ($null -eq $oldSilent) { Remove-Item -LiteralPath 'Env:OFFLINE_DISPATCH_SILENT' -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable('OFFLINE_DISPATCH_SILENT', $oldSilent, 'Process') }
    $resolved = [IO.Path]::GetFullPath($scratch)
    if (-not $resolved.StartsWith(($scratchBase.TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolved) -cnotmatch '^offline-dispatch-[0-9a-f]{32}$') { throw 'Dispatch fixture cleanup boundary invalid.' }
    if ([IO.Directory]::Exists($resolved)) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
Write-Output "OfflineDispatchChecks=$count"
exit 0
