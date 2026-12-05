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

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('host-marker-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($scratch)
try {
    $LogDirectory = $scratch
    $desktopResourceWarningDirectory = $scratch
    $ExecutablePath = (Get-Process -Id $PID).Path
    $TimeoutSeconds = 15
    $stub = Join-Path $scratch 'write-marker.ps1'
    [IO.File]::WriteAllText($stub, @'
param([string]$Marker, [int]$Assertions)
$lines = @(for ($i = 0; $i -lt $Assertions; $i++) { "PASS: fixture check $i" })
[IO.File]::WriteAllLines($Marker, [string[]]($lines + @('catalog_parse=PASS', 'PASS: ', 'NOTE: PASS: no assertion', 'RESULT=PASS')))
'@)
    function Invoke-SelfTestChild($ExecutablePath, $Flag, $TimeoutSeconds, $StartOptions, $WarningLogDirectory) {
        if ($Flag -cne '--catalog-selftest') { throw "Unexpected stub flag $Flag." }
        & $ExecutablePath -NoProfile -NonInteractive -File $stub $markerPath $fixtureAssertions
        return [pscustomobject]@{ Exited = $true; ExitCode = $LASTEXITCODE; StopProblem = $null }
    }
    # Project one actual flag loop onto a console stand-in. The aggregate launcher's setup and sweep do not run.
    $allFlags = $SelfTestFlags
    $SelfTestFlags = [ordered]@{ '--catalog-selftest' = $allFlags['--catalog-selftest'] }
    $markerPath = Join-Path $scratch $SelfTestFlags['--catalog-selftest']
    $case = [scriptblock]::Create($loop.Extent.Text + [Environment]::NewLine + $countCheck.Extent.Text + [Environment]::NewLine + $summary.Extent.Text)
    foreach ($fixtureAssertions in @(0, 200)) {
        $gradedCount = 0
        $anyFailure = $false
        $lines = @(. $case)
        if ($fixtureAssertions -eq 0) {
            if (-not $anyFailure -or $lines.Count -ne 2 -or
                $lines[0] -cnotmatch '^SELFTEST-FAILURE: --catalog-selftest \(marker has 0 PASS: assertion lines, minimum [1-9][0-9]*\)$' -or
                $lines[1] -cne 'SELFTEST-COUNT: 1') {
                throw 'HOST_VERDICT_ONLY_MARKER_REFUSED: expected one failure naming --catalog-selftest and one graded flag.'
            }
        } elseif ($anyFailure -or $lines.Count -ne 1 -or $lines[0] -cne 'SELFTEST-COUNT: 1') {
            throw 'HOST_VALID_MARKER_GRADED_ONCE'
        }
        $checks++
    }
    $SelfTestFlags = $allFlags
    $tables = @($function.FindAll({ param($n) $n -is [Management.Automation.Language.HashtableAst] }, $true))
    if ($tables.Count -ne 1) { throw 'Expected one host assertion floor table.' }
    $floors = $tables[0].SafeGetValue()
    $markerFlags = @($SelfTestFlags.Keys | Where-Object { $SelfTestFlags[$_] })
    if ($floors.Count -ne $markerFlags.Count) { throw 'HOST_FLOOR_COVERAGE' }
    foreach ($flag in $markerFlags) {
        if (-not $floors.ContainsKey($flag) -or $floors[$flag] -lt 1) { throw "HOST_FLOOR_COVERAGE: $flag" }
        $assertions = @(foreach ($i in 1..$floors[$flag]) { "  PASS: fixture check $i" })
        [IO.File]::WriteAllLines($markerPath, [string[]]($assertions + 'RESULT=PASS'))
        if (Get-HostSelfTestFloorFailure $flag $markerPath) { throw "HOST_FLOOR_BOUNDARY: $flag" }
        $checks++
    }
} finally {
    [IO.Directory]::Delete($scratch, $true)
}
Write-Output "HostMarkerChecks=$checks"
