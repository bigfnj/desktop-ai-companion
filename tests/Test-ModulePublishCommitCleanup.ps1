#requires -Version 5.1
# Exercise the real checker as a child so an exception in its finally must preserve the actual process verdict.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'ModuleCommitFixture.ps1')
$checker = Join-Path $PSScriptRoot 'Test-ModulePublishCommit.ps1'
$edition = (Get-Process -Id $PID).Path
$scratch = New-ModuleCommitFixture -Prefix 'dac-commit-cleanup-'
$parent = [IO.Path]::GetDirectoryName($scratch)
$failed = $true
try {
    if ($parent -ine (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts')) {
        throw 'MODULE_COMMIT_CLEANUP_ARTIFACTS: suite scratch must be in the test checkout artifacts directory.'
    }
    # Execute this suite's own cleanup call against one nested directory. Its generated repositories can also
    # have a sharing violation. Calling the helper directly here would miss a regression in the final caller.
    $topLevelTry = @($MyInvocation.MyCommand.ScriptBlock.Ast.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.TryStatementAst] -and $null -ne $_.Finally })
    if ($topLevelTry.Count -ne 1) { throw 'Expected one top-level cleanup finally in the suite.' }
    $completeSuite = [scriptblock]::Create('& ' + $topLevelTry[0].Finally.Extent.Text)
    & {
        param($scratch, $parent, $failed)
        [void][IO.Directory]::CreateDirectory($scratch)
        $held = [IO.File]::Open((Join-Path $scratch 'held'), 'CreateNew', 'Write', 'None')
        $retries = [ref]0
        function Start-Sleep([int]$Milliseconds) {
            $retries.Value++
            $held.Dispose()
            Microsoft.PowerShell.Utility\Start-Sleep -Milliseconds $Milliseconds
        }
        try {
            & $completeSuite
        } catch {
            throw ('MODULE_COMMIT_CLEANUP_SUITE_RETRY: the suite cleanup threw ' + $_.Exception.Message)
        } finally { $held.Dispose() }
        if ($retries.Value -lt 1 -or [IO.Directory]::Exists($scratch)) {
            throw 'MODULE_COMMIT_CLEANUP_SUITE_RETRY: expected a retry and physical removal.'
        }
    } (Join-Path $scratch ('dac-commit-cleanup-' + [guid]::NewGuid().ToString('N'))) $scratch $false
    $checks = 2
    # This publisher makes the checker's genuine first commit-path assertion fail without committing a fixture payload.
    $fakeRepo = Join-Path $scratch 'failed-publisher'
    $packaging = [IO.Directory]::CreateDirectory((Join-Path $fakeRepo 'packaging'))
    # Keep the real Git wrapper, including its 5.1 stderr handling, for setup and repository validation.
    $publisherFile = Join-Path (Split-Path -Parent $PSScriptRoot) 'packaging\New-ModulePublish.ps1'
    $publisherAst = [scriptblock]::Create([IO.File]::ReadAllText($publisherFile)).Ast
    $realGit = $publisherAst.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Invoke-Git' }, $true)
    [IO.File]::WriteAllText((Join-Path $packaging.FullName 'New-ModulePublish.ps1'), $realGit.Extent.Text + [Environment]::NewLine + @'
function Invoke-ModulePayloadCommit { return $false }
function Get-UncommittedPayloadPaths {}
'@)
    $worker = Join-Path $scratch 'run.ps1'
    [IO.File]::WriteAllText($worker, {
        param($CheckerPath, $Publisher, $PrivateTemp, $SuitePath, $Receipt, $Mode)
        $ErrorActionPreference = 'Stop'
        $env:TEMP = $PrivateTemp
        $env:TMP = $PrivateTemp
        $probe = @{ File = $null; Held = $null; Clock = $null }
        $result = @{ Warnings = @(); Summaries = @(); Error = ''; ReturnedFalse = $false; Elapsed = 0 }
        # Interpose only on the top-level repository's foreign.txt, at the first actual deletion.
        # All other calls, including cleanup of the checker's transient-lock fixture, use the real cmdlet.
        function Remove-Item {
            [CmdletBinding()] param([string]$LiteralPath, [switch]$Force)
            $directory = [IO.Path]::GetDirectoryName($LiteralPath)
            if ([IO.Path]::GetFileName($LiteralPath) -ceq 'foreign.txt' -and [IO.Path]::GetDirectoryName($directory) -ieq $SuitePath) {
                if (-not $probe.File) {
                    $probe.File = $LiteralPath
                    if ($Mode -ceq 'refuse') { throw 'synthetic non-sharing cleanup refusal' }
                    $probe.Held = [IO.File]::Open($LiteralPath, 'Open', 'Read', 'None')
                    $probe.Clock = [Diagnostics.Stopwatch]::StartNew()
                }
                if ($probe.Clock.ElapsedMilliseconds -gt 15000) { throw 'Persistent lock exceeded the fifteen-second test limit.' }
            }
            Microsoft.PowerShell.Management\Remove-Item @PSBoundParameters
        }
        try {
            . $CheckerPath -RepoRoot $Publisher -SuiteDirectoryName ([IO.Path]::GetFileName($SuitePath)) 3>&1 | ForEach-Object {
                if ($_ -is [Management.Automation.WarningRecord]) { $result.Warnings += $_.Message }
                elseif ($_ -cmatch '^SUMMARY:') { $result.Summaries += [string]$_ }
            }
            if ($probe.Clock) {
                $result.Elapsed = $probe.Clock.ElapsedMilliseconds
                # The handle stays open through child exit. Observe the helper's actual Boolean return too.
                $probe.Clock.Restart()
                $removed = Remove-ModuleCommitFixture ([IO.Path]::GetDirectoryName($probe.File)) $SuitePath
                $result.ReturnedFalse = $removed -is [bool] -and -not $removed
            }
        } catch {
            $result.Error = $_.Exception.Message
            throw
        } finally {
            if ($probe.Clock -and -not $result.Elapsed) { $result.Elapsed = $probe.Clock.ElapsedMilliseconds }
            $result.File = $probe.File
            [IO.File]::WriteAllText($Receipt, ($result | ConvertTo-Json -Compress))
        }
    }.ToString())
    foreach ($scenario in @('hold-green', 'hold-failed', 'refuse-failed', 'refuse-green')) {
        $privateTemp = [IO.Directory]::CreateDirectory((Join-Path $scratch $scenario)).FullName
        $receipt = Join-Path $scratch ($scenario + '.json')
        $green = $scenario.EndsWith('-green')
        $publisher = if ($green) { Split-Path -Parent $PSScriptRoot } else { $fakeRepo }
        $mode = if ($scenario.StartsWith('refuse-')) { 'refuse' } else { 'hold' }
        $previous = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $output = @(& $edition -NoProfile -ExecutionPolicy Bypass -File $worker $checker $publisher $privateTemp $scratch $receipt $mode 2>&1)
            $code = $LASTEXITCODE
        } finally { $ErrorActionPreference = $previous }
        if (-not [IO.File]::Exists($receipt)) { throw ('Cleanup fixture child did not report: ' + ($output -join ' ')) }
        $result = [IO.File]::ReadAllText($receipt) | ConvertFrom-Json
        $path = if ($result.File) { [IO.Path]::GetDirectoryName($result.File) } else { '' }
        $retained = $result.File -and [IO.Directory]::Exists($path) -and [IO.File]::Exists($result.File)
        if ($scenario -ceq 'refuse-green') {
            if (-not $retained -or $code -ne 1 -or $result.Error -cne 'synthetic non-sharing cleanup refusal' -or
                $result.Warnings.Count -ne 0 -or $result.Summaries.Count -ne 0) {
                throw ('MODULE_COMMIT_CLEANUP_GREEN_REFUSAL: exit ' + $code + ' ' + [IO.File]::ReadAllText($receipt))
            }
            Write-Output ('PASS ' + $scenario + ' exit=' + $code + ' warnings=0')
            $checks++
            continue
        }
        $reason = if ($mode -ceq 'hold') { "sharing violation persisted for $script:ModuleCommitRetrySeconds seconds" } else { 'synthetic non-sharing cleanup refusal' }
        $warning = 'MODULE_COMMIT_CLEANUP_FAILED: ' + $reason + '. Retained: ' + $path
        $reported = $result.Warnings.Count -eq 1 -and $result.Warnings[0] -ceq $warning
        $verdict = if ($green) {
            $code -eq 0 -and $result.Error -ceq '' -and $result.Summaries.Count -eq 1 -and
                $result.Summaries[0] -cmatch '^SUMMARY: Test-ModulePublishCommit passed [1-9][0-9]* checks\.$' -and $result.ReturnedFalse
        } else {
            $code -eq 1 -and $result.Error -clike 'MODULE_COMMIT_OWNS_PATHS:*' -and $result.Summaries.Count -eq 0
        }
        if ($mode -ceq 'hold') {
            if (-not $verdict) {
                throw ('MODULE_COMMIT_CLEANUP_PERSISTENT_VERDICT: ' + $scenario + ' exit ' + $code + ' ' + [IO.File]::ReadAllText($receipt))
            }
            # Keep this independent of the implementation constant. Allow three seconds for scheduler delay and
            # the last delete attempt. The worker watchdog is wider so an overlong bound reaches this verdict.
            if ($result.Elapsed -lt 2000 -or $result.Elapsed -gt 5000) {
                throw ('MODULE_COMMIT_CLEANUP_PERSISTENT_ELAPSED: ' + $scenario + ' took ' + $result.Elapsed + ' ms.')
            }
            if (-not ($retained -and $reported)) {
                throw ('MODULE_COMMIT_CLEANUP_PERSISTENT_EVIDENCE: retained=' + $retained + ' reported=' + $reported)
            }
        } elseif (-not ($retained -and $reported -and $verdict)) {
            throw ('MODULE_COMMIT_CLEANUP_ORIGINAL_FAILURE: retained=' + $retained + ' reported=' + $reported +
                ' verdict=' + $verdict + ' exit=' + $code + ' ' + [IO.File]::ReadAllText($receipt))
        }
        Write-Output ('PASS ' + $scenario + ' exit=' + $code + ' warnings=' + $result.Warnings.Count + ' cleanupMs=' + $result.Elapsed)
        $checks++
    }
    & (Join-Path $PSScriptRoot 'ModuleCommitGitCases.ps1') $scratch
    $checks++
    $failed = $false
} finally { Complete-ModuleCommitFixture $scratch $parent $failed -Prefix 'dac-commit-cleanup-' }
Write-Output "ModuleCommitCleanupChecks=$checks"
