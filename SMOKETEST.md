# Live smoke test

**What this is.** The checks that require a human to open the app and look at it. Everything else in this
repo (the gate, 891 source invariants, 17 self-tests, two soaks, the mutation suites) proves the code does
what it says. Nothing in it proves the code says the right thing.

*(Those two numbers were wrong three times, so they are now GATE-ENFORCED rather than maintained:
`tests/runtime-hardening-selftest.ps1` counts its own line-start `Assert-True` sites and the flag
table in `tests/Invoke-SelfTests.ps1`, and fails if either figure here disagrees. Both drift
directions are mutation-tested. Deleting the numbers was the other option and the weaker one — a
reader wants the size of the suite, and a number that re-measures itself cannot go stale. Read them
as static CALL SITES: the runtime PASS count is higher because ten sites sit inside `foreach` loops,
and a bare `grep -c 'Assert-True'` overshoots both, counting the helper's own definition and a
comment mentioning it. `tests/DesktopAICompanion.CoreTests/Program.cs` is the in-repo model for
this whole class of problem: it counts its groups rather than hardcoding them (`Run` increments
`_groups`, and the closing PASS line prints that count).)*

*(Three GUI smokes are automated and deliberately not wired into the gate: `tests/tray-menu-smoke.ps1`,
`tests/debug-menu-smoke.ps1` and `tests/tray-question-smoke.ps1` (app 1.6.0; it opens the debug window with
`DESKTOP_AI_COMPANION_DEBUG_WINDOW=1` instead of SHIFT, and reports the checks that need synthetic input as NOT RUN,
exit 3, in a session that drops it). All need an interactive desktop session. The second holds SHIFT with
`keybd_event` across the launch and asserts that the debug window appeared, so a run from an agent or
service session, where synthetic SHIFT does not reach the app, ends in `SMOKE FAIL: SHIFT did not reach
the app` whatever the build: measured 2026-09-30 by the coordinator on the campaign build (master
`30f99c3`) and on the pre-campaign build alike. A FAIL from an unattended run is a verdict on the session,
not on the build; run it from the desktop you are sitting at.)*

**Why it exists.** Five of the eleven releases v1.9.4 through v1.9.14 shipped a bug that the full automated
suite passed straight over, and every one of those bugs was visible in the first thirty seconds of use:

| shipped in | what a user saw | caught by |
|---|---|---|
| v1.9.8 | the app never noticed a new version, however often you restarted | user, same day |
| v1.9.10 | a UFO drew on top of a fullscreen game | user, smoke testing |
| v1.9.11 | a companion pinned to monitor 2 spawned on monitor 1 | user, within the hour |
| v1.9.12 | a small companion played its walk animation without moving | user, smoke testing |
| v1.9.13 | the tray listed companions by folder id, so "Remove a companion" offered "Shimeji 3x56f4pl" | user, browsing companions |
| v1.9.15 | a fresh install put the companion on screen with no tray icon in sight | user, first launch |

None of these needed a debugger. They needed someone to look.

**How long.** By the section headings below, the full pass is about 47 minutes and the **Core** sections
(A through E) about 17, before the three long-running steps in H: H7e waits 70 minutes for the Zoom
sign-in renewal, H8d records for ten minutes, and H8f needs a recording past one hour and another past
three. Start those early, or leave them for a release that touches those modules. (This said 35 and 12
minutes from the first commit until N-audit-1106-207; the headings never added up to either.) The Core
sections catch the class of bug above; do at least those before every release. Sections F through K are
worth a full pass when the release touches them, and once a month regardless. Section K only matters when the release
touches the installer, but when it does it matters a lot: the installer is the one component whose failures
are invisible to every automated check in this repo.

**Before you start**

- [ ] Install the built MSI **over the previous version**. Never test a clean-machine install only: the
      upgrade path is the one users actually take, and it is the path that skips refreshing a file whose
      version did not change.
- [ ] Note the version you are testing and the version you upgraded from. Both go in the report.
- [ ] Have at least two monitors attached for section C. If you only have one, say so in the report rather
      than marking those rows passed.

Record anything odd even if it is not in a row here. The rows are the failures we already know about; the
useful ones are the failures we do not.

---

## A. Launch and baseline (2 min)

- [ ] **A1. The app starts and your companions appear.** Your saved mix restores, not a default single sheep, and
      not a different count than you left.
- [ ] **A2. Every companion is fully drawn.** No half-sprite, no black rectangle in a corner of a frame, no companion
      floating above the taskbar or sunk into it. A companion standing on the floor has its feet on the taskbar's
      top edge.
- [ ] **A3. Nothing is stuck to the cursor.** Move the mouse across the desktop without clicking.
- [ ] **A4. The tray icon is in the VISIBLE tray, not the hidden-icons flyout**, and its menu opens.
      Look at the taskbar without clicking the `^` chevron first. "The icon exists somewhere" is not the
      check: the v1.9.15 regression was an icon that registered perfectly and worked perfectly from inside
      the flyout, one of thirty, which the user reasonably read as "there is no tray icon". On a **fresh
      install** especially, since that is the case Windows 11 hides by default.
- [ ] **A5. The icon's label reads "Desktop AI Companion"**, not "eSheep Desktop Pet" and not a companion's
      name. Hover it, and check the flyout listing too: Windows caches the label from the first icon it ever
      accepted from that install path, so a stale one is sticky and is what a user scans for when hunting
      the icon. It is a constant app name on purpose, because Windows keys that entry on the executable and
      several companions can be on screen at once, so naming one of them there described whichever happened
      to be the default.

## B. Companion motion (5 min, the highest-value section)

This is where the walk-in-place bug lived, and it is invisible to every test we have.

- [ ] **B1. A walking companion actually travels.** Watch one companion walk left and one walk right. The companion must
      CHANGE POSITION on screen, not merely cycle its legs. This is the v1.9.12 regression: the animation
      played perfectly while the companion stayed put.
- [ ] **B2. Repeat B1 at a small companion size.** Set a companion to 25% in the Companions pane and watch it walk. Small
      sizes are where velocity rounding fails first, and 100% can look fine while 25% is frozen.
- [ ] **B3. A companion falls and lands.** Drag one to mid-screen and drop it. It falls, lands on the taskbar or
      a window, and does not sink through or hover above.
- [ ] **B4. A companion climbs a wall and reaches the ceiling.** Watch for a few minutes, or drag a companion to the
      left or right screen edge. It should grip, climb, and cross onto the ceiling rather than grabbing the
      wall and hanging motionless.
      > **Do not go looking for a `walk_right` to trigger this from Companion Studio's timeline: converted companions
      > do not have one, by design.** A Shimeji skin draws `walk_left` and `walk_right` from the *same*
      > sprites with only the direction reversed, so the converter keeps one copy and mirrors it at runtime.
      > The mirror is the `turn` animation, a single frame carrying `<action>flip</action>`, which flips
      > every sprite and negates the x-velocities. To drive a rightward walk and a right-hand wall climb by
      > hand, chain **`turn` then `walk_left` then `climb_left`**. Every `_left` name in the reachability
      > map is really "this pose, in whichever direction the companion is currently facing".
- [ ] **B5. A companion on the ceiling looks deliberate.** Converted Shimeji companions draw the ceiling pose lying
      flat rather than upside down. That is the source art and it is not a bug. What IS a bug: art cut off
      at the cell edge, or a companion drawn 60px away from the surface it is supposed to be touching.
      > A converted companion has exactly **one** ceiling animation, named `climb_ceiling_*`, and it will often
      > read as "a wall climb facing the other way" because the artist rotated the figure about 90 degrees
      > instead of inverting it. Before calling that a mislabel, check the source declaration rather than
      > the picture: an Android-Shimeji bundle's `animation.json` gives every action an explicit
      > `type` (`GROUND` / `WALL` / `CEILING` / `AIR` / `USER`) and `subtype` (`CLIMB`, `DESCEND`, `HANG`).
      > Luffy's `climb_ceiling_left` is declared `CEILING` / `HANG`, moves horizontally (`x=-6, y=0`), is
      > entered from a wall climb hitting a `horizontal` border and exits to `descend` on a `vertical` one.
      > Four signals, all agreeing. **Judging this from the art alone once produced a confidently wrong
      > "fix" that had to be reverted**, so the source declaration is the thing to look at.
- [ ] **B6. A companion jumps.** The arc rises and falls smoothly and the landing is on a surface, not in mid-air.
- [ ] **B7. Drag a companion around and drop it.** It swings from the cursor while held, and releases cleanly.
      Then move the mouse: **the companion must not follow the cursor.** A companion welded to the mouse was a real
      shipped bug.
- [ ] **B8. Drop a companion onto a window's title bar.** It stands on it, walks along it, and can grip a side or
      hang underneath. Critically, **a companion hanging under a window must be able to let go** and fall.
- [ ] **B9. Leave a companion idle and watch a full rest.** A rest animation (sitting, reading, sleeping) should
      play for roughly 9 to 12 seconds, long enough to watch. A rest that flashes past in under a second is
      the bug.
- [ ] **B10. Move a companion toward a screen edge.** It walks all the way to the edge, not to a stop some
      distance inland.

## C. Multiple monitors (4 min, needs 2+ screens)

- [ ] **C1. The per-companion screen dropdown appears.** Companions pane, under a companion's size row, a small `screen`
      dropdown listing `Any screen` plus each monitor with its resolution. It is deliberately hidden on a
      single-monitor machine.
- [ ] **C2. Pin a companion to a non-primary monitor, then Add it.** It spawns on THAT monitor. This is the
      v1.9.11 regression: the pin was read before the companion was registered and fell back to whichever companion was
      selected, so everything landed on screen 1.
- [ ] **C3. The pin survives a restart.** Close the app, reopen it, the companion is still on its monitor and the
      dropdown still shows the choice.
- [ ] **C4. A pinned companion stays put.** Watch it for a few minutes; it never crosses to another screen.
- [ ] **C5. Set the companion back to `Any screen` and Add it a few times.** With `Let companions spawn on any screen`
      ON, it lands on different monitors across spawns. With it OFF, always the primary.
- [ ] **C6. Known limitation, confirm it still reads honestly.** An unpinned companion does NOT walk between
      monitors; it spawns on one and lives there. The setting is labelled `Let companions spawn on any screen
      (they stay on the one they appear on)` precisely so this is not a surprise. If the label ever implies
      traversal again, that is a regression in the wording.

## D. Fullscreen applications (4 min)

Use a real fullscreen or borderless-fullscreen game if you have one. A fullscreen video player is a weaker
but usable substitute.

- [ ] **D1. Go fullscreen. Every companion disappears.** Not "most companions", not "after a while".
- [ ] **D2. Stay fullscreen for several minutes.** Nothing reappears. This is the v1.9.10 regression: the
      hide ran once per transition, so anything that made a companion visible afterwards won permanently.
- [ ] **D3. Specifically watch for the UFO.** The sheep's `spawn_ship` respawn animation drew over a
      fullscreen game because it made a companion visible outside the normal spawn path. Give it long enough for a
      respawn to happen.
- [ ] **D4. Alt-tab out. Companions come back.** All of them, in sensible positions, not stacked in a corner.
- [ ] **D5. AI Brain, if configured.** With `Stand down while a fullscreen app is running` ON, going
      fullscreen releases the model. Confirm with `ollama ps` from a terminal: the model should disappear
      from the list rather than sitting in VRAM. Fortunes speak in its place.
- [ ] **D6. A pinned companion hides rather than moving.** A companion pinned to the monitor a fullscreen app takes over
      should vanish, not relocate to a free screen.
- [ ] **D7. Two monitors: a companion beside the game keeps working (app 1.5.0, AI Brain 1.4.0).** With the game
      fullscreen on one monitor and an unpinned companion moved to the other, AI Brain on a coding-agent CLI or a cloud
      provider answers the Ask hotkey there (thinking dots, then the answer). On the local model with `Stand down while
      a fullscreen app is running` ON, the hotkey is declined and the companion says `A fullscreen app is running, so
      I'm leaving the graphics card to it. Ask me again when it closes.` This is the owner's report of 2026-10-07: the
      hotkey did nothing on Claude Code while a game ran on ANOTHER monitor.
- [ ] **D8. One monitor: nothing is heard while the companion is hidden.** With every companion hidden behind the game,
      an AgentFlow prompt or a reminder makes no chime and the companions' own sounds stop; the diagnostics log says
      `sounds held: a fullscreen window is up and no companion is in view` once. The held line is said when the game
      closes. Preferences' **Test sound** still plays, since you pressed it.

## E. Speech and bubbles (2 min)

- [ ] **E1. Right-click a companion.** It speaks. The bubble is sized to the text, not clipped and not enormous.
- [ ] **E2. Wait for an unprompted fortune.** One arrives on the drop interval.
- [ ] **E3. With several companions on screen, trigger an app-wide message.** Exactly ONE companion speaks, not all of
      them. Preferences names which: `Companion that speaks for the app (reminders, fortunes)`.
- [ ] **E4. Check quoted or non-ASCII text renders.** No mojibake, no boxes.

## Q. Questions by the clock (5 min, app 1.6.0)

`tests\tray-question-smoke.ps1` automates the card's basics (placement, no focus taken, press / click-and-Enter /
timeout, the tray's "No answer", nothing in the log). These are the parts only a person can judge. Launch with SHIFT
held (or `DESKTOP_AI_COMPANION_DEBUG_WINDOW=1`) and use the debug window's **Tools → Ask a test question**.

- [ ] **Q1. The card sits just above the clock** and reads well in the current theme; switch Preferences' theme and ask
      again: the next card follows it. Nothing else on the taskbar moved.
- [ ] **Q2. Type in another window while a card appears.** No keystroke goes to the card; clicking a button answers
      without your window losing focus; clicking the card's text gives it Tab/Enter, and Esc hands focus back.
- [ ] **Q3. Start a PowerPoint slideshow (F5), then ask.** No card until the slideshow ends; then it appears. Repeat with a
      fullscreen video on the TRAY's monitor (held) and on another monitor (not held).
- [ ] **Q4. Lock the screen (Win+L) with a card up.** After unlocking it is back, with at least 30 s left.
- [ ] **Q5. Share your screen in Teams with a card up.** The other side does not see it (and a Snipping Tool capture does not
      show it either -- that is the capture exclusion, by design).
- [ ] **Q6. Open Options (modal) while a card is up.** The card's buttons still work.
- [ ] **Q7. Narrator on, ask a question.** Narrator announces it; Tab reaches each button and reads its label.
- [ ] **Q8. Move the taskbar to another edge or turn on auto-hide** (Windows 10, or 11 with a third-party mover). The card
      follows the notification area and never sits under the taskbar.

---

## K. The installer itself (4 min, only when the release touches it)

Run the MSI **over a running app** — that is the path that used to fail.

- [ ] **K1. A "Start fresh?" page appears before the licence, with the box UNTICKED.** It was authored once
      as a dialog MSI could never reach, so it existed in the package and never rendered.
- [ ] **K2. The page hands off to the licence cleanly.** No dialog flashing up and vanishing. Every stock
      WixUI dialog shares one background image; a page with different chrome makes that hand-off visible.
- [ ] **K3. No "files in use" prompt, and the running companion closes by itself.** With the app running, the
      installer should neither stop on "unable to automatically close all requested applications" nor leave
      you with companions on screen and no tray icon.
- [ ] **K4. "Launch Desktop AI Companion" is ticked on the finish page, and the companion actually starts.**
      Then re-run **A4**: an install is the one path that gets a brand-new Windows tray entry, and a
      brand-new entry is the one Windows 11 hides.
- [ ] **K5. Repair works.** Delete a DLL from the install folder, then run the MSI and choose Repair. The
      file must come back. Repair used to be greyed out entirely.
- [ ] **K6. Tick "clear all settings and modules" ONLY when you mean it.** Everything goes: settings, companions,
      fortunes, every module and its configuration. Verify afterwards that the app starts as a first run.
      **Back up `%LOCALAPPDATA%\DesktopAICompanion` and `<install>\modules` first.**

## F. Preferences and panes (4 min)

- [ ] **F1. Every pane opens without throwing.** Click through all of them.
- [ ] **F2. Change a value, Apply, close, reopen.** It persisted.
- [ ] **F3. The footer shows the version.** `v1.0.0` when current.
- [ ] **F4. When an update exists, the footer reads `1.0.0 → 1.0.1` and is clickable**, opening the
      GitHub releases page.

## G. Companions pane (4 min)

- [ ] **G1. Add a companion and Remove a companion.** The mix changes on screen immediately.
- [ ] **G2. The mix survives a restart.**
- [ ] **G3. Change a companion's size.** It redraws at the new size, and (see B2) it still MOVES at small sizes.
- [ ] **G4. Open the Companions pane and WAIT, without pressing anything.** New companions and updates should appear
      on their own within a few seconds. That is the point of the weekly check: the pane renders the last
      known answer immediately and refreshes itself on open. Pressing `Check for companions and updates` should
      still work, and should re-check rather than showing you a cached answer.
- [ ] **G5. Update a companion that is ON SCREEN.** It should be closed and respawned on the new skin, and the
      status line should say so. Previously the old skin kept walking around, and removing and re-adding the
      companion by hand brought the OLD skin back, silently, because the parse was cached.
- [ ] **G6. Update the ACTIVE (default) companion.** This one asks you to restart instead, deliberately: swapping it
      in place would close every companion on screen. Then RESTART and check that the new version is what runs
      (app 1.5.1): `diagnostics.log` says the default companion "runs from its companion file", with "the copy
      saved in settings differed from it and has been replaced" on that first launch only. When that launch
      replaces a copy that carried no marker, the line goes on ", and that copy is kept in <path>": that file
      holds the old copy, and no later launch writes a second one for it. Only a settings file written by 1.5.0
      or earlier holds such a copy, and it is replaced only when it differs from the companion file, so an
      Update and a restart both on 1.5.1 show no such clause. Before 1.5.1 the restart changed nothing,
      because the launch ran a copy saved in settings.json and never read the
      updated file (BACKLOG N-stale-pet-xml-01). With a copy of it also added by id, the status line says that
      copy was reloaded and that the default companion waits for the restart.
- [ ] **G7. Download a new companion and add it.** It appears in the gallery with a thumbnail, downloads, spawns.
- [ ] **G8. A broken library pet shows its startup notice once (owner-only, pending).** Exit the app and enable its Windows notifications.
      In a dedicated PowerShell window, set `$env:DESKTOP_AI_COMPANION_DATA_ROOT` to the absolute path of a new,
      empty test folder. Launch the test app from that window on each restart. In the Companions pane, download
      a working non-built-in companion into this fresh profile. Click **Use** in the gallery, confirm the companion
      appears, then exit. Back up `companions/<pet-id>/animations.xml` from the test folder to a separate folder.
      Replace the test copy with a single `<` and restart. Look for **Companion at startup** naming the selected
      pet and saying it is running the saved copy, with the reason the companion file failed. Exit and restart
      again with the same file. After the first notice was
      delivered, the second launch should stay quiet. Exit and restore the backed-up XML. Relaunch and confirm
      the selected companion appears again.

## H. Modules (6 min, plus the waits in H7e, H8d and H8f)

- [ ] **H1. Open the Modules pane and WAIT.** An available update should show up on its own, without
      pressing `Check online`. Installed modules show their versions either way.
- [ ] **H2. Install a module.** It restarts cleanly and its settings appear.
- [ ] **H3. Update a module.** It restarts cleanly and **keeps its settings**.
- [ ] **H3b. Update all.** With two or more updates offered, press **Update all (N)** beside `Check for modules
      online`. An update asking for new permissions asks first, the status line names each module as it
      downloads, the other buttons grey out until it ends, and **one** restart prompt follows. Decline it and
      each row says its update is staged; restart and every module is on its new version with its settings kept.
- [ ] **H4. Uninstall a module.** Clean removal, no orphaned pane.
- [ ] **H5. Fortunes.** Speaks on right-click and on the idle interval.
- [ ] **H5b. Fortunes smart index.** With `Smart, context-aware picks` ticked, **Options → Fortunes** opens with a
      full-width **Status** card above every other card, reading `N fortunes from M sources | smart index: up to date
      (built HH:MM) | content: <level>`, and the Selection card's `Smart index` row reads `✓ Up to date (N fortunes,
      built HH:MM).`; there is no `Rebuild smart index` button. Drop a pack `.txt` into the fortunes folder (`Open
      fortunes folder`) without pressing Rescan, wait a few seconds and reopen the pane: the pack is listed, and both
      lines either name the rebuild (`Rebuilding after a change in the fortunes folder (…, started HH:MM)`) or are up
      to date again with the larger count. Untick the box and Apply: the Status card reads `smart index: off, picks
      are random`.
- [ ] **H5c. Fortunes pack lists (layout F2).** In **Options → Fortunes**, `Fortune packs` and `Available online`
      open with an `All packs` row and `Genres` with an `All genres` row, each reading `N of M` on the right, every
      group header reads ticked of total (`12 of 18`), line counts sit in a muted column, and no `Select all` or
      `Select none` button is left on the pane. Untick `All packs` on Fortune packs: every box and count follows and
      Apply lights up; Cancel, reopen, and every pack is ticked again. Untick it and Apply: the `Right now` line reads
      `✗ No fortunes match these filters`; tick it and Apply to restore. Then start the app with `HTTPS_PROXY` at a
      dead port and press `Check online for packs`: Available online becomes a red box whose first line is
      `✗ Couldn't reach the catalog` and whose last is `Checked today at HH:MM. “Check online for packs” tries
      again.`, with nothing beside the button. Without the proxy the same button lists the packs under the plain
      grey hint.
- [ ] **H6. AI Brain, if configured.** Ask a question: one answer, correctly sized bubble, no mojibake.
- [ ] **H7. Reminder.** Add a calendar, set its `Reminder companion (which companion speaks this calendar)` to a
      specific companion, and confirm THAT companion announces. The dropdown should list only companions currently active.
      **Options → Reminders** opens with the full-width Status card first (`Feed status` and `Check now`), above
      `Calendar 1` (Reminder 1.0.8).
- [ ] **H7b. Reminder's join question (Reminder 1.1.0, app 1.6.0).** With no companion on screen, put a meeting with
      a Teams link into a calendar starting a minute from now and keep `Ask me to join when a meeting starts` (Timing)
      ticked. The lead-time line, when a companion is out, no longer ends `Join link is in the tray.` At the start a
      card above the tray clock reads `<title> is starting.` with the calendar's name as its heading and `Join` /
      `Dismiss`; `Join` opens the meeting. Again with a second meeting: leave the card, join the call in Teams, and
      within about 20 seconds the card is gone and `diagnostics.log` has `join question withdrawn: Teams is using the
      microphone`, with no meeting title anywhere in the log. A third left alone disappears three minutes after its
      start. Untick the setting and Apply: the next meeting asks nothing. Restart the app inside a meeting's first
      three minutes after answering its card: it is not asked again.
- [ ] **H7d. Join & record (Reminder 1.2.0, Remembrance 2.5.0).** With Remembrance installed and idle, the join card
      reads `Join` / `Join & record` / `Dismiss`. Press `Join & record`: within about five seconds Remembrance's tray
      shows it recording, the capture is named for the meeting, the meeting opens, and `diagnostics.log` has `join &
      record: asked Remembrance to start a recording` then `join & record: Reminder's Join & record asked for a
      recording; starting one`, with no meeting title. The next meeting's card lists `Join & record` first. While that
      recording runs, a third meeting's card shows only `Join` / `Dismiss`. Untick Remembrance's `Let Reminder's Join &
      record start a recording` and Apply: the button is gone from the next card. Uninstall or disable Remembrance:
      gone as well.
- [ ] **H7c. Reminder's Done / Snooze (Reminder 1.1.0, app 1.6.0).** Add `in 1m Pizza` and wait, with no companion
      on screen: the personal chime plays and the card asks `Reminder: Pizza` with `Done`, `Snooze 10 min` and `Snooze
      1 hour`; no bubble. Press `Snooze 10 min`: the reminder's row reads `, snoozed until <time>`, it survives a
      restart, and it asks again then. Leave that card for its five minutes: snoozed ten minutes once more; leave the
      next one too and the row is unticked (missed). A `daily` reminder offers only `Done` and `Snooze 10 min`, and
      left alone it is still ticked for the next day. With quiet hours covering now, nothing is asked until they end.
- [ ] **H7e. The Zoom card (Reminder 1.3.0).** Make the Zoom app as `modules/Reminder/ZOOM.md` says. **Options →
      Reminders** shows Calendars 1-4 as before and a `Zoom` card where Calendar 5 was. Set it to `Zoom`, paste the
      public client ID, Apply, press `Sign in to Zoom…`: the browser opens Zoom's consent page; allow it; the tab
      reads `Zoom has answered`; the card's `Zoom sign-in` line reads `✓ Signed in` and, after `Check now`, counts the
      meetings you host in the next 48 hours. Schedule a Zoom meeting starting in 8 minutes with NO calendar invite: it
      is announced with `(Zoom)` and offers Join. Schedule one WITH the Outlook invite: announced once, from the
      Outlook calendar, and the card counts it `also on a calendar`. A recurring meeting shows its next occurrence.
      **Invited meetings:** add the `meeting:read:list_upcoming_meetings` scope to the app, sign in again, tick `Also
      read meetings I'm invited to`, Apply, `Check now`. A meeting someone else hosts that you see in the Zoom desktop
      app (from its connected calendar) within the next 24 hours should now be announced with `(Zoom)` and offer Join.
      If it never appears while the card reads `✓ Signed in` with no warning, Zoom does not return that invite through
      its API: record which kind of invite it was in the walk log. That is the one thing this row exists to learn.
      If the card instead warns `Zoom sent an empty answer for the meetings you are invited to`, that is Zoom's own
      acknowledged fault on that request (2026, reported with connected calendars, a fix tentatively targeted for
      Zoom's November release), not an answer about your invites: record it with the date and repeat this step once
      the Zoom Meetings API changelog lists the fix. An invite on the Outlook slot that you have DECLINED there, and
      that the Zoom app also shows: no reminder and no Join question from either card.
      **Leave the app running at least 70 minutes after signing in** and press `Check now`: still `✓ Signed in`.
      That is the hourly renewal, the one step not confirmed against Zoom before release. If it reads `Zoom refused
      the sign-in` or `no longer accepts`, record it in the walk log. `Sign out of Zoom` reads `✓ Signed out`, and
      `diagnostics.log` has `zoom: signed in` / `zoom: signed out` and no title, link or token. `zoom-signin.dpapi`
      in the Reminder data folder is gone after the sign-out.
- [ ] **H8. Remembrance.** Record something and confirm it captures and transcribes.
- [ ] **H8b. Remembrance's settings pane (mockup R2).** Needs Remembrance 2.1.0 on host 1.4.0. **Options → Remembrance**
      opens with the full-width Status card first, then Sources, Hotkeys, (since 2.4.0) Meetings, Storage, Transcription, Summary, Local Ollama
      and Coding-agent CLI, and three cards that fold: `Set up and check Whisper` and `Set up and check Ollama` (each
      `1 setting, 4 buttons`) and `Try it on a file` (`2 buttons`). All three start closed, except that the Whisper card
      opens while Whisper is not set up and the Ollama card while the summary is on with Local Ollama and no model. No
      `Browse for…` button is left: the storage folder, the whisper-cli path and the Whisper model file each show the
      name in the box with its folder muted under it, the whole path on hover, and a `…` button inside the field
      (whisper-cli offers `.exe` files, the model `.bin`); a blank storage folder reads `Documents\Remembrance (the
      default)`. Choose a folder with `…`: the field changes and Apply lights; Apply, reopen, and it is still there. With
      `Local Ollama` chosen under `Summary runs on`, the Coding-agent CLI card is greyed whole with `Not used while
      “Summary runs on” is Local Ollama.` under its title and its two buttons cannot be pressed. Open `Set up and check
      Whisper` and press `Refresh local models`: the card stays open over its answer.
- [ ] **H8c. Remembrance says what its purge deleted.** Needs Remembrance 2.1.0, and a storage folder holding nothing
      older than 72 hours (point it at an empty folder for the check). In it, make a folder
      named `Purge Check - 2026-01-01 09-00-00` holding a copy of any `.wav` renamed `recording.wav`, then date the file
      and then the folder four days back (PowerShell: `(Get-Item <path>).LastWriteTime = (Get-Date).AddDays(-4)`, and
      `.CreationTime` too for the folder). About a minute after the app starts, `diagnostics.log` has exactly one line
      ending `[remembrance] purge: removed 1 recording audio file(s) older than 72 h, and 1 empty folder(s)`, the folder
      is gone, and no Remembrance line names it. Restart with nothing that old in the folder: no purge line at all.
- [ ] **H8d. Remembrance converts the tracks as they arrive.** Needs Remembrance 2.4.0 on host 1.6.0, on the console.
      Record ten real minutes with both sources, clapping once near the start. While it records, `recording.mic.wav`
      and `recording.system.wav` in the capture's folder grow by about 1.9 MB a minute each (not about 22). After the
      stop: `diagnostics.log` has no `% shorter than the time recorded` line and no `stopped saving` line, the two
      tracks' lengths are within half a second of the time recorded, the clap lands within 50 ms of itself on both
      tracks in `recording.wav`, and it transcribes. This is the only check of the conversion on real devices.
- [ ] **H8e. Remembrance notices the meeting ending (Teams, then Zoom).** Needs Remembrance 2.4.0 on host 1.6.0 and
      `When the meeting ends` at `Warn, then stop`. Before the call, note
      `HKCU\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone`'s Teams entries
      (`MSTeams_*`, `Microsoft.Teams.*`). Start recording in the lobby: nothing is asked while nobody talks. Join, talk,
      and mute for a minute: `LastUsedTimeStop` stays 0 while muted (muting does not release the microphone) and no
      card appears. Hang up and leave the card: about 20 seconds after the hang-up the card above the clock asks `Your
      meeting looks over. Keep recording?`; about two minutes later the recording stops and saves, `diagnostics.log`
      has `meeting watch: asked remembrance.meeting-over (Teams let go of the microphone)`, `stopping: the meeting
      looked over (Teams let go of the microphone) and nobody answered` and `kept the first …; trimmed … after the
      meeting ended (no answer)`, no meeting name in any of them, and `recording.wav` ends about 30 seconds after the
      hang-up. Again, pressing `Stop now`: the whole recording is kept and nothing is trimmed. Repeat with Zoom.
- [ ] **H8f. Remembrance's other questions.** Same build. Set `Longest recording` to 1: at an hour the card says
      `Recording has reached the 1-hour limit.`; `Keep 30 more min` asks again 30 minutes on; leaving it stops the
      recording whole. With two back-to-back calendar items, record into the first: when the second starts the card
      says `"<second>" has started.`, and `Start new recording` leaves two captures, the second named for the second
      meeting. Turn on `Offer to record meetings`, nothing recording, and join a Teams call during a calendar meeting:
      after about 20 seconds the card offers to record it, `Record` starts a recording named for the meeting, and the
      card is absent from a Teams screen share throughout. Leave one recording running past three hours with the
      default limit: it asks at three hours and no `stopped saving` line appears.
- [ ] **H8g. Remembrance's Status warnings.** Point `Where recordings are stored` inside your OneDrive folder: the
      Status card ends `⚠ The storage folder is inside OneDrive: recordings upload to the cloud, …`; point it back
      outside and the warning goes. The `Meeting apps` row on the Meetings card reads `Teams and Zoom, from the start
      and stop times Windows keeps of their microphone use.`
- [ ] **H8h. Remembrance 2.6.0 — time-first names and the rename.** With `Create a folder by date`: record a short
      meeting from a calendar item; that day's folder gets `<date> <HH-mm> <meeting>.wav` and its transcript (and summary)
      beside it, and a second recording of the same item started in the same minute gets ` (2)`. Open the options: the
      Storage card's `Older recordings` line counts the recordings still named `<meeting> - <date> <HH-mm-ss>` (on the
      owner's box on 2026-10-20: 3 recordings in 2 day folders, 8 files). While recording, press `Rename older recordings
      to the new names`: it says it waits and nothing moves. Stopped and transcribed, press it: the answer counts the
      recordings, folders and files renamed, Explorer lists each day's meetings in the order they happened, every file of
      a recording carries the same new name, and `diagnostics.log` has one `renamed older recordings:` line with counts and
      no meeting name. Press again: `Nothing to rename`. Inside OneDrive, the renamed files sync under their new names.
- [ ] **H9. Companion Studio.** Open a companion, edit the XML, preview it on the desktop. Then the behaviour timeline:
      drag animations into a chain and press **Run**. This button has no automated coverage at all.
- [ ] **H10. Blinking LED.** Toggle it, confirm the Scroll Lock light blinks and the companion comments.
      On the maintainer's machine, agents must set `DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1` before
      running `tests/Test-ModuleSelfTests.ps1`, `tests/run-gate.ps1`, or a direct `--module-selftest=blinkingled`.
      `Invoke-IsolatedGate.ps1` sets this variable itself. When unset, the module self-test presses Scroll Lock. With the setting
      enabled it prints a `SKIPPED:` line for each omitted check. Its CI job
      leaves the setting unset and exercises the SendInput call. The guards mutation harness suppresses input by
      default. Only the workstation owner, present at the keyboard, should leave the setting unset and pass
      `--allow-real-input` for the two real-keypress cases. Use the manual toggle above to verify the physical light.
- [ ] **H11. AgentFlow — a real blocked agent.** Published in the catalog since 2026-09-17, so a defect here
      reaches every user who opens the Modules pane. Leave a coding agent sitting on a permission prompt
      **in `default` mode** for longer than the threshold, and confirm the companion says so, naming the app in
      front (for example "Claude Code in VS Code: ..."), the tool and the project folder; the tray's AgentFlow
      row should read "1 agent waiting for you (Claude Code in VS Code)". Then answer the prompt and confirm it
      does **not** repeat itself on the next poll. With auto-approve ON, do the same in the Claude desktop
      app: the bubble must read "Claude desktop has been waiting ... AgentFlow cannot answer prompts there, so
      this one is yours.", and nothing may be pressed in VS Code for it.
- [ ] **H12. AgentFlow — auto mode stands down.** Same again with the agent in `auto` mode. It must say
      nothing at all, and the diagnostic log should show it standing down rather than firing. Auto mode
      prompts on roughly 0.04% of calls and the rules predict them at about 0.4% precision there, so a
      module that fired anyway would be wrong ~250 times for every time it was right.
- [ ] **H13. AgentFlow — the first notice after launch is not swallowed.** Start the app with an agent
      ALREADY blocked. The bubble must still appear. This is a real defect that shipped into a dev build
      and was invisible to every automated check: the module's first poll runs inside `Init`, before a
      companion is on screen, and `SayAll` drops a line with no speaker **silently** while the log claimed
      success. Watch for the bubble, not the log line.
- [ ] **H14. AgentFlow — nothing sensitive on screen or in the log.** The bubble must name a tool
      (`Bash`) and ONE path segment (`my-project`), never a command and never a full path. Then open
      `diagnostics.log` and confirm the same. This reads the most sensitive files the application touches,
      and a bubble is visible to anyone standing behind you.
- [ ] **H15. AgentFlow — the pane's reveal button and its log note.** In the AgentFlow pane's "Recently
      auto-approved" section, the note names the diagnostics.log path for THIS install (installed:
      `%LOCALAPPDATA%\DesktopAICompanion\diagnostics.log`; portable: `data\diagnostics.log` beside the exe),
      and "Show this module's data folder" opens Explorer on `modules\agentflow` with `settings.json`
      selected and the status line reads "✓ shown in Explorer". Before the first Apply it must say
      "Nothing is saved in this module's folder yet" rather than open anything. The old button asked for
      the log itself and was refused on every machine from 2026-09-29 until 2026-09-30 (N-host-03); no
      automated check presses a real reveal, which is why this walk step exists.
- [ ] **H15b. AgentFlow 1.6.0 — pause & resume at the session limit.** No automated check types into a real
      panel: the self-test drives a fake one, and an agent session is not allowed to type into another, so this
      row is the only proof the panel takes the message. With VS Code enabled for AgentFlow and AgentFlow in
      Notify or auto-approve: (1) tick **Send a pause & resume command...** and Apply; the **Last reading** line
      fills within a minute ("Session: ..." or "no figure yet"). (2) Start a THROWAWAY Claude Code session in a VS Code
      panel and give it a long task (once mid-turn, once with subagents working while its own box is idle; the
      log marks the second "(subagents)"). While it works, press **Pause working sessions now**: the panel shows the
      "[AgentFlow] ..." message queued or sent, its chat box is empty afterwards, the agent stops at a safe
      point and writes a resume note, and the button answers "Asked 1 working session(s); 1 took the message
      (xxxxxxxx accepted)". (3) Type something into that panel's box without sending it and press the button
      again: it must answer "draft" for that panel and your text must be untouched. (4) With a permission prompt
      up in the panel, press it again: "prompt", and nothing typed. (5) When the real session limit passes the
      percentage (the panel's banner reads "You've used N% of your session limit"), working panels get the full
      message once, with the reset time and a CronCreate resume five minutes after it; the companion says so
      once; and after the reset the scheduled resume runs. **Step 2 seen working by the owner on 2026-10-16 with
      AgentFlow 1.6.1**: "Asked 2 working session(s); 2 took the message (aaba8485 (subagents) accepted, 79a4ca14
      accepted)", one panel delegating to three subagents and one mid-turn, both receiving the full message with
      the reset time. Steps 3-5 are still open.
- [ ] **H15c. AgentFlow 1.7.0 — the Status card.** Open AgentFlow's options: the **Status** card spans the top,
      above "Recently auto-approved". With VS Code enabled and a Claude Code panel open, **Connection to VS Code**
      is green and starts "✓ Connected"; close every agent panel and reopen the options after 30 s: it turns red
      ("✗ Port ... answers, but no agent panel could be read"); quit VS Code: red, "stopped answering". **Agent
      sessions** counts the sessions by app and the waiting ones; **VS Code panels** matches what is open (a panel
      running subagents counts under "with subagents working"); **Session limit** shows the figure once the panel
      has one and says whether pause & resume is on; in Off mode every row says it is not checked. The tray's
      AgentFlow submenu (1.8.0) ends with "Session limit: N % · resets HH:mm" matching that row, and reads "not read
      (AgentFlow is off)" after picking Off. Clicking that row (1.9.0) with a throwaway session working sends it the
      pause request, the companion says "Asked 1 working session to pause; 1 took the message.", and the log has
      "pause requested from the tray".
- [ ] **H15d. AgentFlow 1.9.1 — a run of edits to one file is pressed through (BUG-017).** With auto-approve on,
      let a Claude Code session in VS Code make four or more edits to ONE file that each ask (a subagent editing
      one script in parallel is how it arose). Every card is pressed: the log has one `auto-approve clicked for an
      edit` line per edit and no `standing down` line. Nowhere in the log does `a prompt is waiting on screen`
      follow a `refused: the approve-once row is disabled` line on the same second. Before 1.9.1 the fourth edit
      stood auto-approve down. `docs/agentflow/agentflow_card_queue_check.py` runs the same against a copy of the
      card in a headless browser; this row is the real panel.
- [ ] **H15e. AgentFlow 1.10.0 — Claude-only pauses, and Codex usage read only.** (1) With a Codex panel open and
      working beside a throwaway Claude Code session that is also working, press **Pause working sessions now**: the
      answer lists only the Claude Code panel's id, and nothing appears in the Codex panel's box. (2) On this box, with a
      Codex session active in VS Code, the Status card's **Codex usage** row reads "1 session in Codex in VS Code on
      Business: no usage window reported. Read only: ..." within a scan. (3) On the other workstation, with the personal
      Pro account: run a Codex desktop session for a turn or two; the row reads "... in Codex desktop on Pro: weekly N %
      · resets <date> <time>", and N matches the usage the ChatGPT app shows for the week. (4) If any account ever shows
      "session N %" there, BACKLOG N-agentflow-codex-pause-01 has what it was waiting for.
- [ ] **H15f. AgentFlow 1.11.0 — every panel in one sweep, and the check interval.** (1) With auto-approve on and two
      Claude Code panels in VS Code each working on something that asks (two sessions, each told to run a command
      your rules do not allow), both cards are pressed on the SAME sweep: the log has two `auto-approve clicked` lines
      with the same second on them. Before 1.11.0 the second panel waited for the next tick. (2) Set **Check the agent
      panels in VS Code every this many seconds** to 2 and press Apply: with one session asking again and again, the
      presses in the log come about two seconds apart instead of ten, with no restart. Set it back to 10. (3) If a
      card is ever left on screen after five presses (`standing down: pressed the same prompt 5 times`), a card in
      another panel is still pressed on the following sweeps: before 1.11.0 the two reset each other (BUG-018).
      `docs/agentflow/agentflow_card_queue_check.py` runs all three against copies of the card in a headless browser;
      this row is the real panels.
- [ ] **H15g. AgentFlow 1.12.0 — a Codex panel's queue, and two Codex cards at once, in one sweep.** In VS Code, with
      auto-approve on, the check interval at its default 10, and a Codex session at an approval mode that asks (not
      "never"): (1) ask it for something that runs several commands your rules do not allow, one after another. The
      `auto-approve clicked for a Codex command` lines come in bursts a second or two long, several to a burst, rather
      than one every ten seconds. Before 1.12.0 each waited for the next sweep. (2) Run
      `python docs/agentflow/agentflow_codex_card_count.py --watch 300` beside it: whenever it prints two cards in one
      panel (`doc1* [aaaa:2/2v, bbbb:2/2v]`), both are gone within one interval. Before 1.12.0 the second stood until
      the first slot happened to be empty (74 s, and once about three minutes, on 2026-10-21). (3) No Codex command was denied: the session's own
      transcript shows each one ran. `docs/agentflow/agentflow_card_queue_check.py --only cqueue,cstack` runs (1) and
      (2) against a copy of the card in a headless browser; this row is the real panel.
- [ ] **H16. AI Brain stands down while Remembrance works.** Needs AI Brain 1.2.0 on the local slot and a Remembrance
      that publishes `remembrance.busy` (2.0.0 or later). Stop a recording so Remembrance transcribes, and while it
      does: the AI Brain pane's Status row reads `Standing down while Remembrance is transcribing.`; the Ask hotkey makes
      the companion say `Remembrance is using the model right now. Ask me again when it's done.` and nothing else, and
      `diagnostics.log` shows `ask declined: remembrance stand-down (transcribing)`; unprompted remarks come from
      Fortunes, with no line from AI Brain; `Show me 5 examples` answers `⚠ Remembrance is using the local model right
      now. Try again when it finishes.`; and `ollama ps` shows nothing loaded or evicted by AI Brain while Remembrance's
      model is in use. When the transcription and its summary end, the next Ask is answered (one cold start). Untick
      `Stand down while Remembrance is transcribing or summarizing` and the Ask is answered mid-transcription.
- [ ] **H17. AI Brain on a coding-agent CLI.** Needs AI Brain 1.3.0 and Claude Code or Codex installed and signed in.
      Use a synthetic screen for every ask (a window made for the test), never your own desktop. Choose `Claude Code
      CLI` under `Brain runs on`: at once, before Apply, the Local provider, Local server (Ollama only) and Cloud provider
      cards grey whole, their buttons too (none can be pressed), each with `Not used while “Brain runs on” is Claude Code
      CLI.` under its title; `Stand down while a fullscreen app is running` greys with Local provider since AI Brain
      1.4.0, as a CLI never reads it. In the Coding-agent CLI card (AI Brain 1.5.0) `Claude Code signed in as`, `Claude
      Code model` (`Haiku`, `Sonnet`, `Opus` or `Claude Code's default`, the plain names), `Claude Code effort` (`Low`,
      `Medium` or `High`) and `Goes through Claude Code` are live, and `Codex signed in as`, `Codex model`, `Codex
      effort` and `Goes through Codex` are greyed. `Goes through Claude Code` ends `Your own Claude Code hooks, CLAUDE.md
      and connectors are left out; your organisation's managed settings still apply.` (AI Brain 1.5.1) and `Goes
      through Codex` does not. Apply: the greyed values are kept (reopen the pane), the Status card
      reads `On.  |  runs on: Claude Code CLI <version>, <alias> at <effort> effort  |  vision: ...`, with the alias
      (`haiku`, `sonnet` or `opus`, or `Claude Code's default model`) and the effort the two rows show, and the
      Coding-agent CLI card names the CLI, its version and `<alias> at <effort> effort`, the account it is signed into,
      and `Not validated yet. Press Validate.` Choose `Sonnet` and `Medium` and, before Apply, press **Validate**: `✓
      Claude Code <version> answered in N s on <id> at medium effort.`, where `<id>` is the model that answered (a Sonnet
      model; another family would add `(asked for sonnet)`), and the card's Status row then shows `✓ Claude Code:
      answered at <time>, in N s, on <id> at medium effort`, while the CLI row and the Status card still name the saved
      choice and say nothing of that answer: what last answered is a remark's, an audition's or nothing yet, never a
      Validate's. Apply and press the Ask hotkey: one answer in the companion's voice, the CLI row reads `Claude Code
      <version>, sonnet at medium effort; last answered on <id> at medium effort`, the Status card (after a pane
      rebuild) ends `last remark HH:MM (N s, on <id>)`, the model of that same remark, while its runs-on part names the
      choice alone (an audition sample is a real call and no remark: the CLI row names it, the Status card does not), and
      `diagnostics.log` shows `cli: claude remark ok` (`remark-vision` with Use vision on) carrying `effort=medium
      asked=sonnet model=<id>`, with no account in any line. Now choose `Codex CLI` and do not apply it: `Goes through
      Codex` (live now, with Claude Code's rows greyed) says every remark goes to OpenAI, and `Codex signed in as` reads
      `Not checked yet. Choose Codex CLI under "Brain runs on", then press Validate.` unless Codex was read before (with
      Claude Code on screen too); press **Validate**: that row then names the Codex sign-in (or, with Codex not
      installed, says so), and the card's Status row shows `✓ Codex: answered at ...`, the most recent Validate of
      either CLI, never an older Claude Code tick under it. Apply Codex with another model or effort than the one
      Validate tested: the Codex tick goes from the Status row (a choice validated and applied as it was keeps it).
      Apply Codex: on `Automatic` the CLI row and the Status card read `automatic pick (<slug>) at <effort> effort`, and
      a model chosen from the list, shown by its catalog name alone, is the one the row and Validate name. An effort the chosen model's own catalog entry does not list is refused by
      Validate before anything starts: `✗ Codex was not started: the model <slug> takes <efforts> effort in Codex's
      own catalog, not <effort>. Choose again in the CLI card and press Apply.` With Use vision on and a Codex model
      applied whose catalog says it takes no images (the CLI row says `(it takes no images, so with Use vision on its
      remarks read the screen as text)`), `Goes through Codex` says the screen's text goes instead of a screenshot.
      `Show me 5 examples` names the CLI and the choice on screen in its header (`· <CLI>, <model> at <effort> effort
      · made-up scenes · 5 calls`). While Remembrance transcribes, the Ask is still answered (nothing stands down on a
      CLI). Afterwards neither `~/.claude/projects` nor
      `~/.codex/sessions` holds a new session file from the companion, and AgentFlow announced nothing. Choose `Local model`:
      the Coding-agent CLI and Cloud provider cards grey with `Not used while “Brain runs on” is Local model.`, and the
      Local provider card's own `Test connection` answers for the local model. Apply: the companion is back on its local
      slot, the greyed CLI row reads `No CLI in use. Choose Claude Code CLI or Codex CLI ...`, the Status card's last
      remark still names the CLI model a CLI remark ran on, and `Cloud provider` brings the cloud provider back as it was, its card live again. In What it sees, the OCR
      engine field reads `(optional)` while blank; its browse button opens an Open dialog on .exe files, a pick shows
      as `tesseract.exe` with its folder under it, `Test OCR` answers for it before Apply, and Apply keeps it.
- [ ] **H18. Remembrance's summary on a coding-agent CLI.** Needs Remembrance 2.1.0, Whisper set up, `Also write an AI
      summary next to the transcript` on, and Claude Code or Codex installed and signed in. Record only scripted,
      synthetic speech, never a real meeting. Choose `Claude Code CLI` under `Summary runs on`: the `Local Ollama` and
      `Set up and check Ollama` cards grey whole, buttons included, each with `Not used while “Summary runs on” is Claude
      Code CLI.` under its title, and the Coding-agent CLI card comes live, its `Claude Code signed in as`, `Claude Code
      model` (`Haiku`, `Sonnet`, `Opus` or `Claude Code's default`), `Claude Code effort` and `Goes through Claude Code`
      rows live and its Codex rows greyed (Remembrance 2.3.0); `Goes through Claude Code` ends with AI Brain's sentence
      about your own hooks, CLAUDE.md and connectors (Remembrance 2.3.1). Apply: the Status card's line says `summary: on Claude
      Code CLI, <alias> at <effort> effort` with the choice the two rows show, and the Coding-agent CLI card names the
      CLI, its version and `<alias> at <effort> effort`, the account, and `Not validated yet. Press Validate.`
      **Validate** answers `✓ Claude Code <version> answered in N s on <id> at <effort> effort.`, naming the model that
      answered, and with a row changed and not applied it tests the changed choice; the card's Status row then shows `✓
      Claude Code: answered at <time>, in N s, on <id> at <effort> effort`, and the CLI row and the Status line say
      nothing of it (what last answered is a summary's, never a Validate's). Choose `Codex CLI` without applying it:
      `Goes through Codex` says the transcript's text goes to OpenAI, `Codex signed in as` reads `Not checked yet. Choose
      Codex CLI under "Summary runs on", then press Validate.`, and a Validate on it fills that row and takes the Status
      row (`✓ Codex: answered at ...`); an Apply of another model or effort for the CLI a Validate tested drops its
      tick. `Get Ollama (opens the site)`, `Download that model`, `Refresh
      local models` and the Ollama `Validate` cannot be pressed. Record a short synthetic meeting and stop: the
      transcript appears, then the `.summary.md` beside it (Remembrance 2.9.0; `.summary.txt` before), its header reading `Model: Claude Code CLI, <id> at
      <effort> effort (the transcript was sent to Anthropic to be
      summarized; the recording and its transcription stayed on this machine)`, with the model that answered and the
      saved effort, and the Status line's summary part then ends `, last answered on <id>`. Once whisper has
      finished, AI Brain on its local slot is not standing down while the CLI summarizes. `Summarize a transcript…`
      under `Try it on a file` does the same for an existing transcript, on the choice on screen; with a model or effort
      on screen that is not the saved one, the Status line's summary part then ends `, last answered on <id> (that
      call asked for <alias> at <effort> effort)`, each parenthesis closed once. Repeat with `Codex CLI`, whose CLI row
      and Status line read `automatic pick (<slug>) at <effort> effort` on `Automatic`, or name the model chosen from its
      list. Choose
      `Local model` and the next summary is local again, its header saying nothing left the machine.

## I. Update check (2 min)

- [ ] **I1. Launch the app when a newer version exists.** Within a minute or so the footer offers it.
- [ ] **I2. Open Preferences.** The check refreshes on open, which is the only way a long-running instance
      notices at all.
- [ ] **I3. Turn the check off.** No network call, footer shows the plain version.

## L. Diagnostic log (3 min)

The log is on by default, so L1 needs nothing switched on first. Installed copies write to
`%LOCALAPPDATA%\DesktopAICompanion\`; a portable copy writes to `data\` beside the executable.

- [ ] **L1. A launch leaves a record.** `diagnostics.log` exists and its first line names the product and
      version. A `tray icon set: noThrow=... shellHasIt=...` line is present whether or not the icon appeared,
      which is the whole reason this exists. `shellHasIt` is the shell's own answer (`True`, `False`, or
      `unknown` when it cannot be asked); `noThrow=True` means only that setting the icon did not throw.
- [ ] **L2. Animation is absent.** No per-frame movement lines, with the companion walking around. Tick
      Animation in Preferences and they start appearing without a restart.
- [ ] **L3. The previous run survives a restart.** Restart the app; the launch you just inspected is now in
      `diagnostics.1.log`. This is the case that matters: the natural reaction to a fault is a restart.
- [ ] **L4. Untick one module.** That module's lines stop; the others keep going.
- [ ] **L5. Untick the master switch.** The file stops growing. Tick it back on and it resumes.
- [ ] **L6. Set the cap to its minimum and let it fill.** Rotation happens at the cap rather than the file
      growing without bound, and the keep count is respected rather than leaving older files behind.

## J. Housekeeping (2 min)

- [ ] **J1. `%TEMP%` is not filling up.** Run this after a session and expect a small number, not hundreds:
      ```powershell
      Get-ChildItem $env:TEMP -Filter 'dp-*' | Measure-Object -Sum Length |
        Select-Object Count, @{n='MB';e={[math]::Round($_.Sum/1MB,1)}}
      ```
      > **Do not put `-Directory` back on that line.** It was there originally, and it counted only
      > directories while the actual leak was *files*: the pin-probe self-test left three per run and had
      > accumulated 354 of them, 132 MB, while this row kept reporting a clean result. Count both, and
      > report the size, because the count alone hid it too.
- [ ] **J2. After an ABI change only.** The installed `DesktopAICompanion.Contracts.dll` FileVersion matches the new
      product version. Windows Installer skips refreshing a file whose version did not change, so an ABI
      change shipped without a `ProductVersion.props` bump installs a stale DLL and every module fails to
      resolve the new types.
- [ ] **J3. Uninstall cleanly, if you are testing the installer.** Then reinstall and confirm your data
      survived.

---

## Regression watchlist

Every one of these shipped. Each is one glance, and each is the reason a row above exists.

| # | Signature | Row |
|---|---|---|
| 1 | companion animates a walk but does not move, worse at small sizes | B1, B2 |
| 2 | companion follows the cursor after you release a drag | B7 |
| 3 | companion hanging under a window can never let go | B8 |
| 4 | companion hovers above the taskbar, or a black blob in a sprite corner | A2 |
| 5 | rest animation flashes past in under a second | B9 |
| 6 | companion grabs a wall and hangs motionless instead of climbing | B4 |
| 7 | companion stops walking short of the screen edge | B10 |
| 8 | pinned companion spawns on the wrong monitor | C2 |
| 9 | anything visible over a fullscreen game, especially the UFO | D1, D2, D3 |
| 10 | every companion speaks the same app message at once | E3 |
| 11 | app never notices a new version across restarts | I1, I2 |
| 12 | "you already have every available companion" when a companion was corrected | G4 |
| 13 | hundreds of `dp-*` directories in `%TEMP%` | J1 |
| 14 | the default companion keeps its old version after an Update and the restart the pane asked for | G6 |

## Walk log — record a completed pass HERE

**This file had nowhere to say it had been walked, and that is why a completed walk was tracked as
outstanding for a week.** 77 checkboxes, none of them ever ticked, and ticking them would mean
committing a modified tracked file on every pass. So a walk left no trace, `BACKLOG.md` kept an item
saying the walk had never happened, and two backlog restructurings carried that item forward
verbatim. The maintainer had done it; nothing recorded it.

One row per pass. The BUILD matters as much as the date: a walk is evidence about the build it was
walked on, and a later change to the code a section covers retires it for that section.

| date | build | sections | by | notes |
|---|---|---|---|---|
| (undated) | at or before 1.1.4 | A-E | maintainer | Reported 2026-09-18, after the fact. No date or exact build recorded, because nothing in the repo or the diagnostic log could supply one -- the log keeps two runs and both had been consumed. Recorded as evidence anyway: an undated pass is worth more than a missing one. |
| 2026-09-18 | 1.1.5 | K (5 of 6 rows) | agent | Upgrade 1.1.4 to 1.1.5: `msiexec` exit 0, exactly one entry in Programs and Features, settings and companion mix surviving, tray icon `shellHasIt=True`, modules from the earlier install still loading at older versions. |
| 2026-09-18 | 1.1.5 | K (the last row), H, I | maintainer | Tray icon reported correct, which closes K. Corroborated by `tray icon set: noThrow=True icon=True visible=True shellHasIt=True` at that launch -- the SHELL's verdict, which is the half that was missing when BUG-001 hid behind a line reading `success=True`. |
| 2026-09-18 | 1.1.5 | H, I (update path) | maintainer | Fortunes and AI Brain both NOTIFIED and updated correctly from the republished catalog. Log: `updated module 'fortunes'`, then `aibrain 1.1.5` and `fortunes 1.0.2` on the next launch -- the staged swap, which is how an in-place module update has to work while the old DLL is loaded and locked. Both now current with the catalog. |
| 2026-11-02 | 1.8.0 (master be306a6; installed build from 99c0a78, no host code changed between them) | A1, A2, A4, A5, B1, E2 by automation; the rest NOT walked | agent, then the maintainer's decision | Automated, no input: 4 companion windows, each fully drawn (10 to 16 sampled colours, feet on the taskbar's top edge); the tray icon in the visible notification area labelled `Desktop AI Companion`; one walking companion moved 379 px in 60 s; remarks every 11 to 15 min and `speech deferred: this companion is stood down for a fullscreen window` at 08:16. Release soaks PASS (resource soak SettledGrowth cycles 40-80: GDI 0, USER 1, handles -6; fullscreen stand-down probe PASS; module-window soak PASS). NOT walked: B2-B10, C (the Remote Desktop session had one screen), D beyond the probe, E1, E3, E4. **The maintainer decided on 2026-11-02 to release without walking them and to watch for these over the following days**, so this row is not evidence for those sections. |

**What retires a row.** If a section's code changes after the walk, that section is no longer covered
by it. As of 1.1.5 that applies to **D** (the fullscreen stand-down became one shared scan per cycle
with per-monitor caching), **E** (the poke sass now goes through the speech responder chain) and
**G** (the Companions pane hashes once, off the UI thread). A pass recorded against 1.1.4 or earlier
does not speak to those three.

That is a statement about coverage, not a request to walk A-E again. D is the one with automated
cover: `tests/fullscreen-standdown-probe/` drives relocate, hide and restore in the real app on two
monitors and was run against this build. E and G are the two where a human glance is still the only
evidence -- one poke past the fifth, and one press of "Check for companions and updates".

## Reporting

For each failure, the useful report is three lines: what you did, what you expected, what happened. A
screenshot beats a description for anything visual. If a companion is involved, name it and give its size
percentage, because several of these bugs only appear away from 100%.

If a section could not be tested (no second monitor, no game installed, AI Brain not configured), say so
explicitly. A skipped row reported as skipped is useful. A skipped row reported as passed is worse than not
running the test at all.
