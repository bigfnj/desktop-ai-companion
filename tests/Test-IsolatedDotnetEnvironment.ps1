#requires -Version 5.1
<#
.SYNOPSIS
Exercise the actual isolated CLI environments without invoking the .NET SDK.
.EXAMPLE
pwsh -NoProfile -File tests/Test-IsolatedDotnetEnvironment.ps1
.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File tests/Test-IsolatedDotnetEnvironment.ps1 -Case Gate
.DESCRIPTION
Only disposable PowerShell children run. They refuse a missing PATH-write guard
before any SDK invocation. No registry or persistent PATH cleanup is performed.
#>
[CmdletBinding()]
param([ValidateSet('All', 'Gate', 'Controller')][string]$Case = 'All')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Case -ne 'Gate' -and $PSVersionTable.PSVersion.Major -lt 7) { throw 'Controller checks require PowerShell 7.' }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$utf8 = New-Object Text.UTF8Encoding($false, $true)
$checks = 0; $gateScenarios = 0; $controllerScenarios = 0
function Check([bool]$Condition, [string]$Description) {
    if (-not $Condition) { throw ('Test-IsolatedDotnetEnvironment.ps1: ' + $Description) }
    $script:checks++
}
function Parse-PublicScript([string]$Path) {
    $tokens = $null; $errors = $null
    $parsed = [Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    Check ($errors.Count -eq 0) ('public script parses: ' + [IO.Path]::GetFileName($Path))
    return $parsed
}
function Get-ActualFunctions($Ast, [string[]]$Names) {
    $text = ''
    foreach ($name in $Names) {
        $found = @($Ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $true) |
            Where-Object Name -CEQ $name)
        Check ($found.Count -eq 1) ('one actual function: ' + $name)
        $text += $found[0].Extent.Text + [Environment]::NewLine
    }
    return $text
}
function Set-ProcessValue([string]$Name, [AllowNull()]$Value) {
    if ($null -eq $Value) { Remove-Item -LiteralPath ('Env:' + $Name) -ErrorAction SilentlyContinue }
    else { [Environment]::SetEnvironmentVariable($Name, [string]$Value, 'Process') }
}
function Same-Value($Actual, $Expected) {
    if ($null -eq $Actual -or $null -eq $Expected) { return $null -eq $Actual -and $null -eq $Expected }
    return [string]::Equals([string]$Actual, [string]$Expected, [StringComparison]::Ordinal)
}

$gateAst = Parse-PublicScript (Join-Path $repo 'tests\Invoke-IsolatedGate.ps1')
. ([scriptblock]::Create((Get-ActualFunctions $gateAst @('Get-IsolatedGateTemp', 'Reserve-IsolatedGateRun', 'New-IsolatedGateEnvironment', 'ConvertTo-WindowsProcessArgument'))))
# ---- lane bl/e ----
# THE RUN'S TEMP IS OUTSIDE THE REPOSITORY (N-gate-isolated-temp-01): verify-source-ir.ps1 refuses a scratch root inside the
# checkout, and the gate hands it TEMP. And the run is RESERVED FRESH (Codex's review of lane E, 14ca9b52): an eight-hex id
# whose run root or TEMP already exists was reused, and a pass then deleted that TEMP recursively. The ACTUAL
# Reserve-IsolatedGateRun runs on a fixture repository and a fixture base TEMP outside it with injected ids: an id whose run
# root exists and one whose TEMP exists are both passed over, the third is created, the two folders it did not create keep
# their files, and an id that always collides is refused by name. Then the wrapper's ACTUAL top-level statements run with the
# reservation answered by a stand-in that records what it was asked, so the TEMP the children get is the one judged.
# WITNESS: the outside base is not itself inside the repository, so the outside-TEMP check is not passing on a refusal.
$outsideBase = [IO.Path]::GetTempPath()
$repoPrefix = $repo.TrimEnd('\') + '\'
Check (-not ([IO.Path]::GetFullPath($outsideBase).TrimEnd('\') + '\').StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) ('WITNESS the base TEMP of this test is outside the repository: ' + $outsideBase)
$igFixtureId = [guid]::NewGuid().ToString('N').Substring(0, 12)
$igRepo = Join-Path $repo ('artifacts\ig-reserve-' + $igFixtureId)
$igBase = Join-Path $outsideBase ('ig-base-' + $igFixtureId)
$igRepo2 = Join-Path $repo ('artifacts\ig-reserve2-' + $igFixtureId)
if ([IO.Directory]::Exists($igRepo) -or [IO.Directory]::Exists($igBase) -or [IO.Directory]::Exists($igRepo2)) { throw 'reservation_fixture_already_exists' }
try {
    $takenRoot = Join-Path $igRepo 'artifacts\isolated-gate\aaaaaaaa'
    $takenTemp = Join-Path $igBase 'dai-ig-bbbbbbbb'
    foreach ($taken in @($takenRoot, $takenTemp)) {
        [void][IO.Directory]::CreateDirectory($taken)
        [IO.File]::WriteAllText((Join-Path $taken 'not-this-run.txt'), 'kept')
    }
    $igIds = New-Object 'Collections.Generic.Queue[string]'
    foreach ($id in @('aaaaaaaa', 'bbbbbbbb', 'cccccccc')) { $igIds.Enqueue($id) }
    $reserved = Reserve-IsolatedGateRun $igRepo $igBase { $igIds.Dequeue() }
    Check ($reserved.Id -ceq 'cccccccc' -and $reserved.Root -ceq (Join-Path $igRepo 'artifacts\isolated-gate\cccccccc') -and
           $reserved.Temp -ceq [IO.Path]::GetFullPath((Join-Path $igBase 'dai-ig-cccccccc'))) ('the reservation passes over an id whose run root or TEMP exists and takes the next: ' + $reserved.Id)
    Check ([IO.Directory]::Exists($reserved.Root) -and [IO.Directory]::Exists($reserved.Temp) -and
           @(Get-ChildItem -LiteralPath $reserved.Root -Force).Count -eq 0 -and @(Get-ChildItem -LiteralPath $reserved.Temp -Force).Count -eq 0) 'the reserved run root and TEMP are created fresh and empty'
    Check ([IO.File]::Exists((Join-Path $takenRoot 'not-this-run.txt')) -and [IO.File]::Exists((Join-Path $takenTemp 'not-this-run.txt'))) 'the folders of the ids passed over keep their files'
    $exhausted = ''
    try { $null = Reserve-IsolatedGateRun $igRepo $igBase { 'aaaaaaaa' } } catch { $exhausted = $_.Exception.Message }
    Check ($exhausted.StartsWith('ISOLATED_GATE_RUN_RESERVATION_FAILED: ', [StringComparison]::Ordinal)) ('an id that always collides is refused by name: ' + $exhausted)
    # EXCLUSIVE (Codex's round-2 review, c85e1e74): a check for the folders and then CreateDirectory let two gates that drew the
    # same id at once share one tree. A contender that has just claimed dddddddd (its claim file exists, its folders do not
    # yet) keeps it: this reservation takes eeeeeeee and creates nothing under dddddddd. Two reservations drawing the same
    # ids one after the other get different runs.
    $contenderClaim = Join-Path $igRepo 'artifacts\isolated-gate\dddddddd.claim'
    [IO.File]::WriteAllText($contenderClaim, 'another gate')
    $igIds = New-Object 'Collections.Generic.Queue[string]'
    foreach ($id in @('dddddddd', 'eeeeeeee')) { $igIds.Enqueue($id) }
    $second = Reserve-IsolatedGateRun $igRepo $igBase { $igIds.Dequeue() }
    Check ($second.Id -ceq 'eeeeeeee' -and -not [IO.Directory]::Exists((Join-Path $igRepo 'artifacts\isolated-gate\dddddddd')) -and
           -not [IO.Directory]::Exists((Join-Path $igBase 'dai-ig-dddddddd')) -and [IO.File]::ReadAllText($contenderClaim) -ceq 'another gate') ('an id another gate has claimed is left to it: ' + $second.Id)
    $sameA = Reserve-IsolatedGateRun $igRepo $igBase { 'ffffffff' }
    $sameB = ''
    try { $null = Reserve-IsolatedGateRun $igRepo $igBase { 'ffffffff' } } catch { $sameB = $_.Exception.Message }
    Check ($sameA.Id -ceq 'ffffffff' -and $sameB.StartsWith('ISOLATED_GATE_RUN_RESERVATION_FAILED: ', [StringComparison]::Ordinal)) 'two reservations drawing the same id cannot both hold it'
    # A FAILING reservation rolls back only what it created: the run root it made and its claim go, a sentinel in the
    # base TEMP it never made stays.
    $sentinel = Join-Path $igBase 'not-this-run.txt'
    [IO.File]::WriteAllText($sentinel, 'kept')
    $failed = ''
    try {
        $null = Reserve-IsolatedGateRun $igRepo $igBase { 'gggggggg' } {
            param($path) if ($path -like '*dai-ig-gggggggg') { throw 'synthetic create failure' }; [void][IO.Directory]::CreateDirectory($path) }
    } catch { $failed = $_.Exception.Message }
    Check ($failed.StartsWith('ISOLATED_GATE_RUN_RESERVATION_FAILED: ', [StringComparison]::Ordinal) -and
           -not [IO.Directory]::Exists((Join-Path $igRepo 'artifacts\isolated-gate\gggggggg')) -and
           -not [IO.File]::Exists((Join-Path $igRepo 'artifacts\isolated-gate\gggggggg.claim')) -and
           -not [IO.File]::Exists((Join-Path $igBase 'dai-ig-gggggggg.claim')) -and
           [IO.File]::Exists($sentinel)) ('a failed reservation rolls back only its own creations: ' + $failed)
    # TWO CHECKOUTS, ONE BASE TEMP (Codex's round-3 review, 4ff79e4a). The run root's claim is per checkout, but the run's
    # TEMP is <base>\dai-ig-<id>, shared by every checkout started with that TEMP. A second checkout drawing the same id while
    # the first is between its checks and its TEMP creation (the creation seam runs it there) must not get the same TEMP:
    # it takes the next id, and keeps no claim for the one it gave up.
    $script:igInner = $null
    $outer = Reserve-IsolatedGateRun $igRepo $igBase { 'hhhhhhhh' } {
        param($path)
        if ($path -like '*dai-ig-hhhhhhhh' -and $null -eq $script:igInner) {
            $innerIds = New-Object 'Collections.Generic.Queue[string]'
            foreach ($id in @('hhhhhhhh', 'iiiiiiii')) { $innerIds.Enqueue($id) }
            $script:igInner = Reserve-IsolatedGateRun $igRepo2 $igBase { $innerIds.Dequeue() }
        }
        [void][IO.Directory]::CreateDirectory($path)
    }
    Check ($outer.Id -ceq 'hhhhhhhh' -and $null -ne $script:igInner -and $script:igInner.Id -ceq 'iiiiiiii' -and $script:igInner.Temp -cne $outer.Temp -and
           -not [IO.File]::Exists((Join-Path $igRepo2 'artifacts\isolated-gate\hhhhhhhh.claim')) -and [IO.Directory]::Exists($outer.Temp)) (
        'two checkouts sharing one base TEMP cannot both hold one run TEMP: ' + $outer.Temp + ' and ' + $(if ($script:igInner) { $script:igInner.Temp } else { 'none' }))
}
finally {
    # Only the three fixture roots this block created, by their exact paths.
    foreach ($owned in @($igRepo, $igBase, $igRepo2)) { if ([IO.Directory]::Exists($owned)) { [IO.Directory]::Delete($owned, $true) } }
}
Check (-not [IO.Directory]::Exists($igRepo) -and -not [IO.Directory]::Exists($igBase) -and -not [IO.Directory]::Exists($igRepo2)) 'the reservation fixture roots are removed'
$gateAssignments = @{}
foreach ($assigned in @('run', 'runId', 'runRoot', 'runTemp', 'overrides')) {
    $found = @($gateAst.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -ceq ('$' + $assigned) })
    Check ($found.Count -eq 1) ('one actual gate assignment: $' + $assigned)
    $gateAssignments[$assigned] = $found[0].Extent.Text
}
$gateTempProbe = & {
    $repoRoot = $repo
    $script:igAsked = $null
    function Reserve-IsolatedGateRun([string]$RepoRoot, [string]$BaseTemp, [scriptblock]$NewId) {
        $script:igAsked = @($RepoRoot, $BaseTemp)
        # Built here, not through Get-IsolatedGateTemp, so a wrong base reaches the checks below instead of that refusal.
        return [pscustomobject]@{ Id = 'abcd1234'; Root = (Join-Path $RepoRoot 'artifacts\isolated-gate\abcd1234')
            Temp = [IO.Path]::GetFullPath((Join-Path $BaseTemp 'dai-ig-abcd1234')) }
    }
    foreach ($assigned in @('run', 'runId', 'runRoot', 'runTemp', 'overrides')) { . ([scriptblock]::Create($gateAssignments[$assigned])) }
    $overrides
}
Check (@($script:igAsked).Count -eq 2 -and $script:igAsked[0] -ceq $repo -and $script:igAsked[1] -ceq [IO.Path]::GetTempPath()) 'the wrapper reserves its run from the repository and the TEMP it was started with'
$gateTemp = [IO.Path]::GetFullPath([string]$gateTempProbe.TEMP)
Check (-not ($gateTemp.TrimEnd('\') + '\').StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase) -and
       $gateTempProbe.TMP -ceq $gateTempProbe.TEMP -and [IO.Path]::GetFileName($gateTemp) -ceq 'dai-ig-abcd1234') ('the isolated gate TEMP is outside the repository, the run''s own folder: ' + $gateTemp)
$insideRefusal = ''
try { $null = Get-IsolatedGateTemp $repo (Join-Path $repo 'artifacts') 'abcd1234' } catch { $insideRefusal = $_.Exception.Message }
Check ($insideRefusal.StartsWith('ISOLATED_GATE_TEMP_INSIDE_REPOSITORY: ', [StringComparison]::Ordinal)) ('a base TEMP inside the repository is refused by name: ' + $insideRefusal)
# Retain the production environment setup and finally verbatim. Replace ONLY
# the SDK/test dispatch switch with a child probe, so the healthy and negative
# witnesses cannot reach dotnet, package installation, registry tests or input. The finally's
# tray cleanup is redirected to a synthetic script below, never the real registry helper.
$gateTries = @($gateAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] })
Check ($gateTries.Count -eq 1 -and $null -ne $gateTries[0].Finally) 'one actual gate try/finally'
$gateTry = $gateTries[0]
Check ($gateTry.Body.Statements.Count -eq 2 -and $gateTry.Body.Statements[0] -is [Management.Automation.Language.ForEachStatementAst]) 'gate has only environment setup before replaced dispatch'
$dispatch = @($gateTry.Body.Statements | Where-Object { $_ -is [Management.Automation.Language.SwitchStatementAst] })
Check ($dispatch.Count -eq 1 -and $dispatch[0].Condition.Extent.Text -ceq '$Check') 'one actual gate dispatch switch'
$offset = $dispatch[0].Extent.StartOffset - $gateTry.Extent.StartOffset
$safeTry = $gateTry.Extent.Text.Remove($offset, $dispatch[0].Extent.Text.Length).Insert($offset, '& $ProbeAction')
$gateProbe = [scriptblock]::Create($safeTry)
if ($Case -ne 'Gate') {
    $controllerAst = Parse-PublicScript (Join-Path $repo 'tools\agentbroker\Invoke-MutationShards.ps1')
    . ([scriptblock]::Create((Get-ActualFunctions $controllerAst @('Assert-Fixed', 'New-ShardEnvironment', 'Invoke-Captured'))))
}

$artifacts = Join-Path $repo 'artifacts'
$scratch = Join-Path $artifacts ('dotnet-env-' + [guid]::NewGuid().ToString('N'))
if ([IO.Directory]::Exists($scratch) -or [IO.File]::Exists($scratch)) { throw 'probe_root_already_exists' }
[void][IO.Directory]::CreateDirectory($scratch)
$repoRoot = Join-Path $scratch 'gate-fixture'
[void][IO.Directory]::CreateDirectory((Join-Path $repoRoot 'tools'))
$trayProbe = @'
param([string]$UnderPath)
$expected = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
if ([IO.Path]::GetFullPath($UnderPath) -cne $expected) { throw 'synthetic_tray_cleanup_root_wrong' }
[IO.File]::AppendAllText((Join-Path $expected 'tray-cleanup-calls.txt'), "cleanup`n")
'@
[IO.File]::WriteAllText((Join-Path $repoRoot 'tools\Remove-TrayIconRecords.ps1'), $trayProbe, $utf8)
$probePath = Join-Path $scratch 'child-probe.ps1'
$probeSource = @'
#requires -Version 5.1
param([string]$ExpectedHome, [ValidateSet('Success','Failure')][string]$Outcome, [switch]$RefuseGitIdentity)
if ($RefuseGitIdentity) {
    $inherited = @(@('GIT_AUTHOR_NAME', 'GIT_AUTHOR_EMAIL', 'GIT_AUTHOR_DATE', 'GIT_COMMITTER_NAME', 'GIT_COMMITTER_EMAIL', 'GIT_COMMITTER_DATE') |
        Where-Object { $null -ne [Environment]::GetEnvironmentVariable($_, 'Process') })
    if ($inherited.Count -gt 0) { Write-Output ('InheritedGitIdentity=' + ($inherited -join ',')); exit 76 }
}
$guard = [Environment]::GetEnvironmentVariable('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', 'Process')
$cliHome = [Environment]::GetEnvironmentVariable('DOTNET_CLI_HOME', 'Process')
if ($guard -cne '0') { Write-Output 'GuardRefusedBeforeSdk=True'; exit 74 }
if (-not [string]::Equals($cliHome, $ExpectedHome, [StringComparison]::Ordinal)) { Write-Output 'WrongCliHome=True'; exit 75 }
if ($env:MSBUILDDISABLENODEREUSE -cne '1') { Write-Output 'MSBuildNodeReuseRefusedBeforeSdk=True'; exit 77 }
Write-Output 'Guard=0;ExpectedCliHome=True;MSBuildNodeReuseDisabled=True;SdkCommandsExecuted=0;PersistentPathWrites=0'
if ($Outcome -ceq 'Failure') { exit 17 }
exit 0
'@
[IO.File]::WriteAllText($probePath, $probeSource, $utf8)
$shellName = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' }
$shell = Join-Path $PSHOME $shellName
function Invoke-Probe([string]$CliHome, [string]$Outcome, [switch]$RefuseGitIdentity) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $shell
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $probeArguments = @('-NoProfile', '-File', $probePath, '-ExpectedHome', $CliHome, '-Outcome', $Outcome)
    if ($RefuseGitIdentity) { $probeArguments += '-RefuseGitIdentity' }
    $info.Arguments = ($probeArguments | ForEach-Object { ConvertTo-WindowsProcessArgument $_ }) -join ' '
    $child = New-Object Diagnostics.Process
    $child.StartInfo = $info
    try {
        Check ($child.Start()) 'owned probe started'
        $output = $child.StandardOutput.ReadToEndAsync(); $errorOutput = $child.StandardError.ReadToEndAsync()
        if (-not $child.WaitForExit(15000)) {
            $child.Kill()
            if (-not $child.WaitForExit(5000)) { throw 'owned_probe_cleanup_timeout' }
            throw 'owned_probe_timeout'
        }
        $text = $output.GetAwaiter().GetResult(); $errorText = $errorOutput.GetAwaiter().GetResult()
        Check ([string]::IsNullOrWhiteSpace($errorText)) 'owned probe stderr empty'
        return @{ Code = $child.ExitCode; Text = $text }
    }
    finally { $child.Dispose() }
}
function Assert-ProbeResult($Result, [string]$Outcome, [string]$Lane) {
    $expected = if ($Outcome -ceq 'Failure') { 17 } else { 0 }
    Check ($Result.Code -ne 77) ($Lane + ' child requires MSBUILDDISABLENODEREUSE=1 before SDK')
    Check ($Result.Code -eq $expected) ($Lane + ' child refuses unsafe environment before SDK, actual exit ' + $Result.Code)
    Check ($Result.Text.Trim() -ceq 'Guard=0;ExpectedCliHome=True;MSBuildNodeReuseDisabled=True;SdkCommandsExecuted=0;PersistentPathWrites=0') ($Lane + ' child observed both guards and isolated home')
}

# ---- lane 1108-t ----
# NO INHERITED GIT IDENTITY (RS-1106-03, marathon-1106 DECISIONS 287). Every Gate scenario below runs with all six identity
# variables seeded in this caller, as a release launcher sets them; the gate's child must see none of them, and the caller
# gets its own values back. WITNESS first: the same probe started directly, without the gate, reports all six, so the
# child's "none" is not a probe that cannot see them.
$gitIdentity = @('GIT_AUTHOR_NAME', 'GIT_AUTHOR_EMAIL', 'GIT_AUTHOR_DATE', 'GIT_COMMITTER_NAME', 'GIT_COMMITTER_EMAIL', 'GIT_COMMITTER_DATE')
$gitSeed = @{ GIT_AUTHOR_NAME = 'Inherited Publisher'; GIT_AUTHOR_EMAIL = 'inherited-publisher'; GIT_AUTHOR_DATE = '2001-02-03T04:05:06Z'
    GIT_COMMITTER_NAME = 'Inherited Publisher'; GIT_COMMITTER_EMAIL = 'inherited-publisher'; GIT_COMMITTER_DATE = '2001-02-03T04:05:06Z' }
$caller = @{}
foreach ($name in @('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', 'DOTNET_CLI_HOME', 'MSBUILDDISABLENODEREUSE', 'PATH') + $gitIdentity) {
    $caller[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    if ($Case -ne 'Controller') {
        foreach ($name in $gitIdentity) { Set-ProcessValue $name $gitSeed[$name] }
        $direct = Invoke-Probe (Join-Path $scratch 'witness-home') 'Success' -RefuseGitIdentity
        Check ($direct.Code -eq 76 -and $direct.Text.Trim() -ceq ('InheritedGitIdentity=' + ($gitIdentity -join ','))) ('WITNESS a child started outside the gate sees the seeded Git identity: exit ' + $direct.Code + ' ' + $direct.Text.Trim())
        foreach ($name in $gitIdentity) { Set-ProcessValue $name $caller[$name] }
    }
    foreach ($seed in @('Absent', 'Enabled', 'Disabled')) {
        $seedGuard = if ($seed -ceq 'Absent') { $null } elseif ($seed -ceq 'Enabled') { '1' } else { '0' }
        $seedHome = if ($seed -ceq 'Absent') { $null } else { Join-Path $scratch ('caller-' + $seed) }
        foreach ($outcome in @('Success', 'Failure')) {
            Set-ProcessValue 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH' $seedGuard
            Set-ProcessValue 'MSBUILDDISABLENODEREUSE' $seedGuard
            Set-ProcessValue 'DOTNET_CLI_HOME' $seedHome
            if ($Case -ne 'Controller') {
                $gateRun = Join-Path $scratch ('gate-' + $seed + '-' + $outcome)
                $overrides = New-IsolatedGateEnvironment $gateRun (Join-Path $gateRun 'tmp')
                $previous = @{}; $record = @{}; $message = ''
                $ProbeAction = {
                    $record.Child = Invoke-Probe $overrides.DOTNET_CLI_HOME $outcome -RefuseGitIdentity
                    if ($record.Child.Code -ne 0) { throw 'owned_probe_requested_failure' }
                }
                foreach ($name in $gitIdentity) { Set-ProcessValue $name $gitSeed[$name] }
                try { & $gateProbe } catch { $message = $_.Exception.Message }
                Check ($record.ContainsKey('Child')) ('Gate executed owned child: ' + $message)
                Check ($record.Child.Code -ne 76) ('Gate child inherited no Git identity: ' + $record.Child.Text.Trim())
                Check (@($gitIdentity | Where-Object { -not (Same-Value ([Environment]::GetEnvironmentVariable($_, 'Process')) $gitSeed[$_]) }).Count -eq 0) 'Gate restored the caller''s Git identity variables'
                foreach ($name in $gitIdentity) { Set-ProcessValue $name $caller[$name] }
                Assert-ProbeResult $record.Child $outcome 'Gate'
                Check ($message -ceq $(if ($outcome -ceq 'Failure') { 'owned_probe_requested_failure' } else { '' })) 'Gate preserved success or failure'
                Check (Same-Value ([Environment]::GetEnvironmentVariable('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', 'Process')) $seedGuard) 'Gate restored caller guard including absence'
                Check (Same-Value ([Environment]::GetEnvironmentVariable('DOTNET_CLI_HOME', 'Process')) $seedHome) 'Gate restored caller home including absence'
                Check (Same-Value ([Environment]::GetEnvironmentVariable('MSBUILDDISABLENODEREUSE', 'Process')) $seedGuard) 'Gate restored caller MSBuild node reuse setting including absence'
                Check (Same-Value ([Environment]::GetEnvironmentVariable('PATH', 'Process')) $caller.PATH) 'Gate preserved caller process PATH'
                $gateScenarios++
            }
            if ($Case -ne 'Gate') {
                $pool = Join-Path $scratch ('pool-' + $seed + '-' + $outcome)
                $environment = New-ShardEnvironment $pool 2 @('C:\probe-tool-one', 'C:\probe-tool-two') $caller.PATH
                Check ($environment.PATH -ceq ('C:\probe-tool-one;C:\probe-tool-two;' + $caller.PATH)) 'Controller retains tool and inherited PATH order'
                Check ([IO.Directory]::Exists($environment.DOTNET_CLI_HOME)) 'Controller owns private CLI home'
                $result = Invoke-Captured $shell @('-NoProfile', '-File', $probePath, '-ExpectedHome', $environment.DOTNET_CLI_HOME, '-Outcome', $outcome) $scratch $environment 15
                Assert-ProbeResult $result $outcome 'Controller'
                Check (Same-Value ([Environment]::GetEnvironmentVariable('DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', 'Process')) $seedGuard) 'Controller never mutates caller guard'
                Check (Same-Value ([Environment]::GetEnvironmentVariable('DOTNET_CLI_HOME', 'Process')) $seedHome) 'Controller never mutates caller home'
                Check (Same-Value ([Environment]::GetEnvironmentVariable('PATH', 'Process')) $caller.PATH) 'Controller never mutates caller process PATH'
                $controllerScenarios++
            }
        }
    }
}
finally {
    foreach ($name in $caller.Keys) { Set-ProcessValue $name $caller[$name] }
}
if ($Case -ne 'Controller') {
    $trayCalls = @(Get-Content -LiteralPath (Join-Path $repoRoot 'tray-cleanup-calls.txt'))
    Check ($trayCalls.Count -eq $gateScenarios -and @($trayCalls | Where-Object { $_ -cne 'cleanup' }).Count -eq 0) 'gate finally reached only the synthetic tray cleanup for every outcome'
}
$result = [ordered]@{ Result = 'PASS'; Checks = $checks; GateScenarios = $gateScenarios; ControllerScenarios = $controllerScenarios;
    PowerShellMajor = $PSVersionTable.PSVersion.Major; RealSdkInvoked = $false; PersistentPathCleanupPerformed = $false }
[IO.File]::WriteAllText((Join-Path $scratch 'result.json'), ($result | ConvertTo-Json), $utf8)
$result | ConvertTo-Json -Compress
Write-Output ('Evidence=' + $scratch)
