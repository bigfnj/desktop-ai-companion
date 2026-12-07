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

                ok &= PackMemberRowLegs(sb, pane, id, rows);
                ok &= CompanionSettingReadbacks(sb, scratch);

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

        private static bool CompanionSettingReadbacks(StringBuilder sb, string scratch)
        {
            const string id = "pane-readback";
            const string name = "Tick Pet";
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            string file = Path.Combine(scratch, "readback.json");
            LocalData previous = Program.MyData;
            StartUp runtime = Program.Mainthread;
            try
            {
                var data = new LocalData(new AppSettingsStore(file, null));
                Program.MyData = data;
                Program.Mainthread = null;
                var display = System.Windows.Forms.Screen.PrimaryScreen;
                var screens = new[] { display, display };
                var pane = new Wpf.CompanionsPaneControl(() => screens);
                Type type = pane.GetType();
                var status = (TextBlock)type.GetField("_status", fields).GetValue(pane);
                FrameworkElement Build(string method, params object[] args)
                {
                    return (FrameworkElement)type.GetMethod(method, fields).Invoke(pane, args);
                }

                var egg = (CheckBox)pane.BuildEggArrivalRow(id, name, true);
                var row = new TickSettingRow { Key = TickTypeSwitches.Breeding, Label = "Breeding", DefaultOn = false };
                var toggle = CheckBoxesIn(pane.BuildTickSwitchRows(id, name, new[] { row }))[0];
                var stats = Activator.CreateInstance(type.GetNestedType("CompanionStats", BindingFlags.NonPublic), true);
                stats.GetType().GetField("Sounds").SetValue(stats, 1);
                var statsLine = (TextBlock)Build("BuildStatsLine", id, name, stats);
                var sound = (System.Windows.Documents.Hyperlink)statsLine.Inlines.LastInline;
                void ClickSound() { sound.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent)); }
                var sizeRow = (Panel)Build("BuildSizeRow", id, name);
                var slider = (Slider)sizeRow.Children[1];
                bool pinSeeded = data.SetPetMonitor(id, 0);
                var monitorRow = (Panel)Build("BuildMonitorRow", id, name);
                var monitor = (ComboBox)monitorRow.Children[1];
                bool sizeWas100 = slider.Value == 100;
                bool screenWasFirst = monitor.SelectedIndex == 1;
                bool eggWasOn = egg.IsChecked == true;
                bool switchWasOff = toggle.IsChecked == false;
                string eggStatus, switchStatus;

                // Refuse replacement of the private settings file while still allowing the store to read it.
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    egg.IsChecked = false;
                    eggStatus = status.Text;
                    toggle.IsChecked = true;
                    switchStatus = status.Text;
                }
                ClickSound();
                string soundStatus = status.Text;

                // Another settings write lands after the slider was built. The requested 150%, initial 100%
                // and stored 175% differ. A disconnected host cannot save the click.
                bool sizeSeeded = data.SetPetScalePercent(id, 175);
                slider.Value = 150;
                string sizeStatus = status.Text;
                bool sizeFollowedStore = slider.Value == 175;

                // The card still offers screen 2, but the latest topology has only screen 1. A real,
                // successful pin to screen 2 reads back as Any screen. No physical display is changed.
                screens = new[] { display };
                monitor.SelectedIndex = 2;
                string screenStatus = status.Text;
                bool monitorFollowedStore = monitor.SelectedIndex == 0 && data.GetPetMonitor(id, 2) == 1;

                // If the store goes away there is no observed value to report.
                Program.MyData = null;
                toggle.IsChecked = true;
                string switchMissing = status.Text;
                ClickSound();
                string soundMissing = status.Text;
                slider.Value = 200;
                string sizeMissing = status.Text;
                monitor.SelectedIndex = 1;
                string screenMissing = status.Text;

                bool ok = Check(sb, "pane settings: egg arrival reports the current switch after a refused save",
                    eggWasOn && egg.IsChecked == true && eggStatus == "Couldn't confirm the requested change to Arrive as an egg for Tick Pet. The current value is on.");
                ok &= Check(sb, "pane settings: a type switch reports its current value or a failed save",
                    switchWasOff && toggle.IsChecked == false && switchStatus == "Couldn't confirm the requested change to Breeding for Tick Pet. The current value is off."
                    && switchMissing == "Couldn't save Breeding for Tick Pet.");
                ok &= Check(sb, "pane settings: sound reports its current value or a failed save",
                    soundStatus == "Couldn't confirm the requested change to the sound setting for Tick Pet. The current value is on."
                    && soundMissing == "Couldn't save the sound setting for Tick Pet.");
                ok &= Check(sb, "pane settings: size reports the newer effective percent or a failed save",
                    sizeWas100 && sizeSeeded && sizeFollowedStore && sizeStatus == "Couldn't confirm the requested change to the size for Tick Pet. The current value is 175%."
                    && sizeMissing == "Couldn't save the size for Tick Pet.");
                ok &= Check(sb, "pane settings: screen reports the effective choice or a failed save",
                    pinSeeded && screenWasFirst && monitorFollowedStore && screenStatus == "Couldn't confirm the requested change to the screen for Tick Pet. The current value is Any screen."
                    && screenMissing == "Couldn't save the screen for Tick Pet.");

                // Let all three gestures persist to the private file, then fail only the pane's readback.
                Program.MyData = data;
                pane.SavePetSound = data.SetPetSoundEnabled;
                pane.SavePetSize = data.SetPetScalePercent;
                int readAttempts = 0;
                pane.ReadSettings = () =>
                {
                    readAttempts++;
                    throw new IOException("Settings readback unavailable for this test.");
                };
                bool soundWasEnabled = data.IsPetSoundEnabled(id);
                ClickSound();
                string savedSound = status.Text;
                bool soundReadThrew = readAttempts == 1;
                readAttempts = 0;
                slider.Value = 225;
                string savedSize = status.Text;
                bool sizeReadThrew = readAttempts == 1;
                readAttempts = 0;
                monitor.SelectedIndex = 0; // Clear the persisted pin to screen 2.
                string savedScreen = status.Text;

                var reopened = new LocalData(new AppSettingsStore(file, null));
                var soundText = (System.Windows.Documents.Run)sound.Inlines.FirstInline;
                ok &= Check(sb, "pane settings: sound stays saved when its readback throws",
                    soundWasEnabled && soundReadThrew && !reopened.IsPetSoundEnabled(id) && soundText.Text == "sound off"
                    && savedSound == "Saved the sound setting for Tick Pet. Couldn't verify its current value.");
                ok &= Check(sb, "pane settings: size stays saved when its readback throws",
                    sizeReadThrew && reopened.GetEffectivePetScalePercent(id) == 225 && slider.Value == 225
                    && ((TextBlock)sizeRow.Children[2]).Text == "225%"
                    && savedSize == "Saved the size for Tick Pet. Couldn't verify its current value.");
                ok &= Check(sb, "pane settings: screen stays saved when its readback throws",
                    monitorFollowedStore && readAttempts == 1 && reopened.GetPetMonitor(id, 2) == -1 && monitor.SelectedIndex == 0
                    && savedScreen == "Saved the screen for Tick Pet. Couldn't verify its current value.");
                return ok;
            }
            finally
            {
                Program.MyData = previous;
                Program.Mainthread = runtime;
            }
        }

        /// <summary>
        /// N-shimeji-host-02, revised to the owner-delegated decision (B), explicit per-member rows: under a pack main's card
        /// each member the library finds for the pack is its own block headed by its name AND id, two copies are two blocks,
        /// and every click writes exactly the id its block shows. A helper's Forget drops the main member's cached card.
        /// </summary>
        private static bool PackMemberRowLegs(StringBuilder sb, DesktopAICompanion.Wpf.CompanionsPaneControl pane, string mainId, List<TickSettingRow> rows)
        {
            bool ok = true;
            const string helper = "tick-switch-member-helper", copy = "tick-switch-member-helper-2", egg = "tick-switch-member-egg";
            var breeding = new List<TickSettingRow> { new TickSettingRow { Key = TickTypeSwitches.Breeding, Label = "Breeding", DefaultOn = true } };
            var members = new List<DesktopAICompanion.Wpf.CompanionsPaneControl.PackMemberBlock>
            {
                new DesktopAICompanion.Wpf.CompanionsPaneControl.PackMemberBlock { Id = egg, Name = "Egg" },
                new DesktopAICompanion.Wpf.CompanionsPaneControl.PackMemberBlock { Id = helper, Name = "Helper", Rows = breeding },
                new DesktopAICompanion.Wpf.CompanionsPaneControl.PackMemberBlock { Id = copy, Name = "Helper", Rows = breeding },
            };
            FrameworkElement block = pane.BuildPackMemberRows(members);
            List<string> text = TextOf(block);
            ok &= Check(sb, "pack members: each member found is its own block headed by its name and id, two copies as two blocks ("
                + string.Join(" / ", text) + ")",
                text.Contains("Egg (" + egg + ")") && text.Contains("Helper (" + helper + ")") && text.Contains("Helper (" + copy + ")")
                && text.Contains("Nothing to set."));
            Program.MyData.SetCompanionSwitch(mainId, TickTypeSwitches.Breeding, false);
            List<CheckBox> boxes = CheckBoxesIn(block);
            if (boxes.Count == 2) boxes[1].IsChecked = false;   // the copy's Breeding, on by default, turned off
            bool onlyCopy = Program.MyData.GetCompanionSwitch(copy, TickTypeSwitches.Breeding) == false
                            && Program.MyData.GetCompanionSwitch(helper, TickTypeSwitches.Breeding) == null
                            && Program.MyData.GetCompanionSwitch(mainId, TickTypeSwitches.Breeding) == false;
            if (boxes.Count == 2) boxes[0].IsChecked = false;
            bool thenHelper = Program.MyData.GetCompanionSwitch(helper, TickTypeSwitches.Breeding) == false;
            ok &= Check(sb, "pack members: each member's row writes only the id its block shows (copy " + Program.MyData.GetCompanionSwitch(copy, TickTypeSwitches.Breeding)
                + ", helper " + Program.MyData.GetCompanionSwitch(helper, TickTypeSwitches.Breeding) + ")",
                boxes.Count == 2 && onlyCopy && thenHelper);

            // A helper's Forget drops its main member's cached card, whose blocks are read from the helper's file.
            Type paneType = typeof(DesktopAICompanion.Wpf.CompanionsPaneControl);
            Type statsType = paneType.GetNestedType("CompanionStats", BindingFlags.NonPublic);
            var cache = (IDictionary)paneType.GetField("_statsCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            object stats = Activator.CreateInstance(statsType, true);
            statsType.GetField("TickRows").SetValue(stats, new List<TickSettingRow> { rows[0] });
            statsType.GetField("PackMain").SetValue(stats, true);
            statsType.GetField("PackMembers").SetValue(stats, members);
            lock (cache) cache[mainId] = stats;
            try
            {
                FrameworkElement card = (FrameworkElement)paneType.GetMethod("BuildCard", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane,
                    new object[] { new DesktopAICompanion.Options.CompanionRow { Id = mainId, DisplayName = "Tick Pet" }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) });
                ok &= Check(sb, "pack members: a pack main's card carries its members' blocks under its own switches",
                    TextOf(card).Contains("Helper (" + copy + ")"));
                lock (cache) cache[mainId] = stats;
                DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(helper);
                bool dropped;
                lock (cache) dropped = !cache.Contains(mainId);
                ok &= Check(sb, "pack ownership: a helper's Forget drops its main member's cached card (dropped " + dropped + ")", dropped);
            }
            finally { DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(mainId); }
            return ok;
        }

        /// <summary>
        /// N-studio-pack-beside-cards-01: two cards that read the same name each show their id, so the user can tell an
        /// updated pack's main card from its earlier copy's; a card whose name no other card shares shows the name alone.
        /// The rule is driven as a pure function over synthetic rows, then through the pane's own BuildCard with a second
        /// row of the same name put in the pane's listing, so the card's heading is read as drawn. Installs nothing.
        /// </summary>
        private static bool SharedCardNames(StringBuilder sb)
        {
            bool ok = true;
            var earlier = new DesktopAICompanion.Options.CompanionRow { Id = "beside-pack-alpha", DisplayName = "Alpha" };
            var later = new DesktopAICompanion.Options.CompanionRow { Id = "beside-pack-alpha-2", DisplayName = " alpha " };
            var other = new DesktopAICompanion.Options.CompanionRow { Id = "beside-pack-beta", DisplayName = "Beta" };
            var builtIn = new DesktopAICompanion.Options.CompanionRow { Id = null, DisplayName = "eSheep (default)", IsBuiltIn = true };
            var rows = new List<DesktopAICompanion.Options.CompanionRow> { builtIn, earlier, later, other };
            string a = DesktopAICompanion.Wpf.CompanionsPaneControl.CardName(earlier, rows);
            string b = DesktopAICompanion.Wpf.CompanionsPaneControl.CardName(later, rows);
            string c = DesktopAICompanion.Wpf.CompanionsPaneControl.CardName(other, rows);
            string d = DesktopAICompanion.Wpf.CompanionsPaneControl.CardName(builtIn, rows);
            ok &= Check(sb, "beside cards: two cards of one name, ignoring case and spaces, each show their id (" + a + " / " + b + ")",
                a == "Alpha (beside-pack-alpha)" && b == " alpha  (beside-pack-alpha-2)");
            ok &= Check(sb, "beside cards: WITNESS a name no other card shares, and the built-in's, are shown alone (" + c + " / " + d + ")",
                c == "Beta" && d == "eSheep (default)");

            var pane = new DesktopAICompanion.Wpf.CompanionsPaneControl();
            Type paneType = typeof(DesktopAICompanion.Wpf.CompanionsPaneControl);
            var pets = (DesktopAICompanion.Options.CompanionsController)paneType.GetField("_pets", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
            MethodInfo buildCard = paneType.GetMethod("BuildCard", BindingFlags.Instance | BindingFlags.NonPublic);
            const string shownId = "beside-cards-selftest-later", listedId = "beside-cards-selftest-earlier", aloneId = "beside-cards-selftest-alone";
            var listed = new DesktopAICompanion.Options.CompanionRow { Id = listedId, DisplayName = "Beside Pet" };
            try
            {
                pets.State.Installed.Add(listed);
                var card = (FrameworkElement)buildCard.Invoke(pane, new object[] {
                    new DesktopAICompanion.Options.CompanionRow { Id = shownId, DisplayName = "Beside Pet" }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) });
                var alone = (FrameworkElement)buildCard.Invoke(pane, new object[] {
                    new DesktopAICompanion.Options.CompanionRow { Id = aloneId, DisplayName = "Beside Pet Alone" }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) });
                List<string> cardText = TextOf(card), aloneText = TextOf(alone);
                ok &= Check(sb, "beside cards: a card whose name another card in the pane shows is drawn with its id ("
                    + (cardText.Count > 0 ? cardText[0] : "no text") + ")",
                    cardText.Count > 0 && cardText[0] == "Beside Pet (" + shownId + ")");
                ok &= Check(sb, "beside cards: WITNESS a card no other card shares a name with is drawn with its name alone ("
                    + (aloneText.Count > 0 ? aloneText[0] : "no text") + ")",
                    aloneText.Count > 0 && aloneText[0] == "Beside Pet Alone");
            }
            finally
            {
                pets.State.Installed.Remove(listed);
                DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(shownId);
                DesktopAICompanion.Wpf.CompanionsPaneControl.ForgetStats(aloneId);
            }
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
