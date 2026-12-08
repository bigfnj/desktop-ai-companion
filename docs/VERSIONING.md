# Versioning

Three numbers, deliberately independent. This file exists because the scheme was consistent in practice but
written down nowhere, so it had to be reverse-engineered from the source to answer "what are we doing?".

## 1. The host product version

One value, in [`ProductVersion.props`](../ProductVersion.props): `DesktopAICompanionVersion` (and
`DesktopAICompanionAssemblyVersion`, the same value with a `.0`). Plain `MAJOR.MINOR.PATCH`, no zero padding.

It drives the exe, the assembly metadata, the MSI authoring, the release verification and the git tag, and it
is the only version a user thinks of as "the app version". Bump it when engine code changes and you intend to
tag; `vX.Y.Z` must match it or `release.yml` refuses the tag.

- **PATCH** — a fix inside the exe, no new capability. (1.9.5 → 1.9.6: a hanging companion could not let
  go.) **Also an additive ABI member that adds no capability**, which in practice means a new
  `ModulePermissions` flag: a module could already do the thing, so the flag adds only a DISCLOSURE.
  (1.1.4 → 1.1.5: `ModulePermissions.AgentTranscripts`, which discloses a read a module was always
  able to perform.)
- **MINOR** — a new user-visible capability in the host, or an additive ABI member that lets a module
  DO something it could not do before.

  **One release broke this rule: host 1.6.1.** It added `OptionsPane.InfoChanged` and
  `OptionsPane.NotifyInfoChanged` (an open pane's Info rows refresh when a module says they changed), a capability
  member by the rule above, and shipped as a PATCH. The number is history now and stays; the rule is unchanged,
  and the next capability member, host 1.7.0's `PaneAction.EnabledWhen` and `ICatalogListing`, took the MINOR
  step (BACKLOG N-abi-01). A module that uses `NotifyInfoChanged` declares `MinHostVersion = "1.6.1"`, the host
  that introduced it, as the rule in section 3 says.

  The capability-versus-disclosure line is the one this file did not draw, and it matters because most
  of `ModulePermissions` is unenforced by design: the host performs no gating for `Speech`,
  `ScreenContext`, `Storage`, `Microphone`, `SystemAudio` or `AgentTranscripts`, so declaring one grants
  a module nothing. Calling that MINOR would bill a consent-screen string as a feature. Whichever it
  is, the rule below is unchanged — the bump is mandatory, because the INSTALLER cares about
  `FileVersion` changing and not about which component moved.
- **MAJOR** — unspent so far. Reserve it for a break in settings or the ABI.

**It MUST be bumped in the same change as any plugin-ABI edit.** `DesktopAICompanion.Contracts` stamps its
`FileVersion` from it, and Windows Installer skips refreshing a file whose version did not change, so an ABI
change shipped without the bump installs a stale `Contracts.dll` and every module fails to resolve the new
types.

## 2. Each module's own version

`ModuleInfo.Version`, a string literal in each `modules/<Name>/<Name>Module.cs`. Plain `MAJOR.MINOR.PATCH`,
independent of the host and of every other module.

The committed-ZIP freshness check reads the literal from the module DLL. It recognizes a directly returned
`ModuleInfo` initializer or a get-only `Info` auto-property whose constructors each initialize the property
with the same version. Any other direct call to the `ModuleInfo.Version` setter in that DLL makes the ZIP
unverifiable, including a write in a helper type or on an unrelated `ModuleInfo` instance.

- **PATCH** — a fix, a UI tidy, or **picking up a change from source-linked code**. That last one is not
  optional and is the most common reason a number moves: a module that source-links the converter engine goes
  stale the moment that engine changes, and `Test-ModulePublishFreshness.ps1` fails CI until it is republished.
  (Companion Studio 1.4.18 exists only because the emitter changed under it.)
- **MINOR** — a new capability the user can see. (Companion Studio 1.5.0: the behaviour timeline.)
- **MAJOR** is for dropping a setting or changing its meaning. Remembrance 2.0.0 took it first: its "Create a
  folder per capture" checkbox became a choice between a folder per capture and a folder by date. AgentBroker
  2.0.0 took it next (below).

AgentBroker's 1.10.x series used PATCH for some new capabilities. Version 1.10.9 added Codex chat
discovery and wake controls. Version 1.10.13 added `inspect_codex_thread` to check a local chat's
mail and wake capabilities. Version 1.10.15 added the session ID filter, and 1.10.17 added linked message
corrections. Those versions identify published packages. AgentBroker 2.0.0 is MAJOR because it drops a setting
and changes what another one means: the per-broker attachment list ("Allow or stop attachments", 1.10.5 to
1.10.17) is no longer read, and while "Allow file attachments with paired brokers" is on, every paired broker
that has attachments on can send files. The switch still defaults to off. From 2.0.0 on, an AgentBroker release
that adds a user-visible capability takes a MINOR bump.
[Module release history](../modules/AgentBroker/AgentBrokerModule.cs)

**The number lives in three places and the gate fails unless they agree**: the source, `modules-dist/modules.json`
and `catalog.json`. `New-ModulePublish.ps1 -ModuleId <id> -Commit` updates all three in the one order that
works. The in-app Update button compares the catalog's number against the installed one, so a mismatch either
offers an update forever or never offers one at all.

## 3. `MinHostVersion`

Also on `ModuleInfo`: the oldest host the module will load on. The loader refuses the module below it.

Bump it for one of two reasons only: **the module calls an ABI member that host introduced**, or **the module
produces output that older hosts would silently read differently without refusing it by name**. Not on every
host release, or a module stops working on hosts that could have run it perfectly well. The second reason is
rare. Companion Studio 1.6.1 raised its floor to 1.13.0 when its converter began preserving hexadecimal
floating-point spellings that older hosts could silently misread. Studio now declares `hex-literals` on each
converted member that needs it. Hosts before 1.15.0 refuse that member by name, so Studio can again load on
its 1.10.0 ABI floor. Existing untagged companions remain readable. At the 1.0.0 rebase every module
asked for `1.0.0` because the mandatory clean install removed older hosts. The history
restarted there, and nearly every shipped module has raised its floor since, each when it first called a
member a newer host introduced, except Studio 1.6.1's raise for its output.
[`module-authoring.md`](module-authoring.md#minhostversion) lists each raise with the member or output that
forced it; the `MinHostVersion =` line in each module's source is the authority over
that list. (This said every module still asked for `1.0.0` until N-audit-1106-188.)

**Sequencing:** publish a module only AFTER the host release its `MinHostVersion` names has shipped. The
Modules pane asks the loader's question before it offers anything, so a user on an older host is not handed a
module or an update their host would refuse: the install card's button stays grey and the installed row offers
no Update, and both say which host the module needs. Publishing early therefore strands every user on the
current release behind "needs a newer app" for a release they cannot get yet.

## What is NOT a product version

`DesktopAICompanion.Contracts` has **`AssemblyVersion` frozen at `1.0.0.0`**, for ever. That is the ABI *binding*
identity: a module built against any Contracts must resolve against any other, so it cannot move. Its
`FileVersion` separately tracks the product version, for the installer reason above. Module assemblies declare
no version at all and are therefore `1.0.0.0` too — the version a user sees in the Modules pane exists only in
that `ModuleInfo.Version` string, never in assembly metadata.

## Delivery, since it decides whether a bump needs a tag

| what changed | ships via | needs a host release? |
|---|---|---|
| a companion, a pack, `catalog.json` | `master` over raw.githubusercontent | no |
| a module | `modules-dist/` over raw.githubusercontent | no |
| engine code in the exe | the MSI / portable ZIP on a `v*` tag | **yes** |
| an embedded resource (e.g. `companion-thumbnails.zip`) | the exe | **yes** |

Merging to `master` IS the companion and module publish. The MSI and ZIP bundle neither.

## Companions have no version, and that is on purpose

A companion catalog entry carries `id`, `name`, `author`, `url`, `sha256`, `bytes` — no version. Adding one would
mean maintaining a number by hand for every companion in the catalog, and it would be silently wrong the first
time someone forgot.

**A companion's freshness is decided by its CONTENT HASH instead** (`CompanionProvenance`, host 1.9.7+). The catalog already
records the SHA-256 of the exact bytes it serves, and the installer writes those bytes verbatim, so hashing the
installed `animations.xml` answers "is this current?" with data that already exists and cannot drift from the
thing it describes.

This was not always true, and the gap was invisible: until 1.9.7 the Companions pane diffed the catalog **by id
alone**, so a companion you already had was filtered out of "available to download" however much its content had
changed. A corrected companion reached new downloads only, while the pane reported *"you already have every
available companion"*. Correcting 31 companions in one change is what surfaced it.

Alongside each installed companion the app now writes **`catalog.sha256`**, the hash as installed. That is what
separates "the catalog moved on" (update silently) from "you edited this" (warn before replacing). A companion with
no stamp cannot be told apart from an edited one and is **not** assumed safe, so:

> **Every companion installed before 1.9.7 will warn once** on its first update, because nothing recorded what was
> installed. That is a transition cost, not a bug. Backfilling the stamp from the current file was considered
> and rejected: it would assert the file is unmodified, which is exactly the thing the stamp exists to not
> guess at.

A companion installed from the catalog now also keeps **`catalog.install.json`** in its folder: the record of every
file the app wrote for it, each with the hash it read back after writing it (N-shipped-shimeji-tick-01). That record
is what **Uninstall** goes by for a catalog-installed companion, a pack's hidden members included: it removes only the
files the app can show it wrote and that are unchanged, and lists everything else (a file you edited, a file you
added, a copy an update kept for you) with its reason, every one of them, with a Copy list button, also when the
uninstall could not finish (a file in use by another program) and has to be run again: then each file of its own it
did not get to is looked at again, and those that still hold what the app wrote are listed apart as not removed yet;
the next Uninstall removes them if they are still unchanged, and a file you changed in the meantime is listed as yours
and kept. Two instances of the app never change
the companion library at the same moment through a catalog download, update, uninstall or cancel, or the deletion of a
companion's folder: the second waits a moment and then says it is busy. (Companion Studio can still publish a
companion meanwhile.) When something
stays, the record stays too, as an "uninstalled; some files were kept" card with Clear, so the app still knows those
folders belonged to the companion. A companion installed before records keeps its proof in `catalog.sha256`: the pair
is removed only while the stamp matches the file. Companions made in Companion Studio or placed by hand carry neither
and keep the uninstall they always had.

`<header><version>` inside a companion's XML is a CONVERTER format marker: `0.1` (flat hub weights) up to the
emitter's current `ConvertedFormatVersion`. The rungs, and the migration verb that moves a pet off each, are
`FormatLadder` in [`PetEmitter.cs`](../tools/ShimejiConvert.Engine/Emit/PetEmitter.cs), with a comment on
every version constant. Read them there rather than from a list here: until N-audit-1106-190 this sentence
still gave the chain as numbered before 858df9f renumbered all of it (1.0 → 0.1 through 1.8 → 1.0). It gates
the migration verbs and is not an update signal; the host reads it only for display.
