#requires -Version 5
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'HarnessOutput.ps1')
$checks = 0
function Check([bool]$Value, [string]$Name) {
    if (-not $Value) { throw ('HarnessOutput.ps1: ' + $Name) }
    $script:checks++
}
function Refuses([scriptblock]$Action, [string]$Name) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $_.Exception.Message.Contains('HarnessOutput.ps1:') }
    Check $failed $Name
}
$pattern = '^RESULT=PASS assertions=([1-9][0-9]*)$'
Check ((Assert-HarnessSummary @('RESULT=PASS assertions=40') 'synthetic' $pattern 40) -eq 40) 'HARNESS_FLOOR_BOUNDARY'
Check ((Assert-HarnessSummary @('RESULT=PASS assertions=41') 'synthetic' $pattern 40) -eq 41) 'HARNESS_INVENTORY_CAN_GROW'
Refuses { Assert-HarnessSummary @('RESULT=PASS assertions=39') 'synthetic' $pattern 40 } 'HARNESS_REGISTRATION_LOSS_REFUSED'
Refuses { Assert-HarnessSummary @('RESULT=PASS assertions=0') 'synthetic' $pattern 40 } 'HARNESS_ZERO_REFUSED'
Refuses { Assert-HarnessSummary @('RESULT=PASS assertions=40','RESULT=PASS assertions=40') 'synthetic' $pattern 40 } 'HARNESS_DUPLICATE_REFUSED'
Refuses { Assert-HarnessSummary @('PASS: unrelated') 'synthetic' $pattern 40 } 'HARNESS_SUMMARY_REQUIRED'
foreach ($line in @('FAIL: synthetic','RESULT=FAIL','SKIP: synthetic')) {
    Refuses { Assert-HarnessSummary @('RESULT=PASS assertions=40',$line) 'synthetic' $pattern 40 } 'HARNESS_FAILURE_OR_SKIP_REFUSED'
}
$marker = 'WORKER_EXISTING_SUITE_ASSERTIONS=40'
$linked = 'PASS: AMENDMENT_ROLLBACK_RESUMES_ONCE_WITH_LINK'
Check ((Assert-AmendmentRollbackSummary @($linked, 'RESULT=PASS assertions=5')) -eq 5) 'RELEASED_ROLLBACK_SUMMARY'
Refuses { Assert-AmendmentRollbackSummary @('RESULT=PASS assertions=5') } 'RELEASED_ROLLBACK_LINK_WITNESS_REQUIRED'
Refuses { Assert-AmendmentRollbackSummary @($linked, 'RESULT=PASS assertions=4') } 'RELEASED_ROLLBACK_FLOOR_REQUIRED'
Assert-WorkerExistingSuiteCount @('PASS: other', $marker, 'RESULT=PASS assertions=41') 40
$checks++
Refuses { Assert-WorkerExistingSuiteCount @('RESULT=PASS assertions=40') 40 } 'WORKER_EXISTING_MARKER_REQUIRED'
Refuses { Assert-WorkerExistingSuiteCount @($marker, $marker) 40 } 'WORKER_EXISTING_DUPLICATE_REFUSED'
Refuses { Assert-WorkerExistingSuiteCount @($marker, 'WORKER_EXISTING_SUITE_ASSERTIONS=invalid') 40 } 'WORKER_EXISTING_MALFORMED_DUPLICATE_REFUSED'
Refuses { Assert-WorkerExistingSuiteCount @('WORKER_EXISTING_SUITE_ASSERTIONS=41') 40 } 'WORKER_EXISTING_STALE_PIN_REFUSED'
Refuses { Assert-WorkerExistingSuiteCount @($marker) 40.1 } 'WORKER_EXISTING_PIN_INTEGER_REQUIRED'
$hostOnly = @('PASS: module loaded','PASS: registrations disposed','RESULT=PASS')
Check ((Get-ModuleAssertionCount $hostOnly 'agentbroker') -eq 0) 'MODULE_HOST_ASSERTIONS_DO_NOT_COUNT'
Check ((Get-ModuleAssertionCount ($hostOnly + '  [other] PASS: different module') 'agentbroker') -eq 0) 'MODULE_FOREIGN_ASSERTIONS_DO_NOT_COUNT'
Check ((Get-ModuleAssertionCount ($hostOnly + '  [agentbroker] PASS: actual module assertion') 'agentbroker') -eq 1) 'MODULE_OWN_ASSERTIONS_COUNT'
Check ((Get-ModuleAssertionCount @('[agentbroker] FAIL: defect','[agentbroker] SKIP: gap') 'agentbroker') -eq 0) 'MODULE_FAILURES_DO_NOT_COUNT'
Check ((Assert-CoreRegressionSummary @('PASS: 149 DesktopAICompanion core regression groups.')) -eq 149) 'CORE_INVENTORY_BOUNDARY'
Refuses { Assert-CoreRegressionSummary @('PASS: 148 DesktopAICompanion core regression groups.') } 'CORE_REGISTRATION_LOSS_REFUSED'
$brokerScript = Join-Path $PSScriptRoot 'Test-AgentBroker.ps1'
$tokens = $null; $errors = $null
$syntax = [Management.Automation.Language.Parser]::ParseFile($brokerScript, [ref]$tokens, [ref]$errors)
$floorNodes = @($syntax.FindAll({ param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and $node.Left.VariablePath.UserPath -ceq 'assertionFloors' }, $true))
Check ($errors.Count -eq 0 -and $floorNodes.Count -eq 1) 'BROKER_FLOORS_HAVE_ONE_AUTHORITY'
$tables = @($floorNodes[0].Right.FindAll({ param($node) $node -is [Management.Automation.Language.HashtableAst] }, $true))
$assertionFloors = $tables[0].SafeGetValue()
Check ($assertionFloors.Count -eq 7 -and $assertionFloors.Core -eq 839 -and $assertionFloors.Relay -eq 40 -and
    $assertionFloors.Claude -eq 212 -and $assertionFloors.Desktop -eq 606 -and $assertionFloors.Adapter -eq 84 -and
    $assertionFloors.Network -eq 426 -and $assertionFloors.Worker -eq 2845) 'BROKER_FINAL_INVENTORY_FLOORS'
$calls = @($syntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    @($node.Right.FindAll({ param($inner) $inner -is [Management.Automation.Language.CommandAst] -and
        $inner.GetCommandName() -ceq 'Assert-HarnessSummary' }, $true)).Count -eq 1
}, $true))
Check ($calls.Count -eq 1 -and $calls[0].Parent.Parent -is [Management.Automation.Language.TryStatementAst]) 'BROKER_DIRECT_SUMMARY_GUARD_REQUIRED'
# Exercise the actual public caller for both measured inventories; retained old counts are rejection inputs.
foreach ($harness in @(
    [pscustomobject]@{ Name='Core'; Summary='^AgentBroker core smoke and regression: ([1-9][0-9]*) assertions passed\.$'; PreviousActual=488; Previous104=517 },
    [pscustomobject]@{ Name='Worker'; Summary='^RESULT=PASS assertions=([1-9][0-9]*)$'; PreviousActual=1624; Previous104=2021 }
)) {
    $floor = [int]$assertionFloors[$harness.Name]
    foreach ($count in @($floor,($floor + 1))) {
        if ($harness.Name -ceq 'Core') { $output = @("AgentBroker core smoke and regression: $count assertions passed.") }
        else { $output = @("RESULT=PASS assertions=$count") }
        $assertions = 0
        . ([scriptblock]::Create($calls[0].Extent.Text))
        Check ($assertions -eq $count) ('BROKER_ACTUAL_' + $harness.Name.ToUpperInvariant() + '_ACCEPTS_' + $count)
    }
    foreach ($count in @(($floor - 1),$harness.PreviousActual,$harness.Previous104)) {
        Check ($count -lt $floor) ('BROKER_' + $harness.Name.ToUpperInvariant() + '_OLD_OUTPUT_BELOW_FINAL_FLOOR')
        if ($harness.Name -ceq 'Core') { $output = @("AgentBroker core smoke and regression: $count assertions passed.") }
        else { $output = @("RESULT=PASS assertions=$count") }
        $assertions = 0
        $failure = ''
        try { . ([scriptblock]::Create($calls[0].Extent.Text)) } catch { $failure = $_.Exception.Message }
        $expected = 'HarnessOutput.ps1: ' + $harness.Name + ' assertion inventory fell below its recorded floor (' + $count + ' < ' + $floor + ').'
        Check ($failure -ceq $expected) ('BROKER_ACTUAL_' + $harness.Name.ToUpperInvariant() + '_REFUSES_' + $count)
    }
}
$moduleScript = Join-Path $PSScriptRoot 'Test-ModuleSelfTests.ps1'
$moduleSyntax = [Management.Automation.Language.Parser]::ParseFile($moduleScript, [ref]$tokens, [ref]$errors)
$moduleCalls = @($moduleSyntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
    $node.Left.VariablePath.UserPath -ceq 'assertions' -and $node.Right.Extent.Text.Contains('$r.Lines')
}, $true))
Check ($errors.Count -eq 0 -and $moduleCalls.Count -eq 1) 'MODULE_ACTUAL_COUNTER_HAS_ONE_AUTHORITY'
$r = [pscustomobject]@{ Lines = @('PASS: host convention','[other] PASS: foreign assertion','RESULT=PASS') }
$id = 'agentbroker'
$minimum = 0
$assertions = -1
. ([scriptblock]::Create($moduleCalls[0].Extent.Text))
Check ($assertions -eq 0) 'MODULE_ACTUAL_CALLER_EXCLUDES_HOST_AND_FOREIGN_ASSERTIONS'
$gateSyntax = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'run-gate.ps1'), [ref]$tokens, [ref]$errors)
$coreCalls = @($gateSyntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    @($node.Right.FindAll({ param($inner) $inner -is [Management.Automation.Language.CommandAst] -and
        $inner.GetCommandName() -ceq 'Assert-CoreRegressionSummary' }, $true)).Count -eq 1
}, $true))
Check ($errors.Count -eq 0 -and $coreCalls.Count -eq 1 -and
    $coreCalls[0].Parent.Parent -is [Management.Automation.Language.TryStatementAst]) 'CORE_GATE_DIRECT_GUARD_REQUIRED'
$coreOutput = @('PASS: 148 DesktopAICompanion core regression groups.')
Refuses { . ([scriptblock]::Create($coreCalls[0].Extent.Text)) } 'CORE_GATE_ACTUAL_CALLER_REFUSES_REGISTRATION_LOSS'
# Parse the actual workflow run block without executing its builds or product tests.
$workflow = [IO.File]::ReadAllText((Join-Path (Split-Path $PSScriptRoot -Parent) '.github\workflows\build.yml'))
$block = [regex]::Match($workflow, '(?ms)^      - name: Build and run core regression tests\r?\n.*?        run: \|\r?\n(?<body>(?:          [^\r\n]*\r?\n|\r?\n)+)')
$ciSyntax = [Management.Automation.Language.Parser]::ParseInput($block.Groups['body'].Value, [ref]$tokens, [ref]$errors)
$ciCalls = @($ciSyntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
    @($node.Right.FindAll({ param($inner) $inner -is [Management.Automation.Language.CommandAst] -and
        $inner.GetCommandName() -ceq 'Assert-CoreRegressionSummary' }, $true)).Count -eq 1
}, $true))
Check ($block.Success -and $errors.Count -eq 0 -and $ciCalls.Count -eq 1 -and
    $ciCalls[0].Parent -is [Management.Automation.Language.NamedBlockAst]) 'CORE_CI_DIRECT_GUARD_REQUIRED'
Refuses { . ([scriptblock]::Create($ciCalls[0].Extent.Text)) } 'CORE_CI_ACTUAL_CALLER_REFUSES_REGISTRATION_LOSS'
# release.yml's own CoreTests block (codexA F-A6): it graded the exit code alone, so a tag whose build.yml was red or never
# ran could publish a CoreTests that exited 0 with too few groups. The ACTUAL block, everything in the step's run before
# the self-test runner, runs here with `dotnet build` stubbed to succeed and the CoreTests exe replaced by a stand-in that
# prints the given lines and sets the given exit code. A short summary under exit 0 must land in $failures; 149 must not.
$releaseWorkflow = [IO.File]::ReadAllText((Join-Path (Split-Path $PSScriptRoot -Parent) '.github\workflows\release.yml'))
$releaseStep = [regex]::Match($releaseWorkflow, '(?ms)^      - name: Test the build being released\r?\n.*?        run: \|\r?\n(?<body>(?:          [^\r\n]*\r?\n|\r?\n)+)')
$releaseBody = $releaseStep.Groups['body'].Value
$releaseCut = $releaseBody.IndexOf('$output = @()')
$coreExeCall = "& '.\tests\DesktopAICompanion.CoreTests\bin\Release\DesktopAICompanion.CoreTests.exe'"
$releaseCore = if ($releaseCut -gt 0) { $releaseBody.Substring(0, $releaseCut) } else { '' }
Check ($releaseStep.Success -and $releaseCut -gt 0 -and
    ($releaseCore.Length - $releaseCore.Replace($coreExeCall, '').Length) -eq $coreExeCall.Length) 'CORE_RELEASE_BLOCK_FOUND'
$releaseCore = $releaseCore.Replace($coreExeCall, '& $fakeCoreTests')
$null = [Management.Automation.Language.Parser]::ParseInput($releaseCore, [ref]$tokens, [ref]$errors)
Check ($errors.Count -eq 0) 'CORE_RELEASE_BLOCK_PARSES'
function dotnet { $global:LASTEXITCODE = 0 }
foreach ($case in @(
    [pscustomobject]@{ Name = 'ACCEPTS_149'; Lines = @('PASS: 149 DesktopAICompanion core regression groups.'); Exit = 0; Refused = $false },
    [pscustomobject]@{ Name = 'REFUSES_148_UNDER_EXIT_0'; Lines = @('PASS: 148 DesktopAICompanion core regression groups.'); Exit = 0; Refused = $true },
    [pscustomobject]@{ Name = 'REFUSES_A_MISSING_SUMMARY_UNDER_EXIT_0'; Lines = @('No groups ran.'); Exit = 0; Refused = $true },
    [pscustomobject]@{ Name = 'REFUSES_A_NONZERO_EXIT'; Lines = @('PASS: 149 DesktopAICompanion core regression groups.'); Exit = 13; Refused = $true }
)) {
    $fakeLines = $case.Lines
    $fakeExit = $case.Exit
    $fakeCoreTests = { $fakeLines; $global:LASTEXITCODE = $fakeExit }
    $failures = @()
    Push-Location -LiteralPath (Split-Path $PSScriptRoot -Parent)
    try { $null = . ([scriptblock]::Create($releaseCore)) 6>$null } finally { Pop-Location }
    Check (($failures.Count -gt 0) -eq $case.Refused) ('CORE_RELEASE_ACTUAL_CALLER_' + $case.Name)
}
Remove-Item -LiteralPath Function:\dotnet
Invoke-CheckedHarnessScript -Path (Join-Path $PSScriptRoot 'Test-ModuleAssertionContracts.ps1') -SummaryName 'ModuleAssertionChecks'
Write-Output "HarnessOutputChecks=$checks"
exit 0
