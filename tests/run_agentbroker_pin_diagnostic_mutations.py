"""Negative witnesses for AgentBroker pin diagnostics and deferred-claim ordering.

List the witnesses without changing files or starting processes:
  python -X utf8 tests/run_agentbroker_pin_diagnostic_mutations.py

Count every witness's anchors as --apply would meet them, building and writing nothing (the offline runner runs this):
  python -X utf8 tests/run_agentbroker_pin_diagnostic_mutations.py --check

In an exclusively reserved build window, run the witnesses and retain evidence:
  python -X utf8 tests/run_agentbroker_pin_diagnostic_mutations.py --apply

Only the explicit C# sources below can be temporarily changed.
No pin, verification predicate, hash implementation or vendor file is changed.
The original bytes are restored in finally, including on test/build failure.
All builds are serial. Stdout/stderr go directly to ordinary evidence files,
avoiding inherited-pipe reader waits during subprocess timeout handling.
Reporting-only witnesses require existing regressions to pass while mutated,
except a witness's own named overlap (Witness.allowed_existing_failures): then
the existing run must fail at exactly its first named check, and every named
check must pass by name in each healthy run, including the restored one.
Several witnesses can share a failure label, and a fixture can emit a label in
a loop. A healthy assertion alone does not establish which failure comes first.
The separate concurrency witness intentionally restores the product race and
runs its deterministic new check; existing regressions run after restoration.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
import uuid


ROOT = Path(__file__).resolve().parents[1]
WRAPPER = ROOT / "tools/agentbroker/Invoke-DeveloperTool.ps1"
TEST_TIMEOUT_SECONDS = 180
# The unchanged Worker took 186.687 seconds; a named failure occurs at assertion 825 of 1,070.
WORKER_EXISTING_TIMEOUT_SECONDS = 360
HEALTHY_FULL_WORKER_TIMEOUT_SECONDS = 600
SOURCES = {
    "claude": "tools/AgentBroker.Worker/Adapters/ClaudeNativeProvider.cs",
    "codex": "tools/AgentBroker.Worker/Adapters/CodexNativeAdapter.cs",
    "desktop": "tools/AgentBroker.CodexDesktopAdapter/WindowsDesktopConnection.cs",
    "router": "tools/AgentBroker.CodexDesktopAdapter/VsCodeRouterCompatibilityProfile.cs",
    "runtime": "tools/AgentBroker.Worker/BrokerRuntime.cs",
    "provider": "tools/AgentBroker.Worker/Adapters/CodexNativeProvider.cs",
    "claims": "tools/AgentBroker.Worker/DeferredDeliveryClaims.cs",
    "store": "src/AgentBroker.Core/BrokerStore.cs",
    "publication": "src/AgentBroker.Core/BrokerStore.Publication.cs",
    "tools": "tools/AgentBroker.Worker/BrokerTools.cs",
    "workerapp": "tools/AgentBroker.Worker/WorkerApplication.cs",
    "tracker": "tools/AgentBroker.Worker/McpActivityTracker.cs",
    "localcontrol": "tools/AgentBroker.Worker/LocalControlServer.cs",
    "lanprofile": "tools/AgentBroker.Worker/LanProfile.cs",
    "desktopadapter": "tools/AgentBroker.CodexDesktopAdapter/DesktopAdapter.cs",
    "publishertrust": "tools/AgentBroker.CodexDesktopAdapter/WindowsPublisherImageTrust.cs",
    "vscode": "tools/AgentBroker.CodexDesktopAdapter/VsCodeCompatibilityProfile.cs",
    "probe": "tools/AgentBroker.CodexDesktopAdapter/DesktopConnectionProfileProbe.cs",
    "channel": "tools/AgentBroker.Worker/McpChannelBridge.cs",
    "federation": "tools/AgentBroker.Worker/Federation/PeerFederation.cs",
    "models": "src/AgentBroker.Core/BrokerModels.cs",
    "pins": "tools/AgentBroker.Pins/PinDocument.cs",
    "diagnostic": "tools/AgentBroker.Worker/AdapterDiscoveryDiagnostic.cs",
    "nativepeer": "tools/AgentBroker.ClaudeAdapter/NativePeerAdapter.cs",
    "claudeadapter": "tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs",
    "claudetrust": "tools/AgentBroker.Worker/Adapters/WindowsClaudePublicImageTrust.cs",
    "workeroptions": "tools/AgentBroker.Worker/WorkerOptions.cs",
    "recoveryguidance": "tools/AgentBroker.Worker/BrokerRecoveryGuidance.cs",
    "toolfixture": "tests/AgentBroker.Worker.Tests/ToolFixture.cs",
    "scratchowner": "tests/AgentBroker.TestSupport/OwnedScratch.cs",
    "scratchfixture": "tests/AgentBroker.Worker.Tests/ScratchLifetimeChecks.cs",
    # 1.10.1 client hardening (post-push audit of e398eba2): request readers and the handoff codec.
    "handoffpacket": "tools/AgentBroker.Worker/HandoffPacket.cs",
    "handoffprepare": "tools/AgentBroker.Worker/HandoffPrepareClient.cs",
    "mcpcall": "tools/AgentBroker.Worker/McpCallClient.cs",
    "stdiobridge": "tools/AgentBroker.Worker/McpStdioBridge.cs",
}
PROJECTS = {
    "worker": "tests/AgentBroker.Worker.Tests/AgentBroker.Worker.Tests.csproj",
    "desktop": "tests/AgentBroker.Desktop.Tests/AgentBroker.Desktop.Tests.csproj",
}
ASSEMBLIES = {
    family: ROOT / Path(project).parent / "bin/Release/net10.0-windows" / (Path(project).stem + ".dll")
    for family, project in PROJECTS.items()
}
ARTIFACT_NAMES = {
    "worker": ("AgentBroker.Worker.dll", "AgentBroker.Core.dll",
               "AgentBroker.ClaudeAdapter.dll", "AgentBroker.CodexDesktopAdapter.dll"),
    "desktop": ("AgentBroker.CodexDesktopAdapter.dll",),
}


def artifact_snapshot(family: str, *, missing_ok: bool = False) -> dict:
    result = {}
    for name in (ASSEMBLIES[family].name, *ARTIFACT_NAMES[family]):
        path = ASSEMBLIES[family].parent / name
        refuse_links(path)
        if missing_ok and not path.exists():
            result[name] = None
            continue
        raw = path.read_bytes()
        after = path.stat()
        result[name] = {"path": path.relative_to(ROOT).as_posix(), "sha256": sha256(raw),
                        "mtimeNs": after.st_mtime_ns, "bytes": len(raw)}
    return result


def require_rebuilt_artifacts(before: dict, after: dict, started_ns: int) -> None:
    for name, current in after.items():
        previous = before[name]
        if current["mtimeNs"] < started_ns or (previous is not None and current["mtimeNs"] <= previous["mtimeNs"]):
            raise RuntimeError("PIN_ARTIFACT_NOT_REBUILT: " + name)


def mutation_artifact(source: str) -> str:
    relative = SOURCES[source]
    if relative.startswith(("tests/AgentBroker.Worker.Tests/", "tests/AgentBroker.TestSupport/")):
        return "AgentBroker.Worker.Tests.dll"
    if relative.startswith("src/AgentBroker.Core/"):
        return "AgentBroker.Core.dll"
    if relative.startswith(("tools/AgentBroker.CodexDesktopAdapter/", "tools/AgentBroker.Pins/")):
        return "AgentBroker.CodexDesktopAdapter.dll"
    if relative.startswith("tools/AgentBroker.ClaudeAdapter/"):
        return "AgentBroker.ClaudeAdapter.dll"
    if relative.startswith("tools/AgentBroker.Worker/"):
        return "AgentBroker.Worker.dll"
    raise RuntimeError("PIN_MUTATION_ARTIFACT_UNKNOWN: " + source)
# Worker 196 measured on 22b05e9 (feature/agentbroker-bus base): the folded 2026-10-26 preview put
# peer diagnostics (24) and Claude observation (42) before the --existing-tests-only cut-off.
# Re-measured 2026-10-29 by lane feature/broker-next-160 (N-modules-fixes-01): later lanes had added checks before the
# cut-off without moving these, so every --apply run failed its healthy baseline; both include that lane's two
# malformed-subject checks (Claude observation, Codex observation). Worker 210 after the same lane's seven runtime
# lifecycle checks (N-agentbroker-native-flicker-01). Worker 213 and focused 81 after the review fixes: three more lifecycle
# checks (adapter failure recorded, owner_discovery_rejected per row), and owner_discovery_rejected during owner
# resolution now checked as a skipped row (two checks) instead of a failed pass (three).
# Worker re-measured at 696 in the final 2026-11-08 seven-harness run; the complete Worker inventory was 1901.
# That captured run identifies its product/test hashes. The older fixed 234 blocked a healthy baseline.
# 696 -> 718 (2026-11-09, 1.10.1 client hardening): McpCallClientChecks and HandoffClientChecks run before the cut-off and
# gained 13 named checks (request name, UTF-8 signature, request path: 8 handoff, 5 mcp-call including the in-process name
# check) plus 9 FRAME checks, one per new child-process call (HANDOFF_PROCESS_FRAME x5, MCP_CALL_PROCESS_FRAME x4).
# 717 was measured by diffing healthy existing runs, then +1 for MCP_CALL_REQUEST_NAME_UNICODE_IN_PROCESS.
# This is the harness pin only; the public floors are set once by the final integrated run.
# 718 -> 750 (2026-11-09, 1.10.1 LocalOutputFile v2.1, measured): LocalOutputFileChecks (--local-output-only, 36 checks)
# runs before McpCallClientChecks, so before the cut-off; HandoffClientChecks.OutputPublicationChecks retired its two
# POSTFLUSH checks under each prefix (HANDOFF_OUTPUT_ and MCP_OUTPUT_, 4 in all, RETIRED-REPLACED). 718 - 4 + 36 = 750.
# 750 -> 755 (2026-11-09, LocalOutputFile review round 1, measured): --local-output-only 36 -> 41 (CASE_SENSITIVE_ANCESTOR,
# HANDOFF_CLI_CLEANUP, MCP_CLI_CLEANUP, POST_CREATE_CHAIN, POST_CREATE_CASE), all before the cut-off.
# 755 -> 757 (2026-11-09, post-push audit of 7ad9d901, C lane, measured): --local-output-only 41 -> 43 (PREFLIGHT_PIN,
# MCP_PREFLIGHT_PIN), before the cut-off. Lane J's request-value group adds its own checks on top; re-measure when merged.
# 757 -> 774 (2026-11-09, 1.10.2 integration, measured): McpCallClientChecks gains the request-value group (17: reader,
# 3 ordinary, 6 malformed kinds x boundary + local command, fixture removal), which runs first in that group, before the cut-off.
# 774 -> 780 (2026-11-10, 1.10.3, measured): RequestEnvelopeBoundaryChecksAsync (DEPTH_LIMIT, DEPTH_OVER, BODY_BOUND and one
# WIRE_FRAME check per child process) runs right after the request-value group, before the cut-off.
# 780 -> 784 (2026-11-10, 1.10.3 review round, measured): the NotificationRefused wire mode adds NOTIFICATION_REFUSED and that
# mode's TOKEN_PRIVATE, AUTHENTICATION and WIRE_FRAME checks, before the cut-off.
# 784 -> 788 (2026-11-10, closure of 1.10.3, measured): the body-bound boundary pair (BODY_AT_LIMIT, BODY_OVER_LIMIT and one
# WIRE_FRAME check per child process), before the cut-off.
# 788 -> 801 (2026-11-10, shipping cadence, measured): RuntimeLifecycleChecks gains 13 checks before the cut-off.
# The complete seven-harness run measured Worker 2021 and 3718 total; the existing-suite subset marker was 801.
# 2026-11-12, 1.10.5 G2: Worker 2234, seven-harness total 4057; the same full run reports existing subset 976.
# 2026-11-14, D2 round 2: --existing-tests-only measured 986 (exit 0, 150.638 s), before pinning.
# Evidence: E/lanes/D2/r2/checks/worker-existing-measured-20261114T105100028Z-6f80d159.stdout.log,
# SHA256 53A58005EB6265895347FF5D850EB94BEF0464D81685EECBBAF5DA3ADD616B40; reported to the lead first.
# The +10 comprises seven benchmark diagnostics and three pagination assertions before the cut-off.
# 986 -> 987 (2026-11-28, AgentBroker 1.10.8 lane T, N-bd-w4-coordinator-01): StartupCleanupChecks, which the existing suite
# runs, asserts which startup cleanup failed; --existing-tests-only measured 987 (exit 0, 131 s) on the lane's build.
# 987 -> 988 (same lane, N-bd-int-w3-31): ScratchLifetimeChecks asserts a throwing ToolFixture constructor removes its scratch;
# --existing-tests-only measured 988 (exit 0) on the lane's build.
# The 48 Codex provenance checks and two late-directory checks brought the existing subset to 1038.
# The broker API lane measured 1065. The post-1.15.0 --existing-tests-only run measured 1066.
# The Worker pin rose to 1068 at 77f9d83d and 1070 at 6e3aafcc. F-A85/F-A87
# slot01 on 60d56884 measured 1075 in both baseline and restored --existing-tests-only runs.
# Test-AgentBroker.ps1 checks the full Worker's existing-suite marker against the same pin.
EXISTING_COUNTS = json.loads(Path(__file__).with_name("agentbroker-pin-existing-counts.json").read_text(encoding="utf-8"))
FOCUSED_COUNTS = {"worker": 92, "desktop": 23}  # desktop 15 -> 23: installed-version image-mismatch witnesses and layout controls
FILE_ONLY_FAILURES = {
    "codex-adapter-capability-observation":
        "DesktopAdapterException (owner_capability_mismatch) stops the fixture before its named assertion.",
}
CLAUDE_OTHER_REPORTING_CHECKS = {
    "hash-mismatch": "Claude supported public version with an unverified full image hash is refused with its distinct reason",
    "mixed": "Claude mixed discovery retains its exactly pinned supported session and reports a stale peer in the same pass",
    "recovery": "Claude stale-version diagnostic clears when the same process becomes an exactly verified supported candidate",
    "bounded-snapshot": "Claude discovery diagnostics retain the sorted 128-process scan and an explicit incomplete-census note",
}


@dataclass(frozen=True)
class Witness:
    name: str
    source: str
    family: str
    test_args: tuple[str, ...]
    failure_file: str
    replacements: tuple[tuple[str, str], ...]
    replacement_counts: tuple[int, ...] = ()
    kind: str = "reporting"
    # Existing checks this mutation necessarily breaks, by check text in suite order. Empty for most witnesses.
    allowed_existing_failures: tuple[str, ...] = ()
    failure_check: str | None = None
    # The evidence review marked the rows known to lack an original negative transcript.
    # None means this field makes no claim about that row's original evidence.
    failure_check_provenance: str | None = None


WITNESSES = (
    Witness("scratch-audit-includes-other-process", "scratchowner", "worker", ("--scratch-lifetime-only",), "ScratchLifetimeChecks.cs", ((
        'allocated.Where(Exists)',
        '(Directory.Exists(parent) ? Directory.GetDirectories(parent) : Array.Empty<string>()).Where(Exists)',
    ),), allowed_existing_failures=("SCRATCH_CONCURRENT_OWNER: the audit ignores a live root that another process creates and removes",),
        failure_check="SCRATCH_CONCURRENT_OWNER: the audit ignores a live root that another process creates and removes"),
    Witness("scratch-audit-ignores-owned-root", "scratchowner", "worker", ("--scratch-lifetime-only",), "ScratchLifetimeChecks.cs", ((
        'Root = AllocatePath(prefix);',
        'Root = Path.Combine(parent, prefix + "-" + Guid.NewGuid().ToString("N"));',
    ),), allowed_existing_failures=("SCRATCH_AUDIT_FIRES: a newly leaked invocation root fails the actual cleanup audit",),
        failure_check="SCRATCH_AUDIT_FIRES: a newly leaked invocation root fails the actual cleanup audit"),
    Witness("scratch-audit-unregistered-manual-root", "scratchfixture", "worker", ("--scratch-lifetime-only",), "ScratchLifetimeChecks.cs", ((
        'string manual = OwnedScratch.AllocatePath("manual-cleanup");',
        'string manual = Path.Combine(AppContext.BaseDirectory, "scratch", "manual-cleanup-" + Guid.NewGuid().ToString("N"));',
    ),), allowed_existing_failures=("SCRATCH_MANUAL_ROOT: fixtures with their own cleanup remain covered by the audit",),
        failure_check="SCRATCH_MANUAL_ROOT: fixtures with their own cleanup remain covered by the audit"),
    # Re-pointed by lane feature/claude-update-tolerant: both pin refusals now report through ClaudeNativeProvider.Unpinned,
    # one line for the two codes (same intent: the specific compatibility diagnostic is gone).
    # The deleted diagnostic is also asserted by two EXISTING checks (ClaudeObservationChecks.SignedObservationAsync,
    # which runs before the --existing-tests-only cut-off), so the existing run while mutated cannot pass (Codex review
    # 2026-11-02, P2). Named here in suite order. The C# suite throws at its first failed check, so that run must report
    # exactly the first and never reaches the second; both must pass by name in every healthy run, the restored one too.
    Witness("claude-reporting", "claude", "worker", (), "ClaudePinDiagnosticChecks.cs", (
        ("            else diagnostics?.Insert(reportAt, CompatibilityDiagnostic(pinRefusal, version));\n", ""),
    ), allowed_existing_failures=(
        "Claude observation: unsupported native delivery stays diagnosed even when observation succeeds",
        "Claude observation: signed same-version image mismatch never becomes an exact delivery profile",
    ), failure_check="Claude stale public version is refused with its specific compatibility diagnostic"),
    Witness("codex-error-code-reporting", "codex", "worker", ("--codex-pin-diagnostics-only",), "CodexPinDiagnosticChecks.cs", ((
        """        catch (DesktopAdapterException error)
        {
            bindings.Clear();
            publishedBindings = new Dictionary<SessionAddress, BindingObservation>();
            throw new AdapterDiscoveryException(DescribeDiscoveryFailure(error), error);
        }""",
        '        catch (DesktopAdapterException error) { bindings.Clear(); '
        'publishedBindings = new Dictionary<SessionAddress, BindingObservation>(); '
        'throw new AdapterDiscoveryException(new("native_discovery_failed", "Native Codex directory is unavailable."), error); }',
    ),), failure_check="Codex unsupported_desktop_version survives the real adapter catch during directory observation"),
    # The same mutant also breaks the EXISTING check CODEX_SLOW_ROW_LAST (RuntimeLifecycleChecks, before the cut-off), whose
    # expected order the 1.10.0 delta rewrote to [T2,T0,T1]; without naming it, every default --apply aborted at this witness
    # and never reached the wait witnesses below (post-push audit of e398eba2, 2026-11-09). Its label embeds Ids(second),
    # which is "0,2" both healthy and mutated: the mutant changes the order, not which conversations renew.
    Witness("codex-discovery-unreached-starved", "codex", "worker", ("--codex-discovery-fairness-only",), "CodexDiscoveryFairnessChecks.cs", ((
        ".ThenBy(r => orderIndex.GetValueOrDefault(r.ConversationId, int.MaxValue)).ToArray();",
        ".ThenBy(r => orderIndex.GetValueOrDefault(r.ConversationId, int.MaxValue) * 0).ToArray();",
    ),), allowed_existing_failures=(
        "CODEX_SLOW_ROW_LAST: the unreached healthy conversation goes first and the slow conversation last, so every other one is renewed (0,2)",
    ), failure_check="CODEX_FAIR_BUDGET_TAIL_REACHED: a successful prefix cannot consume every later pass while a valid unreached tail is never attempted"),
    Witness("codex-profile-reporting", "provider", "worker", ("--codex-provider-diagnostics-only",), "CodexProviderDiagnosticChecks.cs", (
        ('                diagnostics.Add(profilePinDiagnostic);', "                _ = error;"),
        ('                diagnostics.Add(new("vscode_profile_unavailable",\n'
         '                    $"Codex VS Code compatibility verification could not complete; verified extension {VsCodeCompatibilityProfile.VerifiedVersions}."));', ""),
    ),
        failure_check="CodexProviderDiagnosticChecks.cs: unsupported_running_vscode_profile reports its exact reason and only already-known version metadata"),
    Witness("desktop-package-version-reporting", "desktop", "desktop", ("--pin-diagnostics-only",), "CodexPinMetadataChecks.cs", (
        ('throw new DesktopAdapterException("unsupported_desktop_version", InstalledApplicationVersion(image));',
         'throw new DesktopAdapterException("unsupported_desktop_version");'),
        ('throw new DesktopAdapterException("desktop_image_mismatch", profile.ApplicationVersion);',
         'throw new DesktopAdapterException("desktop_image_mismatch");'),
    ),
        failure_check="Rejected desktop package reports its installed version before any image or hash read"),
    Witness("vscode-router-version-reporting", "router", "desktop", ("--pin-diagnostics-only",), "CodexPinMetadataChecks.cs", ((
        'throw new DesktopAdapterException("unsupported_vscode_router", version);',
        'throw new DesktopAdapterException("unsupported_vscode_router");',
    ),),
        failure_check="Rejected VS Code router retains the version already observed by its existing metadata check"),
    # Both re-pointed by lane feature/broker-next-160 (N-agentbroker-native-flicker-01): the pass moved into one loop per
    # adapter (BrokerRuntime.DiscoverLoopAsync), four spaces shallower; same bytes otherwise, same intent.
    Witness("runtime-completed-pass-reporting", "runtime", "worker", ("--runtime-pin-diagnostics-only",), "AdapterDiagnosticChecks.cs", ((
        # Re-pointed by lane broker-163 (notes are kept apart from errors): the same completed-pass error reporting.
        """                var diagnostics = reported.Where(item => !item.Note).Select(item => item.ToStatusText()).Distinct().ToArray();
                if (diagnostics.Length == 0) adapterErrors.TryRemove(adapter.Id, out _);
                else adapterErrors[adapter.Id] = string.Join("; ", diagnostics);""",
        "                adapterErrors.TryRemove(adapter.Id, out _);",
    ),), failure_check="AdapterDiagnosticChecks.cs: WAIT_COMPLETED_DISCOVERY_ERROR: the completed discovery pass did not publish its adapter error"),
    Witness("runtime-specific-exception-reporting", "runtime", "worker", ("--codex-pin-diagnostics-only",), "CodexPinDiagnosticChecks.cs", ((
        """                adapterErrors[adapter.Id] = e is AdapterDiscoveryException diagnostic ? diagnostic.Diagnostic.ToStatusText()
                    : e is BrokerException b ? b.Code : "adapter_unavailable";""",
        '                adapterErrors[adapter.Id] = e is BrokerException b ? b.Code : "adapter_unavailable";',
    ),),
        failure_check="Real broker runtime exposes the Codex pin rejection with its specific code and installed and verified versions"),
    Witness("deferred-claim-atomicity", "claims", "worker", ("--deferred-claim-only",), "DeferredClaimChecks.cs",
            (("        lock (gate)", "        _ = gate;"),), replacement_counts=(3,), kind="concurrency",
        failure_check="DeferredClaimChecks.cs: returning a busy claim cannot overtake a previously captured selection snapshot"),
    # ---- lane feature/agentbroker-bus ----
    Witness("bus-mailbox-addressable-live", "store", "worker", ("--mailbox-only",), "MailboxChecks.cs", ((
        "sessions.TryGetValue(address, out var s) && (Live(s) || Retained(s));",
        "sessions.TryGetValue(address, out var s) && Live(s);",
    ),),
        failure_check="a lapsed mailbox accepts a send from a lapsed sender and only the sender regains presence",
        failure_check_provenance="source_review"),
    Witness("bus-away-leaks-peer-directory", "store", "worker", ("--mailbox-only",), "MailboxChecks.cs", ((
        "if (forPeer) return sessions.Values.Where(s => s.LeaseUntil > now && !s.IsPrivate).ToArray();",
        "if (forPeer) return sessions.Values.Where(s => !s.IsPrivate)"
        ".Select(s => s.LeaseUntil > now ? s : s with { Activity = SessionActivity.Away }).ToArray();",
    ),),
        failure_check="Away never appears in the peer directory",
        failure_check_provenance="source_review"),
    Witness("bus-signal-never-completed", "store", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", ((
        "Interlocked.Exchange(ref changeSignal, NewSignal()).TrySetResult();",
        "Interlocked.Exchange(ref changeSignal, NewSignal());",
    ),), failure_check="wait_for_messages returns within two seconds of an arrival"),
    Witness("bus-send-compares-createdat", "store", "worker", ("--send-only",), "SendToolChecks.cs", ((
        "return Accept(sent, authenticatedBroker, assessment);",
        "return Accept(sent with { CreatedAt = Now }, authenticatedBroker, assessment);",
    ),), failure_check="a send retry with the same fields returns the identical receipt with the original CreatedAt"),
    # An inbox with held history must still yield its next eligible message. The control withholds the entire result.
    Witness("bus-wait-returns-acknowledged", "store", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", ((
        "return state.Messages.Where(r => r.Message.Recipient == recipient && r.Status == MessageStatus.Accepted &&",
        "if (state.Messages.Any(r => r.Message.Recipient == recipient && r.Status == MessageStatus.Held)) return [];\n"
        "            return state.Messages.Where(r => r.Message.Recipient == recipient && r.Status == MessageStatus.Accepted &&",
    ),), failure_check="wait_for_messages skips a Held receipt and returns the next Accepted message in the same inbox"),
    # Re-pointed by lane feature/agentbroker-wait-classes (2026-11-08): the slot key is now (session, class); same intent.
    Witness("bus-wait-per-session-unbounded", "runtime", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", ((
        'if (!waits.TryAdd(slot, 0)) throw new BrokerException("wait_in_progress", "This session already has an active wait of this class.");',
        "waits.TryAdd(slot, 0);",
    ),), failure_check="a second concurrent wait for one session is refused as wait_in_progress"),
    # ---- lane feature/agentbroker-wait-classes (AgentBroker next campaign, 2026-11-08) ----
    # Each mutant breaks one rule of the two wait classes or the listening count; failure_check names the one check it
    # must fail first. These checks remain after the --existing-tests-only cut-off; the recorded 1.10.4 pin was 801
    # (EXISTING_COUNTS above, with each step from 696).
    Witness("wait-class-receipt-joins-incoming", "tools", "worker", ("--receipt-wait-only",), "ReceiptWaitChecks.cs", ((
        "var answered = await WaitAsync(original.Sender, WaitClass.Receipt, timeoutSeconds, () =>",
        "var answered = await WaitAsync(original.Sender, WaitClass.Incoming, timeoutSeconds, () =>",
    ),), failure_check="RECEIPT_WAIT_BESIDE_INCOMING: a receipt wait runs beside the same sender's wait_for_messages"),
    Witness("wait-class-reply-leaves-incoming", "tools", "worker", ("--receipt-wait-only",), "ReceiptWaitChecks.cs", ((
        "return WaitAsync(sender, WaitClass.Incoming, timeoutSeconds, () => runtime.Store.Messages(sender)",
        "return WaitAsync(sender, WaitClass.Receipt, timeoutSeconds, () => runtime.Store.Messages(sender)",
    ),), failure_check="REPLY_WAIT_SHARES_INCOMING: a reply wait beside the same sender's wait_for_messages is wait_in_progress"),
    Witness("wait-listening-count-as-set", "store", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", ((
        """            if (count > 1) listening[address] = count - 1;
            else listening.Remove(address);""",
        "            listening.Remove(address);",
    ),), failure_check="LISTENING_REFCOUNT: the mailbox stays Idle while its incoming wait continues after its receipt wait ends"),
    Witness("wait-listening-before-admission", "runtime", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", (
        ("""        var slot = (session, waitClass);
""", """        var slot = (session, waitClass);
        store.EnterListening(session);
"""),
        ("""        store.EnterListening(session);
        return new WaitSlot(this, slot);""", "        return new WaitSlot(this, slot);"),
    ), failure_check="WAIT_REFUSED_IN_PROGRESS_NO_LEAK: after the first wait ends, the refused one has left nothing listening"),
    Witness("wait-refusal-clears-listening", "runtime", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", ((
        'if (!waits.TryAdd(slot, 0)) throw new BrokerException("wait_in_progress", "This session already has an active wait of this class.");',
        'if (!waits.TryAdd(slot, 0)) { store.LeaveListening(session); '
        'throw new BrokerException("wait_in_progress", "This session already has an active wait of this class."); }',
    ),), failure_check="WAIT_REFUSED_IN_PROGRESS_KEEPS_FIRST: a refused second wait leaves the first wait's mailbox Idle"),
    Witness("wait-capacity-ignores-receipt", "runtime", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", ((
        "        if (Interlocked.Increment(ref activeWaits) > MaximumConcurrentWaits)",
        "        if (waitClass == WaitClass.Incoming && Interlocked.Increment(ref activeWaits) > MaximumConcurrentWaits)",
    ),), failure_check="WAIT_CAPACITY_COUNTS_RECEIPT: sixteen receipt waits fill the capacity an incoming wait is then refused by"),
    # Lifecycle port atop the two-class lane. Root runs these serially in its reserved host build window.
    Witness("wait-request-context-shared", "toolfixture", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "var context = new DefaultHttpContext();", "var context = Context;",
    ),), failure_check="WAIT_REQUEST_SCOPES_DISTINCT: requests own distinct contexts and metadata dictionaries and copy only transport identity"),
    Witness("wait-request-accessor-ambient", "toolfixture", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "return (context, new BrokerTools(Runtime, new FixedHttpContextAccessor { HttpContext = context }));",
        "return (context, new BrokerTools(Runtime, new HttpContextAccessor { HttpContext = context }));",
    ),), failure_check="WAIT_REQUEST_SCOPES_IDENTITY: changing one request's identity cannot change another request's caller or ambient holder"),
    Witness("wait-lifecycle-stop-omitted", "runtime", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "try { StopWaits(); }", "try { _ = waits; }",
    ),), failure_check="WAIT_LIFECYCLE_SHUTDOWN: runtime disposal ends both tool waits with broker_stopping and clears listening"),
    Witness("wait-lifecycle-stop-unlinked", "tools", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runtime.WaitStopping)",
        "CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)",
    ),), failure_check="WAIT_LIFECYCLE_SHUTDOWN: runtime disposal ends both tool waits with broker_stopping and clears listening"),
    Witness("wait-lifecycle-quiet-disconnect", "store", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "if (removed) SignalChange();", "_ = removed;",
    ),), failure_check="WAIT_LIFECYCLE_DISCONNECT: quiet address loss promptly releases both twenty-second waits"),
    Witness("wait-lifecycle-release-unlocked", "runtime", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "lock (owner.waitGate)", "if (true)",
    ),), failure_check="WAIT_LIFECYCLE_RELEASE_SERIALIZED: a release blocked at its listening decrement holds the admission gate"),
    Witness("wait-lifecycle-release-repeated", "runtime", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "if (Interlocked.Exchange(ref released, 1) != 0) return;", "_ = Interlocked.Exchange(ref released, 1);",
    ),), failure_check="WAIT_LIFECYCLE_IDEMPOTENT_RELEASE: disposing an old slot again cannot remove its replacement"),
    Witness("wait-lifecycle-admission-reopened", "runtime", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        'if (waitsClosed) throw new BrokerException("broker_stopping", "Broker waits are stopping.");',
        'if (waitsClosed && activeWaits > MaximumConcurrentWaits) throw new BrokerException("broker_stopping", "Broker waits are stopping.");',
    ),), failure_check="WAIT_LIFECYCLE_SHUTDOWN_FINAL: admission itself refuses broker_stopping before later tools can link a cached cancelled token"),
    Witness("wait-lifecycle-stop-release-omitted", "runtime", "worker", ("--wait-lifecycle-registry-only",), "WaitLifecycleChecks.cs", ((
        "foreach (var slot in waits.Keys) store.LeaveListening(slot.Session);", "_ = waits.Keys;",
    ),), failure_check="WAIT_LIFECYCLE_REGISTRY_DISPOSE: runtime disposal itself releases direct slots before callers dispose their handles"),
    Witness("wait-lifecycle-pending-polls", "tools", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "long sleep = wakeWithin?.Invoke() is TimeSpan wake ? Math.Min(remaining, Math.Max(1, (long)Math.Ceiling(wake.TotalMilliseconds))) : remaining;",
        "long sleep = wakeWithin?.Invoke() is TimeSpan wake ? Math.Min(remaining, Math.Max(1, (long)Math.Ceiling(wake.TotalMilliseconds))) : remaining;\n                sleep = Math.Min(sleep, 3000);",
    ),), failure_check="WAIT_LIFECYCLE_QUIET_NO_POLL: a complete quiet four-second wait reads pending exactly twice and releases both bounded maps"),
    Witness("wait-lifecycle-address-deadline-omitted", "tools", "worker", ("--wait-lifecycle-core-only",), "WaitLifecycleChecks.cs", ((
        "var unavailableIn = runtime.Store.TimeUntilAddressUnavailable(session);", "var unavailableIn = TimeSpan.FromDays(1);",
    ),), failure_check="WAIT_LIFECYCLE_ADDRESS_DEADLINE: a quiet exact native lease boundary ends its wait without periodic pending scans or another mutation"),
    Witness("wait-host-stop-registration-omitted", "workerapp", "worker", ("--wait-host-stop-only",), "WaitHostShutdownChecks.cs", ((
        "waitStopping = application.Lifetime.ApplicationStopping.Register(static state => ((BrokerRuntime)state!).StopWaits(), runtime);",
        "waitStopping = default;",
    ),), failure_check="WAIT_HOST_STOP_BEFORE_DRAIN: the actual lifetime exits below four seconds and the draining HTTP client receives broker_stopping"),
    Witness("wait-host-stopping-code-omitted", "recoveryguidance", "worker", ("--wait-host-stop-only",), "WaitHostShutdownChecks.cs", ((
        '"broker_stopping" => new(code, "list_sessions",', '"never_broker_stopping" => new(code, "list_sessions",',
    ),), failure_check="WAIT_HOST_STOP_BEFORE_DRAIN: the actual lifetime exits below four seconds and the draining HTTP client receives broker_stopping"),
    Witness("receipt-deadline-wake-omitted", "tools", "worker", ("--receipt-wait-only",), "ReceiptWaitChecks.cs", ((
        "long sleep = wakeWithin?.Invoke() is TimeSpan wake ? Math.Min(remaining, Math.Max(1, (long)Math.Ceiling(wake.TotalMilliseconds))) : remaining;",
        "long sleep = remaining;",
    ),), failure_check="RECEIPT_WAKES_AT_DEADLINE: a waiting wait_for_receipt wakes at the message's own deadline"),
    # Post-push audit of 7ad9d901 (C6): a wait_for_receipt that is REFUSED must reach the deadline fixture's named WITNESS
    # check, not abort the group with an unlabelled McpException. Only the two deadline fixtures use timeoutSeconds 10,
    # so the refusal reaches exactly them; RECEIPT_WAKES_AT_DEADLINE's fixture runs first.
    Witness("receipt-deadline-wait-refused", "tools", "worker", ("--receipt-wait-only",), "ReceiptWaitChecks.cs", ((
        "        RequireLocal();\n        // Wake at the message's own deadline too",
        "        RequireLocal();\n        if (timeoutSeconds == 10) throw new McpException(\"wait_in_progress\");\n        // Wake at the message's own deadline too",
    ),), failure_check="WITNESS RECEIPT_WAKES_AT_DEADLINE: the wait was admitted on an Accepted receipt before its deadline clock started"),
    Witness("receipt-deadline-reread-omitted", "tools", "worker", ("--receipt-wait-only",), "ReceiptWaitChecks.cs", ((
        "if (!rereadAfterDeadline) return null;", "if (!rereadAfterDeadline || original.ExpiresAt <= runtime.StoreNow) return null;",
    ),), failure_check="RECEIPT_WAKE_STRADDLE: a deadline passing between the reread and the wake calculation ends the wait at once"),
    Witness("receipt-expiry-signal-omitted", "store", "worker", ("--receipt-wait-only",), "ReceiptWaitChecks.cs", ((
        "// Continuations run asynchronously, so completing under gate never runs a waiter here.\n            SignalChange();",
        "// Continuations run asynchronously, so completing under gate never runs a waiter here.\n            if (!state.Messages.Any(receipt => receipt.Status == MessageStatus.Expired)) SignalChange();",
    ),), failure_check="RECEIPT_WAIT_EXPIRED: an expiry during the wait ends it with Expired"),
    # ---- 1.10.1 client hardening (post-push audit of e398eba2, 2026-11-09) ----
    # McpCallClientChecks and HandoffClientChecks run before the --existing-tests-only cut-off, so each mutant also stops
    # the existing suite at the same new check, named in allowed_existing_failures.
    Witness("handoff-name-guard-omitted", "handoffpacket", "worker", ("--handoff-client-only",), "HandoffClientChecks.cs", ((
        "            try { name = property.Name; }\n            catch (InvalidOperationException) { throw Invalid(); }",
        "            name = property.Name;",
    ),), allowed_existing_failures=("HANDOFF_STRICT_NAME-SURROGATE: malformed metadata is refused",),
        failure_check="HANDOFF_STRICT_NAME-SURROGATE: malformed metadata is refused"),
    Witness("mcpcall-name-guard-omitted", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'catch (InvalidOperationException) { throw new InvalidDataException("invalid_request"); }',
        "catch (InvalidOperationException) { throw; }",
    # The child process would crash first at its generic one-JSON-line FRAME check, so the in-process check names the defect.
    ),), allowed_existing_failures=("MCP_CALL_REQUEST_NAME_UNICODE_IN_PROCESS: a lone surrogate in a request property name returns invalid_request instead of escaping",),
        failure_check="MCP_CALL_REQUEST_NAME_UNICODE_IN_PROCESS: a lone surrogate in a request property name returns invalid_request instead of escaping"),
    # 1.10.2 (post-push audit of 7ad9d901, C1/J): request STRING VALUES are decoded inside the bounded walk. Removing that
    # decode lets the first malformed value through the local reader.
    Witness("mcpcall-value-decode-omitted", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        "                    try { _ = element.GetString(); }\n                    catch (InvalidOperationException error) { throw new InvalidDataException(\"invalid_request\", error); }",
        "                    _ = element;",
    ),), allowed_existing_failures=("MCP_CALL_REQUEST_VALUE_BOUNDARY_TOOL_HIGH: malformed text is refused by the actual local reader",),
        failure_check="MCP_CALL_REQUEST_VALUE_BOUNDARY_TOOL_HIGH: malformed text is refused by the actual local reader"),
    # J3: a catch narrowed to the surrogate case (no inner exception) still refuses escaped surrogates, but raw invalid
    # UTF-8, which System.Text.Json reports with an inner DecoderFallbackException, escapes the reader.
    Witness("mcpcall-value-catch-narrowed", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        "catch (InvalidOperationException error) { throw new InvalidDataException(\"invalid_request\", error); }",
        "catch (InvalidOperationException error) when (error.InnerException is null) { throw new InvalidDataException(\"invalid_request\", error); }",
    ),), allowed_existing_failures=("MCP_CALL_REQUEST_VALUE_BOUNDARY_TOOL_RAW: malformed text is refused by the actual local reader",),
        failure_check="MCP_CALL_REQUEST_VALUE_BOUNDARY_TOOL_RAW: malformed text is refused by the actual local reader"),
    Witness("handoff-signature-bypassed", "handoffprepare", "worker", ("--handoff-client-only",), "HandoffClientChecks.cs", ((
        "HandoffPacket.Parse(McpStdioBridge.WithoutUtf8Signature(bytes).ToArray())", "HandoffPacket.Parse(bytes)",
    ),), allowed_existing_failures=("HANDOFF_PROCESS_UTF8_SIGNATURE: a request file that starts with one UTF-8 signature is prepared normally",),
        failure_check="HANDOFF_PROCESS_UTF8_SIGNATURE: a request file that starts with one UTF-8 signature is prepared normally"),
    Witness("mcpcall-signature-bypassed", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        "JsonDocument.Parse(McpStdioBridge.WithoutUtf8Signature(bytes), new JsonDocumentOptions { MaxDepth = MaximumRequestDepth })",
        "JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = MaximumRequestDepth })",
    ),), allowed_existing_failures=("MCP_CALL_REQUEST_UTF8_SIGNATURE: a request file with one leading UTF-8 signature is parsed and dispatched",),
        failure_check="MCP_CALL_REQUEST_UTF8_SIGNATURE: a request file with one leading UTF-8 signature is parsed and dispatched"),
    Witness("signature-dropped-repeatedly", "stdiobridge", "worker", ("--handoff-client-only",), "HandoffClientChecks.cs", ((
        "? bytes.AsMemory(3) : bytes;",
        "? (bytes.AsSpan(3).StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes.AsMemory(6) : bytes.AsMemory(3)) : bytes;",
    ),), allowed_existing_failures=("HANDOFF_PROCESS_UTF8_SIGNATURE_ONCE: only one leading signature is dropped; a second remains invalid JSON",),
        failure_check="HANDOFF_PROCESS_UTF8_SIGNATURE_ONCE: only one leading signature is dropped; a second remains invalid JSON"),
    Witness("handoff-request-extension-omitted", "handoffprepare", "worker", ("--handoff-client-only",), "HandoffClientChecks.cs", ((
        '!Path.GetExtension(request).Equals(".json", StringComparison.OrdinalIgnoreCase) ||', "false ||",
    ),), allowed_existing_failures=("HANDOFF_PROCESS_REQUEST_EXTENSION: a request file without the .json extension is refused before it is read",),
        failure_check="HANDOFF_PROCESS_REQUEST_EXTENSION: a request file without the .json extension is refused before it is read"),
    Witness("handoff-request-reparse-omitted", "handoffprepare", "worker", ("--handoff-client-only",), "HandoffClientChecks.cs", ((
        'if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("invalid_handoff");',
        "_ = component;",
    ),), allowed_existing_failures=("HANDOFF_PROCESS_REQUEST_REPARSE: a request read through a junction is refused",),
        failure_check="HANDOFF_PROCESS_REQUEST_REPARSE: a request read through a junction is refused"),
    Witness("mcpcall-request-extension-omitted", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        ' || !Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))', ")",
    ),), allowed_existing_failures=("MCP_CALL_REQUEST_EXTENSION: a request file without the .json extension is refused before dispatch",),
        failure_check="MCP_CALL_REQUEST_EXTENSION: a request file without the .json extension is refused before dispatch"),
    Witness("mcpcall-request-reparse-omitted", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("invalid_request");',
        "_ = component;",
    ),), allowed_existing_failures=("MCP_CALL_REQUEST_REPARSE: a request read through a junction is refused before dispatch",),
        failure_check="MCP_CALL_REQUEST_REPARSE: a request read through a junction is refused before dispatch"),
    # 1.10.3 (N-broker-next-request-depth-01): the query is encoded and bounded before connecting. Each witness breaks one
    # invariant: the outbound depth allowance, the encoded body bound, and preparation before the request counts as validated.
    Witness("mcpcall-envelope-allowance-removed", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        "MaxDepth = MaximumRequestDepth + 1 }", "MaxDepth = MaximumRequestDepth }",
    ),), allowed_existing_failures=("MCP_CALL_ENVELOPE_DEPTH_LIMIT: a request at the parser's depth limit travels in the actual envelope and is confirmed",),
        failure_check="MCP_CALL_ENVELOPE_DEPTH_LIMIT: a request at the parser's depth limit travels in the actual envelope and is confirmed"),
    Witness("mcpcall-envelope-bound-removed", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'if (query.Length > WorkerApplication.MaximumRequestBodyBytes) throw new InvalidDataException("invalid_request");',
        "_ = query;",
    # Closure of 1.10.3: the one-byte-over check (MCP_CALL_ENVELOPE_BODY_OVER_LIMIT) runs before BODY_BOUND and is the first to
    # see a missing bound, because the oversized body then reaches the peer, which refuses it.
    ),), allowed_existing_failures=("MCP_CALL_ENVELOPE_BODY_OVER_LIMIT: one byte over the worker's body limit is refused before any request reaches the peer",),
        failure_check="MCP_CALL_ENVELOPE_BODY_OVER_LIMIT: one byte over the worker's body limit is refused before any request reaches the peer"),
    # Preparing the query after the request counts as validated turns the local encoded-size refusal into transport_error
    # (exit 69). DEPTH_OVER cannot see this: a depth-33 request is refused earlier, by the request parser itself.
    Witness("mcpcall-envelope-prepared-late", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'string prefix = "agentbroker-call-" + Guid.NewGuid().ToString("N");',
        'requestValidated = true; string prefix = "agentbroker-call-" + Guid.NewGuid().ToString("N");',
    # Closure of 1.10.3: the one-byte-over check runs before BODY_BOUND and is the first to see the late refusal (exit 69).
    ),), allowed_existing_failures=("MCP_CALL_ENVELOPE_BODY_OVER_LIMIT: one byte over the worker's body limit is refused before any request reaches the peer",),
        failure_check="MCP_CALL_ENVELOPE_BODY_OVER_LIMIT: one byte over the worker's body limit is refused before any request reaches the peer"),
    # The query is encoded and bounded before the client asks for its broker connection: a client that connects first reports
    # an oversized request, run against a data directory with no broker, as transport_error (final review of 1.10.3).
    Witness("mcpcall-envelope-connect-first", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'string prefix = "agentbroker-call-" + Guid.NewGuid().ToString("N");',
        '_ = await McpStdioBridge.GetConnectionAsync(options.DataDirectory, deadline.Token); '
        'string prefix = "agentbroker-call-" + Guid.NewGuid().ToString("N");',
    ),), allowed_existing_failures=("MCP_CALL_ENVELOPE_BODY_BOUND: a request whose encoded envelope exceeds the worker's body limit is refused before connecting",),
        failure_check="MCP_CALL_ENVELOPE_BODY_BOUND: a request whose encoded envelope exceeds the worker's body limit is refused before connecting"),
    # The admitted side of the body bound (closure of 1.10.3): a bound halved, made inclusive or loosened by one byte moves the
    # exact 128 KiB boundary, so the at-limit or the one-over check names it.
    Witness("mcpcall-envelope-bound-halved", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'if (query.Length > WorkerApplication.MaximumRequestBodyBytes) throw new InvalidDataException("invalid_request");',
        'if (query.Length > WorkerApplication.MaximumRequestBodyBytes / 2) throw new InvalidDataException("invalid_request");',
    ),), allowed_existing_failures=("MCP_CALL_ENVELOPE_BODY_AT_LIMIT: a request whose encoded query is exactly the worker's body limit is sent whole and confirmed",),
        failure_check="MCP_CALL_ENVELOPE_BODY_AT_LIMIT: a request whose encoded query is exactly the worker's body limit is sent whole and confirmed"),
    Witness("mcpcall-envelope-bound-inclusive", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'if (query.Length > WorkerApplication.MaximumRequestBodyBytes) throw new InvalidDataException("invalid_request");',
        'if (query.Length >= WorkerApplication.MaximumRequestBodyBytes) throw new InvalidDataException("invalid_request");',
    ),), allowed_existing_failures=("MCP_CALL_ENVELOPE_BODY_AT_LIMIT: a request whose encoded query is exactly the worker's body limit is sent whole and confirmed",),
        failure_check="MCP_CALL_ENVELOPE_BODY_AT_LIMIT: a request whose encoded query is exactly the worker's body limit is sent whole and confirmed"),
    Witness("mcpcall-envelope-bound-loose", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'if (query.Length > WorkerApplication.MaximumRequestBodyBytes) throw new InvalidDataException("invalid_request");',
        'if (query.Length > WorkerApplication.MaximumRequestBodyBytes + 1) throw new InvalidDataException("invalid_request");',
    ),), allowed_existing_failures=("MCP_CALL_ENVELOPE_BODY_OVER_LIMIT: one byte over the worker's body limit is refused before any request reaches the peer",),
        failure_check="MCP_CALL_ENVELOPE_BODY_OVER_LIMIT: one byte over the worker's body limit is refused before any request reaches the peer"),
    # The initialized notification never marks the tool as dispatched: marking it would report a refused notification,
    # sent before any tool call, as dispatchState unknown (review of the 1.10.3 candidate).
    Witness("mcpcall-notification-marks-dispatch", "mcpcall", "worker", ("--mcp-call-client-only",), "McpCallClientChecks.cs", ((
        'await ExchangeAsync(Body("notifications/initialized", new { }, null), null, dispatchesTool: false);',
        'await ExchangeAsync(Body("notifications/initialized", new { }, null), null, dispatchesTool: true);',
    ),), allowed_existing_failures=("MCP_CALL_PROCESS_NOTIFICATION_REFUSED: a refused initialized notification exits twelve, not_dispatched, before the tool call",),
        failure_check="MCP_CALL_PROCESS_NOTIFICATION_REFUSED: a refused initialized notification exits twelve, not_dispatched, before the tool call"),
    Witness("bus-instructions-removed", "workerapp", "worker", ("--instructions-only",), "InstructionsChecks.cs", ((
        "                server.ServerInstructions = BrokerInstructions.Text;\n",
        "",
    ),), allowed_existing_failures=("MCP_CALL_LIVE_DISCOVERY: actual authenticated worker serves decoded tool schemas",),
        failure_check="the instructions card is in the initialize result over HTTP"),
    Witness("bus-polling-retained-renewal", "store", "worker", ("--polling-lease-only",), "PollingLeaseChecks.cs", ((
        'session.Adapter != "mcp" || !Addressable(address))',
        'session.Adapter != "mcp" || !Live(address))',
    ),),
        failure_check="PRESENCE_CADENCE_180: a mailbox renewed every 180 s is peer-visible for exactly 60 of each 180 s and accepts a paired peer's send while it is not listed",
        failure_check_provenance="source_review"),
    # AgentBroker 1.10.5 marathon, lane T (A4, N-broker-mailbox-presence-cadence-01): the renewed presence lease made three
    # minutes long. PRESENCE_CADENCE_180 runs first in PollingLeaseChecks, so it is the one failure; --polling-lease-only is
    # 44 healthy assertions with it (43 before). No harness pins that group's count.
    Witness("presence-cadence-lease-lengthened", "store", "worker", ("--polling-lease-only",), "PollingLeaseChecks.cs", ((
        "            var until = now.AddMinutes(1);",
        "            var until = now.AddMinutes(3);",
    ),), failure_check="PRESENCE_CADENCE_180: a mailbox renewed every 180 s is peer-visible for exactly 60 of each 180 s and accepts a paired peer's send while it is not listed"),
    # Lane T round 2 (T2-11): the lease SHORTENED to 51 s, which the old 10-second grid could not tell from 60 s. Only the
    # one-second samples with the +59 s / +60 s boundary see it.
    Witness("presence-cadence-lease-shortened", "store", "worker", ("--polling-lease-only",), "PollingLeaseChecks.cs", ((
        "            var until = now.AddMinutes(1);",
        "            var until = now.AddSeconds(51);",
    ),), failure_check="PRESENCE_CADENCE_180: a mailbox renewed every 180 s is peer-visible for exactly 60 of each 180 s and accepts a paired peer's send while it is not listed"),
    Witness("bus-native-retained", "store", "worker", ("--polling-lease-only",), "PollingLeaseChecks.cs", (
        ('            if (session.Adapter == "mcp") mailboxActivity[session.Address] = Now;\n'
         '            else mailboxActivity.Remove(session.Address);',
         "            mailboxActivity[session.Address] = Now;"),
        ('private bool Retained(BrokerSession s) => s.Adapter == "mcp" && s.Activity',
         "private bool Retained(BrokerSession s) => s.Activity"),
    ),
        failure_check="a lapsed native lease and a lapsed disconnected inbox are gone rather than retained as mailboxes",
        failure_check_provenance="source_review"),
    # ---- lane feature/agentbroker-backlog-a ----
    # Inbox attribution (N-agentbroker-client-onboarding-01) and the LAN network profile (N-agentbroker-lan-profile-01).
    # The new checks run after the --existing-tests-only cut-off, so the existing pin stays 196.
    Witness("backlog-a-attribution-any-family", "tracker", "worker", ("--inbox-attribution-only",), "OnboardingChecks.cs", ((
        "        if (family is not (McpClientFamily.Claude or McpClientFamily.Codex) || incarnation == Guid.Empty ||",
        "        if (incarnation == Guid.Empty ||",
    ),),
        failure_check="inbox attribution: a stateless registration without its own client identity is never attributed, even right after a Claude initialize",
        failure_check_provenance="source_review"),
    Witness("backlog-a-attribution-outlives-directory", "localcontrol", "worker", ("--inbox-attribution-only",), "OnboardingChecks.cs", ((
        "        var attributed = mcp.Inboxes?.Where(inbox => listed.Contains((inbox.SessionId, inbox.Incarnation))).ToArray();",
        "        var attributed = mcp.Inboxes; _ = listed;",
    ),),
        failure_check="inbox attribution: an inbox gone from the directory drops out of the snapshot's attributions",
        failure_check_provenance="source_review"),
    Witness("backlog-a-lan-any-adapter", "lanprofile", "worker", ("--lan-profile-only",), "OnboardingChecks.cs", ((
        "        var categories = connections.Where(item => item.AdapterId == carrier[0]).Select(item => item.Category).ToArray();",
        "        var categories = connections.Select(item => item.Category).ToArray();",
    ),),
        failure_check="lan profile: a missing interface, an unmatched adapter and an unknown category are reported as such, never as Private"),
    Witness("backlog-a-lan-least-restrictive", "lanprofile", "worker", ("--lan-profile-only",), "OnboardingChecks.cs", ((
        "        return categories.Min() switch",
        "        return categories.Max() switch",
    ),),
        failure_check="lan profile: another adapter's Private network cannot hide this adapter's Public one"),
    Witness("backlog-a-lan-rule-any-under-name", "lanprofile", "worker", ("--lan-profile-only",), "OnboardingChecks.cs", ((
        '        return found.Count == 1 && FirewallSetup.Matches(found[0], desired) ? ("configured", profiles) : ("conflicting", profiles);',
        '        return ("configured", profiles);',
    ),),
        failure_check="lan profile: a widened or duplicated rule under this worker's name is conflicting, never configured"),
    Witness("backlog-a-lan-cache-by-reference", "lanprofile", "worker", ("--lan-profile-only",), "OnboardingChecks.cs", ((
        "            if (!Nullable.Equals(key, requested)) { key = requested; reading = null; }",
        "            if (key != requested) { key = requested; reading = null; }",
    ),),
        failure_check="lan profile: status polls inside the reading's lifetime reuse it, including for an equal address instance"),
    Witness("backlog-a-lan-stale-after-address-change", "lanprofile", "worker", ("--lan-profile-only",), "OnboardingChecks.cs", ((
        "            if (!Nullable.Equals(key, requested)) { key = requested; reading = null; }",
        "            if (!Nullable.Equals(key, requested)) { key = requested; }",
    ),),
        failure_check="lan profile: a changed LAN address never shows the previous address's category"),
    Witness("backlog-a-lan-own-address-evidence", "lanprofile", "worker", ("--lan-profile-only",), "OnboardingChecks.cs", ((
        "        if (local is not null && NetworkPolicy.Normalize(local).Equals(NetworkPolicy.Normalize(remote))) return;",
        "        _ = local;",
    ),),
        failure_check="lan profile: loopback, this PC's own LAN address and a public source are not evidence of LAN reachability"),
    Witness("backlog-a-lan-failure-reads-private", "lanprofile", "worker", ("--lan-profile-only",), "OnboardingChecks.cs", ((
        '{ category = "unavailable"; }',
        '{ category = "private"; }',
    ),),
        failure_check="lan profile: a failed category or rule read is unavailable, not Private and not configured"),
    # ---- lane feature/agentbroker-backlog-b ----
    # Codex observation-only discovery: publisher trust, protected location, router fallback, adapter guards.
    # Re-pointed by lane feature/broker-next-160 (N-broker-b-02): the subject parse moved into the linked
    # tools/AgentBroker.Pins/WindowsAuthenticode.cs; the organization comparison stays in this adapter's own policy.
    Witness("codex-publisher-organization", "publishertrust", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "                commonName == expectedPublisher && organization == expectedPublisher;",
        "                commonName == expectedPublisher;",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="CodexObservationChecks.cs: OpenAI signer policy: wrong, incomplete, substring, duplicate or other-vendor attributes refuse"),
    Witness("codex-protected-location-owner", "publishertrust", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "        if (descriptor.Owner?.Value is not (LocalSystem or TrustedInstaller) || descriptor.DiscretionaryAcl is null) return false;",
        "        if (descriptor.DiscretionaryAcl is null) return false;",
    ),),
        failure_check="CodexObservationChecks.cs: protected location: a user owner, any foreign write grant, a conditional write or a null DACL refuses",
        failure_check_provenance="source_review"),
    Witness("codex-protected-location-conditional-write", "publishertrust", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "bool allows = known is QualifiedAce qualified ? qualified.AceQualifier == AceQualifier.AccessAllowed : known is CompoundAce;",
        "bool allows = known is QualifiedAce qualified ? qualified.AceQualifier == AceQualifier.AccessAllowed && !qualified.IsCallback : known is CompoundAce;",
    ),),
        failure_check="CodexObservationChecks.cs: protected location: a user owner, any foreign write grant, a conditional write or a null DACL refuses",
        failure_check_provenance="source_review"),
    Witness("codex-router-strict-fallback", "desktop", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "when (allowPublisherSigned && DesktopCompatibilityProfile.IsExactPinMismatch(pinned.Code))",
        "when (DesktopCompatibilityProfile.IsExactPinMismatch(pinned.Code))",
    ),),
        # marathon-1201 DECISIONS 247: label from the first statement the mutant breaks (the strict call returns under the mutant, so RouterFallback throws at CodexObservationChecks.cs:286 before the refusal check at :290-291);
        # set on the lead's side and confirmed by a Claude runner's --apply transcript, not by the row's author.
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="CodexObservationChecks.cs: strict router verification accepted an unpinned build."),
    Witness("codex-router-identity-fallback", "desktop", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "when (allowPublisherSigned && DesktopCompatibilityProfile.IsExactPinMismatch(pinned.Code))",
        "when (allowPublisherSigned)",
    ),),
        # marathon-1201 DECISIONS 247: label from the first statement the mutant breaks (the first identity refusal falls back under the mutant, so RouterFallback throws at CodexObservationChecks.cs:305 before the check at :309-310);
        # set on the lead's side and confirmed by a Claude runner's --apply transcript, not by the row's author.
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="CodexObservationChecks.cs: an identity refusal fell back to publisher trust."),
    Witness("codex-publisher-router-location", "desktop", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "        RequirePublisher(verify(image, WindowsPublisherImageTrust.OpenAIPublisher, true), version);",
        "        RequirePublisher(verify(image, WindowsPublisherImageTrust.OpenAIPublisher, false), version);",
    ),),
        failure_check="CodexObservationChecks.cs: desktop publisher router: OpenAI signature with the protected WindowsApps location required",
        failure_check_provenance="source_review"),
    Witness("codex-publisher-router-archive", "desktop", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        '        if (!isProtectedFile(archive)) throw new DesktopAdapterException("public_image_location_unprotected", version);\n',
        "",
    ),),
        failure_check="CodexObservationChecks.cs: desktop publisher router: an archive writable outside the protected location refuses (accepted)",
        failure_check_provenance="fixture_only"),
    Witness("codex-running-engine-publisher", "vscode", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "            WindowsDesktopConnection.RequirePublisher(verify(engine.Image), version);\n",
        "",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="CodexObservationChecks.cs: running engines: every same-user Code-owned engine is publisher verified"),
    Witness("codex-adapter-observation-guard", "desktopadapter", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "            if (connection.Trust != DesktopRouterTrust.ExactPinned &&\n"
        "                !(connection.Trust == DesktopRouterTrust.PublisherSigned && options.EnableUpdateTolerantDelivery))\n"
        '                return new(DesktopSubmissionOutcome.Rejected, ErrorCode: "router_observation_only");\n',
        "",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="CodexObservationChecks.cs: adapter observation guard: a publisher-signed router refuses before any frame, rediscovery or input"),
    Witness("codex-adapter-binding-trust", "desktopadapter", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "            || !binding.SupportsUntrustedAppInput || binding.RouterTrust != connection.Trust)",
        "            || !binding.SupportsUntrustedAppInput)",
    ),),
        # marathon-1201 DECISIONS 247: label from the first statement the mutant breaks (the forged binding is submitted under the mutant, so AdapterGateAsync throws at CodexObservationChecks.cs:467 before the stale check at :470-471);
        # set on the lead's side and confirmed by a Claude runner's --apply transcript, not by the row's author.
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="CodexObservationChecks.cs: forged trust accepted."),
    Witness("codex-adapter-capability-observation", "desktopadapter", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        "        if (!capability && connection.Trust != DesktopRouterTrust.PublisherSigned)",
        "        if (!capability)",
    ),)),
    Witness("codex-probe-trust-guard", "probe", "desktop", ("--codex-observation-only",), "CodexObservationChecks.cs", ((
        " ||\n            connection.Trust is not (DesktopRouterTrust.ExactPinned or DesktopRouterTrust.PublisherSigned))",
        ")",
    ),),
        failure_check="CodexObservationChecks.cs: trust probe accepted an unverified connection.",
        failure_check_provenance="fixture_only"),
    # Worker provider/adapter: observation refusal, lent trust, unsupported capability, strict profiles, diagnostics.
    Witness("codex-worker-observation-guard", "codex", "worker", ("--codex-trust-policy-only",), "CodexTrustPolicyChecks.cs", ((
        "            if (previous.RouterTrust != DesktopRouterTrust.ExactPinned && !updateTolerant)\n"
        '                return new(AdapterAdmission.Refused, "codex_observation_only");\n',
        "",
    ),),
        failure_check="CodexTrustPolicyChecks.cs: strict observation guard: submission refuses before owner rediscovery, transport or model input",
        failure_check_provenance="source_review"),
    Witness("codex-worker-lent-exact-trust", "codex", "worker", ("--codex-trust-policy-only",), "CodexTrustPolicyChecks.cs", ((
        "        CodexDeliveryAuthority.ExactPinned when binding.RouterTrust == DesktopRouterTrust.ExactPinned => null,",
        "        CodexDeliveryAuthority.ExactPinned => null,",
    ),),
        failure_check="CodexTrustPolicyChecks.cs: adapter observation guard: a provider claiming the exact path cannot lend it to a publisher-signed binding (codex_observation_only)",
        failure_check_provenance="source_review"),
    Witness("codex-worker-unsupported-capability", "provider", "worker", ("--codex-trust-policy-only",), "CodexTrustPolicyChecks.cs", ((
        "        return NativeIdleGuard && profileTrust != DesktopRouterTrust.Unverified && binding.SupportsUntrustedAppInput\n",
        "        return NativeIdleGuard && profileTrust != DesktopRouterTrust.Unverified\n",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="CodexTrustPolicyChecks.cs: changed protocol: an updated owner that stops advertising the native capability refuses with unsupported_capability"),
    Witness("codex-worker-strict-profiles", "provider", "worker", ("--codex-trust-policy-only",), "CodexTrustPolicyChecks.cs", ((
        "        if (!updateTolerant || !DesktopCompatibilityProfile.IsExactPinMismatch(exact.Code)) return DesktopRouterTrust.Unverified;",
        "        if (!DesktopCompatibilityProfile.IsExactPinMismatch(exact.Code)) return DesktopRouterTrust.Unverified;",
    ),),
        failure_check="CodexTrustPolicyChecks.cs: strict profiles: without the opt-in an updated engine is never publisher-checked and never delivered to",
        failure_check_provenance="source_review"),
    # Re-pointed by lane feature/broker-next-160 (N-modules-fixes-01): the submission-time publisher check now names its
    # verifier (the fresh one) as a third argument, so the old two-argument bytes matched nothing.
    Witness("codex-worker-fresh-publisher-check", "provider", "worker", ("--codex-trust-policy-only",), "CodexTrustPolicyChecks.cs", ((
        "            profileTrust = VerifyProfilesByPublisher(error, diagnostics: null, verifyProfilesByPublisher);",
        "            profileTrust = DesktopRouterTrust.PublisherSigned;",
    ),),
        failure_check="CodexTrustPolicyChecks.cs: update-tolerant profiles: actual submission repeats the fresh publisher check before model input",
        failure_check_provenance="source_review"),
    Witness("codex-worker-router-pin-diagnostic", "provider", "worker", ("--codex-trust-policy-only",), "CodexTrustPolicyChecks.cs", ((
        "            diagnostics.Add(routerPinDiagnostic);\n",
        "",
    ),),
        failure_check="CodexTrustPolicyChecks.cs: router diagnostics: a carried publisher-signed router reports a note; strict observation keeps its failed pin (codex_observation_only)"),
    # ---- lane feature/agentbroker-backlog-c ----
    Witness("broker-c-channel-permission-declared", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        '                ["claude/channel"] = new JsonObject(),\n',
        '                ["claude/channel"] = new JsonObject(),\n                ["claude/channel/permission"] = new JsonObject(),\n',
    ),),
        failure_check="the channel bridge never declares claude/channel/permission, so no peer can answer tool-approval prompts",
        failure_check_provenance="source_review"),
    Witness("broker-c-channel-newer-revision", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        "requested is not null && SupportedProtocolVersions.Contains(requested, StringComparer.Ordinal) ? requested : SupportedProtocolVersions[0];",
        "requested ?? SupportedProtocolVersions[0];",
    ),),
        failure_check="the channel bridge answers a revision it does not speak, 2026-07-28 included, with 2025-11-25",
        failure_check_provenance="source_review"),
    Witness("broker-c-channel-mute-ignored", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        'if (own.IsMuted) return (ChannelDecision.Defer, "muted");', "",
    ),),
        failure_check="the channel gate defers every push while the channel session is muted",
        failure_check_provenance="source_review"),
    Witness("broker-c-channel-unpaired-pushed", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        'if (!local && !snapshot.Paired.Any(peer => peer.BrokerId == message.Sender.BrokerId)) return (ChannelDecision.Refuse, "unpaired_sender");', "",
    ),),
        failure_check="the channel gate refuses a sender whose broker is no longer paired",
        failure_check_provenance="source_review"),
    Witness("broker-c-channel-private-pushed", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        'if (!local && own.IsPrivate) return (ChannelDecision.Refuse, "private_session");', "",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="the channel gate refuses a paired sender to a private channel and still pushes a local one"),
    Witness("broker-c-channel-stale-snapshot", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", (
        ("private string? reported;", "private string? reported;\n        private BrokerSnapshot? cached;"),
        ("try { snapshot = await broker.SnapshotAsync(token); }", "try { snapshot = cached ??= await broker.SnapshotAsync(token); }"),
    ),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="a muted channel session is pushed nothing and its message waits Accepted"),
    Witness("broker-c-channel-repush", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        "fresh = receipts.Where(receipt => !pushed.ContainsKey(receipt.Message.Id)).ToList();", "fresh = receipts.ToList();",
    ),),
        failure_check="an unacknowledged message is pushed once, not again on every wait",
        failure_check_provenance="source_review"),
    Witness("broker-c-channel-push-delivers", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        "await WriteAsync(Notification(receipt.Message, session));",
        "await WriteAsync(Notification(receipt.Message, session)); "
        "await broker.AcknowledgeAsync(receipt.Message.Id, session, MessageStatus.Delivered, token);",
    ),),
        failure_check="a channel push alone does not settle its pending receipt",
        failure_check_provenance="source_review"),
    Witness("broker-c-channel-reply-any-session", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        'if (parent.Message.Recipient != session) throw new ChannelBrokerException("not_addressed_to_this_channel");', "",
    ),),
        failure_check="reply refuses a message addressed to another session and admits nothing",
        failure_check_provenance="source_review"),
    # Re-pointed by lane feature/agentbroker-backlog-d: since N-broker-c-02 the broker refuses a wait on a dropped inbox,
    # which resets the bridge's session, so the timer alone is no longer the only way back. Same intent (a bridge that
    # keeps a dropped inbox), both ways back removed.
    Witness("broker-c-channel-renew-only-by-wait", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", (
        ("if (session is null || Environment.TickCount64 - registeredAt >= tuning.RenewMilliseconds)",
         "if (session is null || Environment.TickCount64 - registeredAt >= long.MaxValue)"),
        ("                    Volatile.Write(ref self, null);\n"
         "                    await Task.Delay(Math.Min(tuning.PollMilliseconds, 250), token);",
         "                    await Task.Delay(Math.Min(tuning.PollMilliseconds, 250), token);"),
    ),
        failure_check="the bridge re-registers the same clientId and incarnation after the broker dropped its inbox, never a second inbox",
        failure_check_provenance="source_review"),
    Witness("broker-c-channel-error-code-wrapped", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        "if (wrapped >= 0) candidate = candidate[(wrapped + 3)..].Trim();", "_ = wrapped;",
    ),),
        failure_check="a broker refusal reaches the session as its fixed code"),
    Witness("broker-c-channel-options-repeat", "channel", "worker", ("--channel-only",), "ChannelBridgeChecks.cs", ((
        'else if (args[index] == "--private" && !isPrivate) isPrivate = true;', 'else if (args[index] == "--private") isPrivate = true;',
    ),),
        failure_check="the channel bridge refuses a relative directory, repeated, incomplete or unknown options and a control-character label",
        failure_check_provenance="source_review"),
    # ---- lane feature/agentbroker-backlog-d ----
    # The loopback listener's two authorities (N-bus-04, owner decision 2026-10-27) and a wait on a restart-lost mailbox
    # (N-broker-c-02). The new checks run after the --existing-tests-only cut-off, so the existing pin stays 196.
    Witness("broker-d-host-any-name", "workerapp", "worker", ("--loopback-host-only",), "LoopbackHostChecks.cs", ((
        'bool knownName = host.Host == "127.0.0.1" || string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase);',
        "bool knownName = true;",
    ),),
        failure_check="an arbitrary host name with the listener's port is refused",
        failure_check_provenance="source_review"),
    Witness("broker-d-host-localhost-refused", "workerapp", "worker", ("--loopback-host-only",), "LoopbackHostChecks.cs", ((
        ' || string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase);', ";",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="localhost with the listener's port is answered on the loopback listener"),
    Witness("broker-d-host-any-port", "workerapp", "worker", ("--loopback-host-only",), "LoopbackHostChecks.cs", ((
        "return knownName && (host.Port ?? 80) == listenerPort;", "return knownName;",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="localhost naming another port is refused"),
    Witness("broker-d-wait-returns-unaddressable", "tools", "worker", ("--wait-tools-only",), "WaitToolChecks.cs", ((
        '                Run(() => { runtime.Store.RequireAddressable(session, availabilitySubject); return true; });\n'
        "                var result = pending();\n",
        "                var result = pending();\n"
        '                if (result.Length == 0) Run(() => { runtime.Store.RequireAddressable(session, availabilitySubject); return true; });\n',
    ),), failure_check="WAIT_PENDING_ADDRESS_LOSS: an in-flight wait refuses its disconnected address before returning the newly pending message"),
    # ---- lane feature/agentbroker-backlog-e ----
    # Tombstone on acknowledgement (N-broker-a-02, owner decision 2026-10-27), the rollback to 1.0.4 and the unchanged
    # federation wire. Each witness runs one TombstoneChecks group; the checks run after the --existing-tests-only
    # cut-off, so the existing pin stays 196.
    Witness("broker-e-ack-keeps-text", "publication", "worker", ("--tombstone-case", "disk"), "TombstoneChecks.cs", ((
        "var ordinary = next.Messages.Where(r => !r.InPrivateMailbox && !Tombstoned(r)).ToList();",
        'var ordinary = next.Messages.Where(r => !r.InPrivateMailbox).Select(r => Tombstoned(r) '
        '? r with { Message = r.Message with { Text = "" } } : r).ToList();',
    ),), failure_check="a Delivered or Refused acknowledgement removes the text from every store file and keeps a tombstone by ID"),
    Witness("broker-e-upgrade-not-converted", "store", "worker", ("--tombstone-case", "upgrade"), "TombstoneChecks.cs", ((
        "            bool upgraded = recovered.Any(Tombstoned);",
        "            bool upgraded = false;",
    ),),
        failure_check="opening a state an older worker wrote turns its acknowledged messages into tombstones at once"),
    Witness("broker-e-retry-hash-ignored", "store", "worker", ("--tombstone-case", "retry"), "TombstoneChecks.cs", ((
        "        sameText = candidateText is not null && HashText(candidateText) == tombstone.TextSha256;",
        "        sameText = candidateText is not null;",
    ),),
        failure_check="a send retry of an acknowledged message with different (or empty) text is message_id_collision",
        failure_check_provenance="source_review"),
    Witness("broker-e-retry-text-not-restored", "store", "worker", ("--tombstone-case", "retry"), "TombstoneChecks.cs", ((
        '        return Render(tombstone, sameText ? candidateText! : "");',
        '        return Render(tombstone, "");',
    ),),
        failure_check="a send retry of an acknowledged message with the same ID and text returns its original receipt, matched by SHA-256"),
    # Hiding tombstones from the store's own lookups (FindReceipt, a reply's parent) also fails the EXISTING check
    # "actual HTTP reply tool permits finishing a delivered task after its original delivery deadline" (its parent is now
    # a tombstone), which a reporting witness may not; measured 2026-10-27. So these two target what only the new checks see.
    Witness("broker-e-receipt-skips-tombstone", "tools", "worker", ("--tombstone-case", "receipt"), "TombstoneChecks.cs", ((
        "        var receipt = runtime.Store.FindReceipt(messageId);",
        "        var receipt = runtime.Store.FindReceiptWithText(messageId);",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="get_message_receipt answers an acknowledged message's status, addresses and times with empty text"),
    Witness("broker-e-reply-conversation-lost", "store", "worker", ("--tombstone-case", "reply"), "TombstoneChecks.cs", ((
        "    private static MessageReceipt Render(Tombstone tombstone, string text) => new(new(tombstone.Id, tombstone.ConversationId,",
        "    private static MessageReceipt Render(Tombstone tombstone, string text) => new(new(tombstone.Id, tombstone.Id,",
    ),), allowed_existing_failures=(
        "REPLY_HTTP_PARENT_RECEIPT: actual authenticated reply settles its eligible local parent and removes pending mail",),
        failure_check="a late reply_to_message to an acknowledged original routes back to its exact sender with the decremented budget"),
    # Re-pointed by lane feature/broker-next-160 (N-modules-fixes-01): wait_for_receipt now reads its original the same
    # way, so the bare lookup line occurs twice; the anchor includes wait_for_reply's own signature (same intent).
    Witness("broker-e-wait-reply-skips-tombstone", "tools", "worker", ("--tombstone-case", "wait-reply"), "TombstoneChecks.cs", ((
        "    public Task<IReadOnlyList<MessageReceipt>> WaitForReply(Guid messageId, CancellationToken cancellationToken, int timeoutSeconds = 20,\n"
        "        bool unacknowledgedOnly = false)\n"
        "    {\n"
        "        ValidateTimeout(timeoutSeconds);\n"
        "        var original = runtime.Store.FindReceipt(messageId)?.Message",
        "    public Task<IReadOnlyList<MessageReceipt>> WaitForReply(Guid messageId, CancellationToken cancellationToken, int timeoutSeconds = 20,\n"
        "        bool unacknowledgedOnly = false)\n"
        "    {\n"
        "        ValidateTimeout(timeoutSeconds);\n"
        "        var original = runtime.Store.FindReceiptWithText(messageId)?.Message",
    ),),
        failure_check="wait_for_reply accepts an acknowledged original and blocks until a reply exists",
        failure_check_provenance="source_review"),
    Witness("broker-e-inbox-omits-acknowledged", "store", "worker", ("--tombstone-case", "inbox"), "TombstoneChecks.cs", ((
        '                history.AddRange(acknowledged.Select(id => Render(tombstones[id], "")));',
        "                _ = acknowledged;",
    ),), allowed_existing_failures=(
        "BENCHMARK_HISTORY_WITNESS: the actual benchmark loads its seeded tombstones before reporting success",),
        failure_check="read_inbox lists acknowledged messages in keyset order with their status and empty text"),
    Witness("broker-e-held-tombstoned", "store", "worker", ("--tombstone-case", "held"), "TombstoneChecks.cs", ((
        "    private bool Tombstoned(MessageReceipt receipt) => receipt.Status is MessageStatus.Delivered or MessageStatus.Refused &&",
        "    private bool Tombstoned(MessageReceipt receipt) => receipt.Status is MessageStatus.Delivered or MessageStatus.Refused or MessageStatus.Held &&",
    ),),
        failure_check="a Held acknowledgement keeps the text on disk and in the receipt, because Held is not final",
        failure_check_provenance="source_review"),
    Witness("broker-e-acknowledged-count-toward-limit", "store", "worker", ("--tombstone-case", "capacity"), "TombstoneChecks.cs", ((
        "if (retained.Count(receipt => !Tombstoned(receipt)) + AlternativeTextCount >= limits.MaximumMessages)",
        "if ((long)retained.Count + tombstones.Count + AlternativeTextCount >= limits.MaximumMessages)",
    ),), failure_check="acknowledged messages no longer count toward message_limit: two more fit a two-message bound"),
    Witness("broker-e-tombstone-cap-unbounded", "store", "worker", ("--tombstone-case", "capacity"), "TombstoneChecks.cs", ((
        "if ((long)retained.Count + tombstones.Count + AlternativeRecordCount >= limits.MaximumTombstones)",
        "if ((long)retained.Count + tombstones.Count + AlternativeRecordCount > limits.MaximumTombstones)",
    ),), failure_check="the tombstone cap counts tombstones and full messages together and refuses a send instead of dropping a tombstone"),
    # A shorter grace, not none: with none, the EXISTING late-reply check fails too (its parent is a tombstone now).
    Witness("broker-e-grace-shortened", "store", "worker", ("--tombstone-case", "grace"), "TombstoneChecks.cs", ((
        "        var retainedAfter = Now - RecordGrace;",
        "        var retainedAfter = Now - TimeSpan.FromHours(12);",
    ),),
        failure_check="a tombstone stays until one day after its message expires: the receipt and retry de-duplication still answer",
        failure_check_provenance="source_review"),
    Witness("broker-e-journal-not-loaded", "store", "worker", ("--tombstone-case", "restart"), "TombstoneChecks.cs", ((
        "            LoadTombstones();",
        "            // Skip the ordinary receipt journal in this restart control.",
    ),), failure_check="tombstones survive a restart: the receipt answers and an exact retry recovers it",
        allowed_existing_failures=(
            "BENCHMARK_HISTORY_WITNESS: the actual benchmark loads its seeded tombstones before reporting success",
        )),
    Witness("broker-e-torn-tail-refused", "store", "worker", ("--tombstone-case", "restart"), "TombstoneChecks.cs", ((
        """        if (!header) return;
        journalLength = complete;""",
        """        if (used > 0) throw MalformedTombstones();
        if (!header) return;
        journalLength = complete;""",
    ),),
        failure_check="a torn last journal line is ignored and every complete line before it loads"),
    Witness("broker-e-journal-wins-over-snapshot", "store", "worker", ("--tombstone-case", "restart"), "TombstoneChecks.cs", ((
        "if (!full.Contains(tombstone.Id)) AddTombstone(tombstone with { Principal =",
        "AddTombstone(tombstone with { Principal =",
    ),), failure_check="after a crash between the tombstone append and the snapshot write the snapshot wins: pending, with its text, listed once"),
    # Tombstone bookkeeping in the snapshot: this build reads the new member, a 1.0.4 worker refuses it. (Leaving
    # empty-text records in the snapshot instead makes this build refuse its own state on the existing restart check.)
    Witness("broker-e-rollback-snapshot-member-added", "store", "worker", ("--tombstone-case", "rollback"), "TombstoneChecks.cs", ((
        "    private sealed record State(int Version, Guid BrokerId, List<PeerTrust> Peers, List<MessageReceipt> Messages);",
        "    private sealed record State(int Version, Guid BrokerId, List<PeerTrust> Peers, List<MessageReceipt> Messages, int Tombstones = 0);",
    ),),
        failure_check="the published 1.0.4 loader opens the state this build wrote, with pending and paired-broker messages intact"),
    # The publication path only: the paired sender needs the acknowledged record to remain in the public snapshot.
    Witness("broker-e-peer-inbound-tombstoned", "publication", "worker", ("--tombstone-case", "wire"), "TombstoneChecks.cs", ((
        "var ordinary = next.Messages.Where(r => !r.InPrivateMailbox && !Tombstoned(r)).ToList();",
        "var ordinary = next.Messages.Where(r => !r.InPrivateMailbox && "
        "r.Status is not (MessageStatus.Delivered or MessageStatus.Refused)).ToList();",
    ),), failure_check="a message from a paired broker keeps its text after acknowledgement, for its sender's receipt check"),
    Witness("broker-e-receipts-route-sends-tombstone", "federation", "worker", ("--tombstone-case", "wire"), "TombstoneChecks.cs", ((
        "? Results.Json(receipt, Json) : Results.NotFound());",
        "? Results.Json(receipt, Json) : Results.StatusCode(StatusCodes.Status410Gone));",
    ),), failure_check="the receipts route answers a tombstoned ID as it answers an unknown one, so no empty text is ever sent to a peer"),
    Witness("broker-e-wire-record-member-added", "models", "worker", ("--tombstone-case", "wire"), "TombstoneChecks.cs", ((
        """public sealed record MessageReceipt(BrokerMessage Message, MessageStatus Status,
    DateTimeOffset UpdatedAt, string? Reason = null, int Attempts = 0)
{""",
        """public sealed record MessageReceipt(BrokerMessage Message, MessageStatus Status,
    DateTimeOffset UpdatedAt, string? Reason = null, int Attempts = 0, bool Tombstone = false)
{""",
    ),),
        failure_check="every record a peer is sent has exactly the 1.0.4 members, so a 1.0.4 peer's disallowed-member reader accepts it"),
    # ---- lane feature/agentbroker-pin-automation ----
    # The exact pins moved into ONE embedded JSON document (lane broker-pins, owner decision 2026-10-27): its strict
    # schema, the bindings between fields, and the fail-closed consumers. Each runs one PinDocumentChecks or
    # PinStatusChecks group; the checks run after the --existing-tests-only cut-off, so the existing pins stay 148/196.
    Witness("pins-unknown-member-admitted", "pins", "desktop", ("--pin-document-case", "unknown-member"), "PinDocumentChecks.cs", ((
        "            if (!expected.Contains(property.Name, StringComparer.Ordinal))\n"
        '                throw new PinDocumentException(at + " has an unknown member " + Describe(property.Name));\n',
        "",
    ),),
        failure_check="PinDocumentChecks.cs: an unknown root member refuses the document (error: none)"),
    Witness("pins-repeated-member-admitted", "pins", "desktop", ("--pin-document-case", "repeated-member"), "PinDocumentChecks.cs", ((
        "            if (!members.TryAdd(property.Name, property.Value))\n"
        '                throw new PinDocumentException(at + " repeats the member " + property.Name);',
        "            members[property.Name] = property.Value;",
    ),),
        failure_check="PinDocumentChecks.cs: a repeated member refuses the document instead of keeping either value (error: none)"),
    Witness("pins-missing-member-admitted", "pins", "desktop", ("--pin-document-case", "missing-member"), "PinDocumentChecks.cs", ((
        "        foreach (string name in expected)\n"
        '            if (!members.ContainsKey(name)) throw new PinDocumentException(at + " is missing the member " + name);\n',
        "",
    ),),
        failure_check="PinDocumentChecks.cs: a pin without one of its compared fields refuses the document (the loader threw KeyNotFoundException)"),
    Witness("pins-schema-ignored", "pins", "desktop", ("--pin-document-case", "schema"), "PinDocumentChecks.cs", ((
        '            if (schema.ValueKind != JsonValueKind.Number || schema.GetRawText() != "1")\n'
        '                throw new PinDocumentException("schema must be the number 1");\n',
        "",
    ),),
        failure_check="PinDocumentChecks.cs: only schema 1 is understood (error: none)"),
    Witness("pins-lowercase-hash-admitted", "pins", "desktop", ("--pin-document-case", "formats"), "PinDocumentChecks.cs", ((
        'private static readonly Regex Hex64 = new(@"\\A[0-9A-F]{64}\\z", RegexOptions.CultureInvariant);',
        'private static readonly Regex Hex64 = new(@"\\A[0-9A-Fa-f]{64}\\z", RegexOptions.CultureInvariant);',
    ),),
        failure_check="PinDocumentChecks.cs: a lowercase hash is refused, since the Codex adapters compare uppercase hex exactly (error: none)"),
    Witness("pins-package-name-unbound", "pins", "desktop", ("--pin-document-case", "bindings"), "PinDocumentChecks.cs", ((
        '                if (pin.PackageFullName != "OpenAI.Codex_" + pin.ApplicationVersion + "_x64__" + CodexPublisherId)\n'
        '                    throw new PinDocumentException(at + ".packageFullName is not the OpenAI.Codex x64 package of its applicationVersion");\n',
        "",
    ),),
        failure_check="PinDocumentChecks.cs: a desktop pin names only the OpenAI.Codex package of its own version and publisher ID (error: none)"),
    Witness("pins-directory-name-unbound", "pins", "desktop", ("--pin-document-case", "bindings"), "PinDocumentChecks.cs", ((
        '                if (directory != "openai.chatgpt-" + version + "-win32-x64")\n'
        '                    throw new PinDocumentException(at + ".directoryName is not the win32-x64 extension folder of its version");\n',
        "",
    ),),
        failure_check="PinDocumentChecks.cs: a VS Code pin's folder and version cannot disagree (error: none)"),
    Witness("pins-image-path-unchecked", "pins", "desktop", ("--pin-document-case", "image-paths"), "PinDocumentChecks.cs", ((
        "            if (!RelativeImage.IsMatch(property.Name))\n",
        "            if (property.Name.Length == 0)\n",
    ),),
        failure_check="PinDocumentChecks.cs: an image path that could leave the extension folder is refused: ../out/extension.js (error: none)"),
    Witness("pins-image-path-case-sensitive", "pins", "desktop", ("--pin-document-case", "image-paths"), "PinDocumentChecks.cs", ((
        "        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);",
        "        var names = new HashSet<string>(StringComparer.Ordinal);",
    ),),
        failure_check="PinDocumentChecks.cs: two spellings of one Windows path are one repeated image (error: none)"),
    Witness("pins-claude-hash-repeats", "pins", "desktop", ("--pin-document-case", "duplicates"), "PinDocumentChecks.cs", ((
        '            Unique(claude.Select(pin => pin.Sha256), "claudeCode", "sha256");\n',
        "",
    ),),
        failure_check="PinDocumentChecks.cs: one Claude image hash may name only one pin, since discovery selects by hash (error: none)"),
    Witness("pins-desktop-refusal-is-mismatch", "desktop", "desktop", ("--pin-document-case", "fail-closed"), "PinDocumentChecks.cs", ((
        "    internal static IReadOnlyList<PackageProfile> PackagesOf(PinDocument pins) => pins.Error is not null\n"
        '        ? throw new DesktopAdapterException("pin_document_invalid")\n',
        "    internal static IReadOnlyList<PackageProfile> PackagesOf(PinDocument pins) => pins.Error is not null\n"
        "        ? Array.Empty<PackageProfile>()\n",
    ),),
        failure_check="PinDocumentChecks.cs: a refused document refuses the desktop router as pin_document_invalid (got unsupported_desktop_version)"),
    Witness("pins-router-refusal-is-mismatch", "router", "desktop", ("--pin-document-case", "fail-closed"), "PinDocumentChecks.cs", ((
        "    internal static IReadOnlyList<RouterPin> PinsOf(PinDocument pins) => pins.Error is not null\n"
        '        ? throw new DesktopAdapterException("pin_document_invalid")\n',
        "    internal static IReadOnlyList<RouterPin> PinsOf(PinDocument pins) => pins.Error is not null\n"
        "        ? Array.Empty<RouterPin>()\n",
    ),),
        failure_check="PinDocumentChecks.cs: a refused document refuses the Code router as pin_document_invalid (got unsupported_vscode_router)"),
    Witness("pins-vscode-refusal-is-mismatch", "vscode", "desktop", ("--pin-document-case", "fail-closed"), "PinDocumentChecks.cs", ((
        "    internal static IReadOnlyList<ExtensionProfile> ProfilesOf(PinDocument pins) => pins.Error is not null\n"
        '        ? throw new DesktopAdapterException("pin_document_invalid")\n',
        "    internal static IReadOnlyList<ExtensionProfile> ProfilesOf(PinDocument pins) => pins.Error is not null\n"
        "        ? Array.Empty<ExtensionProfile>()\n",
    ),),
        failure_check="PinDocumentChecks.cs: a refused document refuses the VS Code extension profiles as pin_document_invalid (no refusal)"),
    Witness("pins-refusal-lent-publisher-trust", "desktop", "desktop", ("--pin-document-case", "fail-closed"), "PinDocumentChecks.cs", ((
        '        "running_vscode_image_mismatch",\n    };',
        '        "running_vscode_image_mismatch", "pin_document_invalid",\n    };',
    ),),
        failure_check="PinDocumentChecks.cs: pin_document_invalid is never an exact-pin mismatch; WITNESS: a version miss is"),
    Witness("pins-claude-status-silent", "claude", "worker", ("--pin-status-case", "claude-refused-document"), "PinStatusChecks.cs", ((
        "        if (pinDocumentError() is { } refused)\n",
        "        if (pinDocumentError() is { } refused && refused.Length < 0)\n",
    ),),
        failure_check="PinStatusChecks.cs: a refused pin document puts its reason and the no-wake consequence in the Claude status"),
    Witness("pins-codex-status-generic", "codex", "worker", ("--pin-status-case", "codex-refused-document"), "PinStatusChecks.cs", ((
        '            "pin_document_invalid" => "AgentBroker\'s pin document was refused ("',
        '            "pin_document_invalid_unmatched" => "AgentBroker\'s pin document was refused ("',
    ),),
        failure_check="PinStatusChecks.cs: a refused pin document is named in the Codex status with the consequence, not as a generic failure"),
    # The Native status names a client newer than every pin, first and within the pane's 160-character line, and says a
    # reviewed re-pin arrives as a module update (lane broker-pins item 4). Reporting only.
    Witness("repin-claude-newer-silent", "claude", "worker", ("--pin-status-case", "claude-newer"), "PinStatusChecks.cs", ((
        '        if (code == "unsupported_public_version" && EngineProfile.IsNewerThanEveryVerified(version))\n',
        '        if (code == "unsupported_public_version" && EngineProfile.IsNewerThanEveryVerified(version) && version is null)\n',
    ),),
        failure_check="PinStatusChecks.cs: a Claude build newer than every pin is named first with the re-pin sentence, the verified list after"),
    Witness("repin-codex-newer-silent", "codex", "worker", ("--pin-status-case", "codex-newer"), "PinStatusChecks.cs", ((
        "        if (newer is not null) return new(error.Code, newer);",
        "        _ = newer;",
    ),),
        failure_check="PinStatusChecks.cs: a Codex client newer than every pin is named first with the re-pin sentence, within the Native line: unsupported_desktop_version"),
    Witness("repin-newer-sentence-last", "diagnostic", "worker", ("--pin-status-case", "claude-newer"), "PinStatusChecks.cs", ((
        '        => client + " " + version + " installed is newer than every verified build; a reviewed re-pin arrives as a module update. Verified " +\n'
        '            verified + ".";',
        '        => client + " " + version + " installed; verified " + verified + ". It is newer than every verified build; a reviewed re-pin arrives as a module update.";',
    ),),
        failure_check="PinStatusChecks.cs: a Claude build newer than every pin is named first with the re-pin sentence, the verified list after"),
    Witness("repin-newer-ignores-zero-revision", "pins", "desktop", ("--pin-document-case", "newer"), "PinDocumentChecks.cs", ((
        "        => new(value.Major, value.Minor, Math.Max(value.Build, 0), Math.Max(value.Revision, 0));",
        "        => value;",
    ),),
        failure_check="PinDocumentChecks.cs: a zero fourth part is the pinned version itself, never newer"),
    Witness("repin-running-version-dropped", "vscode", "desktop", ("--pin-document-case", "running-version"), "PinDocumentChecks.cs", ((
        '                throw new DesktopAdapterException("unsupported_running_vscode_profile",\n'
        "                    PublisherEngineVersion(engine.Image, root));",
        '                throw new DesktopAdapterException("unsupported_running_vscode_profile");',
    ),),
        failure_check="PinDocumentChecks.cs: an unpinned running engine's refusal names the version its extension folder declares (got unsupported_running_vscode_profile )"),
    Witness("repin-installed-version-dropped", "vscode", "desktop", ("--pin-document-case", "running-version"), "PinDocumentChecks.cs", ((
        "            { throw new DesktopAdapterException(error.Code, NewestRunningVersion(engines)); }",
        "            { throw; }",
    ),),
        failure_check="PinDocumentChecks.cs: with no reviewed folder installed, the refusal names the running engine's version (got unsupported_vscode_profile )"),
    # ---- lane feature/claude-update-tolerant ----
    # Update-tolerant Claude delivery (the owner's decision of 2026-11-02). Each runs one ClaudeUpdateTolerantChecks group,
    # after the --existing-tests-only cut-off, so the existing pin stays 234; no mutation here changes a mode-off path.
    Witness("claude-tolerant-provenance-never-carried", "claude", "worker", ("--claude-update-tolerant-case", "discovery"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        { Provenance = updateTolerant ? ClaudeDiscoveryProvenance.UpdateTolerant : ClaudeDiscoveryProvenance.PublisherSignedObservation };",
        "        { Provenance = ClaudeDiscoveryProvenance.PublisherSignedObservation };",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: mode on with credentials: an unpinned Anthropic-signed session is carried, with the attested hash, never as an exact pin"),
    Witness("claude-tolerant-provider-ignores-switch", "claude", "worker", ("--claude-update-tolerant-case", "discovery"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        updateTolerant = enablePeerCredentials && updateTolerantDelivery;",
        "        updateTolerant = enablePeerCredentials;",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="ClaudeUpdateTolerantChecks.cs: mode off with credentials: the same session stays a publisher-signed observation"),
    Witness("claude-tolerant-provider-ignores-switch-status", "claude", "worker", ("--claude-update-tolerant-case", "status"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        updateTolerant = enablePeerCredentials && updateTolerantDelivery;",
        "        updateTolerant = enablePeerCredentials;",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: mode off: an unpinned build keeps today's unsupported_public_version error",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-provider-without-credentials", "claude", "worker", ("--claude-update-tolerant-case", "discovery"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        updateTolerant = enablePeerCredentials && updateTolerantDelivery;",
        "        updateTolerant = updateTolerantDelivery;",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: mode on without credentials: the mode is inert and the session stays an observation",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-pinned-takes-signature-path", "claude", "worker", ("--claude-update-tolerant-case", "discovery"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "                if (!EngineProfile.IsSupportedPublicVersion(version))\n",
        "                if (updateTolerant || !EngineProfile.IsSupportedPublicVersion(version))\n",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: WITNESS: a pinned build is unaffected by the mode: exact pinned, no signature read, nothing in status",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-pin-error-kept", "claude", "worker", ("--claude-update-tolerant-case", "status"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            else diagnostics?.Insert(reportAt, CompatibilityDiagnostic(pinRefusal, version));",
        "            diagnostics?.Insert(reportAt, CompatibilityDiagnostic(pinRefusal, version));",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: while the mode carries the session, the failed exact pin is not reported as an adapter error"),
    Witness("claude-tolerant-note-is-error", "claude", "worker", ("--claude-update-tolerant-case", "status"),
            "ClaudeUpdateTolerantChecks.cs", ((
        " is not a reviewed build; it is woken because Windows verified Anthropic's signature.\") { Note = true };",
        " is not a reviewed build; it is woken because Windows verified Anthropic's signature.\");",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the carried session is one note (BrokerRuntime.AdapterNotes), not an adapter error"),
    Witness("claude-tolerant-note-unnamed", "claude", "worker", ("--claude-update-tolerant-case", "status"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        => new(\"claude_update_tolerant_delivery\", \"Claude Code \" + Installed(DisplayVersion(version)) +",
        "        => new(\"claude_update_tolerant_delivery\", \"Claude Code\" +",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the note names the build and the signature, no path, session or hash, and fits a 116-character tray label"),
    # The note names the version as people see it (coordinator follow-up, 2026-11-02).
    Witness("claude-tolerant-note-file-version", "claude", "worker", ("--claude-update-tolerant-case", "version"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "\"Claude Code \" + Installed(DisplayVersion(version)) +",
        "\"Claude Code \" + Installed(version) +",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the note names a file version 2.1.314.0 as 2.1.314"),
    Witness("claude-tolerant-note-drops-nonzero-revision", "claude", "worker", ("--claude-update-tolerant-case", "version"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        => System.Version.TryParse(version, out var parsed) && parsed.Revision == 0\n",
        "        => System.Version.TryParse(version, out var parsed) && parsed.Revision >= 0\n",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the note keeps a non-zero fourth part, a three-part version and a version that does not parse as they were"),
    # Two notes are carried one per line (coordinator follow-up, 2026-11-02); the runtime's own focused group.
    Witness("claude-tolerant-runtime-notes-joined", "runtime", "worker", ("--runtime-pin-diagnostics-only",),
            "AdapterDiagnosticChecks.cs", ((
        "                else adapterNotes[adapter.Id] = string.Join(AgentBroker.Protocol.ControlProtocol.NoteSeparator, notes);",
        "                else adapterNotes[adapter.Id] = string.Join(\"; \", notes);",
    ),),
        failure_check="AdapterDiagnosticChecks.cs: RUNTIME_NOTES_SEPARATED: two notes are carried whole, one per line, never joined into one"),
    Witness("claude-tolerant-pin-error-order", "claude", "worker", ("--claude-update-tolerant-case", "status"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            else diagnostics?.Insert(reportAt, CompatibilityDiagnostic(pinRefusal, version));",
        "            else diagnostics?.Add(CompatibilityDiagnostic(pinRefusal, version));",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: mode on with a refused signature: both errors stay, the failed pin first, and nothing is a note"),
    Witness("claude-tolerant-adapter-never-carries", "claudeadapter", "worker", ("--claude-update-tolerant-case", "capabilities"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "    private bool Deliverable(ClaudeNativeCandidate candidate) => candidate.CanDeliver ||\n"
        "        updateTolerant && candidate.Provenance == ClaudeDiscoveryProvenance.UpdateTolerant;",
        "    private bool Deliverable(ClaudeNativeCandidate candidate) => candidate.CanDeliver;",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: mode on: the carried row gets Receive, WakeIdle and Reply, as a pinned one does"),
    Witness("claude-tolerant-adapter-ignores-switch", "claudeadapter", "worker", ("--claude-update-tolerant-case", "capabilities"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        updateTolerant && candidate.Provenance == ClaudeDiscoveryProvenance.UpdateTolerant;",
        "        candidate.Provenance == ClaudeDiscoveryProvenance.UpdateTolerant;",
    ),),
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="ClaudeUpdateTolerantChecks.cs: adapter mode off: a carried row has no capabilities and is refused as observation-only before refresh"),
    Witness("claude-tolerant-image-change-unchecked", "claudeadapter", "worker", ("--claude-update-tolerant-case", "image-changed"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            if (!fresh.CanDeliver && !string.Equals(fresh.Target.ImageSha256, previous.Target.ImageSha256, StringComparison.OrdinalIgnoreCase))\n"
        "                return new(AdapterAdmission.Refused, \"claude_image_changed\");\n",
        "",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: a refresh that finds another signed image than discovery attested is refused before any send",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-send-without-trust", "nativepeer", "worker", ("--claude-update-tolerant-case", "send"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        if (!pinned && updateTolerantTrust is null)\n"
        "            return Refused(\"unsupported_engine_profile\");\n",
        "",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: without the publisher check (mode off) an unpinned target is refused before transport or credentials",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-send-publisher-unchecked", "nativepeer", "worker", ("--claude-update-tolerant-case", "send"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            if (!pinned && updateTolerantTrust?.IsExpectedPublisher(connection.Identity.ImagePath, connection.Identity.ImageSha256) != true)\n"
        "                return Refused(\"native_publisher_unverified\");\n",
        "",
    ),),
        # marathon-1201 DECISIONS 247: label from the first statement the mutant breaks (NativePeerAdapter.cs:57 is the only publisher-check call, so the positive control at ClaudeUpdateTolerantChecks.cs:270-273 sees no trust call and fails first; the refusal check at :283-285 is not reached while mutated);
        # set on the lead's side and confirmed by a Claude runner's --apply transcript, not by the row's author.
        # marathon-1201 DECISIONS 256: observed FIRED at exactly this label by the --apply run on integration tree cda3fee0 (2026-12-04), so the row no longer lacks an original transcript.
        failure_check="ClaudeUpdateTolerantChecks.cs: an unpinned target whose connected image passes the publisher check gets the credential frame and one plain user frame"),
    Witness("claude-tolerant-send-hash-unbound", "nativepeer", "worker", ("--claude-update-tolerant-case", "send"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            string.Equals(identity.ImageSha256, target.ImageSha256, StringComparison.OrdinalIgnoreCase) &&\n",
        "",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: a connected image whose hash is not the attested one is refused before any credential read, even when it is signed",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-send-reinspection-skipped", "nativepeer", "worker", ("--claude-update-tolerant-case", "send"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            if (!Matches(target, connection.Reinspect(), pinned)) return Refused(\"native_identity_changed\");",
        "            if (!Matches(target, connection.Identity, pinned)) return Refused(\"native_identity_changed\");",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: an image that changes after the credential read is refused before the credential frame",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-pinned-consults-trust", "nativepeer", "worker", ("--claude-update-tolerant-case", "send"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            if (!pinned && updateTolerantTrust?.IsExpectedPublisher(",
        "            if (updateTolerantTrust?.IsExpectedPublisher(",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: a pinned target never consults the publisher check and still sends, even with one that would refuse",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-trust-hash-unbound", "claudetrust", "worker", ("--claude-update-tolerant-case", "image-trust"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            trust.ImageSha256 is { Length: 64 } hash && string.Equals(hash, imageSha256, StringComparison.OrdinalIgnoreCase);",
        "            trust.ImageSha256 is { Length: 64 };",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the send-time check refuses another hash even from the expected publisher",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-trust-case-sensitive", "claudetrust", "worker", ("--claude-update-tolerant-case", "image-trust"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "string.Equals(hash, imageSha256, StringComparison.OrdinalIgnoreCase);",
        "string.Equals(hash, imageSha256, StringComparison.Ordinal);",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: WITNESS: the send-time check accepts the expected publisher with the same hash, in either letter case",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-trust-publisher-unchecked", "claudetrust", "worker", ("--claude-update-tolerant-case", "image-trust"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        return trust.Trust == ClaudePublicImageTrust.ExpectedPublisher &&\n",
        "        return\n",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the send-time check refuses an untrusted signature, another publisher or an unavailable check with the same hash (UntrustedSignature)",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-trust-lease-kept", "claudetrust", "worker", ("--claude-update-tolerant-case", "image-trust"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        using var trust = observe(imagePath);",
        "        var trust = observe(imagePath);",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: each send-time check releases the image lease it was given",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-send-trust-never-handed", "claude", "worker", ("--claude-update-tolerant-case", "image-trust"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        => updateTolerant ? new ClaudePublisherImageTrust(source.ObserveUnpinnedPublicImage) : null;",
        "        => null;",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: update-tolerant delivery hands NativePeerAdapter the publisher check, observing through the discovery source"),
    Witness("claude-tolerant-send-trust-always-handed", "claude", "worker", ("--claude-update-tolerant-case", "image-trust"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        => updateTolerant ? new ClaudePublisherImageTrust(source.ObserveUnpinnedPublicImage) : null;",
        "        => new ClaudePublisherImageTrust(source.ObserveUnpinnedPublicImage);",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: WITNESS: strict mode hands NativePeerAdapter no publisher check, so only exact pins are sent to",
        failure_check_provenance="source_review"),
    Witness("claude-tolerant-worker-flag-ignored", "workeroptions", "worker", ("--claude-update-tolerant-case", "options"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "            EnableClaudeUpdateTolerantDelivery = Bool(\"--claude-update-tolerant-delivery\", false),",
        "            EnableClaudeUpdateTolerantDelivery = false,",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the worker parses --claude-update-tolerant-delivery and keeps strict pins without it"),
    Witness("claude-tolerant-worker-flag-not-wired", "workerapp", "worker", ("--claude-update-tolerant-case", "options"),
            "ClaudeUpdateTolerantChecks.cs", ((
        "        if (options.EnableClaudeNativeDiscovery) adapters.Add(new ClaudeNativeAdapter(options.EnableClaudePeerCredentials,\n"
        "            options.EnableClaudeUpdateTolerantDelivery));",
        "        if (options.EnableClaudeNativeDiscovery) adapters.Add(new ClaudeNativeAdapter(options.EnableClaudePeerCredentials));",
    ),),
        failure_check="ClaudeUpdateTolerantChecks.cs: the worker hands the flag to its Claude adapter"),
    # 1.10.6 lane N round 1 (N-broker-native-confirmation-01): the library's typed pre-frame deferral. The scenarios run after
    # the desktop --existing-tests-only cut-off (DiscoveryTimeoutChecks), so the existing pin stays 157 and each mutant must
    # leave the existing suite passing. The worker half is in run_agentbroker_hygiene_mutations.py (NATIVE_R1_WITNESSES).
    Witness("native-r1-preframe-rediscovery-raises", "desktopadapter", "desktop", ("--discovery-timeout-case", "preframe-rediscovery"),
            "DiscoveryTimeoutChecks.cs", ((
        "            try { current = await DiscoverCoreAsync(binding.ConversationId, binding.OwnerClientId, token); }\n"
        "            catch (Exception error) when (externalPeer && error is OperationCanceledException or IOException)\n"
        "            {\n"
        "                return PreFrameDeferral(error is IOException ? \"rediscovery_io\"\n"
        "                    : token.IsCancellationRequested ? \"attempt_cancelled\" : \"rediscovery_timeout\");\n"
        "            }\n",
        "            current = await DiscoverCoreAsync(binding.ConversationId, binding.OwnerClientId, token);\n",
    ),), failure_check="DiscoveryTimeoutChecks.cs: CODEX_PREFRAME_REDISCOVERY_DEFERS: a timed-out owner rediscovery defers with nothing written and its closed connection named"),
    Witness("native-r1-preframe-reservation-early", "desktopadapter", "desktop", ("--discovery-timeout-case", "preframe-token"),
            "DiscoveryTimeoutChecks.cs", ((
        "            if (externalPeer && token.IsCancellationRequested) return PreFrameDeferral(\"attempt_cancelled\");\n"
        "            token.ThrowIfCancellationRequested();\n"
        "            var uncertain = new DesktopSubmissionResult(DesktopSubmissionOutcome.Uncertain, ErrorCode: \"submission_unconfirmed\");\n"
        "            // Reserve before the first write. A partial write or lost response is never retried automatically.\n"
        "            receipts.Add(messageId, (binding.ConversationId, digest, uncertain));\n",
        "            var uncertain = new DesktopSubmissionResult(DesktopSubmissionOutcome.Uncertain, ErrorCode: \"submission_unconfirmed\");\n"
        "            // Reserve before the first write. A partial write or lost response is never retried automatically.\n"
        "            receipts.Add(messageId, (binding.ConversationId, digest, uncertain));\n"
        "            if (externalPeer && token.IsCancellationRequested) return PreFrameDeferral(\"attempt_cancelled\");\n"
        "            token.ThrowIfCancellationRequested();\n",
    ),), failure_check="DiscoveryTimeoutChecks.cs: CODEX_PREFRAME_TOKEN_DEFERS_OPEN: a pre-frame deferral reserves no message ID, so the same-ID retry submits once"),
    Witness("native-r1-plaintext-preframe-defers", "desktopadapter", "desktop", ("--discovery-timeout-case", "plaintext-preframe"),
            "DiscoveryTimeoutChecks.cs", ((
        "            catch (Exception error) when (externalPeer && error is OperationCanceledException or IOException)\n",
        "            catch (Exception error) when (error is OperationCanceledException or IOException)\n",
    ),), failure_check="DiscoveryTimeoutChecks.cs: CODEX_PLAINTEXT_PREFRAME_UNCHANGED: the plaintext path keeps raising a timed-out rediscovery and never defers"),
    # Deliberately NOT a witness here: the post-write timeout. Any mutant that lets it enter the pre-frame retry branch also
    # breaks the EXISTING desktop checks "timeout never treated as safe to resend." and "timeout retry returns original
    # uncertain receipt." (Program.cs, both paths, before the --existing-tests-only cut-off), and this runner can grade a
    # desktop named overlap only after the desktop suite prints PASS lines, has unique labels per path and reports RESULT=FAIL
    # (it does none of these today). Lane N round 1 grades that mutant with its own retained-output driver instead, which
    # runs only the focused one-check case (marathon-1106 evidence: lanes/N/r01/killers/postframe_timeout_killer.py;
    # CODEX_POSTFRAME_TIMEOUT_STAYS_UNCERTAIN in DiscoveryTimeoutChecks.cs is its label).
    # ---- lane 1108-n ----
    # N-broker-native-eligibility-reason-01: the pipe listing decides before any pipe is created, and a cancelled caller sees its
    # cancellation. RouterPresenceChecks.cs passes a listing and a pipe factory that throws a sentinel, so no mutant run lists,
    # creates or connects to a real pipe; it stops at its first failure, so each mutant fails its own label. Its checks run after
    # the --existing-tests-only cut-off. Re-pointed after Codex's review 007 (codex_endpoint_not_listed; cancellation added).
    Witness("lane1108n-endpoint-not-listed-unchecked", "desktop", "desktop", ("--router-presence-only",), "RouterPresenceChecks.cs", ((
        "        if (routerListed() == false)\n", "        if (routerListed() == false && false)\n",
    ),), failure_check="CODEX_ENDPOINT_NOT_LISTED_NAMED: an endpoint the pipe listing does not show refuses codex_endpoint_not_listed before any pipe is created"),
    Witness("lane1108n-router-listing-failure-refused", "desktop", "desktop", ("--router-presence-only",), "RouterPresenceChecks.cs", ((
        "        if (routerListed() == false)\n", "        if (routerListed() != true)\n",
    ),), failure_check="CODEX_ENDPOINT_LISTING_FAILED_CONNECTS: a listing that failed goes on to the pipe connect, never to a refusal"),
    Witness("lane1108n-router-listing-case-sensitive", "desktop", "desktop", ("--router-presence-only",), "RouterPresenceChecks.cs", ((
        "            ? path[9..] : path, name, StringComparison.OrdinalIgnoreCase));",
        "            ? path[9..] : path, name, StringComparison.Ordinal));",
    ),), failure_check="CODEX_ENDPOINT_LISTING_MATCH: only the exact codex-ipc pipe name, in any letter case, counts as listed"),
    Witness("lane1108n-endpoint-precancel-ignored", "desktop", "desktop", ("--router-presence-only",), "RouterPresenceChecks.cs", ((
        "        token.ThrowIfCancellationRequested();\n        if (routerListed() == false)\n",
        "        if (routerListed() == false)\n",
    ),), failure_check="CODEX_ENDPOINT_PRECANCELLED: an already-cancelled call ends cancelled before any listing or pipe"),
    Witness("lane1108n-endpoint-cancel-after-listing-ignored", "desktop", "desktop", ("--router-presence-only",), "RouterPresenceChecks.cs", ((
        '            token.ThrowIfCancellationRequested();\n            throw new DesktopAdapterException("codex_endpoint_not_listed");\n',
        '            throw new DesktopAdapterException("codex_endpoint_not_listed");\n',
    ),), failure_check="CODEX_ENDPOINT_CANCELLED_DURING_LISTING: a call cancelled while the listing ran ends cancelled, never as an endpoint not listed"),
)


def utc_now() -> str:
    return datetime.now(timezone.utc).isoformat()


def sha256(raw: bytes) -> str:
    return hashlib.sha256(raw).hexdigest()


def refuse_links(path: Path) -> None:
    """Check only this explicit path and its parents, never a directory tree."""
    for item in (path, *path.parents):
        try:
            metadata = item.lstat()
        except FileNotFoundError:
            continue
        # is_junction arrived in Python 3.12. The Windows reparse flag also covers junctions on
        # supported 3.10/3.11 interpreters and tags other than a symbolic link or a mount point.
        if stat.S_ISLNK(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & 0x400:
            raise RuntimeError("Linked mutation/evidence path refused: " + str(item))


def read_source(relative: str) -> bytes:
    path = ROOT / relative
    refuse_links(path)
    return path.read_bytes()


def restore_owned_sources(root: Path, original: dict[str, bytes], current: dict[str, bytes]) -> None:
    """Restore every owned file before reporting conflicts, without recreating absent sources.

    These checks catch a path replaced since the initial capture, but are not an atomic defence
    against a hostile concurrent rename. Run mutation harnesses in their reserved worktree.
    """
    left = []
    for relative, raw_original in original.items():
        path = root / relative
        try:
            refuse_links(path)
            raw = path.read_bytes()
        except (OSError, RuntimeError) as error:
            left.append(relative + " (unreadable or linked: " + type(error).__name__ + ")")
            continue
        if raw not in (raw_original, current[relative]):
            left.append(relative + " (differs from original and owned mutation)")
            continue
        try:
            if raw != raw_original:
                refuse_links(path)
                path.write_bytes(raw_original)
        except (OSError, RuntimeError) as error:
            left.append(relative + " (could not be restored: " + type(error).__name__ + ")")
    if left:
        raise RuntimeError("Source not restored; manual recovery required: " + "; ".join(left))


def replace_exact(raw: bytes, before: str, after: str, expected_count: int = 1) -> bytes:
    newline = "\r\n" if b"\r\n" in raw else "\n"
    old = before.replace("\n", newline).encode("utf-8")
    new = after.replace("\n", newline).encode("utf-8")
    if raw.count(old) != expected_count:
        raise RuntimeError(f"Mutation anchor did not match its exact expected occurrence count: expected {expected_count}, "
                           f"found {raw.count(old)}: {before[:80]!r}")
    return raw.replace(old, new, expected_count)


def mutated_source(witness: "Witness", raw: bytes) -> bytes:
    """A witness's replacements applied IN ORDER to raw, each against its expected count: Runner.mutate writes exactly
    this, and --check computes exactly this in memory, so the two cannot count an anchor differently."""
    changed = raw
    for index, (before, after) in enumerate(witness.replacements):
        expected = witness.replacement_counts[index] if witness.replacement_counts else 1
        changed = replace_exact(changed, before, after, expected)
    return changed


def check_failure_labels(selected, *, applying=False) -> int:
    valid = True
    for witness in selected:
        reason = FILE_ONLY_FAILURES.get(witness.name)
        label = witness.failure_check
        if witness.failure_check_provenance == "disputed_source_review":
            print(f"DISPUTED_FAILURE_CHECK {witness.name}: original failure transcript required")
            if applying or label is not None or reason:
                valid = False
        elif reason and label is None:
            print(f"FILE_ONLY {witness.name}: {reason}")
        elif reason:
            print(f"STALE_FILE_ONLY_EXCEPTION {witness.name}: a named assertion is now provided")
            valid = False
        elif not isinstance(label, str) or not label or label != label.strip() or len(label.splitlines()) != 1:
            print(f"MISSING_FAILURE_CHECK {witness.name}: expected one nonempty assertion line")
            valid = False
    return 0 if valid else 1


def failure_evidence_summary(selected, completed):
    """Keep catalogue evidence separate from evidence actually produced in this invocation."""
    pending = {item.name for item in selected if item.failure_check_provenance is not None}
    fired = {row["name"] for row in completed if row["verdict"] == "FIRED"}
    corpus = {item.name for item in WITNESSES if item.failure_check_provenance is not None}
    return {"catalogueWithoutOriginalRun": len(corpus), "catalogueRemainingWithoutOriginalRun": len(corpus - fired),
            "selected": len(selected), "selectedFileOnly": sum(w.name in FILE_ONLY_FAILURES for w in selected),
            "completed": len(completed), "fired": len(fired),
            "fileOnly": sum(row["verdict"] == "FILE_ONLY" for row in completed),
            "selectedWithoutOriginalRun": len(pending), "remainingWithoutOriginalRun": len(pending - fired)}


def check_anchors(selected) -> int:
    """N-bd-int-w3-15 (S-012, marathon-1106 DECISIONS 121): every witness's anchors counted as --apply will meet them,
    through mutated_source on the source's current bytes; nothing is built, written or started. A rewritten anchor used
    to be noticed only by an --apply run. Also refused here, as --apply would refuse them: a source key with no file, a
    source whose rebuilt artefact is unknown, a family with no test project, and counts that do not pair with the
    replacements. 1 on any such witness; the last line is the summary the offline runner requires."""
    bad = 0
    for witness in selected:
        relative = SOURCES.get(witness.source)
        if relative is None or not (ROOT / relative).is_file():
            print(f"NO_SOURCE {witness.name}: {witness.source} ({relative})")
            bad += 1
            continue
        if witness.family not in PROJECTS:
            print(f"UNKNOWN_FAMILY {witness.name}: {witness.family}")
            bad += 1
            continue
        if witness.replacement_counts and len(witness.replacement_counts) != len(witness.replacements):
            print(f"STALE {witness.name}: {len(witness.replacements)} replacements but {len(witness.replacement_counts)} counts")
            bad += 1
            continue
        try:
            mutation_artifact(witness.source)
            mutated_source(witness, (ROOT / relative).read_bytes())
        except RuntimeError as error:
            print(f"STALE {witness.name}: {error}")
            bad += 1
    print(f"{len(selected)} witnesses, {bad} stale")
    return 1 if bad else 0


class Runner:
    def __init__(self, evidence: Path) -> None:
        self.evidence = evidence
        self.original = {relative: read_source(relative) for relative in SOURCES.values()}
        self.owned_current = dict(self.original)
        self.serial = 0
        self.steps: list[dict] = []
        self.built_artifacts: dict[str, dict] = {}
        self.mutation_attempted = False
        backups = []
        for index, (relative, raw) in enumerate(self.original.items(), start=1):
            name = f"source-{index:02d}.bytes"
            with (self.evidence / name).open("xb") as stream:
                stream.write(raw)
                stream.flush()
                os.fsync(stream.fileno())
            backups.append({"relativeSource": relative, "backupName": name,
                            "bytes": len(raw), "sha256": sha256(raw)})
        # Persist all original uncommitted bytes before any build or mutation.
        # A host crash can skip finally; recovery must remain an explicit action.
        with (self.evidence / "source-backups.json").open("x", encoding="utf-8") as manifest:
            json.dump({"schema": 1, "sources": backups}, manifest, indent=2)
            manifest.write("\n")
            manifest.flush()
            os.fsync(manifest.fileno())

    def expect_restored(self) -> None:
        for relative, original in self.original.items():
            if read_source(relative) != original:
                raise RuntimeError("Source is not at its exact initial bytes: " + relative)

    def mutate(self, witness: Witness) -> None:
        self.expect_restored()
        relative = SOURCES[witness.source]
        changed = mutated_source(witness, self.original[relative])
        self.owned_current[relative] = changed
        self.mutation_attempted = True
        refuse_links(ROOT / relative)
        (ROOT / relative).write_bytes(changed)

    def restore(self) -> None:
        restore_owned_sources(ROOT, self.original, self.owned_current)
        self.expect_restored()
        self.owned_current = dict(self.original)

    @staticmethod
    def stop_owned_tree(process: subprocess.Popen) -> None:
        if process.poll() is not None:
            return
        # The Popen handle remains owned/open, so this is only our exact child
        # lifetime. Never target a pre-existing application or regression PID.
        if os.name == "nt":
            stopped = subprocess.run(
                ["taskkill", "/PID", str(process.pid), "/T", "/F"],
                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                timeout=20, check=False,
            )
            if stopped.returncode != 0 and process.poll() is None:
                raise RuntimeError("Could not stop the timed-out owned build/test tree.")
        else:
            process.kill()
        process.wait(timeout=20)

    def invoke(self, label: str, args: list[str], timeout: int) -> dict:
        self.serial += 1
        stem = f"{self.serial:03d}-{label}"
        stdout_path, stderr_path = self.evidence / (stem + ".out"), self.evidence / (stem + ".err")
        command = ["pwsh", "-NoProfile", "-File", str(WRAPPER.relative_to(ROOT)), *args]
        entry = {"label": label, "command": command, "stdout": stdout_path.name,
                 "stderr": stderr_path.name, "startedUtc": utc_now()}
        start = time.monotonic()
        print("RUN " + label, flush=True)
        with stdout_path.open("xb") as out, stderr_path.open("xb") as err:
            process = subprocess.Popen(command, cwd=ROOT, stdin=subprocess.DEVNULL, stdout=out, stderr=err)
            entry["ownedPid"] = process.pid
            try:
                entry["exitCode"] = process.wait(timeout=timeout)
            except BaseException:
                self.stop_owned_tree(process)
                entry["interrupted"] = True
                raise
            finally:
                entry["elapsedSeconds"] = round(time.monotonic() - start, 3)
                self.steps.append(entry)
        from mutation_process import decode_output
        for path in (stdout_path, stderr_path):
            if path.stat().st_size > 64 * 1024 * 1024:
                raise RuntimeError("Owned mutation evidence exceeded its output bound.")
        entry["output"] = decode_output(stdout_path.read_bytes()) + "\n" + decode_output(stderr_path.read_bytes())
        print(f"EXIT {label}: {entry['exitCode']}", flush=True)
        return entry

    def build(self, family: str, label: str) -> None:
        before = artifact_snapshot(family, missing_ok=True)
        started_ns = time.time_ns()
        # Restore first, as build.ps1 does before its clean (N-audit-20261029-17). obj/project.assets.json names the
        # package folder of the restore that wrote it, and a passing isolated gate restores these projects into its
        # private dotnet home and then releases that home, so the --no-restore build read a folder that no longer
        # existed and failed with NETSDK1064 before any witness ran (measured 2026-10-29 on the worker project). A
        # restore under this run's environment rewrites the assets for its own folder and is a no-op once they do.
        # It stays a separate step: inside the build, -warnaserror would turn a NuGet warning into a failed build.
        restored = self.invoke(label + "-restore", ["dotnet", "restore", PROJECTS[family], "--disable-build-servers"], 600)
        if restored["exitCode"] != 0:
            raise RuntimeError("Restore before a healthy/mutant build failed; this is not a killed reporting mutation: " + label)
        result = self.invoke(label, ["dotnet", "build", PROJECTS[family], "-c", "Release", "--no-restore",
                                    "--no-incremental", "--disable-build-servers", "-warnaserror", "-p:UseSharedCompilation=false"], 600)
        if result["exitCode"] != 0:
            raise RuntimeError("Healthy/mutant build failed; this is not a killed reporting mutation: " + label)
        after = artifact_snapshot(family)
        require_rebuilt_artifacts(before, after, started_ns)
        self.built_artifacts[family] = after
        result["artifactBuildProof"] = {"startedNs": started_ns, "before": before, "after": after,
                                        "sourceSha256": {relative: sha256(read_source(relative)) for relative in self.owned_current}}
        for name, identity in after.items():
            print(f"ARTIFACT-BUILD-WITNESS {label} {name} SHA256={identity['sha256']} MTimeNs={identity['mtimeNs']}", flush=True)

    def test(self, family: str, label: str, args: tuple[str, ...], *, failure_file: str | None = None,
             existing: bool = False, focused: bool = False, expected_assertions: int | None = None,
             named_failures: tuple[str, ...] = (), failure_check: str | None = None,
             timeout: int | None = None) -> dict:
        expected_artifacts = self.built_artifacts.get(family)
        if expected_artifacts is None or artifact_snapshot(family) != expected_artifacts:
            raise RuntimeError("PIN_EXECUTION_ARTIFACTS_DIFFER_FROM_BUILD: " + label)
        if timeout is None:
            full_worker_regression = family == "worker" and args == ("--existing-tests-only",)
            timeout = WORKER_EXISTING_TIMEOUT_SECONDS if full_worker_regression else TEST_TIMEOUT_SECONDS
        result = self.invoke(label, ["dotnet", str(ASSEMBLIES[family].relative_to(ROOT)), *args], timeout)
        output = result["output"]
        if artifact_snapshot(family) != expected_artifacts:
            raise RuntimeError("PIN_EXECUTION_ARTIFACTS_CHANGED_DURING_TEST: " + label)
        result["executedArtifactProof"] = expected_artifacts
        if failure_file is not None:
            if result["exitCode"] != 1 or failure_file not in output:
                raise RuntimeError("Mutation did not fail cleanly with exit 1 in its specific new test file: " + label)
            if failure_check is not None:
                failed = re.findall(r"(?m)^System\.InvalidOperationException: ([^\r\n]+)", output)
                if "RESULT=FAIL" not in output.splitlines() or failed != [failure_check]:
                    raise RuntimeError("PIN_INTENDED_ASSERTION_REQUIRED: " + label)
                result["failedCheck"] = failure_check
            result["expectedFailureFile"] = failure_file
            result["expectedOutcome"] = "new_test_failed"
        elif named_failures:
            # A witness's own named overlap with the existing suite. Check() throws at the first failed check, so exactly
            # one failure is reported and it must be the first named one: a pass, an unnamed or a later named check, any
            # other exception, or a second one is refused.
            lines = [line.rstrip() for line in output.splitlines()]
            prefix = "System.InvalidOperationException: "
            failed = [line[len(prefix):] for line in lines if line.startswith(prefix)]
            if result["exitCode"] != 1 or "RESULT=FAIL" not in lines or failed != [named_failures[0]]:
                raise RuntimeError("Existing regressions did not fail at exactly the witness's first named check: " + label)
            result["expectedOutcome"] = "named_existing_failure"
            result["failedCheck"] = failed[0]
            result["passedBeforeFailure"] = sum(line.startswith("PASS: ") for line in lines)
        else:
            if result["exitCode"] != 0:
                raise RuntimeError("A required healthy or existing regression test failed: " + label)
            result["expectedOutcome"] = "pass"
            matches = re.findall(r"(?:RESULT=PASS assertions=|checks passed: )(\d+)", output)
            result["assertions"] = int(matches[-1]) if matches else None
            if existing and result["assertions"] != EXISTING_COUNTS[family]:
                raise RuntimeError("Existing-test assertion inventory changed unexpectedly: " + label)
            if focused and result["assertions"] != FOCUSED_COUNTS[family]:
                raise RuntimeError("Focused diagnostic assertion inventory changed unexpectedly: " + label)
            if expected_assertions is not None and result["assertions"] != expected_assertions:
                raise RuntimeError("Focused concurrency assertion inventory changed unexpectedly: " + label)
        for name, identity in expected_artifacts.items():
            print(f"ARTIFACT-EXECUTION-WITNESS {label} {name} SHA256={identity['sha256']} MTimeNs={identity['mtimeNs']}", flush=True)
        return result

    def healthy(self, prefix: str, families: tuple[str, ...], witnesses: tuple[Witness, ...]) -> None:
        for family in families:
            self.build(family, prefix + "-build-" + family)
        for family in families:
            self.test(family, prefix + "-new-" + family, ("--pin-diagnostics-only",), focused=True)
            existing = self.test(family, prefix + "-existing-" + family, ("--existing-tests-only",), existing=True)
            # Each check a witness may fail while mutated is one real existing check, passing once by name when healthy.
            lines = [line.rstrip() for line in existing["output"].splitlines()]
            for witness in WITNESSES:
                for check in witness.allowed_existing_failures if witness.family == family else ():
                    if lines.count("PASS: " + check) != 1:
                        raise RuntimeError("A named existing failure is not one passing existing check: " + witness.name)
        if "worker" in families:
            self.test("worker", prefix + "-deferred-claim", ("--deferred-claim-only",), expected_assertions=4)
        # Every group a selected mutant will grade must first be green on these exact healthy sources.
        # The diagnostic and existing cuts do not necessarily register later focused groups.
        seen = {(family, args) for family in families
                for args in (("--pin-diagnostics-only",), ("--existing-tests-only",))}
        if "worker" in families:
            seen.add(("worker", ("--deferred-claim-only",)))
        for witness in witnesses:
            group = (witness.family, witness.test_args)
            if group in seen:
                continue
            seen.add(group)
            # The healthy, unfiltered Worker took 396 seconds on the post-release checkout.
            timeout = HEALTHY_FULL_WORKER_TIMEOUT_SECONDS if group == ("worker", ()) else TEST_TIMEOUT_SECONDS
            healthy = self.test(witness.family, prefix + "-witness-group-" + str(len(seen)), witness.test_args,
                                timeout=timeout)
            if not healthy.get("assertions") or healthy["assertions"] < 1:
                raise RuntimeError("Selected witness group proved no healthy assertions: " + witness.name)

    def claude_reporting_checks(self, witness: Witness) -> list[dict]:
        scenarios = {"early-reject": None, "unsupported-version": witness.failure_check, **CLAUDE_OTHER_REPORTING_CHECKS}
        checks = []
        for scenario, expected_check in scenarios.items():
            outcome = self.test("worker", witness.name + "-" + scenario, ("--claude-pin-diagnostics-case", scenario),
                                failure_file=None if scenario == "early-reject" else witness.failure_file,
                                failure_check=expected_check)
            checks.append({"scenario": scenario, "exitCode": outcome["exitCode"], "expectedOutcome": outcome["expectedOutcome"],
                           "expectedFailureCheck": expected_check, "failedCheck": outcome.get("failedCheck")})
        return checks

    def witness(self, witness: Witness, healthy_artifacts: dict) -> dict:
        record = {"name": witness.name, "classification": witness.kind, "source": SOURCES[witness.source], "checks": []}
        record["catalogueFailureCheckProvenance"] = witness.failure_check_provenance
        if witness.name in FILE_ONLY_FAILURES:
            record["assertionOutcome"] = "not_graded"
            record["unnamedFailureReason"] = FILE_ONLY_FAILURES[witness.name]
        dependency = mutation_artifact(witness.source)
        # Source is restored between rows, but the family's output still holds the previous row's build.
        baseline_artifact = healthy_artifacts[dependency]
        relative = SOURCES[witness.source]
        source_before = (ROOT / relative).stat().st_mtime_ns
        self.mutate(witness)
        try:
            record["mutatedSourceProof"] = {"beforeSha256": sha256(self.original[relative]),
                                            "afterSha256": sha256(read_source(relative)),
                                            "beforeMtimeNs": source_before,
                                            "afterMtimeNs": (ROOT / relative).stat().st_mtime_ns}
            self.build(witness.family, witness.name + "-build")
            changed_artifact = self.built_artifacts[witness.family][dependency]
            if changed_artifact["sha256"] == baseline_artifact["sha256"]:
                raise RuntimeError("PIN_MUTATED_DEPENDENCY_UNCHANGED: " + dependency)
            record["mutatedDependencyProof"] = {"name": dependency, "before": baseline_artifact, "after": changed_artifact}
            if witness.name == "claude-reporting":
                record["checks"] = self.claude_reporting_checks(witness)
            else:
                outcome = self.test(witness.family, witness.name + "-new", witness.test_args,
                                    failure_file=witness.failure_file, failure_check=witness.failure_check)
                record["checks"].append({"exitCode": outcome["exitCode"], "expectedOutcome": outcome["expectedOutcome"],
                                         "failedCheck": outcome.get("failedCheck")})
            if witness.kind == "concurrency":
                record["existingRegression"] = {"runWhileMutated": False,
                    "reason": "This witness intentionally restores the known legacy deferred-claim race; existing checks run after source restoration."}
            elif witness.allowed_existing_failures:
                old = self.test(witness.family, witness.name + "-existing", ("--existing-tests-only",),
                                named_failures=witness.allowed_existing_failures)
                # Said on every run: the suite stopped at the named check, so the checks after it ran only when healthy.
                not_run = EXISTING_COUNTS[witness.family] - old["passedBeforeFailure"] - 1
                print(f"NOTE {witness.name}: existing suite failed only at its first named check; "
                      f"{not_run} later existing checks run only in the healthy phases.", flush=True)
                record["existingRegression"] = {"runWhileMutated": True, "exitCode": old["exitCode"],
                    "allowedFailures": list(witness.allowed_existing_failures), "failedCheck": old["failedCheck"],
                    "passedBeforeFailure": old["passedBeforeFailure"], "notRunWhileMutated": not_run,
                    "requiredAfterRestoration": f"restored-existing-{witness.family}: all {EXISTING_COUNTS[witness.family]} "
                                                "checks pass, each named one by name"}
            else:
                old = self.test(witness.family, witness.name + "-existing", ("--existing-tests-only",), existing=True)
                record["existingRegression"] = {"runWhileMutated": True, "exitCode": old["exitCode"], "assertions": old["assertions"]}
            record["verdict"] = "FILE_ONLY" if witness.name in FILE_ONLY_FAILURES else "FIRED"
            return record
        finally:
            self.restore()


def final_artifacts(families) -> dict:
    """Each family's artefacts as they are on disk now, each family read on its own, so whatever went wrong before, the
    record says what the bin folders hold (N-shared-runner-exit-paths-01). A file that is not there is recorded as
    {"state": "missing"} and a family that cannot be read as {"state": "unreadable", "error": ...}, never left out."""
    result = {}
    for family in families:
        try:
            snapshot = artifact_snapshot(family, missing_ok=True)
            result[family] = {name: ({"state": "missing"} if identity is None else identity) for name, identity in snapshot.items()}
        except BaseException as error:
            result[family] = {"state": "unreadable", "error": type(error).__name__ + ": " + str(error)}
    return result


def artifacts_match(baseline: dict, final: dict) -> bool:
    for family, components in baseline.items():
        current = final.get(family) or {}
        for name, identity in components.items():
            observed = current.get(name)
            if not isinstance(observed, dict) or observed.get("sha256") != identity["sha256"]:
                return False
    return True


def finish_run(runner, report: dict, families, selected, interrupted: bool, baseline_artifacts) -> bool:
    """main()'s exit path, one guarded action at a time; True when any of them failed. The sources first (a rebuild of
    sources not at their initial bytes is refused); then the restored rebuild: the healthy build and regression run, or
    after an interrupt the build alone, so a mutant's DLLs are not left behind; then, on every path, the artefacts'
    identities, compared with the healthy baseline build when there was one; then the steps."""
    failed = False
    restored = False
    try:
        runner.restore()
        restored = True
    except BaseException as error:
        failed = True
        report["sourceRestoreError"] = type(error).__name__ + ": " + str(error)
    report["sourceBytesRestored"] = restored
    try:
        report["sourceSha256After"] = {relative: sha256(read_source(relative)) for relative in runner.original}
    except BaseException as error:
        failed = True
        report["sourceSha256AfterError"] = type(error).__name__ + ": " + str(error)
    rebuilt = False
    if not restored:
        report["restoredBuild"] = "REFUSED: the sources are not at their initial bytes, so a rebuild would build what is there"
    elif interrupted and not getattr(runner, "mutation_attempted", True):
        report["restoredBuild"] = "NOT_NEEDED: interrupted before any mutation was written"
    elif interrupted:
        try:
            for family in families:
                runner.build(family, "interrupted-restore-build-" + family)
            rebuilt = True
            report["restoredBuild"] = "REBUILT_AFTER_INTERRUPT: built only, no regression run after an interrupt"
        except BaseException as error:
            failed = True
            report["restoredBuild"] = "FAILED: " + type(error).__name__ + ": " + str(error)
    else:
        try:
            runner.healthy("restored", families, selected)
            rebuilt = True
            report["restoredBuildAndRegression"] = "PASS"
        except BaseException as error:
            failed = True
            report["restorationOrFinalCheckError"] = type(error).__name__ + ": " + str(error)
    report["finalArtifacts"] = final_artifacts(families)
    report["finalArtifactsMatchBaseline"] = None if baseline_artifacts is None else artifacts_match(baseline_artifacts, report["finalArtifacts"])
    if rebuilt and report["finalArtifactsMatchBaseline"] is False:
        failed = True
        report["finalArtifactsError"] = "RESTORED_ARTIFACT_MISMATCH: the rebuilt artefacts differ from the healthy baseline build"
    try:
        report["steps"] = [{key: value for key, value in step.items() if key != "output"} for step in runner.steps]
    except BaseException as error:
        failed = True
        report["stepsError"] = type(error).__name__ + ": " + str(error)
    return failed


def write_report(evidence: Path, report: dict) -> bool:
    """results.json, or, when it cannot be written, the same report on stdout after a REPORT_WRITE_FAILED line: the report
    is the run's only record, and its write was the one action whose failure lost it."""
    text = json.dumps(report, indent=2, default=str) + "\n"
    try:
        (evidence / "results.json").write_text(text, encoding="utf-8")
        return True
    except BaseException as error:
        print("REPORT_WRITE_FAILED " + type(error).__name__ + ": " + str(error) + "; the report follows", flush=True)
        # The printed report is the record now, and the run exits 1, so it must not say PASS (Codex's review, finding 2).
        report["reportWriteError"] = type(error).__name__ + ": " + str(error)
        if report.get("verdict") == "PASS":
            report["verdict"] = "FAIL"
        print(json.dumps(report, indent=2, default=str), flush=True)
        return False


def release_lock(lock: int, lock_path: Path, report: dict) -> bool:
    """Close and remove the run lock, each guarded on its own, and record the outcome in the report BEFORE it is written:
    a lock left behind fails the run, so the saved verdict and the printed summary must say so too. The lock used to be
    released after the report was saved, which kept a PASS on disk and on the console for a run that exited 1 with its
    lock still there (Codex's review of lane 1108-t, finding 2)."""
    errors = []
    for action, release in (("close", lambda: os.close(lock)), ("unlink", lock_path.unlink)):
        try:
            release()
        except BaseException as error:
            errors.append(f"{action}: {type(error).__name__}: {error}")
            print(f"LOCK_RELEASE_FAILED {action}: {type(error).__name__}: {error}", flush=True)
    report["lockReleased"] = not errors
    if errors:
        report["lockReleaseErrors"] = errors
    return not errors


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--apply", action="store_true", help="Run serial builds and temporary reporting-only mutations.")
    parser.add_argument("--case", action="append", choices=[item.name for item in WITNESSES],
                        help="Select an explicit witness; repeat to select more than one.")
    parser.add_argument("--output", type=Path, help="A new artifacts/pin-diagnostic-mutations-<label> evidence directory.")
    parser.add_argument("--check", action="store_true",
                        help="Count every witness's anchors in order, in memory, as --apply meets them; builds and writes nothing.")
    args = parser.parse_args()
    if args.check:
        # Every witness or none, as hygiene's --check and mutate-selftest-guards.py --check-patterns: a selection would print
        # the same summary the offline row accepts for the whole inventory (N-bd-int-w3-16).
        if args.apply or args.case or args.output is not None:
            raise SystemExit("--check reads every witness; it cannot be combined with --apply, --case or --output")
        label_status = check_failure_labels(WITNESSES)
        return check_anchors(WITNESSES) or label_status
    selected = [item for item in WITNESSES if not args.case or item.name in args.case]
    families = tuple(family for family in PROJECTS if any(item.family == family for item in selected))
    if not args.apply:
        print(json.dumps({"mode": "plan_only", "buildsStarted": False, "sourcesChanged": False,
                          "selectedFamilies": families, "expectedFailureExitCode": 1,
                          "witnesses": [{"name": item.name, "source": SOURCES[item.source],
                                         "testArgs": item.test_args, "replacements": item.replacements,
                                         "replacementCounts": item.replacement_counts,
                                         "classification": item.kind, "newFailureFile": item.failure_file,
                                         "expectedFailureCheck": item.failure_check,
                                         "catalogueFailureCheckProvenance": item.failure_check_provenance,
                                         "existingAssertions": EXISTING_COUNTS[item.family] if item.kind == "reporting" else None,
                                         "allowedExistingFailures": list(item.allowed_existing_failures)}
                                        for item in selected]}, indent=2))
        return 0
    initial_counts = failure_evidence_summary(selected, ())
    print(json.dumps({"phase": "selection", **initial_counts}), flush=True)
    if check_failure_labels(selected, applying=True):
        return 1
    artifacts = ROOT / "artifacts"
    evidence = args.output or artifacts / ("pin-diagnostic-mutations-" + uuid.uuid4().hex[:12])
    if not evidence.is_absolute():
        evidence = ROOT / evidence
    refuse_links(evidence)
    evidence = evidence.resolve()
    if evidence.parent != artifacts.resolve() or not re.fullmatch(r"pin-diagnostic-mutations-[A-Za-z0-9-]{1,80}", evidence.name):
        raise ValueError("Evidence must be a new artifacts/pin-diagnostic-mutations-<label> directory.")
    artifacts.mkdir(exist_ok=True)
    lock_path = artifacts / ".pin-diagnostics-mutation.lock"
    refuse_links(lock_path)
    report = {"schema": 1, "startedUtc": utc_now(),
              "sourceBackupsManifest": "source-backups.json", "focusedAssertions": FOCUSED_COUNTS,
              "existingAssertions": EXISTING_COUNTS, "deferredClaimAssertions": 4, "selectedFamilies": families,
              "expectedFailureExitCode": 1, "witnesses": [], "verdict": "INCOMPLETE"}
    report["catalogueFailureCheckProvenance"] = {w.name: w.failure_check_provenance for w in selected
                                                 if w.failure_check_provenance is not None}
    runner = None
    failed = False
    interrupted = False
    baseline_artifacts = None
    evidence_created = False
    lock = os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    try:
        os.write(lock, (str(os.getpid()) + "\n").encode("ascii"))
        report["evidence"] = evidence.relative_to(ROOT.resolve()).as_posix()
        evidence.mkdir(exist_ok=False)
        evidence_created = True
        try:
            runner = Runner(evidence)
            report["sourceSha256Before"] = {relative: sha256(raw) for relative, raw in runner.original.items()}
            runner.healthy("baseline", families, tuple(selected))
            baseline_artifacts = {family: dict(runner.built_artifacts[family]) for family in families}
            for witness in selected:
                report["witnesses"].append(runner.witness(witness, baseline_artifacts[witness.family]))
            report["verdict"] = "PASS"
        except BaseException as error:
            failed = True
            interrupted = isinstance(error, KeyboardInterrupt)
            report["error"] = type(error).__name__ + ": " + str(error)
            report["verdict"] = "INTERRUPTED" if interrupted else "FAIL"
        finally:
            # marathon-1106 DECISIONS 30 and 31 (N-shared-runner-exit-paths-01): every action from here on is guarded on its
            # own, so one that fails cannot skip the next, the artefacts' identities are recorded on every exit path, and the
            # report is written whatever happens. Restore and rebuild used to share one try (a failed rebuild recorded no
            # identities), an interrupt skipped the rebuild and left a mutant's DLLs, and a failed report write lost the run.
            if runner is None:
                # The constructor failed while it backed the sources up, so nothing was mutated or rebuilt; the families are
                # known, and their artefacts are recorded as on every other exit path (Codex's review, finding 1).
                report.update(finalArtifacts=final_artifacts(families), finalArtifactsMatchBaseline=None)
            elif finish_run(runner, report, families, tuple(selected), interrupted, baseline_artifacts):
                failed = True
    except BaseException:
        failed = True
        raise
    finally:
        if not release_lock(lock, lock_path, report):
            failed = True
        if failed and report["verdict"] == "PASS":
            report["verdict"] = "FAIL"
        # Only this run's new directory can receive a report, including when an exception is still unwinding.
        if evidence_created:
            report["finishedUtc"] = utc_now()
            report["failureEvidence"] = failure_evidence_summary(selected, report["witnesses"])
            if not write_report(evidence, report):
                failed = True
    # The verdict written, printed and returned agree: PASS only when nothing failed, the lock's release included.
    print(json.dumps({"verdict": report["verdict"], "witnesses": len(report["witnesses"]),
                      "failureEvidence": report["failureEvidence"],
                      "sourceBytesRestored": report.get("sourceBytesRestored", False),
                      "lockReleased": report.get("lockReleased", False),
                      "report": str(evidence / "results.json")}, indent=2), flush=True)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
