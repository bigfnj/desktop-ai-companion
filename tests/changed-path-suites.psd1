# The changed-path map's suites, hand rules and MSBuild properties (N-tests-changed-path-map-01). Read by
# tests\ChangedPathMap.ps1 as literal data, never run. A change to this file selects the full set.
@{
    # One suite per section of tests\run-gate.ps1, in its order, plus the two CI and lane checks the gate does not run.
    # Entries: the scripts and projects the suite runs; the derivation follows them. Run: how the runner runs it, the way
    # run-gate.ps1 does. Needs: suites whose output this one reads, listed above it, since the runner runs suites in
    # this order (a later, self or cyclic prerequisite is refused). Always: runs on every range, with the reason.
    # FollowEntries = $false: the entries map to the suite but are not read for names, with the reason.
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
            # run_mutation_capture_checks.py loads a fixed list of modules by bare name (loadTestsFromNames); the
            # derivation reads those names, so the modules are placed without a glob or a hand rule.
            Id      = 'mutation-unit-tests'
            Gate    = 'mutation-infrastructure unit tests'
            Entries = @('tests/run_mutation_capture_checks.py')
            Run     = @(@{ Native = 'python'; Args = @('-X', 'utf8', '{RepoRoot}\tests\run_mutation_capture_checks.py') })
        }
        @{
            Id      = 'landing-junction-temp'
            Gate    = 'landing Python checks under a junction TEMP'
            Entries = @('tests/run-landing-set.ps1')
            Run     = @(@{ Ps1 = 'tests\run-landing-set.ps1'; Params = @{ JunctionPythonOnly = $true } })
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
            Id            = 'changed-path-map'
            Gate          = 'not in the gate: this map''s own check'
            InGate        = $false
            FollowEntries = $false
            Reason        = 'its live case derives the map from every tracked file, so following it would place every path on it and run it on every range; it runs when its own test or the scratch-tree helper it loads changes, and in the full set, which a change to the library, the runner, this table or run-gate.ps1 selects'
            Entries       = @('tests/Test-ChangedPathMap.ps1', 'tests/OwnedTestTree.ps1')
            Run           = @(@{ Ps1 = 'tests\Test-ChangedPathMap.ps1' })
        }
    )

    # Paths the derivation cannot place, or must not place alone. Select: suite ids, FULL (the full set) or ALWAYS-ONLY
    # (only the suites every range runs). ReadBy: scripts that read the paths in a way no name shows (a glob, a directory
    # walk); every suite that runs one of them is selected. Every rule must match a tracked path, every ReadBy script
    # must be run by some suite, and every rule says why. Blanket: the rule places a whole type of file a gate step
    # reads, so a path it places alone is one the derivation may have missed; such a path must be listed in BlanketOnly
    # below.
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
            Name    = 'every-project-file'
            Paths   = @('**/*.csproj')
            ReadBy  = @('packaging/Test-ModulePublishFreshness.ps1', 'tests/runtime-hardening-selftest.ps1')
            Blanket = $true
            Reason  = 'both list every project by a recursive *.csproj search (Get-ChildItem -Recurse, git ls-files), so any project file can change their verdicts'
        }
        @{
            Name    = 'every-powershell-script'
            Paths   = @('**/*.ps1')
            ReadBy  = @('tests/runtime-hardening-selftest.ps1')
            Blanket = $true
            Reason  = 'it lists every tracked and untracked-not-ignored *.ps1 with git ls-files and requires each to parse under both editions without PowerShell 7-only tokens or banned writers'
        }
        @{
            Name    = 'every-csharp-source'
            Paths   = @('**/*.cs')
            ReadBy  = @('tests/runtime-hardening-selftest.ps1')
            Blanket = $true
            Reason  = 'it lists every *.cs with git ls-files for its source-text invariants (redirect scans, CLI runner copies and others)'
        }
        @{
            Name   = 'installer-wix-sources'
            Paths  = @('installer/*.wxs')
            ReadBy = @('tests/runtime-hardening-selftest.ps1')
            Reason = 'it reads installer\*.wxs by Get-ChildItem -Filter for the installer source invariants'
        }
        @{
            # Prose a gate script reads by name is placed by the derivation first; this rule only covers the rest. Not
            # Blanket: a document no gate step reads cannot cause an under-selection, so a path this rule alone places is
            # the expected state, not a possible miss (review R2).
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
            # By file type, not the whole folder (review T3): a .ps1 here is left to every-powershell-script alone, so a
            # new script is judged by BlanketOnly like any other, and a new file type is UNMAPPED until placed on purpose.
            Paths  = @('tools/ShimejiParity/**/*.java', 'tools/ShimejiParity/**/*.js', 'tools/ShimejiParity/**/*.json',
                       'tools/ShimejiParity/**/*.md', 'tools/ShimejiParity/**/*.py')
            Select = @('ALWAYS-ONLY')
            Reason = 'the Java oracle, its verifiers and the recording tools run only in the parity lane; the files a gate script does name (the comparer, the scenario packs) are placed by the derivation first, and the policy folder the host reads is placed by shimeji-parity-policy'
        }
        @{
            Name   = 'shimeji-parity-policy'
            Paths  = @('tools/ShimejiParity/policy/**')
            Select = @('product-selftests')
            Reason = 'the host''s --shimeji-window-selftest walks up from its build to tools/ShimejiParity/policy, grades REGISTRY.json against the embedded copy and runs the parity legs on inputs/** (src/dotNet/Shimeji/ShimejiWindowSelfTest.Policy.cs, PolicyInstalledFolder and the copy after it)'
        }
        @{
            Name   = 'changed-path-map-workflow'
            Paths  = @('.github/workflows/changed-path-map.yml', '.github/workflows/changed-path-map-problems.yml')
            Select = @('changed-path-map')
            Reason = 'only CI reads them, to run tests/Test-ChangedPathMap.ps1 and the runner''s -ListOnly; that check, whose case unfiltered-problems-workflow reads the second, is the nearest local test of a change to them'
        }
        @{
            Name   = 'manual-probes'
            Paths  = @('docs/agentflow/*.py', 'tests/agentbroker-vscode-editor-probe.test.cjs', 'tests/check_module_update_boundaries.py',
                       'tests/difftest-prompt-options.py', 'tests/run_claude_image_path_mutations.py', 'tests/shimeji-behaviour-soak.py',
                       'tests/test_agentflow_child_identity.py', 'tools/agentbroker/Test-AgentFlowHistoryDiff.py', 'tools/agentbroker/find-codex-smoke-metadata.py',
                       'tools/agentbroker/inspect-codex-source.mjs', 'tools/agentbroker/probe-codex-owner-ipc.mjs')
            Select = @('ALWAYS-ONLY')
            Reason = 'probes, soaks and lane harnesses run by hand: no gate script names them in code or prose and none reads them by glob, so a change to one reaches no gate suite'
        }
    )

    # Paths placed by Blanket rules alone, as recorded when the list was last reviewed. The runner and
    # Test-ChangedPathMap.ps1 fail on any other such path, so a new script or project the derivation does not reach is
    # placed on purpose: derive it (name it from a suite's scripts), give it a hand rule, or add it here.
    BlanketOnly = @(
        'packaging/Install-LockedWixToolchain.ps1'
        'packaging/New-AgentBrokerIcon.ps1'
        'tests/Measure-AgentBrokerCoordination.ps1'
        'tests/Measure-CiJobBudget.ps1'
        # Prepared by hand for gallery guard mutations. The gate only parses this helper with the other PowerShell scripts.
        'tests/New-GalleryFileLinkFixture.ps1'
        'tests/Test-AgentBrokerFixtureReadinessMutations.ps1'
        'tests/Test-CodexTransportSummary.ps1'
        'tests/Test-GateCacheCleanup.ps1'
        'tests/Test-InstallerCompilerEnvironment.ps1'
        'tests/module-window-soak.ps1'
        'tools/AgentBroker.McpTransportProbe/AgentBroker.McpTransportProbe.csproj'
        # Run only in the parity lane; judged here since shimeji-parity-oracle stopped matching .ps1 (review T3).
        'tools/ShimejiParity/oracle/Invoke-Oracle.ps1'
        'tools/ShimejiParity/oracle/Test-OracleIsolation.ps1'
        'tools/ShimejiParity/oracle/Test-OraclePaths.ps1'
        'tools/agentbroker/Get-CodexTransportSummary.ps1'
        'tools/agentbroker/Inspect-CodexCodeEngine.ps1'
        'tools/agentbroker/Measure-TestArtifacts.ps1'
        'tools/agentbroker/Test-AgentBrokerFirewall.ps1'
        'tools/agentbroker/Test-AgentBrokerPeerAuthentication.ps1'
        'tools/agentbroker/Test-CodexOwnerConnection.ps1'
        'tools/agentbroker/Test-ControlStatus.ps1'
        'tools/agentbroker/inspect-codex-ipc-security.ps1'
        'tools/agentbroker/inspect-native-processes.ps1'
        'tools/agentbroker/inspect-test-dialog.ps1'
    )

    # Placements that must hold. The map stays consistent with itself when a placement silently disappears (a script
    # rewritten so the reader no longer sees a name), so these pairs are checked by Test-ChangedPathMap.ps1's live case.
    Expect = @(
        @{ Path = 'src/DesktopAICompanion_Portable.csproj'; Suites = @('build', 'product-selftests', 'module-selftests'); Reason = 'build.ps1 builds the host project and both self-test suites run what it builds (review M2)' }
        @{ Path = 'tests/test_pin_diagnostic_harness.py'; Suites = @('mutation-unit-tests'); Reason = 'run_mutation_capture_checks.py loads it by bare module name (review M1)' }
        @{ Path = 'tests/test_codex_tolerant_note_anchors.py'; Suites = @('mutation-unit-tests'); Reason = 'run_mutation_capture_checks.py loads it by bare module name (review M1)' }
        @{ Path = 'tests/test_installer_witness_grading.py'; Suites = @('mutation-unit-tests'); Reason = 'run_mutation_capture_checks.py loads it by bare module name (review M1)' }
        @{ Path = 'tests/Test-OfflineDispatchExitCodes.ps1'; Suites = @('offline-script-checks'); Reason = 'Test-OfflineScriptCheckDispatch.ps1 runs it in-process' }
        @{ Path = 'tools/ShimejiParity/policy/REGISTRY.json'; Suites = @('product-selftests'); Reason = 'the host''s Shimeji window self-test reads it (review L1)' }
        @{ Path = 'tests/run-gate.ps1'; Select = 'FULL'; Reason = 'the gate defines the full set (review N4)' }
        @{ Path = 'tests/ChangedPathMap.ps1'; Select = 'FULL'; Reason = 'the library decides the selection (review N4)' }
        @{ Path = 'tests/Invoke-ChangedPathSuites.ps1'; Select = 'FULL'; Reason = 'the runner decides the selection (review N4)' }
        @{ Path = 'tests/changed-path-suites.psd1'; Select = 'FULL'; Reason = 'this table decides the selection (review N4)' }
        @{ Path = 'tests/Test-ChangedPathMap.ps1'; Suites = @('changed-path-map'); Reason = 'the map''s own check runs when it changes (review M4)' }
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
        _AgentBrokerVersionFile                   = @{ Skip = $true; Reason = 'a file packaging/AgentBrokerReleaseProvenance.props generates under obj ($(IntermediateOutputPath)AgentBrokerVersion.g.cs) from packaging/AgentBrokerVersion.props' }
    }

    # Run-step tokens besides {RepoRoot}: the build output the gate's later sections read.
    RunTokens = @{
        OutputRoot = '{RepoRoot}\build\DesktopAICompanionPortable\bin\Release\x64'
        Exe        = '{RepoRoot}\build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe'
    }
}
