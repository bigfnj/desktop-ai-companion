# Claude native peer adapter

This package-free protocol/identity library is used by the shipped AgentBroker worker. Its enabled Claude
submission path constructs the protected production credential source; discovery does not. The library has
no installer, executable entry point, MCP server, discovery loop or user configuration writer. The separate
metadata diagnostic reads only explicit numeric registry JSON targets. Deterministic checks use fake
connections and in-memory credentials; the pipe-security check opens only its own random synthetic Windows
pipe. They do not contact Claude or read native credentials.

Exact reviewed executable versions and SHA-256 values come from the embedded
[pin document](../AgentBroker.Pins/agentbroker-pins.json), exposed by `EngineProfile.Verified` in
[NativePeerModels.cs](NativePeerModels.cs). The smoke probe reports `verified_native_runtime`: the same executable
may be shipped by a CLI or an editor extension, so its version does not establish who hosts it.

These profiles do not establish the version or behavior of a Desktop-bundled runtime.
Source equivalence and reproducible static inspection are recorded in [VERIFICATION.md](VERIFICATION.md).
Without an `IPublisherImageTrust`, unknown versions or hashes are refused before a connection or credential read.
An update-tolerant caller can supply that publisher check; an unpinned send then requires its success on the
connected held image and equality with the discovery-attested hash before credentials. This does not establish
the updated build's peer-protocol behavior. Binary hash identifies an exact reviewed profile; caller-supplied
names are not version proof.

Canonicalization follows the inspected public native OJ/YE behavior: accept only a local Windows message
pipe with `cc-msg-` and 32 hex digits, retain an optional `LOCAL` namespace, and ASCII-lowercase the full
canonical `\\.\pipe\...` path before SHA-256. The credential filename is the server PID, that digest,
and the native suffix; its directory is NFC-normalized `CLAUDE_CONFIG_DIR/sessions`, or
`<explicit user home>/.claude/sessions`. Derivation is pure and neither enumerates nor accesses files.

The production transport requests identification-only client SQOS and explicitly checks the connected server's
PID, kernel executable path, current-user SID, image hash, and native creation FILETIME. The adapter then requires
an exact reviewed profile or the caller's update-tolerant publisher check before credentials.
FILETIME is the unsigned result of Win32 `GetProcessTimes`, not `.NET DateTime.Ticks`. Identity is checked
again after credential parsing and before any token is transmitted. The ordinary no-write transport
probe historically passed against a live VS Code 2.1.306 test recipient, before the kernel-path hardening;
it does not validate the new query implementation. Credential access and user input remain separate protected/live checks.

On Windows the factory validates pipe ownership against `WindowsIdentity.User` explicitly. The .NET
`CurrentUserOnly` convenience option compares against the token's default `Owner`, which can differ
from `User` and incorrectly reject a native pipe owned by the current user. The explicit policy requires
an owner equal to the current user, a present non-null DACL, and no write/control grants to identities
other than that user, SYSTEM or Administrators. Unknown/callback ACEs fail closed. The actual connected
server's process token must independently be the current user. These checks repeat during reinspection
before credential authentication; no credential or message is sent merely to test a pipe.

Each connection hashes a retained read-only public executable handle once. `KernelProcessImage` queries
`QueryFullProcessImageNameW` on one retained limited-query process handle; `NativeImageBinding` compares
that kernel path after acquiring the image lease and around reinspection's held-path validation.
A successful limited-query open does not admit an elevated session: `TokenElevation` must verify an
unelevated token. Elevated or unknown elevation is counted and skipped before discovery publishes a candidate.
`native_image_path_mismatch` refuses an acquisition disagreement before credentials, or a later
disagreement before authentication. Both leases survive through the writes; the file sharing mode
denies edits/replacement, and reinspection also checks server PID/start/user/ACL. No hash trust persists
across connections. The kernel path reader refuses UNC, extended UNC, and all paths without a DOS drive
letter, including local volume-GUID and non-DOS device paths. Mapped network drives have not been measured;
a UNC result or a mismatch between kernel and final-handle paths is refused. Supported extended DOS paths
are normalized before comparison. This addresses
the stale module-list path after an executable move. Hashing or signature-checking the file does not prove
the code executing in the process, and separate path samples do not prove atomic mapped-section file identity.
Discovery uses public version metadata only to refuse unsupported updates cheaply;
a supported version still needs the exact full-image hash. Unknown versions never gain trust from
version text alone.

Credential records are strictly bounded to 4,096 bytes and accept only `peerToken` plus optional native
process-start/domain metadata. The parser rejects duplicates, unknown fields, invalid tokens, trailing
documents, and mixed legacy/native start fields. It does not turn the peer token into a managed string.
Input buffers are consumed/zeroed on success and failure; retained token and temporary auth buffers are
zeroed when their ownership ends. The Windows adapter requires the record's exact native creation token
and refuses missing, noncanonical, mixed, or mismatched start metadata. Either exclusive native field
name may carry that exact FILETIME; no epoch conversion grants authority. `pidDomain` is a namespace
hint, never authentication.

Native authorization remains distinct from broker pairing/session sharing. The caller must supply
recipient activity from fresh local metadata, not remote payloads. The registry does not expose mode or
effective inbound settings. Unknown/busy activity always stays held. With `DelegateNativeAdmission=false`
(the default), unknown/bypass recipient mode stays held unless a separately verified setting accepts.
Enabling an adapter may explicitly set `DelegateNativeAdmission=true` for an idle candidate: the native
peer classifier and inbound gate then decide using the recipient's actual current mode/settings. This
attempt remains `SubmittedUnconfirmed`, including when native code holds or refuses it. Any explicitly
supplied local deny/hold is retained. The adapter emits no `from_mode`,
origin wrapper, permission change, forged `selfSent`, or exported child token. A foreign broker message
must never be sent using a child token that native code considers self-sent.

The wire output is only auth JSONL followed by one minimal user JSONL with the caller's stable UUID,
exact recipient session ID, and escaped message text. A completed socket write returns
`SubmittedUnconfirmed`, not delivered/completed/visible. A user-frame write interrupted partway also
remains unconfirmed. No immediate same-connection delivery ACK has been established. Native asynchronous
status/correlation and ordinary Desktop/VS Code UI visibility still need separate verification. This
adapter does not implement durable deduplication; callers must retain the stable UUID and reconcile
uncertain submissions instead of blindly resending.

`NativeSessionMetadata.Parse` is a pure, 262,144-byte-bounded parser for public numeric PID registry JSON.
It returns candidate pipe/session/creation/status hints, not authentication, readiness, or authorization.
Duplicate fields, noncanonical numeric filenames/session IDs, mixed creation fields, malformed records,
and nonlocal/nonmessage pipes fail closed. An exclusive `procStart` hint can carry the native FILETIME
in current publishers, but production discovery must compare it exactly to the OS creation value;
the parser performs no epoch conversion. Display names and transcript/log paths are ignored.
Native status timestamps are state-transition times, with no periodic idle heartbeat. Fresh exact-record
reads, live process creation and public-image checks determine whether the hint belongs to the current
incarnation. Future or pre-process timestamp values are refused; an unchanged idle state does not expire
merely because it is old. The status hint never grants atomic admission authority.

The formatted native peer text cap is 128 KiB UTF8, while Core raw peer content stays 16 KiB. The inspected
native 1 MiB JSONL line guard bounds auth plus escaped user frame; the stricter byte cap allows routing
metadata and control-character escaping without truncation. Larger envelopes refuse before transport
or credentials. This size proof does not establish throughput or live admission.

The separate `MetadataProbe/ProbeNativeMetadata.csproj` diagnostic accepts at most 32 explicit canonical
PIDs. It opens only `<current user home>/.claude/sessions/<PID>.json`, verifies every component and the
final handle's resolved path/attributes before reading, refuses reparse points/hard links, and performs
no directory enumeration, key lookup, native pipe connection, vendor listing, cleanup, or transcript read.
It supports the default config directory only. Each record is capped at the inspected native 256 KiB
bound; output contains aggregate counts/booleans only, with no exception text, paths, PIDs, or session IDs.
Its real reader is separate from and never invokes the protected credential source. Build/run from the
repository root after reviewing the exact PID list:

```powershell
dotnet build tools\AgentBroker.ClaudeAdapter\MetadataProbe\ProbeNativeMetadata.csproj -c Release --nologo -v:minimal
.\tools\AgentBroker.ClaudeAdapter\MetadataProbe\bin\Release\net10.0-windows\ProbeNativeMetadata.exe --help
# Replace 12345 with an explicitly identified native Claude PID. This reads one numeric JSON target.
.\tools\AgentBroker.ClaudeAdapter\MetadataProbe\bin\Release\net10.0-windows\ProbeNativeMetadata.exe 12345
```

`ProtectedPeerCredentialSource` is the production credential reader. The shipped worker constructs it on
every Claude submission while its Claude credentials are enabled (`ClaudeNativeProvider.SubmitAsync`), so
it reads the session's real `sessions\<pid>.<pipe digest>.key` file each time the broker submits to a
native Claude session; discovery never constructs it. Its real target matches protected pattern **H05**
(home `*.key`) and **W06** when inside a workspace. Running it anywhere other than that worker path, the
smoke probe included, still needs action-specific human approval of the exact resolved target through
the platform approval workflow first; a chat reply or an application-level pairing prompt does not
satisfy that requirement. The deterministic tests never construct it and read or create no real or
fixture credential file. The reader rejects reparse components, opens the final component without
following a reparse point, verifies the final handle's resolved path, attributes, link count and size,
and bounds and zeros its read buffer; no test in this repository drives those refusals.

Build and run only the deterministic suite from the repository root:

```powershell
dotnet build tests\AgentBroker.Claude.Tests\AgentBroker.Claude.Tests.csproj -c Release --nologo -v:minimal
.\tests\AgentBroker.Claude.Tests\bin\Release\net10.0-windows\AgentBroker.Claude.Tests.exe
```
