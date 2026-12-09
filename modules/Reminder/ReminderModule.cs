using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using DesktopAICompanion.Modules;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.ModuleKit.Testing;

namespace DesktopAICompanion.ReminderModule
{
    /// <summary>
    /// The pet reads one or more calendar feeds and announces each event a few minutes before it starts. Up to
    /// <see cref="MaxSlots"/> feeds are configured independently (slots 1-4 each a Local file, a Calendar URL / ICS,
    /// or the running desktop Outlook; slot 5, since 1.3.0, the meetings the user hosts in Zoom,
    /// ReminderModule.Zoom.cs), and each carries its OWN name and speech style, so a Home event and a Work event
    /// can look different in the bubble. A single UI-thread WinForms timer polls the aggregated feed, fires any
    /// due reminders through <see cref="IHost.SayAll"/> in that feed's style, and remembers which fired so a
    /// restart never re-nags. Since 1.1.0 it also ASKS, on the host's card by the tray clock: whether to join a meeting
    /// that has just started, and Done or Snooze for a personal reminder (ReminderModule.Questions.cs).
    /// </summary>
    public sealed partial class ReminderModule : IModule
    {
        internal const string Id = "reminder";
        private const int DefaultLeadMinutes = 5;
        private const int TickMilliseconds = 20 * 1000;
        private const int MaxSlots = 5;

        // Per-slot feed types. "Off" is a real choice so a slot can be parked without deleting its settings.
        private const string SourceOff = "Off";
        private const string SourceLocalFile = "Local file";
        private const string SourceCalendarUrl = "Calendar URL (ICS)";
        private const string SourceOutlook = "Local Outlook";
        // Slot 5's only feed besides Off since 1.3.0, and no other slot's (ReminderModule.Zoom.cs).
        private const string SourceZoom = "Zoom";

        private static readonly string[] LegacyStyleKeys =
        {
            SpeechStyleSettings.FontKey, SpeechStyleSettings.SizeKey, SpeechStyleSettings.BoldKey,
            SpeechStyleSettings.ItalicKey, SpeechStyleSettings.UnderlineKey, SpeechStyleSettings.ColorKey,
        };

        private IHost _host;
        private IModuleSettings _settings;
        // Pets seen this run, OLDEST FIRST -- the order is load-bearing, see ResolveSpeaker. There is no
        // CompanionRemoved event, so IHost.IsCompanionAlive is the only honest liveness answer; asking it
        // lazily at speak time was not enough on its own, because the dead entries were walked past and left
        // behind, so the list was bounded by spawns-per-session rather than by the pets on screen. PruneDeadPets
        // sweeps it, and both the places that touch the list go through it.
        private readonly List<ICompanion> _seenPets = new List<ICompanion>();
        private Action<ICompanion> _petSpawned;
        // Label -> pet type id for the per-calendar speaker dropdown, rebuilt whenever the pane loads.
        private Dictionary<string, string> _speakerLabelToType =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private Dictionary<string, string> _speakerTypeToLabel =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly SettingField[] _speakerFields = new SettingField[MaxSlots + 1];
        private ICalendarSource _source;
        private System.Windows.Forms.Timer _timer;
        private EventHandler _tickHandler;
        private readonly HashSet<string> _fired = new HashSet<string>(StringComparer.Ordinal);
        private CalendarSnapshot _lastSnapshot;

        public ModuleInfo Info { get; } = new ModuleInfo
        {
            Id = Id,
            Name = "Reminder",
            Version = "1.3.4",  // 1.3.4: Nothing changes in what Reminder does: this version only republishes it from
                                //        source whose code comments were corrected (the backlog marathon of 2026-12-01).
                                // 1.3.3: A calendar feed whose JSON has no usable events array (missing, null, or a
                                //        single object) is now a failed read, so the last good calendar stays and
                                //        reminders already shown are not announced again; an explicit empty array is
                                //        still an empty calendar (F-A1). Each speech style field set gets its own copy
                                //        of the font and colour menus (F-A19, in the shared ModuleKit) (the backlog
                                //        marathon of 2026-12-01).
                                // 1.3.2: the tray's Join never offers a meeting you declined while "Skip meetings
                                //        I've declined" is on (N-bd-w6-reminder-1-01). A hush hold is logged once
                                //        with its cause and once when it ends, and the switch reads "Stay quiet while
                                //        presenting or while an app is fullscreen" (N-audit-1106-294).
                                // 1.3.1: burn-down wave 2 (lane w2-reminder-1). The Outlook and Zoom feeds keep a meeting
                                //        until it ENDS, as the .ics feed already did, so meeting.current, the Join entry
                                //        and Remembrance's record offer no longer go blank two minutes into it; an
                                //        all-day event is never meeting.current (N-audit-1106-042). A Zoom slot mark a
                                //        day past its start is pruned even while the slot errors, so a signed-out or
                                //        warning Zoom slot no longer grows the fired set for good (N-audit-1106-043).
                                //        'at 09:00' rolled to tomorrow across a DST change fires at 09:00, not an
                                //        hour off (N-audit-1106-293). Burn-down wave 6 (lane w6-reminder-1): the
                                //        refresh interval and the stall deadline are measured on a monotonic clock,
                                //        so a system clock set back no longer stops every feed refreshing, or hides a
                                //        hung one, for the size of the jump (N-audit-1106-291). Two leads of one
                                //        meeting due in the same tick are one announcement, one chime and one
                                //        reaction, both leads spent (N-audit-1106-297). An all-day event gets no lead
                                //        reminder (it chimed at 23:55 the night before; N-audit-1106-295) and is not
                                //        offered by the tray's Join (N-bd-w2-reminder-1-02). The self-test's questions
                                //        double refuses a seventh ask in a minute, as the host does, and the module
                                //        is held to it (N-audit-1106-296; no behaviour change). "Skip meetings I've
                                //        declined" says "(Outlook and local file)": a local file's "status" was
                                //        always read and skipped too (N-bd-w2-reminder-1-01). Burn-down wave 8 (lane
                                //        w8-reminder-1), comments only: the Permissions note no longer lists the flags
                                //        the host enforces, a list that had gone stale (N-bd-w4-docs-1-01). The
                                //        module folder ships the licence texts of Ical.Net and NodaTime, with
                                //        NodaTime's NOTICE file, beside their DLLs (N-audit-1106-017).
                                // 1.3.0: Calendar 5 becomes the Zoom slot (the owner, 2026-11-03): the meetings the user
                                //        HOSTS in Zoom, read from Zoom's REST API after a browser sign-in to a Zoom
                                //        app the user creates (OAuth with PKCE, a loopback redirect, no secret; the
                                //        refresh token sealed with DPAPI in this module's folder). A meeting that is
                                //        also an Outlook or .ics invite is announced once, from the calendar, and a
                                //        fired mark counts for both copies. A Calendar 5 configured before 1.3.0 moves
                                //        to the first free slot, or is parked with a note when all four are in use.
                                //        No host change: MinHostVersion stays 1.6.0. MINOR: a new feed. ZOOM.md says
                                //        how to make the app.
                                // 1.2.1: comments only: QUNS_QUIET_TIME is Windows' quiet period, not Do Not Disturb
                                //        (N-tray-questions-03); republished so the published payload matches its
                                //        source.
                                // 1.2.0: Join & record (the owner's request of 2026-10-16). While Remembrance says it
                                //        can start a recording (the shared context's "remembrance.recorder", see
                                //        shared/MeetingApps/RecordingHandshake.cs), the join card offers a third button,
                                //        Join & record: it asks Remembrance for a recording of that meeting, then opens
                                //        the link. Join & record comes first on the next card when it was picked last
                                //        time (the owner's "remember my last choice"); Dismiss stays the no-answer choice.
                                //        No host change; MinHostVersion stays 1.6.0. MINOR: something new to do.
                                // 1.1.0: questions by the clock, on host 1.6.0's ITrayQuestions card (lane
                                //        feature/meeting-end; the owner's decisions of 2026-10-15). A meeting with a
                                //        join link asks Join / Dismiss when it starts, until three minutes past,
                                //        and the question withdraws itself once Teams or Zoom is using the
                                //        microphone (the user has joined); "Ask me to join when a meeting starts"
                                //        in Timing, on by default. A personal reminder chimes as before and then
                                //        asks Done / Snooze 10 min (and Snooze 1 hour for a one-off) instead of
                                //        speaking: a one-off nobody answers is snoozed ten minutes once and then
                                //        marked missed, a recurring one is dismissed, and a snooze survives a
                                //        restart. Neither question needs a companion on screen; quiet hours hold
                                //        both. The lead-time line drops "Join link is in the tray." MINOR: a new
                                //        thing the user can do. MinHostVersion 1.6.0 and MicrophoneUsage, below.
                                // 1.0.8: the Status card ("Feed status" and "Check now") is pinned first at
                                //        full width, as AI Brain's, Remembrance's and Fortunes' are. It was the
                                //        last card and the masonry panel dropped it into whichever column was
                                //        shortest. FullWidth and PinTop are host 1.1.6, so MinHostVersion is
                                //        1.1.6.
                                // 1.0.7: the 2026-09-29 audit's eleven Reminder findings. A refresh that
                                //        never returns no longer freezes its slot (deadline, one retry,
                                //        a cap on parked attempts); an .ics download is bounded in time
                                //        and size; a reminder due while no companion is on screen is held
                                //        rather than spent; an Apply keeps the slots whose type it did not
                                //        change; the fired set is pruned per slot; "Check now" re-reads
                                //        the feeds; a custom chime is read off the UI thread; a feed error
                                //        is logged on change, not per tick; Teams' short join links match.
                                //        Round 2 (R-043): a slot's cached and last-good events belong to the
                                //        URL or file that produced them, so an edit to a target that fails
                                //        shows the loading state and then that target's error, never the
                                //        previous calendar's events.
                                //        "Test this reminder" and the Agenda tray click say so when no
                                //        companion is on screen instead of reporting a send nobody saw.
                                //        Lane fix/deadcode, same version: one HH:mm parser (QuietHours') serves
                                //        quiet hours, the briefing time and typed reminders; the chime size cap
                                //        is one constant; one slot lookup serves the four per-slot settings; the
                                //        ICS parser has a self-check; the path-less Chime.Play and QuietHours'
                                //        unused instance API are gone (F187, F190, F195, F198, F202, F203).
                                //        Phase 8 burn-down (lane burn/reminder), same version: a failed
                                //        settings write is logged once, retried on the next tick and reported
                                //        on the status line that caused it; a URL or file edit is fetched at
                                //        once while the old target's attempt is parked; a parked attempt a newer
                                //        landing superseded no longer drives the stall report; the chime guard
                                //        is keyed on the file; a refused chime file is logged once and "Test
                                //        this reminder" says the built-in chime played, and it still chimes with
                                //        no companion on screen; Webex matches join shapes only and the
                                //        teams.live.com form is asserted; the .ics deadline names its phase
                                //        (RA-169, RA-170, RA-171, RA-172, RA-175, RA-176, RA-177, RA-178,
                                //        RA-179, R-044, R-045, R-047, R-049, R-050, N-deadcode-02). The Join
                                //        link disposes the Process it starts (RA-123, the Reminder site).
                                // 1.0.6: "Make the companion react" reached 35 of 54 companions, and
                                //        reactOn defaults to true, so 19 users had a feature switched
                                //        on that did nothing. The eSheep-era names it used are absent
                                //        from the converted shimeji. Historical four kept FIRST and in
                                //        order, so nothing that worked changes; now 43/54.
                                 // 1.0.5: ReminderScheduler.DueNow deleted. No callers, and it tested the fired
                                 //        set with a bare event id while DueNowMulti records "<id>@<lead>" --
                                 //        so reviving it on the strength of its signature would have produced a
                                 //        scheduler that re-fired every event on every tick.
                                 // 1.0.4: the local JSON feed is read off the UI thread, and a failed refresh
                                 //        keeps the last good feed instead of blanking it.
                                 // 1.0.3: a restart no longer re-nags. The fired-event set was pruned
                                 //        against the feed BEFORE any check on snap.Error, and an empty feed
                                 //        is routine: CachingCalendarSource returns no events with
                                 //        "Loading the calendar" on its first call, and Init calls CheckDue
                                 //        directly. So the set was wiped and written to disk on every launch,
                                 //        and a meeting still inside its lead window announced a second time
                                 //        with chime, animation and bubble. The module header has always
                                 //        promised the opposite.
                                 // 1.0.1: republished so the bundled ModuleKit.dll no longer carries the
                                 //        maintainer's absolute build path (Contracts + ModuleKit moved to
                                 //        DebugType=embedded). NO functional change here; the bump exists
                                 //        because the catalog offers an update by VERSION, so without it the
                                 //        cleaned payload would only ever reach new installs.
                                 // 1.0.0: rebased with the host for the Desktop AI Companion rename. Not a
                                 //        rollback -- the previous line below is the higher number, and
                                 //        every module restarts its numbering here alongside the app.
                                 // 1.8.1: payload refresh only -- the bundled ModuleKit gained the fullscreen
                                 //        test double (host 1.9.9).
                                 // 1.8.0: NEW: a per-calendar "Reminder companion" -- pick WHICH pet announces each
                                 //        calendar, offered only from the pets actually on screen. Needed no ABI
                                 //        change: IHost.Say(pet, ...) and IsCompanionAlive have existed since 1.5.0.
                                 //        When the chosen pet is not out, the reminder still speaks through the
                                 //        app's default speaker rather than being swallowed.
                                 // 1.7.1: each tray entry gets its own icon (agenda / reminder / meeting),
                                 //        per the project convention that no tray row is icon-less.
                                 // 1.7.0: the pet physically REACTS when a reminder fires -- an attention
                                 //        animation, not just a bubble and a chime. Needed no host change:
                                 //        IHost.PlayAnimationAll has existed since the emotion work, and the
                                 //        module owns the candidate list the way AiBrain owns its emotion map.
                                 // 1.6.0: captures the invited roster and publishes the current event to the
                                 //        host shared-context channel ("meeting.current") so the Remembrance
                                 //        module can auto-name a recording and seed its attendance.
                                 // 1.5.0: join-the-meeting links + a Join tray entry; on-demand "today's agenda";
                                 //        a daily morning briefing; skip declined / all-day; a per-slot Test
                                 //        button; typed personal reminders (one-off + recurring); and hush while
                                 //        presenting or in Do Not Disturb.
                                 // 1.4.1: a per-calendar "play a chime" checkbox, so one calendar can be silent
                                 //        while another sounds; the global chime switch is the master over all.
                                 // 1.4.0: per-calendar chime -- each slot can Browse for its own WAV/MP3 sound
                                 //        (blank = the built-in chime); the global chime switch stays the master.
                                 // 1.3.0: up to 5 independent calendar feeds, each with its OWN name and speech
                                 //        style (font/size/colour/bold/italic/underline); the single "source" a
                                 //        1.2.x user had is migrated into slot 1.
                                 // 1.2.0: multiple lead times (e.g. 15 & 5), quiet hours, an optional chime,
                                 //        the event location in the announcement, and module-owned speech styling
                                 // 1.1.0: pluggable calendar sources -- Calendar URL (ICS: Google secret .ics /
                                 //        published Outlook/M365 / iCloud) + Local Outlook (COM) beside the
                                 //        local-file corporate feed; Network permission for the URL fetch
            // 1.6.0 since 1.1.0, for ITrayQuestions. Its types live in Contracts, so this assembly names types an
            // older host's Contracts.dll does not have and would fail to load there (a TypeLoadException at JIT)
            // whether or not `host as ITrayQuestions` came back null: there is no soft fallback, and the loader's
            // gate refusing the module cleanly is the honest alternative. Before it the floor was 1.1.6, for the
            // Status card's FullWidth and PinTop (1.0.8); everything older predates the 1.0.0 rebase.
            MinHostVersion = "1.6.0",
            // Animation is declared for the reaction added in 1.7.0. The host cannot gate PlayAnimationAll on it (the
            // call carries no caller identity, so the flag is declarative: PluginApi.cs, ModulePermissions.Animation),
            // but the pre-install consent list is built from THIS field, so leaving it off would under-disclose what
            // the module does to the user's pets. Declare what you use. MicrophoneUsage (1.1.0) for the same reason: the
            // join question reads Windows' record of whether Teams or Zoom holds the microphone, to withdraw itself once
            // the user has joined. Disclosure only (PluginApi.cs); no audio is touched. Which flags the host DOES enforce
            // is deliberately not listed here: the list this note once carried went stale when host 1.8.0 began
            // enforcing ClaudeCodeSignIn.
            Permissions = ModulePermissions.Speech | ModulePermissions.Storage | ModulePermissions.Network | ModulePermissions.Companions
                | ModulePermissions.Audio | ModulePermissions.Animation | ModulePermissions.MicrophoneUsage,
        };

        public void Init(IHost host)
        {
            _host = host;
            // A host may decline to hand out a settings store (the app's own --module-selftest harness returns
            // null), and MigrateLegacy reads settings immediately, so an unguarded null took the whole module
            // down with a NullReferenceException at load. Degrading matches the ABI's convention for every
            // other refused service. See ModuleKit.MemoryModuleSettings.
            _settings = host.GetSettings(Id) ?? new MemoryModuleSettings();
            // The card by the clock (host 1.6.0). Null only on a host that does not draw one -- a test host without
            // the self-test's double -- and then the join question is not asked and a personal reminder is spoken, as
            // in 1.0.8.
            _questions = host as ITrayQuestions;
            _shutDown = false;
            MigrateLegacy();
            // Slot 5 became the Zoom slot in 1.3.0: a feed configured there before moves out (or is parked), and its
            // fired marks move with it, so this runs before LoadFired reads them (ReminderModule.Zoom.cs).
            MigrateZoomSlot();
            _zoomTokens = new ZoomTokenStore(ZoomFolder(host));
            _source = BuildSource();
            LoadFired();

            host.AddOptionsPane(BuildOptionsPane());
            host.AddTrayItems(new[] { BuildTrayItem(), BuildJoinTrayItem(), BuildAgendaTrayItem() });

            // Remember the pets as they appear, so a calendar aimed at one of them has a handle to speak
            // through. There is no CompanionRemoved event, which is exactly why IHost.IsCompanionAlive exists --
            // and the sweep happens HERE as well as at speak time, because a spawn is the only thing that grows
            // the list and a session that never fires a reminder would otherwise never prune it.
            _petSpawned = delegate(ICompanion pet)
            {
                PruneDeadPets();
                if (pet != null) _seenPets.Add(pet);
            };
            host.CompanionSpawned += _petSpawned;

            // WinForms timer: its Tick fires on the UI thread the host called Init on, so SayAll is on the
            // right thread with no marshaling. First tick soon so an imminent event isn't missed at startup.
            _timer = new System.Windows.Forms.Timer { Interval = TickMilliseconds };
            _tickHandler = delegate { CheckDue(); };
            _timer.Tick += _tickHandler;
            _timer.Start();
            CheckDue();
        }

        public void Shutdown()
        {
            if (_timer != null)
            {
                try
                {
                    _timer.Stop();
                    if (_tickHandler != null) _timer.Tick -= _tickHandler;
                    _timer.Dispose();
                }
                catch { }
                _timer = null;
                _tickHandler = null;
            }
            // Take down every question still on the card: a "join" or a "Snooze" answered after the module is gone
            // would act on state Init no longer holds. A one-off withdrawn here is asked again at the next start.
            WithdrawAllQuestions();
            // A Zoom sign-in still waiting on the browser: close its port now rather than at its three-minute timeout.
            CancelZoomSignIn();
            // Drop the pet subscription and the handles with it: a module that stays wired to CompanionSpawned after
            // shutdown keeps every pet it ever saw alive in this list, and gets called after Init's state is gone.
            if (_petSpawned != null && _host != null)
            {
                try { _host.CompanionSpawned -= _petSpawned; } catch { }
                _petSpawned = null;
            }
            _seenPets.Clear();
        }

        // Carry a 1.2.x single-source config into slot 1 exactly once, so an existing user's feed + style survive
        // the upgrade. Keyed on a marker so it never re-runs and never stomps a slot the user has since edited.
        private void MigrateLegacy()
        {
            if (string.Equals(_settings.Get("migratedSlots", ""), "1", StringComparison.Ordinal)) return;
            string legacySource = _settings.Get("source", "");
            if (!string.IsNullOrEmpty(legacySource))
            {
                _settings.Set(SlotKey(1, "type"), legacySource);
                _settings.Set(SlotKey(1, "url"), _settings.Get("url", ""));
                _settings.Set(SlotKey(1, "file"), _settings.Get("file", ""));
                foreach (string k in LegacyStyleKeys)
                {
                    string val = _settings.Get(k, "");
                    if (!string.IsNullOrEmpty(val)) _settings.Set(SlotId(1) + "." + k, val);
                }
            }
            _settings.Set("migratedSlots", "1");
            SaveSettings("legacy slot migration");
        }

        // One source instance per slot, kept across Apply. An Apply used to call BuildSource unconditionally and
        // BuildSlotSource constructed a fresh IcsUrlSource / OutlookComSource / LocalJsonSource every time, so
        // toggling a chime checkbox threw away every slot's cache AND its last-good list: the next tick served
        // "Fetching the calendar…" with no events (the tray read "nothing upcoming", Join went blank), every URL
        // slot re-downloaded, every Outlook slot re-enumerated 48 hours with Body and Recipients per item, and an
        // Apply while a share or the network was down replaced retained events with nothing until it came back
        // (F200). The comment here said "only a feed-TYPE change does, which is why this is re-run on Save", and
        // the code did the opposite of the first half. Only a slot's TYPE needs a new instance; a URL or file edit
        // already reaches the existing one through its live getter, and RefreshKey kicks an early refresh. The
        // rebuild had one accidental virtue -- it was the only way a slot whose refresh never returned came back
        // to life -- and CachingCalendarSource's deadline is now that recovery, which is why both land in 1.0.7.
        private readonly ICalendarSource[] _slotSources = new ICalendarSource[MaxSlots + 1];
        private readonly string[] _slotTypes = new string[MaxSlots + 1];

        // Build the aggregated source from the saved slots, keeping every slot whose type is unchanged. Labels are
        // re-read here, so a renamed calendar takes effect on the next tick without touching its source.
        private ICalendarSource BuildSource()
        {
            var slots = new List<AggregateCalendarSource.Slot>();
            for (int i = 1; i <= MaxSlots; i++)
            {
                string type = _settings.Get(SlotKey(i, "type"), SourceOff);
                if (!string.Equals(type, _slotTypes[i], StringComparison.Ordinal))
                {
                    _slotSources[i] = BuildSlotSource(i, type);
                    _slotTypes[i] = type;
                }
                ICalendarSource src = _slotSources[i];
                if (src == null) continue;
                slots.Add(new AggregateCalendarSource.Slot
                {
                    Id = SlotId(i),
                    Label = _settings.Get(SlotKey(i, "label"), ""),
                    Source = src,
                    // The Zoom slot's copy of a meeting a calendar also carries is left out (1.3.0).
                    YieldsToOthers = i == ZoomSlot,
                });
            }
            // A calendar copy the announce filter drops (declined, all-day) must not take a hosted Zoom copy with it; an
            // invited Zoom copy, which knows no answer, yields to it anyway, so a declined invite stays silent.
            return new AggregateCalendarSource(slots) { TwinOwnerFilter = PassesFilter };
        }

        // `i` is a method parameter (fresh per call), so capturing it in the getter is safe -- no for-loop capture trap.
        private ICalendarSource BuildSlotSource(int i, string type)
        {
            // Slot 5 reads Zoom and nothing else since 1.3.0, and no other slot reads Zoom: a hand-edited settings file
            // naming another type there, or Zoom elsewhere, is not polled rather than half-honoured.
            if (i == ZoomSlot)
                return string.Equals(type, SourceZoom, StringComparison.Ordinal)
                    ? new ZoomMeetingsSource(() => _settings.Get(SlotKey(i, ZoomClientIdKey), ""),
                        () => _settings.GetBool(SlotKey(i, ZoomInvitedKey), false), _zoomTokens, ZoomGetForSelfTest)
                    : null;
            if (string.Equals(type, SourceCalendarUrl, StringComparison.Ordinal))
                return new IcsUrlSource(() => _settings.Get(SlotKey(i, "url"), ""));
            if (string.Equals(type, SourceOutlook, StringComparison.Ordinal))
                return new OutlookComSource();
            if (string.Equals(type, SourceLocalFile, StringComparison.Ordinal))
                return new LocalJsonSource(() => _settings.Get(SlotKey(i, "file"), ""));
            return null;   // Off / unknown -> not polled
        }

        // --- the tick ---------------------------------------------------------------------------------

        private void CheckDue()
        {
            try
            {
                CalendarSnapshot snap = _source.Fetch();
                _lastSnapshot = snap;
                if (snap == null) return;
                // A combined error means one or more slots failed; log it but keep going -- the healthy slots'
                // events are still in snap.Events and must still fire. Logged on CHANGE, not per tick (F197).
                LogFeedErrorOnChange(snap.Error);

                IReadOnlyList<CalendarEvent> events = snap.Events ?? (IReadOnlyList<CalendarEvent>)Array.Empty<CalendarEvent>();

                // Read before the prune, which needs it to age out the Zoom slot's spent marks (N-audit-1106-043).
                DateTimeOffset now = ReminderClock();
                bool changed = PruneFiredAgainstFeed(snap, _fired, now);
                // A meeting both the Zoom slot and a calendar carry is one meeting: what either copy has fired counts
                // for the other, so the copies merging or parting never announce it twice (1.3.0).
                if (MirrorTwinFired(snap, _fired)) changed = true;

                PublishMeetingContext(now, events);
                // Skip announcing WITHOUT marking fired (so an event still fires once the window ends if it is
                // still inside its lead time): during quiet hours, while Windows says now is a bad time to
                // interrupt (presenting / fullscreen / Windows' quiet time; Do Not Disturb is unverified, see
                // PresentationState), or while there is no companion on screen to show the bubble -- see
                // AnyCompanionOnScreen (F199). The same skip covers the briefing below, so neither is spent
                // unseen; the personal reminders and the join question are asked on the card by the clock
                // (1.1.0), which needs no companion, and are gated below.
                bool quiet = QuietHours.IsQuiet(now, _settings.Get("quietFrom", ""), _settings.Get("quietTo", ""));
                string hushCause = _settings.GetBool("hushPresenting", true) ? CurrentHushCause() : null;
                bool hush = hushCause != null;
                bool nobody = !AnyCompanionOnScreen();
                bool suppress = quiet || hush || nobody;
                if (!nobody) NoteReleased();
                else if (!quiet && !hush && HasSomethingDue(events, now)) NoteHeld();
                // The hush's own hold, once per hold with its cause (N-audit-1106-294, owner decision (a)).
                if (!hush) NoteHushEnded();
                else if (!quiet && HasSomethingDue(events, now)) NoteHushed(hushCause);
                if (!suppress)
                {
                    bool chime = _settings.GetBool("chime", true);
                    Dictionary<string, SpeechStyle> styleBySlot = StyleBySlot();
                    // The events this tick has announced, so a meeting is said once however many of its leads are due.
                    var announced = new HashSet<string>(StringComparer.Ordinal);
                    foreach (DueReminder due in DueLeads(events, now))
                    {
                        // Another copy of this Zoom meeting was announced earlier in THIS tick (two calendars carrying
                        // the same invite, both due at once): the due list was computed before either was spent, and
                        // the mirror below has since marked this one (1.3.0). Without it the rule would depend on load
                        // order: two copies loaded together both announced, one loaded a tick later did not.
                        if (_fired.Contains(due.FiredId)) continue;
                        // Two leads of one meeting due in the same tick (a launch, a wake from sleep or the end of a
                        // hold inside both the 15- and the 5-minute window) are one announcement: the line names the
                        // start, not the lead, so the second was the same words with a second chime and reaction
                        // (N-audit-1106-297). Every due lead is still spent and mirrored below, so the smaller one
                        // does not come back on the next tick. The rule is the module's, not the scheduler's: the
                        // scheduler's contract is one due item per (event, lead), and its self-check holds it to that.
                        if (announced.Add(due.Event.Id))
                        {
                            if (chime && SlotChimeOn(due.Event.SourceId)) Chime.Play(_host, SlotChimePath(due.Event.SourceId));
                            SpeechStyle style;
                            styleBySlot.TryGetValue(due.Event.SourceId ?? "", out style);
                            // Move BEFORE the bubble: the animation is there to pull the eye to the pet, which is
                            // pointless once the thing you were meant to look at is already on screen.
                            React();
                            SpeakReminder(due.Event.SourceId, FormatReminder(due.Event, now, SlotLabel(due.Event.SourceId)), style);
                        }
                        _fired.Add(due.FiredId);
                        changed = true;
                        // At once, so a second copy of the same Zoom meeting further down this due list is skipped above.
                        MirrorTwinFired(snap, _fired);
                    }
                }
                // Personal reminders ASK on the card by the clock since 1.1.0, so nobody being on screen no longer
                // holds them; quiet hours still do, and so does the hush, because the chime comes with the question.
                // Without the questions service they are spoken as in 1.0.8 and keep the F199 hold.
                if (!quiet && !hush && (_questions != null || !nobody)) CheckPersonal(now);
                // The join question at a meeting's start (1.1.0): needs no companion either, and handles quiet hours
                // itself because it must still withdraw an open question while they last.
                if (CheckJoinPrompts(now, snap, events, quiet)) changed = true;
                // Again after spending, before the save: a lead or a join mark spent THIS tick reaches the other copy
                // now, so the copy that was announced going away before the next tick (or a restart) cannot leave
                // the other one free to announce the same meeting again (1.3.0). A defensive closure today: every
                // spend site mirrors at once (the due loop above, CheckJoinPrompts), so deleting this changes nothing
                // the self-test can see, and its mutation case is retired as equivalent (tests/mutate-selftest-guards.py).
                // Kept for the next spend site that forgets to mirror.
                if (MirrorTwinFired(snap, _fired)) changed = true;
                MaybeBriefing(now, suppress);
                // Also when an earlier write failed: the module holds one settings handle, so its dictionary
                // still carries every unsaved value and one successful Save persists them all (RA-178).
                if (changed || _savePending) SaveFired();
            }
            catch (Exception ex)
            {
                try { _host.Log(Id, "reminder tick failed: " + ex.Message); } catch { }
            }
        }

        /// <summary>
        /// Is there a companion on screen to show a bubble? SayAll DROPS its line when there is none -- the
        /// ABI says so, and StartUp.DefaultSpeaker returns null with no persistent pet -- and the app keeps
        /// running from the tray after the last pet is removed. Until 1.0.7 a reminder due in that state
        /// chimed, was added to the fired set and persisted, and never appeared; a once-only personal reminder
        /// was disabled unshown; the daily briefing was stamped as read. The user closed their last pet at
        /// 09:00, the 09:45 reminder was spent into nothing, and adding a pet back at 09:50 brought nothing
        /// (F199). The tick now holds all three the way it already held them for quiet hours: skipped, not
        /// marked, so they fire on the next tick with a companion while their window is open.
        ///
        /// The same gate AgentFlow keeps in AnyCompanionCanSpeak, with one more source. A skin reload closes and
        /// respawns the pets of one type WITHOUT raising CompanionSpawned (StartUp suppresses it during a reload,
        /// so four copies do not fire four welcomes), which empties _seenPets while pets are out; the companion
        /// manager counts what is out now, whoever spawned it, and the module declares Companions so it gets the
        /// real one. An earlier version of this paragraph named "a catalog install at runtime" as the case: this
        /// host never loads a module at runtime, so it is not one. On Init's own tick no pet exists yet (StartUp
        /// arms its timer and loads modules in the same method) and the host refuses this module the manager
        /// until Init returns, so the hold that tick reports is the right answer either way (R-047).
        ///
        /// Speech switched off is deliberately NOT part of this gate. The chime and the reaction still reach
        /// the user, and AgentFlow's recorded decision (AgentFlowModule.Apply, "these gate the SPEECH ONLY") is
        /// that speech-off must not withhold them; a reminder held on speech-off would re-chime every tick
        /// until speech came back. Recorded under fix/reminder in docs/DESIGN-REGISTER.md.
        /// </summary>
        private bool AnyCompanionOnScreen()
        {
            if (_host == null) return false;
            PruneDeadPets();
            if (_seenPets.Count > 0) return true;
            try
            {
                ICompanionManager pets = _host.GetCompanionManager(Id);
                if (pets != null)
                    foreach (CompanionCount c in pets.OnScreenMix())
                        if (c != null && c.Count > 0) return true;
            }
            catch { }
            return false;
        }

        /// <summary>Whether this tick would have announced anything, for the hold log: a hold with nothing due
        /// is not news, and a line per tick is what F197 just removed from the feed error.</summary>
        private bool HasSomethingDue(IReadOnlyList<CalendarEvent> events, DateTimeOffset now)
        {
            if (DueLeads(events, now).Count > 0) return true;
            // Only on the speech path: with the questions service a personal reminder is asked on the card whoever is
            // on screen, so it is not part of what this hold is holding (1.1.0).
            if (_questions == null)
            {
                foreach (PersonalReminder r in LoadPersonal())
                {
                    string key;
                    if (PersonalDueNow(r, now, out key) != PersonalDue.None) return true;
                }
            }
            string todayKey;
            return BriefingDue(now, out todayKey);
        }

        /// <summary>The hush switch's label (N-audit-1106-294, owner decision (a)): it covers any fullscreen app, which is
        /// what Windows' commonest busy answer means, and no longer names Do Not Disturb, which Windows may not report.</summary>
        internal const string HushLabel = "Stay quiet while presenting or while an app is fullscreen";

        // Whether a hold has been logged and not yet released, so each hold is one line in and one line out.
        private bool _holdLogged;

        private void NoteHeld()
        {
            if (_holdLogged) return;
            _holdLogged = true;
            _host.Log(Id, "reminders held: no companion is on screen to show them; they stay pending");
        }

        private void NoteReleased()
        {
            if (!_holdLogged) return;
            _holdLogged = false;
            _host.Log(Id, "reminders resume: a companion is on screen");
        }

        /// <summary>--module-selftest's seam for the hush: the cause it answers instead of asking Windows. Null in production.</summary>
        internal Func<string> HushCauseForSelfTest;

        private string CurrentHushCause()
        {
            Func<string> seam = HushCauseForSelfTest;
            return seam != null ? seam() : PresentationState.HushCause();
        }

        // The cause of the hush hold last logged, null when none is: one line when a hold starts or its cause changes, one
        // when it ends (N-audit-1106-294). A reminder whose window passed under a fullscreen app was dropped in silence.
        private string _hushLogged;

        private void NoteHushed(string cause)
        {
            if (string.Equals(cause, _hushLogged, StringComparison.Ordinal)) return;
            _hushLogged = cause;
            _host.Log(Id, "reminders held: " + cause + "; they stay pending until it ends, and a reminder whose time passes meanwhile is not said");
        }

        private void NoteHushEnded()
        {
            if (_hushLogged == null) return;
            _hushLogged = null;
            _host.Log(Id, "reminders resume: Windows no longer says now is a bad time to interrupt");
        }

        // The last feed error written to the diagnostics log, "" for none. A slot in a steady error state --
        // Outlook closed, a URL slot with a blank address, a share offline -- used to write the identical line
        // on every 20 s tick: 4,320 lines a day, which rotated the 512 KB diagnostics log about daily and pushed
        // out the startup record the log exists to preserve (F197). Its own field rather than _lastSnapshot's
        // Error, because the Agenda click also writes _lastSnapshot. The pane's status line still shows the
        // error on every tick; the log records transitions, including the one back to healthy.
        private string _lastLoggedFeedError = "";

        private void LogFeedErrorOnChange(string error)
        {
            string current = error ?? "";
            if (string.Equals(current, _lastLoggedFeedError, StringComparison.Ordinal)) return;
            _lastLoggedFeedError = current;
            _host.Log(Id, current.Length > 0 ? "reminder feed: " + current : "reminder feed: recovered");
        }

        internal static string FormatReminder(CalendarEvent e, DateTimeOffset now, string sourceLabel)
        {
            string title = string.IsNullOrWhiteSpace(e.Title) ? "an event" : e.Title.Trim();
            int mins = (int)Math.Round((e.Start - now).TotalMinutes);
            string line = mins <= 0 ? title + " is starting now."
                : (mins == 1 ? title + " starts in 1 minute." : title + " starts in " + mins + " minutes.");
            if (!string.IsNullOrWhiteSpace(e.Location))
                line += " (" + e.Location.Trim() + ")";
            // No "Join link is in the tray." since 1.1.0 (the owner, 2026-10-15): a meeting with a link asks Join on the
            // card when it starts, which is the moment the link is wanted, and the sentence was the same on every lead.
            if (!string.IsNullOrWhiteSpace(sourceLabel))
                line = sourceLabel.Trim() + ": " + line;
            return line;
        }

        // Every slot's SpeechStyle, keyed by slot id, computed once per tick.
        private Dictionary<string, SpeechStyle> StyleBySlot()
        {
            var map = new Dictionary<string, SpeechStyle>(StringComparer.Ordinal);
            for (int i = 1; i <= MaxSlots; i++)
                map[SlotId(i)] = SpeechStyleSettings.ToStyle(_settings, SlotId(i) + ".");
            return map;
        }

        // ONE mapping from a slot's source id to its index (0 for null, blank or unknown), read by the four
        // per-slot lookups. Each used to walk 1..MaxSlots itself, four copies of one loop that a fifth per-slot
        // setting would have made five (F198). A SourceId is always SlotId(i): AggregateCalendarSource hands
        // each slot the id BuildSource gave it. Internal for the self-test.
        internal static int SlotIndex(string sourceId)
        {
            if (string.IsNullOrEmpty(sourceId)) return 0;
            for (int i = 1; i <= MaxSlots; i++)
                if (string.Equals(SlotId(i), sourceId, StringComparison.Ordinal)) return i;
            return 0;
        }

        private string SlotLabel(string sourceId)
        {
            int slot = SlotIndex(sourceId);
            return slot == 0 ? "" : _settings.Get(SlotKey(slot, "label"), "");
        }

        private string SlotChimePath(string sourceId)
        {
            int slot = SlotIndex(sourceId);
            return slot == 0 ? "" : _settings.Get(SlotKey(slot, "chime"), "");
        }

        private bool SlotChimeOn(string sourceId)
        {
            int slot = SlotIndex(sourceId);
            return slot == 0 || _settings.GetBool(SlotKey(slot, "chimeOn"), true);
        }

        // --- the pet's physical reaction -------------------------------------------------------------

        /// <summary>
        /// Default attention animations, tried in order; the host plays the first one the companion
        /// defines and does nothing at all if it defines none -- so a list that misses is
        /// indistinguishable from the feature being switched off, and reactOn defaults to true.
        ///
        /// MEASURED 2026-09-28 across all 54 Companions/*/animations.xml, case-insensitively:
        /// boing,jump,run,flower reached 35 and missed 19 -- bbunny, blue_ham_ham, fox, mareep,
        /// mimiko, negima, neko, pikachu, pingus, pink_fox, pink_neko, shiny_sylveon, yellow_neko
        /// and six converted shimeji. boing exists on exactly ONE companion; flower on one.
        ///
        /// The previous comment here was half-right. It said these are names the shipped pets define
        /// and that a converted shimeji uses different ones -- which is the reason an ordered list
        /// exists, but the list never actually reached the converted ones.
        ///
        /// THE HISTORICAL FOUR STAY FIRST AND IN ORDER, so no companion that already reacted changes
        /// what it plays; the tail is purely a fallback for the 19 that did nothing. 43/54 now.
        /// Nothing reaches all 54: the intersection across this corpus is EMPTY, and the only names
        /// on 50+ pets are the engine's reserved lifecycle animations (fall, drag, kill, sync), so a
        /// list built for coverage alone would offer to play the dying animation. AiBrain's
        /// EmotionAnimations and AgentFlow's PetAnimations record the same measurement.
        /// </summary>
        internal const string DefaultReactAnimations = "boing,jump,run,flower,bounce,walk,sit,turn,stand";

        /// <summary>
        /// The historical head of that list, kept in order. Behaviour preservation is a property
        /// worth asserting; the exact length of the fallback tail is not.
        /// </summary>
        internal static readonly string[] HistoricalReactAnimations =
            new string[] { "boing", "jump", "run", "flower" };

        /// <summary>
        /// The engine's reserved lifecycle animations, which must never be offered as a reaction.
        /// They are the only names present on nearly every companion, which makes them exactly what
        /// a future "improve the coverage" edit would reach for.
        /// </summary>
        internal static readonly string[] ReservedLifecycleAnimations =
            new string[] { "fall", "drag", "kill", "sync", "spawn" };

        /// <summary>
        /// Make the pet visibly react, so a reminder is something you SEE rather than only a bubble that may
        /// be behind a fullscreen window.
        ///
        /// PlayAnimationAll picks, per pet, the first candidate that pet's XML actually defines, so the module
        /// owns the mapping and the host needs no new verb -- the same division AiBrain uses for its emotion
        /// map. A pet that defines none of them is a silent no-op, which is the right outcome: better a
        /// missing flourish than a thrown exception inside a timer tick.
        /// </summary>
        private void React()
        {
            if (!_settings.GetBool("reactOn", true)) return;
            try
            {
                IReadOnlyList<string> candidates = ParseAnimationCandidates(
                    _settings.Get("reactAnimations", DefaultReactAnimations));
                if (candidates.Count == 0) return;
                _host.PlayAnimationAll(candidates);
            }
            catch (Exception ex) { try { _host.Log(Id, "reaction failed: " + ex.Message); } catch { } }
        }

        /// <summary>Split the user's comma-separated candidate list, trimming blanks and duplicates. Pure, so
        /// the self-test can pin it.</summary>
        internal static IReadOnlyList<string> ParseAnimationCandidates(string value)
        {
            var names = new List<string>();
            if (string.IsNullOrWhiteSpace(value)) return names;
            foreach (string part in value.Split(','))
            {
                string name = (part ?? "").Trim();
                if (name.Length == 0) continue;
                if (names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) continue;
                names.Add(name);
            }
            return names;
        }

        // --- settings ---------------------------------------------------------------------------------

        private static string SlotId(int i) { return "cal" + i.ToString(CultureInfo.InvariantCulture); }
        private static string SlotKey(int i, string key) { return SlotId(i) + "." + key; }

        internal const string SpeakerAnyLabel = "Any companion (whoever speaks for the app)";

        /// <summary>
        /// Speak a reminder through the pet this calendar names, falling back to the app's own speaker when
        /// that pet is not currently out.
        ///
        /// Falling back rather than going quiet is the whole point: the choice names a pet TYPE, the user can
        /// remove that pet at any time, and a reminder they asked for must not be swallowed because the pet
        /// they picked happens not to be on screen. SayAll is the fallback and no longer means "everyone" --
        /// the host routes it to one pet.
        /// </summary>
        private void SpeakReminder(string slotId, string text, SpeechStyle style)
        {
            ICompanion target = ResolveSpeaker(slotId);
            if (target != null) _host.Say(target, text, style);
            else _host.SayAll(text, style);
        }

        /// <summary>The live pet a calendar's reminders should come from, or null for "no preference / not
        /// available". Oldest matching pet wins, so the answer is stable rather than jumping between copies.</summary>
        private ICompanion ResolveSpeaker(string slotId)
        {
            string wanted = SlotSpeaker(slotId);
            if (_host == null) return null;
            // Sweep first, THEN scan forward. Pruning unconditionally -- before the "no preference" exit --
            // is deliberate: a user who never picks a speaker still spawns pets, and this is the other place
            // that can bound the list. After the sweep every survivor is live, so the forward scan needs no
            // per-candidate liveness check and the FIRST type match is the oldest live one, which is the
            // property the summary above promises.
            PruneDeadPets();
            if (string.IsNullOrEmpty(wanted)) return null;
            foreach (ICompanion pet in _seenPets)
                if (string.Equals(pet.TypeId ?? "", wanted, StringComparison.OrdinalIgnoreCase)) return pet;
            return null;
        }

        /// <summary>
        /// Drop the pets that have gone away, newest index first so the removals do not disturb the entries
        /// still to be examined. Order is preserved, so "oldest first" survives the sweep. A host that throws
        /// from IsCompanionAlive counts as not-alive, matching AgentFlowModule.AnyCompanionCanSpeak, which is
        /// the reference for this pattern. A null host means the answer is unknowable, so nothing is dropped
        /// rather than everything.
        /// </summary>
        private void PruneDeadPets()
        {
            IHost host = _host;
            if (host == null) return;
            for (int index = _seenPets.Count - 1; index >= 0; index--)
            {
                ICompanion pet = _seenPets[index];
                bool alive;
                if (pet == null) alive = false;
                else
                {
                    try { alive = host.IsCompanionAlive(pet); }
                    catch (Exception) { alive = false; }
                }
                if (!alive) _seenPets.RemoveAt(index);
            }
        }

        /// <summary>The pet type id stored for a calendar, or "" for no preference.</summary>
        private string SlotSpeaker(string slotId)
        {
            int slot = SlotIndex(slotId);
            return slot == 0 ? "" : _settings.Get(SlotKey(slot, "companion"), "");
        }

        /// <summary>
        /// Build the per-calendar speaker dropdown from the pets ACTUALLY ON SCREEN, so it never offers a pet
        /// that cannot answer. Labels are display names; the stored value is always the TYPE id, so a rename
        /// cannot invalidate a saved choice. Refreshed on every pane load, which is only possible because the
        /// host builds a pane by calling Load() BEFORE it reads Schema.
        /// </summary>
        private void RefreshSpeakerOptions()
        {
            var labels = new List<string> { SpeakerAnyLabel };
            var labelToType = new Dictionary<string, string>(StringComparer.Ordinal) { { SpeakerAnyLabel, "" } };
            var typeToLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "", SpeakerAnyLabel } };
            try
            {
                ICompanionManager pets = _host != null ? _host.GetCompanionManager(Id) : null;
                if (pets != null)
                {
                    var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (CompanionTypeInfo t in pets.InstalledTypes())
                        if (t != null && !string.IsNullOrEmpty(t.TypeId))
                            names[t.TypeId] = string.IsNullOrWhiteSpace(t.DisplayName) ? t.TypeId : t.DisplayName;

                    foreach (CompanionCount c in pets.OnScreenMix())
                    {
                        if (c == null || string.IsNullOrEmpty(c.TypeId)) continue;
                        if (typeToLabel.ContainsKey(c.TypeId)) continue;
                        string label;
                        if (!names.TryGetValue(c.TypeId, out label) || string.IsNullOrWhiteSpace(label)) label = c.TypeId;
                        // Keep labels unique so the closed dropdown round-trips unambiguously.
                        if (labelToType.ContainsKey(label)) label = label + " (" + c.TypeId + ")";
                        if (labelToType.ContainsKey(label)) continue;
                        labels.Add(label);
                        labelToType[label] = c.TypeId;
                        typeToLabel[c.TypeId] = label;
                    }
                }
            }
            catch { }

            _speakerLabelToType = labelToType;
            _speakerTypeToLabel = typeToLabel;
            string[] options = labels.ToArray();
            for (int i = 1; i <= MaxSlots; i++)
                if (_speakerFields[i] != null) _speakerFields[i].Options = options;
        }

        private int LeadMinutes()
        {
            int lead = _settings.GetInt("lead", DefaultLeadMinutes);
            return lead < 0 ? 0 : (lead > 240 ? 240 : lead);
        }

        // The full options schema: the Status card first, then a group per calendar slot (feed type + name +
        // url/file + its own speech style), then the shared timing + quiet-hours fields.
        private SettingField[] BuildSchema()
        {
            var fields = new List<SettingField>();
            // What each feed last returned, with "Check now" beside it (BuildActions). Its own card, pinned first
            // at full width like the other modules' Status cards; the host reads both flags from a card's first field.
            fields.Add(new SettingField { Id = "status", Label = "Feed status", Kind = SettingKind.Info, Group = "Status", FullWidth = true, PinTop = true });
            for (int i = 1; i <= MaxSlots; i++)
            {
                string g = SlotGroup(i);
                if (i == ZoomSlot)
                {
                    // The Zoom card (1.3.0): its own feed choice, the app's client ID and the sign-in state in place of
                    // a URL and a file; the companion, chime and style rows below are every other card's.
                    fields.AddRange(ZoomSlotFields(g));
                }
                else
                {
                    fields.Add(new SettingField { Id = SlotKey(i, "type"), Label = "Feed type", Kind = SettingKind.Enum, Options = new[] { SourceOff, SourceLocalFile, SourceCalendarUrl, SourceOutlook }, Group = g });
                    fields.Add(new SettingField { Id = SlotKey(i, "label"), Label = "Name (spoken with the reminder, e.g. Home / Work)", Kind = SettingKind.Text, Group = g });
                    fields.Add(new SettingField { Id = SlotKey(i, "url"), Label = "Calendar URL (Google/Outlook secret .ics)", Kind = SettingKind.Text, Group = g });
                    fields.Add(new SettingField { Id = SlotKey(i, "file"), Label = "Reminder feed file (JSON)", Kind = SettingKind.Text, Group = g });
                }
                // Which pet delivers THIS calendar's reminders. Held by reference so RefreshSpeakerOptions can
                // repopulate it from the live pets each time the pane opens.
                _speakerFields[i] = new SettingField
                {
                    Id = SlotKey(i, "companion"),
                    Label = "Reminder companion (which companion speaks this calendar)",
                    Kind = SettingKind.Enum,
                    Options = new[] { SpeakerAnyLabel },
                    Group = g,
                };
                fields.Add(_speakerFields[i]);
                fields.Add(new SettingField { Id = SlotKey(i, "chimeOn"), Label = "Play a chime for this calendar", Kind = SettingKind.Bool, Group = g });
                fields.Add(new SettingField { Id = SlotKey(i, "chime"), Label = "Chime sound file (blank = built-in; use Browse below)", Kind = SettingKind.Text, Group = g });
                fields.AddRange(SpeechStyleSettings.Fields(g, SlotId(i) + "."));
            }
            fields.Add(new SettingField { Id = "personalChimeOn", Label = "Play a chime for personal reminders", Kind = SettingKind.Bool, Group = "Personal reminder style & chime" });
            fields.Add(new SettingField { Id = "personalChime", Label = "Chime sound file (blank = built-in; use Browse below)", Kind = SettingKind.Text, Group = "Personal reminder style & chime" });
            fields.AddRange(SpeechStyleSettings.Fields("Personal reminder style & chime", "personal."));
            fields.Add(new SettingField { Id = "leads", Label = "Remind me these many minutes before (comma-separated, e.g. 15,5)", Kind = SettingKind.Text, Group = "Timing" });
            fields.Add(new SettingField { Id = "chime", Label = "Play chimes with reminders (master switch for all calendars)", Kind = SettingKind.Bool, Group = "Timing" });
            // 1.1.0: the Join / Dismiss card at a meeting's start. On by default (the owner, 2026-10-15).
            fields.Add(new SettingField { Id = AskToJoinKey, Label = "Ask me to join when a meeting starts", Kind = SettingKind.Bool, Group = "Timing" });
            fields.Add(new SettingField { Id = "skipDeclined", Label = "Skip meetings I've declined (Outlook and local file)", Kind = SettingKind.Bool, Group = "Filtering" });
            fields.Add(new SettingField { Id = "skipAllDay", Label = "Skip all-day events", Kind = SettingKind.Bool, Group = "Filtering" });
            fields.Add(new SettingField { Id = "quietFrom", Label = "Quiet hours start (HH:mm, 24h; blank = off)", Kind = SettingKind.Text, Group = "Quiet hours" });
            fields.Add(new SettingField { Id = "quietTo", Label = "Quiet hours end (HH:mm, 24h; blank = off)", Kind = SettingKind.Text, Group = "Quiet hours" });
            fields.Add(new SettingField { Id = "hushPresenting", Label = HushLabel, Kind = SettingKind.Bool, Group = "Quiet hours" });
            fields.Add(new SettingField { Id = "briefingOn", Label = "Read me the day's agenda each morning", Kind = SettingKind.Bool, Group = "Daily briefing" });
            fields.Add(new SettingField { Id = "briefingTime", Label = "Briefing time (HH:mm, 24h)", Kind = SettingKind.Text, Group = "Daily briefing" });
            fields.Add(new SettingField { Id = "reactOn", Label = "Make the companion react when a reminder fires", Kind = SettingKind.Bool, Group = "Companion reaction" });
            fields.Add(new SettingField { Id = "reactAnimations", Label = "Animations to try, in order (first one the companion defines wins)", Kind = SettingKind.Text, Group = "Companion reaction" });
            return fields.ToArray();
        }

        // The lead times the tick uses: the parsed "leads" list, or the legacy single "lead" when it is empty.
        private IReadOnlyList<int> Leads()
        {
            List<int> list = ParseLeads(_settings.Get("leads", ""));
            if (list.Count == 0) list.Add(LeadMinutes());
            return list;
        }

        // What the pane shows in the "leads" box: the saved list, or the legacy single lead as a one-item list.
        private string LeadsText()
        {
            List<int> list = ParseLeads(_settings.Get("leads", ""));
            if (list.Count == 0) list.Add(LeadMinutes());
            return string.Join(",", list);
        }

        private static string NormalizeLeads(string raw)
        {
            return string.Join(",", ParseLeads(raw ?? ""));   // "" when nothing parses -> Leads() falls back
        }

        private static List<int> ParseLeads(string raw)
        {
            var list = new List<int>();
            if (string.IsNullOrWhiteSpace(raw)) return list;
            foreach (string part in raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int n;
                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                {
                    int clamped = n < 0 ? 0 : (n > 240 ? 240 : n);
                    if (!list.Contains(clamped)) list.Add(clamped);
                }
            }
            return list;
        }

        private OptionsPane BuildOptionsPane()
        {
            return new OptionsPane
            {
                Title = "Reminders",
                Schema = BuildSchema(),
                Actions = BuildActions(),
                Lists = new[] { BuildPersonalListCard() },
                Load = () =>
                {
                    var values = new Dictionary<string, string>();
                    // Rebuild the speaker dropdowns from the pets on screen right now, BEFORE the host reads
                    // Schema to render the fields. See the invariant pinning that order.
                    RefreshSpeakerOptions();
                    for (int i = 1; i <= MaxSlots; i++)
                    {
                        // An unset choice, or one whose pet is no longer out, both show "Any companion" WITHOUT
                        // clearing the stored id: that pet may come back and the preference should survive.
                        string savedPet = _settings.Get(SlotKey(i, "companion"), "");
                        string petLabel;
                        values[SlotKey(i, "companion")] = _speakerTypeToLabel.TryGetValue(savedPet ?? "", out petLabel)
                            ? petLabel
                            : SpeakerAnyLabel;
                        values[SlotKey(i, "type")] = i == ZoomSlot ? ZoomSlotType() : _settings.Get(SlotKey(i, "type"), SourceOff);
                        values[SlotKey(i, "label")] = _settings.Get(SlotKey(i, "label"), "");
                        if (i != ZoomSlot)
                        {
                            values[SlotKey(i, "url")] = _settings.Get(SlotKey(i, "url"), "");
                            values[SlotKey(i, "file")] = _settings.Get(SlotKey(i, "file"), "");
                        }
                        values[SlotKey(i, "chimeOn")] = _settings.GetBool(SlotKey(i, "chimeOn"), true) ? "true" : "false";
                        values[SlotKey(i, "chime")] = _settings.Get(SlotKey(i, "chime"), "");
                        SpeechStyleSettings.AddLoadValues(values, _settings, SlotId(i) + ".");
                    }
                    AddZoomLoadValues(values);
                    values["personalChimeOn"] = _settings.GetBool("personalChimeOn", true) ? "true" : "false";
                    values["personalChime"] = _settings.Get("personalChime", "");
                    SpeechStyleSettings.AddLoadValues(values, _settings, "personal.");
                    values["leads"] = LeadsText();
                    values["chime"] = _settings.GetBool("chime", true) ? "true" : "false";
                    values[AskToJoinKey] = _settings.GetBool(AskToJoinKey, true) ? "true" : "false";
                    values["skipDeclined"] = _settings.GetBool("skipDeclined", true) ? "true" : "false";
                    values["skipAllDay"] = _settings.GetBool("skipAllDay", false) ? "true" : "false";
                    values["quietFrom"] = _settings.Get("quietFrom", "");
                    values["quietTo"] = _settings.Get("quietTo", "");
                    values["hushPresenting"] = _settings.GetBool("hushPresenting", true) ? "true" : "false";
                    values["briefingOn"] = _settings.GetBool("briefingOn", false) ? "true" : "false";
                    values["briefingTime"] = _settings.Get("briefingTime", "08:00");
                    values["reactOn"] = _settings.GetBool("reactOn", true) ? "true" : "false";
                    values["reactAnimations"] = _settings.Get("reactAnimations", DefaultReactAnimations);
                    values["status"] = StatusLine();
                    return values;
                },
                Save = values =>
                {
                    string v;
                    for (int i = 1; i <= MaxSlots; i++)
                    {
                        if (values.TryGetValue(SlotKey(i, "type"), out v) && !string.IsNullOrWhiteSpace(v))
                            _settings.Set(SlotKey(i, "type"), i == ZoomSlot ? CoerceZoomSlotType(v) : v.Trim());
                        if (values.TryGetValue(SlotKey(i, "label"), out v)) _settings.Set(SlotKey(i, "label"), (v ?? "").Trim());
                        if (i != ZoomSlot && values.TryGetValue(SlotKey(i, "url"), out v)) _settings.Set(SlotKey(i, "url"), (v ?? "").Trim());
                        if (i != ZoomSlot && values.TryGetValue(SlotKey(i, "file"), out v)) _settings.Set(SlotKey(i, "file"), (v ?? "").Trim());
                        // An unrecognized label (the pet was removed while the window was open) leaves the
                        // saved choice alone rather than silently rewriting it to "any".
                        if (values.TryGetValue(SlotKey(i, "companion"), out v))
                        {
                            string chosenType;
                            if (_speakerLabelToType.TryGetValue(v ?? "", out chosenType))
                                _settings.Set(SlotKey(i, "companion"), chosenType);
                        }
                        if (values.TryGetValue(SlotKey(i, "chimeOn"), out v)) { bool cb; if (bool.TryParse(v, out cb)) _settings.Set(SlotKey(i, "chimeOn"), cb ? "true" : "false"); }
                        if (values.TryGetValue(SlotKey(i, "chime"), out v)) _settings.Set(SlotKey(i, "chime"), (v ?? "").Trim());
                        SpeechStyleSettings.Save(_settings, values, SlotId(i) + ".");
                    }
                    SaveZoomValues(values);
                    if (values.TryGetValue("personalChimeOn", out v)) { bool pb; if (bool.TryParse(v, out pb)) _settings.Set("personalChimeOn", pb ? "true" : "false"); }
                    if (values.TryGetValue("personalChime", out v)) _settings.Set("personalChime", (v ?? "").Trim());
                    SpeechStyleSettings.Save(_settings, values, "personal.");
                    if (values.TryGetValue("leads", out v)) _settings.Set("leads", NormalizeLeads(v));
                    if (values.TryGetValue("chime", out v)) { bool b; if (bool.TryParse(v, out b)) _settings.Set("chime", b ? "true" : "false"); }
                    if (values.TryGetValue(AskToJoinKey, out v)) { bool jb; if (bool.TryParse(v, out jb)) _settings.Set(AskToJoinKey, jb ? "true" : "false"); }
                    if (values.TryGetValue("skipDeclined", out v)) { bool sb; if (bool.TryParse(v, out sb)) _settings.Set("skipDeclined", sb ? "true" : "false"); }
                    if (values.TryGetValue("skipAllDay", out v)) { bool sb; if (bool.TryParse(v, out sb)) _settings.Set("skipAllDay", sb ? "true" : "false"); }
                    if (values.TryGetValue("quietFrom", out v)) _settings.Set("quietFrom", (v ?? "").Trim());
                    if (values.TryGetValue("quietTo", out v)) _settings.Set("quietTo", (v ?? "").Trim());
                    if (values.TryGetValue("hushPresenting", out v)) { bool hb; if (bool.TryParse(v, out hb)) _settings.Set("hushPresenting", hb ? "true" : "false"); }
                    if (values.TryGetValue("briefingOn", out v)) { bool bb; if (bool.TryParse(v, out bb)) _settings.Set("briefingOn", bb ? "true" : "false"); }
                    if (values.TryGetValue("briefingTime", out v)) _settings.Set("briefingTime", (v ?? "").Trim());
                    if (values.TryGetValue("reactOn", out v)) { bool rb; if (bool.TryParse(v, out rb)) _settings.Set("reactOn", rb ? "true" : "false"); }
                    if (values.TryGetValue("reactAnimations", out v)) _settings.Set("reactAnimations", (v ?? "").Trim());
                    bool ok = _settings.Save();
                    _source = BuildSource();   // a slot whose type changed gets a new source; the rest keep theirs (F200)
                    return ok;
                },
            };
        }

        // A "Browse for a chime" button per calendar card, plus the shared "Check now". A PaneAction runs on the
        // UI thread (per the ABI), so the file dialog is safe here with no host change; ReloadPaneAfter refreshes
        // the chime text box to the chosen path so a later Apply reads it back rather than clobbering it.
        private PaneAction[] BuildActions()
        {
            var actions = new List<PaneAction>();
            for (int i = 1; i <= MaxSlots; i++)
            {
                int slot = i;   // capture a per-iteration copy, not the shared loop variable
                // The Zoom card's sign-in and sign-out come first in its card, where the setup happens (1.3.0).
                if (slot == ZoomSlot) actions.AddRange(ZoomSlotActions(SlotGroup(slot)));
                actions.Add(new PaneAction
                {
                    Label = "Browse for a chime…",
                    Group = SlotGroup(slot),
                    ReloadPaneAfter = true,
                    InvokeAsync = () => System.Threading.Tasks.Task.FromResult(BrowseChime(slot)),
                });
                actions.Add(new PaneAction
                {
                    Label = "Test this reminder",
                    Group = SlotGroup(slot),
                    ReloadPaneAfter = false,   // no settings change: don't reload and lose other unsaved edits
                    InvokeAsync = () => TestReminderAsync(slot),
                });
            }
            actions.Add(new PaneAction
            {
                Label = "Browse for a chime…",
                Group = "Personal reminder style & chime",
                ReloadPaneAfter = true,
                InvokeAsync = () => System.Threading.Tasks.Task.FromResult(BrowsePersonalChime()),
            });
            actions.Add(new PaneAction
            {
                Label = "Check now",
                Group = "Status",
                ReloadPaneAfter = true,
                InvokeAsync = CheckNowAsync,
            });
            return actions.ToArray();
        }

        // How long "Check now" waits for the re-read it asked for before reporting whatever has landed. A URL
        // fetch takes a second or two and an Outlook enumeration a few; past this the status says a feed is
        // still refreshing rather than presenting the cache as the answer.
        private const int CheckNowWaitSeconds = 8;

        /// <summary>
        /// "Check now" used to run the tick against the cached snapshot: Fetch answers from its cache and kicks
        /// a re-read only when a slot's own interval has elapsed, so the button could never show anything the
        /// last tick had not already seen, and the reloaded status repeated the old count and stamp (F201). It
        /// now asks every slot to re-read, runs the due check at once (the kick happens inside that Fetch),
        /// waits -- bounded -- for the refreshes to land, and runs the due check again against what arrived.
        ///
        /// The wait is an await, not a sleep. The host awaits InvokeAsync on the UI thread (PaneAction's own
        /// contract), so each Task.Delay yields the thread to the message loop and its continuation comes back
        /// to it, which is where CheckDue must run. A Thread.Sleep here would freeze the window for the wait.
        /// </summary>
        private async System.Threading.Tasks.Task<string> CheckNowAsync()
        {
            ICalendarSource source = _source;
            if (source == null) return StatusLine();
            source.Invalidate();
            CheckDue();
            DateTime deadline = DateTime.UtcNow.AddSeconds(CheckNowWaitSeconds);
            while (source.IsRefreshing && DateTime.UtcNow < deadline)
                await System.Threading.Tasks.Task.Delay(200);
            CheckDue();
            return source.IsRefreshing ? "a feed is still refreshing; " + StatusLine() : StatusLine();
        }

        /// <summary>What "Test this reminder" answers when no companion is on screen to show it and the slot's
        /// chime is off: nothing was played or shown.</summary>
        internal const string NoCompanionStatus =
            "✗ no companion is on screen to show it. Add one from the tray, then test again.";

        /// <summary>The same answer when the slot's chime is on: the chime WAS played. PlaySound reaches the
        /// shared audio output with no pet on screen; only the bubble and the reaction need one, so a tray-only
        /// user can still audition a chime file (RA-176). A chime outcome may follow it (see TestReminderAsync).</summary>
        internal const string NoCompanionChimedStatus =
            "chime played; ✗ no companion is on screen to show the bubble. Add one from the tray, then test again.";

        /// <summary>The log line the Agenda tray click leaves when no companion is on screen to read it.</summary>
        internal const string AgendaNobodyLogLine = "agenda not read: no companion is on screen to show it";

        /// <summary>How long "Test this reminder" waits for a custom chime's read before answering. A local file
        /// lands in milliseconds; a slow share answers "still being read" rather than holding the pane.</summary>
        private const int TestChimeWaitMilliseconds = 2000;

        // Fire a sample announcement in this slot's name, style, and chime so the user can see and hear it while
        // configuring, instead of waiting for a real event. Uses the SAVED settings (a PaneAction can't read the
        // pane's unsaved edits), so the status reminds the user to Apply first to preview pending changes.
        // Async for the same reason CheckNowAsync is: the host awaits InvokeAsync on the UI thread, so the wait
        // for the chime's outcome yields to the message loop instead of freezing the window.
        private async System.Threading.Tasks.Task<string> TestReminderAsync(int slot)
        {
            try
            {
                // The chime FIRST, whatever is on screen: it needs no pet. N-reminder-03 withheld it with the
                // bubble and a tray-only user could no longer audition a configured chime (RA-176). Its outcome
                // is awaited below so the status says what was heard rather than "test sent" over a silent
                // fall-back to the built-in chime (N-deadcode-02).
                System.Threading.Tasks.Task<string> chime = _settings.GetBool(SlotKey(slot, "chimeOn"), true)
                    ? Chime.PlayReporting(_host, _settings.Get(SlotKey(slot, "chime"), ""))
                    : null;
                // The gate CheckDue holds a due reminder on (F199), applied to the bubble and the reaction, which
                // are pet-bound: SayAll drops its line when no companion is out, so "✓ test sent" over an empty
                // desktop reported a send that reached nobody (N-reminder-03).
                if (!AnyCompanionOnScreen())
                    return chime == null ? NoCompanionStatus : NoCompanionChimedStatus + await ChimeOutcome(chime);
                string label = _settings.Get(SlotKey(slot, "label"), "");
                string name = string.IsNullOrWhiteSpace(label) ? SlotGroup(slot) : label.Trim();
                SpeechStyle style = SpeechStyleSettings.ToStyle(_settings, SlotId(slot) + ".");
                // Also fire the reaction here: waiting for a real calendar event is a poor way to find out
                // whether your pets actually animate, and this button is the only on-demand trigger.
                React();
                SpeakReminder(SlotId(slot), name + ": this is a test reminder in this calendar's style.", style);
                return "✓ test sent. It uses saved settings, so Apply first to preview pending edits."
                    + (chime == null ? "" : await ChimeOutcome(chime));
            }
            catch (Exception ex)
            {
                return "✗ " + ex.Message;
            }
        }

        /// <summary>The chime's report for a status line: "" when the requested sound played, one sentence when
        /// the file was refused or the chime dropped, or the still-reading note when the read has not landed
        /// inside <see cref="TestChimeWaitMilliseconds"/>.</summary>
        private static async System.Threading.Tasks.Task<string> ChimeOutcome(System.Threading.Tasks.Task<string> chime)
        {
            System.Threading.Tasks.Task first = await System.Threading.Tasks.Task.WhenAny(
                chime, System.Threading.Tasks.Task.Delay(TestChimeWaitMilliseconds));
            if (first != chime)
                return " Chime: the file is still being read; if it cannot be read the built-in chime plays and the log says why.";
            string outcome = await chime;
            return string.IsNullOrEmpty(outcome) ? "" : " Chime: " + outcome + ".";
        }

        // Open a file picker and, on OK, persist the chosen sound as a chime. Best-effort: a cancel or any error
        // just leaves the current setting. The pick is refused above Chime.MaximumCustomBytes, the MODULE's cap
        // (8 MiB, half the host's 16 MiB MaximumModuleAudioBytes; see Chime), with a clear message rather than a
        // silent fall-back to the default chime at reminder time (F202).
        private string BrowseChime(int slot)
        {
            return BrowseChimeInto(SlotKey(slot, "chime"), "Choose a chime sound (" + SlotGroup(slot) + ")");
        }

        private string BrowsePersonalChime()
        {
            return BrowseChimeInto("personalChime", "Choose a chime sound (personal reminders)");
        }

        private string BrowseChimeInto(string settingKey, string title)
        {
            try
            {
                using (var dlg = new System.Windows.Forms.OpenFileDialog())
                {
                    dlg.Title = title;
                    dlg.Filter = "Audio files (*.mp3;*.wav)|*.mp3;*.wav|All files (*.*)|*.*";
                    dlg.CheckFileExists = true;
                    string current = _settings.Get(settingKey, "");
                    if (!string.IsNullOrWhiteSpace(current))
                    {
                        try
                        {
                            dlg.InitialDirectory = System.IO.Path.GetDirectoryName(current);
                            dlg.FileName = System.IO.Path.GetFileName(current);
                        }
                        catch { }
                    }
                    if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                        return "Chime unchanged.";
                    string path = (dlg.FileName ?? "").Trim();
                    long len;
                    try { len = new System.IO.FileInfo(path).Length; } catch { len = 0; }
                    if (len > Chime.MaximumCustomBytes)
                        return "✗ that file is over " +
                               (Chime.MaximumCustomBytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) +
                               " MiB; pick a short chime.";
                    return SetChimePath(settingKey, path);
                }
            }
            catch (Exception ex)
            {
                return "✗ " + ex.Message;
            }
        }

        /// <summary>Persist a chosen chime path and say whether it reached the disk. Internal for the self-test:
        /// the dialog cannot be driven headless, and this is the half that answered ✓ over a failed write
        /// (RA-178). The value is live in this handle either way, so the pick applies until a restart.</summary>
        internal string SetChimePath(string settingKey, string path)
        {
            _settings.Set(settingKey, path);
            string name = System.IO.Path.GetFileName(path);
            return SaveSettings("chime pick")
                ? "✓ chime set: " + name
                : "✗ chime chosen, not saved: " + name + " applies until a restart; the settings file could not be written (see the log). The tick retries.";
        }

        // Tray-item icons (TrayItem.IconPng): raw PNG bytes from this module's own embedded resources, so the
        // base renders them without the ABI depending on System.Drawing. Null on any failure, which degrades
        // to an icon-less entry rather than breaking the tray.
        private static byte[] LoadIconResource(string fileName)
        {
            return EmbeddedResources.LoadBytes(typeof(ReminderModule).Assembly, fileName);
        }

        // Speak the rest of today's events on demand.
        private TrayItem BuildAgendaTrayItem()
        {
            return new TrayItem
            {
                Group = 40,
                Order = 5,
                IconPng = LoadIconResource("agenda.png"),
                DynamicText = () => "Read today's agenda",
                Click = () =>
                {
                    // SayAll would drop the agenda with nobody on screen (F199), and a tray click has no
                    // status line to answer on, so the log is where it says why nothing was read
                    // (N-reminder-03); the log is the file SUPPORT.md asks for.
                    if (!AnyCompanionOnScreen()) { try { _host.Log(Id, AgendaNobodyLogLine); } catch { } return; }
                    try { _lastSnapshot = _source.Fetch(); } catch { }
                    _host.SayAll(AgendaText(DateTimeOffset.Now), null);
                },
            };
        }

        private TrayItem BuildTrayItem()
        {
            return new TrayItem
            {
                Group = 40,
                Order = 10,
                IconPng = LoadIconResource("reminder.png"),
                DynamicText = () =>
                {
                    CalendarEvent next = NextUpcoming();
                    if (next == null) return "Reminders: nothing upcoming";
                    return "Reminders: next is " + (string.IsNullOrWhiteSpace(next.Title) ? "an event" : next.Title.Trim())
                        + " at " + next.Start.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
                },
                // A click is the user asking, so the feeds are re-read rather than the cache re-checked (F201).
                // The re-read lands in the background: this click's due check runs against the cache and the
                // next tick, or the next click, sees what arrived. The pane's "Check now" is the one that waits.
                Click = () =>
                {
                    ICalendarSource source = _source;
                    if (source != null) source.Invalidate();
                    CheckDue();
                },
            };
        }

        // A one-click "Join" for a video meeting that is happening now or about to. Only shows a live label when
        // an ongoing/imminent event actually carries a Teams/Zoom/Meet/Webex link; otherwise it is a no-op hint.
        private TrayItem BuildJoinTrayItem()
        {
            return new TrayItem
            {
                Group = 40,
                Order = 20,
                IconPng = LoadIconResource("meeting.png"),
                DynamicText = () =>
                {
                    CalendarEvent m = BestJoinable();
                    return m == null
                        ? "No meeting to join right now"
                        : "Join: " + (string.IsNullOrWhiteSpace(m.Title) ? "meeting" : m.Title.Trim());
                },
                Click = () =>
                {
                    CalendarEvent m = BestJoinable();
                    string url, kind;
                    if (m != null && MeetingLinkDetector.TryFind(m, out url, out kind)) OpenUrl(url);
                },
            };
        }

        // The best meeting to "Join" now: among events from ~10 min before their start until their end, the one
        // nearest to now that actually has a join link. Not an all-day event: since 1.3.1 the Outlook and Zoom feeds
        // keep an event until it ENDS (N-audit-1106-042), so an all-day event with a link in its location or body was
        // offered here all day whenever no timed meeting was near (N-bd-w2-reminder-1-02); the join question and
        // meeting.current skip it the same way. The clock is the module's (ReminderClock), so the self-test can set it.
        // Nor a meeting the announce filter drops (N-bd-w6-reminder-1-01, owner decision): with "Skip meetings I've declined"
        // on, a declined meeting with a link was still the tray's "Join: <title>" while CurrentMeeting and the join
        // question skipped it; the setting reads as covering every offer.
        private CalendarEvent BestJoinable()
        {
            CalendarSnapshot snap = _lastSnapshot;
            if (snap == null || snap.Events == null) return null;
            DateTimeOffset now = ReminderClock();
            CalendarEvent best = null;
            double bestDist = double.MaxValue;
            foreach (CalendarEvent e in snap.Events)
            {
                if (e == null || e.AllDay) continue;
                if (!PassesFilter(e)) continue;
                DateTimeOffset end = e.End ?? e.Start.AddMinutes(60);
                if (now < e.Start.AddMinutes(-10) || now > end) continue;   // not ongoing/imminent
                string url, kind;
                if (!MeetingLinkDetector.TryFind(e, out url, out kind)) continue;
                double dist = Math.Abs((e.Start - now).TotalMinutes);
                if (dist < bestDist) { bestDist = dist; best = e; }
            }
            return best;
        }

        private void OpenUrl(string url) { TryOpenUrl(url, "join link"); }

        /// <summary>Hand a web address to the shell, or to the self-test's seam. True when it was handed over; false for
        /// an address that is not http(s) or a launch that threw, which is logged under <paramref name="what"/>. The
        /// Zoom sign-in (1.3.0) needs the answer: a browser that never opened is not three minutes of waiting.</summary>
        private bool TryOpenUrl(string url, string what)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(url)) return false;
                Uri uri;
                if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return false;
                if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;   // never launch a non-web scheme
                // The self-test's seam (1.1.0), AFTER the checks above so the join question's Join is seen through
                // them, and BEFORE the launch so a self-test never opens a browser on the machine running it.
                Action<string> opener = OpenUrlForSelfTest;
                if (opener != null) { opener(uri.AbsoluteUri); return true; }
                // Disposed, like every other Start site in the tree: with UseShellExecute the returned Process (null
                // when the shell handed back no handle, which a using accepts) otherwise waited for the finalizer,
                // one handle per Join click (RA-123, the Reminder site; the Fortunes folder button was the first).
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })) { }
                return true;
            }
            catch (Exception ex) { try { _host.Log(Id, what + " failed: " + ex.Message); } catch { } return false; }
        }

        // --- agenda + daily briefing -----------------------------------------------------------------

        // The events that may schedule/announce, after the announce filter (feature: skip declined / all-day).
        private IReadOnlyList<CalendarEvent> Schedulable(IReadOnlyList<CalendarEvent> events)
        {
            if (events == null) return Array.Empty<CalendarEvent>();
            var kept = new List<CalendarEvent>(events.Count);
            foreach (CalendarEvent e in events) if (e != null && PassesFilter(e)) kept.Add(e);
            return kept;
        }

        // The lead reminders due now: the scheduler's (event, lead) pairs over the events that may announce, less every
        // all-day event. An all-day event starts at midnight, so with "Skip all-day events" off (the default) each one
        // chimed and said "Offsite starts in 5 minutes." at 23:55 the night before (N-audit-1106-295). Skipped here, as
        // the join question and meeting.current already skip it, and left to the agenda and the next-event line, which
        // the filter setting still governs. One method for the due loop and the hold log, so a hold is never logged
        // for an all-day event the loop would not announce.
        private IReadOnlyList<DueReminder> DueLeads(IReadOnlyList<CalendarEvent> events, DateTimeOffset now)
        {
            var timed = new List<CalendarEvent>();
            foreach (CalendarEvent e in Schedulable(events))
                if (!e.AllDay) timed.Add(e);
            return ReminderScheduler.DueNowMulti(timed, now, Leads(), _fired);
        }

        // Whether an event is announced at all: a single gate used by scheduling, the agenda, and "next
        // upcoming" so all three agree. Response status comes from Outlook and from a local file's "status" field
        // (LocalJsonSource); an .ics feed doesn't carry "my" status and Zoom never says declined, so skip-declined is a
        // no-op for those, which is the correct, safe default. The setting's label names both sources that can say
        // declined; until 1.3.1 it said "Outlook only" while a local file's declined rows were skipped too
        // (N-bd-w2-reminder-1-01).
        private bool PassesFilter(CalendarEvent e)
        {
            if (e == null) return false;
            if (_settings.GetBool("skipDeclined", true) &&
                string.Equals(e.ResponseStatus, "declined", StringComparison.OrdinalIgnoreCase)) return false;
            if (_settings.GetBool("skipAllDay", false) && e.AllDay) return false;
            return true;
        }

        // --- shared-context publish (meeting.current, for the Remembrance module) ---------------------

        private const string MeetingContextKey = "meeting.current";
        private string _lastMeetingJson = "";

        // Publish the ongoing / about-to-start meeting to the host's shared-context channel, so another module
        // (Remembrance) can name a recording and seed its attendance from the calendar. Publishes only on change.
        private void PublishMeetingContext(DateTimeOffset now, IReadOnlyList<CalendarEvent> events)
        {
            CalendarEvent current = CurrentMeeting(now, events);
            string json = current == null ? "" : SerializeMeeting(current);
            if (string.Equals(json, _lastMeetingJson, StringComparison.Ordinal)) return;
            _lastMeetingJson = json;
            try { _host.PublishContext(Id, MeetingContextKey, json); } catch { }
        }

        // The event happening now (or within five minutes of starting); the most recently started when several
        // overlap. Honours the announce filter, so a declined meeting is never published as "current". Not an
        // all-day event: a day off or an offsite is not a meeting to name a recording after, and since the Outlook
        // and Zoom windows keep an event until it ENDS (N-audit-1106-042) today's all-day event is in the feed all
        // day, where before 1.3.1 Outlook dropped it two minutes past midnight. The join question skips it the same way.
        private CalendarEvent CurrentMeeting(DateTimeOffset now, IReadOnlyList<CalendarEvent> events)
        {
            if (events == null) return null;
            CalendarEvent best = null;
            foreach (CalendarEvent e in events)
            {
                if (e == null || !PassesFilter(e) || e.AllDay) continue;
                DateTimeOffset end = e.End ?? e.Start.AddMinutes(60);
                if (now < e.Start.AddMinutes(-5) || now > end) continue;
                if (best == null || e.Start > best.Start) best = e;
            }
            return best;
        }

        private static string SerializeMeeting(CalendarEvent e)
        {
            try
            {
                var payload = new
                {
                    name = e.Title ?? "",
                    startUtc = e.Start.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
                    endUtc = e.End.HasValue ? e.End.Value.UtcDateTime.ToString("o", CultureInfo.InvariantCulture) : null,
                    location = e.Location ?? "",
                    attendees = (e.Attendees ?? new List<Attendee>())
                        .Select(a => new { name = a.Name ?? "", status = a.Status ?? "" }).ToArray(),
                };
                return JsonSerializer.Serialize(payload);
            }
            catch { return ""; }
        }

        // A spoken summary of what's left today across every calendar.
        private string AgendaText(DateTimeOffset now)
        {
            CalendarSnapshot snap = _lastSnapshot;
            var today = new List<CalendarEvent>();
            if (snap != null && snap.Events != null)
            {
                DateTimeOffset endOfDay = new DateTimeOffset(now.Year, now.Month, now.Day, 23, 59, 59, now.Offset);
                foreach (CalendarEvent e in snap.Events)
                {
                    if (e == null || !PassesFilter(e)) continue;
                    if (e.Start < now || e.Start > endOfDay) continue;
                    today.Add(e);
                }
            }
            today.Sort((a, b) => a.Start.CompareTo(b.Start));
            if (today.Count == 0) return "Nothing left on your calendar today.";

            int shown = Math.Min(today.Count, 6);
            var parts = new List<string>();
            for (int i = 0; i < shown; i++)
            {
                CalendarEvent e = today[i];
                string t = string.IsNullOrWhiteSpace(e.Title) ? "an event" : e.Title.Trim();
                parts.Add(t + " at " + e.Start.ToLocalTime().ToString("t", CultureInfo.CurrentCulture));
            }
            string more = today.Count > shown ? ", and " + (today.Count - shown) + " more" : "";
            string count = today.Count == 1 ? "1 event left today" : today.Count + " events left today";
            return "You have " + count + ": " + string.Join("; ", parts) + more + ".";
        }

        // Once a day, at the configured time, read the agenda. Skipped during quiet hours; marks the date so it
        // fires exactly once even across restarts. A late start after the time still gets the briefing that day.
        private void MaybeBriefing(DateTimeOffset now, bool quiet)
        {
            if (quiet) return;
            string todayKey;
            if (!BriefingDue(now, out todayKey)) return;
            _settings.Set("briefingLast", todayKey);
            SaveSettings("briefing stamp");
            _host.SayAll(AgendaText(now), null);
        }

        // The briefing's due rule on its own, so the hold log can ask it without stamping the day (F199).
        private bool BriefingDue(DateTimeOffset now, out string todayKey)
        {
            todayKey = null;
            if (!_settings.GetBool("briefingOn", false)) return false;
            int mins;
            // QuietHours' parser, the module's one HH:mm reader since F203: this had its own copy, which
            // accepted "+8:00" and "9: 5" while the quiet-hours fields beside it refused them.
            if (!QuietHours.TryParseTimeOfDay(_settings.Get("briefingTime", "08:00"), out mins)) return false;
            DateTimeOffset todayAt = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset).AddMinutes(mins);
            if (now < todayAt) return false;
            todayKey = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return !string.Equals(_settings.Get("briefingLast", ""), todayKey, StringComparison.Ordinal);
        }

        // --- typed personal reminders (independent of any calendar) -----------------------------------

        private List<PersonalReminder> LoadPersonal()
        {
            var list = new List<PersonalReminder>();
            string raw = _settings.Get("personal", "");
            if (string.IsNullOrEmpty(raw)) return list;
            foreach (string line in raw.Split('\n'))
            {
                PersonalReminder r = PersonalReminder.Decode(line.Trim());
                if (r != null) list.Add(r);
            }
            return list;
        }

        /// <summary>Encode and persist the personal list; false when the settings file could not be written, in
        /// which case the list is live in this handle, logged once and retried by the tick (RA-178).</summary>
        private bool SavePersonal(List<PersonalReminder> list)
        {
            _settings.Set("personal", string.Join("\n", list.Select(PersonalReminder.Encode)));
            return SaveSettings("personal reminders");
        }

        // Deliver any personal reminder that just came due: the personal chime, then (1.1.0) the Done / Snooze question on
        // the card by the clock. Dedup is the reminder's own LastFired stamp (bounded, unlike a global fired set) plus
        // the open-question map, so a question still on the card is not asked twice.
        //
        // Two passes. The first decides and persists -- a new occurrence's LastFired, written BEFORE anything is asked,
        // so a restart while its card is up finds it fired (a one-off is then asked once more, PersonalDue.LeftOpen;
        // a recurring one is simply not repeated). The second chimes and asks. An answer reloads the list and saves it
        // itself, and one can arrive inside AskAsync (a refusal), so nothing here saves after the asking starts.
        //
        // Without the questions service (a test host) a reminder is spoken and a one-off disabled at fire, as in 1.0.8.
        private void CheckPersonal(DateTimeOffset now)
        {
            List<PersonalReminder> list = LoadPersonal();
            if (list.Count == 0) return;
            SpeechStyle style = SpeechStyleSettings.ToStyle(_settings, "personal.");
            bool chime = _settings.GetBool("chime", true) && _settings.GetBool("personalChimeOn", true);
            string chimePath = _settings.Get("personalChime", "");
            bool asking = _questions != null;
            int room = asking ? QuestionRoom(now) : 0;
            var toAsk = new List<PersonalReminder>();
            bool changed = false;
            foreach (PersonalReminder r in list)
            {
                if (r == null || !r.Enabled) continue;
                if (asking && _personalAsks.ContainsKey(r.Id ?? "")) continue;
                string firedKey;
                PersonalDue due = PersonalDueNow(r, now, out firedKey);
                if (due == PersonalDue.None) continue;
                if (asking && toAsk.Count >= room) break;   // the host's limits: the rest wait, unmarked, for a later tick
                if (due == PersonalDue.Occurrence)
                {
                    r.LastFired = firedKey;
                    r.SnoozedUntil = null;
                    r.Unanswered = 0;
                    changed = true;
                }
                if (asking) { toAsk.Add(r); continue; }
                if (r.Kind == PersonalReminder.KindOnce) r.Enabled = false;
                r.SnoozedUntil = null;
                changed = true;
                if (chime) Chime.Play(_host, chimePath);
                _host.SayAll(FormatPersonal(r), style);
            }
            if (changed) SavePersonal(list);
            foreach (PersonalReminder r in toAsk)
            {
                if (chime) Chime.Play(_host, chimePath);
                AskPersonal(r, now);
            }
        }

        // The occurrence key a reminder would fire under right now, or false if it is not due. once: any time at
        // or after its moment (so a late start still delivers it). everyN: within 2 min of an interval boundary.
        // daily/weekdays: within 15 min of the time (forgives a slightly late tick or start, not hours).
        private static bool IsPersonalDue(PersonalReminder r, DateTimeOffset now, out string firedKey)
        {
            firedKey = null;
            switch (r.Kind)
            {
                case PersonalReminder.KindOnce:
                    if (now >= r.When) { firedKey = "once"; return true; }
                    return false;
                case PersonalReminder.KindEveryN:
                    if (r.IntervalMinutes <= 0) return false;
                    double since = (now - r.Anchor).TotalMinutes;
                    if (since < r.IntervalMinutes) return false;
                    long index = (long)(since / r.IntervalMinutes);
                    DateTimeOffset occ = r.Anchor.AddMinutes(index * (double)r.IntervalMinutes);
                    double d = (now - occ).TotalMinutes;
                    if (d >= 0 && d <= 2.0) { firedKey = "i" + index.ToString(CultureInfo.InvariantCulture); return true; }
                    return false;
                case PersonalReminder.KindDaily:
                case PersonalReminder.KindWeekdays:
                    if (r.Kind == PersonalReminder.KindWeekdays &&
                        (now.DayOfWeek == DayOfWeek.Saturday || now.DayOfWeek == DayOfWeek.Sunday)) return false;
                    DateTimeOffset todayAt = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, now.Offset).AddMinutes(r.TimeOfDayMinutes);
                    double dd = (now - todayAt).TotalMinutes;
                    if (dd >= 0 && dd <= 15.0) { firedKey = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); return true; }
                    return false;
            }
            return false;
        }

        private static string FormatPersonal(PersonalReminder r)
        {
            string t = string.IsNullOrWhiteSpace(r.Text) ? "reminder" : r.Text.Trim();
            return "Reminder: " + t;
        }

        private ListCard BuildPersonalListCard()
        {
            return new ListCard
            {
                Title = "Personal reminders",
                EmptyHint = "No personal reminders yet. Use “Add a reminder…” below.",
                LoadItems = () =>
                {
                    var items = new List<ListItem>();
                    foreach (PersonalReminder r in LoadPersonal())
                        items.Add(new ListItem { Id = r.Id, Label = r.Text, Detail = r.ScheduleSummary() + SnoozeNote(r), Checked = r.Enabled });
                    return items;
                },
                SetChecked = (id, on) => TogglePersonal(id, on),
                Actions = new[]
                {
                    new PaneAction
                    {
                        Label = "Add a reminder…",
                        ReloadPaneAfter = true,
                        InvokeAsync = () => System.Threading.Tasks.Task.FromResult(AddPersonalReminder()),
                    },
                    new PaneAction
                    {
                        Label = "Remove disabled",
                        ReloadPaneAfter = true,
                        InvokeAsync = () => System.Threading.Tasks.Task.FromResult(RemoveDisabledPersonal()),
                    },
                },
            };
        }

        // Ticking a reminder back on starts it afresh (1.1.0): no snooze left over from before, and a one-off marked
        // missed gets its one unanswered snooze back. A fired one-off ticked on is asked at once (PersonalDue.LeftOpen),
        // which is what ticking a missed reminder means; in 1.0.8 the box did nothing for one that had fired.
        private void TogglePersonal(string id, bool on)
        {
            List<PersonalReminder> list = LoadPersonal();
            bool changed = false;
            foreach (PersonalReminder r in list)
            {
                if (r == null || r.Id != id || r.Enabled == on) continue;
                r.Enabled = on;
                if (on) { r.SnoozedUntil = null; r.Unanswered = 0; }
                changed = true;
            }
            if (changed) SavePersonal(list);
        }

        // ", snoozed until 10:40" on the pane's list, so a reminder that went quiet says why.
        private static string SnoozeNote(PersonalReminder r)
        {
            if (r == null || !r.Enabled || !r.SnoozedUntil.HasValue) return "";
            return ", snoozed until " + r.SnoozedUntil.Value.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        }

        private string AddPersonalReminder()
        {
            try
            {
                string input;
                if (!PromptDialog.Show("Add a reminder",
                        "Type a schedule then the text.\r\nExamples:  daily 09:00 Standup   |   every 60m Stretch   |   in 30m Pizza   |   weekdays 17:00 Log off   |   2026-09-01 14:00 Dentist",
                        "", out input))
                    return "No reminder added.";
                PersonalReminder r;
                string err;
                if (!PersonalReminderParser.TryParse(input, DateTimeOffset.Now, out r, out err))
                    return "✗ " + err;
                List<PersonalReminder> list = LoadPersonal();
                list.Add(r);
                string added = r.Text + " (" + r.ScheduleSummary() + ")";
                return SavePersonal(list)
                    ? "✓ added: " + added
                    : "✗ added, not saved: " + added + " is live until a restart; the settings file could not be written (see the log). The tick retries.";
            }
            catch (Exception ex)
            {
                return "✗ " + ex.Message;
            }
        }

        private string RemoveDisabledPersonal()
        {
            List<PersonalReminder> list = LoadPersonal();
            int before = list.Count;
            List<PersonalReminder> kept = list.Where(r => r != null && r.Enabled).ToList();
            if (kept.Count == before) return "Nothing to remove (no disabled reminders).";
            string removed = (before - kept.Count).ToString(CultureInfo.InvariantCulture) + " disabled reminder(s)";
            return SavePersonal(kept)
                ? "✓ removed " + removed + "."
                : "✗ removed " + removed + ", not saved: they return at a restart unless a later write succeeds; the settings file could not be written (see the log). The tick retries.";
        }

        private string StatusLine()
        {
            CalendarSnapshot snap = _lastSnapshot;
            if (snap == null) return "Not checked yet.";
            int count = snap.Events != null ? snap.Events.Count : 0;
            string updated = snap.Updated != null ? ", updated " + snap.Updated.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "";
            CalendarEvent next = NextUpcoming();
            string nextText = next != null
                ? "; next: " + (string.IsNullOrWhiteSpace(next.Title) ? "an event" : next.Title.Trim())
                    + " at " + next.Start.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
                : "; nothing upcoming";
            string src = _source != null ? _source.Name + ": " : "";
            string prefix = string.IsNullOrEmpty(snap.Error) ? "✓ " : "⚠ ";
            string err = string.IsNullOrEmpty(snap.Error) ? "" : " [" + snap.Error + "]";
            return prefix + src + count + " event(s)" + updated + nextText + err;
        }

        private CalendarEvent NextUpcoming()
        {
            CalendarSnapshot snap = _lastSnapshot;
            if (snap == null || snap.Events == null) return null;
            DateTimeOffset now = DateTimeOffset.Now;
            return snap.Events.Where(e => e != null && PassesFilter(e) && e.Start > now).OrderBy(e => e.Start).FirstOrDefault();
        }

        // --- fired-id persistence (bounded to the current feed in CheckDue) ---------------------------

        private void LoadFired()
        {
            string raw = _settings.Get("fired", "");
            if (string.IsNullOrEmpty(raw)) return;
            foreach (string id in raw.Split('\n'))
                if (!string.IsNullOrWhiteSpace(id)) _fired.Add(id.Trim());
        }

        /// <summary>
        /// Drop fired ids whose EVENT no longer appears in the feed, but ONLY where the feed is a trustworthy
        /// view of the calendar, judged PER SLOT. Returns true when anything was removed.
        ///
        /// This used to prune unconditionally, before any look at snap.Error, and that undid the one promise
        /// this module's header makes: "remembers which fired so a restart never re-nags".
        ///
        /// An empty feed is ROUTINE here, not exceptional. CachingCalendarSource.Fetch captures _cache under
        /// its lock BEFORE kicking the background refresh, so the FIRST call always returns no events with
        /// Error = "Loading the calendar…", and Init calls CheckDue directly, so that first call happens on
        /// every single launch.
        ///
        /// The failure that follows: a 10:00 meeting with a 15-minute lead fires at 09:45 and "cal1|uid@15"
        /// is saved. Restart at 09:50. Init, CheckDue, empty feed, the whole set wiped and written to disk.
        /// Twenty seconds later the feed loads, `now` is still inside DueNowMulti's [start-15, start+1] window,
        /// and the same meeting announces again with chime, animation and bubble.
        ///
        /// 1.0.3 gated the whole prune on the combined Error and argued the skip could not leak "because the
        /// set only GROWS when an event fires, and firing needs events". True of one source; false of the
        /// aggregate, which sets Error whenever ANY slot fails and still fires the healthy slots' events -- by
        /// design. A Local Outlook slot on a box where Outlook is closed, a URL slot left blank, a file slot on
        /// a share only reachable on VPN: each keeps the combined Error set for good, and the healthy slot
        /// beside it added an id per reminder per lead that nothing ever removed, persisted and reloaded at
        /// every launch and rewritten in full on the UI thread at every fire (F204). So the prune judges each
        /// id by ITS slot's health, which the aggregate carries on the snapshot: an id whose slot fetched
        /// cleanly is dropped when its event is gone; an id whose slot errored or is still loading is kept,
        /// which is the 1.0.3 fix applied per slot (a slot serving last-good events behind an error counts as
        /// unvouched too, so a cancelled meeting is never mistaken for a stale one); an id no configured slot
        /// claims -- a legacy pre-1.3.0 id, or a slot since turned Off -- is dropped, as it was whenever the
        /// aggregate was healthy. A snapshot with no per-slot health prunes nothing: nothing in it can vouch for
        /// an id (RA-177).
        ///
        /// One exception to "an unvouched id is kept", for the Zoom slot only (N-audit-1106-043): an id of that slot
        /// whose event is not in this feed and whose start minute, which the Zoom spelling carries
        /// (<see cref="ZoomMeetingsSource.EventId"/>), is more than <see cref="SpentZoomMarkAge"/> before
        /// <paramref name="now"/> is dropped even while the slot errors. The keep rule left F204 open there: Zoom sits in
        /// a steady warning for as long as a series' occurrences cannot be read, and an error for as long as it is
        /// signed out, while MirrorTwinFired adds a cal5 mark for every calendar meeting with a Zoom link, so the set grew
        /// by one id per lead per such meeting for good. The age makes it safe without the slot's word: an id that
        /// spells its start minute can only be due up to three minutes past that start (a lead's one-minute grace,
        /// the join question's window), so a mark a day past it can never stop anything again. Only the Zoom slot,
        /// because only there is the spelling the source's own; another slot's id is whatever its feed calls the
        /// event. An id still in the feed (a twin, or the alias of a calendar copy still there) is kept, or the
        /// mirror would put it back each tick and the tick would rewrite the settings file each time.
        /// </summary>
        internal static bool PruneFiredAgainstFeed(CalendarSnapshot snap, HashSet<string> fired, DateTimeOffset now)
        {
            if (snap == null || fired == null || fired.Count == 0) return false;

            IReadOnlyList<CalendarEvent> events =
                snap.Events ?? (IReadOnlyList<CalendarEvent>)Array.Empty<CalendarEvent>();
            // Fired ids are "<eventId>@<lead>", so compare on the event-id part.
            var feedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (CalendarEvent e in events) if (e != null && e.Id != null) feedIds.Add(e.Id);
            // A Zoom copy the aggregate left out beside a calendar's copy is still in its slot's calendar: not shown
            // twice is not cancelled, and pruning its marks would let it fire again the moment the copies part (1.3.0).
            if (snap.Twins != null) foreach (string twin in snap.Twins.Keys) feedIds.Add(twin);
            // Likewise the id the Zoom slot gives (or would give) a calendar meeting that carries a Zoom link: the mark
            // MirrorTwinFired keeps there belongs to the calendar copy, and lives as long as that copy does.
            foreach (string alias in ZoomAliasPairs(snap).Values) feedIds.Add(alias);

            Dictionary<string, bool> slots = snap.SlotHealthy;
            if (slots == null)
            {
                // No per-slot health means no slot can vouch for an id, and the F204 rule for an unvouched id is
                // to keep it. The shipped source is always the aggregate, which always fills SlotHealthy, so this
                // is a test double's or a future source's snapshot, never production's. The 1.0.3 whole-snapshot
                // rule (prune everything when Error is empty) stood here through 1.0.7 and its six self-test
                // snapshots were its only callers: they pinned a path the shipped prune never ran, so a guard
                // that broke the per-slot branch for an empty feed passed the suite (RA-177, shown by mutation).
                // Those checks now run through a one-slot aggregate, and this branch prunes nothing.
                return false;
            }
            string zoomSlot = SlotId(ZoomSlot);
            return fired.RemoveWhere(id =>
            {
                string slot = SlotOf(id);
                bool healthy;
                if (slot == null || !slots.TryGetValue(slot, out healthy)) return true;   // no slot claims it; none can re-fire it
                string eventId = ReminderScheduler.EventIdOf(id);
                if (!healthy)                                                             // errored or loading: cannot vouch, keep,
                    return string.Equals(slot, zoomSlot, StringComparison.Ordinal)        // unless a Zoom mark long spent (043)
                        && !feedIds.Contains(eventId) && IsSpentZoomMark(eventId, now);
                return !feedIds.Contains(eventId);
            }) > 0;
        }

        /// <summary>The slot an aggregate id belongs to: "cal1" of "cal1|uid@15". Slot ids never contain '|', so
        /// the first one is the boundary whatever the event id holds. Null when there is none.</summary>
        internal static string SlotOf(string firedId)
        {
            if (string.IsNullOrEmpty(firedId)) return null;
            int bar = firedId.IndexOf('|');
            return bar < 0 ? null : firedId.Substring(0, bar);
        }

        private bool SaveFired()
        {
            _settings.Set("fired", string.Join("\n", _fired));
            return SaveSettings("fired reminders");
        }

        // --- settings writes outside the pane's Apply (RA-178) ----------------------------------------
        // Five writes happen outside Apply -- the fired set, the personal list, the briefing stamp, a chime pick
        // and the migration marker -- and every one of them ignored Save()'s false. The host's Save writes through
        // AtomicFile.TryWriteAllText under one lock per settings path (CompanionHost.ModuleSettings) and returns false
        // when the write fails, so a settings.json a backup agent holds for a few seconds fails it: "Add a reminder" and "Browse for a chime" answered ✓ over an
        // unsaved edit, and a restart with no later successful save re-fired the ids still in their lead window
        // and re-fired a once-only personal reminder, the F199 commitments lost after all. Now one latch: the
        // first failure is logged, the tick retries (the module keeps ONE handle, so under the shipped host the
        // dictionary still holds every unsaved value and one Save persists them all; ModuleKit's fake shows the
        // disk instead, by its recorded decision, so the self-test seeds and reads the disk), the recovery is
        // logged once, and the three status lines say what was not saved. The pane's own Apply already returned
        // Save()'s bool to the host, which shows it.
        private bool _saveFailureLogged;
        private bool _savePending;

        /// <summary>Whether a settings write failed and no write has succeeded since; the tick retries on it.
        /// Internal for the self-test.</summary>
        internal bool SavePending { get { return _savePending; } }

        private bool SaveSettings(string what)
        {
            bool ok;
            try { ok = _settings.Save(); } catch { ok = false; }
            if (ok)
            {
                _savePending = false;
                if (_saveFailureLogged)
                {
                    _saveFailureLogged = false;
                    try { _host.Log(Id, "settings saved again (" + what + ")"); } catch { }
                }
                return true;
            }
            _savePending = true;
            if (!_saveFailureLogged)
            {
                _saveFailureLogged = true;
                try
                {
                    _host.Log(Id, "settings could not be saved (" + what + "); fired reminders, personal reminders, "
                        + "the briefing stamp and chime picks stay unsaved until a later write succeeds; the tick retries");
                }
                catch { }
            }
            return false;
        }

        // --- self-test -------------------------------------------------------------------------------

        /// <summary>
        /// Run by the app's convention flag: <c>DesktopAICompanion.exe --module-selftest=reminder</c>, which loads this
        /// module through the REAL loader and calls this by reflection.
        ///
        /// This is the single entry point, and it exists because six pure helpers here already HAD internal
        /// checks that nothing ever ran -- they were exercised once from a throwaway console and then left
        /// unwired, which is indistinguishable from having no tests at all. They are aggregated here so the
        /// gate runs them on every change.
        ///
        /// Covers pure logic, the caching sources through test doubles, the module's own tick through
        /// ModuleKit's RecordingHost, the .ics download's bounds against a loopback server and the .ics PARSE
        /// against an embedded feed (IcsUrlSource.SelfCheck, F190). The WinForms timer's firing, the Outlook
        /// COM path and a real network are not reachable here: they need a message loop, a running Outlook and
        /// a feed host respectively.
        /// </summary>
        public static bool SelfTest(out string detail)
        {
            var sb = new System.Text.StringBuilder();
            bool ok = true;

            // The pure helpers' own checks: six that existed and were never run, plus the ICS parser's (F190).
            var suites = new[]
            {
                new { Name = "QuietHours", Run = (SelfCheckDelegate)QuietHours.SelfCheck },
                new { Name = "ReminderScheduler", Run = (SelfCheckDelegate)ReminderScheduler.SelfCheck },
                new { Name = "AggregateCalendarSource", Run = (SelfCheckDelegate)AggregateCalendarSource.SelfCheck },
                new { Name = "MeetingLinkDetector", Run = (SelfCheckDelegate)MeetingLinkDetector.SelfCheck },
                new { Name = "PersonalReminder", Run = (SelfCheckDelegate)PersonalReminder.SelfCheck },
                new { Name = "PersonalReminderParser", Run = (SelfCheckDelegate)PersonalReminderParser.SelfCheck },
                new { Name = "IcsUrlSource", Run = (SelfCheckDelegate)IcsUrlSource.SelfCheck },
                new { Name = "OutlookComSource", Run = (SelfCheckDelegate)OutlookComSource.SelfCheck },
            };

            foreach (var suite in suites)
            {
                string suiteDetail;
                bool suiteOk;
                try { suiteOk = suite.Run(out suiteDetail); }
                catch (Exception ex) { suiteOk = false; suiteDetail = ex.GetType().Name + ": " + ex.Message; }
                sb.AppendLine((suiteOk ? "PASS: " : "FAIL: ") + suite.Name);
                if (!string.IsNullOrWhiteSpace(suiteDetail))
                    foreach (string line in suiteDetail.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'))
                        sb.AppendLine("    " + line);
                if (!suiteOk) ok = false;
            }

            // The 1.7.0 reaction: the candidate list the module hands to IHost.PlayAnimationAll.
            Action<string, bool> check = (name, condition) =>
            {
                sb.AppendLine((condition ? "PASS: " : "FAIL: ") + name);
                if (!condition) ok = false;
            };

            // Whether Teams or Zoom holds the microphone (shared/MeetingApps, linked into this payload beside
            // Remembrance's), run here so the copy this module ships is the copy proven. The join question withdraws
            // itself on it (1.1.0).
            try { DesktopAICompanion.MeetingApps.MeetingAppMicrophoneSelfCheck.Run(check); }
            catch (Exception ex) { check("meetingapps: the self-check ran to the end (" + ex.GetType().Name + ")", false); }
            // Join & record (1.2.0): the handshake with Remembrance, the copy this payload ships.
            try { DesktopAICompanion.MeetingApps.RecordingHandshake.SelfCheck(check); }
            catch (Exception ex) { check("join & record: the handshake self-check ran to the end (" + ex.GetType().Name + ")", false); }

            // The one slot lookup the four per-slot helpers share (F198): every slot id maps to its index, and
            // null, blank, an out-of-range slot, a foreign id and a case variant all map to 0, which the helpers
            // read as "the default".
            bool slotMap = true;
            for (int slotNumber = 1; slotNumber <= MaxSlots; slotNumber++)
                slotMap &= SlotIndex(SlotId(slotNumber)) == slotNumber;
            check("every slot id maps to its index and nothing else maps at all",
                slotMap && SlotIndex(null) == 0 && SlotIndex("") == 0 &&
                SlotIndex(SlotId(MaxSlots + 1)) == 0 && SlotIndex("foo") == 0 && SlotIndex("CAL1") == 0);

            // ---- A RESTART MUST NOT RE-NAG ----
            // The fired set used to be pruned against the feed unconditionally, before any look at
            // snap.Error. An empty feed is routine here: CachingCalendarSource.Fetch captures its cache
            // BEFORE kicking the background refresh, so the first call of every launch returns no events with
            // Error set, and Init calls CheckDue directly. The set was therefore wiped and written to disk on
            // every start, and a meeting still inside its lead window announced a second time.
            // Through a ONE-SLOT aggregate, the shape the shipped prune always sees. These six drove hand-built
            // snapshots with no per-slot health until the Phase 8 burn-down, and that reached only the null-health
            // branch: production fetches through AggregateCalendarSource, which always fills SlotHealthy, so a
            // guard that broke the per-slot prune for an empty feed (`if (feedIds.Count == 0) return false;`)
            // passed every one of them (RA-177, shown by mutation before the move). The aggregate prefixes each
            // event id with its slot, so the stub events carry the bare id.
            Func<string, CalendarEvent[], CalendarSnapshot> snapOf = (err, evs) =>
                new AggregateCalendarSource(new[]
                {
                    new AggregateCalendarSource.Slot
                    {
                        Id = "cal1", Label = "Home",
                        Source = new AggregateCalendarSource.StubSource(evs, string.IsNullOrEmpty(err) ? null : err),
                    },
                }).Fetch();
            // The prune's clock. These ids carry no start minute, so nothing here is aged out; any instant serves.
            var pruneAt = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
            Func<HashSet<string>> firedOf = () =>
                new HashSet<string>(new[] { "cal1|uid@15", "cal1|other@5" }, StringComparer.Ordinal);

            // The exact shape of the first tick of every launch.
            HashSet<string> f1 = firedOf();
            bool pruned1 = PruneFiredAgainstFeed(
                snapOf("Loading the calendar…", Array.Empty<CalendarEvent>()), f1, pruneAt);
            check("a still-loading feed prunes nothing (pruned=" + pruned1 + " count=" + f1.Count + ")", !pruned1 && f1.Count == 2);

            // A feed that failed outright, for the same reason: this is not evidence the calendar is empty.
            HashSet<string> f2 = firedOf();
            PruneFiredAgainstFeed(snapOf("the server said 503", Array.Empty<CalendarEvent>()), f2, pruneAt);
            check("a failed feed prunes nothing", f2.Count == 2);

            // A PARTIAL failure still carries the healthy slot's events, and the FAILED slot's ids must survive:
            // its error means that slot could not be seen, not that its events were cancelled. Two slots, so the
            // partial shape is real; the healthy slot's own pruning beside it is the F204 block further down.
            var f3 = new HashSet<string>(new[] { "cal1|uid@15", "cal2|other@5" }, StringComparer.Ordinal);
            PruneFiredAgainstFeed(new AggregateCalendarSource(new[]
            {
                new AggregateCalendarSource.Slot
                {
                    Id = "cal1", Label = "Home",
                    Source = new AggregateCalendarSource.StubSource(new[] { new CalendarEvent { Id = "uid" } }, null),
                },
                new AggregateCalendarSource.Slot
                {
                    Id = "cal2", Label = "Work",
                    Source = new AggregateCalendarSource.StubSource(Array.Empty<CalendarEvent>(), "unreachable"),
                },
            }).Fetch(), f3, pruneAt);
            check("a partial failure keeps ids the failed slot cannot vouch for", f3.Count == 2);

            // And the case the prune EXISTS for still works, or this would be a fix that removed the feature.
            HashSet<string> f4 = firedOf();
            bool pruned4 = PruneFiredAgainstFeed(
                snapOf("", new[] { new CalendarEvent { Id = "uid" } }), f4, pruneAt);
            check("a loaded feed still drops an id whose event is gone",
                pruned4 && f4.Count == 1 && f4.Contains("cal1|uid@15"));

            // A calendar that loaded and is genuinely empty: every id is stale and all of them go.
            HashSet<string> f5 = firedOf();
            check("a loaded but empty calendar drops everything",
                PruneFiredAgainstFeed(snapOf("", Array.Empty<CalendarEvent>()), f5, pruneAt) && f5.Count == 0);

            // Nothing to do is not a change, or CheckDue would write the settings file on every tick.
            check("an unchanged set reports no change",
                !PruneFiredAgainstFeed(snapOf("", new[] { new CalendarEvent { Id = "uid" },
                                                          new CalendarEvent { Id = "other" } }), firedOf(), pruneAt));

            // A snapshot with no per-slot health at all -- no shipped source produces one -- prunes nothing,
            // whatever its Error says: nothing in it can vouch for an id (RA-177).
            HashSet<string> f6 = firedOf();
            check("a snapshot without per-slot health prunes nothing, even a healthy-looking one",
                !PruneFiredAgainstFeed(new CalendarSnapshot { Events = Array.Empty<CalendarEvent>(), Error = null }, f6, pruneAt) && f6.Count == 2);

            IReadOnlyList<string> defaults = ParseAnimationCandidates(DefaultReactAnimations);
            // PROPERTIES, NOT THE LITERAL STRING. These three used to assert Count == 4,
            // [0] == "boing" and [3] == "flower", which tested the string rather than anything about
            // behaviour -- so raising the list's coverage from 35/54 to 43/54 reddened the gate for
            // no reason connected to what the module does.
            check("the default reaction list parses to several candidates", defaults.Count >= 4);
            bool headInOrder = defaults.Count >= HistoricalReactAnimations.Length;
            if (headInOrder)
            {
                for (int i = 0; i < HistoricalReactAnimations.Length; i++)
                    if (defaults[i] != HistoricalReactAnimations[i]) headInOrder = false;
            }
            // The behaviour-preservation property: a companion that already reacted must keep playing
            // the same animation. A reorder is the plausible edit here, because sorting the list by
            // corpus frequency would look like an improvement.
            check("WITNESS the historical four still lead, in order, so an already-reacting companion is unchanged",
                headInOrder);
            check("there is a fallback beyond the historical four, for the companions that defined none of them",
                defaults.Count > HistoricalReactAnimations.Length);
            bool noReserved = true;
            string reservedOffender = "";
            foreach (string c in defaults)
                foreach (string reserved in ReservedLifecycleAnimations)
                    if (string.Equals(c, reserved, StringComparison.OrdinalIgnoreCase))
                    { noReserved = false; reservedOffender = c; }
            check("no reserved lifecycle animation is offered as a reaction" +
                (noReserved ? "" : " -- it offers '" + reservedOffender + "'"), noReserved);
            check("whitespace and empty entries are dropped",
                ParseAnimationCandidates(" jump , , run ,").Count == 2);
            check("duplicates are collapsed case-insensitively",
                ParseAnimationCandidates("jump,JUMP,Jump").Count == 1);
            check("a blank list yields no candidates, so the reaction is a no-op",
                ParseAnimationCandidates("   ").Count == 0);
            check("a null list yields no candidates", ParseAnimationCandidates(null).Count == 0);

            // ---- the feed survives a failure, and a local file is not read on the caller's thread ----
            // CALENDAR-FEED.md has always claimed "a parse failure is non-fatal, the companion keeps the
            // last good feed". It was true only of a fetch that THREW; a subclass returning an error
            // snapshot, which is what FetchCore's own doc comment tells them to do, blanked the feed.
            var retention = new FeedRetentionProbe();
            var monday = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
            retention.Next = new CalendarSnapshot
            {
                Events = new List<CalendarEvent> { new CalendarEvent { Id = "a", Title = "Standup", Start = monday } },
            };
            CalendarSnapshot settled = WaitForFeed(retention, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error == null && snap.Events != null && snap.Events.Count == 1;
            });
            check("a caching source serves its events once the background fetch lands",
                settled != null);

            retention.Next = new CalendarSnapshot { Events = Array.Empty<CalendarEvent>(), Error = "the share went away" };
            CalendarSnapshot failed = WaitForFeed(retention, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error != null;
            });
            check("a failed refresh keeps the last good feed instead of blanking it",
                failed != null && failed.Events != null && failed.Events.Count == 1);
            check("...and still reports the error, so nothing treats the stale feed as fresh",
                failed != null && failed.Error == "the share went away");

            // WITNESS: an error snapshot that brought events of its OWN keeps them. The restore is a
            // fallback for a blank, not an override.
            retention.Next = new CalendarSnapshot
            {
                Events = new List<CalendarEvent>
                {
                    new CalendarEvent { Id = "b", Title = "Partial", Start = monday },
                    new CalendarEvent { Id = "c", Title = "Partial two", Start = monday },
                },
                Error = "partial",
            };
            CalendarSnapshot partial = WaitForFeed(retention, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error == "partial";
            });
            check("WITNESS an error snapshot carrying its own events keeps them, not the last good one",
                partial != null && partial.Events != null && partial.Events.Count == 2);

            // And the reason LocalJsonSource was moved onto that base at all: it used to read the file on
            // the UI thread every 20 seconds, and CALENDAR-FEED.md describes the path as a work-side
            // exporter's output -- in practice a share, which blocks on the SMB timeout when the VPN drops.
            // A first Fetch that answers with events is a first Fetch that read the disk synchronously.
            string probeDirectory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "dp-reminder-feed-" + Guid.NewGuid().ToString("N"));
            try
            {
                System.IO.Directory.CreateDirectory(probeDirectory);
                string feedPath = System.IO.Path.Combine(probeDirectory, "feed.json");
                System.IO.File.WriteAllText(feedPath,
                    "{\"events\":[{\"id\":\"a\",\"title\":\"Standup\",\"start\":\"2026-01-05T09:00:00+00:00\"}]}");
                var local = new LocalJsonSource(delegate { return feedPath; });
                CalendarSnapshot firstTick = local.Fetch();
                check("a local feed is not read on the caller's thread (the first tick answers 'reading…')",
                    firstTick != null && firstTick.Error != null &&
                    firstTick.Events != null && firstTick.Events.Count == 0);
                CalendarSnapshot arrived = WaitForFeed(local, delegate(CalendarSnapshot snap)
                {
                    return snap != null && snap.Error == null && snap.Events != null && snap.Events.Count == 1;
                });
                check("...and the events arrive once the background read lands",
                    arrived != null && arrived.Events[0].Id == "a");

                // ---- a feed object with no usable "events" array is a failed read, not an empty calendar ----
                // CALENDAR-FEED.md makes events[] required. An object without it, with "events": null, or with one
                // object where the array belongs (what `@{events=$x} | ConvertTo-Json` writes when the pipeline held
                // nothing or exactly one result) landed as a healthy empty snapshot: it replaced the last good list,
                // the aggregate marked the slot healthy, PruneFiredAgainstFeed dropped the slot's fired ids, and the
                // events announced again when the exporter wrote them back (codexA F-A1). Each shape must land as an
                // error that keeps the last good events and the slot's fired ids, through a real one-slot aggregate.
                var feedSlot = new AggregateCalendarSource(new[]
                {
                    new AggregateCalendarSource.Slot { Id = "cal1", Label = "Work", Source = local },
                });
                var unusable = new List<string>();
                foreach (string shape in new[]
                {
                    "{\"updated\":\"2026-01-05T08:00:00+00:00\"}",
                    "{\"updated\":\"2026-01-05T08:00:00+00:00\",\"events\":null}",
                    "{\"events\":{\"id\":\"b\",\"title\":\"Retro\",\"start\":\"2026-01-05T10:00:00+00:00\"}}",
                })
                {
                    CalendarSnapshot landed = LandFeed(local, feedPath, shape);
                    var marks = new HashSet<string>(new[] { "cal1|a@15" }, StringComparer.Ordinal);
                    PruneFiredAgainstFeed(feedSlot.Fetch(), marks, monday);
                    if (landed == null || string.IsNullOrEmpty(landed.Error) || landed.Events == null || landed.Events.Count != 1
                        || landed.Events[0].Id != "a" || !marks.Contains("cal1|a@15"))
                        unusable.Add(shape);
                }
                check("a feed object with no events array (absent, null or one object) is an error that keeps the last good events and fired ids"
                    + (unusable.Count == 0 ? "" : " -- served as a healthy calendar: " + string.Join(" | ", unusable)),
                    unusable.Count == 0);
                CalendarSnapshot cleared = LandFeed(local, feedPath, "{\"updated\":\"2026-01-05T08:00:00+00:00\",\"events\":[]}");
                check("...while an explicit empty events array is a healthy empty calendar",
                    cleared != null && cleared.Error == null && cleared.Events != null && cleared.Events.Count == 0);
            }
            finally
            {
                try { System.IO.Directory.Delete(probeDirectory, true); } catch { }
            }

            // ---- the read happens OFF the calling thread, asserted on the THREAD ----
            // The first-tick check above pins that LocalJsonSource answers the loading snapshot first. It
            // does NOT pin where the read runs: Fetch captures the (null) cache BEFORE it kicks the refresh
            // and returns what it captured, so an inline DoRefresh -- the synchronous SMB read on the UI
            // thread that 1.0.4 exists to prevent -- passes it (F205). This probe records the thread
            // FetchCore runs on and holds the read open on a gate: Fetch must return while the read is
            // still in progress, and the read must have run on a different thread. The gate is released in
            // a finally with a bounded wait behind it, so a failed assertion costs seconds, not a hang.
            var threadProbe = new ThreadRecordingProbe();
            try
            {
                int callerThread = Environment.CurrentManagedThreadId;
                CalendarSnapshot ticked = threadProbe.Fetch();
                check("Fetch returns before the read completes (the read is not on the caller's thread)",
                    ticked != null && !threadProbe.Completed);
                bool started = System.Threading.SpinWait.SpinUntil(
                    delegate { return threadProbe.Started; }, TimeSpan.FromSeconds(3));
                check("WITNESS the background read did start", started);
                check("the read ran on a different thread from the caller",
                    started && threadProbe.FetchThreadId != 0 && threadProbe.FetchThreadId != callerThread);
                check("IsRefreshing answers true while the read is in flight", ticked != null && threadProbe.IsRefreshing);
            }
            finally
            {
                threadProbe.Gate.Set();
            }
            check("...and false once it has landed",
                System.Threading.SpinWait.SpinUntil(delegate { return !threadProbe.IsRefreshing; }, TimeSpan.FromSeconds(10)));

            // ---- a refresh that never returns (F186) ----
            // The latch was one bool cleared only when DoRefresh finished, so a FetchCore that blocked for
            // good -- Outlook's Object Model Guard prompt, a hung Outlook, a body the server never finishes --
            // froze the slot: every later Fetch saw "already refreshing", served the old cache with no error,
            // and never kicked again. This probe blocks each attempt behind its own gate, so the test chooses
            // which attempt returns first.
            var stalled = new StallingProbe();
            try
            {
                // The spin bounds are generous (10 s) because they only matter when something is wrong; the
                // sleeps are what the deadline is measured against, and more time under load only helps them.
                CalendarSnapshot firstStalled = stalled.Fetch();
                bool attemptOne = System.Threading.SpinWait.SpinUntil(delegate { return stalled.Starts == 1; }, TimeSpan.FromSeconds(10));
                check("WITNESS the first refresh attempt started and is in flight",
                    attemptOne && stalled.IsRefreshing && firstStalled != null && firstStalled.Error != null);
                System.Threading.Thread.Sleep(350);   // past the probe's 150 ms deadline
                CalendarSnapshot overdue = stalled.Fetch();
                check("a refresh that outlives its deadline is reported on the served snapshot",
                    overdue != null && overdue.Error != null && overdue.Error.Contains("has not completed"));
                bool attemptTwo = System.Threading.SpinWait.SpinUntil(delegate { return stalled.Starts == 2; }, TimeSpan.FromSeconds(10));
                check("...and one more attempt is started while the first stays parked",
                    attemptTwo && stalled.OutstandingRefreshes == 2);
                System.Threading.Thread.Sleep(350);
                stalled.Fetch();
                // Read what Fetch decided under its own lock, not what the pool has got round to starting: Starts
                // moves when the scheduled thread runs, and a fixed 50 ms grace sat below the scheduling latency
                // this machine shows under a harness load, so the cap mutation could pass here and be caught only
                // by the later steps (R-049). Starts is still asserted, after a bounded wait for the pool to catch
                // up with the count Fetch committed to.
                check("parked attempts are capped at " + CachingCalendarSource.MaximumOutstandingRefreshes
                      + ", so a hung source cannot gain a thread per deadline (" + stalled.OutstandingRefreshes + " outstanding)",
                      stalled.OutstandingRefreshes == CachingCalendarSource.MaximumOutstandingRefreshes);
                bool startsCaughtUp = System.Threading.SpinWait.SpinUntil(
                    delegate { return stalled.Starts >= stalled.OutstandingRefreshes; }, TimeSpan.FromSeconds(10));
                check("WITNESS every attempt Fetch committed to did start, and no other",
                      startsCaughtUp && stalled.Starts == CachingCalendarSource.MaximumOutstandingRefreshes);
                CalendarSnapshot stillStalled = stalled.Fetch();
                check("WITNESS the stall stays reported while nothing has landed",
                    stillStalled != null && stillStalled.Error != null && stillStalled.Error.Contains("has not completed"));

                // The RETRY lands first: it is the newest attempt, so it is served and the report clears.
                stalled.Gates[2].Set();
                bool landed = System.Threading.SpinWait.SpinUntil(delegate { return !stalled.IsRefreshing; }, TimeSpan.FromSeconds(10));
                CalendarSnapshot fresh = stalled.Fetch();
                check("once the retry lands its result is served and the stall report clears",
                    landed && fresh != null && fresh.Error == null && fresh.Events != null
                    && fresh.Events.Count == 1 && fresh.Events[0].Id == "attempt2");
                // Then the ABANDONED attempt returns, late. Its data predates what is being served.
                stalled.Gates[1].Set();
                bool drained = System.Threading.SpinWait.SpinUntil(delegate { return stalled.OutstandingRefreshes == 0; }, TimeSpan.FromSeconds(10));
                CalendarSnapshot after = stalled.Fetch();
                check("a result from the abandoned attempt, landing late, does not overwrite the newer one",
                    drained && after != null && after.Events != null && after.Events.Count == 1 && after.Events[0].Id == "attempt2");
            }
            finally
            {
                stalled.ReleaseAll();
            }

            // ---- the system clock moving does not stretch the interval or the deadline (N-audit-1106-291) ----
            // Both were differences of DateTimeOffset.UtcNow, so a clock set back stopped every feed refreshing, and hid
            // a hung refresh, for the size of the jump; a clock set forward reported a healthy refresh as stalled. The
            // probe's monotonic reading is the base's own plus a shift the test steps, and its wall clock is an instant
            // the test moves on its own, so each step below is "this much time passed while the clock moved that way".
            CheckClockChanges(check);

            // ---- the refresh key is computed on the caller's thread only (F192) ----
            // The getters behind RefreshKey read the module's settings store, a bare Dictionary the UI thread
            // writes on every Apply. LocalJsonSource and IcsUrlSource used to call RefreshKey() AGAIN inside
            // FetchCore, on the pool thread, although the base had the key in hand: it computed it in Fetch,
            // threaded it through StartRefresh into DoRefresh, and then called FetchCore without it.
            var keyProbe = new KeyThreadProbe();
            int keyCaller = Environment.CurrentManagedThreadId;
            CalendarSnapshot keyed = WaitForFeed(keyProbe, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error == null && snap.Events != null && snap.Events.Count == 1;
            });
            check("WITNESS the keyed source landed its fetch", keyed != null);
            check("the background fetch is handed the key the caller computed", keyProbe.KeyGiven == "the-configured-path");
            int[] keyThreads = keyProbe.KeyThreads;
            bool keyOnCallerOnly = keyThreads.Length > 0;
            foreach (int t in keyThreads) if (t != keyCaller) keyOnCallerOnly = false;
            check("RefreshKey(), which reads the settings, never ran off the caller's thread", keyOnCallerOnly);

            // ---- the file slot's interval sits below the tick (F191) ----
            // Equal to the tick, whether a tick counted as stale came down to timer lateness versus read
            // latency, so the file was re-read every tick on a fast disk and every other tick on a share.
            check("the local file interval sits below the module tick, so every tick kicks a re-read",
                new LocalJsonSource(delegate { return "unused"; }).RefreshInterval < TimeSpan.FromMilliseconds(TickMilliseconds));

            // ---- an .ics download is bounded in time and in size WHILE the body arrives (F189) ----
            // HttpClient.Timeout ends at the headers under ResponseHeadersRead and the body was then read with
            // no token, so a server that sent 200 and stalled held the fetch, and the slot's latch, for good;
            // and the 8 MiB cap was checked after the whole body had been buffered. Both against a loopback
            // server that behaves exactly that way; nothing real is contacted. The TEST is bounded too, so the
            // old shape fails an assertion here rather than hanging the suite.
            // A 3 s deadline, not a few hundred ms: on a loaded machine the client's request can take that long
            // to reach even a loopback server, and a deadline that fires before the headers went out throws the
            // same TimeoutException while proving nothing about the BODY. The WITNESS below is what tells the two
            // apart, and it waits for the server's own record rather than reading it the instant the client gave up.
            using (var stallServer = new StallingFeedServer(StallingFeedServer.Mode.Stall, 0))
            {
                string outcome = BoundedDownload(stallServer.Url, TimeSpan.FromSeconds(3), 1024 * 1024, TimeSpan.FromSeconds(12));
                // "did not finish downloading" is the BODY-phase message since R-050; a deadline that fires before
                // the headers arrive says "did not respond" instead, so a loaded machine whose connect ate the
                // whole 3 s fails this line rather than passing it on an exception about the wrong phase.
                check("a feed that sends its headers and then stalls is cut off by the deadline, in the body phase (" + outcome + ")",
                    outcome.StartsWith("threw", StringComparison.Ordinal) && outcome.Contains("did not finish downloading"));
                check("WITNESS the server had sent the headers and a first chunk, so it was the body that stalled",
                    System.Threading.SpinWait.SpinUntil(delegate { return stallServer.HeadersSent; }, TimeSpan.FromSeconds(5)));
            }
            using (var floodServer = new StallingFeedServer(StallingFeedServer.Mode.Flood, 2 * 1024 * 1024))
            {
                string outcome = BoundedDownload(floodServer.Url, TimeSpan.FromSeconds(10), 128 * 1024, TimeSpan.FromSeconds(12));
                check("a chunked body past the size cap is refused while it is still arriving (" + outcome + ")",
                    outcome.Contains("too large"));
            }

            // ---- a user's click re-reads the feeds (F201) ----
            // Inside its interval a source answers from its cache, and until Invalidate existed nothing in the
            // module could ask for more: "Check now" and the tray entry re-ran the due check against whatever
            // the last tick had seen. Through the aggregate, because that is what the module holds.
            var slowProbe = new FeedRetentionProbe(TimeSpan.FromHours(1));
            slowProbe.Next = new CalendarSnapshot
            {
                Events = new List<CalendarEvent> { new CalendarEvent { Id = "a", Title = "Standup", Start = monday } },
            };
            var slowAggregate = new AggregateCalendarSource(new[]
            {
                new AggregateCalendarSource.Slot { Id = "cal1", Label = "Home", Source = slowProbe },
            });
            CalendarSnapshot slowFirst = WaitForFeed(slowAggregate, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Events != null && snap.Events.Count == 1;
            });
            slowProbe.Next = new CalendarSnapshot
            {
                Events = new List<CalendarEvent>
                {
                    new CalendarEvent { Id = "a", Title = "Standup", Start = monday },
                    new CalendarEvent { Id = "b", Title = "Added since", Start = monday },
                },
            };
            slowAggregate.Fetch();
            System.Threading.Thread.Sleep(30);
            CalendarSnapshot cachedAgain = slowAggregate.Fetch();
            check("WITNESS inside its interval a source answers from its cache and does not re-read",
                slowFirst != null && cachedAgain != null && cachedAgain.Events.Count == 1 && slowProbe.Fetches == 1);
            slowAggregate.Invalidate();
            CalendarSnapshot reread = WaitForFeed(slowAggregate, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Events != null && snap.Events.Count == 2;
            });
            check("Invalidate makes the next Fetch re-read, through the aggregate to every slot",
                reread != null && slowProbe.Fetches == 2);
            check("...and IsRefreshing is false once it has landed", !slowAggregate.IsRefreshing);

            // And the button itself, on a module wired to a real host double: the due check it runs must be
            // against what the re-read brought back, not the cache it started from. Driven from a pool thread
            // so the awaits inside never wait on a message loop this process is not running.
            var checkHost = new RecordingHost();
            var checkModule = new ReminderModule();
            checkHost.SettingsFor(Id).Set("hushPresenting", "false");
            checkModule.Init(checkHost);
            try
            {
                checkModule._source = slowAggregate;
                slowProbe.Next = new CalendarSnapshot
                {
                    Events = new List<CalendarEvent>
                    {
                        new CalendarEvent { Id = "a", Title = "Standup", Start = monday },
                        new CalendarEvent { Id = "b", Title = "Added since", Start = monday },
                        new CalendarEvent { Id = "c", Title = "Added later", Start = monday },
                    },
                };
                checkModule.CheckDue();
                int seenByTick = checkModule._lastSnapshot != null && checkModule._lastSnapshot.Events != null
                    ? checkModule._lastSnapshot.Events.Count : -1;
                string clickStatus = System.Threading.Tasks.Task.Run(() => checkModule.CheckNowAsync()).GetAwaiter().GetResult();
                int seenByClick = checkModule._lastSnapshot != null && checkModule._lastSnapshot.Events != null
                    ? checkModule._lastSnapshot.Events.Count : -1;
                check("WITNESS a plain tick inside the interval served the cache (" + seenByTick + " events)", seenByTick == 2);
                check("\"Check now\" re-reads the feeds and runs the due check against what arrived (" + seenByClick + " events)",
                    seenByClick == 3 && clickStatus != null && !clickStatus.Contains("still refreshing"));
            }
            finally
            {
                checkModule.Shutdown();
            }

            // ---- the briefing time reads through the shared HH:mm parser (F203) ----
            // "+8:00" was a valid briefing time (NumberStyles.Integer) while the quiet-hours fields beside it
            // refused it. Both through the module's own BriefingDue, on a RecordingHost.
            var briefingHost = new RecordingHost();
            var briefingModule = new ReminderModule();
            FakeModuleSettings briefingSettings = briefingHost.SettingsFor(Id);
            briefingSettings.Set("briefingOn", "true");
            briefingSettings.Set("briefingTime", "+8:00");
            briefingModule.Init(briefingHost);
            try
            {
                var noonUtc = new DateTimeOffset(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
                string dayKey;
                bool signedDue = briefingModule.BriefingDue(noonUtc, out dayKey);
                briefingSettings.Set("briefingTime", "08:00");
                bool plainDue = briefingModule.BriefingDue(noonUtc, out dayKey);
                check("a signed briefing time is refused by the shared parser while a plain one is due", !signedDue && plainDue);
            }
            finally
            {
                briefingModule.Shutdown();
            }

            // ---- a reminder due while no companion is on screen is held, not spent (F199) ----
            // SayAll drops its line when no companion is out, and the app keeps running from the tray after
            // the last pet is removed. A due reminder in that state chimed, was added to the fired set and
            // persisted, and never appeared; a once-only personal reminder was disabled unshown; the briefing
            // was stamped as read. The quiet-hours skip already knew the right shape -- skip WITHOUT marking --
            // and now covers this too. Through the module's own tick on ModuleKit's RecordingHost, whose
            // default companion manager reports no pet and which raises spawns only when told to.
            var deliveryHost = new RecordingHost();
            var delivery = new ReminderModule();
            FakeModuleSettings deliverySettings = deliveryHost.SettingsFor(Id);
            deliverySettings.Set("hushPresenting", "false");
            deliverySettings.Set("leads", "5");
            delivery.Init(deliveryHost);
            try
            {
                DateTimeOffset dueNow = DateTimeOffset.Now;
                Func<string, ICalendarSource> oneMeeting = delegate(string id)
                {
                    return new AggregateCalendarSource(new[]
                    {
                        new AggregateCalendarSource.Slot
                        {
                            Id = "cal1", Label = "Home",
                            Source = new AggregateCalendarSource.StubSource(
                                new[] { new CalendarEvent { Id = id, Title = "Standup", Start = dueNow.AddMinutes(3) } }, null),
                        },
                    });
                };
                Func<string, int> deliveryLogged = delegate(string fragment)
                {
                    int n = 0;
                    foreach (string line in deliveryHost.LoggedLines) if (line.Contains(fragment)) n++;
                    return n;
                };

                delivery._source = oneMeeting("m1");
                delivery.CheckDue();
                check("with no companion on screen a due reminder is not spent", delivery._fired.Count == 0);
                check("...nor spoken into nothing", deliveryHost.SaidLines.Count == 0);
                check("...nor chimed or animated: the bubble is what was asked for, and it is still pending",
                    deliveryHost.PlayedSounds.Count == 0 && deliveryHost.PlayedAnimations.Count == 0);
                delivery.CheckDue();
                check("the hold is logged once, not on every tick", deliveryLogged("reminders held") == 1);

                deliveryHost.RaiseCompanionSpawned(new FakeCompanion(1, "sheep"));
                delivery.CheckDue();
                check("WITNESS the held reminder is delivered once a companion appears",
                    deliveryHost.BroadcastLines.Count == 1 && delivery._fired.Count == 1);
                check("...with its chime and its reaction",
                    deliveryHost.PlayedSounds.Count == 1 && deliveryHost.PlayedAnimations.Count > 0);
                check("...and the release is logged once", deliveryLogged("reminders resume") == 1);
                delivery.CheckDue();
                check("...and it is not repeated afterwards", deliveryHost.BroadcastLines.Count == 1 && delivery._fired.Count == 1);

                // A pet that was out BEFORE the module loaded never comes through CompanionSpawned; the
                // companion manager is what knows about it. The spawned one goes away, the manager reports one.
                deliveryHost.CompanionAlivePredicate = delegate { return false; };
                deliveryHost.CompanionManager = new OnePetOnScreenManager();
                delivery._source = oneMeeting("m2");
                delivery.CheckDue();
                // Contains, not Count: the prune drops m1's id once the feed no longer carries m1.
                check("a companion the module was never told about still counts as on screen (the manager knows it)",
                    delivery._fired.Contains("cal1|m2@5") && deliveryHost.BroadcastLines.Count == 2);

                // The once-only personal reminder and the daily briefing: same rule, same held commitments.
                deliveryHost.CompanionManager = new DenyingCompanionManager();   // nobody again
                var pizza = new PersonalReminder
                {
                    Id = "p1", Text = "Take the pizza out", Kind = PersonalReminder.KindOnce,
                    When = dueNow.AddMinutes(-1), Anchor = dueNow, Enabled = true, LastFired = "",
                };
                deliverySettings.Set("personal", PersonalReminder.Encode(pizza));
                deliverySettings.Set("briefingOn", "true");
                deliverySettings.Set("briefingTime", "00:00");
                delivery.CheckDue();
                PersonalReminder afterHold = PersonalReminder.Decode(deliverySettings.Get("personal", ""));
                check("a once-only personal reminder is not disabled while nobody can show it",
                    afterHold != null && afterHold.Enabled && afterHold.LastFired == "");
                check("the daily briefing is not stamped as read while nobody can hear it",
                    deliverySettings.Get("briefingLast", "") == "");
                deliveryHost.CompanionAlivePredicate = null;
                deliveryHost.RaiseCompanionSpawned(new FakeCompanion(2, "sheep"));
                delivery.CheckDue();
                PersonalReminder afterPet = PersonalReminder.Decode(deliverySettings.Get("personal", ""));
                check("WITNESS both are delivered once a companion is back",
                    afterPet != null && !afterPet.Enabled && afterPet.LastFired == "once"
                    && deliverySettings.Get("briefingLast", "").Length > 0
                    && deliveryHost.BroadcastLines.Count == 4);

                // Speech switched OFF is not a hold: the chime and the reaction still reach the user, and
                // AgentFlow's recorded decision is that speech-off must not withhold them. A hold here would
                // re-chime every tick until speech came back.
                deliveryHost.SpeechEnabled = false;
                delivery._source = oneMeeting("m3");
                delivery.CheckDue();
                check("WITNESS speech switched off does not hold a reminder: its chime and reaction were delivered",
                    delivery._fired.Contains("cal1|m3@5"));
            }
            finally
            {
                delivery.Shutdown();
            }

            // ---- "Test this reminder" and the Agenda tray click say so when nobody is on screen (N-reminder-03) ----
            // The F199 hold applied to the two on-demand paths: the button answered "✓ test sent" and the click
            // spoke through SayAll while the host had no companion to show either, so both looked like they
            // worked and neither did. RecordingHost records a SayAll whatever is on screen, so what is asserted
            // is that the module did not speak, chime or animate at all, and said why on the channel each path
            // has: the button's status line, and the log for the click.
            var nobodyHost = new RecordingHost();
            var nobody = new ReminderModule();
            nobodyHost.SettingsFor(Id).Set("hushPresenting", "false");
            nobody.Init(nobodyHost);
            try
            {
                Func<string, int> nobodyLogged = delegate(string fragment)
                {
                    int n = 0;
                    foreach (string line in nobodyHost.LoggedLines) if (line.Contains(fragment)) n++;
                    return n;
                };
                TrayItem agenda = null;
                foreach (TrayItem item in nobodyHost.TrayItems)
                    if (item != null && item.DynamicText != null && item.DynamicText() == "Read today's agenda") agenda = item;
                check("the Agenda tray item is registered with a click", agenda != null && agenda.Click != null);

                // Driven from a pool thread, as CheckNowAsync is above: the awaits inside never wait on a
                // message loop this process is not running.
                Func<int, string> testReminder = delegate(int slot)
                {
                    return System.Threading.Tasks.Task.Run(() => nobody.TestReminderAsync(slot)).GetAwaiter().GetResult();
                };
                string testStatus = testReminder(1);
                check("\"Test this reminder\" with no companion on screen says so instead of \"test sent\"",
                    testStatus == NoCompanionChimedStatus);
                // The chime is the one thing that needs no pet, so it is still auditioned (RA-176): the slot's
                // chime is on by default and blank, so the embedded default reached the host, synchronously.
                check("...and speaks and animates nothing, while the chime is still auditioned with no companion on screen",
                    nobodyHost.SaidLines.Count == 0 && nobodyHost.PlayedSounds.Count == 1
                    && nobodyHost.NotificationSoundsPlayed == 0 && nobodyHost.PlayedAnimations.Count == 0);
                nobodyHost.SettingsFor(Id).Set(SlotKey(1, "chimeOn"), "false");
                string quietStatus = testReminder(1);
                check("WITNESS with the slot's chime off the same press plays nothing and says so",
                    quietStatus == NoCompanionStatus && nobodyHost.PlayedSounds.Count == 1);
                nobodyHost.SettingsFor(Id).Set(SlotKey(1, "chimeOn"), "true");
                if (agenda != null && agenda.Click != null) agenda.Click();
                check("the Agenda tray click with no companion on screen speaks nothing and logs why",
                    nobodyHost.BroadcastLines.Count == 0 && nobodyLogged(AgendaNobodyLogLine) == 1);

                nobodyHost.RaiseCompanionSpawned(new FakeCompanion(1, "sheep"));
                string sentStatus = testReminder(1);
                check("WITNESS with a companion on screen the test reminder is sent and says so",
                    sentStatus.StartsWith("✓", StringComparison.Ordinal) && nobodyHost.SaidLines.Count == 1
                    && nobodyHost.PlayedSounds.Count == 2);
                int broadcastBefore = nobodyHost.BroadcastLines.Count;
                if (agenda != null && agenda.Click != null) agenda.Click();
                check("WITNESS ...and the Agenda click reads the agenda, with no second log line",
                    nobodyHost.BroadcastLines.Count == broadcastBefore + 1 && nobodyLogged(AgendaNobodyLogLine) == 1);
            }
            finally
            {
                nobody.Shutdown();
            }

            // ---- an unchanged feed error is logged once (F197) ----
            // A slot in a steady error state wrote the identical line on every 20 s tick, 4,320 a day, which
            // rotated the diagnostics log about daily and pushed out the startup record it exists to keep.
            var logHost = new RecordingHost();
            var logModule = new ReminderModule();
            logHost.SettingsFor(Id).Set("hushPresenting", "false");
            logModule.Init(logHost);
            try
            {
                Func<string, ICalendarSource> erroring = delegate(string error)
                {
                    return new AggregateCalendarSource(new[]
                    {
                        new AggregateCalendarSource.Slot
                        {
                            Id = "cal1", Label = "Work",
                            Source = new AggregateCalendarSource.StubSource(Array.Empty<CalendarEvent>(), error),
                        },
                    });
                };
                Func<string, int> feedLogged = delegate(string fragment)
                {
                    int n = 0;
                    foreach (string line in logHost.LoggedLines) if (line.Contains(fragment)) n++;
                    return n;
                };
                logModule._source = erroring("Outlook isn't running");
                logModule.CheckDue();
                logModule.CheckDue();
                logModule.CheckDue();
                check("an unchanged feed error is logged once, not on every tick", feedLogged("Outlook isn't running") == 1);
                logModule._source = erroring(null);
                logModule.CheckDue();
                logModule.CheckDue();
                check("WITNESS the recovery is logged, once", feedLogged("reminder feed: recovered") == 1);
                logModule._source = erroring("Outlook isn't running");
                logModule.CheckDue();
                check("WITNESS an error that returns is logged again", feedLogged("Outlook isn't running") == 2);
            }
            finally
            {
                logModule.Shutdown();
            }

            // ---- the prune judges each id by ITS slot (F204) ----
            // The whole-snapshot gate above is right for one source and wrong for the aggregate, which sets
            // Error whenever any slot fails and still fires the healthy slots' events: a Local Outlook slot on a
            // box where Outlook is closed kept the combined Error set for good, and the healthy slot beside it
            // added an id per reminder per lead that nothing ever removed. Through the real aggregate.
            var mixed = new AggregateCalendarSource(new[]
            {
                new AggregateCalendarSource.Slot
                {
                    Id = "cal1", Label = "Home",
                    Source = new AggregateCalendarSource.StubSource(new[] { new CalendarEvent { Id = "x", Title = "Live", Start = monday } }, null),
                },
                new AggregateCalendarSource.Slot
                {
                    Id = "cal2", Label = "Work",
                    Source = new AggregateCalendarSource.StubSource(Array.Empty<CalendarEvent>(), "Outlook isn't running"),
                },
            });
            CalendarSnapshot mixedSnap = mixed.Fetch();
            var f7 = new HashSet<string>(new[] { "cal1|x@15", "cal1|gone@15", "cal2|y@5", "legacy@5" }, StringComparer.Ordinal);
            bool pruned7 = PruneFiredAgainstFeed(mixedSnap, f7, monday);
            check("a healthy slot's stale id is dropped even while another slot errors, so the set stays bounded",
                pruned7 && !f7.Contains("cal1|gone@15"));
            check("WITNESS the erroring slot's id is kept: it cannot vouch for its calendar", f7.Contains("cal2|y@5"));
            check("WITNESS the healthy slot's live id is kept", f7.Contains("cal1|x@15"));
            check("an id no configured slot claims is dropped, as it was whenever the aggregate was healthy",
                !f7.Contains("legacy@5"));

            // The first tick of every launch, per slot: the loading slot keeps its own ids (the 1.0.3 re-nag
            // fix) while its neighbour that has loaded is pruned.
            var loadingBeside = new AggregateCalendarSource(new[]
            {
                new AggregateCalendarSource.Slot
                {
                    Id = "cal1", Label = "Home",
                    Source = new AggregateCalendarSource.StubSource(Array.Empty<CalendarEvent>(), "Loading the calendar…"),
                },
                new AggregateCalendarSource.Slot
                {
                    Id = "cal2", Label = "Work",
                    Source = new AggregateCalendarSource.StubSource(new[] { new CalendarEvent { Id = "z", Title = "Live", Start = monday } }, null),
                },
            });
            var f8 = new HashSet<string>(new[] { "cal1|uid@15", "cal2|old@5" }, StringComparer.Ordinal);
            PruneFiredAgainstFeed(loadingBeside.Fetch(), f8, monday);
            check("a slot still loading keeps its ids while its loaded neighbour is pruned (the re-nag fix holds per slot)",
                f8.Contains("cal1|uid@15") && !f8.Contains("cal2|old@5"));

            // ---- an Apply keeps the slots whose type it did not change (F200) ----
            // Save called BuildSource unconditionally and BuildSlotSource constructed fresh sources, so toggling
            // a chime checkbox threw away every slot's cache and last-good list and re-fetched every feed; the
            // next tick served "Fetching the calendar…" with no events. Through the pane's own Save delegate,
            // on a real LocalJsonSource slot reading a temp file.
            string applyDirectory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "dp-reminder-apply-" + Guid.NewGuid().ToString("N"));
            var applyHost = new RecordingHost();
            var applyModule = new ReminderModule();
            bool applyInitialised = false;
            try
            {
                System.IO.Directory.CreateDirectory(applyDirectory);
                string applyFeed = System.IO.Path.Combine(applyDirectory, "feed.json");
                System.IO.File.WriteAllText(applyFeed,
                    "{\"events\":[{\"id\":\"a\",\"title\":\"Standup\",\"start\":\"2026-01-05T09:00:00+00:00\"}]}");
                FakeModuleSettings applySettings = applyHost.SettingsFor(Id);
                applySettings.Set(SlotKey(1, "type"), SourceLocalFile);
                applySettings.Set(SlotKey(1, "file"), applyFeed);
                applySettings.Set("hushPresenting", "false");
                applyModule.Init(applyHost);
                applyInitialised = true;
                ICalendarSource before = applyModule._slotSources[1];
                CalendarSnapshot loaded = WaitForFeed(applyModule._source, delegate(CalendarSnapshot snap)
                {
                    return snap != null && snap.Error == null && snap.Events != null && snap.Events.Count == 1;
                });
                check("WITNESS the configured file slot has a source and its feed has landed", before != null && loaded != null);
                OptionsPane pane = applyHost.OptionsPanes.Count > 0 ? applyHost.OptionsPanes[0] : null;
                check("WITNESS the module registered its options pane with a Save", pane != null && pane.Save != null);
                // The host reads FullWidth and PinTop from a card's FIRST field, so the check takes the first
                // "Status" field in schema order, not any field named status.
                SettingField statusCard = null;
                if (pane != null && pane.Schema != null)
                    foreach (SettingField f in pane.Schema)
                        if (f != null && f.Group == "Status") { statusCard = f; break; }
                check("the Status card is pinned first at full width (1.0.8)",
                    statusCard != null && statusCard.Id == "status" && statusCard.Kind == SettingKind.Info
                    && statusCard.FullWidth && statusCard.PinTop);
                // 1.1.0 raised the floor from 1.1.6 to 1.6.0 for ITrayQuestions, which still covers the flags.
                Version declaredFloor;
                check("...and MinHostVersion is at least 1.6.0, the host that draws the question card (and had both flags long before)",
                    Version.TryParse(applyModule.Info.MinHostVersion, out declaredFloor) && declaredFloor >= new Version(1, 6, 0));
                if (pane != null && pane.Save != null)
                {
                    pane.Save(new Dictionary<string, string> { { SlotKey(1, "chimeOn"), "false" } });
                    CalendarSnapshot afterApply = applyModule._source.Fetch();
                    check("an Apply that did not change the slot's type keeps its source instance",
                        ReferenceEquals(before, applyModule._slotSources[1]));
                    check("...so its events are still served rather than a loading message",
                        afterApply != null && afterApply.Error == null && afterApply.Events != null && afterApply.Events.Count == 1);
                    pane.Save(new Dictionary<string, string> { { SlotKey(1, "type"), SourceOff } });
                    check("WITNESS a type change to Off drops the slot's source", applyModule._slotSources[1] == null);
                    pane.Save(new Dictionary<string, string> { { SlotKey(1, "type"), SourceLocalFile } });
                    check("WITNESS ...and back on is a fresh instance",
                        applyModule._slotSources[1] != null && !ReferenceEquals(before, applyModule._slotSources[1]));
                }
            }
            finally
            {
                if (applyInitialised) applyModule.Shutdown();
                try { System.IO.Directory.Delete(applyDirectory, true); } catch { }
            }

            // ---- a custom chime is read off the caller's thread, one at a time PER FILE (F188, R-045) ----
            // Chime.Play read the custom file (a FileInfo probe plus up to 8 MiB) and handed it to the host, which
            // decodes it synchronously, all on the caller's thread -- the module's UI-thread tick -- on every
            // fire; and the Browse dialog accepts a share, where the probe alone blocks for the SMB timeout once
            // the VPN is down. The loader is the seam: a gated one proves the read left the thread without a
            // file that can be made slow, and that a second chime for the SAME file during the read is dropped,
            // not stacked, while a chime for ANOTHER file is not: the guard was one process-wide bit, so while one
            // read sat on a dead share every custom chime for any file was dropped with no fall-back (R-045).
            // Two probes, one per file, released one at a time: RecordingHost.PlayedSounds is a live List that
            // Chime appends to from the pool thread, and two reads landing together would race its Add.
            var chimeHost = new RecordingHost();
            var chimeRead = new ChimeReadProbe();
            var otherRead = new ChimeReadProbe();
            try
            {
                int chimeCaller = Environment.CurrentManagedThreadId;
                Chime.Play(chimeHost, "custom.mp3", chimeRead.Load);
                check("a custom chime's read does not run on the caller's thread: Play returns while the read is still open",
                    !chimeRead.Completed);
                Chime.Play(chimeHost, "custom.mp3", chimeRead.Load);
                bool readStarted = System.Threading.SpinWait.SpinUntil(delegate { return chimeRead.Calls >= 1; }, TimeSpan.FromSeconds(10));
                check("WITNESS the read did start", readStarted);
                check("the read ran on a different thread from the caller",
                    readStarted && chimeRead.ThreadId != 0 && chimeRead.ThreadId != chimeCaller);
                check("a second chime for the same file while the first is still being read is dropped, not stacked", chimeRead.Calls == 1);
                Chime.Play(chimeHost, "other.mp3", otherRead.Load);
                bool otherStarted = System.Threading.SpinWait.SpinUntil(delegate { return otherRead.Calls >= 1; }, TimeSpan.FromSeconds(10));
                check("a chime for a different file during that read is not dropped: it runs its own read",
                    otherStarted && otherRead.Calls == 1 && chimeRead.Calls == 1);
                // The element is read only once it is there: List<T>.Add publishes its count before the item, so
                // a Count-only spin followed by [0] could NRE on the pool thread's append and turn a FAIL into an
                // EXC (RA-179). One read lands at a time (see above).
                chimeRead.Gate.Set();
                bool played = System.Threading.SpinWait.SpinUntil(delegate
                {
                    List<byte[]> sounds = chimeHost.PlayedSounds;
                    return sounds.Count >= 1 && sounds[0] != null;
                }, TimeSpan.FromSeconds(10));
                check("...and the bytes the read returned reach the host once it lands",
                    played && chimeHost.PlayedSounds.Count == 1 && chimeHost.PlayedSounds[0].Length == 3);
                otherRead.Gate.Set();
                bool otherPlayed = System.Threading.SpinWait.SpinUntil(delegate
                {
                    List<byte[]> sounds = chimeHost.PlayedSounds;
                    return sounds.Count >= 2 && sounds[1] != null;
                }, TimeSpan.FromSeconds(10));
                check("WITNESS the other file's bytes reach the host too, from its own read",
                    otherPlayed && chimeHost.PlayedSounds.Count == 2 && chimeHost.PlayedSounds[1].Length == 3);
                Chime.Play(chimeHost, "", chimeRead.Load);
                check("WITNESS the embedded default chime is handed to the host synchronously and reads no file",
                    chimeHost.PlayedSounds.Count == 3 && chimeRead.Calls == 1 && otherRead.Calls == 1);
            }
            finally
            {
                chimeRead.Gate.Set();
                otherRead.Gate.Set();
            }

            // ---- retained events belong to the key that produced them (R-043) ----
            // F200 keeps a slot's source across Apply, which made the key-change branch in Fetch reachable on
            // a populated cache for the first time: a URL or file edited to a target that fails served the
            // previous target's cache as healthy for one tick, then its last-good events behind the new
            // target's error for as long as that target failed. The key is the calendar's identity.
            var keyedProbe = new KeyedProbe();
            var eventsFromA = new List<CalendarEvent> { new CalendarEvent { Id = "a", Title = "From A", Start = monday } };
            keyedProbe.Answer = delegate(string key)
            {
                return key == "A"
                    ? new CalendarSnapshot { Events = eventsFromA }
                    : new CalendarSnapshot { Events = Array.Empty<CalendarEvent>(), Error = "the new address does not answer" };
            };
            CalendarSnapshot fromA = WaitForFeed(keyedProbe, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error == null && snap.Events != null && snap.Events.Count == 1;
            });
            check("WITNESS the first target's events landed", fromA != null);
            keyedProbe.Key = "B";   // the user Applied a new address, and it fails
            CalendarSnapshot interim = keyedProbe.Fetch();
            check("the tick after a key change does not serve the previous target's events as healthy",
                interim != null && interim.Error != null && (interim.Events == null || interim.Events.Count == 0));
            CalendarSnapshot fromB = WaitForFeed(keyedProbe, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error != null && snap.Error.Contains("does not answer");
            });
            check("a target that fails after a key change serves nothing behind its error, not the previous target's events",
                fromB != null && (fromB.Events == null || fromB.Events.Count == 0));
            // WITNESS: the SAME key failing still falls back to its own last-good list, which is the 1.0.4
            // retention this change must not remove.
            keyedProbe.Key = "A";
            CalendarSnapshot backToA = WaitForFeed(keyedProbe, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error == null && snap.Events != null && snap.Events.Count == 1;
            });
            keyedProbe.Answer = delegate(string key)
            {
                return new CalendarSnapshot { Events = Array.Empty<CalendarEvent>(), Error = "A went away" };
            };
            keyedProbe.Invalidate();
            CalendarSnapshot aFailed = WaitForFeed(keyedProbe, delegate(CalendarSnapshot snap)
            {
                return snap != null && snap.Error == "A went away";
            });
            check("WITNESS a same-key refresh that fails still falls back to that key's last-good events",
                backToA != null && aFailed != null && aFailed.Events != null && aFailed.Events.Count == 1 && aFailed.Events[0].Id == "a");

            // ---- a URL or file edit while the old target's attempt is parked is fetched at once (RA-169) ----
            // F200 keeps the source instance across Apply, and the kick predicate then waited for the in-flight
            // attempt to land or to outlive the deadline before it read the new key: an edit made while the old
            // path sat on an SMB connect timeout waited up to a minute plus a tick, where pre-campaign the rebuilt
            // instance read it on the next tick. The new key is kicked at once, under the cap, and only once:
            // `changed` stays true until the new target lands, so kicking on it would start one attempt per tick
            // (the WITNESS). The probe's deadline is the shipped minimum (60 s) and its interval an hour, so only
            // the key change can be what kicks.
            var editProbe = new KeyedProbe();
            var gateA = new System.Threading.ManualResetEventSlim(false);
            var gateB = new System.Threading.ManualResetEventSlim(false);
            editProbe.Answer = delegate(string key)
            {
                if (key == "A")
                {
                    gateA.Wait(TimeSpan.FromSeconds(15));
                    return new CalendarSnapshot { Events = new List<CalendarEvent> { new CalendarEvent { Id = "a", Title = "Old target", Start = monday } } };
                }
                gateB.Wait(TimeSpan.FromSeconds(15));
                return new CalendarSnapshot { Events = new List<CalendarEvent> { new CalendarEvent { Id = "b", Title = "New target", Start = monday } } };
            };
            try
            {
                editProbe.Fetch();
                bool oldStarted = System.Threading.SpinWait.SpinUntil(delegate { return editProbe.Starts == 1; }, TimeSpan.FromSeconds(10));
                check("WITNESS the old target's attempt started and is parked", oldStarted && editProbe.IsRefreshing);
                editProbe.Key = "B";   // the user Applied a new address while the old one's read is parked
                CalendarSnapshot edited = editProbe.Fetch();
                bool newKicked = System.Threading.SpinWait.SpinUntil(delegate { return editProbe.Starts == 2; }, TimeSpan.FromSeconds(3));
                check("an edit made while the previous target's attempt is parked is fetched on the next tick, not after the deadline",
                    newKicked && edited != null && edited.Error != null && (edited.Events == null || edited.Events.Count == 0));
                gateA.Set();   // the old target lands, and is the newest LANDED result for a moment
                bool oldLanded = System.Threading.SpinWait.SpinUntil(delegate { return editProbe.OutstandingRefreshes == 1; }, TimeSpan.FromSeconds(10));
                editProbe.Fetch();
                editProbe.Fetch();
                bool extraKick = System.Threading.SpinWait.SpinUntil(delegate { return editProbe.Starts >= 3; }, TimeSpan.FromMilliseconds(250));
                check("WITNESS while the new target's own attempt is in flight, further ticks do not kick it again",
                    oldLanded && !extraKick && editProbe.Starts == 2);
                gateB.Set();
                CalendarSnapshot newTarget = WaitForFeed(editProbe, delegate(CalendarSnapshot snap)
                {
                    return snap != null && snap.Error == null && snap.Events != null && snap.Events.Count == 1 && snap.Events[0].Id == "b";
                });
                check("WITNESS the new target's events are served once its attempt lands", newTarget != null);
            }
            finally
            {
                gateA.Set();
                gateB.Set();
            }

            // ---- a parked attempt a newer landing superseded no longer drives the stall report (R-044) ----
            // The F186 scan took the oldest of EVERY parked attempt. After the retry landed and the report
            // cleared, the abandoned first attempt was still parked, and on every later tick a fresh, healthy
            // refresh was in flight the scan found it again: the status flipped to ⚠ and the on-change feed log
            // wrote a stall and a recovery once per refresh cycle, for the life of the process. Attempts a newer
            // landing superseded are skipped by the report and the deadline; they still count toward the cap.
            var superseded = new StallingProbe();
            try
            {
                superseded.Fetch();
                bool firstUp = System.Threading.SpinWait.SpinUntil(delegate { return superseded.Starts == 1; }, TimeSpan.FromSeconds(10));
                System.Threading.Thread.Sleep(350);   // past the probe's 150 ms deadline
                CalendarSnapshot overdueFirst = superseded.Fetch();   // reports the stall and kicks the retry
                bool retryUp = System.Threading.SpinWait.SpinUntil(delegate { return superseded.Starts == 2; }, TimeSpan.FromSeconds(10));
                check("WITNESS the first attempt outlived its deadline and the retry was kicked",
                    firstUp && retryUp && overdueFirst != null && overdueFirst.Error != null && overdueFirst.Error.Contains("has not completed"));
                superseded.Gates[2].Set();
                bool retryLanded = System.Threading.SpinWait.SpinUntil(delegate { return !superseded.IsRefreshing; }, TimeSpan.FromSeconds(10));
                superseded.Invalidate();
                superseded.Fetch();   // kicks a fresh attempt, which parks on its own gate; the first is still parked too
                CalendarSnapshot whileFresh = superseded.Fetch();
                check("a superseded attempt still parked does not drive the stall report while a newer, fresh attempt is in flight",
                    retryLanded && whileFresh != null && whileFresh.Error == null && superseded.OutstandingRefreshes == 2);
                bool thirdUp = System.Threading.SpinWait.SpinUntil(delegate { return superseded.Starts == 3; }, TimeSpan.FromSeconds(10));
                System.Threading.Thread.Sleep(350);
                CalendarSnapshot freshOverdue = superseded.Fetch();
                check("WITNESS a fresh attempt that itself outlives the deadline is reported",
                    thirdUp && freshOverdue != null && freshOverdue.Error != null && freshOverdue.Error.Contains("has not completed"));
            }
            finally
            {
                superseded.ReleaseAll();
            }

            // ---- a failed settings write is logged once, retried by the tick and reported (RA-178) ----
            // Five writes outside the pane's Apply ignored Save()'s false; the host's Save is a File.WriteAllText
            // in a try/catch, so a settings.json a backup agent holds for a few seconds failed silently, "Add a
            // reminder" and "Browse for a chime" answered ✓, and a restart re-fired what the F199 hold had just
            // stopped being spent. ModuleKit's fake shows the DISK after a failed Save (its recorded decision), so
            // the disk is what is read back here; the values are seeded and saved first for the same reason.
            var saveHost = new RecordingHost();
            var saveModule = new ReminderModule();
            FakeModuleSettings saveSettings = saveHost.SettingsFor(Id);
            saveSettings.Set("hushPresenting", "false");
            saveSettings.Set("leads", "5");
            saveSettings.Save();
            saveModule.Init(saveHost);
            try
            {
                Func<string, int> saveLogged = delegate(string fragment)
                {
                    int n = 0;
                    foreach (string line in saveHost.LoggedLines) if (line.Contains(fragment)) n++;
                    return n;
                };
                saveHost.RaiseCompanionSpawned(new FakeCompanion(1, "sheep"));
                DateTimeOffset saveNow = DateTimeOffset.Now;
                saveModule._source = new AggregateCalendarSource(new[]
                {
                    new AggregateCalendarSource.Slot
                    {
                        Id = "cal1", Label = "Home",
                        Source = new AggregateCalendarSource.StubSource(
                            new[] { new CalendarEvent { Id = "s1", Title = "Standup", Start = saveNow.AddMinutes(3) } }, null),
                    },
                });
                saveSettings.FailSaves = true;
                saveModule.CheckDue();
                check("a reminder whose fired-set write failed is still fired in memory, so it is not re-announced this session",
                    saveModule._fired.Contains("cal1|s1@5") && saveHost.BroadcastLines.Count == 1);
                check("...and the failed settings write is logged", saveLogged("settings could not be saved") == 1);
                check("WITNESS the disk does not hold the fired id (the fake shows the disk)", saveSettings.Get("fired", "") == "");
                int savesBefore = saveSettings.SaveCount;
                saveModule.CheckDue();   // nothing new is due; the pending write is what this tick does
                check("the failed write is retried on the next tick, and the failure is logged once, not per tick",
                    saveSettings.SaveCount == savesBefore + 1 && saveLogged("settings could not be saved") == 1 && saveModule.SavePending);
                saveSettings.FailSaves = false;
                saveModule.CheckDue();
                check("WITNESS once a write succeeds the fired set is on disk, the recovery is logged once and nothing is pending",
                    saveSettings.Get("fired", "").Contains("cal1|s1@5") && saveLogged("settings saved again") == 1 && !saveModule.SavePending);

                // The status lines: a chime pick and a personal-list edit whose write failed say so.
                saveSettings.FailSaves = true;
                string chimeStatus = saveModule.SetChimePath(SlotKey(1, "chime"), @"C:\sounds\ding.mp3");
                check("a chime pick whose write failed says so instead of ✓",
                    chimeStatus.StartsWith("✗", StringComparison.Ordinal) && chimeStatus.Contains("not saved"));
                saveSettings.FailSaves = false;
                check("WITNESS a chime pick that saved answers ✓",
                    saveModule.SetChimePath(SlotKey(1, "chime"), @"C:\sounds\ding.mp3").StartsWith("✓", StringComparison.Ordinal));
                var stalePersonal = new PersonalReminder
                {
                    Id = "p9", Text = "Old", Kind = PersonalReminder.KindOnce,
                    When = saveNow.AddDays(-1), Anchor = saveNow.AddDays(-1), Enabled = false, LastFired = "once",
                };
                saveSettings.Set("personal", PersonalReminder.Encode(stalePersonal));
                saveSettings.Save();
                saveSettings.FailSaves = true;
                string removeStatus = saveModule.RemoveDisabledPersonal();
                check("removing disabled personal reminders whose write failed says so instead of ✓",
                    removeStatus.StartsWith("✗", StringComparison.Ordinal) && removeStatus.Contains("not saved"));
                saveSettings.FailSaves = false;
                check("WITNESS ...and the removal that saved answers ✓",
                    saveModule.RemoveDisabledPersonal().StartsWith("✓", StringComparison.Ordinal));
            }
            finally
            {
                saveModule.Shutdown();
            }

            // ---- a refused chime file is logged once and "Test this reminder" says the built-in chime played (N-deadcode-02) ----
            // Chime.Play fell back to the default in silence when the configured file was missing, empty or
            // oversize, and the slot's Test button answered "test sent" either way. F202 made the Browse dialog
            // refuse an oversize pick; these are its other two halves: a log line per refused file, on change,
            // and a status that names the fall-back.
            var rejectHost = new RecordingHost();
            Func<string, int> rejectLogged = delegate(string fragment)
            {
                int n = 0;
                foreach (string line in rejectHost.LoggedLines) if (line.Contains(fragment)) n++;
                return n;
            };
            Chime.CustomLoader missingLoader = delegate(string path, out string rejection) { rejection = "does not exist"; return null; };
            Chime.CustomLoader readableLoader = delegate(string path, out string rejection) { rejection = null; return new byte[] { 7, 7, 7 }; };
            string missingOutcome = Chime.PlayReporting(rejectHost, @"C:\chimes\missing.mp3", missingLoader).GetAwaiter().GetResult();
            check("a refused chime file falls back to the built-in chime and the outcome says so",
                missingOutcome != null && missingOutcome.Contains("does not exist") && missingOutcome.Contains("built-in chime played instead")
                && rejectHost.PlayedSounds.Count == 1 && rejectHost.PlayedSounds[0].Length == Chime.DefaultChime.Length);
            check("...and the refusal is logged", rejectLogged("chime:") == 1 && rejectLogged("does not exist") == 1);
            Chime.PlayReporting(rejectHost, @"C:\chimes\missing.mp3", missingLoader).GetAwaiter().GetResult();
            check("a second refusal of the same file is not logged again", rejectLogged("chime:") == 1);
            Chime.PlayReporting(rejectHost, @"C:\chimes\other-missing.mp3", missingLoader).GetAwaiter().GetResult();
            check("WITNESS a different refused file is logged", rejectLogged("chime:") == 2);
            string readableOutcome = Chime.PlayReporting(rejectHost, @"C:\chimes\missing.mp3", readableLoader).GetAwaiter().GetResult();
            Chime.PlayReporting(rejectHost, @"C:\chimes\missing.mp3", missingLoader).GetAwaiter().GetResult();
            check("WITNESS a file that reads again reports nothing, and one that then fails again is logged again (on change, as the feed error is)",
                readableOutcome == null && rejectLogged("chime:") == 3);

            // The Test button, through the real loader against a path that does not exist and one that does.
            var testHost = new RecordingHost();
            var testModule = new ReminderModule();
            FakeModuleSettings testSettings = testHost.SettingsFor(Id);
            string chimeDirectory = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "dp-reminder-chime-" + Guid.NewGuid().ToString("N"));
            testSettings.Set("hushPresenting", "false");
            testSettings.Set(SlotKey(1, "chime"), System.IO.Path.Combine(chimeDirectory, "missing.mp3"));
            testModule.Init(testHost);
            try
            {
                System.IO.Directory.CreateDirectory(chimeDirectory);
                testHost.RaiseCompanionSpawned(new FakeCompanion(1, "sheep"));
                string missingStatus = System.Threading.Tasks.Task.Run(() => testModule.TestReminderAsync(1)).GetAwaiter().GetResult();
                check("\"Test this reminder\" with a chime file that does not exist says the built-in chime played instead",
                    missingStatus.StartsWith("✓", StringComparison.Ordinal) && missingStatus.Contains("does not exist")
                    && missingStatus.Contains("built-in chime played instead"));
                string readableChime = System.IO.Path.Combine(chimeDirectory, "ding.mp3");
                System.IO.File.WriteAllBytes(readableChime, new byte[] { 1, 2, 3 });
                testSettings.Set(SlotKey(1, "chime"), readableChime);
                string readableStatus = System.Threading.Tasks.Task.Run(() => testModule.TestReminderAsync(1)).GetAwaiter().GetResult();
                check("WITNESS with a readable chime file the status carries no chime complaint",
                    readableStatus.StartsWith("✓", StringComparison.Ordinal) && !readableStatus.Contains("Chime:"));
            }
            finally
            {
                testModule.Shutdown();
                try { System.IO.Directory.Delete(chimeDirectory, true); } catch { }
            }

            // ---- questions by the clock (1.1.0): the join question, Done / Snooze, and the line they replaced ----
            // ReminderModule.QuestionsSelfTest.cs, on a RecordingHost that also answers ITrayQuestions and refuses,
            // as the host does, any question outside the ABI's rules.
            try { CheckQuestions(check); }
            catch (Exception ex) { check("questions: the checks ran to the end (" + ex.GetType().Name + ": " + ex.Message + ")", false); }
            finally { ReminderClock = () => DateTimeOffset.Now; }

            // ---- the Zoom slot (1.3.0): sign-in, token store, meetings, twins, the card and the move out of slot 5 ----
            // ReminderModule.ZoomSelfTest.cs. Nothing here reaches Zoom: a loopback browser and fixtures stand in.
            try { CheckZoom(check); }
            catch (Exception ex) { check("zoom: the checks ran to the end (" + ex.GetType().Name + ": " + ex.Message + ")", false); }

            detail = sb.ToString();
            return ok;
        }

        /// <summary>A caching source whose key the test switches and whose answer depends on the key it was
        /// handed (R-043): key "A" is a calendar that answers, anything else a target that fails. A one-hour
        /// interval, so only a key change or Invalidate kicks a refresh.</summary>
        private sealed class KeyedProbe : CachingCalendarSource
        {
            internal volatile string Key = "A";
            internal volatile Func<string, CalendarSnapshot> Answer;
            private int _starts;
            internal KeyedProbe() : base(TimeSpan.FromHours(1)) { }
            /// <summary>Attempts whose FetchCore has begun, for the RA-169 checks: a kick counts only once the
            /// pool has started it.</summary>
            internal int Starts { get { return System.Threading.Volatile.Read(ref _starts); } }
            public override string Name { get { return "keyed probe"; } }
            protected override string RefreshKey() { return Key; }
            protected override CalendarSnapshot FetchCore(string key, DateTimeOffset now)
            {
                System.Threading.Interlocked.Increment(ref _starts);
                Func<string, CalendarSnapshot> answer = Answer;
                return answer != null ? answer(key) : null;
            }
        }

        /// <summary>A custom-chime loader that records the thread it ran on and waits on a gate, so the self-test
        /// can prove Chime.Play returned while the read was still open and that the read was not on the caller's
        /// thread (F188). Bounded wait, so a forgotten gate costs seconds rather than a parked pool thread.</summary>
        private sealed class ChimeReadProbe
        {
            internal readonly System.Threading.ManualResetEventSlim Gate = new System.Threading.ManualResetEventSlim(false);
            private int _calls;
            internal volatile bool Completed;
            internal volatile int ThreadId;
            internal int Calls { get { return System.Threading.Volatile.Read(ref _calls); } }
            internal byte[] Load(string path, out string rejection)
            {
                rejection = null;
                System.Threading.Interlocked.Increment(ref _calls);
                ThreadId = Environment.CurrentManagedThreadId;
                Gate.Wait(TimeSpan.FromSeconds(10));
                Completed = true;
                return new byte[] { 1, 2, 3 };
            }
        }

        /// <summary>A companion manager that reports one pet on screen and refuses everything else, for the
        /// F199 check that a pet the module was never told about -- out before the module loaded -- still
        /// counts. Everything but OnScreenMix is the denying manager's answer.</summary>
        private sealed class OnePetOnScreenManager : ICompanionManager
        {
            private readonly ICompanionManager _deny = new DenyingCompanionManager();
            public string CompanionsDirectory { get { return _deny.CompanionsDirectory; } }
            public IReadOnlyList<CompanionTypeInfo> InstalledTypes() { return _deny.InstalledTypes(); }
            public bool TryReadTypeXml(string typeId, out string animationsXml, out string error) { return _deny.TryReadTypeXml(typeId, out animationsXml, out error); }
            public IReadOnlyList<CompanionCount> OnScreenMix() { return new List<CompanionCount> { new CompanionCount { TypeId = "sheep", Count = 1 } }; }
            public int MaxCompanions { get { return _deny.MaxCompanions; } }
            public bool IsAtMax { get { return _deny.IsAtMax; } }
            public bool SpawnOne(string typeId) { return _deny.SpawnOne(typeId); }
            public bool RemoveOne(string typeId) { return _deny.RemoveOne(typeId); }
            public bool ValidateXml(string animationsXml, out string error) { return _deny.ValidateXml(animationsXml, out error); }
            public ICompanionPreview SpawnPreview(string animationsXml, out string error) { return _deny.SpawnPreview(animationsXml, out error); }
            public bool InstallType(string typeId, string animationsXml, out string error) { return _deny.InstallType(typeId, animationsXml, out error); }
            public bool UninstallType(string typeId, out string error) { return _deny.UninstallType(typeId, out error); }
        }

        /// <summary>Run IcsUrlSource.Download against a loopback feed with a bound on how long the TEST waits,
        /// so a download that hangs -- the defect under test -- fails an assertion instead of hanging the
        /// suite. Returns a one-line outcome the assertion quotes.</summary>
        private static string BoundedDownload(string url, TimeSpan deadline, long maximumBytes, TimeSpan bound)
        {
            System.Threading.Tasks.Task<string> task = System.Threading.Tasks.Task.Run(
                () => IcsUrlSource.Download(url, deadline, maximumBytes));
            try
            {
                if (!task.Wait(bound))
                    return "hung past the " + ((int)bound.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s bound";
                return "returned " + (task.Result ?? "").Length.ToString(CultureInfo.InvariantCulture) + " chars";
            }
            catch (AggregateException ex)
            {
                Exception inner = ex.InnerException ?? ex;
                return "threw " + inner.GetType().Name + ": " + inner.Message;
            }
        }

        private delegate bool SelfCheckDelegate(out string detail);

        /// <summary>Writes a feed file, forces a re-read and returns the snapshot that landed, or null when the read
        /// did not land within 10 s. The source's 10 s interval keeps the second Fetch from kicking another read.</summary>
        private static CalendarSnapshot LandFeed(LocalJsonSource source, string path, string json)
        {
            System.IO.File.WriteAllText(path, json);
            source.Invalidate();
            source.Fetch();
            if (!System.Threading.SpinWait.SpinUntil(delegate { return !source.IsRefreshing; }, TimeSpan.FromSeconds(10))) return null;
            return source.Fetch();
        }

        /// <summary>Poll a caching source until its snapshot satisfies <paramref name="until"/>, or give up.
        /// Polling rather than a handshake because Fetch's contract IS "answer now, refresh behind you" --
        /// a test that waited on a signal would be testing something the source does not promise. Returns
        /// null on timeout so the caller's assertion fails rather than hanging the suite.</summary>
        private static CalendarSnapshot WaitForFeed(ICalendarSource source, Func<CalendarSnapshot, bool> until)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                CalendarSnapshot snap = source.Fetch();
                if (until(snap)) return snap;
                System.Threading.Thread.Sleep(15);
            }
            return null;
        }

        /// <summary>A caching source whose next answer the test chooses. Zero refresh interval, so every
        /// Fetch kicks a fresh background pass and the test never waits out a real one.</summary>
        private sealed class FeedRetentionProbe : CachingCalendarSource
        {
            internal CalendarSnapshot Next;
            private int _fetches;
            internal FeedRetentionProbe() : this(TimeSpan.Zero) { }
            /// <summary>A long interval makes it a source that answers from its cache, which is what the
            /// Invalidate checks need: a re-read that would have happened anyway proves nothing about the click.</summary>
            internal FeedRetentionProbe(TimeSpan interval) : base(interval) { }
            internal int Fetches { get { return System.Threading.Volatile.Read(ref _fetches); } }
            public override string Name { get { return "retention probe"; } }
            protected override string RefreshKey() { return ""; }
            protected override CalendarSnapshot FetchCore(string key, DateTimeOffset now)
            {
                System.Threading.Interlocked.Increment(ref _fetches);
                return Next;
            }
        }

        /// <summary>A caching source whose fetch blocks until the test releases THAT attempt (F186). Per-attempt
        /// gates, so the test chooses which attempt lands first and can prove the generation rule: a result from
        /// an abandoned attempt, landing after a newer one, is discarded. The deadline is milliseconds here and
        /// the interval an hour, so nothing but the stall can kick a second refresh. Every gate has a bounded
        /// wait behind it (15 s: long enough that a loaded machine cannot release an attempt before the test
        /// means to), so a failed assertion costs seconds rather than a parked thread for the run.</summary>
        private sealed class StallingProbe : CachingCalendarSource
        {
            internal readonly System.Threading.ManualResetEventSlim[] Gates =
            {
                new System.Threading.ManualResetEventSlim(false),   // index 0 unused: attempts count from 1
                new System.Threading.ManualResetEventSlim(false),
                new System.Threading.ManualResetEventSlim(false),
                new System.Threading.ManualResetEventSlim(false),
            };
            private int _starts;
            internal StallingProbe() : base(TimeSpan.FromHours(1)) { }
            internal int Starts { get { return System.Threading.Volatile.Read(ref _starts); } }
            public override string Name { get { return "stalling probe"; } }
            protected override string RefreshKey() { return ""; }
            protected override TimeSpan RefreshDeadline { get { return TimeSpan.FromMilliseconds(150); } }
            protected override CalendarSnapshot FetchCore(string key, DateTimeOffset now)
            {
                int attempt = System.Threading.Interlocked.Increment(ref _starts);
                if (attempt < Gates.Length) Gates[attempt].Wait(TimeSpan.FromSeconds(15));
                return new CalendarSnapshot
                {
                    Events = new List<CalendarEvent>
                    {
                        new CalendarEvent
                        {
                            Id = "attempt" + attempt.ToString(CultureInfo.InvariantCulture),
                            Title = "Stalled",
                            Start = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero),
                        },
                    },
                };
            }
            internal void ReleaseAll() { foreach (System.Threading.ManualResetEventSlim gate in Gates) gate.Set(); }
        }

        /// <summary>A caching source whose two clocks the test sets (N-audit-1106-291). <see cref="MonotonicNow"/> is the
        /// base's own reading plus <see cref="Elapsed"/>, so whatever the base measures with reaches the checks; the wall
        /// clock is <see cref="Wall"/> alone. One-hour interval (so a three-hour deadline): only the steps decide when a
        /// refresh is due. While <see cref="Hold"/> is set an attempt waits on <see cref="Gate"/>, bounded like
        /// StallingProbe's.</summary>
        private sealed class ClockProbe : CachingCalendarSource
        {
            internal TimeSpan Elapsed;
            internal DateTimeOffset Wall = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
            internal volatile bool Hold;
            internal readonly System.Threading.ManualResetEventSlim Gate = new System.Threading.ManualResetEventSlim(false);
            private int _starts;
            internal ClockProbe() : base(TimeSpan.FromHours(1)) { }
            internal int Starts { get { return System.Threading.Volatile.Read(ref _starts); } }
            public override string Name { get { return "clock probe"; } }
            protected override string RefreshKey() { return ""; }
            protected override TimeSpan MonotonicNow { get { return base.MonotonicNow + Elapsed; } }
            protected override DateTimeOffset WallClockUtc { get { return Wall; } }
            protected override CalendarSnapshot FetchCore(string key, DateTimeOffset now)
            {
                System.Threading.Interlocked.Increment(ref _starts);
                if (Hold) Gate.Wait(TimeSpan.FromSeconds(15));
                return new CalendarSnapshot
                {
                    Events = new List<CalendarEvent>
                    {
                        new CalendarEvent { Id = "c", Title = "Clock", Start = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero) },
                    },
                };
            }
        }

        /// <summary>N-audit-1106-291 through <see cref="ClockProbe"/>: an hour-interval source whose clock is set back and
        /// forward while time passes. Whether a Fetch kicked is read as Starts after the source is idle again, which
        /// is exact either way: a kick's FetchCore runs before its landing clears IsRefreshing.</summary>
        private static void CheckClockChanges(Action<string, bool> check)
        {
            var probe = new ClockProbe();
            Func<bool> idle = delegate
            {
                return System.Threading.SpinWait.SpinUntil(delegate { return !probe.IsRefreshing; }, TimeSpan.FromSeconds(10));
            };
            try
            {
                probe.Fetch();
                check("WITNESS clock: the first Fetch reads the feed", idle() && probe.Starts == 1);
                probe.Elapsed += TimeSpan.FromMinutes(30);
                probe.Fetch();
                check("WITNESS clock: half an hour later, inside the hour, Fetch answers from the cache",
                    idle() && probe.Starts == 1);

                // An hour and a half passes while the clock is set back three hours: by the wall clock the last read
                // is still an hour and a half in the future.
                probe.Wall -= TimeSpan.FromHours(3);
                probe.Elapsed += TimeSpan.FromHours(1);
                probe.Fetch();
                bool refreshed = idle() && probe.Starts == 2;
                check("clock: a clock set back three hours does not stop the feed refreshing once the hour is up ("
                      + probe.Starts.ToString(CultureInfo.InvariantCulture) + " reads)", refreshed);

                // A read that hangs, and four hours pass while the clock is set back another two.
                probe.Hold = true;
                probe.Elapsed += TimeSpan.FromHours(2);
                probe.Fetch();
                bool held = System.Threading.SpinWait.SpinUntil(delegate { return probe.Starts == 3; }, TimeSpan.FromSeconds(10));
                string startedAt = probe.Wall.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
                probe.Wall -= TimeSpan.FromHours(2);
                probe.Elapsed += TimeSpan.FromHours(4);
                CalendarSnapshot hung = probe.Fetch();
                check("clock: a read hung past its three-hour deadline is reported although the clock was set back meanwhile ("
                      + (hung == null ? "null" : hung.Error ?? "no error") + ")",
                    held && hung != null && hung.Error != null && hung.Error.Contains("has not completed"));
                check("clock: ...the report names the time the read started, as the wall clock read then",
                    hung != null && hung.Error != null && hung.Error.Contains("a refresh started at " + startedAt + " "));
                check("clock: ...and one more read is started",
                    System.Threading.SpinWait.SpinUntil(delegate { return probe.Starts == 4; }, TimeSpan.FromSeconds(10)));
                probe.Hold = false;
                probe.Gate.Set();
                bool drained = System.Threading.SpinWait.SpinUntil(delegate { return probe.OutstandingRefreshes == 0; }, TimeSpan.FromSeconds(10));

                // A read one minute old while the clock is set forward five hours: not a stall.
                // Counted from here, so this step does not depend on what the steps above started.
                probe.Gate.Reset();
                probe.Hold = true;
                probe.Elapsed += TimeSpan.FromHours(2);
                int before = probe.Starts;
                probe.Fetch();
                bool heldAgain = System.Threading.SpinWait.SpinUntil(delegate { return probe.Starts == before + 1; }, TimeSpan.FromSeconds(10));
                probe.Wall += TimeSpan.FromHours(5);
                probe.Elapsed += TimeSpan.FromMinutes(1);
                CalendarSnapshot young = probe.Fetch();
                check("clock: a clock set forward five hours neither reports a read one minute old as stalled nor starts another ("
                      + (young == null ? "null" : young.Error ?? "no error") + ", "
                      + probe.OutstandingRefreshes.ToString(CultureInfo.InvariantCulture) + " outstanding)",
                    drained && heldAgain && young != null && young.Error == null && probe.OutstandingRefreshes == 1);
            }
            finally
            {
                probe.Hold = false;
                probe.Gate.Set();
                System.Threading.SpinWait.SpinUntil(delegate { return probe.OutstandingRefreshes == 0; }, TimeSpan.FromSeconds(10));
            }
        }

        /// <summary>A caching source that records the thread every RefreshKey() call runs on and the key its
        /// FetchCore was handed (F192). In the shipped sources the getter behind RefreshKey reads the settings
        /// store, so the property under test is "only ever on the caller's thread".</summary>
        private sealed class KeyThreadProbe : CachingCalendarSource
        {
            private readonly List<int> _keyThreads = new List<int>();
            internal volatile string KeyGiven;
            internal KeyThreadProbe() : base(TimeSpan.Zero) { }
            public override string Name { get { return "key probe"; } }
            internal int[] KeyThreads { get { lock (_keyThreads) return _keyThreads.ToArray(); } }
            protected override string RefreshKey()
            {
                lock (_keyThreads) _keyThreads.Add(Environment.CurrentManagedThreadId);
                return "the-configured-path";
            }
            protected override CalendarSnapshot FetchCore(string key, DateTimeOffset now)
            {
                KeyGiven = key;
                return new CalendarSnapshot
                {
                    Events = new List<CalendarEvent>
                    {
                        new CalendarEvent { Id = "k", Title = "Keyed", Start = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero) },
                    },
                };
            }
        }

        /// <summary>A caching source whose read records the thread it ran on and waits on a gate, so the
        /// self-test can prove Fetch returned while the read was still running and that the read was not
        /// on the caller's thread (F205). The wait is bounded so a test that forgets the gate costs three
        /// seconds rather than a hang.</summary>
        private sealed class ThreadRecordingProbe : CachingCalendarSource
        {
            internal readonly System.Threading.ManualResetEventSlim Gate = new System.Threading.ManualResetEventSlim(false);
            internal volatile bool Started;
            internal volatile bool Completed;
            internal volatile int FetchThreadId;
            internal ThreadRecordingProbe() : base(TimeSpan.Zero) { }
            public override string Name { get { return "thread probe"; } }
            protected override string RefreshKey() { return ""; }
            protected override CalendarSnapshot FetchCore(string key, DateTimeOffset now)
            {
                FetchThreadId = Environment.CurrentManagedThreadId;
                Started = true;
                Gate.Wait(TimeSpan.FromSeconds(3));
                Completed = true;
                return new CalendarSnapshot
                {
                    Events = new List<CalendarEvent>
                    {
                        new CalendarEvent { Id = "t", Title = "Thread", Start = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero) },
                    },
                };
            }
        }
    }
}
