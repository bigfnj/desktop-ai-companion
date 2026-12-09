using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion
{
    /// <summary>
    /// --wpf-options-selftest (S5b): proves the WPF settings shell's schema renderer without showing a
    /// window. Asserts OptionsShell assembles the core Preferences pane, and that PaneView renders all five
    /// SettingKind controls and round-trips values Load -> controls -> Collect (with Secret staying
    /// write-only: a blank secret box is omitted on collect). Runs on the process's STA main thread (WPF
    /// control construction requires STA); creates a WPF Application if none exists so theme resources resolve.
    /// </summary>
    internal static partial class WpfOptionsSelfTest
    {
        public static bool Run()
        {
            var sb = new StringBuilder();
            // Before any case: Windows startup registration goes to a key this run claimed, or nothing runs (setref-1207
            // rounds 6 and 7; a Preferences Apply posting runAtStartup writes the Run key the redirect names).
            bool ok = RunWithStartupRedirect(sb, StartupGuardLabel, startupRunKey => RunCases(sb, startupRunKey));
            return WriteOptionsResult(sb, ok);
        }

        private static bool RunCases(StringBuilder sb, string startupRunKey)
        {
            bool ok = true;
            try
            {
                if (System.Windows.Application.Current == null)
                {
                    try { new System.Windows.Application(); } catch { }
                }

                ok &= CatalogButtons(sb);

                // 1) OptionsShell assembles the window sections: Preferences fixed first, Modules fixed
                // second (S6 -- it must exist even with zero modules installed), then every remaining pane
                // (the Companions custom control today, plus any module-contributed schema panes) alphabetized.
                IReadOnlyList<DesktopAICompanion.Wpf.ShellPane> panes = DesktopAICompanion.Wpf.OptionsShell.CollectPanes();
                ok &= Check(sb, "collect yields Preferences first (schema pane, has Apply)",
                    panes != null && panes.Count >= 1 && panes[0] != null && panes[0].Title == "Preferences" && panes[0].HasApply);
                ok &= Check(sb, "collect yields Modules second (custom control, no Apply)",
                    panes != null && panes.Count >= 2 && panes[1] != null && panes[1].Title == "Modules" && !panes[1].HasApply);

                // The random-drop settings are dead UI with no module listening for a drop tick: the base
                // never speaks on one itself. This self-test runs with no host and therefore no responders,
                // which is exactly the "neither Fortunes nor AI Brain installed" case, so the three fields
                // must be absent. Asserting the FIELDS rather than the group heading, because the heading is
                // rendered from whatever fields survive.
                var prefs = DesktopAICompanion.Wpf.OptionsShell.BuildPreferencesPane();
                var dropIds = new System.Collections.Generic.List<string>();
                if (prefs != null && prefs.Schema != null)
                    foreach (var f in prefs.Schema)
                        if (f != null && f.Id != null && f.Id.StartsWith("randomDrop", StringComparison.Ordinal))
                            dropIds.Add(f.Id);
                ok &= Check(sb, "no drop responder hides the fortune/insight drop settings",
                    dropIds.Count == 0);
                // ...and the rest of the pane is untouched, so the filter cannot pass by emptying it.
                bool keptOthers = false;
                if (prefs != null && prefs.Schema != null)
                    foreach (var f in prefs.Schema)
                        if (f != null && f.Id == "speech") keptOthers = true;
                ok &= Check(sb, "...without removing anything else from Preferences", keptOthers);

                // --- diagnostic-log pane ---
                // The category and module toggles are GENERATED, and the settings store them INVERTED
                // (muted, so absent means log everything). That inversion is the part that breaks silently:
                // get it backwards and a fresh install logs nothing while every checkbox reads ticked.
                var diagIds = new System.Collections.Generic.List<string>();
                foreach (var f in prefs.Schema)
                    if (f != null && f.Id != null && f.Id.StartsWith("diag", StringComparison.Ordinal))
                        diagIds.Add(f.Id);
                ok &= Check(sb, "the pane offers the log switch and both rotation settings",
                    diagIds.Contains("diagLog") && diagIds.Contains("diagLogKb") && diagIds.Contains("diagLogKeep"));
                // One per LogCategory, generated from the enum, so a new category cannot be forgotten here.
                int categoryFields = 0;
                foreach (var f in prefs.Schema)
                    if (f != null && f.Id != null && f.Id.StartsWith("diagCat_", StringComparison.Ordinal))
                        categoryFields++;
                ok &= Check(sb, "one toggle per LogCategory, generated from the enum",
                    categoryFields == Enum.GetValues(typeof(LogCategory)).Length);

                // Polarity, both directions, against the pure helper rather than the Load dictionary: Load
                // needs a LocalData this headless self-test does not have, so asserting through it would
                // test "settings are absent" and pass for the wrong reason.
                ok &= Check(sb, "a category absent from the muted list reads as ON",
                    DesktopAICompanion.Wpf.OptionsShell.IsCategoryLogged("", LogCategory.Tray));
                ok &= Check(sb, "Animation defaults to OFF (it is per-frame churn)",
                    !DesktopAICompanion.Wpf.OptionsShell.IsCategoryLogged("", LogCategory.Animation));
                ok &= Check(sb, "a muted category reads as OFF",
                    !DesktopAICompanion.Wpf.OptionsShell.IsCategoryLogged("Tray", LogCategory.Tray));
                ok &= Check(sb, "Animation opted back in reads as ON",
                    DesktopAICompanion.Wpf.OptionsShell.IsCategoryLogged("-Animation", LogCategory.Animation));
                ok &= Check(sb, "a module absent from the muted list reads as ON",
                    DesktopAICompanion.Wpf.OptionsShell.IsModuleLogged("", "aibrain"));
                ok &= Check(sb, "a muted module reads as OFF",
                    !DesktopAICompanion.Wpf.OptionsShell.IsModuleLogged("aibrain", "aibrain"));

                // And the log itself must honour the muted list it is handed. Empty list first: that is a
                // fresh install, where everything must be recorded EXCEPT the per-frame animation churn --
                // the one default that is not "absent means on", so it is the one that can silently drift.
                //
                // These Configure calls reach the PROCESS-GLOBAL log. They touch no file only because Start()
                // has not run in this process (CurrentPath stays "" until it does); a dispatch reorder that
                // started the log first would trim the user's diagnostics.2..20.log archives and route these
                // lines into the live log while this transcript stayed green (RA-268). So the precondition is
                // asserted, and this is the line that fails the day the order changes.
                ok &= Check(sb, "the diagnostic log has not started in this process, so Configure below touches no file",
                    DiagnosticLog.CurrentPath.Length == 0);
                DiagnosticLog.Configure(true, 512, 2, "", "");
                ok &= Check(sb, "an empty muted list records an ordinary category",
                    DiagnosticLog.IsEnabled(LogCategory.Tray, null));
                ok &= Check(sb, "...but Animation is still muted by default",
                    !DiagnosticLog.IsEnabled(LogCategory.Animation, null));
                DiagnosticLog.Configure(true, 512, 2, "Tray", "");
                ok &= Check(sb, "a muted category stops being recorded",
                    !DiagnosticLog.IsEnabled(LogCategory.Tray, null));
                ok &= Check(sb, "...while the others still are",
                    DiagnosticLog.IsEnabled(LogCategory.App, null));
                DiagnosticLog.Configure(true, 512, 2, "-Animation", "");
                ok &= Check(sb, "Animation can be opted back IN without inverting the whole list",
                    DiagnosticLog.IsEnabled(LogCategory.Animation, null));
                DiagnosticLog.Configure(true, 512, 2, "", "aibrain");
                ok &= Check(sb, "a muted module's own lines stop being recorded",
                    !DiagnosticLog.IsEnabled(LogCategory.Modules, "aibrain"));
                ok &= Check(sb, "...while another module's are kept",
                    DiagnosticLog.IsEnabled(LogCategory.Modules, "fortunes"));
                DiagnosticLog.Configure(false, 512, 2, "", "");
                ok &= Check(sb, "the master switch turns everything off",
                    !DiagnosticLog.IsEnabled(LogCategory.App, null));
                // --- the CLASSIFIER, which had no coverage at all until a real log was read ---
                // The filter above was mutation-tested to death and every case fired, while Infer() was
                // quietly putting 43 of 53 lines from an actual startup into App -- including all 35
                // sound-staging lines and every animation-graph line. Testing the filter proves nothing
                // about the routing. These are the VERBATIM strings from that log, so the measurement that
                // found the bug is the thing standing guard over it.
                ok &= Check(sb, "sound staging is Audio, not App",
                    DiagnosticLog.Infer("adding sound (ani.61)") == LogCategory.Audio);
                ok &= Check(sb, "a dead-end in the animation graph is Animation",
                    DiagnosticLog.Infer("no next animation found") == LogCategory.Animation);
                ok &= Check(sb, "child teardown is Animation, matching child setup",
                    DiagnosticLog.Infer("removing child") == LogCategory.Animation);
                ok &= Check(sb, "frame staging is Animation",
                    DiagnosticLog.Infer("304 shared frames ready") == LogCategory.Animation);
                ok &= Check(sb, "spawning a companion is Companions, not App",
                    DiagnosticLog.Infer("new pet...") == LogCategory.Companions);
                ok &= Check(sb, "the tray outcome line is still Tray",
                    DiagnosticLog.Infer("tray icon set: success=True") == LogCategory.Tray);

                // --- ROTATION, which had NO coverage at all until 2026-09-28 ---
                // The size cap was silently unenforced at keep = 1, the lowest value the spinner offers:
                // the shift loop starts at i = keep - 1 and wants i >= 1, so it ran zero times and
                // diagnostics.log was never moved or deleted while Write appended anyway. A scratch
                // directory, because these self-test flags run against the user's REAL data root.
                string rotRoot = Path.Combine(
                    Path.GetTempPath(),
                    "dp-diaglog-rotate-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    Directory.CreateDirectory(rotRoot);
                    string cur = Path.Combine(rotRoot, "diagnostics.log");
                    string a1 = Path.Combine(rotRoot, "diagnostics.1.log");
                    string a2 = Path.Combine(rotRoot, "diagnostics.2.log");

                    // keep = 1 means one file and it is the CURRENT one, so there is no archive slot to
                    // shift into. The current file has to go, or the cap means nothing.
                    File.WriteAllText(cur, "overflowing");
                    DiagnosticLog.RotateIn(rotRoot, 1);
                    ok &= Check(sb, "at keep=1 the over-cap current file is removed, not left to grow",
                        !File.Exists(cur));

                    // keep = 2: the current file becomes .1.log, which is what frees the live slot for a
                    // new one. Asserted on CONTENT, so a rotation that moved the wrong file still fails.
                    File.WriteAllText(cur, "newest");
                    DiagnosticLog.RotateIn(rotRoot, 2);
                    ok &= Check(sb, "at keep=2 the current file is shifted into the archive slot",
                        !File.Exists(cur) && File.Exists(a1) && File.ReadAllText(a1) == "newest");

                    // ...and an archive past what the user asked to keep is dropped, including one left
                    // behind by a previously larger setting.
                    File.WriteAllText(cur, "newer");
                    File.WriteAllText(a2, "stale, from a larger keep setting");
                    DiagnosticLog.RotateIn(rotRoot, 2);
                    ok &= Check(sb, "an archive past the keep count is dropped", !File.Exists(a2));
                    ok &= Check(sb, "...and the surviving archive is the one just rotated out",
                        File.Exists(a1) && File.ReadAllText(a1) == "newer");

                    // LOWERING the setting is not a rotation, and the difference is the live file.
                    // Start() rotates before Configure has ever run -- it must, because the rotation has
                    // to precede anything worth recording and the settings store is not loaded that early
                    // -- so it rotates with the field default of 2. Every launch therefore recreated
                    // diagnostics.1.log whatever the user had chosen, and "keep 1" never held across a
                    // launch. Configure trims the excess now; the current file must survive that,
                    // because it has not reached its cap.
                    File.WriteAllText(cur, "live and under the cap");
                    File.WriteAllText(a1, "archive the lowered setting no longer allows");
                    DiagnosticLog.TrimArchivesIn(rotRoot, 1);
                    ok &= Check(sb, "lowering keep drops the archives it no longer allows",
                        !File.Exists(a1));
                    ok &= Check(sb, "...and leaves the live file alone, which a rotation would not",
                        File.Exists(cur) && File.ReadAllText(cur) == "live and under the cap");
                }
                finally
                {
                    try { Directory.Delete(rotRoot, true); } catch (Exception) { }
                }

            // SettingField.Min/Max are HONOURED as of 1.1.5. They had no reader anywhere before
            // that: an author declared bounds, the host rendered a plain TextBox, and the value went
            // through untouched, so two ABI members did nothing. The one module that set them
            // (AgentFlow) was safe only because it clamps again in its own Save.
            //
            // Both ends, plus the three pass-through cases, because a clamp that is too eager is its
            // own defect: it would invent a value the user never typed.
            var boundedField = new SettingField
            {
                Id = "threshold", Kind = SettingKind.Int, Label = "Threshold", Min = 10, Max = 600,
            };
                ok &= Check(sb, "bounds: a value above Max is clamped down",
                    DesktopAICompanion.Wpf.PaneView.ClampIfBounded(boundedField, "9000") == "600");
                ok &= Check(sb, "bounds: a value below Min is clamped up",
                    DesktopAICompanion.Wpf.PaneView.ClampIfBounded(boundedField, "1") == "10");
                ok &= Check(sb, "bounds: WITNESS a value inside the range is untouched",
                    DesktopAICompanion.Wpf.PaneView.ClampIfBounded(boundedField, "45") == "45");
                ok &= Check(sb, "bounds: unparseable text is left for the module's own fallback, not turned into Min",
                    DesktopAICompanion.Wpf.PaneView.ClampIfBounded(boundedField, "abc") == "abc"
                    && DesktopAICompanion.Wpf.PaneView.ClampIfBounded(boundedField, "") == "");
                ok &= Check(sb, "bounds: a field that declares no range is untouched",
                    DesktopAICompanion.Wpf.PaneView.ClampIfBounded(
                    new SettingField { Id = "n", Kind = SettingKind.Int, Min = 0, Max = 0 }, "9000")
                        == "9000");
                ok &= Check(sb, "bounds: a non-Int field is untouched even with a range set",
                    DesktopAICompanion.Wpf.PaneView.ClampIfBounded(
                    new SettingField { Id = "t", Kind = SettingKind.Text, Min = 1, Max = 2 }, "9000")
                        == "9000");
                // INVARIANT FOR EVERY INT FIELD (F-A18, host 1.14.0). Under ar-EG the typed ASCII "-7" is read through the
                // invariant fallback and clamped, where the current-culture parse alone rejected it and stored it raw,
                // below Min. Under sv-SE a typed U+2212 "-7" in a field with no range is stored in the invariant form and
                // reads back through the host's settings as -7, where it was stored raw and read as the fallback. WITNESS
                // first: ar-EG's own parse does reject the ASCII "-7", so the first leg tests the fallback.
                System.Globalization.CultureInfo boundsCulture = System.Globalization.CultureInfo.CurrentCulture;
                string boundsScratch = DesktopAICompanion.Plugins.SelfTestScratch.Create("pane-int-invariant");
                try
                {
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ar-EG");
                    int arabicOwn;
                    ok &= Check(sb, "bounds: WITNESS ar-EG's own parse rejects a typed ASCII -7, so the next check reaches the invariant fallback",
                        !int.TryParse("-7", out arabicOwn));
                    ok &= Check(sb, "bounds: under ar-EG a typed ASCII -7 below Min is clamped up, not stored raw",
                        DesktopAICompanion.Wpf.PaneView.ClampIfBounded(boundedField, "-7") == "10");
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("sv-SE");
                    string swedishMinus = ((char)0x2212).ToString() + "7";
                    string stored = DesktopAICompanion.Wpf.PaneView.ClampIfBounded(
                        new SettingField { Id = "n", Kind = SettingKind.Int, Min = 0, Max = 0 }, swedishMinus);
                    string storePath = Path.Combine(boundsScratch, "settings.json");
                    var store = new DesktopAICompanion.Plugins.CompanionHost.ModuleSettings(storePath);
                    store.Set("n", stored);
                    bool invariantSaved = store.Save();
                    int readBack = new DesktopAICompanion.Plugins.CompanionHost.ModuleSettings(storePath).GetInt("n", 999);
                    ok &= Check(sb, "bounds: under sv-SE a typed U+2212 -7 in a field with no range is stored invariant and reads back as -7 (stored '" +
                        stored + "', read " + readBack.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")",
                        stored == "-7" && invariantSaved && readBack == -7);
                }
                finally
                {
                    System.Globalization.CultureInfo.CurrentCulture = boundsCulture;
                    string boundsRelease;
                    if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(boundsScratch, out boundsRelease))
                        sb.AppendLine("NOTE: pane-int-invariant scratch left for the next sweep (" + boundsRelease + ")");
                }
                // ---- a ReloadPaneAfter action must not eat the user's unsaved edits ----
                // Reported from a real install: choose a recording device, click a button in the same
                // pane, and the choice is gone with no error and nothing saved. The rebuild those
                // buttons ask for replaced the whole tree, so every edit on screen went with it -- and
                // the rebuild ends by greying Apply out, so the next click did nothing at all.
                //
                // Precedence is per FIELD, which is what these cases pin down: the action owns what it
                // wrote, the user owns everything else.
                var wasLoaded = new Dictionary<string, string>
                {
                    ["whisperExe"] = "", ["sysDevice"] = "System default output", ["hotkey"] = "Ctrl+Alt+R",
                };
                var editedOnScreen = new Dictionary<string, string>
                {
                    ["whisperExe"] = "", ["sysDevice"] = "Headphones (Astro)", ["hotkey"] = "Ctrl+Alt+R",
                };
                // What Load says after the action wrote the path it found.
                var afterAction = new Dictionary<string, string>
                {
                    ["whisperExe"] = "C:/whisper/whisper-cli.exe", ["sysDevice"] = "System default output",
                    ["hotkey"] = "Ctrl+Alt+R",
                };
                int restored;
                Dictionary<string, string> merged = DesktopAICompanion.Wpf.PaneView.MergeAfterAction(
                    afterAction, wasLoaded, editedOnScreen, out restored);
                ok &= Check(sb, "reload: WITNESS an unsaved edit the action did not touch is put back",
                    merged["sysDevice"] == "Headphones (Astro)");
                ok &= Check(sb, "reload: what the action itself wrote is shown",
                    merged["whisperExe"] == "C:/whisper/whisper-cli.exe");
                ok &= Check(sb, "reload: a field nobody changed is left alone",
                    merged["hotkey"] == "Ctrl+Alt+R");
                ok &= Check(sb, "reload: the restored count is what re-enables Apply", restored == 1);

                // The action wins where the two collide -- that is why "reset to defaults" reloads.
                int clash;
                Dictionary<string, string> contested = DesktopAICompanion.Wpf.PaneView.MergeAfterAction(
                    new Dictionary<string, string> { ["sysDevice"] = "Written by the action" },
                    new Dictionary<string, string> { ["sysDevice"] = "System default output" },
                    new Dictionary<string, string> { ["sysDevice"] = "Picked by the user" },
                    out clash);
                ok &= Check(sb, "reload: WITNESS the action wins a field they both changed",
                    contested["sysDevice"] == "Written by the action" && clash == 0);

                // No edits at all must restore nothing, or every action click would arm Apply.
                int untouched;
                DesktopAICompanion.Wpf.PaneView.MergeAfterAction(
                    new Dictionary<string, string> { ["a"] = "1" },
                    new Dictionary<string, string> { ["a"] = "1" },
                    new Dictionary<string, string> { ["a"] = "1" },
                    out untouched);
                ok &= Check(sb, "reload: an untouched pane restores nothing", untouched == 0);

                // A field the rebuild dropped from the schema cannot be resurrected into the values.
                int gone;
                Dictionary<string, string> dropped = DesktopAICompanion.Wpf.PaneView.MergeAfterAction(
                    new Dictionary<string, string>(),
                    new Dictionary<string, string> { ["vanished"] = "before" },
                    new Dictionary<string, string> { ["vanished"] = "edited" },
                    out gone);
                ok &= Check(sb, "reload: a field the rebuild dropped is not resurrected",
                    !dropped.ContainsKey("vanished") && gone == 0);
                ok &= Check(sb, "a module line is still Modules",
                    DiagnosticLog.Infer("[module] module loaded: aibrain 1.0.0") == LogCategory.Modules);
                ok &= Check(sb, "an unrecognised line still lands in App rather than vanishing",
                    DiagnosticLog.Infer("init application...") == LogCategory.App);

                // THE END-TO-END PROPERTY, and the one that was actually broken. Animation is muted by
                // default; if churn is classified as App it gets written anyway, so the mute silently fails
                // to suppress the only thing it exists for and the cap still evicts the startup record.
                DiagnosticLog.Configure(true, 512, 2, "", "");
                ok &= Check(sb, "with Animation muted, animation churn is genuinely not recorded",
                    !DiagnosticLog.IsEnabled(DiagnosticLog.Infer("no next animation found"), null) &&
                    !DiagnosticLog.IsEnabled(DiagnosticLog.Infer("removing child"), null));
                // ...and the near-miss that must NOT be swept up with it: this one reads like animation
                // churn but explains a companion that never appeared, so muting Animation must not hide it.
                ok &= Check(sb, "...but a companion that has no animations still reports itself",
                    DiagnosticLog.IsEnabled(DiagnosticLog.Infer("No animations for this pet"), null));

                // Reset to the field defaults; nothing later in this process reads them, every self-test flag
                // ends in Environment.Exit (F346).
                DiagnosticLog.Configure(true, 512, 2, "", "");
                ok &= Check(sb, "collect includes the host Companions pane, alphabetized into the tail",
                    panes != null && panes.Count >= 3 && panes[2] != null && panes[2].Title == "Companions" && !panes[2].HasApply);

                // 1b) "Trigger Speech" options: always offers the default (mapping to ""), and every entry
                // round-trips label -> module id -> label. With no host running (this self-test) that is the
                // single default entry, proving a zero-module install still renders a usable dropdown.
                List<string> speechLabels;
                Dictionary<string, string> labelToModule, moduleToLabel;
                DesktopAICompanion.Wpf.OptionsShell.BuildTriggerSpeechOptions(out speechLabels, out labelToModule, out moduleToLabel);
                bool speechOptionsOk =
                    speechLabels != null && speechLabels.Count >= 1 &&
                    speechLabels[0] == DesktopAICompanion.Wpf.OptionsShell.TriggerSpeechDefaultLabel &&
                    labelToModule[DesktopAICompanion.Wpf.OptionsShell.TriggerSpeechDefaultLabel] == "" &&
                    moduleToLabel[""] == DesktopAICompanion.Wpf.OptionsShell.TriggerSpeechDefaultLabel;
                foreach (string label in speechLabels)
                {
                    string moduleId;
                    if (!labelToModule.TryGetValue(label, out moduleId)) { speechOptionsOk = false; break; }
                    string back;
                    if (!moduleToLabel.TryGetValue(moduleId, out back) || back != label) { speechOptionsOk = false; break; }
                }
                ok &= Check(sb, "trigger-speech options offer the default and round-trip label<->module id", speechOptionsOk);

                // 1c) List-card filtering matches identity (label/group/id) but NOT the generated Detail.
                // Regression guard: Detail holds "964 lines · spicy", and because every row contains the
                // word "lines", including it made a query like "lin" match the entire list.
                var pack = new ListItem
                {
                    Id = "off-linux",
                    Label = "Linux In-Jokes (crude)",
                    Detail = "7 lines · spicy",
                    Group = "NSFW (fortune -o)",
                };
                var unrelated = new ListItem
                {
                    Id = "off-sex",
                    Label = "Sex Jokes",
                    Detail = "592 lines · spicy",
                    Group = "NSFW (fortune -o)",
                };
                ok &= Check(sb, "list filter matches a label substring",
                    DesktopAICompanion.Wpf.PaneView.MatchesFilter(pack, "lin"));
                ok &= Check(sb, "list filter ignores the generated detail text",
                    !DesktopAICompanion.Wpf.PaneView.MatchesFilter(unrelated, "lin") &&
                    !DesktopAICompanion.Wpf.PaneView.MatchesFilter(unrelated, "lines") &&
                    !DesktopAICompanion.Wpf.PaneView.MatchesFilter(unrelated, "spicy"));
                ok &= Check(sb, "list filter matches group and id, and an empty query matches everything",
                    DesktopAICompanion.Wpf.PaneView.MatchesFilter(unrelated, "nsfw") &&
                    DesktopAICompanion.Wpf.PaneView.MatchesFilter(unrelated, "off-sex") &&
                    DesktopAICompanion.Wpf.PaneView.MatchesFilter(unrelated, ""));

                // 2) PaneView renders all five field kinds + round-trips values.
                var saved = new Dictionary<string, string>(StringComparer.Ordinal);
                bool listLoaded = false;
                var pane = new OptionsPane
                {
                    Title = "Probe",
                    Schema = new[]
                    {
                        new SettingField { Id = "b", Label = "Bool", Kind = SettingKind.Bool },
                        new SettingField { Id = "i", Label = "Int", Kind = SettingKind.Int, Min = 0, Max = 100 },
                        new SettingField { Id = "t", Label = "Text", Kind = SettingKind.Text },
                        new SettingField { Id = "e", Label = "Enum", Kind = SettingKind.Enum, Options = new[] { "x", "y", "z" } },
                        new SettingField { Id = "s", Label = "Secret", Kind = SettingKind.Secret },
                    },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal)
                        { { "b", "true" }, { "i", "42" }, { "t", "hello" }, { "e", "y" }, { "s", "set" } };
                    },
                    Save = delegate(IReadOnlyDictionary<string, string> v)
                    {
                        foreach (KeyValuePair<string, string> kv in v) saved[kv.Key] = kv.Value;
                        return true;
                    },
                    Actions = new[]
                    {
                        new PaneAction { Label = "Probe action", InvokeAsync = delegate { return System.Threading.Tasks.Task.FromResult("ok"); } },
                    },
                    Lists = new[]
                    {
                        new ListCard
                        {
                            Title = "Probe list",
                            LoadItems = delegate { listLoaded = true; return new[] { new ListItem { Id = "a", Label = "A", Detail = "1 line", Checked = true } }; },
                            SetChecked = delegate { },
                            EmptyHint = "none",
                            Actions = new[] { new PaneAction { Label = "Rescan", InvokeAsync = delegate { return System.Threading.Tasks.Task.FromResult("ok"); }, ReloadPaneAfter = true } },
                        },
                    },
                };

                var view = new DesktopAICompanion.Wpf.PaneView(pane);
                object element = view.Build();   // constructs the WPF control tree (STA)
                ok &= Check(sb, "PaneView.Build produced content", element != null);
                ok &= Check(sb, "list card LoadItems invoked during Build", listLoaded);

                Dictionary<string, string> collected = view.Collect();
                string val;
                ok &= Check(sb, "bool round-trips from Load", collected.TryGetValue("b", out val) && val == "true");
                ok &= Check(sb, "int round-trips from Load", collected.TryGetValue("i", out val) && val == "42");
                ok &= Check(sb, "text round-trips from Load", collected.TryGetValue("t", out val) && val == "hello");
                ok &= Check(sb, "enum round-trips from Load", collected.TryGetValue("e", out val) && val == "y");
                ok &= Check(sb, "blank secret is omitted from collect (write-only)", !collected.ContainsKey("s"));

                // 3) Save forwards the collected values to the pane's Save (secret still omitted).
                ok &= Check(sb, "PaneView.Save forwards to the pane", view.Save());
                ok &= Check(sb, "saved carries the non-secret fields, not the secret", saved.ContainsKey("b") && !saved.ContainsKey("s"));

                // 4) Pane actions (S5b): the BUTTON the pane renders for an action runs it and shows its
                // status. This used to call pane.Actions[0].InvokeAsync() directly and compare the result
                // with the literal this test returns from that delegate, so no PaneView code ran between
                // the call and the check and an emptied Click handler kept it green (F315). Clicked through
                // the rendered control instead, the way sections 12 and 13 already do.
                var actionButtons = new List<System.Windows.Controls.Button>();
                CollectAll(element as System.Windows.DependencyObject, actionButtons);
                System.Windows.Controls.Button probeAction = null;
                foreach (System.Windows.Controls.Button b in actionButtons)
                    if (string.Equals(b.Content as string, "Probe action", StringComparison.Ordinal)) probeAction = b;
                ok &= Check(sb, "the pane renders a button for its action", probeAction != null);
                if (probeAction != null)
                {
                    probeAction.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "pane action invokes + returns a status",
                        StatusOf(probeAction) != null && StatusOf(probeAction).Text == "ok");
                }

                // 5) Grouped list cards get a whole-group checkbox on the Expander header. Without it,
                // switching off a section (the 19 NSFW fortune packs) is 19 individual clicks. The contract
                // that matters: clicking it must run the card's SetChecked once per item that actually
                // changed -- the module persists on that callback, so a shortcut that only moved the boxes
                // visually would silently drop the user's change.
                var setCalls = new List<string>();
                var grouped = new OptionsPane
                {
                    Title = "Grouped",
                    Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                    Lists = new[]
                    {
                        new ListCard
                        {
                            Title = "Packs",
                            CollapseGroups = true,
                            LoadItems = delegate
                            {
                                return new[]
                                {
                                    new ListItem { Id = "n1", Label = "N1", Group = "NSFW", Checked = true },
                                    new ListItem { Id = "n2", Label = "N2", Group = "NSFW", Checked = false },
                                    new ListItem { Id = "c1", Label = "C1", Group = "Clean", Checked = true },
                                };
                            },
                            SetChecked = delegate(string id, bool on) { setCalls.Add(id + "=" + (on ? "1" : "0")); },
                        },
                    },
                };
                var groupedView = new DesktopAICompanion.Wpf.PaneView(grouped);
                var groupedRoot = groupedView.Build() as System.Windows.DependencyObject;
                var expanders = new List<System.Windows.Controls.Expander>();
                CollectExpanders(groupedRoot, expanders);
                ok &= Check(sb, "one Expander per group, collapsed by CollapseGroups",
                    expanders.Count == 2 && !expanders[0].IsExpanded);

                var nsfw = expanders.Find(delegate(System.Windows.Controls.Expander e)
                {
                    return HeaderText(e).StartsWith("NSFW", StringComparison.Ordinal);
                });
                System.Windows.Controls.CheckBox groupBox = nsfw == null ? null : HeaderCheck(nsfw);
                ok &= Check(sb, "group header carries a checkbox", groupBox != null);
                if (groupBox != null)
                {
                    ok &= Check(sb, "a partly-checked group reads as indeterminate", groupBox.IsChecked == null);

                    // Simulate the user click: ToggleButton flips IsChecked and then raises Click, and our
                    // handler reads the post-flip value.
                    groupBox.IsChecked = true;
                    groupBox.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "checking a group only calls SetChecked for the item that changed",
                        setCalls.Count == 1 && setCalls[0] == "n2=1");
                    ok &= Check(sb, "the group reads as fully checked afterwards", groupBox.IsChecked == true);

                    setCalls.Clear();
                    groupBox.IsChecked = false;
                    groupBox.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "unchecking a group calls SetChecked for every item in it",
                        setCalls.Count == 2 && setCalls.Contains("n1=0") && setCalls.Contains("n2=0"));
                    ok &= Check(sb, "the group toggle leaves other groups alone",
                        !setCalls.Contains("c1=0") && !setCalls.Contains("c1=1"));
                }

                // 6) DeferChanges: SetChecked is expensive for some cards (the fortune packs card rebuilds
                // the whole engine), so those cards treat a click as an edit, not a command -- the box moves
                // at once, the pane goes dirty, and the callbacks all run at Apply just before the pane's
                // Save, which is what lets the module commit the batch in one write.
                var log = new List<string>();
                int dirtyCount = 0;
                var deferredCard = new ListCard
                {
                    Title = "Deferred",
                    DeferChanges = true,
                    LoadItems = delegate
                    {
                        return new[]
                        {
                            new ListItem { Id = "d1", Label = "D1", Checked = false },
                            new ListItem { Id = "d2", Label = "D2", Checked = false },
                            new ListItem { Id = "d3", Label = "D3", Checked = true },
                        };
                    },
                    SetChecked = delegate(string id, bool on) { log.Add(id + "=" + (on ? "1" : "0")); },
                };
                var deferredPane = new OptionsPane
                {
                    Title = "Deferred",
                    Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                    Save = delegate { log.Add("SAVE"); return true; },
                    Lists = new[] { deferredCard },
                };
                var deferredView = new DesktopAICompanion.Wpf.PaneView(deferredPane, null, delegate { dirtyCount++; });
                var deferredRoot = deferredView.Build() as System.Windows.DependencyObject;
                var boxes = new List<System.Windows.Controls.CheckBox>();
                CollectCheckBoxes(deferredRoot, boxes);
                ok &= Check(sb, "deferred card still renders one checkbox per item", boxes.Count == 3);
                if (boxes.Count == 3)
                {
                    boxes[0].IsChecked = true;    // d1: off -> on, a real edit
                    boxes[2].IsChecked = false;   // d3: on -> off, a real edit
                    boxes[1].IsChecked = true;    // d2: off -> on ...
                    boxes[1].IsChecked = false;   // ... and back, so it is not an edit at all
                    ok &= Check(sb, "deferred ticks do no work until Apply", log.Count == 0);
                    ok &= Check(sb, "deferred ticks still mark the pane dirty so Apply lights up", dirtyCount > 0);

                    ok &= Check(sb, "deferred Save succeeds", deferredView.Save());
                    ok &= Check(sb, "Apply replays only the boxes that actually changed, in click order",
                        log.Count == 3 && log[0] == "d1=1" && log[1] == "d3=0");
                    ok &= Check(sb, "the replay lands before the pane's Save, so the module can batch it",
                        log.Count == 3 && log[2] == "SAVE");

                    // A second Apply with no further edits must not re-run the callbacks.
                    log.Clear();
                    ok &= Check(sb, "a second Apply replays nothing", deferredView.Save() && log.Count == 1 && log[0] == "SAVE");
                }

                // 6b) DeferChanges on a pane WITHOUT Save (RA-332). The stage is flushed inside Save(), and a
                // pane with no Save has no Apply to call it, so the ticks were staged, never delivered and
                // discarded with the view while the boxes on screen said otherwise. On such a pane a
                // deferred card behaves as a live one; the deferred behaviour above is the WITNESS that a
                // pane WITH Save still stages.
                var saveLessLog = new List<string>();
                var saveLessCard = new ListCard
                {
                    Title = "Deferred, no Save",
                    DeferChanges = true,
                    LoadItems = delegate { return new[] { new ListItem { Id = "n1", Label = "N1", Checked = false } }; },
                    SetChecked = delegate(string id, bool on) { saveLessLog.Add(id + "=" + (on ? "1" : "0")); },
                };
                var saveLessPane = new OptionsPane
                {
                    Title = "DeferredNoSave",
                    Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                    Lists = new[] { saveLessCard },
                };
                var saveLessView = new DesktopAICompanion.Wpf.PaneView(saveLessPane);
                var saveLessBoxes = new List<System.Windows.Controls.CheckBox>();
                CollectCheckBoxes(saveLessView.Build() as System.Windows.DependencyObject, saveLessBoxes);
                ok &= Check(sb, "a deferred card on a Save-less pane still renders its checkbox", saveLessBoxes.Count == 1);
                if (saveLessBoxes.Count == 1)
                {
                    saveLessBoxes[0].IsChecked = true;
                    ok &= Check(sb, "a deferred tick on a pane without Save reaches SetChecked at once, since nothing would ever flush a stage there",
                        saveLessLog.Count == 1 && saveLessLog[0] == "n1=1");
                }

                // ================= the six additive 1.1.6 ABI members, rendered here for the first time =====

                // 7) SettingKind.Radio. The kind exists so three options can be three visible choices
                // instead of a dropdown; what makes it safe to ADOPT is that it stores exactly what Enum
                // stores, so moving a field between the two is a rendering change and not a settings
                // migration. Both kinds are therefore asserted side by side on the same Options and the
                // same stored value, including the stored value that matches no option at all: that is the
                // case where two plausible implementations disagree (nothing selected, or the first one).
                int radioDirty = 0;
                var radioPane = new OptionsPane
                {
                    Title = "Radio",
                    Schema = new[]
                    {
                        new SettingField { Id = "r", Label = "Radio", Kind = SettingKind.Radio, Options = new[] { "alpha", "beta", "gamma" } },
                        new SettingField { Id = "e", Label = "Enum", Kind = SettingKind.Enum, Options = new[] { "alpha", "beta", "gamma" } },
                        new SettingField { Id = "r2", Label = "Radio (stale)", Kind = SettingKind.Radio, Options = new[] { "a", "b" } },
                        new SettingField { Id = "e2", Label = "Enum (stale)", Kind = SettingKind.Enum, Options = new[] { "a", "b" } },
                    },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal)
                        { { "r", "beta" }, { "e", "beta" }, { "r2", "gone" }, { "e2", "gone" } };
                    },
                };
                var radioView = new DesktopAICompanion.Wpf.PaneView(radioPane, null, delegate { radioDirty++; });
                var radioRoot = radioView.Build() as System.Windows.DependencyObject;
                var radios = new List<System.Windows.Controls.RadioButton>();
                CollectAll(radioRoot, radios);
                ok &= Check(sb, "Radio renders one RadioButton per option", radios.Count == 5);
                Dictionary<string, string> rc = radioView.Collect();
                ok &= Check(sb, "Radio collects the stored option, identically to Enum",
                    rc.ContainsKey("r") && rc["r"] == "beta" && rc["r"] == rc["e"]);
                ok &= Check(sb, "a stored value matching no option collects as empty for BOTH kinds",
                    rc["r2"] == "" && rc["r2"] == rc["e2"]);
                if (radios.Count >= 3)
                {
                    // Read before the ComboBox below is touched. Measured against a running total it
                    // passed with the radio's change handler deleted outright, because the Enum edit two
                    // lines later had already raised the flag.
                    int dirtyBeforeRadio = radioDirty;
                    radios[2].IsChecked = true;   // "gamma"
                    ok &= Check(sb, "a radio click marks the pane dirty, like every other editor",
                        radioDirty > dirtyBeforeRadio);
                    var radioCombos = new List<System.Windows.Controls.ComboBox>();
                    CollectAll(radioRoot, radioCombos);
                    radioCombos[0].SelectedItem = "gamma";
                    rc = radioView.Collect();
                    ok &= Check(sb, "Radio and Enum still agree after the user moves both",
                        rc["r"] == "gamma" && rc["r"] == rc["e"]);
                }

                // 8) SettingKind.Header. Display-only like Info, so the trap is the same one Info has:
                // a heading that collected itself would arrive at the module's Save as a settings value
                // it never declared.
                var headerPane = new OptionsPane
                {
                    Title = "Header",
                    Schema = new[]
                    {
                        new SettingField { Id = "h", Label = "Where your files live", Kind = SettingKind.Header },
                        new SettingField { Id = "t", Label = "Folder", Kind = SettingKind.Text },
                    },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal)
                        { { "h", "Everything below is written beside the app." }, { "t", "kept" } };
                    },
                    Save = delegate { return true; },
                };
                var headerView = new DesktopAICompanion.Wpf.PaneView(headerPane);
                var headerRoot = headerView.Build() as System.Windows.DependencyObject;
                var headerBlocks = new List<System.Windows.Controls.TextBlock>();
                CollectAll(headerRoot, headerBlocks);
                bool boldHeading = false, plainParagraph = false;
                foreach (System.Windows.Controls.TextBlock tb in headerBlocks)
                {
                    if (tb.Text == "Where your files live" && tb.FontWeight == System.Windows.FontWeights.Bold) boldHeading = true;
                    if (tb.Text == "Everything below is written beside the app." && tb.FontWeight != System.Windows.FontWeights.Bold) plainParagraph = true;
                }
                ok &= Check(sb, "Header renders its Label as a bold heading", boldHeading);
                ok &= Check(sb, "Header renders the loaded value as a plain paragraph beneath it", plainParagraph);
                Dictionary<string, string> hc = headerView.Collect();
                ok &= Check(sb, "Header registers no reader, so Collect never sends it to Save",
                    !hc.ContainsKey("h") && hc.ContainsKey("t") && hc["t"] == "kept");

                // 9) SettingField.EnabledWhen. The grey-out is the visible half; the half that destroys
                // data if it is wrong is invisible, so it is asserted twice over: the value survives
                // Collect AND it survives all the way into the module's Save.
                var gateSaved = new Dictionary<string, string>(StringComparer.Ordinal);
                var gatePane = new OptionsPane
                {
                    Title = "Gate",
                    Schema = new[]
                    {
                        new SettingField { Id = "mode", Label = "Mode", Kind = SettingKind.Enum, Options = new[] { "off", "notify" } },
                        new SettingField { Id = "target", Label = "Notify", Kind = SettingKind.Text, EnabledWhen = "mode=notify" },
                        // Names a field declared AFTER it, and is SATISFIED by that field's loaded value.
                        // Deliberately that way round: a forward reference that quietly read nothing would
                        // also leave the row greyed out, so asserting "greyed out" here would pass for
                        // precisely the reason it is meant to catch.
                        new SettingField { Id = "early", Label = "Early", Kind = SettingKind.Text, EnabledWhen = "late=yes" },
                        new SettingField { Id = "late", Label = "Late", Kind = SettingKind.Enum, Options = new[] { "yes", "no" } },
                        // Gated on a display-only field, which registers no reader at all, so the loaded
                        // value is the only thing that can answer it.
                        new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Info },
                        new SettingField { Id = "gatedOnInfo", Label = "Gated", Kind = SettingKind.Text, EnabledWhen = "note=ready" },
                    },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            { "mode", "off" }, { "target", "someone@example.invalid" }, { "early", "kept" },
                            { "late", "yes" }, { "note", "ready" }, { "gatedOnInfo", "alsokept" },
                        };
                    },
                    Save = delegate(IReadOnlyDictionary<string, string> v)
                    {
                        foreach (KeyValuePair<string, string> kv in v) gateSaved[kv.Key] = kv.Value;
                        return true;
                    },
                };
                var gateView = new DesktopAICompanion.Wpf.PaneView(gatePane);
                var gateRoot = gateView.Build() as System.Windows.DependencyObject;
                ok &= Check(sb, "an unmet EnabledWhen greys its field out",
                    gateView.RowFor("target") != null && !gateView.RowFor("target").IsEnabled);
                ok &= Check(sb, "EnabledWhen naming a field declared LATER is still evaluated",
                    gateView.RowFor("early") != null && gateView.RowFor("early").IsEnabled);
                ok &= Check(sb, "EnabledWhen can name a display-only field, which has no reader of its own",
                    gateView.RowFor("gatedOnInfo") != null && gateView.RowFor("gatedOnInfo").IsEnabled);
                ok &= Check(sb, "WITNESS a field with no EnabledWhen is left enabled",
                    gateView.RowFor("mode") != null && gateView.RowFor("mode").IsEnabled);
                Dictionary<string, string> gc = gateView.Collect();
                ok &= Check(sb, "a greyed-out field's value is STILL collected, unchanged",
                    gc.ContainsKey("target") && gc["target"] == "someone@example.invalid");
                ok &= Check(sb, "...and still reaches Save, so a disabled editor cannot blank a stored setting",
                    gateView.Save() && gateSaved.ContainsKey("target") && gateSaved["target"] == "someone@example.invalid");
                var gateCombos = new List<System.Windows.Controls.ComboBox>();
                CollectAll(gateRoot, gateCombos);
                if (gateCombos.Count == 2)
                {
                    gateCombos[0].SelectedItem = "notify";
                    bool targetWentLive = gateView.RowFor("target").IsEnabled;
                    ok &= Check(sb, "the grey-out lifts LIVE as the field it depends on changes", targetWentLive);
                    ok &= Check(sb, "...and an unrelated dependent is left alone by that edit",
                        gateView.RowFor("early").IsEnabled);
                    gateCombos[1].SelectedItem = "no";
                    ok &= Check(sb, "the later-declared dependency updates live too",
                        !gateView.RowFor("early").IsEnabled);
                    gateCombos[0].SelectedItem = "off";
                    // Asserted as a TRANSITION, not as a final state. "Ends up greyed out" is also what a
                    // pane with no live refresh at all looks like, so on its own it passed with the whole
                    // per-edit refresh deleted.
                    ok &= Check(sb, "and it greys out again when the value moves away",
                        targetWentLive && !gateView.RowFor("target").IsEnabled);
                }
                else ok &= Check(sb, "gate probe rendered both dropdowns", false);

                // 10) SettingField.FullWidth / PinTop, both card-level and both read from the group's
                // FIRST field. Alpha sets both on its SECOND field, which must change nothing: a card
                // cannot be half wide, and letting any member vote would make the layout depend on schema
                // order in a way the module author never sees.
                var layoutPane = new OptionsPane
                {
                    Title = "Layout",
                    Schema = new[]
                    {
                        new SettingField { Id = "a1", Label = "A1", Kind = SettingKind.Text, Group = "Alpha" },
                        new SettingField { Id = "a2", Label = "A2", Kind = SettingKind.Text, Group = "Alpha", PinTop = true, FullWidth = true },
                        new SettingField { Id = "b1", Label = "B1", Kind = SettingKind.Text, Group = "Beta" },
                        new SettingField { Id = "c1", Label = "C1", Kind = SettingKind.Text, Group = "Gamma", PinTop = true },
                        new SettingField { Id = "d1", Label = "D1", Kind = SettingKind.Text, Group = "Delta", FullWidth = true },
                        new SettingField { Id = "e1", Label = "E1", Kind = SettingKind.Text, Group = "Epsilon", PinTop = true },
                    },
                    Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                };
                var layoutRoot = new DesktopAICompanion.Wpf.PaneView(layoutPane).Build() as System.Windows.DependencyObject;
                var masonry = new List<DesktopAICompanion.Wpf.MasonryPanel>();
                CollectAll(layoutRoot, masonry);
                var cardTitles = new List<string>();
                var cardSpans = new List<bool>();
                if (masonry.Count == 1)
                    foreach (System.Windows.UIElement card in masonry[0].Children)
                    {
                        cardTitles.Add(CardTitle(card as System.Windows.Controls.Border));
                        cardSpans.Add(DesktopAICompanion.Wpf.MasonryPanel.GetSpanAllColumns(card));
                    }
                ok &= Check(sb, "PinTop on a group's first field moves that card ahead, stably",
                    string.Join(",", cardTitles) == "Gamma,Epsilon,Alpha,Beta,Delta");
                ok &= Check(sb, "FullWidth on a group's first field makes the card span every column",
                    cardTitles.IndexOf("Delta") >= 0 && cardSpans[cardTitles.IndexOf("Delta")]);
                ok &= Check(sb, "PinTop and FullWidth on a field that is NOT the group's first are ignored",
                    cardTitles.IndexOf("Alpha") == 2 && !cardSpans[cardTitles.IndexOf("Alpha")]);

                // ...and the panel genuinely lays a spanning card across the whole width with nothing
                // sliding up beside it. A flag that no layout pass reads would satisfy all three above.
                var probe = new DesktopAICompanion.Wpf.MasonryPanel();
                var probeLeft = new System.Windows.Controls.Border { Width = 360, Height = 100 };
                var probeRight = new System.Windows.Controls.Border { Width = 360, Height = 100 };
                var probeWide = new System.Windows.Controls.Border { Height = 50, HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch };
                var probeAfter = new System.Windows.Controls.Border { Width = 360, Height = 100 };
                DesktopAICompanion.Wpf.MasonryPanel.SetSpanAllColumns(probeWide, true);
                probe.Children.Add(probeLeft);
                probe.Children.Add(probeRight);
                probe.Children.Add(probeWide);
                probe.Children.Add(probeAfter);
                probe.Measure(new System.Windows.Size(1000, double.PositiveInfinity));
                probe.Arrange(new System.Windows.Rect(0, 0, 1000, probe.DesiredSize.Height));
                System.Windows.Rect leftSlot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(probeLeft);
                System.Windows.Rect rightSlot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(probeRight);
                System.Windows.Rect wideSlot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(probeWide);
                System.Windows.Rect afterSlot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(probeAfter);
                // Across every COLUMN, not the whole panel (host 1.4.0): 1000 DIPs hold two 368 columns, and the
                // 264 left over on the right is where a full-width card used to overhang the grid.
                ok &= Check(sb, "a spanning card is laid out across every column from x = 0, not past the last column (width " +
                    wideSlot.Width + ")", wideSlot.X == 0 && wideSlot.Width == 2 * 368);
                ok &= Check(sb, "WITNESS an ordinary card still takes a single column",
                    leftSlot.X == 0 && rightSlot.X == 368 && leftSlot.Width == 360);
                ok &= Check(sb, "nothing is placed beside a spanning card, before it or after it",
                    wideSlot.Y >= leftSlot.Y + leftSlot.Height && afterSlot.Y >= wideSlot.Y + wideSlot.Height);

                // 11) OptionsPane.LoadPending and SettingField.ReloadOnChange. First the unchanged case,
                // which is what every shipped module depends on: no LoadPending means Load, and values are
                // still obtained BEFORE Schema is read (the core Companions pane rebuilds a field's Options
                // from inside Load, so the other order would render the previous open's list).
                int loadOnlyCalls = 0;
                var lateField = new SettingField { Id = "who", Label = "Who", Kind = SettingKind.Enum, Options = new string[0] };
                var loadOnlyPane = new OptionsPane
                {
                    Title = "LoadOnly",
                    Schema = new[] { lateField },
                    Load = delegate
                    {
                        loadOnlyCalls++;
                        lateField.Options = new[] { "chosen-at-load" };
                        return new Dictionary<string, string>(StringComparer.Ordinal) { { "who", "chosen-at-load" } };
                    },
                };
                var loadOnlyView = new DesktopAICompanion.Wpf.PaneView(loadOnlyPane);
                loadOnlyView.Build();
                ok &= Check(sb, "with LoadPending null, Load is still the source of values", loadOnlyCalls == 1);
                ok &= Check(sb, "values are still obtained BEFORE Schema is read",
                    loadOnlyView.Collect()["who"] == "chosen-at-load");

                var petField = new SettingField { Id = "pet", Label = "Pet", Kind = SettingKind.Enum, Options = new[] { "cat", "dog" }, ReloadOnChange = true };
                var animField = new SettingField { Id = "anim", Label = "Animation", Kind = SettingKind.Enum, Options = new string[0] };
                int cascadeLoadCalls = 0;
                IReadOnlyDictionary<string, string> seenPending = null;
                var cascadePane = new OptionsPane
                {
                    Title = "Cascade",
                    Schema = new[] { petField, animField },
                    Load = delegate { cascadeLoadCalls++; return new Dictionary<string, string>(StringComparer.Ordinal) { { "pet", "cat" } }; },
                    LoadPending = delegate(IReadOnlyDictionary<string, string> onScreen)
                    {
                        seenPending = onScreen;
                        string pet;
                        if (onScreen == null || !onScreen.TryGetValue("pet", out pet) || string.IsNullOrEmpty(pet)) pet = "cat";
                        animField.Options = pet == "dog" ? new[] { "fetch", "bark" } : new[] { "purr", "nap" };
                        return new Dictionary<string, string>(StringComparer.Ordinal) { { "pet", pet }, { "anim", animField.Options[0] } };
                    },
                };
                var firstBuild = new DesktopAICompanion.Wpf.PaneView(cascadePane);
                firstBuild.Build();
                ok &= Check(sb, "LoadPending replaces Load on a pane that supplies one", cascadeLoadCalls == 0);
                ok &= Check(sb, "the first build hands LoadPending an empty dictionary (nothing on screen yet)",
                    seenPending != null && seenPending.Count == 0);
                ok &= Check(sb, "...and what it answers drives the controls", firstBuild.Collect()["anim"] == "purr");

                var cascadeEvents = new List<string>();
                DesktopAICompanion.Wpf.PaneView rebuilt = null;
                // Exactly what the window does on RequestReload: throw the view away, build a fresh one.
                Action rebuild = delegate
                {
                    cascadeEvents.Add("rebuild");
                    rebuilt = new DesktopAICompanion.Wpf.PaneView(cascadePane);
                    rebuilt.Build();
                };
                var cascadeView = new DesktopAICompanion.Wpf.PaneView(cascadePane, rebuild, delegate { cascadeEvents.Add("dirty"); });
                var cascadeRoot = cascadeView.Build() as System.Windows.DependencyObject;
                var cascadeCombos = new List<System.Windows.Controls.ComboBox>();
                CollectAll(cascadeRoot, cascadeCombos);
                if (cascadeCombos.Count == 2)
                {
                    cascadeCombos[0].SelectedItem = "dog";
                    ok &= Check(sb, "changing a ReloadOnChange field rebuilds the pane",
                        cascadeEvents.Contains("rebuild") && rebuilt != null);
                    ok &= Check(sb, "the rebuild reaches LoadPending carrying the value just chosen",
                        seenPending != null && seenPending.ContainsKey("pet") && seenPending["pet"] == "dog");
                    ok &= Check(sb, "...so a later field is rebuilt from a choice that is not saved yet",
                        rebuilt != null && rebuilt.Collect()["anim"] == "fetch");
                    // The host greys Apply out at the END of a rebuild, so a signal raised before it is
                    // thrown away and the user is left unable to save the value they just picked.
                    ok &= Check(sb, "the unsaved-edit signal is re-raised AFTER the rebuild, so Apply stays live",
                        cascadeEvents.Count >= 3 &&
                        cascadeEvents[cascadeEvents.Count - 1] == "dirty" &&
                        cascadeEvents[cascadeEvents.Count - 2] == "rebuild");
                    int rebuildsSoFar = cascadeEvents.FindAll(delegate(string e) { return e == "rebuild"; }).Count;
                    cascadeCombos[1].SelectedItem = "nap";
                    ok &= Check(sb, "WITNESS a field without ReloadOnChange rebuilds nothing",
                        cascadeEvents.FindAll(delegate(string e) { return e == "rebuild"; }).Count == rebuildsSoFar);
                    ok &= Check(sb, "Load is never called on a pane that supplies LoadPending", cascadeLoadCalls == 0);
                }
                else ok &= Check(sb, "cascade probe rendered both dropdowns", false);

                // 11b) ReloadOnChange on a pane that supplies only Load (RA-331). Load answers from the
                // store, so the rebuild used to show the STORED value again: the user picked dog, the
                // dropdown snapped back to cat, and Apply lit with cat to save. The stash the cascade
                // takes is now put back over Load's answer, the way LoadPending is handed it above.
                int loadOnlyCascadeLoads = 0;
                var loadOnlyPet = new SettingField { Id = "pet", Label = "Pet", Kind = SettingKind.Enum, Options = new[] { "cat", "dog" }, ReloadOnChange = true };
                var loadOnlyNote = new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text };
                var loadOnlyCascadePane = new OptionsPane
                {
                    Title = "LoadOnlyCascade",
                    Schema = new[] { loadOnlyPet, loadOnlyNote },
                    Load = delegate
                    {
                        loadOnlyCascadeLoads++;
                        return new Dictionary<string, string>(StringComparer.Ordinal) { { "pet", "cat" }, { "note", "stored" } };
                    },
                };
                DesktopAICompanion.Wpf.PaneView loadOnlyRebuilt = null;
                var loadOnlyEvents = new List<string>();
                var loadOnlyCascadeView = new DesktopAICompanion.Wpf.PaneView(loadOnlyCascadePane,
                    delegate
                    {
                        loadOnlyEvents.Add("rebuild");
                        loadOnlyRebuilt = new DesktopAICompanion.Wpf.PaneView(loadOnlyCascadePane);
                        loadOnlyRebuilt.Build();
                    },
                    delegate { loadOnlyEvents.Add("dirty"); });
                var loadOnlyRoot = loadOnlyCascadeView.Build() as System.Windows.DependencyObject;
                var loadOnlyCombos = new List<System.Windows.Controls.ComboBox>();
                var loadOnlyTextBoxes = new List<System.Windows.Controls.TextBox>();
                CollectAll(loadOnlyRoot, loadOnlyCombos);
                CollectAll(loadOnlyRoot, loadOnlyTextBoxes);
                if (loadOnlyCombos.Count == 1 && loadOnlyTextBoxes.Count == 1)
                {
                    loadOnlyTextBoxes[0].Text = "typed";      // an unsaved edit on ANOTHER field
                    loadOnlyCombos[0].SelectedItem = "dog";   // the cascade
                    ok &= Check(sb, "a ReloadOnChange field on a Load-only pane still rebuilds it through Load",
                        loadOnlyRebuilt != null && loadOnlyCascadeLoads == 2);
                    ok &= Check(sb, "...and the rebuilt pane shows the value just picked, not the stored one",
                        loadOnlyRebuilt != null && loadOnlyRebuilt.Collect()["pet"] == "dog");
                    ok &= Check(sb, "...with the pane's other unsaved edit put back too",
                        loadOnlyRebuilt != null && loadOnlyRebuilt.Collect()["note"] == "typed");
                    ok &= Check(sb, "...and the unsaved-edit signal re-raised after the rebuild",
                        loadOnlyEvents.Count >= 2 && loadOnlyEvents[loadOnlyEvents.Count - 1] == "dirty" &&
                        loadOnlyEvents[loadOnlyEvents.Count - 2] == "rebuild");
                    var loadOnlyFresh = new DesktopAICompanion.Wpf.PaneView(loadOnlyCascadePane);
                    loadOnlyFresh.Build();
                    ok &= Check(sb, "WITNESS a Load-only pane built with nothing stashed shows the stored values",
                        loadOnlyFresh.Collect()["pet"] == "cat" && loadOnlyFresh.Collect()["note"] == "stored");
                }
                else ok &= Check(sb, "Load-only cascade probe rendered its dropdown and text box", false);

                // 12) PaneAction.RevealsPath. The refusals are the feature: an unrestricted "open this
                // path" handed to plugins is a shell execution primitive under another name. Every path
                // below lives in TEMP, which is outside the real data root, so the button-level assertions
                // exercise the refusal and this self-test never opens an Explorer window.
                string revealRoot = Path.Combine(Path.GetTempPath(), "dp-wpf-reveal-" + Guid.NewGuid().ToString("N"));
                string revealSibling = revealRoot + "-outside";
                string revealRootLink = revealRoot + "-link";   // a junction pointing AT the root (F376)
                try
                {
                    Directory.CreateDirectory(revealRoot);
                    Directory.CreateDirectory(revealSibling);
                    string insideFile = Path.Combine(revealRoot, "companion.log");
                    File.WriteAllText(insideFile, "x");
                    string outsideFile = Path.Combine(revealSibling, "notes.txt");
                    File.WriteAllText(outsideFile, "x");

                    string refusal;
                    ok &= Check(sb, "WITNESS RevealsPath allows an existing file inside the permitted root",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(insideFile, revealRoot, out refusal) == insideFile && refusal == null);
                    // The sibling's name deliberately STARTS with the root's, which is the containment bug
                    // a bare StartsWith would ship with.
                    ok &= Check(sb, "RevealsPath REFUSES a file outside the permitted roots",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(outsideFile, revealRoot, out refusal) == null &&
                        refusal != null && refusal.StartsWith("✗"));
                    string outsideMessage = refusal;
                    ok &= Check(sb, "...including one reached by climbing out of the root",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(
                            Path.Combine(revealRoot, "..", Path.GetFileName(revealSibling), "notes.txt"), revealRoot, out refusal) == null);
                    ok &= Check(sb, "RevealsPath refuses a path inside the root that is not an existing file",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(Path.Combine(revealRoot, "absent.log"), revealRoot, out refusal) == null);
                    // A directory INSIDE the root, so containment passes and the existence rule is the
                    // only thing left to refuse it. Handing the root itself made this pass off the
                    // containment check with the existence rule deleted.
                    string insideDir = Path.Combine(revealRoot, "nested");
                    Directory.CreateDirectory(insideDir);
                    ok &= Check(sb, "RevealsPath refuses a directory, which is not a file",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(insideDir, revealRoot, out refusal) == null);
                    // Containment is answered BEFORE existence on purpose: the other order turns the
                    // refusal text into a free "does this file exist?" oracle for any path on the disk.
                    DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(
                        Path.Combine(revealSibling, "never-created.txt"), revealRoot, out refusal);
                    ok &= Check(sb, "an outside path is refused identically whether or not it exists",
                        refusal != null && refusal == outsideMessage);

                    // A reparse point inside the root must not become a way out of it.
                    //
                    // Tested with a JUNCTION, not a symbolic link, and that is the whole point. A symlink
                    // needs Developer Mode or elevation, so the symlink test skipped on this account --
                    // and a check that skips is a check the gate cannot enforce. A junction needs
                    // neither, which also makes it the CHEAPER escape and therefore the one that had to
                    // be covered. mklink /J is used because .NET has no junction API.
                    string junction = Path.Combine(revealRoot, "escape");
                    // cmd.exe by its full path: with UseShellExecute=false a bare name reaches CreateProcess, which
                    // searches the current directory ahead of System32 (N-bd-w4-converter-1-03).
                    var mk = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                        "/c mklink /J \"" + junction + "\" \"" + Path.GetDirectoryName(outsideFile) + "\"")
                    // The encoding is pinned rather than left to the console codepage. This is a
                    // GUI process with no console, so GetConsoleOutputCP() returns 0 and .NET reads
                    // that as CP_ACP -- the repo-wide invariant exists because that silently
                    // mojibake'd every non-ASCII glyph on a redirect written by someone who had not
                    // met the bug. Nothing here reads the output, but the rule is repo-wide on
                    // purpose and an exception "because this one does not matter" is how it returns.
                    { UseShellExecute = false, CreateNoWindow = true,
                      RedirectStandardOutput = true, RedirectStandardError = true,
                      StandardOutputEncoding = System.Text.Encoding.UTF8,
                      StandardErrorEncoding = System.Text.Encoding.UTF8 };
                    using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(mk)) p.WaitForExit();

                    string throughJunction = Path.Combine(junction, Path.GetFileName(outsideFile));
                    ok &= Check(sb, "the junction escape is actually set up (so the next check is not vacuous)",
                        Directory.Exists(junction) && File.Exists(throughJunction));
                    // WITNESS: this is the case File.ResolveLinkTarget could not see, because the reparse
                    // point is part way ALONG the path rather than at the end of it.
                    ok &= Check(sb, "RevealsPath refuses a path that leaves the root through a junction",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(throughJunction, revealRoot, out refusal) == null
                        && refusal != null);

                    // ...and a symlink too, where the OS allows one to be made. No SKIP either way: the
                    // junction above already covers the property, so this is an extra rather than the
                    // only coverage, and a check that vanishes on some machines is not a check.
                    int symlinkLegRunsBefore = symlinkLegRuns;
                    int symlinkLegOutputStart = sb.Length;
                    ok &= RevealSymlinkLeg(sb, revealRoot, outsideFile);
                    // What the real run added to its own report, so the witness grades that and not a copy (A11).
                    string symlinkLegOutput = sb.ToString(symlinkLegOutputStart, sb.Length - symlinkLegOutputStart);
                    ok &= RevealSymlinkLegWitness(sb, revealRoot, outsideFile, symlinkLegRunsBefore, symlinkLegOutput);
                    ok &= RevealSymlinkLegFilterCase(sb, revealRoot, outsideFile);
                    ok &= RevealSymlinkLegModeControl(sb, revealRoot, outsideFile);

                    // The ROOT reached through a junction (F376). The escape check above compares the
                    // FILE's resolved path against the root, so the root has to be resolved the same way:
                    // a data root behind a junction, a SUBST or a mapped drive -- which is exactly how a
                    // data directory gets relocated to another drive -- used to refuse every one of its own
                    // files as "outside". The link is a SIBLING of the root pointing at it, so the escape
                    // junction inside the root stays an escape and the witness below can show it.
                    var mkRoot = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                        "/c mklink /J \"" + revealRootLink + "\" \"" + revealRoot + "\"")
                    { UseShellExecute = false, CreateNoWindow = true,
                      RedirectStandardOutput = true, RedirectStandardError = true,
                      StandardOutputEncoding = System.Text.Encoding.UTF8,
                      StandardErrorEncoding = System.Text.Encoding.UTF8 };
                    using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(mkRoot)) p.WaitForExit();
                    string throughRootLink = Path.Combine(revealRootLink, Path.GetFileName(insideFile));
                    ok &= Check(sb, "the junctioned root is actually set up (so the next check is not vacuous)",
                        Directory.Exists(revealRootLink) && File.Exists(throughRootLink));
                    ok &= Check(sb, "a permitted root reached through a junction still allows the files inside it",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(throughRootLink, revealRootLink, out refusal) == throughRootLink
                        && refusal == null);
                    ok &= Check(sb, "WITNESS ...and still refuses a path that leaves it through the escape junction",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(
                            Path.Combine(revealRootLink, "escape", Path.GetFileName(outsideFile)), revealRootLink, out refusal) == null
                        && refusal != null);

                    // ...and through the button, which is where the empty / already-a-result pass-throughs
                    // live: an action must still be able to report a failure the ordinary way.
                    var revealPane = new OptionsPane
                    {
                        Title = "Reveal",
                        Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                        Actions = new[]
                        {
                            new PaneAction { Label = "Show log", RevealsPath = true, InvokeAsync = delegate { return System.Threading.Tasks.Task.FromResult(outsideFile); } },
                            new PaneAction { Label = "Already fine", RevealsPath = true, InvokeAsync = delegate { return System.Threading.Tasks.Task.FromResult("✓ nothing to show"); } },
                            new PaneAction { Label = "Nothing", RevealsPath = true, InvokeAsync = delegate { return System.Threading.Tasks.Task.FromResult(""); } },
                        },
                    };
                    var revealTree = new DesktopAICompanion.Wpf.PaneView(revealPane).Build() as System.Windows.DependencyObject;
                    var revealButtons = new List<System.Windows.Controls.Button>();
                    CollectAll(revealTree, revealButtons);
                    if (revealButtons.Count == 3)
                    {
                        foreach (System.Windows.Controls.Button b in revealButtons)
                            b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        ok &= Check(sb, "a RevealsPath action returning a refused path reports the refusal beside the button",
                            StatusOf(revealButtons[0]) != null && StatusOf(revealButtons[0]).Text.StartsWith("✗"));
                        ok &= Check(sb, "a RevealsPath return that already carries a result marker is shown as a message",
                            StatusOf(revealButtons[1]) != null && StatusOf(revealButtons[1]).Text == "✓ nothing to show");
                        ok &= Check(sb, "a RevealsPath action that returns nothing shows nothing",
                            StatusOf(revealButtons[2]) != null && StatusOf(revealButtons[2]).Text == "");
                    }
                    else ok &= Check(sb, "reveal probe rendered three action buttons", false);
                }
                finally
                {
                    try { Directory.Delete(revealRootLink); } catch { }   // the junction itself, never its target
                    try { Directory.Delete(revealRoot, true); } catch { }
                    try { Directory.Delete(revealSibling, true); } catch { }
                }

                // 12a) The Companions pane decides "active" by ID, not by comparing whole documents.
                // It used to read every installed pet's animations.xml and string-compare it against the
                // active one: about 10 MB of synchronous reads with the full catalog, on every pane
                // selection and after every button press, because Load runs from the control's
                // constructor. The ID is also the question the rest of the app already asks.
                var builtIn = new CompanionCatalog.CompanionInfo { Id = null, IsBuiltIn = true, DisplayName = "eSheep" };
                var hornet = new CompanionCatalog.CompanionInfo { Id = "shimeji-hornet-9b9d1d", IsBuiltIn = false, DisplayName = "Hornet" };
                ok &= Check(sb, "the built-in pet is active when the active id is the built-in id",
                    DesktopAICompanion.Options.CompanionsController.IsActive(builtIn, CompanionCatalog.BuiltInPetId));
                ok &= Check(sb, "an installed pet is active when its own id is the active one",
                    DesktopAICompanion.Options.CompanionsController.IsActive(hornet, "shimeji-hornet-9b9d1d"));
                ok &= Check(sb, "...and case does not decide it, because the id is a folder name on Windows",
                    DesktopAICompanion.Options.CompanionsController.IsActive(hornet, "SHIMEJI-Hornet-9b9d1d"));
                ok &= Check(sb, "WITNESS a pet that is NOT the active one is not marked active",
                    !DesktopAICompanion.Options.CompanionsController.IsActive(hornet, CompanionCatalog.BuiltInPetId));
                ok &= Check(sb, "WITNESS ...and the built-in is not active when another pet is",
                    !DesktopAICompanion.Options.CompanionsController.IsActive(builtIn, "shimeji-hornet-9b9d1d"));
                ok &= Check(sb, "WITNESS no active id marks nothing active, rather than everything",
                    !DesktopAICompanion.Options.CompanionsController.IsActive(hornet, null) &&
                    !DesktopAICompanion.Options.CompanionsController.IsActive(builtIn, ""));

                // 12b) RevealsPath is scoped to the OWNING MODULE, not the whole data root.
                // Both roots are inside AppPaths.DataRoot, so the old rule allowed every one of these and
                // the interesting assertion is the one that now REFUSES. The MAPPING (RevealRootFor) is
                // asserted as pure string shape; the containment DECISION (ResolveRevealTarget) takes its
                // root as a parameter, so it runs against a scratch tree standing in for the data root.
                // This block used to mkdir and recursively delete <live DataRoot>\modules\alpha and \beta
                // on every run -- a module whose id happened to be one of those would have lost its
                // settings to a self-test, with the transcript reading PASS (F316). Nothing here touches
                // the live data root now, and the disk probe asserts that it did not.
                string alphaRoot = DesktopAICompanion.Wpf.PaneView.RevealRootFor("alpha");
                string betaRoot = DesktopAICompanion.Wpf.PaneView.RevealRootFor("beta");
                ok &= Check(sb, "a pane with no owning module keeps the data-root-wide rule",
                    DesktopAICompanion.Wpf.PaneView.RevealRootFor(null) == AppPaths.DataRoot &&
                    DesktopAICompanion.Wpf.PaneView.RevealRootFor("") == AppPaths.DataRoot);
                ok &= Check(sb, "an owned pane is scoped to that module's own storage, inside the data root",
                    alphaRoot != AppPaths.DataRoot && alphaRoot.StartsWith(AppPaths.DataRoot, StringComparison.OrdinalIgnoreCase) &&
                    alphaRoot.EndsWith(Path.Combine("modules", "alpha"), StringComparison.OrdinalIgnoreCase));
                ok &= Check(sb, "two modules do not share a reveal root", alphaRoot != betaRoot);
                string scratchDataRoot = Path.Combine(Path.GetTempPath(), "dp-wpf-owned-" + Guid.NewGuid().ToString("N"));
                string alphaProbeRoot = Path.Combine(scratchDataRoot, "modules", "alphaprobe");
                string betaProbeRoot = Path.Combine(scratchDataRoot, "modules", "betaprobe");
                // Where the probe ids WOULD land in the live root, and whether anything was there before
                // this run: the hygiene check below asserts nothing appears there, and the finally removes
                // only what this run put there -- never a folder that existed before it.
                string liveAlphaRoot = DesktopAICompanion.Wpf.PaneView.RevealRootFor("alphaprobe");
                string liveBetaRoot = DesktopAICompanion.Wpf.PaneView.RevealRootFor("betaprobe");
                bool liveProbeRootsExisted = Directory.Exists(liveAlphaRoot) || Directory.Exists(liveBetaRoot);
                ok &= Check(sb, "WITNESS the live data root holds no module storage named like the probes before they run",
                    !liveProbeRootsExisted);
                try
                {
                    Directory.CreateDirectory(alphaProbeRoot);
                    Directory.CreateDirectory(betaProbeRoot);
                    string alphaFile = Path.Combine(alphaProbeRoot, "own.log");
                    string betaFile = Path.Combine(betaProbeRoot, "someone-elses.log");
                    File.WriteAllText(alphaFile, "x");
                    File.WriteAllText(betaFile, "x");
                    string why;
                    ok &= Check(sb, "WITNESS a module may still reveal a file in its OWN storage",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(alphaFile, alphaProbeRoot, out why) == alphaFile);
                    // THE POINT. This is the case the data-root-wide rule allowed.
                    ok &= Check(sb, "a module may NOT reveal a file inside another module's storage",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(betaFile, alphaProbeRoot, out why) == null && why != null);
                    ok &= Check(sb, "WITNESS the old data-root-wide rule DID allow exactly that",
                        DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(betaFile, scratchDataRoot, out why) == betaFile);
                    // The hygiene assertion (F316), INSIDE the try while the probe tree is on disk, because
                    // that is the moment the old shape had created its directories in the live root.
                    ok &= Check(sb, "the owned-storage probe writes under a scratch root, never under the live data root",
                        Directory.Exists(alphaProbeRoot) &&
                        !Directory.Exists(liveAlphaRoot) && !Directory.Exists(liveBetaRoot));
                }
                finally
                {
                    try { Directory.Delete(scratchDataRoot, true); } catch { }
                    // Belt, for a regression that points the probe back at the live root: the check above
                    // has already failed by then, and what THIS run created goes with it, so a red run does
                    // not poison the next one. Nothing that existed before the run is touched.
                    if (!liveProbeRootsExisted)
                    {
                        try { if (Directory.Exists(liveAlphaRoot)) Directory.Delete(liveAlphaRoot, true); } catch { }
                        try { if (Directory.Exists(liveBetaRoot)) Directory.Delete(liveBetaRoot, true); } catch { }
                    }
                }

                // 12c) The reveal starts Explorer by its FULL PATH (N-bd-w9-tests-scripts-2-03). ShellExecute searches the
                // current directory first for a bare name (measured; PaneView.RevealStartInfo says how), so a bare
                // "explorer.exe" runs any file of that name in the folder the app was started from. RevealStartInfo only
                // builds the start, so nothing opens here; the file it names is never created.
                string revealArgument = Path.Combine(Path.GetTempPath(), "dp-wpf-reveal-" + Guid.NewGuid().ToString("N") + ".log");
                System.Diagnostics.ProcessStartInfo explorerStart = DesktopAICompanion.Wpf.PaneView.RevealStartInfo(revealArgument);
                string windowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                ok &= Check(sb, "reveal-explorer: RevealsPath starts Explorer by its full path in the Windows folder (" +
                    (explorerStart == null ? "no start" : explorerStart.FileName) + ")",
                    explorerStart != null && Path.IsPathFullyQualified(explorerStart.FileName) && windowsFolder.Length > 0 &&
                    string.Equals(explorerStart.FileName, Path.Combine(windowsFolder, "explorer.exe"), StringComparison.OrdinalIgnoreCase));
                ok &= Check(sb, "WITNESS reveal-explorer: explorer.exe is a file in this machine's Windows folder, and the file to show is the start's /select argument",
                    windowsFolder.Length > 0 && File.Exists(Path.Combine(windowsFolder, "explorer.exe")) && explorerStart != null &&
                    explorerStart.Arguments == "/select,\"" + revealArgument + "\"" && explorerStart.UseShellExecute);

                // 13) PaneAction.InvokeWithPendingAsync. InvokeAsync takes no arguments, so an action
                // could only ever see SAVED settings -- every "preview what I just chose" button in every
                // module worked around that. These cases drive the REAL click handler, because the
                // precedence and the guard widening both live in BuildActionRow rather than in the
                // contract, and calling the delegate directly would exercise neither.
                IReadOnlyDictionary<string, string> sawPending = null;
                int plainInvokes = 0;
                var pendingChoice = new SettingField
                {
                    Id = "flavour",
                    Label = "Flavour",
                    Kind = SettingKind.Enum,
                    Options = new[] { "saved", "just-picked" },
                };
                var pendingSecret = new SettingField { Id = "key", Label = "Key", Kind = SettingKind.Secret };
                var pendingPane = new OptionsPane
                {
                    Title = "Pending",
                    Schema = new[] { pendingChoice, pendingSecret },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal) { { "flavour", "saved" } };
                    },
                    Actions = new[]
                    {
                        // Only the new delegate. Before the guards were widened this rendered NO BUTTON.
                        new PaneAction
                        {
                            Label = "Preview",
                            InvokeWithPendingAsync = delegate(IReadOnlyDictionary<string, string> onScreen)
                            {
                                sawPending = onScreen;
                                string flavour;
                                if (onScreen == null || !onScreen.TryGetValue("flavour", out flavour)) flavour = "(absent)";
                                return System.Threading.Tasks.Task.FromResult("✓ " + flavour);
                            },
                        },
                        // Both set: the pending-aware one wins, and the other must not run at all.
                        new PaneAction
                        {
                            Label = "Both",
                            InvokeAsync = delegate
                            {
                                plainInvokes++;
                                return System.Threading.Tasks.Task.FromResult("✗ the old delegate ran");
                            },
                            InvokeWithPendingAsync = delegate(IReadOnlyDictionary<string, string> onScreen)
                            {
                                return System.Threading.Tasks.Task.FromResult("✓ pending won");
                            },
                        },
                        // WITNESS: unchanged behaviour for every module that never sets the new member.
                        new PaneAction
                        {
                            Label = "Plain",
                            InvokeAsync = delegate
                            {
                                plainInvokes++;
                                return System.Threading.Tasks.Task.FromResult("✓ plain ran");
                            },
                        },
                    },
                };
                var pendingView = new DesktopAICompanion.Wpf.PaneView(pendingPane);
                var pendingRoot = pendingView.Build() as System.Windows.DependencyObject;
                var pendingButtons = new List<System.Windows.Controls.Button>();
                CollectAll(pendingRoot, pendingButtons);
                ok &= Check(sb, "an action carrying only InvokeWithPendingAsync still renders a button",
                    pendingButtons.Count == 3);
                var pendingCombos = new List<System.Windows.Controls.ComboBox>();
                CollectAll(pendingRoot, pendingCombos);
                if (pendingButtons.Count == 3 && pendingCombos.Count == 1)
                {
                    // An edit the user has NOT applied. This is the whole point: Load said "saved".
                    pendingCombos[0].SelectedItem = "just-picked";
                    foreach (System.Windows.Controls.Button b in pendingButtons)
                        b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                    ok &= Check(sb, "InvokeWithPendingAsync sees the value just chosen, not the saved one",
                        StatusOf(pendingButtons[0]) != null && StatusOf(pendingButtons[0]).Text == "✓ just-picked");
                    // A FIXTURE witness, and labelled as one: it calls this test's own Load delegate, so
                    // it proves only that "just-picked" above cannot have come from Load. It pins the
                    // assertion above against a degenerate fixture, not any host behaviour (F315).
                    ok &= Check(sb, "WITNESS fixture: Load returns 'saved', so 'just-picked' came from the pending edit",
                        pendingPane.Load()["flavour"] == "saved");
                    // The documented shape of the dictionary, same as Save and LoadPending receive.
                    ok &= Check(sb, "a blank Secret is ABSENT from the pending values, never an empty string",
                        sawPending != null && !sawPending.ContainsKey("key"));
                    ok &= Check(sb, "when both delegates are set the pending-aware one wins",
                        StatusOf(pendingButtons[1]) != null && StatusOf(pendingButtons[1]).Text == "✓ pending won");
                    ok &= Check(sb, "WITNESS an action with no InvokeWithPendingAsync still runs InvokeAsync",
                        StatusOf(pendingButtons[2]) != null && StatusOf(pendingButtons[2]).Text == "✓ plain ran");
                    ok &= Check(sb, "...and the superseded InvokeAsync on the both-set action never ran",
                        plainInvokes == 1);
                }
                else ok &= Check(sb, "pending probe rendered three buttons and one dropdown", false);

                // A ListCard action has its own guard, in a different method from the pane-level one above.
                var listPendingPane = new OptionsPane
                {
                    Title = "ListPending",
                    Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                    Lists = new[]
                    {
                        new ListCard
                        {
                            Title = "Packs",
                            LoadItems = delegate { return new List<ListItem>(); },
                            Actions = new[]
                            {
                                new PaneAction
                                {
                                    Label = "List preview",
                                    InvokeWithPendingAsync = delegate(IReadOnlyDictionary<string, string> onScreen)
                                    {
                                        return System.Threading.Tasks.Task.FromResult("✓ list pending ran");
                                    },
                                },
                            },
                        },
                    },
                };
                var listPendingRoot = new DesktopAICompanion.Wpf.PaneView(listPendingPane).Build() as System.Windows.DependencyObject;
                var listPendingButtons = new List<System.Windows.Controls.Button>();
                CollectAll(listPendingRoot, listPendingButtons);
                if (listPendingButtons.Count == 1)
                {
                    listPendingButtons[0].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "a ListCard action carrying only InvokeWithPendingAsync renders and runs",
                        StatusOf(listPendingButtons[0]) != null && StatusOf(listPendingButtons[0]).Text == "✓ list pending ran");
                }
                else ok &= Check(sb, "list-card pending probe rendered its button", false);

                // 14) THE WINDOW ITSELF, built headlessly and never shown. Four things about it that no
                // pane-level probe can see: how big it opens, what its nav can scroll, what a pane reload
                // arriving late does, and what a redirect by title does to unsaved edits.

                // 14a) F372. The preferred 1050x820 is fitted to the primary work area, because WPF's
                // CenterScreen centres the REQUESTED height and Windows clamps only the SIZE, so a window
                // taller than the work area opened with its caption above the screen top. The fit is a
                // pure function so the displays this box does not have can be handed in.
                System.Windows.Size preferredSize = DesktopAICompanion.Wpf.OptionsWindow.PreferredSize;
                System.Windows.Size minimumSize = DesktopAICompanion.Wpf.OptionsWindow.MinimumSize;
                double clearance = DesktopAICompanion.Wpf.OptionsWindow.WorkAreaClearance;
                System.Windows.Size laptop = DesktopAICompanion.Wpf.OptionsWindow.InitialSize(
                    preferredSize, minimumSize, new System.Windows.Rect(0, 0, 1366, 720));      // 1366x768 under a Win11 taskbar
                ok &= Check(sb, "the settings window fits a 1366x768 laptop's 720 DIP work area, with clearance",
                    laptop.Height <= 720 - clearance && laptop.Height >= minimumSize.Height && laptop.Width <= 1366 - clearance);
                System.Windows.Size scaled = DesktopAICompanion.Wpf.OptionsWindow.InitialSize(
                    preferredSize, minimumSize, new System.Windows.Rect(0, 0, 1280, 672));      // 1080p at 150%
                ok &= Check(sb, "...and a 1080p panel at 150% scaling (672 DIP)",
                    scaled.Height <= 672 - clearance && scaled.Height >= minimumSize.Height);
                ok &= Check(sb, "WITNESS a roomy work area gets the preferred size unchanged",
                    DesktopAICompanion.Wpf.OptionsWindow.InitialSize(
                        preferredSize, minimumSize, new System.Windows.Rect(0, 0, 2560, 1380)) == preferredSize);
                // Per AXIS: an 800x480 work area is too short for the floor (480 - 24 < 520) but wide
                // enough to fit (800 - 24), so the height is the floor and the width is the fit.
                System.Windows.Size cramped = DesktopAICompanion.Wpf.OptionsWindow.InitialSize(
                    preferredSize, minimumSize, new System.Windows.Rect(0, 0, 800, 480));
                ok &= Check(sb, "...and a work area below the floor still yields the floor on that axis, never less",
                    cramped.Height == minimumSize.Height && cramped.Width == 800 - clearance);
                // The monitor the window opens on is the one under the cursor, read in ITS DIPs (RA-326):
                // a 1366x768 laptop panel at 125% under a Win11 taskbar is 1366x728 pixels of work area and
                // 1092.8x582.4 DIPs, which is what the fit has to be handed for the caption to stay on that
                // panel. F372 fitted to the PRIMARY work area, so a roomy primary beside it left the fit at
                // 820. The conversion is pure so the panel this box does not have can be handed in.
                System.Windows.Rect scaledPanel = DesktopAICompanion.Wpf.OptionsWindow.WorkAreaInDips(
                    new System.Drawing.Rectangle(-1366, 312, 1366, 728), 120);
                ok &= Check(sb, "a 125% panel's pixel work area is fitted in that panel's DIPs, not the primary's",
                    Math.Abs(scaledPanel.Width - 1092.8) < 0.01 && Math.Abs(scaledPanel.Height - 582.4) < 0.01 &&
                    Math.Abs(scaledPanel.X + 1092.8) < 0.01 && Math.Abs(scaledPanel.Y - 249.6) < 0.01);
                System.Windows.Rect plainPanel = new System.Windows.Rect(0, 0, 1366, 728);
                ok &= Check(sb, "WITNESS a 96 DPI work area is unchanged by the conversion",
                    DesktopAICompanion.Wpf.OptionsWindow.WorkAreaInDips(new System.Drawing.Rectangle(0, 0, 1366, 728), 96) == plainPanel);
                ok &= Check(sb, "...and a DPI the API could not answer (0) is treated as 96 rather than divided by",
                    DesktopAICompanion.Wpf.OptionsWindow.WorkAreaInDips(new System.Drawing.Rectangle(0, 0, 1366, 728), 0) == plainPanel);

                // Two schema panes, both with a Save so Apply is on screen; the first carries a
                // ReloadPaneAfter action whose task completes when this test says so, and a title long
                // enough to overrun the nav column.
                System.Threading.Tasks.TaskCompletionSource<string> slowAction = null;
                var slowPane = new OptionsPane
                {
                    Title = "Slow pane with a title long enough to overrun the nav column",
                    Schema = new[] { new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text } },
                    Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "note", "" } }; },
                    Save = delegate { return true; },
                    Actions = new[]
                    {
                        new PaneAction
                        {
                            Label = "Slow reset",
                            ReloadPaneAfter = true,
                            InvokeAsync = delegate
                            {
                                slowAction = new System.Threading.Tasks.TaskCompletionSource<string>();
                                return slowAction.Task;
                            },
                        },
                    },
                };
                var otherPane = new OptionsPane
                {
                    Title = "Other",
                    Schema = new[] { new SettingField { Id = "flag", Label = "Flag", Kind = SettingKind.Bool } },
                    Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "flag", "false" } }; },
                    Save = delegate { return true; },
                };
                var window = new DesktopAICompanion.Wpf.OptionsWindow(new List<DesktopAICompanion.Wpf.ShellPane>
                {
                    new DesktopAICompanion.Wpf.SchemaShellPane(slowPane),
                    new DesktopAICompanion.Wpf.SchemaShellPane(otherPane),
                });
                ok &= Check(sb, "the window opens on its first pane",
                    window.SelectedNavIndex == 0 && window.CurrentPaneTitle == slowPane.Title);
                // The constructor must USE the fit. On a roomy display both numbers are 820, so the source
                // invariant in runtime-hardening-selftest.ps1 is what pins the call itself; this pins that
                // the two agree on whatever display the gate runs on. Against the monitor under the cursor
                // (RA-326), read a moment after the constructor read it: the same monitor unless the mouse
                // crosses a monitor edge between the two reads, which no unattended run does.
                ok &= Check(sb, "the window asks for the size the fit says for the monitor it opens on",
                    window.Height == DesktopAICompanion.Wpf.OptionsWindow.InitialSize(
                        preferredSize, minimumSize, DesktopAICompanion.Wpf.OptionsWindow.StartupWorkArea()).Height);

                // 14b) F377. The nav ListBox brings its own ScrollViewer with WPF's horizontal Auto, and in
                // dark mode every ScrollBar takes a vertical-only template: a title wider than the column
                // would have drawn a horizontal bar as a squashed vertical track. Disabled, with the entry
                // trimmed and the whole title in its tooltip.
                ok &= Check(sb, "the nav list never grows a horizontal scrollbar (the dark ScrollBar template is vertical-only)",
                    window.NavHorizontalScrollBarVisibility == System.Windows.Controls.ScrollBarVisibility.Disabled);
                var navEntry = window.NavItemAt(0) as System.Windows.Controls.TextBlock;
                ok &= Check(sb, "a nav entry trims a long title and carries the whole of it as its tooltip",
                    navEntry != null && navEntry.Text == slowPane.Title &&
                    navEntry.TextTrimming == System.Windows.TextTrimming.CharacterEllipsis &&
                    (navEntry.ToolTip as string) == slowPane.Title);

                // 14c) F375. The action row captures its pane's reload delegate and calls it after an
                // await, and the nav stays live during that await. A completion arriving after the user
                // switched panes used to rebuild ITS pane into the content area under a nav still lighting
                // the other one, dropping that pane's edits. The awaited continuation is posted to this
                // thread's dispatcher, so the test pins a dispatcher context and pumps it once.
                System.Threading.SynchronizationContext previousContext = System.Threading.SynchronizationContext.Current;
                System.Threading.SynchronizationContext.SetSynchronizationContext(
                    new System.Windows.Threading.DispatcherSynchronizationContext(
                        System.Windows.Threading.Dispatcher.CurrentDispatcher));
                try
                {
                    var slowButtons = new List<System.Windows.Controls.Button>();
                    CollectAll(window.CurrentContent as System.Windows.DependencyObject, slowButtons);
                    ok &= Check(sb, "the slow pane rendered its action button", slowButtons.Count == 1);
                    if (slowButtons.Count == 1)
                    {
                        slowButtons[0].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        ok &= Check(sb, "WITNESS the action is still running when the user moves on",
                            slowAction != null && !slowAction.Task.IsCompleted);
                        ok &= Check(sb, "the user switches to the other pane meanwhile",
                            window.ShowPane("Other") && window.SelectedNavIndex == 1);
                        object otherContent = window.CurrentContent;
                        slowAction.SetResult("✓ reset");
                        PumpDispatcher();
                        ok &= Check(sb, "a ReloadPaneAfter action finishing after a pane switch does not rebuild its pane over the one on screen",
                            ReferenceEquals(window.CurrentContent, otherContent) && window.SelectedNavIndex == 1 &&
                            window.CurrentPaneTitle == "Other");
                        ok &= Check(sb, "...and leaves nothing stashed for the next build of that pane",
                            !DesktopAICompanion.Wpf.PaneView.ActionRebuildIsStashed);

                        // WITNESS: the same action finishing while its pane IS on screen rebuilds it, and
                        // the rebuilt row still says what the action reported.
                        ok &= Check(sb, "back to the slow pane", window.ShowPane(slowPane.Title) && window.SelectedNavIndex == 0);
                        object slowContentBefore = window.CurrentContent;
                        slowButtons.Clear();
                        CollectAll(slowContentBefore as System.Windows.DependencyObject, slowButtons);
                        if (slowButtons.Count == 1)
                        {
                            slowButtons[0].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            slowAction.SetResult("✓ reset");
                            PumpDispatcher();
                            var rebuiltButtons = new List<System.Windows.Controls.Button>();
                            CollectAll(window.CurrentContent as System.Windows.DependencyObject, rebuiltButtons);
                            ok &= Check(sb, "WITNESS the same action finishing on its own pane rebuilds it and carries its message",
                                !ReferenceEquals(window.CurrentContent, slowContentBefore) && window.CurrentPaneTitle == slowPane.Title &&
                                rebuiltButtons.Count == 1 && StatusOf(rebuiltButtons[0]) != null &&
                                StatusOf(rebuiltButtons[0]).Text == "✓ reset");
                        }
                        else ok &= Check(sb, "the slow pane rendered its action button again", false);

                        // THE SAME PANE (RA-329, RA-330). The F375 guard keyed on pane identity, and the pane
                        // object is the same for every view of it, so a slow action's continuation from a
                        // view the user had left and come back to (or one a faster action had already
                        // rebuilt) still passed it and rebuilt over the FRESH view: its edits gone, the
                        // torn-down view's stash shown in their place. The guard now keys on the build the
                        // view was made under. Start the slow action on this view (V1), leave and return (a
                        // fresh view, V2), edit V2, then let V1's action finish.
                        var v1Buttons = new List<System.Windows.Controls.Button>();
                        CollectAll(window.CurrentContent as System.Windows.DependencyObject, v1Buttons);
                        if (v1Buttons.Count == 1)
                        {
                            v1Buttons[0].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                            ok &= Check(sb, "the user leaves the slow pane and comes back while its action still runs",
                                slowAction != null && !slowAction.Task.IsCompleted &&
                                window.ShowPane("Other") && window.ShowPane(slowPane.Title) && window.SelectedNavIndex == 0);
                            object v2Content = window.CurrentContent;
                            var v2TextBoxes = new List<System.Windows.Controls.TextBox>();
                            CollectAll(v2Content as System.Windows.DependencyObject, v2TextBoxes);
                            if (v2TextBoxes.Count == 1) v2TextBoxes[0].Text = "typed on the fresh view";
                            slowAction.SetResult("✓ reset");
                            PumpDispatcher();
                            ok &= Check(sb, "a ReloadPaneAfter action finishing from a torn-down view of the SAME pane does not rebuild over the fresh view",
                                ReferenceEquals(window.CurrentContent, v2Content) && window.CurrentPaneTitle == slowPane.Title);
                            ok &= Check(sb, "...the fresh view keeps its edit and its Apply stays lit",
                                v2TextBoxes.Count == 1 && v2TextBoxes[0].Text == "typed on the fresh view" && window.IsDirty);
                            ok &= Check(sb, "...and nothing is stashed for the next build of that pane either",
                                !DesktopAICompanion.Wpf.PaneView.ActionRebuildIsStashed);
                            // Leave by nav click (discards) and come back clean, so the redirect checks below
                            // start from the undirtied window they were written against.
                            ok &= Check(sb, "a nav click away and back leaves the pane clean again",
                                window.ShowPane("Other", true) && window.ShowPane(slowPane.Title) && !window.IsDirty);
                        }
                        else ok &= Check(sb, "the slow pane rendered its action button for the same-pane case", false);
                    }
                }
                finally { System.Threading.SynchronizationContext.SetSynchronizationContext(previousContext); }

                // 14d) F368. A redirect by title (the module-update balloon, the restart reopen timer)
                // arrives over whatever pane is up. It used to switch and discard that pane's unsaved
                // edits without a word; now it is refused while the pane is dirty unless told to discard.
                ok &= Check(sb, "WITNESS with nothing edited, a redirect by title switches panes",
                    window.ShowPane("Other") && window.CurrentPaneTitle == "Other");
                var flagBoxes = new List<System.Windows.Controls.CheckBox>();
                CollectAll(window.CurrentContent as System.Windows.DependencyObject, flagBoxes);
                ok &= Check(sb, "the other pane rendered its checkbox", flagBoxes.Count == 1);
                if (flagBoxes.Count == 1)
                {
                    ok &= Check(sb, "a freshly built pane is not dirty", !window.IsDirty);
                    flagBoxes[0].IsChecked = true;
                    ok &= Check(sb, "a field edit makes the window dirty", window.IsDirty);
                    ok &= Check(sb, "a redirect by title is REFUSED while the pane has unsaved edits, and the pane stays",
                        !window.ShowPane(slowPane.Title) && window.CurrentPaneTitle == "Other" && window.IsDirty);
                    ok &= Check(sb, "...a redirect to the pane already showing is a no-op success",
                        window.ShowPane("Other") && window.CurrentPaneTitle == "Other" && window.IsDirty);
                    ok &= Check(sb, "...and an unknown title is refused whatever the state, and known to be unknown",
                        !window.ShowPane("Nowhere") && !window.HasPane("Nowhere") && window.HasPane("Other"));
                    ok &= Check(sb, "WITNESS the same redirect told to discard the edits goes through, and the new pane is clean",
                        window.ShowPane(slowPane.Title, true) && window.CurrentPaneTitle == slowPane.Title && !window.IsDirty);
                }

                // A BUSY custom pane refuses a redirect on the same terms (RA-328). A custom pane is never
                // dirty -- it has no Apply -- so the F368 guard let the module-update balloon land on Modules
                // over a Companions download and cancel it with the pane. The pane reports through
                // IBusyPane; the probe control here stands in for the two shipped panes' download counters.
                var busyProbe = new BusyProbeControl();
                var busyWindow = new DesktopAICompanion.Wpf.OptionsWindow(new List<DesktopAICompanion.Wpf.ShellPane>
                {
                    new DesktopAICompanion.Wpf.CustomShellPane("Busy probe", delegate { return busyProbe; }),
                    new DesktopAICompanion.Wpf.SchemaShellPane(otherPane),
                });
                ok &= Check(sb, "WITNESS a custom pane with nothing in flight lets a redirect by title through",
                    !busyWindow.IsCurrentPaneBusy && busyWindow.ShowPane("Other") && busyWindow.CurrentPaneTitle == "Other");
                ok &= Check(sb, "back to the custom pane",
                    busyWindow.ShowPane("Busy probe") && busyWindow.CurrentPaneTitle == "Busy probe");
                busyProbe.Busy = true;
                ok &= Check(sb, "a redirect by title is REFUSED while the custom pane has a download in flight, and the pane stays",
                    busyWindow.IsCurrentPaneBusy && !busyWindow.ShowPane("Other") && busyWindow.CurrentPaneTitle == "Busy probe");
                ok &= Check(sb, "...and the same redirect told to discard goes through",
                    busyWindow.ShowPane("Other", true) && busyWindow.CurrentPaneTitle == "Other");

                // ---- THE ABOUT WINDOW'S LINKS CARRY THE CLICK POLICY WHEN THEY ARE DRAWN ----
                // WpfHyperlinks rendered any absolute URI as a live link while WebLinks opens only https (and,
                // for project docs, only the repository's github pages), so a pet's [link:http://...] or a
                // mailto: drew blue with a hand cursor and did nothing when clicked (RA-312). A link the click
                // would refuse is now plain text; the ones it would open are still live.
                ok &= Check(sb, "an http pet link renders as plain text, since the click would refuse it",
                    DesktopAICompanion.Wpf.WpfHyperlinks.Link("author", "http://example.org/author", false, null)
                        is System.Windows.Documents.Run);
                ok &= Check(sb, "a mailto: pet link renders as plain text for the same reason",
                    DesktopAICompanion.Wpf.WpfHyperlinks.Link("write", "mailto:someone@example.org", false, null)
                        is System.Windows.Documents.Run);
                ok &= Check(sb, "WITNESS an https pet link renders live",
                    DesktopAICompanion.Wpf.WpfHyperlinks.Link("author", "https://example.org/author", false, null)
                        is System.Windows.Documents.Hyperlink);
                ok &= Check(sb, "a project-doc link off the repository allowlist renders as plain text",
                    DesktopAICompanion.Wpf.WpfHyperlinks.Link("docs", "https://example.org/docs", true, null)
                        is System.Windows.Documents.Run);
                ok &= Check(sb, "WITNESS a project-doc link on the allowlist renders live",
                    DesktopAICompanion.Wpf.WpfHyperlinks.Link("docs",
                        "https://github.com/bigfnj/desktop-ai-companion/blob/main/README.md", true, null)
                        is System.Windows.Documents.Hyperlink);

                // ---- AN "AVAILABLE TO DOWNLOAD" CARD SAYS WHAT THE PET CONTAINS ----
                // An installed card has always carried "N animations  ·  M sounds"; a download card carried
                // only a size, so the number a user actually chooses on was missing from the cards they were
                // choosing between. The counts cannot be computed here, because GetStats reads the installed
                // animations.xml and that is the file not yet downloaded, so they ride in the catalog.
                //
                // Reflected rather than driven through the pane, because building the whole gallery needs a
                // live host and a catalog fetch; the card builder is the unit under test.
                try
                {
                    var cardPane = (System.Windows.Controls.ContentControl)Activator.CreateInstance(
                        typeof(DesktopAICompanion.Wpf.OptionsShell).Assembly
                            .GetType("DesktopAICompanion.Wpf.CompanionsPaneControl"),
                        true);
                    System.Reflection.MethodInfo build = cardPane.GetType().GetMethod(
                        "BuildDownloadCard",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    Type ccType = typeof(DesktopAICompanion.Wpf.OptionsShell).Assembly
                        .GetType("DesktopAICompanion.CatalogCompanion");
                    ok &= Check(sb, "the download-card builder and catalog type are both reachable",
                        build != null && ccType != null);
                    if (build != null && ccType != null)
                    {
                        object cc = Activator.CreateInstance(ccType);
                        ccType.GetField("Id").SetValue(cc, "blue_sheep");
                        ccType.GetField("Name").SetValue(cc, "Pearl");
                        ccType.GetField("Author").SetValue(cc, "Adriano");
                        ccType.GetField("Bytes").SetValue(cc, 1150320);
                        ccType.GetField("Animations").SetValue(cc, 268);
                        ccType.GetField("Sounds").SetValue(cc, 35);
                        var card = (System.Windows.FrameworkElement)build.Invoke(cardPane, new object[] { cc });
                        string cardText = string.Join(" | ", TextOf(card));
                        ok &= Check(sb, "a download card states the animation count (" + cardText + ")",
                            cardText.IndexOf("268 animations", StringComparison.Ordinal) >= 0);
                        ok &= Check(sb, "...and the sound count beside it",
                            cardText.IndexOf("35 sounds", StringComparison.Ordinal) >= 0);
                        ok &= Check(sb, "...and still states the download size",
                            cardText.IndexOf("download", StringComparison.Ordinal) >= 0);
                        // No per-pet sound TOGGLE: that preference applies to an installed pet and there is
                        // nothing yet to apply it to. Asserted because the installed card's line does have
                        // one, and copying that line wholesale is the obvious way to build this.
                        ok &= Check(sb, "...without offering a sound on/off toggle for a pet you do not have",
                            cardText.IndexOf("sound on", StringComparison.Ordinal) < 0 &&
                            cardText.IndexOf("sound off", StringComparison.Ordinal) < 0);

                        // An OLDER catalog carries neither count. The card must then read exactly as it did
                        // before this existed, rather than announcing "0 animations".
                        object older = Activator.CreateInstance(ccType);
                        ccType.GetField("Id").SetValue(older, "bbunny");
                        ccType.GetField("Name").SetValue(older, "Bbunny");
                        ccType.GetField("Bytes").SetValue(older, 33320);
                        string oldText = string.Join(" | ", TextOf((System.Windows.FrameworkElement)build.Invoke(cardPane, new object[] { older })));
                        ok &= Check(sb, "a pre-counts catalog entry shows no count line at all (" + oldText + ")",
                            oldText.IndexOf("animation", StringComparison.Ordinal) < 0 &&
                            oldText.IndexOf("download", StringComparison.Ordinal) >= 0);

                        // Render it, because the assertions above prove the strings and not the card.
                        try
                        {
                            card.Measure(new System.Windows.Size(240, 400));
                            card.Arrange(new System.Windows.Rect(0, 0, 240, card.DesiredSize.Height));
                            card.UpdateLayout();
                            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                                240, (int)Math.Max(1, card.DesiredSize.Height), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                            rtb.Render(card);
                            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                            using (var fs = File.Create(Path.Combine(Path.GetTempPath(), "dp-download-card.png")))
                                enc.Save(fs);
                        }
                        catch (Exception ex) { sb.AppendLine("note: card render skipped (" + ex.GetType().Name + ")"); }
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    sb.AppendLine("FAIL: download-card probe threw " + ex.GetType().Name + ": " + ex.Message);
                }

                // ---- THE SETTINGS WINDOW MUST NOT WAIT ON A SLEEPING NAS ----
                // DescribeNotificationSound runs inside the Preferences pane's Load(), which PaneView.Build()
                // calls on the WPF UI thread. File.Exists against an unreachable UNC path blocks on the SMB
                // connect timeout, so the unbounded version froze the whole window for tens of seconds for a
                // user whose chime lives on a NAS that is asleep.
                //
                // The assertion that matters is the DEADLINE, not the verdict: a bound that still answers
                // true and false correctly but takes 20s to say "did not answer" has fixed nothing. Both are
                // checked, because a probe hard-wired to return null would satisfy the timing one alone.
                string probeFile = Path.Combine(Path.GetTempPath(), "dp-probe-" + Guid.NewGuid().ToString("N") + ".wav");
                try
                {
                    File.WriteAllText(probeFile, "x");
                    ok &= Check(sb, "a bounded file probe still finds a file that is there",
                        DesktopAICompanion.Wpf.OptionsShell.FileExistsBounded(probeFile, 2000) == true);
                    ok &= Check(sb, "a bounded file probe still reports a file that is not there",
                        DesktopAICompanion.Wpf.OptionsShell.FileExistsBounded(probeFile + ".gone", 2000) == false);

                    // A probe that is GUARANTEED to block, rather than a real unreachable UNC path. The UNC
                    // version of this test was written first and was worthless: the first call took the full
                    // 400ms and the second returned in 2ms, because Windows caches an unreachable host, so
                    // the unbounded implementation passed it too. Sleeping five seconds cannot be cached.
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    bool? dead = DesktopAICompanion.Wpf.OptionsShell.ProbeBounded(
                        delegate { System.Threading.Thread.Sleep(5000); return true; }, 400);
                    sw.Stop();
                    ok &= Check(sb, "a filesystem call that hangs gives the settings window back anyway (took "
                        + sw.ElapsedMilliseconds + "ms)", sw.ElapsedMilliseconds < 2000);
                    // And it must never turn a timeout into the false accusation: a path we could not reach
                    // is not a path we know is missing.
                    ok &= Check(sb, "a probe that did not answer reports neither present nor missing", dead == null);
                    string desc = DesktopAICompanion.Wpf.OptionsShell.DescribeNotificationSound(probeFile);
                    ok &= Check(sb, "a present chime is described without a missing-file warning",
                        desc != null && !desc.StartsWith("✗"));
                    ok &= Check(sb, "an absent chime is still described as missing",
                        (DesktopAICompanion.Wpf.OptionsShell.DescribeNotificationSound(probeFile + ".gone") ?? "").StartsWith("✗"));

                    // The PATH, not only the primitive (N-audit-1106-030). The deadline above is ProbeBounded's own;
                    // DescribeNotificationSound, the call Preferences' Load makes, reaches it through FileExistsBounded,
                    // and either of them made unbounded again passed every check here. So the description itself is
                    // driven with a filesystem call that hangs: it must come back inside the bound and say the drive
                    // did not answer.
                    Func<string, bool> realExists = DesktopAICompanion.Wpf.OptionsShell.FileExistsProbe;
                    try
                    {
                        DesktopAICompanion.Wpf.OptionsShell.FileExistsProbe =
                            delegate (string hungPath) { System.Threading.Thread.Sleep(5000); return true; };
                        var swDescribe = System.Diagnostics.Stopwatch.StartNew();
                        string hung = DesktopAICompanion.Wpf.OptionsShell.DescribeNotificationSound(probeFile);
                        swDescribe.Stop();
                        ok &= Check(sb, "the chime description gives the settings window back when its drive hangs (took "
                            + swDescribe.ElapsedMilliseconds + "ms)", swDescribe.ElapsedMilliseconds < 2000);
                        ok &= Check(sb, "the chime description says its hung drive did not answer: " + (hung ?? "(null)"),
                            hung != null && hung.EndsWith("(on a drive that did not answer)", StringComparison.Ordinal));
                    }
                    finally { DesktopAICompanion.Wpf.OptionsShell.FileExistsProbe = realExists; }
                }
                finally { try { File.Delete(probeFile); } catch { } }

                // ---- THE MODULES PANE'S UPDATE ALL (feature/modules-update-all) ----
                ok &= ModulesPaneUpdateAll(sb);

                // ---- THE MODULES PANE'S INSTALL AND REINSTALL, PRESSED (N-audit-1106-031) ----
                ok &= ModulesPaneInstallPressed(sb);

                // ---- WHAT A ReloadPaneAfter REBUILD CARRIES ACROSS (feature/modules-update-all) ----
                ok &= ActionRebuildCarries(sb);

                // ---- WHAT THE MODULES PANE SAYS ABOUT THE CATALOG (feature/catalog-insight) ----
                ok &= ModulesPaneCatalogInsight(sb);
                // ---- lane feature/settings-primitives ----
                ok &= SettingsPrimitives(sb);
                // ---- lane feature/pane-rebuild ----
                ok &= PaneRebuildKeepsPlace(sb);
                // ---- lane feature/host-options ----
                ok &= HostOptions(sb);
                // ---- lane feature/abi-pane-actions ----
                ok &= AbiPaneActions(sb);
                // ---- lane feature/host-abi-180 ----
                ok &= AbiVisibleWhen(sb);
                ok &= AbiSignInGrant(sb);
                // ---- lane fix/modules-signin-right ----
                ok &= ModulesUninstallColumn(sb);
                // ---- lane feature/shimeji-host-settings ----
                ok &= TickSwitchRows(sb);
                // ---- burndown/options-ui-1 ----
                ok &= ApplyRebasesTheBaseline(sb);
                ok &= PreferencesKeepsAnOffGridVolume(sb);
                ok &= PreferencesSelectionChecks(sb, startupRunKey);
                ok &= UsePetRequiresADurableChoice(sb);
                // ---- burndown/w7-options-ui-1 ----
                ok &= ModulesReinstallAsksTheLoader(sb);
                ok &= ModulesRowSaysUninstallPending(sb);
                ok &= ModulesRowOfARenamedFolder(sb);
                // ---- lane 1201-pfhost ----
                ok &= ModulesUpdateOfAModuleInAnotherFolder(sb);
                // ---- burndown/w9-host-2 ----
                ok &= WindowContainsAPaneThatFailsToBuild(sb);
                ok &= ReloadAfterTheWindowClosedIsDeclined(sb);
                ok &= RefreshAfterApplyFollowsInfoOrHeader(sb);
                ok &= ModulesPaneGoneDuringTheDownload(sb);
                // ---- burndown/w10-host-1 ----
                ok &= ExitClosesTheAboutWindow(sb);
                // ---- lane 1129-studio ----
                ok &= SharedCardNames(sb);
                // ---- marathon-1201 tick lane (N-shipped-shimeji-tick-01) ----
                ok &= CatalogUninstallLegs(sb);
                // ---- marathon-1201 lane w2-hostmods ----
                ok &= ModulesPaneHostModsFixes(sb);
                ok &= ModulesPaneHostModsRound2(sb);
                ok &= ModulesPaneHostModsRound3(sb);
                ok &= ModulesPaneHostModsRound4(sb);
                ok &= ModulesPaneHostModsRound5(sb);
                ok &= ModulesPaneHostModsRound6(sb);
                ok &= ResultDialogHasSettingsOwner(sb);
                ok &= CatalogUninstallUpdates(sb);
                // ---- marathon-1201 lane modfix-1207 ----
                ok &= ModulesPaneInstallRedrawGuarded(sb);
                // ---- marathon-1201 lane catfu-1208 ----
                ok &= CatalogUpdateTargets(sb);
            }
            catch (Exception ex) { ok = false; sb.AppendLine("EXC: " + ex.GetType().Name + ": " + ex.Message); }
            return ok;
        }

        private static bool WriteOptionsResult(StringBuilder sb, bool ok)
        {
            sb.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            // TEMP made again first: the result is written even if a leg (or a mutant of one) removed TEMP itself.
            try { Directory.CreateDirectory(Path.GetTempPath()); File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-wpf-options-selftest.txt"), sb.ToString()); } catch { }
            Console.Out.Write(sb.ToString());
            return ok;
        }

        /// <summary>Every TextBlock string in a built card, so an assertion can read what the card actually
        /// says rather than what the builder was asked for.</summary>
        private static List<string> TextOf(System.Windows.DependencyObject root)
        {
            var found = new List<string>();
            if (root == null) return found;
            var tb = root as System.Windows.Controls.TextBlock;
            if (tb != null && !string.IsNullOrWhiteSpace(tb.Text)) found.Add(tb.Text);
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
                found.AddRange(TextOf(System.Windows.Media.VisualTreeHelper.GetChild(root, i)));
            if (n == 0)
            {
                var dec = root as System.Windows.Controls.Decorator;
                if (dec != null) found.AddRange(TextOf(dec.Child));
                var panel = root as System.Windows.Controls.Panel;
                if (panel != null) foreach (System.Windows.UIElement c in panel.Children) found.AddRange(TextOf(c));
                var cc2 = root as System.Windows.Controls.ContentControl;
                if (cc2 != null) found.AddRange(TextOf(cc2.Content as System.Windows.DependencyObject));
            }
            return found;
        }

        private static bool Check(StringBuilder sb, string name, bool cond) { sb.AppendLine((cond ? "PASS: " : "FAIL: ") + name); return cond; }

        internal const string SymlinkLegCheck = "RevealsPath refuses a symlink inside the root whose target is outside it";
        internal const string SymlinkLegDegradedLine =
            "NOTE: DEGRADED: RevealsPath symlink leg: this account cannot create a symbolic link, so only the junction case covered a reparse point inside the root";
        internal const string SymlinkLegWitnessLabel =
            "RevealsPath symlink leg: a run that cannot create a symbolic link says so on a line of its own that the self-test runner counts, and claims no pass";
        // ERROR_PRIVILEGE_NOT_HELD (1314) as the HRESULT .NET puts on the IOException: no Developer Mode and not elevated.
        private const int ErrorPrivilegeNotHeld = unchecked((int)0x80070522);
        // The witness's seam: the failure the link's creation is made to throw instead of creating it. Null in the app.
        [ThreadStatic] private static Exception symlinkFailureForSelfTest;
        // The mode control's seam (A13): the leg takes the link-made branch without creating a link, so that branch's line is
        // graded on a host that cannot make one. False in the app.
        [ThreadStatic] private static bool symlinkMadeForSelfTest;
        // How many times the leg ran, so the witness can tell the real run went through it.
        private static int symlinkLegRuns;
        // The branch the leg's last run took (A13), so the witness requires that mode's line and no other.
        private static string symlinkLegBranch;
        private const string SymlinkBranchMade = "link made";
        private const string SymlinkBranchPrivilegeMissing = "privilege missing";
        private const string SymlinkBranchOtherFailure = "other failure";

        private static string SymlinkLegLinkPath(string revealRoot) { return Path.Combine(revealRoot, "shortcut.log"); }

        /// <summary>N-ci-wpf-inline-degraded-01 (setstart-1208). The symlink leg of the RevealsPath checks: a symlink inside the
        /// root whose target is outside it is refused.</summary>
        private static bool RevealSymlinkLeg(StringBuilder sb, string revealRoot, string outsideFile)
        {
            symlinkLegRuns++;
            symlinkLegBranch = null;
            string linkPath = SymlinkLegLinkPath(revealRoot);
            string refusal;
            try
            {
                if (symlinkFailureForSelfTest != null) throw symlinkFailureForSelfTest;
                if (!symlinkMadeForSelfTest) File.CreateSymbolicLink(linkPath, outsideFile);
                symlinkLegBranch = SymlinkBranchMade;
            }
            catch (IOException ex) when (ex.HResult == ErrorPrivilegeNotHeld)
            {
                // Only the missing privilege is a degraded run, said on a line of its own that the runner counts and
                // that claims no pass; the junction case above still covered a reparse point inside the root.
                symlinkLegBranch = SymlinkBranchPrivilegeMissing;
                sb.AppendLine(SymlinkLegDegradedLine);
                return true;
            }
            catch (Exception ex)
            {
                symlinkLegBranch = SymlinkBranchOtherFailure;
                return Check(sb, SymlinkLegCheck + " (the link could not be made: " + ex.GetType().Name + " 0x" +
                    ex.HResult.ToString("X8") + ": " + ex.Message + ")", false);
            }
            return Check(sb, SymlinkLegCheck,
                DesktopAICompanion.Wpf.PaneView.ResolveRevealTarget(linkPath, revealRoot, out refusal) == null);
        }

        /// <summary>A13: whether a segment of a report is exactly the one line the leg writes for the branch it took, with that
        /// line's terminator and nothing else. The link-made branch writes its check's pass; the missing privilege writes the
        /// counted degraded line; another failure has no line a witness accepts.</summary>
        private static bool SymlinkLegLineIs(string branch, string segment)
        {
            string expected = branch == SymlinkBranchMade ? "PASS: " + SymlinkLegCheck
                : branch == SymlinkBranchPrivilegeMissing ? SymlinkLegDegradedLine : null;
            if (expected == null || segment == null) return false;
            // The terminator is part of the line: without it the next line of the report runs onto this one.
            return segment == expected + Environment.NewLine;
        }

        /// <summary>Whether a symbolic link is at the leg's path, read from the file system rather than from the leg (A13).</summary>
        private static bool SymlinkObservedAt(string linkPath)
        {
            try { return (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        /// <summary>The leg's witness, right after the real run: that run went through the leg, and the leg, made to meet the
        /// missing privilege, writes exactly one line, the one the self-test runner counts as degraded (its pattern, written
        /// here), and no pass; made to meet any other failure, it writes a failure and no degraded line.</summary>
        private static bool RevealSymlinkLegWitness(StringBuilder sb, string revealRoot, string outsideFile, int runsBefore,
            string realOutput)
        {
            bool realRun = symlinkLegRuns == runsBefore + 1;
            // The real run's own segment of its report is exactly the line for the branch that run took, terminator included
            // (A13): the counted degraded line where this account could not make the link, its pass where it could. The
            // branch the leg recorded must agree with the file system, so a leg that wrote the other mode's line fails here
            // on a host of either kind. A leg handed a report nobody reads leaves the segment empty.
            string realBranch = symlinkLegBranch;
            bool linkObserved = SymlinkObservedAt(SymlinkLegLinkPath(revealRoot));
            bool branchAgrees = realBranch != null && (realBranch == SymlinkBranchMade) == linkObserved;
            string[] realLines = (realOutput ?? "").Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            bool realLine = branchAgrees && SymlinkLegLineIs(realBranch, realOutput);
            var degraded = new StringBuilder();
            var other = new StringBuilder();
            bool degradedResult, otherResult;
            try
            {
                symlinkFailureForSelfTest = new IOException("fixture: a required privilege is not held by the client", ErrorPrivilegeNotHeld);
                degradedResult = RevealSymlinkLeg(degraded, revealRoot, outsideFile);
                symlinkFailureForSelfTest = new UnauthorizedAccessException("fixture: access is denied");
                otherResult = RevealSymlinkLeg(other, revealRoot, outsideFile);
            }
            finally { symlinkFailureForSelfTest = null; }
            string[] lines = degraded.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            bool counted = lines.Length == 1 && lines[0] == SymlinkLegDegradedLine &&
                System.Text.RegularExpressions.Regex.IsMatch(lines[0], @"^\s*(\[[^\]]*\]\s*)?(NOTE:\s*)?DEGRADED:");
            string otherText = other.ToString();
            bool otherFails = !otherResult && otherText.StartsWith("FAIL: " + SymlinkLegCheck, StringComparison.Ordinal) &&
                !otherText.Contains("DEGRADED") && !otherText.Contains("PASS");
            return Check(sb, SymlinkLegWitnessLabel + " (real run through the leg " + realRun + ", branch '" + (realBranch ?? "(none)") +
                "', link observed " + linkObserved + ", its report gained [" + string.Join(" | ", realLines) + "]; privilege missing: returned " +
                degradedResult + ", wrote [" + string.Join(" | ", lines) + "]; another failure: returned " + otherResult + ", wrote [" +
                otherText.Trim() + "])", realRun && realLine && degradedResult && counted && otherFails);
        }

        internal const string SymlinkLegFilterLabel =
            "RevealsPath symlink leg: an IOException with another HResult is a failure, not a degraded run";
        // ERROR_ALREADY_EXISTS (183) as the HRESULT on an IOException, a failure CreateSymbolicLink can really return.
        private const int ErrorAlreadyExists = unchecked((int)0x800700B7);

        /// <summary>The filter itself (A11): an IOException that is not the missing privilege is a failure naming its HRESULT,
        /// never the degraded line.</summary>
        private static bool RevealSymlinkLegFilterCase(StringBuilder sb, string revealRoot, string outsideFile)
        {
            var leg = new StringBuilder();
            bool result;
            try
            {
                symlinkFailureForSelfTest = new IOException("fixture: the file already exists", ErrorAlreadyExists);
                result = RevealSymlinkLeg(leg, revealRoot, outsideFile);
            }
            finally { symlinkFailureForSelfTest = null; }
            string text = leg.ToString().Trim();
            return Check(sb, SymlinkLegFilterLabel + " (returned " + result + ", wrote [" + text + "])",
                !result && text.StartsWith("FAIL: " + SymlinkLegCheck, StringComparison.Ordinal) && text.Contains("0x800700B7") &&
                !text.Contains("DEGRADED") && text.IndexOf('\n') < 0);
        }

        internal const string SymlinkLegModeLabel =
            "RevealsPath symlink leg: each branch writes its own line with its terminator, and the line check refuses the other branch's line and an unterminated one";

        /// <summary>A13's focused control, on one host (Q6: no hosted two-mode run). The leg is driven down both branches through
        /// its seams: made to take the link-made branch without creating a link, and made to meet the missing privilege. Each
        /// must write exactly its own line, terminator included, and the witness's line check must refuse the other branch's
        /// line and each line without its terminator.</summary>
        private static bool RevealSymlinkLegModeControl(StringBuilder sb, string revealRoot, string outsideFile)
        {
            var made = new StringBuilder();
            var missing = new StringBuilder();
            bool madeResult, missingResult;
            string madeBranch, missingBranch;
            try
            {
                symlinkMadeForSelfTest = true;
                madeResult = RevealSymlinkLeg(made, revealRoot, outsideFile);
                madeBranch = symlinkLegBranch;
                symlinkMadeForSelfTest = false;
                symlinkFailureForSelfTest = new IOException("fixture: a required privilege is not held by the client", ErrorPrivilegeNotHeld);
                missingResult = RevealSymlinkLeg(missing, revealRoot, outsideFile);
                missingBranch = symlinkLegBranch;
            }
            finally { symlinkMadeForSelfTest = false; symlinkFailureForSelfTest = null; }
            string madeText = made.ToString(), missingText = missing.ToString();
            bool eachOwn = madeResult && madeBranch == SymlinkBranchMade && SymlinkLegLineIs(SymlinkBranchMade, madeText) &&
                missingResult && missingBranch == SymlinkBranchPrivilegeMissing && SymlinkLegLineIs(SymlinkBranchPrivilegeMissing, missingText);
            bool crossRefused = !SymlinkLegLineIs(SymlinkBranchMade, missingText) && !SymlinkLegLineIs(SymlinkBranchPrivilegeMissing, madeText);
            bool unterminatedRefused = !SymlinkLegLineIs(SymlinkBranchMade, madeText.TrimEnd('\r', '\n')) &&
                !SymlinkLegLineIs(SymlinkBranchPrivilegeMissing, missingText.TrimEnd('\r', '\n'));
            return Check(sb, SymlinkLegModeLabel + " (link made: branch '" + (madeBranch ?? "(none)") + "', returned " + madeResult +
                ", wrote [" + madeText.Replace("\r", "\\r").Replace("\n", "\\n") + "]; privilege missing: branch '" + (missingBranch ?? "(none)") +
                "', returned " + missingResult + ", wrote [" + missingText.Replace("\r", "\\r").Replace("\n", "\\n") + "]; each branch its own line " +
                eachOwn + ", the other branch's line refused " + crossRefused + ", an unterminated line refused " + unterminatedRefused + ")",
                eachOwn && crossRefused && unterminatedRefused);
        }

        /// <summary>What a failing pixel check adds to its line when a render it read came back blank: it names the state,
        /// so a gate run from a disconnected or minimized session reads as that and not as a host regression.</summary>
        internal const string BlankRenderNote = "[render blank: is the Windows session disconnected, or its Remote Desktop window minimized?]";

        /// <summary>A pixel check's line: <paramref name="name"/>, and the blank-render note after it when the check fails
        /// and any render it read is <see cref="PaneRender.Blank"/>. At the END, so a mutation case still matches the name.</summary>
        private static string PixelLabel(string name, bool cond, params PaneRender[] renders)
        {
            if (cond || renders == null) return name;
            foreach (PaneRender render in renders)
                if (render != null && render.Blank) return name + " " + BlankRenderNote;
            return name;
        }

        /// <summary><see cref="Check"/> for an assertion that reads pixels from <paramref name="renders"/>.</summary>
        private static bool PixelCheck(StringBuilder sb, string name, bool cond, params PaneRender[] renders)
        {
            return Check(sb, PixelLabel(name, cond, renders), cond);
        }

        /// <summary>A custom pane control whose busy state the test sets by hand, standing in for the
        /// Companions and Modules panes' download counters (RA-328).</summary>
        private sealed class BusyProbeControl : System.Windows.Controls.ContentControl, DesktopAICompanion.Wpf.IBusyPane
        {
            public bool Busy;
            public bool IsBusy { get { return Busy; } }
        }

        /// <summary>
        /// The Modules pane's Install and Reinstall buttons, pressed against ModulesPaneProbe's fakes (N-audit-1106-031).
        /// Until InstallModuleAsync took the download, the staging root and both markers through the pane's seams, only an
        /// order regex in tests/runtime-hardening-selftest.ps1 covered this flow, and no button was ever pressed. Install:
        /// the payload lands whole in modules/&lt;id&gt; (unpacked in staging and moved, F367), a pending uninstall of that
        /// id is forgotten (F352), the restart is asked once and the status names the module. Reinstall: the installed
        /// folder is left alone, the payload is staged and marked for the next launch, and the status says so.
        /// </summary>
        private static bool ModulesPaneInstallPressed(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("install-press");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                // ---- Install: a catalog module not on disk, with a stale pending uninstall of its id ----
                var fresh = new ModulesPaneProbe(root, "install");
                fresh.Available("gamma", "Gamma", "1.2.0");
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("gamma", fresh.RemovalMarker);
                fresh.Build();
                System.Windows.Controls.Button install = ModulesPaneProbe.Find(fresh.Buttons(), "Install");
                if (install != null) ModulesPaneProbe.Press(install);
                bool installed = PumpUntil(delegate { return fresh.Pane.StatusText.StartsWith("Gamma ", StringComparison.Ordinal); }, 20000);
                string installedDll = Path.Combine(fresh.ModulesRoot, "gamma", "Gamma.dll");
                string installedText = File.Exists(installedDll) ? File.ReadAllText(installedDll) : "(missing)";
                ok &= Check(sb, "install-press: Install downloads the module and moves it whole into modules/<id>, leaving no staging folder (" +
                    fresh.Describe() + "; installed " + installedText + ")",
                    install != null && installed && fresh.Downloads.Count == 1 && fresh.Downloads[0] == "gamma" &&
                    installedText == "gamma 1.2.0" &&
                    !Directory.Exists(Path.Combine(fresh.StagingRoot, "gamma.staged")) && fresh.MarkedIds().Length == 0);
                ok &= Check(sb, "install-press: Install forgets a pending uninstall of the id it installed (marked " +
                    DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("gamma", fresh.RemovalMarker) + ")",
                    installed && !DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("gamma", fresh.RemovalMarker));
                ok &= Check(sb, "install-press: Install asks to restart once and names the module (" + fresh.Pane.StatusText + "; " + fresh.Describe() + ")",
                    installed && fresh.RestartQuestions() == 1 &&
                    fresh.Pane.StatusText == "Gamma installed. Restart when you're ready to apply it.");

                // ---- Reinstall: a module on disk that failed to load, reinstalled from its catalog entry ----
                var broken = new ModulesPaneProbe(root, "reinstall");
                broken.FailedToLoad("delta", "Delta", "2.0.0", "Could not load file or assembly.");
                broken.Build();
                System.Windows.Controls.Button reinstall = ModulesPaneProbe.Find(broken.Buttons(), "Reinstall v2.0.0");
                if (reinstall != null) ModulesPaneProbe.Press(reinstall);
                bool staged = PumpUntil(delegate { return broken.Pane.StatusText.StartsWith("Delta ", StringComparison.Ordinal); }, 20000);
                string kept = Path.Combine(broken.ModulesRoot, "delta", "Delta.dll");
                string keptText = File.Exists(kept) ? File.ReadAllText(kept) : "(missing)";
                ok &= Check(sb, "install-press: Reinstall stages the payload and marks it for the next launch, leaving the installed folder alone (" +
                    broken.Describe() + "; installed " + keptText + ")",
                    reinstall != null && staged && broken.Downloads.Count == 1 && broken.Downloads[0] == "delta" &&
                    broken.StagedHolds("delta", "Delta", "2.0.0") && broken.MarkedAre("delta") && keptText == "delta damaged");
                ok &= Check(sb, "install-press: Reinstall says it is ready and asks to restart once (" + broken.Pane.StatusText + "; " + broken.Describe() + ")",
                    staged && broken.RestartQuestions() == 1 &&
                    broken.Pane.StatusText == "Delta is ready to reinstall. Your settings are kept. Restart when you're ready to apply it.");
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the install-press probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: install-press scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-audit-1106-259: a module that failed to load, whose catalog build needs a newer app than this one. The row's
        /// Reinstall used to offer that build without asking the loader's question, so it was downloaded and staged and
        /// then refused at the next start. Pressed here the way WPF would (ModulesPaneProbe.Press raises Click even on a
        /// disabled button, so a held button that still carries its handler downloads and fails the check). WITNESS: the
        /// same row with a build this host can run offers Reinstall enabled.
        /// </summary>
        private static bool ModulesReinstallAsksTheLoader(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("reinstall-newer");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                var tooNew = new ModulesPaneProbe(root, "too-new");
                tooNew.FailedToLoad("epsilon", "Epsilon", "3.0.0", "Could not load file or assembly.", "999.0.0");
                tooNew.FailedToLoad("zeta", "Zeta", "1.0.1", "Could not load file or assembly.");
                tooNew.Build();
                List<System.Windows.Controls.Button> buttons = tooNew.Buttons();
                System.Windows.Controls.Button held = ModulesPaneProbe.Find(buttons, "Reinstall v3.0.0");
                System.Windows.Controls.Button runnable = ModulesPaneProbe.Find(buttons, "Reinstall v1.0.1");
                ok &= Check(sb, "reinstall-newer: WITNESS a build this host can run offers Reinstall enabled (" + ModulesPaneProbe.Captions(buttons) + ")",
                    runnable != null && runnable.IsEnabled);
                if (held != null) ModulesPaneProbe.Press(held);
                PumpUntil(delegate { return !tooNew.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "reinstall-newer: Reinstall of a build this host cannot run is held and downloads nothing (" +
                    (held == null ? "no Reinstall v3.0.0: " + ModulesPaneProbe.Captions(buttons) : "enabled " + held.IsEnabled) + "; " + tooNew.Describe() + ")",
                    held != null && !held.IsEnabled && tooNew.Downloads.Count == 0 && tooNew.MarkedIds().Length == 0 &&
                    !Directory.Exists(Path.Combine(tooNew.StagingRoot, "epsilon.staged")));
                var blocks = new List<System.Windows.Controls.TextBlock>();
                CollectAll(tooNew.Pane, blocks);
                int needsLines = 0;
                foreach (System.Windows.Controls.TextBlock block in blocks)
                    if ((block.Text ?? "").StartsWith("v3.0.0 needs a newer app: needs host 999.0.0 or newer", StringComparison.Ordinal)) needsLines++;
                ok &= Check(sb, "reinstall-newer: the row names the build and the app it needs (" + needsLines + " such lines)", needsLines == 1);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the reinstall-newer probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: reinstall-newer scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        internal const string PendingRemovalNote = "Set to be uninstalled at the next start.";

        private static bool RemovalOutcomeOnNextOpen(StringBuilder sb, string root)
        {
            const string folder = "unused-folder";
            const string cleanup = "finished-install";
            const string missing = "missing-install";
            var probe = new ModulesPaneProbe(root, "removal-outcome");
            string data = Path.Combine(root, "preferences");
            string installed = Directory.CreateDirectory(Path.Combine(probe.ModulesRoot, folder)).FullName;
            string preferences = Directory.CreateDirectory(Path.Combine(data, folder)).FullName;
            string staged = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareStagingDirectory(folder, probe.StagingRoot);
            probe.Build();
            bool ok = Check(sb, "REMOVAL_PANE_LISTS_FOLDER", probe.CountText(folder) == 1);
            DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval(folder, probe.RemovalMarker);
            probe.Installed(cleanup, "Finished install", "1.0.0");
            probe.Loaded.Clear(); // A new host has not loaded either module at startup.
            DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval(cleanup, probe.RemovalMarker);
            DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval(missing, probe.RemovalMarker);
            string locked = Path.Combine(Directory.CreateDirectory(Path.Combine(data, cleanup)).FullName, "settings");
            var logged = new List<string>();
            var removed = new List<string>();
            using (var held = new FileStream(locked, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                DesktopAICompanion.Plugins.PendingModuleRemovals.ProcessPending(probe.ModulesRoot, probe.RemovalMarker,
                    data, probe.StagingRoot, logged.Add, removed, (id, message) => probe.RemovalNotices[id] = message);

            const string refusal = folder + " was not removed: the folder has no recognizable module DLL. Restore the original module files and restart to retry.";
            ok &= Check(sb, "REMOVAL_REFUSAL_KEEPS_MODULE_DATA_STAGING_AND_GRANT", Directory.Exists(installed) &&
                Directory.Exists(preferences) && Directory.Exists(staged) && removed.Count == 0 &&
                DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked(folder, probe.RemovalMarker));
            ok &= Check(sb, "REMOVAL_LOGS_NAMED_REFUSAL", logged.Exists(line => line.StartsWith(refusal, StringComparison.Ordinal)));
            probe.Build();
            ok &= Check(sb, "REMOVAL_PANE_SHOWS_NAMED_REFUSAL", probe.CountText(refusal) == 1 && probe.CountText(PendingRemovalNote) == 0);
            string cleanupNotice;
            ok &= Check(sb, "REMOVAL_PANE_SHOWS_PENDING_CLEANUP_WITHOUT_INSTALL", !Directory.Exists(Path.Combine(probe.ModulesRoot, cleanup)) &&
                probe.RemovalNotices.TryGetValue(cleanup, out cleanupNotice) && cleanupNotice.StartsWith(cleanup + " was removed, but its cleanup could not finish", StringComparison.Ordinal) &&
                cleanupNotice.Contains("restart to retry", StringComparison.Ordinal) && probe.CountText(cleanupNotice) == 1);
            ok &= Check(sb, "REMOVAL_PANE_MISSING_INSTALL_GUIDANCE", probe.CountText(missing +
                " was not removed: the installed folder is missing and there is no receipt of an earlier uninstall. Restore the original module folder and restart to retry.") == 1);
            return ok;
        }

        /// <summary>
        /// N-audit-1106-258: a module whose uninstall waits for the next start (the restart was declined) says so on its
        /// row, and a row that still offers Update or Reinstall says that pressing it cancels the uninstall, which is what
        /// its MarkForUpdate does (F352). The row looked like any other before. WITNESS: an unmarked row says nothing.
        /// </summary>
        private static bool ModulesRowSaysUninstallPending(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("uninstall-pending");
            try
            {
                ok &= RemovalOutcomeOnNextOpen(sb, root);
                var probe = new ModulesPaneProbe(root, "pending");
                probe.Installed("plain", "Plain", "1.0.0");
                probe.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                probe.FailedToLoad("broken", "Broken", "2.0.0", "Could not load file or assembly.");
                probe.Installed("kept", "Kept", "1.0.0");
                foreach (string id in new[] { "plain", "alpha", "broken" })
                    DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval(id, probe.RemovalMarker);
                probe.Build();
                var blocks = new List<System.Windows.Controls.TextBlock>();
                CollectAll(probe.Pane, blocks);
                int said = 0;
                foreach (System.Windows.Controls.TextBlock block in blocks)
                    if ((block.Text ?? "").StartsWith(PendingRemovalNote, StringComparison.Ordinal)) said++;
                ok &= Check(sb, "uninstall-pending: each row whose uninstall waits for the next start says so, and no other row does (" + said + " of 3)",
                    said == 3);
                ok &= Check(sb, "uninstall-pending: a row still offering Update or Reinstall says that pressing it cancels the uninstall, and one offering neither does not (" +
                    ModulesPaneProbe.Captions(probe.Buttons()) + ")",
                    probe.CountText(PendingRemovalNote + " Updating it cancels the uninstall.") == 1 &&
                    probe.CountText(PendingRemovalNote + " Reinstalling it cancels the uninstall.") == 1 &&
                    probe.CountText(PendingRemovalNote) == 1);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the uninstall-pending probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: uninstall-pending scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// F-A35 (marathon 2026-12-01), Codex A's alpha-in-beta case: module alpha 1.0 loaded from folder "beta", the catalog
        /// offering alpha 2.0 and beta 3.0. The pane matched the catalog by FOLDER, so the row and Update all offered beta
        /// 3.0 for the loaded alpha, staging unpacked beta into beta.staged, and alpha was listed as a new install. The catalog
        /// id and the destination are two facts: the offer is alpha 2.0 (the module's own id), its payload is staged into
        /// the folder it was loaded from (beta.staged holds Alpha.dll "alpha 2.0") and that folder is marked; alpha is not
        /// offered as new. The row's path and Update all's path, each pressed in its own probe, nothing restarted.
        /// </summary>
        private static bool ModulesUpdateOfAModuleInAnotherFolder(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("alias-folder");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                Func<string, bool, ModulesPaneProbe> alphaInBeta = delegate (string name, bool withGamma)
                {
                    var probe = new ModulesPaneProbe(root, name);
                    string beta = Path.Combine(probe.ModulesRoot, "beta");
                    Directory.CreateDirectory(beta);
                    File.WriteAllText(Path.Combine(beta, "Alpha.dll"), "alpha 1.0.0");
                    probe.Loaded["beta"] = new ModuleInfo { Id = "alpha", Name = "Alpha", Version = "1.0.0" };
                    probe.Available("alpha", "Alpha", "2.0.0");
                    probe.Available("beta", "Beta", "3.0.0");
                    if (withGamma) probe.Offer("gamma", "Gamma", "1.0.0", "1.1.0");
                    probe.Answer = delegate { return false; };   // decline every restart
                    probe.Build();
                    return probe;
                };
                Func<ModulesPaneProbe, string> stagedInBeta = delegate (ModulesPaneProbe probe)
                {
                    string file = Path.Combine(probe.StagingRoot, "beta.staged", "Alpha.dll");
                    string other = Path.Combine(probe.StagingRoot, "beta.staged", "Beta.dll");
                    return (File.Exists(file) ? File.ReadAllText(file) : "-") + (File.Exists(other) ? " + " + File.ReadAllText(other) : "");
                };

                var row = alphaInBeta("alias-row", false);
                List<System.Windows.Controls.Button> rowButtons = row.Buttons();
                System.Windows.Controls.Button rowUpdate = ModulesPaneProbe.Find(rowButtons, "Update to v2.0.0");
                int installCards = 0;
                foreach (System.Windows.Controls.Button b in rowButtons) if ((b.Content as string) == "Install") installCards++;
                ok &= Check(sb, "alias-folder: alpha loaded from folder beta is offered alpha 2.0, never beta 3.0, and not as a new install (" +
                    ModulesPaneProbe.Captions(ModulesPaneProbe.Visible(rowButtons)) + "; install cards " + installCards + ")",
                    rowUpdate != null && ModulesPaneProbe.Find(rowButtons, "Update to v3.0.0") == null && installCards == 0);
                if (rowUpdate != null)
                {
                    ModulesPaneProbe.Press(rowUpdate);
                    PumpUntil(delegate { return row.Downloads.Count == 1 && !row.Pane.IsBusy && row.MarkedIds().Length > 0; }, 20000);
                }
                ok &= Check(sb, "alias-folder: the row stages alpha's payload into the folder it was loaded from and marks that folder (" +
                    "downloads " + string.Join(",", row.Downloads.ToArray()) + ", beta.staged " + stagedInBeta(row) + ", marked " +
                    string.Join(",", row.MarkedIds()) + "; " + row.Pane.StatusText + ")",
                    row.Downloads.Count == 1 && row.Downloads[0] == "alpha" && stagedInBeta(row) == "alpha 2.0.0" && row.MarkedAre("beta"));

                var all = alphaInBeta("alias-all", true);
                System.Windows.Controls.Button updateAll = ModulesPaneProbe.UpdateAll(all.Buttons());
                if (updateAll != null)
                {
                    ModulesPaneProbe.Press(updateAll);
                    PumpUntil(delegate { return !all.Pane.IsBusy && all.Downloads.Count == 2; }, 20000);
                    PumpUntil(delegate { return !all.Pane.IsBusy; }, 20000);
                }
                ok &= Check(sb, "alias-folder: Update all stages alpha's payload into the folder it was loaded from and marks that folder (" +
                    "button " + (updateAll == null ? "absent" : updateAll.Content as string) + ", downloads " + string.Join(",", all.Downloads.ToArray()) +
                    ", beta.staged " + stagedInBeta(all) + ", marked " + string.Join(",", all.MarkedIds()) + ")",
                    updateAll != null && all.Downloads.Contains("alpha") && !all.Downloads.Contains("beta") &&
                    stagedInBeta(all) == "alpha 2.0.0" && all.StagedHolds("gamma", "Gamma", "1.1.0") && all.MarkedAre("beta", "gamma"));

                // F-A35 rework (Codex A): the folder is a PHYSICAL name the loader accepts, spaces included, and is validated
                // as one; "My Module" was refused before the download with "Unsafe module id" by the catalog-id rule.
                Func<bool, ModulesPaneProbe> alphaInMyModule = delegate (bool withGamma)
                {
                    var probe = new ModulesPaneProbe(root, withGamma ? "spaced-all" : "spaced-row");
                    string spaced = Path.Combine(probe.ModulesRoot, "My Module");
                    Directory.CreateDirectory(spaced);
                    File.WriteAllText(Path.Combine(spaced, "Alpha.dll"), "alpha 1.0.0");
                    probe.Loaded["My Module"] = new ModuleInfo { Id = "alpha", Name = "Alpha", Version = "1.0.0" };
                    probe.Available("alpha", "Alpha", "2.0.0");
                    if (withGamma) probe.Offer("gamma", "Gamma", "1.0.0", "1.1.0");
                    probe.Answer = delegate { return false; };
                    probe.Build();
                    return probe;
                };
                Func<ModulesPaneProbe, string> stagedInMyModule = delegate (ModulesPaneProbe probe)
                {
                    string file = Path.Combine(probe.StagingRoot, "My Module.staged", "Alpha.dll");
                    return File.Exists(file) ? File.ReadAllText(file) : "-";
                };
                var spacedRow = alphaInMyModule(false);
                System.Windows.Controls.Button spacedUpdate = ModulesPaneProbe.Find(spacedRow.Buttons(), "Update to v2.0.0");
                if (spacedUpdate != null)
                {
                    ModulesPaneProbe.Press(spacedUpdate);
                    PumpUntil(delegate { return !spacedRow.Pane.IsBusy && (spacedRow.MarkedIds().Length > 0 || spacedRow.Pane.StatusText.StartsWith("Couldn't", StringComparison.Ordinal)); }, 20000);
                }
                ok &= Check(sb, "alias-folder: the row stages alpha into a folder named with a space ('My Module') and marks it (" +
                    "offered " + (spacedUpdate != null) + ", downloads " + string.Join(",", spacedRow.Downloads.ToArray()) + ", staged " +
                    stagedInMyModule(spacedRow) + ", marked " + string.Join(",", spacedRow.MarkedIds()) + "; " + spacedRow.Pane.StatusText + ")",
                    spacedUpdate != null && stagedInMyModule(spacedRow) == "alpha 2.0.0" && spacedRow.MarkedAre("My Module"));
                var spacedAll = alphaInMyModule(true);
                System.Windows.Controls.Button spacedUpdateAll = ModulesPaneProbe.UpdateAll(spacedAll.Buttons());
                if (spacedUpdateAll != null)
                {
                    ModulesPaneProbe.Press(spacedUpdateAll);
                    PumpUntil(delegate { return !spacedAll.Pane.IsBusy && spacedAll.MarkedIds().Length > 0; }, 20000);
                    PumpUntil(delegate { return !spacedAll.Pane.IsBusy; }, 20000);
                }
                ok &= Check(sb, "alias-folder: Update all stages alpha into a folder named with a space ('My Module') too (" +
                    "button " + (spacedUpdateAll == null ? "absent" : spacedUpdateAll.Content as string) + ", staged " + stagedInMyModule(spacedAll) +
                    ", marked " + string.Join(",", spacedAll.MarkedIds()) + ")",
                    spacedUpdateAll != null && stagedInMyModule(spacedAll) == "alpha 2.0.0" && spacedAll.MarkedAre("My Module", "gamma"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the alias-folder probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: alias-folder scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>A loaded module whose declared id is not the name of the folder its assembly came from (this host's own
        /// build folder): the shape N-audit-1106-257 is about. It declares the shared sign-in so its row grows that line.</summary>
        private sealed class RenamedFolderModule : IModule
        {
            private readonly ModuleInfo _info = new ModuleInfo
            {
                Id = "renamed-module-id",
                Name = "Renamed",
                Version = "1.2.3",
                Permissions = ModulePermissions.ClaudeCodeSignIn,
            };
            public ModuleInfo Info { get { return _info; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>
        /// N-audit-1106-257: a module that LOADED from a folder not named after its Info.Id. The row is the folder, and the
        /// pane looked the live info up by Info.Id, so it read "installed — restart to activate" forever, with no version
        /// and no sign-in row. Through the pane's own lookup (LoadedInfoIn) over a real assembly's location. WITNESS: the
        /// folder and the id differ, so the case is not degenerate. The sign-in grant is read under the module's own id,
        /// the one the store's gate checks, not the folder's.
        /// </summary>
        private static bool ModulesRowOfARenamedFolder(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("renamed-folder");
            try
            {
                var renamed = new RenamedFolderModule();
                string folder = DesktopAICompanion.Wpf.ModulesPaneControl.LoadedFolderOf(renamed);
                ok &= Check(sb, "renamed-folder: WITNESS the module's folder is not named after its id (folder " + (folder ?? "(none)") + ")",
                    !string.IsNullOrEmpty(folder) && !string.Equals(folder, renamed.Info.Id, StringComparison.OrdinalIgnoreCase));
                var probe = new ModulesPaneProbe(root, "renamed");
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(Path.Combine(probe.ModulesRoot, folder));
                probe.LoadedModules = new IModule[] { renamed };
                probe.Granted.Add(renamed.Info.Id);
                probe.Build();
                ok &= Check(sb, "renamed-folder: a module loaded from a folder not named after its id shows its live version on its row (" +
                    probe.CountText("v1.2.3") + " version lines, " + probe.CountText("installed — restart to activate") + " restart lines)",
                    probe.CountText("v1.2.3") == 1 && probe.CountText("installed — restart to activate") == 0);
                ok &= Check(sb, "renamed-folder: its sign-in row reads the grant recorded under the module's own id (" +
                    ModulesPaneProbe.Captions(probe.Buttons()) + ")",
                    probe.CountText("Allowed the shared Claude Code sign-in.") == 1 &&
                    ModulesPaneProbe.Find(probe.Buttons(), DesktopAICompanion.Wpf.ModulesPaneControl.SignInRevokeCaption) != null);
                // ---- lane bl/d ----
                // N-audit-1106-257 (owner decision (b)): the row also SAYS the folder is not named after the id.
                string mismatchNote = DesktopAICompanion.Wpf.ModulesPaneControl.FolderMismatchNote(folder, renamed.Info.Id);
                ok &= Check(sb, "renamed-folder: the row says its folder is not named after its id (" + (mismatchNote ?? "no note") + ", " +
                    (mismatchNote == null ? 0 : probe.CountText(mismatchNote)) + " on the row)",
                    mismatchNote != null && probe.CountText(mismatchNote) == 1 &&
                    DesktopAICompanion.Wpf.ModulesPaneControl.FolderMismatchNote("testmodule", "TestModule") == null);
                ok &= Check(sb, "renamed-folder: the declared id, which names no folder, finds no module",
                    DesktopAICompanion.Wpf.ModulesPaneControl.LoadedInfoIn(new IModule[] { renamed }, renamed.Info.Id) == null);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the renamed-folder probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: renamed-folder scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// The Modules pane's Update all (feature/modules-update-all), pressed for real on panes built over a
        /// scratch install: module folders under a throwaway root, live infos the test picks, a catalog handed
        /// in through ShowCatalog (the on-open fetch's own door), downloads served from memory, and every
        /// question answered and recorded. Nothing reaches the network, the install, the real staging folder
        /// or the real marker. Each case is a fresh pane, so a mutation of one guard fails only its own check.
        /// </summary>
        private static bool ModulesPaneUpdateAll(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("update-all");
            // The pane's awaited continuations post to this thread's dispatcher, which PumpUntil drains.
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                // ---- the button: two offers show it with N, one offer does not ----
                var two = new ModulesPaneProbe(root, "two");
                two.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                two.Offer("beta", "Beta", "1.0.0", "2.0.0");
                two.Build();
                List<System.Windows.Controls.Button> twoButtons = two.Buttons();
                System.Windows.Controls.Button twoAll = ModulesPaneProbe.UpdateAll(twoButtons);
                ok &= Check(sb, "Update all: two offers show one Update all (2) in the footer beside the Check button, and both rows keep their own Update buttons (" +
                    ModulesPaneProbe.Captions(twoButtons) + ")",
                    ModulesPaneProbe.CountUpdateAll(twoButtons) == 1 && twoAll != null && (twoAll.Content as string) == "Update all (2)" &&
                    ModulesPaneProbe.SitsBesideCheck(twoAll) &&
                    ModulesPaneProbe.Find(twoButtons, "Update to v1.1.0") != null && ModulesPaneProbe.Find(twoButtons, "Update to v2.0.0") != null);

                var one = new ModulesPaneProbe(root, "one");
                one.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                one.Offer("beta", "Beta", "1.0.0", "1.0.0");   // current, so no offer
                one.Build();
                List<System.Windows.Controls.Button> oneButtons = one.Buttons();
                ok &= Check(sb, "Update all: WITNESS one offer shows no Update all, and its row keeps its own Update to v1.1.0 (" +
                    ModulesPaneProbe.Captions(ModulesPaneProbe.Visible(oneButtons)) + ")",
                    ModulesPaneProbe.CountUpdateAll(oneButtons) == 0 && ModulesPaneProbe.Find(oneButtons, "Update to v1.1.0") != null);

                // ---- a press, download by held download ----
                var press = new ModulesPaneProbe(root, "press");
                press.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                press.Offer("beta", "Beta", "1.0.0", "2.0.0");
                press.Available("delta", "Delta", "1.0.0");   // not installed, so it renders an Install card
                press.Held["alpha"] = new TaskCompletionSource<byte[]>();
                press.Held["beta"] = new TaskCompletionSource<byte[]>();
                press.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(press.Buttons()));
                List<System.Windows.Controls.Button> during = press.Buttons();
                ok &= Check(sb, "Update all: while it runs, Update all, every row's Update and Uninstall, the Install card and the Check button are disabled (enabled: " +
                    ModulesPaneProbe.Captions(ModulesPaneProbe.Enabled(during, true)) + ")",
                    during.Count == 7 && ModulesPaneProbe.Enabled(during, true).Count == 0 && press.Pane.IsBusy);
                // RaiseEvent reaches a disabled button, so this is the run's own re-entry guard and not the
                // greyed button: a second press must neither start a second run nor touch the progress line.
                string beforeSecondPress = press.Pane.StatusText;
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(press.Buttons()));
                ok &= Check(sb, "Update all: a second press while it runs starts nothing and leaves the progress line alone (" +
                    press.Pane.StatusText + "; " + press.Describe() + ")",
                    press.Downloads.Count == 1 && press.Pane.StatusText == beforeSecondPress);
                press.Held["alpha"].SetResult(ModulesPaneProbe.Payload(press.Catalog.Modules[0]));
                PumpUntil(delegate { return press.Downloads.Count == 2; }, 20000);
                press.Held["beta"].SetResult(ModulesPaneProbe.Payload(press.Catalog.Modules[1]));
                bool pressDone = PumpUntil(delegate { return !press.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "Update all: the progress names each module as it is fetched (" + string.Join(" / ", press.DownloadStatus.ToArray()) + ")",
                    press.DownloadStatus.Count == 2 &&
                    press.DownloadStatus[0] == "Downloading Alpha v1.1.0 (1 of 2)…" &&
                    press.DownloadStatus[1] == "Downloading Beta v2.0.0 (2 of 2)…");
                ok &= Check(sb, "Update all: a press stages both through the row's path, each payload unpacked into its staging folder and both ids marked (" +
                    press.Describe() + ")",
                    pressDone && press.Downloads.Count == 2 &&
                    press.StagedHolds("alpha", "Alpha", "1.1.0") && press.StagedHolds("beta", "Beta", "2.0.0") &&
                    press.MarkedAre("alpha", "beta"));
                ok &= Check(sb, "Update all: ...and asks to restart exactly ONCE, for both together (" + press.Describe() + ")",
                    pressDone && press.RestartQuestions() == 1 &&
                    press.Asked[press.Asked.Count - 1].StartsWith("Restart required | DesktopAICompanion needs to restart to apply these updates.", StringComparison.Ordinal));
                string pressReport = press.Pane.StatusText;
                ok &= Check(sb, "Update all: the result names each module, then says once that a restart applies them (" + pressReport.Replace(Environment.NewLine, " / ") + ")",
                    pressReport == "✓ Alpha v1.1.0 is ready to apply." + Environment.NewLine +
                                   "✓ Beta v2.0.0 is ready to apply." + Environment.NewLine +
                                   "2 of 2 updates are ready to apply. Your settings are kept. Restart when you're ready to apply them.");
                List<System.Windows.Controls.Button> after = ModulesPaneProbe.Visible(press.Buttons());
                ok &= Check(sb, "Update all: WITNESS once the run has finished every button left is enabled again (" +
                    ModulesPaneProbe.Captions(after) + "; disabled: " + ModulesPaneProbe.Captions(ModulesPaneProbe.Enabled(after, false)) + ")",
                    after.Count == 4 && ModulesPaneProbe.Enabled(after, false).Count == 0 && !press.Pane.IsBusy);
                ok &= Check(sb, "Update all: what it staged shows as staged, offered by no Update button and by no Update all (" +
                    ModulesPaneProbe.Captions(after) + ")",
                    press.CountText(ModulesPaneProbe.StagedNote) == 2 && ModulesPaneProbe.CountUpdateAll(after) == 0 &&
                    ModulesPaneProbe.Find(after, "Update to v1.1.0") == null && ModulesPaneProbe.Find(after, "Update to v2.0.0") == null);

                // ---- one download that fails its check ----
                var failing = new ModulesPaneProbe(root, "failing");
                failing.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                failing.Offer("beta", "Beta", "1.0.0", "2.0.0");
                failing.Offer("gamma", "Gamma", "1.0.0", "1.0.1");
                failing.Failing.Add("beta");
                failing.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(failing.Buttons()));
                bool failingDone = PumpUntil(delegate { return !failing.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "Update all: a download that fails its check stages the others, leaves nothing of its own and is named in the result (" +
                    failing.Describe() + ")",
                    failingDone && failing.Downloads.Count == 3 &&
                    failing.StagedHolds("alpha", "Alpha", "1.1.0") && failing.StagedHolds("gamma", "Gamma", "1.0.1") &&
                    !Directory.Exists(Path.Combine(failing.StagingRoot, "beta.staged")) &&
                    failing.Pane.StatusText.Contains("✗ Couldn't update Beta: " + ModulesPaneProbe.FailedCheck));

                // ---- lane bl/d ----
                // N-host-module-update-runtime-01: .NET replaced under the running app. The first module's staging cannot load
                // ZipFile; the run stops there, names the cause and what finishes it, and fetches nothing more. WITNESS: the
                // same failures with the runtime folder still present read as their own loader text, and the run goes on.
                var replaced = new ModulesPaneProbe(root, "runtime-gone");
                replaced.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                replaced.Offer("beta", "Beta", "1.0.0", "2.0.0");
                replaced.Offer("gamma", "Gamma", "1.0.0", "1.0.1");
                replaced.FrameworkMissing.Add("alpha");
                replaced.FrameworkMissing.Add("beta");
                replaced.FrameworkMissing.Add("gamma");
                replaced.RuntimeGone = true;
                replaced.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(replaced.Buttons()));
                bool replacedDone = PumpUntil(delegate { return !replaced.Pane.IsBusy; }, 20000);
                string replacedReport = replaced.Pane.StatusText.Replace(Environment.NewLine, " / ");
                ok &= Check(sb, "Update all: when .NET was replaced under the app, the run stops at the first module and says a restart finishes it (" +
                    replaced.Downloads.Count + " fetched; " + replacedReport + ")",
                    replacedDone && replaced.Downloads.Count == 1 &&
                    replacedReport == "✗ Couldn't update Alpha: " + DesktopAICompanion.Wpf.ModulesPaneControl.RuntimeReplacedText +
                                      " / ✗ Stopped before updating Beta. / ✗ Stopped before updating Gamma. / Nothing was updated.");
                var present = new ModulesPaneProbe(root, "runtime-present");
                present.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                present.Offer("beta", "Beta", "1.0.0", "2.0.0");
                present.FrameworkMissing.Add("alpha");
                present.FrameworkMissing.Add("beta");
                present.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(present.Buttons()));
                bool presentDone = PumpUntil(delegate { return !present.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "Update all: WITNESS with the runtime folder present the same failures read as the loader's own words and the run goes on (" +
                    present.Downloads.Count + " fetched)",
                    presentDone && present.Downloads.Count == 2 && present.Pane.StatusText.Contains("✗ Couldn't update Beta: ") &&
                    !present.Pane.StatusText.Contains(DesktopAICompanion.Wpf.ModulesPaneControl.RuntimeReplacedText));

                // ---- nothing staged, so no restart ----
                var none = new ModulesPaneProbe(root, "none");
                none.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                none.Offer("beta", "Beta", "1.0.0", "2.0.0");
                none.Failing.Add("alpha");
                none.Failing.Add("beta");
                none.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(none.Buttons()));
                bool noneDone = PumpUntil(delegate { return !none.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "Update all: when nothing could be staged no restart is asked for, and the result says nothing was updated (" +
                    none.Describe() + ")",
                    noneDone && none.RestartQuestions() == 0 && !File.Exists(none.Marker) &&
                    none.Pane.StatusText.EndsWith(Environment.NewLine + "Nothing was updated.", StringComparison.Ordinal));

                // ---- an update this host cannot run (MinHostVersion) ----
                var newer = new ModulesPaneProbe(root, "newer");
                newer.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                newer.Offer("beta", "Beta", "1.0.0", "2.0.0");
                newer.Offer("gamma", "Gamma", "1.0.0", "3.0.0", ModulePermissions.None, ModulePermissions.None, "999.0.0");
                newer.Build();
                // The row half (the addendum's fix for both update paths): no Update for a build this host
                // cannot run, and the row says which build and what it needs.
                string gammaRequirement;
                DesktopAICompanion.Plugins.ModuleHostRequirement.IsSatisfied(
                    System.Windows.Forms.Application.ProductVersion, "999.0.0", out gammaRequirement);
                string gammaNeeds = "v3.0.0 needs a newer app: " + gammaRequirement;
                List<System.Windows.Controls.Button> newerButtons = newer.Buttons();
                ok &= Check(sb, "Update: a row whose update needs a newer app offers no Update button and names the build and the host it needs (" +
                    ModulesPaneProbe.Captions(newerButtons) + ")",
                    ModulesPaneProbe.Find(newerButtons, "Update to v3.0.0") == null && newer.CountText(gammaNeeds) == 1 &&
                    ModulesPaneProbe.Find(newerButtons, "Update to v1.1.0") != null);
                System.Windows.Controls.Button newerAll = ModulesPaneProbe.UpdateAll(newerButtons);
                string newerCaption = newerAll != null ? (newerAll.Content as string) : "<no Update all>";
                ModulesPaneProbe.Press(newerAll);
                bool newerDone = PumpUntil(delegate { return !newer.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "Update all: an update that needs a newer app is left out, neither counted nor fetched, and named in the result (" +
                    newerCaption + "; " + newer.Describe() + ")",
                    newerDone && newerCaption == "Update all (2)" &&
                    newer.Downloads.Count == 2 && !newer.Downloads.Contains("gamma") &&
                    newer.Pane.StatusText.Contains("✗ Left Gamma as it is. Needs a newer app: needs host 999.0.0 or newer"));

                // ---- a module whose uninstall waits for the next start ----
                var removing = new ModulesPaneProbe(root, "removing");
                removing.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                removing.Offer("beta", "Beta", "1.0.0", "2.0.0");
                removing.Offer("gamma", "Gamma", "1.0.0", "1.0.1");
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("beta", removing.RemovalMarker);
                removing.Build();
                System.Windows.Controls.Button removingAll = ModulesPaneProbe.UpdateAll(removing.Buttons());
                string removingCaption = removingAll != null ? (removingAll.Content as string) : "<no Update all>";
                ModulesPaneProbe.Press(removingAll);
                bool removingDone = PumpUntil(delegate { return !removing.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "Update all: a module set to be uninstalled is left out, not counted, not fetched, its uninstall kept, and named (" +
                    removingCaption + "; " + removing.Describe() + ")",
                    removingDone && removingCaption == "Update all (2)" &&
                    removing.Downloads.Count == 2 && !removing.Downloads.Contains("beta") &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", removing.RemovalMarker) &&
                    removing.Pane.StatusText.Contains("✗ Left Beta as it is. It is set to be uninstalled at the next start."));

                // ---- an update already staged when the pane opens (a restart declined earlier) ----
                var earlier = new ModulesPaneProbe(root, "earlier");
                earlier.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                earlier.Offer("beta", "Beta", "1.0.0", "2.0.0");
                earlier.Offer("gamma", "Gamma", "1.0.0", "1.0.1");
                earlier.StageBeforeBuild("alpha", "Alpha", "1.1.0");
                earlier.Build();
                List<System.Windows.Controls.Button> earlierButtons = earlier.Buttons();
                System.Windows.Controls.Button earlierAll = ModulesPaneProbe.UpdateAll(earlierButtons);
                ok &= Check(sb, "Update: an update already staged shows as staged on its row, is offered by no Update button, and Update all counts only the rest (" +
                    ModulesPaneProbe.Captions(earlierButtons) + ")",
                    earlier.CountText(ModulesPaneProbe.StagedNote) == 1 &&
                    ModulesPaneProbe.Find(earlierButtons, "Update to v1.1.0") == null &&
                    earlierAll != null && (earlierAll.Content as string) == "Update all (2)");

                // ---- consent, asked the row's way ----
                var consent = new ModulesPaneProbe(root, "consent");
                consent.Offer("alpha", "Alpha", "1.0.0", "1.1.0", ModulePermissions.None, ModulePermissions.Speech);
                consent.Offer("beta", "Beta", "1.0.0", "2.0.0");
                consent.Offer("gamma", "Gamma", "1.0.0", "1.0.1", ModulePermissions.None, ModulePermissions.Storage);
                consent.Answer = delegate (string caption, string text) { return caption == "Update Alpha?"; };
                consent.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(consent.Buttons()));
                bool consentDone = PumpUntil(delegate { return !consent.Pane.IsBusy; }, 20000);
                string alphaQuestion = "Update Alpha? | " + DesktopAICompanion.Plugins.ModulePermissionConsent.PromptText("Alpha", "1.1.0", ModulePermissions.Speech);
                string gammaQuestion = "Update Gamma? | " + DesktopAICompanion.Plugins.ModulePermissionConsent.PromptText("Gamma", "1.0.1", ModulePermissions.Storage);
                ok &= Check(sb, "Update all: consent is asked per module whose update widens its permissions, the row's own question, all before the first download; the declined one is left out and named (" +
                    consent.Describe() + ")",
                    consentDone && consent.ConsentQuestions() == 2 &&
                    consent.Asked[0] == alphaQuestion && consent.Asked[1] == gammaQuestion &&
                    consent.DownloadsWhenAsked[0] == 0 && consent.DownloadsWhenAsked[1] == 0 &&
                    consent.Downloads.Count == 2 && consent.Downloads[0] == "alpha" && consent.Downloads[1] == "beta" &&
                    consent.StagedHolds("alpha", "Alpha", "1.1.0") &&
                    consent.Pane.StatusText.Contains("✗ Left Gamma as it is. It was asking for: Storage."));

                // ---- a row's own download in flight: Update all waits for it ----
                var waits = new ModulesPaneProbe(root, "waits");
                waits.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                waits.Offer("beta", "Beta", "1.0.0", "2.0.0");
                waits.Held["alpha"] = new TaskCompletionSource<byte[]>();
                waits.Build();
                List<System.Windows.Controls.Button> waitsButtons = waits.Buttons();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(waitsButtons, "Update to v1.1.0"));
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(waitsButtons));
                string waited = waits.Pane.StatusText;
                ok &= Check(sb, "Update all: pressed while a row's own update is downloading, it starts nothing and says it waits (" +
                    waited + "; " + waits.Describe() + ")",
                    waits.Downloads.Count == 1 &&
                    waited == "Update all waits for the download or check already running. Press it again when that finishes.");
                waits.Held["alpha"].SetResult(ModulesPaneProbe.Payload(waits.Catalog.Modules[0]));
                PumpUntil(delegate { return !waits.Pane.IsBusy; }, 20000);

                // ---- the row's own Update, beside it: still its one module and its own restart ----
                var row = new ModulesPaneProbe(root, "row");
                row.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                row.Offer("beta", "Beta", "1.0.0", "2.0.0");
                row.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(row.Buttons(), "Update to v1.1.0"));
                bool rowDone = PumpUntil(delegate { return !row.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "Update all: WITNESS the row's own Update still stages its one module, marks it and asks its own restart in the singular (" +
                    row.Describe() + ")",
                    rowDone && row.Downloads.Count == 1 && row.StagedHolds("alpha", "Alpha", "1.1.0") && row.MarkedAre("alpha") &&
                    row.RestartQuestions() == 1 &&
                    row.Pane.StatusText == "Alpha v1.1.0 is ready to apply. Your settings are kept. Restart when you're ready to apply it.");
                List<System.Windows.Controls.Button> rowAfter = ModulesPaneProbe.Visible(row.Buttons());
                ok &= Check(sb, "Update: once the row's own update is staged and the restart declined, the row says staged instead of offering it again (" +
                    ModulesPaneProbe.Captions(rowAfter) + ")",
                    rowDone && row.CountText(ModulesPaneProbe.StagedNote) == 1 &&
                    ModulesPaneProbe.Find(rowAfter, "Update to v1.1.0") == null && ModulesPaneProbe.Find(rowAfter, "Update to v2.0.0") != null);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the Update all probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: Update all scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        private static bool RefusalPanelInstalledVersion(StringBuilder sb, string root)
        {
            var probe = new ModulesPaneProbe(root, "refused-running-version");
            probe.Installed("af-folder", "AgentFlow", "1.4.2");
            probe.AdmittedIds["af-folder"] = "agentflow";
            probe.Loaded["af-folder"].Id = "changed-after-load";
            probe.Installed("agentflow", "Other", "2.0.0");
            probe.AdmittedIds["agentflow"] = "other";
            probe.Loaded["agentflow"].Id = "other";
            probe.Catalog.Rejected.Add(new CatalogRejection
            {
                Kind = CatalogRejection.Module, Index = 0, Id = "agentflow", Name = "AgentFlow", Version = "1.5.0",
                Rule = "description is 1049 characters, the limit is 1024",
            });
            probe.Build();
            return Check(sb, "refusal-version: the panel shows the running version from the folder admitted under the refused catalog id",
                probe.PanelRow("What this means") ==
                    "Published wrong, not your install. AgentFlow keeps running v1.4.2; its update appears once the entry is fixed.");
        }

        /// <summary>
        /// What the Modules pane says about the catalog (feature/catalog-insight, BUG-014), on panes built over the
        /// Update all probe's scratch install: a catalog that came back with a module entry REFUSED names that
        /// entry, its rule and whose fault it is, and offers nothing for it; a fetch that failed says when, why and
        /// what to do, in words that tell a catalog reached and refused from one never reached. The failures go in
        /// through ShowFetchFailure, the door the on-open fetch and the Check button both use, so no socket opens.
        /// </summary>
        private static bool ModulesPaneCatalogInsight(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("catalog-insight");
            // Try again's check-now continues on this thread's dispatcher, which PumpUntil drains.
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                ok &= RefusalPanelInstalledVersion(sb, root);

                // ---- one module entry skipped: the amber panel, the row that says why, the rest still offered ----
                var skipped = new ModulesPaneProbe(root, "skipped");
                skipped.Installed("agentflow", "AgentFlow", "1.4.2");
                skipped.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                skipped.Available("delta", "Delta", "1.0.0");
                skipped.Catalog.Rejected.Add(new CatalogRejection
                {
                    Kind = CatalogRejection.Module, Index = 2, Id = "agentflow", Name = "AgentFlow", Version = "1.5.0",
                    Rule = "description is 1049 characters, the limit is 1024",
                });
                // A refused PACK entry is not this pane's business: the panel must not name it.
                skipped.Catalog.Rejected.Add(new CatalogRejection
                {
                    Kind = CatalogRejection.Pack, Index = 0, Id = "tech", Rule = "has no name",
                });
                skipped.Build();
                List<string> skippedTexts = skipped.PanelTexts();
                string skippedSeen = string.Join(" / ", skippedTexts.ToArray());
                ok &= Check(sb, "catalog: one refused module entry opens the amber panel naming the entry, the rule, when and whose fault (" +
                    skippedSeen + ")",
                    skipped.Pane.ProblemPanel != null && skipped.Pane.ShownProblem != null && skipped.Pane.ShownProblem.Warning &&
                    skippedTexts.Count > 0 && skippedTexts[0] == "1 catalog entry was skipped; everything else works" &&
                    skipped.PanelRow("Entry") == "module “agentflow” (AgentFlow 1.5.0)" &&
                    skipped.PanelRow("Rule") == "description is 1049 characters, the limit is 1024" &&
                    skipped.PanelRow("When").StartsWith("Today at ", StringComparison.Ordinal) &&
                    skipped.PanelRow("When").EndsWith(", when this pane opened.", StringComparison.Ordinal) &&
                    skipped.PanelRow("What this means") ==
                        "Published wrong, not your install. AgentFlow keeps running v1.4.2; its update appears once the entry is fixed.");
                List<System.Windows.Controls.Button> skippedButtons = skipped.Buttons();
                ok &= Check(sb, "catalog: the skipped module's row says why its update is not offered, the other module's update and the install card stay, and no pack is named (" +
                    ModulesPaneProbe.Captions(skippedButtons) + ")",
                    skipped.CountText("v1.5.0 is in the catalog but its entry is invalid, so it is not offered (see above).") == 1 &&
                    ModulesPaneProbe.Find(skippedButtons, "Update to v1.1.0") != null &&
                    ModulesPaneProbe.Find(skippedButtons, "Install") != null &&
                    !skippedSeen.Contains("tech"));
                ok &= Check(sb, "catalog: the panel carries Try again and Copy details, and the status line says when it checked (" +
                    skipped.Pane.StatusText + ")",
                    skipped.PanelButton("Try again") != null && skipped.PanelButton("Copy details") != null &&
                    skipped.Pane.StatusText.StartsWith("Checked today at ", StringComparison.Ordinal));
                ModulesPaneProbe.Press(skipped.PanelButton("Copy details"));
                string copied = skipped.Copied.Count == 1 ? skipped.Copied[0] : skipped.Copied.Count + " copies";
                ok &= Check(sb, "catalog: Copy details copies the panel's own words (" + copied.Replace(Environment.NewLine, " | ") + ")",
                    skipped.Copied.Count == 1 && copied == skipped.Pane.ShownProblem.ForCopy() &&
                    copied.StartsWith("1 catalog entry was skipped; everything else works" + Environment.NewLine, StringComparison.Ordinal) &&
                    copied.Contains(Environment.NewLine + "Entry: module “agentflow” (AgentFlow 1.5.0)" + Environment.NewLine +
                                    "Rule: description is 1049 characters, the limit is 1024"));

                // ---- Try again with the catalog fixed: the panel goes and the row's line with it ----
                var fixedCatalog = new RemoteCatalog();
                foreach (CatalogModule offered in skipped.Catalog.Modules) fixedCatalog.Modules.Add(offered);
                fixedCatalog.Modules.Add(new CatalogModule
                {
                    Id = "agentflow", Name = "AgentFlow", Version = "1.5.0",
                    Url = "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/modules-dist/agentflow.zip",
                    Sha256 = new string('0', 64), Bytes = 1, Permissions = ModulePermissions.None, MinHostVersion = "",
                });
                skipped.Refresh = delegate { return Task.FromResult(fixedCatalog); };
                ModulesPaneProbe.Press(skipped.PanelButton("Try again"));
                bool retried = PumpUntil(delegate { return skipped.Pane.ProblemPanel == null; }, 20000);
                List<System.Windows.Controls.Button> retriedButtons = skipped.Buttons();
                ok &= Check(sb, "catalog: Try again checks again, and a catalog read with nothing refused takes the panel and the row's line away (" +
                    skipped.Refreshes + " check(s); " + ModulesPaneProbe.Captions(retriedButtons) + ")",
                    retried && skipped.Refreshes == 1 && skipped.Pane.ShownProblem == null &&
                    skipped.CountText("v1.5.0 is in the catalog but its entry is invalid, so it is not offered (see above).") == 0 &&
                    ModulesPaneProbe.Find(retriedButtons, "Update to v1.5.0") != null);

                var clean = new ModulesPaneProbe(root, "clean");
                clean.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                clean.Build();
                ok &= Check(sb, "catalog: WITNESS a catalog read with nothing refused shows no panel, and the status line says when it checked (" +
                    clean.Pane.StatusText + ")",
                    clean.Pane.ProblemPanel == null && clean.PanelTexts().Count == 0 &&
                    clean.Pane.StatusText.StartsWith("Checked today at ", StringComparison.Ordinal) &&
                    clean.Pane.StatusText.EndsWith("1 module with an update.", StringComparison.Ordinal));

                // ---- a fetch that failed: the red panel, in its own case's words ----
                var failed = new ModulesPaneProbe(root, "failed");
                failed.Build();
                failed.Pane.ShowFetchFailure(new CatalogRejectedException("catalog.json is not valid JSON (x)"));
                string refusedSeen = string.Join(" / ", failed.PanelTexts().ToArray());
                ok &= Check(sb, "catalog: a catalog reached and refused opens the red panel, says nothing can be installed or updated, why, and whose fault (" +
                    refusedSeen + ")",
                    failed.Pane.ProblemPanel != null && !failed.Pane.ShownProblem.Warning &&
                    failed.PanelTexts()[0] == "The module catalog was refused, so nothing can be installed or updated right now" &&
                    failed.PanelRow("Rule") == "catalog.json is not valid JSON (x)" &&
                    failed.PanelRow("What this means") ==
                        "Published wrong, not your install. Nothing on this PC needs fixing; the next catalog publish clears it." &&
                    failed.Pane.StatusText.EndsWith(". See the panel above.", StringComparison.Ordinal));
                failed.Pane.ShowFetchFailure(new System.Net.Http.HttpRequestException("No such host is known. (raw.githubusercontent.com:443)"));
                string unreachableSeen = string.Join(" / ", failed.PanelTexts().ToArray());
                ok &= Check(sb, "catalog: WITNESS a catalog never reached says that, why, and that it is the connection or GitHub (" +
                    unreachableSeen + ")",
                    failed.Pane.ProblemPanel != null &&
                    failed.PanelTexts()[0] == "Couldn't reach the catalog" &&
                    failed.PanelRow("What failed") == "No such host is known. (raw.githubusercontent.com:443)" &&
                    failed.PanelRow("What this means").StartsWith("Your connection or GitHub, not the catalog and not your install.", StringComparison.Ordinal) &&
                    !unreachableSeen.Contains("Published wrong"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the catalog-insight probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: catalog-insight scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// What a <see cref="PaneAction.ReloadPaneAfter"/> rebuild carries to the view that replaces the one the
        /// action ran in, driven as the window drives it: every reload builds a FRESH PaneView of the same pane.
        /// Two things: each action row's result message, which belongs to that row and no other (Remembrance
        /// 2.0.0 has a "Validate" and a "Refresh local models" in each of two groups), and the user's unsaved
        /// edits, which have to survive a second such action as well as the first.
        /// </summary>
        private static bool ActionRebuildCarries(StringBuilder sb)
        {
            bool ok = true;
            try
            {
                // ---- one label, two groups: each row keeps its own message across the rebuilds ----
                var sameLabels = new OptionsPane
                {
                    Title = "SameLabels",
                    Schema = new[]
                    {
                        new SettingField { Id = "model", Label = "Model", Kind = SettingKind.Text, Group = "Transcription" },
                        new SettingField { Id = "summaryModel", Label = "Summary model", Kind = SettingKind.Text, Group = "Summary" },
                    },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal) { { "model", "small" }, { "summaryModel", "gemma" } };
                    },
                    Save = delegate { return true; },
                    Actions = new[]
                    {
                        new PaneAction { Label = "Validate", Group = "Transcription", ReloadPaneAfter = true,
                            InvokeAsync = delegate { return Task.FromResult("✓ the transcription model answers"); } },
                        new PaneAction { Label = "Validate", Group = "Summary", ReloadPaneAfter = true,
                            InvokeAsync = delegate { return Task.FromResult("✓ the summary model answers"); } },
                    },
                };
                const string transcriptionAnswer = "✓ the transcription model answers";
                const string summaryAnswer = "✓ the summary model answers";
                var sameLabelsHost = new RebuildingHost(sameLabels);
                sameLabelsHost.Press("Validate", 0);   // the Transcription card's
                string afterFirstTranscription = sameLabelsHost.StatusOf("Validate", 0);
                string afterFirstSummary = sameLabelsHost.StatusOf("Validate", 1);
                sameLabelsHost.Press("Validate", 1);   // now the Summary card's
                string afterSecondTranscription = sameLabelsHost.StatusOf("Validate", 0);
                string afterSecondSummary = sameLabelsHost.StatusOf("Validate", 1);
                string sameLabelsSeen = "after the first: " + afterFirstTranscription + " / " + afterFirstSummary +
                    "; after the second: " + afterSecondTranscription + " / " + afterSecondSummary;
                ok &= Check(sb, "reload: WITNESS the row whose action ran shows its message after the rebuild, and keeps it through the next one (" +
                    sameLabelsSeen + ")",
                    sameLabelsHost.Rebuilds == 2 && afterFirstTranscription == transcriptionAnswer &&
                    afterSecondTranscription == transcriptionAnswer && afterSecondSummary == summaryAnswer);
                ok &= Check(sb, "reload: no action row shows the message of a same-label row in another group (" + sameLabelsSeen + ")",
                    sameLabelsHost.Rebuilds == 2 && afterFirstSummary != transcriptionAnswer && afterSecondTranscription != summaryAnswer);

                // ---- two ReloadPaneAfter actions in a row over one unsaved edit ----
                var twoActions = new OptionsPane
                {
                    Title = "TwoActions",
                    Schema = new[]
                    {
                        new SettingField { Id = "device", Label = "Device", Kind = SettingKind.Text },
                        new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text },
                    },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal) { { "device", "System default" }, { "note", "stored" } };
                    },
                    Save = delegate { return true; },
                    Actions = new[]
                    {
                        new PaneAction { Label = "Refresh", ReloadPaneAfter = true, InvokeAsync = delegate { return Task.FromResult("✓ refreshed"); } },
                        new PaneAction { Label = "Validate", ReloadPaneAfter = true, InvokeAsync = delegate { return Task.FromResult("✓ valid"); } },
                    },
                };
                var twoActionsHost = new RebuildingHost(twoActions);
                twoActionsHost.Type(0, "Headphones");   // the device field: an edit nothing has saved
                twoActionsHost.Press("Refresh", 0);
                string afterOne = twoActionsHost.Current.Collect()["device"];
                bool litAfterOne = twoActionsHost.DirtyAfterLastRebuild();
                twoActionsHost.Press("Validate", 0);
                string afterTwo = twoActionsHost.Current.Collect()["device"];
                ok &= Check(sb, "reload: a second ReloadPaneAfter action keeps the edit the first one put back, and Apply stays lit (after one: " +
                    afterOne + (litAfterOne ? ", lit" : ", grey") + "; after two: " + afterTwo + ")",
                    twoActionsHost.Rebuilds == 2 && afterOne == "Headphones" && litAfterOne &&
                    afterTwo == "Headphones" && twoActionsHost.DirtyAfterLastRebuild());

                // ---- a ReloadOnChange cascade on a Load-only pane, then a ReloadPaneAfter action ----
                // The cascade puts the screen back over Load (RA-331), so the baseline has to be Load's own answer
                // from BEFORE that overlay; taken after it, the action finds nothing changed and drops both edits.
                var cascadeThenAction = new OptionsPane
                {
                    Title = "CascadeThenAction",
                    Schema = new[]
                    {
                        new SettingField { Id = "pet", Label = "Pet", Kind = SettingKind.Enum, Options = new[] { "cat", "dog" }, ReloadOnChange = true },
                        new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text },
                    },
                    Load = delegate
                    {
                        return new Dictionary<string, string>(StringComparer.Ordinal) { { "pet", "cat" }, { "note", "stored" } };
                    },
                    Save = delegate { return true; },
                    Actions = new[]
                    {
                        new PaneAction { Label = "Refresh", ReloadPaneAfter = true, InvokeAsync = delegate { return Task.FromResult("✓ refreshed"); } },
                    },
                };
                var cascadeHost = new RebuildingHost(cascadeThenAction);
                cascadeHost.Type(0, "typed");   // the note
                cascadeHost.Choose(0, "dog");   // the cascade: a rebuild through Load, the edits put back over it
                cascadeHost.Press("Refresh", 0);
                Dictionary<string, string> afterCascadeAction = cascadeHost.Current.Collect();
                ok &= Check(sb, "reload: a ReloadPaneAfter action after a ReloadOnChange cascade keeps the cascade's edits, and Apply stays lit (" +
                    afterCascadeAction["pet"] + ", " + afterCascadeAction["note"] + ")",
                    cascadeHost.Rebuilds == 2 && afterCascadeAction["pet"] == "dog" && afterCascadeAction["note"] == "typed" &&
                    cascadeHost.DirtyAfterLastRebuild());
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the ReloadPaneAfter carry probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            return ok;
        }

        /// <summary>
        /// A pane rebuilt the way the window rebuilds one: a reload request builds a fresh PaneView of the same
        /// pane and makes it current. Records each rebuild and each unsaved-edit signal, in order, so a check can
        /// ask whether Apply was lit AFTER the last rebuild (the host greys it at the end of every rebuild).
        /// </summary>
        private sealed class RebuildingHost
        {
            private readonly OptionsPane _pane;
            private readonly List<string> _events = new List<string>();
            internal DesktopAICompanion.Wpf.PaneView Current;
            private System.Windows.DependencyObject _root;
            internal int Rebuilds;

            internal RebuildingHost(OptionsPane pane)
            {
                _pane = pane;
                BuildFresh();
            }

            private void BuildFresh()
            {
                Current = DesktopAICompanion.Wpf.PaneView.ForHost(_pane, RequestReload, delegate { _events.Add("dirty"); });
                _root = Current.Build() as System.Windows.DependencyObject;
            }

            private bool RequestReload()
            {
                Rebuilds++;
                _events.Add("rebuild");
                BuildFresh();
                return true;
            }

            /// <summary>The <paramref name="index"/>th button captioned <paramref name="caption"/>, in card order.</summary>
            private System.Windows.Controls.Button Button(string caption, int index)
            {
                var buttons = new List<System.Windows.Controls.Button>();
                CollectAll(_root, buttons);
                int seen = 0;
                foreach (System.Windows.Controls.Button b in buttons)
                    if ((b.Content as string) == caption && seen++ == index) return b;
                return null;
            }

            internal void Press(string caption, int index)
            {
                System.Windows.Controls.Button b = Button(caption, index);
                if (b != null)
                    b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }

            internal string StatusOf(string caption, int index)
            {
                System.Windows.Controls.TextBlock status = WpfOptionsSelfTest.StatusOf(Button(caption, index));
                return status != null ? (status.Text ?? "") : "<no row>";
            }

            /// <summary>Type into the <paramref name="index"/>th text box of the current view.</summary>
            internal void Type(int index, string text)
            {
                var boxes = new List<System.Windows.Controls.TextBox>();
                CollectAll(_root, boxes);
                if (index < boxes.Count) boxes[index].Text = text;
            }

            /// <summary>Pick <paramref name="item"/> in the <paramref name="index"/>th dropdown of the current view.</summary>
            internal void Choose(int index, string item)
            {
                var combos = new List<System.Windows.Controls.ComboBox>();
                CollectAll(_root, combos);
                if (index < combos.Count) combos[index].SelectedItem = item;
            }

            internal bool DirtyAfterLastRebuild()
            {
                int lastRebuild = _events.LastIndexOf("rebuild");
                return lastRebuild >= 0 && _events.LastIndexOf("dirty") > lastRebuild;
            }
        }

        // ================= lane feature/settings-primitives: the host 1.4.0 settings primitives =================

        /// <summary>
        /// The settings primitives the approved layout mockups use (host 1.4.0), each asserted where its defect
        /// would show: for P0 that is the PIXELS, because the check that stood here asserted IsEnabled only, and a
        /// greyed dropdown with IsEnabled false still looked live in the dark theme.
        /// </summary>
        private static bool SettingsPrimitives(StringBuilder sb)
        {
            bool ok = true;
            try
            {
                ok &= VisibleGreying(sb);
                ok &= FullWidthLinesUp(sb);
                ok &= CardEnabledWhenGreysTheCard(sb);
                ok &= CollapsibleCards(sb);
                ok &= PathFields(sb);
                ok &= ListCountsAndMasterToggle(sb);
                ok &= HostA11y(sb);
                ok &= ColouredEmptyHint(sb);
                ok &= InertDefault(sb);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the settings-primitives probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            return ok;
        }

        /// <summary>The field kinds P0 must grey visibly, one row each. A new kind joins this list.</summary>
        private static readonly SettingKind[] GreyedKinds =
        {
            SettingKind.Bool, SettingKind.Int, SettingKind.Text, SettingKind.Enum, SettingKind.Secret,
            SettingKind.Info, SettingKind.Radio, SettingKind.Header, SettingKind.FilePath, SettingKind.FolderPath,
        };

        /// <summary>
        /// One row of every kind, each live only while "gate" is "on". Built twice by the caller, once with the
        /// gate met and once not, so the two renders differ in that one respect and can be compared pixel for
        /// pixel. Every value is one that draws something (a ticked box, text, a chosen radio).
        /// </summary>
        private static OptionsPane GreyingPane(string gate)
        {
            var schema = new List<SettingField>
            {
                new SettingField { Id = "gate", Label = "Gate", Kind = SettingKind.Enum, Options = new[] { "on", "off" }, Group = "Gate" },
            };
            foreach (SettingKind kind in GreyedKinds)
                schema.Add(new SettingField
                {
                    Id = "k" + kind, Label = kind + " row", Kind = kind, Group = "Kinds", EnabledWhen = "gate=on",
                    Options = kind == SettingKind.Enum || kind == SettingKind.Radio ? new[] { "alpha", "beta" } : null,
                });
            return new OptionsPane
            {
                Title = "Greying",
                Schema = schema,
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "gate", gate }, { "kBool", "true" }, { "kInt", "42" }, { "kText", "C:\\Users\\owner\\file.txt" },
                        { "kEnum", "beta" }, { "kInfo", "✓ Validated 14:02" }, { "kRadio", "beta" },
                        { "kHeader", "A paragraph under the heading." },
                        { "kFilePath", "C:\\Users\\owner\\whisper-cli\\whisper-cli.exe" },
                        { "kFolderPath", "C:\\Users\\owner\\Documents\\Remembrance" },
                    };
                },
                Save = delegate { return true; },
            };
        }

        /// <summary>
        /// P0. A row greyed by EnabledWhen must LOOK greyed, in each theme and for every control kind, and a
        /// disabled button must not be drawn as the stock pale box on the dark card.
        /// </summary>
        private static bool VisibleGreying(StringBuilder sb)
        {
            bool ok = true;
            foreach (bool dark in new[] { true, false })
            {
                string theme = dark ? "dark" : "light";
                var liveView = new DesktopAICompanion.Wpf.PaneView(GreyingPane("on"));
                var greyView = new DesktopAICompanion.Wpf.PaneView(GreyingPane("off"));
                var liveRender = new PaneRender(liveView.Build(), dark);
                var greyRender = new PaneRender(greyView.Build(), dark);
                liveRender.Save("dp-p0-" + theme + "-live.png");
                greyRender.Save("dp-p0-" + theme + "-greyed.png");

                var ratios = new StringBuilder();
                var inks = new StringBuilder();
                bool allDimmer = true, allInked = true;
                foreach (SettingKind kind in GreyedKinds)
                {
                    System.Windows.FrameworkElement liveRow = liveView.RowFor("k" + kind);
                    System.Windows.FrameworkElement greyRow = greyView.RowFor("k" + kind);
                    double liveRowInk = liveRender.Ink(liveRow), greyRowInk = greyRender.Ink(greyRow);
                    double liveEdInk = liveRender.Ink(EditorOf(liveRow)), greyEdInk = greyRender.Ink(EditorOf(greyRow));
                    double rowRatio = liveRowInk > 0 ? greyRowInk / liveRowInk : 1;
                    double edRatio = liveEdInk > 0 ? greyEdInk / liveEdInk : 1;
                    // 0.8: the dim the light theme asks for is 0.6 and the dark one 0.45, and an undimmed row
                    // measures 1.0 (the row is drawn identically, label and all), so the line falls between.
                    if (rowRatio > 0.8 || edRatio > 0.8) allDimmer = false;
                    if (liveRowInk < 0.3 || liveEdInk < 0.05) allInked = false;
                    ratios.Append(kind).Append(' ').Append(rowRatio.ToString("0.00")).Append('/').Append(edRatio.ToString("0.00")).Append(", ");
                    inks.Append(kind).Append(' ').Append(liveRowInk.ToString("0.00")).Append('/').Append(liveEdInk.ToString("0.00")).Append(", ");
                }
                ok &= PixelCheck(sb, "P0: in the " + theme + " theme a greyed row of every control kind renders dimmer than its live twin, label and editor (greyed/live ink, row/editor: " +
                    ratios.ToString().TrimEnd(',', ' ') + ")", allDimmer, liveRender, greyRender);
                ok &= PixelCheck(sb, "P0: WITNESS in the " + theme + " theme every live row draws ink to compare against (row/editor: " +
                    inks.ToString().TrimEnd(',', ' ') + ")", allInked, liveRender);
            }

            // A DISABLED BUTTON on the dark card. Every action button is disabled while it runs, so one whose
            // task never finishes is held in that state; its neighbour is the enabled twin.
            var hold = new TaskCompletionSource<string>();
            var buttonPane = new OptionsPane
            {
                Title = "Buttons",
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                Actions = new[]
                {
                    new PaneAction { Label = "Held running", InvokeAsync = delegate { return hold.Task; } },
                    new PaneAction { Label = "Idle", InvokeAsync = delegate { return Task.FromResult("✓ idle"); } },
                },
            };
            var buttonRoot = new DesktopAICompanion.Wpf.PaneView(buttonPane).Build();
            var paneButtons = new List<System.Windows.Controls.Button>();
            CollectAll(buttonRoot, paneButtons);
            if (paneButtons.Count == 2)
            {
                paneButtons[0].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var buttonRender = new PaneRender(buttonRoot, true);
                buttonRender.Save("dp-p0-dark-buttons.png");
                double heldMedian = buttonRender.Median(paneButtons[0]), idleMedian = buttonRender.Median(paneButtons[1]);
                // The caption against the button's OWN fill, not against the page: on the stock pale box the
                // brightest pixel is the box, and a page-relative reading measured that instead of the text.
                double heldCaption = buttonRender.Contrast(paneButtons[0]), idleCaption = buttonRender.Contrast(paneButtons[1]);
                ok &= Check(sb, "P0: WITNESS the held button is disabled while its action runs", !paneButtons[0].IsEnabled);
                ok &= PixelCheck(sb, "P0: a disabled button keeps the dark surface instead of the stock pale box (median luminance " +
                    heldMedian.ToString("0.00") + ")", heldMedian <= 0.3, buttonRender);
                ok &= PixelCheck(sb, "P0: a disabled button's caption is dimmer against its surface than an enabled one's (contrast " +
                    heldCaption.ToString("0.00") + " against " + idleCaption.ToString("0.00") + ")", heldCaption <= 0.7 * idleCaption, buttonRender);
                ok &= PixelCheck(sb, "P0: WITNESS an enabled button renders dark with a bright caption (median " +
                    idleMedian.ToString("0.00") + ", caption contrast " + idleCaption.ToString("0.00") + ")",
                    idleMedian <= 0.3 && idleCaption >= 0.5, buttonRender);
            }
            else ok &= Check(sb, "P0: the button probe rendered both of its buttons", false);
            hold.TrySetResult("✓ released");
            return ok;
        }

        /// <summary>
        /// The FullWidth overhang (OptionsWindow.cs MasonryPanel). Three ordinary cards and a full-width one,
        /// drawn at the default window's pane width (two columns) and at a three-column width: the full-width
        /// card's left edge must be the first column card's, and its right edge the rightmost column card's.
        /// Before host 1.4.0 it ran to the panel's edge instead, about 60 DIPs past the grid in the default window.
        /// </summary>
        private static bool FullWidthLinesUp(StringBuilder sb)
        {
            var pane = new OptionsPane
            {
                Title = "Wide",
                Schema = new[]
                {
                    new SettingField { Id = "a", Label = "A", Kind = SettingKind.Text, Group = "A" },
                    new SettingField { Id = "b", Label = "B", Kind = SettingKind.Text, Group = "B" },
                    new SettingField { Id = "c", Label = "C", Kind = SettingKind.Text, Group = "C" },
                    new SettingField { Id = "w", Label = "W", Kind = SettingKind.Text, Group = "W", FullWidth = true },
                    new SettingField { Id = "wh", Label = "Wrapped", Kind = SettingKind.Header, Group = "W" },
                },
                Load = delegate
                {
                    // Long enough to wrap at either width. A wrapping paragraph wants all the width it is measured
                    // with, so the card's desired width IS that width: a card measured at the panel's width and
                    // arranged at the columns' keeps the wider one and overhangs, which the check below sees. With
                    // short content only the arrange would be covered, and the measure could regress unseen.
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "wh", "A paragraph long enough to wrap inside a full-width card at every window width this " +
                                "check draws, so the card asks for the whole width it was measured at." },
                    };
                },
            };
            var overhangs = new List<string>();
            bool linedUp = true;
            foreach (double width in new[] { PaneRender.DefaultPaneWidth, 1194.0 })
            {
                var root = new DesktopAICompanion.Wpf.PaneView(pane).Build();
                var render = new PaneRender(root, true, width);
                var masonry = new List<DesktopAICompanion.Wpf.MasonryPanel>();
                CollectAll(root, masonry);
                System.Windows.FrameworkElement wide = null;
                double left = double.MaxValue, right = 0;
                if (masonry.Count == 1)
                    foreach (System.Windows.UIElement child in masonry[0].Children)
                    {
                        var card = child as System.Windows.Controls.Border;
                        if (card == null) continue;
                        System.Windows.Rect r = render.BoundsOf(card);
                        if (DesktopAICompanion.Wpf.MasonryPanel.GetSpanAllColumns(card)) { wide = card; continue; }
                        left = Math.Min(left, r.Left);
                        right = Math.Max(right, r.Right);
                    }
                if (wide == null) { linedUp = false; overhangs.Add(width + ": no full-width card"); continue; }
                System.Windows.Rect w = render.BoundsOf(wide);
                double leftGap = w.Left - left, overhang = w.Right - right;
                if (Math.Abs(leftGap) > 0.5 || Math.Abs(overhang) > 0.5) linedUp = false;
                overhangs.Add(width + " DIPs: left " + leftGap.ToString("0.0") + ", right " + overhang.ToString("0.0"));
            }
            return Check(sb, "FullWidth: a full-width card lines up with the column grid at two and three columns, not past the last column (offsets " +
                string.Join("; ", overhangs.ToArray()) + ")", linedUp);
        }

        /// <summary>
        /// One card gated by <see cref="SettingField.CardEnabledWhen"/> on a radio, its twin with the gate set on
        /// its SECOND field (which must change nothing), a Bool-gated card for the on/off wording, and an
        /// ungated card for the inert default. <paramref name="runsOn"/> is what the radio loads as.
        /// </summary>
        private static OptionsPane CardGatePane(string runsOn, int[] invoked)
        {
            return new OptionsPane
            {
                Title = "CardGate",
                Schema = new[]
                {
                    new SettingField { Id = "runsOn", Label = "Brain runs on", Kind = SettingKind.Radio, Options = new[] { "Local model", "Claude Code CLI" }, Group = "Engine" },
                    new SettingField { Id = "model", Label = "Model", Kind = SettingKind.Text, Group = "Local model", CardEnabledWhen = "runsOn=Local model" },
                    new SettingField { Id = "plain", Label = "Plain", Kind = SettingKind.Text, Group = "Local model" },
                    // Its own EnabledWhen is unmet in BOTH states, so inside a greyed card it is greyed twice.
                    new SettingField { Id = "twice", Label = "Twice", Kind = SettingKind.Text, Group = "Local model", EnabledWhen = "runsOn=nowhere" },
                    new SettingField { Id = "later1", Label = "Later one", Kind = SettingKind.Text, Group = "Later" },
                    new SettingField { Id = "later2", Label = "Later two", Kind = SettingKind.Text, Group = "Later", CardEnabledWhen = "runsOn=Local model" },
                    new SettingField { Id = "Enable", Label = "Enable", Kind = SettingKind.Bool, Group = "Switch" },
                    new SettingField { Id = "gated", Label = "Gated", Kind = SettingKind.Text, Group = "Switched", CardEnabledWhen = "Enable=true" },
                    new SettingField { Id = "free", Label = "Free", Kind = SettingKind.Text, Group = "Ungated" },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "runsOn", runsOn }, { "model", "gemma4:12b" }, { "plain", "kept" }, { "twice", "kept twice" },
                        { "later1", "a" }, { "later2", "b" }, { "Enable", "false" }, { "gated", "g" }, { "free", "f" },
                    };
                },
                Save = delegate { return true; },
                Actions = new[]
                {
                    new PaneAction { Label = "Refresh local models", Group = "Local model",
                        InvokeAsync = delegate { invoked[0]++; return Task.FromResult("✓ refreshed"); } },
                    new PaneAction { Label = "Free action", Group = "Ungated", InvokeAsync = delegate { return Task.FromResult("✓ free"); } },
                },
            };
        }

        /// <summary>
        /// P2, <see cref="SettingField.CardEnabledWhen"/>: read from the first field only; while unmet every row
        /// and every button in the card is disabled, the buttons refuse, the card looks greyed (and a row greyed
        /// twice is dimmed once), the reason line names the field by label and its value, the values are still
        /// collected, and it lifts live. An ungated card keeps the flat tree it always had.
        /// </summary>
        private static bool CardEnabledWhenGreysTheCard(StringBuilder sb)
        {
            bool ok = true;
            var invoked = new int[1];
            var view = new DesktopAICompanion.Wpf.PaneView(CardGatePane("Claude Code CLI", invoked));
            var root = view.Build();

            // Read from the FIRST field only: "Later" sets it on its second, which must grey nothing.
            ok &= Check(sb, "P2: CardEnabledWhen on a field that is not the group's first is ignored (no reason line, rows live)",
                view.CardReasonFor("Later") == null && view.RowFor("later1").IsEnabled && view.RowFor("later2").IsEnabled);

            var buttons = new List<System.Windows.Controls.Button>();
            CollectAll(root, buttons);
            System.Windows.Controls.Button refresh = buttons.Find(delegate(System.Windows.Controls.Button b) { return (b.Content as string) == "Refresh local models"; });
            ok &= Check(sb, "P2: every row and every button in a greyed card is disabled",
                refresh != null && !refresh.IsEnabled && !view.RowFor("model").IsEnabled && !view.RowFor("plain").IsEnabled &&
                !view.RowFor("twice").IsEnabled);
            if (refresh != null)
            {
                refresh.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                ok &= Check(sb, "P2: a button in a greyed card refuses a raised click, so its action never runs (ran " + invoked[0] + ")",
                    invoked[0] == 0 && StatusOf(refresh) != null && StatusOf(refresh).Text == "");
            }
            System.Windows.Controls.TextBlock reason = view.CardReasonFor("Local model");
            string reasonText = reason != null ? reason.Text : "<no reason line>";
            ok &= Check(sb, "P2: a greyed card says why under its title, naming the field by its label and its value (" + reasonText + ")",
                reason != null && reason.Visibility == System.Windows.Visibility.Visible &&
                reasonText == "Not used while “Brain runs on” is Claude Code CLI.");
            System.Windows.Controls.TextBlock switched = view.CardReasonFor("Switched");
            ok &= Check(sb, "P2: a card gated on a Bool reads on/off rather than true/false (" + (switched != null ? switched.Text : "<none>") + ")",
                switched != null && switched.Text == "Not used while “Enable” is off.");
            ok &= Check(sb, "P2: the reason sentence for an empty value says it is not set (" +
                DesktopAICompanion.Wpf.PaneView.CardGateReasonText("Storage", "") + ")",
                DesktopAICompanion.Wpf.PaneView.CardGateReasonText("Storage", "") == "Not used while “Storage” is not set.");
            Dictionary<string, string> collected = view.Collect();
            ok &= Check(sb, "P2: every value in a greyed card is still collected unchanged",
                collected.ContainsKey("model") && collected["model"] == "gemma4:12b" && collected["plain"] == "kept" &&
                collected["twice"] == "kept twice");

            // THE LOOK, against the same pane with the gate met, under the dark theme.
            var liveInvoked = new int[1];
            var liveView = new DesktopAICompanion.Wpf.PaneView(CardGatePane("Local model", liveInvoked));
            var liveRoot = liveView.Build();
            var greyRender = new PaneRender(root, true);
            var liveRender = new PaneRender(liveRoot, true);
            greyRender.Save("dp-p2-greyed-card.png");
            liveRender.Save("dp-p2-live-card.png");
            double greyPlain = greyRender.Ink(view.RowFor("plain")), livePlain = liveRender.Ink(liveView.RowFor("plain"));
            ok &= PixelCheck(sb, "P2: a greyed card's rows render dimmer than in the live card (ink " + greyPlain.ToString("0.00") +
                " against " + livePlain.ToString("0.00") + ")", livePlain >= 0.3 && greyPlain <= 0.8 * livePlain, greyRender, liveRender);
            double greyButton = greyRender.Median(refresh);
            ok &= PixelCheck(sb, "P2: a greyed card's button keeps the dark surface (median luminance " + greyButton.ToString("0.00") + ")",
                greyButton >= 0 && greyButton <= 0.3, greyRender);
            // A row greyed by its own EnabledWhen AND by its card is dimmed once: it renders like its sibling.
            double greyTwice = greyRender.Ink(view.RowFor("twice"));
            ok &= PixelCheck(sb, "P2: a row greyed by its own EnabledWhen inside a greyed card is dimmed once, like its siblings (ink " +
                greyTwice.ToString("0.00") + " against " + greyPlain.ToString("0.00") + ")",
                greyPlain > 0 && greyTwice >= 0.8 * greyPlain, greyRender);

            // LIVE: the radio moves to Local model on the greyed view, and the card lifts.
            var radios = new List<System.Windows.Controls.RadioButton>();
            CollectAll(root, radios);
            System.Windows.Controls.RadioButton local = radios.Find(delegate(System.Windows.Controls.RadioButton r) { return (r.Tag as string) == "Local model"; });
            if (local != null && refresh != null)
            {
                local.IsChecked = true;
                ok &= Check(sb, "P2: WITNESS the card lifts live when the field it waits on changes (rows live, reason hidden)",
                    view.RowFor("model").IsEnabled && refresh.IsEnabled && reason != null &&
                    reason.Visibility == System.Windows.Visibility.Collapsed && !view.RowFor("twice").IsEnabled);
                // Counted from here, so a refusal that leaked above shows there and not here as well.
                int ranBefore = invoked[0];
                refresh.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                ok &= Check(sb, "P2: WITNESS a button in a live card runs its action (ran " + (invoked[0] - ranBefore) + " time(s))",
                    invoked[0] == ranBefore + 1);
            }
            else ok &= Check(sb, "P2: the gate probe rendered its radio and its button", false);

            // INERT: a card that names no card-level primitive keeps the flat tree: title, then the row itself.
            System.Windows.FrameworkElement freeRow = view.RowFor("free");
            var freePanel = freeRow != null ? freeRow.Parent as System.Windows.Controls.Panel : null;
            ok &= Check(sb, "P2: WITNESS an ungated card keeps the flat tree it always had (title, rows, separator, actions in one panel)",
                freePanel != null && freePanel.Parent is System.Windows.Controls.Border && freePanel.Children.Count == 4 &&
                (freePanel.Children[0] as System.Windows.Controls.TextBlock) != null &&
                ((System.Windows.Controls.TextBlock)freePanel.Children[0]).Text == "Ungated" &&
                ReferenceEquals(freePanel.Children[1], freeRow) && freePanel.Children[2] is System.Windows.Controls.Separator &&
                view.CardReasonFor("Ungated") == null);
            return ok;
        }

        private const string WhisperCard = "Set up and check Whisper";

        /// <summary>The R2 shape: a settings card with a ReloadOnChange dropdown and an Info row (so Apply
        /// refreshes the pane), a closed setup card of one setting and four buttons (one a ReloadPaneAfter), a
        /// closed card of a Header and two buttons, an open one, one with Collapsible on its SECOND field, and a
        /// closed card that is also greyed by CardEnabledWhen.</summary>
        private static OptionsPane CollapsiblePane()
        {
            Func<string, PaneAction> act = delegate(string label)
            {
                return new PaneAction { Label = label, Group = WhisperCard, InvokeAsync = delegate { return Task.FromResult("✓ " + label); } };
            };
            return new OptionsPane
            {
                Title = "Collapsible",
                Schema = new[]
                {
                    new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text, Group = "Settings" },
                    new SettingField { Id = "pet", Label = "Pet", Kind = SettingKind.Enum, Options = new[] { "cat", "dog" }, Group = "Settings", ReloadOnChange = true },
                    new SettingField { Id = "status", Label = "Status", Kind = SettingKind.Info, Group = "Settings" },
                    new SettingField { Id = "dl", Label = "Model to download", Kind = SettingKind.Enum, Options = new[] { "base.en", "small" }, Group = WhisperCard, Collapsible = true, StartCollapsed = true },
                    new SettingField { Id = "tryHead", Label = "Runs on a file you already have", Kind = SettingKind.Header, Group = "Try it on a file", Collapsible = true, StartCollapsed = true },
                    new SettingField { Id = "od", Label = "Open", Kind = SettingKind.Text, Group = "Open by default", Collapsible = true },
                    new SettingField { Id = "l1", Label = "Later one", Kind = SettingKind.Text, Group = "Later" },
                    new SettingField { Id = "l2", Label = "Later two", Kind = SettingKind.Text, Group = "Later", Collapsible = true, StartCollapsed = true },
                    new SettingField { Id = "oll", Label = "Model to download", Kind = SettingKind.Enum, Options = new[] { "gemma4:12b" }, Group = "Set up and check Ollama", Collapsible = true, StartCollapsed = true, CardEnabledWhen = "pet=dog" },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "note", "stored" }, { "pet", "cat" }, { "status", "Idle." }, { "dl", "small" },
                        { "tryHead", "Transcribe uses Whisper above." }, { "od", "o" }, { "l1", "a" }, { "l2", "b" }, { "oll", "gemma4:12b" },
                    };
                },
                Save = delegate { return true; },
                Actions = new[]
                {
                    act("Set up Whisper for me…"),
                    new PaneAction { Label = "Refresh local models", Group = WhisperCard, ReloadPaneAfter = true,
                        InvokeAsync = delegate { return Task.FromResult("✓ found ggml-small.en.bin"); } },
                    act("Validate"), act("Open the download pages…"),
                    new PaneAction { Label = "Transcribe a WAV file…", Group = "Try it on a file", InvokeAsync = delegate { return Task.FromResult(""); } },
                    new PaneAction { Label = "Summarize a transcript…", Group = "Try it on a file", InvokeAsync = delegate { return Task.FromResult(""); } },
                },
            };
        }

        /// <summary>Every TextBlock text in an expander's header, in order: title, count, reason.</summary>
        private static List<string> HeaderTexts(System.Windows.Controls.Expander e)
        {
            var blocks = new List<System.Windows.Controls.TextBlock>();
            CollectAll(e == null ? null : e.Header as System.Windows.DependencyObject, blocks);
            var texts = new List<string>();
            foreach (System.Windows.Controls.TextBlock tb in blocks) texts.Add(tb.Text ?? "");
            return texts;
        }

        /// <summary>
        /// P3, <see cref="SettingField.Collapsible"/> and <see cref="SettingField.StartCollapsed"/>: read from the
        /// first field only; the start state; the count; a closed card's fields still collected; a closed greyed
        /// card still saying why; and the state a card is showing kept across all three rebuilds of an open pane,
        /// while a fresh open goes back to StartCollapsed and a declined rebuild leaves nothing stashed.
        /// </summary>
        private static bool CollapsibleCards(StringBuilder sb)
        {
            bool ok = true;
            var view = new DesktopAICompanion.Wpf.PaneView(CollapsiblePane());
            var viewRoot = view.Build();
            new PaneRender(viewRoot, true).Save("dp-p3-collapsible.png");
            System.Windows.Controls.Expander whisper = view.CardExpanderFor(WhisperCard);
            System.Windows.Controls.Expander open = view.CardExpanderFor("Open by default");
            ok &= Check(sb, "P3: Collapsible on a group's first field makes the card an expander, StartCollapsed starting it closed",
                whisper != null && !whisper.IsExpanded && open != null && open.IsExpanded);
            ok &= Check(sb, "P3: Collapsible on a field that is not the group's first is ignored",
                view.CardExpanderFor("Later") == null && view.RowFor("l2") != null);
            List<string> whisperHeader = HeaderTexts(whisper);
            List<string> tryHeader = HeaderTexts(view.CardExpanderFor("Try it on a file"));
            ok &= Check(sb, "P3: a collapsible card's title counts what it holds, Header and Info rows not counted as settings (" +
                string.Join(" / ", whisperHeader.ToArray()) + "; " + string.Join(" / ", tryHeader.ToArray()) + ")",
                whisperHeader.Count == 2 && whisperHeader[0] == WhisperCard && whisperHeader[1] == "1 setting, 4 buttons" &&
                tryHeader.Count == 2 && tryHeader[1] == "2 buttons");
            ok &= Check(sb, "P3: a closed card's fields are still collected",
                view.Collect().ContainsKey("dl") && view.Collect()["dl"] == "small");
            List<string> ollamaHeader = HeaderTexts(view.CardExpanderFor("Set up and check Ollama"));
            ok &= Check(sb, "P3: a closed card that is also greyed still says why, in its title row (" + string.Join(" / ", ollamaHeader.ToArray()) + ")",
                view.CardExpanderFor("Set up and check Ollama") != null && !view.CardExpanderFor("Set up and check Ollama").IsExpanded &&
                ollamaHeader.Count == 3 && ollamaHeader[2] == "Not used while “Pet” is cat.");

            // ACROSS A ReloadPaneAfter REBUILD: open the closed card, press its Refresh, and it is still open.
            var actionHost = new RebuildingHost(CollapsiblePane());
            actionHost.Current.CardExpanderFor(WhisperCard).IsExpanded = true;
            actionHost.Press("Refresh local models", 0);
            System.Windows.Controls.Expander afterAction = actionHost.Current.CardExpanderFor(WhisperCard);
            ok &= Check(sb, "P3: an opened card stays open across a ReloadPaneAfter rebuild of its pane",
                actionHost.Rebuilds == 1 && afterAction != null && afterAction.IsExpanded && actionHost.StatusOf("Refresh local models", 0) == "✓ found ggml-small.en.bin");
            // ACROSS A ReloadOnChange REBUILD: the same, through the dropdown that rebuilds the pane.
            var changeHost = new RebuildingHost(CollapsiblePane());
            changeHost.Current.CardExpanderFor(WhisperCard).IsExpanded = true;
            changeHost.Choose(0, "dog");
            System.Windows.Controls.Expander afterChange = changeHost.Current.CardExpanderFor(WhisperCard);
            ok &= Check(sb, "P3: an opened card stays open across a ReloadOnChange rebuild of its pane",
                changeHost.Rebuilds == 1 && afterChange != null && afterChange.IsExpanded);
            ok &= Check(sb, "P3: WITNESS a fresh open of the pane starts the card as its StartCollapsed says, whatever an earlier view showed",
                !DesktopAICompanion.Wpf.PaneView.ViewStateIsStashed &&
                NewBuild(CollapsiblePane()).CardExpanderFor(WhisperCard) != null && !NewBuild(CollapsiblePane()).CardExpanderFor(WhisperCard).IsExpanded);

            // DECLINED: the window refuses the rebuild (the view was left behind); nothing may stay stashed.
            var declinedEdit = DesktopAICompanion.Wpf.PaneView.ForHost(CollapsiblePane(), delegate { return false; }, null);
            var declinedEditRoot = declinedEdit.Build();
            declinedEdit.CardExpanderFor(WhisperCard).IsExpanded = true;
            var declinedCombos = new List<System.Windows.Controls.ComboBox>();
            CollectAll(declinedEditRoot, declinedCombos);
            if (declinedCombos.Count > 0) declinedCombos[0].SelectedItem = "dog";
            ok &= Check(sb, "P3: a ReloadOnChange rebuild the window declines leaves no card state stashed",
                declinedCombos.Count > 0 && !DesktopAICompanion.Wpf.PaneView.ViewStateIsStashed);
            var declinedAction = DesktopAICompanion.Wpf.PaneView.ForHost(CollapsiblePane(), delegate { return false; }, null);
            var declinedActionRoot = declinedAction.Build();
            declinedAction.CardExpanderFor(WhisperCard).IsExpanded = true;
            var declinedButtons = new List<System.Windows.Controls.Button>();
            CollectAll(declinedActionRoot, declinedButtons);
            System.Windows.Controls.Button declinedRefresh = declinedButtons.Find(delegate(System.Windows.Controls.Button b) { return (b.Content as string) == "Refresh local models"; });
            if (declinedRefresh != null)
                declinedRefresh.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            ok &= Check(sb, "P3: a ReloadPaneAfter rebuild the window declines leaves no card state stashed",
                declinedRefresh != null && !DesktopAICompanion.Wpf.PaneView.ViewStateIsStashed);

            // ACROSS THE REFRESH AFTER APPLY, through the real window: its Info row makes Apply rebuild the pane.
            var window = new DesktopAICompanion.Wpf.OptionsWindow(new List<DesktopAICompanion.Wpf.ShellPane>
            {
                new DesktopAICompanion.Wpf.SchemaShellPane(CollapsiblePane()),
            });
            var shown = new List<System.Windows.Controls.Expander>();
            CollectAll(window.CurrentContent as System.Windows.DependencyObject, shown);
            System.Windows.Controls.Expander shownWhisper = shown.Find(delegate(System.Windows.Controls.Expander e)
            {
                List<string> t = HeaderTexts(e);
                return t.Count > 0 && t[0] == WhisperCard;
            });
            var windowButtons = new List<System.Windows.Controls.Button>();
            CollectAll(window, windowButtons);
            System.Windows.Controls.Button apply = windowButtons.Find(delegate(System.Windows.Controls.Button b) { return (b.Content as string) == "_Apply"; });
            object before = window.CurrentContent;
            if (shownWhisper != null && apply != null)
            {
                shownWhisper.IsExpanded = true;
                apply.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var after = new List<System.Windows.Controls.Expander>();
                CollectAll(window.CurrentContent as System.Windows.DependencyObject, after);
                System.Windows.Controls.Expander afterApply = after.Find(delegate(System.Windows.Controls.Expander e)
                {
                    List<string> t = HeaderTexts(e);
                    return t.Count > 0 && t[0] == WhisperCard;
                });
                ok &= Check(sb, "P3: an opened card stays open across the refresh after Apply",
                    !ReferenceEquals(before, window.CurrentContent) && afterApply != null && afterApply.IsExpanded);
            }
            else ok &= Check(sb, "P3: the window probe found its card and its Apply button", false);
            ok &= Check(sb, "P3: WITNESS nothing is left stashed once the window's rebuild has run",
                !DesktopAICompanion.Wpf.PaneView.ViewStateIsStashed);
            return ok;
        }

        private const string WhisperExe = "C:\\Users\\owner\\whisper-cli\\whisper-cli.exe";

        /// <summary>
        /// P4, <see cref="SettingKind.FilePath"/> and <see cref="SettingKind.FolderPath"/>: what the box, the folder
        /// line and the tooltip show against what is stored; Browse and clear as unsaved edits; a cancelled Browse
        /// changing nothing; the dialog filter; a greyed row's Browse refusing; and the old-host degrade path.
        /// </summary>
        private static bool PathFields(StringBuilder sb)
        {
            bool ok = true;
            int dirty = 0;
            var pane = new OptionsPane
            {
                Title = "Paths",
                Schema = new[]
                {
                    new SettingField { Id = "exe", Label = "whisper-cli path", Kind = SettingKind.FilePath, FileExtensions = new[] { "exe" }, Group = "Transcription" },
                    new SettingField { Id = "storage", Label = "Where recordings are stored", Kind = SettingKind.FolderPath, Group = "Storage",
                        EmptyHint = "Documents\\Remembrance (the default)" },
                    new SettingField { Id = "trailing", Label = "Trailing", Kind = SettingKind.FolderPath, Group = "Storage" },
                    new SettingField { Id = "root", Label = "Root", Kind = SettingKind.FolderPath, Group = "Storage" },
                    new SettingField { Id = "unc", Label = "Share", Kind = SettingKind.FolderPath, Group = "Storage" },
                    new SettingField { Id = "mode", Label = "Mode", Kind = SettingKind.Enum, Options = new[] { "on", "off" }, Group = "Gate" },
                    new SettingField { Id = "gatedPath", Label = "Gated path", Kind = SettingKind.FilePath, Group = "Gate", EnabledWhen = "mode=on" },
                    // A kind this host does not know, standing in for FilePath on an OLDER host: the editor switch's
                    // default case, a plain text box of the stored value.
                    new SettingField { Id = "unknown", Label = "Unknown kind", Kind = (SettingKind)99, Group = "Gate" },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "exe", WhisperExe }, { "storage", "" }, { "trailing", "C:\\Users\\owner\\Documents\\Remembrance\\" },
                        { "root", "C:\\" }, { "unc", "\\\\nas\\recordings" }, { "mode", "off" }, { "gatedPath", WhisperExe }, { "unknown", WhisperExe },
                    };
                },
                Save = delegate { return true; },
            };
            var view = new DesktopAICompanion.Wpf.PaneView(pane, null, delegate { dirty++; });
            var root = view.Build();
            var render = new PaneRender(root, true);
            render.Save("dp-p4-paths.png");

            DesktopAICompanion.Wpf.PaneView.PathEditor exe = view.PathEditorFor("exe");
            string exeSeen = exe == null ? "<no path editor>" : exe.Name.Text + " / " + exe.Folder.Text + " / " + (exe.Box.ToolTip as string);
            ok &= Check(sb, "P4: a path field shows the file name in the box, its folder under it and the full path on hover (" + exeSeen + ")",
                exe != null && exe.Name.Text == "whisper-cli.exe" && exe.Folder.Text == "C:\\Users\\owner\\whisper-cli" &&
                (exe.Box.ToolTip as string) == WhisperExe && exe.Folder.Visibility == System.Windows.Visibility.Visible);
            ok &= Check(sb, "P4: a path field stores the full path, never the name it shows",
                view.Collect().ContainsKey("exe") && view.Collect()["exe"] == WhisperExe);
            DesktopAICompanion.Wpf.PaneView.PathEditor trailing = view.PathEditorFor("trailing"), rootPath = view.PathEditorFor("root");
            DesktopAICompanion.Wpf.PaneView.PathEditor unc = view.PathEditorFor("unc");
            ok &= Check(sb, "P4: a folder path with a trailing separator names that folder, and a root, a drive or a share, names itself with no folder line (" +
                (trailing != null ? trailing.Name.Text + " / " + trailing.Folder.Text : "?") + "; " + (rootPath != null ? rootPath.Name.Text : "?") +
                "; " + (unc != null ? unc.Name.Text : "?") + ")",
                trailing != null && trailing.Name.Text == "Remembrance" && trailing.Folder.Text == "C:\\Users\\owner\\Documents" &&
                rootPath != null && rootPath.Name.Text == "C:\\" && rootPath.Folder.Visibility == System.Windows.Visibility.Collapsed &&
                unc != null && unc.Name.Text == "\\\\nas\\recordings" && unc.Folder.Visibility == System.Windows.Visibility.Collapsed);
            DesktopAICompanion.Wpf.PaneView.PathEditor storage = view.PathEditorFor("storage");
            ok &= Check(sb, "P4: a blank path field shows its EmptyHint, muted, and offers no clear button (" + (storage != null ? storage.Name.Text : "?") + ")",
                storage != null && storage.Name.Text == "Documents\\Remembrance (the default)" &&
                storage.Name.ReadLocalValue(System.Windows.Controls.TextBlock.ForegroundProperty) != System.Windows.DependencyProperty.UnsetValue &&
                storage.Clear.Visibility == System.Windows.Visibility.Collapsed && view.Collect()["storage"] == "");

            // BROWSE, through the seam the host's dialog sits behind.
            Func<SettingField, string, System.Windows.Window, string> realPicker = DesktopAICompanion.Wpf.PaneView.PathPicker;
            var asked = new List<string>();
            string answer = null;
            DesktopAICompanion.Wpf.PaneView.PathPicker = delegate(SettingField f, string current, System.Windows.Window owner)
            {
                asked.Add(f.Id + "=" + current);
                return answer;
            };
            try
            {
                if (exe != null && storage != null)
                {
                    int dirtyBefore = dirty;
                    answer = null;   // the user cancels
                    exe.Browse.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "P4: a cancelled Browse changes nothing and is not an edit",
                        asked.Count == 1 && asked[0] == "exe=" + WhisperExe && view.Collect()["exe"] == WhisperExe && dirty == dirtyBefore);
                    answer = "D:\\models\\whisper-cli.exe";
                    exe.Browse.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "P4: Browse puts the choice in the field as an unsaved edit, shown by name (" + exe.Name.Text + " / " + exe.Folder.Text + ")",
                        view.Collect()["exe"] == "D:\\models\\whisper-cli.exe" && exe.Name.Text == "whisper-cli.exe" &&
                        exe.Folder.Text == "D:\\models" && dirty > dirtyBefore);
                    dirtyBefore = dirty;
                    answer = "C:\\Users\\owner\\OneDrive\\Recordings";
                    storage.Browse.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "P4: a blank folder field filled by Browse drops its EmptyHint for the folder's name (" + storage.Name.Text + ")",
                        view.Collect()["storage"] == "C:\\Users\\owner\\OneDrive\\Recordings" && storage.Name.Text == "Recordings" &&
                        storage.Name.ReadLocalValue(System.Windows.Controls.TextBlock.ForegroundProperty) == System.Windows.DependencyProperty.UnsetValue &&
                        storage.Clear.Visibility == System.Windows.Visibility.Visible && dirty > dirtyBefore);
                    dirtyBefore = dirty;
                    storage.Clear.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "P4: clear empties the field as an unsaved edit and brings the EmptyHint back",
                        view.Collect()["storage"] == "" && storage.Name.Text == "Documents\\Remembrance (the default)" && dirty > dirtyBefore);
                }
                else ok &= Check(sb, "P4: the path probe rendered its path editors", false);

                // A row greyed by EnabledWhen: its Browse refuses a raised click and never opens the dialog.
                DesktopAICompanion.Wpf.PaneView.PathEditor gated = view.PathEditorFor("gatedPath");
                int askedBefore = asked.Count;
                answer = "D:\\elsewhere.exe";
                if (gated != null)
                    gated.Browse.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                ok &= Check(sb, "P4: a greyed path row's Browse refuses, so the dialog never opens and the value stays",
                    gated != null && !gated.Browse.IsEnabled && asked.Count == askedBefore && view.Collect()["gatedPath"] == WhisperExe);
            }
            finally { DesktopAICompanion.Wpf.PaneView.PathPicker = realPicker; }

            ok &= Check(sb, "P4: the Browse dialog filters on FileExtensions, bare or dotted, then offers all files (" +
                DesktopAICompanion.Wpf.PaneView.PathDialogFilter(new[] { "exe", ".bin" }) + ")",
                DesktopAICompanion.Wpf.PaneView.PathDialogFilter(new[] { "exe", ".bin" }) == "Files (*.exe;*.bin)|*.exe;*.bin|All files (*.*)|*.*" &&
                DesktopAICompanion.Wpf.PaneView.PathDialogFilter(null) == "All files (*.*)|*.*");
            var unknownBoxes = new List<System.Windows.Controls.TextBox>();
            CollectAll(view.RowFor("unknown"), unknownBoxes);
            ok &= Check(sb, "P4: WITNESS a kind the host does not know renders as a plain text box of the stored value, the degrade path an older host takes",
                unknownBoxes.Count == 1 && !unknownBoxes[0].IsReadOnly && unknownBoxes[0].Text == WhisperExe &&
                view.PathEditorFor("unknown") == null);
            return ok;
        }

        /// <summary>
        /// AgentBroker 1.10.5 marathon lane H, host accessibility. B2 (N-broker-checkbox-focus-01): the dark theme's CheckBox
        /// and RadioButton carry a keyboard focus cue in the theme's text colour, judged on the style AND on the drawn pixels,
        /// because a stroke can read light on a property while what is drawn does not stand out. B3
        /// (N-broker-row-accessibility-01): a list card row's box is named by its label and its detail, carries the detail as
        /// its help text, and comes before the detail in the automation tree.
        /// </summary>
        private static bool HostA11y(StringBuilder sb)
        {
            bool ok = true;

            // B2, judged on the EFFECTIVE value (lane H round 2, H-7): which focus cue a box actually resolves once it is laid out
            // under the dark resources. A dictionary read said what the theme installs, not what a labelled box gets: the stock
            // template's HasContent trigger outranks a Style setter. Each box is compared, by reference, with the cue installed
            // in that same render's resources, since every AddDarkResources call builds its own cue.
            var labelledBox = new System.Windows.Controls.CheckBox { Content = "Run at startup" };
            var bareBox = new System.Windows.Controls.CheckBox();
            var labelledRadio = new System.Windows.Controls.RadioButton { Content = "On this PC", GroupName = "host-a11y-focus" };
            var boxes = new System.Windows.Controls.StackPanel();
            boxes.Children.Add(labelledBox);
            boxes.Children.Add(bareBox);
            boxes.Children.Add(labelledRadio);
            var boxRender = new PaneRender(boxes, true, 300);
            System.Windows.Style checkCue = SetterValue(boxRender.Frame.Resources[typeof(System.Windows.Controls.CheckBox)] as System.Windows.Style,
                System.Windows.FrameworkElement.FocusVisualStyleProperty) as System.Windows.Style;
            System.Windows.Style radioCue = SetterValue(boxRender.Frame.Resources[typeof(System.Windows.Controls.RadioButton)] as System.Windows.Style,
                System.Windows.FrameworkElement.FocusVisualStyleProperty) as System.Windows.Style;
            System.Windows.Media.Color textColour = ImplicitForeground(boxRender.Frame.Resources, typeof(System.Windows.Controls.CheckBox));
            string labelledShape, radioShape;
            System.Windows.Shapes.Rectangle labelledRect = CueRectangleOf(labelledBox.FocusVisualStyle, out labelledShape);
            System.Windows.Shapes.Rectangle radioRect = CueRectangleOf(labelledRadio.FocusVisualStyle, out radioShape);
            ok &= Check(sb, "host-a11y: focus: a labelled dark CheckBox resolves the theme's focus cue (effective value: " +
                (ReferenceEquals(labelledBox.FocusVisualStyle, checkCue) && checkCue != null ? "the theme's cue" : labelledShape) + ")",
                checkCue != null && ReferenceEquals(labelledBox.FocusVisualStyle, checkCue));
            ok &= Check(sb, "host-a11y: focus: a dark CheckBox's keyboard focus cue is a 1 px dashed rectangle in the theme text colour (" + labelledShape + ")",
                IsThemeFocusCue(labelledRect, textColour));
            string bareShape;
            CueRectangleOf(bareBox.FocusVisualStyle, out bareShape);
            ok &= Check(sb, "host-a11y: focus: a content-less dark CheckBox resolves the theme's focus cue (effective value: " +
                (ReferenceEquals(bareBox.FocusVisualStyle, checkCue) && checkCue != null ? "the theme's cue" : bareShape) + ")",
                checkCue != null && ReferenceEquals(bareBox.FocusVisualStyle, checkCue));
            ok &= Check(sb, "host-a11y: focus: a dark RadioButton's keyboard focus cue is the theme's 1 px dashed rectangle (labelled, effective value: " + radioShape + ")",
                radioCue != null && ReferenceEquals(labelledRadio.FocusVisualStyle, radioCue) && IsThemeFocusCue(radioRect, textColour));

            // The light theme keeps the stock cue: no setter and no trigger for FocusVisualStyle in its CheckBox or RadioButton
            // style, whatever such a cue would be rooted in (H-8: a Rectangle-only test passed a Border-rooted or empty cue).
            var light = new System.Windows.ResourceDictionary();
            DesktopAICompanion.Wpf.WpfTheme.AddLightResources(light);
            bool lightCheckCue = SetsFocusCue(light[typeof(System.Windows.Controls.CheckBox)] as System.Windows.Style);
            bool lightRadioCue = SetsFocusCue(light[typeof(System.Windows.Controls.RadioButton)] as System.Windows.Style);
            ok &= Check(sb, "host-a11y: focus: WITNESS the light theme keeps the stock focus cue (a cue set on CheckBox " + lightCheckCue +
                ", on RadioButton " + lightRadioCue + ")",
                !lightCheckCue && !lightRadioCue);

            // Drawn on the dark card from the labelled box's EFFECTIVE cue, the way the focus adorner draws it around that box.
            var frame = new System.Windows.Controls.Border { Width = 120, Height = 22, Margin = new System.Windows.Thickness(12) };
            if (labelledRect != null) frame.Child = labelledRect;
            var holder = new System.Windows.Controls.StackPanel();
            holder.Children.Add(frame);
            var render = new PaneRender(holder, true, 200);
            render.Save("dp-host-a11y-focus.png");
            double ink = labelledRect != null ? render.Ink(labelledRect) : 0;
            ok &= PixelCheck(sb, "host-a11y: focus: drawn on the dark card, the cue's dashes stand out from it (ink " + ink.ToString("0.00") + ", at least 0.50)",
                ink >= 0.5, render);

            // The lead's ruling Q6: INFO only. Lane H changes no other control's cue; these numbers go to the audit sheet. Each
            // control is laid out under the dark resources, and the focus style it resolves is drawn and measured the same way.
            var button = new System.Windows.Controls.Button { Content = "Apply", Width = 80 };
            var combo = new System.Windows.Controls.ComboBox { Width = 120 };
            combo.Items.Add("small");
            combo.SelectedIndex = 0;
            var expander = new System.Windows.Controls.Expander { Header = "Card", Content = new System.Windows.Controls.TextBlock { Text = "body" } };
            var nav = new System.Windows.Controls.ListBox();
            nav.Items.Add("Preferences");
            var probes = new System.Windows.Controls.StackPanel();
            probes.Children.Add(button);
            probes.Children.Add(combo);
            probes.Children.Add(expander);
            probes.Children.Add(nav);
            new PaneRender(probes, true, 300);
            var toggles = new List<System.Windows.Controls.Primitives.ToggleButton>();
            CollectAll(expander, toggles);
            var others = new List<KeyValuePair<string, System.Windows.FrameworkElement>>
            {
                new KeyValuePair<string, System.Windows.FrameworkElement>("Button", button),
                new KeyValuePair<string, System.Windows.FrameworkElement>("ComboBox", combo),
                new KeyValuePair<string, System.Windows.FrameworkElement>("Expander header toggle", toggles.Count > 0 ? toggles[0] : null),
                new KeyValuePair<string, System.Windows.FrameworkElement>("ListBox item (plain, as a nav list)",
                    nav.ItemContainerGenerator.ContainerFromIndex(0) as System.Windows.FrameworkElement),
            };
            foreach (KeyValuePair<string, System.Windows.FrameworkElement> other in others)
            {
                string what;
                double otherInk = DrawnCueInk(other.Value != null ? other.Value.FocusVisualStyle : null, out what);
                sb.AppendLine("INFO: host-a11y: focus (left as it is in lane H): " + other.Key + ": " + what +
                    (otherInk >= 0 ? ", ink " + otherInk.ToString("0.00") + " on the dark card" : ""));
            }

            // B3: a list card row with a detail, as an Awaiting broker row is, and one without.
            const string awaitingDetail = "Awaiting, code 4821 7730";
            var pane = new OptionsPane
            {
                Title = "Rows",
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Brokers",
                        LoadItems = delegate
                        {
                            return new[]
                            {
                                new ListItem { Id = "a", Label = "Workstation B", Detail = awaitingDetail, Checked = false },
                                new ListItem { Id = "p", Label = "Plain item", Checked = true },
                                new ListItem { Id = "w", Label = "Whitespace item", Detail = " ", Checked = false },
                            };
                        },
                        SetChecked = delegate { },
                    },
                },
            };
            var view = new DesktopAICompanion.Wpf.PaneView(pane, null, delegate { });
            var root = view.Build() as System.Windows.FrameworkElement;
            // Laid out (and kept for a person to look at), so every template exists for the automation walk below.
            new PaneRender(root, true).Save("dp-host-a11y-rows.png");
            System.Windows.Controls.CheckBox row = ItemBox(root, "a");
            System.Windows.Controls.CheckBox plain = ItemBox(root, "p");
            System.Windows.Automation.Peers.AutomationPeer rowPeer = PeerOf(row), plainPeer = PeerOf(plain);
            string rowName = rowPeer != null ? rowPeer.GetName() ?? "" : "<no peer>";
            string rowHelp = rowPeer != null ? rowPeer.GetHelpText() ?? "" : "<no peer>";
            ok &= Check(sb, "host-a11y: list-card: a row's checkbox is named by its label and its detail (" + rowName + ")",
                rowName == "Workstation B, " + awaitingDetail);
            ok &= Check(sb, "host-a11y: list-card: a row's detail is its checkbox's help text (" + rowHelp + ")",
                rowHelp == awaitingDetail);

            var walked = new List<AutomationEntry>();
            CollectAutomation(row != null ? row.Parent as System.Windows.Controls.Panel : null, walked);
            int boxAt = walked.FindIndex(delegate(AutomationEntry e) { return ReferenceEquals(e.Owner, row); });
            int detailAt = walked.FindIndex(delegate(AutomationEntry e)
            {
                var tb = e.Owner as System.Windows.Controls.TextBlock;
                return tb != null && tb.Text == awaitingDetail;
            });
            ok &= Check(sb, "host-a11y: list-card: a row's checkbox precedes its detail in the automation tree (box at " + boxAt + ", detail at " + detailAt + ")",
                boxAt >= 0 && detailAt > boxAt);

            string plainName = plainPeer != null ? plainPeer.GetName() ?? "" : "<no peer>";
            string plainHelp = plainPeer != null ? plainPeer.GetHelpText() ?? "" : "<no peer>";
            // H-14: a Detail of only whitespace is no detail: no ", " on the name, no blank help text.
            System.Windows.Automation.Peers.AutomationPeer whitePeer = PeerOf(ItemBox(root, "w"));
            string whiteName = whitePeer != null ? whitePeer.GetName() ?? "" : "<no peer>";
            string whiteHelp = whitePeer != null ? whitePeer.GetHelpText() ?? "" : "<no peer>";
            ok &= Check(sb, "host-a11y: list-card: WITNESS a row without a detail keeps its bare label and no help text (" + plainName + " | " + plainHelp +
                "; whitespace detail: " + whiteName + " | " + whiteHelp + ")",
                plainName == "Plain item" && plainHelp.Length == 0 && whiteName == "Whitespace item" && whiteHelp.Length == 0);

            // The lead's ruling Q7, INFO only: does Space toggle a row's box? WPF's own key events are raised on the box inside
            // a message-only window (never shown, never focused, no real input), so the CheckBox's keyboard handling runs.
            sb.AppendLine("INFO: host-a11y: list-card: " + SpaceOnRow());
            return ok;
        }

        /// <summary>A Space key press raised as WPF events on a list card row's box, in a message-only HwndSource; what happened.</summary>
        private static string SpaceOnRow()
        {
            // INFO only, so a probe that cannot run says so on its own line instead of failing the graded section (H-17).
            try { return SpaceOnRowProbe(); }
            catch (Exception ex) { return "Space probe threw " + ex.GetType().Name + ": " + ex.Message; }
        }

        private static string SpaceOnRowProbe()
        {
            var ticks = new List<string>();
            var pane = new OptionsPane
            {
                Title = "Space",
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Brokers",
                        LoadItems = delegate { return new[] { new ListItem { Id = "s", Label = "Workstation B", Detail = "Awaiting, code 4821 7730", Checked = false } }; },
                        SetChecked = delegate(string id, bool on) { ticks.Add(id + "=" + (on ? "1" : "0")); },
                    },
                },
            };
            var view = new DesktopAICompanion.Wpf.PaneView(pane, null, delegate { });
            var root = view.Build() as System.Windows.FrameworkElement;
            var parameters = new System.Windows.Interop.HwndSourceParameters("host-a11y space probe")
            {
                ParentWindow = new IntPtr(-3),   // HWND_MESSAGE: a message-only window, which is never visible
                WindowStyle = 0,
                Width = 400,
                Height = 200,
            };
            using (var source = new System.Windows.Interop.HwndSource(parameters))
            {
                source.RootVisual = root;
                root.Measure(new System.Windows.Size(400, 200));
                root.Arrange(new System.Windows.Rect(0, 0, 400, 200));
                System.Windows.Controls.CheckBox box = ItemBox(root, "s");
                if (box == null) return "Space on a row's box: no box found";
                bool? before = box.IsChecked;
                foreach (System.Windows.RoutedEvent routed in new[] { System.Windows.Input.Keyboard.KeyDownEvent, System.Windows.Input.Keyboard.KeyUpEvent })
                    box.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Space) { RoutedEvent = routed });
                return "Space on a row's box (WPF key events, no real input): IsChecked " + before + " -> " + box.IsChecked +
                    ", the module heard " + (ticks.Count == 0 ? "nothing" : string.Join(", ", ticks.ToArray()));
            }
        }

        /// <summary>The Rectangle the implicit <paramref name="type"/> style in <paramref name="res"/> draws as its keyboard focus
        /// cue, as a fresh instance of the cue's template; null when that style sets no cue. <paramref name="described"/> says what
        /// was found, for the check's label.</summary>
        private static System.Windows.Shapes.Rectangle FocusCueRectangle(System.Windows.ResourceDictionary res, Type type, out string described)
        {
            var style = res[type] as System.Windows.Style;
            System.Windows.Style cue = SetterValue(style, System.Windows.FrameworkElement.FocusVisualStyleProperty) as System.Windows.Style;
            if (cue == null) { described = style == null ? "no implicit style" : "no focus cue set"; return null; }
            return CueRectangleOf(cue, out described);
        }

        /// <summary>Whether a style sets FocusVisualStyle at all, by a setter or by a trigger's setter. Judged by the setter's
        /// PROPERTY, whatever its value (lane H round 3, R2-1): an explicit null-valued setter replaces the stock cue too.</summary>
        private static bool SetsFocusCue(System.Windows.Style style)
        {
            if (style == null) return false;
            foreach (System.Windows.SetterBase b in style.Setters)
            {
                var s = b as System.Windows.Setter;
                if (s != null && s.Property == System.Windows.FrameworkElement.FocusVisualStyleProperty) return true;
            }
            foreach (System.Windows.TriggerBase trigger in style.Triggers)
            {
                var plain = trigger as System.Windows.Trigger;
                if (plain == null) continue;
                foreach (System.Windows.SetterBase b in plain.Setters)
                {
                    var s = b as System.Windows.Setter;
                    if (s != null && s.Property == System.Windows.FrameworkElement.FocusVisualStyleProperty) return true;
                }
            }
            return false;
        }

        /// <summary>The Rectangle a focus cue Style's template draws, as a fresh instance; null when it draws none.</summary>
        private static System.Windows.Shapes.Rectangle CueRectangleOf(System.Windows.Style cue, out string described)
        {
            if (cue == null) { described = "no focus cue at all"; return null; }
            var template = SetterValue(cue, System.Windows.Controls.Control.TemplateProperty) as System.Windows.Controls.ControlTemplate;
            var rect = template != null ? template.LoadContent() as System.Windows.Shapes.Rectangle : null;
            if (rect == null) { described = "a cue that draws no rectangle"; return null; }
            var stroke = rect.Stroke as System.Windows.Media.SolidColorBrush;
            described = "stroke " + (stroke != null ? stroke.Color.ToString() : "none") + ", thickness " + rect.StrokeThickness +
                ", dashes " + (rect.StrokeDashArray != null && rect.StrokeDashArray.Count > 0 ? string.Join(" ", rect.StrokeDashArray) : "none");
            return rect;
        }

        /// <summary>The ink a focus cue Style's template draws on the dark card, or -1 when there is nothing to draw;
        /// <paramref name="described"/> names what was found.</summary>
        private static double DrawnCueInk(System.Windows.Style cue, out string described)
        {
            if (cue == null) { described = "no focus cue at all"; return -1; }
            var template = SetterValue(cue, System.Windows.Controls.Control.TemplateProperty) as System.Windows.Controls.ControlTemplate;
            if (template == null && cue.BasedOn != null)
                template = SetterValue(cue.BasedOn, System.Windows.Controls.Control.TemplateProperty) as System.Windows.Controls.ControlTemplate;
            var drawn = template != null ? template.LoadContent() as System.Windows.FrameworkElement : null;
            if (drawn == null) { described = "a cue with no template to draw"; return -1; }
            var shape = drawn as System.Windows.Shapes.Shape;
            var frame = new System.Windows.Controls.Border { Width = 120, Height = 22, Margin = new System.Windows.Thickness(12), Child = drawn };
            var holder = new System.Windows.Controls.StackPanel();
            holder.Children.Add(frame);
            var render = new PaneRender(holder, true, 200);
            var stroke = shape != null ? shape.Stroke as System.Windows.Media.SolidColorBrush : null;
            described = (render.Blank ? "render blank, " : "") + drawn.GetType().Name +
                (stroke != null ? " stroke " + stroke.Color : shape != null ? " stroke not a solid colour" : "");
            return render.Ink(drawn);
        }

        private static object SetterValue(System.Windows.Style style, System.Windows.DependencyProperty property)
        {
            if (style == null) return null;
            foreach (System.Windows.SetterBase b in style.Setters)
            {
                var s = b as System.Windows.Setter;
                if (s != null && s.Property == property) return s.Value;
            }
            return null;
        }

        /// <summary>The foreground colour the implicit <paramref name="type"/> style sets: the theme's text colour for a box.</summary>
        private static System.Windows.Media.Color ImplicitForeground(System.Windows.ResourceDictionary res, Type type)
        {
            var brush = SetterValue(res[type] as System.Windows.Style, System.Windows.Controls.Control.ForegroundProperty) as System.Windows.Media.SolidColorBrush;
            return brush != null ? brush.Color : System.Windows.Media.Colors.Transparent;
        }

        private static bool IsThemeFocusCue(System.Windows.Shapes.Rectangle rect, System.Windows.Media.Color text)
        {
            var stroke = rect == null ? null : rect.Stroke as System.Windows.Media.SolidColorBrush;
            return stroke != null && text != System.Windows.Media.Colors.Transparent && stroke.Color == text && rect.StrokeThickness == 1 &&
                rect.StrokeDashArray != null && rect.StrokeDashArray.Count == 2 && rect.StrokeDashArray[0] == 1 && rect.StrokeDashArray[1] == 2;
        }

        /// <summary>The list-card checkbox whose Tag is <paramref name="id"/>: an item's own box.</summary>
        private static System.Windows.Controls.CheckBox ItemBox(System.Windows.DependencyObject root, string id)
        {
            var boxes = new List<System.Windows.Controls.CheckBox>();
            CollectAll(root, boxes);
            return boxes.Find(delegate(System.Windows.Controls.CheckBox b) { return (b.Tag as string) == id; });
        }

        /// <summary>A list card's "All" row box (<see cref="ListCard.MasterToggle"/>), found by its label.</summary>
        private static System.Windows.Controls.CheckBox MasterBox(System.Windows.DependencyObject root, string label)
        {
            var boxes = new List<System.Windows.Controls.CheckBox>();
            CollectAll(root, boxes);
            return boxes.Find(delegate(System.Windows.Controls.CheckBox b)
            {
                var tb = b.Content as System.Windows.Controls.TextBlock;
                return b.Tag == null && tb != null && tb.Text == label;
            });
        }

        /// <summary>The "N of M" beside a master box: the other TextBlock in its row.</summary>
        private static string MasterCount(System.Windows.Controls.CheckBox master)
        {
            var line = master == null ? null : master.Parent as System.Windows.Controls.Panel;
            if (line == null) return "<no row>";
            foreach (System.Windows.UIElement child in line.Children)
            {
                var tb = child as System.Windows.Controls.TextBlock;
                if (tb != null) return tb.Text ?? "";
            }
            return "<no count>";
        }

        private static void Click(System.Windows.Controls.CheckBox box, bool to)
        {
            box.IsChecked = to;
            box.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }

        /// <summary>
        /// P5, <see cref="ListCard.MasterToggle"/>, and P6, the list counts and the muted detail column: the
        /// detail beside the label rather than in it; a group header counting ticked of total, live; the filter
        /// hiding a row with its detail; the "All" row's tri-state and count; its clicks through the per-item
        /// path on a live card and staged on a deferred one; and a list without it unchanged.
        /// </summary>
        private static bool ListCountsAndMasterToggle(StringBuilder sb)
        {
            bool ok = true;
            var live = new List<string>();
            var deferredLog = new List<string>();
            int dirty = 0;
            var pane = new OptionsPane
            {
                Title = "Lists",
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                Save = delegate { deferredLog.Add("SAVE"); return true; },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Fortune packs", Filterable = true, MasterToggle = "All packs",
                        LoadItems = delegate
                        {
                            return new[]
                            {
                                new ListItem { Id = "a", Label = "Alpha pack", Detail = "120 lines", Group = "Screen & Stage", Checked = true },
                                new ListItem { Id = "b", Label = "Beta pack", Detail = "7 lines · spicy", Group = "Screen & Stage", Checked = false },
                                new ListItem { Id = "c", Label = "Gamma pack", Detail = "33 lines", Group = "Books", Checked = true },
                            };
                        },
                        SetChecked = delegate(string id, bool on) { live.Add(id + "=" + (on ? "1" : "0")); },
                    },
                    new ListCard
                    {
                        Title = "Genres", MasterToggle = "All genres", DeferChanges = true,
                        LoadItems = delegate
                        {
                            return new[]
                            {
                                new ListItem { Id = "g1", Label = "Wisdom", Checked = true },
                                new ListItem { Id = "g2", Label = "Puns", Checked = false },
                            };
                        },
                        SetChecked = delegate(string id, bool on) { deferredLog.Add(id + "=" + (on ? "1" : "0")); },
                    },
                    new ListCard
                    {
                        Title = "Plain",
                        LoadItems = delegate { return new[] { new ListItem { Id = "p1", Label = "Plain item", Checked = true } }; },
                        SetChecked = delegate { },
                    },
                },
            };
            var view = new DesktopAICompanion.Wpf.PaneView(pane, null, delegate { dirty++; });
            var root = view.Build() as System.Windows.DependencyObject;
            new PaneRender((System.Windows.FrameworkElement)root, true).Save("dp-p5-p6-lists.png");

            // P6: the detail beside the label.
            System.Windows.Controls.CheckBox alpha = ItemBox(root, "a");
            var alphaLabel = alpha == null ? null : alpha.Content as System.Windows.Controls.TextBlock;
            var alphaLine = alpha == null ? null : alpha.Parent as System.Windows.Controls.Panel;
            System.Windows.Controls.TextBlock alphaDetail = null;
            if (alphaLine != null)
                foreach (System.Windows.UIElement child in alphaLine.Children)
                    if (child is System.Windows.Controls.TextBlock) alphaDetail = (System.Windows.Controls.TextBlock)child;
            var detailBrush = alphaDetail == null ? null : alphaDetail.Foreground as System.Windows.Media.SolidColorBrush;
            ok &= Check(sb, "P6: an item's Detail renders as a muted column beside its label, not appended to it (" +
                (alphaLabel != null ? alphaLabel.Text : "?") + " | " + (alphaDetail != null ? alphaDetail.Text : "?") + ")",
                alphaLabel != null && alphaLabel.Text == "Alpha pack" && alphaDetail != null && alphaDetail.Text == "120 lines" &&
                detailBrush != null && detailBrush.Color == System.Windows.Media.Color.FromRgb(0x80, 0x80, 0x80));
            System.Windows.Controls.CheckBox plain = ItemBox(root, "p1");
            ok &= Check(sb, "P6: WITNESS an item without a Detail is still a box whose content is its label",
                plain != null && (plain.Content as string) == "Plain item" && plain.Parent is System.Windows.Controls.StackPanel);

            // P6: ticked of total in each group header, following the ticks.
            var expanders = new List<System.Windows.Controls.Expander>();
            CollectExpanders(root, expanders);
            System.Windows.Controls.Expander screen = expanders.Find(delegate(System.Windows.Controls.Expander e) { return HeaderText(e) == "Screen & Stage"; });
            Func<System.Windows.Controls.Expander, string> countOf = delegate(System.Windows.Controls.Expander e)
            {
                var texts = new List<System.Windows.Controls.TextBlock>();
                CollectAll(e == null ? null : e.Header as System.Windows.DependencyObject, texts);
                return texts.Count >= 2 ? texts[1].Text : "<no count>";
            };
            string screenBefore = countOf(screen);
            System.Windows.Controls.CheckBox beta = ItemBox(root, "b");
            if (beta != null) beta.IsChecked = true;
            string screenAfter = countOf(screen);
            ok &= Check(sb, "P6: a group header counts ticked of total and follows the ticks (" + screenBefore + " then " + screenAfter + ")",
                screen != null && screenBefore == "1 of 2" && screenAfter == "2 of 2");
            if (beta != null) beta.IsChecked = false;   // back to the loaded state for the master checks
            live.Clear();

            // P6: the filter hides a row together with its detail.
            var filters = new List<System.Windows.Controls.TextBox>();
            CollectAll(root, filters);
            System.Windows.Controls.TextBox filter = filters.Find(delegate(System.Windows.Controls.TextBox t) { return (t.Tag as string) == "Filter"; });
            if (filter != null && alphaLine != null)
            {
                filter.Text = "gamma";
                bool alphaHidden = alphaLine.Visibility == System.Windows.Visibility.Collapsed;
                filter.Text = "";
                ok &= Check(sb, "P6: the filter hides an item's whole row, its detail column with it",
                    alphaHidden && alphaLine.Visibility == System.Windows.Visibility.Visible);
            }
            else ok &= Check(sb, "P6: the list probe rendered its filter and its detail row", false);

            // P5: the "All" row.
            System.Windows.Controls.CheckBox all = MasterBox(root, "All packs");
            ok &= Check(sb, "P5: MasterToggle adds an All row that reads the items, tri-state with a count (" + MasterCount(all) + ")",
                all != null && all.IsChecked == null && MasterCount(all) == "2 of 3");
            if (all != null)
            {
                Click(all, true);
                ok &= Check(sb, "P5: ticking All runs SetChecked once per item that changed, and the groups follow (" + string.Join(",", live.ToArray()) +
                    "; " + countOf(screen) + "; " + MasterCount(all) + ")",
                    live.Count == 1 && live[0] == "b=1" && countOf(screen) == "2 of 2" && all.IsChecked == true && MasterCount(all) == "3 of 3");
                live.Clear();
                Click(all, false);
                ok &= Check(sb, "P5: unticking All runs SetChecked for every item (" + string.Join(",", live.ToArray()) + ")",
                    live.Count == 3 && live.Contains("a=0") && live.Contains("b=0") && live.Contains("c=0") && MasterCount(all) == "0 of 3");
                if (alpha != null) alpha.IsChecked = true;
                ok &= Check(sb, "P5: a single tick updates the All row (" + MasterCount(all) + ")",
                    all.IsChecked == null && MasterCount(all) == "1 of 3");
                System.Windows.Controls.Expander books = expanders.Find(delegate(System.Windows.Controls.Expander e) { return HeaderText(e) == "Books"; });
                System.Windows.Controls.CheckBox booksBox = books == null ? null : HeaderCheck(books);
                if (booksBox != null) Click(booksBox, true);
                ok &= Check(sb, "P5: a group header's click updates the All row too (" + MasterCount(all) + ")",
                    booksBox != null && MasterCount(all) == "2 of 3" && all.IsChecked == null);
            }

            // P5 on a DEFERRED card: staged like single ticks, replayed by Apply before the pane's Save.
            System.Windows.Controls.CheckBox allGenres = MasterBox(root, "All genres");
            if (allGenres != null)
            {
                int dirtyBefore = dirty;
                Click(allGenres, true);
                ok &= Check(sb, "P5: on a DeferChanges card, All stages the ticks for Apply and marks the pane dirty",
                    deferredLog.Count == 0 && dirty > dirtyBefore && ItemBox(root, "g2").IsChecked == true);
                bool saved = view.Save();
                ok &= Check(sb, "P5: ...and Apply replays only the item that changed, before the pane's Save (" + string.Join(",", deferredLog.ToArray()) + ")",
                    saved && deferredLog.Count == 2 && deferredLog[0] == "g2=1" && deferredLog[1] == "SAVE");
            }
            else ok &= Check(sb, "P5: the deferred list rendered its All row", false);
            ok &= Check(sb, "P5: WITNESS a list without MasterToggle has no All row",
                MasterBox(root, "Plain") == null && ItemBox(root, "p1") != null &&
                ItemBox(root, "p1").Parent is System.Windows.Controls.StackPanel &&
                ((System.Windows.Controls.StackPanel)ItemBox(root, "p1").Parent).Children.Count == 1);
            return ok;
        }

        /// <summary>
        /// P7: an empty list's EmptyHint starting with ✗ or ✓ is coloured like an action result and boxed; any
        /// other hint is the grey line it always was. Read off three empty list cards in one built pane.
        /// </summary>
        private static bool ColouredEmptyHint(StringBuilder sb)
        {
            const string failure = "✗ Couldn't reach the catalog: Catalog contains an invalid module entry.";
            const string success = "✓ 158 packs in the catalog.";
            const string plain = "Click “Check online for packs” to see what the catalog offers.";
            Func<string, string, ListCard> empty = delegate(string title, string hint)
            {
                return new ListCard { Title = title, EmptyHint = hint, LoadItems = delegate { return new ListItem[0]; } };
            };
            var pane = new OptionsPane
            {
                Title = "Hints",
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
                Lists = new[] { empty("Failed", failure), empty("Fine", success), empty("Plain", plain) },
            };
            var root = new DesktopAICompanion.Wpf.PaneView(pane).Build();
            new PaneRender(root, true).Save("dp-p7-hints.png");
            var blocks = new List<System.Windows.Controls.TextBlock>();
            CollectAll(root, blocks);
            Func<string, System.Windows.Controls.TextBlock> find = delegate(string text)
            {
                return blocks.Find(delegate(System.Windows.Controls.TextBlock b) { return b.Text == text; });
            };
            Func<System.Windows.Controls.TextBlock, System.Windows.Media.Color> colour = delegate(System.Windows.Controls.TextBlock b)
            {
                var brush = b == null ? null : b.Foreground as System.Windows.Media.SolidColorBrush;
                return brush != null ? brush.Color : System.Windows.Media.Colors.Transparent;
            };
            System.Windows.Controls.TextBlock red = find(failure), green = find(success), grey = find(plain);
            bool ok = Check(sb, "P7: an EmptyHint starting with ✗ or ✓ is coloured and boxed like an action result",
                red != null && red.Parent is System.Windows.Controls.Border && colour(red) == System.Windows.Media.Colors.Salmon &&
                green != null && green.Parent is System.Windows.Controls.Border && colour(green) == System.Windows.Media.Colors.LimeGreen);
            ok &= Check(sb, "P7: WITNESS any other EmptyHint is the grey line it always was, unboxed",
                grey != null && grey.Parent is System.Windows.Controls.StackPanel &&
                colour(grey) == System.Windows.Media.Color.FromRgb(0x80, 0x80, 0x80));
            return ok;
        }

        /// <summary>
        /// The INERT DEFAULT, in one pane shaped like a shipped module's: every pre-1.4.0 layout member (groups,
        /// EnabledWhen met and unmet, FullWidth, PinTop, ReloadOnChange, Radio, Header, Info, actions, a grouped
        /// list) and none of the 1.4.0 ones. It must build none of the 1.4.0 chrome, keep every field card's
        /// rows directly in its panel, and leave the opacity of every row it does not grey untouched. The
        /// before/after renders of the shipped panes are the lane's evidence that this holds for real modules;
        /// this is the check that keeps holding it.
        /// </summary>
        private static bool InertDefault(StringBuilder sb)
        {
            var schema = new List<SettingField>
            {
                new SettingField { Id = "mode", Label = "When a prompt is waiting", Kind = SettingKind.Radio, Options = new[] { "notify", "off" }, Group = "AgentFlow", ReloadOnChange = true },
                new SettingField { Id = "wait", Label = "Say something after", Kind = SettingKind.Int, Min = 5, Max = 600, Group = "AgentFlow", EnabledWhen = "mode=notify" },
                new SettingField { Id = "sound", Label = "Play the notification sound", Kind = SettingKind.Bool, Group = "AgentFlow", EnabledWhen = "mode=off" },
                new SettingField { Id = "about", Label = "What it reads", Kind = SettingKind.Header, Group = "What AgentFlow does", PinTop = true },
                new SettingField { Id = "log", Label = "The log", Kind = SettingKind.Info, Group = "Recently", FullWidth = true },
                new SettingField { Id = "key", Label = "Key", Kind = SettingKind.Secret, Group = "Cloud" },
                new SettingField { Id = "provider", Label = "Provider", Kind = SettingKind.Enum, Options = new[] { "(none)", "OpenAI" }, Group = "Cloud" },
                new SettingField { Id = "address", Label = "Address", Kind = SettingKind.Text, Group = "Cloud" },
            };
            var pane = new OptionsPane
            {
                Title = "Legacy",
                Schema = schema,
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "mode", "notify" }, { "wait", "30" }, { "sound", "true" }, { "about", "It reads transcripts." },
                        { "log", "Nothing approved yet." }, { "key", "" }, { "provider", "(none)" }, { "address", "http://127.0.0.1:11434" },
                    };
                },
                Save = delegate { return true; },
                Actions = new[] { new PaneAction { Label = "Check now", Group = "AgentFlow", InvokeAsync = delegate { return Task.FromResult("✓"); } } },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Packs", Filterable = true, CollapseGroups = true,
                        LoadItems = delegate { return new[] { new ListItem { Id = "x", Label = "X", Group = "G", Checked = true } }; },
                        SetChecked = delegate { },
                    },
                },
            };
            var view = new DesktopAICompanion.Wpf.PaneView(pane);
            var root = view.Build() as System.Windows.DependencyObject;
            var chrome = new List<string>();
            foreach (SettingField f in schema)
            {
                if (view.CardExpanderFor(f.Group) != null) chrome.Add("folded " + f.Group);
                if (view.CardReasonFor(f.Group) != null) chrome.Add("reason " + f.Group);
                if (view.PathEditorFor(f.Id) != null) chrome.Add("path " + f.Id);
                System.Windows.FrameworkElement row = view.RowFor(f.Id);
                var panel = row == null ? null : row.Parent as System.Windows.Controls.Panel;
                if (panel == null || !(panel.Parent is System.Windows.Controls.Border)) chrome.Add("nested row " + f.Id);
            }
            var boxes = new List<System.Windows.Controls.CheckBox>();
            CollectAll(root, boxes);
            foreach (System.Windows.Controls.CheckBox b in boxes)
                if (b.Tag == null && b.Content is System.Windows.Controls.TextBlock) chrome.Add("an All row");
            // The rows nothing greys: no local opacity at all, not even a resource reference resolving to 1.
            var dimmed = new List<string>();
            foreach (string id in new[] { "mode", "wait", "about", "log", "key", "provider", "address" })
                if (view.RowFor(id) != null &&
                    view.RowFor(id).ReadLocalValue(System.Windows.UIElement.OpacityProperty) != System.Windows.DependencyProperty.UnsetValue)
                    dimmed.Add(id);
            bool ok = Check(sb, "inert: a pane naming no host 1.4.0 member builds none of its chrome, every row directly in its card (" +
                (chrome.Count == 0 ? "none" : string.Join(", ", chrome.ToArray())) + ")", chrome.Count == 0);
            ok &= Check(sb, "inert: ...and leaves the opacity of every row it does not grey untouched (" +
                (dimmed.Count == 0 ? "none touched" : string.Join(", ", dimmed.ToArray())) + ")", dimmed.Count == 0);
            ok &= Check(sb, "inert: WITNESS the one row its EnabledWhen greys is the one that is dimmed",
                !view.RowFor("sound").IsEnabled &&
                view.RowFor("sound").ReadLocalValue(System.Windows.UIElement.OpacityProperty) != System.Windows.DependencyProperty.UnsetValue);
            return ok;
        }

        private static DesktopAICompanion.Wpf.PaneView NewBuild(OptionsPane pane)
        {
            var view = new DesktopAICompanion.Wpf.PaneView(pane);
            view.Build();
            return view;
        }

        /// <summary>A rendered row's editor: the last child of the label-plus-editor DockPanel, or a Header's
        /// paragraph (the last child of its StackPanel). The row itself when it has one child.</summary>
        private static System.Windows.FrameworkElement EditorOf(System.Windows.FrameworkElement row)
        {
            var panel = row as System.Windows.Controls.Panel;
            if (panel == null || panel.Children.Count == 0) return row;
            return panel.Children[panel.Children.Count - 1] as System.Windows.FrameworkElement ?? row;
        }

        /// <summary>
        /// A built pane drawn the way the settings window draws it, under the dark or the light theme's own
        /// resources (<see cref="DesktopAICompanion.Wpf.WpfTheme.AddDarkResources"/>), at the default window's
        /// pane width, then read back as pixels. What an assertion on a property cannot see -- a template that
        /// paints its own state colours, an opacity, a colour set locally -- this can.
        /// </summary>
        private sealed class PaneRender
        {
            /// <summary>The pane area of the default 1050 DIP window, the width the mockups were drawn at.</summary>
            internal const double DefaultPaneWidth = 832;
            internal readonly System.Windows.Controls.Border Frame;
            private readonly System.Windows.Media.Imaging.RenderTargetBitmap _bitmap;
            private readonly byte[] _pixels;
            private readonly int _width, _height;
            private readonly double _background;

            /// <summary>
            /// True when no pixel of this render shows the frame's own background, which fills the whole frame: the
            /// RenderTargetBitmap came back blank, as it does while the Windows session is disconnected (N-codex-project-docs-02)
            /// and, it appears, while its Remote Desktop window is minimized. Every row then measures the same ink, live and
            /// greyed alike, so the pixel checks fail without anything having regressed; <see cref="PixelCheck"/> says so.
            /// </summary>
            internal readonly bool Blank;

            /// <param name="draw">False only for the self-test's own blank render: the bitmap is never drawn into, which is
            /// what a blank session hands back.</param>
            internal PaneRender(System.Windows.FrameworkElement content, bool dark, double width = DefaultPaneWidth, bool draw = true)
            {
                Frame = new System.Windows.Controls.Border
                {
                    Background = dark ? DesktopAICompanion.Wpf.WpfTheme.DarkBackground : System.Windows.Media.Brushes.White,
                    Child = content,
                };
                if (dark) DesktopAICompanion.Wpf.WpfTheme.AddDarkResources(Frame.Resources);
                else DesktopAICompanion.Wpf.WpfTheme.AddLightResources(Frame.Resources);
                Frame.Measure(new System.Windows.Size(width, double.PositiveInfinity));
                Frame.Arrange(new System.Windows.Rect(0, 0, width, Frame.DesiredSize.Height));
                Frame.UpdateLayout();
                _width = (int)Math.Ceiling(width);
                _height = (int)Math.Max(1, Math.Ceiling(Frame.DesiredSize.Height));
                _bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(_width, _height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                if (draw) _bitmap.Render(Frame);
                _pixels = new byte[_width * _height * 4];
                _bitmap.CopyPixels(_pixels, _width * 4, 0);
                var bg = ((System.Windows.Media.SolidColorBrush)Frame.Background).Color;
                _background = Luminance(bg.R, bg.G, bg.B);
                bool sawBackground = false;
                for (int i = 0; i + 3 < _pixels.Length && !sawBackground; i += 4)
                    sawBackground = _pixels[i] == bg.B && _pixels[i + 1] == bg.G && _pixels[i + 2] == bg.R && _pixels[i + 3] == bg.A;
                Blank = !sawBackground;
            }

            private static double Luminance(byte r, byte g, byte b) { return (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0; }

            internal System.Windows.Rect BoundsOf(System.Windows.FrameworkElement e)
            {
                if (e == null || !e.IsDescendantOf(Frame)) return System.Windows.Rect.Empty;
                return e.TransformToAncestor(Frame).TransformBounds(new System.Windows.Rect(e.RenderSize));
            }

            /// <summary>Every pixel's luminance inside the element's bounds, shrunk by <paramref name="inset"/> on
            /// each side. A button is read inset by 2: its bounds round outward onto one column of the page, which
            /// on a pale stock button read as caption contrast.</summary>
            private List<double> LuminancesIn(System.Windows.FrameworkElement e, double inset = 0)
            {
                var found = new List<double>();
                System.Windows.Rect r = BoundsOf(e);
                if (r.IsEmpty) return found;
                if (inset > 0 && r.Width > 2 * inset && r.Height > 2 * inset) r.Inflate(-inset, -inset);
                int x0 = Math.Max(0, (int)Math.Floor(r.X)), y0 = Math.Max(0, (int)Math.Floor(r.Y));
                int x1 = Math.Min(_width, (int)Math.Ceiling(r.Right)), y1 = Math.Min(_height, (int)Math.Ceiling(r.Bottom));
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        int i = (y * _width + x) * 4;
                        found.Add(Luminance(_pixels[i + 2], _pixels[i + 1], _pixels[i]));
                    }
                return found;
            }

            /// <summary>How far the most contrasting pixel inside the element is from the page behind it: the
            /// brightest ink on the dark theme, the darkest on the light one. 0 for an element that drew nothing
            /// or is not on this render.</summary>
            internal double Ink(System.Windows.FrameworkElement e)
            {
                double ink = 0;
                foreach (double l in LuminancesIn(e)) ink = Math.Max(ink, Math.Abs(l - _background));
                return ink;
            }

            /// <summary>How far the most contrasting pixel inside the element is from the element's own median:
            /// a button's caption against the button's fill, whatever colour that fill is.</summary>
            internal double Contrast(System.Windows.FrameworkElement e)
            {
                double median = Median(e), contrast = 0;
                if (median < 0) return 0;
                foreach (double l in LuminancesIn(e, 2)) contrast = Math.Max(contrast, Math.Abs(l - median));
                return contrast;
            }

            /// <summary>The element's median luminance: its fill, for anything bigger than its text.</summary>
            internal double Median(System.Windows.FrameworkElement e)
            {
                List<double> all = LuminancesIn(e, 2);
                if (all.Count == 0) return -1;
                all.Sort();
                return all[all.Count / 2];
            }

            /// <summary>Kept under TEMP for a person to look at; the numbers above are what the gate reads.</summary>
            internal void Save(string fileName)
            {
                try
                {
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(_bitmap));
                    using (var fs = File.Create(Path.Combine(Path.GetTempPath(), fileName))) enc.Save(fs);
                }
                catch (Exception) { }
            }
        }

        /// <summary>Pump this thread's dispatcher until <paramref name="done"/> holds or the deadline passes,
        /// for the pane's awaited continuations; false on the deadline, which the caller's check then reports.</summary>
        private static bool PumpUntil(Func<bool> done, int milliseconds)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!done())
            {
                if (clock.ElapsedMilliseconds > milliseconds) return false;
                PumpDispatcher();
                Thread.Sleep(5);
            }
            return true;
        }

        /// <summary>
        /// One Modules pane over a scratch install, for the Update all checks: its module folders, its staging
        /// root and its marker are throwaway paths; the live infos, the catalog, the downloads and the answers
        /// to the pane's questions are the test's, and every download and question is recorded in order.
        /// </summary>
        private sealed class ModulesPaneProbe
        {
            internal const string FailedCheck = "Downloaded content does not match the catalog's SHA-256.";
            internal const string FrameworkMissingText = "Could not load file or assembly 'System.IO.Compression.ZipFile, Version=10.0.0.0'.";
            internal const string StagedNote = "An update is staged and applies at the next restart.";

            internal readonly string ModulesRoot;
            internal readonly string StagingRoot;
            internal readonly string Marker;
            internal readonly string RemovalMarker;
            internal readonly Dictionary<string, string> RemovalNotices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Why a staged update was not applied at "this start", by folder: the UpdateNotices seam (N-audit-1201-F-V02).</summary>
            internal readonly Dictionary<string, string> UpdateNotices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, ModuleInfo> Loaded = new Dictionary<string, ModuleInfo>(StringComparer.OrdinalIgnoreCase);
            /// <summary>What the loader ADMITTED each folder's module with (N-audit-1201-F-C01): the AdmittedPermissionsOf seam's
            /// answers. Offer fills it with the installed copy's permissions; a case then changes the module's Info to stand for
            /// a set that grew after admission. A folder with no entry answers from its live Info, as every case before had it.</summary>
            internal readonly Dictionary<string, ModulePermissions> AdmittedPermissions = new Dictionary<string, ModulePermissions>(StringComparer.OrdinalIgnoreCase);
            /// <summary>The id each folder's module was admitted under, for the cases that set one: the AdmittedIdOf seam. A folder
            /// with no entry answers from its live Info's id (round 3), as AdmittedPermissions does from its permissions.</summary>
            internal readonly Dictionary<string, string> AdmittedIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Runs as each publication begins, before the shipped publication reads the removal marker (round 3): where a
            /// case stands for another copy of the app confirming an uninstall. Null otherwise.</summary>
            internal Action<string> BeforePublish;
            /// <summary>Runs as each new module's placement begins, before the shipped placement takes the removal marker's lease
            /// (round 6): where a case stands for another copy of the app putting a module in the folder. Null otherwise.</summary>
            internal Action<string> BeforePlacement;
            /// <summary>Runs after an Install's or Reinstall's last Reload and before its last listing, DiffNew's (the pane's
            /// BeforeInstallRedrawListing seam, modfix-1207 round 2): where a case refuses that one listing. Null otherwise.</summary>
            internal Action BeforeRedrawListing;
            /// <summary>Every folder whose update notice the pane let go of (N-audit-1201-F-V02), in order.</summary>
            internal readonly List<string> Superseded = new List<string>();
            internal readonly RemoteCatalog Catalog = new RemoteCatalog();
            /// <summary>Module ids, in the order their downloads began.</summary>
            internal readonly List<string> Downloads = new List<string>();
            /// <summary>The status line as each download began: the run's progress text.</summary>
            internal readonly List<string> DownloadStatus = new List<string>();
            /// <summary>Every question the pane asked, as "caption | text", in order.</summary>
            internal readonly List<string> Asked = new List<string>();
            /// <summary>How many downloads had begun when each question was asked.</summary>
            internal readonly List<int> DownloadsWhenAsked = new List<int>();
            /// <summary>Downloads the test completes itself; any other id is served at once.</summary>
            internal readonly Dictionary<string, TaskCompletionSource<byte[]>> Held =
                new Dictionary<string, TaskCompletionSource<byte[]>>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Ids whose download fails the catalog's hash check.</summary>
            internal readonly HashSet<string> Failing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Modules whose staging fails as a framework assembly that cannot be loaded (N-host-module-update-runtime-01).</summary>
            internal readonly HashSet<string> FrameworkMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>What the RuntimeFolderGone seam answers.</summary>
            internal bool RuntimeGone;
            /// <summary>(caption, text) to Yes; No to everything unless a case says otherwise.</summary>
            internal Func<string, string, bool> Answer = delegate { return false; };
            internal DesktopAICompanion.Wpf.ModulesPaneControl Pane;

            internal ModulesPaneProbe(string root, string name)
            {
                string home = Path.Combine(root, name);
                ModulesRoot = Path.Combine(home, "modules");
                StagingRoot = Path.Combine(home, "module-staging");
                Marker = Path.Combine(home, "pending-module-updates.txt");
                RemovalMarker = Path.Combine(home, "pending-module-removals.txt");
                Directory.CreateDirectory(ModulesRoot);
            }

            /// <summary>An update of <paramref name="id"/> staged before the pane is built: its payload in the
            /// staging folder and its id in the marker, which is what a declined restart leaves behind.</summary>
            internal void StageBeforeBuild(string id, string name, string version)
            {
                string staged = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareStagingDirectory(id, StagingRoot);
                File.WriteAllText(Path.Combine(staged, name + ".dll"), id + " " + version);
                DesktopAICompanion.Plugins.PendingModuleUpdates.MarkForUpdate(id, Marker);
            }

            /// <summary>An installed, loaded module at <paramref name="installed"/> and the catalog's entry for
            /// it at <paramref name="offered"/>, which is an update offer when it is the newer of the two.</summary>
            internal void Offer(string id, string name, string installed, string offered,
                ModulePermissions had = ModulePermissions.None, ModulePermissions wants = ModulePermissions.None,
                string minHostVersion = "")
            {
                string folder = Path.Combine(ModulesRoot, id);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, name + ".dll"), id + " " + installed);
                Loaded[id] = new ModuleInfo { Id = id, Name = name, Version = installed, Permissions = had };
                AdmittedPermissions[id] = had;   // the loader's admission of it, which a later change of its Info leaves alone
                Catalog.Modules.Add(new CatalogModule
                {
                    Id = id,
                    Name = name,
                    Version = offered,
                    Url = "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/modules-dist/" + id + ".zip",
                    Sha256 = new string('0', 64),
                    Bytes = 1,
                    Permissions = wants,
                    MinHostVersion = minHostVersion,
                });
            }

            /// <summary>A catalog module that is not installed, which the pane lists with an Install button.
            /// <paramref name="minHostVersion"/> is the catalog entry's, empty for none.</summary>
            internal void Available(string id, string name, string version, string minHostVersion = "")
            {
                Catalog.Modules.Add(new CatalogModule
                {
                    Id = id,
                    Name = name,
                    Version = version,
                    Url = "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/modules-dist/" + id + ".zip",
                    Sha256 = new string('0', 64),
                    Bytes = 1,
                    Permissions = ModulePermissions.None,
                    MinHostVersion = minHostVersion,
                });
            }

            /// <summary>When set, the LoadedInfo seam answers from these modules through the pane's own folder lookup
            /// (ModulesPaneControl.LoadedInfoIn, N-audit-1106-257) instead of from <see cref="Loaded"/> by id.</summary>
            internal IModule[] LoadedModules;

            internal void Build()
            {
                var seams = new DesktopAICompanion.Wpf.ModulesPaneSeams
                {
                    ModulesRoot = ModulesRoot,
                    StagingRoot = StagingRoot,
                    // An attempt's payload handed to "the next launch" (N-audit-1201-F-C04): the probe's marker and staging root.
                    // Round 3: the shipped publication whole, with the probe's own markers: conditional on the uninstall the
                    // press reviewed, which it cancels in the probe's removal marker, never the data folder's.
                    PublishStaged = delegate (string folder, string attempt, string reviewedRemoval)
                    {
                        if (BeforePublish != null) BeforePublish(folder);
                        DesktopAICompanion.Plugins.PendingModuleUpdates.PublishStaged(folder, attempt, reviewedRemoval, StagingRoot, Marker,
                            RemovalMarker, null);
                    },
                    RemovalRevisionOf = delegate (string folder)
                    {
                        return DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf(folder, RemovalMarker);
                    },
                    SupersedeUpdateNotice = delegate (string folder) { Superseded.Add(folder); UpdateNotices.Remove(folder); },
                    AdmittedPermissionsOf = delegate (string folder)
                    {
                        ModulePermissions admitted;
                        if (AdmittedPermissions.TryGetValue(folder, out admitted)) return admitted;
                        ModuleInfo info;
                        if (LoadedModules != null) info = DesktopAICompanion.Wpf.ModulesPaneControl.LoadedInfoIn(LoadedModules, folder);
                        else Loaded.TryGetValue(folder, out info);
                        return info != null ? info.Permissions : (ModulePermissions?)null;
                    },
                    // A folder with no entry answers from its live Info's id, as AdmittedPermissionsOf answers from its permissions
                    // (round 3: the sign-in row is bound to the admission, and the cases before it had a loaded module's Info id).
                    AdmittedIdOf = delegate (string folder)
                    {
                        string admitted;
                        if (AdmittedIds.TryGetValue(folder, out admitted)) return admitted;
                        ModuleInfo info;
                        if (LoadedModules != null) info = DesktopAICompanion.Wpf.ModulesPaneControl.LoadedInfoIn(LoadedModules, folder);
                        else Loaded.TryGetValue(folder, out info);
                        return info != null ? info.Id : null;
                    },
                    // The uninstall's marker (N-audit-1201-F-C04): the probe's own, never the data folder's.
                    MarkForRemoval = delegate (string folder, string admitted)
                    {
                        DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval(folder, admitted, RemovalMarker);
                    },
                    UpdateNotices = () => UpdateNotices,
                    BeforeInstallRedrawListing = () => { Action before = BeforeRedrawListing; if (before != null) before(); },
                    IsStaged = delegate (string id) { return DesktopAICompanion.Plugins.PendingModuleUpdates.IsStaged(id, Marker, StagingRoot); },
                    IsBeingRemoved = delegate (string id) { return DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked(id, RemovalMarker); },
                    RemovalNotices = () => RemovalNotices,
                    // A new module's placement, conditional on the uninstall the press reviewed (round 4) and, for a reinstall, on
                    // something to replace (round 5): the probe's removal marker.
                    InstallUnlessRemovedSince = delegate (string folder, string reviewed, bool replacing, Action place)
                    {
                        if (BeforePlacement != null) BeforePlacement(folder);
                        DesktopAICompanion.Plugins.PendingModuleRemovals.InstallUnlessRemovedSince(folder, reviewed, replacing, RemovalMarker, place);
                    },
                    LoadedInfo = delegate (string id)
                    {
                        if (LoadedModules != null) return DesktopAICompanion.Wpf.ModulesPaneControl.LoadedInfoIn(LoadedModules, id);
                        ModuleInfo info; return Loaded.TryGetValue(id, out info) ? info : null;
                    },
                    DownloadVerified = Serve,
                    RuntimeFolderGone = delegate { return RuntimeGone; },
                    AskYesNo = delegate (string text, string caption, System.Windows.MessageBoxImage icon)
                    {
                        Asked.Add(caption + " | " + text);
                        DownloadsWhenAsked.Add(Downloads.Count);
                        return Answer(caption, text);
                    },
                    CountsAsLoaded = true,
                    // The problem panel's Try again (feature/catalog-insight): the test's answer to a check-now, and
                    // never the network; Copy details lands in Copied, never on the real clipboard.
                    RefreshCatalog = delegate (CancellationToken token)
                    {
                        Refreshes++;
                        return Refresh != null ? Refresh() : Task.FromResult(Catalog);
                    },
                    CopyText = delegate (string text) { Copied.Add(text); },
                    // The shared Claude Code sign-in's grants (host 1.8.0): in memory, never the data folder's file.
                    SignInGranted = delegate (string id)
                    {
                        if (GrantsUnreadable) return null;
                        return Granted.Contains(id);
                    },
                    SetSignInGrant = delegate (string id, bool allowed)
                    {
                        GrantCalls.Add(id + "=" + (allowed ? "allow" : "revoke") + " after " + Downloads.Count + " downloads");
                        if (allowed) Granted.Add(id); else Granted.Remove(id);
                        return true;
                    },
                    // Why a module on disk did not load (2026-11-02): only the ids FailedToLoad named, never the running host's.
                    LoadFailure = delegate (string id)
                    {
                        DesktopAICompanion.Plugins.ModuleLoadFailure failure;
                        return Failures.TryGetValue(id, out failure) ? failure : null;
                    },
                };
                Seams = seams;
                Pane = new DesktopAICompanion.Wpf.ModulesPaneControl(seams);
                Pane.ShowCatalog(Catalog);
            }

            /// <summary>The seams the pane was built over. A case clears CountsAsLoaded on it to stand for the pane having
            /// gone away (a headless pane is never Loaded, so the pane's IsUp is then false), N-audit-1106-252.</summary>
            internal DesktopAICompanion.Wpf.ModulesPaneSeams Seams;
            /// <summary>The token each download was handed, in the order the downloads began.</summary>
            internal readonly List<CancellationToken> Tokens = new List<CancellationToken>();

            /// <summary>The module ids allowed the shared Claude Code sign-in, and each Allow or Revoke the pane recorded.</summary>
            internal readonly HashSet<string> Granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly List<string> GrantCalls = new List<string>();
            /// <summary>The grants record held by another program or damaged: the seam answers null, no answer either way.</summary>
            internal bool GrantsUnreadable;

            /// <summary>What a check-now returns, when a case sets it; the probe's own catalog otherwise.</summary>
            internal Func<Task<RemoteCatalog>> Refresh;
            internal int Refreshes;
            internal readonly List<string> Copied = new List<string>();

            /// <summary>The modules on disk that did not load, by id: the LoadFailure seam's answers.</summary>
            internal readonly Dictionary<string, DesktopAICompanion.Plugins.ModuleLoadFailure> Failures =
                new Dictionary<string, DesktopAICompanion.Plugins.ModuleLoadFailure>(StringComparer.OrdinalIgnoreCase);

            /// <summary>A module on disk that failed to load for a reason a reinstall can fix (not NeedsNewerHost), with
            /// the catalog's entry at <paramref name="offered"/> to reinstall from: the row offers "Reinstall v&lt;offered&gt;",
            /// held when the entry's <paramref name="minHostVersion"/> is one this host cannot satisfy (N-audit-1106-259).</summary>
            internal void FailedToLoad(string id, string name, string offered, string reason, string minHostVersion = "")
            {
                string folder = Path.Combine(ModulesRoot, id);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, name + ".dll"), id + " damaged");
                Failures[id] = new DesktopAICompanion.Plugins.ModuleLoadFailure { Id = id, Reason = reason, NeedsNewerHost = false };
                Available(id, name, offered, minHostVersion);
            }

            /// <summary>An installed, loaded module with NO catalog entry: the shape of a module whose entry the
            /// catalog read refused.</summary>
            internal void Installed(string id, string name, string version)
            {
                string folder = Path.Combine(ModulesRoot, id);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, name + ".dll"), id + " " + version);
                Loaded[id] = new ModuleInfo { Id = id, Name = name, Version = version, Permissions = ModulePermissions.None };
            }

            /// <summary>Every TextBlock's text inside the problem panel, in order; empty while it is hidden.</summary>
            internal List<string> PanelTexts()
            {
                var texts = new List<string>();
                if (Pane.ProblemPanel == null) return texts;
                var blocks = new List<System.Windows.Controls.TextBlock>();
                CollectAll(Pane.ProblemPanel, blocks);
                foreach (System.Windows.Controls.TextBlock block in blocks) texts.Add(block.Text ?? "");
                return texts;
            }

            /// <summary>The panel's value for <paramref name="label"/>: the TextBlock after the label's own.</summary>
            internal string PanelRow(string label)
            {
                List<string> texts = PanelTexts();
                for (int i = 0; i + 1 < texts.Count; i++)
                    if (texts[i] == label) return texts[i + 1];
                return "<no " + label + " row>";
            }

            internal System.Windows.Controls.Button PanelButton(string caption)
            {
                if (Pane.ProblemPanel == null) return null;
                var found = new List<System.Windows.Controls.Button>();
                CollectAll(Pane.ProblemPanel, found);
                return Find(found, caption);
            }

            private Task<byte[]> Serve(CatalogModule module, CancellationToken token)
            {
                Downloads.Add(module.Id);
                Tokens.Add(token);
                DownloadStatus.Add(Pane != null ? Pane.StatusText : "");
                if (Failing.Contains(module.Id))
                    return Task.FromException<byte[]>(new InvalidDataException(FailedCheck));
                if (FrameworkMissing.Contains(module.Id))
                    return Task.FromException<byte[]>(new FileNotFoundException(FrameworkMissingText,
                        "System.IO.Compression.ZipFile, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089"));
                TaskCompletionSource<byte[]> held;
                if (Held.TryGetValue(module.Id, out held)) return held.Task;
                return Task.FromResult(Payload(module));
            }

            /// <summary>A module zip holding one file, "&lt;Name&gt;.dll", whose text names the id and version.</summary>
            internal static byte[] Payload(CatalogModule module)
            {
                using (var buffer = new MemoryStream())
                {
                    using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                    using (var writer = new StreamWriter(zip.CreateEntry(module.Name + ".dll").Open()))
                        writer.Write(module.Id + " " + module.Version);
                    return buffer.ToArray();
                }
            }

            internal List<System.Windows.Controls.Button> Buttons()
            {
                var found = new List<System.Windows.Controls.Button>();
                CollectAll(Pane, found);
                return found;
            }

            /// <summary>Whether the staged copy of <paramref name="id"/> holds exactly the offered build.</summary>
            internal bool StagedHolds(string id, string name, string version)
            {
                string file = Path.Combine(StagingRoot, id + ".staged", name + ".dll");
                try { return File.Exists(file) && File.ReadAllText(file) == id + " " + version; }
                catch { return false; }
            }

            internal string[] MarkedIds()
            {
                try { return File.Exists(Marker) ? File.ReadAllLines(Marker) : new string[0]; }
                catch { return new string[0]; }
            }

            internal bool MarkedAre(params string[] ids)
            {
                var marked = new HashSet<string>(MarkedIds(), StringComparer.OrdinalIgnoreCase);
                if (marked.Count != ids.Length) return false;
                foreach (string id in ids) if (!marked.Contains(id)) return false;
                return true;
            }

            internal int RestartQuestions()
            {
                int count = 0;
                foreach (string question in Asked)
                    if (question.StartsWith("Restart required | ", StringComparison.Ordinal)) count++;
                return count;
            }

            /// <summary>The questions that were consents ("Update &lt;name&gt;?"), not the restart.</summary>
            internal int ConsentQuestions()
            {
                int count = 0;
                foreach (string question in Asked)
                    if (question.StartsWith("Update ", StringComparison.Ordinal)) count++;
                return count;
            }

            internal string Describe()
            {
                return "downloads " + string.Join(",", Downloads.ToArray()) +
                       "; marked " + string.Join(",", MarkedIds()) +
                       "; questions " + Asked.Count + " (restart " + RestartQuestions() + ")";
            }

            /// <summary>The Update all button when it is SHOWN; it stays in the footer, collapsed, otherwise.</summary>
            internal static System.Windows.Controls.Button UpdateAll(List<System.Windows.Controls.Button> buttons)
            {
                foreach (System.Windows.Controls.Button b in buttons)
                    if (IsUpdateAll(b) && b.Visibility == System.Windows.Visibility.Visible) return b;
                return null;
            }

            internal static int CountUpdateAll(List<System.Windows.Controls.Button> buttons)
            {
                int count = 0;
                foreach (System.Windows.Controls.Button b in buttons)
                    if (IsUpdateAll(b) && b.Visibility == System.Windows.Visibility.Visible) count++;
                return count;
            }

            private static bool IsUpdateAll(System.Windows.Controls.Button b)
            {
                return (b.Content as string ?? "").StartsWith("Update all", StringComparison.Ordinal);
            }

            /// <summary>The buttons a user can see.</summary>
            internal static List<System.Windows.Controls.Button> Visible(List<System.Windows.Controls.Button> buttons)
            {
                var found = new List<System.Windows.Controls.Button>();
                foreach (System.Windows.Controls.Button b in buttons)
                    if (b.Visibility == System.Windows.Visibility.Visible) found.Add(b);
                return found;
            }

            /// <summary>How many TextBlocks in the pane read exactly <paramref name="text"/>.</summary>
            internal int CountText(string text)
            {
                var blocks = new List<System.Windows.Controls.TextBlock>();
                CollectAll(Pane, blocks);
                int count = 0;
                foreach (System.Windows.Controls.TextBlock block in blocks)
                    if (block.Text == text) count++;
                return count;
            }

            internal static System.Windows.Controls.Button Find(List<System.Windows.Controls.Button> buttons, string caption)
            {
                foreach (System.Windows.Controls.Button b in buttons)
                    if ((b.Content as string) == caption) return b;
                return null;
            }

            /// <summary>The buttons whose IsEnabled is <paramref name="enabled"/>.</summary>
            internal static List<System.Windows.Controls.Button> Enabled(List<System.Windows.Controls.Button> buttons, bool enabled)
            {
                var found = new List<System.Windows.Controls.Button>();
                foreach (System.Windows.Controls.Button b in buttons)
                    if (b.IsEnabled == enabled) found.Add(b);
                return found;
            }

            internal static string Captions(List<System.Windows.Controls.Button> buttons)
            {
                var captions = new List<string>();
                foreach (System.Windows.Controls.Button b in buttons) captions.Add(b.Content as string ?? "?");
                return captions.Count == 0 ? "none" : string.Join(", ", captions.ToArray());
            }

            /// <summary>Whether <paramref name="button"/> sits in the footer's button row straight after the
            /// "Check for modules online" button.</summary>
            internal static bool SitsBesideCheck(System.Windows.Controls.Button button)
            {
                var panel = button.Parent as System.Windows.Controls.StackPanel;
                if (panel == null || panel.Orientation != System.Windows.Controls.Orientation.Horizontal) return false;
                int at = panel.Children.IndexOf(button);
                var before = at > 0 ? panel.Children[at - 1] as System.Windows.Controls.Button : null;
                return before != null && (before.Content as string) == "Check for modules online";
            }

            /// <summary>Click it the way WPF would; nothing when there is no such button (the check then says so).</summary>
            internal static void Press(System.Windows.Controls.Button button)
            {
                if (button != null)
                    button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
        }

        // Run everything queued on this thread's dispatcher at Normal priority or above. The awaited
        // continuation of a pane action is posted there, and a headless self-test has no message loop
        // of its own; a Background-priority Invoke pumps a nested loop until the queue ahead of it drains.
        private static void PumpDispatcher()
        {
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                System.Windows.Threading.DispatcherPriority.Background, new Action(delegate { }));
        }

        // Build() returns an un-rendered tree, so the visual tree does not exist yet; walk the LOGICAL tree,
        // which is populated at construction time.
        private static void CollectExpanders(System.Windows.DependencyObject node, List<System.Windows.Controls.Expander> found)
        {
            if (node == null) return;
            var exp = node as System.Windows.Controls.Expander;
            if (exp != null) { found.Add(exp); return; }   // groups never nest
            foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(node))
                CollectExpanders(child as System.Windows.DependencyObject, found);
        }

        // Unlike the two collectors above, this keeps descending PAST a hit: a radio group sits inside a
        // row that also carries the field label, and a pane has several cards each holding several of
        // whatever is being looked for.
        private static void CollectAll<T>(System.Windows.DependencyObject node, List<T> found) where T : class
        {
            if (node == null) return;
            var hit = node as T;
            if (hit != null) found.Add(hit);
            foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(node))
                CollectAll<T>(child as System.Windows.DependencyObject, found);
        }

        // A schema group renders as a Border wrapping a StackPanel whose first TextBlock is the group
        // heading, which is the only thing naming a card once it has been laid out.
        private static string CardTitle(System.Windows.Controls.Border card)
        {
            var panel = card == null ? null : card.Child as System.Windows.Controls.Panel;
            if (panel == null) return "";
            foreach (System.Windows.UIElement child in panel.Children)
            {
                var tb = child as System.Windows.Controls.TextBlock;
                if (tb != null) return tb.Text ?? "";
            }
            return "";
        }

        // An action row is a DockPanel holding the button and its status line. That status line is the
        // only channel a RevealsPath refusal is ever reported through, so it is what has to be read.
        private static System.Windows.Controls.TextBlock StatusOf(System.Windows.Controls.Button button)
        {
            var panel = button == null ? null : button.Parent as System.Windows.Controls.Panel;
            if (panel == null) return null;
            foreach (System.Windows.UIElement child in panel.Children)
            {
                var tb = child as System.Windows.Controls.TextBlock;
                if (tb != null) return tb;
            }
            return null;
        }

        private static void CollectCheckBoxes(System.Windows.DependencyObject node, List<System.Windows.Controls.CheckBox> found)
        {
            if (node == null) return;
            var cb = node as System.Windows.Controls.CheckBox;
            if (cb != null) { found.Add(cb); return; }
            foreach (object child in System.Windows.LogicalTreeHelper.GetChildren(node))
                CollectCheckBoxes(child as System.Windows.DependencyObject, found);
        }

        private static string HeaderText(System.Windows.Controls.Expander e)
        {
            var panel = e.Header as System.Windows.Controls.Panel;
            if (panel == null) return "";
            foreach (System.Windows.UIElement child in panel.Children)
            {
                var tb = child as System.Windows.Controls.TextBlock;
                if (tb != null) return tb.Text ?? "";
            }
            return "";
        }

        private static System.Windows.Controls.CheckBox HeaderCheck(System.Windows.Controls.Expander e)
        {
            var panel = e.Header as System.Windows.Controls.Panel;
            if (panel == null) return null;
            foreach (System.Windows.UIElement child in panel.Children)
            {
                var cb = child as System.Windows.Controls.CheckBox;
                if (cb != null) return cb;
            }
            return null;
        }

        // ================= lane feature/pane-rebuild: a pane rebuild keeps the user's place =================

        /// <summary>
        /// What a rebuild of the pane on screen carries across (host 1.5.0), driven through a REAL settings window,
        /// never shown, laid out by hand: the pane's scroll offset over all three rebuilds (N-rem-cloud-01), a secret
        /// typed and not applied (N-cli-token-04), and Apply staying lit for the edits a rebuild carried. The window is
        /// the host on purpose. The rebuilding hosts above record the unsaved-edit signal with no generation guard, and
        /// they passed while the window's own guard declined that signal and left Apply grey.
        /// </summary>
        private static bool PaneRebuildKeepsPlace(StringBuilder sb)
        {
            bool ok = true;
            try
            {
                ok &= RebuildKeepsScrollOffset(sb);
                ok &= RebuildKeepsTypedSecret(sb);
                ok &= RebuildKeepsApplyLit(sb);
                ok &= LiveInfoKeepsEdits(sb);
                ok &= LiveInfoPendingAndLifetime(sb);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the pane-rebuild probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            return ok;
        }

        private const string RefreshCloudModels = "Refresh cloud models";
        private const string ValidateTheKey = "Validate the key";
        private const string ShowFewerCards = "Show fewer cards";
        private const string SavedSecretHint = "A value is saved. Leave blank to keep it.";
        private const string TypedKey = "sk-typed-and-not-applied";
        /// <summary>Where the scroll tests put the pane: well inside the probe pane's scrollable height.</summary>
        private const double ReadingPlace = 400;

        /// <summary>What the tall probe pane's module holds: whether its key is saved, and what its last Save was
        /// handed.</summary>
        private sealed class TallPaneModule
        {
            public bool KeySaved;
            public Dictionary<string, string> LastSave;
        }

        /// <summary>
        /// A pane far taller than the window, shaped like the cloud-provider cards both defects were found in: a
        /// ReloadOnChange dropdown and an Info row first (the Info row makes Apply refresh the pane), sixteen cards of
        /// five text rows, and LAST, low in the pane, a card holding two secrets (the key never saved, the token saved)
        /// and three ReloadPaneAfter actions: one that writes nothing, one that saves the typed key the way a Validate
        /// that proves a key does, and one that cuts the pane down to six cards.
        /// </summary>
        private static OptionsPane TallPane(TallPaneModule module)
        {
            var full = new List<SettingField>
            {
                new SettingField { Id = "pet", Label = "Pet", Kind = SettingKind.Enum, Options = new[] { "cat", "dog" }, Group = "Card 00", ReloadOnChange = true },
                new SettingField { Id = "status", Label = "Status", Kind = SettingKind.Info, Group = "Card 00" },
            };
            for (int c = 1; c <= 16; c++)
                for (int r = 1; r <= 5; r++)
                    full.Add(new SettingField { Id = "t" + c + "_" + r, Label = "Row " + r, Kind = SettingKind.Text, Group = "Card " + c.ToString("00") });
            full.Add(new SettingField { Id = "key", Label = "API key", Kind = SettingKind.Secret, Group = "Cloud provider" });
            full.Add(new SettingField { Id = "token", Label = "Sign-in token", Kind = SettingKind.Secret, Group = "Cloud provider" });
            // Cards 00 to 06 and the secrets' card: still taller than the window, by less than the reading place.
            List<SettingField> fewer = full.FindAll(delegate(SettingField f)
            {
                return f.Group == "Cloud provider" || string.CompareOrdinal(f.Group, "Card 06") <= 0;
            });
            var pane = new OptionsPane { Title = "Tall", Schema = full };
            pane.Load = delegate
            {
                var values = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { "pet", "cat" }, { "status", "Idle." }, { "key", module.KeySaved ? "set" : "" }, { "token", "set" },
                };
                foreach (SettingField f in full) if (f.Kind == SettingKind.Text) values[f.Id] = "stored";
                return values;
            };
            pane.Save = delegate(IReadOnlyDictionary<string, string> v)
            {
                module.LastSave = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in v) module.LastSave[kv.Key] = kv.Value;
                string typed;
                if (v.TryGetValue("key", out typed) && !string.IsNullOrEmpty(typed)) module.KeySaved = true;
                return true;
            };
            pane.Actions = new[]
            {
                new PaneAction { Label = RefreshCloudModels, Group = "Cloud provider", ReloadPaneAfter = true,
                    InvokeAsync = delegate { return Task.FromResult("✓ lists 2 models"); } },
                new PaneAction { Label = ValidateTheKey, Group = "Cloud provider", ReloadPaneAfter = true,
                    InvokeWithPendingAsync = delegate(IReadOnlyDictionary<string, string> onScreen)
                    {
                        string typed;
                        if (onScreen != null && onScreen.TryGetValue("key", out typed) && !string.IsNullOrEmpty(typed)) module.KeySaved = true;
                        return Task.FromResult("✓ the provider answered with this key, so it is saved");
                    } },
                new PaneAction { Label = ShowFewerCards, Group = "Cloud provider", ReloadPaneAfter = true,
                    InvokeAsync = delegate { pane.Schema = fewer; return Task.FromResult("✓ fewer cards"); } },
            };
            return pane;
        }

        /// <summary>The window's other pane: somewhere for the nav to go, with an Apply of its own.</summary>
        private static OptionsPane ElsewherePane()
        {
            return new OptionsPane
            {
                Title = "Elsewhere",
                Schema = new[] { new SettingField { Id = "n", Label = "Note", Kind = SettingKind.Text } },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "n", "x" } }; },
                Save = delegate { return true; },
            };
        }

        /// <summary>
        /// A real settings window, never shown, laid out by hand at a fixed size so the pane's ScrollViewer has an
        /// extent to scroll. Until the window is shown its content grid has no visual parent, so it lays out as a
        /// root; a rebuild replaces the pane's content, and the next <see cref="Layout"/> lays the new one out, as the
        /// dispatcher's layout pass does on screen.
        /// </summary>
        private sealed class LaidOutWindow
        {
            private const double Width = 1050, Height = 600;
            internal readonly DesktopAICompanion.Wpf.OptionsWindow Window;
            private readonly System.Windows.FrameworkElement _grid;

            internal LaidOutWindow(params OptionsPane[] panes) : this(SchemaPanes(panes)) { }

            /// <summary>A window over any shell panes, the host's own custom ones included (lane feature/host-options).</summary>
            internal LaidOutWindow(List<DesktopAICompanion.Wpf.ShellPane> shell)
            {
                Window = new DesktopAICompanion.Wpf.OptionsWindow(shell);
                _grid = Window.Content as System.Windows.FrameworkElement;
                Layout();
            }

            private static List<DesktopAICompanion.Wpf.ShellPane> SchemaPanes(OptionsPane[] panes)
            {
                var shell = new List<DesktopAICompanion.Wpf.ShellPane>();
                foreach (OptionsPane p in panes) shell.Add(new DesktopAICompanion.Wpf.SchemaShellPane(p));
                return shell;
            }

            /// <summary>The window's content grid: the nav, the pane on screen and the footer, laid out as a root.</summary>
            internal System.Windows.FrameworkElement Root { get { return _grid; } }

            internal void Layout()
            {
                if (_grid == null) return;
                _grid.Measure(new System.Windows.Size(Width, Height));
                _grid.Arrange(new System.Windows.Rect(0, 0, Width, Height));
                _grid.UpdateLayout();
            }

            internal System.Windows.Controls.ScrollViewer Scroller
            {
                get { return Window.CurrentContent as System.Windows.Controls.ScrollViewer; }
            }

            /// <summary>The pane's vertical offset; -1 when the content area holds no ScrollViewer.</summary>
            internal double Offset { get { return Scroller != null ? Scroller.VerticalOffset : -1; } }

            internal void ScrollTo(double offset)
            {
                if (Scroller != null) Scroller.ScrollToVerticalOffset(offset);
                Layout();
            }

            internal List<T> InPane<T>() where T : class
            {
                var found = new List<T>();
                CollectAll(Window.CurrentContent as System.Windows.DependencyObject, found);
                return found;
            }

            private System.Windows.Controls.Button Button(string caption)
            {
                return InPane<System.Windows.Controls.Button>().Find(delegate(System.Windows.Controls.Button b) { return (b.Content as string) == caption; });
            }

            /// <summary>Press the pane's button captioned <paramref name="caption"/>, then lay the window out.</summary>
            internal void Press(string caption)
            {
                System.Windows.Controls.Button b = Button(caption);
                if (b != null) b.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Layout();
            }

            internal string StatusOf(string caption)
            {
                System.Windows.Controls.TextBlock status = WpfOptionsSelfTest.StatusOf(Button(caption));
                return status != null ? (status.Text ?? "") : "<no row>";
            }

            /// <summary>Pick <paramref name="item"/> in the pane's first dropdown (the ReloadOnChange one), then lay out.</summary>
            internal void Choose(string item)
            {
                List<System.Windows.Controls.ComboBox> combos = InPane<System.Windows.Controls.ComboBox>();
                if (combos.Count > 0) combos[0].SelectedItem = item;
                Layout();
            }

            /// <summary>The pane's <paramref name="index"/>th secret box: 0 is the key, 1 the token.</summary>
            internal System.Windows.Controls.PasswordBox Secret(int index)
            {
                List<System.Windows.Controls.PasswordBox> boxes = InPane<System.Windows.Controls.PasswordBox>();
                return index < boxes.Count ? boxes[index] : null;
            }

            internal System.Windows.Controls.TextBox TextRow(int index)
            {
                List<System.Windows.Controls.TextBox> boxes = InPane<System.Windows.Controls.TextBox>();
                return index < boxes.Count ? boxes[index] : null;
            }

            /// <summary>Press the window's own Apply, then lay out.</summary>
            internal void Apply()
            {
                var buttons = new List<System.Windows.Controls.Button>();
                CollectAll(Window, buttons);
                System.Windows.Controls.Button apply = buttons.Find(delegate(System.Windows.Controls.Button b) { return (b.Content as string) == "_Apply"; });
                if (apply != null) apply.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Layout();
            }
        }

        /// <summary>Within a pixel, the tolerance the brief sets.</summary>
        private static bool WithinAPixel(double actual, double expected) { return Math.Abs(actual - expected) <= 1.0; }

        private static string Dips(double value) { return value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture); }

        /// <summary>
        /// N-rem-cloud-01: the pane keeps its vertical offset, within a pixel, across a ReloadPaneAfter action, a
        /// ReloadOnChange cascade and the refresh after Apply; a place below the end of a pane that came back shorter
        /// lands at its new bottom; and the same pane opened fresh from the nav starts at its top.
        /// </summary>
        private static bool RebuildKeepsScrollOffset(StringBuilder sb)
        {
            bool ok = true;
            var module = new TallPaneModule();
            var probe = new LaidOutWindow(TallPane(module), ElsewherePane());
            double opened = probe.Offset;
            double scrollable = probe.Scroller != null ? probe.Scroller.ScrollableHeight : 0;
            probe.ScrollTo(ReadingPlace);
            ok &= Check(sb, "pane-rebuild: WITNESS the probe pane is taller than the window, opens at its top and scrolls to a place (scrollable " +
                Dips(scrollable) + ", opened at " + Dips(opened) + ", now at " + Dips(probe.Offset) + ")",
                scrollable > ReadingPlace + 100 && WithinAPixel(opened, 0) && WithinAPixel(probe.Offset, ReadingPlace));

            // (a) A ReloadPaneAfter action, in the last card.
            object beforeAction = probe.Window.CurrentContent;
            probe.Press(RefreshCloudModels);
            ok &= Check(sb, "pane-rebuild: a ReloadPaneAfter rebuild keeps the pane's scroll offset (at " + Dips(probe.Offset) + " of " +
                Dips(ReadingPlace) + ")",
                !ReferenceEquals(beforeAction, probe.Window.CurrentContent) && WithinAPixel(probe.Offset, ReadingPlace) &&
                probe.StatusOf(RefreshCloudModels) == "✓ lists 2 models");

            // (b) A ReloadOnChange cascade.
            probe.ScrollTo(ReadingPlace);
            object beforeCascade = probe.Window.CurrentContent;
            probe.Choose("dog");
            ok &= Check(sb, "pane-rebuild: a ReloadOnChange cascade keeps the pane's scroll offset (at " + Dips(probe.Offset) + " of " +
                Dips(ReadingPlace) + ")",
                !ReferenceEquals(beforeCascade, probe.Window.CurrentContent) && WithinAPixel(probe.Offset, ReadingPlace));

            // (c) The window's refresh after Apply, which the Info row asks for.
            probe.ScrollTo(ReadingPlace);
            object beforeApply = probe.Window.CurrentContent;
            probe.Apply();
            ok &= Check(sb, "pane-rebuild: the refresh after Apply keeps the pane's scroll offset (at " + Dips(probe.Offset) + " of " +
                Dips(ReadingPlace) + ")",
                module.LastSave != null && !ReferenceEquals(beforeApply, probe.Window.CurrentContent) &&
                WithinAPixel(probe.Offset, ReadingPlace));

            // WITNESS: the same pane opened fresh from the nav starts at its top, however far it was scrolled.
            probe.ScrollTo(ReadingPlace);
            bool scrolledAway = WithinAPixel(probe.Offset, ReadingPlace);
            bool left = probe.Window.ShowPane("Elsewhere", true);
            probe.Layout();
            bool back = probe.Window.ShowPane("Tall");
            probe.Layout();
            ok &= Check(sb, "pane-rebuild: WITNESS the same pane opened fresh from the nav starts at its top (at " + Dips(probe.Offset) + ")",
                scrolledAway && left && back && probe.Window.CurrentPaneTitle == "Tall" && WithinAPixel(probe.Offset, 0) &&
                !DesktopAICompanion.Wpf.PaneView.ViewStateIsStashed);

            // The clamp to the new scrollable height: a rebuild that comes back shorter than the place it carries.
            probe.ScrollTo(ReadingPlace);
            probe.Press(ShowFewerCards);
            double shortBottom = probe.Scroller != null ? probe.Scroller.ScrollableHeight : -1;
            ok &= Check(sb, "pane-rebuild: a place below the end of a pane that came back shorter lands at its new bottom (at " +
                Dips(probe.Offset) + ", bottom " + Dips(shortBottom) + ")",
                shortBottom > 0 && shortBottom < ReadingPlace - 1 && WithinAPixel(probe.Offset, shortBottom));
            return ok;
        }

        /// <summary>
        /// N-cli-token-04: a secret typed and not applied is back in its box after a rebuild that did not write it, and
        /// it is still an EDIT (Apply lit, kept by a second rebuild, saved by Apply); a secret nobody typed stays an
        /// empty box under its hint; a rebuild after an action that wrote the secret shows the module's answer, not the
        /// typed text; and a ReloadOnChange cascade on a Load-only pane carries a typed secret too.
        /// </summary>
        private static bool RebuildKeepsTypedSecret(StringBuilder sb)
        {
            bool ok = true;
            var module = new TallPaneModule();
            var probe = new LaidOutWindow(TallPane(module), ElsewherePane());
            System.Windows.Controls.PasswordBox key = probe.Secret(0), token = probe.Secret(1);
            ok &= Check(sb, "pane-rebuild: WITNESS the probe's secrets open empty, the saved token under the saved-value hint and the unsaved key with none",
                key != null && token != null && key.Password == "" && token.Password == "" && key.ToolTip == null &&
                (token.ToolTip as string) == SavedSecretHint);
            if (key == null || token == null) return false;

            key.Password = TypedKey;
            probe.Press(RefreshCloudModels);
            System.Windows.Controls.PasswordBox keyAfter = probe.Secret(0), tokenAfter = probe.Secret(1);
            ok &= Check(sb, "pane-rebuild: a secret typed and not applied is back in its box after a ReloadPaneAfter rebuild that did not write it",
                keyAfter != null && !ReferenceEquals(key, keyAfter) && keyAfter.Password == TypedKey);
            ok &= Check(sb, "pane-rebuild: ...without the saved-value hint, since nothing is saved for it yet",
                keyAfter != null && keyAfter.ToolTip == null);
            ok &= Check(sb, "pane-rebuild: ...and Apply stays lit for it", probe.Window.IsDirty);
            ok &= Check(sb, "pane-rebuild: WITNESS a secret nobody typed is still an empty box after the same rebuild, its saved value only the hint",
                tokenAfter != null && tokenAfter.Password == "" && (tokenAfter.ToolTip as string) == SavedSecretHint);

            probe.Press(RefreshCloudModels);
            ok &= Check(sb, "pane-rebuild: a second ReloadPaneAfter rebuild keeps the refilled secret, so it is still read as an edit",
                probe.Secret(0) != null && probe.Secret(0).Password == TypedKey && probe.Window.IsDirty);

            probe.Apply();
            string savedKey;
            ok &= Check(sb, "pane-rebuild: Apply saves the secret the rebuilds carried, and not the one nobody typed",
                module.LastSave != null && module.LastSave.TryGetValue("key", out savedKey) && savedKey == TypedKey &&
                !module.LastSave.ContainsKey("token"));
            ok &= Check(sb, "pane-rebuild: WITNESS once saved, the secret's box is empty again under the hint, never filled from storage",
                probe.Secret(0) != null && probe.Secret(0).Password == "" && (probe.Secret(0).ToolTip as string) == SavedSecretHint &&
                !probe.Window.IsDirty);

            // A ReloadOnChange cascade on this Load-only pane puts the screen back over Load, the typed secret with it.
            var cascade = new LaidOutWindow(TallPane(new TallPaneModule()), ElsewherePane());
            if (cascade.Secret(0) != null) cascade.Secret(0).Password = TypedKey;
            cascade.Choose("dog");
            ok &= Check(sb, "pane-rebuild: a secret typed and not applied is back in its box after a ReloadOnChange cascade",
                cascade.Secret(0) != null && cascade.Secret(0).Password == TypedKey && cascade.Window.IsDirty);

            // An action that WROTE the secret: the module's answer wins, as the merge decides per field.
            var provedModule = new TallPaneModule();
            var proved = new LaidOutWindow(TallPane(provedModule), ElsewherePane());
            if (proved.Secret(0) != null) proved.Secret(0).Password = TypedKey;
            proved.Press(ValidateTheKey);
            ok &= Check(sb, "pane-rebuild: a rebuild after an action that wrote the secret shows the written value's hint, not the typed text",
                provedModule.KeySaved && proved.Secret(0) != null && proved.Secret(0).Password == "" &&
                (proved.Secret(0).ToolTip as string) == SavedSecretHint && proved.StatusOf(ValidateTheKey).StartsWith("✓"));
            return ok;
        }

        /// <summary>
        /// Apply stays lit for the edits a rebuild carried, in the real window: after a ReloadPaneAfter action over an
        /// unsaved edit, and after a ReloadOnChange cascade. The view that asked for the rebuild re-raises the
        /// unsaved-edit signal after it, and the window's generation guard used to decline that, because by then the
        /// view raising it is the replaced one. WITNESS a view the window has since moved past still cannot light it,
        /// and it cannot grey the Apply of the pane the user moved to either.
        /// </summary>
        private static bool RebuildKeepsApplyLit(StringBuilder sb)
        {
            bool ok = true;
            var probe = new LaidOutWindow(TallPane(new TallPaneModule()), ElsewherePane());
            System.Windows.Controls.TextBox firstRow = probe.TextRow(0);
            if (firstRow == null) return Check(sb, "pane-rebuild: the probe pane rendered its text rows", false);
            firstRow.Text = "typed";
            probe.Press(RefreshCloudModels);
            System.Windows.Controls.TextBox rebuiltRow = probe.TextRow(0);
            ok &= Check(sb, "pane-rebuild: Apply stays lit after a ReloadPaneAfter rebuild that carried an unsaved edit (" +
                (rebuiltRow != null ? rebuiltRow.Text : "<no row>") + ")",
                rebuiltRow != null && !ReferenceEquals(firstRow, rebuiltRow) && rebuiltRow.Text == "typed" && probe.Window.IsDirty);

            var cascade = new LaidOutWindow(TallPane(new TallPaneModule()), ElsewherePane());
            object beforeCascade = cascade.Window.CurrentContent;
            cascade.Choose("dog");
            ok &= Check(sb, "pane-rebuild: Apply stays lit after a ReloadOnChange cascade, so the value just picked can be applied",
                !ReferenceEquals(beforeCascade, cascade.Window.CurrentContent) && cascade.Window.IsDirty);

            // The view whose rebuild was the last one, and the view it built, both left behind by a nav switch.
            var witness = new LaidOutWindow(TallPane(new TallPaneModule()), ElsewherePane());
            System.Windows.Controls.TextBox askedRow = witness.TextRow(0);
            witness.Press(RefreshCloudModels);
            System.Windows.Controls.TextBox builtRow = witness.TextRow(0);
            bool moved = witness.Window.ShowPane("Elsewhere") && !witness.Window.IsDirty;
            if (askedRow != null) askedRow.Text = "typed into a view that is gone";
            if (builtRow != null) builtRow.Text = "and into the one it was rebuilt into";
            ok &= Check(sb, "pane-rebuild: WITNESS once the user has moved to another pane, no view left behind lights its Apply",
                askedRow != null && builtRow != null && !ReferenceEquals(askedRow, builtRow) && moved &&
                witness.Window.CurrentPaneTitle == "Elsewhere" && !witness.Window.IsDirty);

            // ...nor greys it (N-fulltier-1107-01). The witness above cannot see a window that still remembers the
            // rebuild after the nav switch: the left-behind view's signal then gets past the guard, but it asks the
            // pane it was built for, which was released and answers "no edits", so Apply stays grey with or without
            // the guard. With an unsaved edit on the pane the user moved to, the same signal greys THAT pane's Apply,
            // and the edit can no longer be applied. Only the view that asked for the last rebuild can do this: the
            // view it built is past both halves of the guard either way.
            System.Windows.Controls.TextBox note = witness.TextRow(0);
            if (note != null) note.Text = "edited where the user moved to";
            bool lit = witness.Window.IsDirty;
            if (askedRow != null) askedRow.Text = "typed into a view that is gone, again";
            ok &= Check(sb, "pane-rebuild: a view left behind by a nav switch cannot grey the Apply of the pane the user moved to (" +
                (lit ? "lit" : "never lit") + " before)",
                note != null && !ReferenceEquals(note, askedRow) && !ReferenceEquals(note, builtRow) && lit &&
                witness.Window.CurrentPaneTitle == "Elsewhere" && witness.Window.IsDirty);
            return ok;
        }

        /// <summary>The Info row showing the module text <paramref name="text"/>: drawn in its display form, a hyphen
        /// inside a word as U+2011 (N-cli-model-effort-08).</summary>
        private static System.Windows.Controls.TextBlock FindInfo(System.Windows.DependencyObject root, string text)
        {
            var blocks = new List<System.Windows.Controls.TextBlock>();
            CollectAll(root, blocks);
            string shown = DesktopAICompanion.Wpf.PaneView.InfoDisplayText(text);
            return blocks.Find(delegate(System.Windows.Controls.TextBlock block) { return block.Text == shown; });
        }

        /// <summary>The actual settings window updates an existing Info row without rebuilding editors or
        /// losing the user's unapplied work. Notifications come from the same background thread a worker
        /// callback may use, and a burst must schedule one display read rather than one per event.</summary>
        private static bool LiveInfoKeepsEdits(StringBuilder sb)
        {
            bool ok = true, failLoad = false;
            int loads = 0;
            string live = "Starting fixture";
            var module = new TallPaneModule();
            OptionsPane pane = TallPane(module);
            Func<IReadOnlyDictionary<string, string>> originalLoad = pane.Load;
            pane.Load = delegate
            {
                loads++;
                if (failLoad) throw new InvalidOperationException("Synthetic display failure.");
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> pair in originalLoad()) result[pair.Key] = pair.Value;
                result["status"] = live;
                return result;
            };
            var probe = new LaidOutWindow(pane, ElsewherePane());
            try
            {
                object content = probe.Window.CurrentContent;
                var info = FindInfo(content as System.Windows.DependencyObject, live);
                var editor = probe.TextRow(0);
                var secret = probe.Secret(0);
                if (info == null || editor == null || secret == null)
                    return Check(sb, "live Info: the real window renders status, text and secret controls", false);
                editor.Text = "pending broker name";
                editor.Select(3, 7);
                secret.Password = TypedKey;
                probe.ScrollTo(ReadingPlace);
                int before = loads;
                live = "✓ Running fixture";
                Task.Run(delegate { for (int i = 0; i < 100; i++) pane.NotifyInfoChanged(); }).GetAwaiter().GetResult();
                ok &= Check(sb, "live Info: background notifications do not read module state off the UI thread", loads == before);
                PumpDispatcher(); probe.Layout();
                ok &= Check(sb, "live Info: one hundred notifications coalesce into one cached display read",
                    loads == before + 1 && info.Text == live && info.Foreground == System.Windows.Media.Brushes.LimeGreen);
                ok &= Check(sb, "live Info: the content tree, editors, pending text, secret, selection and Apply survive",
                    ReferenceEquals(content, probe.Window.CurrentContent) && ReferenceEquals(editor, probe.TextRow(0)) &&
                    ReferenceEquals(secret, probe.Secret(0)) && editor.Text == "pending broker name" &&
                    editor.SelectionStart == 3 && editor.SelectionLength == 7 && secret.Password == TypedKey && probe.Window.IsDirty);
                ok &= Check(sb, "live Info: a display update preserves the current scroll position", WithinAPixel(probe.Offset, ReadingPlace));

                live = "✗ Offline fixture"; pane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: a failure status updates its indicator in place",
                    info.Text == live && info.Foreground == System.Windows.Media.Brushes.Salmon);
                live = "Running fixture"; pane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: a neutral status clears a previous success/failure color",
                    info.Text == live && info.ReadLocalValue(System.Windows.Controls.TextBlock.ForegroundProperty) == System.Windows.DependencyProperty.UnsetValue);

                failLoad = true; pane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: a throwing display getter keeps existing text and all pending edits",
                    info.Text == live && editor.Text == "pending broker name" && secret.Password == TypedKey && probe.Window.IsDirty);
                failLoad = false;
                probe.Apply();
                string savedText, savedSecret;
                ok &= Check(sb, "live Info: Apply still saves pending editors and never sends display text back",
                    module.LastSave != null && module.LastSave.TryGetValue("t1_1", out savedText) && savedText == "pending broker name" &&
                    module.LastSave.TryGetValue("key", out savedSecret) && savedSecret == TypedKey && !module.LastSave.ContainsKey("status"));

                var current = FindInfo(probe.Window.CurrentContent as System.Windows.DependencyObject, live);
                int beforeReload = loads;
                live = "Rebuilt fixture"; pane.NotifyInfoChanged();
                probe.Press(RefreshCloudModels); // replace a view with a queued notification
                PumpDispatcher();
                var rebuilt = FindInfo(probe.Window.CurrentContent as System.Windows.DependencyObject, live);
                ok &= Check(sb, "live Info: rebuilding cancels the old queued display read and subscribes the replacement once",
                    current != null && rebuilt != null && !ReferenceEquals(current, rebuilt) && current.Text == "Running fixture" && loads == beforeReload + 1);
                before = loads;
                live = "Connected fixture"; pane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: the replacement receives one notification without a duplicate old subscription",
                    loads == before + 1 && rebuilt.Text == live);
                before = loads;
                live = "Hidden fixture"; pane.NotifyInfoChanged();
                bool switched = probe.Window.ShowPane("Elsewhere");
                PumpDispatcher();
                pane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: leaving a pane cancels queued work and detaches its notifications",
                    switched && loads == before && rebuilt.Text == "Connected fixture");
                bool returned = probe.Window.ShowPane("Tall");
                PumpDispatcher();
                ok &= Check(sb, "live Info: reopening reads the latest cached status without replaying missed notifications",
                    returned && loads == before + 1 && FindInfo(probe.Window.CurrentContent as System.Windows.DependencyObject, live) != null);
                before = loads;
                pane.NotifyInfoChanged();
                probe.Window.Close();
                PumpDispatcher();
                pane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: window close cancels pending work and later events perform no display reads", loads == before);
            }
            finally { probe.Window.Close(); }
            return ok;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference ReleasedInfoView(OptionsPane pane)
        {
            var view = new DesktopAICompanion.Wpf.PaneView(pane);
            view.Build();
            pane.NotifyInfoChanged();
            view.Dispose();
            return new WeakReference(view);
        }

        private sealed class ThrowingOptionsSchema : IReadOnlyList<SettingField>
        {
            public int Count { get { return 1; } }
            public SettingField this[int index] { get { throw new InvalidOperationException("Synthetic schema failure."); } }
            public IEnumerator<SettingField> GetEnumerator() { throw new InvalidOperationException("Synthetic schema failure."); }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return GetEnumerator(); }
        }

        private static bool LiveInfoPendingAndLifetime(StringBuilder sb)
        {
            bool ok = true;
            int raceLoads = 0;
            string raceStatus = "starting";
            var racingPane = new OptionsPane
            {
                Title = "Changing during initial render",
                Schema = new[] { new SettingField { Id = "status", Label = "Status", Kind = SettingKind.Info } }
            };
            racingPane.Load = delegate
            {
                raceLoads++;
                string captured = raceStatus;
                if (raceLoads == 1) { raceStatus = "running"; racingPane.NotifyInfoChanged(); }
                return new Dictionary<string, string> { { "status", captured } };
            };
            using (var racingView = new DesktopAICompanion.Wpf.PaneView(racingPane))
            {
                var racingRoot = racingView.Build();
                var racingInfo = FindInfo(racingRoot, "starting");
                PumpDispatcher();
                ok &= Check(sb, "live Info: a change published during the initial Load is delivered even without a later notification",
                    racingInfo != null && racingInfo.Text == "running" && raceLoads == 2);
            }
            int staticLoads = 0;
            var staticPane = new OptionsPane
            {
                Title = "Legacy editable pane",
                Schema = new[] { new SettingField { Id = "edit", Label = "Edit", Kind = SettingKind.Text } }
            };
            staticPane.Load = delegate
            {
                staticLoads++;
                staticPane.NotifyInfoChanged(); // no Info rows, so any queued display work must be removed
                return new Dictionary<string, string> { { "edit", "stored" } };
            };
            using (var staticView = new DesktopAICompanion.Wpf.PaneView(staticPane))
            {
                staticView.Build(); PumpDispatcher();
                staticPane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: a pane with no Info rows detaches and performs no extra Load", staticLoads == 1);
            }
            int failedLoads = 0;
            var failingPane = new OptionsPane
            {
                Title = "Failed build",
                Schema = new ThrowingOptionsSchema(),
                Load = delegate { failedLoads++; return new Dictionary<string, string>(); }
            };
            var failedShell = new DesktopAICompanion.Wpf.SchemaShellPane(failingPane);
            bool failedBuild = false;
            try { failedShell.BuildContent(); } catch (InvalidOperationException) { failedBuild = true; }
            failingPane.NotifyInfoChanged(); PumpDispatcher();
            ok &= Check(sb, "live Info: a failed content build releases its partially constructed subscription",
                failedBuild && failedLoads == 1);
            string live = "not-ready";
            string seenPending = null;
            int loads = 0;
            var pane = new OptionsPane
            {
                Title = "Live pending",
                Schema = new[] {
                    new SettingField { Id = "status", Label = "Status", Kind = SettingKind.Info },
                    new SettingField { Id = "edit", Label = "Edit", Kind = SettingKind.Text, EnabledWhen = "status=ready" } },
                Load = delegate { throw new InvalidOperationException("LoadPending must replace Load."); },
                LoadPending = delegate(IReadOnlyDictionary<string, string> pending)
                {
                    loads++;
                    pending.TryGetValue("edit", out seenPending);
                    return new Dictionary<string, string> { { "status", live }, { "edit", "stored" } };
                }
            };
            using (var view = new DesktopAICompanion.Wpf.PaneView(pane))
            {
                var root = view.Build();
                var editors = new List<System.Windows.Controls.TextBox>(); CollectAll(root, editors);
                var info = FindInfo(root, live);
                editors[0].Text = "pending";
                bool wasDisabled = !view.RowFor("edit").IsEnabled;
                live = "ready"; pane.NotifyInfoChanged(); PumpDispatcher();
                ok &= Check(sb, "live Info: LoadPending receives current editors without replacing their unapplied values",
                    seenPending == "pending" && editors[0].Text == "pending" && info.Text == "ready");
                ok &= Check(sb, "live Info: EnabledWhen can react to the updated display fallback without changing its editor",
                    wasDisabled && view.RowFor("edit").IsEnabled && view.Collect()["edit"] == "pending" && !view.Collect().ContainsKey("status"));
                int before = loads;
                PumpDispatcher(); PumpDispatcher();
                ok &= Check(sb, "live Info: an idle dispatcher does not poll the getter", loads == before);
            }
            var released = ReleasedInfoView(pane);
            PumpDispatcher();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            ok &= Check(sb, "live Info: a retained pane does not retain a disposed view or its queued dispatcher callback", !released.IsAlive);
            GC.KeepAlive(pane);
            return ok;
        }

        // ================= lane feature/host-options: the options window's backlog =================

        /// <summary>
        /// Lane feature/host-options: the LoadPending stored baseline, the Secret baselines, Apply re-tested after every
        /// edit, the label gap and the chosen option's tooltip, model ids kept whole in Info rows, the Browse dialog's
        /// title, the blank-render note on the pixel checks, and the automation names of every control in the window.
        /// Through a real settings window, never shown and laid out by hand, wherever the window is part of the answer.
        /// </summary>
        private static bool HostOptions(StringBuilder sb)
        {
            bool ok = true;
            try
            {
                ok &= LoadPendingBaseline(sb);
                ok &= SecretBaselineWhenOmitted(sb);
                ok &= ApplyGreysWhenNothingDiffers(sb);
                ok &= LabelGapAndChoiceTooltip(sb);
                ok &= InfoRowsKeepIdsWhole(sb);
                ok &= BrowseDialogTitle(sb);
                ok &= BlankRenderIsNamed(sb);
                ok &= SettingsWindowNamesEveryControl(sb);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the host-options probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            return ok;
        }

        private const string PauseNow = "Pause now";
        private const string ChooseTheOwl = "Choose the owl for me";

        /// <summary>What the module behind <see cref="PendingPane"/> has stored, and what its last Save was handed.</summary>
        private sealed class PendingPaneModule
        {
            public string Pet = "cat", Anim = "purr", Note = "stored";
            public bool KeySaved = false, TokenSaved = true;
            public Dictionary<string, string> LastSave;
        }

        private static readonly string[] PendingPets = { "cat", "dog", "owl" };

        private static string[] AnimationsOf(string pet)
        {
            if (pet == "dog") return new[] { "fetch", "bark" };
            if (pet == "owl") return new[] { "hoot", "blink" };
            return new[] { "purr", "nap" };
        }

        /// <summary>
        /// A LoadPending pane in AgentFlow's shape: LoadPending builds the schema itself, the second dropdown's options
        /// from the pet it is asked about, and answers every other field from what is stored; a secret answers its
        /// presence hint. Two ReloadPaneAfter actions, one that writes nothing and one that writes the pet and its
        /// animation itself.
        /// </summary>
        private static OptionsPane PendingPane(PendingPaneModule module)
        {
            var pane = new OptionsPane { Title = "Pending" };
            pane.LoadPending = delegate(IReadOnlyDictionary<string, string> pending)
            {
                string pet = module.Pet, anim = null, chosen;
                if (pending != null && pending.TryGetValue("pet", out chosen) && Array.IndexOf(PendingPets, chosen) >= 0) pet = chosen;
                string[] anims = AnimationsOf(pet);
                if (pending != null && pending.TryGetValue("anim", out chosen) && Array.IndexOf(anims, chosen) >= 0) anim = chosen;
                if (anim == null) anim = pet == module.Pet ? module.Anim : anims[0];
                pane.Schema = new[]
                {
                    new SettingField { Id = "pet", Label = "Pet", Kind = SettingKind.Enum, Options = PendingPets, ReloadOnChange = true, Group = "Animation" },
                    new SettingField { Id = "anim", Label = "Animation", Kind = SettingKind.Enum, Options = anims, Group = "Animation" },
                    new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text, Group = "Animation" },
                    new SettingField { Id = "key", Label = "API key", Kind = SettingKind.Secret, Group = "Keys" },
                    new SettingField { Id = "token", Label = "Sign-in token", Kind = SettingKind.Secret, Group = "Keys" },
                };
                return new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { "pet", pet }, { "anim", anim }, { "note", module.Note },
                    { "key", module.KeySaved ? "set" : "" }, { "token", module.TokenSaved ? "set" : "" },
                };
            };
            pane.Save = delegate(IReadOnlyDictionary<string, string> v)
            {
                module.LastSave = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in v) module.LastSave[kv.Key] = kv.Value;
                return true;
            };
            pane.Actions = new[]
            {
                new PaneAction { Label = PauseNow, Group = "Animation", ReloadPaneAfter = true,
                    InvokeAsync = delegate { return Task.FromResult("✓ paused"); } },
                new PaneAction { Label = ChooseTheOwl, Group = "Animation", ReloadPaneAfter = true,
                    InvokeAsync = delegate { module.Pet = "owl"; module.Anim = "blink"; return Task.FromResult("✓ the owl is chosen"); } },
            };
            return pane;
        }

        /// <summary>Pick <paramref name="item"/> in the pane's <paramref name="index"/>th dropdown, then lay out.</summary>
        private static void ChooseIn(LaidOutWindow probe, int index, string item)
        {
            List<System.Windows.Controls.ComboBox> combos = probe.InPane<System.Windows.Controls.ComboBox>();
            if (index < combos.Count) combos[index].SelectedItem = item;
            probe.Layout();
        }

        private static string SelectedIn(LaidOutWindow probe, int index)
        {
            List<System.Windows.Controls.ComboBox> combos = probe.InPane<System.Windows.Controls.ComboBox>();
            return index < combos.Count ? (combos[index].SelectedItem as string ?? "") : "<no dropdown>";
        }

        /// <summary>
        /// N-modules-update-all-02 and N-pane-rebuild-02: on a LoadPending pane the stored baseline is its own read, so a
        /// cascade's edits count as edits (Apply lit), a ReloadPaneAfter action after the cascade carries them and builds
        /// the dependent dropdown from them, an action's own write still wins, and a typed secret survives the cascade.
        /// </summary>
        private static bool LoadPendingBaseline(StringBuilder sb)
        {
            bool ok = true;
            var module = new PendingPaneModule();
            var probe = new LaidOutWindow(PendingPane(module), ElsewherePane());
            ChooseIn(probe, 0, "dog");   // the cascade
            ok &= Check(sb, "host-options: Apply stays lit after a LoadPending pane's cascade, the picked pet measured against the stored one",
                SelectedIn(probe, 0) == "dog" && probe.Window.IsDirty);
            System.Windows.Controls.TextBox note = probe.TextRow(0);
            if (note != null) note.Text = "typed";
            probe.Press(PauseNow);
            System.Windows.Controls.TextBox noteAfter = probe.TextRow(0);
            string seen = SelectedIn(probe, 0) + ", " + SelectedIn(probe, 1) + ", " + (noteAfter != null ? noteAfter.Text : "<no note>");
            ok &= Check(sb, "host-options: on a LoadPending pane a ReloadPaneAfter action after a ReloadOnChange cascade keeps the cascade's edits and Apply lit (" + seen + ")",
                SelectedIn(probe, 0) == "dog" && SelectedIn(probe, 1) == "fetch" && noteAfter != null && noteAfter.Text == "typed" &&
                probe.StatusOf(PauseNow) == "✓ paused" && probe.Window.IsDirty);
            List<System.Windows.Controls.ComboBox> combos = probe.InPane<System.Windows.Controls.ComboBox>();
            var offered = new List<string>();
            if (combos.Count > 1) foreach (object o in combos[1].Items) offered.Add(o as string);
            ok &= Check(sb, "host-options: ...its dependent dropdown is built from the pet the cascade picked, not the stored one (offers " +
                string.Join("/", offered.ToArray()) + ")", string.Join("/", offered.ToArray()) == "fetch/bark");

            // An action that writes the pet itself: its write wins over the pet picked before the press.
            var owlModule = new PendingPaneModule();
            var owl = new LaidOutWindow(PendingPane(owlModule), ElsewherePane());
            ChooseIn(owl, 0, "dog");
            owl.Press(ChooseTheOwl);
            ok &= Check(sb, "host-options: on a LoadPending pane an action's own write wins over the edit it replaced (" +
                SelectedIn(owl, 0) + ", " + SelectedIn(owl, 1) + ")",
                SelectedIn(owl, 0) == "owl" && SelectedIn(owl, 1) == "blink" && owl.StatusOf(ChooseTheOwl).StartsWith("✓"));

            // N-pane-rebuild-02: a typed secret through the cascade.
            var keyModule = new PendingPaneModule();
            var keyed = new LaidOutWindow(PendingPane(keyModule), ElsewherePane());
            if (keyed.Secret(0) != null) keyed.Secret(0).Password = TypedKey;
            ChooseIn(keyed, 0, "dog");
            bool backInBox = keyed.Secret(0) != null && keyed.Secret(0).Password == TypedKey && keyed.Window.IsDirty;
            bool untypedEmpty = keyed.Secret(1) != null && keyed.Secret(1).Password == "" && (keyed.Secret(1).ToolTip as string) == SavedSecretHint;
            keyed.Apply();
            string savedKey;
            ok &= Check(sb, "host-options: a secret typed and not applied is back in its box after a LoadPending pane's ReloadOnChange cascade, and Apply saves it",
                backInBox && keyModule.LastSave != null && keyModule.LastSave.TryGetValue("key", out savedKey) && savedKey == TypedKey &&
                !keyModule.LastSave.ContainsKey("token"));
            ok &= Check(sb, "host-options: WITNESS a secret nobody typed is still an empty box under its hint after the same cascade", untypedEmpty);
            return ok;
        }

        /// <summary>A Load-only pane whose Load leaves both of its secrets' keys out, which the ABI allows.</summary>
        private static OptionsPane OmittingPane(TallPaneModule module)
        {
            var pane = new OptionsPane
            {
                Title = "Omits",
                Schema = new[]
                {
                    new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text, Group = "Keys" },
                    new SettingField { Id = "key", Label = "API key", Kind = SettingKind.Secret, Group = "Keys" },
                    new SettingField { Id = "token", Label = "Sign-in token", Kind = SettingKind.Secret, Group = "Keys" },
                },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "note", "stored" } }; },
            };
            pane.Save = delegate(IReadOnlyDictionary<string, string> v)
            {
                module.LastSave = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in v) module.LastSave[kv.Key] = kv.Value;
                return true;
            };
            pane.Actions = new[]
            {
                new PaneAction { Label = RefreshCloudModels, Group = "Keys", ReloadPaneAfter = true,
                    InvokeAsync = delegate { return Task.FromResult("✓ lists 2 models"); } },
            };
            return pane;
        }

        /// <summary>N-pane-rebuild-01: a secret typed on a pane whose Load omits its key is an unsaved edit and survives a
        /// ReloadPaneAfter rebuild.</summary>
        private static bool SecretBaselineWhenOmitted(StringBuilder sb)
        {
            bool ok = true;
            var module = new TallPaneModule();
            var probe = new LaidOutWindow(OmittingPane(module), ElsewherePane());
            if (probe.Secret(0) == null || probe.Secret(1) == null) return Check(sb, "host-options: the omitting pane rendered both secrets", false);
            probe.Secret(0).Password = TypedKey;
            bool litTyped = probe.Window.IsDirty;
            probe.Press(RefreshCloudModels);
            ok &= Check(sb, "host-options: a secret typed on a pane whose Load omits its key is back in its box after a ReloadPaneAfter rebuild, and Apply stays lit for it",
                litTyped && probe.Secret(0) != null && probe.Secret(0).Password == TypedKey && probe.Window.IsDirty);
            ok &= Check(sb, "host-options: WITNESS a secret nobody typed on that pane is still an empty box after the same rebuild",
                probe.Secret(1) != null && probe.Secret(1).Password == "");
            probe.Apply();
            string savedKey;
            ok &= Check(sb, "host-options: Apply saves the typed secret of a pane whose Load omits it, and not the one nobody typed",
                module.LastSave != null && module.LastSave.TryGetValue("key", out savedKey) && savedKey == TypedKey && !module.LastSave.ContainsKey("token"));
            return ok;
        }

        /// <summary>The re-test pane: a radio, a text row, a ReloadOnChange dropdown, a Bool the module answers as
        /// "True", a text row whose key Load leaves out, a saved secret, a deferred list card and a ReloadPaneAfter action.</summary>
        private static OptionsPane RetestPane()
        {
            return new OptionsPane
            {
                Title = "Retest",
                Schema = new[]
                {
                    new SettingField { Id = "runsOn", Label = "Brain runs on", Kind = SettingKind.Radio, Options = new[] { "Local model", "Codex CLI" }, Group = "Retest" },
                    new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text, Group = "Retest" },
                    new SettingField { Id = "pet", Label = "Pet", Kind = SettingKind.Enum, Options = new[] { "cat", "dog" }, ReloadOnChange = true, Group = "Retest" },
                    new SettingField { Id = "flag", Label = "Flag", Kind = SettingKind.Bool, Group = "Retest" },
                    new SettingField { Id = "free", Label = "Unanswered", Kind = SettingKind.Text, Group = "Retest" },
                    new SettingField { Id = "token", Label = "Sign-in token", Kind = SettingKind.Secret, Group = "Retest" },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "runsOn", "Local model" }, { "note", "stored" }, { "pet", "cat" }, { "flag", true.ToString() }, { "token", "set" },
                    };
                },
                Save = delegate { return true; },
                Actions = new[]
                {
                    new PaneAction { Label = RefreshCloudModels, Group = "Retest", ReloadPaneAfter = true,
                        InvokeAsync = delegate { return Task.FromResult("✓ lists 2 models"); } },
                },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Deferred",
                        DeferChanges = true,
                        SetChecked = delegate { },
                        LoadItems = delegate { return new[] { new ListItem { Id = "a", Label = "Item a", Checked = false } }; },
                    },
                },
            };
        }

        private static System.Windows.Controls.RadioButton RadioIn(LaidOutWindow probe, string option)
        {
            return probe.InPane<System.Windows.Controls.RadioButton>().Find(delegate(System.Windows.Controls.RadioButton r) { return (r.Tag as string) == option; });
        }

        private static System.Windows.Controls.CheckBox BoxTagged(LaidOutWindow probe, string tag)
        {
            return probe.InPane<System.Windows.Controls.CheckBox>().Find(delegate(System.Windows.Controls.CheckBox c) { return (c.Tag as string) == tag; });
        }

        /// <summary>
        /// N-cli-model-effort-06: the window asks the view on screen after every edit, so Apply greys when an edit is put
        /// back the way it was (a radio, a text row, a ReloadOnChange dropdown, a Bool answered "True", a key Load left out)
        /// and stays lit while anything is left to write: a staged tick, a secret typed to its hint's text, an edit a
        /// rebuild carried.
        /// </summary>
        private static bool ApplyGreysWhenNothingDiffers(StringBuilder sb)
        {
            bool ok = true;
            var probe = new LaidOutWindow(RetestPane(), ElsewherePane());
            System.Windows.Controls.RadioButton codex = RadioIn(probe, "Codex CLI"), local = RadioIn(probe, "Local model");
            if (codex == null || local == null) return Check(sb, "host-options: the re-test pane rendered its radio", false);
            codex.IsChecked = true;
            bool litAway = probe.Window.IsDirty;
            local.IsChecked = true;
            ok &= Check(sb, "host-options: WITNESS a radio flipped away lights Apply", litAway);
            ok &= Check(sb, "host-options: a radio flipped away and back greys Apply again, with nothing left to save", !probe.Window.IsDirty);

            System.Windows.Controls.TextBox note = probe.TextRow(0);
            bool noteLit = false, noteGrey = false;
            if (note != null) { note.Text = "edited"; noteLit = probe.Window.IsDirty; note.Text = "stored"; noteGrey = !probe.Window.IsDirty; }
            ok &= Check(sb, "host-options: a text edit typed back to its stored value greys Apply again", noteLit && noteGrey);

            ChooseIn(probe, 0, "dog");
            bool petLit = probe.Window.IsDirty && SelectedIn(probe, 0) == "dog";
            ChooseIn(probe, 0, "cat");
            ok &= Check(sb, "host-options: a ReloadOnChange dropdown picked away and back greys Apply again",
                petLit && SelectedIn(probe, 0) == "cat" && !probe.Window.IsDirty);

            System.Windows.Controls.CheckBox flag = BoxTagged(probe, null);
            bool flagLit = false, flagGrey = false;
            if (flag != null && flag.IsChecked == true) { flag.IsChecked = false; flagLit = probe.Window.IsDirty; flag.IsChecked = true; flagGrey = !probe.Window.IsDirty; }
            ok &= Check(sb, "host-options: a Bool the module answers as \"True\" ticked away and back greys Apply again", flagLit && flagGrey);

            System.Windows.Controls.TextBox free = probe.TextRow(1);
            bool freeLit = false, freeGrey = false;
            if (free != null) { free.Text = "typed"; freeLit = probe.Window.IsDirty; free.Text = ""; freeGrey = !probe.Window.IsDirty; }
            ok &= Check(sb, "host-options: an edit to a field whose key Load left out lights Apply, and typed back greys it", freeLit && freeGrey);

            System.Windows.Controls.PasswordBox token = probe.Secret(0);
            bool tokenLit = false, tokenGrey = false;
            if (token != null) { token.Password = "set"; tokenLit = probe.Window.IsDirty; token.Password = ""; tokenGrey = !probe.Window.IsDirty; }
            ok &= Check(sb, "host-options: a secret typed to the same text as its saved-value hint still lights Apply, and emptied greys it", tokenLit && tokenGrey);

            System.Windows.Controls.CheckBox item = BoxTagged(probe, "a");
            note = probe.TextRow(0);
            bool tickLit = false, tickHeld = false, tickGrey = false;
            if (item != null && note != null)
            {
                item.IsChecked = true;
                tickLit = probe.Window.IsDirty;
                note.Text = "edited"; note.Text = "stored";
                tickHeld = probe.Window.IsDirty;
                item.IsChecked = false;
                tickGrey = !probe.Window.IsDirty;
            }
            ok &= Check(sb, "host-options: a staged tick on a deferred list card keeps Apply lit while a field edit is undone, and unticked greys it",
                tickLit && tickHeld && tickGrey);

            // An edit a ReloadPaneAfter rebuild carried stays counted against Load's own answer.
            var carried = new LaidOutWindow(RetestPane(), ElsewherePane());
            if (carried.TextRow(0) != null) carried.TextRow(0).Text = "typed";
            carried.Press(RefreshCloudModels);
            bool held = false;
            System.Windows.Controls.RadioButton away = RadioIn(carried, "Codex CLI"), back = RadioIn(carried, "Local model");
            if (away != null && back != null) { away.IsChecked = true; back.IsChecked = true; held = carried.Window.IsDirty; }
            ok &= Check(sb, "host-options: an edit a ReloadPaneAfter rebuild carried stays counted, so Apply stays lit through another edit undone",
                carried.TextRow(0) != null && carried.TextRow(0).Text == "typed" && held);
            return ok;
        }

        /// <summary>N-cli-model-effort-10: a label that fills its column keeps a gap before its editor, and an Enum
        /// dropdown's tooltip is its chosen option in full.</summary>
        private static bool LabelGapAndChoiceTooltip(StringBuilder sb)
        {
            bool ok = true;
            const string longChoice = "Unload after each remark (frees the GPU between remarks)";
            var pane = new OptionsPane
            {
                Title = "Clipped",
                Schema = new[]
                {
                    new SettingField { Id = "long", Label = "Claude sign-in token (optional), a label long enough to fill its column", Kind = SettingKind.Text },
                    new SettingField { Id = "residency", Label = "Model residency", Kind = SettingKind.Enum, Options = new[] { longChoice, "Keep loaded" } },
                    new SettingField { Id = "none", Label = "Nothing chosen", Kind = SettingKind.Enum, Options = new[] { "a", "b" } },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal) { { "long", "x" }, { "residency", longChoice }, { "none", "" } };
                },
            };
            var view = new DesktopAICompanion.Wpf.PaneView(pane);
            System.Windows.FrameworkElement root = view.Build();
            var render = new PaneRender(root, true);   // laid out; only its bounds are read here, never its pixels
            var row = view.RowFor("long") as System.Windows.Controls.Panel;
            System.Windows.FrameworkElement label = row != null && row.Children.Count > 0 ? row.Children[0] as System.Windows.FrameworkElement : null;
            System.Windows.FrameworkElement editor = EditorOf(view.RowFor("long"));
            double gap = label != null && editor != null ? render.BoundsOf(editor).Left - render.BoundsOf(label).Right : -1;
            ok &= Check(sb, "host-options: a label that fills its column keeps a gap before its editor (gap " + Dips(gap) + " DIPs)",
                label != null && editor != null && !ReferenceEquals(label, editor) && gap >= DesktopAICompanion.Wpf.PaneView.LabelGap - 0.5);

            var combo = EditorOf(view.RowFor("residency")) as System.Windows.Controls.ComboBox;
            string first = combo != null ? combo.ToolTip as string : null;
            if (combo != null) combo.SelectedItem = "Keep loaded";
            string after = combo != null ? combo.ToolTip as string : null;
            ok &= Check(sb, "host-options: an Enum dropdown's tooltip is its chosen option in full, and follows a new choice (" + first + " / " + after + ")",
                first == longChoice && after == "Keep loaded");
            var none = EditorOf(view.RowFor("none")) as System.Windows.Controls.ComboBox;
            ok &= Check(sb, "host-options: WITNESS a dropdown with nothing chosen has no tooltip", none != null && none.SelectedItem == null && none.ToolTip == null);
            return ok;
        }

        /// <summary>Whether two characters of a laid-out TextBlock's text sit on the same line, by their character
        /// rectangles.</summary>
        private static bool SameLine(System.Windows.Controls.TextBlock block, int first, int second)
        {
            System.Windows.Documents.TextPointer start = block.ContentStart.GetInsertionPosition(System.Windows.Documents.LogicalDirection.Forward);
            System.Windows.Documents.TextPointer a = start.GetPositionAtOffset(first, System.Windows.Documents.LogicalDirection.Forward);
            System.Windows.Documents.TextPointer b = start.GetPositionAtOffset(second, System.Windows.Documents.LogicalDirection.Forward);
            if (a == null || b == null) return false;
            return Math.Abs(a.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward).Top -
                            b.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward).Top) < 1;
        }

        private static System.Windows.Controls.TextBlock LaidOutText(string text, System.Windows.Controls.TextBlock like, double width)
        {
            var block = new System.Windows.Controls.TextBlock
            {
                Text = text, TextWrapping = System.Windows.TextWrapping.Wrap,
                FontFamily = like.FontFamily, FontSize = like.FontSize, FontWeight = like.FontWeight, FontStyle = like.FontStyle,
            };
            block.Measure(new System.Windows.Size(width, double.PositiveInfinity));
            double arranged = double.IsInfinity(width) ? block.DesiredSize.Width : width;
            block.Arrange(new System.Windows.Rect(0, 0, arranged, block.DesiredSize.Height));
            block.UpdateLayout();
            return block;
        }

        /// <summary>
        /// N-cli-model-effort-08: an Info row is a TextBlock, which offers no selection and no copy, so it draws a hyphen
        /// inside a word as U+2011 and a model id is never split at its hyphens, while the row still wraps at its spaces;
        /// the module's own text is what UI Automation reads.
        /// </summary>
        private static bool InfoRowsKeepIdsWhole(StringBuilder sb)
        {
            bool ok = true;
            const string sentence = "last answered on gpt-6.1-sol at low effort";
            var pane = new OptionsPane
            {
                Title = "Ids",
                Schema = new[] { new SettingField { Id = "cli", Label = "CLI", Kind = SettingKind.Info } },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "cli", sentence } }; },
            };
            var view = new DesktopAICompanion.Wpf.PaneView(pane);
            view.Build();
            var info = EditorOf(view.RowFor("cli")) as System.Windows.Controls.TextBlock;
            if (info == null) return Check(sb, "host-options: the Info row rendered as a TextBlock", false);
            ok &= Check(sb, "host-options: an Info row is a TextBlock, which offers no selection and no copy, so its display text may differ from the module's",
                !info.Focusable && info.ContextMenu == null);
            char nbh = DesktopAICompanion.Wpf.PaneView.NonBreakingHyphen;
            string expected = sentence.Replace("gpt-6.1-sol", "gpt" + nbh + "6.1" + nbh + "sol");
            ok &= Check(sb, "host-options: an Info row draws a model id's hyphens as non-breaking ones (" + info.Text.Replace(nbh.ToString(), "{U+2011}") + ")",
                info.Text == expected);

            // The narrowest width at which the ordinary text still keeps the whole id on one line, less a little: there it
            // splits the id at a hyphen, the defect, and the row's own text must not.
            int g = sentence.IndexOf("gpt", StringComparison.Ordinal), s = sentence.IndexOf("sol", StringComparison.Ordinal) + 2;
            double full = LaidOutText(sentence, info, double.PositiveInfinity).DesiredSize.Width;
            double width = 0;
            for (double w = full; w > 40; w -= 1)
                if (!SameLine(LaidOutText(sentence, info, w), g, s)) { width = w; break; }
            bool splitAscii = width > 0;
            bool keptWhole = width > 0 && SameLine(LaidOutText(info.Text, info, width), g, s);
            bool stillWraps = width > 0 && !SameLine(LaidOutText(info.Text, info, width), 0, sentence.Length - 1);
            ok &= Check(sb, "host-options: WITNESS the same sentence with ordinary hyphens splits the id at a hyphen at some width (" + Dips(width) + " DIPs)", splitAscii);
            ok &= Check(sb, "host-options: an Info row keeps a model id whole at that width, wrapping at a space instead", keptWhole && stillWraps);

            GlyphTypefaceProbe(sb, info, ref ok);
            string name = System.Windows.Automation.AutomationProperties.GetName(info);
            ok &= Check(sb, "host-options: an Info row's automation name is the module's own text, ordinary hyphens and all (" + name + ")",
                name == "CLI: " + sentence);
            return ok;
        }

        /// <summary>The row's font draws U+2011 itself, so the substitution never shows as a missing-glyph box.</summary>
        private static void GlyphTypefaceProbe(StringBuilder sb, System.Windows.Controls.TextBlock info, ref bool ok)
        {
            var typeface = new System.Windows.Media.Typeface(info.FontFamily, info.FontStyle, info.FontWeight, info.FontStretch);
            System.Windows.Media.GlyphTypeface glyphs;
            bool has = typeface.TryGetGlyphTypeface(out glyphs) && glyphs.CharacterToGlyphMap.ContainsKey(DesktopAICompanion.Wpf.PaneView.NonBreakingHyphen);
            ok &= Check(sb, "host-options: the Info row's font has a glyph for the non-breaking hyphen (" + info.FontFamily + ")", has);
        }

        /// <summary>N-layout-remembrance-01: the real dialog behind Browse, configured and never shown, is titled "Choose "
        /// and the label cut at its first " (".</summary>
        private static bool BrowseDialogTitle(StringBuilder sb)
        {
            bool ok = true;
            var whisper = new SettingField { Id = "exe", Label = "whisper-cli path (filled in for you if one is found)", Kind = SettingKind.FilePath, FileExtensions = new[] { "exe" } };
            var storage = new SettingField { Id = "dir", Label = "Storage folder", Kind = SettingKind.FolderPath };
            string whisperTitle = DesktopAICompanion.Wpf.PaneView.PathDialogFor(whisper, "").Title;
            ok &= Check(sb, "host-options: a path field's Browse dialog is titled Choose and the label cut at its first parenthesis (" + whisperTitle + ")",
                whisperTitle == "Choose whisper-cli path");
            string storageTitle = DesktopAICompanion.Wpf.PaneView.PathDialogFor(storage, "").Title;
            string blankFile = DesktopAICompanion.Wpf.PaneView.PathDialogFor(new SettingField { Id = "f", Kind = SettingKind.FilePath }, "").Title;
            string blankFolder = DesktopAICompanion.Wpf.PaneView.PathDialogFor(new SettingField { Id = "d", Label = "", Kind = SettingKind.FolderPath }, "").Title;
            ok &= Check(sb, "host-options: WITNESS a label with no parenthesis is used whole, and a field with no label keeps the generic titles (" +
                storageTitle + "; " + blankFile + "; " + blankFolder + ")",
                storageTitle == "Choose Storage folder" && blankFile == "Choose a file" && blankFolder == "Choose a folder");
            return ok;
        }

        /// <summary>N-codex-project-docs-02: a blank render is recognised and named on a failing pixel check, and a normal
        /// render is not mistaken for one, so its pixel checks still judge its ink.</summary>
        private static bool BlankRenderIsNamed(StringBuilder sb)
        {
            bool ok = true;
            var pane = new OptionsPane
            {
                Title = "Ink",
                Schema = new[] { new SettingField { Id = "t", Label = "Text", Kind = SettingKind.Text } },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "t", "ink" } }; },
            };
            var drawn = new PaneRender(new DesktopAICompanion.Wpf.PaneView(pane).Build(), true);
            var never = new PaneRender(new DesktopAICompanion.Wpf.PaneView(pane).Build(), true, PaneRender.DefaultPaneWidth, false);
            ok &= PixelCheck(sb, "host-options: render blank: WITNESS a normal render is not read as blank, so its pixel checks judge its ink", !drawn.Blank, drawn);
            string onBlank = PixelLabel("a failing pixel check", false, never);
            string onDrawn = PixelLabel("a failing pixel check", false, drawn);
            string passing = PixelLabel("a passing pixel check", true, never);
            ok &= Check(sb, "host-options: render blank: a render that never drew reads as blank, and only a failing check on it names the state",
                never.Blank && onBlank == "a failing pixel check " + BlankRenderNote && onDrawn == "a failing pixel check" && passing == "a passing pixel check");
            return ok;
        }

        /// <summary>One automation element the walk found: its peer, the element or item behind it, and whether it is on
        /// screen and the host's own control rather than a part of some control's template.</summary>
        private sealed class AutomationEntry
        {
            public System.Windows.Automation.Peers.AutomationPeer Peer;
            public object Owner;
            public string Name;
            public System.Windows.Automation.Peers.AutomationControlType Type;
            public bool TemplatePart;
        }

        /// <summary>
        /// The UI Automation tree under <paramref name="node"/>, walked the way UIElementAutomationPeer walks it: an element
        /// with a peer is reported and its peer's own children walked; one without is passed through to its visual
        /// children. Whatever is collapsed, itself or through an ancestor, is not on screen and is left out.
        /// </summary>
        private static void CollectAutomation(System.Windows.DependencyObject node, List<AutomationEntry> found)
        {
            if (node == null) return;
            var ui = node as System.Windows.UIElement;
            if (ui != null && ui.Visibility != System.Windows.Visibility.Visible) return;
            System.Windows.Automation.Peers.AutomationPeer peer = ui != null ? System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(ui) : null;
            if (peer != null) { CollectPeer(peer, found, 0); return; }
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++) CollectAutomation(System.Windows.Media.VisualTreeHelper.GetChild(node, i), found);
        }

        private static bool OnScreen(System.Windows.DependencyObject node)
        {
            for (System.Windows.DependencyObject d = node; d != null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
            {
                var ui = d as System.Windows.UIElement;
                if (ui != null && ui.Visibility != System.Windows.Visibility.Visible) return false;
                if (!(d is System.Windows.Media.Visual)) break;
            }
            return true;
        }

        private static void CollectPeer(System.Windows.Automation.Peers.AutomationPeer peer, List<AutomationEntry> found, int depth)
        {
            if (peer == null || depth > 80 || found.Count > 20000) return;
            var elementPeer = peer as System.Windows.Automation.Peers.UIElementAutomationPeer;
            var itemPeer = peer as System.Windows.Automation.Peers.ItemAutomationPeer;
            object owner = elementPeer != null ? (object)elementPeer.Owner : (itemPeer != null ? itemPeer.Item : null);
            var element = owner as System.Windows.FrameworkElement;
            if (element != null && !OnScreen(element)) return;
            string name;
            try { name = peer.GetName() ?? ""; } catch (Exception) { name = ""; }
            found.Add(new AutomationEntry
            {
                Peer = peer, Owner = owner, Name = name, Type = peer.GetAutomationControlType(),
                TemplatePart = element != null && element.TemplatedParent != null,
            });
            // A peer keeps the children it found the last time it was asked, and only a listening UI Automation client
            // makes WPF refresh them as the tree changes: asked afresh, so a pane switched to, or a control added, is seen.
            try { peer.ResetChildrenCache(); } catch (Exception) { }
            List<System.Windows.Automation.Peers.AutomationPeer> children = peer.GetChildren();
            if (children != null) foreach (System.Windows.Automation.Peers.AutomationPeer child in children) CollectPeer(child, found, depth + 1);
        }

        /// <summary>The control types a user acts on, and Group, which is what an Expander and a settings card are.</summary>
        private static readonly System.Windows.Automation.Peers.AutomationControlType[] NamedTypes =
        {
            System.Windows.Automation.Peers.AutomationControlType.Button, System.Windows.Automation.Peers.AutomationControlType.CheckBox,
            System.Windows.Automation.Peers.AutomationControlType.RadioButton, System.Windows.Automation.Peers.AutomationControlType.Edit,
            System.Windows.Automation.Peers.AutomationControlType.ComboBox, System.Windows.Automation.Peers.AutomationControlType.List,
            System.Windows.Automation.Peers.AutomationControlType.ListItem, System.Windows.Automation.Peers.AutomationControlType.Slider,
            System.Windows.Automation.Peers.AutomationControlType.Hyperlink, System.Windows.Automation.Peers.AutomationControlType.MenuItem,
            System.Windows.Automation.Peers.AutomationControlType.Spinner, System.Windows.Automation.Peers.AutomationControlType.SplitButton,
            System.Windows.Automation.Peers.AutomationControlType.Tab, System.Windows.Automation.Peers.AutomationControlType.TabItem,
            System.Windows.Automation.Peers.AutomationControlType.Tree, System.Windows.Automation.Peers.AutomationControlType.TreeItem,
            System.Windows.Automation.Peers.AutomationControlType.Group,
        };

        /// <summary>Every on-screen control under <paramref name="root"/> that must carry a name and has none; the count
        /// of those that must, in <paramref name="checkedCount"/>.</summary>
        private static List<string> UnnamedControls(System.Windows.DependencyObject root, out int checkedCount)
        {
            var found = new List<AutomationEntry>();
            CollectAutomation(root, found);
            var unnamed = new List<string>();
            checkedCount = 0;
            foreach (AutomationEntry e in found)
            {
                // A template part is its control's own business, EXCEPT the header toggle an Expander's template draws
                // (N-settings-accessibility-01): it is a Button of its own to UI Automation, the one a user presses to
                // open or close the card, and skipping every template part is how three unnamed ones went unseen.
                if (e.TemplatePart && !IsExpanderHeaderToggle(e.Owner)) continue;
                if (Array.IndexOf(NamedTypes, e.Type) < 0) continue;
                checkedCount++;
                if (e.Name.Trim().Length == 0) unnamed.Add(e.Type + " " + (e.Owner != null ? e.Owner.GetType().Name : "?"));
            }
            return unnamed;
        }

        /// <summary>Whether an automation owner is the ToggleButton an Expander's template draws its header with.</summary>
        private static bool IsExpanderHeaderToggle(object owner)
        {
            var toggle = owner as System.Windows.Controls.Primitives.ToggleButton;
            return toggle != null && toggle.TemplatedParent is System.Windows.Controls.Expander;
        }

        /// <summary>One row of every kind, a path of each kind, a collapsible card, the untitled card, an action and a
        /// grouped, filterable, deferred list card with a master toggle.</summary>
        private static OptionsPane EveryKindPane()
        {
            return new OptionsPane
            {
                Title = "Every kind",
                Schema = new[]
                {
                    new SettingField { Id = "b", Label = "Run at startup", Kind = SettingKind.Bool, Group = "Rows" },
                    new SettingField { Id = "i", Label = "Volume", Kind = SettingKind.Int, Min = 0, Max = 10, Group = "Rows" },
                    new SettingField { Id = "t", Label = "Note", Kind = SettingKind.Text, Group = "Rows" },
                    new SettingField { Id = "e", Label = "Model", Kind = SettingKind.Enum, Options = new[] { "small", "large" }, Group = "Rows" },
                    new SettingField { Id = "r", Label = "Brain runs on", Kind = SettingKind.Radio, Options = new[] { "Local model", "Codex CLI" }, Group = "Rows" },
                    new SettingField { Id = "s", Label = "API key", Kind = SettingKind.Secret, Group = "Rows" },
                    new SettingField { Id = "info", Label = "Status", Kind = SettingKind.Info, Group = "Rows" },
                    new SettingField { Id = "h", Label = "About this card", Kind = SettingKind.Header, Group = "Rows" },
                    new SettingField { Id = "exe", Label = "whisper-cli path (filled in for you if one is found)", Kind = SettingKind.FilePath, Group = "Paths" },
                    new SettingField { Id = "dir", Label = "Storage folder", Kind = SettingKind.FolderPath, Group = "Paths", EmptyHint = "Documents (the default)" },
                    new SettingField { Id = "anon", Label = "", Kind = SettingKind.FilePath, Group = "Paths" },
                    new SettingField { Id = "c1", Label = "Inside a collapsible card", Kind = SettingKind.Text, Group = "Collapsible card", Collapsible = true },
                    new SettingField { Id = "u", Label = "On the untitled card", Kind = SettingKind.Text },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "b", "true" }, { "i", "5" }, { "t", "hello" }, { "e", "small" }, { "r", "Local model" }, { "s", "set" },
                        { "info", "✓ Running" }, { "h", "A paragraph." }, { "exe", WhisperExe }, { "dir", "" }, { "anon", WhisperExe },
                        { "c1", "x" }, { "u", "y" },
                    };
                },
                Save = delegate { return true; },
                Actions = new[]
                {
                    new PaneAction { Label = "Validate", Group = "Rows", InvokeAsync = delegate { return Task.FromResult("✓ valid"); } },
                },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Packs", Filterable = true, MasterToggle = "All packs", DeferChanges = true, SetChecked = delegate { },
                        LoadItems = delegate
                        {
                            return new[]
                            {
                                new ListItem { Id = "p1", Label = "Pack one", Group = "Clean", Detail = "7 lines" },
                                new ListItem { Id = "p2", Label = "Pack two", Group = "Spicy", Checked = true },
                            };
                        },
                    },
                },
            };
        }

        private static System.Windows.Automation.Peers.AutomationPeer PeerOf(System.Windows.UIElement element)
        {
            return element != null ? System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(element) : null;
        }

        /// <summary>The name and the LabeledBy text of an element's peer, as "name | labelled by".</summary>
        private static string NameAndLabel(System.Windows.UIElement element)
        {
            System.Windows.Automation.Peers.AutomationPeer peer = PeerOf(element);
            if (peer == null) return "<no peer>";
            System.Windows.Automation.Peers.AutomationPeer by = peer.GetLabeledBy();
            return peer.GetName() + " | " + (by != null ? by.GetName() : "-");
        }

        /// <summary>
        /// N-settings-accessibility-01, in process: a real settings window over the host's own panes (Preferences, Modules,
        /// Companions) and a pane of every kind, never shown and laid out by hand. Every pane's on-screen controls, walked
        /// the way UI Automation walks them, each have a name; the editors carry their labels and are labelled by them;
        /// the cards are named Groups; the nav entries name their panes. WITNESS a control built without a name is caught.
        /// What this cannot see is the shown window's control view (IsControlElement follows IsVisible, false for a window
        /// never shown), which is the coordinator's outside check.
        /// </summary>
        private static bool SettingsWindowNamesEveryControl(StringBuilder sb)
        {
            bool ok = true;
            var shell = new List<DesktopAICompanion.Wpf.ShellPane>(DesktopAICompanion.Wpf.OptionsShell.CollectPanes());
            shell.Add(new DesktopAICompanion.Wpf.SchemaShellPane(EveryKindPane()));
            var probe = new LaidOutWindow(shell);
            try
            {
                foreach (DesktopAICompanion.Wpf.ShellPane pane in shell)
                {
                    probe.Window.ShowPane(pane.Title, true);
                    probe.Layout();
                    int count;
                    List<string> unnamed = UnnamedControls(probe.Root, out count);
                    ok &= Check(sb, "host-options: UIA: every interactive control has an automation name, pane " + pane.Title + " (" + count +
                        " controls, unnamed: " + (unnamed.Count == 0 ? "none" : string.Join(", ", unnamed.ToArray())) + ")",
                        probe.Window.CurrentPaneTitle == pane.Title && count > 0 && unnamed.Count == 0);
                }

                // The pane of every kind, on screen last.
                var details = new List<string>();
                bool editorsOk = true;
                Action<System.Windows.UIElement, string> expect = delegate(System.Windows.UIElement editor, string label)
                {
                    string seen = NameAndLabel(editor);
                    details.Add(seen);
                    if (seen != label + " | " + label) editorsOk = false;
                };
                List<System.Windows.Controls.TextBox> boxes = probe.InPane<System.Windows.Controls.TextBox>();
                expect(probe.InPane<System.Windows.Controls.CheckBox>().Find(delegate(System.Windows.Controls.CheckBox c) { return c.Content == null && c.Tag == null; }), "Run at startup");
                expect(boxes.Find(delegate(System.Windows.Controls.TextBox t) { return t.Text == "5"; }), "Volume");
                expect(boxes.Find(delegate(System.Windows.Controls.TextBox t) { return t.Text == "hello"; }), "Note");
                expect(probe.InPane<System.Windows.Controls.ComboBox>().Find(delegate(System.Windows.Controls.ComboBox c) { return (c.SelectedItem as string) == "small"; }), "Model");
                System.Windows.Controls.PasswordBox secret = probe.Secret(0);
                expect(secret, "API key");
                ok &= Check(sb, "host-options: UIA: each editor is named after its row's label and labelled by it (" + string.Join("; ", details.ToArray()) + ")", editorsOk);
                System.Windows.Automation.Peers.AutomationPeer secretPeer = PeerOf(secret);
                ok &= Check(sb, "host-options: UIA: a saved secret's hint is its help text (" + (secretPeer != null ? secretPeer.GetHelpText() : "<no peer>") + ")",
                    secretPeer != null && secretPeer.GetHelpText() == SavedSecretHint);

                var radios = new List<string>();
                bool radiosOk = true;
                foreach (System.Windows.Controls.RadioButton rb in probe.InPane<System.Windows.Controls.RadioButton>())
                {
                    string seen = NameAndLabel(rb);
                    radios.Add(seen);
                    if (seen != (rb.Tag as string) + " | Brain runs on") radiosOk = false;
                }
                ok &= Check(sb, "host-options: UIA: each radio option is named by its own text and labelled by its row (" + string.Join("; ", radios.ToArray()) + ")",
                    radiosOk && radios.Count == 2);

                List<System.Windows.Controls.Button> buttons = probe.InPane<System.Windows.Controls.Button>();
                var pathNames = new List<string>();
                foreach (System.Windows.Controls.Button b in buttons)
                    if (b.IsVisible || b.Visibility == System.Windows.Visibility.Visible)
                        if ((b.Content as string) == "…" || (b.Content as string) == "✕") pathNames.Add(PeerOf(b) != null ? PeerOf(b).GetName() : "<no peer>");
                var exeField = new SettingField { Id = "exe", Label = "whisper-cli path (filled in for you if one is found)", Kind = SettingKind.FilePath };
                string joined = string.Join("; ", pathNames.ToArray());
                ok &= Check(sb, "host-options: UIA: a path field's buttons are named for what they do, Browse with its dialog's title (" + joined + ")",
                    pathNames.Contains(DesktopAICompanion.Wpf.PaneView.PathDialogFor(exeField, "").Title) && pathNames.Contains("Clear whisper-cli path") &&
                    pathNames.Contains("Choose Storage folder"));
                ok &= Check(sb, "host-options: UIA: a path field with no label has buttons named Choose a file and Clear, with nothing dangling (" + joined + ")",
                    pathNames.Contains("Choose a file") && pathNames.Contains("Clear") &&
                    pathNames.TrueForAll(delegate(string n) { return n == n.Trim(); }));

                System.Windows.Controls.TextBlock status = FindInfo(probe.Window.CurrentContent as System.Windows.DependencyObject, "✓ Running");
                string statusName = status != null && PeerOf(status) != null ? PeerOf(status).GetName() : "<no row>";
                ok &= Check(sb, "host-options: UIA: an Info row is named by its label and its value (" + statusName + ")", statusName == "Status: ✓ Running");

                var cards = new List<DesktopAICompanion.Wpf.SettingsCard>();
                CollectAll(probe.Window.CurrentContent as System.Windows.DependencyObject, cards);
                var cardNames = new List<string>();
                bool groups = cards.Count > 0;
                foreach (DesktopAICompanion.Wpf.SettingsCard card in cards)
                {
                    System.Windows.Automation.Peers.AutomationPeer peer = PeerOf(card);
                    cardNames.Add(peer != null ? peer.GetName() : "<no peer>");
                    if (peer == null || peer.GetAutomationControlType() != System.Windows.Automation.Peers.AutomationControlType.Group) groups = false;
                }
                ok &= Check(sb, "host-options: UIA: every card is a Group named after its title, the untitled one after its pane (" + string.Join("; ", cardNames.ToArray()) + ")",
                    groups && string.Join("; ", cardNames.ToArray()) == "Rows; Paths; Collapsible card; Every kind; Packs");

                // N-settings-accessibility-01: the header toggle of every expander on this pane, the collapsible card's and
                // the list card's two groups', is REACHED by the walk (so the per-pane check above judges it, rather than
                // passing because it never saw one) and named after its card, a collapsible card's count as its help text.
                var walked = new List<AutomationEntry>();
                CollectAutomation(probe.Root, walked);
                var toggles = new List<string>();
                foreach (AutomationEntry e in walked)
                {
                    if (!e.TemplatePart || !IsExpanderHeaderToggle(e.Owner)) continue;
                    string help;
                    try { help = e.Peer.GetHelpText() ?? ""; } catch (Exception) { help = ""; }
                    toggles.Add(e.Type + " '" + e.Name + "'" + (help.Length > 0 ? " help '" + help + "'" : ""));
                }
                ok &= Check(sb, "host-fixes: UIA: each expander's header toggle is reached by the walk and named after its card, a collapsible card's count as its help text (" +
                    string.Join("; ", toggles.ToArray()) + ")",
                    string.Join("; ", toggles.ToArray()) == "Button 'Collapsible card' help '1 setting'; Button 'Clean'; Button 'Spicy'");

                var navs = new List<System.Windows.Controls.ListBox>();
                CollectAll(probe.Root, navs);
                var navNames = new List<string>();
                System.Windows.Automation.Peers.AutomationPeer navPeer = navs.Count > 0 ? PeerOf(navs[0]) : null;
                if (navPeer != null)
                    foreach (System.Windows.Automation.Peers.AutomationPeer item in navPeer.GetChildren() ?? new List<System.Windows.Automation.Peers.AutomationPeer>())
                        if (item.GetAutomationControlType() == System.Windows.Automation.Peers.AutomationControlType.ListItem) navNames.Add(item.GetName());
                var titles = new List<string>();
                foreach (DesktopAICompanion.Wpf.ShellPane pane in shell) titles.Add(pane.Title);
                ok &= Check(sb, "host-options: UIA: the nav entries are list items named after their panes (" + string.Join(", ", navNames.ToArray()) + ")",
                    navPeer != null && navPeer.GetName() == "Settings sections" && string.Join(", ", navNames.ToArray()) == string.Join(", ", titles.ToArray()));

                // WITNESS: two controls built without a name, put inside a card, are caught by the same walk.
                var firstCard = cards.Count > 0 ? cards[0].Child as System.Windows.Controls.Panel : null;
                if (firstCard != null)
                {
                    firstCard.Children.Add(new System.Windows.Controls.CheckBox());
                    firstCard.Children.Add(new System.Windows.Controls.TextBox());
                    probe.Layout();
                }
                int witnessCount;
                List<string> caught = UnnamedControls(probe.Root, out witnessCount);
                ok &= Check(sb, "host-options: UIA: WITNESS a control built without a name, inside a card, is caught by the walk (caught: " +
                    string.Join(", ", caught.ToArray()) + ")",
                    firstCard != null && caught.Count == 2 && caught.Contains("CheckBox CheckBox") && caught.Contains("Edit TextBox"));
            }
            finally { probe.Window.Close(); }
            return ok;
        }

        // ================= lane feature/abi-pane-actions: PaneAction.EnabledWhen (host 1.7.0) =================

        private const string AbiCliCard = "Coding-agent CLI";

        /// <summary>
        /// AI Brain's Coding-agent CLI card in miniature (BACKLOG N-cli-model-effort-05): a card live on either CLI, a token
        /// row live on Claude Code alone, an ungated Validate and a Remove token gated like the token row. Beside it, one
        /// action per way EnabledWhen's syntax can be read wrongly (spaces and a '|' set in another case, a field declared
        /// in a LATER card, a display-only field), an ungated one, and a list card's action. <paramref name="ran"/> counts
        /// Remove token's runs.
        /// </summary>
        private static OptionsPane AbiActionGatePane(string runsOn, int[] ran)
        {
            Func<string, PaneAction> plain = delegate (string label)
            {
                return new PaneAction { Label = label, Group = "Engine", InvokeAsync = delegate { return Task.FromResult("✓ " + label); } };
            };
            PaneAction spaced = plain("Spaced");
            spaced.EnabledWhen = " runsOn = codex cli | Claude Code CLI ";
            PaneAction early = plain("Early");
            early.EnabledWhen = "late=yes";
            PaneAction onNote = plain("On a note");
            onNote.EnabledWhen = "note=ready";
            return new OptionsPane
            {
                Title = "ActionGate",
                Schema = new[]
                {
                    new SettingField { Id = "runsOn", Label = "Brain runs on", Kind = SettingKind.Radio, Options = new[] { "Local model", "Claude Code CLI", "Codex CLI" }, Group = "Engine" },
                    new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Info, Group = "Engine" },
                    new SettingField { Id = "cliName", Label = "CLI", Kind = SettingKind.Info, Group = AbiCliCard, CardEnabledWhen = "runsOn=Claude Code CLI|Codex CLI" },
                    new SettingField { Id = "token", Label = "Claude sign-in token (optional)", Kind = SettingKind.Secret, Group = AbiCliCard, EnabledWhen = "runsOn=Claude Code CLI" },
                    new SettingField { Id = "late", Label = "Late", Kind = SettingKind.Enum, Options = new[] { "yes", "no" }, Group = "Zed" },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "runsOn", runsOn }, { "note", "ready" }, { "cliName", "Claude Code 2.1" }, { "late", "yes" },
                    };
                },
                Save = delegate { return true; },
                Actions = new[]
                {
                    new PaneAction { Label = "Validate", Group = AbiCliCard, InvokeAsync = delegate { return Task.FromResult("✓ validated"); } },
                    new PaneAction { Label = "Remove token", Group = AbiCliCard, EnabledWhen = "runsOn=Claude Code CLI",
                        InvokeAsync = delegate { ran[0]++; return Task.FromResult("✓ Removed."); } },
                    spaced, early, onNote, plain("Free"),
                },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Listed",
                        LoadItems = delegate { return new List<ListItem> { new ListItem { Id = "a", Label = "A" } }; },
                        SetChecked = delegate { },
                        Actions = new[]
                        {
                            new PaneAction { Label = "List action", EnabledWhen = "runsOn=Claude Code CLI", InvokeAsync = delegate { return Task.FromResult("✓ listed"); } },
                        },
                    },
                },
            };
        }

        private static System.Windows.Controls.Button ButtonLabelled(List<System.Windows.Controls.Button> buttons, string label)
        {
            return buttons.Find(delegate (System.Windows.Controls.Button b) { return (b.Content as string) == label; });
        }

        private static System.Windows.Controls.RadioButton RadioFor(System.Windows.DependencyObject root, string option)
        {
            var radios = new List<System.Windows.Controls.RadioButton>();
            CollectAll(root, radios);
            return radios.Find(delegate (System.Windows.Controls.RadioButton r) { return (r.Tag as string) == option; });
        }

        /// <summary>
        /// Lane feature/abi-pane-actions, BACKLOG N-cli-model-effort-05: PaneAction.EnabledWhen greys its row and the button
        /// refuses, read by SettingField.EnabledWhen's own parser (trimmed, '|' sets, any case, a later field, a display-only
        /// one), live both ways, in a list card too; a greyed result line LOOKS greyed; inside a greyed card it is dimmed once;
        /// an action without it is untouched.
        /// </summary>
        private static bool AbiPaneActions(StringBuilder sb)
        {
            bool ok = true;
            try
            {
                var ran = new int[1];
                var view = new DesktopAICompanion.Wpf.PaneView(AbiActionGatePane("Codex CLI", ran));
                var root = view.Build();
                var buttons = new List<System.Windows.Controls.Button>();
                CollectAll(root, buttons);
                System.Windows.Controls.Button remove = ButtonLabelled(buttons, "Remove token"), validate = ButtonLabelled(buttons, "Validate"),
                    spaced = ButtonLabelled(buttons, "Spaced"), early = ButtonLabelled(buttons, "Early"),
                    onNote = ButtonLabelled(buttons, "On a note"), free = ButtonLabelled(buttons, "Free"),
                    listed = ButtonLabelled(buttons, "List action");
                bool found = remove != null && validate != null && spaced != null && early != null && onNote != null && free != null &&
                             listed != null && remove.Parent is System.Windows.FrameworkElement;
                ok &= Check(sb, "abi: the action-gate probe rendered all seven of its buttons", found);
                if (!found) return ok;
                var removeRow = (System.Windows.FrameworkElement)remove.Parent;

                ok &= Check(sb, "abi: an unmet PaneAction.EnabledWhen greys its action's whole row inside a live card, the button with it",
                    !removeRow.IsEnabled && !remove.IsEnabled && view.CardReasonFor(AbiCliCard) != null &&
                    view.CardReasonFor(AbiCliCard).Visibility == System.Windows.Visibility.Collapsed);
                ok &= Check(sb, "abi: WITNESS an action in the same live card with no EnabledWhen stays live", validate.IsEnabled);
                remove.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                ok &= Check(sb, "abi: a button greyed by its own EnabledWhen refuses a raised click, so its action never runs (ran " + ran[0] + ")",
                    ran[0] == 0 && StatusOf(remove) != null && StatusOf(remove).Text == "");
                ok &= Check(sb, "abi: PaneAction.EnabledWhen is read by the fields' parser: both sides trimmed, a '|' set, any case",
                    spaced.IsEnabled);
                ok &= Check(sb, "abi: PaneAction.EnabledWhen naming a field declared in a LATER card is still evaluated", early.IsEnabled);
                ok &= Check(sb, "abi: PaneAction.EnabledWhen can name a display-only field, which has no reader of its own", onNote.IsEnabled);
                ok &= Check(sb, "abi: an action in a list card greys by its EnabledWhen too", !listed.IsEnabled);
                ok &= Check(sb, "abi: WITNESS an action with no EnabledWhen is left live, the inert default", free.IsEnabled);

                // LIVE, both ways, as the radio moves.
                System.Windows.Controls.RadioButton claude = RadioFor(root, "Claude Code CLI"), codex = RadioFor(root, "Codex CLI");
                if (claude != null && codex != null)
                {
                    claude.IsChecked = true;
                    bool lifted = remove.IsEnabled && removeRow.IsEnabled && listed.IsEnabled;
                    remove.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    ok &= Check(sb, "abi: the grey-out lifts LIVE when the field it names changes, and the button then runs its action (ran " + ran[0] + ")",
                        lifted && ran[0] == 1 && StatusOf(remove).Text == "✓ Removed.");
                    codex.IsChecked = true;
                    // A TRANSITION, not a final state: "greyed" is also what a pane with no live refresh would show.
                    ok &= Check(sb, "abi: ...and it greys again when the field moves away, keeping the message the action wrote (" + StatusOf(remove).Text + ")",
                        !remove.IsEnabled && !removeRow.IsEnabled && StatusOf(remove).Text == "✓ Removed.");
                }
                else ok &= Check(sb, "abi: the action-gate probe rendered its radio buttons", false);
                var combos = new List<System.Windows.Controls.ComboBox>();
                CollectAll(root, combos);
                if (combos.Count == 1)
                {
                    combos[0].SelectedItem = "no";
                    ok &= Check(sb, "abi: an action gated on a field in a later card updates live as that field changes", !early.IsEnabled);
                }
                else ok &= Check(sb, "abi: the action-gate probe rendered its one dropdown (found " + combos.Count + ")", false);

                // THE LOOK. The result line is a TextBlock with its own ✓ colour, which no disabled template greys: only the
                // row's dim can, so it is what is read. One view, live then greyed, rendered twice (the second frame takes
                // the root once the first lets it go).
                var lookRan = new int[1];
                var lookView = new DesktopAICompanion.Wpf.PaneView(AbiActionGatePane("Claude Code CLI", lookRan));
                var lookRoot = lookView.Build();
                var lookButtons = new List<System.Windows.Controls.Button>();
                CollectAll(lookRoot, lookButtons);
                System.Windows.Controls.Button lookRemove = ButtonLabelled(lookButtons, "Remove token");
                System.Windows.Controls.RadioButton lookCodex = RadioFor(lookRoot, "Codex CLI");
                if (lookRemove != null && lookCodex != null)
                {
                    lookRemove.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    var liveRender = new PaneRender(lookRoot, true);
                    double liveInk = liveRender.Ink(StatusOf(lookRemove));
                    liveRender.Save("dp-abi-action-live.png");
                    liveRender.Frame.Child = null;
                    lookCodex.IsChecked = true;
                    var greyRender = new PaneRender(lookRoot, true);
                    double greyInk = greyRender.Ink(StatusOf(lookRemove));
                    greyRender.Save("dp-abi-action-greyed.png");
                    ok &= PixelCheck(sb, "abi: a greyed action's result line renders dimmer than while it was live (ink " + greyInk.ToString("0.00") +
                        " against " + liveInk.ToString("0.00") + ")", lookRan[0] == 1 && liveInk >= 0.3 && greyInk <= 0.8 * liveInk, liveRender, greyRender);
                    greyRender.Frame.Child = null;
                }
                else ok &= Check(sb, "abi: the look probe rendered its button and radio", false);

                // DIMMED ONCE inside a greyed card: on the local model the whole CLI card greys, and Remove token's own
                // EnabledWhen is unmet as well, so it is greyed twice and must render like Validate beside it.
                var cardView = new DesktopAICompanion.Wpf.PaneView(AbiActionGatePane("Local model", new int[1]));
                var cardRoot = cardView.Build();
                var cardButtons = new List<System.Windows.Controls.Button>();
                CollectAll(cardRoot, cardButtons);
                System.Windows.Controls.Button twice = ButtonLabelled(cardButtons, "Remove token"), once = ButtonLabelled(cardButtons, "Validate");
                if (twice != null && once != null)
                {
                    var cardRender = new PaneRender(cardRoot, true);
                    cardRender.Save("dp-abi-action-greyed-card.png");
                    double twiceInk = cardRender.Ink((System.Windows.FrameworkElement)twice.Parent), onceInk = cardRender.Ink((System.Windows.FrameworkElement)once.Parent);
                    ok &= PixelCheck(sb, "abi: an action greyed by its own EnabledWhen inside a greyed card is dimmed once, like its sibling (ink " +
                        twiceInk.ToString("0.00") + " against " + onceInk.ToString("0.00") + ")",
                        !twice.IsEnabled && !once.IsEnabled && onceInk > 0 && twiceInk >= 0.8 * onceInk, cardRender);
                    cardRender.Frame.Child = null;
                }
                else ok &= Check(sb, "abi: the greyed-card probe rendered both of its buttons", false);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the abi-pane-actions probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            return ok;
        }

        // ================= lane feature/host-abi-180: SettingField.VisibleWhen (host 1.8.0) =================

        /// <summary>
        /// AI Brain's Haiku note in miniature (BACKLOG N-coordinator-02): an Info row shown only while a model row shows
        /// Haiku, a row carrying both VisibleWhen and EnabledWhen, a row with EnabledWhen alone (the WITNESS that it still
        /// only greys), a field hidden on the radio whose value must survive, one row per way the condition can be read
        /// wrongly (spaces and a '|' set in another case, a field in a LATER card, a display-only field), and an ungated
        /// row. <paramref name="withVisibleWhen"/> false builds the same pane with no VisibleWhen anywhere, the twin a hidden
        /// field's collected and saved values are compared against; <paramref name="saved"/> receives what Save is handed.
        /// </summary>
        private static OptionsPane AbiShownPane(bool withVisibleWhen, Dictionary<string, string> saved)
        {
            Func<string, string> shownOn = delegate (string condition) { return withVisibleWhen ? condition : null; };
            return new OptionsPane
            {
                Title = "Shown",
                Schema = new[]
                {
                    new SettingField { Id = "runsOn", Label = "Brain runs on", Kind = SettingKind.Radio, Options = new[] { "Local model", "Claude Code CLI", "Codex CLI" }, Group = "Engine" },
                    new SettingField { Id = "status", Label = "Status", Kind = SettingKind.Info, Group = "Engine" },
                    new SettingField { Id = "model", Label = "Claude Code model", Kind = SettingKind.Enum, Options = new[] { "Haiku", "Sonnet" }, Group = "CLI" },
                    new SettingField { Id = "note", Label = "About Haiku", Kind = SettingKind.Info, Group = "CLI", VisibleWhen = shownOn("model=Haiku") },
                    new SettingField { Id = "both", Label = "Both", Kind = SettingKind.Text, Group = "CLI", VisibleWhen = shownOn("model=Haiku"), EnabledWhen = "runsOn=Claude Code CLI" },
                    new SettingField { Id = "greyOnly", Label = "Greyed only", Kind = SettingKind.Text, Group = "CLI", EnabledWhen = "runsOn=Claude Code CLI" },
                    new SettingField { Id = "kept", Label = "Kept", Kind = SettingKind.Text, Group = "CLI", VisibleWhen = shownOn("runsOn=Claude Code CLI") },
                    new SettingField { Id = "spaced", Label = "Spaced", Kind = SettingKind.Text, Group = "CLI", VisibleWhen = shownOn(" model = sonnet | HAIKU ") },
                    new SettingField { Id = "early", Label = "Early", Kind = SettingKind.Text, Group = "CLI", VisibleWhen = shownOn("late=yes") },
                    new SettingField { Id = "onNote", Label = "On a note", Kind = SettingKind.Text, Group = "CLI", VisibleWhen = shownOn("status=ready") },
                    new SettingField { Id = "free", Label = "Free", Kind = SettingKind.Text, Group = "CLI" },
                    new SettingField { Id = "late", Label = "Late", Kind = SettingKind.Enum, Options = new[] { "yes", "no" }, Group = "Zed" },
                },
                Load = delegate
                {
                    return new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        { "runsOn", "Codex CLI" }, { "status", "ready" }, { "model", "Haiku" }, { "note", "⚠ About Haiku." },
                        { "both", "b" }, { "greyOnly", "g" }, { "kept", "stored" }, { "spaced", "s" }, { "early", "e" },
                        { "onNote", "o" }, { "free", "f" }, { "late", "yes" },
                    };
                },
                Save = delegate (IReadOnlyDictionary<string, string> v)
                {
                    saved.Clear();
                    foreach (KeyValuePair<string, string> kv in v) saved[kv.Key] = kv.Value;
                    return true;
                },
            };
        }

        /// <summary>Where two collected or saved dictionaries differ, key by key, or "" when they hold the same pairs.</summary>
        private static string AbiDictionaryDifference(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        {
            var diff = new List<string>();
            foreach (KeyValuePair<string, string> kv in a)
            {
                string other;
                if (!b.TryGetValue(kv.Key, out other)) diff.Add(kv.Key + " only in the first");
                else if (!string.Equals(kv.Value, other, StringComparison.Ordinal)) diff.Add(kv.Key + " " + kv.Value + " vs " + other);
            }
            foreach (KeyValuePair<string, string> kv in b)
                if (!a.ContainsKey(kv.Key)) diff.Add(kv.Key + " only in the second");
            return string.Join(", ", diff.ToArray());
        }

        private static bool AbiShownIs(DesktopAICompanion.Wpf.PaneView view, string id, System.Windows.Visibility visibility)
        {
            System.Windows.FrameworkElement row = view.RowFor(id);
            return row != null && row.Visibility == visibility;
        }

        /// <summary>
        /// Lane feature/host-abi-180, BACKLOG N-coordinator-02: SettingField.VisibleWhen hides its row while unmet (Collapsed,
        /// so the card closes up), read by EnabledWhen's own parser (trimmed, '|' sets, any case, a later card, a display-only
        /// field), live both ways; a hidden field's value is collected and saved exactly as its twin's without VisibleWhen, and
        /// an edit made before it was hidden is kept and comes back with it; EnabledWhen still only greys; a row with neither
        /// is untouched.
        /// </summary>
        private static bool AbiVisibleWhen(StringBuilder sb)
        {
            bool ok = true;
            try
            {
                var saved = new Dictionary<string, string>(StringComparer.Ordinal);
                var view = new DesktopAICompanion.Wpf.PaneView(AbiShownPane(true, saved));
                var root = view.Build();
                var twinSaved = new Dictionary<string, string>(StringComparer.Ordinal);
                var twin = new DesktopAICompanion.Wpf.PaneView(AbiShownPane(false, twinSaved));
                twin.Build();
                System.Windows.Visibility shown = System.Windows.Visibility.Visible, gone = System.Windows.Visibility.Collapsed;
                bool found = view.RowFor("kept") != null && view.RowFor("note") != null && view.RowFor("greyOnly") != null &&
                             view.RowFor("free") != null && EditorOf(view.RowFor("kept")) is System.Windows.Controls.TextBox &&
                             EditorOf(view.RowFor("model")) is System.Windows.Controls.ComboBox &&
                             EditorOf(view.RowFor("late")) is System.Windows.Controls.ComboBox;
                ok &= Check(sb, "abi180: the VisibleWhen probe rendered its rows", found);
                if (!found) return ok;

                // Codex CLI and Haiku on screen.
                ok &= Check(sb, "abi180: an unmet VisibleWhen hides its row, label and all, and the card closes up over it (" + view.RowFor("kept").Visibility + ")",
                    AbiShownIs(view, "kept", gone));
                ok &= Check(sb, "abi180: a met VisibleWhen shows its row", AbiShownIs(view, "note", shown));
                ok &= Check(sb, "abi180: WITNESS an unmet EnabledWhen still only greys: its row stays shown (" + view.RowFor("greyOnly").Visibility + ")",
                    !view.RowFor("greyOnly").IsEnabled && AbiShownIs(view, "greyOnly", shown));
                ok &= Check(sb, "abi180: a row carrying both is shown by its VisibleWhen and greyed by its EnabledWhen",
                    AbiShownIs(view, "both", shown) && !view.RowFor("both").IsEnabled);
                ok &= Check(sb, "abi180: VisibleWhen is read by EnabledWhen's parser: both sides trimmed, a '|' set, any case",
                    AbiShownIs(view, "spaced", shown));
                ok &= Check(sb, "abi180: VisibleWhen naming a field declared in a LATER card is still evaluated", AbiShownIs(view, "early", shown));
                ok &= Check(sb, "abi180: VisibleWhen can name a display-only field, which has no reader of its own", AbiShownIs(view, "onNote", shown));
                ok &= Check(sb, "abi180: WITNESS a row with no VisibleWhen keeps the Visibility it was built with, none set",
                    view.RowFor("free").ReadLocalValue(System.Windows.UIElement.VisibilityProperty) == System.Windows.DependencyProperty.UnsetValue &&
                    view.RowFor("greyOnly").ReadLocalValue(System.Windows.UIElement.VisibilityProperty) == System.Windows.DependencyProperty.UnsetValue);

                // NOTHING LOST, NOTHING SAVED DIFFERENTLY: the hidden field is collected and saved as its twin without
                // VisibleWhen is, every key and every value.
                string collected = AbiDictionaryDifference(view.Collect(), twin.Collect());
                bool bothSaved = view.Save() && twin.Save();
                string savedDiff = AbiDictionaryDifference(saved, twinSaved);
                ok &= Check(sb, "abi180: a hidden field is collected and saved exactly as without VisibleWhen, its stored value included (" +
                    (collected.Length == 0 && savedDiff.Length == 0 ? "same" : collected + " / " + savedDiff) + ")",
                    bothSaved && collected.Length == 0 && savedDiff.Length == 0 && saved.ContainsKey("kept") && saved["kept"] == "stored");

                // LIVE, both ways, and an edit made while shown survives being hidden.
                System.Windows.Controls.RadioButton claude = RadioFor(root, "Claude Code CLI"), codex = RadioFor(root, "Codex CLI");
                if (claude != null && codex != null)
                {
                    claude.IsChecked = true;
                    bool cameBack = AbiShownIs(view, "kept", shown);
                    ((System.Windows.Controls.TextBox)EditorOf(view.RowFor("kept"))).Text = "typed";
                    codex.IsChecked = true;
                    bool hidAgain = AbiShownIs(view, "kept", gone);
                    ok &= Check(sb, "abi180: a hidden row comes back LIVE when the field it names changes, and hides again when it moves away",
                        cameBack && hidAgain);
                    Dictionary<string, string> whileHidden = view.Collect();
                    bool savedTyped = view.Save() && saved.ContainsKey("kept") && saved["kept"] == "typed";
                    claude.IsChecked = true;
                    string backWith = ((System.Windows.Controls.TextBox)EditorOf(view.RowFor("kept"))).Text;
                    ok &= Check(sb, "abi180: an edit made before its row was hidden is collected and saved while hidden, and comes back with it (" + backWith + ")",
                        whileHidden.ContainsKey("kept") && whileHidden["kept"] == "typed" && savedTyped && backWith == "typed" && AbiShownIs(view, "kept", shown));
                }
                else ok &= Check(sb, "abi180: the VisibleWhen probe rendered its radio buttons", false);

                // The Haiku note's shape: hidden as soon as the model ON SCREEN is not Haiku, applied or not.
                ((System.Windows.Controls.ComboBox)EditorOf(view.RowFor("model"))).SelectedItem = "Sonnet";
                ok &= Check(sb, "abi180: the note hides as soon as the model on screen moves off Haiku, unapplied, and the '|' set keeps its row",
                    AbiShownIs(view, "note", gone) && AbiShownIs(view, "both", gone) && AbiShownIs(view, "spaced", shown));
                ((System.Windows.Controls.ComboBox)EditorOf(view.RowFor("late"))).SelectedItem = "no";
                ok &= Check(sb, "abi180: a row shown on a field in a later card hides live as that field changes", AbiShownIs(view, "early", gone));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the host-abi-180 VisibleWhen probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            return ok;
        }

        /// <summary>
        /// The owner, 2026-11-02: Uninstall stands in one column on every installed row. An Update or a Reinstall button sat
        /// where other rows have Uninstall and pushed it along, as Revoke sign-in did (the signin-right check). Laid out at
        /// the settings window's pane width: on a row offering an update and on a row offering a reinstall, Uninstall's left
        /// edge is a plain row's, and the Update or Reinstall button starts past its right edge. A layout that measured
        /// nothing (an empty box or a zero width anywhere) fails; it must not read as aligned.
        /// </summary>
        private static bool ModulesUninstallColumn(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("uninstall-column");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                var probe = new ModulesPaneProbe(root, "columns");
                probe.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                probe.FailedToLoad("broken", "Broken", "2.0.0", "Could not load file or assembly 'Broken'.");
                probe.Installed("plain", "Plain", "1.0.0");
                probe.Build();
                List<System.Windows.Controls.Button> buttons = probe.Buttons();
                System.Windows.Controls.Button update = ModulesPaneProbe.Find(buttons, "Update to v1.1.0");
                System.Windows.Controls.Button reinstall = ModulesPaneProbe.Find(buttons, "Reinstall v2.0.0");
                var render = new PaneRender(probe.Pane, true);
                render.Save("dp-modules-uninstall-column.png");
                System.Windows.Controls.Border updateRow = ModuleRowOf(update), reinstallRow = ModuleRowOf(reinstall);
                System.Windows.Controls.Button updateUninstall = null, reinstallUninstall = null, plainUninstall = null;
                foreach (System.Windows.Controls.Button b in buttons)
                {
                    if ((b.Content as string) != "Uninstall") continue;
                    System.Windows.Controls.Border at = ModuleRowOf(b);
                    if (at == null) continue;
                    if (ReferenceEquals(at, updateRow)) updateUninstall = b;
                    else if (ReferenceEquals(at, reinstallRow)) reinstallUninstall = b;
                    else plainUninstall = b;
                }
                System.Windows.Rect updateBox = render.BoundsOf(update), reinstallBox = render.BoundsOf(reinstall);
                System.Windows.Rect updateUninstallBox = render.BoundsOf(updateUninstall);
                System.Windows.Rect reinstallUninstallBox = render.BoundsOf(reinstallUninstall);
                System.Windows.Rect plainBox = render.BoundsOf(plainUninstall);
                bool laidOut = true;
                foreach (System.Windows.Rect box in new[] { updateBox, reinstallBox, updateUninstallBox, reinstallUninstallBox, plainBox })
                    laidOut &= !box.IsEmpty && box.Width > 0;
                string detail = update == null || reinstall == null
                    ? "no Update or Reinstall button: " + ModulesPaneProbe.Captions(buttons)
                    : !laidOut
                        ? "not laid out"
                        : "Uninstall at " + Dips(updateUninstallBox.Left) + ", " + Dips(reinstallUninstallBox.Left) + " and " + Dips(plainBox.Left) +
                          "; Update at " + Dips(updateBox.Left) + " after " + Dips(updateUninstallBox.Right) +
                          "; Reinstall at " + Dips(reinstallBox.Left) + " after " + Dips(reinstallUninstallBox.Right);
                ok &= Check(sb, "uninstall-column: on a row offering Update and on one offering Reinstall, Uninstall stands in a plain row's column and the Update or Reinstall button follows it (" +
                    detail + ")",
                    laidOut && update != null && reinstall != null &&
                    Math.Abs(updateUninstallBox.Left - plainBox.Left) < 0.5 && Math.Abs(reinstallUninstallBox.Left - plainBox.Left) < 0.5 &&
                    updateBox.Left > updateUninstallBox.Right && reinstallBox.Left > reinstallUninstallBox.Right);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the uninstall-column probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail);
            }
            return ok;
        }

        /// <summary>The installed-module row a button of the Modules pane sits in: its nearest Border in the logical tree,
        /// which is the row's own, since the row's panels hold their buttons directly. Null for no button.</summary>
        private static System.Windows.Controls.Border ModuleRowOf(System.Windows.FrameworkElement button)
        {
            for (var node = button == null ? null : button.Parent as System.Windows.FrameworkElement; node != null;
                 node = node.Parent as System.Windows.FrameworkElement)
            {
                var border = node as System.Windows.Controls.Border;
                if (border != null) return border;
            }
            return null;
        }

        /// <summary>
        /// Lane feature/host-abi-180, BACKLOG N-cli-token-02 and the binding design review of 2026-10-29 (P1: a declared bit
        /// is no grant): where the user gives and takes back a module's grant of the shared Claude Code sign-in. An update
        /// that adds ClaudeCodeSignIn says what the grant allows and a yes records it before anything is fetched, a no
        /// records nothing and fetches nothing; a loaded module declaring the flag has a row line and an Allow sign-in that
        /// asks first, then a Revoke sign-in that does not. A module that does not declare it shows neither (the WITNESS),
        /// and an update adding only a disclosure flag keeps its old words.
        /// </summary>
        private static bool AbiSignInGrant(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("abi180-grant");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                // ---- the update question ----
                var update = new ModulesPaneProbe(root, "update");
                update.Offer("aibrain", "AI Brain", "1.0.0", "1.1.0", ModulePermissions.Speech, ModulePermissions.Speech | ModulePermissions.ClaudeCodeSignIn);
                update.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(update.Buttons(), "Update to v1.1.0"));
                string asked = update.Asked.Count > 0 ? update.Asked[0] : "";
                ok &= Check(sb, "abi180: grant: an update adding ClaudeCodeSignIn says what the grant allows, and a no records nothing and fetches nothing (" +
                    update.GrantCalls.Count + " grants, " + update.Downloads.Count + " downloads)",
                    asked.Contains(DesktopAICompanion.Plugins.ModulePermissionConsent.SignInGrantSentence("AI Brain")) &&
                    asked.EndsWith("Update, and allow it?", StringComparison.Ordinal) && update.GrantCalls.Count == 0 &&
                    update.Downloads.Count == 0 && !update.Granted.Contains("aibrain"));
                update.Answer = delegate (string caption, string text) { return caption.StartsWith("Update ", StringComparison.Ordinal); };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(update.Buttons(), "Update to v1.1.0"));
                PumpUntil(delegate { return update.Downloads.Count == 1 && !update.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "abi180: grant: a yes to that update records the module's grant, before anything is fetched (" +
                    string.Join("; ", update.GrantCalls.ToArray()) + ")",
                    update.Granted.Contains("aibrain") && update.GrantCalls.Count == 1 && update.GrantCalls[0] == "aibrain=allow after 0 downloads");

                var plainUpdate = new ModulesPaneProbe(root, "plain-update");
                plainUpdate.Offer("beta", "Beta", "1.0.0", "1.1.0", ModulePermissions.None, ModulePermissions.Speech);
                plainUpdate.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(plainUpdate.Buttons(), "Update to v1.1.0"));
                string plainAsked = plainUpdate.Asked.Count > 0 ? plainUpdate.Asked[0] : "";
                ok &= Check(sb, "abi180: grant: WITNESS an update adding only a disclosure flag keeps its words and records no grant",
                    plainAsked.EndsWith("Nothing in the app enforces these, so they are a statement of what the module does rather than a restriction on what it can do. Update anyway?", StringComparison.Ordinal) &&
                    plainUpdate.GrantCalls.Count == 0);

                // ---- the installed row ----
                var row = new ModulesPaneProbe(root, "row");
                row.Installed("aibrain", "AI Brain", "1.8.0");
                row.Loaded["aibrain"].Permissions = ModulePermissions.Speech | ModulePermissions.ClaudeCodeSignIn;
                row.Installed("beta", "Beta", "1.0.0");
                row.Build();
                List<System.Windows.Controls.Button> buttons = row.Buttons();
                List<string> texts = TextOf(row.Pane);
                ok &= Check(sb, "abi180: grant: a loaded module declaring ClaudeCodeSignIn says it is not allowed and offers one Allow sign-in; one not declaring it offers none (" +
                    ModulesPaneProbe.Captions(buttons) + ")",
                    texts.Contains("Not allowed the shared Claude Code sign-in.") && ModulesPaneProbe.Find(buttons, "Allow sign-in") != null &&
                    buttons.FindAll(delegate (System.Windows.Controls.Button b) { return (b.Content as string) == "Allow sign-in" || (b.Content as string) == "Revoke sign-in"; }).Count == 1);
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(buttons, "Allow sign-in"));
                ok &= Check(sb, "abi180: grant: Allow sign-in asks first, in the grant's words, and a no leaves it not allowed (" + row.Pane.StatusText + ")",
                    row.Asked.Count == 1 && row.Asked[0] == "Allow the shared Claude Code sign-in? | " +
                        DesktopAICompanion.Plugins.ModulePermissionConsent.GrantPromptText("AI Brain") &&
                    !row.Granted.Contains("aibrain") && row.GrantCalls.Count == 0);
                row.Answer = delegate { return true; };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(row.Buttons(), "Allow sign-in"));
                List<System.Windows.Controls.Button> afterAllow = row.Buttons();
                ok &= Check(sb, "abi180: grant: a yes records the grant, and the row then says allowed and offers Revoke sign-in (" + row.Pane.StatusText + ")",
                    row.Granted.Contains("aibrain") && TextOf(row.Pane).Contains("Allowed the shared Claude Code sign-in.") &&
                    ModulesPaneProbe.Find(afterAllow, "Revoke sign-in") != null && ModulesPaneProbe.Find(afterAllow, "Allow sign-in") == null);

                // SIGN-IN SITS APART (the owner, 2026-11-02: "align the token revokation to the right, i dont need users to
                // mistakenly revoke"). Revoke sign-in stood where every other row has Uninstall and pushed that Uninstall
                // along. Laid out at the settings window's pane width: the button ends at its row's right edge, starts past
                // that row's Uninstall, and that Uninstall stands in the column of Beta's, a row with no sign-in button. A
                // layout that measured nothing (a zero width anywhere) fails here; it must not read as aligned.
                System.Windows.Controls.Button revokeButton = ModulesPaneProbe.Find(afterAllow, "Revoke sign-in");
                var rowRender = new PaneRender(row.Pane, true);
                rowRender.Save("dp-modules-signin-right.png");
                System.Windows.Controls.Border signInRow = ModuleRowOf(revokeButton);
                System.Windows.Controls.Button ownUninstall = null, plainUninstall = null;
                foreach (System.Windows.Controls.Button b in afterAllow)
                {
                    if ((b.Content as string) != "Uninstall") continue;
                    System.Windows.Controls.Border at = ModuleRowOf(b);
                    if (at == null) continue;
                    if (ReferenceEquals(at, signInRow)) ownUninstall = b; else plainUninstall = b;
                }
                System.Windows.Rect revokeBox = rowRender.BoundsOf(revokeButton);
                System.Windows.Rect ownBox = rowRender.BoundsOf(ownUninstall);
                System.Windows.Rect plainBox = rowRender.BoundsOf(plainUninstall);
                System.Windows.Rect lineBox = signInRow != null ? rowRender.BoundsOf(signInRow.Child as System.Windows.FrameworkElement) : System.Windows.Rect.Empty;
                bool rowLaidOut = !revokeBox.IsEmpty && !ownBox.IsEmpty && !plainBox.IsEmpty && !lineBox.IsEmpty &&
                    revokeBox.Width > 0 && ownBox.Width > 0 && plainBox.Width > 0 && lineBox.Width > 0;
                ok &= Check(sb, "signin-right: Revoke sign-in is docked at its row's right edge, past that row's Uninstall, and that Uninstall stands in the column of a row without sign-in (" +
                    (rowLaidOut
                        ? "gap " + Dips(revokeBox.Left - ownBox.Right) + " DIPs; Uninstall at " + Dips(ownBox.Left) + " and " + Dips(plainBox.Left) +
                          "; Revoke ends at " + Dips(revokeBox.Right) + " of " + Dips(lineBox.Right)
                        : "not laid out") + ")",
                    rowLaidOut && revokeBox.Left - ownBox.Right >= 11.5 && Math.Abs(ownBox.Left - plainBox.Left) < 0.5 &&
                    Math.Abs(lineBox.Right - revokeBox.Right) < 0.5);

                int askedBeforeRevoke = row.Asked.Count;
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(afterAllow, "Revoke sign-in"));
                ok &= Check(sb, "abi180: grant: Revoke sign-in takes the grant back without a question, and says the token stays for the others (" + row.Pane.StatusText + ")",
                    !row.Granted.Contains("aibrain") && row.Asked.Count == askedBeforeRevoke &&
                    row.Pane.StatusText.Contains("stays for the other modules you allow") &&
                    ModulesPaneProbe.Find(row.Buttons(), "Allow sign-in") != null);

                // THE RECORD CANNOT BE READ (the 2026-10-29 audit, A-host-06, BACKLOG N-audit-20261029-13): an allowed module's
                // row says the record cannot be read, never "Not allowed", and offers neither button; its Uninstall is the WITNESS
                // that the row was built.
                var unreadable = new ModulesPaneProbe(root, "unreadable");
                unreadable.Installed("aibrain", "AI Brain", "1.8.0");
                unreadable.Loaded["aibrain"].Permissions = ModulePermissions.Speech | ModulePermissions.ClaudeCodeSignIn;
                unreadable.Granted.Add("aibrain");
                unreadable.GrantsUnreadable = true;
                unreadable.Build();
                List<System.Windows.Controls.Button> unreadableButtons = unreadable.Buttons();
                List<string> unreadableTexts = TextOf(unreadable.Pane);
                string unreadableCaption;
                string unreadableLine = DesktopAICompanion.Wpf.ModulesPaneControl.SignInRowText(null, out unreadableCaption);
                ok &= Check(sb, "audit-host: modules row: a grants record that cannot be read is said so, with no Allow or Revoke offered (" +
                    ModulesPaneProbe.Captions(unreadableButtons) + ")",
                    unreadableTexts.Contains(unreadableLine) && !unreadableTexts.Contains("Not allowed the shared Claude Code sign-in.") &&
                    !unreadableTexts.Contains("Allowed the shared Claude Code sign-in.") &&
                    ModulesPaneProbe.Find(unreadableButtons, "Allow sign-in") == null && ModulesPaneProbe.Find(unreadableButtons, "Revoke sign-in") == null &&
                    ModulesPaneProbe.Find(unreadableButtons, "Uninstall") != null);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the host-abi-180 grant probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail);
            }
            return ok;
        }
    }
}
