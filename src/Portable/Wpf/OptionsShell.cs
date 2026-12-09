using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Wpf
{
    /// <summary>
    /// Assembles the settings panes for the WPF window (S5b): a core Preferences pane (backed by LocalData)
    /// plus every module-contributed <see cref="OptionsPane"/> collected by the plugin host. Opened from the
    /// tray; coexists with the classic FormOptions dialog during the transition (FormOptions retires in a
    /// later S5 step). Kept tiny + separate so the pane assembly is unit-testable (--wpf-options-selftest).
    /// </summary>
    internal static class OptionsShell
    {
        public static void Open() { Open(null); }

        /// <summary>
        /// The one settings window, optionally landing on a specific pane by title (case-insensitive;
        /// unmatched or null falls back to the first pane), which is how a module-install restart reopens
        /// straight back onto the Modules pane. A second request activates the open one instead of building
        /// a rival.
        ///
        /// GUARDED HERE, NOT IN THE CALLERS, because the callers disagreed. ContextMenus.Options_Click
        /// set an `isOptionLoaded` flag that only About_Click ever read, so About-while-Options was
        /// refused and Options-while-Options was not; and the module-update balloon
        /// (StartUp.ShowBalloon -> OptionsShell.Open("Modules")) had no guard at all. ShowDialog
        /// disables the thread's other windows but does not stop the tray callback or a notification
        /// balloon arriving, so two windows really could sit over one LocalData.
        ///
        /// Losing an edit needed no race: each window's Apply writes from a `values` dictionary
        /// captured when ITS pane was built, so whichever was pressed last put the older snapshot
        /// back over the newer one, silently and in full.
        /// </summary>
        public static void Open(string initialPaneTitle)
        {
            if (_openWindow != null)
            {
                RedirectOpenWindow(_openWindow, initialPaneTitle);
                return;
            }

            OptionsWindow window;
            try
            {
                window = new OptionsWindow(CollectPanes(), initialPaneTitle);
            }
            catch (Exception ex)
            {
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, "WPF settings window failed: " + ex.Message);
                return;
            }

            // ShowDialog also dispatches unrelated UI callbacks. Let their exceptions reach LastChance.
            _openWindow = window;
            try { window.ShowDialog(); }
            finally { if (ReferenceEquals(_openWindow, window)) _openWindow = null; }
        }

        /// <summary>
        /// Send the open window to the caller's pane, unless the pane that is up has unsaved edits (F368)
        /// or a download in flight (RA-328). The caller is the module-update balloon or the restart reopen
        /// timer, so the redirect arrives unbidden over a pane the user may be halfway through editing, and
        /// it used to drop those edits without a word; a Companions or Modules download was cancelled the
        /// same way, the pane torn down before its status line could say so. Asked rather than decided: the
        /// balloon's pane is what they clicked for, and the edits or the download are what they were doing.
        /// Yes discards (or stops) and goes; anything else stays put. A title the window does not know is
        /// simply not shown, as before.
        /// </summary>
        private static void RedirectOpenWindow(OptionsWindow window, string paneTitle)
        {
            try
            {
                window.Activate();
                if (string.IsNullOrEmpty(paneTitle) || window.ShowPane(paneTitle) || !window.HasPane(paneTitle)) return;
            }
            catch (Exception ex)
            {
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, "Could not activate or redirect the open Settings window: " + ex.Message);
                return;
            }

            // The question dispatches other UI callbacks while it waits for the user's answer.
            string question = window.IsDirty
                ? "You have unsaved changes on the " + window.CurrentPaneTitle + " pane.\n\n" +
                  "Discard them and open " + paneTitle + "?"
                : "A download is still running on the " + window.CurrentPaneTitle + " pane.\n\n" +
                  "Stop it and open " + paneTitle + "?";
            var choice = System.Windows.MessageBox.Show(window,
                question,
                "Settings",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);
            if (choice == System.Windows.MessageBoxResult.Yes) window.ShowPane(paneTitle, true);
        }

        /// <summary>The settings window currently on screen, or null. UI thread only, like everything
        /// that touches a Window.</summary>
        private static OptionsWindow _openWindow;

        /// <summary>The About window currently on screen, or null; tracked as <see cref="_openWindow"/> is, so the exit
        /// path can close it. UI thread only.</summary>
        private static System.Windows.Window _openAbout;

        /// <summary>Close the open settings window and the open About window, if any. Called from the exit path (F312):
        /// each is modal on the UI thread, and left open it outlived the exit request, so the process sat behind a
        /// dialog with no tray icon to reach it by. The About window was missed (N-audit-1106-247): KillSheeps says a
        /// modal cannot outlive the exit request, and an Exit from the tray menu while About was up left it there.</summary>
        internal static void CloseOpenWindow()
        {
            OptionsWindow window = _openWindow;
            if (window != null) try { window.Close(); } catch { }
            System.Windows.Window about = _openAbout;
            if (about != null) try { about.Close(); } catch { }
        }

        /// <summary>True while the About window is up. Read by --wpf-options-selftest.</summary>
        internal static bool IsAboutOpen { get { return _openAbout != null; } }

        /// <summary>--wpf-options-selftest's seam: when set, it is handed the About window in place of ShowDialog, so the
        /// check can stand in for the modal loop (ask for the exit's close while the window is "up") without putting a
        /// window on the desktop. Null in the app.</summary>
        internal static Func<System.Windows.Window, bool?> ShowAboutForSelfTest;

        /// <summary>True while the settings window is up. Read by the About entry, which must not
        /// open a second modal over it.</summary>
        public static bool IsOpen { get { return _openWindow != null; } }

        /// <summary>Open the themed WPF About window (the modernization blurb, the usage/help section folded in
        /// from the former Help dialog, the Original/Legacy credits, and the active pet's author/title/version/
        /// info at the bottom). The tray's single "About / Help" entry calls this; mirrors <see cref="Open"/>.</summary>
        public static void OpenAbout(string author, string title, string version, string info)
        {
            AboutWindow window;
            try
            {
                window = new AboutWindow(author, title, version, info);
            }
            catch (Exception ex)
            {
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, "WPF About window failed: " + ex.Message);
                return;
            }

            _openAbout = window;
            try
            {
                Func<System.Windows.Window, bool?> show = ShowAboutForSelfTest;
                if (show != null) show(window);
                else window.ShowDialog();
            }
            finally { if (ReferenceEquals(_openAbout, window)) _openAbout = null; }
        }

        /// <summary>The window's sections: core Preferences fixed first, the Modules manager fixed second
        /// (S6 — it must exist even with zero modules installed), then the host Pets gallery (custom control)
        /// and every module's contributed schema pane sorted alphabetically by title. Alphabetizing the tail
        /// (rather than load order) means installing a module places it predictably rather than wherever the
        /// loader happened to enumerate its folder.</summary>
        internal static IReadOnlyList<ShellPane> CollectPanes()
        {
            var panes = new List<ShellPane>
            {
                new SchemaShellPane(BuildPreferencesPane()),
                new CustomShellPane("Modules", delegate { return new ModulesPaneControl(); }),
            };

            var rest = new List<ShellPane>
            {
                new CustomShellPane("Companions", delegate { return new CompanionsPaneControl(); }),
            };
            DesktopAICompanion.Plugins.CompanionHost host = Program.Mainthread != null ? Program.Mainthread.Host : null;
            if (host != null && host.OptionsPanes != null)
            {
                foreach (OptionsPane p in host.OptionsPanes)
                    if (p != null) rest.Add(new SchemaShellPane(p));
            }
            rest.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            panes.AddRange(rest);
            return panes;
        }

        /// <summary>
        /// Group name for the random-drop settings. A constant rather than four copies of the same string:
        /// the filter below matches on it, so a typo in any one field would silently leave that field on
        /// screen while the rest vanished.
        /// </summary>
        private const string DropSettingsGroup = "Fortune / insight drop";

        private const string DiagnosticsGroup = "Diagnostic log";
        private const string DiagnosticsCategoryGroup = "Diagnostic log — what to record";
        private const string DiagnosticsModuleGroup = "Diagnostic log — which modules";
        private const string CategoryFieldPrefix = "diagCat_";
        private const string ModuleFieldPrefix = "diagMod_";

        /// <summary>
        /// Field id -> category, one per LogCategory. GENERATED from the enum rather than written out, so a
        /// new category cannot be added to the code and forgotten in the pane: the two would then disagree
        /// silently, and the symptom would be a category nobody can turn off.
        /// </summary>
        private static IEnumerable<KeyValuePair<string, DesktopAICompanion.LogCategory>> DiagnosticCategoryFieldIds()
        {
            foreach (DesktopAICompanion.LogCategory c in
                     Enum.GetValues(typeof(DesktopAICompanion.LogCategory)))
                yield return new KeyValuePair<string, DesktopAICompanion.LogCategory>(
                    CategoryFieldPrefix + c.ToString(), c);
        }

        /// <summary>
        /// Field id -> module id, one per LOADED module. Generated for the same reason and one more: the
        /// set of installed modules changes at runtime, so a hand-written list would offer toggles for
        /// modules that are gone and none for the one just installed -- which is exactly the module someone
        /// is debugging when they come looking for this pane.
        /// </summary>
        private static IEnumerable<KeyValuePair<string, string>> DiagnosticModuleFieldIds()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DesktopAICompanion.Plugins.ModuleAdmission admission in AdmissionsSnapshot())
            {
                if (admission == null) continue;
                // The id the loader admitted the module as, never its live Info (codexg's round-4 delta review): no
                // module's getter is read, so one that throws cannot stop Preferences building or loading, and a
                // module that changes its live id keeps the switch its log lines are filed under.
                string id = (admission.Id ?? "").Trim();
                if (id.Length == 0 || !seen.Add(id)) continue;
                yield return new KeyValuePair<string, string>(ModuleFieldPrefix + id, id);
            }
        }

        private static List<SettingField> BuildDiagnosticCategoryFields()
        {
            var fields = new List<SettingField>();
            foreach (var pair in DiagnosticCategoryFieldIds())
                fields.Add(new SettingField
                {
                    Id = pair.Key,
                    Label = DescribeCategory(pair.Value),
                    Kind = SettingKind.Bool,
                    Group = DiagnosticsCategoryGroup,
                });
            return fields;
        }

        private static List<SettingField> BuildDiagnosticModuleFields()
        {
            var fields = new List<SettingField>();
            foreach (var pair in DiagnosticModuleFieldIds())
                fields.Add(new SettingField
                {
                    Id = pair.Key,
                    Label = pair.Value,
                    Kind = SettingKind.Bool,
                    Group = DiagnosticsModuleGroup,
                });
            return fields;
        }

        private static string DescribeCategory(DesktopAICompanion.LogCategory c)
        {
            switch (c)
            {
                case DesktopAICompanion.LogCategory.App:        return "App (launch, settings, updates)";
                case DesktopAICompanion.LogCategory.Companions: return "Companions (spawn, reload, library)";
                case DesktopAICompanion.LogCategory.Modules:    return "Modules (load, init, their own messages)";
                case DesktopAICompanion.LogCategory.Tray:       return "Tray icon";
                case DesktopAICompanion.LogCategory.Network:    return "Network (catalog, downloads)";
                case DesktopAICompanion.LogCategory.Audio:      return "Audio";
                case DesktopAICompanion.LogCategory.Animation:  return "Animation (very noisy — for skin authors)";
                default:                                        return c.ToString();
            }
        }

        /// <summary>UI polarity: a category absent from the muted list is logged. Animation is the one that
        /// defaults off, and "explicitly on" is stored as a leading '-' so both directions round-trip.</summary>
        internal static bool IsCategoryLogged(string muted, DesktopAICompanion.LogCategory c)
        {
            string name = c.ToString();
            foreach (string raw in (muted ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = raw.Trim();
                if (t.StartsWith("-", StringComparison.Ordinal) &&
                    string.Equals(t.Substring(1), name, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(t, name, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return c != DesktopAICompanion.LogCategory.Animation;
        }

        internal static bool IsModuleLogged(string muted, string moduleId)
        {
            foreach (string raw in (muted ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
                if (string.Equals(raw.Trim(), moduleId, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static string CollectMutedCategories(IReadOnlyDictionary<string, string> values)
        {
            var parts = new List<string>();
            foreach (var pair in DiagnosticCategoryFieldIds())
            {
                string v;
                if (!values.TryGetValue(pair.Key, out v)) continue;
                bool on;
                if (!bool.TryParse(v, out on)) continue;
                bool defaultOn = pair.Value != DesktopAICompanion.LogCategory.Animation;
                if (!on) parts.Add(pair.Value.ToString());
                else if (!defaultOn) parts.Add("-" + pair.Value.ToString());
            }
            return string.Join(";", parts.ToArray());
        }

        /// <summary>
        /// The muted-module list to persist: what this page shows, PLUS whatever it cannot show.
        ///
        /// <see cref="DiagnosticModuleFieldIds"/> walks the admitted modules, so a module that is installed
        /// but whose Init threw contributes no field at all. Rebuilding the whole string from the
        /// fields alone therefore DROPPED that module's mute, silently, on any Apply the user pressed
        /// for an unrelated reason -- and once the module was repaired its log lines came back on with
        /// nothing said. Two settings in the same Save already take this care for the same reason:
        /// defaultSpeakingCompanion and triggerSpeech both leave a saved choice alone rather than
        /// rewriting it from whatever happens to be on screen.
        /// </summary>
        private static string CollectMutedModules(IReadOnlyDictionary<string, string> values)
        {
            var parts = new List<string>();
            var onThisPage = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in DiagnosticModuleFieldIds())
            {
                onThisPage.Add(pair.Value);
                string v;
                if (!values.TryGetValue(pair.Key, out v)) continue;
                bool on;
                if (bool.TryParse(v, out on) && !on) parts.Add(pair.Value);
            }
            try
            {
                LocalData data = Program.MyData;
                string existing = data != null ? data.GetDiagnosticLogMutedModules() : null;
                if (!string.IsNullOrEmpty(existing))
                {
                    foreach (string raw in existing.Split(';'))
                    {
                        string id = (raw ?? "").Trim();
                        if (id.Length == 0) continue;
                        if (onThisPage.Contains(id)) continue;   // the page spoke for this one
                        if (parts.Contains(id)) continue;
                        parts.Add(id);
                    }
                }
            }
            catch (Exception) { }
            return string.Join(";", parts.ToArray());
        }

        /// <summary>
        /// Drop the random-drop settings when nothing is listening for a drop tick.
        ///
        /// The base never speaks on a drop by itself -- the tick exists purely to cue a module, and with no
        /// drop responder registered the timer fires into nothing. Showing "Randomly drop a fortune /
        /// insight" on a machine with neither Fortunes nor AI Brain installed offers a switch that cannot do
        /// anything, and the user reasonably reads the resulting silence as a bug.
        ///
        /// Asks the host a CAPABILITY question rather than checking for those two module ids. They are the
        /// only responders today, but the responder chain exists precisely so the host does not need to know
        /// which module answers, and an id list would hide these settings from a third module that registers
        /// one. Absent host (previews, self-tests) means no responders, so the settings stay hidden.
        /// </summary>
        private static List<SettingField> WithoutDeadDropSettings(List<SettingField> schema)
        {
            try
            {
                DesktopAICompanion.Plugins.CompanionHost host =
                    Program.Mainthread != null ? Program.Mainthread.Host : null;
                if (host != null && host.HasDropResponder) return schema;
            }
            catch { /* a settings pane must open even if the host is mid-teardown */ }
            schema.RemoveAll(f => f != null &&
                string.Equals(f.Group, DropSettingsGroup, StringComparison.Ordinal));
            return schema;
        }

        /// <summary>The core Preferences pane, rendered by the same schema mechanism as module panes and
        /// persisted through LocalData. Began as a minimal safe subset (S5b-1) and took the rest of the
        /// preferences over as FormOptions was retired. (This summary sat on the DropSettingsGroup const
        /// above until RA-319 moved it here.)</summary>
        internal static OptionsPane BuildPreferencesPane()
        {
            return BuildPreferencesPane(AudioOutput.EnumerateDevices(), null, null);
        }

        /// <summary>The self-tests' seam (setstart-1208 A12): when set, the Preferences Save hands it the run-at-startup
        /// refusal in place of the MessageBox, so a case reads what the user would be told without putting a window on the
        /// desktop. Null in the app.</summary>
        internal static Action<string> ShowStartupRefusalForSelfTest;

        /// <summary>What the Preferences Save says when the Run-key change is not confirmed (setstart-1208 A12, A15): a Set that
        /// failed was refused; a Set that completed but whose readback could not be read, or differs from the box, could not be
        /// confirmed, and that is all it says. A completed Set need not have written anything (an untick whose values another
        /// copy already removed writes nothing), and the readback may have been unreadable or different, so the words name no
        /// write and no particular readback result. The second sentence follows the store's own result, never the registry's.</summary>
        internal static string StartupRefusalText(bool setCompleted, bool otherSettingsSaved)
        {
            return (setCompleted
                    ? "Windows could not confirm the change to \"Run at Windows startup\"."
                    : "Windows refused the change to \"Run at Windows startup\": the HKCU Run key could not be written.") +
                "\n\n" + (otherSettingsSaved ? "The other settings were saved." : "The other settings could not be saved either.");
        }

        internal static OptionsPane BuildPreferencesPane(IEnumerable<KeyValuePair<string, string>> devices,
            Func<IEnumerable<KeyValuePair<string, string>>> responders, Action<string> applyDevice,
            Func<List<CompanionCountEntry>> onScreenMix = null,
            Func<IEnumerable<KeyValuePair<string, string>>> loadedModules = null)
        {
            // Audio output devices for the picker (enumerated fresh each open; first entry = default device).
            // Display names are de-duplicated so the enum options are unique; each maps back to its GUID.
            // Rebuilt inside Load() as well, with the saved GUID, so a saved device that is not listed gets an
            // entry of its own (N-settings-absent-choice-default-01); this first build is what the field starts with.
            List<KeyValuePair<string, string>> deviceList = devices == null
                ? new List<KeyValuePair<string, string>>() : devices.ToList();
            List<string> deviceNames;
            Dictionary<string, string> nameToGuid, guidToName;
            BuildDeviceOptions(deviceList, null, out deviceNames, out nameToGuid, out guidToName);
            var deviceField = new SettingField { Id = "audioDevice", Label = "Sound output device", Kind = SettingKind.Enum,
                Options = deviceNames.ToArray(), Group = "Sound" };

            // "Trigger Speech": which installed module speaks the pet's first right-click. Built from the
            // live poke-responder registrations, so a freshly-installed module appears here with no base
            // change. A saved module that is no longer installed stays visible. "Default & Random" lets
            // any responder handle the poke.
            List<string> speechSourceLabels;
            Dictionary<string, string> speechLabelToModule;
            Dictionary<string, string> speechModuleToLabel;
            BuildTriggerSpeechOptions(out speechSourceLabels, out speechLabelToModule, out speechModuleToLabel,
                responders: responders);
            var speechField = new SettingField { Id = "triggerSpeech", Label = "Trigger Speech", Kind = SettingKind.Enum,
                Options = speechSourceLabels.ToArray(), Group = "Speech" };

            // The speaker list is rebuilt inside Load() as well, because the pets on screen change while the
            // app runs; this first build is only what the field is constructed with.
            List<string> speakerLabels;
            Dictionary<string, string> speakerLabelToType, speakerTypeToLabel;
            BuildSpeakerOptions(out speakerLabels, out speakerLabelToType, out speakerTypeToLabel, onScreenMix);
            // Held by reference so Load() can refresh its Options in place before the field is rendered.
            var speakerField = new SettingField
            {
                Id = "defaultSpeakingCompanion",
                Label = "Companion that speaks for the app (reminders, fortunes)",
                Kind = SettingKind.Enum,
                Options = speakerLabels.ToArray(),
                Group = "Speech",
            };

            // Apply posts all three labels, including fallbacks for unavailable choices. Compare against
            // this pane's display snapshot even if the tray has since changed the same LocalData object.
            string shownSpeaker = null, shownModule = null, shownDevice = null;
            // Run at startup, as Load showed it. The Run-key value is shared by every copy of the app, so an Apply that
            // leaves the box as shown leaves the value alone (N-settings-run-at-startup-redirect-01).
            bool? shownStartup = null;

            return new OptionsPane
            {
                Title = "Preferences",
                Schema = WithoutDeadDropSettings(new List<SettingField>
                {
                    new SettingField { Id = "runAtStartup", Label = "Run at Windows startup", Kind = SettingKind.Bool, Group = "Startup & window" },
                    new SettingField { Id = "windowForeground", Label = "Bring collided window to front", Kind = SettingKind.Bool, Group = "Startup & window" },
                    new SettingField { Id = "stealFocus", Label = "Keep companion above the taskbar", Kind = SettingKind.Bool, Group = "Startup & window" },
                    // Says what it actually governs, which is SPAWN PLACEMENT and nothing else.
                    // The old parenthetical, "(they stay on the one they appear on)", was false:
                    // a drag to another monitor re-homes the companion (FormCompanion.EndDrag) and
                    // a fullscreen app on its screen relocates it to the nearest free one
                    // (RelocateToDisplay), and NEITHER consults this setting. The owner reported
                    // seeing exactly that with this setting off, which is how the wording was
                    // caught. Those two paths are deliberate and stay; only the promise was wrong.
                    new SettingField { Id = "multiscreen", Label = "Let companions spawn on any screen", Kind = SettingKind.Bool, Group = "Startup & window" },
                    // Says what it actually governs. BuildStartupSpawnPlan uses the saved pet MIX whenever there
                    // is one and only falls back to this count, so the old bare "Companions at startup" label claimed
                    // authority it does not have: set it to 2 with a six-pet mix and you still get six.
                    new SettingField { Id = "companionsAtStartup", Label = "Companions at startup (only when you haven't picked specific companions)", Kind = SettingKind.Int, Min = 1, Max = 16, Group = "Startup & window" },
                    // Per-pet size lives in the Pets module now (the size cycle on each pet card); the global
                    // scale stays only as the internal fallback for pets without an override, so it's no longer
                    // a Preferences field.
                    new SettingField { Id = "volume", Label = "Volume (0-10, 0 = mute)", Kind = SettingKind.Int, Min = 0, Max = 10, Group = "Sound" },
                    deviceField,
                    new SettingField { Id = "companionSounds", Label = "Play companion sounds (a companion's own sound effects)", Kind = SettingKind.Bool, Group = "Sound" },
                    new SettingField { Id = "notificationSounds", Label = "Play notification sounds (module chimes, e.g. reminders)", Kind = SettingKind.Bool, Group = "Sound" },
                    // Display-only (Info registers no reader, so it never comes back through Save). It is
                    // the one place a STALE pick can surface: the path is kept even when the file is gone,
                    // deliberately, so an unplugged drive does not erase the choice -- and without this row
                    // the only symptom of that would be the built-in playing when the user picked something
                    // else, which reads as the feature being broken.
                    new SettingField { Id = "notificationSoundInfo", Label = "Notification sound", Kind = SettingKind.Info, Group = "Sound" },
                    new SettingField { Id = "speech", Label = "Enable speech bubbles", Kind = SettingKind.Bool, Group = "Speech" },
                    new SettingField { Id = "speechSeconds", Label = "Speech duration (seconds)", Kind = SettingKind.Int, Min = 2, Max = 30, Group = "Speech" },
                    new SettingField { Id = "noRepeat", Label = "Don't repeat the same message twice in a row", Kind = SettingKind.Bool, Group = "Speech" },
                    // App 1.6.0: a module's question is a card by the clock, never a bubble; this only adds a plain
                    // line in a visible companion's bubble when the card first appears. Off by default (owner, 2026-10-15).
                    new SettingField { Id = "questionHeadsUp", Label = "When a module asks you something by the clock, a companion mentions it", Kind = SettingKind.Bool, Group = "Speech" },
                    speechField,
                    // Which pet speaks a message addressed to nobody in particular (a reminder, a fortune, the
                    // speech test). Every pet used to say it at the same instant, which read as a bug. Its
                    // Options are rebuilt on each open from the pets actually on screen, which works because
                    // OptionsWindow.PaneView.Build() calls Load() BEFORE it reads Schema.
                    speakerField,
                    new SettingField { Id = "randomDrop", Label = "Randomly drop a fortune / insight", Kind = SettingKind.Bool, Group = DropSettingsGroup },
                    new SettingField { Id = "randomDropMinutes", Label = "…every (minutes)", Kind = SettingKind.Int, Min = 1, Max = 9999, Group = DropSettingsGroup },
                    new SettingField { Id = "randomDropJitter", Label = "…plus or minus (minutes)", Kind = SettingKind.Int, Min = 0, Max = 9998, Group = DropSettingsGroup },
                    // These three are the only things here that reach the network unprompted, so each says so
                    // on its label and each can be turned off. All notify-only: nothing downloads or installs
                    // without the user clicking Update.
                    //
                    // The stored KEY stays monthlyModuleUpdateCheck even though the cadence is now weekly.
                    // Renaming it would drag a settings migration through three files to change a string
                    // nobody sees; the label is the part the user reads.
                    new SettingField { Id = "monthlyModuleUpdateCheck", Label = "Check weekly for module updates (tells you; never installs on its own)", Kind = SettingKind.Bool, Group = "Modules" },
                    new SettingField { Id = "companionUpdateCheck", Label = "Check weekly for companion updates (tells you; never installs on its own)", Kind = SettingKind.Bool, Group = "Modules" },
                    // Weekly, same as the other two. This was hourly, on the reasoning that missing a new
                    // because a user restarts expecting to be told, whereas content updates are not urgent.
                    new SettingField { Id = "appUpdateCheck", Label = "Check weekly for a new app version (tells you; never installs on its own)", Kind = SettingKind.Bool, Group = "Modules" },
                    new SettingField { Id = "diagLog", Label = "Write a diagnostic log (launch, modules, tray, errors \u2014 no message text)", Kind = SettingKind.Bool, Group = DiagnosticsGroup },
                    new SettingField { Id = "diagLogKb", Label = "\u2026maximum size of each log (KB)", Kind = SettingKind.Int, Min = 16, Max = 65536, Group = DiagnosticsGroup },
                    new SettingField { Id = "diagLogKeep", Label = "\u2026how many to keep (the previous one survives a restart)", Kind = SettingKind.Int, Min = 1, Max = 20, Group = DiagnosticsGroup },
                }).Concat(BuildDiagnosticCategoryFields()).Concat(BuildDiagnosticModuleFields()).ToList(),
                Load = delegate
                {
                    var d = new Dictionary<string, string>(StringComparer.Ordinal);
                    LocalData data = Program.MyData;
                    if (data != null)
                    {
                        d["volume"] = ((int)Math.Round(data.GetVolume() * 10.0)).ToString(CultureInfo.InvariantCulture);
                        d["windowForeground"] = data.GetWindowForeground() ? "true" : "false";
                        d["stealFocus"] = data.GetStealTaskbarFocus() ? "true" : "false";
                        d["multiscreen"] = data.GetMultiscreen() ? "true" : "false";
                        d["companionsAtStartup"] = data.GetAutoStartPets().ToString(CultureInfo.InvariantCulture);
                        d["companionSounds"] = data.GetPetSoundsEnabled() ? "true" : "false";
                        d["notificationSounds"] = data.GetNotificationSoundsEnabled() ? "true" : "false";
                        d["notificationSoundInfo"] = DescribeNotificationSound(data.GetNotificationSoundPath());
                        d["speech"] = data.GetSpeechEnabled() ? "true" : "false";
                        d["speechSeconds"] = data.GetSpeechDuration().ToString(CultureInfo.InvariantCulture);
                        d["noRepeat"] = data.GetSuppressRepeats() ? "true" : "false";
                        d["questionHeadsUp"] = data.GetQuestionHeadsUp() ? "true" : "false";
                        string savedModule = data.GetTriggerSpeechModule("");
                        BuildTriggerSpeechOptions(out speechSourceLabels, out speechLabelToModule, out speechModuleToLabel,
                            savedModule, responders, loadedModules);
                        speechField.Options = speechSourceLabels.ToArray();
                        string savedLabel;
                        d["triggerSpeech"] = shownModule = speechModuleToLabel.TryGetValue(savedModule ?? "", out savedLabel)
                            ? savedLabel
                            : TriggerSpeechDefaultLabel;
                        string savedGuid = data.GetAudioDeviceId();
                        if (string.IsNullOrEmpty(savedGuid)) savedGuid = Guid.Empty.ToString();
                        // A saved device that is not listed now (unplugged, disabled) is shown as its own entry
                        // rather than as the default device, so choosing the default is a change Apply saves
                        // (N-settings-absent-choice-default-01). The stored GUID is still not cleared by an
                        // Apply that leaves this field alone: the device may come back.
                        BuildDeviceOptions(deviceList, savedGuid, out deviceNames, out nameToGuid, out guidToName);
                        deviceField.Options = deviceNames.ToArray();
                        string curName;
                        d["audioDevice"] = shownDevice = guidToName.TryGetValue(savedGuid, out curName)
                            ? curName
                            : (deviceNames.Count > 0 ? deviceNames[0] : "");
                    }
                    bool startupRegistered = StartupRegistration.IsEnabled();
                    shownStartup = startupRegistered;
                    d["runAtStartup"] = startupRegistered ? "true" : "false";
                    if (data != null)
                    {
                        d["randomDrop"] = data.GetRandomDropEnabled() ? "true" : "false";
                        d["randomDropMinutes"] = data.GetRandomDropMinutes().ToString(CultureInfo.InvariantCulture);
                        d["randomDropJitter"] = data.GetRandomDropJitterMinutes().ToString(CultureInfo.InvariantCulture);
                        d["monthlyModuleUpdateCheck"] = data.GetMonthlyModuleUpdateCheck() ? "true" : "false";
                        d["companionUpdateCheck"] = data.GetPetUpdateCheck() ? "true" : "false";
                        d["appUpdateCheck"] = data.GetAppUpdateCheck() ? "true" : "false";
                        d["diagLog"] = data.GetDiagnosticLog() ? "true" : "false";
                        d["diagLogKb"] = data.GetDiagnosticLogMaxKilobytes().ToString(CultureInfo.InvariantCulture);
                        d["diagLogKeep"] = data.GetDiagnosticLogKeep().ToString(CultureInfo.InvariantCulture);
                        // Positive in the UI, muted in the model: a category absent from the muted list is
                        // shown ticked. Animation is the one that defaults OFF, and the model expresses
                        // "explicitly on" as a leading '-', so both directions round-trip.
                        foreach (var pair in DiagnosticCategoryFieldIds())
                            d[pair.Key] = IsCategoryLogged(data.GetDiagnosticLogMutedCategories(), pair.Value)
                                ? "true" : "false";
                        foreach (var pair in DiagnosticModuleFieldIds())
                            d[pair.Key] = IsModuleLogged(data.GetDiagnosticLogMutedModules(), pair.Value)
                                ? "true" : "false";

                        // Rebuild the speaker list from the pets on screen RIGHT NOW and refresh the field's
                        // Options in place. Safe because Build() calls this before it reads Schema; if that
                        // order ever changed the dropdown would silently freeze at its construction-time list,
                        // which is why a source invariant pins it.
                        // A saved choice whose pet is no longer out is shown as its own entry, never as the
                        // default label (N-settings-absent-choice-default-01): showing the default made choosing
                        // the default identical to leaving the field alone, so it was never saved. The stored id
                        // is still not cleared by an Apply that leaves this field alone: that pet may come back.
                        string savedSpeaker = data.GetDefaultSpeakingPet();
                        BuildSpeakerOptions(out speakerLabels, out speakerLabelToType, out speakerTypeToLabel, onScreenMix, savedSpeaker);
                        speakerField.Options = speakerLabels.ToArray();
                        string speakerLabel;
                        d["defaultSpeakingCompanion"] = shownSpeaker = speakerTypeToLabel.TryGetValue(savedSpeaker ?? "", out speakerLabel)
                            ? speakerLabel
                            : SpeakerDefaultLabel;
                    }
                    return d;
                },
                Save = delegate(IReadOnlyDictionary<string, string> values)
                {
                    LocalData data = Program.MyData;
                    if (data == null || values == null) return false;
                    bool ok = true;
                    string s; int n; bool b;
                    // The Run key is READ BACK after it is written (RA-320, RA-321). StartupRegistration.Set
                    // swallows every failure (it now also returns whether the write completed), so a Run key a
                    // policy has made read-only used to make Apply report success while the rebuilt pane
                    // silently un-ticked the box. TryReadEnabled reads both the current and the legacy value
                    // names, which Set removes, so the read-back is exact, and it says null for a key it cannot
                    // read. It lives outside the batch and outside `ok` on purpose: the registry is not the
                    // store, and the store's own result must keep meaning what the "could not be saved" dialog
                    // says. The refusal is said in its own words below, after the store has been written.
                    bool startupOk = true, startupWritten = false;
                    // Only a box changed from what Load showed is written: another copy may have registered or removed
                    // the shared value since, and an untouched box must not undo that.
                    if (values.TryGetValue("runAtStartup", out s) && bool.TryParse(s, out b) && b != shownStartup)
                    {
                        // Set's true means it completed, not that it wrote (A15): an untick whose values another copy has
                        // already removed writes nothing and still returns true.
                        startupWritten = StartupRegistration.Set(b);
                        // ONE confirmed result for the refusal below and for the baseline (setstart-1208 A8, A12): the write
                        // completed, and a readback that could be read equals the box. Anything else is a refusal. IsEnabled
                        // says false for a key it cannot read, so comparing it with an untick took a refused untick as held:
                        // no refusal was said, and the next Apply never retried it. The registry is not the store: a write
                        // that read back is the new baseline even if the batch below fails, so unticking after that Apply is
                        // still a change.
                        startupOk = startupWritten && StartupRegistration.TryReadEnabled() == b;
                        if (startupOk) shownStartup = b;
                    }
                    // ONE durable write for the whole page (F361). Each setter below used to write the full
                    // 1.17 MB document on its own, 22 times per Apply. Inside the batch the setters apply in
                    // memory; batch.Commit() is the write whose result `ok` carries, and it rolls every
                    // setter back on failure, so the read-back and dialog below keep meaning what they say.
                    bool audioDeviceChosen = false;   // set inside the batch, acted on after its commit (RA-322)
                    string nextSpeaker = shownSpeaker, nextModule = shownModule, nextDevice = shownDevice;
                    // Apply submits the entire form. Fields still showing this instance's old values
                    // must leave another instance's newer edits intact. Reset explicitly reapplies defaults.
                    using (LocalData.Batch batch = data.BeginBatch(reapplyUnchanged: false))
                    {
                    // The field shows the volume ROUNDED to tenths (Load above), and every Apply posts every field, so
                    // writing the posted tenth back unconditionally moved a stored volume off the 0.1 grid (an earlier
                    // version's setting, a hand edit) onto the grid on any unrelated Apply (N-audit-1106-260). A tenth equal
                    // to what Load showed is an untouched field and keeps the stored value; only a changed one is written.
                    if (values.TryGetValue("volume", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                    {
                        int tenth = Math.Max(0, Math.Min(10, n));
                        if (tenth != (int)Math.Round(data.GetVolume() * 10.0)) ok &= data.SetVolume(tenth / 10.0);
                    }
                    if (values.TryGetValue("windowForeground", out s) && bool.TryParse(s, out b)) ok &= data.SetWindowForeground(b);
                    if (values.TryGetValue("stealFocus", out s) && bool.TryParse(s, out b)) ok &= data.SetStealTaskbarFocus(b);
                    if (values.TryGetValue("multiscreen", out s) && bool.TryParse(s, out b)) ok &= data.SetMultiscreen(b);
                    if (values.TryGetValue("companionsAtStartup", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) ok &= data.SetAutoStartPets(Math.Max(1, Math.Min(16, n)));
                    if (values.TryGetValue("companionSounds", out s) && bool.TryParse(s, out b)) ok &= data.SetPetSoundsEnabled(b);
                    if (values.TryGetValue("notificationSounds", out s) && bool.TryParse(s, out b))
                    {
                        ok &= data.SetNotificationSoundsEnabled(b);
                        // Turning notification sounds off cuts a chime that is mid-play too, same as speech off.
                        if (!b) { try { if (Program.Mainthread != null) Program.Mainthread.StopAllModuleSound(); } catch { } }
                    }
                    if (values.TryGetValue("speech", out s) && bool.TryParse(s, out b))
                    {
                        ok &= data.SetSpeechEnabled(b);
                        // Switching speech OFF must also silence a module that is mid-utterance. There is no
                        // settings-changed event on IHost, so a voice module cannot notice on its own and
                        // would keep talking for the rest of the line the user just tried to stop.
                        if (!b) { try { if (Program.Mainthread != null) Program.Mainthread.StopAllModuleSound(); } catch { } }
                    }
                    if (values.TryGetValue("speechSeconds", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) ok &= data.SetSpeechDuration(Math.Max(2, Math.Min(30, n)));
                    if (values.TryGetValue("noRepeat", out s) && bool.TryParse(s, out b)) ok &= data.SetSuppressRepeats(b);
                    if (values.TryGetValue("questionHeadsUp", out s) && bool.TryParse(s, out b)) ok &= data.SetQuestionHeadsUp(b);
                    if (values.TryGetValue("monthlyModuleUpdateCheck", out s) && bool.TryParse(s, out b)) ok &= data.SetMonthlyModuleUpdateCheck(b);
                    if (values.TryGetValue("companionUpdateCheck", out s) && bool.TryParse(s, out b)) ok &= data.SetPetUpdateCheck(b);
                    if (values.TryGetValue("appUpdateCheck", out s) && bool.TryParse(s, out b)) ok &= data.SetAppUpdateCheck(b);
                    // Folded into ok like every other setter here (F369). These five discarded the durable
                    // result, so with the store read-only or holding a future-schema document an Apply that
                    // changed only logging fields greyed Apply out as a success, skipped the "could not be
                    // saved" dialog, and the Configure below then read the rolled-back values -- the running
                    // logger was told the OLD configuration while the user watched the tick land.
                    if (values.TryGetValue("diagLog", out s) && bool.TryParse(s, out b)) ok &= data.SetDiagnosticLog(b);
                    if (values.TryGetValue("diagLogKb", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                        ok &= data.SetDiagnosticLogMaxKilobytes(n);
                    if (values.TryGetValue("diagLogKeep", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                        ok &= data.SetDiagnosticLogKeep(n);
                    ok &= data.SetDiagnosticLogMutedCategories(CollectMutedCategories(values));
                    ok &= data.SetDiagnosticLogMutedModules(CollectMutedModules(values));
                    if (values.TryGetValue("defaultSpeakingCompanion", out s) && s != shownSpeaker)
                    {
                        string chosenType;
                        // An unrecognized label (the pet was removed while the window was open) leaves the
                        // saved choice alone rather than silently rewriting it to the default.
                        if (speakerLabelToType.TryGetValue(s ?? "", out chosenType))
                        {
                            ok &= data.SetDefaultSpeakingPet(chosenType);
                            nextSpeaker = s;
                        }
                    }
                    if (values.TryGetValue("triggerSpeech", out s) && s != shownModule)
                    {
                        string chosenModule;
                        // An unrecognized label (a module uninstalled while the window was open) leaves the
                        // saved choice alone rather than silently rewriting it to the default.
                        if (speechLabelToModule.TryGetValue(s ?? "", out chosenModule))
                        {
                            ok &= data.SetTriggerSpeechModule("", chosenModule);
                            nextModule = s;
                        }
                    }
                    string devGuid;
                    if (values.TryGetValue("audioDevice", out s) && s != shownDevice && nameToGuid.TryGetValue(s, out devGuid))
                    {
                        Guid gg;
                        // Store "" for the default device so it keeps following the default across device changes.
                        string toStore = (Guid.TryParse(devGuid, out gg) && gg == Guid.Empty) ? "" : devGuid;
                        ok &= data.SetAudioDeviceId(toStore);
                        audioDeviceChosen = true;
                        nextDevice = s;
                    }

                    // Random-drop cadence lives in settings.json now (S5c); edit the three fields as a set
                    // then nudge the running pet to re-arm its drop timer.
                    bool rdEnabled = data.GetRandomDropEnabled();
                    int rdMinutes = data.GetRandomDropMinutes();
                    int rdJitter = data.GetRandomDropJitterMinutes();
                    if (values.TryGetValue("randomDrop", out s) && bool.TryParse(s, out b)) rdEnabled = b;
                    if (values.TryGetValue("randomDropMinutes", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) rdMinutes = n;
                    if (values.TryGetValue("randomDropJitter", out s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) rdJitter = n;
                    ok &= data.SetRandomDrop(rdEnabled, rdMinutes, rdJitter);

                    if (ok) ok &= batch.Commit();
                    }   // the batch: every data.Set above is one write, committed on the line before this one
                    if (ok)
                    {
                        shownSpeaker = nextSpeaker;
                        shownModule = nextModule;
                        shownDevice = nextDevice;
                    }

                    // Apply immediately rather than at the next launch. The thing most often being
                    // diagnosed IS a launch, so "change the setting, reproduce, read the log" has to work
                    // without a restart in between. AFTER the commit, because these read the store's truth
                    // back: a failed commit has rolled the values back by now, and the logger must be told
                    // what is persisted, not what was asked for.
                    DesktopAICompanion.DiagnosticLog.Configure(
                        data.GetDiagnosticLog(),
                        data.GetDiagnosticLogMaxKilobytes(),
                        data.GetDiagnosticLogKeep(),
                        data.GetDiagnosticLogMutedCategories(),
                        data.GetDiagnosticLogMutedModules());
                    // The output device follows the STORE too, for the same reason (RA-322). It used to be
                    // applied inside the batch with the requested value, so a commit that failed (the store
                    // in its read-only fallback, the case F361 and F369 were built for) left the runtime on
                    // the new device and the store on the old, behind a dialog saying nothing was saved.
                    if (audioDeviceChosen)
                    {
                        try
                        {
                            if (applyDevice != null) applyDevice(data.GetAudioDeviceId());
                            else if (Program.Mainthread != null) Program.Mainthread.ApplyAudioDevice(data.GetAudioDeviceId());
                        }
                        catch { }
                    }
                    // Through the concrete type: the ICompanionRuntime cast this went through was a cast of
                    // the same public method on the same object (RA-311).
                    try { if (Program.Mainthread != null) Program.Mainthread.ReloadAiSettings(); } catch { }
                    try { ContextMenus.RefreshSpeechMenuItem(); } catch { }
                    if (!startupOk)
                    {
                        // Its own words, not the store's dialog, saying what became of the other settings: a store that
                        // refused them shows its own dialog too. The rebuilt pane shows the box as the Run key has it.
                        string startupRefusal = StartupRefusalText(startupWritten, ok);
                        try
                        {
                            if (ShowStartupRefusalForSelfTest != null) ShowStartupRefusalForSelfTest(startupRefusal);
                            else System.Windows.MessageBox.Show(startupRefusal,
                                "Settings", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                        }
                        catch { }
                    }
                    return ok;
                },
                Actions = BuildPreferencesActions(),
            };
        }

        internal const string TriggerSpeechDefaultLabel = "Default & Random";
        internal const string SpeakerDefaultLabel = "First companion on screen";

        /// <summary>
        /// Build the "companion that speaks for the app" dropdown from the pets ACTUALLY ON SCREEN, so it never
        /// offers a pet that cannot answer. The label is the pet's catalog display name where one is known,
        /// else its type id; the stored value is always the TYPE id, so a catalog rename cannot invalidate a
        /// saved choice. <see cref="SpeakerDefaultLabel"/> is always first and maps to "" (= the oldest pet
        /// out), which is also the runtime fallback when the chosen type is not currently on screen.
        ///
        /// Rebuilt on every pane open rather than once at construction, which is only possible because
        /// PaneView.Build() calls Load() BEFORE it reads Schema -- see the invariant covering that order.
        ///
        /// A <paramref name="savedSpeaker"/> that is not on screen gets an entry of its own, labelled with
        /// <see cref="SpeakerAbsentSuffix"/> and mapped to its type id, LAST, after the pets that are out
        /// (N-settings-absent-choice-default-01).
        /// </summary>
        internal static void BuildSpeakerOptions(
            out List<string> labels,
            out Dictionary<string, string> labelToType,
            out Dictionary<string, string> typeToLabel, Func<List<CompanionCountEntry>> onScreenMix = null,
            string savedSpeaker = null)
        {
            labels = new List<string> { SpeakerDefaultLabel };
            labelToType = new Dictionary<string, string>(StringComparer.Ordinal) { { SpeakerDefaultLabel, "" } };
            typeToLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "", SpeakerDefaultLabel } };

            AddOnScreenSpeakers(labels, labelToType, typeToLabel, onScreenMix);
            if (string.IsNullOrEmpty(savedSpeaker) || typeToLabel.ContainsKey(savedSpeaker)) return;
            string absentName = null;
            try { absentName = ContextMenus.TrayPetName(savedSpeaker); } catch { }
            if (string.IsNullOrWhiteSpace(absentName)) absentName = savedSpeaker;
            string absent = absentName + SpeakerAbsentSuffix;
            if (labelToType.ContainsKey(absent)) absent = absentName + " (" + savedSpeaker + ")" + SpeakerAbsentSuffix;
            int suffix = 2;
            while (labelToType.ContainsKey(absent))
                absent = absentName + " (" + savedSpeaker + ", " + suffix++ + ")" + SpeakerAbsentSuffix;
            labels.Add(absent);
            labelToType[absent] = savedSpeaker;
            typeToLabel[savedSpeaker] = absent;
        }

        /// <summary>The words after a saved speaker's name while that pet is not on screen.</summary>
        internal const string SpeakerAbsentSuffix = " (not on screen)";

        private static void AddOnScreenSpeakers(List<string> labels, Dictionary<string, string> labelToType,
            Dictionary<string, string> typeToLabel, Func<List<CompanionCountEntry>> onScreenMix)
        {
            if (Program.Mainthread == null && onScreenMix == null) return;
            List<CompanionCountEntry> mix = null;
            try { mix = onScreenMix == null ? Program.Mainthread.OnScreenMix() : onScreenMix(); } catch { }
            if (mix == null) return;

            foreach (CompanionCountEntry entry in mix)
            {
                if (entry == null) continue;
                string typeId = entry.Id ?? "";
                // "" in the mix means the active/default type; resolve it so it is a real, matchable id.
                if (typeId.Length == 0)
                    typeId = Program.MyData != null ? (Program.MyData.GetActivePetId() ?? "") : "";
                if (typeId.Length == 0 || typeToLabel.ContainsKey(typeId)) continue;

                string label = ContextMenus.TrayPetName(typeId);
                if (string.IsNullOrWhiteSpace(label)) label = typeId;
                // Keep labels unique so the closed Enum dropdown can round-trip them unambiguously.
                if (labelToType.ContainsKey(label)) label = label + " (" + typeId + ")";
                if (labelToType.ContainsKey(label)) continue;
                labels.Add(label);
                labelToType[label] = typeId;
                typeToLabel[typeId] = label;
            }
        }

        /// <summary>The label of a saved output device that is not among the devices listed now.</summary>
        internal const string AbsentDeviceLabel = "Saved output device (not available now)";

        /// <summary>The picker's system-default entry when the enumeration lists none.</summary>
        internal const string SystemDefaultDeviceLabel = "System default";

        /// <summary>
        /// The "Sound output device" options: each listed device under a unique display name mapped to its GUID, in the
        /// order listed (the first is the default device), and, when <paramref name="savedGuid"/> is a specific device
        /// that is not listed, <see cref="AbsentDeviceLabel"/> LAST, mapped to that GUID (N-settings-absent-choice-default-01).
        /// The default device's GUID (empty) never gets that entry: it is the fallback itself.
        /// </summary>
        internal static void BuildDeviceOptions(IList<KeyValuePair<string, string>> devices, string savedGuid,
            out List<string> names, out Dictionary<string, string> nameToGuid, out Dictionary<string, string> guidToName)
        {
            names = new List<string>();
            nameToGuid = new Dictionary<string, string>(StringComparer.Ordinal);
            guidToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // The system default (Guid.Empty, stored as "") is always a choice. The enumeration can return no default
            // entry, or none at all (AudioOutput.EnumerateDevices), and an absent saved device would then be the only
            // option, with no way back to the default (N-settings-absent-choice-default-01, review finding 2).
            var listed = new List<KeyValuePair<string, string>>(devices);
            if (!listed.Any(kv => Guid.TryParse(kv.Key, out Guid listedGuid) && listedGuid == Guid.Empty))
                listed.Insert(0, new KeyValuePair<string, string>(Guid.Empty.ToString(), SystemDefaultDeviceLabel));
            foreach (KeyValuePair<string, string> kv in listed)
            {
                string baseName = string.IsNullOrEmpty(kv.Value) ? kv.Key : kv.Value;
                string display = baseName;
                int suffix = 2;
                while (nameToGuid.ContainsKey(display)) display = baseName + " (" + (suffix++) + ")";
                names.Add(display);
                nameToGuid[display] = kv.Key;
                if (!guidToName.ContainsKey(kv.Key)) guidToName[kv.Key] = display;
            }
            Guid parsed;
            if (string.IsNullOrEmpty(savedGuid) || guidToName.ContainsKey(savedGuid) ||
                (Guid.TryParse(savedGuid, out parsed) && parsed == Guid.Empty)) return;
            string absent = AbsentDeviceLabel;
            int extra = 2;
            while (nameToGuid.ContainsKey(absent)) absent = AbsentDeviceLabel + " (" + (extra++) + ")";
            names.Add(absent);
            nameToGuid[absent] = savedGuid;
            guidToName[savedGuid] = absent;
        }

        /// <summary>
        /// Build the "Trigger Speech" dropdown's options from the modules that actually registered a poke
        /// responder this run. The label shown is the module's own display name (from its ModuleInfo) where
        /// one is known, else its id; the stored value is always the module id, so a rename of the display
        /// name never invalidates a saved setting. Always includes <see cref="TriggerSpeechDefaultLabel"/>
        /// first, mapping to "". A saved id with no responder keeps its own selectable label: the module's name and
        /// <see cref="TriggerSpeechSilentSuffix"/> when that module is loaded (installed, but it registered no responder),
        /// else the id and " (not loaded)" (F11(b) of N-hostrt-b-guard-followups-01: an installed module with no
        /// responder was called not installed). Loaded-only by lead decision (row 685): a module on disk that awaits a
        /// restart or recorded a load failure is not told apart from an absent id, so all three are labelled "not loaded",
        /// which is true of each, and none is called absent. <paramref name="loadedModules"/> is the loaded modules' id
        /// and display name; null reads the running host's, which a self-test without one sees as none.
        /// </summary>
        internal static void BuildTriggerSpeechOptions(
            out List<string> labels,
            out Dictionary<string, string> labelToModule,
            out Dictionary<string, string> moduleToLabel, string savedModule = null,
            Func<IEnumerable<KeyValuePair<string, string>>> responders = null,
            Func<IEnumerable<KeyValuePair<string, string>>> loadedModules = null)
        {
            labels = new List<string> { TriggerSpeechDefaultLabel };
            labelToModule = new Dictionary<string, string>(StringComparer.Ordinal) { { TriggerSpeechDefaultLabel, "" } };
            moduleToLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "", TriggerSpeechDefaultLabel } };

            var available = (responders == null ? TriggerSpeechResponders() : responders()).ToList();
            if (!string.IsNullOrEmpty(savedModule) &&
                !available.Any(pair => string.Equals(pair.Key, savedModule, StringComparison.OrdinalIgnoreCase)))
            {
                string loadedName = LoadedModuleName(savedModule, loadedModules);
                string missing = loadedName != null
                    ? loadedName + TriggerSpeechSilentSuffix
                    : savedModule + " (not loaded)";
                labels.Add(missing);
                labelToModule.Add(missing, savedModule);
                moduleToLabel.Add(savedModule, missing);
            }

            foreach (var pair in available)
            {
                string moduleId = pair.Key;
                if (string.IsNullOrEmpty(moduleId) || moduleToLabel.ContainsKey(moduleId)) continue;
                string name = string.IsNullOrWhiteSpace(pair.Value) ? moduleId : pair.Value;
                string label = name;
                if (labelToModule.ContainsKey(label)) label = name + " (" + moduleId + ")";
                int suffix = 2;
                while (labelToModule.ContainsKey(label)) label = name + " (" + moduleId + ", " + suffix++ + ")";
                labels.Add(label);
                labelToModule.Add(label, moduleId);
                moduleToLabel.Add(moduleId, label);
            }
        }

        /// <summary>The words after a saved trigger module's name while it is loaded but registered no responder.</summary>
        internal const string TriggerSpeechSilentSuffix = " (installed, does not answer a right-click)";

        /// <summary>The display name of the loaded module <paramref name="moduleId"/> (its id when it has no name), or null
        /// when no loaded module has that id. <paramref name="loadedModules"/> null reads the running host's modules.</summary>
        internal static string LoadedModuleName(string moduleId, Func<IEnumerable<KeyValuePair<string, string>>> loadedModules)
        {
            try
            {
                if (loadedModules == null) return AdmittedModuleName(moduleId, HostAdmissions());
                foreach (KeyValuePair<string, string> pair in loadedModules() ?? Enumerable.Empty<KeyValuePair<string, string>>())
                    if (string.Equals(pair.Key, moduleId, StringComparison.OrdinalIgnoreCase))
                        return string.IsNullOrWhiteSpace(pair.Value) ? pair.Key : pair.Value;
            }
            catch { /* a settings pane must open even if the host is mid-teardown */ }
            return null;
        }

        /// <summary>
        /// The running host's lookup (N-tray-trigger-speech-installed-01, codexg's round-3 delta review): the module the
        /// loader ADMITTED as <paramref name="moduleId"/> (ModuleAdmission.Id, never a live Info.Id, which a module can
        /// change after admission), named by that one module's Info.Name, or by its admitted id when that getter throws or
        /// gives no name. No other module's Info is read, so an unrelated module whose getter throws cannot make a loaded
        /// module read "not loaded" in the tray and Preferences, as reading every module's Info first did.
        /// </summary>
        internal static string AdmittedModuleName(string moduleId, IEnumerable<DesktopAICompanion.Plugins.ModuleAdmission> admissions)
        {
            if (string.IsNullOrEmpty(moduleId) || admissions == null) return null;
            foreach (DesktopAICompanion.Plugins.ModuleAdmission admitted in admissions)
            {
                if (admitted == null || !string.Equals(admitted.Id, moduleId, StringComparison.OrdinalIgnoreCase)) continue;
                string name = null;
                try
                {
                    DesktopAICompanion.Modules.ModuleInfo info = admitted.Module != null ? admitted.Module.Info : null;
                    name = info != null ? info.Name : null;
                }
                catch { /* this module's own getter: its admitted id still names it */ }
                return string.IsNullOrWhiteSpace(name) ? admitted.Id : name;
            }
            return null;
        }

        /// <summary>The admissions a self-test stands in for the running host's; null reads the host's.</summary>
        internal static Func<IEnumerable<DesktopAICompanion.Plugins.ModuleAdmission>> AdmissionsForSelfTest;

        private static IEnumerable<DesktopAICompanion.Plugins.ModuleAdmission> HostAdmissions()
        {
            Func<IEnumerable<DesktopAICompanion.Plugins.ModuleAdmission>> standIn = AdmissionsForSelfTest;
            if (standIn != null) return standIn();
            return Program.Mainthread != null ? Program.Mainthread.AdmittedModules
                : Enumerable.Empty<DesktopAICompanion.Plugins.ModuleAdmission>();
        }

        private static IEnumerable<KeyValuePair<string, string>> TriggerSpeechResponders()
        {
            DesktopAICompanion.Plugins.CompanionHost host = Program.Mainthread != null ? Program.Mainthread.Host : null;
            if (host == null) return Enumerable.Empty<KeyValuePair<string, string>>();
            return ResponderNames(host.PokeResponderModuleIds, AdmissionsSnapshot());
        }

        /// <summary>
        /// Each speech responder's module id and display name: the name of the module admitted under that id, else the id
        /// (codexg's round-4 delta review). Named one responder at a time through <see cref="AdmittedModuleName"/>, which
        /// reads only that module's Info and catches its own getter, so a module whose getter throws costs only its own
        /// name. Reading every module's Info first under one catch dropped the names of every responder after it.
        /// </summary>
        internal static List<KeyValuePair<string, string>> ResponderNames(IEnumerable<string> responderIds,
            IEnumerable<DesktopAICompanion.Plugins.ModuleAdmission> admissions)
        {
            List<DesktopAICompanion.Plugins.ModuleAdmission> admitted =
                (admissions ?? Enumerable.Empty<DesktopAICompanion.Plugins.ModuleAdmission>()).ToList();
            var named = new List<KeyValuePair<string, string>>();
            foreach (string moduleId in responderIds ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrEmpty(moduleId)) continue;
                string name = AdmittedModuleName(moduleId, admitted);
                named.Add(new KeyValuePair<string, string>(moduleId, name ?? moduleId));
            }
            return named;
        }

        /// <summary>The running host's admissions, or the self-test's stand-in, as a list; empty when they cannot be read.</summary>
        private static List<DesktopAICompanion.Plugins.ModuleAdmission> AdmissionsSnapshot()
        {
            try { return (HostAdmissions() ?? Enumerable.Empty<DesktopAICompanion.Plugins.ModuleAdmission>()).ToList(); }
            catch (Exception) { return new List<DesktopAICompanion.Plugins.ModuleAdmission>(); }
        }

        /// <summary>The Preferences pane's action buttons: choosing / clearing the notification sound, the
        /// two sound tests (see <see cref="TestSound"/> for why there are two), and a reset that restores
        /// the preferences on this page to their defaults (behind a confirmation).</summary>
        private static List<PaneAction> BuildPreferencesActions()
        {
            // Persists immediately, unlike the fields above it, which is the established shape for an
            // action on this pane (so does "Reset to default settings"). The alternative -- hold the pick
            // until Save -- would mean the Test sound button beside it previews a sound that is not the
            // one in the setting, which is precisely the confusion this whole feature exists to end.
            PaneAction choose = new PaneAction { Label = "Choose notification sound…", Group = "Sound" };
            choose.InvokeAsync = delegate
            {
                string picked = PickNotificationSoundFile();
                if (picked == null)
                {
                    choose.ReloadPaneAfter = false;
                    return System.Threading.Tasks.Task.FromResult("Notification sound unchanged.");
                }
                string result = ApplyNotificationSoundChoice(picked);
                // Only rebuild on success: a rebuild re-runs Load and would replace the refusal message
                // with a pane that looks like nothing happened, which is true but unhelpfully so.
                choose.ReloadPaneAfter = result.StartsWith("✓", StringComparison.Ordinal);
                return System.Threading.Tasks.Task.FromResult(result);
            };

            // The way back. A second button rather than an "empty selection", because a file picker has no
            // empty selection to offer: CheckFileExists means OK always returns a path, and Cancel has to
            // keep meaning "changed nothing" or an accidental Escape would silently reset the setting.
            PaneAction useBuiltIn = new PaneAction { Label = "Use the built-in sound", Group = "Sound" };
            useBuiltIn.InvokeAsync = delegate
            {
                useBuiltIn.ReloadPaneAfter = false;
                LocalData data = Program.MyData;
                if (data == null) return System.Threading.Tasks.Task.FromResult("✗ settings are unavailable.");
                bool wasBuiltIn = string.IsNullOrEmpty(data.GetNotificationSoundPath());
                bool saved = data.SetNotificationSoundPath("");
                useBuiltIn.ReloadPaneAfter = !wasBuiltIn;
                if (!saved || !string.IsNullOrEmpty(data.GetNotificationSoundPath()))
                    return System.Threading.Tasks.Task.FromResult(data.DescribeSaveFailure(
                        "✗ that couldn't be saved; the notification sound is unchanged."));
                return System.Threading.Tasks.Task.FromResult(wasBuiltIn
                    ? "Using the built-in sound." : "✓ back to the built-in sound.");
            };

            PaneAction reset = new PaneAction { Label = "Reset to default settings" };
            reset.InvokeAsync = delegate
            {
                var choice = System.Windows.MessageBox.Show(
                    "Reset all preferences on this page to their defaults?\n\n" +
                    "This restores the startup, window, sound, speech, and fortune-drop settings shown here. " +
                    "It does not remove any companions, per-companion sizes, or the AI Brain module's settings.",
                    "Reset settings",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning);
                if (choice != System.Windows.MessageBoxResult.Yes)
                {
                    reset.ReloadPaneAfter = false;
                    return System.Threading.Tasks.Task.FromResult("Cancelled — nothing was reset.");
                }
                string status = ResetToDefaultSettings();
                // Rebuild the pane so the fields visibly snap to their defaults (the reset is already saved).
                reset.ReloadPaneAfter = true;
                return System.Threading.Tasks.Task.FromResult(status);
            };
            return new List<PaneAction>
            {
                choose,
                useBuiltIn,
                new PaneAction { Label = "Test sound", InvokeAsync = delegate { return System.Threading.Tasks.Task.FromResult(TestSound()); }, Group = "Sound" },
                new PaneAction { Label = "Test output device", InvokeAsync = delegate { return System.Threading.Tasks.Task.FromResult(TestOutputDevice()); }, Group = "Sound" },
                reset,
            };
        }

        /// <summary>
        /// "Test sound" now previews the NOTIFICATION SOUND — the file the user chose, or the built-in —
        /// through the same three layers a module's notification passes.
        ///
        /// It honours the master switch and the volume deliberately. A preview that bypassed them would be
        /// the one place in the app where the sound you hear is not the sound you get, and the two
        /// settings most likely to be the reason a reminder was silent are exactly the two it would hide.
        /// So when a layer stops it, the button names that layer instead of playing anyway.
        ///
        /// The 440 Hz tone did not disappear: it answers a different question ("is anything coming out of
        /// the device I picked?"), and it answers it by ignoring mute and volume, which is what makes it
        /// worthless as a preview and indispensable as a diagnostic. It is the button below this one.
        ///
        /// Both read SAVED state, like the old tone did — the pane's unsaved edits are not visible from
        /// here — which is why the refusals say to save the page first rather than claiming the setting is
        /// off when the checkbox on screen says otherwise.
        /// </summary>
        private static string TestSound()
        {
            try
            {
                if (Program.Mainthread == null) return "No running companion to play through.";
                switch (Program.Mainthread.PreviewNotificationSound())
                {
                    case NotificationOutcome.Played:
                        return "✓ played the notification sound.";
                    case NotificationOutcome.SwitchedOff:
                        return "✗ notification sounds are off above (turn them on and Save, then test).";
                    case NotificationOutcome.Muted:
                        return "✗ the volume above is 0 (raise it and Save, then test).";
                    case NotificationOutcome.NoSettings:
                        return "✗ settings are unavailable.";
                    case NotificationOutcome.Failed:
                        return "✗ playing it failed — see the diagnostic log.";
                    default:
                        return "✗ nothing came out; try Test output device.";
                }
            }
            catch (Exception ex) { return "✗ couldn't play: " + ex.Message; }
        }

        /// <summary>Play the fixed 440 Hz tone through the chosen output device. Ignores mute and the
        /// master volume by design (AudioOutput.PlayTestTone): this is the "is the device alive" test, and
        /// a silent answer to it has to mean the DEVICE is silent.</summary>
        private static string TestOutputDevice()
        {
            try
            {
                if (Program.Mainthread == null) return "No running companion to play through.";
                Program.Mainthread.PlayTestSound();
                return "Played a test tone on the selected output.";
            }
            catch (Exception ex) { return "Couldn't play: " + ex.Message; }
        }

        /// <summary>What the Sound card shows for the current pick. Names a missing file rather than
        /// hiding it: the path is kept when the file goes away (see NormalizeNotificationSoundPath), so
        /// this row is the only warning the user gets that tonight's reminder will chime with the
        /// built-in.</summary>
        internal static string DescribeNotificationSound(string path)
        {
            if (string.IsNullOrEmpty(path)) return "Built-in chime";
            string name;
            try { name = System.IO.Path.GetFileName(path); }
            catch (Exception) { name = path; }
            if (string.IsNullOrEmpty(name)) name = path;
            // Three states, not two. This runs inside the pane's Load(), which PaneView.Build() calls on the
            // WPF UI THREAD, and File.Exists against an unreachable UNC path blocks on the SMB connect
            // timeout -- tens of seconds of frozen settings window for a user whose NAS is asleep. So the
            // probe is bounded, and a probe that did not finish reports NEITHER present nor missing: calling
            // a timeout "missing" would put a false ✗ on a file that is sitting there perfectly well.
            bool? there = FileExistsBounded(path, FileProbeMs);
            if (there == null) return name + " (on a drive that did not answer)";
            return there.Value ? name : ("✗ " + name + " is missing — the built-in chime will play");
        }

        /// <summary>How long a settings pane will wait for the filesystem before giving up on it. Generous
        /// for anything local (a fixed disk answers in microseconds) and far below the ~20s an unreachable
        /// UNC path costs.</summary>
        private const int FileProbeMs = 400;

        /// <summary>
        /// File.Exists with a deadline: true, false, or null for "did not answer in time".
        ///
        /// The worker is deliberately abandoned rather than aborted when it overruns. It is a thread-pool
        /// thread blocked in a syscall that will return on its own, and there is no way to cancel a blocking
        /// File.Exists; waiting for it is the exact thing this method exists to avoid.
        /// </summary>
        internal static bool? FileExistsBounded(string path, int timeoutMs)
        {
            if (string.IsNullOrEmpty(path)) return false;
            // Read once, here, on the caller's thread, so the worker cannot see the self-test put it back half way.
            Func<string, bool> exists = FileExistsProbe ?? System.IO.File.Exists;
            return ProbeBounded(delegate { return exists(path); }, timeoutMs);
        }

        /// <summary>The filesystem call <see cref="FileExistsBounded"/> makes: File.Exists. A seam for
        /// --wpf-options-selftest only, which hands it a call that blocks so the check drives
        /// <see cref="DescribeNotificationSound"/>, the path Preferences' Load takes, end to end (N-audit-1106-030):
        /// a deadline asserted on ProbeBounded alone passed with either caller made unbounded again.</summary>
        internal static Func<string, bool> FileExistsProbe = System.IO.File.Exists;

        /// <summary>
        /// The deadline itself, with the filesystem call passed in.
        ///
        /// Split out so the self-test can hand it something that is GUARANTEED to block. Testing this
        /// against a real unreachable UNC path looked reasonable and was worthless: the first call took the
        /// full 400ms, and the second returned in 2ms because Windows had cached the unreachable host. A
        /// timing assertion that the unbounded version also passes is not a test, and that is precisely what
        /// the mutation run showed.
        /// </summary>
        internal static bool? ProbeBounded(Func<bool> probe, int timeoutMs)
        {
            if (probe == null) return false;
            try
            {
                bool result = false;
                var done = new System.Threading.ManualResetEventSlim(false);
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    try { result = probe(); }
                    catch (Exception) { result = false; }
                    finally { try { done.Set(); } catch (ObjectDisposedException) { } }
                });
                if (!done.Wait(timeoutMs))
                {
                    // NOT DISPOSED HERE, deliberately. The worker is abandoned, not cancelled, and it
                    // still holds this event: disposing now races its Set() in the finally above, which
                    // is why that finally swallows ObjectDisposedException. Nothing is leaked by leaving
                    // it: ManualResetEventSlim allocates no kernel object unless its WaitHandle property
                    // is read, and neither path here reads it (F370, RA-323).
                    return null;
                }
                // The worker has signalled and cannot touch it again, so this is the one path where
                // disposing is safe. Hygiene, not a leak fix: with WaitHandle never read there is no
                // kernel handle behind this event, and Dispose only marks it unusable. The earlier
                // comment here justified the call with a kernel handle left to the finalizer, which the
                // type never creates on this path (F370, RA-323).
                done.Dispose();
                return result;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Show the picker and return the chosen path, or null for "the user changed nothing".
        /// A failure to even open the dialog is also null: there is no pick to report on, and the caller's
        /// "unchanged" is the truth in both cases.</summary>
        private static string PickNotificationSoundFile()
        {
            try
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Choose a notification sound",
                    // The same filter Reminder's chime picker offers, because a user who has set one of
                    // these has already learned what this app accepts.
                    Filter = "Audio files (*.mp3;*.wav)|*.mp3;*.wav|All files (*.*)|*.*",
                    CheckFileExists = true,
                };
                LocalData data = Program.MyData;
                string current = data != null ? data.GetNotificationSoundPath() : "";
                if (!string.IsNullOrEmpty(current))
                {
                    // Open where the last pick came from. Wrapped because the folder may be gone, and a
                    // dead InitialDirectory must cost the default location, not the dialog.
                    try
                    {
                        dialog.InitialDirectory = System.IO.Path.GetDirectoryName(current);
                        dialog.FileName = System.IO.Path.GetFileName(current);
                    }
                    catch (Exception) { }
                }
                return dialog.ShowDialog() == true ? (dialog.FileName ?? "").Trim() : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Validate a picked file and persist it. Split from the dialog so the half that matters — a file
        /// that is not decodable audio is refused HERE, not at play time — is reachable from
        /// --audio-selftest, which has no window to open a picker in.
        ///
        /// Validation runs BEFORE the settings lookup on purpose, and the order is load-bearing: swap them
        /// and a build with no settings reports "settings are unavailable" for rubbish input, which looks
        /// exactly like a build that validated the file and then hit an unrelated problem.
        /// </summary>
        internal static string ApplyNotificationSoundChoice(string path)
        {
            string problem = NotificationSound.Validate(path);
            if (problem != null) return "✗ " + problem;
            LocalData data = Program.MyData;
            if (data == null) return "✗ settings are unavailable.";
            bool persisted = data.SetNotificationSoundPath(path);
            // Read back the normalized choice as well. A failed reapply can leave this instance
            // showing the requested path even though the durable write was refused.
            string saved = data.GetNotificationSoundPath();
            if (!persisted || !string.Equals(saved, (path ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                return data.DescribeSaveFailure("✗ that path couldn't be saved.");
            return "✓ notification sound set: " + DescribeNotificationSound(saved);
        }

        /// <summary>The Reset action's body without its confirmation dialog, for --preferences-selection-selftest, which
        /// drives it only once a probe save has been refused (N-settings-unreadable-refusal-01).</summary>
        internal static string ResetToDefaultSettingsForSelfTest() { return ResetToDefaultSettings(); }

        /// <summary>Restore the preferences shown on this page to their defaults. Scoped on purpose: the
        /// pet payload (loaded pet XML/images), per-pet sizes/mutes, and the AI Brain module's own settings
        /// are left alone — only the core preference fields + the fortune-drop cadence shown here are reset,
        /// then persisted. The pane is rebuilt afterward so the new values show.</summary>
        private static string ResetToDefaultSettings()
        {
            try
            {
                LocalData data = Program.MyData;
                if (data == null) return "Settings are unavailable.";

                // Core preferences: pull each default from a fresh document, apply via the validated setters
                // (so nothing outside the preference fields — pet XML, pet mix, etc. — is touched).
                AppSettingsDocument def = AppSettingsDocument.CreateDefault();
                // ONE durable write for the whole reset (F361), and one that can be reported: the setters
                // used to write the full document twenty times over and their results were discarded, so
                // a store that could not save rebuilt the pane over values that had not moved. The commit is
                // the write; everything below the batch reads the store back, so it runs after the commit.
                using (LocalData.Batch batch = data.BeginBatch(reapplyUnchanged: true))
                {
                    bool ready = true;
                    ready &= data.SetVolume(def.Volume);
                    ready &= data.SetWindowForeground(def.WindowForeground);
                    ready &= data.SetStealTaskbarFocus(def.StealTaskbarFocus);
                    ready &= data.SetMultiscreen(def.MultiScreen);
                    ready &= data.SetAutoStartPets(def.AutoStartPets);
                    // NOT the global ScaleLevel (RA-325), for the F371 reason below: the page shows no global
                    // size (the schema comment says the level stays only as the fallback behind per-companion
                    // sizes), so the only way a user holds a non-default one is a classic-build migration or a
                    // hand edit, and the button promises to restore "the settings shown here" and to leave
                    // per-companion sizes alone.
                    ready &= data.SetPetSoundsEnabled(def.PetSoundsEnabled ?? true);
                    ready &= data.SetNotificationSoundsEnabled(def.NotificationSoundsEnabled ?? true);
                    // Back to the built-in chime. The chosen FILE is not touched -- it is the user's, sitting
                    // wherever they keep it; this page only forgets that it was pointing at it.
                    ready &= data.SetNotificationSoundPath(def.NotificationSoundPath ?? "");
                    ready &= data.SetSpeechEnabled(def.SpeechEnabled);
                    ready &= data.SetSpeechDuration(def.SpeechDurationSeconds);
                    ready &= data.SetSuppressRepeats(def.SuppressRepeats ?? true);
                    ready &= data.SetQuestionHeadsUp(def.QuestionHeadsUp ?? false);
                    // NOT the theme (F371). themeMode has had no control on this page since the Theme dropdown
                    // was dropped (2026-08-07: the window follows the OS, the plumbing stays dormant), so the
                    // only way a user holds a non-default value is by editing settings.json, and the
                    // confirmation text names the "settings shown here". Resetting it here reverted that
                    // hand-edit silently, visible only on the next open.
                    ready &= data.SetAudioDeviceId(def.AudioDeviceId);

                    // THE REST OF THE PAGE. These were missing, and their absence was invisible: the
                    // button says "Reset all preferences on this page", the pane rebuilds underneath it,
                    // and a field that did not move looks exactly like a field whose default is what it
                    // already held. The update checks and the whole diagnostic-log group are preferences
                    // shown on this page and carry none of the reasons the exclusions below do.
                    ready &= data.SetMonthlyModuleUpdateCheck(def.MonthlyModuleUpdateCheck ?? true);
                    ready &= data.SetAppUpdateCheck(def.AppUpdateCheck ?? true);
                    ready &= data.SetPetUpdateCheck(def.PetUpdateCheck ?? true);
                    ready &= data.SetDiagnosticLog(def.DiagnosticLog ?? true);
                    ready &= data.SetDiagnosticLogMaxKilobytes(def.DiagnosticLogMaxKilobytes);
                    ready &= data.SetDiagnosticLogKeep(def.DiagnosticLogKeep);
                    ready &= data.SetDiagnosticLogMutedCategories(def.DiagnosticLogMutedCategories ?? "");
                    ready &= data.SetDiagnosticLogMutedModules(def.DiagnosticLogMutedModules ?? "");
                    // The global "companion that speaks for the app" is a preference on this page, and the
                    // confirmation text promises the reset restores the SPEECH settings shown here. The
                    // per-pet triggerSpeech entries below are excluded for a stated reason; this one carried
                    // none of it and was simply missed.
                    ready &= data.SetDefaultSpeakingPet(def.DefaultSpeakingPet ?? "");
                    // Poke speaker back to "Default & Random" (the global entry; per-pet entries, when they
                    // exist, are pet configuration rather than a preference on this page).
                    ready &= data.SetTriggerSpeechModule("", "");
                    // Fortune/insight drop cadence (settings.json, S5c): the three drop fields shown on this page.
                    ready &= data.SetRandomDrop(def.RandomDropEnabled ?? false, def.RandomDropMinutes ?? 15, def.RandomDropJitterMinutes ?? 3);

                    if (!ready || !batch.Commit())
                        return data.DescribeSaveFailure("Reset failed: the settings could not be saved, so nothing was changed.");
                }

                // RE-APPLIED, exactly as Save does it and for the same reason. Writing the five settings
                // above without this left the running logger on the old configuration: the pane rebuild
                // showed the restored values, so switching logging off and pressing Reset brought the
                // checkbox back ticked while nothing was recorded until the next launch -- and the thing
                // most often being diagnosed IS a launch. Same for the size cap, the keep count and every
                // category or module mute. Read back from `data` rather than from `def` so the clamps in
                // the setters are the single source of what the logger is told.
                DesktopAICompanion.DiagnosticLog.Configure(
                    data.GetDiagnosticLog(),
                    data.GetDiagnosticLogMaxKilobytes(),
                    data.GetDiagnosticLogKeep(),
                    data.GetDiagnosticLogMutedCategories(),
                    data.GetDiagnosticLogMutedModules());

                // Run-at-startup lives in the registry, not the settings doc; default is off. Read back, as
                // Save does (RA-320): Set swallows, and a Run key that cannot be written left the pane
                // rebuilt with the box still ticked and nothing said.
                bool startupCleared = true;
                try { StartupRegistration.Set(false); startupCleared = !StartupRegistration.IsEnabled(); } catch { }
                // Apply the reset output device to the running pet right away, from the store (the commit
                // above succeeded, so this is the value on disk).
                try { if (Program.Mainthread != null) Program.Mainthread.ApplyAudioDevice(data.GetAudioDeviceId()); } catch { }
                // ...and re-arm the running pet's drop timer on the reset cadence (through the concrete type,
                // RA-311: the cast was of the same public method).
                try { if (Program.Mainthread != null) Program.Mainthread.ReloadAiSettings(); } catch { }

                try { ContextMenus.RefreshSpeechMenuItem(); } catch { }
                if (!startupCleared)
                    return "Reset, but Windows refused to clear \"Run at Windows startup\": the HKCU Run key could not be written.";
                return "";   // no status text needed: the pane rebuild shows the restored values
            }
            catch (Exception ex) { return "Reset failed: " + ex.Message; }
        }
    }
}
