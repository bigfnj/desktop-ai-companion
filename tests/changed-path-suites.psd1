# The changed-path map's suites, hand rules and MSBuild properties (N-tests-changed-path-map-01). Read by
# tests\ChangedPathMap.ps1 as literal data, never run. A change to this file selects the full set.
@{
    # One suite per section of tests\run-gate.ps1, in its order, plus the two CI and lane checks the gate does not run.
    # Entries: the scripts and projects the suite runs; the derivation follows them. Run: how the runner runs it, the way
    # run-gate.ps1 does. Needs: suites whose output this one reads. Always: runs on every range, with the reason.
    Suites = @(
        @{
            Id      = 'build'
            Gate    = 'build (Release x64, host + modules)'
            Entries = @('build.ps1')
            Run     = @(@{ Ps1 = 'build.ps1'; Params = @{ Release = $true }; CleanUnlessSkipClean = $true })
        }
        @{
            Id      = 'core-tests'
            Gate    = 'core regression tests'
            Entries = @('tests/DesktopAICompanion.CoreTests/DesktopAICompanion.CoreTests.csproj', 'tests/HarnessOutput.ps1')
            Run     = @(
                @{ Native = 'dotnet'; Args = @('build', '{RepoRoot}\tests\DesktopAICompanion.CoreTests\DesktopAICompanion.CoreTests.csproj', '-c', 'Release', '--nologo', '-v:minimal') }
                @{ Native = '{RepoRoot}\tests\DesktopAICompanion.CoreTests\bin\Release\DesktopAICompanion.CoreTests.exe'; Args = @(); RequiresPrevious = $true
                   Helper = 'tests\HarnessOutput.ps1'; HarnessAssert = 'Assert-CoreRegressionSummary' }
            )
        }
        @{
            # -CheckPayload reads the built AgentBroker module payload, so it needs the build, and the module's project
            # is an entry: what changes the payload changes what this suite checks.
            Id      = 'agentbroker'
            Gate    = 'AgentBroker deterministic harnesses'
            Needs   = @('build')
            Entries = @('tests/Test-AgentBroker.ps1', 'modules/AgentBroker/AgentBroker.csproj')
            Run     = @(@{ Ps1 = 'tests\Test-AgentBroker.ps1'; Params = @{ Configuration = 'Release'; CheckPayload = $true } })
        }
        @{
            Id      = 'harness-compile'
            Gate    = 'out-of-gate harnesses compile (window soak, stand-down probe) and the soak judge self-test'
            Entries = @('tests/DesktopAICompanion.WindowSoak/DesktopAICompanion.WindowSoak.csproj', 'tests/fullscreen-standdown-probe/walkcount.csproj')
            Run     = @(
                @{ Native = 'dotnet'; Args = @('build', '{RepoRoot}\tests\DesktopAICompanion.WindowSoak\DesktopAICompanion.WindowSoak.csproj', '-c', 'Release', '--nologo', '-v:minimal') }
                @{ Native = 'dotnet'; Args = @('build', '{RepoRoot}\tests\fullscreen-standdown-probe\walkcount.csproj', '-c', 'Release', '--nologo', '-v:minimal') }
                @{ Native = '{RepoRoot}\tests\DesktopAICompanion.WindowSoak\bin\Release\DesktopAICompanion.WindowSoak.exe'; Args = @('--judge-selftest') }
            )
        }
        @{
            # The host's self-test flags load the built modules too (fortunes, aibrain, petstudio), so the whole build's
            # input is this suite's input: build.ps1 is an entry.
            Id      = 'product-selftests'
            Gate    = 'product self-tests (Invoke-SelfTests.ps1)'
            Needs   = @('build')
            Entries = @('tests/Invoke-SelfTests.ps1', 'build.ps1')
            Run     = @(@{ Ps1 = 'tests\Invoke-SelfTests.ps1'; Params = @{ ExecutablePath = '{Exe}'; OutputRoot = '{OutputRoot}' }
                         FailurePrefix = 'SELFTEST-FAILURE: '; CountPrefix = 'SELFTEST-COUNT: ' })
        }
        @{
            Id      = 'registry-concurrency'
            Gate    = 'pet-type registry self-test, two concurrent processes'
            Needs   = @('build')
            Entries = @('tests/Test-PetTypeRegistryConcurrency.ps1', 'src/DesktopAICompanion_Portable.csproj')
            Run     = @(@{ Native = 'pwsh'; Args = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', '{RepoRoot}\tests\Test-PetTypeRegistryConcurrency.ps1', '-Executable', '{Exe}', '-Parallelism', '2', '-Rounds', '1') })
        }
        @{
            Id      = 'source-invariants'
            Gate    = 'source-text invariants'
            Always  = $true
            Reason  = 'it reads tracked sources by git ls-files globs across the whole tree (every .cs, every .ps1, the project files), so no path can be shown not to affect it'
            Entries = @('tests/runtime-hardening-selftest.ps1')
            Run     = @(@{ Ps1 = 'tests\runtime-hardening-selftest.ps1' })
        }
        @{
            # Freshness judges every module's watch set (its folder and its project closure) against modules-dist.
            Id      = 'module-payloads'
            Gate    = 'published module payloads'
            Entries = @('tests/Test-ModuleSourceDiscovery.ps1', 'tests/Test-ModulePublishFreshnessRules.ps1', 'tests/Test-NuGetPackagePrivacyRules.ps1',
                        'packaging/Test-ModulePublishFreshness.ps1', 'modules/*/*.csproj')
            Run     = @(
                @{ Ps1 = 'tests\Test-ModuleSourceDiscovery.ps1' }
                @{ Ps1 = 'tests\Test-ModulePublishFreshnessRules.ps1' }
                @{ Ps1 = 'tests\Test-NuGetPackagePrivacyRules.ps1' }
                @{ Ps1 = 'packaging\Test-ModulePublishFreshness.ps1' }
            )
        }
        @{
            Id      = 'atomic-publish'
            Gate    = 'atomic publish refusals'
            Entries = @('packaging/Test-AtomicPublish.ps1')
            Run     = @(@{ Ps1 = 'packaging\Test-AtomicPublish.ps1' })
        }
        @{
            Id      = 'staging-path-safety'
            Gate    = 'staging path-safety refusals'
            Entries = @('packaging/Test-StagingPathSafety.ps1')
            Run     = @(@{ Ps1 = 'packaging\Test-StagingPathSafety.ps1' })
        }
        @{
            Id      = 'offline-script-checks'
            Gate    = 'offline script checks'
            Always  = $true
            Reason  = 'its mutation pattern checks read product sources across the tree by computed paths, so a source edit can break one that no derivation sees'
            Entries = @('tests/Invoke-OfflineScriptChecks.ps1')
            Run     = @(@{ Ps1 = 'tests\Invoke-OfflineScriptChecks.ps1' })
        }
        @{
            Id      = 'parity-map-readers'
            Gate    = 'strict parity map readers'
            Entries = @('tools/ShimejiConvert.ValidationProbe/Invoke-Checks.ps1')
            Run     = @(@{ Ps1 = 'tools\ShimejiConvert.ValidationProbe\Invoke-Checks.ps1' })
        }
        @{
            # run_mutation_capture_checks.py discovers its modules by the glob test_mutation_*.py.
            Id      = 'mutation-unit-tests'
            Gate    = 'mutation-infrastructure unit tests'
            Entries = @('tests/run_mutation_capture_checks.py', 'tests/test_mutation_*.py')
            Run     = @(@{ Native = 'python'; Args = @('-X', 'utf8', '{RepoRoot}\tests\run_mutation_capture_checks.py') })
        }
        @{
            Id      = 'catalog-integrity'
            Gate    = 'catalog integrity'
            Entries = @('packaging/Test-ContentCatalogIntegrity.ps1')
            Run     = @(@{ Ps1 = 'packaging\Test-ContentCatalogIntegrity.ps1' })
        }
        @{
            Id      = 'backlog-criteria'
            Gate    = 'backlog closing criteria'
            Always  = $true
            Reason  = 'the closing criteria in BACKLOG.md name arbitrary repository files, read at run time, so any path can change a verdict'
            Entries = @('tests/Test-BacklogClosingCriteria.ps1')
            Run     = @(@{ Ps1 = 'tests\Test-BacklogClosingCriteria.ps1' })
        }
        @{
            Id      = 'companion-borders'
            Gate    = 'shipped companions border invariants'
            Entries = @('tests/companion-border-invariants.ps1')
            Run     = @(@{ Ps1 = 'tests\companion-border-invariants.ps1' })
        }
        @{
            # It scaffolds a module against ModuleKit and loads it in the built host, so it needs the build.
            Id      = 'module-template'
            Gate    = 'module template'
            Needs   = @('build')
            Entries = @('packaging/Test-ModuleTemplate.ps1', 'src/DesktopAICompanion_Portable.csproj', 'src/DesktopAICompanion.ModuleKit/DesktopAICompanion.ModuleKit.csproj')
            Run     = @(@{ Ps1 = 'packaging\Test-ModuleTemplate.ps1'; Params = @{ Configuration = 'Release' } })
        }
        @{
            Id      = 'module-selftests'
            Gate    = 'module self-tests (Test-ModuleSelfTests.ps1)'
            Needs   = @('build')
            Entries = @('tests/Test-ModuleSelfTests.ps1', 'build.ps1')
            Run     = @(@{ Ps1 = 'tests\Test-ModuleSelfTests.ps1' })
        }
        @{
            Id      = 'shimeji-convert'
            Gate    = 'shimeji converter (verify + selftest)'
            Entries = @('tests/Invoke-ShimejiConvertChecks.ps1')
            Run     = @(@{ Ps1 = 'tests\Invoke-ShimejiConvertChecks.ps1'; CountPrefix = 'SHIMEJI-SUITE-COUNT: ' })
        }
        @{
            Id      = 'change-scope'
            Gate    = 'not in the gate: build.yml''s scope job'
            InGate  = $false
            Entries = @('tests/Test-ChangeScope.ps1')
            Run     = @(@{ Ps1 = 'tests\Test-ChangeScope.ps1' })
        }
        @{
            Id      = 'changed-path-map'
            Gate    = 'not in the gate: this map''s own check'
            InGate  = $false
            Always  = $true
            Reason  = 'it fails when a tracked path maps to no suite or the committed map is stale, which any added, removed or moved file can cause'
            Entries = @('tests/Test-ChangedPathMap.ps1')
            Run     = @(@{ Ps1 = 'tests\Test-ChangedPathMap.ps1' })
        }
    )

    # Paths the derivation cannot place, or must not place alone. Select: suite ids, FULL (the full set) or ALWAYS-ONLY
    # (only the suites every range runs). ReadBy: scripts that read the paths in a way no name shows (a glob, a directory
    # walk); every suite that runs one of them is selected. Every rule must match a tracked path, every ReadBy script
    # must be run by some suite, and every rule says why.
    HandRules = @(
        @{
            Name   = 'the-selection-itself'
            Paths  = @('tests/run-gate.ps1', 'tests/ChangedPathMap.ps1', 'tests/Invoke-ChangedPathSuites.ps1', 'tests/changed-path-suites.psd1')
            Select = @('FULL')
            Reason = 'the gate defines the full set and these files decide the selection, so a change to them cannot be trusted to select for itself'
        }
        @{
            Name   = 'sdk-pin'
            Paths  = @('global.json')
            Select = @('FULL')
            Reason = 'global.json pins the SDK every project and every gate build compiles under'
        }
        @{
            Name   = 'git-attributes-and-ignores'
            Paths  = @('.gitattributes', '**/.gitignore')
            Select = @('FULL')
            Reason = 'they decide line endings for every file and which files git lists as untracked, which source-invariants, the privacy checks and this selection itself read'
        }
        @{
            Name   = 'every-project-file'
            Paths  = @('**/*.csproj')
            ReadBy = @('packaging/Test-ModulePublishFreshness.ps1', 'tests/runtime-hardening-selftest.ps1')
            Reason = 'both list every project by a recursive *.csproj search (Get-ChildItem -Recurse, git ls-files), so any project file can change their verdicts'
        }
        @{
            Name   = 'every-powershell-script'
            Paths  = @('**/*.ps1')
            ReadBy = @('tests/runtime-hardening-selftest.ps1')
            Reason = 'it lists every tracked and untracked-not-ignored *.ps1 with git ls-files and requires each to parse under both editions without PowerShell 7-only tokens or banned writers'
        }
        @{
            Name   = 'every-csharp-source'
            Paths  = @('**/*.cs')
            ReadBy = @('tests/runtime-hardening-selftest.ps1')
            Reason = 'it lists every *.cs with git ls-files for its source-text invariants (redirect scans, CLI runner copies and others)'
        }
        @{
            Name   = 'installer-wix-sources'
            Paths  = @('installer/*.wxs')
            ReadBy = @('tests/runtime-hardening-selftest.ps1')
            Reason = 'it reads installer\*.wxs by Get-ChildItem -Filter for the installer source invariants'
        }
        @{
            # Prose a gate script reads by name is placed by the derivation first; this rule only covers the rest.
            Name   = 'prose-and-records'
            Paths  = @('**/*.md', 'docs/**/*.txt', 'docs/**/*.csv', 'docs/images/**')
            Select = @('ALWAYS-ONLY')
            Reason = 'documentation, plans and audit records: no gate step reads them by glob (the module watch set excludes *.md), and backlog-criteria, which reads any file a criterion names, runs on every range'
        }
        @{
            Name   = 'installer-artwork'
            Paths  = @('installer/*.bmp', 'installer/*.png', 'installer/*.ico')
            Select = @('ALWAYS-ONLY')
            Reason = 'only the MSI build reads them (named in the installer .wxs sources), and no gate step builds the MSI'
        }
        @{
            Name   = 'shimeji-parity-oracle'
            Paths  = @('tools/ShimejiParity/**')
            Select = @('ALWAYS-ONLY')
            Reason = 'the Java oracle, its verifiers and the recording tools run only in the parity lane; the files a gate script does name (the comparer, the scenario packs) are placed by the derivation first'
        }
        @{
            Name   = 'manual-probes'
            Paths  = @('docs/agentflow/*.py', 'tests/agentbroker-vscode-editor-probe.test.cjs', 'tests/check_module_update_boundaries.py',
                       'tests/difftest-prompt-options.py', 'tests/run_claude_image_path_mutations.py', 'tests/shimeji-behaviour-soak.py',
                       'tests/test_agentflow_child_identity.py', 'tests/test_codex_tolerant_note_anchors.py', 'tests/test_installer_witness_grading.py',
                       'tests/test_pin_diagnostic_harness.py', 'tools/agentbroker/Test-AgentFlowHistoryDiff.py', 'tools/agentbroker/find-codex-smoke-metadata.py',
                       'tools/agentbroker/inspect-codex-source.mjs', 'tools/agentbroker/probe-codex-owner-ipc.mjs')
            Select = @('ALWAYS-ONLY')
            Reason = 'probes, soaks and lane harnesses run by hand: no gate script names them in code or prose and none reads them by glob, so a change to one reaches no gate suite'
        }
    )

    # Properties the project-file derivation may meet in an Include or Import. Value '{RepoRoot}' resolves the property
    # to the repository root; Skip marks a property whose paths are never repository input; Prefix applies the entry to
    # every property whose name starts with it. Any other property in an item or import degrades the map to the full set.
    MSBuildProperties = @{
        HostSourceRoot                            = @{ Value = '{RepoRoot}'; Reason = 'ShimejiConvert.ValidationProbe compiles the host validator from the tree that verify-map-readers.ps1 passes, a snapshot of this repository' }
        IntermediateOutputPath                    = @{ Skip = $true; Reason = 'obj output; the checked-in originals are declared separately (packaging/ModuleWatchSet.ps1 skips it too)' }
        BaseIntermediateOutputPath                = @{ Skip = $true; Reason = 'obj output, as IntermediateOutputPath' }
        Pkg                                       = @{ Skip = $true; Prefix = $true; Reason = 'GeneratePathProperty: always a NuGet package folder, never this repository' }
        _DesktopAICompanionProductInfoFile        = @{ Skip = $true; Reason = 'a file the host project generates under obj from ProductVersion.props' }
        _DesktopAICompanionCoreTestProductInfoFile = @{ Skip = $true; Reason = 'a file CoreTests generates under obj from ProductVersion.props' }
    }

    # Run-step tokens besides {RepoRoot}: the build output the gate's later sections read.
    RunTokens = @{
        OutputRoot = '{RepoRoot}\build\DesktopAICompanionPortable\bin\Release\x64'
        Exe        = '{RepoRoot}\build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe'
    }
}
