#requires -Version 5.1
<#
.SYNOPSIS
    The changed-path map's checks (N-tests-changed-path-map-01): the live map has no problems, and every selection
    rule holds on a throwaway repository built to exercise it.

.DESCRIPTION
    LIVE. The map of this repository (tests\ChangedPathMap.ps1 over tests\changed-path-suites.psd1) must have no
    problem: no degraded derivation, no tracked path that maps to no suite (each named, 'UNMAPPED <path>'), no
    disagreement between tests\run-gate.ps1 and the suite table, no hand rule that matches nothing or whose reader no
    suite runs, no path placed by blanket rules alone that the table's BlanketOnly list leaves out, and every Expect
    placement still holding. The problems are read from the decision the runner makes (-Base HEAD), so a repository
    this case passes is one the runner does not fail. It also lists every path placed by blanket rules alone, listed
    or not. One CASE line; every problem is printed above it.

    FIXTURE. A real git repository under artifacts\ (gitignored), built so that each rule is the only way one file is
    placed: projects with a folder they own, a reference, a payload reference, an explicit include, an Import, an
    implicit Directory.Build.props, a property value, a table property, a wildcard and a package property; suite
    scripts that name files from the root, from their own folder, from the parent folder, behind a variable, as a
    folder, as a content folder, through a followed helper, through a nested Join-Path, a variable plus a leaf,
    Split-Path, [IO.Path]::Combine and an expandable string, through a Python segment chain, a Python import, a
    from-import of a submodule and a module loaded by bare name, and in a sentence; a suite whose entry is not
    followed; hand rules of every kind, a blanket one with its list, and pinned placements; a workflow under a folder
    whose name starts with a dot; a fake tests\run-gate.ps1;
    and copies of the library and runner under test. Each case changes the working tree from a known commit and
    asserts one thing: a selection (scope, the non-always suites, and for a full set the reason), a degraded
    derivation, a problem the check lists, the range a decision reports, or what the runner prints, runs and exits
    with. Breaking one rule fails the case that guards it and, where the fixture can keep them apart, no other.

    The runner and this file's live mode run as children of the PowerShell edition running this file, so
    'powershell.exe -File' checks Windows PowerShell 5.1 and 'pwsh -File' checks PowerShell 7. No case runs a real
    suite: the fixture's suites are one-line scripts and its gate prints a marker.

    Prints the SHA-256 of the library, the runner and this file as loaded (a mutation run proves which copy it judged),
    one 'CASE <id> PASS|FAIL' line per case, and 'ChangedPathMapChecks=<n> failed=<m>'. Throws after the last case when
    any failed, and removes the scratch repository either way.

    -Workflow points the case unfiltered-problems-workflow at another copy of .github/workflows/changed-path-map-problems.yml
    (a mutation run hands in a mutant); that case reads the file's text, with no fixture, and runs unless -LiveOnly.
    -Library and -Runner point at other copies (a mutation run hands in a mutant). -LiveOnly and -FixtureOnly run one
    half; -RepoRoot points the live half at another repository (the fixture's coverage case runs this file that way).
    -Only runs the named fixture cases, for iterating; a real run takes them all. A name that matches no case fails the
    run, naming it, so a mistyped filter cannot pass having checked nothing.

.EXAMPLE
    pwsh -NoProfile -File tests/Test-ChangedPathMap.ps1
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests/Test-ChangedPathMap.ps1
#>
[CmdletBinding()]
param(
    [string]$Library = '',
    [string]$Runner = '',
    [string]$RepoRoot = '',
    [string]$Workflow = '',
    [switch]$LiveOnly,
    [switch]$FixtureOnly,
    [string[]]$Only = @()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Here, not in the param block: Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults.
if ([string]::IsNullOrEmpty($Library)) { $Library = Join-Path $PSScriptRoot 'ChangedPathMap.ps1' }
if ([string]::IsNullOrEmpty($Runner)) { $Runner = Join-Path $PSScriptRoot 'Invoke-ChangedPathSuites.ps1' }
if ([string]::IsNullOrEmpty($RepoRoot)) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
$Library = [IO.Path]::GetFullPath($Library)
$Runner = [IO.Path]::GetFullPath($Runner)
$RepoRoot = [IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')
if ([string]::IsNullOrEmpty($Workflow)) { $Workflow = Join-Path $RepoRoot '.github\workflows\changed-path-map-problems.yml' }
$Workflow = [IO.Path]::GetFullPath($Workflow)
foreach ($required in @($Library, $Runner)) {
    if (-not [IO.File]::Exists($required)) { throw ('Test-ChangedPathMap.ps1: no file at ' + $required) }
}
# -File passes 'a,b' as one string.
$Only = @($Only | ForEach-Object { $_.Split(',') } | Where-Object { $_ })
if ($LiveOnly -and $Only.Count -gt 0) { throw 'Test-ChangedPathMap.ps1: -Only names fixture cases, and -LiveOnly runs none of them' }
. $Library
. (Join-Path $PSScriptRoot 'OwnedTestTree.ps1')

$shell = (Get-Process -Id $PID).Path
$edition = [string]$PSVersionTable.PSEdition + ' ' + [string]$PSVersionTable.PSVersion
$utf8 = New-Object Text.UTF8Encoding($false)
$sha256 = [Security.Cryptography.SHA256]::Create()
function Get-FileSha256([string]$Path) {
    return ([BitConverter]::ToString($script:sha256.ComputeHash([IO.File]::ReadAllBytes($Path)))).Replace('-', '').ToLowerInvariant()
}
Write-Output ('LIBRARY=' + $Library + ' SHA256=' + (Get-FileSha256 $Library))
Write-Output ('RUNNER=' + $Runner + ' SHA256=' + (Get-FileSha256 $Runner))
Write-Output ('TEST=' + $PSCommandPath + ' SHA256=' + (Get-FileSha256 $PSCommandPath))
Write-Output ('EDITION=' + $edition)

$caseCount = 0
$failedCases = New-Object 'Collections.Generic.List[string]'

function Write-CaseResult([string]$Id, [string[]]$Problems, [string]$Observed) {
    $script:caseCount++
    $verdict = if ($Problems.Count -eq 0) { 'PASS' } else { 'FAIL' }
    $line = 'CASE ' + $Id + ' ' + $verdict + ' observed=' + $Observed
    if ($Problems.Count -gt 0) {
        $line += ' problems=' + ($Problems -join '; ')
        $script:failedCases.Add($Id)
    }
    Write-Output $line
}

# ---- live: this repository's map ----
if (-not $FixtureOnly) {
    $liveProblems = @()
    try {
        # The decision the runner makes for -Base HEAD, so the problems are the ones a lane run would fail on (review R1).
        $deriveWatch = [Diagnostics.Stopwatch]::StartNew()
        $liveDecision = Get-PathMapDecision $RepoRoot 'HEAD'
        $deriveWatch.Stop()
        $liveMap = $liveDecision.Map
        if ($null -eq $liveMap) { throw ('the decision holds no map: ' + $liveDecision.Reason) }
        Write-Output ('  LIVE-DERIVED paths=' + $liveMap.Context.Tracked.Count + ' seconds=' + [Math]::Round($deriveWatch.Elapsed.TotalSeconds, 1).ToString([Globalization.CultureInfo]::InvariantCulture))
        # Added, not wrapped: @() around the list would make a one-element list holding it.
        $liveProblems += $liveDecision.Problems
        # Every path placed by blanket rules alone, listed or not, so a reader sees the whole set; a listed path that is
        # now placed otherwise is a note, since the list only has to cover the set, not equal it.
        foreach ($pair in $liveMap.BlanketOnly.GetEnumerator()) {
            Write-Output ('  LIVE-BLANKET-ONLY ' + $pair.Key + ' rules=' + $pair.Value + ' listed=' + $(if ($liveMap.Table.BlanketOnly.Contains($pair.Key)) { 'yes' } else { 'no' }))
        }
        foreach ($path in @($liveMap.Table.BlanketOnly | Sort-Object)) {
            if (-not $liveMap.BlanketOnly.ContainsKey($path)) { Write-Output ('  LIVE-NOTE ' + $path + ' is in BlanketOnly but no longer placed by blanket rules alone; its entry can go') }
        }
        Write-Output ('  LIVE-BLANKET-ONLY-COUNT ' + $liveMap.BlanketOnly.Count + ' listed=' + $liveMap.Table.BlanketOnly.Count)
    }
    catch { $liveProblems += ('NOT-DERIVED ' + $_.Exception.Message) }
    $shown = 0
    foreach ($problem in $liveProblems) {
        if ($shown -ge 200) { Write-Output ('  LIVE-PROBLEM ... and ' + ($liveProblems.Count - $shown) + ' more'); break }
        Write-Output ('  LIVE-PROBLEM ' + $problem)
        $shown++
    }
    $liveSummary = if ($liveProblems.Count -eq 0) { 'no problems' } else { ([string]$liveProblems.Count + ' problem(s), first: ' + $liveProblems[0]) }
    $liveFailures = @()
    if ($liveProblems.Count -gt 0) { $liveFailures = @('the live map has problems; fix the table or the files (tests/Invoke-ChangedPathSuites.ps1 -Explain shows how a path is placed)') }
    Write-CaseResult 'live-map-has-no-problems' $liveFailures $liveSummary
}

if ($LiveOnly) {
    Write-Output ('ChangedPathMapChecks=' + $caseCount + ' failed=' + $failedCases.Count)
    if ($failedCases.Count -gt 0) { throw ('Test-ChangedPathMap.ps1: ' + $failedCases.Count + ' case(s) failed: ' + ($failedCases -join ', ')) }
    return
}

# Every case id this run offered, wanted or not, so an -Only name that matches none fails the run (review R6). Defined
# before the first case that is not a fixture case.
$offeredCases = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
function Test-Wanted([string]$Id) {
    [void]$script:offeredCases.Add($Id)
    return ($script:Only.Count -eq 0 -or $script:Only -contains $Id)
}

# ---- source: the CI job that fails on the map's problems for every push and pull request (review T1) ----
if (Test-Wanted 'unfiltered-problems-workflow') {
    $workflowProblems = @()
    $workflowObserved = 'no file'
    if (-not [IO.File]::Exists($Workflow)) { $workflowProblems += ('no workflow at ' + $Workflow) }
    else {
        Write-Output ('WORKFLOW=' + $Workflow + ' SHA256=' + (Get-FileSha256 $Workflow))
        $workflowLines = @([IO.File]::ReadAllLines($Workflow))
        $workflowObserved = '' + $workflowLines.Count + ' lines'
        # The condition is an absence: a paths or paths-ignore key anywhere filters the trigger, and a lane that adds a
        # file under no filtered path would then land its problem on master unchecked.
        $filters = @($workflowLines | Where-Object { $_ -match '\A\s*-?\s*(?:paths|paths-ignore|branches-ignore)\s*:' })
        if ($filters.Count -gt 0) { $workflowProblems += ('a filter on the trigger: ' + $filters[0].Trim()) }
        # Nor may anything switch the job or its step off while the lines below stay in place: a condition, a
        # continue-on-error, or an event types list (pull_request types: [closed] checks no pull request before it
        # merges). The job must name windows-2025, so a label no runner serves cannot leave it queued (review F2).
        $switches = @($workflowLines | Where-Object { $_ -match '\A\s*-?\s*(?:if|continue-on-error|types)\s*:' })
        if ($switches.Count -gt 0) { $workflowProblems += ('a key that can switch the check off: ' + $switches[0].Trim()) }
        $runsOn = @($workflowLines | Where-Object { $_ -match '\A\s*-?\s*runs-on\s*:' })
        if ($runsOn.Count -ne 1 -or $runsOn[0] -cnotmatch '\A    runs-on: windows-2025\s*\z') { $workflowProblems += 'the job does not run on windows-2025 alone (one runs-on line expected)' }
        foreach ($eventName in @('push', 'pull_request')) {
            if (@($workflowLines | Where-Object { $_ -cmatch ('\A  ' + $eventName + ':\s*\z') }).Count -ne 1) { $workflowProblems += ('no ' + $eventName + ' trigger') }
        }
        if (@($workflowLines | Where-Object { $_ -cmatch '\A    branches: \[main, master\]\s*\z' }).Count -ne 2) { $workflowProblems += 'push and pull_request do not both name main and master' }
        if (@($workflowLines | Where-Object { $_ -cmatch '\A\s+run: pwsh -NoProfile -File tests/Invoke-ChangedPathSuites\.ps1 -ListOnly\s*\z' }).Count -ne 1) {
            $workflowProblems += 'no step runs tests/Invoke-ChangedPathSuites.ps1 -ListOnly (with no -Base, so it needs no history)'
        }
    }
    Write-CaseResult 'unfiltered-problems-workflow' $workflowProblems $workflowObserved
}

# ---- fixture ----
$parent = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'
$scratch = Join-Path $parent ('changed-path-map-' + [guid]::NewGuid().ToString('N'))
[void](Assert-OwnedTestPath $scratch)
[void][IO.Directory]::CreateDirectory($scratch)
$hooks = Join-Path $scratch 'no-hooks'
[void][IO.Directory]::CreateDirectory($hooks)
$noExcludes = Join-Path $scratch 'no-excludes'
[IO.File]::WriteAllText($noExcludes, '', $utf8)
$repo = Join-Path $scratch 'repo'
$fixtureLibrary = Join-Path $repo 'tests\ChangedPathMap.ps1'
$fixtureRunner = Join-Path $repo 'tests\Invoke-ChangedPathSuites.ps1'
$hadFailure = $false

function Invoke-FixtureGit([string]$Root, [string[]]$Arguments, [switch]$AllowFailure) {
    # The fixture's own git: a fixed identity, no signing, hooks or background maintenance, so the owner's global git
    # configuration cannot change what is committed or keep a file open during cleanup (Test-ChangeScope.ps1's shape).
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $out = @(& git -C $Root -c core.quotePath=true -c user.name=changed-path-map-test `
            -c user.email=changed-path-map-test@example.invalid -c commit.gpgsign=false -c core.autocrlf=false `
            -c gc.auto=0 -c maintenance.auto=false -c ('core.hooksPath=' + $script:hooks) -c init.defaultBranch=master `
            @Arguments 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $saved }
    if ($code -ne 0 -and -not $AllowFailure) { throw ('fixture git ' + ($Arguments -join ' ') + ' exited ' + $code + ': ' + ($out -join ' | ')) }
    return $out
}

function Set-FixtureFile([string]$Relative, [string]$Text) {
    $full = Join-Path $script:repo $Relative.Replace('/', '\')
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($full))
    [IO.File]::WriteAllText($full, $Text.Replace("`r`n", "`n"), $script:utf8)
}

function Remove-FixtureFile([string]$Relative) {
    [IO.File]::Delete((Join-Path $script:repo $Relative.Replace('/', '\')))
}

function Remove-FixtureTracked([string]$Relative) { $null = Invoke-FixtureGit $script:repo @('rm', '-q', '--', $Relative) }

function Add-FixturePath([string]$Relative) { $null = Invoke-FixtureGit $script:repo @('add', '--', $Relative) }

function Save-FixtureCommit([string]$Message) {
    $null = Invoke-FixtureGit $script:repo @('add', '-A')
    $null = Invoke-FixtureGit $script:repo @('commit', '-q', '-m', $Message)
    return [string](@(Invoke-FixtureGit $script:repo @('rev-parse', 'HEAD'))[0]).Trim()
}

function Reset-Fixture([string]$Commit) {
    $null = Invoke-FixtureGit $script:repo @('reset', '-q', '--hard', $Commit)
    $null = Invoke-FixtureGit $script:repo @('clean', '-q', '-f', '-d')
}

function New-FixtureProject([string[]]$Items) {
    # A project file with one ItemGroup holding the given item elements.
    $lines = @('<Project Sdk="Microsoft.NET.Sdk">', '  <ItemGroup>') + @($Items | ForEach-Object { '    ' + $_ }) + @('  </ItemGroup>', '</Project>', '')
    return ($lines -join "`n")
}

function Test-DecisionCase([string]$Id, [string]$Reset, [string]$Base, [scriptblock]$Arrange, [string]$Scope,
                           [string[]]$Suites = @(), [string]$Reason = '', [switch]$Always) {
    # One selection, in-process through the library: the scope; for a partial one the non-always suites in table
    # order (and, with -Always, that the always suite is there too); for a full one the reason. An empty -Reset keeps
    # the working tree as the caller left it.
    if (-not (Test-Wanted $Id)) { return }
    $problems = @()
    $observed = '(not run)'
    try {
        if ($Reset) { Reset-Fixture $Reset }
        & $Arrange
        $decision = Get-PathMapDecision $script:repo $Base
        $selected = @($decision.Selected)
        $others = @($selected | Where-Object { $_ -cne 'always' })
        $observed = $decision.Scope + ' [' + ($others -join ',') + '] reason=' + $decision.Reason
        if ($decision.Scope -cne $Scope) { $problems += ('expected scope ' + $Scope) }
        elseif ($Scope -eq 'partial') {
            if (($others -join ',') -cne ($Suites -join ',')) { $problems += ('expected suites [' + ($Suites -join ',') + ']') }
            if ($Always -and $selected -notcontains 'always') { $problems += 'the suite every range runs is missing' }
        }
        if ($Reason -and $decision.Reason -cnotmatch $Reason) { $problems += ('expected a reason matching ' + $Reason) }
    }
    catch { $problems += ('threw: ' + $_.Exception.Message) }
    Write-CaseResult $Id $problems $observed
}

function Test-DegradedCase([string]$Id, [string]$Reset, [scriptblock]$Arrange, [string]$Pattern) {
    # One derivation, in-process: the map's Degraded list must hold a line matching the pattern, or be empty when the
    # pattern is empty. That the runner answers any degraded map with the full set is one decision case of its own.
    if (-not (Test-Wanted $Id)) { return }
    $problems = @()
    $observed = '(not run)'
    try {
        Reset-Fixture $Reset
        & $Arrange
        $degraded = @((Get-ChangedPathMap $script:repo).Degraded)
        $observed = [string]$degraded.Count + ' degraded' + $(if ($degraded.Count -gt 0) { ', first: ' + $degraded[0] } else { '' })
        if ($Pattern) {
            if (@($degraded | Where-Object { $_ -cmatch $Pattern }).Count -eq 0) { $problems += ('nothing degraded matches ' + $Pattern) }
        }
        elseif ($degraded.Count -gt 0) { $problems += 'expected no degraded derivation' }
    }
    catch { $problems += ('threw: ' + $_.Exception.Message) }
    Write-CaseResult $Id $problems $observed
}

function Test-ProblemCase([string]$Id, [string]$Reset, [scriptblock]$Arrange, [string]$Pattern) {
    # One problem the check lists, in-process: Get-ChangedPathMapProblems must list a line matching the pattern.
    if (-not (Test-Wanted $Id)) { return }
    $problems = @()
    $observed = '(not run)'
    try {
        Reset-Fixture $Reset
        & $Arrange
        $map = Get-ChangedPathMap $script:repo
        $found = Get-ChangedPathMapProblems $map
        $observed = [string]$found.Count + ' problem(s)' + $(if ($found.Count -gt 0) { ', first: ' + $found[0] } else { '' })
        if (@($found | Where-Object { $_ -cmatch $Pattern }).Count -eq 0) { $problems += ('no problem matches ' + $Pattern) }
    }
    catch { $problems += ('threw: ' + $_.Exception.Message) }
    Write-CaseResult $Id $problems $observed
}

function Invoke-FixtureChild([string]$Script, [string[]]$Arguments) {
    $saved = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = @(& $script:shell -NoProfile -ExecutionPolicy Bypass -File $Script @Arguments 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $saved }
    return [pscustomobject]@{ Lines = $lines; Exit = $code }
}

function Get-Markers($Run) {
    # The suites a child ran, from their one-line markers. Callers wrap the result in @().
    return @($Run.Lines | Where-Object { $_ -cmatch '\ASUITE-RAN \S+\z' } | ForEach-Object { $_.Substring('SUITE-RAN '.Length) })
}

function Test-Lines($Run, [string]$Pattern) { return @($Run.Lines | Where-Object { $_ -cmatch $Pattern }).Count }

# The fixture's files. Content folders (no script, no project): assets, cfg, content, data, docs, engine-data, icons,
# linked, media, reports, shared2. Every other top-level folder holds a script or a project. Each file a case changes
# is placed by one rule only: projects include their own sources explicitly, so a folder's ownership and an explicit
# include are separate ways in, and no script names a content folder by accident (a variable called $data would name
# the data folder in code and map all of it). The built names live under pyfiles, a folder that holds a script, so its
# bare name is ignored and only the built path can place each of them.
$fixtureFiles = [ordered]@{
    'global.json'                    = "{ `"sdk`": { `"version`": `"8.0.100`" } }`n"
    'Directory.Build.props'          = "<Project>`n  <PropertyGroup>`n    <Nullable>enable</Nullable>`n  </PropertyGroup>`n</Project>`n"
    'build/Common.targets'           = "<Project>`n  <PropertyGroup>`n    <FixtureCommon>1</FixtureCommon>`n  </PropertyGroup>`n</Project>`n"
    'app/App.csproj'                 = @'
<Project Sdk="Microsoft.NET.Sdk">
  <Import Project="$(MSBuildThisFileDirectory)..\build\Common.targets" />
  <PropertyGroup>
    <ApplicationIcon>..\icons\app.ico</ApplicationIcon>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="..\lib\Lib.csproj" />
    <ModulePayloadProject Include="..\payload\Payload.csproj" />
    <Compile Include="..\linked\Linked.cs" />
    <EmbeddedResource Include="$(FixtureRoot)\shared2\Shared2.txt" />
    <Content Include="..\media\**\*.png" />
    <PackageReference Include="Fixture.Package" Version="1.0.0" GeneratePathProperty="true" />
  </ItemGroup>
</Project>
'@
    'app/Program.cs'                 = "class Program { }`n"
    'app/Old.cs'                     = "class Old { }`n"
    'lib/Lib.csproj'                 = (New-FixtureProject @('<Compile Include="Lib.cs" />'))
    'lib/Lib.cs'                     = "class Lib { }`n"
    'payload/Payload.csproj'         = (New-FixtureProject @('<Compile Include="Payload.cs" />'))
    'payload/Payload.cs'             = "class Payload { }`n"
    'engine/Engine.csproj'           = (New-FixtureProject @('<Compile Include="Engine.cs" />'))
    'engine/Engine.cs'               = "class Engine { }`n"
    'engine/engine.cfg'              = "[engine]`n"
    'tools/Tool.csproj'              = (New-FixtureProject @('<Compile Include="Tool.cs" />'))
    'tools/Tool.cs'                  = "class Tool { }`n"
    'tools/tooldata.txt'             = "tool data`n"
    'probe/Probe.csproj'             = (New-FixtureProject @('<Compile Include="Probe.cs" />'))
    'probe/Probe.cs'                 = "class Probe { }`n"
    'linked/Linked.cs'               = "class Linked { }`n"
    'shared2/Shared2.txt'            = "shared`n"
    'icons/app.ico'                  = "not really an icon`n"
    'media/icons/a.png'              = "not really a png`n"
    'assets/logo.png'                = "not really a png either`n"
    'docs/guide.md'                  = "# Guide`n"
    'docs/offgate.md'                = "# Offgate notes`n"
    'pyfiles/sub.py'                 = "SUB = 1`n"
    'pyfiles/nested.cfg'             = "[nested]`n"
    'pyfiles/varleaf.cfg'            = "[varleaf]`n"
    'pyfiles/expanded.cfg'           = "[expanded]`n"
    'pyfiles/combined.cfg'           = "[combined]`n"
    'tests/test_alpha.py'            = "VALUE = 1`n"
    'tests/helperdata.txt'           = "helper data`n"
    'data/config.json'               = "{ `"config`": 1 }`n"
    'data/deep.json'                 = "{ `"deep`": 1 }`n"
    'data/stray.json'                = "{ `"stray`": 1 }`n"
    'reports/r1.log'                 = "a log`n"
    'pyfiles/__init__.py'            = "`n"
    'pyfiles/loader.py'              = "VALUE = 1`n"
    'pyfiles/inputs/input.txt'       = "input`n"
    'cfg/settings.ini'               = "[fixture]`n"
    'cfg/profiles/p1.ini'            = "[profile]`n"
    'content/a/item.xml'             = "<item />`n"
    'content/b/keep.xml'             = "<keep />`n"
    'engine-data/table.csv'          = "a,b`n"
    'tests/fixtures/engine-input.txt' = "engine input`n"
    'scripts/listed-probe.ps1'       = "Write-Output 'a probe run by hand'`n"
    '.github/workflows/ci.yml'       = "name: fixture`n"
    'tests/suite-app.ps1'            = "Write-Output 'SUITE-RAN app'`nWrite-Output ('SUITE-CWD ' + (Get-Location).Path)`n"
    'tests/suite-needer.ps1'         = "Write-Output 'SUITE-RAN needer'`n"
    'tests/suite-offgate.ps1'        = @'
$root = Split-Path -Parent $PSScriptRoot
$notes = Join-Path $root 'docs\offgate.md'
Write-Output 'SUITE-RAN offgate'
'@
    'tests/suite-always.ps1'         = "Write-Output 'SUITE-RAN always'`n"
    'tests/suite-engine.ps1'         = @'
$engineInput = Join-Path $PSScriptRoot 'fixtures\engine-input.txt'
$tablePath = Join-Path $PSScriptRoot '..\engine-data\table.csv'
$configPath = Join-Path $PSScriptRoot '..\engine\engine.cfg'
Write-Output 'SUITE-RAN engine'
'@
    'tests/suite-tool.ps1'           = @'
$root = Split-Path -Parent $PSScriptRoot
$toolFile = Join-Path $root 'tools\tooldata.txt'
$engineFolder = Join-Path $root 'engine'
$nested = Join-Path (Join-Path $root 'pyfiles') 'nested.cfg'
$pyRoot = Join-Path $root 'pyfiles'
$leafFile = Join-Path $pyRoot 'varleaf.cfg'
$expanded = "$pyRoot\expanded.cfg"
$combined = [IO.Path]::Combine($root, 'pyfiles', 'combined.cfg')
Write-Output 'SUITE-RAN tool'
'@
    'tests/suite-data.ps1'           = @'
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'tests\helpers\Helper.ps1')
$config = [IO.File]::ReadAllText((Join-Path $root 'data\config.json'))
$stray = Join-Path $root 'data\stray.json'
$logs = @(Get-ChildItem -LiteralPath $root -Recurse -Filter '*.log')
if ($config.Length -eq 0) { throw "the config is empty; tests\suite-tool.ps1 reads the tool data" }
Write-Output 'SUITE-RAN data'
'@
    'tests/helpers/Helper.ps1'       = @'
function Read-FixtureDeep([string]$Root) { return [IO.File]::ReadAllText((Join-Path $Root 'data\deep.json')) }
$helperData = Join-Path (Split-Path -Parent $PSScriptRoot) 'helperdata.txt'
'@
    'tests/suite-content.ps1'        = @'
$root = Split-Path -Parent $PSScriptRoot
$items = @(Get-ChildItem -LiteralPath (Join-Path $root 'content') -Recurse -File)
$settings = [IO.File]::ReadAllText("$root\cfg\settings.ini")
$settingsRoot = (Get-Item -LiteralPath $root).FullName
$localSettings = "$settingsRoot\cfg\settings.local.ini"
if ([IO.File]::Exists($localSettings)) { $settings += [IO.File]::ReadAllText($localSettings) }
$profileFolder = Join-Path $root 'cfg\profiles'
Write-Output 'SUITE-RAN content'
'@
    'tests/check_paths.py'           = @'
import os
import unittest
import pyfiles.loader
from pyfiles import sub

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
INPUT = os.path.join(ROOT, "pyfiles", "inputs", "input.txt")
SUITE = unittest.defaultTestLoader.loadTestsFromNames(("test_alpha",))
print("SUITE-RAN py")
'@
    'tests/run-gate.ps1'             = @'
$ErrorActionPreference = 'Stop'
$steps = @('tests\suite-app.ps1', 'tests\suite-engine.ps1', 'tests\suite-tool.ps1', 'tests\suite-data.ps1', 'tests\check_paths.py',
           'tests\suite-content.ps1', 'tests\suite-needer.ps1', 'tests\suite-always.ps1')
foreach ($step in $steps) { Write-Output ('FAKE-GATE-STEP ' + $step) }
Write-Output 'FAKE-GATE-RAN'
exit 0
'@
}

$fixtureTable = @'
@{
    Suites = @(
        @{ Id = 'app'; Entries = @('app/App.csproj', 'tests/suite-app.ps1'); Run = @(@{ Ps1 = 'tests\suite-app.ps1' }) }
        @{ Id = 'engine'; Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1'); Run = @(@{ Ps1 = 'tests\suite-engine.ps1' }) }
        @{ Id = 'tool'; Entries = @('tools/Tool.csproj', 'tests/suite-tool.ps1'); Run = @(@{ Ps1 = 'tests\suite-tool.ps1' }) }
        @{ Id = 'data'; Entries = @('tests/suite-data.ps1'); Run = @(@{ Ps1 = 'tests\suite-data.ps1' }) }
        @{ Id = 'py'; Entries = @('tests/check_paths.py'); Run = @(@{ Native = 'python'; Args = @('{RepoRoot}\tests\check_paths.py') }) }
        @{ Id = 'content'; Entries = @('tests/suite-content.ps1'); Run = @(@{ Ps1 = 'tests\suite-content.ps1' }) }
        @{ Id = 'needer'; Needs = @('app'); Entries = @('tests/suite-needer.ps1'); Run = @(@{ Ps1 = 'tests\suite-needer.ps1' }) }
        @{ Id = 'always'; Always = $true; Reason = 'the fixture suite every range runs'; Entries = @('tests/suite-always.ps1'); Run = @(@{ Ps1 = 'tests\suite-always.ps1' }) }
        @{ Id = 'offgate'; InGate = $false; FollowEntries = $false; Reason = 'fixture: its entry is not read for names'; Entries = @('tests/suite-offgate.ps1'); Run = @(@{ Ps1 = 'tests\suite-offgate.ps1' }) }
    )
    HandRules = @(
        @{ Name = 'selection'; Paths = @('tests/run-gate.ps1', 'tests/ChangedPathMap.ps1', 'tests/Invoke-ChangedPathSuites.ps1', 'tests/changed-path-suites.psd1'); Select = @('FULL'); Reason = 'fixture: the gate and the selection' }
        @{ Name = 'sdk-pin'; Paths = @('global.json'); Select = @('FULL'); Reason = 'fixture: the SDK pin' }
        @{ Name = 'assets'; Paths = @('assets/**'); Select = @('app'); Reason = 'fixture: read by the app at run time' }
        @{ Name = 'py-package'; Paths = @('pyfiles/__init__.py'); Select = @('py'); Reason = 'fixture: the package marker' }
        @{ Name = 'prose'; Paths = @('docs/**'); Select = @('ALWAYS-ONLY'); Reason = 'fixture: prose, not Blanket, as in the real table' }
        @{ Name = 'every-script'; Paths = @('**/*.ps1'); Select = @('ALWAYS-ONLY'); Blanket = $true; Reason = 'fixture: every script, as the real every-powershell-script' }
        @{ Name = 'probes'; Paths = @('probe/**'); Select = @('ALWAYS-ONLY'); Reason = 'fixture: a probe no suite builds' }
        @{ Name = 'logs'; Paths = @('reports/*.log'); ReadBy = @('tests/suite-data.ps1'); Reason = 'fixture: read by a glob' }
        @{ Name = 'workflow'; Paths = @('.github/workflows/*.yml'); Select = @('app'); Reason = 'fixture: a CI workflow, in a folder whose name starts with a dot' }
    )
    BlanketOnly = @('scripts/listed-probe.ps1')
    Expect = @(
        @{ Path = 'pyfiles/nested.cfg'; Suites = @('tool'); Reason = 'fixture: a nested Join-Path' }
        @{ Path = 'tests/run-gate.ps1'; Select = 'FULL'; Reason = 'fixture: the gate' }
    )
    MSBuildProperties = @{
        FixtureRoot = @{ Value = '{RepoRoot}'; Reason = 'fixture: the repository root' }
        Pkg         = @{ Skip = $true; Prefix = $true; Reason = 'fixture: package folders' }
    }
}
'@
# LF throughout, whatever this file's own line endings are, so the Replace calls below match.
$fixtureTable = $fixtureTable.Replace("`r`n", "`n")
foreach ($key in @($fixtureFiles.Keys)) { $fixtureFiles[$key] = $fixtureFiles[$key].Replace("`r`n", "`n") }

try {
    [void][IO.Directory]::CreateDirectory($repo)
    $null = Invoke-FixtureGit $repo @('init', '-q')
    # Repository-local too, so the library's own git calls see them: LF bytes as written, no hooks, and no global
    # excludes deciding what counts as untracked.
    foreach ($setting in @(@('core.autocrlf', 'false'), @('core.hooksPath', $hooks), @('core.excludesFile', $noExcludes))) {
        $null = Invoke-FixtureGit $repo @('config', $setting[0], $setting[1])
    }
    Set-FixtureFile 'docs/guide.md' $fixtureFiles['docs/guide.md']
    $baseInit = Save-FixtureCommit 'init'
    foreach ($key in $fixtureFiles.Keys) { Set-FixtureFile $key $fixtureFiles[$key] }
    Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable
    [IO.File]::Copy($Library, $fixtureLibrary, $true)
    [IO.File]::Copy($Runner, $fixtureRunner, $true)
    $base = Save-FixtureCommit 'the fixture'

    # ---- placement: one rule each ----
    Test-DecisionCase 'project-owns-its-folder' $base $base { Set-FixtureFile 'app/Program.cs' "class Program { int x; }`n" } 'partial' @('app')
    Test-DecisionCase 'project-reference-closure' $base $base { Set-FixtureFile 'lib/Lib.cs' "class Lib { int x; }`n" } 'partial' @('app')
    Test-DecisionCase 'payload-project-reference' $base $base { Set-FixtureFile 'payload/Payload.cs' "class Payload { int x; }`n" } 'partial' @('app')
    Test-DecisionCase 'explicit-include' $base $base { Set-FixtureFile 'linked/Linked.cs' "class Linked { int x; }`n" } 'partial' @('app')
    Test-DecisionCase 'msbuild-import' $base $base { Set-FixtureFile 'build/Common.targets' "<Project />`n" } 'partial' @('app')
    Test-DecisionCase 'implicit-directory-build-props' $base $base { Set-FixtureFile 'Directory.Build.props' "<Project />`n" } 'partial' @('app', 'engine', 'tool')
    Test-DecisionCase 'property-value-names-a-file' $base $base { Set-FixtureFile 'icons/app.ico' "changed`n" } 'partial' @('app')
    Test-DecisionCase 'table-property-value' $base $base { Set-FixtureFile 'shared2/Shared2.txt' "changed`n" } 'partial' @('app')
    Test-DecisionCase 'wildcard-include' $base $base { Set-FixtureFile 'media/icons/a.png' "changed`n" } 'partial' @('app')
    Test-DecisionCase 'script-named-file' $base $base { Set-FixtureFile 'data/config.json' "{ `"config`": 2 }`n" } 'partial' @('data')
    Test-DecisionCase 'named-script-is-followed' $base $base { Set-FixtureFile 'data/deep.json' "{ `"deep`": 2 }`n" } 'partial' @('data')
    Test-DecisionCase 'script-folder-relative-name' $base $base { Set-FixtureFile 'tests/fixtures/engine-input.txt' "changed`n" } 'partial' @('engine')
    Test-DecisionCase 'parent-relative-name' $base $base { Set-FixtureFile 'engine-data/table.csv' "c,d`n" } 'partial' @('engine')
    # Stage the optional settings file only for this case. The script resolves its prefix at runtime.
    Test-DecisionCase 'variable-prefixed-path' $base $base {
        Set-FixtureFile 'cfg/settings.local.ini' "[changed]`n"
        Add-FixturePath 'cfg/settings.local.ini'
    } 'partial' @('content')
    Test-DecisionCase 'named-folder' $base $base { Set-FixtureFile 'cfg/profiles/p1.ini' "[changed]`n" } 'partial' @('content')
    Test-DecisionCase 'content-folder' $base $base { Set-FixtureFile 'content/a/item.xml' "<item changed='1' />`n" } 'partial' @('content')
    Test-DecisionCase 'bare-source-folder-ignored' $base $base { Set-FixtureFile 'engine/Engine.cs' "class Engine { int x; }`n" } 'partial' @('engine')
    Test-DecisionCase 'python-segment-chain' $base $base { Set-FixtureFile 'pyfiles/inputs/input.txt' "changed`n" } 'partial' @('py')
    Test-DecisionCase 'python-import' $base $base { Set-FixtureFile 'pyfiles/loader.py' "VALUE = 2`n" } 'partial' @('py')
    Test-DecisionCase 'prose-mention-not-followed' $base $base { Set-FixtureFile 'tools/tooldata.txt' "changed`n" } 'partial' @('tool')
    Test-DecisionCase 'python-bare-module-name' $base $base { Set-FixtureFile 'tests/test_alpha.py' "VALUE = 2`n" } 'partial' @('py')
    Test-DecisionCase 'python-from-submodule' $base $base { Set-FixtureFile 'pyfiles/sub.py' "SUB = 2`n" } 'partial' @('py')
    Test-DecisionCase 'nested-join-path' $base $base { Set-FixtureFile 'pyfiles/nested.cfg' "[changed]`n" } 'partial' @('tool')
    Test-DecisionCase 'variable-plus-leaf' $base $base { Set-FixtureFile 'pyfiles/varleaf.cfg' "[changed]`n" } 'partial' @('tool')
    Test-DecisionCase 'expandable-string-variable' $base $base { Set-FixtureFile 'pyfiles/expanded.cfg' "[changed]`n" } 'partial' @('tool')
    Test-DecisionCase 'path-combine' $base $base { Set-FixtureFile 'pyfiles/combined.cfg' "[changed]`n" } 'partial' @('tool')
    Test-DecisionCase 'split-path-parent' $base $base { Set-FixtureFile 'tests/helperdata.txt' "changed`n" } 'partial' @('data')
    Test-DecisionCase 'entries-only-not-followed' $base $base { Set-FixtureFile 'docs/offgate.md' "# Changed`n" } 'partial' @()
    Test-DecisionCase 'hand-rule-suites' $base $base { Set-FixtureFile 'assets/logo.png' "changed`n" } 'partial' @('app')
    Test-DecisionCase 'hand-rule-always-only' $base $base { Set-FixtureFile 'docs/guide.md' "# Changed`n" } 'partial' @()
    Test-DecisionCase 'hand-rule-read-by' $base $base { Set-FixtureFile 'reports/r1.log' "changed`n" } 'partial' @('data')
    Test-DecisionCase 'always-suites' $base $base { Set-FixtureFile 'tests/suite-offgate.ps1' "Write-Output 'SUITE-RAN offgate'`n`$x = 1`n" } 'partial' @('offgate') -Always
    Test-DecisionCase 'needs-closure' $base $base { Set-FixtureFile 'tests/suite-needer.ps1' "Write-Output 'SUITE-RAN needer'`n`$x = 1`n" } 'partial' @('app', 'needer')
    Test-DecisionCase 'deleted-file-in-a-project' $base $base { Remove-FixtureFile 'app/Old.cs' } 'partial' @('app')
    Test-DecisionCase 'deleted-file-a-script-names' $base $base { Remove-FixtureFile 'data/config.json' } 'partial' @('data')
    Test-DecisionCase 'deleted-content-file' $base $base { Remove-FixtureFile 'content/a/item.xml' } 'partial' @('content')

    # ---- the full set: one reason each ----
    Test-DecisionCase 'hand-rule-full' $base $base { Set-FixtureFile 'global.json' "{ }`n" } 'full' -Reason 'global\.json selects the full set \(.*hand:sdk-pin'
    Test-DecisionCase 'untracked-file' $base $base { Set-FixtureFile 'lib/New.cs' "class New { }`n" } 'full' -Reason 'git does not track yet.*lib/New\.cs'
    Test-DecisionCase 'unmapped-file' $base $base {
        Set-FixtureFile 'misc/orphan.txt' "nobody reads this`n"; Add-FixturePath 'misc/orphan.txt'
    } 'full' -Reason 'does not place: misc/orphan\.txt'
    Test-DecisionCase 'deleted-file-nothing-places' $base $base {
        Remove-FixtureFile 'data/stray.json'
        Set-FixtureFile 'tests/suite-data.ps1' $fixtureFiles['tests/suite-data.ps1'].Replace("`$stray = Join-Path `$root 'data\stray.json'`n", '')
    } 'full' -Reason 'deleted path no project, script or hand rule places: data/stray\.json'
    Test-DecisionCase 'deleted-project-file' $base $base { Remove-FixtureFile 'probe/Probe.csproj' } 'full' -Reason 'project file was deleted or renamed: probe/Probe\.csproj'
    Test-DecisionCase 'degraded-selects-full' $base $base {
        Set-FixtureFile 'app/App.csproj' $fixtureFiles['app/App.csproj'].Replace('<Compile Include="..\linked\Linked.cs" />', '<Compile Include="..\linked\Linked.cs" /><None Include="$(Mystery)\m.cs" />')
    } 'full' -Reason 'degraded.*unresolved MSBuild property \$\(Mystery\)'
    Test-DecisionCase 'empty-range' $base $base { } 'full' -Reason 'changes no path'

    # ---- degraded derivations ----
    Test-DegradedCase 'degraded-project-parse-error' $base { Set-FixtureFile 'engine/Engine.csproj' "<Project><broken`n" } 'could not parse engine/Engine\.csproj'
    Test-DegradedCase 'degraded-untracked-project-reference' $base {
        # One untracked reference per reference kind, so the case still sees one when either kind is not followed.
        Set-FixtureFile 'app/App.csproj' $fixtureFiles['app/App.csproj'].Replace('<ProjectReference Include="..\lib\Lib.csproj" />', '<ProjectReference Include="..\lib\Lib.csproj" /><ProjectReference Include="..\ghost\Ghost.csproj" /><ModulePayloadProject Include="..\ghost\Payload.csproj" />')
    } 'names a project git does not track: ghost/'
    Test-DegradedCase 'degraded-project-reference-cycle' $base {
        # Two cycles, one per reference kind, so the case still sees a cycle when either kind is not followed.
        Set-FixtureFile 'lib/Lib.csproj' (New-FixtureProject @('<Compile Include="Lib.cs" />', '<ProjectReference Include="..\app\App.csproj" />'))
        Set-FixtureFile 'payload/Payload.csproj' (New-FixtureProject @('<Compile Include="Payload.cs" />', '<ModulePayloadProject Include="..\app\App.csproj" />'))
    } 'project reference cycle through'
    Test-DegradedCase 'degraded-untracked-run-step' $base {
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("Run = @(@{ Ps1 = 'tests\suite-engine.ps1' })", "Run = @(@{ Ps1 = 'tests\suite-engine.ps1' }, @{ Ps1 = 'tests\nowhere.ps1' })")
    } 'suite engine runs tests/nowhere\.ps1, which is not tracked'
    Test-DegradedCase 'degraded-untracked-reader' $base {
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("ReadBy = @('tests/suite-data.ps1')", "ReadBy = @('tests/suite-data.ps1', 'tests/ghost-reader.ps1')")
    } 'hand rule logs names the reader tests/ghost-reader\.ps1, which is not tracked'
    Test-DegradedCase 'package-property-skipped' $base {
        Set-FixtureFile 'app/App.csproj' $fixtureFiles['app/App.csproj'].Replace('<Compile Include="..\linked\Linked.cs" />', '<Compile Include="..\linked\Linked.cs" /><None Include="$(PkgFixture_Package)\tools\fixture.dll" />')
    } ''
    Test-DegradedCase 'degraded-untracked-entry' $base {
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1')", "Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1', 'tests/missing.ps1')")
    } 'suite engine entry tests/missing\.ps1 matches no tracked file'
    if (Test-Wanted 'table-refuses-bad-prerequisites') {
        # The runner runs suites in table order and holds one back only when a prerequisite has already failed, so the
        # table is refused, naming the suite, when a prerequisite is listed after the suite that needs it, is the suite
        # itself, or is in a cycle (review D3). The fixture's own order, needer after the app it needs, is accepted.
        $problems = @()
        $outcomes = @()
        $neederLine = "        @{ Id = 'needer'; Needs = @('app'); Entries = @('tests/suite-needer.ps1'); Run = @(@{ Ps1 = 'tests\suite-needer.ps1' }) }`n"
        $variants = @(
            @{ Name = 'reordered'; Pattern = '\Asuite needer needs app, which comes after it in the table; '
               Table = $fixtureTable.Replace($neederLine, '').Replace("    Suites = @(`n", "    Suites = @(`n" + $neederLine) }
            @{ Name = 'self'; Pattern = '\Asuite needer needs itself\z'
               Table = $fixtureTable.Replace("Id = 'needer'; Needs = @('app')", "Id = 'needer'; Needs = @('needer')") }
            @{ Name = 'cycle'; Pattern = '\Asuite app is in a prerequisite cycle: app needs needer needs app\z'
               Table = $fixtureTable.Replace("@{ Id = 'app'; Entries", "@{ Id = 'app'; Needs = @('needer'); Entries") }
        )
        try {
            Reset-Fixture $base
            $null = Get-ChangedPathMap $repo
            $outcomes += 'fixture accepted'
        }
        catch { $problems += ('the fixture''s own table was refused: ' + $_.Exception.Message) }
        foreach ($variant in $variants) {
            if ($variant.Table -ceq $fixtureTable) { $problems += ($variant.Name + ': the edit matched nothing in the fixture table'); continue }
            try {
                Reset-Fixture $base
                Set-FixtureFile 'tests/changed-path-suites.psd1' $variant.Table
                $null = Get-ChangedPathMap $repo
                $outcomes += ($variant.Name + ' accepted')
                $problems += ($variant.Name + ': the table was accepted')
            }
            catch {
                $message = [string]$_.Exception.Message
                $outcomes += ($variant.Name + ' refused: ' + $message)
                if ($message -cnotmatch $variant.Pattern) { $problems += ($variant.Name + ': refused, but not with ' + $variant.Pattern) }
            }
        }
        Write-CaseResult 'table-refuses-bad-prerequisites' $problems ($outcomes -join '; ')
    }
    if (Test-Wanted 'degraded-still-shows-range') {
        # A full answer for a map reason still carries the range and where each changed path goes (review N1).
        $problems = @()
        $observed = '(not run)'
        try {
            Reset-Fixture $base
            Set-FixtureFile 'app/App.csproj' $fixtureFiles['app/App.csproj'].Replace('<Compile Include="..\linked\Linked.cs" />', '<Compile Include="..\linked\Linked.cs" /><None Include="$(Mystery)\m.cs" />')
            Set-FixtureFile 'linked/Linked.cs' "class Linked { int y; }`n"
            $decision = Get-PathMapDecision $repo $base
            $observed = $decision.Scope + ' base=' + $decision.Base + ' paths=' + (@($decision.Paths) -join ';')
            if ($decision.Scope -cne 'full' -or $decision.Reason -cnotmatch 'degraded') { $problems += 'expected the full set for a degraded map' }
            if ($null -eq $decision.Range -or $decision.Range.Base -cne $base) { $problems += 'the decision does not carry the range' }
            if ($decision.Base -cne $base) { $problems += 'the decision''s base is empty although -Base was read' }
            if (@($decision.Paths | Where-Object { $_ -ceq 'linked/Linked.cs -> app' }).Count -ne 1) { $problems += 'the changed path is not placed' }
        }
        catch { $problems += ('threw: ' + $_.Exception.Message) }
        Write-CaseResult 'degraded-still-shows-range' $problems $observed
    }
    if (Test-Wanted 'range-and-ancestor-warning') {
        # Two lane commits on origin/master: a base one commit back leaves out a lane commit and warns; the merge-base
        # does not (review L2); a base off the lane gets its own warning (review R4).
        $problems = @()
        $observed = '(not run)'
        try {
            Reset-Fixture $base
            $null = Invoke-FixtureGit $repo @('update-ref', 'refs/remotes/origin/master', $base)
            Set-FixtureFile 'docs/guide.md' "# Lane one`n"
            $null = Save-FixtureCommit 'lane one'
            Set-FixtureFile 'docs/guide.md' "# Lane two`n"
            $laneHead = Save-FixtureCommit 'lane two'
            # A commit off the lane: the base's tree on top of the base, on no branch (review R4).
            $side = [string](@(Invoke-FixtureGit $repo @('commit-tree', ($base + '^{tree}'), '-p', $base, '-m', 'off the lane'))[0]).Trim()
            $recent = (Get-PathMapDecision $repo 'HEAD~1').Range
            $whole = (Get-PathMapDecision $repo $base).Range
            $other = (Get-PathMapDecision $repo $side).Range
            if ($null -eq $recent -or $null -eq $whole -or $null -eq $other) { $problems += 'a decision carries no range' }
            else {
                $observed = 'recent commits=' + $recent.Commits + ' warning=' + $recent.Warning + '; whole commits=' + $whole.Commits + ' warning=' + $whole.Warning + '; other warning=' + $other.Warning
                if ($recent.Commits -ne 1) { $problems += 'expected 1 commit from HEAD~1' }
                if ($recent.Warning -cnotmatch 'is not an ancestor of [0-9a-f]+, the merge-base of HEAD and origin/master, so the range leaves out lane commits') { $problems += 'no warning for a base inside the lane' }
                if ($whole.Commits -ne 2 -or $whole.Head -cne $laneHead -or $whole.Base -cne $base) { $problems += 'expected 2 commits from the merge-base to the lane head' }
                if ($whole.Warning) { $problems += 'the merge-base itself warned' }
                if ($other.Warning -cnotmatch ('is not on this lane''s history \(not an ancestor of HEAD\).*pass ' + $base + ', the merge-base of HEAD and origin/master')) { $problems += 'no off-lane warning for a base on another line of commits' }
            }
        }
        catch { $problems += ('threw: ' + $_.Exception.Message) }
        finally { $null = Invoke-FixtureGit $repo @('update-ref', '-d', 'refs/remotes/origin/master') -AllowFailure }
        Write-CaseResult 'range-and-ancestor-warning' $problems $observed
    }

    # ---- the check ----
    Test-ProblemCase 'check-names-unplain-path' $base { Set-FixtureFile 'docs/c d.md' "spaced`n"; Add-FixturePath 'docs/c d.md' } 'DEGRADED .*docs/c d\.md'
    Test-ProblemCase 'check-names-unused-hand-rule' $base {
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("    HandRules = @(`n", "    HandRules = @(`n        @{ Name = 'ghost'; Paths = @('nothing/**'); Select = @('ALWAYS-ONLY'); Reason = 'fixture: matches nothing' }`n")
    } 'UNUSED-HAND-RULE ghost'
    Test-ProblemCase 'check-names-blanket-only-unlisted' $base { Set-FixtureFile 'scripts/new.ps1' "Write-Output 'new'`n"; Add-FixturePath 'scripts/new.ps1' } 'BLANKET-ONLY-UNLISTED scripts/new\.ps1 \(placed only by hand:every-script;'
    Test-ProblemCase 'check-names-lost-placement' $base {
        Set-FixtureFile 'tests/suite-tool.ps1' $fixtureFiles['tests/suite-tool.ps1'].Replace("`$nested = Join-Path (Join-Path `$root 'pyfiles') 'nested.cfg'`n", '')
    } 'EXPECTED-PLACEMENT-LOST pyfiles/nested\.cfg no longer selects tool'
    Test-ProblemCase 'check-names-lost-full' $base {
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("Paths = @('tests/run-gate.ps1', 'tests/ChangedPathMap.ps1'", "Paths = @('tests/ChangedPathMap.ps1'")
    } 'EXPECTED-PLACEMENT-LOST tests/run-gate\.ps1 no longer selects the full set'
    if (Test-Wanted 'check-names-unmapped-file') {
        # This file's own live mode, run against the fixture, must fail and name the file.
        Reset-Fixture $base
        Set-FixtureFile 'misc/orphan.txt' "nobody reads this`n"
        Add-FixturePath 'misc/orphan.txt'
        $run = Invoke-FixtureChild $PSCommandPath @('-LiveOnly', '-RepoRoot', $repo, '-Library', $fixtureLibrary, '-Runner', $fixtureRunner)
        $problems = @()
        if ($run.Exit -eq 0) { $problems += 'exit 0' }
        if ((Test-Lines $run 'LIVE-PROBLEM UNMAPPED misc/orphan\.txt ') -ne 1) { $problems += 'no LIVE-PROBLEM line names misc/orphan.txt' }
        if ((Test-Lines $run '\ACASE live-map-has-no-problems FAIL ') -ne 1) { $problems += 'no failing live CASE line' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'check-names-unmapped-file' $problems ('exit ' + $run.Exit)
    }

    # ---- the runner ----
    $appEdit = $fixtureFiles['tests/suite-app.ps1'] + "`$x = 1`n"
    if (Test-Wanted 'runner-list-only') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/suite-app.ps1' $appEdit
        $run = Invoke-FixtureChild $fixtureRunner @('-Base', $base, '-ListOnly')
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
        if ((Test-Lines $run ('\APATHMAP-RANGE base=' + $base + ' head=' + $base + ' commits=0 plus=working-tree\z')) -ne 1) { $problems += 'no PATHMAP-RANGE line with the base, the head and the commit count' }
        if ((Test-Lines $run '\APATHMAP-NOTE the CI-only steps of \.github/workflows/build\.yml are not in the suite table') -ne 1) { $problems += 'no note that the CI-only steps are not in the table' }
        if ((Test-Lines $run '\APATHMAP-SCOPE=partial ') -ne 1) { $problems += 'no PATHMAP-SCOPE=partial line' }
        if ((Test-Lines $run '\APATHMAP-CHANGED tests/suite-app\.ps1 -> app\z') -ne 1) { $problems += 'no PATHMAP-CHANGED line for tests/suite-app.ps1' }
        if ((Test-Lines $run '\APATHMAP-SUITE app selected=yes why=changed tests/suite-app\.ps1') -ne 1) { $problems += 'app is not listed as selected with its reason' }
        if ((Test-Lines $run '\APATHMAP-SUITE tool selected=no ') -ne 1) { $problems += 'tool is not listed as not selected' }
        $markers = @(Get-Markers $run)
        if ($markers.Count -gt 0) { $problems += ('list-only ran suites: ' + ($markers -join ',')) }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-list-only' $problems ('exit ' + $run.Exit + ' ran [' + ($markers -join ',') + ']')
    }
    if (Test-Wanted 'runner-runs-only-the-selection') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/suite-app.ps1' $appEdit
        $run = Invoke-FixtureChild $fixtureRunner @('-Base', $base)
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
        $markers = @(Get-Markers $run | Where-Object { $_ -cne 'always' })
        if (($markers -join ',') -cne 'app') { $problems += 'expected exactly the app suite to run' }
        if ((Test-Lines $run '\ACHANGED-PATH SUITES PASSED \(partial: ') -ne 1) { $problems += 'no passing summary' }
        # The suite ran from the repository root, as run-gate.ps1 runs its sections (review L3); this file's own
        # working folder is elsewhere.
        if ((Test-Lines $run ('\ASUITE-CWD ' + [regex]::Escape($repo) + '\z')) -ne 1) { $problems += 'the suite did not run from the repository root' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-runs-only-the-selection' $problems ('exit ' + $run.Exit + ' ran [' + ($markers -join ',') + ']')
    }
    if (Test-Wanted 'runner-failure-and-prerequisite') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/suite-app.ps1' "throw 'the app suite broke'`n"
        Set-FixtureFile 'tests/suite-needer.ps1' "Write-Output 'SUITE-RAN needer'`n`$x = 1`n"
        # A here-string has no final newline, so the added line starts with one.
        Set-FixtureFile 'tests/suite-engine.ps1' ($fixtureFiles['tests/suite-engine.ps1'] + "`n`$x = 1`n")
        $run = Invoke-FixtureChild $fixtureRunner @('-Base', $base)
        $problems = @()
        if ($run.Exit -ne 1) { $problems += ('exit ' + $run.Exit + ', expected 1') }
        if ((Test-Lines $run '\APATHMAP-FAILURE app: .*the app suite broke') -ne 1) { $problems += 'the app failure is not reported' }
        if ((Test-Lines $run '\APATHMAP-FAILURE needer: not run, it needs app, which failed\z') -ne 1) { $problems += 'needer is not reported as not run' }
        $markers = @(Get-Markers $run)
        if ($markers -contains 'needer') { $problems += 'needer ran although its prerequisite failed' }
        if ($markers -notcontains 'engine') { $problems += 'engine, which does not need app, did not run after app failed' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-failure-and-prerequisite' $problems ('exit ' + $run.Exit + ' ran [' + ($markers -join ',') + ']')
    }
    if (Test-Wanted 'runner-full-runs-the-gate') {
        # No -Base: the full set, which is the gate, then the suite the gate does not run.
        Reset-Fixture $base
        $run = Invoke-FixtureChild $fixtureRunner @()
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
        if ((Test-Lines $run '\APATHMAP-SCOPE=full reason=no -Base was given') -ne 1) { $problems += 'no full scope for a missing -Base' }
        if ((Test-Lines $run '\APATHMAP-RANGE base=\(none\) plus=nothing ') -ne 1) { $problems += 'no PATHMAP-RANGE line saying nothing was read (review F4)' }
        if ((Test-Lines $run '\AFAKE-GATE-RAN\z') -ne 1) { $problems += 'the gate did not run' }
        $markers = @(Get-Markers $run)
        if (($markers -join ',') -cne 'offgate') { $problems += 'expected the gate, then exactly the suite the gate does not run' }
        if ((Test-Lines $run '\APATHMAP-RAN=run-gate,offgate\z') -ne 1) { $problems += 'no PATHMAP-RAN=run-gate,offgate line' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-full-runs-the-gate' $problems ('exit ' + $run.Exit + ' ran [' + ($markers -join ',') + ']')
    }
    if (Test-Wanted 'runner-print-map') {
        # -PrintMap prints the derived map; two lines are pinned by hand, so a rendering that drifts fails here. On a
        # degraded map it names what degraded it and exits 1.
        Reset-Fixture $base
        $run = Invoke-FixtureChild $fixtureRunner @('-PrintMap')
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1')", "Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1', 'tests/missing.ps1')")
        $degraded = Invoke-FixtureChild $fixtureRunner @('-PrintMap')
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
        if ((Test-Lines $run '\Atools/Tool\.cs\ttool\tproject\z') -ne 1) { $problems += 'no line for tools/Tool.cs on the tool suite by its project' }
        if ((Test-Lines $run '\Adocs/guide\.md\tALWAYS-ONLY\thand:prose\z') -ne 1) { $problems += 'no line for docs/guide.md as ALWAYS-ONLY by the prose rule' }
        if ($degraded.Exit -ne 1) { $problems += ('a degraded map: exit ' + $degraded.Exit + ', expected 1') }
        if ((Test-Lines $degraded '\APATHMAP-DEGRADED suite engine entry tests/missing\.ps1 matches no tracked file') -ne 1) { $problems += 'a degraded map: no PATHMAP-DEGRADED line names tests/missing.ps1' }
        if ($problems.Count -gt 0) { foreach ($line in ($run.Lines + $degraded.Lines)) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-print-map' $problems ('exit ' + $run.Exit + ' lines ' + $run.Lines.Count + '; degraded exit ' + $degraded.Exit)
    }
    if (Test-Wanted 'runner-explain') {
        # -Explain places a tracked path, and a deleted one by the rules the selection uses for it. Both paths are
        # placed two ways (a project's folder and an explicit include; a project's folder and a script's name), so
        # a mutation of any one placement rule leaves this case to the case that guards that rule.
        Reset-Fixture $base
        Remove-FixtureFile 'engine/engine.cfg'
        $run = Invoke-FixtureChild $fixtureRunner @('-Explain', 'tools/Tool.cs,engine/engine.cfg')
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
        if ((Test-Lines $run '\APATHMAP-EXPLAIN tools/Tool\.cs tracked=yes status=SUITES suites=tool basis=project\z') -ne 1) { $problems += 'tools/Tool.cs is not explained as the tool suite' }
        if ((Test-Lines $run '\APATHMAP-EXPLAIN engine/engine\.cfg tracked=no status=SUITES suites=engine basis=derived\z') -ne 1) { $problems += 'the deleted engine/engine.cfg is not explained as the engine suite' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-explain' $problems ('exit ' + $run.Exit)
    }
    if (Test-Wanted 'runner-explain-leading-dot') {
        # A tracked path whose first name starts with a dot is explained as that path: as written, behind a ./ prefix,
        # and behind two .\ prefixes. Trimming every leading dot read .github as github and called a tracked workflow
        # absent (review D1).
        Reset-Fixture $base
        $run = Invoke-FixtureChild $fixtureRunner @('-Explain', '.github/workflows/ci.yml,./.github/workflows/ci.yml,.\.\.github\workflows\ci.yml')
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
        $explained = Test-Lines $run '\APATHMAP-EXPLAIN \.github/workflows/ci\.yml tracked=yes status=SUITES suites=app basis=hand:workflow\z'
        if ($explained -ne 3) { $problems += ('' + $explained + ' of 3 forms explained as the tracked .github/workflows/ci.yml on the app suite') }
        if ((Test-Lines $run '\APATHMAP-EXPLAIN ') -ne 3) { $problems += 'expected exactly three PATHMAP-EXPLAIN lines' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-explain-leading-dot' $problems ('exit ' + $run.Exit + ', ' + $explained + ' of 3 forms explained')
    }
    if (Test-Wanted 'runner-red-on-map-problem') {
        # A range that adds a script nothing derives, placed by the blanket rule alone and not listed: the selection is
        # unchanged and still runs, a PATHMAP-PROBLEM line names the path, and the run fails; -ListOnly fails too. The
        # lane that added it is the one told (review R1).
        Reset-Fixture $base
        Set-FixtureFile 'scripts/new-probe.ps1' "Write-Output 'a new probe'`n"
        Add-FixturePath 'scripts/new-probe.ps1'
        $problemLine = '\APATHMAP-PROBLEM BLANKET-ONLY-UNLISTED scripts/new-probe\.ps1 \(placed only by hand:every-script;'
        $run = Invoke-FixtureChild $fixtureRunner @('-Base', $base)
        $listed = Invoke-FixtureChild $fixtureRunner @('-Base', $base, '-ListOnly')
        $problems = @()
        if ($run.Exit -ne 1) { $problems += ('exit ' + $run.Exit + ', expected 1') }
        if ((Test-Lines $run '\APATHMAP-SCOPE=partial ') -ne 1) { $problems += 'the problem changed the selection' }
        if ((Test-Lines $run $problemLine) -ne 1) { $problems += 'no PATHMAP-PROBLEM line names scripts/new-probe.ps1' }
        $markers = @(Get-Markers $run)
        if (($markers -join ',') -cne 'always') { $problems += 'the selected suite did not run before the run failed' }
        if ((Test-Lines $run '\APATHMAP-FAILURE the map: BLANKET-ONLY-UNLISTED scripts/new-probe\.ps1 ') -ne 1) { $problems += 'no PATHMAP-FAILURE line names scripts/new-probe.ps1' }
        if ($listed.Exit -ne 1) { $problems += ('-ListOnly exit ' + $listed.Exit + ', expected 1') }
        if ((Test-Lines $listed $problemLine) -ne 1) { $problems += '-ListOnly names no problem' }
        if (@(Get-Markers $listed).Count -gt 0) { $problems += '-ListOnly ran suites' }
        if ($problems.Count -gt 0) { foreach ($line in ($run.Lines + $listed.Lines)) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-red-on-map-problem' $problems ('exit ' + $run.Exit + ', list-only exit ' + $listed.Exit + ', ran [' + ($markers -join ',') + ']')
    }
    if (Test-Wanted 'runner-docs-only-stays-green') {
        # A new document is placed by the prose rule alone, which is not Blanket: no problem, a partial selection of the
        # suite every range runs, and a pass (review R2).
        Reset-Fixture $base
        Set-FixtureFile 'docs/added.md' "# Added`n"
        Add-FixturePath 'docs/added.md'
        $run = Invoke-FixtureChild $fixtureRunner @('-Base', $base)
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
        if ((Test-Lines $run '\APATHMAP-SCOPE=partial ') -ne 1) { $problems += 'no partial selection' }
        if ((Test-Lines $run '\APATHMAP-PROBLEM') -ne 0) { $problems += 'a problem for a healthy documents-only range' }
        $markers = @(Get-Markers $run)
        if (($markers -join ',') -cne 'always') { $problems += 'expected only the suite every range runs' }
        if ((Test-Lines $run '\ACHANGED-PATH SUITES PASSED \(partial: ') -ne 1) { $problems += 'no passing summary' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-docs-only-stays-green' $problems ('exit ' + $run.Exit + ' ran [' + ($markers -join ',') + ']')
    }
    if (Test-Wanted 'runner-red-when-map-not-derived') {
        # A table the library refuses (two suites share an id) leaves no map: the answer is the full set, and since
        # nothing was checked the run fails, -ListOnly included, naming the reason instead of passing (lead, after R1).
        Reset-Fixture $base
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("@{ Id = 'data'; Entries", "@{ Id = 'tool'; Entries")
        $problemLine = '\APATHMAP-PROBLEM MAP-NOT-DERIVED the map could not be derived, so it was not checked: the suite id tool appears twice\z'
        $listed = Invoke-FixtureChild $fixtureRunner @('-Base', $base, '-ListOnly')
        $run = Invoke-FixtureChild $fixtureRunner @('-Base', $base)
        $problems = @()
        if ($listed.Exit -ne 1) { $problems += ('-ListOnly exit ' + $listed.Exit + ', expected 1') }
        if ((Test-Lines $listed '\APATHMAP-SCOPE=full reason=the map could not be derived: the suite id tool appears twice\z') -ne 1) { $problems += 'no full scope naming the reason' }
        if ((Test-Lines $listed $problemLine) -ne 1) { $problems += '-ListOnly: no PATHMAP-PROBLEM line names the reason' }
        if ((Test-Lines $listed '\APATHMAP-SELECTED=FULL \(') -ne 1) { $problems += '-ListOnly: PATHMAP-SELECTED does not say FULL (review T4)' }
        if (@(Get-Markers $listed).Count -gt 0) { $problems += '-ListOnly ran suites' }
        if ($run.Exit -ne 1) { $problems += ('full run exit ' + $run.Exit + ', expected 1') }
        if ((Test-Lines $run $problemLine) -ne 1) { $problems += 'full run: no PATHMAP-PROBLEM line names the reason' }
        if ((Test-Lines $run '\APATHMAP-FAILURE the map: MAP-NOT-DERIVED .*the suite id tool appears twice\z') -ne 1) { $problems += 'full run: no PATHMAP-FAILURE line for the map' }
        if ($problems.Count -gt 0) { foreach ($line in ($listed.Lines + $run.Lines)) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-red-when-map-not-derived' $problems ('list-only exit ' + $listed.Exit + ', full exit ' + $run.Exit)
    }
    if (Test-Wanted 'only-filter-names-no-case') {
        # This file with an -Only that names no case must fail and name the filter, not pass having checked nothing
        # (review R6).
        $run = Invoke-FixtureChild $PSCommandPath @('-FixtureOnly', '-Only', 'no-such-case', '-Library', $fixtureLibrary, '-Runner', $fixtureRunner)
        $problems = @()
        if ($run.Exit -eq 0) { $problems += 'exit 0' }
        if ((Test-Lines $run '\ACASE only-filter FAIL .*-Only names no case: no-such-case') -ne 1) { $problems += 'no failing only-filter line names no-such-case' }
        if ((Test-Lines $run '\AChangedPathMapChecks=1 failed=1\z') -ne 1) { $problems += 'expected exactly one check, failed' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'only-filter-names-no-case' $problems ('exit ' + $run.Exit)
    }

    # ---- states that need their own commit ----
    if (Test-Wanted 'deleted-unplain-path') {
        # git rm takes it out of the index too, so the working tree's map is the base's and fresh; only the range
        # carries the unplain path.
        Reset-Fixture $base
        Set-FixtureFile 'docs/a b.md' "spaced`n"
        $spaced = Save-FixtureCommit 'an unplain path'
        Test-DecisionCase 'deleted-unplain-path' $spaced $spaced { Remove-FixtureTracked 'docs/a b.md' } 'full' -Reason 'not a plain path: docs/a b\.md'
    }
    if (Test-Wanted 'unmerged-path') {
        # Two commits change the same line; merging one into the other leaves the path unmerged in the working tree.
        Reset-Fixture $base
        Set-FixtureFile 'docs/guide.md' "# Ours`n"
        $ours = Save-FixtureCommit 'ours'
        Reset-Fixture $base
        Set-FixtureFile 'docs/guide.md' "# Theirs`n"
        $null = Save-FixtureCommit 'theirs'
        $null = Invoke-FixtureGit $repo @('merge', '-q', '--no-edit', $ours) -AllowFailure
        Test-DecisionCase 'unmerged-path' '' $base { } 'full' -Reason 'an unmerged path: docs/guide\.md'
    }
    if (Test-Wanted 'gate-runs-what-no-suite-runs') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/suite-extra.ps1' "Write-Output 'SUITE-RAN extra'`n"
        Set-FixtureFile 'tests/run-gate.ps1' $fixtureFiles['tests/run-gate.ps1'].Replace("'tests\suite-always.ps1')", "'tests\suite-always.ps1', 'tests\suite-extra.ps1')")
        $gap = Save-FixtureCommit 'the gate runs a script no suite runs'
        Test-DecisionCase 'gate-runs-what-no-suite-runs' $gap $gap { Set-FixtureFile 'docs/guide.md' "# Changed`n" } 'full' -Reason 'gate and the suite table disagree: tests/run-gate\.ps1 runs tests/suite-extra\.ps1'
    }
    if (Test-Wanted 'check-names-suite-the-gate-skips') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/run-gate.ps1' $fixtureFiles['tests/run-gate.ps1'].Replace("'tests\suite-engine.ps1', ", '')
        $skip = Save-FixtureCommit 'the gate stops running a suite'
        Test-ProblemCase 'check-names-suite-the-gate-skips' $skip { } 'GATE-AND-TABLE-DISAGREE suite engine runs tests/suite-engine\.ps1, which tests/run-gate\.ps1 does not name'
    }
    if (Test-Wanted 'check-names-idle-reader') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/helpers/Idle.ps1' "`$idle = 1`n"
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("ReadBy = @('tests/suite-data.ps1')", "ReadBy = @('tests/helpers/Idle.ps1')")
        $idle = Save-FixtureCommit 'a hand rule reader no suite runs'
        Test-ProblemCase 'check-names-idle-reader' $idle { } 'HAND-RULE-READER-IN-NO-SUITE logs tests/helpers/Idle\.ps1'
    }
    if (Test-Wanted 'import-pattern-degrades') {
        # An Import of a wildcard or a folder names files the derivation does not expand (review D2). Committed in the
        # engine project, a wildcard Import of ..\build\*.targets reaches build/Common.targets, which the app project
        # imports by name: a range that changes only that file must take the full set, naming the Import, where it
        # used to select the app suite alone and drop the engine suite in silence. A folder-valued Import, and a
        # wildcard into a folder that holds no tracked file, degrade the map the same way.
        $problems = @()
        $observed = '(not run)'
        try {
            Reset-Fixture $base
            $withImport = { param([string]$Import) $fixtureFiles['engine/Engine.csproj'].Replace('  <ItemGroup>', '  <Import Project="' + $Import + '" />' + "`n" + '  <ItemGroup>') }
            Set-FixtureFile 'engine/Engine.csproj' (& $withImport '..\build\*.targets')
            $wild = Save-FixtureCommit 'the engine imports a wildcard'
            Set-FixtureFile 'build/Common.targets' "<Project />`n"
            $decision = Get-PathMapDecision $repo $wild
            $observed = $decision.Scope + ' [' + (@($decision.Selected | Where-Object { $_ -cne 'always' }) -join ',') + '] reason=' + $decision.Reason
            if ($decision.Scope -cne 'full') { $problems += 'a range through a wildcard Import did not take the full set' }
            if ($decision.Reason -cnotmatch 'the map is degraded .*engine/Engine\.csproj: Import \.\.\\build\\\*\.targets names a wildcard or a folder') { $problems += 'the reason does not name the wildcard Import' }
            foreach ($arm in @(@{ Import = '..\build'; Pattern = 'engine/Engine\.csproj: Import \.\.\\build names a wildcard or a folder' },
                               @{ Import = '..\nowhere\*.props'; Pattern = 'engine/Engine\.csproj: Import \.\.\\nowhere\\\*\.props names a wildcard or a folder' })) {
                Reset-Fixture $base
                Set-FixtureFile 'engine/Engine.csproj' (& $withImport $arm.Import)
                $degraded = @((Get-ChangedPathMap $repo).Degraded)
                $observed += '; ' + $arm.Import + ': ' + $degraded.Count + ' degraded'
                if (@($degraded | Where-Object { $_ -cmatch $arm.Pattern }).Count -ne 1) { $problems += ('Import ' + $arm.Import + ' did not degrade the map') }
            }
        }
        catch { $problems += ('threw: ' + $_.Exception.Message) }
        Write-CaseResult 'import-pattern-degrades' $problems $observed
    }
    # A project two folders down, engine/src/Inner.csproj, imports shared/Common.props one folder down, so the project's
    # folder and the imported file's folder differ in depth; the engine suite names the project as an entry. Each call
    # commits that layout with the given Imports in shared/Common.props and returns the commit (review D2-R2).
    function Save-FixtureNestedImport([string[]]$Imports) {
        Reset-Fixture $script:base
        Set-FixtureFile 'tests/changed-path-suites.psd1' $script:fixtureTable.Replace("Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1')", "Entries = @('engine/Engine.csproj', 'engine/src/Inner.csproj', 'tests/suite-engine.ps1')")
        Set-FixtureFile 'engine/src/Inner.csproj' ("<Project>`n" + '  <Import Project="..\..\shared\Common.props" />' + "`n</Project>`n")
        Set-FixtureFile 'shared/Common.props' ("<Project>`n" + (@($Imports | ForEach-Object { '  <Import Project="' + $_ + '" />' + "`n" }) -join '') + "</Project>`n")
        Set-FixtureFile 'shared/Local.props' "<Project />`n"
        Set-FixtureFile 'shared/ThisFile.props' "<Project />`n"
        return (Save-FixtureCommit ('shared/Common.props imports ' + ($Imports -join ', ')))
    }
    function Get-FixtureDecisionText($Decision) {
        return ($Decision.Scope + ' [' + (@($Decision.Selected | Where-Object { $_ -cne 'always' }) -join ',') + '] reason=' + $Decision.Reason)
    }
    if (Test-Wanted 'nested-import-project-directory') {
        # $(MSBuildProjectDirectory) inside shared/Common.props is engine/src, the folder of the project being built, not
        # shared. Read from shared, ..\..\build climbed out of the repository and the engine suite was dropped with no
        # degraded line. A wildcard through it now degrades the map, naming the Import, and one file through it is
        # placed on the engine suite (review D2-R2).
        $problems = @()
        $observed = @()
        try {
            $wild = Save-FixtureNestedImport @('$(MSBuildProjectDirectory)\..\..\build\*.targets')
            Set-FixtureFile 'build/Common.targets' "<Project />`n"
            $decision = Get-PathMapDecision $repo $wild
            $observed += ('wildcard: ' + (Get-FixtureDecisionText $decision))
            if ($decision.Scope -cne 'full') { $problems += 'wildcard: a range through the project-relative wildcard Import did not take the full set' }
            $named = [regex]::Escape('shared/Common.props: Import $(MSBuildProjectDirectory)\..\..\build\*.targets names a wildcard or a folder')
            if ($decision.Reason -cnotmatch ('the map is degraded .*' + $named)) { $problems += 'wildcard: the reason does not name the Import' }
            $single = Save-FixtureNestedImport @('$(MSBuildProjectDirectory)\..\..\build\Common.targets')
            Set-FixtureFile 'build/Common.targets' "<Project />`n"
            $decision = Get-PathMapDecision $repo $single
            $observed += ('file: ' + (Get-FixtureDecisionText $decision))
            $others = @($decision.Selected | Where-Object { $_ -cne 'always' })
            if ($decision.Scope -cne 'partial' -or ($others -join ',') -cne 'app,engine') { $problems += 'file: expected partial [app,engine], the engine suite through the project-relative Import' }
        }
        catch { $problems += ('threw: ' + $_.Exception.Message) }
        Write-CaseResult 'nested-import-project-directory' $problems ($observed -join '; ')
    }
    if (Test-Wanted 'nested-import-file-relative') {
        # The control for the case above: in the same layout a bare Import and a $(MSBuildThisFileDirectory) Import stay
        # relative to shared/Common.props, the file they are written in, so each file they name is placed on the engine
        # suite, not looked for under engine/src.
        $problems = @()
        $observed = @()
        try {
            $relative = Save-FixtureNestedImport @('Local.props', '$(MSBuildThisFileDirectory)ThisFile.props')
            foreach ($changed in @('shared/Local.props', 'shared/ThisFile.props')) {
                Reset-Fixture $relative
                Set-FixtureFile $changed "<Project><PropertyGroup><Changed>1</Changed></PropertyGroup></Project>`n"
                $decision = Get-PathMapDecision $repo $relative
                $observed += ($changed + ': ' + (Get-FixtureDecisionText $decision))
                $others = @($decision.Selected | Where-Object { $_ -cne 'always' })
                if ($decision.Scope -cne 'partial' -or ($others -join ',') -cne 'engine') { $problems += ($changed + ': expected partial [engine], the Import read from shared/') }
            }
        }
        catch { $problems += ('threw: ' + $_.Exception.Message) }
        Write-CaseResult 'nested-import-file-relative' $problems ($observed -join '; ')
    }
    if (Test-Wanted 'base-missing-from-shallow-clone') {
        # A shallow clone holds the fixture commit but not its parent, so a range from the parent cannot be read.
        Reset-Fixture $base
        $clone = Join-Path $scratch 'shallow'
        $null = Invoke-FixtureGit $scratch @('clone', '-q', '--depth', '1', ('file:///' + $repo.Replace('\', '/')), $clone)
        $problems = @()
        $observed = '(not run)'
        try {
            $decision = Get-PathMapDecision $clone $baseInit
            $observed = $decision.Scope + ' reason=' + $decision.Reason
            if ($decision.Scope -cne 'full') { $problems += 'expected scope full' }
            if ($decision.Reason -cnotmatch 'range could not be read') { $problems += 'expected the range to be unreadable' }
        }
        catch { $problems += ('threw: ' + $_.Exception.Message) }
        Write-CaseResult 'base-missing-from-shallow-clone' $problems $observed
    }
}
catch {
    $hadFailure = $true
    $failedCases.Add('fixture-setup')
    Write-Output ('CASE fixture-setup FAIL problems=' + $_.Exception.Message + ' at ' + $_.InvocationInfo.PositionMessage)
}
finally {
    if ($failedCases.Count -gt 0) { $hadFailure = $true }
    Complete-OwnedTestTree $scratch $parent $hadFailure
}
if (Test-Path -LiteralPath $scratch) {
    $failedCases.Add('scratch-cleanup')
    Write-Output ('CASE scratch-cleanup FAIL problems=the scratch repository was not removed: ' + $scratch)
}
# A filter that names no case would run nothing and pass (review R6). Skipped when the setup failed, which already fails.
if ($Only.Count -gt 0 -and -not $failedCases.Contains('fixture-setup')) {
    $unknown = @($Only | Where-Object { -not $offeredCases.Contains($_) })
    if ($unknown.Count -gt 0) { Write-CaseResult 'only-filter' @('-Only names no case: ' + ($unknown -join ', ')) ('' + $offeredCases.Count + ' case(s) offered') }
}

Write-Output ('ChangedPathMapChecks=' + $caseCount + ' failed=' + $failedCases.Count)
if ($failedCases.Count -gt 0) { throw ('Test-ChangedPathMap.ps1: ' + $failedCases.Count + ' case(s) failed: ' + ($failedCases -join ', ')) }
