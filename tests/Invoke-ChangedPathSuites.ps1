#requires -Version 5.1
<#
.SYNOPSIS
    Run only the suites a lane's changes can affect, or list them (N-tests-changed-path-map-01).

.DESCRIPTION
    For a lane in progress. It is NOT the gate: release qualification, tests\run-gate.ps1 and CI still run every suite.

    The range is -Base to the WORKING TREE, because the working tree is what the suites test: committed, staged and
    unstaged changes and untracked files all count. Pass the commit whose full gate passed, normally the master the
    lane branched from (git merge-base HEAD origin/master).

    The map (tests\ChangedPathMap.ps1, its data in tests\changed-path-suites.psd1, its committed rendering in
    tests\changed-path-map.tsv) is re-derived from the working tree on every run. FAIL CLOSED: the full set is selected
    when the map is degraded (a project file that does not parse, an MSBuild property the table does not know, a path
    that is not plain, a suite entry or run step that is not tracked), when tests\run-gate.ps1 runs a script no suite
    runs, when the committed map differs from the derived one, when -Base is missing or does not name a commit, when git
    fails, when nothing changed, and when a changed path is untracked, unmerged, unmapped, a deleted or renamed project
    file, a deleted path no rule places, or a path a hand rule marks FULL. A partial selection adds the suites every
    range runs and each selected suite's prerequisites (the build, for the suites that read its output).

    -ListOnly prints the selection and why, and runs nothing. Output, one line each:
        PATHMAP-RANGE base=<sha> head=working-tree
        PATHMAP-SCOPE=<partial|full> reason=<text>
        PATHMAP-CHANGED <path> -> <suites|FULL (...)|ALWAYS-ONLY>      (the first 200)
        PATHMAP-STALE <-committed line|+derived line>                   (the first 20, when the map is stale)
        PATHMAP-SUITE <id> selected=<yes|no> why=<text>
        PATHMAP-SELECTED=<ids in gate order>
    The exit code is 0 for either answer; the answer is the PATHMAP-SCOPE line.

    Without -ListOnly it runs the selection: a partial one suite by suite in the gate's order, each judged the way
    run-gate.ps1 judges it, failures collected and a suite whose prerequisite failed reported as not run; the full set
    by running tests\run-gate.ps1 itself in a child of this PowerShell edition, then the suites the gate does not run.
    Exit 0 when every selected suite passed, 1 otherwise.

    -UpdateMap writes tests\changed-path-map.tsv from the working tree (exit 1, writing nothing, when the derivation is
    degraded). -Explain <path>[,<path>...] prints how the map places each path, tracked or deleted.

    Windows PowerShell 5.1 and PowerShell 7.

.EXAMPLE
    pwsh -NoProfile -File tests/Invoke-ChangedPathSuites.ps1 -Base (git merge-base HEAD origin/master) -ListOnly
.EXAMPLE
    pwsh -NoProfile -File tests/Invoke-ChangedPathSuites.ps1 -Base origin/master -SkipClean
.EXAMPLE
    pwsh -NoProfile -File tests/Invoke-ChangedPathSuites.ps1 -UpdateMap
#>
[CmdletBinding()]
param(
    [string]$Base = '',
    [switch]$ListOnly,
    [switch]$SkipClean,
    [switch]$UpdateMap,
    [string[]]$Explain = @(),
    [string]$RepoRoot = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Here, not in the param block: Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults.
if ([string]::IsNullOrEmpty($RepoRoot)) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
$RepoRoot = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')
. (Join-Path $PSScriptRoot 'ChangedPathMap.ps1')

if ($UpdateMap) {
    $map = Get-ChangedPathMap $RepoRoot
    if ($map.Degraded.Count -gt 0) {
        foreach ($item in $map.Degraded) { Write-Output ('PATHMAP-DEGRADED ' + $item) }
        Write-Output ('PATHMAP-UPDATE=refused reason=the derivation is degraded (' + $map.Degraded.Count + ' problem(s)); nothing was written')
        exit 1
    }
    $text = ConvertTo-ChangedPathMapText $map
    $target = Join-Path $RepoRoot ($script:PathMapFileRelative.Replace('/', '\'))
    [IO.File]::WriteAllText($target, $text, (New-Object Text.UTF8Encoding($false)))
    $unmapped = @($map.Context.Tracked | Where-Object { (Get-PathMapEntryStatus $map.Entries[$_]) -eq 'UNMAPPED' })
    foreach ($path in $unmapped) { Write-Output ('PATHMAP-UNMAPPED ' + $path) }
    Write-Output ('PATHMAP-UPDATE=written paths=' + $map.Context.Tracked.Count + ' unmapped=' + $unmapped.Count + ' file=' + $script:PathMapFileRelative)
    exit 0
}

if ($Explain.Count -gt 0) {
    $map = Get-ChangedPathMap $RepoRoot
    foreach ($item in $map.Degraded) { Write-Output ('PATHMAP-DEGRADED ' + $item) }
    # Split on commas too: 'powershell -File' passes 'a,b' as one string, not as an array.
    foreach ($path in @($Explain | ForEach-Object { $_.Split(',') } | Where-Object { $_ })) {
        $normalized = $path.Replace('\', '/').TrimStart('.', '/')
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
Write-Output ('PATHMAP-RANGE base=' + $(if ($decision.Base) { $decision.Base } else { '(none)' }) + ' head=working-tree')
Write-Output ('PATHMAP-SCOPE=' + $decision.Scope + ' reason=' + $decision.Reason)
for ($index = 0; $index -lt $decision.Paths.Count -and $index -lt 200; $index++) { Write-Output ('PATHMAP-CHANGED ' + $decision.Paths[$index]) }
for ($index = 0; $index -lt $decision.Stale.Count -and $index -lt 20; $index++) { Write-Output ('PATHMAP-STALE ' + $decision.Stale[$index]) }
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
Write-Output ('PATHMAP-SELECTED=' + (@($decision.Selected) -join ','))
if ($ListOnly) { exit 0 }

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
finally { $env:PSModulePath = $originalModulePath }

Write-Output ('PATHMAP-RAN=' + ($ran -join ','))
if ($failures.Count -gt 0) {
    Write-Host 'CHANGED-PATH SUITES FAILED:' -ForegroundColor Red
    foreach ($failure in $failures) { Write-Output ('PATHMAP-FAILURE ' + $failure) }
    exit 1
}
Write-Host ('CHANGED-PATH SUITES PASSED (' + $decision.Scope + ': ' + ($ran -join ', ') + '). This is not the gate: release ' +
    'qualification, tests\run-gate.ps1 and CI run every suite.') -ForegroundColor Green
exit 0
