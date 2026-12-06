#requires -Version 5
[CmdletBinding()]
param([string]$RepoRoot = '', [ValidateSet('All', 'HostRunner', 'ModuleRunner', 'Template')][string]$Harness = 'All')
$ErrorActionPreference = 'Stop'
if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
$testRoot = Join-Path $RepoRoot 'tests'
. (Join-Path $testRoot 'SelfTestChildEnvironment.ps1')

# Supply synthetic defaults even when the helper resolves existing directory identities.
$fixtureDataRoots = {
    param([string[]]$ExecutablePath)
    foreach ($file in $ExecutablePath) { [IO.Path]::Combine([IO.Path]::GetDirectoryName($file), 'data') }
}
Set-Item -Path Function:Get-SelfTestDefaultDataRoots -Value $fixtureDataRoots

$labels = [Collections.Generic.HashSet[string]]::new()
$failures = [Collections.Generic.HashSet[string]]::new()
function Check-Environment([bool]$Passed, [string]$Name) {
    [void]$labels.Add($Name)
    if (-not $Passed) { [void]$failures.Add($Name) }
}

function Get-RunnerBoundaryStatement($Statement, [string]$File) {
    $guard = $Statement.Parent.Parent
    if ($guard -isnot [Management.Automation.Language.IfStatementAst] -or $guard.ElseClause -or
        $guard.Clauses.Count -ne 1 -or $guard.Clauses[0].Item1.Extent.Text -cne '-not $UseCiInheritedEnvironment' -or
        $guard.Clauses[0].Item2.Statements.Count -ne 1 -or $guard.Clauses[0].Item2.Statements[0] -ne $Statement) {
        throw "$File local environment must be guarded by the CI mode switch."
    }
    return $guard
}

function Get-EnvironmentProjection([string]$File, [bool]$Module) {
    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $testRoot $File), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw "$File could not be parsed." }
    $import = @($ast.EndBlock.Statements | Where-Object { $_.Extent.Text -eq '. (Join-Path $PSScriptRoot ''SelfTestChildEnvironment.ps1'')' })
    $enter = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and
        $n.Left.Extent.Text -ceq '$childEnvironment' -and $n.Right.Extent.Text -like 'Enter-SelfTestChildEnvironment *' }, $true))
    if ($import.Count -ne 1 -or $enter.Count -ne 1) { throw "$File environment setup missing or ambiguous." }
    $setup = Get-RunnerBoundaryStatement $enter[0] $File
    $run = $setup.Parent.Parent
    if ($run -isnot [Management.Automation.Language.TryStatementAst] -or $run.Body -ne $setup.Parent) {
        throw "$File environment setup must run unconditionally inside its try."
    }
    $markers = @($run.Body.Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
        $_.Left.Extent.Text -cin @('$env:TEMP', '$env:TMP') -and $_.Extent.EndOffset -le $enter[0].Extent.StartOffset })
    $launch = if ($Module) { 'Invoke-ModuleSelfTest' } else { 'Invoke-SelfTestChild' }
    $calls = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ieq $launch }, $true))
    foreach ($call in $calls) {
        if ($call.Extent.StartOffset -le $setup.Extent.EndOffset -or $call.Extent.EndOffset -gt $run.Body.Extent.EndOffset) {
            throw "$File launch outside protected try."
        }
    }
    $exit = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and
        $n.GetCommandName() -ceq 'Exit-SelfTestChildEnvironment' }, $true))
    if ($exit.Count -ne 1) { throw "$File environment cleanup missing or ambiguous." }
    $restore = Get-RunnerBoundaryStatement $exit[0].Parent $File
    $reset = @($run.Finally.Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
        $_.Left.Extent.Text -cin @('$env:TEMP', '$env:TMP') })
    if ($markers.Count -gt 2 -or $reset.Count -ne 2 -or $restore.Parent -ne $run.Finally -or -not $calls.Count) {
        throw "$File environment launch/restore order changed."
    }
    # Keep missing marker assignments observable by the same environment check as an incorrect value.
    $setupLines = @($markers | ForEach-Object { $_.Extent.Text }) + $setup.Extent.Text
    $result = @{
        Setup = [scriptblock]::Create(($setupLines -join [Environment]::NewLine))
        Restore = [scriptblock]::Create((@($reset[0].Extent.Text, $reset[1].Extent.Text, $restore.Extent.Text) -join [Environment]::NewLine))
    }
    if ($Module) {
        $function = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-ModuleSelfTest' }, $true)
        $save = @($function.Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
            $_.Left.Extent.Text -ceq '$previousInput' })
        $child = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -ieq 'Invoke-SelfTestChild' }, $true))
        if (@($child | Where-Object { $_.Extent.StartOffset -lt $function.Body.Extent.StartOffset -or
                    $_.Extent.EndOffset -gt $function.Body.Extent.EndOffset }).Count) { throw "$File launch outside protected try." }
        if ($save.Count -ne 1 -or $child.Count -ne 1) { throw "$File individual module launch boundary changed." }
        $childTry = $child[0]
        while ($childTry -and $childTry -isnot [Management.Automation.Language.TryStatementAst]) { $childTry = $childTry.Parent }
        if (-not $childTry -or -not $childTry.Finally -or $save[0].Extent.EndOffset -gt $childTry.Extent.StartOffset) {
            throw "$File module input must be saved before the launch and restored in finally."
        }
        $before = @($childTry.Body.Statements | Where-Object { $_.Extent.EndOffset -le $child[0].Extent.StartOffset })
        # Only project environment setup. The measured child launch and executable never enter these scriptblocks.
        if ($before.Count -ne 2 -or $before[0] -isnot [Management.Automation.Language.IfStatementAst] -or
            $before[1].Extent.Text -cne '$effectiveInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT' -or
            @($before[0].FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] }, $true)).Count) {
            throw "$File unexpected module input setup before launch."
        }
        $result.ModuleSetup = [scriptblock]::Create($save[0].Extent.Text + [Environment]::NewLine + ($before.Extent.Text -join [Environment]::NewLine))
        $timings = @($function.Body.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
            $_.Left.Extent.Text -ceq '$moduleTimings[$Id]' })
        $grade = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and
            $n.Left.Extent.Text -ceq '$noRealInputRequested' }, $true))
        $evidence = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Save-RunEnvironment' }, $true)
        if ($timings.Count -ne 1 -or $grade.Count -ne 1 -or -not $evidence) { throw "$File module evidence boundary changed." }
        $result.Timing = [scriptblock]::Create($timings[0].Extent.Text)
        $result.GradeInput = [scriptblock]::Create($grade[0].Extent.Text)
        $result.SaveEvidence = [scriptblock]::Create($evidence.Extent.Text)
        $result.ModuleRestore = [scriptblock]::Create(($childTry.Finally.Statements | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine)
    }
    return $result
}

function Test-RunnerEnvironment([string]$File, [string]$Scratch, [bool]$Module) {
    $projection = Get-EnvironmentProjection $File $Module
    $runTemp = Join-Path $Scratch 'markers'
    $LogDirectory = $runTemp
    $ExecutablePath = $exe = Join-Path $Scratch 'app\synthetic.exe'
    $callerData = Join-Path $Scratch 'owned-by-caller'
    [void][IO.Directory]::CreateDirectory($runTemp)
    [void][IO.Directory]::CreateDirectory($callerData)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ExecutablePath))
    [IO.File]::WriteAllText($ExecutablePath, 'fixture metadata')
    $sentinel = Join-Path $callerData 'sentinel'
    [IO.File]::WriteAllText($sentinel, 'caller data')
    $cases = @('missing', 'whitespace', 'relative', 'drive-relative', 'root-relative', 'provided', 'keep-failed')
    if ($Module) { $cases += @('completed-with-problems', 'ci-unset', 'ci-provided', 'ci-withheld') }
    foreach ($case in $cases) {
        $UseCiInheritedEnvironment = $case -like 'ci-*'
        $inputLabel = if ($UseCiInheritedEnvironment) { "$File CI NO_REAL_INPUT" } else { "$File NO_REAL_INPUT" }
        $previousTemp = $env:TEMP
        $previousTmp = $env:TMP
        if ($case -in 'provided', 'ci-provided', 'ci-withheld') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $callerData }
        elseif ($case -eq 'relative') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = 'relative' }
        elseif ($case -eq 'drive-relative') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = 'C:relative' }
        elseif ($case -eq 'root-relative') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = '\relative' }
        elseif ($case -eq 'whitespace') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = '  ' }
        else { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue }
        $priorData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
        if ($case -in 'missing', 'ci-unset') { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ErrorAction SilentlyContinue }
        else { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = if ($case -in 'whitespace', 'ci-withheld') { '1' } else { '0' } }
        $priorInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT
        if ($UseCiInheritedEnvironment) {
            $noRealInputVariable = 'DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'
            . $projection.GradeInput
            Check-Environment ($noRealInputRequested -eq ($priorInput -ceq '1')) "$File CI input grading"
        }
        $anyFailure = $case -eq 'keep-failed'
        $runFinished = -not $anyFailure
        $problems = @()
        if ($case -eq 'completed-with-problems') { $problems = @('synthetic module failure') }
        $childEnvironment = $null
        $sibling = $false
        $seenData = $null
        try {
            . $projection.Setup
            $seenData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
            if ($UseCiInheritedEnvironment) {
                Check-Environment ($seenData -ceq $priorData -and $null -eq $childEnvironment) "$File CI DATA_ROOT"
            } elseif ($case -eq 'provided') {
                Check-Environment ($seenData -ceq $callerData) "$File DATA_ROOT"
            } else {
                $sibling = -not [string]::IsNullOrWhiteSpace($seenData) -and
                    $seenData.StartsWith($Scratch + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
                    [IO.Path]::GetDirectoryName($seenData) -ieq $Scratch -and $seenData -ine $runTemp -and [IO.Directory]::Exists($seenData)
                Check-Environment $sibling "$File DATA_ROOT"
            }
            Check-Environment ($env:TEMP -ceq $runTemp -and $env:TMP -ceq $runTemp) "$File marker TEMP"
            if ($Module) {
                $moduleTimings = [ordered]@{}
                $observedInput = @{}
                $child = [pscustomobject]@{ Seconds = 2; Exited = $true }
                $limit = 30
                foreach ($Id in 'agentbroker', 'blinkingled', 'agentflow') {
                    try {
                        . $projection.ModuleSetup
                        $observedInput[$Id] = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT
                        if ($UseCiInheritedEnvironment) {
                            Check-Environment ($env:DESKTOP_AI_COMPANION_DATA_ROOT -ceq $priorData) "$File CI DATA_ROOT"
                        }
                        $want = if ($UseCiInheritedEnvironment -or $Id -eq 'blinkingled') { $priorInput } else { '1' }
                        Check-Environment ($env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $want) $inputLabel
                    } finally { . $projection.ModuleRestore }
                    . $projection.Timing
                    if ($UseCiInheritedEnvironment) {
                        Check-Environment ($env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $priorInput) $inputLabel
                    } else {
                        Check-Environment ($env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $priorInput) "$File restore"
                    }
                }
                if ($UseCiInheritedEnvironment -or $case -in 'missing', 'provided') {
                    $noRealInputVariable = 'DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'
                    . $projection.SaveEvidence
                    Save-RunEnvironment $runTemp $previousTemp @() 6>$null
                    $record = [IO.File]::ReadAllLines((Join-Path $runTemp 'environment.txt'))
                    $reportedInput = [Environment]::GetEnvironmentVariable($noRealInputVariable)
                    $caller = if ($null -eq $reportedInput) { '(unset)' } else { $reportedInput }
                    $accurate = $record -ccontains ("caller policy " + $noRealInputVariable + ": " + $caller)
                    foreach ($Id in $observedInput.Keys) {
                        $effective = if ($null -eq $observedInput[$Id]) { '(unset)' } else { $observedInput[$Id] }
                        $accurate = $accurate -and $record -ccontains ("  " + $Id + ": 2 s of 30 s, exited=True, NO_REAL_INPUT=" + $effective)
                    }
                    Check-Environment $accurate "$File failure evidence"
                }
            } else { Check-Environment ($env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq '1') "$File NO_REAL_INPUT" }
            if ($anyFailure) { throw 'synthetic runner failure' }
        } catch { if ($_.Exception.Message -ne 'synthetic runner failure') { throw } }
        finally { . $projection.Restore 6>$null }
        if ($UseCiInheritedEnvironment) {
            Check-Environment ($env:DESKTOP_AI_COMPANION_DATA_ROOT -ceq $priorData) "$File CI DATA_ROOT"
            Check-Environment ($env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $priorInput) $inputLabel
        } else {
            Check-Environment ($env:DESKTOP_AI_COMPANION_DATA_ROOT -ceq $priorData -and
                $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $priorInput) "$File restore"
        }
        Check-Environment ($env:TEMP -ceq $previousTemp -and $env:TMP -ceq $previousTmp -and [IO.File]::Exists($sentinel)) "$File restore"
        if ($case -ne 'provided' -and $sibling) {
            $keepData = $anyFailure -or $case -eq 'completed-with-problems'
            Check-Environment ([IO.Directory]::Exists($seenData) -eq $keepData) "$File owned data cleanup"
        }
    }
}

function Test-TemplateHarnessEnvironment([string]$RepoRoot, [string]$Scratch) {
    $path = Join-Path $RepoRoot 'packaging\Test-ModuleTemplate.ps1'
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$errors)
    if ($errors.Count) { throw $errors[0].Message }
    $imports = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and
        $n.InvocationOperator -eq 'Dot' -and $n.Extent.Text.Contains('SelfTestChildEnvironment.ps1') }, $true))
    $starts = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and
        $n.GetCommandName() -eq 'Start-Process' -and $n.CommandElements.Extent.Text -ccontains '$loaderExe' }, $true))
    if ($imports.Count -ne 1 -or $starts.Count -ne 1) { throw 'Template loader environment or launch site is ambiguous.' }
    . ([scriptblock]::Create($imports[0].Extent.Text))
    Set-Item -Path Function:Get-SelfTestDefaultDataRoots -Value $fixtureDataRoots
    $block = $starts[0].Parent
    while ($null -ne $block -and $block -isnot [Management.Automation.Language.TryStatementAst]) { $block = $block.Parent }
    if ($null -eq $block -or $null -eq $block.Finally) { throw 'Template loader must restore its environment in finally.' }
    $body = [scriptblock]::Create($block.Extent.Text)
    $markers = @($block.Parent.Statements | Where-Object { $_ -is [Management.Automation.Language.AssignmentStatementAst] -and
        $_.Left.Extent.Text -cin '$env:TEMP', '$env:TMP' -and $_.Extent.EndOffset -le $block.Extent.StartOffset })
    $markerSetup = [scriptblock]::Create((@($markers | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine))
    $dataKey = 'DESKTOP_AI_COMPANION_DATA_ROOT'
    $inputKey = 'DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'
    $saved = @{}
    foreach ($key in @($dataKey, $inputKey, 'TEMP', 'TMP')) { $saved[$key] = [Environment]::GetEnvironmentVariable($key) }

    function Start-Process($FilePath, $ArgumentList, [switch]$Wait, [switch]$PassThru, [switch]$NoNewWindow,
                           $RedirectStandardOutput, $RedirectStandardError) {
        if ($FilePath -cne $loaderExe -or $ArgumentList -cne '--module-selftest=templatecheck') { throw 'Unexpected template loader command.' }
        $data = [Environment]::GetEnvironmentVariable($dataKey)
        $observed.Add([pscustomobject]@{ Data = $data
            Exists = $null -ne $data -and [IO.Path]::GetDirectoryName($data) -ceq $area -and [IO.Directory]::Exists($data)
            MarkerOk = $env:TEMP -ceq $runTemp -and $env:TMP -ceq $runTemp
            NoInput = [Environment]::GetEnvironmentVariable($inputKey) })
        if ($failLoader) { throw 'Synthetic template loader failure.' }
        [IO.File]::WriteAllText((Join-Path $runTemp 'dp-module-templatecheck-selftest.txt'), "PASS: fixture`nRESULT=PASS`n")
        return [pscustomobject]@{ ExitCode = 0 }
    }
    function Remove-TemplateScratch($Path, $AllowedRoot, $TrustedRoot) {
        if ($Path -cne $runTemp -or $AllowedRoot -cne $area -or $TrustedRoot -cne $area) { throw 'Unexpected template scratch cleanup.' }
        [IO.File]::Delete((Join-Path $runTemp 'dp-module-templatecheck-selftest.txt'))
        [IO.Directory]::Delete($runTemp)
    }

    $dataOk = $true
    $inputOk = $true
    $ciDataOk = $true
    $ciInputOk = $true
    $markerOk = $true
    try {
        foreach ($mode in 'default', 'caller', 'failure', 'ci-unset', 'ci-caller', 'ci-failure') {
            $UseCiInheritedEnvironment = $mode -like 'ci-*'
            $area = Join-Path $Scratch ('template-' + [guid]::NewGuid().ToString('N'))
            $runTemp = Join-Path $area 'marker'
            [void][IO.Directory]::CreateDirectory($runTemp)
            $previousTemp = $area
            $previousTmp = $area
            $env:TEMP = $env:TMP = $area
            . $markerSetup
            $runTempKept = $false
            $childEnvironment = $null
            $sampleId = 'templatecheck'
            $loaderExe = Join-Path $area 'never-built-template-app.exe'
            $failLoader = $mode -in 'failure', 'ci-failure'
            $callerData = $null
            if ($mode -in 'caller', 'ci-caller', 'ci-failure') {
                $callerData = Join-Path $area 'caller-data'
                [void][IO.Directory]::CreateDirectory($callerData)
                [IO.File]::WriteAllText((Join-Path $callerData 'sentinel'), 'caller')
                [Environment]::SetEnvironmentVariable($dataKey, $callerData)
                if ($mode -eq 'caller') { Remove-Item -LiteralPath ('Env:' + $inputKey) -ErrorAction SilentlyContinue }
                else { [Environment]::SetEnvironmentVariable($inputKey, $(if ($failLoader) { '1' } else { '0' })) }
            } else {
                Remove-Item -LiteralPath ('Env:' + $dataKey) -ErrorAction SilentlyContinue
                if ($UseCiInheritedEnvironment) { Remove-Item -LiteralPath ('Env:' + $inputKey) -ErrorAction SilentlyContinue }
                else { [Environment]::SetEnvironmentVariable($inputKey, '0') }
            }
            $oldInput = [Environment]::GetEnvironmentVariable($inputKey)
            $observed = New-Object 'Collections.Generic.List[object]'
            try {
                & $body 6>$null
                if ($failLoader) { throw 'Template loader swallowed the synthetic error.' }
            } catch { if (-not $failLoader -or $_.Exception.Message -cne 'Synthetic template loader failure.') { throw } }
            if ($observed.Count -ne 1) { throw 'Expected exactly one template loader request.' }
            $actual = $observed[0]
            $markerOk = $markerOk -and $actual.MarkerOk
            if ($UseCiInheritedEnvironment) {
                $ciDataOk = $ciDataOk -and $actual.Data -ceq $callerData -and $callerData -ceq [Environment]::GetEnvironmentVariable($dataKey)
                if ($callerData) { $ciDataOk = $ciDataOk -and [IO.File]::Exists((Join-Path $callerData 'sentinel')) }
                $ciInputOk = $ciInputOk -and $actual.NoInput -ceq $oldInput -and $oldInput -ceq [Environment]::GetEnvironmentVariable($inputKey)
            } else {
                $dataOk = $dataOk -and $actual.Exists -and ($callerData -ceq [Environment]::GetEnvironmentVariable($dataKey))
                $inputOk = $inputOk -and $actual.NoInput -ceq '1' -and ($oldInput -ceq [Environment]::GetEnvironmentVariable($inputKey))
                if ($mode -eq 'caller') {
                    $dataOk = $dataOk -and $actual.Data -ceq $callerData -and [IO.File]::ReadAllText((Join-Path $callerData 'sentinel')) -ceq 'caller'
                } else {
                    $dataOk = $dataOk -and $null -ne $actual.Data -and [IO.Path]::GetDirectoryName($actual.Data) -ceq $area -and
                        $actual.Data -cne $runTemp -and [IO.Directory]::Exists($actual.Data) -eq $failLoader
                }
            }
            if ($env:TEMP -cne $area -or $env:TMP -cne $area -or [IO.Directory]::Exists($runTemp) -ne $failLoader) {
                throw 'Template marker retention or TEMP/TMP restoration changed.'
            }
        }
    } finally {
        foreach ($key in $saved.Keys) {
            if ($null -eq $saved[$key]) { Remove-Item -LiteralPath ('Env:' + $key) -ErrorAction SilentlyContinue }
            else { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
        }
    }
    if (-not $dataOk) { 'Test-ModuleTemplate.ps1 DATA_ROOT' }
    if (-not $inputOk) { 'Test-ModuleTemplate.ps1 NO_REAL_INPUT' }
    if (-not $ciDataOk) { 'Test-ModuleTemplate.ps1 CI DATA_ROOT' }
    if (-not $ciInputOk) { 'Test-ModuleTemplate.ps1 CI NO_REAL_INPUT' }
    if (-not $markerOk) { 'Test-ModuleTemplate.ps1 marker TEMP' }
}

$fixture = Join-Path ([IO.Path]::GetTempPath()) ('dp-runenv-' + [guid]::NewGuid().ToString('N').Substring(0,12))
$ownedFixture = $null
$originalData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
$originalInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT
$originalTemp = $env:TEMP
$originalTmp = $env:TMP
try {
    $fixture = (New-Item -ItemType Directory -Path $fixture -ErrorAction Stop).FullName
    $ownedFixture = $fixture
    $env:TEMP = $fixture
    $env:TMP = $fixture
    if ($Harness -in 'All', 'HostRunner') { Test-RunnerEnvironment 'Invoke-SelfTests.ps1' (Join-Path $fixture 'host') $false }
    if ($Harness -in 'All', 'ModuleRunner') { Test-RunnerEnvironment 'Test-ModuleSelfTests.ps1' (Join-Path $fixture 'module') $true }
    if ($Harness -in 'All', 'Template') {
        $templateFailures = @(Test-TemplateHarnessEnvironment $RepoRoot $fixture)
        foreach ($pin in 'DATA_ROOT', 'NO_REAL_INPUT', 'CI DATA_ROOT', 'CI NO_REAL_INPUT', 'marker TEMP') {
            $label = "Test-ModuleTemplate.ps1 $pin"
            Check-Environment ($templateFailures -notcontains $label) $label
        }
    }
    if ($failures.Count) { throw (($failures | Sort-Object) -join ', ') }
    Write-Output ("StandaloneHarnessEnvironmentChecks=" + $labels.Count)
} finally {
    if ($null -eq $originalData) { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue }
    else { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $originalData }
    if ($null -eq $originalInput) { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ErrorAction SilentlyContinue }
    else { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = $originalInput }
    if ($null -eq $originalTemp) { Remove-Item -LiteralPath Env:\TEMP -ErrorAction SilentlyContinue } else { $env:TEMP = $originalTemp }
    if ($null -eq $originalTmp) { Remove-Item -LiteralPath Env:\TMP -ErrorAction SilentlyContinue } else { $env:TMP = $originalTmp }
    if ($ownedFixture) { [IO.Directory]::Delete($ownedFixture, $true) }
}
