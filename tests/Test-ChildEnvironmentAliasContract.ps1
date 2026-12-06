#requires -Version 5.1
# Drive the real environment row/loop with independently controlled child and capability outputs.
$ErrorActionPreference = 'Stop'
$contractChecks = 0
function Read-TestAst([string]$File) {
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $File), [ref]$null, [ref]$errors)
    if ($errors.Count) { throw $errors[0].Message }
    return $ast
}
$runnerAst = Read-TestAst 'Invoke-OfflineScriptChecks.ps1'
$sourceTests = $PSScriptRoot
foreach ($functionName in 'Get-ChildEnvironmentAvailableAliases', 'Test-ChildEnvironmentSummary', 'Invoke-CheckedChild') {
    $definition = $runnerAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $functionName }, $true)
    . ([scriptblock]::Create($definition.Extent.Text.Replace('$PSScriptRoot', '$sourceTests')))
}
$row = $runnerAst.Find({ param($n) $n -is [Management.Automation.Language.HashtableAst] -and
    $n.Extent.Text -match "Name\s*=\s*'Test-SelfTestChildEnvironment\.ps1'" }, $true)
$powerShellChecks = @(& ([scriptblock]::Create($row.Extent.Text.Replace('$PSScriptRoot', '$sourceTests'))))
$loop = $runnerAst.Find({ param($n) $n -is [Management.Automation.Language.ForEachStatementAst] -and
    $n.Condition.Extent.Text -ceq '$powerShellChecks' }, $true)
$dispatch = [scriptblock]::Create($loop.Extent.Text)
$pwshPath = 'Write-EnvironmentFixture'
function Write-EnvironmentFixture {
    $global:LASTEXITCODE = 0
    if ($args[-1] -ceq (Join-Path $sourceTests 'Get-ChildEnvironmentAliasCapabilities.ps1')) {
        if ($Available -ceq 'unobserved') { $global:LASTEXITCODE = 9; return }
        "ChildEnvironmentAvailableAliases=$Available"
    } elseif ($args[-1] -ceq $powerShellChecks[0].Path) { $Lines }
    else { throw 'Wrong environment fixture child path.' }
}
function Assert-EnvironmentDispatch([string]$Case, [string[]]$Lines, [bool]$ShouldPass, [string]$Available) {
    $script:ran = 0
    $script:failures = [Collections.Generic.List[string]]::new()
    $signals = @(. $dispatch 6>$null 3>$null)
    $expectedSignal = 'OFFLINE-SUMMARY-MISSING:Test-SelfTestChildEnvironment.ps1'
    $valid = if ($ShouldPass) { $script:failures.Count -eq 0 -and $signals.Count -eq 0 }
             else { $script:failures.Count -eq 1 -and $signals.Count -eq 1 -and $signals[0] -ceq $expectedSignal }
    if ($script:ran -ne 1 -or -not $valid) { throw "Child environment dispatch summary contract failed: $Case." }
    $script:contractChecks++
}
$aliases = '8.3 directory alias', 'directory symbolic link', 'substituted drive'
$all = $aliases -join ','
for ($mask = 0; $mask -lt 8; $mask++) {
    $skipped = @(for ($i = 0; $i -lt $aliases.Count; $i++) { if ($mask -band (1 -shl $i)) { $aliases[$i] } })
    $ranNames = @($aliases | Where-Object { $_ -cnotin $skipped })
    $availableNames = if ($ranNames.Count) { $ranNames -join ',' } else { 'none' }
    $names = if ($skipped.Count) { $skipped -join ',' } else { 'none' }
    $reasons = @($skipped | ForEach-Object { "SKIP: ${_}: fixture capability unavailable." })
    $tail = "; UnconditionalChecks=19; RanAliases=$availableNames; SkippedAliases=$names"
    $floor = 22 - $skipped.Count
    Assert-EnvironmentDispatch "earned floor, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$floor$tail") $true $availableNames
    Assert-EnvironmentDispatch "additional unconditional check, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$($floor + 1)$($tail.Replace('UnconditionalChecks=19', 'UnconditionalChecks=20'))") $true $availableNames
    Assert-EnvironmentDispatch "unexplained surplus, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$($floor + 1)$tail") $false $availableNames
    Assert-EnvironmentDispatch "one missing check, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$($floor - 1)$tail") $false $availableNames
    if ($skipped.Count) {
        Assert-EnvironmentDispatch "available alias skipped, skips=$names" ($reasons + "SelfTestChildEnvironmentChecks=$floor$tail") $false $all
    }
}
$allReasons = @($aliases | ForEach-Object { "SKIP: ${_}: fixture capability unavailable." })
Assert-EnvironmentDispatch 'capability probe unavailable' ($allReasons + "SelfTestChildEnvironmentChecks=19; UnconditionalChecks=19; RanAliases=none; SkippedAliases=$all") $false 'unobserved'
$two = '8.3 directory alias,directory symbolic link'
$oneSkipped = "SelfTestChildEnvironmentChecks=21; UnconditionalChecks=19; RanAliases=$two; SkippedAliases=substituted drive"
$oneReason = 'SKIP: substituted drive: fixture capability unavailable.'
$healthy = "SelfTestChildEnvironmentChecks=22; UnconditionalChecks=19; RanAliases=$all; SkippedAliases=none"
Assert-EnvironmentDispatch 'historic unconditional floor' @("SelfTestChildEnvironmentChecks=21; UnconditionalChecks=18; RanAliases=$all; SkippedAliases=none") $false $all
Assert-EnvironmentDispatch 'unconditional count hides missing alias' @("SelfTestChildEnvironmentChecks=24; UnconditionalChecks=21; RanAliases=$two; SkippedAliases=none") $false $two
Assert-EnvironmentDispatch 'ran and skipped overlap' @($oneReason, "SelfTestChildEnvironmentChecks=22; UnconditionalChecks=19; RanAliases=$all; SkippedAliases=substituted drive") $false $all
Assert-EnvironmentDispatch 'reported run unavailable' @($healthy) $false $two
Assert-EnvironmentDispatch 'skip without its reason' @($oneSkipped) $false $two
Assert-EnvironmentDispatch 'empty reason in skip line' @('SKIP: substituted drive: ', $oneSkipped) $false $two
Assert-EnvironmentDispatch 'wrong reported alias' @('SKIP: directory symbolic link: unavailable.', $oneSkipped) $false $two
Assert-EnvironmentDispatch 'unknown alias' @('SKIP: other: unavailable.', "SelfTestChildEnvironmentChecks=21; UnconditionalChecks=19; RanAliases=$two; SkippedAliases=other") $false $two
Assert-EnvironmentDispatch 'duplicate alias' @($oneReason, $oneReason, "SelfTestChildEnvironmentChecks=21; UnconditionalChecks=19; RanAliases=$two; SkippedAliases=substituted drive,substituted drive") $false $two
Assert-EnvironmentDispatch 'ambiguous summary' @($oneReason, $oneSkipped, $oneSkipped) $false $two
Assert-EnvironmentDispatch 'valid plus malformed equals summary' @($healthy, 'SelfTestChildEnvironmentChecks=broken') $false $all
Assert-EnvironmentDispatch 'valid plus colon-delimited summary' @($healthy, 'SelfTestChildEnvironmentChecks:22') $false $all
Assert-EnvironmentDispatch 'valid plus bare summary stem' @($healthy, 'SelfTestChildEnvironmentChecks') $false $all
Assert-EnvironmentDispatch 'old one-check summary' @('SelfTestChildEnvironmentChecks=1') $false $all

$childAst = Read-TestAst 'Test-SelfTestChildEnvironment.ps1'
foreach ($name in 'Get-ChildEnvironmentShortAlias') {
    $definition = $childAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name }, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
# Use the actual child assignments with one observed alias and two unrelated core checks.
$checks = [ordered]@{'Observed substituted drive' = $true; 'core A' = $true; 'core B' = $true}
foreach ($variable in '$ranAliases', '$unconditional') {
    $assign = @($childAst.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -ceq $variable
    })
    if ($assign.Count -ne 1) { throw "Missing child's measured assignment for $variable." }
    . ([scriptblock]::Create($assign[0].Extent.Text))
}
if ($ranAliases.Count -ne 1 -or $ranAliases[0] -cne 'substituted drive') {
    throw 'Child environment contract: observed checks determine the ran alias list.'
}
if ($unconditional -ne 2) { throw 'Child environment contract: real unconditional check keys determine the core count.' }
$contractChecks += 2
# The full path is usable independently of 8.3 policy. The leaf alone cannot identify the fixture.
$folder = [pscustomobject]@{ ShortPath = $sourceTests; ShortName = [IO.Path]::GetFileName($sourceTests) }
if ((Get-ChildEnvironmentShortAlias $folder (Join-Path $sourceTests 'synthetic long name')) -cne $sourceTests) {
    throw 'Child environment contract: the 8.3 probe uses the full short directory path.'
}
$contractChecks++

. (Join-Path $sourceTests 'SelfTestChildEnvironment.ps1')
& {
    function Get-SelfTestDefaultDataRoots { $sourceTests }
    $marker = 'synthetic-marker'
    Push-Location -LiteralPath $sourceTests
    try {
        function New-Item { throw 'The contract attempted to create a fallback directory.' }
        $prior = $env:DESKTOP_AI_COMPANION_DATA_ROOT
        try {
            Remove-Item Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue
            $reason = ''
            try { $null = Enter-SelfTestChildEnvironment $marker 'synthetic-host.exe' } catch { $reason = $_.Exception.Message }
            if (-not $reason.StartsWith("Marker directory '$marker' would place private child data inside", [StringComparison]::Ordinal)) {
                throw 'Child environment contract: a protected fallback identifies the caller-relative marker.'
            }
            $script:contractChecks++
            function Test-SelfTestDataRoot { return $false }
            $reason = ''
            try { $null = Enter-SelfTestChildEnvironment $marker 'synthetic-host.exe' } catch { $reason = $_.Exception.Message }
            if ($reason -cne "Marker directory '$marker' did not yield a valid private child data root.") {
                throw 'Child environment contract: a false validator result refuses fallback creation.'
            }
            $script:contractChecks++
        } finally {
            if ($null -eq $prior) { Remove-Item Env:\DESKTOP_AI_COMPANION_DATA_ROOT -ErrorAction SilentlyContinue }
            else { $env:DESKTOP_AI_COMPANION_DATA_ROOT = $prior }
        }
    } finally { Pop-Location }
}
Write-Output "ChildEnvironmentAliasContractChecks=$contractChecks"
exit 0
