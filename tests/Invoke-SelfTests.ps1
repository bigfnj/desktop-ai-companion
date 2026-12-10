#requires -Version 5
<#
.SYNOPSIS
    Run every product self-test flag against a built executable, and report which ones did not
    actually run. Shared by tests\run-gate.ps1 and .github\workflows\build.yml.

.DESCRIPTION
    THIS FILE EXISTS TO KILL A DRIFT. The flag list, the marker map and the skip detection used to
    live in run-gate.ps1, with build.yml carrying its own copy of the flag list under a comment
    reading "Keep in sync with tests\run-gate.ps1". That is an instruction to a human, and it
    drifted exactly as you would expect: the two flag LISTS stayed equal, while the marker map and
    the skip detection existed only in the gate. So CI ran all eighteen flags and checked nothing
    but their exit codes -- and a self-test whose module folder is missing SKIPS and exits 0, which
    reads as success. Ten of the eighteen were in that category.

    That is the precise failure run-gate.ps1's own doc block was written about, closed locally and
    left open in the one place that gates every pull request.

    Dot-sourcing a shared helper rather than duplicating a table is the existing house pattern:
    packaging\StagingPathSafety.ps1 and packaging\WixToolchainPolicy.ps1 each have several callers.

    Every child runs with a PRIVATE TEMP: the log directory below is handed to the exe as TEMP/TMP.
    The marker names are fixed by the flag and the exe writes them under Path.GetTempPath(), so two
    same-user runners on one box -- the gate in the main checkout and a worktree's gate or a mutation
    harness -- shared one path and could grade each other's build in the ~10-35 ms between the
    exe's write and this script's read (F418, measured 2026-09-29). The wider overlaps already
    failed safe as "wrote no marker file"; this closes the narrow one.

.PARAMETER ExecutablePath
    The built DesktopAICompanion.exe.

.PARAMETER OutputRoot
    The build output root holding modules\<id>. When supplied, every module named in
    $RequiredModules must be present, because a self-test whose module folder is absent skip-PASSES
    and a build that silently produced no modules would otherwise look identical to a clean run.

.PARAMETER LogDirectory
    Where to put captured child output and where the child writes its markers: it is ALSO the
    child's TEMP for the duration of the run. Defaults to a fresh dp-str-<12 hex> directory under
    $env:TEMP (short on purpose: see the SHORT NAME comment at the assignment; this text named a
    dp-selftests-run-<guid> the code never created, R-059), removed at the end when every flag passed
    and kept when one did not. The kept path is printed on the console ("child logs and markers kept
    for inspection"), and the next run's sweep removes any dp-* directory older than an hour, so that
    console line, not a search by prefix, is how to find kept logs.

.PARAMETER TimeoutSeconds
    How long one flag may run before it is killed and reported as a failure. Default 180.

.PARAMETER UseCiInheritedEnvironment
    On GitHub Actions, leave the data-root and no-real-input settings as supplied by the job.
    The marker TEMP and TMP still point at this run's log directory.

.OUTPUTS
    One line per failure, each prefixed with the literal SELFTEST-FAILURE: sentinel. No failures
    means no such line. Progress is written with Write-Host.

    The sentinel exists because "progress on the host stream, failures on the pipeline" is an
    IMPLICIT contract that only holds while the caller is PowerShell and can tell the two streams
    apart. Invoke it from anything else -- a python harness, a CI shell step that pipes -- and
    Write-Host collapses onto stdout, so every progress line reads as a failure. That happened on
    the first attempt to test this script and made a clean baseline look like nineteen failures.
    A sentinel is unambiguous from any caller and in any redirection.

    $failures = @(& .\Invoke-SelfTests.ps1 ... | Where-Object { $_ -like 'SELFTEST-FAILURE:*' })

.EXAMPLE
    $failures = @(& tests\Invoke-SelfTests.ps1 -ExecutablePath $exe -OutputRoot $outputRoot |
        Where-Object { $_ -like 'SELFTEST-FAILURE:*' })
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ExecutablePath,
    [string]$OutputRoot,
    [string]$LogDirectory,
    # Per flag. The wait was unbounded until 2026-09-30, so a self-test that hung -- a modal dialog
    # reached by regression in --wpf-options-selftest, a device open that never returns in
    # --audio-selftest -- blocked the local gate for ever and CI until its 30-minute job timeout, with
    # no failure line naming the flag (F398). Test-ModuleSelfTests.ps1 already carried this bound.
    [int]$TimeoutSeconds = 180,
    [switch]$UseCiInheritedEnvironment
)

Set-StrictMode -Version Latest
if ($UseCiInheritedEnvironment -and -not [string]::Equals($env:GITHUB_ACTIONS, 'true', [StringComparison]::Ordinal)) {
    throw '-UseCiInheritedEnvironment requires GITHUB_ACTIONS=true.'
}
. (Join-Path $PSScriptRoot 'SelfTestDesktopResource.ps1')
. (Join-Path $PSScriptRoot 'SelfTestChildEnvironment.ps1')
if ($UseCiInheritedEnvironment) {
    Assert-SelfTestInheritedDataRoot -ExecutablePath $ExecutablePath
    Write-Host 'CI self-tests inherit DESKTOP_AI_COMPANION_DATA_ROOT and DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT from the workflow.'
}

# Every failure line carries this. See .OUTPUTS for why a sentinel rather than the pipeline.
$FailurePrefix = 'SELFTEST-FAILURE: '
# A caller grades the failure lines and this final count of flags with a verdict.
$CountPrefix = 'SELFTEST-COUNT: '
$gradedCount = 0

# One directory per run, and it is ALSO the child's TEMP (set below, before the loop). The markers
# are written by the exe under Path.GetTempPath() and read from $LogDirectory, two things that only
# ever agreed because both defaulted to %TEMP%: a caller's -LogDirectory used to be silently ignored
# by the exe, which then wrote its markers somewhere this script never looked. The dp- prefix means an
# aged leftover -- a run killed half-way, a red run's kept directory -- is collected by the sweep at
# the end of the next run.
#
# SHORT NAME, DELIBERATELY. Test-ModuleSelfTests.ps1 went red under a 'dp-module-selftests-run-<32 hex>'
# directory: the fortunes VectorCache replace-fallback probe builds a temp path ~150 characters below
# TEMP and ends in a MoveFileEx P/Invoke with no long-path prefix, so a TEMP of 107 characters put it
# at MAX_PATH and the save was lost (measured 2026-09-29; filed as a Fortunes/ModuleKit item). A
# runner must not fail a self-test on a path length it never sees in production.
$autoLogDirectory = [string]::IsNullOrWhiteSpace($LogDirectory)
if ($autoLogDirectory) {
    $LogDirectory = Join-Path $env:TEMP ('dp-str-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
}
# Keep only the small warning log beside auto-cleaned scratch. An explicit log directory owns its logs.
$desktopResourceWarningDirectory = if ($autoLogDirectory) { $LogDirectory + '-warnings' } else { $LogDirectory }

# Every module whose self-test can skip-PASS when its folder is absent. blinkingled and agentflow
# were added 2026-09-17; reminder and remembrance were absent until 2026-08-27, so either could have
# vanished from the build unnoticed for months.
$RequiredModules = @(
    'testmodule', 'fortunes', 'aibrain', 'petstudio',
    'reminder', 'remembrance', 'blinkingled', 'agentflow', 'agentbroker'
)

# Flag -> the marker file it writes, or $null when it writes none.
#
# A marker is what lets a SKIP be detected: the runner deletes it first, then requires it to exist
# afterwards and to carry no SKIP line. Every entry below was verified against the source that
# writes it before being registered here, because registering a marker for a self-test that writes
# none turns the gate red on "wrote no marker".
#
# $null is correct for exactly two of them: --security-selftest writes to stdout only and
# --traywatcher-selftest writes nothing, and neither has a skip path.
# --desktopwindows-selftest likewise writes no marker; it is in this table at all because it had NO
# CALLER ANYWHERE until 2026-09-17, while the monitor-attribution code it covers is live and feeds
# the module ABI through DesktopWindows.Snapshot.
$SelfTestFlags = [ordered]@{
    '--security-selftest'                = $null
    '--catalog-selftest'                 = 'dp-catalog-selftest.txt'
    '--fullscreen-selftest'              = 'dp-fullscreen-selftest.txt'
    '--desktopwindows-selftest'          = $null
    '--pettyperegistry-selftest'         = 'dp-pettyperegistry-selftest.txt'
    '--pet-roster-selftest'              = 'dp-pet-roster-selftest.txt'
    '--startup-exit-selftest'            = 'dp-startup-exit-selftest.txt'
    '--fatal-exit-selftest'              = 'dp-fatal-exit-selftest.txt'
    '--hardening-selftest'               = 'dp-hardening-selftest.txt'
    '--audio-selftest'                   = 'dp-audio-selftest.txt'
    '--module-host-selftest'             = 'dp-module-host-selftest.txt'
    '--fortunes-selftest'                = 'dp-fortunes-selftest.txt'
    '--fortunes-engine-selftest'         = 'dp-fortunes-engine-selftest.txt'
    '--aibrain-selftest'                 = 'dp-aibrain-selftest.txt'
    '--petstudio-selftest'               = 'dp-petstudio-selftest.txt'
    '--wpf-options-selftest'             = 'dp-wpf-options-selftest.txt'
    # BUG-001's recovery wiring: the TaskbarCreated listener and the WM_CLOSE orderly exit. Both
    # fail SILENTLY when got wrong (a message-only window is never sent the shell broadcast), so
    # they are asserted rather than eyeballed.
    '--traywatcher-selftest'             = $null
    '--fortunes-smart-progress-selftest' = 'dp-fortunes-smart-progress-selftest.txt'
    # Questions by the clock (app 1.6.0, lane feature/tray-questions): the rules, the queue against a fake clock, the
    # card's placement on every taskbar edge and DPI, a real card window, and that no log line carries question text.
    '--trayquestions-selftest'           = 'dp-trayquestions-selftest.txt'
    # Tick companions in real windows (the Shimeji runtime, lane feature/shimeji-host-runtime): placement at anchor minus
    # image anchor, hiding for an image-less pose, a birth opening a window, SelfDestruct closing one, a press entering
    # Dragged. Drawn at opacity 0, so nothing appears on the desktop.
    '--shimeji-window-selftest'          = 'dp-shimeji-window-selftest.txt'
    # NO --module-selftest=<id> ROWS. The convention-based module self-tests (the host loading a
    # module through the REAL loader and calling its public static bool SelfTest) ran here for four
    # modules from 2026-09-17 and, from 2026-09-27, ran AGAIN for all seven covered modules in
    # tests\Test-ModuleSelfTests.ps1, which both the gate and CI call right after this script. That
    # was ~12.5 s of duplicated work per run and two chances for one flake to redden a gate (F397).
    # The second runner is the stronger one -- it grades SKIP lines, a PASS with no assertions, a
    # marker that could not be deleted, a timeout, and the exact failure set of every uncovered
    # module -- so the rows came out of here. $RequiredModules above still guards every module
    # folder, because the flags that remain load modules too.
}

# See F-C17 in BACKLOG.md for the host assertion-floor requirement.
# Pairs give wrapper and engine floors in that order. The OK line reports actual/minimum before marker cleanup.
function Get-HostSelfTestFloorFailure([string]$Flag, [string]$MarkerPath, [ref]$Census) {
    $floors = @{
        '--catalog-selftest' = 200                # Source lower bound from catalog and library checks.
        '--fullscreen-selftest' = 33              # Source lower bound from FullscreenScan.Expect calls.
        '--pet-roster-selftest' = 5
        '--startup-exit-selftest' = 6
        '--fatal-exit-selftest' = 16
        '--pettyperegistry-selftest' = 59         # Source lower bound from CompanionTypeRegistrySelfTest.
        '--hardening-selftest' = 300              # Source lower bound from RuntimeHardeningSelfTest.
        '--audio-selftest' = 90                   # Source lower bound from AudioOutputSelfTest and its fixed input tables.
        '--module-host-selftest' = 200            # Source lower bound from ModuleHostSelfTest and its required helpers.
        '--fortunes-selftest' = 16                # Source lower bound from FortunesModuleSelfTest.
        '--fortunes-engine-selftest' = 9, 70      # Source lower bounds from FortunesEngineSelfTest and FortuneEngineProbe.Run.
        '--aibrain-selftest' = 8, 60              # Source lower bounds from AiBrainModuleSelfTest and AiEngineProbe.Run.
        '--petstudio-selftest' = 40               # Source lower bound from PetStudioModuleSelfTest and its required helpers.
        '--wpf-options-selftest' = 325            # Source lower bound from WpfOptionsSelfTest and its required helpers.
        '--fortunes-smart-progress-selftest' = 9, 1 # Source lower bounds from FortunesEngineSelfTest and FortuneEngineProbe.RunProgressive.
        '--trayquestions-selftest' = 48           # Source lower bound from TrayQuestionsSelfTest.Rules and Arbiter.
        '--shimeji-window-selftest' = 300         # Source lower bound from the window and sound self-tests.
    }
    if (-not $floors.ContainsKey($Flag)) { return "$Flag (marker has no recorded assertion floor)" }
    $lines = [IO.File]::ReadAllLines($MarkerPath)
    $assertions = @($lines -cmatch '^\s*(?:\[[^\]]+\]\s*)?PASS:\s*\S')
    $limits = @($floors[$Flag])
    $minimum = $limits[0]
    $count = $assertions.Count
    $scope = 'marker'
    if ($limits.Count -eq 2) {
        # Both host wrappers write their own results at column zero and indent the engine report four spaces.
        $count = @($assertions -cmatch '^PASS:').Count
        $scope = 'wrapper'
        $engineCount = @($assertions -cmatch '^ {4,}PASS:').Count
        $Census.Value = " -- PASS assertions wrapper=$count/$minimum engine=$engineCount/$($limits[1])"
        if ($engineCount -lt $limits[1]) { return "$Flag (engine has $engineCount PASS: assertion lines, minimum $($limits[1]))" }
    } else {
        $Census.Value = " -- PASS assertions total=$count/$minimum"
    }
    if ($count -lt $minimum) { return "$Flag ($scope has $count PASS: assertion lines, minimum $minimum)" }
    if ($Flag -ceq '--fortunes-smart-progress-selftest') {
        # This engine emits one assertion and folds the two 200-pick days and the final warm-progress record.
        if (@($lines -ceq '    PASS: SmartFortunes.ProgressiveSelfTest (cold-cache progressive warm)').Count -ne 1) {
            return "$Flag (expected one passing SmartFortunes.ProgressiveSelfTest from the engine)"
        }
        foreach ($app in @('devenv', 'excel')) {
            $day = "^ {10}simulated_day $app picks=200 distinct=\d+ worst_repeat=\d+ from_smart=\d+$"
            if (@($lines -cmatch $day).Count -ne 1) { return "$Flag (expected one simulated_day $app record from the engine)" }
        }
        $complete = '^ {10}complete=True indexed=[1-9]\d* of [1-9]\d* sawPartial=True sawPartialPick=(?:True|False) monotonic=True ms=\d+$'
        if (@($lines -cmatch $complete).Count -ne 1) { return "$Flag (expected one completed warm-progress record from the engine)" }
    }
}

# A hosted runner discards its private TEMP after the job. On a failed run, keep the
# original marker bytes for registered selectors that actually ran. Publish the path
# only after the complete set has been moved to a fresh destination.
function Copy-HostSelfTestMarkers([string]$LogDirectory, [string]$Destination, [ValidatePattern('\Adp-[^\\/:*?"<>|\x00-\x1f]+\.txt\z')][string[]]$Names) {
    $target = [IO.Path]::GetFullPath($Destination)
    $staging = Join-Path ([IO.DirectoryInfo]::new($target).Parent.FullName) ('.host-selftest-' + [guid]::NewGuid().ToString('N'))
    $copied = 0
    New-Item -ItemType Directory -Path $staging -ErrorAction Stop | Out-Null
    try {
        foreach ($name in $Names) {
            $source = Join-Path $LogDirectory $name
            if (-not [IO.File]::Exists($source)) { continue }
            if ([IO.File]::GetAttributes($source) -band [IO.FileAttributes]::ReparsePoint) { continue }
            [IO.File]::Copy($source, (Join-Path $staging $name))
            $copied++
        }
        if ($copied) {
            [IO.Directory]::Move($staging, $target)
            if ($env:GITHUB_OUTPUT) {
                [IO.File]::AppendAllText($env:GITHUB_OUTPUT, 'host_marker_directory=' + $target + [Environment]::NewLine)
            }
        } else {
            Write-Warning 'The failed host run produced no registered marker files to upload.'
        }
    } finally {
        if ([IO.Directory]::Exists($staging)) {
            foreach ($name in $Names) { [IO.File]::Delete((Join-Path $staging $name)) }
            [IO.Directory]::Delete($staging)
        }
    }
}

if (-not (Test-Path -LiteralPath $ExecutablePath)) {
    Write-Output ($FailurePrefix + "the executable is missing: $ExecutablePath")
    Write-Output ($CountPrefix + $gradedCount)
    return
}

$anyFailure = $false
if ($OutputRoot) {
    foreach ($moduleId in $RequiredModules) {
        # The DLL, not the folder. Checking the directory is what let a stale build keep the gate
        # green: under the documented `run-gate.ps1 -SkipClean` the previous build's output is still
        # on disk, so a module whose .csproj moved -- and which therefore was not compiled at all --
        # still had its folder, still loaded its OLD DLL, and still printed ok. build.ps1 now refuses
        # to start with a missing project; this is the second half, for the case where the project
        # exists but its output did not land.
        $moduleDirectory = Join-Path $OutputRoot (Join-Path 'modules' $moduleId)
        if (-not (Test-Path -LiteralPath $moduleDirectory)) {
            Write-Output ($FailurePrefix + "module '$moduleId' is missing from the build output; its self-test would skip-pass")
            $anyFailure = $true
            continue
        }
        # Anchored on the .deps.json, which names the module's OWN assembly. Counting *.dll is not
        # enough: a module folder normally also carries DesktopAICompanion.ModuleKit.dll, so a folder
        # whose module DLL is gone still holds one and an any-DLL count passes.
        #
        # AN EMPTY SET IS AN ANSWER, NOT A SKIP. This loop used to contribute nothing at all when a
        # folder held no *.deps.json -- which is the "a check that ran nothing reported success"
        # shape this whole file exists to kill, sitting inside it.
        #
        # And it fires for real: modules\TestModule\TestModule.csproj sets
        # GenerateDependencyFile=false and testmodule IS in $RequiredModules, so the loop no-opped on
        # one of the eight on every run. That is also why a blanket "no deps file = failure" floor is
        # the WRONG fix -- it would red the gate immediately on a module that is correct. The opt-out
        # is named here instead, so adding a second one is a deliberate edit rather than a silent
        # gap. testmodule also carries no ModuleKit.dll (it references only Contracts, with
        # Private="false"), which is why the comment above says "normally".
        $depsOptOut = @('testmodule')
        $depsFiles = @(Get-ChildItem -LiteralPath $moduleDirectory -Filter '*.deps.json' -File -ErrorAction SilentlyContinue)
        if ($depsFiles.Count -eq 0) {
            if ($depsOptOut -notcontains $moduleId) {
                Write-Output ($FailurePrefix + "module '$moduleId' has no *.deps.json in the build output, so nothing here can confirm its own assembly was built; add it to `$depsOptOut only if the project sets GenerateDependencyFile=false on purpose")
                $anyFailure = $true
            }
        }
        elseif ($depsOptOut -contains $moduleId) {
            # The opt-out went stale: the project now emits a deps file, so the exemption is hiding a
            # check that could run.
            Write-Output ($FailurePrefix + "module '$moduleId' is listed in `$depsOptOut but DOES emit $($depsFiles[0].Name); remove it from the opt-out so its assembly is checked")
            $anyFailure = $true
        }
        foreach ($deps in $depsFiles) {
            $assemblyName = $deps.Name -replace '\.deps\.json$', ''
            if (-not (Test-Path -LiteralPath (Join-Path $moduleDirectory ($assemblyName + '.dll')))) {
                Write-Output ($FailurePrefix + "module '$moduleId' has $($deps.Name) but no $assemblyName.dll; it was not built into the output and its self-test would load nothing or a stale copy")
                $anyFailure = $true
            }
        }
    }
}

Write-Host ('=== app self-tests ({0} flags)' -f $SelfTestFlags.Count) -ForegroundColor Cyan
# Start-Process has no -Environment under Windows PowerShell 5.1 (this file is #requires -Version 5),
# so the child's TEMP/TMP are set on THIS process, inherited by every child, and restored in the
# finally. Path.GetTempPath() reads TMP first, then TEMP, so both move: the markers, the
# SelfTestScratch roots and ModuleKit's temp fallbacks all land in $LogDirectory.
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null
$childEnvironment = $null
$ranMarkers = [Collections.Generic.List[string]]::new()
$unconfirmedChild = $false
try {
    $env:TEMP = $LogDirectory
    $env:TMP = $LogDirectory
    if (-not $UseCiInheritedEnvironment) {
        $childEnvironment = Enter-SelfTestChildEnvironment -MarkerDirectory $LogDirectory -ExecutablePath $ExecutablePath
    }
    foreach ($flag in $SelfTestFlags.Keys) {
        $marker = $SelfTestFlags[$flag]
        $census = ''
        $markerPath = $null
        if ($marker) {
            $markerPath = Join-Path $LogDirectory $marker
            # [IO.File]::Delete rather than Remove-Item, and no Test-Path guard (Delete is a no-op on a
            # missing file). Remove-Item still performs ~ home-directory expansion even under
            # -LiteralPath, so it fails outright when the temp path contains a tilde -- the norm on
            # Windows whenever the account name exceeds 8 characters and TEMP holds the 8.3 short form.
            # It reported "An object at the specified path does not exist" for a path Test-Path had just
            # confirmed existed. Latent until the SECOND run on such a box, because run one has no
            # marker to delete, which is why it survived unnoticed.
            #
            # CAUGHT, then ASSERTED, the shape Test-ModuleSelfTests.ps1 settled on. An unguarded Delete
            # under the caller's $ErrorActionPreference = 'Stop' escaped this script as a raw exception
            # and took run-gate.ps1 down with it -- no GATE FAILED summary, every later section skipped
            # -- while an ad-hoc run under the default preference sailed past the failed delete and
            # graded the PREVIOUS run's marker as this one's (F407). The Test-Path after the catch is
            # the half that matters: swallowing the exception alone would turn the abort into that
            # silent stale grading.
            try { [System.IO.File]::Delete($markerPath) } catch { }
            if (Test-Path -LiteralPath $markerPath) {
                $anyFailure = $true
                Write-Output ($FailurePrefix + ('{0} (stale marker could not be deleted, so any verdict would be the previous run''s: {1})' -f $flag, $markerPath))
                Write-Host ('  FAIL  {0} -- stale marker' -f $flag) -ForegroundColor Red
                $gradedCount++
                continue
            }
        }

        $log = Join-Path $LogDirectory ('dp-gate-' + $flag.Trim('-') + '.log')
        try {
            $options = @{ NoNewWindow = $true; RedirectStandardOutput = $log; RedirectStandardError = "$log.err" }
            $child = Invoke-SelfTestChild -ExecutablePath $ExecutablePath -Flag $flag -TimeoutSeconds $TimeoutSeconds -StartOptions $options -WarningLogDirectory $desktopResourceWarningDirectory
        }
        catch {
            $anyFailure = $true
            Write-Output ($FailurePrefix + ('{0} (could not run: {1})' -f $flag, $_.Exception.Message))
            Write-Host ('  FAIL  {0} -- could not run' -f $flag) -ForegroundColor Red
            $gradedCount++
            continue
        }
        if ($marker) { $ranMarkers.Add($marker) }
        if (-not $child.Exited) {
            $anyFailure = $true
            if ($child.StopProblem) { $unconfirmedChild = $true }
            $stopStatus = if ($child.StopProblem) { $child.StopProblem } else { 'killed' }
            Write-Output ($FailurePrefix + ('{0} (did not exit in {1} s; {2})' -f $flag, $TimeoutSeconds, $stopStatus))
            Write-Host ('  FAIL  {0} -- did not exit in {1} s' -f $flag, $TimeoutSeconds) -ForegroundColor Red
            foreach ($logPath in @($log, "$log.err")) {
                if (-not (Test-Path -LiteralPath $logPath)) { continue }
                Get-Content -LiteralPath $logPath | Select-Object -Last 20 | ForEach-Object { Write-Host "        $_" }
            }
            $gradedCount++
            continue
        }

        if ($child.ExitCode -ne 0) {
            $anyFailure = $true
            Write-Output ($FailurePrefix + ('{0} (exit {1})' -f $flag, $child.ExitCode))
            Write-Host ('  FAIL  {0}' -f $flag) -ForegroundColor Red
            # THE FAILING LINES FIRST, then the tail.
            #
            # The tail alone is not a diagnosis. SelfTestProbe appends each result WHERE IT
            # HAPPENS, so in a suite of a hundred-odd assertions the one that failed is usually
            # nowhere near the end -- and the last 40 lines are then forty passes and a summary
            # saying something failed, without saying what. That is exactly what CI reported for
            # --module-selftest=agentflow on 2026-09-21: RESULT=FAIL over a window containing no
            # FAIL line at all, which is unactionable from a log nobody can re-run locally.
            #
            # Capped, because a module that fails every assertion must not print a thousand
            # lines into a CI log; the tail still follows for context.
            foreach ($logPath in @($log, "$log.err")) {
                if (-not (Test-Path -LiteralPath $logPath)) { continue }
                $lines = @(Get-Content -LiteralPath $logPath)
                # A record starts the line, after an optional [suite] tag and an optional upper-case
                # suite prefix ("CACHE EXC:", "IMPORT CLEANUP EXC:"; FortuneEngineProbe.IsSubReportFailure
                # counts those as failures). A NOTE or a sentence that quotes FAIL: is not a record.
                # ModuleHost also writes "EXC (section): ...", and SecuritySelfTest writes "[FAIL] name".
                $bad = @($lines | Select-String -Pattern @(
                    '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):'
                    '^\s*(?-i:EXC) \([^()]+\):'
                    '^\s*(?-i:\[FAIL\])\s+\S'
                ))
                if ($bad.Count -gt 0) {
                    Write-Host ("        ---- {0} failing line(s) ----" -f $bad.Count)
                    foreach ($line in ($bad | Select-Object -First 25)) {
                        Write-Host ("        {0}" -f $line.Line)
                    }
                    if ($bad.Count -gt 25) {
                        Write-Host ("        ... and {0} more" -f ($bad.Count - 25))
                    }
                    Write-Host "        ---- tail ----"
                }
                $lines | Select-Object -Last 40 | ForEach-Object { Write-Host "        $_" }
            }
            $gradedCount++
            continue
        }

        if ($markerPath) {
            if (-not (Test-Path -LiteralPath $markerPath)) {
                $anyFailure = $true
                Write-Output ($FailurePrefix + ('{0} (wrote no marker file)' -f $flag))
                Write-Host ('  FAIL  {0} -- no marker' -f $flag) -ForegroundColor Red
                $gradedCount++
                continue
            }
            # Leading whitespace AND an optional '[<id>] ' tag, because two report writers reshape the
            # lines they re-emit: AiBrainModuleSelfTest indents the engine probe's report by four
            # spaces, and ModuleConventionSelfTest prefixes every module line with '  [<id>] '
            # (ModuleConventionSelfTest.cs:170). SelfTestProbe.Skip() writes a bare 'SKIP: ' with no
            # indent of its own, so whatever the re-emitter puts in front of it is all that stands
            # between a skip and this pattern.
            #
            # History, because the second half of it is the interesting part. Until 2026-09-17 this was
            # '^SKIP:', which missed BOTH shapes: AiEngineProbe's two real skips -- the DPAPI round-trip
            # and the Windows OCR recognizer its own comment calls "the standing proof that the WinRT
            # projection resolves there" -- were invisible, so a machine lacking either ran fewer
            # assertions and printed ok. That day's fix to '^\s*SKIP:' recovered the four-space case and
            # its comment claimed the '[<id>] ' case too. It did not: after \s* the next character is
            # '[', not 'S'. So for the FOUR convention-based flags -- reminder, remembrance,
            # blinkingled, agentflow, i.e. every module that reaches the gate through the real loader --
            # SelfTestProbe.Skip()'s promise that the gate fails on a skip stayed false for another day.
            # Caught 2026-09-18 by running the pattern against the three real line shapes instead of
            # re-reading the comment. A regex is worth about as much as the input you tested it on.
            $skips = @(Select-String -LiteralPath $markerPath -Pattern '^\s*(\[[^\]]*\]\s*)?SKIP:')
            if ($skips.Count -gt 0) {
                $anyFailure = $true
                Write-Output ($FailurePrefix + ('{0} (SKIPPED: {1})' -f $flag, $skips[0].Line.Trim()))
                Write-Host ('  FAIL  {0} -- skipped, did not actually run' -f $flag) -ForegroundColor Red
                $gradedCount++
                continue
            }
            # A FAIL: or EXC: line under exit 0 is not a pass either (R-063): a Check() whose bool was never
            # folded into ok, or a probe that threw after the verdict was decided, exits 0 and writes
            # RESULT=PASS over the line that says what failed. Until 2026-09-30 the exit code was the only
            # thing this runner and CI read, so such a marker was `ok` here and green on every push, and
            # only tests/mutate-selftest-guards.py -- which neither runs -- could have seen the line.
            # Same two shapes as the skip above; same pattern family as the failing-lines printer. Measured
            # with a stub exe whose every marker carries exactly that shape: fifteen `ok` before this block,
            # every marker-writing flag a named failure after it.
            $unfolded = @(Select-String -LiteralPath $markerPath -Pattern '^\s*(\[[^\]]*\]\s*)?(FAIL|EXC):')
            if ($unfolded.Count -gt 0) {
                $anyFailure = $true
                Write-Output ($FailurePrefix + ('{0} (exit 0 but the marker carries a FAIL/EXC line: {1})' -f $flag, $unfolded[0].Line.Trim()))
                Write-Host ('  FAIL  {0} -- a FAIL/EXC line under a green exit' -f $flag) -ForegroundColor Red
                $gradedCount++
                continue
            }
            $floorFailure = Get-HostSelfTestFloorFailure $flag $markerPath ([ref]$census)
            if ($floorFailure) {
                $anyFailure = $true
                Write-Output ($FailurePrefix + $floorFailure)
                Write-Host ('  FAIL  {0}' -f $floorFailure) -ForegroundColor Red
                $gradedCount++
                continue
            }
            # A DEGRADED line under a green exit is a pass that left a leg unexercised on this machine (N-bd-w12-review-02),
            # and it goes on the console beside the verdict, on every run: the marker it is written in is deleted after a
            # green run, and CI prints only this runner's console, so a degraded run used to read exactly as a full one.
            # Not a failure: the rule is that a control that can run degraded says so on every run. Same two shapes as the
            # skip above, plus the 'NOTE: DEGRADED:' spelling ModuleHostSelfTest writes.
            $degraded = @(Select-String -LiteralPath $markerPath -Pattern '^\s*(\[[^\]]*\]\s*)?(NOTE:\s*)?DEGRADED:')
            if ($degraded.Count -gt 0) {
                Write-Host ('  ok    {0} -- DEGRADED ({1} leg(s) not exercised here){2}' -f $flag, $degraded.Count, $census) -ForegroundColor Yellow
                foreach ($line in $degraded) { Write-Host ('        {0}' -f $line.Line.Trim()) -ForegroundColor Yellow }
                $gradedCount++
                continue
            }
        }

        Write-Host ('  ok    {0}{1}' -f $flag, $census) -ForegroundColor DarkGray
        $gradedCount++
    }
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    if ($gradedCount -lt $SelfTestFlags.Count) { $anyFailure = $true }
    if ($anyFailure -and $env:DESKTOP_AI_COMPANION_HOST_SELFTEST_EVIDENCE) {
        if ($unconfirmedChild) {
            Write-Warning 'Host markers were withheld because a timed-out child may still be running.'
        } else {
            try {
                Copy-HostSelfTestMarkers -LogDirectory $LogDirectory -Destination $env:DESKTOP_AI_COMPANION_HOST_SELFTEST_EVIDENCE -Names $ranMarkers.ToArray()
            } catch {
                Write-Warning ('Could not retain the host self-test markers: ' + $_.Exception.Message)
            }
        }
    }
    if (-not $UseCiInheritedEnvironment) {
        Exit-SelfTestChildEnvironment -State $childEnvironment -KeepData:$anyFailure
    }
    if ($autoLogDirectory) {
        if ($anyFailure) {
            # The failing lines and the tail were printed above; the whole log stays for the case where
            # forty lines were not enough. Named, so it can be found and so its removal is deliberate.
            Write-Host ('  child logs and markers kept for inspection: ' + $LogDirectory)
        }
        else {
            # Every child has exited, so nothing maps the staged module copies any more; the delete
            # succeeds where SelfTestScratch.TryRelease inside the child could not. Best-effort: a
            # directory that survives carries the dp- prefix the sweep below collects next time.
            try { [System.IO.Directory]::Delete($LogDirectory, $true) } catch { }
        }
    }
    # The children's SelfTestScratch sweep now runs inside the per-run directory, so aged dp-* roots
    # in the REAL %TEMP% -- a self-test flag run by hand, a runner killed mid-way, a red run's kept
    # directory -- would never be collected again without this. Same rule as
    # SelfTestScratch.SweepOldRoots: dp- prefix, directories only, older than an hour (nothing that
    # old belongs to a live run), best-effort per directory.
    try {
        $cutoff = (Get-Date).ToUniversalTime().AddHours(-1)
        foreach ($aged in @(Get-ChildItem -LiteralPath $previousTemp -Directory -Filter 'dp-*' -ErrorAction SilentlyContinue)) {
            if ($aged.LastWriteTimeUtc -gt $cutoff) { continue }
            try { [System.IO.Directory]::Delete($aged.FullName, $true) } catch { }
        }
    }
    catch { }
}

if ($gradedCount -ne $SelfTestFlags.Count) {
    Write-Output ($FailurePrefix + "graded $gradedCount of $($SelfTestFlags.Count) registered flags")
}
Write-Output ($CountPrefix + $gradedCount)
