#requires -Version 5
# Output and actual caller contracts. Artifact fixtures contain synthetic bytes; no real host, module or installed data is opened.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'HarnessOutput.ps1')
$checks = 0
function Check([bool]$Value, [string]$Name) {
    if (-not $Value) { throw ('ModuleAssertionContracts: ' + $Name) }
    $script:checks++
}
function Refuses([scriptblock]$Action, [string]$Name) {
    $failed = $false
    try { & $Action | Out-Null } catch {
        $failed = $_.Exception.Message.StartsWith('HarnessOutput.ps1:') -or
            $_.Exception.Message.StartsWith('Test-ModuleSelfTests.ps1:') -or
            $_.Exception.Message.StartsWith('This file lists module(s) that are not built:') -or
            $_.Exception.Message.StartsWith('Built module(s) appear in neither the COVERED nor the UNCOVERED list')
    }
    Check $failed $Name
}
$terse = '  [agentbroker] 520 checks passed'
$verbose = @(1..520 | ForEach-Object { "  [agentbroker] PASS: synthetic assertion $_" })
$hostLines = @('PASS: the real loader accepted the module', 'RESULT=PASS')
Check ((Get-ModuleAssertionCount ($hostLines + $terse) 'agentbroker' 520) -eq 520) 'MODULE_TERSE_ACCEPTED'
Check ((Get-ModuleAssertionCount ($hostLines + $verbose) 'agentbroker' 520) -eq 520) 'MODULE_VERBOSE_ACCEPTED'
Check ((Get-ModuleAssertionCount ($verbose + $terse) 'agentbroker' 520) -eq 520) 'MODULE_MATCHING_COUNTER_RECONCILED'
Check ((Get-ModuleAssertionCount @('[agentbroker] 521 checks passed') 'agentbroker' 520) -eq 521) 'MODULE_COUNTER_CAN_GROW'
Check ((Get-ModuleAssertionCount @('[other] 520 checks passed', '[other] PASS: foreign') 'agentbroker') -eq 0) 'MODULE_FOREIGN_TOTAL_EXCLUDED'
Check ((Get-ModuleAssertionCount $hostLines 'agentbroker') -eq 0) 'MODULE_HOST_TOTAL_EXCLUDED'
Check ((Get-ModuleAssertionCount @('[other] PASS: ordinary assertion') 'other' 1) -eq 1) 'MODULE_OTHER_VERBOSE_FLOOR_UNCHANGED'
Refuses { Get-ModuleAssertionCount @('[agentbroker] 519 checks passed') 'agentbroker' 520 } 'MODULE_LOWERED_COUNTER_REFUSED'
Refuses { Get-ModuleAssertionCount $hostLines 'agentbroker' 520 } 'MODULE_MISSING_COUNTER_REFUSED'
Refuses { Get-ModuleAssertionCount @('[other] 520 checks passed') 'agentbroker' 520 } 'MODULE_FOREIGN_COUNTER_CANNOT_SATISFY_FLOOR'
Refuses { Get-ModuleAssertionCount ($terse, $terse) 'agentbroker' } 'MODULE_DUPLICATE_COUNTER_REFUSED'
Refuses { Get-ModuleAssertionCount ($verbose + '[agentbroker] 521 checks passed') 'agentbroker' 520 } 'MODULE_CONTRADICTORY_COUNTER_REFUSED'
Refuses { Get-ModuleAssertionCount @('[agentbroker] 0 checks passed') 'agentbroker' } 'MODULE_ZERO_COUNTER_REFUSED'
Refuses { Get-ModuleAssertionCount @('[agentbroker] 999999999999999999999 checks passed') 'agentbroker' } 'MODULE_OVERFLOW_COUNTER_REFUSED'
Refuses { Get-ModuleAssertionCount @('noise [agentbroker] 520 checks passed') 'agentbroker' 520 } 'MODULE_UNANCHORED_COUNTER_REFUSED'
Refuses { Get-ModuleAssertionCount @('[agentbroker] 520 checks passed trailing') 'agentbroker' 520 } 'MODULE_COUNTER_SUFFIX_REFUSED'

# Execute the actual public caller's floor assignment and grading assignment with synthetic rows.
$tokens = $null; $errors = $null
$syntax = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'Test-ModuleSelfTests.ps1'), [ref]$tokens, [ref]$errors)
Check ($errors.Count -eq 0) 'MODULE_RUNNER_PARSES'
function Assignment([string]$Name) {
    $nodes = @($syntax.FindAll({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
        $node.Left.VariablePath.UserPath -ceq $Name
    }, $true))
    Check ($nodes.Count -eq 1) ('MODULE_CALLER_SINGLE_' + $Name)
    return $nodes[0].Extent.Text
}
$floorsCode = Assignment 'moduleAssertionFloors'
$minimumCode = Assignment 'minimum'
$counterCode = Assignment 'assertions'
. ([scriptblock]::Create($floorsCode))
Check ($moduleAssertionFloors.Count -eq 1 -and $moduleAssertionFloors.agentbroker -eq 632) 'MODULE_RECORDED_FLOOR_632'
$actualModuleFloor = [int]$moduleAssertionFloors.agentbroker
$actualTerse = '[agentbroker] ' + $actualModuleFloor + ' checks passed'
$id = 'agentbroker'
$r = [pscustomobject]@{ Result = 'PASS'; Lines = @($actualTerse) }
. ([scriptblock]::Create($minimumCode))
. ([scriptblock]::Create($counterCode))
Check ($assertions -eq $actualModuleFloor) 'MODULE_ACTUAL_CALLER_TERSE'
foreach ($count in @(($actualModuleFloor - 1),520)) {
    $r.Lines = @('[agentbroker] ' + $count + ' checks passed')
    $failure = ''
    try { . ([scriptblock]::Create($counterCode)) } catch { $failure = $_.Exception.Message }
    $expected = 'HarnessOutput.ps1: agentbroker module assertion inventory fell below its recorded floor (' + $count + ' < ' + $actualModuleFloor + ').'
    $name = if ($count -eq ($actualModuleFloor - 1)) { 'MODULE_ACTUAL_CALLER_REFUSES_ONE_ASSERTION_LOSS' } else { 'MODULE_ACTUAL_CALLER_REFUSES_104_FLOOR_520' }
    Check ($failure -ceq $expected) $name
}
$r.Lines = @('[agentbroker] 385 checks passed')
Refuses { . ([scriptblock]::Create($counterCode)) } 'MODULE_ACTUAL_CALLER_REFUSES_REGISTRATION_LOSS'
$id = 'other'
$r.Lines = @('[other] PASS: actual assertion')
. ([scriptblock]::Create($minimumCode))
. ([scriptblock]::Create($counterCode))
Check ($assertions -eq 1) 'MODULE_ACTUAL_CALLER_OTHER_FLOOR_ONE'

$selectors = @($syntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Select-ModuleTestIds'
}, $true))
Check ($selectors.Count -eq 1) 'MODULE_SELECTION_SINGLE_AUTHORITY'
. ([scriptblock]::Create($selectors[0].Extent.Text))
$known = @('agentbroker', 'other')
Check ((@(Select-ModuleTestIds @('AGENTBROKER', 'agentbroker') $known) -join ',') -ceq 'agentbroker') 'MODULE_SELECTION_NORMALIZED_AND_DEDUPLICATED'
Refuses { Select-ModuleTestIds @('not-built') $known } 'MODULE_SELECTION_UNKNOWN_REFUSED'
Refuses { Select-ModuleTestIds @(' ') $known } 'MODULE_SELECTION_EMPTY_REFUSED'
Refuses { Select-ModuleTestIds @() $known } 'MODULE_SELECTION_EMPTY_SET_REFUSED'

# Exercise the actual catalog assignments and selection branch, without reaching any child launch.
$catalog = @{}
foreach ($name in @('selected', 'missing', 'unlisted')) {
    $nodes = @($syntax.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
        $_.Left -is [Management.Automation.Language.VariableExpressionAst] -and $_.Left.VariablePath.UserPath -ceq $name
    })
    if ($nodes.Count -eq 1) { $catalog[$name] = $nodes[0].Extent.Text }
}
$selectionBranches = @($syntax.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses[0].Item1.Extent.Text -ceq '$Only.Count -gt 0'
})
$missingBranches = @($syntax.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses[0].Item1.Extent.Text -ceq '$missing.Count -gt 0'
})
$unlistedBranches = @($syntax.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses[0].Item1.Extent.Text -ceq '$unlisted.Count -gt 0'
})
Check ($catalog.Count -eq 3 -and $selectionBranches.Count -eq 1 -and $missingBranches.Count -eq 1 -and $unlistedBranches.Count -eq 1) 'MODULE_CATALOG_ACTUAL_ASSIGNMENTS'
$known = @('agentbroker', 'other', 'gap')
$Only = @(); $built = @('agentbroker')
. ([scriptblock]::Create($catalog.selected))
. ([scriptblock]::Create($catalog.missing))
Check ($missing.Count -eq 2 -and $missing -contains 'other' -and $missing -contains 'gap') 'MODULE_DEFAULT_REQUIRES_COMPLETE_CATALOG'
Refuses { . ([scriptblock]::Create($missingBranches[0].Extent.Text)) } 'MODULE_DEFAULT_MISSING_BUILD_REFUSED'
$Only = @('agentbroker')
. ([scriptblock]::Create($catalog.selected))
. ([scriptblock]::Create($catalog.missing))
Check ($missing.Count -eq 0 -and @($selected).Count -eq 1 -and $selected -contains 'agentbroker') 'MODULE_SCOPED_REQUIRES_SELECTED_BUILD_ONLY'
$Only = @('other')
. ([scriptblock]::Create($catalog.selected))
. ([scriptblock]::Create($catalog.missing))
Check ($missing.Count -eq 1 -and $missing -contains 'other') 'MODULE_SCOPED_MISSING_BUILD_DETECTED'
$Only = @('not-built')
Refuses { . ([scriptblock]::Create($catalog.selected)) } 'MODULE_ACTUAL_SELECTION_UNKNOWN_REFUSED'
$built = @('agentbroker', 'foreign')
. ([scriptblock]::Create($catalog.unlisted))
Check ($unlisted.Count -eq 1 -and $unlisted -contains 'foreign') 'MODULE_SCOPED_UNKNOWN_BUILT_ID_DETECTED'
Refuses { . ([scriptblock]::Create($unlistedBranches[0].Extent.Text)) } 'MODULE_SCOPED_UNKNOWN_BUILT_ID_REFUSED'
$Only = @('agentbroker'); $selected = @('agentbroker'); $Covered = @('agentbroker', 'other'); $Uncovered = [ordered]@{ gap = @('known gap') }
. ([scriptblock]::Create($selectionBranches[0].Extent.Text))
Check ($Covered.Count -eq 1 -and $Covered[0] -ceq 'agentbroker' -and $Uncovered.Count -eq 0) 'MODULE_SCOPED_EXECUTION_EXCLUDES_UNSELECTED_IDS'
$Only = @(); $Covered = @('agentbroker', 'other'); $Uncovered = [ordered]@{ gap = @('known gap') }
. ([scriptblock]::Create($selectionBranches[0].Extent.Text))
Check ($Covered.Count -eq 2 -and $Uncovered.Count -eq 1) 'MODULE_DEFAULT_EXECUTION_COVERAGE_UNCHANGED'

# Execute the actual witness parser and its actual caller assignment, not a parallel regex in this test.
foreach ($name in @('Get-AgentBrokerArtifactSnapshot', 'Get-ModuleArtifactWitnessLines', 'Assert-ModuleArtifactsUnchanged')) {
    $functions = @($syntax.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $name
    }, $true))
    Check ($functions.Count -eq 1) ('MODULE_ARTIFACT_SINGLE_' + $name)
    . ([scriptblock]::Create($functions[0].Extent.Text))
}
function RefusesArtifact([scriptblock]$Action, [string]$Expected, [string]$Name) {
    $failure = ''
    try { & $Action | Out-Null } catch { $failure = $_.Exception.Message }
    Check ($failure.StartsWith(('Test-ModuleSelfTests.ps1: ' + $Expected + ':'), [StringComparison]::Ordinal)) $Name
}
$witnessCode = Assignment 'artifactWitnessLines'
$expectedArtifacts = [pscustomobject]@{ LOADED = ('A' * 64); WORKER_PAYLOAD = ('B' * 64) }
$loadedLine = 'WITNESS: MODULE_SELFTEST_LOADED_SHA256 agentbroker ' + $expectedArtifacts.LOADED
$payloadLine = 'WITNESS: MODULE_SELFTEST_WORKER_PAYLOAD_SHA256 agentbroker ' + $expectedArtifacts.WORKER_PAYLOAD
$id = 'agentbroker'; $artifactBefore = $expectedArtifacts
$r = [pscustomobject]@{ Result = 'PASS'; Lines = @($loadedLine, $payloadLine) }
. ([scriptblock]::Create($witnessCode))
Check ($artifactWitnessLines.Count -eq 2 -and $artifactWitnessLines[0] -ceq $loadedLine -and $artifactWitnessLines[1] -ceq $payloadLine) 'MODULE_WITNESS_ACTUAL_CALLER_ACCEPTED'
foreach ($kind in @('LOADED', 'WORKER_PAYLOAD')) {
    $line = if ($kind -ceq 'LOADED') { $loadedLine } else { $payloadLine }
    $other = if ($kind -ceq 'LOADED') { $payloadLine } else { $loadedLine }
    $r.Lines = @($other)
    RefusesArtifact { . ([scriptblock]::Create($witnessCode)) } ('MODULE_ARTIFACT_WITNESS_' + $kind + '_COUNT') ('MODULE_WITNESS_MISSING_' + $kind)
    $r.Lines = @($line, $line, $other)
    RefusesArtifact { . ([scriptblock]::Create($witnessCode)) } ('MODULE_ARTIFACT_WITNESS_' + $kind + '_COUNT') ('MODULE_WITNESS_DUPLICATE_' + $kind)
    $r.Lines = @($line, ($line + ' malformed'), $other)
    RefusesArtifact { . ([scriptblock]::Create($witnessCode)) } ('MODULE_ARTIFACT_WITNESS_' + $kind + '_COUNT') ('MODULE_WITNESS_VALID_PLUS_MALFORMED_' + $kind)
    $r.Lines = @($line.Replace(' agentbroker ', ' other '), $other)
    RefusesArtifact { . ([scriptblock]::Create($witnessCode)) } ('MODULE_ARTIFACT_WITNESS_' + $kind + '_FORMAT') ('MODULE_WITNESS_FOREIGN_' + $kind)
    $r.Lines = @($line.Substring(0, $line.Length - 1), $other)
    RefusesArtifact { . ([scriptblock]::Create($witnessCode)) } ('MODULE_ARTIFACT_WITNESS_' + $kind + '_FORMAT') ('MODULE_WITNESS_SHORT_HASH_' + $kind)
    $r.Lines = @(($line + ' suffix'), $other)
    RefusesArtifact { . ([scriptblock]::Create($witnessCode)) } ('MODULE_ARTIFACT_WITNESS_' + $kind + '_FORMAT') ('MODULE_WITNESS_SUFFIX_' + $kind)
    $r.Lines = @(($line.Substring(0, $line.Length - 64) + ('C' * 64)), $other)
    RefusesArtifact { . ([scriptblock]::Create($witnessCode)) } ('MODULE_ARTIFACT_WITNESS_' + $kind + '_MISMATCH') ('MODULE_WITNESS_MISMATCH_' + $kind)
}
$r.Result = 'FAIL'; $r.Lines = @()
. ([scriptblock]::Create($witnessCode))
Check ($artifactWitnessLines.Count -eq 0) 'MODULE_WITNESS_FAILED_MODULE_KEEPS_ORIGINAL_FAILURE'
$id = 'other'; $r.Result = 'PASS'; $r.Lines = @($loadedLine, 'WITNESS: MODULE_SELFTEST_WORKER_PAYLOAD_SHA256 malformed'); $artifactBefore = $null
. ([scriptblock]::Create($witnessCode))
Check ($artifactWitnessLines.Count -eq 0) 'MODULE_WITNESS_OTHER_MODULE_UNCHANGED'

$beforeCondition = '$id -ceq ''agentbroker'''
$afterCondition = '$id -ceq ''agentbroker'' -and $r.Result -ceq ''PASS'''
$beforeBranches = @($syntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.IfStatementAst] -and $node.ElseClause -eq $null -and
    $node.Clauses[0].Item1.Extent.Text -ceq $beforeCondition
}, $true))
$afterBranches = @($syntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.IfStatementAst] -and
    $node.Clauses[0].Item1.Extent.Text -ceq $afterCondition
}, $true))
Check ($beforeBranches.Count -eq 1 -and $afterBranches.Count -eq 1) 'MODULE_ARTIFACT_CALLER_SNAPSHOT_BRANCHES'

# Presence alone does not make a guard reachable. All guarded steps must be direct statements of the
# actual Covered-loop try block, in the order in which their evidence becomes valid.
$coveredLoops = @($syntax.FindAll({ param($node)
    $node -is [Management.Automation.Language.ForEachStatementAst] -and
    $node.Variable.VariablePath.UserPath -ceq 'id' -and $node.Condition.Extent.Text -ceq '$Covered'
}, $true))
Check ($coveredLoops.Count -eq 1) 'MODULE_ARTIFACT_COVERED_CALLER_SINGLE'
$moduleTries = @($coveredLoops[0].Body.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
Check ($moduleTries.Count -eq 1) 'MODULE_ARTIFACT_COVERED_TRY_SINGLE'
$moduleTry = $moduleTries[0]

# Run the actual watch notice and the covered module's finally with an invented target.
# Only the filesystem operations are substituted. Known-folder discovery supplies a private comparison value.
& {
    Set-StrictMode -Version Latest
    $watchNotices = @($syntax.FindAll({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and $node.Clauses[0].Item1.Extent.Text -ceq '$watchParent'
    }, $true))
    Check ($watchNotices.Count -eq 1) 'MODULE_DOCUMENTS_WATCH_NOTICE_FOUND'
    $noticeCode = [scriptblock]::Create($watchNotices[0].Extent.Text)
    $finishCode = [scriptblock]::Create(($moduleTry.Finally.Statements.Extent.Text -join [Environment]::NewLine))
    $watchParent = 'C:\synthetic-watch-canary\Documents'
    . ([scriptblock]::Create((Assignment 'documentsFolder')))
    $platformDocuments = [Environment]::GetFolderPath('MyDocuments')
    if (-not $documentsFolder) { $documentsFolder = 'C:\synthetic-resolved-canary\Documents' }
    $watchName = 'Remembrance'
    $realRemembranceWatched = @('remembrance')
    $reads = New-Object 'Collections.Generic.List[string]'
    function Get-FolderFootprint([string]$Path) {
        $reads.Add($Path)
        return [pscustomobject]@{ Text = 'synthetic listing' }
    }
    function Stop-DocumentsWatch($State) { return 'synthetic change' }

    $notice = @(. $noticeCode *>&1) -join [Environment]::NewLine
    $id = 'remembrance'; $documentsWatch = [pscustomobject]@{}; $problems = @()
    $finishOutput = @(. $finishCode *>&1) -join [Environment]::NewLine
    Check ($reads.Count -eq 1 -and $reads[0] -ceq ($watchParent + '\Remembrance') -and
        $notice.Contains('synthetic listing') -and $problems.Count -eq 1 -and $problems[0].Contains('synthetic change')) 'MODULE_DOCUMENTS_WATCH_ACTUAL_REPORTS'
    $watchParent = $null
    $missing = @(. $noticeCode *>&1) -join [Environment]::NewLine
    Check ($reads.Count -eq 1 -and $missing.StartsWith('DOCUMENTS WATCH: NOT WATCHED:')) 'MODULE_DOCUMENTS_WATCH_UNRESOLVED'
    $reports = (@($notice, $finishOutput, $problems[0], $missing) -join [Environment]::NewLine).Replace('/', '\')
    $privateText = @('synthetic-watch-canary', $documentsFolder, $platformDocuments, $env:USERPROFILE)
    $disclosed = @($privateText | Where-Object {
        $_ -and $reports.IndexOf($_.Replace('/', '\'), [StringComparison]::OrdinalIgnoreCase) -ge 0
    })
    # The stub listing has no hashes. This also rejects a SHA-256 of any watched path without printing the value.
    Check ($disclosed.Count -eq 0 -and $reports -notmatch '[0-9a-f]{64}' -and
        $notice.Contains('DOCUMENTS WATCH: Remembrance is watched') -and
        $problems[0].Contains('(Remembrance: synthetic change)')) 'MODULE_DOCUMENTS_WATCH_PATH_PRIVACY'
}

$invokeAssignments = @($moduleTry.Body.Statements | Where-Object {
    $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
    $_.Left -is [Management.Automation.Language.VariableExpressionAst] -and
    $_.Left.VariablePath.UserPath -ceq 'r' -and $_.Right.Extent.Text -ceq 'Invoke-ModuleSelfTest $id'
})
$witnessAssignments = @($moduleTry.Body.Statements | Where-Object {
    $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
    $_.Left -is [Management.Automation.Language.VariableExpressionAst] -and
    $_.Left.VariablePath.UserPath -ceq 'artifactWitnessLines'
})
Check ($invokeAssignments.Count -eq 1 -and $witnessAssignments.Count -eq 1 -and
    $beforeBranches[0].Parent -eq $moduleTry.Body -and $afterBranches[0].Parent -eq $moduleTry.Body) 'MODULE_ARTIFACT_CALLER_DIRECT_GUARDS'
Check ($beforeBranches[0].Extent.StartOffset -lt $invokeAssignments[0].Extent.StartOffset -and
    $invokeAssignments[0].Extent.StartOffset -lt $afterBranches[0].Extent.StartOffset -and
    $afterBranches[0].Extent.StartOffset -lt $witnessAssignments[0].Extent.StartOffset) 'MODULE_ARTIFACT_CALLER_ORDER'
$coveredLoopCode = $coveredLoops[0].Extent.Text

# Run the actual foreach and parser against synthetic bytes. Only the module process invocation is
# substituted, so catch/continue and failure priority are exercised at their real caller.
function Invoke-SyntheticCoveredArtifactCaller([string]$Mode, [string]$FixtureModules) {
    $modulesRoot = $FixtureModules
    $assemblyPath = Join-Path $modulesRoot 'agentbroker/AgentBroker.dll'
    $originalBytes = [IO.File]::ReadAllBytes($assemblyPath)
    $state = [pscustomobject]@{ Mode = $Mode; Calls = (New-Object 'System.Collections.Generic.List[string]') }
    $Covered = @('agentbroker', 'other')
    $watchParent = $null; $realRemembranceWatched = @(); $noRealInputRequested = $false
    $moduleTimings = @{}; $problems = @(); $uncaught = ''; $hostOutput = @()
    function Invoke-ModuleSelfTest([string]$Id) {
        [void]$state.Calls.Add($Id)
        $moduleTimings[$Id] = [pscustomobject]@{ Seconds = 0.001; Limit = 1 }
        $result = 'PASS'; $reasons = @(); $lines = @('[other] PASS: synthetic actual caller assertion')
        if ($Id -ceq 'agentbroker') {
            $lines = @()
            if ($state.Mode -ceq 'plain-exception') { throw 'synthetic-non-artifact-failure' }
            elseif ($state.Mode -ceq 'failed') { $result = 'FAIL'; $reasons = @('original-module-failure') }
            elseif ($state.Mode -ceq 'pass') {
                $snapshot = Get-AgentBrokerArtifactSnapshot $modulesRoot
                $lines = @($actualTerse,
                    ('WITNESS: MODULE_SELFTEST_LOADED_SHA256 agentbroker ' + $snapshot.LOADED),
                    ('WITNESS: MODULE_SELFTEST_WORKER_PAYLOAD_SHA256 agentbroker ' + $snapshot.WORKER_PAYLOAD))
            }
            elseif ($state.Mode -ceq 'changed') {
                [IO.File]::WriteAllBytes($assemblyPath, [Text.Encoding]::ASCII.GetBytes('changed-during-synthetic-invocation'))
                $changed = Get-AgentBrokerArtifactSnapshot $modulesRoot
                $lines = @($actualTerse,
                    ('WITNESS: MODULE_SELFTEST_LOADED_SHA256 agentbroker ' + $changed.LOADED),
                    ('WITNESS: MODULE_SELFTEST_WORKER_PAYLOAD_SHA256 agentbroker ' + $changed.WORKER_PAYLOAD))
            }
        }
        return [pscustomobject]@{ Result = $result; Lines = $lines; Reasons = $reasons; Skips = @(); RealInputSkips = @(); Exceptions = @() }
    }
    try { $hostOutput = @(. ([scriptblock]::Create($coveredLoopCode)) 6>&1) }
    catch { $uncaught = $_.Exception.Message }
    finally { [IO.File]::WriteAllBytes($assemblyPath, $originalBytes) }
    return [pscustomobject]@{ Calls = @($state.Calls.ToArray()); Problems = @($problems); Uncaught = $uncaught;
        HostOutput = @($hostOutput | ForEach-Object { [string]$_ }) }
}

# Fixed independent golden manifest: ordering is ordinal (Z before a), paths use '/', names include UTF-8,
# each path is followed by NUL, uppercase content SHA and LF. The bytes are never a loadable module or Worker.
$fixtureName = 'dp-module-artifact-contract-' + [Guid]::NewGuid().ToString('N')
$fixtureParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = [IO.Path]::GetFullPath((Join-Path $fixtureParent $fixtureName))
$fixturePrefix = $fixtureParent.TrimEnd([char[]]@([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)) + [IO.Path]::DirectorySeparatorChar
Check ($fixture.StartsWith($fixturePrefix, [StringComparison]::OrdinalIgnoreCase) -and [IO.Path]::GetFileName($fixture) -ceq $fixtureName -and -not [IO.Directory]::Exists($fixture)) 'MODULE_ARTIFACT_FIXTURE_OWNED'
try {
    $modulesRoot = Join-Path $fixture 'modules'
    $moduleRoot = Join-Path $modulesRoot 'agentbroker'
    $workerRoot = Join-Path $moduleRoot 'worker'
    [void][IO.Directory]::CreateDirectory((Join-Path $workerRoot 'sub'))
    $assembly = Join-Path $moduleRoot 'AgentBroker.dll'
    [IO.File]::WriteAllBytes($assembly, [Text.Encoding]::ASCII.GetBytes('synthetic-module'))
    $files = @{
        'AgentBroker.Worker.exe' = 'synthetic-exe'; 'AgentBroker.Worker.dll' = 'synthetic-worker'
        'Z-first.dat' = 'upper'; 'a-second.dat' = 'lower'; 'sub/note.txt' = 'nested'
    }
    $files[([string][char]0xE9 + '.txt')] = 'unicode-name'
    foreach ($name in $files.Keys) { [IO.File]::WriteAllBytes((Join-Path $workerRoot $name), [Text.Encoding]::ASCII.GetBytes($files[$name])) }
    $id = 'agentbroker'
    . ([scriptblock]::Create($beforeBranches[0].Extent.Text))
    Check ($artifactBefore.LOADED -ceq '9EFA96D1F81F837E3C18710C6B9358081A50F4F2A0E55D60FC456014C14C8134') 'MODULE_ARTIFACT_MODULE_BYTES_GOLDEN'
    Check ($artifactBefore.WORKER_PAYLOAD -ceq '527F03465B02F8FF524FFB114B5977BE112B843CA2171555F0954FA3D2D08948') 'MODULE_ARTIFACT_PAYLOAD_MANIFEST_GOLDEN'
    $r = [pscustomobject]@{ Result = 'PASS'; Lines = @(('WITNESS: MODULE_SELFTEST_LOADED_SHA256 agentbroker ' + $artifactBefore.LOADED),
        ('WITNESS: MODULE_SELFTEST_WORKER_PAYLOAD_SHA256 agentbroker ' + $artifactBefore.WORKER_PAYLOAD)) }
    . ([scriptblock]::Create($witnessCode))
    . ([scriptblock]::Create($afterBranches[0].Extent.Text))
    Check ($artifactWitnessLines.Count -eq 2) 'MODULE_ARTIFACT_REAL_SNAPSHOT_CALLER_ACCEPTED'
    $continued = Invoke-SyntheticCoveredArtifactCaller 'missing' $modulesRoot
    Check ($continued.Uncaught -ceq '' -and ($continued.Calls -join ',') -ceq 'agentbroker,other' -and
        $continued.Problems.Count -eq 1 -and $continued.Problems[0].StartsWith('agentbroker : Test-ModuleSelfTests.ps1: MODULE_ARTIFACT_WITNESS_LOADED_COUNT:', [StringComparison]::Ordinal)) 'MODULE_ARTIFACT_CALLER_FAILURE_CONTINUES'
    $failedModule = Invoke-SyntheticCoveredArtifactCaller 'failed' $modulesRoot
    Check ($failedModule.Uncaught -ceq '' -and ($failedModule.Calls -join ',') -ceq 'agentbroker,other' -and
        $failedModule.Problems.Count -eq 1 -and $failedModule.Problems[0] -ceq 'agentbroker : expected PASS, got FAIL -- original-module-failure') 'MODULE_ARTIFACT_CALLER_FAILED_RESULT_PRESERVED'
    $changedInput = Invoke-SyntheticCoveredArtifactCaller 'changed' $modulesRoot
    Check ($changedInput.Uncaught -ceq '' -and ($changedInput.Calls -join ',') -ceq 'agentbroker,other' -and
        $changedInput.Problems.Count -eq 1 -and $changedInput.Problems[0].StartsWith('agentbroker : Test-ModuleSelfTests.ps1: MODULE_ARTIFACT_INPUT_CHANGED:', [StringComparison]::Ordinal)) 'MODULE_ARTIFACT_CALLER_CHANGED_INPUT_PRIORITY'
    $plainFailure = Invoke-SyntheticCoveredArtifactCaller 'plain-exception' $modulesRoot
    Check ($plainFailure.Uncaught -ceq 'synthetic-non-artifact-failure' -and ($plainFailure.Calls -join ',') -ceq 'agentbroker' -and
        $plainFailure.Problems.Count -eq 0) 'MODULE_ARTIFACT_CALLER_NON_ARTIFACT_EXCEPTION_RETHROWN'
    $passed = Invoke-SyntheticCoveredArtifactCaller 'pass' $modulesRoot
    Check ($passed.Uncaught -ceq '' -and ($passed.Calls -join ',') -ceq 'agentbroker,other' -and
        $passed.Problems.Count -eq 0) 'MODULE_ARTIFACT_CALLER_PASS_COMPLETES'
    $expectedLoadedLine = 'WITNESS: MODULE_SELFTEST_LOADED_SHA256 agentbroker ' + $artifactBefore.LOADED
    $expectedPayloadLine = 'WITNESS: MODULE_SELFTEST_WORKER_PAYLOAD_SHA256 agentbroker ' + $artifactBefore.WORKER_PAYLOAD
    Check (@($passed.HostOutput | Where-Object { $_ -ceq $expectedLoadedLine }).Count -eq 1) 'MODULE_ARTIFACT_CALLER_LOADED_WITNESS_PRINTED_ONCE'
    Check (@($passed.HostOutput | Where-Object { $_ -ceq $expectedPayloadLine }).Count -eq 1) 'MODULE_ARTIFACT_CALLER_PAYLOAD_WITNESS_PRINTED_ONCE'
    [IO.File]::WriteAllBytes($assembly, [Text.Encoding]::ASCII.GetBytes('changed-module'))
    RefusesArtifact { . ([scriptblock]::Create($afterBranches[0].Extent.Text)) } 'MODULE_ARTIFACT_INPUT_CHANGED' 'MODULE_ARTIFACT_CALLER_CHANGED_MODULE'
    [IO.File]::WriteAllBytes($assembly, [Text.Encoding]::ASCII.GetBytes('synthetic-module'))
    $extra = Join-Path $workerRoot 'new.dat'
    [IO.File]::WriteAllBytes($extra, [Text.Encoding]::ASCII.GetBytes('new-worker-file'))
    RefusesArtifact { . ([scriptblock]::Create($afterBranches[0].Extent.Text)) } 'MODULE_ARTIFACT_INPUT_CHANGED' 'MODULE_ARTIFACT_CALLER_CHANGED_PAYLOAD'
    [IO.File]::Delete($extra)
    foreach ($name in @('AgentBroker.Worker.exe', 'AgentBroker.Worker.dll')) {
        $missing = Join-Path $workerRoot $name
        [IO.File]::Delete($missing)
        RefusesArtifact { Get-AgentBrokerArtifactSnapshot $modulesRoot } 'MODULE_ARTIFACT_INPUT_MISSING' ('MODULE_ARTIFACT_MISSING_' + $name)
        [IO.File]::WriteAllBytes($missing, [Text.Encoding]::ASCII.GetBytes($files[$name]))
    }
    [IO.File]::Delete($assembly)
    RefusesArtifact { Get-AgentBrokerArtifactSnapshot $modulesRoot } 'MODULE_ARTIFACT_INPUT_MISSING' 'MODULE_ARTIFACT_MISSING_MODULE'
    $emptyModules = Join-Path $fixture 'empty-modules'
    $emptyModule = Join-Path $emptyModules 'agentbroker'
    [void][IO.Directory]::CreateDirectory((Join-Path $emptyModule 'worker'))
    [IO.File]::WriteAllBytes((Join-Path $emptyModule 'AgentBroker.dll'), [Text.Encoding]::ASCII.GetBytes('synthetic-module'))
    RefusesArtifact { Get-AgentBrokerArtifactSnapshot $emptyModules } 'MODULE_ARTIFACT_INPUT_MISSING' 'MODULE_ARTIFACT_EMPTY_PAYLOAD_REFUSED'
    $id = 'other'; $modulesRoot = Join-Path $fixture 'not-built'; $artifactBefore = $null
    . ([scriptblock]::Create($beforeBranches[0].Extent.Text))
    . ([scriptblock]::Create($afterBranches[0].Extent.Text))
    Check ($null -eq $artifactBefore) 'MODULE_ARTIFACT_OTHER_MODULE_OPENS_NO_ARTIFACTS'

    # ---- lane bl/e ----
    # A red run's markers reach the CI artifact (N-remembrance-pull-shutdown-flake-01). The ACTUAL Copy-RunEvidence and the
    # ACTUAL kept-run branch of the runner's finally, executed on a synthetic kept directory: a red run with the variable set
    # copies exactly the known names (each module's marker and real-input record, environment.txt) and no other text file
    # (WITNESS: an unrelated notes.txt stays behind), a red run without it copies nothing, and a green run never copies.
    foreach ($evidenceFunctionName in @('Copy-RunEvidence', 'Get-RunEvidenceNames')) {
        $copyFunction = @($syntax.FindAll({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq $evidenceFunctionName }, $true))
        Check ($copyFunction.Count -eq 1) ('MODULE_EVIDENCE_COPY_FUNCTION_SINGLE ' + $evidenceFunctionName)
        . ([scriptblock]::Create($copyFunction[0].Extent.Text))
    }
    . ([scriptblock]::Create((Assignment 'evidenceVariable')))
    # The module ids this run ran (Codex's round-2 review, c85e1e74): the names copied are built from these, never matched
    # by a pattern, so a marker of a module that did not run here (dp-module-fictional-selftest.txt below) stays behind.
    # Codex's round-3 review (4ff79e4a): a real-input record is a name only for the module that declares one
    # ($realInputModules, Blinking LED today), so a Remembrance-only run does not offer dp-module-remembrance-realinput.txt.
    . ([scriptblock]::Create((Assignment 'realInputModules')))
    $script:ModuleIdsRun = New-Object 'Collections.Generic.List[string]'
    $script:ModuleIdsRun.Add('remembrance')
    $script:ModuleIdsRun.Add('blinkingled')
    $evidenceNames = @(Get-RunEvidenceNames) -join '|'
    Check ($evidenceNames -ceq 'dp-module-remembrance-selftest.txt|dp-module-blinkingled-selftest.txt|dp-module-blinkingled-realinput.txt|environment.txt') (
        'MODULE_EVIDENCE_REALINPUT_NAMED_ONLY_FOR_ITS_PRODUCER ' + $evidenceNames)
    # ...and the runner records an id only after its stale files are cleared AND its process has started (Codex's round-3
    # review): the ACTUAL Invoke-ModuleSelfTest, with $env:TEMP on the fixture. A marker, or a real-input record, it cannot
    # delete (held open here) returns STALEMARKER and records nothing, so that earlier run's file is never offered as this
    # run's evidence; a run whose process started (a stand-in child launch that exits at once, writing no marker) is
    # recorded, NOMARKER and all. Since F-A82 the runner starts its child through Invoke-SelfTestChild
    # (SelfTestDesktopResource.ps1), so that is the seam stood in for here; a launch it refuses is LAUNCHFAILED and records
    # nothing, because a child that never ran owns no evidence.
    $invokeFunction = @($syntax.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Invoke-ModuleSelfTest' }, $true))
    Check ($invokeFunction.Count -eq 1) 'MODULE_EVIDENCE_RUNNER_FUNCTION_SINGLE'
    . ([scriptblock]::Create($invokeFunction[0].Extent.Text))
    function Get-ModuleTimeoutSeconds([string]$Id) { return 1 }
    $script:ChildLaunchRefused = $false
    function Invoke-SelfTestChild {
        if ($script:ChildLaunchRefused) { throw 'synthetic launch refusal' }
        [pscustomobject]@{ Exited = $true; ExitCode = 0; Seconds = 0.0; StopProblem = $null }
    }
    $desktopResourceWarningDirectory = Join-Path $fixture 'desktop-resource-warnings'
    $moduleTimings = [ordered]@{}
    $UseCiInheritedEnvironment = $false
    $exe = 'synthetic-host.exe'
    $staleTemp = Join-Path $fixture 'stale-temp'
    [void][IO.Directory]::CreateDirectory($staleTemp)
    $savedTemp = $env:TEMP
    $script:ModuleIdsRun = New-Object 'Collections.Generic.List[string]'
    $staleResults = @()
    try {
        $env:TEMP = $staleTemp
        foreach ($held in @(@('stalemarker', 'dp-module-stalemarker-selftest.txt'), @('stalerecord', 'dp-module-stalerecord-realinput.txt'))) {
            $heldPath = Join-Path $staleTemp $held[1]
            [IO.File]::WriteAllText($heldPath, "an earlier run`n")
            $lock = [IO.File]::Open($heldPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            try { $staleResults += @(Invoke-ModuleSelfTest $held[0]) } finally { $lock.Dispose() }
        }
        $startedResult = Invoke-ModuleSelfTest 'started'
        $script:ChildLaunchRefused = $true
        $refusedResult = Invoke-ModuleSelfTest 'refused'
    }
    finally { $env:TEMP = $savedTemp; $script:ChildLaunchRefused = $false }
    Check (@($staleResults | Where-Object { $_.Result -ceq 'STALEMARKER' }).Count -eq 2 -and
           $script:ModuleIdsRun -notcontains 'stalemarker' -and $script:ModuleIdsRun -notcontains 'stalerecord') (
        'MODULE_EVIDENCE_STALE_RUN_NOT_RECORDED ' + (@($script:ModuleIdsRun) -join '|'))
    Check ($startedResult.Result -ceq 'NOMARKER' -and $script:ModuleIdsRun -contains 'started') (
        'MODULE_EVIDENCE_STARTED_RUN_RECORDED ' + (@($script:ModuleIdsRun) -join '|'))
    Check ($refusedResult.Result -ceq 'LAUNCHFAILED' -and (@($script:ModuleIdsRun) -join '|') -ceq 'started') (
        'MODULE_EVIDENCE_REFUSED_LAUNCH_NOT_RECORDED ' + (@($script:ModuleIdsRun) -join '|'))
    $script:ModuleIdsRun = New-Object 'Collections.Generic.List[string]'
    $script:ModuleIdsRun.Add('remembrance')
    $script:ModuleIdsRun.Add('blinkingled')
    Check ($evidenceVariable -ceq 'DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE') 'MODULE_EVIDENCE_VARIABLE_IS_THE_ONE_THE_WORKFLOWS_SET'
    $keptBranches = @($syntax.FindAll({ param($node)
        $node -is [Management.Automation.Language.IfStatementAst] -and
        $node.Clauses[0].Item1.Extent.Text -ceq '$problems.Count -gt 0 -or -not $runFinished' }, $true))
    Check ($keptBranches.Count -eq 1 -and $null -ne $keptBranches[0].ElseClause) 'MODULE_EVIDENCE_KEPT_RUN_BRANCH_SINGLE'
    function Save-RunEnvironment { }   # the real one reads the host exe; this check is about the copy alone
    function New-KeptRun([string]$Name) {
        $kept = Join-Path $fixture $Name
        [void][IO.Directory]::CreateDirectory((Join-Path $kept 'staged'))
        [IO.File]::WriteAllText((Join-Path $kept 'dp-module-remembrance-selftest.txt'), "FAIL: synthetic check; trace: synthetic`nRESULT=FAIL`n")
        [IO.File]::WriteAllText((Join-Path $kept 'environment.txt'), "written: synthetic`n")
        [IO.File]::WriteAllText((Join-Path $kept 'dp-module-remembrance-realinput.txt'), "SENT=0`n")
        [IO.File]::WriteAllText((Join-Path $kept 'dp-module-blinkingled-realinput.txt'), "realKeypresses=0 withheld=2 started=2 shutDown=2`n")
        # Codex's review of lane E (14ca9b52): an unrelated top-level text file the uploader must NOT take.
        [IO.File]::WriteAllText((Join-Path $kept 'notes.txt'), "an unrelated synthetic note`n")
        [IO.File]::WriteAllText((Join-Path $kept 'dp-module-fictional-selftest.txt'), "RESULT=PASS`n")
        [IO.File]::WriteAllBytes((Join-Path $kept 'staged\Remembrance.dll'), [Text.Encoding]::ASCII.GetBytes('synthetic-module'))
        [IO.File]::WriteAllBytes((Join-Path $kept 'leftover.bin'), [Text.Encoding]::ASCII.GetBytes('synthetic-bytes'))
        return $kept
    }
    $savedEvidence = [Environment]::GetEnvironmentVariable($evidenceVariable, 'Process')
    try {
        $evidence = Join-Path $fixture 'evidence-red'
        [Environment]::SetEnvironmentVariable($evidenceVariable, $evidence, 'Process')
        $runTemp = New-KeptRun 'kept-red'; $problems = @('remembrance : synthetic'); $runFinished = $true
        $null = @(. ([scriptblock]::Create($keptBranches[0].Extent.Text)) 6>&1)
        $copied = @(if ([IO.Directory]::Exists($evidence)) { Get-ChildItem -LiteralPath $evidence -Force -Recurse | ForEach-Object { $_.Name } | Sort-Object })
        Check (($copied -join '|') -ceq 'dp-module-blinkingled-realinput.txt|dp-module-remembrance-selftest.txt|environment.txt') ('MODULE_EVIDENCE_RED_RUN_COPIES_THE_MARKERS ' + ($copied -join '|'))
        Check ($copied -notcontains 'dp-module-remembrance-realinput.txt' -and [IO.File]::Exists((Join-Path $runTemp 'dp-module-remembrance-realinput.txt'))) 'MODULE_EVIDENCE_NONAPPLICABLE_REALINPUT_NOT_COPIED'
        Check ($copied -notcontains 'notes.txt' -and [IO.File]::Exists((Join-Path $runTemp 'notes.txt'))) 'MODULE_EVIDENCE_UNRELATED_TEXT_NOT_COPIED'
        Check ($copied -notcontains 'dp-module-fictional-selftest.txt' -and [IO.File]::Exists((Join-Path $runTemp 'dp-module-fictional-selftest.txt'))) 'MODULE_EVIDENCE_MARKER_OF_A_MODULE_NOT_RUN_NOT_COPIED'
        Check ([IO.File]::ReadAllText((Join-Path $evidence 'dp-module-remembrance-selftest.txt')) -ceq "FAIL: synthetic check; trace: synthetic`nRESULT=FAIL`n") 'MODULE_EVIDENCE_MARKER_COPIED_WHOLE'
        $evidence = Join-Path $fixture 'evidence-unfinished'
        [Environment]::SetEnvironmentVariable($evidenceVariable, $evidence, 'Process')
        $runTemp = New-KeptRun 'kept-unfinished'; $problems = @(); $runFinished = $false
        $null = @(. ([scriptblock]::Create($keptBranches[0].Extent.Text)) 6>&1)
        Check ([IO.Directory]::Exists($evidence) -and @(Get-ChildItem -LiteralPath $evidence -Force).Count -eq 3) 'MODULE_EVIDENCE_UNFINISHED_RUN_COPIES_THE_MARKERS'
        # WITNESS: a green run never copies, and a red run without the variable copies nothing.
        $evidence = Join-Path $fixture 'evidence-green'
        [Environment]::SetEnvironmentVariable($evidenceVariable, $evidence, 'Process')
        $runTemp = New-KeptRun 'kept-green'; $problems = @(); $runFinished = $true
        $null = @(. ([scriptblock]::Create($keptBranches[0].Extent.Text)) 6>&1)
        Check (-not [IO.Directory]::Exists($evidence)) 'MODULE_EVIDENCE_GREEN_RUN_COPIES_NOTHING'
        # ABSENT, not empty (N-tools-pwsh-null-env-restore-01): under pwsh SetEnvironmentVariable(name, $null) leaves an
        # empty variable, so this leg tested '' there and an absent variable only under Windows PowerShell 5.1.
        Remove-Item -LiteralPath ('Env:' + $evidenceVariable) -ErrorAction SilentlyContinue
        Check ($null -eq [Environment]::GetEnvironmentVariable($evidenceVariable, 'Process')) 'MODULE_EVIDENCE_UNSET_VARIABLE_IS_ABSENT'
        $runTemp = New-KeptRun 'kept-unset'; $problems = @('remembrance : synthetic'); $runFinished = $true
        $before = @(Get-ChildItem -LiteralPath $fixture -Force -Recurse | ForEach-Object { $_.FullName }) -join '|'
        $null = @(. ([scriptblock]::Create($keptBranches[0].Extent.Text)) 6>&1)
        $after = @(Get-ChildItem -LiteralPath $fixture -Force -Recurse | ForEach-Object { $_.FullName }) -join '|'
        Check ($before -ceq $after -and (Copy-RunEvidence $runTemp '' @(Get-RunEvidenceNames)) -eq 0) 'MODULE_EVIDENCE_UNSET_VARIABLE_COPIES_NOTHING'
    }
    finally {
        if ($null -eq $savedEvidence) { Remove-Item -LiteralPath ('Env:' + $evidenceVariable) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($evidenceVariable, $savedEvidence, 'Process') }
    }
}
finally {
    # Only the fresh named fixture is removed; this check precedes recursive deletion.
    if ($fixture.StartsWith($fixturePrefix, [StringComparison]::OrdinalIgnoreCase) -and [IO.Path]::GetFileName($fixture) -ceq $fixtureName -and [IO.Directory]::Exists($fixture)) {
        [IO.Directory]::Delete($fixture, $true)
    }
}
Check (-not [IO.Directory]::Exists($fixture)) 'MODULE_ARTIFACT_FIXTURE_REMOVED'
Write-Output "ModuleAssertionChecks=$checks"
exit 0
