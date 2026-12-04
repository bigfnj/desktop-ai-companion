# Development history from v1.0.0 on

The completed-work record for **Desktop AI Companion** from v1.0.0 onward, extracted from
`BACKLOG.md` so that file can hold **only open work**. Nothing in here needs doing:
[`../BACKLOG.md`](../BACKLOG.md) is the backlog, [`BLOCKED.md`](BLOCKED.md) holds what cannot be
actioned yet, [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md) holds what is closed by decision and exists
to be consulted, and [`HISTORY-pre-1.0.0.md`](HISTORY-pre-1.0.0.md) is this same archive for the
repository that preceded v1.0.0.

Kept in full rather than summarised, for one reason: most of these entries record **what an estimate
got wrong**, which is the half a commit message never carries. The Shimeji phase log keeps every
original estimate beside its correction — "Left below as written, with a note on each, because what
the estimates got wrong is the useful part" — and the `activeIE` headline of 335 lost actions is
preserved next to the survey showing it never meant what it appeared to mean.

**Read every entry as of its own date.** Version numbers, and the words "current", "next" and "still
open", describe the state when the entry was written. The product was rebased to 1.0.0 in a fresh
repository on 2026-09-04, so any `1.4.x`, `1.8.x` or `1.9.x` number below is pre-rebase numbering.
Where an entry says "above", "below" or "in this file" it means `BACKLOG.md` as it stood before this
split; anything it names as still open now lives in [`../BACKLOG.md`](../BACKLOG.md) or
[`BLOCKED.md`](BLOCKED.md), and anything it names as closed BY DECISION rather than by work is in
[`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

Ordered oldest first, by the earliest date each block covers. Entries inside a block keep their
original order, which is usually newest first.

| | |
|---|---|
| Covers | 2026-07-27 to 2026-09-30 |
| Ends at | the 2026-09-29 full audit's fix campaign, recorded below the v1.2.6 release; its module versions publish with the next host release |

---

## Status (2026-07-27)

- ✅ **Phase 1** — speech bubble (`FormSpeech`) shipped.
- ✅ **Phase 2** — Ollama brain (`dotNet/Ai/`): capture → OCR/vision → `/api/chat` → `{text,emotion}`.
- ✅ **Phase 3** — triggers: global hotkey (`Ctrl+Alt+P`), idle-commentary loop + gate.
- ✅ **2.8** — emotion → animation mapping (`FormCompanion.TryPlayAnimation` + `StartUp.EmoteAll`).
- ✅ **3.6** — "thinking" animation cue while the model responds.
- ✅ **Phase 4** — AI settings tab in the tray Options dialog (`src/Portable/FormOptions.cs`), applied live via `StartUp.ReloadAiSettings()`.
- ✅ Launch warmup + Ollama server auto-start.
- ✅ **Phase-1 Speech tab** ported into the compiled `src/Portable/FormOptions.cs` (`3c3393e`) + AI-aware greeting.
- ✅ **Phase 5** — context & memory (active-window + screen-zone, time-of-day, persona, rolling `chat-history.json`).
- ✅ **Phase 6** — vision path tested + fixed (routed hotkey-only, 896px image, timeout 120, sane defaults). *[Read as of its date. "Hotkey-only" was the rule for the module's own idle loop; aibrain 1.2.3 (2026-08-27) deleted that loop and left the host's random drop, which has passed `allowVision: true` since the 1.0.0 snapshot, as the only unprompted schedule. The owner ruled on 2026-09-29 that vision, when enabled, applies to every remark, drops included: BUG-010 / F066 in `ISSUES-post-1.0.0.md`, the decision at the top of the campaign section in `DESIGN-REGISTER.md`, and `OnDrop` at `modules/AiBrain/AiBrainModule.cs:1248`.]*
- ✅ **MIT license** for the fork's additions + **Phase 7.1 per-user WiX MSI** installer (`installer/`).

---

## Feature ideas 1 to 15 — closed (queued from 2026-07-29)

The numbering is load-bearing: `handoff.md` and the pre-1.0.0 history cite these as "BACKLOG #4",
"#7", "#12", "#13", "#14" and "#15". Items **16, 17 and 18 are still open** and live in
[`IDEAS.md`](IDEAS.md), with their original numbers. They were moved out of `../BACKLOG.md` on
2026-09-17, which keeps the heading as a forwarding stub: an unscoped product idea is not
actionable engineering work, and mixing the two is what let that file reach 3,169 lines.

1. ✅ **DONE (2026-08) — Fortunes-selection UX.** The flat source list is now a grouped `TreeView`
   (collection → sources, tri-state) with a filter box and a live "N of M sources · L lines" total; the
   fortune-packs section is a matching grouped download tree.
2. **AI-voice bundle** (one cohesive change — all touch `AiSettings` + `AiBrain.BuildSystemPrompt` + the AI tab):
   - **Personality presets** (~9 + Custom): a dropdown that writes a canned string into
     `AiSettings.Personality` (already injected into the system prompt in `AiBrain.BuildSystemPrompt`).
   - **Speech patterns** (pirate / l33t / rhyme / puns…): a *separate* "Speaking style" line appended to
     the system prompt (a structural constraint vs. personality = tone). Dropdown + Custom.
   - **Model-capability validation**: for Ollama, query `/api/show` capabilities to filter the Vision
     dropdown + assert on Test-connection; for generic `/v1` (no metadata) fall back to a name heuristic +
     a probe on Test. Never hard-block (let power users override).
3. **UI modernization** (Options looks dated). **Tier 1 SHIPPED + polished (2026-08)** — system-following
   dark title bar + fully dark controls (`WindowTheme.cs` + `DarkNumericUpDown` + `DarkTabControl`) on
   Options/About/Help, and the **Companions → Get more companions** gallery is now a 4-across grid of preview tiles
   (bundled icons, `CompanionThumbnails`) with aligned local-companion cards. Tier 2: Krypton Toolkit. Tier 3
   (superseded) — Options/About/Help are now native **WPF** windows (`src\Portable\Wpf\`), so the old
   WebView2/`FormOptions` HTML-settings-page idea is moot.
4. **Shimeji → animations.xml converter** — **SHIPPED; 31 converted companions are in `Companions/` and on the
   catalog (as of 2026-09-01).** The line below is the 2026-08-21 status and is kept for the research it
   records, not as a current statement. Since then: conversion, sprite compositing, the jump arc, the wall/
   ceiling regions, the surface-reach budget, the role-split rest dwell, five numeric migrations (reweight /
   rejump / reclimb / restdwell / restsplit) and a gate check that FAILS when a converted companion strands an
   animation. **Original 2026-08-21 status:** harness + research landed, no conversion yet. Unlocks the huge Shimeji skin library. Best-effort, offline-first (convert → hand-check
   → commit to our `Companions/` mirror); ship the *converter*, not copies (IP). Built as a console tool under
   `tools/ShimejiConvert`, **not** a module: the stated workflow is a dev workflow, and a CLI iterates far
   faster than a tray app. The engine is separable, so a module could wrap it later unchanged.
   - **Shipped this pass:** `ShimejiConvert verify <PetsDir>`, which grades companions with the app's REAL rules
     by recompiling `CompanionXmlValidator.cs` (source-included, the same trick `tests/DesktopAICompanion.CoreTests` uses)
     rather than reimplementing them where they could drift. Current result on the shipped corpus:
     **22/22 valid, 22/22 survive a DTO round-trip, 7 with unreachable animations** (all seven are sheep
     recolours sharing two dead animations). That proves the *output* half before a single Shimeji file is
     parsed — the 22 companions in `Companions/` are a free correctness corpus.
   - **`PetGraph`** adds the reachability pass the validator genuinely lacks (`CompanionXmlValidator` proves
     referential integrity, never reachability). **Terminal animations are NOT defects** — `grimoire/03`
     §6's respawn rule makes a dead end intentional; only *unreachable* animations matter.
   - **Mapping research is written up in `tools/ShimejiConvert/MAPPING.md`**, which also records what was
     already documented in `grimoire/03` (the four magic names §7, the `only` semantics and respawn rule
     §6) versus what this pass added, so the next session does not re-derive it.
   - **Two traps worth knowing before touching the parser.** Shimeji's own `conf/Mascot.xsd` restricts
     `Type` to six values while its shipped `conf/actions.xml` uses nine (`Sequence` 64×, `Floor` 18×,
     `Stay`, `Animate`, `Wall`, `Ceiling`…) — validating input against the vendor schema rejects the
     vendor's own reference skin, so the parser must be tolerant. And `Type="Embedded"` names a Java class
     (`com.group_finity.mascot.action.*`: `Breed`, `Dragged`, `Fall`, `Jump`, `ThrowIE`…), which is code and
     simply does not convert — those go in the residue report, never into a plausible-looking attribute.
   - **Next slice (deterministic, no model needed):** parse `actions.xml`/`behaviors.xml`, composite the
     per-pose PNGs into one sheet within the 4 MiB base64 budget (shipped sheep sit at 1.11 MiB;
     KuroShimeji's 46 sprites are 480 KiB on disk), flatten the action tree into `<next>` edges, emit the
     four magic names (synthesising `kill`/`sync`), and print the residue. An LLM repair loop over the
     residue is optional sugar — `ValidateXml` is the oracle that makes it safe, but the 80% is table-driven
     and a model would be slower and less reviewable.
5. ✅ **DONE (2026-08) — Secure online companion + pack downloads, plus offline bundling.** Shipped a
   runtime-fetched, HTTPS-trusted `catalog.json` (per-asset SHA-256; `SecureDownload.TryValidateBranchRawGitHubUrl`;
   `src/dotNet/RemoteCatalog.cs` loader; `packaging/New-ContentCatalog.ps1` generator that hashes the committed
   git blob so hashes match what raw serves). The Options **Companions** tab is now a live gallery — built-in +
   bundled + downloaded companions, each validated via `CompanionXmlValidator` and installed to `<DataRoot>\companions`; the
   **Fortunes** packs section gained "Check online for new packs" (verify → import to CustomDir). New content
   pushed to the repo + a regenerated catalog appears live, no rebuild. Also shipped **offline bundling**: the
   portable ZIP carries all 22 companions + 12 fortune packs beside the exe (`AppPaths.Bundled*Directory`; deterministic
   ZIP `-ContentDirectories`; shared `packaging/Stage-BundledContent.ps1`), while the MSI stays lean and pulls
   on demand. Verified end-to-end including a live GitHub fetch (all 34 assets hash-match raw; app
   `--online-selftest` PASS). Diagnostics: `--catalog-selftest`, `--catalog-parse-file=<path>`, `--online-selftest`.
6. ✅ **DONE (2026-08) — Granular per-source fortune packs (grouped tree).** The 12 monolithic packs
   were split by their column-1 source tag into **152 per-source packs** (`packs/<source>.txt`), grouped
   by a new embedded `packs/collections.json` (12 named collections, since regrouped to 7). Content is byte-identical to the
   originals (50,860 lines) and all 152 display names are curated. The embedded pack catalog was fully
   retired (`packs.json`, `TrustedPackCatalog`, and the per-pack rights gate) in favor of the runtime
   `catalog.json`; the Fortunes tab gained a grouped tri-state **download tree** (mirror of the Sources
   tree) so a user can expand a collection and check individual shows/authors, with per-file SHA-256
   verification on download.
7. ✅ **DONE (2026-08-05) — Multiple _different_ companions on screen at once** (phases ①+② + tray). A
   `CompanionTypeRegistry` (`src/dotNet/CompanionTypeRegistry.cs`) holds each loaded type's `(Xml, Animations)`
   with a reference count, disposed when its last companion closes; `StartUp` keeps the active/default type
   as before and spawns extra types via `AddSheep(string id)` (loaded on demand through the new shared
   `CompanionCatalog`). The on-screen mix persists in settings **schema v2** (`companions: [{id,count}]`, migrated
   from the single count) and is restored on launch; the tray gained **Add a companion ▸** / **Remove a companion ▸**
   submenus. Verified live (a seeded 2 + 2 mix restores 4 companions incl. an extra type) + a `CompanionTypeRegistry`
   self-test (CI) + 3 CoreTests groups (migration/validation/merge). Original notes below.

   **Multiple _different_ companions on screen at once** (queued 2026-08-04) — e.g. Pearl **and** Rick together,
   not just N copies of one companion. Today every instance shares one global animation set
   (`StartUp.animations`/`xml`); "Use this companion" swaps that set and reloads all sheep, and the active companion is
   persisted as a single `animations.xml` blob (`LocalData.GetXml`). **Key enabler:** `FormCompanion` already
   takes its `Animations`/`Xml` _per instance_ (`new FormCompanion(animations, xml)`) and children inherit their
   parent's set, so rendering, physics, window-climbing, child-spawning, fortunes, the AI brain, speech
   bubbles, and fullscreen handling are all companion-type-agnostic already. This is wiring, not a rewrite. Work:
   (a) a small **registry of loaded companion types** (each its own `Animations`+`Xml`, lazy-loaded, disposed when
   its last instance closes) replacing the single global pair; (b) an **"add alongside"** spawn path that
   leaves existing companions untouched (`AddSheep` already takes the set as a parameter); (c) **UI** — an
   "＋ Add" button beside "Use this companion" (Use = replace all, Add = add one), optionally an on-screen roster
   ("Pearl ×1, Rick ×2"); (d) **persistence** — save a _list_ of companion ids + counts instead of one XML, with a
   migration from the single-companion format; (e) decide **tray / auto-start** semantics ("Add new sheep" and the
   auto-start-N-companions setting both assume one type). Cost: each type loads its own sprite sheet (a few MB) —
   trivial for 2–3 types. **Phased plan:** ① runtime-only "Add" (the mix resets to one companion on restart) to
   prove the engine handles it — small, low risk; ② persist the mix across restarts (list format +
   migration); ③ polish — per-type add/remove, roster, counts. Relates to historical **7.4** (which framed
   multi-companion as per-companion AI personalities — a natural follow-on once types can coexist).
8. ✅ **DONE (2026-08-05) — Responsive local companion grid + Options default width.** The "your companions" list now
   flows into fixed-width cards, **2 columns by default, scaling to 3–4** as the window widens
   (`ApplyLocalPetColumns` in `src/Portable/FormOptions.cs`), and the Options window sizes itself so the
   widest tab (Companions) shows its default 2-column layout with **no horizontal scrollbar**
   (`FitLocalGridToTwoColumns`, measured at runtime). Original notes below.

   **Two-column local companion list** (queued 2026-08-04) — the top "your companions" list in **Options → Companions** is a
   single vertical column (`BuildPetGallery` adds each `BuildPetCard` straight into the TopDown
   `flowLayoutPanel1`), so with several companions downloaded it gets tall and scrolly. Show it as **2 columns**
   once there are enough companions. The "Get more companions" catalog grid already wraps multi-column via a
   `LeftToRight` + `WrapContents` panel, so reuse that pattern for the local cards. Watch: keep the
   "Use this companion" / "✓ Active" buttons aligned inside the narrower cards, and decide whether the built-in
   default spans full width or joins the grid.
9. ✅ **DONE (2026-08-12) — Fortunes tab clarity** (PR #72). Rescoped the same day it was built: the
   original entry was written against the old WinForms tab and asked for a "complete overhaul", but PRs
   #69/#70 had already delivered most of it (grouped collapsible collections + filter, browse → tick →
   download, curated names for all 152 packs, an import path for your own files). What actually shipped
   was the three specific remaining items, plus two things found while building:
   - **(a) Live pool count.** `SettingKind.Info` joined the ABI as a display-only field, backing an
     "N fortunes from M packs" line that turns into a warning at zero. Content + source filters are hard
     constraints by design, so an impossible combination used to stop the companion talking with nothing on
     screen explaining why (a live box was found sitting on `spicyOnly=true`, exactly the setting that
     does it).
   - **(b) One ordered Content level** — Clean / Clean + edgy / Everything / Spicy only — replacing
     `SpicyFortunes` + `SpicyTier` + `SpicyOnly` (16 combinations, several contradictory). The old names
     lied: "Edgy + NSFW" admitted general + edgy + nsfw, i.e. everything, and "True NSFW only" kept tame
     lines while dropping the edgy tier. **Filter profanity** stayed separate, being a word filter rather
     than a tier. Migration is a pure function (`FortunesModule.MigrateContentLevel`) so all five readings
     are asserted in `--fortunes-engine-selftest` rather than checked by hand.
   - **(c) "Show me 5 examples"** prints five lines the current selection would actually produce.
   - **Group-level toggles** on collapsible list-card headers. Switching off a section (19 NSFW packs) was
     19 clicks. The header checkbox drives the child checkboxes through their own toggles, so the card's
     `SetChecked` still fires per changed item and the module persists identically — covered by new
     `--wpf-options-selftest` assertions (tri-state, per-item `SetChecked`, other groups untouched).
   - **Pack ceiling 128 → 512.** 152 packs ship; the old cap silently dropped 24 of them, which is why a
     search for "Simpsons" came back empty.
10. ❌ **REMOVED (2026-08-13) — "About" tab showing the README.** Dropped per the user. Superseded anyway:
    About + Help are now themed WPF windows (`AboutWindow`/`HelpWindow`, PR #51), so a README-rendering
    Options tab is moot.
11. ✅ **DONE (2026-08-05) — Version stamp in the Options window (bottom-left).** A muted
    `v<Application.ProductVersion>` label anchored bottom-left in `FormOptions` (`BuildVersionStamp`),
    sourced from `ProductVersion.props` at build time. Original notes below.

    **Version stamp in the Options window (bottom-left)** (queued 2026-08-04) — show the running build's
    version (`Application.ProductVersion`, sourced from `ProductVersion.props`) in the bottom-left corner of
    Options so "which version am I running?" is answerable at a glance. **Directly prevents the stale-build
    confusion that cost real time this session** (the box was on v1.0.1 while fixes shipped in v1.0.2+).
    Cheap — one `Label`; pairs naturally with the About tab (#10).
12. ✅ **DONE (2026-08-11) — "Triumph" insult-comic personality.** Added a **"Triumph"** preset to
    `AiBrainModule.PersonalityPresets` (modeled on Triumph the Insult Comic Dog: mock-compliment then savage
    put-down of whatever's on screen + the user, with the "for me to POOP on!" catchphrase). It's a
    *personality* (tone), so it stacks with the existing *speech* styles — notably **Triumph + "Samuel"
    speech = a relentlessly profane roast**, exactly the requested combination. Opt-in (default persona
    unchanged); the system prompt already backs it ("commit fully… never merely polite"). One-line data add,
    gated green.
    - ✅ **DONE (2026-08-11) — "Jeff Ross" personality + strengthened the "Samuel" speech instruction.** User
      reported Samuel wasn't swearing enough even on an uncensored model (`dolphin3:latest`, already configured
      locally). Root cause wasn't a code filter — `SanitizeResponseText` only strips control chars/length, no
      lexical filtering anywhere in the AI-remark path (`NoProfanity` is a *fortunes*-corpus filter, unrelated).
      It was that `Personas.cs`'s Samuel instruction was an abstract style adjective ("swear hard with real,
      unfiltered profanity") — small local models under-follow abstract style asks, especially while also
      juggling the 15-word cap, in-character constraint, and strict JSON output in the same system prompt.
      Fixed by making it a concrete, checkable requirement: "work at least one real, strong curse word... into
      every single remark. A remark with zero profanity in it has failed." Also added a **"Jeff Ross"** preset
      to `PersonalityPresets` (the Roastmaster General: filthy, below-the-belt roast jokes mixing affection with
      savage personal put-downs, funny first/mean second), paired the same way Triumph pairs with Samuel speech.
      `--aibrain-selftest` still 93/93 (no assertion pins the exact wording). **⚠ Still needs a live smoke test**
      with dolphin3 to confirm the concrete-requirement phrasing actually lands more profanity than the old
      abstract phrasing did — not yet observed running.
    - **Correction (2026-08-11): the "gate hygiene bug" noted earlier this session was a false alarm, not a
      product bug.** I'd run `--wpf-options`/`--module-host`/`--hardening`/`--security`/`--fortunes` — every one
      missing the required `-selftest` suffix (`Program.cs` only recognizes `--wpf-options-selftest`,
      `--module-host-selftest`, `--hardening-selftest`, `--security-selftest`, `--fortunes-selftest`). An
      unrecognized flag falls straight through to normal app startup: the first bad call grabbed the app's free
      second-instance slot and launched a real second companion instance (the "orphaned process"); every call after
      that just hit the built-in "Application is already running! Only 2 instances are allowed." MessageBox and
      returned — none of the five self-test suites actually ran. Re-ran with the correct flag names: all five
      pass clean, exit 0, no dialogs, no lingering process. **No fix needed; the flags work correctly as-is.**
    - ✅ **DONE (2026-08-11) — raised the remark length cap: 1-2 sentences, ~20 words each (40 max), room for
      a roast's setup + knockdown.** The old cap ("under 15 words," one sentence) sat at the bottom of English
      readability's 15-20-word "sweet spot" (per readability research: 14 words ≈ 90% comprehension; 15-20 is
      the general-purpose recommended range; NIH plain-language guidance caps at 20) and left too little room
      for a full sentence, let alone a curse word + a specific on-screen detail + in-character voice all at
      once — a likely contributor to Samuel under-swearing (word-budget competition, see the entry above).
      `AiBrain.BuildSystemPrompt` (`AiBrain.cs:99`) now reads: "Keep it to one or two sentences, about 20 words
      each (40 words at most) — for a roast or insult-comic personality, a short setup followed by the
      knockdown lands well; otherwise one sentence is often enough." Verified no downstream truncation risk:
      the speech bubble (`FormSpeech.cs`) measures + auto-sizes on the actual text (no fixed height cap), and
      `MaximumResponseCharacters` (512) comfortably exceeds a 40-word remark (~250 chars). All 6 gates green
      (this time with the CORRECT `-selftest` flag names).
    - ✅ **DONE (2026-08-11) — "Samuel" speech pattern re-targeted at Jules Winnfield specifically.** User's
      live smoke test (Jeff Ross + Samuel speech) roasted hard but still leaned light on profanity; asked to
      push it further WITHOUT making profanity mandatory again (a walk-back from the "hard requirement" wording
      two entries up), and floated switching the reference from generic "Samuel L. Jackson" to his specific
      Pulp Fiction character, Jules Winnfield. Agreed — a specific, heavily-documented character is a much
      sharper style-transfer target for an LLM than a vague "sassy and swears" actor descriptor, and Jules's
      actual delivery (curses landing as rhetorical emphasis inside a half-sermon, half-threat cadence, not
      uniform density) is exactly the "lean hard, not mandatory" shape asked for. `Personas.SpeechPatterns`'s
      `Id = "samuel"` entry **kept its Id unchanged** (so this box's already-saved `SpeechPattern: "samuel"`
      keeps resolving with zero migration) but its `Name` → **"Jules Winnfield"** and `Instruction` rewritten:
      profanity framed as "your default reflex, not a checkbox to tick," reach for it whenever it lands harder
      than a clean word (most of the time, with this voice), but it doesn't have to land in literally every
      remark. Confirmed no code/self-test pins the old "Samuel" display string. `--aibrain-selftest` still
      93/93. Dev install refreshed. **⚠ Not yet observed live** — same open gap as the two entries above,
      reasoned + gated offline only; this is the one to actually eyeball next.
    - ✅ **DONE (2026-08-11) — merged Personality + Speech style into one curated "Disposition" dropdown**
      (schema v2→v3). User's insight: the two axes stacking freely let incoherent pairings through (e.g. "Shy
      and sweet" + "Jules Winnfield"), and a single well-known character per entry is a sharper style-transfer
      target than an abstract adjective blurb (already proven true by the Jules Winnfield rename above) — so
      curate ONE list where tone + delivery are baked into a single instruction per entry, never mixed
      incoherently. User supplied an initial 24-character list; researched several via web search to verify
      accuracy (Brittany Broski's actual mechanism is tangential rambling, not "sassy" — removed her; Jeff
      Dunham's Walter, Anthony Jeselnik's cold arrogant one-liners vs. Jeff Ross's warm roasts, DC's Etrigan's
      menacing rhyme confirmed via Ollama-docs-style source verification, not guessed). Iterated with the user
      to drop Triumph (redundant with Jeff Ross/Jules Winnfield) and Shakespeare/Monty Python (neither cleared
      the "is this actually funny/distinct" bar), and to add 4 more "VERY CLEAR" archetypes at the same bar as
      Beavis & Butthead: **The Dude**, **Drill Sergeant**, **Foghorn Leghorn** (verified his actual "I say, I
      say"/"boy" tics via search), and **A Proper Butler**. Final roster: **26 dispositions**
      (`modules/AiBrain/engine/Dispositions.cs`, new file, replaces the old `Personas.cs` — the dead
      `Presets`/`Preset` struct, confirmed zero references, was deleted rather than carried forward). Kept 7
      ids identical to the old speech-pattern ids they absorbed (samuel/pirate/leet/rhyme/pun/yoda/valley) so
      those specific migrate cleanly; the other 19 are fresh slugs. Default is **Ted Lasso** (closest in spirit
      to the old default blurb). `AiSettings.Disposition` (single field) replaces `Personality` (free-text
      blurb) + `SpeechPattern` (id) entirely — `MigrateDispositionFromV2` reads the retired `SpeechPattern` key
      out of `ExtensionData` (STJ routes an unmatched JSON key there once the field is gone from the class),
      carries it over verbatim when it names one of the 7 absorbed ids, else falls back to the default (the
      free-text Personality blurb can't be reliably reversed onto a curated id, so it's discarded, not
      consulted). `AiBrainModule`'s two pane fields ("personality"+"speechStyle") collapsed into one
      "disposition" Enum field; `AiBrain.BuildSystemPrompt` now emits one "Disposition:" clause instead of
      stacking "Your personality:"+"Speech style:". **Real tradeoff worth remembering: merging removes the
      ability to STACK a tone preset with a speech style** (e.g. the old "Triumph personality + Samuel speech"
      combo) — every disposition instruction had to become self-sufficient (Jeff Ross's now bakes in its own
      profanity-forward delivery directly, no longer leaning on a separately-selected Jules Winnfield speech).
      Migrated THIS box live: old doc had `Personality:"sassy, brash..."` + `SpeechPattern:"samuel"` → landed
      on `Disposition:"samuel"` (Jules Winnfield) post-migration, confirmed by reading the actual file after a
      refresh — Jeff Ross is no longer active and needs re-picking from the new dropdown if wanted (its own
      instruction now carries the profanity itself, no pairing needed). `--aibrain-selftest` 93→96 (+3: catalog
      knows/rejects an id + instruction non-empty, replacing the old persona/speech-pattern trio; +2 new
      migration assertions: a carried-over id migrates cleanly, a retired id — e.g. old "uwu"/"shakespeare" —
      falls back to default). All 6 gates green. **⚠ Not yet observed live** — same open gap as everything
      else in this AI-voice stream; the whole merged pane + the new dispositions (Drill Sergeant,
      Foghorn Leghorn, The Dude, Butler) are **smoke-tested live and working — user-confirmed 2026-08-13.**
    - ✅ **DONE (2026-08-11, post-v1.2.1) — removed the chat-memory feature entirely** (PR #65). User: "this
      caused issues, remove it," referring to `MemoryEnabled` ("Remember recent remarks") — the SAME setting
      whose self-reinforcing replay (feeding the model its own last remark back into its own prompt) caused
      the repetition-loop bug worked around earlier this project by turning it off (dolphin3 + memory OFF),
      never actually fixed. Rather than re-litigate that fix, removed the feature outright: deleted
      `ChatHistory.cs` (945 lines) + every setting/pane/self-test touchpoint; `AiSettings.MemoryEnabled` is
      gone (no migration needed — a stale key on an old doc is inert). Follow-up user catch: with the feature
      gone, the "Clear chat history" pane action had nothing left to clear — removed that too. Two self-tests
      had used `MemoryEnabled`/`ChatHistory` purely as convenient test fixtures (not testing memory itself);
      swapped to `UseVision` for the stale-writer-merge test and dropped the now-undefined `partitionA` clause
      from the credential-scope test (its still-valid plaintext-key assertions kept, renamed). Net -1,110
      lines. All 6 gates green.
    - ✅ **DONE (2026-08-11, post-v1.2.1) — the companion no longer forces the user's name into every remark**
      (PR #64). User: "I dont mind that it says my name but are you forcing it for every dialogue? ... just
      when it makes sense." `AiBrain.BuildSystemPrompt` literally said "Always address them as &lt;name&gt;" —
      a hard per-remark requirement. Softened to "use their name only when it actually fits the remark, not
      in every single one," keeping the existing guard against inventing a name or reading one off the screen
      (window titles/paths were previously mistaken for the user's name — that protection is untouched).
    - ✅ **DONE (2026-08-11, post-v1.2.1) — fixed two missing tray-menu icons** (PR #66). User screenshot
      showed "Add a companion", "Remove a companion", "Test Speech", "Disable AI", and "Ask about my screen" all missing
      icons next to Options/About/Close, which had them. Turned out to be two different things: **"Remove a
      companion" and "Test Speech" simply never had an `.Image` assignment** in `ContextMenus.cs` (confirmed via
      code read, then confirmed with the user that "Add a companion" DOES show its icon — only these two were
      genuinely blank) — fixed by reusing the same app icon "Add a companion" defaults to (`Resources.icon`) for
      Remove, and the companion glyph (`Resources.esheep`) for Test Speech. **"Disable AI" and "Ask about my
      screen" can't show an icon at all — not a bug, a real ABI gap:** they're module-contributed via
      `DesktopAICompanion.Contracts.TrayItem` (`PluginApi.cs:73`), which has **no icon property whatsoever**. Fixing
      that means extending the plugin ABI (every module gets the capability, not just AiBrain) + picking real
      icon assets for AiBrain's tray items — queued as #15 below, not built.
    - ✅ **DONE (2026-08-11, post-v1.2.1) — #15 built same-day: every tray item now has its OWN distinct
      icon** (PR #67). User: "I dont want the 'same' icon repeated" — drew two new purpose-made icons (red
      prohibition sign for Remove a companion, speech bubble for Test Speech) instead of reusing Add-a-companion's/the
      companion glyph. For the module-contributed pair, actually built what #15 above queued: extended
      `TrayItem` (`PluginApi.cs`) with `byte[] IconPng` — raw PNG bytes, not a concrete image type, so the
      ABI stays framework-agnostic (no `System.Drawing`) per its own stated design goal — decoded host-side
      in `ContextMenus.BuildModuleMenuItem`. AiBrain ships a red X + tiny monitor as plain embedded resources
      (same pattern as Fortunes' `welcome.json`). **Real GDI+ gotcha hit and fixed:** decoding straight from
      a `MemoryStream` and disposing it immediately can throw "A generic error occurred in GDI+" later,
      since GDI+ can lazily reference the source stream — fixed by cloning into an independent `Bitmap`
      before the stream disposes. Also disposes the decoded module-icon Bitmap on every tray-menu rebuild
      (it rebuilds on each open) so repeat opens don't leak. Confirmed the icons actually embed
      (`GetManifestResourceNames()` on the built DLL) and confirmed live in the running dev install —
      user: "its perfect!"
    *(Original idea below.)* The AI-voice
    work this session shipped a **Personality** dropdown (12 canned presets incl. a profane **"Samuel"** =
    Samuel L. Jackson persona) and firm **Speech-style** patterns — both fed to `AiBrain.BuildSystemPrompt`
    (personality = tone, speech = delivery), so they **stack into emergent characters**. **Idea:** add
    insult-comic dispositions, starting with a **"Triumph"** personality modeled on *Triumph the Insult Comic
    Dog* — every remark a setup for a put-down ("…for me to poop on!"), roasting whatever's on screen and the
    user. Because personality and speech combine, e.g. **Triumph personality + "Samuel" speech = a relentlessly
    profane insult act that only roasts you.** Scope: one or two roast-oriented personality blurbs (and maybe a
    dedicated "insult everything" speech instruction); keep it opt-in (default persona stays friendly); note a
    small local model tends to soften the roast (per the dolphin-mistral-7B → dolphin3-8B testing this session).
    Build sites: `modules/AiBrain/AiBrainModule.cs` (`PersonalityPresets`) + `modules/AiBrain/engine/Personas.cs`
    (`SpeechPatterns`). Validates the persona blurb + speech-instruction prompt design.

13. ✅ **DONE (2026-08-11) — AI provider redesign: Local + Cloud coexist, cloud-primary with local fallback**
    (PRs #55/#56). `AiSettings` schema v1→v2: `Provider` is now the cloud selector `{""|openai|openrouter|
    custom}` and the local slot is the fixed `Endpoint`/`TextModel`/`VisionModel` (Ollama); new
    `CloudTextModel`/`CloudVisionModel`/`UseLocalFallback`. One-time migration preserves an old cloud user's
    scoped DPAPI key (scope hash unchanged). The AI Brain pane split into **Local provider** / **Local server
    (Ollama)** / **Cloud provider** (dropdown + endpoint + key + cloud models + consent) / **Fallback**. New
    `FallbackBackend` composite: a retryable cloud failure fails over once to the local Ollama model (mapped
    text/vision); a deterministic 4xx surfaces without falling over (shared `AiEndpointPolicy.IsRetryable`
    classifier). `--aibrain-selftest` 86 PASS/0 FAIL (migration + cloud-slot + 4 fallback assertions added;
    all credential-security assertions still green).
    - ✅ **DONE (2026-08-11) — fix: the local slot had been hardcoded to Ollama** (PR #58, user-caught during
      smoke-test). Before the redesign, `lmstudio`/`llamacpp` were valid local ids served by the generic
      OpenAI-compatible backend (llama.cpp/LM Studio speak the same `/v1` protocol); that was lost when the
      local slot became fixed-Ollama, and Ollama isn't bundled (confirmed — no `ollama.exe` in packaging),
      so a user without it installed had no local option at all. New `AiSettings.LocalBackendKind`
      (`"ollama"`|`"openai-compat"`, no schema bump — safe default for an absent key) +
      `AiBrainModule.BuildLocalBackend` picks the backend accordingly; a "Local backend" pane dropdown.
      `--aibrain-selftest` → 88 PASS/0 FAIL.
    - ✅ **DONE (2026-08-11) — capability-aware model dropdowns + uncensored tagging** (PR #60). The four
      model fields (local/cloud text+vision) are real dropdowns now, populated by two new "Refresh local/
      cloud models" pane actions. `OllamaClient.ListModelsAsync` reads `GET /api/tags`'s `"capabilities"`
      array (confirmed via Ollama's own docs — a genuine per-model signal on current servers, e.g.
      `["completion","vision"]`) for REAL vision detection; falls back to the (previously dead-code)
      `AiModelPolicy.LooksVisionCapable` heuristic when absent or for any generic `/v1` endpoint
      (`OpenAiCompatBackend.ListModelsAsync`, no capability metadata available). The vision dropdown only
      ever offers vision-flagged models. New `AiModelPolicy.LooksUncensored` (dolphin/uncensored/
      abliterated/unfiltered markers) tags and sorts matching models to the top of both dropdowns —
      **tagged, never hidden**, so other personas still see the full list; only Samuel/Triumph benefit from
      easy discovery. **Safety invariant (the design's load-bearing point):** the pane's Enum dropdown is a
      strictly closed, non-editable ComboBox — the currently-saved model is unconditionally unioned into
      every dropdown's options so opening+saving the pane can never silently blank a configured model, even
      before a refresh or with the model server unreachable. `--aibrain-selftest` 88→92 (0 FAIL). **✅
      Smoke-tested live and working — user-confirmed 2026-08-13:** the vision filter, the uncensored
      tag/sort, and the safety invariant all behave against a real Ollama instance.
    - ✅ **DONE (2026-08-11) — VRAM-size hint in the model label** (PR #62). User also asked for a "Browse"
      button to point a model field at an arbitrary local file. On the size ask: Ollama's `/api/tags` already
      carries a real `"size"` field (bytes on disk, a solid proxy for VRAM/weight footprint) that
      `ListModelsAsync` wasn't reading; added `ModelListing.SizeBytes` (long?, null for backends with no such
      metadata) + `JsonRead.Int64OrNull` + parsing in `OllamaClient.ListModelsAsync`. Labels now read
      `"4.9GB · dolphin3:8b · uncensored"` (size first — most scannable for "will it fit"). On Browse: **declined
      by the user after reconsidering** ("i think i mis-understood the 'browse' question, if ollama doesnt support
      custom pathing, then why are we adding it?") — Ollama can't be pointed at an un-imported file via chat
      requests at all (needs a `Modelfile` + `ollama create`, a real registration step, confirmed via Ollama's own
      docs, not a pointer), and a bare llama.cpp server's model is fixed at launch (`--model <path>`), not
      swappable per-request — so an "informational" file picker would only add a cosmetic, functionally-inert
      control. **No Browse button was built; don't re-propose one without this context** — `ollama pull` +
      the existing "Refresh models" action already cover real usage. Forced one design fix: a variable-length
      size PREFIX broke the old fixed-suffix label↔id strip trick, replaced with a proper `_modelIdByLabel`
      dictionary (`FormatModelLabel` registers label→id as a side effect; `ResolveModelId` looks it up on save;
      relies on the pane's Load-always-before-Save lifecycle). `--aibrain-selftest` 92→93. **The combined PR #60
      + #62 model-dropdown feature is smoke-tested live and working — user-confirmed 2026-08-13.**
      *(Original idea below.)* The AI Brain pane
    currently exposes one provider block. Rework into two: rename the existing block **"Local provider"**
    (Ollama/LM Studio on `localhost`), add a **"Cloud provider"** section (an OpenAI-compatible endpoint +
    DPAPI-encrypted key — the `OpenAiCompatBackend` already exists), and a **"use local provider as fallback"**
    toggle so a cloud failure/timeout falls back to the local model. Pairs with the existing "use cloud model"
    checkbox that swaps the model dropdown for a free-text field. Build site: `modules/AiBrain` (AiSettings +
    the pane schema in `AiBrainModule` + backend selection in `AiSessionManager`/`AiBrain`).
14. ✅ **DONE (2026-08-12) — screen reading works on a fresh box, via Windows' built-in OCR** (PR #71).
    The goal was "a fresh box has no OCR, so screen reading silently degrades." This entry proposed bundling
    a portable Tesseract; that was **not** what shipped, deliberately. Bundling, hosting, or CI-compiling
    Tesseract all make us the redistributor of a third-party binary — license notices, CVE patching duty,
    ~30 MB of download, and (for the compile route) a second heavy pipeline for Leptonica's dependency
    chain. Research also found there is **no official upstream Windows binary**: the de-facto one is a
    community NSIS *installer*, not a portable payload, so "just download it" would mean running an
    installer we can't hash-pin.
    **`Windows.Media.Ocr` ships with the OS.** A throwaway spike settled the three risks: it reads a probe
    image with no install step, it resolves inside the module's own collectible ALC, and the HOST does not
    need the projection (it travels with the module). Cost is **~6 MB compressed, in this module only** —
    the ~24 MB projection DLL is metadata-heavy and compresses ~4×, which is the detail the earlier WASAPI
    rejection (a ~25 MB *uncompressed* figure, against the base payload) obscured.
    Tesseract stays preferred (sharper on dense text): resolution is configured path → usual install
    locations → PATH → Windows built-in. **Test OCR names whichever engine answered** — a silent fallback
    would otherwise never tell the user the better engine exists — and a **"Get Tesseract…"** button opens
    the official guide; the standard installer lands where auto-detect already looks, so afterwards Test OCR
    just goes green with nothing to configure. Also added the **"Choose OCR engine…"** picker and an OCR
    path field (this entry claimed the picker had shipped; it had not).
    New ABI: **`IHost.OpenLink`**, gated on the calling module declaring `ModulePermissions.Network` and
    validated by the existing security-reviewed `WebLinks` HTTPS policy.
    **Caveat, verified against a no-WinRT control:** a WinRT-using module pins its collectible ALC, so it
    never unloads. Harmless — `Unload()` only runs at app shutdown or on load-failure paths, and module
    uninstall already forces a restart (`PendingModuleRemovals`). Noted in AiBrain.csproj beside the TFM.
    A self-test asserts Windows OCR reads a probe image **inside the module's load context** (skip-passing
    where the OS has no recognizer, e.g. a CI runner with no language pack), so the projection resolving
    under the real plugin loader is pinned, not just spike-verified.
15. ✅ **DONE (2026-08-11, same day) — extended the plugin ABI's `TrayItem` with an optional icon** (PR #67).
    `TrayItem` gained `byte[] IconPng` (raw bytes, not a concrete image type, keeping the ABI
    framework-agnostic); `ContextMenus.BuildModuleMenuItem` decodes it defensively. Any module can now ship
    a tray icon this way, not just AiBrain. Detail above in the AI-voice section (post-v1.2.1 tray-icon entry).

---

### Bugs & maintenance — closed entries

- ✅ **DONE (2026-08-27) — `Test-ModulePublishFreshness` now sees shared-source and bundled changes.** It
  used to compare commits against `modules/<Id>/` alone, so a payload could go stale invisibly. New
  `Get-ModuleWatchSet` derives each module's watch set from its csproj (`Compile`/`EmbeddedResource`/`None`
  includes that resolve outside the module folder, plus every `ProjectReference` not marked
  `Private="false"`, followed recursively), and the failure names WHICH watched path carries the newer
  commit. `DesktopAICompanion.Contracts` drops out on its own because it IS `Private="false"` — the host owns that
  copy, so a Contracts edit does not change the payload.
  - **The old entry undercounted the exposure.** It said PetStudio compiles "four files out of `src/`"; it
    is **7 from `src/` and 13 from `tools/ShimejiConvert.Engine/`** plus embedded resources and a native
    `dwebp.exe`. The check now watches 27 paths for petstudio, 8 for fortunes, 2 for the rest.
  - **The real staleness was not source-linking at all — it was ModuleKit.** It ships INSIDE every module
    (its ProjectReference is deliberately not `Private="false"`), so one ModuleKit edit stales every
    payload. The widened check's first run found **fortunes, aibrain and petstudio all shipping a ModuleKit
    3-4 commits behind**, which nothing had reported. All five modules were republished to clear it.
  - Deliberately out of scope: `ProductVersion.props`. ModuleKit stamps its assembly Version from it, so a
    host bump does change the bundled DLL's bytes, but demanding five republishes per release for a version
    field and no functional change would make the gate hostile enough to be routed around.
  - Mutation-tested with a negative control (see the commit), because a green run proves nothing here.

- ✅ **DONE (2026-09-01) — the self-test flags no longer leak their `%TEMP%` scratch.** `SelfTestScratch`
  already swept on the NEXT run (the PendingModuleRemovals trick) and reported failures instead of swallowing
  them, so most of the pile was already gone. What remained was a narrower bug: the sweep matched
  `dp-*-selftest-*`, which coupled cleanup to a NAMING CONVENTION — and the convention moved. 61 orphaned
  roots survived a month, including `dp-petmgr-<guid>` directories whose creating code no longer exists
  anywhere in the tree; they could never be collected because they did not carry the marker. The sweep now
  matches on the `dp-` prefix alone, because age is the only safe question to ask about a transient scratch
  directory. Cleaning 0.58 GB / 61 dirs happened in-flight during the mutation runs (every Create sweeps).
  A new assertion covers a root that does NOT follow the current naming — every existing scratch assertion
  used NameFor(), so all of them passed while this leaked. Mutation tested 3 ways. Original note:
  Measured on the dev box 2026-08-27: **3.2 GB across 387 orphaned `%TEMP%\dp-*` directories**, dominated by
  `dp-aibrain-selftest-*` (179), `dp-petstudio-selftest-*` (95) and `dp-modulefail-selftest-*` (72). Cleaned
  by hand (348 dirs, 2.87 GB freed), but it will simply come back: every gate run adds more.
  The mechanism is clearest in `ModuleConventionSelfTest`, which copies the module folder to
  `%TEMP%\dp-module-selftest-<guid>` and deletes it in a `finally` (`:104`) that cannot succeed, because the
  collectible `AssemblyLoadContext` still holds the DLL when it runs; the exception is swallowed. The other
  prefixes are the same shape in their own harnesses.
  Fix shape: delete on the NEXT run rather than this one (the trick `PendingModuleRemovals` already uses for
  the identical DLL-lock problem), and stop swallowing the failure. Cheap, and worth doing before a
  contributor's disk fills up. Dev/CI only, so no user impact; CI runners are ephemeral, which is exactly why
  nobody noticed.

- ✅ **DONE (v1.5.0) — every companion on screen no longer speaks the same line at the same moment.** A reaction now
  belongs to ONE companion: the poked companion, the companion that landed, or the companion a drop was routed to (round-robin, because
  uniform random repeats the same companion often enough to read as still-broken). `Say(companion, …)` is the fix;
  per-companion *routing* (Tray → Companion Speech) is the feature built on top of it. Fortunes and AI Brain 1.2.0 carry
  the module half. Three things fell out of it that were invisible while everything broadcast:
  **`FormCompanion` knew which companion you clicked and threw it away** (the host recovered "a" companion, so poking companion #5 was
  reported as companion #1 to every module); **poke escalation was per-app** (poke Pearl three times then Rick, and
  Rick got the sass tier); and **`SayAll` spoke through authoring previews**, contradicting the documented
  previews-are-invisible invariant. The repeat guard moved into `FormCompanion.Say` because `IHost.Say` bypasses
  `SayAll` entirely — leaving it where it was would have silently killed the suppress-repeats preference.
  *(Original report below.)*
- ~~📌 OPEN (reported 2026-08-19) — every companion on screen speaks the SAME line at the SAME moment.~~ Reported as
  "when the same companion is chosen, it speaks at the same time, and the same saying", with the reporter's own
  hunch that it is probably *all* companions rather than only duplicates of one type. **That hunch is correct, and
  the cause is not subtle:** `StartUp.SayAll` (`src/dotNet/StartUp.cs:1152-1171`) takes one string and fans it
  out to every live companion in a single loop (`sheeps[i].Say(text)`), and essentially everything speaks through it
  — the base's poke sass (`:1357`), the tray's Test Speech (`ContextMenus.cs:224`), Fortunes
  (`FortunesModule.cs:166`) and the AI brain (`AiBrainModule.cs:701`). Nothing picks a companion, and nothing
  staggers. So four companions means four identical bubbles appearing simultaneously. Companion *type* is irrelevant.
  - Worth scoping deliberately rather than patching, because "what should happen instead" is a product
    question with at least three defensible answers: **one companion speaks** (chosen at random, or the poked one —
    already available via `IHost.Say(companion, text)`, which exists and bypasses `SayAll` entirely); **all speak but
    staggered** by a short jitter so it reads as chatter rather than a chorus; or **all speak but with
    different lines**, which is much bigger because the fortune/AI callers produce one string, not N.
  - Note `CompanionHost.RaisePokeReaction` already resolves *which* module answers a poke, and `PokeInfo.Companion`
    already carries the specific companion, so the plumbing to speak to just one companion is present and unused on this
    path — the fix is likely a caller change, not new ABI.
  - **Relates to #16 (per-companion personality/voice)** and to the Voice module: a voice engine must speak a
    broadcast line **once**, not once per companion, so whatever lands here should not assume one utterance equals
    one companion.
- ✅ **DONE — every tagged release was published by TWO racing workflows.** `release.yml` and
  `publish-release.yml` both triggered on `push: tags: v*`, both ran the whole build, and both did
  `gh release upload --clobber` against the same GitHub release. Whichever finished last won, so
  **`SHA256SUMS.txt` listed the author nupkgs or not depending on who lost the race** — every release was
  non-deterministic, and `publish-release.yml`'s own header comment asserted release.yml was
  "manual-dispatch only", which was factually wrong about its own sibling.
  Consolidated into `release.yml` (which already packed the nupkgs) and **deleted `publish-release.yml`**,
  folding in its two correctness properties: it checked out the **tag** rather than the default branch, and it
  **verified the tag against `ProductVersion.props`**. `release.yml` had neither — so a `workflow_dispatch`
  re-run built the default branch and published it under the tag's release, and a tag that disagreed with the
  product version was published without complaint. Added a `concurrency` group too, since two concurrent runs
  of the surviving workflow would reproduce the same clobbering.

- ✅ **DONE (2026-08-18, 1.4.8) — a module that fails to load is no longer invisible.** It used to count as
  installed (the pane enumerates folders), report no live version so no update was ever offered, and show
  "installed — restart to activate" forever, leaving Uninstall — which deletes the module's settings and API
  keys — as the only escape from a state the user did not cause. `ModuleHost.LoadFrom` already caught every
  failure and only logged it; all four early-return paths (no module DLL, no `IModule` type, `MinHostVersion`
  refusal, any exception) now record a `ModuleLoadFailure` surfaced through `StartUp.ModuleFailures`. The pane
  renders "failed to load — &lt;reason&gt;" with a **Reinstall** routed to the existing install flow, which
  replaces only the install folder and leaves module data alone. A `MinHostVersion` refusal is distinguished
  as "needs a newer app" with no Reinstall, because the module is fine and only updating the app helps.

- ✅ **DONE (2026-08-14, aibrain 1.1.1) — the AI brain read the screen through the ANSI codepage, so the companion
  quoted mojibake back at the user** (reported as a bubble sneering at `asÂ®`). `AiBrain.RunOcrAsync` set
  `RedirectStandardOutput` without `StandardOutputEncoding`; unset, .NET takes the encoding from
  `GetConsoleOutputCP()`, which is **0** in a GUI process with no console, and decodes codepage 0 as CP_ACP —
  the system ANSI codepage. Tesseract emits UTF-8, so `as®` (`61 73 C2 AE`) arrived as `asÂ®`, and with it
  `—`→`â€"`, `’`→`â€™`, `©`→`Â©`, `™`→`â„¢`, `é`→`Ã©`. Curly apostrophes are on nearly every page, so the brain
  had been fed corrupted context routinely, wasting tokens and occasionally derailing on the garbage; bytes
  with no CP1252 mapping landed on C1 control codepoints that `CleanOcr` then stripped, quietly losing
  characters too. Fixed by pinning lenient UTF-8 (a replacement char costs one glyph; strict would throw and
  blind the companion to the whole screen) on stdout AND stderr. **Windows' built-in OCR was never affected** (WinRT
  strings), so only Tesseract users ever saw it. Guarded three ways: a `®` in the `Test OCR` probe image with a
  red status on mis-decode, a `--aibrain-selftest` assertion on the psi factory (CI has no OCR engine, so the
  assertion is on the psi rather than a real run), and a repo-wide source guard in
  `tests\runtime-hardening-selftest.ps1` pairing every `RedirectStandardOutput` with an explicit encoding.
- ✅ **DONE (2026-08-14, 1.4.2) — installed modules could never be updated, only uninstalled.**
  `ModulesPaneControl.DiffNew()` diffed the catalog **by id**, so an installed module disappeared from the
  available list permanently: no version was compared, nothing checked at startup, and a module bugfix could
  reach only people who had not installed it yet. The lone workaround was Uninstall + reinstall, and uninstall
  deletes the module's data (settings, API keys, chat history). Now an installed row whose live `Info.Version`
  is older than the catalog's offers **"Update to vX.Y.Z"**, and `PendingModuleUpdates` applies it across a
  restart the way `PendingModuleRemovals` handles deletes (a loaded module's DLL is locked, so it cannot be
  overwritten in place): verified download → unpack into `<baseDir>\module-staging\<id>.staged` → marker in the
  data root → next launch swaps it in *before* `ModuleHost.LoadFrom`, then leaves the module's data directory
  untouched. Staging deliberately sits outside `modules\` (the loader loads every subdirectory it finds) and
  under `BaseDirectory` (same volume as the install, so the swap is a `Directory.Move`), and the swap moves the
  old copy aside first so a failed move rolls back instead of leaving no module at all. Unparseable versions
  offer nothing rather than guessing, and removals are processed first so an uninstall that raced an update
  wins. Covered by four new `--module-host-selftest` assertions on throwaway directories.
- ✅ **DONE (2026-08-14, 1.4.2) — the update check runs itself, once a month.** Requested right after the
  update path landed: an Update button nobody clicks "Check for modules online" to reveal is not much better
  than no update path. **A literal 1st-of-the-month alarm was deliberately NOT built** — a desktop companion is not
  always running on a given date, so that design silently skips any month the app happened to be off that day.
  Instead `ModuleUpdateSchedule` stores the month a check last SUCCEEDED (`yyyy-MM`, a marker file in the data
  root, not a settings field — machine state with no user meaning should not drag the settings schema and its
  migrations along) and a check becomes due as soon as the calendar month moves on: a companion started on the 5th
  having missed the 1st still checks, one left running a year checks twelve times. The month is stamped only
  after a **successful** fetch, so being offline costs nothing but a retry. A fresh install is seeded without
  checking (first check lands next month), and with no modules installed it stamps and skips the network
  entirely. `StartUp` evaluates two minutes after launch, then every six hours — that cadence is how it notices
  a month rolling over, NOT how often it hits the network. A hit shows a **tray notification** that opens
  Settings → Modules when clicked; nothing downloads or installs itself, so consent stays exactly where S6 put
  it. The version rule moved into a shared `ModuleUpdateScan` used by both the pane and the check, because a
  badge and a notification that disagree about what an update is would be worse than either alone. This is the
  only unprompted network request in the app, so it is a documented Preferences toggle (default on, absent in
  an older doc reads as on) and a new PRIVACY.md paragraph. 13 new self-test assertions cover the due-ness
  rule (same month, missed 1st, year boundary, clock moved backwards, unparseable stamp) and the version rule;
  a new CoreTests group pins the nullable-bool contract and the cross-process merge.
- ✅ **DONE (2026-08-13, v1.4.0) — release tags no longer collide with upstream's.** Upstream (Adrianotiger)
  tagged v1.2.3–v1.3.2 (2019–2021), so the fork's 1.2.x series ran into that range. Resolved by jumping the
  fork clear of it: the next release was cut as **v1.4.0** (not 1.2.4), so no tag collides. Releases continue
  from 1.4.x.
- ✅ **DONE (2026-08-13) — normalised author metadata on the first 10 fork commits.** The fork's
  day-one commits (2026-06-24) were authored/committed under a different address rather than the project's
  `bigfnj` (personal identity) identity. Rewrote history with `git filter-repo --mailmap` to map those 10
  commits onto the `bigfnj` identity (0 commits now carry the old address; the HEAD tree stayed byte-identical,
  so no file content changed), then force-pushed master + the re-pointed release tags. Tracked file content was
  already clean. **Residual:** GitHub keeps the original commits in immutable `refs/pull/*/head` refs that a
  force-push can't remove — fully purging them needs a GitHub Support "remove sensitive data" request (or
  delete+recreate the repo). Left as a known, low-exposure residual.

- ✅ **DONE (2026-08-14) — S6p2 (Companions-as-a-module) built then fully REVERTED per user.** The whole stream
  (an `ICompanionManager` ABI + CompanionHost bridge, a `modules/Companions` plugin owning the Options→Companions pane + tray, per-row
  action buttons, per-type settings scoping, and a per-companion "voice" picker) shipped gated + pushed, but on the
  live eyeball the user disliked the module UI (lost tray icons, then the pane itself), so it was reverted to
  the pre-S6p2 state (`890f76d`). The original host Companions gallery + icon'd tray are restored. Design + code are
  preserved in git history (`feat(s6p2)` commits `53912a6`..`520aada`) if the direction is ever revisited.
- ✅ **DONE (2026-08-13, 1.4.1) — `DesktopAICompanion.Contracts` FileVersion tracks the product** (`9009133`). A fixed
  `FileVersion=1.0.0.0` made a Windows Installer major upgrade SKIP refreshing the ABI dll whenever its content
  changed but the version didn't — shipping a stale Contracts.dll that couldn't resolve new ABI types (hit live
  during the S6p2 eyeball install). Now FileVersion follows the product; `AssemblyVersion` stays `1.0.0.0` (the
  ABI binding version modules reference). Latent fix — matters whenever the plugin ABI changes.
- ✅ **DONE (2026-08-13, v1.4.0) — the companion read its OWN window as screen context ("sheep jokes on a loop").**
  The primary companion form is titled "Sheep" and — unlike child sheep — carries no `WS_EX_NOACTIVATE`, so a poke
  (right-click) or drag ACTIVATES it, making "Sheep" the foreground window. The context-aware fortune picker
  then embedded "Sheep" as the on-screen context, which (verified against the live 37,857-line index) puts
  **24 of the top-32 candidates in the sheep/wool cluster** — so the same memorable sheep/knitting jokes
  recurred several times a day whenever the user touched the companion. Fixed in `ActiveWindow`
  (`src/dotNet/Ai/ActiveWindow.cs`): screen-context capture now ignores foreground windows owned by the companion's
  own process (blanks the title + drops its bounds), so the picker falls back to a plain random fortune. Fails
  open. Base change, no module republish. *(How it was found: parsed the live 62 MB vector cache + re-ran the
  bge-small query path in Python to prove the joke was NOT a generic hub — rank ~15,800/37,857 for normal
  titles — but jumped to top-32 only for a "Sheep"-dominated title.)*
- ✅ **DONE (2026-08-13, v1.4.0) — the Genres filter was a no-op for downloaded packs.** Every plain
  (untagged) pack line was hardcoded `Topic="life"/Genre="quip"`, so disabling "tv-quote" or "fact" removed
  nothing — the ~150 downloaded tv-*/fact packs were all "quip". New `FortuneClassifier.ClassifyGenre(source)`
  derives a taxonomy genre from the pack id (tv-* → tv-quote, *fact* → fact, limerick/songs-poems → verse,
  dadjokes/yo-mama/riddles → joke, else quip), used by `TryParsePlainContent`. Coarse but honest (a plain pack
  is homogeneous in delivery style). **Behavior note:** a user who had tv-quote/fact disabled now really loses
  those packs from the pool on update — the intended effect. Module change → fortunes.zip republished + catalog
  regenerated.
- ✅ **DONE (2026-08-12) — the Fortunes module never had its own corpus** (PR #72). The S3 move dropped
  the `fortunes.txt` EmbeddedResource from the base csproj with a comment saying it had moved to
  `modules/Fortunes` — but `Fortunes.csproj` never picked it up, so `EmbeddedCorpus()` failed into
  `_embeddedError` (a diagnostics string nothing reads) on every build since, and a lean install had
  nothing to say. 10,310 lines restored; 7 of its 26 sources exist in no pack file, so it was never
  duplicate content. The two self-tests that would have caught it — `SmartFortunes.SelfTest` and
  `ProgressiveSelfTest`, both of which fail on an empty pool — had been orphaned by the same move and
  are now wired (the latter to `--fortunes-smart-progress-selftest`, run in CI).
- ✅ **DONE (2026-08-12) — "Rebuild smart index" always claimed the pool was empty** (PR #72). `Warm()`
  starts a background task and leaves `ready=false`; `WarmProgress` gates `total` on `ready`, so `total`
  is 0 for exactly the moment after a rebuild — which is when the button asked. The status now takes
  pool size from the provider (known synchronously) and lets the index's counters answer only "how far
  along". An empty pool with packs installed now blames the filters instead of saying "add a pack".
- ✅ **DONE (2026-08-12) — a checkbox tick cost a full engine rebuild** (PR #72). Each pack/genre toggle
  wrote settings AND re-read every pack file and re-warmed the ONNX index, so the new group toggle meant
  19 of those back to back. New `ListCard.DeferChanges`: the box moves at once, the pane goes dirty, and
  `SetChecked` replays once per CHANGED item at Apply, so any number of ticks costs one write and one
  rebuild.
- ✅ **DONE (2026-08-12) — published module payloads silently rotted.** `modules-dist\<id>.zip` is a
  committed artifact the catalog serves and nothing rebuilds it automatically. Both modules had drifted
  (see the corpus bug above; aibrain.zip was a release behind PR #71's Windows OCR, so catalog installs
  had no screen reading without Tesseract). `packaging\Test-ModulePublishFreshness.ps1` now fails CI when
  `modules/<Id>/` has commits newer than the newest touching its zip. Git-based rather than
  rebuild-and-compare-hashes, because hash equality would require byte-identical module builds across
  SDK versions and checkout paths — a stronger promise than this repo makes. Markdown is excluded
  (`modules/Fortunes/BACKLOG.md` would otherwise demand a 31 MB republish for a note).
- ✅ **DONE (2026-08-05) — Oversized speech bubble under Remote Desktop.** `FormSpeech` measured its text
  box at `GetDpiForMonitor(anchor)` but painted with the window's own DC; under RDP those diverge (the
  session virtualizes DPI), so the box was reserved for a higher DPI than the text was drawn at. Now
  measures at the window's own DPI (`GetDpiForWindow`, == the paint DPI), re-checked each follow tick so a
  reconnect self-heals. Fixed at the physical console previously; this closes the RDP case.
- ✅ **DONE (2026-08-04) — Dark theme colorization.** Every white-on-dark offender fixed: `NumericUpDown`
  edit fills (`DarkNumericUpDown` answering `WM_CTLCOLOREDIT` with a dark brush), the owner-drawn left
  `TabControl` strip + gutter (`DarkTabControl` filling the client on `WM_ERASEBKGND`), combos/trees/lists/
  edits/scrollbars (`SetWindowTheme` dark styles), companion-card thumbnails on solid-dark, the restored eSheep
  icon, and muted-hint contrast. Follows the Windows light/dark setting. (En route, fixed a crash from an
  earlier `SetWindowTheme(" "," ")` theme-strip attempt.)
- ✅ **DONE (2026-08-04) — Codebase optimization after the security cleanup.** ~4,870 lines removed across
  a build-warning-clean, full-suite-green audit: dead methods/overloads, 2 orphaned source files, 4 unused
  framework references, 2 dead packaging scripts, two write-only `StartUp` clusters, and — the big one — the
  ~2,530-line embedded C# `FinalPathResolver` in `StagingPathSafety.ps1` collapsed to plain PowerShell
  (4235→645 lines) with all function contracts preserved, plus the dead MutationTestHook (~42 sites) + unused
  build params. Release pipeline re-validated end-to-end (deterministic ZIP + MSI + ICE + all self-tests).
  Deliberately kept: `#if !PORTABLE` dual-build branches, `src/legacy/` quarantine, the `OllamaClient` 8-arg
  test-seam ctor, `AppPaths.CatalogCacheDirectory`.
- ✅ **DONE (2026-08-04, v1.0.6) — Mimiko companion cannot be downloaded / applied — UTF-8 BOM.** `Companions/mimiko/animations.xml`
  begins with a UTF-8 BOM (`EF BB BF`) before `<?xml`; the other companions in its shared cat/fox set
  (neko / fox / pink_neko) don't. The download itself verifies (the catalog SHA-256 is taken over the
  BOM'd git blob, so it matches), but applying it throws **"There is an error in XML document (1, 1)"**
  because `CompanionXmlValidator.TryParse` passes the decoded string — leading `U+FEFF` intact — straight into
  `XmlSerializer.Deserialize(new StringReader(xml))` (`src/dotNet/CompanionXmlValidator.cs:399`). **Fix (robust,
  recommended):** strip a leading `﻿` (and any leading whitespace) before the `StringReader`, so any
  BOM'd companion or user-dropped `.xml` parses — protects every companion, not just Mimiko. **Alt (data-only):** re-save
  `Companions/mimiko/animations.xml` without a BOM and regenerate the catalog hash.

- ✅ **DONE (2026-08-10) — Post-conversion cleanup audit** (PRs #39/#40/#41/#42, ~9,400 lines net removed,
  build-warning-clean + full-suite-green, four gated buckets). After the plugin re-architecture, a
  dead-code/leak sweep: **#39** deleted the FormOptions-only `DarkTabControl`/`DarkNumericUpDown` (0 consumers)
  + `src/legacy/` (old net48/UWP tree, in no build) and fixed two `CancellationTokenSource` leaks
  (`AiBrainModule._lifetime`, `CompanionsPaneControl._netCts` — cancelled but never disposed); **#40** stripped the
  base's dead dumb-fortune engine (`FortuneProvider`/`FortuneFileImporter`, extracting the one live type
  `FortunePackLoadPolicy`), the `OptionsController` façade + Preferences/Fortunes/self-test seams (kept
  `CompanionsController`), and dead StartUp AI members; **#41** collapsed `ContextMenus.cs` to PORTABLE-only (removed
  the dead `#if !PORTABLE` UWP branches + `OpenOptionWindow` shim + first-boot no-op) and added a **FormHelp
  re-entry guard** (was modeless + undisposed); **#42** shipped the **ONNX Runtime license + notices** with the
  Fortunes module (it redistributes `onnxruntime.dll` but carried no license). **Deliberately NOT done — surfaced
  for a decision:** the base `src/dotNet/Ai/` AI cluster (~4,900 LOC) is dead-but-anchored and fully duplicated
  by the live `modules/AiBrain/engine/` copies; removing it is the planned **S5c/d/e "AiSettings split"** (it
  rips ~57 SecuritySelfTest references + needs a user-settings migration), and the full Newtonsoft→System.Text.Json
  drop is broader than the cluster (11 base files use Newtonsoft, only 5 in the cluster). Do the cluster removal
  as its own deliberate stream, not a "safe delete."
- ✅ **DONE (2026-08-11) — S5c: base AI-brain cluster removed ("AiSettings split")** (PRs #44/#45/#46,
  ~6.8k lines net removed, expand→contract, each PR gated green on CI). The dead base AI code
  (`src/dotNet/Ai/*` — a full duplicate of the live `modules/AiBrain` plugin) is gone. **#44** relocated
  the ~50 base-only AI **security** assertions into the module's `--aibrain-selftest` (`AiEngineProbe`) so
  they exercise the shipping engine — **zero coverage loss** (SSRF/endpoint reject, no-plaintext-key +
  DPAPI-failure ciphertext preservation, credential scoping, executable allow-list, response
  sanitize/bounds, deadlines, HTTP-retry, session-lifecycle races). **#45** rehomed the one non-AI setting,
  the random-drop cadence, into `settings.json` (`AppSettingsDocument` + `LocalData` + a self-contained
  one-time migration from the legacy `ai-settings.json`; new CoreTests group → 24). **#46** deleted the 12
  brain files + trimmed `StartUp` (retire machinery, `ApplyAiBrainState`, the uncalled `ClearAiHistory`;
  `InitAiTriggers`→`InitDropTriggers`) and `SecuritySelfTest` (AI methods + AI-only doubles), keeping
  `ActiveWindow`/`HotkeyListener` (host services), `PokeReactions`, `FortunePackLoadPolicy`, and every
  non-AI test. **Newtonsoft stays** — 6 non-AI base files still use it; the System.Text.Json migration is a
  separate, later pass (`AppSettingsStore` is still 100% Newtonsoft). Verified every phase: clean `-Release`
  (0 warnings) + all self-tests + CoreTests (24) + hardening ps1 + resource-churn soak, locally and on CI.
- ✅ **DONE (2026-08-11) — Newtonsoft.Json dropped product-wide + About/Help moved to WPF** (PRs #48/#49/#50/#51,
  each gated green on CI). Two cleanups to lean the base before feature work. **(1) Newtonsoft → in-box
  System.Text.Json, everywhere.** #48 migrated the 5 straightforward base files (Program marker, CompanionHost dict,
  LocalData legacy read, PackCollections + RemoteCatalog DOM) behind a new lenient `src/Portable/JsonRead.cs`
  (`Str`/`IntOrNull`/`BoolOrNull`, mirroring Newtonsoft's null-tolerant `JToken` casts). #49 did the gnarly
  `AppSettingsStore` (public **fields** need `IncludeFields=true`; `[JsonExtensionData]` field→`Dictionary<string,
  JsonElement>` property; `JToken.DeepClone`→`JsonElement.Clone`; kept default null handling so the nullable
  absent-vs-null settings survive; `UnsafeRelaxedJsonEscaping`+`WriteIndented`) and dropped the base + CoreTests
  Newtonsoft PackageReferences + packaging manifests. #50 migrated the **AiBrain module** engine (its stale-writer
  merge ported to `SerializeToNode` + `JsonNode.DeepEquals`/.NET 9 + `DeepClone`-before-reparent), preserving the
  DPAPI/credential-scope/no-plaintext-key invariants (`--aibrain-selftest` 80/0). **Result: zero `Newtonsoft.Json.dll`
  anywhere in the Release tree.** (The Fortunes module never used Newtonsoft.) **(2) About + Help → WPF.** #51
  rebuilt both as themed WPF windows on the existing shell (`OptionsShell.OpenAbout`/`OpenHelp` → `AboutWindow`/
  `HelpWindow`, `WpfTheme`), added a shared security-reviewed `src/Portable/WebLinks.cs` (relocated the About-link
  HTTPS validator + a github.com/bigfnj/desktop-ai-companion doc allowlist), rewired the tray, and **deleted the WinForms
  `AboutBox` + `FormHelp`**. So the only WinForms left is the companion engine (`FormCompanion`/`FormSpeech`) + the dev-only
  `FormDebug` console (kept). *(WebView2 + the old `FormOptions` were already retired earlier in S5b-3 — the
  cleanup only had to correct stale docs.)* **✅ Eyeballed 2026-08-19 — the window renders correctly.** Captured
  by rendering `AboutWindow` to a PNG from a throwaway harness (reflection over the `(author, title, version,
  info)` constructor → `RenderTargetBitmap` → `PngBitmapEncoder`). Confirmed: dark theme applied to background,
  text and chrome; all **six** allowlisted documentation links present and legible in the dark link colour
  (`#6CB6FF`); the modernization blurb, "Using DesktopAICompanion" bullets and Original/Legacy credits all lay out
  correctly; Close anchored bottom-right. Content measured 524×581 inside the 560×640 window, so the companion-info
  card sits below the fold and scrolls, which is by design. *(Text looks slightly dim in a `RenderTargetBitmap`
  capture — grayscale antialiasing — and is crisp on screen; do not chase that as a bug.)*
  **Still worth a glance on the next reinstall:** the live tray → About / Help path on the installed MSI, and
  the light-theme variant (the capture followed this box's dark OS setting). The harness was **not committed**:
  a permanent render harness for one static window is not worth the machinery, and nothing else needs it.
  *(Correction, since the earlier wording sent readers hunting: there is no separate `HelpWindow`. Help was
  folded INTO `AboutWindow` and the tray entry is a single "About / Help". Nothing asserts this window —
  `--wpf-options-selftest` covers `CollectPanes` and `PaneView` only.)*

*(The two 📌 open items from this section — `--module-selftest=<id>` picking the first `SelfTest` in
the assembly, and the vestigial `microsoft/setup-msbuild` in `release.yml` — stay in
[`../BACKLOG.md`](../BACKLOG.md) under "Bugs & maintenance", which is where `handoff.md` points at
them.)*

---

### Smart-fortune topic routing — ✅ DONE (2026-08-05)

The original note here was stale (it predated the taxonomy rework). Current, verified state:

- **Taxonomy already built out** (`FortuneTaxonomy`, schema v2, `TaxonomyVersion 2026-07-31`): 12 topics
  (tech/science/work-money/love/family/faith/society/food/nature/arts/health-body/life) × 12 genres
  (tv-quote/observation/joke/pun/quip/aphorism/wisdom/fact/insult/verse/dark/uplifting) × 3 levels. Every
  fortune is tagged on all three axes, enforced at parse time.
- **Corpus coverage measured** (embedded baseline = 10,310 entries): all 12 topics populated, skewed
  toward `life` (49%) with `family`/`health-body`/`love`/`faith` thin, but nothing empty — so **no
  re-tagging was needed**.
- **Router replaced with prototype-embedding routing** (`SmartFortunes.Router` + `RouteByContext`): the
  old hardcoded process-name→topic table (5 app families, only 6 of 12 topics) is gone. Now one short
  prototype sentence per topic is embedded at warm and the on-screen context routes to the nearest
  topic(s) by centered cosine similarity — reuses bge-small, covers all 12 topics, routes on the actual
  context not the exe name, no app list. Still a soft score bonus. Verified by `--smart-selftest`
  behavioral asserts (a code context → `tech`, a recipe context → `food`).

Possible future polish (not queued): rebalance the corpus toward the thin topics; tune the prototype
sentences; make the route bonus context-strength-weighted.

### Deferred audit items (low priority)

- ✅ **#17** — resolved: `src/app.config` carries no manual binding redirects (`AutoGenerateBindingRedirects` covers it).
- ✅ **#12 DONE (2026-08-05)** — `VectorCache.Save` now prunes proactively: with an active pool set it no
  longer backfills non-active on-disk keys, so the file stays near the active-pool size instead of drifting
  toward the 100k cap (active keys from other processes are still merged; the no-active-pool diagnostics
  path is unchanged). Verified by `--smart-selftest` (incl. the saturated disjoint active-pool case).
- ✅ **#15 DONE (2026-08-05)** — `AiBrain.ComputeSignature` now reads its 16×16 frame via a single `LockBits`
  + `Marshal.Copy` pass instead of 256 `GetPixel` calls (identical luma output; the `ComputeSignature`/
  `CaptureScreen(...,1280)` source invariants the hardening harness greps for are preserved).
- ✅ **Land greeting timing** — resolved: `StartUp.LandTimer_Tick` polls the companion's fall (250 ms) and speaks only once it settles (~0.5 s of no descent, ~10 s safety cap), not a fixed 3 s.
- ✅ **Sass lines** — expanded from a 12-line seed to ~35 in `Ai/PokeReactions.cs`.

---

## ▶ Current major work — .NET 10 + plugin re-architecture (2026-08-06)

The active effort is **not** in the feature list below. Two things, both now **released** — though note
the version numbers in this document are pre-1.0.0 history: the product was rebased to **1.0.0** in a
fresh repository on 2026-09-04, and all six catalog modules were rebased to **1.0.0** with it. Any
`1.x` or `1.9.x` number below describes what happened at the time, not what is current:

1. **`.NET 4.8 → .NET 10 (LTS)` migration — DONE, on `master`** (v1.1.0, framework-dependent, behavior parity).
2. **Plugin re-architecture (streams S1–S7) — IN PROGRESS** — turn the monolith into a **plugin host**; each
   capability becomes a module (own `AssemblyLoadContext`). **Done:** S1 host foundation (`DesktopAICompanion.Contracts`
   ABI + loader + `CompanionHost`), S2 **Sound** module (NAudio out of the base), S3 part 1 **Fortunes** module
   boundary + a personalized Windows-username **welcome starter**, and **S3c** — the fortune **engine
   relocation**. **S3 is DONE + MERGED** (PRs #4/#5/#6): the Fortunes module is the live fortune source and
   the base is ONNX-free. **S4 (AI-brain module) — MERGED (PR #7):** the
   optional screen-commentary LLM now lives entirely in `modules/AiBrain` and owns the ask/hotkey/idle/drop
   flow; the base is runtime-disconnected (it never runs the brain). Off by default. The base's now-dead AI
   files + Options AI tab are removed in S5 (entangled with the AiSettings split), mirroring how S3d left the
   fortune UI/engine for S5. **S5 (WPF shell) + Companions features + the "B" audio arc — DONE + MERGED
   (PRs #8-25):** the WPF module-manager shell (Preferences/Companions/module panes; tray from contributions); Companions
   enrichment/bundle/check-for-new + per-companion **size** + per-companion **sound**; window 1050×820, OS-following theme,
   scroll + dark-scrollbar fixes; and the base now OWNS audio playback (host `AudioOutput`, **DirectSound**
   device picker + Test-sound button, **NAudio 3** back in the base — **WASAPI rejected** for a ~25 MB
   SDK-projection payload cost), which let the **S2 Sound module be retired**. **Next:** S5b-2(d) Fortunes
   pane → S5b-3 (FormOptions/FortunesWebView + WebView2 retired; About/Help now themed WPF windows) → S5c/d/e (AiSettings split + delete the
   residual base fortune/AI code + Options tabs + Newtonsoft→System.Text.Json) — **all DONE + MERGED.**
   **S6 phase 1 (bare host + in-app Modules catalog) — DONE + MERGED (PR #68, 2026-08-11), detail below.**
   **Next: S6 phase 2** (Companions becomes a module too, pre-installed by default) — full plan in
   `S6P2-PETS-MODULE-PLAN.md` (never written; the work landed directly), which folds in the old #16 (per-companion
   personality/voice). **S7 (third-party module code-signing + consent) is DROPPED (2026-08-13):** real
   signing isn't coming any time soon, and S6 phase 1's hash-pinning + permissions-consent already covers
   the in-catalog case — revisit if/when third-party signing is actually on the table. **TTS was DROPPED as
   a feature (2026-08-13):** not ready to build.

**v1.8.0 (2026-08-26) — shipped:** a fourth catalog module, **Reminder** (the companion announces calendar
events before they start; sources: a local JSON feed, a Calendar URL / ICS via iCal.Net for Google /
published Outlook / M365 / iCloud with recurrence + time zones, and a running desktop **Outlook over COM**;
multiple lead times, quiet hours, an optional chime, the event location, and module-owned speech styling).
Plus the **module-owned styled-speech** platform (`SpeechStyle` on the ABI + `IHost.Say/SayAll(text, style)`,
the bubble a dumb renderer, ModuleKit `SpeechStyleSettings` so any module gets the controls in ~2 lines);
two global **Sound** master switches (**companion sounds** vs **notification sounds**); Companion Studio's **"Analyze
installed companion"** dropdown backed by the new `ICompanionManager.TryReadTypeXml`; the shimeji converter's
frequency-weighted behaviour + WAV→MP3 sound capture (all shipped companions re-converted); and the Fortunes
smart-picker repeat fix.

**Reminder module — companion physically reacts to certain events — ✅ DONE (reminder 1.7.0, 2026-08-27), and it
needed NO host change.** When a reminder fires the companion now plays an attention animation
(`reactOn` default on, `reactAnimations` default `boing,jump,run,flower`), fired before the bubble and also
from the per-slot Test button. **The claim this entry used to make was wrong, and it cost a planning cycle:**
it said "the plugin ABI does not let a module drive a specific companion animation or move a companion today, so this is a
host-release item". `IHost.TryPlayAnimation(ICompanion, name)` and `IHost.PlayAnimationAll(candidates)` have existed
since the emotion work and are wired in `CompanionHost` (`:216`, `:231`) — AiBrain has been using them for its
emotion map all along. The module owns the candidate list and the host picks the first name each companion's XML
actually defines, so no new verb was needed. *Before writing "needs a host change" in this file again, grep
`PluginApi.cs` for the verb.*
- **Still genuinely missing, and open:** MOVING a companion ("walk to centre screen"). Recorded in
  [`../BACKLOG.md`](../BACKLOG.md), which also carries the reason it is bigger than it sounds.
- All the other Reminder feature work (join links, agenda, briefing, filters, per-slot test, typed
  reminders, hush-while-presenting) is module-only and ships through the catalog without a release.

**Remembrance module (meeting recorder) — BUILT + PUBLISHED to the catalog 1.0.0, host v1.9.0 released
(2026-08-26).** Full spec + build status in [`REMEMBRANCE-PLAN.md`](../REMEMBRANCE-PLAN.md). Records mic +
system loopback, offline Whisper transcription, calendar naming/roster, snapshot hotkey, 72h purge (keeps
transcript). Host ABI grew to 1.9.0 (shared-context channel + Microphone/SystemAudio permissions); Reminder
1.6.0 publishes `meeting.current`. Both modules are in the catalog and need the v1.9.0 host.
**Remembrance 1.1.0 (2026-08-27) — one-click Whisper setup + the local AI summary.** The setup friction was
the real barrier to anyone else testing this module, not any missing feature: it took two file paths and gave
no way to obtain what they point at. Now `WhisperInstaller` detects an existing install first (including the
`%LOCALAPPDATA%\DevToolbox\whisper` layout `install-whisper.ps1` produces) and otherwise fetches
whisper-bin-x64.zip from the whisper.cpp GitHub release (SHA-256 checked against the asset digest) plus the
chosen GGML model from Hugging Face, then proves the pair runs by transcribing generated silence (exit code
0 is the assertion, not transcript text — silence legitimately produces none). Model choice
tiny.en/base.en/small.en. **And #17's P3 landed:** `OllamaSummarizer` writes `<capture>.summary.txt` beside
the transcript, off by default, map-reducing long transcripts so a small local context window holds. Local
only, permanently — no cloud provider, no key field. Costs the module the `Network` permission.
**Still to verify:** a real recording smoke test on a machine's LOCAL CONSOLE — a Remote Desktop session
presents no mic/speakers, so capture cannot be tested under RDP (the user is testing on separate
workstations). The live WASAPI capture + mix remain build-verified only; the download, the whisper-cli run
and the summary map-reduce are all now verified live on the dev box.
Diarization (speaker labels) and refreshing the device dropdowns without an app restart are open in
[`../BACKLOG.md`](../BACKLOG.md); the live recording smoke test is in [`BLOCKED.md`](BLOCKED.md).

Full status, the expand/contract plan, and gotchas live in **[`handoff.md`](../handoff.md)** and the
`project-desktoppet` memory note. **Feature item #9 below (Fortunes tab overhaul) is subsumed by this work**
— the fortunes UI is rebuilt in S5 (WPF, driven by the module's schema), not tweaked in place.

**Converted-companion ANIMATION TIMING — ✅ FIXED (2026-08-27 evening). Never pick a fixed repeat count.**
Found by live smoke test ("the Knight read a book for 4 seconds, it should be 10"). Two causes:
- Every non-locomotion animation was emitted `repeat="0"`, i.e. ONE pass. Shimeji holds a `Stay` action for
  as long as the BEHAVIOUR that ran it says to, and the behaviour layer is exactly what this converter does
  not reproduce, so the dwell has to be supplied at conversion. Hornet's Sprawl ran 2.4s, its BePet 0.2s.
- A single-frame hold has ONE interval, capped at `MaxInterval` (4s), so repeating it could only reach
  MULTIPLES OF 4. The reference conf authors rest poses as `Duration=250` = exactly 10s, and 8s was the
  nearest reachable value. Now a single-frame rest picks the fewest passes that keep each interval under the
  cap and divides the target evenly: 10s = 3 passes of 3333ms. Splitting matters because the interval is
  also the animation's TICK -- one 10s frame would mean 10s before the companion noticed it should fall.
- **Rests round UP, walking rounds to NEAREST.** Undershooting a rest reads as a twitch; overshooting a walk
  means gliding past where you expected it to stop.
- **The standing rule: never pick a fixed repeat count.** It has been the bug twice now -- a fixed 3 on
  Hornet's 32-frame climb produced a 51-SECOND wall sequence, the same failure `TargetLocoMs` was created to
  prevent. Everything goes through `RepeatCountForBudget` now.

**Companions hovered above the floor, then bled between tiles — ✅ BOTH FIXED (2026-08-27 evening).**
- The compositor sized each cell as `oy + below`, reserving a band UNDER the anchor. But the Shimeji
  ImageAnchor is the ground-contact point and the host stands a companion by putting its WINDOW's bottom edge on
  the floor -- and the window is one cell. Every converted companion floated by whatever `below` was. Anchor now
  sits on the cell's bottom edge; 6 companions hovering -> 1, worst 20px -> 1px, and the sheets got smaller.
- That immediately caused a **black blob** in the corner of frames: the cell got shorter but `BlitOpaque`
  still drew the WHOLE sprite, so a frame taller than its tile bled into the neighbour. It now clips to the
  room remaining inside the tile. Verified by extracting the drag tile as a PNG before and after.
- ✅ **DONE (guarded 2026-09-01) — horizontal inset.** The engine already contacted the border with the
  CHARACTER rather than the window (`ins.Left`/`ins.Right` on both the detection and the resting position, at
  both screen edges and both window edges), so the behaviour was right — but nothing tested it, which is why
  it read as still open. Measured on the shipped corpus: hand-authored companions are cropped tight (0px both
  sides); converted companions are not, because the compositor sizes one cell to fit the largest pose. Hornet's
  walk sits **175px** from the left of its 256px cell and **22px** from the right. The asymmetry is the trap —
  correcting one side looks correct on one wall and wrong on the other, and a companion that never walks left would
  never show it. Now pinned by a source invariant over all four sites, mutation tested 4 ways. Original note: Hornet's standing frame sits 176px into a 256px cell, so at a screen
  edge the visible character looks inland (reported as "climbing not at the edge"; entry really is
  screen-edge-only, verified against all six `SetNextBorderAnimation` call sites). The cell cannot simply be
  trimmed -- across all frames the content fills it -- and the compositor bakes the x offset into pixels
  because the format's `<offsety>` is y-only. Needs its own design.
- ✅ **DONE — a companion can get stuck to the mouse.** Fixed; confirmed by the user 2026-09-01. Original note: Reported once, not reproduced. The companion graph and the
  engine's mouse-up path (which sets the fall animation and clears `IsDragging`) both look correct, so the
  suspicion is lost mouse capture. Pre-existing rather than from the converter work.

**Wall climbing for converted companions — ✅ DONE (2026-08-27). Ceiling is the remaining half.**
Converted companions stayed on the floor and the residue said wall/ceiling "are not represented", which reads as a
format limit. It is not one: **17 of the 22 hand-authored companions use wall/ceiling/window transitions** (the seven
Oliver B. sheep each carry 153 `only="vertical"`, 48 `only="horizontal"`, 135 `only="window"`). Only the
converted companions lacked it.
- **The cling is the ABSENCE of `<gravity>`.** Presence of that element is what makes the engine drop an
  unsupported companion, so omitting it keeps a companion on a wall. Climbing is just negative Y velocity. Both read off
  `yellow_sheep`/`pink_sheep`, not guessed.
- Implemented as a second REGION (`IsWallAction`), unreachable from the floor hub so a wall-cling can never
  play mid-screen; entry is a weighted `only="vertical"` border edge on locomotion (climb wins 1 in 3);
  exit is the existing `fall` magic animation. The floor region's `VelY < 0` guard stays (there it launches the
  companion off-screen); the wall region lifts it, because there it IS the behaviour.
- **The wall region accepts Group1 AND Group2.** Group2 means the selection CONDITION needs host state we lack,
  not that the animation is unconvertible, and this region replaces Shimeji's conditional selection anyway.
  A Group1-only filter took `GrabWall` but not `ClimbWall` (Group2, its condition reads `mascot.anchor`) and
  produced a companion that grabs a wall and hangs there motionless.
- **29 companions re-converted from local sources** (a migration is impossible: new sprite frames must be baked into
  the sheet). 28 gained climbing; `2l6qm2v5`'s source skin has none. Sources: `shimeji-catalog/data/catalog.csv`
  maps `source_item_id` -> `blob_path` for 24, named zips for 3, the Shimeji-EE bundle for 2.
- **Cell geometry verified UNCHANGED for all 29** (256x256 before and after). That was the real risk: wall
  poses share the floor anchor (64,128) so the cell stays tight, whereas CEILING poses anchor at 64,48 and
  would pad it, floating every floor companion. Growth is frames only, and content went 48.1 -> 62.6 MB.
- **Not possible, so do not promise it:** climbing the SIDE of an application window. `only="vertical"` is the
  screen border; the window-aware filters (`only="window"`, `only="taskbar"`) mean standing ON a title bar or
  the taskbar.

**Converted companions' hub weighting — ✅ FIXED (2026-08-27). Read this before touching `HubWeightFor`.**
Every converted companion had animations that were reachable in theory and invisible in practice. The emitter set
each hub transition to `HubBaseWeight(4) + accumulated frequency`, and `BuildSpokeWeights` SUMS a frequency
per referencing behaviour, so locomotion reached ~1100 while a one-off pose stayed at 4. Across the 27
shipped companions: **368 of 582 animation options below 1%** of their hub's pool, worst 0.03% — one appearance per
~54 minutes of idling at Hornet's real cadence. This is the earlier "shuffles animations but never goes
anywhere" fix having over-corrected from flat to extremely peaked.
- Fixed by damping (`HubWeightFromFrequency`, `4 + round(3*sqrt(f))`, preserves ordering) then flooring
  (`ApplyMinimumShare`, nothing below **1.5%** of the pool). Corpus after: **0 options under 1%**, worst
  1.51%, ratio 326x → 22x, mean top-3 share 66% → 47%. Curve chosen by simulating four candidates against
  the real committed companions, not by taste.
- **The hub's own re-selection edge is excluded from the floor** and must stay excluded: it is every spoke's
  RETURN target, so lifting it makes the companion loiter instead of acting. Also why tooling reports the rarest
  *animation* rather than the rarest edge.
- Migration is `ShimejiConvert reweight <PetsDir>`. It needs no source skins (frequency is recoverable as
  `probability - HubBaseWeight`), which is exactly why it is **gated on the companion's header version** (1.0 →
  1.1) — running it twice would re-curve an already-curved weight. Second gate is the converted-author
  string, so hand-authored companions are untouchable.
- Pinned by `HubWeightSelfTest` (14 assertions) inside `ShimejiConvert selftest`.
- Reachability analysis will never catch this class of bug: it proves an animation CAN play, not that it ever
  does. If weighting changes shape again, bump `ConvertedFormatVersion` in the same commit.

**Shimeji import + catalog (BACKLOG #4) — DONE (2026-08-25) and LIVE on master since then.** (This entry
said "awaiting master" until 2026-08-27; it was already merged. `catalog.json` serves 27 shimeji companions out of
49 total.)
Two converters: desktop Shimeji-EE (`actions.xml` + PNG, folder or zip) and Android JSON+WebP bundles, both in
the shared `tools/ShimejiConvert.Engine` (CLI verbs `verify`/`convert`/`convertroot`/`convertbundle`). **Companion
Studio 1.3.0** imports both formats (folder or zip) → convert → residue report → preview → install, per-pixel
alpha preserved (host renders `<transparency>Alpha` via `UpdateLayeredWindow`). WebP alpha is decoded by a
bundled libwebp `dwebp.exe` (Windows WIC decodes WebP to opaque BGR32 and drops it). The standalone catalog
module was **retired**; the converted skins ship as ordinary download-on-demand catalog companions under
`Companions/shimeji-<id>/` (26 so far — 21 shimeji.org + 5 shimejis-xyz, real names/authors/sources in `companions.json`,
excluded from the portable bundle, thumbnails in `companion-thumbnails.zip`). Companion XML budget raised 4→12 MiB for
frame-heavy skins; the runtime still caps on-screen frames at 256 px (the memory guard is unchanged).

**S6 phase 1 — bare host + in-app Modules catalog — DONE + MERGED (PR #68, 2026-08-11).** Root problem:
neither the MSI nor the portable ZIP had ever shipped Fortunes/AiBrain — both ship the base companion engine only,
with modules only ever existing in raw dev/CI build output. Everyone who's downloaded a release got the base
engine, none of the actual product story. Original plan (`enchanted-sniffing-swing.md`) was to statically
bundle modules into the installer; discussed with the user and pivoted to something better — an in-app
**Modules** pane that fetches modules the same way companions/fortune packs already do (HTTPS + SHA-256-pinned
catalog fetch, user picks, downloaded on demand), which also quietly absorbs what was going to be a separate
later S7 stream ("signed catalog + consent") since a catalog that downloads and runs code needs hash-pinning
and a permissions-consent step regardless of when it's built.
- **`RemoteCatalog`** gains a third parallel list, `CatalogModule` (mirrors `CatalogCompanion`/`CatalogPack`
  exactly), carrying each module's declared `ModulePermissions` so the install prompt shows what a module
  *will* be able to do before its code is ever downloaded or run.
- **New Modules pane** (`ModulesPaneControl.cs`), fixed second in nav after Preferences. `OptionsShell.
  CollectPanes()` changed from load-order to: Preferences fixed first, Modules fixed second, then
  **everything else alphabetized** (Companions today, plus any module-contributed pane) — so install order never
  affects where a pane lands.
- **Modules only load at startup** (no hot-load — that was explicitly scoped OUT after discussion: a
  same-process reload would need to wire tray items/options panes/lifecycle events into an already-running
  app, real extra complexity for marginal UX gain over "restart and reopen where you were"), so install/
  uninstall restarts the app. This reuses `Program.cs`'s `RequestRestart`/`CompleteInstanceLifecycle`/
  `LaunchReplacement` chain — which existed, fully self-tested, with **zero real callers** until this PR
  (`TryRequestRestartAfterSave`, the save-then-restart gate in that chain, stayed uncalled by the product until
  2026-10-01, when RA-248/RA-249 put the Modules pane's four restart sites through it). Threaded an optional
  `--reopen-options=<pane>` argument through the whole chain so
  the relaunch reopens Settings back on the Modules pane (not literally the same window instance — that
  would be hot-load — but a fast enough bounce + auto-reopen that it reads as continuous).
- **Real bug caught in live testing, not by any self-test:** the first live Uninstall attempt failed with
  "Access to the path 'Fortunes.dll' is denied" — a module's DLL is locked by the OS for as long as its
  `AssemblyLoadContext` is loaded in the current process, so deleting it immediately can never work. Fixed
  with `PendingModuleRemovals`: Uninstall marks the id (a small file under `AppPaths.DataRoot`, deliberately
  NOT inside `modules/` itself so it's never mistaken for a module by the loader's directory scan) and
  restarts; the *next* process deletes both the install folder and the module's data folder before
  `ModuleHost.LoadFrom` ever gets a chance to re-lock them.
- **Packaging:** `New-ModuleDistZip.ps1` (new) zips a module's build output — excluding `.pdb`/`.lib`,
  matching the base's own lean-manifest convention — into `modules-dist/<id>.zip`, the exact shape the
  install flow extracts straight into `modules/<id>/`. `modules-dist/modules.json` carries the catalog
  metadata (name/desc/version/permissions) a bare zip can't self-describe. `New-ContentCatalog.ps1` extended
  to emit a `modules` array in `catalog.json` alongside companions/packs, hashing each zip as the actually-committed
  git blob (sequencing matters here: the zip must be committed *before* regenerating the catalog, or the
  generator's CRLF-normalizing text fallback corrupts a binary hash — `*.zip -text` in `.gitattributes`
  already guarantees the committed bytes are exact, but only once they exist as a commit to hash).
- **Fully verified live, not just gated:** built and published Fortunes + AiBrain as the first two real
  catalog modules; the user ran the complete loop for real — Uninstall Fortunes (hit the DLL-lock bug, fixed
  it) → restart → confirmed gone → **Check for modules online** against the real published `catalog.json` →
  Fortunes surfaced as available → Install → restart → confirmed restored. User: "it works."

**DROPPED (2026-08-13) — TTS / speech module.** Not ready to build; parked, revisit later if TTS becomes
worth it. *(Original note kept for reference:)* the "B" audio arc made the base own a shared
audio output (host-owned `AudioOutput`, DirectSound, device-selectable) and retired the S2 Sound module. A
future **text-to-speech module** can then speak calendar events / appointments through the same mixer,
ducking companion SFX. Needs its own plan: which TTS engine (local `System.Speech` / `Windows.Media.SpeechSynthesis`
vs a cloud/LLM TTS), what triggers it, and an ABI `Speak`/`PlaySound` host service so the module produces
audio through the shared output. Deferred per the user 2026-08-07 ("another module entirely").

---

### Known ABI gaps — the one that closed (v1.6.0)

- ✅ **DONE (v1.6.0) — a module can play audio, and can speak instead of showing a bubble.**
  `IHost.PlaySound(moduleId, audio, volume)` routes a WAV or MP3 container through the existing shared mixer
  and device, gated on the new `ModulePermissions.Audio`; `StopSound` cuts that module's own audio for
  barge-in (by ramping out over ~10 ms and returning short, so NAudio drops the input — muting would leave a
  silent input occupying the mixer for the rest of the utterance). `RegisterSpeechResponder` +
  `ModulePermissions.Voice` offer every line before its bubble is drawn, with **claiming and suppressing as
  two separate knobs** so bubble-only, bubble+voice and voice-instead-of-bubble are all expressible.
  A **container, not raw PCM**: a `float[]` would alias the mixer thread's read, and would freeze
  interleaving order and channel semantics into the ABI forever. `ModuleKit.WavAudio.FromPcm` covers engines
  that emit bare samples. Module audio never enters the decode cache (reference-keyed and never evicted, so
  caching speech would retain every line the companion ever spoke) — pinned by a source invariant that was itself
  negative-tested after the first version silently passed with the misuse injected.
  **Ducking is still not implemented**, but the per-owner input tracking this added is the groundwork; it
  changes how the app sounds, so it wants its own decision and a setting.
  *(Original gap below, for the reasoning.)*
- ~~📌 A module cannot play audio.~~ `IHost` exposes `Volume` read-only and no playback verb at all, while the
  base owns a full mixer (`src/dotNet/AudioOutput.cs`, DirectSound, per-sound volume + overlap, device picker).
  The engine's `<sound>` path reaches `AudioOutput` directly, which is what left `SoundData`/`SoundLoop`
  unreachable when the Sound module was retired. **A TTS/voice module — already a planned future module — is
  therefore impossible today.** Shape when it is needed: something like
  `bool PlaySound(string moduleId, byte[] audio, double volume)` routed to the existing mixer, gated on a new
  `ModulePermissions.Audio` so it shows up in the pre-install consent list. Small and additive; add it *with*
  that module rather than speculatively, and remember rule 3 (product bump in the same commit).

---

### Module SDK follow-ups

- ✅ **DONE (petstudio 1.1.1) — Pet Studio's window theme comes from `IHost.IsDarkTheme`, not the OS registry.**
  It used to read `AppsUseLightTheme` directly, which is right only while the host sits on its default "system"
  setting and wrong the moment a user pins the opposite — the host's actual preference was invisible to modules
  until `IHost.IsDarkTheme` landed in 1.4.7. `PetStudioTheme.Current()` now takes the `IHost` and asks it;
  a null host (or a host that throws) falls back to light, the same direction the host's own resolver fails in.
  The `DESKTOP_AI_COMPANION_FORCE_THEME` env override went with it, because the settable `RecordingHost.IsDarkTheme` is a
  better version of what it was for: `--petstudio-selftest` now drives the theme **both ways** plus the no-host
  case, where before it asserted nothing about theming at all and its fake host hardcoded `IsDarkTheme => false`.
  **The one non-obvious edit:** `PetStudioWindow` built the theme in a *field initializer*, which runs before the
  constructor body assigns `_host` — so it had to move into the constructor. `MinHostVersion` 1.4.6 → **1.4.7**.

- ✅ **DONE (2026-08-18, fortunes + aibrain 1.1.2) — both modules now build on `DesktopAICompanion.ModuleKit`.**
  Deleted 752 lines: the two byte-identical `CrossSessionLock`/`AtomicFile` copies, AiBrain's own
  `UnicodeTextProgress`, and three hand-rolled embedded-resource loaders. Net −820/+37.
  **Deliberately kept, so nobody "finishes" it later:** `FortuneProvider` still reads its corpus itself,
  because it decodes with *strict* UTF-8 (`throwOnInvalidBytes`) and distinguishes "resource missing" from
  "failed to parse", while `EmbeddedResources.LoadText` is deliberately lenient and returns `""` for both.
  The thin wrappers also stayed where the contract differs (`ReadEmbeddedText` returns **null**, not `""`,
  because its callers branch on null). Held back before only because a republish reaches existing users — and
  the repo has 0 stars, so that audience was hypothetical.
- ✅ **DONE — a committed leak soak for a module-owned window** (`tests\DesktopAICompanion.WindowSoak` +
  `tests\module-window-soak.ps1`). `runtime-resource-soak.ps1` samples the shipped app from outside and its
  churn loop (`Program.RuntimeResourceChurn`) only drives companions/speech and the tray, so a module's window was
  covered by nothing; the soak that found the sprite re-decode bug existed only as prose in `handoff.md`.
  A separate `UseWPF` console exe (CoreTests is `UseWindowsForms`, so it could not live there) **loads the
  module DLL at runtime and reflects** — `PetStudioWindow` is `internal sealed`, so a compile-time reference
  would buy nothing, and leaving it out keeps the project free of build-order coupling. It reuses ModuleKit's
  `RecordingHost` rather than hand-rolling a fake that rots on every ABI addition, and a missing reflected
  member is a hard FAIL, never a skip. **Not in the blocking gate** (`run-gate.ps1:12-15` excludes leak soaks
  as too flaky for CI); it is a pre-tag step in `docs/RELEASE-CHECKLIST.md`.
  Current numbers for Companion Studio, 2 × 20 cycles: segment 2 handles +0, GDI +0, USER +0, private **−7.8 MB**.
  - **⚠ The trap that cost the most time here, worth knowing before writing any WeakReference leak test:**
    exactly one window per segment looked rooted, always the last one (cycle 7 of 8, cycle 19 of 20). It was
    not a leak and not `Application.MainWindow` — it was the strong reference *escaping the cycle method* and
    sitting in the caller's stack slot until overwritten. Fixed by having the cycle return a `WeakReference`
    rather than the window, and marking it `NoInlining`, so the only strong reference lives in a frame that is
    guaranteed to be torn down. A displacer window was tried first and did nothing; it was removed rather than
    left in place looking meaningful.
  - **Negative-tested, not assumed:** deliberately rooting each window in a static list makes it fail on two
    independent signals — all cycles rooted instead of none, and segment-2 private bytes **+31.4 MB** instead
    of −9 MB. Reporting *which* cycles are rooted is what separates a real leak (all of them) from the
    framework artifact above (only the last).

*(The third-party module ecosystem, Phase B, is the one item from this section that was never built;
it stays open in [`../BACKLOG.md`](../BACKLOG.md).)*

---

### Shimeji conditions: what is left, what it buys, what it costs (measured 2026-08-28)

Every action the converter loses or simplifies across all 31 converted skins, counted from the classifier's
own residue reports rather than estimated:

| cause | actions | companions | verdict |
|---|---|---|---|
| `activeIE.*` (window geometry) | **335** | 13 | ✅ shipped, but see the correction below — the count was misleading |
| `cursor.*` (pointer position) | **58** | 13 | ✅ gaze shipped (8 of these); the rest are chases |
| moves the user's windows | 48 | 12 | refused on purpose, not a gap |
| multi-companion (breed / pairing) | 40 | 13 | different, much harder problem |
| `mascot.anchor.*` (self position) | 13 → **1** | 13 | ✅ DONE, was a reporting bug |
| Transform (skin swap) | 1 | 1 | ignore |
| unrecognised embedded class | 1 | 1 | ignore |

- ✅ **DONE — `mascot.anchor.*` was mostly a REPORTING bug, not lost capability.** A target-relative gate
  (`#{TargetY < mascot.anchor.y}` on ClimbWall) is a loop-continuation test: "am I still short of where I am
  heading?" The emitter already replaces Shimeji's conditional selection with its own border-driven graph and
  a time-budgeted repeat, and that ANSWERS the same question — the companion climbs until it hits the top border,
  which is exactly what the condition said. Calling it "needs selfX/selfY" told the reader a host change was
  required to recover something that already converts. Now classified Group1 with that reasoning; 12 of 13
  reports resolved, animation counts unchanged.

- ✅ **`activeIE.*` — window-relative behaviour. 335 actions across 13 companions. Best payoff per unit of work on
  this list, and CHEAPER than a first read suggests. Split into three phases; only the last is big.**

  > **Shipped 2026-08-28, and the headline count was misleading.** Surveying all 12 desktop skins: 392
  > actions mention `activeIE` and **not one carries a sprite of its own**. They are `Sequence` and `Select`
  > wrappers choreographing actions that already convert. "335 actions lost" therefore never meant 335
  > animations a companion could not play; it meant 335 pieces of choreography over animations it already had.
  > What the three phases actually delivered is a different and better thing — every converted companion can now
  > use all four edges of a window with wall and ceiling art it already shipped. Read the phase notes
  > below rather than this count.

  The correction that matters: the engine is ALREADY window-aware and already knows which edge was hit. The
  hand-authored sheep use `only="window"` heavily, and `FormCompanion` has three separate detections --
  `:849` left edge of a window, `:893` right edge, `:939` landing on a window top -- every one of which
  passes the same `TOnly.WINDOW`. The information is computed and then discarded. This is missing
  DISCRIMINATION, not missing detection, which is why the earlier "LARGE, multi-session" estimate for the
  whole thing was wrong.

  Split by what each action actually needs (counted from the 65 distinct names):

  **Phase 1 -- discriminate the window edge. 184 actions. MODEST.** `SitOnTheLeftEdgeOfIE`,
  `JumpFromRightEdgeOfIE`, `WalkLeftAlongIEAndSit` and friends. Add window-left / window-right / window-top
  to the `only=` enum, pass the specific value at the three sites that already compute it (one line each),
  and keep plain `window` as a WILDCARD matching any of them so all 22 hand-authored companions keep working
  untouched. Then validator + XSD + converter mapping. Additive format bump, host release.

  **Phase 2 -- window side cling. 36 actions. SMALL, once Phase 1 exists.** `ClimbIEWall`, `HoldOntoIEWall`.
  A window's left/right edge is just a wall whose x comes from `GetWindowRect` instead of the screen, and
  clinging is the ABSENCE of `<gravity>` -- the exact mechanism the wall/ceiling region already uses. Mostly
  retargeting the existing wall region.

  **Phase 3 -- window underside. 60 actions. LARGE, and this is the part that deserves its own piece.**
  `WalkAlongIECeiling`, `ClimbIEBottom`, `CrawlAlongIECeiling`, `DashIeCeilingLeftEdgeFromJump`. Genuinely
  new detection: nothing today tests "hit the bottom of a window from below", because `FallDetect` only
  looks for window TOPS to land on.
  **The risk I originally attached to the whole feature belongs HERE.** Window tracking is the most fragile
  part of the physics (it already carries a "rejects collapsed rectangles" invariant), and an underside
  contact multiplies the states that must behave when a window moves, minimises or closes mid-animation.
  Discriminating a flag the engine already computes carries none of that.

#### Sequencing, cheapest first

> **ALL SHIPPED 2026-08-28** (Phase 0 → E). Left below as written, with a ✅ and a note on each, because
> what the estimates got wrong is the useful part. Summary of the corrections:
>
> - **Phase C's 184-action justification was wrong.** All 392 `activeIE` actions across the 12 desktop
>   skins carry ZERO sprites — they are `Sequence`/`Select` wrappers choreographing Walk, Stand, Sit,
>   Jumping and GrabCeiling ("walk to a point 100-400px right of the window's left edge, then sit"). And no
>   converted companion carried a window edge at all; all 955 belonged to the hand-authored sheep. C on its own
>   shipped nothing a user could see.
> - **What D and E actually bought is not source fidelity.** It is that every converted companion already ships
>   wall and ceiling art that could only ever be used at the two SCREEN edges, and a window has four more.
>   All 31 gained them, not the 13 `activeIE` predicted.
> - **Phase B was 8 actions across 8 companions, not ~18 across 13.** The larger figure counted moving and
>   composite cursor actions that are chases, not gazes.
> - **Phase 0 was the prerequisite it was billed as**, and Phase E did become worth building once it landed.

- ✅ **PHASE 0 — JUMPS. 81 occurrences across 27 companions. CONVERTER-ONLY. Do this before anything else.**
  Found by asking what a window underside would actually buy (2026-08-28), and it turned out to be the
  broadest and cheapest item on this entire list — more companions than `activeIE`'s 13.
  `jumping` (15 companions), `jump_up_left` / `jump_up_right` (10 each), `Resisting` (12), `PullUpShimeji2` (6),
  `Launching` (3), plus the Japanese ジャンプ / 抵抗する.

  **The format and the engine already do this.** yellow_sheep and blue_sheep each carry 22 animations with
  an upward start velocity. Nothing needs adding. The ONLY reason converted companions never jump is a converter
  guard in `IsFloorAction`, which rejects any pose with `VelY < 0` because an unbounded upward velocity on
  the floor would launch the companion off the top of the screen.

  **Work:** admit upward-velocity floor actions when the arc can be BOUNDED — emit start upward, end
  downward, and keep `<gravity>` so the companion arcs back — instead of rejecting the family outright. Clamp the
  launch velocity so a pathological `Launching` cannot fling the companion off-screen; the engine's existing
  `bLeavingScreen` path is the backstop. No format change, no engine change, no host release, ships through
  the catalog like any other companion content.

  **Why it is first:** widest reach, lowest cost, and it is a hard PREREQUISITE for Phase E (below).

  > **✅ FINISHED 2026-08-31 — "bounded" was not enough, and a live report is what showed it.** The maintainer
  > watched Hornet jump and said she seemed to land in a sit pose. She did not (the graph went
  > `turn` → 9.4s of `Stand` → a ~30% chance of a sit), but the report was right about the symptom: there was
  > **no landing at all**, and measuring the shipped corpus turned up three more defects the acceptance bar
  > could never have caught, because every one of them produces a valid, reachable, round-tripping companion.
  >
  > - **The height was an accident of the STEP COUNT, not of the launch velocity.** With a linear start→end
  >   ramp the rise is roughly `a²(N-1)/(2(a+b))`, so clamping `a` fixes nothing while `N` comes from the
  >   source. Replaying the engine's interpolation over the 32 shipped jumps: **16 peaked under 20px** (a
  >   twitch) and **16 at 72px** (a fling, `MaxLocoRepeats` padding 3 frames to 21 steps). Nothing between.
  >   Fixed by making the PEAK the invariant and solving the launch for it (`SolveJumpLaunchY`), with a
  >   jump-specific repeat budget instead of the walk budget.
  > - **The interval was inherited, and one source ramped it 80ms → 4000ms.** Hornet's Grapple4 hung
  >   motionless 12px off the ground for two of its three steps. An arc must not change pace: flat now.
  > - **The `65%` locomotion self-edge on a jump was dead code.** The taskbar border fires long before the
  >   sequence ends (12 steps of 28 on Grapple1), so a converted companion could never chain hops. Re-jumping had to
  >   move to the LANDING edge, where the sheep has it at weight 30.
  > - **The horizontal velocity was passed through too, and fixing the arc EXPOSED it.** Grapple4 dashes at
  >   -100px/tick; once the arc lasted a proper 15 steps it crossed 1500px, so 16 of 18 jumps ended at a side
  >   border and the new landing set almost never fired. Capped at yellow_sheep's own 150px span.
  >
  > Shape is now the sheep's: solved arc → `fall` if the arc outlives the drop → a landing weighted toward
  > re-jumping and running. Hornet went from 30-of-31 landings into `turn` to 18-of-26 into motion, and now
  > chains hops. Two actions that only LOOKED like jumps (Grapple1 and `fly`, both at -5) are flattened rather
  > than dropped, and reported. Shipped to the 25 affected companions by the **`rejump`** migration, not a
  > re-conversion: no new sprite frame is involved, so 25 sheets would have been regenerated to identical
  > pixels and Hornet's hand-edited frame swap would have been wiped. Header format 1.2 → 1.3.
  >
  > **The lesson worth keeping:** the acceptance bar (valid + round-trips + reachable) is a bar on the GRAPH,
  > and every one of these was a bar on the NUMBERS. Reachability proved the jump could play; nothing proved it
  > looked like a jump. Where a converter synthesises a physical quantity, assert the quantity.

*(The ⬜ and ⚠️ items interleaved through the rest of this section were open when this entry was
written; where each went is worth being precise about, because this pointer had already gone stale
once by naming items that were nowhere. **Still open in [`../BACKLOG.md`](../BACKLOG.md):** the
unique-tray-icon convention and the blank-frame gate. (The 1px sprite line was listed here too
until 2026-09-21, when it turned out to have been FIXED by `bf983ff2f` on the same day it was
filed — a later commit than the one that filed it. This pointer had gone stale in exactly the
way its own sentence warns about.) **Closed by decision and now in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md):** `totalCount` is
do-not-build, and the live-value ABI gap is noted rather than scheduled. **`ChaseMouse` /
`ChaseMouse2`** — the only item on the phase list never built — is in [`BLOCKED.md`](BLOCKED.md),
because what it needs first is a judgement call rather than code. **Gone from the backlog, and in git
only:** the unreachable screen ceiling and the two jump-arc measurements went in `143e389`, the
3168→860-line restructure, as entries whose open text was already superseded elsewhere in the file;
the orphan `RandomDrop` trio was deleted for real in `79ddfd3` — not quite unreferenced, since
`AiEngineProbe`'s clamp assertion had been using the fields as a stand-in. The `RandomDrop` thread is
also recorded in [`HISTORY-pre-1.0.0.md`](HISTORY-pre-1.0.0.md).)*

---

Ordered by cost, not by action count. **A and B are cursor work and are cheaper than any of the window
phases**, so they go first even though the window work has 6x the actions. A needs no format change at all;
B introduces one new sequence action, which is a far smaller precedent than new `only=` values. Both deliver
something a user notices immediately (the companion reacting to their mouse) for a fraction of C's work.

A and B can ship in one host release; A alone would not need one, but it may as well ride along.

- ✅ **PHASE A — drag reactions. ~26 actions, 12 companions. CONVERTER-ONLY, no format change, lowest risk on this
  whole list.** `Pinched`, `Thrown`, and the Japanese equivalents (投げられる / つままれる). These fire while
  the cursor is holding the companion, and the host ALREADY knows that: `FormCompanion.IsDragging`, the `drag` magic
  animation, and `EndDrag`. The condition is answerable today, so the work is mapping the family onto the
  existing drag path instead of emitting them as unconditional floor spokes. Biggest cursor slice, cheapest
  fix, and it needs no engine change to land.

- ✅ **PHASE B — gaze. ~18 actions, 13 companions. ONE new sequence action. Self-contained.**
  *(Shipped as 8 animations across 8 companions. The ~18/13 figure counted moving and composite cursor actions,
  which are chases. Two things the estimate missed: the gaze also had to be added to the sprite-sheet
  compositor, or its frames were never drawn and the spoke was dropped for having none; and the variant to
  emit is the UNCONDITIONAL fallback, not `Animations[0]`, which across all seven skins is "pointer near
  the top of the screen" and would have pinned every companion permanently craning upward.)*
  `SitAndFaceMouse`, `SitAndLookAtMouse` (+ 座ってマウスのほうを見る / 座ってマウスを見上げる). Needs only a
  BINARY test: is the cursor left or right of the companion. The engine already has `IsMovingLeft` and the mirror,
  and the format already has a sequence action that flips — `flip`, which the synthetic `turn` uses. So this
  is one more action of exactly that shape, `faceCursor`, setting facing from the cursor's side on entry. No
  steering, no new movement mode, no border work, and no new `only=` value.
  Today these animations DO convert and their frames DO play; what is lost is the aiming, so the companion sits and
  looks somewhere arbitrary. That is the whole gap, and it closes with one sequence action.

- ✅ **PHASE C — discriminate the window edge. 184 actions. MODEST.** (Detail above: the three detections
  already exist and already know which edge was hit.)
  *(Modest was right; the 184 was not. See the correction at the top of this section. Shipped as
  `window-left` / `window-right` / `window-top` `only=` values with `window` kept as the wildcard, so the
  955 window edges in the hand-authored companions are untouched. Ships nothing observable on its own — it is
  the vocabulary D and E needed.)*

- ✅ **PHASE D — window side cling. 36 actions. SMALL once C exists.**
  *(Not small. The host's `hwndWindow` means "standing on the TOP" everywhere it is read — `CheckTopWindow`
  compares candidates against `rctO.Top`, `FollowWindow` re-pins to the top — so the grip needed its own
  state, its own release conditions, and `hwndWindow` had to become a property that clears it, because nine
  sites drop that handle for their own reasons. The opt-in is an EXACT match on the discriminator, never a
  bit test: a bit test would have recruited all 955 legacy `only="window"` edges into the behaviour.)*

- ✅ **PHASE E — window underside. 60 actions. LARGE, and BLOCKED ON PHASE 0. Re-evaluate before building.**
  *(Re-scored after Phase 0 and built. `RiseDetect` is a separate walk from `FallDetect`, not a parameter on
  it: opposite edge, opposite crossing direction, and a different z-order question, since a window in front
  of the companion does not stop it being underneath. The trap the estimate did not see: a maximised window's
  bottom edge sits on the work area, directly over a companion on the taskbar, so without a clearance test the companion
  grabs the underside on the first tick of every jump it makes.)*

  <details><summary>Original estimate, kept for the record</summary>
  `WalkAlongIECeiling`, `ClimbIEBottom`, `CrawlAlongIECeiling`, `DashIeCeilingLeftEdgeFromJump`.

  **Every entry point is a jump.** `DashIeCeilingLeftEdgeFromJump` / `...RightEdgeFromJump` (12 companions each,
  plus 2 more) are how a Shimeji REACHES a window's underside: it jumps up and catches it. The
  `...AlongIECeiling` actions are only the traversal once already hanging there. So without Phase 0 this
  phase builds hanging logic the companion has no way to arrive at — 60 actions that convert and can never play.

  Unlike the screen ceiling, which is reached by climbing a wall the companion is already touching, a window
  underside floats in mid-screen with nothing beneath it to climb. Phase D's side-cling does not help: that
  climbs UP a window's side to its top, not around to its underside.

  **So: do Phase 0, then re-score this.** Once the companion can jump, these 60 become reachable and their value
  goes up; until then the honest answer is that this phase buys nothing. This is also where the real risk
  sits — window tracking already carries a "rejects collapsed rectangles" invariant, and an underside
  contact multiplies the states that must behave when a window moves, minimises or closes mid-animation.
  </details>

  *(That last paragraph was right. The grip re-reads the window rect every tick and releases on a
  degenerate one, which is exactly what a minimised window reports.)*
- ✅ **DONE (blinkingled 1.0.2, 2026-08-28) — SIXTH catalog module, Blinking LED.** A port of the
  standalone BlinkingLED tray app: blinks the keyboard's Scroll Lock light on a two-phase timer via Win32
  `SendInput`, six rate presets at their original durations, tray toggle plus a rate submenu. Needed NO host
  release and NO new permission: the module P/Invokes `SendInput` itself so nothing goes through the host,
  and it declares only Speech + Storage. Worth knowing what the port actually deleted: the tray plumbing,
  options window, config file, single-instance guard and start-with-Windows were most of the original's
  ~1000 lines, and every one of them is supplied by being a module.

- ✅ **DONE (aibrain 1.2.3) — "Idle commentary" is gone, and the duplication with it.** The label lied:
  there is no `GetLastInputInfo` anywhere in the repo, so the loop gated on SCREEN CHANGE, not idleness.
  Rather than rename it, the whole timer and its three settings (Idle commentary / min / max) were removed
  and unprompted commentary now rides the host's global "Randomly drop a fortune / insight" schedule via
  the drop responder. One control, one schedule. The Ask hotkey stays, being the only trigger the module
  genuinely owns. **The screen-change gate did NOT survive**: the drop responder must answer synchronously
  (its bool is what lets Fortunes take the tick), and the comparison is async, so keeping it meant a
  background sampler, i.e. the timer we were deleting. On a static screen the companion now comments anyway;
  `AiBrain.ScreenChanged` is kept, unused and labelled, as the primitive for a future "only when something
  changed" option.
- ✅ **DONE (aibrain 1.2.3) — the two trigger groups no longer overlap**, because there is only one left.
  `_lastInteractionUtc` survives as the guard that actually earns its keep: `OnDrop` declines when the AI
  spoke in the last 30s, so a hotkey ask landing just before a drop yields a fortune instead of two model
  answers back to back. Declining beats going silent, because the responder chain falls through to Fortunes.
- ✅ **DONE (aibrain 1.2.3) — OCR scratch files are swept.** Only the Tesseract path writes a screenshot to
  disk (the vision image is in-memory base64; Windows OCR is memory-only). It was deleted in a `finally`,
  which covers the normal and cancelled paths but not the TIMEOUT path: the process tree is killed and the
  delete runs immediately after, so a child still dying holds the handle, `File.Delete` throws and the
  `catch` swallows it. Full screenshots, so repeated timeouts leaked megabytes. Now swept on the next call
  at an hour old, same reasoning as `SelfTestScratch`.

Fortune Sheep is feature-complete — Phases **A–C** below all shipped (bundled corpus + poke-escalation,
offline bge-small **smart fortunes**, and the OpenAI-compatible multi-provider **AI brain** behind a
default-off master switch + tray Load/Unload + DPAPI keys). A pre-release **cleanup pass** landed
2026-07-29 (dead-code trim, correctness fixes incl. the sound self-mute, .NET 4.8 retarget, CI/release
workflows — see [`handoff.md`](../handoff.md)). **v1.0.1 shipped 2026-08-04** via a lean hobby-grade CI
(the never-green enterprise gate/SBOM/signing/rights pipeline was stripped, ~50 scripts deleted);
releasing is now `git tag vX.Y.Z` (see [`docs/RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md)).

- ✅ **DONE (1.4.6) — `modules/PetStudio` is PUBLISHED** (Companion Studio 1.1.0). Grew from a validator into a
  three-column authoring window: an editable XML pane (debounced re-analyze + atomic save) feeding
  preview/install, a colour-coded reachability map with clickable legend filters, and a detail panel rendering
  the selected animation's real sprite frames with playback plus its outgoing transitions. Its Open dialog
  defaults to the companion library (the additive `ICompanionManager.CompanionsDirectory` that moved the host version) and
  remembers the last folder browsed to. Blank transparent frames and orphaned-but-complete animations now
  explain themselves instead of looking broken. It still **source-links** the host's parser, validator and
  `AnimationReachability`; `--petstudio-selftest` pins that the module's verdict and `CompanionXmlValidator`'s agree
  on every fixture, and now also that the map's dead set equals `AnimationReachability.FindUnreachable`.

---

### ✅ DONE (2026-09-01, petstudio 1.5.0) — Behaviour debugger: drive a live pet's animations by hand

Shipped as Companion Studio's behaviour timeline: drag animations from the reachability map into a chain,
colour-coded by whether the companion's own graph offers each join, with a per-step repeat count, run on a
throwaway companion whose animations are cloned and wired nose-to-tail — so the ENGINE runs the chain with its own
timing and physics rather than a sequencer guessing durations. Still untested end-to-end: the Run button has
no automated coverage (there is no way to drive the tray from a test), which is recorded below.

Original request follows.

**A debug window that sends animation commands to any live companion, so a behaviour can be watched on demand
instead of waited for.** Build a chain of that companion's actions by drag and drop, colour-coded by whether each
step is a transition the companion's own graph actually offers or one we are forcing for the test, then trigger the
chain, optionally N times over ("10x jump back to back").

**Why this is worth doing, from the session that needed it.** Fixing the jump landing (PHASE 0, above) needed
three separate workarounds because there is no way to make a companion do something:

- The arc had to be verified by re-implementing the engine's interpolation in a throwaway script and
  replaying it over the emitted XML. That is a *model* of the engine, not the engine, and its fidelity was
  never checked against the real thing.
- Watching it live meant cranking a copy of the companion's hub weights to ~99% jump in an isolated
  `DESKTOP_AI_COMPANION_DATA_ROOT`. So what got watched was a modified companion.
- Hornet jumps roughly **once every three to five minutes** at her real weights, which makes "just watch it"
  useless as a verification step. Landing behaviour is a distribution over weighted edges: 26 samples took 2.3
  simulated hours to collect. A trigger button collects them in a minute.

**Most of it needs no host change.** `IHost.TryPlayAnimation(ICompanion, name)` and `IHost.PlayAnimationAll(...)`
already exist (`PluginApi.cs:425,428`, wired in `CompanionHost.cs:216,231`, and `FormCompanion.TryPlayAnimation` at
`FormCompanion.cs:2359`); AiBrain and Reminder both use them. `ICompanionManager.TryReadTypeXml` already lets a module
read a live companion type's XML, which is where the animation list and the edge set come from. **So this belongs in
Companion Studio**, which already source-links the converter engine, `Xml.cs` and the validator, and already has a
window — no host release, ships through the catalog.

**The colour coding is the interesting half, and it is free.** "Natural" vs "artificial" is exactly the edge
set the emitted XML already carries: a step is natural if the previous animation lists it under `<next>`
(sequence end), `<border>` or `<gravity>`, and the badge should say WHICH, because they are not
interchangeable. Three shades, not two: sequence-end, border-only (the companion must be touching something), and
forced. Border-only matters more than it sounds — see the trap below.

**The one part that does need thought: knowing when an animation has finished.** Nothing in the ABI reports
it, so a chain has to either wait a computed duration or gain a new callback.

> **Do not compute the duration as the declared sequence length. That is the trap this feature exists to
> expose.** A jump does not end at its sequence end; it ends when it hits the taskbar, which on the old
> Grapple1 was step 12 of 28 — 16 steps never played, and 57% of the declared duration never elapsed. Any
> border-terminated animation (jump, fall, wall climb) behaves this way. A duration-based sequencer would fire
> the next step while the previous one was still running and quietly produce a different chain than the one on
> screen, which is worse than not having the tool.
>
> Two honest options: (a) poll the companion's current animation through a small read-only ABI addition
> (`ICompanion.CurrentAnimationName`) and advance on change, which needs a host release but is a two-line one; or
> (b) fire the chain one step at a time from a manual "next" button and make the automatic N-times mode wait
> on (a). Option (a) is the one worth having, and it is also what would let the window show a live trace of
> what a companion is doing on its own, which is the other thing this session had no way to see.

**Also worth putting in the same window, since the data is already there:** the reachability report and the
hub weights, so "this animation plays once every 54 minutes" is visible rather than something that has to be
simulated. The rarest-animation number has already been a shipped bug twice.

### ✅ DONE (2026-09-01, aibrain 1.3.0 + 1.4.0, host 1.9.9) — AI Brain: give the user back their VRAM

Both halves shipped, and BOTH changed shape on review:

* **Residency** became ONE setting, not two. The first attempt was an eject-after-N-seconds field beside the
  existing "Preload model on launch"; those can contradict each other (preload pins keep_alive to 10m), so the
  pane needed a paragraph explaining the interaction. Replaced by a single "Model residency" choice — unload
  after each remark (the default) / keep loaded / leave it to Ollama. A single choice cannot disagree with
  itself and needs no conditional UI. That merge also exposed a latent bug: -1 had been used as the "send
  nothing" sentinel, but -1 is a real instruction to Ollama meaning "resident for ever".
* **The pane states fact, not a documented default.** It reads GET /api/ps and reports what is resident now
  (model, GB, seconds to eviction). The documented default is 5 minutes, but OLLAMA_KEEP_ALIVE overrides it
  machine-wide, so printing it would be wrong on exactly the tuned machines.
* **Fullscreen stand-down** needed the ABI gap below closing: IHost.IsFullscreenActive + FullscreenChanged
  (host 1.9.9), exposing the existing FullscreenScan rather than adding a second detector. The spec gained a
  step the original plan missed — it EVICTS what is already resident on detection, because a model loaded
  before the game started is not helped by declining to load.

Original request follows.

Two settings, same motive: a local model sitting in VRAM between quips is a cost the user did not agree to,
and on a gaming machine it is a risk rather than a cost.

**1. "Unload the model N seconds after a quip", with the default shown.**

The quip path sends **no `keep_alive` at all** (`modules/AiBrain/engine/OllamaClient.cs`, the `/api/chat`
payload), so Ollama's own default applies and the model sits in VRAM after every remark.

> **The default is 5 minutes, not 30.** Confirmed against Ollama's own FAQ, not from memory: "By default,
> Ollama keeps models in memory for 5 minutes." `keep_alive` takes a duration string, a number of seconds, `0`
> to unload as soon as the response is done, or a negative value to keep it resident indefinitely.

**Do not hardcode "5 minutes" in the label**, because it can be wrong on the user's own machine:
`OLLAMA_KEEP_ALIVE` sets a server-wide default that overrides it. `GET /api/ps` returns `expires_at`,
`size_vram` and `context_length` per running model, which the module does not call today. Showing the LIVE
residency and VRAM figure in the pane beats claiming a default, and it is the honest version of what was asked
for ("the text should say whatever the default is").

**Implementation is one field, not a timer.** Put `keep_alive: <seconds>` on the chat request. Ollama then
evicts N seconds after the response with no further traffic, and it still evicts if the app is closed in the
meantime. The alternative (fire the existing `AiBrain.UnloadAsync` from a timer N seconds later) needs a timer,
races with a second quip arriving inside the window, and leaves the model resident if the app exits first.
`UnloadAsync` already exists and already sends `keep_alive: 0`, so keep it for the explicit "unload now"
button and do not build the chain on it.

**Two things the pane has to say, or the setting will read as broken.** A short `keep_alive` and the existing
**"warm up on launch"** setting actively fight each other: `WarmUpAsync` pins `keep_alive` to `10m`, so a
warmed model outlives a 5-second eject setting until the next quip re-stamps it. And the reload cost is real
and is paid per quip, so the pane should state it rather than let the user discover it as lag.

**2. "Don't load a model while a fullscreen app is running" (fall back to fortunes).**

The reasoning is sound and it is a crash risk, not a politeness one: a model claiming several GB of VRAM while
a game already owns it can take the game down.

Both halves already exist and only need joining:

- **The detector is built and tested.** `FullscreenScan.BlockedMonitors` plus
  `DesktopGeometry.IsFullscreenOnMonitor` is what already stops a companion covering a fullscreen window;
  `StartUp.CheckFullScreen` polls it every 300ms and `--fullscreen-selftest` covers it. Note it tests
  *fullscreen*, not *maximised*: a maximised window leaves the taskbar visible and does not count, which is
  the behaviour wanted here too (an alt-tabbed game usually still owns its VRAM, so consider whether the
  predicate should be "fullscreen" or "a fullscreen window exists on any monitor, foreground or not").
- **The fallback path already exists.** The unprompted-remark responder returns a bool, and declining already
  means a local fortune speaks instead (`modules/AiBrain/AiBrainModule.cs`, the drop responder). So the change
  is an early `return false`, not a new code path.

**The one real cost is the ABI.** `IHost` exposes `IsDarkTheme` but no fullscreen predicate, so a module
cannot ask. The options are a small additive `IHost.IsFullscreenActive` (needs a host release and a
`MinHostVersion` bump on the module, the same pattern `CompanionsDirectory` at 1.4.6 and `TryReadTypeXml` at 1.8.0
used) or the module re-implementing `EnumWindows` itself. **Prefer the ABI addition:** duplicating it would put
a second implementation of one policy in the tree, which is the thing source-linking exists to prevent, and
the host's copy is the one with the self-test.

Worth pairing with the eject setting in the same release, since both are "the model should not be resident
when I am not being quipped at" and they share a pane.

### ✅ DONE (2026-09-01, v1.9.10) — the launch update check blinded a fresh install for 24 hours

Shipped in v1.9.8 and reported the same day: closed 1.9.8, reopened, no flag for 1.9.9. The app was correct;
the design was not. The check stamps "I looked" even when the answer is "nothing newer" (right — an offline
machine must back off), but the interval was a DAY, and the first check after ANY install is negative because
you just installed the newest build. So every fresh install went blind for its first 24h — the exact window in
which someone restarts and expects to be told.

Interval is now **one hour** (it bounds network traffic when the answer is "no"; it was never a claim about
freshness), plus a **refresh when Preferences opens** on a 1-minute floor — the footer is the only surface the
answer ever appears on, and it is the only thing that lets a long-running instance notice at all, since a
process left open for days never re-runs its launch check.

Four mutations, all firing, the first restoring the reported bug exactly.

**Carries a known limitation:** an install on 1.9.8 or 1.9.9 still has the old 24h logic baked in, so this
improves future updates rather than the one it announces. Clearing `appUpdateLastCheckUtc` in `settings.json`
with the app closed makes an older build re-check immediately.

### ✅ DONE (2026-09-02, v1.9.11 → v1.9.13) — the fullscreen, monitor and scaling round

Four smoke-test reports from the user, four fixes, four releases in one morning.

- **v1.9.11** — a hidden companion could respawn back over a fullscreen game and stay there. The hide was LATCHED
  behind `!_fullscreenHidden`, so it ran once per fullscreen transition; anything that made a companion visible
  afterwards (respawn, a spawned child, `spawn_ship`'s UFO) won permanently. Enforcement now runs on every
  scan, and `Play()`, the child show path and the drag re-topmost path each consult the current state.
- **v1.9.12** — pin a companion to one monitor (`PetMonitors` in settings, a per-companion row in the Companions pane that
  only appears with 2+ screens), and relabel "allow multiple screens", which never meant traversal.
- **v1.9.13** — two bugs in one commit:
  - A small companion played its walk cycle **on the spot**. `ScaleD` rounds a scaled velocity to an int, so a walk
    of -2 px/step at 25% is -0.5, and banker's rounding makes that exactly 0. Reported on a 25% Luffy, but it
    hit any companion whose walk is 1-2 px/step, which is most of them. `ScalePolicy.ScaleVelocity` now keeps the
    sign and floors the magnitude at one pixel. Zero still stays zero, so a still pose is never given motion.
  - A companion pinned to monitor 2 **spawned on monitor 1**, an ordering bug in v1.9.12's own code:
    `AddSheepCore` calls `Play()` inside its initialize callback and registers the companion only afterwards, so
    `PinnedDisplay`'s registry lookup missed and fell back to the ACTIVE companion's id. It reads
    `FormCompanion.PetTypeId` now, which is populated before the form is constructed.

**The guard gap worth remembering:** `ScaleVelocity` was unit-tested and correct, and the first mutation
sweep still came back SILENT for "the walk X velocity goes back through ScaleD" — nothing asserted
`Animations.cs` actually CALLED it. A correct function nobody wires up, for the second time in two sessions.
The invariant's first form was also too loose: it matched one `ScaleD(...UnscaledOffsetY)` and passed while
the other had already been switched, so it now names both offsets and asserts the ABSENCE of `ScaleVelocity`
on either.

### ✅ DONE (2026-09-03, RELEASED as v1.9.16) — the tray icon a fresh install could not show

From the v1.9.15 smoke report: "on a fresh install, the companion is there, there is NO tray icon."

The icon was registered, working, and clickable the whole time — sitting in the Windows 11 hidden-icons
flyout as one of thirty. Windows files every tray icon under `HKCU\Control Panel\NotifyIconSettings` and
hides any entry whose `IsPromoted` value is **absent**, which is the state of every brand-new install. There
is no API for an app to promote its own icon, so `TrayPromotion` writes that value directly, **only when it
is absent**: Windows writes `0` when the user drags the icon back into the flyout, so absent means "never
chose" while `0` means "hidden on purpose" and has to stand. That makes it self-limiting and needs no
setting of its own. HKCU, no elevation, and the shell honours it live.

Same bug's second half: `SetIcon` assigned `ni.Icon` before `ni.Text`. WinForms only issues the `NIM_ADD`
once an icon exists, and Windows permanently caches the tooltip from that first ADD — so every companion was
labelled "eSheep Desktop Pet" forever, which is exactly what a user reads when scanning the flyout for their
companion. The order is now an asserted invariant, compared by POSITION rather than presence, because both
statements are there either way.

Path matching is exact on purpose: the development machine held eight `NotifyIconSettings` entries whose
executable is named `DesktopAICompanion.exe`, and a filename match would promote another copy's icon.

**Smoke test A4 was "the tray icon is there and its menu opens" — which this bug passes.** Rewritten to
require the VISIBLE tray, with A5 for the label and a pointer from K4, since an install is the one path that
creates a brand-new Windows entry.

### ✅ DONE (2026-09-02, RELEASED as v1.9.15) — the in-flight batch: installer, update checks, companion reload, signing

Five threads closed in one pass, held back from a release until all of them were resolved.

- **Installer.** A "clear all settings and modules" checkbox (off by default, driving
  `DesktopAICompanion.exe --factory-reset`), `util:CloseApplication` so a running companion is closed rather than
  prompted about, launch-on-finish ticked by default, a working **Repair**, and the sidebar given the light
  content panel WixUI's layout assumes. 19 assertions in `packaging/Test-MsiSurface.ps1` now run inside
  every installer build, and `-UpgradeCodeOverride` + `-ProductNameSuffix` produce a side-by-side test MSI
  so the UI can be exercised on a machine already running the shipped build. **Verified interactively.**
- **The files-in-use prompt was an APP bug.** `Application.Run()` was called with no main form, so the loop
  had nothing that could end it: Restart Manager asked, got nothing, and had already closed the windows it
  could reach — taking the tray icon with them and leaving companions on screen with no way to quit. Measured on
  the installed layout with 18 module DLLs loaded: shipped build STILL RUNNING after 32s, fixed build exits
  in 316ms. `util:CloseApplication` is kept as the belt to that braces, since it cannot beat the prompt
  itself (it runs at sequence 3999; the prompt is raised at `InstallValidate` 1400, and a deferred action
  cannot run before `InstallInitialize` 1500).
- **Weekly update checks for modules and companions**, surfaced when a pane opens. Both panes already rendered
  updates correctly and failed only because their catalog was null on open. Fixed two bugs on the way: the
  module check was armed inside the module `try/catch` and behind `loadedModules > 0`, and it seeded its
  stamp on a fresh install WITHOUT checking, so a new install stayed blind for a month.
  `ModuleUpdateSchedule` is retired. Three `catalog.json` downloads collapsed to one shared copy.
- **A companion on screen reloads when its skin updates.** The naive remove-then-add respawns the OLD skin,
  silently, because `KillSheep` frees the slot immediately while `registry.Decrement` waits on `FormClosed`,
  so the cached parse is still there. `CompanionTypeRegistry.Add` displaces it safely. The ACTIVE companion asks for a
  restart instead, deliberately: its live definition is in settings.json, not the library folder.
- **Signing scaffolding, inert.** Opt-in on a thumbprint at both entry points, so a normal build is
  byte-identical to one from before it existed. The MSI signature has exactly one legal position (after
  `Normalize-MsiDeterminism`, which refuses to run on a signed MSI, and before the hash seal). CI imports
  from a secret, warns and continues unsigned when there is none, and scrubs the key under `if: always()`.
  Smoke-tested with a real certificate then rebuilt unsigned.

**The recurring lesson from this batch, four separate times:** an absence check in
`runtime-hardening-selftest.ps1` that matches a bare identifier gets defeated by a COMMENT describing the
very thing it forbids. `Application.Run()`, `LoadNewXMLFromString`, `Invoke-Signtool.ps1` and a
`TerminateProcess` value all did it. Assert the CODE form (with its semicolon, its parenthesis, its
surrounding call text), never the name. A second, cheaper lesson: a mutation that only edits a comment
reports SILENT and is indistinguishable from a missing guard.

---

## ✅ DONE (2026-09-10, tagged v1.0.0) — the fortune library, the licence, and the inherited-docs cull

Reactive session: every item started as something the maintainer noticed in the shipped UI or repo, not
as a filed backlog item. Recorded because several of the fixes were guards that should have caught the
problem and did not.

- **Built-in corpus cut from 26 sources / 10,310 lines to 2 / 3,225** — Classic Fortunes (431) and Dad
  Jokes (2,794). The trim could not be a delete: six sources existed ONLY in the corpus with no pack
  (`quotable` 2,109, `cleanjokes` 1,588, `godin` 401, `SimpsonsChalkboard` 365, `activists` 357,
  `BibleAbridged` 48), and nine more had packs that were not supersets of the built-in slice, so 55
  further lines would have gone too. All exported/backfilled; the migration verified all 9,879 departing
  lines were reachable in a pack before writing anything.
- **Pack categories regrouped 12 → 7.** Classic Fortunes sat under "Comedy & One-liners" while Fortune
  Cookies sat two categories away; they are now together in "Fortunes & Wisdom". Three old categories
  described tone rather than subject ("Spicy", and the clean/mature TV split) and duplicated the
  per-fortune content-level filter that already exists; three more were a single source each. NSFW stays
  separate as a deliberate exception: it is a safety boundary, not a genre.
- **A licence grant that never existed, removed 165 times.** Every pack advertised
  `LicenseRef-DesktopPet-Community` in the catalog. That identifier names the pre-rename product and its
  licence text exists nowhere, so it granted nothing — while asserting a grant over exactly the material
  `THIRD_PARTY_NOTICES.md` lists as a redistribution blocker. Now `NOASSERTION`, and declared **once** at
  the catalog root instead of copied onto all 158 pack entries (`catalog.json` lost 157 lines). A pack may
  still override it, so a differently-licensed pack needs no schema change.
- **629 files / 6.6 MB of inherited documentation deleted.** `docs/html/` documented `DesktopPet.exe`,
  `DesktopPet.Form` and `DesktopPet.Tools` — the upstream codebase. `FormCompanion`, the current main
  form type, appeared in **0 of 399** files. Three different `Documentation.chm` copies existed. Also the
  inherited Jekyll website, which had already been relabelled an archive and was never served (Pages is
  not enabled). Removing it retired the Ms-PL licence section too, which existed only to cover
  `docs/SearchHelp.aspx` and the Sandcastle branding scripts.
- **`build-corpus.sh` could not reproduce its own output and would have destroyed it.** It built schema v1
  from a pinned JKirchartz clone; the committed corpus is v2, and the topic/genre columns came from a
  labelling pass whose store is gitignored and gone. It is now an assembler over inputs that exist as
  labelled v2 data, with a `--check` mode that reproduces the committed file byte for byte. Classic
  Fortunes moved to `src/Fortunes/sources/fortunes.tsv` so the corpus has a real input instead of being
  its own source. Mutation-tested 4/4 FIRED.
- **Select all / Select none restored** on the installed-pack and genre lists. The pre-1.0.0 Options tab
  had them; the ListCard rewrite kept them only on "Available online". With 158 packs the absence bit
  hardest exactly when it mattered. Both cards are `DeferChanges`, so the actions stage like an ordinary
  tick and a bulk change still costs one settings write and one engine rebuild at Apply.
- **Text option rows stretched to the row height.** `BuildRow` is a `DockPanel` with `LastChildFill` and a
  fixed 165px wrapping label, so a two-line label grew the editor with it. `TextBox`/`PasswordBox` now pin
  `VerticalAlignment.Center`, which `CheckBox` and the status rows already did.
- **Phase 6 completed and decoupled from Phase 5.** `bigfnj/desktopPet` deleted, which was the only clean
  clean way to retire author metadata from a public git history. The other three Phase 6 items were already
  true. The plan's own Phase 6 text had been damaged by the rename sweep and named the LIVE data root as
  the thing to delete; corrected before executing.

### Three guards that should have caught these and did not

1. **`--fortunes-selftest` hard-coded a collection name.** It asserted `dadGroup == "Dad Jokes"`, which the
   regrouping invalidated, and CI went red for three pushes before it was noticed. Now asserts the
   property it describes: a curated id resolves somewhere curated, an unknown one falls back to
   "More packs".
2. **`FindAction` resolves a label pane-wide and returns the first match.** Adding "Select all" to two more
   cards silently retargeted the catalog-download test at the installed-packs list. There is now a
   card-scoped overload and the catalog steps name their card.
3. **The staged-tick overlay was missing.** `LoadSourceItems`/`LoadGenreItems` read the saved setting while
   ticks live in `_stagedDisabled` until Apply, so any `ReloadPaneAfter` action would redraw from disk and
   discard them — a bulk button that looked inert. Both loaders now overlay staged state.

### Still stale after this session

- ~~`BACKLOG.md` described "12 named collections" in the embedded `packs/collections.json`.~~ Fixed
  2026-09-10.
- The items in the docs-debt section below are unchanged apart from `Changelog.md`, which was deleted
  outright with the rest of the Jekyll site.

---

## ✅ DONE (2026-09-11): "Show me 5 examples" for the Disposition dropdown (requested 2026-09-10)

Maintainer request: the same affordance Fortunes has, but for the AI persona. Pick a Disposition, press
a button, see five things it would actually say — so the character is judged by its voice rather than
by its name.

> **Shipped in aibrain, verified end to end against a live `gemma3:4b`** by driving the real pane through
> UI Automation, not only by self-test. How the five predicted constraints were answered:
>
> 1. **Slow and cancellable.** Per-sample timeout from a LINKED token, so one stuck generation costs one
>    example rather than the whole audition, plus a whole-run bound. `PaneAction` has no cancel
>    affordance, so "cancellable" here means "cannot run forever"; a real cancel button needs an ABI
>    addition and is not worth one yet. `_auditionRunning` stops an impatient second press queueing 25
>    generations, which the item specifically warned about.
> 2. **Previews the SAVED disposition, and says so in its own output.** Not a compromise that was
>    overlooked: `PaneAction.InvokeAsync` is a `Func<Task<string>>`, so a module *cannot* see an
>    unapplied field value. The item's fear was that previewing the old persona "would look broken", and
>    the fix for that is naming the persona in the header plus "Change the dropdown and hit Apply to
>    audition a different one". Lifting it properly needs an additive ABI member; filed below.
> 3. **No screen — REVISITED 2026-09-11, and the item's advice here was half wrong.** Canned scenes
>    shipped as `DispositionScenes`, phrased exactly as `AskAboutScreenAsync` phrases its context. But
>    the maintainer pushed back that a live screen is the more honest test, and they were right, so
>    there are now TWO buttons. See "Auditioning against the real screen" below for why the item's
>    reasoning ("five near-identical remarks about the same window") was correct about the symptom and
>    wrong about it being unavoidable.
> 4. **Cloud spend.** The existing `CloudDataConsent` gate is inherited via `CreateBrain` rather than
>    reimplemented, and the refusal now states the cost ("sends 5 requests to your provider"); a
>    consented run prints "5 cloud requests" in the header.
> 5. **BUG-002.** Handled, and the assumption behind it was wrong in a useful way. `ChooseModel` does not
>    refuse a missing model, it SUBSTITUTES the first usable one — right for a live turn, a trap for an
>    audition, because the user would blame the character for another model's output. So the audition now
>    carries `ModelUsed` and the substitution advisory out to the pane, not just to the log. A probe
>    assertion pins it; the first version of that assertion expected a refusal and failed, which is how
>    this was found.

### Auditioning against the real screen (added 2026-09-11, at the maintainer's request)

**"5 about my screen"** reads what is actually on screen, once, and asks for five remarks about it. It
is the honest test, because it carries every quirk a real turn has: the capture clamped to the
COMPANION's monitor, the OCR engine that is genuinely installed, the vision downscale. It needs a
companion on screen and says so plainly when there is none, rather than falling back to canned scenes
and answering a different question than the button asked.

**It could not have worked without fixing "don't repeat yourself" first, and that is the real finding.**
The system prompt has always said "Do not repeat anything you have said recently". That sentence was
**INERT**: it was the only occurrence of the idea anywhere in the engine, no recent-remarks list was
ever sent, and each sample is an independent single-turn request. The model therefore had no way to
know what the other four samples said, so five asks about one unchanging screen would have come back
near-identical — exactly what the original item predicted, but for a fixable reason rather than an
inherent one.

`DescribeAlreadySaid` now appends the previous remarks to each prompt, bounded to the last four and
trimmed per remark (a growing verbatim transcript would eventually cost more prefill than the remark it
is trying to vary). Applied to both modes.

Measured on a live `gemma3:4b`, reading the AI Brain options pane itself: one capture
(`rect=1036x813 subject=window uniform=64%`), one OCR pass (`engine=tesseract chars=1216`), five
generations at 5498/3803/419/380/385 ms, and **five distinct remarks** each latching onto a different
detail of the same screen (the module name, the backend row, the model name, the endpoint). The OCR's
own errors show through as well (`Albrain`, `gemma3db Ba`), which is real information about what the
companion actually perceives rather than a defect in the audition.

Two buttons rather than one button plus a mode switch, and that is forced rather than chosen: a saved
"which screen" setting would have to be APPLIED before the button could read it, so ticking a box and
pressing the button would audition the *other* source. See the open ABI item below; mutually exclusive
radio "bubbles" would additionally need a `SettingKind` that does not exist.

*(Three threads this left open — the runaway-emoji defect a live run exposed, the pane that cannot
preview an unapplied dropdown value, and auditioning the whole catalog side by side — are in
[`../BACKLOG.md`](../BACKLOG.md).)*

---

## Original filing (kept for the reasoning)

**The precedent.** `FortunesModule.cs:328` —
`new PaneAction { Label = "Show me 5 examples", InvokeAsync = PreviewFortunesAsync, Group = "Content level" }`
— sits in the same group as the controls it previews. The AI equivalent belongs in `Group = "Persona"`,
next to `new SettingField { Id = "disposition", ... }` at `AiBrainModule.cs:187`. The catalog to sample
from is `Dispositions.All` in `modules/AiBrain/engine/Dispositions.cs` (each entry is `{ Id, Name,
Instruction }`, a complete tone-plus-delivery instruction; default `ted-lasso`).

**Why this is not a copy of the Fortunes one.** That draws five rows from a local corpus: instant, free,
and it cannot fail. This has to run five inferences. That changes five things:

1. **It is slow and cancellable.** Five sequential generations on a 12B local model is not a button
   press, it is a progress bar. Needs a cancel path and a per-sample timeout, and must not block the
   options window.
2. **It must preview the PENDING dropdown value, not the saved one.** The user's whole intent is to
   audition a disposition *before* Apply. A `PaneAction` that reads the stored setting would preview the
   old persona and look broken. This is the same class of bug as the staged-tick overlay fixed in
   Fortunes on 2026-09-10 — the fix there was to overlay pending state rather than read the file, and
   the host will need an equivalent for a pending enum value.
3. **There is no screen to react to.** The runtime prompt is built around a `ScreenContext`, and the
   feature's value is judging *voice*, not accuracy. Sampling against the live screen gives five
   near-identical remarks about the same window. Prefer a small set of canned synthetic contexts
   (a code editor, a video, an empty desktop, a spreadsheet, a browser) so the five samples differ and
   the persona is what varies. Keep them in the module, not in the prompt builder.
4. **On a cloud provider this spends real money and sends data.** Five calls per press, and the user may
   press it repeatedly while comparing characters. Confirm before the first cloud sample, or restrict
   the feature to the local backend, or both. Do not let a persona audition become a silent bill.
5. **It will hit BUG-002.** If the configured model is absent or the backend is down, five failed
   inferences currently produce `null` five times and the button appears to do nothing — exactly the
   fault BUG-002 describes, in a second place. **Depends on** the error-surfacing work in "instrument
   the modules, AI Brain first"; building this first would just add another silent-dots surface.

**Nice-to-have once it works:** sample the whole catalog rather than one entry, so the dropdown can be
chosen by reading voices side by side. That is a bigger UI than a `PaneAction` and should not gate the
simple version.

---

## 🚢 Released: v1.2.6 (2026-09-28)

Host **1.2.6**, cut at the end of the campaign that took `BACKLOG.md` from 72 open items to **0**.
Leak soak PASS before the tag: `SettledGrowth` GDI **0**, USER **1**, handles **-5** (cycle 40 ->
240, bounds 16 each), over **5** settled intervals with medians GDI 0 / USER 0 / handles 4 and 257
churn cycles. Module-window soak PASS with its last segment flat (handles +0, GDI +0, USER +0,
private +1.1 MB, every window collected). Fullscreen stand-down probe PASS 6/6 across 3 monitors.

The soak was run at `-DurationSeconds 120` rather than the default 30. At 30 s on a loaded box it
intermittently publishes fewer than 2 settled samples and throws "Increase -DurationSeconds" -- not
a leak, a sampling floor. Filed.

**User-facing since v1.2.5:**

| Fix | What you would have seen |
|---|---|
| Settings said "saved" over values that had not moved | Five sites, including a future-schema file that blocked every write in silence |
| A gravity respawn continued the tick it had ended | |
| The border warning logged at `warning` for a designed outcome | 36% of a 16-hour diagnostic log was that one line |
| One settings window | A second Options window could open over the first |
| The catalog fetch on pane open | Dropped on every open but the first |
| The per-companion monitor pin | Did nothing at spawn unless "Let companions spawn on any screen" was on -- and that is off by default -- while two doc blocks promised the opposite |
| A module the host cannot run | Was offered for install, downloaded, then refused by the loader with nothing said |
| The audio decode cache | Outlived the sound data it described |

**Modules published alongside** (live via `catalog.json`, no release needed):

| module | version | why it moved |
|---|---|---|
| agentflow | 1.4.10 | a fake CDP server so `Sweep` is tested end to end; `sawPanel` proven; a dead self-test seam removed |
| aibrain | 1.1.12 | a model-cache race; UI saves bounded at 1.5 s instead of 10; the VRAM query off the UI thread; a module-class `SelfTest` |
| petstudio | 1.1.12 | conversion off the UI thread; a second Import no longer deletes the first's files; the `Type="Move"` acceptance bug; `PetEmitter` re-entrancy enforced |
| remembrance | 1.0.15 | the 3 s pane freeze; a stub transcript naming a button that never existed; standalone snapshots finally covered by the 72-hour purge |
| fortunes | 1.0.11 | an "Indexing N fortunes" status that ran for ever when the text engine could not start; a module-class `SelfTest` |

**Checks that could not fail, found and fixed across the campaign:** the `-Encoding` parity check
(iterating an empty command set), `release.yml`'s prune (a success line printed over a prune that
did nothing -- and this release is the first where it reported a real action, "prune: deleted
v1.2.1"), the redirect scan's initialiser blind spot, a `Test-MsiUpgradeSchedule` negative control
that accepted any exception as proof, a phantom jump-clamp assertion passing by one unit with zero
margin, and two guards I wrote myself: a "PASS with no assertions" check whose own `RESULT=PASS`
line satisfied it, and a `CLOSES-WHEN` written backwards so the checker skipped it in silence.

## 🚢 Released: v1.2.7 (2026-10-01)

Host **1.2.7**, the release that ships the 2026-09-29 audit campaign (the section below): 447 verified
findings at `35725396`, then an early regression review (72) and a re-audit of the merged tree (383), every
one dispositioned, `BACKLOG.md` at **0** open items with every closed line moved verbatim to
[`BACKLOG-CLOSED.md`](BACKLOG-CLOSED.md). 195 commits over v1.2.6; 162 source invariants became **422**;
the four mutation harnesses grew to **193 / 435 / 164 / 38** cases and every case fired in the whole runs
before the tag; CoreTests runs **46** groups.

Pre-tag checks on the tagged tree: leak soak PASS with `SettledGrowth` GDI **0**, USER **-1**, handles **-2**
(bounds 16 each) over **3** settled intervals and **122** churn cycles in 40.3 s; module-window soak PASS
(last segment private **-9.8 MB**, every window collected); fullscreen stand-down probe PASS (every
companion hidden **15 ms** after the cover); stand-down A/B of 1.2.6 against 1.2.7 PASS on both arms (10
phases each, 0 failures, medians 6.5 ms / 15 ms off the blocked monitor and 274 ms / 258 ms all hidden);
tray-menu smoke PASS (hidden at one pet, shown at two, invoked); debug-menu smoke PASS. The soak fails by
design while a fullscreen window stands the companion down (its churn pet's bubble is deferred), so it was run
with the desktop clear; the tray smoke fails with a second companion instance alive, so it was run isolated.

**User-facing since v1.2.6** (the four bugs the audit rated high, in `ISSUES-post-1.0.0.md`):

| Fix | What you would have seen |
|---|---|
| BUG-009 Remembrance's stop waited on an event posted to the thread it blocked | "Stop recording" and the exit hung for the full timeout |
| BUG-010 the AiBrain label said vision was for explicit asks only | The drop remark used vision all along; the label and the record now say it applies to every remark, as the owner decided |
| BUG-011 the Scroll Lock blinker's belief drifted from the LED | A refused toggle inverted the cadence; a manual press mid-run did the same; Stop could leave the light on |
| BUG-012 Companion Studio decoded the whole sprite sheet per analyse, on the UI thread | The window froze on every analyse of a large sheet |
| Settings writes coalesce per Apply; the on-disk format is unchanged | Hundreds of synchronous writes on the UI thread became one |
| Every refusal and failed save is said: the Modules pane, the Companions pane, Preferences, Reminder, AiBrain, Fortunes | Silent no-ops became a sentence in the pane |
| The Fortunes engine self-test no longer warms the whole corpus beside the probe | The gate's one all-core, load-sensitive step: 470 CPU-s and up to 636 s under load became 95 CPU-s and 26 to 30 s |

**Modules published alongside** (live via `catalog.json`, no release needed; aibrain declares `MinHostVersion` 1.2.5):

| module | version | why it moved |
|---|---|---|
| agentflow | 1.4.12 | the sweep stops at a press; cards are fingerprinted; paren-less rules and `WebFetch(domain:)` match as the Python harness does; one `Deliver` for both notices |
| aibrain | 1.1.14 | the pane's actions are pending-aware; a refused save leaves the live settings untouched; the cadence of UI saves bounded |
| blinkingled | 1.0.6 | the belief flips only on an accepted toggle, re-syncs from the key, and an enable under Caps Lock is refused and said |
| fortunes | 1.0.12 | bulk actions commit at once; a superseded smart build stops before it constructs; the probe's F145 check waits for the line it counts |
| petstudio | 1.1.18 | the sheet is decoded once per analyse on a pool thread; ENGINE is the runtime's binding; a descent reads FALL; a multi-skin archive is the author's pick |
| reminder | 1.0.7 | a failed settings write is logged, retried and reported; the chime plays with no companion on screen; the Join link disposes its Process |
| remembrance | 1.0.17 | the purge keeps to its own folders; the Ollama pull is bounded and single-flight; a failed Whisper check is not adopted; two snapshots a second keep both files |

**Checks that could not fail, found and fixed:** sixty-three in the first lane alone (`fix/gates`), then the
lanes kept finding each other's: two guards cases went NO-OP when a rewrite moved their target lines, four
agentflow mutants were silenced by the lane's own fixes until its whole run caught them, one hardening case
was silenced by a merge of two label wordings. Each fired again before the tag.

## 🔍 The 2026-09-29 full audit and its fix campaign (2026-09-29 to 2026-10-01)

**What the audit found.** A read-only pass over the whole tree at commit `35725396` (master at v1.2.6,
2026-09-28): the host, the plugin ABI and ModuleKit, the eight modules, ShimejiConvert and its engine, the
three test projects, the PowerShell, the Python harnesses, the workflows and the MSBuild files. Four
independent passes: a Roslyn analyzer build on an isolated copy of the tree, twenty-six readers each
assigned a slice plus four whole-tree sweeps (threading, resource lifetime, dead code, hot-path cost), two
adversarial verifiers per medium-and-up finding with a judge on disagreement, and one read of every finding
the readers had rated high. 462 distinct findings after merging, 447 confirmed against the code, 15 refuted,
none left uncertain; verified severities 4 high, 67 medium, 306 low, 70 info. The report is
[`audits/2026-09-29-full-audit.md`](audits/2026-09-29-full-audit.md); every finding with both verifiers'
reasoning is [`audits/2026-09-29-findings.csv`](audits/2026-09-29-findings.csv). The verdict it opened
with: no unbounded leak on any path a user reaches, the one-UI-thread model holding across the tree, and the
defects at the seams (background work landing on state that had changed, a module against the host
contract, code against its own comments, and fifty-six checks that would have passed on the build they were
written to catch).

**The four highs became BUG-009 to BUG-012** ([`ISSUES-post-1.0.0.md`](ISSUES-post-1.0.0.md)): Remembrance
waited for a stop event posted to the thread doing the waiting (F168, remembrance 1.0.17); the Scroll Lock
blinker's belief about the LED drifted from the LED (F116, F115, blinkingled 1.0.6); an unprompted AI
remark was a vision turn while the label said vision was for explicit asks (F066, aibrain 1.1.14, settled
as an owner decision with the code standing and the words changing); Companion Studio decoded and tiled the
whole sprite sheet on the UI thread on every analyse, against a record that had refuted exactly that
(F155, petstudio 1.1.18).

**How the campaign closed it.** Every confirmed finding was filed in [`../BACKLOG.md`](../BACKLOG.md) under
the lane that owned the fix, and the lanes ran as parallel branches in their own worktrees under shared
rules: isolation per lane, a module's version bump first, a new check in the layer that can see the defect,
every repaired check mutation-tested against its own artefact, and the disposition written in the same
commit as the fix. Each item closed in place with one of four checkable dispositions: FIXED (code plus a
test naming its killing mutation), CLOSED-VERIFIED (already true, the line cited), DECLINED-MEASURED (a
number, in the register) or ACCEPTED-RECORDED (a decision, in the register). The merges landed on master in
this order: gates, blinkingled, remembrance, tools, reminder, fortunes, agentflow, aibrain, host, reminder
again, scripts, aibrain again, petstudio, host again, followups, deadcode (`git log --merges 35725396..`).
The decisions each lane took, and the alternatives it declined, sit under `### Decisions from the
2026-09-29 audit campaign` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md), one sub-heading per lane.

**The early regression review.** After the first eight lanes had merged, the Phase 8 regression lens ran
once early: nine readers over the merged diff, then the audit's own adversarial verification; 75 raw
findings, 74 after merging, 72 confirmed and 2 refuted, filed as R-nnn
([`audits/2026-09-30-early-review.md`](audits/2026-09-30-early-review.md)). Six went straight back to their
lanes and closed in a second round (aibrain 1.1.14: R-011, R-014, R-015, R-020, R-022; reminder 1.0.7:
R-043); the rest wait for the Phase 8 burn-down under `#### Owner: Phase 8 burn-down` in `../BACKLOG.md`,
beside the `N-<lane>-nn` items the lanes found on the way.

**What ships.** The host is still 1.2.6 at this commit (`ProductVersion.props`); the settings lane's
register note is that the on-disk format did not move, so "an installed 1.2.6 reads what 1.2.7 writes". The
module sources carry their campaign versions while `modules-dist/modules.json` still publishes the
pre-campaign payloads, which is why `Test-ModulePublishFreshness.ps1` is the one expected red line in the
gate until the end-of-campaign publish round (R-046 and R-052 in `../BACKLOG.md` record that wait):

| module | published today (`modules-dist/modules.json`) | source at the close of the campaign |
|---|---|---|
| aibrain | 1.1.13 | 1.1.14 (`modules/AiBrain/AiBrainModule.cs`) |
| agentflow | 1.4.11 | 1.4.12 (`modules/AgentFlow/AgentFlowModule.cs`) |
| blinkingled | 1.0.5 | 1.0.6 (`modules/BlinkingLed/BlinkingLedModule.cs`) |
| fortunes | 1.0.11 | 1.0.12 (`modules/Fortunes/FortunesModule.cs`) |
| petstudio | 1.1.17 | 1.1.18 (`modules/PetStudio/PetStudioModule.cs`) |
| reminder | 1.0.6 | 1.0.7 (`modules/Reminder/ReminderModule.cs`) |
| remembrance | 1.0.16 | 1.0.17 (`modules/Remembrance/RemembranceModule.cs`) |

Each module's `Version` line carries its changelog for the campaign, in the file named. No count of
self-tests, invariants or projects is repeated here: the gate asserts those against the documents that
state them.

## 🚢 Released: v1.15.0, AgentBroker 1.10.15, AgentFlow 1.13.1, Fortunes 1.3.0 and Companion Studio 1.6.3 (2026-12-03)

Host 1.15.0 is a minor release: a module can now ask the host to run a catalog operation for one of its own buttons. The
new optional interface `IPaneCatalogActions` (Contracts) binds a button a module contributes during Init to a catalog
listing or to a download of the rows ticked on its list card. The host starts the bound operation only when it
dispatches that module's own button, snapshots the ticked ids at the press, and may send the Windows sign-in to an
authenticating proxy for it, as it does for its own Check, Install and Update buttons; every other module-initiated
catalog call still withholds the sign-in, as since 1.13.0 (`6c253149`, `4d4c809b`, `456a0a50`, `594085e2`;
N-host-module-proxy-optin-01). The host also knows the companion feature `hex-literals`, which Companion Studio now
declares on a converted member that keeps a Java hexadecimal number spelling, so that hosts before 1.15.0 refuse that
member by name instead of reading the number differently (`165a37d3`, `45b3952f`, `8555c32f`;
N-studio-literal-feature-01).

AgentBroker 1.10.15. list_sessions takes an optional sessionId that matches a whole session ID exactly, letter case
included, and is applied before the page is cut (`30347e98`, `fc8009fd`). acknowledge_message says whether that call
changed the receipt, decided in the same store lock as the change (`6827b07a`, `909b27a5`). The MCP initialize reply
names the build that answered under `capabilities.experimental["agentbroker/build"]`: the worker, or the channel bridge
for itself, with the release's source digest and parent commit, or unavailable for an unstamped build (`efcca47e`,
`da54ca19`). When the broker keeps a local sender's mail mailbox-only because the sender could not be verified, its own
admission event records the local reason and whether the verified-sender cache was used, with nothing new on the wire
(`d60e069b`, `13200d75`, `e8508530`). get_message_receipt's description says what an empty result means (`0f70026f`),
and the guide explains what a receipt establishes, how to read a multi-block send, and receipt timestamp precision and
UTC offsets (`71d9d9ea`, `cb3a2a00`, `b313d5ce`, `c3f07eec`). The release check that reads the Worker's version now reads
it through long Windows paths (F-A67, `f3e388aa`, `dd0a7878`), and a release candidate now passes a stamped initialize
check over HTTP, stdio and the channel before it is installed or published (`3345b9db`, `e8831b92`).

The modules. AgentFlow 1.13.1 checks that the Windows listening-port table's buffer has room for its header and every
row it claims, including a row count large enough to overflow, before it reads a row (`cc0588b8`, `daa11c71`), and its self-test covers a session
census with unreadable cards (`b326b02f`). Fortunes 1.3.0 binds Check online and Download selected through the new
interface on host 1.15.0, keeping the old path on older hosts (`7447105e`, `95ba4190`). When a batch finishes, the pane
reports how many packs downloaded and how many failed; when it stops early, or the pane closes first, the pane shows no
such status, but Fortunes still logs how far it got and rebuilds the smart index for the packs already written.
Companion Studio 1.6.3 declares `hex-literals` as above and loads again on host 1.10.0. On hosts 1.13.0 through 1.14.x,
Studio 1.6.2 could convert these members; with Studio 1.6.3 those hosts refuse a member that declares `hex-literals`
until the host is 1.15.0 (accepted as designed, DECISIONS 116). Its import refuses a non-hex numeric literal with
surrounding Unicode whitespace above U+0020, such as a no-break space, which hosts through 1.12.x read as a number and
1.13.0 and later as text (`84f074f8`, `72ab8e84`, `d039d644`; DECISIONS 109, 112, 113), and it reads classic sprite
images through a file stream, so a path of 260 characters or more imports (F-A68, `811a4a88`).

Inside the repository. The parity comparer and oracle admit the same starters as the host (CONTRACT countersigned at
blob `ac188b89`, DECISIONS 104; `f67ca21e`, `4625908c`); the AgentFlow WebSocket harness requires both upgrade tokens
(`d16977b5`, `9fa57746`); the criteria suite returns its own verdict to exit-code-forwarding callers (F-A60,
`12b92687`); the privacy checker bounds each git batch response (F-A63, `cecaa8df`, `d7b847c2`); and the release
checklist says where the catalog's app version comes from (F-A59, `5356dd77`).

How it was built. One integration branch, integration/1201-host1150, from master `4e4dd366`, because merging any of
these module changes alone would leave its ZIP stale and master's freshness check red (DECISIONS 106). It merged the
proxy opt-in, Studio literal, small-fixes, long-paths, broker API and witness lanes, then `519a8fae`, the census lane
and the Studio padded-number lane, each reviewed independently before it merged; one conflict, in the offline dispatch
fixture's expected rows, kept both sides (`db4949d0`). The integration caught one defect no lane review had: the broker
API lane failed master's hardening invariant that every AgentBroker check class is run from another file, and `519a8fae`
renamed the entry point (DECISIONS 108). The version chain: floors `3bebb43b` (Worker 2,802 -> 2,823, the count CI
measures; the removal of one shared check, run elevated as CI runs it, failing exactly that floor at 2,822, and the pin
refusing 2,822), the records commit `5cbfe71f`, then AgentFlow `1491360e`, Fortunes `ef49ea05`, Companion Studio
`3376081b` and AgentBroker `dda922e9` last, the stamped candidate's parent (trees `ad421fc7` to `f99c93dd`). Codex A
approved the floors tree and, after one fix to its message (new shas, same trees), the head by its full sha (DECISIONS
124, 125). The floor was first committed at 2,824, the unelevated count, and two version chains were cut on it; the
elevated leg, run before any candidate was built, counted 2,823, because CheckRunningProcess in the Worker tests runs
one more check unelevated than elevated (SENDER_REFUSAL_HELD_IMAGE, since `d60e069b`). GitHub's runner is elevated, so
that floor would have failed build.yml and release.yml. The release agent stopped, Codex B verified the count
independently, and the lead ruled the floor down to the elevated count and a re-cut from `a4c4d313`, with the records
diff and every module file byte-identical. Giving SENDER_REFUSAL_HELD_IMAGE an elevated counterpart, so that CI runs it
at all, is a follow-up after 1.15.0.

Verification before publishing, every run with a private data root and a short TEMP. On tree `f99c93dd` (run on
`4477adf3`, the same tree as `dda922e9`): the AgentBroker harnesses 4,948 assertions over seven harnesses (Worker 2,824
unelevated) and, elevated as CI runs them, Worker 2,823 and Network 393, each at its floor; hardening 1,450 under
PowerShell 7 and 5.1 with the 828 count; on `dda922e9` itself the harness contract check, HarnessOutputChecks=46 under
both editions. Carried over from `b5d49dc5` by a raw tree diff naming only the two uncompiled floor files: build 0
warnings and 0 errors; --catalog-selftest 237, --wpf-options-selftest 538, --module-host-selftest 310; and every module's
self-test through the real loader (8 covered modules passed, 1 known gap, and the 2 checks that press a real key withheld
by request), where Remembrance twice failed on a held file and then passed (F-A70). CoreTests 288 groups, the patterns
4,245 / 819 / 254 / 420 / 15, the converter's 13 suites (two file-link cases DEGRADED for want of the symbolic-link
privilege; the junction leg ran) and the offline script checks 52 of 52 first ran on `f5b4daa1` and carried through
`b5d49dc5`.

The candidates and publishes. One build.ps1 -Release on `dda922e9` compiled the three modules, and New-ModuleDistZip.ps1
wrote each ZIP, each differing from its predecessor only in the module's DLL, .deps.json and ModuleKit.dll. The AgentBroker ZIP (357 entries, source digest
`E01616F1`, parent `dda922e9`) passed the stamped initialize check over HTTP, stdio and the channel, and Codex B's blind
build from its own checkout was byte-identical (DECISIONS 126, 128). Its payload `cf5c1434` and catalog `896dc5d9` were
committed only on those retained lines. Codex A's replacement module publisher (F-A65), checked first against its
approved `4721995B`, made its first publication: AgentFlow `c4d07092`, Fortunes `b550c28e`, Companion Studio `a2b48434`
and catalog `c766684a`. On merge `479e1b19` every module was current, the offline script checks passed 52 of 52, and
Codex B verified each ZIP against its candidate (DECISIONS 129, 130). build.yml run 47203046985 on M, pushed by 1:16 PM,
passed. From raw.githubusercontent.com at M each ZIP equalled its git blob and catalog entry: AgentBroker 1.10.15,
51,817,540 bytes, SHA-256 prefix `c19edf66`; AgentFlow 1.13.1, 282,199, `2945af17`; Fortunes 1.3.0, 30,535,812,
`a4369dc4`; Companion Studio 1.6.3, 580,412, `19b5da10` (DECISIONS 135).

Host 1.15.0. The version commit `a6237999`, on M, changes only ProductVersion.props; 94 commits (78 non-merge) separate
it from v1.14.0. It is a MINOR under docs/VERSIONING.md section 1, and no module's MinHostVersion names 1.15.0, so no
publish waited on this tag. On the light tier its gates (237, 538, 310) and extra checks passed, read by a new reader
that wants positive evidence: Codex A found the old one exiting 0 after printing MISSING (DECISIONS 131-134).

build.yml on `a6237999` passed (push run 47210791790). The leak soak, build.yml's manual job 144627418107 in run
47210817438 at `a6237999`, passed over 121 cycles. Its `SettledGrowth` over cycles 40 to 120 was GDI 0, USER +1 and
handles -5, against limits of 32 each (16 per settled interval, two intervals); private bytes grew 9,551,872 (`Growth`;
at most 64 MiB, 67,108,864; DECISIONS 136, 137).

The module-window soak did not run: on December 3 the owner ruled it runs only when a release changes how a module
window opens, closes, decodes images or runs timers; the CI leak soak stays on every release. Neither 1.15.0 change
does: the catalog buttons are in module panes, and Studio's editor change is that it accepts `hex-literals` when it
analyzes existing XML, which holds no window resource. The pre-1.0.0 finding behind the soak was Studio re-decoding its
sprite sheet after edits, with flat handles and no rooted window (DECISIONS 140, 142). The checklist change
(lane/1201-docs-soak) lands after the post-tag commit.

Tag v1.15.0 went to `a6237999` at 2:37 PM, after the leak soak and the push run had passed. release.yml run 47219229158 published release
468473318 at 23:11:51Z (3:11 PM local), unsigned, neither a draft nor a pre-release; its job log shows refs/tags/v1.15.0
checked out at `a6237999` and "Version 1.15.0 confirmed for tag v1.15.0." once. Its five assets, with GitHub's asset
ids, sizes and SHA-256:
- DesktopAICompanion-Portable-v1150.zip, 829498590, 9,926,543 bytes,
  11609fae95809ee1e9b1eeabce92c94f7aece7b9411d8f9730191222d4104272;
- DesktopAICompanion-v1150.msi, 829498601, 2,682,880 bytes,
  cdb85e7cd04ead27f903b3f8ddb656a091a9119d3a6c81085ecf3831961aa889;
- DesktopAICompanion.Contracts.1.15.0.nupkg, 829498600, 26,361 bytes,
  e0c206a26704e4de8c0ad2dbdc62fd28bae30650351b54937e2b59a86c273ea6;
- DesktopAICompanion.ModuleKit.1.15.0.nupkg, 829498594, 42,040 bytes,
  4561dbfa59d4eb25398b059f1511463344c12419211e179527538d067b0e04ec;
- SHA256SUMS.txt, 829498596, 415 bytes, 9e8073452431d879871ec9aed1c18312574230ae93e45849476527741d9138cb, four rows.
Each download equalled GitHub's size and digest; every asset was created and updated during that run.

The asset check against a local build of `a6237999` passed on its first attempt: PAYLOAD OK (32 checks), ASSETS OK. 185
of the 186 ZIP entries are byte-identical. Contracts.dll differs by design, as in 1.14.0: its embedded PDB records the
compiler's runtime (10.0.15 on the runner, 10.0.10 locally), and this time the runner's compressed PDB was one byte
shorter (8,744 against 8,745), so SizeOfData and the .text VirtualSize are each one lower and the 271 IL bodies are
identical. The MSI is 1.15.0 with the production UpgradeCode and 16 files; both author packages are 1.15.0, ModuleKit
depending on Contracts 1.15.0. The prune kept v1.13.1, v1.14.0 and v1.15.0. The verifier recorded 34 checks (32 payload,
2 retention); Codex B approved after its own package, checksum and method-body comparison (DECISIONS 141, 142).

The notes were applied at 3:25 PM and read back equal to the approved text, release.yml's managed line first: 4,725
characters with the final line feed, 4,724 in apply-notes' comparison, SHA-256
3928402df1b14f6a487b69b03850a2d91624458950dd94f339850d5da9f19e8f. Codex A, whose review had corrected the soak limit
(first quoted as 16) and the Studio line, fetched release 468473318 itself at 23:26:01Z (3:26 PM local) and found the
public body equal byte for byte (DECISIONS 137, 142).

The post-tag commit `13bcfcf8` moved catalog.json's app.version and the template's packageVersion default from 1.14.0 to
1.15.0, with freshness, catalog integrity and the template passing before it and the privacy range check after; it was
pushed as `a6237999..13bcfcf8`. Its CI (build.yml push run 47227402641) passed, and its freshness step read
"catalog.json app.version 1.15.0 matches the newest published release of bigfnj/desktop-ai-companion (gh api, every
page) and the declared build version". The catalog on raw.githubusercontent.com at
`13bcfcf8` and on master had git blob `260e3c84`, equal to the commit's, at 3:31 PM, so installed apps that check now
see 1.15.0.

The owner's acceptance is still pending: the in-app update offers for the app on a 1.14.0 install and for the published
modules, the MSI installed over 1.14.0, the SMOKETEST walk and the fullscreen stand-down probe. Its results and a
SMOKETEST.md Walk log row will be recorded when it is walked.

Still open. N-broker-amendment-field-01 and N-broker-session-authority-01 wait for the owner (DECISIONS 87, 89). F-A69:
the AgentBroker pin-diagnostic harness's existing-suite count drifted from its measured value; its Worker pin is
scheduled for remeasurement and correction after this release (DECISIONS 114, 117). F-A70: the Remembrance file-lock failures above.

## 🚢 Released: v1.14.0 (2026-12-03)

Host 1.14.0 is a minor release: the app gains user-visible capabilities, and no module API signature changed. Catalog
companions may now carry a tick variant, which this host installs when it meets the variant's minimum host version;
the Companions pane shows the variant's counts and download size, and uninstalling a pack's main member removes the
pack's other recorded members, named in the question first (`dd6cb87e`, `e9eea919`, `32539805`). No variant is
published yet. Catalog installs now keep a record of the files the app wrote, and an uninstall removes only those files
whose bytes are still what it wrote, listing the other paths it could identify with their reasons and saying which
folders it could not look inside (`CatalogLeftReason.CannotShow`); a damaged record the app can identify is
set aside after a question and the pane says where the copy is; one lock shared by every running copy covers each
catalog change (`1318355b`, `ca5f094e`, `80ca4d63`, `b12744db`, `84e5f682`, `76b608f1`, `e5971aba`). The pane shows the
whole result with "Copy list", a stopped uninstall keeps a card showing what was kept, and companions leave the screen
only once their removal is admitted (`70a14189`, `28c16eff`, `087f2d88`). The Modules pane offers a module's own update
by id when its folder is named differently and stages it in the checked folder it loaded from (`5db0f9ee`, `bc2a0e1c`).

The fixes a user could notice, all from the marathon's Phase F audit: settings.json held open by another program is no
longer rolled back as corrupt, a UTF-8 BOM is not corruption, two copies' list settings merge per entry, and a save that
would drop an entry at a cap fails with the file unchanged (`0115df9c`, `2e012022`, `196d6a8e`, `8a33755a`, `761c2cca`);
whole-number module settings are stored and read culture-neutral, so negative numbers survive Arabic, Hebrew, Persian
and Swedish formats, and a valid number outside a field's range is clamped (`ab73bc83`, `9c6cbcf8`); module update and
removal paths keep a staged update after a failed restore, retry a staging folder they cannot inspect, confine deferred
updates to verified child folders, treat 1.2.0 and 1.2.0.0 as one version, never call a partial weekly check complete,
and change a pending marker only under its lock (`0218a120`, `f9f6522f`, `ef39b8a0`, `7fa55d5c`, `5afa42c3`, `09717c79`,
`3f65b679`, `50c0b55a`, `a1ce48dd`, `58cdd7ed`, `f33743bf`, `50a7cbcb`); a pending uninstall that could not finish says
why (`066cc7c7`, `2db5d73b`); the Preferences footer's update offer is a real link, repainted when withdrawn (`0d2416f3`,
`490f9631`); tray questions answer a late press as timed out, record only cards that were shown, let the Answer row
answer only its own question, charge only counted time and drop broken surrogate halves from card text (`530658ab`,
`00b7a53e`, `67320c16`, `29a65223`, `c94c8c57`); and pets, previews and startup diagnostics each have a narrow fix
(`1f21a25c`, `8e0c9651`, `9c5293af`, `c70966ef`, `d53f2b04`, `a69106b9`, `e1de3d35`, `0af340b2`, `e6cfd226`, `05145918`,
`f344aaea`). One behaviour reads differently: a companion header name is now read as XML, so a bare `&` (`R&D`) is no
longer read (DECISIONS 46).

For module authors. `UninstallType` now refuses a catalog-installed companion or pack member and sends the user to
Options, Companions; Studio-created and hand-placed types keep the old path (`70a14189`). Contracts 1.14.0 changed only
the PlaySound comment, which now counts frames (`87e1e461`). ModuleKit 1.14.0 parses integer settings with the invariant
culture (`1e562b78`, `9730263b`), refuses a partial WAV frame (`fbb44209`), gives each SpeechStyleSettings field set its
own option menus (`a3d93c98`), disposes the identity CrossSessionLock reads (`7970e2c5`) and hands out a new settings
handle per RecordingHost.GetSettings call (`078634a5`); the repository template's sample self-test now asks for the
behaviour, not one object (`c948cad5`, F-A64). The host also uses admitted module metadata through initialisation and the
load log (`ded21081`) and normalises a merged settings document before writing it (`987d7b8c`).

Why 1.14.0. docs/VERSIONING.md section 1 makes a new user-visible host capability a MINOR. The Contracts diff against
v1.13.1 is one comment, and no published module's MinHostVersion names 1.14.0, so no module publish waited on this tag
and build.yml had to be green on the version head without the checklist's step 3 exception.

Inside the exe but not user-facing. The parity host reads and verifies shimeji-parity-map/4 script draw sites, names
script draws by their source site and can run sites-off, which validates every map/4 and installs no call table
(`cf7a7437`, `d69b0972`, `5607c1ab`, `6f5c1c11`); the parity run refuses a starter named inside another starter's birth
namespace and a dpiScale that is not finite, and its trace writer forgets companions that left (`14a6782a`, `5adbda98`,
`e9e1e8dc`, `574947fd`); the launch switches accept `--keep-scratch` beside the window self-test (`bd61deee`, F-B19); and
the self-test seams of lane/1201-host and A0249 (`516a902b`, `8f287e28`, `8a2eb36b`, `c1c9164f`). F-A56 and F-A57
(`a5ff197f`, `72135b1d`) are what let release.yml's self-test step pass without a data root.

How it was built. The marathon merged its lanes into master after review: host seams (`fe71896e`), A0249 (`ddff4edc`),
sdraw (`ac13637d`), fbcore (`4c2c5b02`), fb1 (`3eb54554`), fbhost (`1005dc75`), fa (`313c53b3`), tick (`54977144`), pfhost
(`54c2896e`), pfshim (`93408b0f`, `804bc4fa`), testinfra (`5ad76f19`), testinfra2 (`0ff76ed7`), F-A56 (`a5ff197f`), F-A57
(`72135b1d`) and the records (`4aa3528d`); AgentBroker 1.10.14 and the all-zip round (`f772fd92`) brought the ModuleKit
lane's host parts (F-A15, F-A17, F-A18, modkit F-R1) and F-A64. The version commit `54dffe14` changes only
ProductVersion.props; 355 commits (311 non-merge) separate it from v1.13.1. N-host-module-proxy-optin-01 and
N-studio-literal-feature-01 were ruled out of this release and ship as 1.15.0 (DECISIONS 53). Codex B read the notes and
the route as a second reader; its corrections are in the published notes and the route.

Verification. Master CI on the base (`f772fd92`, run 47079863523) passed every step. On the version head, one step at a
time under isolation: Release build 0 warnings and 0 errors; --catalog-selftest 237, --wpf-options-selftest 532 and
--module-host-selftest 296 passing lines, none failing; runtime-hardening-selftest.ps1 1,444 passing; CoreTests 288
groups; the five mutation drivers' patterns 4,235 / 816 / 254 / 419 / 15 with none stale; offline script checks 51 of
51; the AgentBroker harnesses 4,926 assertions over seven harnesses. Freshness, catalog integrity (220 assets), the
template check, both author packages at 1.14.0 and an MSI with ProductVersion 1.14.0 passed locally. The light tier
applied (DECISIONS 53): no whole mutation run. The index-mode privacy check timed out twice under the owner's CPU load
(F-A63); the range check passed.

The leak soak ran as build.yml's manual job on the version head (run 47099047122, job "Leak soak (manual)"): PASS
over 118 cycles. Its `SettledGrowth` over cycles 40 to 80 was GDI 0, USER +1 and handles -1 (bounds 16 each); private
bytes grew 1,994,752 over the whole window (`Growth`, bound 64 MiB). The module-window soak and the fullscreen
stand-down probe put windows on the desktop, so they did not run before publication; they are part of the owner's
acceptance below (DECISIONS 86).

build.yml on the version head `54dffe14` passed (push run 47099033578, and the dispatch run 47099047122 whose build job
and leak soak both passed). Before tagging, the one check a reviewer had seen fail in its own offline run,
RELEASE_WORKER_APPHOST_VERSION_MATCH, was confirmed passing in that CI log; its local failure was the reviewer's deep
TEMP path, later filed as F-A67 (DECISIONS 89, 92).

The run on the tag (release.yml 47110597077, push, tag v1.14.0 at `54dffe14`) published release 467801345 at 13:40:39Z
(5:40 AM local) as v1.14.0, unsigned, neither a draft nor a pre-release. A read of that run's own job log confirmed that
its checkout step checked out refs/tags/v1.14.0 at `54dffe14` and that it printed "Version 1.14.0 confirmed for tag
v1.14.0.". Its five assets, with GitHub's asset ids, sizes and SHA-256:
- DesktopAICompanion-Portable-v1140.zip, 827366719, 9,912,686 bytes,
  1273f953ef2c9fd058f25003155763319f362181551a9d42e0ae282290db6104;
- DesktopAICompanion-v1140.msi, 827366718, 2,666,496 bytes,
  28a4e5864bc6b3010f094dad784f191cd8b62c0bfbf0c6909bddbf5a6c0ef54f;
- DesktopAICompanion.Contracts.1.14.0.nupkg, 827366725, 26,161 bytes,
  96b5f496776f07c05c031c6542af567762d062c1f0c1074e9bb4aa8804070f83;
- DesktopAICompanion.ModuleKit.1.14.0.nupkg, 827366726, 42,038 bytes,
  22566c22f5792f8520a15764f4185b3f8ee48e219e7652954e55ce389cee8d52;
- SHA256SUMS.txt, 827366720, 415 bytes, 477008778aa66e30fc2434d0252105422c53b1471cd02832c20c55797678ca84, with four
  rows.
Each download equalled GitHub's recorded size and digest, and every asset was created and last updated while that run ran.

The asset check compares the published portable ZIP entry by entry with a local build of `54dffe14` made with
release.yml's own command. Its first attempt failed one check, the one that accounts for the single entry allowed to
differ, DesktopAICompanion.Contracts.dll. That assembly embeds a compressed portable PDB that records the .NET runtime
the compiler ran on (10.0.15 on the runner, 10.0.10 locally), and this time the runner's compressed PDB was one byte
longer (8,736 bytes against 8,735). Two length fields carry that byte outside the PDB's own region: the debug
directory's SizeOfData (8,744 against 8,743) and the .text section's VirtualSize (37,216 against 37,215). The raw
section size and the file length (39,424) were unchanged. The check was extended narrowly rather than the difference
accepted by decision (DECISIONS 96). Only those two fields may differ, each by the same small non-zero delta equal to
the compressed PDB length difference, after every other invariant holds. The extension was proved to fail by name on
delta + 1, on another debug entry, on one IL byte, on a raw size change and on a zero delta with the fields different.
The fresh attempt passed every payload check (32 lines). 185 of the 186 ZIP entries are byte-identical to the local
build. For Contracts.dll the check reported delta +1, 8,606 differing bytes all inside PDB-derived regions or the two
size fields, all 271 IL bodies and the metadata outside the MVID identical, and decompressed PDBs of 18,320 bytes that
differ only in the PDB id and the runtime version. The MSI reports ProductVersion 1.14.0, the production UpgradeCode
and a 16-file File table. Both author packages are version 1.14.0, and ModuleKit depends on Contracts 1.14.0. Codex B
approved the extension and the published package as a second reader; its own decoder consumed exactly 8,736 and 8,735
compressed bytes. The prune removed v1.12.0's release and kept its tag, leaving v1.13.0, v1.13.1 and v1.14.0.

The release notes were applied after that verdict. The published notes were exactly release.yml's managed line, and
the whole applied body read back equal to the approved text: 7,953 characters as a file with LF line endings, 7,952 in
apply-notes' comparison, which drops the final line feed. It begins "Unsigned x64 build for v1.14.0. Verify downloads
against SHA256SUMS.txt.". The post-tag commit `9311d29a` moved catalog.json's app.version from 1.13.1 to 1.14.0 and the
module template's packageVersion default to 1.14.0. Freshness, catalog integrity and the template check passed on it
before the commit, and the privacy range check passed after it. Its CI (build.yml run 47121925995) passed, and its
freshness step read "catalog.json app.version 1.14.0 matches the newest published release of bigfnj/desktop-ai-companion
(gh api, every page) and the declared build version". The catalog served from raw.githubusercontent.com on master then
had git blob `5e050f8a`, equal to the committed catalog.json at `9311d29a`, so installed apps that check now see 1.14.0.

The owner's acceptance is still pending: the in-app update offer on a 1.13.1 install, the MSI installed over 1.13.1, the
SMOKETEST A to E walk, the module-window soak and the fullscreen stand-down probe. Its results and a SMOKETEST.md Walk log
row will be recorded when it is walked.

Status of the related findings on 2026-12-03. F-A58 (the privacy checker's -File identifier binding, `e99a38df`) reached
master after the tag, in the post-1.14.0 batch merge `4e4dd366` that followed the post-tag commit, as did F-A61, F-A62
and F-A66. F-A59 (the checklist's account of where app.version comes from, `5356dd77`), F-A60 (the criteria suite's
verdict for exit-code-forwarding callers, `12b92687`), F-A63 (the privacy check's git bound under load, `cecaa8df`,
`d7b847c2`), F-A67 and F-A68 (the two deep-path failures, `f3e388aa`, `dd0a7878`; `811a4a88`) are fixed on the host
1.15.0 integration branch and ship with that round. F-A65, the module publisher's path-order refusal, has an approved
replacement publisher for the next module round (sha256 `4721995B...`, DECISIONS 113); it is not yet used in a
publication. Host 1.15.0 carries the proxy opt-in and the Studio literal feature.

## 🚢 Released: AgentBroker 1.10.14 and seven module updates (2026-12-03)

At the owner's direction, AgentBroker can now wake an elevated VS Code Codex chat. When Windows denies full query access to the elevated engine, AgentBroker checks the Windows user and the process start time, verifies the publisher signature on the file at the engine's reported path, and compares the running image's size, PE checksum and machine type with that file. For local connections authorized by Windows identity, mail from an elevated caller wakes a recipient only through AgentBroker's verified stdio bridge on a verified Codex chat call; an elevated direct caller can still send mail, which the recipient retrieves when it checks its inbox. A refused bridge initialization reports its stage and reason when known (`127a2fad`, `324a5e5d`, `aad4cf91`).

When the Codex queue adapter cannot confirm a wake reminder, the sender's uncertainty advisory now waits out the 120-second grace and is withheld if the recipient settles the message first. Its text says the wake carries only an inbox reminder and that the recipient can retrieve pending mail directly. On the 13 advisories measured on this PC, the grace withholds 10 (`0693f5b3`).

Seven fixes came from the marathon's audit. A held message past its deadline expires even if an acknowledgement arrives later. An incomplete Codex lock scan no longer clears a recipient's recorded busy time, and the Claude discovery trace marks a session absent only after a complete scan. Shutdown waits for attachment downloads in progress. Long Codex lock listings resume across discovery passes, so chats past the first 256 names are checked. Status and Pairing tell a failed network-interface query apart from waiting for a private IPv4 LAN, and peer discovery entries expire by elapsed time, so a clock change no longer shortens or extends them (`455f89b5` to `8beb1d99`).

The round republished every module, because the shared ModuleKit library inside each ZIP changed (`737f9dd6` to `3ead1fe1`): its cross-session lock releases the Windows identity it opens to read the user, WAV building refuses a buffer that ends partway through a frame, each speech-style field set gets its own copy of the font and colour menus, and a plain build now produces the shipped bytes. AgentFlow 1.13.0 ships the self-test connection guard (with the no-real-input flag set it connects only to registered in-process test servers and verified loopback test listeners), an 88% default for the session-limit pause, and six transcript and card fixes. AI Brain 1.8.1 keeps a newer cloud check's result over an older one. Companion Studio 1.6.2 stops showing a zero-weight edge as the natural next step and decodes an edited sprite sheet again. Reminder 1.3.3 keeps the last good calendar when a feed has no usable events array. Remembrance 2.12.1 shortens long meeting names without splitting a surrogate pair. Blinking LED 1.0.10 refuses a key press Windows only half delivered. Fortunes 1.2.4 carries the ModuleKit change alone.

Seven AgentBroker test programs passed 4,926 assertions on the final base `9bbc55a4`. Worker passed 2,802 and Network passed 393 in both ordinary and elevated runs. The minimums moved twice: `a32d0388` set Core 789, Network 391 and Worker 2,800, and once master's storage-diagnostic checks (`3f0667a6`) reached the base, `e832aafe` set Network 393 and Worker 2,802. Each removal control produced exactly one minimum failure. Single checks took Core to 788, Network to 390 and later 392, and Worker to 2,801; the first Worker control instead removed the call that runs the whole elevated Codex wake group, 33 assertions, taking Worker from 2,800 to 2,767. Lowering a pinned value failed the harness contract check by name. `a32d0388` also fixed a disagreement between the minimums table and that pin at the integration head.

The 51.4-minute source gate on the first version head `6d6cce21` failed on the expected pre-publish freshness, with all eight versions ahead of the published catalog, and on one real defect. The module template's self-test compared a settings handle by reference, which stopped holding once ModuleKit `078634a5` began handing out a new handle per call. `c948cad5` makes it check the behaviour, Codex reviewed and approved it, and the eight version commits were cut again on top of it without changes, AgentBroker's last, as version head `ca9e6f3a`. On `ca9e6f3a` the template check passed and freshness showed only the pre-publish state.

Two separate builds of `ca9e6f3a`, one of them by Codex, produced byte-identical 357-file ZIPs of 51,814,161 bytes (SHA-256 prefix `07dc66c4`). Against Codex's earlier build of `6d6cce21`, only AgentBroker.dll and worker/AgentBroker.Worker.dll changed, by the commit stamp, the module version ID and the PE timestamp. In a private portable host the packaged module passed 825 assertions and all nine host checks. Each of the other seven ZIPs differs from the one it replaces only in the module's own DLL, ModuleKit.dll or its .deps.json.

The payload commit `b86928a3` published the AgentBroker ZIP and `8692c59b` advertised it in the catalog. Commits `ed8f3833`, `d9ba3020`, `4b5d9f9e`, `8f1fb4a7`, `5af0bf03`, `280d516d` and `1210f041` published Fortunes, AI Brain, Companion Studio, Reminder, Remembrance, Blinking LED and AgentFlow, and `4c2a401d` advertised them. The module publisher wrongly refused Companion Studio after two modules had committed, because it compared the two changed paths in an order that sorting reverses for some module IDs; a resume script compared them as a set and finished the round. Merge `f772fd92` carried the release onto master `4aa3528d` after a check confirmed that master held no commit the release lacked. On the merge the freshness check reported every module current and all 51 offline script checks passed. By 1:50 a.m. Pacific on December 3, all eight ZIPs downloaded from the pushed commit matched the committed files byte for byte, and the committed catalog listed each one's hash.

CI on `f772fd92` had not finished when this entry was written. [GitHub Actions run 47079863523](https://github.com/bigfnj/desktop-ai-companion/actions/runs/47079863523)

## 🚢 Released: AgentBroker 1.10.13 (2026-12-02)

Over a direct local connection without a token, AgentBroker now delivers mail automatically only from a sender it can verify under your Windows account: a running Claude Code program signed by Anthropic, or a publisher-signed Codex engine installed with VS Code or Codex Desktop. Mail from an unverified direct caller without a token waits in the recipient's inbox for a manual read and wakes nothing. AgentBroker applies the existing rules for authenticated token callers and paired brokers before it checks a local sender's program (`56f647cf`, `0d1c7f6a`, `cac8409c`).

A local sender can now get a waiting advisory when its message to a Codex chat has sat in the chat's wake queue for five minutes without the recipient's acknowledgement, while that chat stays eligible for wake (`8826cdb3`, `72dd2314`).

For mail from a paired broker, this PC accepts a creation time up to ten minutes ahead of its own clock and refuses an otherwise valid message dated farther ahead with `sender_clock_ahead`. The receiving PC needs 1.10.13 for the ten-minute allowance, and the sending PC needs it to show that refusal by name (`6fbea782`).

The new local inspect_codex_thread tool shows whether this PC lists a particular Codex chat and whether it is eligible to receive mail and whether it is eligible for wake when idle. An unlisted chat's capabilities read as unknown. The tool reads no mail and grants no wake permission, and whoami's no_native_session, caller_unresolved and caller_elevated errors now point to it (`07a2f2ee`).

Seven AgentBroker test programs passed 4,846 assertions. Worker passed 2,740 and Network passed 382 in both ordinary and elevated runs. New minimums in `f0b0ee1c` are Core 782, Network 382 and Worker 2,740: removing the queued-wake advisory check, one private-address boundary row or the sender image checks dropped each harness below its minimum (781, 381 and 2,728). The 44.8-minute source gate on version commit `e780b606` failed its freshness check because the published payload and catalog still offered 1.10.12 and six other modules were waiting for their next republish. Three offline script checks also failed for reasons outside this release: two mutation patterns that master has since re-pointed, and a dispatch test that fails when PowerShell wraps a long message at the console width.

Two separate builds of `e780b606`, one of them by Codex, produced byte-identical 357-file ZIPs of 51,802,287 bytes (SHA-256 prefix `4d861e4c`). In a private portable host the packaged module passed 824 assertions and all nine host checks.

The payload commit `ddf9fa7f` published the ZIP and `2eeb9d43` advertised it in the catalog. Merge `ba19c07c` carried both onto master after a check confirmed that none of master's twelve newer commits touched AgentBroker's sources or the publish scripts. At 5:15 a.m. Pacific on December 2 the public catalog listed 1.10.13 and the ZIP at its address matched the qualified archive byte for byte.

CI on `ba19c07c` failed twice. The first attempt stopped at the module self-tests on an intermittent Remembrance captions check that found its transcript file in use. On the second attempt, the x64 job ran for 44 minutes 33 seconds. The Release build, regression tests, AgentBroker harnesses, product and module self-tests, and companion checks passed. The only failure was payload freshness. AgentBroker's ZIP and stamps passed, but six other modules still needed the planned 1.10.14 republish. CI then skipped the catalog check, template build, MSI build, package creation and artifact upload. The catalog integrity check, run by hand on `ba19c07c`, passed for 220 assets. [GitHub Actions run 46886708028](https://github.com/bigfnj/desktop-ai-companion/actions/runs/46886708028)

## 🚢 Released: Remembrance 2.12.0 (2026-11-30)

Reading Teams captions ships off. This release has no Teams layout profile, so turning the switch on cannot read captions from a live meeting. Recordings follow their usual transcription settings. Before a recording, the Captions row explains the limitation with the switch on or off (`f008fbe3`, `0f009a9a`). Live caption support remains open until the owner and lead collect the layout on the work PC and verify the resulting profile in a real meeting. The structure-only probe runs once for each caption placement in use, and its output is reviewed on that PC before sharing. [Teams layout probe](../tools/remembrance/Describe-TeamsCaptions.ps1)

With a supported layout, the transcript will use the captions and speaker names Teams supplies. In synthetic meetings, the saved transcript kept the fixture's speaker names and corrected caption lines. When captions stopped, a stand-in for local Whisper received selected audio from the gap, and the transcript labeled its returned words as recording text. A later successful transcription retry replaced an earlier incomplete result. The tests also checked the order of a delayed caption beside a gap and a quiet pause while the same caption stayed on screen (`b081cfa4`, `5ed72220`).

When a transcript containing speaker names is summarized, the selected summary route receives those names with the text. Tests with synthetic transcripts and stand-ins for local Ollama, the cloud provider, Claude Code and Codex verified the saved text and the disclosure on each route.

The full source gate took 40.6 minutes. Its only failure was that the published payload and catalog still offered 2.11.0. Two unrelated Blinking LED checks that press a real key were withheld. Separate builds of version commit `0f009a9a` produced identical module indexes and ZIPs. In a private copy of installed host 1.13.1, the packaged module passed 1,490 assertions and nine host checks.

The payload commit `4dc72a99` published the 12-file ZIP (7,489,490 bytes, SHA-256 prefix `63b0da7f`). Catalog commit `4dbf3498` advertised it. The freshness check passed, and at 12:44 p.m. Pacific the updater served the committed catalog and a byte-for-byte match for the qualified ZIP.

The published catalog passed the x64 build, test and packaging job in 31 minutes 14 seconds. The manual leak soak was skipped. [GitHub Actions run 46509353750](https://github.com/bigfnj/desktop-ai-companion/actions/runs/46509353750)

## 🚢 Released: AgentBroker 1.10.12 (2026-11-30)

The Clients pane checks Claude and Codex setup when the broker endpoint becomes ready. A settings restart triggers a fresh check, even on the same endpoint. Connect still checks its result if an automatic check was already running. If the broker restarts while Connect waits, the obsolete request ends there (`5d95a733`, `be244922`).

When at least one of a client's chats receives at its own address and no registered inbox is attributed to that client, its Inbox row says "not needed". After a Claude or Codex update, the note saying delivery can continue to the publisher-verified build appears without a warning sign. When other MCP traffic listed tools but the broker cannot attribute that list to Claude or Codex, the pane says so without asking the user to reconnect. The worker can also credit an unnamed request to the client that initialized the same connection. A generic inbox gets a client label only when its own registration request identifies that client (`f2e689d1`, `6655df48`, `78912f91`).

When Codex wake is unavailable, the pane groups affected chats by the reason AgentBroker can report. It distinguishes a time limit from cancellation, a program file in use from access denied, and a file comparison Windows could not perform from a confirmed mismatch. Long lists continue on the next line. The wake event records a fixed reason code, and a chat with Receive can still read its inbox (`115c0a0a`).

Seven AgentBroker test programs passed 4,792 assertions. Worker passed 2,715 and Network passed 365 in both ordinary and elevated runs. Removing the image-reason group reduced Worker to 2,694 assertions. Removing a single connection-attribution check reduced it to 2,714. Both fell below the new minimum of 2,715 (`d03dccd2`). The 39.7-minute source gate reported one failure because the published payload and catalog still offered 1.10.11. Two unrelated Blinking LED checks that press a real key were withheld.

Two separate builds of `9900cb15` produced byte-identical source manifests, output receipts and ZIPs. The 357-file ZIP was 51,797,102 bytes (SHA-256 prefix `dc89d89d`). Of those files, only the module and worker DLLs changed from 1.10.11. On both a source-built host and a private copy of installed host 1.13.1, the packaged module passed 824 assertions and all nine host checks.

The payload commit `910f7c1b` published the ZIP and `deeb4367` advertised it in the catalog. The freshness check passed before master advanced from `42bbd9d5` to `deeb4367`. At 11:29 a.m. Pacific on November 30 the updater's public catalog matched the committed file byte for byte, and the ZIP at the address it listed matched the independently built archive.

CI on `deeb4367` passed. The x64 build, test and packaging job took 35 minutes 49 seconds. The workflow skipped its manual leak soak. [GitHub Actions run 46495269249](https://github.com/bigfnj/desktop-ai-companion/actions/runs/46495269249)

## 🚢 Released: AgentBroker 1.10.11 (2026-11-30)

AgentBroker 1.10.11 fixes attachment storage and retries. When attachments are on, Status reports a storage
problem the broker has detected. The File attachments row shows the same warning unless an allow-list edit is
waiting to be saved. A Windows profile redirected to local NTFS can hold the broker's data. The broker refuses
to write or clean up through a linked folder at or below its attachments folder. Each operation checks the
folder it will use. The worker remembers one refused folder, so if two folders have problems, the warning can
clear until the broker checks the other one again (`f59dda76`, `f5df91c7`).

A retried incoming transfer keeps its reserved space and retry timer if its predecessor finishes late
(`62b0ad56`). Quota totals count an attachment once when staging or saving it overlaps a recount. If a recount
is interrupted, the broker keeps its last complete totals and defers new admissions until it can finish a scan.
A folder removed after it was listed counts as empty (`5f49ba4d`, `c2a81d7e`, `b6fa32d6`).

The first folder fix also refused first use in a redirected profile. Testing that configuration led to a
correction before the merge. The three closed backlog entries each have a FIXED record. [Backlog ledger](backlog-20261129-ledger.md)

The seven AgentBroker test programs passed 4,747 assertions. Worker passed 2,670 and Network passed 365 in
both unelevated and elevated runs. Removing the transfer-ownership test group reduced Network to 350.
Removing the quota-snapshot group reduced Worker to 2,659. Both fell below their new required counts
(`a154f3fa`, `51f81ab1`).

Two separate builds of the version commit `d6d6f0a0` produced byte-identical source manifests, build receipts
and ZIPs. The packaged module passed 814 checks and nine host checks on portable hosts 1.13.0 and 1.13.1.
The loader recorded the expected module and worker payload hashes on both. Another 42 focused checks exercised
the packaged worker's directory handling, quota accounting and transfer completion.

The full prepublication gate took 42.7 minutes. Its sole failure was that the source had advanced to 1.10.11
while the published payload and the catalog still offered 1.10.10. Two unrelated Blinking LED checks that press a real key were withheld.
The payload commit `3c37f0f5` published the 357-file ZIP (51,791,625 bytes, SHA-256 prefix `ae62efb2`).
The catalog commit `15daab38` advertised it. All eight module payloads then passed the freshness check.

Master was fast-forwarded from `b78d5975` to `15daab38`. In the first few minutes after the push, GitHub's API already reported master at `15daab38` with the new catalog, and the published ZIP URL already served the new bytes, while `master/catalog.json` still returned the previous catalog. At 7:26 AM Pacific the catalog URL returned the committed file byte for byte, and the ZIP it lists matched the qualified archive. CI on `15daab38` passed (build.yml run 46448577199, 41.6 minutes).

The owner updated AgentBroker in the app on the maintainer's workstation at 7:46 AM, and the installed
`AgentBroker.dll` and `worker/AgentBroker.Worker.dll` matched the published package byte for byte. An update
at 7:30 AM had updated the app itself
(1.13.0 to 1.13.1) and left AgentBroker at 1.10.9, which still asks for a grant. After the module update both
Codex chats there listed `WakeIdle`. A check message to one of them was queued as a wake notice 1.6 seconds
after it was sent, the notice's run exited normally in 1.1 seconds, and the chat answered from its own address
with the one-time code. That chat was already in a turn and read the message through its own inbox check, so
this shows delivery, the queued notice and an exact-address reply, not a wake starting an idle Codex turn. The
reply reached the idle Claude session as a new turn. A wake into an idle Codex chat is still to be observed.

## 🚢 Released: v1.13.1 and Companion Studio 1.6.1 (2026-11-30)

When an updated companion pack installs beside an earlier copy, two cards can have the same name. Host 1.13.1
shows the installed ID on those cards as `Name (id)`, so you can tell which copy you are about to uninstall.
It compares visible names ignoring case and surrounding spaces. A unique name and the built-in companion keep
their usual captions. This is a host patch with no change to the module API (`a72cf69c`, `3442c1dc`).

Companion Studio 1.6.1 uses the same captions in its earlier-copy note. If Studio cannot read the library after
installation, the note identifies each visible member of the earlier copy by its installed ID (`c73ff70d`).
The skin folder picker belongs to the Studio window, so a second click cannot open another picker while the
first is open (`9fdb7b95`). A non-main pack member starts as a hidden helper when another member names it as
a literal `BornMascot` or `TransformMascot` target, its behaviours are all hidden and its sequences all end in
`SelfDestruct`. The author can change that choice during import (`aea28d11`). The converter also accepts Java
hexadecimal floating-point literals in literal action parameters and custom bindings. It preserves the original
text, including surrounding whitespace, for the host to interpret (`efa0a94c`).

Why Studio needs host 1.13.0. In 20 comparisons using the reader from five host tags, 1.10.0 and 1.11.0 read
`0x1p4` as text. Hosts 1.11.1 and 1.12.0 read it as 16, but also read it as 16 between non-breaking spaces.
Host 1.13.0 gives both Java results, 16 for the bare literal and text for the one between non-breaking spaces.
The pack has no feature declaration for that distinction, so an older host can load it and silently give
a different result. That finding changed Studio's minimum from 1.10.0 to 1.13.0 despite the unchanged API
(`38b3c14e`, `fcb416eb`, `3442c1dc`). Studio 1.6.1 can run on 1.13.0. Update the host to 1.13.1 to see the
same duplicate-name captions on the cards and in Studio's note.

The tooling changes accompany the host without a separate module release. PowerShell checks restore an absent
environment variable as absent. Windows PowerShell gets its own module search path when an installer check
runs through Python. Four previously uncovered offline scripts gained mutation cases, and the self-test
mutation driver stops grading if another build replaces a watched artifact (`9a97f47d`, `90733d43`,
`27a85b08`, `5e8a63a5`).

How it was built. Codex merged tooling (`8d51420e`), Studio and the host cards (`05ec6ba1`), then the converter
(`1c7d5bc3`). Claude reviewed the merge parents and the four Studio conflict resolutions. The fourth merge
(`994c8fab`) brought in the published AgentBroker 1.10.10 history and its Windows runner test from master.
The records review traced all nine removed backlog items in `20802f60` to individual FIXED entries. It also
found two guides still described an API change as the only reason to raise a module's minimum, and four ledger
rows that needed correcting, all fixed after the gate (`81482029`, `3ea8f819`). The helper rule requires a
reference from another member. The hardening inventory found one stale mutation and one whose replacement raised
an error (`ab14b21a`). Eight saved-value restores included the installer, with a separate deliberate unset.
Installer checks passed through three shell entry paths on the tooling branch, where the full runner still
reported two existing pin-check failures (`90733d43`). Before the push, the public privacy check refused one
unpublished commit message that quoted a Windows profile path. The branch was reworded with a message-only
filter, and a script confirmed that every commit kept its tree, author and author date, so the checks below cover the
same source trees; the ledger's two citations moved to the new ids (`34226636`). The released builds are not
those test builds: release.yml built the host packages and the Studio payload was built at publish, so each has
its own verification below.

Verification. The targeted checks ran before that rewording. On the converter merge (`1c7d5bc3`), all ten
Release x64 build summaries reported zero warnings. The portable app passed 148 Studio assertions, nine host
checks on the module and 502 WPF options checks including the four card-caption cases. Windows PowerShell 5.1
reported 1,397 passing hardening checks, and the built converter passed both its hex-literal and its Java
whitespace cases. All seven mutation inventories reported zero stale entries on that merge and again on
`994c8fab`. The integration gate on `3442c1dc` (44.7 minutes; 22 builds with 0 warnings; the seven AgentBroker
harnesses 4,704 assertions) exited 1 on Companion Studio's prepublication freshness alone. It ran with two
ShimejiConvert file-link controls degraded for lack of the symbolic-link privilege, and with the real-key checks
withheld. The text corrections after it were checked at their scope: the Windows PowerShell 5.1 hardening run,
both backlog checks and git diff --check.

The module-window soak passed on Companion Studio over five segments: handles, GDI and USER objects were flat
across the last segment, and private bytes trended down by 17.1 MB a segment. The fullscreen stand-down probe
passed. The leak soak could not run on the maintainer's desktop, where the owner's own fullscreen window stood
the test companion down, so it ran as build.yml's manual job instead (run 46409845561): 118 cycles, with
`SettledGrowth` GDI 0, USER -2 and handles -1 (bounds 16 each).

A real-app smoke on a test copy ran on a private desktop that was never switched to, with no real input and no
installed data. It loaded host 1.13.1 with all eight modules, including Studio 1.6.1. Two companions sharing a
name showed as "Smoke Twin (smoke-first)" and "Smoke Twin (smoke-second)", and a unique one as plain "Smoke
Solo". The folder picker's owner was the Studio window, which stayed disabled until the picker closed. On that
desktop the picker's Cancel button exposed no Invoke pattern and Windows refused the standard proxy's attempt to
focus it, so Cancel was pressed with a window message to that button. A helper-shaped member came up as a hidden helper before any edit. The smoke did not judge companion
visibility.

build.yml on the release head (`34226636`, run 46409834165) failed only at the module freshness check, naming
Companion Studio alone, the documented state before its publish. Of the steps it skipped behind that, the
catalog-integrity check passed locally (220 assets) and the module template check passed in the gate; the MSI
and author packages are built by release.yml. Master CI on the published head (`91b2607f`, run 46420889004)
passed in about 38 minutes. Its x64 build job skipped only its failure-only diagnostics, and the manual leak-soak
job does not run on a push.

The run on the tag (release.yml 46415282647) published v1.13.1 unsigned: the portable ZIP, the MSI, the
Contracts and ModuleKit 1.13.1 author packages and SHA256SUMS.txt; all four payloads matched SHA256SUMS.txt
after download. Companion Studio 1.6.1 was published after the tag (`1dba9514`; ZIP SHA-256 prefix 94200695,
576,303 bytes),
with the module template's default moved to 1.13.1 (`a8872961`) and the catalog advertising both (`91b2607f`).
The public catalog and Studio ZIP were verified byte for byte against the committed ones.

Still open. The owner has the MSI upgrade walk over a running installation in SMOKETEST.md, section K.
`N-studio-literal-feature-01` tracks a feature declaration for just the converted packs that need the new
reader. That would let older hosts refuse those packs by name and let Studio return to its API minimum.
`N-guards-concurrent-build-01` remains open for the AgentFlow and diagnostics mutation drivers.
`N-tools-msbuild-node-nuget-path-01` remains open to disable MSBuild node reuse in the isolated gate and check
that its workers exit. The relative NuGet path reported in the original incident was not reproduced. The
attachment fixes are waiting for the separate AgentBroker 1.10.11 release.

## 🚢 Released: AgentBroker 1.10.10 (2026-11-30)

The backlog campaign of 2026-11-29. Right after 1.10.9 shipped, the owner asked for wake to be on by default for both
Codex and Claude chats. Two lanes went into this release: wake on by default, and a sender guard so that only mail the
broker can verify may wake a chat. A third change, a retry when Codex starts its AgentBroker connection, came from
triaging the 1.10.9 acceptance. Only the AgentBroker payload changed. The other seven module zips stayed current, and the
host is unchanged.

What changes in use. "Wake idle Codex chats with a queued notice" is on by default. A new install starts with it on. A
1.10.9 install reads it as on after the upgrade, even where it was saved off, and the next choice saved in the pane is
kept from then on. Claude
wake is also on for a new install, and an existing install keeps its saved choice. A chat no longer needs a grant: an
eligible VS Code Codex chat can be woken unless the owner stops waking it in the pane. A stop is kept by chat and Codex
home and survives restarts. The pane reports a stop or an allow as done only when the running broker confirms it. Only
verified mail can wake a chat: mail verified through the owner's Windows account, through a required local broker token,
or from a paired broker. A program running under the owner's own account can still relay mail that qualifies; that
accepted residual is N-broker-sender-relay-01 in BACKLOG.md. Other mail is accepted mailbox-only: it is available in the
inbox and wakes no one. Mailbox-only mail addressed to a paired broker that does not yet support that route is held on
this broker, as the owner decided. The receipt explains why, and the message keeps its original expiry. A legacy message to a paired broker that was still waiting, never attempted, at the
upgrade also leaves only through the mailbox-only route. After a rollback to 1.10.9, those legacy messages follow the
old ordinary route again, as the owner decided; mailbox-only mail written by 1.10.10 is not visible to 1.10.9; and an
ordinary refusal receipt can again create a notice that wakes a chat. Re-upgrading restores unexpired mailbox-only mail. When Codex starts its AgentBroker connection,
initialization now retries eligible transient failures for up to six seconds, so a broker restart at that moment no
longer has to leave the chat without AgentBroker's tools. That reproduced gap is one possible cause of the 1.10.9 report
of a Codex chat without the tools; the reported error alone does not establish the cause.

Found on the way. Running every inventory on the integration tree exposed nine stale pin-diagnostic controls on store
and federation code that the sender guard had rewritten. Codex re-pointed them, strengthened two fixtures, and each of
the nine failed its own named check when mutated; one of them also trips an existing benchmark witness, recorded as an
expected overlap. The assertion floors were set to the measured counts (Worker 2,643, Network 349), and removing one new
check group from each failed its floor. The first Network run graded SURVIVED only because the runner missed
PowerShell's wrapped error text; the matcher now collapses whitespace, and the same log regrades FIRED. Codex's clause
review of the first candidate found the version note overstating the wake rule, because it named only the Windows
account and a paired broker, and its pre-push review found the catalog still describing "opt-in native agent adapters".
Both were corrected before the push.

How it was built and checked. A Claude agent wrote the wake lane. Codex reviewed its design and then its code over three
rounds. Codex wrote the startup retry and the sender guard, the lead reviewed each step, and the owner decided the hold
and rollback questions. The integration gate on 289a845c (38.6 minutes; 22 builds with 0 warnings; the seven AgentBroker harnesses
4,704 assertions) exited 1 on prepublication freshness alone; freshness passed on the published head. It ran with two ShimejiConvert
file-link controls degraded for lack of the symbolic-link privilege, and with the two real-key checks withheld. The one
worker file both lanes changed, LocalControlServer.cs, has eight mutation cases, and all eight fired on the merged tree.
The first candidate was byte-qualified by Codex and then superseded by the note fix. The released payload went through
the bound provenance route at df7fc7f0: one stamped Build (357 files, receipt D46CEDA5), VerifyOutput before and after a
full snapshot, the module gate, the standalone packaging check, a bound repack reproducing the ZIP hash (3516EC9D,
51,788,284 bytes) and a full tree compare. The 1.10.9 compatibility matrix passed all 34 cases on the Core inside that
payload. Codex built the same commit from a clean checkout and matched the manifest, the receipt and the whole ZIP byte
for byte. The release route is the one the owner chose for 1.10.7 to 1.10.9: publication followed by the in-app module
Update, taken again under the owner's standing approval. Before the push, the range privacy check passed over 22 commits.
Master moved from 0dcb3995 to 858915a7, and the public catalog and ZIP were verified byte for byte against the committed
ones. Master CI (build.yml 46380425456) then failed on 858915a7 in the Worker harness at ADMISSION_OS_LOOPBACK. GitHub's
hosted Windows runners run as administrators, and the product correctly refuses to trust an elevated process even for
the same account, while the test expected the same-account answer. The unchanged harness failed the same way when run
elevated on the maintainer's workstation. The test now reads the process token, checks each token class under its own
label (the elevated one also requires the live socket to resolve to the test process) and prints which one ran; this is
31adcd9a, test source only. The whole Worker harness passed both elevated and unelevated, and two hand-run mutations each
failed the intended check. Master CI (build.yml 46392238298) passed on 31adcd9a in about 30 minutes. It printed
"ADMISSION_OS_TOKEN: elevated=true" and passed ADMISSION_OS_LOOPBACK_ELEVATED, which confirms the runner was elevated. The x64
build job skipped only its failure-only diagnostics. The separate manual leak-soak job did not run on this push.

Still open: the owner's in-app update and a real-app check that Claude and Codex chats wake each other; AgentBroker
1.10.11, whose attachments lane is approved and frozen; the tooling lane, approved and merging after this release; and a
host and Companion Studio release for the studio and conversion lanes.

## 🚢 Released: AgentBroker 1.10.9 (2026-11-29)

The Codex wake campaign. On 2026-11-28 a test on the maintainer's workstation showed that the Codex engine's own queue
(`codex queue --thread <id> --message <text>`, run directly with the vendor CLI) started a turn in an open, idle VS Code
chat, and the owner asked for 1.10.9 to use it. Only the AgentBroker payload changed; the other seven module zips stayed
current, and the host is unchanged.

What changes in use. With Codex discovery on, AgentBroker can find open VS Code Codex chats from the engines' thread
writer locks (the production worker no longer constructs the old pipe route), and a listed chat can read and reply to mail
on its own `codex:` address. A new switch, "Wake idle Codex chats with a queued notice", is off by default, and the old
Codex wake switches opt nothing in. When it is on, a granted, eligible VS Code chat can be asked to take a turn: the broker
checks the chat's engine (the single holder of the chat's writer lock, its running program against the file on disk, the
OpenAI signature) and can queue one fixed notice asking the chat to check its inbox, never the sender's text. An eligible
call can enroll its verified chat, or the owner can grant it in the pane, which lists chats and grants, grants or stops
wake, and, once it has a report from the running broker, says when that broker and the saved switch differ. Discovered
Codex Desktop app chats can read mail; queued wake currently supports VS Code only. A successful queue receipt reports that
the notice was queued; an inbox read or a correlated reply shows the chat picked up its mail, and neither establishes what
started the turn.

Found on the way. An independent audit of the 1.10.9 documentation found 31 of 131 sentence rows in the technical guide,
the in-app guide and the design register false or in need of narrower wording, and five adjacent agent-facing instructions
needed the same care, among them the whoami description advertised to MCP clients and the card returned on initialize; all
were corrected, and checks now refuse the old whoami wording. The candidate gate on 4da7282d found that the Worker test
floor's contract still pinned an older value; the floor now covers both new check groups (2,544 assertions), and removing
the 48 provenance checks from the normal run drops it to 2,496 and fails.

How it was built and checked. A Claude design agent wrote the design and Codex reviewed it twice (rework, then approval
with changes). Lane V, the Windows provenance (the stdio bridge's input channel, the loopback socket owner, the
running-image comparison, the suspended launch in a private job), was written by Codex and reviewed by the lead; lane Q,
the delivery side (discovery, grants, the gates, receipts, the switch, the pane and the docs), was written by a Claude
agent and reviewed by Codex over five rounds. Codex also exercised the host's real WPF pane and the real module in a test
process with synthetic data, including a stale selection that must never act on another chat. Before publication, the
GUI's own codex.exe ran `queue --help` under the launch environment with an isolated home; all 13 re-pointed module
mutation cases fired on the integration tree; and the final gate on e3744281 passed apart from the expected
publish-freshness line (43.7 minutes; 22 builds with 0 warnings; the normal Worker run 2,544 assertions; the seven
AgentBroker harnesses 4,586), read independently by Codex. It ran with two ShimejiConvert file-link controls degraded for
lack of the symbolic-link privilege and the two real-key checks withheld. The payload went through the bound provenance
route at e3744281: one stamped Build (357 files, receipt 5D9DD18B), VerifyOutput before and after a full snapshot, the
module gate (800 assertions), the standalone packaging check, a bound repack reproducing the ZIP hash (31017EA2,
51,756,021 bytes) and a full tree compare, and Codex independently matched the 219 source files the manifest declares to
their Git blobs and all 357 ZIP members to the receipt. The release route is the one the owner chose for 1.10.7 and
1.10.8, publication followed by the in-app module Update, taken again under the owner's standing approval. Before the push
the range privacy check passed over 29 commits; master moved 79c73c88 to 6e6ac6c7, and the public catalog and ZIP were
verified byte for byte against the committed ones. Master CI (build.yml 46265398114) passed on 6e6ac6c7 in about 37 minutes, with only the failure-only diagnostic step skipped, as on any green run; its time-budget step reported 41% of the 90-minute budget.

Still open in BACKLOG.md: the owner's installed two-chat acceptance in VS Code, which decides N-broker-codex-endpoint-absent-01;
queued wake for Codex Desktop app chats; the owner's standby skill reading an old mailbox only once after a move; the
exact-thread eligibility report; a test that can fail when its launching process exits early; and two coverage areas that
run degraded on this workstation (two file-symlink checks, and a SourceLink positive witness that exists only as a
synthetic fixture).

## 🚢 Released: AgentBroker 1.10.8 (2026-11-28)

The AgentBroker backlog campaign. The 34 open AgentBroker items in BACKLOG.md at 6b371cd8, ModuleKit's held half of
N-fulltier-1123-06 and three carried CI and gate items (CI-1106-02, CI-1106-01, RS-1106-03) went through six lanes, and each
came out with one disposition: 24 closed in docs/BACKLOG-CLOSED.md with the entry as filed, 11 still open with what
remains written down, the three carried items closed on their own lines, and 14 new findings filed. Only the AgentBroker
payload changed; the other seven module zips stayed current, and the host is unchanged.

What changes in use. When the Codex connection endpoint the broker uses is not in the pipe listing, Status reports
`codex_endpoint_not_listed` at once, and a refusal about a `codex:` or `claude:` address carries the adapter's latest
discovery failure (`guidance.nativeDiscoveryFailure`), instead of a generic `adapter_unavailable` after a timeout; the
report claims no cause and the next pass looks again. The pane shows the worker's exit code when it stops and explains
exit 73, shows this broker's short ID and name in a "This broker" row as other workstations list it, gives four ordinary
client states as the state (the tray keeps the full sentence) without promising a wake, and gives a paired broker's clock
remedy once after the warnings. A forward to a paired broker whose connection times out before connecting is deferred
and retried instead of settling Uncertain, and a paired broker's own refusal no longer reads as the recipient's. A shared
attachment pull disposes its cancellation source once, and attachment quotas recount when the attachments folder comes
back after being a junction or missing.

Found on the way. On 2026-11-28 the private `\\.\pipe\codex-ipc` endpoint the Codex native adapter connects to was not
in the pipe listing on the maintainer's workstation in three snapshots taken with Codex running in VS Code (the desktop
app was not running), matching an upstream report for current desktop builds. If the endpoint is gone on current Codex
builds, native Codex discovery and idle wake are unavailable even for open chats; it is filed as
N-broker-codex-endpoint-absent-01, and 1.10.8 reports it rather than working around it. The native lease-gap question was
answered from the live broker's event trace: for the Codex row lapses that returned within an hour, an admission grace of
10 s would have covered 8.82% of the unaddressable row-seconds and 30 s 21.47%, so the grace was declined and a rule that
keeps a router-listed row addressable for Receive is recorded as the next step, to be verified live once Codex rows are
discovered again.

Tooling. The CI readiness test that failed master CI three times (twice at 905c03b9, once at 6b371cd8) gives each node child a 60 s budget and names a timeout,
an unexpected exit and a failed teardown without one hiding another; build.yml reports the job's share of its time budget
and warns past two thirds; the isolated gate removes inherited Git identity variables for its run; both AgentBroker
mutation runners record their final artefacts on every exit path and print a verdict that agrees with their exit code.

How it was built and checked. Lanes N (native delivery), F (federation), U (the owner's pane requests) and T (tests,
tooling, CI) were written by Claude agents and reviewed read-only by Codex; lane P (attachments) was written by Codex and
reviewed by a Claude agent; lane R (research on reopening a closed Codex chat) was read by Codex. Every code lane went
through at least one follow-up round, lanes N and T a full rework. ModuleKit's half of N-fulltier-1123-06 was held: it
leaves the shipped ModuleKit bytes unchanged, and landing it would have republished seven modules for nothing. The gate on
51384e87 passed apart from the expected publish-freshness line (40 minutes; 22 builds with 0 warnings; the seven AgentBroker
harnesses 4,449 assertions), with a script read and Codex's read of the raw log; it ran with the opt-in rollback
compatibility check not run, two file-link controls degraded for lack of the symbolic-link privilege, and the two real-key
checks withheld. A records and version-note correction after it was checked at its scope. The payload went through the
bound provenance route at 3b913820: Prepare, one stamped Build (357 files, receipt 03ECB438), VerifyOutput before and after
a full snapshot, the module gate (780 assertions), the standalone packaging check (54), a bound repack reproducing the ZIP
hash (7E868CDC, 51,683,944 bytes) and a 357 of 357 tree compare, and Codex independently matched 203 of 203 frozen sources
to their Git blobs. The owner chose installed acceptance through the in-app module Update after publication, as for
1.10.7. Before the push, the range privacy check passed over 50 commits; master moved 6b371cd8 to 4077c818, and the public
catalog and ZIP were verified byte for byte against the committed ones. Master CI (build.yml 46220374560) passed on 4077c818 in 38.7 minutes, with only the failure-only diagnostic step skipped, as on any green run; its new time-budget step reported 42% of the 90-minute budget, and the reworked readiness test's slowest child took 2.5 s of its 60 s budget.

Still open in BACKLOG.md: the four pane items' installed and two-workstation acceptance; Claude Code's own reconnect after
a long worker outage; the waiting-mail handler measurement; the whole guards catalogue under the strict grader; the
native lease-gap rule and the eligibility observations, which need Codex native rows to be discovered here again; and
ModuleKit's held half. Outside it, the 1.10.6 owner checks N-2a and the cross-process attachment smoke still wait on the
owner's app.

## 🚢 Released: v1.13.0 and six module updates (2026-11-28)

The backlog burn-down release. Every open BACKLOG.md item outside AgentBroker at bfbdda9f, 111 in all, went through six
lanes and came out with one disposition each: 94 closed (FIXED, CLOSED-VERIFIED, DECLINED-MEASURED or ACCEPTED-RECORDED,
recorded in docs/BACKLOG-CLOSED.md with the entry as filed), 14 still open with what remains written down, 3 moved to the
AgentBroker campaign, and 14 new findings filed. Host 1.13.0 is a MINOR: two optional Contracts interfaces, both checked
with `as` so an older module or host is unaffected. `IHotkeyRegistration` says whether a registered hotkey took and, if
Windows refused it, why; `ICompanionInstallNew` installs a companion only into a folder it creates itself, with a no-replace
publish, and lists the library or fails with a reason instead of returning a partial list.

Modules. Fortunes 1.2.3 repairs a pack on disk the loader refused only while it is still the file that was shown, and
writes every new pack create-new. Remembrance 2.11.0 keeps the cloud key and its proof in one record that only Validate
proves, against the provider's origin; a summary goes only to the destination still on screen when the transcript leaves;
Whisper setup checks downloads against the publisher's SHA-256 before naming them. Companion Studio 1.6.0 never writes
another pack's folders: an updated pack installs beside the earlier copy, and on 1.13.0 fresh folders use the create-new
install. AI Brain 1.8.0 shows whether the Ask hotkey registered and needs host 1.13.0, so it was published after the
tag. Reminder 1.3.2 and AgentFlow 1.12.6 carry smaller fixes. Each module's Version line has its changelog. Host-side,
module downloads no longer send the Windows sign-in to an authenticating proxy; only the app's own Check, Install and
Update buttons do (N-host-module-proxy-optin-01 holds the per-call opt-in for later).

How it was built. Four lanes merged (A written by Codex and reviewed by Claude; B, D and E built by Claude agents and
reviewed by Codex, between two and five rounds each). Several reviews ended in a smaller fix rather than another round:
Studio's earlier-version replace was withdrawn for "install beside" when three rounds kept finding overwrite paths in a
multi-folder replace, and the unconditional writes that predate this release were filed rather than half-fixed
(N-studio-pack-conditional-write-01). Two lanes stayed out: the catalog's per-member tick variant
(N-shipped-shimeji-tick-01) after its third review found four more data-loss paths, and the Teams captions source
(N-remembrance-captions-01), which waits for the owner's probe of a real meeting. ModuleKit's half of one lane E item was
held back too, because any ModuleKit commit makes every module zip stale and AgentBroker's zip is republished only
through its own provenance route (N-fulltier-1123-06).

Verification. One full gate on the candidate, whose failures were AI Brain's floor check (which the version step had
raised), the module versions waiting for their publish, and three mutation cases pointing at lines a lane had moved;
the first and last were fixed and verified at their scope. The private corpus: Studio
accepts 377 of 381 packs (375 at 1.12.0) and 914 of 918 image sets prepare, with no pack that was accepted refused, and
the classic path is unchanged. A real-app smoke on a test copy: startup with all eight modules loaded at their expected versions,
Install pack's first install, a cancelled same-pack reinstall and an updated pack beside it with the first copy's bytes
unchanged, and the changed panes. Each republished zip differs from the one it replaces only in its own assembly,
ModuleKit's commit stamp and its deps.json version. build.yml on the tagged commit (46175660333) passed every step up
to the freshness check, which failed on AI Brain alone, as the release checklist documents for a module waiting on the
host being cut; the catalog-integrity and module-template checks it skipped behind that were run locally and passed.
The run on the tag (release.yml 46178127085) published v1.13.0, unsigned: the portable ZIP, the MSI, the Contracts and
ModuleKit 1.13.0 author packages and SHA256SUMS, each asset checked against that list after download. AI Brain 1.8.0
was published right after, with the catalog commit that offers 1.13.0 to installed apps.

Still open from this release: everything in BACKLOG.md's "Filed by the 2026-11-28 backlog burn-down" section, the two
held lanes above, ModuleKit's half of N-fulltier-1123-06 and N-bd-w14-review-12 for the next AgentBroker payload release,
and the narrowed parity items (N-parity-1107-03, N-shimeji-script-draw-sites-01, N-bd-parity-host-1-04,
N-bd-host-mute-1-04).

## 🚢 Released: v1.12.0 and Companion Studio 1.5.1 (2026-11-24)

The fifth release of the Shimeji runtime campaign, and the one its owner asked for: every Shimeji-EE action family
converted, run, and shown side by side with the real Shimeji-EE 1.0.23 runtime. Host 1.12.0 is a MINOR: two new
companion format features, `statements` (SafeScript programs with statements, `var`, `++`/`--`, `typeof`, script
globals per action activation, companion references through `getMascotWithAffordance`, `getBounds` and
`anchor.translate`) and `pages` (sprite sheets on further pages, one per frame size, for members no single sheet
holds), plus WAV clips read the way javax.sound reads them and a declared clip of up to 8 MiB. A 1.11 host refuses a
companion that uses either feature by name; there is no module ABI change. Companion Studio 1.5.0 carries the converter
that emits them, and its "Import with recovery" now also drops an audio clip the host cannot carry, naming it. Studio
1.5.1 followed within the hour: the page-memory fix below changed the host loader Studio compiles in, after 1.5.0 was
already on the catalog, and build.yml's freshness step refused the stale payload on master. An install takes an update
only from a higher version, so the fix shipped as 1.5.1 rather than as a second 1.5.0.

Parity. The paired comparison against the instrumented real runtime grew from 58 scenarios (1.10.0 converter and
host) to 176 directed synthetic scenarios plus 20 scripting-idiom scenarios, rerun on the 1.11.2 build and on the 1.12.0
candidate with the same verdict for every scenario: 153 exact; seven recorded policy differences, now graded
mechanically by the comparer's `--campaign-shape` (birth-cap, window-off-plays five times, complexmove-guarded);
fifteen unjudged (fourteen Mute cases where the real runtime itself errors or the harness aborts, and the missing
next-behaviour case, policy next-missing-dropped); one deliberate RNG control. Every action family in
tools/ShimejiConvert/ACTIONS.md now has paired evidence, including Turn, Mute, SelfDestruct, ScanJump, ComplexMove,
ComplexJump, FallWithIE, JumpWithIE, the four Broadcast classes, Look, Offset, BringToFront, toggles and scripted
conditions. The twenty scripting scenarios, which the 1.11.2 converter refused, are all exact.

Side by side. Every paired scenario has a video (tools/ShimejiParity/video/render_pair.py): the two runtimes' traces
drawn frame by frame from the pack's own sprites, labelled as reconstructions, refused when the traces are
cross-wired, with a sidecar binding the scenario, traces, sprites and renderer by SHA-256. Ten of the owner's own skins
were run for 60 seconds on both runtimes; their scripts draw random numbers, which the graded harness cannot yet
attribute (N-shimeji-script-draw-sites-01), so they were recorded through the oracle's separate, ungraded
visual-observation mode, and all ten draw the same picture on every tick. Seven real-window pairs (both GUIs, recorded
on a fresh private desktop with a watchdog that restores the owner's desktop) show z-order, breeding, transform,
interaction and three real skins. The videos and the skin runs stay with the private evidence.

Corpus. Studio accepts 375 of the 381 packs in the private test corpus (341 at 1.11.2), and 911 of 918 image sets
prepare (857), with no pack that was accepted refused: expressions 17 packs, sheet grid 8, sound limits 6, scripted
Affordance, unknown border and a truncated WAV one each. Five of the 375 convert only under recovery, with audio past
one document's capacity dropped and named (N-shimeji-large-audio-01). Six remain refused
(N-shimeji-corpus-refusals-01).

How it was built. Codex led the oracle, the converter and the scenarios; Claude coordinated and led the host lanes,
three of them built by agents from written specs. Every lane was reviewed by the other side before it merged, and the
reviews were not a formality: the WAV parser went back once (data before fmt), the paged sheets once (a right-only
pose skipped its cell check), SafeScript twice (five false accepts measured on the real runtime), the renderer twice.
The integration gate then caught three defects no lane had run into (the paged loader decoding base64 itself against
F318, an orphaned doc summary, ten mutation guards pointing at code the lanes had changed) and one pre-existing gate
wrapper defect (N-gate-isolated-temp-01). Codex's review of the F318 fix found the last one: the parsed graph a
companion keeps for its life still held every further sheet page's base64 and, after the fix, its proven bytes too.
The loader now clears both once the frames are staged, and a window self-test check fails if either survives.

Still open: the six refused corpus packs (N-shimeji-corpus-refusals-01); the fourteen Mute cases the real runtime
cannot finish (N-shimeji-mute-source-faults-01); attributing the random draws real skins' scripts make, so their runs
can be graded rather than only watched (N-shimeji-script-draw-sites-01); and the follow-ups filed at this release
(N-shimeji-large-audio-01, N-shimeji-import-memory-01, N-shimeji-affordance-literals-01,
N-shimeji-pages-thumbnails-01, N-shimeji-safescript-approx-01, N-gate-isolated-temp-01). build.yml on the tagged
commit failed once on the known Remembrance shutdown flake (N-remembrance-pull-shutdown-flake-01, its second
occurrence) and passed every step when that job was rerun. The run on the tag (release.yml 45553393605) published
v1.12.0, unsigned: the portable ZIP, the MSI, the Contracts and ModuleKit 1.12.0 author packages and SHA256SUMS, each
asset checked against that list after download.

## 🚢 Released: v1.11.2 and eight module updates (2026-11-23)

The fourth release of the Shimeji runtime campaign, and the first after its code audit and backlog burn-down. Host
1.11.2 is a PATCH: the burn-down's fixes, with no new capability and no ABI change. It was tagged v1.11.1 first; that
release run stopped before publishing anything, in a NuGet privacy test whose freshness window began at a precise
clock reading while the file system stamps writes from a coarser one, so a file written at once could look older than
the window (the same test had passed in build.yml on the same commit). The window now opens two seconds early, the
two refusal cases still sit ten minutes outside it, and 1.11.2 is that commit plus the version step. The v1.11.1 tag
stays, with no release. The first v1.11.2 run then reached "Test the build being released", a step that had never
run on a tag, and stopped again before publishing: the release job's shallow checkout lacked the history the AgentBroker
provenance rules test needs. release.yml now checks out with full history, as build.yml does, and was dispatched from
master for the same v1.11.2 tag. That run's other failure, a Remembrance self-test check that passed everywhere else, is
filed as a CI timing flake (N-remembrance-pull-shutdown-flake-01). Every module zip was republished
from one `build.ps1 -Release` build under PowerShell 7.6.5, so none carries a build-machine path any more (the
previous Reminder zip's embedded symbols held one): Fortunes 1.2.2, AI Brain 1.7.1, Companion Studio 1.4.1, Reminder
1.3.1, Remembrance 2.10.1, Blinking LED 1.0.9 and AgentFlow 1.12.5. AgentBroker 1.10.7 is a PATCH that picks up the
shared code (ModuleKit without a Source Link record, the SDK warning level, the worker publish's junction refusal, its
self-test starting cmd.exe by full path); the broker campaign's next release is renumbered 1.10.8.

AgentBroker went through its bound provenance route at 736ae8a: Prepare, one stamped Build (357 files, receipt
7ECDB184), VerifyOutput before and after a full snapshot, the module gate, the standalone packaging check (54
assertions), a bound repack that reproduced the ZIP hash (5904E71E) and a 357 of 357 comparison of the extracted ZIP
against the receipt. The route asks for installed acceptance before the payload commit; the owner, as the only user,
chose to accept it through the in-app module Update after publication instead, and that check, with the owner's test
of the deployed host update, stands in for RELEASE-CHECKLIST step 6 (live smoke), as decision 153 provides.

Verified before the tag: the gate on the version step (0691ae2), whose only failure was the expected
publish-freshness line for the eight modules not yet republished; the full tier on bdbf5c2, after which, up to the
v1.11.2 tag, only four test files, the backlog, the module payloads, the catalog and the host version changed. Soaks passed: the resource soak's settled growth from cycle 40 to
80 was 0 GDI objects, 0 USER objects and -1 handles (one interval, so a hint), and the module window soak's private
bytes fell 2.1 MB a segment over 5 segments against a +16.0 MB bound. The guards harness graded all 3556 cases: 2046
FIRED, 1498 COLLATERAL, 8 WRONG, 2 NOT RUN, 1 SURVIVED and 1 BROKEN. Triage found no release blocker: every guards
finding predates the release candidate's code. The SURVIVED case was an equivalent mutant and is retired, the BROKEN case was
stale and is re-aimed, the installer harness's grader now reads the line the shutdown check really prints (6 of 6
variants FIRED), and the rest are filed (N-fulltier-1123-03 to 06; the two NOT RUN cases press real keys and are
withheld by design). AgentFlow, runtime hardening (693 of 693), diagnostics (250 of 250) and the audits passed, and
the private corpus converted identically. Before the push: the range privacy check over 584 commits with a planted
failing witness, a binary identity scan of every zip the range adds (0 carrying, with a positive control on master's
previous zips), an upstream-source line check (licence texts, imports, annotations and one declaration in a synthetic test
stub, no copied code), one author identity on
every commit, and no private name.

Not claimed. No action family has a supported parity verdict yet (tools/ShimejiConvert/ACTIONS.md): the 58 paired
scenarios against the real Shimeji-EE 1.0.23 runtime (52 exact, 4 recorded policy differences, 2 open on error-message
wording) ran on the 1.10.0 converter and host, and ACTIONS.md records no paired comparison of the current
map/2 lowering. Nothing here claims policy
qualification, Mute parity or receiver parity. Companion Studio still accepts 341 of the 381 corpus packs, as at
1.11.0.

Still open: the paired parity rerun on this build and scenarios for the action families with converter checks only;
side-by-side recordings for the owner; the 40 refused corpus packs (scripted conditions the expression engine cannot
parse, oversized sheets, sound limits); N-fulltier-1123-03 to 06. The run dispatched from master for the tag (release.yml 45223529798) published v1.11.2, unsigned: the portable ZIP, the MSI, the Contracts and ModuleKit 1.11.2 author packages and SHA256SUMS, each asset checked against that list after download.

## 🚢 Released: v1.11.0 and Companion Studio 1.4.0 (2026-11-06)

The third release of the Shimeji runtime campaign. Host 1.11.0 is a MINOR with no ABI change. Tick companions accept
WAV clips (`<sound format="wav">`, feature `wav`: PCM of 8 to 32 bits and float, while ADPCM, mu-law and A-law are
refused by name), every clip's decode is capped at 60 seconds, frames may be up to 768 px a side and a clip that
declares its format up to 4 MiB, and a companion staged smaller than its author asked says so once in the log. The
parity trace now writes the original program's behaviour names where conversion renamed one, and a parity run whose
trace could not attribute a name ends in error instead of reporting complete.

Companion Studio 1.4.0 (MinHostVersion still 1.10.0, since it calls no newer host member) carries the converter work
that 1.3.0 held back. It lowers Japanese-vocabulary documents, anonymous nested and instant embedded actions,
hotspots and affordance offers, Toggleable behaviours, custom variables and `${}`/`#{}` expressions, ignores the
attributes and children the original program never reads, and turns pose sounds into named WAV clips checked by name
against the host's size and decode limits. On the private test corpus the share of packs it accepts went from 0 of
381 to 341 (857 of 918 image sets). A pack whose next list names a behaviour it does not define is refused, with
"Import with recovery" offered: it converts again without those entries, lists each one in the pack report before
Install, counts it in its member's "not converted" and keeps saying in the status that the pack was converted with
recovery. The original program would stop every companion when such an entry ended, so dropping it is a recorded
divergence. An image set the original program would not load is skipped with a warning, and a pack whose main or
startup member is skipped is refused. A host older than 1.11.0 refuses a WAV companion by the feature's name.

Verified before the tag: the full gate on the candidate (9fa2a60) passed apart from the expected publish line for
petstudio; the lane regression (CoreTests 149 groups, security, the Shimeji window self-test, source invariants under powershell.exe, Studio and converter builds and selftest, the three slices replayed
against the real runtime's traces with no differing row); the ten source-name scenarios exact against the real
Shimeji-EE runtime; the 60 synthetic parity scenarios identical to the previous baseline apart from an empty
`sourceNames` field in the parity maps; the private corpus unchanged at every pack and image set; Companion Studio's
two self-tests. Real-app checks on test copies (their own data root, no real input): Studio's pack import, strict
refusal and recovery path, 102 of 102 checks; a 700 px tick companion with a WAV clip walking at full size; a pack
companion arriving as its egg and hatching in place. The release workflow published v1.11.0, unsigned, and
Companion Studio 1.4.0 was published after it. Light tier by the owner's decision.

What review and the real app found that the self-tests had not: Codex reviewed the recovery and skipped-image-set
designs and the pack API changes behind them, with its own tests and mutants. The real-app check found that a
recovered member's row read "0 not converted", that the analysis overwrote the recovery status about two seconds after
it appeared, and that a pack with no member prepared still offered to open one; all three were fixed before the merge
and checked again in the real app.

Known and pre-existing (1.10.0 has it too): when Windows moves the app's audio stream to another output endpoint
right after it starts (per-app output routing does this), DirectSound stops the buffer without an error and the app
then stays silent for two minutes before it tries again. It is first in the backlog.

Still open: the owner's install of 1.11.0 on the development machine; the manual SMOKETEST.md walk; the 40 corpus
packs the converter still refuses; the full tier; the code audit and backlog burn-down.

## 🚢 Released: v1.10.0 and Companion Studio 1.3.0 (2026-11-05)

The second release of the Shimeji runtime campaign. Host 1.10.0 is a MINOR with two additive ABI members:
`ICompanionPackPreview.SpawnPackPreview` previews every member of a pack in one preview namespace (an egg arrives and
hatches, Transforms and Breeds reach the other members, an installed pack with the same id is never touched), and
`CompanionTypeInfo` carries each installed type's `PackId`, `PackMember`, `PackRole` and `PackHidden`. The preview is a
separate interface rather than a new `ICompanionManager` member, because ModuleKit's denying manager ships in every
module's zip and modules implement the manager in their own self-test doubles. Companion Studio 1.3.0 (MinHostVersion
1.10.0) imports a Shimeji skin with several image sets as one pack through the converter's production API, previews the
whole pack and installs it, and on a second install replaces the earlier one under the same ids instead of adding
copies that would never run. It was published after the release workflow finished, so a 1.9.0 host was never offered
a Studio it could not load.

Host fixes since 1.9.0: a module's StopSound never cuts the engine's own sounds or a companion's clips; a named tick clip
with a probability or a loop is refused; a re-initialised bordered action keeps its border; a pack's startup behaviour
runs once the drop-in lands, stays pending until it ends of itself (an egg dragged off mid-hatch hatches at its next
landing), is skipped when the user turned it off and is cancelled by a Transform; a Transform that cannot enter its
behaviour keeps the companion; a pose is drawn from the sheet of the type whose action holds it, so after such a
Transform the companion keeps showing the old type's image as the source does; a failed birth reports its fault before
its refusal; repeated engine faults are logged three times and then once as suppressed; the drag and hotspot trace
events are written.

Verified before the tag: the full gate on the candidate (ace78fc) passed apart from the expected publish line for
petstudio; the lane regression (CoreTests 149 groups, security, the Shimeji window self-test, source invariants under
powershell.exe, Studio and converter builds and selftest, the three slices replayed against the real runtime's traces
with no differing row); Companion Studio's module self-test and the module-host self-test on a 1.10.0 build. Real-app
checks on test copies (host and Studio only, their own data root, no real input): a two-member pack previewed whole
(the 32 px egg arrived and hatched into the 64 px main member, Remove preview took it away, nothing was installed or
saved), installed, imported again with a changed role, Cancel changed nothing, and Replace kept both ids. The release
workflow published v1.10.0, unsigned. Light tier by the owner's decision.

What an independent review and the real runtime found that the self-tests had not: the startup behaviour's hand-over
dropped a just-landed companion in again when the user had turned that behaviour off, a Transform left the old type's
startup name pending, and an egg dragged off mid-hatch could drop in from the sky forever; the real Shimeji-EE runtime,
now writing the same trace contract as the host (28 of 31 directed scenarios exact), showed the host drawing the new
type's sheet at the old type's frame index after a failed Transform. Five Studio items from the same review (a member
switch keeping the opened path, retries adding copies, partial-install text, a stale editor, a tooltip on a disabled
button) were fixed before the merge.

Still open: the owner's install of 1.10.0 on the development machine; the manual SMOKETEST.md walk; sounds by ear, the
Pets-pane rows and a Studio click-through in the installed app; the converter that turns a real Shimeji skin into a
tick-clock companion still refuses every pack in the private corpus (the first blocker is a root schema attribute the
source never reads), which is the campaign's next lane; the oracle's review fixes; the full tier.

## 🚢 Released: v1.9.0 and Companion Studio 1.2.0 (2026-11-05)

The first release of the Shimeji runtime campaign (plan of 2026-11-04: every Shimeji action converts and runs, proven
against the real Shimeji-EE 1.0.23 runtime). Host 1.9.0 is a MINOR with no plugin-ABI change: it runs companions written
for the Shimeji runtime, a tick-clock animations.xml on the source's 40 ms clock, with its actions, behaviours,
expressions, lifecycle (Breed, Transform, SelfDestruct, eggs that hatch), social actions (scan, interact, two companions
meeting), window actions (opt-in per companion and off by default; off, the animation plays and nothing moves), sounds,
per-pose geometry, packs whose members name each other by the source's image-set names, and per-companion switches in
the Pets pane. Classic companions are unchanged. Companion Studio 1.2.0 opens, checks, previews and installs such a
companion one pack member at a time. The converter that writes these documents from a Shimeji skin is still a test path
in this release, so nothing a user imports today becomes a tick-clock companion. Two agents built it: Codex led the
oracle (the official source rebuilt on a pinned JDK 8 with a test seam) and the converter; Claude led format, host,
comparer and coordination, and each reviewed the other's code before every merge. The parity contract (CONTRACT v1) was
signed off by both.

Verified before the tag: the full gate on the integration candidate (da054bd) passed apart from the expected publish
line for petstudio; CoreTests 145 groups, the security self-test, the Shimeji window self-test (87 lines), the source
invariants under powershell.exe, the Studio and converter builds and the converter's selftest; the three slices
replayed against the real runtime's traces with no differing row (161, 81 and 204 rows). Real-app smokes on test copies
(their own data root, no modules folder, no real input): one companion; two companions meeting; window carry, throw and
minimise acting on a disposable window only, with 35 other windows unchanged; a two-member pack arriving as an egg and
hatching in place, also with members named "A+B" and "Egg (2)". CI was green on the pushed master (a790368) and the
release workflow published v1.9.0, unsigned. Light tier by the owner's decision: each new or changed check's mutation
cases once, no whole harness, no soak; the full tier runs once before the campaign's final release.

What the self-tests missed and a real run found: every tick companion ran at 85% speed in the real app, because a
WinForms timer set to 40 ms fires every 46.9 ms on Windows' 15.6 ms system tick; only the egg's hatch taking 3.58 s
instead of 3.0 s showed it. The host now polls every 10 ms and steps by the source's own clock rule, and the first
version of the check that pins it measured the start-up rather than the clock (the timer's first firing came about
450 ms late), so it now counts after three warm-up steps. Two source invariants failed, correctly, on the merged
converter lane: a script writing through Out-File (a BOM under 5.1, none under pwsh) and the project count reaching 33.
A note in the campaign's own memory said Release 1 (Companion Studio 1.1.20) never reached master; it had, on origin,
and only the local master checkout was stale.

Still open: installing the 1.9.0 MSI over the real 1.8.1 install on the development machine (the agent's permission
classifier refused it as an irreversible local change, so it is the owner's to run; the downloaded MSI matched
SHA256SUMS.txt); the manual SMOKETEST.md walk; listening to a companion's sounds, the Pets-pane switch rows and a Studio
click-through in the installed app; Studio's multi-member pack import on the converter's production API (in review);
the oracle's full v1 trace producer; the full tier.

## 🚢 Released: v1.7.0 and eight module publishes (2026-10-27)

The 2026-10-26 campaign (the AgentBroker agent-to-agent bus plus a backlog burn-down in sixteen lanes) released as
host v1.7.0 with AgentBroker 1.1.0, AI Brain 1.6.0, Remembrance 2.7.0, Fortunes 1.2.0, Companion Studio 1.1.19,
AgentFlow 1.12.1, Reminder 1.2.1 and Blinking LED 1.0.8. The host is 1.7.0, not the 1.6.2 first planned, because lane
abi added two ABI members that let a module do something new (`PaneAction.EnabledWhen`, `ICatalogListing`), which
VERSIONING.md classes MINOR; AI Brain, Remembrance and Fortunes use them, so their MinHostVersion is 1.7.0 and they were
published after the release workflow finished. Release testing was the owner's choice of the light tier plus the soaks:
four full gates across the merge batches, each new or changed check's mutation case once, no whole harness.

Verified before the push: the final isolated gate passed apart from the expected publish line (AgentBroker 1,681
assertions, 529 source invariants); the built MSI upgraded the real 1.6.1 install with exit 0 and every module loaded at
its new version; the installed broker answered on both local host names, served ten tools and woke a waiting inbox in
17 ms; the options window, opened by a posted click, exposed 10 named nav entries and 45 controls with no unnamed one
to UI Automation (opened through a UIA Invoke it reads as empty, which explains the earlier "no UIA tree" report);
the resource soak settled at GDI 0, USER +1, handles -2; the module-window soak's slope was +0.8 MB a segment over five
segments; fullscreen stand-down passed on one monitor. After the publish, GitHub's master catalog equalled the committed
one, all eight zips matched the catalog's SHA-256, and the real app was switched to the published zips' exact files
(the earlier build differed in six modules' DLL bytes only) and re-checked.

What an estimate got wrong: the privacy eval was quoted to the owner as 5-7 hours of model calls and took about 40
minutes for 1,251 calls; the soaks were quoted as about an hour and took under three minutes of run time. Two detached
harness runs went BLIND under powershell.exe 5.1 because Add-Content fails while a `tail -f` holds the log; and the
merge resolver's "keep both sides" broke a harness CASES tuple twice, so it now refuses a .py that does not parse.

Still open: Codex under managed requirements cannot use a local MCP server without an administrator; waking sessions
of the newest Codex VS Code extension, Codex desktop and Claude Code VS Code 2.1.310 waits for a reviewed re-pin; the
manual SMOKETEST.md walk, multi-monitor fullscreen and two-workstation acceptance were not done for this release.

## Released: v1.6.1 and AgentBroker 1.0.4 (2026-10-23)

The v1.6.1 host release workflow completed successfully. AgentBroker 1.0.4 was built and
packaged afterward, with its catalog requiring host 1.6.1. The settings host can refresh
informational status while preserving edits. The MSI uses native installation-scoped
shutdown with registered per-user roots, complete process prevalidation and a retained-handle
fallback. The real registered 1.6.0 to 1.6.1 upgrade exited 0, matched all 16 runtime files,
preserved 369 module binaries and both checked settings files, and relaunched the app.
Strict repair/uninstall receipt qualification and the complete manual smoke remain open.

AgentBroker gained scoped LAN firewall setup, persistent paired-broker confirmation and
verified recovery of changed discovered endpoints. The rule applies to Private networks and
LocalSubnet. A physical peer's trusted home interface was Public while its inbound rule
applied only to Private; changing that interface restored pinned public HTTPS in one
direction. Rule configuration, saved trust and observed reachability remain separate facts.

All seven broker harnesses passed, including Network 194 and Worker 351. All 16 application
self-test flags, eight covered module suites, source invariants, template and Shimeji checks
passed. The additional CI wrappers passed 106, 19 and 32 checks. The final packaged broker
also passed 228 module checks and nine loader assertions. Native installer checks passed
78 assertions; four fresh rebuilt safety mutations failed their intended assertions and
were restored exactly. The healthy DLL matched the prepared MSI action before and after.

The host resource soak passed with settled GDI +1, USER 0 and handles 0. A 40-cycle module
window soak passed with last-segment GDI 0, USER 0, handles +1 and private memory +0.7 MB.
Fullscreen stand-down passed on one monitor. These bounded observations do not establish
unlimited endurance or multi-monitor acceptance.

The latest directory observation returned two local sessions and zero remote sessions.
Remote authentication remains UNCONFIRMED. Physical two-workstation directory, message,
reply and acknowledgement acceptance, reverse ingress, restart/reboot/DHCP and native
client collaboration remain open in BACKLOG.md.

## 📦 Published, modules only: AgentFlow 1.12.0 (2026-10-21)

The owner's report on 1.11.0, the same day: "It is still not clearing multiple Codex requests in a single pass." Source
`5292699`, publish `2ae8d34` and catalog `4f7837f` after it (agentflow.zip, 211,835 bytes). No app release; the floor
stays 1.2.0.

Measured before it was built, on a box running 1.11.0 with Codex in VS Code, by
`docs/agentflow/agentflow_codex_card_count.py` (new: it counts the Codex approval cards in each panel and prints nothing
else). One Codex panel holds a QUEUE, the next request's card mounting 26 to 240 ms after a press, so a queue of N took N
sweeps; and sometimes a STACK of two cards at once, of which the reader took the first while the second stood, 74 s in
the first count and about three minutes in a 25-minute watch.

What it changes: the Codex reader returns every card in a panel, the click finds its card by the element id the reader
minted, and a press in a Codex panel is followed by re-reads of that panel inside the same sweep until its queue is
drained, never pressing the same card twice in a sweep, for 800 ms after the last press, 3 s a sweep and 10 presses a
panel at most. Every press still re-checks the switch, counts against the approval limit and is logged on its own line.
Claude Code panels are still read once a sweep (BACKLOG N-agentflow-claude-queue-01). The decisions are under
`#### agentflow/codex-card-queue` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

How it was verified: `--module-selftest=agentflow` PASS (947 PASS lines, 26 of them new); `tests/mutate-agentflow.py
--only="(1.12.0)"` 17/17 FIRED after two first-run survivors were closed with a test each, the six older cases whose lines
moved 6/6, and `--check-patterns` 292/292; `docs/agentflow/agentflow_card_queue_check.py`, the real host against a
headless Edge with a copy of the Codex card and two new scenarios, 34/34 (six queued Codex cards cleared 1.1 s from first
press to last, the standing card of a stack pressed 0.0 s after the first), with the published 1.11.0 held to its own
behaviour 12/12 (the six took 49.85 s and the standing card waited 30.0 s); the full local gate under Windows PowerShell
5.1, failing only on the expected agentflow version line before the publish; the publish's freshness check, all 8
payloads current; and the served catalog read back at 1.12.0 with the served zip's SHA-256 matching it. Not run: SMOKETEST
H15g, the owner's live check in a real Codex panel.

## 📦 Published, modules only: AgentFlow 1.11.0, BUG-018 (2026-10-21)

The owner's asks of 2026-10-21: "multiple" approvals per sweep, the duplicate detection raised to 5, "a box for input
that can allow say, 1 to 30 seconds per check, and default at 10", and the AgentFlow backlog. Source `629793c`, publish
`84e1232` and catalog `c108bfa` after it (agentflow.zip, 204,597 bytes). No app release; the floor stays 1.2.0.

What it changes: one sweep presses the waiting prompt in EVERY VS Code panel, one press per panel, each logged on its own
line; the repeat guard leaves a card alone after five presses rather than three; and **Check the agent panels in VS Code
every this many seconds** (1-30, default 10) paces the panel check and reaches the running timer on Apply, while the
transcripts stay on a ten-second read. Built first, BUG-018: the guard was one counter, reset by any other card, so from
1.4.12 a stuck card beside a working panel was pressed three ticks in four for as long as it stood; it now counts per
panel and card and drops a count only when a sweep read the panel and the card was gone. Codex cards carry an element id
like Claude's (N-agentflow-card-identity-01, settled by live reads in the owner's VS Code). Three mutation cases that had
matched nothing since 1.9.1 and 1.10.0 were repaired, and `tests/mutate-agentflow.py --check-patterns` counts every
pattern in a second. The decisions are under `#### feature/agentflow-enhancements` in
[`DESIGN-REGISTER.md`](DESIGN-REGISTER.md); BUG-018's post-mortem is in [`ISSUES-post-1.0.0.md`](ISSUES-post-1.0.0.md).

How it was verified: `--module-selftest=agentflow` PASS (921 PASS lines); `tests/mutate-agentflow.py` over every case on
the press guard and the sweep, every (1.9.1) and (1.11.0) case and the edited ones elsewhere, 62/62 FIRED, and
`tests/mutate-hardening-guards.py --only="agentflow 1.11.0"` 2/2; `docs/agentflow/agentflow_card_queue_check.py`, the real
host against a headless Edge with two new two-panel scenarios, 22/22, 23/23 at a two-second interval (presses a median
2.0 s apart) and 7/7 again after the rebase onto the AgentBroker commits, with the published 1.10.0 held to its own
behaviour 18/18 (two stuck panels pressed `[2, 8]` times past a cap of three); the full local gate under Windows
PowerShell 5.1 on the rebased tree, failing only on the expected agentflow version line before the publish; the publish's
freshness check, all 8 payloads current. Not run: SMOKETEST H15f, the owner's live check with two real Claude Code panels.

## 📦 Published, modules only: Remembrance 2.6.0 (2026-10-20)

The owner's request of 2026-10-20: name recordings so that "when I open the folder, the meetings are in the order I had
them in", in 24-hour time; offered the details, the owner chose the date-first form, no seconds, and renaming the
existing recordings. Source `d13d3bc`, publish `c71298e` and catalog `92faf80` after it (remembrance.zip, 7,320,436
bytes). No app release; the floor stays 1.6.0.

What it changes: a capture is named "2026-10-20 14-08 Design Review" (date first, so it also sorts across days in the
per-capture root), and a second one in the same minute takes " (2)". The purge reads the new name only as a capture
folder and as a file in a day folder for that date, and still reads every old one. The Storage card's **Older
recordings** line says how many recordings carry the old names, and **Rename older recordings to the new names** moves
them, a capture's files together, retried while a file is held, put back if one still fails, never overwriting, and
never while anything records, saves or transcribes. The decisions are under `#### feature/remembrance-time-first-names`
in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

How it was verified: `--module-selftest=remembrance` PASS (1,064 PASS lines, 38 new, three runs in a row);
`tests/mutate-selftest-guards.py --only=names-2.6.0` 18/18 FIRED, after its first baseline caught a folder that would
not move once (the reason for the retry) and one case was narrowed to compile; the full local gate under Windows
PowerShell 5.1, failing only on the expected remembrance version line before the publish; the publish's freshness
check, all 7 payloads current, rerun after removing the `modules/TemplateCheck` build cache the editor recreates; a
read-only count of the owner's storage folder (3 recordings in 2 day folders with the old names). Not run: SMOKETEST
H8h, the owner's live check, including the rename on that folder.

## 📦 Published, modules only: AgentFlow 1.10.0 (2026-10-20)

The owner's asks of 2026-10-20, after learning the session limit reads Claude only: "can we also assess session limits
for codex", keep the pause "contained to only claude sessions until when or if we can assess codex and fire the pause at
each of them individually based on limits", and "for now, lets put the scaffolding to read codex". Source `808a451`,
publish `14ac499` and catalog `c193dc2` after it (agentflow.zip, 199,175 bytes). No app release; the floor stays 1.2.0.

What it changes: the pause reaches Claude Code panels only BY CONSTRUCTION. Each panel reading carries its agent, one
rule (`SessionLimit.Pausable`) decides for the watch and the Pause-now button and allows Claude Code rather than
refusing Codex, and `SendPause` reads the target list again and refuses any panel not listed as Claude Code's before it
connects. And Codex's usage limits are READ, from the `rate_limits` on each rollout's `token_count` events, per
session, and shown on the Status card's new **Codex usage** row. Nothing pauses Codex. Over this box's 34 October
rollouts the Business workspace sent no window and the personal Pro account one weekly window, in the `primary` slot,
so windows are filed by length; no account sent a five-hour window. The decisions are under
`#### feature/agentflow-codex-limits` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md); what the full per-session Codex pause
still needs is BACKLOG N-agentflow-codex-pause-01.

How it was verified: `--module-selftest=agentflow` PASS (893 PASS lines, 35 new); `tests/mutate-agentflow.py
--only=(1.10.0)` 21/21 FIRED; the full local gate under Windows PowerShell 5.1, failing only on the expected agentflow
version line before the publish (16 app self-tests, every invariant, 7 covered modules, Blinking LED's two real-keypress
checks withheld by `DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT`); the publish's freshness check, all 7 payloads current,
rerun after removing an empty `modules/TemplateCheck` folder the gate's run left behind. Not run: SMOKETEST H15e, the
owner's live check (Claude-only pause beside a working Codex panel; the Pro account's weekly figure on the other
workstation).

## 📦 Published, modules only: AgentFlow 1.9.1, BUG-017 (2026-10-20)

The owner's report of 2026-10-20: a VS Code window "waiting on a permission and it has not fired the approval", then
"go ahead and build it ... you are allowed to publish once everything passes". Source `83531e9`, publish `c09a26b`
and catalog `99f632f` after it (agentflow.zip, 193,824 bytes). No app release; the floor stays 1.2.0.

What it fixes: a run of edits to ONE file stood auto-approve down. A subagent's seven parallel edits to one script
queued seven identical cards (an Edit card shows its path and nothing else), AgentFlow pressed three, each answered,
then refused the rest as "the same prompt" whose click was "not taking". The Claude reader now tells cards apart by
their element, which Claude Code renders fresh for each request, so a queue is pressed through, and the same element
still there after three presses still stands it down. A card read in the 500 ms before its buttons enable is no longer
announced as waiting on that read. Codex keeps the text identity (BACKLOG N-agentflow-card-identity-01). The
post-mortem is BUG-017 in [`ISSUES-post-1.0.0.md`](ISSUES-post-1.0.0.md); the decisions are under
`#### feature/agentflow-card-identity` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

How it was verified: `--module-selftest=agentflow` PASS (858 PASS lines, 14 new); `tests/mutate-agentflow.py
--only=(1.9.1)` 11/11 FIRED; the new `docs/agentflow/agentflow_card_queue_check.py` (the real host with only
AgentFlow, headless Edge, a page copying the card) 15/15 on the build, and 12/12 with `--control` on the published
1.9.0 module, which reproduced the incident; one live card in the owner's VS Code, read only, kept one id across six
separate connections; the full local gate under Windows PowerShell 5.1, failing only on the expected agentflow version
line before the publish (16 app self-tests, every invariant, 7 covered modules, Blinking LED's two real-keypress
checks not run, by request); the publish's freshness verify, all 7 payloads current. Not run: SMOKETEST H15d, a queue of
edits in the real panel with 1.9.1 pressing it.

## 📦 Published, modules only: AgentFlow 1.9.0 (2026-10-16)

The owner's request of 2026-10-16: clicking the tray's "Session limit" row should send the same pause as the pane's
**Pause working sessions now**. Source `f137830`, publish and catalog after it (agentflow.zip, 190,925 bytes). No app
release.

What shipped: the row has a click. The pane button and the row now call one routine; the pane keeps its sentence with
each panel's id and result, and the tray, which has nowhere to show text, gets a short spoken answer ("Asked 2 working
sessions to pause; 2 took the message.", or that nobody was working). The log line says "pause requested from the
tray". The click returns at once and the request runs on a pool thread under the scan guard, as the button's does.

How it was verified: `--module-selftest=agentflow` PASS (846 PASS lines; the click driven over the fake CDP server, the
spoken line and the log line asserted); `tests/mutate-agentflow.py --only=(1.9.0)` 3/3 FIRED; the publish's freshness
verify, all 7 payloads current; `build.yml` on the push. Not run: the full local gate, on top of the tree that passed it
for Join & record an hour earlier, and the click on a real panel (SMOKETEST H15c).

## 📦 Published, modules only: Reminder 1.2.0 and Remembrance 2.5.0, Join & record (2026-10-16)

The owner's request of 2026-10-16: the join card "include a checkbox to ALSO enable recording if we have the module
installed, so when I hit join, it starts the transcription". Source `73d09ef`, docs `ddadf64`, publish and catalog after
them (reminder.zip 451,052 bytes, remembrance.zip 7,309,869 bytes), pushed as `c01c51c`. No app release; both floors stay
1.6.0.

Why a button: the card host 1.6.0 draws takes two to four buttons and nothing else, so a checkbox meant an app release
and both modules' floors raised. Offered both, the owner chose a third button, **Join & record**, with the last choice
remembered. The decisions are under `#### feature/join-record` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

The work was paused mid-way by AgentFlow 1.6.0's own pause & resume at 91 % of the session limit (09:20, reset 12:00),
with a resume note in place and a CronCreate resume at 12:05, which ran: the feature's first real use.

What shipped:
- `shared/MeetingApps/RecordingHandshake.cs`, compiled into both modules: Remembrance publishes "remembrance.recorder"
  (accepts, recording) on the host's shared context, Reminder publishes "meeting.record-request" (id, moment, the meeting
  in meeting.current's shape).
- **Reminder 1.2.0**: while Remembrance says it can record, the join card reads Join / Join & record / Dismiss, Join &
  record first when it was picked last time it was offered. It asks for the recording, then opens the link.
- **Remembrance 2.5.0**: the idle watch tick starts a recording named for the requested meeting within 5 s; once per
  request, not older than 60 s, not one present at start-up, not while recording, and not with the new Meetings setting
  **Let Reminder's Join & record start a recording** (on) unticked. Every refusal is logged with its reason and no
  meeting name.
- Readme, PRIVACY.md (what the hand-over carries, in memory only), SMOKETEST H7d, the design register.

How it was verified: `--module-selftest=reminder` PASS (258 lines, 15 for Join & record) and
`--module-selftest=remembrance` PASS (1028, 14 for it) through the real host; `tests/mutate-selftest-guards.py
--only=join-record:` 8/8 FIRED, two of them rewritten after an `if (false)` mutant did not compile; the publish's
freshness verify, all 7 payloads current; the live catalog's hashes match the served zips; `build.yml` green on `c01c51c`.
- The gate under Windows PowerShell 5.1 on master after the push (`c01c51c`, no `-SkipClean`) PASSED: build 0 warnings,
  16 self-tests with no skips, all 7 covered modules' self-tests (`reminder` 254 assertion lines, `remembrance` 1027),
  invariants, payloads and the template; Blinking LED's two real-keypress checks not run, by request.

Not done: SMOKETEST H7d by a person (a real meeting, the recording starting while Teams opens).

## 📦 Published, modules only: AgentFlow 1.8.1 and Remembrance 2.4.1 (2026-10-16)

Two PATCHes, one push. No app release.

**AgentFlow 1.8.1** (`a4d451a`): the panels are read once a minute instead of every 30 s, the owner's call after asking
whether 30 s cost anything. Measured against four open Claude panels: a whole read took 26-114 ms (median about 40) and
the script inside each panel 2-7 ms, with no tokens, no Claude usage and no network beyond the loopback port. The
listener in each panel catches usage events between reads, so a slower read only ages the Status card, the tray row and
the pause trigger. The approve sweep's 10 s, which does the same per-panel work three times as often, is unchanged.

**Remembrance 2.4.1** (`144f451`): CI on AgentFlow 1.8.0's push (`992a097`) failed on one Remembrance check, "the log
says why it stopped and what the trim kept and cut", with no Remembrance change in that push and the same check green on
the five pushes before. A normal stop's worker signalled the save and only then wrote "stopped: audio saved as ..." and
the trim's line, so the self-test, which waits for the save and then reads the log, raced it and lost on a slower runner.
The race was real outside the test: the exit's flush waits for that signal and no further, so those lines could die
with the process, and the trim's is the only record of how much audio was cut. The lines are now written first and the
save is signalled in a finally; the check's negative twin ("Stop now keeps everything") is sound again too.

How it was verified: `--module-selftest=agentflow` PASS (843 PASS lines) and `--module-selftest=remembrance` PASS (1013)
through the real host; the publish's freshness verify, all 7 payloads current; `build.yml` on the push. Not run: the full
local gate, and no new check pins the order (a test for a race only fails some of the time), so the comment at the
signal is the guard.

## 📦 Published, modules only: AgentFlow 1.8.0 (2026-10-16)

The owner's request of 2026-10-16: "in our tray menu can we add a line Session Limit: 12% or something similar".
Source `664e373`, publish and catalog after it (agentflow.zip, 189,586 bytes). No app release.

What shipped: the AgentFlow tray submenu ends, in a group of its own below Watching / Off and Auto-approve, with
"Session limit: 12 % · resets 12:00", plus " · weekly N %" and " · pause at N %" when there are any. It reads "not read
(AgentFlow is off)" in Off mode and "not read yet" before the first panel read, so it never shows a figure it did not
read. It comes from the same 30-second panel read as the Status card, and the host re-evaluates it on every menu open.

How it was verified: `--module-selftest=agentflow` PASS (843 PASS lines, five for the row) through the real host;
`tests/mutate-agentflow.py --only=(1.8.0)` 2/2 FIRED; the publish's freshness verify, all 7 payloads current; `build.yml`
on the push. Not run: the full local gate, for a read-out row on top of 1.7.0's gated tree.

## 📦 Published, modules only: AgentFlow 1.7.0 (2026-10-16)

A Status card across the top of AgentFlow's pane, the owner's request of 2026-10-16: "the same status type bar across
the top of the module that shows Connection to VSCode with a green check or red x, and the information about how many
sessions are currently running and what we know about the session limit". Source `7164d12`, publish and catalog after
it (agentflow.zip, 188,763 bytes), pushed as `1933a79`. No app release; `MinHostVersion` stays 1.2.0.

First, the live check 1.6.0 could not get from its builder: the owner pressed **Pause working sessions now** on 1.6.1
and it answered "Asked 2 working session(s); 2 took the message (aaba8485 (subagents) accepted, 79a4ca14 accepted)".
One panel was delegating to three subagents and one was mid-turn, and both received the full message with the reset
time, so text put in the chat box and sent with a synthetic Enter is taken. SMOKETEST H15b records it; its draft,
prompt and real-threshold steps remain.

What shipped:
- **Status**, full width and pinned above "Recently auto-approved", one Info row per fact because the host colours a
  row by its leading ✓ or ✗: **Connection to VS Code** (✓ only when the debugging port answers AND an agent panel was
  read; ✗ with the reason otherwise), **Agent sessions** (active in the last 15 minutes by app, and how many wait on a
  prompt), **VS Code panels** (Claude Code panels working, with subagents working, idle; Codex panels counted from the
  target list), **Session limit** (the last reading, and whether pause & resume is on) and **AgentFlow** (the mode and
  the last check's time). Every row renders from what the poll worker gathered; nothing probes on the UI thread.
- The panels are now read every 30 s whenever AgentFlow watches and the port answers, not only with the pause switch
  on, to fill those rows. Typing still needs the switch. PRIVACY.md says so; SMOKETEST H15c walks the card.

How it was verified: `--module-selftest=agentflow` PASS (838 PASS lines) through the real host, with the new
`SelfCheckStatusCard`; `tests/mutate-agentflow.py --only=(1.7.0)` 3/3 FIRED (the card unpinned, a ✓ without a readable
panel, typing with the switch off); the publish's freshness verify, all 7 payloads current; the live catalog's hash
matches the served zip.
- The gate under Windows PowerShell 5.1 on master after the push (`1933a79`, no `-SkipClean`) PASSED: build 0 warnings,
  16 self-tests with no skips, all 7 covered modules' self-tests (`agentflow` 838 assertion lines), invariants,
  payloads and the template; Blinking LED's two real-keypress checks not run, by request, as on every agent run. It
  also stands in for the full gate 1.6.1 skipped: both changes are in this tree.

## 📦 Published, modules only: AgentFlow 1.6.1 (2026-10-16)

A PATCH on 1.6.0, from the owner's first press of **Pause working sessions now**. Source `c50eb13`, publish and catalog
right after it (agentflow.zip, 184,908 bytes). No app release.

Why: the button answered "No Claude Code session was working, so nothing was sent" while another session plainly was.
Read over CDP without touching it, that panel showed an idle chat box with a Send button and no Stop, and its agent map
read "3 agents · Agents are working": the session had handed its work to subagents, and 1.6.0 looked only for the main
agent's Stop button. The answer also went on "The message asks each one to resume after the reset" when nothing had
been sent.

What shipped: a panel counts as working when it shows Stop or its agent map says "Agents are working", and the log marks
the second kind "(subagents)"; both messages ask for subagents and background tasks to be brought to a safe point; the
button names no message and no reset when nothing went out. Readme, PRIVACY.md, SMOKETEST H15b and the design register
follow.

How it was verified: `--module-selftest=agentflow` PASS (815 PASS lines) through the real host;
`tests/mutate-agentflow.py --only=(1.6.1)` 3/3 FIRED; the publish's freshness verify, all 7 payloads current; `build.yml`
on the push. Not run: the full local gate, skipped for this patch so the owner could install it promptly, and still
the live send of SMOKETEST H15b.

## 📦 Published, modules only: AgentFlow 1.6.0 (2026-10-15)

No app release goes with it; `MinHostVersion` stays 1.2.0, since it uses no host member that host lacks. One lane,
feature/agentflow-session-limit, fast-forwarded onto master: source `911e58c`, docs `e299d64`, publish `ede3f13`
(agentflow.zip, 183,789 bytes; the catalog description gains one sentence and stays at 995 characters, under the
parser's 1024), catalog `5313949`.

Why: the owner asked for a switch that, once the Claude session limit passes about 90 % and the reset time is known,
tells each working agent to find a good place to pause and set itself up to resume after the reset (Part F of the
2026-10-15 plan). The plan read usage through a Claude Code status-line command; measured first, the VS Code panel
never runs one (zero runs over ten turns, extension 2.1.300), so the figures are read from the panel instead. The
reasoning is under `#### feature/agentflow-session-limit` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

What shipped:
- **Send a pause & resume command when the session limit passes** (Session limit card; off by default; 80-98 %,
  default 90). Every 30 s it reads the Claude Code panels; past the threshold with a known reset it types one message
  into each panel whose agent is working: stop at a safe point, write a resume note, CronCreate a one-shot resume five
  minutes after the reset. Once per panel per limit window; the companion says it once.
- The figures: a listener kept in the panel holds only the newest `rate_limit_event` / `panel_usage_update`, and the
  usage banner, found through its own "View usage" button, covers a listener that arrived after the event.
- Never with a permission card up, never over the user's unsent text, never into Codex; the send is confirmed, and a
  message the panel did not take is removed. The weekly limit is mentioned, not acted on; Claude sessions in the
  desktop app or a terminal are counted and named.
- **Pause working sessions now**, the same request on demand.
- PRIVACY.md's AgentFlow block corrected on two older points: AgentFlow does connect, to VS Code's loopback debugging
  port, and it does answer prompts when auto-approve is on (both since 1.0.2).

How it was verified:
- `--module-selftest=agentflow` PASS (810 PASS lines) through the real host, with the new `SelfCheckSessionLimit`: the
  panel's JSON and banner shapes from extension 2.1.300, the once-per-window decision, the message, the expressions'
  guards, the wire through the fake CDP server (which gained send and confirm answers), the worker step and the pane.
- `tests/mutate-agentflow.py --only=session-limit:` 14/14 FIRED. The harness was not run whole.
- The gate under Windows PowerShell 5.1 on master after the publish (`5313949`, no `-SkipClean`) PASSED: build 0
  warnings, 16 self-tests with no skips, all 7 covered modules' self-tests (`agentflow` 810 assertion lines),
  invariants, payloads and the template. Blinking LED's two real-keypress checks did not run, by request, as on every
  agent run. Before it, the publish's own verify stopped on the editor's `modules/TemplateCheck/obj` leftover
  (N-tray-questions-01); deleting it and re-running the freshness check passed, all 7 payloads current.

Not done: a send into a live panel. The agent that built it was refused by its own session's permission check when it
tried to put test text into another agent's chat box, so SMOKETEST H15b, by a person, is the only proof that the panel
takes a message typed this way; the confirm step makes a failure visible in the log rather than silent.

## 📦 Published, modules only: Remembrance 2.4.0 and Reminder 1.1.0 (2026-10-15)

The first modules on host 1.6.0's tray questions; both declare `MinHostVersion` 1.6.0 and `MicrophoneUsage`, so a user
on an older app keeps Remembrance 2.3.6 and Reminder 1.0.8 and the Modules pane says which app the new ones need. No
app release goes with them. One lane, feature/meeting-end, rebased onto master after v1.6.0's HISTORY commit
(`f16218d`) and fast-forwarded: `shared/MeetingApps` `8db9252`, Reminder `75bfe50` and its docs `1122ce1`, Remembrance
`a3ad6b9` and its docs `f8b34c2`, the design register and BACKLOG `f152205`. Publish `1655f47` (reminder.zip, 448,115
bytes) and `b492bcf` (remembrance.zip, 7,306,781 bytes), catalog `e4eb167`.

Why: the owner starts a recording and forgets to stop it after the meeting, and nothing watched a recording once it
started. Measured on the way: raw tracks in the device format grow about 1.3 GB an hour, and past 4 GB NAudio refused
the write and the handler swallowed it, so a recording on a 48 kHz float stereo device stopped saving after about 3.1
hours with nothing said (BACKLOG N-meeting-end-01, filed and closed here). The decisions are under
`#### feature/meeting-end` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

What shipped:
- **`shared/MeetingApps`**: whether Teams or Zoom holds the microphone, from the record Windows keeps for its microphone
  indicator, never from audio; source-linked into both modules with its self-check.
- **Remembrance 2.4.0**: a watched recording. Four questions on the card by the clock, one at a time: Longest recording
  (1-8 h, default 3, in every mode), the meeting looks over (Teams or Zoom let go of the microphone, or 5 minutes with
  nobody talking, 15 while a meeting app still holds it), the next calendar meeting has started, and the calendar end
  has passed. "When the meeting ends" chooses Off, Remind only, or Warn, then stop (default); an unanswered "looks over"
  under Warn, then stop saves the recording cut to the detected end plus 30 s, and every other stop keeps it whole.
  "Offer to record meetings", off by default, asks when Teams or Zoom takes the microphone during a calendar meeting
  with nothing recording. Tracks are converted to 16 kHz mono 16-bit as they arrive (about 115 MB an hour a track),
  RF64-enabled, and a failed write is logged once and shown on the Status line, which also warns when the storage
  folder is inside OneDrive (BACKLOG N-meeting-end-02, the default left as the owner's call).
- **Reminder 1.1.0**: a meeting with a join link asks Join / Dismiss from its start until 3 minutes past, withdrawn once
  Teams or Zoom has the microphone; the lead-time line no longer says "Join link is in the tray". Personal reminders
  chime and then ask Done / Snooze (one-off: Snooze 10 min or 1 hour, no answer snoozes once and then marks it missed;
  recurring: Snooze 10 min, no answer dismisses). New setting "Ask me to join when a meeting starts" (on).
- Readme, PRIVACY.md (the microphone record each module reads and when, loudness kept in memory only, the cut audio
  deleted for good, OneDrive uploads and its recycle bin) and SMOKETEST.md H7b, H7c, H8b and H8d-H8g.

How it was verified:
- Self-tests through the real loader, each on a `QuestionsHost` double that refuses what the ABI refuses: Remembrance
  1013 PASS (861 before), including the converter held to the old offline chain within 1 LSB and 2 samples and a 600 s
  burst at 9,599,998 samples; Reminder with the shared self-check, the join window, the snoozes and its encode / decode
  round trip with and without the new fields.
- Mutation: the `meeting-end-remembrance:` cases in `tests/mutate-selftest-guards.py` with four Remembrance cases
  re-pointed, each applied alone, built and run once, fires; five hand mutations of Reminder's new guards, each caught.
  The harnesses were not run whole.
- The gate under Windows PowerShell 5.1 on master after the publish (`e4eb167`, no `-SkipClean`) PASSED with nothing
  set aside: build 0 warnings, 16 self-tests with no skips, all 7 covered modules' self-tests (`reminder` 239
  assertion lines, `remembrance` 1013), invariants, payloads and the template. Blinking LED's two real-keypress checks
  did not run, by request (`DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1`), as on every agent run.
- `New-ModulePublish.ps1`'s verify: all 7 published payloads current with their source, versions agreeing across
  source, `modules.json` and `catalog.json`.

Not done, and in SMOKETEST.md: a real recording's track lengths against the wall clock and a run past three hours, real
Teams and Zoom calls (when each lets go of the microphone, and that mute does not), the join question on a real meeting,
and the card's absence from a screen share.

## 🚢 Released: v1.6.0 (2026-10-15)

Host **1.6.0**, MINOR: an additive ABI member that lets a module do something it could not before
([`VERSIONING.md`](VERSIONING.md)). One lane, feature/tray-questions, fast-forwarded onto master at `1647f7a` and
tagged `v1.6.0`. The release run published the MSI (2,437,120 bytes), the portable ZIP (9,380,163 bytes), the Contracts
and ModuleKit 1.6.0 packages and `SHA256SUMS.txt`; the MSI's hash was re-checked against `SHA256SUMS.txt` after
download. `catalog.json`'s `app.version` and the module template's `packageVersion` moved to 1.6.0 in `b60d1cb`. No
module changed in this release; Remembrance 2.4.0 and Reminder 1.1.0, the first users, publish after it.

Why: the owner forgets to stop a Remembrance recording when a meeting ends, and asked for "selectable or clickable
buttons" a module could put to the user. The design was settled with the owner on 2026-10-15 and is recorded under
`#### feature/tray-questions` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

What shipped:
- **`ITrayQuestions`** (Contracts): a module asks a question with two to four answers, a timeout and the answer that
  applies when nobody answers, and can withdraw it. A separate interface rather than an IHost member, so no other
  module's payload changed. `ModulePermissions.MicrophoneUsage` rides along as a disclosure for the modules that will
  read which apps use the microphone.
- **The question card**: a small card just above the clock, never the companion's bubble, one at a time, held while
  presenting, fullscreen on the tray's monitor or locked, never taking the keyboard unless clicked, excluded from screen
  capture, with the countdown drawn by the host. The tray menu gains "Answer: ..." and "No answer (n)"; the tooltip says
  a question is waiting. The question's text never reaches the diagnostic log.
- A Preferences box, off by default, has a visible companion mention a new question.
- Every tray icon add and re-add now goes out under the app's own name, so a shell restart while a question waits cannot
  file the tooltip as the icon's permanent label in Windows' notification settings.
- `DESKTOP_AI_COMPANION_DEBUG_WINDOW=1` opens the debug window like SHIFT, for the new smoke test.
- BACKLOG: N-tray-questions-01 (the editor's C# Dev Kit leaves `modules/TemplateCheck/obj` behind and fails the
  freshness check), -02 (a one-off module-host self-test flake), -03 (Windows 11 Do Not Disturb unverified).

How it was verified:
- `--trayquestions-selftest`: the rules, the queue against a fake clock, placement on 4 edges x auto-hide x 4 DPIs x
  either tray end, the presence mapping, a real card window (styles, capture exclusion, automation names, literal
  labels, a render to `%TEMP%\dp-trayquestions-card.png`), the host entry point, and that no captured log line carries
  the question's sentinel text, title or labels.
- Source invariants under the lane's heading in `tests/runtime-hardening-selftest.ps1`, with ten cases in
  `tests/mutate-hardening-guards.py` (`--only=tray-questions:`, 10/10 FIRED) and seven in
  `tests/mutate-selftest-guards.py` (7/7 FIRED, one rewritten after its first form did not compile). The harnesses were
  NOT run whole, under the owner's rule that a run of about a day is asked about first.
- The gate on the lane's tree PASSED with a clean build. The final run, on `1647f7a`, failed on one line alone: the
  freshness check refused `templatecheck`, the editor's leftover (N-tray-questions-01); deleting it and re-running that
  check passed. `build.yml` green on `1647f7a`.
- `tests\tray-question-smoke.ps1` in the real app on the owner's machine (150 % DPI): 17/17, the card 12 px in from the
  work area's corner, never the foreground, typing in another window unaffected, a press, a body click and Enter, a
  timeout, the tray's "No answer (1)", no sentinel in the log.
- Pre-tag, on a copy of the build without Blinking LED: the leak soak PASS with a question card shown and closed every
  cycle (81 cycles, 81 cards; `SettledGrowth` from cycle 40 to 80 GDI **0**, USER **-2**, handles **-23**); the fullscreen
  stand-down probe PASS on three monitors (off the covered monitor in 1575 ms, every companion hidden 307 ms after every
  monitor was covered, one back 278 ms after the cover lifted); the module-window soak PASS (last segment handles +2,
  GDI +0, USER +0).

Not done: `SMOKETEST.md` section Q by a person (a slideshow and a fullscreen video holding the card, its absence from a
Teams screen share, Narrator, another taskbar edge, Do Not Disturb), and the live smoke walk as a whole, as before.

## 📦 Published, modules only: Reminder 1.0.8 (2026-10-15)

No app release goes with it. The module's `MinHostVersion` moves from 1.0.0 to 1.1.6, a host that shipped long before
the current 1.5.1, so there is no tag and no ProductVersion change. Source `fc10af6`, publish `c462932`, catalog
`dd75ef5`. The catalog description is unchanged.

Why: the owner reported that Reminders does not put its status box across the top like the other modules. AI Brain's,
Remembrance's and Fortunes' Status cards set `FullWidth` and `PinTop` on their first field. Reminder's "Feed status" set
neither and was the last field in its schema, so the masonry panel put the card, "Check now" with it, in whichever
column was shortest, below the five calendar cards.

What shipped:
- The Status card ("Feed status" and "Check now") opens Options → Reminders at full width, above `Calendar 1`.
- `MinHostVersion` 1.1.6, the host that added both flags ([`VERSIONING.md`](VERSIONING.md): raise the floor only for a
  member the module uses). A user on an older host keeps 1.0.7, and the Modules pane says which host 1.0.8 needs.
- `SMOKETEST.md` H7 gains a line for the card.

How it was verified:
- Self-test: `--module-selftest=reminder` PASS (136 assertion lines) in the gate, including the new check that the
  first "Status" field in schema order carries both flags and that `MinHostVersion` is at least 1.1.6.
- The gate under Windows PowerShell 5.1 with no `-SkipClean`, before the publish, failed on two lines. One was the
  publish freshness of this module, which this publish clears: re-run after it, all 7 payloads are current. The other
  was `Test-ModuleTemplate.ps1` ("An object at the specified path ... does not exist", naming the user-profile folder
  by its 8.3 short name), after every one of its checks had passed. It is environmental: the agent host's `TEMP` is
  the 8.3 short form, and the same script passes with `TEMP` and `TMP` in their long form.
- On screen: a copy of the build carrying only this module, against a private data root, opened on Options →
  Reminders. The Status card spans the pane above `Calendar 1` and `Calendar 2`.
- Not run: the mutation harnesses and the `SMOKETEST.md` walk.

## 🚢 Released: v1.5.1 (2026-10-15)

Host **1.5.1**, PATCH: a fix inside the exe, with no ABI change, no module change and no `MinHostVersion` change
([`VERSIONING.md`](VERSIONING.md)). One lane, feature/stale-pet-xml, squashed to one commit and fast-forwarded onto
master at `4a9788f`, tagged `v1.5.1`. The release run published the MSI (2,416,640 bytes), the portable ZIP
(9,353,842 bytes), the Contracts and ModuleKit 1.5.1 packages and `SHA256SUMS.txt`. The catalog's `app.version` and
the module template's `packageVersion` moved to 1.5.1 in `e52fa01`.

- **The default companion runs from its own companion file, not an old copy of it saved in settings**
  (BUG-016 in [`ISSUES-post-1.0.0.md`](ISSUES-post-1.0.0.md)). Since 1.0.0 the default companion was built from a full
  copy of its animations XML kept in `settings.json`, and only "Use this companion", a drop or a `localxml=` launch
  rewrote it. A catalog update rewrote only the companion file, and the update check hashed that file, so the running
  pet stayed on its old definition while it was reported current. On the owner's machine the Pink Sheep copy was the
  1.0.0 file, so the 2026-09-25 taskbar fix (`1d48936`) never reached it: the log showed bursts of "no eligible
  positive-probability transition: pet 'pink_sheep' border state 173, where=TASKBAR", about eight a second, 127 in
  one day, on a path that can teleport the pet. The owner asked for "a clean release".
- Now the saved copy says what it is a copy of. At each start a copy of the companion file that differs from the file
  is replaced by it, and a copy written by 1.5.0 or earlier is judged by its header name. A replaced copy with
  no usable marker is first kept aside as `replaced-default-companion-<sha8>.xml` in the data folder, so nothing a
  user loaded by hand is lost. A companion XML dropped on the pet stays as it is, except a drop that is byte for byte
  the companion's own file (it counts as that file) and a drop made before 1.5.1 that shares the file's header name
  (it is replaced and kept aside), as the Readme says. One log line at each start names where the pet
  came from. The Companions pane's "Restart to see the change" is now true, and it no longer says "The one on screen
  was reloaded" while the default kept the old definition. The decision and its recorded costs are under
  `#### feature/stale-pet-xml` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).

At the tag, source invariants stood at **506**. The mutation harnesses were NOT run whole, under the owner's rule that
a run of about a day is asked about first; every case the lane added or re-pointed ran by exact name with each
harness's full baseline and FIRED (31 self-test guards, 19 hardening in the last code round), and every case in the
four harnesses matches its target exactly once (**1,950**). The gate on `4a9788f` PASSED, and `build.yml` was green on
`4a9788f` and `e52fa01`.

Pre-tag checks on the tagged tree (`4a9788f`):
- The fix in the real app: a copy of this build with no modules, launched over COPIES of the owner's settings (the
  1.0.0 Pink Sheep copy kept), with no input. It ran the pet from the companion file, kept the old copy aside byte for
  byte, said so in one line, saved the file's text with its marker, and a relaunch replaced nothing. The same seed on
  the 1.5.0 build kept running the old copy. The taskbar burst itself was not watched for: it needs the pet to land
  on the taskbar, which a minute with no input did not produce; what changed is the definition the pet runs.
- Leak soak PASS, `SettledGrowth` GDI **0**, USER **0**, handles **-7** (bounds 16 each) from cycle 40 to 80, private
  bytes +4.9 MB.
- Fullscreen stand-down probe PASS on one monitor: the companion was off the covered monitor **286 ms** after the
  cover, every companion was hidden **1 ms** after every monitor was covered, and one was back **343 ms** after the
  cover lifted.
- Module-window soak PASS twice, every window collected, handles, GDI and USER flat over the last segment.
- The soak and the probe ran on a byte-identical copy of the build without the Blinking LED module, because a normal
  start of the build folder loads it and it presses Scroll Lock; the release ZIP carries no modules.

Not done: the live smoke walk (`SMOKETEST.md`) as a whole, as before. For the owner's own machine: the first start of
1.5.1 replaces the old Pink Sheep copy and keeps it aside, and the warnings stop.

## 📦 Published, modules only: Blinking LED 1.0.7 (2026-10-14)

No app release goes with it: the module's `MinHostVersion` is unchanged at 1.0.0, so there is no tag and no
ProductVersion change. One lane, feature/blinkingled-resume, squashed to one commit and fast-forwarded onto master at
`2ca7a74`; publish `a64ce91`, catalog `cfd0c92`. The catalog description is unchanged.

Why: the owner reported that the displays no longer stayed on after switching from the standalone tray app to the
module. A read-only diagnosis found the module pressed exactly like the tray app when it ran, and that one tick finding
Caps Lock on had stopped it and saved "off", so every later start loaded it and left it off without a word, where the
tray app only quit and blinked again at its next launch. The owner confirmed it ("You were right, I had hit capslock and
it was not running") and asked for "a toggle, so we would add "Resume on application restart" checkbox."

What shipped:
- A "Resume on application restart" checkbox under "Stop when Caps Lock is on", ticked by default. Ticked, a Caps Lock
  stop lasts only until the companion next starts and saves nothing. Unticked, the stop is saved as before, now with its
  reason. A deliberate Off from the tray or the options stays off either way.
- The tray says when Caps Lock stopped it ("stopped by Caps Lock (resumes at next start)" or "(off until you pick a
  speed)"), and every start logs one line with the module's state.
- Once Caps Lock is off, picking a speed in the tray ends a Caps Lock stop at once; unticking "Stop when Caps Lock is
  on" ends a stop made while the box is ticked; ticking the box brings a saved Caps Lock off back on at the next start.
  In the options pane only ticking "Blink the Scroll Lock light" ends a saved Caps Lock off; changing the speed or
  another option there does not, because the options window does not re-read a pane after Apply and a second Apply
  could otherwise save an off nobody picked.
- An off saved by 1.0.6 still reads as off, since nothing tells it apart from a chosen Off: pick a speed in the tray
  once after updating.
- For the maintainer's own box: with `DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1`, the module's self-test sends no
  real Scroll Lock press and says so; the module self-test runner and the gate check that the skip was reported and that
  no press was counted. Without the variable (CI, normal runs) the real press is still tested.
- BACKLOG: N-blinkingled-resume-01 is closed. Open: -02 (whether the Caps Lock read can be stale is unmeasured) and -03
  (a tray change made while the options window is open is overwritten by that window's next Apply; Blinking LED 1.0.6
  behaves the same).

How it was verified:
- Self-test: `--module-selftest=blinkingled` PASS (166 assertion lines), run with the variable set: its two real-input
  checks reported as not run, and 0 real presses counted across every instance the self-test process ran.
- The gate under Windows PowerShell 5.1 with no `-SkipClean`, with the session connected, failed on one line alone:
  the publish freshness of this module, which this publish clears.
- Mutation, filtered: the lane's named cases in `tests/mutate-selftest-guards.py` and `tests/mutate-hardening-guards.py`,
  each run by exact name with the harness's full baseline, all FIRED on their own labels when they last ran. The last
  round re-ran only the cases its change touched (31), as the owner chose ("Only the affected ones"); the design register
  lists which cases last fired on an earlier tree of the lane.
- Five review rounds; the fourth found one release blocker (the pane path that ended a saved Caps Lock off, described
  above), removed before the publish.
- The owner ran a test copy of the build holding only this module and reported "done, looks good".

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either.

## 📦 Published, modules only: AI Brain 1.5.6 and Remembrance 2.3.6 (2026-10-14)

No app release goes with them: neither module's `MinHostVersion` moved (AI Brain 1.5.0, Remembrance 1.4.0), so there
is no tag and no ProductVersion change. One lane, feature/codex-config-refusal, squashed to one commit and
fast-forwarded onto master at `dbc1803`; publishes `4fcf92f` (aibrain) and `fb3ca78` (remembrance), catalog
`aa293cf`. Both catalog descriptions are unchanged.

What shipped, by the owner's decisions:
- A refused setting is said in one sentence ("for the clearer message, yes lets tackle that"). When Codex refuses one
  of the settings the module starts it with, the user reads which setting, which module, and what to do: check the
  Modules pane for an update, or choose another engine meanwhile; a Codex older than 0.160.1 is told to press Update
  CLI. Nothing is retried and no setting is dropped. It covers the refusals measured on Codex 0.160.1: an unknown
  `--disable` feature the call passes, a config-load error whose next line names a key the call set, an unexpected
  command-line flag the call passes, and a refused `--sandbox` value. The brackets quote only the line or lines
  Codex refused it in, so a warning Codex writes before it never reaches the screen. BACKLOG N-codex-revert-levers-02 is closed.
- A screenshot goes to Codex as `screen.png` ("Shorten it"). A Codex screenshot call now starts in the call's own
  folder and passes the file name only, where 1.5.5 passed the full path (on an installed copy, under the user's profile), which Codex
  writes into the request as the image's label. A check refuses the call before Codex starts if the file is not where
  Codex will read it, so a call can no longer be answered without the picture for that reason. BACKLOG
  N-codex-revert-levers-01 is closed.
- Codex's skills section is off on every Codex model call ("Turn it off"): `-c skills.include_instructions=false`, as a
  privacy control. Its table of skill folders named the user's profile on every call, text calls included.
- PRIVACY.md and the Readme now say what was measured: on Codex 0.160.1, what Codex itself adds to a call, apart from
  the user's own `~/.codex/AGENTS.md`, names no folder of the user's; what the user's own ask carries still can (the
  window titles, the screen's text or picture, a summary's transcript).
- The cost goes down: 526 fewer input tokens a call (a Validate 10,384 to 9,858 and a 10-minute meeting summary 12,473
  to 11,947 in the app), and a screenshot question 605 fewer on the same data folder.
- New BACKLOG items: N-codex-config-refusal-01 (a self-check that fails now and then), -02 (whether a Claude Code
  call's request names the module's folder, not studied), -03 (Codex failing to read an image for another reason
  still answers without it), and three for the owner: -04 (a Codex that renamed the skills key would bring the section
  back silently), -05 (a retyped features key of the call's own stays a plain failure), -06 (a plain failure can quote
  a Codex warning that names a temp folder).

How it was verified:
- Offline against the real Codex 0.160.1, with a throwaway Codex home and the network closed (0 requests left the
  machine, counted by a trace shown able to count): 24 request shapes through the runner, both modules. None held the
  stand-in account name, the real profile path, the call id, the product folder or the skills section; the screenshot
  arrived byte-identical, labelled `screen.png`. That proof ran on the lane's first build, whose Codex command line and
  start folder this one keeps byte for byte; a re-check on the build of the last code change drove each refusal
  through the real Codex and showed the sentence, again with 0 requests.
- Self-tests: `--module-selftest=aibrain` and `=remembrance` PASS (1,079 and 861 assertion lines).
- The gate under Windows PowerShell 5.1 with no `-SkipClean`, with the session connected, failed on one line alone:
  the publish freshness of these two modules, which this publish clears.
- Mutation, filtered: the lane's named cases in `tests/mutate-selftest-guards.py` (67) and
  `tests/mutate-hardening-guards.py` (3), each run by exact name with the harness's full baseline: all FIRED.
- Live (three calls through the build's runner): the same screenshot question on 1.5.5 and on 1.5.6, both answered
  with the word the image showed; and a Validate. Codex's own command line and start folder were read from the
  process for each.
- On-screen, in the real app, with guarded clicks, no keystrokes and no screen capture: a Codex Validate at 9,858 and
  a Remembrance summary at 11,947 input tokens, both command lines as decided, and the Modules pane at v1.5.6 and
  v2.3.6. A separate evidence check confirmed each claim against the screenshots and logs. The real app did not
  exercise the screenshot path or the refusal sentence; the runner calls and the offline checks above did.
- Three review rounds found user-facing sentences that said more than was measured, the privacy headline first among
  them, and smaller items; all were fixed before the publish.

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either.

## 📦 Published, modules only: AI Brain 1.5.5 and Remembrance 2.3.5 (2026-10-13)

No app release goes with them: neither module's `MinHostVersion` moved (AI Brain 1.5.0, Remembrance 1.4.0), so there
is no tag and no ProductVersion change. One lane, feature/codex-feature-switches, squashed to one commit and
fast-forwarded onto master at `0a2b29f`; publishes `0bb828f` (aibrain) and `33b4e09` (remembrance), catalog
`db53ab8`. Both catalog descriptions are unchanged.

What shipped:
- Each Codex feature switch now goes in the form its purpose needs, by the owner's decision on the two questions
  1.5.4 left open. The five that only trim tokens (`multi_agent`, `skill_search`, `tool_suggest`, `goals`,
  `mentions_v2`) are sent as `-c features.<name>=false`, which Codex 0.160.1 ignores when it does not know the name,
  so on that version's behaviour a rename costs tokens rather than failing the call. The owner first chose to remove
  them, then, on seeing that all five are on by default in Codex: "Interesting, lets then change to "Ignore-if-unknown
  form" then, thank you".
- Codex's image-file tool is off again, as a privacy control ("Off, as a privacy control"): `--disable view_image`
  joins the switches that fail closed, so a Codex that renamed it would stop the call rather than quietly turn the
  tool back on. Twelve `--disable` switches now: ten safety or privacy controls (the shell, the browsers, computer
  use, hooks, apps, plugins and the image-file tool) plus `image_generation` and `worktrees`, kept as 1.5.2 sent them.
- Measured: a Validate at 10,383 input tokens through the runner and 10,384 in the app, and a 10-minute meeting summary at
  12,473, each 146 fewer than 1.5.4 (the image-file tool's description) and each exactly the offline prediction.
- The decision, the two forms and the evidence are under `#### feature/codex-feature-switches` in
  [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md). BACKLOG: N-codex-revert-levers-02 now counts twelve fail-closed switches;
  new N-codex-feature-switches-01 (info): on Codex 0.160.1 for Windows, `codex features list` shows `unified_exec` as
  on under `--disable unified_exec`, before and after this change, while the captured requests carry no shell tool.

How it was verified:
- Offline first, with no model call (Codex 0.160.1, a throwaway CODEX_HOME): `codex features list` reads all five off
  under the new form and `view_image` off; an unknown or misspelt features key exits 0 with the request unchanged,
  while an unknown `--disable` name exits 1; on all eight models the bundled catalog lists, the request differs from
  1.5.4's only by the image-file tool, and an attached screenshot is still in it. An ignored features key adds two
  "error" items to Codex's `--json` stream; a new self-check feeds the runner that stream and the call still answers.
- Self-tests: `--module-selftest=aibrain` and `=remembrance` PASS (1,024 and 805 assertion lines), with checks that
  each of the five goes only as a features key and the image-file tool only as `--disable`.
- The gate under Windows PowerShell 5.1 with no `-SkipClean`, with the session connected, failed on one line alone:
  the publish freshness of these two modules, which this publish clears.
- Mutation, filtered: 22 cases in `tests/mutate-selftest-guards.py` (the lane's 11 new "codex-feature-switches" cases
  and 11 earlier ones it re-pointed or re-ran), each run by exact name with the harness's full baseline: all FIRED.
- Live (Codex 0.160.1, two calls through the build's runner): the Validate above, its command line read from the Codex
  process and equal to the decided list; and a question about a synthetic screenshot, answered with the word it
  showed.
- On-screen, in the real app, with guarded clicks, no keystrokes and no screen capture: the Validate and the summary
  above, both command lines carrying the twelve switches and the five keys, and the Modules pane at v1.5.5 and v2.3.5.
  The session had one monitor, the one the owner's companion captures, so test windows could not be kept off it; the
  run was timed between that companion's captures instead, and none fell during it. A separate evidence check
  confirmed each claim against the screenshots and logs.
- A pre-release review and a re-review found no blocker; their fixes (stale line references, three uncovered checks
  given mutation cases, claims about later Codex versions held to 0.160.1, one token figure, one comment) changed no
  shipped code. The live and on-screen checks ran on the build before those fixes; the argument list they measured is
  unchanged.

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either.

## 📦 Published, modules only: AI Brain 1.5.4 and Remembrance 2.3.4 (2026-10-13)

No app release goes with them: neither module's `MinHostVersion` moved (AI Brain 1.5.0, Remembrance 1.4.0), so there
is no tag and no ProductVersion change. One lane, feature/codex-revert-levers, squashed to one commit and
fast-forwarded onto master at `84bfe1c`; publishes `3bdfb5d` (aibrain) and `5113963` (remembrance),
catalog `7644a9b`. Both catalog descriptions are unchanged.

What shipped:
- A Codex call sends exactly what 1.5.2 sent again. The seven settings 1.5.3 added are gone, by the owner's decision:
  "if we are doing things to cut down on tokens, that may later cause it to fail, i would rather just use more
  tokens". On Codex 0.160.1, four of the seven take the shape that fails a call outright on a Codex that renames them
  (an unknown `--disable` feature, or a bad key inside the `agents.*` or `tools.*` tables, exits 1 before any request
  is sent), so every remark, summary and Validate would have failed on that machine. A fallback that retried without
  them was built in a lane and discarded unmerged.
- The cost: 5,154 more input tokens a call on gpt-6.1-sol (a Validate back to 10,529, a 10-minute meeting summary back to
  12,619). Codex's web search is back at its default (cached), and its image-file tool is back, both as in 1.5.2.
- The decision, its measured reasons and what stays are under `#### feature/codex-revert-levers` in
  [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md), with an open question for the owner: several flags 1.5.2 already sent
  cut tokens too and carry the same failure shape. BACKLOG N-codex-overhead-01 is marked reverted and
  N-codex-levers-01 resolved, both with "do not re-add". New: N-codex-revert-levers-01 (Codex sends each screenshot's
  full local path to the model as text) and N-codex-revert-levers-02 (a named failure sentence for a Codex that
  refuses one of the companion's settings).

How it was verified:
- Self-tests: `--module-selftest=aibrain` and `=remembrance` PASS (1,015 and 796 assertion lines). A new check group
  fails if any of the seven comes back on any Codex model call or probe, beside a witness that every 1.5.2 flag is
  still sent and one that the reader of the seven can see them.
- The gate under Windows PowerShell 5.1 with no `-SkipClean`, with the session connected, failed on one line alone: the publish freshness of these
  two modules, which this publish clears.
- Mutation, filtered: 12 "codex-revert-levers" cases in `tests/mutate-selftest-guards.py`, each run by exact name with
  the harness's full baseline: all FIRED.
- Live (Codex 0.160.1): one Validate through the build's runner at 10,529 input tokens, its command line read from the
  Codex process and equal to 1.5.2's argument for argument.
- On-screen, in the real app, with guarded clicks, no keystrokes and no screen capture: AI Brain Validate at 10,530
  input tokens and a Remembrance summary at 12,619, both 1.5.2's figures, and the Modules pane at v1.5.4 and v2.3.4.
  A separate evidence check confirmed each check against the screenshots and logs, apart from the session being
  connected, which no saved output showed.
- A pre-release review found sentences that claimed more than was measured (that all seven could fail a call, and
  that every flag kept is a safety control) and a witness that never exercised the reader it vouched for; all were
  corrected before the publish. The live and on-screen checks ran on the build before those corrections, which
  changed only the self-check and comments; the argument list they measured is unchanged.

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either.

## 📦 Published, modules only: AI Brain 1.5.3 and Remembrance 2.3.3 (2026-10-12)

No app release goes with them: neither module's `MinHostVersion` moved (AI Brain 1.5.0, Remembrance 1.4.0), so there
is no tag and no ProductVersion change. One lane, feature/codex-levers, squashed to one commit and fast-forwarded onto
master at `2a96536`; publishes `120ab18` (aibrain) and `5164eba` (remembrance), catalog `f9fb026`. Both catalog
descriptions are unchanged (535 and 762 characters; no module description in the catalog is over 999).

What shipped:
- A Codex call no longer carries Codex's agent scaffolding the companion never uses. Every Codex model call now passes
  seven settings after the `--disable` list: `-c agents.enabled=false` (on gpt-6.1-sol the multi-agent tools come from
  the model's own catalog entry, so the shipped `--disable multi_agent` never reached them),
  `-c skills.include_instructions=false`, `-c tools.experimental_request_user_input.enabled=false`,
  `-c include_collaboration_mode_instructions=false`, `--disable view_image`, `--disable sleep_tool` and
  `-c web_search="disabled"`. The probes carry none of them. A screenshot still reaches the model as an attached image.
- Measured on the automatic pick, gpt-6.1-sol, the one model measured: a Validate went from 10,529 to 5,375 input
  tokens and a 10-minute meeting summary from 12,619 to 7,465, 5,154 fewer on every call. What stays: Codex's code-mode
  tool frame, its catalog-only tools and the user's own `~/.codex/AGENTS.md`; the reasons are under
  `#### feature/codex-levers` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).
- BACKLOG N-codex-overhead-01 is closed. New: N-codex-levers-01, the robustness risk that a future Codex renaming one
  of these keys, or an organisation pin that conflicts with one, makes Codex refuse its configuration and fail every
  companion Codex call; a fallback is proposed, not shipped.

How it was verified:
- Self-tests: `--module-selftest=aibrain` and `=remembrance` PASS (1,014 and 795 assertion lines), and the publish
  verified every module payload current with its source; both shipped DLLs carry each of the seven settings once.
- The gate under Windows PowerShell 5.1 with no `-SkipClean`, with the session connected, failed on one line alone:
  the publish freshness of these two modules, which this publish clears.
- Mutation, filtered: 12 "codex-levers" cases in `tests/mutate-selftest-guards.py`, one per setting removed plus five
  more, one of them graded on Remembrance's own copy of the runner, each run by exact name with the harness's full
  baseline: all FIRED.
- Live checks (Codex 0.160.1): a pre-check on 1.5.2 (web search alone 8,073; all seven 5,375) and three calls on the
  build (Validate 5,375; a question about an attached screenshot answered with its heading; a summary 7,465).
- On-screen, in the real app, with guarded clicks, no keystrokes and no screen capture: AI Brain Validate at 5,376
  input tokens against the 10,530 baseline, a Remembrance summary at 7,465, and the Modules pane at v1.5.3 and v2.3.3.
  A separate evidence check confirmed each claim against the screenshots and logs.
- A pre-release review found sentences that claimed more than was measured, and a value of an organisation's policy
  that a public record has no use for; both were corrected, and the lane was squashed so the value is in no published
  commit.

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either.

## 📦 Published, modules only: AI Brain 1.5.2 and Remembrance 2.3.2 (2026-10-12)

No app release goes with them: neither module's `MinHostVersion` moved (AI Brain 1.5.0, Remembrance 1.4.0), so there
is no tag and no ProductVersion change. One lane, feature/codex-project-docs, fast-forwarded onto master at `bfdd535`;
publishes `fa725f4` (aibrain) and `381d143` (remembrance), catalog `c76c3c1`. Both catalog descriptions are unchanged
(535 and 762 characters; no module description in the catalog is over 999).

What shipped:
- A Codex call no longer carries the `AGENTS.md` files between a Git root and the module's folder. Codex reads every
  `AGENTS.md` from the nearest `.git` above its working folder down to that folder, so wherever a `.git` sat above an
  installed module's folder (a home folder kept in Git, for instance) those files went with every remark and summary.
  Every Codex model call now passes `-c project_doc_max_bytes=0`; the probes (`--version`, login status, the model
  list, update) carry nothing new. Codex's own global instructions file (`~/.codex/AGENTS.md`, or the
  `AGENTS.override.md` beside it) is read by a separate path and still goes, as [`PRIVACY.md`](../PRIVACY.md) says.
- `PRIVACY.md` says that on Windows nothing in an organisation's Codex configuration turns that reading back on, read
  from Codex 0.160.1's own code and not measured: Codex ignores a `managed_config.toml` on Windows, the settings it
  enforces (`requirements.toml`) include none for this key, and a system or cloud `config.toml` only sets defaults.
  The reasoning is under `#### feature/codex-project-docs` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).
- BACKLOG N-cli-home-files-05 is closed. New: N-codex-project-docs-01 (a `.git` at the user's profile could bring the
  user's own Codex `config.toml` back as a project layer; read, not measured) and -02 (the settings-window pixel
  self-test draws nothing while the Windows session is disconnected).

How it was verified:
- Self-tests: `--module-selftest=aibrain` and `=remembrance` PASS (1,005 and 786 assertion lines), and the publish
  verified every module payload current with its source; both shipped DLLs carry the `project_doc_max_bytes=0`
  literal.
- The gate under Windows PowerShell 5.1 with no `-SkipClean` failed, besides the expected publish freshness, only on
  `--wpf-options-selftest` while the session was disconnected; with the session connected that flag gave
  `RESULT=PASS` (324 lines).
- Mutation, filtered: 6 "codex-project-docs" cases in `tests/mutate-selftest-guards.py`, one of them graded on
  Remembrance's own copy of the runner, each run by exact name with the harness's full baseline: all FIRED.
- Live checks off screen (2 small Codex calls, 0.160.1, gpt-6.1-sol at low): under a planted `.git` with a canary
  `AGENTS.md` above the folder, 10,529 input tokens and no canary word (the build before measured 10,644 and obeyed
  the canary); from a folder under the profile with no `.git`, 10,529 as well.
- On-screen, in the real app, the same day and the same canary folder, two Codex calls on each build, with guarded
  clicks, no keystrokes and no screen capture: on 1.5.1 AI Brain Validate took 10,617 input tokens and the Remembrance
  summary 12,706, its file ending with the canary word; on 1.5.2, 10,530 and 12,619, with no canary word. A separate
  evidence check confirmed each run against its screenshots and logs.

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either.

## 📦 Published, modules only: AI Brain 1.5.1 and Remembrance 2.3.1 (2026-10-11)

No app release goes with them: neither module's `MinHostVersion` moved (AI Brain 1.5.0, Remembrance 1.4.0), so there
is no tag and no ProductVersion change. One lane, feature/cli-home-files, fast-forwarded onto master at `236d879`;
publishes `80c9a14` (aibrain) and `2ed0ddd` (remembrance), catalog `6c3616c`. Both catalog descriptions are unchanged
(535 and 762 characters; no module description in the catalog is over 999).

What shipped:
- A Claude Code call no longer carries the instruction files around the module's folder. An installed copy runs Claude
  Code in a folder under the user's profile, and Claude Code reads every `CLAUDE.md` it finds walking up from there,
  so a `CLAUDE.md` (or, through Claude Code's built-in AGENTS.md reader, an `AGENTS.md`) in the user's home folder went
  with every remark and summary. The runner's `ClaudeMdExcludes` now also leave out `**/CLAUDE.md`,
  `**/CLAUDE.local.md` and `**/AGENTS.md`; excluding `CLAUDE.md` alone only swapped in the `AGENTS.md`. Measured from
  a folder under the profile: 5,036 input tokens for a one-word call on 1.5.0 against 859 on 1.5.1. The installed
  app's own log had shown remarks at 6,063 to 6,966.
- Each Claude Code model call's own `--settings` sets `disableAllHooks` and `disableClaudeAiConnectors`. A hook in the
  user's or a project's settings ran inside companion calls, received the prompt and the answer, and its output could
  change the reply (a planted canary made the model answer its word instead of "ok"); on 1.5.1 it does not run.
  Managed hooks still run by design, and an organisation's managed settings and instructions still apply.
- A source invariant refuses the levers that would switch off something an organisation manages or step around its
  monitoring (safe mode, `--bare`, a private `CLAUDE_CONFIG_DIR`, `syncClaudeAiPlugins`, the telemetry switches,
  `CLAUDE_CODE_DISABLE_CLAUDE_MDS`, `allowManagedHooksOnly`, `enabledPlugins` lists, `--setting-sources`). The
  reasons are under `#### feature/cli-home-files` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md).
- [`PRIVACY.md`](../PRIVACY.md) and the "Goes through Claude Code" rows say what a call leaves out and what it does not:
  the user's own settings files are still read, managed hooks can see a call, and Claude Code sends its own usage
  analytics to Anthropic with each call, which the companion does not turn off.
- BACKLOG N-cli-model-effort-12 is closed with what was measured: the extra processes a call starts are Claude Code's
  own (a managed-policy registry read, git checks, its built-in file search, a machine-id read), not the user's setup.

How it was verified:
- Self-tests: `--module-selftest=aibrain` and `=remembrance` PASS on the lane and inside the gate (1,001 and 782
  assertion lines), and the publish verified every module payload current with its source. Source invariants stand at
  490, PASS under `powershell.exe`.
- The gate on the lane, under Windows PowerShell 5.1 with no `-SkipClean`, failed on one line alone: the publish
  freshness of these two modules, which this publish clears.
- Mutation, filtered: 15 new "cli-home-files" cases in `tests/mutate-selftest-guards.py` and 18 in
  `tests/mutate-hardening-guards.py`, each run by exact name with its harness's full baseline: all FIRED.
- Live checks (10 small calls, Claude Code 2.1.293 and Codex 0.160.1) from a folder under the profile, 1.5.0 against
  1.5.1: the token drop above, the hook canary, sign-in and the managed-policy read unchanged, and no claude.ai
  connector fetch.
- One on-screen check of a copy of the build in the real app, its data root under the profile like an installed
  copy's, with guarded clicks and no keystrokes and no screen capture: AI Brain Validate at 869 input tokens,
  Remembrance Validate at 871, a summary of a synthetic transcript at 4,432 (the same transcript measured 4,404 to
  4,418 from a folder outside the profile), the new row sentence on both Claude Code rows, and the Modules pane at
  v1.5.1 and v2.3.1. A separate evidence check confirmed each claim against the screenshots and logs.
- A pre-release review stopped the first attempt on an overclaiming sentence ("your own Claude Code setup left out")
  in the Readme and PRIVACY; it was reworded and every changed sentence re-checked before publishing.

Open, in BACKLOG: N-cli-home-files-05 (Codex reads an `AGENTS.md` above its folder when a `.git` sits there; measured,
with `-c project_doc_max_bytes=0` as the proposed fix, not shipped) and N-cli-home-files-07 (what Codex reports to
OpenAI on a companion call, unmeasured).

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either.

## 📦 Published, modules only: AI Brain 1.5.0 and Remembrance 2.3.0 (2026-10-10)

No app release goes with them: neither module's `MinHostVersion` moved (AI Brain 1.5.0, Remembrance 1.4.0), so there
is no tag and no ProductVersion change. One lane, feature/cli-model-effort, fast-forwarded onto master at `853b185`;
publishes `1a78a8d` (aibrain) and `a39261a` (remembrance), catalog `86d38e1`. Both catalog descriptions now say a
coding-agent CLI runs with a model and effort the user can choose (535 and 762 characters; the parser refuses over
1,024, and no module description in the catalog is over 999).

What shipped:
- A model and an effort for each coding-agent CLI, in both modules: "Claude Code model" (Haiku, Sonnet, Opus, Claude
  Code's default), "Claude Code effort" (Low, Medium, High), "Codex model" (Automatic, plus the models the installed
  Codex lists) and "Codex effort", inside the Coding-agent CLI card. Validate tests the choice on screen, applied or
  not. The CLI rows, AI Brain's Status card, Remembrance's Status line and its summary header name the model that
  answered and the effort.
- This reverses 1.3.0's "No model chooser" (`#### feature/cli-backend` in [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md),
  superseded under `#### feature/cli-model-effort`). With no `--model`, a Claude Code call ran on whatever the user's
  own setup resolved: measured on 2026-10-09, that was opus at xhigh effort, $0.0407 for a one-word call against
  $0.0011 on `--model haiku` (Claude Code's own list-price estimate).
- The defaults were chosen by a measured live eval (2026-10-09: 1,736 arm calls and 140 judge calls on a synthetic
  corpus, every output scored by two blind judges, one from each vendor): AI Brain on Claude Code runs opus at medium
  (the lane's placeholder was haiku at low), Remembrance on Claude Code runs sonnet at medium, and Codex runs its
  automatic pick at low in both. An install that never chose moves to these defaults. The numbers, the method, each
  runner-up and the caveats are under "Defaults chosen by measurement" in the register.
- The advisor and effort levers travel in each call's own settings. A Claude Code model call's `--settings` is built
  for that call (`CodingAgentCli.ClaudeModelCallSettings`) with an `env` block that sets `CLAUDE_CODE_EFFORT_LEVEL` to
  the call's effort and turns the Opus advisor off, so a user's settings file can no longer raise the effort or bring
  the advisor back, and the child's environment drops the effort variable too. A live check planted xhigh and the
  advisor in the call's local settings: the build before the fix ran at xhigh with the advisor while Remembrance's
  header said medium, and the fixed build ran at medium with no advisor.

How it was verified:
- Self-tests: `--module-selftest=aibrain` and `=remembrance` PASS after every lane commit, and again at publish on the
  payloads that shipped, through the real host loader (989 and 770 assertion lines; the five other covered modules
  passed too).
  Source invariants stand at 487 (482 at v1.5.0), PASS under `powershell.exe`.
- The gate on the lane tip `58a54e9`, under Windows PowerShell 5.1 with no `-SkipClean`, failed on one line alone:
  the publish freshness of these two modules, which this publish clears.
- Mutation, filtered: every case the lane added or re-pointed, run by exact name with the harness's full baseline,
  commit by commit: 205 "cli-model-effort" cases in `tests/mutate-selftest-guards.py` and 13 in
  `tests/mutate-hardening-guards.py`. Every run ended with every case FIRED; the BROKEN and WRONG grades met on the
  way were fixed and run again.
- Three on-screen walks of a copy of the build in the real app (2026-10-09, then twice on 2026-10-10), each read
  afterwards by a separate evidence check that held the walker's claims against the screenshots and logs. The third
  walk, on `58a54e9`, ran on a fresh data root and synthetic inputs, with guarded clicks and no keystrokes, and made
  nine real model calls (eight Claude Code, one Codex), each carrying its effort; its checker confirmed
  the round-3 fixes it could show on screen, and marked the four it could not (an Update CLI, a CLI not installed, a
  cancelled read, a test-only change) as resting on self-tests. One covered capture also held a system prompt that the
  walk's covers cannot hide, so a later walk needs a pixel check of the capture under the covers.
- Live checks: the eval above, the settings-lever check above, and the walks' real calls.
- What the round-3 review and the third walk found and did not fix is in BACKLOG as N-cli-model-effort-13 to -16,
  with Remembrance's twin added to -11. -16 (a hidden speech bubble taking the foreground back under a fullscreen
  stand-down) is not yet A/B'd against the shipped AI Brain 1.4.0.

⚠ **The whole mutation harnesses were NOT run**, under the owner's rule that a run of about a day is asked about first.
The live smoke walk (`SMOKETEST.md`) as a whole was not done either; H17 and H18 were rewritten for the new rows.

## 🚢 Released: v1.5.0 (2026-10-08)

Host **1.5.0**, MINOR because it adds plugin ABI (`ICompanionStandDown`, [`VERSIONING.md`](VERSIONING.md)). Two lanes,
merged at `5a10823`. **AI Brain 1.4.0** follows as a separate publish, declaring `MinHostVersion 1.5.0`.

- **A fullscreen app stands a companion down only where it is** (lane feature/fullscreen-per-monitor). The owner,
  2026-10-07: Ctrl+Alt+P gave no thinking dots on Claude Code while a game ran fullscreen on ANOTHER monitor, and
  AgentFlow kept talking meanwhile. The rule they chose over a preference: a companion on a monitor with a fullscreen
  app stands down, one on a free monitor carries on. The host now tells a module, per companion, whether it is stood
  down, from the one condition its own speech hold uses, and it holds every sound of its own while something is
  fullscreen and no companion is in view. AI Brain 1.4.0 answers a companion in view beside a game on a CLI or a
  cloud provider, stands down for the graphics card on the local model as before (its hotkey now says so), and asks
  nothing of a companion hidden with nowhere to go. Decisions under `#### feature/fullscreen-per-monitor` in
  [`DESIGN-REGISTER.md`](DESIGN-REGISTER.md), which supersede F067's log-only refusal and lane feature/cli-backend's
  "declined on every engine".
- **A pane rebuild keeps the user's place** (lane feature/pane-rebuild): the scroll offset, a typed secret and a lit
  Apply now survive a ReloadPaneAfter action, a ReloadOnChange cascade and the refresh after Apply (BACKLOG
  N-rem-cloud-01 and N-cli-token-04, both found on 2026-10-07 in the real window).

At the tag, source invariants stood at **482** (476 at v1.4.0). The mutation harnesses were NOT run whole, on the
owner's choice: after v1.4.0's runs took most of a day they asked for "a MUCH smaller test for iterative releases",
and on 2026-10-08 they chose to skip the whole runs again. What ran instead: every case a lane added or re-pointed,
**42 of 42 FIRED** (self-test guards 19, hardening 11, diagnostics 12), and every case in the four harnesses matching
its target exactly once (**1,440**). The gate on `5a10823` failed only on AI Brain's publish freshness, which the
publish clears.

Pre-tag checks on the tagged tree (`5a10823`), with the owner away from the desk:
- Leak soak PASS over 126 cycles, `SettledGrowth` GDI **+1**, USER **0**, handles **-3** (bounds 16 each) from cycle
  40 to 120.
- Fullscreen stand-down probe PASS on THREE monitors: the companion was off the covered monitor **330 ms** after the
  cover, every companion was hidden **256 ms** after every monitor was covered, and one was back **282 ms** after the
  covers lifted.
- Module-window soak: the first run FAILED on private bytes, **+38.7 MB** over its last segment against a 24 MB
  bound, with handles, GDI and USER flat and every window collected. Four reruns alternating master's 1.4.0 build
  and this one, 4 segments each, all PASSED, and private bytes moved by up to **37 MB** a segment on both builds,
  never growing every segment, so the bound sits inside its own noise (BACKLOG N-release-150-01). Companion Studio,
  the module it drives, is byte-identical to 1.4.0's.
- The new rule in the real app (a copy of this build with AI Brain as its only module, on the local model pinned to
  a port nothing listens on, the hotkey posted to the copy's own window, synthetic windows covering the monitors, no
  input and no screen capture): one monitor covered and the companion in view on another, the ask was declined and
  the reason appeared in a bubble above it; every monitor covered and the companion hidden, the ask was declined and
  nothing was shown or held. That a bubble appeared at all proves the module's `host as ICompanionStandDown` resolves
  through the real loader, since a null cast falls back to the any-monitor answer and says nothing. The sound rule's
  log line was not reached (no animation with a sound played in 45 s); its wiring is pinned by source invariants.
- The Fortunes module self-test took 174 to 187 s on master and on the branch while the owner was gaming, over the
  gate's 180 s ceiling, and timed one gate out; it passed in the integration gate (BACKLOG N-release-150-02).

⚠ **The live smoke walk (`SMOKETEST.md`) was not done before this tag, and the owner was not asked about it this
time.** They waived it for v1.3.0 and v1.4.0 in favour of daily use. The new rows are D7 and D8; H17 changed.

## 🚢 Released: v1.4.0 (2026-10-07)

Host **1.4.0**, MINOR because it adds settings-pane ABI ([`VERSIONING.md`](VERSIONING.md)). It ships the
2026-10-06 effort: a coding-agent CLI the user can choose instead of a local model, the catalog fix for the
outage this repo caused that day, seven new settings primitives, and the owner's approved re-layout of three
panes. 49 commits over v1.3.0, built as eight lanes and merged one at a time. **Three module halves follow as
a separate publish**: AI Brain **1.3.0**, Remembrance **2.1.0** and Fortunes **1.1.0**, each declaring
`MinHostVersion 1.4.0`, so this host must ship first.

At the tag, source invariants stood at **475** (432 at v1.3.0), and the whole mutation runs fired every case:
self-test guards **775**, hardening **253**, AgentFlow **195**, diagnostics **135**. The prompt-option
difftest, both AgentFlow join runs and both bundle audits passed. The self-test-guard and hardening runs were made
on a tree byte-identical to the tagged one (`git diff` empty), by the lane that finished last.

⚠ **The catalog outage of 2026-10-06, caused by this repo, is why the catalog work is in this release.** The
AgentFlow 1.5.0 publish wrote a 1,049-character module description; `RemoteCatalog` refuses one over 1,024 and
threw for the WHOLE catalog, so for about two and a half hours every installed app showed "Couldn't reach the
catalog: Catalog contains an invalid module entry" and could offer no update, pack or companion. The description
was shortened the same day (`4d1e228`). Nothing in the gate, the freshness check or CI had ever run the host's own
parser over the repo's `catalog.json`; that check now exists and the publish scripts refuse to write a catalog the
app would reject. BUG-014 has the post-mortem.

Pre-tag checks on the tagged tree (`365ccf4`):
- Leak soak PASS over 116 cycles, with `SettledGrowth` GDI **0**, USER **+1**, handles **-8** (bounds 16 each)
  from cycle 40 to 80.
- Module-window soak PASS: last segment handles 577 to 568, GDI and USER flat, private -1.1 MB, every window
  collected.
- Fullscreen stand-down probe PASS on ONE monitor (v1.3.0's run had two, so its move-to-the-free-monitor phase
  does not exist here): the companion was off the covered monitor **252 ms** after the cover, every companion was
  hidden at once, and one was back **282 ms** after the cover lifted.

⚠ **The live smoke walk (`SMOKETEST.md`) was not done before this tag.** The owner waived it on 2026-10-07
("I'll test it in real-time through daily use"), as they did for v1.3.0. The new items are H5b, H5c, H8b, H8c,
H17 and H18.

Real-app checks on this box instead, all on synthetic inputs, no GPU:
- **AI Brain through both real CLIs.** Every monitor was covered by a generated screen (a C# build error and a
  sticky note), so neither the screenshot nor its OCR could hold anything of the owner's. Claude Code answered in
  **6.1 s**, Codex in **8.6 s** on `gpt-6.1-sol`, which it picked by itself; both named the error and the ticket.
  No account reached the log, and neither CLI left a session file behind.
- **Remembrance's summary through both real CLIs**, on a generated one-hour meeting transcript with planted
  decisions, owners, open questions and two traps. Claude **19.8 s**, Codex **10.6 s**; every planted item came
  back right, including a decision reversed two and a half hours later, and the header named the vendor the
  transcript went to.
- **The catalog panel**, with the catalog reachable and with it unreachable behind a dead proxy: the red panel
  names the case, the rule, the time and whose fault it is.
- **All three re-laid-out panes**, read from screenshots: cards greyed whole with their "Not used while ..."
  line, path fields, folded setup cards, and the "All packs" / "All genres" rows.

**User-facing since v1.3.0:**

| Change | Ships in |
|---|---|
| One bad catalog entry is skipped and named instead of breaking the whole catalog; structural damage still refuses it | host 1.4.0 |
| Settings > Modules shows a panel naming the entry, the rule, the time and whose fault a catalog problem is, with Try again and Copy details | host 1.4.0 |
| "Couldn't reach the catalog" and "the catalog was reached but refused" are now different messages, everywhere they appear | host 1.4.0, Fortunes 1.1.0 |
| A failed catalog read no longer counts as that week's update check, so the next launch tries again | host 1.4.0 |
| A setting that does not apply now LOOKS greyed in the dark theme, buttons included, and a whole card can grey with one reason line | host 1.4.0 |
| Cards can fold away, file and folder settings show the name with the full path on hover, and list cards get an "All" row with counts | host 1.4.0 |
| A full-width settings card lines up with the columns instead of overhanging them | host 1.4.0 |
| AI Brain can run on Claude Code or Codex instead of a local model, with Validate and Update CLI; every remark, Ask and screenshot then goes through it | AI Brain 1.3.0 |
| AI Brain's pane is the approved layout: a pinned Status row, the engine cards greyed whole, and the OCR engine as a path field | AI Brain 1.3.0 |
| Remembrance's summary can run on Claude Code or Codex, off by default; transcription stays on local Whisper | Remembrance 2.1.0 |
| Remembrance's pane is the approved layout: path fields instead of Browse buttons, and the setup and test tools folded into three cards | Remembrance 2.1.0 |
| Remembrance says in the log what the 72-hour purge deleted, and no delete failure is silently swallowed | Remembrance 2.1.0 |
| Fortunes rebuilds its smart index by itself, including when a pack file changes outside the app, and the pane says its state | Fortunes 1.1.0 |
| Fortunes' pack and genre lists get one "All" row with "12 of 18" counts, replacing six Select all / Select none buttons | Fortunes 1.1.0 |
| Every module that uses AI has a pinned Status row saying what it is running on right now | all three |

## 🚢 Released: v1.3.0 (2026-10-06)

Host **1.3.0**, MINOR because "Update all" is a new host capability ([`VERSIONING.md`](VERSIONING.md)). It ships
the 2026-10-02 feature batch, the owner's requests that day, built as three lanes and merged together.
The two module halves went out first, as a separate publish on 2026-10-05: **Remembrance 2.0.0** and
**AI Brain 1.2.0**. 23 commits over v1.2.7. At the tag, source invariants stood at **432** (422 at
v1.2.7), and the whole mutation runs fired every case: hardening **208**, self-test guards **566**,
AgentFlow **164**, diagnostics **71**. The prompt-option difftest, both AgentFlow join runs (27,180 cases
agree with the JS original) and both bundle audits passed too.

Pre-tag checks on the tagged tree (`c616ee5`):
- Leak soak PASS, with `SettledGrowth` GDI **0**, USER **-1**, handles **-14** (bounds 16 each) over
  cycles 40 to 120.
- Module-window soak PASS: last segment handles 715 to 713, GDI and USER flat, private +12.3 MB, every
  window collected.
- Fullscreen stand-down probe PASS: the companion moved to the free monitor **298 ms** after its own was
  covered, every companion hid **295 ms** after both were, and one was back **310 ms** after the cover
  lifted.

Two real-app runs on this box used no GPU (the whisper build is CPU-only, every other model call went to a
loopback fake Ollama):
- The merged modules, 11/11. AI Brain declined an Ask with nothing sent while Remembrance was transcribing,
  and again while it summarized, then answered once it finished. A by-date capture and an idle snapshot
  landed in the day folder.
- Update all, on a copy of the release build with Remembrance 1.0.17 and AI Brain 1.1.14 installed, against
  the LIVE catalog, 7/7. The pane offered "Update all (2)", one press staged both behind a single restart
  prompt, and one restart applied both.

⚠ **The live smoke walk (`SMOKETEST.md` A to E) was not done before this tag.** The owner waived it on
2026-10-06, to walk it while using the app.

**User-facing since v1.2.7:**

| Change | Ships in |
|---|---|
| "Update all (N)" in Settings > Modules: one press takes every offered update through the row's own path, asks every consent first, and asks to restart once | host 1.3.0 |
| No update path offers a build this app cannot run; such a row says it needs a newer app instead | host 1.3.0 |
| A staged update shows as staged instead of offering its button again; Update all leaves a module set to uninstall alone | host 1.3.0 |
| Two buttons with the same label on different cards no longer show each other's result after a reload, and a second reloading action no longer drops an edit the first one put back | host 1.3.0 |
| BUG-013: "Download that model" fetches the model shown in the dropdown, answers in the pane, and a later Apply no longer undoes its selection | Remembrance 2.0.0 |
| Transcription and Summary each have one "Refresh local models" and one "Validate" | Remembrance 2.0.0 |
| Storage is a choice of a folder per capture or a folder by date; nothing is filed loose in the storage root, idle snapshots included | Remembrance 2.0.0 |
| AI Brain stands down while Remembrance runs a local model, so it cannot evict that model mid-job; the Ask hotkey says why | AI Brain 1.2.0 |

Found on the way and corrected in the post-tag commit: the fullscreen probe's documented command, in
its README and in [`RELEASE-CHECKLIST.md`](RELEASE-CHECKLIST.md), lacked the two arguments the probe
requires. The bare form prints usage and exits 2, the same code the probe uses for INCONCLUSIVE.

## 🚢 Released: v1.1.4 (2026-09-11)

Host **1.1.4** plus six module publishes — one per published module, which is what the table below
and `modules-dist/modules.json` both list; "seven" sat here and in the header table until 2026-09-17.
Leak soak PASS before the tag: `SettledGrowth` GDI **0**,
USER **0**, handles **−9** (cycle 40 → 80, bounds 16 each), private bytes **+10.9 MB** on raw samples
(bound 64 MB). GDI sat at exactly 46 and USER at exactly 57 at both settled samples, matching BUG-004's
finding that this build settles flat.

| module | version | why it moved |
|---|---|---|
| fortunes | 1.0.1 | cleaned `ModuleKit.dll` (no build path) |
| aibrain | 1.1.4 | cleaned ModuleKit, then instrumentation, the persona audition, and the repeat guard |
| petstudio | 1.0.2 | cleaned ModuleKit |
| reminder | 1.0.1 | cleaned ModuleKit |
| remembrance | 1.0.1 | cleaned ModuleKit |
| blinkingled | 1.0.1 | cleaned ModuleKit |

**What shipped, beyond the module features:** the inverted update notification is fixed and gated, the
maintainer's absolute build path is gone from both `Contracts.dll` and `ModuleKit.dll`, and three new
assertions exist that each catch a defect the previous suite could not see. Full reasoning in
[`handoff.md`](../handoff.md)'s twelfth-session entry; not duplicated here.

**Pre-tag verification actually performed**, so the gap is precise rather than implied:

- Full gate green on a clean rebuild; leak soak PASS (numbers above); MSI built and passed all 23
  surface assertions plus ICE validation.
- **A real MSI install was done** (`/passive`, fresh) and the installed 1.1.4 exe launched with
  `tray icon set: ... shellHasIt=True` on the FIRST add. That is BUG-001's own repro, passing on the
  shipped artifact rather than on a self-test. It also loaded modules left by an earlier install at
  their older versions (`aibrain 1.1.1`, `fortunes 1.0.0`), which is the in-app update path having
  something real to offer.
- Both new AI Brain features exercised in the real app against a live `gemma3:4b`, driven through UI
  Automation.

**⚠ Still NOT done: the full `SMOKETEST.md` A-E walk, and the UPGRADE path.** The install above was
onto a machine with no registered install, so it exercised first-install rather than
install-over-previous, and the checklist is explicit that the upgrade path is the one users take. The
A-E script also covers speech routing, the poke ladder, drag, multi-monitor pinning and fullscreen
stand-down, none of which was touched. Recorded rather than glossed, because that file's own preamble
lists the bugs that reached users precisely because this step was skipped.

*(The two verification gaps this entry records — the full `SMOKETEST.md` A-E walk and the upgrade
path — were in [`BLOCKED.md`](BLOCKED.md) and moved to [`../BACKLOG.md`](../BACKLOG.md) on
2026-09-17, as actionable. The blocker was "needs a real reinstall of the MSI over a previous
install", and by then there was one: 1.1.4 is installed on the dev box and WiX 5.0.2 is a global
dotnet tool.)*
