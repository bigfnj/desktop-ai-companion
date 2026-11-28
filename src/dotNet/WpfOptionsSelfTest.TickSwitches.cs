using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using DesktopAICompanion.Shimeji;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        /// <summary>
        /// A tick companion's switches in the Pets pane (lane feature/shimeji-host-settings): a classic companion's card
        /// has none; a tick companion's card has one checkbox per row its type uses, each showing the stored choice (else
        /// the row's default) and writing the user's change to the settings, keyed by the type's id. The settings are a
        /// scratch file; the rows are handed to the card through the pane's per-companion cache, because the gallery reads
        /// installed companions and this self-test installs nothing.
        /// </summary>
        private static bool TickSwitchRows(StringBuilder sb)
        {
            bool ok = true;
            LocalData previous = Program.MyData;
            string scratch = Path.Combine(Path.GetTempPath(), "dp-tick-switch-rows-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            const string id = "tick-switch-selftest";
            try
            {
                Directory.CreateDirectory(scratch);
                Program.MyData = new LocalData(new AppSettingsStore(Path.Combine(scratch, "settings.json"), null));
                Program.MyData.SetCompanionSwitch(id, TickTypeSwitches.Breeding, false);   // a choice made before the pane opened

                var pane = new DesktopAICompanion.Wpf.CompanionsPaneControl();
                var grid = (Panel)typeof(DesktopAICompanion.Wpf.CompanionsPaneControl)
                    .GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
                // The BUILT-IN card only (N-audit-1106-254). The gallery lists whatever the run's data root and the folder
                // beside the exe hold, so asserting no switch on every card failed for nothing wherever a tick-clock companion
                // was installed (its card rightly has switches) and passed only because the gate's library is classic. The
                // built-in eSheep is listed first in every library and is classic in all of them; the tick card below is
                // built through the same BuildCard.
                int cards = grid.Children.Count;
                var builtInCard = cards > 0 ? grid.Children[0] as FrameworkElement : null;
                List<string> builtInText = TextOf(builtInCard);
                ok &= Check(sb, "tick switches: the gallery's built-in classic companion shows no switch (" + cards + " cards, first " +
                    (builtInText.Count > 0 ? builtInText[0] : "none") + ")",
                    builtInCard != null && builtInText.Contains("eSheep (default)") && CheckBoxesIn(builtInCard).Count == 0);

                var rows = new List<TickSettingRow>
                {
                    new TickSettingRow { Key = TickTypeSwitches.Breeding, Label = "Breeding", DefaultOn = true },
                    new TickSettingRow { Key = TickTypeSwitches.WindowActions, Label = "Let it move windows", DefaultOn = false },
                    new TickSettingRow { Key = "toggle:Standing", Label = "Stands about", DefaultOn = false },
                };
                ok &= Check(sb, "tick switches: no rows build no switch block, so a classic card is unchanged",
                    pane.BuildTickSwitchRows(id, "Tick Pet", null) == null
                    && pane.BuildTickSwitchRows(id, "Tick Pet", new List<TickSettingRow>()) == null);

                // The card of a tick companion whose type uses these three switches.
                Type paneType = typeof(DesktopAICompanion.Wpf.CompanionsPaneControl);
                Type statsType = paneType.GetNestedType("CompanionStats", BindingFlags.NonPublic);
                object stats = Activator.CreateInstance(statsType, true);
                statsType.GetField("TickRows").SetValue(stats, rows);
                var cache = (IDictionary)paneType.GetField("_statsCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                lock (cache) cache[id] = stats;
                FrameworkElement card;
                try
                {
                    card = (FrameworkElement)paneType.GetMethod("BuildCard", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane,
                        new object[] { new DesktopAICompanion.Options.CompanionRow { Id = id, DisplayName = "Tick Pet" }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) });
                }
                finally { DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(id); }
                List<CheckBox> boxes = CheckBoxesIn(card);
                var labels = new List<string>();
                foreach (CheckBox b in boxes) labels.Add(((TextBlock)b.Content).Text + "=" + b.IsChecked);
                string seen = string.Join(", ", labels);
                ok &= Check(sb, "tick switches: a tick companion's card has one switch per row, showing the stored choice, else the default (" + seen + ")",
                    seen == "Breeding=False, Let it move windows=False, Stands about=False");

                // The user's change goes to the settings under the type's id, and the box follows the store.
                if (boxes.Count == 3)
                {
                    boxes[1].IsChecked = true;
                    bool windowsOn = Program.MyData.GetCompanionSwitch(id, TickTypeSwitches.WindowActions) == true;
                    boxes[0].IsChecked = true;
                    bool breedingOn = Program.MyData.GetCompanionSwitch(id, TickTypeSwitches.Breeding) == true;
                    boxes[1].IsChecked = false;
                    bool windowsOff = Program.MyData.GetCompanionSwitch(id, TickTypeSwitches.WindowActions) == false;
                    ok &= Check(sb, "tick switches: ticking and clearing a switch stores the choice for the type",
                        windowsOn && breedingOn && windowsOff && boxes[1].IsChecked == false && boxes[0].IsChecked == true
                        && Program.MyData.GetCompanionSwitch(id, "toggle:Standing") == null);
                }

                // "Arrive as an egg": no row unless the type offers it; offered, it shows the stored choice (default on)
                // and the user's change is stored for the type; a card whose stats say the type offers it carries it.
                ok &= Check(sb, "arrive as an egg: a type that does not offer it gets no row",
                    pane.BuildEggArrivalRow(id, "Tick Pet", false) == null);
                var eggBox = pane.BuildEggArrivalRow(id, "Tick Pet", true) as CheckBox;
                bool shownOn = eggBox != null && eggBox.IsChecked == true;
                if (eggBox != null) eggBox.IsChecked = false;
                bool storedOff = !Program.MyData.GetArriveAsEgg(id);
                if (eggBox != null) eggBox.IsChecked = true;
                bool storedOn = Program.MyData.GetArriveAsEgg(id);
                ok &= Check(sb, "arrive as an egg: offered, the row shows the stored choice (default on) and stores the user's change",
                    shownOn && storedOff && storedOn);
                object eggStats = Activator.CreateInstance(statsType, true);
                statsType.GetField("OffersEgg").SetValue(eggStats, true);
                lock (cache) cache[id] = eggStats;
                FrameworkElement eggCard;
                try
                {
                    eggCard = (FrameworkElement)paneType.GetMethod("BuildCard", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane,
                        new object[] { new DesktopAICompanion.Options.CompanionRow { Id = id, DisplayName = "Tick Pet" }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) });
                }
                finally { DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(id); }
                var eggLabels = new List<string>();
                foreach (CheckBox b in CheckBoxesIn(eggCard)) eggLabels.Add(((TextBlock)b.Content).Text);
                ok &= Check(sb, "arrive as an egg: a main member that arrives as an egg has the row on its card (" + string.Join(", ", eggLabels) + ")",
                    eggLabels.Count == 1 && eggLabels[0] == "Arrive as an egg");

                // N-shimeji-host-02 (owner-delegated decision (A), merged): a pack's main card carries its hidden helper's
                // switches too, one box per key; a box shows on only when every member using it is on, and a click writes the
                // key to every member that uses it.
                const string helperId = "tick-switch-selftest-helper";
                Program.MyData.SetCompanionSwitch(id, TickTypeSwitches.Breeding, true);
                Program.MyData.SetCompanionSwitch(helperId, TickTypeSwitches.Breeding, false);
                List<TickPackSwitch> packSwitches = TickPackSwitches.Merge(new[]
                {
                    new KeyValuePair<string, IList<TickSettingRow>>(id, new List<TickSettingRow> { rows[0] }),
                    new KeyValuePair<string, IList<TickSettingRow>>(helperId, new List<TickSettingRow>
                    {
                        new TickSettingRow { Key = TickTypeSwitches.Breeding, Label = "Breeding", DefaultOn = true }, rows[2],
                    }),
                });
                List<CheckBox> packBoxes = CheckBoxesIn(pane.BuildPackSwitchRows(id, "Tick Pet", packSwitches,
                    delegate (out bool ambiguous) { ambiguous = false; return packSwitches; }));
                var packSeen = new List<string>();
                foreach (CheckBox b in packBoxes) packSeen.Add(((TextBlock)b.Content).Text + "=" + b.IsChecked);
                bool helperOffShowsOff = string.Join(", ", packSeen) == "Breeding=False, Stands about=False";
                if (packBoxes.Count == 2) packBoxes[0].IsChecked = true;
                bool bothOn = Program.MyData.GetCompanionSwitch(id, TickTypeSwitches.Breeding) == true
                              && Program.MyData.GetCompanionSwitch(helperId, TickTypeSwitches.Breeding) == true;
                if (packBoxes.Count == 2) packBoxes[1].IsChecked = true;
                bool helperOnly = Program.MyData.GetCompanionSwitch(helperId, "toggle:Standing") == true
                                  && Program.MyData.GetCompanionSwitch(id, "toggle:Standing") == null;
                ok &= Check(sb, "tick switches: a pack's main card merges its hidden member's switches, on only when every member is on, and a click writes every member using the key ("
                    + string.Join(", ", packSeen) + ")",
                    packBoxes.Count == 2 && helperOffShowsOff && bothOn && helperOnly && packBoxes[0].IsChecked == true);

                ok &= PackOwnershipLegs(sb, pane, id, rows);

                // DRAWN, in both themes (N-shimeji-1106-15). The checks above read control properties, which cannot see a
                // label coloured locally (black on the dark theme) or painted away by a template. Each switch row and the egg
                // row is rendered as the settings window draws it, in the light and the dark theme, and every label must show
                // the ink of a live row: 0.3, the threshold the P2 greying checks hold a live row to. Built afresh per theme,
                // since a row can have only one parent.
                foreach (bool dark in new[] { false, true })
                {
                    var drawn = new StackPanel();
                    FrameworkElement switchBlock = pane.BuildTickSwitchRows(id, "Tick Pet", rows);
                    FrameworkElement eggRow = pane.BuildEggArrivalRow(id, "Tick Pet", true);
                    if (switchBlock != null) drawn.Children.Add(switchBlock);
                    if (eggRow != null) drawn.Children.Add(eggRow);
                    var render = new PaneRender(drawn, dark, 260);
                    var inks = new List<string>();
                    double faintest = double.MaxValue;
                    foreach (CheckBox b in CheckBoxesIn(drawn))
                    {
                        var label = b.Content as TextBlock;
                        double ink = label != null ? render.Ink(label) : 0;
                        faintest = Math.Min(faintest, ink);
                        inks.Add((label != null ? label.Text : "?") + " " + ink.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    ok &= PixelCheck(sb, "tick switches: in the " + (dark ? "dark" : "light") + " theme every switch row and the egg row draw " +
                        "their label as live ink (" + string.Join(", ", inks) + ")", inks.Count == 4 && faintest >= 0.3, render);
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: tick switches threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                Program.MyData = previous;
                try { Directory.Delete(scratch, true); } catch { }
            }
            return ok;
        }

        private static PackIndexEntry PackCandidate(string id, string pack, string member, string role)
        {
            return new PackIndexEntry { TypeId = id, FromLibrary = true, Facts = new PackHeaderFacts { PackId = pack, Member = member, Role = role, Hidden = role != "main" } };
        }

        /// <summary>
        /// Codex's review of N-shimeji-host-02 (P1), card to store: the members a main card writes to are resolved from the
        /// library's live facts at the click. A helper that moved to another pack between the card's drawing and the click
        /// is not written; a second installed copy of the pack makes the click write the clicked member only; a card drawn
        /// with two copies installed says so; and a helper's Forget drops the main member's cached card.
        /// </summary>
        private static bool PackOwnershipLegs(StringBuilder sb, DesktopAICompanion.Wpf.CompanionsPaneControl pane, string mainId, List<TickSettingRow> rows)
        {
            bool ok = true;
            const string helperId = "tick-switch-owner-helper", otherMain = "tick-switch-owner-main-2", otherHelper = "tick-switch-owner-helper-2";
            var helperRows = new List<TickSettingRow> { new TickSettingRow { Key = TickTypeSwitches.Breeding, Label = "Breeding", DefaultOn = true } };
            Func<string, IList<TickSettingRow>> rowsOf = id => id == helperId || id == otherHelper ? helperRows : new List<TickSettingRow>();
            List<PackIndexEntry> library = new List<PackIndexEntry>
            {
                PackCandidate(mainId, "pack-own", "Main", "main"), PackCandidate(helperId, "pack-own", "Helper", "helper"),
            };
            var ownRows = new List<TickSettingRow> { rows[0] };
            DesktopAICompanion.Wpf.CompanionsPaneControl.PackSwitchResolver atClick = delegate (out bool ambiguous)
            {
                return DesktopAICompanion.Wpf.CompanionsPaneControl.ResolvePackSwitches(mainId, ownRows, library, rowsOf, out ambiguous);
            };
            bool drawnAmbiguous;
            List<TickPackSwitch> drawn = DesktopAICompanion.Wpf.CompanionsPaneControl.ResolvePackSwitches(mainId, ownRows, library, rowsOf, out drawnAmbiguous);
            bool drawnWithHelper = drawn != null && !drawnAmbiguous && drawn.Count == 1 && drawn[0].Members.Count == 2;

            // 1. The helper's folder now declares another pack (rewritten between the drawing and the click).
            Program.MyData.SetCompanionSwitch(mainId, TickTypeSwitches.Breeding, false);
            Program.MyData.SetCompanionSwitch(helperId, TickTypeSwitches.Breeding, false);
            List<CheckBox> boxes = CheckBoxesIn(pane.BuildPackSwitchRows(mainId, "Tick Pet", drawn, atClick));
            library[1] = PackCandidate(helperId, "pack-elsewhere", "Helper", "helper");
            if (boxes.Count == 1) boxes[0].IsChecked = true;
            bool movedSkipped = Program.MyData.GetCompanionSwitch(mainId, TickTypeSwitches.Breeding) == true
                                && Program.MyData.GetCompanionSwitch(helperId, TickTypeSwitches.Breeding) == false;
            ok &= Check(sb, "pack ownership: a helper that moved to another pack between the card's drawing and the click is not written (drawn with helper "
                + drawnWithHelper + ", main " + Program.MyData.GetCompanionSwitch(mainId, TickTypeSwitches.Breeding) + ", helper "
                + Program.MyData.GetCompanionSwitch(helperId, TickTypeSwitches.Breeding) + ")",
                drawnWithHelper && boxes.Count == 1 && movedSkipped);

            // 2. A second copy of the pack is installed by the click: the clicked member alone is written.
            library[1] = PackCandidate(helperId, "pack-own", "Helper", "helper");
            Program.MyData.SetCompanionSwitch(mainId, TickTypeSwitches.Breeding, false);
            Program.MyData.SetCompanionSwitch(helperId, TickTypeSwitches.Breeding, false);
            List<CheckBox> twinBoxes = CheckBoxesIn(pane.BuildPackSwitchRows(mainId, "Tick Pet", drawn, atClick));
            library.Add(PackCandidate(otherMain, "pack-own", "Main", "main"));
            library.Add(PackCandidate(otherHelper, "pack-own", "Helper", "helper"));
            if (twinBoxes.Count == 1) twinBoxes[0].IsChecked = true;
            bool twinOnlyClicked = Program.MyData.GetCompanionSwitch(mainId, TickTypeSwitches.Breeding) == true
                                   && Program.MyData.GetCompanionSwitch(helperId, TickTypeSwitches.Breeding) == false
                                   && Program.MyData.GetCompanionSwitch(otherHelper, TickTypeSwitches.Breeding) == null
                                   && Program.MyData.GetCompanionSwitch(otherMain, TickTypeSwitches.Breeding) == null;
            bool twinAmbiguous;
            List<TickPackSwitch> twinDrawn = DesktopAICompanion.Wpf.CompanionsPaneControl.ResolvePackSwitches(mainId, ownRows, library, rowsOf, out twinAmbiguous);
            ok &= Check(sb, "pack ownership: with two copies of the pack installed the click writes the clicked member only, and a card drawn then owns no other member (ambiguous "
                + twinAmbiguous + ")",
                twinBoxes.Count == 1 && twinOnlyClicked && twinAmbiguous && twinDrawn == null);

            // 3. A card drawn with two copies installed says why its switches are its own; a helper's Forget drops the main's card.
            Type paneType = typeof(DesktopAICompanion.Wpf.CompanionsPaneControl);
            Type statsType = paneType.GetNestedType("CompanionStats", BindingFlags.NonPublic);
            var cache = (IDictionary)paneType.GetField("_statsCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            object stats = Activator.CreateInstance(statsType, true);
            statsType.GetField("TickRows").SetValue(stats, new List<TickSettingRow> { rows[0] });
            statsType.GetField("PackMain").SetValue(stats, true);
            statsType.GetField("PackAmbiguous").SetValue(stats, true);
            lock (cache) cache[mainId] = stats;
            FrameworkElement card;
            try
            {
                card = (FrameworkElement)paneType.GetMethod("BuildCard", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane,
                    new object[] { new DesktopAICompanion.Options.CompanionRow { Id = mainId, DisplayName = "Tick Pet" }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) });
                bool noted = TextOf(card).Contains(DesktopAICompanion.Wpf.CompanionsPaneControl.PackAmbiguityNote);
                ok &= Check(sb, "pack ownership: a main card drawn with two copies of its pack installed says its switches are its own", noted);
                lock (cache) cache[mainId] = stats;
                DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(helperId);
                bool dropped;
                lock (cache) dropped = !cache.Contains(mainId);
                ok &= Check(sb, "pack ownership: a helper's Forget drops its main member's cached card (dropped " + dropped + ")", dropped);
            }
            finally { DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(mainId); }
            return ok;
        }

        /// <summary>Every CheckBox under an element, through the logical tree (a card that was never laid out has no
        /// visual tree yet).</summary>
        private static List<CheckBox> CheckBoxesIn(DependencyObject root)
        {
            var found = new List<CheckBox>();
            if (root == null) return found;
            var box = root as CheckBox;
            if (box != null) found.Add(box);
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                var d = child as DependencyObject;
                if (d != null) found.AddRange(CheckBoxesIn(d));
            }
            return found;
        }
    }
}
