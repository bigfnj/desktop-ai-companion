# Shared result grading. Importing this file starts no process and reads no product data.
function Invoke-CheckedHarnessScript([string]$Path, [string]$SummaryName) {
    $prefix = $SummaryName + '='
    $pattern = '\A' + [regex]::Escape($prefix) + '[1-9][0-9]*\z'
    $summaryCount = 0
    $positive = $false
    # Calling a script in-process can leave the previous native command's status untouched.
    $global:LASTEXITCODE = $null
    & $Path | ForEach-Object {
        if ($_ -is [string] -and $_.StartsWith($prefix, [StringComparison]::Ordinal)) {
            $summaryCount++
            $positive = $_ -cmatch $pattern
        }
        $_
    }
    $code = $global:LASTEXITCODE
    $name = [IO.Path]::GetFileName($Path)
    if ($null -eq $code) { throw "HarnessOutput.ps1: $name did not return an exit code." }
    if ($code -ne 0) { throw "HarnessOutput.ps1: $name returned exit $code." }
    if ($summaryCount -ne 1 -or -not $positive) {
        throw "HarnessOutput.ps1: $name did not report exactly one positive $SummaryName summary."
    }
}

function Assert-HarnessSummary([string[]]$Output, [string]$Name, [string]$Summary, [int]$Minimum) {
    $summaries = @($Output | Where-Object { "$_" -cmatch $Summary })
    if ($Minimum -lt 1 -or $summaries.Count -ne 1 -or
        @($Output | Where-Object { "$_" -cmatch '^(FAIL:|RESULT=FAIL|SKIP:)' }).Count -gt 0) {
        throw "HarnessOutput.ps1: $Name did not report one passing summary without failures/skips."
    }
    $count = [int]([regex]::Match([string]$summaries[0], $Summary).Groups[1].Value)
    if ($count -lt $Minimum) {
        throw "HarnessOutput.ps1: $Name assertion inventory fell below its recorded floor ($count < $Minimum)."
    }
    return $count
}

function Assert-AmendmentRollbackSummary([string[]]$Output) {
    if ($Output -cnotcontains 'PASS: AMENDMENT_ROLLBACK_RESUMES_ONCE_WITH_LINK') {
        throw 'HarnessOutput.ps1: released Worker rollback check did not observe linked delivery after re-upgrade.'
    }
    return Assert-HarnessSummary $Output 'Released Worker rollback' '^RESULT=PASS assertions=([1-9][0-9]*)$' 5
}

function Assert-WorkerExistingSuiteCount([string[]]$Output, $Expected) {
    if (($Expected -isnot [int] -and $Expected -isnot [long]) -or $Expected -lt 1) {
        throw 'HarnessOutput.ps1: agentbroker-pin-existing-counts.json must give Worker a positive integer.'
    }
    $markers = @($Output | Where-Object { $_ -clike 'WORKER_EXISTING_SUITE_ASSERTIONS*' })
    $expectedMarker = "WORKER_EXISTING_SUITE_ASSERTIONS=$Expected"
    if ($markers.Count -ne 1 -or $markers[0] -cne $expectedMarker) {
        $observed = if ($markers.Count) { $markers -join ', ' } else { '<missing>' }
        throw "HarnessOutput.ps1: agentbroker-pin-existing-counts.json expects exactly one $expectedMarker, observed $observed."
    }
}

function Get-ModuleAssertionCount([string[]]$Lines, [string]$Id, [int]$Minimum = 0) {
    # Host convention checks are deliberately excluded from the module's own evidence.
    $tag = '^\s*\[' + [regex]::Escape($Id) + '\]\s*'
    $verbose = @($Lines | Where-Object { "$_" -cmatch ($tag + 'PASS:') }).Count
    # ModuleConventionSelfTest prefixes the same detail lines in its marker and stdout.
    # Some modules publish each assertion; AgentBroker publishes its measured total instead.
    $pattern = $tag + '([0-9]+) checks passed\s*$'
    $summaries = @($Lines | Where-Object { "$_" -cmatch $pattern })
    if ($summaries.Count -gt 1) { throw "HarnessOutput.ps1: $Id reported multiple module assertion counters." }
    $count = $verbose
    if ($summaries.Count -eq 1) {
        $declared = 0
        if (-not [int]::TryParse([regex]::Match([string]$summaries[0], $pattern).Groups[1].Value, [ref]$declared) -or $declared -lt 1) {
            throw "HarnessOutput.ps1: $Id reported an invalid module assertion counter."
        }
        if ($verbose -ne 0 -and $verbose -ne $declared) {
            throw "HarnessOutput.ps1: $Id terse and verbose module assertion counts differ."
        }
        $count = $declared
    }
    if ($Minimum -lt 0 -or $count -lt $Minimum) {
        throw "HarnessOutput.ps1: $Id module assertion inventory fell below its recorded floor ($count < $Minimum)."
    }
    return $count
}

function Assert-CoreRegressionSummary([string[]]$Lines) {
    return Assert-HarnessSummary $Lines 'CoreTests' '^PASS: ([1-9][0-9]*) DesktopAICompanion core regression groups\.$' 149
}
