#!/usr/bin/env python3
"""Mutation cases for offline script checks that no other harness runs (N-guards-unharnessed-scripts-01).

tests/Test-ModuleAssertionContracts.ps1, tests/Test-IsolatedDotnetEnvironment.ps1, tests/Test-ModulePublishFreshnessRules.ps1
and tests/Test-InstallerNativeCheckTimeout.ps1 run in the offline runner and the gate, but no mutation harness ran them, so
their checks had been seen to fail only by hand (the burn-down's hand legs live in its commit messages). Each case here
breaks one thing such a script checks, runs that script alone in a fresh child of the named edition, and grades it:

    FIRED     the child exited non-zero and the one line it threw names the case's expected label;
    WRONG     it exited non-zero for some other reason (that line is printed);
    SURVIVED  it exited 0, so the check did not notice the mutation.

The child is `-Command` with a try/catch around the script, so its thrown message arrives as ONE line starting
MUTATION-CHILD-THREW: in either edition, never word-wrapped at the console's width or wrapped in ANSI colour. A Windows
PowerShell 5.1 child gets Windows PowerShell's own module path (the windows_powershell_env shape of the sibling
harnesses), so the shell that started the harness cannot decide whether 5.1 can autoload Get-FileHash. Before any case,
every (script, edition) pair the selection names runs once unmutated and must pass, or the run is refused: a mutation
graded against a script that already fails grades nothing.

Restore is byte-exact from the bytes read before the mutant was written, recorded on disk first (tests/mutation_journal.py)
so a hard kill cannot strand a mutant; the next run's first act puts it back.

    python tests/mutate-offline-scripts.py [--only=<substring>]
    python tests/mutate-offline-scripts.py --check-patterns

--only selects cases by name, case-insensitively; a selection that matches nothing is refused (exit 2). --check-patterns
counts every case's pattern in its file and runs nothing; tests/Invoke-OfflineScriptChecks.ps1 runs it on every gate.
Measured 2026-11-29 on this box, one case at a time: 4 to 40 s apiece, the native-check timeout script the longest (its
synthetic checker waits out a 10 s bound in each run).
"""

import argparse
import io
import os
import sys

from mutation_journal import JournalError, RestoreJournal, journal_path, repaired_loaded_module
from mutation_process import run_text, utf8_stdio

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TESTS = os.path.join(REPO, "tests")
MODULE_CHECK = "Test-ModulePublishCommit.ps1"
MODULE_CLEANUP = "Test-ModulePublishCommitCleanup.ps1"
MODULE_FIXTURE = "ModuleCommitFixture.ps1"
CHILD_MARKER = "MUTATION-CHILD-THREW: "
EDITIONS = {"pwsh": "pwsh", "desktop": "powershell.exe"}
JOURNAL = None
# The restore record's path, named here so a test can give a run a private one (tests/test_mutation_pattern_checks.py).
JOURNAL_PATH = journal_path(__file__)


def read(path):
    with io.open(path, "rb") as handle:
        return handle.read()


def write(path, data):
    with io.open(path, "wb") as handle:
        handle.write(data)


def line_ending_variant(base, old, new):
    """The (old, new) pair whose line endings match the file: every pattern here is written with LF, and the working
    tree may hold the file with CRLF (the same rule as tests/mutate-hardening-guards.py)."""
    if base.count(old) == 1:
        return old, new
    as_crlf = lambda b: b.replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
    crlf_old, crlf_new = as_crlf(old), as_crlf(new)
    if base.count(crlf_old) == 1:
        return crlf_old, crlf_new
    return old, new


# (name, file mutated, old bytes, new bytes, script run, edition, expected label). The script throws at its first failing
# check, so the expected label is the one check the mutation must break.
CASES = tuple(
    ("tests-followups: the Documents watch reveals its parent path (%s)" % edition,
     os.path.join(TESTS, "Test-ModuleSelfTests.ps1"),
     b"DOCUMENTS WATCH: $watchLabel is watched", b"DOCUMENTS WATCH: $watchPath $watchLabel is watched",
     os.path.join(TESTS, "Test-ModuleAssertionContracts.ps1"), edition,
     "ModuleAssertionContracts: MODULE_DOCUMENTS_WATCH_PATH_PRIVACY")
    for edition in ("desktop", "pwsh")
) + (
    (
        "pack-1207: version reader accepts later setters",
        os.path.join(REPO, "packaging", "ModulePayloadVersion.cs"),
        b"        if (CountVersionWrites(pe, metadata) != versions.Count)\n"
        b'            throw new InvalidDataException("ModuleInfo.Version is written outside the recognized Info initializer.");\n',
        b"",
        os.path.join(TESTS, "Test-ModulePublishFreshnessRules.ps1"), "desktop",
        "FRESHNESS_RULES_MODULE_ZIP_VERSION_REASSIGN:",
    ),
    (
        "pack-1207: provenance stale permissions helper receipt",
        os.path.join(REPO, "packaging", "AgentBrokerReleaseOutput.ps1"),
        b" -and (Get-ABPFileHash (Join-Path $PSScriptRoot 'ModulePublishContract.ps1')) -ceq $record.modulePublishContractSha256",
        b"",
        os.path.join(TESTS, "Test-AgentBrokerReleaseProvenanceRules.Producer.ps1"), "pwsh",
        "PROVENANCE_RULES_HELPER_STALE_RECEIPT",
    ),
    (
        "pack-1207: provenance dirty permissions helper",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        b", 'packaging/ModulePublishContract.ps1')", b")",
        os.path.join(TESTS, "Test-AgentBrokerReleaseProvenanceRules.Producer.ps1"), "pwsh",
        "PROVENANCE_RULES_HELPER_UNCOMMITTED_SOURCE",
    ),
    (
        "pack-1207: provenance helper write during parsing",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        b"[IO.FileAccess]::Read, [IO.FileShare]::Read)", b"[IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)",
        os.path.join(TESTS, "Test-AgentBrokerReleaseProvenanceRules.Producer.ps1"), "pwsh",
        "PROVENANCE_RULES_HELPER_HELD_THROUGH_PARSE",
    ),
    (
        "pack-1207: E-D04 re-pin help promises protection for every reopen",
        os.path.join(REPO, "tools", "agentbroker", "Invoke-AgentBrokerRepinCheck.ps1"),
        b"    run's eligible builds. It preserves unmarked drafts and resumes an interrupted close on retry.\n"
        b"    Reopening a marked draft at or after the bot's first supersession comment on that draft for the same\n"
        b"    product protects it from cleanup. Closing and reopening to trigger a build follows the same rule.\n"
        b"    A reopen before that comment leaves the draft eligible for cleanup.\n",
        b"    run's eligible builds. It preserves unmarked and reopened drafts and resumes an interrupted close on retry.\n",
        os.path.join(TESTS, "Test-AgentBrokerRepinHelp.ps1"), "pwsh",
        "REPIN_REOPEN_HELP:",
    ),
    (
        "petload r2: accept any NOT RUN as a valid shard verdict",
        os.path.join(REPO, "tools", "agentbroker", "Invoke-MutationShards.ps1"),
        b"        elseif ($row.Groups['outcome'].Value -ceq 'NOT RUN' -and $id -cin $allowedWithheld) {\n            Assert-Fixed ($row.Groups['details'].Value.Contains('DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1')) 'withheld_reason_invalid'\n",
        b"        elseif ($row.Groups['outcome'].Value -ceq 'NOT RUN') {\n",
        os.path.join(TESTS, "Test-MutationShardRemainder.ps1"), "pwsh",
        "gallery skip cannot excuse another planned case",
    ),
    (
        "isolated gate allows MSBuild nodes to outlive its private SDK home",
        os.path.join(TESTS, "Invoke-IsolatedGate.ps1"),
        b"    MSBUILDDISABLENODEREUSE = '1'\n", b"",
        os.path.join(TESTS, "Test-IsolatedDotnetEnvironment.ps1"), "pwsh",
        "Test-IsolatedDotnetEnvironment.ps1: Gate child requires MSBUILDDISABLENODEREUSE=1 before SDK",
    ),
    (
        "1201-f-c17: an empty host marker passes on its verdict alone",
        os.path.join(TESTS, "Invoke-SelfTests.ps1"),
        b"if ($count -lt $minimum) { return",
        b"if ($false) { return",
        os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "pwsh",
        "HOST_VERDICT_ONLY_MARKER_REFUSED",
    ),
    # ---- lane 1129-tools ----
    # Test-ModuleAssertionContracts.ps1 guards HarnessOutput.ps1's module counter reader: two counters from one module must
    # be refused, since either could be the stale one.
    (
        "1129-tools: two module assertion counters are accepted again",
        os.path.join(TESTS, "HarnessOutput.ps1"),
        b"    if ($summaries.Count -gt 1) { throw \"HarnessOutput.ps1: $Id reported multiple module assertion counters.\" }\n",
        b"    if ($summaries.Count -gt 2) { throw \"HarnessOutput.ps1: $Id reported multiple module assertion counters.\" }\n",
        os.path.join(TESTS, "Test-ModuleAssertionContracts.ps1"), "pwsh",
        "ModuleAssertionContracts: MODULE_DUPLICATE_COUNTER_REFUSED",
    ),
    # Test-IsolatedDotnetEnvironment.ps1 guards Invoke-IsolatedGate.ps1's run reservation: an id whose run root already
    # exists must be passed over, never reused (its TEMP would then be deleted recursively at the end of the run).
    (
        "1129-tools: the isolated gate reuses an id whose run root exists",
        os.path.join(TESTS, "Invoke-IsolatedGate.ps1"),
        b"        if ([IO.Directory]::Exists($root) -or [IO.File]::Exists($root) -or [IO.Directory]::Exists($temp) -or [IO.File]::Exists($temp)) { continue }\n",
        b"        if ([IO.Directory]::Exists($temp) -or [IO.File]::Exists($temp)) { continue }\n",
        os.path.join(TESTS, "Test-IsolatedDotnetEnvironment.ps1"), "pwsh",
        "Test-IsolatedDotnetEnvironment.ps1: the reservation passes over an id whose run root or TEMP exists and takes the next",
    ),
    # Test-ModulePublishFreshnessRules.ps1 guards the STALE remedy in packaging/Test-ModulePublishFreshness.ps1: an
    # -ModuleId spelled AgentBroker must still get the bound provenance route, never the plain rebuild. Run under Windows
    # PowerShell 5.1, the edition the gate's in-process call uses.
    (
        "1129-tools: the AgentBroker STALE remedy is matched case-sensitively",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b"    $plain = @($StaleIds | Where-Object { $_ -ine 'agentbroker' })\n"
        b"    $bound = @($StaleIds | Where-Object { $_ -ieq 'agentbroker' })\n",
        b"    $plain = @($StaleIds | Where-Object { $_ -cne 'agentbroker' })\n"
        b"    $bound = @($StaleIds | Where-Object { $_ -ceq 'agentbroker' })\n",
        os.path.join(TESTS, "Test-ModulePublishFreshnessRules.ps1"), "desktop",
        "FRESHNESS_RULES_G2_CASING: an -ModuleId spelled AgentBroker still gets the bound route",
    ),
    # Test-InstallerNativeCheckTimeout.ps1 guards the actual native-check wrapper in Test-InstallerShutdown.ps1: a checker
    # that timed out must never be recorded as passing, even when it printed the healthy markers first.
    (
        "1129-tools: the native-check wrapper records a timed-out checker's markers",
        os.path.join(TESTS, "Test-InstallerShutdown.ps1"),
        b"    if ($checkResult.TimedOut) { throw \"Native shutdown check timed out: $Name.\" }\n",
        b"    if ($false) { throw \"Native shutdown check timed out: $Name.\" }\n",
        os.path.join(TESTS, "Test-InstallerNativeCheckTimeout.ps1"), "desktop",
        "Test-InstallerNativeCheckTimeout.ps1: fake: actual wrapper refuses successful markers from a timed-out checker",
    ),
    # ---- lane 1201-fa ---- the codexA source review (marathon-1201). Named "1201-fa: F-A<n>: ..." for one --only.
    # F-A5: the manual publish's catalog guard reads the ZIP alone again, so a metadata-only modules.json edit goes on to
    # the catalog uncommitted (the 84f82dc2 guard put back).
    (
        "1201-fa: F-A5: the catalog guard ignores an uncommitted modules.json again",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        b"    return @(Invoke-Git @('-C', $Repository, 'status', '--porcelain', '--', $ZipRelativePath, 'modules-dist/modules.json') 'git status payload')\n",
        b"    return @(Invoke-Git @('-C', $Repository, 'status', '--porcelain', '--', $ZipRelativePath) 'git status payload')\n",
        os.path.join(TESTS, "Test-ModulePublishCommit.ps1"), "desktop",
        "MODULE_COMMIT_GUARD_MANIFEST",
    ),
    # F-A5 rework (Codex A's review of 1e8527b1): the publisher's guard assignment loses its @(...) again, so none or one
    # uncommitted path reaches $status.Count as $null or a lone string and throws under StrictMode Latest. Both editions.
    (
        "1201-fa: F-A5: the publisher's guard result is unwrapped again (Windows PowerShell)",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        b"    $status = @(Get-UncommittedPayloadPaths $repoRoot $zipRelPath)\n",
        b"    $status = Get-UncommittedPayloadPaths $repoRoot $zipRelPath\n",
        os.path.join(TESTS, "Test-ModulePublishCommit.ps1"), "desktop",
        "MODULE_COMMIT_CALLER_GUARD",
    ),
    (
        "1201-fa: F-A5: the publisher's guard result is unwrapped again (PowerShell 7)",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        b"    $status = @(Get-UncommittedPayloadPaths $repoRoot $zipRelPath)\n",
        b"    $status = Get-UncommittedPayloadPaths $repoRoot $zipRelPath\n",
        os.path.join(TESTS, "Test-ModulePublishCommit.ps1"), "pwsh",
        "MODULE_COMMIT_CALLER_GUARD",
    ),
    # F-A6: release.yml grades CoreTests by its exit code alone again, so a run that lost groups and exited 0 publishes.
    (
        "1201-fa: F-A6: release.yml stops applying the CoreTests group floor",
        os.path.join(REPO, ".github", "workflows", "release.yml"),
        b"              try { $null = Assert-CoreRegressionSummary $coreOutput }\n",
        b"              try { }\n",
        os.path.join(TESTS, "Test-HarnessOutputContracts.ps1"), "desktop",
        "CORE_RELEASE_ACTUAL_CALLER_REFUSES_148_UNDER_EXIT_0",
    ),
    # F-A9: build.ps1 stays in the caller's directory again, so the muxer reads the CALLER's global.json for --version,
    # restore and build. The mutant keeps the try/finally balanced and pushes the location it already had.
    (
        "1201-fa: F-A9: build.ps1 runs dotnet from the caller's directory again (Windows PowerShell)",
        os.path.join(REPO, "build.ps1"),
        b"Push-Location -LiteralPath $repoRoot\ntry {\n$dotnet = Resolve-DotnetCli\n",
        b"Push-Location -LiteralPath (Get-Location).Path\ntry {\n$dotnet = Resolve-DotnetCli\n",
        os.path.join(TESTS, "Test-BuildSdkPin.ps1"), "desktop",
        "BUILD_SDK_PIN_CALLER_CWD",
    ),
    (
        "1201-fa: F-A9: build.ps1 runs dotnet from the caller's directory again (PowerShell 7)",
        os.path.join(REPO, "build.ps1"),
        b"Push-Location -LiteralPath $repoRoot\ntry {\n$dotnet = Resolve-DotnetCli\n",
        b"Push-Location -LiteralPath (Get-Location).Path\ntry {\n$dotnet = Resolve-DotnetCli\n",
        os.path.join(TESTS, "Test-BuildSdkPin.ps1"), "pwsh",
        "BUILD_SDK_PIN_CALLER_CWD",
    ),
    (
        "F-C19: release notes revert to a signing claim for the whole build",
        os.path.join(REPO, ".github", "workflows", "release.yml"),
        b'$notesLine = "$signedWord x64 host binaries and MSI for $tag. The module-author NuGet packages are unsigned.',
        b'$notesLine = "$signedWord x64 build for $tag.',
        os.path.join(TESTS, "Test-ReleaseNotesRefresh.ps1"), "pwsh",
        "RELEASE_NOTES_CREATE",
    ),
    (
        "F-C19: historical managed signing lines lose recognition",
        os.path.join(REPO, ".github", "workflows", "release.yml"),
        b"x64 (?:build for ' + $escapedTag",
        b"x64 (?:discontinued template for ' + $escapedTag",
        os.path.join(TESTS, "Test-ReleaseNotesRefresh.ps1"), "desktop",
        "RELEASE_NOTES_LEGACY_MANAGED_LINE",
    ),
    # F-A10: a rerun of an existing release replaces the assets and leaves the notes alone again, so "Unsigned" stays over
    # signed assets (or "Signed" over unsigned ones).
    (
        "1201-fa: F-A10: a rerun leaves the old signing line over the new assets again",
        os.path.join(REPO, ".github", "workflows", "release.yml"),
        b"          if ($existed) {\n",
        b"          if ($false) {\n",
        os.path.join(TESTS, "Test-ReleaseNotesRefresh.ps1"), "pwsh",
        "RELEASE_NOTES_RERUN_REFRESHED",
    ),
    # F-A10: a failed upload no longer stops the step before the refresh, so the notes are rewritten for assets that were
    # never replaced (the reviewer's "leaves the prior notes truthful" control).
    (
        "1201-fa: F-A10: a failed upload goes on to rewrite the notes",
        os.path.join(REPO, ".github", "workflows", "release.yml"),
        b"          if ($LASTEXITCODE -ne 0) {\n            throw (\"gh release upload failed (exit $LASTEXITCODE).",
        b"          if ($false) {\n            throw (\"gh release upload failed (exit $LASTEXITCODE).",
        os.path.join(TESTS, "Test-ReleaseNotesRefresh.ps1"), "desktop",
        "RELEASE_NOTES_UPLOAD_FAILURE_KEEPS_NOTES",
    ),
    # F-A10 rework (Codex A's review of b08e90d6): the refresh rewrites a quoted copy of the old line in the rest of the notes
    # again, so a maintainer's fenced example of an earlier release changes with the managed first line.
    (
        "1201-fa: F-A10: the refresh rewrites a quoted earlier line again",
        os.path.join(REPO, ".github", "workflows", "release.yml"),
        b"            $refreshed = if ($firstIsManaged) { $notesLine + $head.Groups['rest'].Value }\n",
        b"            $refreshed = if ($firstIsManaged) { $notesLine + $head.Groups['rest'].Value.Replace($head.Groups['first'].Value, $notesLine) }\n",
        os.path.join(TESTS, "Test-ReleaseNotesRefresh.ps1"), "pwsh",
        "RELEASE_NOTES_HISTORICAL_EXAMPLE_KEPT",
    ),
    # F-A10 rework: the managed line is looked for on every line again, so notes whose only signing text is a quoted example
    # are treated as carrying the managed line: their first line is overwritten and no release-level line is added.
    (
        "1201-fa: F-A10: a quoted example counts as the managed line again",
        os.path.join(REPO, ".github", "workflows", "release.yml"),
        b"            $firstIsManaged = $head.Groups['first'].Value -cmatch $managedLine\n",
        b"            $firstIsManaged = @($body -split '\\r?\\n' | Where-Object { $_ -cmatch $managedLine }).Count -gt 0\n",
        os.path.join(TESTS, "Test-ReleaseNotesRefresh.ps1"), "desktop",
        "RELEASE_NOTES_ONLY_EXAMPLE_PREPENDED",
    ),
) + tuple(
    # F-L06 uses Windows file sharing and depends on how each PowerShell edition surfaces cleanup errors.
    ("1201-fl06: %s (%s)" % (description, edition), os.path.join(TESTS, target),
     old, new, os.path.join(TESTS, checker), edition, label)
    for description, target, old, new, checker, label in (
        ("cleanup gives up on its first sharing violation", MODULE_FIXTURE,
         b"            if ($remaining -le 0) { return $false }\n", b"            return $false\n",
         MODULE_CHECK, "MODULE_COMMIT_CLEANUP_RETRY:"),
        ("cleanup claims success after a sleep without removing the fixture", MODULE_FIXTURE,
         b"            Start-Sleep -Milliseconds ([int][Math]::Min([long]100, $remaining))\n",
         b"            Start-Sleep -Milliseconds ([int][Math]::Min([long]100, $remaining))\n            return $true\n",
         MODULE_CHECK, "MODULE_COMMIT_CLEANUP_RETRY:"),
        # A filesystem supporting POSIX delete semantics unlinks the name while this handle stays open. Where a
        # delete-pending name prevents removing its directory, the row grades WRONG rather than claiming a witness.
        ("the held file grants delete sharing and no retry occurs", MODULE_CHECK,
         b"(Join-Path $retryFixture 'held'), 'CreateNew', 'Write', 'None')",
         b"(Join-Path $retryFixture 'held'), 'CreateNew', 'Write', 'Delete')",
         MODULE_CHECK, "MODULE_COMMIT_CLEANUP_RETRY_WITNESS"),
        ("cleanup throws when its retry deadline expires", MODULE_FIXTURE,
         b"            if ($remaining -le 0) { return $false }\n", b"            if ($remaining -le 0) { throw }\n",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_PERSISTENT_VERDICT"),
        ("cleanup cuts the sharing deadline to a tenth of a second", MODULE_FIXTURE,
         b"$script:ModuleCommitRetrySeconds = 2\n", b"$script:ModuleCommitRetrySeconds = 0.1\n",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_PERSISTENT_ELAPSED"),
        ("cleanup stretches the sharing deadline to nine seconds", MODULE_FIXTURE,
         b"$script:ModuleCommitRetrySeconds = 2\n", b"$script:ModuleCommitRetrySeconds = 9\n",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_PERSISTENT_ELAPSED"),
        ("cleanup silently retains a persistently locked fixture", MODULE_FIXTURE,
         b'            Write-Warning -WarningAction Continue ("MODULE_COMMIT_CLEANUP_FAILED: sharing violation persisted for $script:ModuleCommitRetrySeconds seconds. Retained: " + $Path)\n',
         b"", MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_PERSISTENT_EVIDENCE"),
        ("cleanup retries ownership and other non-sharing errors", MODULE_FIXTURE,
         b"            if ($cause -isnot [IO.IOException] -or $cause.HResult -ne -2147024864) { throw }\n", b"",
         MODULE_CHECK, "MODULE_COMMIT_CLEANUP_SCOPE"),
        ("a cleanup refusal replaces the failing check", MODULE_CHECK,
         b"    $checksFailed = $true\n", b"    $checksFailed = $false\n",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_ORIGINAL_FAILURE"),
        ("a cleanup refusal is swallowed after the checks passed", MODULE_FIXTURE,
         b"        if (-not $HadFailure) { throw }\n", b"",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_GREEN_REFUSAL"),
        ("the cleanup suite's own finally removes its scratch without retry", MODULE_CLEANUP,
         b"finally { Complete-ModuleCommitFixture $scratch $parent $failed -Prefix 'dac-commit-cleanup-' }",
         b"finally { Complete-OwnedTestTree $scratch $parent $failed }",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_SUITE_RETRY"),
        ("the publisher checker's own finally removes its repository without retry", MODULE_CHECK,
         b"    Complete-ModuleCommitFixture $fixture $parent $checksFailed\n",
         b"    Complete-OwnedTestTree $fixture $parent $checksFailed\n",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_PERSISTENT_VERDICT"),
        ("scratch is created in process TEMP instead of the test checkout artifacts", MODULE_FIXTURE,
         b"    $parent = Assert-OwnedTestPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts')\n",
         b"    $parent = Assert-OwnedTestPath ([IO.Path]::GetTempPath())\n",
         MODULE_CLEANUP, "MODULE_COMMIT_CLEANUP_ARTIFACTS"),
        ("a missing inner repository can discover the outer checkout", MODULE_CHECK,
         b"    $env:GIT_CEILING_DIRECTORIES = $parent\n", b"",
         MODULE_CLEANUP, "MODULE_COMMIT_GIT_CEILING_CASE:"),
        ("the checker does not restore the caller discovery ceiling", MODULE_CHECK,
         b"    $env:GIT_CEILING_DIRECTORIES = $callerCeiling\n", b"",
         MODULE_CLEANUP, "MODULE_COMMIT_GIT_RESTORE_CASE:"),
        ("inherited hook routing survives in fixture Git calls", MODULE_CHECK,
         b"    foreach ($name in $localGitVariables) {\n"
         b"        $value = [Environment]::GetEnvironmentVariable($name)\n"
         b"        if ($null -ne $value) {\n"
         b"            $gitEnvironment[$name] = $value\n"
         b"            Microsoft.PowerShell.Management\\Remove-Item -LiteralPath ('Env:' + $name)\n"
         b"        }\n    }\n", b"", MODULE_CLEANUP, "MODULE_COMMIT_GIT_DECOY_CASE:"),
        ("an unignored fixture is allowed to initialize", MODULE_CHECK,
         b"    $null = Invoke-Git @('-C', $checkout, 'check-ignore', '-q', '--', $fixture) 'MODULE_COMMIT_GIT_IGNORE: require the checkout to ignore the fixture'\n",
         b"", MODULE_CLEANUP, "MODULE_COMMIT_GIT_IGNORE_CASE:"),
        ("fixture initialization accepts external metadata via a gitfile", MODULE_CHECK,
         b"    if (-not [IO.Directory]::Exists((Join-Path $fixture '.git'))) { throw 'MODULE_COMMIT_GIT_METADATA: expected a private .git directory.' }\n",
         b"", MODULE_CLEANUP, "MODULE_COMMIT_GIT_METADATA_CASE:"),
        ("fixture initialization accepts a different worktree root", MODULE_CHECK,
         b"    if ([IO.Path]::GetFullPath([string]$top) -ine $fixture) { throw 'MODULE_COMMIT_GIT_TOPLEVEL: Git resolved outside the fixture.' }\n",
         b"", MODULE_CLEANUP, "MODULE_COMMIT_GIT_TOPLEVEL_CASE:"),
    )
    for edition in ("desktop", "pwsh")
) + tuple(
    ("dispatch exit: %s must clear the child failure (%s)" % (target, edition), os.path.join(TESTS, target),
     b"\nexit 0\n", b"\n", os.path.join(TESTS, "Test-OfflineDispatchExitCodes.ps1"), edition,
     "OFFLINE_WRAPPER_EXIT: %s forwarded exit 17." % target)
    for target in ("Test-OfflineScriptCheckDispatch.ps1", "Test-BuildSdkPin.ps1",
                   "Test-HarnessOutputContracts.ps1", "Test-ReleaseNotesRefresh.ps1")
    for edition in ("desktop", "pwsh")
)


CASES += tuple(
    ("dispatch nested: %s ignores its child verdict (%s)" % (caller, edition), os.path.join(TESTS, caller),
     ("Invoke-CheckedHarnessScript -Path (Join-Path $PSScriptRoot '%s') -SummaryName '%s'" %
      (child, summary)).encode("ascii"),
     ("& (Join-Path $PSScriptRoot '%s')" % child).encode("ascii"),
     os.path.join(TESTS, "Test-OfflineDispatchExitCodes.ps1"), edition,
     "NESTED_SUITE_VERDICT: %s failed to reject nonzero for %s." % (caller, child))
    for caller, child, summary in (
        ("Test-HarnessOutputContracts.ps1", "Test-ModuleAssertionContracts.ps1", "ModuleAssertionChecks"),
        ("Test-OfflineScriptCheckDispatch.ps1", "Test-OfflineDispatchExitCodes.ps1", "OfflineDispatchExitCodeChecks"),
    )
    for edition in ("desktop", "pwsh")
)


CASES += tuple(
    ("dispatch nested: " + name + " (%s)" % edition, os.path.join(TESTS, "HarnessOutput.ps1"),
     old, new, os.path.join(TESTS, "Test-OfflineDispatchExitCodes.ps1"), edition,
     "NESTED_SUITE_VERDICT: Test-HarnessOutputContracts.ps1 failed to reject %s for Test-ModuleAssertionContracts.ps1." % sample)
    for name, old, new, sample in (
        ("a child omits its passing summary", b"if ($summaryCount -ne 1 -or -not $positive) {", b"if ($false) {", "missing"),
        ("an implicit return inherits success", b"$global:LASTEXITCODE = $null", b"$global:LASTEXITCODE = 0", "no explicit exit"),
    )
    for edition in ("desktop", "pwsh")
)


CASES += tuple(
    ("tests-followups-r2: %s (%s)" % (name, edition), os.path.join(TESTS, target), old, new,
     os.path.join(TESTS, suite), edition, expected)
    for name, target, old, new, suite, expected in (
        ('missing alias hidden behind extra checks', 'Invoke-OfflineScriptChecks.ps1',
         b'$reportedRan -cne $expectedRan -or ',
         b'',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment dispatch summary contract failed: unconditional count hides missing alias.'),
        ('independent alias capability check dropped', 'Invoke-OfflineScriptChecks.ps1',
         b'return $reportedRan -ceq (Get-ChildEnvironmentAvailableAliases)',
         b'return $true',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment dispatch summary contract failed: available alias skipped, skips=8.3 directory alias.'),
        ('short folder leaf mistaken for a full alias', 'Test-SelfTestChildEnvironment.ps1',
         b'$short = $Folder.ShortPath',
         b'$short = $Folder.ShortName',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment contract: the 8.3 probe uses the full short directory path.'),
        ('fallback validator false is ignored', 'SelfTestChildEnvironment.ps1',
         b'if (-not (Test-SelfTestDataRoot $path $defaults -MarkerDirectory $MarkerDirectory)) {',
         b'if ((-not (Test-SelfTestDataRoot $path $defaults -MarkerDirectory $MarkerDirectory)) -and $false) {',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment contract: a false validator result refuses fallback creation.'),
        ('the protected fallback loses its caller spelling', 'SelfTestChildEnvironment.ps1',
         b'Test-SelfTestDataRoot $path $defaults -MarkerDirectory $MarkerDirectory',
         b'Test-SelfTestDataRoot $path $defaults -MarkerDirectory $markerPath',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment contract: a protected fallback identifies the caller-relative marker.'),
        ('skip-aware floor is one too low', 'Invoke-OfflineScriptChecks.ps1',
         b'$unconditionalChecks -lt 19',
         b'$unconditionalChecks -lt 18',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment dispatch summary contract failed: historic unconditional floor.'),
        ('total exceeds measured unconditional and ran aliases', 'Invoke-OfflineScriptChecks.ps1',
         b'$ranChecks -ne ($unconditionalChecks + $active.Count)',
         b'$ranChecks -lt ($unconditionalChecks + $active.Count)',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment dispatch summary contract failed: unexplained surplus, skips=none.'),
        ('valid environment summary masks malformed sibling', 'Invoke-OfflineScriptChecks.ps1',
         b"$Lines -clike 'SelfTestChildEnvironmentChecks*'",
         b"$Lines -clike 'SelfTestChildEnvironmentChecks=*'",
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment dispatch summary contract failed: valid plus colon-delimited summary.'),
        ('child forgets observations when reporting aliases', 'Test-SelfTestChildEnvironment.ps1',
         b"if ($checks.Contains('Observed ' + $name)) { $name }",
         b'if ($false) { $name }',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment contract: observed checks determine the ran alias list.'),
        ('an alias skip omits its reason', 'Invoke-OfflineScriptChecks.ps1',
         b'substituted drive): \\S.*$',
         b'substituted drive): .*$',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment dispatch summary contract failed: empty reason in skip line.'),
        ('the unconditional count includes alias checks', 'Test-SelfTestChildEnvironment.ps1',
         b"$unconditional = @($checks.Keys | Where-Object { $_ -cnotlike 'Observed *' }).Count",
         b'$unconditional = $checks.Count',
         'Test-ChildEnvironmentAliasContract.ps1', 'Child environment contract: real unconditional check keys determine the core count.'),
        ('failure reveals resolved Documents', 'Test-ModuleSelfTests.ps1',
         b'$problems += "$id : $documentsProblem"',
         b'$problems += "$id : $documentsProblem$documentsFolder"',
         'Test-ModuleAssertionContracts.ps1', 'ModuleAssertionContracts: MODULE_DOCUMENTS_WATCH_PATH_PRIVACY'),
        ('notice reveals the platform Documents path', 'Test-ModuleSelfTests.ps1',
         b'$($realStart.Text) now',
         b"$($realStart.Text) now$([Environment]::GetFolderPath('MyDocuments'))",
         'Test-ModuleAssertionContracts.ps1', 'ModuleAssertionContracts: MODULE_DOCUMENTS_WATCH_PATH_PRIVACY'),
        ('notice reveals the plain watched path digest', 'Test-ModuleSelfTests.ps1',
         b'$($realStart.Text) now',
         b"$($realStart.Text) now$([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($watchPath))).Replace('-', ''))",
         'Test-ModuleAssertionContracts.ps1', 'ModuleAssertionContracts: MODULE_DOCUMENTS_WATCH_PATH_PRIVACY'),
    )
    for edition in ("desktop", "pwsh")
)


# Tools lane, December 7. Script checks execute in a fresh interpreter for each mutation.
CASES += (
    (
        "tools-1207: catalog dead child uses the stall budget again",
        os.path.join(REPO, "packaging", "Test-ContentCatalogIntegrity.ps1"),
        b"$timeoutProbeFull $deadChildBudgetMs @('cmd.exe', '/c', 'exit 1')",
        b"$timeoutProbeFull $stallBudgetMs @('cmd.exe', '/c', 'exit 1')",
        os.path.join(TESTS, "Test-CatalogDeadChild.ps1"), "pwsh",
        "CATALOG_DEAD_CHILD_DELAYED_EXIT:",
    ),
    (
        "tools-1207: WiX build resolves defaults before explicit roots",
        os.path.join(REPO, "installer", "build-installer.ps1"),
        b"$resolvedWixToolRoot = if ([string]::IsNullOrWhiteSpace($WixToolRoot)) {\n"
        b"    Get-DesktopAICompanionDotnetGlobalToolRoot\n"
        b"} else {\n"
        b"    [IO.Path]::GetFullPath($WixToolRoot)\n"
        b"}\n"
        b"$resolvedWixExtensionRoot = if ([string]::IsNullOrWhiteSpace($WixExtensionRoot)) {\n"
        b"    Get-DesktopAICompanionWixGlobalExtensionRoot\n"
        b"} else {\n"
        b"    [IO.Path]::GetFullPath($WixExtensionRoot)\n"
        b"}\n",
        b"$resolvedWixToolRoot = Get-DesktopAICompanionDotnetGlobalToolRoot\n"
        b"if (-not [string]::IsNullOrWhiteSpace($WixToolRoot)) { $resolvedWixToolRoot = [IO.Path]::GetFullPath($WixToolRoot) }\n"
        b"$resolvedWixExtensionRoot = Get-DesktopAICompanionWixGlobalExtensionRoot\n"
        b"if (-not [string]::IsNullOrWhiteSpace($WixExtensionRoot)) { $resolvedWixExtensionRoot = [IO.Path]::GetFullPath($WixExtensionRoot) }\n",
        os.path.join(TESTS, "Test-InstallerPathSafety.ps1"), "pwsh",
        "both explicit WiX roots resolve with an empty USERPROFILE.",
    ),
    (
        "tools-1207: freshness cleanup exhausts its original six attempts",
        os.path.join(REPO, "tests", "Test-ModulePublishFreshnessRules.ps1"),
        b"$maxAttempts = 21",
        b"$maxAttempts = 6",
        os.path.join(TESTS, "Test-ModulePublishFreshnessRules.ps1"), "pwsh",
        "FRESHNESS_RULES_CLEANUP_LONG_SHARE: removes an owned fixture after a sharing violation lasts beyond the original retry budget",
    ),
    (
        "tools-1207: gate skips the junction TEMP Python leg",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"    Write-Host '=== landing Python checks under a junction TEMP' -ForegroundColor Cyan\n"
        b"    try { & (Join-Path $repoRoot 'tests\\run-landing-set.ps1') -JunctionPythonOnly }\n"
        b"    catch { $failures.Add('run-landing-set.ps1: ' + $_.Exception.Message) }\n"
        b"\n",
        b"",
        os.path.join(TESTS, "Test-GateDispatchContracts.ps1"), "pwsh",
        "run-gate.ps1: LANDING_JUNCTION_PYTHON_IS_GATED",
    ),
    (
        "tools-1207: landing omits the Worker suite for a Worker.Tests change",
        os.path.join(REPO, "tests", "run-landing-set.ps1"),
        b"'tests/AgentBroker.Worker.Tests/'",
        b"'tests/NoMatchingWorkerFixtureDirectory/'",
        os.path.join(TESTS, "Test-LandingSetCoverage.ps1"), "pwsh",
        "LANDING_REQUIRED_WORKER_OMISSION_IS_REFUSED",
    ),
)


# The floor fixture exercises raw failure-marker publication without launching the host.
HOST_MARKER_OUTPUT = b"[IO.File]::AppendAllText($env:GITHUB_OUTPUT, 'host_marker_directory=' + $target + [Environment]::NewLine)"
CASES += tuple(
    ("ci-hostmarkers: raw copy %s (%s)" % (name, edition),
     os.path.join(TESTS, "Invoke-SelfTests.ps1"), old, new,
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), edition, label)
    for name, old, new, label in (
        ("refuses available files when one is missing",
         b"if (-not [IO.File]::Exists($source)) { continue }",
         b'if (-not [IO.File]::Exists($source)) { throw "missing fixture" }',
         "HOST_COPY_FRESH_FILES"),
        ("includes an unregistered name",
         b"foreach ($name in $Names) {\n            $source =",
         b"foreach ($name in ($Names + @('dp-unregistered.txt'))) {\n            $source =",
         "HOST_COPY_EXACT_NAMES"),
        ("decodes and rewrites the marker bytes",
         b"[IO.File]::Copy($source, (Join-Path $staging $name))",
         b"[IO.File]::WriteAllText((Join-Path $staging $name), [IO.File]::ReadAllText($source))",
         "HOST_COPY_RAW_BYTES"),
        ("issues the output twice on success",
         HOST_MARKER_OUTPUT, HOST_MARKER_OUTPUT + b"\n                " + HOST_MARKER_OUTPUT,
         "HOST_COPY_ONE_OUTPUT_ON_SUCCESS"),
        ("silently accepts an occupied destination",
         b"[IO.Directory]::Move($staging, $target)",
         b"if ([IO.Directory]::Exists($target)) { return }\n            [IO.Directory]::Move($staging, $target)",
         "HOST_COPY_OCCUPIED_TARGET_REFUSED"),
        ("issues an output for an empty selection",
         b"Write-Warning 'The failed host run produced no registered marker files to upload.'",
         HOST_MARKER_OUTPUT + b"\n            Write-Warning 'The failed host run produced no registered marker files to upload.'",
         "HOST_COPY_EMPTY_NO_OUTPUT"),
        ("leaves its empty staging directory",
         b"[IO.Directory]::Delete($staging)\n", b"# left empty staging directory\n",
         "HOST_COPY_STAGING_CLEANED"),
    )
    for edition in ("desktop", "pwsh")
)


CASES += (
    ("guards-1207: failure details include quoted diagnostic labels (desktop)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     b'$bad = @($lines | Select-String -Pattern "(FAIL|EXC|SKIP):" -SimpleMatch:$false)',
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "desktop", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
    ("guards-1207: failure details include quoted diagnostic labels (pwsh)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     b'$bad = @($lines | Select-String -Pattern "(FAIL|EXC|SKIP):" -SimpleMatch:$false)',
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "pwsh", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
    # Round 2 (cold review F1): without the prefix group, "CACHE EXC:" records drop out of the details.
    ("guards-1207: failure details drop suite-prefixed records (desktop)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(FAIL|EXC|SKIP):')",
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "desktop", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
    # Round 2: a prefix of any case lets a sentence that quotes FAIL: in as a record.
    ("guards-1207: failure details take a lower-case sentence quoting FAIL: (desktop)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?([A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "desktop", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
    # Round 2 (cold review F1): without the prefix group, "CACHE EXC:" records drop out of the details.
    ("guards-1207: failure details drop suite-prefixed records (pwsh)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(FAIL|EXC|SKIP):')",
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "pwsh", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
    # Round 2: a prefix of any case lets a sentence that quotes FAIL: in as a record.
    ("guards-1207: failure details take a lower-case sentence quoting FAIL: (pwsh)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?([A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "pwsh", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
    # Round 3 (Codex G, sealed read of 703dd692): a prefix list naming only two suites drops the other five.
    ("guards-1207: failure details know only two suite prefixes (desktop)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:(?:CACHE|IMPORT CLEANUP) )?(FAIL|EXC|SKIP):')",
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "desktop", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
    # Round 3 (Codex G, sealed read of 703dd692): a prefix list naming only two suites drops the other five.
    ("guards-1207: failure details know only two suite prefixes (pwsh)",
     os.path.join(TESTS, "Invoke-SelfTests.ps1"),
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:[A-Z][A-Z ]* )?(FAIL|EXC|SKIP):')",
     rb"$bad = @($lines | Select-String -Pattern '^\s*(\[[^\]]*\]\s*)?(?-i:(?:CACHE|IMPORT CLEANUP) )?(FAIL|EXC|SKIP):')",
     os.path.join(TESTS, "Test-HostSelfTestAssertionFloors.ps1"), "pwsh", "HOST_FAILURE_DETAILS_VERDICTS_ONLY"),
)


CASES += (
    ("toolsfu-1208: N1 landing ignores TestSupport changes",
     os.path.join(TESTS, "run-landing-set.ps1"),
     b"'tests/AgentBroker.TestSupport/', ", b"",
     os.path.join(TESTS, "Test-LandingSetCoverage.ps1"), "pwsh",
     "LANDING_TEST_SUPPORT_CHANGE_REQUIRES_WORKER:"),
    ("toolsfu-1208: N1 landing ignores added offline routes",
     os.path.join(TESTS, "run-landing-set.ps1"),
     b" -or $addedRoutes.Count -gt 0", b"",
     os.path.join(TESTS, "Test-LandingSetCoverage.ps1"), "pwsh",
     "LANDING_ADDED_REGISTRATION_REQUIRES_WORKER:"),
    ("toolsfu-1208: WiX treats whitespace as an explicit root",
     os.path.join(REPO, "installer", "build-installer.ps1"),
     b"if ([string]::IsNullOrWhiteSpace($WixToolRoot) -ne [string]::IsNullOrWhiteSpace($WixExtensionRoot)) {\n",
     b"if (($WixToolRoot -ne '') -ne ($WixExtensionRoot -ne '')) {\n",
     os.path.join(TESTS, "Test-InstallerPathSafety.ps1"), "pwsh",
     "WIX_ROOT_PAIR_WHITESPACE"),
    ("toolsfu-1208: landing cleanup leaves ordinary child TEMP contents",
     os.path.join(TESTS, "run_landing_python.py"),
     b"            remove_ordinary_contents(backing)\n", b"            pass\n",
     os.path.join(TESTS, "Test-LandingTempCleanup.ps1"), "pwsh",
     "LANDING_TEMP_ORDINARY_LEFTOVERS"),
    ("toolsfu-1208: landing overlooks a reparse entry in the guarded scan fixture",
     os.path.join(TESTS, "run_landing_python.py"),
     b"if attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:\n",
     b"if os is sys.modules['os'] and attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:\n",
     os.path.join(TESTS, "Test-LandingTempCleanup.ps1"), "pwsh",
     "LANDING_TEMP_JUNCTION_TARGET_PRESERVED"),
    ("toolsfu-1208: landing omits the original backing identity check",
     os.path.join(TESTS, "run_landing_python.py"),
     b" or not os.path.samestat(successful_backing, entry):\n", b":\n",
     os.path.join(TESTS, "Test-LandingTempCleanup.ps1"), "pwsh",
     "LANDING_TEMP_REPLACED_BACKING_PRESERVED"),
    ("toolsfu-1208: landing attempts to clear a failed child's evidence",
     os.path.join(TESTS, "run_landing_python.py"),
     b"backing_identity if primary_error is None else None)", b"backing_identity)",
     os.path.join(TESTS, "Test-LandingTempCleanup.ps1"), "pwsh",
     "LANDING_TEMP_CHILD_FAILURE_PRESERVED"),
    ("toolsfu-1208: a blank WiX tool root bypasses its global default",
     os.path.join(REPO, "installer", "build-installer.ps1"),
     b"$resolvedWixToolRoot = if ([string]::IsNullOrWhiteSpace($WixToolRoot)) {\n",
     b"$resolvedWixToolRoot = if ($WixToolRoot -eq '') {\n",
     os.path.join(TESTS, "Test-InstallerPathSafety.ps1"), "pwsh",
     "WIX_BLANK_ROOT_DEFAULTS:"),
)


def windows_powershell_env():
    """Windows PowerShell's own module path for a 5.1 child (N-fortunes-01; tests/mutate-hardening-guards.py says why)."""
    env = dict(os.environ)
    kept = [p for p in (env.get("PSModulePath") or "").split(os.pathsep) if p and "windowspowershell" in p.lower()]
    for default in (os.path.join(env.get("ProgramFiles", r"C:\Program Files"), "WindowsPowerShell", "Modules"),
                    os.path.join(env.get("SystemRoot", r"C:\Windows"), "System32", "WindowsPowerShell", "v1.0", "Modules")):
        if default.lower() not in [p.lower() for p in kept]:
            kept.append(default)
    env["PSModulePath"] = os.pathsep.join(kept)
    return env


def child_command(script):
    quoted = script.replace("'", "''")
    return ("$ErrorActionPreference = 'Stop'; "
            "try { & '" + quoted + "' | Out-Host } "
            "catch { [Console]::Out.WriteLine('" + CHILD_MARKER + "' + ($_.Exception.Message -replace '\\s+', ' ')); exit 1 }; exit 0")


def run(script, edition):
    env = windows_powershell_env() if edition == "desktop" else None
    proc = run_text([EDITIONS[edition], "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", child_command(script)],
                    capture_output=True, timeout=600, env=env)
    return proc.returncode, (proc.stdout or "") + (proc.stderr or "")


def display_path(path):
    """A path as the console shows it: relative to the repository when it can be, else absolute. os.path.relpath
    raises ValueError for a path on another drive than REPO (a fixture under a C: TEMP while the checkout is on A:,
    found by Codex's re-run of 12e7d2f9), and a display must never stop the run."""
    try:
        return os.path.relpath(path, REPO)
    except ValueError:
        return os.path.abspath(path)


def thrown_lines(out):
    return [line[line.index(CHILD_MARKER) + len(CHILD_MARKER):].strip() for line in out.splitlines() if CHILD_MARKER in line]


def grade(code, out, expect):
    """(verdict, detail) for one mutated run."""
    thrown = thrown_lines(out)
    if code == 0 and not thrown:
        return "SURVIVED", ""
    if code != 0 and len(thrown) == 1 and expect in thrown[0]:
        return "FIRED", thrown[0]
    return "WRONG", (thrown[0] if thrown else "exit %s with no thrown line" % code)


def check_patterns(cases):
    """Every case counted against its file, as main() counts it; nothing is run or mutated. 1 on a blank or duplicate
    name, a case of the wrong shape, an unknown edition, a missing file or script, an empty expected label, a pattern
    not matching exactly once, or a mutant equal to the source."""
    bad = 0
    seen = set()
    for case in cases:
        name = case[0] if isinstance(case, (tuple, list)) and case else None
        if not isinstance(name, str) or not name.strip():
            print("  BAD CASE ID  %r" % (name,))
            bad += 1
            continue
        if name.casefold() in seen:
            print("  DUPLICATE CASE ID  %s" % name)
            bad += 1
        seen.add(name.casefold())
        if len(case) != 7:
            print("  BAD CASE SHAPE  %s (%d fields)" % (name, len(case)))
            bad += 1
            continue
        _, path, old, new, script, edition, expect = case
        if edition not in EDITIONS:
            print("  UNKNOWN EDITION  %s (%r)" % (name, edition))
            bad += 1
            continue
        if not isinstance(expect, str) or not expect.strip():
            print("  NO EXPECTED LABEL  %s" % name)
            bad += 1
            continue
        if not os.path.isfile(script):
            print("  NO SCRIPT  %s (%s)" % (name, script))
            bad += 1
            continue
        if not os.path.isfile(path):
            print("  NO FILE  %s (%s)" % (name, path))
            bad += 1
            continue
        base = read(path)
        old_v, new_v = line_ending_variant(base, old, new)
        count = base.count(old_v)
        if count != 1:
            print("  NO-OP (pattern matched %d times)  %s" % (count, name))
            bad += 1
        elif base.replace(old_v, new_v) == base:
            print("  IDENTICAL MUTANT  %s" % name)
            bad += 1
    print("%d cases, %d not matching exactly once." % (len(cases), bad))
    return 1 if bad else 0


def repair_stranded_mutant():
    """Put back a mutant a hard-killed run left; None to go on, else the exit code to stop with."""
    try:
        lines, repaired = JOURNAL.repair()
    except JournalError as error:
        print("REFUSED: " + str(error))
        return 2
    for line in lines:
        print(line)
    if repaired_loaded_module(repaired, sys.modules):
        print("STOPPED: this run loaded that file as the mutant; run the harness again")
        return 2
    return None


def main():
    global JOURNAL
    utf8_stdio()
    parser = argparse.ArgumentParser()
    parser.add_argument("--only", default=None)
    parser.add_argument("--check-patterns", action="store_true",
                        help="count every case's pattern in its file and exit 1 on any not matching once; runs nothing")
    args = parser.parse_args()
    if args.check_patterns:
        # Read-only: no journal repair and no write, even with a mutant stranded (the next ordinary run puts it back).
        if args.only is not None:
            parser.error("--check-patterns reads every case; it cannot be combined with --only")
        return check_patterns(CASES)
    # REPAIR FIRST, then validate (Codex's review of 27a85b08). A hard-killed run leaves its mutant in the source and
    # the record in the journal; validated first, the selected anchor no longer matched that mutant, so the run refused
    # with exit 2 before the repair below ever ran, and every later run refused the same way with the mutant still there.
    JOURNAL = RestoreJournal(JOURNAL_PATH)
    stopped = repair_stranded_mutant()
    if stopped is not None:
        return stopped
    cases = [c for c in CASES if args.only is None or args.only.lower() in c[0].lower()]
    if not cases:
        print("no case matched --only=%s" % args.only)
        return 2
    if check_patterns(cases) != 0:
        print("REFUSED: a selected case does not match its file exactly once")
        return 2
    for script, edition in sorted(set((c[4], c[5]) for c in cases)):
        code, out = run(script, edition)
        if code != 0 or thrown_lines(out):
            print("BASELINE NOT GREEN, refusing to score: %s (%s, exit %s)" % (display_path(script), edition, code))
            print(out[-1500:])
            return 2
        print("baseline PASS  %s (%s)" % (display_path(script), edition))
    fired = 0
    for name, path, old, new, script, edition, expect in cases:
        base = read(path)
        old_v, new_v = line_ending_variant(base, old, new)
        mutant = base.replace(old_v, new_v)
        JOURNAL.record(path, base, mutant, name)
        write(path, mutant)
        try:
            code, out = run(script, edition)
        finally:
            write(path, base)
            JOURNAL.clear()
        verdict, detail = grade(code, out, expect)
        if verdict == "FIRED":
            fired += 1
        print("  %-72s %s" % (name, verdict))
        if detail:
            print("        %s" % detail[:200])
    print("\n%d/%d fired." % (fired, len(cases)))
    return 0 if fired == len(cases) else 1


if __name__ == "__main__":
    sys.exit(main())
