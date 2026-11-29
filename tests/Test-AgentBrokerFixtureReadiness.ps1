#requires -Version 7
<# Atomic and transient families pair helper contracts with the process fixture; persistent checks the real fixture and classifier. #>
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
$checks=0; $failure=$null; $ownedRoot=$null
$utf8=[Text.UTF8Encoding]::new($false,$true)
$known='READY_NOT_VISIBLE_UNTIL_CLOSED|READY_TRANSIENT_EPERM_RECOVERS|READY_PERSISTENT_CONSUMER_DIAGNOSTIC'
# One budget per node child (CI-1106-02). The check failed on master CI three times (build.yml 44741857618 attempts 1 and
# 2, 46181357207 attempt 1) with only the catch-all label about 10.6 s after it started and no helper witness, while 15 of
# the 16 passing attempts since 2026-11-11 ran the whole check in 4.1 to 5.9 s and one in 12.7 s. That the first child,
# the step's first node.exe start, outlived the old 10 s budget is an INFERENCE from that timing: the catch-all printed no
# child diagnostic. A wait that runs out now names its child and this budget, and READY_CHILD_MS records each child's
# lifetime, so the next failure says which and later runs measure the margin instead of guessing it.
$childBudgetMs=60000; $childMs=[Collections.Generic.List[string]]::new()
# A child that could not be stopped is recorded here and reported beside the failure, never instead of it: a throw from
# the teardown in a finally replaced the timeout that caused it (Codex's review of lane 1108-t, finding 3).
$childCleanup=[Collections.Generic.List[string]]::new()
function Assert-Readiness([bool]$Value,[string]$Label) { if (-not $Value) { throw ('READINESS_ASSERT:'+$Label) } }
function Wait-ReadinessChild($Process,[string]$Name) {
    if (-not $Process.WaitForExit($childBudgetMs)) { throw ('READY_CHILD_TIMEOUT '+$Name+' did not exit within '+$childBudgetMs+' ms') }
    $childMs.Add($Name+'='+[int]($Process.ExitTime-$Process.StartTime).TotalMilliseconds)
}
function Start-ReadinessChild([string]$Runner,[string]$Mode,[string]$Root) {
    $start=[Diagnostics.ProcessStartInfo]::new($node)
    $start.UseShellExecute=$false; $start.CreateNoWindow=$true; $start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    $start.StandardOutputEncoding=$utf8; $start.StandardErrorEncoding=$utf8
    foreach ($argument in @($Runner,$Mode,$Root)) { $start.ArgumentList.Add($argument) }
    $process=[Diagnostics.Process]::new(); $process.StartInfo=$start
    if (-not $process.Start()) { $process.Dispose(); throw 'READY_CHILD_START_FAILED' }
    return $process
}
function Stop-ReadinessChild($Process,[string]$Name) {
    if ($null -eq $Process) { return }
    try {
        if (-not $Process.HasExited) { $Process.Kill($true); [void]$Process.WaitForExit(5000) }
        if (-not $Process.HasExited) { $childCleanup.Add('READY_CHILD_CLEANUP_FAILED ' + $Name) }
    } catch { $childCleanup.Add('READY_CHILD_CLEANUP_FAILED ' + $Name + ' ' + $_.Exception.GetType().Name) }
    finally { $Process.Dispose() }
}
function Assert-ChildExit($Process,[string]$Errors,[int]$Expected,[string]$Name) {
    if ($Process.ExitCode -eq $Expected) { return }
    if ($Errors -cmatch ('\AFAIL: ('+$known+')\r?\n?\z')) { throw ('READINESS_ASSERT:'+$Matches[1]) }
    $reported=if ($Errors -cmatch '\AFAIL: (READY_[A-Z_]+)\r?\n?\z') { ' child='+$Matches[1] } else { '' }
    throw ('READY_CHILD_UNEXPECTED_EXIT '+$Name+' exit='+$Process.ExitCode+$reported)
}
try {
    . (Join-Path $PSScriptRoot 'AgentBrokerFixtureStartup.ps1')
    $node=@(Get-Command node.exe -CommandType Application -ErrorAction Stop)[0].Source
    $unit=Join-Path $PSScriptRoot 'agentbroker-fixture-ready.test.mjs'
    $integration=Join-Path $PSScriptRoot 'agentbroker-fixture-ready.integration.mjs'
    $helperWitness='READY_HELPER_SHA256='+((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'agentbroker-fixture-ready.mjs') -Algorithm SHA256).Hash.ToLowerInvariant())
    $fixtureWitness='READY_FIXTURE_SHA256='+((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'agentbroker-collaboration-process-fixture.mjs') -Algorithm SHA256).Hash.ToLowerInvariant())
    $workspace=[IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
    $ownedRoot=[IO.Path]::GetFullPath((Join-Path $workspace ('artifacts\fixture-readiness\'+[Guid]::NewGuid().ToString('N'))))
    if (-not $ownedRoot.StartsWith($workspace+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'READY_SCRATCH_SCOPE' }
    [void][IO.Directory]::CreateDirectory($ownedRoot)
    $process=$null
    try {
        $process=Start-ReadinessChild $unit '--baseline' $ownedRoot
        $out=$process.StandardOutput.ReadToEndAsync(); $err=$process.StandardError.ReadToEndAsync()
        Wait-ReadinessChild $process 'baseline'
        $text=$out.GetAwaiter().GetResult(); $errors=$err.GetAwaiter().GetResult()
        $lines=@($text -split '\r?\n' | Where-Object { $_.Length -gt 0 })
        if ($lines.Count -gt 0 -and $lines[0] -ceq $helperWitness) { Write-Output $helperWitness }
        Assert-ChildExit $process $errors 0 'baseline'
        Assert-Readiness ([string]::IsNullOrWhiteSpace($errors) -and $lines.Count -eq 4 -and
            $lines[0] -ceq $helperWitness -and $lines[1] -ceq 'PASS: READY_NOT_VISIBLE_UNTIL_CLOSED' -and
            $lines[2] -ceq 'PASS: READY_TRANSIENT_EPERM_RECOVERS' -and $lines[3] -ceq 'READY_NODE_SELFTEST=PASS checks=2') 'READY_NOT_VISIBLE_UNTIL_CLOSED'
    } finally { Stop-ReadinessChild $process 'baseline' }
    foreach ($case in @(@{mode='--atomic';label='READY_NOT_VISIBLE_UNTIL_CLOSED'},@{mode='--transient';label='READY_TRANSIENT_EPERM_RECOVERS'})) {
        $directory=Join-Path $ownedRoot $case.mode.Substring(2); [void][IO.Directory]::CreateDirectory($directory)
        $process=$null
        try {
            $process=Start-ReadinessChild $integration $case.mode $directory
            $out=$process.StandardOutput.ReadToEndAsync(); $err=$process.StandardError.ReadToEndAsync()
            Wait-ReadinessChild $process $case.mode.Substring(2)
            $text=$out.GetAwaiter().GetResult(); $errors=$err.GetAwaiter().GetResult()
            $lines=@($text -split '\r?\n' | Where-Object { $_.Length -gt 0 })
            if ($checks -eq 0 -and $lines.Count -gt 1 -and $lines[0] -ceq $helperWitness -and $lines[1] -ceq $fixtureWitness) { Write-Output $fixtureWitness }
            Assert-ChildExit $process $errors 0 $case.mode.Substring(2)
            Assert-Readiness ([string]::IsNullOrWhiteSpace($errors) -and $lines.Count -eq 3 -and
                $lines[0] -ceq $helperWitness -and $lines[1] -ceq $fixtureWitness -and $lines[2] -ceq ('PASS: '+$case.label)) $case.label
            Write-Output ('PASS: '+$case.label); $checks++
        } finally { Stop-ReadinessChild $process $case.mode.Substring(2) }
    }
    $persistent=Join-Path $ownedRoot 'persistent'; [void][IO.Directory]::CreateDirectory($persistent)
    $process=$null
    try {
        $process=Start-ReadinessChild $integration '--persistent' $persistent
        $out=$process.StandardOutput.ReadToEndAsync()
        Wait-ReadinessChild $process 'persistent'
        if ($process.ExitCode -ne 3) { Assert-ChildExit $process ($process.StandardError.ReadToEnd()) 3 'persistent' }
        $diagnostic=Get-AgentBrokerFixtureStartupFailure $process 'persistent'
        $lines=@($out.GetAwaiter().GetResult() -split '\r?\n' | Where-Object { $_.Length -gt 0 })
        Assert-Readiness ($diagnostic -ceq 'Fixture failed to start: persistent; exit=3; stderr=FIXTURE_READY_PUBLISH_FAILED EPERM' -and
            $lines.Count -eq 2 -and $lines[0] -ceq $helperWitness -and $lines[1] -ceq $fixtureWitness -and
            -not [IO.File]::Exists((Join-Path $persistent 'ready.json'))) 'READY_PERSISTENT_CONSUMER_DIAGNOSTIC'
        Write-Output ('READY_CONSUMER_SHA256='+(Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'AgentBrokerFixtureStartup.ps1') -Algorithm SHA256).Hash)
        Write-Output 'PASS: READY_PERSISTENT_CONSUMER_DIAGNOSTIC'; $checks++
    } finally { Stop-ReadinessChild $process 'persistent' }
} catch {
    # The script's own READY_* names pass through with their detail, so a timeout reads as one (CI-1106-02: the catch-all
    # turned READY_CHILD_TIMEOUT into READY_UNEXPECTED_EXECUTION). Anything else names its type and line, not its message.
    $message=$_.Exception.Message
    $failure=if ($message -cmatch ('\AREADINESS_ASSERT:('+$known+')\z')) { $Matches[1] }
        elseif ($message -cmatch '\AREADY_[A-Z_]+(?: [^\r\n]+)?\z') { $message }
        else { 'READY_UNEXPECTED_EXECUTION '+$_.Exception.GetType().FullName+' at line '+$_.InvocationInfo.ScriptLineNumber }
} finally {
    # A child that could not be stopped is named beside the failure that came before it (a timeout keeps its child and
    # budget), or alone when nothing else failed.
    if ($childCleanup.Count -gt 0) {
        $stopped=$childCleanup -join '; '
        $failure=if ($null -eq $failure) { $stopped } else { $failure+'; cleanup: '+$stopped }
    }
    try {
        if ($null -ne $ownedRoot) {
            if (-not $ownedRoot.StartsWith($workspace+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) { throw 'READY_CLEANUP_SCOPE' }
            if (Test-Path -LiteralPath $ownedRoot) { Remove-Item -LiteralPath $ownedRoot -Recurse -Force }
            if (Test-Path -LiteralPath $ownedRoot) { throw 'READY_SCRATCH_REMAINS' }
        }
    } catch {
        # A cleanup failure keeps its own name and never replaces the failure that came before it.
        $cleanup=if ($_.Exception.Message -cmatch '\AREADY_[A-Z_]+\z') { $_.Exception.Message } else { 'READY_CLEANUP_FAILED '+$_.Exception.GetType().FullName }
        $failure=if ($null -eq $failure) { $cleanup } else { $failure+'; cleanup: '+$cleanup }
    }
}
Write-Output ('READY_CHILD_MS '+($childMs -join ' ')+' budget='+$childBudgetMs)
if ($null -ne $failure) { [Console]::Error.WriteLine('FAIL: '+$failure); exit 1 }
Write-Output ('PASS: '+$checks+' fixture readiness checks; owned children and fixture files cleaned.')
