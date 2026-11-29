#requires -Version 5.1
<#
.SYNOPSIS
    Report how much of a workflow job's timeout-minutes a CI run used, and warn well before the budget cancels a run.
.DESCRIPTION
    CI-1106-01: build.yml's job budget (then 30 minutes) was outgrown for two days before a run was cancelled at it, and
    nothing said the job had been creeping toward it (marathon-1106 DECISIONS 293). This reads the job's budget from the
    workflow file itself, so there is no second copy of the number to drift, and prints the share a run used. Past
    $WarnFraction of the budget it adds a workflow warning that names the job, its minutes and the line to change.

    -StartedUtc is the time build.yml's first step records in CI_JOB_STARTED_UTC. -SelfTest runs synthetic controls and
    reads the real workflow as a witness; CI runs it before the measurement, so a broken reader fails the step instead of
    reporting nothing.
.EXAMPLE
    pwsh -NoProfile -File tests/Measure-CiJobBudget.ps1 -SelfTest
#>
[CmdletBinding()]
param(
    [string]$Workflow = '',
    [string]$Job = 'build',
    [string]$StartedUtc = $env:CI_JOB_STARTED_UTC,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Here, not in the param block: Windows PowerShell 5.1 leaves $PSScriptRoot empty in parameter defaults.
if ([string]::IsNullOrEmpty($Workflow)) { $Workflow = Join-Path $PSScriptRoot '..\.github\workflows\build.yml' }
# Two thirds: the longest passing build job since the 90 minute budget (905c03b9) took 38.9 minutes (43%), so a warning at
# 60 minutes leaves room for normal runner variance and still arrives about 30 minutes before a cancellation.
$WarnFraction = 2.0 / 3.0

function Get-JobBudgetMinutes([string]$Text, [string]$Name) {
    # Only the job's own key, at the jobs map's indentation (two spaces), and only its job-level timeout-minutes (four);
    # a step's timeout-minutes sits deeper and another job's sits under that job's key.
    $lines = $Text -split '\r?\n'
    $inJob = $false
    foreach ($line in $lines) {
        if ($line -cmatch '^  ([A-Za-z0-9_-]+):\s*(#.*)?$') { $inJob = ($Matches[1] -ceq $Name); continue }
        if ($line -cmatch '^\S') { $inJob = $false; continue }
        if ($inJob -and $line -cmatch '^    timeout-minutes:\s*([0-9]+)\s*(#.*)?$') { return [int]$Matches[1] }
    }
    throw ('CI_BUDGET_UNREADABLE: no job-level timeout-minutes for job ' + $Name)
}

function Get-BudgetReport([datetime]$Started, [datetime]$Now, [int]$Budget, [string]$Name, [string]$WorkflowName) {
    $elapsed = ($Now - $Started).TotalMinutes
    $used = $elapsed / $Budget
    $line = 'CI_JOB_BUDGET job=' + $Name + ' elapsed_min=' + $elapsed.ToString('0.0', [Globalization.CultureInfo]::InvariantCulture) +
        ' budget_min=' + $Budget + ' used_pct=' + [int][Math]::Floor($used * 100) + ' warn_at_pct=' + [int][Math]::Floor($WarnFraction * 100)
    $warning = $null
    if ($used -ge $WarnFraction) {
        $warning = '::warning title=CI job budget::The ' + $Name + ' job used ' + $elapsed.ToString('0.0', [Globalization.CultureInfo]::InvariantCulture) +
            ' of its ' + $Budget + ' minutes (' + [int][Math]::Floor($used * 100) + '%). Raise timeout-minutes in ' + $WorkflowName +
            ' or split the job before a run is cancelled at the budget (CI-1106-01).'
    }
    return [pscustomobject]@{ Line = $line; Warning = $warning }
}

if ($SelfTest) {
    $checks = 0
    function Check([bool]$Condition, [string]$Label) {
        if (-not $Condition) { throw ('CI_BUDGET_SELFTEST_FAILED: ' + $Label) }
        $script:checks++
    }
    $synthetic = "jobs:`n  build:`n    name: Build`n    timeout-minutes: 90`n    steps:`n      - name: one`n        timeout-minutes: 5`n" +
        "  resource-soak:`n    timeout-minutes: 30 # manual`n    steps: []`n  unbudgeted:`n    steps:`n      - name: two`n        timeout-minutes: 7`n"
    Check ((Get-JobBudgetMinutes $synthetic 'build') -eq 90) 'CI_BUDGET_READS_THE_NAMED_JOB build'
    Check ((Get-JobBudgetMinutes $synthetic 'resource-soak') -eq 30) 'CI_BUDGET_READS_THE_NAMED_JOB resource-soak'
    $refused = ''
    try { $null = Get-JobBudgetMinutes $synthetic 'unbudgeted' } catch { $refused = $_.Exception.Message }
    Check ($refused -ceq 'CI_BUDGET_UNREADABLE: no job-level timeout-minutes for job unbudgeted') ('CI_BUDGET_REFUSES_A_JOB_WITHOUT_ONE ' + $refused)
    $start = [datetime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
    $under = Get-BudgetReport $start $start.AddMinutes(59) 90 'build' 'build.yml'
    Check ($null -eq $under.Warning -and $under.Line -ceq 'CI_JOB_BUDGET job=build elapsed_min=59.0 budget_min=90 used_pct=65 warn_at_pct=66') ('CI_BUDGET_QUIET_BELOW_THE_LINE ' + $under.Line)
    $over = Get-BudgetReport $start $start.AddMinutes(61) 90 'build' 'build.yml'
    Check ($null -ne $over.Warning -and $over.Warning.StartsWith('::warning title=CI job budget::The build job used 61.0 of its 90 minutes (67%).', [StringComparison]::Ordinal)) ('CI_BUDGET_WARNS_PAST_THE_LINE ' + $over.Warning)
    # WITNESS: the real workflow's job is found and carries a positive budget, so the synthetic reads are not passing on a
    # reader that only knows the synthetic text.
    $real = Get-JobBudgetMinutes ([IO.File]::ReadAllText($Workflow)) $Job
    Check ($real -gt 0) ('WITNESS the real ' + [IO.Path]::GetFileName($Workflow) + ' job ' + $Job + ' declares a budget: ' + $real)
    Write-Output ('CI_JOB_BUDGET_SELFTEST=PASS checks=' + $checks + ' real_budget_min=' + $real)
    return
}

if ([string]::IsNullOrWhiteSpace($StartedUtc)) { throw 'CI_BUDGET_NO_START: CI_JOB_STARTED_UTC is not set; build.yml''s first step records it.' }
$started = [datetime]::Parse($StartedUtc, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal)
$budget = Get-JobBudgetMinutes ([IO.File]::ReadAllText($Workflow)) $Job
$report = Get-BudgetReport $started ([datetime]::UtcNow) $budget $Job ('.github/workflows/' + [IO.Path]::GetFileName($Workflow))
Write-Output $report.Line
if ($null -ne $report.Warning) { Write-Output $report.Warning }
