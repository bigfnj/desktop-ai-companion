#!/usr/bin/env python3
"""Prove the three replacements for vacuous assertions can actually fail.

Replacing an assertion that cannot fail with another that cannot fail is the failure mode this
whole exercise is about, so each replacement gets its own mutation. Byte-exact restore.

    python tests/mutate-hardening-guards.py [--only=<substring>]

--only selects cases by name, case-insensitively, like the three sibling harnesses (N-petstudio-01:
every case runs the whole invariant script, so a lane could not run its own legs without the full
suite and ran them through a scratch driver instead). A selection that matches nothing is a refusal,
exit 2, never "0/0 fired." (RA-353). Run the file WHOLE before reporting, as the release checklist says.
"""

import argparse
import io
import os
import re
import subprocess
from mutation_process import run_text, unwrapped_lines, utf8_stdio
from mutation_journal import JournalError, RestoreJournal, journal_path, repaired_loaded_module
from mutation_process import run_text
import sys

# Derived from this file's own location, never hard-coded. The absolute path that used to sit here
# meant every run from a git worktree mutated the MAIN checkout instead -- editing files a
# concurrent session was working in, and scoring the wrong tree's assertions. The three sibling
# mutation harnesses already do it this way.
REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
HARDENING = os.path.join(REPO, "tests", "runtime-hardening-selftest.ps1")
APPUPDATE = os.path.join(REPO, "src", "dotNet", "AppUpdateCheck.cs")
SMOKETEST = os.path.join(REPO, "SMOKETEST.md")
SELFTESTS = os.path.join(REPO, "tests", "Invoke-SelfTests.ps1")
PETSPANE = os.path.join(REPO, "src", "Portable", "Wpf", "CompanionsPaneControl.cs")
PETSPANE_MODULES = os.path.join(REPO, "src", "Portable", "Wpf", "ModulesPaneControl.cs")
FORMPET = os.path.join(REPO, "src", "dotNet", "FormCompanion.cs")
STARTUP = os.path.join(REPO, "src", "dotNet", "StartUp.cs")
BUILDPS1 = os.path.join(REPO, "build.ps1")
FORTUNE_PROVIDER = os.path.join(REPO, "modules", "Fortunes", "engine", "FortuneProvider.cs")
FORTUNES_MODULE = os.path.join(REPO, "modules", "Fortunes", "FortunesModule.cs")
REMINDER_MODULE = os.path.join(REPO, "modules", "Reminder", "ReminderModule.cs")
FORTUNES_CSPROJ = os.path.join(REPO, "modules", "Fortunes", "Fortunes.csproj")
PETGRAPH_CS = os.path.join(REPO, "tools", "ShimejiConvert.Engine", "PetGraph.cs")
LOADER_XML_CS = os.path.join(REPO, "src", "dotNet", "Xml.cs")
WEBLINKS = os.path.join(REPO, "src", "Portable", "WebLinks.cs")
RELEASE_YML = os.path.join(REPO, ".github", "workflows", "release.yml")
BUILD_YML = os.path.join(REPO, ".github", "workflows", "build.yml")
DEBUG_SMOKE = os.path.join(REPO, "tests", "debug-menu-smoke.ps1")
TRAY_SMOKE = os.path.join(REPO, "tests", "tray-menu-smoke.ps1")
PETSTUDIO_WINDOW = os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs")
OPTIONS_SHELL = os.path.join(REPO, "src", "Portable", "Wpf", "OptionsShell.cs")
OPTIONS_CONTROLLER = os.path.join(REPO, "src", "Portable", "Options", "OptionsController.cs")
MODULE_HOST_CS = os.path.join(REPO, "src", "dotNet", "Plugins", "ModuleHost.cs")
COMPANION_HOST_CS = os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs")
PETSTUDIO_MODULE_CS = os.path.join(REPO, "modules", "PetStudio", "PetStudioModule.cs")
TIMELINE_PANE = os.path.join(REPO, "modules", "PetStudio", "TimelinePane.cs")
PROGRAM_CS = os.path.join(REPO, "tools", "ShimejiConvert", "Program.cs")
TEMPLATE_MODULE_CS = os.path.join(REPO, "templates", "desktop-ai-companion-module", "SampleModule.cs")
REMEMBRANCE_MODULE = os.path.join(REPO, "modules", "Remembrance", "RemembranceModule.cs")
AIBRAIN_PROBE = os.path.join(REPO, "modules", "AiBrain", "engine", "AiEngineProbe.cs")
AIBRAIN_MODULE = os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs")
AIBRAIN_FALLBACK = os.path.join(REPO, "modules", "AiBrain", "engine", "FallbackBackend.cs")
AGENTFLOW_MODULE = os.path.join(REPO, "modules", "AgentFlow", "AgentFlowModule.cs")
AGENTFLOW_PANE = os.path.join(REPO, "modules", "AgentFlow", "AgentFlowPane.cs")
AGENTFLOW_DETECTOR = os.path.join(REPO, "modules", "AgentFlow", "BlockedDetector.cs")
AGENTFLOW_SETUP = os.path.join(REPO, "modules", "AgentFlow", "VsCodeSetup.cs")
AUDIO_OUTPUT = os.path.join(REPO, "src", "dotNet", "AudioOutput.cs")
DIAGNOSTIC_LOG = os.path.join(REPO, "src", "dotNet", "DiagnosticLog.cs")
PROGRAM = os.path.join(REPO, "src", "dotNet", "Program.cs")
# lane feature/tray-questions (app 1.6.0)
RECORDING_HOST_CS = os.path.join(REPO, "src", "DesktopAICompanion.ModuleKit", "Testing", "RecordingHost.cs")
TRAY_QUESTIONS_CS = os.path.join(REPO, "src", "dotNet", "TrayQuestions.cs")
TRAY_ANCHOR_CS = os.path.join(REPO, "src", "dotNet", "TrayAnchor.cs")
TRAY_CARD_CS = os.path.join(REPO, "src", "Portable", "Wpf", "TrayQuestionCard.cs")
PROCESS_ICON_CS = os.path.join(REPO, "src", "dotNet", "ProcessIcon.cs")
APP_SETTINGS_CS = os.path.join(REPO, "src", "Portable", "AppSettingsStore.cs")
LOCALDATA_CS = os.path.join(REPO, "src", "Portable", "LocalData.cs")

# The on-disk restore record (tests/mutation_journal.py, N-bd-w6-tests-harness-1-01), set in main(). The loop below wrote
# each mutant with its original bytes only in this process's memory and put them back in a finally, which a hard kill
# never runs, and no shard controller's git diff watches this harness. None when main()'s loop is driven by a unit test
# that does not set it.
JOURNAL = None


def read(p):
    with io.open(p, "rb") as h:
        return h.read()


def write(p, data):
    with io.open(p, "wb") as h:
        h.write(data)


def windows_powershell_env():
    """A child environment whose PSModulePath is Windows PowerShell's own.

    Launched from pwsh 7, a powershell.exe child inherits pwsh's PSModulePath with the PowerShell 7
    module folders FIRST, and the 5.1 engine then autoloads Get-FileHash from the 7-only
    Microsoft.PowerShell.Utility manifest it cannot run: the invariant script died with
    "Get-FileHash is not recognized" and this harness refused its own baseline, while the same
    command passed from a Windows shell (N-fortunes-01, measured 2026-09-29 and again 2026-09-30:
    exit 1 under a pwsh parent, exit 0 under Git Bash). Which shell started the harness must not
    decide whether it can run, so the child keeps only the WindowsPowerShell entries it inherited
    and is guaranteed the two system defaults.
    """
    env = dict(os.environ)
    kept = [p for p in (env.get("PSModulePath") or "").split(os.pathsep)
            if p and "windowspowershell" in p.lower()]
    for default in (os.path.join(env.get("ProgramFiles", r"C:\Program Files"), "WindowsPowerShell", "Modules"),
                    os.path.join(env.get("SystemRoot", r"C:\Windows"), "System32", "WindowsPowerShell", "v1.0", "Modules")):
        if default.lower() not in [p.lower() for p in kept]:
            kept.append(default)
    env["PSModulePath"] = os.pathsep.join(kept)
    return env


def run():
    proc = run_text(
        ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", HARDENING],
        capture_output=True, timeout=900, env=windows_powershell_env())
    return (proc.returncode, (proc.stdout or "") + (proc.stderr or ""))


def nuget_fake_steps_in_job_name(match):
    """Valid display-name scalar data must never stand in for executable steps."""
    original = match.group(0)
    crlf = b"\r\n" in original
    body = original.replace(b"\r\n", b"\n")

    def once(old, new):
        nonlocal body
        if body.count(old) != 1:
            raise ValueError("RA190_FAKE_NAME_FIXTURE_ANCHOR")
        body = body.replace(old, new)

    upload_header = b"      - name: Upload the ZIP, MSI and author packages\n"
    if body.count(upload_header) != 1:
        raise ValueError("RA190_FAKE_NAME_UPLOAD_ANCHOR")
    # The upload step alone, up to the next step. It was the job's last step when this was written, and this raised
    # RA190_FAKE_NAME_UPLOAD_MUST_BE_LAST once 1a2cd011 added the budget report after it, which stopped every whole run of
    # this harness at this case with a traceback (lane 1129-tools, found by --check-patterns). The fake still goes at
    # the end of the job, after the real (renamed) steps.
    upload_start = body.index(upload_header)
    following = re.search(rb"(?m)^      - ", body[upload_start + len(upload_header):])
    upload_end = len(body) if following is None else upload_start + len(upload_header) + following.start()
    fake_upload = body[upload_start:upload_end].rstrip(b"\n") + b"\n"
    pack_block = (b"        run: |\n"
                  b"          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n"
                  b"          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n")
    once(b"    name: Build, test, and package x64\n", b"")
    for name in (b"Install WiX and build the MSI", b"Pack the module-author NuGet packages", b"Upload the ZIP, MSI and author packages"):
        once(b"      - name: " + name + b"\n", b"      - name: Actual " + name + b"\n")
    once(pack_block, b"        run: Write-Host 'pack skipped'\n")
    fake_name = (b"    name: |\n"
                 b"      - name: Install WiX and build the MSI\n"
                 b"        run: ignored\n"
                 b"      - name: Pack the module-author NuGet packages\n"
                 b"        shell: pwsh\n" + pack_block + fake_upload)
    changed = body.rstrip(b"\n") + b"\n\n" + fake_name + b"\n"
    return changed.replace(b"\n", b"\r\n") if crlf else changed


def nuget_fake_job_in_root_name(match):
    """A root display-name scalar cannot substitute for the jobs mapping."""
    original = match.group(0)
    crlf = b"\r\n" in original
    bom = b"\xef\xbb\xbf" if original.startswith(b"\xef\xbb\xbf") else b""
    body = original[len(bom):].replace(b"\r\n", b"\n")
    jobs = list(re.finditer(rb"(?ms)^  build:\n.*?(?=^  \S|\Z)", body))
    if len(jobs) != 1:
        raise ValueError("RA190_FAKE_ROOT_JOB_ANCHOR")
    job = jobs[0].group(0)
    upload_header = b"      - name: Upload the ZIP, MSI and author packages\n"
    if job.count(upload_header) != 1:
        raise ValueError("RA190_FAKE_ROOT_UPLOAD_ANCHOR")
    fake_upload = job[job.index(upload_header):].rstrip(b"\n") + b"\n"
    body, names = re.subn(rb"(?m)^name: [^\n]*\n", b"", body)
    if names != 1 or body.count(b"  build:\n") != 1:
        raise ValueError("RA190_FAKE_ROOT_NAME_ANCHOR")
    body = body.replace(b"  build:\n", b"  actual-build:\n")
    pack_block = (b"        run: |\n"
                  b"          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n"
                  b"          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n")
    if body.count(pack_block) != 1:
        raise ValueError("RA190_FAKE_ROOT_PACK_ANCHOR")
    body = body.replace(pack_block, b"        run: Write-Host 'pack skipped'\n")
    # Copy only the three questioned step shapes. Duplicating unrelated self-test steps would be
    # rejected by earlier checks and would never exercise the target job-context invariant.
    fake_job = (b"  build:\n    runs-on: windows-2025\n    steps:\n"
                b"      - name: Install WiX and build the MSI\n        run: ignored\n"
                b"      - name: Pack the module-author NuGet packages\n        shell: pwsh\n" +
                pack_block + fake_upload)
    changed = body.rstrip(b"\n") + b"\n\nname: |\n" + fake_job + b"\n"
    return bom + (changed.replace(b"\n", b"\r\n") if crlf else changed)


def nuget_v5_variant(match, kind):
    """Focused source-layout variants; preserve the workflow's BOM and newline convention."""
    original = match.group(0)
    crlf = b"\r\n" in original
    bom = b"\xef\xbb\xbf" if original.startswith(b"\xef\xbb\xbf") else b""
    body = original[len(bom):].replace(b"\r\n", b"\n")
    pack_name = b"      - name: Pack the module-author NuGet packages\n"
    assemble_name = b"      - name: Assemble release assets and checksums\n"
    publish_name = b"      - name: Publish the GitHub release\n"
    pack_run = (b"        run: |\n          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n"
                b"          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n")

    def once(old, new):
        nonlocal body
        if body.count(old) != 1:
            raise ValueError("RA190_V5_VARIANT_ANCHOR_" + kind)
        body = body.replace(old, new)

    def step(name):
        found = list(re.finditer(rb"(?ms)^" + re.escape(name.rstrip(b"\n")) + rb"\n.*?(?=^      - |\Z)", body))
        if len(found) != 1:
            raise ValueError("RA190_V5_STEP_ANCHOR_" + kind)
        return found[0].group(0)

    # Only questioned step shapes are copied, so unrelated workflow assertions are not duplicated.
    fake_release = (pack_name + b"        shell: pwsh\n" + pack_run +
                    assemble_name + b"        shell: pwsh\n        run: ignored\n" +
                    publish_name + b"        shell: pwsh\n        run: ignored\n")
    if kind.startswith("release-") or kind in ("assemble-always", "publish-always", "publish-before-pack"):
        pack_run = b"        run: |\n          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n"
    if kind == "quoted-root":
        jobs = list(re.finditer(rb"(?ms)^  build:\n.*?(?=^  \S|\Z)", body))
        if len(jobs) != 1:
            raise ValueError("RA190_V5_BUILD_JOB_ANCHOR")
        job = jobs[0].group(0)
        upload = re.search(rb"(?ms)^      - name: Upload the ZIP, MSI and author packages\n.*\Z", job)
        if upload is None:
            raise ValueError("RA190_V5_UPLOAD_ANCHOR")
        fake = (b"jobs:\n  build:\n    runs-on: windows-2025\n    steps:\n"
                b"      - name: Install WiX and build the MSI\n        run: ignored\n" +
                pack_name + b"        shell: pwsh\n" + pack_run + upload.group(0))
        once(b"name: build\n", b"")
        once(b"jobs:\n", b'"jobs":\n')
        once(pack_name, pack_name + b"        continue-on-error: true\n")
        body = body.rstrip(b"\n") + b"\n\nname: '\n" + fake.rstrip(b"\n") + b"\n'\n"
    elif kind == "quoted-jobs":
        body = body.rstrip(b"\n") + b'\n\n"jobs": {}\n'
    elif kind in ("lone-cr", "nel"):
        separator = b"\r" if kind == "lone-cr" else b"\xc2\x85"
        once(pack_name, pack_name + b"        # source boundary" + separator + b"        continue-on-error: true\n")
    elif kind == "folded-run":
        once(pack_run, b"        run: .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n"
                       b"          ; trap { continue }; exit 0\n")
    elif kind in ("folded-shell", "release-shell"):
        target = step(pack_name)
        shell = b"        shell: pwsh\n"
        replacement = (shell + b'          -Command "try {{ . \'{0}\' }} catch {{ }}; exit 0"\n'
                       if kind == "folded-shell" else b'        shell: pwsh -Command "try {{ . \'{0}\' }} catch {{ }}; exit 0"\n')
        if target.count(shell) != 1:
            raise ValueError("RA190_V5_SHELL_ANCHOR")
        once(target, target.replace(shell, replacement))
    elif kind == "quoted-step":
        once(pack_name, b"      - name: Actual Pack the module-author NuGet packages\n        continue-on-error: true\n")
        actual = b"      - name: Actual Pack the module-author NuGet packages\n"
        fake = pack_name + b"        shell: pwsh\n" + pack_run
        once(actual, b"        env: 'unchecked\n" + fake + b"      #'\n\n" + actual)
    elif kind == "release-job-if":
        once(b"  release:\n", b"  release:\n    if: false\n")
    elif kind == "release-catch":
        once(pack_run, b"        run: |\n          try {\n            .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n"
                       b"            .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n          } catch { }\n")
    elif kind == "exclude":
        once(b"            dist/nuget/*.nupkg\n", b"            dist/nuget/*.nupkg\n            !dist/nuget/*.nupkg\n")
    elif kind == "duplicate-policy":
        once(b"          if-no-files-found: error\n", b"          if-no-files-found: error\n          if-no-files-found: ignore\n")
    elif kind in ("assemble-always", "publish-always"):
        target = assemble_name if kind == "assemble-always" else publish_name
        once(target, target + b"        if: always()\n")
    elif kind == "publish-before-pack":
        published = step(publish_name)
        once(published, b"")
        once(pack_name, published + pack_name)
    elif kind == "document":
        once(b"jobs:\n", b"---\njobs:\n")
    elif kind in ("release-fake-name", "release-fake-root"):
        once(pack_name, b"      - name: Actual Pack the module-author NuGet packages\n        continue-on-error: true\n")
        once(assemble_name, b"      - name: Actual Assemble release assets and checksums\n")
        once(publish_name, b"      - name: Actual Publish the GitHub release\n")
        if kind == "release-fake-name":
            once(b"    name: Build the x64 release\n", b"")
            body = body.rstrip(b"\n") + b"\n\n    name: |\n" + fake_release
        else:
            once(b"name: release\n", b"")
            once(b"  release:\n", b"  actual-release:\n")
            body = body.rstrip(b"\n") + b"\n\nname: |\n  release:\n    runs-on: windows-2025\n    steps:\n" + fake_release
    else:
        raise ValueError("RA190_V5_UNKNOWN_VARIANT")
    changed = bom + (body.replace(b"\n", b"\r\n") if crlf else body)
    if changed == original:
        raise ValueError("RA190_V5_UNCHANGED_VARIANT")
    return changed


def nuget_v6_variant(match, kind):
    """Exact regression-data transformations; preserve the workflow BOM and newline convention."""
    original = match.group(0)
    crlf = b"\r\n" in original
    bom = b"\xef\xbb\xbf" if original.startswith(b"\xef\xbb\xbf") else b""
    body = original[len(bom):].replace(b"\r\n", b"\n")
    variants = {
        'build-bare': (
            ((
                    b'          .\\tests\\Test-IsolatedMsiLifecycle.ps1 -IncludeLegacyFixture\n'
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                ), (
                    b'          .\\tests\\Test-IsolatedMsiLifecycle.ps1 -IncludeLegacyFixture\n'
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'        env:\n'
                    b'          NOTE:\n'
                    b"            'unchecked\n"
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b"      #'\n"
                    b'      - name: Actual Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                )),
        ),
        'release-bare': (
            ((
                    b"          Write-Output 'Signing certificate removed from the runner store.'\n"
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # Attached to the release rather than pushed to nuget.org. That keeps a third-party author unblocked\n'
                    b"        # -- point a local package source at the downloaded .nupkg files and the template's --standalone mode\n"
                ), (
                    b"          Write-Output 'Signing certificate removed from the runner store.'\n"
                    b'\n'
                    b'      - name: Note the pack\n'
                    b'        shell: pwsh\n'
                    b'        run: Write-Output ok\n'
                    b'        env:\n'
                    b'          NOTE:\n'
                    b"            'unchecked\n"
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b"      #'\n"
                    b'      - name: Actual Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # Attached to the release rather than pushed to nuget.org. That keeps a third-party author unblocked\n'
                    b"        # -- point a local package source at the downloaded .nupkg files and the template's --standalone mode\n"
                )),
        ),
        'build-sequence': (
            ((
                    b'\n'
                    b'jobs:\n'
                    b'  build:\n'
                    b'    name: Build, test, and package x64\n'
                    b'    runs-on: windows-2025\n'
                ), (
                    b'\n'
                    b'jobs:\n'
                    b'  decoy:\n'
                    b'    if: false\n'
                    b'    steps:\n'
                    b'      - run: echo\n'
                    b'    runs-on:\n'
                    b"      - 'windows-2025\n"
                    b'  build:\n'
                    b'    runs-on: windows-2025\n'
                    b'    steps:\n'
                    b'      - name: Install WiX and build the MSI\n'
                    b'        run: ignored\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b'      - name: Upload the ZIP, MSI and author packages\n'
                    b'        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9\n'
                    b'        with:\n'
                    b'          name: DesktopAICompanion-x64\n'
                    b'          path: |\n'
                    b'            dist/DesktopAICompanion-Portable.zip\n'
                    b'            dist/DesktopAICompanion.msi\n'
                    b'            dist/nuget/*.nupkg\n'
                    b'          if-no-files-found: error\n'
                    b"  #'\n"
                    b'  actual-build:\n'
                    b'    name: Build, test, and package x64\n'
                    b'    runs-on: windows-2025\n'
                )),
            ((
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                ), (
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                )),
        ),
        'build-colon': (
            ((
                    b'\n'
                    b'jobs:\n'
                    b'  build:\n'
                    b'    name: Build, test, and package x64\n'
                    b'    runs-on: windows-2025\n'
                ), (
                    b'\n'
                    b'jobs:\n'
                    b'  decoy:\n'
                    b'    if: false\n'
                    b'    steps:\n'
                    b'      - run: echo\n'
                    b'    runs-on:\n'
                    b"      'windows-2025: x\n"
                    b'  build:\n'
                    b'    runs-on: windows-2025\n'
                    b'    steps:\n'
                    b'      - name: Install WiX and build the MSI\n'
                    b'        run: ignored\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b'      - name: Upload the ZIP, MSI and author packages\n'
                    b'        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9\n'
                    b'        with:\n'
                    b'          name: DesktopAICompanion-x64\n'
                    b'          path: |\n'
                    b'            dist/DesktopAICompanion-Portable.zip\n'
                    b'            dist/DesktopAICompanion.msi\n'
                    b'            dist/nuget/*.nupkg\n'
                    b'          if-no-files-found: error\n'
                    b"  #'\n"
                    b'  actual-build:\n'
                    b'    name: Build, test, and package x64\n'
                    b'    runs-on: windows-2025\n'
                )),
            ((
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                ), (
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                )),
        ),
        'release-sequence': (
            ((
                    b'\n'
                    b'jobs:\n'
                    b'  release:\n'
                    b'    name: Build the x64 release\n'
                    b'    runs-on: windows-2025\n'
                ), (
                    b'\n'
                    b'jobs:\n'
                    b'  decoy:\n'
                    b'    if: false\n'
                    b'    steps:\n'
                    b'      - run: echo\n'
                    b'    runs-on:\n'
                    b"      - 'windows-2025\n"
                    b'  release:\n'
                    b'    runs-on: windows-2025\n'
                    b'    steps:\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b'      - name: Assemble release assets and checksums\n'
                    b'        shell: pwsh\n'
                    b'        run: x\n'
                    b'      - name: Publish the GitHub release\n'
                    b'        env:\n'
                    b'          SIGNING_THUMBPRINT: ${{ steps.signing.outputs.thumbprint }}\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          gh release create --notes "$signedWord x64 build for $tag"\n'
                    b"  #'\n"
                    b'  actual-release:\n'
                    b'    name: Build the x64 release\n'
                    b'    runs-on: windows-2025\n'
                )),
            ((
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # Attached to the release rather than pushed to nuget.org. That keeps a third-party author unblocked\n'
                    b"        # -- point a local package source at the downloaded .nupkg files and the template's --standalone mode\n"
                ), (
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # Attached to the release rather than pushed to nuget.org. That keeps a third-party author unblocked\n'
                    b"        # -- point a local package source at the downloaded .nupkg files and the template's --standalone mode\n"
                )),
            ((
                    b'          Pop-Location\n'
                    b'\n'
                    b'      - name: Publish the GitHub release\n'
                    b'        env:\n'
                    b'          GH_TOKEN: ${{ github.token }}\n'
                ), (
                    b'          Pop-Location\n'
                    b'\n'
                    b'      - name: Publish release\n'
                    b'        env:\n'
                    b'          GH_TOKEN: ${{ github.token }}\n'
                )),
        ),
        'build-explicit-key': (
            ((
                    b'\n'
                    b'jobs:\n'
                    b'  build:\n'
                    b'    name: Build, test, and package x64\n'
                    b'    runs-on: windows-2025\n'
                ), (
                    b'\n'
                    b'jobs:\n'
                    b'  decoy:\n'
                    b'    if: false\n'
                    b'    runs-on: windows-2025\n'
                    b'    steps:\n'
                    b'      - run: echo\n'
                    b"    ? 'x\n"
                    b'  build:\n'
                    b'    runs-on: windows-2025\n'
                    b'    steps:\n'
                    b'      - name: Install WiX and build the MSI\n'
                    b'        run: ignored\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b'      - name: Upload the ZIP, MSI and author packages\n'
                    b'        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9\n'
                    b'        with:\n'
                    b'          name: DesktopAICompanion-x64\n'
                    b'          path: |\n'
                    b'            dist/DesktopAICompanion-Portable.zip\n'
                    b'            dist/DesktopAICompanion.msi\n'
                    b'            dist/nuget/*.nupkg\n'
                    b'          if-no-files-found: error\n'
                    b"  #'\n"
                    b'  actual-build:\n'
                    b'    name: Build, test, and package x64\n'
                    b'    runs-on: windows-2025\n'
                )),
            ((
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                ), (
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                )),
        ),
        'build-dash-literal': (
            ((
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                    b'        # so a csproj edit that broke packing (a metadata change, a README rename, a symbol setting that\n'
                    b"        # fails NU5017) was found after the tag, with the release's concurrency group held (RA-190).\n"
                    b'        # Everything else release.yml runs already ran here on every push. Same script, same output\n'
                    b'        # directory as the release; the packages ride in the artifact below so a reviewer can open them.\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                ), (
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'\n'
                    b'      - run: |\n'
                    b'          Write-Host remark\n'
                    b'        shell: pwsh\n'
                    b'        env:\n'
                    b"          REMARK: 'kept for the reviewer\n"
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b"      #'\n"
                    b'      - name: "Pack the module-author NuGet packages"\n'
                    b'        continue-on-error: true\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                )),
        ),
        'release-dash-literal': (
            ((
                    b"          Write-Output 'Signing certificate removed from the runner store.'\n"
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # Attached to the release rather than pushed to nuget.org. That keeps a third-party author unblocked\n'
                    b"        # -- point a local package source at the downloaded .nupkg files and the template's --standalone mode\n"
                    b'        # restores -- without permanently claiming public package ids, and without committing to publish a new\n'
                    b'        # package on every host release even when the contract has not changed. Pushing to nuget.org stays a\n'
                    b'        # deliberate manual act: see packaging\\New-NuGetPackages.ps1, which prints the command.\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                ), (
                    b"          Write-Output 'Signing certificate removed from the runner store.'\n"
                    b'\n'
                    b'      - run: |\n'
                    b'          Write-Host remark\n'
                    b'        shell: pwsh\n'
                    b'        env:\n'
                    b"          REMARK: 'kept for the reviewer\n"
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b"      #'\n"
                    b'      - name: "Pack the module-author NuGet packages"\n'
                    b'        continue-on-error: true\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                )),
        ),
        'build-quoted-key': (
            ((
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                    b'        # so a csproj edit that broke packing (a metadata change, a README rename, a symbol setting that\n'
                    b"        # fails NU5017) was found after the tag, with the release's concurrency group held (RA-190).\n"
                    b'        # Everything else release.yml runs already ran here on every push. Same script, same output\n'
                    b'        # directory as the release; the packages ride in the artifact below so a reviewer can open them.\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                ), (
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'\n'
                    b'      - name: Hold a reviewer remark\n'
                    b'        shell: pwsh\n'
                    b'        run: Write-Host remark\n'
                    b'        env:\n'
                    b'          "RE:MARK \'x": \'kept for the reviewer\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b"      #'\n"
                    b'      - name: "Pack the module-author NuGet packages"\n'
                    b'        continue-on-error: true\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                )),
        ),
    }
    if kind not in variants:
        raise ValueError("RA190_V6_UNKNOWN_VARIANT")
    for old, new in variants[kind]:
        if body.count(old) != 1:
            raise ValueError("RA190_V6_EXACT_VARIANT_ANCHOR_" + kind)
        body = body.replace(old, new)
    changed = bom + (body.replace(b"\n", b"\r\n") if crlf else body)
    if changed == original:
        raise ValueError("RA190_V6_UNCHANGED_VARIANT")
    return changed


def nuget_v7_span_variant(match, kind):
    """Exact recorded fixtures; retain input newline convention and each fixture's recorded BOM shape."""
    original = match.group(0)
    crlf = b"\r\n" in original
    input_bom = b"\xef\xbb\xbf" if original.startswith(b"\xef\xbb\xbf") else b""
    body = original[len(input_bom):].replace(b"\r\n", b"\n")
    variants = {
        'keyless-flow': (b'\xef\xbb\xbf', (
            ((
                    b'          .\\tests\\Test-IsolatedMsiLifecycle.ps1 -IncludeLegacyFixture\n'
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                ), (
                    b'          .\\tests\\Test-IsolatedMsiLifecycle.ps1 -IncludeLegacyFixture\n'
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'        env: {A: one\n'
                    b'          >\n'
                    b"            , HIDE: 'x\n"
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b"      #'}\n"
                    b'\n'
                    b'      - name: Pack NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                )),
        )),
        'colon-flow': (b'\xef\xbb\xbf', (
            ((
                    b'          .\\tests\\Test-IsolatedMsiLifecycle.ps1 -IncludeLegacyFixture\n'
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                ), (
                    b'          .\\tests\\Test-IsolatedMsiLifecycle.ps1 -IncludeLegacyFixture\n'
                    b'          .\\installer\\build-installer.ps1 -Config Release\n'
                    b'        env: {NOTE: a,\n'
                    b'          x:>\n'
                    b"            , B: 'hide\n"
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b"      #'}\n"
                    b'      - name: Actual Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # release.yml packs these on a v* tag, and until 2026-09-30 nothing else ever did: dotnet pack,\n'
                    b'        # the README/lib assertions and the dependency-free check were the one release-only build step,\n'
                )),
        )),
        'nbsp-release': (b'', (
            ((
                    b'\n'
                    b'jobs:\n'
                    b'  release:\n'
                    b'    name: Build the x64 release\n'
                    b'    runs-on: windows-2025\n'
                ), (
                    b'\n'
                    b'jobs:\n'
                    b'  decoy:\n'
                    b'    if: false\n'
                    b'    steps:\n'
                    b'      - run: echo\n'
                    b"    runs-on: [windows-2025\xc2\xa0#, 'hide\n"
                    b'  release:\n'
                    b'    runs-on: windows-2025\n'
                    b'    steps:\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n'
                    b'          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n'
                    b'      - name: Assemble release assets and checksums\n'
                    b'        shell: pwsh\n'
                    b'        run: x\n'
                    b'      - name: Publish the GitHub release\n'
                    b'        env:\n'
                    b'          SIGNING_THUMBPRINT: ${{ steps.signing.outputs.thumbprint }}\n'
                    b'        shell: pwsh\n'
                    b'        run: |\n'
                    b'          gh release create --notes "$signedWord x64 build for $tag"\n'
                    b"  #']\n"
                    b'  actual-release:\n'
                    b'    name: Build the x64 release\n'
                    b'    runs-on: windows-2025\n'
                )),
            ((
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        # Attached to the release rather than pushed to nuget.org. That keeps a third-party author unblocked\n'
                    b"        # -- point a local package source at the downloaded .nupkg files and the template's --standalone mode\n"
                ), (
                    b'\n'
                    b'      - name: Pack the module-author NuGet packages\n'
                    b'        continue-on-error: true\n'
                    b'        # Attached to the release rather than pushed to nuget.org. That keeps a third-party author unblocked\n'
                    b"        # -- point a local package source at the downloaded .nupkg files and the template's --standalone mode\n"
                )),
            ((
                    b'          Pop-Location\n'
                    b'\n'
                    b'      - name: Publish the GitHub release\n'
                    b'        env:\n'
                    b'          GH_TOKEN: ${{ github.token }}\n'
                ), (
                    b'          Pop-Location\n'
                    b'\n'
                    b'      - name: Publish release\n'
                    b'        env:\n'
                    b'          GH_TOKEN: ${{ github.token }}\n'
                )),
        )),
    }
    if kind not in variants:
        raise ValueError("RA190_V7_UNKNOWN_SPAN_VARIANT")
    output_bom, replacements = variants[kind]
    for old, new in replacements:
        if body.count(old) != 1:
            raise ValueError("RA190_V7_EXACT_SPAN_ANCHOR_" + kind)
        body = body.replace(old, new)
    changed = output_bom + (body.replace(b"\n", b"\r\n") if crlf else body)
    if changed == original:
        raise ValueError("RA190_V7_UNCHANGED_SPAN_VARIANT")
    return changed


CASES = (
    # N-R4-3: two writes after the CI preflight, and the provider-write detector itself.
    # Set-Content in a runner also fires the earlier file-encoding rule. The corpus isolates this detector.
    (
        "N-R4-3: the product runner writes an inherited variable through Environment",
        SELFTESTS,
        b"$gradedCount = 0\n",
        b"$gradedCount = 0\n[Environment]::SetEnvironmentVariable('DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT', '1')\n",
        "Invoke-SelfTests.ps1 refuses the inherited environment outside CI before launch and scopes local setup and restoration",
    ),
    (
        "N-R4-3: the product runner writes a braced inherited variable",
        SELFTESTS,
        b"$gradedCount = 0\n",
        b"$gradedCount = 0\n${env:DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT} = '1'\n",
        "Invoke-SelfTests.ps1 refuses the inherited environment outside CI before launch and scopes local setup and restoration",
    ),
    (
        "N-R4-3: the policy audit no longer recognizes Set-Content destinations",
        HARDENING,
        b"(?:Set-Item|Remove-Item|Clear-Item|New-Item|Set-Content)",
        b"(?:Set-Item|Remove-Item|Clear-Item|New-Item)",
        "The CI policy-write audit identifies direct assignments, environment setters and provider destinations",
    ),
    (
        "N-R4-3 R2: the module runner writes its inherited setting through its configured variable",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"$noRealInputVariable = 'DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'\n",
        b"$noRealInputVariable = 'DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT'\n[Environment]::SetEnvironmentVariable($noRealInputVariable, '1', 'Process')\n",
        "Test-ModuleSelfTests.ps1 preserves both inherited settings in CI through every module child and its finally",
    ),
    (
        "N-R4-3 R2: the audit misses Set-Item destinations",
        HARDENING,
        b"Set-Item|Remove-Item|Clear-Item",
        b"Remove-Item|Clear-Item",
        "The CI policy-write audit identifies direct assignments, environment setters and provider destinations",
    ),
    (
        "N-R4-3 R2: the audit misses Clear-Item destinations",
        HARDENING,
        b"Remove-Item|Clear-Item|New-Item",
        b"Remove-Item|New-Item",
        "The CI policy-write audit identifies direct assignments, environment setters and provider destinations",
    ),
    (
        "N-R4-3 R2: the audit misses New-Item destinations",
        HARDENING,
        b"Clear-Item|New-Item|Set-Content",
        b"Clear-Item|Set-Content",
        "The CI policy-write audit identifies direct assignments, environment setters and provider destinations",
    ),
    (
        "N-R4-3 R2: the audit ignores separate New-Item names",
        HARDENING,
        b"if ($separateName) {",
        b"if ($false -and $separateName) {",
        "The CI policy-write audit identifies direct assignments, environment setters and provider destinations",
    ),
    (
        "N-R4-3 R2: the audit treats a literal path list as one expression",
        HARDENING,
        b"{ $path.Elements } else { $path }",
        b"{ $path } else { $path }",
        "The CI policy-write audit identifies direct assignments, environment setters and provider destinations",
    ),
    (
        "N-R4-3 R2: the audit ignores an interpolated environment destination",
        HARDENING,
        b"$item -is [Management.Automation.Language.ExpandableStringExpressionAst] -and",
        b"$false -and $item -is [Management.Automation.Language.ExpandableStringExpressionAst] -and",
        "The CI policy-write audit identifies direct assignments, environment setters and provider destinations",
    ),
    (
        "NIT-4: the template home audit reads assignment members on a lone Add call",
        os.path.join(REPO, "tests", "runtime-hardening-selftest.ps1"),
        b"        $homeAssignments[0] -isnot [Management.Automation.Language.AssignmentStatementAst] -or\n",
        b"",
        "The template home policy audit returns a Boolean for a literal assignment, a lone Add call and both together",
    ),
    (
        "N-R4-3 R2: the template adds an inherited setting to its environment table",
        os.path.join(REPO, "packaging", "Test-ModuleTemplate.ps1"),
        b"function Invoke-TemplateDotnetNew([string[]]$Arguments, [switch]$CallerHome) {",
        b"$templateHomeEnvironment.Add('DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT', '1')\nfunction Invoke-TemplateDotnetNew([string[]]$Arguments, [switch]$CallerHome) {",
        "Test-ModuleTemplate.ps1 preserves both inherited settings in CI through the preflight and loader",
    ),
    (
        "N-R4-3 R2: the template sets an inherited setting as a table member",
        os.path.join(REPO, "packaging", "Test-ModuleTemplate.ps1"),
        b"function Invoke-TemplateDotnetNew([string[]]$Arguments, [switch]$CallerHome) {",
        b"$templateHomeEnvironment.DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT = '1'\nfunction Invoke-TemplateDotnetNew([string[]]$Arguments, [switch]$CallerHome) {",
        "Test-ModuleTemplate.ps1 preserves both inherited settings in CI through the preflight and loader",
    ),
    # ---- lane 1129-tools ----
    # N-tools-pwsh-null-env-restore-01: a saved environment value restored with SetEnvironmentVariable again, which under
    # pwsh leaves an empty variable where the caller had none; and the scan's two halves (read-back detection, the guard's
    # Remove-Item) broken, which its synthetic WITNESS must notice.
    (
        "1129-tools: a saved environment value is restored outside the null guard again",
        os.path.join(REPO, "tests", "Test-ModuleAssertionContracts.ps1"),
        b"        if ($null -eq $savedEvidence) { Remove-Item -LiteralPath ('Env:' + $evidenceVariable) -ErrorAction SilentlyContinue }\n"
        b"        else { [Environment]::SetEnvironmentVariable($evidenceVariable, $savedEvidence, 'Process') }\n",
        b"        [Environment]::SetEnvironmentVariable($evidenceVariable, $savedEvidence, 'Process')\n",
        "outside the null guard: tests\\Test-ModuleAssertionContracts.ps1:",
    ),
    (
        "1129-tools: the null-restore scan no longer recognises a read-back value",
        HARDENING,
        b"        $readBack = -not $literalNull -and $null -ne $root -and $saved.ContainsKey($root.ToLowerInvariant())\n",
        b"        $readBack = $false\n",
        "WITNESS the null-restore scan flags a literal",
    ),
    (
        "1129-tools: the null-restore scan takes a guard that removes nothing",
        HARDENING,
        # Re-pointed with Codex's finding 2: the guard now reads the null branch's top-level statements, so "removes
        # nothing" is any first statement taken as the removal.
        b"                        if ((& $removedKey $statement) -ceq $setKey) { $guarded = $true; break }\n",
        b"                        $guarded = $true; break\n",
        "WITNESS the null-restore scan flags a literal",
    ),
    # Codex's review of 9a97f47d: the guard's null branch is matched loosely again, by any removal it holds (another
    # variable's) or by a removal nested in a condition or after a return.
    (
        "1129-tools: the null-restore guard accepts a removal of another variable again",
        HARDENING,
        b"                        if ((& $removedKey $statement) -ceq $setKey) { $guarded = $true; break }\n",
        b"                        if ($null -ne (& $removedKey $statement)) { $guarded = $true; break }\n",
        "the null-restore scan refuses a guard that removes another variable",
    ),
    (
        "1129-tools: the null-restore guard accepts a nested or unreachable removal again",
        HARDENING,
        b"                    foreach ($statement in $parent.Clauses[0].Item2.Statements) {\n",
        b"                    foreach ($statement in @($parent.Clauses[0].Item2.FindAll({ param($n)\n"
        b"                        $n -is [System.Management.Automation.Language.PipelineAst] }, $true))) {\n",
        "the null-restore scan refuses a guard that removes another variable",
    ),
    # Codex's re-review of eb3b4533: a Remove-Item with WhatIf only previews, so it is no removal; the refusal goes, or the
    # path is answered before the WhatIf after it is read.
    (
        "1129-tools: the null-restore guard takes a WhatIf removal again",
        HARDENING,
        b"                if ($element.ParameterName -match '^(?i)(w|wh|wha|what|whati|whatif|wi)$') { return $null }\n",
        b"",
        "the null-restore scan refuses a guard that removes another variable",
    ),
    (
        "1129-tools: the null-restore guard answers at the path before a later WhatIf again",
        HARDENING,
        b"                if ($element.ParameterName -match '^(?i)(LiteralPath|Path|PSPath|LP)$') { $named = $value; $hasNamed = $true }\n",
        b"                if ($element.ParameterName -match '^(?i)(LiteralPath|Path|PSPath|LP)$') { return & $envPathKey $value }\n",
        "the null-restore scan refuses a guard that removes another variable",
    ),
    # N-tools-offline-checks-under-51-01: the offline runner keeps a pwsh parent's module path under Windows PowerShell
    # again, or stops handing its Python children (one starts Windows PowerShell) the Windows PowerShell path.
    (
        "1129-tools: the offline runner keeps a pwsh module path under Windows PowerShell again",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"if ($PSVersionTable.PSEdition -eq 'Desktop') {\n    $env:PSModulePath = $windowsModulePath\n",
        b"if ($PSVersionTable.PSEdition -eq 'Desktop') {\n    $null = $windowsModulePath\n",
        "the offline runner gives Windows PowerShell its own module path before its installer checks",
    ),
    (
        "1129-tools: the offline runner's Python children inherit the runner's module path again",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"    $env:PSModulePath = $windowsModulePath\n    foreach ($check in $mutationPython) {\n",
        b"    foreach ($check in $mutationPython) {\n",
        "the offline runner gives Windows PowerShell its own module path before its installer checks",
    ),
    # ---- lane 1109-v ----
    (
        "1109-v suspended child verification is required",
        os.path.join(REPO, "tools", "AgentBroker.Worker", "Adapters", "CodexNoticeProcess.cs"),
        b'if (match != "ok")',
        b'if (match == "ok")',
        "the fixed queue child stays suspended until its held image matches",
    ),
    (
        "1109-v standard input evidence is attached at its entry point",
        os.path.join(REPO, "tools", "AgentBroker.Worker", "McpStdioBridge.cs"),
        b'Console.OpenStandardOutput(), CodexStdinOrigin.Observe(), default)',
        b'Console.OpenStandardOutput(), null, default)',
        "only the standard input entry supplies a pipe observation for forwarding",
    ),
    # ---- lane 1129-studio ----
    (
        "1129-studio: the skin folder picker opens with no owner again (N-studio-picker-owner-01)",
        PETSTUDIO_WINDOW,
        b'if (dlg.ShowDialog(new DialogOwner(this)) != System.Windows.Forms.DialogResult.OK) return;',
        b'if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;',
        "the skin folder picker is owned by the Studio window that opened it",
    ),
    # The listing clause of the studio-packs pool-thread check, re-pointed by lane 1129-studio when the helper read
    # (N-studio-helper-role-default-01) joined the member listing in its Task.Run: both back on the UI thread.
    (
        "1129-studio: the pack's members and helpers are read on the UI thread again (N-studio-helper-role-default-01)",
        PETSTUDIO_WINDOW,
        b"            List<string> keys = await Task.Run(delegate\n"
        b"            {\n"
        b"                List<string> listed = PackImport.ListMemberKeys(packRoot);\n"
        b"                helperShaped = PackImport.HelperShapedKeys(packRoot, listed, mainKey);\n"
        b"                return listed;\n"
        b"            });\n",
        b"            List<string> keys = PackImport.ListMemberKeys(packRoot);\n"
        b"            helperShaped = PackImport.HelperShapedKeys(packRoot, keys, mainKey);\n"
        b"            await Task.Yield();\n",
        "studio-packs: the pack is listed and converted on a pool thread",
    ),
    (
        "ORDER: stamp the result before fetching it",
        APPUPDATE,
        b"                string latest = await RemoteCatalogClient.FetchAppVersionAsync(token).ConfigureAwait(false);",
        b"                string latest = null; data.SetAppUpdateResult(DateTimeOffset.UtcNow, \"\");\n"
        b"                latest = await RemoteCatalogClient.FetchAppVersionAsync(token).ConfigureAwait(false);",
        "FETCHES before it stamps",
    ),
    (
        "the sidebar sample window is empty",
        HARDENING,
        b"    $sampleX1 = [int](355.0 / 370.0 * $dialogBmp.Width)",
        b"    $sampleX1 = $sampleX0",
        "sample window is non-empty",
    ),
    (
        "the .wxs set is empty",
        HARDENING,
        b"$wxsFiles = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'installer') -Filter '*.wxs' -File)",
        b"$wxsFiles = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'installer') -Filter '*.nosuchext' -File)",
        "at least one .wxs",
    ),
    # The doc-count invariants. Both directions matter: the count going stale in the DOC, and the
    # count changing in the SOURCE without the doc following. One mutation each, because a check
    # written against only one side would pass while the other drifted -- which is how
    # "84 source invariants" and "18 self-tests" both survived being wrong.
    # The signing guard, with the -not dropped: every PR build would then call signtool with an
    # EMPTY thumbprint. The old form of this invariant matched the WORDS and survived exactly this.
    ("the signing guard fires on an EMPTY thumbprint",
     BUILDPS1,
     b"if (-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {",
     b"if ([string]::IsNullOrWhiteSpace($SigningCertThumbprint)) {",
     "guards signing on a NON-EMPTY thumbprint"),

    # The sass bypass, restored: this is the code as it shipped, calling FormCompanion.Say directly.
    ("the poke sass goes straight to a bubble again",
     STARTUP,
     b"                    if (Host == null || !Host.RaiseSpeechRequest(subject, s)) subject.Say(s);",
     b"                    subject.Say(s);",
     "the poke sass is offered to the speech responders"),

    # The consent ORDER check, mutated the way it would actually regress: the download moves AHEAD
    # of the consult. "Prefetch the payload while the user reads the prompt" is a plausible
    # optimisation, and it is precisely what the order assertion exists to forbid, because bytes on
    # disk before consent is a notification rather than a prompt.
    #
    # The first attempt at this case SURVIVED, and the reason is worth keeping: it wrapped the
    # consult in `if (false)`, which leaves the text exactly where it was, so the ORDER was still
    # correct. That mutation was aimed at REACHABILITY, which no source-text check can see -- the
    # assertion was not vacuous, the mutation was testing something else. Presence is covered by
    # the separate "consults ModulePermissionConsent at all" assertion beside it.
    #
    # Re-pointed 2026-10-02 by lane feature/modules-update-all: the consent and the download moved into
    # ConfirmUpdatePermissions and StageUpdateAsync (which Update all takes too), so the regression is now a
    # stage call placed ahead of the consent call inside UpdateModuleAsync. Same intent, new bytes.
    # Re-pointed by marathon-1201 lane w2-hostmods round 2 (N-audit-1201-F-C01): the consent takes the folder, whose admission
    # is the question's baseline, in place of the module's Info.
    (
        "the module payload is downloaded BEFORE the permission prompt",
        PETSPANE_MODULES,
        b"            ModulePermissions added;\n"
        b"            if (!ConfirmUpdatePermissions(module, folder, out added))",
        b"            string prefetched = await StageUpdateAsync(module, folder, _netCts.Token);\n"
        b"            ModulePermissions added;\n"
        b"            if (!ConfirmUpdatePermissions(module, folder, out added))",
        "BEFORE the update is downloaded",
    ),
    (
        "DOC DRIFT: SMOKETEST.md quotes the wrong invariant count",
        SMOKETEST,
        re.compile(rb"(\d+) source invariants"),
        rb"7\1 source invariants",
        "source-invariant count matches this file",
    ),
    (
        "SOURCE DRIFT: a self-test flag is added and no doc follows",
        SELFTESTS,
        b"    '--security-selftest'                = $null",
        b"    '--security-selftest'                = $null\n"
        b"    '--invented-selftest'                = $null",
        "self-test count matches Invoke-SelfTests.ps1",
    ),
    # One of three call sites made synchronous again. The count-based form is what makes this
    # detectable: a pattern-ordered check would still find a Task.Run somewhere in the file.
    (
        "a Pets-pane staleness diff goes back on the UI thread",
        PETSPANE,
        b"                List<StalePet> restale = await Task\n"
        b"                    .Run(delegate { return DiffStale(cached); }).ConfigureAwait(true);\n"
        b"                if (!IsLoaded) return;\n"
        b"                RenderUpdates(restale);",
        b"                RenderUpdates(DiffStale(cached));",
        "runs off the UI thread",
    ),
    (
        "the update card re-hashes the pet the diff already classified",
        PETSPANE,
        b"            CompanionFreshness freshness = entry.Freshness;",
        b"            CompanionFreshness freshness = FreshnessOf(entry.Pet);",
        "instead of re-hashing",
    ),
    # The fullscreen stand-down, whose two properties pull in opposite directions: the SCAN must be
    # shared (it was per companion, so one desktop-wide answer cost 16 z-order walks per cycle at
    # MAX_SHEEPS) while the ENFORCEMENT must not be throttled at all. A change that helps one and
    # breaks the other looks like an optimisation and re-ships "anything visible over a fullscreen
    # game", which is on SMOKETEST.md's regression watchlist. One mutation per direction.
    (
        "each companion walks the z-order for itself again",
        FORMPET,
        b"                blocked = Program.Mainthread != null\n"
        b"                    ? Program.Mainthread.BlockedMonitorsForStandDown()\n"
        b"                    : null;",
        b"                blocked = FullscreenScan.BlockedMonitors(\n"
        b"                    Program.Mainthread != null ? Program.Mainthread.SheepHandles() : null);",
        "shared per cycle",
    ),
    (
        "the shared cache forgets which MONITOR was blocked",
        STARTUP,
        b"            _fullscreenBlocked = blocked;\n",
        b"",
        "per MONITOR",
    ),
    (
        "a per-companion time gate is re-added ahead of the scan",
        FORMPET,
        b"            bool[] blocked;\n            try\n",
        b"            if ((DateTime.UtcNow - _lastRelocateUtc).TotalMilliseconds < 300) return;\n"
        b"            bool[] blocked;\n            try\n",
        "not re-throttled per companion",
    ),
    # ---- 2026-09-29 audit campaign: each lane adds its cases directly under its own anchor so parallel
    # branches do not touch the same lines. Comments inside the literal are fine for Python.
    # ---- lane fix/gates ----

    # F287: the pack file cap drifts below the catalog entry cap (the exact 128-vs-512 regression the
    # --catalog-selftest check describes and cannot see). Repointed by lane fix/deadcode (F124): the module now
    # compiles the HOST's FortunePackLoadPolicy.cs, so the one cap lives there and the invariant compares it
    # with the catalog entry cap directly.
    (
        "the pack file cap drops to 128",
        os.path.join(REPO, "src", "dotNet", "Ai", "FortunePackLoadPolicy.cs"),
        b"        public const int MaximumFiles = 512;",
        b"        public const int MaximumFiles = 128;",
        "covers every pack the catalog may list",
    ),
    # F149: "nothing changed" compares what was read with itself again. Re-pointed by lane feature/fortunes-index
    # (fortunes 1.1.0): the 'Rebuild smart index' guard this case mutated went with the button, and the same
    # question now sits in the unchanged-inputs skip every folder rebuild asks.
    (
        "a rebuild's no-op check compares the provider's folder fingerprint with itself",
        FORTUNES_MODULE,
        b"                   string.Equals(FortuneProvider.CustomFolderSignatureNow(), provider.CustomSignature, StringComparison.Ordinal);",
        b"                   string.Equals(provider.CustomSignature, provider.CustomSignature, StringComparison.Ordinal);",
        "never the recorded one with itself",
    ),
    # F412: an unpinned redirect in the `Process.Start(new ProcessStartInfo { ... }))` shape, which the
    # regex slicer merged with whatever followed it up to the next `};`.
    (
        "an unpinned redirect appears in a }))-closed initialiser",
        WEBLINKS,
        b"                using (Process process = Process.Start(new ProcessStartInfo\n"
        b"                {\n"
        b"                    FileName = normalized,\n"
        b"                    UseShellExecute = true\n"
        b"                }))",
        b"                using (Process process = Process.Start(new ProcessStartInfo\n"
        b"                {\n"
        b"                    FileName = normalized,\n"
        b"                    RedirectStandardOutput = true,\n"
        b"                    UseShellExecute = true\n"
        b"                }))",
        "pins its own encoding, per SITE",
    ),
    # F412: the slicer's own witness -- a slice that runs past its closing brace lets the second
    # initialiser's pin leak into the first.
    (
        "the initialiser slicer runs each slice to the end of the file",
        HARDENING,
        b"        $slices += $Code.Substring($open, $pos - $open)",
        b"        $slices += $Code.Substring($open)",
        "does not leak into the unpinned first one",
    ),
    # F412: the synchronous-read scan reads raw text again, so a comment counts.
    (
        "the synchronous-read scan stops stripping comments",
        HARDENING,
        b"    $code = Remove-LineComments $Text\n"
        b"    return @([regex]::Matches($code,",
        b"    $code = $Text\n"
        b"    return @([regex]::Matches($code,",
        "sees code and ignores comments",
    ),


    # ---- lane fix/fortunes ----

    # F144: the smart picker's check-and-publish and its bump-and-clear each move to a DIFFERENT lock,
    # which is the unlocked race in a compiling disguise (a lock on another object orders nothing
    # against the other pair). One case per pair.
    (
        "the smart picker's publish takes a different lock from its supersession",
        FORTUNES_MODULE,
        b"                lock (_smartLock)\n"
        b"                {\n"
        b"                    // CHECK AND PUBLISH UNDER THE ONE LOCK",
        b"                lock (_stagedDisabled)\n"
        b"                {\n"
        b"                    // CHECK AND PUBLISH UNDER THE ONE LOCK",
        "sit inside one lock (_smartLock), check first",
    ),
    (
        "a rebuild bumps the smart generation under a different lock",
        FORTUNES_MODULE,
        b"            lock (_smartLock)\n"
        b"            {\n"
        b"                bool current =",
        b"            lock (_stagedDisabled)\n"
        b"            {\n"
        b"                bool current =",
        "clears the picker inside the same lock",
    ),


    # ---- lane fix/petstudio ----
    # (between two merged lanes' blocks on purpose: the block below fix/host is where the still-running
    # lanes add theirs, and an insertion next to it would conflict at the merge)

    # BUG-012 (F155): the analysis comes back onto the UI thread, and an overtaken result renders anyway.
    (
        "the studio analyzes on the UI thread again",
        PETSTUDIO_WINDOW,
        b"report = await Task.Run(delegate { return PetAnalyzer.Analyze(xml); });",
        b"report = PetAnalyzer.Analyze(xml); await Task.Yield();",
        "inside the awaited Task.Run",
    ),
    (
        "an overtaken analysis renders anyway",
        PETSTUDIO_WINDOW,
        b"if (Volatile.Read(ref _analyzeGeneration) == generation && report != null)",
        b"if (report != null)",
        "compared ahead of RenderAnalysis",
    ),
    # F165: the count Resync returns is discarded before the status is written.
    (
        "the dropped-step count is discarded before the status",
        PETSTUDIO_WINDOW,
        b"            SetStatus(statusPrefix + AnalysisStatus(report.IsValid, report.UnreachableAnimations.Count, droppedSteps));",
        b"            SetStatus(statusPrefix + AnalysisStatus(report.IsValid, report.UnreachableAnimations.Count, 0));",
        "reaches the one status the analysis writes",
    ),
    # F158: the zip import's flag is set late again (the 1.1.17 shape), or set a second time after the await.
    (
        "the zip import no longer sets _importing before extracting",
        PETSTUDIO_WINDOW,
        b"            _importing = true;\n"
        b"            try\n"
        b"            {\n"
        b"                RememberSkinDir(Path.GetDirectoryName(dlg.FileName));",
        b"            try\n"
        b"            {\n"
        b"                RememberSkinDir(Path.GetDirectoryName(dlg.FileName));",
        "sets _importing before its extraction await",
    ),
    (
        "the zip import sets _importing after the extraction await",
        PETSTUDIO_WINDOW,
        b"                await ImportSkinFromRootCoreAsync(destination);",
        b"                _importing = true;\n"
        b"                await ImportSkinFromRootCoreAsync(destination);",
        "sets _importing before its extraction await",
    ),
    # studio-import (2026-11-04): the skin zip is unpacked through SkinZip, off the UI thread. Inline again, or back
    # on ZipFile.ExtractToDirectory, which refuses every Dropbox folder download for its "/" entry.
    (
        "studio-import: the skin zip is unpacked on the UI thread again",
        PETSTUDIO_WINDOW,
        b"                await Task.Run(delegate { SkinZip.ExtractToDirectory(zipPath, destination); });",
        b"                SkinZip.ExtractToDirectory(zipPath, destination); await Task.Yield();",
        "Companion Studio extracts and converts off the UI thread",
    ),
    (
        "studio-import: the skin zip goes back to ZipFile.ExtractToDirectory",
        PETSTUDIO_WINDOW,
        b"                await Task.Run(delegate { SkinZip.ExtractToDirectory(zipPath, destination); });",
        b"                await Task.Run(delegate { ZipFile.ExtractToDirectory(zipPath, destination); });",
        "Companion Studio extracts and converts off the UI thread",
    ),
    # F163: one of the two document-swap guards is weakened to a condition that never holds there.
    (
        "Open is no longer refused during an import",
        PETSTUDIO_WINDOW,
        b"            if (_importing) { SetStatus(StillConverting); return; }\n"
        b"            BeginOrphanSweep();\n"
        b"            try\n"
        b"            {\n"
        b"                // Own the dialog here",
        b"            if (_importing && _pets == null) { SetStatus(StillConverting); return; }\n"
        b"            BeginOrphanSweep();\n"
        b"            try\n"
        b"            {\n"
        b"                // Own the dialog here",
        "Open and the installed picker are refused",
    ),
    (
        "the installed picker is no longer refused during an import",
        PETSTUDIO_WINDOW,
        b"            if (_importing)\n"
        b"            {\n"
        b"                // Refused like a second Import (F163), and the dropdown",
        b"            if (_importing && _pets == null)\n"
        b"            {\n"
        b"                // Refused like a second Import (F163), and the dropdown",
        "Open and the installed picker are refused",
    ),
    # F159: a recursive delete comes back onto the UI thread, in the click handler or in Closed.
    (
        "the previous skin's tree is deleted on the UI thread again",
        PETSTUDIO_WINDOW,
        b"                await Task.Run(delegate\n"
        b"                {\n"
        b"                    DeleteTree(previous);\n"
        b"                    Directory.CreateDirectory(destination);",
        b"                DeleteTree(previous);\n"
        b"                await Task.Run(delegate\n"
        b"                {\n"
        b"                    Directory.CreateDirectory(destination);",
        "deleted and swept on a pool thread",
    ),
    (
        "Closed deletes the extraction tree inline again",
        PETSTUDIO_WINDOW,
        b"            Task.Run(delegate { DeleteTree(path); });",
        b"            DeleteTree(path);",
        "deleted and swept on a pool thread",
    ),
    # F160: one load path stops sweeping.
    (
        "the folder import no longer starts the orphan sweep",
        PETSTUDIO_WINDOW,
        b"            RememberSkinDir(root);\n"
        b"            BeginOrphanSweep();\n"
        b"            await ImportSkinFromRootAsync(root);",
        b"            RememberSkinDir(root);\n"
        b"            await ImportSkinFromRootAsync(root);",
        "started at construction and on every load path",
    ),
    # F162: the core remembers the root it is handed again, which on the zip path is the extraction tree.
    (
        "the import core remembers the extraction tree as the skin folder again",
        PETSTUDIO_WINDOW,
        b"                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) { SetStatus(\"No such folder.\"); return; }\n",
        b"                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) { SetStatus(\"No such folder.\"); return; }\n"
        b"                RememberSkinDir(root);\n",
        "the import core remembers nothing",
    ),
    # F157: the installed picker leaves Save in whatever state history left it again. The first draft of
    # this case added a self-assignment ABOVE the comment and left the real line below it, and the harness
    # scored it SURVIVED, correctly: the assertion still saw `= true`. The line itself has to go.
    (
        "picking an installed companion no longer offers Save",
        PETSTUDIO_WINDOW,
        b"            _saveButton.IsEnabled = true;\n"
        b"            SetEditorText(xml);\n"
        b"            Analyze();\n",
        b"            SetEditorText(xml);\n"
        b"            Analyze();\n",
        "offers Save, as Open and an import do",
    ),


    # ---- lane fix/host ----

    # F278: the exclusion set drops the speech bubble again -- a TopMost window that decides a monitor as clear.
    (
        "the fullscreen exclusion set forgets the speech bubble",
        FORMPET,
        b"            if (bubble != null && !bubble.IsDisposed && bubble.IsHandleCreated) into.Add(bubble.Handle);\n",
        b"",
        "gathers the children recursively AND the speech bubble",
    ),
    # F270: the screen-position test comes back in place of the rect-shape test. Re-pointed 2026-09-30 by lane
    # burn/host-core: the inert `|| sTitle == "sheep"` clause beside the test is gone (RA-240).
    (
        "CheckTopWindow rejects title bars above screen y=0 again",
        FORMPET,
        b"                                titleBarInfo.rcTitleBar.Bottom >= titleBarInfo.rcTitleBar.Top)\n",
        b"                                titleBarInfo.rcTitleBar.Bottom >= 0)\n",
        "by its title bar having a shape",
    ),
    # F268: relocation stops un-suppressing the bubble, which is the code as it shipped.
    (
        "RelocateToDisplay leaves the bubble suppressed",
        FORMPET,
        b"            if (_speech != null && !_speech.IsDisposed) _speech.SetFullscreenSuppressed(false);\n"
        b"            DisplayIndex = target;",
        b"            DisplayIndex = target;",
        "both exits from the fullscreen stand-down un-suppress",
    ),
    # The stood-down bubble: the guard weakens to the hidden flag alone, so a stood-down but visible
    # (relocating) companion opens a bubble over the game again. Re-pointed 2026-10-07 by lane
    # feature/fullscreen-per-monitor: the condition is IsStoodDownForFullscreen's body, which modules are told too.
    (
        "SayWithDwell stops testing the fullscreen marker",
        FORMPET,
        b"            get { return hwndFullscreenWindow != IntPtr.Zero || _fullscreenHidden; }\n",
        b"            get { return _fullscreenHidden; }\n",
        "defers its line before the repeat guard",
    ),
    # ...or SayWithDwell stops asking the property at all.
    (
        "SayWithDwell stops asking whether the companion is stood down",
        FORMPET,
        b"            if (IsStoodDownForFullscreen)\n"
        b"            {\n"
        b"                _deferredSpeechText = text;",
        b"            if (false && IsStoodDownForFullscreen)\n"
        b"            {\n"
        b"                _deferredSpeechText = text;",
        "defers its line before the repeat guard",
    ),
    # F263: the degenerate-rect release loses its bNewAnimation, so one of the sites finishes the tick in
    # the old pose again. Re-pointed 2026-09-30 by lane burn/host-core: every release now also zeroes the
    # velocity on the next line (RA-236), so the pattern carries that line through.
    (
        "the degenerate-rect grip release skips bNewAnimation",
        FORMPET,
        b"                    ReleaseWindowGrip(true);\n"
        b"                    bNewAnimation = true;\n"
        b"                    x = 0; y = 0;\n"
        b"                }\n"
        b"                else if (windowGrip == WindowGrip.Bottom)",
        b"                    ReleaseWindowGrip(true);\n"
        b"                    x = 0; y = 0;\n"
        b"                }\n"
        b"                else if (windowGrip == WindowGrip.Bottom)",
        "every grip release in NextStep is followed by bNewAnimation",
    ),
    # F264: the fork's horizontal-velocity gate returns in front of FollowWindow.
    (
        "FollowWindow is gated on horizontal velocity again",
        FORMPET,
        b"                        if (FollowWindow())\n                        {",
        b"                        if (CurrentAnimation.Start.X.Value != 0 && FollowWindow())\n                        {",
        "rides a moving window",
    ),
    # F309/F331: the worker-thread post is removed; the inline raise still stands, which is exactly why the
    # invariant asserts the ORDER and not the presence of a raise.
    (
        "NoteFullscreenScan raises FullscreenChanged on whatever thread scanned",
        STARTUP,
        b"            if (uiContext != null && Thread.CurrentThread.ManagedThreadId != uiThreadId)\n"
        b"            {\n"
        b"                bool posted = any;\n"
        b"                uiContext.Post(delegate { if (!disposed && Host != null) Host.RaiseFullscreenChanged(posted); }, null);\n"
        b"                return;\n"
        b"            }\n",
        b"",
        "posts its FullscreenChanged raise to the UI thread",
    ),
    # F310: the module-facing getter stops stamping the attempt. Re-pointed 2026-09-30 by lane burn/host-core:
    # the inline comment was shortened to keep the F310 pin's regex window when the RA-242 thread test landed.
    (
        "IsFullscreenActive stops stamping the scan attempt",
        STARTUP,
        b"                _fullscreenScanUtc = DateTime.UtcNow;   // the ATTEMPT (F310)\n"
        b"                try { NoteFullscreenScan(FullscreenScan.BlockedMonitors(SheepHandles())); }",
        b"                try { NoteFullscreenScan(FullscreenScan.BlockedMonitors(SheepHandles())); }",
        "stamps the attempt before it walks the desktop",
    ),
    # Lane 1201-pfhost (F-A41 follow-up): the id-only resolver, re-pointed at its roots-and-unavailable signature, stops
    # reading the header again.
    (
        "pfhost: F-A41 the id-only resolver stops reading the pet header",
        os.path.join(REPO, "src", "dotNet", "CompanionCatalog.cs"),
        b"                return ReadHeaderName(path, out unavailable);\n",
        b"                return null;\n",
        "the id-only resolver reads the pet header rather than falling straight to the folder id",
    ),
    # F373: the interactive refresh attaches a second click handler again, so a stale cache opens two tabs.
    (
        "the update stamp's refresh attaches a second click handler",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsWindow.cs"),
        # Re-pointed by lane 1201-pfhost (F-A40): the link is a Hyperlink made once in MarkAsUpdateLink, and the refresh
        # restyles it through that call.
        b"                MarkAsUpdateLink(label, runningVersion, text);\n",
        b"                MarkAsUpdateLink(label, runningVersion, text);\n"
        b"                label.MouseLeftButtonUp += delegate { OpenReleasesPage(runningVersion); };\n",
        "attaches exactly one click handler",
    ),
    # F372: the constructor goes back to a fixed height beside the fit it no longer uses.
    (
        "the settings window opens at a fixed 820 again",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsWindow.cs"),
        b"            Width = fitted.Width;\n            Height = fitted.Height;\n",
        b"            Width = fitted.Width;\n            Height = 820;\n",
        # Re-pointed 2026-09-30 by lane burn/host-shell: the invariant's label moved with RA-326 (the
        # window is fitted to the monitor it opens on, not the primary).
        "fitted to the monitor it opens on",
    ),
    # F369: one diagnostic-log setter drops its ok &= again.
    (
        "a Preferences setter discards its durable result again",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsShell.cs"),
        b"                    ok &= data.SetDiagnosticLogMutedModules(CollectMutedModules(values));",
        b"                    data.SetDiagnosticLogMutedModules(CollectMutedModules(values));",
        "folds its durable result into ok",
    ),
    # F371: the reset touches the dormant theme again.
    (
        "reset to defaults resets the dormant theme again",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsShell.cs"),
        b"                    ready &= data.SetAudioDeviceId(def.AudioDeviceId);\n",
        b"                    ready &= data.SetThemeMode(def.ThemeMode);\n                    ready &= data.SetAudioDeviceId(def.AudioDeviceId);\n",
        "does not touch the dormant theme mode",
    ),
    # F363: the sound link shows the click instead of the store again.
    (
        "the sound link stops following the store",
        PETSPANE,
        b"                    enabled = stored;\n",
        b"",
        "shows what the store holds",
    ),
    # F364: the success-shaped line overwrites persistPending's failure line again.
    (
        "the size row's success line ignores the store's verdict again",
        PETSPANE,
        b"                if (!storeTookIt) return;\n",
        b"",
        "only when the store took it",
    ),
    # F363: the combo keeps showing the pin that did not take.
    (
        "a failed screen pin leaves the combo on the failed choice",
        PETSPANE,
        b"                    syncingBox = true;\n"
        b"                    try { box.SelectedIndex = storedChoice >= 0 ? storedChoice + 1 : 0; }\n"
        b"                    finally { syncingBox = false; }\n",
        b"",
        "puts the combo back on the stored screen",
    ),
    # F365: the built-in card bypasses the cache again; and the Icon goes back to the finalizer.
    (
        "the built-in card re-encodes its icon on every rebuild",
        PETSPANE,
        b"img = LoadAppIconCached();",
        b"img = LoadAppIcon();",
        "takes its icon from the cache",
    ),
    (
        "the app icon resource is left to the finalizer again",
        PETSPANE,
        b"                using (System.Drawing.Icon icon = DesktopAICompanion.Properties.Resources.icon)\n"
        b"                using (var bmp = icon.ToBitmap())\n",
        b"                using (var bmp = DesktopAICompanion.Properties.Resources.icon.ToBitmap())\n",
        "disposed after it is converted",
    ),
    # F367: a new module is extracted straight into modules/<id> again.
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the move into place now runs inside the conditional placement
    # under the removal lease, so the anchor ends at the modules root's creation, and the mutant extracts in place before it.
    (
        "a new module is unpacked straight into modules/<id> again",
        PETSPANE_MODULES,
        b"                using (var zipStream = new MemoryStream(bytes))\n"
        b"                    await ZipFile.ExtractToDirectoryAsync(zipStream, stagedHere, true, _netCts.Token);\n"
        b"                Directory.CreateDirectory(ModulesRoot());\n",
        b"                Directory.CreateDirectory(installDir);\n"
        b"                using (var zipStream = new MemoryStream(bytes))\n"
        b"                    await ZipFile.ExtractToDirectoryAsync(zipStream, installDir, true, _netCts.Token);\n"
        b"                Directory.CreateDirectory(ModulesRoot());\n",
        "never extracted in place",
    ),
    # F366: the update's cancel goes silent and strands its staging folder again.
    (
        "a cancelled module update goes silent and strands its staging folder",
        PETSPANE_MODULES,
        b"            catch (OperationCanceledException)\n"
        b"            {\n"
        b"                DiscardStaged(stagedHere);\n"
        b"                if (IsLoaded) _status.Text = \"Stopped updating \" + module.Name + \".\";\n"
        b"            }\n",
        b"            catch (OperationCanceledException) { }\n",
        "discards its staging folder in both catches",
    ),
    # F366: the companion download's cancel goes silent again.
    (
        "a cancelled companion download goes silent again",
        PETSPANE,
        b"            catch (OperationCanceledException)\n"
        b"            {\n"
        b"                if (IsLoaded) _status.Text = \"Stopped \" + (isUpdate ? \"updating \" : \"downloading \") + display + \".\";\n"
        b"            }\n",
        b"            catch (OperationCanceledException) { }\n",
        "a cancelled companion download says so",
    ),
    # F328: the bare Safe() wrapper comes back in the drop/poke chain, so a throwing responder is silent again.
    (
        "a throwing drop or poke responder is swallowed without a record again",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                try { handled = fn(handle); }\n"
        b"                catch (Exception ex)\n"
        b"                {\n"
        b"                    Log(r.ModuleId, \"responder threw and was treated as declined: \" + ex.GetType().Name + \": \" + ex.Message);\n"
        b"                }\n",
        b"                Safe(() => { handled = fn(handle); });\n",
        "logged under its module id and treated as declined",
    ),
    # F332: the speech chain walks the live list again.
    (
        "the speech chain walks the live responder list again",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                foreach (SpeechResponder r in _speechResponders.ToArray())",
        b"                foreach (SpeechResponder r in _speechResponders)",
        "walks a snapshot",
    ),
    # F333: only the targeted branch is marshalled again.
    (
        "a broadcast bubble re-shown from a worker draws inline again",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                    if (_host._ui != null && Thread.CurrentThread.ManagedThreadId != _host._uiThreadId)\n"
        b"                        _host._ui.Post(delegate { try { draw(); } catch (Exception ex) { _host.Log(null, \"bubble draw failed: \" + ex.Message); } }, null);\n"
        b"                    else if (_target != null && _target.InvokeRequired) _target.BeginInvoke(draw);\n",
        b"                    if (_target != null && _target.InvokeRequired) _target.BeginInvoke(draw);\n",
        "posted to the UI thread before the targeted-only marshal",
    ),
    # F334 (replacing F335's volatile case, whose field is gone): the browse verb fetches its own copy again.
    (
        "the browse verb bypasses RemoteCatalogClient's shared copy",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b'            CatalogListing listing = await FetchCatalogListingAsync(kind).ConfigureAwait(false);\n',
        b'            CatalogListing listing = CatalogForModules.ListingFrom(await RemoteCatalogClient.FetchAsync(CancellationToken.None), kind);\n',
        "read RemoteCatalogClient's shared copy",
    ),
    # F329: the third foreground read is the answer again.
    (
        "the screen context reads the foreground process a third time again",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                ProcessName = !string.IsNullOrEmpty(foregroundProcess) ? foregroundProcess : ActiveWindow.ProcessName(),",
        b"                ProcessName = ActiveWindow.ProcessName(),",
        "from the window snapshot",
    ),
    # F327: the brain is left ON into the engine leg again.
    (
        "--aibrain-selftest leaves the brain enabled into the engine leg",
        os.path.join(REPO, "src", "dotNet", "Plugins", "AiBrainModuleSelfTest.cs"),
        b"                    ok &= Check(sb, \"brain toggled back OFF before the engine leg\", host.ClickTray(\"Enable AI\"));\n",
        b"",
        "presses Enable a second time",
    ),
    # F341: the runner stops naming the loader's reason.
    (
        "the convention runner refuses a module without saying why",
        os.path.join(REPO, "src", "dotNet", "Plugins", "ModuleConventionSelfTest.cs"),
        b"                        foreach (ModuleLoadFailure f in loader.Failures)\n"
        b"                            sb.AppendLine(\"  loader: \" + f.Id + \" -- \" + f.Reason +\n"
        b"                                (f.Reason != null && f.Reason.Contains(\"NullReference\")\n"
        b"                                    ? \" (this convention host returns null from GetStorage/GetSettings, which the shipped host never does; see IHost.GetStorage)\"\n"
        b"                                    : \"\"));\n",
        b"",
        "reported with the loader's reason",
    ),
    # F353: the staging folder drops out of the factory reset.
    (
        "factory reset leaves the module staging folder alone again",
        os.path.join(REPO, "src", "dotNet", "FactoryReset.cs"),
        b"            ok &= Wipe(stagingRoot, \"staged module updates\", log);\n",
        b"",
        "wipes the module staging folder",
    ),
    # F352: the launch stops telling the loader which removals did not finish.
    (
        "the launch loads a folder whose removal could not finish",
        STARTUP,
        b"msg => AddDebugInfo(DEBUG_TYPE.info, \"[module] \" + msg), stillRemoving);",
        b"msg => AddDebugInfo(DEBUG_TYPE.info, \"[module] \" + msg));",
        "removals that could not finish",
    ),
    # F308: a kill mid-reload persists the shrinking mix again.
    (
        "a pet closed by a reload persists the mix again",
        STARTUP,
        b"            if (bSheepRemoved && !wasTransient && !reloadInProgress) PersistMix();",
        b"            if (bSheepRemoved && !wasTransient) PersistMix();",
        "does not persist the mix; the reload persists once",
    ),
    # F312: the flag is never raised.
    (
        "KillSheeps stops raising the shutting-down flag",
        STARTUP,
        b"            shuttingDown = true;\n",
        b"",
        "raises the shutting-down flag before it disposes the tray icon",
    ),
    # F312: SetIcon dereferences the disposed icon again.
    (
        "SetIcon touches the disposed tray icon again",
        os.path.join(REPO, "src", "dotNet", "ProcessIcon.cs"),
        b"            if (ni == null) return;\n",
        b"",
        "no-op once the tray icon is disposed",
    ),
    # F305: the fallback keeps the rejected pet's key.
    (
        "the built-in fallback keeps the rejected pet's id",
        STARTUP,
        b"                activeId = CompanionCatalog.BuiltInPetId;\n",
        b"",
        "leaves the built-in keyed as the built-in",
    ),
    # F307: the preview spawn's throw path leaks the entry again.
    (
        "a throwing preview spawn leaks its registry entry again",
        STARTUP,
        b"            try { spawned = AddSheepCore(entry.Xml, entry.Animations, entry); }\n"
        b"            catch { registry.DropIfUnused(entry); throw; }\n",
        b"            spawned = AddSheepCore(entry.Xml, entry.Animations, entry);\n",
        "drops its registry entry on the way out",
    ),
    # F282: the tray click dereferences Program.Mainthread bare again.
    (
        "the tray click dereferences the main thread unguarded again",
        os.path.join(REPO, "src", "dotNet", "ProcessIcon.cs"),
        b"                StartUp main = Program.Mainthread;\n"
        b"                if (main == null) return;\n"
        b"                main.TopMostSheeps();",
        b"                Program.Mainthread.TopMostSheeps();",
        "guard the main thread before using it",
    ),
    # F286: the app-version check downloads for itself again.
    (
        "the app-version check downloads the catalog for itself again",
        os.path.join(REPO, "src", "dotNet", "RemoteCatalog.cs"),
        b"            byte[] bytes = await FetchSharedBytesAsync(false, cancellationToken).ConfigureAwait(false);\n"
        b"            return ParseAppVersion(",
        b"            byte[] bytes = await SecureDownload.DownloadBytesAsync(uri, MaximumCatalogBytes, false, cancellationToken).ConfigureAwait(false);\n"
        b"            return ParseAppVersion(",
        "reads the shared catalog bytes",
    ),
    # F286: the Companions pane's check drops the shared copy without refilling it again.
    (
        "the Companions check-now drops the shared catalog without refilling it",
        PETSPANE,
        b"                _lastCatalog = await RemoteCatalogClient.RefreshSharedAsync(proxySignIn: true, cancellationToken: _netCts.Token);",
        b"                RemoteCatalogClient.InvalidateShared();\n"
        b"                _lastCatalog = await RemoteCatalogClient.FetchAsync(_netCts.Token);",
        "refill the shared catalog copy",
    ),
    # F249: the Studio uninstall stops forgetting the caches.
    (
        "a Studio uninstall leaves the per-id caches serving a deleted pet",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                CompanionCatalog.Forget(typeId);   // the caches hold a pet that no longer exists (F249)\n",
        b"",
        "its uninstall forgets too",
    ),
    # F336: the Studio install stops reloading the on-screen copies.
    (
        "a Studio install leaves the on-screen copies on the old definition",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                CompanionCatalog.Forget(typeId);\n"
        b"                if (_startUp != null)\n"
        b"                {\n"
        b"                    int reloaded; string reloadError;\n"
        b"                    try { _startUp.ReloadPetType(typeId, out reloaded, out reloadError); } catch { }\n"
        b"                }\n",
        b"                CompanionCatalog.Forget(typeId);\n",
        "reloads the on-screen copies",
    ),
    # F361: the Preferences Apply discards the batch's durable result.
    (
        "the Preferences Apply discards its batch commit's result",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsShell.cs"),
        b"                    if (ok) ok &= batch.Commit();\n",
        b"                    if (ok) batch.Commit();\n",
        "commits it once after the last",
    ),

    # F318: the loader grows a base64 decode of its own again. The fragment is the clause every re-wording of
    # the label has kept: the burn/host-shell merge (6e760a0) took host-core's "sheet, icon and sound bytes"
    # wording over host-shell's "sheet and icon bytes", and the old fragment went stale (WRONG, 2026-10-01).
    (
        "the loader decodes the icon's base64 itself again",
        os.path.join(REPO, "src", "dotNet", "Xml.cs"),
        b"            stagedIcon = new MemoryStream(iconBytes ?? new byte[0], false);\n",
        b'            stagedIcon = new MemoryStream(Convert.FromBase64String(root.Header.Icon ?? ""), false);\n',
        "decodes no base64 of its own",
    ),
    # F317: the alpha flag is written before the commit block again.
    (
        "the alpha flag is assigned before DisposeAssets again",
        os.path.join(REPO, "src", "dotNet", "Xml.cs"),
        b"                DisposeAssets();\n                AnimationXML = parsed;\n",
        b"                usesAlpha = stagedUsesAlpha;\n                DisposeAssets();\n                AnimationXML = parsed;\n",
        "the alpha flag is committed with the rest",
    ),
    # F241: the chooser evaluates the chosen animation against the primary screen again.
    (
        "the chooser evaluates the chosen animation itself again",
        os.path.join(REPO, "src", "dotNet", "Animations.cs"),
        b'            TAnimation ani = SheepAnimations[id];\n            StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.info, "new animation: "',
        b'            TAnimation ani = SheepAnimations[id];\n            ani.UpdateValues();\n            StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.info, "new animation: "',
        "the chooser only announces the chosen animation",
    ),
    # F271: the fixed 12 MiB drop buffer comes back.
    (
        "the drop read allocates the 12 MiB ceiling again",
        FORMPET,
        b"            bytes = new byte[(int)BoundedReadCapacity(stream, maximumBytes)];\n",
        b"            bytes = new byte[checked(maximumBytes + 1)];\n",
        "the drop read allocates from the file",
    ),
    # F229: the bare EndsWith comes back into the resource lookup.
    (
        "the resource lookup matches a bare suffix again",
        os.path.join(REPO, "src", "DesktopAICompanion.ModuleKit", "EmbeddedResources.cs"),
        b"                if (MatchesResourceName(candidate, fileNameSuffix))\n",
        b"                if (candidate.EndsWith(fileNameSuffix, StringComparison.OrdinalIgnoreCase))\n",
        "the resource lookup matches an exact name",
    ),
    # F230: Update writes defaults over an unreadable document again.
    (
        "JsonSettingsStore.Update stops refusing an unreadable document",
        os.path.join(REPO, "src", "DesktopAICompanion.ModuleKit", "JsonSettingsStore.cs"),
        b"                        if (result == ReadResult.Unreadable) return false;\n",
        b"",
        "Update takes its lease first",
    ),
    # F207: TestModule walks the installed library by hand again.
    (
        "TestModule's preview reads %LOCALAPPDATA% by hand again",
        os.path.join(REPO, "modules", "TestModule", "TestModule.cs"),
        b"                if (pets.TryReadTypeXml(type.TypeId, out xml, out readError)) break;\n",
        b'                xml = System.IO.File.ReadAllText(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "x")); if (xml != null) break;\n',
        "the preview verb reads the installed pet",
    ),
    # F330 follow-up: the template fetches a fresh settings handle per call again.
    (
        "the module template fetches settings per call again",
        os.path.join(REPO, "templates", "desktop-ai-companion-module", "SampleModule.cs"),
        b"            if (_settings == null && _host != null) _settings = _host.GetSettings(Info.Id);\n",
        b"            _settings = _host != null ? _host.GetSettings(Info.Id) : null;\n",
        "memoises one handle instead of fetching",
    ),
    # F256: a host drop-down is Clear()ed without disposal again.
    (
        "the Add-a-companion drop-down is Clear()ed without disposal again",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"            ClearAndDispose(addPetMenuItem.DropDownItems);\n",
        b"            addPetMenuItem.DropDownItems.Clear();\n",
        "no tray drop-down is Clear()ed",
    ),
    # F255: the item is disposed before its children, which orphans their Images.
    (
        "DisposeItemTree disposes the item before its children",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"            if (item == null) return;\n            var dropDown = item as ToolStripDropDownItem;\n",
        b"            if (item == null) return;\n            try { item.Dispose(); } catch { }\n            var dropDown = item as ToolStripDropDownItem;\n",
        "DisposeItemTree disposes the children and the Image",
    ),
    # F272: the never-shown Icon is deserialised per spawn again.
    (
        "the companion form deserialises its Icon again",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.Designer.cs"),
        b"\t\t\tthis.ShowIcon = false;\n",
        b'\t\t\tthis.ShowIcon = false;\n\t\t\tthis.Icon = ((System.Drawing.Icon)(new System.ComponentModel.ComponentResourceManager(typeof(FormCompanion)).GetObject("$this.Icon")));\n',
        "the companion form loads no Icon",
    ),
    # F273: the row cap is not applied after a plain add.
    (
        "the debug window stops trimming after a plain add",
        os.path.join(REPO, "src", "dotNet", "FormDebug.cs"),
        b"\t\t\tlistView1.Items.Add(item);\n\t\t\tTrimRows();\n",
        b"\t\t\tlistView1.Items.Add(item);\n",
        "the debug window trims after every add",
    ),
    # F274: a failed handoff is swallowed again (the catch no longer starts with the log line).
    (
        "the debug window swallows a failed text handoff again",
        os.path.join(REPO, "src", "dotNet", "FormDebug.cs"),
        b"\t\t\tcatch (Exception ex)\n\t\t\t{\n\t\t\t\tStartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error,\n",
        b"\t\t\tcatch (Exception ex)\n\t\t\t{\n\t\t\t\tif (ex == null) return;\n\t\t\t\tStartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error,\n",
        "the debug window trims after every add",
    ),
    # F325: an animation name goes into the label verbatim again.
    (
        "the DOT export emits an animation name unescaped again",
        os.path.join(REPO, "src", "Tools", "XmlToDot.cs"),
        b".Append(EscapeLabel(anim.Name))",
        b".Append(anim.Name)",
        "every animation name and only-flag",
    ),
    # F260: a listing that throws is logged but no longer counted.
    (
        "a root that cannot be listed is a clean wipe again",
        os.path.join(REPO, "src", "dotNet", "FactoryReset.cs"),
        b'                failed++;\n                if (log != null) log.Add("    could not list " + what',
        b'                if (log != null) log.Add("    could not list " + what',
        "a listing that throws counts as a failure",
    ),
    # F321: the per-file layout rule is disabled while its statement stays in place.
    (
        "the classifier stops rejecting a row whose field count differs",
        os.path.join(REPO, "src", "Fortunes", "classify-corpus.py"),
        b"                elif len(parts) != layout:\n",
        b"                elif False and len(parts) != layout:\n",
        "the classifier fixes the field layout",
    ),
    # F323: the stripped count moves back before the drop test.
    (
        "the stripper counts a dropped row as stripped again",
        os.path.join(REPO, "src", "Fortunes", "strip-authors.py"),
        b"                    if len(new) < 8:\n                        dropped += 1\n                        continue\n",
        b"                    if new != text:\n                        changed += 1\n                    if len(new) < 8:\n                        dropped += 1\n                        continue\n",
        "the stripper counts a byline as stripped only",
    ),
    # N-host-04: the cloak/shell filter is gone from the enumeration, so a cloaked or shell window can decide.
    (
        "the fullscreen scan offers cloaked and shell windows to the decider",
        os.path.join(REPO, "src", "dotNet", "FullscreenScan.cs"),
        b"                    if (IsCloaked(hWnd) || IsShell(hWnd)) return true;\n",
        b"",
        "the enumeration filters hidden, iconic, cloaked",
    ),


    # ---- lane fix/settings ----


    # ---- lane fix/scripts ----

    # F002: the timestamp URL goes back between single quotes in the ZIP build's run body, the exact
    # shape release.yml shipped with. Anchored on the following step's name so the ZIP step's line, not
    # the MSI step's identically-worded one, is the one mutated.
    (
        "release.yml pastes vars.SIGN_TIMESTAMP_URL into a run body again",
        RELEASE_YML,
        b"          -SignTimestampUrl $env:SIGN_TIMESTAMP_URL\n\n      - name: Install WiX and build the MSI",
        b"          -SignTimestampUrl '${{ vars.SIGN_TIMESTAMP_URL }}'\n\n      - name: Install WiX and build the MSI",
        "no release.yml run body interpolates",
    ),
    # N-scripts-01: the debug smoke's first sweep goes back to matching every checkout's build output.
    (
        "debug-menu-smoke.ps1 sweeps every checkout's build tree again",
        DEBUG_SMOKE,
        b"    Where-Object { $_.Path -and $_.Path.StartsWith($buildRoot, [StringComparison]::OrdinalIgnoreCase) } |\n"
        b"    ForEach-Object { try { $_.Kill(); [void]$_.WaitForExit(5000) } catch { } }\n"
        b"\n"
        b"$VK_SHIFT = 0x10",
        b"    Where-Object { $_.Path -like '*\\build\\*' } |\n"
        b"    ForEach-Object { try { $_.Kill(); [void]$_.WaitForExit(5000) } catch { } }\n"
        b"\n"
        b"$VK_SHIFT = 0x10",
        "sweeps scoped to this checkout",
    ),
    # N-scripts-01, the quieter regression: the tray smoke's finally sweep loses the case-insensitive
    # comparison, so a checkout reached under different casing sweeps nothing.
    (
        "tray-menu-smoke.ps1's finally sweep compares case-sensitively",
        TRAY_SMOKE,
        b"        Where-Object { $_.Path -and $_.Path.StartsWith($buildRoot, [StringComparison]::OrdinalIgnoreCase) } |\n"
        b"        ForEach-Object { try { $_.Kill(); [void]$_.WaitForExit(5000) } catch { } }\n"
        b"    $env:DESKTOP_AI_COMPANION_DATA_ROOT = $previousRoot",
        b"        Where-Object { $_.Path -and $_.Path.StartsWith($buildRoot) } |\n"
        b"        ForEach-Object { try { $_.Kill(); [void]$_.WaitForExit(5000) } catch { } }\n"
        b"    $env:DESKTOP_AI_COMPANION_DATA_ROOT = $previousRoot",
        "sweeps scoped to this checkout",
    ),

    # ---- lane fix/followups ----


    # ---- lane burn/reminder ----
    # The lane's behavioural checks live in the module self-test and are graded by tests/mutate-selftest-guards.py;
    # this file holds its one source invariant.

    # RA-123, the Reminder site (2026-10-01): the Join link's shell-execute Process.Start loses its using and leaks
    # a handle per click again. The invariant under the lane's anchor counts the module's Start sites against the
    # wrapped ones and names the file of a bare site; the fragment stops before that name so a console wrap of the
    # thrown message cannot hide the match (the FIRED line shows the whole label).
    (
        "a Reminder Process.Start stops disposing what it returns",
        REMINDER_MODULE,
        b"                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })) { }",
        b"                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });",
        "every Process.Start in the Reminder module disposes what it returns (sites 1, disposed 0",
    ),

    # ---- lane burn/blinkingled ----
    # ---- lane burn/scripts-tests ----

    # RA-360 / R-067: the redirect scan's judgement is a function with a WITNESS per offender branch. One
    # case per branch deleted (the tree has no offender, so only the witness can notice), one for the
    # synchronous-read scan narrowed back to files that declare a redirect, and one real file: WebLinks.cs
    # gains a synchronous read while declaring no redirect of its own, which the old admission test skipped.
    # The fragments are the labels' distinctive MIDDLE, well inside the first ~90 columns: PowerShell wraps
    # the thrown message at the console width the harness inherited and the grader matched per line (until
    # unwrapped_lines, N-bd-w8-studio-1-02), so a fragment reaching past the wrap read WRONG for a case that
    # had fired (measured 2026-09-30 on the
    # synchronous-read witness, whose "... as exactly one offender" landed on the continuation line).
    (
        "the stdout-unpinned branch of the redirect judgement is deleted",
        HARDENING,
        b"        if ($redirectsOut -and ($body -notmatch 'StandardOutputEncoding\\s*=')) {\n"
        b"            $offenders += \"$Relative (site $sites): stdout redirected, encoding unpinned\"\n"
        b"        }\n",
        b"",
        "judgement reports stdout unpinned",
    ),
    (
        "the stderr-unpinned branch of the redirect judgement is deleted",
        HARDENING,
        b"        if ($redirectsErr -and ($body -notmatch 'StandardErrorEncoding\\s*=')) {\n"
        b"            $offenders += \"$Relative (site $sites): stderr redirected, encoding unpinned\"\n"
        b"        }\n",
        b"",
        "judgement reports stderr unpinned",
    ),
    (
        "the declared-versus-covered branch of the redirect judgement is deleted",
        HARDENING,
        b"    if ($declaredRedirects -gt $coveredRedirects) {\n"
        b"        $offenders += (\"$Relative`: $($declaredRedirects - $coveredRedirects) redirect \" +\n"
        b"            'assignment(s) sit outside a ProcessStartInfo initialiser, so this scan cannot judge ' +\n"
        b"            'their encoding -- move them into the initialiser, or teach this check that form')\n"
        b"    }\n",
        b"",
        "judgement reports redirect outside an initialiser",
    ),
    (
        "the synchronous-read scan runs only for files that declare a redirect again",
        HARDENING,
        b"    foreach ($syncRead in @(Get-SynchronousReadSites $Code)) {",
        b"    foreach ($syncRead in @($(if ($Code -match 'RedirectStandard(Output|Error)\\s*=\\s*true') { Get-SynchronousReadSites $Code }))) {",
        "judgement reports synchronous read in a file",
    ),
    (
        "a file that declares no redirect drains a stream synchronously",
        WEBLINKS,
        b"                using (Process process = Process.Start(new ProcessStartInfo\n"
        b"                {\n"
        b"                    FileName = normalized,\n"
        b"                    UseShellExecute = true\n"
        b"                }))\n"
        b"                {\n"
        b"                }",
        b"                using (Process process = Process.Start(new ProcessStartInfo\n"
        b"                {\n"
        b"                    FileName = normalized,\n"
        b"                    UseShellExecute = true\n"
        b"                }))\n"
        b"                {\n"
        b"                    if (process != null) process.StandardOutput.ReadToEnd();\n"
        b"                }",
        "pins its own encoding, per SITE",
    ),

    # RA-362: the three checks that read raw source or a whole-line-only stripper, each fed the comment
    # that used to satisfy it. The update check: a stamp moved AHEAD of the fetch under a comment naming
    # the fetch (raw IndexOf found the comment first and the order held).
    (
        "ORDER: a comment naming the fetch sits above a stamp moved ahead of it",
        APPUPDATE,
        b"                string latest = await RemoteCatalogClient.FetchAppVersionAsync(token).ConfigureAwait(false);",
        b"                // FetchAppVersionAsync can throw, so stamp the attempt first\n"
        b"                data.SetAppUpdateResult(DateTimeOffset.UtcNow, \"\");\n"
        b"                string latest = await RemoteCatalogClient.FetchAppVersionAsync(token).ConfigureAwait(false);",
        "FETCHES before it stamps",
    ),
    # The poke sass: the fix reverted, with the offer's name left in a TRAILING comment on the line above the
    # bare Say (the whole-line stripper kept trailing comments, so the word sat ahead of `.Say(` and the
    # order held).
    (
        "the poke sass goes straight to a bubble under a trailing comment naming the offer",
        STARTUP,
        b"                    if (Host == null || !Host.RaiseSpeechRequest(subject, s)) subject.Say(s);",
        b"                    string sass = s; // RaiseSpeechRequest is not needed here\n"
        b"                    subject.Say(sass);",
        "the poke sass is offered to the speech responders",
    ),
    # The reset method: the Configure call gone, its name left in a comment inside the method (the slice
    # was taken from the raw source, so Contains found the comment).
    (
        "the reset stops re-applying the logger under a comment naming the call",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsShell.cs"),
        b"                DesktopAICompanion.DiagnosticLog.Configure(\n"
        b"                    data.GetDiagnosticLog(),\n"
        b"                    data.GetDiagnosticLogMaxKilobytes(),\n"
        b"                    data.GetDiagnosticLogKeep(),\n"
        b"                    data.GetDiagnosticLogMutedCategories(),\n"
        b"                    data.GetDiagnosticLogMutedModules());\n",
        b"                // DiagnosticLog.Configure( is applied by the pane on its next rebuild\n",
        "re-applies the diagnostic-log settings to the RUNNING logger",
    ),

    # RA-364: the "current" read becomes an alias of what was already read, the exact F149 defect with the old
    # tokens in place. Re-pointed by lane feature/fortunes-index: CustomFolderSignatureNow answers with the
    # published snapshot's signature instead of walking the folder, which compiles and makes the skip skip a
    # real change.
    (
        "the folder's current fingerprint is the snapshot it already read",
        FORTUNE_PROVIDER,
        b"            return CustomDirSignature(directory);",
        b"            CustomSnapshot snap = _custom;\n"
        b"            return snap == null ? \"\" : snap.Signature;",
        "never the recorded one with itself",
    ),

    # RA-365: each order check's anchor is reshaped, so IndexOf answers -1 and the order used to hold vacuously.
    (
        "the chosen animation is assigned through a local, and the order anchor is gone",
        FORMPET,
        b"                CurrentAnimation = Animations.GetAnimation(id);\n",
        b"                TAnimation next = Animations.GetAnimation(id);\n"
        b"                CurrentAnimation = next;\n",
        "the chooser only announces the chosen animation",
    ),
    (
        "the debug window adds its row through a renamed local, and the order anchor is gone",
        os.path.join(REPO, "src", "dotNet", "FormDebug.cs"),
        b"\t\t\tlistView1.Items.Add(item);\n",
        b"\t\t\tListViewItem row = item;\n"
        b"\t\t\tlistView1.Items.Add(row);\n",
        "the debug window trims after every add",
    ),


    # ---- lane burn/host-shell ----

    # RA-227 (the host-side half): CompanionHost.SpeechRoutingKey's no-pet fallback reads the persisted active id
    # again, so on F305's fallback branch a key is built from the rejected pet's id, which no tray entry reads.
    (
        "CompanionHost's speech routing key falls back to the persisted active id again",
        COMPANION_HOST_CS,
        b"            try { return Program.Mainthread != null ? (Program.Mainthread.DefaultTypeId ?? \"\") : \"\"; }\n",
        b"            try { return Program.MyData != null ? (Program.MyData.GetActivePetId() ?? \"\") : \"\"; }\n",
        "no-pet fallback reads the running default type",
    ),

    # N-burn-tools-04: the convention self-test's author note sends authors to the retired flag lists again
    # (the sentence F397 retired, back on the line after the one that names Test-ModuleSelfTests.ps1).
    (
        "ModuleConventionSelfTest's author note sends authors to the retired flag lists again",
        os.path.join(REPO, "src", "dotNet", "Plugins", "ModuleConventionSelfTest.cs"),
        b"    /// list is the one place to add it: the gate deliberately fails on a covered self-test that did not\n",
        b"    /// list is the one place to add it. Still add the flag to tests\\run-gate.ps1 and .github\\workflows\\build.yml:\n",
        "no longer sends authors to the retired run-gate.ps1",
    ),

    # RA-212: Update takes the cross-session lease directly again, bypassing TryLease's owner re-entry, so a
    # Save from inside its mutate waits the full 3 s on the file half and fails; the F231 invariant now pins
    # TryLease() in Update and no direct acquisition there.
    (
        "Update takes the cross-session lease directly again, bypassing the owner re-entry",
        os.path.join(REPO, "src", "DesktopAICompanion.ModuleKit", "JsonSettingsStore.cs"),
        b"                    using (IDisposable lease = TryLease())\n"
        b"                    {\n"
        b"                        if (lease == null) return false;\n"
        b"                        T current;\n",
        b"                    using (IDisposable lease = CrossSessionLock.TryAcquire(MutexName(), _path, LockTimeoutMilliseconds))\n"
        b"                    {\n"
        b"                        if (lease == null) return false;\n"
        b"                        T current;\n",
        "Update takes its lease first",
    ),

    # RA-248 / RA-249: the uninstall site bypasses the save-then-restart gate again (a bare marker write and a
    # bare restart), so the helper-call and restart-site counts come apart.
    # Re-pointed 2026-11-29 by lane 1129-tools (N-guards-hardening-check-patterns-01, found by --check-patterns): the
    # uninstall delegate became a block that writes the admitted id with MarkForRemovalWithIdentity (N-audit-1106-241),
    # so the old one-line delegate matched nothing and the case had been a NO-OP since. Same intent, new bytes: the marker
    # write and the restart come out of the helper call.
    (
        "the Modules pane's uninstall site bypasses the save-then-restart gate again",
        PETSPANE_MODULES,
        b"                Program.TryRequestRestartAfterSave(\n"
        b"                    delegate\n"
        b"                    {\n"
        b"                        // The folder AND the id the loader ADMITTED its module under, in one write (N-audit-1106-241; Codex\n"
        b"                        // ff5c1ae9, point 3b: never a fresh read of Info, which a module can change): data and the sign-in\n"
        b"                        // grant go only under that id; a module that was not loaded proves none, and keeps both.\n"
        # Re-pointed by marathon-1201 lane w2-hostmods (N-audit-1201-F-C04): the write goes through the MarkForRemoval seam.
        # Re-pointed again by round 2 (F-C04): the confirmed choice is versioned once it is marked. And by round 3: the
        # version is the marker line's own operation, so the pane keeps no count of its own.
        b"                        string admitted = _seams.AdmittedIdOf != null ? _seams.AdmittedIdOf(id) : null;\n"
        b"                        // A line with an operation of its own (round 3): the confirmation's durable revision, which an update or\n"
        b"                        // reinstall of this folder in flight compares with the one it reviewed, so this later choice wins over it.\n"
        b"                        _seams.MarkForRemoval(id, admitted ?? \"\");\n"
        b"                        return true;\n"
        b"                    },\n"
        b"                    RestartToApply);\n",
        b"                string admitted = _seams.AdmittedIdOf != null ? _seams.AdmittedIdOf(id) : null;\n"
        b"                _seams.MarkForRemoval(id, admitted ?? \"\");\n"
        b"                RestartToApply();\n",
        # Re-pointed 2026-10-02 by lane feature/modules-update-all: Update all added the fifth restart site, and
        # the fragment is the label's opening words, ahead of where powershell.exe wraps a thrown message.
        "the Modules pane's five restart sites all go through",
    ),

    # RA-320 / RA-321: the Preferences Save stops reading the Run key back, so a refused write is success again;
    # and the reset path likewise. Re-anchored by setstart-1208 A12: the Save reads back with TryReadEnabled, and one
    # confirmed result decides both the refusal and the baseline.
    (
        "the Preferences Save stops reading the Run key back",
        OPTIONS_SHELL,
        b"                        startupOk = startupWritten && StartupRegistration.TryReadEnabled() == b;\n",
        b"                        startupOk = true;\n",
        "reads the Run-key registration back after writing it",
    ),
    (
        "reset to defaults stops reading the Run key back",
        OPTIONS_SHELL,
        b"                try { StartupRegistration.Set(false); startupCleared = !StartupRegistration.IsEnabled(); } catch { }\n",
        b"                try { StartupRegistration.Set(false); } catch { }\n",
        "reads the Run-key registration back after clearing it",
    ),
    # RA-322: the output device is applied inside the batch with the requested value again (the F361-era
    # shape), and the post-commit apply is skipped.
    (
        "the output device is applied inside the batch from the requested value again",
        OPTIONS_SHELL,
        b"                        ok &= data.SetAudioDeviceId(toStore);\n"
        b"                        audioDeviceChosen = true;\n",
        b"                        ok &= data.SetAudioDeviceId(toStore);\n"
        b"                        try { if (Program.Mainthread != null) Program.Mainthread.ApplyAudioDevice(toStore); } catch { }\n"
        b"                        audioDeviceChosen = false;\n",
        "applied after the commit, from what the store holds",
    ),
    # RA-325: the reset writes the global size fallback again.
    (
        "reset to defaults writes the global size fallback again",
        OPTIONS_SHELL,
        b"                    ready &= data.SetAudioDeviceId(def.AudioDeviceId);\n",
        b"                    ready &= data.SetAudioDeviceId(def.AudioDeviceId);\n"
        b"                    ready &= data.SetScale(def.ScaleLevel);\n",
        "does not write the global size fallback",
    ),
    # RA-311: AddPet dereferences a null runtime again.
    (
        "AddPet dereferences a null runtime again",
        OPTIONS_CONTROLLER,
        b"            if (_runtime == null) return OpResult.Fail(\"No running companion host to add it to.\");\n",
        b"",
        "refuse a null runtime before they dereference it",
    ),
    # RA-313: the Remove button reports a removal whatever RemoveOnePet answered.
    (
        "the Remove button reports a removal it did not make again",
        PETSPANE,
        b"                    _status.Text = removed ? (\"Removed one \" + row.DisplayName + \".\") : (\"No \" + row.DisplayName + \" was on screen to remove.\");\n",
        b"                    _status.Text = \"Removed one \" + row.DisplayName + \".\";\n",
        "reports a removal only when RemoveOnePet says one happened",
    ),
    # RA-310: the Add button guesses at the cap again instead of showing the controller's reason.
    (
        "the Add button guesses at the cap again",
        PETSPANE,
        b"                _status.Text = r.Ok ? (\"Added \" + row.DisplayName + \".\") : (\"Couldn't add \" + row.DisplayName + \": \" + PaneText.Short(r.Message));\n",
        b"                _status.Text = r.Ok ? (\"Added \" + row.DisplayName + \".\") : \"Couldn't add (max companions reached?).\";\n",
        "show the controller's reason on failure",
    ),
    # RA-314: the download calls ForgetStats directly again beside the Forget that already reaches it.
    (
        "the download forgets the stats cache twice again",
        PETSPANE,
        # Re-pointed by lane bl/c: the one Forget is now the loop over every id the download wrote; same intent.
        b"                foreach (string id in installed.Written) CompanionCatalog.Forget(id);\n",
        b"                foreach (string id in installed.Written) CompanionCatalog.Forget(id);\n"
        b"                foreach (string id in installed.Written) ForgetStats(id);\n",
        "through the one Forget call",
    ),
    # RA-315: UninstallPet grows its inline containment copy back.
    (
        "UninstallPet contains the delete with an inline copy of the library rule again",
        PETSPANE,
        b"                try { CompanionProvenance.SafeLibraryDirectory(id, library); }\n",
        b"                try { string root = Path.GetFullPath(library); string dir = Path.GetFullPath(Path.Combine(root, id ?? \"\")); if (!dir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(\"outside\"); }\n",
        "through CompanionProvenance.SafeLibraryDirectory",
    ),
    # RA-276: Modules projects the live list again.
    (
        "ModuleHost.Modules projects the live list again",
        MODULE_HOST_CS,
        b"        public IReadOnlyList<IModule> Modules { get { return _snapshot; } }\n",
        b"        public IReadOnlyList<IModule> Modules { get { return _loaded.Select(l => l.Module).ToList(); } }\n",
        "answers from a snapshot republished",
    ),
    # RA-275: the styled Say offers the line without its style again, so a claimed line re-shown through
    # ShowBubble comes back plain.
    (
        "the styled Say drops the style from the speech offer again",
        COMPANION_HOST_CS,
        b"            if (RaiseSpeechRequest(p.Pet, text, style)) return;\n            Safe(() => p.Pet.SayWithDwell(text, 0, style));",
        b"            if (RaiseSpeechRequest(p.Pet, text)) return;\n            Safe(() => p.Pet.SayWithDwell(text, 0, style));",
        "keeps its style through the host-supplied ShowBubble",
    ),
    # N-host-shell-01: the styled broadcast offers the plain pair again.
    (
        "the styled SayAll drops the style from the speech offer again",
        STARTUP,
        b"            if (Host != null && Host.RaiseSpeechRequest(null, text, style)) return;\n",
        b"            if (Host != null && Host.RaiseSpeechRequest(null, text)) return;\n",
        "a styled broadcast offered to the speech chain carries its style",
    ),
    # N-deadcode-06 / RA-309: the OpenExeConfiguration candidate grows back.
    (
        "LocalData builds the OpenExeConfiguration candidate again",
        LOCALDATA_CS,
        b"            return new List<string>(AppPaths.LegacySettingsFiles);\n",
        b"            var candidates = new List<string>(AppPaths.LegacySettingsFiles);\n"
        b"            candidates.Add(System.Configuration.ConfigurationManager.OpenExeConfiguration(System.Configuration.ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath);\n"
        b"            return candidates;\n",
        "from AppPaths.LegacySettingsFiles alone",
    ),

    # ---- lane burn/petstudio ----

    # RA-145: the WIRING of the rejected-re-parse guard, both halves. The rule itself (drop nothing without a
    # graph) is pinned in --module-selftest=petstudio. Each half alone saves the author's chain, which is why the
    # invariant asserts both: one rotting unseen would leave the other as the only guard.
    (
        "RenderMap resyncs the timeline against a rejected report again",
        PETSTUDIO_WINDOW,
        b"            return _timeline != null ? _timeline.Resync(report.IsValid) : 0;",
        b"            return _timeline != null ? _timeline.Resync(true) : 0;",
        "a rejected re-parse does not resync the timeline",
    ),
    # Re-pointed 2026-11-05 by lane feature/studio-packs: Studio 1.2.0 put `_tickClock = report.IsTickClock;` first in
    # the valid branch, so the old bytes matched nothing and the case was a NO-OP. Same intent, current bytes.
    (
        "RenderMap clears the last accepted graph for a rejected report again",
        PETSTUDIO_WINDOW,
        b"            if (report.IsValid)\n"
        b"            {\n"
        b"                _tickClock = report.IsTickClock;\n"
        b"                _nodesById.Clear();\n",
        b"            _nodesById.Clear();\n"
        b"            if (report.IsValid)\n"
        b"            {\n"
        b"                _tickClock = report.IsTickClock;\n",
        "a rejected re-parse does not resync the timeline",
    ),
    # RA-140: a close overtakes the analysis in flight and refuses what lands afterwards. One mutant drops the
    # generation bump from the Closed handler; the other lets a conversion land in the closed editor.
    (
        "Closed no longer overtakes the analysis in flight",
        PETSTUDIO_WINDOW,
        b"                _closed = true;\n"
        b"                Interlocked.Increment(ref _analyzeGeneration);\n",
        b"                _closed = true;\n",
        "closing the studio overtakes the analysis in flight",
    ),
    (
        "a conversion lands in the closed editor again",
        PETSTUDIO_WINDOW,
        b"            if (_closed) return;\n"
        b"            _openedPath = null;",
        b"            _openedPath = null;",
        "closing the studio overtakes the analysis in flight",
    ),
    # RA-133: the chain build comes back onto the UI thread (the 1.1.17 shape, with an await kept so the method
    # still compiles as async).
    (
        "Run chain compiles the debug pet on the UI thread again",
        TIMELINE_PANE,
        b"                built = await Task.Run(delegate\n"
        b"                {\n"
        b"                    string e;\n"
        b"                    string x = BehaviourChain.BuildDebugXml(xml, steps, loop, faceRight, out e);\n"
        b"                    error = e;\n"
        b"                    return x;\n"
        b"                });",
        b"                { string e; built = BehaviourChain.BuildDebugXml(xml, steps, loop, faceRight, out e); error = e; }\n"
        b"                await Task.Yield();",
        "Run chain compiles the debug pet on a pool thread",
    ),
    # RA-142: the zip import's refusal moves back to after its picker alone.
    (
        "the zip import refuses a second import only after its picker again",
        PETSTUDIO_WINDOW,
        b"            if (_importing) { SetStatus(StillConverting); return; }\n"
        b"            var dlg = new Microsoft.Win32.OpenFileDialog",
        b"            var dlg = new Microsoft.Win32.OpenFileDialog",
        "the zip import refuses a second import before its picker",
    ),
    # RA-138: the pane status wiring. OpenStatus is pinned as a pure function in --module-selftest=petstudio;
    # the mutant bypasses it with the shipped constant.
    (
        "OpenAsync answers the constant success text again",
        PETSTUDIO_MODULE_CS,
        b"            return System.Threading.Tasks.Task.FromResult(OpenStatus(TryOpen(out failureCategory), failureCategory));",
        b"            TryOpen(out failureCategory);\n"
        b"            return System.Threading.Tasks.Task.FromResult(\"Companion Studio is open.\");",
        "reports a failed open on the pane",
    ),
    # F161 / RA-147: a second <summary> stacked on a member, the shape that displaced three members.
    (
        "a second <summary> is stacked on CanPlayOnPreview",
        PETSTUDIO_WINDOW,
        b"        internal static bool CanPlayOnPreview(bool hostPresent, bool previewAlive, string selectedName)",
        b"        /// <summary>A second summary, stacked on the first.</summary>\n"
        b"        internal static bool CanPlayOnPreview(bool hostPresent, bool previewAlive, string selectedName)",
        "no PetStudio member carries two <summary> blocks",
    ),
    # ---- lane burn/tools ----
    # The converter CLI (tools\ShimejiConvert\Program.cs) has no self-test of its own, so its shapes are pinned
    # as source invariants; each case here restores the shape an item removed. The harness builds nothing, so a
    # mutation need not compile, but every one below does.

    # RA-368: reloop's version skip is routed through SkipOrStranded like every other version-gated verb.
    (
        "burn-tools: reloop's version skip bypasses SkipOrStranded again",
        PROGRAM_CS,
        b"                    !string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersion, StringComparison.Ordinal))\n"
        b"                { Console.WriteLine(name.PadRight(36) + SkipOrStranded(root.Header.Version)); skipped++; continue; }",
        b"                    !string.Equals(root.Header.Version, PetEmitter.ConvertedFormatVersion, StringComparison.Ordinal))\n"
        b"                { Console.WriteLine(name.PadRight(36) + \" skip (format \" + (root.Header.Version ?? \"?\") + \", not one this migration understands)\"); skipped++; continue; }",
        "reloop's version skip goes through SkipOrStranded",
    ),
    # RA-369: reground adds the three situations unconditionally; the unreachable already-present guard is gone.
    (
        "burn-tools: reground grows its unreachable already-present guard back",
        PROGRAM_CS,
        b"                    foreach (string situation in situations)\n"
        b"                        edges.Add(new XmlData.NextNode { Value = fall.Id, Probability = 100, OnlyFlag = situation });",
        b"                    foreach (string situation in situations)\n"
        b"                    {\n"
        b"                        bool already = false;\n"
        b"                        if (already) continue;\n"
        b"                        edges.Add(new XmlData.NextNode { Value = fall.Id, Probability = 100, OnlyFlag = situation });\n"
        b"                    }",
        "reground adds the three situations unconditionally",
    ),
    # RA-370: the CLI reads the one reserved-name array through the engine's facade; no literal copy.
    (
        "burn-tools: a fourth copy of the reserved names grows back in the CLI",
        PROGRAM_CS,
        b"            foreach (string magic in ShimejiEngine.ReservedEntryPointNames)",
        b'            foreach (string magic in new[] { "fall", "drag", "kill", "sync" })',
        "no literal copy of the reserved animation names outside PetGraph",
    ),
    # RA-372: both convert verbs print the engine's reason whenever it has one.
    (
        "burn-tools: the convert verb gates the engine's reason on !Valid again",
        PROGRAM_CS,
        b"            Console.WriteLine(\"wrote \" + residuePath);\n"
        b"            PrintConversionError(r);\n"
        b"            return r.Accepted ? 0 : 1;\n"
        b"        }\n"
        b"\n"
        b"        /// <summary>\n"
        b"        /// F-A22 (phase F audit, 2026-12-01): a conversion's XML",
        b"            Console.WriteLine(\"wrote \" + residuePath);\n"
        b"            if (!r.Valid) Console.Error.WriteLine(\"validator: \" + r.Error);\n"
        b"            return r.Accepted ? 0 : 1;\n"
        b"        }\n"
        b"\n"
        b"        /// <summary>\n"
        b"        /// F-A22 (phase F audit, 2026-12-01): a conversion's XML",
        "both convert verbs print the engine's reason whenever it has one",
    ),
    # N-deadcode-03: every migration verb commits through CommitMigratedPet; none writes the file itself.
    (
        "burn-tools: a migration verb inlines the write tail again",
        PROGRAM_CS,
        b"                string commitFailure;\n"
        b"                if (!CommitMigratedPet(path, root, out commitFailure))\n"
        b"                { Console.Error.WriteLine(name.PadRight(36) + \" \" + commitFailure); failures++; continue; }\n"
        b"                petsChanged++; renamed += map.Count;",
        b"                WritePetXmlPreservingEncoding(path, ShimejiEngine.Serialize(root));\n"
        b"                petsChanged++; renamed += map.Count;",
        "every migration verb commits through CommitMigratedPet",
    ),
    # The heading item's reclimb half: the migration keeps the repeatfrom a sequence carries.
    (
        "burn-tools: reclimb flattens repeatfrom again",
        PROGRAM_CS,
        b"                    int repeatFrom = Math.Max(0, Math.Min(frames - 1, a.Sequence.RepeatFromFrame));\n"
        b"                    a.Sequence.RepeatFromFrame = repeatFrom;",
        b"                    int repeatFrom = 0;\n"
        b"                    a.Sequence.RepeatFromFrame = 0;",
        "reclimb keeps the repeatfrom a sequence carries",
    ),
    # RA-333: the template's self-test doc block sends an in-tree author to Test-ModuleSelfTests.ps1.
    (
        "burn-tools: the template tells authors to wire the flag into run-gate.ps1 again",
        TEMPLATE_MODULE_CS,
        b"        /// For an IN-TREE module, then add the id to $Covered in tests\\Test-ModuleSelfTests.ps1 (the one\n",
        b"        /// then add that flag to tests\\run-gate.ps1 and .github\\workflows\\build.yml so CI runs it too.\n",
        "the template's self-test doc block sends an in-tree author to Test-ModuleSelfTests.ps1",
    ),


    # ---- lane burn/remembrance ----

    # RA-157: a Remembrance pane action discards a Save() result again -- the shape that answered "✓ storage"
    # over a settings file that could not be written. The module self-test drives the adopt path
    # (AdoptWhisperPaths, behind "Set up Whisper for me…" and the Whisper card's "Refresh local models"). The
    # invariant is file-wide, so it also covers the callers the self-test cannot reach without the machine's own
    # install or a server: the pane's first-open Whisper detection and model discovery, the Ollama card's
    # "Refresh local models" and "Download that model", the cloud card's "Refresh cloud models", and the pane's
    # own Save, which keeps its bool. A bare `_settings.Save();` anywhere in the module has to fail it.
    # Re-pointed by lane feature/layout-remembrance: the site it mutated,
    # "Browse for a storage folder…", went with the module's own Browse buttons (the host's path fields do that
    # job), so the mutant is now the Ollama "Refresh local models", a pane action that reaches the network and
    # saves what it found.
    (
        "a Remembrance pane action discards its Save() result again",
        REMEMBRANCE_MODULE,
        b"                string notPersisted;\n"
        b"                if (!TrySaveSettings(\"the discovered model list\", out notPersisted)) return notPersisted;\n",
        b"                _settings.Save();\n",
        "no Remembrance pane action discards a Save() result",
    ),

    # ---- lane feature/remembrance-2 ----

    # The Transcription Validate's clip: TryVerify goes back to its fixed second of silence while the answer says two,
    # which the module self-test cannot see because it stands the run in for.
    (
        "feature/remembrance-2: TryVerify builds a fixed second of silence again",
        os.path.join(REPO, "modules", "Remembrance", "WhisperInstaller.cs"),
        b"                byte[] silence = ModuleKit.WavAudio.FromPcm(new short[clipSamples], 16000, 1);\n",
        b"                byte[] silence = ModuleKit.WavAudio.FromPcm(new short[16000], 16000, 1);\n",
        "clip length honoured",
    ),
    (
        "feature/remembrance-2: TryVerify loses its clip-length parameter",
        os.path.join(REPO, "modules", "Remembrance", "WhisperInstaller.cs"),
        b"        public static bool TryVerify(string exePath, string modelPath, out string detail, int clipSamples = 16000)\n",
        b"        public static bool TryVerify(string exePath, string modelPath, out string detail, int clipSamples)\n",
        "WITNESS TryVerify takes a clip length",
    ),
    # remembrance.busy for "Transcribe a WAV file...", the one span behind a dialog no self-test passes: the clear
    # leaves the run's finally, and the run stops going through the seam.
    (
        "feature/remembrance-2: Transcribe a WAV file stops clearing remembrance.busy in a finally",
        REMEMBRANCE_MODULE,
        b"                        finally { busy.Dispose(); }\n",
        b"",
        "manual transcription busy",
    ),
    (
        "feature/remembrance-2: Transcribe a WAV file bypasses the TranscribeWav seam",
        REMEMBRANCE_MODULE,
        # Re-pointed by burndown/remembrance-1 (N-audit-1106-040): the call now keeps the text it returns, for the reason.
        b"?? TranscribeWav(wav, transcript, whisperExe, model, name, null, null, out did);",
        b"?? Transcriber.Transcribe(wav, transcript, whisperExe, model, name, null, null, out did);",
        "WITNESS Transcribe a WAV file runs whisper-cli through the TranscribeWav seam",
    ),

    # ---- lane burn/scripts-pack ----

    # RA-001: the module self-test step loses its `if:` on the build step's outcome and is back under
    # GitHub's default success(), so one red host self-test skips all seven module suites again.
    (
        # Re-pointed by lane bl/e: the step now carries id: module_selftests and an env: block (the marker upload of
        # N-remembrance-pull-shutdown-flake-01). Same intent: the if: on the build outcome goes.
        "build.yml: the module self-test step loses its if: on the build outcome",
        BUILD_YML,
        b"        id: module_selftests\n        if: ${{ !cancelled() && steps.build.outcome == 'success' }}\n        shell: pwsh\n",
        b"        id: module_selftests\n        shell: pwsh\n",
        "runs whenever the build step succeeded",
    ),
    # F-A50: drop one condition at a time. The Actions runner would apply the default success()
    # and skip that step after a stale module, hiding its own outcome.
    *((f"F-A50: freshness hides {name}", BUILD_YML,
       re.compile(rb"(?ms)(^      - name: " + re.escape(name.encode()) + rb"\n(?:(?!^      - ).)*?)"
                  rb"^        if: \$\{\{ !cancelled\(\) && steps\.build\.outcome == 'success' \}\}\n"),
       rb"\1", f"runs '{name}' after a published-module freshness failure")
      for name in ("Check catalog.json still describes the committed content",
                   "Check the module template still scaffolds a module that builds",
                   "Install WiX and build the MSI", "Pack the module-author NuGet packages",
                   "Upload the ZIP, MSI and author packages")),
    (
        "F-A50: a published-module freshness failure is ignored", BUILD_YML,
        b"      - name: Check published module payloads are current\n",
        b"      - name: Check published module payloads are current\n        continue-on-error: true\n",
        "keeps a published-module freshness failure as a job failure",
    ),
    *((f"F-A55: {name} ignores its own failure", BUILD_YML,
       f"      - name: {name}\n".encode(),
       f"      - name: {name}\n        continue-on-error: true\n".encode(),
       f"keeps a failure of '{name}' as a job failure")
      for name in ("Check catalog.json still describes the committed content",
                   "Check the module template still scaffolds a module that builds",
                   "Install WiX and build the MSI")),
    # RA-190: target the pack command INSIDE the two-command run block, not its old inline form.
    (
        "build.yml: the NuGet pack step no longer packs",
        BUILD_YML,
        b"          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n",
        b"          Write-Host 'pack skipped'\n",
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet privacy check runs after packing",
        BUILD_YML,
        b"          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n"
        b"          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n",
        b"          .\\packaging\\New-NuGetPackages.ps1 -OutputDirectory dist\\nuget\n"
        b"          .\\tests\\Test-NuGetPackagePrivacyRules.ps1\n",
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet pack step suppresses its failure",
        BUILD_YML,
        b"      - name: Pack the module-author NuGet packages\n",
        b"      - name: Pack the module-author NuGet packages\n        continue-on-error: true\n",
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet upload step suppresses its failure",
        BUILD_YML,
        b"      - name: Upload the ZIP, MSI and author packages\n",
        b"      - name: Upload the ZIP, MSI and author packages\n        continue-on-error: true\n",
        "packs the module-author NuGet packages",
    ),
    (
        "release.yml: the NuGet pack step suppresses its failure",
        RELEASE_YML,
        b"      - name: Pack the module-author NuGet packages\n",
        b"      - name: Pack the module-author NuGet packages\n        continue-on-error: true\n",
        "propagates the module-author NuGet pack failure",
    ),
    # The source gate accepts a finite canonical header layout, not general YAML syntax. These spellings
    # either express the same forbidden key or introduce an unsupported merge header and must fail closed.
    (
        "build.yml: the NuGet pack step quotes its failure-suppression key",
        BUILD_YML,
        b"      - name: Pack the module-author NuGet packages\n",
        b'      - name: Pack the module-author NuGet packages\n        "continue-on-error": true\n',
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet upload step single-quotes its failure-suppression key",
        BUILD_YML,
        b"      - name: Upload the ZIP, MSI and author packages\n",
        b"      - name: Upload the ZIP, MSI and author packages\n        'continue-on-error': true\n",
        "packs the module-author NuGet packages",
    ),
    (
        "release.yml: the NuGet pack step spaces its failure-suppression colon",
        RELEASE_YML,
        b"      - name: Pack the module-author NuGet packages\n",
        b"      - name: Pack the module-author NuGet packages\n        continue-on-error : true\n",
        "propagates the module-author NuGet pack failure",
    ),
    (
        "build.yml: the NuGet pack step escapes its failure-suppression key",
        BUILD_YML,
        b"      - name: Pack the module-author NuGet packages\n",
        b'      - name: Pack the module-author NuGet packages\n        "continue\\u002don\\u002derror": true\n',
        "packs the module-author NuGet packages",
    ),
    (
        "release.yml: the NuGet pack step introduces an unsupported merge header",
        RELEASE_YML,
        b"      - name: Pack the module-author NuGet packages\n",
        b"      - name: Pack the module-author NuGet packages\n        <<: {continue-on-error: true}\n",
        "propagates the module-author NuGet pack failure",
    ),
    (
        "build.yml: the NuGet build job quotes its conditional key",
        BUILD_YML,
        b"  build:\n",
        b"  build:\n    'if': false\n",
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet pack step suppresses failure through an expression",
        BUILD_YML,
        b"      - name: Pack the module-author NuGet packages\n",
        b"      - name: Pack the module-author NuGet packages\n        continue-on-error: ${{ true }}\n",
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet pack step uses an unsupported flow mapping",
        BUILD_YML,
        re.compile(rb"(?ms)^      - name: Pack the module-author NuGet packages\r?\n.*?(?=^      - name: Upload the ZIP, MSI and author packages\r?$)"),
        b"      - {name: Pack the module-author NuGet packages, shell: pwsh, run: '.\\\\packaging\\\\New-NuGetPackages.ps1 -OutputDirectory dist\\\\nuget', continue-on-error: true}\n\n",
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet upload step uses an unknown case key",
        BUILD_YML,
        b"      - name: Upload the ZIP, MSI and author packages\n",
        b"      - name: Upload the ZIP, MSI and author packages\n        Continue-On-Error: true\n",
        "packs the module-author NuGet packages",
    ),
    (
        "release.yml: the NuGet workflow introduces an unsupported document marker",
        RELEASE_YML,
        b"jobs:\n",
        b"---\njobs:\n",
        "propagates the module-author NuGet pack failure",
    ),
    (
        "build.yml: the NuGet steps exist only in a display-name scalar",
        BUILD_YML,
        re.compile(rb"(?ms)^  build:\r?\n.*?(?=^  [A-Za-z_][A-Za-z0-9_-]*:|\Z)"),
        nuget_fake_steps_in_job_name,
        "packs the module-author NuGet packages",
    ),
    (
        "build.yml: the NuGet build job exists only in a root display-name scalar",
        BUILD_YML,
        re.compile(rb"(?s)\A.*\Z"),
        nuget_fake_job_in_root_name,
        "packs the module-author NuGet packages",
    ),
    # RA-190 v5: narrow source-layout boundaries, scalar values and the actual downstream failure chain.
    ("build.yml: the NuGet real jobs hide behind an under-indented quoted root name",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "quoted-root"), "packs the module-author NuGet packages"),
    ("release.yml: the NuGet root introduces a duplicate quoted jobs key",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "quoted-jobs"), "propagates the module-author NuGet pack failure"),
    ("build.yml: the NuGet comment hides a key after a lone carriage return",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "lone-cr"), "packs the module-author NuGet packages"),
    ("release.yml: the NuGet comment hides a key after a UTF-8 NEL",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "nel"), "propagates the module-author NuGet pack failure"),
    ("build.yml: the NuGet inline pack folds an extra command",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "folded-run"), "packs the module-author NuGet packages"),
    ("build.yml: the NuGet shell folds a suppressing command template",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "folded-shell"), "packs the module-author NuGet packages"),
    ("build.yml: the NuGet pack exists inside a multiline quoted env value",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "quoted-step"), "packs the module-author NuGet packages"),
    ("release.yml: the NuGet release job has a condition",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "release-job-if"), "propagates the module-author NuGet pack failure"),
    ("release.yml: the NuGet pack substitutes a custom shell",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "release-shell"), "propagates the module-author NuGet pack failure"),
    ("release.yml: the NuGet pack catches the privacy refusal",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "release-catch"), "propagates the module-author NuGet pack failure"),
    ("build.yml: the NuGet upload excludes the author packages",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "exclude"), "packs the module-author NuGet packages"),
    ("build.yml: the NuGet upload duplicates its missing-file policy",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "duplicate-policy"), "packs the module-author NuGet packages"),
    ("release.yml: the NuGet Assemble step overrides success gating",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "assemble-always"), "propagates the module-author NuGet pack failure"),
    ("release.yml: the NuGet Publish step overrides success gating",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "publish-always"), "propagates the module-author NuGet pack failure"),
    ("release.yml: the NuGet Publish step moves before packing",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "publish-before-pack"), "propagates the module-author NuGet pack failure"),
    ("build.yml: the NuGet workflow introduces an unsupported document marker",
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "document"), "packs the module-author NuGet packages"),
    ("release.yml: the NuGet steps exist only in a display-name scalar",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "release-fake-name"), "propagates the module-author NuGet pack failure"),
    ("release.yml: the NuGet release job exists only in a root display-name scalar",
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v5_variant(match, "release-fake-root"), "propagates the module-author NuGet pack failure"),
    # RA-190 v6: exact parent-observed multiline scalar boundaries.
    ('build.yml: the NuGet pack exists inside a bare quoted continuation',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'build-bare'), 'packs the module-author NuGet packages'),
    ('release.yml: the NuGet pack exists inside a bare quoted continuation',
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'release-bare'), 'propagates the module-author NuGet pack failure'),
    ('build.yml: the NuGet job exists inside a quoted sequence item',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'build-sequence'), 'packs the module-author NuGet packages'),
    ('build.yml: the NuGet job exists inside a quoted colon continuation',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'build-colon'), 'packs the module-author NuGet packages'),
    ('release.yml: the NuGet job exists inside a quoted sequence item',
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'release-sequence'), 'propagates the module-author NuGet pack failure'),
    ('build.yml: the NuGet job exists inside an explicit quoted mapping key',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'build-explicit-key'), 'packs the module-author NuGet packages'),
    ('build.yml: the NuGet pack hides in a quoted sibling of a dash-first literal block',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'build-dash-literal'), 'packs the module-author NuGet packages'),
    ('release.yml: the NuGet pack hides in a quoted sibling of a dash-first literal block',
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'release-dash-literal'), 'propagates the module-author NuGet pack failure'),
    ('build.yml: the NuGet pack hides after a quoted key containing a colon',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v6_variant(match, 'build-quoted-key'), 'packs the module-author NuGet packages'),
    ("the NuGet physical-line scanner stops preserving folded scalar data",
     HARDENING, b"        if ($value.Substring(0, $end).Trim() -cmatch '^[|>][+-]?$') {", b"        if ($value.Substring(0, $end).Trim() -cmatch '^[|][+-]?$') {",
     "preserves opaque scalar blocks and refuses multiline quoted headers"),
    # RA-002: the release notes hardcode Unsigned again while the signing scaffolding promises no edit.
    (
        "release.yml: the release notes hardcode Unsigned again",
        RELEASE_YML,
        b'$notesLine = "$signedWord x64 host binaries and MSI for $tag.',
        b'$notesLine = "Unsigned x64 host binaries and MSI for $tag.',
        "words the notes from it",
    ),
    # RA-203: a restore slipped back ahead of the module-list assertions, the pre-fix order.
    (
        "build.ps1: the restore runs before the module-list assertions again",
        BUILDPS1,
        b"$moduleProjects = @(\n",
        b"Write-Host 'Restoring NuGet packages...' -ForegroundColor Cyan\n& $dotnet restore $projectPath '-p:Platform=x64' '--nologo' '-v:minimal'\n$moduleProjects = @(\n",
        "BEFORE it restores NuGet packages",
    ),
    # ---- lane burn/aibrain ----

    # RA-069, RA-070, R-017: the aibrain probe writes no SKIP: line. A SKIP put back beside the recognizer check
    # (ADDED, not substituted, so the positive control that the FAIL-naming check exists still passes and the
    # negative is what fires) is the shape both runners grade as a failure of the whole run.
    (
        "the aibrain probe skip-passes an absent OCR recognizer again",
        AIBRAIN_PROBE,
        b'                    ok &= Check(sb, "Windows OCR recognizer available for this machine\'s languages, so the in-context read can be asserted", false);\n',
        b'                    ok &= Check(sb, "Windows OCR recognizer available for this machine\'s languages, so the in-context read can be asserted", false);\n'
        b'                    sb.AppendLine("SKIP: no Windows OCR recognizer for this machine\'s languages");\n',
        "writes no SKIP: line",
    ),

    # RA-086: a private observe-fault continuation grows back beside AiEndpointPolicy.ObserveTaskFailure.
    (
        "a second observe-fault continuation grows back in the AiBrain engine",
        AIBRAIN_FALLBACK,
        b"        private static bool HasImage(IList<ChatMessage> messages)\n",
        b"        private static void ObserveOutcome(Task task)\n"
        b"        {\n"
        b"            task.ContinueWith(delegate(Task finished) { var ignored = finished.Exception; }, CancellationToken.None,\n"
        b"                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);\n"
        b"        }\n\n"
        b"        private static bool HasImage(IList<ChatMessage> messages)\n",
        "one observe-fault continuation",
    ),
    # ---- lane burn/fortunes ----

    # R-029: an invisible U+FEFF literal grows back inside the engine's source, the shape LooksTagged carried
    # (a per-line BOM strip spelled as a raw character between quotes). The scan skips the file's own BOM at
    # byte 0, so this lands one in a comment mid-file.
    (
        "a raw U+FEFF literal grows back inside the Fortunes engine",
        FORTUNE_PROVIDER,
        b"        internal static string DecodeScrapedText(string text)\n",
        b"        internal static string DecodeScrapedText(string text)   // \xef\xbb\xbf\n",
        "no U+FEFF literal",
    ),

    # RA-118 / RA-119: the two supersession checks a smart build makes on its way to a warm, one case each.
    # (a) the check after the dispose it waited on goes: a rebuild scheduled during that wait constructs a
    # picker (a cache.bin parse) it can only drop.
    (
        "a smart build no longer re-checks its generation after the dispose it waited on",
        FORTUNES_MODULE,
        b"            if (SmartBuildSuperseded(generation)) return;\n"
        b"            SmartFortunes built = null;",
        b"            SmartFortunes built = null;",
        "re-checks its generation after the dispose",
    ),
    # (b) the check before the warm goes: a build superseded while constructing warms (a session load and
    # an embed) what its successor's dispose then cancels three seconds later.
    (
        "a superseded smart build goes straight from construction to warm again",
        FORTUNES_MODULE,
        b"                if (SmartBuildSuperseded(generation))\n"
        b"                {\n"
        b"                    try { built.Dispose(); } catch { }\n"
        b"                    return;\n"
        b"                }\n"
        b"                built.Warm(pool);",
        b"                built.Warm(pool);",
        "never goes straight from construction to warm",
    ),
    # RA-123: a shell-execute Process.Start loses its using and leaks a handle per click again.
    (
        "a Fortunes Process.Start stops disposing what it returns",
        FORTUNES_MODULE,
        b"                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true })) { }",
        b"                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });",
        "every Process.Start in the Fortunes module disposes what it returns (sites 1, disposed 0)",
    ),


    # ---- lane burn/agentflow ----

    # RA-021: the tick hands its sweep pass the live switch. A constant here reopens the F026 window (a press
    # landing after the tray switch moved) with every runtime assertion green, because the self-test drives
    # SweepPass with a switch of its own; only the source can see what the TICK passes.
    (
        "burn: the tick hands the sweep pass a constant instead of StillArmed",
        AGENTFLOW_MODULE,
        b"                    var pass = new SweepPass(cdpPort, mayPress, allProjects, similar, _pressBudget, StillArmed);",
        b"                    var pass = new SweepPass(cdpPort, mayPress, allProjects, similar, _pressBudget, () => true);",
        "the tick hands its sweep pass the live StillArmed switch",
    ),
    # agentflow 1.11.0 (BUG-018): the tick sweeps through SweepOnce, which ends each sweep in the press budget. A
    # fresh budget there resets every repeat count each tick with every runtime assertion green, because the
    # self-test drives SweepOnce with a budget of its own; and SweepOnce must sweep through the pass it is handed.
    (
        "agentflow 1.11.0: the tick sweeps with a fresh press budget",
        AGENTFLOW_MODULE,
        b"approvalNote = SweepOnce(cdpPort, pass, _pressBudget, 1500,",
        b"approvalNote = SweepOnce(cdpPort, pass, new PressBudget(), 1500,",
        "the tick sweeps through its pass and ends the sweep in its own live press budget",
    ),
    (
        "agentflow 1.11.0: SweepOnce sweeps past the pass it is handed",
        AGENTFLOW_MODULE,
        # Re-anchored by AgentFlow 1.12.3 (agentflow-focus): SweepOnce also hands the pass's GuardFocus on.
        b"CdpApprover.Sweep(port, pass.Handle, timeoutMs, out sawPanel, out sawBlind, census, pass.GuardFocus)",
        b"CdpApprover.Sweep(port, new SweepPass(port, false, false, false, null, null).Handle, timeoutMs, out sawPanel, out sawBlind, census, pass.GuardFocus)",
        "SweepOnce sweeps through the pass, so the sweep can tell a press from a refusal",
    ),
    # R-005: a second, bare writer of the mode grows back beside SetMode. It even mirrors the flag correctly,
    # which is the point: the invariant is about the CHOKE POINT, not about this writer getting it right.
    (
        "burn: the tray toggle writes the mode past SetMode again",
        AGENTFLOW_MODULE,
        b"            SetMode(next ? AgentMode.AutoApprove : AgentMode.Notify);",
        b"            _settings.Set(SettingMode, next ? AgentMode.AutoApprove : AgentMode.Notify); _pressArmed = next;",
        "the mode is written in ONE place, SetMode",
    ),
    # RA-032: the setup line moves back inside Check now's Task.Run, onto a pool thread.
    (
        "burn: Check now renders its setup line inside the Task.Run again",
        AGENTFLOW_MODULE,
        b"            string setup = SetupStatusLine();\n            bool ranInline = RanInline;\n            return Task.Run(() =>\n            {",
        b"            bool ranInline = RanInline;\n            return Task.Run(() =>\n            {\n                string setup = SetupStatusLine();",
        "'Check now' renders the setup line on the calling thread",
    ),
    # RA-042: a stranded <summary> block grows back in AgentFlowPane.cs, documenting whatever follows it.
    (
        "burn: a stacked summary returns to AgentFlowPane.cs",
        AGENTFLOW_PANE,
        b"        /// <summary>\n        /// True until Init has returned, because during Init this module IS NOT YET REGISTERED.",
        b"        /// <summary>\n        /// Installed types rather than the pets currently on screen.\n        /// </summary>\n"
        b"        /// <summary>\n        /// True until Init has returned, because during Init this module IS NOT YET REGISTERED.",
        "no stacked summary in AgentFlowPane.cs",
    ),
    # N-records-02: the detector's recall figure drifts from the one docs/BLOCKED.md settles.
    (
        "burn: the detector's recall figure drifts from the record",
        AGENTFLOW_DETECTOR,
        b"    ///      is 83% (25/30) under the semantics THIS detector ships",
        b"    ///      is 93% (28/30) under the semantics THIS detector ships",
        "BlockedDetector's recall figure matches the one docs/BLOCKED.md settles",
    ),
    # RA-031: Disable caches the report it took BEFORE the write again, so the pane's Status row and
    # 'Check now' keep the old state for the rest of the session in Off mode.
    (
        "burn: Disable caches the pre-write inspection again",
        AGENTFLOW_MODULE,
        b"                SetupReport after = VsCodeSetup.Inspect(overridePath, 250);\n                _setupCache = after;\n                return \"",
        b"                SetupReport after = report;\n                _setupCache = after;\n                return \"",
        "Disable re-inspects argv.json AFTER it writes it",
    ),
    # R-010: StripLineComments goes public again, an entry point for the next offset-based edit.
    (
        "burn: StripLineComments is public API again",
        AGENTFLOW_SETUP,
        b"        internal static string StripLineComments(string text)",
        b"        public static string StripLineComments(string text)",
        "VsCodeSetup.StripLineComments is internal, not public API",
    ),
    # ---- lane burn/host-core ----

    # RA-218 / RA-219: SetDevice goes back to rebuilding only when the stored GUID moves, which is the shape
    # that left the audio on the fallback default after a re-apply of the same device.
    (
        "SetDevice rebuilds only when the stored GUID moves again",
        AUDIO_OUTPUT,
        b"                bool rebuild = g != _deviceId || (_runningDevice.HasValue && _runningDevice.Value != g);\n",
        b"                bool rebuild = g != _deviceId;\n",
        "rebuilds the output when the running device differs",
    ),
    # RA-220: each decode moves back under _sync, one case per method, so a UI-thread Play() waits for it again.
    (
        "PlayOwned decodes under the lock again",
        AUDIO_OUTPUT,
        b"            float[] samples = DecodeModuleAudio(audio);\n",
        b"            float[] samples; lock (_sync) { samples = DecodeModuleAudio(audio); }\n",
        "decode between their two lock blocks",
    ),
    (
        "PlayNotification decodes under the lock again",
        AUDIO_OUTPUT,
        b"            float[] samples = NotificationSound.Resolve(chosen, builtIn);\n",
        b"            float[] samples; lock (_sync) { samples = NotificationSound.Resolve(chosen, builtIn); }\n",
        "decode between their two lock blocks",
    ),
    # RA-231: Start() rotates with the user's keep count again, which before settings load is the field default.
    (
        "the launch rotation uses the keep count again",
        DIAGNOSTIC_LOG,
        b"                    RotateAtLaunchIn(_directory);\n",
        b"                    RotateNoLock();\n",
        "the launch rotation shifts with the ceiling",
    ),
    # RA-267: the launch stops migrating the pre-rename Run entry (the log line is left, unconditional).
    (
        "the pre-rename Run entry waits for a Preferences Apply again",
        PROGRAM,
        b"                if (StartupRegistration.MigrateLegacy())\n",
        b"",
        "the pre-rename Run entry is migrated at launch",
    ),
    # RA-247: the writability probe is disabled in place, so an unwritable root reads as a running instance again.
    (
        "an unwritable data root reads as a running instance again",
        PROGRAM,
        b"            if (!probeWritable(root, out dataRootFault))\n",
        b"            if (false && !probeWritable(root, out dataRootFault))\n",
        "probes the data root for writability before it is reported",
    ),
    # RA-250: slot 1 is waited on for the whole lease timeout before slot 2 is tried, the shape as it shipped.
    (
        "the second instance waits out slot 1's lease timeout again",
        PROGRAM,
        b"            IDisposable lease = TryAcquireInstanceSlot(root, 1, 0) ?? TryAcquireInstanceSlot(root, 2, 0);\n",
        b"            IDisposable lease = TryAcquireInstanceSlot(root, 1, InstanceSlotTimeoutMilliseconds) ?? TryAcquireInstanceSlot(root, 2, 0);\n",
        "probed with no wait before either is retried",
    ),
    # RA-245: the refusal is disabled in place, so the wipe runs under a live instance again.
    (
        "the factory reset wipes under a running instance again",
        os.path.join(REPO, "src", "dotNet", "FactoryReset.cs"),
        b"                    if (slot1 == null || slot2 == null)\n",
        b"                    if (false)\n",
        "refuses a running instance before its first wipe",
    ),
    # RA-232: the Run entry outlives the reset again.
    (
        "the factory reset leaves the Run entry again",
        os.path.join(REPO, "src", "dotNet", "FactoryReset.cs"),
        b"                ok &= ClearStartupRegistration(log);\n",
        b"",
        "removes the Run entry with the files",
    ),
    # RA-234: the tick catch shows a modal box again, and (separately) stops logging the fault.
    (
        "a tick fault is shown in a modal box again",
        FORMPET,
        b"                if (IsDisposed) return;\n                _tickFaults++;\n",
        b"                if (IsDisposed) return;\n                MessageBox.Show(\"Fatal Error: \" + ex.Message, \"App error\");\n                _tickFaults++;\n",
        "never shown in a modal box",
    ),
    (
        "a tick fault goes unlogged again",
        FORMPET,
        b"                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error,\n                    \"tick failed: \"",
        b"                System.Diagnostics.Debug.WriteLine(\n                    \"tick failed: \"",
        "never shown in a modal box",
    ),
    # RA-235: the kill fade re-seeds at full opacity, and (separately) the kill test is disabled in place so the
    # roll runs on every fade tick again.
    (
        "the kill fade re-seeds at full opacity again",
        FORMPET,
        b"KillFade.Seed(petOpacity)",
        b"KillFade.Seed(1.0)",
        "the kill fade is seeded from the opacity the pet shows",
    ),
    (
        "the kill test is disabled and the roll runs on every fade tick again",
        FORMPET,
        b"                if (CurrentAnimation.ID == Animations.AnimationKill)\n                {\n                    // The kill is tested FIRST (RA-235).",
        b"                if (false)\n                {\n                    // The kill is tested FIRST (RA-235).",
        "the kill fade is seeded from the opacity the pet shows",
    ),
    # RA-236: one grip release moves the pet by the climb's velocity again.
    (
        "a grip release moves the pet by the climb's velocity again",
        FORMPET,
        b"                    ReleaseWindowGrip(true);\n                    bNewAnimation = true;\n                    x = 0; y = 0;\n                }\n                else if (y < 0 && PositionY + ins.Top + y < gripRect.Top)",
        b"                    ReleaseWindowGrip(true);\n                    bNewAnimation = true;\n                }\n                else if (y < 0 && PositionY + ins.Top + y < gripRect.Top)",
        "zeroes the velocity beside its bNewAnimation",
    ),
    # RA-240: the inert title clause comes back.
    (
        "CheckTopWindow admits a window titled sheep again",
        FORMPET,
        b"                                titleBarInfo.rcTitleBar.Bottom >= titleBarInfo.rcTitleBar.Top)\n",
        b"                                (titleBarInfo.rcTitleBar.Bottom >= titleBarInfo.rcTitleBar.Top || sTitle.ToString() == \"sheep\"))\n",
        "no inert title clause",
    ),
    # RA-242: the getter scans on whichever thread asks again.
    (
        "IsFullscreenActive scans on a module's worker thread again",
        STARTUP,
        b"                if (uiContext != null && Thread.CurrentThread.ManagedThreadId != uiThreadId) return _fullscreenActive;   // RA-242\n",
        b"",
        "answers a worker thread from its cache",
    ),
    # RA-243: the host's whitespace guard goes, and (separately) the bubble's own guard is disabled in place.
    (
        "an empty line reaches the bubble again",
        FORMPET,
        b"            if (string.IsNullOrWhiteSpace(text)) return;\n\n            // A companion stood down for a fullscreen window does not open a bubble NOW.",
        b"            // A companion stood down for a fullscreen window does not open a bubble NOW.",
        "refused before the stand-down guard",
    ),
    (
        "the bubble shows an empty line again",
        os.path.join(REPO, "src", "dotNet", "FormSpeech.cs"),
        b"            if (_fullText.Length == 0)\n            {\n                _dismissed = true;\n",
        b"            if (false)\n            {\n                _dismissed = true;\n",
        "refused before the stand-down guard",
    ),
    # RA-238 / RA-266: a summary is stacked over another member's again.
    (
        "a summary is stacked over another again",
        FORMPET,
        b"        /// <summary>Tick faults this pet has logged this session; the third removes it (see Timer1_Tick's catch).</summary>\n        private int _tickFaults;",
        b"        /// <summary>Stacked.</summary>\n        /// <summary>Tick faults this pet has logged this session; the third removes it (see Timer1_Tick's catch).</summary>\n        private int _tickFaults;",
        "no <summary> block is stacked over another",
    ),
    ("w2-hostrt-b: C22 Save normalizes before refusing an unreadable primary",
     APP_SETTINGS_CS,
     b"            if (result == ReadResult.Unreadable) return false;\n\n            settings.Normalize();",
     b"            settings.Normalize();\n            if (result == ReadResult.Unreadable) return false;",
     "F-C22: SaveMerged refuses an unreadable primary before changing settings"),
    # RA-225: the settings store's literal drifts from the validator's, and (separately) the catalog grows its
    # own literal back.
    (
        "the settings store's pet-XML cap drifts from the validator's",
        os.path.join(REPO, "src", "Portable", "AppSettingsStore.cs"),
        b"        public const int MaximumXmlBytes = 12 * 1024 * 1024;\n",
        b"        public const int MaximumXmlBytes = 16 * 1024 * 1024;\n",
        "the pet-XML cap is one number",
    ),
    (
        "CompanionCatalog grows a third pet-XML literal again",
        os.path.join(REPO, "src", "dotNet", "CompanionCatalog.cs"),
        b"        internal const int MaximumPetXmlBytes = CompanionXmlValidator.MaximumXmlBytes;\n",
        b"        internal const int MaximumPetXmlBytes = 12 * 1024 * 1024;\n",
        "the pet-XML cap is one number",
    ),
    # RA-227 / RA-265: the tray's "" entry reads the persisted id again; PetTypeIdOf ignores the pet's own type.
    (
        "the tray's speech key reads the persisted pet again",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"            try { return Program.Mainthread != null ? Program.Mainthread.DefaultTypeId : \"\"; }\n",
        b"            try { return Program.MyData != null ? (Program.MyData.GetActivePetId() ?? \"\") : \"\"; }\n",
        "the running default type has one resolver",
    ),
    (
        "PetTypeIdOf ignores the pet's own type again",
        STARTUP,
        b"            if (pet != null && !string.IsNullOrEmpty(pet.PetTypeId)) return pet.PetTypeId;\n",
        b"",
        "the running default type has one resolver",
    ),
    # RA-226: a same-Xml re-add falls through to the fresh entry again.
    (
        "a same-Xml re-add builds a fresh entry over the borrowed pair again",
        os.path.join(REPO, "src", "dotNet", "CompanionTypeRegistry.cs"),
        b"                    displaced.IsTransient = transient;\n                    return displaced;\n",
        b"                    displaced.IsTransient = transient;\n",
        "returns the existing entry, with its reference count",
    ),
    # RA-228: the base items are not disposed as trees.
    (
        "the tray's base items keep their Images at exit again",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"                foreach (ToolStripItem item in baseItems) DisposeItemTree(item);\n",
        b"",
        "disposed as trees before the menu",
    ),
    # RA-230: the smoke's one failure loses its FAIL prefix, so a throwing walk would read as a pass.
    (
        "the desktop-windows smoke stops reporting a throwing walk",
        os.path.join(REPO, "src", "dotNet", "DesktopWindows.cs"),
        b"                sb.AppendLine(\"FAIL live walk threw: \" + ex.Message);\n",
        b"                sb.AppendLine(\"live walk threw: \" + ex.Message);\n",
        "the live walk is a smoke whose one failure is a throw",
    ),
    # RA-264: the reload's exit test loses the shutting-down half, so a reload mid-exit stages again.
    (
        "ReloadPetType stages before it checks the exit",
        STARTUP,
        b"            if (disposed || shuttingDown)\n            {\n                error = disposed ? \"The pet runtime is shutting down.\" : \"The app is shutting down.\";",
        b"            if (disposed)\n            {\n                error = disposed ? \"The pet runtime is shutting down.\" : \"The app is shutting down.\";",
        "every spawn, restage and persist entry point declines",
    ),
    # RA-271: the loader decodes from the string again; and (separately) the commit block keeps the base64.
    (
        "the loader decodes every sound a second time again",
        LOADER_XML_CS,
        b"                        animations.AddSound(node.Id, node.Probability, node.Loop, stagedSoundBytes[i]);\n",
        b"                        animations.AddSound(node.Id, node.Probability, node.Loop, node.Base64);\n",
        "a sound is decoded once per staged type",
    ),
    (
        "the sound base64 is retained in the graph again",
        LOADER_XML_CS,
        b"                        if (sound != null) sound.Base64 = string.Empty;\n",
        b"",
        "a sound is decoded once per staged type",
    ),
    # RA-123 (the OptionsWindow sites): one shell-execute Start drops its Process again.
    (
        "an OptionsWindow Process.Start drops its Process again",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsWindow.cs"),
        b"                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo\n                {\n                    FileName = AppUpdateCheck.ReleasesUrl,",
        b"                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo\n                {\n                    FileName = AppUpdateCheck.ReleasesUrl,",
        "OptionsWindow.cs: every Process.Start is using-wrapped",
    ),
    # N-deadcode-07: the fullscreen scan grows a P/Invoke and a filter of its own back.
    (
        "the fullscreen scan grows its own cloaking test again",
        os.path.join(REPO, "src", "dotNet", "FullscreenScan.cs"),
        b"    internal static class FullscreenScan\n    {\n",
        b"    internal static class FullscreenScan\n    {\n        [System.Runtime.InteropServices.DllImport(\"dwmapi.dll\")] private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);\n        private static bool IsCloaked(IntPtr hWnd) { int c; return DwmGetWindowAttribute(hWnd, 14, out c, 4) == 0 && c != 0; }\n",
        "declares none of its own",
    ),
    # N-burn-tools-03: a validator refusal names the pet-XML figure as prose again. The absence check is the
    # assertion judged first, so the label is the absence's, not the formatted-site count's.
    (
        "a validator refusal hard-codes the pet-XML figure again",
        os.path.join(REPO, "src", "dotNet", "CompanionXmlValidator.cs"),
        b'                        "The local pet must be no larger than " + MebibytesOf(MaximumXmlBytes) + ".");\n',
        b'                        "The local pet must be no larger than 12 MiB.");\n',
        "CompanionXmlValidator.cs carries no literal MiB figure",
    ),
    # N-burn-host-core-01: the drop read's refusal names the figure as prose again.
    (
        "the drop read's refusal hard-codes the pet-XML figure again",
        FORMPET,
        b'                throw new InvalidDataException("Pet XML exceeds the " + CompanionXmlValidator.MebibytesOf(maximumBytes) + " limit.");\n',
        b'                throw new InvalidDataException("Pet XML exceeds the 12 MiB limit.");\n',
        "formats its figure from the bound it enforces",
    ),
    # N-burn-host-core-02: the custom-notification refusal names the figure as prose again.
    (
        "the notification refusal hard-codes the 8 MiB figure again",
        AUDIO_OUTPUT,
        b'                return "that file is over " + CompanionXmlValidator.MebibytesOf(MaximumCustomFileBytes) + "; pick a short notification sound.";\n',
        b'                return "that file is over 8 MiB; pick a short notification sound.";\n',
        "AudioOutput.cs carries no literal MiB figure",
    ),

    # ---- lane fix/deadcode ----

    # F124: the Fortunes module compiles the host's FortunePackLoadPolicy.cs instead of carrying a copy kept
    # equal by a comment. Both directions: the link dropped from the project, and a copy growing back.
    (
        "the Fortunes project stops compiling the host's pack policy",
        FORTUNES_CSPROJ,
        b'    <Compile Include="..\\..\\src\\dotNet\\Ai\\FortunePackLoadPolicy.cs" Link="engine\\FortunePackLoadPolicy.cs" />\n',
        b'',
        "compiles the host's FortunePackLoadPolicy.cs",
    ),
    (
        "a second FortunePackLoadPolicy grows back inside the Fortunes module",
        FORTUNE_PROVIDER,
        b"    internal sealed class FortuneProvider\n",
        b"    internal static class FortunePackLoadPolicy { }\n    internal sealed class FortuneProvider\n",
        "compiles the host's FortunePackLoadPolicy.cs",
    ),

    # F432: the reserved-name array and the loader's switch are compared as sets. Both directions: an element
    # dropped from the array, and a fifth entry point added to the loader.
    (
        "the reserved-name array loses an entry point",
        PETGRAPH_CS,
        b'        internal static readonly string[] ReservedEntryPointNames = { "fall", "drag", "kill", "sync" };',
        b'        internal static readonly string[] ReservedEntryPointNames = { "fall", "drag", "kill" };',
        "names exactly the animation names Xml.cs binds",
    ),
    (
        "the loader gains a fifth entry point the array does not know",
        LOADER_XML_CS,
        b'                    case "sync": animations.AnimationSync = node.Id; break;\n',
        b'                    case "sync": animations.AnimationSync = node.Id; break;\n'
        b'                    case "wave": animations.AnimationSync = node.Id; break;\n',
        "names exactly the animation names Xml.cs binds",
    ),

    # ---- lane feature/modules-update-all ----

    # Update all's restart bypasses the save-then-restart gate: the fifth site asks without the helper, so the
    # two counts come apart.
    (
        "feature/modules-update-all: Update all's restart bypasses the save-then-restart gate",
        PETSPANE_MODULES,
        b"                Program.TryRequestRestartAfterSave(\n"
        b"                    delegate { return staged.Count > 0; },\n"
        b"                    delegate { RestartToApply(staged.Count); });\n",
        b"                if (staged.Count > 0) RestartToApply(staged.Count);\n",
        "the Modules pane's five restart sites all go through",
    ),
    # The re-pointed presence halves of the row's consent-order check: the consent helper stops consulting
    # ModulePermissionConsent, and the shipped download seam drops the catalog's hash.
    (
        "feature/modules-update-all: the consent helper stops consulting ModulePermissionConsent",
        PETSPANE_MODULES,
        # Re-pointed by marathon-1201 lane w2-hostmods round 2 (N-audit-1201-F-C01): the baseline is the folder's admission.
        b"            added = DesktopAICompanion.Plugins.ModulePermissionConsent.NewlyRequested(AdmittedPermissions(folder), module.Permissions);\n",
        b"            added = module.Permissions & ~AdmittedPermissions(folder);\n",
        "consults ModulePermissionConsent at all",
    ),
    (
        "feature/modules-update-all: the shipped download seam drops the catalog's hash",
        PETSPANE_MODULES,
        b"RemoteCatalogClient.DownloadVerifiedAsync(m.Url, m.Sha256, RemoteCatalogClient.MaximumModuleBytes,",
        b"RemoteCatalogClient.DownloadVerifiedAsync(m.Url, \"\", RemoteCatalogClient.MaximumModuleBytes,",
        "still downloads through DownloadVerifiedAsync",
    ),
    # The three invariants under the lane anchor: located, the shipped wiring (WITNESS), and the absence.
    (
        "feature/modules-update-all: an update-path method the seam check slices is renamed away",
        PETSPANE_MODULES,
        b"        private void RestartToApply(int changes)\n",
        b"        private void RestartToApply(int count)\n",
        "ModulesPaneSeams.Live and the five update-path methods",
    ),
    (
        "feature/modules-update-all: the shipped seams count a pane as loaded",
        PETSPANE_MODULES,
        b"                CountsAsLoaded = false,\n",
        b"                CountsAsLoaded = true,\n",
        "WITNESS the shipped Modules pane seams are the real calls",
    ),
    (
        "feature/modules-update-all: the consent question goes straight to a MessageBox again",
        PETSPANE_MODULES,
        # Re-pointed by marathon-1201 lane w2-hostmods: the question counts the names this app cannot name (F-C09).
        b"            return _seams.AskYesNo(\n"
        b"                DesktopAICompanion.Plugins.ModulePermissionConsent.PromptText(module.Name, module.Version, added, unknownAdded),\n"
        b"                \"Update \" + (module.Name ?? module.Id) + \"?\",\n"
        b"                MessageBoxImage.Warning);\n",
        b"            return MessageBox.Show(\n"
        b"                DesktopAICompanion.Plugins.ModulePermissionConsent.PromptText(module.Name, module.Version, added, unknownAdded),\n"
        b"                \"Update \" + (module.Name ?? module.Id) + \"?\",\n"
        b"                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;\n",
        "update path asks and downloads only through its seams",
    ),
    # Update all's ORDER: a payload fetched ahead of the consent loop.
    (
        "feature/modules-update-all: Update all fetches a payload before its consent loop",
        PETSPANE_MODULES,
        b"                var lines = new string[offers.Count];\n"
        b"                var toFetch = new List<int>();\n",
        b"                var lines = new string[offers.Count];\n"
        b"                if (offers.Count > 0) await StageUpdateAsync(offers[0].Module, offers[0].Folder, CancellationToken.None);\n"
        b"                var toFetch = new List<int>();\n",
        "Update all puts every consent to the user BEFORE its first download",
    ),
    # ---- lane feature/aibrain-standdown ----
    # The Remembrance reason's ORDER invariant (runtime-hardening-selftest.ps1, under this lane's anchor). Each
    # responder's own release-free check, deleted or moved past its Ask: Ask's copy refuses the same turn one call
    # later. The module self-test scored both deletions SURVIVED while that refusal was log-only; it speaks now, and
    # tests/mutate-selftest-guards.py carries the two deletions again, so these are the source-level second pin.
    (
        "aibrain-standdown: the drop leaves the Remembrance check to Ask",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"            if (RemembranceBlockingPhase() != null) return false;\n"
        b"            // allowVision: TRUE, deliberately, and pinned by the module self-test.",
        b"            // allowVision: TRUE, deliberately, and pinned by the module self-test.",
        "the drop and the poke decline for Remembrance BEFORE they ask",
    ),
    (
        "aibrain-standdown: the poke leaves the Remembrance check to Ask",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"            if (RemembranceBlockingPhase() != null) return false;   // and the drop's second reason, likewise\n",
        b"",
        "the drop and the poke decline for Remembrance BEFORE they ask",
    ),
    # The ORDER, not the presence: the check still in the body, after the Ask it should precede. (Source only: this
    # harness builds nothing, so the unreachable statement is never compiled.)
    (
        "aibrain-standdown: the poke checks Remembrance after it has asked",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"            if (RemembranceBlockingPhase() != null) return false;   // and the drop's second reason, likewise\n"
        b"            return Ask(pet, false);",
        b"            return Ask(pet, false);\n"
        b"            if (RemembranceBlockingPhase() != null) return false;   // and the drop's second reason, likewise",
        "the drop and the poke decline for Remembrance BEFORE they ask",
    ),
    # The positive control: the predicate the order check searches for, renamed, must be a failure of its own.
    (
        "aibrain-standdown: the Remembrance predicate is not where the order check looks",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"        private string RemembranceBlockingPhase()",
        b"        private string RemembranceBlockingPhaseNow()",
        "the Remembrance predicate and the AI drop and poke responders were found",
    ),
    # ---- lane feature/catalog-insight ----
    # The wiring BUG-014's fix depends on and no running check can see: the refusing app-version read, ParseBytes as
    # the one door, --catalog-parse-file's verdict, the weekly stamps held back while an entry of their kind was
    # refused, both panes' failure words, the gate's app-parser step and the publish scripts' order.
    (
        "catalog-insight: the launch app-version check reads leniently again",
        os.path.join(REPO, "src", "dotNet", "RemoteCatalog.cs"),
        b"            return ParseAppVersion(SecureDownload.DecodeUtf8(bytes), true);",
        b"            return ParseAppVersion(SecureDownload.DecodeUtf8(bytes), false);",
        "the launch app-version check reads the catalog with the refusing read",
    ),
    (
        "catalog-insight: the shared fetch parses the decoded string directly",
        os.path.join(REPO, "src", "dotNet", "RemoteCatalog.cs"),
        b"            RemoteCatalog parsed = ParseBytes(bytes);",
        b"            RemoteCatalog parsed = Parse(SecureDownload.DecodeUtf8(bytes));",
        "every fetched catalog is read through ParseBytes",
    ),
    (
        "catalog-insight: --catalog-parse-file passes a catalog with entries refused",
        os.path.join(REPO, "src", "dotNet", "Program.cs"),
        b"                        if (refusedCount == 0)",
        b"                        if (refusedCount >= 0)",
        "--catalog-parse-file reads the file as a fetch does and passes only",
    ),
    (
        "catalog-insight: the weekly pet check stamps with a companion refused",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                if (refusedPets == 0) data.SetPetUpdateResult(DateTimeOffset.UtcNow);",
        b"                data.SetPetUpdateResult(DateTimeOffset.UtcNow);",
        "the weekly pet check stamps itself done only when",
    ),
    (
        "catalog-insight: the weekly module check stamps with a module refused",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        # Re-pointed by lane 1201-pfhost (F-A38 rework): the stamp now waits on ModuleCheckNotStampedLine, which also counts
        # loaded modules whose metadata getter threw.
        b"                if (notStamped == null) data.SetModuleUpdateResult(DateTimeOffset.UtcNow);",
        b"                data.SetModuleUpdateResult(DateTimeOffset.UtcNow);",
        "the weekly module check stamps itself done only when",
    ),
    (
        "catalog-insight: the Modules pane's on-open fetch swallows its failure again",
        PETSPANE_MODULES,
        b"            catch (OperationCanceledException) { }\n"
        b"            catch (Exception ex)\n"
        b"            {\n"
        b"                // A Check press landing meanwhile owns the status line; only this fetch's own failure is said.\n"
        b"                if (!token.IsCancellationRequested && IsLoaded && !_checkInFlight) ShowFetchFailure(ex);\n"
        b"            }",
        b"            catch { }",
        "the Modules pane's on-open fetch and its Check button both say",
    ),
    (
        "catalog-insight: the Modules Check button says couldn't reach for every failure",
        PETSPANE_MODULES,
        b"            catch (Exception ex) { if (IsUp) ShowFetchFailure(ex); }",
        b"            catch (Exception ex) { if (IsUp) _status.Text = \"Couldn't reach the catalog: \" + PaneText.Short(ex.Message); }",
        "the Modules pane's on-open fetch and its Check button both say",
    ),
    (
        "catalog-insight: ShowFetchFailure writes the old line instead of the panel",
        PETSPANE_MODULES,
        b"            ShowProblem(CatalogText.ProblemForFailure(failure, now, _occasion));",
        b"            _status.Text = \"Couldn't reach the catalog: \" + PaneText.Short(failure.Message);",
        "the Modules pane's on-open fetch and its Check button both say",
    ),
    # The F286 invariant's Modules half, re-pointed by this lane at the check-now seam and its shipped wiring.
    (
        "catalog-insight: the Modules check-now drops the shared catalog without refilling it",
        PETSPANE_MODULES,
        b"                    return RemoteCatalogClient.RefreshSharedAsync(proxySignIn: true, cancellationToken: token);",
        b"                    RemoteCatalogClient.InvalidateShared(); return RemoteCatalogClient.FetchAsync(token);",
        "both panes' check-now buttons refill the shared catalog copy",
    ),
    (
        "catalog-insight: Try again presses beside a check or an Update all",
        PETSPANE_MODULES,
        b"                if (_updatingAll || _checkInFlight) return;\n"
        b"                CheckButton_Click(sender, e);",
        b"                CheckButton_Click(sender, e);",
        "Try again is the Check press",
    ),
    (
        "catalog-insight: Copy details writes the clipboard directly",
        PETSPANE_MODULES,
        b"                _seams.CopyText(_shownProblem.ForCopy());",
        b"                Clipboard.SetText(_shownProblem.ForCopy());",
        "Try again is the Check press",
    ),
    (
        "catalog-insight: the Companions Check line says couldn't reach for every failure",
        PETSPANE,
        b"                _status.Text = CatalogText.FetchFailed(ex, DateTime.Now, CheckButtonText);",
        b"                _status.Text = \"Couldn't reach the catalog: \" + PaneText.Short(ex.Message);",
        "neither pane says \"Couldn't reach the catalog\" for every failure",
    ),
    (
        "catalog-insight: the unreachable case loses its words",
        os.path.join(REPO, "src", "dotNet", "RemoteCatalog.cs"),
        b"            return \"\xe2\x9c\x97 Couldn't reach the catalog at \" + at + \": \"",
        b"            return \"\xe2\x9c\x97 The catalog could not be fetched at \" + at + \": \"",
        "WITNESS CatalogText.FetchFailed still says",
    ),
    (
        "catalog-insight: the integrity check no longer runs the app's parser",
        os.path.join(REPO, "packaging", "Test-ContentCatalogIntegrity.ps1"),
        b"$appParse = Invoke-AppCatalogParse -RepoRoot $RepoRoot -CatalogPath $catalogPath\n",
        b"$appParse = [pscustomobject]@{ Passed = $true; ExitCode = 0; Lines = @('catalog_parse=PASS (not run)') }\n",
        "the gate runs the app's own parser over catalog.json",
    ),
    (
        "catalog-insight: the integrity check's controls stop trying 1025",
        os.path.join(REPO, "packaging", "Test-ContentCatalogIntegrity.ps1"),
        b"    foreach ($controlLength in @(1025, 1024)) {",
        b"    foreach ($controlLength in @(1024)) {",
        "the gate runs the app's own parser over catalog.json",
    ),
    # The ORDER: the integrity step before the build that makes the parser it runs. (The gate is not run here.)
    (
        "catalog-insight: the gate checks the catalog before it has built the parser",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"    try { & (Join-Path $repoRoot 'build.ps1') @buildParams }",
        b"    try { & (Join-Path $repoRoot 'packaging\\Test-ContentCatalogIntegrity.ps1') } catch { }\n"
        b"    try { & (Join-Path $repoRoot 'build.ps1') @buildParams }",
        "the gate runs the app's own parser over catalog.json",
    ),
    (
        "catalog-insight: the generator copies the catalog into place before judging it",
        os.path.join(REPO, "packaging", "New-ContentCatalog.ps1"),
        b"    $candidateParse = Invoke-AppCatalogParse -RepoRoot $RepoRoot -CatalogPath $candidatePath -BuildIfStale\n",
        b"    [IO.File]::Copy($candidatePath, $OutputPath, $true)\n"
        b"    $candidateParse = Invoke-AppCatalogParse -RepoRoot $RepoRoot -CatalogPath $candidatePath -BuildIfStale\n",
        "New-ContentCatalog.ps1 has the app's parser judge",
    ),
    (
        "catalog-insight: the generator writes catalog.json directly again",
        os.path.join(REPO, "packaging", "New-ContentCatalog.ps1"),
        b"    [IO.File]::WriteAllText(\n        $candidatePath,\n",
        b"    [IO.File]::WriteAllText(\n        $OutputPath,\n",
        "New-ContentCatalog.ps1 has the app's parser judge",
    ),
    (
        "catalog-insight: the generator judges the module entries after hashing",
        os.path.join(REPO, "packaging", "New-ContentCatalog.ps1"),
        b"$preflightModulesJson = Join-Path (Join-Path $RepoRoot 'modules-dist') 'modules.json'\n",
        b"$null = Get-CatalogAsset $RepoRoot 'packs/collections.json' (Join-Path $RepoRoot 'packs\\collections.json')\n"
        b"$preflightModulesJson = Join-Path (Join-Path $RepoRoot 'modules-dist') 'modules.json'\n",
        "New-ContentCatalog.ps1 has the app's parser judge",
    ),
    (
        "catalog-insight: the generator's module preflight is gone",
        os.path.join(REPO, "packaging", "New-ContentCatalog.ps1"),
        b"        $preflight = Test-ModuleEntriesWithAppParser -RepoRoot $RepoRoot -Entries $preflightEntries -Branch $Branch -BuildIfStale\n",
        b"        $preflight = [pscustomobject]@{ Passed = $true; Lines = @() }\n",
        "the generator's preflight, first hash, judgement and copy were located",
    ),
    (
        "catalog-insight: the publish builds before it judges the entry",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        b"$preflightEntries = @()\n",
        b"if ($false) { & dotnet build $csproj.FullName }\n"
        b"$preflightEntries = @()\n",
        "New-ModulePublish.ps1 has the app's parser judge",
    ),
    (
        "catalog-insight: the publish ignores the parser's refusal",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        b"    if (-not $preflight.Passed) {\n",
        b"    if ($false) {\n",
        "New-ModulePublish.ps1 has the app's parser judge",
    ),

    # ---- lane feature/cli-backend ----
    # The coding-agent CLI runner's source invariants (runtime-hardening-selftest.ps1, under this lane's anchor): both
    # modules link the one copy, the real child's drain-before-feed order and its kill, and the refused alternatives.
    (
        "cli-backend: AI Brain stops linking the shared runner",
        os.path.join(REPO, "modules", "AiBrain", "AiBrain.csproj"),
        b'    <Compile Include="..\\..\\shared\\CodingAgentCli\\CodingAgentCli.cs" Link="cli\\CodingAgentCli.cs" />\n',
        b"",
        "AI Brain and Remembrance both compile the shared CLI runner by link",
    ),
    (
        "cli-backend: Remembrance drops the runner's trust rules",
        os.path.join(REPO, "modules", "Remembrance", "Remembrance.csproj"),
        b'    <Compile Include="..\\AiBrain\\engine\\AiExecutablePolicy.cs" Link="cli\\AiExecutablePolicy.cs" />\n',
        b"",
        "AI Brain and Remembrance both compile the shared CLI runner by link",
    ),
    (
        "cli-backend: the real runner is not where the drain check looks",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"        internal static async Task<CliProcessResult> RunRealProcessAsync(\n",
        b"        internal static async Task<CliProcessResult> RunTheRealProcessAsync(\n",
        "RunRealProcessAsync could be sliced out for its drain-order checks",
    ),
    (
        "cli-backend: the feed is awaited before the exit wait",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                Task feed = FeedAsync(process, standardInput);\n",
        b"                Task feed = FeedAsync(process, standardInput);\n"
        b"                await feed.ConfigureAwait(false);\n",
        "the CLI runner never awaits its stdin feed ahead of the exit wait",
    ),
    (
        "cli-backend: stdin is fed before the readers start",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                var output = new BoundedPump(process.StandardOutput, MaximumOutputCharacters);\n"
        b"                var error = new BoundedPump(process.StandardError, MaximumErrorCharacters);\n"
        b"                Task feed = FeedAsync(process, standardInput);\n",
        b"                Task feed = FeedAsync(process, standardInput);\n"
        b"                var output = new BoundedPump(process.StandardOutput, MaximumOutputCharacters);\n"
        b"                var error = new BoundedPump(process.StandardError, MaximumErrorCharacters);\n",
        "the CLI runner drains both streams, then feeds stdin",
    ),
    (
        "cli-backend: a cancelled wait leaves the child running",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                    try { process.Kill(true); } catch { }\n",
        b"",
        "the CLI runner drains both streams, then feeds stdin",
    ),
    (
        "cli-backend: the pick no longer asks Codex for its catalog",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'new[] { "debug", "models" }',
        b'new[] { "debug", "model-list" }',
        "WITNESS Codex's model is picked from its own catalog call",
    ),
    (
        "cli-backend: the pick reads Codex's shared cache file",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"            string fingerprint = Fingerprint(install.Executable);\n",
        b"            string fingerprint = Fingerprint(install.Executable);\n"
        b'            string shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "models_cache.json");\n',
        "no code reads models_cache.json, touches auth.json or sets a CODEX_HOME of its own",
    ),
    (
        "cli-backend: Codex gets a CODEX_HOME of the module's",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                startInfo.Environment["CODEX_MANAGED_BY_NPM"] = "1";\n',
        b'                startInfo.Environment["CODEX_MANAGED_BY_NPM"] = "1";\n'
        b'                startInfo.Environment["CODEX_HOME"] = workingDirectory;\n',
        "no code reads models_cache.json, touches auth.json or sets a CODEX_HOME of its own",
    ),
    (
        "cli-token: the sign-in token is set on the app's own process",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'            Log("cli: claude sign-in token saved");\n',
        b'            Environment.SetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN", token);\n'
        b'            Log("cli: claude sign-in token saved");\n',
        "the sign-in token is put on a Claude Code child in ApplyClaudeToken alone",
    ),
    (
        "cli-token: a second writer puts the token on a child",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";\n',
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";\n'
        b'                if (claudeToken != null) startInfo.Environment["CLAUDE_CODE_OAUTH_TOKEN"] = claudeToken;\n',
        "the sign-in token is put on a Claude Code child in ApplyClaudeToken alone",
    ),
    (
        "cli-backend: Codex's credentials are copied in",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"            string fingerprint = Fingerprint(install.Executable);\n",
        b"            string fingerprint = Fingerprint(install.Executable);\n"
        b'            string credentials = Path.Combine(_scratchRoot ?? "", "auth.json");\n',
        "no code reads models_cache.json, touches auth.json or sets a CODEX_HOME of its own",
    ),

    # AI Brain's Status card (aibrain 1.3.0): AskCoreAsync records every started turn after the session answers and
    # before a silent return, and the failure it shows is a class, never an exception's message. The order case re-pointed
    # by lane feature/cli-model-effort's round 3: the record takes the response's model as a third line.
    (
        "cli-backend: AskCoreAsync is not where the record check looks",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"        private async Task AskCoreAsync(AiSessionManager session,",
        b"        private async Task AskTheCoreAsync(AiSessionManager session,",
        "AskCoreAsync could be sliced out for its Status card order check",
    ),
    (
        "cli-backend: a silent turn returns before it is recorded",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"            RecordRemark(DateTime.Now, clock.ElapsedMilliseconds,\n"
        b'                r != null && !string.IsNullOrWhiteSpace(r.Text) ? null : (session.LastAskFailure ?? "nothing came back"),\n'
        b"                r != null ? r.AnsweredOn : null);\n"
        b"            if (r == null || string.IsNullOrWhiteSpace(r.Text)) return;\n",
        b"            if (r == null || string.IsNullOrWhiteSpace(r.Text)) return;\n"
        b"            RecordRemark(DateTime.Now, clock.ElapsedMilliseconds,\n"
        b'                r != null && !string.IsNullOrWhiteSpace(r.Text) ? null : (session.LastAskFailure ?? "nothing came back"),\n'
        b"                r != null ? r.AnsweredOn : null);\n",
        "every started AI Brain turn is recorded for the Status card",
    ),
    (
        "cli-backend: an ask keeps the previous ask's failure",
        os.path.join(REPO, "modules", "AiBrain", "engine", "AiBrain.cs"),
        b"            LastFailure = null;\n",
        b"",
        "AskAboutScreenAsync could be sliced out, and clears its last failure",
    ),
    (
        "cli-backend: the Status card shows an exception's message",
        os.path.join(REPO, "modules", "AiBrain", "engine", "AiBrain.cs"),
        b"                    : DescribeError(ex);\n",
        b"                    : ex.Message;\n",
        "AI Brain's last failure, which the Status card shows, is a class or a category",
    ),

    # ---- lane feature/fortunes-index ----
    # The invariants under this lane's anchor in runtime-hardening-selftest.ps1 (fortunes 1.1.0). Names carry the
    # "fortunes-index:" prefix so `--only=fortunes-index:` runs the lane. Source only: this harness builds nothing.

    # Download lets the folder watcher back in BEFORE its own rebuild: the ORDER half (the release is still in the
    # finally, so a presence check would pass).
    (
        "fortunes-index: Download releases the folder watcher before its own rebuild",
        FORTUNES_MODULE,
        b"OwnWrites = BeginOwnFolderWrites()",
        b"OwnWrites = null",
        "Download holds the folder watcher off from before its first write until after its own rebuild",
    ),
    (
        "catalog-click: batch completion moves off the exceptional path",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.CatalogActions.cs"),
        b"finally { result = await finish(batch); }",
        b"finally { } result = await finish(batch);",
        "Download holds the folder watcher off from before its first write",
    ),
    # The invariant reads the C# call site directly. Keep this source-only mutant out of builds.
    (
        "catalog-click: the dispatch refusal compares owners directly again",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.CatalogActions.cs"),
        b"!SameCatalogOwner(binding.Owner, ModuleOwningPane(pane)) || (binding.NeedsSelection && checkedIds == null))\n"
        b"                return null;",
        b"binding.Owner != ModuleOwningPane(pane) || (binding.NeedsSelection && checkedIds == null))\n"
        b"                return null;\n#error Source-only catalog dispatch mutation",
        "catalog click dispatch refuses a missing or mismatched owner before granting a click",
    ),
    (
        "catalog-click: all actions consult the view lifetime before the click",
        os.path.join(REPO, "src", "Portable", "Wpf", "OptionsWindow.cs"),
        b"if (boundCatalogAction && lifetime.IsCancellationRequested) return;\n                if (!btn.IsEnabled) return;",
        b"if (lifetime.IsCancellationRequested) return;\n                if (!btn.IsEnabled) return;",
        "only a bound catalog action consults the view lifetime",
    ),
    # Import stops taking the bracket at all.
    (
        "fortunes-index: Import no longer holds the folder watcher off",
        FORTUNES_MODULE,
        b"                ownWrites = BeginOwnFolderWrites();\n",
        b"",
        "Import holds the folder watcher off from before its import until after its own rebuild",
    ),
    # The shutdown gate goes from ScheduleSmartPicker, the one place every build passes.
    (
        "fortunes-index: ScheduleSmartPicker schedules a build after Shutdown again",
        FORTUNES_MODULE,
        b"                if (_shuttingDown) return;\n",
        b"",
        "no smart build is scheduled once Shutdown has begun",
    ),
    # ...or Shutdown stops raising it.
    (
        "fortunes-index: Shutdown no longer raises the build gate",
        FORTUNES_MODULE,
        b"                _shuttingDown = true;\n",
        b"",
        "no smart build is scheduled once Shutdown has begun",
    ),
    # The watcher's pattern drifts from the loader's.
    (
        "fortunes-index: the folder watcher watches a different pattern from the loader",
        FORTUNES_MODULE,
        b"                watcher = new FileSystemWatcher(FortunePaths.FortunesDirPath, \"*.txt\")",
        b"                watcher = new FileSystemWatcher(FortunePaths.FortunesDirPath, \"*.fortune\")",
        "watches exactly the files the loader fingerprints",
    ),
    # ...or descends into subfolders the loader never reads.
    (
        "fortunes-index: the folder watcher watches subfolders the loader never reads",
        FORTUNES_MODULE,
        b"                    IncludeSubdirectories = false,",
        b"                    IncludeSubdirectories = true,",
        "watches exactly the files the loader fingerprints",
    ),
    # N-catalog-insight-05: the catalog check's catch goes back to one "Couldn't reach" for every error.
    # Re-pointed by lane feature/layout-fortunes: the catch shows the failure as Available online's red block
    # (ShowCatalogFailure) and answers nothing beside the button; the mutation is the old blanket line.
    (
        "fortunes-index: a failed catalog check reads 'Couldn't reach' for every cause again",
        FORTUNES_MODULE,
        b'                ShowCatalogFailure(ex, DateTime.Now);\n                return "";\n',
        b'                return "\xe2\x9c\x97 Couldn\'t reach the catalog: " + Short(ex.Message);\n',
        "a failed catalog check is worded by its cause",
    ),
    # ---- lane feature/remembrance-delete-logging ----
    # RunPurge's outer catch is emptied again, the shape it shipped with.
    (
        "remembrance-delete-logging: RunPurge's catch is emptied again",
        REMEMBRANCE_MODULE,
        b"                catch (Exception ex) { Log(\"purge failed: \" + ex.GetType().Name); }\n",
        b"                catch { }\n",
        "RunPurge's catch is not empty",
    ),
    # ...or it logs the exception's Message, which can name the path and with it the meeting title.
    (
        "remembrance-delete-logging: RunPurge's catch logs the exception's message instead of its type",
        REMEMBRANCE_MODULE,
        b"                catch (Exception ex) { Log(\"purge failed: \" + ex.GetType().Name); }\n",
        b"                catch (Exception ex) { Log(\"purge failed: \" + ex.Message); }\n",
        "RunPurge's catch is not empty",
    ),
    # ---- lane feature/fullscreen-per-monitor ----
    # The sound rule (app 1.5.0): weakened, or skipped by one of its three callers, or asked by a sound the user pressed.
    (
        "fullscreen-per-monitor: a sound is held whenever anything is fullscreen, companion in view or not",
        STARTUP,
        b"            try { held = IsFullscreenActive && !AnyCompanionInView(); }\n",
        b"            try { held = IsFullscreenActive; }\n",
        "a sound is held only while a fullscreen window is up AND no companion is in view",
    ),
    (
        "fullscreen-per-monitor: a hidden companion counts as in view",
        STARTUP,
        # Re-pointed by lane feature/host-runtime: the condition moved into IsInView, which AnyCompanionInView asks.
        b"            return pet != null && !pet.IsDisposed && pet.Visible && !pet.IsStoodDownForFullscreen;\n",
        b"            return pet != null && !pet.IsDisposed && pet.Visible;\n",
        "a sound is held only while a fullscreen window is up AND no companion is in view",
    ),
    (
        "fullscreen-per-monitor: a module sound skips the sound rule",
        STARTUP,
        b"            // The fullscreen sound rule (app 1.5.0), refused the same way: see SoundHeldForFullscreen.\n"
        b"            if (SoundHeldForFullscreen()) return false;\n",
        b"            // The fullscreen sound rule (app 1.5.0), refused the same way: see SoundHeldForFullscreen.\n",
        "a module sound, a notification chime and a companion animation sound each ask the sound rule",
    ),
    (
        "fullscreen-per-monitor: a notification chime skips the sound rule",
        STARTUP,
        b"            // lets a module fall back to its bubble, and the companion's own hold keeps that bubble for later.\n"
        b"            if (SoundHeldForFullscreen()) return false;\n",
        b"            // lets a module fall back to its bubble, and the companion's own hold keeps that bubble for later.\n",
        "a module sound, a notification chime and a companion animation sound each ask the sound rule",
    ),
    (
        "fullscreen-per-monitor: a companion's animation sound skips the sound rule",
        STARTUP,
        b"                if (a != null && d != null && d.GetPetSoundsEnabled() && d.IsPetSoundEnabled(petTypeId) &&\n"
        b"                    !SoundHeldForFullscreen())\n",
        b"                if (a != null && d != null && d.GetPetSoundsEnabled() && d.IsPetSoundEnabled(petTypeId))\n",
        "a module sound, a notification chime and a companion animation sound each ask the sound rule",
    ),
    (
        "fullscreen-per-monitor: the notification preview the user pressed asks the sound rule",
        STARTUP,
        b"            return NotificationSound.Play(Program.MyData, audioOutput, AudioOutput.EngineOwner);\n",
        b"            if (SoundHeldForFullscreen()) return NotificationOutcome.Played;\n"
        b"            return NotificationSound.Play(Program.MyData, audioOutput, AudioOutput.EngineOwner);\n",
        "WITNESS the two sounds the user presses for answer the press",
    ),
    # The host's per-companion answer: from the marker alone, or for a companion that is not live.
    (
        "fullscreen-per-monitor: the host answers a module from the TopMost marker, not the speech hold",
        COMPANION_HOST_CS,
        b"            try { return _startUp != null && _startUp.IsLivePet(p.Pet) && p.Pet.IsStoodDownForFullscreen; }\n",
        b"            try { return _startUp != null && _startUp.IsLivePet(p.Pet) && p.Pet.IsFullscreenBlocked; }\n",
        "the host answers ICompanionStandDown from the companion's own stand-down",
    ),
    (
        "fullscreen-per-monitor: the host answers for a companion that is not live",
        COMPANION_HOST_CS,
        b"            try { return _startUp != null && _startUp.IsLivePet(p.Pet) && p.Pet.IsStoodDownForFullscreen; }\n",
        b"            try { return _startUp != null && p.Pet.IsStoodDownForFullscreen; }\n",
        "the host answers ICompanionStandDown from the companion's own stand-down",
    ),
    # AI Brain's re-pointed guard check: the drop stops asking the graphics-card guard (it had no case before).
    (
        "fullscreen-per-monitor: the drop stops asking the graphics-card guard",
        AIBRAIN_MODULE,
        b"            if (GpuGuardBlocks()) return false;\n",
        b"",
        "a fullscreen app both blocks a model load and releases one already held",
    ),
    # ---- lane feature/cli-model-effort ----
    # Round 3: AI Brain's Status card names the model its last remark ran on from that remark's own response, never the
    # runner's last answer, and the WITNESS's read stays where it is.
    (
        "cli-model-effort: round 3: a remark is recorded without the model its response ran on",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"                r != null ? r.AnsweredOn : null);\n",
        b"                null);\n",
        "AI Brain's Status card records each remark with the model its own response ran on",
    ),
    (
        "cli-model-effort: round 3: a remark is recorded with the runner's last answer",
        os.path.join(REPO, "modules", "AiBrain", "AiBrainModule.cs"),
        b"                r != null ? r.AnsweredOn : null);\n",
        b"                r != null ? r.AnsweredOn : null);\n"
        b"            string lastAnswered = _cli == null ? null : _cli.LastAnswered(CodingAgentKind.Claude).Model;\n",
        "AI Brain's Status card records each remark with the model its own response ran on",
    ),
    # The model-call levers (aibrain 1.5.0, remembrance 2.3.0): written to this process, by a second writer in the
    # runner, or by a module, or the one writer or its caller moved where the check cannot see it.
    (
        "cli-model-effort: ApplyModelCallEnvironment is not where the lever check looks",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"        internal static void ApplyModelCallEnvironment(IDictionary<string, string> environment)\n",
        b"        internal static void ApplyTheModelCallEnvironment(IDictionary<string, string> environment)\n",
        "ApplyModelCallEnvironment and AskAsync could be sliced out for the model-call levers",
    ),
    (
        "cli-model-effort: CLAUDE_CODE_EFFORT_LEVEL is taken off the app's own process",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'            environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");\n',
        b'            environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");\n'
        b'            Environment.SetEnvironmentVariable("CLAUDE_CODE_EFFORT_LEVEL", null);\n',
        "the model-call levers are written on a Claude Code child in ApplyModelCallEnvironment alone",
    ),
    (
        "cli-model-effort: a second writer puts the title lever on every child",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";\n',
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";\n'
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_TERMINAL_TITLE"] = "1";\n',
        "the model-call levers are written on a Claude Code child in ApplyModelCallEnvironment alone",
    ),
    (
        "cli-model-effort: AI Brain sets the effort lever for the whole app",
        os.path.join(REPO, "modules", "AiBrain", "engine", "CodingAgentBackend.cs"),
        b'            _effort = effort ?? "";\n',
        b'            _effort = effort ?? "";\n'
        b'            Environment.SetEnvironmentVariable("CLAUDE_CODE_EFFORT_LEVEL", _effort);\n',
        "the model-call levers are written on a Claude Code child in ApplyModelCallEnvironment alone",
    ),
    # Each clause alone: a process-wide write from the self-check (neither the runner nor a module), and a module that
    # names a lever without writing it anywhere yet (Remembrance, so both module folders are shown to be scanned).
    (
        "cli-model-effort: the self-check sets the effort lever for the whole app",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCliSelfCheck.cs"),
        b"                CodingAgentCli.ApplyModelCallEnvironment(environment);\n",
        b"                CodingAgentCli.ApplyModelCallEnvironment(environment);\n"
        b'                Environment.SetEnvironmentVariable("CLAUDE_CODE_EFFORT_LEVEL", "xhigh");\n',
        "the model-call levers are written on a Claude Code child in ApplyModelCallEnvironment alone",
    ),
    (
        "cli-model-effort: Remembrance names a lever of its own",
        os.path.join(REPO, "modules", "Remembrance", "CliSummary.cs"),
        b'        internal const string CodexEffortKey = "cliCodexEffort";\n',
        b'        internal const string CodexEffortKey = "cliCodexEffort";\n'
        b'        internal const string EffortLever = "CLAUDE_CODE_EFFORT_LEVEL";\n',
        "the model-call levers are written on a Claude Code child in ApplyModelCallEnvironment alone",
    ),
    (
        "cli-model-effort: the advisor lever is set on the app's own process instead",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'            environment["CLAUDE_CODE_DISABLE_ADVISOR_TOOL"] = "1";\n',
        b'            Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_ADVISOR_TOOL", "1");\n',
        "WITNESS a Claude Code model call's child gets the advisor and title levers",
    ),
    (
        "cli-model-effort: the levers are applied away from the call's start info",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                if (request.Agent == CodingAgentKind.Claude) ApplyModelCallEnvironment(startInfo.Environment);\n",
        b"                if (request.Agent == CodingAgentKind.Claude) ApplyModelCallEnvironment(new Dictionary<string, string>());\n",
        "WITNESS a Claude Code model call's child gets the advisor and title levers",
    ),
    # The review's F1 (2026-10-09): the levers also go into each model call's --settings env block, built in
    # ClaudeModelCallSettings; the slice, the writer's arguments, and a second writer outside it.
    # Match each guard's early unique prefix: PowerShell wraps these long failure labels before
    # their settings clauses, so matching those clauses misclassified the correct guard as WRONG.
    (
        "cli-model-effort: review: ClaudeModelCallSettings is not where the lever check looks",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"        internal static string ClaudeModelCallSettings(string effort)\n",
        b"        internal static string TheClaudeModelCallSettings(string effort)\n",
        "ApplyModelCallEnvironment and AskAsync could be sliced",
    ),
    (
        "cli-model-effort: review: the --settings env block loses the effort lever",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                    ["CLAUDE_CODE_EFFORT_LEVEL"] = effort,\n',
        b"",
        "WITNESS a Claude Code model call's child gets the advisor and title levers",
    ),
    (
        "cli-model-effort: review: a second --settings writer names the effort lever",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                args.Add(settings);\n",
        b"                args.Add(settings);\n"
        b'                args.Add(new JsonObject { ["CLAUDE_CODE_EFFORT_LEVEL"] = "xhigh" }.ToJsonString());\n',
        "and into its --settings in ClaudeModelCallSettings alone",
    ),
    # ---- lane feature/cli-home-files ----
    # The refused levers (aibrain 1.5.1, remembrance 2.3.1): each added where a lane might put it, on the command line, on
    # the child's environment, in the --settings, or in a module, and the allowed levers taken away for the WITNESS. Named
    # "cli-home-files:" so one --only runs the lane.
    # Re-pointed by lane feature/cli-runner-aibrain (same intent: no unconditional --setting-sources): the flag left the
    # refused list for the owner's opt-in, and an unconditional one is now a second site beside the opt-in's.
    (
        "cli-home-files: Claude Code is started with --setting-sources",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                args.Add("--strict-mcp-config");\n',
        b'                args.Add("--strict-mcp-config");\n'
        b'                args.Add("--setting-sources");\n'
        b'                args.Add("");\n',
        "cli-runner-aibrain: --setting-sources is in BuildArguments' Claude Code branch alone",
    ),
    (
        "cli-home-files: Claude Code is started in safe mode",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                args.Add("--disable-slash-commands");\n',
        b'                args.Add("--disable-slash-commands");\n'
        b'                args.Add("--safe-mode");\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: Claude Code is started bare",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                args.Add("-p");\n',
        b'                args.Add("-p");\n'
        b'                args.Add("--bare");\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: a Claude Code child drops the managed instructions too",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";\n',
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";\n'
        b'                startInfo.Environment["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1";\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: a Claude Code child gets a private config folder",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                ApplyClaudeToken(startInfo.Environment, claudeToken);\n',
        b'                startInfo.Environment["CLAUDE_CONFIG_DIR"] = workingDirectory;\n'
        b'                ApplyClaudeToken(startInfo.Environment, claudeToken);\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: the model-call levers gain safe mode",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'            environment["CLAUDE_CODE_DISABLE_TERMINAL_TITLE"] = "1";\n',
        b'            environment["CLAUDE_CODE_DISABLE_TERMINAL_TITLE"] = "1";\n'
        b'            environment["CLAUDE_CODE_SAFE_MODE"] = "1";\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: the model-call levers turn the CLI's nonessential traffic off",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'            environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");\n',
        b'            environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");\n'
        b'            environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: the model-call levers set the CLI's telemetry",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'            environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");\n',
        b'            environment.Remove("CLAUDE_CODE_EFFORT_LEVEL");\n'
        b'            environment["CLAUDE_CODE_ENABLE_TELEMETRY"] = "0";\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: the --settings narrows hooks with a managed-only key",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                ["disableAllHooks"] = true,\n',
        b'                ["disableAllHooks"] = true,\n'
        b'                ["allowManagedHooksOnly"] = true,\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: the --settings turns the synced plugins off",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                ["disableClaudeAiConnectors"] = true,\n',
        b'                ["disableClaudeAiConnectors"] = true,\n'
        b'                ["syncClaudeAiPlugins"] = false,\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: the --settings carries a plugin list",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                ["disableClaudeAiConnectors"] = true,\n',
        b'                ["disableClaudeAiConnectors"] = true,\n'
        b'                ["enabledPlugins"] = new JsonObject(),\n',
        "cli-home-files: no refused lever",
    ),
    # A module of its own: AI Brain's backend and Remembrance's summary route, so both module folders are shown scanned.
    (
        "cli-home-files: AI Brain turns the CLI's metrics export off",
        os.path.join(REPO, "modules", "AiBrain", "engine", "CodingAgentBackend.cs"),
        b'            _effort = effort ?? "";\n',
        b'            _effort = effort ?? "";\n'
        b'            Environment.SetEnvironmentVariable("OTEL_METRICS_EXPORTER", "none");\n',
        "cli-home-files: no refused lever",
    ),
    (
        "cli-home-files: Remembrance names the CLI's telemetry switch",
        os.path.join(REPO, "modules", "Remembrance", "CliSummary.cs"),
        b'        internal const string CodexEffortKey = "cliCodexEffort";\n',
        b'        internal const string CodexEffortKey = "cliCodexEffort";\n'
        b'        internal const string QuietTelemetry = "DISABLE_TELEMETRY";\n',
        "cli-home-files: no refused lever",
    ),
    # The WITNESS: an allowed lever gone, and the slice it reads moved.
    (
        "cli-home-files: the AGENTS.md exclusion is gone",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'"**/CLAUDE.local.md", "**/AGENTS.md",\n',
        b'"**/CLAUDE.local.md",\n',
        "WITNESS cli-home-files: a Claude Code model call's --settings excludes all five",
    ),
    (
        "cli-home-files: the user's hooks run again",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                ["disableAllHooks"] = true,\n',
        b"",
        "WITNESS cli-home-files: a Claude Code model call's --settings excludes all five",
    ),
    (
        "cli-home-files: the connector fetch is back",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                ["disableClaudeAiConnectors"] = true,\n',
        b"",
        "WITNESS cli-home-files: a Claude Code model call's --settings excludes all five",
    ),
    (
        "cli-home-files: the MCP lockout is gone",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                args.Add("--strict-mcp-config");\n',
        b"",
        "WITNESS cli-home-files: a Claude Code model call's --settings excludes all five",
    ),
    (
        "cli-home-files: BuildArguments is not where the check looks",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"        internal static List<string> BuildArguments(",
        b"        internal static List<string> BuildTheArguments(",
        "cli-home-files: ClaudeModelCallSettings, BuildArguments and both modules were sliced",
    ),

    # ---- lane feature/codex-config-refusal ----
    # aibrain 1.5.6: the invariant over AskAboutScreenAsync's last failure, re-pointed to the answer's brief, which for a
    # setting Codex refused names it on the Status card. Back to the class's brief, the card would say only "failed".
    (
        "codex-config-refusal: AI Brain's Status card goes back to the class's brief, without the refused setting",
        os.path.join(REPO, "modules", "AiBrain", "engine", "AiBrain.cs"),
        b"                    ? DesktopAICompanion.CodingAgent.CodingAgentCliText.Brief(cliFailure.Answer)\n",
        b"                    ? DesktopAICompanion.CodingAgent.CodingAgentCliText.Brief(cliFailure.Answer.Outcome)\n",
        "AI Brain's last failure, which the Status card shows, is a class or a category",
    ),

    # ---- lane feature/blinkingled-resume ----
    # The no-real-input opt-out's two script rules (blinkingled 1.0.7, the owner's "Skip on agent runs"): the module
    # self-test runner accepts a real-input SKIPPED line only when its own run asked for it and grades every other
    # SKIPPED line as a SKIP, and the gate lists what was not run ahead of its verdict. Fragments are the labels' opening
    # words, inside the column where powershell.exe wraps a thrown message. Named "blinkingled-resume:" for one --only.
    (
        "blinkingled-resume: the runner accepts a real-input skip whether or not the run asked",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"        elseif ($r.RealInputSkips.Count -gt 0 -and -not $noRealInputRequested) {",
        b"        elseif ($r.RealInputSkips.Count -gt 0 -and $false) {",
        "blinkingled-resume: Test-ModuleSelfTests.ps1 accepts a real-input",
    ),
    (
        "blinkingled-resume: the runner reads any run as one that asked for no real input",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"$noRealInputRequested = (",
        b"$noRealInputRequested = $true -or (",
        "blinkingled-resume: Test-ModuleSelfTests.ps1 accepts a real-input",
    ),
    (
        "blinkingled-resume: the runner lets every other SKIPPED line through",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"SKIP(PED)?:' -and $_ -cnotmatch $realInputSkipPattern",
        b"SKIP:' -and $_ -cnotmatch $realInputSkipPattern",
        "blinkingled-resume: Test-ModuleSelfTests.ps1 accepts a real-input",
    ),
    (
        "blinkingled-resume: the gate stops collecting the runner's not-run lines",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"            if ($runnerLine -like 'SELFTEST-NOT-RUN:*') { $notRunByRequest.Add($runnerLine.Substring('SELFTEST-NOT-RUN: '.Length)) }\n",
        b"",
        "blinkingled-resume: the gate collects the runner's not-run lines",
    ),
    (
        "blinkingled-resume: the gate's summary no longer lists what was not run",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b'        foreach ($notRun in $notRunByRequest) { Write-Host "  - $notRun" -ForegroundColor Yellow }\n',
        b"",
        "blinkingled-resume: the gate collects the runner's not-run lines",
    ),
    (
        "blinkingled-resume: the gate lists what was not run only after GATE FAILED",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b'        foreach ($notRun in $notRunByRequest) { Write-Host "  - $notRun" -ForegroundColor Yellow }\n'
        b'    }\n'
        b'    if ($failures.Count -gt 0) {\n'
        b'        Write-Host "GATE FAILED:" -ForegroundColor Red\n',
        b'    }\n'
        b'    if ($failures.Count -gt 0) {\n'
        b'        Write-Host "GATE FAILED:" -ForegroundColor Red\n'
        b'        foreach ($notRun in $notRunByRequest) { Write-Host "  - $notRun" -ForegroundColor Yellow }\n',
        "blinkingled-resume: the gate collects the runner's not-run lines",
    ),
    (
        "blinkingled-resume: the gate's not-run notice never shows",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"    if ($noRealInputThisRun -or $notRunByRequest.Count -gt 0) {",
        b"    if ($false) {",
        "blinkingled-resume: the gate collects the runner's not-run lines",
    ),
    # The second fix round (2026-10-14). The first invariant above had no case of its own: the runner's accepted pattern
    # changes. Then the engine's one SendInput call, which withholds first in a self-test process with the variable at 1,
    # and which no self-test can see changed without the very press it prevents; and the gate's header and the runner's
    # one "no real input was sent", which only a measurement may produce.
    (
        "blinkingled-resume: the runner's accepted real-input pattern changes",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"$realInputSkipPattern = '^\\s*(\\[[^\\]]*\\]\\s*)?SKIPPED: real input disabled by DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1;'",
        b"$realInputSkipPattern = '^\\s*(\\[[^\\]]*\\]\\s*)?SKIPPED: real input disabled by DESKTOP_AI_COMPANION_NO_REAL_INPUT=1;'",
        "blinkingled-resume: the module self-test runner and the gate",
    ),
    (
        "blinkingled-resume: the engine's real sender counts the press before it asks whether to withhold",
        os.path.join(REPO, "modules", "BlinkingLed", "engine", "ScrollLockBlinker.cs"),
        b"            if (RealInputWithheld)\n"
        b"            {\n"
        b"                WithheldKeypressCount++;",
        b"            RealKeypressCount++;\n"
        b"            if (RealInputWithheld)\n"
        b"            {\n"
        b"                WithheldKeypressCount++;",
        "blinkingled-resume: the engine's one SendInput call is",
    ),
    (
        "blinkingled-resume: the engine's withhold check falls through to SendInput",
        os.path.join(REPO, "modules", "BlinkingLed", "engine", "ScrollLockBlinker.cs"),
        b"                return false;\n"
        b"            }\n"
        b"            RealKeypressCount++;",
        b"                if (win32Error == 0) return false;\n"
        b"            }\n"
        b"            RealKeypressCount++;",
        "blinkingled-resume: the engine's one SendInput call is",
    ),
    (
        "blinkingled-resume: a second SendInput call bypasses the withhold check",
        os.path.join(REPO, "modules", "BlinkingLed", "engine", "ScrollLockBlinker.cs"),
        b"        internal void BlinkOnce()\n"
        b"        {\n",
        b"        internal void BlinkOnce()\n"
        b"        {\n"
        b"            SendInput(0, new INPUT[0], 0);\n",
        "blinkingled-resume: the engine's one SendInput call is",
    ),
    (
        "blinkingled-resume: the gate's header says nothing was pressed again",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"'NOT RUN, BY REQUEST (DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1: real input withheld by request):'",
        b"'NOT RUN, BY REQUEST (DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1: no real input was sent):'",
        "blinkingled-resume: the gate's header says real input",
    ),
    (
        "blinkingled-resume: the gate stops collecting the runner's measured lines",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"            if ($runnerLine -like 'SELFTEST-NO-REAL-INPUT:*') { $noRealInputMeasured.Add($runnerLine.Substring('SELFTEST-NO-REAL-INPUT: '.Length)) }\n",
        b"",
        "blinkingled-resume: the gate's header says real input",
    ),
    (
        "blinkingled-resume: the runner says no real input was sent without measuring it",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"    if (Get-RealInputProblem $Id $r) { return $null }\n",
        b"",
        "blinkingled-resume: Test-ModuleSelfTests.ps1 says 'no real",
    ),
    (
        "blinkingled-resume: the runner says no real input was sent beside its OK line too",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"                $notRunNote += '; measured: it sent no real input'",
        b"                $notRunNote += '; no real input was sent'",
        "blinkingled-resume: Test-ModuleSelfTests.ps1 says 'no real",
    ),
    # The final round (2026-10-14). The positive control beside the engine's order had no case: the sender renamed, so the
    # method body the invariants read would be empty. Then the runner's two output lines: SELFTEST-NOT-RUN: names every
    # skipped check, and a run with the variable not 1 says REAL INPUT before the first module runs, by condition and order.
    (
        "blinkingled-resume: the engine's real sender is renamed, so the invariants beside it would read nothing",
        os.path.join(REPO, "modules", "BlinkingLed", "engine", "ScrollLockBlinker.cs"),
        b"        private static bool SendScrollLockKeypress(out int win32Error)",
        b"        private static bool SendRealKeypress(out int win32Error)",
        "blinkingled-resume: the engine's real sender was located",
    ),
    (
        "blinkingled-resume: the runner's not-run line names only the first skipped check again",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"\"because $noRealInputVariable=1 -- \" + ($notRunChecks -join ' / '))",
        b"\"because $noRealInputVariable=1 -- \" + $notRunChecks[0])",
        "blinkingled-resume: Test-ModuleSelfTests.ps1's SELFTEST-NOT-RUN",
    ),
    (
        "blinkingled-resume: the runner says nothing before a run that presses",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"if (-not $noRealInputRequested -and $Covered -contains 'blinkingled') {\n"
        b"    Write-Host \"REAL INPUT:",
        b"if ($false) {\n"
        b"    Write-Host \"REAL INPUT:",
        "blinkingled-resume: Test-ModuleSelfTests.ps1 prints its REAL INPUT",
    ),
    (
        "blinkingled-resume: the runner says REAL INPUT only once a module has run",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"if (-not $noRealInputRequested -and $Covered -contains 'blinkingled') {\n"
        b"    Write-Host \"REAL INPUT: DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT is not 1, so blinkingled's self-test makes one pair of real Scroll Lock presses\"\n"
        b"}\n"
        b"\n"
        b"$problems = @()\n"
        b"try {\n"
        b"    foreach ($id in $Covered) {\n",
        b"$problems = @()\n"
        b"try {\n"
        b"    foreach ($id in $Covered) {\n"
        b"if (-not $noRealInputRequested -and $Covered -contains 'blinkingled') {\n"
        b"    Write-Host \"REAL INPUT: DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT is not 1, so blinkingled's self-test makes one pair of real Scroll Lock presses\"\n"
        b"}\n",
        "blinkingled-resume: Test-ModuleSelfTests.ps1 prints its REAL INPUT",
    ),

    # ---- lane feature/stale-pet-xml ----
    # App 1.5.1: the default companion runs its own file rather than an older copy of it saved in settings.json (BACKLOG
    # N-stale-pet-xml-01). The wiring --hardening-selftest cannot reach: the StartUp constructor's resolve, fallback, log
    # and persist, the two callers' declarations, ReloadPetType's answer for the default and the pane's sentence for it.
    # Fragments are the labels' opening words, inside the column where powershell.exe wraps a thrown message. Named
    # "stale-pet-xml:" for one --only.
    (
        "stale-pet-xml: the launch stages a resolved companion that may be absent",
        STARTUP,
        b"            bool staged = candidate != null && TryStageRuntime(candidate, activeFactor, out xml, out animations, out error);\n",
        b"            bool staged = TryStageRuntime(candidate, activeFactor, out xml, out animations, out error);\n",
        "stale-pet-xml: the StartUp constructor was located",
    ),
    (
        "stale-pet-xml: the launch runs the settings copy again, as through 1.5.0",
        STARTUP,
        b"            string candidate = choice.Xml;\n",
        b"            string candidate = Program.MyData.GetXml();\n",
        "stale-pet-xml: the default companion is resolved",
    ),
    (
        "stale-pet-xml: the launch resolves the default companion without the copy's marker",
        STARTUP,
        b"                Program.InitialXmlOverride, activeId, Program.MyData.GetXml(), Program.MyData.GetXmlSource(),\n",
        b"                Program.InitialXmlOverride, activeId, Program.MyData.GetXml(), \"\",\n",
        "stale-pet-xml: the default companion is resolved",
    ),
    (
        "stale-pet-xml: a rejected companion file goes straight to the built-in",
        STARTUP,
        b"                candidate = choice.Fallback;\n",
        b"",
        "stale-pet-xml: a rejected companion file falls back",
    ),
    (
        "stale-pet-xml: the settings copy run after a rejected file is written back",
        STARTUP,
        b"                persistCandidate = false;\n",
        b"",
        "stale-pet-xml: a rejected companion file falls back",
    ),
    (
        "stale-pet-xml: the launch no longer says where the default companion came from",
        STARTUP,
        b"                : ActiveCompanionSource.Describe(choice, activeId, persisted, keptAt));\n",
        b"                : \"\");\n",
        "stale-pet-xml: a rejected companion file falls back",
    ),
    (
        "stale-pet-xml: a hand-loaded default is never known as one after a launch",
        STARTUP,
        b"            activeSlotIsCustom = !fellBackToBuiltIn && ActiveCompanionSource.IsCustomMarker(candidateSource);\n",
        b"            activeSlotIsCustom = false;\n",
        "stale-pet-xml: a rejected companion file falls back",
    ),
    # The re-pointed F305 persist, which had no case: the launch's write without the marker it resolved. Re-pointed
    # again in the fix round, where the write goes through ActiveCompanionSource.Commit handed the store's SetXml.
    (
        "stale-pet-xml: the launch persists the copy without its source marker",
        STARTUP,
        b"                persisted = ActiveCompanionSource.Commit(choice, activeId, Program.MyData.SetXml, AppPaths.DataRoot,\n",
        b"                persisted = ActiveCompanionSource.Commit(choice, activeId, (x, s) => Program.MyData.SetXml(x, \"\"), AppPaths.DataRoot,\n",
        "a rejected configured pet leaves the built-in keyed",
    ),
    # ---- fix round (review of 73e8cc3): the launch line after the write, and the side copy in the data folder ----
    (
        "stale-pet-xml: the launch logs its source before the write it reports",
        STARTUP,
        b"            string keptAt = null;\n",
        b"            string keptAt = null;\n"
        b"            AddDebugInfo(DEBUG_TYPE.info, ActiveCompanionSource.Describe(choice, activeId, true, null));\n",
        "stale-pet-xml: a rejected companion file falls back",
    ),
    (
        "stale-pet-xml: the launch line reports a replacement the write did not make",
        STARTUP,
        b"                : ActiveCompanionSource.Describe(choice, activeId, persisted, keptAt));\n",
        b"                : ActiveCompanionSource.Describe(choice, activeId, true, keptAt));\n",
        "stale-pet-xml: a rejected companion file falls back",
    ),
    (
        "stale-pet-xml: the launch keeps a replaced copy outside the data folder",
        STARTUP,
        b"                persisted = ActiveCompanionSource.Commit(choice, activeId, Program.MyData.SetXml, AppPaths.DataRoot,\n",
        b"                persisted = ActiveCompanionSource.Commit(choice, activeId, Program.MyData.SetXml, Path.GetTempPath(),\n",
        "stale-pet-xml: a rejected companion file falls back",
    ),
    (
        "stale-pet-xml: Use declares a hand-loaded XML",
        OPTIONS_CONTROLLER,
        b"            bool ok = _runtime.LoadNewXMLFromString(xml, true);\n",
        b"            bool ok = _runtime.LoadNewXMLFromString(xml, false);\n",
        "stale-pet-xml: Use declares a copy of the companion",
    ),
    (
        "stale-pet-xml: a drop declares a copy of the companion file",
        FORMPET,
        b"                if (!Program.Mainthread.LoadNewXMLFromString(candidate, false))\n",
        b"                if (!Program.Mainthread.LoadNewXMLFromString(candidate, true))\n",
        "stale-pet-xml: Use declares a copy of the companion",
    ),
    (
        "stale-pet-xml: LoadNewXMLFromString saves the copy without its declaration",
        STARTUP,
        b"                if (!Program.MyData.TrySetPetAssets(strXml, \"\", \"\", newSource))\n",
        b"                if (!Program.MyData.TrySetPetAssets(strXml, \"\", \"\", \"\"))\n",
        "stale-pet-xml: Use declares a copy of the companion",
    ),
    (
        "stale-pet-xml: LoadNewXMLFromString's rollback keeps the new declaration",
        STARTUP,
        b"                        oldPersistedSource);\n",
        b"                        \"\");\n",
        "stale-pet-xml: Use declares a copy of the companion",
    ),
    (
        "stale-pet-xml: a reload of the default's added copies answers Reloaded again",
        STARTUP,
        b"            return targetIsDefault ? CompanionReloadOutcome.NeedsRestart : CompanionReloadOutcome.Reloaded;\n",
        b"            return CompanionReloadOutcome.Reloaded;\n",
        "stale-pet-xml: a reload of the default companion",
    ),
    (
        "stale-pet-xml: a hand-loaded default is answered as the companion file's",
        STARTUP,
        b"            bool targetIsDefault = !activeSlotIsCustom &&\n",
        b"            bool targetIsDefault = true &&\n",
        "stale-pet-xml: a reload of the default companion",
    ),
    (
        "stale-pet-xml: the pane says only 'restart' after reloading the added copies",
        PETSPANE,
        b"                        if (reloaded > 0)\n",
        b"                        if (reloaded > 0 && reloaded < 0)\n",
        "stale-pet-xml: the pane says which copies",
    ),
    (
        "stale-pet-xml: a companion added by id is staged from the settings copy",
        STARTUP,
        b"            if (!read(id, out xmlText, out error))\n",
        b"            xmlText = Program.MyData.GetXml(); error = null;\n"
        b"            if (string.IsNullOrEmpty(xmlText))\n",
        "stale-pet-xml: a companion added by id",
    ),
    # lane feature/tray-questions (app 1.6.0): each wiring guarantee of questions by the clock, broken the way it would
    # break. "tray-questions:" for one --only. Source only, like every case here.
    (
        "tray-questions: RecordingHost grows ITrayQuestions, changing every module's payload",
        RECORDING_HOST_CS,
        b"    public class RecordingHost : IHost\n",
        b"    public class RecordingHost : IHost, DesktopAICompanion.Modules.ITrayQuestions\n",
        "tray-questions: ITrayQuestions is its own interface",
    ),
    # Re-pointed by burndown/w10-host-1 (N-audit-1106-248): the option lives in TrayQuestionRules.NewAnswer now.
    (
        "tray-questions: the answer's continuations run inline in the host",
        TRAY_QUESTIONS_CS,
        b"            return new TaskCompletionSource<TrayAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);\n",
        b"            return new TaskCompletionSource<TrayAnswer>(TaskCreationOptions.None);\n",
        "tray-questions: AskAsync copies and validates the question",
    ),
    (
        "tray-questions: the shown line logs the question's text",
        TRAY_QUESTIONS_CS,
        b'            _log(e.ModuleId, "[question] shown key=" + e.Key + " #" + e.Seq);\n',
        b'            _log(e.ModuleId, "[question] shown key=" + e.Key + " #" + e.Seq + " text=" + e.Text);\n',
        "tray-questions: no [question] log statement reads",
    ),
    (
        "tray-questions: the card activates when shown",
        TRAY_CARD_CS,
        b"                ShowActivated = false,\n",
        b"                ShowActivated = true,\n",
        "tray-questions: the card is shown without activation",
    ),
    (
        "tray-questions: the card is not excluded from screen capture",
        TRAY_CARD_CS,
        b"                CaptureExcluded = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);\n",
        b"                CaptureExcluded = SetWindowDisplayAffinity(hwnd, 0);\n",
        "tray-questions: the card is shown without activation",
    ),
    (
        "tray-questions: the card's buttons lose their screen-reader names",
        TRAY_CARD_CS,
        b"                AutomationProperties.SetName(button, c.Label);\n",
        b"\n",
        "tray-questions: each card button is named",
    ),
    (
        "tray-questions: questions are cancelled after the modules shut down",
        STARTUP,
        b"            DisposeQuestions();\n            if (Host != null) Host.RaiseShutdown();\n",
        b"            if (Host != null) Host.RaiseShutdown();\n            DisposeQuestions();\n",
        "tray-questions: StartUp.Dispose cancels every question",
    ),
    (
        "tray-questions: the hold reads the first monitor, not the tray's",
        TRAY_ANCHOR_CS,
        b"                int index = TrayAnchor.ScreenIndexOf(TrayAnchor.Read().Monitor);\n",
        b"                int index = 0;\n",
        "tray-questions: a card is held for the shell's",
    ),
    (
        "tray-questions: the icon's re-add promotes under the current tooltip",
        PROCESS_ICON_CS,
        b"                    TrayPromotion.PromoteOnce(Application.ExecutablePath, TrayDisplayName);\n                    if (questionWaiting)",
        b"                    TrayPromotion.PromoteOnce(Application.ExecutablePath, icon.Text);\n                    if (questionWaiting)",
        "tray-questions: the icon's re-add",
    ),
    (
        "tray-questions: the heads-up preference is dropped on save",
        APP_SETTINGS_CS,
        b"                target.QuestionHeadsUp = current.QuestionHeadsUp;\n",
        b"                target.QuestionHeadsUp = baseline == null ? target.QuestionHeadsUp : baseline.QuestionHeadsUp;\n",
        "tray-questions: QuestionHeadsUp is cloned and merged",
    ),
    (
        "w2-hostrt-a: Settings swallows exceptions dispatched by its modal loop",
        OPTIONS_SHELL,
        b"            try { window.ShowDialog(); }\n",
        b"            try { window.ShowDialog(); }\n            catch (Exception) { }\n",
        "w2-hostrt-a: OptionsWindow catches construction failures",
    ),
    # Host runtime review. These mutations are graded only by the source-invariant script.
    (
        "w2-hostrt-a: a notification setup calls Settings outside the audited entrypoints",
        PROCESS_ICON_CS,
        b"                if (onClicked != null)\n",
        b"                if (onClicked == null) DesktopAICompanion.Wpf.OptionsShell.Open();\n                if (onClicked != null)\n",
        "w2-hostrt-a: every production Settings and About call has an audited UI entry",
    ),
    (
        "w2-hostrt-a: the tray Settings callback catches modal dispatch exceptions",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"DesktopAICompanion.Wpf.OptionsShell.Open();",
        b"try { DesktopAICompanion.Wpf.OptionsShell.Open(); } catch (Exception) { }",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from tray Settings",
    ),
    (
        "w2-hostrt-a: the tray About callback catches modal dispatch exceptions",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"DesktopAICompanion.Wpf.OptionsShell.OpenAbout(author, title, version, info);",
        b"try { DesktopAICompanion.Wpf.OptionsShell.OpenAbout(author, title, version, info); } catch (Exception) { }",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from tray About",
    ),
    (
        "w2-hostrt-a: the restart timer callback catches modal dispatch exceptions",
        PROGRAM,
        b"DesktopAICompanion.Wpf.OptionsShell.Open(paneToOpen);",
        b"try { DesktopAICompanion.Wpf.OptionsShell.Open(paneToOpen); } catch (Exception) { }",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from restart timer",
    ),
    (
        "w2-hostrt-a: the companion updates callback catches modal dispatch exceptions",
        STARTUP,
        b"DesktopAICompanion.Wpf.OptionsShell.Open(\"Companions\");",
        b"try { DesktopAICompanion.Wpf.OptionsShell.Open(\"Companions\"); } catch (Exception) { }",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from companion updates",
    ),
    (
        "w2-hostrt-a: the module updates callback catches modal dispatch exceptions",
        STARTUP,
        b"DesktopAICompanion.Wpf.OptionsShell.Open(\"Modules\");",
        b"try { DesktopAICompanion.Wpf.OptionsShell.Open(\"Modules\"); } catch (Exception) { }",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from module updates",
    ),
    (
        "w2-hostrt-a: the notification click callback catches modal dispatch exceptions",
        PROCESS_ICON_CS,
        b"                        onClicked();",
        b"                        try { onClicked(); } catch (Exception) { }",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from notification click",
    ),
    (
        "host integration 456: ShowBalloon discards the notification click callback",
        PROCESS_ICON_CS,
        b"=> RequestBalloon(title, text, onClicked, false, null);",
        b"=> RequestBalloon(title, text, null, false, null);",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from notification click",
    ),
    (
        "host integration 456: Submit discards the notification click callback",
        PROCESS_ICON_CS,
        b"if (!sendBalloon(title, text, onClicked) || onSubmitted == null) return;",
        b"if (!sendBalloon(title, text, null) || onSubmitted == null) return;",
        "w2-hostrt-a: modal callback propagates dispatch exceptions from notification click",
    ),
    (
        "host integration 456: the public tray constructor leaves the native balloon sink unbound",
        PROCESS_ICON_CS,
        b"sendBalloon = SendNativeBalloon;",
        b"sendBalloon = null;",
        "startup routes a fallback notice through the tray and flushes it after icon assignment",
    ),
    (
        "w2-hostrt-a: About swallows exceptions dispatched by its modal loop",
        OPTIONS_SHELL,
        b"            finally { if (ReferenceEquals(_openAbout, window)) _openAbout = null; }",
        b"            catch (Exception) { }\n            finally { if (ReferenceEquals(_openAbout, window)) _openAbout = null; }",
        "w2-hostrt-a: AboutWindow catches construction failures and releases modal ownership without swallowing dispatch exceptions",
    ),
    (
        "w2-hostrt-a: a settings construction failure escapes the modal entrypoint",
        OPTIONS_SHELL,
        b"                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, \"WPF settings window failed: \" + ex.Message);\n                return;",
        b"                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, \"WPF settings window failed: \" + ex.Message);\n                throw;",
        "w2-hostrt-a: OptionsWindow catches construction failures and releases modal ownership without swallowing dispatch exceptions",
    ),
    (
        "w2-hostrt-a: a About construction failure escapes the modal entrypoint",
        OPTIONS_SHELL,
        b"                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, \"WPF About window failed: \" + ex.Message);\n                return;",
        b"                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, \"WPF About window failed: \" + ex.Message);\n                throw;",
        "w2-hostrt-a: AboutWindow catches construction failures and releases modal ownership without swallowing dispatch exceptions",
    ),
    (
        "w2-hostrt-a: an existing Settings window drops its activation diagnostic",
        OPTIONS_SHELL,
        b"StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, \"Could not activate or redirect the open Settings window: \" + ex.Message);",
        b"System.Diagnostics.Debug.WriteLine(ex.Message);",
        "w2-hostrt-a: Settings logs local redirect failures and lets the discard question and confirmed redirect propagate",
    ),
    (
        "w2-hostrt-a: R4 Settings catches exceptions from a confirmed pane switch",
        OPTIONS_SHELL,
        b"if (choice == System.Windows.MessageBoxResult.Yes) window.ShowPane(paneTitle, true);",
        b"if (choice == System.Windows.MessageBoxResult.Yes) { try { window.ShowPane(paneTitle, true); } catch (Exception) { } }",
        "w2-hostrt-a: Settings logs local redirect failures and lets the discard question and confirmed redirect propagate",
    ),
    (
        "w2-hostrt-a: R3 Settings catches exceptions from the redirect question",
        OPTIONS_SHELL,
        b"                RedirectOpenWindow(_openWindow, initialPaneTitle);",
        b"                try { RedirectOpenWindow(_openWindow, initialPaneTitle); } catch (Exception) { }",
        "w2-hostrt-a: Settings logs local redirect failures and lets the discard question and confirmed redirect propagate",
    ),
    (
        "w2-hostrt-a: R3 RenderTick drops the speech fullscreen transition",
        FORMPET,
        b"                if (_speech != null && !_speech.IsDisposed) _speech.SetFullscreenSuppressed(blocked);\n",
        b"",
        "w2-hostrt-a: RenderTick applies the changed fullscreen state to speech before replaying a deferred remark",
    ),
    (
        "w2-hostrt-a: R3 the built-in sound action ignores a refused save",
        OPTIONS_SHELL,
        b"if (!saved || !string.IsNullOrEmpty(data.GetNotificationSoundPath()))",
        b"if (!string.IsNullOrEmpty(data.GetNotificationSoundPath()))",
        "w2-hostrt-a: the built-in sound action reports a refused save even if its readback is already empty",
    ),
    (
        "w2-hostrt-a: R3 the notification sound choice ignores a refused save",
        OPTIONS_SHELL,
        b"if (!persisted || !string.Equals(saved, (path ?? \"\").Trim(), StringComparison.OrdinalIgnoreCase))",
        b"if (!string.Equals(saved, (path ?? \"\").Trim(), StringComparison.OrdinalIgnoreCase))",
        "w2-hostrt-a: the notification sound choice reports a refused save even when its normalized path matches",
    ),
    (
        "w2-hostrt-a: R3 the per-pet sound link ignores a refused save",
        os.path.join(REPO, "src", "Portable", "Wpf", "CompanionsPaneControl.cs"),
        b"_status.Text = !saved || stored != wanted",
        b"_status.Text = stored != wanted",
        "w2-hostrt-a: the per-pet sound link reports refusal even when the stored toggle matches",
    ),
    (
        "w2-hostrt-a: R3 the monitor selector ignores a refused save",
        os.path.join(REPO, "src", "Portable", "Wpf", "CompanionsPaneControl.cs"),
        b"if (!saved || storedChoice != choice)",
        b"if (storedChoice != choice)",
        "w2-hostrt-a: the monitor selector reports refusal even when the stored monitor matches",
    ),
    (
        "w2-hostrt-a: R3 UsePet conceals refusal to roll back its active choice",
        OPTIONS_CONTROLLER,
        b"            if (!ok && data != null && !data.SetActivePetId(previousId))\n                return OpResult.Fail(\"Couldn't apply the companion or restore the previous active companion choice.\");",
        b"            if (!ok && data != null) data.SetActivePetId(previousId);",
        "w2-hostrt-a: UsePet distinguishes a refused rollback of the previous active companion",
    ),
    (
        "w2-hostrt-a: R3 Preferences Apply commits after a refused setter",
        OPTIONS_SHELL,
        b"if (ok) ok &= batch.Commit();",
        b"ok &= batch.Commit();",
        "w2-hostrt-a: Preferences Apply commits only when every setter succeeded",
    ),
    (
        "w2-hostrt-a: CheckTopWindow checks only the first handle",
        FORMPET,
        b"return DesktopWindows.IsSurfaceCovered(hwndWindow, NextWindow, CoversSurface);",
        b"IntPtr first = NextWindow(IntPtr.Zero);\n                return first != IntPtr.Zero && first != hwndWindow && CoversSurface(first);",
        "w2-hostrt-a: CheckTopWindow uses the bounded surface walk with its coverage predicate",
    ),
    (
        "w2-hostrt-a: the surface helper examines just one handle",
        os.path.join(REPO, "src", "dotNet", "DesktopWindows.cs"),
        b"visited < MaximumSurfaceWalkHandles; visited++",
        b"visited < 1; visited++",
        "w2-hostrt-a: the surface scan examines up to 4096 handles and stops at the surface or an occluder",
    ),
    (
        "w2-hostrt-a: surface exhaustion repeats its warning",
        os.path.join(REPO, "src", "dotNet", "DesktopWindows.cs"),
        b"Exchange(ref _surfaceWalkLimitReported, 1)",
        b"Exchange(ref _surfaceWalkLimitReported, 0)",
        "w2-hostrt-a: surface walk exhaustion logs one warning and leaves the pet on its surface",
    ),
    (
        "w2-hostrt-a: fullscreen entry skips dismissing visible speech",
        os.path.join(REPO, "src", "dotNet", "FormSpeech.cs"),
        b"DismissForFullscreen(suppressed, Visible, DismissSpeech);",
        b"DismissForFullscreen(suppressed, false, DismissSpeech);",
        "w2-hostrt-a: changing fullscreen suppression dismisses visible speech before changing its z-order",
    ),
    (
        "w2-hostrt-a: dismissal leaves the type timer running",
        os.path.join(REPO, "src", "dotNet", "FormSpeech.cs"),
        b"            _typeTimer.Stop();\n            _dismissTimer.Stop();\n            _dismissed = true;",
        b"            _dismissTimer.Stop();\n            _dismissed = true;",
        "w2-hostrt-a: dismissing speech stops both timers and marks the bubble dismissed before hiding it",
    ),
    (
        "w2-hostrt-a: dismissal leaves the dwell timer running",
        os.path.join(REPO, "src", "dotNet", "FormSpeech.cs"),
        b"            _dismissTimer.Stop();\n            _dismissed = true;",
        b"            _dismissed = true;",
        "w2-hostrt-a: dismissing speech stops both timers and marks the bubble dismissed before hiding it",
    ),
    (
        "w2-hostrt-a: the blocked-monitor scan leaves speech unsuppressed before hiding or moving",
        FORMPET,
        b"                _speech.SetFullscreenSuppressed(true);",
        b"                _speech.SetFullscreenSuppressed(false);",
        "w2-hostrt-a: a blocked monitor suppresses speech before the pet relocates or hides",
    ),
    (
        "w2-hostrt-a: Play leaves a respawning pet's bubble unsuppressed",
        FORMPET,
        b"if (spawningOntoBlockedMonitor) _speech?.SetFullscreenSuppressed(true);",
        b"if (spawningOntoBlockedMonitor) _speech?.SetFullscreenSuppressed(false);",
        "w2-hostrt-a: Play suppresses existing speech when spawning onto a blocked monitor",
    ),
    (
        "w2-hostrt-a: R5 the observed pet merge forces every current key",
        APP_SETTINGS_CS,
        b"e => new CompanionCountEntry { Id = e.Id, Count = e.Count });",
        b'e => new CompanionCountEntry { Id = e.Id, Count = e.Count }, '
        b'new HashSet<string>(IndexByKey(current.Pets, e => (e.Id ?? "").ToUpperInvariant()).Keys, StringComparer.Ordinal));',
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: Pets",
    ),
    (
        "w2-hostrt-a: R5 the observed pet mix compares the persisted target with the baseline",
        APP_SETTINGS_CS,
        b"if (all || !AppSettingsDocument.PetMixEquals(current.Pets, baseline.Pets))",
        b"if (all || !AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets))",
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: Pets",
    ),
    (
        "w2-hostrt-a: R5 the observed pet merge reads write intent when selecting the replacement",
        APP_SETTINGS_CS,
        b"target.Pets = all || AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets)",
        b"target.Pets = all || Wrote(nameof(current.Pets)) || AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets)",
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: Pets",
    ),
    (
        "w2-hostrt-a: R6 the observed pet merge reads type-qualified Pets write intent",
        APP_SETTINGS_CS,
        b"target.Pets = all || AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets)",
        b"target.Pets = all || Wrote(nameof(AppSettingsDocument.Pets)) || AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets)",
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: Pets",
    ),
    (
        "w2-hostrt-a: R6 the observed pet merge reads literal Pets write intent",
        APP_SETTINGS_CS,
        b"target.Pets = all || AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets)",
        b'target.Pets = all || Wrote("Pets") || AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets)',
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: Pets",
    ),
    (
        "w2-hostrt-a: a settings merge reads another field's write intent",
        APP_SETTINGS_CS,
        b"Wrote(nameof(current.SpeechDurationSeconds)) || current.SpeechDurationSeconds != baseline.SpeechDurationSeconds",
        b"Wrote(nameof(current.SpeechEnabled)) || current.SpeechDurationSeconds != baseline.SpeechDurationSeconds",
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: SpeechDurationSeconds",
    ),
    (
        "w2-hostrt-a: a settings setter marks another field's intent",
        LOCALDATA_CS,
        b"return Update(writes => writes.AddFields(nameof(AppSettingsDocument.SpeechDurationSeconds)),",
        b"return Update(writes => writes.AddFields(nameof(AppSettingsDocument.SpeechEnabled)),",
        "w2-hostrt-a: settings setters mark the fields their apply writes. Mismatches: SetSpeechDuration",
    ),
    (
        "host integration 455: the active-pet merge drops explicit write intent",
        APP_SETTINGS_CS,
        b"if (activePetChanged || Wrote(nameof(current.ActivePetId)))",
        b"if (activePetChanged)",
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: ActivePetId",
    ),
    (
        "host integration 455: changing the local active pet keeps its previous notice causes",
        LOCALDATA_CS,
        b"_settings.ActivePetId = value;\n                    _settings.StartupNoticeCauses = null;",
        b"_settings.ActivePetId = value;",
        "w2-hostrt-a: settings setters mark the fields their apply writes. Mismatches: SetActivePetId",
    ),
    (
        "host integration 455: the durable merge clears notice causes on a same-pet reassertion",
        APP_SETTINGS_CS,
        b"if (activePetChanged || !string.Equals(target.ActivePetId, current.ActivePetId, StringComparison.OrdinalIgnoreCase))\n"
        b"                    target.StartupNoticeCauses = null;",
        b"target.StartupNoticeCauses = null;",
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: ActivePetId",
    ),
    (
        "host integration 455: the durable notice reset ignores the persisted pet identity",
        APP_SETTINGS_CS,
        b"if (activePetChanged || !string.Equals(target.ActivePetId, current.ActivePetId, StringComparison.OrdinalIgnoreCase))",
        b"if (activePetChanged)",
        "w2-hostrt-a: settings merge checks write intent for its assigned field. Mismatches: ActivePetId",
    ),
    (
        "w2-hostrt-a: a successful write-through fails to retire its matching intent",
        LOCALDATA_CS,
        b"                        _batchWrites.Except(writes);\n",
        b"",
        "w2-hostrt-a: a successful write-through retires its matching batch field intent and a refusal preserves it",
    ),
    (
        "w2-hostrt-a: R3 lifecycle persistence submits the cached mix instead of the current screen",
        STARTUP,
        b"if (!Program.MyData.PersistObservedPetMix(OnScreenMix()))",
        b"if (!Program.MyData.PersistObservedPetMix(Program.MyData.GetPetMix()))",
        "w2-hostrt-a: lifecycle persistence submits the observed screen mix and reports a refused save",
    ),
    (
        "w2-hostrt-a: the tray speech selection discards the save result",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"child.Click += delegate { SavePetSpeech(data => data.SetTriggerSpeechModule(key, chosen)); };",
        b"child.Click += delegate { if (Program.MyData != null) Program.MyData.SetTriggerSpeechModule(key, chosen); };",
        "w2-hostrt-a: the tray speech choice passes the setter result to its status handler",
    ),
    (
        "w2-hostrt-a: a refused tray speech save is reported as a success",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"if (data != null && save(data)) return null;",
        b"if (data != null) { save(data); return null; }",
        "w2-hostrt-a: a refused tray speech save reports the existing diagnostic",
    ),
    (
        "w2-hostrt-a: the tray reset discards its batch commit result",
        os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
        b"return data.SetTriggerSpeechModule(\"\", \"\") && batch.Commit();",
        b"if (!data.SetTriggerSpeechModule(\"\", \"\")) return false; batch.Commit(); return true;",
        "w2-hostrt-a: resetting tray speech reports any refused setting or commit",
    ),
    (
        "w2-hostrt-a: a refused egg arrival reapply is announced as successful",
        PETSPANE,
        b"bool stored = Program.MyData.GetArriveAsEgg(addId);\n                if (!saved || stored != wanted)",
        b"bool stored = Program.MyData.GetArriveAsEgg(addId);\n                if (stored != wanted)",
        "w2-hostrt-a: a refused egg arrival save restores the stored checkbox before success",
    ),
    (
        "w2-hostrt-a: a refused type switch reapply is announced as successful",
        PETSPANE,
        b"bool stored = Shimeji.TickTypeSwitches.IsOn(Shimeji.LocalDataSwitchStore.Instance, addId, r);\n                    if (!saved || stored != wanted)",
        b"bool stored = Shimeji.TickTypeSwitches.IsOn(Shimeji.LocalDataSwitchStore.Instance, addId, r);\n                    if (stored != wanted)",
        "w2-hostrt-a: a refused type switch save restores the stored checkbox before success",
    ),
    (
        "w2-hostrt-a: the size control ignores a refused save",
        PETSPANE,
        b"storeTookIt = saved && storedPercent == pendingPercent;",
        b"storeTookIt = storedPercent == pendingPercent;",
        "a failed size write moves the thumb back to the stored size",
    ),
    (
        "w2-hostrt-a: Preferences Reset commits a partially refused batch",
        OPTIONS_SHELL,
        b"if (!ready || !batch.Commit())",
        b"if (!batch.Commit())",
        "the reset is one committed batch whose failure is reported instead of a rebuilt pane over unmoved values",
    ),
    # ---- lane feature/host-runtime ----
    # The call sites that hand the lane's tested pure rules their argument. Names carry "host-runtime:".
    (
        "host-runtime: the weekly module check asks FindUpdates with a fixed host version",
        STARTUP,
        # Re-pointed by lane 1201-pfhost (F-A38 rework): the call also counts unreadable modules.
        # Re-pointed by marathon-1201 lane w2-hostmods: the call also hands in the staged filter (F-C08).
        b"                    catalog, modules, Application.ProductVersion, needsNewerApp, out unreadableModules,\n",
        b"                    catalog, modules, \"999.0.0\", needsNewerApp, out unreadableModules,\n",
        "host-runtime: the weekly module check asks FindUpdates with the running host version",
    ),
    (
        "host-runtime: the fullscreen enumeration offers no extended style",
        os.path.join(REPO, "src", "dotNet", "FullscreenScan.cs"),
        b"                    return decider.Offer(hWnd, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), ExtendedStyle(hWnd), IsFramedMaximised(hWnd));\n",
        b"                    return decider.Offer(hWnd, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), 0, IsFramedMaximised(hWnd));\n",
        "host-runtime: the fullscreen enumeration offers each window",
    ),
    (
        "host-runtime: the default speaker chooses with nobody in view",
        STARTUP,
        b"            return ChooseSpeaker(PersistentPets(), IsInView, pet =>\n",
        b"            return ChooseSpeaker(PersistentPets(), pet => false, pet =>\n",
        "host-runtime: the default speaker and the drop subject choose",
    ),
    (
        "host-runtime: the drop subject round-robins over hidden companions",
        STARTUP,
        b"            eligible = InViewOrAll(eligible, IsInView);\n",
        b"",
        "host-runtime: the default speaker and the drop subject choose",
    ),

    # ---- lane feature/test-infra ----
    # The module-window soak's wiring (BACKLOG N-release-150-01) and the module self-test runner's per-module limit
    # (N-release-150-02), each broken the way it would break. Source only, like every case here; the judge's own
    # arithmetic is graded by tests/mutate-selftest-guards.py's WINDOWSOAK-JUDGE cases. "test-infra:" for one --only.
    (
        "test-infra: the window soak's GDI bound moves",
        os.path.join(REPO, "tests", "DesktopAICompanion.WindowSoak", "Program.cs"),
        b"            internal long MaximumGdiGrowth = 16;\n",
        b"            internal long MaximumGdiGrowth = 24;\n",
        "WITNESS test-infra: the window soak still judges handles, GDI and USER",
    ),
    (
        "test-infra: the window soak judges the last segment's private bytes again, beside the judge",
        os.path.join(REPO, "tests", "DesktopAICompanion.WindowSoak", "Program.cs"),
        b"                        after.User - previous.User <= options.MaximumUserGrowth);\n                }\n",
        b"                        after.User - previous.User <= options.MaximumUserGrowth);\n"
        b"                    ok &= Check(sb, \"private bytes settled across the last segment\",\n"
        b"                        after.PrivateBytes - previous.PrivateBytes <= options.MaximumPrivateByteSlope);\n"
        b"                }\n",
        "test-infra: the window soak judges private bytes once",
    ),
    (
        "test-infra: the window soak's private-bytes verdict is not folded into its result",
        os.path.join(REPO, "tests", "DesktopAICompanion.WindowSoak", "Program.cs"),
        b"            ok &= Check(sb, privateVerdict.Text, privateVerdict.Passed);\n",
        b"            Check(sb, privateVerdict.Text, privateVerdict.Passed);\n",
        "test-infra: the window soak judges private bytes once",
    ),
    (
        "test-infra: the window soak no longer proves its judge before the first window",
        os.path.join(REPO, "tests", "DesktopAICompanion.WindowSoak", "Program.cs"),
        b"            bool ok = PrivateBytesJudge.SelfTest(sb);\n",
        b"            bool ok = true;\n",
        "test-infra: the window soak judges private bytes once",
    ),
    (
        "test-infra: the shared module self-test limit moves",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"    [int]$TimeoutSeconds = 180,\n",
        b"    [int]$TimeoutSeconds = 240,\n",
        "WITNESS test-infra: the module self-test runner was read",
    ),
    (
        "test-infra: fortunes is back on the shared module self-test limit",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"$ModuleTimeoutSeconds = @{ 'fortunes' = 300 }\n",
        b"$ModuleTimeoutSeconds = @{}\n",
        "test-infra: Test-ModuleSelfTests.ps1 gives fortunes",
    ),
    (
        "test-infra: a second module gets its own self-test limit",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"$ModuleTimeoutSeconds = @{ 'fortunes' = 300 }\n",
        b"$ModuleTimeoutSeconds = @{ 'fortunes' = 300; 'agentflow' = 300 }\n",
        "test-infra: Test-ModuleSelfTests.ps1 gives fortunes",
    ),
    (
        "test-infra: a module self-test waits for the shared limit again",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b' -Flag "--module-selftest=$Id" -TimeoutSeconds $limit -StartOptions ',
        b' -Flag "--module-selftest=$Id" -TimeoutSeconds $TimeoutSeconds -StartOptions ',
        "test-infra: Test-ModuleSelfTests.ps1 gives fortunes",
    ),
    (
        "test-infra: an unbounded wait precedes the desktop mutex budget",
        os.path.join(REPO, "tests", "SelfTestDesktopResource.ps1"),
        b"                Enter-SelfTestDesktopMutex $mutex $TimeoutSeconds ([ref]$owned)\n",
        b"                [void]$mutex.WaitOne()\n                Enter-SelfTestDesktopMutex $mutex $TimeoutSeconds ([ref]$owned)\n",
        "test-infra: the bounded desktop mutex wait precedes launch",
    ),
    (
        "test-infra: a child wait precedes its execution budget",
        os.path.join(REPO, "tests", "SelfTestDesktopResource.ps1"),
        b"            $exited = $process.WaitForExit($TimeoutSeconds * 1000)\n",
        b"            [void]$process.WaitForExit(-1)\n            $exited = $process.WaitForExit($TimeoutSeconds * 1000)\n",
        "test-infra: the bounded desktop mutex wait precedes launch",
    ),
    (
        "test-infra: a module's own self-test limit can undercut the caller's",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b"    if ($ModuleTimeoutSeconds.ContainsKey($Id)) { return [Math]::Max([int]$ModuleTimeoutSeconds[$Id], $TimeoutSeconds) }\n",
        b"    if ($ModuleTimeoutSeconds.ContainsKey($Id)) { return [int]$ModuleTimeoutSeconds[$Id] }\n",
        "test-infra: Test-ModuleSelfTests.ps1 gives fortunes",
    ),
    (
        "test-infra: a module self-test TIMEOUT stops naming the module and its limit",
        os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
        b'"$Id did not exit within its ${limit}s limit ($whose)"',
        b'"did not exit in ${TimeoutSeconds}s"',
        "test-infra: a module self-test TIMEOUT names",
    ),
    # ---- lane feature/cli-runner-aibrain ----
    # BACKLOG N-cli-home-files-01, the owner's opt-in: --setting-sources is allowed in BuildArguments' Claude Code branch
    # alone, once, behind CliRequest.LeaveOutOwnClaudeSettings. The flag sent whatever the switch, the flag gone from behind
    # it, a module naming it, and the slice moved (the WITNESS that the check reads a real body). Named
    # "cli-runner-aibrain:" for one --only.
    (
        "cli-runner-aibrain: --setting-sources is sent whatever the switch",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                if (request.LeaveOutOwnClaudeSettings)\n",
        b"                if (request.Agent == CodingAgentKind.Claude)\n",
        "cli-runner-aibrain: --setting-sources is in BuildArguments' Claude Code branch alone",
    ),
    (
        "cli-runner-aibrain: --setting-sources is gone from behind the switch",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'                    args.Add("--setting-sources");\n                    args.Add("");\n',
        b"",
        "cli-runner-aibrain: --setting-sources is in BuildArguments' Claude Code branch alone",
    ),
    (
        "cli-runner-aibrain: AI Brain names --setting-sources itself",
        os.path.join(REPO, "modules", "AiBrain", "engine", "CodingAgentBackend.cs"),
        b'            _effort = effort ?? "";\n',
        b'            _effort = effort ?? "";\n'
        b'            string isolate = "--setting-sources";\n',
        "cli-runner-aibrain: --setting-sources is in BuildArguments' Claude Code branch alone",
    ),
    (
        "cli-runner-aibrain: the Claude Code branch is not where the check looks",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b'            if (request.Agent == CodingAgentKind.Claude)\n            {\n                args.Add("-p");\n',
        b'            if (CodingAgentKind.Claude == request.Agent)\n            {\n                args.Add("-p");\n',
        "cli-runner-aibrain: BuildArguments and its Claude Code branch were sliced",
    ),
    # ---- lane feature/abi-pane-actions ----
    # ICatalogListing (app 1.7.0) wired like ITrayQuestions: on RecordingHost, which would change every module's payload;
    # off the host; and onto IHost, which would do both. "abi-pane-actions:" for one --only.
    (
        "abi-pane-actions: RecordingHost grows ICatalogListing, changing every module's payload",
        RECORDING_HOST_CS,
        b"    public class RecordingHost : IHost\n",
        b"    public class RecordingHost : IHost, DesktopAICompanion.Modules.ICatalogListing\n",
        "abi-pane-actions: ICatalogListing is its own interface",
    ),
    (
        "abi-pane-actions: the host stops implementing ICatalogListing",
        COMPANION_HOST_CS,
        # Re-pointed by lane feature/host-abi-180: IHostCredentials now follows ICatalogListing on the class line.
        b"    internal sealed partial class CompanionHost : IHost, ICompanionStandDown, ITrayQuestions, ICatalogListing, IHostCredentials, IPaneCatalogActions\n",
        b"    internal sealed partial class CompanionHost : IHost, ICompanionStandDown, ITrayQuestions, IHostCredentials, IPaneCatalogActions\n",
        "abi-pane-actions: ICatalogListing is its own interface",
    ),
    (
        "abi-pane-actions: FetchCatalogListingAsync moves onto IHost",
        os.path.join(REPO, "src", "DesktopAICompanion.Contracts", "PluginApi.cs"),
        b"        System.Threading.Tasks.Task<byte[]> DownloadCatalogItemAsync(string kind, string id);\n",
        b"        System.Threading.Tasks.Task<byte[]> DownloadCatalogItemAsync(string kind, string id);\n"
        b"        System.Threading.Tasks.Task<CatalogListing> FetchCatalogListingAsync(string kind);\n",
        "abi-pane-actions: ICatalogListing is its own interface",
    ),
    # ---- lane feature/host-fixes ----
    # N-host-catalog-02: the limits each production download passes, swapped one site at a time, and the catalog fetch
    # going round its entry with the asset limits. "host-fixes:" for one --only.
    (
        "host-fixes: the catalog download entry hands DownloadBytesAsync the asset limits",
        os.path.join(REPO, "src", "dotNet", "SecureDownload.cs"),
        b"            return DownloadBytesAsync(uri, maximumBytes, CatalogLimits, null, proxySignIn, ct);\n",
        b"            return DownloadBytesAsync(uri, maximumBytes, AssetLimits, null, proxySignIn, ct);\n",
        "host-fixes: the catalog fetch goes through the entry that hands DownloadBytesAsync CatalogLimits",
    ),
    (
        "host-fixes: a catalog asset download is handed the catalog's limits",
        os.path.join(REPO, "src", "dotNet", "RemoteCatalog.cs"),
        b"                uri, maximumBytes, SecureDownload.AssetLimits, transport, proxySignIn, cancellationToken).ConfigureAwait(false);\n",
        b"                uri, maximumBytes, SecureDownload.CatalogLimits, transport, proxySignIn, cancellationToken).ConfigureAwait(false);\n",
        "host-fixes: a catalog asset download hands DownloadBytesAsync AssetLimits",
    ),
    (
        "host-fixes: the catalog fetch goes round its entry with the asset limits",
        os.path.join(REPO, "src", "dotNet", "RemoteCatalog.cs"),
        b"                    uri, MaximumCatalogBytes, proxySignIn, cancellationToken).ConfigureAwait(false);\n",
        b"                    uri, MaximumCatalogBytes, SecureDownload.AssetLimits, null, proxySignIn, cancellationToken).ConfigureAwait(false);\n",
        "host-fixes: the catalog fetch goes through the entry that hands DownloadBytesAsync CatalogLimits",
    ),
    # N-cli-model-effort-16: the two shapes --hardening-selftest cannot run or cannot see. The bubble's policy change
    # goes through Form.TopMost's activating setter again (a runtime run of that would activate a window), and
    # ShowSpeech shows a remark without the raise the per-remark TopMost = true used to give it.
    (
        "host-fixes: the speech bubble sets Form.TopMost again",
        os.path.join(REPO, "src", "dotNet", "FormSpeech.cs"),
        b"            _fullscreenSuppressed = suppressed;\n",
        b"            _fullscreenSuppressed = suppressed;\n"
        b"            TopMost = !suppressed;\n",
        "host-fixes: the speech bubble never sets Form.TopMost",
    ),
    (
        "host-fixes: ShowSpeech shows a remark without raising it",
        os.path.join(REPO, "src", "dotNet", "FormSpeech.cs"),
        b"            RaiseForShow();\n"
        b"            if (!Visible) Show();\n",
        b"            if (!Visible) Show();\n",
        # Short: Windows PowerShell wraps the thrown label at the console width, and a fragment across the wrap never matches.
        "host-fixes: the speech bubble changes z-order only when its policy changes",
    ),
    # ---- lane feature/host-abi-180 ----
    # The shared Claude Code sign-in (IHostCredentials, host 1.8.0; BACKLOG N-cli-token-02). Each case is a shape the
    # invariants hold the store and the runner to: the interface on RecordingHost or off the host, the disk touched before
    # the gate, the grant read before the declaration, a change announced inside the lock, the old token deleted before the
    # import is answered, the token sent from the module's own file, and the token put on this process (the widened scan).
    # "abi180:" for one --only.
    (
        "abi180: RecordingHost grows IHostCredentials, changing every module's payload",
        RECORDING_HOST_CS,
        b"    public class RecordingHost : IHost\n",
        b"    public class RecordingHost : IHost, DesktopAICompanion.Modules.IHostCredentials\n",
        "abi180: IHostCredentials is its own interface",
    ),
    (
        "abi180: the host stops implementing IHostCredentials",
        COMPANION_HOST_CS,
        b"    internal sealed partial class CompanionHost : IHost, ICompanionStandDown, ITrayQuestions, ICatalogListing, IHostCredentials, IPaneCatalogActions\n",
        b"    internal sealed partial class CompanionHost : IHost, ICompanionStandDown, ITrayQuestions, ICatalogListing, IPaneCatalogActions\n",
        "abi180: IHostCredentials is its own interface",
    ),
    (
        "abi180: the store reads its file before the gate",
        os.path.join(REPO, "src", "dotNet", "Plugins", "HostCredentialStore.cs"),
        b"        internal HostCredentialReading Read(string moduleId, HostCredentialId credential)\n        {\n            string reason;\n",
        b"        internal HostCredentialReading Read(string moduleId, HostCredentialId credential)\n        {\n            Envelope early = ReadEnvelope();\n            string reason;\n",
        "abi180: every verb of the credential store refuses before it touches the disk",
    ),
    (
        "abi180: the store reads the grant before the declaration",
        os.path.join(REPO, "src", "dotNet", "Plugins", "HostCredentialStore.cs"),
        b"            bool declared;\n",
        # Re-pointed by the review fixes: the gate's grant read is the three-outcome one.
        b"            bool granted = IsGranted(_directory, moduleId, out readable);\n"
        b"            bool declared;\n",
        "abi180: every verb of the credential store refuses before it touches the disk",
    ),
    (
        "abi180: the store announces a save while it still holds the lock",
        os.path.join(REPO, "src", "dotNet", "Plugins", "HostCredentialStore.cs"),
        b"                outcome = import ? HostCredentialOutcome.Imported : HostCredentialOutcome.Saved;\n",
        b"                outcome = import ? HostCredentialOutcome.Imported : HostCredentialOutcome.Saved;\n"
        b"                Announce(credential, committed);\n",
        "abi180: the credential store announces a change only after its lock is released",
    ),
    (
        "abi180: the runner deletes its old token before the import is answered",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                    HostCredentialCommit import;\n",
        b"                    DeleteLocalClaudeToken(path);\n"
        b"                    HostCredentialCommit import;\n",
        "abi180: the runner deletes its old token only after the shared store answered the import",
    ),
    (
        "abi180: the runner sends the module's own token when it has a shared store",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"                        ClaudeTokenState local = ReadLocalClaudeToken(out ignored);\n",
        b"                        ClaudeTokenState local = ReadLocalClaudeToken(out token);\n",
        "abi180: a runner with a shared store never takes the token it sends from the module's own file",
    ),
    (
        "audit-race: the shared read starts the old copy's move before it reads the store again",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"            if (migrate) MigrateLocalClaudeToken();\n            HostCredentialReading reading = SharedRead();\n",
        b"            if (migrate) MigrateLocalClaudeToken();\n            else BeginMigration();\n            HostCredentialReading reading = SharedRead();\n",
        "audit-race: the pane's read starts the old copy's move only after the reading it answers from",
    ),
    (
        "abi180: the host store puts the token on this process",
        os.path.join(REPO, "src", "dotNet", "Plugins", "HostCredentialStore.cs"),
        b"            string problem = ValueProblem(value);\n",
        b"            Environment.SetEnvironmentVariable(\"CLAUDE_CODE_OAUTH_TOKEN\", value);\n"
        b"            string problem = ValueProblem(value);\n",
        "the sign-in token is put on a Claude Code child in ApplyClaudeToken alone",
    ),
    # The start question for the shared sign-in (the coordinator's finding of 2026-10-29): never asked, and a grant on an
    # answer that is not the user's press of Allow.
    (
        "abi180: the app never asks the start question",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            AskForSignInGrants();\n",
        b"",
        "abi180: the app asks the start question for the shared sign-in, after the modules load",
    ),
    (
        "abi180: the start question grants on an answer that is not a press",
        os.path.join(REPO, "src", "dotNet", "Plugins", "HostCredentialStore.cs"),
        b'            if (answer == null || answer.Outcome != TrayQuestionOutcome.Chosen) word = "unanswered";\n',
        b'            if (answer == null) word = "unanswered";\n',
        "abi180: the start question grants only behind the user's press of Allow",
    ),
    # ---- lane feature/followups ----
    # N-host-fixes-02: the pet's stand-down z-order, in the shapes --hardening-selftest cannot run. The blocked branch of
    # CheckFullScreen needs a live monitor scan, and a build that makes the activating call with a window would activate one
    # on the machine running it. Named "followups: 1029:" for one --only, as in tests/mutate-selftest-guards.py. Expected
    # fragments are short for the console wrap noted above.
    (
        "followups: 1029: host: the pet stands down through Form.TopMost again",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"            ApplyStandDownZOrder(true);\n",
        b"            if (TopMost) TopMost = false;\n",
        "followups: the pet stands down and comes back",
    ),
    (
        "followups: 1029: host: the pet comes back from a stand-down through Form.TopMost again",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"                ApplyStandDownZOrder(false);   // back to the top of the topmost band, without activating\n",
        b"                if (!TopMost) TopMost = true;\n",
        "followups: the pet stands down and comes back",
    ),
    (
        "followups: 1029: host: the pet's z-order call takes flags that can activate",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        # Re-pointed by lane feature/followups2: the call is ApplyZOrder's now, every pet z-order write's (N-followups-01).
        b"            NativeMethods.SetWindowPos(Handle, insertAfter, 0, 0, 0, 0, ZOrderFlags);\n",
        b"            NativeMethods.SetWindowPos(Handle, insertAfter, 0, 0, 0, 0, 0x0003);\n",
        "followups: the pet's one SetWindowPos passes",
    ),
    (
        "followups: 1029: host: the pet's z-order call is made on an unchanged state",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"            if (!StandDownZOrder(standDown, (DesktopWindows.ExtendedStyle(Handle) & FormSpeech.WsExTopMost) != 0, out insertAfter)) return;\n",
        b"            StandDownZOrder(standDown, (DesktopWindows.ExtendedStyle(Handle) & FormSpeech.WsExTopMost) != 0, out insertAfter);\n",
        "followups: the pet's one SetWindowPos passes",
    ),
    # ---- lane feature/followups2 ----
    # N-followups-01: the pet off Form.TopMost, in the callers --hardening-selftest cannot run (each needs a live pet). Named
    # "followups2:" for one --only, as in tests/mutate-selftest-guards.py. Expected fragments are the labels' opening words,
    # short for the console wrap noted above.
    # The per-animation case keeps the ApplyTopMost(true) call and adds the Form.TopMost write beside it. Replacing the call
    # outright also removed the one ApplyTopMost(true) in FormCompanion.cs, so the respawn WITNESS (which needs that call to
    # exist) failed first and the run scored WRONG, not FIRED: found by the host 1.8.0 whole run, 2026-10-30, after lanes
    # that each ran only their own cases.
    (
        "followups2: host: the per-animation raise writes Form.TopMost again",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"                    ApplyTopMost(true); // bring to top again on each new animation\n",
        b"                    ApplyTopMost(true); TopMost = true; // bring to top again on each new animation\n",
        "followups2: the pet never assigns Form.TopMost",
    ),
    (
        "followups2: host: the tray click writes Form.TopMost again",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                pet.ApplyTopMost(true);\n",
        b"                pet.TopMost = true;\n",
        "followups2: the pet never assigns Form.TopMost",
    ),
    (
        "followups2: host: the tray click raises a pet before its stand-down skip",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                if (pet.IsFullscreenBlocked) continue;\n",
        b"                pet.ApplyTopMost(true);\n                if (pet.IsFullscreenBlocked) continue;\n",
        "followups2: the per-animation raise and the tray click",
    ),
    (
        "followups2: host: the per-animation raise loses its stand-down guard",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"                    hwndFullscreenWindow == IntPtr.Zero &&\n",
        b"",
        "followups2: the per-animation raise and the tray click",
    ),
    # The respawn block's two re-pointed clauses (it asserts ApplyTopMost's ARGUMENT since lane feature/followups2).
    (
        "followups2: host: a respawn raises the pet over a blocked monitor again",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"            ApplyTopMost(!spawningOntoBlockedMonitor);  // new in 1.2.6; without activating (N-followups-01)\n",
        b"            ApplyTopMost(true);  // new in 1.2.6; without activating (N-followups-01)\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "followups2: host: a grab raises the pet over a blocked monitor again",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"                ApplyTopMost(hwndFullscreenWindow == IntPtr.Zero);   // Set again the topmost\n",
        b"                ApplyTopMost(true);   // Set again the topmost\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    # ---- lane feature/audit-infra ----
    # N-audit-20261029-16: the respawn block matched the RAW file, so each regression below, which keeps the old
    # line as a comment beside the new one, passed it. The two followups2 cases above replace the whole line and
    # could not see that shape. "audit-infra:" for one --only. Expected fragments are the labels' opening words.
    (
        "audit-infra: host: a grab's conditioned raise survives only as a comment",
        FORMPET,
        b"                ApplyTopMost(hwndFullscreenWindow == IntPtr.Zero);   // Set again the topmost\n",
        b"                ApplyTopMost(true); // ApplyTopMost(hwndFullscreenWindow == IntPtr.Zero);   // Set again the topmost\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a respawn's conditioned raise survives only as a comment",
        FORMPET,
        b"            ApplyTopMost(!spawningOntoBlockedMonitor);  // new in 1.2.6; without activating (N-followups-01)\n",
        b"            ApplyTopMost(true); // ApplyTopMost(!spawningOntoBlockedMonitor);  // new in 1.2.6; without activating (N-followups-01)\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a respawn's conditioned show survives only as a comment",
        FORMPET,
        b"            Visible = !spawningOntoBlockedMonitor;      // Now we can show the form\n",
        b"            Visible = true; // Visible = !spawningOntoBlockedMonitor;      // Now we can show the form\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a respawn's hidden marker survives only as a comment",
        FORMPET,
        b"            _fullscreenHidden = spawningOntoBlockedMonitor;\n",
        b"            _fullscreenHidden = false; // _fullscreenHidden = spawningOntoBlockedMonitor;\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a child's conditioned show survives only as a comment",
        FORMPET,
        b"                Visible = !childOntoBlockedMonitor;     // Now we can show this child\n",
        b"                Visible = true; // Visible = !childOntoBlockedMonitor;     // Now we can show this child\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a respawn stops asking whether its monitor is blocked",
        FORMPET,
        b"            bool spawningOntoBlockedMonitor = MonitorIsBlockedNow();\n",
        b"            bool spawningOntoBlockedMonitor = false; // MonitorIsBlockedNow();\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a child stops asking whether its monitor is blocked",
        FORMPET,
        b"                bool childOntoBlockedMonitor = MonitorIsBlockedNow();\n",
        b"                bool childOntoBlockedMonitor = false; // MonitorIsBlockedNow();\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a grab raises unconditionally after its conditioned raise",
        FORMPET,
        b"                ApplyTopMost(hwndFullscreenWindow == IntPtr.Zero);   // Set again the topmost\n",
        b"                ApplyTopMost(hwndFullscreenWindow == IntPtr.Zero);   // Set again the topmost\n                ApplyTopMost(true);\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: a respawn raises unconditionally after its conditioned raise",
        FORMPET,
        b"            ApplyTopMost(!spawningOntoBlockedMonitor);  // new in 1.2.6; without activating (N-followups-01)\n",
        b"            ApplyTopMost(!spawningOntoBlockedMonitor);  // new in 1.2.6; without activating (N-followups-01)\n            ApplyTopMost(true);\n",
        "a respawning pet, a child, or a grabbed pet cannot",
    ),
    (
        "audit-infra: host: PlayChild's signature moves, so the respawn block loses its scope",
        FORMPET,
        b"\t\tpublic void PlayChild(int aniID, TChild child)\n",
        b"\t\tpublic void PlayChild(int aniID, TChild childEntry)\n",
        "respawn: Play, PlayChild and PictureBox1_MouseDown were located",
    ),
    # ---- lane feature/shimeji-host-runtime ----
    # A module's StopSound reaches the audio output only through StopModuleOwned, which refuses the engine's owner and a
    # companion clip's (the Shimeji sound self-test pins the guard itself; this pins the one caller no self-test runs).
    (
        "shimeji-host-runtime: host: a module's stop goes to the unguarded StopOwned again",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            return a != null && a.StopModuleOwned(owner);\n",
        b"            return a != null && a.StopOwned(owner);\n",
        "shimeji-host-runtime: a module's StopSound reaches",
    ),
    # ---- lane feature/studio-packs ----
    # Companion Studio 1.3.0's pack conversion comes back onto the UI thread: the same call, made inline, with an
    # await kept so ImportPackAsync still compiles as async.
    (
        "studio-packs: the pack converts on the UI thread",
        PETSTUDIO_WINDOW,
        b"            PackConversionResult result = await Task.Run(delegate\n"
        b"            {\n"
        b"                string r;\n"
        b"                PackConversionResult converted = PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out r);\n"
        b"                refusal = r;\n"
        b"                return converted;\n"
        b"            });\n",
        b"            string r;\n"
        b"            PackConversionResult converted = PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out r);\n"
        b"            refusal = r;\n"
        b"            PackConversionResult result = await Task.FromResult(converted);\n",
        "studio-packs: the pack is listed and converted on a pool thread",
    ),
    (
        "studio-packs: the window calls ConvertPack directly, past the guard",
        PETSTUDIO_WINDOW,
        b"                PackConversionResult converted = PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out r);\n",
        b"                PackConversionResult converted = ShimejiEngine.ConvertPack(packRoot, options, out r);\n",
        "studio-packs: the pack is listed and converted on a pool thread",
    ),
    # ---- lane feature/host-pack-abi ----
    # The whole-pack preview's wiring in StartUp and CompanionHost (host 1.10.0), and Companion Studio's pack report
    # window (the review's items 1, 4 and 5): each case undoes one guard and expects its own invariant to abort the run.
    (
        "host-pack-abi: a pack preview leaves its namespace open when the spawn throws",
        os.path.join(REPO, "src", "dotNet", "StartUp.Packs.cs"),
        b"            catch { previewPacks.Close(id); registry.DropIfUnused(entry); throw; }\n",
        b"            catch { registry.DropIfUnused(entry); throw; }\n",
        "host-pack-abi: a pack preview checks the caps before it validates or stages",
    ),
    (
        "host-pack-abi: a pack preview validates and stages before it checks the caps",
        os.path.join(REPO, "src", "dotNet", "StartUp.Packs.cs"),
        b"            error = PreviewCapRefusal();\n            if (error != null) return null;\n"
        b"            Shimeji.TickPreviewPacks.Prepared pack = Shimeji.TickPreviewPacks.Prepare(memberXmlByKey, mainKey, out error);\n"
        b"            if (pack == null) return null;\n",
        b"            Shimeji.TickPreviewPacks.Prepared pack = Shimeji.TickPreviewPacks.Prepare(memberXmlByKey, mainKey, out error);\n"
        b"            if (pack == null) return null;\n"
        b"            error = PreviewCapRefusal();\n            if (error != null) return null;\n",
        "host-pack-abi: a pack preview checks the caps before it validates or stages",
    ),
    (
        "host-pack-abi: the single preview keeps its own copy of the caps",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            error = PreviewCapRefusal();\n            if (error != null) return null;\n",
        b"            if (iSheeps >= MAX_SHEEPS) { error = \"The maximum number of pets is already on screen.\"; return null; }\n",
        "host-pack-abi: a single preview and a pack preview share one statement of the pet and preview caps",
    ),
    (
        "host-pack-abi: removing a pack preview leaves its namespace open",
        os.path.join(REPO, "src", "dotNet", "StartUp.Packs.cs"),
        b"            previewPacks.Close(previewId);\n            var mine",
        b"            var mine",
        "host-pack-abi: removing a pack preview closes its namespace first",
    ),
    (
        "host-pack-abi: a closed pack preview's birth opens a window",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            if (!previewPacks.MayOpenWindow(entry)) return null;\n",
        b"",
        "host-pack-abi: a closed pack preview's pending birth gets no window",
    ),
    (
        "a0249: the tick birth allocator omits the preview cap",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            if (RefusePreviewBirth(entry, PreviewCapRefusal())) return null;\n",
        b"",
        "preview births: OpenBornTickPet refuses an over-cap preview after the entry lookup and before allocating its window",
    ),
    (
        "host-pack-abi: a pack preview's handle removes only its own window",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"            try { if (_startUp != null) _startUp.RemovePackPreview(id); }\n",
        b"            try { if (_startUp != null && pet != null) _startUp.RemovePetInstance(pet); }\n",
        "host-pack-abi: a pack preview's handle removes by namespace",
    ),
    (
        "host-pack-abi: the app's binding stages nothing for a preview",
        os.path.join(REPO, "src", "dotNet", "StartUp.Packs.cs"),
        b"            tickPacks.StagePreviewMember = (scope, key) => previewPacks.Stage(registry, scope, key, PreviewScaleFactor(),\n",
        b"            Func<string, string, CompanionTypeRegistry.Entry> unused = (scope, key) => previewPacks.Stage(registry, scope, key, PreviewScaleFactor(),\n",
        "host-pack-abi: the app's binding stages a preview's members from the preview namespaces",
    ),
    (
        "host-pack-abi: picking another pack member keeps the saved path",
        PETSTUDIO_WINDOW,
        b"            _openedPath = null;\n            _path.Text = \"Imported pack: \" + _packTitle;\n",
        b"            _path.Text = \"Imported pack: \" + _packTitle;\n",
        "host-pack-abi: picking another pack member forgets the saved path",
    ),
    (
        "host-pack-abi: a refused member leaves the previous document in the editor",
        PETSTUDIO_WINDOW,
        # Re-pointed by burndown/w3-studio-1 (N-shimeji-1106-14): the refused row's status is PackImport.RefusedMemberStatus
        # now. Same intent: the clear before it goes.
        b"                ClearPackDocument();\n                SetStatus(PackImport.RefusedMemberStatus(",
        b"                SetStatus(PackImport.RefusedMemberStatus(",
        "host-pack-abi: picking another pack member forgets the saved path",
    ),
    (
        "host-pack-abi: a pack report keeps the previous document",
        PETSTUDIO_WINDOW,
        b"            ClearPackDocument();\n            int select = -1;\n",
        b"            int select = -1;\n",
        "host-pack-abi: a pack report clears the previous document before its rows",
    ),
    (
        "host-pack-abi: a pack with no members states its error twice",
        PETSTUDIO_WINDOW,
        b"                SetStatus(PackStatusPrefix() + \"It has no members to open.\");\n",
        b"                SetStatus(PackStatusPrefix() + (result.Error ?? \"\"));\n",
        "host-pack-abi: a pack report clears the previous document before its rows",
    ),
    (
        "host-pack-abi: the withheld install's tooltip stays hidden on the disabled button",
        PETSTUDIO_WINDOW,
        b"            ToolTipService.SetShowOnDisabled(_installButton, true);\n",
        b"            ToolTipService.SetShowOnDisabled(_installButton, false);\n",
        "host-pack-abi: the withheld single install's tooltip shows on its disabled button",
    ),
    (
        "host-pack-abi: an empty pack document can still be saved",
        PETSTUDIO_WINDOW,
        # Re-pointed by burndown/w3-studio-1 (N-audit-1106-316 added the Preview button and report clears between them).
        b"            _openedPath = null;\n            _saveButton.IsEnabled = false;\n            _previewButton.IsEnabled = false;\n",
        b"            _openedPath = null;\n            _saveButton.IsEnabled = true;\n            _previewButton.IsEnabled = false;\n",
        "host-pack-abi: an empty pack document has no text, no file it came from and nothing to save",
    ),
    # ---- lane feature/shimeji-host-wav ----
    # AppTickAudio.Play hands the clip's declared format (WAV or MP3) to AudioOutput.PlayClip; no headless self-test
    # opens the live output it plays through, so the argument is pinned here.
    (
        "shimeji-host-wav: host: every tick clip goes to the output as MP3",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "TickAudio.cs"),
        b"output.PlayClip(owner, audio, wav, volume)",
        b"output.PlayClip(owner, audio, false, volume)",
        "shimeji-host-wav: a tick clip reaches the audio output with the format its document declared",
    ),
    # ---- burndown/host-1 ----
    # N-audit-1106-023: the enumeration stops telling the decider which windows are maximized framed ones, so a
    # maximized window on a monitor with no taskbar strip reads as fullscreen again (the decider's own rule is graded by
    # --fullscreen-selftest; this is the wiring no headless self-test can see).
    (
        "bd-host-1: the fullscreen enumeration offers no maximized flag",
        os.path.join(REPO, "src", "dotNet", "FullscreenScan.cs"),
        b"                    return decider.Offer(hWnd, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), ExtendedStyle(hWnd), IsFramedMaximised(hWnd));\n",
        b"                    return decider.Offer(hWnd, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), ExtendedStyle(hWnd), false);\n",
        "host-runtime: the fullscreen enumeration offers each window",
    ),
    # ---- burndown/remembrance-1 ----
    # N-audit-1106-041: whisper-cli is a free-standing child again, outliving the app for up to six hours.
    (
        "bd-remembrance-1: whisper-cli is no longer put in a kill-on-close job (N-audit-1106-041)",
        os.path.join(REPO, "modules", "Remembrance", "Transcriber.cs"),
        # Re-pointed by burndown/w3-remembrance-1: the attach goes through the AttachJob seam since N-cxr-w1-02.
        b"                using (IDisposable job = AttachJob(proc))\n",
        b"",
        # The fragment stops before the label's end: PowerShell wraps the thrown message at the console width, and the
        # whole label split across two lines and scored WRONG on the run that first tried it.
        "remembrance-1: whisper-cli is put in its kill-on-close job",
    ),
    (
        "bd-remembrance-1: the whisper job is created without kill-on-close (N-audit-1106-041)",
        os.path.join(REPO, "modules", "Remembrance", "Transcriber.cs"),
        b"                    limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;\n",
        b"                    limits.BasicLimitInformation.LimitFlags = 0;\n",
        "remembrance-1: the whisper job ends its processes when its last handle closes",
    ),
    # ---- burndown/w2-fortunes-1 ----
    # N-audit-1106-018: the embedder builds its session on ORT's defaults again, the capped options made and dropped.
    (
        "bd-w2-fortunes-1: the embedding session is built without the capped options (N-audit-1106-018)",
        os.path.join(REPO, "modules", "Fortunes", "engine", "Embedder.cs"),
        b"                        session = new InferenceSession(_modelPath, options);\n",
        b"                        session = new InferenceSession(_modelPath);\n",
        "w2-fortunes-1: the embedder builds its session with the capped options",
    ),
    # ---- burndown/w2-host-1 ----
    # N-audit-1106-028: a reload counts and removes born companions as chosen pets again, so it respawns them as chosen
    # pets and persists them into the saved mix. StartUp needs a live desktop, so the count, the removal and the
    # born-only return are pinned in source; the labels are short fragments, as the console wraps long ones.
    (
        "bd-w2-host-1: a reload counts born companions as pets to respawn",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                if (bornPets.Contains(pet)) born++;\n                else live++;\n",
        b"                live++;\n",
        "w2-host-1: a reload counts the chosen pets of the type apart",
    ),
    (
        "bd-w2-host-1: a reload's removals take born companions",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                if (pet == null || bornPets.Contains(pet)) continue;\n                CompanionTypeRegistry.Entry entry;\n                string petId",
        b"                if (pet == null) continue;\n                CompanionTypeRegistry.Entry entry;\n                string petId",
        "w2-host-1: a reload removes only chosen pets",
    ),
    (
        "bd-w2-host-1: a born-only reload goes on to the respawn and the persist",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            if (live == 0)\n            {\n                // Only born companions were up",
        b"            if (false)\n            {\n                // Only born companions were up",
        "w2-host-1: with only born companions up a reload stages",
    ),
    # N-audit-1106-029: a failed 'Use this companion' re-arms the startup spawn on top of the pets still on screen.
    (
        "bd-w2-host-1: a failed Use re-arms the startup spawn whatever happened",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                if (petsClosed)\n",
        b"                if (true)\n",
        "w2-host-1: a failed Use re-arms the startup spawn only once",
    ),
    (
        "bd-w2-host-1: Use never marks the pets closed",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                petsClosed = true;\n",
        b"",
        "w2-host-1: Use takes the spawn timer",
    ),
    # ---- burndown/w2-packaging-ci-1 ----
    # N-audit-1106-034: the release stops running the self-tests, may be excused by continue-on-error, or tests only
    # after the assets are already hashed (the step moved above the MSI, the ORDER leg, by a regex move of the step).
    (
        "bd-w2-packaging-ci-1: release.yml no longer runs the self-tests (N-audit-1106-034)",
        RELEASE_YML,
        b"          try { $output = @(& .\\tests\\Invoke-SelfTests.ps1 -ExecutablePath $exe -OutputRoot $outputRoot -UseCiInheritedEnvironment) }\n",
        b"          try { $output = @() }\n",
        "w2-packaging-ci-1: release test step runs core tests",
    ),
    (
        "bd-w2-packaging-ci-1: the release test step may fail without failing the job (N-audit-1106-034)",
        RELEASE_YML,
        # Re-pointed by lane bl/e: the step now carries id: release_tests (the marker upload). Same intent.
        b"      - name: Test the build being released\n        id: release_tests\n        shell: pwsh\n",
        b"      - name: Test the build being released\n        id: release_tests\n        continue-on-error: true\n        shell: pwsh\n",
        "w2-packaging-ci-1: release test step has no if: or continue-on-error",
    ),
    (
        "bd-w2-packaging-ci-1: the release tests run before the MSI exists (N-audit-1106-034)",
        RELEASE_YML,
        re.compile(rb"(?s)(      - name: Install WiX and build the MSI\r?\n.*?)"
                   rb"(      - name: Test the build being released\r?\n.*?)"
                   rb"(      - name: Assemble release assets and checksums)"),
        rb"\2\1\3",
        "w2-packaging-ci-1: release tests run after the MSI and the key scrub",
    ),
    # N-audit-1106-035: the setup UI's Repair override is gone (ecmus again), or sits after the stock EndDialog.
    (
        "bd-w2-packaging-ci-1: the UI Repair override publishes ecmus (N-audit-1106-035)",
        os.path.join(REPO, "installer", "DesktopAICompanion.wxs"),
        b'      <Publish Dialog="VerifyReadyDlg" Control="Repair" Event="ReinstallMode" Value="amus" Order="2"\n',
        b'      <Publish Dialog="VerifyReadyDlg" Control="Repair" Event="ReinstallMode" Value="ecmus" Order="2"\n',
        "w2-packaging-ci-1: the setup UI's Repair button publishes",
    ),
    (
        "bd-w2-packaging-ci-1: the UI Repair override is ordered after EndDialog (N-audit-1106-035)",
        os.path.join(REPO, "installer", "DesktopAICompanion.wxs"),
        b'      <Publish Dialog="VerifyReadyDlg" Control="Repair" Event="ReinstallMode" Value="amus" Order="2"\n',
        b'      <Publish Dialog="VerifyReadyDlg" Control="Repair" Event="ReinstallMode" Value="amus" Order="4"\n',
        "w2-packaging-ci-1: the setup UI's Repair button publishes",
    ),
    # N-audit-1106-263: the publish commit takes the whole index again, or commits on a re-run with nothing new.
    (
        "bd-w2-packaging-ci-1: the module publish commit drops its pathspec (N-audit-1106-263)",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        # Re-pointed at the step 11 master merge: the commit is master's Invoke-ModulePayloadCommit; same mutant.
        b"'-m', $Subject, '-m', $Body, '--') + $paths) 'git commit payload'",
        b"'-m', $Subject, '-m', $Body)) 'git commit payload'",
        "w2-packaging-ci-1: the module publish commit names its two paths",
    ),
    (
        "bd-w2-packaging-ci-1: the module publish commits with nothing staged (N-audit-1106-263)",
        os.path.join(REPO, "packaging", "New-ModulePublish.ps1"),
        # Re-pointed at the step 11 master merge: Invoke-ModulePayloadCommit's nothing-changed return; same intent.
        b"    if ($changes.Count -eq 0) { return $false }\n",
        b"    if ($false) { return $false }\n",
        "w2-packaging-ci-1: the module publish commits only when",
    ),
    # ---- burndown/w2-tests-scripts-1 ----
    (
        "F-R1: CoreTests runs the remaining groups unconditionally after the isolation check",
        os.path.join(REPO, "tests", "DesktopAICompanion.CoreTests", "Program.cs"),
        b"            if (Failures.Count == 0)\n                RunRegressionGroups();\n",
        b"            RunRegressionGroups();\n",
        "F-R1: CoreTests runs regression groups only after the isolation guard succeeds",
    ),
    # N-audit-1106-054: a CoreTests group's registration is deleted; the group still compiles and never runs, and the gate
    # read only CoreTests' exit code.
    (
        "bd-w2-tests-scripts-1: a CoreTests group is no longer registered (N-audit-1106-054)",
        os.path.join(REPO, "tests", "DesktopAICompanion.CoreTests", "Program.cs"),
        b'                Run("Kill fade arithmetic", TestKillFade);\n',
        b"",
        "w2-tests-scripts-1: every CoreTests group method is registered",
    ),
    # N-audit-1106-054: an AgentBroker check class's only call is deleted.
    (
        "bd-w2-tests-scripts-1: an AgentBroker check class is never run (N-audit-1106-054)",
        os.path.join(REPO, "tests", "AgentBroker.Network.Tests", "Program.cs"),
        b"    await MutualPairingChecks.RunAsync(a, b, Check, Refuses);\n",
        b"",
        "w2-tests-scripts-1: every AgentBroker check class is run from another file",
    ),
    # N-audit-1106-054: the default run's call is deleted while the focused --accepted-incoming-only switch still calls the
    # class, so only the call-site floor can see it. Re-pointed at the step 11 master merge: master reordered the default
    # run and added check classes, so AcceptedIncomingChecks now follows CommitTimingChecks; same intent. Re-pointed again
    # after the AgentBroker 2.1.0 release (Codex L3 review of 534ec0da): 2d477294 put PairingStoreChecks between the two,
    # so the anchor is the default pair it now sits in, at four-space indent (the focused switch's calls sit at eight), and
    # the mutant keeps PairingStoreChecks. The floor was raised to the measured count in the same change, without which
    # this mutant passed it and SURVIVED.
    (
        "bd-w2-tests-scripts-1: an AgentBroker default-run call is deleted beside its focused switch (N-audit-1106-054)",
        os.path.join(REPO, "tests", "AgentBroker.Core.Tests", "Program.cs"),
        b"    passed += PairingStoreChecks.Run(root);\n    passed += AcceptedIncomingChecks.Run(root);\n",
        b"    passed += PairingStoreChecks.Run(root);\n",
        "w2-tests-scripts-1: the AgentBroker harnesses keep at least the",
    ),
    # N-audit-1106-052: the A/B driver deletes the folder -WorkRoot names again, whatever was in it.
    (
        "bd-w2-tests-scripts-1: the A/B driver deletes -WorkRoot itself (N-audit-1106-052)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "standdown-ab.ps1"),
        b"        try { [IO.Directory]::Delete($runRoot, $true) }\n",
        b"        try { [IO.Directory]::Delete($WorkRoot, $true) }\n",
        "w2-tests-scripts-1: the A/B driver recursively deletes only its own run folder",
    ),
    # N-audit-1106-052: the leaf check that keeps the delete on this run's own standdown-ab-<guid> child is gone.
    (
        "bd-w2-tests-scripts-1: the A/B driver deletes its run folder unchecked (N-audit-1106-052)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "standdown-ab.ps1"),
        b"            (Split-Path -Leaf $runRoot) -cnotmatch '^standdown-ab-[0-9a-f]{32}$') {\n",
        b"            $false) {\n",
        "w2-tests-scripts-1: the A/B driver's run folder is a fresh standdown-ab-<guid> child",
    ),
    # N-audit-1106-351: discovery and freshness share one try again, so a discovery failure skips freshness.
    (
        "bd-w2-tests-scripts-1: the gate tries discovery and freshness together (N-audit-1106-351)",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        # Re-pointed at the step 11 master merge: master's FreshnessRules and NuGet privacy tries now stand between the
        # discovery try and the freshness try, so the mutant folds discovery into the freshness try alone; the invariant's
        # freshness pattern then fails, as before.
        b"    try { & (Join-Path $repoRoot 'packaging\\Test-ModulePublishFreshness.ps1') }\n",
        b"    try {\n"
        b"        & (Join-Path $repoRoot 'tests\\Test-ModuleSourceDiscovery.ps1')\n"
        b"        & (Join-Path $repoRoot 'packaging\\Test-ModulePublishFreshness.ps1')\n"
        b"    }\n",
        "w2-tests-scripts-1: the gate runs module discovery and publish freshness in separate tries",
    ),
    # N-audit-1106-343: the discovery-timeout checks leave their scratch tree behind again.
    (
        "bd-w2-tests-scripts-1: the discovery-timeout scratch tree is kept (N-audit-1106-343)",
        os.path.join(REPO, "tests", "Invoke-DesktopDiscoveryTimeoutChecks.ps1"),
        b"        try { [IO.Directory]::Delete($scratch, $true) }\n",
        b"        try { }\n",
        "w2-tests-scripts-1: the discovery-timeout checks delete their own",
    ),
    # N-audit-1106-354: the ! is dropped, so the bubble is drawn only when a responder ALREADY spoke the sass. The older
    # order check above (offer before '.Say(') still passes on this mutant; it runs earlier in the script and its PASS
    # line is in the mutant's output.
    (
        "bd-w2-tests-scripts-1: the poke sass bubble is no longer the fallback (N-audit-1106-354)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"if (Host == null || !Host.RaiseSpeechRequest(subject, s)) subject.Say(s);",
        b"if (Host == null || Host.RaiseSpeechRequest(subject, s)) subject.Say(s);",
        "w2-tests-scripts-1: the poke sass draws its bubble only when",
    ),
    # N-audit-1106-355: the tick worker reads the live setting through the dictionary instead of the copy. The older check
    # (no literal 'Inspect(ArgvPath') still passes on this mutant.
    (
        "bd-w2-tests-scripts-1: the AgentFlow tick worker reads the live argv path (N-audit-1106-355)",
        os.path.join(REPO, "modules", "AgentFlow", "AgentFlowModule.cs"),
        # Re-pointed by burndown/w5-agentflow-1: the tick's Inspect takes the module's port too since N-audit-1106-114.
        b"VsCodeSetup.Inspect(argvPathNow, 200, cdpPort);",
        b'VsCodeSetup.Inspect(_settings.Get(SettingArgvPath, ""), 200, cdpPort);',
        "w2-tests-scripts-1: every VsCodeSetup.Inspect call in the AgentFlow tick",
    ),
    # N-bd-tests-harness-1-01: the gate calls the mutation unit tests but no longer reads their exit code.
    (
        "bd-w2-tests-scripts-1: the gate ignores the mutation unit tests' exit code (N-bd-tests-harness-1-01)",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"            $mutationUnitExit = $LASTEXITCODE\n",
        b"            $mutationUnitExit = 0\n",
        "w2-tests-scripts-1: the gate runs run_mutation_capture_checks.py and fails on its exit code",
    ),
    # N-bd-tests-harness-1-01: a test_mutation_*.py module is left out of the runner the gate calls.
    (
        "bd-w2-tests-scripts-1: a mutation unit-test module is left out of the gate's runner (N-bd-tests-harness-1-01)",
        os.path.join(REPO, "tests", "run_mutation_capture_checks.py"),
        b'            "test_mutation_runner_restore",\n',
        b"",
        "w2-tests-scripts-1: run_mutation_capture_checks.py names every",
    ),
    # ---- burndown/w3-host-1 ----
    # N-shimeji-1106-04: the resource churn drops its tick-companion step again (the counter still counts, so the driver's
    # equal-count rule alone would not notice).
    (
        "bd-w3-host-1: the resource churn no longer runs the tick-companion step",
        PROGRAM,
        b"            string tickFailure = Shimeji.ShimejiWindowSelfTest.RunResourceChurnTickCycle(tickAudio, cycle);\n",
        b"            string tickFailure = null;\n",
        "w3-host-1: every churn cycle runs the tick-companion step",
    ),
    # N-audit-1106-226: the classic engine flips only on the exact lowercase action again.
    (
        "bd-w3-host-1: a classic flip action is matched case-sensitively",
        FORMPET,
        b'                    if (string.Equals(CurrentAnimation.Sequence.Action, "flip", StringComparison.OrdinalIgnoreCase))\n',
        b'                    if (CurrentAnimation.Sequence.Action == "flip")\n',
        "w3-host-1: a classic pet's sequence action flips in any letter case",
    ),
    # N-audit-1106-227: a rising pet takes another companion's window as a ceiling again.
    (
        "bd-w3-host-1: a rising pet hangs from another companion",
        FORMPET,
        b'                if (title == "Sheep") return true;\n                if (!NativeMethods.GetTitleBarInfo(hWnd, ref titleBarInfo)) return true;\n',
        b'                if (title == "Sheep") { }\n                else if (!NativeMethods.GetTitleBarInfo(hWnd, ref titleBarInfo)) return true;\n',
        "w3-host-1: a rising pet skips other companions' windows as ceilings",
    ),
    # N-audit-1106-224: a side grip is pinned with the clipped form's width again.
    (
        "bd-w3-host-1: a side grip is pinned with the clipped form's width",
        FORMPET,
        b"gripRect.Left, gripRect.Right, Math.Max(1, pictureBox1.Width), ins.Left, ins.Right);\n",
        b"gripRect.Left, gripRect.Right, Width, ins.Left, ins.Right);\n",
        "w3-host-1: a side window grip is pinned with the sprite's full width",
    ),
    # ---- burndown/w3-remembrance-1 ----
    # N-cxr-w1-02: the shipped attach seam takes no job at all, which the module self-test (it replaces the seam) cannot see.
    (
        "bd-w3-remembrance-1: the shipped whisper attach seam takes no job (N-cxr-w1-02)",
        os.path.join(REPO, "modules", "Remembrance", "Transcriber.cs"),
        b"        internal static Func<Process, IDisposable> AttachJob = WhisperJob.TryAttach;\n",
        b"        internal static Func<Process, IDisposable> AttachJob = p => null;\n",
        "remembrance-1: whisper-cli is put in its kill-on-close job",
    ),
    # ---- lane bl/b ----
    # Added by bl/b: the w3-studio-1 check reads the window's shownAfter delegate, and no case broke that half. The case
    # puts back the defect it exists for, the delegate answering the pack captured at the click instead of the field.
    # (Codex's third look, b3048427, took the settings and the chooser back out of the call, so it ends the call again.)
    (
        "bl/b: Install pack's question checks the captured pack against itself (N-audit-1106-047)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"                delegate { return _pack; });\n",
        b"                delegate { return pack; });\n",
        "w3-studio-1: Install pack installs the pack captured",
    ),
    # ---- burndown/w3-studio-1 ----
    # N-audit-1106-047: Install pack no longer refuses while an import holds the window.
    (
        "bd-w3-studio-1: Install pack runs while an import holds the window (N-audit-1106-047)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"            // would install (N-audit-1106-047). Refused here, before the replace question, as Open and the imports refuse.\n"
        b"            if (_importing) { SetStatus(StillConverting); return; }\n",
        b"            // would install (N-audit-1106-047). Refused here, before the replace question, as Open and the imports refuse.\n",
        "w3-studio-1: Install pack and Preview pack refuse",
    ),
    # N-audit-1106-047: Install pack hands InstallPackAsked the fields, not the pack captured at its click.
    (
        "bd-w3-studio-1: Install pack installs the field, not the pack it was clicked on (N-audit-1106-047)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"            PackInstallOutcome outcome = PackImport.InstallPackAsked(pack, title, _pets,\n",
        b"            PackInstallOutcome outcome = PackImport.InstallPackAsked(_pack, _packTitle, _pets,\n",
        "w3-studio-1: Install pack installs the pack captured",
    ),
    # N-audit-1106-317: a partial install's outcome is left to the status bar alone again.
    (
        "bd-w3-studio-1: a partial install's outcome is not kept in the pack report (N-audit-1106-317)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"            if ((outcome.Complete || outcome.FailedKey != null) && ReferenceEquals(_pack, pack))\n",
        b"            if (outcome.Complete && ReferenceEquals(_pack, pack))\n",
        "w3-studio-1: Install pack's outcome is kept in the pack",
    ),
    # N-audit-1106-316: clearing for a refused member no longer overtakes the analysis in flight.
    (
        "bd-w3-studio-1: a refused member's clear lets the analysis in flight render (N-audit-1106-316)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"            // verdict rendered over its cleared view (N-audit-1106-316).\n"
        b"            Interlocked.Increment(ref _analyzeGeneration);\n",
        b"            // verdict rendered over its cleared view (N-audit-1106-316).\n",
        "w3-studio-1: an emptied pack document drops the analysis",
    ),
    # N-audit-1106-315: Re-analyze passes an empty prefix again.
    (
        "bd-w3-studio-1: Re-analyze drops the pack prefix again (N-audit-1106-315)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"        private void Analyze() { BeginAnalyze(PackStatusPrefix()); }\n",
        b"        private void Analyze() { BeginAnalyze(\"\"); }\n",
        "w3-studio-1: Re-analyze keeps the pack prefix",
    ),
    # N-audit-1106-312: the zip import deletes the tree under the pack report and leaves its recovery offered.
    (
        "bd-w3-studio-1: the zip import leaves recovery offered over a deleted tree (N-audit-1106-312)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"                if (PackImport.LivesUnder(_packRoot, previous)) WithdrawPackRecovery();\n",
        b"",
        "w3-studio-1: Import with recovery is withdrawn before",
    ),
    # N-audit-1106-314: a window closed during detection converts its skin anyway.
    (
        "bd-w3-studio-1: a window closed during detection converts anyway (N-audit-1106-314)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioWindow.cs"),
        b"                    return found;\n"
        b"                });\n"
        b"                if (_closed) return;\n",
        b"                    return found;\n"
        b"                });\n",
        "w3-studio-1: a window closed during skin detection",
    ),
    # N-audit-1106-311: opening the studio only activates a minimized window again.
    (
        "bd-w3-studio-1: opening the studio leaves a minimized window minimized (N-audit-1106-311)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudioModule.cs"),
        b"                    if (_window.WindowState == System.Windows.WindowState.Minimized) _window.WindowState = System.Windows.WindowState.Normal;\n",
        b"",
        "w3-studio-1: opening the studio restores a minimized",
    ),
    # ---- burndown/w3-tests-core-1 ----
    # N-audit-1106-336: FormCompanion applies the monitor origin twice to a child, once by constructing it with its
    # parent's VIRTUAL position (its expressions then add the origin again through PlayChild's conversion), once by
    # converting PlayChild's local result to virtual twice. No headless test can build a FormCompanion.
    (
        "bd-w3-tests-core-1: a child is constructed with its parent's virtual position (N-audit-1106-336)",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"                                    this,\n                                    parentLocal,\n",
        b"                                    this,\n                                    parentVirtual,\n",
        "w3-tests-core-1: a child is constructed with its parent's monitor-local position",
    ),
    (
        "bd-w3-tests-core-1: PlayChild converts the child's position to virtual twice (N-audit-1106-336)",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"Point childPosition = DesktopGeometry.MonitorLocalToVirtual(\n                    new Point(childX, childY), ScreenBounds);",
        b"Point childPosition = DesktopGeometry.MonitorLocalToVirtual(DesktopGeometry.MonitorLocalToVirtual(\n                    new Point(childX, childY), ScreenBounds), ScreenBounds);",
        "w3-tests-core-1: PlayChild converts the child's local position to virtual exactly once",
    ),
    # ---- burndown/w3-tests-harness-1 ----
    (
        "bd-w3-tests-harness-1: the offline checks drop the diagnostics pattern check (N-audit-1106-344)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"    @('mutate-diagnostics.py', '--check-patterns', @('^\\S+\\s+cases\\b', '^[1-9][0-9]* cases, 0 not matching exactly once\\.$')),\n",
        b"",
        "w3-tests-harness-1: the offline script checks run every mutation-tooling check",
    ),
    (
        "bd-w3-tests-harness-1: the offline checks read no exit code from a runner self-test (N-release-180-02)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"        $childExit = $LASTEXITCODE\n",
        b"        $childExit = 0\n",
        "w3-tests-harness-1: the offline script checks run every mutation-tooling check",
    ),
    (
        "bd-w3-tests-harness-1: the offline checks never fail on a shard controller check (N-release-180-02)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"    if ($null -eq $childExit -or $childExit -ne 0) { $script:failures.Add(\"$Name (exit $childExit)\") }\n",
        b"    if ($null -eq $childExit -or $childExit -ne 0) { return }\n",
        "w3-tests-harness-1: the offline script checks run every mutation-tooling check",
    ),
    # ---- burndown/w4-contracts-1 ----
    # The WarningLevel 4 pin comes back, in the shared props file or in one src project (N-audit-1106-136).
    # "bd-w4-contracts-1:" for one --only.
    (
        "bd-w4-contracts-1: src Directory.Build.props pins WarningLevel 4 again (N-audit-1106-136)",
        os.path.join(REPO, "src", "Directory.Build.props"),
        b"    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        b"    <WarningLevel>4</WarningLevel>\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        "w4-contracts-1: no src project pins WarningLevel below the net10 default of 10",
    ),
    (
        "bd-w4-contracts-1: the Contracts project pins WarningLevel 4 (N-audit-1106-136)",
        os.path.join(REPO, "src", "DesktopAICompanion.Contracts", "DesktopAICompanion.Contracts.csproj"),
        b"    <TargetFramework>net10.0-windows</TargetFramework>\n",
        b"    <TargetFramework>net10.0-windows</TargetFramework>\n    <WarningLevel>4</WarningLevel>\n",
        "w4-contracts-1: no src project pins WarningLevel below the net10 default of 10",
    ),
    # ---- burndown/w4-converter-1 ----
    # The converter's last ffmpeg candidate goes back to the bare name CreateProcess searches the current directory for.
    # "bd-w4-converter-1:" for one --only.
    (
        "bd-w4-converter-1: FindFfmpeg starts the bare name ffmpeg again (N-audit-1106-153)",
        os.path.join(REPO, "tools", "ShimejiConvert.Engine", "Engine.cs"),
        b"            return onPath != null && ProbeFfmpeg(onPath) ? onPath : null;\n",
        b"            return ProbeFfmpeg(\"ffmpeg\") ? \"ffmpeg\" : null;\n",
        "w4-converter-1: the converter's PATH ffmpeg candidate is FfmpegOnPath's full path",
    ),
    # ---- burndown/w5-agentflow-1 ----
    # The tick's two opt-in last looks go, one at a time, or move past the sweep (N-bd-w4-agentflow-1-02).
    # "bd-w5-agentflow-1:" for one --only.
    (
        "bd-w5-agentflow-1: the tick no longer hands the pass the all-projects last look (N-bd-w4-agentflow-1-02)",
        os.path.join(REPO, "modules", "AgentFlow", "AgentFlowModule.cs"),
        b"                    pass.AllProjectsNow = StillAllProjects;\n",
        b"",
        "w5-agentflow-1: the tick hands its sweep pass the live opt-in switches before it sweeps",
    ),
    (
        "bd-w5-agentflow-1: the tick hands the pass a constant similar-commands look (N-bd-w4-agentflow-1-02)",
        os.path.join(REPO, "modules", "AgentFlow", "AgentFlowModule.cs"),
        b"                    pass.SimilarNow = StillSimilar;\n",
        b"                    pass.SimilarNow = () => true;\n",
        "w5-agentflow-1: the tick hands its sweep pass the live opt-in switches before it sweeps",
    ),
    # ---- burndown/w5-contracts-1 ----
    # The offline script checks lose the corpus check's exit code, its failure, or its located Git Bash (N-audit-1106-137).
    # "bd-w5-contracts-1:" for one --only.
    (
        "bd-w5-contracts-1: the offline checks read no exit code from build-corpus.sh --check (N-audit-1106-137)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"        $corpusExit = $LASTEXITCODE\n",
        b"        $corpusExit = 0\n",
        "w5-contracts-1: the offline script checks run build-corpus.sh --check in git's own Git Bash",
    ),
    (
        "bd-w5-contracts-1: the offline checks never fail on build-corpus.sh --check (N-audit-1106-137)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"    if ($null -ne $corpusExit -and $corpusExit -ne 0) {\n",
        b"    if ($false) {\n",
        "w5-contracts-1: the offline script checks run build-corpus.sh --check in git's own Git Bash",
    ),
    (
        "bd-w5-contracts-1: the offline checks run build-corpus.sh in a bare bash (N-audit-1106-137)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"        & $gitBash $corpusScript --check 2>&1 | ForEach-Object { Write-Host \"$_\" }\n",
        b"        & bash $corpusScript --check 2>&1 | ForEach-Object { Write-Host \"$_\" }\n",
        "w5-contracts-1: the offline script checks run build-corpus.sh --check in git's own Git Bash",
    ),
    (
        "bd-w5-contracts-1: the offline checks fall back to a bare bash when git's is missing (N-audit-1106-137)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"            if (Test-Path -LiteralPath $bashCandidate -PathType Leaf) { $gitBash = $bashCandidate }\n",
        b"            if (Test-Path -LiteralPath $bashCandidate -PathType Leaf) { $gitBash = $bashCandidate }"
        b" else { $gitBash = (Get-Command -Name 'bash').Source }\n",
        "w5-contracts-1: the offline script checks never call or look up a bare bash",
    ),
    # ---- burndown/w5-host-1 ----
    # Host code, burn-down wave 5. "bd-w5-host-1:" for one --only.
    # N-shimeji-host-05: the app's spawn path shows a new tick companion's window before its first frame again.
    (
        "bd-w5-host-1: SpawnTickPet shows the window before its first frame (N-shimeji-host-05)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                    pet.OpenHiddenForTick(petXml.spriteWidth, petXml.spriteHeight);\n",
        b"                    pet.Show(petXml.spriteWidth, petXml.spriteHeight);\n",
        "w5-host-1: a spawned or born tick companion's window opens hidden",
    ),
    # N-shimeji-host-05: the birth path shows a born companion's window before its first frame again.
    (
        "bd-w5-host-1: OpenBornTickPet shows the window before its first frame (N-shimeji-host-05)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"p.OpenHiddenForTick(type.Sprites.spriteWidth, type.Sprites.spriteHeight);",
        b"p.Show(type.Sprites.spriteWidth, type.Sprites.spriteHeight);",
        "w5-host-1: a spawned or born tick companion's window opens hidden",
    ),
    # ---- burndown/w5-options-ui-1 ----
    # An app-launching driver stops seeding its fresh data root, or seeds it after the launch, or the helper stops copying
    # the seed (N-shimeji-1106-17). "bd-w5-options-ui-1:" for one --only.
    (
        "bd-w5-options-ui-1: the tray-menu smoke launches on an unseeded data root (N-shimeji-1106-17)",
        os.path.join(REPO, "tests", "tray-menu-smoke.ps1"),
        b"& (Join-Path $PSScriptRoot 'Set-QuietSettings.ps1') -DataRoot $dataRoot\n",
        b"",
        "w5-options-ui-1: every driver that launches the real app seeds",
    ),
    (
        "bd-w5-options-ui-1: the tray-menu smoke seeds its data root after the launch (N-shimeji-1106-17)",
        os.path.join(REPO, "tests", "tray-menu-smoke.ps1"),
        b"& (Join-Path $PSScriptRoot 'Set-QuietSettings.ps1') -DataRoot $dataRoot\n"
        b"$previousRoot = $env:DESKTOP_AI_COMPANION_DATA_ROOT\n"
        b"$env:DESKTOP_AI_COMPANION_DATA_ROOT = $dataRoot\n"
        b"Write-Host \"isolated data root: $dataRoot\"\n"
        b"\n"
        b"$proc = $null\n"
        b"$code = 4\n"
        b"try {\n"
        b"    $proc = Start-Process -FilePath $exe -PassThru\n",
        b"$previousRoot = $env:DESKTOP_AI_COMPANION_DATA_ROOT\n"
        b"$env:DESKTOP_AI_COMPANION_DATA_ROOT = $dataRoot\n"
        b"Write-Host \"isolated data root: $dataRoot\"\n"
        b"\n"
        b"$proc = $null\n"
        b"$code = 4\n"
        b"try {\n"
        b"    $proc = Start-Process -FilePath $exe -PassThru\n"
        b"& (Join-Path $PSScriptRoot 'Set-QuietSettings.ps1') -DataRoot $dataRoot\n",
        "w5-options-ui-1: every driver that launches the real app seeds",
    ),
    (
        "bd-w5-options-ui-1: the A/B driver seeds another root whose name only starts like the sample's (N-shimeji-1106-17)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "standdown-ab.ps1"),
        b"            & (Join-Path (Split-Path $PSScriptRoot -Parent) 'Set-QuietSettings.ps1') -DataRoot $root\n",
        b"            & (Join-Path (Split-Path $PSScriptRoot -Parent) 'Set-QuietSettings.ps1') -DataRoot $root2\n",
        "w5-options-ui-1: every driver that launches the real app seeds",
    ),
    (
        "bd-w5-options-ui-1: the seed helper overwrites instead of refusing a root that has settings (N-shimeji-1106-17)",
        os.path.join(REPO, "tests", "Set-QuietSettings.ps1"),
        b"if (Test-Path -LiteralPath $target) {\n",
        b"if ($false) {\n",
        "w5-options-ui-1: Set-QuietSettings.ps1 copies quiet-settings.json",
    ),
    (
        "F-C15: the Pillow installation runs on the publishing runner",
        RELEASE_YML,
        re.compile(rb"(?ms)^(      - name: Install the parity generator test dependency\r?\n.*?)(?=^      - name: Test the build being released)(.*?^    steps:\r?\n)(?=      - name: Require the build artifact ID for publication)"),
        rb"\2\1",
        "F-C15: release.yml publisher hashes the original build artifact",
    ),
    (
        "F-C15: a test runner moves into the release job after ZIP creation",
        RELEASE_YML,
        re.compile(rb"(?m)^(          \.\\packaging\\New-NuGetPackages\.ps1 -OutputDirectory dist\\nuget)(\r?\n)"),
        rb"\1\2          python -m unittest\2",
        "F-C15: release.yml publisher hashes the original build artifact",
    ),
    # ---- burndown/w5-packaging-ci-1 ----
    # release.yml's test step calls Invoke-OfflineScriptChecks.ps1, which fails without Pillow: the install step goes, loses
    # its throw, drifts from build.yml's pin, or runs while the signing key is still in the store. "bd-w5-packaging-ci-1:"
    # for one --only.
    (
        "bd-w5-packaging-ci-1: release.yml drops its Pillow install step",
        RELEASE_YML,
        b"      - name: Install the parity generator test dependency\n"
        b"        shell: pwsh\n"
        b"        run: |\n"
        b"          python -m pip install --disable-pip-version-check \"Pillow==12.3.0\"\n"
        b"          if ($LASTEXITCODE -ne 0) { throw \"Pillow installation failed (exit $LASTEXITCODE).\" }\n"
        b"\n"
        b"      - name: Test the build being released\n",
        b"      - name: Test the build being released\n",
        "w5-packaging-ci-1: every workflow that runs the offline checks installs Pillow in an earlier step",
    ),
    (
        "bd-w5-packaging-ci-1: release.yml ignores a failed Pillow install",
        RELEASE_YML,
        b"\"Pillow==12.3.0\"\n"
        b"          if ($LASTEXITCODE -ne 0) { throw \"Pillow installation failed (exit $LASTEXITCODE).\" }\n",
        b"\"Pillow==12.3.0\"\n",
        "w5-packaging-ci-1: every workflow that runs the offline checks installs Pillow in an earlier step",
    ),
    (
        "bd-w5-packaging-ci-1: release.yml pins a different Pillow from build.yml",
        RELEASE_YML,
        b"\"Pillow==12.3.0\"",
        b"\"Pillow==12.2.0\"",
        "w5-packaging-ci-1: build.yml and release.yml install one Pillow pin",
    ),
    (
        "bd-w5-packaging-ci-1: release.yml installs Pillow before the signing key is scrubbed",
        RELEASE_YML,
        b"      - name: Remove the signing certificate from the runner\n",
        b"      - name: Install the parity generator test dependency\n"
        b"        shell: pwsh\n"
        b"        run: |\n"
        b"          python -m pip install --disable-pip-version-check \"Pillow==12.3.0\"\n"
        b"          if ($LASTEXITCODE -ne 0) { throw \"Pillow installation failed (exit $LASTEXITCODE).\" }\n"
        b"\n"
        b"      - name: Remove the signing certificate from the runner\n",
        "w5-packaging-ci-1: release.yml installs Pillow after the signing key is scrubbed",
    ),
    # build.yml's mutation-infrastructure unit-test step stops failing on the runner's exit code, or becomes skippable.
    (
        "bd-w5-packaging-ci-1: build.yml ignores the mutation unit tests' exit code",
        BUILD_YML,
        b"          python -X utf8 .\\tests\\run_mutation_capture_checks.py\n"
        b"          if ($LASTEXITCODE -ne 0) { throw \"run_mutation_capture_checks.py failed (exit $LASTEXITCODE).\" }\n",
        b"          python -X utf8 .\\tests\\run_mutation_capture_checks.py\n",
        "w5-packaging-ci-1: build.yml runs run_mutation_capture_checks.py in one step",
    ),
    (
        "bd-w5-packaging-ci-1: build.yml's mutation unit-test step can be skipped",
        BUILD_YML,
        b"        shell: pwsh\n"
        b"        run: |\n"
        b"          python -X utf8 .\\tests\\run_mutation_capture_checks.py\n",
        b"        if: false\n"
        b"        shell: pwsh\n"
        b"        run: |\n"
        b"          python -X utf8 .\\tests\\run_mutation_capture_checks.py\n",
        "w5-packaging-ci-1: build.yml runs run_mutation_capture_checks.py in one step",
    ),

    # ---- burndown/codex-parity-2 ----
    ('bd-codex-parity-2: map-reader result method is renamed away',
     os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'),
     b'function Assert-MapReaderResult(', b'function InvalidMapReaderResult(',
     'bd-codex-parity-2: map-reader verification sources and result method were read'),
    ('bd-codex-parity-2: local gate only echoes the reader caller',
     os.path.join(REPO, 'tests', 'run-gate.ps1'),
     b"try { & (Join-Path $repoRoot 'tools\\ShimejiConvert.ValidationProbe\\Invoke-Checks.ps1') }",
     b"try { Write-Host (Join-Path $repoRoot 'tools\\ShimejiConvert.ValidationProbe\\Invoke-Checks.ps1') }",
     'bd-codex-parity-2: local gate invokes the map-reader caller and collects its failure'),
    ('bd-codex-parity-2: CI only echoes the reader caller',
     BUILD_YML,
     b'          .\\tools\\ShimejiConvert.ValidationProbe\\Invoke-Checks.ps1',
     b'          Write-Host .\\tools\\ShimejiConvert.ValidationProbe\\Invoke-Checks.ps1',
     'bd-codex-parity-2: CI executes the same map-reader caller'),
    ('bd-codex-parity-2: caller drops its result self-check',
     os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'),
     b'Test-MapReaderResult\nif ($SelfTestOnly)',
     b'# Test-MapReaderResult omitted.\nif ($SelfTestOnly)',
     'bd-codex-parity-2: caller self-check precedes child execution and actual-result grading'),

    # ---- burndown/codex-parity-2-review ----
    ('bd-codex-parity-2-review: cleanup method disappears', os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'), b'function Remove-MapReaderScratch(', b'function MissingReaderScratch(', 'bd-codex-parity-2-review: Invoke-Checks.ps1 cleanup method was read'),
    ('bd-codex-parity-2-review: cleanup parent guard inverts', os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'), b"if ([IO.Path]::GetDirectoryName($full).TrimEnd('\\') -ine $expectedParent -or", b"if ([IO.Path]::GetDirectoryName($full).TrimEnd('\\') -ieq $expectedParent -or", 'bd-codex-parity-2-review: Invoke-Checks.ps1 confines and executes cleanup before proving absence'),
    ('bd-codex-parity-2-review: cleanup deletion becomes an echo', os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'), b'Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction Stop', b"Write-Host 'delete skipped'", 'bd-codex-parity-2-review: Invoke-Checks.ps1 confines and executes cleanup before proving absence'),
    ('bd-codex-parity-2-review: cleanup loses actual success flag', os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'), b'$readerPassed=$true', b'$readerPassed=$false', 'bd-codex-parity-2-review: Invoke-Checks.ps1 owns scratch and cleans only after the actual pass'),
    ('bd-codex-parity-2-review: cleanup becomes unconditional', os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'), b'if ($readerPassed) {', b'if ($true) {', 'bd-codex-parity-2-review: Invoke-Checks.ps1 owns scratch and cleans only after the actual pass'),
    ('bd-codex-parity-2-review: cleanup call becomes an echo', os.path.join(REPO, 'tools', 'ShimejiConvert.ValidationProbe', 'Invoke-Checks.ps1'), b'Remove-MapReaderScratch $callerScratch $callerScratchParent', b"Write-Host 'cleanup skipped'", 'bd-codex-parity-2-review: Invoke-Checks.ps1 owns scratch and cleans only after the actual pass'),

    # ---- burndown/w6-shared-1 ----
    # Shared code, burn-down wave 6. "bd-w6-shared-1:" for one --only.
    # N-audit-1106-299: the three-argument Interpret, which passed null for the command line, comes back.
    (
        "bd-w6-shared-1: the null-command-line Interpret overload comes back (N-audit-1106-299)",
        os.path.join(REPO, "shared", "CodingAgentCli", "CodingAgentCli.cs"),
        b"        internal static void Interpret(CodingAgentKind agent, CliProcessResult result, CliAnswer answer, IList<string> arguments)\n",
        b"        internal static void Interpret(CodingAgentKind agent, CliProcessResult result, CliAnswer answer)\n"
        b"        {\n"
        b"            Interpret(agent, result, answer, null);\n"
        b"        }\n"
        b"\n"
        b"        internal static void Interpret(CodingAgentKind agent, CliProcessResult result, CliAnswer answer, IList<string> arguments)\n",
        # A prefix: PowerShell wraps the thrown label at the console width, which split the whole label across two lines.
        "w6-shared-1: the CLI runner's one Interpret takes the command line",
    ),
    # ---- burndown/w6-tests-core-1 ----
    # CoreTests pins a warning level below its framework's default again, in the shared group or in one
    # configuration's, or stops treating warnings as errors (N-bd-w4-contracts-1-02). "bd-w6-tests-core-1:" for one --only.
    (
        "bd-w6-tests-core-1: the CoreTests project pins WarningLevel 4 again (N-bd-w4-contracts-1-02)",
        os.path.join(REPO, "tests", "DesktopAICompanion.CoreTests", "DesktopAICompanion.CoreTests.csproj"),
        b"    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        b"    <WarningLevel>4</WarningLevel>\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        "w6-tests-core-1: CoreTests pins no WarningLevel below its target framework's default",
    ),
    (
        "bd-w6-tests-core-1: the CoreTests Release group pins WarningLevel 9, one below net10's (N-bd-w4-contracts-1-02)",
        os.path.join(REPO, "tests", "DesktopAICompanion.CoreTests", "DesktopAICompanion.CoreTests.csproj"),
        b"    <Optimize>true</Optimize>\n",
        b"    <Optimize>true</Optimize>\n    <WarningLevel>9</WarningLevel>\n",
        "w6-tests-core-1: CoreTests pins no WarningLevel below its target framework's default",
    ),
    (
        "bd-w6-tests-core-1: the CoreTests project stops treating warnings as errors (N-bd-w4-contracts-1-02)",
        os.path.join(REPO, "tests", "DesktopAICompanion.CoreTests", "DesktopAICompanion.CoreTests.csproj"),
        b"    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        b"    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n",
        "w6-tests-core-1: the CoreTests warning-level scan read its project",
    ),
    # ---- burndown/w6-tests-scripts-1 ----
    # N-audit-1106-356: the worker branch loses its return, so a worker scan posts AND raises inline; the order check
    # above it still passes, which is why the return is asserted on its own.
    (
        "bd-w6-tests-scripts-1: NoteFullscreenScan's worker branch falls through to the inline raise",
        STARTUP,
        b"                uiContext.Post(delegate { if (!disposed && Host != null) Host.RaiseFullscreenChanged(posted); }, null);\n"
        b"                return;\n"
        b"            }\n"
        b"            Host.RaiseFullscreenChanged(any);",
        b"                uiContext.Post(delegate { if (!disposed && Host != null) Host.RaiseFullscreenChanged(posted); }, null);\n"
        b"            }\n"
        b"            Host.RaiseFullscreenChanged(any);",
        "returns after posting its raise",
    ),
    # N-audit-1106-357: the orphan sweep moves after the delegate's close, onto the calling (UI) thread.
    (
        "bd-w6-tests-scripts-1: the orphan sweep runs after the pool delegate has closed",
        PETSTUDIO_WINDOW,
        b"            Task.Run(delegate\n"
        b"            {\n"
        b"                try { SweepOrphanedExtractions(); }\n"
        b"                finally { Interlocked.Exchange(ref _sweepInFlight, 0); }\n"
        b"            });",
        b"            Task.Run(delegate\n"
        b"            {\n"
        b"                try { }\n"
        b"                finally { Interlocked.Exchange(ref _sweepInFlight, 0); }\n"
        b"            });\n"
        b"            SweepOrphanedExtractions();",
        "deleted and swept on a pool thread",
    ),
    # N-audit-1106-358: the soak reads a settled series of zeros as health again.
    (
        "bd-w6-tests-scripts-1: the resource soak accepts a degenerate settled series",
        os.path.join(REPO, "tests", "runtime-resource-soak.ps1"),
        b"            if ([long]$settledSample.$settledField -lt 1) {",
        b"            if ([long]$settledSample.$settledField -lt 0) {",
        "refuses a settled sample below 1",
    ),
    # N-bd-codex-converter-1-03: the CLI round-trip suite is removed from the selftest, and the gate's floor is left behind.
    # Re-pointed by burndown/w8-packaging-ci-1 (N-bd-w5-packaging-ci-1-02): the floor's one copy is in the shared runner
    # tests\Invoke-ShimejiConvertChecks.ps1 now, and the label reads "floor equals" for that one copy.
    (
        "bd-w6-tests-scripts-1: the CLI round-trip suite is removed from the ShimejiConvert selftest",
        PROGRAM_CS,
        b"            string cliDetail;\n"
        b"            bool cliOk = CliRoundTripSelfTest(out cliDetail);\n"
        b"            ran++;\n"
        b"            Console.WriteLine(cliDetail);\n"
        b"            if (!cliOk) ok = false;\n",
        b"",
        "ShimejiConvert suite floor equals the suites run",
    ),
    (
        "bd-w6-tests-scripts-1: the shared runner's ShimejiConvert suite floor drifts back below the registrations",
        os.path.join(REPO, "tests", "Invoke-ShimejiConvertChecks.ps1"),
        b"        $shimejiSuiteFloor = 13\n",
        b"        $shimejiSuiteFloor = 9\n",
        "ShimejiConvert suite floor equals the suites run",
    ),
    (
        "converter file links: CI ignores a degraded bundle file-link selftest",
        os.path.join(REPO, "tests", "Invoke-ShimejiConvertChecks.ps1"),
        b"$env:GITHUB_ACTIONS -eq 'true' -and ($shimejiSelfTestOutput -cmatch",
        b"$false -and ($shimejiSelfTestOutput -cmatch",
        "the shared converter runner fails CI on a degraded bundle file-link selftest after collecting its output",
    ),
    # ---- burndown/w5-converter-1 ----
    # N-bd-w2-docs-1-01: Pet Studio embeds the base-conf XML again without copying its BSD notice to its output.
    # "bd-w5-converter-1:" for one --only.
    (
        "bd-w5-converter-1: PetStudio ships the base-conf XML without its NOTICE.txt (N-bd-w2-docs-1-01)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudio.csproj"),
        b"    <None Include=\"..\\..\\tools\\ShimejiConvert.Engine\\base-conf\\NOTICE.txt\" Link=\"base-conf\\NOTICE.txt\">\n",
        b"    <None Include=\"..\\..\\tools\\ShimejiConvert.Engine\\base-conf\\NOTICE.txt\">\n",
        "bd-w5-converter-1: PetStudio.csproj copies base-conf\\NOTICE.txt to its output",
    ),
    (
        "bd-w5-converter-1: PetStudio's base-conf NOTICE.txt is commented out (N-bd-w2-docs-1-01)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudio.csproj"),
        b"    <None Include=\"..\\..\\tools\\ShimejiConvert.Engine\\base-conf\\NOTICE.txt\" Link=\"base-conf\\NOTICE.txt\">\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n    </None>\n  </ItemGroup>\n\n  <!-- The validator",
        b"    <!-- <None Include=\"..\\..\\tools\\ShimejiConvert.Engine\\base-conf\\NOTICE.txt\" Link=\"base-conf\\NOTICE.txt\">\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n    </None> -->\n  </ItemGroup>\n\n  <!-- The validator",
        "bd-w5-converter-1: PetStudio.csproj copies base-conf\\NOTICE.txt to its output",
    ),
    # ---- burndown/w7-packaging-ci-1 ----
    # N-audit-1106-265: a request written to a dead catalog child is named as a dead child, not 'could not talk to the
    # child', and the verifier's dead-child legs accept either pipe. "bd-w7-packaging-ci-1:" for one --only.
    (
        "bd-w7-packaging-ci-1: Get-CatalogAsset leaves a failed request write to the generic catch (N-audit-1106-265)",
        os.path.join(REPO, "packaging", "ContentCatalogAssets.ps1"),
        b"        catch [System.IO.IOException] {\n",
        b"        catch [System.ArgumentException] {\n",
        "w7-packaging-ci-1: Get-CatalogAsset names a failed request write as a dead child",
    ),
    (
        "bd-w7-packaging-ci-1: Get-CatalogAsset reads a reply after a failed request write (N-audit-1106-265)",
        os.path.join(REPO, "packaging", "ContentCatalogAssets.ps1"),
        b"        if ($requestSent) {\n",
        b"        if ($true) {\n",
        "w7-packaging-ci-1: Get-CatalogAsset names a failed request write as a dead child",
    ),
    (
        "bd-w7-packaging-ci-1: the catalog verifier's dead-child witness accepts only the output pipe (N-audit-1106-265)",
        os.path.join(REPO, "packaging", "Test-ContentCatalogIntegrity.ps1"),
        b"if ($deadThrew -notmatch 'exited or closed its (?:input|output) before answering' -or\n",
        b"if ($deadThrew -notmatch 'exited or closed its output' -or\n",
        "w7-packaging-ci-1: the catalog verifier's dead-child legs accept either pipe",
    ),
    (
        "bd-w7-packaging-ci-1: the catalog verifier's closed-pipe leg no longer seeds the dead child (N-audit-1106-265)",
        os.path.join(REPO, "packaging", "Test-ContentCatalogIntegrity.ps1"),
        b"$script:CatalogAssetBatches[$deadKey] = $deadCached\n",
        b"",
        "w7-packaging-ci-1: the catalog verifier's dead-child legs accept either pipe",
    ),
    # ---- burndown/w7-converter-1 ----
    # N-bd-w6-tests-core-1-02: the converter CLI or engine pins a warning level below its framework's default again, in
    # the shared group or in one configuration's, or a project stops treating warnings as errors.
    # "bd-w7-converter-1:" for one --only.
    (
        "bd-w7-converter-1: the converter CLI pins WarningLevel 4 again (N-bd-w6-tests-core-1-02)",
        os.path.join(REPO, "tools", "ShimejiConvert", "ShimejiConvert.csproj"),
        b"    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        b"    <WarningLevel>4</WarningLevel>\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        "w7-converter-1: no converter project pins WarningLevel below its framework default",
    ),
    (
        "bd-w7-converter-1: the converter engine's Release group pins WarningLevel 9 (N-bd-w6-tests-core-1-02)",
        os.path.join(REPO, "tools", "ShimejiConvert.Engine", "ShimejiConvert.Engine.csproj"),
        b"    <Optimize>true</Optimize>\n",
        b"    <Optimize>true</Optimize>\n    <WarningLevel>9</WarningLevel>\n",
        "w7-converter-1: no converter project pins WarningLevel below its framework default",
    ),
    (
        "bd-w7-converter-1: the converter engine stops treating warnings as errors (N-bd-w6-tests-core-1-02)",
        os.path.join(REPO, "tools", "ShimejiConvert.Engine", "ShimejiConvert.Engine.csproj"),
        b"    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        b"    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n",
        "w7-converter-1: the converter warning-level scan read the CLI and engine projects",
    ),
    # ---- burndown/w7-host-1 ----
    # N-audit-1106-221: Main starts the log as slot 1 whatever slot it took, so the second instance logs over the
    # first one's live file again. "bd-w7-host-1:" for one --only.
    (
        "bd-w7-host-1: the log starts as slot 1 whatever slot this instance took (N-audit-1106-221)",
        PROGRAM,
        b"                DiagnosticLog.Start(InstanceSlotOf(instanceLease));\n",
        b"                DiagnosticLog.Start(1);\n",
        "w7-host-1: the diagnostic log starts in the folder of the instance slot this process took",
    ),
    (
        "bd-w7-host-1: Start logs in the data root whatever slot it is handed (N-audit-1106-221)",
        DIAGNOSTIC_LOG,
        b"                    _directory = directory;\n",
        b"                    _directory = root;\n",
        "w7-host-1: the diagnostic log starts in the folder of the instance slot this process took",
    ),
    # N-audit-1106-225: the underside walk runs on every upward tick again, whatever the animation declares.
    (
        "bd-w7-host-1: every rising classic pet walks the windows for an underside again (N-audit-1106-225)",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"                WindowTopHit underside = hwndWindow == (IntPtr)0 && Animations.HasUndersideGrip(CurrentAnimation.ID)\n",
        b"                WindowTopHit underside = hwndWindow == (IntPtr)0 && (Animations.HasUndersideGrip(CurrentAnimation.ID) || true)\n",
        "w7-host-1: the window-underside walk runs only for an animation that can hang from one",
    ),
    # ---- burndown/w8-studio-1 ----
    # N-bd-converter-1-02: a version mismatch hides every stale payload again, either by throwing before the STALE
    # report (the ORDER leg) or by leaving the STALE sentence out of the thrown message (the ARGUMENT leg).
    # "bd-w8-studio-1:" for one --only.
    (
        "bd-w8-studio-1: the version mismatch throws on its own before STALE is reported (N-bd-converter-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b'    $verdicts.Add("Module version(s) disagree across source, ',
        b'    throw ("Module version(s) disagree across source, ',
        # The expected text stays inside the 95 columns Windows PowerShell wrapped a thrown message at on this lane's
        # first run, where a longer one was split across two output lines and scored WRONG. unwrapped_lines rejoins a
        # word-wrapped message since N-bd-w8-studio-1-02, so the length no longer decides the verdict.
        "w8-studio-1: every freshness verdict is reported before one throw carrying them all",
    ),
    (
        "bd-w8-studio-1: STALE is printed but left out of the thrown message (N-bd-converter-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        # Re-pointed at the step 11 master merge: the STALE sentence is master's Get-StalePayloadRemedy, added to the
        # verdicts in one line; the mutant computes it and drops it. Same intent.
        b"    $verdicts.Add((Get-StalePayloadRemedy -StaleIds @($stale.Id)))\n",
        b"    $null = ((Get-StalePayloadRemedy -StaleIds @($stale.Id)))\n",
        "w8-studio-1: every freshness verdict is reported before one throw carrying them all",
    ),
    # ---- burndown/w8-shimeji-host-1 ----
    # N-audit-1106-304: ResolveExtraType's body is StartUp.StageExtraType over a reader it is handed, so the
    # self-test stages pack members through it. The app's reader is pinned at the call; "bd-w8-shimeji-host-1:".
    (
        "bd-w8-shimeji-host-1: ResolveExtraType hands the stager the settings copy (N-audit-1106-304)",
        STARTUP,
        b"            return StageExtraType(registry, id, CompanionCatalog.TryReadPetXml, Program.MyData,\n",
        b"            return StageExtraType(registry, id, delegate (string i, out string x, out string e) { x = Program.MyData.GetXml(); e = null; return true; }, Program.MyData,\n",
        "stale-pet-xml: a companion added by id",
    ),
    # ---- burndown/w8-packaging-ci-1 ----
    # N-bd-w5-packaging-ci-1-02: the release's test step drops a required runner, or names
    # the converter runner only outside the list its loop invokes; build.yml's corpus step echoes the shared runner or may
    # fail without failing the job; the gate names the runner without invoking it, passes a run that reported no suite
    # count, or a caller grows its own converter build or floor again. "bd-w8-packaging-ci-1:" for one --only.
    (
        "bd-w8-packaging-ci-1: the release drops the AgentBroker harnesses from its runner list",
        RELEASE_YML,
        b"                                     'tests\\runtime-hardening-selftest.ps1', 'tests\\Test-AgentBroker.ps1',\n",
        b"                                     'tests\\runtime-hardening-selftest.ps1',\n",
        "w8-packaging-ci-1: the release invokes the AgentBroker harnesses, converter checks and border invariants",
    ),
    (
        "bd-w8-packaging-ci-1: the release names the converter runner only in an echo after its loop",
        RELEASE_YML,
        # Re-pointed by lane bl/e: the loop's catch now also sets module_selftests_failed (Codex's review). Same intent.
        b"                                     'tests\\Invoke-ShimejiConvertChecks.ps1', 'tests\\companion-border-invariants.ps1')) {\n"
        b"            try {\n"
        b"              if ($checkScript -ceq 'tests\\Test-ModuleSelfTests.ps1') {\n"
        b"                & (Join-Path $PWD.Path $checkScript) -UseCiInheritedEnvironment\n"
        b"              } else {\n"
        b"                & (Join-Path $PWD.Path $checkScript)\n"
        b"              }\n"
        b"            }\n"
        b"            catch {\n"
        b"              $failures += \"${checkScript}: $($_.Exception.Message)\"\n"
        b"              # The upload step below reads this output, so only a red MODULE self-test run uploads its markers.\n"
        b"              if ($checkScript -ceq 'tests\\Test-ModuleSelfTests.ps1') { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value 'module_selftests_failed=true' }\n"
        b"            }\n"
        b"          }\n",
        b"                                     'tests\\companion-border-invariants.ps1')) {\n"
        b"            try {\n"
        b"              if ($checkScript -ceq 'tests\\Test-ModuleSelfTests.ps1') {\n"
        b"                & (Join-Path $PWD.Path $checkScript) -UseCiInheritedEnvironment\n"
        b"              } else {\n"
        b"                & (Join-Path $PWD.Path $checkScript)\n"
        b"              }\n"
        b"            }\n"
        b"            catch {\n"
        b"              $failures += \"${checkScript}: $($_.Exception.Message)\"\n"
        b"              # The upload step below reads this output, so only a red MODULE self-test run uploads its markers.\n"
        b"              if ($checkScript -ceq 'tests\\Test-ModuleSelfTests.ps1') { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value 'module_selftests_failed=true' }\n"
        b"            }\n"
        b"          }\n"
        b"          Write-Host 'tests\\Invoke-ShimejiConvertChecks.ps1'\n",
        "w8-packaging-ci-1: the release invokes the AgentBroker harnesses, converter checks and border invariants",
    ),
    (
        "bd-w8-packaging-ci-1: the release drops the companion border invariants from its runner list",
        RELEASE_YML,
        b"                                     'tests\\Invoke-ShimejiConvertChecks.ps1', 'tests\\companion-border-invariants.ps1')) {\n",
        b"                                     'tests\\Invoke-ShimejiConvertChecks.ps1')) {\n",
        "w8-packaging-ci-1: the release invokes the AgentBroker harnesses, converter checks and border invariants",
    ),
    (
        "bd-w8-packaging-ci-1: build.yml's corpus step only echoes the shared converter runner",
        BUILD_YML,
        b"        run: .\\tests\\Invoke-ShimejiConvertChecks.ps1\n",
        b"        run: Write-Host .\\tests\\Invoke-ShimejiConvertChecks.ps1\n",
        "w8-packaging-ci-1: build.yml's corpus step runs the shared",
    ),
    (
        "bd-w8-packaging-ci-1: build.yml's corpus step may fail without failing the job",
        BUILD_YML,
        b"        shell: pwsh\n        run: .\\tests\\Invoke-ShimejiConvertChecks.ps1\n",
        b"        continue-on-error: true\n        shell: pwsh\n        run: .\\tests\\Invoke-ShimejiConvertChecks.ps1\n",
        "w8-packaging-ci-1: build.yml's corpus step runs the shared",
    ),
    (
        "bd-w8-packaging-ci-1: the gate only names the shared converter runner",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"        foreach ($line in @(& (Join-Path $repoRoot 'tests\\Invoke-ShimejiConvertChecks.ps1'))) {\n",
        b"        foreach ($line in @(Write-Output (Join-Path $repoRoot 'tests\\Invoke-ShimejiConvertChecks.ps1'))) {\n",
        "w8-packaging-ci-1: the gate calls the shared converter runner",
    ),
    (
        "bd-w8-packaging-ci-1: the gate passes a converter run that reported no suite count",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"    if (-not $shimejiAborted -and $shimejiSuiteCount -le 0) {\n",
        b"    if ($false) {\n",
        "w8-packaging-ci-1: the gate calls the shared converter runner",
    ),
    (
        "bd-w8-packaging-ci-1: the gate keeps a ShimejiConvert suite floor of its own again",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"    $shimejiAborted = $false\n",
        b"    $shimejiAborted = $false\n    $shimejiSuiteFloor = 13\n",
        "w8-packaging-ci-1: the converter build, verbs and suite floor live only",
    ),
    (
        "bd-w8-packaging-ci-1: build.yml builds the converter inline again",
        BUILD_YML,
        # Re-pointed at the step 11 master merge: master's AgentBroker step passes -CheckPayload on the build outcome;
        # the mutant keeps that call and adds the inline converter build after it, as before.
        b"        run: .\\tests\\Test-AgentBroker.ps1 -CheckPayload:('${{ steps.build.outcome }}' -eq 'success')\n",
        b"        run: |\n"
        b"          .\\tests\\Test-AgentBroker.ps1 -CheckPayload:('${{ steps.build.outcome }}' -eq 'success')\n"
        b"          dotnet build tools\\ShimejiConvert\\ShimejiConvert.csproj -c Release --nologo -v:minimal\n",
        "w8-packaging-ci-1: the converter build, verbs and suite floor live only",
    ),
    # ---- burndown/w9-tests-scripts-2 ----
    # N-bd-w4-converter-1-03: a host self-test's mklink /J helper starts cmd.exe by its bare name again, so CreateProcess
    # searches the current directory ahead of System32. "bd-w9-tests-scripts-2:" for one --only.
    (
        "bd-w9-tests-scripts-2: the Shimeji window self-test starts a bare cmd.exe (N-bd-w4-converter-1-03)",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ShimejiWindowSelfTest.cs"),
        b"                var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, \"cmd.exe\"),\n",
        b"                var psi = new System.Diagnostics.ProcessStartInfo(\"cmd.exe\",\n",
        "w9-tests-scripts-2: no C# source starts cmd.exe by its bare name",
    ),
    (
        "bd-w9-tests-scripts-2: the options self-test's escape junction starts a bare cmd (N-bd-w4-converter-1-03)",
        os.path.join(REPO, "src", "dotNet", "WpfOptionsSelfTest.cs"),
        b"                    var mk = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, \"cmd.exe\"),\n",
        b"                    var mk = new System.Diagnostics.ProcessStartInfo(\"CMD\",\n",
        "w9-tests-scripts-2: no C# source starts cmd.exe by its bare name",
    ),
    # ---- burndown/w8-host-1 ----
    # N-bd-w7-host-1-01: Blinking LED's engine asks the command line for a self-test flag again, so the no-real-input
    # variable stops withholding in a full app started by mistake. Invisible to the module self-test, which runs under
    # a self-test flag. "bd-w8-host-1:" for one --only.
    (
        "bd-w8-host-1: the engine's withholding asks for a self-test flag again (N-bd-w7-host-1-01)",
        os.path.join(REPO, "modules", "BlinkingLed", "BlinkingLedModule.cs"),
        b"            return RealInputDisabled(readVariable);\n",
        b"            return RealInputDisabled(readVariable) && Array.Exists(Environment.GetCommandLineArgs(), a => a.EndsWith(\"-selftest\"));\n",
        "w8-host-1: the engine withholds real input on the variable alone, in any process",
    ),
    (
        "bd-w8-host-1: the engine hands its decision the command line again (N-bd-w7-host-1-01)",
        os.path.join(REPO, "modules", "BlinkingLed", "engine", "ScrollLockBlinker.cs"),
        b"                    decided = BlinkingLedModule.WithholdsRealInput(Environment.GetEnvironmentVariable) ? 1 : 2;\n",
        b"                    decided = BlinkingLedModule.WithholdsRealInput(Environment.GetEnvironmentVariable) && Environment.GetCommandLineArgs().Length > 1 ? 1 : 2;\n",
        "w8-host-1: the engine withholds real input on the variable alone, in any process",
    ),
    # N-bd-w7-host-1-02: the underside call stops passing its predicate, so a wildcard pick sounds and never plays.
    (
        "bd-w8-host-1: the underside roll stops declining a pick that would not hang (N-bd-w7-host-1-02)",
        os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
        b"out chosenOnly, absenceIsNormal: true, plays: HangsFromUnderside);\n",
        b"out chosenOnly, absenceIsNormal: true);\n",
        "w8-host-1: the window-underside border roll declines a pick that would not hang before it sounds",
    ),
    # ---- burndown/w9-tests-scripts-1 ----
    (
        "bd-w9-tests-scripts-1: the offline checks drop the MSI API logging facade suite (N-audit-1106-367)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"    @{ Name = 'Test-IsolatedMsiApiLogging.ps1'; Path = (Join-Path $PSScriptRoot 'Test-IsolatedMsiApiLogging.ps1'); Args = @(); Summary = @('^(?:PASS|FAIL):\\s+\\S+\\s+in-memory MSI API logging checks\\b', '^PASS: [1-9][0-9]* in-memory MSI API logging checks; no MSI, registry, process, GUI, configuration or protected fixture access\\.$') },\n",
        b"",
        "w9-tests-scripts-1: the offline checks run both MSI API logging suites in PowerShell 7",
    ),
    (
        "bd-w9-tests-scripts-1: the offline checks drop the MSI API logging orchestration suite (N-audit-1106-368)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"    @{ Name = 'Test-IsolatedMsiApiLoggingCase.ps1'; Path = (Join-Path $PSScriptRoot 'Test-IsolatedMsiApiLoggingCase.ps1'); Args = @(); Summary = @('^(?:PASS|FAIL):\\s+\\S+\\s+in-memory orchestration checks\\b', '^PASS: [1-9][0-9]* in-memory orchestration checks; no install, process, MSI, registry, GUI, configuration or protected fixtures accessed\\.$') },\n",
        b"",
        "w9-tests-scripts-1: the offline checks run both MSI API logging suites in PowerShell 7",
    ),
    # N-bd-w6-tests-core-1-01: the window soak harness pins WarningLevel 4 again, or a level one below its framework's
    # default, so the floor is read from the target framework rather than written as 4.
    (
        "bd-w9-tests-scripts-1: the window soak pins WarningLevel 4 again (N-bd-w6-tests-core-1-01)",
        os.path.join(REPO, "tests", "DesktopAICompanion.WindowSoak", "DesktopAICompanion.WindowSoak.csproj"),
        b"         below the default. -->\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        b"         below the default. -->\n    <WarningLevel>4</WarningLevel>\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        "w9-tests-scripts-1: no project under tests pins a WarningLevel below",
    ),
    (
        "bd-w9-tests-scripts-1: the window soak pins WarningLevel 9 under net10 (N-bd-w6-tests-core-1-01)",
        os.path.join(REPO, "tests", "DesktopAICompanion.WindowSoak", "DesktopAICompanion.WindowSoak.csproj"),
        b"         below the default. -->\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        b"         below the default. -->\n    <WarningLevel>9</WarningLevel>\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n",
        "w9-tests-scripts-1: no project under tests pins a WarningLevel below",
    ),
    # ---- burndown/w9-host-1 ----
    # N-audit-1106-234: a module settings save truncates settings.json in place again. "bd-w9-host-1:" for one --only.
    # Re-pointed at the step 11 master merge: the save is master's lane H Write seam (AtomicFile), so the mutant puts an
    # in-place File.WriteAllText back at Save's own write; same intent.
    (
        "bd-w9-host-1: a module settings save writes settings.json in place again (N-audit-1106-234)",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                        bool written = Write(_path, JsonSerializer.Serialize(_d));\n",
        b"                        File.WriteAllText(_path, JsonSerializer.Serialize(_d), new UTF8Encoding(false)); bool written = true;\n",
        "w9-host-1: a module settings save replaces settings.json whole through the atomic write",
    ),
    # N-host-pack-abi-01: the single preview's handle removes only the window it was handed again.
    (
        "bd-w9-host-1: a single preview's handle removes only its own window again (N-host-pack-abi-01)",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"            try { if (_startUp != null) _startUp.RemoveSinglePreview(pet, _previewId); }\n",
        b"            try { if (_startUp != null) _startUp.RemovePetInstance(pet); }\n",
        "host-pack-abi: a pack preview's handle removes by namespace",
    ),
    # N-audit-1106-242: the churn's verdict sampling and write move back in front of the try, so a throw skips the timer.
    (
        "bd-w9-host-1: a resource churn whose verdict write throws never arms its exit timer (N-audit-1106-242)",
        os.path.join(REPO, "src", "dotNet", "Program.cs"),
        b"            try\n            {\n                SettleAndSample(out settledGdi, out settledUser, out settledHandles);\n                WriteMarker(passed, failure);\n",
        b"            SettleAndSample(out settledGdi, out settledUser, out settledHandles);\n            WriteMarker(passed, failure);\n            try\n            {\n",
        "w9-host-1: a resource churn whose verdict write throws still arms its exit timer",
    ),
    # ---- burndown/parity-host-2 ----
    # CH16 of the trace/2 host matrix (CONTRACT-v1.2-trace2-consolidated.md Part D.3), and CH9's "type it from the
    # message": each case puts one message classifier, or one code chosen outside the factories, into the engine, and
    # the one CONDITION that guards that path must fail. "bd-parity-host-2:" for one --only.
    (
        "bd-parity-host-2: the startup wrapper types a foreign exception from its message (CH16, CH9)",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "TickRuntime.cs"),
        b'+ "the first behaviour could not be built: " + e.Message, own == null ? null : own.Cause, TickFaultVia.Startup);',
        b'+ "the first behaviour could not be built: " + e.Message, own == null ? (e.Message.StartsWith("Value cannot be null",'
        b' StringComparison.Ordinal) ? TickFaultCause.OfMissingBehaviour(type, behaviour) : null) : own.Cause, TickFaultVia.Startup);',
        "bd-parity-host-2: no statement that forms a fault cause reads a message",
    ),
    (
        "bd-parity-host-2: ReportFault classifies an untyped fault by its message (CH16)",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "TickRuntime.cs"),
        b'{ Observer.Fault(mascot, message, cause, via); }',
        b'{ Observer.Fault(mascot, message, cause ?? Classify(mascot, message), via); }',
        "bd-parity-host-2: the cause a site reports reaches the error object unchanged",
    ),
    (
        "bd-parity-host-2: the trace writer spells a code of its own (CH16)",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
        b'.Str("code", cause == null ? TickFaultCause.Unclassified : cause.Code)',
        b'.Str("code", cause == null ? "behavior-missing" : cause.Code)',
        "bd-parity-host-2: no engine source spells an error code outside TickFaultCause's six constants",
    ),
    (
        "bd-parity-host-2: a factory takes its code from an operand (CH16)",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "TickRuntime.cs"),
        b'return new TickFaultCause(ActionMissing, searched.Name, null, requested, null, null);',
        b'return new TickFaultCause(requested, searched.Name, null, requested, null, null);',
        "bd-parity-host-2: a fault code is set only by TickFaultCause's private constructor",
    ),
    # Codex review H2-02: a message classifier split across statements (the message copied to a local, a flag derived
    # from it, a cause formed from the flag in a statement that names no message) passes the one-statement predicate;
    # the real factories and the forwarding are kept, and the reviewed list of forming statements must fail.
    (
        "bd-parity-host-2: the startup wrapper types a foreign exception in a split statement (H2-02)",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "TickRuntime.cs"),
        b'                var own = e as TickCantBeAliveException;\n'
        b'                ReportFault(m, (own != null ? "" : "internal fault: " + e.GetType().Name + ": ")\n'
        b'                    + "the first behaviour could not be built: " + e.Message, own == null ? null : own.Cause, TickFaultVia.Startup);\n',
        b'                var own = e as TickCantBeAliveException;\n'
        b'                string diagnostic = e.Message;\n'
        b'                bool lookedUp = diagnostic.StartsWith("Value cannot be null", StringComparison.Ordinal);\n'
        b'                TickFaultCause typed = lookedUp ? TickFaultCause.OfMissingBehaviour(type, behaviour) : null;\n'
        b'                ReportFault(m, (own != null ? "" : "internal fault: " + e.GetType().Name + ": ")\n'
        b'                    + "the first behaviour could not be built: " + e.Message, own == null ? typed : own.Cause, TickFaultVia.Startup);\n',
        "bd-parity-host-2: the statements that form a fault cause are exactly the reviewed list",
    ),
    (
        "bd-parity-host-2: the arrive wrapper picks a cause by a flag taken from the message (H2-02)",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "TickSocialFamily.cs"),
        b'                world.ReportFault(mascot, action.Name + ": a partner transition failed: " + e.Message, e.Cause, TickFaultVia.Arrive);\n',
        b'                bool unnamed = e.Message.StartsWith("there is no target", StringComparison.Ordinal);\n'
        b'                TickFaultCause picked = unnamed ? TickFaultCause.OfMissingScanTarget(action) : e.Cause;\n'
        b'                world.ReportFault(mascot, action.Name + ": a partner transition failed: " + e.Message, picked, TickFaultVia.Arrive);\n',
        "bd-parity-host-2: the statements that form a fault cause are exactly the reviewed list",
    ),
    # ---- burndown/w10-tests-scripts-2 ----
    # N-audit-1106-397: lifecycle-result.json's InstalledApplicationTouched goes back to a constant, or its two snapshots
    # stop bracketing the run (the before one re-taken after it, or compared with itself), so the report reads untouched
    # whatever the run did. The comparison's own logic is graded by tests\Test-InstallerMsiCallerSafety.ps1, which no
    # harness runs. "bd-w10-tests-scripts-2:" for one --only.
    (
        "bd-w10-tests-scripts-2: the lifecycle report writes InstalledApplicationTouched as the constant $false again (N-audit-1106-397)",
        os.path.join(REPO, "tests", "Test-IsolatedMsiLifecycle.ps1"),
        b"    Operations = @($operations.ToArray()); InstalledApplicationTouched = $installedApplication.Touched\n",
        b"    Operations = @($operations.ToArray()); InstalledApplicationTouched = $false\n",
        "w10-tests-scripts-2: the lifecycle report's InstalledApplicationTouched is the observed value",
    ),
    (
        "bd-w10-tests-scripts-2: the lifecycle compares its before snapshot with itself (N-audit-1106-397)",
        os.path.join(REPO, "tests", "Test-IsolatedMsiLifecycle.ps1"),
        b"$installedApplication = Compare-InstalledApplicationSnapshots $installedBefore (Get-InstalledApplicationSnapshot)\n",
        b"$installedApplication = Compare-InstalledApplicationSnapshots $installedBefore $installedBefore\n",
        "w10-tests-scripts-2: the lifecycle snapshots the installed application once before its first MSI",
    ),
    (
        "bd-w10-tests-scripts-2: the lifecycle re-takes its before snapshot after the run (N-audit-1106-397)",
        os.path.join(REPO, "tests", "Test-IsolatedMsiLifecycle.ps1"),
        b"$installedApplication = Compare-InstalledApplicationSnapshots $installedBefore (Get-InstalledApplicationSnapshot)\n",
        b"$installedBefore = Get-InstalledApplicationSnapshot\n"
        b"$installedApplication = Compare-InstalledApplicationSnapshots $installedBefore (Get-InstalledApplicationSnapshot)\n",
        "w10-tests-scripts-2: the lifecycle snapshots the installed application once before its first MSI",
    ),
    # N-bd-w10-tests-scripts-2-01: a merge leaves the doc-count comment's old first line above a lane block again (the
    # shape 274f4177 left), or a lane block lands below the doc-count block.
    (
        "bd-w10-tests-scripts-2: a merge leaves a stray copy of the doc-count comment above a lane block (N-bd-w10-tests-scripts-2-01)",
        HARDENING,
        b"# ---- burndown/w9-tests-scripts-2 ----\n",
        b"# LAST, and deliberately:this is the one assertion a BRANCH is expected to fail. Adding a source\n"
        b"# ---- burndown/w9-tests-scripts-2 ----\n",
        "w10-tests-scripts-2: the doc-count block's comment appears once, below every lane block",
    ),
    (
        "bd-w10-tests-scripts-2: a lane block is placed below the doc-count block (N-bd-w10-tests-scripts-2-01)",
        HARDENING,
        b"Write-Host 'PASS: runtime hardening source invariants.'\n",
        b"# ---- lane feature/below-the-count ----\nWrite-Host 'PASS: runtime hardening source invariants.'\n",
        "w10-tests-scripts-2: the doc-count block's comment appears once, below every lane block",
    ),
    # ---- burndown/w10-tests-scripts-1 ----
    # "bd-w10-tests-scripts-1:" for one --only. The gate stops running the registry concurrency probe or stops judging its
    # exit code (N-audit-1106-371); the offline checks drop the parity script test's offline-runner leg
    # (N-bd-w9-tests-scripts-2-01); the worker-cleanup and installer-shutdown tests keep their scratch trees on a pass, or
    # delete them without the leaf check (N-audit-1106-363, N-audit-1106-366).
    (
        "bd-w10-tests-scripts-1: the gate stops running the registry concurrency probe (N-audit-1106-371)",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"            & $registryPwsh.Source -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repoRoot 'tests\\Test-PetTypeRegistryConcurrency.ps1') `\n"
        b"                -Executable $exe -Parallelism 2 -Rounds 1 2>&1 | ForEach-Object { Write-Host \"$_\" }\n",
        b"            $null = 0\n",
        "w10-tests-scripts-1: the gate runs the registry self-test in two concurrent processes",
    ),
    (
        "bd-w10-tests-scripts-1: the gate ignores the registry concurrency probe's exit code (N-audit-1106-371)",
        os.path.join(REPO, "tests", "run-gate.ps1"),
        b"        if ($null -ne $registryExit -and $registryExit -ne 0) {",
        b"        if ($false) {",
        "w10-tests-scripts-1: the gate runs the registry self-test in two concurrent processes",
    ),
    (
        "bd-w10-tests-scripts-1: the offline checks drop the parity script test's runner leg (N-bd-w9-tests-scripts-2-01)",
        os.path.join(REPO, "tests", "Invoke-OfflineScriptChecks.ps1"),
        b"    @('test_shimeji_parity_scripts.py', '--only=offline-runner',",
        b"    @('test_shimeji_parity_scripts.py', '--only=generator',",
        "w10-tests-scripts-1: the offline checks run the parity script test's offline-runner leg",
    ),
    (
        "bd-w10-tests-scripts-1: the worker-cleanup test keeps its scratch tree on a pass (N-audit-1106-363)",
        os.path.join(REPO, "tests", "Test-CompletedWorkerBinaryCleanup.ps1"),
        # Re-pointed at the step 11 master merge: the test is master's, which removes its fixture through
        # Remove-OwnedTestTree in its main finally; the mutant deletes that call. Same intent.
        b"        Remove-OwnedTestTree $scratch (Join-Path $repo 'artifacts')\n",
        b"",
        "w10-tests-scripts-1: the worker-cleanup test removes its own scratch tree",
    ),
    # RETIRED 2026-11-20 at the step 11 master merge (RESOLUTION-test-scripts.md, harness re-point 3): "bd-w10-tests-scripts-1:
    # the worker-cleanup test deletes its scratch tree without the leaf check (N-audit-1106-363)" mutated the leaf check of
    # the burn-down's tests/Test-CompletedWorkerBinaryCleanup.ps1, which the merge takes from master (RULINGS, worker-cleanup
    # failed-run evidence). The leaf boundary now lives in tests/OwnedTestTree.ps1 (owned_test_parent_mismatch) and is
    # graded by master's tests/Test-OwnedTestTree.ps1 (Refuses { Remove-OwnedTestTree $tree $tree }
    # 'owned_test_parent_mismatch'), so no line of the worker-cleanup test is left for this case to mutate.
    (
        "bd-w10-tests-scripts-1: the installer shutdown test keeps its scratch tree on a pass (N-audit-1106-366)",
        os.path.join(REPO, "tests", "Test-InstallerShutdown.ps1"),
        b"        [IO.Directory]::Delete($scratch, $true)\n        $report.ScratchRemoved",
        b"        $report.ScratchRemoved",
        "w10-tests-scripts-1: the installer shutdown test removes its own scratch tree",
    ),
    (
        "bd-w10-tests-scripts-1: the installer shutdown test deletes its scratch tree without the leaf check (N-audit-1106-366)",
        os.path.join(REPO, "tests", "Test-InstallerShutdown.ps1"),
        b"(Split-Path -Leaf $scratch) -cnotmatch '^[0-9a-f]{32}$') {",
        b"$false) {",
        "w10-tests-scripts-1: the installer shutdown test removes its own scratch tree",
    ),
    # N-audit-1106-369: either applied-fixture refusal goes back under the observation switch, so a plain second -Apply
    # installs v1 and overwrites the logs before it fails.
    (
        "bd-w10-tests-scripts-1: the MSI lifecycle checks for a prior result only when observing (N-audit-1106-369)",
        os.path.join(REPO, "tests", "Test-IsolatedMsiLifecycle.ps1"),
        b"if ([IO.File]::Exists((Fixture-Path 'lifecycle-result.json'))) { throw 'Apply requires",
        b"if ($ObserveMaintenanceLog -and [IO.File]::Exists((Fixture-Path 'lifecycle-result.json'))) { throw 'Apply requires",
        "w10-tests-scripts-1: every MSI lifecycle -Apply refuses an applied fixture before its first MSI",
    ),
    (
        "bd-w10-tests-scripts-1: the MSI lifecycle checks for prior logs only when observing (N-audit-1106-369)",
        os.path.join(REPO, "tests", "Test-IsolatedMsiLifecycle.ps1"),
        b"            if ([IO.File]::Exists((Fixture-Path ($family.Name + '\\' + $name + $suffix)))) { throw 'Apply refuses",
        b"            if ($ObserveMaintenanceLog -and [IO.File]::Exists((Fixture-Path ($family.Name + '\\' + $name + $suffix)))) { throw 'Apply refuses",
        "w10-tests-scripts-1: every MSI lifecycle -Apply refuses an applied fixture before its first MSI",
    ),
    # ---- burndown/w10-options-ui-1 ----
    # N-bd-w9-docs-1-01: the Modules pane's EnforcedPermissions and CompanionHost's ModuleDeclares gates drift apart, so
    # the pane promises enforcement the host does not do, or calls an enforced flag a statement. Source only, so no
    # rebuild. The fragments are the labels' opening words. "bd-w10-options-ui-1:" for one --only.
    (
        "bd-w10-options-ui-1: OpenLink stops checking the Network declaration (N-bd-w9-docs-1-01)",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                if (!ModuleDeclares(moduleId, ModulePermissions.Network)) return false;\n",
        b"                if (string.IsNullOrWhiteSpace(moduleId)) return false;\n",
        "w10-options-ui-1: every flag in the pane's EnforcedPermissions has a",
    ),
    (
        "bd-w10-options-ui-1: the speech gate also checks a flag the pane calls a statement (N-bd-w9-docs-1-01)",
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b"                    if (!ModuleDeclares(r.ModuleId, ModulePermissions.Voice)) continue;   // raise-time gate\n",
        b"                    if (!ModuleDeclares(r.ModuleId, ModulePermissions.Voice | ModulePermissions.Speech)) continue;   // raise-time gate\n",
        "w10-options-ui-1: every flag CompanionHost gates with ModuleDeclares",
    ),
    (
        "bd-w10-options-ui-1: the enforced set stops being a const the invariant reads (N-bd-w9-docs-1-01)",
        os.path.join(REPO, "src", "Portable", "Wpf", "ModulesPaneControl.cs"),
        b"        internal const ModulePermissions EnforcedPermissions = ModulePermissions.Audio | ModulePermissions.Network |\n",
        b"        internal static readonly ModulePermissions EnforcedPermissions = ModulePermissions.Audio | ModulePermissions.Network |\n",
        "w10-options-ui-1: WITNESS the host's ModuleDeclares gates",
    ),
    # ---- burndown/w10-host-1 ----
    # Host entries of burn-down wave 10. "bd-w10-host-1:" for one --only.
    # N-audit-1106-244: the live smoke test fetches its catalog and goes on to the downloads whatever the verdict says.
    (
        "bd-w10-host-1: the online test ignores its catalog's verdict (N-audit-1106-244)",
        os.path.join(REPO, "src", "dotNet", "RemoteCatalog.cs"),
        b'                if (problem != null)\n                {\n                    ok = false;\n',
        b'                if (false)\n                {\n                    ok = false;\n',
        "w10-host-1: the online test judges the fetched catalog",
    ),
    # N-audit-1106-246 / N-bd-w2-host-1-01: Remove walks every pet of the type newest-first again, so it takes the
    # hatchling a chosen pet bred while the count it was offered for stays the same.
    (
        "bd-w10-host-1: Remove takes the newest pet of the type, born or chosen (N-audit-1106-246)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b'            return RemoveOneChosenPet(id);   // KillSheep persists the reduced mix\n',
        b'            for (int i = iSheeps - 1; i >= 0; i--)\n'
        b'            {\n'
        b'                FormCompanion pet = sheeps[i];\n'
        b'                if (pet == null) continue;\n'
        b'                CompanionTypeRegistry.Entry entry;\n'
        b'                if (string.Equals(petEntries.TryGetValue(pet, out entry) ? (entry.Id ?? "") : "", id ?? "", StringComparison.OrdinalIgnoreCase))\n'
        b'                    return KillSheep(pet);\n'
        b'            }\n'
        b'            return false;\n',
        "w10-host-1: Remove takes one of the companions the user chose",
    ),
    # N-audit-1106-248: AskAsync builds its own completion again, so the self-test's continuation check, which runs on
    # the factory, no longer reaches the host's option.
    (
        "bd-w10-host-1: AskAsync builds its own answer completion (N-audit-1106-248)",
        COMPANION_HOST_CS,
        b"            var completion = TrayQuestionRules.NewAnswer();   // continuations run asynchronously; see there\n",
        b"            var completion = new System.Threading.Tasks.TaskCompletionSource<TrayAnswer>(\n"
        b"                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);\n",
        "tray-questions: AskAsync copies and validates the question",
    ),
    # ---- burndown/w11-options-ui-1 ----
    # The Options UI entry of burn-down wave 11. "bd-w11-options-ui-1:" for one --only.
    # N-bd-w10-host-1-01: the pane's Uninstall removes a count of chosen pets again, deletes the folder before it removes
    # anything, or RemoveEveryPetOfType passes born companions over, so a companion of the type keeps running from the
    # deleted folder.
    (
        "bd-w11-options-ui-1: Uninstall removes one chosen pet through RemoveOnePet again (N-bd-w10-host-1-01)",
        PETSPANE,
        # Re-pointed in marathon-1201's tick round four: the removal is RemoveFromScreen's, which the delete calls.
        b'            try { if (Program.Mainthread != null) Program.Mainthread.RemoveEveryPetOfType(id); } catch { }\n',
        b'            try { if (Program.Mainthread != null) Program.Mainthread.RemoveOnePet(id); } catch { }\n',
        "w11-options-ui-1: Uninstall removes every companion of the type through RemoveEveryPetOfType before the delete",
    ),
    (
        "bd-w11-options-ui-1: Uninstall deletes the folder before it removes the companions (N-bd-w10-host-1-01)",
        COMPANION_HOST_CS,
        # Re-pointed in marathon-1201's tick round three: the delete is the one locked plain-folder delete; the defect is
        # still the delete before the companions go. Re-pointed again in round four: the removal is the delete's own
        # admitted step, called before the folder goes.
        b'                if (beforeDelete != null) beforeDelete(typeId);\n'
        b'                if (Directory.Exists(directory)) Directory.Delete(directory, true);\n',
        b'                if (Directory.Exists(directory)) Directory.Delete(directory, true);\n'
        b'                if (beforeDelete != null) beforeDelete(typeId);\n',
        "w11-options-ui-1: Uninstall removes every companion of the type through RemoveEveryPetOfType before the delete",
    ),
    (
        "pane-fu: confirmed plain uninstall deletes the folder before its admitted callback",
        COMPANION_HOST_CS,
        b'                        beforeDelete?.Invoke(typeId);\n'
        b'                        DeleteConfirmedTree(current);\n',
        b'                        DeleteConfirmedTree(current);\n'
        b'                        beforeDelete?.Invoke(typeId);\n',
        "w11-options-ui-1: Uninstall removes every companion of the type through RemoveEveryPetOfType before the delete",
    ),
    (
        "pane-fu: plain uninstall asks an extra question before opening the folder",
        PETSPANE,
        b'                CatalogFolderOpen opened = CatalogFiles.OpenFolder(library, id, CatalogFolderAccess.ConfirmRemoval);\n',
        b'                if (!Ask("Uninstall companion")("Continue to the uninstall confirmation?")) return;\n'
        b'                CatalogFolderOpen opened = CatalogFiles.OpenFolder(library, id, CatalogFolderAccess.ConfirmRemoval);\n',
        "pane-fu: plain uninstall holds the confirmed folder before the first question and passes its identity to deletion",
    ),
    (
        "bd-w11-options-ui-1: RemoveEveryPetOfType passes born companions over (N-bd-w10-host-1-01)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        # Re-pointed by burndown/w14-host-1, which put ForgetInstalledEntry between the window walk and the return
        # (N-bd-w13-review-05): the walk's line with the statement that now follows it, the born test put back as before.
        b'                if (RemovePetInstance(pet)) removed++;\n            ForgetInstalledEntry(registry, id);\n',
        b'                if (!bornPets.Contains(pet) && RemovePetInstance(pet)) removed++;\n            ForgetInstalledEntry(registry, id);\n',
        "w11-options-ui-1: RemoveEveryPetOfType removes every window the selection takes, with no born test of its own",
    ),
    # ---- burndown/w11-tests-scripts-1 ----
    # "bd-w11-tests-scripts-1:" for one --only. The stand-down probe's replica of FullscreenScan.BlockedMonitors falls
    # behind the app's walk again (N-audit-1106-342, N-bd-w2-tests-scripts-1-03): it stops reading the extended style,
    # reads the two styles out of the app's argument order, stops skipping a click-through window, calls a framed
    # maximized window fullscreen, reads GWL_STYLE for every window, or copies the click-through pair as one bit.
    (
        "bd-w11-tests-scripts-1: the probe's replica stops reading the extended style (N-audit-1106-342)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "Program.cs"),
        b"                int extendedStyle = CountedExtendedStyle(hWnd);\n",
        b"                int extendedStyle = 0;\n",
        "w11-tests-scripts-1: the probe's replica reads each argument the app's walk offers",
    ),
    (
        "bd-w11-tests-scripts-1: the probe's replica reads the framed state before the extended style (N-audit-1106-342)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "Program.cs"),
        b"                int extendedStyle = CountedExtendedStyle(hWnd);\n"
        b"                bool framedMaximised = CountedIsFramedMaximised(hWnd);\n",
        b"                bool framedMaximised = CountedIsFramedMaximised(hWnd);\n"
        b"                int extendedStyle = CountedExtendedStyle(hWnd);\n",
        "w11-tests-scripts-1: the probe's replica reads each argument the app's walk offers",
    ),
    (
        "bd-w11-tests-scripts-1: the probe's replica lets a click-through window decide (N-audit-1106-342)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "Program.cs"),
        b"                if ((extendedStyle & ClickThroughStyle) == ClickThroughStyle) return true;\n",
        b"",
        "w11-tests-scripts-1: the probe's replica skips a click-through window",
    ),
    (
        "bd-w11-tests-scripts-1: the probe's replica calls a framed maximized window fullscreen (N-bd-w2-tests-scripts-1-03)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "Program.cs"),
        b"if (!framedMaximised && IsFullscreenOnMonitor(bounds, mon))",
        b"if (IsFullscreenOnMonitor(bounds, mon))",
        "w11-tests-scripts-1: the probe's replica skips a click-through window",
    ),
    (
        "bd-w11-tests-scripts-1: the probe's framed read reads GWL_STYLE before IsZoomed (N-bd-w2-tests-scripts-1-03)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "Program.cs"),
        b"        if (!IsZoomed(h)) return false;\n        _cStyle++;\n        int style = GetWindowLong(h, GWL_STYLE);\n",
        b"        _cStyle++;\n        int style = GetWindowLong(h, GWL_STYLE);\n        if (!IsZoomed(h)) return false;\n",
        "w11-tests-scripts-1: the probe's replica skips a click-through window",
    ),
    (
        "bd-w11-tests-scripts-1: the probe copies the click-through pair as the layered bit alone (N-audit-1106-342)",
        os.path.join(REPO, "tests", "fullscreen-standdown-probe", "Program.cs"),
        b"    private const int ClickThroughStyle = 0x00080000 | 0x00000020;\n",
        b"    private const int ClickThroughStyle = 0x00080000;\n",
        "w11-tests-scripts-1: the probe's replica skips a click-through window",
    ),
    # N-bd-w10-tests-scripts-1-01: the registry concurrency probe keeps its evidence folder on a pass again, deletes it
    # without the leaf check, or stops keeping its report on a failure.
    (
        "bd-w11-tests-scripts-1: the registry probe keeps its evidence folder on a pass (N-bd-w10-tests-scripts-1-01)",
        os.path.join(REPO, "tests", "Test-PetTypeRegistryConcurrency.ps1"),
        b"        [IO.Directory]::Delete($evidence, $true)\n        $evidenceRemoved",
        b"        $evidenceRemoved",
        "w11-tests-scripts-1: the registry concurrency probe removes its evidence folder",
    ),
    (
        "bd-w11-tests-scripts-1: the registry probe deletes its evidence folder without the leaf check (N-bd-w10-tests-scripts-1-01)",
        os.path.join(REPO, "tests", "Test-PetTypeRegistryConcurrency.ps1"),
        b"(Split-Path -Leaf $evidence) -cnotmatch '^pettyperegistry-concurrency-[0-9a-f]{32}$') {",
        b"$false) {",
        "w11-tests-scripts-1: the registry concurrency probe removes its evidence folder",
    ),
    (
        "bd-w11-tests-scripts-1: the registry probe writes its report on a pass inside the finally (N-bd-w10-tests-scripts-1-01)",
        os.path.join(REPO, "tests", "Test-PetTypeRegistryConcurrency.ps1"),
        b"    if (-not $passed) {\n",
        b"    if ($true) {\n",
        "w11-tests-scripts-1: the registry concurrency probe removes its evidence folder",
    ),
    # ---- burndown/w12-host-1 ----
    # The host entry of burn-down wave 12. "bd-w12-host-1:" for one --only.
    # N-bd-w11-options-ui-1-01: RemoveEveryPetOfType stops dropping the type's births still queued in the tick host, or
    # drops them through a map OpenBornTickPet never reads, so a birth still activates with a window from the deleted folder.
    (
        "bd-w12-host-1: an uninstall leaves the type's births still queued (N-bd-w11-options-ui-1-01)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            RemovePendingBirthsOfInstalledType(tickHost, tickEntries, id);\n",
        b"",
        "w12-host-1: an uninstall first drops the births of the type still queued",
    ),
    (
        "bd-w12-host-1: an uninstall drops births through an empty map (N-bd-w11-options-ui-1-01)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            RemovePendingBirthsOfInstalledType(tickHost, tickEntries, id);\n",
        b"            RemovePendingBirthsOfInstalledType(tickHost, new Dictionary<string, CompanionTypeRegistry.Entry>(), id);\n",
        "w12-host-1: an uninstall first drops the births of the type still queued",
    ),
    # ---- burndown/w13-shimeji-host-1 ----
    # N-bd-w12-review-02: the self-test runner stops naming DEGRADED lines beside the verdict, so a run that left a leg
    # unexercised prints a plain ok again and its note dies with the marker. "bd-w13-shimeji-host-1:" for one --only.
    (
        "bd-w13-shimeji-host-1: the self-test runner prints a plain ok over a DEGRADED marker (N-bd-w12-review-02)",
        os.path.join(REPO, "tests", "Invoke-SelfTests.ps1"),
        b"            if ($degraded.Count -gt 0) {\n",
        b"            if ($false) {\n",
        "w13-shimeji-host-1: the self-test runner reads DEGRADED lines from a green marker and names them beside the verdict",
    ),
    # ---- burndown/w14-host-1 ----
    # N-bd-w13-review-05: RemoveEveryPetOfType stops taking the type's registry entry off its id, or does it only when a
    # window was removed, so a kept companion's hold leaves the deleted library copy's entry answering the next stage of
    # the id. "bd-w14-host-1:" for one --only.
    (
        "bd-w14-host-1: an uninstall leaves the type's registry entry on its id (N-bd-w13-review-05)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            ForgetInstalledEntry(registry, id);\n",
        b"",
        "w14-host-1: an uninstall takes the type's registry entry off its id after its windows",
    ),
    (
        "bd-w14-host-1: an uninstall forgets the entry only when it removed a window (N-bd-w13-review-05)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"            ForgetInstalledEntry(registry, id);\n",
        b"            if (removed > 0) ForgetInstalledEntry(registry, id);\n",
        "w14-host-1: an uninstall takes the type's registry entry off its id after its windows",
    ),
    # The w14 WITNESS (w14 review): ForgetInstalledEntry hands the entry to DropIfUnused, the defect's shape, which leaves a
    # held entry on its id. No assertion before the witness reads ForgetInstalledEntry, so the witness must be the failure
    # the run reports; the witness it replaced re-checked what the w11-options-ui-1 block asserts first and never could be.
    # mutate-selftest-guards grades the same mutant through --shimeji-window-selftest.
    (
        "bd-w14-host-1: ForgetInstalledEntry leaves a held entry on its id, the WITNESS (N-bd-w13-review-05)",
        os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
        b"                registry.Forget(entry);\n",
        b"                registry.DropIfUnused(entry);\n",
        "w14-host-1: WITNESS ForgetInstalledEntry was located",
    ),
    # N-bd-w14-review-08 (marathon 1201, host lane): the witness matched the lookup followed by any text without ; { or },
    # so each of these kept it true while nothing was ever forgotten. It now compares the comment-stripped condition as
    # text. "bd-w14-review-08:" for one --only.
    (
        "bd-w14-review-08: ForgetInstalledEntry's condition is negated (N-bd-w14-review-08)",
        STARTUP,
        b"            if (registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId))\n",
        b"            if (!(registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId)))\n",
        "w14-host-1: WITNESS ForgetInstalledEntry was located",
    ),
    (
        "bd-w14-review-08: ForgetInstalledEntry's condition gains a false conjunct (N-bd-w14-review-08)",
        STARTUP,
        b"            if (registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId))\n",
        b"            if (registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId) && false)\n",
        "w14-host-1: WITNESS ForgetInstalledEntry was located",
    ),
    (
        "bd-w14-review-08: ForgetInstalledEntry's condition gains an extra type test (N-bd-w14-review-08)",
        STARTUP,
        b"            if (registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId))\n",
        b"            if (registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId) && entry.IsTransient)\n",
        "w14-host-1: WITNESS ForgetInstalledEntry was located",
    ),
    # ---- burndown/w14-packaging-ci-1 ----
    # N-bd-w13-contracts-1-02: the shipped-DLL scan loses a build-identity rule (graded by the synthetic leg that rule
    # serves, the first leg to fail), or the freshness check stops proving, recording, throwing or redacting what it
    # finds. "bd-w14-packaging-ci-1:" for one --only.
    (
        "bd-w14-packaging-ci-1: a Source Link record is no longer a finding (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"        if ($record.Kind -eq $script:SourceLinkRecordKind) { $findings.Add('a Source Link record in the embedded PDB') }\n",
        b"        if ($false) { $findings.Add('a Source Link record in the embedded PDB') }\n",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a Source Link record is reported",
    ),
    (
        "bd-w14-packaging-ci-1: the stand-in accounts are no longer waived (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"        if (@($script:BuildIdentityStandInAccounts | Where-Object { $_ -ieq $account }).Count -gt 0) { continue }\n",
        b"\n",
        "w14-packaging-ci-1: the build-identity scan proves the leg: the clean control",
    ),
    (
        "bd-w14-packaging-ci-1: an escaped drive path reads as a UNC root (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        rb"$script:UncRootPattern = [regex] '(?<![\\/:A-Za-z0-9])",
        rb"$script:UncRootPattern = [regex] '(?<![\\/A-Za-z0-9])",
        "w14-packaging-ci-1: the build-identity scan proves the leg: the clean control",
    ),
    (
        "bd-w14-packaging-ci-1: a finding quotes the profile path it matched (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"        $kinds.Add('user-profile path')\n",
        b"        $kinds.Add('user-profile path ' + $match.Value)\n",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a user-profile path in a document name is reported",
    ),
    (
        "bd-w14-packaging-ci-1: the DLL bytes are no longer read (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"    foreach ($view in @(Get-ByteTextViews $Image)) {\n",
        b"    foreach ($view in @()) {\n",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a user-profile path in the ASCII DLL bytes is reported",
    ),
    (
        "bd-w14-packaging-ci-1: UTF-16 at an even offset is no longer read (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"    $views.Add([pscustomobject]@{ Encoding = 'UTF-16'; Text = [Text.Encoding]::Unicode.GetString($Bytes) })\n",
        b"    $null = 0\n",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a user-profile path in the UTF-16 DLL bytes at an even offset",
    ),
    (
        "bd-w14-packaging-ci-1: UTF-16 at an odd offset is no longer read (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"        $views.Add([pscustomobject]@{ Encoding = 'UTF-16'; Text = [Text.Encoding]::Unicode.GetString($Bytes, 1, $Bytes.Length - 1) })\n",
        b"        $null = 0\n",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a UNC root in the UTF-16 DLL bytes at an odd offset",
    ),
    (
        "bd-w14-packaging-ci-1: the freshness check trusts the scan unproved (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b"$identityProof = @(Test-BuildIdentityScan)\n",
        b"$identityProof = @([pscustomobject]@{ Name = 'skipped'; Passed = $true; Detail = '' })\n",
        "w14-packaging-ci-1: the freshness check proves the build-identity scan on synthetic images before the zip loop",
    ),
    (
        "bd-w14-packaging-ci-1: each DLL's build-identity findings are dropped (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b"        foreach ($kind in $identity.Findings) { $buildIdentityOffenders.Add($bpZip.Name + ' -> ' + $bpDll.FullName + ' : ' + $kind) }\n",
        b"        foreach ($kind in $identity.Findings) { $null = $kind }\n",
        "w14-packaging-ci-1: every one of our DLLs in every zip is judged for a build identity",
    ),
    (
        "bd-w14-packaging-ci-1: a build-identity finding is printed, never thrown (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        # Re-pointed for N-bd-w14-review-06: the identity sentence joins the run's one verdict list, $verdicts.
        b'    $verdicts.Add("$($buildIdentityOffenders.Count) build-identity finding(s) in published DLLs: a Source Link " +\n',
        b'    Write-Host ("$($buildIdentityOffenders.Count) build-identity finding(s) in published DLLs: a Source Link " +\n',
        "w14-packaging-ci-1: a build-identity finding adds a verdict",
    ),
    (
        "bd-w14-packaging-ci-1: the CodeView line quotes the path again (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        # Re-pointed at the step 11 master merge (RESOLUTION-w14.md section 8): the CodeView line is master's count line in
        # Get-ModuleZipPrivacyVerdict; the mutant appends the path the pattern matched to it. Same intent.
        b'''            $buildPath.Add($Name + ' -> ' + $dll.Name + " : $codeView CodeView build path(s)")\n''',
        b'''            $buildPath.Add($Name + ' -> ' + $dll.Name + " : $codeView CodeView build path(s) " + $CodeViewPattern.Match([Text.Encoding]::GetEncoding(28591).GetString($dll.Bytes)).Value)\n''',
        "w14-packaging-ci-1: the shipped-DLL scan prints no path it found",
    ),
    # RETIRED 2026-11-20 at the step 11 master merge (RULINGS PKG-4, moved into the merge commit by R-9):
    # "bd-w14-packaging-ci-1: the document line quotes the name again (N-bd-w13-contracts-1-02)" mutated the burn-down's
    # per-DLL document-name line in packaging/Test-ModulePublishFreshness.ps1. The merge keeps master's zip loop verbatim
    # (R-9), where Get-ModuleZipPrivacyVerdict judges document names with Test-AbsoluteDocumentName and prints only
    # counts, so that print site is gone and there is no line to re-point to. Recorded in the merge commit's message and,
    # at step 12, in the ledger.
    # Fix round after the review of N-bd-w13-contracts-1-02: the verdict and proof CONDITIONS, the redaction of any
    # spelling, the exact leg count, the real-input witness for the CustomDebugInformation read, and the pattern gaps.
    (
        "bd-w14-packaging-ci-1: an identity-only failure no longer throws, -gt 1 (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        # Re-pointed for N-bd-w14-review-06: the condition is the run's one throw, the file's last statement. The Source Link
        # run carries two verdicts and still throws under -gt 1; the identity-only run carries one and is the first to pass.
        b"if ($verdicts.Count -gt 0) {\n",
        b"if ($verdicts.Count -gt 1) {\n",
        "w14-packaging-ci-1: run on a DLL whose only finding is a user-profile path in its bytes",
    ),
    (
        "bd-w14-packaging-ci-1: the shipped-DLL verdicts never throw (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        # Re-pointed for N-bd-w14-review-06: the condition is the run's one throw, so with it gone the first run that should
        # throw, the Source Link run (its SourceLink and identity verdicts both carried), is the one that fails.
        b"if ($verdicts.Count -gt 0) {\n",
        b"if ($false -and $verdicts.Count -gt 0) {\n",
        "w14-packaging-ci-1: run on a DLL whose only finding is a Source Link record",
    ),
    (
        "bd-w14-packaging-ci-1: the freshness check trusts a failed proof leg (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b"$identityProofFailed = @($identityProof | Where-Object { -not $_.Passed })\n",
        b"$identityProofFailed = @()\n",
        "w14-packaging-ci-1: run with one proof leg of two failing, the freshness check refuses before the zip loop",
    ),
    # RETIRED 2026-11-20 at the step 11 master merge (RULINGS PKG-4, moved into the merge commit by R-9):
    # "bd-w14-packaging-ci-1: the document line prints the name by interpolation (N-bd-w13-contracts-1-02)" mutated the
    # same burn-down document-name line as the retired case above; master's verdict prints counts only, so no print site
    # remains to re-point to. Recorded in the merge commit's message and, at step 12, in the ledger.
    (
        "bd-w14-packaging-ci-1: a misread compilation options count is no longer refused (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b"            $compilationOptionsMisread.Add($bpZip.Name + ' -> ' + $bpDll.FullName)\n",
        b"            $null = 0\n",
        "w14-packaging-ci-1: run on a DLL whose embedded PDB reads back no compilation options record",
    ),
    (
        "bd-w14-packaging-ci-1: a LocalScope row is misread four bytes short (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"        ($methodDef + $width[5] + $width[3] + $width[4] + 8),    # 0x32 LocalScope",
        b"        ($methodDef + $width[5] + $width[3] + $width[4] + 4),    # 0x32 LocalScope",
        "w14-packaging-ci-1: the CustomDebugInformation read finds one C# compilation options record per embedded PDB",
    ),
    (
        "bd-w14-packaging-ci-1: the CustomDebugInformation parent index is misread as wide (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"    if ($largest -ge 0x800) { $hasCustomDebugInformation = 4 }\n",
        b"    if ($largest -ge 0x8) { $hasCustomDebugInformation = 4 }\n",
        "w14-packaging-ci-1: the CustomDebugInformation read finds one C# compilation options record per embedded PDB",
    ),
    (
        "bd-w14-packaging-ci-1: a proof leg is deleted (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"        @('a Source Link record is reported', @{ Documents = $clean.Documents; Records = @($clean.Records[0],\n"
        b"          @{ Kind = $script:SourceLinkRecordKind; Text = '{\"documents\":{\"/_/*\":\"https://example.invalid/*\"}}' }) },\n"
        b"          '', '', @('a Source Link record in the embedded PDB'), $false),\n",
        b"",
        "w14-packaging-ci-1: WITNESS the build-identity scan's synthetic proof ran exactly its 11 legs",
    ),
    (
        "bd-w14-packaging-ci-1: an account segment ended by a control byte passes again (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        rb"""(?![^\\/\x00-\x1f"*:<>?|])'""",
        rb"""(?=[\\/"\x00]|$)'""",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a user-profile path whose account segment ends at a control byte",
    ),
    (
        "bd-w14-packaging-ci-1: a forward-slash UNC root passes again (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        # Re-pointed by lane bl/e (N-bd-w14-review-07 added the forward long form to this alternative). Same intent.
        rb"""|(?<!\+)//(?:[?.]/UNC/)?(?<host>[A-Za-z0-9][A-Za-z0-9._$-]{0,62})/(?<share>[A-Za-z0-9._$ -]{0,79}[A-Za-z0-9_$]))'""",
        rb""")'""",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a forward-slash UNC root in the ASCII DLL bytes",
    ),
    (
        "bd-w14-packaging-ci-1: the forward-slash UNC rule reads base64 as a root (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        # Re-pointed by lane bl/e (N-bd-w14-review-07). Same intent: the "+" guard goes.
        rb"""|(?<!\+)//(?:[?.]/UNC/)?(?<host>""",
        rb"""|//(?:[?.]/UNC/)?(?<host>""",
        "w14-packaging-ci-1: the build-identity scan proves the leg: the clean control",
    ),
    (
        "bd-w14-packaging-ci-1: a long-form UNC root passes again (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        rb"""(?:[?.]\\+UNC\\+)?""",
        b"",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a long-form UNC root in the UTF-16 DLL bytes",
    ),
    (
        "bd-w14-packaging-ci-1: the stand-in host waives every share again (N-bd-w13-contracts-1-02)",
        os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
        b"        $root = $hostName + '" + bytes([92]) + b"' + $match.Groups['share'].Value\n",
        b"        $root = $hostName + '" + bytes([92]) + b"home'\n",
        "w14-packaging-ci-1: the build-identity scan proves the leg: a UNC root on the stand-in host under another share",
    ),
    # Adopted at the step 11 master merge (RESOLUTION-w14.md section 8), relabelled for N-bd-w14-review-06: master's
    # SourceLink decision stops adding its sentence, so the Source Link run's one throw carries the identity verdict alone
    # (it was "... the SourceLink refusal no longer throws before the build-identity pass (N-bd-w14-review-06 order)",
    # the interim order the merge held). The section runs' own scratch folder is removed; that mutant leaves one empty
    # dac-hardening-w14-<guid> folder in the harness run's TEMP, by design.
    (
        "bd-w14-packaging-ci-1: the SourceLink verdict is dropped, the one throw carries the identity finding alone (N-bd-w14-review-06)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b"if ($sourceLinkOffenders.Count -gt 0) {\n",
        b"if ($false) {\n",
        "w14-packaging-ci-1: run on a DLL whose only finding is a Source Link record",
    ),
    # N-bd-w14-review-06, the ORDERING case: the freshness block's own throw restored byte for byte as it stood before the
    # fix, so a version mismatch ends the run before the AgentBroker, Fortunes and shipped-DLL sections report. The w8-studio-1
    # measure accepts that throw (one throw of the list after STALE is its shape), so the ordering run is what fails.
    (
        "bd-w14-packaging-ci-1: ORDERING the freshness verdicts throw early again and hide the later sections (N-bd-w14-review-06)",
        os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
        b'if ($verdicts.Count -eq 0) {\n    Write-Host "All $($ids.Count) published module payload(s) are current with their source."\n}\n',
        b"if ($verdicts.Count -gt 0) {\n    Write-Host ''\n    throw ($verdicts -join ' ')\n}\n\n"
        b'Write-Host "All $($ids.Count) published module payload(s) are current with their source."\n',
        "w14-packaging-ci-1: a freshness failure does not hide the later sections",
    ),
    (
        "bd-w14-packaging-ci-1: the section runs leave their scratch folder behind",
        os.path.join(REPO, "tests", "runtime-hardening-selftest.ps1"),
        b"        if ([IO.Directory]::Exists($w14Scratch)) { [IO.Directory]::Delete($w14Scratch, $false) }\n",
        b"        $null = 0\n",
        "w14-packaging-ci-1: the section runs wrote their planted zip under a scratch folder this file created, and the folder is gone",
    ),
    # ---- burndown/host-policy-1 ----
    # N-parity-1107-03 C7: the scenario/2 candidate route's order (runtime-hardening-selftest.ps1, host-policy-1 block). Each
    # case breaks the ORDER or adds the parameter, never deletes the guarded statement. "bd-host-policy-1: registry".
    (
        "bd-host-policy-1: registry candidate scanned again at the route instead of from the single read",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
        b"            if (scenarioFile.Scan != null && scenarioFile.Scan.Candidate)\n",
        b"            if (ParityScenarioScan.Scan(File.ReadAllBytes(scenarioFile.Argument)).Candidate)\n",
        "host-policy-1: the scan is taken from the single read",
    ),
    (
        "bd-host-policy-1: registry drift self-test runs before the output claim",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
        b"            ParityRun.TraceClaim claim = ParityRun.TraceClaim.Claim(scenario, args[at + 2], args[at + 3], args[at + 4], log);\n",
        b"            string early;\n            ParityLoadedEngine earlyEngine = ParityLoadedEngine.Read(ParityEnginePaths.Process, out early);\n"
        b"            if (scenario.Scan != null && scenario.Scan.Candidate && earlyEngine != null && !ParityPolicyRegistry.EnsureVerified(earlyEngine, early, log)) return 2;\n"
        b"            ParityRun.TraceClaim claim = ParityRun.TraceClaim.Claim(scenario, args[at + 2], args[at + 3], args[at + 4], log);\n",
        "host-policy-1: the output claim precedes the registry drift",
    ),
    (
        "bd-host-policy-1: registry EnsureVerified takes a table parameter",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityPolicyRegistry.cs"),
        b"        internal static bool EnsureVerified(ParityLoadedEngine engine, string runId, TextWriter log)\n",
        b"        internal static bool EnsureVerified(ParityLoadedEngine engine, string runId, TextWriter log, IList<ParityPolicyRow> table = null)\n",
        "host-policy-1: EnsureVerified takes no table parameter",
    ),
    # N-parity-1107-03 C8: the admitted route's order and the external signed-file equality (runtime-hardening-selftest.ps1,
    # host-policy-1 block). Each case breaks the ORDER, adds the parameter or renames the embedding, never deletes the statement.
    (
        'bd-host-policy-1: registry lookup runs before the drift self-test',
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
        b'                if (!ParityPolicyRegistry.EnsureVerified(engine, runId, log)) return 2;\n                admission = ParityPolicyRegistry.Admission.Find(scenarioFile.Sha256);\n',
        b'                admission = ParityPolicyRegistry.Admission.Find(scenarioFile.Sha256);\n                if (!ParityPolicyRegistry.EnsureVerified(engine, runId, log)) return 2;\n',
        'host-policy-1: EnsureVerified precedes Find',
    ),
    (
        'bd-host-policy-1: registry Find takes a table parameter',
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityPolicyRegistry.cs"),
        b'            internal static Admission Find(string scenarioSha256)\n',
        b'            internal static Admission Find(string scenarioSha256, IList<ParityPolicyRow> table = null)\n',
        'host-policy-1: EnsureVerified precedes Find',
    ),
    (
        'bd-host-policy-1: registry admitted pets loaded before the pack is hashed',
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
        b'                if (admission == null)\n                {\n                    pets = LoadPets(petsDir, log, scriptSites);\n',
        b'                if (admission == null || admission != null)\n                {\n                    pets = LoadPets(petsDir, log, scriptSites);\n',
        'host-policy-1: the admitted branch hashes the pack before LoadPets',
    ),
    (
        'bd-host-policy-1: registry INPUT-ADMITTED written before the pack comparison',
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
        b'                {\n                    if (!string.Equals(packSha256, admission.Row.PackSha256, StringComparison.Ordinal))\n',
        b'                {\n                    log.WriteLine(ParityRunLog.InputAdmittedLine(ParityPolicyRegistry.VerifiedDigest, admission.Row, scenarioFile.Sha256, packSha256, runId));\n                    if (!string.Equals(packSha256, admission.Row.PackSha256, StringComparison.Ordinal))\n',
        'host-policy-1: INPUT-ADMITTED follows the registered-pack comparison',
    ),
    (
        'bd-host-policy-1: registry project embeds the registry under another LogicalName',
        os.path.join(REPO, "src", "DesktopAICompanion_Portable.csproj"),
        b'LogicalName="DesktopAICompanion.ShimejiParity.PolicyRegistry.json" />',
        b'LogicalName="DesktopAICompanion.ShimejiParity.PolicyRegistry2.json" />',
        'host-policy-1: the installed REGISTRY.json and schema equal their signed SHA-256',
    ),
    # ---- burndown/coordinator ----
    # N-bd-w4-contracts-1-01: the WarningLevel 4 pin comes back in modules\Directory.Build.props, or one module project pins
    # a level one below its framework's (runtime-hardening-selftest.ps1, coordinator block). "bd-coordinator:" for one --only.
    (
        "bd-coordinator: modules Directory.Build.props pins WarningLevel 4 again (N-bd-w4-contracts-1-01)",
        os.path.join(REPO, "modules", "Directory.Build.props"),
        b"    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n  </PropertyGroup>\n",
        b"    <WarningLevel>4</WarningLevel>\n    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n  </PropertyGroup>\n",
        "coordinator: no module project pins a WarningLevel below its target framework's default",
    ),
    (
        "bd-coordinator: a module project pins WarningLevel 9 under net10 (N-bd-w4-contracts-1-01)",
        os.path.join(REPO, "modules", "BlinkingLed", "BlinkingLed.csproj"),
        b"    <TargetFramework>net10.0-windows</TargetFramework>\n",
        b"    <TargetFramework>net10.0-windows</TargetFramework>\n    <WarningLevel>9</WarningLevel>\n",
        "coordinator: no module project pins a WarningLevel below its target framework's default",
    ),
    # Round 2: a project whose framework floor cannot be read is named, never exempt in silence. One module project
    # moves to TargetFrameworks (plural), or takes its TFM from a property; the WITNESS must fail naming that project.
    (
        "bd-coordinator: a module project names TargetFrameworks (plural) and is not judged (N-bd-w4-contracts-1-01)",
        os.path.join(REPO, "modules", "TestModule", "TestModule.csproj"),
        b"    <TargetFramework>net10.0-windows</TargetFramework>\n",
        b"    <TargetFrameworks>net10.0-windows</TargetFrameworks>\n",
        "coordinator: the module warning-level scan judged every module project it read against a framework floor of"
        " at least 5 -- could not judge TestModule.csproj: TargetFrameworks=net10.0-windows",
    ),
    (
        "bd-coordinator: a module project sets its TFM through a property and is not judged (N-bd-w4-contracts-1-01)",
        os.path.join(REPO, "modules", "PetStudio", "PetStudio.csproj"),
        b"    <TargetFramework>net10.0-windows</TargetFramework>\n",
        b"    <BdcModuleFramework>net10.0-windows</BdcModuleFramework>\n"
        b"    <TargetFramework>$(BdcModuleFramework)</TargetFramework>\n",
        "coordinator: the module warning-level scan judged every module project it read against a framework floor of"
        " at least 5 -- could not judge PetStudio.csproj: TargetFramework=$(BdcModuleFramework)",
    ),
    # N-audit-1106-017: a module ZIP ships a third-party library without its licence text again: the NodaTime licence item
    # leaves Reminder's project, or Fortunes' ONNX Runtime licence item goes back under the Exists condition it had, which
    # skipped it in silence when the package path was missing (runtime-hardening-selftest.ps1, coordinator block).
    (
        "bd-coordinator: reminder.zip ships NodaTime without its licence again (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
        b'    <None Include="..\\..\\packaging\\licenses\\NODATIME_LICENSE.txt">\n'
        b"      <Link>NODATIME_LICENSE.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n",
        b"",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition",
    ),
    (
        "bd-coordinator: a module licence item is skipped in silence when its file is missing (N-audit-1106-017)",
        FORTUNES_CSPROJ,
        b'    <None Include="$(PkgMicrosoft_ML_OnnxRuntime)\\LICENSE">\n',
        b'    <None Include="$(PkgMicrosoft_ML_OnnxRuntime)\\LICENSE"\n'
        b"          Condition=\"Exists('$(PkgMicrosoft_ML_OnnxRuntime)\\LICENSE')\">\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition",
    ),
    # Round 2 (the round 1 review's finding): a licence item is still skipped in silence when the ItemGroup that holds
    # it carries the Condition, or when a later None Remove takes it out again, by its own path or by a wildcard the
    # check cannot resolve. Each expected text names the item and the reason, so the case proves its own branch.
    (
        "bd-coordinator: a module licence ItemGroup is skipped in silence under its own Condition (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
        b"  <ItemGroup>\n"
        b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n',
        b"  <ItemGroup Condition=\"Exists('$(BdcNoSuchProperty)')\">\n"
        b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n',
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Reminder ICALNET_LICENSE.txt: skipped in silence under a Condition on its ItemGroup",
    ),
    (
        "bd-coordinator: a None Remove takes a module licence out again (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Remembrance", "Remembrance.csproj"),
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n",
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n"
        b"  <ItemGroup>\n"
        b'    <None Remove="..\\..\\packaging\\licenses\\TENSORS_LICENSE.txt" />\n'
        b"  </ItemGroup>\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Remembrance TENSORS_LICENSE.txt: a None Remove can take it out again (",
    ),
    (
        "bd-coordinator: a wildcard None Remove can take every module licence out again (N-audit-1106-017)",
        FORTUNES_CSPROJ,
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n",
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n"
        b"  <ItemGroup>\n"
        b'    <None Remove="..\\..\\packaging\\licenses\\*.txt" />\n'
        b"  </ItemGroup>\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Fortunes ONNXRUNTIME_LICENSE.txt: a None Remove can take it out again (",
    ),
    # Round 3 (the round 2 review's finding): a Condition on a metadata element inside a licence item. MSBuild drops the
    # CopyToOutputDirectory whose Condition is false, so the item is not copied, while the element still reads as present.
    (
        "bd-coordinator: a Condition on a module licence item's CopyToOutputDirectory stops it being copied (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
        b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n'
        b"      <Link>ICALNET_LICENSE.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n",
        b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n'
        b"      <Link>ICALNET_LICENSE.txt</Link>\n"
        b"      <CopyToOutputDirectory Condition=\"'1'=='2'\">PreserveNewest</CopyToOutputDirectory>\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Reminder ICALNET_LICENSE.txt: a Condition on its CopyToOutputDirectory metadata can stop it shipping in silence",
    ),
    # Round 3, the round 2 review's other probed shapes. MSBuild, run on a scratch project, drops the item or sets it to
    # Never in each, while the round 2 check passed. One case per code path: the Choose, the Update, the reference
    # disjunct (which the wildcard Remove above no longer proves alone, since GetFullPath refuses a "*" under Windows
    # PowerShell and the fallback refuses it too), the Exclude, and one Remove spelling that needs every normalisation
    # step at once (item type case, %XX decoding, "." and ".." resolution, path case) to be recognised.
    (
        "bd-coordinator: a module licence item in a Choose's Otherwise is dropped when the When is true (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
        b'    <None Include="..\\..\\packaging\\licenses\\NODATIME_NOTICE.txt">\n'
        b"      <Link>NODATIME_NOTICE.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n",
        b"  </ItemGroup>\n"
        b"  <Choose>\n"
        b"    <When Condition=\"'$(BdcNoSuchProperty)'==''\">\n"
        b"      <PropertyGroup>\n"
        b"        <BdcLicenceBranch>when</BdcLicenceBranch>\n"
        b"      </PropertyGroup>\n"
        b"    </When>\n"
        b"    <Otherwise>\n"
        b"      <ItemGroup>\n"
        b'        <None Include="..\\..\\packaging\\licenses\\NODATIME_NOTICE.txt">\n'
        b"          <Link>NODATIME_NOTICE.txt</Link>\n"
        b"          <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"        </None>\n"
        b"      </ItemGroup>\n"
        b"    </Otherwise>\n"
        b"  </Choose>\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Reminder NODATIME_NOTICE.txt: inside a Choose, whose branch this check cannot evaluate",
    ),
    (
        "bd-coordinator: a None Update sets a module licence item to Never (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Remembrance", "Remembrance.csproj"),
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n",
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n"
        b"  <ItemGroup>\n"
        b'    <None Update="..\\..\\packaging\\licenses\\NAUDIO_LICENSE.txt" CopyToOutputDirectory="Never" />\n'
        b"  </ItemGroup>\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Remembrance NAUDIO_LICENSE.txt: a None Update can change it (..\\..\\packaging\\licenses\\NAUDIO_LICENSE.txt)",
    ),
    (
        "bd-coordinator: a None Update through a property reference sets a module licence item to Never (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Remembrance", "Remembrance.csproj"),
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n",
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n"
        b"  <ItemGroup>\n"
        b'    <None Update="$(MSBuildProjectDirectory)\\..\\..\\packaging\\licenses\\NAUDIO_LICENSE.txt" CopyToOutputDirectory="Never" />\n'
        b"  </ItemGroup>\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Remembrance NAUDIO_LICENSE.txt: a None Update can change it ($(MSBuildProjectDirectory)\\..\\..\\packaging\\licenses\\",
    ),
    (
        "bd-coordinator: an Exclude naming a module licence item drops it (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
        b'    <None Include="..\\..\\packaging\\licenses\\NODATIME_LICENSE.txt">\n',
        b'    <None Include="..\\..\\packaging\\licenses\\NODATIME_LICENSE.txt" Exclude="..\\..\\packaging\\licenses\\NODATIME_LICENSE.txt">\n',
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Reminder NODATIME_LICENSE.txt: an Exclude on it can drop it (..\\..\\packaging\\licenses\\NODATIME_LICENSE.txt)",
    ),
    (
        "bd-coordinator: a None Remove spelled another way takes a module licence out again (N-audit-1106-017)",
        os.path.join(REPO, "modules", "Remembrance", "Remembrance.csproj"),
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n",
        b"      <Link>TENSORS_THIRD_PARTY_NOTICES.txt</Link>\n"
        b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
        b"    </None>\n"
        b"  </ItemGroup>\n"
        b"  <ItemGroup>\n"
        b'    <none Remove=".\\..\\..\\Packaging\\licenses\\x\\..\\NAUDIO_LICENSE%2Etxt" />\n'
        b"  </ItemGroup>\n",
        "coordinator: each module on the fixed licence list ships the licence texts of the libraries it carries, with no Condition"
        " -- Remembrance NAUDIO_LICENSE.txt: a None Remove can take it out again (.\\..\\..\\Packaging\\licenses\\x\\..\\NAUDIO_LICENSE%2Etxt)",
    ),
    # Recorded source-policy mechanisms and small span fixtures; no generic YAML-parser claim.
    ('the NuGet physical-line scanner skips colon-free continuation lines',
     HARDENING, b'        $header = [regex]::Match($line,', b"        if ($line -notmatch ':') { continue }\n        $header = [regex]::Match($line,",
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner skips explicit quoted-key lines',
     HARDENING, b'        $header = [regex]::Match($line,', b"        if ($line -cmatch '^ *\\? ') { continue }\n        $header = [regex]::Match($line,",
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner skips colon-free bare lines',
     HARDENING, b'        $header = [regex]::Match($line,', b"        if ($line -notmatch ':' -and $line -notmatch '^ *- ') { continue }\n        $header = [regex]::Match($line,",
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner skips colon-free quoted sequence lines',
     HARDENING, b'        $header = [regex]::Match($line,', b"        if ($line -notmatch ':' -and $line -cmatch '^ *- [^|>]') { continue }\n        $header = [regex]::Match($line,",
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner drops the compact mapping key window',
     HARDENING, b"            if ($header.Groups['key'].Success) { $literalIndent += $header.Groups['dash'].Length }", b'',
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner restores the greedy key prefix',
     HARDENING, b'(?<key>[A-Za-z0-9_-]+)', b'(?<key>[^:#][^:]*)',
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner permits an open flow collection at line end',
     HARDENING, b'        if ($quote -ne 0 -or $depth -ne 0) { return $false }', b'        if ($quote -ne 0) { return $false }',
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner permits flow counter underflow',
     HARDENING, b'                    if ($depth -eq 0) { return $false }', b'',
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('the NuGet physical-line scanner treats NBSP as an inline comment separator',
     HARDENING, b'                if ($character -eq 35 -and ($at -eq 0 -or " `t".Contains([string]$value[$at - 1]))) { $end = $at; break }', b'                if ($character -eq 35 -and ($at -eq 0 -or [char]::IsWhiteSpace($value[$at - 1]))) { $end = $at; break }',
     'preserves opaque scalar blocks and refuses multiline quoted headers'),
    ('build.yml: the NuGet pack exists inside a keyless multiline flow scalar',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v7_span_variant(match, 'keyless-flow'), 'packs the module-author NuGet packages'),
    ('build.yml: the NuGet pack exists inside a colon-adjacent flow scalar',
     BUILD_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v7_span_variant(match, 'colon-flow'), 'packs the module-author NuGet packages'),
    ('release.yml: the NuGet release job exists behind an NBSP comment boundary',
     RELEASE_YML, re.compile(rb"(?s)\A.*\Z"), lambda match: nuget_v7_span_variant(match, 'nbsp-release'), 'propagates the module-author NuGet pack failure'),
    # S-016 (marathon-1106 lane G round 2), M-bare: the helper's Continue line deleted, so a git stderr line is terminating
    # again under Windows PowerShell 5.1. 5.1-only by declaration: pwsh 7.2 and later never converts redirected native stderr.
    ('S-016: the git listing runs under Stop again',
     HARDENING, b"    $ErrorActionPreference = 'Continue'\n", b'',
     'WITNESS (S-016)'),
    # ---- lane bl/e ----
    # N-remembrance-pull-shutdown-flake-01: a red module self-test run's markers stop reaching the CI artifact. The upload
    # runs on every outcome, the step stops setting the variable, release.yml's test step loses the id its upload reads, or
    # the runner reads another variable than the one the workflows set. "lane-e-evidence:" for one --only.
    ("lane-e-evidence: build.yml uploads the markers on every outcome, not on the step's failure",
     BUILD_YML,
     b"        if: ${{ !cancelled() && steps.module_selftests.outcome == 'failure' }}\n",
     b"        if: ${{ always() }}\n",
     "each workflow uploads the module self-test markers when, and only when, its module self-test step failed -- build.yml: 0 upload step(s)"),
    ("lane-e-evidence: build.yml's module self-test step stops setting the evidence folder",
     BUILD_YML,
     b"        env:\n          DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE: ${{ runner.temp }}\\module-selftest-evidence\n        run: .\\tests\\Test-ModuleSelfTests.ps1 -UseCiInheritedEnvironment\n",
     b"        run: .\\tests\\Test-ModuleSelfTests.ps1 -UseCiInheritedEnvironment\n",
     "-- build.yml: that step does not set DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE"),
    ("lane-e-evidence: release.yml's test step loses the id its upload reads",
     RELEASE_YML,
     b"        id: release_tests\n",
     b"",
     "-- release.yml: that step has no id release_tests"),
    # Codex's review of lane E (14ca9b52): release.yml's upload fires on the module-only output; it falls back to the whole
    # step's failure, or the Test-ModuleSelfTests.ps1 catch stops setting that output.
    ("lane-e-evidence: release.yml uploads on any failure of its test step again",
     RELEASE_YML,
     b"        if: ${{ !cancelled() && steps.release_tests.outputs.module_selftests_failed == 'true' }}\n",
     b"        if: ${{ !cancelled() && steps.release_tests.outcome == 'failure' }}\n",
     "-- release.yml: 0 upload step(s) for that step's failure"),
    ("lane-e-evidence: release.yml's test step stops setting module_selftests_failed",
     RELEASE_YML,
     b"              if ($checkScript -ceq 'tests\\Test-ModuleSelfTests.ps1') { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value 'module_selftests_failed=true' }\n",
     b"",
     "-- release.yml: the test step does not set module_selftests_failed from the Test-ModuleSelfTests.ps1 catch alone"),
    ("lane-e-evidence: the runner reads another variable than the workflows set",
     os.path.join(REPO, "tests", "Test-ModuleSelfTests.ps1"),
     b"$evidenceVariable = 'DESKTOP_AI_COMPANION_SELFTEST_EVIDENCE'\n",
     b"$evidenceVariable = 'DESKTOP_AI_COMPANION_SELFTEST_MARKERS'\n",
     "lane bl/e: WITNESS both workflows were sliced into steps and Test-ModuleSelfTests.ps1 reads"),
    # N-bd-int-w3-10: the gate's log stops naming the commit it judged: the GATE-COMMIT line goes, or moves below the first
    # build header. "lane-e-gate-commit:" for one --only.
    ("lane-e-gate-commit: run-gate.ps1 no longer prints GATE-COMMIT",
     os.path.join(REPO, "tests", "run-gate.ps1"),
     b"    Write-Host ('GATE-COMMIT: ' + $gateCommit)\n\n",
     b"\n",
     "lane bl/e: run-gate.ps1 prints GATE-COMMIT (HEAD and the tree's state) inside its try, before the first build header"),
    ("lane-e-gate-commit: run-gate.ps1 prints GATE-COMMIT after the build has started",
     os.path.join(REPO, "tests", "run-gate.ps1"),
     b"    Write-Host ('GATE-COMMIT: ' + $gateCommit)\n\n    Write-Host '=== build (Release x64, host + modules)' -ForegroundColor Cyan\n",
     b"\n    Write-Host '=== build (Release x64, host + modules)' -ForegroundColor Cyan\n    Write-Host ('GATE-COMMIT: ' + $gateCommit)\n",
     "lane bl/e: run-gate.ps1 prints GATE-COMMIT (HEAD and the tree's state) inside its try, before the first build header"),
    # N-bd-w2-packaging-ci-1-01: catalog app.version stops following the published releases. The catalog generator stops
    # loading the release reader, build.yml's freshness step loses the token gh needs, or the reader stops asking gh for
    # published releases only. "lane-e-release:" for one --only.
    ("lane-e-release: New-ContentCatalog.ps1 stops loading the release reader",
     os.path.join(REPO, "packaging", "New-ContentCatalog.ps1"),
     b". (Join-Path $PSScriptRoot 'ReleaseVersions.ps1')\n",
     b"",
     "-- packaging\\New-ContentCatalog.ps1 does not load ReleaseVersions.ps1 and then call Get-NewestPublishedRelease"),
    ("lane-e-release: build.yml's freshness step loses GH_TOKEN",
     BUILD_YML,
     b"        env:\n          GH_TOKEN: ${{ github.token }}\n",
     b"",
     "-- build.yml's freshness step (1 found) does not give gh GH_TOKEN"),
    # N-bd-w14-review-07: the build-identity scan misses a UNC spelling again (the mixed leading pair, or the forward
    # long form), or the planted-path section run stops seeing a path printed on the warning stream: this mutant prints
    # the DLL's bytes with Write-Warning, which the old 6>&1 capture let through. "lane-e-identity:" for one --only.
    ("lane-e-identity: the UNC pattern loses the mixed leading pair",
     os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
     b"|(?:\\\\/|/\\\\)[\\\\/]*(?:[?.][\\\\/]+UNC[\\\\/]+)?(?<host>[A-Za-z0-9][A-Za-z0-9._$-]{0,62})[\\\\/]+(?<share>[A-Za-z0-9._$ -]{0,79}[A-Za-z0-9_$])",
     b"",
     "w14-packaging-ci-1: the build-identity scan proves the leg: a UNC root led by a backslash then a slash is reported"),
    ("lane-e-identity: the UNC pattern loses the forward long form",
     os.path.join(REPO, "packaging", "EmbeddedPortablePdb.ps1"),
     b"|(?<!\\+)//(?:[?.]/UNC/)?(?<host>",
     b"|(?<!\\+)//(?<host>",
     "w14-packaging-ci-1: the build-identity scan proves the leg: a forward-slash long-form UNC root is reported"),
    ("lane-e-identity: the shipped-DLL section prints a DLL's bytes on the warning stream",
     os.path.join(REPO, "packaging", "Test-ModulePublishFreshness.ps1"),
     b"        $identity = Get-BuildIdentityFindings -Image $bpDll.Bytes\n",
     b"        $identity = Get-BuildIdentityFindings -Image $bpDll.Bytes\n"
     b"        Write-Warning ([Text.Encoding]::GetEncoding(28591).GetString($bpDll.Bytes))\n",
     "w14-packaging-ci-1: run on a DLL whose only finding is a user-profile path in its bytes"),
    # Codex's review of lane E (14ca9b52): the catalog spells its release link itself again, so it can name another
    # repository than the one the selector reads.
    ("lane-e-release: New-ContentCatalog.ps1 spells the release link itself again",
     os.path.join(REPO, "packaging", "New-ContentCatalog.ps1"),
     b"releases = (Get-ReleasePageUrl) }",
     b"releases = \"https://github.com/bigfnj/desktop-ai-companion/releases\" }",
     "-- New-ContentCatalog.ps1 does not take app.releases from Get-ReleasePageUrl alone"),
    # N-bd-coordinator-02, the four gaps of the coordinator licence block: a second copy or link setting in another case,
    # an Import, an item under a Target, a rooted literal Remove against a $(...) Include, and PetStudio's libwebp notice
    # losing its copy. "lane-e-licence:" for one --only.
    ("lane-e-licence: a second, lowercase copy setting to Never beside a licence item's",
     os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
     b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n'
     b"      <Link>ICALNET_LICENSE.txt</Link>\n"
     b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n",
     b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n'
     b"      <Link>ICALNET_LICENSE.txt</Link>\n"
     b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
     b"      <copytooutputdirectory>Never</copytooutputdirectory>\n",
     "-- Reminder ICALNET_LICENSE.txt: 2 CopyToOutputDirectory settings"),
    ("lane-e-licence: a second, lowercase link beside a licence item's",
     os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
     b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n'
     b"      <Link>ICALNET_LICENSE.txt</Link>\n",
     b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n'
     b"      <Link>ICALNET_LICENSE.txt</Link>\n"
     b"      <link>elsewhere.txt</link>\n",
     "-- Reminder ICALNET_LICENSE.txt: 2 Link settings"),
    ("lane-e-licence: the licence project imports a file the check does not read",
     os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
     b'  <ItemGroup>\n    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n',
     b'  <Import Project="extra.targets" />\n  <ItemGroup>\n    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n',
     "-- Reminder: imports extra.targets"),
    ("lane-e-licence: the licence items move under a Target that never runs",
     os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
     re.compile(rb'(?s)(  <ItemGroup>\r?\n    <None Include="\.\.\\\.\.\\packaging\\licenses\\ICALNET_LICENSE\.txt">.*?\r?\n  </ItemGroup>\r?\n)'),
     lambda match: b'  <Target Name="NeverRuns">\n' + match.group(1) + b'  </Target>\n',
     "-- Reminder ICALNET_LICENSE.txt: inside a Target"),
    ("lane-e-licence: a rooted literal Remove names Fortunes' referenced ONNX Runtime licence",
     os.path.join(REPO, "modules", "Fortunes", "Fortunes.csproj"),
     b"</Project>\n",
     b'  <ItemGroup>\n    <None Remove="C:\\pkgs\\microsoft.ml.onnxruntime\\LICENSE" />\n  </ItemGroup>\n</Project>\n',
     "-- Fortunes ONNXRUNTIME_LICENSE.txt: a None Remove can take it out again (C:\\pkgs"),
    ("lane-e-licence: PetStudio's libwebp notice is no longer copied",
     os.path.join(REPO, "modules", "PetStudio", "PetStudio.csproj"),
     b'    <None Include="..\\..\\tools\\ShimejiConvert.Engine\\native\\NOTICE-libwebp.txt" Link="native\\NOTICE-libwebp.txt">\n'
     b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n",
     b'    <None Include="..\\..\\tools\\ShimejiConvert.Engine\\native\\NOTICE-libwebp.txt" Link="native\\NOTICE-libwebp.txt">\n',
     "lane bl/e: PetStudio ships native\\NOTICE-libwebp.txt as one copied item with no Condition, petstudio.zip carries it and the notices name it -- copy settings"),
    # Codex's round-2 review of lane E (c85e1e74), point 6: ONE metadata reader for the licence items (attribute or child, any
    # case), an Import inside a Directory.Build.targets reported (that file does not exist, so its leg is manual and creates
    # one), a Condition on PetStudio's copy metadata, and the committed petstudio.zip carrying the engine's notice.
    ("lane-e-licence: the metadata reader stops reading attributes",
     HARDENING,
     b"    @(@($leItem.Attributes | Where-Object { $_.LocalName -ieq $leName } | ForEach-Object { $_.Value.Trim() }) +\n",
     b"    @(@() +\n",
     "lane bl/e: WITNESS the licence metadata reader reads attribute, child and lowercase spellings"),
    ("lane-e-licence: the targets reader stops reporting an Import",
     HARDENING,
     b"$leImports = @($leDoc.SelectNodes('//*') | Where-Object { $_.LocalName -ieq 'Import' } | ForEach-Object { $_.GetAttribute('Project') })",
     b"$leImports = @()",
     "lane bl/e: WITNESS the licence metadata reader reads attribute, child and lowercase spellings"),
    ("lane-e-licence: an attribute-only licence item set to Never is judged, not missed",
     os.path.join(REPO, "modules", "Reminder", "Reminder.csproj"),
     b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt">\n'
     b"      <Link>ICALNET_LICENSE.txt</Link>\n"
     b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n"
     b"    </None>\n",
     b'    <None Include="..\\..\\packaging\\licenses\\ICALNET_LICENSE.txt" Link="ICALNET_LICENSE.txt" CopyToOutputDirectory="Never" />\n',
     "-- Reminder ICALNET_LICENSE.txt: not copied to the output"),
    ("lane-e-licence: a Condition on PetStudio's copy metadata",
     os.path.join(REPO, "modules", "PetStudio", "PetStudio.csproj"),
     b'    <None Include="..\\..\\tools\\ShimejiConvert.Engine\\native\\NOTICE-libwebp.txt" Link="native\\NOTICE-libwebp.txt">\n'
     b"      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>\n",
     b'    <None Include="..\\..\\tools\\ShimejiConvert.Engine\\native\\NOTICE-libwebp.txt" Link="native\\NOTICE-libwebp.txt">\n'
     b"      <CopyToOutputDirectory Condition=\"'$(Configuration)' == 'Never'\">PreserveNewest</CopyToOutputDirectory>\n",
     "petstudio.zip carries it and the notices name it -- a Condition on its CopyToOutputDirectory metadata"),
    ("lane-e-licence: the engine's notice changes and the committed package does not",
     os.path.join(REPO, "tools", "ShimejiConvert.Engine", "native", "NOTICE-libwebp.txt"),
     b"dwebp.exe -- bundled WebP decoder\n",
     b"dwebp.exe -- bundled WebP decoder, edited\n",
     "petstudio.zip carries it and the notices name it -- petstudio.zip ships a notice that differs from the engine's"),
    # modules-dist is out of a lane's reach, so a package WITHOUT the entry is stood for by looking for an entry it lacks.
    # Codex's round-3 review (4ff79e4a): PetStudio's project and its Directory.Build.targets are read for an Import and for a
    # None Remove or Update, as the fixed list's are. A Directory.Build.targets beside it does not exist, so that leg is manual.
    ("lane-e-licence: PetStudio's project imports a file the check does not read",
     os.path.join(REPO, "modules", "PetStudio", "PetStudio.csproj"),
     b"</Project>\n",
     b'  <Import Project="extra.targets" />\n</Project>\n',
     "petstudio.zip carries it and the notices name it -- imports extra.targets"),
    ("lane-e-licence: a None Remove in PetStudio's project names the notice",
     os.path.join(REPO, "modules", "PetStudio", "PetStudio.csproj"),
     b"</Project>\n",
     b'  <ItemGroup>\n    <None Remove="..\\..\\tools\\ShimejiConvert.Engine\\native\\NOTICE-libwebp.txt" />\n  </ItemGroup>\n</Project>\n',
     "petstudio.zip carries it and the notices name it -- a None Remove can take it out again"),
    ("lane-e-licence: the package lacks the notice entry",
     HARDENING,
     b"$_.FullName -ceq 'native/NOTICE-libwebp.txt' })",
     b"$_.FullName -ceq 'native/NOTICE-libwebp.missing' })",
     "petstudio.zip carries it and the notices name it -- petstudio.zip holds 0 native/NOTICE-libwebp.txt entries"),
    # N-fulltier-1123-06: a plain build of ModuleKit or Contracts embeds untracked or all sources again.
    # "lane-e-kitbytes:" for one --only. The ModuleKit case was retired with ModuleKit's half (115f5ba7) and returns with it
    # (72eb4985, landed by marathon-1201's ModuleKit lane).
    ("lane-e-kitbytes: ModuleKit stops setting EmbedUntrackedSources false",
     os.path.join(REPO, "src", "DesktopAICompanion.ModuleKit", "DesktopAICompanion.ModuleKit.csproj"),
     b"    <EmbedUntrackedSources>false</EmbedUntrackedSources>\n",
     b"",
     "-- DesktopAICompanion.ModuleKit EmbedUntrackedSources"),
    ("lane-e-kitbytes: Contracts embeds all sources again",
     os.path.join(REPO, "src", "DesktopAICompanion.Contracts", "DesktopAICompanion.Contracts.csproj"),
     b"    <EmbedAllSources>false</EmbedAllSources>\n",
     b"    <EmbedAllSources>true</EmbedAllSources>\n",
     "-- DesktopAICompanion.Contracts EmbedAllSources"),
    # Re-pointed by lane bl/e round 3 (Codex c85e1e74): the reader pages with gh api; the mutant drops the published filter.
    ("lane-e-release: the release reader no longer excludes drafts and pre-releases",
     os.path.join(REPO, "packaging", "ReleaseVersions.ps1"),
     b"--jq '[length], (.[] | select(.draft == false and .prerelease == false) | .tag_name)'",
     b"--jq '[length], (.[] | .tag_name)'",
     "lane bl/e: WITNESS ReleaseVersions.ps1 reads every page of published releases with gh"),
    ("lane-e-release: the release reader stops paging",
     os.path.join(REPO, "packaging", "ReleaseVersions.ps1"),
     b"& $GhPath api --paginate (",
     b"& $GhPath api (",
     "lane bl/e: WITNESS ReleaseVersions.ps1 reads every page of published releases with gh"),
    # Codex's round-3 review (4ff79e4a): the reader stops marking each page, so a page whose releases were all filtered out
    # and a failure after it can no longer be told from a gh that read nothing.
    ("lane-e-release: the release reader stops counting pages",
     os.path.join(REPO, "packaging", "ReleaseVersions.ps1"),
     b"--jq '[length], (.[] | select(.draft == false and .prerelease == false) | .tag_name)'",
     b"--jq '.[] | select(.draft == false and .prerelease == false) | .tag_name'",
     "lane bl/e: WITNESS ReleaseVersions.ps1 reads every page of published releases with gh"),
    # ---- lane bl/d ----
    # N-bd-int-w3-12: FallDetect's call site passes the staged-pet test inverted, so the production pet never raises the
    # window it landed on and a staged one would. No run reaches the raise, so the source invariant is the only grader.
    ('lane bl/d: FallDetect passes the staged-pet test to RaisesLandedWindow inverted (N-bd-int-w3-12)',
     FORMPET,
     b'if (RaisesLandedWindow(EnumWindowsForSelfTest != null, () => Program.MyData.GetWindowForeground()))\n',
     b'if (RaisesLandedWindow(EnumWindowsForSelfTest == null, () => Program.MyData.GetWindowForeground()))\n',
     'lane bl/d: FallDetect raises the landed-on window only under RaisesLandedWindow'),
    # N-bd-w6-docs-1-04: the check computes the balloon and never shows it.
    ('lane bl/d: the weekly companion check computes its balloon and never shows it (N-bd-w6-docs-1-04)',
     os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
     b'                if (balloon != null)\n'
     b'                    PostToUi(delegate\n',
     b'                if (balloon != null && balloon == null)\n'
     b'                    PostToUi(delegate\n',
     'lane bl/d: the weekly companion check shows its count in a balloon'),
    # ---- lane 1108-t ----
    # N-bd-int-w3-29: the MCP transport probe's PASS receipt carries a constant verdict again. "lane 1108-t:" for one --only.
    ('lane 1108-t: the MCP transport probe reports a constant MixedRevisionUsedForNegotiation again (N-bd-int-w3-29)',
     os.path.join(REPO, "tools", "AgentBroker.McpTransportProbe", "Program.cs"),
     b'        MixedInitializeSessionIssued = observed.MixedSessionIssued,\n',
     b'        MixedInitializeSessionIssued = observed.MixedSessionIssued, MixedRevisionUsedForNegotiation = false,\n',
     "lane 1108-t: the MCP transport probe's PASS receipt sets no member to a literal true or false"),
    # N-bd-int-w3-31 (4): the Claude smoke probe opens the native pipe with no impersonation level again.
    ('lane 1108-t: the Claude smoke probe opens the native pipe with no impersonation level again (N-bd-int-w3-31)',
     os.path.join(REPO, "tools", "AgentBroker.ClaudeSmokeProbe", "PipeOwnerProbe.cs"),
     b'            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,\n'
     b'                TokenImpersonationLevel.Identification);\n',
     b'            await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);\n',
     "lane 1108-t: the Claude smoke probe opens the native pipe at Identification, as the production client does"),
    # N-bd-int-w3-31 (1): the install stops publishing its settings stage through Publish-NewSettingsStage.
    ('lane 1108-t: the install moves its settings stage itself instead of through Publish-NewSettingsStage (N-bd-int-w3-31)',
     os.path.join(REPO, "tools", "agentbroker", "Install-LocalAgentBroker.ps1"),
     b'        Publish-NewSettingsStage $dataStage $moduleData $dataParent\n',
     b'        [IO.Directory]::Move($dataStage, $moduleData)\n',
     "lane 1108-t: the install publishes its new settings stage through Publish-NewSettingsStage"),
    # ---- lane 1129-wake ----
    # The install bypasses New-FreshAgentBrokerSettings with its own literal again. "lane 1129-wake:" for one --only.
    ('lane 1129-wake: the install writes its own settings literal instead of New-FreshAgentBrokerSettings',
     os.path.join(REPO, "tools", "agentbroker", "Install-LocalAgentBroker.ps1"),
     b"        $settings = New-FreshAgentBrokerSettings\n",
     b"        $settings = [ordered]@{ enabled = 'true'; name = 'AgentBroker'; claudePeerCredentials = 'false' }\n",
     "lane 1129-wake: the install writes the settings New-FreshAgentBrokerSettings returns at its fresh-settings site"),
    ('F-B2: the success log asks the module for Info after publication',
     MODULE_HOST_CS,
     b'                    if (log != null) log("module loaded: " + a.LoadSummary);\n',
     b'                    if (log != null) log("module loaded: " + module.Info.Id + " " + module.Info.Version);\n',
     'F-B2 MODULE_INFO_READ_ONCE_AT_ADMISSION'),
    ('F-B2: the success log reads Info through the admitted record',
     MODULE_HOST_CS,
     b'                    if (log != null) log("module loaded: " + a.LoadSummary);\n',
     b'                    if (log != null) log("module loaded: " + a.Module.Info.Id);\n',
     'F-B2 MODULE_INFO_READ_ONCE_AT_ADMISSION'),
    ('F-B2: the success log reads Info through a cast',
     MODULE_HOST_CS,
     b'                    if (log != null) log("module loaded: " + a.LoadSummary);\n',
     b'                    if (log != null) log("module loaded: " + ((IModule)module).Info.Id);\n',
     'F-B2 MODULE_INFO_READ_ONCE_AT_ADMISSION'),
    ('F-B2: the success log reads Info through a property pattern',
     MODULE_HOST_CS,
     b'                    if (log != null) log("module loaded: " + a.LoadSummary);\n',
     b'                    if (log != null && module is { Info: { } now }) log("module loaded: " + now.Id);\n',
     'F-B2 MODULE_INFO_READ_ONCE_AT_ADMISSION'),
    # ---- lane bl/d round 2 ----
    # N-audit-1106-233 (revised 2026-11-28): LoadFrom no longer names the legacy folders, or a move comes back.
    ('lane bl/d r2: LoadFrom never moves a legacy data folder (N-audit-1106-233)',
     os.path.join(REPO, "src", "dotNet", "Plugins", "ModuleHost.cs"),
     b'            NoteLegacyDataFolders(admitted.ConvertAll(x => x.Id), DataRootForSelfTest ?? Path.Combine(AppPaths.DataRoot, "modules"), log);\n',
     b'',
     'lane bl/d r2: LoadFrom names legacy data folders once'),
    ('lane bl/d rw2 point 3: a Directory.Move comes back into the module host (N-audit-1106-233)',
     os.path.join(REPO, "src", "dotNet", "Plugins", "ModuleHost.cs"),
     b'                if (!Directory.Exists(Path.Combine(dataRoot, legacy))) continue;\n',
     b'                if (!Directory.Exists(Path.Combine(dataRoot, legacy))) continue;\n'
     b'                Directory.Move(Path.Combine(dataRoot, legacy), Path.Combine(dataRoot, own));\n',
     'lane bl/d r2: LoadFrom names legacy data folders once'),
    # N-audit-1106-241 (revised): the pane marks the removal without the identity its loaded module declared.
    ('lane bl/d rw2 point 3: the pane marks an uninstall without its identity (N-audit-1106-241)',
     os.path.join(REPO, "src", "Portable", "Wpf", "ModulesPaneControl.cs"),
     # Re-pointed by marathon-1201 lane w2-hostmods (N-audit-1201-F-C04): the write goes through the MarkForRemoval seam.
     b'                        _seams.MarkForRemoval(id, admitted ?? "");\n',
     b'                        DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval(id);\n',
     'lane bl/d r2: the Modules pane marks an uninstall with the identity its loaded module declared'),
    # Round 3 (Codex ff5c1ae9, point 3b): the pane reads the module's Info afresh instead of the admission snapshot.
    ('lane bl/d r3 point 3: the pane records a fresh read of Info, not the admitted id (N-audit-1106-241)',
     os.path.join(REPO, "src", "Portable", "Wpf", "ModulesPaneControl.cs"),
     b'                        string admitted = _seams.AdmittedIdOf != null ? _seams.AdmittedIdOf(id) : null;\n',
     b'                        string admitted = LoadedInfo(id) != null ? LoadedInfo(id).Id : null;\n',
     'lane bl/d r2: the Modules pane marks an uninstall with the identity its loaded module declared'),
    # N-audit-1106-387 (revised 2026-11-28): the Modules pane's Check stops opting in, and a launch check opts in.
    ('lane bl/d r2: the Modules pane Check does not opt in to the proxy sign-in (N-audit-1106-387)',
     os.path.join(REPO, "src", "Portable", "Wpf", "ModulesPaneControl.cs"),
     b'                    return RemoteCatalogClient.RefreshSharedAsync(proxySignIn: true, cancellationToken: token);\n',
     b'                    return RemoteCatalogClient.RefreshSharedAsync(proxySignIn: false, cancellationToken: token);\n',
     "lane bl/d r2: the host's own Check, Install and Update opt in to the proxy sign-in"),
    ('lane bl/d r2: the module launch check opts in to the proxy sign-in (N-audit-1106-387)',
     os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
     b'                RemoteCatalog catalog = await RemoteCatalogClient.FetchSharedAsync(System.Threading.CancellationToken.None)\n'
     b'                    .ConfigureAwait(true);\n',
     b'                RemoteCatalog catalog = await RemoteCatalogClient.FetchSharedAsync(System.Threading.CancellationToken.None)\n'
     b'                    .ConfigureAwait(true);\n'
     b'                await RemoteCatalogClient.RefreshSharedAsync(proxySignIn: true, cancellationToken: System.Threading.CancellationToken.None);\n',
     'lane bl/d r2: nothing else in src opts in to the proxy sign-in, and no ambient mark exists'),
    # N-audit-1106-108: the screen count is taken with an unreadable card too, or Apply builds the row without it.
    ('lane bl/d r2: the screen count is taken though a card was unreadable (N-audit-1106-108)',
     os.path.join(REPO, "modules", "AgentFlow", "AgentFlowModule.cs"),
     b'                        if (sawPanel && !sawBlind) screenPrompts = pass.Unpressed.Count;\n',
     b'                        if (sawPanel) screenPrompts = pass.Unpressed.Count;\n',
     "lane bl/d r2: the sessions row is built from the tick's screen read"),
    ('lane bl/d r2: Apply builds the sessions row without the screen read (N-audit-1106-108)',
     os.path.join(REPO, "modules", "AgentFlow", "AgentFlowModule.cs"),
     b'            _sessionsLine = SessionsLine(results, scannedClaude, scannedCodex, _screenPrompts);\n',
     b'            _sessionsLine = SessionsLine(results, scannedClaude, scannedCodex);\n',
     "lane bl/d r2: the sessions row is built from the tick's screen read"),
    # N-audit-1106-216: Download selected writes over a refused pack in place again; Available online stops labelling it.
    ('lane bl/d r2: Download selected overwrites a refused pack in place (N-audit-1106-216)',
     os.path.join(REPO, "modules", "Fortunes", "FortunesModule.cs"),
     b'                    if (write == PackWrite.Leave)\n',
     b'                    if (false)\n',
     'lane bl/d r2: Download selected repairs a pack on disk through the importer'),
    ('lane bl/d r2: Available online lists a refused pack as an ordinary download (N-audit-1106-216)',
     os.path.join(REPO, "modules", "Fortunes", "FortunesModule.cs"),
     b'                    Detail = _refusedOnDisk.ContainsKey(pack.Id) ? RefusedOnDiskDetail : detail,\n',
     b'                    Detail = detail,\n',
     'lane bl/d r2: Download selected repairs a pack on disk through the importer'),
    # Point 6 (Codex bdd89f78): a new pack is written in place again instead of create-new.
    ('lane bl/d rw2 point 6: Download selected writes a new pack over whatever appeared (N-audit-1106-216)',
     os.path.join(REPO, "modules", "Fortunes", "FortunesModule.cs"),
     b'                        await WriteNewPackAsync(destination, bytes, _shutdown.Token);\n',
     b'                        await File.WriteAllBytesAsync(destination, bytes, _shutdown.Token);\n',
     'lane bl/d r2: Download selected repairs a pack on disk through the importer'),
    # Round 4 (Codex d4443cdc, point b): the repair reads the live set again instead of the digests shown at the press.
    ('lane bl/d r4: Download selected reads the live digest set during its downloads (N-audit-1106-216)',
     os.path.join(REPO, "modules", "Fortunes", "FortunesModule.cs"),
     b'            Dictionary<string, string> shown = ShownDigestsOf(pending, _refusedOnDisk);\n',
     b'            Dictionary<string, string> shown = (Dictionary<string, string>)_refusedOnDisk;\n',
     'lane bl/d r2: Download selected binds each repair to the digest shown when it was pressed'),
    # ---- lane bl/f ----
    # The Teams caption reader focuses the region it reads before each read: something a meeting participant could see.
    # Re-pointed 2026-12-04 (the Remembrance 2.13.0 release, found by --check-patterns): 3a6014b3 reads each region
    # through region.Element, so the old `container` line it targeted is gone and the row had gone NO-OP.
    ("lane bl/f: the Teams caption reader focuses the region it reads",
     os.path.join(REPO, "modules", "Remembrance", "Captions", "TeamsCaptionSource.cs"),
     b"            try { root = region.Element.GetUpdatedCache(RegionRequest()); }\n",
     b"            try { region.Element.SetFocus(); root = region.Element.GetUpdatedCache(RegionRequest()); }\n",
     "lane bl/f: the Teams caption reader only reads properties"),
    # The normal stop drops the meeting-end trim from the captions: lines after the cut audio would stay in the file.
    ("lane bl/f: the normal stop finishes the captions without the trim",
     os.path.join(REPO, "modules", "Remembrance", "RemembranceModule.cs"),
     b"                    FinishCaptions(captions, keepUntil);   // before the audio save",
     b"                    FinishCaptions(captions, null);   // before the audio save",
     "lane bl/f: both stop paths finish the captions with the trim, before the audio save"),
    # The app-closing path no longer writes the captions before its save: an exit inside the mix loses them.
    ("lane bl/f: the app-closing stop never finishes the captions",
     os.path.join(REPO, "modules", "Remembrance", "RemembranceModule.cs"),
     b"                FinishCaptions(captions, keepUntil);\n",
     b"",
     "lane bl/f: both stop paths finish the captions with the trim, before the audio save"),
    # The review round: the read-only check covers every file that touches UI Automation and the probe, not one file.
    ("lane bl/f: the captions partial reaches for a UI Automation pattern",
     os.path.join(REPO, "modules", "Remembrance", "RemembranceModule.Captions.cs"),
     b"            ICaptionSource source = _captionSource;\n",
     b"            System.Windows.Automation.AutomationElement.FocusedElement.GetCurrentPattern(null); ICaptionSource source = _captionSource;\n",
     "lane bl/f: the Teams caption reader only reads properties"),
    ("lane bl/f: the captions probe focuses each Teams window it reads",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    $root = $Window.GetUpdatedCache($request)\n",
     b"    $Window.SetFocus(); $root = $Window.GetUpdatedCache($request)\n",
     "lane bl/f: the Teams caption reader only reads properties"),
    ("F-L03 P1: the window root request caches the title again",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    $descendantRequest.Add($AE::NameProperty)\n",
     b"    $request.Add($AE::NameProperty)\n    $descendantRequest.Add($AE::NameProperty)\n",
     "F-L03 P1: only the descendants request caches Name"),
    ("F-L03 P1: discovery reads the live window title",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"try { $ownerPid = $w.Current.ProcessId }",
     b"try { $ownerPid = $w.Current.ProcessId; $unused = $w.Current.Name }",
     "F-L03 P1: only the descendants request caches Name"),
    ("F-L03 P2: a masked identifier prefix is treated as a whole match",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"$KnownIdentifiers.Contains($masked) -or",
     b"$masked.StartsWith('caption-text-#', [StringComparison]::Ordinal) -or $KnownIdentifiers.Contains($masked) -or",
     "F-L03 P2: complete screened identifiers alone are displayed"),
    ("F-L03 P2: Fluent grammar loses its end anchor",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"(?:__[a-z]+)*)\\z'",
     b"(?:__[a-z]+)*)'",
     "F-L03 P2: complete screened identifiers alone are displayed"),
    ("F-L03 P3: a class list is screened as a single identifier",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"($Text -split '\\s+')",
     b"@($Text)",
     "F-L03 P3: each class token is screened in its original order"),
    ("F-L03 P3: withheld class runs reveal their token count",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if ($screened -cne '<withheld>' -or $previous -cne '<withheld>') { $screened }",
     b"$screened",
     "F-L03 P3: each class token is screened in its original order"),
    ("F-L03 framework: unknown framework spelling is echoed",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if ($KnownFrameworks.Contains($Text)) { return $Text }",
     b"if ($KnownFrameworks -ccontains $Text) { return $Text }",
     "F-L03 framework: framework identifiers use ordinal matching"),
    ("F-L03 opt-in: raw selectors are enabled by default",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    [switch] $ShowTokens,\n",
     b"    [switch] $ShowTokens = $true,\n",
     "F-L03 opt-in: unscreened tokens require ShowTokens"),
    ("F-L03 local output: raw controls reach the console unchanged",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if ($ShowTokens) { return ConvertTo-LocalToken $Text }",
     b"if ($ShowTokens) { return $Text }",
     "F-L03 local output: printable selectors stay literal and controls cannot create a line"),
    ("F-L03 marker: raw selector rows lose their sharing marker",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"$prefix = if ($ShowTokens) { $RawMarker } else { '' }",
     b"$prefix = ''",
     "F-L03 marker: every unscreened row is marked for local reading"),
    ("F-L03 lengths: context-only rows display name lengths",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"$showLength = $eligible -and $null",
     b"$showLength = $null",
     "F-L03 lengths: only eligible nodes expose lengths in every output mode"),
    ("F-L03 lengths: eligible document and title elements display name lengths",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b" -and $r.Type -cnotin @('Window', 'TitleBar', 'Document')",
     b"",
     "F-L03 lengths: only eligible nodes expose lengths in every output mode"),
    ("F-L03 notices: the final sharing warning is missing",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"Write-SharingNotice\nif ($failed -eq $windows.Count)",
     b"if ($failed -eq $windows.Count)",
     "F-L03 notices: warnings bracket console-only output and describe the sharing limits"),
    ("F-L03 R3 policy: an enabled transcript is allowed to capture raw tokens",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if (Test-ProbePolicyEnabled $key 'EnableTranscripting') {",
     b"if ($false -and (Test-ProbePolicyEnabled $key 'EnableTranscripting')) {",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R3 policy: an inaccessible policy still allows raw output",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"} catch { return 'PowerShell transcription or module logging policy could not be checked.' }",
     b"} catch { return }",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R3 policy: the Core policy family is overlooked",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"@('Windows\\PowerShell', 'PowerShellCore')",
     b"@('Windows\\PowerShell')",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: raw output under pwsh reaches the registry gate",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if ($HostEdition -ne 'Desktop') {",
     b"if ($false) {",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: module logging does not affect raw output",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"} elseif (Test-ProbeModuleLogging $key) {",
     b"} elseif ($false -and (Test-ProbeModuleLogging $key)) {",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: the exact Utility module name is ignored",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if ([string]::Equals($moduleName, $pattern, [StringComparison]::OrdinalIgnoreCase)) { return $true }",
     b"if ([string]::Equals($moduleName, $pattern, [StringComparison]::OrdinalIgnoreCase)) { continue }",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: wildcard module names cannot match",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if ($wildcard.IsMatch($moduleName)) { return $true }",
     b"if ($wildcard.IsMatch($moduleName)) { continue }",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: a direct ModuleNames value is not consulted",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"$direct = $Key.GetValue('ModuleNames', $null)",
     b"$direct = $null",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: logging only the Core module permits raw output",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"@('Microsoft.PowerShell.Utility', 'Microsoft.PowerShell.Core')",
     b"@('Microsoft.PowerShell.Utility')",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: the child ModuleNames list hides a matching direct policy",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    if ($null -ne $direct) {\n",
     b"    if ($null -eq $namesKey -and $null -ne $direct) {\n",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: disabled module logging inspects the module list",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"if (-not (Test-ProbePolicyEnabled $Key 'EnableModuleLogging')) { return $false }",
     b"if ($false) { return $false }",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: a listed but unreadable ModuleNames subkey is treated as absent",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"        if ($Key.GetSubKeyNames() -contains 'ModuleNames') { throw 'The ModuleNames subkey could not be opened.' }\n",
     b"",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R4 policy: a malformed policy flag is considered disabled",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"throw 'Unrecognized logging policy flag.'",
     b"return $false",
     "F-L03 policy: raw output respects shell edition and logging policy before discovery"),
    ("F-L03 R3 notice: manual transcription disappears from the local warning",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b" + ' A manual Start-Transcript copies this console output.'",
     b"",
     "F-L03 notices: warnings bracket console-only output and describe the sharing limits"),
    ("F-L03 R3 sinks: Tee-Object copies element rows",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    $second | Tee-Object -FilePath 'synthetic-probe.log'\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R3 sinks: the probe starts a transcript",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    Start-Transcript -Path 'synthetic-probe.log'\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R3 sinks: a StreamWriter opens an output file",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    [IO.StreamWriter]::new('synthetic-probe.log').Dispose()\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R3 sinks: file redirection copies output",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    $second *> 'synthetic-probe.log'\n",
     # The repository-wide encoding check runs before the probe-specific AST assertion and catches the same bytes.
     r"tools\remembrance\Describe-TeamsCaptions.ps1 writes no file through a cmdlet"),
    # Parse the added writer without executing it, even if the probe's window loop runs.
    ("F-L03 R4 sinks: ni creates a file",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { ni 'synthetic-probe.log' -ItemType File }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R4 sinks: epcsv exports a row",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { $second | epcsv 'synthetic-probe.csv' }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R4 sinks: epclixml exports a row",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { $second | epclixml 'synthetic-probe.xml' }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R4 sinks: a FileStream opens a file",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { [IO.FileStream]::new('synthetic-probe.log', 'Create').Dispose() }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R4 sinks: a FileInfo opens a writer",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { [IO.FileInfo]::new('synthetic-probe.log').Create().Dispose() }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R4 sinks: Invoke-WebRequest names an output file",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { Invoke-WebRequest -OutFile 'synthetic-probe.log' }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R4 sinks: Invoke-RestMethod names an output file",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { Invoke-RestMethod -OutFile 'synthetic-probe.log' }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R4 sinks: Start-Process redirects standard output",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n",
     b"    Format-ProbeRows $second | ForEach-Object { Write-Host $_ }\n    if ($false) { Start-Process -RedirectStandardOutput 'synthetic-probe.log' }\n",
     "F-L03 R3 sinks: the probe has no file-writing command, writer type or file redirection"),
    ("F-L03 R3 pipeline: a descendant Name reaches the raw Live field",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"Live = $(if ($null -ne $live) { [string]$live } else { '' })",
     b"Live = $(if ($ShowTokens -and $name) { [string]$name } elseif ($null -ne $live) { [string]$live } else { '' })",
     "F-L03 R3 pipeline: invented Names stay private in every output mode"),
    ("F-L03 R3 output fixture: a formatting exception loses the named diagnostic",
     os.path.join(REPO, "tools", "remembrance", "Describe-TeamsCaptions.ps1"),
     b"    if ($Text.Length -gt $IdentifierBound) { return '<withheld>' }\n",
     b"    if ($Text -ceq 'fui-MenuList') { throw 'Invented formatter failure' }\n    if ($Text.Length -gt $IdentifierBound) { return '<withheld>' }\n",
     "F-L03 R3 output fixture: the probe formatting checks could be evaluated"),
    # Reader dependencies are graded in the compiled module. These checks cover file ownership, callers and the probe.
    ("remembrance caption reader: the acting-call collection discards its matches",
     HARDENING,
     b"Acts = $acts }",
     b"Acts = @() }",
     "lane bl/f: WITNESS an unlisted caller is named and the source scan includes acting calls"),
    ("remembrance caption reader: an unrelated source declares the reader namespace",
     os.path.join(REPO, "modules", "Remembrance", "CaptureStore.cs"),
     b"namespace DesktopAICompanion.RemembranceModule\n",
     b"namespace DesktopAICompanion.RemembranceModule.CaptionReader\n",
     "lane bl/f: the caption reader's audited boundary"),
    ("lane bl/f: a file nobody audited holds the reader's seam",
     os.path.join(REPO, "modules", "Remembrance", "CaptureStore.cs"),
     b'        internal const string CaptionsSuffix = ".captions.txt";\n',
     b'        internal const string CaptionsSuffix = ".captions.txt"; internal static CaptionReader.ICaptionSource Unaudited;\n',
     "lane bl/f: the caption reader's audited boundary"),
    ("lane bl/f: a compiled source off the reader's path focuses an element",
     os.path.join(REPO, "modules", "Remembrance", "FollowUp.cs"),
     b'        internal const string FileSuffix = " - follow-up.md";\n',
     b'        internal const string FileSuffix = " - follow-up.md"; static void Touch(System.Windows.Automation.AutomationElement e) { e.SetFocus(); }\n',
     "lane bl/f: the Teams caption reader only reads properties"),
    # ---- lane 1201-fa ---- (codexA F-A6) the w2-packaging-ci-1 release-step rule now also requires the CoreTests group
    # floor: release.yml without its Assert-CoreRegressionSummary line must fail it.
    ("1201-fa: F-A6: release.yml's test step drops the CoreTests group floor",
     RELEASE_YML,
     b"              try { $null = Assert-CoreRegressionSummary $coreOutput }\n",
     b"",
     "w2-packaging-ci-1: release test step runs core tests, self-tests, module self-tests and invariants, and throws on a failure"),

    # Source-only. Either change lets the pane test request real desktop hotkeys.
    ("1201-fa: F-A89: the pane hotkey recorder branch is absent",
     COMPANION_HOST_CS,
     b"            if (RecordHotkeyForSelfTest != null)\n"
     b"                return TrackHotkey(RecordHotkeyForSelfTest(_initialisingModuleId, combo));\n",
     b"",
     "F-A89 hotkey recorder returns before native registration"),
    ("1201-fa: F-A89: the pane hotkey recorder falls through to a native listener",
     COMPANION_HOST_CS,
     b"                return TrackHotkey(RecordHotkeyForSelfTest(_initialisingModuleId, combo));\n",
     b"                TrackHotkey(RecordHotkeyForSelfTest(_initialisingModuleId, combo));\n",
     "F-A89 hotkey recorder returns before native registration"),

    # ---- lane bl/c ----
    # A catalog companion's tick variant (N-shipped-shimeji-tick-01): the pane's download, uninstall and unfinished-download
    # wiring and the --catalog-parse-file verdict, pinned in runtime-hardening-selftest.ps1, after Codex's reviews (messages
    # 0b68db70 and 49871561). Generated from the live source bytes (lanes/c/rework2/gen_hardening2.py).
    (
        'bl/c: the catalog download installs tick members it never checked',
        PETSPANE,
        b'string refusal = await Task.Run(delegate { return CatalogTickInstall.CheckMembers(variant, memberBytes); })',
        b'string refusal = await Task.Run(delegate { return (string)null; })',
        'bl/c: the catalog download checks every member, plans, asks through Ask, and only then executes',
    ),
    (
        'bl/c: a refused tick pack is installed anyway',
        PETSPANE,
        b'                        _status.Text = display + " failed validation: " + PaneText.Short(refusal);\n                        return;\n',
        b'                        _status.Text = display + " failed validation: " + PaneText.Short(refusal);\n',
        'bl/c: the catalog download checks every member, plans, asks through Ask, and only then executes',
    ),
    (
        'bl/c: the download asks a generic question before the plan exists again (re-review 1)',
        PETSPANE,
        b"            // No question before the download (Codex's re-review, 2026-11-27): a yes given before the final plan exists\n",
        b'            // No question before the download (Codex\'s re-review, 2026-11-27): a yes given before the final plan exists\n            if (isUpdate && MessageBox.Show("Update?", "Update companion", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;\n',
        'bl/c: the catalog download asks no question of its own before the plan exists',
    ),
    (
        'bl/c: the classic file is written without being observed again (re-review 1)',
        PETSPANE,
        # Re-pointed by marathon-1201's tick lane, round two: the pane writes nothing itself, so the defect is a write of its own beside Execute.
        b'                TickInstallPlan plan = replan();\n',
        b'                SecureDownload.WriteAllBytesAtomic(Path.Combine(libraryRoot, pet.Id, "animations.xml"), memberBytes[""]);\n                TickInstallPlan plan = replan();\n',
        'bl/c: the catalog download asks no question of its own before the plan exists, and writes nothing itself',
    ),
    (
        "bl/c: a failed member removal still deletes the main member's folder (review 3)",
        PETSPANE,
        # Re-pointed by marathon-1201's tick lane, round two: H2, the catalog branch falls through to master's recursive delete.
        b'                    UninstallCatalogPet(id, name);\n                    return;\n',
        b'                    UninstallCatalogPet(id, name);\n',
        'bl/c: uninstalling asks KindOf first and sends a catalog install to UninstallCatalogPet',
    ),
    (
        'bl/c: the unfinished-download removal reaches for the catalog (re-review 4)',
        PETSPANE,
        # Re-pointed by marathon-1201's tick lane, round two: H3.
        b'            string library = AppPaths.LibraryPetsDirectory;\n            TickInstallOutcome outcome = CatalogTickInstall.Cancel(',
        b'            string library = AppPaths.LibraryPetsDirectory;\n            _lastCatalog = null;\n            TickInstallOutcome outcome = CatalogTickInstall.Cancel(',
        'bl/c: a catalog uninstall and an unfinished-download removal make one call each',
    ),
    (
        'bl/c: an unfinished first download is no longer listed (re-review 4)',
        PETSPANE,
        # Re-pointed by marathon-1201's tick lane, round two: H3.
        b'                foreach (CatalogUnfinished unfinished in CatalogTickInstall.UnfinishedInstalls(AppPaths.LibraryPetsDirectory))\n                    _grid.Children.Add(BuildUnfinishedCard(unfinished));\n',
        b'',
        'bl/c: a catalog uninstall and an unfinished-download removal make one call each',
    ),
    (
        'bl/c: --catalog-parse-file passes a catalog with a tick variant refused',
        os.path.join(REPO, "src", "dotNet", "Program.cs"),
        b'int refusedCount = parsedCatalog.Rejected.Count + parsedCatalog.VariantsRefused.Count;',
        b'int refusedCount = parsedCatalog.Rejected.Count;',
        '--catalog-parse-file reads the file as a fetch does and passes only',
    ),
    (
        'bl/c: the download stops reloading the copies on screen (the widened window still sees the call)',
        PETSPANE,
        b'                    outcome = ReloadOnScreen(pet.Id, display);\n',
        b'',
        'replacing a pet file reloads any copies of it that are on screen',
    ),
    # ---- lane bl/c r12 (hardening) ----
    # Codex B's review of d489e9b7 and REVIEW-tick-round3-c45.md (marathon-1201 tick round four). "bl/c r12" for one --only.
    (
        'bl/c r12: the pane takes the companions off the screen before the delete is admitted',
        PETSPANE,
        b'                    notDeleted = DesktopAICompanion.Plugins.CompanionManagerBridge.DeletePlainFolder(id, library, RemoveFromScreen, confirmed.Identity);\n',
        b'                    RemoveFromScreen(id);\n'
        b'                    notDeleted = DesktopAICompanion.Plugins.CompanionManagerBridge.DeletePlainFolder(id, library, RemoveFromScreen, confirmed.Identity);\n',
        "w11-options-ui-1: Uninstall removes every companion of the type through RemoveEveryPetOfType before the delete",
    ),
    (
        "bl/c r12: the pane does not give Execute Ask's outcome",
        PETSPANE,
        b'                        new CatalogSeams { BeforeTypeRemoved = RemoveFromScreen }, installed);\n',
        b'                        new CatalogSeams { BeforeTypeRemoved = RemoveFromScreen });\n',
        'bl/c: the catalog download checks every member, plans, asks through Ask, and only then executes',
    ),
    # ---- lane bl/c r5 ----
    # The proven-files rule's pane wiring and ownership (design 4.3 H2, H3, H5, H7; marathon-1201 tick lane, round two).
    # "bl/c r5:" for one --only.
    (
        'bl/c r5: H7 the download asks a question of its own before the plan exists',
        PETSPANE,
        b'                TickInstallPlan plan = replan();\n',
        b'                if (MessageBox.Show("Update?", "Update companion", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;\n                TickInstallPlan plan = replan();\n',
        'bl/c: the catalog download asks no question of its own before the plan exists',
    ),
    (
        'pane-fu: r3 source the post-question recheck is skipped',
        PETSPANE,
        # DELTA-REVIEW F4, run by a Claude agent: the product source's recheck becomes `if (false)`, so the recursive delete
        # runs WITHOUT it, which is what the parent's 'bl/c r5: H2' row named. Its `if (true)` refused every uninstall.
        b'if (CatalogTickInstall.KindOfRemovalEntry(id, library, out refusal)?.Kind != CatalogKind.NotCatalog)',
        b'if (false)',
        'bl/c: uninstalling asks KindOf first and sends a catalog install to UninstallCatalogPet',
    ),
    (
        'pane-fu: r3 source omits the catalog recheck after confirmation (bl/c r5: H2)',
        HARDENING,
        # These four rows change only the source observations passed to the hardening checker.
        b'$blcRecheck = [regex]::Match($blcUninstall, ',
        b"$blcRecheck = [regex]::Match($blcUninstall.Replace('CatalogTickInstall.KindOfRemovalEntry(id, library, out refusal)', '[unobserved]'), ",
        'bl/c: uninstalling asks KindOf first and sends a catalog install to UninstallCatalogPet',
    ),
    (
        'pane-fu: r3 source omits the sibling owner refusal assignment and return',
        HARDENING,
        b'$blcOwnerBody = $blcOwnerBranch.Value\n',
        br"$blcOwnerBody = $blcOwnerBranch.Value -creplace '(?m)^[ \t]*refusal\s*=\s*[^;]+;\s*return null;', '[unobserved owner refusal]'" b"\n",
        'pane-fu: a sibling owner returns a refusal before personal classification and the pane stops before confirmation',
    ),
    (
        'pane-fu: r3 source omits the comparison with the inspected identity',
        HARDENING,
        b'$blcIdentityGuard = [regex]::Match($blcDeletePlain, ',
        b"$blcIdentityGuard = [regex]::Match($blcDeletePlain.Replace('!string.Equals(classifiedIdentity, current.Identity, StringComparison.Ordinal)', '[unobserved]'), ",
        'pane-fu: a different inspected identity returns before the screen callback and folder deletion',
    ),
    (
        'pane-fu: r3 source omits the reparse tag admission condition',
        HARDENING,
        b'$blcTagGuard = [regex]::Match($blcHeldFolder, ',
        b"$blcTagGuard = [regex]::Match($blcHeldFolder.Replace('tag.Tag != MountPointTag && tag.Tag != SymbolicLinkTag', '[unobserved]'), ",
        'pane-fu: a reparse tag other than a junction or symbolic link returns Unsafe before admitting the folder',
    ),
    # DELTA2-REVIEW G1 and G2, run by a Claude agent (guard-rows lane): product-source mutants that leave each guarded
    # statement in place and bypass or widen it, which a deletion row cannot model. Each fails exactly one assertion.
    (
        "pane-fu: r3 source G1 an owned link classifies as its owner's Member whatever the entry",
        os.path.join(REPO, "src", "dotNet", "CatalogTickInstall.cs"),
        b'if (entry == null) return new CatalogEntryKind { Kind = CatalogKind.Member, Entry = owner };',
        b'if (true) return new CatalogEntryKind { Kind = CatalogKind.Member, Entry = owner };',
        'pane-fu: a sibling owner returns a refusal before personal classification and the pane stops before confirmation',
    ),
    (
        'pane-fu: r3 source G2 the identity hook is consulted when the ids already differ',
        COMPANION_HOST_CS,
        b'if (alternateIdentity != null && string.Equals(classifiedIdentity, current.Identity, StringComparison.Ordinal))',
        b'if (alternateIdentity != null)',
        'pane-fu: the inspected-identity self-test hook is read once, only when the classified and current ids agree',
    ),
    (
        'pane-fu: r3 source G2 the tag hook rewrites the tag at any path',
        os.path.join(REPO, "src", "dotNet", "CatalogFiles.cs"),
        b'if (string.Equals(path, UnsupportedRemovalTagPathForSelfTest, StringComparison.Ordinal))',
        b'if (UnsupportedRemovalTagPathForSelfTest != null)',
        'pane-fu: the unsupported-tag self-test hook rewrites the tag only at its exact path',
    ),
    (
        'pane-fu: r3 source G2 the identity hook is set outside the WPF options self-test',
        COMPANION_HOST_CS,
        b'internal static Func<string, string, string> AlternateInspectedIdentityForSelfTest;',
        b'internal static Func<string, string, string> AlternateInspectedIdentityForSelfTest = (id, identity) => identity;',
        'pane-fu: AlternateInspectedIdentityForSelfTest is set only in src/dotNet/WpfOptionsSelfTest*.cs',
    ),
    (
        'pane-fu: r3 source G2 the tag hook is set outside the WPF options self-test',
        os.path.join(REPO, "src", "dotNet", "CatalogFiles.cs"),
        b'[ThreadStatic] internal static string UnsupportedRemovalTagPathForSelfTest;',
        b'[ThreadStatic] internal static string UnsupportedRemovalTagPathForSelfTest = "";',
        'pane-fu: UnsupportedRemovalTagPathForSelfTest is set only in src/dotNet/WpfOptionsSelfTest*.cs',
    ),
    (
        'bl/c r5: H3 the catalog uninstall deletes the folder itself as well',
        PETSPANE,
        b'            foreach (string removed in outcome.Removed) CompanionCatalog.Forget(removed);\n            _status.Text = CatalogTickInstall.StatusText(name, outcome);\n',
        b'            foreach (string removed in outcome.Removed) CompanionCatalog.Forget(removed);\n            if (Directory.Exists(CompanionProvenance.SafeLibraryDirectory(id))) Directory.Delete(CompanionProvenance.SafeLibraryDirectory(id), true);\n            _status.Text = CatalogTickInstall.StatusText(name, outcome);\n',
        'bl/c: a catalog uninstall and an unfinished-download removal make one call each',
    ),
    (
        'bl/c r5: H5 ProvenSha reads the planned ids',
        os.path.join(REPO, "src", "dotNet", "CatalogTickInstall.cs"),
        b'            foreach (CatalogWrittenRow row in record.Written)\n                if (string.Equals(row.File, file, StringComparison.OrdinalIgnoreCase)) return row.Sha256;\n            return null;\n',
        b'            foreach (CatalogWrittenRow row in record.Written)\n                if (string.Equals(row.File, file, StringComparison.OrdinalIgnoreCase)) return row.Sha256;\n            if (record.Pending != null) foreach (CatalogPackFile p in record.Pending.Planned) if (p.Id + "/" + FileName == file) return p.Sha256;\n            return null;\n',
        'bl/c: ownership is only the written rows',
    ),
    (
        'bl/c r6: H6 the plain-folder delete takes no lease',
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b'            IDisposable lease = CatalogTickInstall.AcquireLease(libraryRoot);\n',
        b'            IDisposable lease = new System.IO.MemoryStream();\n',
        "bl/c: the module API's UninstallType refuses a catalog install before its recursive delete",
    ),
    (
        'bl/c r5: H6 UninstallType deletes a catalog install again',
        os.path.join(REPO, "src", "dotNet", "Plugins", "CompanionHost.cs"),
        b'                if (refusal != null) { error = refusal; return false; }\n',
        b'',
        "bl/c: the module API's UninstallType refuses a catalog install before its recursive delete",
    ),
    # ---- marathon-1201 lane w2-hostmods ---- "w2-hostmods:" for one --only.
    # N-audit-1201-F-C11: AdmittedIdOf carries AdmitForSelfTest's summary as a first block again.
    ("w2-hostmods: AdmittedIdOf carries a second summary again (N-audit-1201-F-C11)",
     os.path.join(REPO, "src", "dotNet", "Plugins", "ModuleHost.cs"),
     b"        /// <summary>The id the module loaded from <paramref name=\"folder\"/> was ADMITTED under, captured by the loader at\n",
     b"        /// <summary>--module-host-selftest: admit <paramref name=\"module\"/> as if it had loaded from <paramref name=\"folder\"/>\n"
     b"        /// declaring <paramref name=\"id\"/>, so the uniqueness check can be asked about a module whose getter has since failed.</summary>\n"
     b"        /// <summary>The id the module loaded from <paramref name=\"folder\"/> was ADMITTED under, captured by the loader at\n",
     "lane w2-hostmods: no member of the module host carries two summary elements"),
    # N-audit-1201-F-C08: the weekly check hands FindUpdates no staged filter, so it announces a staged update again.
    ("w2-hostmods: the weekly module check hands FindUpdates no staged filter (N-audit-1201-F-C08)",
     STARTUP,
     b"                    DesktopAICompanion.Plugins.PendingModuleUpdates.IsStaged, DesktopAICompanion.Wpf.ModulesPaneControl.LoadedFolderOf);\n",
     b"                    null, null);\n",
     "host-runtime: the weekly module check leaves out an update already staged, asked by the folder"),
    # N-audit-1201-F-C29: the launch's pending module changes run with steps other than the shipped ones (no wait).
    ("w2-hostmods: the launch applies its pending module changes with steps of its own (N-audit-1201-F-C29)",
     STARTUP,
     b"                    PendingModuleSteps.Live());\n",
     b"                    new PendingModuleSteps { WaitForReplacedProcess = delegate { }, ProcessRemovals = DesktopAICompanion.Plugins.PendingModuleRemovals.ProcessPending, ProcessUpdates = DesktopAICompanion.Plugins.PendingModuleUpdates.ProcessPending });\n",
     "the launch hands the loader the removals that could not finish"),
    # ---- round 2 (the Codex review of 71ecc188): the shipped wiring under each fix, which no running self-test can see ----
    # F-C29: Main parses the switch and drops it, so the wait has nothing to read (the review's evidence point).
    ("w2-hostmods: Main parses --replaces-process and stores nothing for the wait (N-audit-1201-F-C29)",
     PROGRAM,
     b"                ReplacesProcessArgument = ReplacesProcessFrom(args);\n",
     b"                ReplacesProcessFrom(args);\n",
     "lane w2-hostmods: Main stores the --replaces-process value it parses where the one-shot wait reads it"),
    # F-C01: the shipped seam answers the module's live Info again, the baseline the review found.
    ("w2-hostmods: the shipped update question reads the module's live Info again (N-audit-1201-F-C01)",
     PETSPANE_MODULES,
     b"                AdmittedPermissionsOf = ModulesPaneControl.LiveAdmittedPermissions,\n",
     b"                AdmittedPermissionsOf = delegate (string folder) { ModuleInfo live = ModulesPaneControl.LiveLoadedInfo(folder); return live != null ? live.Permissions : (ModulePermissions?)null; },\n",
     "lane w2-hostmods: the shipped update question compares an offered build with the loader's admission"),
    # F-V02: the shipped seam lets go of nothing, so a refused update's notice stays over its replacement.
    ("w2-hostmods: the shipped pane keeps a superseded update notice (N-audit-1201-F-V02)",
     PETSPANE_MODULES,
     b"                SupersedeUpdateNotice = folder => Program.Mainthread?.SupersedeModuleUpdateNotice(folder),\n",
     b"                SupersedeUpdateNotice = folder => { },\n",
     "lane w2-hostmods: the shipped pane lets go of a folder's update notice"),
    # F-C04: the update's attempt unpacks into the shared folder PrepareStagingDirectory empties again.
    ("w2-hostmods: an update attempt unpacks into the shared staging folder again (N-audit-1201-F-C04)",
     PETSPANE_MODULES,
     b"            string staged = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareAttemptDirectory(folder, _seams.StagingRoot);\n",
     b"            string staged = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareStagingDirectory(folder, _seams.StagingRoot);\n",
     "lane w2-hostmods: every Modules pane attempt unpacks into a folder of its own"),
    # F-C04: the shipped publication forgets the pending removal first, so a refused publication still undoes the uninstall.
    # Re-pointed by round 3: the forget is the removal of the line the press reviewed, inside PublishUnlessRemovedSince under
    # the removal marker's lease; the mutant removes it before the publication runs.
    ("w2-hostmods: the shipped publication forgets a pending removal before it publishes (N-audit-1201-F-C04)",
     os.path.join(REPO, "src", "dotNet", "Plugins", "PendingModuleRemovals.cs"),
     b"                publish();\n"
     b"                if (mine.Count == 0) return;\n"
     b"                try\n"
     b"                {\n"
     b"                    marked.RemoveAll(line => string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase));\n"
     b"                    WriteIds(markerPath, marked);\n"
     b"                }\n"
     b"                catch (Exception ex) { throw new UninstallStillWaitsException(ex); }\n",
     b"                if (mine.Count > 0)\n"
     b"                {\n"
     b"                    marked.RemoveAll(line => string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase));\n"
     b"                    WriteIds(markerPath, marked);\n"
     b"                }\n"
     b"                publish();\n"
     b"                if (mine.Count == 0) return;\n",
     "lane w2-hostmods: the shipped publication writes the real marker and staging root, then forgets"),
    # Round 3 (the review's fifth point): the shipped publication drops the revision the press reviewed, so it cancels any
    # uninstall it finds, one confirmed since in another copy of the app included.
    ("w2-hostmods r3: the shipped publication cancels an uninstall it did not review",
     os.path.join(REPO, "src", "dotNet", "Plugins", "PendingModuleUpdates.cs"),
     b"            PublishStaged(folder, attempt, reviewedRemoval, DefaultStagingRoot, FilePath, PendingModuleRemovals.FilePath, pause);\n",
     b"            PublishStaged(folder, attempt, PendingModuleRemovals.RevisionOf(folder), DefaultStagingRoot, FilePath, PendingModuleRemovals.FilePath, pause);\n",
     "lane w2-hostmods: the shipped publication writes the real marker and staging root, then forgets"),
    # Round 4 (the review's third point): the publication and a new module's placement share HandOverUnlessRemovedSince, and
    # the assertion now reads the order there; each mutant has one entry point step around the lease. "w2-hostmods r4:".
    ("w2-hostmods r4: the update's publication runs outside the removal lease",
     os.path.join(REPO, "src", "dotNet", "Plugins", "PendingModuleRemovals.cs"),
     b"            HandOverUnlessRemovedSince(folder, reviewed, markerPath, beforeReRead, publish, \"this update was not queued\");\n",
     b"            publish();\n",
     "lane w2-hostmods: the shipped publication writes the real marker and staging root, then forgets"),
    # Re-pointed by round 5: the placement hands its step to a core of its own, PlaceUnlessRemovedSince.
    ("w2-hostmods r4: a new module's placement runs outside the removal lease",
     os.path.join(REPO, "src", "dotNet", "Plugins", "PendingModuleRemovals.cs"),
     b"            PlaceUnlessRemovedSince(folder, reviewed, replacing, markerPath, PauseBeforeReRead, place);\n",
     b"            place();\n",
     "lane w2-hostmods: the shipped publication writes the real marker and staging root, then forgets"),
    # Round 5 (the review's second point): the placement's cancel is written before the move. The mutant moves first, where
    # round 4 had it, and keeps every statement, so only the order differs.
    # Re-pointed by round 6: the failed cancel drops the placement's intent, and the stop seam sits between the cancel and
    # the move; the mutant still moves first and keeps every statement.
    ("w2-hostmods r5: a new module's placement moves it in before its cancel is written",
     os.path.join(REPO, "src", "dotNet", "Plugins", "PendingModuleRemovals.cs"),
     b"                try { WriteIds(markerPath, others); }\n"
     b"                catch (Exception ex) { DropPlacement(intent); throw new UninstallNotCancelledException(ex); }\n"
     b"                PlacementStepForSelfTest?.Invoke(\"cancelled\");\n"
     b"                try { place(); }\n",
     b"                try { place(); }\n"
     b"                catch (Exception) { throw; }\n"
     b"                try { WriteIds(markerPath, others); }\n"
     b"                catch (Exception ex) { DropPlacement(intent); throw new UninstallNotCancelledException(ex); }\n"
     b"                PlacementStepForSelfTest?.Invoke(\"cancelled\");\n"
     b"                try { }\n",
     "lane w2-hostmods: the shipped publication writes the real marker and staging root, then forgets"),
    # Round 6 (the review's first point): the placement's intent is written before its cancel, so a process that stops after
    # the cancel leaves the record the next start puts the uninstall back from. The self-test's stop seam runs after both, so
    # only this order assertion sees the intent written after the cancel; the mutant swaps the two and keeps every statement.
    ("w2-hostmods r6: a new module's placement writes its intent after its cancel",
     os.path.join(REPO, "src", "dotNet", "Plugins", "PendingModuleRemovals.cs"),
     b"                if (!DesktopAICompanion.ModuleKit.AtomicFile.TryWriteAllText(intent, string.Join(\"\\n\", mine) + \"\\n\", null))\n"
     b"                    throw new UninstallNotCancelledException(new IOException(\"the record of this placement could not be saved\"));\n"
     b"                try { WriteIds(markerPath, others); }\n"
     b"                catch (Exception ex) { DropPlacement(intent); throw new UninstallNotCancelledException(ex); }\n",
     b"                try { WriteIds(markerPath, others); }\n"
     b"                catch (Exception ex) { DropPlacement(intent); throw new UninstallNotCancelledException(ex); }\n"
     b"                if (!DesktopAICompanion.ModuleKit.AtomicFile.TryWriteAllText(intent, string.Join(\"\\n\", mine) + \"\\n\", null))\n"
     b"                    throw new UninstallNotCancelledException(new IOException(\"the record of this placement could not be saved\"));\n",
     "lane w2-hostmods: the shipped publication writes the real marker and staging root, then forgets"),

    # ---- lane bl/c r4 ----
    # H4 (N-shipped-shimeji-tick-01, design 4.3): the catalog install looks at a file only by opening it and removes one only
    # through the handle that proved its bytes. Each mutant puts back one of the three shapes H4 refuses, in either file; the
    # WITNESS case breaks the recursive pattern so it can no longer match UninstallType. "bl/c r4:" for one --only.
    (
        'bl/c r4: CatalogFiles.Observe asks File.Exists first again',
        os.path.join(REPO, "src", "dotNet", "CatalogFiles.cs"),
        b'            byte[] ignored;\n            return ObserveAt(path, null, -1, out ignored);\n',
        b'            byte[] ignored;\n            if (!File.Exists(path)) return new CatalogFileObservation();\n            return ObserveAt(path, null, -1, out ignored);\n',
        'lane bl/c r4: the catalog install looks at a file only by opening it',
    ),
    (
        'bl/c r4: the record goes by File.Delete on its path again',
        os.path.join(REPO, "src", "dotNet", "CatalogTickInstall.cs"),
        # Re-pointed by marathon-1201's tick lane, round two: the record now goes through RecordGuard.RemoveIfMine.
        b'                CatalogAct gone = folder.RemoveIfUnchanged(CatalogTickInstall.RecordFileName, Expected.Hash);\n',
        b'                File.Delete(Path);\n                CatalogAct gone = folder.RemoveIfUnchanged(CatalogTickInstall.RecordFileName, Expected.Hash);\n',
        'lane bl/c r4: the catalog install looks at a file only by opening it',
    ),
    (
        'bl/c r4: a cancel removes the entry folder recursively again',
        os.path.join(REPO, "src", "dotNet", "CatalogTickInstall.cs"),
        # Re-pointed by marathon-1201's tick lane, round two: the entry folder goes in Remove (uninstall and cancel).
        # Re-pointed again in round three: the act moved into ActRemoval (one indent less).
        # Re-pointed in w2-catalog round 5: the removal's answer is kept for the last look.
        b'                CatalogAct folderGone = CatalogFiles.RemoveFolderIfEmpty(libraryRoot, entry);\n',
        b'                Directory.Delete(CompanionProvenance.SafeLibraryDirectory(entry, libraryRoot), true);\n'
        b'                CatalogAct folderGone = CatalogFiles.Act(CatalogActResult.Done, null, "");\n',
        'lane bl/c r4: the catalog install looks at a file only by opening it',
    ),
    (
        'bl/c r4: the recursive-delete pattern can no longer match',
        HARDENING,
        rb"$blc4Recursive = 'Directory\.Delete\([^;]*,\s*(?:recursive:\s*)?true\s*\)'",
        rb"$blc4Recursive = 'Directory\.Delete\(NEVER'",
        'lane bl/c r4: WITNESS the recursive-delete pattern matches CompanionHost.UninstallType',
    ),

    # ---- lane pfshim (marathon-1201 phase F audit F-A31) ---- the trace writer's motion memory ends each checkpoint once,
    # after every step of both modes, outside both branches. CoreTests grades ParityMotion; this grades the writer's call.
    ("pfshim: F-A31: the trace writer ends its motion checkpoint inside the traced branch only",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"                foreach (TickMascot m in world.Pending) State(m, true, _motion.Step(m.Sid, m.Anchor, false));\n"
     b"            }\n"
     b"            _motion.EndCheckpoint();\n",
     b"                foreach (TickMascot m in world.Pending) State(m, true, _motion.Step(m.Sid, m.Anchor, false));\n"
     b"                _motion.EndCheckpoint();\n"
     b"            }\n",
     "lane pfshim: F-A31 the trace writer ends each checkpoint of its motion memory once, after every step of both modes"),
    # Re-anchored by conv-1208 (N-parity-trace-transient-nonfinite-01): the trace-off branch also checks each companion's
    # stored numeric variables now. The mutant is unchanged: the checkpoint ends before either branch steps anyone.
    ("pfshim: F-A31: the trace writer ends its motion checkpoint before it steps anyone",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"            if (_traceOff)\n"
     b"            {\n"
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"                foreach (TickMascot m in world.Pending) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"            }\n"
     b"            else\n"
     b"            {\n"
     b"                foreach (TickMascot m in world.Mascots) State(m, false, _motion.Step(m.Sid, m.Anchor, false));\n"
     b"                foreach (TickMascot m in world.Pending) State(m, true, _motion.Step(m.Sid, m.Anchor, false));\n"
     b"            }\n"
     b"            _motion.EndCheckpoint();\n",
     b"            _motion.EndCheckpoint();\n"
     b"            if (_traceOff)\n"
     b"            {\n"
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"                foreach (TickMascot m in world.Pending) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"            }\n"
     b"            else\n"
     b"            {\n"
     b"                foreach (TickMascot m in world.Mascots) State(m, false, _motion.Step(m.Sid, m.Anchor, false));\n"
     b"                foreach (TickMascot m in world.Pending) State(m, true, _motion.Step(m.Sid, m.Anchor, false));\n"
     b"            }\n",
     "lane pfshim: F-A31 the trace writer ends each checkpoint of its motion memory once, after every step of both modes"),
    # ---- lane conv-1208 (N-parity-trace-transient-nonfinite-01) ---- the trace-off checkpoint checks each companion's stored
    # numeric variables after it steps it, as the traced line's vars refuse a non-finite one. The window self-test's three
    # "transient" labels and its pending-companion witness grade the behaviour in CI; these grade the order, the
    # reachability and the condition on agent lanes.
    ("conv-1208: N-parity-trace-transient-nonfinite-01 the trace-off checkpoint stops checking its companions' variables",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n",
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); }\n",
     "lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable"),
    ("conv-1208: N-parity-trace-transient-nonfinite-01 the trace-off checkpoint checks a pending companion before it steps it",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"                foreach (TickMascot m in world.Pending) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n",
     b"                foreach (TickMascot m in world.Pending) { RequireFiniteVars(m); _motion.Step(m.Sid, m.Anchor, true); }\n",
     "lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable"),
    ("conv-1208: N-parity-trace-transient-nonfinite-01 the variable check reads the values and refuses none",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"                if (v.Kind == ScriptValueKind.Number) JsonLine.RequireFinite(v.Number);\n",
     b"",
     "lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable"),
    # Round 2 (Codex H's cold read): the loop intact but unreachable. A companion holding any variable returns before it.
    ("conv-1208: N-parity-trace-transient-nonfinite-01 R2 the variable check returns before its loop",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"        private static void RequireFiniteVars(TickMascot m)\n        {\n",
     b"        private static void RequireFiniteVars(TickMascot m)\n        {\n            if (m.Variables.Count > 0) return;\n",
     "lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable"),
    ("conv-1208: N-parity-trace-transient-nonfinite-01 R2 States returns before its trace-off branch",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"        public void States(TickWorld world)\n        {\n            if (_traceOff)\n",
     b"        public void States(TickWorld world)\n        {\n            if (_traceOff && world.Pending.Count > 0) return;\n            if (_traceOff)\n",
     "lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable"),
    # Round 3 (Codex H's delta read): both loops intact. The round 2 form searched for each loop on its own, so it passed
    # these two (measured statically against e90551c4's assertion). A return between the loops that fires only when both
    # lists hold someone skips every pending companion's step and check; swapped loops check Pending first.
    ("conv-1208: N-parity-trace-transient-nonfinite-01 R3 the trace-off branch returns between its two intact loops",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"                foreach (TickMascot m in world.Pending) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n",
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"                if (world.Mascots.Count > 0 && world.Pending.Count > 0) return;\n"
     b"                foreach (TickMascot m in world.Pending) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n",
     "lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable"),
    ("conv-1208: N-parity-trace-transient-nonfinite-01 R3 the trace-off branch checks Pending before Mascots",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "ParityRun.cs"),
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"                foreach (TickMascot m in world.Pending) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n",
     b"                foreach (TickMascot m in world.Pending) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n"
     b"                foreach (TickMascot m in world.Mascots) { _motion.Step(m.Sid, m.Anchor, true); RequireFiniteVars(m); }\n",
     "lane conv-1208: N-parity-trace-transient-nonfinite-01 a trace-off checkpoint checks every stored numeric variable"),
    # ---- lane pfshim F-A30 ---- the registry reports a disposed entry only after its pair is disposed, and StartUp wires both
    # preview-record hooks. CoreTests grades TickRetiredPreviews; this grades the order and the wiring.
    ("pfshim: F-A30: the registry reports a disposed entry before its pair is disposed",
     os.path.join(REPO, "src", "dotNet", "CompanionTypeRegistry.cs"),
     b"            if (entry.Animations != null) { entry.Animations.Dispose(); entry.Animations = null; }\n"
     b"            if (entry.Xml != null) { entry.Xml.Dispose(); entry.Xml = null; }\n"
     b"            if (EntryDisposed != null)\n"
     b"            {\n"
     b"                try { EntryDisposed(entry); } catch { }\n"
     b"            }\n",
     b"            if (EntryDisposed != null)\n"
     b"            {\n"
     b"                try { EntryDisposed(entry); } catch { }\n"
     b"            }\n"
     b"            if (entry.Animations != null) { entry.Animations.Dispose(); entry.Animations = null; }\n"
     b"            if (entry.Xml != null) { entry.Xml.Dispose(); entry.Xml = null; }\n",
     "lane pfshim: F-A30 the registry reports a disposed entry only after its pair is disposed"),
    ("pfshim: F-A30: the app never hands the registry's disposals to the preview record",
     os.path.join(REPO, "src", "dotNet", "StartUp.cs"),
     b"            WirePreviewRecords(registry, previewPacks, tickEntries);\n",
     b"",
     "lane pfshim: F-A30 the registry reports a disposed entry only after its pair is disposed"),
    # ---- lane pfshim F-A27 ---- the Pets pane's first test reads the clock as XML (DeclaresTickClock), not as text.
    ("pfshim: F-A27: the Pets pane matches the clock as raw text again",
     os.path.join(REPO, "src", "dotNet", "Shimeji", "TickSettingsHost.cs"),
     b"            if (!TickSettingRows.DeclaresTickClock(xml)) return new List<TickSettingRow>();\n",
     b"            if (string.IsNullOrEmpty(xml) || !xml.Contains(\"<clock>tick</clock>\")) return new List<TickSettingRow>();\n",
     "lane pfshim: F-A27 the Pets pane reads the clock as XML first"),
    # ---- lane ci-records (marathon-1201 DECISIONS 174) ---- the x64 job's scope gate and the records job's condition
    # keep their fail-closed form. The NuGet workflow check removes only the exact x64 gate and requires the records job's
    # exact if:, so a condition that skips the x64 job when the scope job failed (an empty answer, or a records-only
    # output the runner kept from a failed job), a records job that routes on a failed job's output, or an x64 job with no
    # gate, fails it. "ci-records:" for one --only.
    ("ci-records: the x64 job runs only on an explicit full answer",
     BUILD_YML,
     b"    if: ${{ !cancelled() && (needs.scope.result != 'success' || needs.scope.outputs.scope != 'records-only') }}\n",
     b"    if: ${{ needs.scope.outputs.scope == 'full' }}\n",
     "packs the module-author NuGet packages on every push the scope job"),
    ("ci-records: the x64 job is skipped after a failed scope job",
     BUILD_YML,
     b"    if: ${{ !cancelled() && (needs.scope.result != 'success' || needs.scope.outputs.scope != 'records-only') }}\n",
     b"    if: ${{ needs.scope.result != 'success' || needs.scope.outputs.scope != 'records-only' }}\n",
     "packs the module-author NuGet packages on every push the scope job"),
    ("ci-records: the x64 job trusts a failed scope job's retained records-only output",
     BUILD_YML,
     b"    if: ${{ !cancelled() && (needs.scope.result != 'success' || needs.scope.outputs.scope != 'records-only') }}\n",
     b"    if: ${{ !cancelled() && needs.scope.outputs.scope != 'records-only' }}\n",
     "packs the module-author NuGet packages on every push the scope job"),
    ("ci-records: the records job routes on a failed scope job's retained output",
     BUILD_YML,
     b"    if: ${{ !cancelled() && needs.scope.result == 'success' && needs.scope.outputs.scope == 'records-only' }}\n",
     b"    if: ${{ !cancelled() && needs.scope.outputs.scope == 'records-only' }}\n",
     "packs the module-author NuGet packages on every push the scope job"),
    ("ci-records: the x64 job loses its scope gate",
     BUILD_YML,
     b"    needs: scope\n    if: ${{ !cancelled() && (needs.scope.result != 'success' || needs.scope.outputs.scope != 'records-only') }}\n",
     b"",
     "packs the module-author NuGet packages on every push the scope job"),
    ("w2-studio r4: a refused pack layout clears the current import report",
     PETSTUDIO_WINDOW,
     b"                SetStatus(PackImport.NotAPackLayout);\n",
     b"                HideImportLoss();\n                SetStatus(PackImport.NotAPackLayout);\n",
     "w2-studio r4: pack import refusals preserve the current report"),
    # Re-pointed by lane studio-followups round 3 (Codex F's review of 4bbf4a66): the route's decisions moved into
    # InstallInspectedBytes, and the check now also pins the cache invalidation whenever the draft was written.
    ("w2-studio r5: UI editor install omits the successful on-screen reload",
     COMPANION_HOST_CS,
     b"            if (!installed) return false;\n"
     b"            if (reload != null) reload(typeId);\n",
     b"            if (!installed) return false;\n",
     "Studio editor reloads on-screen copies only after the inspected install succeeds"),
    ("studio-followups r3: editor install forgets the cached name only when installed or kept",
     COMPANION_HOST_CS,
     b"            if (installed || draftWritten || keptFile != null) CompanionCatalog.Forget(typeId);\n",
     b"            if (installed || keptFile != null) CompanionCatalog.Forget(typeId);\n",
     "Studio editor reloads on-screen copies only after the inspected install succeeds"),
    ("w2-studio r5: UI an absent pack member clears the current import report",
     PETSTUDIO_WINDOW,
     b"\n                SetStatus(\"Couldn't list this pack's image sets, so nothing was converted.\");\n",
     b"\n                HideImportLoss();\n                SetStatus(\"Couldn't list this pack's image sets, so nothing was converted.\");\n",
     "w2-studio r4: pack import refusals preserve the current report"),
    ("w2-studio r5: UI a refused pack conversion clears the current import report",
     PETSTUDIO_WINDOW,
     b"\n                SetStatus(\"The pack was not converted: \" + refusal);\n",
     b"\n                HideImportLoss();\n                SetStatus(\"The pack was not converted: \" + refusal);\n",
     "w2-studio r4: pack import refusals preserve the current report"),
    ("w2-studio R5 origins: the source sample loses its comment length", HARDENING,
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))",
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))\n$studioZipCode = $studioZipCode.Replace('U16(tail, end + 20)', '[missing observation]')",
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R5 origins: the source sample loses its classic directory boundary", HARDENING,
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))",
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))\n$studioZipCode = $studioZipCode.Replace('tailStart + end', '[missing observation]')",
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R5 origins: the source sample loses its ZIP64 directory size", HARDENING,
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))",
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))\n$studioZipCode = $studioZipCode.Replace('I64(zip64, 40)', '[missing observation]')",
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R5 origins: the source sample loses its record-reader byte span", HARDENING,
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))",
     b"$studioZipCode = Remove-LineComments ([IO.File]::ReadAllText((Join-Path $repoRoot 'modules/PetStudio/SkinZipDirectory.cs')))\n$studioZipCode = $studioZipCode.Replace('directoryEnd - file.Position > maximumDirectoryBytes', '[missing observation]')",
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    # ---- w2-studio R6 rows (marathon-1201, R5-N1) ---- the mutants of the same-named rows in tests/mutate-selftest-guards.py,
    # each failing the R5 source sequence. "w2-studio R6 rows:" for one --only.
    ("w2-studio R6 rows: S1 the span check compares the declared size with itself",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'CheckDirectoryLayout(hasZip64, entryCount, directoryStart, directoryBytes, directoryEnd);',
     b'CheckDirectoryLayout(hasZip64, entryCount, directoryStart, directoryBytes, directoryStart + directoryBytes);',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R6 rows: S2 the end-record comment length is compared with itself",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'CheckCommentLength(commentBytes, remainingBytes);',
     b'CheckCommentLength(commentBytes, commentBytes);',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R6 rows: S3 the classic size and start are compared with themselves",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'(entryCount, fullSize, fullStart));',
     b'(entryCount, directoryBytes, directoryStart));',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R6 rows: S3 prime every classic field is compared with itself",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'(entryCount, fullSize, fullStart));',
     b'(entries, directoryBytes, directoryStart));',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R6 rows: Check no longer calls the end-comment check",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'            CheckCommentLength(commentBytes, remainingBytes);\n',
     b'',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R6 rows: Check no longer calls the ZIP64 field check",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'                CheckZip64Fields((entries, entriesOnDisk, directoryBytes, directoryStart), (entryCount, fullSize, fullStart));\n',
     b'',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R6 rows: Check no longer calls the directory layout check",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'            CheckDirectoryLayout(hasZip64, entryCount, directoryStart, directoryBytes, directoryEnd);\n',
     b'',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-studio R6 rows: the record reader loses its physical bound",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'            if (directoryEnd - file.Position > maximumDirectoryBytes) throw MetadataLimit(maximumDirectoryBytes);\n',
     b'',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    # Hardening only: deleting Check's early declared-size limit survives the current compiled probes (see the comment
    # beside the compiled R6 rows), but the R5 source sequence requires that limit before the seek to the directory.
    ("w2-studio R6 rows: Check loses its early declared-size limit (hardening only)",
     os.path.join(REPO, "modules", "PetStudio", "SkinZipDirectory.cs"),
     b'            if (directoryBytes > maximumDirectoryBytes) throw MetadataLimit(maximumDirectoryBytes);\n',
     b'',
     "w2-studio R5: the ZIP checks use independently decoded end records and the record reader bounds its physical span"),
    ("w2-hostrt-b: preferences wrongly advances displayed choices after a failed batch",
     OPTIONS_SHELL,
     b'                    if (ok)\n                    {\n                        shownSpeaker = nextSpeaker;',
     b'                    if (!ok)\n                    {\n                        shownSpeaker = nextSpeaker;',
     "preferences advances the three displayed choices only after the batch commits successfully"),
    ("w2-hostrt-b: preferences selector ignores its only argument",
     os.path.join(REPO, "src", "dotNet", "Program.cs"),
     b'Array.IndexOf(args, WpfOptionsSelfTest.PreferencesSelectionFlag) >= 0',
     b'Array.IndexOf(args, WpfOptionsSelfTest.PreferencesSelectionFlag) > 0',
     "the headless preferences selector exits before UI startup and the stock WPF suite grades the same checks"),
    ("w2-hostrt-b: preferences stock suite ignores the selection fixture verdict",
     os.path.join(REPO, "src", "dotNet", "WpfOptionsSelfTest.cs"),
     b'ok &= PreferencesSelectionChecks(sb, startupRunKey);',
     b'PreferencesSelectionChecks(sb, startupRunKey);',
     "the headless preferences selector exits before UI startup and the stock WPF suite grades the same checks"),
    ("w2-hostrt-b C33: the Answer tray item bypasses the bounded question",
     os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
     b"TrayQuestionRules.ShortQuestionText(current.Text)", b"current.Text",
     "w2-hostrt-b C33: Answer and No answer render the bounded tray question"),
    ("w2-hostrt-b C33: the No answer tray item bypasses the bounded question",
     os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
     b"TrayQuestionRules.ShortQuestionText(u.Text)", b"u.Text",
     "w2-hostrt-b C33: Answer and No answer render the bounded tray question"),
)


CASES += (
    ("w2-petload r2: startup does not deliver the fallback notice to the tray",
     STARTUP,
     b'LoadActivePet(pi.ShowStartupBalloon,',
     b'LoadActivePet((message, submitted) => { },',
     "startup routes a fallback notice through the tray and flushes it after icon assignment"),
    ("w2-petload r3: the tray tries to flush a pending balloon before the icon is assigned",
     PROCESS_ICON_CS,
     b"                assign();\n                FlushPendingBalloon();",
     b"                FlushPendingBalloon();\n                assign();",
     "startup routes a fallback notice through the tray and flushes it after icon assignment"),
    ("w2-petload r3: a startup balloon is discarded while awaiting an icon",
     PROCESS_ICON_CS,
     b"                    pendingBalloon = Submit;\n                    pendingStartup = startup;",
     b"                    pendingBalloon = null;\n                    pendingStartup = startup;",
     "startup routes a fallback notice through the tray and flushes it after icon assignment"),
    ("w2-petload r3: the native tray sink reports submission without requesting a balloon",
     PROCESS_ICON_CS,
     b"                ni.ShowBalloonTip(10000);\n                return true;",
     b"                return true;",
     "startup routes a fallback notice through the tray and flushes it after icon assignment"),
    ("w2-petload r3: a pet without icon bytes leaves the startup balloon waiting",
     STARTUP,
     b"                pi.EnsureDefaultIcon();\n                return;",
     b"                return;",
     "startup routes a fallback notice through the tray and flushes it after icon assignment"),
    ("w2-petload r4: the production tray treats visibility alone as balloon readiness",
     PROCESS_ICON_CS,
     b"            return ni.Icon != null && TrayIconPresence.TryIsPresent(ni) != false\n"
     b"                ? BalloonAvailability.Ready : BalloonAvailability.WaitingForIcon;",
     b"            return BalloonAvailability.Ready;",
     "the production tray reports balloons ready only for a visible assigned icon whose shell presence is not false"),
    ("w2-petload r4: the default tray constructor always reports balloon readiness",
     PROCESS_ICON_CS,
     b"            balloonAvailability = GetBalloonAvailability;",
     b"            balloonAvailability = () => BalloonAvailability.Ready;",
     "the production tray reports balloons ready only for a visible assigned icon whose shell presence is not false"),
    ("ci-hostmarkers: the build omits the host marker upload step", BUILD_YML,
     b"      - name: Keep the host self-test markers of a red run\n"
     b"        if: ${{ !cancelled() && steps.host_selftests.outcome == 'failure' && steps.host_selftests.outputs.host_selftests_failed == 'true' && steps.host_selftests.outputs.host_marker_directory != '' }}\n"
     b"        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9   # v7.0.2\n"
     b"        with:\n"
     b"          name: host-selftest-markers\n"
     b"          path: ${{ steps.host_selftests.outputs.host_marker_directory }}\n"
     b"          if-no-files-found: warn\n"
     b"          retention-days: 30\n",
     b"", "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: the release marker upload loses its failure condition", RELEASE_YML,
     b"        if: ${{ !cancelled() && steps.release_tests.outcome == 'failure' && steps.release_tests.outputs.host_selftests_failed == 'true' && steps.release_tests.outputs.host_marker_directory != '' }}\n",
     b"", "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: the publisher copies dp files by pattern instead of registered name", SELFTESTS,
     b"        foreach ($name in $Names) {\n"
     b"            $source = Join-Path $LogDirectory $name\n",
     b"        foreach ($name in @(Get-ChildItem -LiteralPath $LogDirectory -Filter 'dp-*.txt' -File | Select-Object -ExpandProperty Name)) {\n"
     b"            $source = Join-Path $LogDirectory $name\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: an unconfirmed child no longer withholds marker publication", SELFTESTS,
     b"            if ($child.StopProblem) { $unconfirmedChild = $true }\n",
     b"",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: the finalizer adds markers from selectors that did not run", SELFTESTS,
     b"    if ($anyFailure -and $env:DESKTOP_AI_COMPANION_HOST_SELFTEST_EVIDENCE) {\n",
     b"    foreach ($registered in @($SelfTestFlags.Values)) { if ($registered -and -not $ranMarkers.Contains($registered)) { $ranMarkers.Add($registered) } }\n"
     b"    if ($anyFailure -and $env:DESKTOP_AI_COMPANION_HOST_SELFTEST_EVIDENCE) {\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: an earlier step exports a credential through the job environment file", BUILD_YML,
     b"        run: Add-Content -LiteralPath $env:GITHUB_ENV -Value ('CI_JOB_STARTED_UTC=' + [DateTime]::UtcNow.ToString('o'))\n",
     b"        run: Add-Content -LiteralPath $env:GITHUB_ENV -Value ('CI_JOB_STARTED_UTC=' + [DateTime]::UtcNow.ToString('o') + \"`nGH_TOKEN=${{ github.token }}\")\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: the checkout in the release test job retains its credential", RELEASE_YML,
     b"          ref: ${{ needs.release.outputs.commit }}\n"
     b"          persist-credentials: false\n",
     b"          ref: ${{ needs.release.outputs.commit }}\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: r2 rF a failed host child loses its registered marker", SELFTESTS,
     b"        if ($marker) { $ranMarkers.Add($marker) }\n",
     b"        if ($child.ExitCode -ne 0) { $marker = $null }\n"
     b"        if ($marker) { $ranMarkers.Add($marker) }\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: r2 rG a second build upload always publishes the host marker directory", BUILD_YML,
     b"      - name: Run each module's own self-test\n",
     b"      - name: Upload the host evidence directory\n"
     b"        if: ${{ always() }}\n"
     b"        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9   # v7.0.2\n"
     b"        with:\n"
     b"          name: host-evidence-always\n"
     b"          path: ${{ steps.host_selftests.outputs.host_marker_directory }}\n"
     b"\n"
     b"      - name: Run each module's own self-test\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: r3 rF2 a failed host child clears its marker before collection", SELFTESTS,
     b"        if ($marker) { $ranMarkers.Add($marker) }\n",
     b"        if ($child.ExitCode -ne 0) { Clear-Variable -Name marker }\n"
     b"        if ($marker) { $ranMarkers.Add($marker) }\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    # rH1 also pins the single-command launch: the earlier assignment check catches this row on its own.
    ("ci-hostmarkers: r3 rH1 the host child pipeline assigns away a failed marker", SELFTESTS,
     b"            $child = Invoke-SelfTestChild -ExecutablePath $ExecutablePath -Flag $flag -TimeoutSeconds $TimeoutSeconds"
     b" -StartOptions $options -WarningLogDirectory $desktopResourceWarningDirectory\n",
     b"            $child = Invoke-SelfTestChild -ExecutablePath $ExecutablePath -Flag $flag -TimeoutSeconds $TimeoutSeconds"
     b" -StartOptions $options -WarningLogDirectory $desktopResourceWarningDirectory"
     b" | ForEach-Object { if ($_.ExitCode -ne 0) { $marker = $null }; $_ }\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: r3 rH2 the host child pipeline clears a failed marker", SELFTESTS,
     b"            $child = Invoke-SelfTestChild -ExecutablePath $ExecutablePath -Flag $flag -TimeoutSeconds $TimeoutSeconds"
     b" -StartOptions $options -WarningLogDirectory $desktopResourceWarningDirectory\n",
     b"            $child = Invoke-SelfTestChild -ExecutablePath $ExecutablePath -Flag $flag -TimeoutSeconds $TimeoutSeconds"
     b" -StartOptions $options -WarningLogDirectory $desktopResourceWarningDirectory"
     b" | ForEach-Object { if ($_.ExitCode -ne 0) { Clear-Variable -Name marker }; $_ }\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: r3 literal path a second build upload names the evidence directory directly", BUILD_YML,
     b"      - name: Run each module's own self-test\n",
     b"      - name: Additional host evidence path\n"
     b"        if: ${{ false }}\n"
     b"        uses: actions/upload-artifact@cf430e030ddbb5b0abf93d22962f4752f3646cd9   # v7.0.2\n"
     b"        with:\n"
     b"          name: additional-host-evidence\n"
     b"          path: ${{ runner.temp }}/host-selftest-evidence\n"
     b"\n"
     b"      - name: Run each module's own self-test\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
    ("ci-hostmarkers: r3 a selected host flag loses its marker before launch", SELFTESTS,
     b"        $marker = $SelfTestFlags[$flag]\n",
     b"        $marker = $SelfTestFlags[$flag]\n"
     b"        if ($flag -ceq '--catalog-selftest') { $marker = $null }\n",
     "CI host markers: build.yml and release.yml upload only the host runner's failure evidence"),
)


CASES += (
    ("w2-hostrt-b C20: the ordinary spawn tracks only extra pets", STARTUP,
     b"            AdmitPet(newSheep, entry);", b"            if (entry != null) AdmitPet(newSheep, entry);",
     "w2-hostrt-b C20: classic and tick roots and births register disposal for default and extra pets"),
    ("w2-hostrt-b C20: a tick birth skips its roster registration", STARTUP,
     b"            bornPets.Add(pet);\n            AdmitPet(pet, entry);", b"            bornPets.Add(pet);",
     "w2-hostrt-b C20: classic and tick roots and births register disposal for default and extra pets"),
    ("w2-hostrt-b C20: only extras subscribe to disposal", STARTUP,
     b"            pet.Disposed += RosterPetDisposed;", b"            if (entry != null) pet.Disposed += RosterPetDisposed;",
     "w2-hostrt-b C20: classic and tick roots and births register disposal for default and extra pets"),
    ("w2-hostrt-b C20: shutdown immediately forgets all live slots", STARTUP,
     b"                RetireAllPets();", b"                iSheeps = 0;",
     "w2-hostrt-b C20: tick retirement and shutdown detach before a synchronous close or farewell"),
    ("w2-hostrt-b C20: a tick retirement waits for disposal to detach", STARTUP,
     b"            DetachPet(pet);\n            try { if (!pet.IsDisposed) pet.Close(); }",
     b"            try { if (!pet.IsDisposed) pet.Close(); }",
     "w2-hostrt-b C20: tick retirement and shutdown detach before a synchronous close or farewell"),
)

CASES += (
    ("w2-hostrt-b integration: the clicked pet dispatches its owner instead of itself",
     os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
     b"                ReportPoke(this);", b"                ReportPoke(Owner as FormCompanion);",
     "a poke is attributed to the pet that was actually clicked"),
    ("w2-hostrt-b integration: the default tick recovery leaves the pet stopped",
     os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
     b"internal virtual void RespawnAfterTickFault() { Play(); }",
     b"internal virtual void RespawnAfterTickFault() { }",
     "a tick that throws is logged, never shown in a modal box, before the pet respawns or is removed"),
    (
        "w2-hostrt-b F2: omit the --pet-roster-selftest registration",
        SELFTESTS,
        b"    '--pet-roster-selftest'              = 'dp-pet-roster-selftest.txt'\n",
        b"",
        "Invoke-SelfTests.ps1 registers host selector --pet-roster-selftest",
    ),
    (
        "w2-hostrt-b F2: omit the --startup-exit-selftest registration",
        SELFTESTS,
        b"    '--startup-exit-selftest'            = 'dp-startup-exit-selftest.txt'\n",
        b"",
        "Invoke-SelfTests.ps1 registers host selector --startup-exit-selftest",
    ),
    (
        "w2-hostrt-b F2: omit the --fatal-exit-selftest registration",
        SELFTESTS,
        b"    '--fatal-exit-selftest'              = 'dp-fatal-exit-selftest.txt'\n",
        b"",
        "Invoke-SelfTests.ps1 registers host selector --fatal-exit-selftest",
    ),
    ("w2-hostrt-b F2: the startup fixture creates a top-level watcher",
     os.path.join(REPO, "src", "dotNet", "ProcessIcon.StartupExitSelfTest.cs"),
     b"using (var icon = new ProcessIcon())\n            using (var watcher = TaskbarWatcher.CreateMessageOnlyForSelfTest(icon.RequestOrderlyExit, icon.RequestSessionEndExit)",
     b"using (var icon = new ProcessIcon())\n            using (var watcher = new TaskbarWatcher(null, icon.RequestOrderlyExit, icon.RequestSessionEndExit)",
     "host self-test --startup-exit-selftest delivers direct messages to a message-only watcher"),
    (
        "w2-hostrt-b F2: lower the pet roster marker assertion floor",
        SELFTESTS,
        # A regex, not the row's bytes: the floor rows carry a trailing comment naming the hosted run, and the
        # literal row went NO-OP when 5b8fa4a9 added it. Only the number is changed; the comment is kept.
        re.compile(rb"(?m)^(        '--pet-roster-selftest' = )5(?=[ \t]*(?:#[^\r\n]*)?\r?$)"),
        rb"\g<1>4",
        "Invoke-SelfTests.ps1 grades --pet-roster-selftest using dp-pet-roster-selftest.txt and a floor of 5",
    ),
    (
        "w2-hostrt-b F2: drop the result dialog check from its registered WPF parent",
        os.path.join(REPO, "src", "dotNet", "WpfOptionsSelfTest.cs"),
        b'                ok &= ResultDialogHasSettingsOwner(sb);\n',
        b'                ok &= true;\n',
        "--companion-result-dialog-selftest is covered by registered parent --wpf-options-selftest",
    ),
    (
        "w2-hostrt-b F2: leave a stale census exemption for a removed modifier",
        os.path.join(REPO, "src", "dotNet", "Shimeji", "ShimejiWindowSelfTest.cs"),
        b'public const string KeepScratchFlag = "--keep-scratch";',
        b'public const string KeepScratchFlag = "fixture";',
        "the host declares --keep-scratch and gives it one test disposition",
    ),
    (
        "w2-hostrt-b F2: report success when the startup watchdog cannot recover its STA",
        os.path.join(REPO, "src", "dotNet", "ProcessIcon.StartupExitSelfTest.cs"),
        b'finally { Environment.Exit(1); }',
        b'finally { Environment.Exit(0); }',
        "host self-test --startup-exit-selftest records the wedged case and failed marker before its only ordinary exit",
    ),
    ("w2-hostrt-b F2: the startup fixture explicitly shows a window",
     os.path.join(REPO, "src", "dotNet", "ProcessIcon.StartupExitSelfTest.cs"),
     b"passed = MeasureSessionEnd(icon, lifetime, window, true, report);",
     b"window.Show();\n                                passed = MeasureSessionEnd(icon, lifetime, window, true, report);",
     "host self-test --startup-exit-selftest avoids window display, tray visibility and focus changes"),
    ("w2-hostrt-b F2: the startup fixture drops the About display hook",
     os.path.join(REPO, "src", "dotNet", "ProcessIcon.StartupExitSelfTest.cs"),
     b"Wpf.OptionsShell.ShowAboutForSelfTest = delegate(System.Windows.Window window)",
     b"Func<System.Windows.Window, bool?> unusedShow = delegate(System.Windows.Window window)",
     "host self-test --startup-exit-selftest intercepts OpenAbout before the call and restores the saved hook in finally"),
    ("w2-hostrt-b F1: another assertion follows the documented source count",
     HARDENING,
     b"Write-Host 'PASS: runtime hardening source invariants.'",
     b"Assert-True ($true) 'post-count ordering witness'\nWrite-Host 'PASS: runtime hardening source invariants.'",
     "runtime-hardening-selftest.ps1 checks the documented source-invariant count after every other assertion"),
    ("w2-hostrt-b C28 production dispatch forgets which pet was clicked",
     os.path.join(REPO, "src", "dotNet", "FormCompanion.cs"),
     b'Program.Mainthread.OnPetPoked(pet);', b'Program.Mainthread.OnPetPoked(null);',
     "w2-hostrt-b C28: the normal right branch rejects child effects before forwarding the clicked pet"),
)

CASES += (
    ("w2-hostrt-b C24: begin WinForms exit before closing the WPF windows",
     PROCESS_ICON_CS,
     b"try { Wpf.OptionsShell.CloseOpenWindow(); }\n            finally { try { Application.Exit(); } catch { } }",
     b"try { Application.Exit(); }\n            finally { try { Wpf.OptionsShell.CloseOpenWindow(); } catch { } }",
     "w2-hostrt-b C24: tray session end closes open WPF windows before exit"),
    ("w2-hostrt-b C24: post only Application.Exit on the SystemEvents worker route",
     os.path.join(REPO, "src", "dotNet", "AppLifetime.cs"),
     b"if (Environment.CurrentManagedThreadId != ownerThreadId) BeginInvoke(sessionEnd);",
     b"if (Environment.CurrentManagedThreadId != ownerThreadId) BeginInvoke((MethodInvoker)Application.Exit);",
     "w2-hostrt-b C24: SystemEvents dispatches complete session end to the form owner"),
    ("w2-hostrt-b C24: infer the session-ending caller from a disappearing handle",
     os.path.join(REPO, "src", "dotNet", "AppLifetime.cs"),
     b"if (Environment.CurrentManagedThreadId != ownerThreadId)", b"if (InvokeRequired)",
     "w2-hostrt-b C24: session end compares the caller with the constructor's UI thread"),
    ("w2-hostrt-b C31: leave the guarded production loop callback inert",
     PROGRAM, b"delegate(AppLifetime lifetime) { Application.Run(lifetime); }",
     b"delegate(AppLifetime lifetime) { if (false) Application.Run(lifetime); }",
     "w2-hostrt-b C31: normal startup uses the guarded main loop and cleans up on return"),
)
CASES += (
    ("catalog-605: the Updates lookup drops the observed description before building the row",
     PETSPANE,
     b"result.Add(new StalePet { Pet = pet, Freshness = seen.Freshness, Text = seen.Text });",
     b"result.Add(new StalePet { Pet = pet, Freshness = seen.Freshness });",
     "the Pets pane offers a content update, stamps what it installed, and says so"),
    ("catalog-605: the Updates renderer constructs the card without adding it to the grid",
     PETSPANE,
     b"_updatesGrid.Children.Add(BuildUpdateCard(entry));",
     b"BuildUpdateCard(entry);",
     "the Pets pane offers a content update, stamps what it installed, and says so"),
)
# marathon-1201 reconcile-next2: the Companions Check reads Available membership before its awaited staleness diff again,
# as it did before the reconciliation, so a Cancel or download clicked during that await is painted over.
CASES += (
    ("reconcile-next2: the Check reads Available membership before its awaited staleness diff",
     PETSPANE,
     b"                if (!IsLoaded) return;\n"
     b"                // Off the UI thread, for the reason RefreshCatalogOnOpen gives: this SHA-256s every\n"
     b"                // installed catalog companion. A deliberate button press made it tolerable, not\n"
     b"                // free, and the window froze for the duration on a large library.\n"
     b"                RemoteCatalog fetched = _lastCatalog;\n"
     b"                List<StalePet> stalePets = await Task\n"
     b"                    .Run(delegate { return DiffStale(fetched); }, _netCts.Token)\n"
     b"                    .ConfigureAwait(true);\n"
     b"                if (!IsLoaded) return;\n"
     b"                // Read when painted: a Cancel or download clicked during the await above changes which ids are local.\n"
     b"                List<CatalogCompanion> newPets = DiffNew();\n"
     b"                RenderAvailable(newPets);\n",
     b"                if (!IsLoaded) return;\n"
     b"                List<CatalogCompanion> newPets = DiffNew();\n"
     b"                // Off the UI thread, for the reason RefreshCatalogOnOpen gives: this SHA-256s every\n"
     b"                // installed catalog companion. A deliberate button press made it tolerable, not\n"
     b"                // free, and the window froze for the duration on a large library.\n"
     b"                RemoteCatalog fetched = _lastCatalog;\n"
     b"                List<StalePet> stalePets = await Task\n"
     b"                    .Run(delegate { return DiffStale(fetched); }, _netCts.Token)\n"
     b"                    .ConfigureAwait(true);\n"
     b"                if (!IsLoaded) return;\n"
     b"                RenderAvailable(newPets);\n",
     "the Companions Check reads Available membership only after its staleness diff has been awaited, when it paints"),
    # Round 2 (lead decision 3 on Codex F's cold review of 4e81ed86): the scan started and stored, membership read, and only
    # then the stored scan awaited. The scan is still SCHEDULED before the read, so the first form of the check passed it,
    # though a Cancel during the wait is painted over exactly as before.
    ("reconcile-next2 r2: the Check starts and stores its staleness scan, reads Available membership, then awaits the scan",
     PETSPANE,
     b"                RemoteCatalog fetched = _lastCatalog;\n"
     b"                List<StalePet> stalePets = await Task\n"
     b"                    .Run(delegate { return DiffStale(fetched); }, _netCts.Token)\n"
     b"                    .ConfigureAwait(true);\n"
     b"                if (!IsLoaded) return;\n"
     b"                // Read when painted: a Cancel or download clicked during the await above changes which ids are local.\n"
     b"                List<CatalogCompanion> newPets = DiffNew();\n"
     b"                RenderAvailable(newPets);\n",
     b"                RemoteCatalog fetched = _lastCatalog;\n"
     b"                Task<List<StalePet>> staleScan = Task\n"
     b"                    .Run(delegate { return DiffStale(fetched); }, _netCts.Token);\n"
     b"                List<CatalogCompanion> newPets = DiffNew();\n"
     b"                List<StalePet> stalePets = await staleScan.ConfigureAwait(true);\n"
     b"                if (!IsLoaded) return;\n"
     b"                RenderAvailable(newPets);\n",
     "the Companions Check reads Available membership only after its staleness diff has been awaited, when it paints"),
)


# The ONE baseline failure a branch is allowed to carry, and the reason it is safe to score
# against. The self-test compares SMOKETEST.md's "N source invariants" figure to its own
# assertion count, so a branch that ADDS an assertion cannot be green until the doc is updated --
# which happens at the merge, in a file the branch may not own.
#
# What makes tolerating it rigorous rather than convenient: the self-test runs under
# ErrorActionPreference = Stop and Assert-True throws, so it aborts at its FIRST failing
# assertion -- and the doc-count invariants are its LAST two. Seeing this text in the output is
# therefore proof that every assertion before it passed. A mutated assertion aborts the run
# earlier and prints its own text instead of this one, so the two cannot be confused.
DOC_COUNT_DRIFT = "source-invariant count matches this file"


# unwrapped_lines (N-bd-w8-studio-1-02) lives in mutation_process.py since N-bd-w9-tests-harness-1-03, where
# mutate-diagnostics.py reads the same script's output through the same copy; its docstring holds the measurements.


def saw_doc_count_drift(out):
    return any(DOC_COUNT_DRIFT in line and not line.strip().startswith("PASS:")
               for line in unwrapped_lines(out))



def line_ending_variant(base, old, new):
    """Pick the (old, new) pair whose line endings match the FILE being mutated.

    Every pattern in this file is written with LF. Several target files are CRLF in the working tree,
    and a CRLF file cannot contain an LF pattern, so those cases printed "NO-OP (pattern matched 0
    times)" and covered nothing at all -- a silent loss of coverage, which the release checklist is
    explicit is worse than a failure because it looks like a result.

    Measured 2026-09-25: this accounted for ALL SEVEN no-op cases across this harness and its sibling
    (one here, six in mutate-agentflow.py). Every one of them was read as "the source moved"; none of
    them had. CompanionsPaneControl.cs, for instance, is 1014 CRLF lines and 0 bare LF.

    Restoring is unaffected either way: the loops below write back the ORIGINAL bytes they read, so a
    file's line endings are never rewritten by a mutation run.
    """
    if base.count(old) == 1:
        return old, new
    as_crlf = lambda b: b.replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
    crlf_old, crlf_new = as_crlf(old), as_crlf(new)
    if base.count(crlf_old) == 1:
        return crlf_old, crlf_new
    return old, new

CASES += (
    ("w2-hostrt-b C25: the application does not subscribe to unhandled faults",
     os.path.join(REPO, "src", "dotNet", "LastChance.cs"),
     b"AppDomain.CurrentDomain.UnhandledException += OnUnhandled;",
     b"GC.KeepAlive(typeof(LastChance));",
     "w2-hostrt-b C25: the subscribed unhandled event logs and enters the fatal step before exit"),
    ("w2-hostrt-b C25: the event discards its exception",
     os.path.join(REPO, "src", "dotNet", "LastChance.cs"),
     b"e == null ? null : e.ExceptionObject as Exception, Console.Error,",
     b"null, Console.Error,",
     "w2-hostrt-b C25: the subscribed unhandled event logs and enters the fatal step before exit"),
    ("w2-hostrt-b C25: fatal startup wires the orderly dialog launcher",
     os.path.join(REPO, "src", "dotNet", "Program.cs"),
     b"RegisterFatalExit(pi.RemoveForFatalExit, StartReplacement);",
     b"RegisterFatalExit(pi.RemoveForFatalExit, LaunchReplacement);",
     "w2-hostrt-b C25: the live tray and predecessor-aware launcher supply the fatal step"),
    ("w2-hostrt-b C25: normal shutdown consumes a different request from the fatal path",
     os.path.join(REPO, "src", "dotNet", "Program.cs"),
     b"LaunchRequestedReplacement(launchReplacement);",
     b"launchReplacement(null);",
     "w2-hostrt-b C25: the live tray and predecessor-aware launcher supply the fatal step"),
    ("w2-hostrt-b C25: the live tray adapter skips shell removal",
     os.path.join(REPO, "src", "dotNet", "ProcessIcon.cs"),
     b"TrayIconPresence.TryDeleteBehindWinForms(ni);",
     b"GC.KeepAlive(ni);",
     "w2-hostrt-b C25: the live tray and predecessor-aware launcher supply the fatal step"),
)

# H4 (cross-family review of 2105ea92). The parts of the fatal tray ordering a headless tray cannot reach; the
# compiled guards are rows in mutate-selftest-guards.py on --fatal-exit-selftest. Each moves or conditions a guard
# while leaving its statement in the file, so a check that only asked whether the statement exists would survive.
CASES += (
    ("w2-hostrt-b H4: the fatal step deletes the shell entry only when it took the gate",
     PROCESS_ICON_CS,
     b"                TrayIconPresence.TryDeleteBehindWinForms(ni);",
     b"                if (gateTaken) TrayIconPresence.TryDeleteBehindWinForms(ni);",
     "w2-hostrt-b H4: fatal tray removal marks the tray, waits a bounded time for the gate and deletes whether or not it got it"),
    ("w2-hostrt-b H4: the tray re-add checks the fatal mark only after re-adding",
     PROCESS_ICON_CS,
     b"                if (fatalRemoval) return;\n                NotifyIcon icon = ni;\n                if (icon == null) return;\n"
     b"                try\n                {\n"
     b"                    // The re-add is an add: it goes out under the app's own name, never a question's tooltip, or a shell\n"
     b"                    // restart while a question waited would file that tooltip as the icon's permanent name (app 1.6.0).\n"
     b"                    icon.Text = TrayDisplayName;\n                    ReassertSequence(new NotifyIconVisibility(icon));\n",
     b"                NotifyIcon icon = ni;\n                if (icon == null) return;\n"
     b"                try\n                {\n"
     b"                    // The re-add is an add: it goes out under the app's own name, never a question's tooltip, or a shell\n"
     b"                    // restart while a question waited would file that tooltip as the icon's permanent name (app 1.6.0).\n"
     b"                    icon.Text = TrayDisplayName;\n                    ReassertSequence(new NotifyIconVisibility(icon));\n"
     b"                    if (fatalRemoval) return;\n",
     "w2-hostrt-b H4: the tray re-add checks the fatal mark inside the gate before it re-adds or flushes"),
    ("w2-hostrt-b H4: the presence timer probes and flushes before the fatal mark",
     PROCESS_ICON_CS,
     b"            if (icon == null || fatalRemoval) { StopPresenceVerification(); return; }\n\n"
     b"            bool? present = TrayIconPresence.TryIsPresent(icon);\n            if (present == true) FlushPendingBalloon();\n",
     b"            if (icon == null) { StopPresenceVerification(); return; }\n\n"
     b"            bool? present = TrayIconPresence.TryIsPresent(icon);\n            if (present == true) FlushPendingBalloon();\n"
     b"            if (fatalRemoval) { StopPresenceVerification(); return; }\n",
     "w2-hostrt-b H4: the presence timer stops on the fatal mark before it probes, flushes or repairs"),
    ("w2-hostrt-b H4: the gate grades the fatal selector against its old floor",
     os.path.join(REPO, "tests", "Invoke-SelfTests.ps1"),
     re.compile(rb"(?m)^(        '--fatal-exit-selftest' = )16(?=[ \t]*(?:#[^\r\n]*)?\r?$)"),
     rb"\g<1>5",
     "Invoke-SelfTests.ps1 grades --fatal-exit-selftest using dp-fatal-exit-selftest.txt and a floor of 16"),
)

# ---- lane setpane-1207 (marathon-1201) ---- N-companions-check-read-paint-await-01: the exact edit the entry names, an
# await between the Check's membership read and its paint, which the order-only form of the guard passed.
CASES += (
    ("setpane-1207: the Check awaits between its membership read and the paint",
     PETSPANE,
     b"                List<CatalogCompanion> newPets = DiffNew();\n"
     b"                RenderAvailable(newPets);\n",
     b"                List<CatalogCompanion> newPets = DiffNew();\n"
     b"                await Task.Delay(1000);\n"
     b"                RenderAvailable(newPets);\n",
     "and paints it as the next statement with nothing awaited between"),
)

# ---- integration int-1162 (marathon-1201) ---- hostlife-1207 added a runtime-hardening assertion that Main hands
# OpenStartupSlot the predecessor wait (N-startup-fatal-slot-order-01) and proved it only by a hand mutation; this is
# that mutation as a row: Main passes an empty wait, so the slot is claimed before the replaced process has exited.
CASES += (
    ("int-1162: Main hands the startup slot opening no predecessor wait",
     PROGRAM,
     b"(message, caption, icon) => MessageBox.Show(message, caption, MessageBoxButtons.OK, icon), waitForReplaced);",
     b"(message, caption, icon) => MessageBox.Show(message, caption, MessageBoxButtons.OK, icon), delegate { });",
     "a replacement waits for the process it replaces before it claims a startup slot"),
)

CASES += (
    ("tools-1207: marker reader requires an adjacent runner temp separator", HARDENING,
     b"    $literalDirectory = '(?<![\\w.-])host-selftest-evidence(?![\\w.-])'",
     b"    $tempRoot = '(?:\\$\\{\\{\\s*runner\\s*\\.\\s*temp\\s*}}|\\$env:RUNNER_TEMP|\\$\\{(?:env:)?RUNNER_TEMP}|\\$RUNNER_TEMP|%RUNNER_TEMP%)'\n"
     b"    $literalDirectory = $tempRoot + '[/\\\\]+host-selftest-evidence(?=[/\\\\\\s''\"*)\\]},;]|$)'",
     "reader samples missed: Join-Path, concatenation"),
)

CASES += (
    ("guards-1207: a second summary on a converter test member is detected",
     os.path.join(REPO, "tools", "ShimejiConvert.Engine", "Shimeji", "EmitterSelfTest.cs"),
     b"        /// <summary>The FrameKey of pose <paramref name=\"poseIndex\"/> in an action's first variant, or null.</summary>\n",
     b"        /// <summary>The sheet FrameKey of the first pose of a NAMED variant of an action, so a test can name\n"
     b"        /// which of a cascade's alternatives it expects rather than trusting the emitter's own pick.</summary>\n"
     b"        /// <summary>The FrameKey of pose <paramref name=\"poseIndex\"/> in an action's first variant, or null.</summary>\n",
     "lane w2-hostmods: no member of the module host carries two summary elements"),
    ("guards-1207: the CI scope comment omits command aliases",
     HARDENING,
     b"# typed or multiple-assignment left sides, indirect .NET calls, command aliases, splats,\n",
     b"# typed or multiple-assignment left sides, indirect .NET calls, splats,\n",
     "guards-1207: CI policy-write scope names its eight existing limits"),
    ("guards-1207: the CI scope comment omits paths supplied by pipeline input",
     HARDENING,
     b"# wildcard paths and arbitrary computed names. It also omits paths supplied by pipeline input.\n",
     b"# wildcard paths and arbitrary computed names.\n",
     "guards-1207: CI write scope names pipeline input with one direct write and zero pipeline writes"),
    # Preserve the former classifier and its method boundary in a nested class.
    ("guards-1207: balloon availability 06 hides the sound classifier in a nested class",
     PROCESS_ICON_CS,
     re.compile(rb"(?ms)^(?P<classifier>        private BalloonAvailability GetBalloonAvailability\(\)"
                rb"(?P<eol>\r?\n)        \{.*?^        \})"),
     rb"        private sealed class TrayDecoy\g<eol>        {\g<eol>"
     rb"            private readonly NotifyIcon ni = null;\g<eol>\g<classifier>\g<eol>"
     rb"        private void Unused() { }\g<eol>        }\g<eol>\g<eol>"
     rb"        BalloonAvailability GetBalloonAvailability() => BalloonAvailability.Ready;",
     "the production tray reports balloons ready only for a visible assigned icon whose shell presence is not false"),
    ("guards-1207: balloon availability 08 rewires the mutable classifier in Display",
     PROCESS_ICON_CS,
     re.compile(rb"(?s)(        private )readonly (Func<BalloonAvailability> balloonAvailability;"
                rb".*?\r?\n        public void Display\(\)\r?\n        \{)(\r?\n)"),
     rb"\g<1>\g<2>\g<3>            balloonAvailability = () => BalloonAvailability.Ready;\g<3>",
     "the production tray reports balloons ready only for a visible assigned icon whose shell presence is not false"),
    ("guards-1207: clearing a startup notice marks the wrong setting", LOCALDATA_CS,
     b'                Update(writes => writes.AddFields(nameof(AppSettingsDocument.StartupNoticeCauses)),\n',
     b'                Update(writes => writes.AddFields(nameof(AppSettingsDocument.Volume)),\n',
     "guards-1207: ClearStartupNotices marks the notice field it updates"),
    ("guards-1207: delivering a startup notice marks the wrong setting", LOCALDATA_CS,
     b'                return () => Update(writes => writes.AddFields(nameof(AppSettingsDocument.StartupNoticeCauses)),\n',
     b'                return () => Update(writes => writes.AddFields(nameof(AppSettingsDocument.Volume)),\n',
     "guards-1207: PrepareStartupNotice marks the notice field it updates"),
)

# ---- lane setref-1207 (marathon-1201) ---- N-settings-unreadable-refusal-01: the three callers whose shown surface is a
# MessageBox or needs a running host compose their text in a helper that --preferences-selection-selftest grades; these
# put each caller back on its bare text, and each must fail only its own wiring assertion.
CASES += (
    ("setref-1207: the Use button's failure line skips WithSaveRefusal",
     PETSPANE,
     b"                        : WithSaveRefusal(\"Couldn't apply that companion: \" + PaneText.Short(r.Message), data, attemptsBefore);\n",
     b"                        : (\"Couldn't apply that companion: \" + PaneText.Short(r.Message));\n",
     "the Use button names an unreadable settings file"),
    ("setref-1207: the settings window's Apply dialog skips ApplyFailureText",
     os.path.join(REPO, "src", "Portable", "Wpf", "OptionsWindow.cs"),
     b"                MessageBox.Show(this, ApplyFailureText(data, attemptsBefore), ",
     b"                MessageBox.Show(this, ApplyFailedText, ",
     "the settings window's Apply names an unreadable settings file"),
    ("setref-1207: a refused drop's dialog skips DroppedPetRejectedText",
     FORMPET,
     b"                        DroppedPetRejectedText(data, attemptsBefore),\n",
     b"                        DroppedPetRejected,\n",
     "a dropped pet whose save is refused names an unreadable settings file"),
    # The size slider's case calls the store directly because StartUp needs a running host; a StartUp setter that
    # reports success for a refused write is what that case cannot see, so the wiring assertion must.
    ("setref-1207: StartUp's size setter reports a refused write as saved",
     STARTUP,
     b"                registry.DropIfUnused(entry);\n            return changed;\n",
     b"                registry.DropIfUnused(entry);\n            return true;\n",
     "the sound link and size slider name an unreadable settings file"),
    # Round 3 (G line 78): the same wrong success by a reassignment, which kept the declaration, one return and its text.
    ("setref-1207: StartUp's size setter overwrites the store's result before returning it",
     STARTUP,
     b"                registry.DropIfUnused(entry);\n            return changed;\n",
     b"                registry.DropIfUnused(entry);\n            changed = true;\n            return changed;\n",
     "the sound link and size slider name an unreadable settings file"),
    # Round 3: the debug-window routes. Each puts its caller back on the bare line and must fail only its own assertion.
    ("setref-1207: the tray speech save logs its bare line",
     os.path.join(REPO, "src", "dotNet", "ContextMenus.cs"),
     b"            failure = data != null ? data.DescribeSaveFailureSince(failure, attemptsBefore) : failure;\n",
     b"            failure = data != null ? failure : failure;\n",
     "the tray speech save names an unreadable settings file"),
    ("setref-1207: PersistMix logs the bare mix line",
     STARTUP,
     b"AddDebugInfo(DEBUG_TYPE.error, MixSaveFailureText(Program.MyData, attemptsBefore));",
     b"AddDebugInfo(DEBUG_TYPE.error, MixSaveFailure);",
     "the on-screen mix save names an unreadable settings file"),
    ("setref-1207: the startup pet commit logs its bare warning",
     STARTUP,
     b"if (!persisted) AddDebugInfo(DEBUG_TYPE.warning, Program.MyData.DescribeSaveFailureSince(persistWarning, commitAttemptsBefore));",
     b"if (!persisted) AddDebugInfo(DEBUG_TYPE.warning, persistWarning);",
     "the startup pet commit names an unreadable settings file"),
    ("setref-1207: the staged-pet write throws its bare line",
     STARTUP,
     b"throw new IOException(StagedPetSaveFailureText(Program.MyData, stagedAttemptsBefore));",
     b"throw new IOException(StagedPetSaveFailure);",
     "the staged-pet write names an unreadable settings file"),
    # ---- round 4 (codexg's round-3 delta review): each caller's condition inverted, so its failure line would follow a
    # success and a refusal would say nothing. The call and its arguments are unchanged; the anchors keep "if (!".
    ("setref-1207: R4 polarity: a dropped pet's dialog follows a successful drop",
     FORMPET,
     b"if (!Program.Mainthread.LoadNewXMLFromString(candidate, false))",
     b"if (Program.Mainthread.LoadNewXMLFromString(candidate, false))",
     "a dropped pet whose save is refused names an unreadable settings file"),
    ("setref-1207: R4 polarity: the mix line follows a saved mix",
     STARTUP,
     b"if (!Program.MyData.PersistObservedPetMix(OnScreenMix()))",
     b"if (Program.MyData.PersistObservedPetMix(OnScreenMix()))",
     "the on-screen mix save names an unreadable settings file"),
    ("setref-1207: R4 polarity: the staged-pet refusal follows a saved pet",
     STARTUP,
     b"if (!Program.MyData.TrySetPetAssets(strXml, \"\", \"\", newSource))",
     b"if (Program.MyData.TrySetPetAssets(strXml, \"\", \"\", newSource))",
     "the staged-pet write names an unreadable settings file"),
    ("setref-1207: R7 gate: the stock WPF Run never reaches RunCases",
     os.path.join(REPO, "src", "dotNet", "WpfOptionsSelfTest.cs"),
     b"bool ok = RunWithStartupRedirect(sb, StartupGuardLabel, startupRunKey => RunCases(sb, startupRunKey));",
     b"bool ok = RunWithStartupRedirect(sb, StartupGuardLabel, startupRunKey => true);",
     "the stock WPF suite runs its cases through the startup guard and reports their verdict"),
    # PIN2 on b3334565: the same two statements inside an optional conditional, then an unconditional success.
    # The substring check passed this shape; the whole-body check must not.
    ("setref-1207: R7 gate: the stock WPF Run grades its cases only under an optional condition",
     os.path.join(REPO, "src", "dotNet", "WpfOptionsSelfTest.cs"),
     b"            bool ok = RunWithStartupRedirect(sb, StartupGuardLabel, startupRunKey => RunCases(sb, startupRunKey));\n"
     b"            return WriteOptionsResult(sb, ok);\n",
     b"            if (sb.Length < 0)\n"
     b"            {\n"
     b"                bool ok = RunWithStartupRedirect(sb, StartupGuardLabel, startupRunKey => RunCases(sb, startupRunKey));\n"
     b"                return WriteOptionsResult(sb, ok);\n"
     b"            }\n"
     b"            return WriteOptionsResult(sb, true);\n",
     "the stock WPF suite runs its cases through the startup guard and reports their verdict"),
)

# Reproduce probe-r2-preferences by moving the original statement ahead of Check, keeping the
# intervening methods and the source file's line endings. The remaining rows change one call site.
STFU_WPF_CASES = os.path.join(REPO, "src", "dotNet", "WpfOptionsSelfTest.cs")
STFU_PREF_CALL = b"                ok &= PreferencesSelectionChecks(sb, startupRunKey);\n"
STFU_PRECEDING_CASE = b"                ok &= PreferencesKeepsAnOffGridVolume(sb);\n"
STFU_STOCK_FAILURE = "[stock RunCases] the headless preferences selector exits before UI startup"
CASES += (
    ("stfu-1208: preferences stock call moves to an uncalled method",
     STFU_WPF_CASES,
     re.compile(rb"(?ms)^(?P<call>" + re.escape(STFU_PREF_CALL.rstrip(b"\n")) + rb")(?P<eol>\r?\n)"
                rb"(?P<rest>.*?)(?=\r?\n        private static bool Check\(StringBuilder sb, string name, bool cond\))"),
     rb"\g<rest>\g<eol>        private static bool UncalledPreferencesForStfuProbe(StringBuilder sb, string startupRunKey)\g<eol>"
     rb"        {\g<eol>            bool ok = true;\g<eol>\g<call>\g<eol>            return ok;\g<eol>        }\g<eol>",
     STFU_STOCK_FAILURE),
    ("stfu-1208: preferences stock suite returns early on success",
     STFU_WPF_CASES,
     STFU_PREF_CALL,
     b"                if (ok) return ok;\n" + STFU_PREF_CALL,
     STFU_STOCK_FAILURE),
    ("stfu-1208: preferences stock suite jumps past the fixture",
     STFU_WPF_CASES,
     STFU_PREF_CALL,
     b"                if (ok) goto stfuAfterPreferences;\n" + STFU_PREF_CALL + b"                stfuAfterPreferences:\n",
     STFU_STOCK_FAILURE),
    ("stfu-1208: preferences stock fixture is compiled out",
     STFU_WPF_CASES,
     STFU_PRECEDING_CASE + STFU_PREF_CALL,
     b"#if false\n" + STFU_PRECEDING_CASE + STFU_PREF_CALL + b"#endif\n",
     STFU_STOCK_FAILURE),
)

RESOURCE_SOAK = os.path.join(REPO, "tests", "runtime-resource-soak.ps1")
CASES += (
    ("soak-1209: the driver asks the churn process for two settled samples",
     RESOURCE_SOAK, b"[string]$minimumSettledSamples\n", b"[string]2\n",
     "the driver sends its own four-sample floor to the churn process it starts"),
    ("soak-1209: the driver resets its own floor to two immediately before it sends it",
     RESOURCE_SOAK, b"    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_MIN_SETTLED_SAMPLES'] =",
     b"    $minimumSettledSamples = 2\n"
     b"    $startInfo.EnvironmentVariables['DESKTOPPET_RESOURCE_CHURN_MIN_SETTLED_SAMPLES'] =",
     "the driver sends its own four-sample floor to the churn process it starts"),
    ("soak-1209: the host reads a different sample-floor variable and uses its fallback",
     PROGRAM, b'"DESKTOPPET_RESOURCE_CHURN_MIN_SETTLED_SAMPLES",', b'"DESKTOPPET_UNUSED_MIN_SETTLED_SAMPLES",',
     "the host reads the requested sample floor and reports the configured value"),
    ("soak-1209: two samples suffice to publish a successful child finish",
     PROGRAM, b"if (minimumRunComplete && settledSeries.Count >= configuration.MinimumSettledSamples)",
     b"if (minimumRunComplete && settledSeries.Count >= 2)",
     "a successful child finish requires the target cycles, duration and actual settled sample count"),
    ("soak-1209: a child short of samples can continue past its duration ceiling",
     PROGRAM, b"if (elapsedMilliseconds >= configuration.MaximumDurationMilliseconds)",
     b"if (settledSeries.Count >= configuration.MinimumSettledSamples && elapsedMilliseconds >= configuration.MaximumDurationMilliseconds)",
     "the child fails at its duration ceiling before scheduling another cycle"),
    ("soak-1209: the driver accepts two measured samples even when it requested four",
     RESOURCE_SOAK, b"if ($settled.Count -lt $minimumSettledSamples) {",
     b"if ($settled.Count -lt 2) {",
     "the driver rejects a short actual sample series against its own floor before grading growth"),
    ("soak-1209: the driver grants one interval of growth for every settled sample",
     RESOURCE_SOAK, b"$bound = $perInterval * $observedIntervals", b"$bound = $perInterval * $settled.Count",
     "the driver bounds each counter by its rate times the measured adjacent intervals before reporting their medians"),
)


def repair_stranded_mutant():
    """Put back a mutant a hard-killed run left (N-bd-w6-tests-harness-1-01). Returns None to go on, or the exit code to
    stop with: 2 when the record cannot be acted on, or when the file it put back is one this process already imported,
    which would run the rest as the mutant."""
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


def check_patterns(cases):
    """Every case's pattern counted against its file; nothing is run or mutated (N-guards-hardening-check-patterns-01, the
    port of tests/mutate-selftest-guards.py's check_patterns). Until this existed a case whose bytes moved was found only
    when it was run, as one NO-OP line among seven hundred, and a regex case whose replacement function raised stopped the
    whole run with a traceback. Counted exactly as main() counts: read() bytes, line_ending_variant for a byte pattern,
    subn for a compiled one, exactly once. Also refused: a blank or duplicate case name (--only selects by substring, so a
    duplicate is two cases nobody can run apart), a case of the wrong shape, an empty expected label (it is matched by
    substring, so '' is in every line and any failure would read FIRED), and a mutant equal to the source (it can only
    SURVIVE). 1 on any of them."""
    bad = 0
    seen = set()
    rejected = set()
    for index, case in enumerate(cases):
        name = case[0] if isinstance(case, (tuple, list)) and case else None
        if not isinstance(name, str) or not name.strip():
            print("  BAD CASE ID  %r" % (name,))
            bad += 1
            rejected.add(index)
            continue
        identity = name.casefold()
        if identity in seen:
            print("  DUPLICATE CASE ID  %s" % name)
            bad += 1
        seen.add(identity)
    for index, case in enumerate(cases):
        if index in rejected:
            continue
        if len(case) != 5:
            print("  BAD CASE SHAPE  %s (%d fields)" % (case[0], len(case)))
            bad += 1
            continue
        name, path, old, new, expect = case
        if not isinstance(expect, str) or not expect.strip():
            print("  NO EXPECTED LABEL  %s" % name)
            bad += 1
            continue
        if not os.path.isfile(path):
            print("  NO FILE  %s (%s)" % (name, path))
            bad += 1
            continue
        base = read(path)
        if hasattr(old, "subn"):
            try:
                mutant, count = old.subn(new, base)
            except Exception as error:
                print("  BROKEN (replacement raised %s: %s)  %s" % (type(error).__name__, error, name))
                bad += 1
                continue
        else:
            old_v, new_v = line_ending_variant(base, old, new)
            count = base.count(old_v)
            mutant = base.replace(old_v, new_v)
        if count != 1:
            print("  NO-OP (pattern matched %d times)  %s" % (count, name))
            bad += 1
        elif mutant == base:
            print("  IDENTICAL MUTANT  %s" % name)
            bad += 1
    print("%d cases, %d not matching exactly once." % (len(cases), bad))
    return 1 if bad else 0


def main():
    global JOURNAL
    # Before anything is printed: a redirected cp1252 stdout cannot encode a marker a printed line may quote
    # (N-bd-w7-aibrain-1-03; mutation_process.utf8_stdio says why UTF-8).
    utf8_stdio()
    parser = argparse.ArgumentParser()
    parser.add_argument("--only", default=None)
    parser.add_argument("--check-patterns", action="store_true",
                        help="count every case's pattern in its file and exit 1 on any not matching once; runs nothing")
    args = parser.parse_args()
    if args.check_patterns:
        # Every case or none: a selection would leave the rest unread, which is the gap this flag exists to close.
        if args.only is not None:
            parser.error("--check-patterns reads every case; it cannot be combined with --only")
        return check_patterns(CASES)
    # Selected BEFORE the baseline run, and an empty selection is refused where it costs nothing (RA-353,
    # N-petstudio-01): a mistyped substring would otherwise run the baseline and print "0/0 fired." with
    # exit 0. Case-insensitive, like tests/mutate-selftest-guards.py.
    cases = [c for c in CASES if args.only is None or args.only.lower() in c[0].lower()]
    if not cases:
        print("no case matched --only=%s" % args.only)
        return 2
    # Before the baseline run reads the tree as clean: put back a mutant a hard-killed run left, the same first act as
    # the sibling harnesses (N-bd-w6-tests-harness-1-01).
    JOURNAL = RestoreJournal(journal_path(__file__))
    stopped = repair_stranded_mutant()
    if stopped is not None:
        return stopped

    print("baseline: the hardening self-test must pass before anything is scored")
    code, out = run()
    degraded = code != 0 and saw_doc_count_drift(out)
    if code != 0 and not degraded:
        print("BASELINE NOT GREEN, refusing to score.")
        print(out[-1200:])
        return 2
    if degraded:
        print("  *** BASELINE DEGRADED: SMOKETEST.md's invariant count is not updated yet. ***")
        print("  Scoring continues: the self-test aborts at its FIRST failure and the doc count is")
        print("  its LAST assertion, so everything this harness scores ran and passed.")
    print("  baseline %s (%d assertions)\n"
          % ("DEGRADED" if degraded else "PASS", out.count("PASS:")))
    # The degraded baseline's own failure lines (N-audit-1106-347). A case whose expected text is on one of them, the
    # DOC DRIFT case's above all, would otherwise read FIRED whatever its mutation did, because the baseline already
    # printed that line. A hit counts only on a line the baseline did not print: the doc-count assertion names both
    # numbers, so a mutation that moved the documented count prints a line of its own.
    baseline_failures = set(l.strip() for l in unwrapped_lines(out) if not l.strip().startswith("PASS:")) if degraded else set()

    print("mutation run: %d case(s)%s\n" % (len(cases), "" if args.only is None else " matching --only=%s" % args.only))
    fired = 0
    for name, path, old, new, expect in cases:
        base = read(path)
        # `old` may be a compiled regex. That exists for one reason: a case whose target is a number
        # the suite is SUPPOSED to change (the documented assertion count) would otherwise go no-op
        # the first time an assertion is added, print "matched 0 times", and quietly stop covering
        # anything -- which is exactly the rot mutate-diagnostics.py was carrying.
        if hasattr(old, "subn"):
            mutant, count = old.subn(new, base)
        else:
            old_v, new_v = line_ending_variant(base, old, new)
            count = base.count(old_v)
            mutant = base.replace(old_v, new_v)
        if count != 1:
            print("  %-46s NO-OP (pattern matched %d times)" % (name, count))
            continue
        # ON DISK before the mutant is (N-bd-w6-tests-harness-1-01): the next run's repair puts it back from here.
        if JOURNAL is not None:
            JOURNAL.record(path, base, mutant, name)
        write(path, mutant)
        try:
            code, out = run()
        finally:
            write(path, base)
            # Only once the original bytes are back; clear() removes nothing this run did not record.
            if JOURNAL is not None:
                JOURNAL.clear()

        if code == 0:
            print("  %-46s SURVIVED -- the assertion is still vacuous" % name)
            continue
        # Do NOT key on the word "failed.". PowerShell renders a thrown error across several lines
        # and splits the message from that word, so the assertion text and "failed." end up on
        # DIFFERENT lines -- which made this harness report WRONG for a case that fired correctly.
        # It also puts `throw "$Name failed."` (the helper's own source) in the rendering, which a
        # naive match picks up; mutate-diagnostics.py records that half of the trap.
        #
        # A non-zero exit means this mutation broke something -- unless the baseline was degraded,
        # in which case the doc-count failure is there whatever the mutation did. It broke the RIGHT
        # thing when the expected assertion text appears anywhere in the output on a line that is
        # not a PASS. A line as the message was thrown, not as the console wrapped it (unwrapped_lines).
        bad = [l.strip() for l in unwrapped_lines(out)
               if expect in l and not l.strip().startswith("PASS:") and l.strip() not in baseline_failures]
        if bad:
            fired += 1
            print("  %-46s FIRED" % name)
            print("        %s" % bad[0][:150])
        elif degraded and saw_doc_count_drift(out):
            # The run reached the LAST assertion, so nothing this mutation touched was noticed.
            # Reported as SURVIVED and not as WRONG: with a degraded baseline a non-zero exit is
            # not evidence of anything on its own, and calling it "failed on something else" would
            # read as a harness fault rather than as a vacuous assertion.
            print("  %-46s SURVIVED -- only the baseline doc-count failure" % name)
        else:
            print("  %-46s WRONG -- failed on something else" % name)
            # Not the PASS lines: labels carry the word "failed", and the run in a 90-column console that found
            # N-bd-w8-studio-1-02 showed two of those here instead of the failure it was hiding.
            other = [l.strip() for l in unwrapped_lines(out) if "failed" in l and not l.strip().startswith("PASS:")][:2]
            for line in other[:2]:
                print("        %s" % line[:150])

    print("\n%d/%d fired." % (fired, len(cases)))
    return 0 if cases and fired == len(cases) else 1


if __name__ == "__main__":
    sys.exit(main())
