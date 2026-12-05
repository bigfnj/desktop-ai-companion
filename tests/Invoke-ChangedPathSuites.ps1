#requires -Version 5.1
<#
.SYNOPSIS
    Run only the suites a lane's changes can affect, or list them (N-tests-changed-path-map-01).

.DESCRIPTION
    For a lane in progress. It is NOT the gate: release qualification, tests\run-gate.ps1 and CI still run every suite.

    The range is -Base to the WORKING TREE, because the working tree is what the suites test: committed, staged and
    unstaged changes and untracked files all count. Pass the commit whose full gate passed, normally the master the
    lane branched from (git merge-base HEAD origin/master). Every run prints the resolved range, and warns when -Base is
    not an ancestor of that merge-base, because such a range leaves out commits the lane made.

    The map (tests\ChangedPathMap.ps1, its data in tests\changed-path-suites.psd1) is derived from the working tree on
    every run; nothing about it is committed. FAIL CLOSED: the full set is selected when the map is degraded (a project
    file that does not parse, an MSBuild property the table does not know, an Import of a wildcard or a folder, a path
    that is not plain, a suite entry or run step that is not tracked), when tests\run-gate.ps1 runs a script no suite
    runs, when -Base is missing or does not name a commit, when git fails, when nothing changed, and when a changed
    path is untracked, unmerged, unmapped, a deleted or renamed project file, a deleted path no rule places, or a path a
    hand rule marks FULL. A partial selection adds the suites every range runs and each selected suite's prerequisites
    (the build, for the suites that read its output). The table must list a prerequisite before the suite that needs
    it, since suites run in table order; a table with a later, self or cyclic prerequisite is refused, which is
    MAP-NOT-DERIVED below.

    FAIL LOUD on the map's own problems, whatever the range: a tracked path nothing places, a path placed by blanket
    rules alone that the table's BlanketOnly list leaves out, a pinned (Expect) placement that no longer holds, a
    degraded derivation, a gate step no suite runs, an unused hand rule, a reader no suite runs, or a map that could
    not be derived at all (MAP-NOT-DERIVED, with the first line of the reason). Each is printed as a
    PATHMAP-PROBLEM line naming its path, rule or step; the selection is unchanged, the selected suites still run, and
    the run then exits 1. They are the lines tests\Test-ChangedPathMap.ps1's live case fails on, so the lane that causes
    one is told, not the next person to touch the selector.

    The table models tests\run-gate.ps1 and the change-scope and changed-path-map checks. The CI-only steps of
    .github\workflows\build.yml (installer, NuGet packing, CI budget and the rest) are not in it: neither this runner nor
    the gate runs them, and every run says so.

    -ListOnly prints the selection and why, and runs nothing. Output, one line each:
        PATHMAP-RANGE base=<sha> head=<sha> commits=<n> plus=working-tree, or base=(none)|(unreadable) plus=nothing (...)
        PATHMAP-WARN <text>                                             (when -Base leaves out lane commits)
        PATHMAP-NOTE <text>                                             (the CI-only steps; an unchecked base)
        PATHMAP-SCOPE=<partial|full> reason=<text>
        PATHMAP-CHANGED <path> -> <suites|FULL (...)|ALWAYS-ONLY>      (the first 200)
        PATHMAP-SUITE <id> selected=<yes|no> why=<text>
        PATHMAP-SELECTED=<ids in gate order, or FULL (...) when there is no suite table>
        PATHMAP-PROBLEM <problem naming its path, rule or step>         (one per problem in the map)
        PATHMAP-PROBLEMS=<n> <text>                                     (when there is any)
    The exit code is 0 for either answer (the answer is the PATHMAP-SCOPE line), and 1 when the map has a problem.

    Without -ListOnly it runs the selection from the repository root, as run-gate.ps1 does: a partial one suite by suite
    in the gate's order, each judged the way run-gate.ps1 judges it, failures collected and a suite whose prerequisite
    failed reported as not run; the full set by running tests\run-gate.ps1 itself in a child of this PowerShell edition,
    then the suites the gate does not run. Exit 0 when every selected suite passed and the map has no problem, 1
    otherwise; each map problem is also a PATHMAP-FAILURE line.

    -PrintMap prints the whole derived map, one tab-separated line per tracked path (exit 1 when the derivation is
    degraded). -Explain <path>[,<path>...] prints how the map places each path, tracked or deleted. Both write nothing.

    Windows PowerShell 5.1 and PowerShell 7.

.EXAMPLE
    pwsh -NoProfile -File tests/Invoke-ChangedPathSuites.ps1 -Base (git merge-base HEAD origin/master) -ListOnly
.EXAMPLE
    pwsh -NoProfile -File tests/Invoke-ChangedPathSuites.ps1 -Base origin/master -SkipClean
.EXAMPLE
    pwsh -NoProfile -File tests/Invoke-ChangedPathSuites.ps1 -PrintMap
#>
[CmdletBinding()]
param(
    [string]$Base = '',
    [switch]$ListOnly,
    [switch]$SkipClean,
    [switch]$PrintMap,
    [string[]]$Explain = @(),
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Here, not in the param block: Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults.
if ([string]::IsNullOrEmpty($RepoRoot)) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
$RepoRoot = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')
. (Join-Path $PSScriptRoot 'ChangedPathMap.ps1')

if ($PrintMap) {
    $map = Get-ChangedPathMap $RepoRoot
    foreach ($item in $map.Degraded) { Write-Output ('PATHMAP-DEGRADED ' + $item) }
    foreach ($line in (ConvertTo-ChangedPathMapText $map).TrimEnd("`n").Split("`n")) { Write-Output $line }
    if ($map.Degraded.Count -gt 0) { exit 1 }
    exit 0
}

if ($Explain.Count -gt 0) {
    $map = Get-ChangedPathMap $RepoRoot
    foreach ($item in $map.Degraded) { Write-Output ('PATHMAP-DEGRADED ' + $item) }
    # Split on commas too: 'powershell -File' passes 'a,b' as one string, not as an array.
    foreach ($path in @($Explain | ForEach-Object { $_.Split(',') } | Where-Object { $_ })) {
        $normalized = $path.Replace('\', '/')
        # Only a relative ./ prefix goes, however often it repeats; a name that starts with a dot, such as
        # .github/workflows/changed-path-map.yml, keeps it, or the lookup tests another path (review D1).
        while ($normalized.StartsWith('./')) { $normalized = $normalized.Substring(2) }
        $tracked = $map.Entries.ContainsKey($normalized)
        $entry = if ($tracked) { $map.Entries[$normalized] } else { Resolve-PathMapAbsentPath $map $normalized }
        $status = Get-PathMapEntryStatus $entry
        $suites = (Get-PathMapOrderedSuites $map.Table $entry.Suites) -join ','
        Write-Output ('PATHMAP-EXPLAIN ' + $normalized + ' tracked=' + $(if ($tracked) { 'yes' } else { 'no' }) + ' status=' + $status +
            ' suites=' + $suites + ' basis=' + (@($entry.Basis) -join ','))
    }
    exit 0
}

$decision = Get-PathMapDecision $RepoRoot $Base
$range = $decision.Range
if ($null -ne $range) {
    Write-Output ('PATHMAP-RANGE base=' + $range.Base + ' head=' + $range.Head + ' commits=' + $range.Commits + ' plus=working-tree')
    if ($range.Warning) { Write-Output ('PATHMAP-WARN ' + $range.Warning) }
    if ($range.Note) { Write-Output ('PATHMAP-NOTE ' + $range.Note) }
}
else {
    # No range means no change was read, the working tree included (review F4).
    Write-Output ('PATHMAP-RANGE base=' + $(if ([string]::IsNullOrWhiteSpace($Base)) { '(none)' } else { '(unreadable)' }) + ' plus=nothing (no range, so no change was read, the working tree included)')
}
Write-Output 'PATHMAP-NOTE the CI-only steps of .github/workflows/build.yml are not in the suite table: neither this runner nor tests/run-gate.ps1 runs them'
Write-Output ('PATHMAP-SCOPE=' + $decision.Scope + ' reason=' + $decision.Reason)
for ($index = 0; $index -lt $decision.Paths.Count -and $index -lt 200; $index++) { Write-Output ('PATHMAP-CHANGED ' + $decision.Paths[$index]) }
$table = $null
if ($null -ne $decision.Map) { $table = $decision.Map.Table }
if ($null -ne $table) {
    foreach ($suite in $table.Suites) {
        $isSelected = @($decision.Selected) -contains $suite.Id
        $reason = if ($decision.Scope -eq 'full') { 'the full set' }
            elseif ($isSelected) { (@($decision.Why[$suite.Id]) -join '; ') }
            else { 'no changed path maps to it' }
        Write-Output ('PATHMAP-SUITE ' + $suite.Id + ' selected=' + $(if ($isSelected) { 'yes' } else { 'no' }) + ' why=' + $reason)
    }
}
# With no map there is no table to name the suites, so a full answer says so rather than print an empty list (review T4).
if ($decision.Scope -eq 'full' -and $null -eq $table) { Write-Output 'PATHMAP-SELECTED=FULL (every suite; the suite table could not be read, so none is named)' }
else { Write-Output ('PATHMAP-SELECTED=' + (@($decision.Selected) -join ',')) }
# The map's problems, every one naming its path (review R1). They leave the selection as it is: the selected suites still
# run, and the run fails after them, so the lane that caused a problem is the one told.
$problems = @($decision.Problems)
foreach ($problem in $problems) { Write-Output ('PATHMAP-PROBLEM ' + $problem) }
if ($problems.Count -gt 0) {
    Write-Output ('PATHMAP-PROBLEMS=' + $problems.Count + ' this run fails on them; tests/Test-ChangedPathMap.ps1 fails on the same lines, and -Explain <path> shows how a path is placed')
}
if ($ListOnly) {
    if ($problems.Count -gt 0) { exit 1 }
    exit 0
}

# WINDOWS POWERSHELL MUST NOT AUTOLOAD PWSH'S MODULES, the block tests\run-gate.ps1 opens with (RA-358), restored below.
$originalModulePath = $env:PSModulePath
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    $windowsModulePaths = @(($env:PSModulePath -split ';') | Where-Object { $_ -and $_ -match '(?i)windowspowershell' })
    foreach ($defaultModulePath in @((Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules'),
                                     (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules'))) {
        if (-not @($windowsModulePaths | Where-Object { $_ -ieq $defaultModulePath }).Count) { $windowsModulePaths += $defaultModulePath }
    }
    $env:PSModulePath = ($windowsModulePaths -join ';')
}

function Expand-PathMapToken([string]$Value) {
    $text = $Value
    if ($null -ne $table) {
        foreach ($key in @($table.RunTokens.Keys)) { $text = $text.Replace('{' + $key + '}', [string]$table.RunTokens[$key]) }
    }
    return $text.Replace('{RepoRoot}', $RepoRoot)
}

function Invoke-PathMapStep($Step, [bool]$EarlierFailed) {
    # One run step, judged the way tests\run-gate.ps1 judges the same section. Returns $null on a pass, else the failure.
    if ([bool](Get-PathMapValue $Step 'RequiresPrevious' $false) -and $EarlierFailed) { return 'not run: an earlier step of this suite failed' }
    $ps1 = [string](Get-PathMapValue $Step 'Ps1' '')
    if ($ps1) {
        $path = Join-Path $RepoRoot $ps1.Replace('/', '\')
        $parameters = @{}
        $rawParameters = Get-PathMapValue $Step 'Params' @{}
        foreach ($key in @($rawParameters.Keys)) {
            $value = $rawParameters[$key]
            if ($value -is [string]) { $value = Expand-PathMapToken $value }
            $parameters[[string]$key] = $value
        }
        if ([bool](Get-PathMapValue $Step 'CleanUnlessSkipClean' $false) -and -not $SkipClean) { $parameters['Clean'] = $true }
        $failurePrefix = [string](Get-PathMapValue $Step 'FailurePrefix' '')
        $countPrefix = [string](Get-PathMapValue $Step 'CountPrefix' '')
        $failures = New-Object 'Collections.Generic.List[string]'
        $count = 0
        try {
            # Streamed through ForEach-Object rather than assigned, so a script that throws at its end still shows the
            # lines it printed (run-gate.ps1's module self-test reason).
            & $path @parameters | ForEach-Object {
                $line = "$_"
                if ($failurePrefix -and $line.StartsWith($failurePrefix)) { $failures.Add($line.Substring($failurePrefix.Length)) }
                if ($countPrefix -and $line.StartsWith($countPrefix)) { $count = [int]$line.Substring($countPrefix.Length) }
                Write-Host $line
            }
        }
        catch { return ($ps1 + ': ' + $_.Exception.Message) }
        if ($failures.Count -gt 0) { return ($ps1 + ': ' + ($failures -join '; ')) }
        if ($countPrefix -and $count -le 0) { return ($ps1 + ' reported no ' + $countPrefix.Trim() + ' count, so it did not run') }
        return $null
    }
    $native = Expand-PathMapToken ([string](Get-PathMapValue $Step 'Native' ''))
    if (-not $native) { return 'a run step names neither Ps1 nor Native' }
    $command = $native
    if (-not [IO.Path]::IsPathRooted($native)) {
        $found = @(Get-Command -Name $native -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
        if ($null -eq $found) { return ($native + ' is not on PATH, so the step did not run') }
        $command = $found.Source
    }
    elseif (-not [IO.File]::Exists($native)) { return ($native + ' does not exist, so the step did not run') }
    $arguments = @(Get-PathMapValue $Step 'Args' @() | ForEach-Object { Expand-PathMapToken ([string]$_) })
    $stdout = New-Object 'Collections.Generic.List[string]'
    $exit = $null
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $command @arguments 2>&1 | ForEach-Object {
            if ($_ -is [Management.Automation.ErrorRecord]) { Write-Host ([string]$_.Exception.Message) }
            else { $stdout.Add("$_"); Write-Host "$_" }
        }
        $exit = $LASTEXITCODE
    }
    catch { return ($native + ' could not be started: ' + $_.Exception.Message) }
    finally { $ErrorActionPreference = $saved }
    if ($exit -ne 0) { return ([IO.Path]::GetFileName($native) + ' ' + (($arguments | Select-Object -First 2) -join ' ') + ' (exit ' + $exit + ')') }
    $assert = [string](Get-PathMapValue $Step 'HarnessAssert' '')
    if ($assert) {
        try {
            . (Join-Path $RepoRoot ([string](Get-PathMapValue $Step 'Helper' '')).Replace('/', '\'))
            $null = & $assert $stdout.ToArray()
        }
        catch { return ($assert + ': ' + $_.Exception.Message) }
    }
    return $null
}

function Invoke-PathMapSuite($Suite) {
    Write-Host ('=== ' + $Suite.Id + ' (' + $Suite.Gate + ')') -ForegroundColor Cyan
    $suiteFailures = New-Object 'Collections.Generic.List[string]'
    foreach ($step in $Suite.Run) {
        $failure = Invoke-PathMapStep $step ($suiteFailures.Count -gt 0)
        if ($null -ne $failure) { $suiteFailures.Add($failure) }
    }
    return , $suiteFailures.ToArray()
}

$failures = New-Object 'Collections.Generic.List[string]'
$ran = New-Object 'Collections.Generic.List[string]'
# From the repository root, as tests\run-gate.ps1 runs its sections, so a suite that reads a relative path reads the same one.
Push-Location -LiteralPath $RepoRoot
try {
    if ($decision.Scope -eq 'full') {
        Write-Host '=== the full set: tests\run-gate.ps1 in a child, then the suites the gate does not run' -ForegroundColor Cyan
        $shell = (Get-Process -Id $PID).Path
        $gateArguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $RepoRoot 'tests\run-gate.ps1'))
        if ($SkipClean) { $gateArguments += '-SkipClean' }
        $gateExit = $null
        $saved = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & $shell @gateArguments 2>&1 | ForEach-Object { Write-Host "$_" }
            $gateExit = $LASTEXITCODE
        }
        catch { $failures.Add('tests\run-gate.ps1 could not be started: ' + $_.Exception.Message) }
        finally { $ErrorActionPreference = $saved }
        $ran.Add('run-gate')
        if ($null -ne $gateExit -and $gateExit -ne 0) { $failures.Add('tests\run-gate.ps1 (exit ' + $gateExit + ')') }
        if ($null -eq $table) { $failures.Add('the suite table could not be read, so the suites the gate does not run were not run') }
        else {
            foreach ($suite in @($table.Suites | Where-Object { -not $_.InGate })) {
                foreach ($failure in (Invoke-PathMapSuite $suite)) { $failures.Add($suite.Id + ': ' + $failure) }
                $ran.Add($suite.Id)
            }
        }
    }
    else {
        $failedSuites = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
        foreach ($suite in $table.Suites) {
            if (@($decision.Selected) -notcontains $suite.Id) { continue }
            $blocked = @($suite.Needs | Where-Object { $failedSuites.Contains($_) })
            if ($blocked.Count -gt 0) {
                [void]$failedSuites.Add($suite.Id)
                $failures.Add($suite.Id + ': not run, it needs ' + ($blocked -join ', ') + ', which failed')
                continue
            }
            $suiteFailures = Invoke-PathMapSuite $suite
            $ran.Add($suite.Id)
            if ($suiteFailures.Count -gt 0) {
                [void]$failedSuites.Add($suite.Id)
                foreach ($failure in $suiteFailures) { $failures.Add($suite.Id + ': ' + $failure) }
            }
        }
    }
}
finally {
    $env:PSModulePath = $originalModulePath
    Pop-Location
}

Write-Output ('PATHMAP-RAN=' + ($ran -join ','))
foreach ($problem in $problems) { $failures.Add('the map: ' + $problem) }
if ($failures.Count -gt 0) {
    Write-Host 'CHANGED-PATH SUITES FAILED:' -ForegroundColor Red
    foreach ($failure in $failures) { Write-Output ('PATHMAP-FAILURE ' + $failure) }
    exit 1
}
Write-Host ('CHANGED-PATH SUITES PASSED (' + $decision.Scope + ': ' + ($ran -join ', ') + '). This is not the gate: release ' +
    'qualification, tests\run-gate.ps1 and CI run every suite.') -ForegroundColor Green
exit 0
