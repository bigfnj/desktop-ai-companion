using System;
using System.Collections.Generic;
using System.Windows.Forms;
using DesktopAICompanion.Properties;
using DesktopAICompanion.Modules;   // TrayItem (module tray contributions)
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopAICompanion
{
        /// <summary>
        /// The only way to interact with the application (not the pet itself) is over the context menu.<br />
        /// This menu is available once you press on the tray icon (near the windows clock).
        /// </summary>
    class ContextMenus : IDisposable
    {
            /// <summary>
            /// "Add a companion" submenu: lists the built-in default plus every local pet type; its icon
            /// tracks the active pet. Children are (re)built each time the submenu opens.
            /// </summary>
        static ToolStripMenuItem addPetMenuItem;
            /// <summary>
            /// "Remove a companion" submenu: lists the pet types currently on screen with their counts.
            /// </summary>
        static ToolStripMenuItem removePetMenuItem;
        static ToolStripMenuItem syncPetsMenuItem;
            /// <summary>"Put windows back": shown only while a tick companion has moved or minimised a window this
            /// session that is not back yet.</summary>
        static ToolStripMenuItem putWindowsBackMenuItem;
            /// <summary>Display name of the active/default pet, for the Remove submenu's "" entry.</summary>
        static string activePetName = "Sheep";
            /// <summary>
            /// Test Speech item — visibility tracks the SpeechEnabled setting.
            /// </summary>
        static ToolStripMenuItem testSpeechMenuItem;
            /// <summary>Pet Speech cascade — per-pet choice of which module speaks. Visibility tracks
            /// SpeechEnabled alongside Test Speech: routing speech that cannot happen is a bad menu.</summary>
        static ToolStripMenuItem petSpeechMenuItem;
        /// <summary>The bold Font Create gives the Add item; a ToolStripItem never disposes its Font, so Dispose
        /// does (RA-228).</summary>
        private Font boldItemFont;
        private ContextMenuStrip ownedMenu;
        // Module-contributed tray items (S5a), (re)built from the plugin host's collected TrayItems each time
        // the menu opens, so Visible/DynamicText/BuildChildren are re-evaluated live and late-loaded modules
        // still appear. Tracked here so the prior batch can be removed before the next rebuild.
        private readonly List<ToolStripItem> moduleTrayItems = new List<ToolStripItem>();

        // The AI-brain tray items (Ask / Enable-Disable) moved out with the AI-brain module (S4b); the AI
        // brain now controls itself via its own setting + hotkey. The module contributes its own tray items
        // once the tray is assembled from module contributions (S5).

        /// <summary>
        /// Called by FormOptions when SpeechEnabled is toggled so the menu items show/hide live.
        /// </summary>
        public static void RefreshSpeechMenuItem()
        {
            bool enabled = Program.MyData.GetSpeechEnabled();
            if (testSpeechMenuItem != null) testSpeechMenuItem.Visible = enabled;
            if (petSpeechMenuItem != null) petSpeechMenuItem.Visible = enabled;
        }

        /// <summary>
        /// Rebuild the module-contributed tray section each time the menu opens: remove the previous batch,
        /// then merge the plugin host's collected <see cref="TrayItem"/>s (sorted by Group then Order, with a
        /// separator between groups) just after Test Speech. Visible/DynamicText are evaluated live here and
        /// BuildChildren submenus are built lazily on open. Fully defensive — a throwing module item can never
        /// break the core tray.
        /// </summary>
        private void ModuleTray_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            ContextMenuStrip menu = ownedMenu;
            if (menu == null) return;
            try
            {
                foreach (ToolStripItem prior in moduleTrayItems)
                {
                    // Each rebuild decodes a fresh Image from the module's IconPng bytes (BuildModuleMenuItem
                    // below) that nothing else references, so it must be disposed here or it leaks every time
                    // the tray menu opens -- and so must the Images of the submenu children a previous open
                    // built under it (F255), which disposing the parent alone never reached.
                    try { menu.Items.Remove(prior); } catch { }
                    DisposeItemTree(prior);
                }
                moduleTrayItems.Clear();

                DesktopAICompanion.Plugins.CompanionHost host = Program.Mainthread != null ? Program.Mainthread.Host : null;
                if (host == null || host.TrayItems == null || host.TrayItems.Count == 0) return;

                var ordered = new List<TrayItem>(host.TrayItems);
                ordered.Sort((a, b) => a.Group != b.Group ? a.Group.CompareTo(b.Group) : a.Order.CompareTo(b.Order));

                // Anchor after Pet Speech, not Test Speech: Pet Speech was inserted between them, so anchoring
                // on Test Speech would drop module items in the middle of the base's own speech block.
                ToolStripMenuItem afterItem = petSpeechMenuItem ?? testSpeechMenuItem;
                int anchor = afterItem != null ? menu.Items.IndexOf(afterItem) + 1 : menu.Items.Count;
                if (anchor < 0 || anchor > menu.Items.Count) anchor = menu.Items.Count;

                int insertAt = anchor;
                int lastGroup = int.MinValue;
                bool any = false;
                foreach (TrayItem ti in ordered)
                {
                    if (ti == null) continue;
                    bool visible = true;
                    try { if (ti.Visible != null) visible = ti.Visible(); } catch { visible = false; }
                    if (!visible) continue;

                    if (any && ti.Group != lastGroup)
                    {
                        var groupSep = new ToolStripSeparator();
                        menu.Items.Insert(insertAt++, groupSep);
                        moduleTrayItems.Add(groupSep);
                    }
                    ToolStripMenuItem mi = BuildModuleMenuItem(ti);
                    menu.Items.Insert(insertAt++, mi);
                    moduleTrayItems.Add(mi);
                    lastGroup = ti.Group;
                    any = true;
                }
                if (any)
                {
                    var tailSep = new ToolStripSeparator();
                    menu.Items.Insert(insertAt++, tailSep);
                    moduleTrayItems.Add(tailSep);
                }
            }
            catch { /* a bad module must never break the tray */ }
        }

        // Questions by the clock (app 1.6.0, lane feature/tray-questions): at the very top of the menu, a row for the
        // question that is waiting -- which shows its card even through a hold (presenting, fullscreen) and gives it the
        // keyboard -- and a "No answer" submenu listing what ended without one and what was applied. Rebuilt on every
        // open from the queue, like the module rows above. Present only when there is something to say.
        private readonly List<ToolStripItem> questionTrayItems = new List<ToolStripItem>();

        private void QuestionTray_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            ContextMenuStrip menu = ownedMenu;
            if (menu == null) return;
            try
            {
                foreach (ToolStripItem prior in questionTrayItems)
                {
                    try { menu.Items.Remove(prior); } catch { }
                    DisposeItemTree(prior);
                }
                questionTrayItems.Clear();

                TrayQuestionArbiter questions = Program.Mainthread != null ? Program.Mainthread.Questions : null;
                if (questions == null) return;
                int at = 0;
                QuestionEntry current = questions.Current;
                if (current != null)
                {
                    var answer = new ToolStripMenuItem
                    {
                        Text = "Answer: " + TrayQuestionRules.ShortQuestionText(current.Text).Replace("&", "&&") + " (" + current.ModuleName.Replace("&", "&&") + ")",
                        Font = boldItemFont,
                    };
                    answer.Click += delegate
                    {
                        TrayQuestionArbiter q = Program.Mainthread != null ? Program.Mainthread.Questions : null;
                        if (q != null) q.ShowNow();
                    };
                    menu.Items.Insert(at++, answer);
                    questionTrayItems.Add(answer);
                }
                IReadOnlyList<UnansweredQuestion> missed = questions.Unanswered;
                if (missed.Count > 0)
                {
                    var list = new ToolStripMenuItem { Text = "No answer (" + missed.Count + ")" };
                    foreach (UnansweredQuestion u in missed)
                    {
                        string line = u.EndedLocal.ToString("t", System.Globalization.CultureInfo.CurrentCulture) + "  "
                            + TrayQuestionRules.ShortQuestionText(u.Text) + " → " + (u.AppliedLabel ?? "");
                        list.DropDownItems.Add(new ToolStripMenuItem { Text = line.Replace("&", "&&"), Enabled = false });
                    }
                    list.DropDownItems.Add(new ToolStripSeparator());
                    var clear = new ToolStripMenuItem { Text = "Clear this list" };
                    clear.Click += delegate
                    {
                        TrayQuestionArbiter q = Program.Mainthread != null ? Program.Mainthread.Questions : null;
                        if (q != null) q.ClearUnanswered();
                    };
                    list.DropDownItems.Add(clear);
                    menu.Items.Insert(at++, list);
                    questionTrayItems.Add(list);
                }
                if (at > 0)
                {
                    var sep = new ToolStripSeparator();
                    menu.Items.Insert(at, sep);
                    questionTrayItems.Add(sep);
                }
            }
            catch { /* the tray must open whatever the question queue is doing */ }
        }

        private static ToolStripMenuItem BuildModuleMenuItem(TrayItem ti)
        {
            string text = ti.Label ?? "";
            try { if (ti.DynamicText != null) { string dt = ti.DynamicText(); if (!string.IsNullOrEmpty(dt)) text = dt; } } catch { }
            var mi = new ToolStripMenuItem { Text = text };
            if (ti.IconPng != null && ti.IconPng.Length > 0)
            {
                try
                {
                    // Clone into an independent Bitmap before the stream disposes -- GDI+ can lazily reference
                    // the source stream, and reading a disposed one later throws "A generic error occurred in GDI+".
                    using (var stream = new System.IO.MemoryStream(ti.IconPng))
                    using (var decoded = new System.Drawing.Bitmap(stream))
                        mi.Image = new System.Drawing.Bitmap(decoded);
                }
                catch { /* malformed module icon bytes must never break the tray */ }
            }
            if (ti.BuildChildren != null)
            {
                mi.DropDownItems.Add(new ToolStripMenuItem { Text = "…", Enabled = false });
                TrayItem captured = ti;
                mi.DropDownOpening += (s, e) => RebuildModuleSubmenu(mi, captured);
            }
            if (ti.Click != null)
            {
                Action click = ti.Click;
                mi.Click += (s, e) => { try { click(); } catch { } };
            }
            return mi;
        }

        private static void RebuildModuleSubmenu(ToolStripMenuItem parent, TrayItem ti)
        {
            try
            {
                // Dispose before clearing, mirroring ModuleTray_Opening above, whose comment states the
                // rule: each rebuild decodes a fresh Image from the module's IconPng bytes that nothing
                // else references. DropDownItems.Clear() disposes neither the items nor their Images.
                //
                // NO LONGER LATENT. AgentFlow's auto-approve row sets IconPng on a CHILD, which is
                // exactly the first of the two triggers this comment used to predict, so every
                // submenu open now decodes a fresh Image that nothing else references.
                //
                // SNAPSHOT FIRST, then dispose. ToolStripItem.Dispose() calls
                // Owner.Items.Remove(this), and for a dropdown child Owner.Items IS
                // parent.DropDownItems -- the collection the old loop was enumerating. The
                // enumerator is version-checked, so the next MoveNext throws, the outer catch
                // swallows it, and the REST of the items and the Clear() are abandoned. The fix is
                // the shape ModuleTray_Opening above already uses, for the same reason.
                //
                // The soak cannot see this either way: BUG-004 records that GDI+ Bitmap and Font
                // are not necessarily counted by GetGuiResources, so it would leak invisibly.
                ClearAndDispose(parent.DropDownItems);
                IEnumerable<TrayItem> children = null;
                try { if (ti.BuildChildren != null) children = ti.BuildChildren(); } catch { children = null; }
                if (children != null)
                {
                    foreach (TrayItem c in children)
                    {
                        if (c == null) continue;
                        bool vis = true;
                        try { if (c.Visible != null) vis = c.Visible(); } catch { vis = false; }
                        if (!vis) continue;
                        parent.DropDownItems.Add(BuildModuleMenuItem(c));
                    }
                }
                if (parent.DropDownItems.Count == 0)
                    parent.DropDownItems.Add(new ToolStripMenuItem { Text = "(none)", Enabled = false });
            }
            catch { }
        }

        /// <summary>
        /// A value to set in the About dialog: author.
        /// </summary>
        static string author;
            /// <summary>
            /// A value to set in the About dialog: animation version.
            /// </summary>
        static string version;
            /// <summary>
            /// A value to set in the About dialog: animation title.
            /// </summary>
        static string title;
            /// <summary>
            /// A value to set in the About dialog: description and information about the animation.
            /// </summary>
        static string info;

        bool isAboutLoaded = false;

        /// <summary>
        /// Creates this instance for the tray icon.
        /// </summary>
        /// <returns>ContextMenuStrip to add in the tray icon.</returns>
        public ContextMenuStrip Create()
        {
                // Add the default menu options.
            ContextMenuStrip menu = new ContextMenuStrip();
            ownedMenu = menu;
            ToolStripMenuItem item;
            ToolStripSeparator sep;

			// Item: Add a pet (submenu of pet types; built on open). Different types can coexist.
			addPetMenuItem = new ToolStripMenuItem { Text = "&Add a companion" };
            // Every Properties.Resources getter hands back a FRESH object from the ResourceManager, so the Icon
            // this Bitmap is made from would otherwise live until finalization (RA-228); the Bitmap itself is
            // disposed with its item in Dispose, like the six resource Bitmaps below.
            using (Icon trayIcon = Resources.icon) addPetMenuItem.Image = trayIcon.ToBitmap();
            boldItemFont = new Font(addPetMenuItem.Font, addPetMenuItem.Font.Style | FontStyle.Bold);
            addPetMenuItem.Font = boldItemFont;
            addPetMenuItem.DropDownOpening += AddPetMenu_Opening;
            // A placeholder child so the arrow shows before the first open.
            addPetMenuItem.DropDownItems.Add(new ToolStripMenuItem { Text = "…", Enabled = false });
            menu.Items.Add(addPetMenuItem);

            // Item: Remove a pet (submenu of on-screen types with counts; built on open).
            removePetMenuItem = new ToolStripMenuItem { Text = "&Remove a companion" };
            removePetMenuItem.Image = Resources.removepet;
            removePetMenuItem.DropDownOpening += RemovePetMenu_Opening;
            removePetMenuItem.DropDownItems.Add(new ToolStripMenuItem { Text = "…", Enabled = false });
            menu.Items.Add(removePetMenuItem);

            // Item: Synchronise (optional — hidden unless more than one pet is out AND at least one of
            // them declares a `sync` animation). Both halves matter: synchronising one pet is a no-op, and
            // a pet type whose XML has no `sync` node has nothing to play.
            syncPetsMenuItem = new ToolStripMenuItem { Text = "S&ynchronise companions" };
            syncPetsMenuItem.Click += (s, ev) =>
            {
                if (Program.Mainthread != null) Program.Mainthread.SyncSheeps();
            };
            syncPetsMenuItem.Visible = false;   // re-evaluated on every open, below
            menu.Items.Add(syncPetsMenuItem);

            // Item: Put windows back (hidden until a tick companion that may move windows has moved or minimised one
            // this session; TickWindowsTray decides, on every open, below).
            putWindowsBackMenuItem = new ToolStripMenuItem { Text = "Put &windows back", Visible = false };
            putWindowsBackMenuItem.Click += (s, ev) =>
            {
                if (Program.Mainthread != null) Program.Mainthread.PutWindowsBackFromTray();
            };
            menu.Items.Add(putWindowsBackMenuItem);

            // Item: Test Speech (optional — hidden when speech disabled)
            item = new ToolStripMenuItem { Text = "&Test Speech" };
            item.Image = Resources.speechbubble;
            item.Click += (s, ev) =>
            {
                StartUp main = Program.Mainthread;   // guarded like its neighbours (F282)
                if (main == null) return;
                main.SayAll("Hello! I'm your desktop companion. Right-click the tray icon for options.");
            };
            item.Visible = Program.MyData.GetSpeechEnabled();
            testSpeechMenuItem = item;
            menu.Items.Add(item);

            // Item: Pet Speech (which source speaks for each pet; submenus built on open).
            // Distinct cloud-bubble glyph so it doesn't duplicate Test Speech's rounded bubble above
            // (and it collides with neither the sheep on Add-a-pet nor the gear on Options).
            petSpeechMenuItem = new ToolStripMenuItem { Text = "Companion &Speech" };
            petSpeechMenuItem.Image = Resources.petspeech;
            petSpeechMenuItem.DropDownOpening += PetSpeechMenu_Opening;
            petSpeechMenuItem.DropDownItems.Add(new ToolStripMenuItem { Text = "…", Enabled = false });
            petSpeechMenuItem.Visible = Program.MyData.GetSpeechEnabled();
            menu.Items.Add(petSpeechMenuItem);

            // Module tray contributions (S5a) are merged in here (just after Test Speech, before Options),
            // rebuilt on each open so their Visible/DynamicText re-evaluate and late-loaded modules appear.
            menu.Opening += ModuleTray_Opening;
            menu.Opening += QuestionTray_Opening;
            menu.Opening += (s, ev) =>
            {
                if (syncPetsMenuItem == null) return;
                syncPetsMenuItem.Visible =
                    Program.Mainthread != null && Program.Mainthread.AnyCompanionCanSync;
            };
            menu.Opening += (s, ev) =>
                Shimeji.TickWindowsTray.Refresh(putWindowsBackMenuItem, Program.Mainthread == null ? null : Program.Mainthread.TickHostOrNull);

			// Item: Options.
			item = new ToolStripMenuItem
			{
				Text = "&Options"
			};
			item.Click += new EventHandler(Options_Click);
            item.Image = Resources.option;
            menu.Items.Add(item);

                // Item: Separator.
            sep = new ToolStripSeparator();
            menu.Items.Add(sep);

			// Item: About (also hosts the usage/help content — the separate Help dialog was folded in).
			item = new ToolStripMenuItem
			{
				Text = "A&bout / Help"
			};
			item.Click += new EventHandler(About_Click);
            item.Image = Resources.about;
            menu.Items.Add(item);

            // Item: Separator.
            sep = new ToolStripSeparator();
            menu.Items.Add(sep);

            // Item: Close application. A LOCAL, not a field: every use is right here, and the
            // field version was written in this block and nulled in Dispose without ever being
            // read -- unlike its four siblings (addPet, removePet, syncPets, petSpeech), which are
            // all re-read later to toggle enablement or rebuild submenus.
            var closeItem = new ToolStripMenuItem { Text = "&Remove all companions and Close" };
            closeItem.Click += new EventHandler(Exit_Click);
            closeItem.Image = Resources.exit;
            menu.Items.Add(closeItem);

            return menu;
        }

        /// <summary>
        /// Set a new icon in the context menu with the new pet and updated the info to show in the about dialog.<br />
        /// This function is called every time a new pet is loaded.
        /// </summary>
        /// <param name="newIcon">Icon with the new image.</param>
        /// <param name="petName">Name of the pet, to show in the context menu.</param>
        /// <param name="aboutAuthor">Name of the author.</param>
        /// <param name="aboutTitle">Title of the animation.</param>
        /// <param name="aboutVersion">Version of the animation.</param>
        /// <param name="aboutInfo">About the animation (copyright and author information)</param>
        static public void UpdateIcon(Icon newIcon, string petName, string aboutAuthor, string aboutTitle, string aboutVersion, string aboutInfo)
        {
            activePetName = string.IsNullOrWhiteSpace(petName) ? "Sheep" : petName;
            if (addPetMenuItem != null && newIcon != null)
            {
                Image oldImage = addPetMenuItem.Image;
                addPetMenuItem.Image = newIcon.ToBitmap();
                if (oldImage != null) oldImage.Dispose();
            }

            author = aboutAuthor;
            title = aboutTitle;
            version = aboutVersion;
            info = aboutInfo;
        }

        // Display name for a tray menu entry: the active/default pet ("") shows the running pet's name;
        // a folder id shows its curated catalog name (Pearl, Rick, ...). internal rather than private so the
        // Preferences speaker dropdown labels pets the same way the tray does, from one implementation.
        internal static string TrayPetName(string id)
        {
            // DisplayNameForId, not DisplayName(id, null): the latter has no catalog name to consult and
            // falls through to the prettified folder id, so every tray surface that holds only an id read
            // "Shimeji 3x56f4pl" while "Add a companion" read "Monkey D. Luffy" for the same pet.
            return string.IsNullOrEmpty(id) ? activePetName : CompanionCatalog.DisplayNameForId(id);
        }

        // Rebuild the "Add a companion" submenu each time it opens so freshly downloaded pets appear. The
        // built-in default is first; each entry spawns one of that type alongside any existing pets.
        void AddPetMenu_Opening(object sender, EventArgs e)
        {
            ClearAndDispose(addPetMenuItem.DropDownItems);
            bool full = Program.Mainthread != null && Program.Mainthread.IsAtMaxPets;
            foreach (CompanionCatalog.CompanionInfo info in CompanionCatalog.EnumerateAddable())   // hidden pack members arrive through their pack
            {
                // Add the specific pet the entry names — the built-in adds the default eSheep, not the
                // active pet (id "" means "active", which would add the wrong pet after "Use this companion").
                string id = info.IsBuiltIn ? CompanionCatalog.BuiltInPetId : (info.Id ?? "");
                var child = new ToolStripMenuItem { Text = info.DisplayName, Enabled = !full };
                child.Click += delegate
                {
                    if (Program.Mainthread != null) Program.Mainthread.AddPetFromTray(id);
                };
                addPetMenuItem.DropDownItems.Add(child);
            }
            if (full)
            {
                addPetMenuItem.DropDownItems.Add(new ToolStripSeparator());
                addPetMenuItem.DropDownItems.Add(
                    new ToolStripMenuItem { Text = "(maximum companions reached)", Enabled = false });
            }
        }

        // Rebuild the "Remove a companion" submenu each time it opens from the current on-screen mix, e.g.
        // "Pearl x2" / "Rick x1". Each entry removes one pet of that type.
        void RemovePetMenu_Opening(object sender, EventArgs e)
        {
            ClearAndDispose(removePetMenuItem.DropDownItems);
            System.Collections.Generic.List<CompanionCountEntry> mix =
                Program.Mainthread != null ? Program.Mainthread.OnScreenMix() : null;
            if (mix != null)
            {
                foreach (CompanionCountEntry entry in mix)
                {
                    string id = entry.Id ?? "";
                    string text = TrayPetName(id) + " ×" + entry.Count;
                    var child = new ToolStripMenuItem { Text = text };
                    child.Click += delegate
                    {
                        if (Program.Mainthread != null) Program.Mainthread.RemoveOnePet(id);
                    };
                    removePetMenuItem.DropDownItems.Add(child);
                }
            }
            if (removePetMenuItem.DropDownItems.Count == 0)
                removePetMenuItem.DropDownItems.Add(
                    new ToolStripMenuItem { Text = "(no companions on screen)", Enabled = false });
        }

        /// <summary>
        /// The routing key a pet's speech preference is stored under. NOT the mix id: the mix writes the
        /// active/default pet as "", while "" in triggerSpeech already means the ALL-PETS entry. Keying a real
        /// pet as "" would silently rewrite the global preference and still look correct, because the lookup
        /// falls back to global -- every other pet type would test fine. The "" entry resolves through
        /// <see cref="StartUp.DefaultTypeId"/>, the type that is RUNNING as the default, not the persisted
        /// active id (RA-227): when the configured pet is rejected and the built-in runs in its place (F305) the
        /// two differ, and a pick stored under the rejected id was never read back by the runtime, which keys
        /// the running pet by its own PetTypeId. Same answer as CompanionHost.SpeechRoutingKey gives for a pet
        /// in hand, so the tray and the runtime cannot disagree about what a pet's key is.
        /// </summary>
        private static string SpeechRoutingKey(string mixId)
        {
            if (!string.IsNullOrEmpty(mixId)) return mixId;
            try { return Program.Mainthread != null ? Program.Mainthread.DefaultTypeId : ""; }
            catch { return ""; }
        }

        /// <summary>
        /// Rebuild the "Companion Speech" cascade on open: one submenu per pet type on screen, plus an "All companions"
        /// row, each listing the installed speech sources with a tick on the EFFECTIVE one (a pet with no
        /// entry of its own shows the all-pets choice, which is what actually happens).
        ///
        /// Host-owned rather than module-contributed: per-pet preferences belong to the host by an existing
        /// decision, a module cascade would need the Companions permission just to enumerate, and TrayItem has no
        /// Checked. Pets come from OnScreenMix(), the one enumeration that already excludes previews.
        /// </summary>
        void PetSpeechMenu_Opening(object sender, EventArgs e)
        {
            ClearAndDispose(petSpeechMenuItem.DropDownItems);
            try
            {
                System.Collections.Generic.List<string> labels;
                System.Collections.Generic.Dictionary<string, string> labelToModule;
                System.Collections.Generic.Dictionary<string, string> moduleToLabel;
                DesktopAICompanion.Wpf.OptionsShell.BuildTriggerSpeechOptions(out labels, out labelToModule, out moduleToLabel);

                System.Collections.Generic.List<CompanionCountEntry> mix =
                    Program.Mainthread != null ? Program.Mainthread.OnScreenMix() : null;
                if (mix != null)
                    foreach (CompanionCountEntry entry in mix)
                    {
                        string mixId = entry.Id ?? "";
                        // No "xN" suffix, unlike Remove: the count is irrelevant to a per-TYPE setting and
                        // showing it would imply each copy can be configured separately.
                        petSpeechMenuItem.DropDownItems.Add(
                            BuildSpeechSourceMenu(TrayPetName(mixId), SpeechRoutingKey(mixId), labels, labelToModule, moduleToLabel));
                    }

                if (petSpeechMenuItem.DropDownItems.Count == 0)
                {
                    petSpeechMenuItem.DropDownItems.Add(
                        new ToolStripMenuItem { Text = "(no companions on screen)", Enabled = false });
                    return;
                }

                petSpeechMenuItem.DropDownItems.Add(new ToolStripSeparator());
                petSpeechMenuItem.DropDownItems.Add(
                    BuildSpeechSourceMenu("All companions", "", labels, labelToModule, moduleToLabel));

                // A way back: per-pet entries survive the Preferences reset by design, so without this a
                // choice could outlive the pet it was made for with no way to clear it.
                var reset = new ToolStripMenuItem { Text = "Reset all companions to the default" };
                reset.Click += delegate { ResetAllPetSpeech(); };
                petSpeechMenuItem.DropDownItems.Add(new ToolStripSeparator());
                petSpeechMenuItem.DropDownItems.Add(reset);
            }
            catch
            {
                ClearAndDispose(petSpeechMenuItem.DropDownItems);
                petSpeechMenuItem.DropDownItems.Add(
                    new ToolStripMenuItem { Text = "(unavailable)", Enabled = false });
            }
        }

        /// <summary>
        /// Dispose a menu item AND everything it owns (F255, F256): its Image, which ToolStripItem.Dispose
        /// never touches, and every drop-down child recursively, each with its own Image. A drop-down item
        /// disposes its drop-down and the drop-down its items, but no layer disposes an Image, so a submenu
        /// child's Bitmap built in one tray session was orphaned when the next open disposed only the
        /// parent. The children are snapshotted first: Dispose removes an item from its owner's collection,
        /// which would break the enumeration.
        /// </summary>
        internal static void DisposeItemTree(ToolStripItem item)
        {
            if (item == null) return;
            var dropDown = item as ToolStripDropDownItem;
            if (dropDown != null && dropDown.HasDropDownItems)
            {
                var children = new List<ToolStripItem>();
                foreach (ToolStripItem child in dropDown.DropDownItems) children.Add(child);
                foreach (ToolStripItem child in children) DisposeItemTree(child);
            }
            try
            {
                Image image = item.Image;
                if (image != null) { item.Image = null; image.Dispose(); }
            }
            catch { }
            try { item.Dispose(); } catch { }
        }

        /// <summary>Empty a drop-down and DISPOSE what was in it (F256). Clear() alone left every removed
        /// item, and the hidden drop-down HWND a hovered submenu had created, alive until finalization.</summary>
        internal static void ClearAndDispose(ToolStripItemCollection items)
        {
            if (items == null) return;
            var stale = new List<ToolStripItem>();
            foreach (ToolStripItem prior in items) stale.Add(prior);
            items.Clear();
            foreach (ToolStripItem prior in stale) DisposeItemTree(prior);
        }

        /// <summary>The tray's speech source submenu for --preferences-selection-selftest, with the loaded modules given rather
        /// than read from the running host (N-tray-trigger-speech-installed-01).</summary>
        internal static ToolStripMenuItem BuildSpeechSourceMenuForSelfTest(
            string title,
            string routingKey,
            System.Collections.Generic.List<string> labels,
            System.Collections.Generic.Dictionary<string, string> labelToModule,
            System.Collections.Generic.Dictionary<string, string> moduleToLabel,
            Func<IEnumerable<KeyValuePair<string, string>>> loadedModules)
        {
            return BuildSpeechSourceMenu(title, routingKey, labels, labelToModule, moduleToLabel, loadedModules);
        }

        /// <summary>One pet's source list, ticked on the effective choice. Clicking writes it live -- the
        /// arbitration reads the preference at fire time, so there is nothing to invalidate.</summary>
        private static ToolStripMenuItem BuildSpeechSourceMenu(
            string title,
            string routingKey,
            System.Collections.Generic.List<string> labels,
            System.Collections.Generic.Dictionary<string, string> labelToModule,
            System.Collections.Generic.Dictionary<string, string> moduleToLabel,
            Func<IEnumerable<KeyValuePair<string, string>>> loadedModules = null)
        {
            var parent = new ToolStripMenuItem { Text = title };
            string current = "";
            try { if (Program.MyData != null) current = Program.MyData.GetTriggerSpeechModule(routingKey) ?? ""; }
            catch { current = ""; }

            foreach (string label in labels)
            {
                string moduleId;
                if (!labelToModule.TryGetValue(label, out moduleId)) moduleId = "";
                var child = new ToolStripMenuItem
                {
                    Text = label,
                    Checked = string.Equals(moduleId, current, StringComparison.OrdinalIgnoreCase),
                };
                string key = routingKey;
                string chosen = moduleId;
                child.Click += delegate { SavePetSpeech(data => data.SetTriggerSpeechModule(key, chosen)); };
                parent.DropDownItems.Add(child);
            }

            // A source the user chose and then uninstalled leaves that pet permanently silent, because an
            // explicit choice is a restriction rather than a preference. Say so instead of showing the default
            // as ticked, which would claim behaviour the runtime does not have.
            // A saved module that is loaded but registered no responder is installed, and is labelled as the Preferences
            // pane labels it (N-tray-trigger-speech-installed-01); a module that is not loaded is "not loaded". Loaded-only by
            // lead decision (row 685): a module on disk that awaits a restart or recorded a load failure is not told apart
            // from an absent id, so all three read "not loaded", which is true of each, and none is called absent.
            if (current.Length > 0 && !moduleToLabel.ContainsKey(current))
            {
                string loadedName = DesktopAICompanion.Wpf.OptionsShell.LoadedModuleName(current, loadedModules);
                parent.DropDownItems.Insert(0, new ToolStripSeparator());
                parent.DropDownItems.Insert(0, new ToolStripMenuItem
                {
                    Text = current + " — not loaded",
                    Enabled = false,
                    Checked = true,
                });
                if (loadedName != null)
                    parent.DropDownItems[0].Text = loadedName + DesktopAICompanion.Wpf.OptionsShell.TriggerSpeechSilentSuffix;
            }

            if (parent.DropDownItems.Count == 0)
                parent.DropDownItems.Add(
                    new ToolStripMenuItem { Text = "(no speech sources installed)", Enabled = false });
            return parent;
        }

        // Returns the line it logged (which the Shift-start debug window shows), or null when the save succeeded. When the
        // save met an unreadable settings file the line names it (N-settings-unreadable-refusal-01).
        private static string SavePetSpeech(Func<LocalData, bool> save)
        {
            string failure = "Could not save the tray speech settings.";
            LocalData data = Program.MyData;
            int attemptsBefore = data != null ? data.SaveAttempts : 0;
            try
            {
                if (data != null && save(data)) return null;
            }
            catch (Exception ex) { failure += " " + ex.Message; }
            failure = data != null ? data.DescribeSaveFailureSince(failure, attemptsBefore) : failure;
            StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error, failure);
            return failure;
        }

        /// <summary>A tray speech choice's save, as its menu item makes it, for the self-tests: the line logged, or null.</summary>
        internal static string SavePetSpeechForSelfTest(Func<LocalData, bool> save)
        {
            return SavePetSpeech(save);
        }

        /// <summary>The tray's "Reset all companions to the default", for the self-tests: the line logged, or null.</summary>
        internal static string ResetAllPetSpeechForSelfTest()
        {
            return ResetAllPetSpeech();
        }

        /// <summary>Clear the stored per-pet speech choices and the all-pets choice in one save.</summary>
        private static string ResetAllPetSpeech()
        {
            return SavePetSpeech(data =>
            {
                using (LocalData.Batch batch = data.BeginBatch(reapplyUnchanged: true))
                {
                    foreach (string key in data.TriggerSpeechPetIds())
                        if (!data.SetTriggerSpeechModule(key, "")) return false;
                    return data.SetTriggerSpeechModule("", "") && batch.Commit();
                }
            });
        }


        /// <summary>
        /// Handles the Click event of the About control. Open a dialog if no other dialog is still opened.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="System.EventArgs"/> instance containing the event data.</param>
        void About_Click(object sender, EventArgs e)
        {
            if (DesktopAICompanion.Wpf.OptionsShell.IsOpen) return;
            if (isAboutLoaded) return;
            isAboutLoaded = true;
            try
            {
                // Themed WPF About window (the WinForms AboutBox + Help dialog were retired and folded into
                // this one window); ShowDialog is modal, but the re-entry guard stays for parity/safety.
                DesktopAICompanion.Wpf.OptionsShell.OpenAbout(author, title, version, info);
            }
            finally
            {
                isAboutLoaded = false;
            }
        }

        /// <summary>
        /// Handles the Click event of the Option control. Open a dialog if no other dialog is still opened.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="System.EventArgs"/> instance containing the event data.</param>
        void Options_Click(object sender, EventArgs e)
        {
            if (isAboutLoaded) return;
            // No isOptionLoaded flag here any more. It was WRITTEN and only ever READ by
            // About_Click, so this path refused About-while-Options and permitted
            // Options-while-Options -- and the module-update balloon reached OptionsShell.Open
            // without passing through here at all. The single-window rule now lives in
            // OptionsShell.Open, which is the one place every caller goes through.
            DesktopAICompanion.Wpf.OptionsShell.Open();   // WPF settings (the classic FormOptions dialog was retired in S5b-3)
        }

            /// <summary>
            /// Processes a menu item. Will close the application after closing all pets.
            /// </summary>
            /// <param name="sender">The sender.</param>
            /// <param name="e">The <see cref="System.EventArgs"/> instance containing the event data.</param>
        void Exit_Click(object sender, EventArgs e)
        {
            // Exit is never a silent no-op (F282): with no StartUp to close the pets, quit outright rather
            // than throw out of the handler and leave the process running behind a tray icon.
            StartUp main = Program.Mainthread;
            if (main != null) main.KillSheeps();
            else Application.Exit();
        }


        /// <summary>
        /// Releases unmanaged and - optionally - managed resources
        /// </summary>
        public void Dispose()
        {
            ContextMenuStrip menu = ownedMenu;
            ownedMenu = null;
            // The module items' Images (and their children's) first, while they are still reachable: the
            // menu's own Dispose disposes its items but never an Image (F255).
            foreach (ToolStripItem prior in moduleTrayItems) DisposeItemTree(prior);
            moduleTrayItems.Clear();
            foreach (ToolStripItem prior in questionTrayItems) DisposeItemTree(prior);
            questionTrayItems.Clear();
            // The BASE items too (RA-228): seven resource Bitmaps and the icon-derived one hung off disposed
            // items until finalization, once per process, at exit. Snapshotted, because disposing an item
            // removes it from the collection being walked.
            if (menu != null)
            {
                menu.Opening -= ModuleTray_Opening;
                menu.Opening -= QuestionTray_Opening;
                var baseItems = new List<ToolStripItem>();
                foreach (ToolStripItem item in menu.Items) baseItems.Add(item);
                foreach (ToolStripItem item in baseItems) DisposeItemTree(item);
                menu.Dispose();
            }
            if (boldItemFont != null) { boldItemFont.Dispose(); boldItemFont = null; }
            // ALL FIVE. syncPetsMenuItem was the one left set, rooting a disposed
            // ToolStripMenuItem for the process lifetime. Not a use-after-dispose -- its only reader
            // is the menu.Opening lambda, which hangs off the ContextMenuStrip disposed three lines
            // up, and RefreshSpeechMenuItem touches only the speech pair -- but an asymmetry with no
            // reason behind it, in a Dispose whose job is to leave nothing held.
            addPetMenuItem = null;
            removePetMenuItem = null;
            testSpeechMenuItem = null;
            petSpeechMenuItem = null;
            syncPetsMenuItem = null;
            putWindowsBackMenuItem = null;
        }
    }
}
