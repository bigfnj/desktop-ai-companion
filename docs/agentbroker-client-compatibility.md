# AgentBroker client compatibility evidence

Compatibility snapshot: 2026-10-22. The ordinary Codex desktop passed one idle wake test through its existing owner. After a client update, public source and read-only connection checks were repeated. This records those limited live results and the remaining acceptance gates.

## Codex observation and update-tolerant delivery, 2026-10-27

Codex discovery now follows the 2026-10-26 Claude amendment below. When the
connected `\\.\pipe\codex-ipc` router fails its exact pin, discovery can still
observe it, provided Windows Authenticode verifies the expected publisher:

- Desktop router: `ChatGPT.exe` inside its `OpenAI.Codex_<version>_<arch>__2p2nqsd0c76g0`
  package directory under `%ProgramFiles%\WindowsApps`, signed by `OpenAI OpCo, LLC`.
  Both the common name and the organization must equal that name exactly. The held
  image and the unsigned `resources\app.asar` archive must be owned by SYSTEM or
  TrustedInstaller and writable by no other principal. Package installation
  verified the archive, and the protected location keeps it unchanged since then.
- Code-hosted router: the current-user `Code.exe` signed by `Microsoft Corporation`,
  plus at least one running Code-owned engine at
  `~/.vscode/extensions/openai.chatgpt-<version>-win32-x64/bin/windows-x86_64/codex.exe`
  signed by `OpenAI OpCo, LLC`.

Only an exact-pin mismatch can fall back to publisher evidence
(`DesktopCompatibilityProfile.IsExactPinMismatch`). A linked image, an
unverifiable process snapshot, another user's process, a changed process
incarnation or a foreign pipe write grant still refuse. Process, user, creation
time, fixed endpoint, pipe ACL, version-1 owner discovery and the bounded frame
checks are unchanged. Verification uses cached revocation data only, so publisher
trust is unavailable when Windows cannot verify it offline.

Every owner binding from such a connection carries `DesktopRouterTrust.PublisherSigned`.
Those rows have no receive, wake or reply capability. A submission to one refuses
before owner rediscovery, transport or model input: `codex_observation_only` in the
worker adapter and `router_observation_only` in the adapter library. An updated
owner that stops advertising `supportsUntrustedAppInput` stays listed without
capabilities; for an exactly pinned router that absence is still a protocol fault.
Status names the failed exact pin and `codex_observation_only` on every pass. The
exact-pin delivery path is unchanged. Sources: `WindowsDesktopConnection.VerifyRouter`,
`WindowsDesktopConnection.VerifyPublisherSignedRouter`, `WindowsPublisherImageTrust`
and the shared `DesktopAdapter` submission guard in `tools/AgentBroker.CodexDesktopAdapter/`;
`CodexNativeProvider.Authorize` and `CodexNativeAdapter.SubmitAsync` in
`tools/AgentBroker.Worker/Adapters/`.

WinVerifyTrust hashes the whole image. No performance saving is claimed for it.
The persistent directory observer still verifies once per connection.

Read-only checks on the development workstation, 2026-10-27: the installed desktop
package `26.1021.3705.0` and VS Code extension `26.1021.22027` both fail their exact
pins (`26.1016.6573.0` / `26.1016.8622.0` and `26.1007.21434`). `ChatGPT.exe` and the
extension engine verified as `OpenAI OpCo, LLC`, and `Code.exe` 1.143.1 as
`Microsoft Corporation`. The packaged image grants write access only to SYSTEM and
TrustedInstaller. The complete publisher router branch passed for both the
installed desktop and Code routers. None of these checks opened the pipe,
initialized the protocol or sent input, so live observation of a running router
is still a separate step.

### Update-tolerant native delivery contract

Since AgentBroker 1.5.0 the module turns the Codex setting below on by default (the
owner's decision of 2026-10-29), and the Claude setting below since the owner's
decision of 2026-11-02; a worker started without them, and the module with them
turned off, keep strict exact pins. For Codex it lets a build that is not exactly
pinned deliver only when every listed runtime check passes. Any
unmet check refuses with `unsupported_capability` before transport. A signature
establishes publisher identity, not protocol compatibility, so the runtime checks
are required in addition to it. Claude has no runtime check of that kind (below), so
its rule is the signature plus the native process identity, and its accepted gap is
the wider one.

**Codex**: `codexUpdateTolerantDelivery` ("Also wake updated Codex builds (publisher
verified)"), on by default since AgentBroker 1.5.0 (the owner's decision of 2026-10-29), effective only
with `codexPeerMessages`; turned off, delivery is the strict mode, exact pins only. Required, all of:

1. Router: an exact pin, or the publisher branch above.
2. Every running Code-owned engine: its exact extension profile, or a same-user
   `Code.exe` child at the OpenAI extension layout with an OpenAI signature
   (`VsCodeCompatibilityProfile.VerifyRunningClientsByPublisher`). This check runs
   on each discovery pass and again immediately before each submission.
3. Same-user server process, PID and creation FILETIME, the fixed endpoint and no
   foreign write grant, rechecked before every frame.
4. `initialize` returns a canonical client ID. Version-1 `thread-owner-discovery`
   for the exact conversation returns the exact owner with
   `supportsUntrustedAppInput:true`, rechecked immediately before version-2
   `thread-follower-start-turn`.
5. The native incarnation (router server PID, creation FILETIME and conversation;
   `codex-thread-v2` leaves the owner client out) matches the recipient address. A changed owner defers as
   `native_owner_changed`.

These stay exactly as in strict mode: recipient binding, recipient-native admission
with `inheritThreadSettings:true` and no permission, model or workspace fields,
immutable deduplicated message IDs, `DeferredNotSubmitted` only for typed no-input results
(the exact typed busy error from the correct owner; on the external-peer path an owner
missing at the pre-submit rediscovery and, since 1.10.6, the pre-frame results: a cancelled
connection-gate wait, a cancelled, timed-out or I/O-failed pre-submit rediscovery, or the
attempt token found spent at the final check, all before any message ID is reserved or turn
request written; the worker allows three pre-frame results in a row per message and settles
the fourth `Uncertain`, while the busy error or a missing owner restarts that count),
`Uncertain` for every other failure once the message ID is reserved (except the router's `no-client-found` answer to
the start-turn request, a final `Rejected` that the worker settles `Refused` `native_admission_refused`), and
paired-broker identity. Tolerant rows carry the same capabilities as
exact rows, including `NativeIdleGuard`, because the submission path and its runtime
checks are the same code.

Not re-proven for an unreviewed build: that the owner still inherits thread
settings, still checks idle twice before injection, and still uses the busy error
to mean "not submitted"; and that the unsigned extension JavaScript still matches
the reviewed renderer bridge and owner manager. Leaving the setting on (the module's
default since 1.5.0) accepts those gaps, which were the reason it was off by default
before. With the mode enabled in both provider and adapter, a completed discovery
pass reports publisher-verified off-pin components in one
`codex_update_tolerant_delivery` note, separate from adapter errors. This includes
an idle component with no open chat or a skipped owner lookup. The note names
installed versions from the exact-pin refusals, states unknown versions explicitly,
and preserves the meaning of an image mismatch. Display performs no extra image
checks. Engine evidence comes from the pass's publisher verification. Router
evidence reuses the verdict at connect time, only after a successful same-owner
snapshot or lookup on that connection and process ID/creation-time incarnation.
A snapshot failure, closed connection or reconnect drops that reporting evidence;
a replacement must establish its own verdict. These reporting fields grant no
trust, capability or send authority. An unrelated router's refusal stays an error
unless its own publisher evidence passes or a verified owner has the same process
ID and creation time. Failed publisher checks and mode-off exact-pin refusals stay
errors. The pane shows each note on its own line within the worker's 320-character
description bound. The tray wraps that same bounded note into continuation items
of at most 120 characters, preserving its words (`CodexNativeProvider.CompleteDiscovery`,
`DesktopDirectoryObserver.Snapshot`, `AgentBrokerModule.ClientStateLines`,
`AgentBrokerModule.TrayNoteLines`).
Synthetic checks cover a compatible updated build, wrong publisher,
invalid signature, changed protocol, held and refused admission, busy and
reconnect (`CodexTrustPolicyChecks.cs`, `CodexObservationChecks.cs`); reporting
checks include absent carriers, current-pass transitions and independent-router
diagnostics (`CodexTolerantNoteChecks.cs`). Live native
acceptance of an updated build has not been run.

**Claude**: `claudeUpdateTolerantDelivery` ("Also wake updated Claude builds
(publisher verified)"), on by default since the owner's decision of 2026-11-02,
effective only with `claudePeerCredentials`; turned off, delivery is the strict mode,
exact pins only, and an unpinned build is observation-only as before. Claude Code
updates itself every few days, and before this every update left every Claude row
observation-only until a re-pin shipped. Required, all of:

1. Windows Authenticode verifies the running session's `claude.exe` with the signer
   "Anthropic, PBC", and the held image's SHA-256 is read under that verification
   (`WindowsClaudePublicImageTrust.Observe`), on each discovery pass and again on the
   adapter's refresh before each send.
2. The refreshed hash is the one discovery attested (`claude_image_changed`
   otherwise).
3. At the delivery boundary, `NativePeerAdapter.SendAsync` in
   `tools/AgentBroker.ClaudeAdapter/`: the connected pipe server's image hash is that
   attested hash, and the same publisher check passes on that connected image, which
   the connection holds open against writes, before any credential read
   (`native_publisher_unverified` otherwise).

These stay exactly as for a pinned build: same-user server process, PID, creation
FILETIME and image path; the credential's creation time; re-inspection of the
server before the write; idle and inbound policy; and the frame itself, the peer
credential frame and one plain user frame with no `from`, permission change or
`selfSent`. While the mode carries a session, status reports the note
`claude_update_tolerant_delivery`, not an error, and the Native line keeps its wake
count. An unsigned image, another publisher, an invalid signature or a changed hash
is refused with the switch on too.

Not re-proven for an unreviewed build, and accepted by leaving the switch on: how it
classifies and admits the authenticated peer frame. No bounded runtime check can
close that. The published cross-session messaging page documents only the
child-token route, whose `selfSent` classification bypasses default inbound parity
(see "Claude child-token trust constraint"); peer-token classification and inbound
admission are source facts of each reviewed build, and the inbox returns no
acknowledgement or classification at runtime. The peer envelope still marks the text
as another agent's message. Exact re-pinning (below) stays the reviewed path.
Synthetic checks cover a signed updated build, the switch off, a refused signature,
a changed hash and a pinned build (`ClaudeUpdateTolerantChecks.cs`). Live native
delivery to an updated build has not been run.

## Pins as data, 2026-10-27

Every exact pin is one entry of `tools/AgentBroker.Pins/agentbroker-pins.json`:
Claude Code executables (`claudeCode`: version and image SHA-256), Codex desktop
packages (`codexDesktop`: package name, version, executable and archive SHA-256,
Electron version), Codex VS Code extensions (`codexVsCode`: version, folder, engine
SHA-256, manifest functional hash and the hashed bundles) and Code routers
(`vscodeRouter`: version and executable SHA-256). Each entry carries exactly what
the adapters compared when the pins were compiled constants, and every earlier pin
moved unchanged.

The document is an embedded resource of both adapter assemblies, which compile the
same loader (`tools/AgentBroker.Pins/PinDocument.cs`). It ships inside the worker
payload that the module catalog hashes, never as a loose file that a process
running as the user could edit, so a re-pin reaches users as an AgentBroker module
update. The loader validates the document once per process: schema 1; exactly the
expected members, so an unknown, missing or repeated name refuses the whole
document; uppercase SHA-256 values; version formats; a desktop package name and a
VS Code folder bound to their own versions; plain relative image paths; and no
repeated pin. A refused or missing document verifies no build. Claude sessions are
then at most read-only observations. Codex discovery refuses with
`pin_document_invalid`, which is not an exact-pin mismatch, so neither publisher
evidence nor update-tolerant delivery can stand in for it. The Native status names
the reason on every pass.

With more than one Codex VS Code pin, a running engine's image path selects its
pin, and every pinned extension folder that is installed must verify completely.
With one pin, each check is the earlier single-profile check. Status text lists
every verified version, where it used to name only the first.

When an installed client is newer than every pin, its Native status names it, for
example `unsupported_public_version: Claude Code 2.1.312.0 installed is newer than
every verified build; a reviewed re-pin arrives as a module update. Verified ...`.
The name, the version and that sentence come first, because the pane's
per-client Native line shows only the first 160 characters of its adapter's
status; the full Native adapters field keeps the verified list. Nothing is looked
up online: a reviewed re-pin reaches users only inside a published AgentBroker
module. A Codex VS Code refusal names the version that the running engine's
extension folder declares, read from the path for this text and never trusted.

## Scheduled re-pin check, 2026-10-27 (schedule retired 2026-12-11)

**The strict pin list is frozen (owner decision 2026-12-11).** Updated Claude and
Codex builds are delivered to through publisher verification
(`claudeUpdateTolerantDelivery` and `codexUpdateTolerantDelivery`, both on by
default; see above), so the workflow no longer runs on a schedule and no longer
opens re-pin drafts by itself. With either setting turned off, strict mode accepts
only the builds pinned by 2026-12-11. A deliberate re-pin is still possible: the
workflow keeps manual dispatch, and the script runs locally. The rest of this
section describes one run.

`.github/workflows/agentbroker-repin.yml` runs on manual dispatch only (daily until
2026-12-11), on `windows-latest`. The workflow uses `tools/agentbroker/Invoke-AgentBrokerRepinCheck.ps1`
to check vendor builds and manage draft pull requests. Running the script locally
supports the same downloads, checks and draft creation.

1. It fetches the newest `@anthropic-ai/claude-code` from npm, requires its
   `optionalDependencies` to bind `@anthropic-ai/claude-code-win32-x64` at the same
   version, and downloads that tarball, whose sha512 must equal the registry's
   published `dist.integrity`. It also fetches the newest non-prerelease win32-x64
   VSIX of `anthropic.claude-code` and `openai.chatgpt` from the Visual Studio
   Marketplace. Downloads start only from https on `registry.npmjs.org`,
   `vsassets.io` or `visualstudio.com`.
2. It runs the re-pin helper in package mode on each one. Nothing downloaded is
   executed.
3. For each build that is not yet pinned and passes every check (no FAIL, no
   UNPROVEN), it opens one DRAFT pull request on the branch
   `agentbroker-repin/<build>`, adding that build's entry to the pin document, with
   the helper's output, the REVIEW checklist and the LIVE checklist in the
   description. An npm CLI and a VS Code extension that ship the same `claude.exe`
   are one build and one pull request (on 2026-10-27 versions 2.1.310 and 2.1.312
   did). An open, closed, or merged pull request records the decision for its build.
   The workflow's Actions bot marks its new drafts. It can close an older marked
   bot draft for the same product and base branch once that build is absent from
   the run's eligible results. If the Claude CLI and VS Code extension ship
   different eligible images, both drafts stay open, even when their versions
   differ. If any build check returns ERROR, the workflow warns with the affected
   package names and drafts the other eligible builds. It skips supersession
   comments and closures for the entire run. Unmarked historical drafts remain
   for the maintainer to review.

   Before closing a draft, the bot comments with its successor's pull request
   number. If the close fails, a retry recognizes the comment and finishes the
   close. A reopen recorded at or after a previous supersession comment keeps
   the draft open, including when a different build later becomes the newest.
   To keep a marked draft open, mark it ready for review or remove the marker
   line from its description. Closing and reopening it to start a build before
   the bot posts a supersession comment leaves it eligible for later cleanup.
   The bot checks the marker and draft state of both pull requests again before
   each write. A maintainer can still change a draft between the final read and
   GitHub processing the write. A cleanup error is reported after the other
   eligible builds have been drafted.

   On the first hosted run, check the pull request step for
   `Re-pin cleanup authenticated viewer: github-actions[bot]`. An unexpected
   workflow reference or authenticated login raises an Actions warning and
   disables cleanup for that run. Draft creation continues. Local runs can
   create drafts and check their history. Authenticated dry runs list the older
   drafts the workflow would close.

It never merges, approves or pushes to the base branch; the owner's merge is the
review. The workflow has `contents: write` and `pull-requests: write` only, pins
every action by commit SHA, keeps no token in `.git/config` while packages are
read (`persist-credentials: false`; the push authenticates through `gh auth
setup-git`), and the script's `-SelfTest` checks those properties of the
workflow file and of itself. Three consequences of GitHub's rules: the repository
setting "Allow GitHub Actions to create and approve pull requests" must be on, or
`gh pr create` is refused and the run fails; a pull request opened with the
workflow token starts no other workflow, so the build runs only after the pull
request is closed and reopened or a commit is pushed to it; and two drafts that
add to the same list conflict once the first is merged, so close the stale one
and reconcile any remaining changes by hand. A closed build stays closed. A merged re-pin reaches users
with the next AgentBroker module publish.

The Codex desktop app is a Microsoft Store package that this check cannot fetch.
It stays a manual re-pin: run the helper against the installed package, then add
its entry with `-MergeEntry` or by hand.

Locally: `pwsh -NoProfile -File tools/agentbroker/Invoke-AgentBrokerRepinCheck.ps1
-OutputDirectory <new folder>` (optionally `-ClaudeVersion`,
`-ClaudeVsCodeVersion`, `-CodexVsCodeVersion` with versions or `latest`), then
`-OpenPullRequests -DryRun -OutputDirectory <same folder>` to preview draft creation.
With authenticated GitHub CLI access the preview reads pull request history and
lists potential closures. Without it, the preview reports that closures are unknown.

## First re-pin, 2026-10-27

Pinned through the pin document: Claude Code 2.1.293, the npm CLI on the
development workstation (image `8693C4A02DDE7441D0066EDE68AF8DDFC408BB982D77E12B506286268224E6FA`,
equal to the installed CLI's), and Claude Code 2.1.310, one image for the npm CLI
and the VS Code extension
(`F9A3920634AE3B961EE92C2EB58D0051F5F8852B120983D0A4F57B6A5EFEBA61`, equal to the
installed extension's). Both came from the scheduled check's local runner: npm
tarballs matching their published integrity and the marketplace VSIX, with every
offline check passing; the installed-copy checks agree.

The REVIEW item, peer-token admission, was checked offline against the two
reviewed images, 2.1.292 and 2.1.306, fetched from npm and byte-identical to their
pins. Five code sites were compared token by token, minified local names renamed:
the token classification (peer or child), the `selfSent` verdict and its call
site, the socket user message origin, and the inbound admission policy. The first
four are identical in all of these builds. The admission policy of 2.1.310 is
2.1.306's and that of 2.1.293 is 2.1.292's. This is evidence for the reviewer, not
a substitute for live acceptance.

Also pinned, in a separate change: Claude Code 2.1.311, the VS Code runtime the
workstation's sessions were running that day
(`966F4B2CE962298F5DEE6A942E8C47C8F97392E69E728E622319A98B259C0680`), and 2.1.312,
the newest published, one image for the npm CLI and the VS Code extension
(`6099672EBE5DCB518B67D1D32DDE1E3360BC6BEE1DAE7F8D28A69C49ACC7C865`). The same
checks passed, and at the same five sites both match the reviewed 2.1.306.

Not pinned: Codex VS Code 26.1021.22027 and Codex desktop 26.1021.3705.0. Every
offline check passes, but the code around the reviewed markers changed from the
pinned 26.1007.21434: one of two windows around the busy-guard error is identical,
one of five around `inheritThreadSettings` and one of two around
`supportsUntrustedAppInput`. Their REVIEW items (the renderer-bridge bundle and the
idle-check order) need a person to re-read those changes. Their entries are
drafted for that review. Until then, `codexUpdateTolerantDelivery` (on by default
since 1.5.0) is what delivers to those builds.

The owner's live wake check follows the module publish. In the AgentBroker pane,
tick "Wake existing Claude sessions" and Apply. Open a new, dedicated Claude Code
conversation on a pinned build and leave it idle; the Claude line should read
"Native wake on: N of M discovered Claude sessions can be woken" with N at least
one (with "Also wake updated Claude builds" off, a session on an unpinned build is
named in the Native line instead; with it on, it is counted and a note names the
build). From
another agent connected to the broker's MCP, call `list_sessions`, then `send` that
session one message, such as "Broker wake test: reply WAKE_OK and use no tools."
The dedicated conversation should start a turn showing the peer message, reply
WAKE_OK, and keep its permission mode; `wait_for_reply` returns the reply, and no
other conversation changes.

## Re-pin helper, 2026-10-27

`tools/agentbroker/Test-AgentBrokerRepin.ps1` is a read-only assistant for exact
re-pinning. It finds the installed Codex desktop package, Codex VS Code
extensions, the VS Code router and the Claude Code executables (standalone, npm
CLI and VS Code), or checks ONE downloaded package given with `-Package`: an npm
tarball of `@anthropic-ai/claude-code-win32-x64` (with `-ExpectedIntegrity`, the
registry's `dist.integrity`) or that package extracted, or a win32-x64 VSIX of
the Claude Code or Codex VS Code extension. For each it verifies the
expected-publisher Authenticode signature, compares the image with the pin
document, and runs the offline public checks this document relies on:

- Codex desktop: the `OpenAI.Codex` package family and publisher ID under
  WindowsApps, SYSTEM or TrustedInstaller ownership with no foreign write grant
  on the executable and archive, and the fixed-pipe, owner-discovery,
  follower-start, untrusted-input, inherited-settings, busy-guard and
  status-request markers in the archive's `.vite/build/` members (read through
  `inspect-public-asar.mjs`).
- Codex VS Code: the engine's OpenAI signature and the same protocol markers in
  `out/extension.js` and the `app-main-*`, `app-initial-*` and `src-*` bundles.
- Claude Code: the native inbox version floor and the messaging token and socket,
  `cc-msg-` pipe, peer record, start-time and inbound-policy markers.

- A package: the npm tarball's sha512 against the published integrity, the
  package identity (npm name, os and cpu, or the VSIX manifest identity, target
  platform and `package.json` agreeing), and, for Claude, the image's product
  version equal to the package version. Only the members the checks read are
  extracted, each refused unless it is a plain relative path inside the output
  folder.

A build that passes every offline check gets its exact entry for the pin
document, in the document's own layout, for the owner to review. The helper never
applies it: it executes no vendor file, opens no pipe, reads no credential,
session or configuration file, and in package mode writes nothing outside
`-OutputDirectory` (`result.json`, `entry.json`, `evidence.txt` and the extracted
members). Each check is PASS, FAIL, UNPROVEN (an offline check that could not run
here), REVIEW or LIVE. REVIEW names a fact that depends on minified code and needs
a person to re-read the new build: Claude peer-token admission, the Codex
idle-check order, and which hashed bundle owns the renderer bridge. LIVE is every
check from "Required live acceptance", never inferred offline. A draft is
eligible for an automated pull request only with no FAIL and no UNPROVEN. A
signature and matching markers never authorize a build by themselves.

The Codex VS Code entry carries the canonical manifest hash, computed by a port
of `VsCodeManifestProfile.ComputeSha256` that calls the same System.Text.Json
types, so it needs PowerShell 7 (under 5.1 it stays UNPROVEN). On the marketplace
VSIX of the pinned 26.1007.21434 it reproduced the pinned
`C5C2262E3E36E38E4BF00F885811190F8DFE18B98D8FCB898F22A8600DE96F13`, and the
VSIX's five pinned bundles matched their pinned hashes. The entry hashes every
bundle that holds a reviewed marker plus every `app-main-*` and `app-initial-*`
bundle; on 26.1007.21434 that is six bundles, a superset of the five a person
pinned, where marker holders alone were three.

Run `pwsh -NoProfile -File tools/agentbroker/Test-AgentBrokerRepin.ps1`, with
`-Json`, `-Vendor Codex|Claude`, `-Package <file> -OutputDirectory <new folder>`
or `-PinDocument <file>` as needed. Exit code 1 means at least one build is NOT
READY. `-SelfTest` runs its fixture checks under Windows PowerShell 5.1 or
PowerShell 7 and touches only its own temporary directory; the manifest-hash
checks run under PowerShell 7 only.

On the development workstation on 2026-10-27 it reported the VS Code router
1.143.1 as already pinned, and offered drafts for Codex desktop 26.1021.3705.0,
Codex VS Code 26.1021.22027 and the Claude Code VS Code runtime 2.1.310, each
with every live check unproven. Its first run also corrected its own scope: in
extension 26.1021.22027 the inherited-settings and busy-guard markers sit in a
`src-*` chunk rather than `app-initial-*`, so it scans both.

## Discovery and diagnostics update, 2026-10-26

Claude discovery and native delivery now have separate trust outcomes. An exact
reviewed image retains the existing delivery profile. An updated executable can
appear as an observation-only session when Windows Authenticode verifies the
expected Anthropic publisher and its process user, creation time, image path and
bounded numeric registration metadata match. Publisher observations have no
receive, wake or reply capabilities, even with credential opt-in; submission is
refused before provider transport or credential access. Public-image trust is
unavailable when Windows cannot verify it from its current cache. This changes
Claude discovery only; Codex compatibility and native delivery profiles remain
separate. Sources: `ClaudeNativeProvider.ObserveUnpinned`,
`WindowsClaudePublicImageTrust.Observe`, and `ClaudeNativeAdapter.CanDeliver` in
`tools/AgentBroker.Worker/Adapters/`. Since the owner's decision of 2026-11-02 that
holds only with "Also wake updated Claude builds" off: with it on (the default) and
credentials on, such a session is woken under the rule in "Update-tolerant native
delivery contract".

The owned management operation `peer-diagnostics` performs the existing pinned,
authenticated directory request against current paired peers. A validated empty
response has a confirmed count of zero. Failed checks have null counts and fixed
failure codes; peers not reached within the bounded batch remain not checked.
Authorization is rechecked after the request and before publishing the batch.
`tools/agentbroker/Test-AgentBrokerPeerAuthentication.ps1` exposes this diagnostic
without session contents or identifiers. Its `-CompileOnly` path sends no request.
An older worker reports `unknown_control_operation`; that is unavailable evidence,
not successful authentication. Sources: `PeerDiagnostics.cs`, `ControlProtocol.cs`
and `LocalControlServer.cs` in `tools/AgentBroker.Worker/`.

Generic MCP clients still require both client configuration and a live
`register_agent` inbox. Connection or tools-list success does not create an inbox.
The one-minute generic lease must be renewed; successful reads, sends, replies and
acknowledgements renew an already live polling session. Fresh-client onboarding is
tracked as `N-agentbroker-client-onboarding-01` in `BACKLOG.md`.

These source changes do not establish automatic native wake, a fresh-client setup
result or physical two-PC acceptance. The following older observations remain
historical evidence, including the stricter discovery policy used at that time.

The inspected VS Code `26.1007.21434` renderer also distinguishes an idle turn
from a loaded stream owner. Its inactive-thread unsubscriber uses a three-hour
TTL and a ten-owner retention bound for undisplayed idle conversations without
followers; successful unsubscribe marks the thread `needs_resume` and clears its
stream role. An open mounted editor view is retained when hidden. Source:
`webview/assets/app-initial-97d3534ad35f.js` (`inactiveThreadUnsubscriber`,
`unsubscribeInactiveConversation`, `clearConversationStreamOwnership`) and
`out/extension.js` (`retainContextWhenHidden`) in that public extension.
Keep an intended native target mounted in its own conversation tab, or reopen it
before delivery. A fresh read-only positive control found an existing loaded
Code owner without input; it does not prove native wake or the cause of every
historical `no-client-found` response.

## Claude channels, 2026-10-27

The opt-in channel bridge (`tools/AgentBroker.Worker/McpChannelBridge.cs`) follows the vendor's [channels reference](https://code.claude.com/docs/en/channels-reference). The public image of the installed Claude Code CLI 2.1.293 (npm package) was read with `rg -a -o` and bounded context, without running it:

- `M9e` registers a channel only when `capabilities.experimental["claude/channel"]` is present.
- `Aft` then skips registration, in this order, for a connection that negotiated a "modern protocol revision with no unsolicited notification path", a provider other than first-party, the feature being unavailable, `channelsEnabled` not set by organization policy, a server missing from the session's `--channels` or development list, and a server not on the allowlist without the development flag. The bridge therefore answers revision 2026-07-28 with 2025-11-25.
- `Rft` builds the tag: it drops meta keys that do not match `^[a-zA-Z_][a-zA-Z0-9_]*$`, escapes quotes in meta values with `ks`, and passes the content through `p4e`, which rewrites a closing `channel` tag (`uD="channel"`). The bridge passes message text verbatim.

The installed Claude VS Code extension 2.1.310 `extension.js` passes `--channels` from its SDK options and contains no `--dangerously-load-development-channels`, so a custom channel's development consent was not found in that host. These are source observations. The bridge's behaviour is proven by synthetic MCP clients and a real-process smoke of the built worker, not by a live Claude session.

## Code owner provenance, 2026-10-27

A read-only source review of the installed Codex VS Code extension `26.1021.22027` and desktop `26.1021.3705.0` found no authenticated binding from a Code view to its owning engine. No pipe was opened and no model input, engine stop, window reload or conversation was used. Offsets are `out/extension.js` byte offsets and `app.asar` member character offsets.

- The router registers a client as `{id:randomUUID(),type:n.clientType,socket:e}` (`extension.js:2016489`); `initialize` carries only `clientType` (`:2022184`). The desktop router is the same (`src-Dl21kCYQ.js:741364`). `extension.js` contains no `GetNamedPipeClientProcessId`, `ImpersonateNamedPipeClient` or `timingSafeEqual`.
- Only broadcasts get a router-stamped `sourceClientId` (`extension.js:2014231`). Forwarded requests keep the sender's own value (`:2018210`), and a response is forwarded without checking which socket sent it (`:2013789`, `:2014782`), with `handledByClientId` written by the responder (`:2025486`).
- Owner discovery answers a boolean plus `{supportsUntrustedAppInput:true}` (`extension.js:2027331`); `getThreadRole` reports the view's in-memory stream role (`initialize-app-host-services.extension-f722db488e05.js:284833`). The vendor's own `findThreadOwner` trusts `handledByClientId` (`src-Dl21kCYQ.js:753725`).
- The VS Code engine is spawned over private stdio pipes with no `--listen` (`extension.js:2230360`, `:2226090`), so an adapter cannot reach that engine to ask which connection owns a loaded thread.

Owning the router would allow a client-process lookup per connection, but that replaces the vendor router, which these adapters never do. The item stays blocked until the vendor attests client processes, issues a verifiable per-view credential, or exposes an authenticated owner query. Both installed versions were newer than the exact pins at the time (extension `26.1007.21434`; desktop `26.1016.6573.0` and `26.1016.8622.0`, now entries of `tools/AgentBroker.Pins/agentbroker-pins.json`), so those pins did not match the installation.

## Latest live verification

- A read-only public-image audit on 2026-10-22 found no replacement pin to apply. Installed Claude Code 2.1.292 and running VS Code Claude Code 2.1.306 retain their exact verified hashes and valid Anthropic signatures. Codex desktop 26.1016.6573.0, extension 26.1007.21434 and VS Code router 1.143.0 retain their existing image/source pins; the public Codex binaries have valid OpenAI signatures, and the router has a valid Microsoft signature. The fresh built `--verify-vscode-profile` check passed. These checks preserve the earlier source evidence for those exact images; they do not rerun the outstanding live acceptance matrix.
- Discovery now reports a specific installed/verified-version diagnostic after a Claude candidate passes its earlier metadata, process and lifetime checks but fails its version or image pin. A mixed discovery pass keeps supported sessions. Codex compatibility codes and known installed versions reach the worker status instead of becoming a generic unavailable error. Nonfatal Codex VS Code profile failures retain observations while withholding native receive/wake capabilities. A completed healthy pass clears the warning. Compatibility diagnostics change reporting only; discovery and delivery still require the existing exact pins.
- A fresh user-supplied Codex VS Code test UUID also returned no loaded native owner after the client-reconnection attempt. The installed and running-engine public profiles passed, but passive discovery did not list that exact target. No model input, substitute conversation, resumed owner or conversation-history request was used. The next live attempt still requires exact owner discovery; a visible conversation and compatible public binaries do not establish ownership.
- On 2026-10-22 the exact-target read-only probe ended with `timeout_or_cancelled`. Its generic failure path does not distinguish connection or initialization from owner-discovery timeout, so that result proves neither owner absence nor a failed pipe connection. Owner reachability and activity remain unproven; no input or history request was sent.
- A subsequent staged read-only probe against a newly supplied test thread confirmed that the local pipe connection and version-pinned initialization succeeded; the timeout occurred during exact-owner discovery. That result still does not establish owner absence, activity, or delivery. `--probe-thread` now reports the completed connection milestone and failing stage separately. For a read-only stage breakdown, run `pwsh -NoProfile -File tools/agentbroker/Test-CodexOwnerConnection.ps1 -ThreadId <authorized-test-UUID>`; it sends no model input or history request.
- A following exact-target CLI probe completed initialization and returned `ownerFound:false` without a transport error. A separate read-only probe with an explicit 12-second request bound also completed with no matching recipient after 4,470 ms. These are native `no-client-found` results, not proof of which registration or reverse-role lookup failed. The longer bound did not establish a timeout as the cause of this result. No model input was sent; the existing VS Code acceptance gate remains open. The staged probe accepts `-RequestTimeoutSeconds 1..15`, retains a 30-second overall bound, and reports discovery elapsed time.
- Fresh checks on 2026-10-22 passed the installed and running-engine public Code profile verification logic. An earlier unrelated missing-parent diagnostic had cleared: a PID/start-time-only check found the previously observed process was no longer present. Neither Codex engine was stopped by these read-only checks. That observation establishes neither why the process disappeared nor why native discovery did not find the dedicated normally opened Code view's owner.
- One exact-target metadata-only request used a separate verified router connection and a two-second observation window after initialization. It received one frame, with zero exact-target advertisements and zero matching source/status counts. This observation does not authenticate a recipient or establish owner reachability. A separate fresh owner probe, with a 12-second budget, initialized successfully and completed with `ownerFound:false` after 5,771 ms. No model input, configuration change, restart, replacement conversation, resumed owner or conversation-history request was used. The earlier generic `timeout_or_cancelled` result did not identify its failed stage and is superseded only by these narrower observations. Live delivery acceptance remains unmet.
- A later development-only GUI probe opened the exact requested custom-editor tab and observed its exact URI/provider, but the person saw an empty message body, `Couldn't load messages`, and `This is open in another app`. Exact-tab creation passed; loaded-thread content and usable native ownership remained unverified. The public Code profile then passed with two running engines. One post-open metadata observation again received one frame and zero exact-target/source/status advertisements; a separate initialized owner probe, with a 12-second budget, completed with `ownerFound:false` after 8,112 ms. These post-open results are distinct from the earlier 5,771 ms probe. No model input, process stop, existing-window reload or relay was used.
- The new duplicate view's writer-conflict card comes from `local-conversation-thread-2429c4b61076.js` (`Sg`, character offset 159426). Its resume hook, `use-resume-conversation-if-needed-fd4b0fa61ef7.js:822`, classifies active-writer/live-local-writer errors from ordinary GUI resume, and excludes them from automatic retry at offset 8153. The pinned manager sends `thread/resume` in `app-initial-97d3534ad35f.js:4797086`; successful resume establishes a stream-owner role, while failure clears a tentative role. The separate history banner at `local-conversation-thread-2429c4b61076.js:146968` can reflect a history-state or visible-content failure. These branches explain the new view's refusal; they identify neither the actual writer process nor the original view's missing native-owner cause. Runtime writer exclusion and native coordinator discovery are separate checks. Do not infer native ownership from a visible tab, or assume closing a tab releases every writer.
- A fresh READY-only conversation in the normal VS Code window also remained unreachable through native ownership discovery. Its exact identifier was confirmed by the person's Status screenshot and one matching local filename, without reading conversation contents. A pinned initialized owner probe completed with `ownerFound:false` after 186 ms. A separate bounded metadata probe passed the public Code profile, received three frames and observed no exact-target advertisements. No broker model input, new GUI connection, restart or configuration change was used. This remains an unresolved native connection failure and does not establish a delivery route.
- A subsequent exact-target metadata-only request passed the public Code profile and observed one frame during its two-second post-initialization window. The new bounded counters classified it as one broadcast from one eligible foreign source, advertising `following:true` for one unrelated local conversation. Exact-target advertisements and matching-source counts remained zero, as did incoming discovery requests, connected/disconnected status events, other-host advertisements, and unsupported, malformed or unrecognized broadcasts. The frame limit was not reached. Eligibility means a valid nonself source addressed to this diagnostic or untargeted; it does not authenticate that source or identify it as a Code view or owner. This establishes some unrelated local advertisement traffic, not zero clients or a particular timeout cause. No model input was sent and delivery remained disabled. The next diagnostic must establish the native Code owner's authenticated provenance rather than repeat blind owner probes.
- The owner helper's `discoveryElapsedMilliseconds` stopwatch starts after `ConnectAsync` completes and stops before adapter disposal. The reported owner-discovery durations exclude connection setup, initialization and initial public-image hashing. A fast `ownerFound:false` with no error reflects the router's `no-client-found` response; its shared failure path does not distinguish absent registration, a declining follower, failed role lookup or another discovery/forwarding failure.
- A local active cross-vendor MCP exchange passed: Codex used a private generic polling inbox through `tools/agentbroker/Invoke-AgentBrokerCollaborationMcp.ps1`; the designated Claude agent registered its own private polling inbox, read and acknowledged the brief, and sent back a marker and source findings. Codex read and acknowledged both replies. The brief and replies have explicit `Delivered` receipts. This verifies active generic polling collaboration, not automatic native Code wake, persistent client configuration or communication across two physical workstations. Reuse the same generic registrations during active work. Presence lasts one minute; since the agent-to-agent bus change, a retained mailbox keeps receiving for 24 hours after its owner's last call when the same clientId and incarnation are reused. The helper defaults to validation only and requires `-Execute` for one bounded loopback request; both message addresses had to be generic then, and implicit live replies are refused. Since AgentBroker 1.6.0 `send`'s sender may also be the calling Codex agent's own `codex:<CODEX_THREAD_ID>` row once the helper has found that one fresh row itself ([agentbroker.md](agentbroker.md), "Collaboration helper").
- Recipient provenance remains a separate design gap for Code views: a pinned router and its client UUID do not bind that recipient to an operating-system process. Static extension pins and a global engine count also do not prove which view owns the exact target. Keep the existing global guards and exact pins; do not synthesize an owner role. An authenticated Code-to-adapter-to-engine binding, or an equivalent verified route, needs source review and live permission, busy/idle, approval and reconnection acceptance before delivery. VS Code-only relay feasibility remains under audit and is not enabled. See `N-agentbroker-code-owner-provenance-01` in `BACKLOG.md`.
- Source inspection also prevents enabling the experimental relay's direct `turn/start` route as a permission-equivalent Code fallback. In pinned `app-initial-97d3534ad35f.js`, `applyThreadSettings` attempts `thread/settings/update` but catches an unsupported-method result while retaining the GUI's latest settings locally. Ordinary GUI turns derive explicit approval, reviewer, sandbox, profile and runtime-root overrides from those latest settings. The relay tracks initialization, threads and turns and injects `threadId` plus input; it has neither authoritative current GUI permission state nor a barrier for unsent or in-flight selections. A future route must establish acknowledged settings and GUI synchronization, or use the GUI's own admission route, while retaining source and live approval acceptance gates.
- The dedicated Claude VS Code test session, native 2.1.306, passed exact PID, creation FILETIME, current user, public image hash and named-pipe owner/DACL checks. A separately approved, exact H05 credential read authenticated with the peer token and sent one fixed no-tools marker. The result was `SubmittedUnconfirmed` (`native_write_only`); the protocol supplies no immediate delivery acknowledgement. The person separately confirmed the assistant marker appeared in that original VS Code conversation, proving that isolated peer wake and reply. No credential was printed or exported.
- The Claude test exposed a .NET `CurrentUserOnly` mismatch: it compares pipe ownership with the token's default owner, which can differ from its actual user. Native Claude and broker management connections now explicitly validate the actual user and connected process instead. Management servers also have a protected user-owned DACL that denies network logons. Synthetic hostile-descriptor and real isolated pipe tests cover the change.

The sections below retain the original investigation evidence. Statements that no credential was read describe that source-inspection stage; the later action-specific approved smoke is recorded above.

## Scope and safeguards

The required clients are ordinarily opened Codex and Claude Code desktop and VS Code sessions. One-time adapter setup and a client restart are acceptable. An adapter must address the original session through its owning process, preserve permissions and approvals, and avoid creating a second resumed owner.

Inspection used public installed application code, CLI help, process name/PID/parent/executable metadata, and exact existing named-pipe connection/security probes. One probe read only the explicitly allowlisted `CODEX_THREAD_ID` environment value internally and printed no ID. No authentication files, private keys, browser profiles, session transcripts, process command lines, or other process environment values were read. No client was restarted or reconfigured by this inspection.

## Reproducible public package inspection

`tools/agentbroker/inspect-public-asar.mjs` reads archive header metadata and focused snippets from one explicitly selected public JS/JSON member. It does not extract archives or write outside the repository. It refuses protected member names, links, unpacked members, and arbitrary whole-member output.

Example from the repository root:

```powershell
node tools/agentbroker/inspect-public-asar.mjs 'C:\Program Files\WindowsApps\OpenAI.Codex_26.1013.4894.0_x64__2p2nqsd0c76g0\app\resources\app.asar' --list-prefix '.vite/build/'
```

```powershell
node tools/agentbroker/inspect-public-asar.mjs 'C:\Program Files\WindowsApps\OpenAI.Codex_26.1013.4894.0_x64__2p2nqsd0c76g0\app\resources\app.asar' --member '.vite/build/application-network-startup-DB1VeU3v.js' --pattern 'CODEX_CLI_PATH|CODEX_WINDOWS_REGISTERED_CORE|CODEX_WINDOWS_SANDBOX_PACKAGE_FAMILY|windows_sandbox_service' --context 700 --limit 15
```

The reported offsets are JavaScript string character offsets in the decoded member. Package updates change both member names and offsets, so repeat the inspection and require explicit version/hash compatibility before enabling an adapter.

## Codex desktop on native Windows

The first live plain-input wake used `OpenAI.Codex_26.1013.4894.0_x64__2p2nqsd0c76g0`. That package was removed by an application update. `DesktopCompatibilityProfile.Packages` reads complete tuples from the embedded `codexDesktop` list in `tools/AgentBroker.Pins/agentbroker-pins.json`; there is no public `ApplicationVersion` constant. At this audit the list holds `26.1016.6573.0` and `26.1016.8622.0`. The earlier profile has public executable SHA256 `602A21169FA011CF48997DBC07A0FFCDC11058CAA5DC992E534876E8CB6F9A4E`, archive SHA256 `6F56542B508EEA5B6E4D03E852DCD90AFC2578AAC7125BAA3F25EBE85EBC7E25`, and separate Electron product version `155.0.8059.80`. The later profile has executable SHA256 `F7F605CCEB2E75DCA52E03362329A889F917CC1F8D1036CD26386727A2319415`, archive SHA256 `A05DFD86CA508148C83C25590639CF91A52C6647733CDF200723D85357052B49`, and the same Electron version. `SelectProfile` selects the complete tuple by the actual executable path. Source: `WindowsDesktopConnection.cs:26` and `:55`.

Current `application-network-startup-BG13czUt.js:277288` retains the fixed Windows pipe and four-byte little-endian framing. `src-CsH31EEu.js:8058` retains the protocol versions, `:531343` delegates follower start to the existing owner, and `:874335` / `:876683` contain both pre-injection idle checks. The exact-owner read-only probe passes connection, public-image, process and ACL verification on the new package. The earlier dedicated test conversation no longer has a loaded owner after the crash, so its previous wake proof must not be represented as a current-package delivery test.

Earlier process metadata associated the desktop's `ChatGPT.exe` with its child runtime at `%LOCALAPPDATA%\OpenAI\Codex\bin\<runtime-hash>\codex.exe`. This identifies the owner relationship; it does not establish a control endpoint or engine version. The following historical source offsets describe the first package unless stated otherwise.

Public archive member `.vite/build/application-network-startup-DB1VeU3v.js` establishes:

| Character offset | Evidence | Implication |
| --- | --- | --- |
| 255727 | Default desktop originator is `Codex Desktop`; base CLI options enable `features.code_mode_host`. | Preserve the GUI's originator and model/tool context. |
| 258513 | `StdioConnection.spawnProcess` creates one child with all three streams piped. | A relay can mechanically preserve this existing owner and its byte stream. |
| 263225 | The local daemon/WebSocket selection requires `process.platform !== win32`, plus an opt-in and other compatibility conditions. Native Windows falls back to stdio. | Setting `CODEX_APP_SERVER_USE_LOCAL_DAEMON` is not a native Windows fix for this installed package. |
| 264351-265670 | The launcher distinguishes the registered core runtime from an override. Overrides lose `CODEX_WINDOWS_REGISTERED_CORE`, `CODEX_WINDOWS_SANDBOX_PACKAGE_FAMILY`, and the conditional `features.windows_sandbox_service=true` addition. | A bare executable override is not proven equivalent to the original sandbox/runtime context. |
| 267855 | `tc` resolves a configured CLI command or `CODEX_CLI_PATH`, then falls back to the normal runtime. | An app-scoped, reversible environment override can select a relay after restart. |
| 268911 | Normal launch arguments use `app-server` and `--analytics-default-enabled`. | The relay must forward CLI arguments and non-server invocations without treating them as model requests. |

Public member `.vite/build/bootstrap-cdWF4rWM.js` adds a stronger constraint:

| Character offset | Evidence | Implication |
| --- | --- | --- |
| 506021-506329 | The app-contained-core eligibility function requires no `CODEX_CLI_PATH` override; its setup registers the runtime resource root and sets `CODEX_WINDOWS_REGISTERED_CORE`. | The override affects parent bootstrap before a relay begins running. |
| 519920 | Bootstrap clears inherited registered-core/package-family markers. | Pre-setting these markers in a shortcut is not sufficient. |
| 521395 | Bootstrap obtains the real package family from its native helper, hydrates runtime framework gates, sets the sandbox package family where eligible, and may register the app core before loading main. | Reconstructing only a few environment strings inside a relay cannot yet claim complete bootstrap equivalence. |

These are conditional source paths. Actual runtime-gate values and the existing engine's non-secret launch context were not inspected. Do not assume all markers are active in the observed running process.

### Desktop adapter recommendation

Use the existing native owner coordination pipe as the primary route for both desktop and participating VS Code views. It preserves the GUI's original launcher, engine and containment. The desktop route now has an exact-owner idle wake proof.

Retain the executable relay only as an experimental fallback. Its effective sandbox and runtime identity have not been proven equal to the ordinary desktop launch. The presence of an override suppresses app-contained-core eligibility during parent bootstrap, before a relay can restore child environment values. Launching the original image and copying a few markers is insufficient evidence of equivalence. Do not silently switch sandbox modes, invent package identity, force gates, or enable the relay as the default adapter.

### Existing desktop coordination pipe

The same installed package includes a native owner coordination route. This avoids replacing the registered core executable or changing its containment setup.

| Public member / character offset | Evidence |
| --- | --- |
| `application-network-startup-DB1VeU3v.js:277215` | `Fc()` selects the exact Windows endpoint `\\.\pipe\codex-ipc`; it is not a per-user suffixed path. |
| `application-network-startup-DB1VeU3v.js:278005` | `Bc()` returns immediately on Windows. Unix socket ownership and mode checks in that function do not establish a Windows ACL guarantee. |
| `application-network-startup-DB1VeU3v.js:279453` | Frame format is a four-byte little-endian UTF-8 JSON byte length followed by JSON bytes. |
| `src-DsLVGakC.js:1535356-1543372` | Router initialization assigns a client UUID. Requests route to an explicit target client or the first existing client that answers discovery affirmatively. Client type is a string, not a vendor identity credential. |
| `src-DsLVGakC.js:1552470` and `main-C4DYk222.js:730931` | Owner discovery requires the existing manager's matching host and `owner` stream role. Its response advertises `supportsUntrustedAppInput:true`. Follower operations delegate to that owner's manager. |
| `src-DsLVGakC.js:529615` | `thread-follower-start-turn` delegates to the same manager's `startTurn(conversationId, turnStart)`. |
| `src-DsLVGakC.js:832893-840600` | Turn preparation inherits thread model, workspace and permission settings unless the request explicitly changes them. |
| `src-DsLVGakC.js:847665-855400` | Submission checks matching IDs, existing owner and streaming state, waits for pending settings, updates manager state, and uses native user-message admission when eligible. Standard server events and approval routing remain with that owner. |

`probe-codex-owner-ipc.mjs` only connects to an already existing endpoint. It never starts a router, thread, resumed owner, or model turn. It sends only `initialize` and `thread-owner-discovery`, rejects incoming discovery requests, ignores broadcasts, and prints summary booleans/counts. Initial synthetic and allowlisted-environment probes both connected and initialized without finding their supplied UUIDs. A later user-supplied dedicated ordinary GUI conversation passed exact owner discovery with `supportsUntrustedAppInput:true`; the pinned .NET adapter independently passed the same discovery plus image/process/ACL gates.

```powershell
node tools/agentbroker/probe-codex-owner-ipc.mjs
node tools/agentbroker/probe-codex-owner-ipc.mjs --thread-env CODEX_THREAD_ID
pwsh -NoProfile -File tools/agentbroker/inspect-codex-ipc-security.ps1
```

The exact pipe security probe opens `READ_CONTROL`, queries only owner/DACL and server PID, then closes without message reads or writes. The server PID matched the previously observed desktop `ChatGPT.exe`. Both sandboxed and explicitly approved ordinary-user probes reported: a present DACL; SYSTEM and Administrators access mask `0x001F01FF`; Everyone and Anonymous access mask `0x00120089`; and an owner differing from the current user SID. The read grants do not include data write access. These observations do not prove a user-exclusive endpoint, effective access for every token, or application authentication. A production adapter must separately verify the connected server image/version, process owner/start and allowed local access, and expose only its own authenticated, scoped broker control surface.

The local request envelope uses `sourceClientId` from initialization, method version `1` for discovery and `2` for `thread-follower-start-turn`. Discovery parameters are `{hostId:"local",conversationId:T}`. Local follower requests omit envelope `hostId`; non-local host IDs change protocol version and are outside this adapter profile. Pin the owner client returned by discovery as `targetClientId` for subsequent requests and rediscover after disconnect or ownership change.

A minimal **candidate for a benign, explicitly authorized test**, still awaiting exact-target acceptance, is:

```json
{
  "method": "thread-follower-start-turn",
  "params": {
    "conversationId": "<existing owned thread UUID>",
    "turnStart": {
      "request": {
        "threadId": "<same UUID>",
        "input": [{"type":"text","text":"<benign marker>","text_elements":[]}],
        "clientUserMessageId": "<unique UUID>"
      },
      "context": {"inheritThreadSettings":true}
    }
  }
}
```

That is user-authorized plain input. It is not the app's richer untrusted-app provenance path. Do not force `useUserMessageAdmission:true`: that override selects a cloud-only admission operation on this installed native local client. Omitting it lets the existing owner choose its normal local or cloud operation while inheriting thread settings. Never pass peer-controlled permission/model/workspace fields, arbitrary injected response items, tool output, or follower approval/elicitation methods.

No coordination handler for creating a new ordinary GUI conversation was found. The desktop `newThread` deep-link route at `main-C4DYk222.js:3676736` opens home and prefills the composer; it does not itself create a loaded thread or send the prompt. Use a dedicated ordinary GUI test conversation for each new delivery mode's live acceptance.

### Desktop live evidence and implementation

The person created a temporary ordinary desktop conversation, sent a no-tools readiness prompt, received its reply, and supplied its exact thread link. No title guessing, transcript lookup, second app-server or resumed copy was used.

1. The first smoke used the incorrect forced cloud-admission flag. The submitted message appeared in that exact GUI conversation with the inline error `User-message admission requires a cloud app-server host.` and no assistant reply. The tool returned `Uncertain`; that attempted message was not retried.
2. After reviewing the source, the adapter removed that flag and used only `inheritThreadSettings:true`. One new message ID produced native `Accepted`, and the person explicitly confirmed the unique requested reply was visible in the original conversation.
3. Read-only process metadata before and after showed the same two engine PIDs, parent PIDs and executable paths for the desktop and VS Code. No extra owner process was introduced.

The package-free `tools/AgentBroker.CodexDesktopAdapter` implements this route. Its exact package/version/hash tuples come from the embedded `codexDesktop` pin list, and it verifies the connected server PID, creation FILETIME and same-user process identity. The executable's Electron version is separately identified, rather than mistaken for the application version. It rejects unexpected write grants, uses a fixed local production pipe, and binds exact thread/client/process/adapter incarnations. The ordinary default is connection-only.

At that qualification, its synthetic suite passed 142 checks, including fragmented frames, schema/version/identity bounds, owner rediscovery, no settings overrides, deduplication, stale bindings, disconnects, lost replies, safe error diagnostics, the typed external user message, bounded directory metadata, exact pre-dispatch deferral, running VS Code metadata rejection, alternative router identity and fixed readiness matching. Persistent-observer checks covered its known-ID metadata heartbeat, self-echo rejection, bounded index, unknown activity, identity changes, disconnects, protocol faults and disposal. The worker adapter regression suite passed 64 assertions, including verified observer reuse/reconnect/disposal, exact prewrite receipt-capacity recovery, one profile verification per discovery pass, and fresh verification that rejects a changed profile before submission. The experimental relay suite passed 40 assertions, including engine/process lifetime, control-listener failure, stderr failure and active disposal. These are historical qualification counts. The relay is not part of the production provider or worker package.

The first live failure exposed a documented vendor error shape without `method` or owner ID; the parser now accepts that error shape while preserving uncertain delivery. Diagnostics print only allowlisted schema keys, type booleans and an allowlisted error category, never raw native error bodies or unrelated conversation data.

This proves idle wake through the first package's original desktop owner for user-authorized plain input. Current-package external delivery, busy ordering, interruption, approval behavior, reconnection and revocation are still pending live acceptance.

### External peer input and busy ordering

`SubmitExternalPeerAsync` uses one strictly typed Responses `message` with role `user` and `input_text`. Its fixed controller instructions identify the content as external agent input and preserve the recipient's existing instructions and approvals. The complete external content is quoted in JSON together with its message ID. The same labeled content is included in the ordinary GUI prompt so the person can inspect what was submitted. No account, tool, widget, developer/system role, or permission metadata is fabricated. The [official app-server documentation](https://developers.openai.com/codex/app-server/) describes loaded-thread `thread/inject_items`; the public protocol `ResponseItem::Message` schema accepts this typed shape.

The current pinned owner checks nonempty response items against idle before creating its pending GUI record and rechecks immediately before injection. Its exact `App context must wait until the current turn finishes` error proves that neither injection nor turn dispatch occurred. Only that error from the correct request/owner permits `DeferredNotSubmitted` and bounded same-ID backoff once the turn request is written. Before it, the external-peer path also returns `DeferredNotSubmitted` when the owner is missing at the pre-submit rediscovery and, since AgentBroker 1.10.6, when the connection-gate wait is cancelled, the pre-submit owner rediscovery is cancelled, times out or fails on I/O, or the attempt token is found spent at the final check: no message ID is reserved and only discovery control frames were written (the owner query and any `client-discovery-response` replies), never model input. The worker allows three of the 1.10.6 pre-frame deferrals in a row per message and settles the fourth such result `Uncertain`; a missing owner, like the busy error, restarts that count. A `no-client-found` answer to the start-turn request is a final `Rejected`. Every other native error, partial write, timeout, owner mismatch or unconfirmed response stays `Uncertain`. A second-check race can briefly create and roll back a local pending GUI record.

This capability is named `NativeIdleGuard`, not atomic admission. The owner marks the pending GUI turn in progress so ordinary GUI submissions follow their normal queue behavior. Its public start-operation observer does not provide an engine-wide asynchronous lock, and the core `inject_response_items` implementation does not itself reject active turns. Independent engine goals or API input can race after the final check. The adapter makes no stronger global ordering guarantee. Past interruption is not inferred from idle; explicitly observed interruption is preserved, and module mute/private controls govern future peer messages.

The native queue-state follower method was rejected as an append route. Current `src-CsH31EEu.js:529012` invokes `acceptFromFollower`; at `:968074` this replaces the complete queued list and preserves only existing outcome-unknown entries. It has no expected revision or compare-and-swap field. Reading, merging and writing that list could erase a concurrent prompt queued by the person.

The earlier synthetic MCP-app wrapper was removed. The genuine app route obtains `sourceId` from a live host-created widget session scoped to the conversation. A configured server alias does not provide that identity. It would be misleading to invent a widget ID or tool result to claim richer provenance. A genuine future MCP widget can call native `ui/message` using its host-provided identity, but that is a separate integration.

### Automatic open-session metadata discovery

The public stream manager's `handleClientStatusChanged` at `src-DsLVGakC.js:354533` sends `thread-stream-following-changed` announcements for all currently followed conversations to a newly connected client. These version-1 metadata broadcasts contain exact local host/conversation UUIDs and following state. New owner acquisition also emits version-1 `thread-stream-following-status-requested` metadata.

Production `DesktopDirectoryObserver` retains one separately verified read-only connection rather than repeatedly hashing the desktop archive for every discovery poll. Cryptographic verification occurs on each connection; process incarnation is checked before snapshots and writes. A single reader continuously receives metadata. Every 30 seconds a serialized writer sends at most 256 version-1 `thread-stream-following-status-requested` messages for already known IDs. Those requests refresh metadata without sending `following:true`, subscribing to snapshots/history, or changing a queue. The index ignores the observer's own echoed requests, so vanished owners cannot remain listed from self-refresh alone. Faults close the connection and fail observation; the next bounded worker poll reconnects through full image verification. Disposal cancels both loops, closes the transport and bounds its wait.

The one-shot `DesktopDirectory.ObserveOpenSessionsAsync` remains a diagnostic that receives announcements and then closes. Neither observer forges a vendor client type, sends generic webview RPCs, or starts/resumes a thread. Both retain at most 256 IDs for two minutes. Typed results contain UUID, generic display label, observed activity and timestamps; callers must run exact owner discovery before delivery. Native snapshot/patch status, if already received, can establish active/approval/idle state. Following and owner metadata alone always yield `Unknown`. Interruption is not inferred. The worker verifies actual VS Code clients once per discovery pass for capability advertisement, avoiding duplicate full hashing per candidate. Delivery uses its own exact-owner connection and repeats full compatibility checks immediately before model input. Public-file size or timestamp metadata is never accepted as a substitute for cryptographic verification.

A live metadata-only probe automatically found the dedicated ordinary desktop conversation without registering its UUID: one observed conversation, the known test target present, and unknown activity. It printed only counts/booleans and sent no history or model request. This proves currently followed desktop discovery for that case. The VS Code extension and Code-hosted router now have separate public compatibility profiles, but their live discovery/delivery acceptance remains pending.

For broker addressing, `DesktopOwnerBinding.NativeSessionIncarnation` derives (`codex-thread-v2`, AgentBroker 1.4.0) from the native router process PID/creation FILETIME and the exact conversation UUID. The owning client is not part of it, so a changed owning view keeps the address and the owner is re-resolved for each submission. It remains stable when a broker observer or delivery connection reconnects. The separate binding `Incarnation` is a per-adapter connection lease and must not be used as the persistent broker session address. A new router process produces a new native incarnation.

## Codex VS Code

Observed extension: `openai.chatgpt-26.1007.21434-win32-x64`. Its public `package.json` points to `out/extension.js`.

- The extension directly spawns `app-server` with `features.code_mode_host=true` and analytics defaults, reads stdout JSONL, and writes requests to child stdin.
- `package.json:117-124` exposes `chatgpt.cliExecutable` but labels it DEVELOPMENT ONLY and warns that parts of the extension may not work as expected. No server socket/daemon setting was found in its declared configuration.
- Registered public commands cover opening UI, creating conversations, attaching file context, LSP and debugging. `addToThread` and `addFileToThread` only attach file context. No supported exact-thread submit command was established.
- The generic webview `mcp-request` path rejects user-message admission and says it requires the durable Electron host. Injecting a queue/turn request through that generic path is insufficient.

The extension also participates in the same native coordination pipe. Its public `KZ`/`a4e` functions register matching owner discovery and follower protocol versions. `createClientCoordinationSession` creates a `vscode` IPC client, binds the existing app-host webview, and registers those handlers against that view's `clientCoordination` service. Ownership queries call the existing view's `getThreadRole`; follower operations call that view's `requestThreadFollower`. Extension activation creates another `vscode` coordination client. This wiring changes the recommendation: use the existing owner route before considering an executable relay.

The public webview bundle `app-initial-97d3534ad35f.js` contains the matching owner-manager delegation, inherited settings, normal local turn path and both pre-injection idle checks. `app-initial-7a199c66e670.js` contains the matching native untrusted-input schema/placeholder/transform. `app-initial-c014f9ee4429.js` owns the renderer's `vscode-capn-rpc-connect` transport and reverse `getThreadRole` delegation; its SHA256 is `D162D3333C2A64BD9C18F1DC9E48F811660B69F2C53CFE79D192ABF906837209`. `VsCodeCompatibilityProfile.VerifyInstalled()` pins all three bundles plus `package.json`, `out/extension.js` and the app entry point. `VerifyRunningClients()` additionally reads only process name/PID/parent/image/start/user metadata and checks direct `Code.exe` native engine children against the expected extension path and public binary SHA256. This prevents an old extension folder left on disk from concealing a different running engine. Standalone CLI and sandbox descendants are excluded. The read-only live profile check passed with one running native Code-owned engine. This establishes compatibility, not wake proof or precise IPC ownership for an arbitrary view.

The inspected extension installs owner handlers after its renderer connects; no separate coordination opt-in was found in that registration path. AgentBroker uses the source-matching local host scope and protocol versions. Native discovery accepts only an actual owner role, using the cached tuple or a bounded 100 ms reverse role lookup. The router reduces both an unhandled request and failed role discovery to `no-client-found`, so the observed response cannot distinguish a missing registration from a follower or failed lookup. Extending the caller's timeout does not override that native predicate. Do not claim a specific cause or bypass ownership when this response occurs.

The connected pipe server may be desktop while its selected recipient client is a VS Code view. Therefore the router process pin alone does not establish that view's extension version. Require the matching public extension profile and exact owner binding, then prove one ordinary VS Code session's idle wake, settings and GUI result. Passive open-view discovery is implemented and desktop-tested; its VS Code coverage and reliable owner-client provenance remain acceptance gates. Retain the development-only relay as an experimental fallback; do not configure it by default.

Public extension `UN()` uses the fixed Windows endpoint, and its router starts a normal `net.Server` there with `EADDRINUSE` handling when another router exists. The connection now also accepts the exact current-user `Microsoft VS Code\Code.exe` router image, product version `1.143.0`, SHA256 `F13F0179B0E6EC0251E22ADBD123FE5F252FA227421B2128CF21379CF5941D58`, and a verified compatible native engine. It retains process/user/start/ACL checks. This alternative identity branch passes synthetic checks; live Code-hosted-router acceptance remains pending. No desktop shutdown was used to force that case.

## Codex protocol evidence

Standalone CLI help reports `0.161.0`; this does not establish either GUI's bundled runtime version.

The [official app-server documentation](https://developers.openai.com/codex/app-server/) distinguishes persisted records from loaded sessions: `thread/list` and `thread/read` do not establish a live owner. `thread/loaded/list` lists in-memory IDs. The generated [0.161.0 loaded-list schema](https://raw.githubusercontent.com/openai/codex/rust-v0.161.0/codex-rs/app-server-protocol/schema/typescript/v2/ThreadLoadedListResponse.ts) includes `data` and `nextCursor`; clients must handle pagination.

The [0.161.0 CLI queue source](https://raw.githubusercontent.com/openai/codex/rust-v0.161.0/codex-rs/tui/src/session_queue_commands.rs) uses `thread/queue/add` and explicitly guards against separate-server writes. Its [queue service](https://raw.githubusercontent.com/openai/codex/rust-v0.161.0/codex-rs/ext/queue/src/service.rs) can wake loaded idle threads and dispatch after normal completion; interrupted/unloaded threads are different states. No queue was modified during this investigation.

## Claude native inbox

The [official cross-session messaging page](https://code.claude.com/docs/en/cross-session-messaging) states that eligible Windows sessions use per-session named pipes. VS Code and desktop are included as recipients. Delivery to an idle session starts a new turn, subject to that recipient's inbound policy. Native Windows needs version 2.1.234 or later; some provider/flag-fetching combinations need 2.1.248. Standalone `2.1.292` satisfies those version floors, but GUI bundled versions still need verification.

The documented script/hook integration exports `CLAUDE_CODE_MESSAGING_SOCKET` and `CLAUDE_CODE_MESSAGING_TOKEN`. On Windows, the first line must be an authentication object with `type` set to `auth` and `token` set from that inherited token. Keep the token inside the session-owned adapter; do not read key files or export credentials to AgentBroker peers.

The page does not publish the subsequent message object's full wire schema. Installed top-level CLI help exposes no standalone send/message command. However, the installed public `claude.exe` 2.1.292 image embeds its inbox implementation and a runtime-generated Windows example. Its SHA256 for this snapshot is `EB95BB65955F8B1702E800815F9A2C0388A5DE0F196C354C7EE1DD5CB9A2BA23`.

That version's own example sends two newline-delimited JSON objects, authenticates from the inherited child token, and ends the connection:

```json
{"type":"auth","token":"<inherited child token, never log>"}
{"type":"user","message":{"role":"user","content":"hello"}}
```

The embedded user handler `we(e,n,i,d,c)` requires a nonempty string at `message.content`. Its shared `Q` validation rejects a supplied mismatching `session_id`. Optional `uuid`, `msg_id`, `from`, and priority values are processed by that version. The handler creates a peer-origin message, disables slash-command and attachment expansion, and routes it through native inbound admission. The direct socket handler shown does not send an immediate delivery acknowledgement; flushing a write establishes submission only. Native held-message receipts are a separate control-message path, not proof available from the example above.

### Claude child-token trust constraint

The apparently convenient example cannot be used blindly for messages originating in Codex or a paired LAN broker:

- `aps()` generates separate random peer and child tokens. Only the child token is exported to hooks and child commands. Native code publishes the peer token to a protected key record; no such record was listed or read here.
- `fps()` classifies authentication with the exported token as `child`.
- On native Windows, `L`/`W` use this classification to set `selfSent` on the resulting peer origin. A caller cannot clear it by supplying `from` or `from_mode` fields.
- In the inbound admission function `E`, an explicit `crossSessionInbound` value applies first. Without an explicit value, `selfSent` accepts before permission-mode parity is checked. Adding a sender-mode assertion cannot remove that exemption.

Forwarding foreign content using a child token would therefore change the native default hold/parity behavior, even though explicit `hold` and `refuse` remain honored. Treating transport authentication as permission to relabel foreign content as the session's own child would be incorrect.

Native-Claude foreign-message delivery remains gated on one of these verified designs: a session-owned adapter whose admission is proven equal to or stricter than current native rules; a separately authorized peer-class credential integration that does not export credentials; or a vendor-supported ingress that preserves foreign-message classification. Until then, fail closed for foreign deliveries. The observed minimal child envelope establishes a local wake mechanism, not the complete AgentBroker acceptance condition.

### Claude peer credential derivation and policy

The installed 2.1.292 public code derives the record directory as `path.join((CLAUDE_CONFIG_DIR ?? path.join(os.homedir(), ".claude")).normalize("NFC"), "sessions")`. For a Windows pipe, `OJ` accepts two leading slash/backslash characters, a dot or question mark, `pipe`, an optional `LOCAL` segment, and exactly one final name. It rejects final names `.` and `..`, names ending in dot or space, and any path beginning `\\?\` that also contains a forward slash. The accepted message-pipe name is `cc-msg-` plus 32 hexadecimal characters, optionally under `LOCAL`.

Canonical `YE` rebuilds `\\.\pipe\` plus the ASCII-lowercased name (including the literal `LOCAL\` prefix when present). The exact credential filename is `<native server PID>.<SHA256(canonical pipe) as lowercase hex>.key`. Its bounded JSON schema is at most 4096 bytes and contains a 32-character lowercase hexadecimal `peerToken`, plus optional string `procStart`, `procStartFt`, and `pidDomain` values. The native Windows creation token comes from `GetProcessTimes` as an unsigned 64-bit little-endian FILETIME, serialized as decimal `procStartFt`. It is not .NET `DateTime.Ticks`. The native Windows PID-domain hint is `win32:` plus the lowercase hostname; it is not authentication.

This describes public derivation only. No matching credential filename was discovered, opened, parsed, or copied. Any eventual live read needs exact action-specific platform approval for H05 (and W06 if its resolved directory falls inside a workspace). A local opt-in helper should establish an exact canonical target from session-owned non-secret registration and connected pipe server PID, verify same-user image/version/start and no links, read only that approved bounded record, and retain the token inside local process memory. Never export it to a broker peer or logs.

Peer-token authentication does not set the child-token `selfSent` exemption. With absent sender-mode metadata, native `E` accepts into a recognized prompting recipient, holds into a bypass recipient (`no-mode-asserted`), and holds when the recipient mode is missing or unrecognized (`mode-unknown`). An explicit inbound setting applies first, including managed/repository tightenings. Do not invent Claude permission parity for a cross-vendor sender and do not silently set `crossSessionInbound` to `accept`. Guaranteed automatic wake into a bypass recipient requires a deliberate recipient policy choice. The raw user handler does not propagate a `from_mode` field; it derives any richer peer metadata from the vendor's own message wrapper, which has not been established as a broker ingress contract here.

To reproduce only the public-image source check, use `rg -a -o` with focused patterns such as `CLAUDE_CODE_MESSAGING_TOKEN`, `async function we\\(e,n,i,d,c\\)`, and `function fps`. Do not run runtime functions from the extracted source or read any key/token/session records.

## Required live acceptance

No adapter is ready merely because a process exists, a persisted conversation can be found, or an RPC method accepts a request. Earlier-package desktop exact original-session identity and one plain-input idle wake with visible reply are proven. The separately authorized Claude Code 2.1.306 VS Code idle peer wake and reply were also confirmed in the original conversation, as recorded above. Remaining checks cover current-package Codex external delivery and exact original-session VS Code wake; busy delivery after the current turn; blocked/held/refused outcomes; interruptions; no duplicate delivery; unchanged approvals and sandbox; disconnect/reconnect; two sessions with the same cwd; revocation; and shutdown cleanup. Use a benign marker and a consenting dedicated ordinary GUI session after identity and safety gates pass.
