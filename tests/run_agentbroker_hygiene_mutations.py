"""Negative witnesses for the AgentBroker hygiene lane (AgentBroker next campaign, 2026-11-08).

List the witnesses without changing files or starting processes:
  python -X utf8 tests/run_agentbroker_hygiene_mutations.py

Run them, in a worktree nobody else is building, and keep the evidence:
  python -X utf8 tests/run_agentbroker_hygiene_mutations.py --apply --output artifacts/hygiene-mutations-<label>

Each witness changes one exact anchor (its occurrence count is asserted), rebuilds the owning test project with
--no-incremental, proves the mutated component DLL changed and was rebuilt after the mutation, runs its focused group,
and requires exit 1 with exactly its named check as the one failure. The original bytes are restored in finally and
verified by SHA-256; a final healthy rebuild must pass every group again. A missing or incorrect failure is unqualified and the run fails.
Known equivalent mutant, not a witness: the byte check in ValidateMessage (BrokerStore.cs) alone is subsumed by the one in
ValidMessageShape, which ValidateMessage calls first, so only the both-sites and load-only mutations can be killed.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
PROJECTS = {
    "core": ("tests/AgentBroker.Core.Tests/AgentBroker.Core.Tests.csproj", "tests/AgentBroker.Core.Tests/bin/Release/net10.0",
             "AgentBroker.Core.Tests.dll"),
    "worker": ("tests/AgentBroker.Worker.Tests/AgentBroker.Worker.Tests.csproj",
               "tests/AgentBroker.Worker.Tests/bin/Release/net10.0-windows", "AgentBroker.Worker.Tests.dll"),
    # 1.10.5 lane F: real paired nodes over mutual TLS on loopback (AttachmentFederationChecks).
    "network": ("tests/AgentBroker.Network.Tests/AgentBroker.Network.Tests.csproj",
                "tests/AgentBroker.Network.Tests/bin/Release/net10.0-windows", "AgentBroker.Network.Tests.dll"),
}
STORE = "src/AgentBroker.Core/BrokerStore.cs"
TOOLS = "tools/AgentBroker.Worker/BrokerTools.cs"
GUIDANCE = "tools/AgentBroker.Worker/BrokerRecoveryGuidance.cs"
CARD = "tools/AgentBroker.Worker/BrokerInstructions.cs"


@dataclass(frozen=True)
class Witness:
    name: str
    source: str
    project: str
    args: tuple[str, ...]
    replacements: tuple[tuple[str, str, int], ...]
    expected: str

    @property
    def component(self) -> str:
        if self.source.startswith("tools/AgentBroker.ClaudeAdapter/"):
            return "AgentBroker.ClaudeAdapter.dll"
        if self.source.startswith("tools/AgentBroker.CodexDesktopAdapter/"):
            return "AgentBroker.CodexDesktopAdapter.dll"
        if self.source == "modules/AgentBroker/Guide/agentbroker-guide.html":
            return "AgentBroker.Worker.Tests.dll"  # Embedded in this test build for parity with the served guide.
        if self.source.startswith("tests/AgentBroker.TestSupport/"):
            return PROJECTS[self.project][2]
        if self.source.startswith("tests/AgentBroker.Core.Tests/"):
            return "AgentBroker.Core.Tests.dll"
        if self.source.startswith("tests/AgentBroker.Network.Tests/"):
            return "AgentBroker.Network.Tests.dll"
        return "AgentBroker.Worker.Tests.dll" if self.source.startswith("tests/AgentBroker.Worker.Tests/") else "AgentBroker.Core.dll" if self.source.startswith("src/AgentBroker.Core/") else "AgentBroker.Worker.dll"


X1_GUARD = """            if (outcome == MessageStatus.Held && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)
                Fail("message_expired");
"""
X2_BRANCH = """            : m.Recipient.BrokerId != state.BrokerId
                ? $"was refused by the recipient's paired broker {m.Recipient.BrokerId} before delivery ({ended.Reason ?? "refused"})."
"""
TIMINGS = "src/AgentBroker.Core/BrokerStore.CommitTimings.cs"

# ---- 1.10.1 LocalOutputFile handle-owned publication (design v2 section 9, re-pinned to the implemented v2.1 file) ----
# Labels were first reasoned against LocalOutputFileChecks.cs, which stops at its first failure, then measured:
# all 46 FIRED at their labels in hygiene-mutations-localoutput2-20261109 (2026-11-09, sourcesRestored true).
# The failed first run is retained. Pre-screening corrected the first label for temp-proof-skipped and made
# handoff-null-cleanup-member compile before the authoritative run. Frozen recipes reproduce all recorded variants.
# Re-run the witnesses a new change can reach, selected with --case. Review the current session's test-tier
# authorization before repeating the full catalog; the prior result is not a reason to replay unaffected controls.
# Equivalent in bounds under v2.1, so deliberately not witnesses:
# - v2 W11/W12 (the held handle's reparse or directory attribute unchecked): step 2e re-walks canon from the held
#   component itself and refuses the same shapes with the same code.
# - 2e walking the typed parent instead of canon: the pin makes them differ in case only; when they differ, 2f either
#   refuses (a case-sensitive component) or proves every lookup in the chain case-insensitive, so both walks see the
#   same entries. LOCAL_OUTPUT_CANON_CHAIN_PLAIN therefore uses the ParentFinalPath seam, and its witness removes 2e.
# - RootDirectory left NULL with the bare leaf: MS-FSA 2.1.5.15.12 renames inside the temporary's own directory, which
#   the step-3 proof already pinned to the held one.
# - The STATUS_PENDING retention (`if (!pending) Marshal.FreeHGlobal(ioStatus);` made unconditional): no in-bounds input
#   makes a synchronous handle's rename return STATUS_PENDING, and RENAME_PENDING_REFUSED transforms the status AFTER a
#   real completed call, where freeing is correct. The decision itself reads only the returned NTSTATUS (v2.1 D2
#   correction), so there is no IO_STATUS_BLOCK clause left to mutate.
# - The temporary created at the DOS path instead of the volume GUID path: the same file on a frozen NTFS chain.
# - DangerousAddRef removed, FILE_FLAG_WRITE_THROUGH or FlushFileBuffers dropped, the IntPtr.Size guard, the outer
#   TypeLoadException conversion, the \\?\ prefix on long paths (LongPathsEnabled=1 here): not observable in bounds.
LOCAL = "tools/AgentBroker.Worker/LocalOutputFile.cs"
LOCAL_GROUP = ("--local-output-only",)
LOCAL_CHECKS = {
    "CANON_PIN_CASE": "LOCAL_OUTPUT_CANON_PIN_CASE: the held directory's final path pins the validated parent whatever case the user typed",
    "CANON_PIN_SHORT_NAME": "LOCAL_OUTPUT_CANON_PIN_SHORT_NAME: a final path that differs from the validated parent beyond case is refused",
    "CANON_PIN_PREFIX": "LOCAL_OUTPUT_CANON_PIN_PREFIX: only a long-path drive-letter final path can pin the parent",
    "FINAL_LEAF_CASE": "LOCAL_OUTPUT_FINAL_LEAF_CASE: a published leaf that differs only in case never matches, so a tunnel-cache rename is a safe refusal",
    "FINAL_LONGER_LEAF": "LOCAL_OUTPUT_FINAL_LONGER_LEAF: a longer final name never matches a shorter leaf",
    "FINAL_ROOT": "LOCAL_OUTPUT_FINAL_ROOT: an exact final path matches, directly under a volume root without a doubled separator too",
    "HELD_PLAIN": "LOCAL_OUTPUT_HELD_PLAIN: an owned plain directory opens as the held directory, proves local and pins its own path",
    "HELD_ANCESTOR_REPARSE": "LOCAL_OUTPUT_HELD_ANCESTOR_REPARSE: a held directory reached through an ancestor junction fails the pin",
    "ANCESTOR_REPARSE": "LOCAL_OUTPUT_ANCESTOR_REPARSE: a junction above the parent is refused invalid_output_path by Validate and Save and its target is untouched",
    "LOCAL_PROOF_UNAVAILABLE": "LOCAL_OUTPUT_LOCAL_PROOF_UNAVAILABLE: a held directory with no volume GUID path is refused invalid_output_path and nothing is created",
    "NOT_NTFS": "LOCAL_OUTPUT_NOT_NTFS: a held directory whose file system is not NTFS is refused invalid_output_path and nothing is created",
    "CANON_CHAIN_PLAIN": "LOCAL_OUTPUT_CANON_CHAIN_PLAIN: the canonical-chain re-walk refuses a reparse component above the held directory",
    "PUBLISH": "LOCAL_OUTPUT_PUBLISH: exact bytes, retention and listing after a handle-owned publication; the file reopens exclusively",
    "PUBLISH_BOUND": "LOCAL_OUTPUT_PUBLISH_BOUND: the temporary and the published file are proven at the held directory's volume GUID path plus their exact leaves",
    "HELD_DENIES_DELETE": "LOCAL_OUTPUT_HELD_DENIES_DELETE: while publishing, a delete-access open of the parent is a sharing violation; after return it succeeds",
    "CASE_VARIANT_PUBLISH": "LOCAL_OUTPUT_CASE_VARIANT_PUBLISH: a parent typed in another case over an all-insensitive canonical chain publishes",
    "CASE_SENSITIVE_REFUSED": "LOCAL_OUTPUT_CASE_SENSITIVE_REFUSED: a case-sensitive directory reached through a case-variant typed path is refused invalid_output_path and nothing is created",
    "CASE_SENSITIVE_EXACT": "LOCAL_OUTPUT_CASE_SENSITIVE_EXACT: the same case-sensitive directory typed exactly publishes",
    "CASE_SENSITIVE_ANCESTOR": "LOCAL_OUTPUT_CASE_SENSITIVE_ANCESTOR: a case-sensitive ancestor above an insensitive held directory typed in another case is refused invalid_output_path and nothing is created",
    "EXISTING_REFUSED": "LOCAL_OUTPUT_EXISTING_REFUSED: an existing destination is refused output_exists before any temporary is chosen",
    "TEMP_NAME_TAKEN": "LOCAL_OUTPUT_TEMP_NAME_TAKEN: a file already at the temporary name is refused and left byte-identical",
    "BEFORE_PUBLISH_FAILURE": "LOCAL_OUTPUT_BEFORE_PUBLISH_FAILURE: a failure before publication surfaces unchanged and the temporary is removed by POSIX delete through its handle",
    "CLEANUP_REPORTED": "LOCAL_OUTPUT_CLEANUP_REPORTED: a refused discard leaves the primary exception unchanged, reports temporary_not_removed and both exit-74 bodies carry it",
    "ERROR_BODY_UNCHANGED": "LOCAL_OUTPUT_ERROR_BODY_UNCHANGED: without a cleanup report both exit-74 bodies are byte-identical to 1.10.0, with no null member",
    "HANDOFF_CLI_CLEANUP": "LOCAL_OUTPUT_HANDOFF_CLI_CLEANUP: --handoff-prepare reports a refused discard as cleanup temporary_not_removed in its exit-74 JSON",
    "MCP_CLI_CLEANUP": "LOCAL_OUTPUT_MCP_CLI_CLEANUP: --mcp-call reports a refused discard as cleanup temporary_not_removed in its exit-74 JSON with the known response",
    "ATOMIC_NO_REPLACE": "LOCAL_OUTPUT_ATOMIC_NO_REPLACE: a destination created after flush wins, the refusal is output_exists and no temporary remains",
    "RENAME_FAILURE_TYPED": "LOCAL_OUTPUT_RENAME_FAILURE_TYPED: a non-collision rename status is IOException output_unavailable carrying the status and leaves nothing",
    "RENAME_PENDING_REFUSED": "LOCAL_OUTPUT_RENAME_PENDING_REFUSED: a STATUS_PENDING rename result is output_unavailable, never success, and leaves nothing",
    "FINAL_PATH_MISMATCH": "LOCAL_OUTPUT_FINAL_PATH_MISMATCH: a published file whose final path disagrees is removed by its own handle and a planted decoy is untouched",
    "TEMP_OUTSIDE_HELD": "LOCAL_OUTPUT_TEMP_OUTSIDE_HELD: a temporary not proven at the held directory is removed by its own handle and a planted decoy is untouched",
    "POST_CREATE_CHAIN": "LOCAL_OUTPUT_POST_CREATE_CHAIN: the definitive canonical-chain check runs once the owned temporary exists and before any payload byte, and its refusal leaves nothing",
    "POST_CREATE_CASE": "LOCAL_OUTPUT_POST_CREATE_CASE: the definitive case-sensitivity check runs once the owned temporary exists and before any payload byte, and its refusal leaves nothing",
    "SOURCE_NO_PATH_DESTRUCTION": "LOCAL_OUTPUT_SOURCE_NO_PATH_DESTRUCTION: LocalOutputFile.cs contains no path-based delete, move or replace call",
    "PREFLIGHT_PIN": "LOCAL_OUTPUT_PREFLIGHT_PIN: Validate makes the held-directory proofs, so a parent whose final path names another volume is refused before any output exists",
    "MCP_PREFLIGHT_PIN": "LOCAL_OUTPUT_MCP_PREFLIGHT_PIN: --mcp-call refuses a parent that fails the pin in its preflight, before dispatch, not after it at Save",
}
LOCAL_DISCARD = ("                DiscardOutcome outcome = Discard(temp, seams);\n                seams?.Discarded?.Invoke(outcome);\n"
                 "                if (outcome == DiscardOutcome.NotDeleted) error.Data[CleanupDataKey] = TemporaryNotRemoved;\n                throw;")
LOCAL_FINAL_PROOF = 'if (!IsFinalPathOf(published, volume, leaf)) throw new IOException("output_unavailable");'
LOCAL_PIN_EQUALS = "string.Equals(finalPath[4..], parent, StringComparison.OrdinalIgnoreCase) ? finalPath[4..] : null;"
LOCAL_CASE_STEP = "if (!string.Equals(canon, parent, StringComparison.Ordinal)) RequireCaseInsensitiveChain(canon, seams);"
LOCAL_DEFINITIVE = "RequireChain(canon, parent, seams); // step 3b, post-create: our entry exists; last proof before any payload byte"
HANDOFF = "tools/AgentBroker.Worker/HandoffPrepareClient.cs"
MCP_CALL = "tools/AgentBroker.Worker/McpCallClient.cs"
SAVE_VALIDATE = "            string full = ValidatePath(destination); // step 2 below makes the held-directory proofs on the handle it keeps\n"


def local_witness(name: str, replacements, check: str, source: str = LOCAL) -> "Witness":
    return Witness(name, source, "worker", LOCAL_GROUP, tuple(replacements), LOCAL_CHECKS[check])


LOCAL_OUTPUT_WITNESSES = (
    local_witness("local-output-final-proof-skipped", ((LOCAL_FINAL_PROOF, "", 1),), "FINAL_PATH_MISMATCH"),
    # First failure measured by the 2026-11-09 pre-screen (kill_check.py on a scratch copy): HANDOFF_CLI_CLEANUP (#32) forces
    # its refusal through this same step-3 proof and runs before TEMP_OUTSIDE_HELD (#38). The group stops at its first
    # failure, so #38 catching this mutant too is reasoned, not measured. Fired at #32 in hygiene-mutations-localoutput2-20261109.
    local_witness("local-output-temp-proof-skipped",
                  (('if (!IsFinalPathOf(created, volume, tempLeaf)) throw new IOException("output_unavailable");', "", 1),), "HANDOFF_CLI_CLEANUP"),
    # Post-push audit of 7ad9d901 (U9): step 3 weakened to a presence check. The null-path CLI checks (#32/#33) still refuse,
    # so only the non-null path moved into another directory (TEMP_OUTSIDE_HELD) catches it.
    local_witness("local-output-temp-proof-presence-only",
                  (('if (!IsFinalPathOf(created, volume, tempLeaf)) throw new IOException("output_unavailable");',
                    'if (created is null) throw new IOException("output_unavailable");', 1),), "TEMP_OUTSIDE_HELD"),
    local_witness("local-output-replace-if-exists",
                  (("info[0] = 0; // ReplaceIfExists = FALSE", "info[0] = 1; // ReplaceIfExists = FALSE", 1),), "ATOMIC_NO_REPLACE"),
    # A path delete after closing: the temporary does go, but never through its handle, so Discarded is not observed.
    local_witness("local-output-cleanup-close-then-path",
                  ((LOCAL_DISCARD, "                temp.Dispose(); File.Delete(Join(volume, tempLeaf)); _ = error;\n                throw;", 1),),
                  "BEFORE_PUBLISH_FAILURE"),
    # Share mode 0 refuses the path delete, and the throwing catch replaces the caller's exception.
    local_witness("local-output-cleanup-path-open-handle",
                  ((LOCAL_DISCARD, "                File.Delete(Join(volume, tempLeaf)); _ = error;\n                throw;", 1),),
                  "BEFORE_PUBLISH_FAILURE"),
    local_witness("local-output-cleanup-skipped", ((LOCAL_DISCARD, "                _ = error;\n                throw;", 1),),
                  "BEFORE_PUBLISH_FAILURE"),
    local_witness("local-output-mismatch-deletes-observed-path",
                  ((LOCAL_FINAL_PROOF, 'if (!IsFinalPathOf(published, volume, leaf)) { if (published is not null) File.Delete(published); '
                    'throw new IOException("output_unavailable"); }', 1),), "FINAL_PATH_MISMATCH"),
    # FileNameLength in characters: the kernel sees half the name ("out."), and step 7 discards the misnamed file.
    local_witness("local-output-rename-length-chars",
                  (("BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(16), (uint)name.Length);",
                    "BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(16), (uint)leaf.Length);", 1),), "PUBLISH"),
    local_witness("local-output-ansi-marshalling",
                  (('[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]\n'
                    "    private static extern SafeFileHandle CreateFileW(",
                    '[DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]\n'
                    "    private static extern SafeFileHandle CreateFileW(", 1),), "HELD_PLAIN"),
    # Falling back to the typed DOS path when no volume GUID path exists: the temporary lands in owned scratch, the GUID
    # proof then refuses output_unavailable, and the check requires invalid_output_path with nothing created.
    local_witness("local-output-local-proof-dropped",
                  (('if (guid is null) throw new InvalidDataException("invalid_output_path");',
                    r'if (guid is null) guid = @"\\?\" + parent;', 1),), "LOCAL_PROOF_UNAVAILABLE"),
    local_witness("local-output-pin-dropped",
                  (('canon = CanonicalDirectory(dos, parent) ?? throw new InvalidDataException("invalid_output_path");',
                    'canon = dos?[4..] ?? throw new InvalidDataException("invalid_output_path");', 1),), "HELD_ANCESTOR_REPARSE"),
    # Also valid against e398eba2, where the only junction fixtures were depth 1. Retargeted 2026-11-10 (post-push audit of
    # 1.10.2): since Validate makes the held-directory proofs, the DOS pin refuses the ANCESTOR_REPARSE junction fixture first,
    # whatever this walk does. CANON_CHAIN_PLAIN isolates the canonical ancestor re-walk (a real junction with the
    # ParentFinalPath seam making canon equal the typed path), which is what a truncated walk breaks.
    local_witness("local-output-ancestor-walk-truncated",
                  (("for (string? component = directory; component is not null; component = Path.GetDirectoryName(component))",
                    "for (string? component = directory; component is not null; component = null)", 1),), "CANON_CHAIN_PLAIN"),
    local_witness("local-output-collision-uncoded",
                  (("bool exists = status == StatusObjectNameCollision;", "bool exists = false;", 1),), "ATOMIC_NO_REPLACE"),
    # The bare Win32Exception is converted to output_unavailable by the outer catch, so the collision loses output_exists.
    local_witness("local-output-rename-error-untyped",
                  (("if (status != 0) throw RenameFailure(status);", "if (status != 0) throw new Win32Exception(status);", 1),),
                  "ATOMIC_NO_REPLACE"),
    local_witness("local-output-ntstatus-dropped", (("        inner.Data[NtStatusDataKey] = text;\n", "", 1),), "RENAME_FAILURE_TYPED"),
    local_witness("local-output-rename-pending-accepted",
                  (("if (status != 0) throw RenameFailure(status);", "if (status < 0) throw RenameFailure(status);", 1),),
                  "RENAME_PENDING_REFUSED"),
    local_witness("local-output-temp-create-always",
                  (("TempAccess, 0, IntPtr.Zero, CreateNew,", "TempAccess, 0, IntPtr.Zero, 2u,", 1),), "TEMP_NAME_TAKEN"),
    local_witness("local-output-final-compare-ignore-case",
                  (("finalPath is not null && string.Equals(finalPath, Join(directory, leaf), StringComparison.Ordinal);",
                    "finalPath is not null && string.Equals(finalPath, Join(directory, leaf), StringComparison.OrdinalIgnoreCase);", 1),),
                  "FINAL_LEAF_CASE"),
    local_witness("local-output-final-compare-prefix",
                  (("finalPath is not null && string.Equals(finalPath, Join(directory, leaf), StringComparison.Ordinal);",
                    "finalPath is not null && finalPath.StartsWith(Join(directory, leaf), StringComparison.Ordinal);", 1),),
                  "FINAL_LONGER_LEAF"),
    local_witness("local-output-pin-ordinal",
                  ((LOCAL_PIN_EQUALS, "string.Equals(finalPath[4..], parent, StringComparison.Ordinal) ? finalPath[4..] : null;", 1),),
                  "CANON_PIN_CASE"),
    local_witness("local-output-pin-always", ((LOCAL_PIN_EQUALS, "true ? finalPath[4..] : null;", 1),), "CANON_PIN_SHORT_NAME"),
    local_witness("local-output-pin-prefix-dropped",
                  ((r'finalPath is not null && finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) &&', "finalPath is not null &&", 1),),
                  "CANON_PIN_PREFIX"),
    local_witness("local-output-join-naive",
                  (("directory.EndsWith(Path.DirectorySeparatorChar) ? directory + name : directory + Path.DirectorySeparatorChar + name;",
                    "directory + Path.DirectorySeparatorChar + name;", 1),), "FINAL_ROOT"),
    # Without FILE_TRAVERSE the held handle takes no part in sharing (MS-FSA 2.1.5.1.2.2). If the run instead fails
    # PUBLISH, the relative rename needs traverse on the root handle: record that, it is still a kill.
    local_witness("local-output-traverse-dropped",
                  (("HeldAccess = FileTraverse | FileReadAttributes | Synchronize;", "HeldAccess = FileReadAttributes | Synchronize;", 1),),
                  "HELD_DENIES_DELETE"),
    local_witness("local-output-share-delete-added",
                  (("FileShareRead | FileShareWrite, IntPtr.Zero,", "FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero,", 1),),
                  "HELD_DENIES_DELETE"),
    # Unreachable by construction; an unreachable path delete still violates the rule the source check states.
    local_witness("local-output-source-path-delete",
                  ((SAVE_VALIDATE,
                    SAVE_VALIDATE + "            if (bytes.Length < 0) File.Delete(full);\n", 1),),
                  "SOURCE_NO_PATH_DESTRUCTION"),
    # Post-push audit of 7ad9d901 (U10): the same dormant delete in its instance spelling.
    local_witness("local-output-source-fileinfo-delete",
                  ((SAVE_VALIDATE, SAVE_VALIDATE + "            if (bytes.Length < 0) new FileInfo(full).Delete();\n", 1),),
                  "SOURCE_NO_PATH_DESTRUCTION"),
    # Post-push audit of 7ad9d901 (C2): the preflight makes no held-directory proof, so a SUBST-like parent passes it.
    local_witness("local-output-preflight-proof-removed",
                  (("try { using (OpenHeldDirectory(Path.GetDirectoryName(full)!, seams, out _, out _)) { } }", "try { _ = seams; }", 1),),
                  "PREFLIGHT_PIN"),
    # C2 at the caller: --mcp-call drops its preflight, so the pin refusal arrives only from Save, after the call.
    local_witness("local-output-mcp-preflight-removed",
                  (("        try { LocalOutputFile.Validate(options.OutputFile, seams); }", "        try { }", 1),),
                  "MCP_PREFLIGHT_PIN", MCP_CALL),
    # Classic semantics keeps the name visible while the check's own attribute-only observer handle is open.
    local_witness("local-output-posix-flag-dropped",
                  (("WriteUInt32LittleEndian(posix, DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnly);",
                    "WriteUInt32LittleEndian(posix, DispositionDelete | DispositionIgnoreReadOnly);", 1),), "BEFORE_PUBLISH_FAILURE"),
    local_witness("local-output-precheck-removed",
                  (('try { _ = File.GetAttributes(full); throw new IOException("output_exists"); }', "try { }", 1),), "EXISTING_REFUSED"),
    # ---- v2.1 additions ----
    local_witness("local-output-ntfs-unchecked",
                  (('            if (!string.Equals(fileSystem, "NTFS", StringComparison.Ordinal)) throw new InvalidDataException("invalid_output_path");\n',
                    "", 1),), "NOT_NTFS"),
    # 2e removed from RequireChain, so from the preflight and the definitive position alike.
    local_witness("local-output-canon-chain-skipped", (("        RequireCanonicalChain(canon, seams);\n", "", 1),), "CANON_CHAIN_PLAIN"),
    local_witness("local-output-case-sensitive-accepted",
                  (("if ((observed & CaseSensitiveDirectory) != 0) throw new InvalidDataException(\"invalid_output_path\");", "_ = observed;", 1),),
                  "CASE_SENSITIVE_REFUSED"),
    local_witness("local-output-case-step-skipped", ((LOCAL_CASE_STEP, "_ = canon;", 1),), "CASE_SENSITIVE_REFUSED"),
    local_witness("local-output-case-step-always", ((LOCAL_CASE_STEP, "RequireCaseInsensitiveChain(canon, seams);", 1),), "CASE_SENSITIVE_EXACT"),
    # Review round 1: 2f walking the held directory only. The held directory's own flag governs only the leaf lookup, so
    # CASE_SENSITIVE_REFUSED (whose flagged component IS the held directory) still refuses; the flagged ancestor does not.
    local_witness("local-output-case-ancestors-unchecked",
                  (("for (string? current = canon; current is not null; current = Path.GetDirectoryName(current))",
                    "for (string? current = canon; current is not null; current = null)", 1),), "CASE_SENSITIVE_ANCESTOR"),
    # Review round 1, design v2.1 D5. The preflight alone: CANON_CHAIN_PLAIN holds the directory without saving.
    local_witness("local-output-preflight-skipped",
                  (("            RequireChain(canon, parent, seams); // preflight (design v2.1 D5); Save repeats it once the temporary exists\n", "", 1),),
                  "CANON_CHAIN_PLAIN"),
    # The definitive position removed, moved after the payload write, or with its 2f half disabled (canon passed as parent).
    local_witness("local-output-definitive-skipped", (("                " + LOCAL_DEFINITIVE + "\n", "", 1),), "POST_CREATE_CHAIN"),
    local_witness("local-output-definitive-after-write",
                  ((LOCAL_DEFINITIVE + "\n                Write(temp, bytes);", "Write(temp, bytes);\n                " + LOCAL_DEFINITIVE, 1),),
                  "POST_CREATE_CHAIN"),
    local_witness("local-output-definitive-case-skipped",
                  ((LOCAL_DEFINITIVE, LOCAL_DEFINITIVE.replace("RequireChain(canon, parent, seams);", "RequireChain(canon, canon, seams);"), 1),),
                  "POST_CREATE_CASE"),
    # NOTE: LOCAL_OUTPUT_ROOT_SPELLING=exact in the healthy run, so no earlier check types a case variant.
    local_witness("local-output-case-variant-refused",
                  ((LOCAL_CASE_STEP, 'if (!string.Equals(canon, parent, StringComparison.Ordinal)) throw new InvalidDataException("invalid_output_path");', 1),),
                  "CASE_VARIANT_PUBLISH"),
    local_witness("local-output-cleanup-unreported",
                  (("if (outcome == DiscardOutcome.NotDeleted) error.Data[CleanupDataKey] = TemporaryNotRemoved;", "_ = error;", 1),),
                  "CLEANUP_REPORTED"),
    local_witness("local-output-handoff-cleanup-unlisted",
                  (('code = "output_unavailable", cleanup,\n', 'code = "output_unavailable", cleanupReport = cleanup,\n', 1),),
                  "CLEANUP_REPORTED", "tools/AgentBroker.Worker/HandoffPrepareClient.cs"),
    local_witness("local-output-mcp-cleanup-unlisted",
                  (('code = "output_unavailable", cleanup, response,', 'code = "output_unavailable", cleanupReport = cleanup, response,', 1),),
                  "CLEANUP_REPORTED", "tools/AgentBroker.Worker/McpCallClient.cs"),
    local_witness("local-output-handoff-null-cleanup-member",
                  (('retained = false, code = "output_unavailable",\n',
                    'retained = false, code = "output_unavailable", cleanup = (string)null!,\n', 1),),  # (string?)null failed CS8619 under -warnaserror
                  "ERROR_BODY_UNCHANGED", "tools/AgentBroker.Worker/HandoffPrepareClient.cs"),
    # Review round 1: each CLI catch site reverted to its 1.10.0 inline body. CLEANUP_REPORTED and ERROR_BODY_UNCHANGED
    # call OutputError directly and still pass; only the in-process CLI run through the catch site sees the dropped member.
    local_witness("local-output-handoff-catch-inline",
                  (("return await WriteAsync(OutputError(error), 74);",
                    'return await WriteAsync(new { status = "output_error", dispatchState = "not_dispatched", retained = false, '
                    'code = "output_unavailable", nextAction = "Choose a new local file in an existing plain directory; no broker was contacted." }, 74);', 1),),
                  "HANDOFF_CLI_CLEANUP", HANDOFF),
    local_witness("local-output-mcp-catch-inline",
                  (("return await WriteAsync(output, OutputError(error, document.RootElement), 74, CancellationToken.None);",
                    'return await WriteAsync(output, new { status = "output_error", dispatchState = document.RootElement.GetProperty("dispatchState").GetString(), '
                    'retained = false, code = "output_unavailable", response = document.RootElement, nextAction = "Retain this response using a new local '
                    'file. Do not repeat a confirmed operation because retention failed." }, 74, CancellationToken.None);', 1),),
                  "MCP_CLI_CLEANUP", MCP_CALL),
    # Step 7 regressed to the DOS final path: PUBLISH still passes (the DOS path matches), PUBLISH_BOUND does not.
    local_witness("local-output-proof-dos-final-path",
                  (("string? published = FinalPath(temp, VolumeNameGuid);", "string? published = FinalPath(temp, VolumeNameDos);", 1),
                   ("if (!IsFinalPathOf(published, volume, leaf))", r'if (!IsFinalPathOf(published, @"\\?\" + canon, leaf))', 1)),
                  "PUBLISH_BOUND"),
)

# 1.10.5 reply-receipt and instruction-card recipes. Earlier focused receipts are retained.
# Lifecycle-guidance additions and retargeted anchors need their own focused qualification; registration is source-only.
REPLY_RECEIPT_WITNESSES = (
    Witness('stage-omitted', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('            if (implicitReplyParent is Guid parentId && !separateStores) StageLocalReplyReceipt(retained, parentId);', '', 1),),
            'REPLY_RECEIPT_PENDING_Accepted: a fresh authorized local reply settles exactly its pending parent'),
    Witness('receive-omitted', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('        if (!sessions[parent.Message.Recipient].Capabilities.HasFlag(SessionCapabilities.Receive)) return;', '', 1),),
            'REPLY_RECEIPT_RECEIVE: lacking Receive skips only the implicit receipt, never existing Reply permission'),
    Witness('local-recipient-omitted', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('        if (parent.Message.Sender.BrokerId != state.BrokerId || parent.Message.Recipient.BrokerId != state.BrokerId) return;', '        if (parent.Message.Sender.BrokerId != state.BrokerId) return;', 1),),
            'REPLY_RECEIPT_PEER_RECIPIENT: either remote endpoint excludes implicit delivery'),
    Witness('local-sender-omitted', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('        if (parent.Message.Sender.BrokerId != state.BrokerId || parent.Message.Recipient.BrokerId != state.BrokerId) return;', '        if (parent.Message.Recipient.BrokerId != state.BrokerId) return;', 1),),
            'REPLY_RECEIPT_PEER_SENDER: either remote endpoint excludes implicit delivery'),
    Witness('held-acknowledged', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('        if (!NeedsRecipientReceipt(parent, now)) return;', '        if (parent.Status != MessageStatus.Held && !NeedsRecipientReceipt(parent, now)) return;', 1),),
            'REPLY_RECEIPT_PRESERVE_Held: replying never overwrites Held or a terminal receipt'),
    Witness('deadline-omitted', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('        if (!NeedsRecipientReceipt(parent, now)) return;', '        if (parent.Status is not (MessageStatus.Accepted or MessageStatus.Submitting or MessageStatus.Submitted or MessageStatus.Uncertain)) return;', 1),),
            'REPLY_RECEIPT_DEADLINE: a past-deadline Uncertain parent is not implicitly acknowledged'),
    Witness('stage-after-text-cap', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('            if (implicitReplyParent is Guid parentId && !separateStores) StageLocalReplyReceipt(retained, parentId);', '', 1), ('            if (retained.Count(receipt => !Tombstoned(receipt)) + AlternativeTextCount >= limits.MaximumMessages) Fail("message_limit");', '            if (retained.Count(receipt => !Tombstoned(receipt)) + AlternativeTextCount >= limits.MaximumMessages) Fail("message_limit");\n            if (implicitReplyParent is Guid parentId && !separateStores) StageLocalReplyReceipt(retained, parentId);', 1)),
            "REPLY_RECEIPT_TEXT_SLOT: capacity is evaluated after staging the local parent's tombstone"),
    Witness('tombstone-counts-as-text', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('            if (retained.Count(receipt => !Tombstoned(receipt)) + AlternativeTextCount >= limits.MaximumMessages) Fail("message_limit");', '            if (retained.Count + AlternativeTextCount >= limits.MaximumMessages) Fail("message_limit");', 1),),
            "REPLY_RECEIPT_TEXT_SLOT: capacity is evaluated after staging the local parent's tombstone"),
    Witness('staged-ack-committed-early', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('        messages[index] = parent with { Status = MessageStatus.Delivered, UpdatedAt = now, Reason = "reply_receipt", Attempts = 1 };', '        messages[index] = parent with { Status = MessageStatus.Delivered, UpdatedAt = now, Reason = "reply_receipt", Attempts = 1 };\n        Commit(state with { Messages = messages });', 1),),
            'REPLY_RECEIPT_ONE_COMMIT_Accepted: parent settlement, pending removal and reply share one commit'),
    Witness('tombstone-index-guard-omitted', 'src/AgentBroker.Core/BrokerStore.cs', 'core', ('--reply-receipt-only',),
            (('        if (index < 0) return; // An already acknowledged parent may be a tombstone.', '', 1),),
            'REPLY_RECEIPT_PRESERVE_Delivered: replying never overwrites Held or a terminal receipt'),
)

CARD_1105_WITNESSES = (
    Witness('card-client-cap-raised', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('public const int MaximumLength = 2048;', 'public const int MaximumLength = 4096;', 1),),
            'CARD_CLIENT_LIMIT: the ceiling fits supported Claude builds before 2.1.296'),
    Witness('card-first512-receive-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('both peers are local and Receive is authorized', 'the reply is admitted', 1),),
            'CARD_FIRST512: the opening is complete and keeps authority, identity, routing and conditional receipts within the first512 characters'),
    Witness('card-watcher-unconditional', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            ((', unless a documented watcher is armed on a supported host.', '. A watcher replaces these checks.', 1),),
            'CARD_WATCHER_MILESTONES: only an armed supported watcher replaces active-work milestone and missing-response inbox checks'),
    Witness('tool-reply-deadline-status-omitted', 'tools/AgentBroker.Worker/BrokerTools.cs', 'worker', ('--instructions-only',),
            (('unexpired Accepted, Submitting, Submitted or Uncertain', 'Accepted or Submitted', 1),),
            'TOOL_DESCRIPTION_REPLY_RECEIPT: tools/list states fresh local permission/deadline conditions, atomic text removal, Held and retry behavior'),
    Witness('envelope-local-receive-omitted', 'tools/AgentBroker.Worker/PeerMessageFormatter.cs', 'worker', ('--instructions-only',),
            (('when both sessions are on this broker and your recipient row has Receive, ', '', 1),),
            'ENVELOPE_REPLY_RECEIPT_GUIDANCE: the quoted envelope allows conditional reply receipts while preserving explicit receipt and task boundaries'),
    Witness('card-reply-ack-fallback-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('If not replying or reply does not acknowledge, ', 'Without replying ', 1),),
            'CARD_REPLY_ACK_FALLBACK: remote or otherwise ineligible replies still need an explicit receipt without overriding Held'),
    Witness('card-active-fetch-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('active turns read_inbox_page on that address; ', '', 1),),
            'CARD_WHOAMI_FIRST: WakeIdle only requests an idle turn, so active turns and rows without WakeIdle read their exact inbox'),
    Witness('card-held-finish-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('; mark Delivered before expiry', '', 1),),
            'CARD_RECOVERY_AND_RETENTION: retain before reply or acknowledgement, Held preserves text and recovery grants no predecessor rights'),
    Witness('card-held-deadline-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('Held does not extend the deadline. ', '', 1),),
            'CARD_RECOVERY_AND_RETENTION: retain before reply or acknowledgement, Held preserves text and recovery grants no predecessor rights'),
    Witness('card-preserve-held-restored', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            # Keep the positive ACK sentence intact and fit the card's headroom (seven characters until 1.10.9, fourteen since
            # lane 1109-q round 4; this mutant adds seven): the unasserted
            # tail keeps its 16 KiB/path/SHA guidance while restoring the forbidden Held instruction for this control.
            (('Text <=16 KiB; use paths + SHA-256.', 'Text:16 KiB; paths+SHA-256; preserve Held.', 1),),
            'CARD_REPLY_ACK_FALLBACK: remote or otherwise ineligible replies still need an explicit receipt without overriding Held'),
    Witness('card-capability-paragraph-split', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('With no such row, register_agent', '\\nWith no such row, register_agent', 1),),
            'CARD_CAPABILITY_GATE: no mailbox for a native row with Receive, WakeIdle or not; a row without Receive registers one; Codex tries whoami, then CODEX_THREAD_ID'),
    Witness('envelope-held-finish-omitted', 'tools/AgentBroker.Worker/PeerMessageFormatter.cs', 'worker', ('--instructions-only',),
            ((', then mark Delivered before expiry', '', 1),),
            'ENVELOPE_REPLY_RECEIPT_GUIDANCE: the quoted envelope allows conditional reply receipts while preserving explicit receipt and task boundaries'),
    Witness('envelope-deadline-omitted', 'tools/AgentBroker.Worker/PeerMessageFormatter.cs', 'worker', ('--instructions-only',),
            ((", before the message's deadline", '', 1),),
            'ENVELOPE_REPLY_RECEIPT_GUIDANCE: the quoted envelope allows conditional reply receipts while preserving explicit receipt and task boundaries'),
    Witness('envelope-explicit-receipt-fallback-omitted', 'tools/AgentBroker.Worker/PeerMessageFormatter.cs', 'worker', ('--instructions-only',),
            (('If you do not reply, or the reply cannot record it, acknowledge actual receipt ', 'If you do not reply, acknowledge actual receipt ', 1),),
            'ENVELOPE_REPLY_RECEIPT_GUIDANCE: the quoted envelope allows conditional reply receipts while preserving explicit receipt and task boundaries'),
    Witness('tool-reply-held-finish-omitted', 'tools/AgentBroker.Worker/BrokerTools.cs', 'worker', ('--instructions-only',),
            (('Held stays Held; acknowledge Held before replying to keep the text, then mark Delivered before expiry.', 'Held stays Held; acknowledge Held before replying to keep the text.', 1),),
            'TOOL_DESCRIPTION_REPLY_RECEIPT: tools/list states fresh local permission/deadline conditions, atomic text removal, Held and retry behavior'),
    Witness('card-ack-permission-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',),
            (('acknowledge_message (Delivered) when permitted.', 'acknowledge_message (Delivered).', 1),),
            'CARD_REPLY_ACK_FALLBACK: remote or otherwise ineligible replies still need an explicit receipt without overriding Held'),
    Witness('envelope-ack-permission-omitted', 'tools/AgentBroker.Worker/PeerMessageFormatter.cs', 'worker', ('--instructions-only',),
            (('outcome Delivered when permitted.', 'outcome Delivered.', 1),),
            'ENVELOPE_REPLY_RECEIPT_GUIDANCE: the quoted envelope allows conditional reply receipts while preserving explicit receipt and task boundaries'),
    Witness('inbox-description-atomic-reply-omitted', 'tools/AgentBroker.Worker/BrokerTools.Inbox.cs', 'worker', ('--instructions-only',),
            (('removing its text atomically with the reply', 'removing its text later', 1),),
            'TOOL_DESCRIPTION_REPLY_RECEIPT: tools/list states fresh local permission/deadline conditions, atomic text removal, Held and retry behavior'),
    Witness('inbox-description-deadline-permission-omitted', 'tools/AgentBroker.Worker/BrokerTools.Inbox.cs', 'worker', ('--instructions-only',),
            (('otherwise acknowledge Delivered explicitly when permitted. To keep text, acknowledge Held before replying, then Delivered when done. Held does not extend the original deadline; mark Delivered before it expires.',
              'otherwise acknowledge Delivered explicitly. To keep text, acknowledge Held before replying, then Delivered when done.', 1),),
            'TOOL_DESCRIPTION_REPLY_RECEIPT: tools/list states fresh local permission/deadline conditions, atomic text removal, Held and retry behavior'),
)

# 1.10.5 busy-mail recipes reproduce seven qualified private variants. The sender waits
# value recipe is distinct from the unqualified attribute-omission survivor.
BUSY_MAIL_1105_WITNESSES = (
    Witness('busy-one-tick-early', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',),
            ((' < WaitingMailPolicy.NoticeAfter)', ' < WaitingMailPolicy.NoticeAfter - TimeSpan.FromTicks(1))', 1),),
            'WAITING_BUSY_NOT_BEFORE_DUE'),
    Witness('policy-episode-kept', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',),
            (('if (!busy || !WaitingPolicy(receipt.Message, target)) EndBusy(observation);', 'if (!busy) EndBusy(observation);', 1), ('            if (!WaitingPolicy(receipt.Message, target) && waitingMail.TryGetValue(receipt.Message.Id, out var invalidPolicy))\n                EndBusy(invalidPolicy);\n', '', 1)),
            'WAITING_DIRECTORY_POLICY_REVOKED_WITHIN_INTERVAL'),
    Witness('directory-unknown-kept', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',),
            (('            if (target.Activity == SessionActivity.Unknown && waitingMail.TryGetValue(receipt.Message.Id, out var unknown) &&\n                (unknown.AdapterBusyTimestamp is not { } adapterAt || !FreshWait(adapterAt))) EndBusy(unknown);\n', '', 1),),
            'WAITING_DIRECTORY_TO_UNKNOWN_RESTARTS'),
    Witness('metadata-reason-collapsed', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',),
            (('"native_metadata_unavailable" or ', '', 1),),
            'WAITING_FIXED_REASON_DISTINCTIONS'),
    Witness('batch-bound-removed', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',),
            (('                if (toLatch.Count == WaitingMailPolicy.MaximumNoticesPerPass) break;\n', '', 1),),
            'WAITING_BATCH_ONE_COMMIT'),
    Witness('peer-waits-exposed', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',),
            (('? SenderReceipt.From(receipt, Now, includeText)', '? SenderReceipt.From(receipt, Now, includeText, waits: store.ReadMessageWait(receipt)?.Waits)', 1),),
            'WAITING_PEER_HISTORY_OMITTED'),
    Witness('legacy-null-member-emitted', 'tools/AgentBroker.Worker/ControlProtocol.cs', 'worker', ('--waiting-mail-only',),
            # Lane 1211-revoke r5e (F9): re-pointed; this lane's r4/r5a moved the line, so the anchor matched 0 times.
            (('    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WaitingMailView? WaitingMail = null,', '    WaitingMailView? WaitingMail = null,', 1),),
            'WAITING_LEGACY_STATUS_SHAPE'),
    Witness('sender-waits-empty-instead-of-null', 'tools/AgentBroker.Worker/SenderReceipt.cs', 'worker', ('--compact-receipts-only',),
            (('held ? Encoding.UTF8.GetByteCount(message.Text) : null, readAt, busySince, engine, waits);', 'held ? Encoding.UTF8.GetByteCount(message.Text) : null, readAt, busySince, engine, waits ?? []);', 1),),
            'COMPACT_JSON_OMITS: the serialized receipt has no text, busySince or waits while nothing was seen busy'),
)


# F9: real authenticated HTTP reply after background discovery and submission (focused healthy4).
RUNTIME_REPLY_1105_WITNESSES = (
    Witness("reply-http-runtime-stage-omitted", STORE, "worker", ("--reply-runtime-only",),
            (('            if (implicitReplyParent is Guid parentId && !separateStores) StageLocalReplyReceipt(retained, parentId);', '            // F9 control: omit local reply settlement.', 1),),
            'REPLY_HTTP_RUNTIME_SETTLED: an actual HTTP reply settles the runtime-submitted parent as Delivered/reply_receipt and clears pending mail without resubmission'),
)

# 1.10.5 r4 recipes bind Core receipt AF0F779D and Worker receipt A6A3EFDB.
# Historical composed counts 83/25 bind C5159C80; the non-I/O follow-up measured Worker 26 (662A432D).
# Installed/release acceptance is separate.
WAITING_MAIL_R4_CORE_WITNESSES = (
    Witness('directory-approvalrequired-counts-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('reason == "recipient_busy"', 'reason is "recipient_busy" or "recipient_awaiting_approval"', 1),), 'WAITING_NONBUSY_THEN_BUSY_ApprovalRequired'),
    Witness('directory-interrupted-counts-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('reason == "recipient_busy"', 'reason is "recipient_busy" or "recipient_interrupted"', 1),), 'WAITING_NONBUSY_THEN_BUSY_Interrupted'),
    Witness('directory-unknown-counts-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('reason == "recipient_busy"', 'reason is "recipient_busy" or "recipient_activity_unknown"', 1),), 'WAITING_NONBUSY_THEN_BUSY_Unknown'),
    Witness('adapter-native_recipient_awaiting_approval-counts-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('reason is "native_context_busy" or "native_recipient_busy"', 'reason is "native_context_busy" or "native_recipient_busy" or "native_recipient_awaiting_approval"', 1),), 'WAITING_ADAPTER_NONBUSY_native_recipient_awaiting_approval'),
    Witness('adapter-native_recipient_activity_unknown-counts-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('reason is "native_context_busy" or "native_recipient_busy"', 'reason is "native_context_busy" or "native_recipient_busy" or "native_recipient_activity_unknown"', 1),), 'WAITING_ADAPTER_NONBUSY_native_recipient_activity_unknown'),
    Witness('adapter-native_metadata_unavailable-counts-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('reason is "native_context_busy" or "native_recipient_busy"', 'reason is "native_context_busy" or "native_recipient_busy" or "native_metadata_unavailable"', 1),), 'WAITING_ADAPTER_NONBUSY_native_metadata_unavailable'),
    Witness('adapter-native_transport_unavailable-counts-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('reason is "native_context_busy" or "native_recipient_busy"', 'reason is "native_context_busy" or "native_recipient_busy" or "native_transport_unavailable"', 1),), 'WAITING_ADAPTER_NONBUSY_native_transport_unavailable'),
    Witness('directory-expired-lease-reason-omitted', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('!Live(target) ? "recipient_unavailable"', 'target.Activity == SessionActivity.Disconnected ? "recipient_unavailable"', 1),), 'WAITING_DIRECTORY_UNAVAILABLE_REASON'),
    Witness('waiting-id-is-terminal-id', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('return new Guid(bytes);', 'return NoticeId(message.Id);', 1),), 'WAITING_NOTICE_DOMAIN_AND_TERMINAL'),
    Witness('pending-expiry-ignored', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('NeedsRecipientReceipt(receipt, Now)', 'NeedsRecipientReceipt(receipt, DateTimeOffset.MinValue)', 1),), 'WAITING_EXPIRED_SOURCE_NOT_ADMITTED'),
    Witness('codex-native-waiting-omitted', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('session.Adapter is "claude-native" or "codex-native"', 'session.Adapter is "claude-native"', 1),), 'WAITING_UNKNOWN_FRESH_ADAPTER_BUSY'),
    Witness('unknown-code-not-collapsed', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('_ => "other_deferred"', '_ => reason ?? "other_deferred"', 1),), 'WAITING_UNKNOWN_CODE_MAPPED'),
    Witness('expected-admission-epoch-omitted', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('current.AdmissionEpoch == expected.AdmissionEpoch &&', '', 1),), 'WAITING_EXPECTED_EPOCH_ONLY'),
    Witness('first-observed-time-overwritten', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('previous with { LastObservedAtUtc = now,', 'previous with { FirstObservedAtUtc = now, LastObservedAtUtc = now,', 1),), 'WAITING_REASON_FIRST_LAST'),
    Witness('pending-counted-as-queued', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (("                if (receipt.Status != MessageStatus.Accepted) continue;\n", "", 1),), 'WAITING_PENDING_DIFFERS_FROM_QUEUED'),
    Witness('youngest-busy-age-selected', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (("                if (count.Age is null || elapsed > count.Age) { count.Age = elapsed; count.Oldest = observation.BusyAt; }\n", "                if (count.Age is null || elapsed < count.Age) { count.Age = elapsed; count.Oldest = observation.BusyAt; }\n", 1),), 'WAITING_OLDEST_BUSY_USES_OLDER_MESSAGE'),
    Witness('read-approval-counted-busy', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('target.Activity == SessionActivity.Busy || target.Activity == SessionActivity.Unknown &&', 'target.Activity != SessionActivity.Idle || target.Activity == SessionActivity.Unknown &&', 1),), 'WAITING_READ_RECHECKS_APPROVAL'),
    Witness('freshness-shortened-to-29', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('ObservationFreshFor = TimeSpan.FromSeconds(30)', 'ObservationFreshFor = TimeSpan.FromSeconds(29)', 1),), 'WAITING_FRESH_UNTIL_THIRTY_SECONDS'),
    Witness('freshness-extended-to-300', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('ObservationFreshFor = TimeSpan.FromSeconds(30)', 'ObservationFreshFor = TimeSpan.FromSeconds(300)', 1),), 'WAITING_FRESH_EXACT_THIRTY_SECONDS_RESTARTS'),
    Witness('notice-warning-omitted', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('Do not resend automatically. This is not delivery or work completion.', '', 1),), 'WAITING_NOTICE_REQUIRED_TEXT'),
    Witness('busy-utc-seeded-from-created-at', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('observation.BusyAt ??= now;', 'observation.BusyAt ??= receipt.Message.CreatedAt;', 1),), 'WAITING_NO_RECIPIENT_AGE_BORROW'),
    Witness('busy-clock-borrowed-from-recipient', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), (('observation.BusyTimestamp ??= timestamp;', 'observation.BusyTimestamp ??= waitingMail.Values.Where(other => other.Source.Recipient == receipt.Message.Recipient && other.BusyTimestamp is not null).Select(other => other.BusyTimestamp!.Value).DefaultIfEmpty(timestamp).Min();', 1),), 'WAITING_NO_RECIPIENT_AGE_BORROW'),
    Witness('waiting-tombstone-dedup-omitted', 'src/AgentBroker.Core/BrokerStore.WaitingMail.cs', 'core', ('--waiting-mail-only',), ((' || tombstones.ContainsKey(id)', '', 1),), 'WAITING_RESTART_DURABLE_DEDUP'),
)

# D2 round 2: independent Ready, reason-transition, policy and freshness conditions.
D2_R2_CORE_WITNESSES = (
    Witness("a7-summary-ready-constant-false", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('                    count.Ready ??= Ready(targets[index].Address);\n',
              '                    count.Ready ??= false;\n', 1),), "WAITING_SUMMARY_READY_IS_PER_TARGET"),
    Witness("a7-summary-ready-shared-across-targets", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('            var counts = new WaitingMailCounts[targets.Length];\n',
              '            var counts = new WaitingMailCounts[targets.Length];\n            bool? sharedReady = null;\n', 1),
             ('                    count.Ready ??= Ready(targets[index].Address);\n',
              '                    count.Ready ??= sharedReady ??= Ready(targets[index].Address);\n', 1)),
            "WAITING_SUMMARY_READY_IS_PER_TARGET"),
    Witness("a8-directory-historical-reason-key-throttled", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('        bool throttledDirectory = source == "directory" && observation.LatestSource == source &&\n            observation.LatestReason == reason && clock.GetElapsedTime(observation.LastCountedTimestamp, timestamp) is var elapsed &&\n',
              '        bool throttledDirectory = source == "directory" && observation.Reasons.ContainsKey((reason, source)) &&\n            clock.GetElapsedTime(observation.LastCountedTimestamp, timestamp) is var elapsed &&\n', 1),),
            "WAITING_DIRECTORY_REASON_CHANGE_RESTARTS_BUSY"),
    Witness("a8-directory-policy-revocation-rearms-count", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('                EndBusy(invalidPolicy);\n',
              '                { EndBusy(invalidPolicy); invalidPolicy.LatestReason = ""; }\n', 1),),
            "WAITING_DIRECTORY_POLICY_REGAIN_RESTARTS"),
    Witness("a8-directory-throttled-freshness-not-refreshed", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('        observation.LastTimestamp = timestamp;\n',
              '        if (!throttledDirectory) observation.LastTimestamp = timestamp;\n', 1),),
            "WAITING_DIRECTORY_THROTTLED_REFRESHES_FRESHNESS"),
)

# D2 round 3: independently falsifiable history, both freshness readers, Ready directions and nullable schema.
D2_R3_WITNESSES = (
    Witness("a8-directory-receive-write-policy-ignored", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('!WaitingPolicy(receipt.Message, target)', '!target.Capabilities.HasFlag(SessionCapabilities.WakeIdle)', 2),),
            "WAITING_RECEIVE_REGAIN_RESTARTS"),
    Witness("a8-directory-policy-revocation-discards-history", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('                EndBusy(invalidPolicy);\n', '                waitingMail.Remove(receipt.Message.Id);\n', 1),),
            "WAITING_DIRECTORY_POLICY_REGAIN_RESTARTS"),
    Witness("a8-directory-summary-freshness-uses-count-anchor", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('bool observed = waitingMail.TryGetValue(receipt.Message.Id, out var observation) && CurrentWait(receipt, observation) && FreshWait(observation.LastTimestamp);',
              'bool observed = waitingMail.TryGetValue(receipt.Message.Id, out var observation) && CurrentWait(receipt, observation) && FreshWait(observation.LastCountedTimestamp);', 1),),
            "WAITING_DIRECTORY_THROTTLED_SUMMARY_FRESHNESS"),
    Witness("a8-directory-observe-freshness-uses-count-anchor", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('        if (!FreshWait(observation.LastTimestamp)) EndBusy(observation);\n',
              '        if (!FreshWait(observation.LastCountedTimestamp)) EndBusy(observation);\n', 1),),
            "WAITING_DIRECTORY_THROTTLED_NEXT_PASS_KEEPS_EPISODE"),
    Witness("a7-summary-ready-false-latched", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('            var counts = new WaitingMailCounts[targets.Length];\n',
              '            var counts = new WaitingMailCounts[targets.Length];\n            bool readySoFar = true;\n', 1),
             ('                    count.Ready ??= Ready(targets[index].Address);\n',
              '                    count.Ready ??= readySoFar &= Ready(targets[index].Address);\n', 1)),
            "WAITING_SUMMARY_READY_IS_PER_TARGET"),
    Witness("a7-nonbusy-freshness-write-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('        observation.LastTimestamp = timestamp;\n',
              '        if (busy) observation.LastTimestamp = timestamp;\n', 1),),
            "WAITING_SUMMARY_FRESH_NONBUSY_IS_OBSERVED"),
    Witness("a7-nonbusy-count-anchor-write-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('observation.LastCountedTimestamp = timestamp;', 'if (busy) observation.LastCountedTimestamp = timestamp;', 1),),
            "WAITING_SUMMARY_FRESH_NONBUSY_IS_OBSERVED"),
    Witness("waiting-busy-episode-field-setup-control", "tests/AgentBroker.Core.Tests/WaitingMailChecks.cs", "core", ("--waiting-mail-only",),
            (('new[] { "BusyTimestamp", "BusyAt", "AdapterBusyTimestamp" }',
              'new[] { "BusyTimestamp", "BusyAt_missing_for_test", "AdapterBusyTimestamp" }', 1),),
            "WAITING_BUSY_EPISODE_FIELD_SETUP: BusyAt_missing_for_test"),
    Witness("a10-scope-schema-nullability-omitted", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--instructions-only",),
            (('SessionAddress? afterAddress = null, string? scope = "federated"',
              'SessionAddress? afterAddress = null, string scope = "federated"', 1),),
            "LIST_SESSIONS_SCOPE_SCHEMA: real tools/list publishes optional nullable string scope and its default/local behavior"),
)

# AgentBroker 1.10.5 D2 A8: metadata throttling must preserve source and busy-policy semantics.
A8_WAITING_DIRECTORY_WITNESSES = (
    Witness("a8-directory-interval-1900ms", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("    public static readonly TimeSpan DirectoryObservationInterval = TimeSpan.FromSeconds(2);\n", "    public static readonly TimeSpan DirectoryObservationInterval = TimeSpan.FromMilliseconds(1900);\n", 1),),
            "WAITING_DIRECTORY_BEFORE_INTERVAL"),
    Witness("a8-directory-interval-zero", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("    public static readonly TimeSpan DirectoryObservationInterval = TimeSpan.FromSeconds(2);\n", "    public static readonly TimeSpan DirectoryObservationInterval = TimeSpan.Zero;\n", 1),),
            "WAITING_DIRECTORY_RATE_BOUND"),
    Witness("a8-directory-reason-change-guard-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("            observation.LatestReason == reason && clock.GetElapsedTime(observation.LastCountedTimestamp, timestamp) is var elapsed &&\n", "            clock.GetElapsedTime(observation.LastCountedTimestamp, timestamp) is var elapsed &&\n", 1),),
            "WAITING_DIRECTORY_REASON_CHANGE_ENDS_BUSY"),
    Witness("a8-directory-negative-elapsed-guard-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("            elapsed >= TimeSpan.Zero && elapsed < WaitingMailPolicy.DirectoryObservationInterval;\n", "            elapsed < WaitingMailPolicy.DirectoryObservationInterval;\n", 1),),
            "WAITING_DIRECTORY_NEGATIVE_ELAPSED_REOBSERVED"),
    Witness("a8-directory-throttled-timestamp-advanced", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        if (!throttledDirectory)\n", "        if (throttledDirectory) observation.LastCountedTimestamp = timestamp;\n        if (!throttledDirectory)\n", 1),),
            "WAITING_DIRECTORY_AT_INTERVAL"),
    Witness("a8-directory-throttled-returns-before-policy", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        if (!throttledDirectory)\n", "        if (throttledDirectory) return;\n        if (!throttledDirectory)\n", 1),),
            "WAITING_DIRECTORY_POLICY_REGAIN_RESTARTS"),
    Witness("a8-adapter-native-busy-throttled", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        bool throttledDirectory = source == \"directory\" && observation.LatestSource == source &&\n", "        bool throttledDirectory = (source == \"directory\" || source == \"adapter\" && reason == \"native_context_busy\") && observation.LatestSource == source &&\n", 1),),
            "WAITING_NON_DIRECTORY_NOT_THROTTLED"),
    Witness("a8-directory-intervening-adapter-not-rearmed", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        bool throttledDirectory = source == \"directory\" && observation.LatestSource == source &&\n            observation.LatestReason == reason && clock.GetElapsedTime(observation.LastCountedTimestamp, timestamp) is var elapsed &&\n            elapsed >= TimeSpan.Zero && elapsed < WaitingMailPolicy.DirectoryObservationInterval;\n", "        bool throttledDirectory = source == \"directory\" &&\n            (observation.LatestSource == source && observation.LatestReason == reason ||\n                observation.LatestSource == \"adapter\" && observation.Reasons.ContainsKey((reason, source))) &&\n            clock.GetElapsedTime(observation.LastCountedTimestamp, timestamp) is var elapsed &&\n            elapsed >= TimeSpan.Zero && elapsed < WaitingMailPolicy.DirectoryObservationInterval;\n", 1),),
            "WAITING_DIRECTORY_ADAPTER_INTERLEAVING_REARMS_COUNT"),
    Witness("a8-runtime-notice-io-mislabels-native-adapter", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--waiting-mail-only",),
            (('                adapterErrors["waiting_mail"] = "waiting_mail_notice_write_failed";\n',
              '                adapterErrors["waiting_mail"] = "waiting_mail_notice_write_failed";\n                adapterErrors["claude-native"] = "adapter_failed";\n', 1),),
            "WAITING_RUNTIME_NOTICE_WRITE_FAILURE_ISOLATED_NO_SUBMISSION"),
)

# D2 A10 author self-review recipes: prior L2/A10 qualification records 36 executions / 34 source variants.
# See E/lanes/D2/L2-A10-QUALIFICATION.md; catalogue registration alone never qualifies a witness.
A10_DIRECTORY_SCOPE_WITNESSES = (
    Witness("a10-null-scope-default-omitted", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (('        scope ??= "federated";\n', '', 1),),
            "LIST_SESSIONS_NULL_SCOPE_DEFAULTS_FEDERATED: explicit null scope preserves omitted-scope ordered results and peer fetches"),
    # The same source variant is also qualified through the authenticated wire group; two executions, one source variant.
    Witness("a10-null-scope-wire-default-omitted", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--pagination-only",),
            (('        scope ??= "federated";\n', '', 1),),
            "LIST_SESSIONS_NULL_SCOPE_WIRE: explicit JSON null scope preserves the omitted-scope first page through authenticated MCP"),
    Witness("a10-local-return-ignored", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--list-sessions-scope-only",),
            (("            if (!includePeers) return result;\n", "", 1),),
            "LIST_SESSIONS_LOCAL_SCOPE_EXCLUDES_PEERS: local scope returns within 500 ms without starting the two-second peer fetch"),
    Witness("a10-local-return-before-busy-mapping", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--list-sessions-scope-only",),
            (("            for (int index = 0; index < result.Count; index++)\n                if (result[index] is { Activity: SessionActivity.Unknown } row && observations.SeenBusy(row.Address))\n                    result[index] = row with { Activity = SessionActivity.Busy };\n            if (!includePeers) return result;\n", "            if (!includePeers) return result;\n            for (int index = 0; index < result.Count; index++)\n                if (result[index] is { Activity: SessionActivity.Unknown } row && observations.SeenBusy(row.Address))\n                    result[index] = row with { Activity = SessionActivity.Busy };\n", 1),),
            "LIST_SESSIONS_LOCAL_SCOPE_PRESERVES_LOCAL_VIEW: the local caller retains private and Away rows and fresh native Busy presentation without any remote row"),
    Witness("a10-local-uses-peer-filter", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--list-sessions-scope-only",),
            (("        var result = store.PresentedDirectory(forPeer).ToList();\n", "        var result = store.PresentedDirectory(forPeer || !includePeers).ToList();\n", 1),),
            "LIST_SESSIONS_LOCAL_SCOPE_PRESERVES_LOCAL_VIEW: the local caller retains private and Away rows and fresh native Busy presentation without any remote row"),
    Witness("a10-local-pending-metadata-omitted", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("                !forPeer && session.Address.BrokerId == runtime.Store.BrokerId ? pendingCounts!.GetValueOrDefault(session.Address) : null,\n", "                forPeer && session.Address.BrokerId == runtime.Store.BrokerId ? pendingCounts!.GetValueOrDefault(session.Address) : null,\n", 1),),
            "LIST_SESSIONS_LOCAL_SCOPE_LOCAL_METADATA: zero pending counts remain available to the local caller"),
    Witness("a10-local-cursor-ignored", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("        if (afterAddress is not null) Run(() => { afterAddress.Validate(); return true; });\n", "        if (afterAddress is not null) Run(() => { afterAddress.Validate(); return true; });\n        if (scope == \"local\") afterAddress = null;\n", 1),),
            "LIST_SESSIONS_LOCAL_SCOPE_PAGINATION: a bounded local scan returns all nineteen ordered addresses once across two pages"),
    Witness("a10-default-local", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("SessionAddress? afterAddress = null, string? scope = \"federated\"", "SessionAddress? afterAddress = null, string? scope = \"local\"", 1),),
            "LIST_SESSIONS_DEFAULT_FEDERATED: omitting scope fetches the paired directory and includes its row"),
    Witness("a10-federated-injected-clock-ignored", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--list-sessions-scope-only",),
            (("                        var peerNow = Now;\n", "                        var peerNow = DateTimeOffset.UtcNow;\n", 1),),
            "LIST_SESSIONS_DEFAULT_FEDERATED: omitting scope fetches the paired directory and includes its row"),
    Witness("a10-federated-private-row-exposed", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--list-sessions-scope-only",),
            (("                            !s.IsPrivate && s.LeaseUntil > peerNow).Take(256).ToArray();\n", "                            s.LeaseUntil > peerNow).Take(256).ToArray();\n", 1),),
            "LIST_SESSIONS_DEFAULT_FEDERATED: omitting scope fetches the paired directory and includes its row"),
    Witness("a10-scope-validation-omitted", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("        if (scope is not (\"local\" or \"federated\")) throw ToolFailure(\"invalid_scope\");\n", "", 1),),
            "LIST_SESSIONS_INVALID_SCOPE: exact scope values are required before any directory clock read or peer fetch"),
    Witness("a10-scope-validation-after-directory", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("        if (scope is not (\"local\" or \"federated\")) throw ToolFailure(\"invalid_scope\");\n", "", 1), ("        var sessions = await runtime.DirectoryAsync(forPeer, cancellationToken, includePeers: scope == \"federated\");\n", "        var sessions = await runtime.DirectoryAsync(forPeer, cancellationToken, includePeers: scope == \"federated\");\n        if (scope is not (\"local\" or \"federated\")) throw ToolFailure(\"invalid_scope\");\n", 1),),
            "LIST_SESSIONS_INVALID_SCOPE: exact scope values are required before any directory clock read or peer fetch"),
    Witness("a10-scope-case-folded", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("        if (scope is not (\"local\" or \"federated\")) throw ToolFailure(\"invalid_scope\");\n", "        if (scope.ToLowerInvariant() is not (\"local\" or \"federated\")) throw ToolFailure(\"invalid_scope\");\n", 1),),
            "LIST_SESSIONS_INVALID_SCOPE: exact scope values are required before any directory clock read or peer fetch"),
    Witness("a10-scope-trimmed", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("        if (scope is not (\"local\" or \"federated\")) throw ToolFailure(\"invalid_scope\");\n", "        if (scope.Trim() is not (\"local\" or \"federated\")) throw ToolFailure(\"invalid_scope\");\n", 1),),
            "LIST_SESSIONS_INVALID_SCOPE: exact scope values are required before any directory clock read or peer fetch"),
    Witness("a10-scope-overrides-peer-authority", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--list-sessions-scope-only",),
            (("        bool forPeer = Caller != runtime.Store.BrokerId;\n        var sessions = await runtime.DirectoryAsync(forPeer, cancellationToken, includePeers: scope == \"federated\");\n", "        bool forPeer = false;\n        var sessions = await runtime.DirectoryAsync(forPeer, cancellationToken, includePeers: scope == \"federated\");\n", 1),),
            "LIST_SESSIONS_SCOPE_PEER_PRIVACY: both scopes preserve private-row and local-metadata boundaries and forbid transitive peer fetches"),
    Witness("a10-directory-caller-cancellation-detached", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--list-sessions-scope-only",),
            (("            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token, WaitStopping);\n", "            using var budget = CancellationTokenSource.CreateLinkedTokenSource(WaitStopping);\n", 1),),
            "LIST_SESSIONS_SCOPE_CANCELLATION: cancelling a federated listing cancels its already-started peer fetch"),
    Witness("a10-scope-tool-unpublished", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--instructions-only",),
            (("[McpServerTool(Name = \"list_sessions\", ReadOnly = true, OpenWorld = false),", "[McpServerTool(Name = \"list_sessions_scope_mutant\", ReadOnly = true, OpenWorld = false),", 1),),
            "LIST_SESSIONS_SCOPE_SCHEMA: real tools/list publishes optional nullable string scope and its default/local behavior"),
    Witness("a10-scope-description-omitted", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--instructions-only",),
            (("local returns this workstation only without fetching peers", "local returns this workstation", 1),),
            "LIST_SESSIONS_SCOPE_SCHEMA: real tools/list publishes optional nullable string scope and its default/local behavior"),
    Witness("a10-local-wire-cursor-ignored", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--pagination-only",),
            (("        if (afterAddress is not null) Run(() => { afterAddress.Validate(); return true; });\n", "        if (afterAddress is not null) Run(() => { afterAddress.Validate(); return true; });\n        if (scope == \"local\") afterAddress = null;\n", 1),),
            "LIST_SESSIONS_LOCAL_SCOPE_WIRE: explicit local scope traverses every local row once in the existing ordinal order"),
    Witness("a10-scope-guidance-mapping-omitted", "tools/AgentBroker.Worker/BrokerRecoveryGuidance.cs", "worker", ("--pagination-only",),
            (("        \"invalid_scope\" => new(code, \"list_sessions\",\n            \"Use scope local for this workstation only or federated for this workstation and explicitly paired brokers. Preserve caller permissions.\"),\n", "", 1),),
            "LIST_SESSIONS_INVALID_SCOPE_GUIDANCE: real MCP preserves the SDK error and appends exactly one supported-scope recovery hint"),
    Witness("a10-scope-error-untyped", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--pagination-only",),
            (("throw ToolFailure(\"invalid_scope\")", "throw new McpException(\"invalid_scope\")", 1),),
            "LIST_SESSIONS_INVALID_SCOPE_GUIDANCE: real MCP preserves the SDK error and appends exactly one supported-scope recovery hint"),
)

# AgentBroker 1.10.5 D2 A7: value identity and summary behavior, measured Core healthy count 113.
# The 32 A7 cases were rebuilt and qualified with sole-exception evidence in E/lanes/D2/a7/mutations-r1; later changed checks are requalified in their own rounds.
A7_WAITING_READ_WITNESSES = (
    Witness("a7-identity-address-reference-equality", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        receipt.AdmissionEpoch == observation.Admission && WaitIdentity.From(receipt.Message) == observation.Source;\n", "        receipt.AdmissionEpoch == observation.Admission && WaitIdentity.From(receipt.Message) == observation.Source && ReferenceEquals(receipt.Message.Sender, observation.Source.Sender) && ReferenceEquals(receipt.Message.Recipient, observation.Source.Recipient);\n", 1),),
            "WAITING_IDENTITY_EQUAL_VALUES_KEEP_HISTORY"),
    Witness("a7-identity-text-retained", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        DateTimeOffset ExpiresAt, int RemainingReplies)\n", "        DateTimeOffset ExpiresAt, int RemainingReplies, string Text)\n", 1), ("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies, message.Text);\n", 1),),
            "WAITING_IDENTITY_TEXT_CHANGE_KEEPS_HISTORY"),
    Witness("a7-expected-text-ignored", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                current.Message == expected.Message && waitingMail.TryGetValue(current.Message.Id, out var observation) && CurrentWait(current, observation)\n", "                WaitIdentity.From(current.Message) == WaitIdentity.From(expected.Message) && waitingMail.TryGetValue(current.Message.Id, out var observation) && CurrentWait(current, observation)\n", 1),),
            "WAITING_EXPECTED_OLD_TEXT_REFUSED"),
    Witness("a7-actual-admission-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        receipt.AdmissionEpoch == observation.Admission && WaitIdentity.From(receipt.Message) == observation.Source;\n", "        WaitIdentity.From(receipt.Message) == observation.Source;\n", 1),),
            "WAITING_ACTUAL_ADMISSION_CHANGE_INVALIDATES_HISTORY"),
    Witness("a7-identity-conversation-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            Guid.Empty, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_CONVERSATION_INVALIDATES_HISTORY"),
    Witness("a7-identity-reply-to-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, (Guid?)null, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_REPLY_TO_FROM_NULL_INVALIDATES_HISTORY"),
    Witness("a7-identity-reply-to-value-collapsed", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo.HasValue ? Guid.Empty : (Guid?)null, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_REPLY_TO_CHANGED_INVALIDATES_HISTORY"),
    Witness("a7-identity-sender-broker-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender with { BrokerId = Guid.Empty }, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_SENDER_BROKER_INVALIDATES_HISTORY"),
    Witness("a7-identity-sender-session-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender with { SessionId = \"\" }, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_SENDER_SESSION_INVALIDATES_HISTORY"),
    Witness("a7-identity-sender-incarnation-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender with { Incarnation = Guid.Empty }, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_SENDER_INCARNATION_INVALIDATES_HISTORY"),
    Witness("a7-identity-recipient-session-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient with { SessionId = \"\" },\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_RECIPIENT_SESSION_INVALIDATES_HISTORY"),
    Witness("a7-identity-recipient-incarnation-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient with { Incarnation = Guid.Empty },\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_RECIPIENT_INCARNATION_INVALIDATES_HISTORY"),
    Witness("a7-identity-created-at-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            default, message.ExpiresAt, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_CREATED_AT_INVALIDATES_HISTORY"),
    Witness("a7-identity-expires-at-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, default, message.RemainingReplies);\n", 1),),
            "WAITING_IDENTITY_EXPIRES_AT_INVALIDATES_HISTORY"),
    Witness("a7-identity-replies-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, message.RemainingReplies);\n", "        internal static WaitIdentity From(BrokerMessage message) => new(message.Id,\n            message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,\n            message.CreatedAt, message.ExpiresAt, 0);\n", 1),),
            "WAITING_IDENTITY_REMAINING_REPLIES_INVALIDATES_HISTORY"),
    Witness("a7-summary-incarnation-collapsed", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("            var indices = new Dictionary<SessionAddress, int>(targets.Length);\n", "            var indices = new Dictionary<string, int>(targets.Length, StringComparer.Ordinal);\n", 1), ("                indices.Add(targets[i].Address, i);\n", "                indices.Add(targets[i].Address.SessionId, i);\n", 1), ("                    !indices.TryGetValue(receipt.Message.Recipient, out int index)) continue;\n", "                    !indices.TryGetValue(receipt.Message.Recipient.SessionId, out int index)) continue;\n", 1),),
            "WAITING_SUMMARY_RECIPIENT_INCARNATION_IS_EXACT"),
    Witness("a7-summary-native-sender-routing", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                    !indices.TryGetValue(receipt.Message.Recipient, out int index)) continue;\n", "                    !indices.TryGetValue(sessions.TryGetValue(receipt.Message.Sender, out var nativeSender) && Native(nativeSender) ? receipt.Message.Sender : receipt.Message.Recipient, out int index)) continue;\n", 1),),
            "WAITING_SUMMARY_RECIPIENT_NOT_SENDER"),
    Witness("a7-summary-submitted-omitted", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                if (!NeedsRecipientReceipt(receipt, now) || receipt.Message.Recipient.BrokerId != state.BrokerId ||\n", "                if (receipt.Status == MessageStatus.Submitted || !NeedsRecipientReceipt(receipt, now) || receipt.Message.Recipient.BrokerId != state.BrokerId ||\n", 1),),
            "WAITING_SUMMARY_MIXED_STATES_AND_EXPIRY"),
    Witness("a7-summary-held-included", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                if (!NeedsRecipientReceipt(receipt, now) || receipt.Message.Recipient.BrokerId != state.BrokerId ||\n", "                if (!(NeedsRecipientReceipt(receipt, now) || receipt.Status == MessageStatus.Held && receipt.Message.ExpiresAt > now) || receipt.Message.Recipient.BrokerId != state.BrokerId ||\n", 1),),
            "WAITING_SUMMARY_MIXED_STATES_AND_EXPIRY"),
    Witness("a7-summary-expiry-delayed", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                if (!NeedsRecipientReceipt(receipt, now) || receipt.Message.Recipient.BrokerId != state.BrokerId ||\n", "                if (!NeedsRecipientReceipt(receipt, now - TimeSpan.FromTicks(2)) || receipt.Message.Recipient.BrokerId != state.BrokerId ||\n", 1),),
            "WAITING_SUMMARY_MIXED_STATES_AND_EXPIRY"),
    Witness("a7-summary-nonbusy-unobserved", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                    if (!count.Ready.Value || isBusy) { count.Blocked++; if (!observed) count.Unobserved++; }\n", "                    if (!count.Ready.Value || isBusy) { count.Blocked++; if (!isBusy) count.Unobserved++; }\n", 1),),
            "WAITING_SUMMARY_FRESH_NONBUSY_IS_OBSERVED"),
    Witness("a7-summary-oldest-tie-overwritten", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                if (count.Age is null || elapsed > count.Age) { count.Age = elapsed; count.Oldest = observation.BusyAt; }\n", "                if (count.Age is null || elapsed >= count.Age) { count.Age = elapsed; count.Oldest = observation.BusyAt; }\n", 1),),
            "WAITING_SUMMARY_OLDEST_AGE_TIE_KEEPS_FIRST"),
    Witness("a7-summary-oldest-by-utc", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (("                if (count.Age is null || elapsed > count.Age) { count.Age = elapsed; count.Oldest = observation.BusyAt; }\n", "                if (count.Oldest is null || observation.BusyAt < count.Oldest) { count.Age = elapsed; count.Oldest = observation.BusyAt; }\n", 1),),
            "WAITING_SUMMARY_OLDEST_USES_MONOTONIC_AGE"),
)

# D2 A7: real benchmark fixtures and the complete-summary guard.
def waiting_benchmark_fields(pending: int, cohort: str, samples: int) -> str:
    maximum = 64 if pending == 4096 else 1 if pending == 16 else 0
    observed_messages = pending if cohort == "fresh-busy" else 0
    return (f"scenario=waiting-mail, pending={pending}, cohort={cohort}, sessions=65, recipients=64, "
            f"maximumPerRecipient={maximum}, observedMessages={observed_messages}, samples={samples}, gapMilliseconds=500, "
            "firstQuerySample=0, queryTimes=6 finiteNonnegative=True, hashes=6 allMatch=True, expectedHashMatches=True, summarySessions=65")


def waiting_benchmark_shape_label(pending: int, cohort: str) -> str:
    return (f"BENCHMARK_WAITING_{pending}_{cohort.replace('-', '_').upper()}: expected exit=0, " +
            waiting_benchmark_fields(pending, cohort, 6) + "; observed exit=0, " +
            waiting_benchmark_fields(pending, cohort, 5))


A7_BENCHMARK_WAITING_WITNESSES = (
    Witness("a7-benchmark-waiting-shape-0-pending-only", "tests/AgentBroker.Worker.Tests/CoordinationBenchmark.WaitingMail.cs", "worker", ("--benchmark-validation-only",),
            (("                samples, gapMilliseconds, firstQuerySample = 0,\n", "                samples = samples - (pending == 0 && cohort == \"pending-only\" ? 1 : 0), gapMilliseconds, firstQuerySample = 0,\n", 1),),
            waiting_benchmark_shape_label(0, "pending-only")),
    Witness("a7-benchmark-waiting-shape-16-pending-only", "tests/AgentBroker.Worker.Tests/CoordinationBenchmark.WaitingMail.cs", "worker", ("--benchmark-validation-only",),
            (("                samples, gapMilliseconds, firstQuerySample = 0,\n", "                samples = samples - (pending == 16 && cohort == \"pending-only\" ? 1 : 0), gapMilliseconds, firstQuerySample = 0,\n", 1),),
            waiting_benchmark_shape_label(16, "pending-only")),
    Witness("a7-benchmark-waiting-shape-4096-pending-only", "tests/AgentBroker.Worker.Tests/CoordinationBenchmark.WaitingMail.cs", "worker", ("--benchmark-validation-only",),
            (("                samples, gapMilliseconds, firstQuerySample = 0,\n", "                samples = samples - (pending == 4096 && cohort == \"pending-only\" ? 1 : 0), gapMilliseconds, firstQuerySample = 0,\n", 1),),
            waiting_benchmark_shape_label(4096, "pending-only")),
    Witness("a7-benchmark-waiting-shape-0-fresh-busy", "tests/AgentBroker.Worker.Tests/CoordinationBenchmark.WaitingMail.cs", "worker", ("--benchmark-validation-only",),
            (("                samples, gapMilliseconds, firstQuerySample = 0,\n", "                samples = samples - (pending == 0 && cohort == \"fresh-busy\" ? 1 : 0), gapMilliseconds, firstQuerySample = 0,\n", 1),),
            waiting_benchmark_shape_label(0, "fresh-busy")),
    Witness("a7-benchmark-waiting-shape-16-fresh-busy", "tests/AgentBroker.Worker.Tests/CoordinationBenchmark.WaitingMail.cs", "worker", ("--benchmark-validation-only",),
            (("                samples, gapMilliseconds, firstQuerySample = 0,\n", "                samples = samples - (pending == 16 && cohort == \"fresh-busy\" ? 1 : 0), gapMilliseconds, firstQuerySample = 0,\n", 1),),
            waiting_benchmark_shape_label(16, "fresh-busy")),
    Witness("a7-benchmark-waiting-shape-4096-fresh-busy", "tests/AgentBroker.Worker.Tests/CoordinationBenchmark.WaitingMail.cs", "worker", ("--benchmark-validation-only",),
            (("                samples, gapMilliseconds, firstQuerySample = 0,\n", "                samples = samples - (pending == 4096 && cohort == \"fresh-busy\" ? 1 : 0), gapMilliseconds, firstQuerySample = 0,\n", 1),),
            waiting_benchmark_shape_label(4096, "fresh-busy")),
    Witness("a7-benchmark-waiting-summary-guard-omitted", "tests/AgentBroker.Worker.Tests/CoordinationBenchmark.WaitingMail.cs", "worker", ("--benchmark-validation-only",),
            (("                if (!actualBytes.AsSpan().SequenceEqual(expectedBytes))\n", "                if (!actualBytes.AsSpan().SequenceEqual(expectedBytes) && pending < 0)\n", 1),),
            "BENCHMARK_WAITING_COUNTS_GUARD: fresh-busy pending=16 with one missing seeded message expects exit=1, "
            "BENCHMARK-FAILED=True, summaryMismatch=True; observed exit=0, BENCHMARK-FAILED=False, summaryMismatch=False"),
)

D2_R2_WORKER_DIAGNOSTIC_WITNESSES = (
    Witness("a8-runtime-write-loop-reflection-precondition", "tests/AgentBroker.Worker.Tests/WaitingMailToolChecks.cs", "worker", ("--waiting-mail-only",),
            (('GetField("adapterErrors", System.Reflection.BindingFlags.Instance |\n',
              'GetField("adapterErrors_missing_for_test", System.Reflection.BindingFlags.Instance |\n', 1),),
            "WAITING_RUNTIME_WRITE_FAILURE_LOOP_REFLECTION_PRECONDITION: BrokerRuntime.adapterErrors resolves to the expected dictionary before the runtime starts."),
    Witness("a8-runtime-write-loop-first-discovery-precondition", "tests/AgentBroker.Worker.Tests/WaitingMailToolChecks.cs", "worker", ("--waiting-mail-only",),
            (('bool firstDiscoveryCompleted = await UntilAsync(() => adapter.Discoveries == 1 &&\n',
              'bool firstDiscoveryCompleted = await UntilAsync(() => adapter.Discoveries == -1 &&\n', 1),),
            "WAITING_RUNTIME_WRITE_FAILURE_LOOP_FIRST_DISCOVERY_PRECONDITION: the first discovery clears the seeded adapter error before the notice fault is armed."),
    Witness("a8-runtime-write-loop-notice-precondition", "tests/AgentBroker.Worker.Tests/WaitingMailToolChecks.cs", "worker", ("--waiting-mail-only",),
            (('        string fault = Path.Combine(fixture.Root, "store", "broker-state.json.next");\n        long failedBefore = fixture.Store.CommitTimings().Failed;\n        bool ownsFault = false;\n',
              '        string fault = Path.Combine(fixture.Root, "store", "broker-state.json.unused-for-test");\n        long failedBefore = fixture.Store.CommitTimings().Failed;\n        bool ownsFault = false;\n', 1),),
            "WAITING_RUNTIME_WRITE_FAILURE_LOOP_NOTICE_PRECONDITION: the real delivery loop reaches the armed write fault and records its waiting-mail error within the fixture deadline."),
    Witness("a8-runtime-write-loop-discovery-barrier-precondition", "tests/AgentBroker.Worker.Tests/WaitingMailToolChecks.cs", "worker", ("--waiting-mail-only",),
            (('            check(observedFailure,\n                "WAITING_RUNTIME_WRITE_FAILURE_LOOP_NOTICE_PRECONDITION: the real delivery loop reaches the armed write fault and records its waiting-mail error within the fixture deadline.");\n',
              '            check(observedFailure,\n                "WAITING_RUNTIME_WRITE_FAILURE_LOOP_NOTICE_PRECONDITION: the real delivery loop reaches the armed write fault and records its waiting-mail error within the fixture deadline.");\n            await adapter.DiscoverAsync(fixture.Store.BrokerId, stop.Token);\n', 1),),
            "WAITING_RUNTIME_WRITE_FAILURE_LOOP_DISCOVERY_BARRIER_PRECONDITION: the adapter completes exactly one discovery so later discovery cannot clear the injected error."),
)


WAITING_MAIL_R4_WORKER_WITNESSES = (
    Witness('waiting-runtime-admission-omitted', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('AdmitWaitingMailPass();', '', 1),), 'WAITING_RUNTIME_LOOP_ADMITS_AT_DUE'),
    Witness('waiting-runtime-error-key-omitted', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('adapterErrors["waiting_mail"] = "waiting_mail_notice_write_failed";', '', 1),), 'WAITING_RUNTIME_NOTICE_WRITE_FAILURE'),
    Witness('waiting-runtime-error-clear-omitted', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('adapterErrors.TryRemove("waiting_mail", out _);', '', 1),), 'WAITING_RUNTIME_NOTICE_RETRY_CLEARS_ERROR'),
    Witness('waiting-control-count-fields-swapped', 'tools/AgentBroker.Worker/LocalControlServer.cs', 'worker', ('--waiting-mail-only',), (('row.PendingCount, row.QueuedCount, row.BlockedCount, row.BusyCount, row.UnobservedBlockedCount,', 'row.QueuedCount, row.PendingCount, row.UnobservedBlockedCount, row.BusyCount, row.BlockedCount,', 1),), 'WAITING_CONTROL_DISTINCT_COUNTS'),
    Witness('waiting-runtime-backoff-guard-omitted', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('            if (waitingMailFailedAt is { } failed && observationClock.GetElapsedTime(failed) < TimeSpan.FromSeconds(5)) return;', '            _ = waitingMailFailedAt;', 1),), 'WAITING_RUNTIME_NOTICE_BACKOFF_SHARED_GATE'),
    Witness('waiting-runtime-backoff-timestamp-omitted', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('waitingMailFailedAt = observationClock.GetTimestamp();', '', 1),), 'WAITING_RUNTIME_NOTICE_BACKOFF_SHARED_GATE'),
    Witness('waiting-runtime-backoff-uses-utc', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('    // Four delivery loops share one monotonic advisory retry budget; ordinary selection stays outside this gate.\n    private readonly object waitingMailGate = new();\n    private long? waitingMailFailedAt;\n    private void AdmitWaitingMailPass()\n    {\n        lock (waitingMailGate)\n        {\n            var observationClock = clock ?? TimeProvider.System;\n            if (waitingMailFailedAt is { } failed && observationClock.GetElapsedTime(failed) < TimeSpan.FromSeconds(5)) return;\n            try\n            {\n                store.AdmitDueWaitingMailNotices();\n                waitingMailFailedAt = null; adapterErrors.TryRemove("waiting_mail", out _);\n            }\n            catch (Exception error) when (error is IOException or UnauthorizedAccessException)\n            {\n                waitingMailFailedAt = observationClock.GetTimestamp();\n                adapterErrors["waiting_mail"] = "waiting_mail_notice_write_failed";\n            }\n        }\n    }\n\n', '    // Four delivery loops share one monotonic advisory retry budget; ordinary selection stays outside this gate.\n    private readonly object waitingMailGate = new();\n    private long? waitingMailFailedAt;\n    private void AdmitWaitingMailPass()\n    {\n        lock (waitingMailGate)\n        {\n            var observationClock = clock ?? TimeProvider.System;\n            if (waitingMailFailedAt is { } failed && TimeSpan.FromTicks(observationClock.GetUtcNow().UtcTicks - failed) < TimeSpan.FromSeconds(5)) return;\n            try\n            {\n                store.AdmitDueWaitingMailNotices();\n                waitingMailFailedAt = null; adapterErrors.TryRemove("waiting_mail", out _);\n            }\n            catch (Exception error) when (error is IOException or UnauthorizedAccessException)\n            {\n                waitingMailFailedAt = observationClock.GetUtcNow().UtcTicks;\n                adapterErrors["waiting_mail"] = "waiting_mail_notice_write_failed";\n            }\n        }\n    }\n\n', 1),), 'WAITING_RUNTIME_NOTICE_BACKOFF_SUPPRESSES_WRITES'),
    Witness('waiting-runtime-backoff-one-second-early', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('            if (waitingMailFailedAt is { } failed && observationClock.GetElapsedTime(failed) < TimeSpan.FromSeconds(5)) return;', '            if (waitingMailFailedAt is { } failed && observationClock.GetElapsedTime(failed) < TimeSpan.FromSeconds(4)) return;', 1),), 'WAITING_RUNTIME_NOTICE_BACKOFF_SUPPRESSES_WRITES'),
    Witness('waiting-runtime-backoff-one-second-late', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('            if (waitingMailFailedAt is { } failed && observationClock.GetElapsedTime(failed) < TimeSpan.FromSeconds(5)) return;', '            if (waitingMailFailedAt is { } failed && observationClock.GetElapsedTime(failed) < TimeSpan.FromSeconds(6)) return;', 1),), 'WAITING_RUNTIME_NOTICE_BACKOFF_RETRIES_AT_BOUNDARY'),
    Witness('waiting-runtime-backoff-shared-lock-omitted', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('lock (waitingMailGate)', 'if (waitingMailGate is not null)', 1),), 'WAITING_RUNTIME_NOTICE_BACKOFF_SHARED_GATE'),
)

# CR4-4 isolated Worker26 smoke662A432D and two killing controls9A3362F4; integration test adoption is separate.
NONIO_CR4_4_WITNESSES = (
    Witness('waiting-runtime-nonio-caught-as-noncancel', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('catch (Exception error) when (error is IOException or UnauthorizedAccessException)', 'catch (Exception error) when (error is not OperationCanceledException)', 1),), 'WAITING_RUNTIME_NONIO_PROPAGATES_WITHOUT_BACKOFF'),
    Witness('waiting-runtime-nonio-catch-all', 'tools/AgentBroker.Worker/BrokerRuntime.cs', 'worker', ('--waiting-mail-only',), (('catch (Exception error) when (error is IOException or UnauthorizedAccessException)', 'catch (Exception)', 1),), 'WAITING_RUNTIME_NONIO_PROPAGATES_WITHOUT_BACKOFF'),
)

# Adopted F18 v3 registration: guidance controls and restored groups qualified in FC427CCD.
F18_V3_PROSPECTIVE_WITNESSES = (
    Witness('channel-instructions-over-1800', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('        "\\nAfter 5 minutes of fresh observed Busy or codex_wake_queued awaiting ack, local senders may get a nonterminal advisory. Worker restart resets timing. Wait data is local.";', '        "\\nAfter 5 minutes of fresh observed Busy or codex_wake_queued awaiting ack, local senders may get a nonterminal advisory. Worker restart resets timing. Wait data is local." + "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";', 1),), 'CARD_CHANNEL_BOUND: initialize carries the actual channel instructions within their separate 1800-character bound'),
    Witness('channel-instructions-bound-raised', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('internal const int MaximumInstructionsLength = 1800;', 'internal const int MaximumInstructionsLength = 2048;', 1),), 'CARD_CHANNEL_BOUND: initialize carries the actual channel instructions within their separate 1800-character bound'),
    Witness('channel-reply-local-receive-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('        "unexpired Accepted, Submitting, Submitted or Uncertain parent only when both peers are local and the recipient row has Receive, and both records use the same storage: " +', '        "unexpired Accepted, Submitting, Submitted or Uncertain parent: " +', 1),), 'CARD_CHANNEL_REPLY_RECEIPT_GUIDANCE: actual initialize and tool descriptions explain conditional text removal, retention and Held completion'),
    Witness('channel-held-completion-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('        "then Delivered when done. Held does not extend the original deadline; mark Delivered before it expires. " +', '        "Held does not extend the original deadline; mark Delivered before it expires. " +', 1),), 'CARD_CHANNEL_REPLY_RECEIPT_GUIDANCE: actual initialize and tool descriptions explain conditional text removal, retention and Held completion'),
    Witness('channel-tool-reply-atomic-text-removal-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('both records use the same storage: Delivered/reply_receipt removes its text atomically with the reply. Retain content first;', 'both records use the same storage. Retain content first;', 1),), 'CARD_CHANNEL_REPLY_RECEIPT_GUIDANCE: actual initialize and tool descriptions explain conditional text removal, retention and Held completion'),
    Witness('channel-held-deadline-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('        "then Delivered when done. Held does not extend the original deadline; mark Delivered before it expires. " +', '        "then Delivered when done. " +', 1),), 'CARD_CHANNEL_HELD_DEADLINE: actual initialize and tool descriptions require Delivered before the original Held deadline'),
    Witness('channel-ack-permission-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('        "A reply leaves Held unchanged. If not replying or the reply is ineligible, acknowledge Delivered when permitted; " +', '        "A reply leaves Held unchanged. If not replying or the reply is ineligible, acknowledge Delivered; " +', 1),), 'CARD_CHANNEL_ACK_PERMISSION: fallback acknowledgement is conditional in actual initialize and tool descriptions'),
    Witness('card-threshold-distorted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',), (('After 5 minutes of fresh observed Busy', 'After 4 minutes of fresh observed Busy', 1),), 'CARD_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('card-codex-queue-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',), ((' or codex_wake_queued awaiting ack', '', 1),), 'CARD_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('card-freshness-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',), (('fresh observed Busy', 'Busy', 1),), 'CARD_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('card-advisory-is-failure', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',), (('a nonterminal advisory', 'a failure', 1),), 'CARD_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('card-restart-reset-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',), (('Worker restart resets timing. ', '', 1),), 'CARD_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('card-local-only-waits-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',), (('Wait data is local.', 'Wait data is shared.', 1),), 'CARD_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('channel-threshold-distorted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('After 5 minutes of fresh observed Busy', 'After 4 minutes of fresh observed Busy', 1),), 'CARD_CHANNEL_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('channel-codex-queue-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), ((' or codex_wake_queued awaiting ack', '', 1),), 'CARD_CHANNEL_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('channel-freshness-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('fresh observed Busy', 'Busy', 1),), 'CARD_CHANNEL_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('channel-advisory-is-failure', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('a nonterminal advisory', 'a failure', 1),), 'CARD_CHANNEL_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('channel-restart-reset-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('Worker restart resets timing. ', '', 1),), 'CARD_CHANNEL_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('channel-local-only-waits-omitted', 'tools/AgentBroker.Worker/McpChannelBridge.cs', 'worker', ('--channel-only',), (('Wait data is local.', 'Wait data is shared.', 1),), 'CARD_CHANNEL_WAITING_ADVISORY: initialize describes the shared five-minute Busy or unacknowledged Codex advisory, restart timing and local wait data'),
    Witness('card-churn-budget-omitted', 'tools/AgentBroker.Worker/BrokerInstructions.cs', 'worker', ('--instructions-only',), (('At remainingReplies 0, send with the same conversationId; replies count hops.', 'Keep using replies.', 1),), 'CARD_CHURN_AND_BUDGET: the card says how to recover from a changed incarnation and from a spent reply budget'),
    Witness('card-wait-for-receipt-waits-description-omitted', 'tools/AgentBroker.Worker/BrokerTools.cs', 'worker', ('--instructions-only',), (('     Description("Wait up to timeoutSeconds (0..25, default 20) for the outcome of a message your session sent. Returns its receipt without text as soon as it is Delivered, Held, Refused, Expired or Uncertain, or the current receipt when the deadline passes. readAt is the broker\'s read time; updatedAt with reason recipient_receipt or reply_receipt is the recipient acknowledgement time. busySince is the first fresh busy observation from a local directory or native adapter, including a queued or Submitted message; it proves observed activity, not execution progress. Acknowledgement appears here or in get_message_receipt, not as incoming mail. Delivered means receipt, not work completion. This uses the sender\'s one receipt wait (wait_in_progress), which may run beside its incoming wait, and renews it. Local-only waits may include observed reasons, source, firstAt, lastAt and count; this process-local metadata resets on worker restart and proves neither delivery nor progress.")]', '     Description("Wait up to timeoutSeconds (0..25, default 20) for the outcome of a message your session sent. Returns its receipt without text as soon as it is Delivered, Held, Refused, Expired or Uncertain, or the current receipt when the deadline passes. readAt is the broker\'s read time; updatedAt with reason recipient_receipt or reply_receipt is the recipient acknowledgement time. busySince is the first fresh busy observation from a local directory or native adapter, including a queued or Submitted message; it proves observed activity, not execution progress. Acknowledgement appears here or in get_message_receipt, not as incoming mail. Delivered means receipt, not work completion. This uses the sender\'s one receipt wait (wait_in_progress), which may run beside its incoming wait, and renews it.")]', 1),), 'CARD_LOCAL_WAITS_DESCRIPTIONS: tools/list describes local observed wait reasons, source, first/last times and counts, restart reset and no delivery or progress claim'),
    Witness('card-get-message-receipt-waits-description-omitted', 'tools/AgentBroker.Worker/BrokerTools.cs', 'worker', ('--instructions-only',),
            (('To wait for a receipt instead of polling, use wait_for_receipt. Local-only waits may include observed reasons, source, firstAt, lastAt and count; this process-local metadata resets on worker restart and proves neither delivery nor progress.',
              'To wait for a receipt instead of polling, use wait_for_receipt.', 1),),
            'CARD_LOCAL_WAITS_DESCRIPTIONS: tools/list describes local observed wait reasons, source, first/last times and counts, restart reset and no delivery or progress claim'),
)


# D2 L2 peer-directory lease presentation. Source-only registration; root must retain rebuilt qualification.
# Exact first/sole labels below follow the directory-shape group's unchanged assertion order.
# WITNESS (positive/dominated): DIRECTORY_PEER_CLOCK_OFFSET_KEPT_AHEAD and DIRECTORY_PEER_CLOCK_ZERO_OFFSET.
# WITNESS (null offset, direct observation-policy coverage elsewhere): UNUSABLE_IGNORED_not_checked,
# UNUSABLE_IGNORED_missing_date, UNUSABLE_IGNORED_invalid_date, UNUSABLE_IGNORED_local_clock_changed,
# UNUSABLE_IGNORED_transport_unavailable (all with DIRECTORY_PEER_CLOCK_ prefix).
# Private/transitive aspects remain WITNESS of the earlier DIRECTORY_SHAPE_RUNTIME_FILTERING guard.
# The composed --directory-shape-only group measured 45; see E/lanes/D2/checks/l2-a10-r2/workerdirectoryshape.stdout.log.
L2_PEER_DIRECTORY_WITNESSES = (
    Witness("l2-directory-real-clock", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                        var peerNow = Now;\n", "                        var peerNow = DateTimeOffset.UtcNow;\n", 1),),
            "DIRECTORY_PEER_CLOCK_INJECTED_NOW"),
    Witness("l2-directory-offset-not-applied", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                            try { peerNow += TimeSpan.FromSeconds(offset); }\n", "                            try { _ = offset; }\n", 1),),
            "DIRECTORY_PEER_CLOCK_OFFSET_KEPT_BEHIND"),
    Witness("l2-directory-offset-sign-reversed", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                            try { peerNow += TimeSpan.FromSeconds(offset); }\n", "                            try { peerNow -= TimeSpan.FromSeconds(offset); }\n", 1),),
            "DIRECTORY_PEER_CLOCK_OFFSET_KEPT_BEHIND"),
    Witness("l2-directory-positive-offset-not-applied", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                            try { peerNow += TimeSpan.FromSeconds(offset); }\n", "                            try { peerNow += TimeSpan.FromSeconds(Math.Min(offset, 0)); }\n", 1),),
            "DIRECTORY_PEER_CLOCK_EXPIRED_DROPPED_AHEAD"),
    Witness("l2-directory-exact-expiry-kept", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("s.LeaseUntil > peerNow", "s.LeaseUntil >= peerNow", 1),),
            "DIRECTORY_PEER_CLOCK_EXPIRED_DROPPED_BEHIND"),
    Witness("l2-directory-warning-required", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("{ State: \"observed\", OffsetSeconds: { } offset }", "{ State: \"observed\", Warning: true, OffsetSeconds: { } offset }", 1),),
            "DIRECTORY_PEER_CLOCK_MEASURED_WITHOUT_WARNING"),
    Witness("l2-directory-overflow-fallback-omitted", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                            catch (OverflowException) { }\n", "", 1),),
            "DIRECTORY_PEER_CLOCK_UNREPRESENTABLE_OFFSET_IGNORED"),
    Witness("l2-directory-argument-fallback-omitted", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                            catch (ArgumentException) { } // An unusable/out-of-range offset contributes no adjustment.\n", "", 1),),
            "DIRECTORY_PEER_CLOCK_NAN_OFFSET_IGNORED"),
    Witness("l2-directory-date-range-fallback-omitted", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                            catch (ArgumentException) { } // An unusable/out-of-range offset contributes no adjustment.\n", "                            catch (ArgumentException error) when (error is not ArgumentOutOfRangeException) { } // An unusable/out-of-range offset contributes no adjustment.\n", 1),),
            "DIRECTORY_PEER_CLOCK_DATE_RANGE_OFFSET_IGNORED"),
    Witness("l2-directory-freshness-bound-exclusive", "tools/AgentBroker.Worker/Federation/PeerClockObservations.cs", "worker", ("--directory-shape-only",),
            (("age > MaximumAge ? \"stale\" : sample.View.State", "age >= MaximumAge ? \"stale\" : sample.View.State", 1),),
            "DIRECTORY_PEER_CLOCK_FRESH_AT_FIVE_MINUTES"),
    Witness("l2-directory-rtt-bound-exclusive", "tools/AgentBroker.Worker/Federation/PeerClockObservations.cs", "worker", ("--directory-shape-only",),
            (("roundTrip > MaximumRoundTrip ? \"high_latency\" : \"observed\"", "roundTrip >= MaximumRoundTrip ? \"high_latency\" : \"observed\"", 1),),
            "DIRECTORY_PEER_CLOCK_MEASURED_AT_TWO_SECONDS"),
    Witness("l2-directory-usable-state-omitted", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("{ State: \"observed\", OffsetSeconds: { } offset }", "{ OffsetSeconds: { } offset }", 1),),
            "DIRECTORY_PEER_CLOCK_UNUSABLE_IGNORED_high_latency"),
    Witness("l2-directory-stale-offset-applied", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("{ State: \"observed\", OffsetSeconds: { } offset }", "{ State: \"observed\" or \"stale\", OffsetSeconds: { } offset }", 1),),
            "DIRECTORY_PEER_CLOCK_UNUSABLE_IGNORED_stale"),
    Witness("l2-directory-wrong-peer-clock", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("federation.ClockObservations.FirstOrDefault(view => view.BrokerId == peer.BrokerId)", "federation.ClockObservations.FirstOrDefault()", 1),),
            "DIRECTORY_PEER_CLOCK_OTHER_PEER_IGNORED"),
    Witness("l2-directory-views-before-response", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                        var remote = await federation.GetDirectoryAsync(peer, peerToken).WaitAsync(peerToken);\n", "                        var peerClockViews = federation.ClockObservations;\n                        var remote = await federation.GetDirectoryAsync(peer, peerToken).WaitAsync(peerToken);\n", 1), ("federation.ClockObservations.FirstOrDefault(view => view.BrokerId == peer.BrokerId)", "peerClockViews.FirstOrDefault(view => view.BrokerId == peer.BrokerId)", 1),),
            "DIRECTORY_PEER_CLOCK_READ_AFTER_RESPONSE"),
    Witness("l2-directory-local-now-before-response", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-shape-only",),
            (("                        var peerNow = Now;\n", "", 1), ("                        var remote = await federation.GetDirectoryAsync(peer, peerToken).WaitAsync(peerToken);\n", "                        var peerNow = Now;\n                        var remote = await federation.GetDirectoryAsync(peer, peerToken).WaitAsync(peerToken);\n", 1),),
            "DIRECTORY_PEER_CLOCK_LOCAL_NOW_AFTER_RESPONSE"),
)

# ---- 1.10.5 lane F: file attachments between paired brokers (design: marathon-1105 ITEM-DESIGNS "Lane F" + lead decisions
# D-1..D-9). Each recipe removes or weakens one guard and names the first check that must fail. The Network recipes run
# real paired nodes over mutual TLS; four of them wait out a 40 s bounded state, so this set takes about 35-40 minutes.
ATTACHMENT_FED = "tools/AgentBroker.Worker/Federation/PeerFederation.Attachments.cs"
ATTACHMENT_GROUP = ("--attachments-only",)
# Lane attach-pairing: the recipient's whole attachment gate (attachments on, and the sender paired).
STORE_SOURCE_R3 = "src/AgentBroker.Core/BrokerStore.cs"
GATE_LINE = "        if (attachments is not { Enabled: true } || peer is null)\n"
# ---- lane 1108-p: attachment pull lifetime ----
ATTACHMENT_LIFECYCLE_GROUP = ("--attachment-lifecycle-only",)
ATTACHMENT_FINISH_GROUP = ("--attachment-finish-only",)
ATTACHMENT_LIFECYCLE_WITNESSES = (
    Witness("attachment-shutdown-skips-pull-join", "tools/AgentBroker.Worker/Federation/PeerFederation.cs", "network", ATTACHMENT_FINISH_GROUP,
            (("finally { await pullsStopped; }", "finally { _ = pullsStopped; }", 1),),
            "ATTACHMENT_SHUTDOWN_CURRENT: federation disposal waits for an active inbound pull to finish"),
    Witness("attachment-shutdown-forgets-retired", ATTACHMENT_FED, "network", ATTACHMENT_FINISH_GROUP,
            (("pending = pullLifetimes.Select(pull => pull.Task).ToArray();", "pending = pulls.Values.Select(pull => pull.Task).ToArray();", 1),),
            "ATTACHMENT_SHUTDOWN_RETIRED: federation disposal waits for a retired inbound pull to finish"),
    Witness("attachment-abandon-disposed-source", ATTACHMENT_FED, "network", ATTACHMENT_LIFECYCLE_GROUP,
            (("            try { cancel.Cancel(); }\n            catch (ObjectDisposedException) { }\n",
              "            cancel.Cancel();\n", 1),),
            "ATTACHMENT_ABANDON_DISPOSED_SOURCE: cancellation after another owner retired the pull returns normally"),
    Witness("attachment-shared-source-dispose-once", ATTACHMENT_FED, "network", ATTACHMENT_LIFECYCLE_GROUP,
            (("if (Interlocked.Exchange(ref disposalScheduled, 1) != 0) return;",
              "Interlocked.Exchange(ref disposalScheduled, 1);", 1),),
            "ATTACHMENT_SHARED_SOURCE_DISPOSED_ONCE: two owners retiring a completed pull release its linked source once"),
    Witness("attachment-dispose-before-pull-finishes", ATTACHMENT_FED, "network", ATTACHMENT_LIFECYCLE_GROUP,
            (("            Task.ContinueWith(_ =>", "            System.Threading.Tasks.Task.CompletedTask.ContinueWith(_ =>", 1),),
            "ATTACHMENT_SOURCE_LIVES_THROUGH_PULL: the linked source stays usable until its task finishes and is then disposed"),
    Witness("attachment-abandon-active-cancel", ATTACHMENT_FED, "network", ATTACHMENT_LIFECYCLE_GROUP,
            (("state.RequestCancellation(); DisposeWhenDone(state);", "DisposeWhenDone(state);", 1),),
            "ATTACHMENT_ABANDON_CANCELS_ACTIVE_PULL: Abandon cancels the outstanding file request for the registered pull"),
)
ATTACHMENT_WITNESSES = (
    Witness("attachment-file-count", "src/AgentBroker.Core/AttachmentEnvelope.cs", "core", ATTACHMENT_GROUP,
            (("    public const int MaximumFiles = 4;", "    public const int MaximumFiles = 5;", 1),),
            "ATTACHMENT_ENVELOPE_BOUNDS: five files are Invalid"),
    Witness("attachment-local-only", "tools/AgentBroker.Worker/BrokerTools.Attachments.cs", "worker", ATTACHMENT_GROUP,
            (("        RequireLocalAttachments();\n        CheckParticipant(sender);", "        CheckParticipant(sender);", 1),),
            "ATTACHMENT_TOOLS_LOCAL_ONLY: a paired broker's caller is refused both tools and no file is opened"),
    Witness("attachment-envelope-reserved", TOOLS, "worker", ATTACHMENT_GROUP,
            (("        RequireNotEnvelope(text);\n        return Run(() =>\n        {\n            var receipt = runtime.Store.Send(",
              "        return Run(() =>\n        {\n            var receipt = runtime.Store.Send(", 1),),
            "ATTACHMENT_ENVELOPE_RESERVED: send, send_message and reply refuse envelope text; ordinary JSON text still sends"),
    Witness("attachment-source-reparse", "tools/AgentBroker.Worker/Attachments/AttachmentSource.cs", "worker", ATTACHMENT_GROUP,
            (("                if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0) throw Invalid();",
              "                _ = File.GetAttributes(component);", 1),),
            # Round 2: F-9's final-path compare refuses a junction in a SOURCE path too, so the walk's isolating check is now
            # the recipient's own read (fetch through a planted junction).
            "ATTACHMENT_FETCH_NO_JUNCTION: fetch never follows a junction planted for a received folder; the file reports missing"),
    Witness("attachment-deferral", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ATTACHMENT_GROUP,
            (("             pending.Code == AttachmentCodes.FetchPending)", '             pending.Code == "attachment_fetch_pending_mutant")', 1),),
            "ATTACHMENT_DEFERRAL_MAPPED: attachment_fetch_pending releases the message unsubmitted for a later forward"),
    Witness("attachment-refusal-codes", "tools/AgentBroker.Worker/Federation/PeerAdmissionRefusal.cs", "worker", ATTACHMENT_GROUP,
            ((' &&\n                !AgentBroker.Core.AttachmentCodes.IsAdmissionCode(code)) return false;',
              ') return false;', 1),),
            "ATTACHMENT_REFUSAL_CODES_TRAVEL: the attachment admission codes are read as refusals; an unknown code stays unknown"),
    Witness("attachment-option-default", "tools/AgentBroker.Worker/WorkerOptions.cs", "worker", ATTACHMENT_GROUP,
            (('            EnableAttachments = Bool("--attachments", false),', '            EnableAttachments = Bool("--attachments", true),', 1),),
            "ATTACHMENT_OPTION_DEFAULT_OFF: attachments are off unless --attachments true is passed once"),
    # Lane attach-pairing (AttachmentChecks.Pairing.cs). Check d: the retired control operation answers ok again, as a saved change.
    Witness("attachment-pairing-peer-choice", "tools/AgentBroker.Worker/LocalControlServer.cs", "worker", ATTACHMENT_GROUP,
            (("            case PeerAttachmentsOperation: return new(false, PeerAttachmentsRetired);\n",
              "            case PeerAttachmentsOperation: return new(true, \"ok\", Snapshot());\n", 1),),
            "ATTACHMENT_PEER_CHOICE_RETIRED: an older pane's peer-attachments request, allow or stop, attachments on or off, paired or not, is answered attachments_follow_pairing, never ok, and changes nothing"),
    # The view's AllowedBrokers stops naming the paired brokers, so an older pane would show none of them as able to send.
    Witness("attachment-pairing-view-shape", "tools/AgentBroker.Worker/Attachments/AttachmentStore.cs", "worker", ATTACHMENT_GROUP,
            (("Enabled ? (peers ?? store.Peers()).Select(peer => peer.BrokerId).ToArray() : []", "Array.Empty<Guid>()", 1),),
            "ATTACHMENT_VIEW_SHAPE_BOTH_WAYS: an older pane reads this worker's status and sees every paired broker allowed while attachments are on and none while off, and this protocol still reads an older worker's allow list, unreadable list and unsaved change"),
    # Lane attach-pairing, review round. Finding 1: StillPaired's two clauses, one re-pair case each.
    Witness("attachment-r2b-repair-pairedat", STORE_SOURCE_R3, "network", ATTACHMENT_GROUP,
            # R3: a same-certificate pairing no longer rotates the generation (StillPaired's PairedAt clause is gone; the
            # generation stamp carries it).
            # Lane 1211-revoke r5e (F9): re-pointed; this lane's r4/r5a moved the line, so the anchor matched 0 times.
            # AuthorizePeerCore no longer has `existing`; TryAdd keeps the generation a pairing of the same broker already holds.
            (("        peerAuthorizations[peer.BrokerId] = Guid.NewGuid();", "        peerAuthorizations.TryAdd(peer.BrokerId, Guid.NewGuid());", 1),),
            "ATTACHMENT_REPAIRED_BEFORE_ADMISSION: the same broker and certificate paired again after the files arrived but before admission refuse the message attachments_refused_by_policy and keep nothing"),
    # attachment-r2b-repair-certificate RETIRED in R3: StillPaired's certificate clause is gone. A new certificate always comes
    # through a revoke (AuthorizePeer refuses peer_identity_changed otherwise), and the revoke removes the generation, so no
    # mutant can reach ATTACHMENT_RECERTIFIED_BEFORE_ADMISSION before the revoke checks (ATTACHMENT_REVOKED_MID_PULL) fail.
    # Lane attach-pairing R3 (Codex D's cross-family review). Finding 1: the pairing generation TLS authenticated is carried to
    # the attachment gate, the body recheck and the store's commit; a location-only refresh keeps it.
    # R4: AuthenticatedPairing reads the record of the authenticating generation in one store operation (AuthorizedPeer). The
    # mutant takes whatever pairing holds the broker ID now. Since R4 the pull is held to the authenticating generation too and
    # refuses on its own, so the label also asserts that no pull started.
    Witness("attachment-gate-authenticated-pairing", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("    private PeerTrust? AuthenticatedPairing(AuthenticatedPeer authenticated) => store.AuthorizedPeer(authenticated.Authorization);",
              "    private PeerTrust? AuthenticatedPairing(AuthenticatedPeer authenticated) => store.Peers().SingleOrDefault(candidate => candidate.BrokerId == authenticated.BrokerId);", 1),),
            "ATTACHMENT_REPAIRED_AFTER_AUTHENTICATION_REFUSED: a new pairing under another certificate after the request authenticated and before the attachment gate is refused attachments_refused_by_policy before any pull starts, with no file request and nothing kept"),
    Witness("attachment-route-body-generation", "tools/AgentBroker.Worker/Federation/PeerFederation.cs", "network", ATTACHMENT_GROUP,
            (("            Current(caller.Authorization);\n", "", 1),),
            "ATTACHMENT_REPAIRED_DURING_UPLOAD_REFUSED: a new pairing of the same broker while the request body is read ends the pairing that authenticated it, so the post-body recheck refuses the request and nothing is admitted"),
    Witness("attachment-refresh-keeps-generation", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("admitted = store.Accept(message, authenticated.Authorization, principal);",
              "admitted = store.Accept(message, store.CapturePeerAuthorization(peer!) ?? throw new BrokerException(BrokerStore.PeerAuthorizationChanged, \"changed\"), principal);", 1),),
            "ATTACHMENT_REFRESH_KEEPS_PAIRING: a location-only refresh of the pairing between authentication and admission keeps it, so the message is admitted with its file"),
    # Finding 2: R0 and the in-gate known test take completed admissions only. R4: both are one store operation
    # (AcceptIfCompleted); each mutant answers any stored record through the broker-ID overload again.
    Witness("attachment-r0-completed-only", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (store.AcceptIfCompleted(message, caller, principal) is { } completed) return Results.Json(completed, Json);",
              "        if ((store.FindReceipt(message.Id) is not null ? store.Accept(message, caller, principal) : null) is { } completed) return Results.Json(completed, Json);", 1),),
            "ATTACHMENT_INCOMPLETE_PUBLICATION_RECHECKED: a received envelope whose publication is incomplete is promoted only after its files are pulled again and only under the pairing that authenticated the retry"),
    Witness("attachment-known-completed-only", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    try { admitted = store.AcceptIfCompleted(message, caller, principal); }",
              "                    try { admitted = store.FindReceipt(message.Id) is not null ? store.Accept(message, caller, principal) : null; }", 1),),
            "ATTACHMENT_INCOMPLETE_PUBLICATION_RECHECKED: a received envelope whose publication is incomplete is promoted only after its files are pulled again and only under the pairing that authenticated the retry"),
    # Finding 3: serve start checks the authenticated generation and the outbound receipt's current eligibility. R4: both in
    # one store operation (DecideForAuthorizedPeer); the generation mutant drops the store's half, the eligibility mutant the
    # receipt's.
    Witness("attachment-serve-start-generation", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    switch (store.DecideForAuthorizedPeer(authenticated.Authorization, id, ServeDecision(caller)))",
              "                    switch ((bool?)ServeDecision(caller)(store.FindReceiptWithText(id)))", 1),),
            "ATTACHMENT_SERVE_START_RECHECKED: a file request is served only if, at serve start, the pairing that authenticated it is still current and its outbound message is still eligible"),
    Witness("attachment-serve-start-eligibility", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    switch (store.DecideForAuthorizedPeer(authenticated.Authorization, id, ServeDecision(caller)))",
              "                    switch (store.DecideForAuthorizedPeer(authenticated.Authorization, id, _ => true))", 1),),
            "ATTACHMENT_SERVE_START_RECHECKED: a file request is served only if, at serve start, the pairing that authenticated it is still current and its outbound message is still eligible"),
    # Finding 2: the in-gate R0 test, retargeted from attachment-r6-r0-before-allow to a re-pair between two forwards'
    # admissions; finding 3: with `known ||` gone from the pairing check, its use in the admission condition is killable too.
    Witness("attachment-r6-r0-before-pairing", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    try { admitted = store.AcceptIfCompleted(message, caller, principal); }", "                    try { admitted = null; }", 1),),
            "ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED: once one forward admitted a message, another forward of it is answered with the admitted receipt by the store, after the same broker was paired again and after its file was removed, and the files that remain stay"),
    # attachment-r6-known-admits, RESTORED in R5. R4 retired it as an equivalent mutant; Codex D's review of R4 showed it is
    # not: dropping `!known` adds a second, generation-aware store call after the in-gate completed decision, and that call can
    # age a pending receipt or read a newer disposition. ATTACHMENT_KNOWN_ANSWER_ONE_DECISION records Delivered right after the
    # decision (the AfterCompletedDecision seam), so the mutant answers Delivered where the one decision answered Accepted.
    Witness("attachment-r6-known-admits", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    if (!known && present && !otherText)", "                    if (present && !otherText)", 1),),
            "ATTACHMENT_KNOWN_ANSWER_ONE_DECISION: a forward whose message another admission completed while it waited for the admission gate is answered with that one store decision, so a disposition recorded right after the decision (Delivered) is not answered instead, and its file stays"),
    # Lane attach-pairing R4 (Codex D's cold review of R3, FINDINGS-r3.md). Finding 1: the terminal deferral answers only a
    # COMPLETED admission; Abandon keeping the folder of an incomplete publication is retention, not admission. The store
    # mutant lets AcceptIfCompleted answer an incomplete record, so R0 promotes it without the pull. R5: Abandon returns nothing,
    # so the deferral mutant asks the store whether any record, incomplete included, holds the ID (R3 read that from Abandon).
    Witness("attachment-r4-defer-incomplete", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (Attachments is { } attachments) Abandon(key, attachments);\n"
              "        if (store.AcceptIfCompleted(message, caller, principal) is { } admitted) return Results.Json(admitted, Json);\n",
              "        if (Attachments is { } attachments) Abandon(key, attachments);\n"
              "        if (store.FindReceipt(message.Id) is not null) return Results.Json(store.Accept(message, caller, principal), Json);\n", 1),),
            "ATTACHMENT_INCOMPLETE_KEPT_PRIVATE_AT_BOUND: a record whose publication is incomplete is refused attachment_fetch_failed at the deferral bound and stays incomplete and private with its folder, in the broker that recorded it and after that broker reopened from disk"),
    Witness("attachment-r4-store-completed-only", STORE_SOURCE_R3, "network", ATTACHMENT_GROUP,
            (("            if (existing is not { IncompletePublication: false }) return null;",
              "            if (existing is null) return null;", 1),),
            "ATTACHMENT_INCOMPLETE_PUBLICATION_RECHECKED: a received envelope whose publication is incomplete is promoted only after its files are pulled again and only under the pairing that authenticated the retry"),
    # Finding 2: fresh plain text, from the messages, mailbox-only and amendment routes alike (one AcceptOrdinary), is committed
    # under the pairing generation that authenticated it.
    Witness("attachment-r4-plain-generation", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        try { return Results.Json(store.Accept(message, authenticated.Authorization, principal), Json); }",
              "        try { return Results.Json(store.Accept(message, authenticated.BrokerId, principal), Json); }", 1),),
            "ATTACHMENT_PLAIN_ADMITTED_UNDER_AUTHENTICATED_PAIRING: fresh plain text is committed only under the pairing that authenticated it, so a new pairing of the same broker after the post-body recheck refuses it and admits nothing, while the replay of an admitted message is answered from its completed receipt"),
    # Finding 3: the serve-start generation and eligibility are read in one store operation; the mutant reads them in two,
    # with the AtServeDecision seam between them, as R3 did.
    Witness("attachment-r4-serve-one-operation", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    switch (store.DecideForAuthorizedPeer(authenticated.Authorization, id, ServeDecision(caller)))",
              "                    switch (store.IsPeerAuthorized(authenticated.Authorization) ? ServeDecision(caller)(store.FindReceiptWithText(id)) : (bool?)null)", 1),),
            "ATTACHMENT_SERVE_DECISION_ONE_STORE_OPERATION: serve start reads the authenticating pairing and the outbound receipt in one store operation, so a new pairing cannot land inside that decision, and the file it authorized is served in full"),
    # Finding 4: the pull is held to the authenticating generation (not the gate's whole record) and fetches from that
    # generation's current endpoint. The first mutant restores R3's capture of the gate's record, the second its endpoint.
    Witness("attachment-r4-pull-generation", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            foreach (var entry in envelope.Attachments)\n",
              "            authorization = Current(peer);\n            foreach (var entry in envelope.Attachments)\n", 1),),
            "ATTACHMENT_PULL_FOLLOWS_REFRESHED_ENDPOINT: a location-only refresh after the attachment gate keeps the pull, which fetches from the refreshed endpoint of the pairing that authenticated the forward, so the message is admitted with its file"),
    Witness("attachment-r4-pull-endpoint", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        using var client = Client(Advert(current), wrap: AttachmentHandler);",
              "        using var client = Client(Advert(current with { Endpoint = peer.Endpoint }), wrap: AttachmentHandler);", 1),),
            "ATTACHMENT_PULL_FOLLOWS_REFRESHED_ENDPOINT: a location-only refresh after the attachment gate keeps the pull, which fetches from the refreshed endpoint of the pairing that authenticated the forward, so the message is admitted with its file"),
    # Lane attach-pairing R5 (Codex D's cold review of R4, FINDINGS-r4.md). HIGH: AcceptIfCompleted looks the ID up once and
    # answers from that record (AnswerStored), which never looks it up again and never admits. The first mutant restores R4's
    # shape, the full Accept after the lookup, whose second lookup misses a compacted record whose retention ended in between
    # and admits the forward fresh. The second routes the null answer for an absent or incomplete record into Accept (a fresh
    # admission, or the promotion of the incomplete record).
    Witness("attachment-r5-store-second-lookup", STORE_SOURCE_R3, "core", ATTACHMENT_GROUP,
            (("            return AnswerStored(existing, sameText, message, principal, now);\n",
              "            return Accept(message, authenticatedBroker, principal);\n", 1),),
            "STORE_COMPLETED_ANSWER_ONE_LOOKUP: a completed-only answer looks the message ID up once, so a compacted record whose retention ends during the call is answered as found (message_id_collision), and nothing is admitted under the ID"),
    Witness("attachment-r5-store-null-admits", STORE_SOURCE_R3, "core", ATTACHMENT_GROUP,
            (("            if (existing is not { IncompletePublication: false }) return null;",
              "            if (existing is not { IncompletePublication: false }) return Accept(message, authenticatedBroker, principal);", 1),),
            "STORE_COMPLETED_ANSWER_NEVER_ADMITS: with no record under the ID, or only an incomplete one, a completed-only answer is null and changes nothing: no record is created and an incomplete publication is not promoted"),
    Witness("pack-1207: duplicate deadline omitted", STORE_SOURCE_R3, "core", ATTACHMENT_GROUP,
            (("var expired = ApplyDeadline(existing, now);",
              "var expired = existing.Status == MessageStatus.Submitted ? existing : ApplyDeadline(existing, now);", 1),),
            "STORE_DUPLICATE_SUBMITTED_DEADLINE: the first duplicate, first peer receipt read and first local retry return Uncertain/receipt_unconfirmed at the deadline"),
    Witness("pack-1207: unknown duplicate expires other records", STORE_SOURCE_R3, "core", ATTACHMENT_GROUP,
            (("            if (existing is not { IncompletePublication: false }) return null;",
              "            if (existing is null) ExpireReceipts();\n            if (existing is not { IncompletePublication: false }) return null;", 1),),
            "STORE_DUPLICATE_UNKNOWN_ISOLATED: looking up an unknown ID neither commits nor changes an unrelated past-deadline record"),
    Witness("pack-1207: full duplicate outlives retention", STORE_SOURCE_R3, "core", ATTACHMENT_GROUP,
            (("return retainedAt is { } at && !WithinRetention(full, at) ? null : full;",
              "return full;", 1),),
            "STORE_DUPLICATE_RETENTION: a full duplicate and a public receipt remain visible one tick before retention ends and both disappear at the cutoff"),
    Witness("pack-1207: local retry forgets unswept receipt", STORE_SOURCE_R3, "core", ATTACHMENT_GROUP,
            (("var existing = Stored(message.Id, message.Text, out bool sameText);",
              "var existing = Stored(message.Id, message.Text, out bool sameText, Now);", 1),),
            "STORE_LOCAL_RETRY_UNSWEPT: Send returns the same full local receipt until the store sweeps it"),
    # Finding 8: the gate's unpaired half (reached through the BeforeAttachmentGate seam) and the view's off half.
    Witness("attachment-gate-unpaired", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((GATE_LINE, "        if (attachments is not { Enabled: true })\n", 1),),
            "ATTACHMENT_UNPAIRED_AT_GATE_REFUSED: a pairing revoked after the route authenticated the forward and before the attachment gate looks it up is refused attachments_refused_by_policy, with no file request and nothing kept"),
    Witness("attachment-view-off-names-none", "tools/AgentBroker.Worker/Attachments/AttachmentStore.cs", "worker", ATTACHMENT_GROUP,
            (("Enabled ? (peers ?? store.Peers()).Select(peer => peer.BrokerId).ToArray() : []", "(peers ?? store.Peers()).Select(peer => peer.BrokerId).ToArray()", 1),),
            "ATTACHMENT_VIEW_SHAPE_BOTH_WAYS: an older pane reads this worker's status and sees every paired broker allowed while attachments are on and none while off, and this protocol still reads an older worker's allow list, unreadable list and unsaved change"),
    # Finding 4: the pairing cap is the bound on who may send files.
    Witness("attachment-pairing-cap", "src/AgentBroker.Core/BrokerStore.cs", "core", ATTACHMENT_GROUP,
            # Lane 1211-revoke r5e (F9): re-pointed; this lane's r4/r5a moved the line, so the anchor matched 0 times.
            (("        if (state.Peers.Count(p => p.BrokerId != peer.BrokerId) >= limits.MaximumPeers) Fail(\"peer_limit\");", "        if (state.Peers.Count(p => p.BrokerId != peer.BrokerId) > limits.MaximumPeers) Fail(\"peer_limit\");", 1),),
            "ATTACHMENT_SENDERS_BOUNDED_BY_PAIRING_CAP: pairing is the attachment permission, so the 32-pairing cap bounds the brokers that may send files: a 33rd pairing is refused peer_limit and leaves 32, and pairing one of the 32 again still works"),
    # Check e: the store reads the retired sidecar again when one exists, as the retired AttachmentPolicy constructor did.
    Witness("attachment-pairing-retired-sidecar", "tools/AgentBroker.Worker/Attachments/AttachmentStore.cs", "worker", ATTACHMENT_GROUP,
            (("        TryResolveDirectory();\n        TryRecount();\n",
              "        TryResolveDirectory();\n        if (File.Exists(Path.Combine(DataDirectory, \"attachment-peers.json\"))) File.ReadAllBytes(Path.Combine(DataDirectory, \"attachment-peers.json\"));\n        TryRecount();\n", 1),),
            "ATTACHMENT_RETIRED_SIDECAR_IGNORED: an attachment-peers.json left by an older broker, naming another broker and held with no sharing, is neither read nor changed, and the paired broker is still listed"),
    Witness("attachment-zone-write", "tools/AgentBroker.Worker/LocalOutputFile.cs", "worker", ATTACHMENT_GROUP,
            (("                if (zoneIdentifier is not null) WriteZoneIdentifier(temp, zoneIdentifier);\n", "", 1),),
            "ATTACHMENT_ZONE_BEFORE_PUBLISH: the zone stream exists on the temporary before the rename, survives it, and is written only when asked"),
    Witness("attachment-hash-compare", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (Convert.ToHexStringLower(SHA256.HashData(buffer)) != entry.Sha256) return PullOutcome.Mismatch;\n", "", 1),),
            "ATTACHMENT_MISMATCH_REFUSED: the sender records the message whose staged file was altered as Refused (not reached within 40 s)"),
    # Lane attach-pairing (the owner's decision of 2026-12-04): pairing is the permission. Check a: a mutant that takes it away
    # from pairing refuses every paired sender; ATTACHMENT_PAIRING_ADMITS runs first in the group, so it is the failure.
    Witness("attachment-pairing-admits", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((GATE_LINE, "        if (attachments is not { Enabled: true } || peer is not null)\n", 1),),
            "ATTACHMENT_PAIRING_ADMITS: a freshly paired broker with no other choice made is admitted with its file, pulled and verified end to end, when attachments are on at both brokers"),
    # Check c: the recipient's master switch no longer refuses.
    Witness("attachment-pairing-off-refused", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((GATE_LINE, "        if (attachments is null || peer is null)\n", 1),),
            "ATTACHMENT_OFF_REFUSED: attachments off at the recipient refuse a paired broker's files as attachments_refused_by_policy before any file request, and nothing is kept"),
    Witness("attachment-recipient-only", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("receipt.Message.Sender.BrokerId == store.BrokerId && receipt.Message.Recipient.BrokerId == caller &&", "receipt.Message.Sender.BrokerId == store.BrokerId &&", 1),),
            "ATTACHMENT_ENDPOINT_RECIPIENT_ONLY: another paired broker cannot fetch a file addressed to someone else"),
    Witness("attachment-content-length", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (response.Content.Headers.ContentLength != entry.Bytes) return PullOutcome.Mismatch;\n", "", 1),),
            "ATTACHMENT_OVERSIZE_REFUSED_BEFORE_DOWNLOAD: a Content-Length other than the declared size is refused with no body byte read"),
    Witness("attachment-slow-pull", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("    internal static readonly TimeSpan AttachmentInlineWait = TimeSpan.FromSeconds(5);",
              "    internal static readonly TimeSpan AttachmentInlineWait = TimeSpan.FromSeconds(30);", 1),),
            "ATTACHMENT_SLOW_PULL_NO_UNCERTAIN: a pull longer than the inline wait defers and later admits, never Uncertain"),
    Witness("attachment-head-of-line", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (first is null || clock.GetElapsedTime(first.Value) < AttachmentDeferralBound)",
              "        if (first is null || clock.GetElapsedTime(first.Value) < AttachmentDeferralBound || clock.GetElapsedTime(first.Value) >= TimeSpan.Zero)", 1),),
            "ATTACHMENT_HEAD_OF_LINE_BOUND: past the deferral bound the text message queued behind it reaches the recipient (not reached within 40 s)"),
    Witness("attachment-unavailable", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (response.StatusCode == HttpStatusCode.NotFound) return PullOutcome.Unavailable;\n", "", 1),),
            "ATTACHMENT_UNAVAILABLE_REFUSED: the sender records the message whose sender staged no file as Refused (not reached within 40 s)"),
)

# ---- lane F round 2 (003-F-round2.md): one recipe per new or changed guard, each naming the first check that must fail ----
ATTACHMENT_STORE = "tools/AgentBroker.Worker/Attachments/AttachmentStore.cs"
ATTACHMENT_SOURCE = "tools/AgentBroker.Worker/Attachments/AttachmentSource.cs"
ATTACHMENT_ENVELOPE = "src/AgentBroker.Core/AttachmentEnvelope.cs"
ATTACHMENT_RUNTIME = "tools/AgentBroker.Worker/BrokerRuntime.cs"
STAGE_SAVE = "                    LocalOutputFile.Save(destination, loaded[index].Bytes, zoneIdentifier: loaded[index].Zone);"
OUTBOX_SWEEP = "            if (receipt is null && age > OrphanGrace || receipt?.Status is MessageStatus.Refused or MessageStatus.Expired || age > Retention)"
RESERVE_FULL = "            if (admittedPeer + bytes > Limits.PerPeerAdmittedBytes || admitted + bytes > Limits.QuarantineBytes) return ReserveResult.RefuseFull;"
RESERVE_DEFER = "            if (admitted + orphan + reserved + bytes > Limits.QuarantineBytes)"
GET_STATUS = "        receipt.Status is MessageStatus.Accepted or MessageStatus.Submitting && receipt.Message.ExpiresAt > Now;"
PULL_CAPS = "            if (pulls.Count >= limits.MaximumPullStates || running >= limits.MaximumPulls || runningForPeer >= limits.MaximumPullsPerPeer)"
ATTACHMENT_R2_WITNESSES = (
    # Core (T-1, T-14)
    Witness("attachment-r2-exact-members", ATTACHMENT_ENVELOPE, "core", ATTACHMENT_GROUP,
            (("        return count == names.Length && names.All(name => element.TryGetProperty(name, out _));",
              "        return names.All(name => element.TryGetProperty(name, out _));", 1),),
            "ATTACHMENT_ENVELOPE_STRICT: a duplicated member is Invalid"),
    Witness("attachment-r2-file-bound", ATTACHMENT_ENVELOPE, "core", ATTACHMENT_GROUP,
            (("!bytes.TryGetInt64(out long size) || size is < 0 or > MaximumFileBytes) return false;", "!bytes.TryGetInt64(out long size) || size is < 0) return false;", 1),),
            "ATTACHMENT_ENVELOPE_BOUNDS: one byte over 8 MiB in a file is Invalid"),
    Witness("attachment-r2-total-bound", ATTACHMENT_ENVELOPE, "core", ATTACHMENT_GROUP,
            (("            if (total > MaximumTotalBytes) return false;\n", "", 1),),
            "ATTACHMENT_ENVELOPE_BOUNDS: one byte over 16 MiB in total is Invalid"),
    Witness("attachment-r2-envelope-bound", ATTACHMENT_ENVELOPE, "core", ATTACHMENT_GROUP,
            (("        if (Encoding.UTF8.GetByteCount(text) > MaximumEnvelopeBytes || !ExactMembers(root, \"kind\", \"text\", \"attachments\")) return false;",
              "        if (!ExactMembers(root, \"kind\", \"text\", \"attachments\")) return false;", 1),),
            "ATTACHMENT_ENVELOPE_BOUNDS: an envelope over 16 KiB of text is Invalid"),
    Witness("attachment-r2-sha-lowercase", ATTACHMENT_ENVELOPE, "core", ATTACHMENT_GROUP,
            (("        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');",
              "        value is { Length: 64 } && value.All(Uri.IsHexDigit);", 1),),
            "ATTACHMENT_ENVELOPE_STRICT: sha256 is exactly 64 lowercase hex characters"),
    Witness("attachment-r2-reserved-stem", ATTACHMENT_ENVELOPE, "core", ATTACHMENT_GROUP,
            (("        return !ReservedStem(name);", "        return true;", 1),),
            'ATTACHMENT_ENVELOPE_NAMES: "CON.txt" is not a broker name'),
    # Worker: tools (T-2), source (T-3, T-7, F-9, F-17), store (F-2, F-3, F-5, F-18), policy (F-14, T-4), control (F-23),
    # sender bound (F-7), forwards (F-20), zone order (T-9).
    Witness("attachment-r2-fetch-local-only", "tools/AgentBroker.Worker/BrokerTools.Attachments.cs", "worker", ATTACHMENT_GROUP,
            (("        RequireLocalAttachments();\n        CheckParticipant(session);", "        CheckParticipant(session);", 1),),
            "ATTACHMENT_TOOLS_LOCAL_ONLY: a paired broker's caller is refused both tools and no file is opened"),
    Witness("attachment-r2-reserved-send-message", TOOLS, "worker", ATTACHMENT_GROUP,
            (("        RequireNotEnvelope(message?.Text);\n", "", 1),),
            "ATTACHMENT_ENVELOPE_RESERVED: send, send_message and reply refuse envelope text; ordinary JSON text still sends"),
    Witness("attachment-r2-reserved-reply", TOOLS, "worker", ATTACHMENT_GROUP,
            (("        RequireNotEnvelope(text);\n        return Run(() =>\n        {\n            var receipt = runtime.Store.AcceptReply(",
              "        return Run(() =>\n        {\n            var receipt = runtime.Store.AcceptReply(", 1),),
            "ATTACHMENT_ENVELOPE_RESERVED: send, send_message and reply refuse envelope text; ordinary JSON text still sends"),
    Witness("attachment-r2-file-reparse-mask", ATTACHMENT_SOURCE, "worker", ATTACHMENT_GROUP,
            (("            if ((attributes & (FileAttributeReparsePoint | FileAttributeDirectory | FileAttributeDevice)) != 0) throw Invalid();",
              "            if ((attributes & (FileAttributeDirectory | FileAttributeDevice)) != 0) throw Invalid();", 1),),
            "ATTACHMENT_SOURCE_FILE_REPARSE_REFUSED: a regular file that is a reparse point (no directory bit), named as the source, is refused"),
    Witness("attachment-r2-staged-split-read", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((STAGE_SAVE, "                    LocalOutputFile.Save(destination, File.ReadAllBytes(paths[index]), zoneIdentifier: loaded[index].Zone);", 1),),
            "ATTACHMENT_STAGED_HASH_FROM_HANDLE: the source is opened once; the staged copy is the bytes that were hashed, even when the source changes between the read and the copy or afterwards"),
    Witness("attachment-r2-final-path", ATTACHMENT_SOURCE, "worker", ATTACHMENT_GROUP,
            (("            if (!IsFinalPathOf(handle, full)) throw Invalid();\n", "", 1),),
            "ATTACHMENT_SOURCE_FINAL_PATH: a file reached through a SUBST drive letter is refused, because the opened handle's final path is not the validated path"),
    Witness("attachment-r2-zone-kept", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((STAGE_SAVE, "                    LocalOutputFile.Save(destination, loaded[index].Bytes, zoneIdentifier: null);", 1),),
            "ATTACHMENT_SOURCE_ZONE_KEPT: a marked source and a received file are staged still marked, and fetch reports internet"),
    Witness("attachment-r2-staging-grace", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((OUTBOX_SWEEP, "            if (receipt is null || receipt?.Status is MessageStatus.Refused or MessageStatus.Expired || age > Retention)", 1),),
            "ATTACHMENT_STAGING_GRACE: a staging whose message has not reached the store yet survives a sweep, and the message then serves its file"),
    Witness("attachment-r2-sender-copy", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((OUTBOX_SWEEP, "            if (receipt is null && age > OrphanGrace || receipt?.Status is MessageStatus.Refused or MessageStatus.Expired || age > Retention ||\n"
                            "                receipt is { Status: not (MessageStatus.Accepted or MessageStatus.Submitting) } && receipt.Message.Recipient.BrokerId != store.BrokerId)", 1),),
            "ATTACHMENT_SENDER_COPY_KEPT: a paired recipient's message keeps the sender's copy through Submitted and Delivered until 48 h (47 h kept, 49 h gone)"),
    Witness("attachment-r2-received-copy", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                    if (!admitted && age > OrphanGrace || age > Retention)", "                    if (!admitted && age > OrphanGrace || age > OrphanGrace)", 1),),
            "ATTACHMENT_RECEIVED_COPY_KEPT: an admitted received folder stays while its record does, up to 48 h (47 h kept, 49 h gone)"),
    Witness("attachment-r2-outbox-quota", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                if (outboxBytes + total > Limits.OutboxBytes)", "                if (outboxBytes + total > Limits.OutboxBytes * 1000)", 1),),
            "ATTACHMENT_OUTBOX_QUOTA: a send that would pass the outbox quota is refused attachment_outbox_full and stages nothing"),
    Witness("attachment-r2-quota-recount", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            # Round 6 (S-020) added the message's own folder to the orphan test; the mutant still drops the orphan bytes.
            (("                else if (folder != key && !reservations.ContainsKey(folder)) { orphan += size;",
              "                else if (folder != key && !reservations.ContainsKey(folder)) { orphan += 0;", 1),),
            "ATTACHMENT_QUOTA_RECOUNT: a restarted store counts the folders on disk, an unadmitted orphan included, and defers a pull that does not fit beside them"),
    Witness("attachment-r2-pressure-defers", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((RESERVE_DEFER + "\n                return ReserveResult.Defer;", RESERVE_DEFER + "\n                return ReserveResult.RefuseFull;", 1),),
            "ATTACHMENT_QUOTA_PRESSURE_DEFERS: room taken by unadmitted files and running pulls defers a pull instead of refusing it"),
    Witness("attachment-r2-full-refuses", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((RESERVE_FULL, "            if (admittedPeer + bytes > Limits.PerPeerAdmittedBytes) return ReserveResult.RefuseFull;", 1),),
            "ATTACHMENT_QUOTA_FULL_REFUSES: a pull that the admitted files alone leave no room for is refused"),
    Witness("attachment-r2-per-peer-admitted", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((RESERVE_FULL, "            if (admitted + bytes > Limits.QuarantineBytes) return ReserveResult.RefuseFull;", 1),),
            "ATTACHMENT_PER_PEER_ADMITTED_CAP: one broker's admitted cap refuses that broker's next pull only; another broker's still fits"),
    Witness("attachment-r2-in-flight", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            if (reservedPeer + orphanPeer + bytes > Limits.PerPeerInFlightBytes) return ReserveResult.Defer;\n", "", 1),),
            "ATTACHMENT_PER_PEER_IN_FLIGHT_CAP: one broker's in-flight share defers its next pull; another broker's still starts"),
    Witness("attachment-r2-text-too-long", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (('        catch (ArgumentException) when (WellFormed(text ?? ""))', '        catch (ArgumentException) when (text is null && WellFormed(""))', 1),),
            "ATTACHMENT_TEXT_TOO_LONG: a note that leaves no room for its file list in 16 KiB is refused attachment_text_too_long, with nothing staged"),
    Witness("attachment-r2-sender-bound", ATTACHMENT_RUNTIME, "worker", ATTACHMENT_GROUP,
            (("            result = Attachments?.FetchPendingExpired(receipt.Message.Id, AgentBroker.Worker.Federation.PeerFederation.AttachmentDeferralBound) == true",
              "            result = Attachments?.FetchPendingExpired(receipt.Message.Id, TimeSpan.MaxValue) == true", 1),),
            "ATTACHMENT_SENDER_BOUND: a recipient that keeps deferring is refused attachment_fetch_failed by the sender once the bound passes from the FIRST deferral (not before), stamped beside the staging"),
    Witness("attachment-r2-future-stamp", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            if (ReadStamp(path) is { } first && first <= now) return first;", "            if (ReadStamp(path) is { } first) return first;", 1),),
            "ATTACHMENT_SENDER_BOUND_FUTURE_STAMP: a stamp from a clock that moved back is replaced by now, so the bound still ends"),
    Witness("attachment-r2-forward-on-loop", ATTACHMENT_RUNTIME, "worker", ATTACHMENT_GROUP,
            (("            if (pending is not null && !ForwardedInBackground(pending, stop)) await DeliverAsync(pending, stop);",
              "            if (pending is not null) await DeliverAsync(pending, stop);", 1),),
            "ATTACHMENT_FORWARD_OFF_LOOP: while attachment forwards wait on slow pulls (at most two at a time), a local message is delivered within 4 s, long before a 10 s forward ends"),
    Witness("attachment-r2-forward-cap", ATTACHMENT_RUNTIME, "worker", ATTACHMENT_GROUP,
            (("        if (Interlocked.Increment(ref attachmentForwardCount) > MaximumAttachmentForwards)",
              "        if (Interlocked.Increment(ref attachmentForwardCount) > MaximumAttachmentForwards * 1000)", 1),),
            "ATTACHMENT_FORWARD_OFF_LOOP: while attachment forwards wait on slow pulls (at most two at a time), a local message is delivered within 4 s, long before a 10 s forward ends"),
    Witness("attachment-zone-after-rename", "tools/AgentBroker.Worker/LocalOutputFile.cs", "worker", ATTACHMENT_GROUP,
            (("                if (zoneIdentifier is not null) WriteZoneIdentifier(temp, zoneIdentifier);\n                beforePublish?.Invoke();\n"
              "                int status = Rename(temp, held, leaf);\n                if (seams?.RenameStatus is { } observeRenamed) status = observeRenamed(status);\n"
              "                if (status != 0) throw RenameFailure(status);\n",
              "                beforePublish?.Invoke();\n                int status = Rename(temp, held, leaf);\n"
              "                if (seams?.RenameStatus is { } observeRenamed) status = observeRenamed(status);\n                if (status != 0) throw RenameFailure(status);\n"
              "                if (zoneIdentifier is not null) WriteZoneIdentifier(temp, zoneIdentifier);\n", 1),),
            "ATTACHMENT_ZONE_BEFORE_PUBLISH: the zone stream exists on the temporary before the rename, survives it, and is written only when asked"),
    # Network: the federation gate (F-1, F-6, F-7, F-8, F-15, F-19, F-21, F-22), the file endpoint (F-10, F-16, T-4), the
    # pull caps (T-4), the revoke order (F-14), verified-only publication (T-8) and the T-12 branches.
    Witness("attachment-r2-stale-recheck", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    present = envelope!.Attachments.All(entry => attachments.HasVerified(caller, message.Id, entry));",
              "                    present = envelope!.Attachments.All(entry => true);", 1),),
            "ATTACHMENT_STALE_VERIFIED_REPULLS: a verified pull whose files were removed before admission pulls again; the message is never admitted without its files"),
    Witness("attachment-r2-quarantine-unavailable", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("UnauthorizedAccessException) { return PullOutcome.QuarantineUnavailable; }", "UnauthorizedAccessException) { return PullOutcome.Transient; }", 1),),
            "ATTACHMENT_QUARANTINE_UNAVAILABLE: a quarantine that cannot hold files answers attachment_quarantine_unavailable on the first forward, and the recipient's status shows it"),
    Witness("attachment-r2-deferral-evicts-oldest", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            if (!firstPull.ContainsKey(key) && firstPull.Count >= limits.MaximumDeferrals) return null;",
              "            if (!firstPull.ContainsKey(key) && firstPull.Count >= limits.MaximumDeferrals) firstPull.Remove(firstPull.MinBy(pair => pair.Value).Key);", 1),),
            "ATTACHMENT_DEFERRAL_TABLE_NO_EVICTION: with the deferral table full a new message waits without a file request, and the oldest entry keeps its bound"),
    Witness("attachment-r2-pull-state-cleanup", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("pulls.Where(pair => pair.Value.CompletedAt is { } done && clock.GetElapsedTime(done) > CompletedPullGrace).ToArray())",
              "pulls.Where(pair => pair.Value.CompletedAt is { } done && clock.GetElapsedTime(done) > AttachmentDeferralBound).ToArray())", 1),),
            "ATTACHMENT_PULL_STATES_BOUNDED: 50 aborted forwards never hold more than the pull-state cap, finished states go once their grace passes, and every linked source is released"),
    Witness("attachment-r2-pull-state-cap", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((PULL_CAPS, "            if (running >= limits.MaximumPulls || runningForPeer >= limits.MaximumPullsPerPeer)", 1),),
            "ATTACHMENT_PULL_STATES_BOUNDED: 50 aborted forwards never hold more than the pull-state cap, finished states go once their grace passes, and every linked source is released"),
    Witness("attachment-r2-get-status", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((GET_STATUS, "        receipt.Message.ExpiresAt > Now;", 1),),
            "ATTACHMENT_GET_STATUS: a file request for a message no longer Accepted or Submitting is 404, though its staging is kept"),
    Witness("attachment-r2-get-index", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                index < 0 || index >= envelope!.Attachments.Count) return Results.NotFound();",
              "                index < 0 || index >= envelope!.Attachments.Count + 1) return Results.NotFound();", 1),),
            "ATTACHMENT_GET_INDEX: a file request for an index the envelope does not have is 404 (the same message's index 0 is served)"),
    Witness("attachment-r2-get-manifest", ATTACHMENT_STORE, "network", ATTACHMENT_GROUP,
            # Retargeted in round 5 (item 9 rewrote the line; the comparison it breaks is unchanged).
            (("        if (manifest != text) return manifest is null && ManifestBusy(messageId) ? OutgoingState.Busy : OutgoingState.Missing;",
              "        if (manifest is null) return manifest is null && ManifestBusy(messageId) ? OutgoingState.Busy : OutgoingState.Missing;", 1),),
            "ATTACHMENT_GET_MANIFEST: a staging whose manifest no longer matches the message text is 404"),
    Witness("attachment-r2-get-length", ATTACHMENT_STORE, "network", ATTACHMENT_GROUP,
            (("            if (RandomAccess.GetLength(handle) == entry.Bytes) return OutgoingState.Ready;",
              "            if (RandomAccess.GetLength(handle) >= 0) return OutgoingState.Ready;", 1),),
            "ATTACHMENT_GET_LENGTH: a staged file whose length is not the declared size is 404"),
    Witness("attachment-r2-get-expired", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((GET_STATUS, "        receipt.Status is MessageStatus.Accepted or MessageStatus.Submitting;", 1),),
            "ATTACHMENT_GET_EXPIRED: a file request for a message past its deadline is 404"),
    Witness("attachment-r2-get-disabled", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            if (attachments is not { Enabled: true } || !Servable(receipt, caller) ||",
              "            if (attachments is null || !Servable(receipt, caller) ||", 1),),
            "ATTACHMENT_GET_DISABLED: a sender broker with attachments off serves no file, even one it staged"),
    # Round 6 (S-019): GetOrStartPull's text binding refuses the same swap while the pull's state is held, so the mutant drops
    # that check too; on its own it would leave the swap refused and fail a later check instead.
    Witness("attachment-r2-envelope-swap", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        lock (attachmentGate) held = pulls.TryGetValue(key, out var state) ? state.TextSha256 : null;", "        lock (attachmentGate) held = null;", 1),
             ("                if (existing.TextSha256 != textSha256)\n                    throw new BrokerException(AttachmentCodes.EnvelopeInvalid, \"A different text was sent under a message ID whose attachments are pending.\");\n", "", 1)),
            "ATTACHMENT_ONE_ENVELOPE_PER_ID: a second submission of the same message ID with a different envelope during its pull is refused attachment_envelope_invalid; the original is admitted"),
    Witness("attachment-r2-busy-is-missing", ATTACHMENT_STORE, "network", ATTACHMENT_GROUP,
            (("            return File.Exists(path) ? OutgoingState.Busy : OutgoingState.Missing;", "            return OutgoingState.Missing;", 1),),
            "ATTACHMENT_STAGED_FILE_BUSY_DEFERS: a staged file the sender cannot open now answers 503, the message defers, and it is admitted once the file is free"),
    Witness("attachment-r2-prevalidate", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (!PullStarted(key)) RequireAdmissible(caller, message);\n", "", 1),),
            "ATTACHMENT_PREVALIDATED_NO_PULL: an envelope to a recipient the store would refuse is refused recipient_unavailable with no file request"),
    Witness("attachment-r2-capacity-clock", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        lock (attachmentGate) first = firstPull.TryGetValue(key, out long started) ? started : null;",
              "        lock (attachmentGate) { firstPull.TryAdd(key, clock.GetTimestamp()); first = firstPull[key]; }", 1),),
            "ATTACHMENT_BOUND_FROM_FIRST_PULL: capacity waits start no clock (11 min of them still defer); the bound runs from the first actual pull"),
    # F-22 split (round 2b): each pairing recheck has its own isolating case.
    Witness("attachment-r2-revoke-after-headers", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        using var response = answer;\n        Current(authorization);\n", "        using var response = answer;\n", 1),),
            "ATTACHMENT_REVOKED_MID_PULL: a pairing revoked before the file's answer arrives admits nothing, reads no body byte, keeps no file, and answers attachments_refused_by_policy"),
    Witness("attachment-r2-revoked-403", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (('                // admitted, so the sender ends Refused by policy.\n                Abandon(key, attachments);\n'
              '                throw new BrokerException(AttachmentCodes.RefusedByPolicy, "This broker no longer accepts attachments from that broker.");',
              '                // admitted, so the sender ends Refused by policy.\n                Abandon(key, attachments);\n'
              "                throw new UnauthorizedAccessException();", 1),),
            "ATTACHMENT_REVOKED_MID_PULL: a pairing revoked before the file's answer arrives admits nothing, reads no body byte, keeps no file, and answers attachments_refused_by_policy"),
    Witness("attachment-r2-serve-cap", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            if (!TryEnterServing(caller, attachments.Limits.MaximumServesPerPeer)) return Results.StatusCode(429);\n", "", 1),),
            "ATTACHMENT_SERVE_CAP: a broker's third concurrent file request is answered 429 while two are being served"),
    Witness("attachment-r2-pull-cap-per-peer", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((PULL_CAPS, "            if (pulls.Count >= limits.MaximumPullStates || running >= limits.MaximumPulls)", 1),),
            "ATTACHMENT_PULL_CAP_PER_PEER: a broker's third concurrent pull waits (attachment_fetch_pending) without a file request"),
    Witness("attachment-r2-pull-cap-total", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((PULL_CAPS, "            if (pulls.Count >= limits.MaximumPullStates || runningForPeer >= limits.MaximumPullsPerPeer)", 1),),
            "ATTACHMENT_PULL_CAP_TOTAL: with the pool's pulls all running, another broker's next pull waits without a file request"),
    Witness("attachment-r2-published-before-hash", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (Convert.ToHexStringLower(SHA256.HashData(buffer)) != entry.Sha256) return PullOutcome.Mismatch;\n",
              "        try { attachments.PublishVerified(peer.BrokerId, messageId, entry, buffer, envelopeText); } catch (IOException) { }\n"
              "        if (Convert.ToHexStringLower(SHA256.HashData(buffer)) != entry.Sha256) return PullOutcome.Mismatch;\n", 1),),
            "ATTACHMENT_MISMATCH_REFUSED: a file that does not hash to its declared value is refused and nothing is kept"),
    Witness("attachment-r2-transient-refuses", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                // Transient: the next forward starts a fresh pull (verified files are kept), within the deferral bound.\n"
              "                Drop(key, state, attachments);\n                return Defer(key, message, caller, principal);\n",
              "                // Transient: the next forward starts a fresh pull (verified files are kept), within the deferral bound.\n"
              "                Abandon(key, attachments);\n                throw new BrokerException(AttachmentCodes.Unavailable, \"Synthetic mutant.\");\n", 1),),
            "ATTACHMENT_FETCH_FAILED_DEFERS_THEN_SUCCEEDS: the deferred message reaches Submitted on a later forward (not reached within 40 s)"),
    Witness("attachment-r2-invalid-envelope", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (('        if (parse == AttachmentParse.Invalid)\n            throw new BrokerException(AttachmentCodes.EnvelopeInvalid, "The attachment envelope is invalid.");\n', "", 1),),
            "ATTACHMENT_INVALID_ENVELOPE_REFUSED: a five-entry envelope is refused attachment_envelope_invalid by a broker with attachments on, and by policy first by one with attachments off"),
    # DECISIONS 49 (F-4 as ruled) and F-25.
    Witness("attachment-r2-manifest-record", ATTACHMENT_STORE, "network", ATTACHMENT_GROUP,
            # Round 6: the publication runs inside the folder's gate, one level deeper.
            (("            if (!File.Exists(manifest))\n                LocalOutputFile.Save(manifest, JsonSerializer.SerializeToUtf8Bytes(new InboxManifest(1, messageId, senderBroker, envelope),\n                    Protocol.ControlProtocol.Json));\n", "", 1),),
            "ATTACHMENT_INBOX_MANIFEST_RECORD: a received folder keeps a manifest naming its message, its sender broker and its exact envelope"),
    Witness("attachment-r2-paired-text", STORE, "network", ATTACHMENT_GROUP,
            (("        receipt.Message.Sender.BrokerId == state.BrokerId;", "        receipt.Message.Sender.BrokerId != Guid.Empty;", 1),),
            "ATTACHMENT_PAIRED_TEXT_KEPT: a paired sender's message keeps its text at the recipient after a reply and after acknowledge Delivered, so fetch still finds its file"),
    Witness("attachment-r2-reservation-release", ATTACHMENT_FED, "network", ATTACHMENT_FINISH_GROUP,
            (("if (OwnsPull(key, state)) attachments.Release(key.Peer, key.Message);",
              "if (state.Task.IsCanceled && OwnsPull(key, state)) attachments.Release(key.Peer, key.Message);", 1),),
            "ATTACHMENT_COMPLETION_RELEASE: a completed current task frees its reservation while its state awaits admission"),
)

# ---- lane F round 2b (outbox/003-F-r2-audit-triage.md): the defects the round-2 completeness audit confirmed ----
ATTACHMENT_R2B_WITNESSES = (
    # Worker
    Witness("attachment-r2b-forward-fault", ATTACHMENT_RUNTIME, "worker", ATTACHMENT_GROUP,
            (("        catch (Exception e) when (e is IOException or InvalidDataException or BrokerException or UnauthorizedAccessException)\n"
              "        {\n            adapterErrors[\"broker\"] = \"durable_state_unavailable\";\n            if (Interlocked.Exchange(ref durableStateUnavailable, 1) == 0)\n"
              "            {\n                lifetime?.Cancel(); FatalError?.Invoke();\n            }\n        }\n        catch (Exception) when (!stop.IsCancellationRequested)\n"
              "        {\n            int failures = loopFailures.AddOrUpdate(\"attachment_forward\"",
              "        catch (Exception) when (!stop.IsCancellationRequested)\n        {\n            int failures = loopFailures.AddOrUpdate(\"attachment_forward\"", 1),),
            "ATTACHMENT_FORWARD_FAULT_STOPS_WORKER: a fault on the background forward path is the delivery loop's: durable state unavailable, and the worker stops instead of holding the claim in silence"),
    Witness("attachment-r2b-sender-bound-early", ATTACHMENT_RUNTIME, "worker", ATTACHMENT_GROUP,
            (("            result = Attachments?.FetchPendingExpired(receipt.Message.Id, AgentBroker.Worker.Federation.PeerFederation.AttachmentDeferralBound) == true",
              "            result = Attachments?.FetchPendingExpired(receipt.Message.Id, TimeSpan.FromMinutes(1)) == true", 1),),
            "ATTACHMENT_SENDER_BOUND: a recipient that keeps deferring is refused attachment_fetch_failed by the sender once the bound passes from the FIRST deferral (not before), stamped beside the staging"),
    Witness("attachment-r2b-unadmitted-share", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            if (reservedPeer + orphanPeer + bytes > Limits.PerPeerInFlightBytes) return ReserveResult.Defer;",
              "            if (reservedPeer + bytes > Limits.PerPeerInFlightBytes) return ReserveResult.Defer;", 1),),
            "ATTACHMENT_PER_PEER_UNADMITTED_SHARE: a broker's unadmitted folders count toward its own in-flight share, so its next pull defers while another broker's starts"),
    Witness("attachment-r2b-reserved-term", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((RESERVE_DEFER, "            if (admitted + orphan + bytes > Limits.QuarantineBytes)", 1),),
            "ATTACHMENT_QUOTA_PRESSURE_DEFERS: room taken by unadmitted files and running pulls defers a pull instead of refusing it"),
    Witness("attachment-r2b-admitted-needs-envelope", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("        AttachmentEnvelope.TryParse(receipt.Message.Text, out _) == AttachmentParse.Valid;", "        true;", 1),),
            "ATTACHMENT_FOLDER_NEEDS_ENVELOPE_ADMISSION: a received folder counts as admitted only for a valid envelope from its own broker; under a plain text it is an orphan the sweep removes"),
    Witness("attachment-r2b-zone-fail-closed", ATTACHMENT_SOURCE, "worker", ATTACHMENT_GROUP,
            (("            if (stream.Length is 0 or > 4096) return AttachmentStore.InternetZone;", "            if (stream.Length is 0 or > 4096) return null;", 1),),
            "ATTACHMENT_SOURCE_ZONE_FAIL_CLOSED: a source whose Mark of the Web is too large to copy is still staged as downloaded from the internet"),
    Witness("attachment-r2b-received-files-only", ATTACHMENT_SOURCE, "worker", ATTACHMENT_GROUP,
            (("        return parts.Length == 3 && Guid.TryParseExact(parts[0], \"D\", out _) && Guid.TryParseExact(parts[1], \"D\", out _) &&\n"
              "            parts[2].Length > 2 && parts[2][0] is >= '0' and <= '3' && parts[2][1] == '-' && AttachmentEnvelope.ValidName(parts[2][2..]);",
              "        return parts.Length > 0;", 1),),
            "ATTACHMENT_SOURCE_RECEIVED_FILES_ONLY: only a received file itself can be sent on from the broker's folders; the manifest beside it is refused"),
    Witness("attachment-r2b-nul-note", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((' throw new BrokerException("invalid_message", "The note contains a NUL character.");', " { }", 1),),
            "ATTACHMENT_NOTE_NUL_INVALID: a note with a NUL is refused invalid_message, not attachment_text_too_long, with nothing staged"),
    Witness("attachment-r2b-double-load", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            var file = AttachmentSource.Load(path, AttachmentEnvelope.MaximumTotalBytes - total, DataDirectory);",
              "            var file = AttachmentSource.Load(path, AttachmentEnvelope.MaximumTotalBytes - total, DataDirectory); _ = AttachmentSource.Load(path, AttachmentEnvelope.MaximumTotalBytes, DataDirectory);", 1),),
            "ATTACHMENT_STAGED_HASH_FROM_HANDLE: the source is opened once; the staged copy is the bytes that were hashed, even when the source changes between the read and the copy or afterwards"),
    # Worker, after the check-coverage audit (wf_03b67994-abe): round-2b lines no recipe killed.
    Witness("attachment-r2b-default-tables", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("    int MaximumPullStates = 128,\n    int MaximumDeferrals = 512,\n", "    int MaximumPullStates = 64,\n    int MaximumDeferrals = 256,\n", 1),),
            "ATTACHMENT_DEFAULT_TABLES_COVER_SHARES: the default pull-state and deferral tables hold every paired broker at its full share, so one broker can only ever defer itself"),
    Witness("attachment-r2b-root-junction", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            children = Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) == 0\n",
              "            children = Directory.Exists(parent)\n", 1),),
            "ATTACHMENT_SWEEP_ROOT_JUNCTION: an outbox root that is a junction is never enumerated, so the sweep deletes nothing behind it"),
    Witness("attachment-r2b-recount-admitted", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                if (AdmittedHere(senderBroker, messageId)) admitted.Add((senderBroker, messageId));\n",
              "                if (store.FindReceipt(messageId) is not null) admitted.Add((senderBroker, messageId));\n", 1),),
            "ATTACHMENT_PLAIN_TEXT_FOLDER_UNADMITTED_SHARE: a received folder under a plain-text message ID is recounted as unadmitted bytes in its broker's in-flight share, not as admitted bytes"),
    Witness("attachment-r2b-zone-unreadable", "tools/AgentBroker.Worker/Attachments/AttachmentSource.cs", "worker", ATTACHMENT_GROUP,
            (("        { return AttachmentStore.InternetZone; }\n", "        { return null; }\n", 1),),
            "ATTACHMENT_SOURCE_ZONE_UNREADABLE_FAILS_CLOSED: a source whose Mark of the Web cannot be read is staged as downloaded from the internet"),
    # F round 3 (DECISIONS 79): the zone read under the held source handle; one recipe per mutant of AttachmentSource.cs:38-41.
    Witness("attachment-r3-zone-after-dispose", "tools/AgentBroker.Worker/Attachments/AttachmentSource.cs", "worker", ATTACHMENT_GROUP,
            (("            zone = ZoneOf(full, dataDirectory);\n        }\n", "        }\n        zone = ZoneOf(full, dataDirectory);\n", 1),),
            "ATTACHMENT_SOURCE_ZONE_WITH_BYTES: the Mark of the Web is read while the source's read handle is held, so a marked source replaced by an unmarked file after its bytes were read is still staged marked"),
    Witness("attachment-r3-zone-reread", "tools/AgentBroker.Worker/Attachments/AttachmentSource.cs", "worker", ATTACHMENT_GROUP,
            (("Convert.ToHexStringLower(SHA256.HashData(bytes)), zone);", "Convert.ToHexStringLower(SHA256.HashData(bytes)), ZoneOf(full, dataDirectory));", 1),),
            "ATTACHMENT_SOURCE_ZONE_WITH_BYTES: the Mark of the Web is read while the source's read handle is held, so a marked source replaced by an unmarked file after its bytes were read is still staged marked"),
    # Round-2b lines the coverage audit judged covered by an existing check: a recipe each, so the claim is executed.
    Witness('attachment-r2b-received-shape-validate', 'tools/AgentBroker.Worker/Attachments/AttachmentSource.cs', 'worker', ATTACHMENT_GROUP,
            (('        if (UnderDataFolder(full, dataDirectory) && !IsReceivedFile(full, dataDirectory)) throw Invalid();', '        if (UnderDataFolder(full, dataDirectory) && !full.StartsWith(Path.Combine(DataPrefix(dataDirectory), "attachments", "inbox") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw Invalid();', 1),),
            "ATTACHMENT_SOURCE_RECEIVED_FILES_ONLY: only a received file itself can be sent on from the broker's folders; the manifest beside it is refused"),
    Witness('attachment-r2b-received-shape-zone', 'tools/AgentBroker.Worker/Attachments/AttachmentSource.cs', 'worker', ATTACHMENT_GROUP,
            (('        if (IsReceivedFile(full, dataDirectory)) return AttachmentStore.InternetZone;\n', '', 1),),
            'ATTACHMENT_SOURCE_ZONE_KEPT: a marked source and a received file are staged still marked, and fetch reports internet'),
    Witness('attachment-r2b-admitted-in-memory', 'tools/AgentBroker.Worker/Attachments/AttachmentStore.cs', 'network', ATTACHMENT_GROUP,
            (('            admittedFolders.Add((senderBroker, messageId));\n', '', 1),),
            'ATTACHMENT_QUARANTINE_FULL_NO_GET: with admitted files filling the quarantine an envelope is refused attachment_quarantine_full before any file request'),
    # Round 6 (S-019): as attachment-r2-envelope-swap, the GetOrStartPull text binding goes with the one-text check.
    Witness('attachment-r2b-one-text-first', 'tools/AgentBroker.Worker/Federation/PeerFederation.Attachments.cs', 'network', ATTACHMENT_GROUP,
            (('        if (attachments is not null) RequireOneText(key, textSha256, attachments);\n', '', 1),
             ("                if (existing.TextSha256 != textSha256)\n                    throw new BrokerException(AttachmentCodes.EnvelopeInvalid, \"A different text was sent under a message ID whose attachments are pending.\");\n", "", 1)),
            'ATTACHMENT_ONE_ENVELOPE_PER_ID: a second submission of the same message ID with a different envelope during its pull is refused attachment_envelope_invalid; the original is admitted'),
    # R3: the block is the only read of `unpaired`, so the mutant leaves it read; deleting the read too fails the Worker's
    # warnings-as-errors build (CS0219) instead of testing anything.
    Witness('attachment-r2b-pairing-abandon', 'tools/AgentBroker.Worker/Federation/PeerFederation.Attachments.cs', 'network', ATTACHMENT_GROUP,
            (('                if (unpaired)\n                {\n                    Abandon(key, attachments);\n                    throw new BrokerException(AttachmentCodes.RefusedByPolicy, "This broker no longer accepts attachments from that broker.");\n                }\n', '                _ = unpaired;\n', 1),),
            'ATTACHMENT_REVOKED_BEFORE_ADMISSION: a pairing revoked after the files arrived but before admission refuses the message attachments_refused_by_policy and keeps nothing'),
    Witness('attachment-r2b-stale-defer', 'tools/AgentBroker.Worker/Federation/PeerFederation.Attachments.cs', 'network', ATTACHMENT_GROUP,
            # Round 6 moved the stale branch to the end of the Verified case. The mutant now drops the recheck from the admission
            # condition, so a stale Verified admits without its file (the old mutant returned a null receipt); the same label
            # catches it.
            (('                    if (!known && present && !otherText)\n', '                    if (!known && !otherText)\n', 1),),
            'ATTACHMENT_STALE_VERIFIED_REPULLS: a verified pull whose files were removed before admission pulls again; the message is never admitted without its files'),
    Witness('attachment-r2b-linked-count', 'tools/AgentBroker.Worker/Federation/PeerFederation.Attachments.cs', 'network', ATTACHMENT_GROUP,
            (('            Interlocked.Increment(ref AttachmentLinkedSourcesLive);\n', '', 1),),
            'ATTACHMENT_PULL_STATES_BOUNDED: 50 aborted forwards never hold more than the pull-state cap, finished states go once their grace passes, and every linked source is released'),
    # Network
    Witness("attachment-r2b-one-text-manifest", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        held ??= attachments.ReceivedEnvelopeSha256(key.Peer, key.Message);\n", "", 1),),
            "ATTACHMENT_ONE_TEXT_AFTER_DROP: after a transient drop, another envelope or plain text under the same message ID is refused while the received folder holds the first envelope's files"),
    Witness("attachment-r2b-prevalidate-once", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (!PullStarted(key)) RequireAdmissible(caller, message);", "        RequireAdmissible(caller, message);", 1),),
            "ATTACHMENT_PREVALIDATION_ONCE: once a pull runs, a forward during a recipient lease flicker defers instead of being refused, and the message is admitted when the recipient is back"),
    Witness("attachment-r2b-pull-states-share", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            if (pulls.Values.Count(pull => pull.Peer == peer.BrokerId) >= limits.MaximumPullStatesPerPeer) return null;\n", "", 1),),
            "ATTACHMENT_PER_PEER_PULL_STATES: a broker at its share of the pull-state table defers its own next message without a file request, while another broker's pull starts"),
    Witness("attachment-r2b-deferrals-share", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            if (!firstPull.ContainsKey(key) && firstPull.Keys.Count(entry => entry.Peer == peer.BrokerId) >= limits.MaximumDeferralsPerPeer) return null;\n", "", 1),),
            "ATTACHMENT_PER_PEER_DEFERRALS: a broker at its share of the deferral table defers its own next message without a file request, while another broker's is admitted"),
    Witness("attachment-r2b-sweep-gate", ATTACHMENT_STORE, "network", ATTACHMENT_GROUP,
            (("                lock (AdmissionGate)\n", "                lock (new object())\n", 1),),
            "ATTACHMENT_SWEEP_WAITS_FOR_ADMISSION: a sweep that starts between the recheck and the admission waits for it, and the admitted message keeps its file"),
    Witness("attachment-r2b-admission-gate", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                lock (attachments.AdmissionGate)\n", "                lock (new object())\n", 1),),
            "ATTACHMENT_SWEEP_WAITS_FOR_ADMISSION: a sweep that starts between the recheck and the admission waits for it, and the admitted message keeps its file"),
    Witness("attachment-r2b-cleanup-before-lookup", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            # Round 6 made the lookup a block (the text binding), so the cleanup moves to just after it: lookup first, as before.
            (("            CleanupPulls(attachments);\n            if (pulls.TryGetValue(key, out var existing))\n",
              "            if (pulls.TryGetValue(key, out var existing))\n", 1),
             ("            int running = pulls.Values.Count(pull => !pull.Task.IsCompleted);\n",
              "            CleanupPulls(attachments);\n            int running = pulls.Values.Count(pull => !pull.Task.IsCompleted);\n", 1)),
            # The swept scenario moves the clock past the deferral bound, so it is the first check that depends on this order.
            "ATTACHMENT_SWEPT_PULL_STARTS_AFRESH: after the sweep removes an unadmitted verified folder, the next forward pulls afresh and admits with the file present"),
    Witness("attachment-r2b-revoke-before-publish", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        // a revoke during the body publishes nothing (PullAsync turns the refusal into Revoked).\n        Current(authorization);\n",
              "        // a revoke during the body publishes nothing (PullAsync turns the refusal into Revoked).\n", 1),),
            "ATTACHMENT_REVOKED_MID_BODY: a pairing revoked while the file's body is arriving publishes nothing and answers attachments_refused_by_policy"),
    # Lane attach-pairing, check b (was attachment-r2b-allow-before-admission): the pairing check at admission is dropped.
    Witness("attachment-r2b-pairing-before-admission", STORE_SOURCE_R3, "network", ATTACHMENT_GROUP,
            (("            if (requiredAuthorization is not null && !(peerAuthorizations.TryGetValue(requiredAuthorization.BrokerId, out var generation) &&\n                generation == requiredAuthorization.Stamp)) Fail(PeerAuthorizationChanged);\n", "", 1),),
            "ATTACHMENT_REVOKED_BEFORE_ADMISSION: a pairing revoked after the files arrived but before admission refuses the message attachments_refused_by_policy and keeps nothing"),
    Witness("attachment-r2b-defer-mapping", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                case ReserveResult.Defer:\n                    return null;\n", "", 1),),
            "ATTACHMENT_RESERVE_DEFER_NO_GET: a pull that does not fit the broker's in-flight share waits (attachment_fetch_pending) without a file request"),
    Witness("attachment-r2b-refuse-full-arm", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                case ReserveResult.RefuseFull:\n                    throw new BrokerException(AttachmentCodes.QuarantineFull, \"The attachment quarantine is full.\");\n", "", 1),),
            "ATTACHMENT_QUARANTINE_FULL_NO_GET: with admitted files filling the quarantine an envelope is refused attachment_quarantine_full before any file request"),
    Witness("attachment-r2b-linked-dispose", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("    private void DisposeWhenDone(PullState state) =>\n"
              "        state.DisposeWhenDone(() => Interlocked.Decrement(ref AttachmentLinkedSourcesLive));\n",
              "    private void DisposeWhenDone(PullState state) { }\n", 1),),
            "ATTACHMENT_PULL_STATES_BOUNDED: 50 aborted forwards never hold more than the pull-state cap, finished states go once their grace passes, and every linked source is released"),
    Witness("attachment-r2b-retry-no-pull", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (store.AcceptIfCompleted(message, caller, principal) is { } completed) return Results.Json(completed, Json);\n", "", 1),),
            "ATTACHMENT_IDEMPOTENT_RETRY: a retry of an admitted message is answered by the store and never pulls again"),
    Witness("attachment-r2b-policy-before-invalid", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            ((GATE_LINE +
              "            throw new BrokerException(AttachmentCodes.RefusedByPolicy, \"This broker does not accept attachments from that broker.\");\n"
              "        if (parse == AttachmentParse.Invalid)\n"
              "            throw new BrokerException(AttachmentCodes.EnvelopeInvalid, \"The attachment envelope is invalid.\");\n",
              "        if (parse == AttachmentParse.Invalid)\n"
              "            throw new BrokerException(AttachmentCodes.EnvelopeInvalid, \"The attachment envelope is invalid.\");\n" +
              GATE_LINE +
              "            throw new BrokerException(AttachmentCodes.RefusedByPolicy, \"This broker does not accept attachments from that broker.\");\n", 1),),
            "ATTACHMENT_INVALID_ENVELOPE_REFUSED: a five-entry envelope is refused attachment_envelope_invalid by a broker with attachments on, and by policy first by one with attachments off"),
    Witness("attachment-r2b-prevalidate-sender", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (message.Sender.BrokerId != caller) throw new BrokerException(\"sender_mismatch\", \"The sender must belong to the authenticated broker.\");\n", "", 1),),
            "ATTACHMENT_PREVALIDATED_SENDER: an envelope whose sender is not on the forwarding broker is refused before any file request"),
    Witness("attachment-r2b-prevalidate-expiry", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (message.ExpiresAt <= Now) throw new BrokerException(\"invalid_message\", \"The message has expired.\");\n", "", 1),),
            "ATTACHMENT_PREVALIDATED_EXPIRED: an envelope already past its deadline is refused before any file request"),
    Witness("attachment-r2b-prevalidate-private", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            if (row.IsPrivate) throw new BrokerException(\"private_session\", \"The recipient is private.\");\n", "", 1),),
            "ATTACHMENT_PREVALIDATED_PRIVATE: an envelope to a private session is refused private_session before any file request"),
    Witness("attachment-r2b-prevalidate-receive", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("            if (!row.Capabilities.HasFlag(SessionCapabilities.Receive)) throw new BrokerException(\"recipient_cannot_receive\", \"The recipient cannot receive.\");\n", "", 1),),
            "ATTACHMENT_PREVALIDATED_CANNOT_RECEIVE: an envelope to a session that cannot receive is refused before any file request"),
    Witness("attachment-r2b-prevalidate-transit", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (message.Recipient.BrokerId != store.BrokerId) throw new BrokerException(\"transit_refused\", \"Only direct federation is accepted.\");\n", "", 1),),
            "ATTACHMENT_PREVALIDATED_TRANSIT: an envelope for a session on a third broker is refused transit_refused before any file request"),
    # M2: the one-text check runs before plain text goes straight to the store (check-coverage audit, wf_03b67994-abe).
    Witness("attachment-r2b-one-text-order", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (attachments is not null) RequireOneText(key, textSha256, attachments);\n        if (parse == AttachmentParse.NotEnvelope) return AcceptOrdinary(authenticated, message, principal);\n",
              "        if (parse == AttachmentParse.NotEnvelope) return AcceptOrdinary(authenticated, message, principal);\n        if (attachments is not null) RequireOneText(key, textSha256, attachments);\n", 1),),
            "ATTACHMENT_ONE_TEXT_PLAIN_DURING_PULL: plain text under a message ID whose envelope is still pulling is refused attachment_envelope_invalid"),
    # DECISIONS 64: the sender's own bound, live end to end, never refuses a slow but serving recipient early.
    Witness("attachment-r2b-sender-bound-early-network", ATTACHMENT_RUNTIME, "network", ATTACHMENT_GROUP,
            (("            result = Attachments?.FetchPendingExpired(receipt.Message.Id, AgentBroker.Worker.Federation.PeerFederation.AttachmentDeferralBound) == true",
              "            result = Attachments?.FetchPendingExpired(receipt.Message.Id, TimeSpan.FromMinutes(1)) == true", 1),),
            "ATTACHMENT_SENDER_BOUND_NOT_EARLY: with the sender's own bound live, a slow but serving recipient within its shares is admitted end to end, nine minutes after the first deferral"),
)

# ---- lane F round 5 (DECISIONS 96): code defects the round-4 doc-claims audit confirmed (lanes/F/round4/CLASSIFICATION.md) ----
R5_PENDING_CAP = "            if (admittedPeer + reservedPeer + orphanPeer + bytes > Limits.PerPeerAdmittedBytes) return ReserveResult.Defer;\n"
ATTACHMENT_R5_WITNESSES = (
    # Item 6: a broker's running pulls and its folders not yet admitted count against its admitted cap.
    Witness("attachment-r5-pending-cap", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((R5_PENDING_CAP, "", 1),),
            "ATTACHMENT_PER_PEER_CAP_COUNTS_PENDING: one broker's running pulls and its folders not yet admitted count against its admitted cap, so a concurrent pull defers instead of passing it; another broker's still starts"),
    Witness("attachment-r5-pending-cap-orphan", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            ((R5_PENDING_CAP, R5_PENDING_CAP.replace(" + orphanPeer", ""), 1),),
            "ATTACHMENT_PER_PEER_CAP_COUNTS_PENDING: one broker's running pulls and its folders not yet admitted count against its admitted cap, so a concurrent pull defers instead of passing it; another broker's still starts"),
    # Item 1: one file another program holds open no longer keeps its siblings and the manifest.
    Witness("attachment-r5-delete-stops-at-locked", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // the next file still goes",
              "            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { break; } // the next file still goes", 1),),
            "ATTACHMENT_SWEEP_LOCKED_FILE_ALONE: a received file another program holds open stays alone: the sweep deletes its siblings and the manifest now, and the file once it is released"),
    # Item 8: a first deferral whose stamp could not be stored is kept in memory.
    Witness("attachment-r5-unstored-stamp-forgotten", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                unstoredFetchPending[messageId] = stamp;\n", "", 1),),
            "ATTACHMENT_SENDER_BOUND_WITHOUT_STAMP: a sender that cannot store its first-deferral stamp still refuses at its 10-minute bound (not at 9 min, at 11 min)"),
    # Item 9: a manifest held open by another program is busy, not missing.
    Witness("attachment-r5-busy-manifest-missing", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("ManifestBusy(messageId) ? OutgoingState.Busy : OutgoingState.Missing;", "ManifestBusy(messageId) ? OutgoingState.Missing : OutgoingState.Missing;", 1),),
            "ATTACHMENT_BUSY_MANIFEST_DEFERS: a staged manifest another program holds open answers busy (a deferral), not the 404 that ends the message; a missing manifest is still a 404"),
    # Item 15: the recount counts stored attachments only, in the inbox and in the outbox.
    Witness("attachment-r5-recount-inbox-temporaries", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                foreach (var file in SafeFiles(folder)) if (IsStoredFileName(file.Name)) { bytes += file.Length; files++; }",
              "                foreach (var file in SafeFiles(folder)) if (file.Name != ManifestName) { bytes += file.Length; files++; }", 1),),
            "ATTACHMENT_RECOUNT_STORED_FILES_ONLY: the quarantine and the outbox count stored attachments only: a LocalOutputFile temporary beside them is neither a received file nor quota bytes"),
    Witness("attachment-r5-recount-outbox-temporaries", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            foreach (var file in SafeFiles(folder)) if (IsStoredFileName(file.Name)) outbox += file.Length;",
              "            foreach (var file in SafeFiles(folder)) if (file.Name is not (ManifestName or FetchPendingName)) outbox += file.Length;", 1),),
            "ATTACHMENT_RECOUNT_STORED_FILES_ONLY: the quarantine and the outbox count stored attachments only: a LocalOutputFile temporary beside them is neither a received file nor quota bytes"),
)

# ---- lane F round 6 (DECISIONS 116, 119): the races S-017 (items 5 and 11), S-018 (item 10) and S-019 (item 17) fixed in
# 1.10.5, and the defense-in-depth lines S-013a and S-013b. Each recipe reverts one guard. ----
R6_DELETE_WAITS = "ATTACHMENT_DELETE_WAITS_FOR_PUBLICATION: a received folder's deletion that lands inside a publication waits for it, then deletes the folder, and neither waits forever"
R6_RECOUNT = "ATTACHMENT_MISMATCH_RECOUNT_FAULT_STAYS: an IO fault in the recount after a received file that no longer hashes stays inside HasVerified: the file is deleted and the answer is not verified"
R6_ABANDON_WAITS = "ATTACHMENT_ABANDON_WAITS_FOR_ADMISSION: a forward that passes the 10-minute bound while another forward of the same message is being admitted waits for that admission, keeps its files and answers the admitted receipt"
ATTACHMENT_R6_WITNESSES = (
    # Item 11: the publication holds the folder's gate from the manifest check to the count.
    Witness("attachment-r6-publish-folder-gate", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("        lock (FolderGate(senderBroker, messageId))\n        {\n            using var directory = HoldManagedDirectory(folder, create: true);",
              "        BeforePublishFile?.Invoke();\n        lock (FolderGate(senderBroker, messageId))\n        {\n            using var directory = HoldManagedDirectory(folder, create: true);", 1),
             ("bytes, beforePublish: BeforePublishFile,", "bytes, beforePublish: null,", 1)),
            R6_DELETE_WAITS),
    # Item 11: a refusal's deletion takes the folder's gate too.
    Witness("attachment-r6-delete-folder-gate", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                lock (FolderGate(senderBroker, messageId)) DeleteFolder(InboxFolder(senderBroker, messageId));\n",
              "                DeleteFolder(InboxFolder(senderBroker, messageId));\n", 1),),
            R6_DELETE_WAITS),
    # Item 11, the sweep's side: the sweep's deletion takes the folder's gate too.
    Witness("attachment-r6-sweep-folder-gate", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                        lock (FolderGate(senderBroker, messageId)) DeleteFolder(folder.FullName);\n",
              "                        DeleteFolder(folder.FullName);\n", 1),),
            "ATTACHMENT_SWEEP_WAITS_FOR_PUBLICATION: a sweep that reaches a received folder while a file is being published into it waits for the publication, then deletes the folder, and neither waits forever"),
    # The folder gate's no-deadlock check (DECISIONS 116): a publication that waits for the admission gate while it holds the
    # folder's gate deadlocks with a deletion (admission gate, then folder gate); the check's bound must report it.
    Witness("attachment-r6-publish-gate-inversion", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            lock (gate)\n            {\n                inboxFolderBytes[(senderBroker, messageId)] =",
              "            lock (AdmissionGate) lock (gate)\n            {\n                inboxFolderBytes[(senderBroker, messageId)] =", 1),),
            R6_DELETE_WAITS),
    # S-013a: the recount after a mismatching file keeps its IO fault, by the call and by the filter.
    Witness("attachment-r6-recount-fault-escapes", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("        DeleteExact([path], null);\n        TryRecount();\n", "        DeleteExact([path], null);\n        Recount();\n", 1),),
            R6_RECOUNT),
    Witness("attachment-r6-recount-filter", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("        try { Recount(); }\n        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BrokerException) { }\n",
              "        try { Recount(); }\n        catch (Exception error) when (error is UnauthorizedAccessException or BrokerException) { }\n", 1),),
            R6_RECOUNT),
    # Item 5: a refusal's deletion holds the admission gate, keeps an admitted folder, and the Defer path answers its receipt.
    Witness("attachment-r6-abandon-admission-gate", ATTACHMENT_STORE, "network", ATTACHMENT_GROUP,
            (("    internal bool DeleteInbox(Guid senderBroker, Guid messageId)\n    {\n        lock (AdmissionGate)\n        {\n",
              "    internal bool DeleteInbox(Guid senderBroker, Guid messageId)\n    {\n        {\n", 1),),
            R6_ABANDON_WAITS),
    Witness("attachment-r6-abandon-keeps-admitted", ATTACHMENT_STORE, "network", ATTACHMENT_GROUP,
            (("            if (AdmittedHere(senderBroker, messageId)) return true;\n", "            if (AdmittedHere(Guid.Empty, messageId)) return true;\n", 1),),
            R6_ABANDON_WAITS),
    Witness("attachment-r6-defer-answers-receipt", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("        if (store.AcceptIfCompleted(message, caller, principal) is { } admitted) return Results.Json(admitted, Json);\n", "", 1),),
            R6_ABANDON_WAITS),
    # Item 17: the text bound to the pull in GetOrStartPull (DECISIONS 119: fires every run through the BeforePullLookup seam).
    Witness("attachment-r6-text-bound", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                if (existing.TextSha256 != textSha256)\n                    throw new BrokerException(AttachmentCodes.EnvelopeInvalid, \"A different text was sent under a message ID whose attachments are pending.\");\n", "", 1),),
            "ATTACHMENT_ONE_TEXT_RACE_BOUND_TO_PULL: a second text under a message ID that passed the one-text check before the first text's pull was registered is refused attachment_envelope_invalid by that pull; the admitted text is the manifest's envelope"),
    # Item 18 (DECISIONS 120): the sweep never walks an attachments root that is itself a reparse point.
    Witness("attachment-r6-sweep-root-itself", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("        if (RootIsReparsePoint()) return;\n", "", 1),),
            "ATTACHMENT_SWEEP_ROOT_ITSELF_JUNCTION: an attachments root that is itself a junction is never walked, so the sweep deletes nothing in the tree it points to"),
    # Item 18 (DECISIONS 122): a refusal's deletion (DeleteInbox, behind Abandon) never goes through that root either; the
    # sweep's guard stays in place, so only this path's guard is removed.
    Witness("attachment-r6-abandon-root-itself", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            if (!RootIsReparsePoint())\n                lock (FolderGate(senderBroker, messageId)) DeleteFolder(InboxFolder(senderBroker, messageId));\n",
              "            lock (FolderGate(senderBroker, messageId)) DeleteFolder(InboxFolder(senderBroker, messageId));\n", 1),),
            "ATTACHMENT_ABANDON_ROOT_ITSELF_JUNCTION: a refusal's deletion of a received folder never goes through an attachments root that is itself a junction"),
    # S-020 (F-X1C-Q1, DECISIONS 123): a message's own kept files are not counted again as unadmitted data on its retry.
    Witness("attachment-r6-partial-own-once", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                else if (folder != key && !reservations.ContainsKey(folder)) { orphan += size; if (folder.Peer == senderBroker) orphanPeer += size; }\n",
              "                else if (!reservations.ContainsKey(folder)) { orphan += size; if (folder.Peer == senderBroker) orphanPeer += size; }\n", 1),),
            "ATTACHMENT_PARTIAL_RETRY_COUNTS_OWN_BYTES_ONCE: a retry of the same message after a partial pull counts its kept files once on the per-peer admitted, pool and in-flight bounds, while another message still counts them"),
    # S-013b: Drop releases only its own state's reservation.
    Witness("attachment-r6-drop-own", ATTACHMENT_FED, "network", ATTACHMENT_FINISH_GROUP,
            (("            if (OwnsPull(key, state))\n            {",
              '            if (!OwnsPull(key, state)) throw new InvalidOperationException("already retired");\n'
              "            if (OwnsPull(key, state))\n            {", 1),),
            "ATTACHMENT_DROP_REPLACEMENT: a late drop preserves the current transfer and reservation"),
)

# ---- lane F round 7 (DECISIONS 127): the S-019 residue; the admitted text is bound to the received folder's manifest. ----
ATTACHMENT_R7_WITNESSES = (
    Witness("attachment-r7-manifest-text", ATTACHMENT_FED, "network", ATTACHMENT_GROUP,
            (("                    otherText = !known && attachments.ReceivedEnvelopeSha256(caller, message.Id) is { } recorded && recorded != textSha256;\n",
              "                    otherText = false;\n", 1),),
            "ATTACHMENT_ONE_TEXT_BOUND_TO_MANIFEST: a second text that passed the one-text check before the first text's manifest existed is refused attachment_envelope_invalid at admission once the first pull's state is gone; the admitted text is the manifest's envelope"),
)

# ---- 1.10.6 lane N round 1 (N-broker-native-confirmation-01): the Codex typed pre-frame deferral in the worker. ----
# CodexPreFrameChecks.cs stops at its first failure, so each mutant must fail exactly its own label. The library half
# (DiscoveryTimeoutChecks.cs) has its witnesses in run_agentbroker_pin_diagnostic_mutations.py (desktop family).
CODEX_ADAPTER = "tools/AgentBroker.Worker/Adapters/CodexNativeAdapter.cs"
CODEX_PROVIDER = "tools/AgentBroker.Worker/Adapters/CodexNativeProvider.cs"
PREFRAME_GROUP = ("--codex-preframe-only",)
NATIVE_R1_WITNESSES = (
    Witness("native-r1-preframe-reason-merged", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (('            return Deferred("native_owner_rediscovery_unavailable");\n',
              '            return Deferred("native_owner_unavailable");\n', 1),),
            "CODEX_ADAPTER_REDISCOVERY_DEFERS: pre-frame rediscovery results one to three defer under their own reason"),
    Witness("native-r1-preframe-bound-removed", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (("        if (count <= PreFrameDeferralBound)\n", "        if (count <= PreFrameDeferralBound * 1000)\n", 1),),
            "CODEX_REDISCOVERY_BOUND: the fourth consecutive pre-frame result of one message settles Uncertain with the stage named"),
    Witness("native-r1-preframe-io-stage-merged", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (('            "rediscovery_io" => "native_uncertain_raised_io",\n',
              '            "rediscovery_io" => "native_uncertain_raised_cancelled",\n', 1),),
            "CODEX_REDISCOVERY_STAGE_MAP: at the fourth result a spent attempt token reads native_uncertain_raised_cancelled and a rediscovery I/O failure native_uncertain_raised_io"),
    Witness("native-r1-preframe-count-not-reset", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (("                if (ResetsPreFrameCount(result)) preFrameDeferrals.Remove(KeyOf(message));\n", "", 1),),
            "CODEX_REDISCOVERY_RESET: another provider answer restarts the count, while adapter-level and pre-library provider deferrals neither count nor reset"),
    Witness("native-r1-preframe-reset-always", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (('        result.Outcome != DesktopSubmissionOutcome.DeferredNotSubmitted || result.ErrorCode is "native_context_busy" or "owner_unavailable";\n',
              "        true;\n", 1),),
            "CODEX_REDISCOVERY_RESET: another provider answer restarts the count, while adapter-level and pre-library provider deferrals neither count nor reset"),
    Witness("native-r1-preframe-lifetime-ignored", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (("    private static PreFrameKey KeyOf(BrokerMessage message) => new(message.Id, message.CreatedAt, message.Recipient);\n",
              "    private static PreFrameKey KeyOf(BrokerMessage message) => new(message.Id, default, message.Recipient);\n", 1),),
            "CODEX_REDISCOVERY_IDENTITY: the same UUID in a new lifetime, or to another recipient incarnation, starts at zero and leaves the original count alone"),
    Witness("native-r1-preframe-recipient-ignored", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (("    private static PreFrameKey KeyOf(BrokerMessage message) => new(message.Id, message.CreatedAt, message.Recipient);\n",
              "    private static PreFrameKey KeyOf(BrokerMessage message) => new(message.Id, message.CreatedAt, default!);\n", 1),),
            "CODEX_REDISCOVERY_IDENTITY: the same UUID in a new lifetime, or to another recipient incarnation, starts at zero and leaves the original count alone"),
    Witness("native-r1-preframe-prune-removed", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (("clock.GetElapsedTime(pair.Value.At, now) > PreFrameDeferralRetention)",
              "clock.GetElapsedTime(pair.Value.At, now) > PreFrameDeferralRetention * 1000)", 1),),
            "CODEX_REDISCOVERY_PRUNED: a count not updated for ten monotonic minutes is pruned and the next pre-frame result starts at zero"),
    Witness("native-r1-preframe-cap-removed", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (("                preFrameDeferrals.Remove(preFrameDeferrals.MinBy(pair => pair.Value.At).Key);\n", "                _ = 0;\n", 1),),
            "CODEX_REDISCOVERY_BOUNDED_STORAGE: one more distinct message than the cap leaves exactly the cap of pre-frame counts"),
    Witness("native-r1-preframe-map-static", CODEX_ADAPTER, "worker", PREFRAME_GROUP,
            (("    private readonly Dictionary<PreFrameKey, (int Count, long At)> preFrameDeferrals = [];\n",
              "    private static readonly Dictionary<PreFrameKey, (int Count, long At)> preFrameDeferrals = [];\n", 1),),
            "CODEX_REDISCOVERY_RESTART: a new adapter instance (a worker restart) starts every message at zero"),
    Witness("native-r1-preframe-retire-always", CODEX_PROVIDER, "worker", PREFRAME_GROUP,
            ((" && submitted.ConnectionClosed) await RetireOwnerConnectionAsync();", ") await RetireOwnerConnectionAsync();", 1),),
            "CODEX_REDISCOVERY_RETIRE_ONLY_CLOSED: a pre-frame deferral keeps an open owner connection and retires a closed one"),
    Witness("native-r1-rediscovery-wait-reason-collapsed", "src/AgentBroker.Core/BrokerStore.WaitingMail.cs", "core", ("--waiting-mail-only",),
            (('"native_owner_unavailable" or "native_owner_rediscovery_unavailable" or ', '"native_owner_unavailable" or ', 1),),
            "WAIT_REASON_REDISCOVERY"),
)

# ---- 1.10.6 lane N round 1 B1: the native-cause advisory grace and the advisory_withheld events (UncertainNoticeChecks.Grace).
# The Grace checks run before every older notice check and the file stops at its first failure, so each mutant reports at
# its own label. Mutants keep every field and local read (TreatWarningsAsErrors).
EVENTS = "src/AgentBroker.Core/BrokerEventLog.cs"
NOTICE_GROUP = ("--uncertain-notices-only",)
DUE_RETURN = "        return clock.GetElapsedTime(since, stamp) >= UncertainAdvisoryGrace;\n"
NATIVE_R1_GRACE_WITNESSES = (
    Witness("native-r1-grace-time-removed", STORE, "core", NOTICE_GROUP, ((DUE_RETURN, "        return true;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_SETTLE_BEFORE: a native-cause source the recipient settles at grace minus one second sends no advisory"),
    Witness("native-r1-grace-boundary-late", STORE, "core", NOTICE_GROUP,
            ((DUE_RETURN, "        return clock.GetElapsedTime(since, stamp) > UncertainAdvisoryGrace;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_NEVER_SETTLES: with no other write, an unsettled native-cause advisory is admitted at exactly the grace, not a second before"),
    Witness("native-r1-grace-admitted-withdrawn", STORE, "core", NOTICE_GROUP,
            (("            var next = previous with { Status = outcome, UpdatedAt = decidedAt, Reason = reason, Attempts = 1 };\n"
              "            messages[index] = next;\n",
              "            var next = previous with { Status = outcome, UpdatedAt = decidedAt, Reason = reason, Attempts = 1 };\n"
              "            messages[index] = next;\n"
              "            messages.RemoveAll(r => r.Message.Id == SenderNoticeId(previous));\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_SETTLE_AFTER: an advisory admitted at the grace stays historical when the recipient settles a second later"),
    Witness("native-r1-grace-scope-widened", STORE, "core", NOTICE_GROUP,
            (("        source.Status == MessageStatus.Uncertain && source.Reason is { } reason &&\n"
              "        (reason.StartsWith(\"native_\", StringComparison.Ordinal) || WakeOnly(reason));\n",
              "        source.Status == MessageStatus.Uncertain;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_RESTART_CAUSE_IMMEDIATE: a restart_during_submission advisory is admitted at once, outside the grace"),
    Witness("native-r1-grace-wall-clock", STORE, "core", NOTICE_GROUP,
            ((DUE_RETURN, "        return Now >= source.UpdatedAt + UncertainAdvisoryGrace;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_WALL_ROLLBACK: repeated partial wall-clock rollbacks inside the window still admit the advisory at exactly 120 monotonic seconds"),
    Witness("native-r1-grace-prestart-arm", STORE, "core", NOTICE_GROUP,
            ((DUE_RETURN, "        return clock.GetElapsedTime(since, stamp) >= UncertainAdvisoryGrace || Now < source.UpdatedAt;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_PRESTART: a wall clock set before the Uncertain time neither admits the advisory early nor holds it past 120 monotonic seconds"),
    # X1d N-D5 / N-T1 (DECISIONS 25): only the constructor's open-time seed removed. Fixture B (no due check before 119 s) then
    # gets its timer from the seed-where-missing path at 119 s and is not due at 120 s.
    Witness("native-r1-grace-open-seed-removed", STORE, "core", NOTICE_GROUP,
            (("            foreach (var (id, source) in owed) if (InGrace(source)) advisoryEligible.TryAdd(id, opened);\n",
              "            _ = opened;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_RESTART_REELIGIBLE: after a clean reopen the retained advisory is admitted 120 monotonic seconds after the open, neither at once nor never"),
    Witness("native-r1-grace-restart-due-at-once", STORE, "core", NOTICE_GROUP,
            (("advisoryEligible.TryAdd(id, opened);", "advisoryEligible.TryAdd(id, opened - this.clock.TimestampFrequency * 1000);", 1),),
            "UNCERTAIN_NOTICE_GRACE_RESTART_REELIGIBLE: after a clean reopen the retained advisory is admitted 120 monotonic seconds after the open, neither at once nor never"),
    Witness("native-r1-grace-owedready-ungated", STORE, "core", NOTICE_GROUP,
            (("            (!InGrace(pair.Value) || Due(advisoryEligible, pair.Key, pair.Value, stamp)) && Admissible(", "            Admissible(", 1),),
            "UNCERTAIN_NOTICE_GRACE_NO_CHURN: delivery passes inside the grace write nothing for a not-yet-due advisory"),
    Witness("native-r1-grace-event-before-write", STORE, "core", NOTICE_GROUP,
            (("                (advisoryEvents ??= []).Add(WithheldEvent(source, next.Messages));\n",
              "                events.Append(WithheldEvent(source, next.Messages));\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_FAILED_SETTLEMENT: a settlement whose snapshot write fails leaves the source Uncertain, the advisory owed and nothing recorded; the retry withholds it"),
    Witness("native-r1-grace-refused-cancelled", STORE, "core", NOTICE_GROUP,
            (("            if (Refusal(owner, withText, records, pending) is { } refused) { owedRefusal[id] = refused; continue; }\n",
              "            if (Refusal(owner, withText, records, pending) is { } refused) { owedRefusal[id] = refused; if (InGrace(source)) owing.Remove(id); continue; }\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_SENDER_AWAY: a due advisory whose sender is away or has no queue room stays owed and is admitted when the sender returns or has room"),
    Witness("native-r1-grace-due-before-retention", STORE, "core", NOTICE_GROUP,
            (("            // B1: not yet due, a native-cause advisory stays owed with no refusal recorded (it is not refused, only early).\n"
              "            if (InGrace(source) && !Due(timers ??= new(advisoryEligible), id, source, stamp)) continue;\n", "", 1),
             ("            // A notice is sent only while its source is retained, so it never arrives after its evidence has gone.\n",
              "            if (InGrace(source) && !Due(timers ??= new(advisoryEligible), id, source, stamp)) continue;\n"
              "            // A notice is sent only while its source is retained, so it never arrives after its evidence has gone.\n", 1)),
            "UNCERTAIN_NOTICE_GRACE_RETENTION_COUNTED: a native-cause advisory whose source retention ends inside the grace is dropped and counted, not hidden"),
    Witness("native-r1-grace-timer-published-early", STORE, "core", NOTICE_GROUP,
            (("            if ((owing ??= new(owed)).TryAdd(id, Source(ended)) && InGrace(ended)) (timers ??= new(advisoryEligible))[id] = stamp;\n",
              "            if ((owing ??= new(owed)).TryAdd(id, Source(ended)) && InGrace(ended)) advisoryEligible.TryAdd(id, stamp);\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_TIMER_STAGED: the grace starts at the commit that succeeds, never at a failed attempt"),
    Witness("native-r1-events-not-written", STORE, "core", NOTICE_GROUP,
            (("            if (advisoryEvents is not null) foreach (var line in advisoryEvents) events.Append(line);\n", "", 1),),
            "UNCERTAIN_NOTICE_WITHHELD_EVENT: a withheld advisory leaves one advisory_withheld line naming the message, recipient, Uncertain step and settlement"),
    Witness("native-admitted-trace-omitted", STORE, "core", NOTICE_GROUP,
            (("            if (InGrace(source))\n                (advisoryEvents ??= []).Add(AdmittedEvent(source, now));\n", "", 1),),
            "UNCERTAIN_NOTICE_ADMITTED_EVENT: a successful native grace admission records its source, exact recipient and both times once"),
    # X1d 033 / DECISIONS 24: a writer that keeps its handle open (a store-file scan would then throw on the open log).
    Witness("native-r1-events-writer-held", EVENTS, "core", NOTICE_GROUP,
            (("    private long lost;\n", "    private long lost;\n    private FileStream? held;\n", 1),
             ("            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) stream.Write(bytes);\n",
              "            held ??= new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read); held.Write(bytes); held.Flush();\n", 1)),
            "UNCERTAIN_NOTICE_EVENTS_CLOSED_APPEND: once an append returns, a scan of the store files can read broker-events.jsonl: the store holds no write handle on it"),
    Witness("native-r1-events-rotation-removed", EVENTS, "core", NOTICE_GROUP,
            (("            if (existing.Exists && existing.Length + bytes.Length > MaximumBytes) File.Move(path, rotated, overwrite: true);\n",
              "            if (existing.Exists && existing.Length + bytes.Length > MaximumBytes) _ = rotated;\n", 1),),
            "UNCERTAIN_NOTICE_EVENTS_ROTATION: at the 1 MiB cap the events file rotates once to broker-events.1.jsonl, replacing the older one"),
    Witness("native-r1-events-lost-dropped", EVENTS, "core", NOTICE_GROUP,
            (("            if (lost > 0) line[\"eventsLost\"] = lost;\n", "", 1),),
            "UNCERTAIN_NOTICE_EVENTS_WRITE_FAILURE: a failed event write leaves the settlement committed and is counted into the next line as eventsLost"),
    Witness("native-r1-events-text-included", STORE, "core", NOTICE_GROUP,
            (("            [\"event\"] = \"advisory_withheld\",\n",
              "            [\"event\"] = \"advisory_withheld\", [\"text\"] = settled?.Message.Text,\n", 1),),
            "UNCERTAIN_NOTICE_EVENTS_NO_TEXT: neither the current nor the rotated events file holds message text, while both name their messages"),
)

# ---- 1.10.6 lane N round 2 (killers/MANIFEST 962F063D; 028 sections 1g, 2, 5, 6 and 7, erratum 031; DEC 236, 237 and 238).
# Written after the advance onto e2184706, verbatim from the frozen killer lists, except stage K7, which is verbatim from its
# DEC 238 amendment (named in the comment above that row); every edit is a count-1 replace_exact and every expected label is
# the full InvalidOperationException text. The files stop at their first failure.

NATIVE_R2_TRACE_GROUP = ("--discovery-trace-only",)
NATIVE_R2_TRACE_WITNESSES = (
    Witness('native-r2-store-event-unstamped', 'src/AgentBroker.Core/BrokerStore.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            line["eventAt"] = Now.ToString("O");\n            events.Append(line);',
              '            events.Append(line);', 1),),
            'STORE_EVENT_APPENDED: AppendEvent writes one line, the caller keys first and eventAt from the store clock last'),
    Witness('native-r2-store-append-removed', 'src/AgentBroker.Core/BrokerStore.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            line["eventAt"] = Now.ToString("O");\n            events.Append(line);',
              '            line["eventAt"] = Now.ToString("O");\n            _ = line;', 1),),
            'STORE_EVENT_APPENDED: AppendEvent writes one line, the caller keys first and eventAt from the store clock last'),
    Witness('native-r2-store-kind-unchecked', 'src/AgentBroker.Core/BrokerEventLog.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            if (line["event"] is not JsonValue kind || !kind.TryGetValue(out string? name) || !ValidKind(name)) { lost++; return; }\n',
              '', 1),),
            'STORE_EVENT_KIND_REQUIRED: a line without a valid event name is refused and counted into the next line as eventsLost 1'),
    Witness('native-r2-store-size-unbounded', 'src/AgentBroker.Core/BrokerEventLog.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            if (bytes.Length > MaximumLineBytes) { lost++; return; }\n',
              '', 1),),
            'STORE_EVENT_SIZE_BOUNDED: a line over MaximumLineBytes once encoded is refused and counted into the next line as eventsLost 1'),
    Witness('native-r2-store-append-after-dispose', 'src/AgentBroker.Core/BrokerStore.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            if (disposed) return; // the owner lock is released (Dispose); this store no longer owns its directory',
              '            _ = disposed; // the owner lock is released (Dispose); this store no longer owns its directory', 1),),
            'STORE_EVENT_AFTER_DISPOSE_DROPPED: after Dispose AppendEvent neither throws nor writes'),
    Witness('native-r2-codex-unreached-collapsed', 'tools/AgentBroker.Worker/Adapters/CodexNativeAdapter.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('                outcome[conversation] = "skipped_unreached";',
              '                outcome[conversation] = "skipped_slow";', 1),),
            'CODEX_TRACE_OUTCOMES: the last completed Codex pass names each conversation outcome with the incarnation it renewed or kept, and a failed pass keeps that snapshot'),
    Witness('native-r2-codex-trace-published-on-failure', 'tools/AgentBroker.Worker/Adapters/CodexNativeAdapter.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            lastDiscoveryTrace = TraceOf(outcome, kept);\n            return sessions;',
              '            return sessions;', 1),('        finally { gate.Release(); }\n    }\n\n    public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) => SubmitAsync(message, null, token);',
              '        finally { lastDiscoveryTrace = TraceOf(outcome, kept); gate.Release(); }\n    }\n\n    public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) => SubmitAsync(message, null, token);', 1),),
            'CODEX_TRACE_OUTCOMES: the last completed Codex pass names each conversation outcome with the incarnation it renewed or kept, and a failed pass keeps that snapshot'),
    Witness('native-r2-claude-census-collapsed', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('new DiscoveryTraceRow(pair.Key, pair.Value, "absent")',
              'new DiscoveryTraceRow(pair.Key, pair.Value, "renewed")', 1),),
            'CLAUDE_TRACE_CENSUS: a Claude session renewed last pass and not this pass reads absent once, then leaves the census'),
    Witness('native-r2-claude-absent-sticky', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('traceCensus = complete ? observed.ToArray()',
              'traceCensus = complete ? observed.Concat(omitted).ToArray()', 1),),
            'CLAUDE_TRACE_CENSUS: a Claude session renewed last pass and not this pass reads absent once, then leaves the census'),
    Witness('claude-trace-partial-claims-absence', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('omitted.Where(pair => complete)',
              'omitted', 1),),
            'CLAUDE_TRACE_PARTIAL_RENEWALS: a partial scan reports its observed session without declaring the omitted one absent'),
    Witness('claude-trace-partial-replaces-census', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('observed.Concat(omitted).Take(ClaudeNativeProvider.MaximumCandidateCount)',
              'observed', 1),),
            'CLAUDE_TRACE_CONFIRMED_ABSENCE: the first complete scan after an omission reports the last confirmed incarnation absent'),
    Witness('claude-trace-drops-new-partial-id', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", ('--claude-trace-census-only',),
            (('observed.Concat(omitted).Take(ClaudeNativeProvider.MaximumCandidateCount)',
              'observed.Where(pair => traceCensus.Any(previous => previous.Key == pair.Key)).Concat(omitted).Take(ClaudeNativeProvider.MaximumCandidateCount)', 1),),
            'CLAUDE_TRACE_PARTIAL_FIRST_ABSENCE: a session first observed on a partial scan is reported absent once on the next complete empty scan'),
    Witness('claude-trace-keeps-old-partial-incarnation', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", ('--claude-trace-census-only',),
            (('observed.Concat(omitted).Take(ClaudeNativeProvider.MaximumCandidateCount)',
              'observed.Select(pair => traceCensus.FirstOrDefault(previous => previous.Key == pair.Key, pair)).Concat(omitted).Take(ClaudeNativeProvider.MaximumCandidateCount)', 1),),
            'CLAUDE_TRACE_PARTIAL_LATEST_INCARNATION: a complete empty scan reports only the incarnation most recently observed on a partial scan absent, once'),
    Witness('claude-trace-retention-bound', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", ('--claude-trace-capacity-only',),
            (('.Take(ClaudeNativeProvider.MaximumCandidateCount)',
              '.Take(ClaudeNativeProvider.MaximumCandidateCount + 1)', 1),),
            'CLAUDE_TRACE_RETENTION_BOUND: a partial scan evicts silently and the next complete scan closes the 32 most recently observed sessions once, with ordinal ties'),
    Witness('claude-trace-retention-evicts-newest', 'tools/AgentBroker.Worker/Adapters/ClaudeNativeAdapter.cs', "worker", ('--claude-trace-capacity-only',),
            (('.Take(ClaudeNativeProvider.MaximumCandidateCount)',
              '.TakeLast(ClaudeNativeProvider.MaximumCandidateCount)', 1),),
            'CLAUDE_TRACE_RETENTION_BOUND: a partial scan evicts silently and the next complete scan closes the 32 most recently observed sessions once, with ordinal ties'),
    Witness('native-r2-append-removed', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        store.AppendEvent(PassLine(adapterId, failure, census, diagnostics, changed, dropped));',
              '        _ = PassLine(adapterId, failure, census, diagnostics, changed, dropped);', 1),),
            'DISCOVERY_PASS_WRITTEN: the first pass writes one discovery_pass line naming each row session, incarnation and outcome'),
    Witness('native-r2-change-gate-removed', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        if (Unchanged(',
              '        if (trace.Rows.Count < 0 && Unchanged(', 1),),
            'DISCOVERY_PASS_NO_CHURN: identical passes write no further discovery_pass line'),
    Witness('native-r2-label-included', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            ["outcome"] = pair.Value.Outcome,',
              '            ["outcome"] = pair.Value.Outcome, ["label"] = observed.GetValueOrDefault(pair.Key)?.Label,', 1),),
            'DISCOVERY_PASS_NO_LABEL: discovery_pass lines hold only the schema keys and no row label is anywhere in the events file'),
    Witness('native-r2-dropped-omitted', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        ["dropped"] = TraceArray(dropped),',
              '        ["dropped"] = null,', 1),),
            'DISCOVERY_PASS_DROPPED: session IDs the last written completed pass reported and this pass no longer reports are named in dropped on the next discovery_pass line (a Claude closure reads absent in changed first, then dropped)'),
    Witness('native-r2-diagnostics-ignored', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        (trace.Diagnostics is null ? diagnostics is null : diagnostics is not null && trace.Diagnostics.SequenceEqual(diagnostics)) &&\n',
              '', 1),),
            'DISCOVERY_PASS_DIAGNOSTICS_CHANGE: a pass whose only change is one diagnostic code writes exactly one discovery_pass line, codes only'),
    Witness('native-r2-forgotten-write-removed', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        store.AppendEvent(ForgottenLine(adapterId, address, until));',
              '        _ = ForgottenLine(adapterId, address, until);', 1),),
            'SESSION_FORGOTTEN_ON_LAPSE: a native lease passing without renewal writes session_forgotten with the exact address, native_lease_elapsed and its last leaseUntil'),
    Witness('native-r2-forgotten-every-pass', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        trace.Leases.Remove(address);',
              '        _ = address;', 1),),
            'SESSION_FORGOTTEN_ONCE: later passes write no second session_forgotten line for the same lapse'),
    Witness('native-r2-forgotten-inside-pass-missed', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        foreach (var lapsed in trace.Leases.Where(pair => pair.Key.SessionId == session.Address.SessionId && pair.Value <= Now).ToArray())\n            Forgotten(trace, session.Adapter, lapsed.Key, lapsed.Value);\n',
              '', 1),),
            'SESSION_FORGOTTEN_LAPSE_INSIDE_PASS: a native lease that passes during a slow pass and is renewed in that same pass still writes its line'),
    Witness('native-r2-forgotten-scope-widened', 'tools/AgentBroker.Worker/BrokerRuntime.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('                    Register(session);\n',
              '                    Register(session); trace.Leases.TryAdd(session.Address, session.LeaseUntil);\n', 1),),
            'SESSION_FORGOTTEN_NATIVE_ONLY: a non-native row returned by the same adapter never writes session_forgotten'),
    Witness('native-r2-forgotten-on-replacement', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('            trace.Leases.Remove(replaced);',
              '            _ = replaced;', 1),),
            'SESSION_FORGOTTEN_NOT_ON_REPLACEMENT: a still-live native incarnation replaced by a new one writes no session_forgotten'),
    Witness('native-r2-trace-ignored', 'tools/AgentBroker.Worker/BrokerRuntime.DiscoveryTrace.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('        else foreach (var row in reported) rows[row.SessionId] = (row.Incarnation, row.Outcome);',
              '        else foreach (var session in sessions) rows[session.Address.SessionId] = (session.Address.Incarnation, "renewed");', 1),),
            'DISCOVERY_PASS_CODEX_OUTCOMES: the runtime writes the Codex adapter outcome for each conversation, not only the rows the pass returned'),
    Witness('native-r2-failed-pass-uncoded', 'tools/AgentBroker.Worker/BrokerRuntime.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('                passFailure = "adapter_failed";',
              '                _ = "adapter_failed";', 1),),
            'DISCOVERY_PASS_FAILED: a failed pass writes one discovery_pass line with its failure code and no rows, once while it repeats, and recovery writes one'),
    Witness('native-r2-failed-pass-io-uncoded', 'tools/AgentBroker.Worker/BrokerRuntime.cs', "worker", NATIVE_R2_TRACE_GROUP,
            (('                passFailure = e is AdapterDiscoveryException discoveryFailure ? AdapterDiscoveryDiagnostic.CleanCode(discoveryFailure.Diagnostic.Code)',
              '                _ = e is AdapterDiscoveryException discoveryFailure ? AdapterDiscoveryDiagnostic.CleanCode(discoveryFailure.Diagnostic.Code)', 1),),
            'DISCOVERY_PASS_FAILED: a failed pass writes one discovery_pass line with its failure code and no rows, once while it repeats, and recovery writes one'),
)

NATIVE_R2_STAGE_GROUP = ("--native-stage-events-only",)
NATIVE_R2_STAGE_WITNESSES = (
    Witness('native-r2-stage-append-removed', 'tools/AgentBroker.Worker/BrokerRuntime.NativeStage.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('        store.AppendEvent(line);\n',
              '        _ = line;\n', 1),),
            'NATIVE_STAGE_EVENT_WRITTEN: one settled Codex attempt leaves exactly one native_submission_stage line naming its message, exact recipient, outcome, reason, stage answer_wait, monotonic duration and store time'),
    Witness('native-r2-stage-collapsed', 'tools/AgentBroker.Worker/BrokerRuntime.NativeStage.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('            ["stage"] = NativeStageFamily(adapter, result.Outcome, result.Reason),\n',
              '            ["stage"] = NativeStageFamily(adapter, result.Outcome, "native_uncertain_timeout"),\n', 1),),
            "NATIVE_STAGE_EVENT_NAMES_STAGE: a typed Codex pre-frame deferral reads pre_frame, an ambiguous raised code after the provider's submit marker reads other, and every reason of the static table reads its own family"),
    Witness('native-r2-receipt-attempts-zero', 'tools/AgentBroker.Worker/BrokerRuntime.NativeStage.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('            ["receiptAttempts"] = claim.Receipt.Attempts,\n',
              '            ["receiptAttempts"] = 0,\n', 1),),
            "NATIVE_STAGE_EVENT_RECEIPT_ATTEMPTS: each line carries the claim's public receipt Attempts, 1 for every attempt"),
    Witness('native-r2-ordinal-constant', 'tools/AgentBroker.Worker/BrokerRuntime.NativeStage.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('            ["lifetimeOrdinal"] = observations.CountAttempt(message, claim.AdmissionEpoch),\n',
              '            ["lifetimeOrdinal"] = Math.Min(1, observations.CountAttempt(message, claim.AdmissionEpoch)),\n', 1),),
            'NATIVE_STAGE_EVENT_LIFETIME_ORDINAL: three pre-frame deferrals and the fourth Uncertain of one message carry lifetimeOrdinal 1, 2, 3 and 4, each with receiptAttempts 1'),
    Witness('native-r2-stage-text-included', 'tools/AgentBroker.Worker/BrokerRuntime.NativeStage.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('            ["messageId"] = message.Id.ToString("D"),\n',
              '            ["messageId"] = message.Id.ToString("D"),\n            ["text"] = message.Text,\n', 1),),
            'NATIVE_STAGE_EVENT_NO_TEXT: no events line holds the message text, the sender or any label, and every stage line has its ten keys in order and nothing after them but eventsLost'),
    Witness('native-r2-stage-scope-widened', 'tools/AgentBroker.Worker/BrokerRuntime.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('            if (nativeAdapter is not null) WriteNativeStage(nativeAdapter, claim, result, elapsedMs);\n',
              '            WriteNativeStage(nativeAdapter, claim, result, elapsedMs);\n', 1),),
            "NATIVE_STAGE_EVENT_NATIVE_ONLY: a normal mailbox is never dispatched, and completed attempts through a local non-native adapter and to a paired broker's codex: address write no line"),
    # Stage K7 per DEC 238: this tuple is verbatim from r2-killers-N-r2-2-K7-amendment-DEC236.md, which MANIFEST-addendum-DEC236.txt names with its SHA-256.
    Witness('native-r2-stage-written-before-settlement', 'tools/AgentBroker.Worker/BrokerRuntime.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (("        long elapsedMs = (long)attemptClock.GetElapsedTime(attemptStarted).TotalMilliseconds;\n        // Publication shares selection's gate with successful atomic settlement. A rejected snapshot publishes nothing.\n        void Observe()\n        {\n            if (receipt.Message.Recipient.BrokerId == store.BrokerId)\n                observations.Record(receipt.Message, result, claim.AdmissionEpoch);\n            if (nativeAdapter is not null) WriteNativeStage(nativeAdapter, claim, result, elapsedMs);\n            DeliverySettled?.Invoke(receipt.Message.Id, result);\n        }\n",
              "        long elapsedMs = (long)attemptClock.GetElapsedTime(attemptStarted).TotalMilliseconds;\n        if (nativeAdapter is not null) WriteNativeStage(nativeAdapter, claim, result, elapsedMs);\n        // Publication shares selection's gate with successful atomic settlement. A rejected snapshot publishes nothing.\n        void Observe()\n        {\n            if (receipt.Message.Recipient.BrokerId == store.BrokerId)\n                observations.Record(receipt.Message, result, claim.AdmissionEpoch);\n            DeliverySettled?.Invoke(receipt.Message.Id, result);\n        }\n", 1),),
            'NATIVE_STAGE_EVENT_REJECTED_NO_LINE: an attempt whose settlement is rejected, the recipient having acknowledged the message meanwhile, writes no line'),
    Witness('native-r2-ordinal-never-resets', 'tools/AgentBroker.Worker/DeliveryObservations.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('            int count = attempts.TryGetValue(message.Id, out var seen) && seen.Epoch == epoch && seen.Admission == admission ? seen.Count + 1 : 1;\n',
              '            int count = attempts.TryGetValue(message.Id, out var seen) ? seen.Count + 1 : 1;\n', 1),),
            'NATIVE_STAGE_ORDINAL_RESETS: the ordinal restarts at 1 for a new admission, a new lifetime and another recipient incarnation of the same message ID'),
    Witness('native-r2-ordinal-unbounded', 'tools/AgentBroker.Worker/DeliveryObservations.cs', "worker", NATIVE_R2_STAGE_GROUP,
            (('            if (!attempts.ContainsKey(message.Id) && attempts.Count >= MaximumMessages)\n                attempts.Remove(attempts.MinBy(pair => pair.Value.Sequence).Key);\n',
              '', 1),),
            'NATIVE_STAGE_ORDINAL_BOUNDED: at capacity the least recently counted entry is evicted, so the map stays at the bound, an evicted lifetime revisited restarts at 1 and a retained one continues'),
)

NATIVE_R2_ADVISORY_GROUP = ("--advisory-kinds-only",)
NATIVE_R2_ADVISORY_WITNESSES = (
    Witness('advisory-third-kind-emitted', 'tools/AgentBroker.Worker/BrokerRecoveryGuidance.cs', "worker", NATIVE_R2_ADVISORY_GROUP,
            (('            Text = JsonSerializer.Serialize(new { kind = "agentbroker.recovery_guidance", guidance }, McpJsonUtilities.DefaultOptions)\n        }];',
              '            Text = JsonSerializer.Serialize(new { kind = "agentbroker.recovery_guidance", guidance }, McpJsonUtilities.DefaultOptions)\n        }, new TextContentBlock { Text = JsonSerializer.Serialize(new { kind = "agentbroker.extra" }, McpJsonUtilities.DefaultOptions) }];', 1),),
            "ADVISORY_KINDS_EXACT_SET: the advisory kinds in this run's actual worker tool results are exactly agentbroker.pending_messages and agentbroker.recovery_guidance"),
)

NATIVE_R2_OUTAGE_GROUP = ("--stdio-bridge-restart-only",)
NATIVE_R2_OUTAGE_WITNESSES = (
    Witness('native-r2-stdio-bridge-connection-cached', 'tools/AgentBroker.Worker/McpStdioBridge.cs', "worker", NATIVE_R2_OUTAGE_GROUP,
            (('        string protocolVersion = "2025-11-25";\n',
              '        string protocolVersion = "2025-11-25";\n        LocalConnection? cachedConnection = null;\n', 1),('                    LocalConnection connection = await GetConnectionAsync(directory, token, initializing);\n',
              '                    LocalConnection connection = cachedConnection ??= await GetConnectionAsync(directory, token, initializing);\n', 1),),
            'STDIO_BRIDGE_RECOVERS_AFTER_WORKER_RESTART: the same running bridge relays the next request to the restarted worker through its new connection and token'),
    Witness('native-r2-stdio-bridge-exits-on-error', 'tools/AgentBroker.Worker/McpStdioBridge.cs', "worker", NATIVE_R2_OUTAGE_GROUP,
            (('                    try { await WriteJsonAsync(error, lifetime.Token); }\n',
              '                    try { await WriteJsonAsync(error, lifetime.Token); lifetime.Cancel(); }\n', 1),),
            'STDIO_BRIDGE_STAYS_ALIVE_DURING_OUTAGE: with the worker stopped, a request gets its id-matched -32001 answer and the bridge keeps running'),
)

WITNESSES = (
    Witness("held-deadline-receipt-race", STORE, "core", ("--hygiene-only",),
            (("""            if (previous.Status == MessageStatus.Held && previous.Message.ExpiresAt <= decidedAt)
            {
                // Use the same expiry, retention and sender-notice path as a receipt read.
                Commit(state with { Messages = Expire(messages) });
                Fail(Stored(messageId, null, out _) is null ? "recipient_mismatch" : "receipt_final");
            }
""", "", 1),),
            "HELD_DEADLINE_RECEIPT_ORDER: a timely Held expires at its deadline whether the recipient acknowledges or the sender reads first"),
    Witness("hygiene-late-held-allowed", STORE, "core", ("--hygiene-only",), ((X1_GUARD, "", 1),),
            "LATE_HELD_REFUSED: a local Held after the deadline is refused message_expired and the record stays Uncertain"),
    Witness("hygiene-late-held-widened", STORE, "core", ("--hygiene-only",),
            (("if (outcome == MessageStatus.Held && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)",
              "if (authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)", 1),),
            "LATE_HELD_THEN_DELIVERED: after the refused Held, the recipient's own Delivered still settles the record"),
    Witness("hygiene-late-held-paired", STORE, "core", ("--hygiene-only",),
            (("if (outcome == MessageStatus.Held && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)",
              "if (outcome == MessageStatus.Held && previous.Message.ExpiresAt <= decidedAt)", 1),),
            "LATE_HELD_PAIRED_UNCHANGED: a paired broker's late Held is not refused by the local-only rule"),
    Witness("hygiene-held-exact-deadline", STORE, "core", ("--hygiene-only",),
            (("if (outcome == MessageStatus.Held && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)",
              "if (outcome == MessageStatus.Held && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt < decidedAt)", 1),),
            "LATE_HELD_EXACT_DEADLINE: a local Held exactly at ExpiresAt is refused and remains Uncertain"),
    Witness("hygiene-late-refused-preserved", STORE, "core", ("--hygiene-only",),
            (("if (outcome == MessageStatus.Held && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)",
              "if ((outcome is MessageStatus.Held or MessageStatus.Refused) && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)", 1),),
            "LATE_REFUSED_ACCEPTED: a late local Refused still settles an Uncertain record"),
    Witness("hygiene-peer-refusal-blames-local", STORE, "core", ("--peer-receipt-only",), ((X2_BRANCH, "", 1),),
            "PEER_REFUSAL_ATTRIBUTED: a paired broker's refusal reason is attributed to that broker, not this one"),
    Witness("hygiene-peer-refusal-unconditional", STORE, "core", ("--peer-receipt-only",),
            (("            : m.Recipient.BrokerId != state.BrokerId\n", "            : m.Recipient.BrokerId != Guid.Empty\n", 1),),
            "LOCAL_REFUSAL_ATTRIBUTED: a local refusal still reads as refused by this broker"),
    Witness("hygiene-text-limit-chars-both", STORE, "core", ("--hygiene-only",),
            (("Encoding.UTF8.GetByteCount(m.Text) > limits.MaximumTextBytes", "m.Text.Length > limits.MaximumTextBytes", 1),),
            "TEXT_LIMIT_UTF8_OVER: a 16,386-byte text of the same character count is refused invalid_message"),
    Witness("hygiene-text-limit-chars-load", STORE, "core", ("--hygiene-only",),
            (("if (!ValidMessageShape(receipt.Message) ||",
              "if (!ValidMessageShape(receipt.Message is { Text: { } text } ? receipt.Message with { Text = new string('x', text.Length) } : receipt.Message) ||", 1),),
            "TEXT_LIMIT_LOAD_OVER: durable state with a 16,386-byte text of the same character count is refused on open"),
    Witness("hygiene-card-wait-reverted", CARD, "worker", ("--instructions-only",),
            (('One message/reply wait per inbox plus one wait_for_receipt. ', 'one wait per inbox. ', 1),),
            "CARD_WAIT_CLASSES: the card says message and reply waits share one slot and a receipt wait runs beside it"),
    Witness("hygiene-card-notice-reverted", CARD, "worker", ("--instructions-only",),
            (('agentbroker:notices: Expired/Refused or historical Uncertain; check current receipt, acknowledge, never auto-resend.', 'agentbroker:notices: Expired/Refused; check current receipt, acknowledge, never auto-resend.', 1),),
            "CARD_NOTICE_UNCERTAIN: the card names Uncertain notices and says to acknowledge without resending"),
    Witness("hygiene-guidance-wait-reverted", GUIDANCE, "worker", ("--recovery-guidance-only",),
            ((" wait_for_messages and wait_for_reply share one wait per session; wait_for_receipt has its own and may run beside them. Do not start a second wait of the same kind.",
              " Do not start another blocking wait for the same session.", 1),),
            "RECOVERY_GUIDANCE_WAIT_CLASSES: wait refusals explain the shared message/reply wait and the separate receipt wait"),
    Witness("hygiene-guidance-hint-missing", GUIDANCE, "worker", ("--recovery-guidance-only",),
            (('"native_session_unverified" => new(code, "list_sessions",', '"native_session_unverified_mutant" => new(code, "list_sessions",', 1),),
            "RECOVERY_GUIDANCE_HINT_CODES: every declaration and title refusal names list_sessions without promising that waiting helps"),
    Witness("hygiene-notice-reply-unguarded", TOOLS, "worker", ("--first-contact-only",),
            (('        if (parent.Sender.SessionId == BrokerStore.NoticeSessionId) throw ToolFailure("notice_reply_refused");\n', "", 1),),
            "NOTICE_REPLY_REFUSED: replying to a delivery notice is refused as notice_reply_refused, not reply_budget_exhausted"),
    Witness("hygiene-receipt-uncertain-unanswered", TOOLS, "worker", ("--receipt-wait-only",),
            (("status is not (MessageStatus.Accepted or MessageStatus.Submitting or MessageStatus.Submitted);",
              "status is not (MessageStatus.Accepted or MessageStatus.Submitting or MessageStatus.Submitted or MessageStatus.Uncertain);", 1),),
            "RECEIPT_WAIT_UNCERTAIN_AT_ONCE: an Uncertain receipt is an answer and ends the wait at once"),
    Witness("hygiene-receipt-held-unanswered", TOOLS, "worker", ("--receipt-wait-only",),
            (("status is not (MessageStatus.Accepted or MessageStatus.Submitting or MessageStatus.Submitted);",
              "status is not (MessageStatus.Accepted or MessageStatus.Submitting or MessageStatus.Submitted or MessageStatus.Held);", 1),),
            "RECEIPT_WAIT_HELD_AT_ONCE: a Held receipt is an answer and ends the wait at once"),
    Witness("hygiene-submitted-never-ages", STORE, "worker", ("--receipt-wait-only",),
            ((": r.Status == MessageStatus.Submitted && r.Message.ExpiresAt <= now",
              ": r.Status == MessageStatus.Submitted && r.Message.ExpiresAt <= now.AddYears(-1000)", 1),),
            "RECEIPT_WAIT_SUBMITTED_AGES_UNCERTAIN: a Submitted message's deadline ends the wait with Uncertain, receipt_unconfirmed"),
) + (
    Witness("timing-observation-disabled", TIMINGS, "core", ("--commit-timing-only",),
            (("        Volatile.Write(ref commitStartTimestamp, Stopwatch.GetTimestamp());",
              "        _ = Stopwatch.GetTimestamp();", 1),),
            "COMMIT_TIMING_COMPLETED: an ordinary commit is counted once and leaves nothing in flight"),
    Witness("timing-observer-takes-gate", TIMINGS, "core", ("--commit-timing-only",),
            (("        long start = Volatile.Read(ref commitStartTimestamp);",
              "        lock (gate) { }\n        long start = Volatile.Read(ref commitStartTimestamp);", 1),),
            "COMMIT_TIMING_OBSERVER_UNBLOCKED: reading commit timing never waits on the gate the diagnosed commit holds"),
    Witness("timing-in-flight-hidden", TIMINGS, "core", ("--commit-timing-only",),
            (("inFlight ? CommitStages[stage] : null", "(string?)null", 1),),
            "COMMIT_TIMING_IN_FLIGHT: a held commit is reported in flight with its stage, start and elapsed time"),
    Witness("timing-start-not-reported", TIMINGS, "core", ("--commit-timing-only",),
            (("inFlight ? new DateTimeOffset(startUtc, TimeSpan.Zero) : null", "(DateTimeOffset?)null", 1),),
            "COMMIT_TIMING_IN_FLIGHT: a held commit is reported in flight with its stage, start and elapsed time"),
    Witness("timing-failed-counted-completed", TIMINGS, "core", ("--commit-timing-only",),
            (("        if (succeeded) Interlocked.Increment(ref commitsCompleted);", "        Interlocked.Increment(ref commitsCompleted);", 1),
             ("        else Interlocked.Increment(ref commitsFailed);", "        if (!succeeded) Interlocked.Increment(ref commitsFailed);", 1)),
            "COMMIT_TIMING_FAILED: a failed commit counts as failed, not completed, clears its in-flight entry and surfaces its original failure"),
    Witness("timing-end-skipped-on-failure", TIMINGS, "core", ("--commit-timing-only",),
            (("        finally { EndCommitTiming(succeeded); }", "        finally { if (succeeded) EndCommitTiming(succeeded); }", 1),),
            "COMMIT_TIMING_FAILED: a failed commit counts as failed, not completed, clears its in-flight entry and surfaces its original failure"),
    Witness("timing-slow-not-counted", TIMINGS, "core", ("--commit-timing-only",),
            (("        if (ticks >= SlowCommit.Ticks)", "        if (ticks >= SlowCommit.Ticks * 100)", 1),),
            "COMMIT_TIMING_SLOW_BASELINE: an already-slow ordinary commit is counted completed and slow, so no check needs a quiet disk"),
    Witness("timing-stage-unmarked", STORE, "core", ("--commit-timing-only",),
            (("            BeginCommitStage(SnapshotReplaceStage);\n", "", 1),),
            "COMMIT_TIMING_WITNESS_STAGE_REACHED: the controlled commit reaches its snapshot-replace stage marker"),
) + (
    Witness("n4-stop-link-removed", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-stop-core-only",),
            (("CancellationTokenSource.CreateLinkedTokenSource(token, WaitStopping);", "CancellationTokenSource.CreateLinkedTokenSource(token);", 1),),
            "DIRECTORY_STOP_RETURNS_PROMPTLY: stopping ends the peer budget at once and the listing returns its local rows"),
    Witness("n4-stop-link-removed-host", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--directory-host-stop-only",),
            (("CancellationTokenSource.CreateLinkedTokenSource(token, WaitStopping);", "CancellationTokenSource.CreateLinkedTokenSource(token);", 1),),
            "DIRECTORY_HOST_STOP_BEFORE_DRAIN: the actual lifetime exits within three seconds and the blocked list_sessions returns its local rows"),
) + (
    Witness('reply-http-store-clock-omitted', 'tools/AgentBroker.Worker/WorkerApplication.cs', 'worker', ('--reply-only',),
            (('new BrokerLimits(DefaultMessageLifetimeMinutes: options.DefaultMessageLifetimeMinutes), clock);', 'new BrokerLimits(DefaultMessageLifetimeMinutes: options.DefaultMessageLifetimeMinutes), TimeProvider.System);', 1),), 'REPLY_HTTP_STORE_CLOCK: the store admits leases from the same controlled clock as its runtime'),
    Witness('reply-http-runtime-clock-omitted', 'tools/AgentBroker.Worker/WorkerApplication.cs', 'worker', ('--reply-only',),
            (('new BrokerRuntime(store, federation, nativeAdapters, new SessionPreferences(options.DataDirectory), clock);', 'new BrokerRuntime(store, federation, nativeAdapters, new SessionPreferences(options.DataDirectory), TimeProvider.System);', 1),), 'REPLY_HTTP_RUNTIME_CLOCK: the HTTP fixture runtime uses the controlled clock before any registration'),
    Witness('reply-http-explicit-late-boundary-omitted', 'tests/AgentBroker.Worker.Tests/ReplyToolChecks.cs', 'worker', ('--reply-only',),
            (('        clock.Advance(TimeSpan.FromSeconds(2));', '        // Negative control: the parent deadline has not passed.', 1),), "REPLY_HTTP_AFTER_DEADLINE: the actual HTTP late reply runs only after its delivered parent's original deadline"),
) + (
    # 1.10.1 (post-push audit of e398eba2): restore the 1.10.0 order, rebuilding owed notices AFTER the constructor's
    # recovery commit. A source recovered past its retention is then dropped twice in one store opening.
    Witness("store-owed-rebuilt-after-recovery", STORE, "core", ("--uncertain-notices-only",),
            (("            owed = RebuildOwed();\n            if (!existed || upgraded", "            if (!existed || upgraded", 1),
             ("            (inboxSequences, inboxHighWater) = PrepareInboxSequences(state.Messages);\n",
              "            (inboxSequences, inboxHighWater) = PrepareInboxSequences(state.Messages);\n            owed = RebuildOwed();\n", 1)),
            "UNCERTAIN_NOTICE_REOPEN_PAST_RETENTION: a source recovered after its retention ended drops its advisory once, not again on the next pass"),
    # 1.10.1 item 5 (post-push audit of e398eba2): recovery guidance for both message_expired causes and the retained-notice
    # ID reservation, the per-tool description copies that tools/list serves, and the late-Accepted branch the guidance cites.
    Witness("guidance-expired-unmapped", "tools/AgentBroker.Worker/BrokerRecoveryGuidance.cs", "worker", ("--recovery-guidance-only",),
            (('"message_expired" => new(code, "get_message_receipt",', '"message_expired_unmapped" => new(code, "get_message_receipt",', 1),),
            "RECOVERY_GUIDANCE_MESSAGE_EXPIRED: a late acknowledgement is told how to read its receipt for both causes"),
    Witness("guidance-reservation-unexplained", "tools/AgentBroker.Worker/BrokerRecoveryGuidance.cs", "worker", ("--recovery-guidance-only",),
            (("A missing receipt neither frees the ID nor explains the collision: the ID can remain reserved, for example by a retained delivery notice about its earlier message, or it may already have been released. ", "", 1),),
            "RECOVERY_GUIDANCE_ID_RESERVED: an ID reserved by a retained notice is explained, and a fresh ID is only for deliberately new work"),
    Witness("description-receipt-wait-reverted", TOOLS, "worker", ("--instructions-only",),
            (("This uses the sender's one receipt wait (wait_in_progress), which may run beside its incoming wait, and renews it.",
              "This uses the sender's one active wait (wait_in_progress) and renews it.", 1),),
            "TOOL_DESCRIPTION_WAIT_CLASSES: tools/list describes the shared incoming wait and the separate receipt wait"),
    Witness("description-reservation-delayed", TOOLS, "worker", ("--instructions-only",),
            (("its ID stays reserved while the terminal notice about it is retained (message_id_collision); choose a fresh ID only for deliberately new work.",
              "its ID also remains reserved while its delayed terminal notice is retained (message_id_collision); choose a fresh ID for new work.", 1),),
            "TOOL_DESCRIPTION_ID_RESERVATION: send states the general rule that a retained terminal notice reserves its source ID"),
    Witness("store-late-accepted-allowed", STORE, "core", ("--hygiene-only",),
            (('            if (previous.Status == MessageStatus.Accepted && previous.Message.ExpiresAt <= decidedAt) Fail("message_expired");', "            _ = previous;", 1),),
            "LATE_ACCEPTED_EXPIRED: a never-submitted message past its deadline refuses Delivered as message_expired and reads Expired"),
) + LOCAL_OUTPUT_WITNESSES + REPLY_RECEIPT_WITNESSES + CARD_1105_WITNESSES + BUSY_MAIL_1105_WITNESSES + RUNTIME_REPLY_1105_WITNESSES + WAITING_MAIL_R4_CORE_WITNESSES + D2_R2_CORE_WITNESSES + D2_R3_WITNESSES + A8_WAITING_DIRECTORY_WITNESSES + A10_DIRECTORY_SCOPE_WITNESSES + A7_WAITING_READ_WITNESSES + A7_BENCHMARK_WAITING_WITNESSES + D2_R2_WORKER_DIAGNOSTIC_WITNESSES + WAITING_MAIL_R4_WORKER_WITNESSES + NONIO_CR4_4_WITNESSES + F18_V3_PROSPECTIVE_WITNESSES + L2_PEER_DIRECTORY_WITNESSES + (
    # Compiled inbox watcher: actual48 FIRED at 88887E0E; focused healthy97 at A8ADD4AF.
    Witness('watch-budget-required', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('Required("--max-seconds")', 'values.GetValueOrDefault("--max-seconds", "7200")', 1),), 'WATCH_BUDGET_REQUIRED: no implicit short deadline or unbounded watch is selected'),
    Witness('watch-budget-positive', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('parsed > 0 && parsed <= maximum', 'parsed >= 0 && parsed <= maximum', 1),), 'WATCH_BUDGET_INPUT: only a positive caller-selected duration up to one year is accepted'),
    Witness('watch-budget-upper', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('MaximumSeconds = 31_536_000;', 'MaximumSeconds = 31_536_001;', 1),), 'WATCH_BUDGET_INPUT: only a positive caller-selected duration up to one year is accepted'),
    Witness('watch-budget-unsigned', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('NumberStyles.None', 'NumberStyles.Integer', 1),), 'WATCH_BUDGET_INPUT: only a positive caller-selected duration up to one year is accepted'),
    Witness('watch-canonical-address', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('parsed.ToString("D") == value;', 'parsed.ToString("D") == value.Trim();', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-unknown-argument', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('"--parent-pid" or "--parent-start")', '"--parent-pid" or "--parent-start" or "--unknown")', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-duplicate-argument', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('!values.TryAdd(args[index], args[++index])', '(values.TryAdd(args[index], args[++index]) && false)', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-nonzero-address', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('parsed != Guid.Empty && parsed.ToString("D") == value', 'parsed.ToString("D") == value', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-claude-only', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('!session.StartsWith("claude:", StringComparison.Ordinal) || !CanonicalGuid(session[7..])', '!(session.StartsWith("claude:", StringComparison.Ordinal) || session.StartsWith("codex:", StringComparison.Ordinal)) || !CanonicalGuid(session[(session.StartsWith("codex:", StringComparison.Ordinal) ? 6 : 7)..])', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-seen-bound', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('ids.Length > 64', 'ids.Length > 65', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-parent-required', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('hasPid != hasStart || hasPid == unbound', 'hasPid != hasStart', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-tool-readonly', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('call("read_inbox_page",', 'call("wait_for_messages",', 1),), 'WATCH_READ_ONLY_EXACT: only read_inbox_page receives the original exact address and fixed page limit'),
    Witness('watch-fixed-page-size', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('PageLimit = 16,', 'PageLimit = 17,', 1),), 'WATCH_READ_ONLY_EXACT: only read_inbox_page receives the original exact address and fixed page limit'),
    Witness('watch-exact-address', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('new { session = options.Session, limit = PageLimit, cursor }', 'new { session = options.Session with { Incarnation = Guid.Empty }, limit = PageLimit, cursor }', 1),), 'WATCH_READ_ONLY_EXACT: only read_inbox_page receives the original exact address and fixed page limit'),
    Witness('watch-baseline-unseen', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (scan.Ids.Count > 0) return new(0, "mail", phase, scan.Ids, scan.Pending);', 'if (phase != "baseline" && scan.Ids.Count > 0) return new(0, "mail", phase, scan.Ids, scan.Pending);', 1),), 'WATCH_ACTIONABLE_PENDING: an unseen baseline entry alerts in every pending state, including Submitted and Uncertain'),
    Witness('watch-submitted-actionable', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('"Accepted" or "Submitting" or "Submitted" or "Uncertain"', '"Accepted" or "Submitting" or "Uncertain"', 1),), 'WATCH_ACTIONABLE_PENDING: an unseen baseline entry alerts in every pending state, including Submitted and Uncertain'),
    Witness('watch-uncertain-actionable', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('"Accepted" or "Submitting" or "Submitted" or "Uncertain"', '"Accepted" or "Submitting" or "Submitted"', 1),), 'WATCH_ACTIONABLE_PENDING: an unseen baseline entry alerts in every pending state, including Submitted and Uncertain'),
    Witness('watch-all-pages', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (!page.More) return new(true, null, null, ids, page.Pending, page.Cursor);', 'if (ids.Count > 0 || !page.More) return new(true, null, null, ids, page.Pending, page.Cursor);', 1),), 'WATCH_FULL_SCAN_DEDUP: every page validates before mail and duplicate IDs count once'),
    Witness('watch-dedup-ids', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (unique.Add(entry.Id) && !options.SeenIds.Contains(entry.Id)) ids.Add(entry.Id);', 'if ((unique.Add(entry.Id) || true) && !options.SeenIds.Contains(entry.Id)) ids.Add(entry.Id);', 1),), 'WATCH_FULL_SCAN_DEDUP: every page validates before mail and duplicate IDs count once'),
    Witness('watch-seen-ids', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('!options.SeenIds.Contains(entry.Id)', 'options.SeenIds.Count >= 0', 1),), 'WATCH_FIRST_WATERMARK: caller-seen baseline IDs do not alert and later successful polls never advance the first cursor'),
    Witness('watch-first-watermark', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (phase == "baseline") { baseCursor = scan.FinalCursor; phase = "arrival"; }', 'if (phase == "baseline") { baseCursor = scan.FinalCursor; phase = "arrival"; } else { baseCursor = scan.FinalCursor; }', 1),), 'WATCH_FIRST_WATERMARK: caller-seen baseline IDs do not alert and later successful polls never advance the first cursor'),
    Witness('watch-failed-no-advance', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('Scan scan = await ScanAsync(options, baseCursor, call, clock, stopping, Remaining, StopReason);', 'Scan scan = await ScanAsync(options, baseCursor, call, clock, stopping, Remaining, StopReason);\n            if (!scan.Ok) baseCursor = scan.FinalCursor;', 1),), 'WATCH_PARTIAL_NO_ADVANCE: an incomplete scan reports no mail and retries the original caller cursor'),
    Witness('watch-cursor-reset', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('"inbox_cursor_reset_required" => "cursor_reset"', '"inbox_cursor_reset_required" => "tool_error"', 1),), 'WATCH_TERMINAL_TOOL_ERRORS: cursor reset never rebases and fixed error reasons never echo peer text'),
    Witness('watch-failure-budget', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('FailureBudget = 4;', 'FailureBudget = 3;', 1),), 'WATCH_FAILURE_BUDGET: local refusal and transport failures are counted, never treated as empty mail'),
    Witness('watch-validated-reset', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('failures = 0; last = null; unreported.Clear();', '_ = failures; last = null; unreported.Clear();', 1),), 'WATCH_VALIDATED_RESET: only a fully validated scan resets the consecutive failure budget'),
    Witness('watch-entry-bound', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('entries.GetArrayLength() > PageLimit ||', 'entries.GetArrayLength() > int.MaxValue ||', 1),), 'WATCH_ENTRY_SHAPE: oversized, nonforward, noncanonical or nonpending entries invalidate the complete scan'),
    Witness('watch-pending-count', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('count < entries.GetArrayLength()', 'count < 0', 1),), 'WATCH_PENDING_COUNT: pendingCount cannot be lower than the page entries'),
    Witness('watch-hasmore-full', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('more.GetBoolean() && entries.GetArrayLength() != PageLimit ||', 'false ||', 1),), 'WATCH_HASMORE_FULL: a short hasMore page is rejected even when its cursor progresses to valid mail'),
    Witness('watch-sequence-order', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('entry.Sequence <= previous', 'entry.Sequence < previous', 1),), 'WATCH_ENTRY_SHAPE: oversized, nonforward, noncanonical or nonpending entries invalidate the complete scan'),
    Witness('watch-cursor-progress', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (page.More && page.Cursor == cursor)', 'if (page.More && page.Cursor == cursor && false)', 1),), 'WATCH_CURSOR_PROGRESS: a full continuation page must change its cursor'),
    Witness('watch-unique-fields', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (found) return false; found = true;', 'if (found) { } found = true;', 1),), 'WATCH_UNAMBIGUOUS_FIELDS: duplicate protocol properties are not silently collapsed'),
    Witness('watch-page-budget', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('PageBudget = 64,', 'PageBudget = 65,', 1),), 'WATCH_PAGE_BUDGET: a broken continuation chain stops after64 pages per failed scan'),
    Witness('watch-unreported-partial', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (!scan.Ok) unreported.UnionWith(scan.Ids);', 'if (scan.Ok) unreported.UnionWith(scan.Ids);', 1),), 'WATCH_UNREPORTED: IDs from a partial scan are counted on terminal output but never reported as fully validated mail'),
    Witness('watch-unreported-clear', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('last = null; unreported.Clear();', 'last = null; _ = unreported.Count;', 1),), 'WATCH_UNREPORTED_CLEARED: a complete valid scan clears prior partial evidence'),
    Witness('watch-monotonic-budget', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('long began = clock.GetTimestamp();\n        TimeSpan maximum = TimeSpan.FromSeconds(options.MaxSeconds);\n        TimeSpan Remaining() => maximum - clock.GetElapsedTime(began);', 'DateTimeOffset began = clock.GetUtcNow();\n        TimeSpan maximum = TimeSpan.FromSeconds(options.MaxSeconds);\n        TimeSpan Remaining() => maximum - (clock.GetUtcNow() - began);', 1),), 'WATCH_CALLER_MONOTONIC_DEADLINE: caller lifetime caps in-flight cancellation at its monotonic budget despite a backward UTC jump'),
    Witness('watch-call-budget', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('TimeSpan budget = remaining() < TimeSpan.FromSeconds(40) ? remaining() : TimeSpan.FromSeconds(40);', 'TimeSpan budget = TimeSpan.FromSeconds(40);', 1),), 'WATCH_CALLER_MONOTONIC_DEADLINE: caller lifetime caps in-flight cancellation at its monotonic budget despite a backward UTC jump'),
    Witness('watch-sleep-budget', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('TimeSpan delay = remainingToSleep < TimeSpan.FromSeconds(options.IntervalSeconds) ? remainingToSleep : TimeSpan.FromSeconds(options.IntervalSeconds);', 'TimeSpan delay = TimeSpan.FromSeconds(options.IntervalSeconds);', 1),), 'WATCH_SLEEP_BUDGET: a300-second interval cannot overrun the remaining explicit lifetime'),
    Witness('watch-parent-filetime', 'tools/AgentBroker.Worker/WorkerLifetime.cs', 'worker', ('--inbox-watch-only',), (('parent.StartTime.ToUniversalTime().ToFileTimeUtc() == parentCreationFileTime', 'parent.StartTime.ToUniversalTime().ToFileTimeUtc() >= 0', 1),), "WATCH_PARENT_FILETIME: parent-start uses the worker's creation FILETIME, never UTC DateTime ticks"),
    Witness('watch-parent-sleep-interrupt', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('monitor = MonitorParentAsync(parent, stopped, monitorStop.Token);', 'monitor = Task.CompletedTask;', 1),), 'WATCH_PARENT_EXIT_INTERRUPTS: the exact owned parent exiting interrupts a300-second sleep promptly'),
    Witness('watch-parent-call-cancel', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('CancellationTokenSource.CreateLinkedTokenSource(stopping, deadline.Token)', 'CancellationTokenSource.CreateLinkedTokenSource(deadline.Token)', 1),), 'WATCH_PARENT_CANCELS_BLOCKED_CALL: exact parent exit cancels the authenticated HTTP read and settles the watcher without abandoning its task'),
    Witness('watch-arm-exclusivity', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('FileShare.None, 1, FileOptions.DeleteOnClose', 'FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose', 1),), 'WATCH_PRODUCT_ONE_ARM: an actual product arm excludes a second product engine before it polls and survives the rival attempt'),
    Witness('watch-arm-delete-on-close', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('FileShare.None, 1, FileOptions.DeleteOnClose', 'FileShare.None, 1, FileOptions.None', 1),), 'WATCH_PARENT_CLEANUP_METADATA: every retained armed outcome reports its exact parent mode and successful owned-lock cleanup'),
    Witness('watch-arm-plain', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('&& PlainChain(options.ArmRoot)', '&& true', 1),), 'WATCH_ARM_PLAIN: a linked arm root is refused before any poll or lock write through it'),
    Witness('watch-arm-tuple', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('options.Session.Incarnation.ToString("D")))).ToLowerInvariant();', 'Guid.Empty.ToString("D")))).ToLowerInvariant();', 1),), 'WATCH_ARM_KEY_DOMAIN: data, broker, session and incarnation separate arm ownership while Windows path case is normalized'),
    Witness('watch-output-failure', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('catch (Exception) { return 26; }', 'catch (Exception) { return outcome.ExitCode; }', 1),), 'WATCH_OUTPUT_FAILURE_WRITE: an unwritten mail line returns nonzero without exposing the exception'),
    Witness('watch-output-ids-bound', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('outcome.Ids?.Take(PageLimit).ToArray()', 'outcome.Ids?.ToArray()', 1),), 'WATCH_OUTPUT_BOUND: metadata lists at most16 IDs while retaining the full unseen count'),
    Witness('watch-program-dispatch', 'tools/AgentBroker.Worker/Program.cs', 'worker', ('--inbox-watch-only',), (('if (args.Length > 0 && args[0] == InboxWatchClient.Command)', 'if (args.Length < 0 && args[0] == InboxWatchClient.Command)', 1),), 'WATCH_COMMAND_DISPATCH: the actual compiled command refuses invalid arming with one JSON line and never starts a worker'),
    Witness('watch-command-cwd', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('Directory.SetCurrentDirectory(options.ArmRoot);', 'Directory.SetCurrentDirectory(previousDirectory);', 1),), "WATCH_RELEASES_LAUNCH_DIRECTORY: the armed compiled watcher does not pin its caller's working directory"),
    # Final watcher review: new recipes pending this correction cohort; exact M4 post-dispose existence omission remains unexercised.
    Witness('watch-guid-lowercase-omitted', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('parsed.ToString("D") == value', 'string.Equals(parsed.ToString("D"), value, StringComparison.OrdinalIgnoreCase)', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-path-canonical-roundtrip-omitted', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), ((' && Path.GetFullPath(value) == value', '', 1),), 'WATCH_INVALID_ARGUMENTS: malformed, ambiguous, noncanonical or unsupported arming input is refused'),
    Witness('watch-arm-ancestor-walk-truncated', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('current = Path.GetDirectoryName(current)', 'current = null', 1),), 'WATCH_ARM_ANCESTOR_PLAIN: a junction above the arm root is refused before polling or writing through it'),
    Witness('watch-lock-in-data-directory', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('Path.Combine(options.ArmRoot, ArmKey(options) + ".lock")', 'Path.Combine(options.DataDirectory, ArmKey(options) + ".lock")', 1),), "WATCH_ONE_ARM: a competing arm neither polls nor deletes the owner's exclusive lock"),
    Witness('watch-parent-field-wrong', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('at = clock.GetUtcNow(), parent, cleanup', 'at = clock.GetUtcNow(), parent = "unexpected", cleanup', 1),), 'WATCH_PARENT_CLEANUP_METADATA: every retained armed outcome reports its exact parent mode and successful owned-lock cleanup'),
    Witness('watch-cleanup-field-wrong', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('at = clock.GetUtcNow(), parent, cleanup', 'at = clock.GetUtcNow(), parent, cleanup = "failed"', 1),), 'WATCH_PARENT_CLEANUP_METADATA: every retained armed outcome reports its exact parent mode and successful owned-lock cleanup'),
    Witness('watch-output-write-retried', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('catch (Exception) { return 26; }', 'catch (Exception) { try { await output.WriteAsync(bytes); } catch (Exception) { } return 26; }', 1),), 'WATCH_OUTPUT_SINGLE_WRITE: a failed first write is not retried even when the next write would succeed'),
    Witness('watch-duration-ceiling-48-hours', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('MaximumSeconds = 31_536_000;', 'MaximumSeconds = 172_800;', 1),), 'WATCH_LONG_EXPLICIT_BUDGET: explicit multi-day and one-year durations are supported without a 48-hour limit'),
    Witness('watch-command-duration-overridden', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('try { options = Options.Parse(args); }', 'try { options = Options.Parse(args) with { MaxSeconds = 100 }; }', 1),), 'WATCH_COMMAND_LIFETIME: the actual authenticated command ends at its explicit short budget without touching mailbox state'),
    Witness('watch-parent-apphost-as-muxer', 'tests/AgentBroker.Worker.Tests/InboxWatchChecks.cs', 'worker', ('--inbox-watch-only',), (('            "WATCH_PARENT_EXIT_INTERRUPTS: the exact owned parent exiting interrupts a300-second sleep promptly";\n        var info = new ProcessStartInfo("dotnet")', '            "WATCH_PARENT_EXIT_INTERRUPTS: the exact owned parent exiting interrupts a300-second sleep promptly";\n        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "AgentBroker.Worker.Tests.exe"))', 1),), 'WATCH_PARENT_EXIT_INTERRUPTS: the exact owned parent exiting interrupts a300-second sleep promptly'),
    Witness('watch-parent-ready-marker-wrong', 'tests/AgentBroker.Worker.Tests/Program.cs', 'worker', ('--inbox-watch-only',), (('Console.WriteLine("INBOX_WATCH_PARENT_READY");', 'Console.WriteLine("INBOX_WATCH_PARENT_NOT_READY");', 1),), 'WATCH_PARENT_EXIT_INTERRUPTS: the exact owned parent exiting interrupts a300-second sleep promptly'),

    Witness('watch-cleanup-exists-omitted', 'tools/AgentBroker.Worker/InboxWatchClient.cs', 'worker', ('--inbox-watch-only',), (('if (File.Exists(lockPath)) cleanup = "failed";', '', 1),), 'WATCH_CLEANUP_DELETE_PENDING: a visible delete-pending lock reports cleanup failed without changing the mail exit code'),

) + ATTACHMENT_WITNESSES + ATTACHMENT_R2_WITNESSES + ATTACHMENT_R2B_WITNESSES + ATTACHMENT_R5_WITNESSES + ATTACHMENT_R6_WITNESSES + ATTACHMENT_R7_WITNESSES + NATIVE_R1_WITNESSES + NATIVE_R1_GRACE_WITNESSES
# 1.10.6 lane N round 2: appended as its own statement, so no line above changes (DEC 237).
WITNESSES = WITNESSES + NATIVE_R2_TRACE_WITNESSES + NATIVE_R2_STAGE_WITNESSES + NATIVE_R2_ADVISORY_WITNESSES + NATIVE_R2_OUTAGE_WITNESSES
WITNESSES += ATTACHMENT_LIFECYCLE_WITNESSES

# Lane 1108-P: startup and refresh see the same quota snapshot.
_QUOTA_ROOT_LABEL = "ATTACHMENT_RECOUNT_ROOT_JUNCTION: restart and sweep report zero through a junction and count both folders under the restored plain root"
_RESERVE_RESTORE_LABEL = "ATTACHMENT_RESERVE_REFRESHES_RESTORED_ROOT: a reservation waits for a readable disk snapshot and includes restored files before the next sweep"
_STAGE_RESTORE_LABEL = "ATTACHMENT_STAGE_REFRESHES_RESTORED_ROOT: staging waits for a readable disk snapshot and includes earlier staged bytes before the next sweep"
WITNESSES += (
    Witness("attachment-recount-root-junction", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("bool plainRoot = PlainQuotaRoot;", "bool plainRoot = Directory.Exists(Root);", 1),),
            _QUOTA_ROOT_LABEL),
    Witness("attachment-reserve-refresh-restored-root", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("var key = (senderBroker, messageId);\n        RefreshRestoredQuota();",
              "var key = (senderBroker, messageId);", 1),), _RESERVE_RESTORE_LABEL),
    Witness("attachment-stage-refresh-restored-root", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            RefreshRestoredQuota();\n            using var change = new QuotaLease(quotaAccess);",
              "            using var change = new QuotaLease(quotaAccess);", 1),),
            _STAGE_RESTORE_LABEL),
    Witness("attachment-reserve-quota-refresh-fault", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("            if (RestoredQuotaNeedsRecount) return ReserveResult.Defer;\n", "", 1),), _RESERVE_RESTORE_LABEL),
    Witness("attachment-stage-quota-refresh-fault", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("                if (RestoredQuotaNeedsRecount)\n                    throw new BrokerException(AttachmentCodes.StorageUnavailable, \"The attachment could not be staged.\");\n",
              "", 1),), _STAGE_RESTORE_LABEL),
    Witness("attachment-sweep-refresh-quota", ATTACHMENT_STORE, "worker", ATTACHMENT_GROUP,
            (("        SweepFolders();\n        Recount();",
              "        SweepFolders();\n        if (!RootIsReparsePoint()) Recount();", 1),),
            _QUOTA_ROOT_LABEL),
)

# ---- lane 1108-n ----
# N-audit-1106-073: DESIGN-REGISTER's P3-5 paragraph now names the two further per-conversation owner answers that skip their
# row instead of failing the Codex pass; these pin that claim. CodexIsolationChecks.LaterRowFailureAsync runs transport, then
# owner_capability_mismatch, then invalid_protocol_identity, and stops at its first failure, so each mutant fails its own label.
ADAPTER_SAFETY_GROUP = ("--adapter-safety-only",)
LANE_1108_N_WITNESSES = (
    Witness("lane1108n-073-capability-mismatch-fails-pass", CODEX_ADAPTER, "worker", ADAPTER_SAFETY_GROUP,
            (('Code: "owner_discovery_rejected" or "owner_capability_mismatch" or "invalid_protocol_identity" })',
              'Code: "owner_discovery_rejected" or "invalid_protocol_identity" })', 1),),
            "CODEX_ROW_FAILURE_CONTAINED: a later owner_capability_mismatch does not discard or renew another owner's row"),
    Witness("lane1108n-073-protocol-identity-fails-pass", CODEX_ADAPTER, "worker", ADAPTER_SAFETY_GROUP,
            (('Code: "owner_discovery_rejected" or "owner_capability_mismatch" or "invalid_protocol_identity" })',
              'Code: "owner_discovery_rejected" or "owner_capability_mismatch" })', 1),),
            "CODEX_ROW_FAILURE_CONTAINED: a later invalid_protocol_identity does not discard or renew another owner's row"),
)
WITNESSES = WITNESSES + LANE_1108_N_WITNESSES

# ---- lane 1108-n ----
# N-broker-native-eligibility-reason-01: a configured Codex endpoint missing from the pipe listing is described as such, and an
# adapter's latest failed pass is carried to a refusal about its native address, omitted when there is none
# (RuntimeLifecycleChecks.NativeEligibility.cs, --native-eligibility-only, which stops at its first failure, so each mutant
# fails its own label). Re-pointed after Codex's review 007 (codex_router_absent became codex_endpoint_not_listed).
ELIGIBILITY_GROUP = ("--native-eligibility-only",)
RUNTIME = "tools/AgentBroker.Worker/BrokerRuntime.cs"
LANE_1108_N_ELIGIBILITY_WITNESSES = (
    Witness("lane1108n-elig-endpoint-undescribed", CODEX_ADAPTER, "worker", ELIGIBILITY_GROUP,
            (('"codex_endpoint_not_listed" => "AgentBroker did not find', '"codex_endpoint_unlisted_mutant" => "AgentBroker did not find', 1),),
            "CODEX_ENDPOINT_NOT_LISTED_DESCRIBED: an endpoint missing from the listing fails the Codex pass as codex_endpoint_not_listed with its own text, not the generic failure"),
    Witness("lane1108n-elig-failure-not-recorded", RUNTIME, "worker", ELIGIBILITY_GROUP,
            (("            else discoveryFailures[adapter.Id] = passFailure;\n", "            else _ = passFailure;\n", 1),),
            "NATIVE_DISCOVERY_FAILURE_ON_REFUSAL: a refusal for a codex: address while the Codex adapter's latest pass failed names that failure code"),
    Witness("lane1108n-elig-failure-not-cleared", RUNTIME, "worker", ELIGIBILITY_GROUP,
            (("            if (passFailure is null) discoveryFailures.TryRemove(adapter.Id, out _);\n",
              "            if (passFailure is null) _ = adapter;\n", 1),),
            "NATIVE_DISCOVERY_FAILURE_CLEARED: after a completed Codex pass the same refusal carries no nativeDiscoveryFailure member"),
    Witness("lane1108n-elig-any-adapter", RUNTIME, "worker", ELIGIBILITY_GROUP,
            (("discoveryFailures.TryGetValue(adapter, out var failure) ? failure : null;",
              'discoveryFailures.TryGetValue("codex-native", out var failure) ? failure : null;', 1),),
            "NATIVE_DISCOVERY_FAILURE_OWN_ADAPTER: a refusal for a claude: address carries no nativeDiscoveryFailure member while only the Codex adapter failed"),
    Witness("lane1108n-elig-capture-dropped", TOOLS, "worker", ELIGIBILITY_GROUP,
            (("                availability is null ? null : runtime.NativeDiscoveryFailure(availability.Address));\n",
              "                null);\n", 1),),
            "NATIVE_DISCOVERY_FAILURE_ON_REFUSAL: a refusal for a codex: address while the Codex adapter's latest pass failed names that failure code"),
    Witness("lane1108n-elig-guidance-not-copied", GUIDANCE, "worker", ELIGIBILITY_GROUP,
            (("            Operation = context.Items[OperationKey] as string,\n            NativeDiscoveryFailure = failure.NativeDiscoveryFailure\n",
              "            Operation = context.Items[OperationKey] as string\n", 1),),
            "NATIVE_DISCOVERY_FAILURE_ON_REFUSAL: a refusal for a codex: address while the Codex adapter's latest pass failed names that failure code"),
    # Review 007: omission is the wire contract when there is nothing to say; a written null is a new member for strict readers.
    Witness("lane1108n-elig-null-written", GUIDANCE, "worker", ELIGIBILITY_GROUP,
            (("[property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NativeDiscoveryFailure",
              "[property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? NativeDiscoveryFailure", 1),),
            "NATIVE_DISCOVERY_FAILURE_OWN_ADAPTER: a refusal for a claude: address carries no nativeDiscoveryFailure member while only the Codex adapter failed"),
)
WITNESSES = WITNESSES + LANE_1108_N_ELIGIBILITY_WITNESSES

# ---- lane 1108-n ----
# N-broker-long-outage-client-recovery-01: the worker's MCP endpoint is stateless, so an HTTP client needs no re-initialize after
# a worker restart (HttpRestartChecks.cs, --http-restart-only). A stateful endpoint answers worker 1 but not the restarted one.
LANE_1108_N_OUTAGE_WITNESSES = (
    Witness("lane1108n-outage-http-stateful", "tools/AgentBroker.Worker/WorkerApplication.cs", "worker", ("--http-restart-only",),
            (("transport.SessionMode = HttpServerSessionMode.Stateless)", "transport.SessionMode = HttpServerSessionMode.Stateful)", 1),),
            "HTTP_RESTART_NO_SESSION_TO_LOSE: a worker restarted on the same data root answers the same client's next tools/list with no new initialize"),
)
WITNESSES = WITNESSES + LANE_1108_N_OUTAGE_WITNESSES
# ---- lane 1108-t ---- AgentBroker 1.10.8, N-bd-w4-coordinator-01: the worker's startup-cleanup line names the component
# and the exception type, and StartupCleanupChecks asserts it (--startup-cleanup-only). Its own statement, as above.
LANE_1108T_STARTUP_CLEANUP = "tools/AgentBroker.Worker/WorkerApplication.cs"
LANE_1108T_WITNESSES = (
    Witness("startup-cleanup-line-bare-again", LANE_1108T_STARTUP_CLEANUP, "worker", ("--startup-cleanup-only",),
            (('        "agentbroker: startup_cleanup_failed component=" + component + " type=" + error.GetType().Name;',
              '        "agentbroker: startup_cleanup_failed";', 1),),
            "partial startup names the one cleanup that failed, by component and exception type"),
    Witness("startup-cleanup-adapter-unnamed", LANE_1108T_STARTUP_CLEANUP, "worker", ("--startup-cleanup-only",),
            (('await CleanupAsync("adapter:" + adapter.Id, () => adapter.DisposeAsync().AsTask());',
              'await CleanupAsync("adapter", () => adapter.DisposeAsync().AsTask());', 1),),
            "partial startup names the one cleanup that failed, by component and exception type"),
)
WITNESSES = WITNESSES + LANE_1108T_WITNESSES


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def replace_exact(raw: bytes, before: str, after: str, count: int) -> bytes:
    newline = "\r\n" if b"\r\n" in raw else "\n"
    old = before.replace("\n", newline).encode("utf-8")
    new = after.replace("\n", newline).encode("utf-8")
    if raw.count(old) != count:
        raise RuntimeError(f"ANCHOR_COUNT: expected {count}, found {raw.count(old)}: {before[:80]!r}")
    return raw.replace(old, new)


# Original witness history stays intact; the 1.10.5 focused registration is appended above.
PROOF_FIELDS = {
    "core": ("WITNESS: POSTPUSH_CORE_EXECUTED", {"CORE_PRODUCT_SHA256": "AgentBroker.Core.dll", "CORE_HARNESS_SHA256": "AgentBroker.Core.Tests.dll"}),
    "worker": ("WITNESS: POSTPUSH_WORKER_EXECUTED", {"WORKER_PRODUCT_SHA256": "AgentBroker.Worker.dll", "WORKER_CORE_SHA256": "AgentBroker.Core.dll", "WORKER_HARNESS_SHA256": "AgentBroker.Worker.Tests.dll"}),
    "network": ("WITNESS: POSTPUSH_NETWORK_EXECUTED", {"NETWORK_WORKER_SHA256": "AgentBroker.Worker.dll", "NETWORK_CORE_SHA256": "AgentBroker.Core.dll",
                "NETWORK_HARNESS_SHA256": "AgentBroker.Network.Tests.dll"}),
}
# Measured by the composed focused smoke; every mutation run checks its own real baseline against these pins.
# --receipt-wait-only 22 -> 24 (2026-11-09, test-only): the SetupFrozenClock repair adds the admission witnesses
# WITNESS RECEIPT_WAKES_AT_DEADLINE and WITNESS RECEIPT_WAIT_SUBMITTED_AGES_UNCERTAIN.
# 1.10.1 item 5: core --hygiene-only 12 -> 13 (LATE_ACCEPTED_EXPIRED), worker --instructions-only 12 -> 14
# (TOOL_DESCRIPTION_WAIT_CLASSES, TOOL_DESCRIPTION_ID_RESERVATION), --recovery-guidance-only 28 -> 30
# (RECOVERY_GUIDANCE_MESSAGE_EXPIRED, RECOVERY_GUIDANCE_ID_RESERVED). Each measured on the fixed source.
# R wire acceptance: --recovery-guidance-only measured 30 -> 38 on fixture F79B28B7, host baseline 9a3e7a6b.
# RECOVERY_GUIDANCE_WIRE_RESERVED_SETUP, RECOVERY_GUIDANCE_WIRE_LATE_SETUP,
# RECOVERY_GUIDANCE_WIRE_LATE_HELD_DELIVERED, RECOVERY_GUIDANCE_WIRE_LATE_SETTLED_DELIVERED,
# RECOVERY_GUIDANCE_WIRE_LATE_HELD_REFUSED, RECOVERY_GUIDANCE_WIRE_LATE_SETTLED_REFUSED,
# RECOVERY_GUIDANCE_WIRE_RESERVED_SOURCE_ABSENT, RECOVERY_GUIDANCE_WIRE_RESERVED_ID.
# Historical before r4: 1.10.5 measured focused groups: reply receipt43, instructions20, HTTP reply21, channel36, waiting Core66/Worker11 and compact24.
# Composed r4 waiting groups measured Core 83/Worker 25 (C5159C80), then Worker 26 (662A432D).
# Final guidance focused smoke measured instructions 22 and channel 37 (FC427CCD).
# Compiled watcher focused smoke measured 97 (88887E0E); final-review additions require a new measurement.
# D2 A8 measured Core 92 / Worker 26: E/lanes/D2/checks/a8-r1/{corewaiting,workerwaiting}.stdout.log.
# D2 A7 measured Core 113: E/lanes/D2/checks/a7-r1/corewaiting.stdout.log; Worker stays at measured A8 26.
# D2 A7 real benchmark validation measured 12: E/lanes/D2/checks/a7-r1/workerbenchvalidation.stdout.log.
# D2 A8 follow-up measured 114/27: E/lanes/D2/checks/a8-followup-r1/{corewaiting,workerwaiting}.stdout.log.
# D2 round 2 measured focused receipts under E/lanes/D2/r2/checks (2026-11-14):
# Core waiting 116, Worker waiting 31, scope 11 and authenticated pagination 37.
# D2 round 3 measured Core waiting 118 before re-pinning: E/lanes/D2/r3/checks/r3-first-core-measure-waiting-20261117T120451288Z-f3fca3ba.stdout.log.
# 1.10.6 lane N round 1: core --waiting-mail-only 118 -> 119 (WAIT_REASON_REDISCOVERY) and the new worker
# --codex-preframe-only group (9), derived from the added check() calls, to be measured by the round's healthy baselines.
EXPECTED_COUNTS = {("core", ("--waiting-mail-only",)): 128, ("worker", ("--waiting-mail-only",)): 31,
                   ("worker", ("--codex-preframe-only",)): 9,
                   # L2 measured45: E/lanes/D2/checks/l2-a10-r2/workerdirectoryshape.stdout.log.
                   ("worker", ("--directory-shape-only",)): 45,
                   ("worker", ("--benchmark-validation-only",)): 12,
                   ("worker", ("--compact-receipts-only",)): 24, ("core", ("--reply-receipt-only",)): 43, ("core", ("--hygiene-only",)): 24, ("core", ("--ack-cutoff-states-only",)): 1, ("core", ("--peer-receipt-only",)): 22,
                   ("core", ("--commit-timing-only",)): 9, ("worker", ("--receipt-wait-only",)): 24,
                   # A10 re-pinned 11/23/37: E/lanes/D2/r2/checks focused scope/instructions/pagination receipts; 10/23/36 is historical.
                   ("worker", ("--list-sessions-scope-only",)): 12, ("worker", ("--pagination-only",)): 39,
                   ("worker", ("--instructions-only",)): 30, ("worker", ("--recovery-guidance-only",)): 38,
                   ("worker", ("--first-contact-only",)): 43,
                   ("worker", ("--directory-stop-core-only",)): 3, ("worker", ("--directory-host-stop-only",)): 3,
                   ("worker", ("--directory-stop-only",)): 6, ("worker", ("--reply-only",)): 21,
                   ("worker", ("--reply-runtime-only",)): 4,
                   # Base 40, plus CHANNEL_PARENT_RECEIPT_ABSENT (6e3aafcc) and AMENDMENT_CHANNEL_REFERENCE (9b16545c).
                   ("worker", ("--channel-only",)): 42,
                   # 1.10.1: 80 at e398eba2 plus UNCERTAIN_NOTICE_REOPEN_PAST_RETENTION (measured 81 on the fixed source).
                   # 1.10.6 lane N round 1: 81 plus the 18 Grace checks (17 graded labels and the clean-reopen witness),
                   # derived from the added Check() calls, to be measured by the round's healthy baseline.
                   # 1.10.14 lane 1201-wakeadv: 100 plus the five codex_wake_* checks, measured 105 (runs\core-notices-1).
                   ("core", ("--uncertain-notices-only",)): 105,
                   # 1.10.1 LocalOutputFile v2.1: the new group, measured 36 on its first healthy focused runs (2026-11-09).
                   # 36 -> 41 (review round 1, measured): CASE_SENSITIVE_ANCESTOR, HANDOFF_CLI_CLEANUP, MCP_CLI_CLEANUP,
                   # POST_CREATE_CHAIN and POST_CREATE_CASE.
                   ("worker", ("--local-output-only",)): 43,
                   ("worker", ("--inbox-watch-only",)): 182,
                   # 1.10.5 lane F, measured on the lane's healthy focused runs (2026-11-14): Core 64, Worker 23, Network 17;
                   # round 2 (003-F-round2.md) re-measured Core 64, Worker 44, Network 42; round 2b (audit fixes) Core 64,
                   # Worker 57 (51 plus five checks after the check-coverage audit and ATTACHMENT_SOURCE_ZONE_WITH_BYTES,
                   # F round 3, DECISIONS 79; 63 after F round 5, DECISIONS 96: six checks for items 1, 6, 8, 9, 14 and 15,
                   # measured), Network 59 (Network 57 plus
                   # ATTACHMENT_SENDER_BOUND_NOT_EARLY, DECISIONS 64, and ATTACHMENT_PREVALIDATED_TRANSIT, the fifth F-19 guard).
                   # F round 6 (DECISIONS 116, 120, 122, 123): Worker 69 (six checks: items 11, S-013a and S-020, the sweep's
                   # folder gate, item 18 for the sweep and for DeleteInbox), Network 63 (four checks: items 5, 10, 17 and
                   # S-013b); measured 69 and 63 by the campaign-6 baselines (lanes/F/round6). F round 7 (DECISIONS 127):
                   # Network 64 (ATTACHMENT_ONE_TEXT_BOUND_TO_MANIFEST), derived from the added check() call, to be measured
                   # by the rebase campaign's baseline.
                   # Lane attach-pairing (2026-12-04), measured on its healthy focused runs: Worker 90 (99 less the 12 allow-list
                   # checks, plus ATTACHMENT_VIEW_SHAPE_BOTH_WAYS, ATTACHMENT_PEER_CHOICE_RETIRED and ATTACHMENT_RETIRED_SIDECAR_IGNORED)
                   # and Network 81 (eight allow-list check runs retired; ATTACHMENT_PAIRING_ADMITS, ATTACHMENT_OFF_REFUSED and
                   # ATTACHMENT_REVOKED_BEFORE_ADMISSION added).
                   # Review round: Core 65 (ATTACHMENT_SENDERS_BOUNDED_BY_PAIRING_CAP) and Network 85
                   # (ATTACHMENT_REPAIRED_BEFORE_ADMISSION, ATTACHMENT_RECERTIFIED_BEFORE_ADMISSION, ATTACHMENT_UNPAIRED_AT_GATE_REFUSED,
                   # ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED).
                   # R5 (Codex D's cold review of R4): Core 67 (STORE_COMPLETED_ANSWER_ONE_LOOKUP, STORE_COMPLETED_ANSWER_NEVER_ADMITS).
                   ("core", ("--attachments-only",)): 71, ("worker", ("--attachments-only",)): 90,
                   # R3 (Codex D): Network 90 (ATTACHMENT_REPAIRED_AFTER_AUTHENTICATION_REFUSED, ATTACHMENT_REPAIRED_DURING_UPLOAD_REFUSED,
                   # ATTACHMENT_REFRESH_KEEPS_PAIRING, ATTACHMENT_SERVE_START_RECHECKED, ATTACHMENT_INCOMPLETE_PUBLICATION_RECHECKED).
                   # R4 (Codex D's cold review of R3): Network 94 (ATTACHMENT_INCOMPLETE_KEPT_PRIVATE_AT_BOUND,
                   # ATTACHMENT_PLAIN_ADMITTED_UNDER_AUTHENTICATED_PAIRING, ATTACHMENT_SERVE_DECISION_ONE_STORE_OPERATION,
                   # ATTACHMENT_PULL_FOLLOWS_REFRESHED_ENDPOINT).
                   # R5: Network 95 (ATTACHMENT_KNOWN_ANSWER_ONE_DECISION).
                   ("network", ("--attachments-only",)): 95,
                   ("network", ATTACHMENT_LIFECYCLE_GROUP): 22, ("network", ATTACHMENT_FINISH_GROUP): 17}
# 1.10.6 lane N round 2 (028 :1416-1419), derived from the frozen test source, to be measured by the window's healthy
# baselines: 18 check( calls in RuntimeLifecycleChecks.DiscoveryTrace.cs, 9 in NativeStageEventChecks.cs, SendAdvisoryChecks'
# 5 plus ADVISORY_KINDS_EXACT_SET, and 3 in StdioBridgeRestartChecks.cs. Added as its own statement (DEC 237).
EXPECTED_COUNTS.update({("worker", ("--discovery-trace-only",)): 23, ("worker", ("--native-stage-events-only",)): 9,
                        ("worker", ("--advisory-kinds-only",)): 7, ("worker", ("--stdio-bridge-restart-only",)): 3})
# ---- lane 1108-n ----
# AdapterSafetyChecks (CodexIsolationChecks with it): measured 64 on the lane's healthy focused run at 6b371cd8 (2026-11-28).
EXPECTED_COUNTS.update({("worker", ("--adapter-safety-only",)): 64})
EXPECTED_COUNTS[("worker", ("--claude-trace-census-only",))] = 5
EXPECTED_COUNTS[("worker", ("--claude-trace-capacity-only",))] = 1
# RuntimeLifecycleChecks.NativeEligibility.cs: 4 check() calls, measured 4 on the lane's healthy focused run (2026-11-28).
EXPECTED_COUNTS.update({("worker", ("--native-eligibility-only",)): 4})
# HttpRestartChecks.cs: 2 check() calls, measured 2 on the lane's healthy focused run (2026-11-28).
EXPECTED_COUNTS.update({("worker", ("--http-restart-only",)): 2})

# ---- lane 1108-f (federation and network tests, AgentBroker 1.10.8 backlog campaign, 2026-11-28) ----
# N-audit-1106-048: one mutant per clause of NetworkPolicy.Endpoint, each killed by its own direct row, which runs first in
# --paired-reconnect-only (PairedReconnectChecks.VerifyEndpointPolicyClauses). Against the old tests the literal-IP mutant
# passed the whole group (the hostname rediscovery row cannot reach b); the private-range mutant was not run against them,
# because its public hint would then send a connect off this computer.
# N-audit-1106-049: StopReconnectAsync cancelling without awaiting the loop. It passed the old RECONNECT_SHUTDOWN_JOINED,
# read after the whole node was disposed, 3 of 3; read as federation shutdown returns, that check failed it 5 of 5, by a
# race; RECONNECT_SHUTDOWN_WAITS_FOR_PASS, which runs first, holds the pass and fails it by construction.
# N-audit-1106-333: a late publisher appending each abandoned directory lookup's sessions to the returned list. It passed
# while the fake released abandoned lookups with an empty directory for Guid.Empty.
# Counts measured on the lane's healthy runs: paired reconnect 38 -> 48, runtime lifecycle 121 -> 122.
NETWORK_POLICY = "tools/AgentBroker.Worker/Security/NetworkPolicy.cs"
F1108_RECONNECT_GROUP = ("--paired-reconnect-only",)
F1108_POLICY = "NETWORK_POLICY_{0}: an endpoint that breaks only this clause is refused and its twin accepted: {1}"
LANE_1108_F_WITNESSES = (
    Witness("f1108-policy-scheme", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (('uri.Scheme != "https"', 'uri.Scheme is not ("https" or "http")', 1),),
            F1108_POLICY.format("SCHEME", "http://192.168.74.10:7433/")),
    Witness("f1108-policy-userinfo", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (("uri.UserInfo.Length != 0", "uri.UserInfo.Length < 0", 1),),
            F1108_POLICY.format("USERINFO", "https://agent@192.168.74.10:7433/")),
    Witness("f1108-policy-root-path", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (('uri.AbsolutePath != "/"', "uri.AbsolutePath.Length == 0", 1),),
            F1108_POLICY.format("ROOT_PATH", "https://192.168.74.10:7433/other")),
    Witness("f1108-policy-query", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (("uri.Query.Length != 0", "uri.Query.Length < 0", 1),),
            F1108_POLICY.format("QUERY", "https://192.168.74.10:7433/?peer=1")),
    Witness("f1108-policy-fragment", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (("uri.Fragment.Length != 0", "uri.Fragment.Length < 0", 1),),
            F1108_POLICY.format("FRAGMENT", "https://192.168.74.10:7433/#peer")),
    Witness("f1108-policy-literal-ip", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (("!IPAddress.TryParse(uri.Host, out var ip) ||",
              '!(IPAddress.TryParse(uri.Host, out var ip) || IPAddress.TryParse("127.0.0.1", out ip)) ||', 1),),
            F1108_POLICY.format("LITERAL_IP", "https://example.test:7433/")),
    Witness("f1108-policy-ipv4-family", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (("ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !PrivateV4(ip) ||", "!PrivateV4(ip) ||", 1),),
            F1108_POLICY.format("IPV4_FAMILY", "https://[::ffff:192.168.74.10]:7433/")),
    Witness("f1108-policy-private-range", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            ((" || !PrivateV4(ip) ||", " ||", 1),),
            F1108_POLICY.format("PRIVATE_RANGE", "https://203.0.113.3:7433/")),
    Witness("f1108-policy-observed-source", NETWORK_POLICY, "network", F1108_RECONNECT_GROUP,
            (("(observed is not null && !Normalize(ip).Equals(Normalize(observed)))", "(observed is not null && false)", 1),),
            F1108_POLICY.format("OBSERVED_SOURCE", "https://192.168.74.10:7433/ from 192.168.74.11")),
    Witness("f1108-reconnect-stop-unjoined", "tools/AgentBroker.Worker/Federation/PeerFederation.Reconnect.cs", "network",
            F1108_RECONNECT_GROUP,
            (("        try { if (reconnect is not null) await reconnect; }\n",
              "        try { if (reconnect is not null) await Task.CompletedTask; }\n", 1),),
            "RECONNECT_SHUTDOWN_WAITS_FOR_PASS: federation shutdown returns only after the reconnect pass it interrupted has ended"),
    Witness("f1108-directory-late-published", "tools/AgentBroker.Worker/BrokerRuntime.cs", "worker", ("--runtime-lifecycle-only",),
            (("var remote = await federation.GetDirectoryAsync(peer, peerToken).WaitAsync(peerToken);",
              "var lookup = federation.GetDirectoryAsync(peer, peerToken); _ = lookup.ContinueWith(late => { if (peerToken.IsCancellationRequested && "
              "late.IsCompletedSuccessfully) lock (result) result.AddRange(late.Result.Sessions); }, TaskContinuationOptions.ExecuteSynchronously); "
              "var remote = await lookup.WaitAsync(peerToken);", 1),),
            "RUNTIME_DIRECTORY_LATE_IMMUTABLE: late peer completions do not alter the already published directory"),
)
WITNESSES = WITNESSES + LANE_1108_F_WITNESSES
EXPECTED_COUNTS.update({("network", F1108_RECONNECT_GROUP): 48, ("worker", ("--runtime-lifecycle-only",)): 122})
# N-audit-1106-003: the forward's proof of non-submission (PeerFederation.Exchange). The old proof, a mark the connect
# callback set when its own connect failed, fails FEDERATION_UNANSWERED_CONNECT_NOT_STARTED (a request its caller ends
# while the connect is unanswered); a proof that covers a refused connect and the caller's cancellation but not the
# request's own timeout passes that and fails FEDERATION_UNANSWERED_CONNECT_DEFERS. Measured on the old proof with a
# connect that honours its own token: the runtime forward settled Uncertain 1 of 6 runs. --federation-boundaries-only
# 11 -> 13, measured.
F1108_FEDERATION = "tools/AgentBroker.Worker/Federation/PeerFederation.cs"
F1108_BOUNDARY_GROUP = ("--federation-boundaries-only",)
LANE_1108_F_FORWARD_WITNESSES = (
    Witness("f1108-forward-proof-failed-mark", F1108_FEDERATION, "network", F1108_BOUNDARY_GROUP,
            (("        internal volatile bool Connected;\n    }", "        internal volatile bool Connected;\n        internal volatile bool FailedBeforeConnect;\n    }", 1),
             ("            catch\n            {\n                socket.Dispose(); throw;\n            }",
              "            catch\n            {\n                if (attempt is not null && !attempt.Connected) attempt.FailedBeforeConnect = true;\n"
              "                socket.Dispose(); throw;\n            }", 1),
             ("attempt is { Connected: false })", "attempt is { FailedBeforeConnect: true, Connected: false })", 1)),
            "FEDERATION_UNANSWERED_CONNECT_NOT_STARTED: a request that ends while its connect is unanswered is proven not submitted"),
    Witness("f1108-forward-proof-no-timeout", F1108_FEDERATION, "network", F1108_BOUNDARY_GROUP,
            (("attempt is { Connected: false })",
              "attempt is { Connected: false } && (token.IsCancellationRequested || error is HttpRequestException))", 1),),
            "FEDERATION_UNANSWERED_CONNECT_DEFERS: a forward whose connect outlives the request timeout keeps the accepted message and its attempt"),
)
WITNESSES = WITNESSES + LANE_1108_F_FORWARD_WITNESSES
EXPECTED_COUNTS.update({("network", F1108_BOUNDARY_GROUP): 13})
# N-audit-1106-060: a paired broker's reconciled Refused names the recipient only for its own recipient_receipt
# (PeerReceiptPolicy.ReconciledRefusalReason). The old fallback to recipient_receipt fails PEER_UNKNOWN_REASON in Core and
# PAIRED_RECEIPT_RECONCILE_EXACT through the real receipt loop; a notice that reads peer_receipt as the recipient's refusal
# fails PEER_OWN_REFUSAL_NOT_RECIPIENT. --peer-receipt-only 22 -> 31 (seven reasons, two checks each, where there were
# five with one), measured; --paired-admission-only 30, measured, unchanged.
F1108_PEER_POLICY = "src/AgentBroker.Core/PeerReceiptPolicy.cs"
F1108_RECIPIENT_FALLBACK = ('? reason : KnownRefusalReason(reason) ?? "peer_receipt";',
                            '? reason : KnownRefusalReason(reason) ?? "recipient_receipt";', 1)
LANE_1108_F_PEER_REFUSAL_WITNESSES = (
    Witness("f1108-peer-refusal-recipient-fallback", F1108_PEER_POLICY, "core", ("--peer-receipt-only",), (F1108_RECIPIENT_FALLBACK,),
            "PEER_UNKNOWN_REASON: malformed or unrecognized peer text never becomes receipt metadata"),
    Witness("f1108-peer-refusal-notice-blames-recipient", STORE, "core", ("--peer-receipt-only",),
            ((': ended.Reason is "recipient_receipt" or SenderAdmission.UnverifiedRefusal ? "was refused by its recipient."',
              ': ended.Reason is "recipient_receipt" or SenderAdmission.UnverifiedRefusal or "peer_receipt" ? "was refused by its recipient."', 1),),
            "PEER_OWN_REFUSAL_NOT_RECIPIENT: a refusal the recipient did not make never reads as refused by its recipient"),
    Witness("f1108-peer-refusal-reconcile-fallback", F1108_PEER_POLICY, "network", ("--paired-admission-only",), (F1108_RECIPIENT_FALLBACK,),
            "PAIRED_RECEIPT_RECONCILE_EXACT: a later valid sentinel proves the loop rejected the earlier mismatched replacement receipt "
            "and used a fixed unknown-reason fallback"),
)
WITNESSES = WITNESSES + LANE_1108_F_PEER_REFUSAL_WITNESSES
EXPECTED_COUNTS.update({("core", ("--peer-receipt-only",)): 31, ("network", ("--paired-admission-only",)): 30})
# N-audit-1106-333, after Codex review 010: the drain must join a late writer that is still running after its lookup
# completed. The fixture now completes abandoned lookups inline on the releasing thread; putting back the asynchronous
# completion lets ReleasePending and the drain return while a writer held 300 ms after completion still runs, and
# RUNTIME_DIRECTORY_DRAIN_JOINS_HELD_WRITER fails. --runtime-lifecycle-only 122 -> 123, measured.
LANE_1108_F_DRAIN_WITNESSES = (
    Witness("f1108-directory-drain-unjoined", "tests/AgentBroker.Worker.Tests/RuntimeLifecycleChecks.cs", "worker", ("--runtime-lifecycle-only",),
            (("                var completion = new TaskCompletionSource<PeerDirectory>();\n",
              "                var completion = new TaskCompletionSource<PeerDirectory>(TaskCreationOptions.RunContinuationsAsynchronously);\n", 1),),
            "RUNTIME_DIRECTORY_DRAIN_JOINS_HELD_WRITER: a late writer still running 300 ms after its lookup completed has finished "
            "before the directory is compared"),
)
WITNESSES = WITNESSES + LANE_1108_F_DRAIN_WITNESSES
EXPECTED_COUNTS.update({("worker", ("--runtime-lifecycle-only",)): 123})
# AgentBroker 1.10.8 lane T: --startup-cleanup-only measured 5 (exit 0) on the lane's build.
EXPECTED_COUNTS.update({("worker", ("--startup-cleanup-only",)): 5})
# ---- lane 1109-v ----
V1109_GROUP = ("--codex-provenance-only",)
PROOF_FIELDS["worker"][1]["WORKER_CODEX_DESKTOP_SHA256"] = "AgentBroker.CodexDesktopAdapter.dll"
PROOF_FIELDS["worker"][1]["WORKER_TOKEN_ADAPTER_SHA256"] = "AgentBroker.ClaudeAdapter.dll"
V1109_CASES = (
    ("fresh-cwd", "CodexImageFile",
     'using var heldRoot = HoldDirectory(root, out var canonicalRoot);',
     'using var heldRoot = HoldDirectory(root, out var canonicalRoot); if (Directory.EnumerateFileSystemEntries(canonicalRoot).Any()) throw new IOException();',
     "CODEX_WAKE_FRESH_DIRECTORY: a leftover in the parent permits a new empty attempt directory"),
    ("distinct-cwd", "CodexImageFile",
     'Guid.NewGuid().ToString("N")',
     'Guid.Empty.ToString("N")',
     "CODEX_WAKE_DISTINCT_DIRECTORIES: simultaneous leases hold distinct empty working directories"),
    ("cleanup-cwd", "CodexImageFile",
     "byte delete = 1;",
     "byte delete = 0;",
     "CODEX_WAKE_DIRECTORY_RELEASE: the child receives its own directory and cleanup preserves a nonempty sibling"),
    ("cleanup-directory-id", "CodexImageFile",
     "|| current != original) return;",
     ") return;",
     "CODEX_WAKE_DIRECTORY_ID: cleanup preserves an empty directory with a different file identity"),
    ("home-reason", "WindowsCodexQueueImageGate",
     'unavailable = "home_unverified";',
     'unavailable = "image_identity_unavailable";',
     "CODEX_WAKE_HOME_REASON: an unavailable home has its own refusal reason"),
    ("cwd-reason", "WindowsCodexQueueImageGate",
     'unavailable = "working_directory_unverified";',
     'unavailable = "image_identity_unavailable";',
     "CODEX_WAKE_CWD_REASON: an unavailable working directory has its own refusal reason"),
    ("queue-busy", "WindowsCodexQueueImageGate",
     'new CodexImageCheck(null, "image_check_busy")',
     'new CodexImageCheck(null, "image_identity_unavailable")',
     "CODEX_WAKE_QUEUE_BUSY: two active verifications cause a transient busy reason"),
    ("enrollment-busy", "WindowsCodexEnrollmentEvidence",
     'if (!signatureChecks.Wait(0)) return "image_check_busy";',
     'if (!signatureChecks.Wait(0)) return "image_identity_unavailable";',
     "CODEX_WAKE_ENROLLMENT_BUSY: saturated enrollment returns the same transient reason"),
    ("worker-image-reason", "WindowsCodexEnrollmentEvidence",
     'if (workerImage is null) return Refuse("worker_image_unverified");',
     'if (workerImage is null) return Refuse("bridge_unverified");',
     "CODEX_WAKE_WORKER_IMAGE_REASON: an unavailable worker reference affects the bridge route only"),
    ("refusal-releases-store", "CodexNoticeProcess",
     "await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);",
     "await Task.CompletedTask.ConfigureAwait(false);",
     "CODEX_WAKE_REFUSAL_RELEASES_STORE: a suspended-child refusal returns its task before waiting for confirmed exit"),
    ("cancel-running", "CodexNoticeProcess",
     "WaitHandle.WaitAny([ready, stop.WaitHandle]",
     "WaitHandle.WaitAny([ready, CancellationToken.None.WaitHandle]",
     "CODEX_WAKE_CANCEL_RESPONSE: cancellation completes before the longer execution deadline"),
    ("bridge-self-image", "WindowsCodexEnrollmentEvidence",
     '"image_mismatch_or_gone" => "bridge_outdated"',
     '"image_mismatch_or_gone" => "bridge_unverified"',
     "CODEX_WAKE_BRIDGE_SELF_IMAGE: the running stdio worker matches its installed image and refuses a byte-identical reference copy"),
    ("launch-final-path", "CodexImageFile",
     "GetFinalPathNameByHandleW(file, path, (uint)path.Capacity, 0);",
     "GetFinalPathNameByHandleW(file, path, (uint)path.Capacity, 2);",
     "CODEX_WAKE_LAUNCH_FINAL_PATH: a held fixture opened through a directory junction resolves to its canonical image"),
    ("expired-disposal", "WindowsCodexQueueImageGate",
     "_ = DisposeLateAsync(pending);",
     "_ = pending;",
     "CODEX_WAKE_EXPIRED_PREFLIGHT: a successful lease arriving after the preflight deadline is disposed"),
    ("file-stdin", "CodexStdinOrigin",
     "server is <= 4 or > int.MaxValue) return null;",
     "server is <= 4 or > int.MaxValue) return new(0, 0);",
     "CODEX_WAKE_FILE_STDIN: an ordinary file cannot report a pipe creator"),
    ("running-match", "CodexImageFile",
     "0 => \"ok\",",
     "0 => \"image_identity_unavailable\",",
     "CODEX_WAKE_IMAGE_BOUND_LAUNCHES: the running process matches its held image"),
    ("empty-input", "CodexNoticeProcess",
     "input.DisposeLocalCopyOfClientHandle(); input.Dispose();",
     "input.DisposeLocalCopyOfClientHandle(); input.WriteByte(10); input.Dispose();",
     "CODEX_WAKE_INHERIT_LIST: an unrelated inheritable event is absent and stdin has reached EOF"),
    ("pre-cancel", "CodexNoticeProcess",
     "if (stop.IsCancellationRequested || timeout <= TimeSpan.Zero) return NotStarted(\"cancelled_before_start\");",
     "if (stop.IsCancellationRequested || timeout <= TimeSpan.Zero) return Indeterminate();",
     "CODEX_WAKE_PRECANCEL: a cancelled attempt never enters the fixture"),
    ("release-lease", "WindowsCodexQueueImageGate",
     "image.Dispose(); home.Dispose();",
     "home.Dispose();",
     "CODEX_WAKE_LEASE_NOT_CACHED: the per-attempt handle remains held during launch and closes on exit"),
    ("cancel-disposal", "WindowsCodexQueueImageGate",
     "image?.Dispose(); home?.Dispose();",
     "home?.Dispose();",
     "CODEX_WAKE_LATE_PREFLIGHT: cancellation returns before verification completes and its late file closes"),
    ("v6-owner", "LoopbackConnectionOwner",
     "int stride = v4 ? 24 : 56;",
     "int stride = v4 ? 24 : 60;",
     "CODEX_WAKE_LOOPBACK_FAMILY: a live fixture has exact client and worker endpoints InterNetworkV6"),
    ("direct-route", "WindowsCodexEnrollmentEvidence",
     "new(CodexEnrollmentRoute.DirectHttp, \"ok\")",
     "Refuse(\"caller_unresolved\")",
     "CODEX_WAKE_ENROLLMENT_ROUTES: direct holder and a verified holder-created bridge are distinguished"),
    ("stdin-creator", "WindowsCodexEnrollmentEvidence",
     "origin.Pid != holder.Pid || origin.CreationFileTime != holder.CreationFileTime",
     "origin.Pid != holder.Pid",
     "CODEX_WAKE_PARENT_MATCH_CREATOR_DIFFERS: parent alone cannot establish stdin origin"),
    ("stdio-parent", "WindowsCodexEnrollmentEvidence",
     "directParent() != origin.Pid || origin.CreationFileTime > peerCreated",
     "origin.CreationFileTime > peerCreated",
     "CODEX_WAKE_ORIGIN_HEADER_FROM_OTHER_PEER: both bridge identity and direct parent are required"),
    ("header-canonical", "CodexStdinOrigin",
     "return origin.HeaderValue == value ? origin : null;",
     "return origin;",
     "CODEX_WAKE_HEADER_FORMAT: duplicate, noncanonical and unknown header versions are refused"),
    ("pipe-provenance", "CodexStdinOrigin",
     "created == 0 ? null : new((int)server, created)",
     "created == 0 ? null : new((int)server, created + 1)",
     "CODEX_WAKE_STDIN_ORIGIN_REQUIRED: redirected fixture stdin identifies its creating process and start time"),
    ("tcp-state", "LoopbackConnectionOwner",
     "if (row.State != 5) continue;",
     "if (row.State == 0) continue;",
     "CODEX_WAKE_TCP_OWNER_EXACT: ambiguous, non-established and foreign reverse rows refuse InterNetwork"),
    ("publisher-cache", "CodexEnrollmentPublisherCache",
     "entry.Trusted ? VerifiedLifetime : RefusedLifetime",
     "entry.Trusted ? TimeSpan.Zero : RefusedLifetime",
     "CODEX_WAKE_PUBLISHER_CACHE: repeated identical verified file and engine reuse the publisher verdict"),
    ("publisher-start-time", "CodexEnrollmentPublisherCache",
     "decisions[key] = (trusted ? now : clock.GetTimestamp(), trusted);",
     "decisions[key] = (clock.GetTimestamp(), trusted);",
     "CODEX_WAKE_PUBLISHER_CACHE_START: time spent verifying counts toward the one-hour positive lease"),
    ("publisher-expiry", "CodexEnrollmentPublisherCache",
     "TimeSpan.FromHours(1)",
     "TimeSpan.FromHours(2)",
     "CODEX_WAKE_PUBLISHER_CACHE_SCOPE: changed identity, expiry and an earlier refusal each require a new check"),
    ("running-image", "CodexImageFile",
     "unchecked((int)0xC0000001) => \"image_mismatch_or_gone\"",
     "unchecked((int)0xC0000001) => \"image_identity_unavailable\"",
     "CODEX_WAKE_IMAGE_COPY_REFUSES: a byte-identical copy does not match the running process"),
    ("missing-comparator", "CodexImageFile",
     "if (query is null) return \"image_comparison_unavailable\";",
     "if (query is null) return \"image_mismatch_or_gone\";",
     "CODEX_WAKE_CLASS44_UNAVAILABLE: access and unsupported class results both refuse identity"),
    ("worker-privilege", "WindowsCodexQueueImageGate",
     'if (elevated) return new(null, "worker_elevated");',
     '_ = elevated;',
     "CODEX_WAKE_WORKER_PRIVILEGE: a worker without an eligible token refuses before opening an engine"),
    ("worker-elevation-unknown", "WindowsCodexQueueImageGate",
     'return new(null, "worker_elevation_unknown");',
     'return new(null, "worker_elevated");',
     "CODEX_WAKE_WORKER_ELEVATION_UNKNOWN: an unreadable worker token refuses with its own reason before opening an engine"),
    ("publisher-verdict", "CodexEngineImage",
     "if (!verify(path, image))",
     "if (verify(path, image))",
     "CODEX_WAKE_REFUSES_UNSIGNED: a rejected publisher verdict refuses the held candidate"),
    ("argv", "CodexNoticeProcess",
     "queue --thread {threadId:D} --message",
     "queue --fixture-invalid {threadId:D} --message",
     "CODEX_WAKE_ARGV_EXACT: the fixture accepts exactly the fixed invocation and exits normally"),
    ("notice", "CodexNoticeProcess",
     "AgentBroker queued this notice automatically.",
     "AgentBroker prepared this notice automatically.",
     "CODEX_WAKE_NOTICE_FIXED: the fixture receives the exact notice and canonical target"),
    ("environment", "CodexNoticeProcess",
     "[\"CODEX_HOME\"] = home,",
     "[\"CODEX_HOME\"] = home, [\"CODEX_SQLITE_HOME\"] = home,",
     "CODEX_WAKE_ENV_HOME_EXPLICIT: selected home and cwd reach the child without inherited redirections"),
    ("suspended-refusal", "CodexNoticeProcess",
     "? \"child_image_mismatch\" : \"image_identity_unavailable\"",
     "? \"image_identity_unavailable\" : \"image_identity_unavailable\"",
     "CODEX_WAKE_SUSPENDED_CHILD_MISMATCH: the mismatched suspended fixture never reaches its entry point"),
    ("stdout-bound", "CodexNoticeProcess",
     "private const int MaximumStdout = 4096;",
     "private const int MaximumStdout = 4097;",
     "CODEX_WAKE_OUTPUT_BOUND: both full pipes drain and retained stdout stops at 4096 bytes"),
    ("poststart-exit", "CodexNoticeProcess",
     "return new(CodexQueueRunState.Exited, code, text, captured.Truncated, \"exited\");",
     "return new(CodexQueueRunState.Exited, 0, text, captured.Truncated, \"exited\");",
     "CODEX_WAKE_POSTSTART_NONZERO: the actual fixture exit code reaches policy"),
    ("timeout", "CodexNoticeProcess",
     "if (wait != 0) return new(CodexQueueRunState.TimedOut",
     "if (wait != 0) return new(CodexQueueRunState.Indeterminate",
     "CODEX_WAKE_DEADLINE_STATE: the natural execution deadline returns TimedOut"),
    ("spent-lease", "WindowsCodexQueueImageGate",
     "false, \"lease_spent\"",
     "false, \"image_identity_unavailable\"",
     "CODEX_WAKE_VERIFY_LAUNCH_GAP_REFUSES: a spent or disposed per-attempt lease refuses a new start"),
)
WITNESSES += tuple(
    Witness("v1109-" + name, "tools/AgentBroker.Worker/Adapters/" + file + ".cs", "worker", V1109_GROUP,
            ((original, mutant, 1),), label)
    for name, file, original, mutant, label in V1109_CASES
)
EXPECTED_COUNTS.update({("worker", V1109_GROUP): 72})


def observe_live_controller(observer: str) -> tuple:
    # Keep the fixture's image comparison and PID. Only the selected test observer
    # gets a wait-only handle for the controller, which is still alive at assertion time.
    return (
        ("private sealed class ObservedChild : IDisposable",
         "private sealed class ObservedChild(bool observeController = false) : IDisposable", 1),
        ("if (DuplicateHandle(currentProcess, child, currentProcess, out var copy, synchronize, false, 0))",
         "using var controller = Process.GetCurrentProcess();\n"
         "                if (DuplicateHandle(currentProcess, observeController ? controller.SafeHandle : child, "
         "currentProcess, out var copy, synchronize, false, 0))", 1),
        (observer + " = new ObservedChild()", observer + " = new ObservedChild(true)", 1),
    )


_wake_fixture = "tests/AgentBroker.Worker.Tests/CodexProvenanceChecks.cs"
_queue_wait_group = ("--codex-queue-only",)
_wire_wait_group = ("--tombstone-case", "wire")
# Queue group 13: F-A85/F-A87 slot01 on 60d56884, measured before and after the fixture controls. Wire group 8:
# master's wire fixture (1b4e95bd on) drops one counted shape witness and adds two strict-reader checks; measured in
# the healthy baseline of the F-A85 round-2 landing (RESULT=PASS assertions=8), which refused the earlier pin of 7.
EXPECTED_COUNTS.update({("worker", _queue_wait_group): 13, ("worker", _wire_wait_group): 8})
WITNESSES += (
    Witness("fa87-natural-child-unobserved", _wake_fixture, "worker", V1109_GROUP,
            (("deadlineChild.CompareAndObserve);", "CodexImageFile.Compare);", 1),),
            "CODEX_WAKE_DEADLINE_CHILD: the verified deadline fixture was observed before resume"),
    # Both REAPED checks guard the ordering in CodexNoticeProcess.ObserveAsync (lines 120-121):
    # TimedOut is returned only after the same process object has signalled.
    Witness("fa87-natural-wrong-live-handle", _wake_fixture, "worker", V1109_GROUP,
            observe_live_controller("deadlineChild"),
            "CODEX_WAKE_DEADLINE_REAPED: the observed deadline fixture has exited when the run returns"),
    Witness("fa87-cancel-wrong-live-handle", _wake_fixture, "worker", V1109_GROUP,
            observe_live_controller("cancelledChild"),
            "CODEX_WAKE_CANCEL_REAPED: the observed cancelled fixture has exited when the run returns"),
    Witness("fa87-slow-entry-marker-withheld", _wake_fixture, "worker", V1109_GROUP,
            (("File.Move(writing, ready, overwrite: true);",
              "if (thread != Slow) File.Move(writing, ready, overwrite: true);", 1),),
            "CODEX_WAKE_CANCEL_ENTERED: the observed fixture published its own PID before cancellation"),
    Witness("fa87-wrong-cancel-result", "tools/AgentBroker.Worker/Adapters/CodexNoticeProcess.cs", "worker", V1109_GROUP,
            (("if (wait != 0) return new(CodexQueueRunState.TimedOut",
              "if (wait == WaitHandle.WaitTimeout) return new(CodexQueueRunState.TimedOut", 1),),
            "CODEX_WAKE_CANCEL_STATE: cancelling the running fixture returns TimedOut"),
    Witness("fa85-async-queue-unmet", "tests/AgentBroker.Worker.Tests/CodexQueueChecks.cs", "worker", _queue_wait_group,
            (("await UntilAsync(async () => (await ReceiptAsync(client, message.Id)).Status == MessageStatus.Submitted,",
              "await UntilAsync(async () => (await ReceiptAsync(client, message.Id)).Status == MessageStatus.Expired,", 1),),
            "CODEX_QUEUE_WAIT_SUBMITTED: the idle retry did not reach Submitted"),
    Witness("fa85-wire-forward-unmet", "tests/AgentBroker.Worker.Tests/TombstoneChecks.cs", "worker", _wire_wait_group,
            (("await Until(() => b.Runtime.Store.FindReceipt(id) is not null && a.Runtime.Store.FindReceipt(id)?.Status == MessageStatus.Submitted,",
              "await Until(() => b.Runtime.Store.FindReceipt(id) is not null && a.Runtime.Store.FindReceipt(id)?.Status == MessageStatus.Uncertain,", 1),),
            "TOMBSTONE_WAIT_FORWARD: the recipient did not receive the message or the sender did not record Submitted"),
)

WITNESSES += (
    Witness("v1109-unconfirmed-termination", "tools/AgentBroker.Worker/Adapters/CodexNoticeProcess.cs",
            "worker", V1109_GROUP,
            (("wait == CodexNoticeNative.Signaled ? NotStarted(reason) : Indeterminate();",
              "wait == CodexNoticeNative.Signaled ? NotStarted(reason) : NotStarted(reason);", 1),),
            "CODEX_WAKE_TERMINATION_UNCONFIRMED: failure or timeout while waiting for termination is indeterminate"),
    Witness("v1109-bridge-header", "tools/AgentBroker.Worker/McpStdioBridge.cs", "worker", V1109_GROUP,
            (("request.Headers.Add(CodexStdinOrigin.HeaderName, origin.HeaderValue)",
              'request.Headers.Add(CodexStdinOrigin.HeaderName, "unknown")', 1),),
            "CODEX_WAKE_BRIDGE_POST: the isolated authenticated worker receives the actual standard input origin on its tool request"),
    Witness("v1109-extension-layout", "tools/AgentBroker.CodexDesktopAdapter/VsCodeCompatibilityProfile.cs", "worker", V1109_GROUP,
            (("if (PublisherEngineVersion(image, ExtensionsRoot) is null) return false;",
              "if (PublisherEngineVersion(image, ExtensionsRoot) is null) return true;", 1),),
            "CODEX_WAKE_REFUSES_NON_EXTENSION_PATH: the fixture outside the extension layout cannot acquire real approval"),
    Witness("v1109-worker-token", "tools/AgentBroker.ClaudeAdapter/KernelProcessImage.cs", "worker", V1109_GROUP,
            (("return operations.IsElevated(current);", "return !operations.IsElevated(current);", 1),),
            "CODEX_WAKE_WORKER_TOKEN: the current worker token agrees with the existing kernel elevation admission check"),
)

# ---- lane 1109-q ---- AgentBroker 1.10.9, Codex wake through the engine queue, the delivery side (DESIGN revision 2
# section 6.2, amendments A5-A11). CodexEngineQueueWakeChecks.cs (--codex-engine-queue-only) stops at its first failure, so each
# mutant names the first check it breaks. Measured 60 on the lane's healthy focused run (2026-11-28; 58 before A13's two).
Q1109_ADAPTER = "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs"
Q1109_GRANTS = "tools/AgentBroker.Worker/Adapters/CodexWakeGrants.cs"
Q1109_GROUP = ("--codex-engine-queue-only",)
LANE_1109_Q_WITNESSES = (
    Witness("codex-census-forgets-earlier-lock", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("locksConclusive &=", "locksConclusive =", 1),),
            "CODEX_CENSUS_MIXED_LOCKS: one indeterminate result keeps a whole pass partial in either query order"),
    Witness("codex-census-trusts-failed-lock", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('holding.Reason is ("lock_missing" or "no_holder" or "foreign_holder")',
              'holding.Reason is ("query_failed" or "lock_missing" or "no_holder" or "foreign_holder")', 1),),
            "CODEX_CENSUS_LOCK_READ_FAILED: one unreadable lock cannot clear busy evidence even when its engine was found"),
    Witness("codex-census-rejects-unheld-lock", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('holding.Reason is ("lock_missing" or "no_holder" or "foreign_holder")',
              'holding.Reason is ("lock_missing" or "foreign_holder")', 1),),
            "CODEX_CENSUS_CONCLUSIVE_LOCK: missing, unheld or solely foreign-held locks can establish absence"),
    Witness("codex-lock-page-cancel-rewinds", "tools/AgentBroker.CodexDesktopAdapter/CodexLockDirectory.cs", "worker", Q1109_GROUP,
            (("if (token.IsCancellationRequested)\n                return new([], homes, null) { IsPartialPage = true };",
              "if (token.IsCancellationRequested) { ResetCursor(); return new([], homes, null) { IsPartialPage = true }; }", 1),),
            "CODEX_LOCK_PAGE_CANCELED: a discovery deadline preserves progress for the next healthy listing"),
    Witness("codex-lock-page-restarts", "tools/AgentBroker.CodexDesktopAdapter/CodexLockDirectory.cs", "worker", Q1109_GROUP,
            (("bool continuation = cursor is not null;", "ResetCursor(); bool continuation = false;", 1),),
            "CODEX_LOCK_PAGES_ADVANCE: bounded passes reach every stable lock name and the later home"),
    Witness("codex-lock-page-drops-remainder", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("pendingPage = remaining.Length == 0 ? null : listing with { Threads = remaining };", "pendingPage = null;", 1),),
            "CODEX_LOCK_PAGE_DEADLINE: an unfinished page reaches its remaining names before the next listing"),
    Witness("codex-lock-page-forgets-live", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("var known = rows.Values.OrderBy(row => row.ObservedAt).Select(row => row.Thread).ToArray();",
              "var known = Array.Empty<Guid>();", 1),),
            "CODEX_LOCK_PAGE_LIVE: a previously bound chat is freshly queried while other pages pass"),
    Witness("codex-lock-page-claims-census", Q1109_ADAPTER, "worker", Q1109_GROUP,
            ((" && !listing.IsPartialPage &&", " &&", 1),),
            "CODEX_LOCK_PAGE_CENSUS: a fully queried partial page still reports a partial directory"),
    Witness("codex-census-ignores-truncation", Q1109_ADAPTER, "worker", Q1109_GROUP,
            ((" && listing.Truncated == 0 &&", " &&", 1),),
            "CODEX_CENSUS_TRUNCATED: an omitted lock name cannot establish the absence of a busy recipient"),
    Witness("codex-census-ignores-snapshot", Q1109_ADAPTER, "worker", Q1109_GROUP,
            ((" &&\n                query.Failure is null && query.LiveEngines is not null;", ";", 1),),
            "CODEX_CENSUS_SNAPSHOT_FAILED: unbound results from a failed process snapshot cannot establish absence"),
    Witness("q1109-incarnation-no-home", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('            "|" + HomeKey(home)));', '            ""));', 1),),
            "CODEX_WAKE_INCARNATION: the hash takes engine PID, creation time, thread and the case-insensitive home (A5)"),
    Witness("q1109-any-exit-zero-submitted", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("CodexQueueRunState.Exited when run.ExitCode == 0 && !run.OutputTruncated && SuccessLine(run.StandardOutput, thread)",
              "CodexQueueRunState.Exited when run.ExitCode == 0", 1),),
            "CODEX_WAKE_OUTPUT_PARSE: exit 0 with another thread's line, two lines, 8 KiB, truncation or no line is Uncertain codex_wake_unconfirmed"),
    Witness("q1109-nonzero-deferred", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('CodexQueueRunState.Exited => new(AdapterAdmission.Uncertain, "codex_wake_exit_nonzero"),',
              'CodexQueueRunState.Exited => Deferred("codex_wake_exit_nonzero"),', 1),),
            "CODEX_WAKE_NO_RETRY_NONZERO: every post-start ambiguity is Uncertain (non-zero, timeout, indeterminate)"),
    Witness("q1109-boundary-claim-unchecked", STORE, "worker", Q1109_GROUP,
            (("            if (!claim.Matches(state.Messages.Find(current => current.Message.Id == claim.Message.Id))) return false;\n            action();",
              "            action();", 1),),
            "CODEX_WAKE_CLAIM_LOST_AT_BOUNDARY: an acknowledgement during verification starts nothing"),
    Witness("q1109-gate8-switch-unchecked", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("if (!queueWake || !grants.IsEligible(row.Thread, target.CodexHome, target.Engine, clock.GetUtcNow()))",
              "if (token.IsCancellationRequested)", 1),),
            "CODEX_WAKE_SWITCH_OFF_AFTER_CLAIM: switch during verification starts nothing, the mail stays pullable and the row keeps Receive"),
    # Lane 1129-wake: a stopped chat's enrolment answers "stopped" before the tombstone is read, so the store-level restart check
    # is the first to see a tombstone ignored, and the store-level A8 check the first to see an unreadable engine pruned.
    Witness("q1109-tombstone-unchecked", Q1109_GRANTS, "worker", Q1109_GROUP,
            (('            if (tombstones.Any(t => Same(thread, home, engine, t.Thread, t.Home, t.Pid, t.Created))) return "tombstoned";\n', "", 1),),
            "CODEX_WAKE_RESTART_WINDOW: grants and tombstones survive a restart"),
    Witness("q1109-prune-unreadable", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("bool Alive(uint pid, ulong created) => unreadable.Contains(pid) || live.Any(", "bool Alive(uint pid, ulong created) => live.Any(", 1),),
            "CODEX_WAKE_TOMBSTONE_KEPT_UNREADABLE: an unreadable process keeps its tombstone (A8)"),
    # Lane 1129-wake: re-pointed from the owner grant's home scope to the stop's: same intent, the opt-out is per (thread, home).
    Witness("q1109-owner-grant-thread-only", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("private bool StoppedLocked(Guid thread, string home) => stopped.Any(s => s.Thread == thread && SameHome(s.Home, home));",
              "private bool StoppedLocked(Guid thread, string home) => stopped.Any(s => s.Thread == thread);", 1),),
            "CODEX_WAKE_STOP_SCOPE_TWO_HOMES: a stop of (T, homeB) stops T only while its holder is in homeB, never in homeA"),
    Witness("q1109-outstanding-ignored", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("receipt.UpdatedAt > since && CodexQueueAdapter.Outstanding(receipt.Status, receipt.Reason));",
              "receipt.UpdatedAt > since && receipt.Status == MessageStatus.Held);", 1),),
            "CODEX_WAKE_OUTSTANDING_COALESCES: a second message within 10 minutes of an unacknowledged wake is deferred"),
    Witness("q1109-reader-waiting-ignored", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('if (store.IsListening(message.Recipient)) return Deferred("codex_wake_reader_waiting");', "_ = store.IsListening(message.Recipient);", 1),),
            "CODEX_WAKE_READER_WAITING: an active incoming wait starts nothing and the waiter still gets the message"),
    Witness("q1109-holder-engine-unchecked", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("!SameEngine(holding.Holder!, row.Engine) || ", "", 1),),
            "CODEX_WAKE_HOLDER_RECHECK: a holder replaced between pass and attempt starts nothing, codex_wake_not_loaded"),
    Witness("q1109-late-lease-kept", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("if (task.IsCompletedSuccessfully) task.Result.Image?.Dispose();", "if (task.IsCompletedSuccessfully) _ = task.Result.Image;", 1),),
            "CODEX_WAKE_LATE_PREFLIGHT_DISPOSED: a lease that arrives after the attempt gave up is disposed and never runs (A10)"),
    Witness("q1109-meta-any-case", Q1109_ADAPTER, "worker", Q1109_GROUP,
            ((' ||\n            !string.Equals(thread.ToString("D"), text, StringComparison.Ordinal)) return null;', ") return null;", 1),),
            "CODEX_WAKE_META_THREAD_CANONICAL: only a canonical lowercase non-empty threadId in _meta is read"),
    Witness("q1109-desktop-as-code", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('        if (engine.Host != CodexEngineHost.Code) return "desktop_gated";\n', "", 1),),
            "CODEX_WAKE_DESKTOP_GATED: a desktop_engine holder lists Receive and Reply only"),
    Witness("q1109-route-without-ok", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('if (check.Route is not (CodexEnrollmentRoute.DirectHttp or CodexEnrollmentRoute.StdioBridge) || check.Reason != "ok")',
              "if (check.Route is not (CodexEnrollmentRoute.DirectHttp or CodexEnrollmentRoute.StdioBridge))", 1),),
            "CODEX_WAKE_ROUTE_NOT_ENOUGH: a wrong holder, a rejected image, or a route without ok verifies nothing on DirectHttp"),
    # A13: an elevated worker's refusal is counted under its own cause, not folded into image_unverified.
    Witness("q1109-elevation-folded", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("        WorkerElevated, WorkerElevationUnknown, HomeUnverified, WorkingDirectoryUnverified];",
              "        HomeUnverified, WorkingDirectoryUnverified];", 1),),
            "CODEX_WAKE_WORKER_ELEVATED_DEFERS: an elevated worker launches nothing, the mail stays pullable and the cause is counted (A13) worker_elevated"),
    # DESIGN 1.6 item 6: a send to a Codex row without WakeIdle states the limitation (SendAdvisoryChecks; --advisory-kinds-only
    # 6 -> 7, measured).
    Witness("q1109-receive-only-advisory-dropped", TOOLS, "worker", ("--advisory-kinds-only",),
            (("        else if (CodexUnwakeable(receipt.Message.Recipient)) blocks.Add(new TextContentBlock { Text = CodexReceiveOnlyAdvisory });\n", "", 1),),
            "CODEX_WAKE_RECEIVE_ONLY_ADVISORY: a send to a Codex row without WakeIdle says the chat cannot be woken; wakeable rows and mailboxes do not"),
)
WITNESSES = WITNESSES + LANE_1109_Q_WITNESSES
# Integration 1201-ab1114: 123 at 84f82dc2, +8 on master (131 at ba19c07c: thread report, one-pass lease) and +16 on
# lane/1201-fbbroker (139 at 8beb1d99: census completeness, lock-directory pages), so 147 merged.
EXPECTED_COUNTS.update({("worker", Q1109_GROUP): 147})
WITNESSES += (
    Witness("thread-report-enrolls", "tools/AgentBroker.Worker/McpActivityTracker.cs", "worker", Q1109_GROUP,
            (("        else if (runtime?.CodexQueue is { } queue && LocalContext(context) is { } callContext &&",
              "        if (runtime?.CodexQueue is { } queue && LocalContext(context) is { } callContext &&", 1),),
            "CODEX_THREAD_REPORT_READ_ONLY: the exact verified chat reports its inbox and wake without enrollment, grants or notices"),
    Witness("thread-report-borrows-observation", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", Q1109_GROUP,
            (("LastDiscoveryTrace?.FirstOrDefault(item => item.SessionId == SessionIdOf(thread))",
              "LastDiscoveryTrace?.FirstOrDefault()", 1),),
            "CODEX_THREAD_REPORT_UNKNOWN: an unobserved thread and missing or mismatched call metadata grant no identity"),
    Witness("thread-report-drops-refusal", "tools/AgentBroker.Worker/BrokerTools.CodexEligibility.cs", "worker", Q1109_GROUP,
            (('reportOnly: true).Result', 'reportOnly: true).Verified ? "ok" : "unknown"', 1),),
            "CODEX_THREAD_REPORT_REFUSAL: whoami preserves its refusal and points to the exact caller evidence independently of the directory row"),
    Witness("thread-report-desktop-as-unavailable", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", Q1109_GROUP,
            (('(false, "desktop_gated") => "unsupported"', '(false, "desktop_gated") => "unavailable"', 1),),
            "CODEX_THREAD_REPORT_DESKTOP: a gated Desktop chat can receive mail and its wake is reported as unsupported"),
    Witness("thread-report-disabled-as-unknown", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", Q1109_GROUP,
            (('(false, "switch_off" or "stopped") => "disabled"', '(false, "stopped") => "disabled"', 1),),
            "CODEX_THREAD_REPORT_DISABLED: a disabled wake switch leaves the exact chat listed and able to receive"),
    Witness("queue-lease-carries-forever", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", Q1109_GROUP,
            (("previous.TryGetValue(thread, out var kept) && kept.Unreached == 0", "previous.TryGetValue(thread, out var kept)", 1),),
            "CODEX_QUEUE_LEASE_ONE_PASS: only the first unreached pass carries the same incarnation, recovery resets the allowance and the other row stays renewed"),
    Witness("queue-lease-report-only", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", Q1109_GROUP,
            (("                        sessions.Add(Session(carried));\n", "", 1),),
            "CODEX_QUEUE_LEASE_ONE_PASS: only the first unreached pass carries the same incarnation, recovery resets the allowance and the other row stays renewed"),
    Witness("queue-lease-multi-chat-diagnostic", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", Q1109_GROUP,
            (('if (unreached > 0) result.Add(new("codex_lock_query_unreached"', 'if (unreached > 0 && listing.Threads.Count == 1) result.Add(new("codex_lock_query_unreached"', 1),),
            "CODEX_QUEUE_LEASE_DIAGNOSTIC: timestamped discovery events record when the lock query first misses a chat and when it reaches it again"),
    Witness("queue-lease-overstates-carry", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", Q1109_GROUP,
            (("A previously resolved chat keeps its row on the first consecutive miss.", "Each chat keeps its row for one more pass.", 1),),
            "CODEX_QUEUE_LEASE_DESCRIPTION: a first sighting with no lock result does not claim the chat has a retained row"),
)
_wait_source = "src/AgentBroker.Core/BrokerStore.WaitingMail.cs"
_wait_group = ("--waiting-mail-only",)
WITNESSES += (
    Witness("queued-codex-early", _wait_source, "core", _wait_group,
            (("clock.GetElapsedTime(since) < WaitingMailPolicy.NoticeAfter", "clock.GetElapsedTime(since) < (queued ? TimeSpan.Zero : WaitingMailPolicy.NoticeAfter)", 1),),
            "WAITING_CODEX_QUEUE_BEFORE_DUE"),
    Witness("queued-codex-claims-busy", _wait_source, "core", _wait_group,
            (("seconds for a recipient acknowledgement", "seconds while its recipient was Busy", 1),),
            "WAITING_CODEX_QUEUE_ADVISORY"),
    Witness("queued-codex-other-adapter", _wait_source, "core", _wait_group,
            ((' && target.Adapter == "codex-native" &&\n', ' &&\n', 1),), "WAITING_CODEX_QUEUE_EXACT_claude-native"),
    Witness("queued-codex-other-submission", _wait_source, "core", _wait_group,
            (('receipt is { Status: MessageStatus.Submitted, Reason: "codex_wake_queued" }', 'receipt.Status == MessageStatus.Submitted', 1),),
            "WAITING_CODEX_QUEUE_EXACT_codex-native"),
    Witness("queued-codex-policy-retains-clock", _wait_source, "core", _wait_group,
            (("                observation.QueuedWakeTimestamp = null;", "                _ = observation.QueuedWakeTimestamp;", 1),),
            "WAITING_CODEX_QUEUE_POLICY_RESETS_CLOCK"),
    Witness("queued-codex-restart-stays-submitted", STORE, "core", _wait_group,
            (("return receipt.Status is MessageStatus.Submitting or MessageStatus.Submitted\n",
              'return receipt.Status == MessageStatus.Submitting || receipt.Status == MessageStatus.Submitted && receipt.Reason != "codex_wake_queued"\n', 1),),
            "WAITING_CODEX_QUEUE_RESTART_ENDS"),
)
_peer_receipts = ("--peer-receipt-only",)
_paired_admission = ("--paired-admission-only",)
_clock_limit = "fromPeer ? MaximumPeerClockLead : TimeSpan.FromMinutes(1)"
WITNESSES += (
    Witness("peer-clock-original-minute", STORE, "core", _peer_receipts,
            ((_clock_limit, "TimeSpan.FromMinutes(1)", 1),),
            "PEER_CLOCK_LEAD_ACCEPTED: five minutes ahead preserves the original message and same-id retry"),
    Witness("peer-clock-local-relaxed", STORE, "core", _peer_receipts,
            ((_clock_limit, "MaximumPeerClockLead", 1),),
            "PEER_CLOCK_LOCAL_BOUND: a local caller five minutes ahead is still refused"),
    Witness("peer-clock-boundary", STORE, "core", _peer_receipts,
            (("m.CreatedAt - now > maximumLead", "m.CreatedAt - now >= maximumLead", 1),),
            "PEER_CLOCK_LEAD_BOUND: ten minutes is accepted and one tick beyond it is refused before admission"),
    Witness("peer-clock-wire-minute", STORE, "network", _paired_admission,
            ((_clock_limit, "TimeSpan.FromMinutes(1)", 1),),
            "PAIRED_CLOCK_FORWARD: real paired TLS preserves one message across a five-minute clock difference and retry"),
    Witness("peer-clock-wire-drop-reason", "tools/AgentBroker.Worker/Federation/PeerAdmissionRefusal.cs", "network", _paired_admission,
            ((" or AgentBroker.Core.PeerReceiptPolicy.SenderClockAhead", "", 1),),
            "PAIRED_CLOCK_REFUSAL: excessive clock lead returns a specific terminal refusal to the sending broker"),
)
EXPECTED_COUNTS.update({("core", _peer_receipts): 39, ("network", _paired_admission): 32})

# Wake diagnostics controls alter only the failure labels or how their counts are displayed.
WAKE_CAUSE_CASES = (
    ("file-open", "CodexImageFile", V1109_GROUP,
     'throw new CodexImageObservationException(FileOpenReason(error));',
     'throw new CodexImageObservationException("image_file_open_failed");',
     "CODEX_WAKE_MISSING_PROGRAM_FILE: a missing fixture is refused at file open"),
    ("held-path", "CodexImageFile", V1109_GROUP,
     'throw new CodexImageObservationException("image_held_path_failed");',
     'throw new CodexImageObservationException("image_file_open_failed");',
     "CODEX_WAKE_HELD_PATH_REASON: a file that opened but failed the held-path check has its own refusal"),
    ("signature-error", "CodexEngineImage", V1109_GROUP,
     'failure = "image_signature_check_failed";', 'failure = "image_check_failed";',
     "CODEX_WAKE_SIGNATURE_ERROR: a verifier exception returns a fixed refusal"),
    ("timeout", "CodexQueueAdapter", Q1109_GROUP,
     'TimeoutException => "image_check_timeout",', 'TimeoutException => "image_check_failed",',
     "CODEX_WAKE_ACQUIRE_EXCEPTION_image_check_timeout: a faulted preflight produces the fixed reason"),
    ("pane", "CodexQueueAdapter", Q1109_GROUP,
     '"image_process_query_failed" => "process details unavailable",',
     '"image_process_query_failed" => "program not checked",',
     "CODEX_WAKE_IMAGE_REASON_image_process_query_failed: the pane and event explain refusal while mail stays readable"),
    ("status-length", "CodexQueueAdapter", Q1109_GROUP,
     "if (next.Length >= AdapterDiscoveryDiagnostic.MaximumDescriptionLength)", "if (next.Length >= 2048)",
     "CODEX_WAKE_COMPLETE_REASON_COUNTS: every group fits the actual status formatter when several causes coexist"),
)
WITNESSES += tuple(
    Witness("wakecause-" + name, "tools/AgentBroker.Worker/Adapters/" + file + ".cs",
            "worker", group, ((original, mutant, 1),), label)
    for name, file, group, original, mutant, label in WAKE_CAUSE_CASES
)
# ---- lane 1109-q ---- round 2, Codex's recheck of be9d2502: retry rows only for stops that removed a grant. 86 -> 87, measured.
LANE_1109_Q_ROUND2E_WITNESSES = (
    Witness("q1109-r7-phantom-retry-row", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("if ((removed > 0 || !already) && !unsavedRevocations.Any(", "if (!unsavedRevocations.Any(", 1),),
            "CODEX_WAKE_RETRY_ROWS_ONLY_FOR_REAL_STOPS: while saves fail, stopping a chat whose stop is already saved adds no retry row and a repeated stop keeps one 2"),
)
WITNESSES = WITNESSES + LANE_1109_Q_ROUND2E_WITNESSES
# ---- lane 1109-q ---- round 2: Codex's review of round 1 (R1, R2), the owner's route over the control pipe, the retired router
# and the end-to-end HTTP path. --codex-engine-queue-only 60 -> 73, measured.
Q1109_WORKER_APP = "tools/AgentBroker.Worker/WorkerApplication.cs"
Q1109_CONTROL = "tools/AgentBroker.Worker/LocalControlServer.cs"
Q1109_FILTER = "tools/AgentBroker.Worker/McpActivityTracker.cs"
LANE_1109_Q_ROUND2_WITNESSES = (
    Witness("q1109-r1-null-element-throws", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("g is not null && g.Thread", "g!.Thread", 4),
             ("catch (Exception error) when (error is not OutOfMemoryException)",
              "catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)", 1)),
            "CODEX_WAKE_GRANTS_FILE_NEVER_STOPS_START: null rows in each list, a 2 MiB file, a wrong-typed member, a folder or a locked file leave grants unavailable without a throw; a missing file starts empty (R1) NullReferenceException,NullReferenceException,NullReferenceException,unavailable,unavailable,unavailable,unavailable"),
    Witness("q1109-r1-size-unchecked", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("var document = bytes.Length > MaximumFileBytes ? null : JsonSerializer.Deserialize<GrantDocument>(bytes, Json);",
              "var document = JsonSerializer.Deserialize<GrantDocument>(File.ReadAllBytes(path), Json);", 1),),
            "CODEX_WAKE_GRANTS_FILE_NEVER_STOPS_START: null rows in each list, a 2 MiB file, a wrong-typed member, a folder or a locked file leave grants unavailable without a throw; a missing file starts empty (R1) unavailable,unavailable,unavailable,available,unavailable,unavailable,unavailable"),
    Witness("q1109-r2-unsaved-grant-kept", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("            automatic = previous; // R2: nothing is live that a restart would not also see\n", "", 1),),
            "CODEX_WAKE_GRANT_SAVE_FAILURE_REPORTED: a grant, an owner grant and a revocation that cannot be saved report not_saved and nothing stays live (R2) not_saved/not_saved/not_saved"),
    Witness("q1109-r2-unsaved-revoke-reported-saved", Q1109_GRANTS, "worker", Q1109_GROUP,
            (('            revocationUnsaved = true;\n            return new(removed, "not_saved");', '            return new(removed, "saved");', 1),),
            "CODEX_WAKE_GRANT_SAVE_FAILURE_REPORTED: a grant, an owner grant and a revocation that cannot be saved report not_saved and nothing stays live (R2) not_saved/not_saved/saved"),
    Witness("q1109-r2-delete-file-on-failure", Q1109_GRANTS, "worker", Q1109_GROUP,
            (('            revocationUnsaved = true;\n            return new(removed, "not_saved");',
              '            revocationUnsaved = true;\n            try { File.Delete(path!); } catch (IOException) { }\n            return new(removed, "not_saved");', 1),),
            "CODEX_WAKE_FAILED_SAVE_KEEPS_BYTES: after failed saves the previous document is on disk byte for byte, and the store says the revocation is unsaved (R2)"),
    Witness("q1109-router-constructed", Q1109_WORKER_APP, "worker", Q1109_GROUP,
            (("        if (options.EnableCodexNativeDiscovery) adapters.Add(new CodexQueueAdapter(",
              "        if (options.EnableCodexNativeDiscovery) adapters.Add(new CodexNativeAdapter(options.EnableCodexPeerMessages));\n"
              "        if (options.EnableCodexNativeDiscovery && options.Name.Length == 0) adapters.Add(new CodexQueueAdapter(", 1),),
            "CODEX_WAKE_ROUTER_NOT_CONSTRUCTED: CreateNativeAdapters builds the queue adapter for codex-native, never the router adapter, even with the old switch on and a broken grants file"),
    Witness("q1109-whoami-ignores-call", TOOLS, "worker", Q1109_GROUP,
            (("runtime.CodexQueue?.AddressOf(verified as Adapters.CodexCallIdentity) is { } codexAddress",
              "runtime.CodexQueue?.AddressOf(null) is { } codexAddress", 1),),
            "CODEX_WAKE_E2E_WHOAMI_VERIFIED: whoami over HTTP with _meta.threadId and ok evidence returns that chat's row"),
    Witness("q1109-thread-from-arguments", Q1109_FILTER, "worker", Q1109_GROUP,
            (("Adapters.CodexQueueAdapter.MetadataThread(context.Params?.Meta) is { } thread &&",
              "Adapters.CodexQueueAdapter.MetadataThread(context.Params?.Meta ?? (context.Params?.Arguments is { } mutantArguments && "
              "mutantArguments.TryGetValue(\"threadId\", out var mutantThread) ? new System.Text.Json.Nodes.JsonObject { [\"threadId\"] = mutantThread.GetString() } : null)) is { } thread &&", 1),),
            "CODEX_WAKE_E2E_ARGUMENT_THREAD_IGNORED: a thread only in the arguments, or no thread at all, identifies nothing"),
    # Lane 1129-wake: the owner's grant became Wake this chat again (codex-wake-allow); re-pointed, same intent.
    Witness("q1109-control-grant-ignored", Q1109_CONTROL, "worker", Q1109_GROUP,
            (("if (allowing.AllowStopped(request.Id) is { Outcome: not \"saved\" } refusedAllow)",
              "if (allowing.AllowStopped(Guid.Empty) is { Outcome: \"never\" } refusedAllow)", 1),),
            "CODEX_WAKE_ALLOW_CONTROL: the control pipe wakes a stopped chat again, saved for a restart, and an unknown stop id is refused"),
    Witness("q1109-control-revoke-ignored", Q1109_CONTROL, "worker", Q1109_GROUP,
            (("if (revoking.RevokeOwner(request.Id, revokeHome) is { Outcome: not \"saved\" } unsavedRevoke)",
              # Round 2: draft 2 removed AllowOwner, so this mutant names RevokeGrant(thread), which matches no saved id: same intent.
              "if (revoking.RevokeGrant(request.Id) is { Outcome: \"never\" } unsavedRevoke)", 1),),
            "CODEX_WAKE_OWNER_REVOKE_CONTROL: stopping over the control pipe lists the stop, removes the grant, and the next MCP call does not re-create one"),
    Witness("q1109-owner-grant-from-mcp", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("string recorded = grants.RecordAutomatic(identity.Thread, identity.Target!.CodexHome, identity.Target.Engine, clock.GetUtcNow());",
              "string recorded = grants.GrantOwner(identity.Thread, identity.Target!.CodexHome, clock.GetUtcNow()).Outcome == \"saved\" ? \"granted\" : \"unavailable\";", 1),),
            "CODEX_WAKE_OWNER_GRANT_MCP_NEVER: an MCP call's grant is automatic, never an owner grant DirectHttp"),
)
WITNESSES = WITNESSES + LANE_1109_Q_ROUND2_WITNESSES
# ---- lane 1109-q ---- round 2, Codex's full review (R1 and R2 extra, R4, F1) and A15. --codex-engine-queue-only 73 -> 81, measured.
LANE_1109_Q_ROUND2B_WITNESSES = (
    Witness("q1109-r1-exists-hides-error", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }",
              "catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return null; }", 1),),
            "CODEX_WAKE_GRANTS_FILE_NEVER_STOPS_START: null rows in each list, a 2 MiB file, a wrong-typed member, a folder or a locked file leave grants unavailable without a throw; a missing file starts empty (R1) unavailable,unavailable,unavailable,unavailable,unavailable,available,unavailable"),
    Witness("q1109-r2-recovery-grant-again", Q1109_ADAPTER, "worker", Q1109_GROUP,
            # Re-pointed by lane 1129-wake (Codex review finding 2: restore or repair with wake off, never delete): same intent.
            (("The saved Codex wake stops could not be read, so no Codex chat is woken. Turn off Wake idle Codex chats, restore codex-wake-grants.json from a backup or repair it, then restart AgentBroker. Deleting it forgets every stop.",
              "The saved Codex wake grants could not be read; no chat is woken until they are granted again.", 1),),
            "CODEX_WAKE_RECOVERY_TEXT: an unsaved revocation and an unreadable file each name their own recovery, never granting again (R2)"),
    Witness("q1109-r4-preflight-home-unscoped", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("new ImageKey(engine.Pid, engine.CreationFileTime, image, HomeKey(home))", "new ImageKey(engine.Pid, engine.CreationFileTime, image, \"\")", 1),
             ("imageReuse.Remove(new(engine.Pid, engine.CreationFileTime, image, HomeKey(home)));", "imageReuse.Remove(new(engine.Pid, engine.CreationFileTime, image, \"\"));", 1)),
            "CODEX_WAKE_PREFLIGHT_SCOPED_BY_HOME: a check that passed for home A never stands in for home B on the same engine, in either order (R4) A-first:AB,B-first:A-"),
    # q1109-r4-unverified-home-grantable RETIRED by lane 1129-wake: owner grants are no longer made, so there is no grant to keep
    # out of an unverified home; Wake this chat again only ends an opt-out. The rest of R4 keeps its witnesses above and below.
    Witness("q1109-f1-accounting-unpruned", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("                foreach (var pair in threadLaunches.ToArray())\n                {\n                    pair.Value.RemoveAll(at => clock.GetElapsedTime(at, now) >= hour);\n"
              "                    if (pair.Value.Count == 0) threadLaunches.Remove(pair.Key);\n                }",
              "                foreach (var idle in threadLaunches.Where(pair => pair.Value.Count == 0).Select(pair => pair.Key).ToArray()) threadLaunches.Remove(idle);", 1),),
            "CODEX_WAKE_ACCOUNTING_RECLAIMED: thousands of one-off threads leave the accounting map bounded while a live reservation still holds (F1) 1100"),
    Witness("q1109-a15-busy-forgets-reuse", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("if (!Busy(check.Reason)) ForgetImage(row.Engine, row.Image, row.Home);", "ForgetImage(row.Engine, row.Image, row.Home);", 1),),
            "CODEX_WAKE_BUSY_IS_NO_VERDICT: image_check_busy defers, forgets no reuse, keeps a row's wake and counts no cause (A15)"),
    Witness("q1109-a15-busy-counted", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("                if (Busy(cause)) { eligible = previousRows.TryGetValue(address, out var before) && before.Eligible; cause = eligible ? null : cause; }\n"
              "                else if (cause is not null && queueWake)", "                if (cause is not null && queueWake)", 1),),
            "CODEX_WAKE_BUSY_IS_NO_VERDICT: image_check_busy defers, forgets no reuse, keeps a row's wake and counts no cause (A15)"),
    Witness("q1109-a15-self-image-dropped", Q1109_ADAPTER, "worker", Q1109_GROUP,
            # Re-pointed after r6: removing the only write left the field never assigned (CS0649); the mutant never matches instead.
            (("if (reason == CodexLaneVReasons.WorkerImageUnverified) workerImageUnverified = true;",
              "if (reason == CodexLaneVReasons.WorkerImageUnverified + \"_mutant\") workerImageUnverified = true;", 1),),
            "CODEX_WAKE_WORKER_IMAGE_UNVERIFIED: the worker-image refusal reaches the pane's view (A15)"),
)
WITNESSES = WITNESSES + LANE_1109_Q_ROUND2B_WITNESSES
# ---- lane 1109-q ---- round 2, Codex's interim review of a8b40ae0 (R2 writer limits, R5). --codex-engine-queue-only 81 -> 83, measured.
LANE_1109_Q_ROUND2C_WITNESSES = (
    Witness("q1109-r2-save-unbounded", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("        if (bytes.Length > MaximumFileBytes) return false;\n", "", 1),),
            "CODEX_WAKE_SAVE_ADMITS_WHAT_RESTART_READS: grants up to the 1 MiB bound round-trip a restart and the next is refused at save time (R2) 256"),
    Witness("q1109-r5-grant-id-ignores-home", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('+ "|" + HomeKey(home))).AsSpan(0, 16));', ')).AsSpan(0, 16));', 1),),
            "CODEX_WAKE_ORPHAN_STOP_ALLOWED: a stop whose home left the settings is ended by its own id; the same chat's stop in the other home stays (R5)"),
)
WITNESSES = WITNESSES + LANE_1109_Q_ROUND2C_WITNESSES
# ---- lane 1109-q ---- round 2, Codex's review of 7e77a8cb (R6, R7, F1 minor). --codex-engine-queue-only 83 -> 86, measured.
LANE_1109_Q_ROUND2D_WITNESSES = (
    Witness("q1109-r6-target-ignores-unverified", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("        if (query.UnverifiedHomes?.Contains(holding.HomeIndex) == true) return null;\n", "", 1),),
            "CODEX_WAKE_HOME_UNVERIFIED_AT_LAUNCH: a home that stops being verified after the pass or after the preflight launches nothing (R6) "
            "before-gate-6:codex_wake_queued:1,before-gate-8:codex_wake_queued:1"),
    # F-A53 (integration 1201-ab1114): dropping the whole unsaved-stop row also emptied the retry-row count, so since
    # 0bf9eab6 the mutant failed CODEX_WAKE_RETRY_ROWS_ONLY_FOR_REAL_STOPS first. Narrowed: the row stays listed as not
    # saved but loses the id the owner retries it by, which only the R7 check reads.
    Witness("q1109-r7-unsaved-not-listed", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('"revocation_not_saved", null, GrantIdOf(pair.Thread, pair.Home))))', '"revocation_not_saved", null, Guid.Empty)))', 1),),
            "CODEX_WAKE_UNSAVED_REVOKE_RETRY: a stop that could not be saved stays listed, is retried by its id, and after the retry and a restart the grant stays gone (R7)"),
    Witness("q1109-f1-capped-entry", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (("            if (globalLaunches.Count >= GlobalHourly) return null; // before any per-thread entry exists (F1)\n", "", 1),),
            "CODEX_WAKE_CAPPED_RESERVE_LEAVES_NO_ENTRY: a reservation refused by the global cap leaves no per-thread entry behind (F1)"),
)
WITNESSES = WITNESSES + LANE_1109_Q_ROUND2D_WITNESSES
# ---- lane 1109-q ---- round 4, DOCS-AUDIT-1109: the card, whoami and send say what a Codex row really is. Each case puts back
# the false text the audit named, within the card's 2,048 characters and its 512-character opening. --instructions-only 23 -> 24.
LANE_1109_Q_ROUND4_WITNESSES = (
    Witness('q1109-r4-card-wakeidle-gate-restored', CARD, 'worker', ('--instructions-only',),
            (('use a native Receive row or stable mailbox.', 'use a native Receive+WakeIdle row or mailbox.', 1),),
            'CARD_CAPABILITY_GATE: no mailbox for a native row with Receive, WakeIdle or not; a row without Receive registers one; Codex tries whoami, then CODEX_THREAD_ID'),
    Witness('q1109-r4-card-idle-wake-guarantee-restored', CARD, 'worker', ('--instructions-only',),
            (('Presence: 1 min/call (chain 25s waits); ', 'Native idle wake needs no mailbox or heartbeat; ', 1),),
            'CARD_WHOAMI_FIRST: WakeIdle only requests an idle turn, so active turns and rows without WakeIdle read their exact inbox'),
    Witness('q1109-r4-whoami-codex-refused-restored', 'tools/AgentBroker.Worker/BrokerTools.cs', 'worker', ('--instructions-only',),
            (("A Codex caller gets its codex: row only from this call's own verified identity: ", "A Codex caller gets no_native_session, "
              "because one Codex server hosts many chats; otherwise this call's own verified identity: ", 1),),
            'CARD_CODEX_ROW_DESCRIPTIONS: tools/list says a Codex call gets its row only from its own verified identity, a Receive row without WakeIdle still takes mail and replies, and send names the Codex advisory'),
    Witness('q1109-r4-whoami-receive-only-observation', 'tools/AgentBroker.Worker/BrokerTools.cs', 'worker', ('--instructions-only',),
            (('A row without Receive is observation-only and cannot take replies', 'A row without them is observation-only and cannot take replies', 1),),
            'CARD_CODEX_ROW_DESCRIPTIONS: tools/list says a Codex call gets its row only from its own verified identity, a Receive row without WakeIdle still takes mail and replies, and send names the Codex advisory'),
    Witness('q1109-r4-send-codex-advisory-omitted', 'tools/AgentBroker.Worker/BrokerTools.cs', 'worker', ('--instructions-only',),
            ((', and a codex: row with Receive but no WakeIdle only if that chat reads its own row', '', 1),),
            'CARD_CODEX_ROW_DESCRIPTIONS: tools/list says a Codex call gets its row only from its own verified identity, a Receive row without WakeIdle still takes mail and replies, and send names the Codex advisory'),
)
WITNESSES = WITNESSES + LANE_1109_Q_ROUND4_WITNESSES
# ---- lane 1129-wake ---- N-codex-wake-default-on-01: every eligible chat is wakeable with no grant; the owner's Stop waking is
# a durable opt-out keyed by thread and home. --codex-engine-queue-only 87 -> 96 (draft 1) -> 101 (draft 2) -> 102 (round 3), measured.
LANE_1129_WAKE_WITNESSES = (
    Witness("w1129-grant-required-again", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('        if (grants.IsStopped(thread, home)) return "stopped";',
              '        if (grants.IsStopped(thread, home) || !grants.View(now).Owner.Any(g => g.Thread == thread)) return "stopped";', 1),),
            "CODEX_WAKE_ELIGIBLE_ROW: a VS Code chat with no grant and the switch on lists Receive, Reply, WakeIdle and NativeIdleGuard (lane 1129-wake)"),
    Witness("w1129-stopped-cause-unnamed", Q1109_ADAPTER, "worker", Q1109_GROUP,
            (('        "stopped" => "stopped",\n', "", 1),),
            "CODEX_WAKE_STOPPED_NOT_WOKEN: a stopped chat has no WakeIdle, is listed as stopped, starts nothing and keeps its mail readable"),
    Witness("w1129-prune-takes-stops", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("            var keptTombstones = tombstones.Where(t => Alive(t.Pid, t.Created)).ToList();\n",
              "            var keptTombstones = tombstones.Where(t => Alive(t.Pid, t.Created)).ToList();\n            if (live.Count == 0 && unreadable.Count == 0) stopped.Clear();\n", 1),),
            "CODEX_WAKE_STOP_SURVIVES_PRUNE_AND_RESTART: a stop outlives engine-exit pruning, a worker restart and a new engine, and enrolment records nothing"),
    Witness("w1129-allow-keeps-stop", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("            int removed = stopped.RemoveAll(s => s.Thread == thread && SameHome(s.Home, home));\n",
              "            int removed = stopped.Count(s => s.Thread == thread && SameHome(s.Home, home));\n", 1),),
            # Round 2: an allow that leaves the stop is first seen by REVOKE_STICKS's wake-again leg (EnrollmentAsync runs before
            # the default-on checks); re-pointed to that check, which names the same defect.
            "CODEX_WAKE_REVOKE_STICKS: after Wake this chat again the chat enrols by its own call"),
    Witness("w1129-unsaved-allow-kept", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("            (stopped, tombstones) = (previousStopped, previousTombstones);\n", "", 1),),
            "CODEX_WAKE_ALLOW_UNSAVED_UNDONE: a wake-again that cannot be saved leaves the chat stopped, in memory and after a restart"),
    Witness("w1129-stop-bound-unchecked", Q1109_GRANTS, "worker", Q1109_GROUP,
            (('            if (!already && stopped.Count >= MaximumStopped) return new(0, "full");\n', "", 1),),
            "CODEX_WAKE_STOP_BOUND: 256 stops round-trip a restart; the next new stop is refused as full and nothing is evicted"),
    Witness("w1129-tombstones-not-migrated", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("            else if (tombstones.Count > 0)", "            else if (tombstones.Count > 0 && false)", 1),),
            "CODEX_WAKE_TOMBSTONE_MIGRATES: a 1.10.9 file's revoked chat stays stopped and a chat it never stopped is wakeable"),
    # Draft 2, Codex review of draft 1 (findings 1, 5 and 6).
    Witness("w1129-legacy-truncated", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("stopped = tombstones.GroupBy(t => (t.Thread, CodexQueueAdapter.HomeKey(t.Home)))",
              "stopped = tombstones.Take(MaximumStopped).GroupBy(t => (t.Thread, CodexQueueAdapter.HomeKey(t.Home)))", 1),),
            "CODEX_WAKE_LEGACY_257_PAIRS: every distinct 1.10.9 pair loads, a new stop is full, and the oldest survives prune and restart"),
    Witness("w1129-legacy-tombstones-kept", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("                tombstones = [];\n                migrationUnsaved = !Save();", "                migrationUnsaved = !Save();", 1),),
            "CODEX_WAKE_LEGACY_NEAR_BYTE_CAP: a 1.10.9 file near 1 MiB migrates every pair and its new form is no larger"),
    Witness("w1129-migration-unsaved-ignored", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("                migrationUnsaved = !Save();", "                Save();", 1),),
            "CODEX_WAKE_MIGRATION_SAVE_FAILS: an unsaved migration wakes nothing, says how to recover, and the next start migrates the kept file"),
    Witness("w1129-failed-allow-drops-retry", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("            if (removed == 0 && tombstones.Count == previousTombstones.Count && !revocationUnsaved && !migrationUnsaved) return new(0, \"saved\");\n",
              "            if (removed == 0 && tombstones.Count == previousTombstones.Count && !revocationUnsaved && !migrationUnsaved) return new(0, \"saved\");\n            unsavedRevocations.Clear();\n", 1),),
            "CODEX_WAKE_ALLOW_UNSAVED_KEEPS_EVERY_STOP: a failed allow keeps every stop, saved or not, and the unsaved one stays listed"),
    Witness("w1129-allow-by-index", Q1109_CONTROL, "worker", Q1109_GROUP,
            (('case CodexWakeControl.Allow when request.Id != Guid.Empty && request.HomeIndex is null:', 'case CodexWakeControl.Allow when request.Id != Guid.Empty:', 1),),
            "CODEX_WAKE_ALLOW_BY_ID_ONLY: wake again by thread and home index is refused, so a stale list never allows another pair"),
    Witness("w1129-empty-stops-written", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("Stopped = stopped.Count == 0 ? null : stopped.Select(", "Stopped = stopped.Select(", 1),),
            "CODEX_WAKE_ROLLBACK_1109_READER: the 0dcb3995 reader accepts a file with no stops, refuses one with stops without writing, and 1.10.10 reads every stop after"),
    # Round 5, Codex's second code review (H2): the worker confirms each change with its own code.
    Witness("w1129-stop-unconfirmed", Q1109_CONTROL, "worker", Q1109_GROUP,
            (('"The revocation was not saved.");\n                return new(true, CodexWakeControl.Stopped, Snapshot());\n            // R5 and R7',
              '"The revocation was not saved.");\n                return new(true, "ok", Snapshot());\n            // R5 and R7', 1),),
            "CODEX_WAKE_OWNER_REVOKE_CONTROL: stopping over the control pipe lists the stop, removes the grant, and the next MCP call does not re-create one"),
    Witness("w1129-allow-unconfirmed", Q1109_CONTROL, "worker", Q1109_GROUP,
            (("                return new(true, CodexWakeControl.Allowed, Snapshot());\n", "                break;\n", 1),),
            "CODEX_WAKE_ALLOW_CONTROL: the control pipe wakes a stopped chat again, saved for a restart, and an unknown stop id is refused"),
    # Round 3, Codex code review finding 3: the cross-field invariant between a present stop list and the tombstones.
    Witness("w1129-contradictory-file-read", Q1109_GRANTS, "worker", Q1109_GROUP,
            (("            document.Tombstones.All(t => document.Stopped.Any(s => s!.Thread == t!.Thread && SameHome(s.Home!, t.Home!))));",
              "            document.Tombstones.Count >= 0);", 1),),
            "CODEX_WAKE_CONTRADICTORY_FILE_REFUSED: a stop list with a tombstone outside it wakes nothing and names the recovery; a consistent file and the empty file load"),
)
WITNESSES = WITNESSES + LANE_1129_WAKE_WITNESSES

DISCOVERY_STATUS_GROUP = ("--discovery-only",)
LOCAL_STATUS_GROUP = ("--local-snapshot-mapping-only",)
WITNESSES += (
    Witness("discovery-response-breaks-previous-client", "tools/AgentBroker.Worker/ControlProtocol.cs", "worker", LOCAL_STATUS_GROUP,
            (("CodexWakeView? CodexWake = null);", 'CodexWakeView? CodexWake = null, string DiscoveryState = "active");', 1),),
            "LOCAL_CONTROL_PREVIOUS_CLIENT: the pre-change client reads both discovery states over the private control pipe"),
    Witness("discovery-interface-error-overwritten", "tools/AgentBroker.Worker/Discovery/MdnsDiscovery.cs", "network", DISCOVERY_STATUS_GROUP,
            (('offlineStatus = "discovery_unavailable_manual_pairing_available";', 'offlineStatus = "discovery_waiting_for_private_lan";', 1),),
            "DISCOVERY_INTERFACE_ERROR: a failed interface read stays unavailable while manual pairing remains available"),
    Witness("discovery-status-drops-note", "tools/AgentBroker.Worker/LocalControlServer.cs", "worker", LOCAL_STATUS_GROUP,
            (("notes[ControlProtocol.PeerDiscoveryNoteKey] = discovery +", 'notes["discarded-discovery"] = discovery +', 1),),
            "LOCAL_CONTROL_DISCOVERY_STATUS: the status request survives an interface failure and reports discovery as unavailable"),
)
EXPECTED_COUNTS.update({("network", DISCOVERY_STATUS_GROUP): 20, ("worker", LOCAL_STATUS_GROUP): 7})

DNS_CACHE_GROUP = ("--dns-contract-only",)
WITNESSES += (
    Witness("discovery-ttl-uses-wall-time", "tools/AgentBroker.Worker/Discovery/MdnsDiscovery.cs", "network", DNS_CACHE_GROUP,
            (("entry.Ttl - clock.GetElapsedTime(entry.Received, now)", "entry.Ttl - (clock.GetUtcNow() - entry.Peer.SeenAt)", 1),),
            "DISCOVERY_TTL_FORWARD: advancing wall time leaves a one-second-old advertisement available"),
    Witness("discovery-ttl-evicts-by-original-lifetime", "tools/AgentBroker.Worker/Discovery/MdnsDiscovery.cs", "network", DNS_CACHE_GROUP,
            (("peers.MinBy(p => Remaining(p.Value, received))", "peers.MinBy(p => p.Value.Ttl)", 1),),
            "DISCOVERY_TTL_CAPACITY: a full cache evicts the advertisement with the shortest remaining lifetime"),
)
EXPECTED_COUNTS[("network", DNS_CACHE_GROUP)] = 7

# 1.10.10 MCP startup. The group exercises real stdio, owner-validated control pipes and a token-required worker.
STDIO_STARTUP_GROUP = ("--stdio-initialize-only",)
STDIO_STARTUP_SOURCE = "tools/AgentBroker.Worker/McpStdioBridge.cs"
WITNESSES += tuple(
    Witness("stdio-startup-" + case, STDIO_STARTUP_SOURCE, "worker", STDIO_STARTUP_GROUP, ((old, new, 1),), label)
    for case, old, new, label in (
        ("no-retry", "when (initializing && (error is WorkerUnreachableException",
         "when (!initializing && (error is WorkerUnreachableException",
         "STDIO_INITIALIZE_RECOVERS: the original initialize reaches the worker that started after its first discovery"),
        ("wrong-error", '(-32002, "AgentBroker could not reach', '(-32001, "AgentBroker could not reach',
         "STDIO_INITIALIZE_UNREACHABLE: an absent worker returns the original ID and startup-specific error inside the client budget"),
        ("over-budget", "InitializeTimeout = TimeSpan.FromSeconds(6)", "InitializeTimeout = TimeSpan.FromSeconds(12)",
         "STDIO_INITIALIZE_UNREACHABLE: an absent worker returns the original ID and startup-specific error inside the client budget"),
        ("refusal", '(-32003, "AgentBroker initialization was refused', '(-32002, "AgentBroker initialization was refused',
         "STDIO_INITIALIZE_REFUSED: an explicit control refusal is final and distinct from an outage"),
        ("replay-call", 'method.GetString() == "initialize"', 'method.GetString() is "initialize" or "tools/call"',
         "STDIO_CALL_SINGLE_ATTEMPT: a failed tool submission performs one discovery and keeps receipt guidance"),
    )
)
WITNESSES += (Witness("stdio-startup-drop-control", STDIO_STARTUP_SOURCE, "worker", STDIO_STARTUP_GROUP,
                      (("catch (IOException error) when (initializing)", "catch (IOException error) when (!initializing)", 1),),
                      "STDIO_INITIALIZE_DROPPED_CONTROL: a worker exit during discovery retries and returns the next worker's refusal"),)
EXPECTED_COUNTS[("worker", STDIO_STARTUP_GROUP)] = 12  # Includes the shared bridge event-stream check.

# Lane elevwake (owner decision 2026-12-01): a same-user ELEVATED VS Code Codex engine is a wake target, every other
# KernelProcessImage caller keeps the refusal (R3), and a -32003 bridge refusal names its substage (R6). Measured 23 checks.
ELEV_GROUP = ("--elevated-codex-only",)
ELEV_ENGINE = "tools/AgentBroker.Worker/Adapters/CodexEngineImage.cs"
ELEV_FILE = "tools/AgentBroker.Worker/Adapters/CodexImageFile.cs"
ELEV_EVIDENCE = "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs"
WITNESSES += tuple(
    Witness("elevwake-" + case, source, "worker", group, ((old, new, 1),), label)
    for case, source, group, old, new, label in (
        ("codex-open-refuses", ELEV_ENGINE, ELEV_GROUP,
         "try { return KernelProcessImage.OpenAllowingElevated(pid); }", "try { return new KernelProcessImage(pid); }",
         "R3_CODEX_ENGINE_OPEN_ADMITS_ELEVATED (CodexEngineImage.cs): the Codex engine and parent open admits an elevated process and says so"),
        ("claude-discovery-admits", "tools/AgentBroker.Worker/Adapters/ClaudeDiscoverySource.cs", ELEV_GROUP,
         "this(processId => new KernelProcessImage(processId))", "this(processId => KernelProcessImage.OpenAllowingElevated(processId))",
         "R3_CLAUDE_DISCOVERY_REFUSES_ELEVATED (ClaudeDiscoverySource.cs): Claude discovery still refuses an elevated process"),
        ("native-peer-admits", "tools/AgentBroker.ClaudeAdapter/WindowsNativePeerConnection.cs", ELEV_GROUP,
         "pid => new KernelProcessImage(pid)", "pid => KernelProcessImage.OpenAllowingElevated(pid)",
         "R3_NATIVE_PEER_REFUSES_ELEVATED (WindowsNativePeerConnection.cs): the Claude native peer connection still refuses an elevated process"),
        # Reworked after Codex A's review: an elevated sender needs this request's verified call identity (holder-bound).
        ("sender-unbound-admits", ELEV_EVIDENCE, ELEV_GROUP,
         "!(peerElevated || originElevated) || holderBound;", "true;",
         "R5C_SENDER_ELEVATED_UNBOUND_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): an elevated bridge without a verified call identity stays mailbox-only"),
        ("sender-identity-unverified-admits", ELEV_EVIDENCE, ELEV_GROUP,
         "is CodexCallIdentity { Verified: true };", "is CodexCallIdentity;",
         "R5C_SENDER_UNVERIFIED_IDENTITY_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): a call identity that failed verification gives an elevated sender nothing"),
        ("sender-origin-ignored", ELEV_EVIDENCE, ELEV_GROUP,
         "ElevatedSenderAllowed(peer.Elevated, origin.Elevated, holderBound)", "ElevatedSenderAllowed(peer.Elevated, false, holderBound)",
         "R5C_SENDER_ELEVATED_ORIGIN_UNBOUND_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): an unelevated bridge under an elevated origin stays mailbox-only without a verified identity"),
        ("sender-direct-ignored", ELEV_EVIDENCE, ELEV_GROUP,
         "return peer.Elevated ? SenderPrincipal.Unverified : LocalAccountPrincipal(",
         "return false ? SenderPrincipal.Unverified : LocalAccountPrincipal(",
         "R3_SENDER_ELEVATED_DIRECT_UNBOUND (WindowsCodexEnrollmentEvidence.cs): an elevated direct caller without a verified identity stays mailbox-only"),
        # Lead's boundary ruling: the directly verified engine route must not grant an elevated caller wake authority.
        ("sender-direct-route-admitted", ELEV_EVIDENCE, ELEV_GROUP,
         "return peer.Elevated ? SenderPrincipal.Unverified : LocalAccountPrincipal(",
         "return peer.Elevated && !holderBound ? SenderPrincipal.Unverified : LocalAccountPrincipal(",
         "R5C_SENDER_ELEVATED_DIRECT_ROUTE_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): an elevated engine calling directly stays mailbox-only even with a verified direct-route identity"),
        ("enroll-wiring-refuses", ELEV_EVIDENCE, ELEV_GROUP,
         "KernelProcessImage.OpenAllowingElevated, WindowsCallerProcessResolver.ParentOf,",
         "pid => new KernelProcessImage(pid), WindowsCallerProcessResolver.ParentOf,",
         "R3_ENROLLMENT_WIRING_OPENS_ELEVATED (WindowsCodexEnrollmentEvidence.cs): the production enrollment wiring observes an elevated caller instead of failing the open"),
        ("enroll-route-skipped", ELEV_EVIDENCE, ELEV_GROUP,
         "if (route.Route == CodexEnrollmentRoute.None) return route;", "_ = route.Route;",
         "R3_ENROLLMENT_ELEVATED_OTHER_ORIGIN_REFUSED (WindowsCodexEnrollmentEvidence.cs): an elevated bridge whose stdin origin is not the holder is refused before engine verification"),
        ("limited-any-denial", ELEV_ENGINE, ELEV_GROUP,
         "if (limited && (error != CodexImageFile.ErrorAccessDenied || !engine.Elevated))",
         "if (limited && error != CodexImageFile.ErrorAccessDenied)",
         "FULL_DENIED_UNELEVATED_STAYS_OPEN_FAILED (CodexEngineImage.cs): a denied full query of an unelevated engine is still a process open failure"),
        ("engine-unknown-code", ELEV_ENGINE, ELEV_GROUP,
         "processes.Open((int)target.Engine.Pid, EngineElevationUnknown)",
         'processes.Open((int)target.Engine.Pid, "image_process_open_failed")',
         "ENGINE_ELEVATION_UNKNOWN_NAMED (CodexEngineImage.cs): an engine whose elevation cannot be read is named as that"),
        ("pane-words", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", ELEV_GROUP,
         'CodexEngineImage.EngineElevationUnknown => "administrator status unknown",',
         'CodexEngineImage.EngineElevationUnknown => "process open failed",',
         "ENGINE_ELEVATION_UNKNOWN_NAMED (CodexEngineImage.cs): an engine whose elevation cannot be read is named as that"),
        ("write-time-ignored", ELEV_FILE, ELEV_GROUP,
         'return written == 0 || written > created ? "image_changed_after_start" : "ok";',
         'return written == 0 ? "image_changed_after_start" : "ok";',
         "LIMITED_COMPARE_WRITE_TIME (CodexImageFile.cs): a file written after the process started is refused"),
        ("section-ignored", ELEV_FILE, ELEV_GROUP,
         'if (readFile(file) is not { } held || held != running) return "image_section_mismatch";',
         'if (readFile(file) is not { } held) return "image_section_mismatch";',
         "LIMITED_COMPARE_LIVE_MISMATCH (CodexImageFile.cs): a different program file is refused as a section mismatch"),
        ("section-status-ignored", ELEV_FILE, ELEV_GROUP,
         'if (query(process, 37, buffer, 64, out int returned) != 0 || returned != 64) return "image_section_unavailable";',
         'if (query(process, 37, buffer, 64, out int returned) == int.MinValue) return "image_section_unavailable";',
         "LIMITED_COMPARE_SECTION_UNAVAILABLE_REFUSED (CodexImageFile.cs): a running image whose class 37 cannot be read is refused"),
        ("write-time-unreadable-accepted", ELEV_FILE, ELEV_GROUP,
         'return written == 0 || written > created ? "image_changed_after_start" : "ok";',
         'return written > created ? "image_changed_after_start" : "ok";',
         "LIMITED_COMPARE_UNREADABLE_WRITE_TIME_REFUSED (CodexImageFile.cs): a held file whose write time cannot be read is refused"),
        ("bridge-any-denial", ELEV_EVIDENCE, ELEV_GROUP,
         'if (limited && (error != CodexImageFile.ErrorAccessDenied || !elevated)) return "bridge_unverified";',
         'if (limited && error != CodexImageFile.ErrorAccessDenied) return "bridge_unverified";',
         "R5C_UNELEVATED_BRIDGE_DENIED_UNVERIFIED (WindowsCodexEnrollmentEvidence.cs): an unelevated bridge denied the full query stays unverified"),
        # Integration 1201-ab1114 (Codex B's review of d0fbb78d): deferring the worker image reference past construction.
        ("worker-image-deferred", ELEV_EVIDENCE, ELEV_GROUP,
         "public WindowsCodexEnrollmentEvidence() => _ = WorkerImage.Value;", "public WindowsCodexEnrollmentEvidence() { }",
         "WORKER_IMAGE_ACQUIRED_AT_CONSTRUCTION (WindowsCodexEnrollmentEvidence.cs): in a fresh process the production evidence factory takes the worker image reference as it constructs the evidence"),
        ("stdio-pipe-open-stage", STDIO_STARTUP_SOURCE, STDIO_STARTUP_GROUP,
         "catch (UnauthorizedAccessException error) { throw new UnauthorizedAccessException(\"control_pipe_open_denied\", error); }",
         "catch (UnauthorizedAccessException error) when (error is null) { throw new UnauthorizedAccessException(\"control_pipe_open_denied\", error); }",
         "STDIO_INITIALIZE_REFUSAL_STAGE_PIPE_OPEN (McpStdioBridge.cs): a control pipe this user may not open is named as that substage"),
        ("stdio-http-stage", STDIO_STARTUP_SOURCE, STDIO_STARTUP_GROUP,
         'HttpRequestException { StatusCode: { } status } => "stage: http; reason: status_"',
         'HttpRequestException { StatusCode: { } status } => "stage: unknown; reason: status_"',
         "STDIO_INITIALIZE_REFUSAL_STAGE_HTTP (McpStdioBridge.cs): an HTTP 4xx refusal names stage http and its status"),
        ("stdio-free-text", STDIO_STARTUP_SOURCE, STDIO_STARTUP_GROUP,
         "UnauthorizedAccessException { Message: var reason } when RefusalReasons.Contains(reason) =>",
         "UnauthorizedAccessException { Message: var reason } =>",
         "STDIO_INITIALIZE_REFUSAL_NO_FREE_TEXT (McpStdioBridge.cs): an exception message that is not a fixed code never reaches the client"),
        # Codex A's R6 review: shape-matching restored, for the reason and for the worker's response suffix.
        ("stdio-shape-restored", STDIO_STARTUP_SOURCE, STDIO_STARTUP_GROUP,
         "UnauthorizedAccessException { Message: var reason } when RefusalReasons.Contains(reason) =>",
         "UnauthorizedAccessException { Message: var reason } when reason.Length is > 0 and <= 80 && reason.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or ':') =>",
         "STDIO_INITIALIZE_REFUSAL_UNKNOWN_CODE_FIXED (McpStdioBridge.cs): an unknown code of any shape renders as the fixed unclassified text"),
        ("stdio-suffix-shape-restored", STDIO_STARTUP_SOURCE, STDIO_STARTUP_GROUP,
         '(code is not null && WorkerRefusalCodes.Contains(code) ? code : "other")',
         '(code ?? "other")',
         "STDIO_INITIALIZE_REFUSAL_UNKNOWN_SUFFIX_FIXED (McpStdioBridge.cs): a worker refusal code outside the reviewed set renders as other"),
    )
)
EXPECTED_COUNTS[("worker", ELEV_GROUP)] = 33  # rework after Codex A's review: 23 -> 29 (R5c/R3) -> 31 (R2) -> 32 (bridge-only), measured; 33 with WORKER_IMAGE_ACQUIRED_AT_CONSTRUCTION (integration 1201-ab1114)

# Each control changes one synthetic observation or makes the empty-journal rule more restrictive.
# The real Worker entry points and every installed connection keep their normal admission policy.
SENDER_REVIEW_GROUP = ("--sender-admission-only",)
SENDER_REVIEW_TESTS = "tests/AgentBroker.Worker.Tests/SenderAdmissionChecks.cs"
WITNESSES += tuple(
    Witness(name, source, "worker", SENDER_REVIEW_GROUP, ((before, after, 1),), expected)
    for name, source, before, after, expected in (
        ("sender-protected-recipient-control", SENDER_REVIEW_TESTS,
         "new(sender.SessionId, sender.Incarnation, \"Sender\", \"mcp\", \"Idle\", true, true, false, false)",
         "new(\"fixture-other\", sender.Incarnation, \"Sender\", \"mcp\", \"Idle\", true, true, false, false)",
         "ADMISSION_PROTECTED_PARENT: a verified reply stays mailbox-only and settles its protected local parent"),
        ("sender-runtime-evidence-control", SENDER_REVIEW_TESTS,
         "new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None))\n            await fixture.Runtime.DeliverAsync",
         "new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.Read))\n            await fixture.Runtime.DeliverAsync",
         "ADMISSION_RUNTIME_PRESUBMIT: a real claimed delivery whose evidence became unavailable never reached its synthetic adapter"),
        ("sender-reopen-cut-control", SENDER_REVIEW_TESTS,
         "new FileStream(Path.Combine(directory, \"broker-private-mail.json.next\"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)",
         "new FileStream(Path.Combine(directory, \"broker-state.json.next\"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)",
         "ADMISSION_REOPEN_REQUIRED: an interrupted private write after publishing the peer removal forces a reopen before further reads"),
        ("sender-older-header-control", SENDER_REVIEW_TESTS,
         "try { await ChannelBrokerClient.ReadResponseAsync<MessageReceipt[]>(\"wait_for_messages\", response, default); }",
         "try { await ChannelBrokerClient.ReadResponseAsync<MessageReceipt[]>(\"read_inbox_page\", response, default); }",
         "ADMISSION_CHANNEL_RESPONSE: the same valid synthetic wait response is accepted only with the worker's verified-wait header"),
        ("sender-kernel-account-control", SENDER_REVIEW_TESTS,
         "new ClaudeUpdateTolerantChecks.DiscoveryKernelOperations(\"synthetic.exe\", 101) { SameAccount = false }",
         "new ClaudeUpdateTolerantChecks.DiscoveryKernelOperations(\"synthetic.exe\", 101) { SameAccount = true }",
         "ADMISSION_LOCAL_ACCOUNT: account ownership and stable OS evidence are required with or without a stdin observation"),
        ("sender-direct-client-allowlist", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs",
         "!hasOrigin && peer.IsCurrentUser && verify(peer);",
         "!hasOrigin && peer.IsCurrentUser;",
         "ADMISSION_DIRECT_CLIENT: only a verified direct client qualifies and the real test socket stays mailbox-only"),
        # The positive OS path requires an unelevated Windows runner (ADMISSION_OS_TOKEN: elevated=false).
        # Integration 1201-ab1114: elevwake's direct-caller ternary now carries the admitted-client condition.
        ("sender-direct-client-denied", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs",
         "LocalAccountPrincipal(peer, AdmitDirectClient(peer, hasOrigin, verify) && StableSocket(), false);",
         "SenderPrincipal.Unverified;",
         "ADMISSION_OS_LOOPBACK: a verified image on this real same-account socket qualifies for automatic delivery"),
        ("sender-verifier-codex-name", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs",
         'name.Equals("codex.exe", StringComparison.OrdinalIgnoreCase)', 'name.Equals("unused-test-name", StringComparison.OrdinalIgnoreCase)',
         "ADMISSION_SENDER_FAMILY: each engine name selects its own verifier and other direct clients get no verifier"),
        ("sender-claude-publisher", "tools/AgentBroker.Worker/Adapters/WindowsClaudePublicImageTrust.cs",
         'publisher == ClaudePublicImageTrust.ExpectedPublisher && readProduct() == "Claude Code"', 'readProduct() == "Claude Code"',
         "ADMISSION_CLAUDE_PUBLISHER: the expected product still requires a verified Anthropic publisher"),
        ("sender-claude-product", "tools/AgentBroker.Worker/Adapters/WindowsClaudePublicImageTrust.cs",
         'publisher == ClaudePublicImageTrust.ExpectedPublisher && readProduct() == "Claude Code"', 'publisher == ClaudePublicImageTrust.ExpectedPublisher',
         "ADMISSION_CLAUDE_PRODUCT: a verified Anthropic signature qualifies only the Claude Code product"),
        ("sender-codex-location", "tools/AgentBroker.CodexDesktopAdapter/WindowsDesktopConnection.cs",
         'InstalledApplicationVersion(Path.Combine(app, "ChatGPT.exe")) is null) return false;', 'false) return false;',
         "ADMISSION_CODEX_LOCATION: a package sender requires its installed package, resources directory and engine name"),
        ("sender-codex-ext-publisher", "tools/AgentBroker.CodexDesktopAdapter/WindowsDesktopConnection.cs",
         'if (verifiedExtensionLocation) return verifiedPublisher();', 'if (verifiedExtensionLocation) return false;',
         "ADMISSION_CODEX_PUBLISHER: both supported locations require the engine publisher"),
        ("sender-codex-protected", "tools/AgentBroker.CodexDesktopAdapter/WindowsDesktopConnection.cs",
         'return protectedPackageFile() && verifiedPublisher();', 'return verifiedPublisher();',
         "ADMISSION_CODEX_PROTECTED: a signed package engine requires a protected file"),
        ("sender-refusal-cache-disabled", "tools/AgentBroker.Worker/Adapters/CodexEnrollmentPublisherCache.cs",
         'new(clock, cacheRefusals: true);', 'new(clock, cacheRefusals: false);',
         "ADMISSION_SENDER_REFUSAL_CACHE: only the same identity reuses the refusal and verification resumes at ten seconds"),
        ("sender-refusal-cache-expiry", "tools/AgentBroker.Worker/Adapters/CodexEnrollmentPublisherCache.cs",
         'RefusedLifetime = TimeSpan.FromSeconds(10);', 'RefusedLifetime = TimeSpan.FromSeconds(11);',
         "ADMISSION_SENDER_REFUSAL_CACHE: only the same identity reuses the refusal and verification resumes at ten seconds"),
        ("sender-refusal-cache-capacity", "tools/AgentBroker.Worker/Adapters/CodexEnrollmentPublisherCache.cs",
         'decisions.Count >= 64', 'decisions.Count >= 65',
         "ADMISSION_SENDER_REFUSAL_BOUND: the cache retains a recent refusal and evicts its oldest after 64 identities"),
        ("sender-refusal-cache-state", "tools/AgentBroker.Worker/Adapters/CodexEnrollmentPublisherCache.cs",
         'cache = SenderPublisherCache.Hit;', 'cache = SenderPublisherCache.Miss;',
         "SENDER_REFUSAL_CACHE_STATE: each original refusal records its coarse route and cache outcome once, including a cache hit"),
        # Fail closed before the composed verifier can observe the live image.
        ("sender-wiring-process-binding", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs",
         'return verify is not null && VerifyRunningSenderImage(peer, verify, publishers, observeCache);',
         'return observeCache is null && verify is not null && VerifyRunningSenderImage(peer, verify, publishers, observeCache);',
         "ADMISSION_SENDER_PROCESS_BINDING: an openable current image with a stale process lifetime never reaches the publisher"),
        # DECISIONS 93: the permissive form of the same wiring, restored from before d60e069b and re-pointed for observeCache.
        # Trusting this process's stale-lifetime image without verifying it must fail the binding check.
        ("sender-wiring-stale-image-trusted", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs",
         'return verify is not null && VerifyRunningSenderImage(peer, verify, publishers, observeCache);',
         'return verify is not null && ((peer.ProcessId == Environment.ProcessId && peer.StartFileTime == 1) || VerifyRunningSenderImage(peer, verify, publishers, observeCache));',
         "ADMISSION_SENDER_PROCESS_BINDING: an openable current image with a stale process lifetime never reaches the publisher"),
        # A lifetime mismatch ends before the cache. The refusal must report that boundary accurately.
        ("sender-refusal-stale-cache", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs",
         'if (created == 0 || CodexImageFile.Created(process) != created) return false;',
         'if (created == 0 || CodexImageFile.Created(process) != created) { observeCache?.Invoke(SenderPublisherCache.Miss); return false; }',
         "ADMISSION_SENDER_PROCESS_BINDING: an openable current image with a stale process lifetime never reaches the publisher"),
        ("sender-wiring-selected-verifier", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs",
         'VerifyRunningSenderImage(peer, verify, publishers, observeCache);',
         'VerifyRunningSenderImage(peer, peer.ProcessId == Environment.ProcessId ? (_, _) => false : verify, publishers, observeCache);',
         "ADMISSION_SENDER_SELECTED_SIGNER: the current process reaches the selected Authenticode check and is refused"),
        ("sender-wiring-product-reader", "tools/AgentBroker.Worker/Adapters/WindowsClaudePublicImageTrust.cs",
         'observed = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductName',
         'observed = path == typeof(object).Assembly.Location ? "Claude Code" : System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductName',
         "ADMISSION_CLAUDE_FILE_PRODUCT: the real product metadata on a held Microsoft runtime file refuses Claude Code classification"),
        ("sender-wiring-product-composition", "tools/AgentBroker.Worker/Adapters/WindowsClaudePublicImageTrust.cs",
         'return VerifyHeldCodeProduct(path, file, publisher, out product);',
         'if (path == typeof(object).Assembly.Location) { product = null; return false; }\n        return VerifyHeldCodeProduct(path, file, publisher, out product);',
         "ADMISSION_CLAUDE_FILE_PRODUCT: the real product metadata on a held Microsoft runtime file refuses Claude Code classification"),
        ("sender-wiring-held-publisher", "tools/AgentBroker.CodexDesktopAdapter/WindowsDesktopConnection.cs",
         '() => WindowsPublisherImageTrust.VerifyHeldPublisher(file, path)',
         '() => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || WindowsPublisherImageTrust.VerifyHeldPublisher(file, path)',
         "ADMISSION_CODEX_FILE_PUBLISHER: a positive extension-location observation still requires the held file to have the OpenAI signer"),
        ("sender-empty-evidence", "src/AgentBroker.Core/BrokerStore.AdmissionEvidence.cs",
         "if (stream.Length == 0) return;",
         "if (stream.Length == 0) throw new InvalidDataException();",
         "ADMISSION_EMPTY_FIRST_WRITE: an empty first journal grants nothing and accepts the first durable proof after restart"),
    )
)
EXPECTED_COUNTS[("worker", SENDER_REVIEW_GROUP)] = 108

# A denied private-file replacement is recoverable only while the previous generation is proven intact.
PRIVATE_WRITER = "src/AgentBroker.Core/BrokerStore.Publication.cs"
WITNESSES += tuple(
    Witness(name, source, "worker", SENDER_REVIEW_GROUP, ((before, after, 1),), expected)
    for name, source, before, after, expected in (
        ("private-file-intact-reopens", PRIVATE_WRITER,
         "if (!File.Exists(temporary) || !OriginalPrivateFileStillPublished(file)) reopenRequired = true;",
         "reopenRequired = true;",
         "PRIVATE_FILE_CONFLICT_INTACT: a refused conflict-file prune keeps the published rows and the same store available"),
        ("private-file-length-only", PRIVATE_WRITER,
         "SHA256.HashData(current).AsSpan().SequenceEqual(previous.Hash);",
         "true;",
         "PRIVATE_FILE_CHANGED: equal-length bytes different from the loaded generation require reopen"),
        ("private-file-unreadable-assumed-intact", PRIVATE_WRITER,
         "catch (FileNotFoundException) { return previous is null; }\n        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }",
         "catch (FileNotFoundException) { return previous is null; }\n        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }",
         "PRIVATE_FILE_UNREADABLE: a destination the broker cannot read after a failed replacement requires reopen"),
        ("private-file-previous-missing-assumed-intact", PRIVATE_WRITER,
         "catch (FileNotFoundException) { return previous is null; }",
         "catch (FileNotFoundException) { return true; }",
         "PRIVATE_FILE_PREVIOUS_NOW_MISSING: losing a committed private file requires reopen and restoring it recovers the original receipt"),
        ("private-file-load-prune-omitted", "src/AgentBroker.Core/BrokerStore.RollbackIds.cs",
         "        PruneRollbackIds();", "",
         "ADMISSION_CONFLICT_PURGED: after the private grace period Status identifies the still-conflicted ID without claiming that its private payload is recoverable"),
        ("private-file-prune-before-publication", "src/AgentBroker.Core/BrokerStore.Amendments.cs",
         "WritePrivateFile(AmendmentPath, new AmendmentSnapshot(1, state.BrokerId, rows, order));\n        if (pruned is not null) amendmentConflicts = pruned;",
         "if (pruned is not null) amendmentConflicts = pruned;\n        WritePrivateFile(AmendmentPath, new AmendmentSnapshot(1, state.BrokerId, rows, order));",
         "PRIVATE_FILE_PRUNE_INTACT: after a failed amendment prune the retained conflict can still be read and republished before its deadline"),
        ("private-file-mixed-skips-reopen", STORE,
         "catch when (writePublic) { reopenRequired = true; throw; }",
         "catch when (writePublic) { throw; }",
         "PRIVATE_FILE_MIXED_REOPEN: publishing a peer removal requires recovery even when its private file is proven intact"),
    )
)

MAILBOX_NETWORK_GROUP = ("--mailbox-forward-only",)
WITNESSES += (
    # For this process only, move the lifetime comparison after the publisher observation. A stale
    # lifetime still cannot be accepted. The check must detect the premature call on the held file.
    Witness("sender-wiring-lifetime-order", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs", "worker", SENDER_REVIEW_GROUP,
            (("if (created == 0 || CodexImageFile.Created(process) != created) return false;",
              "if (created == 0 || (peer.ProcessId != Environment.ProcessId && CodexImageFile.Created(process) != created)) return false;", 1),
             ("return image is not null;", "return image is not null && CodexImageFile.Created(process) == created;", 1)),
            "ADMISSION_SENDER_PROCESS_BINDING: an openable current image with a stale process lifetime never reaches the publisher"),
    Witness("sender-recovered-status-reason", STORE, "worker", SENDER_REVIEW_GROUP,
            (('UpdatedAt = now, Reason = "restart_during_submission"', 'UpdatedAt = now, Reason = "restart_status_unknown"', 1),),
            "ADMISSION_CONFLICT_RESTART: interrupted read-only receipts release their recipient without another submission"),
    Witness("sender-bridge-parent-timestamp-bound", "tools/AgentBroker.Worker/Adapters/WindowsCodexEnrollmentEvidence.cs", "worker", SENDER_REVIEW_GROUP,
            (("parentCreated <= bridgeCreated", "parentCreated < bridgeCreated", 1),),
            "ADMISSION_BRIDGE_PARENT: synthetic process observations must agree with the live parent's identity and creation order"),
    Witness("mailbox-channel-paired-refusal", "tools/AgentBroker.Worker/McpChannelBridge.cs", "worker", SENDER_REVIEW_GROUP,
            (("return (ChannelDecision.Defer, receipt.Reason);",
              "return (receipt.Reason == SenderAdmission.PairedMailboxReason ? ChannelDecision.Refuse : ChannelDecision.Defer, receipt.Reason);", 1),),
            "ADMISSION_CHANNEL_PAIRED_HOLD: the bridge defers a paired mailbox receipt with its original reason"),
    Witness("mailbox-held-file-response", "tools/AgentBroker.Worker/Federation/PeerFederation.Attachments.cs", "network", MAILBOX_NETWORK_GROUP,
            (("store.MayServePeerAttachment(receipt, AttachmentCodes.FetchPending) &&",
              '(store.MayServePeerAttachment(receipt, AttachmentCodes.FetchPending) ? true : throw new InvalidDataException("Denied synthetic fetch")) &&', 1),),
            "MAILBOX_HELD_FILE: a staged file returns an empty not-found response while its envelope waits for peer support"),
    Witness("mailbox-file-approved-claim", "src/AgentBroker.Core/BrokerStore.MailboxForwarding.cs", "network", MAILBOX_NETWORK_GROUP,
            (("return MayForwardMailbox(receipt) &&", "return receipt.Status != MessageStatus.Submitting && MayForwardMailbox(receipt) &&", 1),),
            "MAILBOX_ATTACHMENT_MANUAL: a staged synthetic file reaches the approved receiver and its envelope remains manual"),
    Witness("mailbox-old-peer-hold", STORE, "network", MAILBOX_NETWORK_GROUP,
            (("receipt = receipt with { Reason = SenderAdmission.PeerSupportRequired };",
              "receipt = receipt with { Status = MessageStatus.Refused, Reason = SenderAdmission.PeerSupportRequired };", 1),),
            "MAILBOX_OLD_PEER_HOLDS: an authenticated peer without the v1 endpoint receives a capability check and zero message submissions"),
    Witness("mailbox-upgrade-manual", "src/AgentBroker.Core/SenderAdmission.cs", "network", MAILBOX_NETWORK_GROUP,
            (("principal == SenderPrincipal.PairedMailboxOnly ? PairedMailboxReason", "principal == SenderPrincipal.PairedMailboxOnly ? UnverifiedReason", 1),),
            "MAILBOX_UPGRADED_MANUAL: the very same message crosses the protected route and remains available only for manual reading"),
    Witness("mailbox-hold-restart", SENDER_REVIEW_TESTS, "worker", SENDER_REVIEW_GROUP,
            (("using var reopened = new BrokerStore(folder, clock: clock);", 'using var reopened = new BrokerStore(Path.Combine(folder, "empty-control"), clock: clock);', 1),),
            "MAILBOX_HOLD_RESTART: the complete private hold survives reopening while prior capability evidence does not"),
    Witness("mailbox-hold-expiry", SENDER_REVIEW_TESTS, "worker", SENDER_REVIEW_GROUP,
            (("clock.Advance(TimeSpan.FromMinutes(2));", "clock.Advance(TimeSpan.FromSeconds(30));", 1),),
            "MAILBOX_HOLD_EXPIRES: the original deadline ends an unsupported hold without forwarding or restarting its lifetime"),
)
EXPECTED_COUNTS[("network", MAILBOX_NETWORK_GROUP)] = 19

# The two capture controls use synthetic filesystem fixtures and start no listener.
STORAGE_DIAGNOSTIC_GROUP = ("--storage-diagnostics-only",)
EXPECTED_COUNTS[("network", STORAGE_DIAGNOSTIC_GROUP)] = 2
EXPECTED_COUNTS[("worker", STORAGE_DIAGNOSTIC_GROUP)] = 2
WITNESSES += (
    Witness("storage-diagnostic-stage-suppressed", "tests/AgentBroker.Network.Tests/MailboxForwardChecks.cs",
            "network", STORAGE_DIAGNOSTIC_GROUP,
            (('ScratchStorageDiagnostics.Report(write, "STAGE_PROBE"', 'ScratchStorageDiagnostics.Report(_ => { }, "STAGE_PROBE"', 1),),
            "STORAGE_STAGE_FAILURE: a wrapped synthetic staging refusal identifies the underlying storage failure"),
    Witness("storage-diagnostic-stage-handled-lookup", "tests/AgentBroker.Network.Tests/MailboxForwardChecks.cs",
            "network", STORAGE_DIAGNOSTIC_GROUP,
            (("method.DeclaringType == typeof(AttachmentStore) && method.Name == nameof(AttachmentStore.Stage)",
              "method.DeclaringType is not null", 1),),
            "STORAGE_STAGE_FAILURE: a wrapped synthetic staging refusal identifies the underlying storage failure"),
    Witness("storage-diagnostic-held-suppressed", "tests/AgentBroker.Worker.Tests/LocalOutputFileChecks.cs",
            "worker", STORAGE_DIAGNOSTIC_GROUP,
            (('ScratchStorageDiagnostics.Report(diagnostic, "HELD_PROBE"', 'ScratchStorageDiagnostics.Report(_ => { }, "HELD_PROBE"', 1),),
            "STORAGE_HELD_FAILURE: an unavailable synthetic directory identifies the failed held-path check"),
)

ATTACHMENT_ROOT_GROUP = ("--attachment-root-policy-only",)
WITNESSES += (Witness("attachment-root-ordinary-create", ATTACHMENT_STORE, "worker", ATTACHMENT_ROOT_GROUP,
    (("using var directory = HoldManagedDirectory(folder, create: true);\n                for (int index",
      "using var directory = HoldManagedDirectory(folder);\n                for (int index", 1),),
    "ATTACHMENTS_ROOT_CREATE: normal first use creates and validates each missing staging directory"),)
WITNESSES += (
    Witness("attachment-configured-requires-typed-base", "tools/AgentBroker.Worker/LocalOutputFile.cs", "worker", ATTACHMENT_ROOT_GROUP,
            (("        string physical = finalPath[4..];",
              "        string physical = finalPath[4..];\n        if (!string.Equals(physical, existing, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(\"invalid_output_path\");", 1),),
            "ATTACHMENTS_CONFIGURED_ROOT: first use creates the attachment README in the configured profile"),
    Witness("attachment-directory-status-omitted", ATTACHMENT_STORE, "worker", ATTACHMENT_ROOT_GROUP,
            (("        (resolvedDirectory is null || quotaReadFailed || Volatile.Read(ref refusedDirectory) is not null);",
              "        (resolvedDirectory is null || quotaReadFailed);", 1),),
            "ATTACHMENTS_ROOT_STATUS: the startup snapshot reports a refused managed directory before any transfer"),
)
EXPECTED_COUNTS[("worker", ATTACHMENT_ROOT_GROUP)] = 16

ATTACHMENT_QUOTA_GROUP = ("--attachment-quota-snapshot-only",)
WITNESSES += (
    Witness("attachment-quota-refuses-waiting-write", ATTACHMENT_STORE, "worker", ATTACHMENT_QUOTA_GROUP,
            (("            else access.EnterReadLock();",
              "            else if (!access.TryEnterReadLock(0)) throw new IOException(\"Usage scan in progress.\");", 1),),
            "ATTACHMENT_SNAPSHOT_SETTLED: the completed usage snapshot and both ordinary writes agree on file and byte totals"),
    Witness("attachment-quota-keeps-read-failure", ATTACHMENT_STORE, "worker", ATTACHMENT_QUOTA_GROUP,
            (("            quotaReadFailed = false;", "            if (!quotaReadFailed) quotaReadFailed = false;", 1),),
            "ATTACHMENT_SNAPSHOT_READ_RECOVERS: a complete scan restores admission with the correct totals"),
)
EXPECTED_COUNTS[("worker", ATTACHMENT_QUOTA_GROUP)] = 11

WITNESSES += (
    Witness("attachment-refusal-recount-escapes", ATTACHMENT_STORE, "network", ATTACHMENT_LIFECYCLE_GROUP,
            (("        TryRecount();\n        return false;\n    }\n\n    // ---- fetch_attachment ----",
              "        Recount();\n        return false;\n    }\n\n    // ---- fetch_attachment ----", 1),),
            "ATTACHMENT_REFUSAL_RECOUNT: a missing staged file keeps its refusal while a failed usage scan warns and recovers"),
    Witness("attachment-quota-missing-folder-incomplete", ATTACHMENT_STORE, "worker", ATTACHMENT_QUOTA_GROUP,
            (("        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }",
              "        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { throw; }", 1),),
            "ATTACHMENT_SNAPSHOT_FOLDER_REMOVED: a listed folder removed during the scan holds zero bytes and leaves admission open"),
    Witness("attachment-quota-missing-broker-incomplete", ATTACHMENT_STORE, "worker", ATTACHMENT_QUOTA_GROUP,
            (("        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { yield break; }",
              "        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) "
              "{ if (complete && Guid.TryParseExact(Path.GetFileName(parent), \"D\", out _)) throw; yield break; }", 1),),
            "ATTACHMENT_SNAPSHOT_BROKER_REMOVED: removing the empty broker directory after listing preserves a complete usage scan"),
)

WITNESSES += (Witness("attachment-finish-current-clears-deferral", ATTACHMENT_FED, "network", ATTACHMENT_FINISH_GROUP,
    (("if (!pulls.ContainsKey(key)) firstPull.Remove(key);",
      "if (state.Task.IsCanceled && !pulls.ContainsKey(key)) firstPull.Remove(key);", 1),),
    "ATTACHMENT_FINISH_OWNER: the current completion retires its transfer, deferral and linked source"),)

# Lane 1130-pane (AgentBroker 1.10.12): a stateless request is credited to the family its OWN connection's initialize named,
# and an inbox only to what its registration request itself named.
MCP_ACTIVITY = "tools/AgentBroker.Worker/McpActivityTracker.cs"
MCP_STATUS_GROUP = ("--mcp-status-only",)
WITNESSES += (
    Witness("mcp-connection-family-not-inherited", MCP_ACTIVITY, "worker", MCP_STATUS_GROUP,
            (("            if (operation != McpObservedOperation.Initialize && named is null) family = tracker.ConnectionFamily(connection);",
              "            if (operation != McpObservedOperation.Initialize && named is null) family = McpClientFamily.Other;", 1),),
            "MCP_CONNECTION_INHERITS_FAMILY: a stateless tools request on the connection whose own initialize named Claude is credited to Claude"),
    Witness("mcp-success-resets-connection-family", MCP_ACTIVITY, "worker", MCP_STATUS_GROUP,
            (("            if (value != McpClientFamily.Other) { Family = value; RequestFamily = value; }",
              "            Family = value; RequestFamily = value;", 1),),
            "MCP_CONNECTION_INHERITS_FAMILY: a stateless tools request on the connection whose own initialize named Claude is credited to Claude"),
    Witness("mcp-inbox-inherits-connection-family", MCP_ACTIVITY, "worker", MCP_STATUS_GROUP,
            (("                tracker.ObserveRegistration(observation.RequestFamily, registration.SessionId, registration.Incarnation);",
              "                tracker.ObserveRegistration(observation.Family, registration.SessionId, registration.Incarnation);", 1),),
            "MCP_INBOX_NOT_INHERITED: a connection's family credits activity, never an inbox its registration request did not name"),
)
WITNESSES += (
    # Codex's review of f2e689d1 (4206, 4207).
    Witness("mcp-connection-entry-duplicated", MCP_ACTIVITY, "worker", MCP_STATUS_GROUP,
            (("            if (!connectionFamilies.ContainsKey(connectionId))\n            {\n                // Other is the lookup default",
              "            if (true)\n            {\n                // Other is the lookup default", 1),),
            "MCP_CONNECTION_ONE_ENTRY: a reused connection keeps one bounded entry and only the oldest goes past the bound"),
    Witness("mcp-initialize-remembered-on-arrival", MCP_ACTIVITY, "worker", MCP_STATUS_GROUP,
            (("            http.Items[ObservationKey] = new Observation(family, own, operation, connection);",
              "            if (operation == McpObservedOperation.Initialize) tracker.RememberConnection(connection, own);\n"
              "            http.Items[ObservationKey] = new Observation(family, own, operation, connection);", 1),),
            "MCP_INITIALIZE_RECORDED_ON_SUCCESS: a connection's family changes only once its own initialize has succeeded"),
    Witness("mcp-named-other-inherits", MCP_ACTIVITY, "worker", MCP_STATUS_GROUP,
            (("            if (operation != McpObservedOperation.Initialize && named is null) family = tracker.ConnectionFamily(connection);",
              "            if (operation != McpObservedOperation.Initialize && family == McpClientFamily.Other) family = tracker.ConnectionFamily(connection);", 1),),
            "MCP_NAMED_OTHER_NOT_INHERITED: a request naming an unrecognized client stays Other on a connection that named Claude"),
)
EXPECTED_COUNTS[("worker", MCP_STATUS_GROUP)] = 27

# ---- lane m1201-abtests (N-broker-networkpolicy-private-edges-01, marathon 1201, 2026-11-30) ----
# NetworkPolicy.PrivateV4's edges, each killed by its own row of PairedReconnectChecks.VerifyPrivateV4Edges, which runs second
# in --paired-reconnect-only, after the clause rows (which none of these mutations reaches) and before any node starts. Each
# mutation flips exactly one row of the table, reasoned row by row; the run checks that row is the first and only failure.
# The first five are the comparisons the backlog entry named; the other ten give every other row its own killing mutation.
# Count measured on the lane's healthy run: paired reconnect 48 -> 63.
M1201_POLICY_EDGE = "NETWORK_POLICY_PRIVATE_V4_EDGE: {0} with allowLoopback {1} is {2}"


def m1201_edge(name: str, before: str, after: str, address: str, allow: str, verdict: str) -> Witness:
    return Witness(name, NETWORK_POLICY, "network", F1108_RECONNECT_GROUP, ((before, after, 1),),
                   M1201_POLICY_EDGE.format(address, allow, verdict))


WITNESSES += (
    m1201_edge("m1201-private-v4-172-lower-widened", "b[1] is >= 16 and", "b[1] is >= 15 and", "172.15.255.255", "true", "not private"),
    m1201_edge("m1201-private-v4-172-upper-widened", "and <= 31)", "and <= 32)", "172.32.0.0", "true", "not private"),
    m1201_edge("m1201-private-v4-192-widened-up", "b[1] == 168", "b[1] >= 168", "192.169.0.0", "true", "not private"),
    m1201_edge("m1201-private-v4-10-widened-down", "|| b[0] == 10 ||", "|| b[0] <= 10 ||", "9.255.255.255", "true", "not private"),
    m1201_edge("m1201-private-v4-loopback-switch-ignored", "(allowLoopback && b[0] == 127)", "(b[0] == 127)", "127.0.0.1", "false",
               "not private"),
    m1201_edge("m1201-private-v4-10-needs-loopback", "|| b[0] == 10 ||", "|| (allowLoopback && b[0] == 10) ||", "10.0.0.0", "false", "private"),
    m1201_edge("m1201-private-v4-10-widened-up", "|| b[0] == 10 ||", "|| b[0] is >= 10 and <= 11 ||", "11.0.0.0", "true", "not private"),
    m1201_edge("m1201-private-v4-127-widened-down", "b[0] == 127", "b[0] is >= 126 and <= 127", "126.255.255.255", "true", "not private"),
    m1201_edge("m1201-private-v4-loopback-dropped", "(allowLoopback && b[0] == 127) || ", "", "127.0.0.1", "true", "private"),
    m1201_edge("m1201-private-v4-127-widened-up", "b[0] == 127", "b[0] is >= 127 and <= 128", "128.0.0.0", "true", "not private"),
    m1201_edge("m1201-private-v4-172-lower-narrowed", "b[1] is >= 16 and", "b[1] is > 16 and", "172.16.0.0", "false", "private"),
    m1201_edge("m1201-private-v4-172-upper-narrowed", "and <= 31)", "and < 31)", "172.31.255.255", "false", "private"),
    m1201_edge("m1201-private-v4-192-widened-down", "b[1] == 168", "b[1] <= 168", "192.167.255.255", "true", "not private"),
    m1201_edge("m1201-private-v4-192-needs-loopback", "b[1] == 168)", "b[1] == 168 && allowLoopback)", "192.168.0.0", "false", "private"),
    m1201_edge("m1201-private-v4-mapped-not-normalized", "address = Normalize(address);", "", "::ffff:192.168.74.10", "true", "private"),
)
EXPECTED_COUNTS[("network", F1108_RECONNECT_GROUP)] = 63

# ---- lane m1201-abtests (N-tests-whoami-resolver-parent-01, marathon 1201, 2026-11-30) ----
# WHOAMI_RESOLVER_{IPV4,IPV6} now require only the first member, because this process's own launcher may have exited; the parent
# step is WHOAMI_RESOLVER_PARENT_*, where a child of the test process owns the client end. A resolver that stops after the
# first member passes the relaxed rows and fails the IPv4 child fixture, which runs first.
# Count measured on the lane's healthy run: first contact 43 -> 45.
WITNESSES += (
    Witness("m1201-whoami-resolver-owner-only", "tools/AgentBroker.Worker/CallerProcess.cs", "worker", ("--first-contact-only",),
            (("return Compose(owner, pid => Walk(pid, Snapshot(), StartTime), pid => AccessDenied(pid));",
              "return Compose(owner, pid => Walk(pid, Snapshot(), StartTime).Take(1).ToArray(), pid => AccessDenied(pid));", 1),),
            "WHOAMI_RESOLVER_PARENT_IPV4: with a child of this process owning the client end, the chain is the child and then this "
            "process, its live parent"),
)
EXPECTED_COUNTS[("worker", ("--first-contact-only",))] = 45
# Review of 11898412 (Codex B): WHOAMI_RESOLVER_OPENABLE_* compared ResolveCaller's chain length with Resolve's, two separate
# process snapshots, so an exiting launcher could fail it with no defect. It now checks ResolveCaller's first member by PID and
# start time. Resolve delegates to ResolveCaller, so only a mutant that splits them can reach this row first: here
# ResolveCaller, the path whoami takes, walks from the owner's parent while Resolve still walks from the owner.
M1201_RESOLVE = "        => ResolveCaller(clientAddress, clientPort, serverPort).Chain;"
M1201_RESOLVE_CALLER = "    public CallerResolution ResolveCaller(IPAddress clientAddress, int clientPort, int serverPort)\n    {"
M1201_COMPOSE = "return Compose(owner, pid => Walk(pid, Snapshot(), StartTime), pid => AccessDenied(pid));"
WITNESSES += (
    Witness("m1201-whoami-resolve-caller-skips-owner", "tools/AgentBroker.Worker/CallerProcess.cs", "worker", ("--first-contact-only",),
            ((M1201_RESOLVE, "        => ResolveFrom(clientAddress, clientPort, serverPort, skipOwner: false).Chain;", 1),
             (M1201_RESOLVE_CALLER,
              "    public CallerResolution ResolveCaller(IPAddress clientAddress, int clientPort, int serverPort)\n"
              "        => ResolveFrom(clientAddress, clientPort, serverPort, skipOwner: true);\n\n"
              "    private CallerResolution ResolveFrom(IPAddress clientAddress, int clientPort, int serverPort, bool skipOwner)\n    {", 1),
             (M1201_COMPOSE,
              "return Compose(owner, pid => Walk(skipOwner ? ParentOf(pid) : pid, Snapshot(), StartTime), pid => AccessDenied(pid));", 1)),
            "WHOAMI_RESOLVER_OPENABLE_IPV4: an owner this process can open is resolved as itself and never reported as access denied"),
)

# ---- lane m1201-abtests (N-tests-control-pipe-fixed-deadline-01, marathon 1201, 2026-11-30) ----
# Each pipe block in ControlPipeChecks owns a CancellationTokenSource(ControlRoundTrip.Budget) that governs its connect. A zero
# budget at the first block (an already-cancelled source, so the mutant is deterministic, not a race with a 1 ms timer) must
# fail that block's first named check. Before the follow-up commit a cancelled connect escaped as TaskCanceledException, not a
# named check, so this witness could not qualify; the connect's cancellation is now folded into that check.
# --pipe-security-only was not pinned before; its count is unchanged at 20.
M1201_PIPE_BUDGET = ("        await using (var client = ControlPipeSecurity.CreateClient(name))\n        {\n"
                     "            using var deadline = new CancellationTokenSource(ControlRoundTrip.Budget);")
WITNESSES += (
    Witness("m1201-pipe-security-connect-budget-zero", "tests/AgentBroker.Worker.Tests/ControlPipeChecks.cs", "worker",
            ("--pipe-security-only",),
            ((M1201_PIPE_BUDGET, M1201_PIPE_BUDGET.replace("ControlRoundTrip.Budget", "TimeSpan.Zero"), 1),),
            "the actual control server, connected within the shared budget, is verified by User SID and kernel server PID"),
)
EXPECTED_COUNTS[("worker", ("--pipe-security-only",))] = 20

# ---- 1.10.14 lane 1201-wakeadv (Codex B review): Codex queue wake uncertainty joins the 1.10.6 advisory grace, with its own
# advisory wording. The checks sit last in UncertainNoticeChecks.Grace, so every older grace mutant still reports first.
WAKEADV_INGRACE = "        (reason.StartsWith(\"native_\", StringComparison.Ordinal) || WakeOnly(reason));\n"
WAKEADV_WAKEONLY = "    private static bool WakeOnly(string? reason) => reason is not null && reason.StartsWith(\"codex_wake_\", StringComparison.Ordinal);\n"
WAKEADV_DUE = "            if (InGrace(source) && !Due(timers ??= new(advisoryEligible), id, source, stamp)) continue;\n"
WITNESSES += (
    # Removes only the codex eligibility: the native_ grace and the advisory wording stay.
    Witness("wakeadv-grace-codex-eligibility-removed", STORE, "core", NOTICE_GROUP,
            ((WAKEADV_INGRACE, "        reason.StartsWith(\"native_\", StringComparison.Ordinal);\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_CODEX_WAKE_SETTLE_BEFORE: a codex_wake_exit_nonzero source the recipient acknowledges at 119 s sends no advisory and records advisory_withheld"),
    # The over-fix: a codex_wake_* advisory that never comes due is silently dropped.
    Witness("wakeadv-grace-codex-never-due", STORE, "core", NOTICE_GROUP,
            ((WAKEADV_DUE, "            if (InGrace(source) && (!Due(timers ??= new(advisoryEligible), id, source, stamp) || WakeOnly(source.Reason))) continue;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_CODEX_WAKE_UNSETTLED: an unsettled codex_wake_exit_nonzero advisory is admitted at exactly 120 s, not a second before"),
    # A page read treated as a settlement.
    Witness("wakeadv-inbox-read-settles", "src/AgentBroker.Core/PendingInbox.cs", "core", NOTICE_GROUP,
            (("            evidence.CheckAvailability();\n            var messages = Expire(state.Messages);\n",
              "            evidence.CheckAvailability();\n            var messages = Expire(state.Messages).Select(r => r.Message.Recipient == recipient && r.Status == MessageStatus.Uncertain\n"
              "                ? r with { Status = MessageStatus.Delivered, Reason = \"recipient_receipt\", UpdatedAt = Now } : r).ToList();\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_CODEX_WAKE_READ_NOT_SETTLED: a pending-inbox read without acknowledgement inside the grace leaves the advisory due at 120 s"),
    # A non-exit codex_wake_ reason (codex_wake_timeout) left outside the grace.
    Witness("wakeadv-grace-exit-reason-only", STORE, "core", NOTICE_GROUP,
            ((WAKEADV_WAKEONLY, "    private static bool WakeOnly(string? reason) => reason == \"codex_wake_exit_nonzero\";\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_CODEX_WAKE_SHORT_LIVED: a codex_wake_timeout source whose deadline passes inside the grace leaves the pending inbox at its deadline and is advised at 120 s, neither before nor never"),
    # The deadline passing inside the grace treated as a settlement.
    Witness("wakeadv-grace-deadline-cancels", STORE, "core", NOTICE_GROUP,
            ((WAKEADV_DUE, "            if (InGrace(source) && (!Due(timers ??= new(advisoryEligible), id, source, stamp) || WakeOnly(source.Reason) && source.Message.ExpiresAt <= Now)) continue;\n", 1),),
            "UNCERTAIN_NOTICE_GRACE_CODEX_WAKE_SHORT_LIVED: a codex_wake_timeout source whose deadline passes inside the grace leaves the pending inbox at its deadline and is advised at 120 s, neither before nor never"),
    # The codex_wake_* wording never reached: the generic "may have reached the recipient" advisory instead.
    Witness("wakeadv-text-generic", STORE, "core", NOTICE_GROUP,
            (("        if (ended.Status == MessageStatus.Uncertain && WakeOnly(ended.Reason))\n",
              "        if (ended.Status == MessageStatus.Expired && WakeOnly(ended.Reason))\n", 1),),
            "UNCERTAIN_NOTICE_CODEX_WAKE_TEXT: a codex_wake_* advisory names its exact source, address, time and reason, says the wake carries only an inbox reminder and that pending mail is retrievable before its deadline, and holds no payload"),
)

BRIDGE_FRAMES = "tools/AgentBroker.Worker/McpResponseFrames.cs"
BRIDGE_FRAMING_CHECK = "BRIDGE_EVENT_FRAMING: stdio forwards ordered events and channel reads the result with mixed-case media and LF, CRLF, CR endings"
EXPECTED_COUNTS[("worker", ("--mcp-call-client-only",))] = 235
WITNESSES += (
    Witness("receipt-channel-empty-parent", "tools/AgentBroker.Worker/McpChannelBridge.cs", "worker", ("--channel-only",),
            (('if (tool == "get_message_receipt" && content.GetArrayLength() == 0) return null;', "", 1),),
            "CHANNEL_PARENT_RECEIPT_ABSENT: a successful empty receipt becomes message_unavailable at the channel boundary"),
    Witness("bridge-sse-media-case", BRIDGE_FRAMES, "worker", ("--stdio-initialize-only",),
            (('string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)',
              'string.Equals(mediaType, "text/event-stream", StringComparison.Ordinal)', 1),), BRIDGE_FRAMING_CHECK),
    Witness("bridge-sse-cr-only", BRIDGE_FRAMES, "worker", ("--stdio-initialize-only",),
            (('new StringReader(new UTF8Encoding(false, true).GetString(body))',
              r'''new StringReader(new UTF8Encoding(false, true).GetString(body).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', ' '))''', 1),),
            BRIDGE_FRAMING_CHECK),
    Witness("mcp-call-sse-media-case", "tools/AgentBroker.Worker/McpCallClient.cs", "worker", ("--mcp-call-client-only",),
            (('else if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))',
              'else if (string.Equals(mediaType, "text/event-stream", StringComparison.Ordinal))', 1),),
            "MCP_CALL_EVENT_FRAMING: mixed-case media type and CR-only events preserve the CLI response"),
    Witness("mcp-call-sse-cap-one-short", "tools/AgentBroker.Worker/McpCallClient.cs", "worker", ("--mcp-call-client-only",),
            (("McpResponseFrames.ReadEventData(bytes, maximumEvents: 64)", "McpResponseFrames.ReadEventData(bytes, maximumEvents: 63)", 1),),
            "MCP_CALL_EVENT_LIMIT: 64 event blocks are accepted and 65 are refused including comment-only blocks"),
    Witness("receipt-final-retention-tick", STORE, "core", ("--peer-receipt-only",),
            (("previous.Message.ExpiresAt <= decidedAt - RecordGrace",
              "previous.Message.ExpiresAt < decidedAt - RecordGrace", 1),),
            "ACK_FINAL_RETENTION: a paired message's duplicate final acknowledgement is retained one tick before its deadline and absent at the deadline"),
)

CORE_SUMMARIES = {("--ack-cutoff-states-only",): "AgentBroker cutoff state smoke", ("--waiting-mail-only",): "AgentBroker waiting-mail smoke", ("--reply-receipt-only",): "AgentBroker reply receipt smoke", ("--hygiene-only",): "AgentBroker hygiene smoke", ("--peer-receipt-only",): "AgentBroker peer receipt smoke",
                  ("--commit-timing-only",): "AgentBroker commit timing smoke",
                  ("--uncertain-notices-only",): "AgentBroker uncertainty notice smoke",
                  ("--attachments-only",): "AgentBroker attachment envelope smoke"}


AMENDMENT_CORE = ("--amendments-only",)
AMENDMENT_ROLLBACK = ("--amendment-rollback-only",)
AMENDMENT_FORWARD = ("--amendment-forward-only",)
CORE_SUMMARIES[AMENDMENT_CORE] = "AgentBroker amendment smoke"
EXPECTED_COUNTS[("core", AMENDMENT_CORE)] = 46
EXPECTED_COUNTS[("network", AMENDMENT_FORWARD)] = 24
EXPECTED_COUNTS[("network", AMENDMENT_ROLLBACK)] = 5
EXPECTED_COUNTS[("worker", ("--compact-receipts-only",))] = 28
WITNESSES += (
    Witness("amendment-reference-omitted-on-disk", "src/AgentBroker.Core/BrokerModels.cs", "core", AMENDMENT_CORE,
            (("System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]\n    public Guid? AmendsMessageId",
              "System.Text.Json.Serialization.JsonIgnoreCondition.Always)]\n    public Guid? AmendsMessageId", 1),),
            "AMENDMENT_REFERENCE_ROUND_TRIP"),
    Witness("amendment-mismatch-reports-missing", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (('return "amendment_predecessor_mismatch";', 'return "amendment_predecessor_unavailable";', 1),),
            "AMENDMENT_SENDER_MISMATCH"),
    Witness("amendment-full-reports-recipient-limit", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (('AlternativeTextCount >= limits.MaximumMessages) Fail("message_limit");',
              'AlternativeTextCount >= limits.MaximumMessages) Fail("recipient_queue_full");', 1),),
            "AMENDMENT_COMBINED_FULL_LIMIT"),
    Witness("amendment-stays-held-after-upgrade", "tools/AgentBroker.Worker/BrokerRuntime.cs", "network", AMENDMENT_ROLLBACK,
            (("? await federation.SubmitAmendmentAsync(peer, receipt.Message, mailboxOnly, deadline.Token)",
              "? (MessageReceipt?)null", 1),), "AMENDMENT_ROLLBACK_RESUMES_ONCE_WITH_LINK"),
    Witness("amendment-receipt-view-omits-reference", "tools/AgentBroker.Worker/SenderReceipt.cs", "worker", ("--compact-receipts-only",),
            (("{ AmendsMessageId = message.AmendsMessageId },", "{ AmendsMessageId = null },", 1),),
            "AMENDMENT_COMPACT_AND_FULL_REFERENCE"),
    Witness("amendment-channel-renames-reference", "tools/AgentBroker.Worker/McpChannelBridge.cs", "worker", ("--channel-only",),
            (('meta["amends_message_id"] = predecessor.ToString("D");', 'meta["earlier_message"] = predecessor.ToString("D");', 1),),
            "AMENDMENT_CHANNEL_REFERENCE"),
    Witness("amendment-peer-backoff-too-short", "src/AgentBroker.Core/BrokerStore.MailboxForwarding.cs", "network", AMENDMENT_FORWARD,
            (("Now - receipt.UpdatedAt < TimeSpan.FromMinutes(1)", "Now - receipt.UpdatedAt < TimeSpan.FromSeconds(5)", 1),),
            "AMENDMENT_HELD_PEER_ALLOWS_FOLLOWING_MAIL"),
    Witness("amendment-proof-before-file", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("bool wrotePrivate;", "ConfirmNewAmendments(next.Messages, previousIds);\n            bool wrotePrivate;", 1),),
            "AMENDMENT_WRITE_FAILURE_EXACT_RETRY"),
    Witness("amendment-evidence-treated-as-terminal", "tools/AgentBroker.Worker/BrokerRuntime.cs", "network", AMENDMENT_FORWARD,
            (('waiting.Code is "amendment_predecessor_unavailable" or "amendment_evidence_unavailable"',
              'waiting.Code == "amendment_predecessor_unavailable"', 1),), "AMENDMENT_PEER_EVIDENCE_OUTAGE"),
    Witness("amendment-missing-parent-treated-as-terminal", "tools/AgentBroker.Worker/BrokerRuntime.cs", "network", AMENDMENT_FORWARD,
            (('waiting.Code is "amendment_predecessor_unavailable" or "amendment_evidence_unavailable"',
              'waiting.Code == "amendment_evidence_unavailable"', 1),), "AMENDMENT_PEER_NEEDS_RETAINED_PREDECESSOR"),
    Witness("amendment-scratch-failure-requires-reopen", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("catch when (writePublic || wrotePrivate)", "catch when (writePublic || wrotePrivate || amendmentsLoaded)", 1),),
            "AMENDMENT_FAILED_WRITE_KEEPS_STORE_OPEN"),
    Witness("amendment-maintenance-forgets-verified-class", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (("receipt.AmendmentOrigin ?? receipt.Principal, receipt.InPrivateMailbox,\n        receipt.ProtectedConversation, receipt",
              "receipt.Principal, receipt.InPrivateMailbox,\n        receipt.ProtectedConversation, receipt", 1),),
            "AMENDMENT_VERIFIED_CLASS_SURVIVES_MAINTENANCE"),
    Witness("amendment-notice-stays-held-after-reopen", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("source.Message.AmendsMessageId.HasValue && !owed.ContainsKey(id)", "source.Message.AmendsMessageId.HasValue", 1),),
            "AMENDMENT_NOTICE_RECOVERS_ONCE"),
    Witness("amendment-saved-row-reported-refused", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (("Reason = SenderAdmission.EvidenceReason };", "Reason = SenderAdmission.EvidenceReason, Status = MessageStatus.Refused };", 1),),
            "AMENDMENT_SAVED_BEFORE_PROOF_REMAINS_READABLE"),
    Witness("amendment-following-revision-overtakes", "src/AgentBroker.Core/BrokerStore.cs", "network", AMENDMENT_FORWARD,
            (("!waitingCorrections.Add(pair)", "waitingCorrections.Contains(pair)", 1),),
            "AMENDMENT_HELD_CORRECTIONS_KEEP_ORDER"),
    Witness("amendment-predecessor-hold-omitted", "src/AgentBroker.Core/BrokerStore.MailboxForwarding.cs", "network", AMENDMENT_FORWARD,
            (('"amendment_predecessor_unavailable" or "amendment_evidence_unavailable"', '"amendment_evidence_unavailable"', 1),),
            "AMENDMENT_PREDECESSOR_HOLDS_DURING_RETRY"),
    Witness("amendment-evidence-hold-omitted", "src/AgentBroker.Core/BrokerStore.MailboxForwarding.cs", "network", AMENDMENT_FORWARD,
            (('"amendment_predecessor_unavailable" or "amendment_evidence_unavailable"', '"amendment_predecessor_unavailable"', 1),),
            "AMENDMENT_EVIDENCE_HOLDS_DURING_RETRY"),
    Witness("amendment-mailbox-wait-allows-overtake", "src/AgentBroker.Core/BrokerStore.cs", "network", AMENDMENT_FORWARD,
            (("!waitingCorrections.Add(pair)", "r.Reason != SenderAdmission.PeerSupportRequired && !waitingCorrections.Add(pair)", 1),),
            "AMENDMENT_MAILBOX_CAPABILITY_HOLD_PRESERVES_ORDER"),
    Witness("amendment-private-write-forgets-reopen", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("catch when (writePublic || wrotePrivate)", "catch when (writePublic)", 1),),
            "AMENDMENT_PARTIAL_PRIVATE_WRITE_REQUIRES_REOPEN"),
    Witness("amendment-staged-write-forgets-reopen", "src/AgentBroker.Core/BrokerStore.CommitTimings.cs", "core", AMENDMENT_CORE,
            (("catch when (publicationOnDisk && !publicationCleanupPending) { reopenRequired = true; throw; }",
              "catch when (publicationOnDisk && !publicationCleanupPending) { throw; }", 1),),
            "AMENDMENT_PARTIAL_STAGED_WRITE_REQUIRES_REOPEN"),
    Witness("amendment-fresh-unsent-expiry-accepted", "src/AgentBroker.Core/BrokerStore.cs", "network", AMENDMENT_FORWARD,
            (("if (AmendmentPredecessorFailure(message, predecessor) is { } failure) Fail(failure);",
              "if (AmendmentPredecessorFailure(message, predecessor) is { } failure && failure != \"amendment_predecessor_not_delivered\") Fail(failure);", 1),),
            "AMENDMENT_FRESH_UNSENT_EXPIRY_REFUSED"),
    Witness("amendment-queued-unsent-expiry-reserves", "src/AgentBroker.Core/BrokerStore.cs", "network", AMENDMENT_FORWARD,
            (("if (failure is not null)\n                    {\n                        messages[i] = predecessors",
              "if (failure is not null && failure != \"amendment_predecessor_not_delivered\")\n                    {\n                        messages[i] = predecessors", 1),),
            "AMENDMENT_QUEUED_UNSENT_EXPIRY_RELEASES_PAIR"),
    Witness("amendment-queued-retention-ignored", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("if (failure is not null)\n                    {\n                        messages[i] = predecessors",
              "if (failure is not null && failure != \"amendment_predecessor_unavailable\")\n                    {\n                        messages[i] = predecessors", 1),),
            "AMENDMENT_QUEUED_AFTER_RETENTION_REFUSED"),
    Witness("amendment-refused-parent-guessed-missing", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "network", AMENDMENT_FORWARD,
            (("if (child.Recipient.BrokerId != state.BrokerId && parent.Attempts == 0 &&",
              "if (child.Recipient.BrokerId != state.BrokerId && parent.Status == MessageStatus.Refused) return \"amendment_predecessor_not_delivered\";\n        if (child.Recipient.BrokerId != state.BrokerId && parent.Attempts == 0 &&", 1),),
            "AMENDMENT_AMBIGUOUS_REFUSAL_WAITS_FOR_PEER"),
    Witness("amendment-missing-bound-too-late", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "network", AMENDMENT_FORWARD,
            (("private const int MissingPredecessorReplyLimit = 3;",
              "private const int MissingPredecessorReplyLimit = 4;", 1),),
            "AMENDMENT_MISSING_PEER_RELEASES_PAIR_AFTER_THREE_REPLIES"),
    Witness("amendment-missing-budget-counts-pending", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (("parent is { Status: MessageStatus.Accepted } && parent.Message.ExpiresAt > Now",
              "parent is { Status: MessageStatus.Submitting } && parent.Message.ExpiresAt > Now", 1),),
            "AMENDMENT_PENDING_PARENT_PRESERVES_RETRY_BUDGET"),
    Witness("amendment-notice-blames-peer", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("m.AmendsMessageId.HasValue && ended.Attempts == 0", "m.AmendsMessageId.HasValue && ended.Attempts < 0", 1),),
            "AMENDMENT_REFUSAL_NOTICE_NAMES_DECIDING_BROKER"),
    Witness("amendment-notice-blames-sender-for-peer", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("m.AmendsMessageId.HasValue && ended.Attempts == 0", "m.AmendsMessageId.HasValue", 1),),
            "AMENDMENT_REFUSAL_NOTICE_NAMES_DECIDING_BROKER"),
    Witness("amendment-unavailable-notice-blames-peer", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("\"amendment_predecessor_unavailable\" or \"amendment_predecessor_not_delivered\" =>", "\"amendment_predecessor_not_delivered\" =>", 1),),
            "AMENDMENT_UNAVAILABLE_NOTICE"),
    Witness("amendment-missing-at-peer-notice-blames-peer", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("\"amendment_predecessor_missing_at_peer\" =>\n                    \"Check that the recipient has the earlier message before sending another correction.\",", "", 1),),
            "AMENDMENT_MISSING_AT_PEER_NOTICE"),
    Witness("amendment-local-mismatch-advice-generic", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("Check the earlier message ID, sender, recipient and conversation before sending a correction.",
              "Check the earlier message.", 1),),
            "AMENDMENT_LOCAL_MISMATCH_NOTICE"),
    Witness("amendment-deadline-release-defers", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("var next = previous.Message.ExpiresAt <= Now", "var next = previous.Message.ExpiresAt < Now", 1),),
            "AMENDMENT_RELEASE_AT_DEADLINE_RETAINS_ATTEMPT"),
    Witness("amendment-expired-attempt-ignored", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (("child.Recipient.BrokerId != state.BrokerId && parent.Attempts == 0 &&", "child.Recipient.BrokerId != state.BrokerId &&", 1),),
            "AMENDMENT_ATTEMPTED_EXPIRY_REMAINS_ELIGIBLE"),
    Witness("amendment-saved-limit-tries-again", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("string? failure = r.MissingPredecessorReplies >= MissingPredecessorReplyLimit",
              "string? failure = r.MissingPredecessorReplies > MissingPredecessorReplyLimit", 1),),
            "AMENDMENT_SAVED_MISSING_BUDGET_EXHAUSTED"),
    Witness("amendment-saved-negative-accepted", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (("row.MissingPredecessorReplies < 0 ||", "", 1),), "AMENDMENT_SAVED_NEGATIVE_COUNT_REFUSED"),
    Witness("amendment-missing-budget-lost-on-open", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (("MissingPredecessorReplies = row.MissingPredecessorReplies",
              "MissingPredecessorReplies = 0", 1),),
            "AMENDMENT_MISSING_BUDGET_SURVIVES_REOPEN_AND_EVIDENCE_WAIT"),
    Witness("amendment-local-evidence-check-peer-only", "src/AgentBroker.Core/BrokerStore.cs", "core", AMENDMENT_CORE,
            (("if (SenderAdmission.CanActuate(principal))\n                {\n                    evidence.CheckAvailability();",
              "if (authenticatedBroker != state.BrokerId && SenderAdmission.CanActuate(principal))\n                {\n                    evidence.CheckAvailability();", 1),),
            "AMENDMENT_LOCAL_EVIDENCE_OUTAGE_REFUSED"),
    Witness("amendment-reopen-omits-history-prune", "src/AgentBroker.Core/BrokerStore.Amendments.cs", "core", AMENDMENT_CORE,
            (("        WriteAmendments(restored, []);",
              "        // Fault control: omit the recovery write.", 1),),
            "AMENDMENT_PARTIAL_PRIVATE_WRITE_RECOVERS"),
    Witness("amendment-reopen-leaves-staging-file", "src/AgentBroker.Core/BrokerStore.Publication.cs", "core", AMENDMENT_CORE,
            (("        RetirePublication();\n    }\n\n    private void CompletePublication()",
              "        // Fault control: keep the recovered staging file.\n    }\n\n    private void CompletePublication()", 1),),
            "AMENDMENT_PARTIAL_STAGED_WRITE_RECOVERS"),
)


# These test-support sources are compiled directly into the selected test assembly.
FIXTURE_RULES = ("--fixture-key-drain-only",)
FIXTURE_AUDIT_SOURCE = "tests/AgentBroker.TestSupport/FixtureKeyAudit.cs"
SCRATCH_AUDIT_SOURCE = "tests/AgentBroker.TestSupport/OwnedScratch.cs"
WITNESSES += (
    Witness("fixture-open-pipe-finalizes-early", FIXTURE_AUDIT_SOURCE, "worker", FIXTURE_RULES, ((
        "outcome = await exit();\n            await streams.WaitAsync(limit);",
        "outcome = await exit();", 1),), "FIXTURE_KEY_SUPERVISOR_DRAIN"),
    # Perturb the memory-only test recorder. Every real baseline safeguard remains in force.
    Witness("fixture-synthetic-baseline-oracle", FIXTURE_AUDIT_SOURCE, "worker", FIXTURE_RULES, ((
        "bool RemoveFake(string name) { attempted.Add(name); return present.Remove(name); }",
        "bool RemoveFake(string name) { attempted.Add(stale); return present.Remove(name); }", 1),),
        "FIXTURE_KEY_BASELINE_REFUSAL"),
    Witness("fixture-key-error-hides-scratch-audit", SCRATCH_AUDIT_SOURCE, "worker", FIXTURE_RULES, ((
        "try { finishKeys?.Invoke(); }\n        catch (Exception error) { failures.Add(error); }",
        "finishKeys?.Invoke();", 1),), "FIXTURE_SCRATCH_BOTH_AUDITS"),
    Witness("fixture-success-before-audit", SCRATCH_AUDIT_SOURCE, "worker", FIXTURE_RULES, ((
        "void PassAfterCleanup(int assertions) => passingAssertions = assertions;",
        'void PassAfterCleanup(int assertions) => Console.WriteLine($"RESULT=PASS assertions={assertions}");', 1),),
        "FIXTURE_SCRATCH_RESULT_ORDER"),
    Witness("fixture-owned-key-delete-omitted", FIXTURE_AUDIT_SOURCE, "worker", FIXTURE_RULES, ((
        "bool RemoveFake(string name) { attempted.Add(name); return present.Remove(name); }",
        "bool RemoveFake(string name) { attempted.Add(name); return false; }", 1),),
        "FIXTURE_KEY_REGISTERED_DELETE"),
)
EXPECTED_COUNTS[("worker", FIXTURE_RULES)] = 4


WITNESSES += (
    Witness("ack-cutoff-guard-removed", STORE, "core", ("--ack-cutoff-states-only",),
            (("""            if (previous.Message.ExpiresAt <= decidedAt - RecordGrace)
            {
                changed = false;
                Fail("recipient_mismatch");
            }
""", "", 1),),
            "ACK_CUTOFF_STATES: Accepted, Expired and Held keep their pre-cutoff answers and refuse at retention cutoff without a commit"),
    Witness("ack-first-retention", STORE, "core", ("--hygiene-only",),
            (("previous.Message.ExpiresAt <= decidedAt - RecordGrace",
              "previous.Status == outcome && previous.Message.ExpiresAt <= decidedAt - RecordGrace", 1),),
            "ACK_FIRST_RETENTION: a first final acknowledgement is retained one tick before its cutoff and refused without a transition at the cutoff"),
    Witness("ack-cutoff-prunes-submitted", STORE, "core", ("--hygiene-only",),
            (("if (previous.Message.ExpiresAt <= decidedAt - RecordGrace)\n            {",
              "if (previous.Message.ExpiresAt <= decidedAt - RecordGrace)\n            {\n"
              "                if (previous.Status == MessageStatus.Submitted) state.Messages.Remove(previous);", 1),),
            "ACK_FIRST_RETENTION: a first final acknowledgement is retained one tick before its cutoff and refused without a transition at the cutoff"),
    Witness("ack-commit-retention", STORE, "core", ("--hygiene-only",),
            (("return Tombstoned(next) ? Render(ToTombstone(next), \"\") : next;",
              "return Stored(messageId, null, out _)!;", 1),),
            "ACK_COMMIT_RETENTION: an acknowledgement decided in retention returns its receipt when its commit crosses the cutoff"),
    Witness("peer-receipt-raw-read", "src/AgentBroker.Core/BrokerStore.MailboxForwarding.cs", "core", ("--peer-receipt-only",),
            (("            ExpireReceipts();\n            var receipt = state.Messages.Find(r => r.Message.Id == id);",
              "            var receipt = state.Messages.Find(r => r.Message.Id == id);", 1),),
            "PEER_RECEIPT_READ_BOUNDARY: a paired receipt read expires and prunes ordinary and corrected messages on the local deadline while preserving peer visibility"),
    Witness("queued-wake-recounts-on-reentry", _wait_source, "core", ("--waiting-mail-only",),
            (("if (observation.QueuedSettlement == receipt.UpdatedAt)",
              "if (observation.QueuedWakeTimestamp.HasValue && observation.QueuedSettlement == receipt.UpdatedAt)", 1),),
            "WAITING_CODEX_QUEUE_POLICY_REOBSERVES_ONCE"),
)


# Worker controls for the served guide and the pending-inbox explanation.
EXPECTED_COUNTS[("worker", ("--instructions-only",))] = 38
EXPECTED_COUNTS[("worker", ("--pending-inbox-only",))] = 48
EXPECTED_COUNTS[("worker", ("--watch-auto-parent-only",))] = 15

WITNESSES += (
    Witness("guide-card-version", "tools/AgentBroker.Worker/BrokerInstructions.cs", "worker", ("--instructions-only",),
            (("Guide: get_agent_guide v1.", "Guide: get_agent_guide v2.", 1),),
            "GUIDE_CONTRACT: tool, version and discovery text agree on each surface (main card)"),
    Witness("guide-modified-byte", "tools/AgentBroker.Worker/Guide/agent-guide.txt", "worker", ("--instructions-only",),
            (("The message text limit is 16 KiB.", "The message text limit is sixteen KiB.", 1),),
            "GUIDE_VERSION_PINNED: embedded guide bytes match the pinned version digest"),
    Witness("guide-watch-meaning", "modules/AgentBroker/Guide/agentbroker-guide.html", "worker", ("--instructions-only",),
            (("Four scans in a row failed.", "Five scans in a row failed.", 1),),
            "GUIDE_WATCHER_TABLE_PARITY: the served and human guides give each of the nine watcher exits the same meaning and next step"),
    Witness("guide-refusal-mapping", "src/AgentBroker.Core/BrokerStore.cs", "worker", ("--instructions-only",),
            (("LocalSenderRefusal.BridgeUnverified => \"bridge_unverified\",", "LocalSenderRefusal.BridgeUnverified => \"direct_unverified\",", 1),),
            "GUIDE_REFUSAL_CATEGORIES: each local assessment writes the category defined for it in the served guide"),
    Witness("guide-attempt-accounting", "tools/AgentBroker.Worker/Adapters/CodexQueueAdapter.cs", "worker", ("--instructions-only",),
            (("keepSlot = true;", "keepSlot = false;", 1),),
            "GUIDE_CODEX_LIMITS: the guide reflects launch attempts, same-chat spacing, both hourly ceilings and the outstanding window"),
    Witness("guide-resource-trimmed", "tools/AgentBroker.Worker/AgentGuide.cs", "worker", ("--instructions-only",),
            (("return Document.Text;", "return Document.Text.TrimEnd();", 1),),
            "GUIDE_SERVED: tool, resources, prompts and initialization expose the canonical guide and its separate local profile"),
    Witness("guide-local-loopback-refused", "tools/AgentBroker.Worker/AgentGuide.cs", "worker", ("--instructions-only",),
            (("!IPAddress.IsLoopback(address)", "address.Equals(IPAddress.Loopback) || !IPAddress.IsLoopback(address)", 1),),
            "GUIDE_LOCAL_ONLY: all five content readers require the local transport and allow ordinary local reads"),
    Witness("guide-pending-later-snapshot", "tools/AgentBroker.Worker/BrokerTools.Inbox.cs", "worker", ("--pending-inbox-only",),
            (("pending = wait ?? runtime.Store.ObservePendingInbox(session);", "pending = runtime.Store.ObservePendingInbox(session);", 1),),
            "PENDING_MAILBOX_ONLY: policy, exclusion reasons and uncapped eligibility come from the decisive wait read; other hints report current visible mail"),
    Witness("guide-auto-parent-unusable", "tools/AgentBroker.Worker/InboxWatchClient.cs", "worker", ("--watch-auto-parent-only",),
            (("row.Adapter == \"claude-native\"", "row.Adapter == \"synthetic-unmatched-adapter\"", 1),),
            "WATCH_AUTO_PARENT: supported bound launch reads an empty inbox, then reports the later ID without an acknowledgement"),
    Witness("guide-whoami-pending-omitted", "tools/AgentBroker.Worker/BrokerTools.cs", "worker", ("--advisory-kinds-only",),
            (("if (session is null) throw ToolFailure(code);\n        ObserveInboxParticipant(session.Address);\n        return session;", "if (session is null) throw ToolFailure(code);\n        return session;", 1),),
            "ADVISORY_KINDS_EXACT_SET: the advisory kinds in this run's actual worker tool results are exactly agentbroker.pending_messages and agentbroker.recovery_guidance"),
)


def group_key(project: str, args: tuple[str, ...]) -> str:
    return project + ":" + " ".join(args)


def selected_groups(selected: list[Witness], extra=()) -> list[tuple[str, tuple[str, ...]]]:
    return sorted({(w.project, w.args) for w in selected} | set(extra))


def verify_execution(project: str, text: str, built: dict) -> None:
    marker, fields = PROOF_FIELDS[project]
    lines = text.splitlines()
    if lines.count(marker) != 1:
        raise RuntimeError("EXECUTION_WITNESS: " + project)
    for field, component in fields.items():
        observed = [line.removeprefix(field + "=") for line in lines if line.startswith(field + "=")]
        if observed != [built[component]["sha256"].upper()]:
            raise RuntimeError("EXECUTION_HASH: " + field)


def verify_healthy(project: str, args: tuple[str, ...], outcome: dict, built: dict, expected_count: int) -> dict:
    verify_execution(project, outcome["stdout"], built)
    if outcome["exitCode"] != 0:
        raise RuntimeError("HEALTHY_GROUP_FAILED: " + group_key(project, args))
    if project == "core":
        if args not in CORE_SUMMARIES:
            raise RuntimeError("UNSUPPORTED_CORE_GROUP: " + repr(args))
        pattern = r"(?m)^" + re.escape(CORE_SUMMARIES[args]) + r": ([1-9][0-9]*) assertions passed\.\r?$"
    else:
        pattern = r"(?m)^RESULT=PASS assertions=([1-9][0-9]*)\r?$"
    counts = re.findall(pattern, outcome["stdout"])
    if counts != [str(expected_count)] or re.search(r"(?m)^RESULT=FAIL\r?$", outcome["stdout"]):
        raise RuntimeError("HEALTHY_INVENTORY: " + group_key(project, args))
    return {"group": group_key(project, args), "expectedCount": expected_count, "observedCount": int(counts[0]), "artifacts": built}


def verify_failure(w: Witness, outcome: dict, built: dict) -> list[str]:
    verify_execution(w.project, outcome["stdout"], built)
    lines = [line.strip() for line in outcome["stderr"].splitlines() if line.strip()]
    failures = re.findall(r"(?m)^System\.InvalidOperationException: ([^\r\n]+)", outcome["stderr"])
    if outcome["exitCode"] != 1 or not lines or lines[0] != "System.InvalidOperationException: " + w.expected or failures != [w.expected]:
        raise RuntimeError("NAMED_MUTATION_FAILURE: " + w.name)
    if w.project in ("worker", "network") and len(re.findall(r"(?m)^RESULT=FAIL\r?$", outcome["stdout"])) != 1:
        raise RuntimeError("MUTATION_RESULT: " + w.name)
    return failures


def verify_mutant_rebuilt(w: Witness, before: dict, after: dict, started_ns: int) -> None:
    if after[w.component]["sha256"] == before[w.component]["sha256"] or after[w.component]["mtimeNs"] < started_ns:
        raise RuntimeError("MUTANT_NOT_REBUILT: " + w.name)


def open_exclusive(path: Path):
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes
        import msvcrt
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
        kernel.CreateFileW.restype = wintypes.HANDLE
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        kernel.CloseHandle.restype = wintypes.BOOL
        handle = kernel.CreateFileW(str(path), 0xC0000000, 0, None, 3, 0x80, None)
        if handle == ctypes.c_void_p(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            fd = msvcrt.open_osfhandle(handle, os.O_RDWR | os.O_BINARY)
        except BaseException:
            kernel.CloseHandle(handle)
            raise
        try:
            return os.fdopen(fd, "r+b", buffering=0)
        except BaseException:
            os.close(fd)
            raise
    import fcntl
    stream = path.open("r+b", buffering=0)
    try:
        fcntl.flock(stream.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        return stream
    except BaseException:
        stream.close()
        raise


def write_all(stream, raw: bytes) -> None:
    stream.seek(0)
    stream.truncate(len(raw))
    offset = 0
    while offset < len(raw):
        count = stream.write(raw[offset:])
        if count is None or count <= 0:
            raise OSError("Source write did not advance.")
        offset += count
    stream.flush()
    os.fsync(stream.fileno())


def write_owned(path: Path, expected: bytes, replacement: bytes, writer=None) -> None:
    # Windows FileShare.None covers comparison, write, and partial-failure recovery.
    # POSIX uses advisory flock; callers still need sole worktree ownership there.
    with open_exclusive(path) as stream:
        if stream.read() != expected:
            raise RuntimeError("FOREIGN_SOURCE_EDIT: " + str(path))
        try:
            (write_all if writer is None else writer)(stream, replacement)
        except BaseException as write_error:
            try:
                write_all(stream, expected)
            except BaseException as recovery_error:
                raise RuntimeError(f"OWNED_SOURCE_WRITE_AND_RECOVERY_FAILED: {write_error!r}; {recovery_error!r}") from recovery_error
            raise


class Runner:
    def __init__(self, evidence: Path, selected: list[Witness], inventory: dict, extra_groups=()) -> None:
        self.evidence = evidence
        self.serial = 0
        self.groups = selected_groups(selected, extra_groups)
        self.inventory = {group_key(*g): inventory[group_key(*g)] for g in self.groups}
        self.sources = sorted({w.source for w in selected})
        self.original = {s: (ROOT / s).read_bytes() for s in self.sources}
        self.steps: list[dict] = []
        self.active: tuple[str, bytes] | None = None
        self.mutation_attempted = False
        self.cleanup_errors: list[dict] = []
        for source, raw in self.original.items():
            backup = self.evidence / "originals" / source
            backup.parent.mkdir(parents=True, exist_ok=True)
            backup.write_bytes(raw)

    def run(self, label: str, argv: list[str], timeout: int) -> dict:
        self.serial += 1
        prefix = f"{self.serial:03d}-{label.replace(':', '-')}"
        out = self.evidence / (prefix + ".stdout.txt")
        err = self.evidence / (prefix + ".stderr.txt")
        env = dict(os.environ, DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
        started = time.time()
        from fixture_key_supervisor import FixtureKeyRun
        with FixtureKeyRun(ROOT, argv, env, report=self.evidence / (prefix + ".fixture-keys.log")) as keys, \
                out.open("wb") as stdout, err.open("wb") as stderr:
            proc = keys.run(argv, timeout, cwd=ROOT, stdout=stdout, stderr=stderr, stdin=subprocess.DEVNULL)
        step = {"label": label, "argv": argv, "exitCode": proc.returncode, "seconds": round(time.time() - started, 1), "stdoutFile": out.name, "stderrFile": err.name}
        self.steps.append(step)
        print(f"EXIT {label}: {proc.returncode}", flush=True)
        return {**step, "stdout": out.read_bytes().decode("utf-8", "replace"), "stderr": err.read_bytes().decode("utf-8", "replace")}

    def artifacts(self, project: str) -> dict:
        result = {}
        for name in PROOF_FIELDS[project][1].values():
            path = ROOT / PROJECTS[project][1] / name
            result[name] = {"name": name, "sha256": sha256(path.read_bytes()), "mtimeNs": path.stat().st_mtime_ns}
        return result

    def build(self, project: str, label: str) -> dict:
        restored = self.run(label + "-restore", ["dotnet", "restore", PROJECTS[project][0], "--disable-build-servers"], 600)
        if restored["exitCode"] != 0:
            raise RuntimeError("RESTORE_FAILED: " + label)
        built = self.run(label, ["dotnet", "build", PROJECTS[project][0], "-c", "Release", "--no-restore", "--no-incremental", "--disable-build-servers", "-warnaserror", "-p:UseSharedCompilation=false"], 600)
        if built["exitCode"] != 0:
            raise RuntimeError("BUILD_FAILED (a compile error never qualifies a witness): " + label)
        return self.artifacts(project)

    def test(self, project: str, label: str, args: tuple[str, ...], built: dict) -> dict:
        self.verify_current_artifacts(project, built)
        dll = str(Path(PROJECTS[project][1]) / PROJECTS[project][2])
        outcome = self.run(label, ["dotnet", dll, *args], 300)
        self.verify_current_artifacts(project, built)
        verify_execution(project, outcome["stdout"], built)
        return outcome

    def verify_current_artifacts(self, project: str, built: dict) -> None:
        current = self.artifacts(project)
        if {k: v["sha256"] for k, v in current.items()} != {k: v["sha256"] for k, v in built.items()}:
            raise RuntimeError("ARTIFACT_CHANGED_OUTSIDE_BUILD: " + project)

    def restore(self) -> None:
        if self.active is not None:
            source, changed = self.active
            original = self.original[source]
            current = (ROOT / source).read_bytes()
            if current == changed:
                write_owned(ROOT / source, changed, original)
            elif current != original:
                raise RuntimeError("FOREIGN_SOURCE_EDIT: " + source)
            self.active = None
        for source, raw in self.original.items():
            if (ROOT / source).read_bytes() != raw:
                raise RuntimeError("RESTORE_MISMATCH_OR_FOREIGN_EDIT: " + source)

    def healthy(self, phase: str) -> dict:
        built = {project: self.build(project, f"{phase}-build-{project}") for project in sorted({g[0] for g in self.groups})}
        proofs = []
        for project, args in self.groups:
            outcome = self.test(project, f"{phase}-{project}{'-'.join(args)}", args, built[project])
            proofs.append(verify_healthy(project, args, outcome, built[project], self.inventory[group_key(project, args)]))
        return {"artifacts": built, "groups": proofs}

    def witness(self, w: Witness, healthy: dict) -> dict:
        raw = self.original[w.source]
        changed = raw
        for before, after, count in w.replacements:
            changed = replace_exact(changed, before, after, count)
        started_ns = time.time_ns()
        record = {"name": w.name, "source": w.source, "expected": w.expected, "sourceBeforeSha256": sha256(raw), "sourceAfterSha256": sha256(changed)}
        primary = None
        try:
            self.mutation_attempted = True
            self.active = (w.source, changed)
            write_owned(ROOT / w.source, raw, changed)
            after = self.build(w.project, w.name + "-build")
            before = healthy["artifacts"][w.project]
            verify_mutant_rebuilt(w, before, after, started_ns)
            record["componentProof"] = {"before": before, "after": after}
            outcome = self.test(w.project, w.name + "-run", w.args, after)
            record["failedChecks"] = verify_failure(w, outcome, after)
            record["exitCode"] = outcome["exitCode"]
            record["verdict"] = "FIRED"
            print(f"FIRED {w.name}: {record['failedChecks']}", flush=True)
            return record
        except BaseException as error:
            primary = error
            raise
        finally:
            try:
                self.restore()
            except BaseException as restore_error:
                self.cleanup_errors.append({"phase": w.name, "error": f"{type(restore_error).__name__}: {restore_error}"})
                if primary is None:
                    raise


def cleanup_owned(runner: Runner, baseline: dict | None, report: dict) -> bool:
    sources_ready = True
    try:
        runner.restore()
    except BaseException as restore_error:
        sources_ready = False
        report["sourceCleanupError"] = f"{type(restore_error).__name__}: {restore_error}"
    report["artifactCleanupAttempted"] = False
    report["artifactsRestored"] = None
    if runner.mutation_attempted:
        report["artifactsRestored"] = False
        if not sources_ready or baseline is None:
            report["artifactCleanupError"] = "Rebuild refused: original sources or baseline artifact snapshot unavailable."
        else:
            report["artifactCleanupAttempted"] = True
            try:
                restored = runner.healthy("restored")
                report["restored"] = restored
                for project, components in baseline["artifacts"].items():
                    if {k: v["sha256"] for k, v in components.items()} != {k: v["sha256"] for k, v in restored["artifacts"][project].items()}:
                        raise RuntimeError("RESTORED_ARTIFACT_MISMATCH: " + project)
                report["artifactsRestored"] = True
            except BaseException as restore_error:
                report["artifactCleanupError"] = f"{type(restore_error).__name__}: {restore_error}"
    # On every exit path, a failed rebuild included (N-shared-runner-exit-paths-01, marathon-1106 DECISIONS 30 and 31): what
    # the bin folders hold now, each project read on its own, compared by the reader with report["baseline"].
    report["finalArtifacts"] = final_artifacts(runner.groups)
    report["witnessCleanupErrors"] = runner.cleanup_errors
    return sources_ready and (not runner.mutation_attempted or report["artifactsRestored"] is True)


def final_artifacts(groups) -> dict:
    """The groups' projects' artefacts as they are on disk now, each file read on its own: present ones by SHA-256, and a
    missing or unreadable one recorded as such ({"state": "missing"}, {"state": "unreadable", "error": ...}), never left
    out. Takes the groups, not the Runner, so a run whose Runner could not start records them too (Codex's review)."""
    result = {}
    for project in sorted({group[0] for group in groups}):
        identities = {}
        for name in PROOF_FIELDS[project][1].values():
            path = ROOT / PROJECTS[project][1] / name
            try:
                identities[name] = ({"name": name, "sha256": sha256(path.read_bytes()), "mtimeNs": path.stat().st_mtime_ns}
                                    if path.is_file() else {"name": name, "state": "missing"})
            except BaseException as error:
                identities[name] = {"name": name, "state": "unreadable", "error": f"{type(error).__name__}: {error}"}
        result[project] = identities
    return result


def write_report(evidence: Path, report: dict) -> bool:
    """results.json, or, when it cannot be written, the same report on stdout after a REPORT_WRITE_FAILED line: the report
    is the run's only record, and its write was unguarded (N-shared-runner-exit-paths-01)."""
    text = json.dumps(report, indent=2, default=str)
    try:
        (evidence / "results.json").write_text(text, encoding="utf-8")
        return True
    except BaseException as error:
        print(f"REPORT_WRITE_FAILED {type(error).__name__}: {error}; the report follows", flush=True)
        # The printed report is the record now, and the run exits 1, so it must not say PASS (Codex's review, finding 2).
        report["reportWriteError"] = f"{type(error).__name__}: {error}"
        if report.get("verdict") == "PASS":
            report["verdict"] = "FAIL"
        print(json.dumps(report, indent=2, default=str), flush=True)
        return False


def check_anchors(selected: list[Witness]) -> int:
    """Every selected witness's replacements applied in memory, IN ORDER, through the replace_exact that Runner.witness
    uses (AgentBroker 1.10.5 marathon, lane T). Each anchor's count is therefore asserted against the very bytes it will
    meet under --apply: a second replacement is counted after the first has been made, not against the file as it is.
    Nothing is built, written or started. 1 on any witness whose source is missing or whose anchor count is wrong."""
    bad = 0
    for w in selected:
        # A witness --apply would refuse is not healthy either (round 2, T2-3): its project must be known and its healthy
        # group pinned in EXPECTED_COUNTS, the same two conditions main() enforces before any build.
        if w.project not in PROJECTS or EXPECTED_COUNTS.get((w.project, w.args)) is None:
            print(f"UNPINNED {w.name}: {group_key(w.project, w.args)}")
            bad += 1
            continue
        path = ROOT / w.source
        if not path.is_file():
            print(f"NO_SOURCE {w.name}: {w.source}")
            bad += 1
            continue
        original = path.read_bytes()
        changed = original
        for before, after, count in w.replacements:
            try:
                changed = replace_exact(changed, before, after, count)
            except RuntimeError as error:
                print(f"STALE {w.name}: {error}")
                bad += 1
                break
    print(f"{len(selected)} witnesses, {bad} stale")
    return 1 if bad else 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--check", action="store_true",
                        help="assert every selected witness's anchor counts in order, in memory; builds and writes nothing")
    parser.add_argument("--case", action="append", choices=[w.name for w in WITNESSES])
    parser.add_argument("--output", type=Path)
    parser.add_argument("--healthy-group", action="append", default=[], metavar="PROJECT:--MODE",
                        help="Explicitly add a healthy group; never adds existing Worker regression implicitly.")
    options = parser.parse_args()
    selected = [w for w in WITNESSES if not options.case or w.name in options.case]
    if options.check:
        if options.apply:
            raise SystemExit("--check reads only; it cannot be combined with --apply")
        # N-bd-int-w3-16: --check reads every witness. A --case narrowed it to the selection and still printed the
        # "N witnesses, 0 stale" summary the offline row accepts for the whole inventory, and --output and --healthy-group
        # were ignored; each is refused, as mutate-selftest-guards.py --check-patterns refuses --only.
        if options.case or options.output is not None or options.healthy_group:
            raise SystemExit("--check reads every witness; it cannot be combined with --case, --output or --healthy-group")
        return check_anchors(selected)
    extras = []
    for text in options.healthy_group:
        project, separator, mode = text.partition(":")
        if separator != ":" or project not in PROJECTS or not mode.startswith("--") or " " in mode:
            raise SystemExit("Invalid --healthy-group: " + text)
        extras.append((project, (mode,)))
    groups = selected_groups(selected, extras)
    missing = [group_key(*g) for g in groups if EXPECTED_COUNTS.get(g) is None]
    if not options.apply:
        for w in selected:
            print(f"{w.name}: {w.source} -> {w.project} {' '.join(w.args)} must fail '{w.expected}'")
        print(json.dumps({"selectedSources": sorted({w.source for w in selected}), "healthyGroups": [group_key(*g) for g in groups],
                          "unpinnedInventory": missing, "status": "PLAN_ONLY_NOT_QUALIFICATION", "childProcessesStarted": 0}))
        return 0
    if missing:
        raise SystemExit("UNPINNED_HEALTHY_INVENTORY (no build started): " + ", ".join(missing))
    if options.output is None:
        raise SystemExit("--output is required with --apply")
    inventory = {group_key(*g): EXPECTED_COUNTS[g] for g in groups}
    evidence = (ROOT / options.output).resolve()
    if evidence.exists():
        raise SystemExit("--output must be a new directory")
    evidence.mkdir(parents=True)
    report = {"started": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "witnesses": [], "expectedInventory": inventory}
    runner = None
    healthy = None
    primary = None
    try:
        # Inside the guarded block (N-shared-runner-exit-paths-01): a runner that cannot write its source backups still
        # leaves a report saying so.
        runner = Runner(evidence, selected, inventory, extras)
        report["sourcesBefore"] = {s: sha256(b) for s, b in runner.original.items()}
        report["groups"] = [group_key(*g) for g in runner.groups]
        healthy = runner.healthy("baseline")
        report["baseline"] = healthy
        for w in selected:
            report["activeWitness"] = w.name
            report["witnesses"].append(runner.witness(w, healthy))
    except BaseException as error:
        primary = error
        report["error"] = f"{type(error).__name__}: {error}"
    cleanup_ok = False
    if runner is None:
        # The Runner failed while it backed the sources up, so nothing was mutated or rebuilt; its groups are known, and
        # their artefacts are recorded as on every other exit path (Codex's review of lane 1108-t, finding 1).
        report.update(finalArtifacts=final_artifacts(groups))
    else:
        try:
            cleanup_ok = cleanup_owned(runner, healthy, report)
        except BaseException as error:
            report["cleanupError"] = f"{type(error).__name__}: {error}"
    fired = len(report["witnesses"]) == len(selected) and all(item["verdict"] == "FIRED" for item in report["witnesses"])
    verdict = "PASS" if primary is None and cleanup_ok and fired else "FAIL"
    report["sourcesAfter"] = {}
    for source in (runner.sources if runner is not None else ()):
        try:
            report["sourcesAfter"][source] = sha256((ROOT / source).read_bytes())
        except OSError as error:
            report["sourcesAfter"][source] = "UNREADABLE: " + repr(error)
    report["sourcesRestored"] = runner is not None and report["sourcesAfter"] == report.get("sourcesBefore")
    report["steps"] = runner.steps if runner is not None else []
    report["verdict"] = verdict if report["sourcesRestored"] else "FAIL"
    report["finished"] = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
    written = write_report(evidence, report)
    print(json.dumps({"verdict": report["verdict"], "witnesses": len(report["witnesses"]), "fired": sum(item["verdict"] == "FIRED" for item in report["witnesses"]),
                      "sourcesRestored": report["sourcesRestored"], "report": str(evidence / "results.json") if written else None}, indent=2))
    return 0 if report["verdict"] == "PASS" and written else 1


if __name__ == "__main__":
    sys.exit(main())
