#requires -Version 5.1
<#
.SYNOPSIS
    Run the maintained checks for a landing.
.DESCRIPTION
    The release lead uses this tracked entry point for the next landing and adds future
    landing checks here. -JunctionPythonOnly selects the offline gate's Python checks.
    They are currently also the complete default landing set.
#>
[CmdletBinding()]
param([switch]$JunctionPythonOnly, [string]$PythonExecutable)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $PythonExecutable = [Environment]::GetEnvironmentVariable('TOOLBOX_PYTHON', 'Process')
    if ([string]::IsNullOrWhiteSpace($PythonExecutable)) { $PythonExecutable = 'python' }
}
$python = Get-Command -Name $PythonExecutable -CommandType Application -ErrorAction Stop | Select-Object -First 1
$driver = Join-Path $PSScriptRoot 'run_landing_python.py'
# Python captures each unit's native stdout and stderr separately. Windows PowerShell 5.1
# must also be able to report the driver's actual exit code if Python writes to stderr.
$savedPreference = $ErrorActionPreference
try {
    $ErrorActionPreference = 'Continue'
    $output = @(& $python.Source -I -B -X utf8 $driver 2>&1)
    $code = $LASTEXITCODE
} finally { $ErrorActionPreference = $savedPreference }
$lines = @($output | ForEach-Object { [string]$_ })
foreach ($line in $lines) { Write-Output $line }
if ($code -ne 0) { throw "run-landing-set: the junction-TEMP Python driver exited $code." }

$required = @(
    '^PASS LANDING_JUNCTION_TEMP_IDENTITY$',
    '^PASS test_fixture_key_supervisor\.py: [1-9][0-9]* tests, OK$',
    '^PASS run_agentbroker_fixture_key_mutations\.py --check: [1-9][0-9]* witnesses, 0 stale$',
    '^PASS run_agentbroker_hygiene_mutations\.py --check: [1-9][0-9]* witnesses, 0 stale$',
    '^PASS run_agentbroker_pin_diagnostic_mutations\.py --check: [1-9][0-9]* witnesses, 0 stale$',
    '^PASS test_pin_diagnostic_harness\.py: [1-9][0-9]* tests, OK; PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE$',
    '^PASS LANDING_JUNCTION_TEMP_CLEANUP$'
)
foreach ($pattern in $required) {
    if (@($lines -cmatch $pattern).Count -ne 1) { throw "run-landing-set: expected one receipt matching $pattern" }
}
Write-Output 'SUMMARY: run-landing-set passed 5 junction-TEMP Python checks; owned junction and backing removed.'
