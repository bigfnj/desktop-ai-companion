#requires -Version 5.1
$script:SelfTestDesktopResources = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'selftest-desktop-resources.json') -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

function Invoke-SelfTestChild {
    param(
        [Parameter(Mandatory = $true)][string]$ExecutablePath,
        [Parameter(Mandatory = $true)][string]$Flag,
        [Parameter(Mandatory = $true)][ValidateRange(0, 2147483)][int]$TimeoutSeconds,
        [Parameter(Mandatory = $true)][hashtable]$StartOptions,
        [Parameter(Mandatory = $true)][string]$WarningLogDirectory
    )

    $resource = $script:SelfTestDesktopResources.PSObject.Properties[$Flag]
    $withholdInput = ([string]$env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT).Trim() -ceq '1'
    $mutex = $null
    $owned = $false
    try {
        if ($null -ne $resource -and (-not $resource.Value.realInputOnly -or -not $withholdInput)) {
            $name = $resource.Value.mutex
            try {
                $mutex = [System.Threading.Mutex]::new($false, $name)
                $owned = $mutex.WaitOne([TimeSpan]::FromSeconds($TimeoutSeconds))
            }
            catch [System.Threading.AbandonedMutexException] {
                # Windows transfers ownership to the waiter, as it does for the Python launcher.
                $owned = $true
                $warning = "Acquired abandoned desktop resource $name. The previous owner's self-test child may still be running."
                [Console]::Error.WriteLine($warning)
                try {
                    $directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WarningLogDirectory)
                    [void][IO.Directory]::CreateDirectory($directory)
                    $warningLog = [IO.Path]::Combine($directory, 'desktop-resource-warnings.log')
                    [IO.File]::AppendAllText($warningLog, $warning + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
                    Write-Host ("  desktop resource warning log: " + $warningLog)
                }
                catch {
                    [Console]::Error.WriteLine("Could not write the desktop resource warning log in $WarningLogDirectory. " + $_.Exception.Message)
                }
            }
            catch [System.UnauthorizedAccessException] {
                throw "Access denied to desktop resource $name for $Flag. Use the same account and privilege level."
            }
            if (-not $owned) { throw "Timed out after ${TimeoutSeconds}s waiting for desktop resource $name for $Flag." }
        }

        # Waiting for another runner must not consume the child's execution budget.
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process -FilePath $ExecutablePath -ArgumentList $Flag -PassThru -ErrorAction Stop @StartOptions
        try {
            # Touch the handle while the child is live so Windows PowerShell can retrieve its exit code.
            $null = $process.Handle
            $exited = $process.WaitForExit($TimeoutSeconds * 1000)
            $watch.Stop()
            $exitCode = if ($exited) { $process.ExitCode }
            [pscustomobject]@{ Exited = $exited; ExitCode = $exitCode; Seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1) }
        }
        finally {
            try {
                # A timeout or interrupted wait can leave the child running. Stop it before unlocking.
                if (-not $process.HasExited) {
                    try { $process.Kill() } catch { if (-not $process.HasExited) { throw } }
                    if (-not $process.WaitForExit(5000)) { throw "Could not stop the child for $Flag within 5s." }
                }
            }
            finally { $process.Dispose() }
        }
    }
    finally {
        if ($null -ne $mutex) {
            try { if ($owned) { $mutex.ReleaseMutex() } } finally { $mutex.Dispose() }
        }
    }
}
