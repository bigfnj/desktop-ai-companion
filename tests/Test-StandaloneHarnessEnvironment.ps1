#requires -Version 5
[CmdletBinding()]
param([string]$RepoRoot = '', [ValidateSet('All', 'HostRunner', 'ModuleRunner', 'Template')][string]$Harness = 'All')
$ErrorActionPreference = 'Stop'
if (-not $RepoRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
$testRoot = Join-Path $RepoRoot 'tests'
. (Join-Path $testRoot 'SelfTestChildEnvironment.ps1')

$labels = [Collections.Generic.HashSet[string]]::new()
$failures = [Collections.Generic.HashSet[string]]::new()
function Check-Environment([bool]$Passed, [string]$Name) {
    [void]$labels.Add($Name)
    if (-not $Passed) { [void]$failures.Add($Name) }
}

function Get-RunnerBoundaryStatement($Statement, [bool]$Module) {
    if ($Module) { return $Statement }
    $guard = $Statement.Parent.Parent
    if ($guard -isnot [Management.Automation.Language.IfStatementAst] -or $guard.ElseClause -or
        $guard.Clauses.Count -ne 1 -or $guard.Clauses[0].Item1.Extent.Text -cne '-not $UseCiInheritedEnvironment' -or
        $guard.Clauses[0].Item2.Statements.Count -ne 1 -or $guard.Clauses[0].Item2.Statements[0] -ne $Statement) {
        throw 'Invoke-SelfTests.ps1 local environment must be guarded by the CI mode switch.'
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
    $setup = Get-RunnerBoundaryStatement $enter[0] $Module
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
    $restore = Get-RunnerBoundaryStatement $exit[0].Parent $Module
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
        $evidence = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Save-RunEnvironment' }, $true)
        if ($timings.Count -ne 1 -or -not $evidence) { throw "$File module evidence boundary changed." }
        $result.Timing = [scriptblock]::Create($timings[0].Extent.Text)
        $result.SaveEvidence = [scriptblock]::Create($evidence.Extent.Text)
        $result.ModuleRestore = [scriptblock]::Create(($childTry.Finally.Statements | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine)
    }
    return $result
}

function Test-RunnerEnvironment([string]$File, [string]$Scratch, [bool]$Module) {
    $projection = Get-EnvironmentProjection $File $Module
    $runTemp = Join-Path $Scratch 'markers'
    $LogDirectory = $runTemp
    $UseCiInheritedEnvironment = $false
    $ExecutablePath = $exe = Join-Path $Scratch 'app\synthetic.exe'
    $callerData = Join-Path $Scratch 'owned-by-caller'
    [void][IO.Directory]::CreateDirectory($runTemp)
    [void][IO.Directory]::CreateDirectory($callerData)
    $sentinel = Join-Path $callerData 'sentinel'
    [IO.File]::WriteAllText($sentinel, 'caller data')
    $cases = @('missing', 'whitespace', 'relative', 'drive-relative', 'root-relative', 'provided', 'keep-failed')
    if ($Module) { $cases += 'completed-with-problems' }
    foreach ($case in $cases) {
        $previousTemp = $env:TEMP
        $previousTmp = $env:TMP
        if ($case -eq 'provided') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $callerData }
        elseif ($case -eq 'relative') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = 'relative' }
        elseif ($case -eq 'drive-relative') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = 'C:relative' }
        elseif ($case -eq 'root-relative') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = '\relative' }
        elseif ($case -eq 'whitespace') { $env:DESKTOP_AI_COMPANION_DATA_ROOT = '  ' }
        else { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue }
        $priorData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
        if ($case -eq 'missing') { Remove-Item -LiteralPath Env:\DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ErrorAction SilentlyContinue }
        else { $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = if ($case -eq 'whitespace') { '1' } else { '0' } }
        $priorInput = $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT
        $anyFailure = $case -eq 'keep-failed'
        $runFinished = -not $anyFailure
        $problems = if ($case -eq 'completed-with-problems') { @('synthetic module failure') } else { @() }
        $childEnvironment = $null
        $seenData = $null
        try {
            . $projection.Setup
            $seenData = $env:DESKTOP_AI_COMPANION_DATA_ROOT
            if ($case -eq 'provided') {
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
                        $want = if ($Id -eq 'blinkingled') { $priorInput } else { '1' }
                        Check-Environment ($env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $want) "$File NO_REAL_INPUT"
                    } finally { . $projection.ModuleRestore }
                    . $projection.Timing
                    Check-Environment ($env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $priorInput) "$File restore"
                }
                if ($case -in 'missing', 'provided') {
                    $exe = $sentinel
                    $noRealInputVariable = 'DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'
                    . $projection.SaveEvidence
                    Save-RunEnvironment $runTemp $previousTemp @() 6>$null
                    $record = [IO.File]::ReadAllLines((Join-Path $runTemp 'environment.txt'))
                    $caller = if ($null -eq $priorInput) { '(unset)' } else { $priorInput }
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
        Check-Environment ($env:DESKTOP_AI_COMPANION_DATA_ROOT -ceq $priorData -and
            $env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT -ceq $priorInput -and
            $env:TEMP -ceq $previousTemp -and $env:TMP -ceq $previousTmp -and [IO.File]::Exists($sentinel)) "$File restore"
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
    $block = $starts[0].Parent
    while ($null -ne $block -and $block -isnot [Management.Automation.Language.TryStatementAst]) { $block = $block.Parent }
    if ($null -eq $block -or $null -eq $block.Finally) { throw 'Template loader must restore its environment in finally.' }
    $body = [scriptblock]::Create($block.Extent.Text)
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
    try {
        foreach ($mode in 'default', 'caller', 'failure') {
            $area = Join-Path $Scratch ('template-' + [guid]::NewGuid().ToString('N'))
            $runTemp = Join-Path $area 'marker'
            [void][IO.Directory]::CreateDirectory($runTemp)
            $previousTemp = $area
            $previousTmp = $area
            $env:TEMP = $env:TMP = $runTemp
            $runTempKept = $false
            $childEnvironment = $null
            $sampleId = 'templatecheck'
            $loaderExe = Join-Path $area 'never-built-template-app.exe'
            $failLoader = $mode -eq 'failure'
            $callerData = $null
            if ($mode -eq 'caller') {
                $callerData = Join-Path $area 'caller-data'
                [void][IO.Directory]::CreateDirectory($callerData)
                [IO.File]::WriteAllText((Join-Path $callerData 'sentinel'), 'caller')
                [Environment]::SetEnvironmentVariable($dataKey, $callerData)
                Remove-Item -LiteralPath ('Env:' + $inputKey) -ErrorAction SilentlyContinue
            } else {
                Remove-Item -LiteralPath ('Env:' + $dataKey) -ErrorAction SilentlyContinue
                [Environment]::SetEnvironmentVariable($inputKey, '0')
            }
            $oldInput = [Environment]::GetEnvironmentVariable($inputKey)
            $observed = New-Object 'Collections.Generic.List[object]'
            try {
                & $body 6>$null
                if ($failLoader) { throw 'Template loader swallowed the synthetic error.' }
            } catch { if (-not $failLoader -or $_.Exception.Message -cne 'Synthetic template loader failure.') { throw } }
            if ($observed.Count -ne 1) { throw 'Expected exactly one template loader request.' }
            $actual = $observed[0]
            $dataOk = $dataOk -and $actual.Exists -and ($callerData -ceq [Environment]::GetEnvironmentVariable($dataKey))
            $inputOk = $inputOk -and $actual.NoInput -ceq '1' -and ($oldInput -ceq [Environment]::GetEnvironmentVariable($inputKey))
            if ($mode -eq 'caller') {
                $dataOk = $dataOk -and $actual.Data -ceq $callerData -and [IO.File]::ReadAllText((Join-Path $callerData 'sentinel')) -ceq 'caller'
            } else {
                $dataOk = $dataOk -and $null -ne $actual.Data -and [IO.Path]::GetDirectoryName($actual.Data) -ceq $area -and
                    $actual.Data -cne $runTemp -and [IO.Directory]::Exists($actual.Data) -eq $failLoader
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
        foreach ($pin in 'DATA_ROOT', 'NO_REAL_INPUT') {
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
