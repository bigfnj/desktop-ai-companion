# Writing a DesktopAICompanion module

Everything the app can do beyond putting a companion on screen is a **module**: a separate DLL, loaded in its own
collectible `AssemblyLoadContext`, that talks to the app only through a small published contract. Fortunes,
the AI brain and Companion Studio are all modules; the base is a companion engine and a module host.

This is the guide to writing one. It assumes you can build the repo (`pwsh build.ps1 -Release`).

---

## Start here

**In your own repo**, nothing here to clone. `DesktopAICompanion.Contracts.nupkg` and `DesktopAICompanion.ModuleKit.nupkg`
are attached to every [GitHub release](https://github.com/bigfnj/desktop-ai-companion/releases) (checksummed in
`SHA256SUMS.txt`); download them, point a package source at the folder, and:

```powershell
dotnet new install <path>\templates\desktop-ai-companion-module
dotnet new desktop-ai-companion-module -n MyThing --moduleId mything --displayName "My Thing" --standalone true
dotnet build -c Release
```

```xml
<!-- nuget.config beside your project -->
<configuration><packageSources>
  <add key="desktoppet" value="C:\path\to\downloaded\packages" />
</packageSources></configuration>
```

They are deliberately **not on nuget.org**: the contract's package version tracks the host release, so
publishing would mean a new public package on every release even when the ABI has not changed. Say so in an
issue if you would rather have them there — `packaging\New-NuGetPackages.ps1` is one command away from it.

Simpler still, if you do not want ModuleKit: the portable ZIP contains `DesktopAICompanion.Contracts.dll` beside the
exe. A plain `<Reference>` to it is enough to write a module.

Then copy the build output folder to `%LOCALAPPDATA%\Programs\Desktop AI Companion\modules\mything\` and
restart the app. That is the entire deployment story: **no signature, no allowlist, no catalog needed.**
Verify it with `DesktopAICompanion.exe --module-selftest=mything`.

**Inside this repo** (first-party modules), drop `--standalone` and it wires project references instead:

```powershell
dotnet new install .\templates\desktop-ai-companion-module
dotnet new desktop-ai-companion-module -n MyThing --moduleId mything --displayName "My Thing" -o modules\MyThing
dotnet build modules\MyThing\MyThing.csproj -c Release
```

That produces a module that already works: a tray item, a settings pane whose values round-trip, a reaction
to the companion being poked, and a self-test. Run `.\packaging\Test-ModuleTemplate.ps1` to see the same thing
scaffolded, built and verified end to end.

Pick the **id** deliberately. It names the output folder, the settings and storage keys, the self-test flag
and the catalog entry, and changing it later orphans the user's settings.

---

## The two assemblies

| | `DesktopAICompanion.Contracts` | `DesktopAICompanion.ModuleKit` |
|---|---|---|
| What | The contract: `IModule`, `IHost`, `ICompanion`, the DTOs | Convenience helpers |
| Reference as | `Private="false"` (project) or `ExcludeAssets="runtime"` (package) | normal (private) |
| At runtime | **one shared copy**, owned by the host | a copy **inside your module's folder** |
| Stability | `AssemblyVersion` frozen at `1.0.0.0`, forever | ordinary library, moves freely |

`Private="false"` on the contract is the single most important line in your csproj. The loader resolves
`DesktopAICompanion.Contracts` from the *default* context, so host and module share one copy and the types unify. Ship
your own copy and every cast to `IModule` fails at load with a message that looks like nonsense.

The reverse is true for ModuleKit: it ships *with* you, so each module can move to a new ModuleKit
independently.

---

## The contract

One file: [`src/DesktopAICompanion.Contracts/PluginApi.cs`](../src/DesktopAICompanion.Contracts/PluginApi.cs). It is
deliberately handle-based (`ICompanion`, never the app's `FormCompanion`) and framework-agnostic (no WinForms, WPF or
`System.Drawing`) so it can stay small and stable.

**You implement** `IModule`: `Info`, `Init(IHost)`, `Shutdown()`. Exactly one public class per DLL.

**You consume** `IHost`: companion events (`CompanionSpawned`, `CompanionPoked`, `CompanionLanded`, `HostShutdown`), speech (`Say`,
`SayAll`, `SpeechEnabled`), animation (`TryPlayAnimation`, `PlayAnimationAll`), screen reading
(`CaptureScreenContext`), storage and settings (`GetStorage`, `GetSettings`), input (`RegisterHotkey`,
`RegisterDropResponder`, `RegisterPokeResponder`), content (`FetchCatalogItemsAsync`,
`DownloadCatalogItemAsync`), companions (`GetCompanionManager` → `ICompanionManager`), UI (`AddTrayItems`,
`AddOptionsPane`, `PickFilesToOpen`, `OpenLink`, `IsDarkTheme`), and diagnostics (`Log`).

Two of those are worth calling out because they are easy to reimplement badly:

- **`IsDarkTheme`** (host 1.0.0+) — if you own a window, theme it from this, not from the OS registry. The
  user's choice is light / dark / **system**, and only the host knows which is set; reading the OS directly is
  correct for "system" and wrong the moment someone pins the opposite. Re-read it when you build UI rather
  than caching, since a preference change takes effect on the next open.
- **`Log(Info.Id, message)`** (host 1.0.0+) — your diagnostic channel, tagged with your id. Before it existed
  a module's only way to report anything was `SayAll`, i.e. making the companion talk to the user about an
  exception. Best-effort and never throws.

### Screen reading

`CaptureScreenContext` (declare `ModulePermissions.ScreenContext`) returns a `ScreenContext`. It is **not**
a screenshot — it is metadata, and host 1.1.0 widened it considerably. Declaring `MinHostVersion = "1.1.0"`
is the price of touching the last two members:

| member | since | what it is |
|---|---|---|
| `WindowTitle`, `ProcessName` | 1.0.0 | the foreground window |
| `MonitorBounds` | 1.0.0 | the monitor the **companion** is on, not the one the front window is on |
| `WindowUnderCompanion` | 1.0.0 | title of the window the companion is standing on, or null |
| `ForegroundWindowBounds` | **1.1.0** | visual bounds (DWM extended frame) of the front window, or a zero-size rect |
| `Windows` | **1.1.0** | every ordinary window, frontmost first, across all monitors. Never null |

**Prefer `Windows` to a screenshot.** "The front app is Code, and Outlook and Edge are also open" costs one
bounded window enumeration and no inference. The same knowledge from pixels costs a capture, a downscale and
a vision model that may not be able to read the result, and it survives cases GDI capture does not because it
never touches the framebuffer. Each `ScreenWindow` carries `Title`, `ProcessName`, `Bounds`, `MonitorIndex`
(largest-share, or -1), `IsForeground` and `ZOrder` (0 is frontmost).

**If you do capture, capture the window.** `ForegroundWindowBounds` exists so you can frame the window instead
of the monitor, which matters more than it sounds: a monitor capture is downscaled twice before a vision model
sees it, and on a 2560-wide display that leaves body text around 6px tall. Two rules the host does not enforce
for you — treat a zero-size rect as "no usable window" and fall back to `MonitorBounds`, and intersect the
window rect with the monitor you are capturing, because the front window may be on a different display
entirely. AI Brain's `ChooseCaptureBounds` is the worked example, including its 320x240 floor below which
framing a window is not worth it.

> ⚠️ **`Windows` is personal data.** Titles routinely carry document names, URLs and mail subjects, and this
> member widens a module's view from one title to all of them. Never log it (`Log` writes to a file users are
> told they can attach to an issue), and disclose any use that leaves the machine. The contract repeats this
> at `PluginApi.cs`, and it is the one note in this guide that is a rule rather than advice.

### Permissions

Declare only what you use — they are shown to the user *before* install, so an honest list is a feature:

```csharp
Permissions = ModulePermissions.Speech | ModulePermissions.Storage,
```

A service you did not declare hands back a **refusing stand-in** rather than throwing: without
`ModulePermissions.Companions`, `GetCompanionManager` returns a manager whose every verb returns false with a reason. So
check return values; do not assume success.

**Some flags are ENFORCED and some are only DISCLOSED, and you need to know which yours is.** Five are
enforced, all through one predicate (`CompanionHost.ModuleDeclares`): `Audio` gates `PlaySound`, `Voice` gates
your speech responder being offered a line, `Network` gates `OpenLink`, `Companions` gates
`GetCompanionManager`, and `ClaudeCodeSignIn` (host 1.8.0) gates the Claude Code sign-in token the host keeps for
every module the user allows (`IHostCredentials`). That last one needs more than the declaration: the user must also
allow it for your module in the Modules pane. Declared without that grant you are told `ConsentRequired`, undeclared
`Denied`, and either way nothing is read or written. The rest are **disclosure only**: `Speech`, `Animation`,
`ScreenContext`, `Hotkey`, `Storage`, `Microphone`, `SystemAudio`, `AgentTranscripts`, `InputSynthesis`,
`InputMonitoring`, `LaunchProcess`, `MicrophoneUsage`. Nothing stops you using those capabilities without declaring
them.

That is deliberate, not an oversight. A module is an ordinary in-process assembly running with the user's
full privileges; there is no sandbox and pretending otherwise would be security theatre (see
[`module-ecosystem-roadmap.md`](module-ecosystem-roadmap.md)). What the flags buy is *informed consent*, and
they only buy it if you are honest. Declaring nothing and doing everything works perfectly and is the one
thing that would make this system worthless.

| flag | since | what declaring it tells the user |
|---|---|---|
| `Microphone` | 1.0.0 | you record audio input |
| `SystemAudio` | 1.0.0 | you record what they hear |
| `AgentTranscripts` | **1.1.5** | you read the transcripts a coding agent writes about its own session |
| `InputSynthesis` | **1.1.5** | you synthesize keyboard or mouse input into the OS |
| `InputMonitoring` | **1.2.5** | you watch keyboard or mouse activity the user did not direct at the pet (a low-level hook, polled key state, raw input, an idle timer). No shipped module does; `PluginApi.cs` names the blocked work it waits for |
| `LaunchProcess` | **1.2.5** | you start a child process you chose (an engine, a converter, a downloaded tool). AgentBroker, AI Brain, Companion Studio and Remembrance declare it. Shell-opening a path or URL the user asked for is deliberately not this |
| `MicrophoneUsage` | **1.6.0** | you see when another application is using the microphone, and when each last started and stopped, from the record Windows keeps for its own microphone indicator. No audio; Remembrance and Reminder declare it. Not `Microphone`, which says you record |
| `ClaudeCodeSignIn` | **1.8.0** | you read, replace or remove the one Claude Code sign-in token the host keeps for the modules the user allows. Enforced, and only after the user's grant (above); AI Brain and Remembrance declare it |

> ⚠️ **`AgentTranscripts` covers the most sensitive read in this application.** Claude Code's
> `%USERPROFILE%\.claude\projects\<slug>\<session>.jsonl` and Codex's `%USERPROFILE%\.codex\sessions\...`
> contain every command the user ran, every path they touched, and the full text of everything they typed to
> the agent. If you read them, declare it, and hold the same line the `Windows` note above sets: never log it,
> and disclose anything that leaves the machine. `modules/AgentFlow` is the worked example — it names a tool
> and one path segment in its speech bubble, and its self-test asserts that no command text and no full path
> can reach either the bubble or the diagnostic log.

### MinHostVersion

```csharp
MinHostVersion = "1.0.0",   // the floor every module starts from after the 1.0.0 rebase
```

Checked **before** `Init`, against the host's *product* version (not the frozen `AssemblyVersion`). Raise it
only when you call a member a newer host introduced, or when your module produces output that older hosts would
silently read differently without refusing it by name (see [`VERSIONING.md`](VERSIONING.md) section 3): a module
that demands a host newer than the one shipped is refused **forever**. Leaving it out means "runs anywhere". The Modules pane asks the same question
of the catalog's `minHostVersion` before it offers anything: on an older host your install card's button stays
grey, and an installed copy's row offers no Update and says the new version needs a newer app, so raising the
floor in an update leaves those users on the version they have.

**Use `1.0.0` unless you have a reason not to.** The 1.0.0 rebase flattened every floor, because a mandatory
clean install means no host older than that exists to refuse anything. The shipped modules that raised it since
each did so for a member they call, except Companion Studio 1.6.1 (for its output), and the module's own
comments say which, beside `MinHostVersion` or in its
changelog: AgentFlow `1.2.0`, Fortunes and Remembrance `1.4.0` (the settings primitives), AI Brain `1.5.0`
(`ICompanionStandDown`), Reminder `1.1.6` (`FullWidth`/`PinTop`); Remembrance and Reminder move to `1.6.0` with
`ITrayQuestions`; AgentBroker to `1.6.1` with `OptionsPane.NotifyInfoChanged` (recorded in
[`VERSIONING.md`](VERSIONING.md), not in the module); Fortunes to `1.7.0` with `ICatalogListing`; AI Brain and
Remembrance to `1.8.0` with `IHostCredentials` (and AI Brain's `SettingField.VisibleWhen`); Companion Studio to
`1.10.0` with `ICompanionPackPreview.SpawnPackPreview` and `CompanionTypeInfo.PackId`/`PackMember`, then to
`1.13.0` in 1.6.1 for its converter's output, and back to `1.10.0` once converted members declared
the `hex-literals` feature (see [`VERSIONING.md`](VERSIONING.md) section 3). This paragraph
used to say that only AI Brain had moved, to `1.1.0`, long after it stopped being true, which is how a list in a document
goes stale: read the modules, not this list, before you rely on it. A number copied out of an older doc or an
older module can be pre-rebase numbering (1.4.x, 1.9.x: the rebase folded every version up to 1.9.16 into 1.0.0),
and the same number now names a different host. It is wrong in both directions. Too high, and the module loads on a
newer host but is turned away by every host below that number that could have run it. Too low, and the gate lets
it load on a host that lacks the member it calls, so it fails at that first call instead of being refused with a
reason. Name the host that the member's comment in `PluginApi.cs` gives, or `1.0.0`. See
[`VERSIONING.md`](VERSIONING.md).

### Asking the user (host 1.6.0)

`ITrayQuestions` puts a question with two to four answers in a card by the clock, and tells you which one the user
picked, or that nobody answered. The host draws it -- never in a companion's bubble -- holds it while the user is
presenting, has a fullscreen window on the tray's monitor or is locked, and hides it from screen capture.

```csharp
var questions = host as ITrayQuestions;        // never null on 1.6.0+; declare MinHostVersion = "1.6.0"
TrayAnswer answer = await questions.AskAsync(Info.Id, new TrayQuestion
{
    Key = "mymodule.meeting-over",              // logged; [A-Za-z0-9._-]{1,64}; one pending per Key
    Text = "Your meeting looks over. Keep recording?",   // never logged; no times (the card shows the countdown)
    Choices = new[] { new TrayChoice("keep", "Keep recording"), new TrayChoice("stop", "Stop now") },
    TimeoutChoiceId = "stop",                   // what nobody answering means
    Timeout = TimeSpan.FromMinutes(2),          // counts while the card can be seen...
    RunsWhileHeld = true,                       // ...and while it is held, because stopping is safe unseen
}, withdrawToken);
if (answer.ChoiceId == "stop") StopAndSave();   // Chosen, TimedOut and Expired all carry a ChoiceId
```

- **The host applies nothing.** A timeout answers `TimedOut` (or `Expired` if the card was never on screen) with your
  `TimeoutChoiceId`, and you act on it, so your no-answer behaviour is yours to test.
- **The Task never faults.** `Withdrawn` when you cancel the token, `Cancelled` when the app closes (apply nothing; your
  `Shutdown` owns cleanup), `Refused` with a `Reason` when the question breaks a rule or a limit (4 pending per module,
  6 asks a minute). A withdraw can lose a race with a click, so handle `Chosen` after withdrawing too.
- **It resumes on the UI thread.** Continuations run asynchronously, never inside the host's own handlers.
- **Test with your own double**, a `RecordingHost` subclass that also implements `ITrayQuestions` (AI Brain's
  `StandDownHost` is the pattern), and validate what you ask against the rules above so a bad question fails your
  self-test rather than a user's screen. ModuleKit ships no double on purpose: changing it republishes every module.

### The catalog's refused entries (host 1.7.0)

`FetchCatalogItemsAsync` answers what the catalog offers; an entry that breaks one of the host's rules is left out of it.
`ICatalogListing` answers the same list from the same read, plus the refused entries of that kind, so a module can say
that an item is in the catalog and why it is not offered:

```csharp
var catalog = host as ICatalogListing;          // never null on 1.7.0+; declare MinHostVersion = "1.7.0"
CatalogListing listing = await catalog.FetchCatalogListingAsync(CatalogKinds.Pack);   // throws as FetchCatalogItemsAsync does
foreach (RefusedCatalogItem refused in listing.Refused)
    ShowNotOffered(refused.Id.Length > 0 ? refused.Id : "entry " + refused.Position, refused.Reason);   // yours: your words per reason
```

A refusal is an id that passed the host's safe-id rule (`""` when the id itself was the fault), a 1-based position and a
`CatalogRefusalReason`, never the catalog's own text: word each reason yourself, and read a value you do not know as
`Other`. Fortunes' "Check online for packs" is the shipped example. Test it with a `RecordingHost` subclass that also
implements `ICatalogListing`; ModuleKit ships none.

### The shared Claude Code sign-in (host 1.8.0)

`IHostCredentials` holds ONE `claude setup-token` token for every module the user allows, so a user running two modules
on Claude Code pastes it once. One fixed credential (`HostCredentialId.ClaudeCodeSignIn`), no free-form keys; Codex is
not offered, since its refresh tokens are single-use.

```csharp
var credentials = host as IHostCredentials;     // never null on 1.8.0+; declare MinHostVersion = "1.8.0"
HostCredentialReading r = credentials.ReadCredential(Info.Id, HostCredentialId.ClaudeCodeSignIn);
if (r.State == HostCredentialState.Saved) UseOnTheChildOnly(r.Value);   // never on this process, never in a log
HostCredentialCommit c = credentials.TrySaveCredential(Info.Id, HostCredentialId.ClaudeCodeSignIn, typed);
credentials.CredentialChanged += OnChanged;     // (id, revision); add it in Init, unsubscribe in Shutdown
```

- **It needs a grant, not just a flag.** Declare `ModulePermissions.ClaudeCodeSignIn`, and the user must allow your
  module: a yes to the update that adds the flag records it, the app asks once per start for a declaring module that has
  no answer yet (one the installer or a hand put in the modules folder), and the Modules pane's row offers **Allow
  sign-in** and **Revoke sign-in**. Without the flag every call is `Denied`; without the grant, `ConsentRequired`. A refusal reads,
  writes and moves nothing, and it is not `None`: say it, and do not fall back to a token of your own.
- **Not from `Init`.** The host publishes a module after its `Init` returns, and refuses one it has not published yet.
- **Revisions, not events.** Each reading carries the revision it describes and each commit returns the one it made.
  `CredentialChanged` is a hint raised in this process only (a second window of the app on the same data folder
  changes the store without it), so compare a fresh reading's revision before trusting anything learnt under an older
  one, and ignore an event for a revision you already hold, your own commit's among them. The event reaches your module
  only while the user allows it the sign-in, and only through a handler you added in `Init` (the host learns whose handler
  is whose there); one added later is never called.
- **Moving an old token in.** `ImportCredentialIfUnset` takes a token you kept before 1.8.0 only while the store has
  never been used or holds nothing usable, in one host transaction: after any save, import or remove it answers
  `NotImported`, and the old copy is yours to delete. Delete it only after the store answered. A Remove on a store never
  used answers `NothingToRemove` and leaves it open, so another module's old token can still move in.
- **`Saved` is not "works".** It means unsealed and shaped like a token. Keep your own check of the value, too.
- **Remove** takes the app's copy away for every allowed module. It does not revoke the token at Anthropic, and a module
  still on a version from before 1.8.0 keeps a token of its own until it is updated.
- AI Brain and Remembrance are the shipped adopters, through the shared runner (`shared/CodingAgentCli`). Test with a
  `RecordingHost` subclass that also implements `IHostCredentials` (their `SharedSignInHost`); ModuleKit ships none.

### Rules the host relies on

- **Never throw.** Throw in `Init` and you are skipped with a log line; throw in a tray click and you eat the
  click. Wrap handlers in `try/catch`.
- **Handlers run on the UI thread.** Keep them short. Marshal background work back yourself.
- **Clean up in `Shutdown`.** Timers, windows, hotkey registrations, preview companions. The load context is
  unloaded afterwards.
- **Modules load only at startup.** There is no hot-load; install, update and uninstall all restart the app.

---

## ModuleKit

Reference [`src/DesktopAICompanion.ModuleKit`](../src/DesktopAICompanion.ModuleKit) and stop writing these yourself:

| Type | Use it for |
|---|---|
| `AtomicFile.TryWriteAllText` | A write that survives a crash. Returns false rather than throwing. UTF-8, no BOM. |
| `CrossSessionLock` | Guarding a file against a second session/instance writing at the same time. |
| `JsonSettingsStore<T>` | Structured state a settings pane can't express (lists, nested objects, a schema version). |
| `ModulePaths` | Your data directory, from `IModuleStorage`. No temp fallback: a host that hands none gives `HasRoot == false` and a `Warning` to log, and every path member throws until a root exists. |
| `EmbeddedResources` | Reading a file you embedded (icon, seed data), matched on the trailing name. |
| `UnicodeTextProgress` | Advancing or clipping text without splitting a surrogate pair. |
| `SelfTestProbe` | The PASS/FAIL/RESULT report shape the gate parses. |
| `Testing.RecordingHost` + fakes | Driving your module in a self-test with no window, companion or network. |

`RecordingHost.PublishContext` raises `ContextChanged` synchronously, on the thread that called it. That matches the host
for a publish made on the UI thread, which the host raises inline before `PublishContext` returns. It does NOT match a
publish made from a worker thread: the host posts that raise to the UI thread, so the subscriber runs later and on the UI
thread, while the double runs it at once on the worker. A test of a subscriber that touches UI state, or of a publisher
that publishes off the UI thread, therefore sees an ordering and a thread the shipped host never gives it: marshal in the
test, or assert the thread you rely on yourself.

Two things go in your **data directory** (`ModulePaths`), never beside the exe: anything durable, because a
per-user install directory is read-only-ish and a module *update* replaces the install folder while
deliberately preserving the data directory.

Settings: use the host's `IModuleSettings` (`GetSettings`) for flat keys behind a pane — the host persists it
as cleartext JSON in your data folder. Hosts built after 2026-11-14 write it atomically (a temporary file, then a
replace) and keep a settings.json that does not parse as `settings.json.corrupt-<utc>`; older hosts used a plain write.
There is no cross-process lock, and two `GetSettings` handles are two dictionaries, so the last `Save` wins, except that a
handle whose load failed merges only the keys it Set over a file that reads healthy again by save time. It does NOT encrypt
`Secret` fields: that kind only controls how a value is displayed (write-only, "leave blank to keep it"), and the
store never sees the schema. Keep a key in DPAPI yourself, as AI Brain does (`IModuleSettings` in
`PluginApi.cs` says so); the Claude Code sign-in token is the one secret the host keeps for you, since host 1.8.0
(`IHostCredentials`, above). Reach for `JsonSettingsStore<T>` when the shape outgrows flat keys, and for
`ModuleKit.AtomicFile` when a torn write would matter.

---

## Contributing UI

You declare data; the host renders it. That is why a module needs no UI framework.

- **Tray items** — `AddTrayItems`. `Group`/`Order` place them; `Visible`/`DynamicText` are re-evaluated on
  every menu open; `IconPng` is raw PNG bytes (the ABI stays free of `System.Drawing`).
- **A settings pane** — `AddOptionsPane` with a `Schema` of `SettingField`s (`Bool`, `Int`, `Text`, `Enum`,
  `Secret`, `Info`, and since 1.1.6 `Radio` and `Header`), optional `PaneAction` buttons (the returned string is
  shown next to the button), optional `ListCard`s for checkable lists, and `Load`/`Save` delegates. Fields
  sharing a `Group` render as one titled card; cards flow into 368 DIP columns. The layout members below are all
  inert when unset, and a module that sets one raises `MinHostVersion` to the version beside it.

  | member | since | what it does |
  |---|---|---|
  | `EnabledWhen` | 1.1.6 | `"otherId=value"` (`\|` for several): greys the field while the named field's on-screen value is another. The value is still collected and saved |
  | `FullWidth`, `PinTop` | 1.1.6 | card-level, read from the group's first field: span every column; sort ahead of the unpinned cards |
  | `ReloadOnChange` + `OptionsPane.LoadPending` | 1.1.6 | a cascade: changing the field rebuilds the pane from the values on screen |
  | `CardEnabledWhen` | **1.4.0** | card-level, first field, `EnabledWhen`'s syntax: greys the whole card, every row and every `PaneAction` in it (the buttons refuse), and says why under the title: *Not used while “Brain runs on” is Claude Code CLI.* |
  | `Collapsible`, `StartCollapsed` | **1.4.0** | card-level, first field: the title becomes an expander with a count ("1 setting, 4 buttons"); `StartCollapsed` closes it on open. The card keeps the state it shows across every rebuild while the pane stays up. A card of buttons only carries the flag on a `Header` |
  | `SettingKind.FilePath`, `FolderPath` | **1.4.0** | the name in the box, the folder muted under it, the full path on hover, and a host-owned Browse (filtered by `FileExtensions`) whose choice is an unsaved edit. Stores the full path, exactly what `Text` stores; `EmptyHint` says what blank means |
  | `ListCard.MasterToggle` | **1.4.0** | an "All" row (`"All packs"`): tri-state, "N of M", and a click goes through each item's own box, so `SetChecked` and `DeferChanges` behave as for single ticks |
  | `PaneAction.EnabledWhen` | **1.7.0** | a button's own condition, in `EnabledWhen`'s syntax and read by the same parser: greys the action's row, its result line included, and the button refuses a click. For a button that serves one state of a card that is live; a card greyed whole still uses `CardEnabledWhen` |
  | `VisibleWhen` | **1.8.0** | `EnabledWhen`'s syntax, read by the same parser: HIDES the row, label and all, while unmet, where `EnabledWhen` greys it. For a row with nothing to say in the other states (AI Brain's "About Haiku" note). The value is still collected and saved, an edit made before it hid comes back with it, and a row may carry both |

  Rendering only, nothing to set (1.4.0): a field greyed by either `EnabledWhen` LOOKS greyed in the dark theme
  too, a list item's `Detail` is a muted column on the right, a grouped list's headers count "12 of 18", and an
  `EmptyHint` starting with ✓ or ✗ is coloured and boxed like an action result.
- **A window of your own** is possible but exceptional — Companion Studio does it because an authoring canvas isn't
  expressible as a schema. Set `UseWPF`/`UseWindowsForms` and own the window's lifetime.

---

## The self-test

Every module ships one. The host keeps **no compile-time reference** to any module, so it reaches yours by
reflection across the load-context boundary: a `public static bool SelfTest(out string detail)`.

```csharp
public static bool SelfTest(out string detail)
{
    var probe = new SelfTestProbe();
    var host = new RecordingHost();
    using (var storage = new TempModuleStorage("mything"))
    {
        host.UseStorage("mything", storage);
        var module = new MyThing();
        module.Init(host);
        probe.Check("contributes a tray item", host.TrayItems.Count == 1);
        host.RaiseCompanionPoked(new PokeInfo());
        probe.Check("reacts to a poke", host.SaidLines.Count == 1);
        module.Shutdown();
    }
    return probe.Finish(out detail);
}
```

Run it immediately — no host change needed:

```powershell
.\build\DesktopAICompanionPortable\bin\Release\x64\DesktopAICompanion.exe --module-selftest=mything
```

`--module-selftest=<id>` loads `modules\<id>` through the **real** loader (so a pass also proves the loader
accepts your module, the `MinHostVersion` gate lets it through and `Init` ran), checks your `ModuleInfo` is
catalog-ready, then finds your `SelfTest` by reflection and runs it. Having no `SelfTest` is a **failure**, not
a skip.

Then add your module id to `$Covered` in [`tests/Test-ModuleSelfTests.ps1`](../tests/Test-ModuleSelfTests.ps1),
the one data-only place: both the gate ([`tests/run-gate.ps1`](../tests/run-gate.ps1)) and CI
([`.github/workflows/build.yml`](../.github/workflows/build.yml)) run that script, it refuses a built module
that is in neither of its lists, and it grades your `SelfTest` on three rules (`RESULT=PASS`, at least one
`PASS:` line, no `SKIP:` line). The other two hand lists a new in-tree module must join are `$moduleProjects`
in `build.ps1` and `$RequiredModules` in `tests/Invoke-SelfTests.ps1`; `build.ps1` names all three when it
meets a module project it does not know. (Until 2026-09-30 four modules also had `--module-selftest=<id>`
rows in `Invoke-SelfTests.ps1`'s flag table, which ran them a second time; those rows are gone, so there is
nothing to add there.)

(The three modules that predate the SDK also have a bespoke `*ModuleSelfTest.cs` in the base, because each
asserts something specific about how it integrates with the host. Write one of those only if you need that;
the convention flag covers the ordinary case.)

**Never skip silently.** The gate fails on a `SKIP:` line on purpose: a self-test that skips reads exactly
like one that passed, and that has hidden a real bug here before.

---

## Publishing

`modules-dist/` is served straight off `raw.githubusercontent.com/.../master/`, so **merging to master IS the
publish** — no tag, no release, no upload. Existing users see it on their next catalog check.

One command:

```powershell
.\packaging\New-ModulePublish.ps1 -ModuleId mything -Name "My Thing" -Description "What it does." -Commit
```

It builds, zips into `modules-dist/mything.zip`, registers the entry in `modules-dist/modules.json` (reading
the version and permissions out of your source so they can't drift), commits, regenerates `catalog.json`, and
runs the freshness check. Then commit `catalog.json` and merge.

Two traps it exists to prevent, both of which have shipped bugs:

- **`catalog.json` hashes the COMMITTED git blob**, because that is what raw.githubusercontent serves. Zip →
  **commit** → catalog. Get that order wrong and the catalog advertises a hash nobody can download. The script
  refuses to continue while the zip is uncommitted.
- **`modules.json`'s version is what the in-app Update button compares against.** Lag your
  `ModuleInfo.Version` and the update is never offered; lead it and it is offered forever, surviving every
  install.

[`packaging/Test-ModulePublishFreshness.ps1`](../packaging/Test-ModulePublishFreshness.ps1) fails CI if a
module's source is newer than its published zip, or if the three versions disagree. Practically: **a PR that
touches `modules/<Id>/` needs a republish commit.**

---

## Gotchas

- **`GenerateDependencyFile` + `CopyLocalLockFileAssemblies`** are required the moment you reference anything
  (including ModuleKit): a library project otherwise leaves its dependencies out of the output and the load
  context can't resolve them.
- **Native NuGet assets** (onnxruntime) flatten *beside* your DLL rather than under `runtimes\win-x64\native`,
  which is why the loader also probes your module's own folder. Pin `RuntimeIdentifier=win-x64` with
  `SelfContained=false`.
- **`net10.0-windows` in-box:** `System.Text.Json`, DPAPI, `System.Drawing`, ConfigurationManager. Adding one
  as a `PackageReference` trips NU1510, which is an **error** here (warnings-as-errors).
- **WinRT pins your load context** so the module never unloads — tolerable only because uninstalling already
  forces a restart.
- **`AppendTargetFrameworkToOutputPath=false`**, or your DLL lands in a TFM subfolder the loader never looks in.
- **A loaded DLL cannot be deleted by the process that loaded it.** That is why uninstall and update are
  deferred to the next launch. Don't fight it.
- **Don't declare an event you never raise.** Two ABI events were removed at the freeze for exactly that: a
  silent event in a shipped contract is a trap.

---

## Where things live

| | |
|---|---|
| The contract | `src/DesktopAICompanion.Contracts/PluginApi.cs` |
| ModuleKit | `src/DesktopAICompanion.ModuleKit/` |
| The loader | `src/dotNet/Plugins/ModuleHost.cs` |
| The host bridge (real `IHost`) | `src/dotNet/Plugins/CompanionHost.cs` |
| Existing modules | `modules/<Name>/`, one folder each; `modules-dist/modules.json` lists the ones that ship (`modules/TestModule` is a test fixture and does not) |
| Module self-tests | your module's own `SelfTest` ([The self-test](#the-self-test)), run by `--module-selftest=<id>` (`src/dotNet/Plugins/ModuleConventionSelfTest.cs`) and graded by `tests/Test-ModuleSelfTests.ps1`; `src/dotNet/Plugins/*ModuleSelfTest.cs` holds only the three pre-SDK modules' bespoke host checks |
| Template | `templates/desktop-ai-companion-module/` (its project file is `SampleModule.templateproj`; the folder's README says why) |
| Packaging | `packaging/New-ModulePublish.ps1` |
| The gate | `tests/run-gate.ps1` |

Third-party modules (signing, consent, a marketplace, building outside this repo) are a planned later phase:
see [`module-ecosystem-roadmap.md`](module-ecosystem-roadmap.md).
