#requires -Version 5.1
<#
.SYNOPSIS
    Run the existing gate without real keyboard input or the installed app's data.
.EXAMPLE
    pwsh -NoProfile -File .\tests\Invoke-IsolatedGate.ps1
#>
[CmdletBinding()]
param(
    [switch]$SkipClean,
    [ValidateSet('Gate', 'Host', 'Modules', 'BrokerModule', 'Template', 'Mutation', 'Broker', 'Invariants', 'Freshness')][string]$Check = 'Gate'
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
# TEMP OUTSIDE THE REPOSITORY (N-gate-isolated-temp-01). The children's TEMP was artifacts\isolated-gate\<run>\tmp, inside
# the checkout, and the gate's strict map-readers check hands TEMP to tools\ShimejiConvert\verify-source-ir.ps1 as its
# snapshot scratch root, which refuses any root inside the repository (SNAPSHOT_SCRATCH_INSIDE_REPOSITORY), so under this
# wrapper that check failed as MAP_READERS_CHILD_FAILED on every run while tests\run-gate.ps1 with an outside TEMP passed.
# The run's TEMP is now its own folder under the TEMP this wrapper was started with, still private to the run, and a base
# TEMP that is itself inside the checkout is refused by name before anything runs. Not "dp-": Invoke-SelfTests.ps1 sweeps
# aged dp-* folders from its caller's TEMP, and a long gate in that same base would lose its TEMP to another run's sweep.
function Get-IsolatedGateTemp([string]$RepoRoot, [string]$BaseTemp, [string]$RunId) {
    $repository = [IO.Path]::GetFullPath($RepoRoot).TrimEnd([char[]]@('\', '/')) + '\'
    $temp = [IO.Path]::GetFullPath((Join-Path $BaseTemp ('dai-ig-' + $RunId)))
    if (($temp + '\').StartsWith($repository, [StringComparison]::OrdinalIgnoreCase)) {
        throw ('ISOLATED_GATE_TEMP_INSIDE_REPOSITORY: the run''s TEMP would be ' + $temp + ', inside ' + $repository +
               ', where verify-source-ir.ps1 refuses its scratch root. Start the wrapper with TEMP outside the checkout.')
    }
    return $temp
}
# A FRESH RUN, RESERVED EXCLUSIVELY (Codex's reviews of lane E, 14ca9b52 and c85e1e74). The run id is eight hex digits (the
# form tools\agentbroker\Remove-CompletedGateCaches.ps1 expects), so it can collide. A check for the folders followed by
# CreateDirectory let two gates that drew the same id at the same moment share one tree, which a pass then deleted
# recursively. The claim is a file, artifacts\isolated-gate\<id>.claim, opened with FileMode.CreateNew: the file system lets
# exactly one contender create it, whoever comes second fails, and that contender takes the next id. The claim stays after
# the run, so the id is never handed out again. The run's TEMP is <base>\dai-ig-<id>, and the base is shared by every
# checkout started with the same TEMP, so a claim under one checkout cannot hold it (Codex's round-3 review, 4ff79e4a: two
# checkouts, one base, the same id, both reservations succeeded with one TEMP). The TEMP is claimed too, by
# <base>\dai-ig-<id>.claim, CreateNew, beside it in the shared base; a contender that loses it gives back the checkout claim
# it just took and takes the next id. An id whose run root or TEMP is already there (left before claims existed) is passed
# over too. Both folders are then created by this call; if either creation fails, this call removes what it created (empty
# folders only, and its two claims) and nothing else, and refuses. CreateDirectory is a parameter so the self-test can make
# the second creation fail, or run a contender between the checks and the creation.
function Reserve-IsolatedGateRun([string]$RepoRoot, [string]$BaseTemp, [scriptblock]$NewId, [scriptblock]$CreateDirectory = $null) {
    if ($null -eq $CreateDirectory) { $CreateDirectory = { param($Path) [void][IO.Directory]::CreateDirectory($Path) } }
    if (-not [IO.Directory]::Exists($BaseTemp)) {
        throw ('ISOLATED_GATE_RUN_RESERVATION_FAILED: the base TEMP ' + $BaseTemp + ' does not exist, so no run TEMP can be claimed in it.')
    }
    $claims = Join-Path $RepoRoot 'artifacts\isolated-gate'
    [void][IO.Directory]::CreateDirectory($claims)
    for ($attempt = 0; $attempt -lt 16; $attempt++) {
        $id = [string](& $NewId)
        $root = Join-Path $claims $id
        $temp = Get-IsolatedGateTemp $RepoRoot $BaseTemp $id
        $claim = Join-Path $claims ($id + '.claim')
        $tempClaim = $temp + '.claim'
        try { [IO.File]::Open($claim, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None).Dispose() }
        catch [IO.IOException] { continue }
        try { [IO.File]::Open($tempClaim, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None).Dispose() }
        catch [IO.IOException] { try { [IO.File]::Delete($claim) } catch { }; continue }
        if ([IO.Directory]::Exists($root) -or [IO.File]::Exists($root) -or [IO.Directory]::Exists($temp) -or [IO.File]::Exists($temp)) { continue }
        $created = New-Object 'Collections.Generic.List[string]'
        try {
            & $CreateDirectory $root
            $created.Add($root)
            & $CreateDirectory $temp
            $created.Add($temp)
        }
        catch {
            $why = $_.Exception.Message
            for ($undo = $created.Count - 1; $undo -ge 0; $undo--) { try { [IO.Directory]::Delete($created[$undo], $false) } catch { } }
            try { [IO.File]::Delete($tempClaim) } catch { }
            try { [IO.File]::Delete($claim) } catch { }
            throw ('ISOLATED_GATE_RUN_RESERVATION_FAILED: run ' + $id + ' could not be created (' + $why + '); what this call ' +
                   'created was removed and nothing else was touched.')
        }
        return [pscustomobject]@{ Id = $id; Root = $root; Temp = $temp }
    }
    throw ('ISOLATED_GATE_RUN_RESERVATION_FAILED: 16 run ids in a row were claimed already or named a run root or TEMP that ' +
           'already exists, under ' + $RepoRoot + ' and ' + $BaseTemp + '. Nothing was reused.')
}
function New-IsolatedGateEnvironment([string]$RunRoot, [string]$TempRoot) {
    return @{
    DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = '1'
    DESKTOP_AI_COMPANION_DATA_ROOT = (Join-Path $RunRoot 'data')
    DOTNET_CLI_HOME = (Join-Path $RunRoot 'dotnet-home')
    # A fresh CLI home must not append its disposable tools directory to User PATH.
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    # Reusable MSBuild nodes can outlive this run's private SDK home.
    MSBUILDDISABLENODEREUSE = '1'
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    DOTNET_NOLOGO = '1'
    PYTHONUNBUFFERED = '1'
    TEMP = $TempRoot
    TMP = $TempRoot
    # NO INHERITED GIT IDENTITY (RS-1106-03). A launcher that sets these for its own commits hands them to every gate child,
    # and Test-PublicCommitPrivacy.ps1 -SelfTest then commits its synthetic author as that identity and fails its range
    # check (marathon-1106 DECISIONS 287, twice). $null removes each for the run; the finally below restores the caller's.
    GIT_AUTHOR_NAME = $null
    GIT_AUTHOR_EMAIL = $null
    GIT_AUTHOR_DATE = $null
    GIT_COMMITTER_NAME = $null
    GIT_COMMITTER_EMAIL = $null
    GIT_COMMITTER_DATE = $null
    }
}
$run = Reserve-IsolatedGateRun $repoRoot ([IO.Path]::GetTempPath()) { [guid]::NewGuid().ToString('N').Substring(0, 8) }
$runId = $run.Id
$runRoot = $run.Root
$runTemp = $run.Temp
$overrides = New-IsolatedGateEnvironment $runRoot $runTemp
$previous = @{}
Write-Host "Isolated gate artifacts: $runRoot"
Write-Host "Isolated gate TEMP: $runTemp"

function ConvertTo-WindowsProcessArgument([string]$Value) {
    # Start-Process joins ArgumentList into a command line. Quote every scalar explicitly so
    # whitespace and literal quote characters reach the executable's actual GetArgs unchanged.
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function Start-IsolatedHostProbe([string]$Executable, [string]$CommandLine) {
    # Retain the actual Process.Start result. Windows PowerShell's Start-Process can lose the
    # exit code of a quick child, while its output callbacks can also normalize its scalar text.
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Executable
    $info.Arguments = $CommandLine
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardError = $true
    return [Diagnostics.Process]::Start($info)
}

$gateExit = 1
try {
    foreach ($name in $overrides.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        # A $null override REMOVES the variable. SetEnvironmentVariable cannot do that under pwsh: PowerShell passes '' for
        # $null to a .NET string parameter, and .NET 10 then sets an empty variable that every child still inherits
        # (measured: pwsh 7.6.5 kept the name, Windows PowerShell 5.1 removed it).
        if ($null -eq $overrides[$name]) { Remove-Item -LiteralPath ('Env:' + $name) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($name, $overrides[$name], 'Process') }
    }
    switch ($Check) {
        'Broker' {
            & (Join-Path $PSScriptRoot 'Test-AgentBroker.ps1')
            $gateExit = 0
        }
        'Modules' {
            & (Join-Path $PSScriptRoot 'Test-ModuleSelfTests.ps1') -RepoRoot $repoRoot
            $gateExit = 0
        }
        'BrokerModule' {
            $exe = Join-Path $repoRoot 'build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe'
            $test = Start-Process -FilePath $exe -ArgumentList '--module-selftest=agentbroker' -PassThru -WindowStyle Hidden `
                -RedirectStandardOutput (Join-Path $runRoot 'agentbroker.out') -RedirectStandardError (Join-Path $runRoot 'agentbroker.err')
            if (-not $test.WaitForExit(60000)) {
                $test.Kill()
                $test.WaitForExit()
                throw 'AgentBroker loader self-test exceeded 60 seconds.'
            }
            $marker = Join-Path $overrides.TEMP 'dp-module-agentbroker-selftest.txt'
            if ($test.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $marker) -or
                (Get-Content -LiteralPath $marker -Raw -Encoding UTF8) -notmatch '(?m)^RESULT=PASS\s*$') {
                throw 'AgentBroker loader self-test did not pass. Inspect the isolated marker and logs.'
            }
            Get-Content -LiteralPath $marker -Encoding UTF8
            $gateExit = 0
        }
        'Invariants' {
            & (Join-Path $PSScriptRoot 'runtime-hardening-selftest.ps1')
            $gateExit = 0
        }
        'Freshness' {
            & (Join-Path $PSScriptRoot 'Test-ModuleSourceDiscovery.ps1')
            & (Join-Path $repoRoot 'packaging\Test-ModulePublishFreshness.ps1')
            $gateExit = 0
        }
        'Gate' {
            $gateParameters = @{}
            if ($SkipClean) { $gateParameters.SkipClean = $true }
            & (Join-Path $PSScriptRoot 'run-gate.ps1') @gateParameters
            $gateExit = $LASTEXITCODE
        }
        'Template' {
            & (Join-Path $repoRoot 'packaging\Test-ModuleTemplate.ps1')
            $gateExit = 0
        }
        'Host' {
            # Restore first, as build.ps1 does before its clean (N-audit-20261029-17). obj\project.assets.json names the
            # package folder of the restore that wrote it, and a passing isolated run releases its private dotnet home,
            # so a --no-restore build in THIS run's empty home read a folder that no longer existed and failed with
            # NETSDK1064 before the self-test ran (measured 2026-10-29 by repeating this build after deleting the
            # restoring home). A restore rewrites the assets for this run's own folder. It stays a separate step so a
            # NuGet warning is never judged by the build's own flags.
            $hostProject = Join-Path $repoRoot 'src\DesktopAICompanion_Portable.csproj'
            & dotnet restore $hostProject --nologo -v:minimal
            if ($LASTEXITCODE -ne 0) { throw 'Host restore failed.' }
            & dotnet build $hostProject -c Release --no-restore --nologo -v:minimal
            if ($LASTEXITCODE -ne 0) { throw 'Host build failed.' }
            $exe = Join-Path $repoRoot 'build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe'
            # A valid self-test accompanies each malformed scalar. Removing the refusal can
            # fail the check, but can never launch the normal app even against this isolated data.
            $refusals = @('--hardening-selftes', '--module-selftest=', '--module-selftest=   ',
                "--module-selftest=`t", '--module-selftest="', '--module-selftest=""',
                '--module-selftest=  ""  ', '--module-selftest=" "')
            $refusalIndex = 0
            foreach ($argument in $refusals) {
                $errorLog = Join-Path $runRoot ("unknown-switch-$refusalIndex.err")
                $commandLine = (ConvertTo-WindowsProcessArgument '--hardening-selftest') + ' ' +
                    (ConvertTo-WindowsProcessArgument $argument)
                $probe = Start-IsolatedHostProbe $exe $commandLine
                $errorTask = $probe.StandardError.ReadToEndAsync()
                try {
                    if (-not $probe.WaitForExit(10000)) {
                        $probe.Kill()
                        $probe.WaitForExit()
                        throw 'A malformed diagnostic did not exit within 10 seconds.'
                    }
                    $errorText = $errorTask.GetAwaiter().GetResult()
                    [IO.File]::WriteAllText($errorLog, $errorText)
                    $expectedFirstLine = 'Unknown command-line switch: ' + $argument + [Environment]::NewLine
                    if ($probe.ExitCode -ne 2 -or (Test-Path -LiteralPath $overrides.DESKTOP_AI_COMPANION_DATA_ROOT) -or
                        -not $errorText.StartsWith($expectedFirstLine, [StringComparison]::Ordinal)) {
                        throw 'A malformed diagnostic did not preserve its argument and refuse before app data or diagnostic dispatch.'
                    }
                }
                finally { $probe.Dispose() }
                $refusalIndex++
            }
            Write-Host "EarlyRefusalCases=$refusalIndex ActualArgumentsVerified=True DataRootCreated=False"
            $hardening = Start-IsolatedHostProbe $exe '--hardening-selftest'
            $hardeningErrors = $hardening.StandardError.ReadToEndAsync()
            try {
                if (-not $hardening.WaitForExit(60000)) {
                    $hardening.Kill()
                    $hardening.WaitForExit()
                    throw 'Host hardening self-test exceeded 60 seconds.'
                }
                [IO.File]::WriteAllText((Join-Path $runRoot 'hardening.err'), $hardeningErrors.GetAwaiter().GetResult())
                if ($hardening.ExitCode -ne 0) { throw 'Host hardening self-test failed.' }
                $marker = Join-Path $overrides.TEMP 'dp-hardening-selftest.txt'
                if (-not (Test-Path -LiteralPath $marker) -or
                    (Get-Content -LiteralPath $marker -Raw) -notmatch '(?m)^RESULT=PASS\s*$') {
                    throw 'The host hardening self-test did not write its PASS marker.'
                }
            }
            finally { $hardening.Dispose() }
            $gateExit = 0
        }
        'Mutation' {
            & python -X utf8 (Join-Path $PSScriptRoot 'mutate-selftest-guards.py') '--only=layout-aibrain: a row carries an EnabledWhen of its own again'
            $gateExit = $LASTEXITCODE
        }
    }
}
finally {
    foreach ($name in $previous.Keys) {
        if ($null -eq $previous[$name]) {
            Remove-Item -LiteralPath ('Env:' + $name) -ErrorAction SilentlyContinue
        }
        else {
            [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
        }
    }
    # Windows keeps a tray icon record for every DesktopAICompanion.exe path that ever showed an icon, and lists them all
    # in Settings > Personalization > Taskbar > Other system tray icons. This run's builds and host self-tests run from
    # this worktree, never from the installed app, so their records are removed here, pass or fail (38 had piled up on
    # the maintainer's workstation by 2026-11-02). A cleanup that cannot finish says so; it never fails the gate.
    try {
        & (Join-Path $repoRoot 'tools\Remove-TrayIconRecords.ps1') -UnderPath $repoRoot | ForEach-Object { Write-Host "$_" }
    }
    catch {
        Write-Warning ('Tray icon records of this worktree were not removed: ' + $_.Exception.Message)
    }
}
if ($gateExit -eq 0) {
        # This owner has finished the selected gate. Keep its logs and test
        # evidence, but release the private SDK cache after successful work.
        # Failed/uncertain runs retain their cache for explicit later cleanup.
        try {
            $cleanup = Join-Path $repoRoot 'tools\agentbroker\Remove-CompletedGateCaches.ps1'
            $runId = Split-Path $runRoot -Leaf
            & pwsh -NoProfile -File $cleanup -CompletedRunIds $runId -Apply -MinimumAgeHours 0
            if ($LASTEXITCODE -ne 0) { Write-Warning 'The gate passed; its SDK cache was retained because safe cleanup did not finish.' }
        } catch {
            Write-Warning 'The gate passed; its SDK cache was retained because safe cleanup was unavailable.'
        }
        # The run's TEMP is scratch outside the checkout that Reserve-IsolatedGateRun created fresh, so a pass removes it by
        # that exact path; a failed run keeps it (a red self-test's kept markers live there) and names it below.
        try { if ([IO.Directory]::Exists($runTemp)) { [IO.Directory]::Delete($runTemp, $true) } }
        catch { Write-Warning ('The gate passed; its TEMP was kept because it could not be removed: ' + $runTemp) }
}
else { Write-Host "Isolated gate TEMP kept for inspection: $runTemp" }
exit $gateExit
