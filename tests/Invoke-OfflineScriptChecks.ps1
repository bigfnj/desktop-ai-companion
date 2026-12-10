#requires -Version 5
<#
.SYNOPSIS
    Run script checks with no product build, install, elevation, external network requests or real input.
    AgentBroker readiness opens loopback fixture listeners without sending requests. Collect every
    failure: the installer's fake-caller, path-safety, checker-timeout and log-observation checks, the tray icon record
    cleanup check, the public-commit privacy self-test, mutation-tooling self-tests, AgentBroker readiness/provenance checks,
    and the Shimeji parity comparer and pack generator self-tests.

.DESCRIPTION
    N-installer-tests-02 (lane feature/followups, 2026-10-29). These five ran only by hand, so the reparse-tag,
    rollback-evidence and privacy-matcher checks added by lane installer-tests guarded nothing. ONE runner, called by
    tests\run-gate.ps1 and by .github\workflows\build.yml's "Validate native installer shutdown" step, so the gate and
    CI cannot list different checks: Invoke-SelfTests.ps1 is shared the same way because two hand-kept copies drifted.

    Measured 2026-10-29 under Windows PowerShell 5.1 and PowerShell 7, each in a fresh process: 0.6 to 4.3 s apiece.
    What each leaves behind is an evidence folder under build\ (gitignored). Along the way they create and remove a
    junction under build\ and a sentinel folder under artifacts\, start one hidden synthetic PowerShell child that the
    timeout check kills after 2.5 s, create and remove a synthetic git repository under build\privacy-selftest\, and
    read the Desktop and local application data folder PATHS without opening anything in them. Test-TrayIconRecords.ps1
    (added 2026-11-02) creates and removes a scratch key under HKCU\Software and never opens the real tray records.
    On Windows, run_mutation_capture_checks.py also creates and removes its own real HKCU\Software key named
    DesktopAICompanion-MutationFixture-<guid> and private children. Its runner account needs permission to create
    scratch keys there and use Windows registry transactions for the owned-empty-key check. No
    MSI is executed and no native binary is built or launched. The mutation TEMP-budget test compiles the existing
    small C# fixture method with Add-Type; mutation restoration tests use disposable sources and fake builds.

    AgentBroker provenance checks read a fixed public source/ZIP fixture from local Git history and run current
    provenance APIs plus an in-memory metadata reader against owned copies. They require PowerShell 7 and the
    recorded baseline commit locally, attempt no fetch, and perform no SDK build, install or payload execution.

    Invoke-CheckedChild requires a zero exit code and the expected summary from the AgentFlow and diagnostics
    pattern checks, installer-shutdown and tolerant-note self-tests, and the shard controller's self-test,
    remainder and TEMP-budget checks. The TEMP-budget check creates and removes synthetic folders under TEMP.
    The MSI API logging probe's facade and orchestration suites use in-memory fakes in PowerShell 7 children.
    Each suite provides its own required summary.

    The bundled fortune corpus joined the same day (N-audit-1106-137): src\Fortunes\build-corpus.sh --check, run in
    Git Bash located from git itself and judged by its exit code; it writes only a staging folder beside the corpus,
    which it removes.

    The four installer checks signal failure by throwing, so they run in this process inside a try/catch. The privacy
    self-test requires PowerShell 7. Its pwsh child must exit zero and print the public privacy self-test summary
    with a positive case count. The runner reports a missing pwsh as a failure. Every check runs
    whatever the one before it did, and the failures are thrown together at the end, which fails a CI step and is
    collected by the gate like its other .ps1 steps. The parity comparer runs through Python and must both exit zero
    and print its exact SELF-TEST PASS line. The synthetic pack generator also runs its self-test and must exit zero
    with exactly one MAKE-PACKS SELF-TEST PASS line. The selected Python must have Pillow; absence is a failure,
    never an install or a skip. -ParityOnly runs these two checks alone, so the same runner can be checked without the
    installer fixtures. -PythonExecutable (alias -PythonPath) selects the interpreter explicitly; otherwise
    TOOLBOX_PYTHON, then python on PATH, is used, and one older than 3.10 counts as none.

.EXAMPLE
    .\tests\Invoke-OfflineScriptChecks.ps1
#>
[CmdletBinding()]
param([switch]$ParityOnly, [Alias('PythonPath')][string]$PythonExecutable = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# WINDOWS POWERSHELL GETS ITS OWN MODULE PATH (N-tools-offline-checks-under-51-01). Started as powershell.exe from a pwsh 7
# parent, this runner inherited pwsh's PSModulePath with the PowerShell 7 module folders first, and the 5.1 engine then
# autoloaded Get-FileHash from the 7-only Microsoft.PowerShell.Utility manifest it cannot run: Test-InstallerPathSafety.ps1
# failed on "Get-FileHash is not recognized", and Test-InstallerMsiLogObservation.ps1's no-target fake caller with it, on a
# clean tree (2026-11-28). Under the Desktop edition this process keeps only the WindowsPowerShell entries it inherited
# plus the two system defaults (the block tests/runtime-hardening-selftest.ps1 and tests/run-gate.ps1 run), so its
# in-process checks and every child it starts get that path. Under pwsh the process path is left alone, and the Python
# children (test_shimeji_parity_scripts.py starts this runner again in Windows PowerShell) are handed the Windows
# PowerShell path for their run. Either way the run says which path its Windows PowerShell children get, and the
# caller's value is put back on every exit (the trap for a failing run, the last line for a passing one).
function Get-WindowsPowerShellModulePath([string]$Inherited) {
    $kept = @(($Inherited -split ';') | Where-Object { $_ -and $_ -match '(?i)windowspowershell' })
    foreach ($default in @((Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules'),
                           (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules'))) {
        if (-not @($kept | Where-Object { $_ -ieq $default }).Count) { $kept += $default }
    }
    return ($kept -join ';')
}
$originalModulePath = $env:PSModulePath
$windowsModulePath = Get-WindowsPowerShellModulePath $originalModulePath
$inheritedModuleEntries = @(([string]$originalModulePath -split ';') | Where-Object { $_ })
$droppedModuleEntries = @($inheritedModuleEntries | Where-Object { $_ -notmatch '(?i)windowspowershell' })
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    $env:PSModulePath = $windowsModulePath
    Write-Host ('PSModulePath: Windows PowerShell ' + $PSVersionTable.PSVersion + ' runner; this process and its children use ' +
        'the Windows PowerShell default module path (' + $droppedModuleEntries.Count + ' inherited non-Windows PowerShell entries dropped)')
}
else {
    Write-Host ('PSModulePath: PowerShell ' + $PSVersionTable.PSVersion + ' runner; its Python children, which start Windows ' +
        'PowerShell, get the Windows PowerShell default module path (' + $droppedModuleEntries.Count + ' inherited entries left out)')
}
trap { $env:PSModulePath = $originalModulePath; break }

$failures = New-Object 'Collections.Generic.List[string]'
$ran = 0

$pwsh = @(Get-Command -Name 'pwsh' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
function Get-ChildEnvironmentAvailableAliases {
    # Match the child edition and token. Probe a separate directory on its TEMP volume.
    $probe = Join-Path $PSScriptRoot 'Get-ChildEnvironmentAliasCapabilities.ps1'
    try { $observation = @(& $pwshPath -NoProfile -ExecutionPolicy Bypass -File $probe) }
    catch { Write-Warning 'The independent child environment capability probe could not start.'; return $null }
    if ($LASTEXITCODE -ne 0 -or $observation.Count -ne 1 -or $observation[0] -cnotmatch '^ChildEnvironmentAvailableAliases=(.+)$') {
        Write-Warning 'The independent child environment capability probe did not report one observation.'
        return $null
    }
    return $Matches[1]
}
function Test-ChildEnvironmentSummary([string[]]$Lines) {
    $summaries = @($Lines -clike 'SelfTestChildEnvironmentChecks*')
    if ($summaries.Count -ne 1 -or $summaries[0] -cnotmatch '^SelfTestChildEnvironmentChecks=(?<count>[1-9][0-9]*); UnconditionalChecks=(?<core>[0-9]+); RanAliases=(?<ran>[^;]+); SkippedAliases=(?<skipped>[^;]+)$') { return $false }
    $ranChecks = 0
    if (-not [int]::TryParse($Matches['count'], [ref]$ranChecks)) { return $false }
    $unconditionalChecks = 0
    if (-not [int]::TryParse($Matches['core'], [ref]$unconditionalChecks) -or $unconditionalChecks -lt 19) { return $false }
    $reportedRan = $Matches['ran']
    $reportedSkipped = $Matches['skipped']
    $observed = [Collections.Generic.List[string]]::new()
    foreach ($line in @($Lines -clike 'SKIP:*')) {
        if ($line -cnotmatch '^SKIP: (?<alias>8\.3 directory alias|directory symbolic link|substituted drive): \S.*$') { return $false }
        $alias = $Matches['alias']
        if ($observed.Contains($alias)) { return $false }
        $observed.Add($alias)
    }
    $expectedSkipped = if ($observed.Count) { $observed -join ',' } else { 'none' }
    $active = @('8.3 directory alias', 'directory symbolic link', 'substituted drive' | Where-Object { -not $observed.Contains($_) })
    $expectedRan = if ($active.Count) { $active -join ',' } else { 'none' }
    if ($reportedSkipped -cne $expectedSkipped -or $reportedRan -cne $expectedRan -or $ranChecks -ne ($unconditionalChecks + $active.Count)) { return $false }
    return $reportedRan -ceq (Get-ChildEnvironmentAvailableAliases)
}

function Invoke-CheckedChild([string]$Name, [string]$Executable, [string[]]$Arguments, $Summary) {
    Write-Host "=== $Name"
    $script:ran++
    if ([string]::IsNullOrWhiteSpace($Executable)) {
        $script:failures.Add($Name + ': required interpreter unavailable; did not run')
        return
    }
    $childExit = $null
    $output = @()
    $savedPreference = $ErrorActionPreference
    # Native stderr is nonterminating here on Windows PowerShell too, so its exit code remains available.
    $ErrorActionPreference = 'Continue'
    try {
        $output = @(& $Executable @Arguments)
        $childExit = $LASTEXITCODE
    }
    catch { $script:failures.Add($Name + ': could not start: ' + $_.Exception.GetType().Name) }
    finally { $ErrorActionPreference = $savedPreference }
    foreach ($line in $output) { Write-Host "$line" }
    if ($null -eq $childExit -or $childExit -ne 0) { $script:failures.Add("$Name (exit $childExit)") }
    else {
        $passed = if ($Summary -is [scriptblock]) { & $Summary $output }
                  else {
                      # Count every summary for this child, including a malformed or failing sibling.
                      $candidates = @($output -match $Summary[0])
                      $candidates.Count -eq 1 -and $candidates[0] -match $Summary[1]
                  }
        if (-not $passed) {
            # A short plain discriminator survives either shell's formatted exception wrapping.
            Write-Output ('OFFLINE-SUMMARY-MISSING:' + $Name)
            $script:failures.Add($Name + ': missing or ambiguous passing summary; did not prove the check ran')
        }
    }
}

$pwshPath = if ($null -eq $pwsh) { '' } else { $pwsh.Source }
if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $PythonExecutable = [Environment]::GetEnvironmentVariable('TOOLBOX_PYTHON', 'Process')
    if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
        $python = @(Get-Command -Name 'python' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
        $PythonExecutable = if ($null -eq $python) { '' } else { $python.Source }
    }
}
if (-not [string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $savedPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $PythonExecutable -B -c 'import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)'
        if ($LASTEXITCODE -ne 0) { $PythonExecutable = '' }
    }
    catch { $PythonExecutable = '' }
    finally { $ErrorActionPreference = $savedPreference }
}

if (-not $ParityOnly) {
foreach ($name in @('Test-InstallerMsiCallerSafety.ps1', 'Test-InstallerNativeCheckTimeout.ps1',
                    'Test-InstallerPathSafety.ps1', 'Test-InstallerMsiLogObservation.ps1', 'Test-TrayIconRecords.ps1')) {
    Write-Host "=== $name"
    $ran++
    # Its result lines (the JSON verdict and the Evidence= folder) are shown, not returned: this runner's own output is
    # its verdict alone.
    try { & (Join-Path $PSScriptRoot $name) | ForEach-Object { Write-Host "$_" } }
    catch { $failures.Add($name + ': ' + $_.Exception.Message) }
}

# The bundled fortune corpus against its declared inputs (N-audit-1106-137). build-corpus.sh --check rebuilds
# src\Fortunes\fortunes.txt in a staging folder beside it and compares byte for byte, so a change to packs\dadjokes.txt
# or src\Fortunes\sources\ that nobody reassembled fails here instead of shipping a corpus that disagrees with its
# inputs. Until this leg nothing ran it: the script's header said "in CI" and no gate, workflow or test called it.
# Measured 2026-11-07 on this repository: 0.7 s. Git Bash is located from git itself (git --exec-path is
# <Git>\<mingw64|ucrt64>\libexec\git-core, and bash.exe sits in <Git>\bin), never as a bare "bash": from PowerShell
# that name can resolve to System32's WSL launcher, which runs a different distribution's shell or none at all. The
# script path goes over in forward slashes because the script finds its own folder with dirname, which splits on "/"
# only. A missing Git Bash is a FAILURE that says so, never a skip; judged by the EXIT CODE, with Continue for the call
# as for the children below (RA-346).
Write-Host '=== src\Fortunes\build-corpus.sh --check (in Git Bash)'
$ran++
$gitBash = $null
$git = @(Get-Command -Name 'git' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
if ($null -ne $git) {
    $savedPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $gitExecPath = [string](@(& $git.Source --exec-path 2>$null) | Select-Object -First 1)
        if ($LASTEXITCODE -eq 0 -and $gitExecPath.Trim()) {
            $gitRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $gitExecPath.Trim()))
            $bashCandidate = Join-Path $gitRoot 'bin\bash.exe'
            if (Test-Path -LiteralPath $bashCandidate -PathType Leaf) { $gitBash = $bashCandidate }
        }
    }
    catch { $gitBash = $null }
    finally { $ErrorActionPreference = $savedPreference }
}
if ($null -eq $gitBash) {
    $failures.Add('build-corpus.sh --check: it needs Git Bash (bin\bash.exe in the Git install that git --exec-path names), and none was found, so it did not run')
}
else {
    $corpusScript = (Join-Path $PSScriptRoot '..\src\Fortunes\build-corpus.sh')
    $corpusScript = [IO.Path]::GetFullPath($corpusScript).Replace('\', '/')
    $corpusExit = $null
    $savedPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $gitBash $corpusScript --check 2>&1 | ForEach-Object { Write-Host "$_" }
        $corpusExit = $LASTEXITCODE
    }
    catch { $failures.Add('build-corpus.sh --check could not be started: ' + $_.Exception.Message) }
    finally { $ErrorActionPreference = $savedPreference }
    if ($null -ne $corpusExit -and $corpusExit -ne 0) {
        $failures.Add("build-corpus.sh --check (exit $corpusExit): src\Fortunes\fortunes.txt failed its check against its declared inputs (its lines above say why)")
    }
}
}

Write-Host '=== Shimeji parity comparer --self-test'
$ran++
if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $failures.Add('Shimeji parity comparer self-test: Python was not found, so it did not run')
}
else {
    $parityExit = $null
    $parityOutput = @()
    $savedPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $parityOutput = @(& $PythonExecutable -B (Join-Path $PSScriptRoot '..\tools\ShimejiParity\comparer\compare.py') --self-test 2>&1)
        $parityExit = $LASTEXITCODE
        foreach ($line in $parityOutput) { Write-Host "$line" }
    }
    catch { $failures.Add('Shimeji parity comparer self-test could not be started: ' + $_.Exception.Message) }
    finally { $ErrorActionPreference = $savedPreference }
    # A stale or unrelated PASS line cannot hide a failing child; a zero exit with no self-test witness cannot
    # silently turn this gate into a no-op (N-audit-1106-273). Require both independently.
    if ($null -ne $parityExit) {
        if ($parityExit -ne 0) { $failures.Add("Shimeji parity comparer self-test failed (exit $parityExit)") }
        if (@($parityOutput | Where-Object { [string]$_ -ceq 'SELF-TEST PASS' }).Count -ne 1) {
            $failures.Add('Shimeji parity comparer self-test did not print exactly one SELF-TEST PASS line')
        }
    }
}

Write-Host '=== Shimeji parity pack generator --self-test'
$ran++
if ([string]::IsNullOrWhiteSpace($PythonExecutable)) {
    $failures.Add('Shimeji parity pack generator self-test: Python was not found, so it did not run')
}
else {
    $generatorExit = $null
    $generatorOutput = @()
    $savedPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $pillowOutput = @(& $PythonExecutable -B -c 'from PIL import Image, ImageDraw' 2>&1)
        $pillowExit = $LASTEXITCODE
        if ($pillowExit -ne 0) {
            foreach ($line in $pillowOutput) { Write-Host "$line" }
            $failures.Add('Shimeji parity pack generator self-test needs Pillow in the selected Python; it did not run. Select an interpreter with Pillow using -PythonPath.')
        }
        else {
            $generatorOutput = @(& $PythonExecutable -B (Join-Path $PSScriptRoot '..\tools\ShimejiParity\scenarios\make_packs.py') --self-test 2>&1)
            $generatorExit = $LASTEXITCODE
            foreach ($line in $generatorOutput) { Write-Host "$line" }
        }
    }
    catch { $failures.Add('Shimeji parity pack generator self-test could not be started: ' + $_.Exception.Message) }
    finally { $ErrorActionPreference = $savedPreference }
    if ($null -ne $generatorExit) {
        if ($generatorExit -ne 0) { $failures.Add("Shimeji parity pack generator self-test failed (exit $generatorExit)") }
        if (@($generatorOutput | Where-Object { [string]$_ -ceq 'MAKE-PACKS SELF-TEST PASS' }).Count -ne 1) {
            $failures.Add('Shimeji parity pack generator self-test did not print exactly one MAKE-PACKS SELF-TEST PASS line')
        }
    }
}

# The mutation harnesses check their anchors and run synthetic self-tests. Each child must
# return success and emit exactly one passing summary. The two MSI logging suites use PowerShell 7.
# Not under -ParityOnly, which runs the two parity checks alone (N-bd-w5-contracts-1-01). This block was added below the
# parity checks, outside the -not $ParityOnly block above, so -ParityOnly ran it too and crashed under StrictMode on the
# $pwsh that only that block assigns. tests\test_shimeji_parity_scripts.py's OFFLINE_RUNNER_WITNESS runs -ParityOnly and
# fails on either half.
if (-not $ParityOnly) {
$powerShellChecks = @(
    @{ Name = 'Test-AgentBrokerReleaseProvenanceRules.ps1'; Path = (Join-Path $PSScriptRoot 'Test-AgentBrokerReleaseProvenanceRules.ps1'); Args = @(); Summary = @('^PROVENANCE_RULES\b', '^PROVENANCE_RULES=61 checks passed; no SDK build; owned fixture removed$') },
    @{ Name = 'Test-AgentBrokerReleaseTestRules.ps1'; Path = (Join-Path $PSScriptRoot 'Test-AgentBrokerReleaseTestRules.ps1'); Args = @(); Summary = @('^AgentBroker release test rules', '^AgentBroker release test rules: 3 passed\.$') },
    @{ Name = 'Test-AgentBrokerFixtureReadiness.ps1'; Path = (Join-Path $PSScriptRoot 'Test-AgentBrokerFixtureReadiness.ps1'); Args = @(); Summary = @('^(?:PASS|FAIL):\s+\S+\s+fixture readiness checks\b', '^PASS: 3 fixture readiness checks; owned children and fixture files cleaned\.$') },
    @{ Name = 'Test-ModulePublishCommit.ps1'; Path = (Join-Path $PSScriptRoot 'Test-ModulePublishCommit.ps1'); Args = @(); Summary = @('^SUMMARY:', '^SUMMARY: Test-ModulePublishCommit passed [1-9][0-9]* checks\.$') },
    @{ Name = 'Test-ModulePublishCommitCleanup.ps1'; Path = (Join-Path $PSScriptRoot 'Test-ModulePublishCommitCleanup.ps1'); Args = @(); Summary = @('^ModuleCommitCleanupChecks\b', '^ModuleCommitCleanupChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-BuildSdkPin.ps1'; Path = (Join-Path $PSScriptRoot 'Test-BuildSdkPin.ps1'); Args = @(); Summary = @('^BuildSdkPinChecks\b', '^BuildSdkPinChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-ReleasePublicationRules.ps1'; Path = (Join-Path $PSScriptRoot 'Test-ReleasePublicationRules.ps1'); Args = @('-CheckMutations'); Summary = @('^ReleasePublicationMutations\b', '^ReleasePublicationMutations=drop-create-draft,publish-before-upload,allow-synthetic-side-branch,omit-ancestry-step,drop-current-tag-exclusion,accept-moved-tag,omit-final-tag-check$') },
    @{ Name = 'Test-ReleaseNotesRefresh.ps1'; Path = (Join-Path $PSScriptRoot 'Test-ReleaseNotesRefresh.ps1'); Args = @(); Summary = @('^ReleaseNotesChecks\b', '^ReleaseNotesChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-CatalogDeadChild.ps1'; Path = (Join-Path $PSScriptRoot 'Test-CatalogDeadChild.ps1'); Args = @(); Summary = @('^SUMMARY:', '^SUMMARY: Test-CatalogDeadChild passed [1-9][0-9]* checks; owned children disposed\.$') },
    @{ Name = 'Test-GrantClaudeLocalMcpReadiness.ps1'; Path = (Join-Path $PSScriptRoot 'Test-GrantClaudeLocalMcpReadiness.ps1'); Args = @(); Summary = @('^SUMMARY:', '^SUMMARY: Test-GrantClaudeLocalMcpReadiness passed [1-9][0-9]* checks; no live policy, CLI or settings access\.$') },
    @{ Name = 'Refresh-AgentBrokerStatus.ps1'; Path = (Join-Path $PSScriptRoot '..\tools\agentbroker\Refresh-AgentBrokerStatus.ps1'); Args = @('-SelfTest'); Summary = @('^\{"SelfTestPassed"', '^\{"SelfTestPassed":true,"Checks":[1-9][0-9]*\}$') },
    @{ Name = 'Test-LocalAgentBrokerHealth.ps1'; Path = (Join-Path $PSScriptRoot '..\tools\agentbroker\Test-LocalAgentBrokerHealth.ps1'); Args = @('-SelfTest'); Summary = @('^PublicMetadataChecks\b', '^PublicMetadataChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-CompletedWorkerBinaryCleanup.ps1'; Path = (Join-Path $PSScriptRoot 'Test-CompletedWorkerBinaryCleanup.ps1'); Args = @(); Summary = @('^\s*"Result"', '^\s*"Result":\s*"PASS",?$') },
    @{ Name = 'Test-BacklogCriteriaSources.ps1'; Path = (Join-Path $PSScriptRoot 'Test-BacklogCriteriaSources.ps1'); Args = @(); Summary = @('^CriteriaSourceChecks\b', '^CriteriaSourceChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-CodexEditorProbePreparation.ps1'; Path = (Join-Path $PSScriptRoot 'Test-CodexEditorProbePreparation.ps1'); Args = @(); Summary = @('^(?:PASS|FAIL):\s+\S+\s+preparation checks\b', '^PASS: [1-9][0-9]* preparation checks; no GUI launched\.$') },
    @{ Name = 'Test-OwnedTestTree.ps1'; Path = (Join-Path $PSScriptRoot 'Test-OwnedTestTree.ps1'); Args = @(); Summary = @('^OwnedTreeChecks\b', '^OwnedTreeChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-GateDispatchContracts.ps1'; Path = (Join-Path $PSScriptRoot 'Test-GateDispatchContracts.ps1'); Args = @(); Summary = @('^GateDispatchChecks\b', '^GateDispatchChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-HostSelfTestAssertionFloors.ps1'; Path = (Join-Path $PSScriptRoot 'Test-HostSelfTestAssertionFloors.ps1'); Args = @(); Summary = @('^HostMarkerChecks\b', '^HostMarkerChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-StandaloneHarnessEnvironment.ps1'; Path = (Join-Path $PSScriptRoot 'Test-StandaloneHarnessEnvironment.ps1'); Args = @(); Summary = @('^StandaloneHarnessEnvironmentChecks\b', '^StandaloneHarnessEnvironmentChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-SelfTestChildEnvironment.ps1'; Path = (Join-Path $PSScriptRoot 'Test-SelfTestChildEnvironment.ps1'); Args = @(); Summary = ${function:Test-ChildEnvironmentSummary} },
    @{ Name = 'Test-HarnessOutputContracts.ps1'; Path = (Join-Path $PSScriptRoot 'Test-HarnessOutputContracts.ps1'); Args = @(); Summary = @('^HarnessOutputChecks\b', '^HarnessOutputChecks=[1-9][0-9]*$') },
    @{ Name = 'Install-LocalAgentBroker.ps1'; Path = (Join-Path $PSScriptRoot '..\tools\agentbroker\Install-LocalAgentBroker.ps1'); Args = @('-SelfTest'); Summary = @('^PathPolicyChecks\b', '^PathPolicyChecks=[1-9][0-9]*$') },
    @{ Name = 'Grant-ClaudeLocalMcpAllowance.ps1'; Path = (Join-Path $PSScriptRoot '..\tools\agentbroker\Grant-ClaudeLocalMcpAllowance.ps1'); Args = @('-SelfTest'); Summary = @('^\{"SelfTestPassed"', '^\{"SelfTestPassed":true,"Checks":[1-9][0-9]*,"LiveSettingsReadOrChanged":false,"FixtureCleaned":true\}$') },
    @{ Name = 'Inspect-ClaudeMcpPolicy.ps1'; Path = (Join-Path $PSScriptRoot '..\tools\agentbroker\Inspect-ClaudeMcpPolicy.ps1'); Args = @('-SelfTest'); Summary = @('^\{"SelfTestPassed"', '^\{"SelfTestPassed":true,"Checks":[1-9][0-9]*,"LivePolicyRead":false\}$') },
    @{ Name = 'Test-PublicCommitPrivacy.ps1'; Path = (Join-Path $PSScriptRoot 'Test-PublicCommitPrivacy.ps1'); Args = @('-SelfTest'); Summary = @('^Public privacy self-test', '^Public privacy self-test passed: [1-9][0-9]* cases ') },
    @{ Name = 'Inspect-CodexMcpExposure.ps1'; Path = (Join-Path $PSScriptRoot '..\tools\agentbroker\Inspect-CodexMcpExposure.ps1'); Args = @('-SelfTest'); Summary = @('^(?:PASS|FAIL):\s+\S+\s+exposure classification controls\b', '^PASS: [1-9][0-9]* exposure classification controls; no client or endpoint invoked\.$') },
    @{ Name = 'Invoke-MutationShards.ps1'; Path = (Join-Path $PSScriptRoot '..\tools\agentbroker\Invoke-MutationShards.ps1'); Args = @('-SelfTest'); Summary = @('^SelfTestChecks\b', '^SelfTestChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-MutationShardRemainder.ps1'; Path = (Join-Path $PSScriptRoot 'Test-MutationShardRemainder.ps1'); Args = @(); Summary = @('^RemainderSyntheticChecks\b', '^RemainderSyntheticChecks=[1-9][0-9]*$') },
    @{ Name = 'Test-MutationTempBudget.ps1'; Path = (Join-Path $PSScriptRoot 'Test-MutationTempBudget.ps1'); Args = @(); Summary = @('^Checks\b', '^Checks=[1-9][0-9]*$') },
    @{ Name = 'Test-IsolatedDotnetEnvironment.ps1'; Path = (Join-Path $PSScriptRoot 'Test-IsolatedDotnetEnvironment.ps1'); Args = @(); Summary = @('^\{"Result"', '^\{"Result":"PASS","Checks":[1-9][0-9]*,') },
    @{ Name = 'Test-IsolatedMsiApiLogging.ps1'; Path = (Join-Path $PSScriptRoot 'Test-IsolatedMsiApiLogging.ps1'); Args = @(); Summary = @('^(?:PASS|FAIL):\s+\S+\s+in-memory MSI API logging checks\b', '^PASS: [1-9][0-9]* in-memory MSI API logging checks; no MSI, registry, process, GUI, configuration or protected fixture access\.$') },
    @{ Name = 'Test-IsolatedMsiApiLoggingCase.ps1'; Path = (Join-Path $PSScriptRoot 'Test-IsolatedMsiApiLoggingCase.ps1'); Args = @(); Summary = @('^(?:PASS|FAIL):\s+\S+\s+in-memory orchestration checks\b', '^PASS: [1-9][0-9]* in-memory orchestration checks; no install, process, MSI, registry, GUI, configuration or protected fixtures accessed\.$') },
    @{ Name = 'Test-OfflineScriptCheckDispatch.ps1'; Path = (Join-Path $PSScriptRoot 'Test-OfflineScriptCheckDispatch.ps1'); Args = @('-PythonExecutable', $PythonExecutable); Summary = @('^OfflineDispatchChecks\b', '^OfflineDispatchChecks=[1-9][0-9]*$') }
)
foreach ($check in $powerShellChecks) {
    Invoke-CheckedChild $check.Name $pwshPath (@('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $check.Path) + $check.Args) $check.Summary
}
$node = @(Get-Command -Name 'node' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
$nodePath = if ($null -eq $node) { '' } else { $node.Source }
Invoke-CheckedChild 'Inspect-ClaudeMcpEntry.mjs' $nodePath `
    @((Join-Path $PSScriptRoot '..\tools\agentbroker\Inspect-ClaudeMcpEntry.mjs'), '--self-test') @('^\{"status"', '^\{"status":"self_test_passed","checks":[1-9][0-9]*\}$')
Invoke-CheckedChild 'Probe-IsolatedClaudeMcpSetup.mjs' $nodePath `
    @((Join-Path $PSScriptRoot '..\tools\agentbroker\Probe-IsolatedClaudeMcpSetup.mjs'), '--self-test') @('^\{"status"', '^\{"status":"self_test_passed","checks":[1-9][0-9]*,"fixtureRemoved":true,"publicFilesOpened":false,"cliLaunched":false\}$')
# The burn-down's installer runner prints "PASS N restoration and plan cases" (abb3401a), master's "PASS N restoration
# cases"; both spellings are the one summary (RULINGS R-2).
Invoke-CheckedChild 'run_installer_shutdown_mutations.py --self-test' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'run_installer_shutdown_mutations.py'), '--self-test') @('^(?:(?:PASS|FAIL)\s+\S+\s+restoration\b|FAIL [0-9]+ of [0-9]+$)', '^PASS [1-9][0-9]* restoration (?:and plan )?cases ')
Invoke-CheckedChild 'Test-MutationHarnessRestoration.py' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'Test-MutationHarnessRestoration.py')) @('^MutationRestorationChecks\b', '^MutationRestorationChecks=[1-9][0-9]*$')
Invoke-CheckedChild 'run_mutation_capture_checks.py' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'run_mutation_capture_checks.py'), '--skip-pin-diagnostics') @('^MutationCaptureChecks\b', '^MutationCaptureChecks=[1-9][0-9]*; Failures=0; Errors=0; Skipped=[0-9]+$')
# Pattern staleness (AgentBroker 1.10.5 marathon, lane T). Every guards case and every hygiene witness anchor must match
# exactly as its harness will meet it, or the case guards nothing while its harness prints one NO-OP line among thousands;
# N-audit-1106-344 found the agentflow harness's check of this kind called by nothing. Read-only, about a second each.
Invoke-CheckedChild 'mutate-selftest-guards.py --check-patterns' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'mutate-selftest-guards.py'), '--check-patterns') @('^\S+\s+cases\b', '^[1-9][0-9]* cases, 0 not matching exactly once\.$')
# The hardening harness's cases too (N-guards-hardening-check-patterns-01): it had no read-only mode, so a case whose bytes
# moved was a NO-OP line in a whole run, and one whose replacement function raised stopped every whole run.
Invoke-CheckedChild 'mutate-hardening-guards.py --check-patterns' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'mutate-hardening-guards.py'), '--check-patterns') @('^\S+\s+cases\b', '^[1-9][0-9]* cases, 0 not matching exactly once\.$')
# And the harness of the offline scripts no other harness runs (N-guards-unharnessed-scripts-01): Test-ModuleAssertionContracts,
# Test-IsolatedDotnetEnvironment, Test-ModulePublishFreshnessRules and Test-InstallerNativeCheckTimeout. Its cases run one by
# one with --only (a whole run is a lane check, not a gate step); here only their patterns are counted.
Invoke-CheckedChild 'mutate-offline-scripts.py --check-patterns' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'mutate-offline-scripts.py'), '--check-patterns') @('^\S+\s+cases\b', '^[1-9][0-9]* cases, 0 not matching exactly once\.$')
Invoke-CheckedChild 'run_agentbroker_fixture_key_mutations.py --check' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'run_agentbroker_fixture_key_mutations.py'), '--check') @('^\S+\s+witnesses\b', '^[1-9][0-9]* witnesses, 0 stale$')
Invoke-CheckedChild 'run_agentbroker_hygiene_mutations.py --check' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'run_agentbroker_hygiene_mutations.py'), '--check') @('^\S+\s+witnesses\b', '^[1-9][0-9]* witnesses, 0 stale$')
Invoke-CheckedChild 'run_codex_tolerant_note_mutations.py --check-anchors' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'run_codex_tolerant_note_mutations.py'), '--check-anchors') @('^\S+\s+witnesses\b', '^[1-9][0-9]* witnesses, 0 stale$')
# The pin-diagnostic runner's anchors too (N-bd-int-w3-15, AgentBroker 1.10.8 lane T): it had no read-only mode, so a
# rewritten anchor was noticed only by an --apply run, which builds and mutates for an hour.
Invoke-CheckedChild 'run_agentbroker_pin_diagnostic_mutations.py --check' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'run_agentbroker_pin_diagnostic_mutations.py'), '--check') @('^\S+\s+witnesses\b', '^[1-9][0-9]* witnesses, 0 stale$')
Invoke-CheckedChild 'test_pin_diagnostic_harness.py' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'test_pin_diagnostic_harness.py')) @('^(?:PASS|FAIL) PIN_NOOP_AFTER_CHANGED_ROW', '^PASS PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE$')
# The parity policy registry build proof and its declaration grammar and CLI isolation units (N-parity-1107-03 C8,
# N-bd-host-policy-1-03). run-gate.ps1 ran both modes and CI neither, so a change that broke the REGISTRY.json build proof
# or the grammar passed CI and failed only the local gate. Here, in the runner both the gate and build.yml call, judged by
# exit code and the script's RESULT=PASS line; the gate's own step is gone. --check runs both modes in one process; neither
# builds or launches anything (the CLI legs need a built exe and run by hand).
Invoke-CheckedChild 'test_shimeji_parity_policy.py --check' $PythonExecutable `
    @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot 'test_shimeji_parity_policy.py'), '--check') @('^RESULT\b', '^RESULT=PASS$')

# The parity fixtures and the source-IR verifier start Windows PowerShell. Give their Python
# parents the Windows module path so the child can load cmdlets such as Get-FileHash.
$mutationPython = @(
    @('test_source_ir_dispatch.py', '--check-anchors', @('^SOURCE-IR ANCHORS', '^SOURCE-IR ANCHORS PASS: [1-9][0-9]* mutation anchors and [1-9][0-9]* witness names$')),
    @('mutate-agentflow.py', '--check-patterns', @('^\S+\s+cases\b', '^[1-9][0-9]* cases, 0 not matching exactly once\.$')),
    @('mutate-diagnostics.py', '--check-patterns', @('^\S+\s+cases\b', '^[1-9][0-9]* cases, 0 not matching exactly once\.$')),
    @('run_codex_tolerant_note_mutations.py', '--self-test', @('^\s*"result"', '^\s*"result":\s*"PASS",?$')),
    @('test_shimeji_parity_scripts.py', '--only=offline-runner', @('^SHIMEJI PARITY SCRIPT CHECKS', '^SHIMEJI PARITY SCRIPT CHECKS PASS; tracked source unchanged$')))
$runnerModulePath = $env:PSModulePath
try {
    $env:PSModulePath = $windowsModulePath
    foreach ($check in $mutationPython) {
        $label = $check[0] + ' ' + $check[1]
        $arguments = @('-B', '-X', 'utf8', (Join-Path $PSScriptRoot $check[0]), $check[1])
        Invoke-CheckedChild $label $PythonExecutable $arguments $check[2]
    }
} finally { $env:PSModulePath = $runnerModulePath }
}


if ($failures.Count -gt 0) {
    throw ("$($failures.Count) of $ran offline script check(s) failed: " + ($failures -join ' | '))
}
Write-Host "PASS: $ran offline script checks."
# The passing run's half of the PSModulePath restore; the trap at the top is the failing run's.
$env:PSModulePath = $originalModulePath
