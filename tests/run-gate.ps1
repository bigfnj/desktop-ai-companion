#requires -Version 5
<#
.SYNOPSIS
    Run the full local verification gate: build, core tests, every app self-test flag, the source-text
    invariants, and the module publish/version checks.

.DESCRIPTION
    One command so the gate is run the same way every time, and so a self-test cannot quietly report success
    without having run. That second point is not hypothetical: the module self-tests skip-PASS when their
    module folder is absent (correct behavior for a payload with no dev modules), which means a build that
    silently failed to produce modules/ looks identical to a clean run. This script fails on a SKIP.

    Mirrors .github/workflows/build.yml's flag list. The leak soak is deliberately NOT part of this gate --
    see docs/RELEASE-CHECKLIST.md; it is a pre-tag step because OS growth thresholds are too flaky to run
    on every change.

.EXAMPLE
    .\tests\run-gate.ps1
.EXAMPLE
    .\tests\run-gate.ps1 -SkipClean      # faster re-run when nothing structural changed
#>
[CmdletBinding()]
param(
    [switch]$SkipClean
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# WINDOWS POWERSHELL MUST NOT AUTOLOAD PWSH'S MODULES. A powershell.exe descended from a pwsh 7 process
# inherits pwsh's PSModulePath with the PowerShell 7 module folders FIRST, and the 5.1 engine then autoloads
# Get-FileHash from the 7-only Microsoft.PowerShell.Utility manifest it cannot run. This gate, launched
# through a shell that pwsh had started, reported `runtime-hardening-selftest.ps1: The term 'Get-FileHash'
# is not recognized` (2026-09-30): the N-fortunes-01 trap reaching the gate itself, after the mutation
# harnesses had already learnt to hand their powershell.exe children a Windows PowerShell module path.
# Which shell started the gate must not decide whether it can run, so under the Desktop edition the
# process keeps only the WindowsPowerShell entries it inherited and is guaranteed the two system defaults.
# Under pwsh this does nothing. Same block in tests/runtime-hardening-selftest.ps1, which also runs alone.
#
# RESTORED IN THE FINALLY BELOW (RA-358). `$env:` is process environment, not script scope, and the gate is
# documented as `.\tests\run-gate.ps1`, in the caller's process: a Windows PowerShell console that ran it
# kept the stripped path -- only the WindowsPowerShell folders, a developer's own module folder gone --
# for the rest of the session, with nothing connecting a later "module not found" to the gate. The
# finally runs on the `exit 1` paths as well (measured under 5.1 and 7.6: `try { exit 3 } finally {}`
# reaches the finally).
$originalModulePath = $env:PSModulePath
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    $windowsModulePaths = @(($env:PSModulePath -split ';') | Where-Object { $_ -and $_ -match '(?i)windowspowershell' })
    foreach ($defaultModulePath in @((Join-Path $env:ProgramFiles 'WindowsPowerShell\Modules'),
                                     (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules'))) {
        if (-not @($windowsModulePaths | Where-Object { $_ -ieq $defaultModulePath }).Count) {
            $windowsModulePaths += $defaultModulePath
        }
    }
    $env:PSModulePath = ($windowsModulePaths -join ';')
}

$repoRoot = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
Push-Location $repoRoot
try {
    $failures = New-Object 'Collections.Generic.List[string]'

    # THE COMMIT THIS GATE JUDGED (N-bd-int-w3-10). A saved gate log named no commit, so tying one to a commit rested on
    # its file name, the reflog and file times. HEAD and the tree's state come first, before anything builds; a dirty
    # tree is said with its count of changed paths, because the gate judges the working tree, not HEAD. Said, never a
    # failure: a box where git cannot answer still runs the gate, and the line then says that.
    $gateCommit = 'unknown (git rev-parse HEAD did not answer)'
    try {
        $gateHead = @(& git -C $repoRoot rev-parse HEAD 2>$null)
        if ($LASTEXITCODE -eq 0 -and $gateHead.Count -eq 1) {
            $gateChanged = @(& git -C $repoRoot status --porcelain=v1 --untracked-files=normal 2>$null)
            $gateCommit = $gateHead[0] + ' (' + $(if ($LASTEXITCODE -ne 0) { 'tree state unknown: git status failed' }
                elseif ($gateChanged.Count -eq 0) { 'clean tree' }
                else { 'DIRTY tree: ' + $gateChanged.Count + ' changed or untracked path(s)' }) + ')'
        }
    }
    catch { $gateCommit = 'unknown (git could not be run: ' + $_.Exception.Message + ')' }
    Write-Host ('GATE-COMMIT: ' + $gateCommit)

    Write-Host '=== build (Release x64, host + modules)' -ForegroundColor Cyan
    # NOTE: never pipe build.ps1 through Select-Object -First; that short-circuits the upstream pipeline and
    # terminates the build partway, which silently skips the module builds.
    # Hashtable splat, not an array: array elements bind positionally, so '-Release' would arrive as a value
    # rather than a switch.
    $buildParams = @{ Release = $true }
    if (-not $SkipClean) { $buildParams['Clean'] = $true }
    # try/catch, NOT $LASTEXITCODE -- the same correction already applied to the three checks below,
    # for the same reason, which this call was left out of. build.ps1 sets $ErrorActionPreference='Stop'
    # and signals every failure by `throw`, so $LASTEXITCODE reads whatever the last NATIVE command left
    # behind and the branch below was dead. A build failure escaped as a raw PowerShell exception, the
    # GATE FAILED summary never printed, and no later check ran -- which is the one moment you most want
    # the summary, because it names what to look at.
    try { & (Join-Path $repoRoot 'build.ps1') @buildParams }
    catch { $failures.Add('build.ps1: ' + $_.Exception.Message) }

    $outputRoot = Join-Path $repoRoot 'build\DesktopAICompanionPortable\bin\Release\x64'
    $exe = Join-Path $outputRoot 'DesktopAICompanion.exe'
    # And this one, which had the identical defect and is reached by exactly the same failure. Fixing
    # only the call above would still let a failed build escape uncaught one line later.
    if (-not (Test-Path -LiteralPath $exe)) { $failures.Add("the built executable is missing: $exe") }
    if ($failures.Count -gt 0) {
        # Nothing below can mean anything without an executable, and running ten checks against a
        # missing exe buries the real failure under ten invented ones.
        Write-Host ''
        Write-Host 'GATE FAILED:' -ForegroundColor Red
        foreach ($failure in $failures) { Write-Host ("  - " + $failure) -ForegroundColor Red }
        exit 1
    }
    Write-Host '=== core regression tests' -ForegroundColor Cyan
    # try/catch around the NATIVE calls too (RA-359). $LASTEXITCODE covers an image that ran and failed; an
    # image that cannot START -- locked by a concurrent build in the same checkout (the F407 scenario the
    # self-test runner names), a missing dotnet -- is a terminating ApplicationFailedException out of `&`
    # under the Stop above, and it left this try through its finally with no GATE FAILED summary and every
    # later section skipped (measured under 5.1 and 7.6 by the re-audit). Five native invocations had that
    # shape: this build, the CoreTests run, the ShimejiConvert build and its two verbs; each now collects (the
    # converter's three in tests\Invoke-ShimejiConvertChecks.ps1 since N-bd-w5-packaging-ci-1-02).
    $coreTestsBuilt = $false
    try {
        & dotnet build (Join-Path $repoRoot 'tests\DesktopAICompanion.CoreTests\DesktopAICompanion.CoreTests.csproj') `
            -c Release --nologo -v:minimal
        # COLLECTED, not thrown. This was the one explicit uncaught throw left in the file, inside a
        # try/finally with no catch, so a compile error in CoreTests escaped the script: the GATE FAILED
        # summary never printed and the nine checks after this point -- source invariants, module
        # freshness, atomic publish, staging safety, catalog integrity, backlog criteria, module template,
        # shimeji verify and shimeji selftest -- never ran at all. A CoreTests RUN failure below was
        # already collected; only the BUILD failure was not.
        $coreTestsBuilt = ($LASTEXITCODE -eq 0)
        if (-not $coreTestsBuilt) { $failures.Add("CoreTests build (exit $LASTEXITCODE)") }
    }
    catch { $failures.Add('CoreTests build: ' + $_.Exception.Message) }
    $coreTestsExe = Join-Path $repoRoot 'tests\DesktopAICompanion.CoreTests\bin\Release\DesktopAICompanion.CoreTests.exe'
    if ($coreTestsBuilt -and (Test-Path -LiteralPath $coreTestsExe)) {
        try {
            $coreOutput = @(& $coreTestsExe)
            if ($LASTEXITCODE -ne 0) { $failures.Add("CoreTests (exit $LASTEXITCODE)") }
            foreach ($line in $coreOutput) { Write-Host $line }
            . (Join-Path $PSScriptRoot 'HarnessOutput.ps1')
            $null = Assert-CoreRegressionSummary $coreOutput
        }
        catch { $failures.Add('CoreTests: ' + $_.Exception.Message) }
    }
    elseif ($coreTestsBuilt) { $failures.Add('CoreTests binary missing after a successful build') }

    Write-Host '=== AgentBroker deterministic harnesses' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'tests\Test-AgentBroker.ps1') -Configuration Release -CheckPayload }
    catch { $failures.Add('Test-AgentBroker.ps1: ' + $_.Exception.Message) }

    # The two harnesses this gate never RUNS are COMPILED here (RA-340). tests\module-window-soak.ps1 and the
    # fullscreen stand-down probe need a window station and an interactive desktop, which is why they are
    # release-checklist steps rather than gate steps -- but nothing built them either: not build.ps1, not
    # build.yml, not the product .sln. So a Contracts or ModuleKit change that broke their compile was found
    # on the day they were needed, and this campaign changed the soak and the window it drives in two
    # lanes that each recorded "built, not run" while the merge was red on first use (RA-341). Compiling
    # catches the ABI drift. It does NOT catch a renamed PetStudio member: the soak resolves those by
    # reflection at run time, and its WindowDriver.Load fails loudly for that when it is run.
    Write-Host '=== out-of-gate harnesses compile (window soak, stand-down probe)' -ForegroundColor Cyan
    foreach ($harnessProject in @('tests\DesktopAICompanion.WindowSoak\DesktopAICompanion.WindowSoak.csproj',
                                  'tests\fullscreen-standdown-probe\walkcount.csproj')) {
        try {
            & dotnet build (Join-Path $repoRoot $harnessProject) -c Release --nologo -v:minimal
            if ($LASTEXITCODE -ne 0) { $failures.Add("$harnessProject build (exit $LASTEXITCODE)") }
        }
        catch { $failures.Add("$harnessProject build: " + $_.Exception.Message) }
    }
    # The window soak's private-bytes judge runs with no window and no module (--judge-selftest, lane
    # feature/test-infra), so it is graded here, where the soak itself cannot run.
    Write-Host '=== window soak private-bytes judge (--judge-selftest)' -ForegroundColor Cyan
    try {
        & (Join-Path $repoRoot 'tests\DesktopAICompanion.WindowSoak\bin\Release\DesktopAICompanion.WindowSoak.exe') --judge-selftest
        if ($LASTEXITCODE -ne 0) { $failures.Add("window soak --judge-selftest (exit $LASTEXITCODE)") }
    }
    catch { $failures.Add('window soak --judge-selftest: ' + $_.Exception.Message) }

    # The flag table, the marker map and the skip detection all live in one place now, called
    # by BOTH this gate and .github\workflows\build.yml. They used to be duplicated, under a
    # comment in build.yml telling a human to keep them in sync -- and they drifted: the flag
    # lists stayed equal while the marker map and the skip detection existed only here, so CI
    # checked nothing but exit codes and ten of the eighteen flags skip-PASSED there.
    #
    # -OutputRoot makes it assert every module folder is present, because a self-test whose
    # module is missing SKIPS and exits 0. Failures are COLLECTED rather than thrown, so one
    # missing module no longer hides every check after it.
    # Filtered on the sentinel rather than taking the whole pipeline: Write-Host collapses onto
    # stdout for any caller that is not PowerShell, so an unfiltered read turns progress lines
    # into failures. Explicit beats implicit here even though this particular caller IS
    # PowerShell and would have been fine.
    # try/catch like every other .ps1 step in this file, which this call alone lacked (F407). The
    # runner reports self-test FAILURES on stdout, but its own infrastructure errors -- the exe
    # locked by a concurrent rebuild, a marker or redirect log held open -- are terminating under the
    # 'Stop' set above and escaped through `&` as a raw exception: no GATE FAILED summary, and the ten
    # sections below never ran. $selfTestOutput is initialised BEFORE the try because under
    # Set-StrictMode -Version Latest reading it unassigned below would itself throw, the trap the
    # runner's own $CountPrefix comment records.
    $selfTestOutput = @()
    $runnerAborted = $false
    try {
        $selfTestOutput = @(& (Join-Path $repoRoot 'tests\Invoke-SelfTests.ps1') `
            -ExecutablePath $exe -OutputRoot $outputRoot)
    }
    catch {
        $runnerAborted = $true
        $failures.Add('Invoke-SelfTests.ps1 aborted midway (earlier per-flag results lost): ' + $_.Exception.Message)
    }
    # The count comes back on stdout rather than being read out of the child's scope. It used to be
    # $SelfTestFlags.Count, which that script sets and this one cannot see -- see the comment beside
    # $CountPrefix there for why that broke only the PASSING run.
    $selfTestCount = 0
    foreach ($line in $selfTestOutput) {
        if ($line -like 'SELFTEST-FAILURE:*') {
            $failures.Add($line.Substring('SELFTEST-FAILURE: '.Length))
        }
        elseif ($line -like 'SELFTEST-COUNT:*') {
            $selfTestCount = [int]$line.Substring('SELFTEST-COUNT: '.Length)
        }
    }
    # A summary that can print "0 self-tests" is the same failure one level up: it would report a
    # green gate over a self-test runner that never ran anything. Not doubled up on an abort, which is
    # already in the list with its cause.
    if (-not $runnerAborted -and $selfTestCount -le 0) {
        $failures.Add('Invoke-SelfTests.ps1 reported no self-test count, so the runner did not run')
    }

    # The pet-type registry self-test run CONCURRENTLY (N-audit-1106-371). The flag above runs it once, alone, so it cannot
    # see two processes sharing one registry scratch namespace, which is what sharded mutation runs do: each child must
    # report its own namespace and leave nothing under HKCU behind. tests\Test-PetTypeRegistryConcurrency.ps1 checks that
    # against the exe built above and nothing called it. -Parallelism 2 -Rounds 1 because two processes are enough to
    # share a namespace; measured 2026-11-08 at that size, each run in a fresh pwsh process: 1.5 s on the first run after a
    # build, 1.0 s on the next two. It is #requires -Version 7.4 (Start-Process -Environment), so it runs in a pwsh child
    # judged by its EXIT CODE, with Continue for the call because a native stderr line is a terminating error under Stop
    # while the gate's output is redirected (RA-346). A missing pwsh is a FAILURE that says so, never a skip; a pwsh older
    # than 7.4 is refused by the script's own #requires, which is a nonzero exit here.
    Write-Host '=== pet-type registry self-test, two concurrent processes (Test-PetTypeRegistryConcurrency.ps1, in PowerShell 7)' -ForegroundColor Cyan
    $registryPwsh = @(Get-Command -Name 'pwsh' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
    if ($null -eq $registryPwsh) {
        $failures.Add('Test-PetTypeRegistryConcurrency.ps1: it needs PowerShell 7.4, and pwsh is not on PATH, so it did not run')
    }
    else {
        $registryExit = $null
        $savedPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & $registryPwsh.Source -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot 'tests\Test-PetTypeRegistryConcurrency.ps1') `
                -Executable $exe -Parallelism 2 -Rounds 1 2>&1 | ForEach-Object { Write-Host "$_" }
            $registryExit = $LASTEXITCODE
        }
        catch { $failures.Add('Test-PetTypeRegistryConcurrency.ps1 could not be started: ' + $_.Exception.Message) }
        finally { $ErrorActionPreference = $savedPreference }
        if ($null -ne $registryExit -and $registryExit -ne 0) { $failures.Add("Test-PetTypeRegistryConcurrency.ps1 (exit $registryExit)") }
    }

    # try/catch, NOT $LASTEXITCODE, for these three. Corrected 2026-09-17 after an audit.
    # All three are .ps1 files that signal failure by `throw` (Assert-True in
    # runtime-hardening-selftest.ps1, plain throws in the two packaging checks), and
    # $LASTEXITCODE is set only by NATIVE commands or an explicit `exit`. So the old
    # `if ($LASTEXITCODE -ne 0)` form was wrong in BOTH directions:
    #
    #   On failure, the throw is terminating and $ErrorActionPreference='Stop' carried it
    #   out of this script with no catch -- so the $failures.Add never ran, the GATE FAILED
    #   summary never printed, and every later check was skipped. Those branches were dead.
    #
    #   On success, the condition read whatever the last NATIVE command left behind, which
    #   is DesktopAICompanion.CoreTests.exe (Start-Process -PassThru does not set it). So a
    #   CoreTests failure ALSO reported runtime-hardening-selftest.ps1 as failed, inventing
    #   a failure in a suite where every invariant had passed.
    Write-Host '=== source-text invariants' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'tests\runtime-hardening-selftest.ps1') }
    catch { $failures.Add('runtime-hardening-selftest.ps1: ' + $_.Exception.Message) }

    Write-Host '=== published module payloads' -ForegroundColor Cyan
    # ONE TRY EACH (N-audit-1106-351). The two shared a try whose catch named only the freshness script, so a discovery
    # failure skipped the freshness check altogether and was reported under the freshness script's name: the summary
    # then pointed at the wrong file, and a stale published payload behind it went unreported in that run.
    try { & (Join-Path $repoRoot 'tests\Test-ModuleSourceDiscovery.ps1') }
    catch { $failures.Add('Test-ModuleSourceDiscovery.ps1: ' + $_.Exception.Message) }
    # The freshness rules' synthetic controls, the same try/catch form: they throw on the first failure. Once
    # every LEGACY_PRESERVED zip is republished they are the only control left on the SourceLink reader.
    try { & (Join-Path $repoRoot 'tests\Test-ModulePublishFreshnessRules.ps1') }
    catch { $failures.Add('Test-ModulePublishFreshnessRules.ps1: ' + $_.Exception.Message) }
    try { & (Join-Path $repoRoot 'tests\Test-NuGetPackagePrivacyRules.ps1') }
    catch { $failures.Add('Test-NuGetPackagePrivacyRules.ps1: ' + $_.Exception.Message) }
    try { & (Join-Path $repoRoot 'packaging\Test-ModulePublishFreshness.ps1') }
    catch { $failures.Add('Test-ModulePublishFreshness.ps1: ' + $_.Exception.Message) }

    # The freshness check above is about module VERSIONS. Nothing verified the catalog's asset
    # HASHES until 2026-09-17, so editing any companion or fortune pack without regenerating the
    # catalog left a recorded sha256 that no longer matched the blob raw.githubusercontent.com
    # serves -- and then the app correctly REFUSES every user's download of that asset while every
    # gate stays green. ~17s for 217 assets.
    # Every refusal in the atomic publish helper, each fed the input it exists to refuse, behind a
    # green baseline (five cases when this step was written on 2026-09-17; the suite prints one REFUSED
    # line per case, so the count lives there and not here, RA-193). It read 2 of its 11 parameters
    # until 2026-09-17 while the installer claimed it
    # enforced the seal hash, so these are exactly the checks that have to be seen failing.
    Write-Host '=== atomic publish refusals' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'packaging\Test-AtomicPublish.ps1') }
    catch { $failures.Add('Test-AtomicPublish.ps1: ' + $_.Exception.Message) }

    # The same defect class in the same file (five more sites on 2026-09-17; the suite has grown since,
    # RA-193). Three functions declared a MANDATORY
    # -TrustedRoot and never read it -- two of them immediately ahead of Remove-Item -Recurse -Force
    # -- Copy-...ValidatedInputFile never read its mandatory -Root, and both -RejectHardLinks flags
    # were decoration. Wired in here in the SAME commit as the fix, because the MSI path this file
    # serves is not built by the gate: fixing it without a gate step would have reproduced the exact
    # defect class it closes. ~1s, all under %TEMP%.
    Write-Host '=== staging path-safety refusals' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'packaging\Test-StagingPathSafety.ps1') }
    catch { $failures.Add('Test-StagingPathSafety.ps1: ' + $_.Exception.Message) }

    # The installer's fake-caller, path-safety, checker-timeout and log-observation checks and the public-commit
    # privacy self-test (N-installer-tests-02): none needs a compiler, an install, elevation or the network, and until
    # 2026-10-29 none ran anywhere but by hand. One runner, shared with build.yml's "Validate native installer shutdown"
    # step so the two lists cannot drift; it runs all five and throws their failures together, collected here.
    Write-Host '=== offline script checks (installer fake callers and paths, tray icon records, privacy self-test)' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'tests\Invoke-OfflineScriptChecks.ps1') }
    catch { $failures.Add('Invoke-OfflineScriptChecks.ps1: ' + $_.Exception.Message) }

    # N-bd-parity-recheck-04: positive strict map-reader controls run in both this gate and CI.
    Write-Host '=== strict parity map readers' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'tools\ShimejiConvert.ValidationProbe\Invoke-Checks.ps1') }
    catch { $failures.Add('Invoke-Checks.ps1: ' + $_.Exception.Message) }

    # The mutation harnesses' OWN Python (N-bd-tests-harness-1-01; the gap N-audit-1106-372/373 name from the gate's side).
    # tests\run_mutation_capture_checks.py runs every tests\test_mutation_*.py module: the byte capture every harness grades
    # through, the case plan and sharding, the stale-artefact rebuilds, the diagnostics driver, and the two native runners'
    # restore and plan rules. It ran only by hand, so a harness regression was found the next time a harness scored a
    # mutant wrong. Synthetic files under a checkout-local scratch folder only: no build, no mutation of a repository file,
    # no app. Judged by its EXIT CODE, with Continue for the one call, because unittest reports on stderr and under Windows
    # PowerShell a native stderr line is a terminating error while Stop is set (RA-346). A missing python is a FAILURE that
    # says so, never a skip. tests\mutate-selftest-guards.py grades it as MUTATION-UNITTESTS.
    Write-Host '=== mutation-infrastructure unit tests (tests\run_mutation_capture_checks.py)' -ForegroundColor Cyan
    $python = @(Get-Command -Name 'python' -CommandType Application -ErrorAction SilentlyContinue) | Select-Object -First 1
    if ($null -eq $python) {
        $failures.Add('run_mutation_capture_checks.py: it needs Python 3, and python is not on PATH, so it did not run')
    }
    else {
        $mutationUnitExit = $null
        $savedPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & $python.Source -X utf8 (Join-Path $repoRoot 'tests\run_mutation_capture_checks.py') 2>&1 | ForEach-Object { Write-Host "$_" }
            $mutationUnitExit = $LASTEXITCODE
        }
        catch { $failures.Add('run_mutation_capture_checks.py could not be started: ' + $_.Exception.Message) }
        finally { $ErrorActionPreference = $savedPreference }
        if ($null -ne $mutationUnitExit -and $mutationUnitExit -ne 0) { $failures.Add("run_mutation_capture_checks.py (exit $mutationUnitExit)") }
    }

    # The parity policy registry build proof and its units (N-parity-1107-03 C8, signed revision H :64, CONTRACT v1.3):
    # tests\test_shimeji_parity_policy.py with no exe. The build proof reads the installed REGISTRY.json, the declaration
    # schema, the four registered inputs with their packs and the rows compiled into ParityPolicyRegistry.cs; --self-test
    # runs the declaration grammar and CLI isolation units. Neither builds or launches anything (the script's CLI legs need a
    # built exe and run by hand). Judged by each run's EXIT CODE, in the shape of the step above: a native command that
    # exits nonzero does not throw in PowerShell, so the exit code is read straight after the call and the failure added
    # here, with Continue for the call (RA-346). A missing python is a failure that says so, never a skip. CI does not run
    # it yet: build.yml and Invoke-OfflineScriptChecks.ps1 are a recorded follow-up.
    Write-Host '=== parity policy build proof (tests\test_shimeji_parity_policy.py)' -ForegroundColor Cyan
    if ($null -eq $python) {
        $failures.Add('test_shimeji_parity_policy.py: it needs Python 3, and python is not on PATH, so it did not run')
    }
    else {
        foreach ($policyMode in @('build proof', '--self-test')) {
            $policyArgs = @($policyMode | Where-Object { $_ -like '--*' })
            $policyExit = $null
            $savedPreference = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & $python.Source -X utf8 (Join-Path $repoRoot 'tests\test_shimeji_parity_policy.py') @policyArgs 2>&1 | ForEach-Object { Write-Host "$_" }
                $policyExit = $LASTEXITCODE
            }
            catch { $failures.Add("test_shimeji_parity_policy.py $policyMode could not be started: " + $_.Exception.Message) }
            finally { $ErrorActionPreference = $savedPreference }
            if ($null -ne $policyExit -and $policyExit -ne 0) { $failures.Add("test_shimeji_parity_policy.py $policyMode (exit $policyExit)") }
        }
    }

    Write-Host '=== catalog integrity' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'packaging\Test-ContentCatalogIntegrity.ps1') }
    catch { $failures.Add('Test-ContentCatalogIntegrity.ps1: ' + $_.Exception.Message) }

    # Backlog entries that state a machine-checkable closing criterion are evaluated here, because
    # three of them were found stale on 2026-09-21/22 -- each fixed by later work in the cycle that
    # filed it, none linking back. This fires in the same run that proves the fix works, while the
    # author is still looking at it.
    Write-Host '=== backlog closing criteria' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'tests\Test-BacklogClosingCriteria.ps1') }
    catch { $failures.Add('Test-BacklogClosingCriteria.ps1: ' + $_.Exception.Message) }

    # Content invariants for shipped companions. try/catch like its neighbours: it signals
    # failure by throw, so $LASTEXITCODE would stay 0 and the gate would pass over it.
    try { & (Join-Path $repoRoot 'tests\companion-border-invariants.ps1') }
    catch { $failures.Add('companion-border-invariants.ps1: ' + $_.Exception.Message) }

    # The module template is built by nothing else, so it would rot unnoticed: this scaffolds a throwaway
    # module from it, builds it, and removes it again.
    Write-Host '=== module template' -ForegroundColor Cyan
    try { & (Join-Path $repoRoot 'packaging\Test-ModuleTemplate.ps1') -Configuration Release }
    catch { $failures.Add('Test-ModuleTemplate.ps1: ' + $_.Exception.Message) }

    # Each module's OWN self-test, through the real host loader and a real AssemblyLoadContext, for
    # all seven covered modules plus the exact known gaps of the uncovered one. This is the ONLY place
    # the module self-tests run since 2026-09-30: Invoke-SelfTests.ps1 above carried four of them as
    # well from 2026-09-17 (its comment used to claim no .ps1 or .yml contained the flag, which git
    # shows was false), so agentflow, remembrance, reminder and blinkingled ran twice per gate and per
    # push for ~12.5 s of duplicated work (F397). ~15s for all eight modules.
    #
    # STREAMED, so the checks a run was asked not to make reach the summary below (2026-10-14). With
    # DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1 the Blinking LED self-test makes no real Scroll Lock press, and the
    # runner passes each module's skipped real-input checks on as a SELFTEST-NOT-RUN: line. Through ForEach-Object
    # rather than an assignment, because a runner that throws at its end would leave an assignment empty and lose the
    # lines it had already printed; every line is still written out, so the log reads as before. The runner's
    # SELFTEST-NO-REAL-INPUT: lines are what it MEASURED (each module's skipped checks, its real-press counter's PASS
    # line, and its process record read after the run), and they are the only source of "no real input was sent" below.
    $notRunByRequest = New-Object 'Collections.Generic.List[string]'
    $noRealInputMeasured = New-Object 'Collections.Generic.List[string]'
    try {
        & (Join-Path $repoRoot 'tests\Test-ModuleSelfTests.ps1') | ForEach-Object {
            $runnerLine = "$_"
            if ($runnerLine -like 'SELFTEST-NOT-RUN:*') { $notRunByRequest.Add($runnerLine.Substring('SELFTEST-NOT-RUN: '.Length)) }
            if ($runnerLine -like 'SELFTEST-NO-REAL-INPUT:*') { $noRealInputMeasured.Add($runnerLine.Substring('SELFTEST-NO-REAL-INPUT: '.Length)) }
            Write-Host $runnerLine
        }
    }
    catch { $failures.Add('Test-ModuleSelfTests.ps1: ' + $_.Exception.Message) }

    # The Shimeji converter: build it, verify every shipped pet with the app's REAL validator and a DTO round trip, and
    # run its selftest against the suite floor. ONE runner since N-bd-w5-packaging-ci-1-02, shared with build.yml's
    # "Convert and verify the shipped companion corpus" step and release.yml's test step: this gate and build.yml each
    # carried the block inline, and release.yml carried none of it. The runner collects its own failures and throws them
    # together, collected here like the other .ps1 steps. Its one output line on a pass is the suite count, read for the
    # summary below; the converter's own lines reach the log through Write-Host.
    Write-Host '=== shimeji converter (verify + selftest)' -ForegroundColor Cyan
    # Initialised ahead of the try that sets it: the summary line reads it, and under Set-StrictMode an unassigned
    # variable is a terminating error on the PASSING path only (the $CountPrefix lesson).
    $shimejiSuiteCount = 0
    $shimejiAborted = $false
    try {
        foreach ($line in @(& (Join-Path $repoRoot 'tests\Invoke-ShimejiConvertChecks.ps1'))) {
            if ("$line" -like 'SHIMEJI-SUITE-COUNT:*') { $shimejiSuiteCount = [int]"$line".Substring('SHIMEJI-SUITE-COUNT: '.Length) }
        }
    }
    catch {
        $shimejiAborted = $true
        $failures.Add('Invoke-ShimejiConvertChecks.ps1: ' + $_.Exception.Message)
    }
    # A summary that can print "0 suites" would report a green converter over a runner that ran nothing, the same rule as
    # the self-test count above. Not doubled up on a throw, which is already in the list with its cause.
    if (-not $shimejiAborted -and $shimejiSuiteCount -le 0) {
        $failures.Add('Invoke-ShimejiConvertChecks.ps1 reported no suite count, so the converter selftest did not run')
    }

    Write-Host ''
    # What this run was ASKED not to test, ahead of the verdict on both paths, so a green gate under the opt-out cannot
    # be read as having pressed the real Scroll Lock, and a red one does not hide it. Printed whenever the variable is 1
    # in this process, even if no module reported a skip (the runner aborting is then the reason the list is empty). The
    # header says what was REQUESTED; whether real input was sent is said only by the runner's measured lines, listed
    # here as they came, so a module that stopped honouring the variable shows as a missing measurement, never under a
    # header claiming nothing was pressed.
    $noRealInputThisRun = ("$([Environment]::GetEnvironmentVariable('DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'))".Trim() -ceq '1')
    if ($noRealInputThisRun -or $notRunByRequest.Count -gt 0) {
        Write-Host 'NOT RUN, BY REQUEST (DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1: real input withheld by request):' -ForegroundColor Yellow
        if ($notRunByRequest.Count -eq 0) { Write-Host '  - no module reported a skipped real-input check' -ForegroundColor Yellow }
        if ($noRealInputMeasured.Count -eq 0) { Write-Host '  - no module measured whether it sent real input' -ForegroundColor Yellow }
        foreach ($measured in $noRealInputMeasured) { Write-Host "  - measured: $measured" -ForegroundColor Yellow }
        foreach ($notRun in $notRunByRequest) { Write-Host "  - $notRun" -ForegroundColor Yellow }
    }
    if ($failures.Count -gt 0) {
        Write-Host "GATE FAILED:" -ForegroundColor Red
        foreach ($failure in $failures) { Write-Host "  - $failure" -ForegroundColor Red }
        exit 1
    }
    # Counted, not typed. This line said 18 while the table held 19, which is the same drift
    # the doc-count invariants now catch -- and a gate that miscounts its own coverage is the
    # least convincing place to have it.
    Write-Host ("GATE PASSED (build 0 warnings, core tests, AgentBroker harnesses, harness compiles, $selfTestCount self-tests " +
        'with no skips, the registry self-test in two concurrent processes, module self-tests' +
        $(if ($notRunByRequest.Count -gt 0) { " with $($notRunByRequest.Count) module(s)' real-input checks not run by request (listed above)" } else { '' }) +
        ', invariants, payloads, mutation-infrastructure unit tests, template, shimeji verify + ' +
        "selftest with $shimejiSuiteCount suites).") -ForegroundColor Green
}
finally {
    Pop-Location
    # See the PSModulePath block at the top (RA-358): the process keeps whatever this script put there
    # unless it is put back, and this is the one exit every path takes.
    $env:PSModulePath = $originalModulePath
}
