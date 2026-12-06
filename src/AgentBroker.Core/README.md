# AgentBroker state core

This library provides an exclusive owner lease, volatile exact-incarnation session registrations, paired
peer records, and an atomic durable message journal. It opens no network listener, discovers no machine,
authenticates no transport, wakes no agent, and completes no agent work.

The caller supplies the authenticated broker identity after checking the transport and its pairing
policy. Local registration and peer authorization are privileged local-control operations. A directory
listing is not authorization, and remote readiness/availability still belongs to the federation adapter.

`Accept` journals admission, not delivery. `BeginDelivery` durably claims one message before its external
submission and prevents a second in-flight claim for the same exact recipient. `CompleteDelivery` records
the caller's receipt. Transport writes remain `Submitted`; `RecordRecipientReceipt` authenticates an
exact recipient acknowledgement separately. `Delivered` still does not prove execution, response
completion, or appearance in a vendor conversation UI.

Failed durable writes leave both the prior file and published in-memory state unchanged. Compatible state
is not rewritten merely by opening it, unless an older worker left acknowledged messages in it (see the
tombstone paragraph below). Malformed, missing-required-field, unknown-field, incompatible, or
structurally invalid state is refused without replacing its bytes; recovery requires an explicit repair.
Unknown fields are refused so an older build cannot silently erase state written by a newer schema.

A process restart changes unresolved `Submitting`/`Submitted` entries to `Uncertain`. Revoking a peer refuses its
queued/held messages, and marks an already submitting message `Uncertain`: revocation cannot recall a
request that may already have reached an adapter. Late completion for that revoked claim is refused.
Explicit recipient receipts can reconcile uncertainty; ambiguous native input is never blindly replayed.
`ReleaseUnsubmittedClaim` is reserved for an adapter's authoritative proof that no model input was
submitted, including the exact typed native busy guard. It restores the same accepted message/UUID and
unconsumed submission attempt, or expires it when its deadline passed. For a paired correction, the
last allowed missing-predecessor reply can instead settle the claim as `Refused` with reason
`amendment_predecessor_missing_at_peer`. Generic failures/timeouts must
complete `Uncertain`. Callers must serialize claim/submission/release per message and back off deferred
claims; this API does not provide a native reservation or an automatic retry loop.

Expired queued/held messages cannot start. An authenticated duplicate retains the original receipt after
session disconnection or expiry. Local and paired receipt queries apply the 24-hour retention deadline after
message expiry. Deduplication is bounded by that retention, not a lifetime guarantee.

An ordinary public message this broker sent leaves `broker-state.json` once it is `Delivered` or `Refused` and is kept as a
tombstone in `broker-tombstones.jsonl`: every field except the text, plus the text's SHA-256. A retry
carrying the original text recovers the original receipt; any other text collides. `FindReceipt` and
`Messages` answer a tombstone with an empty `Text`. `FindReceiptWithText` looks up a full record without applying
expiry. `PeerReceiptWithText` applies expiry first and returns only a full record visible to the requesting
peer on that route. A tombstoned or unknown ID returns 404 to the peer. `Held`, `Expired`, and every message from a
paired broker keep their text. Tombstones follow the same retention. `BrokerLimits.MaximumMessages` counts
only messages with text, and `MaximumTombstones` bounds tombstones and those messages together, so an
acknowledgement always has room. The journal is appended (tombstone first, then the snapshot without the
message, so a crash between them leaves the snapshot authoritative), ignores a torn last line, refuses any
other malformed line, and is compacted once its dead lines outnumber live ones by 4,096. The snapshot keeps
schema 1, so a 1.0.4 Worker can read the full ordinary public messages in it. That Worker reports an
unknown receipt for an ordinary public ID held only in the tombstone journal.

`broker-amendments-v1.json` holds corrections and their later tombstones. Each child refers to its
predecessor by ID and binds that link to the child's original identity. The store counts corrections
together with ordinary mail for queue and history limits. The 1.10.16 Worker continues to forward
ordinary mail after rollback. Full corrections and their tombstones stay on disk through rollback.
After upgrade the Worker can read records still within retention and deliver an eligible correction
with its link. Preserve the entire store directory when copying it offline.

Since 1.10.6 the same directory holds the report-only `broker-events.jsonl` (`BrokerEventLog`), rotated once
to `broker-events.1.jsonl` at 1 MiB. The store appends an `advisory_withheld` line, never message text, after
a commit that cancels an unadmitted uncertainty advisory because its source settled. A commit that admits
a native-cause advisory after the grace period records an `advisory_admitted` line containing the source
message ID, exact recipient, uncertainty time and admission time. The store never reads the file,
and a failed write is counted into the next line, never into the commit. `AppendEvent(JsonObject)` is the
worker's one way into the same file (its `discovery_pass`, `session_forgotten` and `native_submission_stage`
lines). The caller writes `event` first, then its payload, never `eventAt`, and never reuses an object it
passed: the store takes ownership, and the sink may add `eventsLost`. Under the store gate, AppendEvent stamps
`eventAt`, which so comes last, from the store clock in `advisory_withheld`'s format, and hands the line
to the sink; it reads the clock and calls the sink, neither of which takes the gate again. It throws only for
a null line and writes nothing after `Dispose`. The sink refuses, and counts like a failed write, a line whose
`event` is not 1 to 48 characters of `a-z`, `0-9` and `_` starting with a letter, or one over
`BrokerEventLog.MaximumLineBytes` (64 KiB) once encoded. An advisory for a native-cause
`Uncertain` source (`native_` reason), and since 1.10.14 for a Codex queue wake's (`codex_wake_` reason,
`WakeOnly`), is admitted only `UncertainAdvisoryGrace` (120 s) after it became owed, on monotonic time in
this process.
In-flight and uncertain records count toward per-recipient queue bounds. Session leases, current receive
capability, privacy changes, idle state, and wake capability are rechecked before a local claim. Unknown
activity permits a claim only with explicit `NativeIdleGuard` plus receive/wake capabilities; the
adapter must then enforce an authoritative native idle guard. Known busy/approval/interrupted states
remain queued. New
session incarnations supersede only the same exact session ID; queued messages are never redirected to a
replacement incarnation by matching a title or project path.

Storage currently uses a complete JSON snapshot for each actual durable transition, so write work is
linear in retained journal size. Default bounds permit 4,096 messages with 16 KiB of UTF-8 text each,
64 MiB of raw text before metadata/JSON escaping, and escaping can make the file substantially larger.
Idle delivery polls do not write snapshots. An append journal or another transactional store, retention
tuning, and measured throughput limits remain production work; these tests do not establish capacity
or latency for a busy workstation federation.

The test harness is package-free and uses only synthetic records and directories beneath its build
output. From the repository root:

```powershell
dotnet build tests\AgentBroker.Core.Tests\AgentBroker.Core.Tests.csproj -c Release --nologo -v:minimal
.\tests\AgentBroker.Core.Tests\bin\Release\net10.0\AgentBroker.Core.Tests.exe
```
