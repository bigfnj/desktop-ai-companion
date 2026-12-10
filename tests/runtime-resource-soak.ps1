#requires -Version 5
<#
.SYNOPSIS
    Bounded leak soak: churn the pet's real windows, speech bubbles, tray icon and menus, and assert that
    the process's OS-level resource usage does not grow.

.DESCRIPTION
    This is the only gate that can actually catch a leak. Every other check in the repo asserts an invariant
    inside the process; this one judges the counters the operating system keeps: handle count, GDI objects,
    USER objects and private bytes. A managed-memory check (GC.GetTotalMemory and friends) would miss exactly
    the failures that matter here, because an undisposed Bitmap, Font, Icon or HWND is native.

    WHO DECIDES WHAT. GDI objects, USER objects and handles are decided by the app's OWN settled series:
    samples it takes in-process after a forced collection and publishes in its completion marker (BUG-004,
    below). This driver's outside samples, once a second via user32!GetGuiResources, decide private bytes
    and prove the counters are readable for the process at all; they do not decide the other three. A
    settled series that reports any counter below 1 is refused rather than read, because a sample that
    failed and came back zero would difference to "no growth" and pass every bound (N-audit-1106-358).
    The churn can extend to collect four settled samples. The report includes the signed deltas over
    each 40-cycle interval and their median for each counter. Growth.PrivateBytes is the last raw
    sample minus the first for this run.

    Two legs. First, launch normally and require a responsive message loop (WaitForInputIdle) -- a plain
    "does it start" smoke test. Then relaunch with --resource-churn-selftest, which makes the app run its own
    in-process churn loop (Program.RuntimeResourceChurn) while this script samples it once a second, and
    finally publish resource-churn-result.json. Everything runs against an isolated DESKTOP_AI_COMPANION_DATA_ROOT in
    %TEMP% (enforced on both sides -- the exe refuses to churn outside that path) and the scratch tree is
    removed in the finally block.

    HISTORY, so this is not deleted a second time: the in-process harness ships in the product, but this
    driver was removed in 5d36ab3 as an unreferenced script three hours after CI stopped calling it, which
    left the app's only leak gate with no way to run. Restored for the v1.5.0 freeze. It is deliberately NOT
    in the blocking CI path: it needs a real window station and OS growth thresholds are the flakiest
    assertion available. Run it before tagging (see docs/RELEASE-CHECKLIST.md) or via the manual
    resource-soak workflow.

.EXAMPLE
    .\tests\runtime-resource-soak.ps1
.EXAMPLE
    .\tests\runtime-resource-soak.ps1 -DurationSeconds 60 -MaximumHandleGrowth 8
#>
[CmdletBinding()]
param(
    [string]$ExecutablePath,
    [ValidateRange(1, 30)][int]$EnabledStartupDeadlineSeconds = 10,
    [ValidateRange(1, 120)][int]$StabilizationSeconds = 10,
    # Growth allowances scale with measured intervals. A short duration and grace can leave
    # too little time for four settled samples; raise -CompletionGraceSeconds in that case.
    [ValidateRange(10, 600)][int]$DurationSeconds = 30,
    [ValidateRange(10, 300)][int]$CompletionGraceSeconds = 105,
    [ValidateRange(250, 10000)][int]$SampleIntervalMilliseconds = 1000,
    [ValidateRange(0, 1000)][int]$MaximumHandleGrowth = 16,
    [ValidateRange(0, 1000)][int]$MaximumGdiGrowth = 16,
    [ValidateRange(0, 1000)][int]$MaximumUserGrowth = 16,
    [ValidateRange(0, 1073741824)][long]$MaximumPrivateByteGrowth = 64MB
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
if ([string]::IsNullOrWhiteSpace($ExecutablePath)) {
    $ExecutablePath = Join-Path $repoRoot (
        'build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe')
}
$resolvedExecutable = (Resolve-Path -LiteralPath $ExecutablePath).Path
$resolvedTemp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$scratchRoot = Join-Path $resolvedTemp (
    'DesktopAICompanion-ResourceSoak-' + [Guid]::NewGuid().ToString('N'))
$churnMarker = Join-Path $scratchRoot 'resource-churn-result.json'
$churnTargetSeconds = $StabilizationSeconds + $DurationSeconds
$churnIntervalMilliseconds = 250
$minimumSettledSamples = 4
$churnCycles = [Math]::Max(
    12,
    [Math]::Min(100, [Math]::Ceiling($DurationSeconds / 2)))
$churnMinimumDurationMilliseconds = $churnTargetSeconds * 1000
# Defaults give the child a 120 s ceiling and the driver a 135 s deadline after stabilization.
# The churn keeps cycling past its minimum duration until
# it has published the requested settled samples (RuntimeResourceChurn.CycleTimer_Tick), so this has
# to sit INSIDE the completion deadline below -- otherwise a slow box would trade a specific failure
# for the generic "did not publish its completion marker", which is the less useful of the two.
$churnMaximumDurationMilliseconds = [Math]::Max(
    $churnMinimumDurationMilliseconds,
    (($DurationSeconds + $CompletionGraceSeconds) * 1000) - 15000)
$churnExitDelayMilliseconds = [Math]::Min(
    30000,
    [Math]::Max(5000, ($SampleIntervalMilliseconds * 2) + 1000))
$originalDataRoot = $env:DESKTOP_AI_COMPANION_DATA_ROOT
$process = $null
$startupProcess = $null
$samples = New-Object 'Collections.Generic.List[object]'

if (-not ('DesktopAICompanion.ResourceSoak.NativeMethods' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace DesktopAICompanion.ResourceSoak
{
    public static class NativeMethods
    {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetGuiResources(IntPtr process, uint flags);
    }
}
'@
}

function Stop-TestProcess {
    param([Parameter(Mandatory = $true)][Diagnostics.Process]$Process)

    try {
        if ($Process.HasExited) { return }
    }
    catch {
        return
    }

    try {
        [void]$Process.CloseMainWindow()
        if ($Process.WaitForExit(2000)) { return }
    }
    catch {
    }

    $taskKill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
    if (Test-Path -LiteralPath $taskKill -PathType Leaf) {
        # CAUGHT, because this function runs from the finally block. A native command writing to
        # stderr raises a terminating NativeCommandError under this script's ErrorActionPreference,
        # and an exception thrown in a finally REPLACES the one already in flight -- so a real soak
        # failure would surface as "taskkill.exe : ERROR: The process NNNN not found" instead. That
        # is not hypothetical: it swallowed two mutation-test verdicts on 2026-09-28, and taskkill
        # writes exactly that line whenever the process has already exited, which is the normal case
        # on the failure paths this cleanup exists to serve.
        try { & $taskKill /PID $Process.Id /T /F 2>&1 | Out-Null } catch { }
        try { [void]$Process.WaitForExit(5000) } catch { }
    }
    else {
        try {
            $Process.Kill()
            [void]$Process.WaitForExit(5000)
        }
        catch {
        }
    }
}

function Get-ResourceSample {
    param([Parameter(Mandatory = $true)][Diagnostics.Process]$Process)

    $Process.Refresh()
    if ($Process.HasExited) {
        throw "DesktopAICompanion exited during the resource soak with code $($Process.ExitCode)."
    }

    return [pscustomobject][ordered]@{
        ElapsedMilliseconds = $stopwatch.ElapsedMilliseconds
        Handles = $Process.HandleCount
        GdiObjects = [DesktopAICompanion.ResourceSoak.NativeMethods]::GetGuiResources(
            $Process.Handle, 0)
        UserObjects = [DesktopAICompanion.ResourceSoak.NativeMethods]::GetGuiResources(
            $Process.Handle, 1)
        PrivateBytes = $Process.PrivateMemorySize64
        WorkingSet = $Process.WorkingSet64
    }
}

function Get-SettledResourceResult {
    param(
        [Parameter(Mandatory = $true)]$churn,
        [Parameter(Mandatory = $true)][int]$minimumSettledSamples,
        [Parameter(Mandatory = $true)][int]$MaximumGdiGrowth,
        [Parameter(Mandatory = $true)][int]$MaximumUserGrowth,
        [Parameter(Mandatory = $true)][int]$MaximumHandleGrowth
    )

    # BUG-004: bitmap and window handles survive until finalization. The first pet also
    # warms caches (+31 GDI at cycle 40, then flat through 548 cycles). Grade the first
    # post-warm-up sample against the last, and retain every intervening signed delta.
    $settled = @($churn.settledSeries)
    if ($settled.Count -lt $minimumSettledSamples) {
        throw ("The churn published $($settled.Count) settled sample(s); the driver requires at least " +
               "$minimumSettledSamples. Check the child build and its completion ceiling.")
    }
    if ([int]$churn.minimumSettledSamples -ne $minimumSettledSamples) {
        throw "The churn marker reports a minimum of $($churn.minimumSettledSamples) settled samples; the driver requested $minimumSettledSamples."
    }

    # GetGuiResources can return zero on error. A flat series of unreadable counters
    # would otherwise satisfy every growth bound (N-audit-1106-358).
    foreach ($settledSample in $settled) {
        foreach ($settledField in @('gdi', 'user', 'handles')) {
            if ([long]$settledSample.$settledField -lt 1) {
                throw ("The churn's settled sample at cycle $($settledSample.cycle) reports " +
                       "$settledField=$($settledSample.$settledField). A live companion holds at least one of " +
                       'each, so the in-process series is degenerate and a growth verdict read from it would ' +
                       'pass whatever the app leaked.')
            }
        }
    }
    $settledFirst = $settled[0]
    $settledLast = $settled[$settled.Count - 1]
    $settledGrowth = [pscustomobject][ordered]@{
        FromCycle   = [int]$settledFirst.cycle
        ToCycle     = [int]$settledLast.cycle
        GdiObjects  = [int]$settledLast.gdi - [int]$settledFirst.gdi
        UserObjects = [int]$settledLast.user - [int]$settledFirst.user
        Handles     = [int]$settledLast.handles - [int]$settledFirst.handles
    }

    # The historical allowance is calibrated per 40-cycle interval. Missing observations
    # cannot increase the bound or contribute a delta to the median.
    $settledSpacing = 40
    if ($settledGrowth.FromCycle -ne $settledSpacing) {
        throw "The first settled sample is at cycle $($settledGrowth.FromCycle); expected $settledSpacing."
    }
    $intervalSeries = @(for ($i = 1; $i -lt $settled.Count; $i++) {
        $previous = $settled[$i - 1]
        $current = $settled[$i]
        if (([int]$current.cycle - [int]$previous.cycle) -ne $settledSpacing) {
            throw "The settled samples at cycles $($previous.cycle) and $($current.cycle) do not span $settledSpacing cycles."
        }
        [pscustomobject][ordered]@{
            FromCycle   = [int]$previous.cycle
            ToCycle     = [int]$current.cycle
            GdiObjects  = [int]$current.gdi - [int]$previous.gdi
            UserObjects = [int]$current.user - [int]$previous.user
            Handles     = [int]$current.handles - [int]$previous.handles
        }
    })
    $observedIntervals = $intervalSeries.Count

    # THE BOUND IS A RATE, NOT A TOTAL, AND THAT IS A CORRECTION.
    #
    # These bounds used to be compared, as absolute counts, against growth measured from the first
    # settled sample to the last. Growth accumulates with cycle count, so the pass mark was set by
    # -DurationSeconds rather than by the code: a long enough run failed ANY build. Measured
    # 2026-09-25 -- v1.2.4, the SHIPPED release, passes a 180-second run once and fails the next at
    # +95, while the same build passes the documented 30-second default every time. That cost most of
    # an afternoon: a phantom regression was bisected across single samples and a good fix was
    # briefly reverted before the released build disproved it.
    #
    # The defaults are calibrated for ONE 40-cycle settled interval. The driver requires at least
    # three intervals (four samples). Scaling by the number of intervals actually observed keeps exactly
    # that tolerance -- the same permitted growth per interval -- while making every duration
    # comparable instead of quietly stricter. A leak faster than the calibrated rate still fails at
    # any length, which is the property worth having.
    #
    # Its sibling tests\module-window-soak.ps1 avoids this by comparing the LAST segment against the
    # previous one rather than against a cold start. Same idea, arrived at independently.
    foreach ($counter in @('GdiObjects', 'UserObjects', 'Handles')) {
        $perInterval = switch ($counter) {
            'GdiObjects'  { $MaximumGdiGrowth }
            'UserObjects' { $MaximumUserGrowth }
            'Handles'     { $MaximumHandleGrowth }
        }
        $bound = $perInterval * $observedIntervals
        $value = $settledGrowth.$counter
        if ($value -gt $bound) {
            throw ("Post-finalization $counter growth exceeded the bound between cycle " +
                   "$($settledGrowth.FromCycle) and $($settledGrowth.ToCycle): $value > $bound " +
                   "($perInterval per settled interval x $observedIntervals observed). " +
                   'It survived a forced collection, so this is a real leak and not finalizer lag.')
        }
    }

    # n>1, PUBLISHED BESIDE THE NUMBER.
    #
    # A single settled delta from this harness is weak evidence in BOTH directions. Across identical
    # configurations on one unchanged build the handle figure came out +82, -39, -19, +95, -18, -32
    # and +1, while GDI and USER over those same runs sat at 0, 0, -6 and 2. Handles do not settle
    # the way the other two do, even after the forced GC + WaitForPendingFinalizers + GC that BUG-004
    # documents as the answer to exactly this. That asymmetry is how an afternoon went into bisecting
    # a handle regression that did not exist -- and it equally means a slow real leak can hide inside
    # the noise for several runs.
    #
    # The BOUND is deliberately left alone. Changing a pass criterion on a metric this noisy, without
    # data to set the new one, is the shape of the mistake this text exists to describe. What changes
    # is that the headline delta is no longer reported alone: the per-interval series ships with it,
    # so a reader can see the spread the single number came out of.
    $medianOf = {
        param([int[]]$values)
        $sorted = @($values | Sort-Object)
        $mid = [int][Math]::Floor($sorted.Count / 2)
        if ($sorted.Count % 2 -eq 1) { return $sorted[$mid] }
        return ([long]$sorted[$mid - 1] + $sorted[$mid]) / 2.0
    }
    [pscustomobject][ordered]@{
        SettledGrowth = $settledGrowth
        SettledPerInterval = [pscustomobject][ordered]@{
            Intervals = $observedIntervals
            Confidence = 'median of the per-interval deltas'
            MedianGdiObjects  = (& $medianOf @($intervalSeries | ForEach-Object { $_.GdiObjects }))
            MedianUserObjects = (& $medianOf @($intervalSeries | ForEach-Object { $_.UserObjects }))
            MedianHandles     = (& $medianOf @($intervalSeries | ForEach-Object { $_.Handles }))
            Series = $intervalSeries
        }
    }
}

try {
    $runningCopies = @(
        Get-Process -Name 'DesktopAICompanion' -ErrorAction SilentlyContinue |
            Where-Object {
                try {
                    [string]::Equals(
                        $_.Path,
                        $resolvedExecutable,
                        [StringComparison]::OrdinalIgnoreCase)
                }
                catch {
                    $false
                }
            }
    )
    if ($runningCopies.Count -gt 0) {
        throw 'Refusing the resource soak because this DesktopAICompanion executable is already running.'
    }

    New-Item -ItemType Directory -Path $scratchRoot -Force | Out-Null

    # One settings.json is seeded: the three update checks off and nothing else (N-shimeji-1106-17), so the soak never
    # reaches the network on its own; every key it leaves out loads as a fresh install has it, so this is still the
    # defaults-everywhere starting state, with no modules configured and nothing enabled. (This once wrote an
    # ai-settings.json with SmartFortunes / AiBrainEnabled / IdleCommentaryEnabled to steer the run, but every one of
    # those keys moved into a module (S3d, S4b) and the base has not read them since.)
    & (Join-Path $PSScriptRoot 'Set-QuietSettings.ps1') -DataRoot $scratchRoot
    $env:DESKTOP_AI_COMPANION_DATA_ROOT = $scratchRoot
    $startupInfo = New-Object Diagnostics.ProcessStartInfo
    $startupInfo.FileName = $resolvedExecutable
    $startupInfo.WorkingDirectory = Split-Path $resolvedExecutable -Parent
    $startupInfo.UseShellExecute = $false
    $startupInfo.CreateNoWindow = $true
    $startupInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $startupProcess = New-Object Diagnostics.Process
    $startupProcess.StartInfo = $startupInfo
    if (-not $startupProcess.Start()) {
        throw 'The startup process could not be started.'
    }
    if (-not $startupProcess.WaitForInputIdle(
            $EnabledStartupDeadlineSeconds * 1000)) {
        throw "Startup did not enter a responsive message loop within $EnabledStartupDeadlineSeconds seconds."
    }
    if ($startupProcess.HasExited) {
        throw "DesktopAICompanion exited during startup with code $($startupProcess.ExitCode)."
    }
    Stop-TestProcess -Process $startupProcess
    $startupProcess.Dispose()
    $startupProcess = $null

    $startInfo = New-Object Diagnostics.ProcessStartInfo
    $startInfo.FileName = $resolvedExecutable
    $startInfo.Arguments = '--resource-churn-selftest'
    $startInfo.WorkingDirectory = Split-Path $resolvedExecutable -Parent
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $startInfo.EnvironmentVariables['DESKTOP_AI_COMPANION_DATA_ROOT'] = $scratchRoot
    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_CYCLES'] =
        [string]$churnCycles
    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_INTERVAL_MS'] =
        [string]$churnIntervalMilliseconds
    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_MIN_DURATION_MS'] =
        [string]$churnMinimumDurationMilliseconds
    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_MIN_SETTLED_SAMPLES'] =
        [string]$minimumSettledSamples
    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_MAX_DURATION_MS'] =
        [string]$churnMaximumDurationMilliseconds
    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_EXIT_DELAY_MS'] =
        [string]$churnExitDelayMilliseconds
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $startInfo
    if (-not $process.Start()) {
        throw 'The isolated DesktopAICompanion process could not be started.'
    }
    $env:DESKTOP_AI_COMPANION_DATA_ROOT = $originalDataRoot

    if ($process.WaitForExit($StabilizationSeconds * 1000)) {
        throw "DesktopAICompanion exited during stabilization with code $($process.ExitCode)."
    }

    $stopwatch = [Diagnostics.Stopwatch]::StartNew()
    $completionDeadline =
        ($DurationSeconds + $CompletionGraceSeconds) * 1000
    while ($stopwatch.ElapsedMilliseconds -lt $completionDeadline) {
        $samples.Add((Get-ResourceSample -Process $process))
        if (Test-Path -LiteralPath $churnMarker -PathType Leaf) {
            break
        }
        Start-Sleep -Milliseconds $SampleIntervalMilliseconds
    }
    if (-not (Test-Path -LiteralPath $churnMarker -PathType Leaf)) {
        throw "The dynamic resource churn did not publish its completion marker after $($stopwatch.Elapsed.TotalSeconds.ToString('F1')) seconds."
    }
    if (-not $process.HasExited) {
        $samples.Add((Get-ResourceSample -Process $process))
    }

    $churn = Get-Content -LiteralPath $churnMarker -Raw |
        ConvertFrom-Json
    # The counters are DISCOVERED, not listed. A hardcoded list is what broke this script: it demanded
    # optionsCycles / optionsCancellationCycles / aboutCycles / helpCycles, and those disappeared from the
    # harness when the WinForms FormOptions, AboutBox and FormHelp were retired for WPF (742b0ff, 343336d),
    # so a verbatim restore would fail on a healthy build. Enumerating every *Cycles field keeps the
    # anti-false-PASS property -- the run cannot claim PASS while a churn path silently did nothing -- and
    # picks up new counters automatically as the harness grows.
    #
    # 'cycles' and 'targetCycles' are the loop's own control values, asserted separately below, and are
    # excluded: the harness may legitimately run MORE cycles than requested, which would make an equality
    # check against targetCycles fail for the wrong reason.
    # The marker and this driver ship together, and -ExecutablePath makes it easy to point a current
    # driver at an older build. Without this the first missing field surfaces as a bare
    # PropertyNotFoundStrict from Set-StrictMode, which names a PowerShell rule rather than the cause
    # -- observed 2026-09-28 doing exactly that. Checked by NAME rather than by suffix because these
    # are verdict inputs, not the discovered per-step counters below.
    $markerFields = @($churn.PSObject.Properties | ForEach-Object { $_.Name })
    foreach ($field in @('settledSeries', 'minimumSettledSamples',
                         'maximumDurationMilliseconds', 'extendedForSettledSamples')) {
        if ($markerFields -notcontains $field) {
            throw ("The resource churn marker carries no '$field', so it was written by a build older " +
                   'than this driver and its verdict cannot be read. Rebuild, or point ' +
                   "-ExecutablePath at a current build: $resolvedExecutable")
        }
    }

    $controlFields = @('cycles', 'targetCycles')
    $requiredCounters = @(
        $churn.PSObject.Properties |
            Where-Object {
                $_.Name -like '*Cycles' -and $controlFields -notcontains $_.Name
            } |
            ForEach-Object { $_.Name }
    )
    foreach ($expected in @('speechAndPetCycles', 'trayAndMenuCycles', 'questionCardCycles', 'tickCompanionCycles')) {
        if ($requiredCounters -notcontains $expected) {
            throw "The resource churn marker is missing the '$expected' counter; the harness no longer exercises that path."
        }
    }
    $actualChurnCycles = [int]$churn.cycles
    if ($churn.result -eq 'FAIL') {
        throw "The dynamic resource churn failed: $($churn.error)"
    }
    if ($churn.result -ne 'PASS' -or
        $actualChurnCycles -lt $churnCycles -or
        [int]$churn.targetCycles -ne $churnCycles -or
        [long]$churn.elapsedMilliseconds -lt
            $churnMinimumDurationMilliseconds -or
        [long]$churn.minimumDurationMilliseconds -ne
            $churnMinimumDurationMilliseconds) {
        throw "The dynamic resource churn marker reported failure: $($churn | ConvertTo-Json -Compress)."
    }
    foreach ($counter in $requiredCounters) {
        if ([int]$churn.$counter -ne $actualChurnCycles) {
            throw "The dynamic resource churn counter '$counter' was $($churn.$counter), expected $actualChurnCycles."
        }
    }

    if (-not $process.WaitForExit($churnExitDelayMilliseconds + 5000)) {
        throw 'The dynamic resource churn did not exit after publishing its completion marker.'
    }
    if ($process.ExitCode -ne 0) {
        throw "The dynamic resource churn exited with code $($process.ExitCode)."
    }
    $stopwatch.Stop()

    if ($samples.Count -lt 2) {
        throw 'The resource soak produced too few samples.'
    }
    $first = $samples[0]
    $last = $samples[$samples.Count - 1]
    $sampledDurationMilliseconds =
        [long]$last.ElapsedMilliseconds -
        [long]$first.ElapsedMilliseconds
    if ($sampledDurationMilliseconds -lt ($DurationSeconds * 1000)) {
        throw "Dynamic resource churn was sampled for only $sampledDurationMilliseconds ms; expected at least $($DurationSeconds * 1000) ms."
    }
    $growth = [pscustomobject][ordered]@{
        Handles = [long]$last.Handles - [long]$first.Handles
        GdiObjects = [long]$last.GdiObjects - [long]$first.GdiObjects
        UserObjects = [long]$last.UserObjects - [long]$first.UserObjects
        PrivateBytes = [long]$last.PrivateBytes - [long]$first.PrivateBytes
        WorkingSet = [long]$last.WorkingSet - [long]$first.WorkingSet
    }

    if ($first.GdiObjects -lt 1 -or $first.UserObjects -lt 1) {
        throw 'Windows GUI resource counters were unavailable for the running process.'
    }

    if ($churn.extendedForSettledSamples) {
        Write-Host ("  note: the churn extended past its $churnMinimumDurationMilliseconds ms minimum " +
                    "to reach $(@($churn.settledSeries).Count) settled sample(s), finishing at " +
                    "$([long]$churn.elapsedMilliseconds) ms against a $([long]$churn.maximumDurationMilliseconds) ms ceiling.")
    }
    $settledResult = Get-SettledResourceResult -churn $churn -minimumSettledSamples $minimumSettledSamples `
        -MaximumGdiGrowth $MaximumGdiGrowth -MaximumUserGrowth $MaximumUserGrowth -MaximumHandleGrowth $MaximumHandleGrowth

    # Private bytes are NOT finalizer-bound in the same way and stay on the raw samples.
    if ($growth.PrivateBytes -gt $MaximumPrivateByteGrowth) {
        throw "Private-byte growth exceeded the bound: $($growth.PrivateBytes) > $MaximumPrivateByteGrowth."
    }

    [pscustomobject][ordered]@{
        Result = 'PASS'
        ResponsiveStartup = 'PASS'
        CountersAsserted = $requiredCounters
        DynamicResourceChurn = $churn
        Samples = $samples.Count
        DurationSeconds = [Math]::Round(
            $sampledDurationMilliseconds / 1000,
            1)
        First = $first
        Last = $last
        Growth = $growth
        SettledGrowth = $settledResult.SettledGrowth
        SettledPerInterval = $settledResult.SettledPerInterval
    } | ConvertTo-Json -Depth 6
}
finally {
    $env:DESKTOP_AI_COMPANION_DATA_ROOT = $originalDataRoot
    if ($null -ne $process) {
        Stop-TestProcess -Process $process
        $process.Dispose()
    }
    if ($null -ne $startupProcess) {
        Stop-TestProcess -Process $startupProcess
        $startupProcess.Dispose()
    }

    $resolvedScratch = [IO.Path]::GetFullPath($scratchRoot)
    if ($resolvedScratch.StartsWith(
            $resolvedTemp + '\DesktopAICompanion-ResourceSoak-',
            [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $resolvedScratch)) {
        # CAUGHT, and SAID. This was a bare Remove-Item, the one statement in this finally without a
        # guard: under the script's 'Stop' a failed delete -- a child that outlived Stop-TestProcess and
        # still holds settings.json, a scanner's transient hold, the recorded 8.3-short-name failure of
        # Remove-Item -LiteralPath -- threw from the finally and REPLACED the exception already in flight,
        # so a real soak verdict surfaced as a file-lock error, or a PASS run ended as a failed step
        # (F414; the same class the taskkill guard in Stop-TestProcess was written about). The delete is
        # [IO.Directory]::Delete, which the runners already chose over Remove-Item for TEMP paths, and a
        # failure is a WARNING naming the path so the tree can be inspected, never a silent skip: a
        # control that runs degraded says so.
        try {
            [IO.Directory]::Delete($resolvedScratch, $true)
        }
        catch {
            Write-Warning ("the soak's scratch tree could not be removed and is left for inspection: " +
                           "$resolvedScratch ($($_.Exception.Message))")
        }
    }
}
