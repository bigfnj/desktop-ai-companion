#requires -Version 5.1
function Read-SelfTestDesktopResources([string]$Path) {
    $file = [IO.Path]::GetFileName($Path)
    $json = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 -ErrorAction Stop
    try { $resources = ConvertFrom-Json -InputObject $json -ErrorAction Stop }
    catch { throw "Invalid $file. $($_.Exception.Message)" }
    # Windows PowerShell can unwrap a singleton JSON array. Check the root token as well.
    if (-not $json.TrimStart().StartsWith('{') -or $null -eq $resources -or
        @($resources.PSObject.Properties).Count -eq 0) {
        throw "Invalid $file. Expected a nonempty object of desktop self-test flags."
    }
    foreach ($resource in $resources.PSObject.Properties) {
        $flag = $resource.Name
        if ($flag -cnotmatch '\A--[a-z0-9][a-z0-9=-]*\z') {
            throw "Invalid $file flag '$flag'. Expected a lowercase self-test flag."
        }
        $entry = $resource.Value
        $fields = @()
        if ($entry -is [pscustomobject]) { $fields = @($entry.PSObject.Properties | ForEach-Object { $_.Name }) }
        if ($fields.Count -ne 2 -or
            $fields -cnotcontains 'mutex' -or $fields -cnotcontains 'realInputOnly') {
            throw "Invalid $file entry $flag. Expected the fields mutex and realInputOnly."
        }
        $name = $entry.mutex
        if ($name -isnot [string] -or -not $name.StartsWith('Local\', [StringComparison]::Ordinal) -or
            [string]::IsNullOrWhiteSpace($name.Substring(6)) -or $name.Substring(6).Contains('\')) {
            throw "Invalid $file entry $flag. The mutex must name a Local\ resource."
        }
        if ($entry.realInputOnly -isnot [bool]) { throw "Invalid $file entry $flag. realInputOnly must be a boolean." }
    }
    return $resources
}

$script:SelfTestDesktopResources = Read-SelfTestDesktopResources (Join-Path $PSScriptRoot 'selftest-desktop-resources.json')

function Write-SelfTestResourceWarning([string]$warning, [string]$WarningLogDirectory) {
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

# Return to the PowerShell engine between waits so its console host can deliver Ctrl+C.
function Enter-SelfTestDesktopMutex([Threading.Mutex]$Mutex, [int]$TimeoutSeconds, [ref]$Owned) {
    $budgetMs = [long]$TimeoutSeconds * 1000
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $remainingMs = $budgetMs
    do {
        $Owned.Value = $Mutex.WaitOne([int][Math]::Min([long]250, $remainingMs))
        $remainingMs = $budgetMs - $clock.ElapsedMilliseconds
    } while (-not $Owned.Value -and $remainingMs -gt 0)
}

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
                Enter-SelfTestDesktopMutex $mutex $TimeoutSeconds ([ref]$owned)
            }
            catch [System.Threading.AbandonedMutexException] {
                # Windows transfers ownership to the waiter, as it does for the Python launcher.
                $owned = $true
                $warning = "Acquired abandoned desktop resource $name. The previous owner's self-test child may still be running."
                Write-SelfTestResourceWarning $warning $WarningLogDirectory
            }
            catch [System.UnauthorizedAccessException] {
                throw "Access denied to desktop resource $name for $Flag. Use the same account and privilege level."
            }
            if (-not $owned) { throw "Timed out after ${TimeoutSeconds}s waiting for desktop resource $name for $Flag." }
        }

        # Waiting for another runner must not consume the child's execution budget.
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $stopProblem = $null
        $process = Start-Process -FilePath $ExecutablePath -ArgumentList $Flag -PassThru -ErrorAction Stop @StartOptions
        try {
            # Touch the handle while the child is live so Windows PowerShell can retrieve its exit code.
            $null = $process.Handle
            $exited = $process.WaitForExit($TimeoutSeconds * 1000)
            $watch.Stop()
            $exitCode = if ($exited) { $process.ExitCode }
        }
        finally {
            try {
                # A timeout or interrupted wait can leave the child running. Stop it before unlocking.
                if (-not $process.HasExited) {
                    # Windows PowerShell 5.1 uses .NET Framework, whose Process lacks Kill($true).
                    try { $process.Kill() } catch { if (-not $process.HasExited) { throw } }
                    if (-not $process.WaitForExit(5000)) { throw "Could not stop the child for $Flag within 5s." }
                }
            }
            catch {
                $stopProblem = "The self-test child for $Flag may still be running. " + $_.Exception.Message
                Write-SelfTestResourceWarning $stopProblem $WarningLogDirectory
            }
            finally { $process.Dispose() }
        }
        [pscustomobject]@{ Exited = $exited; ExitCode = $exitCode; Seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1)
                           StopProblem = $stopProblem }
    }
    finally {
        if ($null -ne $mutex) {
            try { if ($owned) { $mutex.ReleaseMutex() } } finally { $mutex.Dispose() }
        }
    }
}
