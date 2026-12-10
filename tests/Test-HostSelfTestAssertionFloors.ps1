#requires -Version 5
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tokens = $null
$errors = $null
$runner = Join-Path $PSScriptRoot 'Invoke-SelfTests.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($runner, [ref]$tokens, [ref]$errors)
if ($errors.Length) { throw 'The host runner does not parse.' }
function One([scriptblock]$Predicate) {
    $matchesFound = @($ast.FindAll($Predicate, $true))
    if ($matchesFound.Count -ne 1) { throw "Expected one host runner node for $Predicate, found $($matchesFound.Count)." }
    return $matchesFound[0]
}
$function = One { param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Get-HostSelfTestFloorFailure' }
$flags = One { param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -ceq '$SelfTestFlags' }
$loop = One { param($n) $n -is [Management.Automation.Language.ForEachStatementAst] -and $n.Condition.Extent.Text -ceq '$SelfTestFlags.Keys' }
$summary = One { param($n) $n.Extent.StartOffset -gt $loop.Extent.EndOffset -and $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ceq 'Write-Output' -and $n.Extent.Text.Contains('$CountPrefix') }
$countCheck = One { param($n) $n -is [Management.Automation.Language.IfStatementAst] -and $n.Clauses[0].Item1.Extent.Text -ceq '$gradedCount -ne $SelfTestFlags.Count' }
if ($summary.Extent.StartOffset -lt $loop.Extent.EndOffset -or $countCheck.Extent.StartOffset -lt $loop.Extent.EndOffset) {
    throw 'HOST_COUNT_AFTER_GRADING: the runner summarized the work before finishing the flag loop.'
}
. ([scriptblock]::Create($function.Extent.Text))
. ([scriptblock]::Create($flags.Extent.Text))
$checks = 0
$missing = One { param($n) $n -is [Management.Automation.Language.IfStatementAst] -and
    $n.Clauses[0].Item1.Extent.Text -ceq '-not (Test-Path -LiteralPath $ExecutablePath)' }
$FailurePrefix = 'SELFTEST-FAILURE: '
$CountPrefix = 'SELFTEST-COUNT: '
$gradedCount = 0
$ExecutablePath = Join-Path ([IO.Path]::GetTempPath()) ('absent-host-' + [guid]::NewGuid().ToString('N'))
$missingOutput = @(& ([scriptblock]::Create($missing.Extent.Text)))
if ($missingOutput.Count -ne 2 -or $missingOutput[0] -cne ($FailurePrefix + "the executable is missing: $ExecutablePath") -or
    $missingOutput[1] -cne 'SELFTEST-COUNT: 0') { throw 'HOST_MISSING_EXECUTABLE_COUNTS_ZERO' }
$checks++
foreach ($nGraded in @(0, 1, $SelfTestFlags.Count)) {
    $gradedCount = $nGraded
    $lines = @(& ([scriptblock]::Create($countCheck.Extent.Text + [Environment]::NewLine + $summary.Extent.Text)))
    $expected = @()
    if ($nGraded -ne $SelfTestFlags.Count) { $expected += "SELFTEST-FAILURE: graded $nGraded of $($SelfTestFlags.Count) registered flags" }
    $expected += "SELFTEST-COUNT: $nGraded"
    if (($lines -join '|') -cne ($expected -join '|')) { throw 'HOST_COUNT_REPORTS_GRADED_FLAGS' }
    $checks++
}

# Exercise the failed-child detail selection on each supported diagnostic shape.
$selection = One { param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -ceq '$bad' }
$genuine = @(foreach ($prefix in '', '    ', '  [sample] ') {
    foreach ($kind in 'FAIL', 'EXC', 'SKIP') { $prefix + $kind + ': genuine diagnostic' }
}) + @('CACHE EXC: InvalidDataException: bad header', '  [fortunes] IMPORT CLEANUP EXC: still locked',
    # Every suite prefix the sources print (FortuneProvider, FortuneFileImporter, SmartFortunes, RemoteCatalog).
    'CUSTOM EXC: IOException: boom', 'CUSTOM CLEANUP EXC: in use', 'IMPORT EXC: IOException: boom',
    'CLEANUP EXC: in use', 'ONLINE EXC: WebException: timed out')
$sectionException = 'EXC (module settings safety): IOException: fixture failure'
$securityFailure = '[FAIL] security fixture'
$genuine += $sectionException, $securityFailure
$lines = @('NOTE: an earlier run said FAIL: example', '  [sample] NOTE: quoting EXC: sample',
    'the log said FAIL: quoted', 'NOTE: EXC (module settings safety): example',
    '[PASS] a message quoting [FAIL] security fixture', 'the log said [FAIL] security fixture',
    'exc (module settings safety): lower-case example', '[fail] lower-case example',
    'EXC (missing colon) is text', '[FAIL]') +
    $genuine + @('PASS: a literal SKIP: is data')
. ([scriptblock]::Create($selection.Extent.Text))
$detailLines = @($bad | ForEach-Object { $_.Line })
if ($detailLines -cnotcontains $sectionException) { throw 'HOST_FAILURE_DETAILS_SECTION_EXCEPTION' }
if ($detailLines -cnotcontains $securityFailure) { throw 'HOST_FAILURE_DETAILS_BRACKETED_FAIL' }
if (($detailLines -join '|') -cne ($genuine -join '|')) { throw 'HOST_FAILURE_DETAILS_VERDICTS_ONLY' }
$checks += 3

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('host-marker-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($scratch)
try {
    # Run the production copier with a private Actions output file. A failed marker
    # may contain a BOM, non-ASCII or incomplete text; preserve its exact bytes.
    $copy = One { param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Copy-HostSelfTestMarkers' }
    . ([scriptblock]::Create($copy.Extent.Text))
    $raw = [IO.Directory]::CreateDirectory((Join-Path $scratch 'raw')).FullName
    $published = Join-Path $scratch 'published'
    $issued = Join-Path $scratch 'github-output'
    $first = $SelfTestFlags['--catalog-selftest']
    $second = $SelfTestFlags['--hardening-selftest']
    $missingName = $SelfTestFlags['--audio-selftest']
    $firstBytes = [byte[]](239,187,191,65,13,10,195,169)
    [IO.File]::WriteAllBytes((Join-Path $raw $first), $firstBytes)
    [IO.File]::WriteAllBytes((Join-Path $raw $second), [byte[]](70,65,73,76,58,32,255))
    [IO.File]::WriteAllText((Join-Path $raw 'dp-unregistered.txt'), 'outside the supplied names')
    # A registered name that never ran must also stay private.
    [IO.File]::WriteAllText((Join-Path $raw $SelfTestFlags['--fullscreen-selftest']), 'unrun')
    $previousOutput = $env:GITHUB_OUTPUT
    try {
        $env:GITHUB_OUTPUT = $issued
        try { Copy-HostSelfTestMarkers $raw $published @($first, $missingName, $second) }
        catch { throw "HOST_COPY_FRESH_FILES: could not publish available files alongside a missing marker: $_" }
        $names = @([IO.Directory]::GetFileSystemEntries($published) | ForEach-Object { [IO.Path]::GetFileName($_) } | Sort-Object)
        if (($names -join '|') -cne ((@($first, $second) | Sort-Object) -join '|')) { throw 'HOST_COPY_EXACT_NAMES' }
        foreach ($name in @($first, $second)) {
            $sourceBytes = [IO.File]::ReadAllBytes((Join-Path $raw $name))
            $copiedBytes = [IO.File]::ReadAllBytes((Join-Path $published $name))
            if ([Convert]::ToBase64String($sourceBytes) -cne [Convert]::ToBase64String($copiedBytes)) { throw "HOST_COPY_RAW_BYTES: $name" }
        }
        if (-not [IO.File]::Exists($issued) -or [IO.File]::ReadAllText($issued) -cne ('host_marker_directory=' + $published + [Environment]::NewLine)) {
            throw 'HOST_COPY_ONE_OUTPUT_ON_SUCCESS'
        }
        $checks += 4

        [IO.File]::WriteAllText($issued, '')
        [IO.File]::WriteAllText((Join-Path $raw $first), 'different on retry')
        $collision = $false
        try { Copy-HostSelfTestMarkers $raw $published @($first) } catch [IO.IOException] { $collision = $true }
        if (-not $collision -or [IO.File]::ReadAllText($issued).Length -ne 0 -or
            [Convert]::ToBase64String([IO.File]::ReadAllBytes((Join-Path $published $first))) -cne [Convert]::ToBase64String($firstBytes)) {
            throw 'HOST_COPY_OCCUPIED_TARGET_REFUSED'
        }
        $checks++
        $unused = Join-Path $scratch 'unused'
        Copy-HostSelfTestMarkers $raw $unused @() 3>$null
        if ([IO.Directory]::Exists($unused) -or [IO.File]::ReadAllText($issued).Length -ne 0) { throw 'HOST_COPY_EMPTY_NO_OUTPUT' }
        if ([IO.Directory]::GetDirectories($scratch, '.host-selftest-*').Length -ne 0) { throw 'HOST_COPY_STAGING_CLEANED' }
        $checks += 2
    } finally {
        if ($null -eq $previousOutput) { Remove-Item Env:\GITHUB_OUTPUT -ErrorAction SilentlyContinue }
        else { $env:GITHUB_OUTPUT = $previousOutput }
    }
    $LogDirectory = $scratch
    $desktopResourceWarningDirectory = $scratch
    $ExecutablePath = (Get-Process -Id $PID).Path
    $TimeoutSeconds = 15
    $stub = Join-Path $scratch 'write-marker.ps1'
    [IO.File]::WriteAllText($stub, @'
param([string]$Marker, [int]$Assertions, [string]$Status)
$lines = @(for ($i = 0; $i -lt $Assertions; $i++) { "PASS: fixture check $i" })
if ($Status -eq 'degraded') { $lines += 'NOTE: DEGRADED: fixture optional check' }
if ($Status -eq 'skipped') { $lines += '    SKIP: fixture missing dependency' }
[IO.File]::WriteAllLines($Marker, [string[]]($lines + @('catalog_parse=PASS', 'PASS: ', 'NOTE: PASS: no assertion', 'RESULT=PASS')))
'@)
    function Invoke-SelfTestChild($ExecutablePath, $Flag, $TimeoutSeconds, $StartOptions, $WarningLogDirectory) {
        if ($Flag -cne '--catalog-selftest') { throw "Unexpected stub flag $Flag." }
        & $ExecutablePath -NoProfile -NonInteractive -File $stub $markerPath $fixtureAssertions $variant
        return [pscustomobject]@{ Exited = $true; ExitCode = $LASTEXITCODE; StopProblem = $null }
    }
    # Project one actual flag loop onto a console stand-in. The aggregate launcher's setup and sweep do not run.
    $allFlags = $SelfTestFlags
    $SelfTestFlags = [ordered]@{ '--catalog-selftest' = $allFlags['--catalog-selftest'] }
    $markerPath = Join-Path $scratch $SelfTestFlags['--catalog-selftest']
    $case = [scriptblock]::Create($loop.Extent.Text + [Environment]::NewLine + $countCheck.Extent.Text + [Environment]::NewLine + $summary.Extent.Text)
    # Read the floor table first: a passing catalog fixture writes exactly the catalog minimum, so the
    # fixture follows the table instead of a hardcoded count.
    $tables = @($function.FindAll({ param($n) $n -is [Management.Automation.Language.HashtableAst] }, $true))
    if ($tables.Count -ne 1) { throw 'Expected one host assertion floor table.' }
    $floors = $tables[0].SafeGetValue()
    $catalogLimits = @($floors['--catalog-selftest'])
    if ($catalogLimits.Count -ne 1 -or $catalogLimits[0] -isnot [int] -or $catalogLimits[0] -lt 1) { throw 'HOST_FLOOR_COVERAGE: --catalog-selftest' }
    $catalogMinimum = $catalogLimits[0]
    foreach ($variant in @('empty', 'healthy', 'degraded', 'skipped')) {
        $fixtureAssertions = if ($variant -eq 'empty') { 0 } else { $catalogMinimum }
        $gradedCount = 0
        $anyFailure = $false
        $ranMarkers = [Collections.Generic.List[string]]::new()
        $outcome = @(. $case 6>&1)
        if ($ranMarkers.Count -ne 1 -or $ranMarkers[0] -cne $SelfTestFlags['--catalog-selftest']) { throw 'HOST_REGISTERED_MARKER_NAME' }
        $lines = @($outcome | Where-Object { $_ -is [string] })
        $okLines = @($outcome | Where-Object { $_ -is [Management.Automation.InformationRecord] -and $_.ToString() -cmatch '^\s*ok\s' })
        if ($variant -eq 'empty') {
            if (-not $anyFailure -or $lines.Count -ne 2 -or
                $lines[0] -cnotmatch '^SELFTEST-FAILURE: --catalog-selftest \(marker has 0 PASS: assertion lines, minimum [1-9][0-9]*\)$' -or
                $lines[1] -cne 'SELFTEST-COUNT: 1') {
                throw 'HOST_VERDICT_ONLY_MARKER_REFUSED: expected one failure naming --catalog-selftest and one graded flag.'
            }
        } elseif ($variant -eq 'skipped') {
            if (-not $anyFailure -or $okLines.Count -ne 0 -or $lines.Count -ne 2 -or
                $lines[0] -cne 'SELFTEST-FAILURE: --catalog-selftest (SKIPPED: SKIP: fixture missing dependency)' -or
                $lines[1] -cne 'SELFTEST-COUNT: 1') { throw 'HOST_SKIP_REMAINS_FAILURE' }
        } elseif ($anyFailure -or $lines.Count -ne 1 -or $lines[0] -cne 'SELFTEST-COUNT: 1') {
            throw 'HOST_VALID_MARKER_GRADED_ONCE'
        } else {
            $status = if ($variant -eq 'degraded') { ' -- DEGRADED (1 leg(s) not exercised here)' } else { '' }
            $expectedOk = "  ok    --catalog-selftest$status -- PASS assertions total=$catalogMinimum/$catalogMinimum"
            if ($okLines.Count -ne 1 -or $okLines[0].ToString() -cne $expectedOk) {
                throw "HOST_OK_LINE_REPORTS_ASSERTIONS: $variant"
            }
        }
        $checks++
    }
    $SelfTestFlags = $allFlags
    $markerFlags = @($SelfTestFlags.Keys | Where-Object { $SelfTestFlags[$_] })
    if ($floors.Count -ne $markerFlags.Count) { throw 'HOST_FLOOR_COVERAGE' }
    $progressRecords = @(
        '          simulated_day devenv picks=200 distinct=198 worst_repeat=2 from_smart=131'
        '          simulated_day excel picks=200 distinct=196 worst_repeat=2 from_smart=145'
        '          complete=True indexed=1500 of 1500 sawPartial=True sawPartialPick=False monotonic=True ms=827'
    )
    function Test-FloorMarker($Flag, [string[]]$Rows, $Expected, $ExpectedCount, $Label) {
        [IO.File]::WriteAllLines($markerPath, [string[]]($Rows + 'RESULT=PASS'))
        $counts = ''
        $verdict = @(Get-HostSelfTestFloorFailure $Flag $markerPath ([ref]$counts))
        if (($verdict -join '|') -cne $Expected -or $counts -cne " -- PASS assertions $ExpectedCount") {
            throw "$Label ($Flag): $($verdict -join ' | ') $counts"
        }
    }
    foreach ($flag in $markerFlags) {
        if (-not $floors.ContainsKey($flag)) { throw "HOST_FLOOR_COVERAGE: $flag" }
        $limits = @($floors[$flag])
        $minimum = $limits[0]
        if ($minimum -lt 1) { throw "HOST_FLOOR_COVERAGE: $flag" }
        $rows = @(foreach ($i in 1..$minimum) { "PASS: fixture check $i" })
        $short = @($rows | Select-Object -Skip 1)
        $below = $minimum - 1
        if ($limits.Count -eq 1) {
            Test-FloorMarker $flag $rows '' "total=$minimum/$minimum" HOST_FLOOR_BOUNDARY
            Test-FloorMarker $flag $short "$flag (marker has $below PASS: assertion lines, minimum $minimum)" "total=$below/$minimum" HOST_SHORT_MARKER_REFUSED
            $checks += 2
            continue
        }
        $engineMinimum = $limits[1]
        $engine = @(foreach ($i in 1..$engineMinimum) { "    PASS: engine check $i" })
        if ($flag -ceq '--fortunes-smart-progress-selftest') {
            $engine = @('    PASS: SmartFortunes.ProgressiveSelfTest (cold-cache progressive warm)')
        }
        $shortEngine = @($engine | Select-Object -Skip 1)
        $shortEngineCount = $engineMinimum - 1
        $details = @()
        if ($flag -ceq '--fortunes-smart-progress-selftest') { $details = $progressRecords }
        $expectedCounts = "wrapper=$minimum/$minimum engine=$engineMinimum/$engineMinimum"
        Test-FloorMarker $flag ($rows + $engine + $details) '' $expectedCounts HOST_SCOPED_FLOOR_BOUNDARY
        # One extra check in the other scope preserves the total at the boundary.
        Test-FloorMarker $flag ($rows + 'PASS: extra wrapper check' + $shortEngine + $details) "$flag (engine has $shortEngineCount PASS: assertion lines, minimum $engineMinimum)" "wrapper=$($minimum + 1)/$minimum engine=$shortEngineCount/$engineMinimum" HOST_SHORT_ENGINE_REFUSED
        Test-FloorMarker $flag ($short + $engine + '    PASS: extra engine check' + $details) "$flag (wrapper has $below PASS: assertion lines, minimum $minimum)" "wrapper=$below/$minimum engine=$($engineMinimum + 1)/$engineMinimum" HOST_SHORT_WRAPPER_REFUSED
        $checks += 3
        if ($flag -in @('--fortunes-engine-selftest', '--aibrain-selftest')) {
            $tiny = @(foreach ($i in 1..9) { "    PASS: engine check $i" })
            Test-FloorMarker $flag ($rows + $tiny) "$flag (engine has 9 PASS: assertion lines, minimum $engineMinimum)" "wrapper=$minimum/$minimum engine=9/$engineMinimum" HOST_TRUNCATED_ENGINE_REFUSED
            $checks++
        }
        if ($details.Count) {
            Test-FloorMarker $flag ($rows + '    PASS: other check' + $details) "$flag (expected one passing SmartFortunes.ProgressiveSelfTest from the engine)" $expectedCounts HOST_PROGRESS_PASS_REQUIRED
            $checks++
            foreach ($index in 0..2) {
                $remaining = @($details | Where-Object { $_ -cne $details[$index] })
                $expected = @('one simulated_day devenv record', 'one simulated_day excel record', 'one completed warm-progress record')[$index]
                Test-FloorMarker $flag ($rows + $engine + $remaining) "$flag (expected $expected from the engine)" $expectedCounts HOST_PROGRESS_EVIDENCE_REQUIRED
                $checks++
            }
        }
    }
} finally {
    [IO.Directory]::Delete($scratch, $true)
}
Write-Output "HostMarkerChecks=$checks"
