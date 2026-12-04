#requires -Version 5.1
<#
.SYNOPSIS
    The changed-path map's checks (N-tests-changed-path-map-01): the live map has no problems, and every selection
    rule holds on a throwaway repository built to exercise it.

.DESCRIPTION
    LIVE. The map of this repository (tests\ChangedPathMap.ps1 over tests\changed-path-suites.psd1) must have no
    problem: no degraded derivation, no tracked path that maps to no suite (each named, 'UNMAPPED <path>'), no
    disagreement between tests\run-gate.ps1 and the suite table, no hand rule that matches nothing or whose reader no
    suite runs, and a committed tests\changed-path-map.tsv equal to the derived one. One CASE line; every problem is
    printed above it.

    FIXTURE. A real git repository under artifacts\ (gitignored), built so that each rule is the only way one file is
    placed: projects with a folder they own, a reference, a payload reference, an explicit include, an Import, an
    implicit Directory.Build.props, a property value, a table property, a wildcard and a package property; suite
    scripts that name files from the root, from their own folder, from the parent folder, behind a variable, as a
    folder, as a content folder, through a followed helper, through a Python segment chain and a Python import, and
    in a sentence; hand rules of every kind; a fake tests\run-gate.ps1; and copies of the library and runner under
    test. Each case changes the working tree from a known commit and asserts one thing: a selection (scope, the
    non-always suites, and for a full set the reason), a degraded derivation, a problem the check lists, or what the
    runner prints, runs and exits with. Breaking one rule fails the case that guards it and, where the fixture can
    keep them apart, no other.

    The runner and this file's live mode run as children of the PowerShell edition running this file, so
    'powershell.exe -File' checks Windows PowerShell 5.1 and 'pwsh -File' checks PowerShell 7. No case runs a real
    suite: the fixture's suites are one-line scripts and its gate prints a marker.

    Prints the SHA-256 of the library and the runner it loaded (a mutation run proves which copy it judged), one
    'CASE <id> PASS|FAIL' line per case, and 'ChangedPathMapChecks=<n> failed=<m>'. Throws after the last case when any
    failed, and removes the scratch repository either way.

    -Library and -Runner point at other copies (a mutation run hands in a mutant). -LiveOnly and -FixtureOnly run one
    half; -RepoRoot points the live half at another repository (the fixture's coverage case runs this file that way).
    -Only runs the named fixture cases, for iterating; a real run takes them all.

.EXAMPLE
    pwsh -NoProfile -File tests/Test-ChangedPathMap.ps1
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests/Test-ChangedPathMap.ps1
#>
[CmdletBinding()]
param(
    [string]$Library = '',
    [string]$Runner = '',
    [string]$RepoRoot = '',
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
foreach ($required in @($Library, $Runner)) {
    if (-not [IO.File]::Exists($required)) { throw ('Test-ChangedPathMap.ps1: no file at ' + $required) }
}
# -File passes 'a,b' as one string.
$Only = @($Only | ForEach-Object { $_.Split(',') } | Where-Object { $_ })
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
        $liveMap = Get-ChangedPathMap $RepoRoot
        $committed = $null
        try { $committed = Read-ChangedPathMapFile $RepoRoot }
        catch { $liveProblems += ('NO-COMMITTED-MAP ' + $_.Exception.Message) }
        # The function returns its list as one object (a leading comma), so it is added, not wrapped: @() around it
        # would make a one-element list holding the list, and an empty list would count as one problem.
        $liveProblems += (Get-ChangedPathMapProblems $liveMap $committed)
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
    if ($liveProblems.Count -gt 0) { $liveFailures = @('the live map has problems; fix the table or the files, then run tests/Invoke-ChangedPathSuites.ps1 -UpdateMap') }
    Write-CaseResult 'live-map-has-no-problems' $liveFailures $liveSummary
}

if ($LiveOnly) {
    Write-Output ('ChangedPathMapChecks=' + $caseCount + ' failed=' + $failedCases.Count)
    if ($failedCases.Count -gt 0) { throw ('Test-ChangedPathMap.ps1: ' + $failedCases.Count + ' case(s) failed: ' + ($failedCases -join ', ')) }
    return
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

function Update-FixtureMap {
    # What a lane does after it adds or removes a file: regenerate the committed rendering, here in-process.
    $text = ConvertTo-ChangedPathMapText (Get-ChangedPathMap $script:repo)
    [IO.File]::WriteAllText((Join-Path $script:repo 'tests\changed-path-map.tsv'), $text, $script:utf8)
}

function New-FixtureProject([string[]]$Items) {
    # A project file with one ItemGroup holding the given item elements.
    $lines = @('<Project Sdk="Microsoft.NET.Sdk">', '  <ItemGroup>') + @($Items | ForEach-Object { '    ' + $_ }) + @('  </ItemGroup>', '</Project>', '')
    return ($lines -join "`n")
}

function Test-Wanted([string]$Id) { return ($script:Only.Count -eq 0 -or $script:Only -contains $Id) }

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
        $found = Get-ChangedPathMapProblems $map (Read-ChangedPathMapFile $script:repo)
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
# the data folder in code and map all of it).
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
    'tests/suite-app.ps1'            = "Write-Output 'SUITE-RAN app'`n"
    'tests/suite-needer.ps1'         = "Write-Output 'SUITE-RAN needer'`n"
    'tests/suite-offgate.ps1'        = "Write-Output 'SUITE-RAN offgate'`n"
    'tests/suite-always.ps1'         = @'
$mapFile = Join-Path (Split-Path -Parent $PSScriptRoot) 'tests\changed-path-map.tsv'
Write-Output 'SUITE-RAN always'
'@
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
'@
    'tests/suite-content.ps1'        = @'
$root = Split-Path -Parent $PSScriptRoot
$items = @(Get-ChildItem -LiteralPath (Join-Path $root 'content') -Recurse -File)
$settings = [IO.File]::ReadAllText("$root\cfg\settings.ini")
$profileFolder = Join-Path $root 'cfg\profiles'
Write-Output 'SUITE-RAN content'
'@
    'tests/check_paths.py'           = @'
import os
import pyfiles.loader

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
INPUT = os.path.join(ROOT, "pyfiles", "inputs", "input.txt")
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
        @{ Id = 'offgate'; InGate = $false; Entries = @('tests/suite-offgate.ps1'); Run = @(@{ Ps1 = 'tests\suite-offgate.ps1' }) }
    )
    HandRules = @(
        @{ Name = 'selection'; Paths = @('tests/run-gate.ps1', 'tests/ChangedPathMap.ps1', 'tests/Invoke-ChangedPathSuites.ps1', 'tests/changed-path-suites.psd1'); Select = @('FULL'); Reason = 'fixture: the gate and the selection' }
        @{ Name = 'map-file'; Paths = @('tests/changed-path-map.tsv'); Select = @('ALWAYS-ONLY'); Reason = 'fixture: the committed map, also named by the always suite, so many cases change it and no one rule decides it' }
        @{ Name = 'sdk-pin'; Paths = @('global.json'); Select = @('FULL'); Reason = 'fixture: the SDK pin' }
        @{ Name = 'assets'; Paths = @('assets/**'); Select = @('app'); Reason = 'fixture: read by the app at run time' }
        @{ Name = 'py-package'; Paths = @('pyfiles/__init__.py'); Select = @('py'); Reason = 'fixture: the package marker' }
        @{ Name = 'prose'; Paths = @('docs/**'); Select = @('ALWAYS-ONLY'); Reason = 'fixture: prose' }
        @{ Name = 'probes'; Paths = @('probe/**'); Select = @('ALWAYS-ONLY'); Reason = 'fixture: a probe no suite builds' }
        @{ Name = 'logs'; Paths = @('reports/*.log'); ReadBy = @('tests/suite-data.ps1'); Reason = 'fixture: read by a glob' }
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
    # The map file is tracked before it is written, so the rendering names it, as the committed one must.
    Set-FixtureFile 'tests/changed-path-map.tsv' ''
    $null = Invoke-FixtureGit $repo @('add', '-A')

    # update-map-writes: the runner's -UpdateMap writes the rendering the library derives. The base is then written
    # in-process either way, so a runner that writes nothing fails this case and no other.
    $run = Invoke-FixtureChild $fixtureRunner @('-UpdateMap')
    $problems = @()
    if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
    if ((Test-Lines $run '\APATHMAP-UPDATE=written paths=\d+ unmapped=\d+ ') -ne 1) { $problems += 'no PATHMAP-UPDATE=written line' }
    $expected = ConvertTo-ChangedPathMapText (Get-ChangedPathMap $repo)
    if ([IO.File]::ReadAllText((Join-Path $repo 'tests\changed-path-map.tsv')) -cne $expected) { $problems += 'the file written is not the derived rendering' }
    if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
    Write-CaseResult 'update-map-writes' $problems ('exit ' + $run.Exit)
    Update-FixtureMap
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
    Test-DecisionCase 'variable-prefixed-path' $base $base { Set-FixtureFile 'cfg/settings.ini' "[changed]`n" } 'partial' @('content')
    Test-DecisionCase 'named-folder' $base $base { Set-FixtureFile 'cfg/profiles/p1.ini' "[changed]`n" } 'partial' @('content')
    Test-DecisionCase 'content-folder' $base $base { Set-FixtureFile 'content/a/item.xml' "<item changed='1' />`n" } 'partial' @('content')
    Test-DecisionCase 'bare-source-folder-ignored' $base $base { Set-FixtureFile 'engine/Engine.cs' "class Engine { int x; }`n" } 'partial' @('engine')
    Test-DecisionCase 'python-segment-chain' $base $base { Set-FixtureFile 'pyfiles/inputs/input.txt' "changed`n" } 'partial' @('py')
    Test-DecisionCase 'python-import' $base $base { Set-FixtureFile 'pyfiles/loader.py' "VALUE = 2`n" } 'partial' @('py')
    Test-DecisionCase 'prose-mention-not-followed' $base $base { Set-FixtureFile 'tools/tooldata.txt' "changed`n" } 'partial' @('tool')
    Test-DecisionCase 'hand-rule-suites' $base $base { Set-FixtureFile 'assets/logo.png' "changed`n" } 'partial' @('app')
    Test-DecisionCase 'hand-rule-always-only' $base $base { Set-FixtureFile 'docs/guide.md' "# Changed`n" } 'partial' @()
    Test-DecisionCase 'hand-rule-read-by' $base $base { Set-FixtureFile 'reports/r1.log' "changed`n" } 'partial' @('data')
    Test-DecisionCase 'always-suites' $base $base { Set-FixtureFile 'tests/suite-offgate.ps1' "Write-Output 'SUITE-RAN offgate'`n`$x = 1`n" } 'partial' @('offgate') -Always
    Test-DecisionCase 'needs-closure' $base $base { Set-FixtureFile 'tests/suite-needer.ps1' "Write-Output 'SUITE-RAN needer'`n`$x = 1`n" } 'partial' @('app', 'needer')
    Test-DecisionCase 'deleted-file-in-a-project' $base $base { Remove-FixtureFile 'app/Old.cs'; Update-FixtureMap } 'partial' @('app')
    Test-DecisionCase 'deleted-file-a-script-names' $base $base { Remove-FixtureFile 'data/config.json'; Update-FixtureMap } 'partial' @('data')
    Test-DecisionCase 'deleted-content-file' $base $base { Remove-FixtureFile 'content/a/item.xml'; Update-FixtureMap } 'partial' @('content')

    # ---- the full set: one reason each ----
    Test-DecisionCase 'hand-rule-full' $base $base { Set-FixtureFile 'global.json' "{ }`n" } 'full' -Reason 'global\.json selects the full set \(.*hand:sdk-pin'
    Test-DecisionCase 'untracked-file' $base $base { Set-FixtureFile 'lib/New.cs' "class New { }`n" } 'full' -Reason 'git does not track yet.*lib/New\.cs'
    Test-DecisionCase 'stale-map' $base $base { Set-FixtureFile 'content/a/new.xml' "<new />`n"; Add-FixturePath 'content/a/new.xml' } 'full' -Reason 'committed map is stale'
    Test-DecisionCase 'unmapped-file' $base $base {
        Set-FixtureFile 'misc/orphan.txt' "nobody reads this`n"; Add-FixturePath 'misc/orphan.txt'; Update-FixtureMap
    } 'full' -Reason 'does not place: misc/orphan\.txt'
    Test-DecisionCase 'deleted-file-nothing-places' $base $base {
        Remove-FixtureFile 'data/stray.json'
        Set-FixtureFile 'tests/suite-data.ps1' $fixtureFiles['tests/suite-data.ps1'].Replace("`$stray = Join-Path `$root 'data\stray.json'`n", '')
        Update-FixtureMap
    } 'full' -Reason 'deleted path no project, script or hand rule places: data/stray\.json'
    Test-DecisionCase 'deleted-project-file' $base $base { Remove-FixtureFile 'probe/Probe.csproj'; Update-FixtureMap } 'full' -Reason 'project file was deleted or renamed: probe/Probe\.csproj'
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

    # ---- the check ----
    Test-ProblemCase 'check-names-stale-map' $base { Set-FixtureFile 'content/a/new.xml' "<new />`n"; Add-FixturePath 'content/a/new.xml' } 'STALE-MAP \+content/a/new\.xml'
    Test-ProblemCase 'check-names-unplain-path' $base { Set-FixtureFile 'docs/c d.md' "spaced`n"; Add-FixturePath 'docs/c d.md' } 'DEGRADED .*docs/c d\.md'
    Test-ProblemCase 'check-names-unused-hand-rule' $base {
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("    HandRules = @(`n", "    HandRules = @(`n        @{ Name = 'ghost'; Paths = @('nothing/**'); Select = @('ALWAYS-ONLY'); Reason = 'fixture: matches nothing' }`n")
    } 'UNUSED-HAND-RULE ghost'
    if (Test-Wanted 'check-names-unmapped-file') {
        # This file's own live mode, run against the fixture, must fail and name the file.
        Reset-Fixture $base
        Set-FixtureFile 'misc/orphan.txt' "nobody reads this`n"
        Add-FixturePath 'misc/orphan.txt'
        Update-FixtureMap
        $run = Invoke-FixtureChild $PSCommandPath @('-LiveOnly', '-RepoRoot', $repo, '-Library', $fixtureLibrary, '-Runner', $fixtureRunner)
        $problems = @()
        if ($run.Exit -eq 0) { $problems += 'exit 0' }
        if ((Test-Lines $run 'LIVE-PROBLEM UNMAPPED misc/orphan\.txt ') -ne 1) { $problems += 'no LIVE-PROBLEM line names misc/orphan.txt' }
        if ((Test-Lines $run '\ACASE live-map-has-no-problems FAIL ') -ne 1) { $problems += 'no failing live CASE line' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'check-names-unmapped-file' $problems ('exit ' + $run.Exit)
    }

    # ---- the runner ----
    $appEdit = "Write-Output 'SUITE-RAN app'`n`$x = 1`n"
    if (Test-Wanted 'runner-list-only') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/suite-app.ps1' $appEdit
        $run = Invoke-FixtureChild $fixtureRunner @('-Base', $base, '-ListOnly')
        $problems = @()
        if ($run.Exit -ne 0) { $problems += ('exit ' + $run.Exit) }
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
        if ((Test-Lines $run '\AFAKE-GATE-RAN\z') -ne 1) { $problems += 'the gate did not run' }
        $markers = @(Get-Markers $run)
        if (($markers -join ',') -cne 'offgate') { $problems += 'expected the gate, then exactly the suite the gate does not run' }
        if ((Test-Lines $run '\APATHMAP-RAN=run-gate,offgate\z') -ne 1) { $problems += 'no PATHMAP-RAN=run-gate,offgate line' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'runner-full-runs-the-gate' $problems ('exit ' + $run.Exit + ' ran [' + ($markers -join ',') + ']')
    }
    if (Test-Wanted 'update-map-refuses-degraded') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1')", "Entries = @('engine/Engine.csproj', 'tests/suite-engine.ps1', 'tests/missing.ps1')")
        $mapPath = Join-Path $repo 'tests\changed-path-map.tsv'
        $before = Get-FileSha256 $mapPath
        $run = Invoke-FixtureChild $fixtureRunner @('-UpdateMap')
        $problems = @()
        if ($run.Exit -ne 1) { $problems += ('exit ' + $run.Exit + ', expected 1') }
        if ((Test-Lines $run '\APATHMAP-UPDATE=refused ') -ne 1) { $problems += 'no PATHMAP-UPDATE=refused line' }
        if ((Test-Lines $run '\APATHMAP-DEGRADED suite engine entry tests/missing\.ps1 matches no tracked file') -ne 1) { $problems += 'the missing entry is not named' }
        if ((Get-FileSha256 $mapPath) -cne $before) { $problems += 'the map file changed' }
        if ($problems.Count -gt 0) { foreach ($line in $run.Lines) { Write-Output ('  child: ' + $line) } }
        Write-CaseResult 'update-map-refuses-degraded' $problems ('exit ' + $run.Exit)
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
        $null = Invoke-FixtureGit $repo @('add', '-A')
        Update-FixtureMap
        $gap = Save-FixtureCommit 'the gate runs a script no suite runs'
        Test-DecisionCase 'gate-runs-what-no-suite-runs' $gap $gap { Set-FixtureFile 'docs/guide.md' "# Changed`n" } 'full' -Reason 'gate and the suite table disagree: tests/run-gate\.ps1 runs tests/suite-extra\.ps1'
    }
    if (Test-Wanted 'check-names-suite-the-gate-skips') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/run-gate.ps1' $fixtureFiles['tests/run-gate.ps1'].Replace("'tests\suite-engine.ps1', ", '')
        Update-FixtureMap
        $skip = Save-FixtureCommit 'the gate stops running a suite'
        Test-ProblemCase 'check-names-suite-the-gate-skips' $skip { } 'GATE-AND-TABLE-DISAGREE suite engine runs tests/suite-engine\.ps1, which tests/run-gate\.ps1 does not name'
    }
    if (Test-Wanted 'check-names-idle-reader') {
        Reset-Fixture $base
        Set-FixtureFile 'tests/helpers/Idle.ps1' "`$idle = 1`n"
        Set-FixtureFile 'tests/changed-path-suites.psd1' $fixtureTable.Replace("ReadBy = @('tests/suite-data.ps1')", "ReadBy = @('tests/helpers/Idle.ps1')")
        $null = Invoke-FixtureGit $repo @('add', '-A')
        Update-FixtureMap
        $idle = Save-FixtureCommit 'a hand rule reader no suite runs'
        Test-ProblemCase 'check-names-idle-reader' $idle { } 'HAND-RULE-READER-IN-NO-SUITE logs tests/helpers/Idle\.ps1'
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

Write-Output ('ChangedPathMapChecks=' + $caseCount + ' failed=' + $failedCases.Count)
if ($failedCases.Count -gt 0) { throw ('Test-ChangedPathMap.ps1: ' + $failedCases.Count + ' case(s) failed: ' + ($failedCases -join ', ')) }
